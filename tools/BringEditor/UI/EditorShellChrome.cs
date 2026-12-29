using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using BringEditor.Core;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

/// <summary>
/// Read-only frame snapshot supplied by <see cref="EditorApp"/> to render the Unity 7
/// Main Menu Bar, 3-zone Global Main Toolbar, and bottom Status Bar without OOP delegates.
/// </summary>
public struct EditorShellState
{
    // Workspace & active document
    public EditorWorkspaceKind ActiveWorkspace;
    public string ProjectName;
    public string EngineVersion;
    public string ActiveDocumentBanner;
    public bool IsActiveDocumentDirty;
    public bool CanUndo;
    public bool CanRedo;

    // Level viewport quick state
    public bool IsLevel2DMode;
    public bool ShowReferenceGrid;
    public bool ShowWireframes;

    // Play transport & async asset packing
    public EditorPlayState PlayState;
    public bool IsPlayPaused;
    public bool CanPauseOrStep;
    public EditorPlaySource PlaySource;
    public bool LaunchWindowed;
    public bool AutoSaveOnPlay;
    public bool AutoPackStaleOnPlay;
    public bool PendingPlayAfterPack;
    public bool IsPacking;
    public float PackProgress;
    public string PackStatusLabel;
    public string PackCurrentBundle;
    public bool HasStaleBundles;
    public int StaleBundleCount;
    public string StaleBundlesSummary;

    // Hot-reload watcher
    public bool HotReloadEnabled;
    public int HotReloadEventCount;

    // Selection history
    public bool CanGoBack;
    public bool CanGoForward;
    public string? BackTooltip;
    public string? ForwardTooltip;

    // Latest console entry & severity counters
    public string LatestConsoleMessage;
    public EditorLogLevel LatestConsoleLevel;
    public int ConsoleInfoCount;
    public int ConsoleWarnCount;
    public int ConsoleErrorCount;

    // Viewport & performance stats
    public float Fps;
    public float FrameMs;
    public uint ViewportWidth;
    public uint ViewportHeight;

    // Layout & recent projects
    public string ActiveLayoutLabel;
    public string? MaximizedPanelLabel;
    public IReadOnlyList<string>? RecentProjects;
}

/// <summary>
/// Pure action flags emitted by <see cref="EditorShellChrome"/> during a single UI frame
/// and consumed synchronously by <see cref="EditorApp"/>.
/// </summary>
public struct EditorShellActions
{
    // File menu
    public bool NewVfx;
    public bool NewLook;
    public bool NewLevel;
    public bool NewAdditiveScene;
    public bool NewUi;
    public bool OpenFile;
    public bool OpenSceneAdditive;
    public string? OpenRecentProjectPath;
    public bool Save;
    public bool SaveAllScenes;
    public bool SaveAs;
    public bool SaveVfxAs;
    public bool SaveLookAs;
    public bool ReloadFromDisk;
    public bool SaveProjectManifest;
    public bool ImportTilemap;
    public bool Exit;

    // Edit menu
    public bool Undo;
    public bool Redo;
    public bool Duplicate;
    public bool Delete;
    public bool GroupUnderEmpty;
    public bool OpenPreferences;
    public PreferencesTab? OpenPreferencesTab;

    // View & style
    public bool SwitchTo2D;
    public bool SwitchTo3D;
    public bool ToggleReferenceGrid;
    public bool ToggleWireframes;
    public bool FocusSelected;
    public bool ToggleOverlays;
    public bool ThemeOrStyleChanged;
    public bool PreferencesChanged;

    // Workspace switching
    public bool SwitchWorkspaceRequested;
    public EditorWorkspaceKind RequestedWorkspace;

    // Window & layout
    public bool OpenSaveLayoutModal;
    public bool ToggleMaximizeActivePanel;

    // Tools, Play transport & Pack
    public bool PlayOrRestart;
    public bool StopPlay;
    public bool TogglePause;
    public bool StepFrame;
    public bool PlaySourceChanged;
    public EditorPlaySource NewPlaySource;
    public bool ToggleLaunchWindowed;
    public bool ToggleAutoSaveOnPlay;
    public bool ToggleAutoPackStaleOnPlay;
    public bool PackAssets;
    public bool CancelPack;
    public bool OpenSpriteSliceEditor;
    public bool ToggleHotReload;
    public bool OpenCommandPalette;

    // Selection history, console & help
    public bool SelectionBack;
    public bool SelectionForward;
    public bool OpenConsole;
    public bool ResetPreferences;
}

/// <summary>
/// Unity 7 Studio Shell Chrome: Main Menu Bar, customizable 3-zone Global Main Toolbar
/// (<c>34px</c> scaled on <see cref="EditorTheme.BgChrome"/>), and interactive <c>22px</c> Status Bar.
/// </summary>
public static class EditorShellChrome
{
    private static readonly float[] s_scalePresets = { 0.85f, 0.90f, 1.00f, 1.10f, 1.25f, 1.40f, 1.50f };

    public static void DrawMainMenuBar(
        in EditorShellState state,
        ref EditorLayoutState layout,
        ref EditorPreferencesData prefs,
        ref EditorShellActions actions,
        EditorPluginHost? pluginHost = null)
    {
        float scale = EditorTheme.ActiveScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(MathF.Round(8f * scale), MathF.Round(4.5f * scale)));

        if (ImGui.BeginMainMenuBar())
        {
            DrawFileMenu(in state, in prefs, ref actions);
            DrawEditMenu(in state, ref actions);
            DrawViewMenu(in state, ref prefs, ref actions);
            DrawWorkspaceMenu(in state, ref actions);
            DrawWindowMenu(ref layout, ref prefs, ref actions, pluginHost);
            DrawToolsMenu(in state, ref actions);
            DrawHelpMenu(ref actions);

            DrawMenuBarRightBadge(in state);
            ImGui.EndMainMenuBar();
        }

