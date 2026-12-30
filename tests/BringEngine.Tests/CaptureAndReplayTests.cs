using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BringEngine.Assets;
using BringEngine.Assets.Gltf;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Capture;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.World;
using StbImageSharp;

namespace BringEngine.Tests;

public static unsafe class CaptureAndReplayTests
{
    public static void RunAll(bool headlessOnly = false)
    {
        Console.WriteLine("=== Agent Screenshot, Gameplay Input Replay & Video Capture Tests ===");
        Assert.Run("PngEncoder_ValidStructureAndPixelRoundTrip_WithStrideFlipAndValidation", &TestPngEncoderRoundTripAndValidation);
        Assert.Run("ContactSheetSystem_MultiFrameTimestampedGridPng_ZeroLeak", &TestContactSheetGeneration);
        Assert.Run("InputReplaySystem_FullInputRoundTrip_CompressedAndUncompressed_ZeroGc", &TestInputRecordAndReplayRoundTrip);
        Assert.Run("InputReplaySystem_CorruptedCrcAndMalformedFilesRejectedZeroLeak", &TestInputReplayCorruptionRejection);
        Assert.Run("InputReplaySystem_SecurityBoundsStaleTextTouchCompactionAndGamepadEdges_ZeroLeak", &TestInputReplaySecurityAndEdgeCases);
        Assert.Run("AgentCaptureSystem_CliAndEnvVarParsing_PrecedenceAndErrors", &TestCliAndEnvParsing);
        Assert.Run("AgentCaptureSystem_JsonScriptParsing_AllActionsAndErrorHandling", &TestScriptJsonParsing);
        Assert.Run("CaptureSystem_Zone1AsyncLifecycle_ScreenshotsCancelFallbackVideoAndZeroGc", &TestCaptureSystemZone1LifecycleAndZeroGc);
        Assert.Run("CaptureSystem_ErrorPathsSlotRecyclingAndFailingFfmpegCleanup_ZeroLeak", &TestCaptureErrorPathsAndFailingFfmpeg);
        Assert.Run("AgentTestSession_HeadlessEndToEndScriptCaptureAndReplay_ZeroLeak", &TestAgentSessionHeadlessEndToEnd);
        Assert.Run("AgentTestSession_HeadlessVideoCadenceResizeFailedCliExitAndReplayScriptEdges_ZeroLeak", &TestAgentSessionHeadlessCadenceAndEdgeCases);
        if (!headlessOnly)
        {
            Assert.Run("GpuCapture_ReadRenderedFrameNativeAndScaled_AsyncScreenshotAndVideoFallback", &TestGpuReadbackAndCaptureEndToEnd);
        }
    }

    private static string CreateTempTestDir(string suffix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bring_capture_test_{suffix}_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDirSafe(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient file locks during test cleanup
        }
    }

