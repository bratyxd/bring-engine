using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using BringEngine.Assets.Compression;
using BringEngine.Core.Memory;
using BringEngine.Networking;
using BringEngine.Simulation.Input;

namespace BringEngine.Rendering.Capture;

/// <summary>
/// 40-byte little-endian binary header for Bring Engine deterministic input recordings (<c>.brec</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct InputRecordingHeader
{
    public const uint MagicValue = 0x43455242u; // "BREC"
    public const ushort CurrentFormatVersion = 1;
    public const uint FlagLz4Compressed = 1u << 0;

    public uint Magic;
    public ushort FormatVersion;
    public ushort Reserved;
    public uint FixedTickHz;
    public uint Flags;
    public ulong Seed;
    public int FrameCount;
    public int UncompressedBytes;
    public int CompressedBytes;
    public uint PayloadCrc32;
}

[StructLayout(LayoutKind.Sequential)]
public struct RecordedGamepadState
{
    public uint InstanceId;
    public uint ButtonsDown;
    public float LeftX;
    public float LeftY;
    public float RightX;
    public float RightY;
    public float LeftTrigger;
    public float RightTrigger;
    public byte Connected;
}

[StructLayout(LayoutKind.Sequential)]
public struct RecordedTouchPoint
{
    public long TouchDeviceId;
    public long FingerId;
    public float X;
    public float Y;
    public float Pressure;
    public TouchPhase Phase;
    public TouchSource Source;
}

/// <summary>
/// Compact unmanaged per-frame input snapshot referencing side arrays for UTF-8 text and multi-touch contacts.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct InputRecordFrame
{
    public uint FrameIndex;
    public fixed ulong KeysDown[8];
    public float MouseX;
    public float MouseY;
    public float MouseDeltaX;
    public float MouseDeltaY;
    public float MouseWheelY;
    public uint MouseButtonsDown;
    public RecordedGamepadState Gamepad0;
    public RecordedGamepadState Gamepad1;
    public RecordedGamepadState Gamepad2;
    public RecordedGamepadState Gamepad3;
    public byte WindowUnfocused;
    public byte WindowMinimized;
    public byte MouseLocked;
    public byte QuitRequested;
    public int TextStartIndex;
    public byte TextLength;
    public byte TouchCount;
    public ushort Pad0;
    public int TouchStartIndex;
}

/// <summary>
/// Unmanaged native-memory gameplay input recorder (0 GC per recorded frame, 0 native leaks on Dispose).
/// Operates directly on <see cref="InputState"/> without modifying <c>InputState.cs</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct InputRecorder
{
    public NativeList<InputRecordFrame> Frames;
    public NativeList<byte> TextBytes;
    public NativeList<RecordedTouchPoint> Touches;
    public uint FixedTickHz;
    public ulong Seed;
    public byte Initialized;

    public readonly int FrameCount => Frames.Count;
    public readonly bool IsValid => Initialized != 0 && Frames.IsValid;

    public static InputRecorder Create(int initialFrameCapacity = 1024, uint fixedTickHz = 60u, ulong seed = 0UL)
    {
        int cap = Math.Max(16, initialFrameCapacity);
        return new InputRecorder
        {
            Frames = NativeList<InputRecordFrame>.CreateGrowable(cap),
            TextBytes = NativeList<byte>.CreateGrowable(256),
            Touches = NativeList<RecordedTouchPoint>.CreateGrowable(64),
            FixedTickHz = fixedTickHz > 0u ? fixedTickHz : 60u,
            Seed = seed,
            Initialized = 1,
        };
    }

    public void Clear()
    {
        if (Initialized == 0)
        {
            return;
        }

        Frames.Clear();
        TextBytes.Clear();
        Touches.Clear();
    }

    public void Dispose()
    {
        if (Initialized == 0)
        {
            return;
        }

        Frames.Dispose();
        TextBytes.Dispose();
        Touches.Dispose();
        Initialized = 0;
    }
}

/// <summary>
/// Unmanaged native-memory deterministic input replayer (0 GC per replayed frame, 0 native leaks on Dispose).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct InputReplayer
{
    public NativeList<InputRecordFrame> Frames;
    public NativeList<byte> TextBytes;
    public NativeList<RecordedTouchPoint> Touches;
    public uint FixedTickHz;
    public ulong Seed;
    public int Cursor;
    public byte Initialized;

    public readonly int FrameCount => Frames.Count;
    public readonly bool IsValid => Initialized != 0 && Frames.IsValid;
    public readonly bool IsFinished => Initialized == 0 || Cursor >= Frames.Count;

    public void Dispose()
    {
        if (Initialized == 0)
        {
            return;
        }

        Frames.Dispose();
        TextBytes.Dispose();
        Touches.Dispose();
        Cursor = 0;
        Initialized = 0;
    }
}

