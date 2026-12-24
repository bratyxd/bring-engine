using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Input;

namespace BringEngine.Tests;

public static unsafe class EditorNumericInputTests
{
    public static void RunAll()
    {
        Console.WriteLine("=== Keyboard Numeric Input & BringEditor Regression Tests ===");
        Assert.Run("BringEngine_InputState_NumericKeysAndUtf8TextInput_ZeroGcAndZeroLeaks", &TestBringEngineNumericInputPipeline);
        Assert.Run("BringEditor_Headless_KeyboardNumericInput_EndToEnd", &TestBringEditorHeadlessNumericInput);
    }

    private static void TestBringEngineNumericInputPipeline()
    {
        NativeMemoryTracker.ResetStatsForTest();
        InputState input = default;

        // 1. Verify top-row digits, numpad digits, decimal/minus/enter, and editing/navigation keycodes
        KeyCode[] numericKeys =
        {
            KeyCode.Num0, KeyCode.Num1, KeyCode.Num2, KeyCode.Num3, KeyCode.Num4,
            KeyCode.Num5, KeyCode.Num6, KeyCode.Num7, KeyCode.Num8, KeyCode.Num9,
            KeyCode.Kp0, KeyCode.Kp1, KeyCode.Kp2, KeyCode.Kp3, KeyCode.Kp4,
            KeyCode.Kp5, KeyCode.Kp6, KeyCode.Kp7, KeyCode.Kp8, KeyCode.Kp9,
            KeyCode.KpPeriod, KeyCode.KpMinus, KeyCode.KpPlus, KeyCode.KpEnter,
            KeyCode.Minus, KeyCode.Period, KeyCode.Return, KeyCode.Escape,
            KeyCode.Backspace, KeyCode.Delete, KeyCode.Left, KeyCode.Right,
            KeyCode.Home, KeyCode.End, KeyCode.Tab,
        };

        input.BeginFrame();
        for (int i = 0; i < numericKeys.Length; i++)
        {
            input.SetKey(numericKeys[i], true);
        }

        for (int i = 0; i < numericKeys.Length; i++)
        {
            Assert.True(input.IsKeyPressed(numericKeys[i]), $"KeyCode {numericKeys[i]} reports Pressed on frame 1");
            Assert.True(input.IsKeyDown(numericKeys[i]), $"KeyCode {numericKeys[i]} reports Down on frame 1");
        }

        // 2. Verify UTF-8 numeric string text input round-trip (negative decimals, integers, and scientific notation)
        input.AppendTextInputUtf8("-128.75"u8);
        Assert.True(input.HasTextInput, "InputState.HasTextInput is true after UTF-8 numeric append");

        Span<char> decoded = stackalloc char[InputState.MaxTextInputBytes];
        int charCount = input.CopyTextInputChars(decoded);
        Assert.Equal(7, charCount, "UTF-8 numeric string '-128.75' decodes to 7 chars");
        Assert.True(decoded.Slice(0, charCount).SequenceEqual("-128.75"), "Decoded numeric text matches '-128.75'");

        // 3. Verify 0-GC hot-path numeric text & key polling
        Span<byte> utf8Out = stackalloc byte[InputState.MaxTextInputBytes];
        ReadOnlySpan<byte> sample = "-42.5"u8;

        // Warm-up iteration before measuring GC bytes
        input.BeginFrame();
        input.SetKey(KeyCode.Kp5, true);
        input.AppendTextInputUtf8(sample);
        _ = input.CopyTextInputUtf8(utf8Out);
        _ = input.CopyTextInputChars(decoded);

        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++)
        {
            input.BeginFrame();
            input.SetKey(numericKeys[i % 20], true);
            input.AppendTextInputUtf8(sample);
            int b = input.CopyTextInputUtf8(utf8Out);
            int c = input.CopyTextInputChars(decoded);
            if (b != 5 || c != 5)
            {
                Assert.True(false, "Numeric text copy returned unexpected byte/char length in hot loop");
            }
        }

        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, gcAfter - gcBefore, "InputState numeric key & UTF-8 text hot loop allocates 0 managed bytes");
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "InputState numeric input test leaves 0 native bytes");
    }

    private static void TestBringEditorHeadlessNumericInput()
    {
        string? editorDll = FindBringEditorDll();
        if (editorDll == null)
        {
            Assert.True(!IsCiEnvironment(), "BringEditor.dll must be built when running BringEngine.Tests in CI");
            Console.WriteLine("  [SKIP] BringEditor.dll not found in sibling build output (non-CI local run).");
            return;
        }

        int exitCode = RunBringEditorHeadless(editorDll, out string stdout, out string stderr);
        if (exitCode != 0)
        {
            Console.Error.WriteLine($"[EditorNumericInputTests] BringEditor --headless stderr:\n{stderr}");
        }

        Assert.Equal(0, exitCode, "BringEditor --headless exits 0");
        Assert.True(
            stdout.Contains("Numeric keyboard input self-test PASSED.", StringComparison.Ordinal),
            "BringEditor --headless executed and passed keyboard numeric input self-tests");
        Assert.True(
            stdout.Contains("Hierarchy parent collapse/expand self-test PASSED", StringComparison.Ordinal),
            "BringEditor --headless executed and passed Hierarchy parent collapse/expand self-tests");
        Assert.True(
            stdout.Contains("Hierarchical show/hide visibility self-test PASSED", StringComparison.Ordinal),
            "BringEditor --headless executed and passed Hierarchical show/hide visibility self-tests");
        Assert.True(
            stdout.Contains("NativeMemoryTracker.LiveBytes == 0 (0 leaks).", StringComparison.Ordinal),
            "BringEditor --headless reported 0 native memory leaks");
    }

    private static bool IsCiEnvironment()
    {
        string? ci = Environment.GetEnvironmentVariable("CI");
        string? gha = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        return string.Equals(ci, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(gha, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindBringEditorDll()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
        {
            string rel = Path.Combine(dir.FullName, "tools", "BringEditor", "bin", "Release", "net10.0", "BringEditor.dll");
            if (File.Exists(rel))
            {
                return rel;
            }

            string dbg = Path.Combine(dir.FullName, "tools", "BringEditor", "bin", "Debug", "net10.0", "BringEditor.dll");
            if (File.Exists(dbg))
            {
                return dbg;
            }
        }

        return null;
    }

    private static int RunBringEditorHeadless(string dllPath, out string stdout, out string stderr)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{dllPath}\" --headless",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(60000))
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
        stdout = outTask.Result;
        stderr = errTask.Result;
        return proc.ExitCode;
    }
}
