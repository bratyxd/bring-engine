using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Threading;
using BringEngine.Simulation.Input;

namespace BringEngine.Networking;

/// <summary>
/// Configuration and coordinate calibration settings for a TUIO 1.1 UDP receiver.
/// Calibration order: NaN/Inf sanitize -&gt; ROI crop ([MinX..MaxX], [MinY..MaxY] -&gt; [0..1])
/// -&gt; SwapXY -&gt; FlipX/FlipY -&gt; optional ClampToUnitRect.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TuioConfig
{
    public byte BindLoopbackOnly;
    public byte FlipX;
    public byte FlipY;
    public byte SwapXY;
    public byte ClampToUnitRect;
    public float MinX;
    public float MinY;
    public float MaxX;
    public float MaxY;

    public TuioConfig()
    {
        BindLoopbackOnly = 0;
        FlipX = 0;
        FlipY = 0;
        SwapXY = 0;
        ClampToUnitRect = 1;
        MinX = 0f;
        MinY = 0f;
        MaxX = 1f;
        MaxY = 1f;
    }

    public static TuioConfig Default => new TuioConfig();

    public static TuioConfig Loopback => new TuioConfig
    {
        BindLoopbackOnly = 1,
    };
}

/// <summary>
/// TUIO 1.1 <c>/tuio/2Dcur</c> active pointer/cursor sample (touch, LiDAR foot/hand blob, optical tracking point).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TuioCursor
{
    public int SessionId;
    public float X;
    public float Y;
    public float VelocityX;
    public float VelocityY;
    public float Acceleration;
}

/// <summary>
/// TUIO 1.1 <c>/tuio/2Dobj</c> active tangible marker/puck sample (fiducials on interactive tables).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TuioObject
{
    public int SessionId;
    public int ClassId;
    public float X;
    public float Y;
    public float Angle;
    public float VelocityX;
    public float VelocityY;
    public float RotationVelocity;
    public float Acceleration;
    public float RotationAcceleration;
}

/// <summary>
/// Per-receiver diagnostic counters and last applied TUIO frame metadata (zero GC).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TuioStats
{
    public ulong PacketsReceived;
    public ulong FramesCommitted;
    public ulong DroppedStaleFseq;
    public ulong MalformedPackets;
    public ulong MailboxOverwrites;
    public int ActiveCursorCount;
    public int ActiveObjectCount;
    public int LastFseq;
    public int LastCursorFseq;
    public int LastObjectFseq;
    public FixedString64 Source;
}

[InlineArray(TuioSystem.MaxCursors)]
internal struct TuioCursorBuffer
{
    private TuioCursor _element0;
}

[InlineArray(TuioSystem.MaxObjects)]
internal struct TuioObjectBuffer
{
    private TuioObject _element0;
}

[InlineArray(TuioSystem.MaxCursors)]
internal struct TuioCursorIdBuffer
{
    private int _element0;
}

[InlineArray(TuioSystem.MaxObjects)]
internal struct TuioObjectIdBuffer
{
    private int _element0;
}

