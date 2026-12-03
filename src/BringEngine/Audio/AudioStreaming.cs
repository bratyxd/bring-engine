using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using NVorbis;

namespace BringEngine.Audio;

public enum AudioStreamFormat : byte
{
    Auto = 0,
    Wav = 1,
    Ogg = 2,
}

public enum AudioStreamState : byte
{
    Inactive = 0,
    Playing = 1,
    Paused = 2,
    Finished = 3,
}

/// <summary>
/// Zero-GC playback parameters for <see cref="AudioSystem.OpenStreamFromFile"/> and sibling streaming APIs.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AudioStreamParams
{
    public AudioBus Bus;
    public float Volume;
    public float Pitch;
    public float Pan;
    public byte Loop;
    public byte StartPaused;
    public float FadeInSeconds;

    public static AudioStreamParams Music(float volume = 1f, bool loop = true, float fadeInSeconds = 0f) => new AudioStreamParams
    {
        Bus = AudioBus.Music,
        Volume = volume,
        Pitch = 1f,
        Pan = 0f,
        Loop = (byte)(loop ? 1 : 0),
        StartPaused = 0,
        FadeInSeconds = fadeInSeconds,
    };

    public static AudioStreamParams Ambient(float volume = 1f, float pan = 0f, bool loop = true, float fadeInSeconds = 0f) => new AudioStreamParams
    {
        Bus = AudioBus.Sfx,
        Volume = volume,
        Pitch = 1f,
        Pan = pan,
        Loop = (byte)(loop ? 1 : 0),
        StartPaused = 0,
        FadeInSeconds = fadeInSeconds,
    };

    public static AudioStreamParams OneShot(AudioBus bus = AudioBus.Sfx, float volume = 1f, float pitch = 1f, float pan = 0f) => new AudioStreamParams
    {
        Bus = bus,
        Volume = volume,
        Pitch = pitch,
        Pan = pan,
        Loop = 0,
        StartPaused = 0,
        FadeInSeconds = 0f,
    };
}

/// <summary>
/// Unmanaged per-stream SPSC ring-buffer slot stored in persistent native memory.
/// Producer: BringEngine.AudioStreamDecoder thread (writes RingSamples &amp; RingWriteFrame).
/// Consumer: BringEngine.AudioMixer thread / RenderMixFrames (reads RingSamples &amp; advances RingReadFrame).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct AudioStreamSlot
{
    public float* RingSamples;       // Interleaved stereo Float32 ring buffer (RingCapacityFrames * 2 floats)
    public nuint RingAllocBytes;
    public int RingCapacityFrames;   // Power of two (default 16384 stereo frames)
    public int RingMask;             // RingCapacityFrames - 1

    public long RingWriteFrame;      // Monotonic frame counter written by decoder (Volatile)
    public long RingReadFrame;       // Monotonic frame counter read by mixer (Volatile)
    public double ResampleFrac;      // Fractional sample position [0, 1)

    public int SourceSampleRate;
    public int SourceChannels;       // 1 = mono (equal-power pan), 2+ = stereo (balance pan)

    public float Volume;
    public float FadeCurrent;
    public float FadeTarget;
    public float FadeRatePerSecond;
    public float Pitch;
    public float Pan;

    public AudioBus Bus;
    public byte Loop;
    public byte EndOfStream;
    public byte StopWhenFadeZero;
    public byte DecodeError;
    public AudioStreamState State;
}

/// <summary>
/// Quarantined background streaming decoder layer supporting OGG Vorbis (via pure-C# NVorbis)
/// and chunked PCM/Float WAV streams. Feeds lock-free native SPSC ring buffers so the mixer
/// thread performs 0 GC allocations during playback.
/// Lock ordering rule (deadlock-free): always acquire Instance.DecoderLock BEFORE AudioState.SpinLock.
/// Mixer thread NEVER acquires DecoderLock; decoder thread NEVER acquires AudioState.SpinLock.
/// </summary>
internal static unsafe class AudioStreamRuntime
{
    internal const int DefaultRingFrames = 16384; // ~341ms @ 48kHz = 128 KB stereo float32
    internal const int PrefillTargetFrames = 8192;
    private const int DecodeChunkFrames = 2048;
    private const int MaxAudioInstances = 4;

    private const uint ChunkRiff = 0x46464952u;   // "RIFF"
    private const uint FormatWave = 0x45564157u;  // "WAVE"
    private const uint ChunkFmt = 0x20746D66u;    // "fmt "
    private const uint ChunkData = 0x61746164u;   // "data"
    private const uint MagicOggS = 0x5367674Fu;   // "OggS"

    private const ushort FormatPcm = 1;
    private const ushort FormatIeeeFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    private struct WavStreamInfo
    {
        public long DataStartOffset;
        public long DataByteLength;
        public int SampleRate;
        public ushort SrcChannels;
        public ushort BitsPerSample;
        public int BytesPerFrame;
        public bool IsFloat;
    }

    private struct ManagedStreamSource
    {
        public AudioStreamFormat Format;
        public Stream? BackingStream;
        public VorbisReader? Vorbis;
        public WavStreamInfo Wav;
        public long WavBytesRead;
        public byte[]? ByteScratch;
        public float[]? FloatScratch;
        public uint Generation;
        public bool Active;

        public void DisposeResources()
        {
            if (Vorbis != null)
            {
                try
                {
                    Vorbis.Dispose();
                }
                catch
                {
                }

                Vorbis = null;
            }

            if (BackingStream != null)
            {
                try
                {
                    BackingStream.Dispose();
                }
                catch
                {
                }

                BackingStream = null;
            }

            ByteScratch = null;
            FloatScratch = null;
            Active = false;
            Generation = 0u;
        }
    }

