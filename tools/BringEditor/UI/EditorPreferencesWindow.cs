using System;
using System.Collections.Generic;
using System.Numerics;
using BringEditor.Core;
using BringEditor.ImGuiBackend;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

public enum PreferencesTab : byte
{
    Appearance = 0,
    LayoutAndToolbar = 1,
    ViewportAndOverlays = 2,
    General = 3,
    Shortcuts = 4,
}

/// <summary>
/// Pure data state for the dockable/floating Unity 7 <see cref="EditorPreferencesWindow"/>.
/// </summary>
public struct EditorPreferencesWindowState
{
    public PreferencesTab ActiveTab;
    public string SearchFilter;
    public string ShortcutFilter;
    public bool DirtyFlag;
    public bool ResetConfirmPending;

    public static EditorPreferencesWindowState CreateDefault()
    {
        return new EditorPreferencesWindowState
        {
            ActiveTab = PreferencesTab.Appearance,
            SearchFilter = string.Empty,
            ShortcutFilter = string.Empty,
            DirtyFlag = false,
            ResetConfirmPending = false,
        };
    }
}

/// <summary>
/// Searchable 2-pane Unity 7 Preferences window (<see cref="EditorPanels.Preferences"/>)
/// covering Appearance (themes, swatches, scale, density, rounding, Playmode tint),
/// Layout &amp; Toolbar, Viewport &amp; Overlays, General workflow, and categorized Shortcuts.
/// </summary>
public static class EditorPreferencesWindow
{
    private readonly struct ShortcutEntry
    {
        public readonly string Category;
        public readonly string Action;
        public readonly string Keys;
        public readonly string Description;

        public ShortcutEntry(string category, string action, string keys, string description)
        {
            Category = category;
            Action = action;
            Keys = keys;
            Description = description;
        }
    }

    private static readonly ShortcutEntry[] s_shortcuts =
    {
        new("Navigation", "Command Palette / Quick Search", "Ctrl+K", "Search actions, panels, layouts, scene objects, assets, and themes."),
        new("Navigation", "Open Preferences", "Ctrl+,", "Open or focus the Editor Preferences window."),
        new("Navigation", "Selection History Back", "Ctrl+Shift+[", "Navigate to the previous selection in history."),
        new("Navigation", "Selection History Forward", "Ctrl+Shift+]", "Navigate forward in selection history."),
        new("Navigation", "Focus Selected in Viewport", "F", "Frame the active selection cleanly in the Viewport camera."),

        new("Viewport & Tools", "View / Orbit Tool", "Q", "Switch to camera view/orbit tool without gizmo handles."),
        new("Viewport & Tools", "Move Gizmo", "W", "Activate translation gizmo in Level workspace."),
        new("Viewport & Tools", "Rotate Gizmo", "E", "Activate rotation gizmo in Level workspace."),
        new("Viewport & Tools", "Scale Gizmo", "R", "Activate scale gizmo in Level workspace."),
        new("Viewport & Tools", "Viewport Overlays Menu", "`", "Open the floating Viewport Overlays visibility & preset menu."),
        new("Viewport & Tools", "Orbit / Look Camera", "RMB+Drag", "Rotate 3D viewport camera around focus target."),
        new("Viewport & Tools", "Pan Camera", "MMB+Drag", "Pan viewport camera across view plane."),

        new("Editing", "Save Active Document", "Ctrl+S", "Save the active scene, UI layout, VFX, or Look preset."),
        new("Editing", "Save All Scenes", "Ctrl+Shift+S", "Save all open primary and additive scenes in Level workspace."),
        new("Editing", "Undo", "Ctrl+Z", "Undo the last authoring change."),
        new("Editing", "Redo", "Ctrl+Y", "Redo the last undone change (also Ctrl+Shift+Z)."),
        new("Editing", "Duplicate Selected", "Ctrl+D", "Duplicate the active object, collider, marker, or UI node."),
        new("Editing", "Delete Selected", "Del", "Remove the selected item from the active document."),
        new("Editing", "Group Under Empty Parent", "Ctrl+Shift+G", "Wrap the selected level object(s) under a shared Empty container."),

        new("Layout & Windows", "Maximize / Restore Panel", "Shift+Space", "Expand the focused panel to fill the dock host without altering saved layouts."),

        new("Play & Pack", "Play / Restart Game", "F5", "Auto-pack stale bundles (if enabled), build, and launch the game."),
        new("Play & Pack", "Stop Game", "Shift+F5", "Stop the active build or running game process."),
    };

    public static void Draw(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        ref EditorLayoutState layout,
        ref bool isOpen,
        out bool themeOrStyleChanged,
        out bool resetLayoutRequested,
        out bool saveLayoutRequested,
        out EditorLayoutPreset? applyPresetRequested,
        out string? loadUserLayoutRequested)
    {
        Draw(
            ref state,
            ref prefs,
            ref layout,
            ref isOpen,
            ImGuiWindowFlags.None,
            out themeOrStyleChanged,
            out resetLayoutRequested,
            out saveLayoutRequested,
            out applyPresetRequested,
            out loadUserLayoutRequested);
    }

    public static void Draw(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        ref EditorLayoutState layout,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags,
        out bool themeOrStyleChanged,
        out bool resetLayoutRequested,
        out bool saveLayoutRequested,
        out EditorLayoutPreset? applyPresetRequested,
        out string? loadUserLayoutRequested)
    {
        Draw(
            ref state,
            ref prefs,
            ref layout,
            ref isOpen,
            extraWindowFlags,
            schemaRegistry: null,
            pluginHost: null,
            out themeOrStyleChanged,
            out resetLayoutRequested,
            out saveLayoutRequested,
            out applyPresetRequested,
            out loadUserLayoutRequested,
            out _);
    }