/// <summary>
/// Self-contained unmanaged parser state for zero-GC binary OSC 1.0 + TUIO 1.1 decoding.
/// Can be driven directly via <see cref="TuioSystem.ProcessPacket"/> in headless tests without sockets,
/// or owned internally by each active UDP receiver slot.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TuioParserState
{
    internal TuioCursorBuffer ActiveCursors;
    internal int ActiveCursorCount;

    internal TuioObjectBuffer ActiveObjects;
    internal int ActiveObjectCount;

    internal TuioCursorBuffer StagedCursors;
    internal int StagedCursorCount;
    internal TuioCursorIdBuffer StagedCursorAliveIds;
    internal int StagedCursorAliveCount;
    internal byte HasStagedCursorAlive;
    internal FixedString64 StagedCursorSource;
    internal byte HasStagedCursorSource;

    internal TuioObjectBuffer StagedObjects;
    internal int StagedObjectCount;
    internal TuioObjectIdBuffer StagedObjectAliveIds;
    internal int StagedObjectAliveCount;
    internal byte HasStagedObjectAlive;
    internal FixedString64 StagedObjectSource;
    internal byte HasStagedObjectSource;

    internal int LastCursorOrderedFseq;
    internal byte HasCursorOrderedFseq;
    internal int LastObjectOrderedFseq;
    internal byte HasObjectOrderedFseq;

    public TuioStats Stats;

    public readonly int CursorCount => ActiveCursorCount;
    public readonly int ObjectCount => ActiveObjectCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TuioFrameSnapshot
{
    public TuioCursorBuffer Cursors;
    public int CursorCount;
    public TuioObjectBuffer Objects;
    public int ObjectCount;
    public TuioStats Stats;
}

[InlineArray(TuioSystem.MailboxCapacity)]
internal struct TuioSnapshotRingBuffer
{
    private TuioFrameSnapshot _element0;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TuioReceiverRuntime
{
    public TuioParserState Parser;
    public TuioSnapshotRingBuffer Mailbox;
    public int RingHead;
    public int RingTail;
    public CachePaddedInt MailboxLock;
    public TuioFrameSnapshot PolledSnapshot;

    public CachePaddedLong LivePacketsReceived;
    public CachePaddedLong LiveFramesCommitted;
    public CachePaddedLong LiveDroppedStaleFseq;
    public CachePaddedLong LiveMalformedPackets;
    public CachePaddedLong LiveMailboxOverwrites;

    public fixed byte ReceiveBuffer[TuioSystem.MaxPacketBytes];
}

[StructLayout(LayoutKind.Sequential)]
internal struct TuioPoolHeader
{
    public int ShuttingDown;
    public int StopClaimed;
    public int StopCompleted;
    public CachePaddedInt InFlightCalls;
    public CachePaddedInt InFlightLifecycle;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TuioReceiverSlot
{
    public TuioReceiverRuntime* Runtime;
    public LogState* Log;
    public TuioConfig Config;
    public uint Generation;
    public int Active; // 0 = Free, 1 = Active, 2 = Starting/Stopping
    public int StopRequested;
    public int StopClaimed; // 0 = Unclaimed, 1 = Claimed by StopReceiver or Shutdown
    public int PoolSlot;
    public int SlotIndex;
    public int ReceiverThreadId;
    public CachePaddedInt InFlightCalls;
    public ushort RequestedPort;
    public ushort BoundPort;
}

/// <summary>
/// Unmanaged TUIO 1.1 UDP receiver pool header.
/// Receiver slot metadata is allocated inside the caller's <see cref="LinearArena"/> so background threads
/// only ever reference stable pinned native memory even if <see cref="TuioState"/> lives on the stack.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TuioState
{
    public const int DefaultMaxReceivers = 8;
    public const ushort DefaultPort = 3333;

    internal TuioReceiverSlot* Receivers;
    internal TuioPoolHeader* Header;
    public int MaxReceivers;
    public int PoolSlot;
    public LogState* Log;
    public byte Initialized;
}

/// <summary>
/// Zone-1 zero-OOP, zero-GC TUIO 1.1 / OSC 1.0 UDP input bridge for interactive walls, floors,
/// LiDAR trackers, optical cameras, and multi-touch tangible tables.
/// - Generational handles (<see cref="TuioReceiverHandle"/>) for multiple concurrent UDP receivers.
/// - Quarantined dedicated background receiver thread (<c>BringEngine.TuioReceiver</c>) per active receiver
///   reading into a pre-allocated native buffer with zero per-packet GC allocations.
/// - Native ring-buffer snapshot mailbox drained on the Logic Thread with 0 GC via <see cref="Poll"/>.
/// - Pure deterministic binary OSC 1.0 + TUIO 1.1 parser (<c>/tuio/2Dcur</c> and <c>/tuio/2Dobj</c>)
///   callable headlessly via <see cref="ProcessPacket"/>.
/// </summary>
public static unsafe class TuioSystem
{
    public const int MaxCursors = 64;
    public const int MaxObjects = 64;
    public const int MaxBundleDepth = 8;
    public const int MaxPacketBytes = 65536;
    public const ushort DefaultPort = 3333;

    /// <summary>
    /// Base non-zero <see cref="TouchPoint.TouchDeviceId"/> namespace (<c>"TUIO" &lt;&lt; 32</c>) used when
    /// <c>touchDeviceId == 0</c> so TUIO contacts never collide with SDL touch devices or synthetic IDs.
    /// </summary>
    public const long DefaultTouchDeviceId = 0x5455_494F_0000_0000L;

    internal const int MailboxCapacity = 4;
    private const int MailboxMask = MailboxCapacity - 1;
    private const int MaxInstances = 8;
    private const int MaxReceiversLimit = 32;
    private const int ReceiveTimeoutMs = 50;
    private const float RoiMinSpan = 1e-6f;

    private struct ManagedReceiverEntry
    {
        public Socket? Socket;
        public Thread? ReceiverThread;
    }

    private struct ManagedTuioPool
    {
        public bool InUse;
        public object? SlotLock;
        public ManagedReceiverEntry[]? Receivers;
    }

    private static readonly ManagedTuioPool[] s_pools = new ManagedTuioPool[MaxInstances];
    private static readonly object s_poolLock = new();

    // =========================================================================
    // LIFECYCLE & RECEIVER MANAGEMENT
    // =========================================================================

    /// <summary>
    /// Initializes a <see cref="TuioState"/> by allocating its receiver slot table in <paramref name="arena"/>.
    /// Call <see cref="Shutdown"/> cleanly before stopping <see cref="LogSystem"/> and disposing <paramref name="arena"/>.
    /// </summary>
    public static void Init(
        ref TuioState state,
        ref LinearArena arena,
        LogState* log = null,
        int maxReceivers = TuioState.DefaultMaxReceivers)
    {
        if (state.Initialized != 0)
        {
            throw new InvalidOperationException("TuioSystem is already initialized for this state.");
        }

        if (maxReceivers < 1)
        {
            maxReceivers = 1;
        }

        if (maxReceivers > MaxReceiversLimit)
        {
            maxReceivers = MaxReceiversLimit;
        }

        object slotLock = new object();
        var entries = new ManagedReceiverEntry[maxReceivers];

        int poolSlot = -1;
        lock (s_poolLock)
        {
            for (int i = 0; i < MaxInstances; i++)
            {
                if (!s_pools[i].InUse)
                {
                    s_pools[i].InUse = true;
                    s_pools[i].SlotLock = slotLock;
                    s_pools[i].Receivers = entries;
                    poolSlot = i;
                    break;
                }
            }
        }

        if (poolSlot < 0)
        {
            throw new InvalidOperationException("Maximum concurrent TuioState instances exceeded.");
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            TuioPoolHeader* header = arena.Alloc<TuioPoolHeader>(1, 64);
            *header = default;

            TuioReceiverSlot* slots = arena.Alloc<TuioReceiverSlot>(maxReceivers, 64);
            for (int i = 0; i < maxReceivers; i++)
            {
                slots[i] = default;
                slots[i].Generation = 1;
                slots[i].Active = 0;
                slots[i].StopClaimed = 0;
                slots[i].PoolSlot = poolSlot;
                slots[i].SlotIndex = i;
                slots[i].Log = log;
            }

            state = default;
            state.Receivers = slots;
            state.Header = header;
            state.MaxReceivers = maxReceivers;
            state.PoolSlot = poolSlot;
            state.Log = log;
            state.Initialized = 1;
        }
        catch
        {
            state = default;
            arena.Rollback(mark);
            lock (s_poolLock)
            {
                s_pools[poolSlot] = default;
            }

            throw;
        }

        LogSystem.Info(log, $"TuioSystem initialized (maxReceivers={maxReceivers})");
    }

    /// <summary>
    /// Binds a UDP socket on <paramref name="port"/> (pass <c>0</c> for an OS-assigned ephemeral port),
    /// starts a quarantined <c>BringEngine.TuioReceiver</c> background thread, and returns its generational handle.
    /// Returns <see cref="TuioReceiverHandle.Invalid"/> on pool exhaustion or bind failure.
    /// </summary>
    public static TuioReceiverHandle StartReceiver(
        ref TuioState state,
        ushort port = DefaultPort,
        in TuioConfig config = default)
    {
        TuioPoolHeader* header = state.Header;
        TuioReceiverSlot* slots = state.Receivers;
        int maxReceivers = state.MaxReceivers;
        int poolSlot = state.PoolSlot;
        LogState* log = state.Log;

        if (state.Initialized == 0 || slots == null || header == null || (uint)poolSlot >= MaxInstances)
        {
            return TuioReceiverHandle.Invalid;
        }

        if (Volatile.Read(ref header->ShuttingDown) != 0)
        {
            return TuioReceiverHandle.Invalid;
        }

        Interlocked.Increment(ref header->InFlightLifecycle.Value);
        try
        {
            if (Volatile.Read(ref header->ShuttingDown) != 0)
            {
                return TuioReceiverHandle.Invalid;
            }

            object? slotLock;
            ManagedReceiverEntry[]? entries;
            lock (s_poolLock)
            {
                if (!s_pools[poolSlot].InUse)
                {
                    return TuioReceiverHandle.Invalid;
                }

                slotLock = s_pools[poolSlot].SlotLock;
                entries = s_pools[poolSlot].Receivers;
            }

            if (slotLock == null || entries == null)
            {
                return TuioReceiverHandle.Invalid;
            }

            TuioConfig effConfig = NormalizeConfig(in config);
            int slotIdx = -1;
            uint generation = 0;

            lock (slotLock)
            {
                if (Volatile.Read(ref header->ShuttingDown) != 0)
                {
                    return TuioReceiverHandle.Invalid;
                }

                for (int i = 0; i < maxReceivers; i++)
                {
                    if (Volatile.Read(ref slots[i].Active) == 0 && Volatile.Read(ref slots[i].StopClaimed) == 0)
                    {
                        TuioReceiverSlot* candidate = slots + i;
                        uint nextGen = HandlePacking.NextGeneration(candidate->Generation);
                        candidate->Generation = nextGen;
                        candidate->Config = effConfig;
                        candidate->RequestedPort = port;
                        candidate->BoundPort = 0;
                        candidate->ReceiverThreadId = 0;
                        candidate->Log = log;
                        candidate->PoolSlot = poolSlot;
                        candidate->SlotIndex = i;
                        Volatile.Write(ref *(nint*)&candidate->Runtime, nint.Zero);
                        Volatile.Write(ref candidate->StopClaimed, 0);
                        Volatile.Write(ref candidate->StopRequested, 0);
                        Volatile.Write(ref candidate->Active, 2); // Starting
                        slotIdx = i;
                        generation = nextGen;
                        break;
                    }
                }
            }

            if (slotIdx < 0)
            {
                LogSystem.Warn(log, $"TuioSystem receiver pool full (maxReceivers={maxReceivers}, requestedPort={port})");
                return TuioReceiverHandle.Invalid;
            }

            TuioReceiverSlot* slot = slots + slotIdx;
            TuioReceiverHandle handle = TuioReceiverHandle.Create((uint)slotIdx, generation);
            TuioReceiverRuntime* runtime = null;
            Socket? socket = null;
            ushort boundPort = 0;
            bool started = false;

            try
            {
                runtime = (TuioReceiverRuntime*)NativeMemoryTracker.AlignedAllocZeroed((nuint)sizeof(TuioReceiverRuntime), 64);

                IPAddress bindIp = effConfig.BindLoopbackOnly != 0 ? IPAddress.Loopback : IPAddress.Any;
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.ReceiveTimeout = ReceiveTimeoutMs;
                socket.Bind(new IPEndPoint(bindIp, port));

                if (socket.LocalEndPoint is IPEndPoint localEp)
                {
                    boundPort = (ushort)localEp.Port;
                }

                var thread = new Thread(ReceiverThreadEntry)
                {
                    Name = "BringEngine.TuioReceiver",
                    IsBackground = true,
                };

                lock (slotLock)
                {
                    if (Volatile.Read(ref header->ShuttingDown) != 0 || Volatile.Read(ref slot->StopRequested) != 0)
                    {
                        Volatile.Write(ref slot->StopRequested, 1);
                        Volatile.Write(ref *(nint*)&slot->Runtime, nint.Zero);
                        slot->BoundPort = 0;
                        slot->RequestedPort = 0;
                        slot->ReceiverThreadId = 0;
                        entries[slotIdx] = default;
                        Volatile.Write(ref slot->StopClaimed, 0);
                        Volatile.Write(ref slot->Active, 0);
                    }
                    else
                    {
                        Volatile.Write(ref *(nint*)&slot->Runtime, (nint)runtime);
                        slot->BoundPort = boundPort;
                        Volatile.Write(ref slot->ReceiverThreadId, thread.ManagedThreadId);
                        entries[slotIdx].Socket = socket;
                        entries[slotIdx].ReceiverThread = thread;
                        Thread.MemoryBarrier();
                        try
                        {
                            thread.Start((nint)slot);
                            Volatile.Write(ref slot->Active, 1);
                            started = true;
                        }
                        catch
                        {
                            Volatile.Write(ref slot->StopRequested, 1);
                            Volatile.Write(ref *(nint*)&slot->Runtime, nint.Zero);
                            slot->BoundPort = 0;
                            slot->RequestedPort = 0;
                            slot->ReceiverThreadId = 0;
                            entries[slotIdx] = default;
                            Volatile.Write(ref slot->StopClaimed, 0);
                            Volatile.Write(ref slot->Active, 0);
                            throw;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                lock (slotLock)
                {
                    Volatile.Write(ref slot->StopRequested, 1);
                    Volatile.Write(ref *(nint*)&slot->Runtime, nint.Zero);
                    slot->BoundPort = 0;
                    slot->RequestedPort = 0;
                    slot->ReceiverThreadId = 0;
                    entries[slotIdx] = default;
                    Volatile.Write(ref slot->StopClaimed, 0);
                    Volatile.Write(ref slot->Active, 0);
                }

                CloseSocketSafe(socket);

                if (runtime != null)
                {
                    NativeMemoryTracker.AlignedFree(runtime, (nuint)sizeof(TuioReceiverRuntime));
                }

                ReadOnlySpan<char> bindLabel = effConfig.BindLoopbackOnly != 0 ? "127.0.0.1" : "0.0.0.0";
                LogSystem.Error(log, $"{handle} start failed on {bindLabel}:{port}: {ex.Message}");
                return TuioReceiverHandle.Invalid;
            }

            if (!started)
            {
                CloseSocketSafe(socket);
                if (runtime != null)
                {
                    NativeMemoryTracker.AlignedFree(runtime, (nuint)sizeof(TuioReceiverRuntime));
                }

                return TuioReceiverHandle.Invalid;
            }

            ReadOnlySpan<char> addrLabel = effConfig.BindLoopbackOnly != 0 ? "127.0.0.1" : "0.0.0.0";
            LogSystem.Info(log, $"{handle} started on {addrLabel}:{boundPort} (requestedPort={port})");
            return handle;
        }
        finally
        {
            Interlocked.Decrement(ref header->InFlightLifecycle.Value);
        }
    }

    /// <summary>
    /// Returns the actual UDP port bound by the receiver (useful when started with <c>port = 0</c>), or <c>0</c> if inactive/invalid.
    /// Allocates 0 GC bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort GetBoundPort(in TuioState state, TuioReceiverHandle handle)
    {
        if (!TryEnterReaderSlot(in state, handle, out TuioPoolHeader* header, out TuioReceiverSlot* slot, out _))
        {
            return 0;
        }

        try
        {
            return slot->BoundPort;
        }
        finally
        {
            ExitReaderSlot(header, slot);
        }
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="handle"/> refers to an active TUIO receiver slot.
    /// Allocates 0 GC bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsActive(in TuioState state, TuioReceiverHandle handle)
    {
        if (!TryEnterReaderSlot(in state, handle, out TuioPoolHeader* header, out TuioReceiverSlot* slot, out _))
        {
            return false;
        }

        ExitReaderSlot(header, slot);
        return true;
    }

    /// <summary>
    /// Drains the native mailbox for <paramref name="handle"/> on the Logic Thread and promotes the newest
    /// committed TUIO frame snapshot to the active polled state.
    /// Returns <c>true</c> if at least one new TUIO frame arrived since the last <see cref="Poll"/> call.
    /// Allocates 0 GC bytes.
    /// </summary>
    public static bool Poll(ref TuioState state, TuioReceiverHandle handle)
    {
        if (!TryEnterReaderSlot(in state, handle, out TuioPoolHeader* header, out TuioReceiverSlot* slot, out TuioReceiverRuntime* rt))
        {
            return false;
        }

        try
        {
            bool hasNewFrame = false;
            AcquireSpinLock(ref rt->MailboxLock.Value);
            if (rt->RingHead != rt->RingTail)
            {
                int latestIndex = unchecked(rt->RingTail - 1) & MailboxMask;
                CopySnapshot(in rt->Mailbox[latestIndex], ref rt->PolledSnapshot);
                rt->RingHead = rt->RingTail;
                hasNewFrame = true;
            }

            ReleaseSpinLock(ref rt->MailboxLock.Value);
            return hasNewFrame;
        }
        finally
        {
            ExitReaderSlot(header, slot);
        }
    }

    /// <summary>
    /// Copies the receiver's latest polled <c>/tuio/2Dcur</c> cursors into <paramref name="destination"/>.
    /// Returns the number of cursors copied. Allocates 0 GC bytes.
    /// </summary>
    public static int GetCursors(in TuioState state, TuioReceiverHandle handle, Span<TuioCursor> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (!TryEnterReaderSlot(in state, handle, out TuioPoolHeader* header, out TuioReceiverSlot* slot, out TuioReceiverRuntime* rt))
        {
            return 0;
        }

        try
        {
            return CopyCursors(in rt->PolledSnapshot.Cursors, rt->PolledSnapshot.CursorCount, destination);
        }
        finally
        {
            ExitReaderSlot(header, slot);
        }
    }

    /// <summary>
    /// Copies the receiver's latest polled <c>/tuio/2Dobj</c> objects into <paramref name="destination"/>.
    /// Returns the number of objects copied. Allocates 0 GC bytes.
    /// </summary>
    public static int GetObjects(in TuioState state, TuioReceiverHandle handle, Span<TuioObject> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (!TryEnterReaderSlot(in state, handle, out TuioPoolHeader* header, out TuioReceiverSlot* slot, out TuioReceiverRuntime* rt))
        {
            return 0;
        }

        try
        {
            return CopyObjects(in rt->PolledSnapshot.Objects, rt->PolledSnapshot.ObjectCount, destination);
        }
        finally
        {
            ExitReaderSlot(header, slot);
        }
    }

    /// <summary>
    /// Returns live receiver packet statistics combined with the latest polled snapshot metadata.
    /// Allocates 0 GC bytes.
    /// </summary>
    public static TuioStats GetStats(in TuioState state, TuioReceiverHandle handle)
    {
        if (!TryEnterReaderSlot(in state, handle, out TuioPoolHeader* header, out TuioReceiverSlot* slot, out TuioReceiverRuntime* rt))
        {
            return default;
        }

        try
        {
            TuioStats stats = rt->PolledSnapshot.Stats;
            stats.PacketsReceived = (ulong)Volatile.Read(ref rt->LivePacketsReceived.Value);
            stats.FramesCommitted = (ulong)Volatile.Read(ref rt->LiveFramesCommitted.Value);
            stats.DroppedStaleFseq = (ulong)Volatile.Read(ref rt->LiveDroppedStaleFseq.Value);
            stats.MalformedPackets = (ulong)Volatile.Read(ref rt->LiveMalformedPackets.Value);
            stats.MailboxOverwrites = (ulong)Volatile.Read(ref rt->LiveMailboxOverwrites.Value);
            return stats;
        }
        finally
        {
            ExitReaderSlot(header, slot);
        }
    }

    /// <summary>
    /// Stops the receiver referenced by <paramref name="handle"/>, closes its UDP socket, joins its background thread,
    /// frees its native runtime buffers, and invalidates <paramref name="handle"/>. Idempotent.
    /// </summary>
    public static void StopReceiver(ref TuioState state, TuioReceiverHandle handle)
    {
        TuioPoolHeader* header = state.Header;
        TuioReceiverSlot* slots = state.Receivers;
        int maxReceivers = state.MaxReceivers;
        int poolSlot = state.PoolSlot;
        LogState* log = state.Log;

        if (state.Initialized == 0 || slots == null || header == null || !handle.IsValid)
        {
            return;
        }

        uint idx = handle.Index;
        if (idx >= (uint)maxReceivers || (uint)poolSlot >= MaxInstances)
        {
            return;
        }

        if (Volatile.Read(ref header->ShuttingDown) != 0)
        {
            return;
        }

        Interlocked.Increment(ref header->InFlightLifecycle.Value);
        try
        {
            if (Volatile.Read(ref header->ShuttingDown) != 0)
            {
                return;
            }

            object? slotLock;
            ManagedReceiverEntry[]? entries;
            lock (s_poolLock)
            {
                if (!s_pools[poolSlot].InUse)
                {
                    return;
                }

                slotLock = s_pools[poolSlot].SlotLock;
                entries = s_pools[poolSlot].Receivers;
            }

            if (slotLock == null || entries == null)
            {
                return;
            }

            TuioReceiverSlot* slot = slots + idx;
            Socket? socketToClose = null;
            Thread? threadToJoin = null;
            TuioReceiverRuntime* runtimeToFree = null;
            ushort boundPort = 0;

            lock (slotLock)
            {
                if (Volatile.Read(ref slot->Active) != 1 ||
                    Volatile.Read(ref slot->Generation) != handle.Generation ||
                    Volatile.Read(ref slot->StopClaimed) != 0)
                {
                    return;
                }

                Volatile.Write(ref slot->StopClaimed, 1);
                Volatile.Write(ref slot->Active, 2); // Stopping
                Volatile.Write(ref slot->StopRequested, 1);
                uint nextGen = HandlePacking.NextGeneration(slot->Generation);
                Volatile.Write(ref slot->Generation, nextGen);

                // Transfer sole ownership of socket and native runtime atomically under slotLock
                socketToClose = entries[idx].Socket;
                entries[idx].Socket = null;
                threadToJoin = entries[idx].ReceiverThread;
                runtimeToFree = (TuioReceiverRuntime*)Volatile.Read(ref *(nint*)&slot->Runtime);
                Volatile.Write(ref *(nint*)&slot->Runtime, nint.Zero);
                boundPort = slot->BoundPort;
            }

            Thread.MemoryBarrier();
            bool threadExited = JoinReceiverThreadGracefully(threadToJoin, socketToClose);

            while (Volatile.Read(ref slot->InFlightCalls.Value) > 0)
            {
                Thread.Yield();
            }

            ulong packets = 0;
            ulong frames = 0;
            ulong stale = 0;
            ulong malformed = 0;
            if (runtimeToFree != null)
            {
                packets = (ulong)Volatile.Read(ref runtimeToFree->LivePacketsReceived.Value);
                frames = (ulong)Volatile.Read(ref runtimeToFree->LiveFramesCommitted.Value);
                stale = (ulong)Volatile.Read(ref runtimeToFree->LiveDroppedStaleFseq.Value);
                malformed = (ulong)Volatile.Read(ref runtimeToFree->LiveMalformedPackets.Value);
            }

            lock (slotLock)
            {
                if (threadExited)
                {
                    entries[idx] = default;
                    if (runtimeToFree != null)
                    {
                        NativeMemoryTracker.AlignedFree(runtimeToFree, (nuint)sizeof(TuioReceiverRuntime));
                    }

                    slot->BoundPort = 0;
                    slot->RequestedPort = 0;
                    slot->ReceiverThreadId = 0;
                    Volatile.Write(ref slot->StopClaimed, 0);
                    Volatile.Write(ref slot->Active, 0);
                }
            }

            if (!threadExited)
            {
                LogSystem.Error(
                    log,
                    $"{handle} stop timed out waiting for receiver thread to exit (port={boundPort}); skipping native runtime free to prevent UAF");
                return;
            }

            LogSystem.Info(
                log,
                $"{handle} stopped (port={boundPort}, packets={packets}, frames={frames}, stale={stale}, malformed={malformed})");
        }
        finally
        {
            Interlocked.Decrement(ref header->InFlightLifecycle.Value);
        }
    }

    /// <summary>
    /// Alias for <see cref="StopReceiver"/> following Bring Engine's Zone-1 handle release convention.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Release(ref TuioState state, TuioReceiverHandle handle)
    {
        StopReceiver(ref state, handle);
    }

    /// <summary>
    /// Stops all active TUIO receivers, closes all sockets, joins all background threads, frees all tracked native
    /// allocations, and releases the pool slot. Must be called BEFORE <see cref="LogSystem.Stop"/> and arena disposal.
    /// Idempotent.
    /// </summary>
    public static void Shutdown(ref TuioState state)
    {
        TuioPoolHeader* header = state.Header;
        TuioReceiverSlot* slots = state.Receivers;
        if (state.Initialized == 0 || slots == null || header == null)
        {
            return;
        }

        if (Volatile.Read(ref header->StopCompleted) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref header->StopClaimed, 1, 0) != 0)
        {
            int spins = 0;
            while (Volatile.Read(ref header->StopCompleted) == 0)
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
            int poolSlot = state.PoolSlot;
            int maxReceivers = state.MaxReceivers;
            LogState* log = state.Log;

            Volatile.Write(ref header->ShuttingDown, 1);
            Thread.MemoryBarrier();

            object? slotLock = null;
            ManagedReceiverEntry[]? entries = null;
            if ((uint)poolSlot < MaxInstances)
            {
                lock (s_poolLock)
                {
                    if (s_pools[poolSlot].InUse)
                    {
                        slotLock = s_pools[poolSlot].SlotLock;
                        entries = s_pools[poolSlot].Receivers;
                    }
                }
            }

            int stoppedCount = 0;
            if (slotLock != null && entries != null)
            {
                Socket?[] socketsToClose = new Socket?[maxReceivers];
                Thread?[] threadsToJoin = new Thread?[maxReceivers];
                TuioReceiverRuntime*[] runtimesToFree = new TuioReceiverRuntime*[maxReceivers];
                bool[] claimedSlots = new bool[maxReceivers];

                lock (slotLock)
                {
                    for (int i = 0; i < maxReceivers; i++)
                    {
                        TuioReceiverSlot* slot = slots + i;
                        if (Volatile.Read(ref slot->StopClaimed) != 0)
                        {
                            // Already owned by an in-flight StopReceiver (awaited via InFlightLifecycle below)
                            // or a previously timed-out receiver thread whose runtime was intentionally not freed.
                            continue;
                        }

                        int activeState = Volatile.Read(ref slot->Active);
                        TuioReceiverRuntime* rt = (TuioReceiverRuntime*)Volatile.Read(ref *(nint*)&slot->Runtime);
                        if (activeState != 0 || entries[i].Socket != null || entries[i].ReceiverThread != null || rt != null)
                        {
                            Volatile.Write(ref slot->StopRequested, 1);

                            if (activeState == 2 && entries[i].Socket == null && entries[i].ReceiverThread == null && rt == null)
                            {
                                // Slot is mid-StartReceiver (before socket/runtime publication); StartReceiver
                                // will observe ShuttingDown/StopRequested under slotLock and clean up its own resources.
                                continue;
                            }

                            Volatile.Write(ref slot->StopClaimed, 1);
                            Volatile.Write(ref slot->Active, 2);
                            Volatile.Write(ref slot->Generation, HandlePacking.NextGeneration(slot->Generation));

                            socketsToClose[i] = entries[i].Socket;
                            entries[i].Socket = null;
                            threadsToJoin[i] = entries[i].ReceiverThread;
                            runtimesToFree[i] = rt;
                            Volatile.Write(ref *(nint*)&slot->Runtime, nint.Zero);
                            claimedSlots[i] = true;

                            if (activeState == 1)
                            {
                                stoppedCount++;
                            }
                        }
                    }
                }

                // Grace window: let all receiver threads observe StopRequested via 50ms ReceiveTimeout without throwing
                bool[] threadExited = new bool[maxReceivers];
                long graceStart = Stopwatch.GetTimestamp();
                long graceTicks = (long)((ReceiveTimeoutMs * 4) * (Stopwatch.Frequency / 1000.0));
                for (int i = 0; i < maxReceivers; i++)
                {
                    Thread? thread = threadsToJoin[i];
                    if (thread == null)
                    {
                        threadExited[i] = true;
                        continue;
                    }

                    long remainingTicks = graceTicks - (Stopwatch.GetTimestamp() - graceStart);
                    int remainingMs = remainingTicks > 0
                        ? (int)Math.Max(1L, (remainingTicks * 1000L) / Stopwatch.Frequency)
                        : 1;
                    try
                    {
                        threadExited[i] = thread.Join(remainingMs);
                    }
                    catch
                    {
                        threadExited[i] = !thread.IsAlive;
                    }
                }

                // Only force-close sockets before final join if a thread did not exit during the grace window
                for (int i = 0; i < maxReceivers; i++)
                {
                    if (!threadExited[i])
                    {
                        CloseSocketSafe(socketsToClose[i]);
                    }
                }

                for (int i = 0; i < maxReceivers; i++)
                {
                    Thread? thread = threadsToJoin[i];
                    if (!threadExited[i] && thread != null)
                    {
                        try
                        {
                            threadExited[i] = thread.Join(TimeSpan.FromSeconds(5));
                        }
                        catch
                        {
                            threadExited[i] = !thread.IsAlive;
                        }
                    }

                    CloseSocketSafe(socketsToClose[i]);
                }

                // Wait for any in-flight readers and concurrent StartReceiver/StopReceiver calls before freeing runtimes or pool
                while (Volatile.Read(ref header->InFlightCalls.Value) > 0 ||
                    Volatile.Read(ref header->InFlightLifecycle.Value) > 0)
                {
                    Thread.Yield();
                }

                lock (slotLock)
                {
                    for (int i = 0; i < maxReceivers; i++)
                    {
                        if (!claimedSlots[i])
                        {
                            continue;
                        }

                        TuioReceiverSlot* slot = slots + i;
                        if (threadExited[i])
                        {
                            entries[i] = default;
                            if (runtimesToFree[i] != null)
                            {
                                NativeMemoryTracker.AlignedFree(runtimesToFree[i], (nuint)sizeof(TuioReceiverRuntime));
                            }

                            slot->BoundPort = 0;
                            slot->RequestedPort = 0;
                            slot->ReceiverThreadId = 0;
                            Volatile.Write(ref slot->StopClaimed, 0);
                            Volatile.Write(ref slot->Active, 0);
                        }
                        else
                        {
                            LogSystem.Error(
                                log,
                                $"TuioSystem shutdown timed out waiting for receiver slot {i} thread to exit; skipping native runtime free to prevent UAF");
                        }
                    }
                }
            }
            else
            {
                while (Volatile.Read(ref header->InFlightCalls.Value) > 0 ||
                    Volatile.Read(ref header->InFlightLifecycle.Value) > 0)
                {
                    Thread.Yield();
                }
            }

            if ((uint)poolSlot < MaxInstances)
            {
                lock (s_poolLock)
                {
                    s_pools[poolSlot] = default;
                }
            }

            state.Initialized = 0;
            state.Receivers = null;
            state.Header = null;
            state.MaxReceivers = 0;
            state.PoolSlot = -1;
            state.Log = null;

            LogSystem.Info(log, $"TuioSystem shutdown complete (stoppedReceivers={stoppedCount})");
        }
        finally
        {
            Volatile.Write(ref header->StopCompleted, 1);
        }
    }

    // =========================================================================
    // HEADLESS DETERMINISTIC PARSER HELPERS (0 GC)
    // =========================================================================

    /// <summary>
    /// Parses a raw big-endian OSC 1.0 / TUIO 1.1 datagram (<c>#bundle</c> or single OSC message) into
    /// <paramref name="parserState"/> using calibration <paramref name="config"/>.
    /// Strictly bounds-checked and exception-free; malformed packets fail cleanly and increment
    /// <see cref="TuioStats.MalformedPackets"/> without mutating committed or staged state.
    /// Returns <c>true</c> if at least one TUIO frame (<c>fseq</c>) was committed. Allocates 0 GC bytes.
    /// </summary>
    public static bool ProcessPacket(
        ref TuioParserState parserState,
        ReadOnlySpan<byte> datagram,
        in TuioConfig config = default)
    {
        parserState.Stats.PacketsReceived++;

        if (datagram.IsEmpty || datagram.Length > MaxPacketBytes || (datagram.Length & 3) != 0)
        {
            parserState.Stats.MalformedPackets++;
            return false;
        }

        if (!ValidateOscPacket(datagram, depth: 0))
        {
            parserState.Stats.MalformedPackets++;
            return false;
        }

        TuioConfig effConfig = NormalizeConfig(in config);
        bool committedAny = false;
        DispatchOscPacket(ref parserState, datagram, in effConfig, depth: 0, ref committedAny);
        return committedAny;
    }

    /// <summary>
    /// Copies active <c>/tuio/2Dcur</c> cursors from a standalone <see cref="TuioParserState"/> into <paramref name="destination"/> (0 GC).
    /// </summary>
    public static int GetCursors(in TuioParserState parserState, Span<TuioCursor> destination)
    {
        return CopyCursors(in parserState.ActiveCursors, parserState.ActiveCursorCount, destination);
    }

    /// <summary>
    /// Copies active <c>/tuio/2Dobj</c> tangible objects from a standalone <see cref="TuioParserState"/> into <paramref name="destination"/> (0 GC).
    /// </summary>
    public static int GetObjects(in TuioParserState parserState, Span<TuioObject> destination)
    {
        return CopyObjects(in parserState.ActiveObjects, parserState.ActiveObjectCount, destination);
    }

    /// <summary>
    /// Returns the statistics snapshot from a standalone <see cref="TuioParserState"/> (0 GC).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TuioStats GetStats(in TuioParserState parserState)
    {
        return parserState.Stats;
    }

    /// <summary>
    /// Clears all active cursors, objects, staging state, fseq history, and stats in <paramref name="parserState"/> (0 GC).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ResetParser(ref TuioParserState parserState)
    {
        parserState = default;
    }

    // =========================================================================
    // ZERO-GC TUIO -> INPUTSTATE TOUCH BRIDGE
    // =========================================================================

    /// <summary>
    /// Computes the stable non-zero default <see cref="TouchPoint.TouchDeviceId"/> for a TUIO receiver handle
    /// (<see cref="DefaultTouchDeviceId"/> OR <see cref="TuioReceiverHandle.Raw"/>) so concurrent TUIO receivers
    /// never collide in <see cref="InputState"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long GetDefaultTouchDeviceId(TuioReceiverHandle handle)
    {
        return DefaultTouchDeviceId | handle.Raw;
    }

    /// <summary>
    /// Projects a span of active <see cref="TuioCursor"/> samples into <paramref name="input"/> as
    /// <see cref="TouchSource.Tuio"/> contacts scaled from normalized <c>[0..1]</c> to backing pixels
    /// (<paramref name="pixelWidth"/> x <paramref name="pixelHeight"/>).
    /// Active <see cref="TouchSource.Tuio"/> contacts for the resolved <paramref name="touchDeviceId"/>
    /// whose session ID is no longer in <paramref name="cursors"/> transition cleanly to a 1-frame
    /// <see cref="TouchPhase.Ended"/> release edge. Stationary cursors at unchanged pixel coordinates
    /// preserve <see cref="TouchPhase.Stationary"/>. Never disturbs <see cref="TouchSource.SdlTouch"/>,
    /// <see cref="TouchSource.Synthetic"/>, or other TUIO receiver device IDs. Allocates 0 GC bytes.
    /// Returns the number of active (<see cref="TouchPoint.IsDown"/>) TUIO contacts for the resolved device in <paramref name="input"/>.
    /// </summary>
    public static int ApplyCursorsToInput(
        ReadOnlySpan<TuioCursor> cursors,
        ref InputState input,
        int pixelWidth,
        int pixelHeight,
        long touchDeviceId = 0)
    {
        long resolvedDeviceId = touchDeviceId != 0 ? touchDeviceId : DefaultTouchDeviceId;

        // Pass 1: Transition active TUIO contacts for this device that are no longer present in cursors to Ended
        int existingCount = input.TouchCount;
        if (existingCount > InputState.MaxTouchPoints)
        {
            existingCount = InputState.MaxTouchPoints;
        }

        for (int i = 0; i < existingCount; i++)
        {
            TouchPoint existing = input.GetTouch(i);
            if (!existing.IsDown || existing.Source != TouchSource.Tuio || existing.TouchDeviceId != resolvedDeviceId)
            {
                continue;
            }

            if (!ContainsCursorSessionId(cursors, existing.FingerId))
            {
                input.EndTouch(resolvedDeviceId, existing.FingerId, existing.X, existing.Y, cancelled: false);
            }
        }

        // Pass 2: Upsert each active cursor (preserving Stationary when pixel position & pressure are unchanged)
        for (int i = 0; i < cursors.Length; i++)
        {
            ref readonly TuioCursor cursor = ref cursors[i];
            long fingerId = cursor.SessionId;
            ScaleNormalizedToPixel(cursor.X, cursor.Y, pixelWidth, pixelHeight, out float px, out float py);

            if (input.TryGetTouch(resolvedDeviceId, fingerId, out TouchPoint existing))
            {
                if (existing.Source != TouchSource.Tuio)
                {
                    continue;
                }

                if (existing.Phase == TouchPhase.Cancelled)
                {
                    continue;
                }

                if (existing.IsDown && existing.X == px && existing.Y == py && existing.Pressure == 1f)
                {
                    continue;
                }
            }

            input.UpsertTouch(resolvedDeviceId, fingerId, px, py, pressure: 1f, source: TouchSource.Tuio);
        }

        int finalCount = input.TouchCount;
        if (finalCount > InputState.MaxTouchPoints)
        {
            finalCount = InputState.MaxTouchPoints;
        }

        int activeForDevice = 0;
        for (int i = 0; i < finalCount; i++)
        {
            TouchPoint tp = input.GetTouch(i);
            if (tp.IsDown && tp.Source == TouchSource.Tuio && tp.TouchDeviceId == resolvedDeviceId)
            {
                activeForDevice++;
            }
        }

        return activeForDevice;
    }

    /// <summary>
    /// Projects the latest polled cursors from active TUIO receiver <paramref name="handle"/> into
    /// <paramref name="input"/> with 0 GC allocations. When <paramref name="touchDeviceId"/> is <c>0</c>,
    /// defaults to <see cref="GetDefaultTouchDeviceId"/> so concurrent TUIO receivers never collide.
    /// Returns <c>0</c> without modifying <paramref name="input"/> if <paramref name="handle"/> is invalid or inactive.
    /// </summary>
    public static int ApplyToInput(
        in TuioState state,
        TuioReceiverHandle handle,
        ref InputState input,
        int pixelWidth,
        int pixelHeight,
        long touchDeviceId = 0)
    {
        if (!TryEnterReaderSlot(in state, handle, out TuioPoolHeader* header, out TuioReceiverSlot* slot, out TuioReceiverRuntime* rt))
        {
            return 0;
        }

        try
        {
            int count = rt->PolledSnapshot.CursorCount;
            if (count < 0)
            {
                count = 0;
            }
            else if (count > MaxCursors)
            {
                count = MaxCursors;
            }

            ReadOnlySpan<TuioCursor> cursors = count > 0
                ? MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref rt->PolledSnapshot.Cursors),
                    count)
                : ReadOnlySpan<TuioCursor>.Empty;

            long resolvedDeviceId = touchDeviceId != 0 ? touchDeviceId : GetDefaultTouchDeviceId(handle);
            return ApplyCursorsToInput(cursors, ref input, pixelWidth, pixelHeight, resolvedDeviceId);
        }
        finally
        {
            ExitReaderSlot(header, slot);
        }
    }

    /// <summary>
    /// Projects active cursors from a standalone headless <see cref="TuioParserState"/> into
    /// <paramref name="input"/> with 0 GC allocations.
    /// </summary>
    public static int ApplyToInput(
        in TuioParserState parserState,
        ref InputState input,
        int pixelWidth,
        int pixelHeight,
        long touchDeviceId = 0)
    {
        int count = parserState.ActiveCursorCount;
        if (count < 0)
        {
            count = 0;
        }
        else if (count > MaxCursors)
        {
            count = MaxCursors;
        }

        ReadOnlySpan<TuioCursor> cursors = count > 0
            ? MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref Unsafe.AsRef(in parserState.ActiveCursors)),
                count)
            : ReadOnlySpan<TuioCursor>.Empty;

        return ApplyCursorsToInput(cursors, ref input, pixelWidth, pixelHeight, touchDeviceId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScaleNormalizedToPixel(
        float nx,
        float ny,
        int pixelWidth,
        int pixelHeight,
        out float px,
        out float py)
    {
        float sx = float.IsFinite(nx) ? DetMath.Clamp01(nx) : 0f;
        float sy = float.IsFinite(ny) ? DetMath.Clamp01(ny) : 0f;
        px = pixelWidth > 0 ? sx * pixelWidth : 0f;
        py = pixelHeight > 0 ? sy * pixelHeight : 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsCursorSessionId(ReadOnlySpan<TuioCursor> cursors, long fingerId)
    {
        for (int i = 0; i < cursors.Length; i++)
        {
            if (cursors[i].SessionId == fingerId)
            {
                return true;
            }
        }

        return false;
    }

    // =========================================================================
    // QUARANTINED BACKGROUND UDP RECEIVER THREAD (0 PER-PACKET GC)
    // =========================================================================

    internal static bool ShouldContinueAfterReceiveError(SocketError error, bool stopRequested)
    {
        if (stopRequested)
        {
            return false;
        }

        if (error == SocketError.Interrupted)
        {
            return true;
        }

        if (error == SocketError.OperationAborted ||
            error == SocketError.Shutdown ||
            error == SocketError.NotSocket)
        {
            return false;
        }

        return true;
    }

    private static void ReceiverThreadEntry(object? arg)
    {
        if (arg is not nint rawSlot || rawSlot == nint.Zero)
        {
            return;
        }

        TuioReceiverSlot* slot = (TuioReceiverSlot*)rawSlot;
        if (Volatile.Read(ref slot->StopRequested) != 0)
        {
            return;
        }

        TuioReceiverRuntime* runtime = (TuioReceiverRuntime*)Volatile.Read(ref *(nint*)&slot->Runtime);
        int poolSlot = slot->PoolSlot;
        int slotIdx = slot->SlotIndex;
        if (runtime == null || (uint)poolSlot >= MaxInstances)
        {
            return;
        }

        ManagedReceiverEntry[]? entries = s_pools[poolSlot].Receivers;
        if (entries == null || (uint)slotIdx >= (uint)entries.Length)
        {
            return;
        }

        Socket? socket = Volatile.Read(ref entries[slotIdx].Socket);
        if (socket == null)
        {
            return;
        }

        TuioConfig config = slot->Config;

        while (Volatile.Read(ref slot->StopRequested) == 0)
        {
            int received = 0;
            SocketError socketError;
            try
            {
                Span<byte> recvSpan = new Span<byte>(runtime->ReceiveBuffer, MaxPacketBytes);
                received = socket.Receive(recvSpan, SocketFlags.None, out socketError);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                bool stopReq = Volatile.Read(ref slot->StopRequested) != 0;
                if (!ShouldContinueAfterReceiveError(ex.SocketErrorCode, stopReq))
                {
                    if (!stopReq)
                    {
                        LogSystem.Error(
                            slot->Log,
                            $"TuioReceiver slot {slotIdx} (port={slot->BoundPort}) fatal SocketException: {ex.SocketErrorCode} ({ex.Message})");
                    }

                    break;
                }

                continue;
            }

            if (Volatile.Read(ref slot->StopRequested) != 0)
            {
                break;
            }

            if (socketError == SocketError.TimedOut)
            {
                continue;
            }

            if (socketError == SocketError.ConnectionReset)
            {
                // Transient ICMP Port Unreachable reported on Windows UDP sockets; keep receiving.
                continue;
            }

            if (socketError == SocketError.MessageSize)
            {
                runtime->Parser.Stats.PacketsReceived++;
                runtime->Parser.Stats.MalformedPackets++;
                SyncLiveCounters(runtime);
                continue;
            }

            if (socketError != SocketError.Success)
            {
                bool stopReq = Volatile.Read(ref slot->StopRequested) != 0;
                if (!ShouldContinueAfterReceiveError(socketError, stopReq))
                {
                    if (!stopReq)
                    {
                        LogSystem.Error(
                            slot->Log,
                            $"TuioReceiver slot {slotIdx} (port={slot->BoundPort}) fatal socket receive error: {socketError}");
                    }

                    break;
                }

                continue;
            }

            if (received <= 0 || received > MaxPacketBytes)
            {
                runtime->Parser.Stats.PacketsReceived++;
                runtime->Parser.Stats.MalformedPackets++;
                SyncLiveCounters(runtime);
                continue;
            }

            ReadOnlySpan<byte> datagram = new ReadOnlySpan<byte>(runtime->ReceiveBuffer, received);
            bool committed = ProcessPacket(ref runtime->Parser, datagram, in config);
            if (committed)
            {
                PublishSnapshot(runtime);
            }

            SyncLiveCounters(runtime);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SyncLiveCounters(TuioReceiverRuntime* runtime)
    {
        Volatile.Write(ref runtime->LivePacketsReceived.Value, (long)runtime->Parser.Stats.PacketsReceived);
        Volatile.Write(ref runtime->LiveFramesCommitted.Value, (long)runtime->Parser.Stats.FramesCommitted);
        Volatile.Write(ref runtime->LiveDroppedStaleFseq.Value, (long)runtime->Parser.Stats.DroppedStaleFseq);
        Volatile.Write(ref runtime->LiveMalformedPackets.Value, (long)runtime->Parser.Stats.MalformedPackets);
    }

    private static void PublishSnapshot(TuioReceiverRuntime* runtime)
    {
        AcquireSpinLock(ref runtime->MailboxLock.Value);
        if (unchecked(runtime->RingTail - runtime->RingHead) >= MailboxCapacity)
        {
            runtime->RingHead = unchecked(runtime->RingHead + 1);
            runtime->Parser.Stats.MailboxOverwrites++;
            Volatile.Write(ref runtime->LiveMailboxOverwrites.Value, (long)runtime->Parser.Stats.MailboxOverwrites);
        }

        int slotIndex = runtime->RingTail & MailboxMask;
        ref TuioFrameSnapshot dst = ref runtime->Mailbox[slotIndex];

        int cursorCount = runtime->Parser.ActiveCursorCount;
        if (cursorCount < 0)
        {
            cursorCount = 0;
        }
        else if (cursorCount > MaxCursors)
        {
            cursorCount = MaxCursors;
        }

        dst.CursorCount = cursorCount;
        if (cursorCount > 0)
        {
            ReadOnlySpan<TuioCursor> srcCursors = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref runtime->Parser.ActiveCursors),
                cursorCount);
            Span<TuioCursor> dstCursors = MemoryMarshal.CreateSpan(
                ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref dst.Cursors),
                cursorCount);
            srcCursors.CopyTo(dstCursors);
        }

        int objectCount = runtime->Parser.ActiveObjectCount;
        if (objectCount < 0)
        {
            objectCount = 0;
        }
        else if (objectCount > MaxObjects)
        {
            objectCount = MaxObjects;
        }

        dst.ObjectCount = objectCount;
        if (objectCount > 0)
        {
            ReadOnlySpan<TuioObject> srcObjects = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<TuioObjectBuffer, TuioObject>(ref runtime->Parser.ActiveObjects),
                objectCount);
            Span<TuioObject> dstObjects = MemoryMarshal.CreateSpan(
                ref Unsafe.As<TuioObjectBuffer, TuioObject>(ref dst.Objects),
                objectCount);
            srcObjects.CopyTo(dstObjects);
        }

        dst.Stats = runtime->Parser.Stats;
        runtime->RingTail = unchecked(runtime->RingTail + 1);
        ReleaseSpinLock(ref runtime->MailboxLock.Value);
    }

    // =========================================================================
    // OSC 1.0 VALIDATION PASS (READ-ONLY, BOUNDS-CHECKED, DEPTH-BOUNDED)
    // =========================================================================

    private static bool ValidateOscPacket(ReadOnlySpan<byte> packet, int depth)
    {
        if (depth > MaxBundleDepth || packet.IsEmpty || (packet.Length & 3) != 0)
        {
            return false;
        }

        byte first = packet[0];
        if (first == (byte)'#')
        {
            if (packet.Length < 16 || !packet.Slice(0, 8).SequenceEqual("#bundle\0"u8))
            {
                return false;
            }

            int offset = 16; // Skip "#bundle\0" + 8-byte timetag
            while (offset < packet.Length)
            {
                if (packet.Length - offset < 4)
                {
                    return false;
                }

                int elemSize = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
                offset += 4;
                if (elemSize <= 0 || (elemSize & 3) != 0 || elemSize > packet.Length - offset)
                {
                    return false;
                }

                if (!ValidateOscPacket(packet.Slice(offset, elemSize), depth + 1))
                {
                    return false;
                }

                offset += elemSize;
            }

            return true;
        }

        if (first != (byte)'/')
        {
            return false;
        }

        int msgOffset = 0;
        if (!TryReadOscString(packet, ref msgOffset, out ReadOnlySpan<byte> address))
        {
            return false;
        }

        if (address.IsEmpty || address[0] != (byte)'/')
        {
            return false;
        }

        if (!TryReadOscString(packet, ref msgOffset, out ReadOnlySpan<byte> typeTags))
        {
            return false;
        }

        if (typeTags.IsEmpty || typeTags[0] != (byte)',')
        {
            return false;
        }

        int argsStart = msgOffset;
        for (int i = 1; i < typeTags.Length; i++)
        {
            byte tag = typeTags[i];
            switch (tag)
            {
                case (byte)'i':
                case (byte)'f':
                case (byte)'c':
                case (byte)'r':
                case (byte)'m':
                    if (packet.Length - msgOffset < 4)
                    {
                        return false;
                    }

                    msgOffset += 4;
                    break;

                case (byte)'d':
                case (byte)'h':
                case (byte)'t':
                    if (packet.Length - msgOffset < 8)
                    {
                        return false;
                    }

                    msgOffset += 8;
                    break;

                case (byte)'s':
                case (byte)'S':
                    if (!TryReadOscString(packet, ref msgOffset, out _))
                    {
                        return false;
                    }

                    break;

                case (byte)'b':
                    if (packet.Length - msgOffset < 4)
                    {
                        return false;
                    }

                    int blobLen = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(msgOffset, 4));
                    msgOffset += 4;
                    if (blobLen < 0 || blobLen > packet.Length - msgOffset)
                    {
                        return false;
                    }

                    int paddedBlobLen = (blobLen + 3) & ~3;
                    if (paddedBlobLen < 0 || paddedBlobLen > packet.Length - msgOffset)
                    {
                        return false;
                    }

                    msgOffset += paddedBlobLen;
                    break;

                case (byte)'T':
                case (byte)'F':
                case (byte)'N':
                case (byte)'I':
                case (byte)'[':
                case (byte)']':
                    break;

                default:
                    return false;
            }
        }

        if (msgOffset != packet.Length)
        {
            return false;
        }

        // Validate TUIO 1.1 semantic argument signatures before any state mutation
        if (address.SequenceEqual("/tuio/2Dcur"u8))
        {
            return ValidateTuioMessage(packet, argsStart, typeTags, isObjectProfile: false);
        }

        if (address.SequenceEqual("/tuio/2Dobj"u8))
        {
            return ValidateTuioMessage(packet, argsStart, typeTags, isObjectProfile: true);
        }

        return true;
    }

    private static bool ValidateTuioMessage(
        ReadOnlySpan<byte> packet,
        int argsStart,
        ReadOnlySpan<byte> typeTags,
        bool isObjectProfile)
    {
        if (typeTags.Length < 2 || !IsStringTag(typeTags[1]))
        {
            return false;
        }

        int offset = argsStart;
        if (!TryReadOscString(packet, ref offset, out ReadOnlySpan<byte> command))
        {
            return false;
        }

        if (command.SequenceEqual("source"u8))
        {
            return typeTags.Length == 3 && IsStringTag(typeTags[2]);
        }

        if (command.SequenceEqual("alive"u8))
        {
            for (int i = 2; i < typeTags.Length; i++)
            {
                if (typeTags[i] != (byte)'i')
                {
                    return false;
                }
            }

            return true;
        }

        if (command.SequenceEqual("fseq"u8))
        {
            return typeTags.Length == 3 && typeTags[2] == (byte)'i';
        }

        if (command.SequenceEqual("set"u8))
        {
            if (!isObjectProfile)
            {
                return typeTags.Length == 8 &&
                    typeTags[2] == (byte)'i' &&
                    IsFloatTag(typeTags[3]) &&
                    IsFloatTag(typeTags[4]) &&
                    IsFloatTag(typeTags[5]) &&
                    IsFloatTag(typeTags[6]) &&
                    IsFloatTag(typeTags[7]);
            }

            return typeTags.Length == 12 &&
                typeTags[2] == (byte)'i' &&
                typeTags[3] == (byte)'i' &&
                IsFloatTag(typeTags[4]) &&
                IsFloatTag(typeTags[5]) &&
                IsFloatTag(typeTags[6]) &&
                IsFloatTag(typeTags[7]) &&
                IsFloatTag(typeTags[8]) &&
                IsFloatTag(typeTags[9]) &&
                IsFloatTag(typeTags[10]) &&
                IsFloatTag(typeTags[11]);
        }

        // Unknown TUIO extension sub-command on a structurally valid OSC message: ignore safely.
        return true;
    }

    // =========================================================================
    // OSC 1.0 + TUIO 1.1 DISPATCH PASS (VALIDATED INPUT, ZERO GC)
    // =========================================================================

    private static void DispatchOscPacket(
        ref TuioParserState parserState,
        ReadOnlySpan<byte> packet,
        in TuioConfig config,
        int depth,
        ref bool committedAny)
    {
        if (depth > MaxBundleDepth || packet.IsEmpty)
        {
            return;
        }

        if (packet[0] == (byte)'#')
        {
            int offset = 16;
            while (offset + 4 <= packet.Length)
            {
                int elemSize = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
                offset += 4;
                if (elemSize <= 0 || elemSize > packet.Length - offset)
                {
                    return;
                }

                DispatchOscPacket(ref parserState, packet.Slice(offset, elemSize), in config, depth + 1, ref committedAny);
                offset += elemSize;
            }

            return;
        }

        int msgOffset = 0;
        if (!TryReadOscString(packet, ref msgOffset, out ReadOnlySpan<byte> address))
        {
            return;
        }

        if (!TryReadOscString(packet, ref msgOffset, out ReadOnlySpan<byte> typeTags))
        {
            return;
        }

        if (address.SequenceEqual("/tuio/2Dcur"u8))
        {
            DispatchTuio2Dcur(ref parserState, packet, msgOffset, typeTags, in config, ref committedAny);
        }
        else if (address.SequenceEqual("/tuio/2Dobj"u8))
        {
            DispatchTuio2Dobj(ref parserState, packet, msgOffset, typeTags, in config, ref committedAny);
        }
    }

    private static void DispatchTuio2Dcur(
        ref TuioParserState parserState,
        ReadOnlySpan<byte> packet,
        int offset,
        ReadOnlySpan<byte> typeTags,
        in TuioConfig config,
        ref bool committedAny)
    {
        if (!TryReadOscString(packet, ref offset, out ReadOnlySpan<byte> command))
        {
            return;
        }

        if (command.SequenceEqual("source"u8))
        {
            if (TryReadOscString(packet, ref offset, out ReadOnlySpan<byte> srcBytes))
            {
                parserState.StagedCursorSource = FixedString64.FromUtf8(srcBytes);
                parserState.HasStagedCursorSource = 1;
            }

            return;
        }

        if (command.SequenceEqual("alive"u8))
        {
            parserState.HasStagedCursorAlive = 1;
            parserState.StagedCursorAliveCount = 0;
            for (int i = 2; i < typeTags.Length; i++)
            {
                int sessionId = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
                offset += 4;
                if (parserState.StagedCursorAliveCount < MaxCursors)
                {
                    parserState.StagedCursorAliveIds[parserState.StagedCursorAliveCount++] = sessionId;
                }
            }

            return;
        }

        if (command.SequenceEqual("set"u8))
        {
            int sessionId = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
            offset += 4;
            float x = ReadFloatArg(packet, ref offset, typeTags[3]);
            float y = ReadFloatArg(packet, ref offset, typeTags[4]);
            float vx = ReadFloatArg(packet, ref offset, typeTags[5]);
            float vy = ReadFloatArg(packet, ref offset, typeTags[6]);
            float accel = ReadFloatArg(packet, ref offset, typeTags[7]);

            CalibratePositionAndVelocity(in config, ref x, ref y, ref vx, ref vy);
            accel = SanitizeFinite(accel);

            var cursor = new TuioCursor
            {
                SessionId = sessionId,
                X = x,
                Y = y,
                VelocityX = vx,
                VelocityY = vy,
                Acceleration = accel,
            };
            UpsertStagedCursor(ref parserState, in cursor);
            return;
        }

        if (command.SequenceEqual("fseq"u8))
        {
            int fseq = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
            if (fseq == -1)
            {
                CommitCursorFrame(ref parserState, fseq);
                committedAny = true;
            }
            else if (parserState.HasCursorOrderedFseq != 0 &&
                unchecked(fseq - parserState.LastCursorOrderedFseq) <= 0)
            {
                parserState.Stats.DroppedStaleFseq++;
                ClearCursorStaging(ref parserState);
            }
            else
            {
                parserState.LastCursorOrderedFseq = fseq;
                parserState.HasCursorOrderedFseq = 1;
                CommitCursorFrame(ref parserState, fseq);
                committedAny = true;
            }
        }
    }

    private static void DispatchTuio2Dobj(
        ref TuioParserState parserState,
        ReadOnlySpan<byte> packet,
        int offset,
        ReadOnlySpan<byte> typeTags,
        in TuioConfig config,
        ref bool committedAny)
    {
        if (!TryReadOscString(packet, ref offset, out ReadOnlySpan<byte> command))
        {
            return;
        }

        if (command.SequenceEqual("source"u8))
        {
            if (TryReadOscString(packet, ref offset, out ReadOnlySpan<byte> srcBytes))
            {
                parserState.StagedObjectSource = FixedString64.FromUtf8(srcBytes);
                parserState.HasStagedObjectSource = 1;
            }

            return;
        }

        if (command.SequenceEqual("alive"u8))
        {
            parserState.HasStagedObjectAlive = 1;
            parserState.StagedObjectAliveCount = 0;
            for (int i = 2; i < typeTags.Length; i++)
            {
                int sessionId = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
                offset += 4;
                if (parserState.StagedObjectAliveCount < MaxObjects)
                {
                    parserState.StagedObjectAliveIds[parserState.StagedObjectAliveCount++] = sessionId;
                }
            }

            return;
        }

        if (command.SequenceEqual("set"u8))
        {
            int sessionId = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
            offset += 4;
            int classId = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
            offset += 4;
            float x = ReadFloatArg(packet, ref offset, typeTags[4]);
            float y = ReadFloatArg(packet, ref offset, typeTags[5]);
            float angle = ReadFloatArg(packet, ref offset, typeTags[6]);
            float vx = ReadFloatArg(packet, ref offset, typeTags[7]);
            float vy = ReadFloatArg(packet, ref offset, typeTags[8]);
            float rotVel = ReadFloatArg(packet, ref offset, typeTags[9]);
            float accel = ReadFloatArg(packet, ref offset, typeTags[10]);
            float rotAccel = ReadFloatArg(packet, ref offset, typeTags[11]);

            CalibratePositionAndVelocity(in config, ref x, ref y, ref vx, ref vy);
            CalibrateObjectAngle(in config, ref angle, ref rotVel, ref rotAccel);
            accel = SanitizeFinite(accel);

            var obj = new TuioObject
            {
                SessionId = sessionId,
                ClassId = classId,
                X = x,
                Y = y,
                Angle = angle,
                VelocityX = vx,
                VelocityY = vy,
                RotationVelocity = rotVel,
                Acceleration = accel,
                RotationAcceleration = rotAccel,
            };
            UpsertStagedObject(ref parserState, in obj);
            return;
        }

        if (command.SequenceEqual("fseq"u8))
        {
            int fseq = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
            if (fseq == -1)
            {
                CommitObjectFrame(ref parserState, fseq);
                committedAny = true;
            }
            else if (parserState.HasObjectOrderedFseq != 0 &&
                unchecked(fseq - parserState.LastObjectOrderedFseq) <= 0)
            {
                parserState.Stats.DroppedStaleFseq++;
                ClearObjectStaging(ref parserState);
            }
            else
            {
                parserState.LastObjectOrderedFseq = fseq;
                parserState.HasObjectOrderedFseq = 1;
                CommitObjectFrame(ref parserState, fseq);
                committedAny = true;
            }
        }
    }

    // =========================================================================
    // STAGING & COMMIT LOGIC
    // =========================================================================

    private static void UpsertStagedCursor(ref TuioParserState parserState, in TuioCursor cursor)
    {
        for (int i = 0; i < parserState.StagedCursorCount; i++)
        {
            if (parserState.StagedCursors[i].SessionId == cursor.SessionId)
            {
                parserState.StagedCursors[i] = cursor;
                return;
            }
        }

        if (parserState.StagedCursorCount < MaxCursors)
        {
            parserState.StagedCursors[parserState.StagedCursorCount++] = cursor;
        }
    }

    private static void UpsertStagedObject(ref TuioParserState parserState, in TuioObject obj)
    {
        for (int i = 0; i < parserState.StagedObjectCount; i++)
        {
            if (parserState.StagedObjects[i].SessionId == obj.SessionId)
            {
                parserState.StagedObjects[i] = obj;
                return;
            }
        }

        if (parserState.StagedObjectCount < MaxObjects)
        {
            parserState.StagedObjects[parserState.StagedObjectCount++] = obj;
        }
    }

    private static void CommitCursorFrame(ref TuioParserState parserState, int fseq)
    {
        if (parserState.HasStagedCursorAlive != 0)
        {
            TuioCursor* nextActive = stackalloc TuioCursor[MaxCursors];
            int nextCount = 0;

            for (int i = 0; i < parserState.StagedCursorAliveCount && nextCount < MaxCursors; i++)
            {
                int id = parserState.StagedCursorAliveIds[i];

                // Deduplicate repeated session IDs in the same alive list
                bool duplicate = false;
                for (int d = 0; d < nextCount; d++)
                {
                    if (nextActive[d].SessionId == id)
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (duplicate)
                {
                    continue;
                }

                // Prefer staged set sample; fall back to previously active cursor (stationary alive point)
                bool found = false;
                for (int s = 0; s < parserState.StagedCursorCount; s++)
                {
                    if (parserState.StagedCursors[s].SessionId == id)
                    {
                        nextActive[nextCount++] = parserState.StagedCursors[s];
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    for (int a = 0; a < parserState.ActiveCursorCount; a++)
                    {
                        if (parserState.ActiveCursors[a].SessionId == id)
                        {
                            nextActive[nextCount++] = parserState.ActiveCursors[a];
                            break;
                        }
                    }
                }
            }

            parserState.ActiveCursorCount = nextCount;
            if (nextCount > 0)
            {
                ReadOnlySpan<TuioCursor> src = new ReadOnlySpan<TuioCursor>(nextActive, nextCount);
                Span<TuioCursor> dst = MemoryMarshal.CreateSpan(
                    ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref parserState.ActiveCursors),
                    nextCount);
                src.CopyTo(dst);
            }
        }
        else if (parserState.StagedCursorCount > 0)
        {
            for (int s = 0; s < parserState.StagedCursorCount; s++)
            {
                TuioCursor staged = parserState.StagedCursors[s];
                bool updated = false;
                for (int a = 0; a < parserState.ActiveCursorCount; a++)
                {
                    if (parserState.ActiveCursors[a].SessionId == staged.SessionId)
                    {
                        parserState.ActiveCursors[a] = staged;
                        updated = true;
                        break;
                    }
                }

                if (!updated && parserState.ActiveCursorCount < MaxCursors)
                {
                    parserState.ActiveCursors[parserState.ActiveCursorCount++] = staged;
                }
            }
        }

        if (parserState.HasStagedCursorSource != 0)
        {
            parserState.Stats.Source = parserState.StagedCursorSource;
        }

        parserState.Stats.ActiveCursorCount = parserState.ActiveCursorCount;
        parserState.Stats.LastFseq = fseq;
        parserState.Stats.LastCursorFseq = fseq;
        parserState.Stats.FramesCommitted++;
        ClearCursorStaging(ref parserState);
    }

    private static void CommitObjectFrame(ref TuioParserState parserState, int fseq)
    {
        if (parserState.HasStagedObjectAlive != 0)
        {
            TuioObject* nextActive = stackalloc TuioObject[MaxObjects];
            int nextCount = 0;

            for (int i = 0; i < parserState.StagedObjectAliveCount && nextCount < MaxObjects; i++)
            {
                int id = parserState.StagedObjectAliveIds[i];

                bool duplicate = false;
                for (int d = 0; d < nextCount; d++)
                {
                    if (nextActive[d].SessionId == id)
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (duplicate)
                {
                    continue;
                }

                bool found = false;
                for (int s = 0; s < parserState.StagedObjectCount; s++)
                {
                    if (parserState.StagedObjects[s].SessionId == id)
                    {
                        nextActive[nextCount++] = parserState.StagedObjects[s];
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    for (int a = 0; a < parserState.ActiveObjectCount; a++)
                    {
                        if (parserState.ActiveObjects[a].SessionId == id)
                        {
                            nextActive[nextCount++] = parserState.ActiveObjects[a];
                            break;
                        }
                    }
                }
            }

            parserState.ActiveObjectCount = nextCount;
            if (nextCount > 0)
            {
                ReadOnlySpan<TuioObject> src = new ReadOnlySpan<TuioObject>(nextActive, nextCount);
                Span<TuioObject> dst = MemoryMarshal.CreateSpan(
                    ref Unsafe.As<TuioObjectBuffer, TuioObject>(ref parserState.ActiveObjects),
                    nextCount);
                src.CopyTo(dst);
            }
        }
        else if (parserState.StagedObjectCount > 0)
        {
            for (int s = 0; s < parserState.StagedObjectCount; s++)
            {
                TuioObject staged = parserState.StagedObjects[s];
                bool updated = false;
                for (int a = 0; a < parserState.ActiveObjectCount; a++)
                {
                    if (parserState.ActiveObjects[a].SessionId == staged.SessionId)
                    {
                        parserState.ActiveObjects[a] = staged;
                        updated = true;
                        break;
                    }
                }

                if (!updated && parserState.ActiveObjectCount < MaxObjects)
                {
                    parserState.ActiveObjects[parserState.ActiveObjectCount++] = staged;
                }
            }
        }

        if (parserState.HasStagedObjectSource != 0)
        {
            parserState.Stats.Source = parserState.StagedObjectSource;
        }

        parserState.Stats.ActiveObjectCount = parserState.ActiveObjectCount;
        parserState.Stats.LastFseq = fseq;
        parserState.Stats.LastObjectFseq = fseq;
        parserState.Stats.FramesCommitted++;
        ClearObjectStaging(ref parserState);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearCursorStaging(ref TuioParserState parserState)
    {
        parserState.StagedCursorCount = 0;
        parserState.StagedCursorAliveCount = 0;
        parserState.HasStagedCursorAlive = 0;
        parserState.HasStagedCursorSource = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearObjectStaging(ref TuioParserState parserState)
    {
        parserState.StagedObjectCount = 0;
        parserState.StagedObjectAliveCount = 0;
        parserState.HasStagedObjectAlive = 0;
        parserState.HasStagedObjectSource = 0;
    }

    // =========================================================================
    // COORDINATE CALIBRATION & SANITIZATION
    // =========================================================================

    private static TuioConfig NormalizeConfig(in TuioConfig config)
    {
        if (config.BindLoopbackOnly == 0 &&
            config.FlipX == 0 &&
            config.FlipY == 0 &&
            config.SwapXY == 0 &&
            config.ClampToUnitRect == 0 &&
            config.MinX == 0f &&
            config.MinY == 0f &&
            config.MaxX == 0f &&
            config.MaxY == 0f)
        {
            return TuioConfig.Default;
        }

        return config;
    }

    private static void CalibratePositionAndVelocity(
        in TuioConfig config,
        ref float x,
        ref float y,
        ref float vx,
        ref float vy)
    {
        x = SanitizeFinite(x);
        y = SanitizeFinite(y);
        vx = SanitizeFinite(vx);
        vy = SanitizeFinite(vy);

        // 1. Safe ROI crop remap ([Min..Max] -> [0..1]); degenerate or non-finite ranges fall back to [0..1].
        float minX = 0f;
        float spanX = 1f;
        if (float.IsFinite(config.MinX) && float.IsFinite(config.MaxX))
        {
            float dx = config.MaxX - config.MinX;
            if (float.IsFinite(dx) && dx > RoiMinSpan)
            {
                minX = config.MinX;
                spanX = dx;
            }
        }

        float minY = 0f;
        float spanY = 1f;
        if (float.IsFinite(config.MinY) && float.IsFinite(config.MaxY))
        {
            float dy = config.MaxY - config.MinY;
            if (float.IsFinite(dy) && dy > RoiMinSpan)
            {
                minY = config.MinY;
                spanY = dy;
            }
        }

        if (minX != 0f || spanX != 1f)
        {
            float invSpanX = 1f / spanX;
            x = (x - minX) * invSpanX;
            vx *= invSpanX;
        }

        if (minY != 0f || spanY != 1f)
        {
            float invSpanY = 1f / spanY;
            y = (y - minY) * invSpanY;
            vy *= invSpanY;
        }

        // 2. Axis swap
        if (config.SwapXY != 0)
        {
            float tmpPos = x;
            x = y;
            y = tmpPos;

            float tmpVel = vx;
            vx = vy;
            vy = tmpVel;
        }

        // 3. Axis flips
        if (config.FlipX != 0)
        {
            x = 1f - x;
            vx = -vx;
        }

        if (config.FlipY != 0)
        {
            y = 1f - y;
            vy = -vy;
        }

        // 4. Optional clamp to [0, 1]
        if (config.ClampToUnitRect != 0)
        {
            x = DetMath.Clamp01(SanitizeFinite(x));
            y = DetMath.Clamp01(SanitizeFinite(y));
        }
        else
        {
            x = SanitizeFinite(x);
            y = SanitizeFinite(y);
        }

        vx = SanitizeFinite(vx);
        vy = SanitizeFinite(vy);
    }

    private static void CalibrateObjectAngle(
        in TuioConfig config,
        ref float angle,
        ref float rotVel,
        ref float rotAccel)
    {
        angle = SanitizeFinite(angle);
        rotVel = SanitizeFinite(rotVel);
        rotAccel = SanitizeFinite(rotAccel);

        if (config.SwapXY != 0)
        {
            angle = (DetMath.Pi * 0.5f) - angle;
            rotVel = -rotVel;
            rotAccel = -rotAccel;
        }

        if (config.FlipX != 0)
        {
            angle = DetMath.Pi - angle;
            rotVel = -rotVel;
            rotAccel = -rotAccel;
        }

        if (config.FlipY != 0)
        {
            angle = -angle;
            rotVel = -rotVel;
            rotAccel = -rotAccel;
        }

        angle = SanitizeFinite(angle);
        rotVel = SanitizeFinite(rotVel);
        rotAccel = SanitizeFinite(rotAccel);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeFinite(float value)
    {
        return float.IsFinite(value) ? value : 0f;
    }

    // =========================================================================
    // LOW-LEVEL OSC WIRE & BUFFER HELPERS
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStringTag(byte tag)
    {
        return tag == (byte)'s' || tag == (byte)'S';
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFloatTag(byte tag)
    {
        return tag == (byte)'f' || tag == (byte)'d';
    }

    private static bool TryReadOscString(ReadOnlySpan<byte> data, ref int offset, out ReadOnlySpan<byte> strBytes)
    {
        if (offset < 0 || offset >= data.Length)
        {
            strBytes = default;
            return false;
        }

        int relNull = data.Slice(offset).IndexOf((byte)0);
        if (relNull < 0)
        {
            strBytes = default;
            return false;
        }

        int nullPos = offset + relNull;
        int nextOffset = (nullPos + 4) & ~3;
        if (nextOffset > data.Length)
        {
            strBytes = default;
            return false;
        }

        for (int p = nullPos + 1; p < nextOffset; p++)
        {
            if (data[p] != 0)
            {
                strBytes = default;
                return false;
            }
        }

        strBytes = data.Slice(offset, relNull);
        offset = nextOffset;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ReadFloatArg(ReadOnlySpan<byte> data, ref int offset, byte tag)
    {
        if (tag == (byte)'d')
        {
            double d = BinaryPrimitives.ReadDoubleBigEndian(data.Slice(offset, 8));
            offset += 8;
            return (float)d;
        }

        float f = BinaryPrimitives.ReadSingleBigEndian(data.Slice(offset, 4));
        offset += 4;
        return f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryEnterReaderSlot(
        in TuioState state,
        TuioReceiverHandle handle,
        out TuioPoolHeader* header,
        out TuioReceiverSlot* slot,
        out TuioReceiverRuntime* runtime)
    {
        header = state.Header;
        slot = null;
        runtime = null;

        TuioReceiverSlot* receivers = state.Receivers;
        if (state.Initialized == 0 || receivers == null || header == null || !handle.IsValid)
        {
            return false;
        }

        if (Volatile.Read(ref header->ShuttingDown) != 0)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state.MaxReceivers)
        {
            return false;
        }

        TuioReceiverSlot* candidate = receivers + idx;
        if (Volatile.Read(ref candidate->Active) != 1 || Volatile.Read(ref candidate->Generation) != handle.Generation)
        {
            return false;
        }

        Interlocked.Increment(ref header->InFlightCalls.Value);
        Interlocked.Increment(ref candidate->InFlightCalls.Value);

        if (Volatile.Read(ref header->ShuttingDown) != 0 ||
            Volatile.Read(ref candidate->Active) != 1 ||
            Volatile.Read(ref candidate->Generation) != handle.Generation)
        {
            Interlocked.Decrement(ref candidate->InFlightCalls.Value);
            Interlocked.Decrement(ref header->InFlightCalls.Value);
            return false;
        }

        TuioReceiverRuntime* rt = (TuioReceiverRuntime*)Volatile.Read(ref *(nint*)&candidate->Runtime);
        if (rt == null)
        {
            Interlocked.Decrement(ref candidate->InFlightCalls.Value);
            Interlocked.Decrement(ref header->InFlightCalls.Value);
            return false;
        }

        slot = candidate;
        runtime = rt;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExitReaderSlot(TuioPoolHeader* header, TuioReceiverSlot* slot)
    {
        Interlocked.Decrement(ref slot->InFlightCalls.Value);
        Interlocked.Decrement(ref header->InFlightCalls.Value);
    }

    private static bool JoinReceiverThreadGracefully(Thread? thread, Socket? socket)
    {
        bool exited = true;
        if (thread != null)
        {
            try
            {
                exited = thread.Join(ReceiveTimeoutMs * 4);
            }
            catch
            {
                exited = !thread.IsAlive;
            }

            if (!exited)
            {
                CloseSocketSafe(socket);
                try
                {
                    exited = thread.Join(TimeSpan.FromSeconds(5));
                }
                catch
                {
                    exited = !thread.IsAlive;
                }
            }
        }

        CloseSocketSafe(socket);
        return exited;
    }

    private static void CopySnapshot(in TuioFrameSnapshot src, ref TuioFrameSnapshot dst)
    {
        int cursorCount = src.CursorCount;
        if (cursorCount < 0)
        {
            cursorCount = 0;
        }
        else if (cursorCount > MaxCursors)
        {
            cursorCount = MaxCursors;
        }

        dst.CursorCount = cursorCount;
        if (cursorCount > 0)
        {
            ReadOnlySpan<TuioCursor> srcCursors = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref Unsafe.AsRef(in src.Cursors)),
                cursorCount);
            Span<TuioCursor> dstCursors = MemoryMarshal.CreateSpan(
                ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref dst.Cursors),
                cursorCount);
            srcCursors.CopyTo(dstCursors);
        }

        int objectCount = src.ObjectCount;
        if (objectCount < 0)
        {
            objectCount = 0;
        }
        else if (objectCount > MaxObjects)
        {
            objectCount = MaxObjects;
        }

        dst.ObjectCount = objectCount;
        if (objectCount > 0)
        {
            ReadOnlySpan<TuioObject> srcObjects = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<TuioObjectBuffer, TuioObject>(ref Unsafe.AsRef(in src.Objects)),
                objectCount);
            Span<TuioObject> dstObjects = MemoryMarshal.CreateSpan(
                ref Unsafe.As<TuioObjectBuffer, TuioObject>(ref dst.Objects),
                objectCount);
            srcObjects.CopyTo(dstObjects);
        }

        dst.Stats = src.Stats;
    }

    private static int CopyCursors(in TuioCursorBuffer buffer, int count, Span<TuioCursor> destination)
    {
        if (count <= 0 || destination.IsEmpty)
        {
            return 0;
        }

        if (count > MaxCursors)
        {
            count = MaxCursors;
        }

        int toCopy = count < destination.Length ? count : destination.Length;
        ReadOnlySpan<TuioCursor> src = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<TuioCursorBuffer, TuioCursor>(ref Unsafe.AsRef(in buffer)),
            toCopy);
        src.CopyTo(destination);
        return toCopy;
    }

    private static int CopyObjects(in TuioObjectBuffer buffer, int count, Span<TuioObject> destination)
    {
        if (count <= 0 || destination.IsEmpty)
        {
            return 0;
        }

        if (count > MaxObjects)
        {
            count = MaxObjects;
        }

        int toCopy = count < destination.Length ? count : destination.Length;
        ReadOnlySpan<TuioObject> src = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<TuioObjectBuffer, TuioObject>(ref Unsafe.AsRef(in buffer)),
            toCopy);
        src.CopyTo(destination);
        return toCopy;
    }

    private static void CloseSocketSafe(Socket? socket)
    {
        if (socket == null)
        {
            return;
        }

        try
        {
            socket.Dispose();
        }
        catch
        {
        }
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
    private static void ReleaseSpinLock(ref int lockWord)
    {
        Volatile.Write(ref lockWord, 0);
    }
}

/// <summary>
/// Zero-GC big-endian binary OSC 1.0 / TUIO 1.1 packet writer for deterministic headless tests and tooling.
/// </summary>
internal ref struct TuioOscWriter
{
    private Span<byte> _buffer;
    private int _offset;
    private bool _overflow;

    public TuioOscWriter(Span<byte> buffer)
    {
        _buffer = buffer;
        _offset = 0;
        _overflow = false;
    }

    public readonly int BytesWritten => _offset;
    public readonly bool HasOverflow => _overflow;
    public readonly ReadOnlySpan<byte> WrittenSpan() => _overflow ? ReadOnlySpan<byte>.Empty : _buffer.Slice(0, _offset);

    public void Reset()
    {
        _offset = 0;
        _overflow = false;
    }

    public void BeginBundle(ulong timetag = 1UL)
    {
        WriteRawBytes("#bundle\0"u8);
        WriteUInt64(timetag);
    }

    public int BeginBundleElement()
    {
        int sizeOffset = _offset;
        WriteInt32(0);
        return sizeOffset;
    }

    public void EndBundleElement(int sizeOffset)
    {
        if (_overflow || sizeOffset < 0 || sizeOffset + 4 > _offset)
        {
            _overflow = true;
            return;
        }

        int elementSize = _offset - (sizeOffset + 4);
        BinaryPrimitives.WriteInt32BigEndian(_buffer.Slice(sizeOffset, 4), elementSize);
    }

    public void BeginMessage(scoped ReadOnlySpan<byte> address, scoped ReadOnlySpan<byte> typeTags)
    {
        WriteString(address);
        WriteString(typeTags);
    }

    public void WriteString(scoped ReadOnlySpan<byte> utf8)
    {
        if (_overflow || utf8.Length >= _buffer.Length - _offset)
        {
            _overflow = true;
            return;
        }

        int paddedLen = (utf8.Length + 4) & ~3;
        if (paddedLen < 4 || _buffer.Length - _offset < paddedLen)
        {
            _overflow = true;
            return;
        }

        utf8.CopyTo(_buffer.Slice(_offset, utf8.Length));
        _buffer.Slice(_offset + utf8.Length, paddedLen - utf8.Length).Clear();
        _offset += paddedLen;
    }

    public void WriteBlob(scoped ReadOnlySpan<byte> payload)
    {
        WriteInt32(payload.Length);
        if (_overflow || payload.Length > _buffer.Length - _offset)
        {
            _overflow = true;
            return;
        }

        int paddedLen = (payload.Length + 3) & ~3;
        if (paddedLen < 0 || _buffer.Length - _offset < paddedLen)
        {
            _overflow = true;
            return;
        }

        if (!payload.IsEmpty)
        {
            payload.CopyTo(_buffer.Slice(_offset, payload.Length));
        }

        if (paddedLen > payload.Length)
        {
            _buffer.Slice(_offset + payload.Length, paddedLen - payload.Length).Clear();
        }

        _offset += paddedLen;
    }

    public void WriteInt32(int value)
    {
        if (_overflow || _buffer.Length - _offset < 4)
        {
            _overflow = true;
            return;
        }

        BinaryPrimitives.WriteInt32BigEndian(_buffer.Slice(_offset, 4), value);
        _offset += 4;
    }

    public void WriteFloat(float value)
    {
        if (_overflow || _buffer.Length - _offset < 4)
        {
            _overflow = true;
            return;
        }

        BinaryPrimitives.WriteSingleBigEndian(_buffer.Slice(_offset, 4), value);
        _offset += 4;
    }

    public void WriteDouble(double value)
    {
        if (_overflow || _buffer.Length - _offset < 8)
        {
            _overflow = true;
            return;
        }

        BinaryPrimitives.WriteDoubleBigEndian(_buffer.Slice(_offset, 8), value);
        _offset += 8;
    }

    public void WriteInt64(long value)
    {
        if (_overflow || _buffer.Length - _offset < 8)
        {
            _overflow = true;
            return;
        }

        BinaryPrimitives.WriteInt64BigEndian(_buffer.Slice(_offset, 8), value);
        _offset += 8;
    }

    public void WriteUInt64(ulong value)
    {
        if (_overflow || _buffer.Length - _offset < 8)
        {
            _overflow = true;
            return;
        }

        BinaryPrimitives.WriteUInt64BigEndian(_buffer.Slice(_offset, 8), value);
        _offset += 8;
    }

    public void Write2DcurSourceElement(scoped ReadOnlySpan<byte> source)
    {
        int elem = BeginBundleElement();
        BeginMessage("/tuio/2Dcur"u8, ",ss"u8);
        WriteString("source"u8);
        WriteString(source);
        EndBundleElement(elem);
    }

    public void Write2DcurAliveElement(scoped ReadOnlySpan<int> sessionIds)
    {
        int elem = BeginBundleElement();
        WriteString("/tuio/2Dcur"u8);
        WriteAliveTypeTags(sessionIds.Length);
        WriteString("alive"u8);
        for (int i = 0; i < sessionIds.Length; i++)
        {
            WriteInt32(sessionIds[i]);
        }

        EndBundleElement(elem);
    }

    public void Write2DcurSetElement(int sessionId, float x, float y, float vx, float vy, float accel)
    {
        int elem = BeginBundleElement();
        BeginMessage("/tuio/2Dcur"u8, ",sifffff"u8);
        WriteString("set"u8);
        WriteInt32(sessionId);
        WriteFloat(x);
        WriteFloat(y);
        WriteFloat(vx);
        WriteFloat(vy);
        WriteFloat(accel);
        EndBundleElement(elem);
    }

    public void Write2DcurFseqElement(int fseq)
    {
        int elem = BeginBundleElement();
        BeginMessage("/tuio/2Dcur"u8, ",si"u8);
        WriteString("fseq"u8);
        WriteInt32(fseq);
        EndBundleElement(elem);
    }

    public void Write2DobjSourceElement(scoped ReadOnlySpan<byte> source)
    {
        int elem = BeginBundleElement();
        BeginMessage("/tuio/2Dobj"u8, ",ss"u8);
        WriteString("source"u8);
        WriteString(source);
        EndBundleElement(elem);
    }

    public void Write2DobjAliveElement(scoped ReadOnlySpan<int> sessionIds)
    {
        int elem = BeginBundleElement();
        WriteString("/tuio/2Dobj"u8);
        WriteAliveTypeTags(sessionIds.Length);
        WriteString("alive"u8);
        for (int i = 0; i < sessionIds.Length; i++)
        {
            WriteInt32(sessionIds[i]);
        }

        EndBundleElement(elem);
    }

    public void Write2DobjSetElement(
        int sessionId,
        int classId,
        float x,
        float y,
        float angle,
        float vx,
        float vy,
        float rotVel,
        float accel,
        float rotAccel)
    {
        int elem = BeginBundleElement();
        BeginMessage("/tuio/2Dobj"u8, ",siiffffffff"u8);
        WriteString("set"u8);
        WriteInt32(sessionId);
        WriteInt32(classId);
        WriteFloat(x);
        WriteFloat(y);
        WriteFloat(angle);
        WriteFloat(vx);
        WriteFloat(vy);
        WriteFloat(rotVel);
        WriteFloat(accel);
        WriteFloat(rotAccel);
        EndBundleElement(elem);
    }

    public void Write2DobjFseqElement(int fseq)
    {
        int elem = BeginBundleElement();
        BeginMessage("/tuio/2Dobj"u8, ",si"u8);
        WriteString("fseq"u8);
        WriteInt32(fseq);
        EndBundleElement(elem);
    }

    private void WriteAliveTypeTags(int idCount)
    {
        if (idCount < 0)
        {
            _overflow = true;
            return;
        }

        int tagStrLen = 2 + idCount; // ",s" + idCount * 'i'
        int paddedLen = (tagStrLen + 4) & ~3;
        if (_overflow || _buffer.Length - _offset < paddedLen)
        {
            _overflow = true;
            return;
        }

        _buffer[_offset] = (byte)',';
        _buffer[_offset + 1] = (byte)'s';
        for (int i = 0; i < idCount; i++)
        {
            _buffer[_offset + 2 + i] = (byte)'i';
        }

        _buffer.Slice(_offset + tagStrLen, paddedLen - tagStrLen).Clear();
        _offset += paddedLen;
    }

    private void WriteRawBytes(scoped ReadOnlySpan<byte> bytes)
    {
        if (_overflow || _buffer.Length - _offset < bytes.Length)
        {
            _overflow = true;
            return;
        }

        bytes.CopyTo(_buffer.Slice(_offset, bytes.Length));
        _offset += bytes.Length;
    }
}