/// <summary>
/// Zero-OOP, zero-GC hot-path gameplay input recording and deterministic replay system.
/// Captures keyboard, mouse, mouse delta/wheel, UTF-8 text input, window focus/lock flags,
/// all 4 gamepads, and all 32 multi-touch contacts into compact CRC32-verified <c>.brec</c> files.
/// </summary>
public static unsafe class InputReplaySystem
{
    private const int MaxRecordedFrames = 10_000_000;
    private const int MaxUncompressedBytes = 256 * 1024 * 1024;
    private static long s_tempWriteSeq;

    /// <summary>
    /// Appends the current frame's <see cref="InputState"/> into <paramref name="recorder"/> (0 GC allocations).
    /// </summary>
    public static void RecordFrame(ref InputRecorder recorder, in InputState input)
    {
        if (recorder.Initialized == 0 || !recorder.Frames.IsValid)
        {
            return;
        }

        int textStart = recorder.TextBytes.Count;
        byte textLen = input.TextInputLength <= InputState.MaxTextInputBytes
            ? input.TextInputLength
            : (byte)InputState.MaxTextInputBytes;
        for (int i = 0; i < textLen; i++)
        {
            recorder.TextBytes.Add(input.TextInputUtf8[i]);
        }

        int touchStart = recorder.Touches.Count;
        int rawTouchCount = Math.Clamp(input.TouchCount, 0, InputState.MaxTouchPoints);
        int savedTouches = 0;
        for (int i = 0; i < rawTouchCount; i++)
        {
            TouchPoint tp = input.GetTouch(i);
            if (tp.Active == 0 || tp.Phase == TouchPhase.None)
            {
                continue;
            }

            recorder.Touches.Add(new RecordedTouchPoint
            {
                TouchDeviceId = tp.TouchDeviceId,
                FingerId = tp.FingerId,
                X = tp.X,
                Y = tp.Y,
                Pressure = tp.Pressure,
                Phase = tp.Phase,
                Source = tp.Source,
            });
            savedTouches++;
        }

        ref InputRecordFrame dst = ref recorder.Frames.AddRef();
        dst.FrameIndex = (uint)(recorder.Frames.Count - 1);
        for (int w = 0; w < 8; w++)
        {
            dst.KeysDown[w] = input.KeysDown[w];
        }

        dst.MouseX = input.MouseX;
        dst.MouseY = input.MouseY;
        dst.MouseDeltaX = input.MouseDeltaX;
        dst.MouseDeltaY = input.MouseDeltaY;
        dst.MouseWheelY = input.MouseWheelY;
        dst.MouseButtonsDown = input.MouseButtonsDown;
        dst.Gamepad0 = PackGamepad(in input.Gamepad0);
        dst.Gamepad1 = PackGamepad(in input.Gamepad1);
        dst.Gamepad2 = PackGamepad(in input.Gamepad2);
        dst.Gamepad3 = PackGamepad(in input.Gamepad3);
        dst.WindowUnfocused = input.WindowUnfocused;
        dst.WindowMinimized = input.WindowMinimized;
        dst.MouseLocked = input.MouseLocked;
        dst.QuitRequested = input.QuitRequested;
        dst.TextStartIndex = textStart;
        dst.TextLength = textLen;
        dst.TouchStartIndex = touchStart;
        dst.TouchCount = (byte)savedTouches;
    }

