using System;
using System.Numerics;
using BringEditor.Core;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

/// <summary>
/// Pure data state for Bring Editor docking layout presets, user-saved layouts,
/// and non-destructive <c>Shift+Space</c> panel maximization.
/// </summary>
public struct EditorLayoutState
{
    public bool LayoutBuilt;
    public EditorLayoutPreset ActivePreset;
    public string ActiveLayoutName;
    public bool IsUserLayoutActive;

    public bool HasPendingPreset;
    public EditorLayoutPreset PendingPreset;
    public string? PendingUserLayoutName;

    public string? MaximizedPanelTitle;
    public string? LastFocusedPanelTitle;

    public bool OpenSaveLayoutModalRequested;
    public string SaveLayoutNameInput;
    public string? SaveLayoutError;

    public static EditorLayoutState CreateDefault()
    {
        return new EditorLayoutState
        {
            LayoutBuilt = false,
            ActivePreset = EditorLayoutPreset.Default,
            ActiveLayoutName = "Default",
            IsUserLayoutActive = false,
            HasPendingPreset = false,
            PendingPreset = EditorLayoutPreset.Default,
            PendingUserLayoutName = null,
            MaximizedPanelTitle = null,
            LastFocusedPanelTitle = EditorPanels.Viewport,
            OpenSaveLayoutModalRequested = false,
            SaveLayoutNameInput = string.Empty,
            SaveLayoutError = null,
        };
    }
}

/// <summary>
/// Pure static manager for Unity 7 docking layout presets (<c>Default</c>, <c>2 by 3</c>,
/// <c>Wide</c>, <c>Tall</c>, <c>Focused Viewport</c>), named user layout INI persistence via
/// <see cref="EditorPreferencesSystem"/> (keeping <c>io.IniFilename = null</c>), panel visibility
/// menus, and non-destructive <c>Shift+Space</c> panel maximization.
/// </summary>
public static unsafe class EditorLayoutManager
{
    private const string SaveLayoutModalPopupId = EditorIcons.LayoutGrid + "  Save Layout Preset###SaveLayoutPresetModal";

    public static string GetPresetDisplayName(EditorLayoutPreset preset)
    {
        switch (preset)
        {
            case EditorLayoutPreset.TwoByThree:
                return "2 by 3";

            case EditorLayoutPreset.Wide:
                return "Wide";

            case EditorLayoutPreset.Tall:
                return "Tall";

            case EditorLayoutPreset.FocusedViewport:
                return "Focused Viewport";

            default:
                return "Default";
        }
    }

    public static string GetPresetDescription(EditorLayoutPreset preset)
    {
        switch (preset)
        {
            case EditorLayoutPreset.TwoByThree:
                return "Viewport top-left, Asset Browser + Console bottom-left, Hierarchy & Inspector columns on right.";

            case EditorLayoutPreset.Wide:
                return "Wide central Viewport flanked by Hierarchy & Inspector, Asset Browser and Console side-by-side below.";

            case EditorLayoutPreset.Tall:
                return "Tall left Viewport, stacked Hierarchy & Asset Browser/Console center column, full-height Inspector right.";

            case EditorLayoutPreset.FocusedViewport:
                return "Dominant 78% Viewport with compact Inspector on right; hides secondary panels for distraction-free authoring.";

            default:
                return "Unity 7 classic layout: Hierarchy left, Viewport center, Asset Browser & Console bottom, full-height Inspector right.";
        }
    }

    public static string GetActiveLayoutDisplayLabel(in EditorLayoutState state)
    {
        if (!string.IsNullOrWhiteSpace(state.ActiveLayoutName))
        {
            return state.ActiveLayoutName;
        }

        return GetPresetDisplayName(state.ActivePreset);
    }

    public static string GetPanelDisplayName(string? panelTitle)
    {
        if (string.IsNullOrEmpty(panelTitle))
        {
            return "Viewport";
        }

        if (string.Equals(panelTitle, EditorPanels.Hierarchy, StringComparison.Ordinal))
        {
            return "Hierarchy";
        }

        if (string.Equals(panelTitle, EditorPanels.Viewport, StringComparison.Ordinal))
        {
            return "Viewport";
        }

        if (string.Equals(panelTitle, EditorPanels.Inspector, StringComparison.Ordinal))
        {
            return "Inspector";
        }

        if (string.Equals(panelTitle, EditorPanels.AssetBrowser, StringComparison.Ordinal))
        {
            return "Asset Browser";
        }

        if (string.Equals(panelTitle, EditorPanels.Console, StringComparison.Ordinal))
        {
            return "Console";
        }

        if (string.Equals(panelTitle, EditorPanels.Preferences, StringComparison.Ordinal))
        {
            return "Preferences";
        }

        int hashIndex = panelTitle.IndexOf("###", StringComparison.Ordinal);
        string clean = hashIndex >= 0 ? panelTitle.Substring(0, hashIndex) : panelTitle;
        return clean.Trim();
    }