    public static void Draw(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        ref EditorLayoutState layout,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags,
        EditorSchemaRegistry? schemaRegistry,
        EditorPluginHost? pluginHost,
        out bool themeOrStyleChanged,
        out bool resetLayoutRequested,
        out bool saveLayoutRequested,
        out EditorLayoutPreset? applyPresetRequested,
        out string? loadUserLayoutRequested,
        out bool reloadExtensionsRequested)
    {
        themeOrStyleChanged = false;
        resetLayoutRequested = false;
        saveLayoutRequested = false;
        applyPresetRequested = null;
        loadUserLayoutRequested = null;
        reloadExtensionsRequested = false;

        if (!isOpen)
        {
            return;
        }

        state.SearchFilter ??= string.Empty;
        state.ShortcutFilter ??= string.Empty;

        float scale = EditorTheme.ActiveScale;
        bool isMaximized = (extraWindowFlags & ImGuiWindowFlags.NoResize) != 0;
        if (!isMaximized)
        {
            ImGui.SetNextWindowSize(new Vector2(MathF.Round(780f * scale), MathF.Round(540f * scale)), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSizeConstraints(
                new Vector2(MathF.Round(560f * scale), MathF.Round(360f * scale)),
                new Vector2(float.MaxValue, float.MaxValue));
        }

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, isMaximized ? 0.0f : 1.0f);
        ImGui.PushStyleColor(ImGuiCol.Border, EditorTheme.BorderLight);
        bool visible = ImGui.Begin(EditorPanels.Preferences, ref isOpen, extraWindowFlags);
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(2);

        if (visible)
        {
            if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            {
                EditorLayoutManager.TrackFocusedPanel(ref layout, EditorPanels.Preferences);
            }

            float sidebarW = MathF.Round(175f * scale);
            float totalH = MathF.Max(120f, ImGui.GetContentRegionAvail().Y);

            // LEFT SIDEBAR
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(MathF.Round(8f * scale), MathF.Round(8f * scale)));
            if (ImGui.BeginChild("##PrefsSidebar", new Vector2(sidebarW, totalH), ImGuiChildFlags.None, ImGuiWindowFlags.None))
            {
                DrawSidebar(ref state, ref prefs, ref themeOrStyleChanged, ref resetLayoutRequested, scale);
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();

            // Crisp vertical hairline divider between sidebar and detail pane
            Vector2 divTop = new(ImGui.GetItemRectMax().X, ImGui.GetItemRectMin().Y);
            Vector2 divBot = new(ImGui.GetItemRectMax().X, ImGui.GetItemRectMax().Y);
            ImGui.GetWindowDrawList().AddLine(divTop, divBot, EditorTheme.ColorU32(EditorTheme.BorderSubtle), 1f);

            ImGui.SameLine(0f, 1f);

            // RIGHT DETAIL PANE
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(MathF.Round(16f * scale), MathF.Round(14f * scale)));
            if (ImGui.BeginChild("##PrefsDetailPane", Vector2.Zero, ImGuiChildFlags.None, ImGuiWindowFlags.None))
            {
                switch (state.ActiveTab)
                {
                    case PreferencesTab.Appearance:
                        DrawAppearanceTab(ref state, ref prefs, ref themeOrStyleChanged, scale);
                        break;

                    case PreferencesTab.LayoutAndToolbar:
                        DrawLayoutAndToolbarTab(
                            ref state,
                            ref prefs,
                            ref layout,
                            ref resetLayoutRequested,
                            ref saveLayoutRequested,
                            ref applyPresetRequested,
                            ref loadUserLayoutRequested,
                            scale);
                        break;

                    case PreferencesTab.ViewportAndOverlays:
                        DrawViewportAndOverlaysTab(ref state, ref prefs, scale);
                        break;

                    case PreferencesTab.General:
                        DrawGeneralTab(
                            ref state,
                            ref prefs,
                            schemaRegistry,
                            pluginHost,
                            ref themeOrStyleChanged,
                            ref resetLayoutRequested,
                            ref reloadExtensionsRequested,
                            scale);
                        break;

                    case PreferencesTab.Shortcuts:
                        DrawShortcutsTab(ref state, scale);
                        break;
                }
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();
        }

        ImGui.End();
    }

    private static void DrawSidebar(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        ref bool themeOrStyleChanged,
        ref bool resetLayoutRequested,
        float scale)
    {
        if (EditorUi.SearchInput("PrefsSidebarSearch", "Search...", ref state.SearchFilter, width: -1f))
        {
            if (!string.IsNullOrWhiteSpace(state.SearchFilter) && !TabMatchesFilter(state.ActiveTab, state.SearchFilter))
            {
                for (int i = 0; i <= (int)PreferencesTab.Shortcuts; i++)
                {
                    PreferencesTab candidate = (PreferencesTab)i;
                    if (TabMatchesFilter(candidate, state.SearchFilter))
                    {
                        state.ActiveTab = candidate;
                        break;
                    }
                }
            }
        }

        ImGui.Dummy(new Vector2(0f, MathF.Round(6f * scale)));

        float navH = MathF.Round(28f * scale);
        bool hasSearch = !string.IsNullOrWhiteSpace(state.SearchFilter);

        DrawSidebarNavItem(ref state, PreferencesTab.Appearance, EditorIcons.Palette, "Appearance", navH, scale, hasSearch);
        DrawSidebarNavItem(ref state, PreferencesTab.LayoutAndToolbar, EditorIcons.LayoutGrid, "Layout & Toolbar", navH, scale, hasSearch);
        DrawSidebarNavItem(ref state, PreferencesTab.ViewportAndOverlays, EditorIcons.Monitor, "Viewport & Overlays", navH, scale, hasSearch);
        DrawSidebarNavItem(ref state, PreferencesTab.General, EditorIcons.SlidersHorizontal, "General", navH, scale, hasSearch);
        DrawSidebarNavItem(ref state, PreferencesTab.Shortcuts, EditorIcons.Keyboard, "Shortcuts", navH, scale, hasSearch);

        // Push Reset Defaults button cleanly to the bottom of the sidebar with comfortable bottom margin
        float footerReserve = state.ResetConfirmPending ? MathF.Round(80f * scale) : MathF.Round(52f * scale);
        float remainingY = ImGui.GetContentRegionAvail().Y - footerReserve;
        if (remainingY > 8f)
        {
            ImGui.Dummy(new Vector2(0f, remainingY));
        }

        ImGui.Separator();
        ImGui.Dummy(new Vector2(0f, MathF.Round(4f * scale)));

        float btnH = MathF.Round(24f * scale);
        if (!state.ResetConfirmPending)
        {
            if (DrawFullWidthButton("PrefsResetStart", EditorIcons.RotateCcw + "  Reset Defaults", btnH, danger: false))
            {
                state.ResetConfirmPending = true;
            }
        }
        else
        {
            if (DrawFullWidthButton("PrefsResetConfirm", EditorIcons.AlertTriangle + "  Confirm Reset?", btnH, danger: true))
            {
                prefs = EditorPreferencesData.CreateDefault();
                prefs.Panels.Preferences = true;
                themeOrStyleChanged = true;
                resetLayoutRequested = true;
                state.DirtyFlag = true;
                state.ResetConfirmPending = false;
            }

            ImGui.Dummy(new Vector2(0f, MathF.Round(3f * scale)));
            if (DrawFullWidthButton("PrefsResetCancel", "Cancel", MathF.Round(22f * scale), danger: false))
            {
                state.ResetConfirmPending = false;
            }
        }

        ImGui.Dummy(new Vector2(0f, MathF.Round(6f * scale)));
    }

    private static void DrawSidebarNavItem(
        ref EditorPreferencesWindowState state,
        PreferencesTab tab,
        string icon,
        string label,
        float height,
        float scale,
        bool hasSearch)
    {
        bool active = state.ActiveTab == tab;
        bool matches = !hasSearch || TabMatchesFilter(tab, state.SearchFilter);
        float availW = MathF.Max(60f, ImGui.GetContentRegionAvail().X);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + availW, min.Y + height);

        ImGui.PushID((int)tab);
        bool clicked = ImGui.InvisibleButton("##pref_nav", new Vector2(availW, height));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        if (clicked)
        {
            state.ActiveTab = tab;
            state.ResetConfirmPending = false;
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);

