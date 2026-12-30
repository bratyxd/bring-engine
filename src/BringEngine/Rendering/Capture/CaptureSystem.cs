using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Core.Threading;
using BringEngine.Rendering.Gpu;

namespace BringEngine.Rendering.Capture;

public enum CaptureStatus : byte
{
    Ok = 0,
    Cancelled = 1,
    IoError = 2,
    EncodeError = 3,
    GpuError = 4,
    QueueFull = 5,
    InvalidArgument = 6,
}

public enum CaptureOpKind : byte
{
    Screenshot = 0,
    VideoFinalized = 1,
}

public enum VideoOutputMode : byte
{
    /// <summary>Auto-detect ffmpeg (PATH or BRING_FFMPEG_PATH); encode .mp4/.webm if present, else fall back to contact sheet + frame PNGs + capture_manifest.json.</summary>
    Auto = 0,
    /// <summary>Encode H.264 yuv420p .mp4 via ffmpeg (falls back to contact sheet if AllowFallback != 0 and ffmpeg is absent).</summary>
    FfmpegMp4 = 1,
    /// <summary>Encode VP8 yuv420p .webm via ffmpeg (falls back to contact sheet if AllowFallback != 0 and ffmpeg is absent).</summary>
    FfmpegWebm = 2,
    /// <summary>Force zero-dependency fallback: multi-frame timestamped contact-sheet PNG + PNG frame sequence + capture_manifest.json.</summary>
    ContactSheetAndFrames = 3,
    /// <summary>Force zero-dependency fallback: multi-frame timestamped contact-sheet PNG + capture_manifest.json only.</summary>
    ContactSheetOnly = 4,
}

public enum VideoTimingMode : byte
{
    /// <summary>Real-time wall/delta-time pacing (drops frames under backpressure instead of blocking the render loop).</summary>
    RealTime = 0,
    /// <summary>Deterministic fixed-step capture pacing (never drops frames under encoder backpressure so slow software GPUs never corrupt video timing).</summary>
    DeterministicFixedStep = 1,
}

/// <summary>
/// Unmanaged configuration for background gameplay/video capture.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VideoRecordOptions
{
    public const int DefaultFps = 30;
    public const int DefaultCrf = 23;
    public const int DefaultMaxFallbackSequenceFrames = 120;
    public const int DefaultContactSheetColumns = 4;
    public const int DefaultContactSheetMaxTiles = 16;
    public const int DefaultContactSheetTileWidth = 320;
    public const int DefaultContactSheetTileHeight = 180;

    public FixedString256 OutputPath;
    public uint Width;
    public uint Height;
    public int Fps;
    public float MaxDurationSeconds;
    public int MaxFrames;
    public VideoOutputMode Mode;
    public VideoTimingMode TimingMode;
    public byte AllowFallback;
    public byte WriteContactSheetEvenWithFfmpeg;
    public byte WriteFrameSequenceOnFallback;
    public byte Pad0;
    public int MaxFallbackSequenceFrames;
    public int ContactSheetColumns;
    public int ContactSheetMaxTiles;
    public int ContactSheetTileWidth;
    public int ContactSheetTileHeight;
    public int Crf;
    public ulong UserTag;

    public static VideoRecordOptions CreateDefault(
        ReadOnlySpan<char> outputPath,
        int fps = DefaultFps,
        float maxDurationSeconds = 0f,
        uint width = 0u,
        uint height = 0u)
    {
        return new VideoRecordOptions
        {
            OutputPath = FixedString256.From(outputPath),
            Width = width,
            Height = height,
            Fps = fps > 0 ? Math.Clamp(fps, 1, 120) : DefaultFps,
            MaxDurationSeconds = maxDurationSeconds > 0f ? maxDurationSeconds : 0f,
            MaxFrames = 0,
            Mode = VideoOutputMode.Auto,
            TimingMode = VideoTimingMode.DeterministicFixedStep,
            AllowFallback = 1,
            WriteContactSheetEvenWithFfmpeg = 0,
            WriteFrameSequenceOnFallback = 1,
            MaxFallbackSequenceFrames = DefaultMaxFallbackSequenceFrames,
            ContactSheetColumns = DefaultContactSheetColumns,
            ContactSheetMaxTiles = DefaultContactSheetMaxTiles,
            ContactSheetTileWidth = DefaultContactSheetTileWidth,
            ContactSheetTileHeight = DefaultContactSheetTileHeight,
            Crf = DefaultCrf,
            UserTag = 0UL,
        };
    }
}

/// <summary>
/// Unmanaged live status snapshot of an active or finalizing video recording session.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VideoRecorderStatus
{
    public VideoRecorderHandle Handle;
    public byte IsActive;
    public byte IsStopping;
    public byte AutoStopTriggered;
    public byte Pad0;
    public int FramesSubmitted;
    public int FramesDropped;
    public int InFlightFrames;
    public double ElapsedSeconds;
}

/// <summary>
/// Unmanaged completion result returned by <see cref="CaptureSystem.PollCompleted"/> (0 GC bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CaptureResult
{
    public CaptureRequestHandle RequestHandle;
    public VideoRecorderHandle RecorderHandle;
    public CaptureOpKind OpKind;
    public CaptureStatus Status;
    public byte UsedFfmpeg;
    public byte UsedFallback;
    public ulong UserTag;
    public uint Width;
    public uint Height;
    public int FramesCaptured;
    public int FramesDropped;
    public double DurationSeconds;
    public FixedString256 OutputPath;
    public FixedString256 ContactSheetPath;
    public FixedString256 ManifestPath;
    public FixedString256 Error;

    public readonly bool IsSuccess => Status == CaptureStatus.Ok;
}

internal enum CaptureWorkKind : byte
{
    Screenshot = 0,
    VideoStart = 1,
    VideoFrame = 2,
    VideoStop = 3,
}

[StructLayout(LayoutKind.Sequential)]
internal struct CaptureRequestSlotMeta
{
    public uint Generation;
    public int State; // 0 = Free, 1 = Pending/Scheduled, 2 = QueuedForPoll
    public int CancelRequested;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VideoRecorderSlotMeta
{
    public uint Generation;
    public int State; // 0 = Free, 1 = Active, 2 = Stopping, 3 = QueuedForPoll
    public int CancelRequested;
    public int InFlightFrames;
    public int FramesSubmitted;
    public int FramesDropped;
    public double ElapsedSeconds;
    public double AccumulatorSeconds;
    public uint TargetWidth;
    public uint TargetHeight;
    public int TargetFps;
    public float MaxDurationSeconds;
    public int MaxFrames;
    public VideoTimingMode TimingMode;
    public byte AutoStopTriggered;
    public byte HasCapturedFirstFrame;
    public byte Pad0;
    public ulong UserTag;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ScheduledScreenshotSlot
{
    public CaptureRequestHandle Handle;
    public ulong TargetFrame;
    public uint Width;
    public uint Height;
    public ulong UserTag;
    public FixedString256 OutputPath;
    public byte Active;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CaptureWorkItem
{
    public CaptureWorkKind Kind;
    public byte CancelOnStop;
    public ushort Pad0;
    public int SlotIndex;
    public CaptureRequestHandle RequestHandle;
    public VideoRecorderHandle RecorderHandle;
    public ulong UserTag;
    public byte* PixelPtr;
    public nuint PixelAllocSize;
    public uint Width;
    public uint Height;
    public int FrameIndex;
    public double TimestampSeconds;
    public FixedString256 OutputPath;
    public VideoRecordOptions VideoOptions;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PooledNativeBuffer
{
    public byte* Ptr;
    public nuint AllocSize;
}

/// <summary>
/// Unmanaged Zone-1 capture subsystem state allocated in stable pinned native memory (e.g., EngineAllocators.Persistent).
/// Runs PNG encoding, ffmpeg video piping, and zero-dependency contact-sheet/manifest generation on a dedicated
/// background thread (<c>BringEngine.CaptureWorker</c>) with native ring-buffer mailboxes and 0-GC hot-path polling.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct CaptureSystemState
{
    public const int DefaultMaxPendingScreenshots = 32;
    public const int DefaultMaxRecorders = 4;
    public const int DefaultMaxScheduledScreenshots = 32;
    public const int DefaultMaxInFlightVideoFrames = 8;
    public const int DefaultBufferPoolCap = 16;

    internal CaptureRequestSlotMeta* RequestSlots;
    internal VideoRecorderSlotMeta* RecorderSlots;
    internal ScheduledScreenshotSlot* ScheduledSlots;
    internal CaptureWorkItem* WorkQueue;
    internal int WorkMask;
    internal int WorkHead;
    internal int WorkTail;
    internal CachePaddedInt WorkLock;

    internal CaptureResult* DoneQueue;
    internal int DoneMask;
    internal int DoneHead;
    internal int DoneTail;
    internal CachePaddedInt DoneLock;

    internal PooledNativeBuffer* BufferPool;
    internal int BufferPoolCount;
    internal int BufferPoolCap;
    internal CachePaddedInt PoolLock;

    internal CachePaddedInt SlotLock;
    internal CachePaddedInt ScheduledLock;

    public int MaxPendingScreenshots;
    public int MaxRecorders;
    public int MaxScheduledScreenshots;
    public int MaxInFlightVideoFrames;
    public int ScheduledCount;
    public int PoolSlot;
    public byte Active;
    public int WorkerThreadId;
    internal int ShutdownFlag;
    internal int StopClaimed;
    internal LogState* Log;

    public CachePaddedInt PendingWorkCount;
    public CachePaddedLong TotalScreenshotsCompleted;
    public CachePaddedLong TotalVideoFramesEncoded;
    public CachePaddedLong TotalVideoFramesDropped;
}

/// <summary>
/// Zone-1 zero-OOP, zero-GC hot-path Screenshot &amp; Gameplay Video Capture system for Bring Engine.
/// - One-shot and scheduled frame-N PNG screenshots encoded asynchronously via pure-C# <see cref="PngEncoder"/>.
/// - Background video recording supporting auto-detected <c>ffmpeg</c> (H.264 <c>.mp4</c> / VP8 <c>.webm</c>)
///   with deterministic fixed-step pacing and an automatic zero-dependency fallback producing a timestamped
///   contact-sheet PNG, PNG frame sequence, and <c>capture_manifest.json</c>.
/// - 32-bit generational handles (<see cref="CaptureRequestHandle"/>, <see cref="VideoRecorderHandle"/>),
///   native ring-buffer mailboxes, explicit <see cref="Cancel"/>/<see cref="StopVideoRecording"/>/<see cref="Stop"/>,
///   0 GC hot paths, and 0 native leaks.
/// </summary>
public static unsafe class CaptureSystem
{
    public const string FfmpegEnvVar = "BRING_FFMPEG_PATH";

    private const int MaxInstances = 8;

    private struct ManagedTileBuffer
    {
        public byte* Pixels;
        public nuint AllocBytes;
        public int Width;
        public int Height;
        public int FrameIndex;
        public double TimestampSeconds;
    }

    private struct ManagedVideoSession
    {
        public bool Active;
        public VideoRecorderHandle Handle;
        public VideoRecordOptions Options;
        public Process? FfmpegProcess;
        public Stream? FfmpegStdin;
        public StringBuilder? FfmpegStderr;
        public object? StderrLock;
        public bool UsingFfmpeg;
        public bool FallbackActive;
        public bool Failed;
        public string? ErrorMessage;
        public string? ResolvedVideoPath;
        public string? ResolvedContactSheetPath;
        public string? ResolvedManifestPath;
        public string? FramesDirectory;
        public string? FramesRelPrefix;
        public int EncodedWidth;
        public int EncodedHeight;
        public int SourceWidth;
        public int SourceHeight;
        public byte* ResizeScratchPtr;
        public nuint ResizeScratchBytes;
        public int FramesEncoded;
        public int SequenceFramesWritten;
        public double FirstTimestamp;
        public double LastTimestamp;
        public bool HasFirstTimestamp;
        public List<string>? WrittenFrameRelPaths;
        public List<double>? WrittenFrameTimestamps;
        public List<int>? WrittenFrameIndices;
        public List<ManagedTileBuffer>? Tiles;
        public ManagedTileBuffer LastTile;
        public bool HasLastTile;
        public int TileStride;
    }

    private struct ManagedCapturePool
    {
        public AutoResetEvent? WakeEvent;
        public ManualResetEventSlim? IdleEvent;
        public Thread? WorkerThread;
        public ManagedVideoSession[]? Recorders;
        public bool InUse;
    }

    private static readonly ManagedCapturePool[] s_pools = new ManagedCapturePool[MaxInstances];
    private static readonly object s_poolLock = new();
    private static long s_tempWriteSeq;

    private static readonly object s_ffmpegOverrideLock = new();
    private static bool s_ffmpegForceAbsentForTest;
    private static string? s_ffmpegCustomPathForTest;

    /// <summary>
    /// Overrides <c>ffmpeg</c> auto-detection for deterministic automated tests (e.g. forcing fallback mode even when
    /// <c>ffmpeg</c> is installed on CI runners). Call <see cref="ClearFfmpegOverrideForTest"/> in a <c>finally</c> block.
    /// </summary>
    public static void SetFfmpegOverrideForTest(bool forceAbsent, string? customPath = null)
    {
        lock (s_ffmpegOverrideLock)
        {
            s_ffmpegForceAbsentForTest = forceAbsent;
            s_ffmpegCustomPathForTest = customPath;
        }
    }

    public static void ClearFfmpegOverrideForTest()
    {
        lock (s_ffmpegOverrideLock)
        {
            s_ffmpegForceAbsentForTest = false;
            s_ffmpegCustomPathForTest = null;
        }
    }

    /// <summary>
    /// Auto-detects an <c>ffmpeg</c> executable via <c>BRING_FFMPEG_PATH</c>, <c>PATH</c>, or standard OS install locations.
    /// </summary>
    public static bool TryFindFfmpeg(out string ffmpegPath)
    {
        lock (s_ffmpegOverrideLock)
        {
            if (s_ffmpegForceAbsentForTest)
            {
                ffmpegPath = string.Empty;
                return false;
            }

            if (!string.IsNullOrWhiteSpace(s_ffmpegCustomPathForTest))
            {
                if (File.Exists(s_ffmpegCustomPathForTest))
                {
                    ffmpegPath = s_ffmpegCustomPathForTest;
                    return true;
                }

                ffmpegPath = string.Empty;
                return false;
            }
        }

        string? envPath = Environment.GetEnvironmentVariable(FfmpegEnvVar);
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            string trimmed = envPath.Trim().Trim('"');
            if (File.Exists(trimmed))
            {
                ffmpegPath = trimmed;
                return true;
            }
        }

        string exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            string[] dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i].Trim().Trim('"');
                if (string.IsNullOrEmpty(dir))
                {
                    continue;
                }

                try
                {
                    string candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate))
                    {
                        ffmpegPath = candidate;
                        return true;
                    }
                }
                catch
                {
                    // Skip malformed PATH entries
                }
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            string[] commonPaths =
            {
                "/opt/homebrew/bin/ffmpeg",
                "/usr/local/bin/ffmpeg",
                "/usr/bin/ffmpeg",
            };
            for (int i = 0; i < commonPaths.Length; i++)
            {
                if (File.Exists(commonPaths[i]))
                {
                    ffmpegPath = commonPaths[i];
                    return true;
                }
            }
        }