    public static void TrackFocusedPanel(ref EditorLayoutState state, string panelTitle)
    {
        if (!string.IsNullOrEmpty(panelTitle))
        {
            state.LastFocusedPanelTitle = panelTitle;
        }
    }

    public static void RequestBuiltInPreset(ref EditorLayoutState state, EditorLayoutPreset preset)
    {
        state.HasPendingPreset = true;
        state.PendingPreset = preset;
        state.PendingUserLayoutName = null;
    }

    public static void RequestUserLayout(ref EditorLayoutState state, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        state.PendingUserLayoutName = EditorPreferencesSystem.SanitizeLayoutName(name);
        state.HasPendingPreset = false;
    }

    public static void ApplyBuiltInPreset(
        ref EditorLayoutState state,
        EditorLayoutPreset preset,
        uint dockSpaceId,
        Vector2 dockPos,
        Vector2 dockSize)
    {
        state.ActivePreset = preset;
        state.ActiveLayoutName = GetPresetDisplayName(preset);
        state.IsUserLayoutActive = false;
        state.HasPendingPreset = false;
        state.PendingUserLayoutName = null;
        state.MaximizedPanelTitle = null;

        if (dockSpaceId == 0u || ImGui.GetCurrentContext().Handle == null)
        {
            state.LayoutBuilt = false;
            return;
        }

        Vector2 safeSize = new(MathF.Max(320f, dockSize.X), MathF.Max(200f, dockSize.Y));
        BuildPresetDockTree(preset, dockSpaceId, dockPos, safeSize);
        state.LayoutBuilt = true;
    }

    public static void ApplyBuiltInPreset(
        ref EditorLayoutState state,
        ref EditorPreferencesData prefs,
        EditorLayoutPreset preset,
        uint dockSpaceId,
        Vector2 dockPos,
        Vector2 dockSize,
        bool applyPresetPanelVisibility = true)
    {
        if (applyPresetPanelVisibility)
        {
            ApplyPanelVisibilityForPreset(ref prefs.Panels, preset);
        }
        else if (!HasAnyStandardPanelVisible(in prefs.Panels))
        {
            prefs.Panels.ResetStandardPanels();
        }

        prefs.ActiveLayoutPreset = preset;
        prefs.ActiveLayoutName = GetPresetDisplayName(preset);

        ApplyBuiltInPreset(ref state, preset, dockSpaceId, dockPos, dockSize);

        if (applyPresetPanelVisibility && EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
        }
    }

    public static bool SaveNamedLayout(ref EditorLayoutState state, string name)
    {
        string safeName = EditorPreferencesSystem.SanitizeLayoutName(name);
        string iniContent = ImGui.GetCurrentContext().Handle != null
            ? ImGui.SaveIniSettingsToMemoryS()
            : "; BringEditor headless layout snapshot\n";

        if (!EditorPreferencesSystem.SaveLayoutIni(safeName, iniContent))
        {
            return false;
        }

        state.ActiveLayoutName = safeName;
        state.IsUserLayoutActive = true;
        return true;
    }

    public static bool SaveNamedLayout(ref EditorLayoutState state, ref EditorPreferencesData prefs, string name)
    {
        if (!SaveNamedLayout(ref state, name))
        {
            return false;
        }

        prefs.ActiveLayoutName = state.ActiveLayoutName;
        if (EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
        }

        return true;
    }

    public static bool LoadNamedLayout(ref EditorLayoutState state, string name)
    {
        string safeName = EditorPreferencesSystem.SanitizeLayoutName(name);
        if (!EditorPreferencesSystem.TryLoadLayoutIni(safeName, out string iniContent))
        {
            return false;
        }

        if (ImGui.GetCurrentContext().Handle != null && !string.IsNullOrEmpty(iniContent))
        {
            ImGui.LoadIniSettingsFromMemory(iniContent);
        }

        state.ActiveLayoutName = safeName;
        state.IsUserLayoutActive = true;
        state.LayoutBuilt = true;
        state.HasPendingPreset = false;
        state.PendingUserLayoutName = null;
        state.MaximizedPanelTitle = null;
        return true;
    }

