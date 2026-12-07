using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Core.Threading;

namespace BringEngine.Core.Storage;

/// <summary>
/// Unmanaged file-change notification produced by <see cref="AssetWatchSystem"/> and polled with 0 GC allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AssetWatchEvent
{
    public AssetWatchHandle Watch;
    public ulong UserTag;
    public StringId PathHash;
    public FixedString256 FullPath;
    public FixedString256 RelativePath;
    public long LastWriteUtcTicks;
    public long FileLength;
}

/// <summary>
/// Optional directory-walk filtering flags for <see cref="AssetWatchSystem.WatchDirectory"/>.
/// </summary>
[Flags]
public enum AssetWatchFlags : uint
{
    None = 0u,

    /// <summary>
    /// Skips dot-directories (<c>.*</c>, e.g. <c>.git</c>, <c>.vs</c>, <c>.vscode</c>) and common build/output
    /// directories (<c>bin</c>, <c>obj</c>, <c>dist</c>, <c>node_modules</c>) at any depth during directory walks.
    /// </summary>
    SkipBuildAndHiddenDirs = 1u << 0,

    /// <summary>
    /// Skips top-level <c>bundles</c> and <c>build</c> directories directly under the watched root directory
    /// while still traversing nested asset subfolders with those names.
    /// </summary>
    SkipTopLevelBundlesAndBuild = 1u << 1,
}

[StructLayout(LayoutKind.Sequential)]
internal struct WatchSlotMeta
{
    public uint Generation;
    public int Active; // 0 = Free, 1 = Active
    public ulong UserTag;
    public byte IsDirectory;
    public byte Recursive;
    public uint Flags;
}

/// <summary>
/// Unmanaged state for Bring Engine's dev-only hot-reload file watcher allocated in stable native memory
/// (e.g., <c>EngineAllocators.Persistent</c>).
/// Follows Zone 1 Async: 32-bit generational handles, quarantined background worker thread, native ring-buffer
/// mailbox, 0-GC <see cref="AssetWatchSystem.PollChanged"/>, and fast idempotent <see cref="AssetWatchSystem.Stop"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct AssetWatchState
{
    public const int DefaultMaxWatches = 64;
    public const int DefaultEventCapacity = 256;
    public const int DefaultPollIntervalMs = 75;
    public const int DefaultDebounceMs = 60;

    public AssetWatchEvent* Events;
    public int EventCapacity;
    public int EventHead;
    public int EventTail;
    public int EventCount;
    public long DroppedEventCount;

    internal CachePaddedInt MailboxLock;
    internal CachePaddedInt SlotLock;
    internal CachePaddedInt InFlightCalls;
    internal WatchSlotMeta* Slots;

    public int MaxWatches;
    public int PollIntervalMs;
    public int DebounceMs;
    public int Running;
    public int StopRequested;
    public int WorkerStateIndex;
    public int WorkerThreadId;
    internal int StopClaimed;
    internal int StopCompleted;
    internal int OverflowWarned;
    public LogState* Log;
}

/// <summary>
/// Cross-platform dev-only file/directory hot-reload watcher (Windows, Linux, macOS).
/// Uses a quarantined background polling thread (<c>BringEngine.AssetWatcher</c>) with per-file debounce so
/// atomic editor saves (write <c>.tmp</c> -&gt; rename/replace) settle reliably into a single <see cref="AssetWatchEvent"/>
/// with zero OS <c>inotify</c>/<c>FSEvents</c>/<c>ReadDirectoryChangesW</c> flakes and strictly 0 GC allocations on <see cref="PollChanged"/>.
/// </summary>
public static unsafe class AssetWatchSystem
{
    private const int MaxInstances = 8;

    private struct TrackedFileState
    {
        public long LastWriteUtcTicks;
        public long CreationUtcTicks;
        public long FileLength;
        public bool HasPendingChange;
        public long PendingSinceStopwatchTicks;
        public long PendingWriteUtcTicks;
        public long PendingCreationUtcTicks;
        public long PendingFileLength;
        public bool SeenThisScan;
    }

    private struct ManagedWatchEntry
    {
        public bool Active;
        public AssetWatchHandle Handle;
        public ulong UserTag;
        public bool IsDirectory;
        public bool Recursive;
        public AssetWatchFlags Flags;
        public string? RootPath;
        public string? ExtensionFilter;
        public Dictionary<string, TrackedFileState>? TrackedFiles;
    }

    private struct ManagedWatchPool
    {
        public bool InUse;
        public object? WatchLock;
        public ManualResetEventSlim? StopEvent;
        public Thread? WorkerThread;
        public ManagedWatchEntry[]? Entries;
    }

    private static readonly ManagedWatchPool[] s_pools = new ManagedWatchPool[MaxInstances];
    private static readonly object s_poolLock = new();

