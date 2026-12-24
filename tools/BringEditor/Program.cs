using System;
using System.Globalization;
using System.IO;
using BringEditor.Core;
using BringEngine.Assets.Data;
using BringEngine.Core.Memory;
using BringEngine.Core.Storage;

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
            if (!string.IsNullOrWhiteSpace(options.ProjectFilePath))
            {
                Console.WriteLine($"[BringEditor --headless] Loaded project '{options.ProjectName}' from '{options.ProjectFilePath}'.");
            }

            return EditorApp.RunHeadlessSelfTest(options);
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

    internal static bool TryParseArgs(string[] args, out EditorLaunchOptions options, out string error)
    {
        options = new EditorLaunchOptions();
        error = string.Empty;

        string? positionalArg = null;
        string? explicitProjectDir = null;
        string? explicitOpenFile = null;
        string? explicitGameExe = null;
        bool explicitWorkspace = false;
        EditorWorkspaceKind explicitWorkspaceKind = EditorWorkspaceKind.Level;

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

                explicitProjectDir = args[++i];
            }
            else if (a == "--open")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--open requires a file path.";
                    return false;
                }

                explicitOpenFile = args[++i];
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
                    explicitWorkspaceKind = EditorWorkspaceKind.VfxLook;
                    explicitWorkspace = true;
                }
                else if (ws.Equals("level", StringComparison.OrdinalIgnoreCase))
                {
                    explicitWorkspaceKind = EditorWorkspaceKind.Level;
                    explicitWorkspace = true;
                }
                else if (ws.Equals("ui", StringComparison.OrdinalIgnoreCase))
                {
                    explicitWorkspaceKind = EditorWorkspaceKind.Ui;
                    explicitWorkspace = true;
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

                explicitGameExe = args[++i];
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
            else if (a == "--verify-width")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int vw))
                {
                    error = "--verify-width requires an integer pixel width (640..3840).";
                    return false;
                }

                options.VerifyWidth = Math.Clamp(vw, EditorLaunchOptions.MinVerifyWidth, EditorLaunchOptions.MaxVerifyWidth);
            }
            else if (a == "--verify-height")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int vh))
                {
                    error = "--verify-height requires an integer pixel height (480..2160).";
                    return false;
                }

                options.VerifyHeight = Math.Clamp(vh, EditorLaunchOptions.MinVerifyHeight, EditorLaunchOptions.MaxVerifyHeight);
            }
            else if (a == "--verify-out-name")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--verify-out-name requires a filename (e.g. editor_verify.png).";
                    return false;
                }

                string rawName = args[++i];
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    error = "--verify-out-name cannot be empty.";
                    return false;
                }

                options.VerifyOutName = SanitizeVerifyOutName(rawName);
            }
            else if (a == "--theme")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--theme requires one of: graphite, obsidian, midnight, light, high-contrast.";
                    return false;
                }

                string themeToken = args[++i];
                if (!EditorPreferencesSystem.TryParseThemePreset(themeToken, out EditorThemePreset parsedTheme))
                {
                    error = $"Unknown theme '{themeToken}' (expected graphite, obsidian, midnight, light, or high-contrast).";
                    return false;
                }

                options.HasThemeOverride = true;
                options.ThemeOverride = parsedTheme;
            }
            else if (a == "--layout")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--layout requires one of: default, 2by3, wide, tall, focused.";
                    return false;
                }

                string layoutToken = args[++i];
                if (!EditorPreferencesSystem.TryParseLayoutPreset(layoutToken, out EditorLayoutPreset parsedLayout))
                {
                    error = $"Unknown layout '{layoutToken}' (expected default, 2by3, wide, tall, or focused).";
                    return false;
                }

                options.HasLayoutOverride = true;
                options.LayoutOverride = parsedLayout;
            }
            else if (a == "--ui-scale")
            {
                if (i + 1 >= args.Length ||
                    !float.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedScale) ||
                    !float.IsFinite(parsedScale) ||
                    parsedScale <= 0f)
                {
                    error = "--ui-scale requires a positive floating-point scale (0.85..1.50).";
                    return false;
                }

                options.HasUiScaleOverride = true;
                options.UiScaleOverride = Math.Clamp(parsedScale, EditorPreferencesData.MinUiScale, EditorPreferencesData.MaxUiScale);
            }
            else if (a == "--density")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--density requires one of: compact, default, comfortable.";
                    return false;
                }

                string densityToken = args[++i];
                if (!EditorPreferencesSystem.TryParseDensityPreset(densityToken, out EditorDensityPreset parsedDensity))
                {
                    error = $"Unknown density '{densityToken}' (expected compact, default, or comfortable).";
                    return false;
                }

                options.HasDensityOverride = true;
                options.DensityOverride = parsedDensity;
            }
            else if (a == "--verify-shot")
            {
                if (i + 1 >= args.Length)
                {
                    error = "--verify-shot requires one of: default, inspector, preferences, palette, overlays-menu, hierarchy-collapsed, hierarchy-hidden.";
                    return false;
                }

                string shotToken = args[++i];
                if (!TryParseVerifyShot(shotToken, out EditorVerifyShotKind parsedShot))
                {
                    error = $"Unknown verify shot '{shotToken}' (expected default, inspector, preferences, palette, overlays-menu, hierarchy-collapsed, or hierarchy-hidden).";
                    return false;
                }

                options.VerifyShot = parsedShot;
            }
            else if (a.StartsWith("-", StringComparison.Ordinal))
            {
                error = $"Unrecognized argument '{a}'.";
                return false;
            }
            else
            {
                if (positionalArg != null)
                {
                    error = $"Unexpected extra positional argument '{a}' (already specified '{positionalArg}').";
                    return false;
                }

                positionalArg = a;
            }
        }

        bool hasLoadedProject = false;
        string loadedBprojPath = string.Empty;
        BringProjectData loadedProject = default;

        if (positionalArg != null)
        {
            if (positionalArg.EndsWith(".bproj", StringComparison.OrdinalIgnoreCase))
            {
                string fullBproj;
                try
                {
                    fullBproj = Path.GetFullPath(positionalArg);
                }
                catch (Exception ex)
                {
                    error = $"Invalid .bproj file path '{positionalArg}': {ex.Message}";
                    return false;
                }

                if (!BringProjectSystem.TryLoadFromFile(fullBproj, out loadedProject, out string projErr))
                {
                    error = projErr;
                    return false;
                }

                hasLoadedProject = true;
                loadedBprojPath = fullBproj;
                string? bprojDir = Path.GetDirectoryName(fullBproj);
                options.ProjectDir = !string.IsNullOrWhiteSpace(explicitProjectDir)
                    ? explicitProjectDir
                    : (string.IsNullOrEmpty(bprojDir) ? Directory.GetCurrentDirectory() : bprojDir);
            }
            else if (Directory.Exists(positionalArg))
            {
                if (explicitProjectDir != null)
                {
                    error = $"Cannot specify both --project '{explicitProjectDir}' and positional directory '{positionalArg}'.";
                    return false;
                }

                explicitProjectDir = positionalArg;
            }
            else if (IsAuthoringDocumentPath(positionalArg))
            {
                if (explicitOpenFile != null)
                {
                    error = $"Cannot specify both --open '{explicitOpenFile}' and positional file '{positionalArg}'.";
                    return false;
                }

                explicitOpenFile = positionalArg;
            }
            else
            {
                error = $"Unrecognized positional argument '{positionalArg}' (expected a .bproj file, an existing project directory, or an authoring file: .blevel.json, .vfx.json, .look.json, .ui.json).";
                return false;
            }
        }

        if (!hasLoadedProject && explicitProjectDir != null)
        {
            options.ProjectDir = explicitProjectDir;
            if (BringProjectSystem.TryFindInDirectory(explicitProjectDir, out string foundBprojPath, out BringProjectData foundProject, out string findErr))
            {
                hasLoadedProject = true;
                loadedBprojPath = foundBprojPath;
                loadedProject = foundProject;
            }
            else if (!string.IsNullOrEmpty(foundBprojPath))
            {
                error = findErr;
                return false;
            }
        }
        else if (positionalArg == null &&
                 explicitProjectDir == null &&
                 !hasLoadedProject &&
                 !options.Headless &&
                 !options.VerifyRender)
        {
            if (BringProjectSystem.TryFindInDirectory(options.ProjectDir, out string cwdBprojPath, out BringProjectData cwdProject, out _))
            {
                hasLoadedProject = true;
                loadedBprojPath = cwdBprojPath;
                loadedProject = cwdProject;
            }
        }

        if (positionalArg != null ||
            explicitProjectDir != null ||
            explicitOpenFile != null ||
            options.AdditiveScenes.Count > 0 ||
            hasLoadedProject)
        {
            options.ExplicitProjectOrFile = true;
        }

        // Apply .bproj manifest defaults first so explicit CLI flags always take precedence regardless of order
        if (hasLoadedProject)
        {
            options.ProjectFilePath = loadedBprojPath;
            options.ProjectName = loadedProject.Name.ToString();
            options.HasProjectData = true;
            options.ProjectData = loadedProject;
            options.InitialWorkspace = MapProjectWorkspace(loadedProject.DefaultWorkspace);

            if (loadedProject.GameExe.Length > 0 &&
                BringProjectSystem.TryResolveProjectPath(options.ProjectDir, loadedProject.GameExe.ToString().AsSpan(), out string resolvedExe) &&
                File.Exists(resolvedExe) &&
                BringProjectSystem.IsPlatformRunnableFile(resolvedExe))
            {
                options.GameExePath = resolvedExe;
            }

            if (loadedProject.StartupScene.Length > 0 &&
                BringProjectSystem.TryResolveProjectPath(options.ProjectDir, loadedProject.StartupScene.ToString().AsSpan(), out string resolvedStartup) &&
                File.Exists(resolvedStartup))
            {
                options.OpenFile = resolvedStartup;
            }
        }

        if (explicitOpenFile != null)
        {
            options.OpenFile = explicitOpenFile;
        }

        if (explicitGameExe != null)
        {
            options.GameExePath = explicitGameExe;
            options.ExplicitGameExe = true;
        }

        if (explicitWorkspace)
        {
            options.InitialWorkspace = explicitWorkspaceKind;
            options.ExplicitWorkspace = true;
        }
        else if (explicitOpenFile != null)
        {
            if (TryInferWorkspaceFromFilePath(explicitOpenFile, out EditorWorkspaceKind inferred))
            {
                options.InitialWorkspace = inferred;
            }
        }
        else if (options.AdditiveScenes.Count > 0)
        {
            options.InitialWorkspace = EditorWorkspaceKind.Level;
        }

        return true;
    }

    private static bool IsAuthoringDocumentPath(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryInferWorkspaceFromFilePath(string path, out EditorWorkspaceKind workspace)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
            workspace = EditorWorkspaceKind.VfxLook;
            return true;
        }

        if (name.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase))
        {
            workspace = EditorWorkspaceKind.Ui;
            return true;
        }

        if (name.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
        {
            workspace = EditorWorkspaceKind.Level;
            return true;
        }

        workspace = EditorWorkspaceKind.Level;
        return false;
    }

    internal static EditorWorkspaceKind MapProjectWorkspace(BringProjectWorkspace workspace) => workspace switch
    {
        BringProjectWorkspace.Vfx => EditorWorkspaceKind.VfxLook,
        BringProjectWorkspace.Ui => EditorWorkspaceKind.Ui,
        _ => EditorWorkspaceKind.Level,
    };

    internal static string SanitizeVerifyOutName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return EditorLaunchOptions.DefaultVerifyOutName;
        }

        string trimmed = rawName.Trim();
        int lastSep = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        string leaf = lastSep >= 0 ? trimmed.Substring(lastSep + 1) : trimmed;
        if (string.IsNullOrWhiteSpace(leaf) || leaf == "." || leaf == "..")
        {
            return EditorLaunchOptions.DefaultVerifyOutName;
        }

        bool hasPngExt = leaf.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        string stem = hasPngExt ? leaf.Substring(0, leaf.Length - 4) : leaf;
        stem = stem.Replace("..", "_", StringComparison.Ordinal);
        string safeStem = PlatformPaths.SanitizeSegment(stem.AsSpan(), "editor_verify");
        safeStem = safeStem.Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(safeStem))
        {
            safeStem = "editor_verify";
        }

        return safeStem + ".png";
    }

    internal static bool TryParseVerifyShot(string? value, out EditorVerifyShotKind shot)
    {
        shot = EditorVerifyShotKind.Default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = value.Trim().ToLowerInvariant();
        switch (norm)
        {
            case "default":
                shot = EditorVerifyShotKind.Default;
                return true;

            case "inspector":
                shot = EditorVerifyShotKind.Inspector;
                return true;

            case "preferences":
            case "prefs":
                shot = EditorVerifyShotKind.Preferences;
                return true;

            case "palette":
            case "command-palette":
            case "commandpalette":
                shot = EditorVerifyShotKind.Palette;
                return true;

            case "overlays-menu":
            case "overlaysmenu":
            case "overlays":
                shot = EditorVerifyShotKind.OverlaysMenu;
                return true;

            case "hierarchy-collapsed":
            case "hierarchycollapsed":
            case "collapsed":
                shot = EditorVerifyShotKind.HierarchyCollapsed;
                return true;

            case "hierarchy-hidden":
            case "hierarchyhidden":
                shot = EditorVerifyShotKind.HierarchyHidden;
                return true;

            default:
                return false;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Bring Editor — Cross-Platform Visual Authoring Studio for Bring Engine");
        Console.WriteLine("Usage: BringEditor [<project.bproj | project-dir | authoring-file>] [options]");
        Console.WriteLine("  <project.bproj>             Open a Bring Engine project manifest (.bproj)");
        Console.WriteLine("  <project-dir>               Open a project directory (auto-detects *.bproj)");
        Console.WriteLine("  --project <dir>             Project root directory to scan, auto-detect .bproj, and watch (default: cwd)");
        Console.WriteLine("  --open <file>               Open .vfx.json, .look.json, .blevel.json, or .ui.json on startup");
        Console.WriteLine("  --add-scene <file>          Open an additional .blevel.json scene additively (repeatable)");
        Console.WriteLine("  --workspace <kind>          Initial workspace: level | vfx | ui (default: .bproj or level)");
        Console.WriteLine("  --game-exe <path>           Optional target game executable for Play (F5) (selects Published Exe mode)");
        Console.WriteLine("  --theme <preset>            Override theme: graphite | obsidian | midnight | light | high-contrast");
        Console.WriteLine("  --layout <preset>           Override layout: default | 2by3 | wide | tall | focused");
        Console.WriteLine("  --ui-scale <float>          Override UI scale factor (0.85..1.50)");
        Console.WriteLine("  --density <preset>          Override spacing density: compact | default | comfortable");
        Console.WriteLine("  --headless                  Run deterministic non-GPU self-test across all 3 workspaces");
        Console.WriteLine("  --verify-render             Render studio UI + live viewport offscreen and verify pixels");
        Console.WriteLine("  --verify-width <int>        Offscreen capture width in pixels (default: 1280, range: 640..3840)");
        Console.WriteLine("  --verify-height <int>       Offscreen capture height in pixels (default: 720, range: 480..2160)");
        Console.WriteLine("  --verify-out-name <file>    Output PNG filename inside --out (default: editor_verify.png)");
        Console.WriteLine("  --verify-shot <mode>        Capture scenario: default | inspector | preferences | palette | overlays-menu | hierarchy-collapsed | hierarchy-hidden");
        Console.WriteLine("  --out <dir>                 Output directory for --verify-render");
        Console.WriteLine("  -h, --help                  Show this help message");
    }
}