    public static bool LoadNamedLayout(
        ref EditorLayoutState state,
        ref EditorPreferencesData prefs,
        string name,
        bool applyPresetPanelVisibility = true)
    {
        if (!LoadNamedLayout(ref state, name))
        {
            return false;
        }

        prefs.ActiveLayoutName = state.ActiveLayoutName;
        if (applyPresetPanelVisibility)
        {
            prefs.Panels.ResetStandardPanels();
        }
        else if (!HasAnyStandardPanelVisible(in prefs.Panels))
        {
            prefs.Panels.ResetStandardPanels();
        }

        if (applyPresetPanelVisibility && EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
        }

        return true;
    }

    public static bool DeleteNamedLayout(ref EditorLayoutState state, string name)
    {
        string safeName = EditorPreferencesSystem.SanitizeLayoutName(name);
        bool removed = EditorPreferencesSystem.DeleteLayoutIni(safeName);
        if (removed && state.IsUserLayoutActive &&
            string.Equals(state.ActiveLayoutName, safeName, StringComparison.OrdinalIgnoreCase))
        {
            state.IsUserLayoutActive = false;
            state.ActiveLayoutName = GetPresetDisplayName(state.ActivePreset);
        }

        return removed;
    }

    public static bool DeleteNamedLayout(ref EditorLayoutState state, ref EditorPreferencesData prefs, string name)
    {
        bool removed = DeleteNamedLayout(ref state, name);
        if (removed && string.Equals(prefs.ActiveLayoutName, EditorPreferencesSystem.SanitizeLayoutName(name), StringComparison.OrdinalIgnoreCase))
        {
            prefs.ActiveLayoutName = GetPresetDisplayName(prefs.ActiveLayoutPreset);
            if (EditorPreferencesSystem.PersistToDisk)
            {
                EditorPreferencesSystem.Save();
            }
        }

        return removed;
    }

    public static bool ApplyPendingLayoutIfNeeded(
        ref EditorLayoutState state,
        uint dockSpaceId,
        Vector2 dockPos,
        Vector2 dockSize)
    {
        return ApplyPendingLayoutIfNeeded(ref state, ref EditorPreferencesSystem.Current, dockSpaceId, dockPos, dockSize);
    }

    public static bool ApplyPendingLayoutIfNeeded(
        ref EditorLayoutState state,
        ref EditorPreferencesData prefs,
        uint dockSpaceId,
        Vector2 dockPos,
        Vector2 dockSize)
    {
        if (dockSpaceId == 0u)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(state.PendingUserLayoutName))
        {
            string requestedName = state.PendingUserLayoutName;
            state.PendingUserLayoutName = null;
            if (LoadNamedLayout(ref state, ref prefs, requestedName))
            {
                return true;
            }

            if (!state.LayoutBuilt)
            {
                ApplyBuiltInPreset(ref state, ref prefs, prefs.ActiveLayoutPreset, dockSpaceId, dockPos, dockSize);
                return true;
            }

            return false;
        }

        if (state.HasPendingPreset)
        {
            EditorLayoutPreset preset = state.PendingPreset;
            state.HasPendingPreset = false;
            ApplyBuiltInPreset(ref state, ref prefs, preset, dockSpaceId, dockPos, dockSize);
            return true;
        }

        if (!state.LayoutBuilt)
        {
            if (!string.IsNullOrWhiteSpace(prefs.ActiveLayoutName) &&
                !IsBuiltInPresetDisplayName(prefs.ActiveLayoutName) &&
                EditorPreferencesSystem.TryLoadLayoutIni(prefs.ActiveLayoutName, out _))
            {
                if (LoadNamedLayout(ref state, ref prefs, prefs.ActiveLayoutName, applyPresetPanelVisibility: false))
                {
                    return true;
                }
            }

            ApplyBuiltInPreset(
                ref state,
                ref prefs,
                prefs.ActiveLayoutPreset,
                dockSpaceId,
                dockPos,
                dockSize,
                applyPresetPanelVisibility: false);
            return true;
        }

