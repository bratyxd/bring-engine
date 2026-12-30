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
        Assert.Run("AgentCaptureSystem_CliAndEnvVarParsing_PrecedenceAndErrors", &TestCliAndEnvParsing);
        Assert.Run("AgentCaptureSystem_JsonScriptParsing_AllActionsAndErrorHandling", &TestScriptJsonParsing);
        Assert.Run("CaptureSystem_Zone1AsyncLifecycle_ScreenshotsCancelFallbackVideoAndZeroGc", &TestCaptureSystemZone1LifecycleAndZeroGc);
        Assert.Run("AgentTestSession_HeadlessEndToEndScriptCaptureAndReplay_ZeroLeak", &TestAgentSessionHeadlessEndToEnd);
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
            Assert.True(!PngEncoder.TryReadPngHeader(new byte[16], out _, out _, out _, out _), "Short buffer fails PNG header check");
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

                if (f >= 15 && f < 40)
                {
                    live.SetGamepadConnected(0, true, 77u);
                    live.SetGamepadButton(0, GamepadButton.South, f >= 18 && f < 24);
                    live.SetGamepadAxis(0, GamepadAxis.LeftX, (f - 25) * 0.04f);
                    live.SetGamepadAxis(0, GamepadAxis.RightTrigger, 0.75f);
                }
                else if (f == 40)
                {
                    live.SetGamepadConnected(0, false, 0u);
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