    private sealed class DecoderInstance
    {
        public readonly object DecoderLock = new();
        public AutoResetEvent? WakeSignal;
        public Thread? DecoderThread;
        public ManagedStreamSource[]? Sources;
        public AudioState* Audio;
        public volatile bool Active;
    }

    private static readonly DecoderInstance[] s_instances = new DecoderInstance[MaxAudioInstances];
    private static readonly object s_globalLock = new();

    public static void Start(AudioState* audio, int syncSlot, int maxStreams)
    {
        if ((uint)syncSlot >= MaxAudioInstances)
        {
            return;
        }

        var inst = new DecoderInstance
        {
            WakeSignal = new AutoResetEvent(false),
            Sources = new ManagedStreamSource[maxStreams],
            Audio = audio,
            Active = true,
        };

        lock (s_globalLock)
        {
            s_instances[syncSlot] = inst;
        }

        try
        {
            var thread = new Thread(DecoderThreadEntry)
            {
                Name = "BringEngine.AudioStreamDecoder",
                IsBackground = true,
                Priority = ThreadPriority.Normal,
            };
            inst.DecoderThread = thread;
            thread.Start(syncSlot);
        }
        catch
        {
            inst.Active = false;
            lock (s_globalLock)
            {
                s_instances[syncSlot] = null!;
            }

            try
            {
                inst.WakeSignal?.Dispose();
            }
            catch
            {
            }

            throw;
        }
    }