        ffmpegPath = string.Empty;
        return false;
    }

    /// <summary>
    /// Initializes <see cref="CaptureSystemState"/> in stable pinned native memory and launches the dedicated
    /// <c>BringEngine.CaptureWorker</c> background thread.
    /// </summary>
    public static void Start(
        CaptureSystemState* state,
        ref LinearArena persistentArena,
        int maxPendingScreenshots = CaptureSystemState.DefaultMaxPendingScreenshots,
        int maxRecorders = CaptureSystemState.DefaultMaxRecorders,
        int maxScheduledScreenshots = CaptureSystemState.DefaultMaxScheduledScreenshots,
        int maxInFlightVideoFrames = CaptureSystemState.DefaultMaxInFlightVideoFrames,
        LogState* log = null)
    {
        if (state == null)
        {
            throw new ArgumentNullException(nameof(state));
        }

        const int MaxHandleCapacity = (int)(HandlePacking.IndexMask + 1);
        if (maxPendingScreenshots > MaxHandleCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingScreenshots));
        }

        if (maxRecorders > MaxHandleCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRecorders));
        }

        maxPendingScreenshots = Math.Clamp(maxPendingScreenshots, 4, 4096);
        maxRecorders = Math.Clamp(maxRecorders, 1, 32);
        maxScheduledScreenshots = Math.Clamp(maxScheduledScreenshots, 4, 1024);
        maxInFlightVideoFrames = Math.Clamp(maxInFlightVideoFrames, 2, 32);

        int minWorkCap = (maxPendingScreenshots + maxRecorders * (maxInFlightVideoFrames + 4)) * 2;
        int workCap = 64;
        while (workCap < minWorkCap)
        {
            workCap <<= 1;
        }

        int minDoneCap = (maxPendingScreenshots + maxRecorders * 2) * 2;
        int doneCap = 64;
        while (doneCap < minDoneCap)
        {
            doneCap <<= 1;
        }

        int poolSlot = -1;
        lock (s_poolLock)
        {
            for (int i = 0; i < MaxInstances; i++)
            {
                if (!s_pools[i].InUse)
                {
                    s_pools[i].InUse = true;
                    s_pools[i].WakeEvent = new AutoResetEvent(false);
                    s_pools[i].IdleEvent = new ManualResetEventSlim(true);
                    s_pools[i].Recorders = new ManagedVideoSession[maxRecorders];
                    poolSlot = i;
                    break;
                }
            }
        }

        if (poolSlot < 0)
        {
            throw new InvalidOperationException("Maximum concurrent CaptureSystemState instances exceeded.");
        }

        ArenaMarker mark = persistentArena.SaveMarker();
        *state = default;

        try
        {
            state->RequestSlots = persistentArena.Alloc<CaptureRequestSlotMeta>(maxPendingScreenshots, 64);
            for (int i = 0; i < maxPendingScreenshots; i++)
            {
                state->RequestSlots[i].Generation = 1u;
            }

            state->RecorderSlots = persistentArena.Alloc<VideoRecorderSlotMeta>(maxRecorders, 64);
            for (int i = 0; i < maxRecorders; i++)
            {
                state->RecorderSlots[i].Generation = 1u;
            }

            state->ScheduledSlots = persistentArena.Alloc<ScheduledScreenshotSlot>(maxScheduledScreenshots, 64);
            state->WorkQueue = persistentArena.Alloc<CaptureWorkItem>(workCap, 64);
            state->WorkMask = workCap - 1;
            state->DoneQueue = persistentArena.Alloc<CaptureResult>(doneCap, 64);
            state->DoneMask = doneCap - 1;

            int bufferPoolCap = Math.Max(CaptureSystemState.DefaultBufferPoolCap, maxInFlightVideoFrames + 4);
            state->BufferPool = persistentArena.Alloc<PooledNativeBuffer>(bufferPoolCap, 64);
            state->BufferPoolCap = bufferPoolCap;

            state->MaxPendingScreenshots = maxPendingScreenshots;
            state->MaxRecorders = maxRecorders;
            state->MaxScheduledScreenshots = maxScheduledScreenshots;
            state->MaxInFlightVideoFrames = maxInFlightVideoFrames;
            state->PoolSlot = poolSlot;
            state->Log = log;
            Volatile.Write(ref state->Active, 1);

            nint rawPtr = (nint)state;
            var thread = new Thread(WorkerEntry)
            {
                Name = "BringEngine.CaptureWorker",
                IsBackground = true,
            };
            s_pools[poolSlot].WorkerThread = thread;
            thread.Start(rawPtr);
        }
        catch
        {
            *state = default;
            persistentArena.Rollback(mark);
            s_pools[poolSlot].WakeEvent?.Dispose();
            s_pools[poolSlot].IdleEvent?.Dispose();
            lock (s_poolLock)
            {
                s_pools[poolSlot] = default;
            }

            throw;
        }

        if (log != null && Volatile.Read(ref log->Active) != 0)
        {
            bool hasFfmpeg = TryFindFfmpeg(out _);
            LogSystem.Info(log, $"CaptureSystem started (maxScreenshots={maxPendingScreenshots}, maxRecorders={maxRecorders}, ffmpeg={(hasFfmpeg ? "detected" : "fallback")})");
        }
    }

    /// <summary>
    /// Stops the background capture worker, finalizes or aborts active recordings cleanly, frees all native
    /// capture pixel buffers, and releases managed sync primitives. Call BEFORE <see cref="LogSystem.Stop"/> and arena disposal.
    /// </summary>
    public static void Stop(CaptureSystemState* state)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref state->StopClaimed, 1, 0) != 0)
        {
            return;
        }

        int poolSlot = state->PoolSlot;
        LogState* log = state->Log;

        Volatile.Write(ref state->ShutdownFlag, 1);
        Volatile.Write(ref state->Active, 0);

        s_pools[poolSlot].WakeEvent?.Set();
        s_pools[poolSlot].WorkerThread?.Join();

        // Drain any remaining unconsumed work items so zero native pixel buffers leak
        while (TryDequeueWork(state, out CaptureWorkItem leftover))
        {
            if (leftover.PixelPtr != null && leftover.PixelAllocSize > 0)
            {
                NativeMemoryTracker.AlignedFree(leftover.PixelPtr, leftover.PixelAllocSize);
            }

            Interlocked.Decrement(ref state->PendingWorkCount.Value);
        }

        // Free all pooled native pixel buffers
        AcquireSpinLock(ref state->PoolLock.Value);
        try
        {
            for (int i = 0; i < state->BufferPoolCount; i++)
            {
                PooledNativeBuffer b = state->BufferPool[i];
                if (b.Ptr != null && b.AllocSize > 0)
                {
                    NativeMemoryTracker.AlignedFree(b.Ptr, b.AllocSize);
                }

                state->BufferPool[i] = default;
            }

            state->BufferPoolCount = 0;
        }
        finally
        {
            ReleaseSpinLock(ref state->PoolLock.Value);
        }

        // Ensure all managed recorder sessions freed any remaining native memory
        ManagedVideoSession[]? recorders = s_pools[poolSlot].Recorders;
        if (recorders != null)
        {
            for (int i = 0; i < recorders.Length; i++)
            {
                CleanupManagedRecorderNativeAndProcess(ref recorders[i]);
            }
        }

        s_pools[poolSlot].WakeEvent?.Dispose();
        s_pools[poolSlot].IdleEvent?.Dispose();
        lock (s_poolLock)
        {
            s_pools[poolSlot] = default;
        }

        if (log != null && Volatile.Read(ref log->Active) != 0)
        {
            LogSystem.Info(
                log,
                $"CaptureSystem stopped (screenshots={Volatile.Read(ref state->TotalScreenshotsCompleted.Value)}, videoFrames={Volatile.Read(ref state->TotalVideoFramesEncoded.Value)}, dropped={Volatile.Read(ref state->TotalVideoFramesDropped.Value)})");
        }
    }

    // =========================================================================
    // ONE-SHOT & SCHEDULED SCREENSHOT CAPTURE (ZERO-GC HOT PATH)
    // =========================================================================

    /// <summary>
    /// Captures the most recently rendered GPU frame on the Main/Render Thread and encodes it to PNG
    /// asynchronously on <c>BringEngine.CaptureWorker</c> (0 GC allocations on the calling thread).
    /// </summary>
    public static CaptureRequestHandle CaptureScreenshotAsync(
        CaptureSystemState* state,
        ref GpuContext gpu,
        ReadOnlySpan<char> outputPath,
        uint desiredWidth = 0u,
        uint desiredHeight = 0u,
        ulong userTag = 0UL)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || outputPath.IsEmpty)
        {
            return CaptureRequestHandle.Invalid;
        }

        if (!GpuSystem.TryGetRenderedFrameDimensions(in gpu, out uint srcW, out uint srcH))
        {
            return CaptureRequestHandle.Invalid;
        }

        uint targetW = desiredWidth > 0u ? Math.Clamp(desiredWidth, 1u, 8192u) : srcW;
        uint targetH = desiredHeight > 0u ? Math.Clamp(desiredHeight, 1u, 8192u) : srcH;
        ulong neededBytes64 = (ulong)targetW * (ulong)targetH * 4UL;
        if (neededBytes64 == 0UL || neededBytes64 > int.MaxValue)
        {
            return CaptureRequestHandle.Invalid;
        }

        byte* pixelPtr = RentPixelBuffer(state, (nuint)neededBytes64, out nuint allocSize);
        if (pixelPtr == null)
        {
            return CaptureRequestHandle.Invalid;
        }

        if (!GpuSystem.ReadRenderedFrameRgba(ref gpu, pixelPtr, allocSize, targetW, targetH, out uint outW, out uint outH, forceOpaqueAlpha: true))
        {
            ReturnPixelBuffer(state, pixelPtr, allocSize);
            return CaptureRequestHandle.Invalid;
        }

        return EnqueueScreenshotWithOwnedBuffer(state, pixelPtr, allocSize, outW, outH, outputPath, userTag, existingSlotIdx: -1, existingHandle: CaptureRequestHandle.Invalid);
    }

    /// <summary>
    /// Copies an RGBA8 pixel buffer into native capture memory and encodes it to PNG asynchronously on
    /// <c>BringEngine.CaptureWorker</c> (headless-safe, 0 GC allocations on the calling thread).
    /// </summary>
    public static CaptureRequestHandle CaptureRgbaAsync(
        CaptureSystemState* state,
        byte* rgbaPtr,
        uint width,
        uint height,
        ReadOnlySpan<char> outputPath,
        ulong userTag = 0UL)
        => CaptureRgbaAsync(state, rgbaPtr, width, height, outputPath, desiredWidth: 0u, desiredHeight: 0u, userTag: userTag);

    /// <summary>
    /// Copies (and optionally resizes) an RGBA8 pixel buffer into native capture memory and encodes it to PNG
    /// asynchronously on <c>BringEngine.CaptureWorker</c> (headless-safe, 0 GC allocations on the calling thread).
    /// </summary>
    public static CaptureRequestHandle CaptureRgbaAsync(
        CaptureSystemState* state,
        byte* rgbaPtr,
        uint width,
        uint height,
        ReadOnlySpan<char> outputPath,
        uint desiredWidth,
        uint desiredHeight,
        ulong userTag = 0UL)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || rgbaPtr == null || width == 0u || height == 0u || outputPath.IsEmpty)
        {
            return CaptureRequestHandle.Invalid;
        }

        if (width > PngEncoder.MaxImageExtent || height > PngEncoder.MaxImageExtent)
        {
            return CaptureRequestHandle.Invalid;
        }

        uint outW = desiredWidth > 0u ? Math.Clamp(desiredWidth, 1u, (uint)PngEncoder.MaxImageExtent) : width;
        uint outH = desiredHeight > 0u ? Math.Clamp(desiredHeight, 1u, (uint)PngEncoder.MaxImageExtent) : height;
        ulong byteCount64 = (ulong)outW * (ulong)outH * 4UL;
        if (byteCount64 == 0UL || byteCount64 > int.MaxValue)
        {
            return CaptureRequestHandle.Invalid;
        }

        byte* copyPtr = RentPixelBuffer(state, (nuint)byteCount64, out nuint allocSize);
        if (copyPtr == null)
        {
            return CaptureRequestHandle.Invalid;
        }

        if (outW == width && outH == height)
        {
            Buffer.MemoryCopy(rgbaPtr, copyPtr, allocSize, byteCount64);
        }
        else
        {
            RgbaImageOps.ResizeRgba(rgbaPtr, (int)width, (int)height, copyPtr, (int)outW, (int)outH);
        }

        return EnqueueScreenshotWithOwnedBuffer(state, copyPtr, allocSize, outW, outH, outputPath, userTag, existingSlotIdx: -1, existingHandle: CaptureRequestHandle.Invalid);
    }

    /// <summary>
    /// Schedules a screenshot to be captured automatically when <see cref="ProcessScheduledScreenshots"/>
    /// reaches <paramref name="targetFrame"/>. Returns a generational handle supporting <see cref="Cancel"/>.
    /// </summary>
    public static CaptureRequestHandle ScheduleScreenshot(
        CaptureSystemState* state,
        ulong targetFrame,
        ReadOnlySpan<char> outputPath,
        uint desiredWidth = 0u,
        uint desiredHeight = 0u,
        ulong userTag = 0UL)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || outputPath.IsEmpty)
        {
            return CaptureRequestHandle.Invalid;
        }

        if (!TryAllocateRequestSlot(state, out int reqSlot, out CaptureRequestHandle handle))
        {
            return CaptureRequestHandle.Invalid;
        }

        AcquireSpinLock(ref state->ScheduledLock.Value);
        int schedIdx = -1;
        for (int i = 0; i < state->MaxScheduledScreenshots; i++)
        {
            if (state->ScheduledSlots[i].Active == 0)
            {
                schedIdx = i;
                state->ScheduledSlots[i] = new ScheduledScreenshotSlot
                {
                    Handle = handle,
                    TargetFrame = targetFrame,
                    Width = desiredWidth,
                    Height = desiredHeight,
                    UserTag = userTag,
                    OutputPath = FixedString256.From(outputPath),
                    Active = 1,
                };
                state->ScheduledCount++;
                break;
            }
        }
        ReleaseSpinLock(ref state->ScheduledLock.Value);

        if (schedIdx < 0)
        {
            ReleaseRequestSlotImmediate(state, reqSlot);
            return CaptureRequestHandle.Invalid;
        }

        return handle;
    }

    /// <summary>
    /// Checks scheduled screenshots for <paramref name="currentFrame"/> and dispatches any due captures
    /// asynchronously from <paramref name="gpu"/>. 0 GC allocations (fast ~1ns early-out when none scheduled).
    /// </summary>
    public static int ProcessScheduledScreenshots(CaptureSystemState* state, ref GpuContext gpu, ulong currentFrame)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0)
        {
            return 0;
        }

        if (Volatile.Read(ref state->ScheduledCount) <= 0)
        {
            return 0;
        }

        int triggered = 0;
        Span<char> pathChars = stackalloc char[FixedString256.MaxBytes];
        for (int i = 0; i < state->MaxScheduledScreenshots; i++)
        {
            ScheduledScreenshotSlot due = default;
            bool hasDue = false;

            AcquireSpinLock(ref state->ScheduledLock.Value);
            if (state->ScheduledSlots[i].Active != 0 && state->ScheduledSlots[i].TargetFrame <= currentFrame)
            {
                due = state->ScheduledSlots[i];
                state->ScheduledSlots[i].Active = 0;
                state->ScheduledCount--;
                hasDue = true;
            }
            ReleaseSpinLock(ref state->ScheduledLock.Value);

            if (!hasDue)
            {
                continue;
            }

            uint slotIdx = due.Handle.Index;
            if (slotIdx >= (uint)state->MaxPendingScreenshots)
            {
                continue;
            }

            if (Volatile.Read(ref state->RequestSlots[slotIdx].CancelRequested) != 0)
            {
                EnqueueDoneRequest(state, (int)slotIdx, new CaptureResult
                {
                    RequestHandle = due.Handle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.Cancelled,
                    UserTag = due.UserTag,
                    OutputPath = due.OutputPath,
                });
                continue;
            }

            if (!GpuSystem.TryGetRenderedFrameDimensions(in gpu, out uint srcW, out uint srcH))
            {
                EnqueueDoneRequest(state, (int)slotIdx, new CaptureResult
                {
                    RequestHandle = due.Handle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.GpuError,
                    UserTag = due.UserTag,
                    OutputPath = due.OutputPath,
                    Error = FixedString256.From("No rendered GPU color target available for scheduled screenshot."),
                });
                continue;
            }

            uint targetW = due.Width > 0u ? Math.Clamp(due.Width, 1u, 8192u) : srcW;
            uint targetH = due.Height > 0u ? Math.Clamp(due.Height, 1u, 8192u) : srcH;
            ulong neededBytes64 = (ulong)targetW * (ulong)targetH * 4UL;
            nuint ownedAllocSize = 0;
            byte* pixelPtr = neededBytes64 > 0UL && neededBytes64 <= int.MaxValue
                ? RentPixelBuffer(state, (nuint)neededBytes64, out ownedAllocSize)
                : null;

            if (pixelPtr == null || !GpuSystem.ReadRenderedFrameRgba(ref gpu, pixelPtr, ownedAllocSize, targetW, targetH, out uint outW, out uint outH, forceOpaqueAlpha: true))
            {
                if (pixelPtr != null)
                {
                    ReturnPixelBuffer(state, pixelPtr, ownedAllocSize);
                }

                EnqueueDoneRequest(state, (int)slotIdx, new CaptureResult
                {
                    RequestHandle = due.Handle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.GpuError,
                    UserTag = due.UserTag,
                    OutputPath = due.OutputPath,
                    Error = FixedString256.From("GPU readback failed for scheduled screenshot."),
                });
                continue;
            }

            int pathLen = DecodeUtf8ToChars(in due.OutputPath, pathChars);
            CaptureRequestHandle queued = EnqueueScreenshotWithOwnedBuffer(
                state,
                pixelPtr,
                ownedAllocSize,
                outW,
                outH,
                pathChars.Slice(0, pathLen),
                due.UserTag,
                existingSlotIdx: (int)slotIdx,
                existingHandle: due.Handle);

            if (queued.IsValid)
            {
                triggered++;
            }
        }

        return triggered;
    }

    /// <summary>
    /// Headless RGBA8 equivalent of <see cref="ProcessScheduledScreenshots(CaptureSystemState*, ref GpuContext, ulong)"/>
    /// for tests and offscreen software pipelines without an SDL3 GPU device (0 GC allocations).
    /// </summary>
    public static int ProcessScheduledScreenshotsRgba(
        CaptureSystemState* state,
        byte* rgbaPtr,
        uint width,
        uint height,
        ulong currentFrame)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || rgbaPtr == null || width == 0u || height == 0u)
        {
            return 0;
        }

        if (Volatile.Read(ref state->ScheduledCount) <= 0)
        {
            return 0;
        }

        int triggered = 0;
        ulong byteCount64 = (ulong)width * (ulong)height * 4UL;
        if (byteCount64 == 0UL || byteCount64 > int.MaxValue)
        {
            return 0;
        }

        Span<char> pathChars = stackalloc char[FixedString256.MaxBytes];
        for (int i = 0; i < state->MaxScheduledScreenshots; i++)
        {
            ScheduledScreenshotSlot due = default;
            bool hasDue = false;

            AcquireSpinLock(ref state->ScheduledLock.Value);
            if (state->ScheduledSlots[i].Active != 0 && state->ScheduledSlots[i].TargetFrame <= currentFrame)
            {
                due = state->ScheduledSlots[i];
                state->ScheduledSlots[i].Active = 0;
                state->ScheduledCount--;
                hasDue = true;
            }
            ReleaseSpinLock(ref state->ScheduledLock.Value);

            if (!hasDue)
            {
                continue;
            }

            uint slotIdx = due.Handle.Index;
            if (slotIdx >= (uint)state->MaxPendingScreenshots)
            {
                continue;
            }

            if (Volatile.Read(ref state->RequestSlots[slotIdx].CancelRequested) != 0)
            {
                EnqueueDoneRequest(state, (int)slotIdx, new CaptureResult
                {
                    RequestHandle = due.Handle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.Cancelled,
                    UserTag = due.UserTag,
                    OutputPath = due.OutputPath,
                });
                continue;
            }

            uint outW = due.Width > 0u ? Math.Clamp(due.Width, 1u, (uint)PngEncoder.MaxImageExtent) : width;
            uint outH = due.Height > 0u ? Math.Clamp(due.Height, 1u, (uint)PngEncoder.MaxImageExtent) : height;
            ulong outBytes64 = (ulong)outW * (ulong)outH * 4UL;
            nuint allocSize = 0;
            byte* copyPtr = outBytes64 > 0UL && outBytes64 <= int.MaxValue
                ? RentPixelBuffer(state, (nuint)outBytes64, out allocSize)
                : null;
            if (copyPtr == null)
            {
                EnqueueDoneRequest(state, (int)slotIdx, new CaptureResult
                {
                    RequestHandle = due.Handle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.EncodeError,
                    UserTag = due.UserTag,
                    OutputPath = due.OutputPath,
                    Error = FixedString256.From("Failed allocating native buffer for scheduled screenshot."),
                });
                continue;
            }

            if (outW == width && outH == height)
            {
                Buffer.MemoryCopy(rgbaPtr, copyPtr, allocSize, outBytes64);
            }
            else
            {
                RgbaImageOps.ResizeRgba(rgbaPtr, (int)width, (int)height, copyPtr, (int)outW, (int)outH);
            }

            int pathLen = DecodeUtf8ToChars(in due.OutputPath, pathChars);
            CaptureRequestHandle queued = EnqueueScreenshotWithOwnedBuffer(
                state,
                copyPtr,
                allocSize,
                outW,
                outH,
                pathChars.Slice(0, pathLen),
                due.UserTag,
                existingSlotIdx: (int)slotIdx,
                existingHandle: due.Handle);

            if (queued.IsValid)
            {
                triggered++;
            }
        }

        return triggered;
    }

    /// <summary>
    /// Cancels an in-flight or scheduled screenshot request by generational handle (0 GC).
    /// </summary>
    public static bool Cancel(CaptureSystemState* state, CaptureRequestHandle handle)
    {
        if (state == null || !handle.IsValid)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxPendingScreenshots)
        {
            return false;
        }

        bool cancelled = false;
        AcquireSpinLock(ref state->SlotLock.Value);
        if (state->RequestSlots[idx].Generation == handle.Generation &&
            state->RequestSlots[idx].State == 1 &&
            Volatile.Read(ref state->RequestSlots[idx].CancelRequested) == 0)
        {
            Volatile.Write(ref state->RequestSlots[idx].CancelRequested, 1);
            cancelled = true;
        }
        ReleaseSpinLock(ref state->SlotLock.Value);

        if (cancelled && Volatile.Read(ref state->ScheduledCount) > 0)
        {
            ScheduledScreenshotSlot found = default;
            bool wasScheduled = false;

            AcquireSpinLock(ref state->ScheduledLock.Value);
            for (int i = 0; i < state->MaxScheduledScreenshots; i++)
            {
                if (state->ScheduledSlots[i].Active != 0 && state->ScheduledSlots[i].Handle == handle)
                {
                    found = state->ScheduledSlots[i];
                    state->ScheduledSlots[i].Active = 0;
                    state->ScheduledCount--;
                    wasScheduled = true;
                    break;
                }
            }
            ReleaseSpinLock(ref state->ScheduledLock.Value);

            if (wasScheduled)
            {
                EnqueueDoneRequest(state, (int)idx, new CaptureResult
                {
                    RequestHandle = handle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.Cancelled,
                    UserTag = found.UserTag,
                    OutputPath = found.OutputPath,
                });
            }
        }

        return cancelled;
    }

    // =========================================================================
    // BACKGROUND VIDEO / CLIP RECORDING (FFMPEG + ZERO-DEPENDENCY FALLBACK)
    // =========================================================================

    /// <summary>
    /// Starts a background video/clip recording session on <c>BringEngine.CaptureWorker</c>.
    /// Automatically uses <c>ffmpeg</c> if present (for <c>.mp4</c>/<c>.webm</c>) or gracefully falls back
    /// to a timestamped contact-sheet PNG + PNG frame sequence + <c>capture_manifest.json</c>.
    /// </summary>
    public static VideoRecorderHandle StartVideoRecording(CaptureSystemState* state, in VideoRecordOptions options)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || options.OutputPath.Length <= 0)
        {
            return VideoRecorderHandle.Invalid;
        }

        VideoRecordOptions sanitized = options;
        sanitized.Fps = sanitized.Fps > 0 ? Math.Clamp(sanitized.Fps, 1, 120) : VideoRecordOptions.DefaultFps;
        sanitized.MaxDurationSeconds = float.IsFinite(sanitized.MaxDurationSeconds) && sanitized.MaxDurationSeconds > 0f ? sanitized.MaxDurationSeconds : 0f;
        sanitized.MaxFrames = sanitized.MaxFrames > 0 ? sanitized.MaxFrames : 0;
        sanitized.Crf = sanitized.Crf > 0 ? Math.Clamp(sanitized.Crf, 0, 51) : VideoRecordOptions.DefaultCrf;
        sanitized.ContactSheetColumns = sanitized.ContactSheetColumns > 0 ? Math.Clamp(sanitized.ContactSheetColumns, 1, 16) : VideoRecordOptions.DefaultContactSheetColumns;
        sanitized.ContactSheetMaxTiles = sanitized.ContactSheetMaxTiles > 0 ? Math.Clamp(sanitized.ContactSheetMaxTiles, 1, 64) : VideoRecordOptions.DefaultContactSheetMaxTiles;
        sanitized.ContactSheetTileWidth = sanitized.ContactSheetTileWidth > 0 ? Math.Clamp(sanitized.ContactSheetTileWidth, 32, 1920) : VideoRecordOptions.DefaultContactSheetTileWidth;
        sanitized.ContactSheetTileHeight = sanitized.ContactSheetTileHeight > 0 ? Math.Clamp(sanitized.ContactSheetTileHeight, 32, 1080) : VideoRecordOptions.DefaultContactSheetTileHeight;
        sanitized.MaxFallbackSequenceFrames = sanitized.MaxFallbackSequenceFrames > 0 ? Math.Clamp(sanitized.MaxFallbackSequenceFrames, 1, 10000) : VideoRecordOptions.DefaultMaxFallbackSequenceFrames;

        if (sanitized.MaxFrames == 0 && sanitized.MaxDurationSeconds > 0f)
        {
            double framesD = Math.Ceiling((double)sanitized.MaxDurationSeconds * sanitized.Fps);
            sanitized.MaxFrames = (int)Math.Clamp(framesD, 1.0, 1_000_000_000.0);
        }

        int slotIdx = -1;
        uint gen = 0u;
        AcquireSpinLock(ref state->SlotLock.Value);
        for (int i = 0; i < state->MaxRecorders; i++)
        {
            if (state->RecorderSlots[i].State == 0)
            {
                gen = state->RecorderSlots[i].Generation;
                state->RecorderSlots[i] = new VideoRecorderSlotMeta
                {
                    Generation = gen,
                    State = 1,
                    CancelRequested = 0,
                    InFlightFrames = 0,
                    FramesSubmitted = 0,
                    FramesDropped = 0,
                    ElapsedSeconds = 0.0,
                    AccumulatorSeconds = 0.0,
                    TargetWidth = sanitized.Width,
                    TargetHeight = sanitized.Height,
                    TargetFps = sanitized.Fps,
                    MaxDurationSeconds = sanitized.MaxDurationSeconds,
                    MaxFrames = sanitized.MaxFrames,
                    TimingMode = sanitized.TimingMode,
                    AutoStopTriggered = 0,
                    HasCapturedFirstFrame = 0,
                    UserTag = sanitized.UserTag,
                };
                slotIdx = i;
                break;
            }
        }
        ReleaseSpinLock(ref state->SlotLock.Value);

        if (slotIdx < 0)
        {
            return VideoRecorderHandle.Invalid;
        }

        VideoRecorderHandle handle = VideoRecorderHandle.Create((uint)slotIdx, gen);
        var item = new CaptureWorkItem
        {
            Kind = CaptureWorkKind.VideoStart,
            SlotIndex = slotIdx,
            RecorderHandle = handle,
            UserTag = sanitized.UserTag,
            OutputPath = sanitized.OutputPath,
            VideoOptions = sanitized,
        };

        if (!TryEnqueueWork(state, in item))
        {
            AcquireSpinLock(ref state->SlotLock.Value);
            state->RecorderSlots[slotIdx].State = 0;
            ReleaseSpinLock(ref state->SlotLock.Value);
            return VideoRecorderHandle.Invalid;
        }

        return handle;
    }

    /// <summary>
    /// Samples and captures a GPU video frame at the recorder's configured FPS cadence (0 GC allocations).
    /// Automatically stops the recording once <see cref="VideoRecordOptions.MaxDurationSeconds"/> or
    /// <see cref="VideoRecordOptions.MaxFrames"/> is reached. Returns <c>true</c> if a frame was captured this step.
    /// </summary>
    public static bool CaptureVideoFrame(
        CaptureSystemState* state,
        VideoRecorderHandle handle,
        ref GpuContext gpu,
        float deltaTime)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || !handle.IsValid)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxRecorders)
        {
            return false;
        }

        if (!TryPrepareTimedVideoFrame(state, idx, handle.Generation, deltaTime, out uint targetW, out uint targetH, out double timestamp, out double nextElapsed, out double nextAccum, out bool hitAutoStop))
        {
            if (hitAutoStop)
            {
                StopVideoRecording(state, handle);
            }

            return false;
        }

        if (!GpuSystem.TryGetRenderedFrameDimensions(in gpu, out uint srcW, out uint srcH))
        {
            return false;
        }

        uint reqW = targetW > 0u ? Math.Clamp(targetW, 1u, 8192u) : srcW;
        uint reqH = targetH > 0u ? Math.Clamp(targetH, 1u, 8192u) : srcH;
        ulong neededBytes64 = (ulong)reqW * (ulong)reqH * 4UL;
        if (neededBytes64 == 0UL || neededBytes64 > int.MaxValue)
        {
            return false;
        }

        if (!WaitOrDropForVideoBackpressure(state, idx, handle.Generation))
        {
            return false;
        }

        byte* pixelPtr = RentPixelBuffer(state, (nuint)neededBytes64, out nuint allocSize);
        if (pixelPtr == null)
        {
            return false;
        }

        if (!GpuSystem.ReadRenderedFrameRgba(ref gpu, pixelPtr, allocSize, reqW, reqH, out uint outW, out uint outH, forceOpaqueAlpha: true))
        {
            ReturnPixelBuffer(state, pixelPtr, allocSize);
            return false;
        }

        bool queued = EnqueueVideoFrameWithOwnedBuffer(
            state,
            idx,
            handle,
            pixelPtr,
            allocSize,
            outW,
            outH,
            timestamp,
            commitTimedState: true,
            nextElapsed,
            nextAccum,
            out bool reachedLimit);
        if (reachedLimit || hitAutoStop)
        {
            StopVideoRecording(state, handle);
        }

        return queued;
    }

    /// <summary>
    /// Headless RGBA8 equivalent of <see cref="CaptureVideoFrame"/> sharing identical FPS cadence,
    /// <see cref="VideoRecordOptions.MaxDurationSeconds"/>/<see cref="VideoRecordOptions.MaxFrames"/> auto-stop,
    /// 0.0-relative video timestamps, backpressure policy, and optional software resizing (0 GC allocations).
    /// </summary>
    public static bool CaptureVideoFrameRgba(
        CaptureSystemState* state,
        VideoRecorderHandle handle,
        byte* rgbaPtr,
        uint width,
        uint height,
        float deltaTime)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || !handle.IsValid || rgbaPtr == null || width == 0u || height == 0u)
        {
            return false;
        }

        if (width > PngEncoder.MaxImageExtent || height > PngEncoder.MaxImageExtent)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxRecorders)
        {
            return false;
        }

        if (!TryPrepareTimedVideoFrame(state, idx, handle.Generation, deltaTime, out uint targetW, out uint targetH, out double timestamp, out double nextElapsed, out double nextAccum, out bool hitAutoStop))
        {
            if (hitAutoStop)
            {
                StopVideoRecording(state, handle);
            }

            return false;
        }

        uint outW = targetW > 0u ? Math.Clamp(targetW, 1u, (uint)PngEncoder.MaxImageExtent) : width;
        uint outH = targetH > 0u ? Math.Clamp(targetH, 1u, (uint)PngEncoder.MaxImageExtent) : height;
        ulong neededBytes64 = (ulong)outW * (ulong)outH * 4UL;
        if (neededBytes64 == 0UL || neededBytes64 > int.MaxValue)
        {
            return false;
        }

        if (!WaitOrDropForVideoBackpressure(state, idx, handle.Generation))
        {
            return false;
        }

        byte* copyPtr = RentPixelBuffer(state, (nuint)neededBytes64, out nuint allocSize);
        if (copyPtr == null)
        {
            return false;
        }

        if (outW == width && outH == height)
        {
            Buffer.MemoryCopy(rgbaPtr, copyPtr, allocSize, neededBytes64);
        }
        else
        {
            RgbaImageOps.ResizeRgba(rgbaPtr, (int)width, (int)height, copyPtr, (int)outW, (int)outH);
        }

        bool queued = EnqueueVideoFrameWithOwnedBuffer(
            state,
            idx,
            handle,
            copyPtr,
            allocSize,
            outW,
            outH,
            timestamp,
            commitTimedState: true,
            nextElapsed,
            nextAccum,
            out bool reachedLimit);
        if (reachedLimit || hitAutoStop)
        {
            StopVideoRecording(state, handle);
        }

        return queued;
    }

    /// <summary>
    /// Submits a raw RGBA8 frame directly to an active video recorder (headless-safe, 0 GC allocations).
    /// Useful for headless tests, offscreen procedural rendering, or custom software pipelines.
    /// </summary>
    public static bool SubmitVideoFrameRgba(
        CaptureSystemState* state,
        VideoRecorderHandle handle,
        byte* rgbaPtr,
        uint width,
        uint height,
        double timestampSeconds)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || !handle.IsValid || rgbaPtr == null || width == 0u || height == 0u)
        {
            return false;
        }

        if (width > PngEncoder.MaxImageExtent || height > PngEncoder.MaxImageExtent)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxRecorders)
        {
            return false;
        }

        AcquireSpinLock(ref state->SlotLock.Value);
        bool valid = state->RecorderSlots[idx].Generation == handle.Generation && state->RecorderSlots[idx].State == 1;
        ReleaseSpinLock(ref state->SlotLock.Value);
        if (!valid)
        {
            return false;
        }

        if (!WaitOrDropForVideoBackpressure(state, idx, handle.Generation))
        {
            return false;
        }

        ulong byteCount64 = (ulong)width * (ulong)height * 4UL;
        if (byteCount64 == 0UL || byteCount64 > int.MaxValue)
        {
            return false;
        }

        byte* copyPtr = RentPixelBuffer(state, (nuint)byteCount64, out nuint allocSize);
        if (copyPtr == null)
        {
            return false;
        }

        Buffer.MemoryCopy(rgbaPtr, copyPtr, allocSize, byteCount64);
        bool queued = EnqueueVideoFrameWithOwnedBuffer(
            state,
            idx,
            handle,
            copyPtr,
            allocSize,
            width,
            height,
            timestampSeconds,
            commitTimedState: false,
            nextElapsed: 0.0,
            nextAccum: 0.0,
            out bool reachedLimit);
        if (reachedLimit)
        {
            StopVideoRecording(state, handle);
        }

        return queued;
    }

    /// <summary>
    /// Requests clean finalization of an active video recording (flushes ffmpeg or writes contact sheet + manifest).
    /// Poll <see cref="PollCompleted"/> to receive the finalized <see cref="CaptureResult"/>.
    /// </summary>
    public static bool StopVideoRecording(CaptureSystemState* state, VideoRecorderHandle handle)
    {
        return RequestVideoStopInternal(state, handle, cancel: false);
    }

    /// <summary>
    /// Cancels an active video recording without writing final output files (0 GC).
    /// </summary>
    public static bool CancelVideoRecording(CaptureSystemState* state, VideoRecorderHandle handle)
    {
        return RequestVideoStopInternal(state, handle, cancel: true);
    }

    public static bool TryGetVideoRecorderStatus(CaptureSystemState* state, VideoRecorderHandle handle, out VideoRecorderStatus status)
    {
        status = default;
        if (state == null || !handle.IsValid)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxRecorders)
        {
            return false;
        }

        AcquireSpinLock(ref state->SlotLock.Value);
        ref VideoRecorderSlotMeta meta = ref state->RecorderSlots[idx];
        bool ok = meta.Generation == handle.Generation && meta.State != 0;
        if (ok)
        {
            status = new VideoRecorderStatus
            {
                Handle = handle,
                IsActive = (byte)(meta.State == 1 ? 1 : 0),
                IsStopping = (byte)(meta.State == 2 ? 1 : 0),
                AutoStopTriggered = meta.AutoStopTriggered,
                FramesSubmitted = meta.FramesSubmitted,
                FramesDropped = meta.FramesDropped,
                InFlightFrames = Volatile.Read(ref meta.InFlightFrames),
                ElapsedSeconds = meta.ElapsedSeconds,
            };
        }
        ReleaseSpinLock(ref state->SlotLock.Value);
        return ok;
    }

    /// <summary>
    /// Pops the next completed screenshot or finalized video result from the native mailbox (0 GC bytes).
    /// </summary>
    public static bool PollCompleted(CaptureSystemState* state, out CaptureResult result)
    {
        if (state == null)
        {
            result = default;
            return false;
        }

        if (!TryDequeueDoneRaw(state, out result))
        {
            return false;
        }

        if (result.OpKind == CaptureOpKind.Screenshot && result.RequestHandle.IsValid)
        {
            uint idx = result.RequestHandle.Index;
            if (idx < (uint)state->MaxPendingScreenshots)
            {
                AcquireSpinLock(ref state->SlotLock.Value);
                if (state->RequestSlots[idx].Generation == result.RequestHandle.Generation)
                {
                    uint nextGen = HandlePacking.NextGeneration(state->RequestSlots[idx].Generation);
                    Volatile.Write(ref state->RequestSlots[idx].Generation, nextGen);
                    Volatile.Write(ref state->RequestSlots[idx].CancelRequested, 0);
                    Volatile.Write(ref state->RequestSlots[idx].State, 0);
                }
                ReleaseSpinLock(ref state->SlotLock.Value);
            }
        }
        else if (result.OpKind == CaptureOpKind.VideoFinalized && result.RecorderHandle.IsValid)
        {
            uint idx = result.RecorderHandle.Index;
            if (idx < (uint)state->MaxRecorders)
            {
                AcquireSpinLock(ref state->SlotLock.Value);
                if (state->RecorderSlots[idx].Generation == result.RecorderHandle.Generation)
                {
                    uint nextGen = HandlePacking.NextGeneration(state->RecorderSlots[idx].Generation);
                    state->RecorderSlots[idx] = new VideoRecorderSlotMeta { Generation = nextGen, State = 0 };
                }
                ReleaseSpinLock(ref state->SlotLock.Value);
            }
        }

        return true;
    }

    /// <summary>
    /// Blocks until all queued screenshot and video work items have finished processing on the worker thread
    /// (ideal before shutdown or script exit).
    /// </summary>
    public static bool WaitForIdle(CaptureSystemState* state, int timeoutMs = 30000)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0)
        {
            return true;
        }

        if (Volatile.Read(ref state->PendingWorkCount.Value) <= 0)
        {
            return true;
        }

        ManualResetEventSlim? idle = s_pools[state->PoolSlot].IdleEvent;
        if (idle == null)
        {
            return true;
        }

        return idle.Wait(Math.Max(0, timeoutMs));
    }

    // =========================================================================
    // INTERNAL SCHEDULING, QUEUEING & WORKER THREAD
    // =========================================================================

    private static bool TryAllocateRequestSlot(CaptureSystemState* state, out int slotIdx, out CaptureRequestHandle handle)
    {
        slotIdx = -1;
        uint gen = 0u;

        AcquireSpinLock(ref state->SlotLock.Value);
        for (int i = 0; i < state->MaxPendingScreenshots; i++)
        {
            if (state->RequestSlots[i].State == 0)
            {
                state->RequestSlots[i].State = 1;
                state->RequestSlots[i].CancelRequested = 0;
                gen = state->RequestSlots[i].Generation;
                slotIdx = i;
                break;
            }
        }
        ReleaseSpinLock(ref state->SlotLock.Value);

        if (slotIdx < 0)
        {
            handle = CaptureRequestHandle.Invalid;
            return false;
        }

        handle = CaptureRequestHandle.Create((uint)slotIdx, gen);
        return true;
    }

    private static void ReleaseRequestSlotImmediate(CaptureSystemState* state, int slotIdx)
    {
        AcquireSpinLock(ref state->SlotLock.Value);
        Volatile.Write(ref state->RequestSlots[slotIdx].CancelRequested, 0);
        Volatile.Write(ref state->RequestSlots[slotIdx].State, 0);
        ReleaseSpinLock(ref state->SlotLock.Value);
    }

    private static CaptureRequestHandle EnqueueScreenshotWithOwnedBuffer(
        CaptureSystemState* state,
        byte* pixelPtr,
        nuint pixelAllocSize,
        uint width,
        uint height,
        ReadOnlySpan<char> outputPath,
        ulong userTag,
        int existingSlotIdx,
        CaptureRequestHandle existingHandle)
    {
        int slotIdx = existingSlotIdx;
        CaptureRequestHandle handle = existingHandle;
        bool allocatedSlot = false;

        if (slotIdx < 0)
        {
            if (!TryAllocateRequestSlot(state, out slotIdx, out handle))
            {
                ReturnPixelBuffer(state, pixelPtr, pixelAllocSize);
                return CaptureRequestHandle.Invalid;
            }

            allocatedSlot = true;
        }

        var item = new CaptureWorkItem
        {
            Kind = CaptureWorkKind.Screenshot,
            SlotIndex = slotIdx,
            RequestHandle = handle,
            UserTag = userTag,
            PixelPtr = pixelPtr,
            PixelAllocSize = pixelAllocSize,
            Width = width,
            Height = height,
            OutputPath = FixedString256.From(outputPath),
        };

        if (!TryEnqueueWork(state, in item))
        {
            ReturnPixelBuffer(state, pixelPtr, pixelAllocSize);
            if (allocatedSlot)
            {
                ReleaseRequestSlotImmediate(state, slotIdx);
            }
            else
            {
                EnqueueDoneRequest(state, slotIdx, new CaptureResult
                {
                    RequestHandle = handle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.QueueFull,
                    UserTag = userTag,
                    OutputPath = item.OutputPath,
                    Error = FixedString256.From("Capture work queue is full."),
                });
            }

            return CaptureRequestHandle.Invalid;
        }

        return handle;
    }

    private static bool TryPrepareTimedVideoFrame(
        CaptureSystemState* state,
        uint idx,
        uint expectedGen,
        float deltaTime,
        out uint targetW,
        out uint targetH,
        out double timestamp,
        out double nextElapsed,
        out double nextAccum,
        out bool hitAutoStop)
    {
        targetW = 0u;
        targetH = 0u;
        timestamp = 0.0;
        nextElapsed = 0.0;
        nextAccum = 0.0;
        hitAutoStop = false;

        double dt = float.IsFinite(deltaTime) && deltaTime > 0f ? deltaTime : 0.0;

        AcquireSpinLock(ref state->SlotLock.Value);
        try
        {
            ref VideoRecorderSlotMeta meta = ref state->RecorderSlots[idx];
            if (meta.Generation != expectedGen || meta.State != 1)
            {
                return false;
            }

            if (meta.MaxFrames > 0 && meta.FramesSubmitted >= meta.MaxFrames)
            {
                meta.AutoStopTriggered = 1;
                hitAutoStop = true;
                return false;
            }

            double frameInterval = 1.0 / Math.Max(1, meta.TargetFps);

            // Do NOT mutate HasCapturedFirstFrame / ElapsedSeconds / AccumulatorSeconds when a frame is due
            // until the GPU/RGBA readback actually succeeds and is committed in EnqueueVideoFrameWithOwnedBuffer.
            if (meta.HasCapturedFirstFrame == 0)
            {
                targetW = meta.TargetWidth;
                targetH = meta.TargetHeight;
                timestamp = 0.0;
                nextElapsed = 0.0;
                nextAccum = 0.0;
                return true;
            }

            double candidateElapsed = meta.ElapsedSeconds + dt;
            double candidateAccum = meta.AccumulatorSeconds + dt;

            if (meta.MaxDurationSeconds > 0f && candidateElapsed >= meta.MaxDurationSeconds + 1e-6)
            {
                meta.ElapsedSeconds = candidateElapsed;
                meta.AutoStopTriggered = 1;
                hitAutoStop = true;
                return false;
            }

            if (candidateAccum + 1e-6 < frameInterval)
            {
                meta.ElapsedSeconds = candidateElapsed;
                meta.AccumulatorSeconds = candidateAccum;
                return false;
            }

            if (meta.TimingMode == VideoTimingMode.DeterministicFixedStep)
            {
                candidateAccum -= frameInterval;
                if (candidateAccum < 0.0)
                {
                    candidateAccum = 0.0;
                }
                else if (candidateAccum > frameInterval)
                {
                    candidateAccum %= frameInterval;
                }
            }
            else
            {
                candidateAccum %= frameInterval;
            }

            targetW = meta.TargetWidth;
            targetH = meta.TargetHeight;
            timestamp = meta.FramesSubmitted * frameInterval;
            nextElapsed = candidateElapsed;
            nextAccum = candidateAccum;
            return true;
        }
        finally
        {
            ReleaseSpinLock(ref state->SlotLock.Value);
        }
    }

    private static bool WaitOrDropForVideoBackpressure(CaptureSystemState* state, uint idx, uint expectedGen)
    {
        int limit = state->MaxInFlightVideoFrames;
        VideoTimingMode timingMode;

        AcquireSpinLock(ref state->SlotLock.Value);
        ref VideoRecorderSlotMeta meta = ref state->RecorderSlots[idx];
        if (meta.Generation != expectedGen || meta.State != 1)
        {
            ReleaseSpinLock(ref state->SlotLock.Value);
            return false;
        }

        timingMode = meta.TimingMode;
        if (Volatile.Read(ref meta.InFlightFrames) < limit)
        {
            ReleaseSpinLock(ref state->SlotLock.Value);
            return true;
        }

        if (timingMode == VideoTimingMode.RealTime)
        {
            meta.FramesDropped++;
            Interlocked.Increment(ref state->TotalVideoFramesDropped.Value);
            ReleaseSpinLock(ref state->SlotLock.Value);
            return false;
        }
        ReleaseSpinLock(ref state->SlotLock.Value);

        // Deterministic fixed-step mode: wait briefly for background worker so video pacing never loses frames
        int spins = 0;
        while (Volatile.Read(ref state->ShutdownFlag) == 0)
        {
            AcquireSpinLock(ref state->SlotLock.Value);
            bool stillActive = state->RecorderSlots[idx].Generation == expectedGen &&
                               state->RecorderSlots[idx].State == 1 &&
                               Volatile.Read(ref state->RecorderSlots[idx].CancelRequested) == 0;
            int inflight = Volatile.Read(ref state->RecorderSlots[idx].InFlightFrames);
            ReleaseSpinLock(ref state->SlotLock.Value);

            if (!stillActive)
            {
                return false;
            }

            if (inflight < limit)
            {
                return true;
            }

            if (++spins < 16)
            {
                Thread.Yield();
            }
            else
            {
                Thread.Sleep(1);
            }
        }

        return false;
    }

    private static bool EnqueueVideoFrameWithOwnedBuffer(
        CaptureSystemState* state,
        uint idx,
        VideoRecorderHandle handle,
        byte* pixelPtr,
        nuint pixelAllocSize,
        uint width,
        uint height,
        double timestampSeconds,
        bool commitTimedState,
        double nextElapsed,
        double nextAccum,
        out bool reachedLimit)
    {
        reachedLimit = false;
        int frameIndex;
        ulong userTag;

        AcquireSpinLock(ref state->SlotLock.Value);
        ref VideoRecorderSlotMeta meta = ref state->RecorderSlots[idx];
        if (meta.Generation != handle.Generation || meta.State != 1)
        {
            ReleaseSpinLock(ref state->SlotLock.Value);
            ReturnPixelBuffer(state, pixelPtr, pixelAllocSize);
            return false;
        }

        if (commitTimedState)
        {
            meta.HasCapturedFirstFrame = 1;
            meta.ElapsedSeconds = nextElapsed;
            meta.AccumulatorSeconds = nextAccum;
        }

        frameIndex = meta.FramesSubmitted++;
        userTag = meta.UserTag;
        Interlocked.Increment(ref meta.InFlightFrames);
        if (meta.MaxFrames > 0 && meta.FramesSubmitted >= meta.MaxFrames)
        {
            meta.AutoStopTriggered = 1;
            reachedLimit = true;
        }
        ReleaseSpinLock(ref state->SlotLock.Value);

        var item = new CaptureWorkItem
        {
            Kind = CaptureWorkKind.VideoFrame,
            SlotIndex = (int)idx,
            RecorderHandle = handle,
            UserTag = userTag,
            PixelPtr = pixelPtr,
            PixelAllocSize = pixelAllocSize,
            Width = width,
            Height = height,
            FrameIndex = frameIndex,
            TimestampSeconds = timestampSeconds,
        };

        if (!TryEnqueueWork(state, in item))
        {
            ReturnPixelBuffer(state, pixelPtr, pixelAllocSize);
            AcquireSpinLock(ref state->SlotLock.Value);
            if (state->RecorderSlots[idx].Generation == handle.Generation)
            {
                Interlocked.Decrement(ref state->RecorderSlots[idx].InFlightFrames);
                state->RecorderSlots[idx].FramesDropped++;
                Interlocked.Increment(ref state->TotalVideoFramesDropped.Value);
            }
            ReleaseSpinLock(ref state->SlotLock.Value);
            return false;
        }

        return true;
    }

    private static bool RequestVideoStopInternal(CaptureSystemState* state, VideoRecorderHandle handle, bool cancel)
    {
        if (state == null || Volatile.Read(ref state->Active) == 0 || !handle.IsValid)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)state->MaxRecorders)
        {
            return false;
        }

        ulong userTag = 0UL;
        bool shouldEnqueueStop = false;
        bool matchedActiveOrStopping = false;

        AcquireSpinLock(ref state->SlotLock.Value);
        ref VideoRecorderSlotMeta meta = ref state->RecorderSlots[idx];
        if (meta.Generation == handle.Generation)
        {
            if (cancel && (meta.State == 1 || meta.State == 2))
            {
                Volatile.Write(ref meta.CancelRequested, 1);
                matchedActiveOrStopping = true;
            }

            if (meta.State == 1)
            {
                meta.State = 2;
                userTag = meta.UserTag;
                shouldEnqueueStop = true;
                matchedActiveOrStopping = true;
            }
        }
        ReleaseSpinLock(ref state->SlotLock.Value);

        if (!shouldEnqueueStop)
        {
            return matchedActiveOrStopping;
        }

        var item = new CaptureWorkItem
        {
            Kind = CaptureWorkKind.VideoStop,
            CancelOnStop = (byte)(cancel ? 1 : 0),
            SlotIndex = (int)idx,
            RecorderHandle = handle,
            UserTag = userTag,
        };

        if (!TryEnqueueWork(state, in item))
        {
            // Retry briefly so stop signals never get lost under full queue
            for (int retry = 0; retry < 50 && Volatile.Read(ref state->ShutdownFlag) == 0; retry++)
            {
                Thread.Sleep(2);
                if (TryEnqueueWork(state, in item))
                {
                    return true;
                }
            }

            // Revert State == 2 back to 1 if stop could not be enqueued so slot is never permanently stuck
            AcquireSpinLock(ref state->SlotLock.Value);
            if (state->RecorderSlots[idx].Generation == handle.Generation && state->RecorderSlots[idx].State == 2)
            {
                state->RecorderSlots[idx].State = 1;
            }
            ReleaseSpinLock(ref state->SlotLock.Value);
            return false;
        }

        return true;
    }

    private static byte* RentPixelBuffer(CaptureSystemState* state, nuint bytes, out nuint allocSize)
    {
        allocSize = 0;
        if (bytes == 0)
        {
            return null;
        }

        AcquireSpinLock(ref state->PoolLock.Value);
        try
        {
            for (int i = state->BufferPoolCount - 1; i >= 0; i--)
            {
                if (state->BufferPool[i].AllocSize == bytes)
                {
                    byte* reused = state->BufferPool[i].Ptr;
                    int last = --state->BufferPoolCount;
                    if (i != last)
                    {
                        state->BufferPool[i] = state->BufferPool[last];
                    }

                    state->BufferPool[last] = default;
                    allocSize = bytes;
                    return reused;
                }
            }
        }
        finally
        {
            ReleaseSpinLock(ref state->PoolLock.Value);
        }

        byte* ptr = (byte*)NativeMemoryTracker.AlignedAlloc(bytes, 64);
        allocSize = bytes;
        return ptr;
    }

    private static void ReturnPixelBuffer(CaptureSystemState* state, byte* ptr, nuint allocSize)
    {
        if (ptr == null || allocSize == 0)
        {
            return;
        }

        bool stored = false;
        if (state != null && Volatile.Read(ref state->ShutdownFlag) == 0)
        {
            AcquireSpinLock(ref state->PoolLock.Value);
            try
            {
                if (Volatile.Read(ref state->ShutdownFlag) == 0 && state->BufferPoolCount < state->BufferPoolCap)
                {
                    state->BufferPool[state->BufferPoolCount++] = new PooledNativeBuffer
                    {
                        Ptr = ptr,
                        AllocSize = allocSize,
                    };
                    stored = true;
                }
            }
            finally
            {
                ReleaseSpinLock(ref state->PoolLock.Value);
            }
        }

        if (!stored)
        {
            NativeMemoryTracker.AlignedFree(ptr, allocSize);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReleaseWorkItemPixelBuffer(CaptureSystemState* state, ref CaptureWorkItem item)
    {
        if (item.PixelPtr != null && item.PixelAllocSize > 0)
        {
            byte* ptr = item.PixelPtr;
            nuint allocSize = item.PixelAllocSize;
            item.PixelPtr = null;
            item.PixelAllocSize = 0;
            ReturnPixelBuffer(state, ptr, allocSize);
        }
    }

    private static void WorkerEntry(object? arg)
    {
        CaptureSystemState* state = (CaptureSystemState*)(nint)arg!;
        int poolSlot = state->PoolSlot;
        state->WorkerThreadId = Environment.CurrentManagedThreadId;

        AutoResetEvent wake = s_pools[poolSlot].WakeEvent!;
        ManualResetEventSlim idle = s_pools[poolSlot].IdleEvent!;
        ManagedVideoSession[] recorders = s_pools[poolSlot].Recorders!;

        while (true)
        {
            bool didWork = false;
            while (TryDequeueWork(state, out CaptureWorkItem item))
            {
                didWork = true;
                try
                {
                    ProcessWorkItem(state, recorders, ref item);
                }
                catch (Exception ex)
                {
                    ReleaseWorkItemPixelBuffer(state, ref item);

                    if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
                    {
                        LogSystem.Error(state->Log, $"CaptureWorker unhandled error on {item.Kind}: {ex.Message}");
                    }
                }
                finally
                {
                    AcquireSpinLock(ref state->WorkLock.Value);
                    int remaining = Interlocked.Decrement(ref state->PendingWorkCount.Value);
                    if (remaining <= 0)
                    {
                        idle.Set();
                    }
                    ReleaseSpinLock(ref state->WorkLock.Value);
                }
            }

            if (Volatile.Read(ref state->ShutdownFlag) != 0)
            {
                break;
            }

            if (!didWork)
            {
                wake.WaitOne(50);
            }
        }

        // Clean up any recorders left open during abrupt Stop()
        for (int i = 0; i < recorders.Length; i++)
        {
            if (recorders[i].Active)
            {
                CleanupManagedRecorderNativeAndProcess(ref recorders[i]);
            }
        }
    }

    private static void ProcessWorkItem(CaptureSystemState* state, ManagedVideoSession[] recorders, ref CaptureWorkItem item)
    {
        switch (item.Kind)
        {
            case CaptureWorkKind.Screenshot:
                ExecuteScreenshotWork(state, ref item);
                break;
            case CaptureWorkKind.VideoStart:
                ExecuteVideoStartWork(state, ref recorders[item.SlotIndex], in item);
                break;
            case CaptureWorkKind.VideoFrame:
                ExecuteVideoFrameWork(state, ref recorders[item.SlotIndex], ref item);
                break;
            case CaptureWorkKind.VideoStop:
                ExecuteVideoStopWork(state, ref recorders[item.SlotIndex], in item);
                break;
        }
    }

    private static void ExecuteScreenshotWork(CaptureSystemState* state, ref CaptureWorkItem item)
    {
        int slotIdx = item.SlotIndex;
        bool enqueued = false;
        try
        {
            bool cancelled = Volatile.Read(ref state->ShutdownFlag) != 0 ||
                             Volatile.Read(ref state->RequestSlots[slotIdx].CancelRequested) != 0;
            if (cancelled)
            {
                EnqueueDoneRequest(state, slotIdx, new CaptureResult
                {
                    RequestHandle = item.RequestHandle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.Cancelled,
                    UserTag = item.UserTag,
                    Width = item.Width,
                    Height = item.Height,
                    OutputPath = item.OutputPath,
                });
                enqueued = true;
                return;
            }

            string path = item.OutputPath.ToString();
            bool ok = PngEncoder.WriteRgbaToFile(item.PixelPtr, (int)item.Width, (int)item.Height, path);
            if (ok)
            {
                Interlocked.Increment(ref state->TotalScreenshotsCompleted.Value);
                if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
                {
                    LogSystem.Info(state->Log, $"Screenshot saved: {path} ({item.Width}x{item.Height})");
                }
            }
            else if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Error(state->Log, $"Screenshot encode/write failed: {path} ({item.Width}x{item.Height})");
            }

            EnqueueDoneRequest(state, slotIdx, new CaptureResult
            {
                RequestHandle = item.RequestHandle,
                OpKind = CaptureOpKind.Screenshot,
                Status = ok ? CaptureStatus.Ok : CaptureStatus.IoError,
                UserTag = item.UserTag,
                Width = item.Width,
                Height = item.Height,
                FramesCaptured = ok ? 1 : 0,
                OutputPath = item.OutputPath,
                Error = ok ? default : FixedString256.From("Failed to encode or write PNG screenshot."),
            });
            enqueued = true;
        }
        catch (Exception ex)
        {
            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Error(state->Log, $"Screenshot worker exception: {ex.Message}");
            }

            if (!enqueued)
            {
                EnqueueDoneRequest(state, slotIdx, new CaptureResult
                {
                    RequestHandle = item.RequestHandle,
                    OpKind = CaptureOpKind.Screenshot,
                    Status = CaptureStatus.EncodeError,
                    UserTag = item.UserTag,
                    Width = item.Width,
                    Height = item.Height,
                    OutputPath = item.OutputPath,
                    Error = FixedString256.From(ex.Message),
                });
            }
        }
        finally
        {
            ReleaseWorkItemPixelBuffer(state, ref item);
        }
    }

    private static void ExecuteVideoStartWork(CaptureSystemState* state, ref ManagedVideoSession rec, in CaptureWorkItem item)
    {
        CleanupManagedRecorderNativeAndProcess(ref rec);

        VideoRecordOptions opt = item.VideoOptions;
        try
        {
            string rawOut = opt.OutputPath.ToString().Trim();
            ResolveVideoOutputPaths(rawOut, opt.Mode, out string videoPath, out string contactPath, out string manifestPath, out string framesDir, out string framesRelPrefix, out bool wantWebm);

            rec.Active = true;
            rec.Handle = item.RecorderHandle;
            rec.Options = opt;
            rec.ResolvedVideoPath = videoPath;
            rec.ResolvedContactSheetPath = contactPath;
            rec.ResolvedManifestPath = manifestPath;
            rec.FramesDirectory = framesDir;
            rec.FramesRelPrefix = framesRelPrefix;
            rec.TileStride = 1;
            rec.Tiles = new List<ManagedTileBuffer>(opt.ContactSheetMaxTiles);
            rec.WrittenFrameRelPaths = new List<string>(32);
            rec.WrittenFrameTimestamps = new List<double>(32);
            rec.WrittenFrameIndices = new List<int>(32);

            bool forceFallback = opt.Mode == VideoOutputMode.ContactSheetAndFrames || opt.Mode == VideoOutputMode.ContactSheetOnly;
            string ffmpegPath = string.Empty;
            bool hasFfmpeg = !forceFallback && TryFindFfmpeg(out ffmpegPath);

            if (forceFallback || !hasFfmpeg)
            {
                if (!forceFallback && opt.AllowFallback == 0)
                {
                    rec.Failed = true;
                    rec.ErrorMessage = "ffmpeg was not found in PATH or BRING_FFMPEG_PATH and AllowFallback is disabled.";
                    if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
                    {
                        LogSystem.Error(state->Log, $"Video recording failed to start ({videoPath}): ffmpeg unavailable and fallback disabled");
                    }

                    return;
                }

                rec.UsingFfmpeg = false;
                rec.FallbackActive = true;
                if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
                {
                    string reason = forceFallback ? "configured mode" : "ffmpeg not found";
                    LogSystem.Info(state->Log, $"Video recording started in zero-dependency fallback mode ({reason}): contactSheet={contactPath}, manifest={manifestPath}");
                }

                return;
            }

            // ffmpeg detected: defer actual process spawn until first frame arrives (when exact source dimensions are known)
            rec.UsingFfmpeg = true;
            rec.FallbackActive = false;
            rec.ErrorMessage = null;
            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Info(state->Log, $"Video recording started via ffmpeg ({(wantWebm ? "webm" : "mp4")}): output={videoPath}, fps={opt.Fps}, bin={ffmpegPath}");
            }
        }
        catch (Exception ex)
        {
            CleanupManagedRecorderNativeAndProcess(ref rec);
            rec.Active = true;
            rec.Handle = item.RecorderHandle;
            rec.Options = opt;
            rec.Failed = true;
            rec.ErrorMessage = ex.Message;
            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Error(state->Log, $"Video start failed with exception: {ex.Message}");
            }
        }
    }

    private static void ExecuteVideoFrameWork(CaptureSystemState* state, ref ManagedVideoSession rec, ref CaptureWorkItem item)
    {
        int slotIdx = item.SlotIndex;
        try
        {
            if (!rec.Active || rec.Handle != item.RecorderHandle || rec.Failed)
            {
                return;
            }

            if (Volatile.Read(ref state->ShutdownFlag) != 0 ||
                Volatile.Read(ref state->RecorderSlots[slotIdx].CancelRequested) != 0)
            {
                return;
            }

            if (item.PixelPtr == null || item.Width == 0u || item.Height == 0u)
            {
                return;
            }

            if (!rec.HasFirstTimestamp)
            {
                rec.HasFirstTimestamp = true;
                rec.FirstTimestamp = item.TimestampSeconds;
            }

            rec.LastTimestamp = item.TimestampSeconds;
            rec.SourceWidth = (int)item.Width;
            rec.SourceHeight = (int)item.Height;

            if (rec.UsingFfmpeg && rec.FfmpegProcess == null)
            {
                if (!TryLaunchFfmpegForSession(state, ref rec, (int)item.Width, (int)item.Height))
                {
                    if (rec.Options.AllowFallback != 0)
                    {
                        rec.UsingFfmpeg = false;
                        rec.FallbackActive = true;
                    }
                    else
                    {
                        rec.Failed = true;
                        return;
                    }
                }
            }

            // Capture tile sample for contact sheet whenever in fallback mode, contact sheet requested, or fallback allowed
            bool keepTiles = rec.FallbackActive ||
                             rec.Options.WriteContactSheetEvenWithFfmpeg != 0 ||
                             rec.Options.AllowFallback != 0;
            if (keepTiles)
            {
                RecordTileSample(ref rec, item.PixelPtr, (int)item.Width, (int)item.Height, item.FrameIndex, item.TimestampSeconds);
            }

            if (rec.UsingFfmpeg && rec.FfmpegStdin != null)
            {
                if (!WriteFrameToFfmpeg(ref rec, item.PixelPtr, (int)item.Width, (int)item.Height))
                {
                    CloseFfmpegProcess(ref rec, killImmediate: true);
                    TryDeleteFileQuietly(rec.ResolvedVideoPath);
                    if (rec.Options.AllowFallback != 0)
                    {
                        rec.UsingFfmpeg = false;
                        rec.FallbackActive = true;
                        if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
                        {
                            LogSystem.Warn(state->Log, $"ffmpeg pipe write failed mid-recording; switching to zero-dependency contact-sheet fallback ({rec.ResolvedContactSheetPath})");
                        }
                    }
                    else
                    {
                        rec.Failed = true;
                        rec.ErrorMessage = "Failed writing raw video frame to ffmpeg stdin.";
                        return;
                    }
                }
            }

            if (rec.FallbackActive &&
                rec.Options.Mode != VideoOutputMode.ContactSheetOnly &&
                rec.Options.WriteFrameSequenceOnFallback != 0 &&
                rec.SequenceFramesWritten < rec.Options.MaxFallbackSequenceFrames &&
                !string.IsNullOrEmpty(rec.FramesDirectory))
            {
                string fileName = string.Create(CultureInfo.InvariantCulture, $"frame_{item.FrameIndex:D4}.png");
                string fullFramePath = Path.Combine(rec.FramesDirectory, fileName);
                if (PngEncoder.WriteRgbaToFile(item.PixelPtr, (int)item.Width, (int)item.Height, fullFramePath))
                {
                    rec.SequenceFramesWritten++;
                    rec.WrittenFrameRelPaths?.Add($"{rec.FramesRelPrefix}/{fileName}");
                    rec.WrittenFrameTimestamps?.Add(item.TimestampSeconds);
                    rec.WrittenFrameIndices?.Add(item.FrameIndex);
                }
            }

            rec.FramesEncoded++;
            Interlocked.Increment(ref state->TotalVideoFramesEncoded.Value);
        }
        finally
        {
            ReleaseWorkItemPixelBuffer(state, ref item);

            if (slotIdx >= 0 && slotIdx < state->MaxRecorders &&
                state->RecorderSlots[slotIdx].Generation == item.RecorderHandle.Generation)
            {
                Interlocked.Decrement(ref state->RecorderSlots[slotIdx].InFlightFrames);
            }
        }
    }

    private static void ExecuteVideoStopWork(CaptureSystemState* state, ref ManagedVideoSession rec, in CaptureWorkItem item)
    {
        int slotIdx = item.SlotIndex;
        bool enqueued = false;
        int dropped = 0;

        try
        {
            AcquireSpinLock(ref state->SlotLock.Value);
            if (state->RecorderSlots[slotIdx].Generation == item.RecorderHandle.Generation)
            {
                dropped = state->RecorderSlots[slotIdx].FramesDropped;
            }
            ReleaseSpinLock(ref state->SlotLock.Value);

            bool cancelled = item.CancelOnStop != 0 ||
                             Volatile.Read(ref state->ShutdownFlag) != 0 ||
                             Volatile.Read(ref state->RecorderSlots[slotIdx].CancelRequested) != 0;

            if (!rec.Active || rec.Handle != item.RecorderHandle)
            {
                EnqueueDoneRecorder(state, slotIdx, new CaptureResult
                {
                    RecorderHandle = item.RecorderHandle,
                    OpKind = CaptureOpKind.VideoFinalized,
                    Status = cancelled ? CaptureStatus.Cancelled : CaptureStatus.InvalidArgument,
                    UserTag = item.UserTag,
                });
                enqueued = true;
                return;
            }

            if (cancelled)
            {
                string outPath = rec.ResolvedVideoPath ?? string.Empty;
                bool hadFfmpeg = rec.UsingFfmpeg;
                CleanupManagedRecorderNativeAndProcess(ref rec);
                if (hadFfmpeg)
                {
                    TryDeleteFileQuietly(outPath);
                }

                EnqueueDoneRecorder(state, slotIdx, new CaptureResult
                {
                    RecorderHandle = item.RecorderHandle,
                    OpKind = CaptureOpKind.VideoFinalized,
                    Status = CaptureStatus.Cancelled,
                    UserTag = item.UserTag,
                    FramesDropped = dropped,
                    OutputPath = FixedString256.From(outPath),
                });
                enqueued = true;
                return;
            }

            bool ffmpegOk = false;
            if (rec.UsingFfmpeg)
            {
                ffmpegOk = FinalizeFfmpegProcess(state, ref rec);
                if (!ffmpegOk)
                {
                    TryDeleteFileQuietly(rec.ResolvedVideoPath);
                    if (rec.Options.AllowFallback != 0)
                    {
                        rec.FallbackActive = true;
                        rec.UsingFfmpeg = false;
                    }
                }
            }

            bool wroteContactSheet = false;
            bool wantContactSheet = rec.FallbackActive || rec.Options.WriteContactSheetEvenWithFfmpeg != 0;
            if (wantContactSheet && !string.IsNullOrEmpty(rec.ResolvedContactSheetPath))
            {
                wroteContactSheet = EmitContactSheetForSession(ref rec);
            }

            double duration = rec.FramesEncoded > 0
                ? Math.Max(rec.LastTimestamp - rec.FirstTimestamp, rec.FramesEncoded / (double)Math.Max(1, rec.Options.Fps))
                : 0.0;

            bool wroteManifest = false;
            if (!string.IsNullOrEmpty(rec.ResolvedManifestPath) && (rec.FallbackActive || ffmpegOk || wroteContactSheet))
            {
                wroteManifest = WriteCaptureManifestJson(ref rec, ffmpegOk, wroteContactSheet, dropped, duration);
            }

            CaptureStatus status;
            string primaryOutput;
            string errorMsg = rec.ErrorMessage ?? string.Empty;

            if (rec.Failed)
            {
                status = CaptureStatus.EncodeError;
                primaryOutput = rec.ResolvedVideoPath ?? string.Empty;
            }
            else if (ffmpegOk)
            {
                status = CaptureStatus.Ok;
                primaryOutput = rec.ResolvedVideoPath ?? string.Empty;
            }
            else if (rec.FallbackActive && (wroteContactSheet || rec.FramesEncoded == 0))
            {
                status = CaptureStatus.Ok;
                primaryOutput = wroteContactSheet ? (rec.ResolvedContactSheetPath ?? string.Empty) : (rec.ResolvedManifestPath ?? string.Empty);
            }
            else
            {
                status = CaptureStatus.EncodeError;
                primaryOutput = rec.ResolvedVideoPath ?? string.Empty;
                if (string.IsNullOrEmpty(errorMsg))
                {
                    errorMsg = "Video recording finalized with no output generated.";
                }
            }

            var result = new CaptureResult
            {
                RecorderHandle = item.RecorderHandle,
                OpKind = CaptureOpKind.VideoFinalized,
                Status = status,
                UsedFfmpeg = (byte)(ffmpegOk ? 1 : 0),
                UsedFallback = (byte)(rec.FallbackActive ? 1 : 0),
                UserTag = item.UserTag,
                Width = (uint)(ffmpegOk ? rec.EncodedWidth : rec.SourceWidth),
                Height = (uint)(ffmpegOk ? rec.EncodedHeight : rec.SourceHeight),
                FramesCaptured = rec.FramesEncoded,
                FramesDropped = dropped,
                DurationSeconds = duration,
                OutputPath = FixedString256.From(primaryOutput),
                ContactSheetPath = wroteContactSheet ? FixedString256.From(rec.ResolvedContactSheetPath ?? string.Empty) : default,
                ManifestPath = wroteManifest ? FixedString256.From(rec.ResolvedManifestPath ?? string.Empty) : default,
                Error = FixedString256.From(errorMsg),
            };

            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                if (status == CaptureStatus.Ok)
                {
                    LogSystem.Info(
                        state->Log,
                        $"Video finalized: out={primaryOutput}, mode={(ffmpegOk ? "ffmpeg" : "fallback")}, frames={rec.FramesEncoded}, dropped={dropped}, duration={duration:F2}s");
                }
                else
                {
                    LogSystem.Error(state->Log, $"Video finalize failed: out={primaryOutput}, err={errorMsg}");
                }
            }

            CleanupManagedRecorderNativeAndProcess(ref rec);
            EnqueueDoneRecorder(state, slotIdx, in result);
            enqueued = true;
        }
        catch (Exception ex)
        {
            string outPath = rec.ResolvedVideoPath ?? string.Empty;
            CleanupManagedRecorderNativeAndProcess(ref rec);
            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Error(state->Log, $"Video stop worker exception: {ex.Message}");
            }

            if (!enqueued)
            {
                EnqueueDoneRecorder(state, slotIdx, new CaptureResult
                {
                    RecorderHandle = item.RecorderHandle,
                    OpKind = CaptureOpKind.VideoFinalized,
                    Status = CaptureStatus.EncodeError,
                    UserTag = item.UserTag,
                    FramesDropped = dropped,
                    OutputPath = FixedString256.From(outPath),
                    Error = FixedString256.From(ex.Message),
                });
            }
        }
    }

    private static bool TryLaunchFfmpegForSession(CaptureSystemState* state, ref ManagedVideoSession rec, int srcW, int srcH)
    {
        if (!TryFindFfmpeg(out string ffmpegPath))
        {
            rec.ErrorMessage = "ffmpeg binary not found.";
            return false;
        }

        int encW = Math.Max(2, srcW & ~1);
        int encH = Math.Max(2, srcH & ~1);
        rec.EncodedWidth = encW;
        rec.EncodedHeight = encH;

        string videoPath = rec.ResolvedVideoPath!;
        string? dir = Path.GetDirectoryName(videoPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        bool isWebm = rec.Options.Mode == VideoOutputMode.FfmpegWebm ||
                      videoPath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
        };

        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("rawvideo");
        psi.ArgumentList.Add("-pixel_format");
        psi.ArgumentList.Add("rgba");
        psi.ArgumentList.Add("-video_size");
        psi.ArgumentList.Add($"{encW}x{encH}");
        psi.ArgumentList.Add("-framerate");
        psi.ArgumentList.Add(rec.Options.Fps.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("-");

        if (isWebm)
        {
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("libvpx");
            psi.ArgumentList.Add("-b:v");
            psi.ArgumentList.Add("2M");
            psi.ArgumentList.Add("-crf");
            psi.ArgumentList.Add(rec.Options.Crf.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-deadline");
            psi.ArgumentList.Add("realtime");
            psi.ArgumentList.Add("-cpu-used");
            psi.ArgumentList.Add("5");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
        }
        else
        {
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("libx264");
            psi.ArgumentList.Add("-preset");
            psi.ArgumentList.Add("veryfast");
            psi.ArgumentList.Add("-crf");
            psi.ArgumentList.Add(rec.Options.Crf.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
        }

        psi.ArgumentList.Add(videoPath);

        try
        {
            var proc = new Process { StartInfo = psi };
            var stderrBuf = new StringBuilder(256);
            var stderrLock = new object();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    return;
                }

                lock (stderrLock)
                {
                    if (stderrBuf.Length < 512)
                    {
                        if (stderrBuf.Length > 0)
                        {
                            stderrBuf.Append(' ');
                        }

                        stderrBuf.Append(e.Data);
                    }
                }
            };

            if (!proc.Start())
            {
                proc.Dispose();
                rec.ErrorMessage = "Failed to start ffmpeg process.";
                return false;
            }

            proc.BeginErrorReadLine();
            rec.FfmpegProcess = proc;
            rec.FfmpegStdin = proc.StandardInput.BaseStream;
            rec.FfmpegStderr = stderrBuf;
            rec.StderrLock = stderrLock;
            return true;
        }
        catch (Exception ex)
        {
            rec.ErrorMessage = ex.Message;
            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Warn(state->Log, $"Failed to spawn ffmpeg ({ffmpegPath}): {ex.Message}");
            }

            return false;
        }
    }

    private static bool WriteFrameToFfmpeg(ref ManagedVideoSession rec, byte* pixelPtr, int srcW, int srcH)
    {
        if (rec.FfmpegStdin == null || rec.FfmpegProcess == null || rec.FfmpegProcess.HasExited)
        {
            return false;
        }

        try
        {
            int encW = rec.EncodedWidth;
            int encH = rec.EncodedHeight;
            int frameBytes = encW * encH * 4;

            if (srcW == encW && srcH == encH)
            {
                rec.FfmpegStdin.Write(new ReadOnlySpan<byte>(pixelPtr, frameBytes));
            }
            else
            {
                nuint needed = (nuint)frameBytes;
                if (rec.ResizeScratchPtr == null || rec.ResizeScratchBytes < needed)
                {
                    if (rec.ResizeScratchPtr != null && rec.ResizeScratchBytes > 0)
                    {
                        NativeMemoryTracker.AlignedFree(rec.ResizeScratchPtr, rec.ResizeScratchBytes);
                    }

                    rec.ResizeScratchPtr = (byte*)NativeMemoryTracker.AlignedAlloc(needed, 64);
                    rec.ResizeScratchBytes = needed;
                }

                RgbaImageOps.ResizeRgba(pixelPtr, srcW, srcH, rec.ResizeScratchPtr, encW, encH);
                rec.FfmpegStdin.Write(new ReadOnlySpan<byte>(rec.ResizeScratchPtr, frameBytes));
            }

            return true;
        }
        catch (Exception ex)
        {
            rec.ErrorMessage = ex.Message;
            return false;
        }
    }

    private static bool FinalizeFfmpegProcess(CaptureSystemState* state, ref ManagedVideoSession rec)
    {
        if (rec.FfmpegProcess == null)
        {
            return false;
        }

        try
        {
            if (rec.FfmpegStdin != null)
            {
                try
                {
                    rec.FfmpegStdin.Flush();
                }
                catch
                {
                    // Pipe may already be closed
                }

                rec.FfmpegStdin.Dispose();
                rec.FfmpegStdin = null;
            }

            if (!rec.FfmpegProcess.WaitForExit(15000))
            {
                try
                {
                    rec.FfmpegProcess.Kill(entireProcessTree: true);
                    rec.FfmpegProcess.WaitForExit(3000);
                }
                catch
                {
                    // Ignore kill races
                }

                rec.ErrorMessage = "ffmpeg timed out while finalizing video.";
                return false;
            }

            // Parameterless WaitForExit() ensures async BeginErrorReadLine() callbacks have flushed completely
            rec.FfmpegProcess.WaitForExit();

            int exitCode = rec.FfmpegProcess.ExitCode;
            bool fileOk = !string.IsNullOrEmpty(rec.ResolvedVideoPath) &&
                          File.Exists(rec.ResolvedVideoPath) &&
                          new FileInfo(rec.ResolvedVideoPath).Length > 0;

            if (exitCode == 0 && fileOk)
            {
                return true;
            }

            string stderrText = string.Empty;
            if (rec.FfmpegStderr != null && rec.StderrLock != null)
            {
                lock (rec.StderrLock)
                {
                    stderrText = rec.FfmpegStderr.ToString();
                }
            }

            rec.ErrorMessage = string.IsNullOrEmpty(stderrText)
                ? $"ffmpeg exited with code {exitCode}."
                : $"ffmpeg exited with code {exitCode}: {stderrText}";

            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Warn(state->Log, rec.ErrorMessage);
            }

            return false;
        }
        catch (Exception ex)
        {
            rec.ErrorMessage = $"ffmpeg finalize error: {ex.Message}";
            if (state->Log != null && Volatile.Read(ref state->Log->Active) != 0)
            {
                LogSystem.Warn(state->Log, rec.ErrorMessage);
            }

            return false;
        }
        finally
        {
            CloseFfmpegProcess(ref rec, killImmediate: false);
        }
    }

    private static void TryDeleteFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors on partial output or temp files
        }
    }

    private static void CloseFfmpegProcess(ref ManagedVideoSession rec, bool killImmediate)
    {
        if (rec.FfmpegStdin != null)
        {
            try
            {
                rec.FfmpegStdin.Dispose();
            }
            catch
            {
                // Ignore dispose errors
            }

            rec.FfmpegStdin = null;
        }

        if (rec.FfmpegProcess != null)
        {
            try
            {
                if (killImmediate && !rec.FfmpegProcess.HasExited)
                {
                    rec.FfmpegProcess.Kill(entireProcessTree: true);
                    rec.FfmpegProcess.WaitForExit(2000);
                }
            }
            catch
            {
                // Ignore kill errors
            }

            try
            {
                rec.FfmpegProcess.Dispose();
            }
            catch
            {
                // Ignore dispose errors
            }

            rec.FfmpegProcess = null;
        }
    }

    private static void RecordTileSample(
        ref ManagedVideoSession rec,
        byte* srcRgba,
        int srcW,
        int srcH,
        int frameIndex,
        double timestampSeconds)
    {
        if (rec.Tiles == null)
        {
            return;
        }

        int tileW = rec.Options.ContactSheetTileWidth;
        int tileH = rec.Options.ContactSheetTileHeight;
        nuint tileBytes = (nuint)((ulong)tileW * (ulong)tileH * 4UL);

        // Always update LastTile so the final frame is guaranteed to appear on the contact sheet
        if (!rec.HasLastTile || rec.LastTile.Pixels == null || rec.LastTile.AllocBytes != tileBytes)
        {
            if (rec.LastTile.Pixels != null && rec.LastTile.AllocBytes > 0)
            {
                NativeMemoryTracker.AlignedFree(rec.LastTile.Pixels, rec.LastTile.AllocBytes);
            }

            rec.LastTile = new ManagedTileBuffer
            {
                Pixels = (byte*)NativeMemoryTracker.AlignedAlloc(tileBytes, 64),
                AllocBytes = tileBytes,
                Width = tileW,
                Height = tileH,
            };
        }

        RgbaImageOps.ResizeRgba(srcRgba, srcW, srcH, rec.LastTile.Pixels, tileW, tileH);
        rec.LastTile.FrameIndex = frameIndex;
        rec.LastTile.TimestampSeconds = timestampSeconds;
        rec.HasLastTile = true;

        int maxTiles = rec.Options.ContactSheetMaxTiles;
        if (rec.TileStride < 1)
        {
            rec.TileStride = 1;
        }

        if (frameIndex % rec.TileStride != 0)
        {
            return;
        }

        if (rec.Tiles.Count >= maxTiles)
        {
            if (maxTiles <= 1)
            {
                return;
            }

            // Halve existing tiles deterministically and double stride so memory stays strictly bounded
            int writeIdx = 0;
            for (int i = 0; i < rec.Tiles.Count; i++)
            {
                ManagedTileBuffer existing = rec.Tiles[i];
                if ((i & 1) == 0)
                {
                    rec.Tiles[writeIdx++] = existing;
                }
                else if (existing.Pixels != null && existing.AllocBytes > 0)
                {
                    NativeMemoryTracker.AlignedFree(existing.Pixels, existing.AllocBytes);
                }
            }

            rec.Tiles.RemoveRange(writeIdx, rec.Tiles.Count - writeIdx);
            rec.TileStride *= 2;
        }

        byte* tilePtr = (byte*)NativeMemoryTracker.AlignedAlloc(tileBytes, 64);
        Buffer.MemoryCopy(rec.LastTile.Pixels, tilePtr, tileBytes, tileBytes);
        rec.Tiles.Add(new ManagedTileBuffer
        {
            Pixels = tilePtr,
            AllocBytes = tileBytes,
            Width = tileW,
            Height = tileH,
            FrameIndex = frameIndex,
            TimestampSeconds = timestampSeconds,
        });
    }

    private static bool EmitContactSheetForSession(ref ManagedVideoSession rec)
    {
        if (rec.Tiles == null || string.IsNullOrEmpty(rec.ResolvedContactSheetPath))
        {
            return false;
        }

        int count = rec.Tiles.Count;
        bool appendLast = rec.HasLastTile &&
                          rec.LastTile.Pixels != null &&
                          (count == 0 || rec.Tiles[count - 1].FrameIndex != rec.LastTile.FrameIndex);

        int finalCount = count + (appendLast ? 1 : 0);
        if (finalCount <= 0)
        {
            return false;
        }

        int maxTiles = rec.Options.ContactSheetMaxTiles;
        if (finalCount > maxTiles && appendLast && count > 0)
        {
            // Replace the last sampled tile with the actual final frame to stay within maxTiles
            finalCount = count;
        }

        nuint frameArrayBytes = (nuint)(finalCount * sizeof(ContactSheetFrame));
        ContactSheetFrame* frames = (ContactSheetFrame*)NativeMemoryTracker.AlignedAlloc(frameArrayBytes, 64);
        try
        {
            for (int i = 0; i < Math.Min(count, finalCount); i++)
            {
                ManagedTileBuffer t = rec.Tiles[i];
                frames[i] = new ContactSheetFrame
                {
                    Pixels = t.Pixels,
                    Width = t.Width,
                    Height = t.Height,
                    FrameIndex = t.FrameIndex,
                    TimestampSeconds = t.TimestampSeconds,
                };
            }

            if (appendLast)
            {
                frames[finalCount - 1] = new ContactSheetFrame
                {
                    Pixels = rec.LastTile.Pixels,
                    Width = rec.LastTile.Width,
                    Height = rec.LastTile.Height,
                    FrameIndex = rec.LastTile.FrameIndex,
                    TimestampSeconds = rec.LastTile.TimestampSeconds,
                };
            }

            string title = string.Create(
                CultureInfo.InvariantCulture,
                $"BRING CAPTURE | {rec.SourceWidth}X{rec.SourceHeight} | {rec.Options.Fps} FPS | {rec.FramesEncoded} FRAMES");

            return ContactSheetSystem.WriteContactSheetPng(
                frames,
                finalCount,
                rec.ResolvedContactSheetPath,
                rec.Options.ContactSheetColumns,
                rec.Options.ContactSheetTileWidth,
                rec.Options.ContactSheetTileHeight,
                title.AsSpan());
        }
        finally
        {
            NativeMemoryTracker.AlignedFree(frames, frameArrayBytes);
        }
    }

    private static bool WriteCaptureManifestJson(
        ref ManagedVideoSession rec,
        bool ffmpegOk,
        bool wroteContactSheet,
        int dropped,
        double durationSeconds)
    {
        if (string.IsNullOrEmpty(rec.ResolvedManifestPath))
        {
            return false;
        }

        string? tmpPath = null;
        try
        {
            string fullManifest = Path.GetFullPath(rec.ResolvedManifestPath);
            string? dir = Path.GetDirectoryName(fullManifest);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string modeLabel = ffmpegOk
                ? (rec.ResolvedVideoPath != null && rec.ResolvedVideoPath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "ffmpeg_webm" : "ffmpeg_mp4")
                : (rec.Options.Mode == VideoOutputMode.ContactSheetOnly ? "fallback_contact_sheet_only" : "fallback_contact_sheet");

            using var ms = new MemoryStream(1024);
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schema_version", 1);
                writer.WriteString("engine", EngineInfo.Name);
                writer.WriteString("engine_version", EngineInfo.Version);
                writer.WriteString("mode", modeLabel);
                writer.WriteBoolean("used_ffmpeg", ffmpegOk);
                writer.WriteBoolean("used_fallback", rec.FallbackActive);
                writer.WriteNumber("width", ffmpegOk ? rec.EncodedWidth : rec.SourceWidth);
                writer.WriteNumber("height", ffmpegOk ? rec.EncodedHeight : rec.SourceHeight);
                writer.WriteNumber("fps", rec.Options.Fps);
                writer.WriteNumber("frames_captured", rec.FramesEncoded);
                writer.WriteNumber("frames_dropped", dropped);
                writer.WriteNumber("duration_seconds", Math.Round(durationSeconds, 4));
                writer.WriteString("video_path", ffmpegOk ? (rec.ResolvedVideoPath ?? string.Empty) : string.Empty);
                writer.WriteString("contact_sheet_path", wroteContactSheet ? (rec.ResolvedContactSheetPath ?? string.Empty) : string.Empty);
                writer.WriteString("frames_dir", rec.SequenceFramesWritten > 0 ? (rec.FramesDirectory ?? string.Empty) : string.Empty);

                writer.WriteStartArray("frames");
                if (rec.WrittenFrameRelPaths != null && rec.WrittenFrameTimestamps != null && rec.WrittenFrameIndices != null)
                {
                    int n = Math.Min(rec.WrittenFrameRelPaths.Count, Math.Min(rec.WrittenFrameTimestamps.Count, rec.WrittenFrameIndices.Count));
                    for (int i = 0; i < n; i++)
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("index", rec.WrittenFrameIndices[i]);
                        writer.WriteNumber("timestamp_seconds", Math.Round(rec.WrittenFrameTimestamps[i], 4));
                        writer.WriteString("path", rec.WrittenFrameRelPaths[i]);
                        writer.WriteEndObject();
                    }
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            long seq = Interlocked.Increment(ref s_tempWriteSeq);
            tmpPath = $"{fullManifest}.tmp.{Environment.ProcessId}.{seq}";
            File.WriteAllBytes(tmpPath, ms.ToArray());
            File.Move(tmpPath, fullManifest, overwrite: true);
            return true;
        }
        catch
        {
            TryDeleteFileQuietly(tmpPath);
            return false;
        }
    }

    private static void ResolveVideoOutputPaths(
        string rawOutputPath,
        VideoOutputMode mode,
        out string videoPath,
        out string contactSheetPath,
        out string manifestPath,
        out string framesDir,
        out string framesRelPrefix,
        out bool wantWebm)
    {
        string normalized = string.IsNullOrWhiteSpace(rawOutputPath) ? "capture.mp4" : rawOutputPath;
        bool endsWithSep = normalized.EndsWith(Path.DirectorySeparatorChar) || normalized.EndsWith(Path.AltDirectorySeparatorChar);
        string ext = endsWithSep ? string.Empty : Path.GetExtension(normalized);
        bool isDirectoryTarget = endsWithSep || string.IsNullOrEmpty(ext);

        wantWebm = mode == VideoOutputMode.FfmpegWebm || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase);

        if (isDirectoryTarget)
        {
            string dir = Path.GetFullPath(normalized);
            videoPath = Path.Combine(dir, wantWebm ? "capture.webm" : "capture.mp4");
            contactSheetPath = Path.Combine(dir, "contact_sheet.png");
            manifestPath = Path.Combine(dir, "capture_manifest.json");
            framesDir = Path.Combine(dir, "frames");
            framesRelPrefix = "frames";
        }
        else
        {
            string full = Path.GetFullPath(normalized);
            string dir = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
            string stem = Path.GetFileNameWithoutExtension(full);
            if (string.IsNullOrWhiteSpace(stem))
            {
                stem = "capture";
            }

            if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase))
            {
                videoPath = full;
            }
            else
            {
                videoPath = Path.Combine(dir, stem + (wantWebm ? ".webm" : ".mp4"));
            }

            contactSheetPath = Path.Combine(dir, stem + "_contact_sheet.png");
            manifestPath = Path.Combine(dir, "capture_manifest.json");
            framesRelPrefix = stem + "_frames";
            framesDir = Path.Combine(dir, framesRelPrefix);
        }
    }

    private static void CleanupManagedRecorderNativeAndProcess(ref ManagedVideoSession rec)
    {
        CloseFfmpegProcess(ref rec, killImmediate: true);

        if (rec.ResizeScratchPtr != null && rec.ResizeScratchBytes > 0)
        {
            NativeMemoryTracker.AlignedFree(rec.ResizeScratchPtr, rec.ResizeScratchBytes);
            rec.ResizeScratchPtr = null;
            rec.ResizeScratchBytes = 0;
        }

        if (rec.Tiles != null)
        {
            for (int i = 0; i < rec.Tiles.Count; i++)
            {
                ManagedTileBuffer t = rec.Tiles[i];
                if (t.Pixels != null && t.AllocBytes > 0)
                {
                    NativeMemoryTracker.AlignedFree(t.Pixels, t.AllocBytes);
                }
            }

            rec.Tiles.Clear();
            rec.Tiles = null;
        }

        if (rec.LastTile.Pixels != null && rec.LastTile.AllocBytes > 0)
        {
            NativeMemoryTracker.AlignedFree(rec.LastTile.Pixels, rec.LastTile.AllocBytes);
            rec.LastTile = default;
            rec.HasLastTile = false;
        }

        rec = default;
    }

    private static bool TryEnqueueWork(CaptureSystemState* state, in CaptureWorkItem item)
    {
        int poolSlot = state->PoolSlot;

        AcquireSpinLock(ref state->WorkLock.Value);
        if (Volatile.Read(ref state->Active) == 0 || Volatile.Read(ref state->ShutdownFlag) != 0)
        {
            ReleaseSpinLock(ref state->WorkLock.Value);
            return false;
        }

        int used = state->WorkTail - state->WorkHead;
        int cap = state->WorkMask + 1;
        if (used >= cap)
        {
            ReleaseSpinLock(ref state->WorkLock.Value);
            return false;
        }

        Interlocked.Increment(ref state->PendingWorkCount.Value);
        s_pools[poolSlot].IdleEvent?.Reset();

        int tail = state->WorkTail;
        state->WorkQueue[tail & state->WorkMask] = item;
        state->WorkTail = tail + 1;
        ReleaseSpinLock(ref state->WorkLock.Value);

        s_pools[poolSlot].WakeEvent?.Set();
        return true;
    }

    private static bool TryDequeueWork(CaptureSystemState* state, out CaptureWorkItem item)
    {
        AcquireSpinLock(ref state->WorkLock.Value);
        int head = state->WorkHead;
        if (head == state->WorkTail)
        {
            ReleaseSpinLock(ref state->WorkLock.Value);
            item = default;
            return false;
        }

        item = state->WorkQueue[head & state->WorkMask];
        state->WorkHead = head + 1;
        ReleaseSpinLock(ref state->WorkLock.Value);
        return true;
    }

    private static void EnqueueDoneRequest(CaptureSystemState* state, int slotIdx, in CaptureResult res)
    {
        Volatile.Write(ref state->RequestSlots[slotIdx].State, 2);
        EnqueueDoneRaw(state, in res);
    }

    private static void EnqueueDoneRecorder(CaptureSystemState* state, int slotIdx, in CaptureResult res)
    {
        Volatile.Write(ref state->RecorderSlots[slotIdx].State, 3);
        EnqueueDoneRaw(state, in res);
    }

    private static void EnqueueDoneRaw(CaptureSystemState* state, in CaptureResult res)
    {
        AcquireSpinLock(ref state->DoneLock.Value);
        int cap = state->DoneMask + 1;
        if (state->DoneTail - state->DoneHead >= cap)
        {
            // Evict oldest unread completion to avoid corrupting ring invariants
            state->DoneHead++;
        }

        int tail = state->DoneTail;
        state->DoneQueue[tail & state->DoneMask] = res;
        state->DoneTail = tail + 1;
        ReleaseSpinLock(ref state->DoneLock.Value);
    }

    private static bool TryDequeueDoneRaw(CaptureSystemState* state, out CaptureResult res)
    {
        AcquireSpinLock(ref state->DoneLock.Value);
        int head = state->DoneHead;
        if (head == state->DoneTail)
        {
            ReleaseSpinLock(ref state->DoneLock.Value);
            res = default;
            return false;
        }

        res = state->DoneQueue[head & state->DoneMask];
        state->DoneHead = head + 1;
        ReleaseSpinLock(ref state->DoneLock.Value);
        return true;
    }

    private static int DecodeUtf8ToChars(in FixedString256 s, Span<char> dst)
    {
        if (s.Length <= 0 || dst.IsEmpty)
        {
            return 0;
        }

        fixed (byte* src = s.Data)
        {
            ReadOnlySpan<byte> utf8 = new ReadOnlySpan<byte>(src, s.Length);
            System.Text.Unicode.Utf8.ToUtf16(utf8, dst, out _, out int written, replaceInvalidSequences: true, isFinalBlock: true);
            return written;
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
    private static void ReleaseSpinLock(ref int lockWord) => Volatile.Write(ref lockWord, 0);
}