    /// <summary>
    /// Creates an in-memory <see cref="InputReplayer"/> directly from an <see cref="InputRecorder"/> (deep copy in native memory).
    /// </summary>
    public static InputReplayer CreateReplayerFromRecorder(in InputRecorder recorder)
    {
        if (recorder.Initialized == 0)
        {
            return default;
        }

        int frameCap = Math.Max(4, recorder.Frames.Count);
        int textCap = Math.Max(4, recorder.TextBytes.Count);
        int touchCap = Math.Max(4, recorder.Touches.Count);

        var rep = new InputReplayer
        {
            Frames = NativeList<InputRecordFrame>.CreateGrowable(frameCap),
            TextBytes = NativeList<byte>.CreateGrowable(textCap),
            Touches = NativeList<RecordedTouchPoint>.CreateGrowable(touchCap),
            FixedTickHz = recorder.FixedTickHz,
            Seed = recorder.Seed,
            Cursor = 0,
            Initialized = 1,
        };

        if (recorder.Frames.Count > 0)
        {
            nuint bytes = (nuint)((ulong)recorder.Frames.Count * (ulong)sizeof(InputRecordFrame));
            Buffer.MemoryCopy(recorder.Frames.Data, rep.Frames.Data, bytes, bytes);
            rep.Frames.Count = recorder.Frames.Count;
        }

        if (recorder.TextBytes.Count > 0)
        {
            nuint bytes = (nuint)recorder.TextBytes.Count;
            Buffer.MemoryCopy(recorder.TextBytes.Data, rep.TextBytes.Data, bytes, bytes);
            rep.TextBytes.Count = recorder.TextBytes.Count;
        }

        if (recorder.Touches.Count > 0)
        {
            nuint bytes = (nuint)((ulong)recorder.Touches.Count * (ulong)sizeof(RecordedTouchPoint));
            Buffer.MemoryCopy(recorder.Touches.Data, rep.Touches.Data, bytes, bytes);
            rep.Touches.Count = recorder.Touches.Count;
        }

        return rep;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Reset(ref InputReplayer replayer)
    {
        replayer.Cursor = 0;
    }

    /// <summary>
    /// Advances <paramref name="replayer"/> by one frame and applies the exact recorded state onto
    /// <paramref name="input"/> while preserving press/release/touch edge transitions (0 GC allocations).
    /// Returns <c>false</c> once the recording has completed.
    /// </summary>
    public static bool StepReplay(ref InputReplayer replayer, ref InputState input, bool inputAlreadyBegun = false)
    {
        if (replayer.Initialized == 0 || !replayer.Frames.IsValid || replayer.Cursor >= replayer.Frames.Count)
        {
            return false;
        }

        ref readonly InputRecordFrame f = ref replayer.Frames[replayer.Cursor++];

        if (!inputAlreadyBegun)
        {
            input.BeginFrame();
        }

        for (int w = 0; w < 8; w++)
        {
            input.KeysDown[w] = f.KeysDown[w];
        }

        input.MouseX = f.MouseX;
        input.MouseY = f.MouseY;
        input.MouseDeltaX = f.MouseDeltaX;
        input.MouseDeltaY = f.MouseDeltaY;
        input.MouseWheelY = f.MouseWheelY;
        input.MouseButtonsDown = f.MouseButtonsDown;
        input.WindowUnfocused = f.WindowUnfocused;
        input.WindowMinimized = f.WindowMinimized;
        input.MouseLocked = f.MouseLocked;
        input.QuitRequested = f.QuitRequested;

        ApplyGamepad(ref input.Gamepad0, in f.Gamepad0);
        ApplyGamepad(ref input.Gamepad1, in f.Gamepad1);
        ApplyGamepad(ref input.Gamepad2, in f.Gamepad2);
        ApplyGamepad(ref input.Gamepad3, in f.Gamepad3);
        input.ConnectedGamepadCount = (byte)(input.Gamepad0.Connected + input.Gamepad1.Connected + input.Gamepad2.Connected + input.Gamepad3.Connected);

        input.ClearTextInput();
        byte textLen = f.TextLength;
        if (textLen > 0 && f.TextStartIndex >= 0 && f.TextStartIndex + textLen <= replayer.TextBytes.Count)
        {
            input.AppendTextInputUtf8(new ReadOnlySpan<byte>(replayer.TextBytes.Data + f.TextStartIndex, textLen));
        }

        ApplyRecordedTouches(ref input, in replayer, f.TouchStartIndex, f.TouchCount);
        return true;
    }

    /// <summary>
    /// Serializes <paramref name="recorder"/> into a CRC32-verified, optionally LZ4-compressed <c>.brec</c> file atomically.
    /// </summary>
    public static bool SaveToFile(in InputRecorder recorder, string filePath, bool compress = true)
    {
        if (recorder.Initialized == 0 || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        long payloadCap64 = ComputeMaxPayloadBytes(in recorder);
        if (payloadCap64 <= 0L || payloadCap64 > MaxUncompressedBytes)
        {
            return false;
        }

        nuint rawAlloc = (nuint)payloadCap64;
        byte* rawPtr = (byte*)NativeMemoryTracker.AlignedAlloc(rawAlloc, 64);
        try
        {
            NetWriter writer = NetWriter.Create(rawPtr, (int)payloadCap64);
            SerializePayload(in recorder, ref writer);
            if (writer.HasOverflow)
            {
                return false;
            }

            ReadOnlySpan<byte> payload = writer.WrittenSpan();
            uint crc = NetHash.Crc32(payload);

            PackCompressionMode compMode = (compress && payload.Length >= 64)
                ? PackCompressionMode.Lz4
                : PackCompressionMode.None;

            byte[]? compManaged = null;
            int outPayloadLen = payload.Length;
            if (compMode == PackCompressionMode.Lz4)
            {
                byte[] candidate = PackCompressionSystem.Compress(payload, PackCompressionMode.Lz4);
                if (candidate.Length > 0 && candidate.Length < payload.Length)
                {
                    compManaged = candidate;
                    outPayloadLen = candidate.Length;
                }
                else
                {
                    compMode = PackCompressionMode.None;
                }
            }

            var hdr = new InputRecordingHeader
            {
                Magic = InputRecordingHeader.MagicValue,
                FormatVersion = InputRecordingHeader.CurrentFormatVersion,
                Reserved = 0,
                FixedTickHz = recorder.FixedTickHz,
                Flags = compMode == PackCompressionMode.Lz4 ? InputRecordingHeader.FlagLz4Compressed : 0u,
                Seed = recorder.Seed,
                FrameCount = recorder.Frames.Count,
                UncompressedBytes = payload.Length,
                CompressedBytes = outPayloadLen,
                PayloadCrc32 = crc,
            };

            string fullPath = Path.GetFullPath(filePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            long seq = Interlocked.Increment(ref s_tempWriteSeq);
            string tmpPath = $"{fullPath}.tmp.{Environment.ProcessId}.{seq}";
            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    fs.Write(new ReadOnlySpan<byte>(&hdr, sizeof(InputRecordingHeader)));
                    if (outPayloadLen > 0)
                    {
                        if (compManaged != null)
                        {
                            fs.Write(compManaged, 0, outPayloadLen);
                        }
                        else
                        {
                            fs.Write(new ReadOnlySpan<byte>(rawPtr, outPayloadLen));
                        }
                    }

                    fs.Flush();
                }

                File.Move(tmpPath, fullPath, overwrite: true);
                return true;
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                    // Ignore temp cleanup failure
                }

                return false;
            }
        }
        finally
        {
            NativeMemoryTracker.AlignedFree(rawPtr, rawAlloc);
        }
    }