    public static void Stop(AudioState* audio, int syncSlot)
    {
        DecoderInstance? inst;
        lock (s_globalLock)
        {
            if ((uint)syncSlot >= MaxAudioInstances)
            {
                return;
            }

            inst = s_instances[syncSlot];
            if (inst != null)
            {
                inst.Active = false;
            }
        }

        if (inst == null)
        {
            return;
        }

        try
        {
            inst.WakeSignal?.Set();
        }
        catch
        {
        }

        try
        {
            inst.DecoderThread?.Join();
        }
        catch
        {
        }

        lock (inst.DecoderLock)
        {
            if (inst.Sources != null)
            {
                for (int i = 0; i < inst.Sources.Length; i++)
                {
                    inst.Sources[i].DisposeResources();
                }
            }
        }

        if (audio != null && audio->Streams != null)
        {
            for (int i = 0; i < audio->MaxStreams; i++)
            {
                if (audio->Streams[i].RingSamples != null)
                {
                    NativeMemoryTracker.AlignedFree(audio->Streams[i].RingSamples, audio->Streams[i].RingAllocBytes);
                    audio->Streams[i] = default;
                }
            }

            Volatile.Write(ref audio->ActiveStreamCount, 0);
        }

        try
        {
            inst.WakeSignal?.Dispose();
        }
        catch
        {
        }

        lock (s_globalLock)
        {
            s_instances[syncSlot] = null!;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SignalDecoder(int syncSlot)
    {
        if ((uint)syncSlot >= MaxAudioInstances)
        {
            return;
        }

        DecoderInstance? inst = Volatile.Read(ref s_instances[syncSlot]);
        if (inst == null || !inst.Active)
        {
            return;
        }

        try
        {
            inst.WakeSignal?.Set();
        }
        catch
        {
        }
    }

    public static AudioStreamFormat DetectFormat(ReadOnlySpan<byte> headerBytes, string? pathHint, AudioStreamFormat requested)
    {
        if (requested != AudioStreamFormat.Auto)
        {
            return requested;
        }

        if (headerBytes.Length >= 4)
        {
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(0, 4));
            if (magic == MagicOggS)
            {
                return AudioStreamFormat.Ogg;
            }

            if (magic == ChunkRiff)
            {
                return AudioStreamFormat.Wav;
            }
        }

        if (!string.IsNullOrEmpty(pathHint))
        {
            string ext = Path.GetExtension(pathHint);
            if (string.Equals(ext, ".ogg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".oga", StringComparison.OrdinalIgnoreCase))
            {
                return AudioStreamFormat.Ogg;
            }

            if (string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase))
            {
                return AudioStreamFormat.Wav;
            }
        }

        return AudioStreamFormat.Auto;
    }

    public static AudioStreamHandle OpenStream(
        AudioState* audio,
        Stream backingStream,
        string? sourceLabel,
        in AudioStreamParams p,
        AudioStreamFormat requestedFormat)
    {
        if (audio == null || Volatile.Read(ref audio->Active) == 0 || audio->Streams == null || audio->MaxStreams <= 0)
        {
            backingStream.Dispose();
            return AudioStreamHandle.Invalid;
        }

        int syncSlot = audio->SyncSlot;
        DecoderInstance? inst = (uint)syncSlot < MaxAudioInstances ? Volatile.Read(ref s_instances[syncSlot]) : null;
        if (inst == null || !inst.Active || inst.Sources == null)
        {
            backingStream.Dispose();
            return AudioStreamHandle.Invalid;
        }

        // Detect format from leading magic bytes
        byte[] header = new byte[12];
        int hdrRead = 0;
        try
        {
            if (backingStream.CanSeek)
            {
                backingStream.Position = 0;
            }

            while (hdrRead < header.Length)
            {
                int n = backingStream.Read(header, hdrRead, header.Length - hdrRead);
                if (n <= 0)
                {
                    break;
                }

                hdrRead += n;
            }

            if (backingStream.CanSeek)
            {
                backingStream.Position = 0;
            }
        }
        catch (Exception ex)
        {
            backingStream.Dispose();
            LogSystem.Warn(audio->Log, $"AudioSystem.OpenStream failed reading header '{sourceLabel ?? ""}': {ex.Message}");
            return AudioStreamHandle.Invalid;
        }

        AudioStreamFormat fmt = DetectFormat(header.AsSpan(0, hdrRead), sourceLabel, requestedFormat);
        if (fmt == AudioStreamFormat.Auto)
        {
            backingStream.Dispose();
            LogSystem.Warn(audio->Log, $"AudioSystem.OpenStream unrecognized audio format '{sourceLabel ?? ""}'");
            return AudioStreamHandle.Invalid;
        }

        ManagedStreamSource prepared = default;
        int srcRate;
        int srcChannels;

        try
        {
            if (fmt == AudioStreamFormat.Ogg)
            {
                var vorbis = new VorbisReader(backingStream, closeOnDispose: false);
                if (vorbis.SampleRate <= 0 || vorbis.Channels <= 0)
                {
                    vorbis.Dispose();
                    backingStream.Dispose();
                    return AudioStreamHandle.Invalid;
                }

                srcRate = vorbis.SampleRate;
                srcChannels = vorbis.Channels;
                prepared = new ManagedStreamSource
                {
                    Format = AudioStreamFormat.Ogg,
                    BackingStream = backingStream,
                    Vorbis = vorbis,
                    FloatScratch = new float[DecodeChunkFrames * Math.Max(2, srcChannels)],
                };
            }
            else
            {
                if (!TryParseWavStreamHeader(backingStream, out WavStreamInfo wavInfo))
                {
                    backingStream.Dispose();
                    LogSystem.Warn(audio->Log, $"AudioSystem.OpenStream invalid WAV header '{sourceLabel ?? ""}'");
                    return AudioStreamHandle.Invalid;
                }

                backingStream.Position = wavInfo.DataStartOffset;
                srcRate = wavInfo.SampleRate;
                srcChannels = wavInfo.SrcChannels;
                int scratchBytes = Math.Max(wavInfo.BytesPerFrame, Math.Max(4096, Math.Min(65536, DecodeChunkFrames * wavInfo.BytesPerFrame)));
                prepared = new ManagedStreamSource
                {
                    Format = AudioStreamFormat.Wav,
                    BackingStream = backingStream,
                    Wav = wavInfo,
                    WavBytesRead = 0,
                    ByteScratch = new byte[scratchBytes],
                };
            }
        }
        catch (Exception ex)
        {
            prepared.DisposeResources();
            try
            {
                backingStream.Dispose();
            }
            catch
            {
            }

            LogSystem.Warn(audio->Log, $"AudioSystem.OpenStream failed initializing {fmt} decoder '{sourceLabel ?? ""}': {ex.Message}");
            return AudioStreamHandle.Invalid;
        }

        nuint ringBytes = (nuint)((long)DefaultRingFrames * 2 * sizeof(float));
        float* ringPtr = (float*)NativeMemoryTracker.AlignedAlloc(ringBytes, 64);
        new Span<float>(ringPtr, DefaultRingFrames * 2).Clear();

        int slotIdx = -1;
        uint gen = 0u;

        // Lock ordering: DecoderLock BEFORE AudioState.SpinLock
        lock (inst.DecoderLock)
        {
            AudioSystem.AcquireLockInternal(audio);
            try
            {
                if (Volatile.Read(ref audio->Active) != 0)
                {
                    for (int i = 0; i < audio->MaxStreams; i++)
                    {
                        if (audio->Streams[i].State == AudioStreamState.Inactive && !inst.Sources[i].Active)
                        {
                            slotIdx = i;
                            break;
                        }
                    }

                    if (slotIdx >= 0)
                    {
                        AudioBus bus = (byte)p.Bus < (byte)AudioBus.Count ? p.Bus : AudioBus.Music;
                        float vol = float.IsFinite(p.Volume) ? DetMath.Clamp(p.Volume, 0f, 4f) : 0f;
                        float pitch = float.IsFinite(p.Pitch) ? DetMath.Clamp(p.Pitch <= 0f ? 1f : p.Pitch, 0.125f, 4f) : 1f;
                        float pan = float.IsFinite(p.Pan) ? DetMath.Clamp(p.Pan, -1f, 1f) : 0f;
                        float fadeIn = float.IsFinite(p.FadeInSeconds) && p.FadeInSeconds > 1e-4f ? p.FadeInSeconds : 0f;

                        gen = audio->StreamGens[slotIdx];
                        audio->Streams[slotIdx] = new AudioStreamSlot
                        {
                            RingSamples = ringPtr,
                            RingAllocBytes = ringBytes,
                            RingCapacityFrames = DefaultRingFrames,
                            RingMask = DefaultRingFrames - 1,
                            RingWriteFrame = 0,
                            RingReadFrame = 0,
                            ResampleFrac = 0.0,
                            SourceSampleRate = srcRate,
                            SourceChannels = srcChannels,
                            Volume = vol,
                            FadeCurrent = fadeIn > 0f ? 0f : 1f,
                            FadeTarget = 1f,
                            FadeRatePerSecond = fadeIn > 0f ? (1f / fadeIn) : 0f,
                            Pitch = pitch,
                            Pan = pan,
                            Bus = bus,
                            Loop = p.Loop,
                            EndOfStream = 0,
                            StopWhenFadeZero = 0,
                            DecodeError = 0,
                            State = p.StartPaused != 0 ? AudioStreamState.Paused : AudioStreamState.Playing,
                        };

                        prepared.Generation = gen;
                        prepared.Active = true;
                        inst.Sources[slotIdx] = prepared;
                        Volatile.Write(ref audio->ActiveStreamCount, Volatile.Read(ref audio->ActiveStreamCount) + 1);
                    }
                }
            }
            finally
            {
                AudioSystem.ReleaseLockInternal(audio);
            }

            if (slotIdx >= 0)
            {
                // Pre-fill ring buffer synchronously so playback starts with zero stutter and headless tests are deterministic!
                RefillSlotUnderDecoderLock(ref inst.Sources[slotIdx], ref audio->Streams[slotIdx], PrefillTargetFrames);
            }
        }

        if (slotIdx < 0)
        {
            NativeMemoryTracker.AlignedFree(ringPtr, ringBytes);
            prepared.DisposeResources();
            LogSystem.Warn(audio->Log, $"AudioSystem.OpenStream failed: stream table full (maxStreams={audio->MaxStreams})");
            return AudioStreamHandle.Invalid;
        }

        SignalDecoder(syncSlot);
        return AudioStreamHandle.Create((uint)slotIdx, gen);
    }

    public static bool CloseStream(AudioState* audio, AudioStreamHandle handle)
    {
        if (audio == null || Volatile.Read(ref audio->Active) == 0 || !handle.IsValid || audio->Streams == null)
        {
            return false;
        }

        uint idx = handle.Index;
        if (idx >= (uint)audio->MaxStreams)
        {
            return false;
        }

        int syncSlot = audio->SyncSlot;
        DecoderInstance? inst = (uint)syncSlot < MaxAudioInstances ? Volatile.Read(ref s_instances[syncSlot]) : null;
        if (inst == null || inst.Sources == null)
        {
            return false;
        }

        float* toFree = null;
        nuint toFreeBytes = 0;
        bool closed = false;

        lock (inst.DecoderLock)
        {
            AudioSystem.AcquireLockInternal(audio);
            try
            {
                if (Volatile.Read(ref audio->Active) != 0 &&
                    audio->StreamGens[idx] == handle.Generation &&
                    audio->Streams[idx].State != AudioStreamState.Inactive)
                {
                    toFree = audio->Streams[idx].RingSamples;
                    toFreeBytes = audio->Streams[idx].RingAllocBytes;
                    audio->Streams[idx] = default;
                    AudioSystem.BumpGenInternal(ref audio->StreamGens[idx]);
                    int active = Volatile.Read(ref audio->ActiveStreamCount);
                    if (active > 0)
                    {
                        Volatile.Write(ref audio->ActiveStreamCount, active - 1);
                    }

                    closed = true;
                }
            }
            finally
            {
                AudioSystem.ReleaseLockInternal(audio);
            }

            if (closed)
            {
                inst.Sources[idx].DisposeResources();
            }
        }

        if (toFree != null)
        {
            NativeMemoryTracker.AlignedFree(toFree, toFreeBytes);
        }

        return closed;
    }

    public static void CloseStreamsOnBus(AudioState* audio, AudioBus bus)
    {
        if (audio == null || Volatile.Read(ref audio->Active) == 0 || audio->Streams == null)
        {
            return;
        }

        int syncSlot = audio->SyncSlot;
        DecoderInstance? inst = (uint)syncSlot < MaxAudioInstances ? Volatile.Read(ref s_instances[syncSlot]) : null;
        if (inst == null || inst.Sources == null)
        {
            return;
        }

        int max = audio->MaxStreams;
        int batchCap = Math.Min(Math.Max(1, max), 64);
        float** freePtrs = stackalloc float*[batchCap];
        nuint* freeSizes = stackalloc nuint[batchCap];
        int* closedSlots = stackalloc int[batchCap];

        while (true)
        {
            int closedCount = 0;
            bool more = false;
            lock (inst.DecoderLock)
            {
                AudioSystem.AcquireLockInternal(audio);
                try
                {
                    if (Volatile.Read(ref audio->Active) == 0)
                    {
                        return;
                    }

                    int active = Volatile.Read(ref audio->ActiveStreamCount);
                    for (int i = 0; i < max; i++)
                    {
                        if (audio->Streams[i].State != AudioStreamState.Inactive &&
                            (bus == AudioBus.Master || audio->Streams[i].Bus == bus))
                        {
                            if (closedCount >= batchCap)
                            {
                                more = true;
                                break;
                            }

                            freePtrs[closedCount] = audio->Streams[i].RingSamples;
                            freeSizes[closedCount] = audio->Streams[i].RingAllocBytes;
                            closedSlots[closedCount] = i;
                            closedCount++;

                            audio->Streams[i] = default;
                            AudioSystem.BumpGenInternal(ref audio->StreamGens[i]);
                            if (active > 0)
                            {
                                active--;
                            }
                        }
                    }

                    Volatile.Write(ref audio->ActiveStreamCount, active);
                }
                finally
                {
                    AudioSystem.ReleaseLockInternal(audio);
                }

                // Dispose managed I/O resources outside real-time AudioState.SpinLock (still under DecoderLock)
                for (int i = 0; i < closedCount; i++)
                {
                    inst.Sources[closedSlots[i]].DisposeResources();
                }
            }

            for (int i = 0; i < closedCount; i++)
            {
                if (freePtrs[i] != null)
                {
                    NativeMemoryTracker.AlignedFree(freePtrs[i], freeSizes[i]);
                }
            }

            if (!more)
            {
                break;
            }
        }
    }

    public static void PumpAllStreams(AudioState* audio)
    {
        if (audio == null || Volatile.Read(ref audio->Active) == 0 || audio->Streams == null)
        {
            return;
        }

        int syncSlot = audio->SyncSlot;
        DecoderInstance? inst = (uint)syncSlot < MaxAudioInstances ? Volatile.Read(ref s_instances[syncSlot]) : null;
        if (inst == null || !inst.Active || inst.Sources == null)
        {
            return;
        }

        lock (inst.DecoderLock)
        {
            if (Volatile.Read(ref audio->Active) == 0)
            {
                return;
            }

            for (int i = 0; i < audio->MaxStreams; i++)
            {
                if (!inst.Sources[i].Active)
                {
                    continue;
                }

                ref AudioStreamSlot slot = ref audio->Streams[i];
                AudioStreamState st = (AudioStreamState)Volatile.Read(ref Unsafe.As<AudioStreamState, byte>(ref slot.State));
                if (st == AudioStreamState.Inactive || st == AudioStreamState.Finished)
                {
                    continue;
                }

                if (Volatile.Read(ref slot.EndOfStream) != 0)
                {
                    continue;
                }

                RefillSlotUnderDecoderLock(ref inst.Sources[i], ref slot, slot.RingCapacityFrames - 1);
            }
        }
    }

    private static void DecoderThreadEntry(object? arg)
    {
        int syncSlot = (int)arg!;
        DecoderInstance? inst = (uint)syncSlot < MaxAudioInstances ? Volatile.Read(ref s_instances[syncSlot]) : null;
        if (inst == null)
        {
            return;
        }

        AutoResetEvent wakeEvt = inst.WakeSignal!;
        AudioState* audio = inst.Audio;

        while (Volatile.Read(ref audio->ShutdownFlag) == 0 && inst.Active)
        {
            if (audio->IsHeadless != 0)
            {
                wakeEvt.WaitOne(50);
                continue;
            }

            bool didWork = false;
            lock (inst.DecoderLock)
            {
                if (Volatile.Read(ref audio->ShutdownFlag) == 0 && inst.Active && inst.Sources != null && audio->Streams != null)
                {
                    for (int i = 0; i < audio->MaxStreams; i++)
                    {
                        if (!inst.Sources[i].Active)
                        {
                            continue;
                        }

                        ref AudioStreamSlot slot = ref audio->Streams[i];
                        AudioStreamState st = (AudioStreamState)Volatile.Read(ref Unsafe.As<AudioStreamState, byte>(ref slot.State));
                        if (st == AudioStreamState.Inactive || st == AudioStreamState.Finished)
                        {
                            continue;
                        }

                        if (Volatile.Read(ref slot.EndOfStream) != 0)
                        {
                            continue;
                        }

                        long write = Volatile.Read(ref slot.RingWriteFrame);
                        long read = Volatile.Read(ref slot.RingReadFrame);
                        long buffered = write - read;
                        if (buffered < (slot.RingCapacityFrames >> 1))
                        {
                            if (RefillSlotUnderDecoderLock(ref inst.Sources[i], ref slot, slot.RingCapacityFrames - 1) > 0)
                            {
                                didWork = true;
                            }
                        }
                    }
                }
            }

            wakeEvt.WaitOne(didWork ? 4 : 12);
        }
    }

    private static int RefillSlotUnderDecoderLock(ref ManagedStreamSource src, ref AudioStreamSlot slot, int targetBufferedFrames)
    {
        if (!src.Active || slot.RingSamples == null || slot.RingCapacityFrames <= 1)
        {
            return 0;
        }

        long write = Volatile.Read(ref slot.RingWriteFrame);
        long read = Volatile.Read(ref slot.RingReadFrame);
        long buffered = write - read;
        int maxFill = Math.Min(targetBufferedFrames, slot.RingCapacityFrames - 1);
        int toProduce = (int)Math.Max(0L, maxFill - buffered);
        if (toProduce <= 0)
        {
            return 0;
        }

        int totalProduced = 0;
        float* ring = slot.RingSamples;
        int mask = slot.RingMask;

        while (totalProduced < toProduce)
        {
            int chunk = Math.Min(DecodeChunkFrames, toProduce - totalProduced);
            bool loop = Volatile.Read(ref slot.Loop) != 0;
            int got;

            if (src.Format == AudioStreamFormat.Ogg)
            {
                got = DecodeOggFrames(ref src, ring, write, mask, chunk, loop, out bool eof, out bool err);
                if (err)
                {
                    Volatile.Write(ref slot.DecodeError, 1);
                    Volatile.Write(ref slot.EndOfStream, 1);
                    break;
                }

                if (got > 0)
                {
                    write += got;
                    totalProduced += got;
                    Volatile.Write(ref slot.RingWriteFrame, write);
                }

                if (eof)
                {
                    Volatile.Write(ref slot.EndOfStream, 1);
                    break;
                }

                if (got == 0)
                {
                    break;
                }
            }
            else
            {
                got = DecodeWavFrames(ref src, ring, write, mask, chunk, loop, out bool eof, out bool err);
                if (err)
                {
                    Volatile.Write(ref slot.DecodeError, 1);
                    Volatile.Write(ref slot.EndOfStream, 1);
                    break;
                }

                if (got > 0)
                {
                    write += got;
                    totalProduced += got;
                    Volatile.Write(ref slot.RingWriteFrame, write);
                }

                if (eof)
                {
                    Volatile.Write(ref slot.EndOfStream, 1);
                    break;
                }

                if (got == 0)
                {
                    break;
                }
            }
        }

        return totalProduced;
    }

    private static int DecodeOggFrames(
        ref ManagedStreamSource src,
        float* ring,
        long writeStart,
        int mask,
        int maxFrames,
        bool loop,
        out bool reachedEof,
        out bool error)
    {
        reachedEof = false;
        error = false;
        VorbisReader? vorbis = src.Vorbis;
        float[]? scratch = src.FloatScratch;
        if (vorbis == null || scratch == null)
        {
            reachedEof = true;
            return 0;
        }

        int ch = vorbis.Channels;
        int framesFit = Math.Min(maxFrames, scratch.Length / ch);
        if (framesFit <= 0)
        {
            return 0;
        }

        int framesWritten = 0;
        int loopGuard = 0;
        while (framesWritten < framesFit)
        {
            int reqFloats = (framesFit - framesWritten) * ch;
            int readFloats;
            try
            {
                readFloats = vorbis.ReadSamples(scratch, 0, reqFloats);
            }
            catch
            {
                error = true;
                return framesWritten;
            }

            int readFrames = readFloats / ch;
            if (readFrames > 0)
            {
                for (int f = 0; f < readFrames; f++)
                {
                    int dstIdx = (int)((writeStart + framesWritten + f) & mask) * 2;
                    if (ch == 1)
                    {
                        float s = SanitizeSample(scratch[f]);
                        ring[dstIdx] = s;
                        ring[dstIdx + 1] = s;
                    }
                    else if (ch == 2)
                    {
                        int o = f * 2;
                        ring[dstIdx] = SanitizeSample(scratch[o]);
                        ring[dstIdx + 1] = SanitizeSample(scratch[o + 1]);
                    }
                    else if (ch == 4)
                    {
                        // Vorbis 4-channel quad layout: FL, FR, RL, RR
                        const float InvSqrt2 = 0.70710678f;
                        int o = f * 4;
                        float fl = SanitizeSample(scratch[o]);
                        float fr = SanitizeSample(scratch[o + 1]);
                        float rl = SanitizeSample(scratch[o + 2]);
                        float rr = SanitizeSample(scratch[o + 3]);
                        ring[dstIdx] = DetMath.Clamp(fl + rl * InvSqrt2, -1f, 1f);
                        ring[dstIdx + 1] = DetMath.Clamp(fr + rr * InvSqrt2, -1f, 1f);
                    }
                    else
                    {
                        // Vorbis 3ch / 5ch / 5.1+ layout: [0]=FL, [1]=FC, [2]=FR, ...
                        int o = f * ch;
                        float fl = SanitizeSample(scratch[o]);
                        float fc = SanitizeSample(scratch[o + 1]) * 0.70710678f;
                        float fr = SanitizeSample(scratch[o + 2]);
                        ring[dstIdx] = DetMath.Clamp(fl + fc, -1f, 1f);
                        ring[dstIdx + 1] = DetMath.Clamp(fr + fc, -1f, 1f);
                    }
                }

                framesWritten += readFrames;
                loopGuard = 0;
            }
            else
            {
                if (loop && loopGuard < 2)
                {
                    loopGuard++;
                    try
                    {
                        vorbis.SamplePosition = 0;
                    }
                    catch
                    {
                        error = true;
                        return framesWritten;
                    }
                }
                else
                {
                    reachedEof = true;
                    break;
                }
            }
        }

        return framesWritten;
    }

    private static int DecodeWavFrames(
        ref ManagedStreamSource src,
        float* ring,
        long writeStart,
        int mask,
        int maxFrames,
        bool loop,
        out bool reachedEof,
        out bool error)
    {
        reachedEof = false;
        error = false;
        Stream? stream = src.BackingStream;
        byte[]? scratch = src.ByteScratch;
        if (stream == null || scratch == null || src.Wav.BytesPerFrame <= 0)
        {
            reachedEof = true;
            return 0;
        }

        int bpf = src.Wav.BytesPerFrame;
        int maxFramesInScratch = scratch.Length / bpf;
        if (maxFramesInScratch <= 0)
        {
            error = true;
            return 0;
        }

        int framesWritten = 0;
        int loopGuard = 0;
        while (framesWritten < maxFrames)
        {
            long remainingBytes = src.Wav.DataByteLength - src.WavBytesRead;
            long remainingFrames = remainingBytes / bpf;
            if (remainingFrames <= 0)
            {
                if (loop && loopGuard < 2 && src.Wav.DataByteLength >= bpf)
                {
                    loopGuard++;
                    try
                    {
                        stream.Position = src.Wav.DataStartOffset;
                        src.WavBytesRead = 0;
                        continue;
                    }
                    catch
                    {
                        error = true;
                        return framesWritten;
                    }
                }

                reachedEof = true;
                break;
            }

            int toReadFrames = (int)Math.Min(Math.Min(maxFrames - framesWritten, maxFramesInScratch), remainingFrames);
            int toReadBytes = toReadFrames * bpf;
            int gotBytes = 0;
            try
            {
                while (gotBytes < toReadBytes)
                {
                    int n = stream.Read(scratch, gotBytes, toReadBytes - gotBytes);
                    if (n <= 0)
                    {
                        break;
                    }

                    gotBytes += n;
                }
            }
            catch
            {
                error = true;
                return framesWritten;
            }

            int gotFrames = gotBytes / bpf;
            if (gotFrames <= 0)
            {
                reachedEof = true;
                break;
            }

            src.WavBytesRead += (long)gotFrames * bpf;
            ReadOnlySpan<byte> span = scratch.AsSpan(0, gotFrames * bpf);
            ushort ch = src.Wav.SrcChannels;
            ushort bits = src.Wav.BitsPerSample;
            bool isFloat = src.Wav.IsFloat;
            int bps = bits >> 3;

            for (int f = 0; f < gotFrames; f++)
            {
                int frameOff = f * bpf;
                int dstIdx = (int)((writeStart + framesWritten + f) & mask) * 2;
                if (ch == 1)
                {
                    float s = ReadWavSample(span, frameOff, isFloat, bits);
                    ring[dstIdx] = s;
                    ring[dstIdx + 1] = s;
                }
                else if (ch == 2)
                {
                    ring[dstIdx] = ReadWavSample(span, frameOff, isFloat, bits);
                    ring[dstIdx + 1] = ReadWavSample(span, frameOff + bps, isFloat, bits);
                }
                else if (ch == 4)
                {
                    const float InvSqrt2 = 0.70710678f;
                    float fl = ReadWavSample(span, frameOff, isFloat, bits);
                    float fr = ReadWavSample(span, frameOff + bps, isFloat, bits);
                    float rl = ReadWavSample(span, frameOff + bps * 2, isFloat, bits);
                    float rr = ReadWavSample(span, frameOff + bps * 3, isFloat, bits);
                    ring[dstIdx] = DetMath.Clamp(fl + rl * InvSqrt2, -1f, 1f);
                    ring[dstIdx + 1] = DetMath.Clamp(fr + rr * InvSqrt2, -1f, 1f);
                }
                else
                {
                    float c0 = ReadWavSample(span, frameOff, isFloat, bits);
                    float c1 = ReadWavSample(span, frameOff + bps, isFloat, bits);
                    float center = ch >= 3 ? ReadWavSample(span, frameOff + bps * 2, isFloat, bits) * 0.70710678f : 0f;
                    ring[dstIdx] = DetMath.Clamp(c0 + center, -1f, 1f);
                    ring[dstIdx + 1] = DetMath.Clamp(c1 + center, -1f, 1f);
                }
            }

            framesWritten += gotFrames;
            loopGuard = 0;
        }

        return framesWritten;
    }

    /// <summary>
    /// Mixes all active playing streams directly into <paramref name="outInterleaved"/>.
    /// Called inside <see cref="AudioSystem.RenderMixFrames"/> while holding AudioState.SpinLock.
    /// Strictly 0 GC allocations and never acquires DecoderLock.
    /// </summary>
    public static void MixStreamsLocked(AudioState* audio, float* outInterleaved, int frameCount, int outCh, int outRate, float masterVol)
    {
        if (audio->Streams == null || audio->MaxStreams <= 0)
        {
            return;
        }

        bool needWake = false;
        float invOutRate = 1f / outRate;

        for (int s = 0; s < audio->MaxStreams; s++)
        {
            ref AudioStreamSlot slot = ref audio->Streams[s];
            if (slot.State != AudioStreamState.Playing || slot.RingSamples == null)
            {
                continue;
            }

            int busIdx = (int)slot.Bus;
            float busVolRaw = ((uint)busIdx < (uint)AudioBus.Count && Volatile.Read(ref audio->BusMuted[busIdx]) == 0)
                ? Volatile.Read(ref audio->BusVolumes[busIdx])
                : 0f;
            float busVol = float.IsFinite(busVolRaw) ? busVolRaw : 0f;
            float streamVol = float.IsFinite(slot.Volume) ? slot.Volume : 0f;
            float baseGain = masterVol * (busIdx == (int)AudioBus.Master ? 1f : busVol) * streamVol;
            if (!float.IsFinite(baseGain))
            {
                baseGain = 0f;
            }

            double step = ((double)slot.SourceSampleRate / outRate) * slot.Pitch;
            if (!double.IsFinite(step) || step <= 0.0)
            {
                step = 1.0;
            }

            float pan = float.IsFinite(slot.Pan) ? DetMath.Clamp(slot.Pan, -1f, 1f) : 0f;
            float panL, panR;
            if (slot.SourceChannels <= 1)
            {
                float angle = (pan + 1f) * 0.5f * DetMath.HalfPi;
                panL = DetMath.Cos(angle) * 1.41421356f;
                panR = DetMath.Sin(angle) * 1.41421356f;
            }
            else
            {
                panL = pan > 0f ? (1f - pan) : 1f;
                panR = pan < 0f ? (1f + pan) : 1f;
            }

            // Acquire-release order: read EndOfStream BEFORE RingWriteFrame so seeing eos==true
            // guarantees visibility of the producer's final RingWriteFrame & tail samples!
            bool eos = Volatile.Read(ref slot.EndOfStream) != 0;
            long writeFrame = Volatile.Read(ref slot.RingWriteFrame);
            long readFrame = slot.RingReadFrame;
            double fracPos = slot.ResampleFrac;
            if (!double.IsFinite(fracPos) || fracPos < 0.0)
            {
                fracPos = 0.0;
            }

            float* ring = slot.RingSamples;
            int mask = slot.RingMask;
            float fadeCur = slot.FadeCurrent;
            float fadeTarget = slot.FadeTarget;
            float fadeStep = slot.FadeRatePerSecond * invOutRate;
            bool finished = false;

            for (int f = 0; f < frameCount; f++)
            {
                if (fadeStep > 0f)
                {
                    if (fadeCur < fadeTarget)
                    {
                        fadeCur += fadeStep;
                        if (fadeCur >= fadeTarget)
                        {
                            fadeCur = fadeTarget;
                            fadeStep = 0f;
                        }
                    }
                    else if (fadeCur > fadeTarget)
                    {
                        fadeCur -= fadeStep;
                        if (fadeCur <= fadeTarget)
                        {
                            fadeCur = fadeTarget;
                            fadeStep = 0f;
                        }
                    }
                    else
                    {
                        fadeStep = 0f;
                    }
                }

                if (slot.StopWhenFadeZero != 0 && fadeCur <= 1e-5f && fadeTarget <= 1e-5f)
                {
                    finished = true;
                    break;
                }

                if (readFrame >= writeFrame)
                {
                    if (eos)
                    {
                        finished = true;
                    }
                    else
                    {
                        needWake = true;
                    }

                    break;
                }

                float gain = baseGain * fadeCur;
                if (gain > 1e-6f)
                {
                    int i0 = (int)(readFrame & mask) * 2;
                    float s0L = ring[i0];
                    float s0R = ring[i0 + 1];
                    float s1L, s1R;
                    long nextFrame = readFrame + 1;
                    if (nextFrame < writeFrame)
                    {
                        int i1 = (int)(nextFrame & mask) * 2;
                        s1L = ring[i1];
                        s1R = ring[i1 + 1];
                    }
                    else
                    {
                        s1L = s0L;
                        s1R = s0R;
                    }

                    float frac = (float)fracPos;
                    float sL = s0L + (s1L - s0L) * frac;
                    float sR = s0R + (s1R - s0R) * frac;

                    if (outCh == 2)
                    {
                        int dst = f * 2;
                        outInterleaved[dst] += sL * (gain * panL);
                        outInterleaved[dst + 1] += sR * (gain * panR);
                    }
                    else
                    {
                        outInterleaved[f] += (sL + sR) * 0.5f * gain;
                    }
                }

                fracPos += step;
                long adv = (long)fracPos;
                fracPos -= adv;
                readFrame += adv;
                if (readFrame > writeFrame)
                {
                    readFrame = writeFrame;
                    fracPos = 0.0;
                }
            }

            slot.FadeCurrent = fadeCur;
            if (fadeStep == 0f)
            {
                slot.FadeRatePerSecond = 0f;
            }

            Volatile.Write(ref slot.RingReadFrame, readFrame);
            slot.ResampleFrac = fracPos;

            if (finished)
            {
                slot.State = AudioStreamState.Finished;
            }
            else if (!eos && (writeFrame - readFrame) < (slot.RingCapacityFrames >> 1))
            {
                needWake = true;
            }
        }

        if (needWake && audio->IsHeadless == 0)
        {
            SignalDecoder(audio->SyncSlot);
        }
    }

    private static bool TryParseWavStreamHeader(Stream stream, out WavStreamInfo info)
    {
        info = default;
        if (!stream.CanSeek || stream.Length < 44)
        {
            return false;
        }

        stream.Position = 0;
        byte[] riff = new byte[12];
        if (!ReadExact(stream, riff, 12))
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(0, 4)) != ChunkRiff ||
            BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(8, 4)) != FormatWave)
        {
            return false;
        }