        ImGui.PopStyleVar();
    }

    public static void DrawMainToolbar(
        in EditorShellState state,
        ref EditorLayoutState layout,
        ref EditorPreferencesData prefs,
        ref EditorShellActions actions,
        Vector2 pos,
        float width)
    {
        float scale = EditorTheme.ActiveScale;
        float barH = EditorTheme.TopToolbarHeight;
        float btnH = MathF.Round(24f * scale);
        float padY = MathF.Max(2f, MathF.Floor((barH - btnH) * 0.5f));
        float padX = MathF.Round(8f * scale);

        ImGui.SetNextWindowPos(pos);
        ImGui.SetNextWindowSize(new Vector2(MathF.Max(120f, width), barH));

        ImGuiWindowFlags barFlags = ImGuiWindowFlags.NoTitleBar |
                                    ImGuiWindowFlags.NoResize |
                                    ImGuiWindowFlags.NoMove |
                                    ImGuiWindowFlags.NoScrollbar |
                                    ImGuiWindowFlags.NoScrollWithMouse |
                                    ImGuiWindowFlags.NoSavedSettings |
                                    ImGuiWindowFlags.NoDocking |
                                    ImGuiWindowFlags.NoNavFocus;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(padX, padY));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, EditorTheme.BgChrome);

        if (ImGui.Begin("##BringStudioToolbar", barFlags))
        {
            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            Vector2 barMin = ImGui.GetWindowPos();
            Vector2 barMax = barMin + ImGui.GetWindowSize();

            // Crisp bottom hairline border (accented subtly when Playmode is running)
            if (state.PlayState == EditorPlayState.Running)
            {
                draw.AddRectFilled(
                    new Vector2(barMin.X, barMax.Y - 2f),
                    new Vector2(barMax.X, barMax.Y),
                    EditorTheme.ColorU32(EditorTheme.AccentPrimary));
            }
            else
            {
                draw.AddLine(
                    new Vector2(barMin.X, barMax.Y - 1f),
                    new Vector2(barMax.X, barMax.Y - 1f),
                    EditorTheme.ColorU32(EditorTheme.BorderSubtle),
                    1f);
            }

            // 1. LEFT ZONE: Workspace switcher + Save/Undo/Redo
            float leftEndX = DrawToolbarLeftZone(in state, in prefs.Toolbar, ref actions, barMin.X, btnH, scale);

            // Compute right-zone width up front so center and right zones never collide
            bool compactSearch = width < 1180f * scale;
            string layoutLabel = !string.IsNullOrWhiteSpace(state.ActiveLayoutLabel)
                ? state.ActiveLayoutLabel
                : EditorLayoutManager.GetActiveLayoutDisplayLabel(in layout);
            float rightZoneW = MeasureToolbarRightZoneWidth(in prefs.Toolbar, layoutLabel, compactSearch, scale);

            // 2. CENTER ZONE: Segmented Unity 7 Play/Pause/Step pill + Pack pill
            float centerZoneW = MeasureToolbarCenterZoneWidth(in state, in prefs.Toolbar, scale);
            float minCenterX = leftEndX + MathF.Round(12f * scale);
            float maxCenterEndX = width - rightZoneW - MathF.Round(16f * scale);
            float idealCenterX = (width - centerZoneW) * 0.5f;
            float centerX = MathF.Max(minCenterX, MathF.Min(idealCenterX, maxCenterEndX - centerZoneW));
            if (centerX < minCenterX)
            {
                centerX = minCenterX;
            }

            float centerEndX = leftEndX;
            if (prefs.Toolbar.ShowTransport || prefs.Toolbar.ShowPackButton)
            {
                ImGui.SetCursorPos(new Vector2(centerX, padY));
                centerEndX = DrawToolbarCenterZone(in state, in prefs.Toolbar, ref actions, barMin.X, btnH, scale);
            }

            // 3. RIGHT ZONE: Selection History, Quick Search (Ctrl+K), Layout dropdown, Preferences gear, Customize menu
            float rightStartX = MathF.Max(centerEndX + MathF.Round(10f * scale), width - rightZoneW - padX);
            if (rightStartX < width - MathF.Round(28f * scale))
            {
                ImGui.SetCursorPos(new Vector2(rightStartX, padY));
                DrawToolbarRightZone(in state, ref layout, ref prefs, ref actions, layoutLabel, compactSearch, btnH, scale);
            }
        }

        ImGui.End();
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(3);
    }

    public static void DrawStatusBar(
        in EditorShellState state,
        ref EditorPreferencesData prefs,
        ref EditorShellActions actions,
        Vector2 pos,
        float width)
    {
        float scale = EditorTheme.ActiveScale;
        float barH = EditorTheme.StatusBarHeight;
        float padX = MathF.Round(8f * scale);

        ImGui.SetNextWindowPos(pos);
        ImGui.SetNextWindowSize(new Vector2(MathF.Max(120f, width), barH));

        ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar |
                                 ImGuiWindowFlags.NoResize |
                                 ImGuiWindowFlags.NoMove |
                                 ImGuiWindowFlags.NoScrollbar |
                                 ImGuiWindowFlags.NoScrollWithMouse |
                                 ImGuiWindowFlags.NoSavedSettings |
                                 ImGuiWindowFlags.NoDocking |
                                 ImGuiWindowFlags.NoNavFocus;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(padX, 2f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(32f, barH));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, EditorTheme.BgChrome);

        if (ImGui.Begin("##BringStudioStatusBar", flags))
        {
            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            Vector2 winPos = ImGui.GetWindowPos();
            draw.AddLine(
                winPos,
                new Vector2(winPos.X + ImGui.GetWindowSize().X, winPos.Y),
                EditorTheme.ColorU32(EditorTheme.BorderSubtle),
                1f);

            bool smallFont = EditorUi.PushFontSize(12.0f);
            float lineH = MathF.Max(16f, barH - 4f);
            float textY = winPos.Y + (barH - ImGui.GetTextLineHeight()) * 0.5f;

            // Compute right-zone pieces & total width first so left message truncates cleanly before colliding
            bool isBusy = state.IsPacking || state.PlayState == EditorPlayState.Building;
            string busyText = state.IsPacking
                ? (!string.IsNullOrWhiteSpace(state.PackStatusLabel) ? state.PackStatusLabel : "Packing...")
                : "Building...";
            float progressBarW = MathF.Round(64f * scale);
            float busyW = isBusy ? (ImGui.CalcTextSize(busyText).X + progressBarW + 18f * scale) : 0f;

            string liveText = state.HotReloadEnabled ? "Live" : "Reload Off";
            string liveDisplay = $"{EditorIcons.Radio} {liveText}";
            float liveW = ImGui.CalcTextSize(liveDisplay).X + MathF.Round(12f * scale);

            string themeShort = GetShortThemeName(prefs.Theme);
            int scalePct = (int)MathF.Round(prefs.UiScale * 100f);
            string themeScaleText = $"{themeShort} · {scalePct}%";
            float themeScaleW = ImGui.CalcTextSize(themeScaleText).X + MathF.Round(12f * scale);

            string perfText = $"{state.ViewportWidth}x{state.ViewportHeight} · {state.Fps:F0} FPS";
            float perfW = ImGui.CalcTextSize(perfText).X + MathF.Round(6f * scale);

            float rightGap = MathF.Round(8f * scale);
            float rightTotalW = liveW + rightGap + themeScaleW + rightGap + perfW + (isBusy ? busyW + rightGap : 0f);
            float rightStartX = MathF.Max(padX + 120f, width - rightTotalW - padX);

            // LEFT SIDE: Clickable error/warn count chips + clickable latest Console preview
            string errCountStr = $"{EditorIcons.CircleX} {state.ConsoleErrorCount}";
            string wrnCountStr = $"{EditorIcons.AlertTriangle} {state.ConsoleWarnCount}";
            float errW = ImGui.CalcTextSize(errCountStr).X + MathF.Round(10f * scale);
            float wrnW = ImGui.CalcTextSize(wrnCountStr).X + MathF.Round(10f * scale);

            Vector4 chromeMuted = GetChromeMutedTextColor();
            float cursorX = padX;
            ImGui.SetCursorPos(new Vector2(cursorX, 2f));
            if (DrawStatusChip(
                "##SbErrors",
                errCountStr,
                errW,
                lineH,
                state.ConsoleErrorCount > 0 ? EditorTheme.Danger : chromeMuted,
                state.ConsoleErrorCount > 0 ? new Vector4(EditorTheme.DangerFill.X, EditorTheme.DangerFill.Y, EditorTheme.DangerFill.Z, 0.28f) : Vector4.Zero,
                "Open Console (Errors)"))
            {
                actions.OpenConsole = true;
            }

            cursorX += errW + MathF.Round(4f * scale);
            ImGui.SetCursorPos(new Vector2(cursorX, 2f));
            if (DrawStatusChip(
                "##SbWarnings",
                wrnCountStr,
                wrnW,
                lineH,
                state.ConsoleWarnCount > 0 ? EditorTheme.Warning : chromeMuted,
                state.ConsoleWarnCount > 0 ? new Vector4(EditorTheme.WarningFill.X, EditorTheme.WarningFill.Y, EditorTheme.WarningFill.Z, 0.28f) : Vector4.Zero,
                "Open Console (Warnings)"))
            {
                actions.OpenConsole = true;
            }

            cursorX += wrnW + MathF.Round(6f * scale);

            // Optional maximized panel restore badge right after severity counters
            if (!string.IsNullOrEmpty(state.MaximizedPanelLabel))
            {
                string maxChip = $"{EditorIcons.Minimize2} {state.MaximizedPanelLabel}";
                float maxChipW = ImGui.CalcTextSize(maxChip).X + MathF.Round(12f * scale);
                if (cursorX + maxChipW + 24f < rightStartX)
                {
                    ImGui.SetCursorPos(new Vector2(cursorX, 2f));
                    if (DrawStatusChip(
                        "##SbRestoreMax",
                        maxChip,
                        maxChipW,
                        lineH,
                        EditorTheme.TextOnAccent,
                        EditorTheme.SelectionBg,
                        "Restore maximized panel (Shift+Space)"))
                    {
                        actions.ToggleMaximizeActivePanel = true;
                    }

                    cursorX += maxChipW + MathF.Round(6f * scale);
                }
            }

            // Optional Shortcut Helper bar when enabled and space permits
            const string ShortcutHint = "Ctrl+K Search  ·  Shift+Space Max  ·  ` Overlays";
            float hintW = prefs.ShowShortcutHelperBar ? ImGui.CalcTextSize(ShortcutHint).X + MathF.Round(16f * scale) : 0f;
            float availForConsoleAndHint = rightStartX - cursorX - MathF.Round(10f * scale);
            bool showShortcutHint = prefs.ShowShortcutHelperBar && availForConsoleAndHint > hintW + MathF.Round(210f * scale);
            float consolePreviewMaxW = showShortcutHint
                ? MathF.Max(90f, availForConsoleAndHint - hintW)
                : MathF.Max(40f, availForConsoleAndHint);

            if (consolePreviewMaxW > 48f)
            {
                (string msgIcon, Vector4 iconCol) = state.LatestConsoleLevel switch
                {
                    EditorLogLevel.Error => (EditorIcons.CircleX, EditorTheme.Danger),
                    EditorLogLevel.Warn => (EditorIcons.AlertTriangle, EditorTheme.Warning),
                    _ => (EditorIcons.Info, chromeMuted),
                };

                string rawMsg = !string.IsNullOrWhiteSpace(state.LatestConsoleMessage)
                    ? SingleLineText(state.LatestConsoleMessage)
                    : (!string.IsNullOrWhiteSpace(state.ActiveDocumentBanner) ? state.ActiveDocumentBanner : "Ready");

                ImGui.SetCursorPos(new Vector2(cursorX, 2f));
                Vector2 previewMin = ImGui.GetCursorScreenPos();
                Vector2 previewMax = new(previewMin.X + consolePreviewMaxW, previewMin.Y + lineH);

                if (ImGui.InvisibleButton("##SbConsolePreview", new Vector2(consolePreviewMaxW, lineH)))
                {
                    actions.OpenConsole = true;
                }

                bool previewHovered = ImGui.IsItemHovered();
                EditorUi.Tooltip($"{rawMsg}\nClick to open Console.");

                if (previewHovered)
                {
                    draw.AddRectFilled(previewMin, previewMax, EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.35f), 3f);
                }

                draw.PushClipRect(previewMin, new Vector2(previewMax.X - 4f, previewMax.Y), true);
                draw.AddText(new Vector2(previewMin.X + 3f, textY), EditorTheme.ColorU32(iconCol), msgIcon);
                float iconAdvance = ImGui.CalcTextSize(msgIcon).X + 6f;
                Vector4 msgCol = state.LatestConsoleLevel switch
                {
                    EditorLogLevel.Error => EditorTheme.Danger,
                    EditorLogLevel.Warn => EditorTheme.Warning,
                    _ => previewHovered || EditorTheme.IsLightTheme ? EditorTheme.TextPrimary : EditorTheme.TextSecondary,
                };
                draw.AddText(new Vector2(previewMin.X + 3f + iconAdvance, textY), EditorTheme.ColorU32(msgCol), rawMsg);
                draw.PopClipRect();

                cursorX += consolePreviewMaxW + MathF.Round(8f * scale);
            }

            if (showShortcutHint)
            {
                float hintX = MathF.Max(cursorX, rightStartX - hintW - MathF.Round(6f * scale));
                draw.AddText(
                    new Vector2(winPos.X + hintX, textY),
                    EditorTheme.ColorU32(chromeMuted),
                    ShortcutHint);
            }

            // RIGHT SIDE: Async progress, Hot-Reload pill, Theme & Scale pill, Viewport/FPS readout
            float rx = rightStartX;

            if (isBusy)
            {
                float labelW = ImGui.CalcTextSize(busyText).X;
                draw.AddText(new Vector2(winPos.X + rx, textY), EditorTheme.ColorU32(EditorTheme.Warning), busyText);
                float barX = winPos.X + rx + labelW + 6f;
                float barY = winPos.Y + (barH - 8f) * 0.5f;
                Vector2 pbMin = new(barX, barY);
                Vector2 pbMax = new(barX + progressBarW, barY + 8f);
                draw.AddRectFilled(pbMin, pbMax, EditorTheme.ColorU32(EditorTheme.BgInput), 3f);
                draw.AddRect(pbMin, pbMax, EditorTheme.ColorU32(EditorTheme.BorderSubtle), 3f, ImDrawFlags.None, 1f);

                if (state.IsPacking && state.PackProgress > 0.001f)
                {
                    float frac = Math.Clamp(state.PackProgress, 0.02f, 1.0f);
                    draw.AddRectFilled(
                        new Vector2(pbMin.X + 1f, pbMin.Y + 1f),
                        new Vector2(pbMin.X + 1f + (progressBarW - 2f) * frac, pbMax.Y - 1f),
                        EditorTheme.ColorU32(EditorTheme.AccentPrimary),
                        2f);
                }
                else
                {
                    float phase = (float)(ImGui.GetTime() * 0.85 % 1.0);
                    float segW = progressBarW * 0.34f;
                    float segStart = pbMin.X + 1f + (progressBarW - 2f - segW) * phase;
                    draw.AddRectFilled(
                        new Vector2(segStart, pbMin.Y + 1f),
                        new Vector2(segStart + segW, pbMax.Y - 1f),
                        EditorTheme.ColorU32(EditorTheme.Warning),
                        2f);
                }

                rx += busyW + rightGap;
            }

            ImGui.SetCursorPos(new Vector2(rx, 2f));
            Vector4 liveTextCol = state.HotReloadEnabled
                ? (EditorTheme.IsLightTheme ? new Vector4(0.05f, 0.34f, 0.15f, 1.0f) : EditorTheme.Success)
                : chromeMuted;
            Vector4 liveBg = state.HotReloadEnabled && EditorTheme.IsLightTheme
                ? new Vector4(0.12f, 0.54f, 0.26f, 0.22f)
                : Vector4.Zero;
            string liveTip = state.HotReloadEnabled
                ? $"Asset Live Hot-Reload: ON ({state.HotReloadEventCount} events detected).\nClick to toggle."
                : "Asset Live Hot-Reload: OFF.\nClick to enable.";
            if (DrawStatusChip("##SbHotReload", liveDisplay, liveW, lineH, liveTextCol, liveBg, liveTip))
            {
                actions.ToggleHotReload = true;
            }

            rx += liveW + rightGap;
            ImGui.SetCursorPos(new Vector2(rx, 2f));
            Vector4 chromeInfoCol = EditorTheme.IsLightTheme ? EditorTheme.TextPrimary : EditorTheme.TextSecondary;
            if (DrawStatusChip(
                "##SbThemeScale",
                themeScaleText,
                themeScaleW,
                lineH,
                chromeInfoCol,
                new Vector4(EditorTheme.BgButton.X, EditorTheme.BgButton.Y, EditorTheme.BgButton.Z, 0.42f),
                $"Theme: {EditorTheme.GetThemeDisplayName(prefs.Theme)}  ·  UI Scale: {scalePct}%\nClick to open Appearance Preferences."))
            {
                actions.OpenPreferences = true;
                actions.OpenPreferencesTab = PreferencesTab.Appearance;
            }

            rx += themeScaleW + rightGap;
            bool mono = EditorUi.PushMono(11.5f);
            float monoY = winPos.Y + (barH - ImGui.GetTextLineHeight()) * 0.5f;
            draw.AddText(new Vector2(winPos.X + rx, monoY), EditorTheme.ColorU32(chromeInfoCol), perfText);
            EditorUi.PopFont(mono);

            EditorUi.PopFont(smallFont);
        }

        ImGui.End();
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(4);
    }

    private static void DrawFileMenu(
        in EditorShellState state,
        in EditorPreferencesData prefs,
        ref EditorShellActions actions)
    {
        if (!ImGui.BeginMenu("File"))
        {
            return;
        }

        if (ImGui.MenuItem(EditorIcons.Layers + "  New Level"))
        {
            actions.NewLevel = true;
        }

        if (ImGui.MenuItem(EditorIcons.FolderPlus + "  New Additive Scene"))
        {
            actions.NewAdditiveScene = true;
        }

        if (ImGui.MenuItem(EditorIcons.LayoutTemplate + "  New UI Layout"))
        {
            actions.NewUi = true;
        }

        if (ImGui.MenuItem(EditorIcons.Sparkles + "  New VFX Preset"))
        {
            actions.NewVfx = true;
        }

        if (ImGui.MenuItem(EditorIcons.Sun + "  New Look Preset"))
        {
            actions.NewLook = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.FolderOpen + "  Open File..."))
        {
            actions.OpenFile = true;
        }

        if (ImGui.MenuItem(EditorIcons.Layers + "  Open Scene Additive..."))
        {
            actions.OpenSceneAdditive = true;
        }

        IReadOnlyList<string>? recents = state.RecentProjects ?? prefs.RecentProjects;
        if (ImGui.BeginMenu(EditorIcons.History + "  Recent Projects"))
        {
            if (recents == null || recents.Count == 0)
            {
                ImGui.BeginDisabled();
                ImGui.MenuItem("(No recent projects)");
                ImGui.EndDisabled();
            }
            else
            {
                for (int i = 0; i < recents.Count; i++)
                {
                    string recentPath = recents[i];
                    if (string.IsNullOrWhiteSpace(recentPath))
                    {
                        continue;
                    }

                    string displayName = Path.GetFileName(recentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrEmpty(displayName))
                    {
                        displayName = recentPath;
                    }

                    string itemLabel = ImGuiFieldHelpers.AppendId(displayName, $"###RecentProj_{i}");
                    if (ImGui.MenuItem(itemLabel))
                    {
                        actions.OpenRecentProjectPath = recentPath;
                    }

                    EditorUi.Tooltip(recentPath);
                }
            }

            ImGui.EndMenu();
        }

        if (ImGui.MenuItem(EditorIcons.Map + "  Import Tilemap..."))
        {
            actions.ImportTilemap = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Save + "  Save", "Ctrl+S"))
        {
            actions.Save = true;
        }

        if (ImGui.MenuItem(EditorIcons.Save + "  Save All Scenes", "Ctrl+Shift+S", false, state.ActiveWorkspace == EditorWorkspaceKind.Level))
        {
            actions.SaveAllScenes = true;
        }

        if (ImGui.MenuItem(EditorIcons.FilePlus + "  Save As..."))
        {
            actions.SaveAs = true;
        }

        if (state.ActiveWorkspace == EditorWorkspaceKind.VfxLook)
        {
            if (ImGui.MenuItem("Save VFX As..."))
            {
                actions.SaveVfxAs = true;
            }

            if (ImGui.MenuItem("Save Look As..."))
            {
                actions.SaveLookAs = true;
            }
        }

        if (ImGui.MenuItem(EditorIcons.Refresh + "  Reload From Disk"))
        {
            actions.ReloadFromDisk = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Package + "  Save Project (.bproj)"))
        {
            actions.SaveProjectManifest = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Close + "  Exit"))
        {
            actions.Exit = true;
        }

        ImGui.EndMenu();
    }

    private static void DrawEditMenu(in EditorShellState state, ref EditorShellActions actions)
    {
        if (!ImGui.BeginMenu("Edit"))
        {
            return;
        }

        if (ImGui.MenuItem(EditorIcons.Undo + "  Undo", "Ctrl+Z", false, state.CanUndo))
        {
            actions.Undo = true;
        }

        if (ImGui.MenuItem(EditorIcons.Redo + "  Redo", "Ctrl+Y", false, state.CanRedo))
        {
            actions.Redo = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate", "Ctrl+D"))
        {
            actions.Duplicate = true;
        }

        if (ImGui.MenuItem(EditorIcons.Trash + "  Delete", "Del"))
        {
            actions.Delete = true;
        }

        if (ImGui.MenuItem(
            EditorIcons.FolderPlus + "  Group Under Empty Parent",
            "Ctrl+Shift+G",
            false,
            state.ActiveWorkspace == EditorWorkspaceKind.Level))
        {
            actions.GroupUnderEmpty = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Settings + "  Preferences...", "Ctrl+,"))
        {
            actions.OpenPreferences = true;
        }

        ImGui.EndMenu();
    }

    private static void DrawViewMenu(
        in EditorShellState state,
        ref EditorPreferencesData prefs,
        ref EditorShellActions actions)
    {
        if (!ImGui.BeginMenu("View"))
        {
            return;
        }

        if (ImGui.BeginMenu(EditorIcons.Palette + "  Theme"))
        {
            for (int i = 0; i <= (int)EditorThemePreset.HighContrast; i++)
            {
                EditorThemePreset preset = (EditorThemePreset)i;
                bool selected = prefs.Theme == preset;
                if (ImGui.MenuItem(EditorTheme.GetThemeDisplayName(preset), string.Empty, selected))
                {
                    prefs.Theme = preset;
                    actions.ThemeOrStyleChanged = true;
                    actions.PreferencesChanged = true;
                }
            }

            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu(EditorIcons.SlidersHorizontal + "  Density"))
        {
            for (int i = 0; i <= (int)EditorDensityPreset.Comfortable; i++)
            {
                EditorDensityPreset density = (EditorDensityPreset)i;
                if (ImGui.MenuItem(density.ToString(), string.Empty, prefs.Density == density))
                {
                    prefs.Density = density;
                    actions.ThemeOrStyleChanged = true;
                    actions.PreferencesChanged = true;
                }
            }

            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu(EditorIcons.Shapes + "  Rounding"))
        {
            for (int i = 0; i <= (int)EditorRoundingPreset.Soft; i++)
            {
                EditorRoundingPreset rounding = (EditorRoundingPreset)i;
                if (ImGui.MenuItem(rounding.ToString(), string.Empty, prefs.Rounding == rounding))
                {
                    prefs.Rounding = rounding;
                    actions.ThemeOrStyleChanged = true;
                    actions.PreferencesChanged = true;
                }
            }

            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu(EditorIcons.Monitor + "  UI Scale"))
        {
            for (int i = 0; i < s_scalePresets.Length; i++)
            {
                float presetScale = s_scalePresets[i];
                int pct = (int)MathF.Round(presetScale * 100f);
                bool selected = MathF.Abs(prefs.UiScale - presetScale) < 0.015f;
                if (ImGui.MenuItem($"{pct}%", string.Empty, selected))
                {
                    prefs.UiScale = presetScale;
                    actions.ThemeOrStyleChanged = true;
                    actions.PreferencesChanged = true;
                }
            }

            ImGui.Separator();
            if (ImGui.MenuItem(EditorIcons.RotateCcw + "  Reset Scale (100%)"))
            {
                prefs.UiScale = EditorPreferencesData.DefaultUiScale;
                actions.ThemeOrStyleChanged = true;
                actions.PreferencesChanged = true;
            }

            ImGui.EndMenu();
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Eye + "  Show Viewport Overlays", string.Empty, ref prefs.Overlays.ShowOverlays))
        {
            actions.ToggleOverlays = true;
            actions.PreferencesChanged = true;
        }

        if (ImGui.MenuItem(EditorIcons.Layers + "  Viewport Overlays Menu...", "`"))
        {
            EditorViewportOverlays.OpenOverlaysMenu();
        }

        if (ImGui.MenuItem(EditorIcons.List + "  Alternating Row Shading", string.Empty, ref prefs.AlternatingRows))
        {
            actions.PreferencesChanged = true;
        }

        ImGui.Separator();

        bool isLevelWs = state.ActiveWorkspace == EditorWorkspaceKind.Level;
        if (ImGui.MenuItem(EditorIcons.Frame + "  2D Orthographic Viewport", string.Empty, isLevelWs && state.IsLevel2DMode))
        {
            actions.SwitchTo2D = true;
        }

        if (ImGui.MenuItem(EditorIcons.Cuboid + "  3D Perspective Viewport", string.Empty, isLevelWs && !state.IsLevel2DMode))
        {
            actions.SwitchTo3D = true;
        }

        if (ImGui.MenuItem(EditorIcons.Grid + "  Show Reference Grid", string.Empty, isLevelWs && state.ShowReferenceGrid, isLevelWs))
        {
            actions.ToggleReferenceGrid = true;
        }

        if (ImGui.MenuItem(EditorIcons.Box + "  Show Wireframes", string.Empty, isLevelWs && state.ShowWireframes, isLevelWs))
        {
            actions.ToggleWireframes = true;
        }

        if (ImGui.MenuItem(EditorIcons.Focus + "  Focus Selected", "F", false, isLevelWs))
        {
            actions.FocusSelected = true;
        }

        ImGui.EndMenu();
    }

    private static void DrawWorkspaceMenu(in EditorShellState state, ref EditorShellActions actions)
    {
        if (!ImGui.BeginMenu("Workspace"))
        {
            return;
        }

        if (ImGui.MenuItem(EditorIcons.Layers + "  Level Placement", string.Empty, state.ActiveWorkspace == EditorWorkspaceKind.Level))
        {
            actions.SwitchWorkspaceRequested = true;
            actions.RequestedWorkspace = EditorWorkspaceKind.Level;
        }

        if (ImGui.MenuItem(EditorIcons.LayoutTemplate + "  UI Layout Designer", string.Empty, state.ActiveWorkspace == EditorWorkspaceKind.Ui))
        {
            actions.SwitchWorkspaceRequested = true;
            actions.RequestedWorkspace = EditorWorkspaceKind.Ui;
        }

        if (ImGui.MenuItem(EditorIcons.Sparkles + "  VFX & Look-Dev", string.Empty, state.ActiveWorkspace == EditorWorkspaceKind.VfxLook))
        {
            actions.SwitchWorkspaceRequested = true;
            actions.RequestedWorkspace = EditorWorkspaceKind.VfxLook;
        }

        ImGui.EndMenu();
    }

    private static void DrawWindowMenu(
        ref EditorLayoutState layout,
        ref EditorPreferencesData prefs,
        ref EditorShellActions actions,
        EditorPluginHost? pluginHost)
    {
        if (!ImGui.BeginMenu("Window"))
        {
            return;
        }

        EditorLayoutManager.DrawWindowMenuItems(ref layout, ref prefs, out bool openSaveModal, pluginHost);
        if (openSaveModal)
        {
            actions.OpenSaveLayoutModal = true;
        }

        ImGui.EndMenu();
    }

    private static void DrawToolsMenu(in EditorShellState state, ref EditorShellActions actions)
    {
        if (!ImGui.BeginMenu("Tools"))
        {
            return;
        }

        if (ImGui.MenuItem(EditorIcons.Command + "  Command Palette...", "Ctrl+K"))
        {
            actions.OpenCommandPalette = true;
        }

        ImGui.Separator();

        bool pendingPackPlay = state.PendingPlayAfterPack && state.IsPacking;
        string playLabel = state.PlayState == EditorPlayState.Running
            ? EditorIcons.Restart + "  Restart Game"
            : EditorIcons.Play + "  Play / Restart Game";
        if (ImGui.MenuItem(playLabel, "F5", false, state.PlayState != EditorPlayState.Building && !pendingPackPlay))
        {
            actions.PlayOrRestart = true;
        }

        if (ImGui.MenuItem(EditorIcons.Stop + "  Stop Game", "Shift+F5", false, state.PlayState != EditorPlayState.Idle || state.PendingPlayAfterPack))
        {
            actions.StopPlay = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Hammer + "  Build & Play (Source .csproj)", string.Empty, state.PlaySource == EditorPlaySource.BuildAndPlay))
        {
            actions.PlaySourceChanged = true;
            actions.NewPlaySource = EditorPlaySource.BuildAndPlay;
        }

        if (ImGui.MenuItem(EditorIcons.Package + "  Launch Published Exe (dist/)", string.Empty, state.PlaySource == EditorPlaySource.PublishedExe))
        {
            actions.PlaySourceChanged = true;
            actions.NewPlaySource = EditorPlaySource.PublishedExe;
        }

        bool launchWindowed = state.LaunchWindowed;
        if (ImGui.MenuItem(EditorIcons.AppWindow + "  Launch Windowed (--windowed)", string.Empty, ref launchWindowed))
        {
            actions.ToggleLaunchWindowed = true;
        }

        bool autoSaveOnPlay = state.AutoSaveOnPlay;
        if (ImGui.MenuItem(EditorIcons.Save + "  Auto-Save Pathed Docs on Play", string.Empty, ref autoSaveOnPlay))
        {
            actions.ToggleAutoSaveOnPlay = true;
        }

        bool autoPackStale = state.AutoPackStaleOnPlay;
        if (ImGui.MenuItem(EditorIcons.Package + "  Auto-Pack Stale Bundles on Play", string.Empty, ref autoPackStale))
        {
            actions.ToggleAutoPackStaleOnPlay = true;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.Package + "  Pack Bundles (raw_assets/ -> bundles/)", string.Empty, false, !state.IsPacking))
        {
            actions.PackAssets = true;
        }

        if (state.IsPacking && ImGui.MenuItem(EditorIcons.Stop + "  Cancel Asset Packing"))
        {
            actions.CancelPack = true;
        }

        if (ImGui.MenuItem(EditorIcons.Scan + "  Open Sprite Slice Editor..."))
        {
            actions.OpenSpriteSliceEditor = true;
        }

        ImGui.Separator();

        bool hotReload = state.HotReloadEnabled;
        string hrLabel = $"{EditorIcons.Radio}  Live Hot-Reload ({(hotReload ? "ON" : "OFF")}, {state.HotReloadEventCount} events)";
        if (ImGui.MenuItem(hrLabel, string.Empty, ref hotReload))
        {
            actions.ToggleHotReload = true;
        }

        ImGui.EndMenu();
    }

    private static void DrawHelpMenu(ref EditorShellActions actions)
    {
        if (!ImGui.BeginMenu("Help"))
        {
            return;
        }

        if (ImGui.MenuItem(EditorIcons.Command + "  Command Palette", "Ctrl+K"))
        {
            actions.OpenCommandPalette = true;
        }

        if (ImGui.MenuItem(EditorIcons.Keyboard + "  Keyboard Shortcuts"))
        {
            actions.OpenPreferences = true;
            actions.OpenPreferencesTab = PreferencesTab.Shortcuts;
        }

        ImGui.Separator();

        if (ImGui.MenuItem(EditorIcons.RotateCcw + "  Reset Preferences to Defaults"))
        {
            actions.ResetPreferences = true;
        }

        ImGui.EndMenu();
    }

    private static void DrawMenuBarRightBadge(in EditorShellState state)
    {
        string versionStr = string.IsNullOrWhiteSpace(state.EngineVersion) ? "Bring" : $"v{state.EngineVersion}";
        string projectBadge = string.IsNullOrWhiteSpace(state.ProjectName)
            ? $"Bring Studio  ·  {versionStr}"
            : $"{state.ProjectName}  ·  {versionStr}";
        float dirtyW = state.IsActiveDocumentDirty ? MathF.Round(66f * EditorTheme.ActiveScale) : 0f;
        float rightW = ImGui.CalcTextSize(projectBadge).X + dirtyW + 12f;
        float rightX = MathF.Max(ImGui.GetCursorPosX() + 12f, ImGui.GetWindowWidth() - rightW - 10f);

        ImGui.SetCursorPosX(rightX);
        if (state.IsActiveDocumentDirty)
        {
            Vector4 badgeBg = EditorTheme.IsLightTheme
                ? new Vector4(0.84f, 0.66f, 0.14f, 0.28f)
                : new Vector4(0.45f, 0.30f, 0.08f, 0.85f);
            EditorUi.DrawPillBadge("Unsaved", badgeBg, EditorTheme.Warning, padX: 6f, padY: 1f);
            ImGui.SameLine(0f, 8f);
        }

        ImGui.PushStyleColor(ImGuiCol.Text, GetChromeMutedTextColor());
        ImGui.TextUnformatted(projectBadge);
        ImGui.PopStyleColor();
    }

    private static float DrawToolbarLeftZone(
        in EditorShellState state,
        in EditorToolbarConfig config,
        ref EditorShellActions actions,
        float barMinX,
        float btnH,
        float scale)
    {
        bool drewAny = false;
        float gap = MathF.Round(4f * scale);

        if (config.ShowWorkspaceSwitcher)
        {
            string lvlLabel = config.ShowWorkspaceLabels ? EditorIcons.Layers + " Level" : EditorIcons.Layers;
            string uiLabel = config.ShowWorkspaceLabels ? EditorIcons.LayoutTemplate + " UI" : EditorIcons.LayoutTemplate;
            string vfxLabel = config.ShowWorkspaceLabels ? EditorIcons.Sparkles + " VFX" : EditorIcons.Sparkles;
            float minW = config.ShowWorkspaceLabels ? MathF.Round(60f * scale) : MathF.Round(30f * scale);

            if (EditorUi.SegmentedButton(
                "TbWsLevel",
                lvlLabel,
                state.ActiveWorkspace == EditorWorkspaceKind.Level,
                first: true,
                last: false,
                minWidth: minW,
                height: btnH,
                tooltip: "Level & Multi-Scene Placement Studio"))
            {
                actions.SwitchWorkspaceRequested = true;
                actions.RequestedWorkspace = EditorWorkspaceKind.Level;
            }

            if (EditorUi.SegmentedButton(
                "TbWsUi",
                uiLabel,
                state.ActiveWorkspace == EditorWorkspaceKind.Ui,
                first: false,
                last: false,
                minWidth: minW,
                height: btnH,
                tooltip: "UI Layout Designer"))
            {
                actions.SwitchWorkspaceRequested = true;
                actions.RequestedWorkspace = EditorWorkspaceKind.Ui;
            }

            if (EditorUi.SegmentedButton(
                "TbWsVfx",
                vfxLabel,
                state.ActiveWorkspace == EditorWorkspaceKind.VfxLook,
                first: false,
                last: true,
                minWidth: minW,
                height: btnH,
                tooltip: "VFX & Look-Dev Studio"))
            {
                actions.SwitchWorkspaceRequested = true;
                actions.RequestedWorkspace = EditorWorkspaceKind.VfxLook;
            }

            drewAny = true;
        }

        if (config.ShowSaveUndoRedo)
        {
            if (drewAny)
            {
                ImGui.SameLine(0f, MathF.Round(6f * scale));
                EditorUi.VerticalSeparator(MathF.Round(16f * scale), MathF.Round(2f * scale));
                ImGui.SameLine(0f, MathF.Round(6f * scale));
            }

            if (EditorUi.ToolbarButton(
                "TbSave",
                EditorIcons.Save,
                null,
                state.IsActiveDocumentDirty ? "Save active document (Ctrl+S) — Unsaved changes" : "Save active document (Ctrl+S)",
                height: btnH))
            {
                actions.Save = true;
            }

            ImGui.SameLine(0f, gap);
            if (EditorUi.ToolbarButton("TbUndo", EditorIcons.Undo, null, "Undo (Ctrl+Z)", enabled: state.CanUndo, height: btnH))
            {
                actions.Undo = true;
            }

            ImGui.SameLine(0f, gap);
            if (EditorUi.ToolbarButton("TbRedo", EditorIcons.Redo, null, "Redo (Ctrl+Y)", enabled: state.CanRedo, height: btnH))
            {
                actions.Redo = true;
            }

            drewAny = true;
        }

        return drewAny ? ImGui.GetItemRectMax().X - barMinX : MathF.Round(8f * scale);
    }

    private static float MeasureToolbarCenterZoneWidth(
        in EditorShellState state,
        in EditorToolbarConfig config,
        float scale)
    {
        float w = 0f;
        if (config.ShowTransport)
        {
            float segW = MathF.Round(30f * scale);
            // Play/Stop + Pause + Step (+ Restart when running)
            int segments = state.PlayState == EditorPlayState.Running ? 4 : 3;
            w += segW * segments;
        }

        if (config.ShowPackButton)
        {
            if (w > 0f)
            {
                w += MathF.Round(8f * scale);
            }

            string packLabel = GetPackButtonLabel(in state);
            w += EditorUi.MeasureToolbarButtonWidth(EditorIcons.Package, packLabel);
        }

        return w;
    }

    private static float DrawToolbarCenterZone(
        in EditorShellState state,
        in EditorToolbarConfig config,
        ref EditorShellActions actions,
        float barMinX,
        float btnH,
        float scale)
    {
        bool drewAny = false;
        float segW = MathF.Round(30f * scale);

        if (config.ShowTransport)
        {
            bool pendingPackPlay = state.PendingPlayAfterPack && state.IsPacking;
            bool isRunning = state.PlayState == EditorPlayState.Running;
            bool isBuilding = state.PlayState == EditorPlayState.Building || pendingPackPlay;

            // Play / Stop segment (first)
            string playIcon = (isRunning || isBuilding) ? EditorIcons.Stop : EditorIcons.Play;
            string playTip = isBuilding
                ? (pendingPackPlay ? "Packing stale bundles before launch — click to cancel (Shift+F5)" : "Building project — click to cancel (Shift+F5)")
                : (isRunning
                    ? "Stop running game (Shift+F5)"
                    : (state.PlaySource == EditorPlaySource.BuildAndPlay ? "Build & Play game (F5)" : "Launch Published Exe (F5)"));

            if (DrawTransportSegment(
                "TbTransPlay",
                playIcon,
                active: isRunning || isBuilding,
                enabled: true,
                first: true,
                last: false,
                width: segW,
                height: btnH,
                activeBgOverride: isBuilding ? EditorTheme.WarningFill : (isRunning ? EditorTheme.SelectionBg : null),
                tooltip: playTip))
            {
                if (isRunning || isBuilding)
                {
                    actions.StopPlay = true;
                }
                else
                {
                    actions.PlayOrRestart = true;
                }
            }

            if (ImGui.BeginPopupContextItem("##TbPlayModeCtx"))
            {
                if (ImGui.MenuItem(EditorIcons.Hammer + "  Build & Play (Source .csproj)", string.Empty, state.PlaySource == EditorPlaySource.BuildAndPlay))
                {
                    actions.PlaySourceChanged = true;
                    actions.NewPlaySource = EditorPlaySource.BuildAndPlay;
                }

                if (ImGui.MenuItem(EditorIcons.Package + "  Launch Published Exe (dist/)", string.Empty, state.PlaySource == EditorPlaySource.PublishedExe))
                {
                    actions.PlaySourceChanged = true;
                    actions.NewPlaySource = EditorPlaySource.PublishedExe;
                }

                ImGui.Separator();
                bool launchWin = state.LaunchWindowed;
                if (ImGui.MenuItem(EditorIcons.AppWindow + "  Launch Windowed (--windowed)", string.Empty, ref launchWin))
                {
                    actions.ToggleLaunchWindowed = true;
                }

                ImGui.EndPopup();
            }

            if (isRunning)
            {
                if (DrawTransportSegment(
                    "TbTransRestart",
                    EditorIcons.Restart,
                    active: false,
                    enabled: true,
                    first: false,
                    last: false,
                    width: segW,
                    height: btnH,
                    activeBgOverride: null,
                    tooltip: "Restart game (F5)"))
                {
                    actions.PlayOrRestart = true;
                }
            }

            // Pause segment
            if (DrawTransportSegment(
                "TbTransPause",
                EditorIcons.Pause,
                active: state.IsPlayPaused,
                enabled: state.CanPauseOrStep,
                first: false,
                last: false,
                width: segW,
                height: btnH,
                activeBgOverride: null,
                tooltip: state.CanPauseOrStep ? "Pause / Resume playback" : "Pause (available during active simulation/playback)"))
            {
                actions.TogglePause = true;
            }

            // Step segment (last)
            if (DrawTransportSegment(
                "TbTransStep",
                EditorIcons.StepForward,
                active: false,
                enabled: state.CanPauseOrStep,
                first: false,
                last: true,
                width: segW,
                height: btnH,
                activeBgOverride: null,
                tooltip: state.CanPauseOrStep ? "Step single frame" : "Step (available during active simulation/playback)"))
            {
                actions.StepFrame = true;
            }

            drewAny = true;
        }

        if (config.ShowPackButton)
        {
            if (drewAny)
            {
                ImGui.SameLine(0f, MathF.Round(8f * scale));
            }

            string packLabel = GetPackButtonLabel(in state);
            string packTip = state.IsPacking
                ? $"Packing '{state.PackCurrentBundle}' into bundles/...\nClick to cancel."
                : (state.HasStaleBundles
                    ? $"{state.StaleBundleCount} stale bundle(s): {state.StaleBundlesSummary}\nClick to pack raw_assets/ into bundles/."
                    : "All asset bundles are up to date.\nClick to rebuild raw_assets/ into bundles/.");

            bool highlightAmber = state.IsPacking || state.HasStaleBundles;
            if (EditorUi.ToolbarButton(
                "TbPack",
                EditorIcons.Package,
                packLabel,
                packTip,
                enabled: true,
                fill: highlightAmber ? EditorTheme.WarningFill : null,
                hover: highlightAmber ? EditorTheme.WarningHover : null,
                active: highlightAmber ? EditorTheme.WarningActive : null,
                height: btnH))
            {
                if (state.IsPacking)
                {
                    actions.CancelPack = true;
                }
                else
                {
                    actions.PackAssets = true;
                }
            }

            drewAny = true;
        }

        return drewAny ? ImGui.GetItemRectMax().X - barMinX : 0f;
    }

    private static float MeasureToolbarRightZoneWidth(
        in EditorToolbarConfig config,
        string layoutLabel,
        bool compactSearch,
        float scale)
    {
        float gap = MathF.Round(5f * scale);
        float w = 0f;

        if (config.ShowSelectionHistory)
        {
            w += EditorUi.MeasureToolbarButtonWidth(EditorIcons.ChevronLeft, null) +
                 MathF.Round(2f * scale) +
                 EditorUi.MeasureToolbarButtonWidth(EditorIcons.ChevronRight, null) +
                 gap;
        }

        if (config.ShowSearchButton)
        {
            w += (compactSearch ? MathF.Round(76f * scale) : MathF.Round(148f * scale)) + gap;
        }

        if (config.ShowLayoutDropdown)
        {
            w += EditorUi.MeasureToolbarButtonWidth(EditorIcons.LayoutGrid, $"{layoutLabel} {EditorIcons.ChevronDown}") + gap;
        }

        if (config.ShowPreferencesButton)
        {
            w += EditorUi.MeasureToolbarButtonWidth(EditorIcons.Settings, null) + gap;
        }

        // Customize toolbar button is always present
        w += EditorUi.MeasureToolbarButtonWidth(EditorIcons.MoreVertical, null);
        return w;
    }

    private static void DrawToolbarRightZone(
        in EditorShellState state,
        ref EditorLayoutState layout,
        ref EditorPreferencesData prefs,
        ref EditorShellActions actions,
        string layoutLabel,
        bool compactSearch,
        float btnH,
        float scale)
    {
        float gap = MathF.Round(5f * scale);
        bool drewPrev = false;

        if (prefs.Toolbar.ShowSelectionHistory)
        {
            string backTip = string.IsNullOrEmpty(state.BackTooltip)
                ? "Selection History Back (Ctrl+Shift+[)"
                : $"Back: {state.BackTooltip} (Ctrl+Shift+[)";
            string fwdTip = string.IsNullOrEmpty(state.ForwardTooltip)
                ? "Selection History Forward (Ctrl+Shift+])"
                : $"Forward: {state.ForwardTooltip} (Ctrl+Shift+])";

            if (EditorUi.ToolbarButton("TbHistBack", EditorIcons.ChevronLeft, null, backTip, enabled: state.CanGoBack, height: btnH))
            {
                actions.SelectionBack = true;
            }

            ImGui.SameLine(0f, MathF.Round(2f * scale));
            if (EditorUi.ToolbarButton("TbHistFwd", EditorIcons.ChevronRight, null, fwdTip, enabled: state.CanGoForward, height: btnH))
            {
                actions.SelectionForward = true;
            }

            drewPrev = true;
        }

        if (prefs.Toolbar.ShowSearchButton)
        {
            if (drewPrev)
            {
                ImGui.SameLine(0f, gap);
            }

            float searchW = compactSearch ? MathF.Round(76f * scale) : MathF.Round(148f * scale);
            if (DrawQuickSearchPill("TbQuickSearch", searchW, btnH, compactSearch))
            {
                actions.OpenCommandPalette = true;
            }

            drewPrev = true;
        }

        if (prefs.Toolbar.ShowLayoutDropdown)
        {
            if (drewPrev)
            {
                ImGui.SameLine(0f, gap);
            }

            if (EditorUi.ToolbarButton(
                "TbLayoutDrop",
                EditorIcons.LayoutGrid,
                $"{layoutLabel} {EditorIcons.ChevronDown}",
                "Switch or save editor docking layout",
                height: btnH))
            {
                ImGui.OpenPopup("##ToolbarLayoutDropdown");
            }

            if (ImGui.BeginPopup("##ToolbarLayoutDropdown"))
            {
                EditorLayoutManager.DrawLayoutDropdownItems(ref layout, ref prefs, out bool openSaveModal);
                if (openSaveModal)
                {
                    actions.OpenSaveLayoutModal = true;
                }

                ImGui.EndPopup();
            }

            drewPrev = true;
        }

        if (prefs.Toolbar.ShowPreferencesButton)
        {
            if (drewPrev)
            {
                ImGui.SameLine(0f, gap);
            }

            bool prefsOpen = prefs.Panels.Preferences;
            if (EditorUi.ToolbarButton(
                "TbPrefs",
                EditorIcons.Settings,
                null,
                "Editor Preferences (Ctrl+,)",
                fill: prefsOpen ? EditorTheme.SelectionBg : null,
                hover: prefsOpen ? EditorTheme.AccentSoftHover : null,
                active: prefsOpen ? EditorTheme.AccentPrimary : null,
                height: btnH))
            {
                actions.OpenPreferences = true;
            }

            drewPrev = true;
        }

        if (drewPrev)
        {
            ImGui.SameLine(0f, gap);
        }

        if (EditorUi.ToolbarButton("TbCustomize", EditorIcons.MoreVertical, null, "Customize Main Toolbar", height: btnH))
        {
            ImGui.OpenPopup("##ToolbarCustomizePopup");
        }

        DrawCustomizeToolbarPopup(ref prefs, ref actions, scale);
    }

    private static void DrawCustomizeToolbarPopup(
        ref EditorPreferencesData prefs,
        ref EditorShellActions actions,
        float scale)
    {
        if (!ImGui.BeginPopup("##ToolbarCustomizePopup"))
        {
            return;
        }

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.SlidersHorizontal + "  Customize Toolbar");
        EditorUi.PopFont(bold);
        ImGui.Separator();

        float segH = MathF.Round(22f * scale);
        float segW = MathF.Round(66f * scale);
        if (EditorUi.SegmentedButton("TbPreStd", "Standard", prefs.Toolbar.Preset == EditorToolbarPreset.Standard, first: true, last: false, minWidth: segW, height: segH))
        {
            prefs.Toolbar = EditorToolbarConfig.FromPreset(EditorToolbarPreset.Standard);
            actions.PreferencesChanged = true;
        }

        if (EditorUi.SegmentedButton("TbPreCmp", "Compact", prefs.Toolbar.Preset == EditorToolbarPreset.Compact, first: false, last: false, minWidth: segW, height: segH))
        {
            prefs.Toolbar = EditorToolbarConfig.FromPreset(EditorToolbarPreset.Compact);
            actions.PreferencesChanged = true;
        }

        if (EditorUi.SegmentedButton("TbPreMin", "Minimal", prefs.Toolbar.Preset == EditorToolbarPreset.Minimal, first: false, last: true, minWidth: segW, height: segH))
        {
            prefs.Toolbar = EditorToolbarConfig.FromPreset(EditorToolbarPreset.Minimal);
            actions.PreferencesChanged = true;
        }

        ImGui.Spacing();
        bool changed = false;
        changed |= ImGui.Checkbox("Workspace Switcher", ref prefs.Toolbar.ShowWorkspaceSwitcher);
        changed |= ImGui.Checkbox("Workspace Text Labels", ref prefs.Toolbar.ShowWorkspaceLabels);
        changed |= ImGui.Checkbox("Save / Undo / Redo", ref prefs.Toolbar.ShowSaveUndoRedo);
        changed |= ImGui.Checkbox("Play / Pause / Step Transport", ref prefs.Toolbar.ShowTransport);
        changed |= ImGui.Checkbox("Pack Bundles Button", ref prefs.Toolbar.ShowPackButton);
        changed |= ImGui.Checkbox("Selection History (< >)", ref prefs.Toolbar.ShowSelectionHistory);
        changed |= ImGui.Checkbox("Quick Search Pill (Ctrl+K)", ref prefs.Toolbar.ShowSearchButton);
        changed |= ImGui.Checkbox("Layout Dropdown", ref prefs.Toolbar.ShowLayoutDropdown);
        changed |= ImGui.Checkbox("Preferences Gear", ref prefs.Toolbar.ShowPreferencesButton);

        if (changed)
        {
            actions.PreferencesChanged = true;
        }

        ImGui.Separator();
        if (ImGui.MenuItem(EditorIcons.RotateCcw + "  Reset Toolbar Defaults"))
        {
            prefs.Toolbar = EditorToolbarConfig.CreateDefault();
            actions.PreferencesChanged = true;
        }

        ImGui.EndPopup();
    }

    private static bool DrawTransportSegment(
        string id,
        string icon,
        bool active,
        bool enabled,
        bool first,
        bool last,
        float width,
        float height,
        Vector4? activeBgOverride,
        string tooltip)
    {
        ImGui.BeginDisabled(!enabled);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + width, min.Y + height);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##tr_seg", new Vector2(width, height));
        bool hovered = enabled && ImGui.IsItemHovered();
        bool held = enabled && ImGui.IsItemActive();
        ImGui.PopID();
        ImGui.EndDisabled();

        EditorUi.Tooltip(tooltip);

        ImDrawFlags roundFlags = ImDrawFlags.RoundCornersNone;
        if (first && last)
        {
            roundFlags = ImDrawFlags.RoundCornersAll;
        }
        else if (first)
        {
            roundFlags = ImDrawFlags.RoundCornersLeft;
        }
        else if (last)
        {
            roundFlags = ImDrawFlags.RoundCornersRight;
        }

        float alpha = enabled ? 1.0f : 0.56f;
        Vector4 bg;
        Vector4 iconCol;
        if (!enabled)
        {
            bg = new Vector4(EditorTheme.BgButton.X, EditorTheme.BgButton.Y, EditorTheme.BgButton.Z, alpha);
            iconCol = EditorTheme.TextMuted;
        }
        else if (active)
        {
            Vector4 onCol = activeBgOverride ?? EditorTheme.SelectionBg;
            bg = hovered ? EditorTheme.AccentSoftHover : onCol;
            iconCol = EditorTheme.TextOnAccent;
        }
        else if (held)
        {
            bg = EditorTheme.BgButtonActive;
            iconCol = EditorTheme.TextPrimary;
        }
        else if (hovered)
        {
            bg = EditorTheme.BgButtonHover;
            iconCol = EditorTheme.TextPrimary;
        }
        else
        {
            bg = EditorTheme.BgButton;
            iconCol = EditorTheme.TextPrimary;
        }

        float rounding = MathF.Max(2f, ImGui.GetStyle().FrameRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding, roundFlags);
        draw.AddRect(
            min,
            max,
            EditorTheme.ColorU32(active ? EditorTheme.FocusBorder : EditorTheme.BorderSubtle, alpha),
            rounding,
            roundFlags,
            1f);

        Vector2 sz = ImGui.CalcTextSize(icon);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (width - sz.X) * 0.5f), EditorUi.CenteredTextY(min.Y, height, sz.Y)),
            EditorTheme.ColorU32(iconCol),
            icon);

        if (!last)
        {
            ImGui.SameLine(0f, -1f);
        }

        return enabled && clicked;
    }

    private static bool DrawQuickSearchPill(string id, float width, float height, bool compact)
    {
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + width, min.Y + height);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##qsearch", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        bool held = ImGui.IsItemActive();
        ImGui.PopID();
        EditorUi.Tooltip("Open Command Palette & Quick Search (Ctrl+K)");

        float rounding = MathF.Max(3f, ImGui.GetStyle().FrameRounding);
        Vector4 bg = held ? EditorTheme.BgInputActive : (hovered ? EditorTheme.BgInputHover : EditorTheme.BgInput);
        Vector4 border = hovered ? EditorTheme.BorderLight : EditorTheme.BorderSubtle;

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);

        float textY = EditorUi.CenteredTextY(min.Y, height, ImGui.GetTextLineHeight());
        draw.AddText(
            new Vector2(MathF.Round(min.X + 7f), textY),
            EditorTheme.ColorU32(hovered ? EditorTheme.TextPrimary : EditorTheme.TextMuted),
            EditorIcons.Search);

        float iconW = ImGui.CalcTextSize(EditorIcons.Search).X;
        if (!compact)
        {
            draw.AddText(
                new Vector2(MathF.Round(min.X + 7f + iconW + 5f), textY),
                EditorTheme.ColorU32(hovered ? EditorTheme.TextSecondary : EditorTheme.TextMuted),
                "Search...");
        }

        // Right-aligned Ctrl+K keycap hint
        bool mono = EditorUi.PushMono(11.0f);
        const string KeyHint = "Ctrl+K";
        Vector2 hintSz = ImGui.CalcTextSize(KeyHint);
        float chipW = hintSz.X + 8f;
        float chipH = MathF.Round(MathF.Min(height - 6f, hintSz.Y + 4f));
        Vector2 chipMin = new(max.X - chipW - 4f, MathF.Round(min.Y + (height - chipH) * 0.5f));
        Vector2 chipMax = chipMin + new Vector2(chipW, chipH);
        draw.AddRectFilled(chipMin, chipMax, EditorTheme.ColorU32(EditorTheme.BgButton, 0.65f), 3f);
        draw.AddText(
            new Vector2(MathF.Round(chipMin.X + 4f), EditorUi.CenteredTextY(chipMin.Y, chipH, hintSz.Y)),
            EditorTheme.ColorU32(EditorTheme.TextSecondary),
            KeyHint);
        EditorUi.PopFont(mono);

        return clicked;
    }

    private static bool DrawStatusChip(
        string id,
        string text,
        float width,
        float height,
        Vector4 textColor,
        Vector4 baseBg,
        string tooltip)
    {
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + width, min.Y + height);

        bool clicked = ImGui.InvisibleButton(id, new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        EditorUi.Tooltip(tooltip);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        if (hovered)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.55f), 3f);
        }
        else if (baseBg.W > 0.01f)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(baseBg), 3f);
        }

        Vector2 sz = ImGui.CalcTextSize(text);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (width - sz.X) * 0.5f), EditorUi.CenteredTextY(min.Y, height, sz.Y)),
            EditorTheme.ColorU32(hovered ? EditorTheme.TextPrimary : textColor),
            text);

        return clicked;
    }

    private static string GetPackButtonLabel(in EditorShellState state)
    {
        if (state.IsPacking)
        {
            return string.IsNullOrWhiteSpace(state.PackStatusLabel) ? "Packing..." : state.PackStatusLabel;
        }

        return state.HasStaleBundles ? "Pack *" : "Pack";
    }

    private static string GetShortThemeName(EditorThemePreset preset)
    {
        switch (preset)
        {
            case EditorThemePreset.Unity7Graphite:
                return "Graphite";

            case EditorThemePreset.BringObsidian:
                return "Obsidian";

            case EditorThemePreset.MidnightSlate:
                return "Midnight";

            case EditorThemePreset.LightStudio:
                return "Light";

            case EditorThemePreset.HighContrast:
                return "Contrast";

            default:
                return "Graphite";
        }
    }

    private static Vector4 GetChromeMutedTextColor()
    {
        return EditorTheme.IsLightTheme ? new Vector4(0.08f, 0.08f, 0.08f, 1.0f) : EditorTheme.TextMuted;
    }

    private static string SingleLineText(string text)
    {
        int nl = text.IndexOfAny(new[] { '\r', '\n' });
        return nl >= 0 ? text.Substring(0, nl) : text;
    }
}