    private static void FillTestPatternRgba(byte* dst, int width, int height, byte seedOffset)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                dst[o + 0] = (byte)((x * 7 + seedOffset) & 0xFF);
                dst[o + 1] = (byte)((y * 11 + seedOffset * 3) & 0xFF);
                dst[o + 2] = (byte)(((x ^ y) * 5 + seedOffset * 5) & 0xFF);
                dst[o + 3] = (byte)(200 + ((x + y) % 56));
            }
        }
    }

    private static void TestPngEncoderRoundTripAndValidation()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("png");
        try
        {
            // 1. Odd dimensions (13x7) with full RGBA including non-opaque alpha
            const int W = 13;
            const int H = 7;
            byte[] src = new byte[W * H * 4];
            fixed (byte* p = src)
            {
                FillTestPatternRgba(p, W, H, 19);
            }

            byte[] png = PngEncoder.EncodeRgba(src, W, H);
            Assert.True(png.Length > 45, $"Encoded PNG should be >45 bytes, got {png.Length}");
            Assert.True(PngEncoder.TryReadPngHeader(png, out int hw, out int hh, out byte bitDepth, out byte colorType), "PNG header & IHDR CRC32 valid");
            Assert.Equal(W, hw, "PNG header width");
            Assert.Equal(H, hh, "PNG header height");
            Assert.Equal((byte)8, bitDepth, "PNG bit depth 8");
            Assert.Equal((byte)6, colorType, "PNG color type 6 (RGBA)");

            // Verify exact IEND trailer (0 length + "IEND" + standard CRC 0xAE426082)
            ReadOnlySpan<byte> tail = png.AsSpan(png.Length - 12, 12);
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(tail.Slice(0, 4)), "IEND length == 0");
            Assert.True(tail[4] == (byte)'I' && tail[5] == (byte)'E' && tail[6] == (byte)'N' && tail[7] == (byte)'D', "IEND chunk type");
            Assert.Equal(0xAE426082u, BinaryPrimitives.ReadUInt32BigEndian(tail.Slice(8, 4)), "IEND standard CRC32");

            // Decode with independent StbImageSharp decoder and assert bit-exact RGBA pixel match
            ImageResult decoded = ImageResult.FromMemory(png, ColorComponents.RedGreenBlueAlpha);
            Assert.Equal(W, decoded.Width, "Decoded width");
            Assert.Equal(H, decoded.Height, "Decoded height");
            Assert.Equal(src.Length, decoded.Data.Length, "Decoded RGBA byte length");
            for (int i = 0; i < src.Length; i++)
            {
                Assert.Equal(src[i], decoded.Data[i], $"Pixel byte mismatch at index {i}");
            }

            // 2. Strided + vertically flipped round-trip + atomic file write
            const int Stride = W * 4 + 12;
            byte[] strided = new byte[Stride * H];
            for (int y = 0; y < H; y++)
            {
                Buffer.BlockCopy(src, y * W * 4, strided, y * Stride, W * 4);
            }

            string outFile = Path.Combine(dir, "nested", "flipped.png");
            Assert.True(PngEncoder.WriteRgbaToFile(strided, W, H, outFile, strideBytes: Stride, flipVertical: true), "Atomic PNG file write succeeded");
            Assert.True(File.Exists(outFile), "PNG file exists on disk");

            ImageResult decodedFlip = ImageResult.FromMemory(File.ReadAllBytes(outFile), ColorComponents.RedGreenBlueAlpha);
            for (int y = 0; y < H; y++)
            {
                int srcRow = (H - 1 - y) * W * 4;
                int dstRow = y * W * 4;
                for (int x = 0; x < W * 4; x++)
                {
                    Assert.Equal(src[srcRow + x], decodedFlip.Data[dstRow + x], $"Flipped pixel mismatch at row {y}, colByte {x}");
                }
            }

            // 3. 1x1 edge case & invalid inputs rejected cleanly
            byte[] onePx = { 42, 128, 250, 17 };
            byte[] onePng = PngEncoder.EncodeRgba(onePx, 1, 1);
            ImageResult dec1 = ImageResult.FromMemory(onePng, ColorComponents.RedGreenBlueAlpha);
            Assert.Equal((byte)42, dec1.Data[0], "1x1 R");
            Assert.Equal((byte)128, dec1.Data[1], "1x1 G");
            Assert.Equal((byte)250, dec1.Data[2], "1x1 B");
            Assert.Equal((byte)17, dec1.Data[3], "1x1 A");

            Assert.Equal(0, PngEncoder.EncodeRgba(src, 0, H).Length, "Zero width rejected");
            Assert.Equal(0, PngEncoder.EncodeRgba(src, W, -1).Length, "Negative height rejected");
            Assert.Equal(0, PngEncoder.EncodeRgba(src.AsSpan(0, 10), W, H).Length, "Undersized buffer rejected");
            Assert.Equal(0, PngEncoder.EncodeRgba(src, 70000, 70000).Length, "Overflow dimensions (70000x70000) rejected cleanly");
            Assert.Equal(0, PngEncoder.EncodeRgba(src, 65536, 65536).Length, "Overflow dimensions (65536x65536) rejected cleanly");
            Assert.True(!PngEncoder.TryReadPngHeader(new byte[16], out _, out _, out _, out _), "Short buffer fails PNG header check");

            // 4. RgbaImageOps.ResizeRgba box-filter downscale accuracy (ulong channel accumulators)
            const int BoxSrcW = 8;
            const int BoxSrcH = 8;
            byte[] boxSrc = new byte[BoxSrcW * BoxSrcH * 4];
            byte[] boxDst2x2 = new byte[2 * 2 * 4];
            byte[] boxDst1x1 = new byte[1 * 1 * 4];
            fixed (byte* pSrc = boxSrc)
            fixed (byte* pDst2 = boxDst2x2)
            fixed (byte* pDst1 = boxDst1x1)
            {
                RgbaImageOps.FillRect(pSrc, BoxSrcW, BoxSrcH, 0, 0, 4, 8, 200, 40, 80, 255);
                RgbaImageOps.FillRect(pSrc, BoxSrcW, BoxSrcH, 4, 0, 4, 8, 40, 200, 160, 255);

                RgbaImageOps.ResizeRgba(pSrc, BoxSrcW, BoxSrcH, pDst2, 2, 2);
                for (int y = 0; y < 2; y++)
                {
                    int leftO = (y * 2 + 0) * 4;
                    int rightO = (y * 2 + 1) * 4;
                    Assert.Equal((byte)200, boxDst2x2[leftO + 0], $"2x2 left R row {y}");
                    Assert.Equal((byte)40, boxDst2x2[leftO + 1], $"2x2 left G row {y}");
                    Assert.Equal((byte)80, boxDst2x2[leftO + 2], $"2x2 left B row {y}");
                    Assert.Equal((byte)255, boxDst2x2[leftO + 3], $"2x2 left A row {y}");

                    Assert.Equal((byte)40, boxDst2x2[rightO + 0], $"2x2 right R row {y}");
                    Assert.Equal((byte)200, boxDst2x2[rightO + 1], $"2x2 right G row {y}");
                    Assert.Equal((byte)160, boxDst2x2[rightO + 2], $"2x2 right B row {y}");
                    Assert.Equal((byte)255, boxDst2x2[rightO + 3], $"2x2 right A row {y}");
                }

                RgbaImageOps.ResizeRgba(pSrc, BoxSrcW, BoxSrcH, pDst1, 1, 1);
                Assert.Equal((byte)120, boxDst1x1[0], "1x1 box-average R");
                Assert.Equal((byte)120, boxDst1x1[1], "1x1 box-average G");
                Assert.Equal((byte)120, boxDst1x1[2], "1x1 box-average B");
                Assert.Equal((byte)255, boxDst1x1[3], "1x1 box-average A");
            }
        }
        finally
        {
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after PngEncoder tests");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after PngEncoder tests");
    }

    private static void TestContactSheetGeneration()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("sheet");
        const int FrameW = 64;
        const int FrameH = 36;
        const int FrameCount = 6;
        nuint frameBytes = (nuint)(FrameW * FrameH * 4);
        byte** bufs = stackalloc byte*[FrameCount];
        ContactSheetFrame* frames = stackalloc ContactSheetFrame[FrameCount];

        try
        {
            for (int i = 0; i < FrameCount; i++)
            {
                bufs[i] = (byte*)NativeMemoryTracker.AlignedAlloc(frameBytes, 64);
                RgbaImageOps.FillRect(bufs[i], FrameW, FrameH, 0, 0, FrameW, FrameH, (byte)(40 + i * 35), (byte)(220 - i * 30), (byte)(80 + i * 25), 255);
                frames[i] = new ContactSheetFrame
                {
                    Pixels = bufs[i],
                    Width = FrameW,
                    Height = FrameH,
                    FrameIndex = i * 5,
                    TimestampSeconds = i * 0.25,
                };
            }

            string sheetPath = Path.Combine(dir, "contact_sheet.png");
            Assert.True(
                ContactSheetSystem.WriteContactSheetPng(frames, FrameCount, sheetPath, columns: 3, tileWidth: 96, tileHeight: 54, headerTitle: "TEST SHEET | 6 FRAMES"),
                "ContactSheetSystem wrote PNG");
            Assert.True(File.Exists(sheetPath), "Contact sheet file exists");

            byte[] pngBytes = File.ReadAllBytes(sheetPath);
            Assert.True(PngEncoder.TryReadPngHeader(pngBytes, out int sw, out int sh, out _, out _), "Contact sheet PNG header valid");
            Assert.True(sw >= 3 * 96 && sh >= 2 * 54, $"Contact sheet dimensions sensible ({sw}x{sh})");

            ImageResult dec = ImageResult.FromMemory(pngBytes, ColorComponents.RedGreenBlueAlpha);
            Assert.Equal(sw, dec.Width, "Contact sheet decoded width matches");
            Assert.Equal(sh, dec.Height, "Contact sheet decoded height matches");

            // Invalid input rejected cleanly
            Assert.True(!ContactSheetSystem.WriteContactSheetPng(null, 0, sheetPath), "Null/empty frames rejected");
        }
        finally
        {
            for (int i = 0; i < FrameCount; i++)
            {
                if (bufs[i] != null)
                {
                    NativeMemoryTracker.AlignedFree(bufs[i], frameBytes);
                }
            }

            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after ContactSheet test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after ContactSheet test");
    }

    private static void TestInputRecordAndReplayRoundTrip()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("replay");

        var recorder = InputRecorder.Create(initialFrameCapacity: 128, fixedTickHz: 60u, seed: 987654321UL);
        InputReplayer replayerLz4 = default;
        InputReplayer replayerRaw = default;

        try
        {
            const int FrameCount = 64;
            ulong[] expectedHashes = new ulong[FrameCount];
            InputState live = default;

            // Record rich multi-modal inputs (keyboard, mouse, wheel, text UTF-8, gamepad, multi-touch)
            for (int f = 0; f < FrameCount; f++)
            {
                live.BeginFrame();
                live.SetKey(KeyCode.W, f >= 2 && f < 20);
                live.SetKey(KeyCode.Space, f == 5 || f == 30);
                live.SetKey(KeyCode.LeftShift, f >= 10 && f <= 15);
                live.MouseX = 100f + f * 3.5f;
                live.MouseY = 200f - f * 1.25f;
                live.MouseDeltaX = 3.5f;
                live.MouseDeltaY = -1.25f;
                live.MouseWheelY = f == 12 ? 2f : 0f;
                live.MouseButtonsDown = (f >= 8 && f < 14) ? 1u : 0u;

                if (f == 10)
                {
                    live.AppendTextInput("Hi!你好");
                }

                if (f == 15)
                {
                    live.SetGamepadConnected(0, true, 77u);
                }

                if (f >= 15 && f < 40)
                {
                    live.SetGamepadButton(0, GamepadButton.South, f >= 18 && f < 24);
                    live.SetGamepadAxis(0, GamepadAxis.LeftX, (f - 25) * 0.04f);
                    live.SetGamepadAxis(0, GamepadAxis.RightTrigger, 0.75f);
                }
                else if (f == 40)
                {
                    live.SetGamepadConnected(0, false, 0u);
                }

                if (f == 18)
                {
                    Assert.True(live.IsGamepadButtonPressed(GamepadButton.South, 0), "Live frame 18: Gamepad South pressed edge");
                }
                else if (f == 19)
                {
                    Assert.True(!live.IsGamepadButtonPressed(GamepadButton.South, 0) && live.IsGamepadButtonDown(GamepadButton.South, 0), "Live frame 19: Gamepad South held without re-triggering pressed edge");
                }
                else if (f == 24)
                {
                    Assert.True(live.IsGamepadButtonReleased(GamepadButton.South, 0), "Live frame 24: Gamepad South released edge");
                }

                if (f == 20)
                {
                    live.UpsertTouch(1, 42, 300f, 400f, 0.9f, TouchSource.Synthetic);
                }
                else if (f == 21)
                {
                    live.UpsertTouch(1, 42, 320f, 410f, 0.85f, TouchSource.Synthetic);
                }
                else if (f == 22)
                {
                    // Stationary frame: no UpsertTouch call
                }
                else if (f == 23)
                {
                    live.EndTouch(1, 42, 325f, 412f, cancelled: false);
                }

                InputReplaySystem.RecordFrame(ref recorder, in live);
                expectedHashes[f] = InputReplaySystem.ComputeInputHash(in live);
            }

            Assert.Equal(FrameCount, recorder.FrameCount, "Recorded exact frame count");

            string lz4Path = Path.Combine(dir, "gameplay_lz4.brec");
            string rawPath = Path.Combine(dir, "gameplay_raw.brec");
            Assert.True(InputReplaySystem.SaveToFile(in recorder, lz4Path, compress: true), "Saved LZ4 .brec");
            Assert.True(InputReplaySystem.SaveToFile(in recorder, rawPath, compress: false), "Saved uncompressed .brec");

            Assert.True(InputReplaySystem.LoadFromFile(lz4Path, out replayerLz4, out string err1), $"Loaded LZ4 .brec ({err1})");
            Assert.True(InputReplaySystem.LoadFromFile(rawPath, out replayerRaw, out string err2), $"Loaded raw .brec ({err2})");
            Assert.Equal(987654321UL, replayerLz4.Seed, "Seed round-tripped");
            Assert.Equal(60u, replayerLz4.FixedTickHz, "TickHz round-tripped");
            Assert.Equal(FrameCount, replayerLz4.FrameCount, "Frame count round-tripped");

            // Replay both and verify bit-exact InputState hash + edge queries on EVERY frame
            InputState repState = default;
            Span<char> chars = stackalloc char[32];
            for (int f = 0; f < FrameCount; f++)
            {
                Assert.True(InputReplaySystem.StepReplay(ref replayerLz4, ref repState), $"Replay step {f}");
                ulong actualHash = InputReplaySystem.ComputeInputHash(in repState);
                Assert.Equal(expectedHashes[f], actualHash, $"Bit-exact InputState hash mismatch at frame {f}");

                if (f == 2)
                {
                    Assert.True(repState.IsKeyPressed(KeyCode.W), "Frame 2: W pressed edge");
                }

                if (f == 18)
                {
                    Assert.True(repState.IsGamepadButtonPressed(GamepadButton.South, 0), "Frame 18: Gamepad South pressed edge");
                }

                if (f == 19)
                {
                    Assert.True(!repState.IsGamepadButtonPressed(GamepadButton.South, 0) && repState.IsGamepadButtonDown(GamepadButton.South, 0), "Frame 19: Gamepad South held without re-triggering pressed edge");
                }

                if (f == 20)
                {
                    Assert.True(repState.IsKeyReleased(KeyCode.W), "Frame 20: W released edge");
                    Assert.True(repState.TryGetTouch(1, 42, out TouchPoint tp) && tp.Phase == TouchPhase.Began, "Frame 20: touch began");
                }

                if (f == 21)
                {
                    Assert.True(repState.TryGetTouch(1, 42, out TouchPoint tp) && tp.Phase == TouchPhase.Moved, "Frame 21: touch moved");
                }

                if (f == 22)
                {
                    Assert.True(repState.TryGetTouch(1, 42, out TouchPoint tp) && tp.Phase == TouchPhase.Stationary, "Frame 22: touch stationary");
                }

                if (f == 23)
                {
                    Assert.True(repState.TryGetTouch(1, 42, out TouchPoint tp) && tp.Phase == TouchPhase.Ended, "Frame 23: touch ended");
                }

                if (f == 24)
                {
                    Assert.True(repState.IsGamepadButtonReleased(GamepadButton.South, 0), "Frame 24: Gamepad South released edge");
                }

                if (f == 10)
                {
                    int written = repState.CopyTextInputChars(chars);
                    Assert.True(chars.Slice(0, written).SequenceEqual("Hi!你好"), "Frame 10: UTF-8 text input round-tripped");
                }
            }

            Assert.True(!InputReplaySystem.StepReplay(ref replayerLz4, ref repState), "Replay terminates cleanly at EOF");

            // Zero-GC verification for hot RecordFrame & StepReplay loops
            var hotRec = InputRecorder.Create(initialFrameCapacity: 256);
            try
            {
                InputState hotIn = default;
                hotIn.SetKey(KeyCode.D, true);
                InputReplaySystem.RecordFrame(ref hotRec, in hotIn); // warmup
                InputReplaySystem.Reset(ref replayerRaw);
                InputReplaySystem.StepReplay(ref replayerRaw, ref hotIn); // warmup
                InputReplaySystem.Reset(ref replayerRaw);

                long gcBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < FrameCount; i++)
                {
                    InputReplaySystem.StepReplay(ref replayerRaw, ref hotIn);
                    InputReplaySystem.RecordFrame(ref hotRec, in hotIn);
                }
                long gcAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(0L, gcAfter - gcBefore, "RecordFrame + StepReplay hot loop allocates 0 GC bytes");
            }
            finally
            {
                hotRec.Dispose();
            }
        }
        finally
        {
            replayerLz4.Dispose();
            replayerRaw.Dispose();
            recorder.Dispose();
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after InputReplay round-trip");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after InputReplay round-trip");
    }

    private static void TestInputReplayCorruptionRejection()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("replay_bad");
        var rec = InputRecorder.Create(16);
        try
        {
            InputState inp = default;
            inp.SetKey(KeyCode.A, true);
            InputReplaySystem.RecordFrame(ref rec, in inp);

            string validPath = Path.Combine(dir, "valid.brec");
            Assert.True(InputReplaySystem.SaveToFile(in rec, validPath, compress: false), "Saved valid file");

            byte[] bytes = File.ReadAllBytes(validPath);
            // Flip payload byte -> CRC32 mismatch
            bytes[bytes.Length - 1] ^= 0xFF;
            string badCrcPath = Path.Combine(dir, "bad_crc.brec");
            File.WriteAllBytes(badCrcPath, bytes);
            Assert.True(!InputReplaySystem.LoadFromFile(badCrcPath, out InputReplayer r1, out string e1), "Corrupted CRC rejected");
            Assert.True(e1.Contains("CRC32"), $"Expected CRC32 error message, got '{e1}'");
            r1.Dispose();

            // Bad magic
            byte[] badMagic = File.ReadAllBytes(validPath);
            badMagic[0] = (byte)'X';
            string badMagicPath = Path.Combine(dir, "bad_magic.brec");
            File.WriteAllBytes(badMagicPath, badMagic);
            Assert.True(!InputReplaySystem.LoadFromFile(badMagicPath, out InputReplayer r2, out _), "Invalid magic rejected");
            r2.Dispose();

            // Truncated header
            string truncPath = Path.Combine(dir, "trunc.brec");
            File.WriteAllBytes(truncPath, new byte[8]);
            Assert.True(!InputReplaySystem.LoadFromFile(truncPath, out InputReplayer r3, out _), "Truncated file rejected");
            r3.Dispose();
        }
        finally
        {
            rec.Dispose();
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after corrupted .brec rejections");
    }

    private static void TestCliAndEnvParsing()
    {
        string[] envNames =
        {
            AgentCaptureEnvVars.Script,
            AgentCaptureEnvVars.Screenshot,
            AgentCaptureEnvVars.ScreenshotFrame,
            AgentCaptureEnvVars.Video,
            AgentCaptureEnvVars.Seconds,
            AgentCaptureEnvVars.Fps,
            AgentCaptureEnvVars.Width,
            AgentCaptureEnvVars.Height,
            AgentCaptureEnvVars.Offscreen,
            AgentCaptureEnvVars.OutputDir,
            AgentCaptureEnvVars.RecordInput,
            AgentCaptureEnvVars.ReplayInput,
            AgentCaptureEnvVars.ExitAfterFrames,
            AgentCaptureEnvVars.Deterministic,
        };
        string?[] saved = new string?[envNames.Length];
        for (int i = 0; i < envNames.Length; i++)
        {
            saved[i] = Environment.GetEnvironmentVariable(envNames[i]);
            Environment.SetEnvironmentVariable(envNames[i], null);
        }

        try
        {
            // 1. Env var parsing
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Screenshot, "env_shot.png");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.ScreenshotFrame, "45");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Video, "env_clip.mp4");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Seconds, "4.5");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Fps, "24");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Width, "800");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Height, "450");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Offscreen, "1");
            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.ExitAfterFrames, "200");

            Assert.True(AgentCaptureSystem.ParseArgsAndEnv(Array.Empty<string>(), out AgentCaptureConfig envCfg, out _), "Env config parsed");
            Assert.True(envCfg.IsAnyCaptureFeatureActive, "Env capture active");
            Assert.Equal("env_shot.png", envCfg.ScreenshotPath.ToString(), "Env screenshot path");
            Assert.Equal(45, envCfg.ScreenshotFrame, "Env screenshot frame");
            Assert.Equal("env_clip.mp4", envCfg.VideoPath.ToString(), "Env video path");
            Assert.Near(4.5f, envCfg.RecordSeconds, 1e-4f, "Env record seconds");
            Assert.Equal(24, envCfg.RecordFps, "Env record fps");
            Assert.Equal(800u, envCfg.CaptureWidth, "Env width");
            Assert.Equal(450u, envCfg.CaptureHeight, "Env height");
            Assert.Equal((byte)1, envCfg.CaptureOffscreen, "Env offscreen");
            Assert.Equal(200, envCfg.ExitAfterFrames, "Env exit frames");

            // 2. CLI overrides env vars (including both --flag value and --flag=value syntax)
            string[] cliArgs =
            {
                "--agent-test", "playtest.json",
                "--screenshot=cli_shot.png",
                "--screenshot-frame", "12",
                "--record-video", "cli_vid.webm",
                "--record-seconds=2.0",
                "--record-fps", "60",
                "--record-input", "run.brec",
                "--replay-input=in.brec",
                "--exit-after-frames", "150",
                "--capture-out", "out_dir",
            };
            Assert.True(AgentCaptureSystem.ParseArgsAndEnv(cliArgs, out AgentCaptureConfig cliCfg, out _), "CLI config parsed");
            Assert.Equal("playtest.json", cliCfg.ScriptPath.ToString(), "CLI script");
            Assert.Equal("cli_shot.png", cliCfg.ScreenshotPath.ToString(), "CLI overrides env screenshot");
            Assert.Equal(12, cliCfg.ScreenshotFrame, "CLI overrides env screenshot frame");
            Assert.Equal("cli_vid.webm", cliCfg.VideoPath.ToString(), "CLI overrides env video");
            Assert.Near(2.0f, cliCfg.RecordSeconds, 1e-4f, "CLI overrides env seconds");
            Assert.Equal(60, cliCfg.RecordFps, "CLI overrides env fps");
            Assert.Equal("run.brec", cliCfg.RecordInputPath.ToString(), "CLI record input");
            Assert.Equal("in.brec", cliCfg.ReplayInputPath.ToString(), "CLI replay input");
            Assert.Equal(150, cliCfg.ExitAfterFrames, "CLI overrides env exit frames");
            Assert.Equal("out_dir", cliCfg.OutputDir.ToString(), "CLI out dir");

            // 3. Invalid CLI arguments rejected cleanly
            Assert.True(!AgentCaptureSystem.ParseArgsAndEnv(new[] { "--screenshot-frame", "-5" }, out _, out _), "Negative screenshot-frame rejected");
            Assert.True(!AgentCaptureSystem.ParseArgsAndEnv(new[] { "--record-fps", "0" }, out _, out _), "Zero record-fps rejected");
            Assert.True(!AgentCaptureSystem.ParseArgsAndEnv(new[] { "--agent-test" }, out _, out _), "Missing value rejected");

            // 4. Explicit --deterministic-capture=false / BRING_CAPTURE_DETERMINISTIC=0 respected even with --record-video/--screenshot
            Assert.True(
                AgentCaptureSystem.ParseArgsAndEnv(new[] { "--deterministic-capture=false", "--record-video", "rt.mp4" }, out AgentCaptureConfig rtCfg, out _),
                "Explicit --deterministic-capture=false parsed");
            Assert.Equal((byte)1, rtCfg.HasExplicitDeterministic, "HasExplicitDeterministic == 1");
            Assert.Equal((byte)0, rtCfg.DeterministicFixedStep, "DeterministicFixedStep == 0");
            Assert.True(!rtCfg.ShouldUseDeterministicFixedStep, "ShouldUseDeterministicFixedStep honors explicit false even with --record-video");

            Environment.SetEnvironmentVariable(AgentCaptureEnvVars.Deterministic, "0");
            Assert.True(
                AgentCaptureSystem.ParseArgsAndEnv(new[] { "--screenshot", "shot.png" }, out AgentCaptureConfig envDetCfg, out _),
                "Env BRING_CAPTURE_DETERMINISTIC=0 parsed");
            Assert.Equal((byte)1, envDetCfg.HasExplicitDeterministic, "Env sets HasExplicitDeterministic");
            Assert.True(!envDetCfg.ShouldUseDeterministicFixedStep, "BRING_CAPTURE_DETERMINISTIC=0 disables deterministic override");

            // 5. --capture-width 0 / --capture-height 0 accepted and override non-zero env vars cleanly
            Assert.True(
                AgentCaptureSystem.ParseArgsAndEnv(new[] { "--capture-width", "0", "--capture-height", "0" }, out AgentCaptureConfig zeroDimCfg, out string zeroDimErr),
                $"--capture-width 0 / --capture-height 0 accepted ({zeroDimErr})");
            Assert.Equal(0u, zeroDimCfg.CaptureWidth, "--capture-width 0 overrides env width 800");
            Assert.Equal(0u, zeroDimCfg.CaptureHeight, "--capture-height 0 overrides env height 450");
        }
        finally
        {
            for (int i = 0; i < envNames.Length; i++)
            {
                Environment.SetEnvironmentVariable(envNames[i], saved[i]);
            }
        }
    }

    private static void TestScriptJsonParsing()
    {
        NativeMemoryTracker.ResetStatsForTest();
        const string ValidJson = """
            {
              "name": "combat_smoke",
              "seed": 424242,
              "fixed_fps": 60,
              "width": 640,
              "height": 360,
              "offscreen": true,
              "output_dir": "cap_out",
              "exit_after_frames": 90,
              "actions": [
                { "at_frame": 2, "type": "key_tap", "key": "Enter" },
                { "at_frame": 5, "type": "key_hold", "key": "D", "duration_frames": 10 },
                { "at_seconds": 0.25, "type": "mouse_move", "x": 100, "y": 100, "to_x": 200, "to_y": 150, "duration_frames": 5 },
                { "at_frame": 20, "type": "mouse_click", "button": "left", "x": 200, "y": 150, "duration_frames": 2 },
                { "at_frame": 22, "type": "mouse_wheel", "wheel_y": 3.0 },
                { "at_frame": 25, "type": "gamepad_axis", "slot": 0, "axis": "LeftX", "value": 0.9, "duration_frames": 10 },
                { "at_frame": 26, "type": "gamepad_button", "slot": 0, "button": "A", "duration_frames": 3 },
                { "at_frame": 30, "type": "touch_drag", "finger": 2, "x": 50, "y": 50, "to_x": 150, "to_y": 80, "duration_frames": 6 },
                { "at_frame": 40, "type": "text_input", "text": "BRING" },
                { "at_frame": 42, "type": "screenshot", "path": "mid.png" },
                { "at_frame": 45, "type": "start_video", "path": "clip.mp4", "fps": 30, "mode": "frames" },
                { "type": "wait", "duration_frames": 15 },
                { "type": "stop_video" },
                { "at_frame": 70, "type": "exit" }
              ]
            }
            """;

        byte[] utf8 = Encoding.UTF8.GetBytes(ValidJson);
        Assert.True(AgentCaptureSystem.TryLoadScriptFromJson(utf8, out AgentScript script, out string err), $"Parsed script ({err})");
        try
        {
            Assert.Equal("combat_smoke", script.Name.ToString(), "Script name");
            Assert.Equal(424242UL, script.Seed, "Script seed");
            Assert.Equal(60, script.FixedFps, "Script fixed_fps");
            Assert.Equal(640u, script.Width, "Script width");
            Assert.Equal(360u, script.Height, "Script height");
            Assert.Equal((byte)1, script.Offscreen, "Script offscreen");
            Assert.Equal(90, script.ExitAfterFrames, "Script exit_after_frames");
            Assert.Equal(13, script.ActionCount, "Wait advances cursor; 13 active actions stored");

            // Verify at_seconds=0.25 at 60fps -> frame 15
            Assert.Equal(15, script.Actions[2].StartFrame, "at_seconds converted to frame 15");
            // Verify wait(15) after start_video(45) scheduled stop_video at frame 60
            Assert.Equal((byte)AgentScriptActionKind.StopVideo, (byte)script.Actions[11].Kind, "stop_video action");
            Assert.Equal(60, script.Actions[11].StartFrame, "Sequential wait advanced stop_video to frame 60");
        }
        finally
        {
            AgentCaptureSystem.DisposeScript(ref script);
        }

        // Invalid scripts rejected cleanly with zero leaks
        Assert.True(!AgentCaptureSystem.TryLoadScriptFromJson("not json"u8, out AgentScript bad1, out _), "Malformed JSON rejected");
        bad1.Dispose();
        Assert.True(!AgentCaptureSystem.TryLoadScriptFromJson("{\"actions\":[{\"type\":\"fly_to_moon\"}]}"u8, out AgentScript bad2, out _), "Unknown action rejected");
        bad2.Dispose();
        Assert.True(!AgentCaptureSystem.TryLoadScriptFromJson("{\"actions\":[{\"type\":\"key_tap\",\"key\":\"NoSuchKeyXYZ\"}]}"u8, out AgentScript bad3, out _), "Unknown key rejected");
        bad3.Dispose();
        Assert.True(!AgentCaptureSystem.TryLoadScriptFromJson("{\"actions\":[{\"type\":\"mouse_click\",\"button\":\"banana\"}]}"u8, out AgentScript bad4, out _), "Invalid mouse button rejected");
        bad4.Dispose();
        Assert.True(!AgentCaptureSystem.TryLoadScriptFromJson("{\"actions\":[{\"type\":\"key_tap\",\"key\":-5}]}"u8, out AgentScript bad5, out _), "Negative numeric scancode rejected");
        bad5.Dispose();
        Assert.True(!AgentCaptureSystem.TryLoadScriptFromJson("{\"actions\":[{\"type\":\"key_tap\",\"key\":999}]}"u8, out AgentScript bad6, out _), "Out-of-range numeric scancode rejected");
        bad6.Dispose();

        // Single-digit key parsing, numeric scancode parsing, and strict negative/out-of-range enum rejection
        Assert.True(AgentCaptureSystem.TryParseKeyCode("1".AsSpan(), out KeyCode k1) && k1 == KeyCode.Num1, "\"1\" parses to KeyCode.Num1");
        Assert.True(AgentCaptureSystem.TryParseKeyCode("9".AsSpan(), out KeyCode k9) && k9 == KeyCode.Num9, "\"9\" parses to KeyCode.Num9");
        Assert.True(AgentCaptureSystem.TryParseKeyCode("0".AsSpan(), out KeyCode k0) && k0 == KeyCode.Num0, "\"0\" parses to KeyCode.Num0");
        Assert.True(AgentCaptureSystem.TryParseKeyCode("a".AsSpan(), out KeyCode ka) && ka == KeyCode.A, "\"a\" parses to KeyCode.A");
        Assert.True(AgentCaptureSystem.TryParseKeyCode("40".AsSpan(), out KeyCode k40) && k40 == KeyCode.Return, "\"40\" parses to KeyCode.Return scancode");
        Assert.True(!AgentCaptureSystem.TryParseKeyCode("-5".AsSpan(), out _), "TryParseKeyCode(\"-5\") rejected");
        Assert.True(!AgentCaptureSystem.TryParseKeyCode("999999".AsSpan(), out _), "TryParseKeyCode(\"999999\") rejected");
        Assert.True(!AgentCaptureSystem.TryParseKeyCode("512".AsSpan(), out _), "TryParseKeyCode(\"512\") rejected");
        Assert.True(!AgentCaptureSystem.TryParseGamepadButton("-1".AsSpan(), out _), "TryParseGamepadButton(\"-1\") rejected");
        Assert.True(!AgentCaptureSystem.TryParseGamepadButton("999".AsSpan(), out _), "TryParseGamepadButton(\"999\") rejected");
        Assert.True(!AgentCaptureSystem.TryParseGamepadAxis("-1".AsSpan(), out _), "TryParseGamepadAxis(\"-1\") rejected");
        Assert.True(!AgentCaptureSystem.TryParseGamepadAxis("999".AsSpan(), out _), "TryParseGamepadAxis(\"999\") rejected");

        // JSON property order independence (fixed_fps AFTER actions), numeric JSON "key": 40, single-digit keys, and huge at_seconds clamping
        const string OrderAndKeysJson = """
            {
              "actions": [
                { "at_seconds": 1.0, "type": "key_tap", "key": 40 },
                { "at_frame": 1, "type": "key_tap", "key": "1" },
                { "at_frame": 2, "type": "key_tap", "key": "9" },
                { "at_frame": 3, "type": "key_tap", "key": "0" },
                { "at_seconds": 1e20, "type": "key_hold", "key": "W", "duration_seconds": 1e20 }
              ],
              "fixed_fps": 30
            }
            """;
        Assert.True(
            AgentCaptureSystem.TryLoadScriptFromJson(Encoding.UTF8.GetBytes(OrderAndKeysJson), out AgentScript orderScript, out string orderErr),
            $"Parsed fixed_fps-after-actions script ({orderErr})");
        try
        {
            Assert.Equal(30, orderScript.FixedFps, "fixed_fps after actions parsed");
            Assert.Equal(30, orderScript.Actions[0].StartFrame, "at_seconds=1.0 used fixed_fps=30 even when declared after actions");
            Assert.Equal((int)KeyCode.Return, orderScript.Actions[0].KeyOrButton, "JSON numeric \"key\": 40 -> KeyCode.Return");
            Assert.Equal((int)KeyCode.Num1, orderScript.Actions[1].KeyOrButton, "JSON string \"key\": \"1\" -> KeyCode.Num1");
            Assert.Equal((int)KeyCode.Num9, orderScript.Actions[2].KeyOrButton, "JSON string \"key\": \"9\" -> KeyCode.Num9");
            Assert.Equal((int)KeyCode.Num0, orderScript.Actions[3].KeyOrButton, "JSON string \"key\": \"0\" -> KeyCode.Num0");
            Assert.True(orderScript.Actions[4].StartFrame > 0, "Huge finite at_seconds clamped positively without int overflow");
            Assert.True(orderScript.Actions[4].DurationFrames > 0, "Huge finite duration_seconds clamped positively without int overflow");
        }
        finally
        {
            AgentCaptureSystem.DisposeScript(ref orderScript);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after JSON script parsing tests");
    }

    private static void TestCaptureSystemZone1LifecycleAndZeroGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("zone1");
        var arena = LinearArena.Create(2 * 1024 * 1024);
        LogState* log = arena.Alloc<LogState>(1, 64);
        CaptureSystemState* cap = arena.Alloc<CaptureSystemState>(1, 64);

        const int W = 96;
        const int H = 54;
        nuint imgBytes = (nuint)(W * H * 4);
        byte* img = (byte*)NativeMemoryTracker.AlignedAlloc(imgBytes, 64);

        // Force zero-dependency fallback so test runs identically whether CI runner has ffmpeg installed or not
        CaptureSystem.SetFfmpegOverrideForTest(forceAbsent: true);

        try
        {
            LogSystem.Start(log, ref arena, directoryOverride: Path.Combine(dir, "logs"), minLevel: LogLevel.Info, hookExceptions: false);
            CaptureSystem.Start(cap, ref arena, log: log);

            FillTestPatternRgba(img, W, H, 7);

            // 1. One-shot async PNG screenshot
            string shot1 = Path.Combine(dir, "shot1.png");
            CaptureRequestHandle h1 = CaptureSystem.CaptureRgbaAsync(cap, img, W, H, shot1.AsSpan(), userTag: 101UL);
            Assert.True(h1.IsValid, "One-shot async screenshot handle valid");

            // 2. Scheduled screenshot + cancellation before trigger
            string shotCancel = Path.Combine(dir, "should_not_exist.png");
            CaptureRequestHandle hCancel = CaptureSystem.ScheduleScreenshot(cap, targetFrame: 10UL, shotCancel.AsSpan(), userTag: 202UL);
            Assert.True(hCancel.IsValid, "Scheduled screenshot handle valid");
            Assert.True(CaptureSystem.Cancel(cap, hCancel), "Cancelled scheduled screenshot");
            Assert.True(!CaptureSystem.Cancel(cap, hCancel), "Double-cancel handled cleanly");

            // 3. Scheduled screenshot triggered on targetFrame == 3
            string shotSched = Path.Combine(dir, "sched_f3.png");
            CaptureRequestHandle hSched = CaptureSystem.ScheduleScreenshot(cap, targetFrame: 3UL, shotSched.AsSpan(), userTag: 303UL);
            Assert.Equal(0, CaptureSystem.ProcessScheduledScreenshotsRgba(cap, img, W, H, 2UL), "Not triggered before targetFrame");
            Assert.Equal(1, CaptureSystem.ProcessScheduledScreenshotsRgba(cap, img, W, H, 3UL), "Triggered on targetFrame");

            Assert.True(CaptureSystem.WaitForIdle(cap, 10000), "CaptureSystem became idle");

            bool saw1 = false;
            bool sawCancel = false;
            bool sawSched = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.RequestHandle == h1)
                {
                    Assert.True(res.IsSuccess, $"shot1 succeeded ({res.Error})");
                    Assert.Equal(101UL, res.UserTag, "shot1 userTag");
                    saw1 = true;
                }
                else if (res.RequestHandle == hCancel)
                {
                    Assert.Equal((byte)CaptureStatus.Cancelled, (byte)res.Status, "Cancelled status");
                    sawCancel = true;
                }
                else if (res.RequestHandle == hSched)
                {
                    Assert.True(res.IsSuccess, "Scheduled screenshot succeeded");
                    sawSched = true;
                }
            }

            Assert.True(saw1 && sawCancel && sawSched, "All 3 screenshot completions polled");
            Assert.True(File.Exists(shot1) && File.Exists(shotSched), "Screenshot files exist on disk");
            Assert.True(!File.Exists(shotCancel), "Cancelled screenshot was never written");

            // 4. Fallback video clip recording (contact sheet + PNG sequence + capture_manifest.json)
            string clipOut = Path.Combine(dir, "clip", "gameplay.mp4");
            VideoRecordOptions vopt = VideoRecordOptions.CreateDefault(clipOut.AsSpan(), fps: 10);
            vopt.ContactSheetColumns = 3;
            vopt.ContactSheetMaxTiles = 6;
            vopt.ContactSheetTileWidth = 64;
            vopt.ContactSheetTileHeight = 36;
            VideoRecorderHandle vh = CaptureSystem.StartVideoRecording(cap, in vopt);
            Assert.True(vh.IsValid, "VideoRecorderHandle valid");

            for (int f = 0; f < 10; f++)
            {
                FillTestPatternRgba(img, W, H, (byte)(f * 17));
                Assert.True(CaptureSystem.SubmitVideoFrameRgba(cap, vh, img, W, H, f * 0.1), $"Submitted frame {f}");
            }

            Assert.True(CaptureSystem.StopVideoRecording(cap, vh), "Stopped video recording");
            Assert.True(CaptureSystem.WaitForIdle(cap, 15000), "Video finalize finished");

            bool sawVideo = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.OpKind == CaptureOpKind.VideoFinalized && res.RecorderHandle == vh)
                {
                    Assert.True(res.IsSuccess, $"Video fallback succeeded ({res.Error})");
                    Assert.Equal((byte)0, res.UsedFfmpeg, "UsedFfmpeg == 0 in forced fallback");
                    Assert.Equal((byte)1, res.UsedFallback, "UsedFallback == 1 in forced fallback");
                    Assert.Equal(10, res.FramesCaptured, "All 10 frames captured");
                    Assert.True(File.Exists(res.ContactSheetPath.ToString()), "Contact sheet PNG exists");
                    Assert.True(File.Exists(res.ManifestPath.ToString()), "capture_manifest.json exists");

                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(res.ManifestPath.ToString()));
                    Assert.Equal(10, doc.RootElement.GetProperty("frames_captured").GetInt32(), "Manifest frames_captured == 10");
                    Assert.True(doc.RootElement.GetProperty("used_fallback").GetBoolean(), "Manifest used_fallback == true");
                    Assert.Equal(10, doc.RootElement.GetProperty("frames").GetArrayLength(), "Manifest lists all 10 PNG sequence frames");
                    sawVideo = true;
                }
            }

            Assert.True(sawVideo, "VideoFinalized result polled");
            // Stale handles rejected after slot recycled
            Assert.True(!CaptureSystem.TryGetVideoRecorderStatus(cap, vh, out _), "Stale VideoRecorderHandle status rejected");
            Assert.True(!CaptureSystem.CancelVideoRecording(cap, vh), "CancelVideoRecording on stale handle returns false");
            Assert.True(!CaptureSystem.StopVideoRecording(cap, vh), "StopVideoRecording on stale handle returns false");
            Assert.True(!CaptureSystem.Cancel(cap, h1), "Cancel on stale screenshot handle returns false");

            // 5. Video cancel test
            string cancelClip = Path.Combine(dir, "cancel_clip.mp4");
            VideoRecordOptions copt = VideoRecordOptions.CreateDefault(cancelClip.AsSpan(), fps: 10);
            VideoRecorderHandle vch = CaptureSystem.StartVideoRecording(cap, in copt);
            CaptureSystem.SubmitVideoFrameRgba(cap, vch, img, W, H, 0.0);
            Assert.True(CaptureSystem.CancelVideoRecording(cap, vch), "Cancelled active video recorder");
            Assert.True(CaptureSystem.WaitForIdle(cap, 10000), "Cancel finished");
            bool sawVideoCancel = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.RecorderHandle == vch)
                {
                    Assert.Equal((byte)CaptureStatus.Cancelled, (byte)res.Status, "Video cancel returned Cancelled status");
                    sawVideoCancel = true;
                }
            }

            Assert.True(sawVideoCancel, "Cancelled video completion polled");

            // 6. Zero-GC hot-path verification (PollCompleted + idle ProcessScheduled + CaptureRgbaAsync with warmed pool)
            string zeroGcShot = Path.Combine(dir, "zero_gc.png");
            ReadOnlySpan<char> zeroGcSpan = zeroGcShot.AsSpan();
            // Warmup pool & JIT
            CaptureSystem.CaptureRgbaAsync(cap, img, W, H, zeroGcSpan);
            CaptureSystem.WaitForIdle(cap, 10000);
            while (CaptureSystem.PollCompleted(cap, out _))
            {
            }

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 60; i++)
            {
                CaptureSystem.ProcessScheduledScreenshotsRgba(cap, img, W, H, (ulong)i);
                CaptureSystem.PollCompleted(cap, out _);
            }

            CaptureRequestHandle hotH = CaptureSystem.CaptureRgbaAsync(cap, img, W, H, zeroGcSpan);
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(hotH.IsValid, "Hot async screenshot handle valid");
            Assert.Equal(0L, gcAfter - gcBefore, "CaptureSystem hot paths (ProcessScheduled + PollCompleted + CaptureRgbaAsync) allocate 0 GC bytes");
            CaptureSystem.WaitForIdle(cap, 10000);
            while (CaptureSystem.PollCompleted(cap, out _))
            {
            }
        }
        finally
        {
            CaptureSystem.ClearFfmpegOverrideForTest();
            CaptureSystem.Stop(cap);
            LogSystem.Stop(log);
            NativeMemoryTracker.AlignedFree(img, imgBytes);
            arena.Dispose();
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after CaptureSystem Zone-1 test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after CaptureSystem Zone-1 test");
    }

    private static void TestAgentSessionHeadlessEndToEnd()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("agent_session");
        var arena = LinearArena.Create(2 * 1024 * 1024);
        CaptureSystemState* cap = arena.Alloc<CaptureSystemState>(1, 64);
        AgentTestSession* session = arena.Alloc<AgentTestSession>(1, 64);

        const int W = 64;
        const int H = 36;
        nuint imgBytes = (nuint)(W * H * 4);
        byte* img = (byte*)NativeMemoryTracker.AlignedAlloc(imgBytes, 64);

        CaptureSystem.SetFfmpegOverrideForTest(forceAbsent: true);

        try
        {
            string scriptPath = Path.Combine(dir, "test_script.json");
            string recInputPath = Path.Combine(dir, "recorded.brec");
            File.WriteAllText(scriptPath, """
                {
                  "name": "headless_e2e",
                  "seed": 12345,
                  "fixed_fps": 60,
                  "actions": [
                    { "at_frame": 1, "type": "key_hold", "key": "D", "duration_frames": 4 },
                    { "at_frame": 2, "type": "screenshot", "path": "f2.png" },
                    { "at_frame": 2, "type": "start_video", "path": "clip.mp4", "fps": 30, "mode": "frames" },
                    { "at_frame": 7, "type": "stop_video" },
                    { "at_frame": 8, "type": "exit" }
                  ]
                }
                """);

            string[] args =
            {
                "--agent-test", scriptPath,
                "--capture-out", dir,
                "--record-input", recInputPath,
            };
            Assert.True(AgentCaptureSystem.ParseArgsAndEnv(args, out AgentCaptureConfig cfg, out string parseErr), $"Parsed session args ({parseErr})");

            CaptureSystem.Start(cap, ref arena);
            Assert.True(AgentCaptureSystem.StartSession(session, cap, in cfg, log: null, out string startErr), $"Started session ({startErr})");

            InputState input = default;
            int dHeldFrames = 0;

            // Warmup frame 0
            FillTestPatternRgba(img, W, H, 0);
            AgentCaptureSystem.ApplyInputForFrame(session, ref input);
            AgentCaptureSystem.PostRenderFrameHeadlessRgba(session, img, W, H, session->FixedDeltaTime);

            // Verify ApplyInputForFrame is 0 GC on hot frames
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int step = 1; step < 30 && session->ShouldExit == 0; step++)
            {
                AgentCaptureSystem.ApplyInputForFrame(session, ref input);
                if (input.IsKeyDown(KeyCode.D))
                {
                    dHeldFrames++;
                }

                long gcNow = GC.GetAllocatedBytesForCurrentThread();
                if (step == 1)
                {
                    Assert.Equal(0L, gcNow - gcBefore, "AgentCaptureSystem.ApplyInputForFrame allocates 0 GC bytes");
                }

                FillTestPatternRgba(img, W, H, (byte)(step * 20));
                AgentCaptureSystem.PostRenderFrameHeadlessRgba(session, img, W, H, session->FixedDeltaTime);
            }

            Assert.Equal((byte)1, session->ShouldExit, "Script exit action terminated session cleanly");
            Assert.Equal(4, dHeldFrames, "key_hold D held for exact 4 frames");

            AgentCaptureSystem.StopSession(session);
            Assert.True(File.Exists(Path.Combine(dir, "f2.png")), "Script screenshot f2.png written");
            Assert.True(File.Exists(recInputPath), "Recorded input .brec written");
            Assert.True(session->LastContactSheetPath.Length > 0 && File.Exists(session->LastContactSheetPath.ToString()), "Fallback contact sheet written");
            Assert.True(session->LastManifestPath.Length > 0 && File.Exists(session->LastManifestPath.ToString()), "capture_manifest.json written");
        }
        finally
        {
            AgentCaptureSystem.StopSession(session);
            CaptureSystem.Stop(cap);
            CaptureSystem.ClearFfmpegOverrideForTest();
            NativeMemoryTracker.AlignedFree(img, imgBytes);
            arena.Dispose();
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after AgentTestSession headless E2E");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after AgentTestSession headless E2E");
    }

    private static string ResolveCrossPlatformFailingExecutable(string tempDir)
    {
        string? dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(dotnetHost) && File.Exists(dotnetHost))
        {
            return dotnetHost;
        }

        string dotnetExe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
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
                    string candidate = Path.Combine(dir, dotnetExe);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Skip malformed PATH entries
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string whereExe = Path.Combine(Environment.SystemDirectory, "where.exe");
            if (File.Exists(whereExe))
            {
                return whereExe;
            }
        }
        else
        {
            if (File.Exists("/bin/false"))
            {
                return "/bin/false";
            }

            if (File.Exists("/usr/bin/false"))
            {
                return "/usr/bin/false";
            }
        }

        string dummyPath = Path.Combine(tempDir, "not_an_executable.bin");
        File.WriteAllBytes(dummyPath, new byte[] { 0x00, 0x01, 0x02, 0x03 });
        return dummyPath;
    }

    private static void TestInputReplaySecurityAndEdgeCases()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("replay_sec");

        try
        {
            // 1. Crafted DoS/OOM .brec (FrameCount = 5_000_000, UncompressedBytes = 0, PayloadCrc32 = 0) rejected before allocation
            var dosHeader = new InputRecordingHeader
            {
                Magic = InputRecordingHeader.MagicValue,
                FormatVersion = InputRecordingHeader.CurrentFormatVersion,
                Reserved = 0,
                FixedTickHz = 60u,
                Flags = 0u,
                Seed = 1UL,
                FrameCount = 5_000_000,
                UncompressedBytes = 0,
                CompressedBytes = 0,
                PayloadCrc32 = 0u,
            };
            byte[] dosBytes = new byte[sizeof(InputRecordingHeader)];
            fixed (byte* pDos = dosBytes)
            {
                *(InputRecordingHeader*)pDos = dosHeader;
            }

            string dosPath = Path.Combine(dir, "dos_oom.brec");
            File.WriteAllBytes(dosPath, dosBytes);
            Assert.True(!InputReplaySystem.LoadFromFile(dosPath, out InputReplayer dosRep, out _), "DoS .brec header rejected before large NativeList allocation");
            dosRep.Dispose();
            Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native allocations leaked on DoS .brec rejection");

            // 2. Unknown flag bits rejected cleanly
            var recFlag = InputRecorder.Create(8);
            try
            {
                InputState s0 = default;
                s0.SetKey(KeyCode.Space, true);
                InputReplaySystem.RecordFrame(ref recFlag, in s0);
                string flagPath = Path.Combine(dir, "bad_flags.brec");
                Assert.True(InputReplaySystem.SaveToFile(in recFlag, flagPath, compress: false), "Saved base .brec for flag test");
                byte[] flagBytes = File.ReadAllBytes(flagPath);
                fixed (byte* pFlag = flagBytes)
                {
                    InputRecordingHeader* hdr = (InputRecordingHeader*)pFlag;
                    hdr->Flags |= 0x80000000u;
                }

                File.WriteAllBytes(flagPath, flagBytes);
                Assert.True(!InputReplaySystem.LoadFromFile(flagPath, out InputReplayer flagRep, out _), "Unknown .brec flag bits rejected");
                flagRep.Dispose();
            }
            finally
            {
                recFlag.Dispose();
            }

            // 3. StepReplay(..., inputAlreadyBegun: true) clears stale pre-existing OS TextInputUtf8
            var recText = InputRecorder.Create(8);
            InputReplayer repText = default;
            try
            {
                InputState tLive = default;
                tLive.BeginFrame();
                InputReplaySystem.RecordFrame(ref recText, in tLive); // frame 0: no text
                tLive.BeginFrame();
                tLive.AppendTextInput("OK");
                InputReplaySystem.RecordFrame(ref recText, in tLive); // frame 1: "OK"

                string textPath = Path.Combine(dir, "text_clear.brec");
                Assert.True(InputReplaySystem.SaveToFile(in recText, textPath), "Saved text replay");
                Assert.True(InputReplaySystem.LoadFromFile(textPath, out repText, out string tErr), $"Loaded text replay ({tErr})");

                InputState tRep = default;
                Span<char> outChars = stackalloc char[32];

                tRep.BeginFrame();
                tRep.AppendTextInput("STALE_OS_TEXT");
                Assert.True(InputReplaySystem.StepReplay(ref repText, ref tRep, inputAlreadyBegun: true), "Replayed frame 0 with inputAlreadyBegun");
                Assert.Equal((byte)0, tRep.TextInputLength, "Pre-existing OS text cleared on empty recorded frame");

                tRep.BeginFrame();
                tRep.AppendTextInput("STALE_OS_TEXT");
                Assert.True(InputReplaySystem.StepReplay(ref repText, ref tRep, inputAlreadyBegun: true), "Replayed frame 1 with inputAlreadyBegun");
                int len = tRep.CopyTextInputChars(outChars);
                Assert.True(outChars.Slice(0, len).SequenceEqual("OK"), "Pre-existing OS text replaced with exact recorded \"OK\"");
            }
            finally
            {
                repText.Dispose();
                recText.Dispose();
            }

            // 4. 2-finger touch where 1 finger disappears via ClearTouchesBySource + explicit TouchPhase.Began on active finger
            var recTouch = InputRecorder.Create(8);
            InputReplayer repTouch = default;
            try
            {
                ulong[] expectedTouchHashes = new ulong[3];
                InputState live = default;

                // Frame 0: 2 fingers (SdlTouch + Tuio)
                live.BeginFrame();
                live.UpsertTouch(1, 10, 100f, 100f, 1f, TouchSource.SdlTouch);
                live.UpsertTouch(2, 20, 200f, 200f, 1f, TouchSource.Tuio);
                InputReplaySystem.RecordFrame(ref recTouch, in live);
                expectedTouchHashes[0] = InputReplaySystem.ComputeInputHash(in live);

                // Frame 1: TUIO finger disappears via ClearTouchesBySource -> exactly 1 remaining finger (TouchCount == 1)
                live.BeginFrame();
                live.ClearTouchesBySource(TouchSource.Tuio);
                Assert.Equal(1, live.TouchCount, "Live touch count compacted to 1 after ClearTouchesBySource");
                InputReplaySystem.RecordFrame(ref recTouch, in live);
                expectedTouchHashes[1] = InputReplaySystem.ComputeInputHash(in live);

                // Frame 2: Explicit TouchPhase.Began re-triggered on active finger 10
                live.BeginFrame();
                live.Touches[0].Phase = TouchPhase.Began;
                InputReplaySystem.RecordFrame(ref recTouch, in live);
                expectedTouchHashes[2] = InputReplaySystem.ComputeInputHash(in live);

                string touchPath = Path.Combine(dir, "touch_edges.brec");
                Assert.True(InputReplaySystem.SaveToFile(in recTouch, touchPath), "Saved touch edge replay");
                Assert.True(InputReplaySystem.LoadFromFile(touchPath, out repTouch, out string touchErr), $"Loaded touch edge replay ({touchErr})");

                InputState rep = default;
                for (int f = 0; f < 3; f++)
                {
                    Assert.True(InputReplaySystem.StepReplay(ref repTouch, ref rep), $"Touch replay frame {f}");
                    Assert.Equal(expectedTouchHashes[f], InputReplaySystem.ComputeInputHash(in rep), $"Touch hash exact match at frame {f}");
                    if (f == 1)
                    {
                        Assert.Equal(1, rep.TouchCount, "Frame 1: disappeared finger compacted out (no phantom Cancelled touch)");
                        Assert.True(!rep.TryGetTouch(2, 20, out _), "Frame 1: TUIO finger 20 absent");
                    }
                    else if (f == 2)
                    {
                        Assert.True(rep.TryGetTouch(1, 10, out TouchPoint tp) && tp.Phase == TouchPhase.Began, "Frame 2: TouchPhase.Began preserved on active finger");
                    }
                }
            }
            finally
            {
                repTouch.Dispose();
                recTouch.Dispose();
            }

            // 5. Gamepad disconnect/reconnect & InstanceId change reset ButtonsPrev cleanly
            var recPad = InputRecorder.Create(8);
            InputReplayer repPad = default;
            try
            {
                ulong[] expectedPadHashes = new ulong[4];
                InputState live = default;

                // Frame 0: connect id=10, South down (pressed)
                live.BeginFrame();
                live.SetGamepadConnected(0, true, 10u);
                live.SetGamepadButton(0, GamepadButton.South, true);
                Assert.True(live.IsGamepadButtonPressed(GamepadButton.South, 0), "Live frame 0 South pressed");
                InputReplaySystem.RecordFrame(ref recPad, in live);
                expectedPadHashes[0] = InputReplaySystem.ComputeInputHash(in live);

                // Frame 1: disconnect
                live.BeginFrame();
                live.SetGamepadConnected(0, false, 0u);
                InputReplaySystem.RecordFrame(ref recPad, in live);
                expectedPadHashes[1] = InputReplaySystem.ComputeInputHash(in live);

                // Frame 2: reconnect id=10, South down (must be pressed edge again!)
                live.BeginFrame();
                live.SetGamepadConnected(0, true, 10u);
                live.SetGamepadButton(0, GamepadButton.South, true);
                Assert.True(live.IsGamepadButtonPressed(GamepadButton.South, 0), "Live frame 2 South pressed on reconnect");
                InputReplaySystem.RecordFrame(ref recPad, in live);
                expectedPadHashes[2] = InputReplaySystem.ComputeInputHash(in live);

                // Frame 3: swap directly to new InstanceId=20 with South down (must reset ButtonsPrev -> pressed edge!)
                live.BeginFrame();
                live.SetGamepadConnected(0, true, 20u);
                live.SetGamepadButton(0, GamepadButton.South, true);
                Assert.True(live.IsGamepadButtonPressed(GamepadButton.South, 0), "Live frame 3 South pressed on InstanceId change");
                InputReplaySystem.RecordFrame(ref recPad, in live);
                expectedPadHashes[3] = InputReplaySystem.ComputeInputHash(in live);

                string padPath = Path.Combine(dir, "pad_edges.brec");
                Assert.True(InputReplaySystem.SaveToFile(in recPad, padPath), "Saved gamepad edge replay");
                Assert.True(InputReplaySystem.LoadFromFile(padPath, out repPad, out string padErr), $"Loaded gamepad edge replay ({padErr})");

                InputState rep = default;
                for (int f = 0; f < 4; f++)
                {
                    Assert.True(InputReplaySystem.StepReplay(ref repPad, ref rep), $"Pad replay frame {f}");
                    Assert.Equal(expectedPadHashes[f], InputReplaySystem.ComputeInputHash(in rep), $"Pad hash exact match at frame {f}");
                    if (f == 0 || f == 2 || f == 3)
                    {
                        Assert.True(rep.IsGamepadButtonPressed(GamepadButton.South, 0), $"Replay frame {f}: South pressed edge fires cleanly");
                    }
                    else if (f == 1)
                    {
                        Assert.Equal((byte)0, rep.GetGamepad(0).Connected, "Replay frame 1: gamepad disconnected");
                    }
                }
            }
            finally
            {
                repPad.Dispose();
                recPad.Dispose();
            }
        }
        finally
        {
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after InputReplay security & edge-case tests");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after InputReplay security & edge-case tests");
    }

    private static void TestCaptureErrorPathsAndFailingFfmpeg()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("cap_errors");
        var arena = LinearArena.Create(2 * 1024 * 1024);
        CaptureSystemState* cap = arena.Alloc<CaptureSystemState>(1, 64);

        const int W = 64;
        const int H = 36;
        nuint imgBytes = (nuint)(W * H * 4);
        byte* img = (byte*)NativeMemoryTracker.AlignedAlloc(imgBytes, 64);
        FillTestPatternRgba(img, W, H, 33);

        try
        {
            // Small slot counts (maxPendingScreenshots=4, maxRecorders=1) to verify slot recycling on error paths!
            CaptureSystem.Start(cap, ref arena, maxPendingScreenshots: 4, maxRecorders: 1);

            // 1. Unwritable screenshot path (target path is an existing directory) across 6 requests (> maxPendingScreenshots=4)
            string existingDirAsFile = Path.Combine(dir, "existing_dir_target");
            Directory.CreateDirectory(existingDirAsFile);

            for (int i = 0; i < 6; i++)
            {
                CaptureRequestHandle badH = CaptureSystem.CaptureRgbaAsync(cap, img, W, H, existingDirAsFile.AsSpan(), userTag: (ulong)(500 + i));
                Assert.True(badH.IsValid, $"Failed screenshot request {i} allocated recycled slot");
                Assert.True(CaptureSystem.WaitForIdle(cap, 10000), $"Worker finished failed screenshot {i}");

                bool sawErr = false;
                while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
                {
                    if (res.RequestHandle == badH)
                    {
                        Assert.True(!res.IsSuccess, $"Unwritable screenshot {i} returned failure status");
                        Assert.Equal((byte)CaptureStatus.IoError, (byte)res.Status, $"Unwritable screenshot {i} status is IoError");
                        Assert.Equal((ulong)(500 + i), res.UserTag, $"Failed screenshot {i} preserved UserTag");
                        sawErr = true;
                    }
                }

                Assert.True(sawErr, $"Failed screenshot {i} delivered CaptureResult");
            }

            // Confirm recycled screenshot slot still produces a valid PNG
            string goodShot = Path.Combine(dir, "after_errors.png");
            CaptureRequestHandle goodH = CaptureSystem.CaptureRgbaAsync(cap, img, W, H, goodShot.AsSpan());
            Assert.True(goodH.IsValid, "Valid screenshot after error loop allocated slot");
            Assert.True(CaptureSystem.WaitForIdle(cap, 10000), "Valid screenshot finished");
            bool sawGood = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.RequestHandle == goodH && res.IsSuccess)
                {
                    sawGood = true;
                }
            }

            Assert.True(sawGood && File.Exists(goodShot), "Valid screenshot succeeded after error path slot recycling");

            // 2. Video error path with AllowFallback == 0 and absent ffmpeg recycles the sole recorder slot (maxRecorders=1)
            CaptureSystem.SetFfmpegOverrideForTest(forceAbsent: true);
            string noFbClip = Path.Combine(dir, "no_fallback.mp4");
            VideoRecordOptions noFbOpt = VideoRecordOptions.CreateDefault(noFbClip.AsSpan(), fps: 10);
            noFbOpt.AllowFallback = 0;
            VideoRecorderHandle vh1 = CaptureSystem.StartVideoRecording(cap, in noFbOpt);
            Assert.True(vh1.IsValid, "Video recorder slot allocated");
            CaptureSystem.SubmitVideoFrameRgba(cap, vh1, img, W, H, 0.0);
            Assert.True(CaptureSystem.StopVideoRecording(cap, vh1), "StopVideoRecording accepted");
            Assert.True(CaptureSystem.WaitForIdle(cap, 10000), "Video error stop completed");

            bool sawVidErr = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.OpKind == CaptureOpKind.VideoFinalized && res.RecorderHandle == vh1)
                {
                    Assert.True(!res.IsSuccess, "AllowFallback=0 with absent ffmpeg returns failed CaptureResult");
                    Assert.Equal((byte)CaptureStatus.EncodeError, (byte)res.Status, "AllowFallback=0 failure status is EncodeError");
                    sawVidErr = true;
                }
            }

            Assert.True(sawVidErr, "Video error CaptureResult delivered");

            // 3. Failing ffmpeg executable cleans up partial .mp4 and seamlessly falls back to contact sheet + manifest
            string failingExe = ResolveCrossPlatformFailingExecutable(dir);
            CaptureSystem.SetFfmpegOverrideForTest(forceAbsent: false, customPath: failingExe);

            string failClip = Path.Combine(dir, "fail_ffmpeg_fallback.mp4");
            File.WriteAllBytes(failClip, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }); // simulate partial corrupt output

            VideoRecordOptions fbOpt = VideoRecordOptions.CreateDefault(failClip.AsSpan(), fps: 10);
            fbOpt.AllowFallback = 1;
            fbOpt.ContactSheetColumns = 2;
            fbOpt.ContactSheetTileWidth = 64;
            fbOpt.ContactSheetTileHeight = 36;
            VideoRecorderHandle vh2 = CaptureSystem.StartVideoRecording(cap, in fbOpt);
            Assert.True(vh2.IsValid, "Recycled sole recorder slot allocated for failing-ffmpeg fallback test");

            for (int f = 0; f < 4; f++)
            {
                FillTestPatternRgba(img, W, H, (byte)(f * 25));
                CaptureSystem.SubmitVideoFrameRgba(cap, vh2, img, W, H, f * 0.1);
            }

            Assert.True(CaptureSystem.StopVideoRecording(cap, vh2), "StopVideoRecording accepted for failing ffmpeg");
            Assert.True(CaptureSystem.WaitForIdle(cap, 20000), "Failing ffmpeg finalize completed");

            bool sawFallback = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.OpKind == CaptureOpKind.VideoFinalized && res.RecorderHandle == vh2)
                {
                    Assert.True(res.IsSuccess, $"Failing ffmpeg fell back cleanly ({res.Error})");
                    Assert.Equal((byte)0, res.UsedFfmpeg, "UsedFfmpeg == 0 after failing ffmpeg");
                    Assert.Equal((byte)1, res.UsedFallback, "UsedFallback == 1 after failing ffmpeg");
                    Assert.Equal(4, res.FramesCaptured, "All 4 frames preserved in fallback");
                    Assert.True(File.Exists(res.ContactSheetPath.ToString()), "Fallback contact sheet written");
                    Assert.True(File.Exists(res.ManifestPath.ToString()), "Fallback manifest written");
                    sawFallback = true;
                }
            }

            Assert.True(sawFallback, "Failing ffmpeg fallback completion polled");
            Assert.True(!File.Exists(failClip), "NO partial/corrupt .mp4 left on disk after ffmpeg failure");

            // 4. Failing ffmpeg with AllowFallback == 0 also deletes partial .mp4 and recycles slot
            string failNoFbClip = Path.Combine(dir, "fail_ffmpeg_nofb.mp4");
            File.WriteAllBytes(failNoFbClip, new byte[] { 0xBA, 0xAD, 0xF0, 0x0D });
            VideoRecordOptions failNoFbOpt = VideoRecordOptions.CreateDefault(failNoFbClip.AsSpan(), fps: 10);
            failNoFbOpt.AllowFallback = 0;
            VideoRecorderHandle vh3 = CaptureSystem.StartVideoRecording(cap, in failNoFbOpt);
            Assert.True(vh3.IsValid, "Recorder slot recycled again for AllowFallback=0 failing-ffmpeg test");
            CaptureSystem.SubmitVideoFrameRgba(cap, vh3, img, W, H, 0.0);
            CaptureSystem.SubmitVideoFrameRgba(cap, vh3, img, W, H, 0.1);
            CaptureSystem.StopVideoRecording(cap, vh3);
            Assert.True(CaptureSystem.WaitForIdle(cap, 20000), "AllowFallback=0 failing ffmpeg completed");

            bool sawFailNoFb = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.OpKind == CaptureOpKind.VideoFinalized && res.RecorderHandle == vh3)
                {
                    Assert.Equal((byte)CaptureStatus.EncodeError, (byte)res.Status, "AllowFallback=0 failing ffmpeg returns EncodeError");
                    sawFailNoFb = true;
                }
            }

            Assert.True(sawFailNoFb, "AllowFallback=0 failing ffmpeg result polled");
            Assert.True(!File.Exists(failNoFbClip), "NO partial/corrupt .mp4 left on disk when AllowFallback=0 ffmpeg fails");
        }
        finally
        {
            CaptureSystem.ClearFfmpegOverrideForTest();
            CaptureSystem.Stop(cap);
            NativeMemoryTracker.AlignedFree(img, imgBytes);
            arena.Dispose();
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after capture error-path & failing-ffmpeg tests");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after capture error-path & failing-ffmpeg tests");
    }

    private static void TestAgentSessionHeadlessCadenceAndEdgeCases()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("agent_edges");
        var arena = LinearArena.Create(4 * 1024 * 1024);
        CaptureSystemState* cap = arena.Alloc<CaptureSystemState>(1, 64);
        AgentTestSession* session = arena.Alloc<AgentTestSession>(1, 64);

        const int W = 96;
        const int H = 54;
        nuint imgBytes = (nuint)(W * H * 4);
        byte* img = (byte*)NativeMemoryTracker.AlignedAlloc(imgBytes, 64);

        CaptureSystem.SetFfmpegOverrideForTest(forceAbsent: true);

        try
        {
            CaptureSystem.Start(cap, ref arena, maxRecorders: 1);

            // 1. Headless video FPS cadence (fps=30, seconds=0.5 in fixed_fps=60 starting at_frame=10 -> 15 frames, t0=0.0s)
            //    + headless screenshot resize (32x18) + out-of-order consecutive key_hold on same key
            string cadenceScriptPath = Path.Combine(dir, "cadence_and_holds.json");
            File.WriteAllText(cadenceScriptPath, """
                {
                  "name": "cadence_and_holds",
                  "fixed_fps": 60,
                  "actions": [
                    { "at_frame": 10, "type": "key_hold", "key": "W", "duration_frames": 5 },
                    { "at_frame": 5, "type": "key_hold", "key": "W", "duration_frames": 5 },
                    { "at_frame": 5, "type": "screenshot", "path": "resized_shot.png", "width": 32, "height": 18 },
                    { "at_frame": 10, "type": "start_video", "path": "paced.mp4", "fps": 30, "seconds": 0.5, "width": 48, "height": 28 },
                    { "at_frame": 60, "type": "exit" }
                  ]
                }
                """);

            string[] args1 = { "--agent-test", cadenceScriptPath, "--capture-out", dir };
            Assert.True(AgentCaptureSystem.ParseArgsAndEnv(args1, out AgentCaptureConfig cfg1, out string err1), $"Parsed cadence args ({err1})");
            Assert.True(AgentCaptureSystem.StartSession(session, cap, in cfg1, log: null, out string sErr1), $"Started cadence session ({sErr1})");

            InputState inp = default;
            for (int f = 0; f < 65 && session->ShouldExit == 0; f++)
            {
                AgentCaptureSystem.ApplyInputForFrame(session, ref inp);
                if (f >= 5 && f < 15)
                {
                    Assert.True(inp.IsKeyDown(KeyCode.W), $"Out-of-order consecutive key_hold keeps W held continuously at frame {f}");
                }
                else if (f == 15)
                {
                    Assert.True(!inp.IsKeyDown(KeyCode.W) && inp.IsKeyReleased(KeyCode.W), "W released cleanly at frame 15 after consecutive holds");
                }

                FillTestPatternRgba(img, W, H, (byte)(f * 9));
                AgentCaptureSystem.PostRenderFrameHeadlessRgba(session, img, W, H, session->FixedDeltaTime);
            }

            Assert.Equal((byte)1, session->ShouldExit, "Cadence script exited cleanly");
            AgentCaptureSystem.StopSession(session);

            // Verify resized headless screenshot dimensions
            string resizedPath = Path.Combine(dir, "resized_shot.png");
            Assert.True(File.Exists(resizedPath), "Headless resized screenshot exists");
            ImageResult decShot = ImageResult.FromMemory(File.ReadAllBytes(resizedPath), ColorComponents.RedGreenBlueAlpha);
            Assert.Equal(32, decShot.Width, "Headless screenshot resized to requested width 32");
            Assert.Equal(18, decShot.Height, "Headless screenshot resized to requested height 18");

            // Verify paced video manifest: ~15 frames (exact 15 at 30fps for 0.5s), resized 48x28, 0.0s relative timestamp
            Assert.True(session->LastManifestPath.Length > 0 && File.Exists(session->LastManifestPath.ToString()), "Paced clip manifest exists");
            using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(session->LastManifestPath.ToString())))
            {
                int captured = doc.RootElement.GetProperty("frames_captured").GetInt32();
                Assert.Equal(15, captured, $"Expected 15 frames for 30fps x 0.5s at 60Hz (not 30 or 50), got {captured}");
                Assert.Equal(48, doc.RootElement.GetProperty("width").GetInt32(), "Headless video resized width 48");
                Assert.Equal(28, doc.RootElement.GetProperty("height").GetInt32(), "Headless video resized height 28");

                JsonElement framesArr = doc.RootElement.GetProperty("frames");
                Assert.True(framesArr.GetArrayLength() == 15, "Manifest lists all 15 frames");
                double t0 = framesArr[0].GetProperty("timestamp_seconds").GetDouble();
                double t1 = framesArr[1].GetProperty("timestamp_seconds").GetDouble();
                Assert.True(Math.Abs(t0) < 1e-4, $"First video frame timestamp must start at 0.0s (not session time 0.1667s), got {t0}");
                Assert.True(t1 > 0.025 && t1 < 0.045, $"Second video frame timestamp at ~1/30s (~0.0333s), got {t1}");
            }

            // 2. Failed CLI --record-video start (all recorder slots busy) increments VideosFailed and auto-exits without hanging
            string hogClip = Path.Combine(dir, "hog.mp4");
            VideoRecordOptions hogOpt = VideoRecordOptions.CreateDefault(hogClip.AsSpan(), fps: 10);
            VideoRecorderHandle hogHandle = CaptureSystem.StartVideoRecording(cap, in hogOpt);
            Assert.True(hogHandle.IsValid, "External recorder occupied the sole recorder slot");
            try
            {
                string[] failCliArgs = { "--record-video", "cli_blocked.mp4", "--capture-out", dir, "--deterministic-capture=false" };
                Assert.True(AgentCaptureSystem.ParseArgsAndEnv(failCliArgs, out AgentCaptureConfig failCliCfg, out _), "Parsed blocked CLI video args");
                Assert.True(AgentCaptureSystem.StartSession(session, cap, in failCliCfg, log: null, out _), "Started blocked CLI video session");
                Assert.Equal((byte)0, session->DeterministicMode, "StartSession honors explicit --deterministic-capture=false even with --record-video");

                for (int f = 0; f < 5 && session->ShouldExit == 0; f++)
                {
                    AgentCaptureSystem.PostRenderFrameHeadlessRgba(session, img, W, H, 1f / 60f);
                }

                Assert.Equal(1, session->VideosFailed, "Failed CLI video start incremented VideosFailed");
                Assert.Equal((byte)1, session->CliVideoCompleted, "Failed CLI video start set CliVideoCompleted");
                Assert.Equal((byte)1, session->ShouldExit, "Failed CLI video start auto-exited cleanly instead of hanging");
                AgentCaptureSystem.StopSession(session);
            }
            finally
            {
                CaptureSystem.CancelVideoRecording(cap, hogHandle);
                CaptureSystem.WaitForIdle(cap, 10000);
                while (CaptureSystem.PollCompleted(cap, out _))
                {
                }
            }

            // 3. Replay EOF advances InputState edges & releases held inputs cleanly (never repeats pressed edge forever)
            string eofRecPath = Path.Combine(dir, "eof_replay.brec");
            var eofRec = InputRecorder.Create(8, fixedTickHz: 60u);
            try
            {
                InputState recIn = default;
                recIn.BeginFrame();
                recIn.SetKey(KeyCode.W, true); // frame 0: W pressed
                InputReplaySystem.RecordFrame(ref eofRec, in recIn);

                recIn.BeginFrame();
                recIn.SetKey(KeyCode.W, true); // frame 1: W held
                InputReplaySystem.RecordFrame(ref eofRec, in recIn);

                Assert.True(InputReplaySystem.SaveToFile(in eofRec, eofRecPath), "Saved 2-frame replay for EOF test");
            }
            finally
            {
                eofRec.Dispose();
            }

            string[] eofArgs = { "--replay-input", eofRecPath, "--exit-after-frames", "5" };
            Assert.True(AgentCaptureSystem.ParseArgsAndEnv(eofArgs, out AgentCaptureConfig eofCfg, out _), "Parsed replay EOF args");
            Assert.True(AgentCaptureSystem.StartSession(session, cap, in eofCfg, log: null, out _), "Started replay EOF session");

            InputState eofIn = default;
            // Frame 0: pressed
            AgentCaptureSystem.ApplyInputForFrame(session, ref eofIn);
            Assert.True(eofIn.IsKeyPressed(KeyCode.W) && eofIn.IsKeyDown(KeyCode.W), "Replay frame 0: W pressed");

            // Frame 1: held
            AgentCaptureSystem.ApplyInputForFrame(session, ref eofIn);
            Assert.True(!eofIn.IsKeyPressed(KeyCode.W) && eofIn.IsKeyDown(KeyCode.W), "Replay frame 1: W held");

            // Frame 2 (EOF): edges advanced & held key released cleanly
            AgentCaptureSystem.ApplyInputForFrame(session, ref eofIn);
            Assert.True(!eofIn.IsKeyDown(KeyCode.W) && eofIn.IsKeyReleased(KeyCode.W) && !eofIn.IsKeyPressed(KeyCode.W), "Replay EOF frame 2: W released cleanly");

            // Frame 3 (EOF + 1): release edge cleared, no stuck state
            AgentCaptureSystem.ApplyInputForFrame(session, ref eofIn);
            Assert.True(!eofIn.IsKeyDown(KeyCode.W) && !eofIn.IsKeyReleased(KeyCode.W) && !eofIn.IsKeyPressed(KeyCode.W), "Replay EOF+1 frame 3: edges cleared");

            AgentCaptureSystem.StopSession(session);
        }
        finally
        {
            AgentCaptureSystem.StopSession(session);
            CaptureSystem.Stop(cap);
            CaptureSystem.ClearFfmpegOverrideForTest();
            NativeMemoryTracker.AlignedFree(img, imgBytes);
            arena.Dispose();
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after AgentTestSession cadence & edge-case tests");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after AgentTestSession cadence & edge-case tests");
    }

    private static void TestGpuReadbackAndCaptureEndToEnd()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string dir = CreateTempTestDir("gpu_capture");
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 4 * 1024 * 1024, 4 * 1024 * 1024, 512 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 256);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var bundleId = BundleId.Create(9, 1);

        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        CaptureSystemState* cap = alloc.Persistent.Alloc<CaptureSystemState>(1, 64);
        PlatformWindow window = default;
        GpuContext* gpu = null;

        CaptureSystem.SetFfmpegOverrideForTest(forceAbsent: true);

        try
        {
            LogSystem.Start(log, ref alloc.Persistent, directoryOverride: Path.Combine(dir, "logs"), minLevel: LogLevel.Info, hookExceptions: false);
            CaptureSystem.Start(cap, ref alloc.Persistent, log: log);

            window = PlatformSystem.InitWindow("BringEngine Capture GPU Test", 320, 180, hidden: true, log: log);
            gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
            GpuSystem.Init(gpu, window.Window, ref alloc.Persistent, ref world.Assets, debugMode: false, log: log);
            ShaderSystem.CompileBuiltinShaders(ref *gpu, log: log);

            var boxSpec = GlbBuilder.CreateBoxSpec(new Vec3(1.6f, 1.6f, 1.6f), ColorF.Cyan);
            byte[] boxGlb = GlbBuilder.BuildGlb(in boxSpec, includeDemoAnimation: false);
            GltfHandle boxGltf = GltfLoader.LoadFromMemory(boxGlb, null, ref bundleArena, ref alloc.Scratch, ref world.Assets, ref world.Animations, bundleId, StringId.Hash("cap_cube"));
            GltfLoader.Instantiate(ref world, ref alloc.Scratch, boxGltf, Vec3.Zero, Quat.FromAxisAngle(Vec3.UnitY, 0.5f), Vec3.One);

            CameraHandle camH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(0f, 1.2f, 4.2f), Vec3.Zero, 55f);
            CameraSystem.SetClearColor(ref world.Cameras, camH, new ColorF(0.12f, 0.16f, 0.24f, 1f));

            // 1. Render into SceneColorTexture (non-captureToOffscreen path!) and verify live ReadRenderedFrameRgba works!
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 320, 180);
            BatchRenderer.RenderFrame(
                ref *gpu,
                ref world,
                ref alloc,
                SceneLighting.Default,
                PostFxSettings.Disabled,
                captureToOffscreen: false,
                presentToSwapchain: false,
                overrideTargetWidth: 320u,
                overrideTargetHeight: 180u);

            Assert.True(gpu->LastRenderedColorTexture == gpu->SceneColorTexture, "LastRenderedColorTexture tracks SceneColorTexture");

            nuint nativeBytes = 320u * 180u * 4u;
            byte* readBuf = (byte*)NativeMemoryTracker.AlignedAlloc(nativeBytes, 64);
            try
            {
                // Native resolution readback (direct download path)
                Assert.True(GpuSystem.ReadRenderedFrameRgba(ref *gpu, readBuf, nativeBytes, 0u, 0u, out uint rw, out uint rh), "Native SceneColorTexture readback succeeded");
                Assert.Equal(320u, rw, "Readback native width");
                Assert.Equal(180u, rh, "Readback native height");

                // Center pixel hits cyan cube; corner pixel hits dark blue clear color
                int centerOff = (90 * 320 + 160) * 4;
                int cornerOff = (4 * 320 + 4) * 4;
                int centerLuma = readBuf[centerOff] + readBuf[centerOff + 1] + readBuf[centerOff + 2];
                int cornerLuma = readBuf[cornerOff] + readBuf[cornerOff + 1] + readBuf[cornerOff + 2];
                Assert.True(centerLuma > cornerLuma + 60, $"Rendered cube visibly brighter than background (center={centerLuma}, corner={cornerLuma})");

                // Scaled down readback (160x90 — exercises GPU BlitGPUTexture -> R8G8B8A8Unorm path!)
                Assert.True(GpuSystem.ReadRenderedFrameRgba(ref *gpu, readBuf, nativeBytes, 160u, 90u, out uint sw, out uint sh), "GPU-scaled readback succeeded");
                Assert.Equal(160u, sw, "Scaled readback width");
                Assert.Equal(90u, sh, "Scaled readback height");

                // Verify zero-GC on repeated native GPU readback after resources are warmed
                long gcBefore = GC.GetAllocatedBytesForCurrentThread();
                bool okGc = GpuSystem.ReadRenderedFrameRgba(ref *gpu, readBuf, nativeBytes, 160u, 90u, out _, out _);
                long gcAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert.True(okGc, "Zero-GC scaled readback succeeded");
                Assert.Equal(0L, gcAfter - gcBefore, "GpuSystem.ReadRenderedFrameRgba allocates 0 GC bytes");
            }
            finally
            {
                NativeMemoryTracker.AlignedFree(readBuf, nativeBytes);
            }

            // 2. Async GPU screenshot + fallback video clip from rendered GPU frames
            string asyncPng = Path.Combine(dir, "gpu_async_shot.png");
            CaptureRequestHandle shotH = CaptureSystem.CaptureScreenshotAsync(cap, ref *gpu, asyncPng.AsSpan(), desiredWidth: 320u, desiredHeight: 180u);
            Assert.True(shotH.IsValid, "GPU async screenshot handle valid");

            string gpuVid = Path.Combine(dir, "gpu_clip.mp4");
            VideoRecordOptions vopt = VideoRecordOptions.CreateDefault(gpuVid.AsSpan(), fps: 30, maxDurationSeconds: 0.2f, width: 160u, height: 90u);
            vopt.ContactSheetColumns = 3;
            vopt.ContactSheetTileWidth = 160;
            vopt.ContactSheetTileHeight = 90;
            VideoRecorderHandle vidH = CaptureSystem.StartVideoRecording(cap, in vopt);
            Assert.True(vidH.IsValid, "GPU video recorder handle valid");

            for (int f = 0; f < 8; f++)
            {
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 30f, 320, 180);
                BatchRenderer.RenderFrame(
                    ref *gpu,
                    ref world,
                    ref alloc,
                    SceneLighting.Default,
                    PostFxSettings.Disabled,
                    captureToOffscreen: false,
                    presentToSwapchain: false,
                    overrideTargetWidth: 320u,
                    overrideTargetHeight: 180u);
                CaptureSystem.CaptureVideoFrame(cap, vidH, ref *gpu, 1f / 30f);
            }

            CaptureSystem.StopVideoRecording(cap, vidH);
            Assert.True(CaptureSystem.WaitForIdle(cap, 15000), "GPU capture worker flushed");

            bool gotShot = false;
            bool gotVid = false;
            while (CaptureSystem.PollCompleted(cap, out CaptureResult res))
            {
                if (res.RequestHandle == shotH && res.IsSuccess)
                {
                    gotShot = true;
                }

                if (res.RecorderHandle == vidH && res.IsSuccess)
                {
                    Assert.True(res.FramesCaptured >= 4, $"Captured >=4 GPU video frames, got {res.FramesCaptured}");
                    Assert.True(File.Exists(res.ContactSheetPath.ToString()), "GPU fallback contact sheet exists");
                    Assert.True(File.Exists(res.ManifestPath.ToString()), "GPU capture_manifest.json exists");
                    gotVid = true;
                }
            }

            Assert.True(gotShot, "GPU async PNG screenshot completed");
            Assert.True(gotVid, "GPU video fallback completed");
            Assert.True(File.Exists(asyncPng), "GPU async PNG file exists");

            ImageResult decShot = ImageResult.FromMemory(File.ReadAllBytes(asyncPng), ColorComponents.RedGreenBlueAlpha);
            Assert.Equal(320, decShot.Width, "GPU async PNG decoded width");
            Assert.Equal(180, decShot.Height, "GPU async PNG decoded height");
        }
        finally
        {
            CaptureSystem.Stop(cap);
            CaptureSystem.ClearFfmpegOverrideForTest();
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            if (gpu != null)
            {
                GpuSystem.Dispose(ref *gpu, ref world.Assets);
            }

            PlatformSystem.Shutdown(ref window);
            LogSystem.Stop(log);
            bundleArena.Dispose();
            alloc.Dispose();
            DeleteDirSafe(dir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after full GPU capture test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after full GPU capture test");
    }
}