        bool hasFmt = false;
        ushort formatTag = 0;
        ushort srcChannels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        long dataOffset = -1;
        long dataSize = 0;

        byte[] chunkHdr = new byte[8];
        byte[] fmtBuf = new byte[40];

        while (stream.Position + 8 <= stream.Length)
        {
            if (!ReadExact(stream, chunkHdr, 8))
            {
                break;
            }

            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.AsSpan(0, 4));
            uint chunkSizeU = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.AsSpan(4, 4));
            long chunkPos = stream.Position;
            long remaining = stream.Length - chunkPos;
            long chunkSize = chunkSizeU > (ulong)remaining ? remaining : (long)chunkSizeU;

            if (chunkId == ChunkFmt && chunkSize >= 16)
            {
                int toRead = (int)Math.Min(chunkSize, fmtBuf.Length);
                if (!ReadExact(stream, fmtBuf, toRead))
                {
                    return false;
                }

                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.AsSpan(0, 2));
                srcChannels = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.AsSpan(2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmtBuf.AsSpan(4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.AsSpan(14, 2));

                if (formatTag == FormatExtensible && toRead >= 40)
                {
                    if (IsKsDataFormatBaseGuidTail(fmtBuf.AsSpan(26, 14)))
                    {
                        formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.AsSpan(24, 2));
                    }
                    else
                    {
                        formatTag = 0;
                    }
                }

                hasFmt = true;
            }
            else if (chunkId == ChunkData)
            {
                dataOffset = chunkPos;
                dataSize = chunkSize;
                if (hasFmt)
                {
                    break;
                }
            }

            long nextPos = chunkPos + chunkSize + (chunkSize & 1L);
            if (nextPos < chunkPos || nextPos > stream.Length)
            {
                break;
            }

            stream.Position = nextPos;
        }

        if (!hasFmt || dataOffset < 0 || dataSize <= 0 || srcChannels == 0 || srcChannels > 16 || sampleRate <= 0)
        {
            return false;
        }

        bool isPcm = formatTag == FormatPcm && (bitsPerSample == 8 || bitsPerSample == 16 || bitsPerSample == 24 || bitsPerSample == 32);
        bool isFloat = formatTag == FormatIeeeFloat && bitsPerSample == 32;
        if (!isPcm && !isFloat)
        {
            return false;
        }

        int bytesPerFrame = (bitsPerSample >> 3) * srcChannels;
        if (bytesPerFrame <= 0 || dataSize < bytesPerFrame)
        {
            return false;
        }

        info = new WavStreamInfo
        {
            DataStartOffset = dataOffset,
            DataByteLength = (dataSize / bytesPerFrame) * bytesPerFrame,
            SampleRate = sampleRate,
            SrcChannels = srcChannels,
            BitsPerSample = bitsPerSample,
            BytesPerFrame = bytesPerFrame,
            IsFloat = isFloat,
        };
        return true;
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, total, count - total);
            if (n <= 0)
            {
                return false;
            }

            total += n;
        }

        return true;
    }

    private static bool IsKsDataFormatBaseGuidTail(ReadOnlySpan<byte> tail14)
    {
        return tail14.Length == 14 &&
               tail14[0] == 0x00 && tail14[1] == 0x00 &&
               tail14[2] == 0x00 && tail14[3] == 0x00 &&
               tail14[4] == 0x10 && tail14[5] == 0x00 &&
               tail14[6] == 0x80 && tail14[7] == 0x00 &&
               tail14[8] == 0x00 && tail14[9] == 0xAA &&
               tail14[10] == 0x00 && tail14[11] == 0x38 &&
               tail14[12] == 0x9B && tail14[13] == 0x71;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeSample(float s) => float.IsFinite(s) ? DetMath.Clamp(s, -1f, 1f) : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ReadWavSample(ReadOnlySpan<byte> data, int byteOffset, bool isFloat, ushort bits)
    {
        if (isFloat)
        {
            float s = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(byteOffset, 4)));
            return float.IsFinite(s) ? s : 0f;
        }

        return bits switch
        {
            8 => (data[byteOffset] - 128) * (1.0f / 128.0f),
            16 => BinaryPrimitives.ReadInt16LittleEndian(data.Slice(byteOffset, 2)) * (1.0f / 32768.0f),
            24 => (data[byteOffset] | (data[byteOffset + 1] << 8) | ((sbyte)data[byteOffset + 2] << 16)) * (1.0f / 8388608.0f),
            32 => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(byteOffset, 4)) * (1.0f / 2147483648.0f),
            _ => 0f,
        };
    }
}