    /// <summary>
    /// Loads and validates a <c>.brec</c> recording file into a native <see cref="InputReplayer"/> (0 leaks on error).
    /// </summary>
    public static bool LoadFromFile(string filePath, out InputReplayer replayer, out string error)
    {
        replayer = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = $"Input recording file not found: '{filePath}'.";
            return false;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int hdrSize = sizeof(InputRecordingHeader);
            if (fs.Length < hdrSize)
            {
                error = "Input recording file is shorter than BREC header.";
                return false;
            }

            InputRecordingHeader hdr = default;
            if (ReadExact(fs, new Span<byte>(&hdr, hdrSize)) != hdrSize)
            {
                error = "Failed reading BREC header.";
                return false;
            }

            if (hdr.Magic != InputRecordingHeader.MagicValue)
            {
                error = "Invalid BREC magic header.";
                return false;
            }

            if (hdr.FormatVersion != InputRecordingHeader.CurrentFormatVersion)
            {
                error = $"Unsupported BREC format version {hdr.FormatVersion}.";
                return false;
            }

            if ((hdr.Flags & ~InputRecordingHeader.FlagLz4Compressed) != 0u)
            {
                error = $"Unsupported BREC header flags 0x{hdr.Flags:X8}.";
                return false;
            }

            const long MinBytesPerSerializedFrame = 33L;
            if (hdr.FrameCount < 0 || hdr.FrameCount > MaxRecordedFrames ||
                hdr.UncompressedBytes < 0 || hdr.UncompressedBytes > MaxUncompressedBytes ||
                (long)hdr.FrameCount * MinBytesPerSerializedFrame > hdr.UncompressedBytes ||
                hdr.CompressedBytes < 0 || fs.Length - hdrSize != hdr.CompressedBytes)
            {
                error = "BREC header frame count or payload size is invalid.";
                return false;
            }

            bool isLz4 = (hdr.Flags & InputRecordingHeader.FlagLz4Compressed) != 0u;
            nuint rawAlloc = (nuint)Math.Max(1, hdr.UncompressedBytes);
            byte* rawPtr = (byte*)NativeMemoryTracker.AlignedAlloc(rawAlloc, 64);

            try
            {
                if (hdr.UncompressedBytes > 0)
                {
                    if (!isLz4)
                    {
                        if (hdr.CompressedBytes != hdr.UncompressedBytes ||
                            ReadExact(fs, new Span<byte>(rawPtr, hdr.UncompressedBytes)) != hdr.UncompressedBytes)
                        {
                            error = "Truncated uncompressed BREC payload.";
                            return false;
                        }
                    }
                    else
                    {
                        nuint compAlloc = (nuint)Math.Max(1, hdr.CompressedBytes);
                        byte* compPtr = (byte*)NativeMemoryTracker.AlignedAlloc(compAlloc, 64);
                        try
                        {
                            if (hdr.CompressedBytes == 0 ||
                                ReadExact(fs, new Span<byte>(compPtr, hdr.CompressedBytes)) != hdr.CompressedBytes)
                            {
                                error = "Truncated compressed BREC payload.";
                                return false;
                            }

                            int decoded = PackCompressionSystem.Decompress(
                                new ReadOnlySpan<byte>(compPtr, hdr.CompressedBytes),
                                PackCompressionMode.Lz4,
                                new Span<byte>(rawPtr, hdr.UncompressedBytes));
                            if (decoded != hdr.UncompressedBytes)
                            {
                                error = "BREC LZ4 decompression size mismatch.";
                                return false;
                            }
                        }
                        finally
                        {
                            NativeMemoryTracker.AlignedFree(compPtr, compAlloc);
                        }
                    }
                }

                ReadOnlySpan<byte> payload = hdr.UncompressedBytes > 0
                    ? new ReadOnlySpan<byte>(rawPtr, hdr.UncompressedBytes)
                    : ReadOnlySpan<byte>.Empty;

                uint actualCrc = NetHash.Crc32(payload);
                if (actualCrc != hdr.PayloadCrc32)
                {
                    error = $"BREC CRC32 checksum mismatch (expected 0x{hdr.PayloadCrc32:X8}, got 0x{actualCrc:X8}).";
                    return false;
                }

                InputReplayer rep = default;
                try
                {
                    rep.Frames = NativeList<InputRecordFrame>.CreateGrowable(Math.Max(4, hdr.FrameCount));
                    rep.TextBytes = NativeList<byte>.CreateGrowable(64);
                    rep.Touches = NativeList<RecordedTouchPoint>.CreateGrowable(32);
                    rep.FixedTickHz = hdr.FixedTickHz > 0u ? hdr.FixedTickHz : 60u;
                    rep.Seed = hdr.Seed;
                    rep.Cursor = 0;
                    rep.Initialized = 1;

                    NetReader reader = NetReader.Create(rawPtr, hdr.UncompressedBytes);
                    if (!DeserializePayload(ref reader, hdr.FrameCount, ref rep))
                    {
                        rep.Dispose();
                        error = "Malformed or truncated BREC frame payload.";
                        return false;
                    }

                    replayer = rep;
                    return true;
                }
                catch
                {
                    rep.Frames.Dispose();
                    rep.TextBytes.Dispose();
                    rep.Touches.Dispose();
                    throw;
                }
            }
            finally
            {
                NativeMemoryTracker.AlignedFree(rawPtr, rawAlloc);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            replayer.Dispose();
            return false;
        }
    }