        return false;
    }

    public static void ResetToDefault(ref EditorLayoutState state)
    {
        state.MaximizedPanelTitle = null;
        state.IsUserLayoutActive = false;
        state.ActivePreset = EditorLayoutPreset.Default;
        state.ActiveLayoutName = GetPresetDisplayName(EditorLayoutPreset.Default);
        state.PendingUserLayoutName = null;
        state.HasPendingPreset = true;
        state.PendingPreset = EditorLayoutPreset.Default;
        state.LayoutBuilt = false;
    }

    public static void ResetToDefault(
        ref EditorLayoutState state,
        ref EditorPreferencesData prefs,
        uint dockSpaceId = 0u,
        Vector2 dockPos = default,
        Vector2 dockSize = default)
    {
        prefs.Panels.ResetStandardPanels();
        prefs.ActiveLayoutPreset = EditorLayoutPreset.Default;
        prefs.ActiveLayoutName = GetPresetDisplayName(EditorLayoutPreset.Default);
        state.MaximizedPanelTitle = null;

        if (dockSpaceId != 0u && dockSize.X > 0f && dockSize.Y > 0f && ImGui.GetCurrentContext().Handle != null)
        {
            ApplyBuiltInPreset(ref state, ref prefs, EditorLayoutPreset.Default, dockSpaceId, dockPos, dockSize);
        }
        else
        {
            ResetToDefault(ref state);
            if (EditorPreferencesSystem.PersistToDisk)
            {
                EditorPreferencesSystem.Save();
            }
        }
    }

    public static bool ToggleMaximizePanel(ref EditorLayoutState state, string? panelTitle)
    {
        if (HasMaximizedPanel(in state))
        {
            state.MaximizedPanelTitle = null;
            return false;
        }

        string target = !string.IsNullOrWhiteSpace(panelTitle)
            ? panelTitle
            : (!string.IsNullOrWhiteSpace(state.LastFocusedPanelTitle)
                ? state.LastFocusedPanelTitle
                : EditorPanels.Viewport);

        state.MaximizedPanelTitle = target;
        return true;
    }

    public static void RestoreMaximizedPanel(ref EditorLayoutState state)
    {
        state.MaximizedPanelTitle = null;
    }

    public static bool HasMaximizedPanel(in EditorLayoutState state)
    {
        return !string.IsNullOrEmpty(state.MaximizedPanelTitle);
    }

    public static string? GetMaximizedPanel(in EditorLayoutState state)
    {
        return state.MaximizedPanelTitle;
    }

    public static bool IsPanelMaximized(in EditorLayoutState state, string panelTitle)
    {
        return !string.IsNullOrEmpty(state.MaximizedPanelTitle) &&
               string.Equals(state.MaximizedPanelTitle, panelTitle, StringComparison.Ordinal);
    }

    public static bool ShouldRenderPanel(in EditorLayoutState state, string panelTitle, bool isPanelVisible)
    {
        if (!isPanelVisible)
        {
            return false;
        }

        if (HasMaximizedPanel(in state))
        {
            return IsPanelMaximized(in state, panelTitle);
        }

        return true;
    }

    /// <summary>
    /// Configures the next ImGui panel window to fill the dock host rect non-destructively
    /// whenever <paramref name="panelTitle"/> is currently maximized via <c>Shift+Space</c>.
    /// Returns extra <see cref="ImGuiWindowFlags"/> to OR into <c>ImGui.Begin</c>.
    /// </summary>
    public static ImGuiWindowFlags PreparePanelWindow(
        in EditorLayoutState state,
        string panelTitle,
        Vector2 dockPos,
        Vector2 dockSize)
    {
        if (!IsPanelMaximized(in state, panelTitle))
        {
            return ImGuiWindowFlags.None;
        }

        ImGui.SetNextWindowPos(dockPos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(MathF.Max(120f, dockSize.X), MathF.Max(100f, dockSize.Y)), ImGuiCond.Always);
        return ImGuiWindowFlags.NoMove |
               ImGuiWindowFlags.NoResize |
               ImGuiWindowFlags.NoCollapse |
               ImGuiWindowFlags.NoDocking;
    }

    public static void DrawLayoutDropdownItems(
        ref EditorLayoutState state,
        ref EditorPreferencesData prefs,
        out bool openSaveModal)
    {
        openSaveModal = false;

        // Built-in Unity 7 presets
        for (int i = 0; i <= (int)EditorLayoutPreset.FocusedViewport; i++)
        {
            EditorLayoutPreset preset = (EditorLayoutPreset)i;
            string label = GetPresetDisplayName(preset);
            bool selected = !state.IsUserLayoutActive && state.ActivePreset == preset;
            if (ImGui.MenuItem(label, string.Empty, selected))
            {
                RequestBuiltInPreset(ref state, preset);
                prefs.ActiveLayoutPreset = preset;
                prefs.ActiveLayoutName = label;
            }
        }

        string[] userLayouts = EditorPreferencesSystem.ListUserLayouts();
        if (userLayouts.Length > 0)
        {
            ImGui.Separator();
            for (int i = 0; i < userLayouts.Length; i++)
            {
                string userName = userLayouts[i];
                bool selected = state.IsUserLayoutActive &&
                                string.Equals(state.ActiveLayoutName, userName, StringComparison.OrdinalIgnoreCase);
                string itemLabel = ImGuiFieldHelpers.AppendId(EditorIcons.Star + "  " + userName, $"###UserLayout_{i}");
                if (ImGui.MenuItem(itemLabel, string.Empty, selected))
                {
                    RequestUserLayout(ref state, userName);
                    prefs.ActiveLayoutName = userName;
                }
            }
        }

        ImGui.Separator();
        if (ImGui.MenuItem(EditorIcons.Save + "  Save Layout..."))
        {
            openSaveModal = true;
            state.OpenSaveLayoutModalRequested = true;
            state.SaveLayoutError = null;
            if (string.IsNullOrWhiteSpace(state.SaveLayoutNameInput))
            {
                state.SaveLayoutNameInput = state.IsUserLayoutActive ? state.ActiveLayoutName : "My Layout";
            }
        }

        if (userLayouts.Length > 0 && ImGui.BeginMenu(EditorIcons.Trash + "  Delete Layout"))
        {
            for (int i = 0; i < userLayouts.Length; i++)
            {
                string userName = userLayouts[i];
                string delLabel = ImGuiFieldHelpers.AppendId(userName, $"###DeleteLayout_{i}");
                if (ImGui.MenuItem(delLabel))
                {
                    DeleteNamedLayout(ref state, ref prefs, userName);
                }
            }

            ImGui.EndMenu();
        }

        if (ImGui.MenuItem(EditorIcons.RotateCcw + "  Reset to Default Layout"))
        {
            ResetToDefault(ref state, ref prefs);
        }
    }

    public static bool DrawSaveLayoutModal(ref EditorLayoutState state, ref EditorPreferencesData prefs)
    {
        if (state.OpenSaveLayoutModalRequested)
        {
            ImGui.OpenPopup(SaveLayoutModalPopupId);
            state.OpenSaveLayoutModalRequested = false;
            state.SaveLayoutError = null;
            state.SaveLayoutNameInput ??= string.Empty;
        }

        ImGuiViewportPtr vp = ImGui.GetMainViewport();
        Vector2 center = vp.Pos + vp.Size * 0.5f;
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(MathF.Round(400f * EditorTheme.ActiveScale), 0f), ImGuiCond.Appearing);

        bool saved = false;
        if (ImGui.BeginPopupModal(SaveLayoutModalPopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("Save the current panel arrangement as a reusable layout preset.");
            ImGui.Spacing();

            state.SaveLayoutNameInput ??= string.Empty;
            if (ImGui.IsWindowAppearing())
            {
                ImGui.SetKeyboardFocusHere();
            }

            ImGui.SetNextItemWidth(-1f);
            ImGui.InputTextWithHint(
                "##SaveLayoutName",
                "e.g. Level Design, Wide Monitor",
                ref state.SaveLayoutNameInput,
                64u);
            bool submitted = (ImGui.IsItemFocused() || ImGui.IsItemDeactivatedAfterEdit()) &&
                             (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter));

            string previewSafe = EditorPreferencesSystem.SanitizeLayoutName(state.SaveLayoutNameInput);
            if (!string.IsNullOrWhiteSpace(state.SaveLayoutNameInput))
            {
                ImGuiFieldHelpers.TextDisabledUnformatted($"Saved as: {previewSafe}.ini");
            }

            if (!string.IsNullOrEmpty(state.SaveLayoutError))
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Danger);
                ImGui.TextWrapped(state.SaveLayoutError);
                ImGui.PopStyleColor();
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            bool canSave = !string.IsNullOrWhiteSpace(state.SaveLayoutNameInput);
            float btnH = MathF.Round(26f * EditorTheme.ActiveScale);
            if ((EditorUi.ToolbarButton(
                    "SaveLayoutConfirm",
                    EditorIcons.Save,
                    "Save Layout",
                    enabled: canSave,
                    fill: EditorTheme.SelectionBg,
                    hover: EditorTheme.AccentSoftHover,
                    active: EditorTheme.AccentPrimary,
                    height: btnH) || (submitted && canSave)))
            {
                if (IsBuiltInPresetDisplayName(state.SaveLayoutNameInput.Trim()))
                {
                    state.SaveLayoutError = "Choose a custom name that does not conflict with a built-in layout preset.";
                }
                else if (SaveNamedLayout(ref state, ref prefs, state.SaveLayoutNameInput))
                {
                    saved = true;
                    state.SaveLayoutError = null;
                    ImGui.CloseCurrentPopup();
                }
                else
                {
                    state.SaveLayoutError = "Could not save layout preset.";
                }
            }

            ImGui.SameLine(0f, 6f);
            if (EditorUi.ToolbarButton("SaveLayoutCancel", EditorIcons.Close, "Cancel", height: btnH) ||
                ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                state.SaveLayoutError = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }

        return saved;
    }

    public static void DrawWindowMenuItems(
        ref EditorLayoutState state,
        ref EditorPreferencesData prefs,
        out bool openSaveLayoutModal,
        EditorPluginHost? pluginHost = null)
    {
        openSaveLayoutModal = false;

        bool panelChanged = false;
        if (ImGui.MenuItem(EditorIcons.FolderTree + "  Hierarchy", string.Empty, ref prefs.Panels.Hierarchy))
        {
            panelChanged = true;
        }

        if (ImGui.MenuItem(EditorIcons.Monitor + "  Viewport", string.Empty, ref prefs.Panels.Viewport))
        {
            panelChanged = true;
        }

        if (ImGui.MenuItem(EditorIcons.SlidersHorizontal + "  Inspector", string.Empty, ref prefs.Panels.Inspector))
        {
            panelChanged = true;
        }

        if (ImGui.MenuItem(EditorIcons.FolderOpen + "  Asset Browser", string.Empty, ref prefs.Panels.AssetBrowser))
        {
            panelChanged = true;
        }

        if (ImGui.MenuItem(EditorIcons.Terminal + "  Console", string.Empty, ref prefs.Panels.Console))
        {
            panelChanged = true;
        }

        if (pluginHost != null && pluginHost.Windows.Count > 0)
        {
            ImGui.Separator();
            if (ImGui.BeginMenu(EditorIcons.AppWindow + "  Plugin Windows"))
            {
                System.Collections.Generic.IReadOnlyList<EditorPluginWindowInfo> pluginWindows = pluginHost.Windows;
                for (int i = 0; i < pluginWindows.Count; i++)
                {
                    EditorPluginWindowInfo winInfo = pluginWindows[i];
                    if (winInfo.IsFaulted)
                    {
                        ImGui.BeginDisabled(true);
                        ImGui.MenuItem(EditorIcons.AlertTriangle + "  " + winInfo.Title + " (Faulted)");
                        ImGui.EndDisabled();
                        continue;
                    }

                    bool isOpen = winInfo.IsOpen;
                    string menuLabel = ImGuiFieldHelpers.AppendId(EditorIcons.AppWindow + "  " + winInfo.Title, $"###PluginWin_{winInfo.Id}");
                    string shortcutHint = !string.IsNullOrWhiteSpace(winInfo.MenuPath) &&
                                          !string.Equals(winInfo.MenuPath, "Window", StringComparison.OrdinalIgnoreCase)
                        ? winInfo.MenuPath
                        : string.Empty;
                    if (ImGui.MenuItem(menuLabel, shortcutHint, ref isOpen))
                    {
                        pluginHost.SetWindowOpen(winInfo.Id, isOpen);
                    }
                }

                ImGui.EndMenu();
            }
        }

        ImGui.Separator();
        if (ImGui.MenuItem(EditorIcons.Settings + "  Preferences", "Ctrl+,", ref prefs.Panels.Preferences))
        {
            panelChanged = true;
        }

        ImGui.Separator();
        bool maximized = HasMaximizedPanel(in state);
        string maxLabel = maximized
            ? $"{EditorIcons.Minimize2}  Restore Panel ({GetPanelDisplayName(state.MaximizedPanelTitle)})"
            : $"{EditorIcons.Maximize2}  Maximize Active Panel";
        if (ImGui.MenuItem(maxLabel, "Shift+Space", maximized))
        {
            ToggleMaximizePanel(ref state, state.LastFocusedPanelTitle);
        }

        ImGui.Separator();
        if (ImGui.BeginMenu(EditorIcons.LayoutGrid + "  Layouts"))
        {
            DrawLayoutDropdownItems(ref state, ref prefs, out openSaveLayoutModal);
            ImGui.EndMenu();
        }

        if (ImGui.MenuItem(EditorIcons.RotateCcw + "  Reset Default Layout"))
        {
            ResetToDefault(ref state, ref prefs);
        }

        if (panelChanged)
        {
            if (HasMaximizedPanel(in state))
            {
                RestoreMaximizedPanel(ref state);
            }

            if (EditorPreferencesSystem.PersistToDisk)
            {
                EditorPreferencesSystem.Save();
            }
        }
    }

    private static bool HasAnyStandardPanelVisible(in EditorPanelVisibility panels)
    {
        return panels.Hierarchy ||
               panels.Viewport ||
               panels.Inspector ||
               panels.AssetBrowser ||
               panels.Console;
    }

    private static void ApplyPanelVisibilityForPreset(ref EditorPanelVisibility panels, EditorLayoutPreset preset)
    {
        if (preset == EditorLayoutPreset.FocusedViewport)
        {
            panels.Viewport = true;
            panels.Inspector = true;
            panels.Hierarchy = false;
            panels.AssetBrowser = false;
            panels.Console = false;
        }
        else
        {
            panels.ResetStandardPanels();
        }
    }

    private static void BuildPresetDockTree(
        EditorLayoutPreset preset,
        uint dockSpaceId,
        Vector2 dockPos,
        Vector2 dockSize)
    {
        ImGuiP.DockBuilderRemoveNode(dockSpaceId);
        ImGuiP.DockBuilderAddNode(dockSpaceId, ImGuiDockNodeFlags.None);
        ImGuiP.DockBuilderSetNodePos(dockSpaceId, dockPos);
        ImGuiP.DockBuilderSetNodeSize(dockSpaceId, dockSize);

        uint dockMain = dockSpaceId;

        switch (preset)
        {
            case EditorLayoutPreset.TwoByThree:
                BuildTwoByThreeLayout(dockMain);
                break;

            case EditorLayoutPreset.Wide:
                BuildWideLayout(dockMain);
                break;

            case EditorLayoutPreset.Tall:
                BuildTallLayout(dockMain);
                break;

            case EditorLayoutPreset.FocusedViewport:
                BuildFocusedViewportLayout(dockMain);
                break;

            default:
                BuildUnity7DefaultLayout(dockMain);
                break;
        }

        ImGuiP.DockBuilderFinish(dockSpaceId);
    }

    private static void BuildUnity7DefaultLayout(uint dockMain)
    {
        // Unity 7 Classic: Hierarchy left 20%, Viewport center 53%, Inspector right 27% full height,
        // Asset Browser + Console tabbed bottom 25% under Hierarchy + Viewport.
        uint dockRight = 0u;
        uint dockLeftCenter = 0u;
        uint dockBottom = 0u;
        uint dockTop = 0u;
        uint dockLeft = 0u;
        uint dockCenter = 0u;

        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Right, 0.27f, &dockRight, &dockLeftCenter);
        ImGuiP.DockBuilderSplitNode(dockLeftCenter, ImGuiDir.Down, 0.25f, &dockBottom, &dockTop);
        ImGuiP.DockBuilderSplitNode(dockTop, ImGuiDir.Left, 0.20f / 0.73f, &dockLeft, &dockCenter);

        ImGuiP.DockBuilderDockWindow(EditorPanels.Hierarchy, dockLeft);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Viewport, dockCenter);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Inspector, dockRight);
        ImGuiP.DockBuilderDockWindow(EditorPanels.AssetBrowser, dockBottom);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Console, dockBottom);
    }

    private static void BuildTwoByThreeLayout(uint dockMain)
    {
        // 2 by 3: Viewport top-left 56%, Asset Browser + Console bottom-left 35%,
        // Hierarchy middle-right 18%, Inspector far-right 26%.
        uint dockInspector = 0u;
        uint dockLeftMid = 0u;
        uint dockHierarchy = 0u;
        uint dockLeftCol = 0u;
        uint dockBottomLeft = 0u;
        uint dockViewport = 0u;

        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Right, 0.26f, &dockInspector, &dockLeftMid);
        ImGuiP.DockBuilderSplitNode(dockLeftMid, ImGuiDir.Right, 0.18f / 0.74f, &dockHierarchy, &dockLeftCol);
        ImGuiP.DockBuilderSplitNode(dockLeftCol, ImGuiDir.Down, 0.35f, &dockBottomLeft, &dockViewport);

        ImGuiP.DockBuilderDockWindow(EditorPanels.Viewport, dockViewport);
        ImGuiP.DockBuilderDockWindow(EditorPanels.AssetBrowser, dockBottomLeft);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Console, dockBottomLeft);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Hierarchy, dockHierarchy);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Inspector, dockInspector);
    }

    private static void BuildWideLayout(uint dockMain)
    {
        // Wide: Hierarchy left 18%, Viewport top-center 57%, Inspector right 25%,
        // Asset Browser left + Console right split side-by-side at bottom 24%.
        uint dockBottom = 0u;
        uint dockTop = 0u;
        uint dockBottomRight = 0u;
        uint dockBottomLeft = 0u;
        uint dockLeft = 0u;
        uint dockTopRest = 0u;
        uint dockRight = 0u;
        uint dockCenter = 0u;

        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Down, 0.24f, &dockBottom, &dockTop);
        ImGuiP.DockBuilderSplitNode(dockBottom, ImGuiDir.Right, 0.45f, &dockBottomRight, &dockBottomLeft);
        ImGuiP.DockBuilderSplitNode(dockTop, ImGuiDir.Left, 0.18f, &dockLeft, &dockTopRest);
        ImGuiP.DockBuilderSplitNode(dockTopRest, ImGuiDir.Right, 0.25f / 0.82f, &dockRight, &dockCenter);

        ImGuiP.DockBuilderDockWindow(EditorPanels.Hierarchy, dockLeft);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Viewport, dockCenter);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Inspector, dockRight);
        ImGuiP.DockBuilderDockWindow(EditorPanels.AssetBrowser, dockBottomLeft);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Console, dockBottomRight);
    }

    private static void BuildTallLayout(uint dockMain)
    {
        // Tall: Viewport left 56% full height, Hierarchy top-middle + Asset Browser/Console
        // bottom-middle 20% width, Inspector far-right 24% full height.
        uint dockInspector = 0u;
        uint dockLeftMid = 0u;
        uint dockViewport = 0u;
        uint dockMiddle = 0u;
        uint dockMidBottom = 0u;
        uint dockMidTop = 0u;

        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Right, 0.24f, &dockInspector, &dockLeftMid);
        ImGuiP.DockBuilderSplitNode(dockLeftMid, ImGuiDir.Left, 0.56f / 0.76f, &dockViewport, &dockMiddle);
        ImGuiP.DockBuilderSplitNode(dockMiddle, ImGuiDir.Down, 0.48f, &dockMidBottom, &dockMidTop);

        ImGuiP.DockBuilderDockWindow(EditorPanels.Viewport, dockViewport);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Hierarchy, dockMidTop);
        ImGuiP.DockBuilderDockWindow(EditorPanels.AssetBrowser, dockMidBottom);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Console, dockMidBottom);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Inspector, dockInspector);
    }

    private static void BuildFocusedViewportLayout(uint dockMain)
    {
        // Focused Viewport: Viewport dominant 78%, compact Inspector right 22%.
        // Secondary panels remain cleanly anchored in Inspector's node if toggled back on.
        uint dockRight = 0u;
        uint dockViewport = 0u;

        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Right, 0.22f, &dockRight, &dockViewport);

        ImGuiP.DockBuilderDockWindow(EditorPanels.Viewport, dockViewport);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Inspector, dockRight);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Hierarchy, dockRight);
        ImGuiP.DockBuilderDockWindow(EditorPanels.AssetBrowser, dockRight);
        ImGuiP.DockBuilderDockWindow(EditorPanels.Console, dockRight);
    }

    private static bool IsBuiltInPresetDisplayName(string name)
    {
        for (int i = 0; i <= (int)EditorLayoutPreset.FocusedViewport; i++)
        {
            if (string.Equals(GetPresetDisplayName((EditorLayoutPreset)i), name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
