using System;
using System.IO;
using BringEngine.Core.Memory;

namespace BringEditor;

public static class Program
{
    public static int Main(string[] args)
    {
        if (!TryParseArgs(args, out EditorLaunchOptions options, out string error))
        {
            Console.Error.WriteLine($"BringEditor argument error: {error}");
            PrintHelp();
            return 1;
        }

        if (options.ShowHelp)
        {
            PrintHelp();
            return 0;
        }

        if (options.Headless)
        {
            return EditorApp.RunHeadlessSelfTest();
        }

        var app = new EditorApp(options);
        int exitCode = app.RunInteractiveOrVerifyRender();

        if (options.VerifyRender && NativeMemoryTracker.LiveBytes != 0L)
        {
            Console.Error.WriteLine($"[BringEditor --verify-render] FAIL: NativeMemoryTracker.LiveBytes = {NativeMemoryTracker.LiveBytes} (expected 0).");
            return 5;
        }

        return exitCode;
    }

    private static bool TryParseArgs(string[] args, out EditorLaunchOptions options, out string error)
    {
        options = new EditorLaunchOptions();
        error = string.Empty;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "--help" or "-h")
            {
                options.ShowHelp = true;
                return true;
            }

            if (a == "--headless")
            {
                options.Headless = true;
            }
            else if (a == "--verify-render")
            {
                options.VerifyRender = true;
            }
            else if (a == "--project")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--project requires a directory path.";
                    return false;
                }

                options.ProjectDir = args[++i];
            }
            else if (a == "--open")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--open requires a file path.";
                    return false;
                }

                options.OpenFile = args[++i];
            }
            else if (a == "--add-scene")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--add-scene requires a level file path.";
                    return false;
                }

                options.AdditiveScenes.Add(args[++i]);
            }
            else if (a == "--workspace")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--workspace requires one of: level, vfx, ui.";
                    return false;
                }

                string ws = args[++i];
                if (ws.Equals("vfx", StringComparison.OrdinalIgnoreCase) || ws.Equals("look", StringComparison.OrdinalIgnoreCase))
                {
                    options.InitialWorkspace = EditorWorkspaceKind.VfxLook;
                    options.ExplicitWorkspace = true;
                }
                else if (ws.Equals("level", StringComparison.OrdinalIgnoreCase))
                {
                    options.InitialWorkspace = EditorWorkspaceKind.Level;
                    options.ExplicitWorkspace = true;
                }
                else if (ws.Equals("ui", StringComparison.OrdinalIgnoreCase))
                {
                    options.InitialWorkspace = EditorWorkspaceKind.Ui;
                    options.ExplicitWorkspace = true;
                }
                else
                {
                    error = $"Unknown workspace '{ws}' (expected level, vfx, or ui).";
                    return false;
                }
            }
            else if (a == "--game-exe")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--game-exe requires an executable path.";
                    return false;
                }

                options.GameExePath = args[++i];
            }
            else if (a == "--out")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--out requires a directory path.";
                    return false;
                }

                options.VerifyOutDir = args[++i];
            }
            else
            {
                error = $"Unrecognized argument '{a}'.";
                return false;
            }
        }

        // Auto-select workspace from --open extension or --add-scene if --workspace wasn't explicitly set
        if (!options.ExplicitWorkspace)
        {
            if (!string.IsNullOrWhiteSpace(options.OpenFile))
            {
                string name = Path.GetFileName(options.OpenFile);
                if (name.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
                {
                    options.InitialWorkspace = EditorWorkspaceKind.VfxLook;
                }
                else if (name.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase))
                {
                    options.InitialWorkspace = EditorWorkspaceKind.Ui;
                }
                else if (name.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
                {
                    options.InitialWorkspace = EditorWorkspaceKind.Level;
                }
            }
            else if (options.AdditiveScenes.Count > 0)
            {
                options.InitialWorkspace = EditorWorkspaceKind.Level;
            }
        }

        return true;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Bring Editor — Cross-Platform Visual Authoring Studio for Bring Engine");
        Console.WriteLine("Usage: BringEditor [options]");
        Console.WriteLine("  --project <dir>         Project root directory to scan and watch (default: cwd)");
        Console.WriteLine("  --open <file>           Open .vfx.json, .look.json, .blevel.json, or .ui.json on startup");
        Console.WriteLine("  --add-scene <file>      Open an additional .blevel.json scene additively (repeatable)");
        Console.WriteLine("  --workspace <kind>      Initial workspace: level | vfx | ui (default: level)");
        Console.WriteLine("  --game-exe <path>       Optional target game executable for Tools -> Launch Game");
        Console.WriteLine("  --headless              Run deterministic non-GPU self-test across all 3 workspaces");
        Console.WriteLine("  --verify-render         Render studio UI + live viewport offscreen and verify pixels");
        Console.WriteLine("  --out <dir>             Output directory for --verify-render (writes editor_verify.png)");
        Console.WriteLine("  -h, --help              Show this help message");
    }
}