    /// <summary>
    /// Computes a deterministic 64-bit FNV-1a hash of an <see cref="InputState"/> snapshot (0 GC, useful for replay verification).
    /// </summary>
    public static ulong ComputeInputHash(in InputState input)
    {
        ulong h = 14695981039346656037UL;
        for (int w = 0; w < 8; w++)
        {
            h = MixU64(h, input.KeysDown[w]);
            h = MixU64(h, input.KeysPrev[w]);
        }

        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(input.MouseX));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(input.MouseY));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(input.MouseDeltaX));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(input.MouseDeltaY));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(input.MouseWheelY));
        h = MixU32(h, input.MouseButtonsDown);
        h = MixU32(h, input.MouseButtonsPrev);
        h = MixGamepad(h, in input.Gamepad0);
        h = MixGamepad(h, in input.Gamepad1);
        h = MixGamepad(h, in input.Gamepad2);
        h = MixGamepad(h, in input.Gamepad3);
        h = MixU32(h, (uint)(input.WindowUnfocused | (input.WindowMinimized << 8) | (input.MouseLocked << 16) | (input.QuitRequested << 24)));
        h = MixU32(h, input.TextInputLength);
        for (int i = 0; i < input.TextInputLength && i < InputState.MaxTextInputBytes; i++)
        {
            h = (h ^ input.TextInputUtf8[i]) * 1099511628211UL;
        }

        int tc = Math.Clamp(input.TouchCount, 0, InputState.MaxTouchPoints);
        h = MixU32(h, (uint)tc);
        for (int i = 0; i < tc; i++)
        {
            TouchPoint tp = input.GetTouch(i);
            h = MixU64(h, (ulong)tp.TouchDeviceId);
            h = MixU64(h, (ulong)tp.FingerId);
            h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(tp.X));
            h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(tp.Y));
            h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(tp.Pressure));
            h = MixU32(h, (uint)((byte)tp.Phase | ((byte)tp.Source << 8) | (tp.Active << 16)));
        }

        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static RecordedGamepadState PackGamepad(in GamepadState src) => new RecordedGamepadState
    {
        InstanceId = src.InstanceId,
        ButtonsDown = src.ButtonsDown,
        LeftX = src.LeftX,
        LeftY = src.LeftY,
        RightX = src.RightX,
        RightY = src.RightY,
        LeftTrigger = src.LeftTrigger,
        RightTrigger = src.RightTrigger,
        Connected = src.Connected,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyGamepad(ref GamepadState dst, in RecordedGamepadState src)
    {
        if (src.Connected == 0)
        {
            dst.Clear();
            return;
        }

        if (dst.Connected == 0 || dst.InstanceId != src.InstanceId)
        {
            dst.ButtonsPrev = 0u;
        }

        dst.Connected = src.Connected;
        dst.InstanceId = src.InstanceId;
        dst.ButtonsDown = src.ButtonsDown;
        dst.LeftX = src.LeftX;
        dst.LeftY = src.LeftY;
        dst.RightX = src.RightX;
        dst.RightY = src.RightY;
        dst.LeftTrigger = src.LeftTrigger;
        dst.RightTrigger = src.RightTrigger;
    }

    private static void ApplyRecordedTouches(ref InputState input, in InputReplayer rep, int start, byte count)
    {
        if (count == 0)
        {
            if (input.TouchCount > 0)
            {
                input.ClearTouches();
            }

            return;
        }

        if (start < 0 || start + count > rep.Touches.Count)
        {
            return;
        }

        // Compact out any previously held touch that is no longer present in this recorded frame
        int curCount = Math.Clamp(input.TouchCount, 0, InputState.MaxTouchPoints);
        int writeIdx = 0;
        for (int i = 0; i < curCount; i++)
        {
            TouchPoint existing = input.GetTouch(i);
            bool stillPresent = false;
            if (existing.Active != 0)
            {
                for (int j = 0; j < count; j++)
                {
                    ref readonly RecordedTouchPoint rt = ref rep.Touches[start + j];
                    if (rt.TouchDeviceId == existing.TouchDeviceId && rt.FingerId == existing.FingerId)
                    {
                        stillPresent = true;
                        break;
                    }
                }
            }

            if (stillPresent)
            {
                if (writeIdx != i)
                {
                    input.Touches[writeIdx] = existing;
                }

                writeIdx++;
            }
        }

        for (int i = writeIdx; i < curCount; i++)
        {
            input.Touches[i] = default;
        }

        input.TouchCount = writeIdx;

        for (int j = 0; j < count; j++)
        {
            ref readonly RecordedTouchPoint rt = ref rep.Touches[start + j];
            if (rt.Phase == TouchPhase.Ended || rt.Phase == TouchPhase.Cancelled)
            {
                if (!input.EndTouch(rt.TouchDeviceId, rt.FingerId, rt.X, rt.Y, cancelled: rt.Phase == TouchPhase.Cancelled))
                {
                    // Touch began and ended on the same frame or wasn't present yet
                    input.UpsertTouch(rt.TouchDeviceId, rt.FingerId, rt.X, rt.Y, rt.Pressure, rt.Source);
                    input.EndTouch(rt.TouchDeviceId, rt.FingerId, rt.X, rt.Y, cancelled: rt.Phase == TouchPhase.Cancelled);
                }
            }
            else if (rt.Phase == TouchPhase.Began)
            {
                int countNow = Math.Clamp(input.TouchCount, 0, InputState.MaxTouchPoints);
                bool replaced = false;
                for (int k = 0; k < countNow; k++)
                {
                    ref TouchPoint slot = ref input.Touches[k];
                    if (slot.Active != 0 && slot.TouchDeviceId == rt.TouchDeviceId && slot.FingerId == rt.FingerId)
                    {
                        slot.X = rt.X;
                        slot.Y = rt.Y;
                        slot.PrevX = rt.X;
                        slot.PrevY = rt.Y;
                        slot.DeltaX = 0f;
                        slot.DeltaY = 0f;
                        slot.Pressure = rt.Pressure;
                        slot.Phase = TouchPhase.Began;
                        slot.Source = rt.Source;
                        slot.Active = 1;
                        replaced = true;
                        break;
                    }
                }

                if (!replaced)
                {
                    input.UpsertTouch(rt.TouchDeviceId, rt.FingerId, rt.X, rt.Y, rt.Pressure, rt.Source);
                }
            }
            else if (rt.Phase == TouchPhase.Stationary && input.TryGetTouch(rt.TouchDeviceId, rt.FingerId, out TouchPoint existing) && existing.IsDown)
            {
                // Keep Stationary phase established by input.BeginFrame(), syncing pressure if changed
                int countNow = Math.Clamp(input.TouchCount, 0, InputState.MaxTouchPoints);
                for (int k = 0; k < countNow; k++)
                {
                    ref TouchPoint slot = ref input.Touches[k];
                    if (slot.Active != 0 && slot.TouchDeviceId == rt.TouchDeviceId && slot.FingerId == rt.FingerId)
                    {
                        slot.Pressure = rt.Pressure;
                        break;
                    }
                }
            }
            else
            {
                input.UpsertTouch(rt.TouchDeviceId, rt.FingerId, rt.X, rt.Y, rt.Pressure, rt.Source);
            }
        }
    }

    private static long ComputeMaxPayloadBytes(in InputRecorder rec)
    {
        // Per frame worst-case: 100B base + 4 * 32B gamepads + 65B text + 32 * 30B touches
        long perFrameBase = 104L + 4L * 32L;
        long baseBytes = (long)rec.Frames.Count * perFrameBase;
        long textBytes = rec.TextBytes.Count;
        long touchBytes = (long)rec.Touches.Count * 32L;
        return Math.Max(64L, baseBytes + textBytes + touchBytes + 64L);
    }

    private static void SerializePayload(in InputRecorder rec, ref NetWriter writer)
    {
        for (int i = 0; i < rec.Frames.Count; i++)
        {
            ref readonly InputRecordFrame f = ref rec.Frames[i];
            writer.WriteUInt32(f.FrameIndex);

            byte keyWordMask = 0;
            for (int w = 0; w < 8; w++)
            {
                if (f.KeysDown[w] != 0UL)
                {
                    keyWordMask |= (byte)(1 << w);
                }
            }

            writer.WriteByte(keyWordMask);
            for (int w = 0; w < 8; w++)
            {
                if ((keyWordMask & (1 << w)) != 0)
                {
                    writer.WriteUInt64(f.KeysDown[w]);
                }
            }

            writer.WriteFloat(f.MouseX);
            writer.WriteFloat(f.MouseY);
            writer.WriteFloat(f.MouseDeltaX);
            writer.WriteFloat(f.MouseDeltaY);
            writer.WriteFloat(f.MouseWheelY);
            writer.WriteUInt32(f.MouseButtonsDown);

            byte flags = (byte)(
                (f.WindowUnfocused != 0 ? 1 : 0) |
                (f.WindowMinimized != 0 ? 2 : 0) |
                (f.MouseLocked != 0 ? 4 : 0) |
                (f.QuitRequested != 0 ? 8 : 0));
            writer.WriteByte(flags);

            byte padMask = (byte)(
                (f.Gamepad0.Connected != 0 ? 1 : 0) |
                (f.Gamepad1.Connected != 0 ? 2 : 0) |
                (f.Gamepad2.Connected != 0 ? 4 : 0) |
                (f.Gamepad3.Connected != 0 ? 8 : 0));
            writer.WriteByte(padMask);
            if ((padMask & 1) != 0)
            {
                WriteGamepad(ref writer, in f.Gamepad0);
            }

            if ((padMask & 2) != 0)
            {
                WriteGamepad(ref writer, in f.Gamepad1);
            }

            if ((padMask & 4) != 0)
            {
                WriteGamepad(ref writer, in f.Gamepad2);
            }

            if ((padMask & 8) != 0)
            {
                WriteGamepad(ref writer, in f.Gamepad3);
            }

            writer.WriteByte(f.TextLength);
            if (f.TextLength > 0 && f.TextStartIndex >= 0 && f.TextStartIndex + f.TextLength <= rec.TextBytes.Count)
            {
                writer.WriteBytesRaw(new ReadOnlySpan<byte>(rec.TextBytes.Data + f.TextStartIndex, f.TextLength));
            }

            writer.WriteByte(f.TouchCount);
            if (f.TouchCount > 0 && f.TouchStartIndex >= 0 && f.TouchStartIndex + f.TouchCount <= rec.Touches.Count)
            {
                for (int t = 0; t < f.TouchCount; t++)
                {
                    ref readonly RecordedTouchPoint tp = ref rec.Touches[f.TouchStartIndex + t];
                    writer.WriteInt64(tp.TouchDeviceId);
                    writer.WriteInt64(tp.FingerId);
                    writer.WriteFloat(tp.X);
                    writer.WriteFloat(tp.Y);
                    writer.WriteFloat(tp.Pressure);
                    writer.WriteByte((byte)tp.Phase);
                    writer.WriteByte((byte)tp.Source);
                }
            }
        }
    }

    private static bool DeserializePayload(ref NetReader reader, int frameCount, ref InputReplayer rep)
    {
        for (int i = 0; i < frameCount; i++)
        {
            ref InputRecordFrame f = ref rep.Frames.AddRef();
            f.FrameIndex = reader.ReadUInt32();

            byte keyWordMask = reader.ReadByte();
            for (int w = 0; w < 8; w++)
            {
                if ((keyWordMask & (1 << w)) != 0)
                {
                    f.KeysDown[w] = reader.ReadUInt64();
                }
            }

            f.MouseX = reader.ReadFloat();
            f.MouseY = reader.ReadFloat();
            f.MouseDeltaX = reader.ReadFloat();
            f.MouseDeltaY = reader.ReadFloat();
            f.MouseWheelY = reader.ReadFloat();
            f.MouseButtonsDown = reader.ReadUInt32();

            byte flags = reader.ReadByte();
            f.WindowUnfocused = (byte)((flags & 1) != 0 ? 1 : 0);
            f.WindowMinimized = (byte)((flags & 2) != 0 ? 1 : 0);
            f.MouseLocked = (byte)((flags & 4) != 0 ? 1 : 0);
            f.QuitRequested = (byte)((flags & 8) != 0 ? 1 : 0);

            byte padMask = reader.ReadByte();
            if ((padMask & 1) != 0)
            {
                f.Gamepad0 = ReadGamepad(ref reader);
            }

            if ((padMask & 2) != 0)
            {
                f.Gamepad1 = ReadGamepad(ref reader);
            }

            if ((padMask & 4) != 0)
            {
                f.Gamepad2 = ReadGamepad(ref reader);
            }

            if ((padMask & 8) != 0)
            {
                f.Gamepad3 = ReadGamepad(ref reader);
            }

            byte textLen = reader.ReadByte();
            if (reader.HasOverflow || textLen > InputState.MaxTextInputBytes)
            {
                return false;
            }

            f.TextStartIndex = rep.TextBytes.Count;
            f.TextLength = textLen;
            if (textLen > 0)
            {
                ReadOnlySpan<byte> textSpan = reader.ReadBytesRaw(textLen);
                if (reader.HasOverflow || textSpan.Length != textLen)
                {
                    return false;
                }

                for (int b = 0; b < textLen; b++)
                {
                    rep.TextBytes.Add(textSpan[b]);
                }
            }

            byte touchCount = reader.ReadByte();
            if (reader.HasOverflow || touchCount > InputState.MaxTouchPoints)
            {
                return false;
            }

            f.TouchStartIndex = rep.Touches.Count;
            f.TouchCount = touchCount;
            for (int t = 0; t < touchCount; t++)
            {
                var tp = new RecordedTouchPoint
                {
                    TouchDeviceId = reader.ReadInt64(),
                    FingerId = reader.ReadInt64(),
                    X = reader.ReadFloat(),
                    Y = reader.ReadFloat(),
                    Pressure = reader.ReadFloat(),
                    Phase = (TouchPhase)reader.ReadByte(),
                    Source = (TouchSource)reader.ReadByte(),
                };
                if (reader.HasOverflow)
                {
                    return false;
                }

                rep.Touches.Add(in tp);
            }

            if (reader.HasOverflow)
            {
                return false;
            }
        }

        return reader.Remaining == 0 && !reader.HasOverflow;
    }

    private static void WriteGamepad(ref NetWriter writer, in RecordedGamepadState gp)
    {
        writer.WriteUInt32(gp.InstanceId);
        writer.WriteUInt32(gp.ButtonsDown);
        writer.WriteFloat(gp.LeftX);
        writer.WriteFloat(gp.LeftY);
        writer.WriteFloat(gp.RightX);
        writer.WriteFloat(gp.RightY);
        writer.WriteFloat(gp.LeftTrigger);
        writer.WriteFloat(gp.RightTrigger);
    }

    private static RecordedGamepadState ReadGamepad(ref NetReader reader) => new RecordedGamepadState
    {
        Connected = 1,
        InstanceId = reader.ReadUInt32(),
        ButtonsDown = reader.ReadUInt32(),
        LeftX = reader.ReadFloat(),
        LeftY = reader.ReadFloat(),
        RightX = reader.ReadFloat(),
        RightY = reader.ReadFloat(),
        LeftTrigger = reader.ReadFloat(),
        RightTrigger = reader.ReadFloat(),
    };

    private static int ReadExact(FileStream fs, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = fs.Read(dst.Slice(total));
            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MixU32(ulong h, uint v) => (h ^ v) * 1099511628211UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MixU64(ulong h, ulong v) => (h ^ v) * 1099511628211UL;

    private static ulong MixGamepad(ulong h, in GamepadState gp)
    {
        h = MixU32(h, gp.Connected);
        if (gp.Connected == 0)
        {
            return h;
        }

        h = MixU32(h, gp.ButtonsDown);
        h = MixU32(h, gp.ButtonsPrev);
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(gp.LeftX));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(gp.LeftY));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(gp.RightX));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(gp.RightY));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(gp.LeftTrigger));
        h = MixU32(h, (uint)BitConverter.SingleToInt32Bits(gp.RightTrigger));
        return h;
    }
}