        if (active)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.SelectionBg), rounding);
            draw.AddRectFilled(
                new Vector2(min.X, min.Y + 4f),
                new Vector2(min.X + 2.5f, max.Y - 4f),
                EditorTheme.ColorU32(EditorTheme.FocusBorder),
                1f);
        }
        else if (hovered)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.RowHover), rounding);
        }

        Vector4 iconCol = active
            ? EditorTheme.TextOnAccent
            : (matches ? EditorTheme.TextSecondary : EditorTheme.TextMuted);
        Vector4 textCol = active
            ? EditorTheme.TextOnAccent
            : (matches ? EditorTheme.TextPrimary : EditorTheme.TextMuted);

        float textY = EditorUi.CenteredTextY(min.Y, height, ImGui.GetTextLineHeight());
        draw.AddText(new Vector2(MathF.Round(min.X + 9f * scale), textY), EditorTheme.ColorU32(iconCol), icon);

        bool bold = active && EditorUi.PushSemiBold();
        float labelY = EditorUi.CenteredTextY(min.Y, height, ImGui.GetTextLineHeight());
        draw.PushClipRect(new Vector2(min.X + MathF.Round(28f * scale), min.Y), new Vector2(max.X - 6f, max.Y), true);
        draw.AddText(new Vector2(MathF.Round(min.X + 28f * scale), labelY), EditorTheme.ColorU32(textCol), label);
        draw.PopClipRect();
        EditorUi.PopFont(bold);

        if (hasSearch && matches && !active)
        {
            draw.AddCircleFilled(
                new Vector2(max.X - MathF.Round(8f * scale), min.Y + height * 0.5f),
                3.0f,
                EditorTheme.ColorU32(EditorTheme.AccentPrimary),
                10);
        }

        ImGui.Dummy(new Vector2(0f, MathF.Round(2f * scale)));
    }

    private static void DrawAppearanceTab(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        ref bool themeOrStyleChanged,
        float scale)
    {
        DrawPaneHeader(
            EditorIcons.Palette,
            "Appearance",
            "Customize studio theme preset, accent color, UI scaling, spacing density, and playmode tint.");

        // 1. Theme Preset Cards (2-column visual swatch grid)
        if (EditorUi.BeginSection("PrefsSecThemes", EditorIcons.Palette, "Theme Preset", defaultOpen: true))
        {
            float availW = MathF.Max(240f, ImGui.GetContentRegionAvail().X);
            float cardGap = MathF.Round(8f * scale);
            int cols = availW >= MathF.Round(420f * scale) ? 2 : 1;
            float cardW = cols == 2 ? MathF.Floor((availW - cardGap) * 0.5f) : availW;
            float cardH = MathF.Round(56f * scale);

            for (int i = 0; i <= (int)EditorThemePreset.HighContrast; i++)
            {
                EditorThemePreset preset = (EditorThemePreset)i;
                if (cols == 2 && (i & 1) == 1)
                {
                    ImGui.SameLine(0f, cardGap);
                }

                if (DrawThemePresetCard(preset, prefs.Theme == preset, cardW, cardH, scale))
                {
                    if (prefs.Theme != preset)
                    {
                        prefs.Theme = preset;
                        themeOrStyleChanged = true;
                        state.DirtyFlag = true;
                    }
                }
            }

            EditorUi.EndSection();
        }

        // 2. Accent Color
        if (EditorUi.BeginSection("PrefsSecAccent", EditorIcons.Sparkles, "Accent Color", defaultOpen: true))
        {
            if (ImGui.Checkbox("Use Custom Accent Color", ref prefs.UseCustomAccent))
            {
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            ReadOnlySpan<EditorAccentSwatch> swatches = EditorTheme.GetAccentSwatches();
            for (int i = 0; i < swatches.Length; i++)
            {
                if (i > 0)
                {
                    ImGui.SameLine(0f, MathF.Round(8f * scale));
                }

                EditorAccentSwatch swatch = swatches[i];
                bool isSelected = prefs.UseCustomAccent && ColorsClose(prefs.CustomAccentRgb, swatch.Color);
                if (EditorUi.DrawAccentSwatch($"PrefsAccent_{i}", swatch.Color, isSelected, swatch.Name, size: 22f))
                {
                    prefs.UseCustomAccent = true;
                    prefs.CustomAccentRgb = swatch.Color;
                    themeOrStyleChanged = true;
                    state.DirtyFlag = true;
                }
            }

            ImGui.Spacing();
            Vector3 accentRgb = new(prefs.CustomAccentRgb.X, prefs.CustomAccentRgb.Y, prefs.CustomAccentRgb.Z);
            ImGui.SetNextItemWidth(MathF.Round(220f * scale));
            if (ImGui.ColorEdit3("Custom RGB##AccentRgb", ref accentRgb, ImGuiColorEditFlags.None))
            {
                prefs.UseCustomAccent = true;
                prefs.CustomAccentRgb = new Vector4(accentRgb.X, accentRgb.Y, accentRgb.Z, 1.0f);
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }

        // 3. UI Scale & DPI
        if (EditorUi.BeginSection("PrefsSecScale", EditorIcons.Monitor, "UI Scale & DPI", defaultOpen: true))
        {
            float scalePct = prefs.UiScale * 100f;
            float availW = MathF.Max(160f, ImGui.GetContentRegionAvail().X);
            float resetW = MathF.Round(72f * scale);
            ImGui.SetNextItemWidth(MathF.Max(100f, availW - resetW - MathF.Round(8f * scale)));
            if (ImGui.SliderFloat("##UiScaleSlider", ref scalePct, 85f, 150f, "UI Scale: %.0f%%", ImGuiSliderFlags.ClampOnInput))
            {
                prefs.UiScale = Math.Clamp(MathF.Round(scalePct) / 100f, EditorPreferencesData.MinUiScale, EditorPreferencesData.MaxUiScale);
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            ImGui.SameLine(0f, MathF.Round(6f * scale));
            if (EditorUi.ToolbarButton("PrefsResetScale", EditorIcons.RotateCcw, "100%", "Reset UI Scale to 100%", height: ImGui.GetFrameHeight()))
            {
                prefs.UiScale = EditorPreferencesData.DefaultUiScale;
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            if (ImGui.Checkbox("Auto OS Display DPI Scaling", ref prefs.UseSystemDpi))
            {
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            ImGui.SameLine(0f, MathF.Round(10f * scale));
            ImGuiFieldHelpers.TextDisabledUnformatted($"(Detected DPI: {EditorTheme.ActiveDpiScale * 100f:F0}%)");

            EditorUi.EndSection();
        }

        // 4. Density, Corner Rounding & Row Shading
        if (EditorUi.BeginSection("PrefsSecDensity", EditorIcons.SlidersHorizontal, "Density & Geometry", defaultOpen: true))
        {
            float segH = MathF.Round(24f * scale);
            float segW = MathF.Round(96f * scale);

            ImGuiFieldHelpers.TextDisabledUnformatted("Spacing Density");
            if (EditorUi.SegmentedButton("DenCompact", "Compact", prefs.Density == EditorDensityPreset.Compact, first: true, last: false, minWidth: segW, height: segH))
            {
                prefs.Density = EditorDensityPreset.Compact;
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("DenDefault", "Default", prefs.Density == EditorDensityPreset.Default, first: false, last: false, minWidth: segW, height: segH))
            {
                prefs.Density = EditorDensityPreset.Default;
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("DenComfy", "Comfortable", prefs.Density == EditorDensityPreset.Comfortable, first: false, last: true, minWidth: segW, height: segH))
            {
                prefs.Density = EditorDensityPreset.Comfortable;
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            ImGuiFieldHelpers.TextDisabledUnformatted("Corner Rounding");
            if (EditorUi.SegmentedButton("RndSharp", "Sharp", prefs.Rounding == EditorRoundingPreset.Sharp, first: true, last: false, minWidth: segW, height: segH))
            {
                prefs.Rounding = EditorRoundingPreset.Sharp;
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("RndStd", "Standard", prefs.Rounding == EditorRoundingPreset.Standard, first: false, last: false, minWidth: segW, height: segH))
            {
                prefs.Rounding = EditorRoundingPreset.Standard;
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("RndSoft", "Soft", prefs.Rounding == EditorRoundingPreset.Soft, first: false, last: true, minWidth: segW, height: segH))
            {
                prefs.Rounding = EditorRoundingPreset.Soft;
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            if (ImGui.Checkbox("Alternating Zebra Row Shading", ref prefs.AlternatingRows))
            {
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }

        // 5. Playmode Tint
        if (EditorUi.BeginSection("PrefsSecPlayTint", EditorIcons.Play, "Playmode Tint", defaultOpen: true))
        {
            if (ImGui.Checkbox("Tint Editor Chrome While Game Is Running", ref prefs.PlaymodeTintEnabled))
            {
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            Vector3 tintRgb = new(prefs.PlaymodeTintColor.X, prefs.PlaymodeTintColor.Y, prefs.PlaymodeTintColor.Z);
            ImGui.SetNextItemWidth(MathF.Round(220f * scale));
            if (ImGui.ColorEdit3("Playmode Tint##PlayTintRgb", ref tintRgb, ImGuiColorEditFlags.None))
            {
                prefs.PlaymodeTintColor = new Vector4(tintRgb.X, tintRgb.Y, tintRgb.Z, 1.0f);
                themeOrStyleChanged = true;
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }
    }

    private static void DrawLayoutAndToolbarTab(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        ref EditorLayoutState layout,
        ref bool resetLayoutRequested,
        ref bool saveLayoutRequested,
        ref EditorLayoutPreset? applyPresetRequested,
        ref string? loadUserLayoutRequested,
        float scale)
    {
        DrawPaneHeader(
            EditorIcons.LayoutGrid,
            "Layout & Toolbar",
            "Switch built-in Unity 7 docking layouts, manage saved layouts, toggle panels, and customize toolbar groups.");

        float btnH = MathF.Round(24f * scale);

        // 1. Active & Built-In Layouts
        if (EditorUi.BeginSection("PrefsSecLayouts", EditorIcons.LayoutGrid, "Docking Layouts", defaultOpen: true))
        {
            ImGuiFieldHelpers.TextDisabledUnformatted($"Active Layout: {EditorLayoutManager.GetActiveLayoutDisplayLabel(in layout)}");
            ImGui.Spacing();

            float btnGap = MathF.Round(6f * scale);
            float rowAvailW = MathF.Max(160f, ImGui.GetContentRegionAvail().X);
            float usedRowW = 0f;
            for (int i = 0; i <= (int)EditorLayoutPreset.FocusedViewport; i++)
            {
                EditorLayoutPreset preset = (EditorLayoutPreset)i;
                bool active = !layout.IsUserLayoutActive && layout.ActivePreset == preset;
                string presetLabel = EditorLayoutManager.GetPresetDisplayName(preset);
                float estBtnW = ImGui.CalcTextSize(EditorIcons.LayoutPanelLeft + " " + presetLabel).X + 20f;
                if (i > 0 && usedRowW + btnGap + estBtnW <= rowAvailW)
                {
                    ImGui.SameLine(0f, btnGap);
                    usedRowW += btnGap + estBtnW;
                }
                else
                {
                    usedRowW = estBtnW;
                }

                if (EditorUi.ToolbarButton(
                    $"PrefsLay_{i}",
                    EditorIcons.LayoutPanelLeft,
                    presetLabel,
                    EditorLayoutManager.GetPresetDescription(preset),
                    fill: active ? EditorTheme.SelectionBg : null,
                    hover: active ? EditorTheme.AccentSoftHover : null,
                    active: active ? EditorTheme.AccentPrimary : null,
                    height: btnH))
                {
                    applyPresetRequested = preset;
                    state.DirtyFlag = true;
                }
            }

            ImGui.Spacing();
            if (EditorUi.ToolbarButton("PrefsSaveLayout", EditorIcons.Save, "Save Current Layout...", "Save current docking arrangement as a named preset", height: btnH))
            {
                saveLayoutRequested = true;
                layout.OpenSaveLayoutModalRequested = true;
            }

            ImGui.SameLine(0f, MathF.Round(6f * scale));
            if (EditorUi.ToolbarButton("PrefsResetLayout", EditorIcons.RotateCcw, "Reset to Default", "Restore classic Unity 7 Default layout", height: btnH))
            {
                resetLayoutRequested = true;
                state.DirtyFlag = true;
            }

            // Saved User Layouts list
            string[] userLayouts = EditorPreferencesSystem.ListUserLayouts();
            if (userLayouts.Length > 0)
            {
                ImGui.Spacing();
                ImGuiFieldHelpers.TextDisabledUnformatted("Saved User Layouts");
                for (int i = 0; i < userLayouts.Length; i++)
                {
                    string userName = userLayouts[i];
                    bool isCurrent = layout.IsUserLayoutActive &&
                                     string.Equals(layout.ActiveLayoutName, userName, StringComparison.OrdinalIgnoreCase);
                    ImGui.PushID(i);
                    float loadBtnW = EditorUi.MeasureToolbarButtonWidth(EditorIcons.FolderOpen, "Load");
                    float delBtnW = EditorUi.MeasureToolbarButtonWidth(EditorIcons.Trash, null);
                    float btnGapX = MathF.Round(4f * scale);
                    float btnsTotalW = loadBtnW + btnGapX + delBtnW;
                    float rowAvail = MathF.Max(btnsTotalW + 40f, ImGui.GetContentRegionAvail().X);
                    float startCursorX = ImGui.GetCursorPosX();
                    float rightBtnsX = startCursorX + rowAvail - btnsTotalW;
                    float labelMaxW = MathF.Max(32f, rightBtnsX - startCursorX - MathF.Round(8f * scale));
                    string clippedLayoutName = EditorUi.TruncateTextWithEllipsis($"{EditorIcons.Star}  {userName}", labelMaxW);

                    ImGui.AlignTextToFramePadding();
                    ImGui.PushStyleColor(ImGuiCol.Text, isCurrent ? EditorTheme.AccentBright : EditorTheme.TextPrimary);
                    ImGui.TextUnformatted(clippedLayoutName);
                    ImGui.PopStyleColor();
                    if (!string.Equals(clippedLayoutName, $"{EditorIcons.Star}  {userName}", StringComparison.Ordinal))
                    {
                        EditorUi.Tooltip(userName);
                    }

                    float layoutRowBtnH = MathF.Round(ImGui.GetFrameHeight());
                    ImGui.SameLine(rightBtnsX);
                    if (EditorUi.ToolbarButton("LoadUsr", EditorIcons.FolderOpen, "Load", "Load this saved layout", height: layoutRowBtnH))
                    {
                        loadUserLayoutRequested = userName;
                        state.DirtyFlag = true;
                    }

                    ImGui.SameLine(0f, btnGapX);
                    if (EditorUi.ToolbarButton("DelUsr", EditorIcons.Trash, null, $"Delete saved layout '{userName}'", height: layoutRowBtnH))
                    {
                        EditorLayoutManager.DeleteNamedLayout(ref layout, ref prefs, userName);
                        state.DirtyFlag = true;
                    }

                    ImGui.PopID();
                }
            }

            EditorUi.EndSection();
        }

        // 2. Panel Visibility
        if (EditorUi.BeginSection("PrefsSecPanels", EditorIcons.PanelLeft, "Panel Visibility", defaultOpen: true))
        {
            bool panelChanged = false;
            if (ImGui.BeginTable("##PrefsPanelGrid", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                panelChanged |= ImGui.Checkbox("Hierarchy", ref prefs.Panels.Hierarchy);
                ImGui.TableSetColumnIndex(1);
                panelChanged |= ImGui.Checkbox("Viewport", ref prefs.Panels.Viewport);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                panelChanged |= ImGui.Checkbox("Inspector", ref prefs.Panels.Inspector);
                ImGui.TableSetColumnIndex(1);
                panelChanged |= ImGui.Checkbox("Asset Browser", ref prefs.Panels.AssetBrowser);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                panelChanged |= ImGui.Checkbox("Console", ref prefs.Panels.Console);
                ImGui.TableSetColumnIndex(1);
                panelChanged |= ImGui.Checkbox("Preferences", ref prefs.Panels.Preferences);

                ImGui.EndTable();
            }

            if (panelChanged)
            {
                if (EditorLayoutManager.HasMaximizedPanel(in layout))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref layout);
                }

                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            if (EditorUi.ToolbarButton("PrefsShowAllPanels", EditorIcons.Eye, "Show All Standard Panels", height: btnH))
            {
                prefs.Panels.ResetStandardPanels();
                if (EditorLayoutManager.HasMaximizedPanel(in layout))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref layout);
                }

                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }

        // 3. Main Toolbar & Status Bar
        if (EditorUi.BeginSection("PrefsSecToolbar", EditorIcons.SlidersHorizontal, "Main Toolbar & Status Bar", defaultOpen: true))
        {
            float segW = MathF.Round(96f * scale);
            ImGuiFieldHelpers.TextDisabledUnformatted("Toolbar Preset");
            if (EditorUi.SegmentedButton("PrTbStd", "Standard", prefs.Toolbar.Preset == EditorToolbarPreset.Standard, first: true, last: false, minWidth: segW, height: btnH))
            {
                prefs.Toolbar = EditorToolbarConfig.FromPreset(EditorToolbarPreset.Standard);
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("PrTbCmp", "Compact", prefs.Toolbar.Preset == EditorToolbarPreset.Compact, first: false, last: false, minWidth: segW, height: btnH))
            {
                prefs.Toolbar = EditorToolbarConfig.FromPreset(EditorToolbarPreset.Compact);
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("PrTbMin", "Minimal", prefs.Toolbar.Preset == EditorToolbarPreset.Minimal, first: false, last: true, minWidth: segW, height: btnH))
            {
                prefs.Toolbar = EditorToolbarConfig.FromPreset(EditorToolbarPreset.Minimal);
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            bool tbChanged = false;
            if (ImGui.BeginTable("##PrefsToolbarGrid", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                tbChanged |= ImGui.Checkbox("Workspace Switcher", ref prefs.Toolbar.ShowWorkspaceSwitcher);
                ImGui.TableSetColumnIndex(1);
                tbChanged |= ImGui.Checkbox("Workspace Labels", ref prefs.Toolbar.ShowWorkspaceLabels);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                tbChanged |= ImGui.Checkbox("Save / Undo / Redo", ref prefs.Toolbar.ShowSaveUndoRedo);
                ImGui.TableSetColumnIndex(1);
                tbChanged |= ImGui.Checkbox("Play / Pause / Step", ref prefs.Toolbar.ShowTransport);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                tbChanged |= ImGui.Checkbox("Pack Bundles Button", ref prefs.Toolbar.ShowPackButton);
                ImGui.TableSetColumnIndex(1);
                tbChanged |= ImGui.Checkbox("Selection History (< >)", ref prefs.Toolbar.ShowSelectionHistory);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                tbChanged |= ImGui.Checkbox("Quick Search (Ctrl+K)", ref prefs.Toolbar.ShowSearchButton);
                ImGui.TableSetColumnIndex(1);
                tbChanged |= ImGui.Checkbox("Layout Dropdown", ref prefs.Toolbar.ShowLayoutDropdown);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                tbChanged |= ImGui.Checkbox("Preferences Gear", ref prefs.Toolbar.ShowPreferencesButton);
                ImGui.TableSetColumnIndex(1);
                tbChanged |= ImGui.Checkbox("Status Bar Shortcut Helper", ref prefs.ShowShortcutHelperBar);

                ImGui.EndTable();
            }

            if (tbChanged)
            {
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }
    }

    private static void DrawViewportAndOverlaysTab(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        float scale)
    {
        DrawPaneHeader(
            EditorIcons.Monitor,
            "Viewport & Overlays",
            "Configure Unity 7 translucent floating viewport overlays, presets, and overlay opacity (press ` in Viewport).");

        if (EditorUi.BeginSection("PrefsSecOvMaster", EditorIcons.Eye, "Overlay Visibility & Presets", defaultOpen: true))
        {
            if (ImGui.Checkbox("Show Viewport Overlays (`)", ref prefs.Overlays.ShowOverlays))
            {
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            float segH = MathF.Round(24f * scale);
            float segW = MathF.Round(102f * scale);
            ImGuiFieldHelpers.TextDisabledUnformatted("Overlay Preset");
            if (EditorUi.SegmentedButton("OvPreDef", "Default", prefs.Overlays.Preset == EditorOverlayPreset.Default, first: true, last: false, minWidth: segW, height: segH))
            {
                float savedOpacity = prefs.Overlays.Opacity;
                prefs.Overlays = EditorOverlayConfig.FromPreset(EditorOverlayPreset.Default);
                prefs.Overlays.Opacity = savedOpacity;
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("OvPreMin", "Minimal", prefs.Overlays.Preset == EditorOverlayPreset.Minimal, first: false, last: false, minWidth: segW, height: segH))
            {
                float savedOpacity = prefs.Overlays.Opacity;
                prefs.Overlays = EditorOverlayConfig.FromPreset(EditorOverlayPreset.Minimal);
                prefs.Overlays.Opacity = savedOpacity;
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton("OvPreClean", "Clean Canvas", prefs.Overlays.Preset == EditorOverlayPreset.CleanCanvas, first: false, last: true, minWidth: segW, height: segH))
            {
                float savedOpacity = prefs.Overlays.Opacity;
                prefs.Overlays = EditorOverlayConfig.FromPreset(EditorOverlayPreset.CleanCanvas);
                prefs.Overlays.Opacity = savedOpacity;
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            bool ovChanged = false;
            if (ImGui.BeginTable("##PrefsOverlayGrid", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ovChanged |= ImGui.Checkbox("Tools Rail (Q/W/E/R)", ref prefs.Overlays.ShowToolsRail);
                ImGui.TableSetColumnIndex(1);
                ovChanged |= ImGui.Checkbox("Tool Settings Strip", ref prefs.Overlays.ShowToolSettings);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ovChanged |= ImGui.Checkbox("Grid & Snap Controls", ref prefs.Overlays.ShowGridSnap);
                ImGui.TableSetColumnIndex(1);
                ovChanged |= ImGui.Checkbox("View Options", ref prefs.Overlays.ShowViewOptions);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ovChanged |= ImGui.Checkbox("Orientation Gizmo", ref prefs.Overlays.ShowOrientationGizmo);
                ImGui.TableSetColumnIndex(1);
                ovChanged |= ImGui.Checkbox("Viewport Stats HUD", ref prefs.Overlays.ShowViewportStats);

                ImGui.EndTable();
            }

            if (ovChanged)
            {
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("PrefsSecOvStyle", EditorIcons.Sliders, "Overlay Appearance", defaultOpen: true))
        {
            float opacityPct = prefs.Overlays.Opacity * 100f;
            ImGui.SetNextItemWidth(MathF.Round(260f * scale));
            if (ImGui.SliderFloat("##OvOpacity", ref opacityPct, 55f, 98f, "Overlay Opacity: %.0f%%", ImGuiSliderFlags.ClampOnInput))
            {
                prefs.Overlays.Opacity = Math.Clamp(opacityPct / 100f, EditorOverlayConfig.MinOpacity, EditorOverlayConfig.MaxOpacity);
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            if (EditorUi.ToolbarButton(
                "PrefsExpandOverlays",
                EditorIcons.Maximize2,
                "Expand All Collapsed Overlays",
                enabled: prefs.Overlays.CollapsedMask != 0u,
                height: MathF.Round(24f * scale)))
            {
                prefs.Overlays.CollapsedMask = 0u;
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }
    }

    private static void DrawGeneralTab(
        ref EditorPreferencesWindowState state,
        ref EditorPreferencesData prefs,
        EditorSchemaRegistry? schemaRegistry,
        EditorPluginHost? pluginHost,
        ref bool themeOrStyleChanged,
        ref bool resetLayoutRequested,
        ref bool reloadExtensionsRequested,
        float scale)
    {
        DrawPaneHeader(
            EditorIcons.SlidersHorizontal,
            "General",
            "Configure startup behavior, play-mode saving, multi-monitor tear-off viewports, extensions, and Asset Browser defaults.");

        if (EditorUi.BeginSection("PrefsSecWorkflow", EditorIcons.Wrench, "Workflow & Live Reload", defaultOpen: true))
        {
            if (ImGui.Checkbox("Reopen Last Project on Startup", ref prefs.ReopenLastProject))
            {
                state.DirtyFlag = true;
            }

            if (ImGui.Checkbox("Auto-Save Pathed Documents Before Play", ref prefs.AutoSaveOnPlay))
            {
                state.DirtyFlag = true;
            }

            if (ImGui.Checkbox("Enable Asset Live Hot-Reload Watcher", ref prefs.HotReloadEnabled))
            {
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            if (ImGui.Checkbox("Multi-Monitor Tear-Off (Viewports)", ref prefs.EnableMultiViewport))
            {
                state.DirtyFlag = true;
            }

            bool driverSupported = ImGuiSdl3Input.IsMultiViewportSupportedByCurrentDriver();
            bool currentlyActive = ImGuiSdl3Input.IsMultiViewportEnabled;
            ImGui.PushTextWrapPos(0f);
            ImGuiFieldHelpers.TextDisabledUnformatted(
                "Allows dragging docked panels outside the main window onto secondary monitors. Restart Bring Editor to apply changes.");
            if (driverSupported)
            {
                Vector4 statusCol = currentlyActive ? EditorTheme.Success : EditorTheme.TextSecondary;
                ImGui.PushStyleColor(ImGuiCol.Text, statusCol);
                ImGui.TextUnformatted(
                    currentlyActive
                        ? $"{EditorIcons.Check} Driver supported — Multi-Viewport active ({ImGuiSdl3Input.SecondaryViewportCount} secondary window(s))."
                        : $"{EditorIcons.Info} Driver supported — Restart Bring Editor after enabling to activate tear-off windows.");
                ImGui.PopStyleColor();
            }
            else
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Warning);
                ImGui.TextUnformatted(
                    $"{EditorIcons.AlertTriangle} Current video driver does not support multi-viewport tear-off (requires Windows, macOS, or Linux X11).");
                ImGui.PopStyleColor();
            }

            ImGui.PopTextWrapPos();

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("PrefsSecExtensions", EditorIcons.Zap, "Editor Extensions & Plugins", defaultOpen: true))
        {
            int schemaCount = schemaRegistry?.SchemaCount ?? 0;
            int markerSchemaCount = schemaRegistry?.MarkerSchemas.Count ?? 0;
            int assetSchemaCount = schemaRegistry?.AssetSchemas.Count ?? 0;
            int schemaErrorCount = schemaRegistry?.LoadErrors.Count ?? 0;

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"Tier 1 Schemas (.bschema.json): {schemaCount} loaded ({markerSchemaCount} marker, {assetSchemaCount} asset)");

            if (schemaRegistry != null && schemaErrorCount > 0)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Warning);
                ImGui.PushTextWrapPos(0f);
                for (int i = 0; i < schemaErrorCount; i++)
                {
                    ImGui.TextUnformatted($"{EditorIcons.AlertTriangle} {schemaRegistry.LoadErrors[i]}");
                }

                ImGui.PopTextWrapPos();
                ImGui.PopStyleColor();
            }

            ImGui.Spacing();
            int loadedPluginCount = pluginHost?.ActivePluginCount ?? 0;
            int faultedPluginCount = pluginHost?.FaultedPluginCount ?? 0;
            IReadOnlyList<EditorPluginInfo>? plugins = pluginHost?.LoadedPlugins;

            ImGui.TextUnformatted($"Tier 2 C# Plugins: {loadedPluginCount} active{(faultedPluginCount > 0 ? $", {faultedPluginCount} faulted" : string.Empty)}");

            if (pluginHost != null && pluginHost.HasPendingSourceChanges)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Warning);
                ImGui.TextUnformatted($"{EditorIcons.Info} Plugin source files changed on disk — click Reload to rebuild.");
                ImGui.PopStyleColor();
            }

            if (plugins != null && plugins.Count > 0)
            {
                ImGui.Spacing();
                for (int i = 0; i < plugins.Count; i++)
                {
                    EditorPluginInfo p = plugins[i];
                    Vector4 statusCol = p.Status switch
                    {
                        EditorPluginStatus.Loaded => EditorTheme.Success,
                        EditorPluginStatus.Faulted => EditorTheme.Danger,
                        EditorPluginStatus.LoadFailed => EditorTheme.Danger,
                        _ => EditorTheme.TextMuted,
                    };
                    string statusLabel = p.Status.ToString();
                    string display = string.IsNullOrWhiteSpace(p.Version) ? p.DisplayName : $"{p.DisplayName} v{p.Version}";

                    ImGui.PushID(i);
                    ImGui.PushStyleColor(ImGuiCol.Text, statusCol);
                    ImGui.TextUnformatted($"[{statusLabel}]");
                    ImGui.PopStyleColor();
                    ImGui.SameLine(0f, 6f);
                    ImGui.TextUnformatted(display);
                    if (p.Status == EditorPluginStatus.Loaded)
                    {
                        ImGui.SameLine(0f, 8f);
                        ImGuiFieldHelpers.TextDisabledUnformatted(
                            $"({p.WindowCount}W · {p.MarkerInspectorCount}M · {p.AssetEditorCount}A · {p.SceneGizmoCount}G · {p.CommandCount}C)");
                    }

                    if (!string.IsNullOrWhiteSpace(p.LastError))
                    {
                        ImGui.Indent(14f);
                        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Danger);
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextUnformatted(p.LastError);
                        ImGui.PopTextWrapPos();
                        ImGui.PopStyleColor();
                        ImGui.Unindent(14f);
                    }

                    ImGui.PopID();
                }
            }
            else
            {
                ImGuiFieldHelpers.TextDisabledUnformatted("No project plugins loaded. Declare plugins in .bproj \"editor_plugins\" or place *.Editor.dll under editor/.");
            }

            ImGui.Spacing();
            if (EditorUi.ToolbarButton(
                "PrefsReloadExtensions",
                EditorIcons.Refresh,
                "Reload Schemas & Plugins",
                "Rescan assets/editor/*.bschema.json and rebuild/reload project C# editor plugins",
                enabled: schemaRegistry != null || pluginHost != null,
                height: MathF.Round(24f * scale)))
            {
                reloadExtensionsRequested = true;
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("PrefsSecAssetBrowser", EditorIcons.FolderOpen, "Asset Browser", defaultOpen: true))
        {
            float segH = MathF.Round(24f * scale);
            float segW = MathF.Round(114f * scale);
            ImGuiFieldHelpers.TextDisabledUnformatted("Default Column Layout");
            if (EditorUi.SegmentedButton(
                "AbColTwo",
                EditorIcons.Columns2 + " Two Column",
                prefs.AssetBrowserMode == AssetBrowserColumnMode.TwoColumn,
                first: true,
                last: false,
                minWidth: segW,
                height: segH))
            {
                prefs.AssetBrowserMode = AssetBrowserColumnMode.TwoColumn;
                state.DirtyFlag = true;
            }

            if (EditorUi.SegmentedButton(
                "AbColOne",
                EditorIcons.List + " One Column",
                prefs.AssetBrowserMode == AssetBrowserColumnMode.OneColumn,
                first: false,
                last: true,
                minWidth: segW,
                height: segH))
            {
                prefs.AssetBrowserMode = AssetBrowserColumnMode.OneColumn;
                state.DirtyFlag = true;
            }

            ImGui.Spacing();
            float thumbSize = prefs.AssetThumbnailSize;
            ImGui.SetNextItemWidth(MathF.Round(240f * scale));
            if (ImGui.SliderFloat("##AbThumbSlider", ref thumbSize, EditorPreferencesData.MinThumbnailSize, EditorPreferencesData.MaxThumbnailSize, "Thumbnail Size: %.0f px", ImGuiSliderFlags.ClampOnInput))
            {
                prefs.AssetThumbnailSize = Math.Clamp(MathF.Round(thumbSize), EditorPreferencesData.MinThumbnailSize, EditorPreferencesData.MaxThumbnailSize);
                state.DirtyFlag = true;
            }

            ImGui.SameLine(0f, MathF.Round(6f * scale));
            if (EditorUi.ToolbarButton("PrefsResetThumb", EditorIcons.RotateCcw, "84 px", "Reset thumbnail size to 84 px", height: ImGui.GetFrameHeight()))
            {
                prefs.AssetThumbnailSize = EditorPreferencesData.DefaultThumbnailSize;
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("PrefsSecStorage", EditorIcons.Folder, "Preferences Storage", defaultOpen: true))
        {
            string pathText = EditorPreferencesSystem.PersistToDisk && !string.IsNullOrEmpty(EditorPreferencesSystem.PreferencesFilePath)
                ? EditorPreferencesSystem.PreferencesFilePath
                : "(In-Memory Only — Disk persistence disabled in headless/verify mode)";

            ImGuiFieldHelpers.TextDisabledUnformatted("Preferences File");
            bool mono = EditorUi.PushMono(12.0f);
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted(pathText);
            ImGui.PopTextWrapPos();
            EditorUi.PopFont(mono);

            ImGui.Spacing();
            if (EditorUi.ToolbarButton(
                "PrefsGenResetAll",
                EditorIcons.RotateCcw,
                "Reset All Preferences to Defaults",
                "Restore all Appearance, Layout, Toolbar, Overlay, and General settings to factory defaults",
                fill: EditorTheme.DangerFill,
                hover: EditorTheme.DangerHover,
                active: EditorTheme.DangerActive,
                height: MathF.Round(26f * scale)))
            {
                prefs = EditorPreferencesData.CreateDefault();
                prefs.Panels.Preferences = true;
                themeOrStyleChanged = true;
                resetLayoutRequested = true;
                state.DirtyFlag = true;
            }

            EditorUi.EndSection();
        }
    }

    private static void DrawShortcutsTab(ref EditorPreferencesWindowState state, float scale)
    {
        DrawPaneHeader(
            EditorIcons.Keyboard,
            "Keyboard Shortcuts",
            "Quick reference for Bring Editor navigation, viewport tools, editing, window layouts, and play controls.");

        EditorUi.SearchInput("PrefsShortcutFilter", "Filter shortcuts (e.g. Play, Gizmo, Save, Layout)...", ref state.ShortcutFilter, width: -1f);
        ImGui.Spacing();

        string effectiveFilter = state.ShortcutFilter.Trim();
        if (string.IsNullOrEmpty(effectiveFilter) && !string.IsNullOrWhiteSpace(state.SearchFilter))
        {
            string sidebarQuery = state.SearchFilter.Trim();
            for (int i = 0; i < s_shortcuts.Length; i++)
            {
                if (ShortcutMatches(in s_shortcuts[i], sidebarQuery))
                {
                    effectiveFilter = sidebarQuery;
                    break;
                }
            }
        }

        bool hasFilter = !string.IsNullOrEmpty(effectiveFilter);

        string? currentCategory = null;
        int matchedRows = 0;

        for (int i = 0; i < s_shortcuts.Length; i++)
        {
            ShortcutEntry entry = s_shortcuts[i];
            if (hasFilter && !ShortcutMatches(in entry, effectiveFilter))
            {
                continue;
            }

            if (!string.Equals(currentCategory, entry.Category, StringComparison.Ordinal))
            {
                if (currentCategory != null)
                {
                    ImGui.EndTable();
                    ImGui.Spacing();
                }

                currentCategory = entry.Category;
                bool bold = EditorUi.PushSemiBold();
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.AccentBright);
                ImGui.TextUnformatted(currentCategory);
                ImGui.PopStyleColor();
                EditorUi.PopFont(bold);

                ImGuiTableFlags tblFlags = ImGuiTableFlags.RowBg |
                                           ImGuiTableFlags.BordersInnerH |
                                           ImGuiTableFlags.SizingStretchProp |
                                           ImGuiTableFlags.NoSavedSettings;
                ImGui.BeginTable($"##ScTbl_{currentCategory}", 2, tblFlags);
                ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Shortcut", ImGuiTableColumnFlags.WidthFixed, MathF.Round(150f * scale));
            }

            matchedRows++;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(entry.Action);
            EditorUi.Tooltip(entry.Description);

            ImGui.TableSetColumnIndex(1);
            DrawKeycapBadges(entry.Keys, scale);
        }

        if (currentCategory != null)
        {
            ImGui.EndTable();
        }
        else if (matchedRows == 0)
        {
            EditorUi.DrawWrappedEmptyState(
                EditorIcons.Keyboard,
                "No matching shortcuts",
                "Clear the filter box to see all Bring Editor keyboard shortcuts.");
        }
    }

    private static void DrawPaneHeader(string icon, string title, string subtitle)
    {
        bool bold = EditorUi.PushSemiBold(17.0f);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.AccentPrimary);
        ImGui.TextUnformatted(icon);
        ImGui.PopStyleColor();
        ImGui.SameLine(0f, 8f);
        ImGui.TextUnformatted(title);
        EditorUi.PopFont(bold);

        ImGui.PushTextWrapPos(0f);
        ImGuiFieldHelpers.TextDisabledUnformatted(subtitle);
        ImGui.PopTextWrapPos();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
    }

    private static bool DrawThemePresetCard(
        EditorThemePreset preset,
        bool selected,
        float width,
        float height,
        float scale)
    {
        EditorThemePalette sample = EditorTheme.CreatePresetPalette(preset);
        string title = EditorTheme.GetThemeDisplayName(preset);
        string subtitle = preset switch
        {
            EditorThemePreset.Unity7Graphite => "Default neutral studio graphite",
            EditorThemePreset.BringObsidian => "Classic Bring dark blue-slate",
            EditorThemePreset.MidnightSlate => "Deep cool navy charcoal",
            EditorThemePreset.LightStudio => "Unity 7 bright studio ramp",
            EditorThemePreset.HighContrast => "High-contrast crisp borders",
            _ => "Studio palette",
        };

        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + width, min.Y + height);

        ImGui.PushID((int)preset);
        bool clicked = ImGui.InvisibleButton("##theme_card", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        float rounding = MathF.Max(4f, ImGui.GetStyle().ChildRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();

        Vector4 cardBg = selected
            ? (EditorTheme.IsLightTheme ? EditorTheme.BgCardHover : EditorTheme.BgElevated)
            : (hovered ? EditorTheme.BgCardHover : EditorTheme.BgCard);
        Vector4 cardBorder = selected
            ? EditorTheme.FocusBorder
            : (hovered ? EditorTheme.BorderLight : EditorTheme.BorderSubtle);

        draw.AddRectFilled(min, max, EditorTheme.ColorU32(cardBg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(cardBorder), rounding, ImDrawFlags.None, selected ? 2.0f : 1.0f);

        // Mini 3-color preview swatch (Chrome bar, Panel body, Accent bar)
        float swW = MathF.Round(46f * scale);
        float swH = MathF.Round(34f * scale);
        Vector2 swMin = new(min.X + MathF.Round(10f * scale), min.Y + (height - swH) * 0.5f);
        Vector2 swMax = swMin + new Vector2(swW, swH);

        draw.AddRectFilled(swMin, swMax, EditorTheme.ColorU32(sample.BgPanel), 3f);
        draw.AddRectFilled(
            swMin,
            new Vector2(swMax.X, swMin.Y + MathF.Round(9f * scale)),
            EditorTheme.ColorU32(sample.BgChrome),
            3f,
            ImDrawFlags.RoundCornersTop);
        draw.AddRectFilled(
            new Vector2(swMin.X + 4f, swMin.Y + MathF.Round(14f * scale)),
            new Vector2(swMax.X - 4f, swMin.Y + MathF.Round(21f * scale)),
            EditorTheme.ColorU32(sample.SelectionBg),
            2f);
        draw.AddRectFilled(
            new Vector2(swMin.X + 4f, swMin.Y + MathF.Round(24f * scale)),
            new Vector2(swMax.X - 14f, swMin.Y + MathF.Round(29f * scale)),
            EditorTheme.ColorU32(sample.AccentPrimary),
            2f);
        draw.AddRect(swMin, swMax, EditorTheme.ColorU32(sample.BorderLight, 0.75f), 3f, ImDrawFlags.None, 1f);

        // Title & subtitle
        float textX = swMax.X + MathF.Round(10f * scale);
        float textMaxX = selected ? max.X - MathF.Round(26f * scale) : max.X - MathF.Round(8f * scale);
        draw.PushClipRect(new Vector2(textX, min.Y), new Vector2(MathF.Max(textX + 20f, textMaxX), max.Y), true);

        bool bold = EditorUi.PushSemiBold(13.5f);
        draw.AddText(
            new Vector2(textX, min.Y + MathF.Round(10f * scale)),
            EditorTheme.ColorU32(EditorTheme.TextPrimary),
            title);
        EditorUi.PopFont(bold);

        bool small = EditorUi.PushFontSize(11.5f);
        draw.AddText(
            new Vector2(textX, min.Y + MathF.Round(29f * scale)),
            EditorTheme.ColorU32(EditorTheme.TextMuted),
            subtitle);
        EditorUi.PopFont(small);
        draw.PopClipRect();

        if (selected)
        {
            Vector2 chkSz = ImGui.CalcTextSize(EditorIcons.Check);
            draw.AddText(
                new Vector2(MathF.Round(max.X - chkSz.X - 9f * scale), EditorUi.CenteredTextY(min.Y, height, chkSz.Y)),
                EditorTheme.ColorU32(EditorTheme.AccentBright),
                EditorIcons.Check);
        }

        return clicked;
    }

    private static void DrawKeycapBadges(string keys, float scale)
    {
        bool mono = EditorUi.PushMono(11.5f);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector2 startPos = ImGui.GetCursorScreenPos();
        float x = startPos.X;
        float frameH = ImGui.GetFrameHeight();
        float chipH = MathF.Min(frameH - 2f, ImGui.GetTextLineHeight() + 6f);
        float y = startPos.Y + (frameH - chipH) * 0.5f;

        string[] parts = keys.Split('+');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                Vector2 plusSz = ImGui.CalcTextSize("+");
                draw.AddText(
                    new Vector2(x + 2f, y + (chipH - plusSz.Y) * 0.5f),
                    EditorTheme.ColorU32(EditorTheme.TextMuted),
                    "+");
                x += plusSz.X + 4f;
            }

            string part = parts[i].Trim();
            Vector2 sz = ImGui.CalcTextSize(part);
            float padX = MathF.Round(6f * scale);
            float chipW = sz.X + padX * 2f;
            Vector2 cMin = new(x, y);
            Vector2 cMax = new(x + chipW, y + chipH);

            draw.AddRectFilled(cMin, cMax, EditorTheme.ColorU32(EditorTheme.BgInput), 3f);
            draw.AddRect(cMin, cMax, EditorTheme.ColorU32(EditorTheme.BorderLight, 0.70f), 3f, ImDrawFlags.None, 1f);
            draw.AddText(
                new Vector2(cMin.X + padX, cMin.Y + (chipH - sz.Y) * 0.5f),
                EditorTheme.ColorU32(EditorTheme.TextPrimary),
                part);

            x += chipW + 2f;
        }

        ImGui.Dummy(new Vector2(MathF.Max(20f, x - startPos.X), frameH));
        EditorUi.PopFont(mono);
    }

    private static bool DrawFullWidthButton(string id, string label, float height, bool danger)
    {
        float availW = MathF.Max(60f, ImGui.GetContentRegionAvail().X);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + availW, min.Y + height);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##fwbtn", new Vector2(availW, height));
        bool hovered = ImGui.IsItemHovered();
        bool held = ImGui.IsItemActive();
        ImGui.PopID();

        Vector4 bg = danger
            ? (held ? EditorTheme.DangerActive : (hovered ? EditorTheme.DangerHover : EditorTheme.DangerFill))
            : (held ? EditorTheme.BgButtonActive : (hovered ? EditorTheme.BgButtonHover : EditorTheme.BgButton));
        Vector4 textCol = danger ? EditorTheme.TextOnAccent : EditorTheme.TextPrimary;

        float rounding = MathF.Max(3f, ImGui.GetStyle().FrameRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(EditorTheme.BorderSubtle), rounding, ImDrawFlags.None, 1f);

        Vector2 sz = ImGui.CalcTextSize(label);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (availW - sz.X) * 0.5f), EditorUi.CenteredTextY(min.Y, height, sz.Y)),
            EditorTheme.ColorU32(textCol),
            label);

        return clicked;
    }

    private static bool ShortcutMatches(in ShortcutEntry entry, string filter)
    {
        return entry.Action.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               entry.Keys.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               entry.Category.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               entry.Description.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ColorsClose(Vector4 a, Vector4 b)
    {
        return MathF.Abs(a.X - b.X) < 0.02f &&
               MathF.Abs(a.Y - b.Y) < 0.02f &&
               MathF.Abs(a.Z - b.Z) < 0.02f;
    }

    private static bool TabMatchesFilter(PreferencesTab tab, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        string q = filter.Trim();
        switch (tab)
        {
            case PreferencesTab.Appearance:
                return ContainsAny(q, "appearance", "theme", "graphite", "obsidian", "midnight", "light", "contrast", "accent", "color", "swatch", "scale", "dpi", "density", "compact", "comfortable", "rounding", "zebra", "row", "playmode", "tint");

            case PreferencesTab.LayoutAndToolbar:
                return ContainsAny(q, "layout", "dock", "2 by 3", "wide", "tall", "focused", "panel", "hierarchy", "inspector", "console", "toolbar", "preset", "status", "shortcut", "search", "history", "pack");

            case PreferencesTab.ViewportAndOverlays:
                return ContainsAny(q, "viewport", "overlay", "tools", "rail", "grid", "snap", "gizmo", "orientation", "opacity", "stats", "clean", "minimal");

            case PreferencesTab.General:
                return ContainsAny(q, "general", "reopen", "project", "auto-save", "autosave", "play", "hot-reload", "reload", "asset", "browser", "column", "thumbnail", "storage", "reset", "multi-monitor", "monitor", "tear-off", "viewport", "plugin", "plugins", "schema", "schemas", "bschema", "extension", "extensions");

            case PreferencesTab.Shortcuts:
                if (ContainsAny(q, "shortcut", "hotkey", "key", "binding", "keyboard"))
                {
                    return true;
                }

                for (int i = 0; i < s_shortcuts.Length; i++)
                {
                    if (s_shortcuts[i].Action.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        s_shortcuts[i].Keys.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static bool ContainsAny(string query, params string[] keywords)
    {
        for (int i = 0; i < keywords.Length; i++)
        {
            if (keywords[i].Contains(query, StringComparison.OrdinalIgnoreCase) ||
                query.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
