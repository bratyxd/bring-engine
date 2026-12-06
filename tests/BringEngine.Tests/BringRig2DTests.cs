using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using BringEngine.Assets;
using BringEngine.Assets.Packing;
using BringEngine.Core.Handles;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.World;
using StbImageWriteSharp;

namespace BringEngine.Tests;

public static unsafe class BringRig2DTests
{
    public static void RunAll()
    {
        Console.WriteLine("=== BringRig2D CLI End-to-End & Regression Tests ===");
        Assert.Run("BringRig2D_AllSixCommands_EdgeImages_AutoMeshFallback_AndStrictCliValidation", &TestBringRig2DCliEndToEnd);
    }

    private static void TestBringRig2DCliEndToEnd()
    {
        string? rig2dDll = FindBringRig2DDll();
        if (rig2dDll == null)
        {
            Assert.True(!IsCiEnvironment(), "WS10-02: BringRig2D.dll must be built when running BringEngine.Tests in CI");
            Console.WriteLine("  [SKIP] BringRig2D.dll not found in sibling build output (non-CI local run).");
            return;
        }

        NativeMemoryTracker.ResetStatsForTest();
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"bring_rig2d_cli_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);

        try
        {
            // 1. template command
            string tplPath = Path.Combine(tmpRoot, "hero_template.rig2d.json");
            Assert.Equal(0, RunCli(rig2dDll, $"template --type biped --name hero_tpl --out \"{tplPath}\""), "BringRig2D template exits 0");
            Assert.True(File.Exists(tplPath) && new FileInfo(tplPath).Length > 100, "BringRig2D template wrote non-empty .rig2d.json");

            // 2. prep command (chroma-key green screen + 1x1 + all-transparent + all-opaque edge PNGs)
            string prepInDir = Path.Combine(tmpRoot, "prep_in");
            string prepOutDir = Path.Combine(tmpRoot, "prep_out");
            Directory.CreateDirectory(prepInDir);
            Directory.CreateDirectory(prepOutDir);

            string greenIn = Path.Combine(prepInDir, "part_green.png");
            WriteGreenScreenSquarePng(greenIn, 32, 32);
            string manifestPath = Path.Combine(tmpRoot, "prep_manifest.json");
            Assert.Equal(0, RunCli(rig2dDll, $"prep --input \"{greenIn}\" --output \"{Path.Combine(prepOutDir, "part_green.png")}\" --key green --manifest \"{manifestPath}\""), "BringRig2D prep green-screen exits 0");
            Assert.True(File.Exists(Path.Combine(prepOutDir, "part_green.png")), "BringRig2D prep created keyed PNG");
            Assert.True(File.Exists(manifestPath), "BringRig2D prep created manifest JSON");

            string oneByOneIn = Path.Combine(prepInDir, "one_by_one.png");
            WriteSolidPng(oneByOneIn, 1, 1, 200, 120, 60, 255);
            Assert.Equal(0, RunCli(rig2dDll, $"prep --input \"{oneByOneIn}\" --output \"{Path.Combine(prepOutDir, "one_by_one.png")}\" --key none"), "BringRig2D prep 1x1 PNG exits 0");

            string allTransIn = Path.Combine(prepInDir, "all_transparent.png");
            WriteSolidPng(allTransIn, 16, 16, 0, 0, 0, 0);
            Assert.Equal(0, RunCli(rig2dDll, $"prep --input \"{allTransIn}\" --output \"{Path.Combine(prepOutDir, "all_transparent.png")}\" --key auto"), "BringRig2D prep all-transparent PNG exits 0");

            string allOpaqueIn = Path.Combine(prepInDir, "all_opaque.png");
            WriteSolidPng(allOpaqueIn, 16, 16, 180, 90, 40, 255);
            Assert.Equal(0, RunCli(rig2dDll, $"prep --input \"{allOpaqueIn}\" --output \"{Path.Combine(prepOutDir, "all_opaque.png")}\" --key #00FF00"), "BringRig2D prep all-opaque PNG with #RRGGBB key exits 0");

            // 3. mesh -> validate (including WS9-05 all-transparent PNG empty-keptTris fallback!)
            string rigDir = Path.Combine(tmpRoot, "rig_pkg");
            string partsDir = Path.Combine(rigDir, "parts");
            Directory.CreateDirectory(partsDir);
            WriteOpaqueCirclePng(Path.Combine(partsDir, "body.png"), 48, 48);
            WriteSolidPng(Path.Combine(partsDir, "empty_part.png"), 32, 32, 0, 0, 0, 0);

            string rigJsonPath = Path.Combine(rigDir, "cli_rig.rig2d.json");
            const string RigJson = """
            {
              "name": "cli_rig",
              "pixelsPerUnit": 100,
              "origin": [0, 0],
              "size": [128, 128],
              "bones": [
                { "name": "root", "x": 0, "y": 0 },
                { "name": "torso", "parent": "root", "x": 0, "y": 24, "length": 48 }
              ],
              "slots": [
                { "name": "body_slot", "bone": "torso", "attachment": "body_mesh" },
                { "name": "empty_slot", "bone": "torso", "attachment": "empty_mesh" }
              ],
              "skins": {
                "default": {
                  "body_slot": {
                    "body_mesh": {
                      "type": "mesh",
                      "image": "parts/body",
                      "x": 0,
                      "y": 24,
                      "width": 48,
                      "height": 48,
                      "autoMesh": { "bones": ["root", "torso"] }
                    }
                  },
                  "empty_slot": {
                    "empty_mesh": {
                      "type": "mesh",
                      "image": "parts/empty_part",
                      "x": 0,
                      "y": 24,
                      "width": 32,
                      "height": 32,
                      "autoMesh": { "bones": ["torso"] }
                    }
                  }
                }
              },
              "animations": {
                "idle": {
                  "duration": 0.5,
                  "bones": {
                    "torso": {
                      "rotate": [
                        { "time": 0.0, "value": -5 },
                        { "time": 0.25, "value": 5 },
                        { "time": 0.5, "value": -5 }
                      ]
                    }
                  }
                }
              }
            }
            """;
            File.WriteAllText(rigJsonPath, RigJson, new UTF8Encoding(false));

            string meshedRigPath = Path.Combine(rigDir, "cli_rig_meshed.rig2d.json");
            Assert.Equal(0, RunCli(rig2dDll, $"mesh --rig \"{rigJsonPath}\" --images \"{rigDir}\" --density 16 --out \"{meshedRigPath}\""), "BringRig2D mesh exits 0 (incl. all-transparent empty-keptTris fallback)");
            Assert.True(File.Exists(meshedRigPath), "BringRig2D mesh produced meshed rig JSON");

            // WS9-05: validate checks winding order (0 inverted triangles!) on both normal and all-transparent auto-meshed parts
            Assert.Equal(0, RunCli(rig2dDll, $"validate --rig \"{meshedRigPath}\" --images \"{rigDir}\""), "WS9-05: BringRig2D validate passes with 0 inverted triangles");

            // 4. render command (clean, overlay, weights, strip, GIF)
            string renderOutDir = Path.Combine(tmpRoot, "render_out");
            Assert.Equal(0, RunCli(rig2dDll, $"render --rig \"{meshedRigPath}\" --images \"{rigDir}\" --out \"{renderOutDir}\" --width 128 --height 128 --frames 4 --fps 10 --clean --overlay --weights --strip --gif"), "BringRig2D render exits 0");

            Assert.True(File.Exists(Path.Combine(renderOutDir, "bind_pose.png")), "render produced bind_pose.png");
            Assert.True(File.Exists(Path.Combine(renderOutDir, "bind_pose_overlay.png")), "render produced bind_pose_overlay.png");
            Assert.True(File.Exists(Path.Combine(renderOutDir, "mesh_weights.png")), "render produced mesh_weights.png");
            Assert.True(File.Exists(Path.Combine(renderOutDir, "strip_idle.png")), "render produced strip_idle.png");

            string gifPath = Path.Combine(renderOutDir, "preview_idle.gif");
            Assert.True(File.Exists(gifPath), "render produced preview_idle.gif");
            byte[] gifBytes = File.ReadAllBytes(gifPath);
            Assert.True(gifBytes.Length > 32, "GIF file non-trivial");
            Assert.Equal("GIF89a", Encoding.ASCII.GetString(gifBytes, 0, 6), "GIF has valid GIF89a header");
            Assert.Equal((byte)0x3B, gifBytes[gifBytes.Length - 1], "GIF ends with valid 0x3B trailer");

            // 5. pack command -> verify .bpack loads cleanly into EngineWorld with 0 native leaks
            File.Delete(rigJsonPath);
            File.Move(meshedRigPath, rigJsonPath);
            string packPath = Path.Combine(tmpRoot, "cli_rig.bpack");
            Assert.Equal(0, RunCli(rig2dDll, $"pack --input \"{rigDir}\" --output \"{packPath}\" --compression lz4 --atlas-compression auto --max-atlas 1024 --padding 2"), "BringRig2D pack exits 0");
            Assert.True(File.Exists(packPath) && new FileInfo(packPath).Length > 64, "BringRig2D pack produced valid .bpack");

            var alloc = EngineAllocators.Create(4 * 1024 * 1024, 256 * 1024, 1 * 1024 * 1024, 128 * 1024);
            var bundleArena = LinearArena.Create(2 * 1024 * 1024);
            var bundleId = BundleId.Create(1, 1);
            try
            {
                var world = EngineWorld.Create(ref alloc.Persistent, 64, 32);
                int count = AssetPackLoader.LoadIntoBundle(packPath, ref bundleArena, ref alloc.Scratch, ref world, bundleId);
                Assert.True(count >= 2, "Loaded packed rig + atlas from BringRig2D .bpack");
                Assert.True(Rig2DSystem.FindAsset(in world.Rigs, "cli_rig").IsValid, "Rig2D asset found after BringRig2D pack round-trip");
                Rig2DSystem.UnregisterByBundle(ref world.Rigs, bundleId);
                AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            }
            finally
            {
                bundleArena.Dispose();
                alloc.Dispose();
            }

            // 6. Strict CLI validation (WS9-01 & WS9-02): invalid options & flag-as-value return exit 2
            Assert.Equal(2, RunCli(rig2dDll, "unknown_cmd"), "Unknown command returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"render --rig \"{rigJsonPath}\" --out \"{renderOutDir}\" --width 0"), "WS9-01: render --width 0 returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"render --rig \"{rigJsonPath}\" --out \"{renderOutDir}\" --width 9000"), "WS9-01: render --width 9000 returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"render --rig \"{rigJsonPath}\" --out \"{renderOutDir}\" --height -1"), "WS9-01: render --height -1 returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"render --rig \"{rigJsonPath}\" --out \"{renderOutDir}\" --frames 0"), "WS9-01: render --frames 0 returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"render --rig \"{rigJsonPath}\" --out \"{renderOutDir}\" --fps 0"), "WS9-01: render --fps 0 returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"prep --input \"{greenIn}\" --output \"{Path.Combine(prepOutDir, "bad.png")}\" --key invalid_key"), "WS9-02: prep invalid --key returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"pack --input \"{rigDir}\" --output \"{packPath}\" --compression bogus"), "WS9-02: pack invalid --compression returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"pack --input \"{rigDir}\" --output \"{packPath}\" --atlas-compression bogus"), "WS9-02: pack invalid --atlas-compression returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"pack --input \"{rigDir}\" --output \"{packPath}\" --max-atlas 0"), "WS9-02: pack --max-atlas 0 returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, $"pack --input \"{rigDir}\" --output \"{packPath}\" --padding -1"), "WS9-02: pack --padding -1 returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, "prep --input --output foo.png"), "WS9-02: flag-as-value (--input --output) returns exit 2");
            Assert.Equal(2, RunCli(rig2dDll, "pack --input -o out.bpack"), "WS9-02: short flag-as-value (--input -o) returns exit 2");
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
            {
                Directory.Delete(tmpRoot, recursive: true);
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native memory leaks after BringRig2D CLI tests");
    }

    private static bool IsCiEnvironment()
    {
        return string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindBringRig2DDll()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "tools", "BringRig2D", "bin", "Release", "net10.0", "BringRig2D.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "tools", "BringRig2D", "bin", "Debug", "net10.0", "BringRig2D.dll")),
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        return null;
    }

    private static int RunCli(string dllPath, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{dllPath}\" {args}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30000))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            proc.WaitForExit();
        }

        Task.WaitAll(outTask, errTask);
        return proc.ExitCode;
    }

    private static void WriteSolidPng(string path, int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            rgba[i * 4 + 0] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = b;
            rgba[i * 4 + 3] = a;
        }

        using var fs = File.Create(path);
        var writer = new ImageWriter();
        writer.WritePng(rgba, w, h, ColorComponents.RedGreenBlueAlpha, fs);
    }

    private static void WriteGreenScreenSquarePng(string path, int w, int h)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool inside = x >= w / 4 && x < (w * 3) / 4 && y >= h / 4 && y < (h * 3) / 4;
                rgba[o + 0] = inside ? (byte)220 : (byte)0;
                rgba[o + 1] = inside ? (byte)70 : (byte)255;
                rgba[o + 2] = inside ? (byte)45 : (byte)0;
                rgba[o + 3] = 255;
            }
        }

        using var fs = File.Create(path);
        var writer = new ImageWriter();
        writer.WritePng(rgba, w, h, ColorComponents.RedGreenBlueAlpha, fs);
    }

    private static void WriteOpaqueCirclePng(string path, int w, int h)
    {
        byte[] rgba = new byte[w * h * 4];
        float cx = (w - 1) * 0.5f;
        float cy = (h - 1) * 0.5f;
        float rad = MathF.Min(w, h) * 0.35f;
        float radSq = rad * rad;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float dx = x - cx;
                float dy = y - cy;
                int o = (y * w + x) * 4;
                if (dx * dx + dy * dy <= radSq)
                {
                    rgba[o + 0] = 190;
                    rgba[o + 1] = 130;
                    rgba[o + 2] = 90;
                    rgba[o + 3] = 255;
                }
            }
        }

        using var fs = File.Create(path);
        var writer = new ImageWriter();
        writer.WritePng(rgba, w, h, ColorComponents.RedGreenBlueAlpha, fs);
    }
}