    /// <summary>
    /// Allocates native watch slots and event ring buffer in <paramref name="persistentArena"/> and starts the
    /// quarantined <c>BringEngine.AssetWatcher</c> background thread.
    /// </summary>
    public static void Start(
        AssetWatchState* state,
        ref LinearArena persistentArena,
        int maxWatches = AssetWatchState.DefaultMaxWatches,
        int eventCapacity = AssetWatchState.DefaultEventCapacity,
        int pollIntervalMs = AssetWatchState.DefaultPollIntervalMs,
        int debounceMs = AssetWatchState.DefaultDebounceMs,
        LogState* log = null)
    {
        if (state == null)
        {
            throw new ArgumentNullException(nameof(state));
        }

        const int MaxHandleCapacity = (int)(HandlePacking.IndexMask + 1);
        if (maxWatches > MaxHandleCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxWatches),
                maxWatches,
                $"maxWatches exceeds 20-bit handle capacity ({MaxHandleCapacity}).");
        }

        if (maxWatches < 1)
        {
            maxWatches = 1;
        }

        if (eventCapacity < 4)
        {
            eventCapacity = 4;
        }

        if (pollIntervalMs < 10)
        {
            pollIntervalMs = 10;
        }

        if (debounceMs < 0)
        {
            debounceMs = 0;
        }

        if (Volatile.Read(ref state->Running) != 0 ||
            (Volatile.Read(ref state->StopClaimed) != 0 && Volatile.Read(ref state->StopCompleted) == 0))
        {
            throw new InvalidOperationException("AssetWatchSystem is already running for this state.");
        }

        object watchLock = new object();
        var entries = new ManagedWatchEntry[maxWatches];
        var stopEvt = new ManualResetEventSlim(false);

        int poolSlot = -1;
        try
        {
            lock (s_poolLock)
            {
                if (Volatile.Read(ref state->Running) != 0 ||
                    (Volatile.Read(ref state->StopClaimed) != 0 && Volatile.Read(ref state->StopCompleted) == 0))
                {
                    throw new InvalidOperationException("AssetWatchSystem is already running for this state.");
                }

                for (int i = 0; i < MaxInstances; i++)
                {
                    if (!s_pools[i].InUse)
                    {
                        s_pools[i].InUse = true;
                        s_pools[i].WatchLock = watchLock;
                        s_pools[i].StopEvent = stopEvt;
                        s_pools[i].Entries = entries;
                        poolSlot = i;
                        break;
                    }
                }
            }
        }
        catch
        {
            stopEvt.Dispose();
            throw;
        }

        if (poolSlot < 0)
        {
            stopEvt.Dispose();
            throw new InvalidOperationException("Maximum concurrent AssetWatchState instances exceeded.");
        }

        ArenaMarker mark = persistentArena.SaveMarker();
        *state = default;
        state->WorkerStateIndex = -1;
        try
        {
            state->Events = persistentArena.Alloc<AssetWatchEvent>(eventCapacity, 64);
            state->EventCapacity = eventCapacity;
            state->EventHead = 0;
            state->EventTail = 0;
            state->EventCount = 0;
            state->DroppedEventCount = 0;

            state->Slots = persistentArena.Alloc<WatchSlotMeta>(maxWatches, 64);
            for (int i = 0; i < maxWatches; i++)
            {
                state->Slots[i].Generation = 1;
                state->Slots[i].Active = 0;
            }

            state->MaxWatches = maxWatches;
            state->PollIntervalMs = pollIntervalMs;
            state->DebounceMs = debounceMs;
            state->WorkerStateIndex = poolSlot;
            state->Log = log;

            Volatile.Write(ref state->StopRequested, 0);
            Volatile.Write(ref state->StopClaimed, 0);
            Volatile.Write(ref state->StopCompleted, 0);
            Volatile.Write(ref state->OverflowWarned, 0);

            nint rawPtr = (nint)state;
            var thread = new Thread(WorkerEntry)
            {
                Name = "BringEngine.AssetWatcher",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };
            s_pools[poolSlot].WorkerThread = thread;
            Volatile.Write(ref state->Running, 1);
            Thread.MemoryBarrier();
            thread.Start(rawPtr);
        }
        catch
        {
            Volatile.Write(ref state->Running, 0);
            Volatile.Write(ref state->StopRequested, 1);
            *state = default;
            state->WorkerStateIndex = -1;
            persistentArena.Rollback(mark);

            stopEvt.Dispose();
            lock (s_poolLock)
            {
                s_pools[poolSlot] = default;
            }

            throw;
        }

        if (log != null && Volatile.Read(ref log->Active) != 0)
        {
            LogSystem.Info(log, $"AssetWatchSystem started: maxWatches={maxWatches} eventCapacity={eventCapacity} pollMs={pollIntervalMs} debounceMs={debounceMs}");
        }
    }

    /// <summary>
    /// Begins watching a single file path for modifications or creation.
    /// Captures the current file metadata baseline synchronously before returning so immediate subsequent edits are never missed.
    /// </summary>
    public static AssetWatchHandle WatchFile(AssetWatchState* state, string filePath, ulong userTag = 0)
    {
        if (state == null || string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref state->Running) == 0)
        {
            return AssetWatchHandle.Invalid;
        }

        Interlocked.Increment(ref state->InFlightCalls.Value);
        try
        {
            if (Volatile.Read(ref state->Running) == 0 || Volatile.Read(ref state->StopRequested) != 0)
            {
                return AssetWatchHandle.Invalid;
            }

            int poolSlot = state->WorkerStateIndex;
            if ((uint)poolSlot >= MaxInstances)
            {
                return AssetWatchHandle.Invalid;
            }

            object? watchLock = s_pools[poolSlot].WatchLock;
            ManagedWatchEntry[]? entries = s_pools[poolSlot].Entries;
            if (watchLock == null || entries == null)
            {
                return AssetWatchHandle.Invalid;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch
            {
                return AssetWatchHandle.Invalid;
            }

            StringComparer comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var tracked = new Dictionary<string, TrackedFileState>(1, comparer);
            CaptureSingleFileBaseline(fullPath, tracked);

            AssetWatchHandle handle = ClaimSlot(state, userTag, isDirectory: false, recursive: false, flags: AssetWatchFlags.None, out int slotIdx);
            if (!handle.IsValid)
            {
                if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
                {
                    LogSystem.Warn(state->Log, $"AssetWatchSystem WatchFile failed: MaxWatches ({state->MaxWatches}) exhausted for '{fullPath}'");
                }

                return AssetWatchHandle.Invalid;
            }

            lock (watchLock)
            {
                entries[slotIdx] = new ManagedWatchEntry
                {
                    Active = true,
                    Handle = handle,
                    UserTag = userTag,
                    IsDirectory = false,
                    Recursive = false,
                    Flags = AssetWatchFlags.None,
                    RootPath = fullPath,
                    ExtensionFilter = string.Empty,
                    TrackedFiles = tracked,
                };
            }

            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Info(state->Log, $"AssetWatchSystem watching file '{fullPath}' ({handle})");
            }

            return handle;
        }
        finally
        {
            Interlocked.Decrement(ref state->InFlightCalls.Value);
        }
    }

    /// <summary>
    /// Begins watching a directory for file changes or additions matching <paramref name="extensionFilter"/>.
    /// Captures the current directory file baseline synchronously before returning.
    /// </summary>
    public static AssetWatchHandle WatchDirectory(
        AssetWatchState* state,
        string directoryPath,
        string extensionFilter = ".json",
        bool recursive = true,
        ulong userTag = 0,
        AssetWatchFlags flags = AssetWatchFlags.None)
    {
        if (state == null || string.IsNullOrWhiteSpace(directoryPath) || Volatile.Read(ref state->Running) == 0)
        {
            return AssetWatchHandle.Invalid;
        }

        Interlocked.Increment(ref state->InFlightCalls.Value);
        try
        {
            if (Volatile.Read(ref state->Running) == 0 || Volatile.Read(ref state->StopRequested) != 0)
            {
                return AssetWatchHandle.Invalid;
            }

            int poolSlot = state->WorkerStateIndex;
            if ((uint)poolSlot >= MaxInstances)
            {
                return AssetWatchHandle.Invalid;
            }

            object? watchLock = s_pools[poolSlot].WatchLock;
            ManagedWatchEntry[]? entries = s_pools[poolSlot].Entries;
            if (watchLock == null || entries == null)
            {
                return AssetWatchHandle.Invalid;
            }

            string fullDir;
            try
            {
                fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            }
            catch
            {
                return AssetWatchHandle.Invalid;
            }

            string normalizedFilter = NormalizeExtensionFilter(extensionFilter);

            StringComparer comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var tracked = new Dictionary<string, TrackedFileState>(16, comparer);
            CaptureDirectoryBaseline(fullDir, normalizedFilter, recursive, flags, tracked);

            AssetWatchHandle handle = ClaimSlot(state, userTag, isDirectory: true, recursive: recursive, flags: flags, out int slotIdx);
            if (!handle.IsValid)
            {
                if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
                {
                    LogSystem.Warn(state->Log, $"AssetWatchSystem WatchDirectory failed: MaxWatches ({state->MaxWatches}) exhausted for '{fullDir}'");
                }

                return AssetWatchHandle.Invalid;
            }

            lock (watchLock)
            {
                entries[slotIdx] = new ManagedWatchEntry
                {
                    Active = true,
                    Handle = handle,
                    UserTag = userTag,
                    IsDirectory = true,
                    Recursive = recursive,
                    Flags = flags,
                    RootPath = fullDir,
                    ExtensionFilter = normalizedFilter,
                    TrackedFiles = tracked,
                };
            }

            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Info(state->Log, $"AssetWatchSystem watching dir '{fullDir}' filter='{normalizedFilter}' recursive={recursive} flags={flags} ({handle})");
            }

            return handle;
        }
        finally
        {
            Interlocked.Decrement(ref state->InFlightCalls.Value);
        }
    }

    /// <summary>
    /// Queries the <see cref="AssetWatchFlags"/> registered for an active watch handle with 0 GC allocations.
    /// </summary>
    public static bool TryGetWatchFlags(AssetWatchState* state, AssetWatchHandle handle, out AssetWatchFlags flags)
    {
        flags = AssetWatchFlags.None;
        if (state == null || !handle.IsValid || state->Slots == null)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxWatches)
        {
            return false;
        }

        AcquireSpinLock(ref state->SlotLock.Value);
        bool alive = state->Slots[idx].Active != 0 &&
                     state->Slots[idx].Generation == handle.Generation;
        if (alive)
        {
            flags = (AssetWatchFlags)state->Slots[idx].Flags;
        }

        ReleaseSpinLock(ref state->SlotLock.Value);
        return alive;
    }

    /// <summary>
    /// Stops watching the target associated with <paramref name="handle"/> and invalidates the handle generation.
    /// </summary>
    public static bool Unwatch(AssetWatchState* state, AssetWatchHandle handle)
    {
        if (state == null || !handle.IsValid || Volatile.Read(ref state->Running) == 0)
        {
            return false;
        }

        Interlocked.Increment(ref state->InFlightCalls.Value);
        try
        {
            if (Volatile.Read(ref state->Running) == 0 || Volatile.Read(ref state->StopRequested) != 0)
            {
                return false;
            }

            uint idx = handle.Index;
            if (idx >= (uint)state->MaxWatches)
            {
                return false;
            }

            int poolSlot = state->WorkerStateIndex;
            if ((uint)poolSlot >= MaxInstances)
            {
                return false;
            }

            object? watchLock = s_pools[poolSlot].WatchLock;
            ManagedWatchEntry[]? entries = s_pools[poolSlot].Entries;
            if (watchLock == null || entries == null)
            {
                return false;
            }

            bool removed = false;
            lock (watchLock)
            {
                AcquireSpinLock(ref state->SlotLock.Value);
                if (state->Slots[idx].Active != 0 && state->Slots[idx].Generation == handle.Generation)
                {
                    Volatile.Write(ref state->Slots[idx].Active, 0);
                    Thread.MemoryBarrier();
                    Volatile.Write(ref state->Slots[idx].Generation, HandlePacking.NextGeneration(state->Slots[idx].Generation));
                    removed = true;
                }

                ReleaseSpinLock(ref state->SlotLock.Value);

                if (removed)
                {
                    entries[idx] = default;
                }
            }

            return removed;
        }
        finally
        {
            Interlocked.Decrement(ref state->InFlightCalls.Value);
        }
    }

    /// <summary>
    /// Pops the next settled file-change event from the native ring-buffer mailbox.
    /// Strictly 0 GC allocations (safe on the Logic Thread every frame).
    /// </summary>
    public static bool PollChanged(AssetWatchState* state, out AssetWatchEvent ev)
    {
        if (state == null || state->Events == null || state->EventCapacity <= 0)
        {
            ev = default;
            return false;
        }

        while (true)
        {
            AssetWatchEvent candidate = default;
            bool popped = false;

            AcquireSpinLock(ref state->MailboxLock.Value);
            if (state->EventCount > 0)
            {
                candidate = state->Events[state->EventHead];
                int nextHead = state->EventHead + 1;
                if (nextHead >= state->EventCapacity)
                {
                    nextHead = 0;
                }

                state->EventHead = nextHead;
                state->EventCount--;
                popped = true;
            }

            ReleaseSpinLock(ref state->MailboxLock.Value);

            if (!popped)
            {
                ev = default;
                return false;
            }

            if (IsHandleAliveLocked(state, candidate.Watch))
            {
                ev = candidate;
                return true;
            }
        }
    }

    /// <summary>
    /// Signals immediate shutdown to the background watcher thread (returns in &lt;5ms), joins it cleanly,
    /// clears all managed worker state, and logs a concise summary if <see cref="AssetWatchState.Log"/> is set.
    /// Idempotent and safe to call multiple times.
    /// </summary>
    public static void Stop(AssetWatchState* state)
    {
        if (state == null)
        {
            return;
        }

        if (Volatile.Read(ref state->WorkerThreadId) == Environment.CurrentManagedThreadId)
        {
            Volatile.Write(ref state->Running, 0);
            Volatile.Write(ref state->StopRequested, 1);
            Thread.MemoryBarrier();

            int selfSlot = state->WorkerStateIndex;
            if ((uint)selfSlot < MaxInstances)
            {
                try
                {
                    ManualResetEventSlim? selfEvt;
                    lock (s_poolLock)
                    {
                        selfEvt = s_pools[selfSlot].StopEvent;
                    }

                    selfEvt?.Set();
                }
                catch
                {
                }
            }

            return;
        }

        if (Volatile.Read(ref state->StopCompleted) != 0 ||
            (Volatile.Read(ref state->Running) == 0 && Volatile.Read(ref state->StopClaimed) == 0))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref state->StopClaimed, 1, 0) != 0)
        {
            int spins = 0;
            while (Volatile.Read(ref state->StopCompleted) == 0)
            {
                if (++spins < 16)
                {
                    Thread.Yield();
                }
                else
                {
                    Thread.Sleep(1);
                }
            }

            return;
        }

        try
        {
            int poolSlot = state->WorkerStateIndex;

            Volatile.Write(ref state->Running, 0);
            Volatile.Write(ref state->StopRequested, 1);
            Thread.MemoryBarrier();

            while (Volatile.Read(ref state->InFlightCalls.Value) > 0)
            {
                Thread.Yield();
            }

            if ((uint)poolSlot < MaxInstances)
            {
                ManualResetEventSlim? stopEvt;
                Thread? worker;
                lock (s_poolLock)
                {
                    stopEvt = s_pools[poolSlot].StopEvent;
                    worker = s_pools[poolSlot].WorkerThread;
                }

                try
                {
                    stopEvt?.Set();
                }
                catch
                {
                }

                if (worker != null && Environment.CurrentManagedThreadId != Volatile.Read(ref state->WorkerThreadId))
                {
                    worker.Join();
                }

                stopEvt?.Dispose();

                lock (s_poolLock)
                {
                    s_pools[poolSlot] = default;
                }
            }

            state->WorkerStateIndex = -1;

            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Info(state->Log, $"AssetWatchSystem stopped (droppedEvents={state->DroppedEventCount})");
            }
        }
        finally
        {
            Volatile.Write(ref state->StopCompleted, 1);
        }
    }

    // =========================================================================
    // INTERNAL SLOT & RING-BUFFER HELPERS
    // =========================================================================

    private static AssetWatchHandle ClaimSlot(
        AssetWatchState* state,
        ulong userTag,
        bool isDirectory,
        bool recursive,
        AssetWatchFlags flags,
        out int slotIdx)
    {
        slotIdx = -1;
        uint gen = 0;

        AcquireSpinLock(ref state->SlotLock.Value);
        for (int i = 0; i < state->MaxWatches; i++)
        {
            if (state->Slots[i].Active == 0)
            {
                gen = state->Slots[i].Generation;
                if (gen == 0)
                {
                    gen = 1;
                    Volatile.Write(ref state->Slots[i].Generation, 1u);
                }

                state->Slots[i].UserTag = userTag;
                state->Slots[i].IsDirectory = (byte)(isDirectory ? 1 : 0);
                state->Slots[i].Recursive = (byte)(recursive ? 1 : 0);
                state->Slots[i].Flags = (uint)flags;
                Thread.MemoryBarrier();
                Volatile.Write(ref state->Slots[i].Active, 1);
                slotIdx = i;
                break;
            }
        }

        ReleaseSpinLock(ref state->SlotLock.Value);

        if (slotIdx < 0)
        {
            return AssetWatchHandle.Invalid;
        }

        return AssetWatchHandle.Create((uint)slotIdx, gen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHandleAliveLocked(AssetWatchState* state, AssetWatchHandle handle)
    {
        if (!handle.IsValid || state->Slots == null)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxWatches)
        {
            return false;
        }

        AcquireSpinLock(ref state->SlotLock.Value);
        bool alive = state->Slots[idx].Active != 0 &&
                     state->Slots[idx].Generation == handle.Generation;
        ReleaseSpinLock(ref state->SlotLock.Value);
        return alive;
    }

    private static void EnqueueEvent(AssetWatchState* state, in AssetWatchEvent ev)
    {
        bool warnOverflow = false;

        AcquireSpinLock(ref state->MailboxLock.Value);
        if (state->EventCount >= state->EventCapacity)
        {
            int nextHead = state->EventHead + 1;
            if (nextHead >= state->EventCapacity)
            {
                nextHead = 0;
            }

            state->EventHead = nextHead;
            state->EventCount--;
            state->DroppedEventCount++;
            if (Interlocked.CompareExchange(ref state->OverflowWarned, 1, 0) == 0)
            {
                warnOverflow = true;
            }
        }

        state->Events[state->EventTail] = ev;
        int nextTail = state->EventTail + 1;
        if (nextTail >= state->EventCapacity)
        {
            nextTail = 0;
        }

        state->EventTail = nextTail;
        state->EventCount++;
        ReleaseSpinLock(ref state->MailboxLock.Value);

        if (warnOverflow && state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
        {
            LogSystem.Warn(state->Log, $"AssetWatchSystem event mailbox overflow (capacity={state->EventCapacity}); oldest events are being dropped");
        }
    }

    // =========================================================================
    // QUARANTINED BACKGROUND POLLING & DEBOUNCE WORKER
    // =========================================================================

    private static void WorkerEntry(object? arg)
    {
        AssetWatchState* state = (AssetWatchState*)(nint)arg!;
        Volatile.Write(ref state->WorkerThreadId, Environment.CurrentManagedThreadId);

        int poolSlot = state->WorkerStateIndex;
        ManualResetEventSlim stopEvt = s_pools[poolSlot].StopEvent!;
        object watchLock = s_pools[poolSlot].WatchLock!;
        ManagedWatchEntry[] entries = s_pools[poolSlot].Entries!;

        var missingKeys = new List<string>(16);
        var pendingKeys = new List<string>(16);
        var dirStack = new Stack<(string Dir, int Depth)>(16);
        double swTicksPerMs = Stopwatch.Frequency / 1000.0;

        while (Volatile.Read(ref state->StopRequested) == 0)
        {
            int pollIntervalMs = state->PollIntervalMs > 10 ? state->PollIntervalMs : 10;
            int debounceMs = state->DebounceMs >= 0 ? state->DebounceMs : 0;
            long nowSw = Stopwatch.GetTimestamp();
            bool hasPending = false;

            lock (watchLock)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    if (Volatile.Read(ref state->StopRequested) != 0)
                    {
                        break;
                    }

                    if (!entries[i].Active)
                    {
                        continue;
                    }

                    ref ManagedWatchEntry entry = ref entries[i];
                    if (entry.TrackedFiles == null || string.IsNullOrEmpty(entry.RootPath))
                    {
                        continue;
                    }

                    if (entry.IsDirectory)
                    {
                        ScanDirectoryEntry(state, ref entry, nowSw, debounceMs, swTicksPerMs, missingKeys, pendingKeys, dirStack, ref hasPending);
                    }
                    else
                    {
                        ScanSingleFileEntry(state, ref entry, nowSw, debounceMs, swTicksPerMs, ref hasPending);
                    }
                }
            }

            if (Volatile.Read(ref state->StopRequested) != 0)
            {
                break;
            }

            int waitMs = pollIntervalMs;
            if (hasPending && debounceMs > 0)
            {
                int fastWait = debounceMs / 2;
                if (fastWait < 10)
                {
                    fastWait = 10;
                }

                if (fastWait < waitMs)
                {
                    waitMs = fastWait;
                }
            }

            if (stopEvt.Wait(waitMs))
            {
                break;
            }
        }
    }

    private static void ScanSingleFileEntry(
        AssetWatchState* state,
        ref ManagedWatchEntry entry,
        long nowSw,
        int debounceMs,
        double swTicksPerMs,
        ref bool hasPending)
    {
        string path = entry.RootPath!;
        Dictionary<string, TrackedFileState> tracked = entry.TrackedFiles!;

        if (!TryReadFileMetadata(path, out long writeTicks, out long creationTicks, out long length, out bool exists))
        {
            if (!exists)
            {
                tracked.Remove(path);
            }

            return;
        }

        ProcessObservedFile(
            state,
            in entry,
            tracked,
            path,
            writeTicks,
            creationTicks,
            length,
            nowSw,
            debounceMs,
            swTicksPerMs,
            ref hasPending);
    }

    private static void ScanDirectoryEntry(
        AssetWatchState* state,
        ref ManagedWatchEntry entry,
        long nowSw,
        int debounceMs,
        double swTicksPerMs,
        List<string> missingKeys,
        List<string> pendingKeys,
        Stack<(string Dir, int Depth)> dirStack,
        ref bool hasPending)
    {
        string rootDir = entry.RootPath!;
        Dictionary<string, TrackedFileState> tracked = entry.TrackedFiles!;
        string filter = entry.ExtensionFilter ?? string.Empty;

        // Mark all currently tracked entries unseen prior to scan
        pendingKeys.Clear();
        foreach (KeyValuePair<string, TrackedFileState> kvp in tracked)
        {
            pendingKeys.Add(kvp.Key);
        }

        for (int k = 0; k < pendingKeys.Count; k++)
        {
            string key = pendingKeys[k];
            TrackedFileState st = tracked[key];
            st.SeenThisScan = false;
            tracked[key] = st;
        }

        bool scanCompleted = false;
        if (!Directory.Exists(rootDir))
        {
            scanCompleted = true;
        }
        else if (!entry.Recursive || entry.Flags == AssetWatchFlags.None)
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = entry.Recursive,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
            };

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(rootDir, "*", enumOptions))
                {
                    if (Volatile.Read(ref state->StopRequested) != 0)
                    {
                        return;
                    }

                    if (!MatchesFilter(filePath, filter))
                    {
                        continue;
                    }

                    if (!TryReadFileMetadata(filePath, out long writeTicks, out long creationTicks, out long length, out bool exists))
                    {
                        if (exists && tracked.TryGetValue(filePath, out TrackedFileState existing))
                        {
                            existing.SeenThisScan = true;
                            tracked[filePath] = existing;
                        }

                        continue;
                    }

                    ProcessObservedFile(
                        state,
                        in entry,
                        tracked,
                        filePath,
                        writeTicks,
                        creationTicks,
                        length,
                        nowSw,
                        debounceMs,
                        swTicksPerMs,
                        ref hasPending);
                }

                if (Volatile.Read(ref state->StopRequested) == 0)
                {
                    scanCompleted = true;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        else
        {
            var shallowOptions = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
            };

            dirStack.Clear();
            dirStack.Push((rootDir, 0));

            bool rootFailed = false;
            while (dirStack.Count > 0)
            {
                if (Volatile.Read(ref state->StopRequested) != 0)
                {
                    dirStack.Clear();
                    return;
                }

                (string currentDir, int depth) = dirStack.Pop();

                try
                {
                    foreach (string filePath in Directory.EnumerateFiles(currentDir, "*", shallowOptions))
                    {
                        if (Volatile.Read(ref state->StopRequested) != 0)
                        {
                            dirStack.Clear();
                            return;
                        }

                        if (!MatchesFilter(filePath, filter))
                        {
                            continue;
                        }

                        if (!TryReadFileMetadata(filePath, out long writeTicks, out long creationTicks, out long length, out bool exists))
                        {
                            if (exists && tracked.TryGetValue(filePath, out TrackedFileState existing))
                            {
                                existing.SeenThisScan = true;
                                tracked[filePath] = existing;
                            }

                            continue;
                        }

                        ProcessObservedFile(
                            state,
                            in entry,
                            tracked,
                            filePath,
                            writeTicks,
                            creationTicks,
                            length,
                            nowSw,
                            debounceMs,
                            swTicksPerMs,
                            ref hasPending);
                    }

                    foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", shallowOptions))
                    {
                        if (Volatile.Read(ref state->StopRequested) != 0)
                        {
                            dirStack.Clear();
                            return;
                        }

                        string subName = Path.GetFileName(Path.TrimEndingDirectorySeparator(subDir));
                        if (!ShouldSkipSubdirectory(subName, depth, entry.Flags))
                        {
                            dirStack.Push((subDir, depth + 1));
                        }
                    }
                }
                catch (IOException)
                {
                    if (depth == 0)
                    {
                        rootFailed = true;
                        break;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    if (depth == 0)
                    {
                        rootFailed = true;
                        break;
                    }
                }
            }

            dirStack.Clear();
            if (!rootFailed && Volatile.Read(ref state->StopRequested) == 0)
            {
                scanCompleted = true;
            }
        }

        if (!scanCompleted)
        {
            return;
        }

        // Prune files that no longer exist so recreating them later emits a clean change event
        missingKeys.Clear();
        foreach (KeyValuePair<string, TrackedFileState> kvp in tracked)
        {
            if (!kvp.Value.SeenThisScan)
            {
                missingKeys.Add(kvp.Key);
            }
        }

        for (int m = 0; m < missingKeys.Count; m++)
        {
            tracked.Remove(missingKeys[m]);
        }
    }

    private static void ProcessObservedFile(
        AssetWatchState* state,
        in ManagedWatchEntry entry,
        Dictionary<string, TrackedFileState> tracked,
        string fullPath,
        long writeTicks,
        long creationTicks,
        long length,
        long nowSw,
        int debounceMs,
        double swTicksPerMs,
        ref bool hasPending)
    {
        if (!tracked.TryGetValue(fullPath, out TrackedFileState st))
        {
            // Newly created or re-created file
            st = new TrackedFileState
            {
                LastWriteUtcTicks = -1,
                CreationUtcTicks = -1,
                FileLength = -1,
                HasPendingChange = true,
                PendingSinceStopwatchTicks = nowSw,
                PendingWriteUtcTicks = writeTicks,
                PendingCreationUtcTicks = creationTicks,
                PendingFileLength = length,
                SeenThisScan = true,
            };

            if (debounceMs <= 0 && IsFileReadable(fullPath))
            {
                st.LastWriteUtcTicks = writeTicks;
                st.CreationUtcTicks = creationTicks;
                st.FileLength = length;
                st.HasPendingChange = false;
                tracked[fullPath] = st;
                EmitChangeEvent(state, in entry, fullPath, writeTicks, length);
                return;
            }

            tracked[fullPath] = st;
            hasPending = true;
            return;
        }

        st.SeenThisScan = true;

        if (!st.HasPendingChange)
        {
            if (writeTicks != st.LastWriteUtcTicks ||
                creationTicks != st.CreationUtcTicks ||
                length != st.FileLength)
            {
                if (debounceMs <= 0 && IsFileReadable(fullPath))
                {
                    st.LastWriteUtcTicks = writeTicks;
                    st.CreationUtcTicks = creationTicks;
                    st.FileLength = length;
                    tracked[fullPath] = st;
                    EmitChangeEvent(state, in entry, fullPath, writeTicks, length);
                    return;
                }

                st.HasPendingChange = true;
                st.PendingSinceStopwatchTicks = nowSw;
                st.PendingWriteUtcTicks = writeTicks;
                st.PendingCreationUtcTicks = creationTicks;
                st.PendingFileLength = length;
                tracked[fullPath] = st;
                hasPending = true;
                return;
            }

            tracked[fullPath] = st;
            return;
        }

        // Pending change already recorded: reset debounce window if file metadata is still changing
        if (writeTicks != st.PendingWriteUtcTicks ||
            creationTicks != st.PendingCreationUtcTicks ||
            length != st.PendingFileLength)
        {
            st.PendingSinceStopwatchTicks = nowSw;
            st.PendingWriteUtcTicks = writeTicks;
            st.PendingCreationUtcTicks = creationTicks;
            st.PendingFileLength = length;
            tracked[fullPath] = st;
            hasPending = true;
            return;
        }

        double elapsedMs = (nowSw - st.PendingSinceStopwatchTicks) / swTicksPerMs;
        if (elapsedMs >= debounceMs && IsFileReadable(fullPath))
        {
            st.LastWriteUtcTicks = st.PendingWriteUtcTicks;
            st.CreationUtcTicks = st.PendingCreationUtcTicks;
            st.FileLength = st.PendingFileLength;
            st.HasPendingChange = false;
            tracked[fullPath] = st;
            EmitChangeEvent(state, in entry, fullPath, st.LastWriteUtcTicks, st.FileLength);
            return;
        }

        tracked[fullPath] = st;
        hasPending = true;
    }

    private static void EmitChangeEvent(
        AssetWatchState* state,
        in ManagedWatchEntry entry,
        string fullPath,
        long writeTicks,
        long fileLength)
    {
        string relativePath = entry.IsDirectory && !string.IsNullOrEmpty(entry.RootPath)
            ? Path.GetRelativePath(entry.RootPath, fullPath).Replace('\\', '/')
            : Path.GetFileName(fullPath);

        if ((Encoding.UTF8.GetByteCount(fullPath) > FixedString256.MaxBytes ||
             Encoding.UTF8.GetByteCount(relativePath) > FixedString256.MaxBytes) &&
            state->Log != null &&
            Volatile.Read(ref state->Log->Active) != 0)
        {
            LogSystem.Warn(state->Log, $"AssetWatchSystem truncated watch event path exceeding {FixedString256.MaxBytes} UTF-8 bytes: '{fullPath}'");
        }

        var ev = new AssetWatchEvent
        {
            Watch = entry.Handle,
            UserTag = entry.UserTag,
            PathHash = StringId.Hash(fullPath.AsSpan()),
            FullPath = FixedString256.From(fullPath.AsSpan()),
            RelativePath = FixedString256.From(relativePath.AsSpan()),
            LastWriteUtcTicks = writeTicks,
            FileLength = fileLength,
        };

        EnqueueEvent(state, in ev);
    }

    private static void CaptureSingleFileBaseline(string fullPath, Dictionary<string, TrackedFileState> tracked)
    {
        if (TryReadFileMetadata(fullPath, out long writeTicks, out long creationTicks, out long length, out _))
        {
            tracked[fullPath] = new TrackedFileState
            {
                LastWriteUtcTicks = writeTicks,
                CreationUtcTicks = creationTicks,
                FileLength = length,
                HasPendingChange = false,
                SeenThisScan = true,
            };
        }
    }

    private static bool ShouldSkipSubdirectory(string dirName, int parentDepth, AssetWatchFlags flags)
    {
        if (string.IsNullOrEmpty(dirName))
        {
            return false;
        }

        if ((flags & AssetWatchFlags.SkipBuildAndHiddenDirs) != 0)
        {
            if ((dirName[0] == '.' &&
                 !dirName.Equals(".", StringComparison.Ordinal) &&
                 !dirName.Equals("..", StringComparison.Ordinal)) ||
                dirName.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("dist", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (parentDepth == 0 && (flags & AssetWatchFlags.SkipTopLevelBundlesAndBuild) != 0)
        {
            if (dirName.Equals("bundles", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("build", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void CaptureDirectoryBaseline(
        string rootDir,
        string filter,
        bool recursive,
        AssetWatchFlags flags,
        Dictionary<string, TrackedFileState> tracked)
    {
        if (!Directory.Exists(rootDir))
        {
            return;
        }

        if (!recursive || flags == AssetWatchFlags.None)
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = recursive,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
            };

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(rootDir, "*", enumOptions))
                {
                    if (!MatchesFilter(filePath, filter))
                    {
                        continue;
                    }

                    if (TryReadFileMetadata(filePath, out long writeTicks, out long creationTicks, out long length, out _))
                    {
                        tracked[filePath] = new TrackedFileState
                        {
                            LastWriteUtcTicks = writeTicks,
                            CreationUtcTicks = creationTicks,
                            FileLength = length,
                            HasPendingChange = false,
                            SeenThisScan = true,
                        };
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return;
        }

        var shallowOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
        };

        var dirStack = new Stack<(string Dir, int Depth)>(16);
        dirStack.Push((rootDir, 0));

        while (dirStack.Count > 0)
        {
            (string currentDir, int depth) = dirStack.Pop();
            try
            {
                foreach (string filePath in Directory.EnumerateFiles(currentDir, "*", shallowOptions))
                {
                    if (!MatchesFilter(filePath, filter))
                    {
                        continue;
                    }

                    if (TryReadFileMetadata(filePath, out long writeTicks, out long creationTicks, out long length, out _))
                    {
                        tracked[filePath] = new TrackedFileState
                        {
                            LastWriteUtcTicks = writeTicks,
                            CreationUtcTicks = creationTicks,
                            FileLength = length,
                            HasPendingChange = false,
                            SeenThisScan = true,
                        };
                    }
                }

                foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", shallowOptions))
                {
                    string subName = Path.GetFileName(Path.TrimEndingDirectorySeparator(subDir));
                    if (!ShouldSkipSubdirectory(subName, depth, flags))
                    {
                        dirStack.Push((subDir, depth + 1));
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool TryReadFileMetadata(
        string path,
        out long writeTicks,
        out long creationTicks,
        out long length,
        out bool exists)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                writeTicks = 0;
                creationTicks = 0;
                length = 0;
                exists = false;
                return false;
            }

            writeTicks = info.LastWriteTimeUtc.Ticks;
            creationTicks = info.CreationTimeUtc.Ticks;
            length = info.Length;
            exists = true;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            writeTicks = 0;
            creationTicks = 0;
            length = 0;
            exists = false;
            return false;
        }
        catch
        {
            writeTicks = 0;
            creationTicks = 0;
            length = 0;
            exists = true;
            return false;
        }
    }

    private static bool IsFileReadable(string path)
    {
        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeExtensionFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return string.Empty;
        }

        string trimmed = filter.Trim();
        if (trimmed == "*" || trimmed == "*.*")
        {
            return string.Empty;
        }

        if (trimmed.StartsWith("*", StringComparison.Ordinal))
        {
            trimmed = trimmed.Substring(1);
        }

        if (trimmed.Length > 0 && trimmed[0] != '.')
        {
            trimmed = "." + trimmed;
        }

        return trimmed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesFilter(string filePath, string normalizedFilter)
    {
        if (string.IsNullOrEmpty(normalizedFilter))
        {
            return true;
        }

        return filePath.EndsWith(normalizedFilter, StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AcquireSpinLock(ref int lockWord)
    {
        if (Interlocked.Exchange(ref lockWord, 1) == 0)
        {
            return;
        }

        int spins = 0;
        while (Interlocked.Exchange(ref lockWord, 1) != 0)
        {
            if (++spins < 32)
            {
                Thread.SpinWait(16);
            }
            else
            {
                Thread.Yield();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReleaseSpinLock(ref int lockWord) => Volatile.Write(ref lockWord, 0);
}
