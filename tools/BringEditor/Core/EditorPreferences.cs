using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using BringEngine.Core.Storage;

namespace BringEditor.Core;

public enum EditorThemePreset : byte
{
    Unity7Graphite = 0,
    BringObsidian = 1,
    MidnightSlate = 2,
    LightStudio = 3,
    HighContrast = 4,
}

public enum EditorDensityPreset : byte
{
    Compact = 0,
    Default = 1,
    Comfortable = 2,
}

public enum EditorRoundingPreset : byte
{
    Sharp = 0,
    Standard = 1,
    Soft = 2,
}

public enum EditorLayoutPreset : byte
{
    Default = 0,
    TwoByThree = 1,
    Wide = 2,
    Tall = 3,
    FocusedViewport = 4,
}

public enum EditorToolbarPreset : byte
{
    Standard = 0,
    Compact = 1,
    Minimal = 2,
}

public enum EditorOverlayPreset : byte
{
    Default = 0,
    Minimal = 1,
    CleanCanvas = 2,
}

public enum AssetBrowserColumnMode : byte
{
    TwoColumn = 0,
    OneColumn = 1,
}

/// <summary>
/// Configurable main toolbar visibility groups and preset selection.
/// </summary>
public struct EditorToolbarConfig
{
    public bool ShowWorkspaceSwitcher;
    public bool ShowSaveUndoRedo;
    public bool ShowTransport;
    public bool ShowPackButton;
    public bool ShowSelectionHistory;
    public bool ShowSearchButton;
    public bool ShowLayoutDropdown;
    public bool ShowPreferencesButton;
    public bool ShowWorkspaceLabels;
    public EditorToolbarPreset Preset;

    public static EditorToolbarConfig CreateDefault()
    {
        return FromPreset(EditorToolbarPreset.Standard);
    }

    public static EditorToolbarConfig FromPreset(EditorToolbarPreset preset)
    {
        switch (preset)
        {
            case EditorToolbarPreset.Compact:
                return new EditorToolbarConfig
                {
                    ShowWorkspaceSwitcher = true,
                    ShowSaveUndoRedo = true,
                    ShowTransport = true,
                    ShowPackButton = true,
                    ShowSelectionHistory = false,
                    ShowSearchButton = true,
                    ShowLayoutDropdown = true,
                    ShowPreferencesButton = true,
                    ShowWorkspaceLabels = false,
                    Preset = EditorToolbarPreset.Compact,
                };

            case EditorToolbarPreset.Minimal:
                return new EditorToolbarConfig
                {
                    ShowWorkspaceSwitcher = true,
                    ShowSaveUndoRedo = false,
                    ShowTransport = true,
                    ShowPackButton = false,
                    ShowSelectionHistory = false,
                    ShowSearchButton = true,
                    ShowLayoutDropdown = true,
                    ShowPreferencesButton = true,
                    ShowWorkspaceLabels = false,
                    Preset = EditorToolbarPreset.Minimal,
                };

            default:
                return new EditorToolbarConfig
                {
                    ShowWorkspaceSwitcher = true,
                    ShowSaveUndoRedo = true,
                    ShowTransport = true,
                    ShowPackButton = true,
                    ShowSelectionHistory = true,
                    ShowSearchButton = true,
                    ShowLayoutDropdown = true,
                    ShowPreferencesButton = true,
                    ShowWorkspaceLabels = true,
                    Preset = EditorToolbarPreset.Standard,
                };
        }
    }
}

/// <summary>
/// Configurable floating viewport overlay visibility, opacity, collapsed bitfield, and preset selection.
/// </summary>
public struct EditorOverlayConfig
{
    public const uint CollapseToolsRail = 1u << 0;
    public const uint CollapseToolSettings = 1u << 1;
    public const uint CollapseGridSnap = 1u << 2;
    public const uint CollapseViewOptions = 1u << 3;
    public const uint CollapseOrientationGizmo = 1u << 4;
    public const uint CollapseViewportStats = 1u << 5;

    public const float MinOpacity = 0.55f;
    public const float MaxOpacity = 0.98f;
    public const float DefaultOpacity = 0.90f;

    public bool ShowOverlays;
    public bool ShowToolsRail;
    public bool ShowToolSettings;
    public bool ShowGridSnap;
    public bool ShowViewOptions;
    public bool ShowOrientationGizmo;
    public bool ShowViewportStats;
    public float Opacity;
    public uint CollapsedMask;
    public EditorOverlayPreset Preset;

    public static EditorOverlayConfig CreateDefault()
    {
        return FromPreset(EditorOverlayPreset.Default);
    }

    public static EditorOverlayConfig FromPreset(EditorOverlayPreset preset)
    {
        switch (preset)
        {
            case EditorOverlayPreset.Minimal:
                return new EditorOverlayConfig
                {
                    ShowOverlays = true,
                    ShowToolsRail = true,
                    ShowToolSettings = false,
                    ShowGridSnap = true,
                    ShowViewOptions = false,
                    ShowOrientationGizmo = true,
                    ShowViewportStats = false,
                    Opacity = DefaultOpacity,
                    CollapsedMask = 0u,
                    Preset = EditorOverlayPreset.Minimal,
                };

            case EditorOverlayPreset.CleanCanvas:
                return new EditorOverlayConfig
                {
                    ShowOverlays = false,
                    ShowToolsRail = true,
                    ShowToolSettings = true,
                    ShowGridSnap = true,
                    ShowViewOptions = true,
                    ShowOrientationGizmo = true,
                    ShowViewportStats = false,
                    Opacity = DefaultOpacity,
                    CollapsedMask = 0u,
                    Preset = EditorOverlayPreset.CleanCanvas,
                };

            default:
                return new EditorOverlayConfig
                {
                    ShowOverlays = true,
                    ShowToolsRail = true,
                    ShowToolSettings = true,
                    ShowGridSnap = true,
                    ShowViewOptions = true,
                    ShowOrientationGizmo = true,
                    ShowViewportStats = true,
                    Opacity = DefaultOpacity,
                    CollapsedMask = 0u,
                    Preset = EditorOverlayPreset.Default,
                };
        }
    }

    public readonly bool IsCollapsed(uint bit)
    {
        return (CollapsedMask & bit) != 0u;
    }

    public void SetCollapsed(uint bit, bool collapsed)
    {
        if (collapsed)
        {
            CollapsedMask |= bit;
        }
        else
        {
            CollapsedMask &= ~bit;
        }
    }

    public void Sanitize()
    {
        if (!float.IsFinite(Opacity))
        {
            Opacity = DefaultOpacity;
        }
        else
        {
            Opacity = Math.Clamp(Opacity, MinOpacity, MaxOpacity);
        }

        if ((byte)Preset > (byte)EditorOverlayPreset.CleanCanvas)
        {
            Preset = EditorOverlayPreset.Default;
        }
    }
}

/// <summary>
/// Visibility toggles for all dockable Bring Editor panels.
/// </summary>
public struct EditorPanelVisibility
{
    public bool Hierarchy;
    public bool Viewport;
    public bool Inspector;
    public bool AssetBrowser;
    public bool Console;
    public bool Preferences;

    public static EditorPanelVisibility CreateDefault()
    {
        return new EditorPanelVisibility
        {
            Hierarchy = true,
            Viewport = true,
            Inspector = true,
            AssetBrowser = true,
            Console = true,
            Preferences = false,
        };
    }

    public void ResetStandardPanels()
    {
        Hierarchy = true;
        Viewport = true;
        Inspector = true;
        AssetBrowser = true;
        Console = true;
    }
}

/// <summary>
/// Complete user customization &amp; studio preference snapshot persisted to <c>preferences.json</c>.
/// </summary>
public struct EditorPreferencesData
{
    public const int SchemaVersion = 1;
    public const float MinUiScale = 0.85f;
    public const float MaxUiScale = 1.50f;
    public const float DefaultUiScale = 1.00f;
    public const float MinThumbnailSize = 48.0f;
    public const float MaxThumbnailSize = 140.0f;
    public const float DefaultThumbnailSize = 84.0f;
    public const int MaxRecentProjects = 10;

    // Appearance & scaling
    public EditorThemePreset Theme;
    public float UiScale;
    public bool UseSystemDpi;
    public EditorDensityPreset Density;
    public EditorRoundingPreset Rounding;
    public bool UseCustomAccent;
    public Vector4 CustomAccentRgb;
    public bool PlaymodeTintEnabled;
    public Vector4 PlaymodeTintColor;
    public bool AlternatingRows;
    public bool ShowShortcutHelperBar;

    // Workflow & asset browser
    public bool ReopenLastProject;
    public bool AutoSaveOnPlay;
    public bool HotReloadEnabled;

    /// <summary>
    /// Enables Dear ImGui multi-monitor tear-off OS windows (<c>ImGuiConfigFlags.ViewportsEnable</c>).
    /// Defaults to <c>false</c> for zero regression on headless/CI/Wayland environments; can be enabled
    /// via Preferences or CLI override on supported desktop display servers (Windows, macOS, Linux X11).
    /// </summary>
    public bool EnableMultiViewport;

    public AssetBrowserColumnMode AssetBrowserMode;
    public float AssetThumbnailSize;

    // Layouts & recents
    public string ActiveLayoutName;
    public EditorLayoutPreset ActiveLayoutPreset;
    public List<string> RecentProjects;

    // Nested chrome & overlay configuration
    public EditorToolbarConfig Toolbar;
    public EditorOverlayConfig Overlays;
    public EditorPanelVisibility Panels;

    public static EditorPreferencesData CreateDefault()
    {
        return new EditorPreferencesData
        {
            Theme = EditorThemePreset.Unity7Graphite,
            UiScale = DefaultUiScale,
            UseSystemDpi = true,
            Density = EditorDensityPreset.Default,
            Rounding = EditorRoundingPreset.Standard,
            UseCustomAccent = false,
            CustomAccentRgb = new Vector4(0.227f, 0.475f, 0.733f, 1.00f), // Unity 7 #3A79BB
            PlaymodeTintEnabled = true,
            PlaymodeTintColor = new Vector4(0.275f, 0.435f, 0.610f, 1.00f), // Subtle studio playmode tint
            AlternatingRows = true,
            ShowShortcutHelperBar = true,
            ReopenLastProject = true,
            AutoSaveOnPlay = true,
            HotReloadEnabled = true,
            EnableMultiViewport = false,
            AssetBrowserMode = AssetBrowserColumnMode.TwoColumn,
            AssetThumbnailSize = DefaultThumbnailSize,
            ActiveLayoutName = "Default",
            ActiveLayoutPreset = EditorLayoutPreset.Default,
            RecentProjects = new List<string>(),
            Toolbar = EditorToolbarConfig.CreateDefault(),
            Overlays = EditorOverlayConfig.CreateDefault(),
            Panels = EditorPanelVisibility.CreateDefault(),
        };
    }

    public void Sanitize()
    {
        if ((byte)Theme > (byte)EditorThemePreset.HighContrast)
        {
            Theme = EditorThemePreset.Unity7Graphite;
        }

        if (!float.IsFinite(UiScale))
        {
            UiScale = DefaultUiScale;
        }
        else
        {
            UiScale = Math.Clamp(UiScale, MinUiScale, MaxUiScale);
        }

        if ((byte)Density > (byte)EditorDensityPreset.Comfortable)
        {
            Density = EditorDensityPreset.Default;
        }

        if ((byte)Rounding > (byte)EditorRoundingPreset.Soft)
        {
            Rounding = EditorRoundingPreset.Standard;
        }

        CustomAccentRgb = SanitizeColor(CustomAccentRgb, new Vector4(0.227f, 0.475f, 0.733f, 1.00f));
        PlaymodeTintColor = SanitizeColor(PlaymodeTintColor, new Vector4(0.275f, 0.435f, 0.610f, 1.00f));

        if ((byte)AssetBrowserMode > (byte)AssetBrowserColumnMode.OneColumn)
        {
            AssetBrowserMode = AssetBrowserColumnMode.TwoColumn;
        }

        if (!float.IsFinite(AssetThumbnailSize))
        {
            AssetThumbnailSize = DefaultThumbnailSize;
        }
        else
        {
            AssetThumbnailSize = Math.Clamp(AssetThumbnailSize, MinThumbnailSize, MaxThumbnailSize);
        }

        if (string.IsNullOrWhiteSpace(ActiveLayoutName))
        {
            ActiveLayoutName = "Default";
        }

        if ((byte)ActiveLayoutPreset > (byte)EditorLayoutPreset.FocusedViewport)
        {
            ActiveLayoutPreset = EditorLayoutPreset.Default;
        }

        if ((byte)Toolbar.Preset > (byte)EditorToolbarPreset.Minimal)
        {
            Toolbar.Preset = EditorToolbarPreset.Standard;
        }

        Overlays.Sanitize();

        if (RecentProjects == null)
        {
            RecentProjects = new List<string>();
        }
        else
        {
            StringComparer cmp = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var seen = new HashSet<string>(cmp);
            var deduped = new List<string>(Math.Min(RecentProjects.Count, MaxRecentProjects));
            for (int i = 0; i < RecentProjects.Count; i++)
            {
                string raw = RecentProjects[i];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string trimmed = raw.Trim();
                if (seen.Add(trimmed))
                {
                    deduped.Add(trimmed);
                    if (deduped.Count >= MaxRecentProjects)
                    {
                        break;
                    }
                }
            }

            RecentProjects.Clear();
            RecentProjects.AddRange(deduped);
        }
    }

    private static Vector4 SanitizeColor(Vector4 color, Vector4 fallback)
    {
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z))
        {
            return fallback;
        }

        float a = float.IsFinite(color.W) ? Math.Clamp(color.W, 0.0f, 1.0f) : 1.0f;
        return new Vector4(
            Math.Clamp(color.X, 0.0f, 1.0f),
            Math.Clamp(color.Y, 0.0f, 1.0f),
            Math.Clamp(color.Z, 0.0f, 1.0f),
            a <= 0.0f ? 1.0f : a);
    }
}

/// <summary>
/// Single navigation snapshot stored inside <see cref="EditorSelectionHistory"/>.
/// </summary>
public readonly struct EditorSelectionHistoryEntry
{
    public readonly string Key;
    public readonly string Label;
    public readonly int Workspace;
    public readonly int Kind;
    public readonly int Index;
    public readonly int SubIndex;

    public EditorSelectionHistoryEntry(
        string key,
        string label = "",
        int workspace = 0,
        int kind = 0,
        int index = -1,
        int subIndex = -1)
    {
        Key = key ?? string.Empty;
        Label = string.IsNullOrEmpty(label) ? Key : label;
        Workspace = workspace;
        Kind = kind;
        Index = index;
        SubIndex = subIndex;
    }

    public bool EqualsEntry(in EditorSelectionHistoryEntry other)
    {
        return Workspace == other.Workspace &&
               Kind == other.Kind &&
               Index == other.Index &&
               SubIndex == other.SubIndex &&
               string.Equals(Key, other.Key, StringComparison.Ordinal);
    }
}

/// <summary>
/// 50-entry circular ring buffer for Unity 7-style Selection History Back/Forward navigation
/// (<c>Ctrl+Shift+[</c> / <c>Ctrl+Shift+]</c>). Safe to use even from a <c>default</c> value.
/// </summary>
public struct EditorSelectionHistory
{
    public const int Capacity = 50;

    private EditorSelectionHistoryEntry[]? _entries;
    private int _start;
    private int _count;
    private int _cursor;

    public static EditorSelectionHistory Create()
    {
        return new EditorSelectionHistory
        {
            _entries = new EditorSelectionHistoryEntry[Capacity],
            _start = 0,
            _count = 0,
            _cursor = -1,
        };
    }

    public readonly int Count => _count;

    public readonly int CurrentIndex => _count > 0 ? _cursor : -1;

    public readonly bool CanGoBack => _entries != null && _count > 0 && _cursor > 0;

    public readonly bool CanGoForward => _entries != null && _count > 0 && _cursor >= 0 && _cursor < _count - 1;

    public void Push(in EditorSelectionHistoryEntry entry)
    {
        if (_entries == null)
        {
            _entries = new EditorSelectionHistoryEntry[Capacity];
            _start = 0;
            _count = 0;
            _cursor = -1;
        }

        if (_count > 0 && _cursor >= 0 && _cursor < _count)
        {
            EditorSelectionHistoryEntry current = _entries[(_start + _cursor) % Capacity];
            if (current.EqualsEntry(in entry))
            {
                return;
            }

            if (_cursor < _count - 1)
            {
                _count = _cursor + 1;
            }
        }

        if (_count < Capacity)
        {
            int writeSlot = (_start + _count) % Capacity;
            _entries[writeSlot] = entry;
            _cursor = _count;
            _count++;
        }
        else
        {
            _entries[_start] = entry;
            _start = (_start + 1) % Capacity;
            _cursor = Capacity - 1;
        }
    }

    public void Push(
        string key,
        string label = "",
        int workspace = 0,
        int kind = 0,
        int index = -1,
        int subIndex = -1)
    {
        EditorSelectionHistoryEntry entry = new(key, label, workspace, kind, index, subIndex);
        Push(in entry);
    }

    public readonly bool TryGetCurrent(out EditorSelectionHistoryEntry entry)
    {
        if (_entries == null || _count <= 0 || _cursor < 0 || _cursor >= _count)
        {
            entry = default;
            return false;
        }

        entry = _entries[(_start + _cursor) % Capacity];
        return true;
    }

    public readonly bool TryPeekBack(out EditorSelectionHistoryEntry entry)
    {
        if (!CanGoBack || _entries == null)
        {
            entry = default;
            return false;
        }

        entry = _entries[(_start + _cursor - 1) % Capacity];
        return true;
    }

    public readonly bool TryPeekForward(out EditorSelectionHistoryEntry entry)
    {
        if (!CanGoForward || _entries == null)
        {
            entry = default;
            return false;
        }

        entry = _entries[(_start + _cursor + 1) % Capacity];
        return true;
    }

    public bool GoBack(out EditorSelectionHistoryEntry entry)
    {
        if (!CanGoBack || _entries == null)
        {
            entry = default;
            return false;
        }

        _cursor--;
        entry = _entries[(_start + _cursor) % Capacity];
        return true;
    }

    public bool GoForward(out EditorSelectionHistoryEntry entry)
    {
        if (!CanGoForward || _entries == null)
        {
            entry = default;
            return false;
        }

        _cursor++;
        entry = _entries[(_start + _cursor) % Capacity];
        return true;
    }

    public void Clear()
    {
        _start = 0;
        _count = 0;
        _cursor = -1;
    }
}

/// <summary>
/// Pure static persistence &amp; query system for Bring Editor preferences (<c>preferences.json</c>)
/// and named docking layouts (<c>layouts/&lt;sanitized&gt;.ini</c>) under
/// <see cref="PlatformPaths.ResolveAppDataDirectory"/> (<c>"BringEditor"</c>).
/// When <see cref="PersistToDisk"/> is <c>false</c> (headless CI and <c>--verify-render</c>),
/// this system NEVER reads or writes the user's AppData directory.
/// </summary>
public static class EditorPreferencesSystem
{
    public const string AppFolderName = "BringEditor";
    public const string PreferencesFileName = "preferences.json";
    public const string LayoutsFolderName = "layouts";

    private static EditorPreferencesData s_current = EditorPreferencesData.CreateDefault();
    private static bool s_initialized;
    private static bool s_persistToDisk;
    private static string s_directory = string.Empty;
    private static readonly Dictionary<string, string> s_inMemoryLayouts = new(StringComparer.OrdinalIgnoreCase);

    public static ref EditorPreferencesData Current => ref s_current;

    public static bool IsInitialized => s_initialized;

    public static bool PersistToDisk => s_persistToDisk;

    public static string PreferencesDirectory => s_directory;

    public static string PreferencesFilePath => string.IsNullOrEmpty(s_directory)
        ? string.Empty
        : Path.Combine(s_directory, PreferencesFileName);

    public static string LayoutsDirectory => string.IsNullOrEmpty(s_directory)
        ? string.Empty
        : Path.Combine(s_directory, LayoutsFolderName);

    public static void Initialize(bool persistToDisk, string? overrideDirectory = null)
    {
        s_persistToDisk = persistToDisk;
        s_inMemoryLayouts.Clear();
        s_current = EditorPreferencesData.CreateDefault();

        if (!persistToDisk)
        {
            s_directory = string.IsNullOrWhiteSpace(overrideDirectory)
                ? string.Empty
                : Path.GetFullPath(overrideDirectory);
            s_initialized = true;
            return;
        }

        s_directory = string.IsNullOrWhiteSpace(overrideDirectory)
            ? PlatformPaths.ResolveAppDataDirectory(AppFolderName)
            : Path.GetFullPath(overrideDirectory);
        s_initialized = true;
        Load();
    }

    public static bool Load()
    {
        if (!s_persistToDisk || string.IsNullOrEmpty(s_directory))
        {
            return false;
        }

        string path = PreferencesFilePath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            if (TryDeserializeJson(json, out EditorPreferencesData loaded))
            {
                s_current = loaded;
                return true;
            }
        }
        catch
        {
            // Keep safe defaults on corrupt/unreadable preference files.
        }

        return false;
    }

    public static bool Save()
    {
        s_current.Sanitize();
        if (!s_persistToDisk || string.IsNullOrEmpty(s_directory))
        {
            return false;
        }

        try
        {
            string json = SerializeToJson(in s_current);
            WriteTextAtomically(PreferencesFilePath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool SaveLayoutIni(string name, string iniContent)
    {
        string safeName = SanitizeLayoutName(name);
        string content = iniContent ?? string.Empty;
        s_inMemoryLayouts[safeName] = content;

        if (!s_persistToDisk || string.IsNullOrEmpty(s_directory))
        {
            return true;
        }

        try
        {
            string layoutPath = Path.Combine(LayoutsDirectory, safeName + ".ini");
            WriteTextAtomically(layoutPath, content);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryLoadLayoutIni(string name, out string iniContent)
    {
        string safeName = SanitizeLayoutName(name);

        if (s_persistToDisk && !string.IsNullOrEmpty(s_directory))
        {
            string layoutPath = Path.Combine(LayoutsDirectory, safeName + ".ini");
            if (File.Exists(layoutPath))
            {
                try
                {
                    iniContent = File.ReadAllText(layoutPath, Encoding.UTF8);
                    s_inMemoryLayouts[safeName] = iniContent;
                    return true;
                }
                catch
                {
                }
            }
        }

        if (s_inMemoryLayouts.TryGetValue(safeName, out string? cached) && cached != null)
        {
            iniContent = cached;
            return true;
        }

        iniContent = string.Empty;
        return false;
    }

    public static bool DeleteLayoutIni(string name)
    {
        string safeName = SanitizeLayoutName(name);
        bool removed = s_inMemoryLayouts.Remove(safeName);

        if (s_persistToDisk && !string.IsNullOrEmpty(s_directory))
        {
            string layoutPath = Path.Combine(LayoutsDirectory, safeName + ".ini");
            if (File.Exists(layoutPath))
            {
                try
                {
                    File.Delete(layoutPath);
                    removed = true;
                }
                catch
                {
                }
            }
        }

        return removed;
    }

    public static string[] ListUserLayouts()
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);

        if (s_persistToDisk && !string.IsNullOrEmpty(s_directory))
        {
            string layoutsDir = LayoutsDirectory;
            if (Directory.Exists(layoutsDir))
            {
                try
                {
                    string[] files = Directory.GetFiles(layoutsDir, "*.ini", SearchOption.TopDirectoryOnly);
                    for (int i = 0; i < files.Length; i++)
                    {
                        string stem = Path.GetFileNameWithoutExtension(files[i]);
                        if (!string.IsNullOrWhiteSpace(stem))
                        {
                            names.Add(stem);
                        }
                    }
                }
                catch
                {
                }
            }
        }

        foreach (string key in s_inMemoryLayouts.Keys)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                names.Add(key);
            }
        }

        if (names.Count == 0)
        {
            return Array.Empty<string>();
        }

        string[] result = new string[names.Count];
        names.CopyTo(result);
        Array.Sort(result, StringComparer.OrdinalIgnoreCase);
        return result;
    }

    public static void ResetToDefaults(bool saveIfPersisting = true)
    {
        s_current = EditorPreferencesData.CreateDefault();
        if (saveIfPersisting && s_persistToDisk)
        {
            Save();
        }
    }

    public static void PushRecentProject(string path, bool saveIfPersisting = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(path.Trim());
        }
        catch
        {
            normalized = path.Trim();
        }

        s_current.RecentProjects ??= new List<string>();
        StringComparison cmp = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        for (int i = s_current.RecentProjects.Count - 1; i >= 0; i--)
        {
            if (string.Equals(s_current.RecentProjects[i], normalized, cmp))
            {
                s_current.RecentProjects.RemoveAt(i);
            }
        }

        s_current.RecentProjects.Insert(0, normalized);
        if (s_current.RecentProjects.Count > EditorPreferencesData.MaxRecentProjects)
        {
            s_current.RecentProjects.RemoveRange(
                EditorPreferencesData.MaxRecentProjects,
                s_current.RecentProjects.Count - EditorPreferencesData.MaxRecentProjects);
        }

        if (saveIfPersisting && s_persistToDisk)
        {
            Save();
        }
    }

    public static string SanitizeLayoutName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Custom";
        }

        string trimmed = name.Trim();
        if (trimmed.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(0, trimmed.Length - 4);
        }

        // Prevent path traversal and strip directory separators before segment sanitization.
        trimmed = trimmed.Replace('/', '_').Replace('\\', '_').Replace("..", "_");
        string safe = PlatformPaths.SanitizeSegment(trimmed.AsSpan(), "Custom");
        safe = safe.Replace('.', '_').Trim('_', ' ');
        return string.IsNullOrWhiteSpace(safe) ? "Custom" : safe;
    }

    public static bool TryParseThemePreset(string? value, out EditorThemePreset preset)
    {
        preset = EditorThemePreset.Unity7Graphite;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = NormalizeToken(value);
        switch (norm)
        {
            case "unity7graphite":
            case "unity7":
            case "graphite":
            case "dark":
            case "default":
                preset = EditorThemePreset.Unity7Graphite;
                return true;

            case "bringobsidian":
            case "obsidian":
            case "legacy":
                preset = EditorThemePreset.BringObsidian;
                return true;

            case "midnightslate":
            case "midnight":
            case "slate":
                preset = EditorThemePreset.MidnightSlate;
                return true;

            case "lightstudio":
            case "light":
                preset = EditorThemePreset.LightStudio;
                return true;

            case "highcontrast":
            case "contrast":
            case "hc":
                preset = EditorThemePreset.HighContrast;
                return true;

            default:
                return false;
        }
    }

    public static bool TryParseDensityPreset(string? value, out EditorDensityPreset preset)
    {
        preset = EditorDensityPreset.Default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = NormalizeToken(value);
        switch (norm)
        {
            case "compact":
            case "dense":
                preset = EditorDensityPreset.Compact;
                return true;

            case "default":
            case "normal":
            case "standard":
                preset = EditorDensityPreset.Default;
                return true;

            case "comfortable":
            case "spacious":
            case "relaxed":
                preset = EditorDensityPreset.Comfortable;
                return true;

            default:
                return false;
        }
    }

    public static bool TryParseLayoutPreset(string? value, out EditorLayoutPreset preset)
    {
        preset = EditorLayoutPreset.Default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = NormalizeToken(value);
        switch (norm)
        {
            case "default":
            case "classic":
                preset = EditorLayoutPreset.Default;
                return true;

            case "twobythree":
            case "2by3":
            case "2x3":
                preset = EditorLayoutPreset.TwoByThree;
                return true;

            case "wide":
                preset = EditorLayoutPreset.Wide;
                return true;

            case "tall":
                preset = EditorLayoutPreset.Tall;
                return true;

            case "focusedviewport":
            case "focused":
            case "viewport":
                preset = EditorLayoutPreset.FocusedViewport;
                return true;

            default:
                return false;
        }
    }

    public static bool TryParseRoundingPreset(string? value, out EditorRoundingPreset preset)
    {
        preset = EditorRoundingPreset.Standard;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = NormalizeToken(value);
        switch (norm)
        {
            case "sharp":
                preset = EditorRoundingPreset.Sharp;
                return true;

            case "standard":
            case "default":
                preset = EditorRoundingPreset.Standard;
                return true;

            case "soft":
            case "rounded":
                preset = EditorRoundingPreset.Soft;
                return true;

            default:
                return false;
        }
    }

    public static bool TryParseToolbarPreset(string? value, out EditorToolbarPreset preset)
    {
        preset = EditorToolbarPreset.Standard;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = NormalizeToken(value);
        switch (norm)
        {
            case "standard":
            case "default":
                preset = EditorToolbarPreset.Standard;
                return true;

            case "compact":
                preset = EditorToolbarPreset.Compact;
                return true;

            case "minimal":
                preset = EditorToolbarPreset.Minimal;
                return true;

            default:
                return false;
        }
    }

    public static bool TryParseOverlayPreset(string? value, out EditorOverlayPreset preset)
    {
        preset = EditorOverlayPreset.Default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = NormalizeToken(value);
        switch (norm)
        {
            case "default":
            case "standard":
                preset = EditorOverlayPreset.Default;
                return true;

            case "minimal":
                preset = EditorOverlayPreset.Minimal;
                return true;

            case "cleancanvas":
            case "clean":
            case "none":
                preset = EditorOverlayPreset.CleanCanvas;
                return true;

            default:
                return false;
        }
    }

    public static bool TryParseAssetBrowserColumnMode(string? value, out AssetBrowserColumnMode mode)
    {
        mode = AssetBrowserColumnMode.TwoColumn;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string norm = NormalizeToken(value);
        switch (norm)
        {
            case "twocolumn":
            case "2col":
            case "two":
                mode = AssetBrowserColumnMode.TwoColumn;
                return true;

            case "onecolumn":
            case "1col":
            case "one":
                mode = AssetBrowserColumnMode.OneColumn;
                return true;

            default:
                return false;
        }
    }

    public static string SerializeToJson(in EditorPreferencesData data)
    {
        EditorPreferencesData clean = data;
        clean.Sanitize();

        using var ms = new MemoryStream(2048);
        var writerOptions = new JsonWriterOptions
        {
            Indented = true,
        };

        using (var writer = new Utf8JsonWriter(ms, writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", EditorPreferencesData.SchemaVersion);

            writer.WriteString("theme", clean.Theme.ToString());
            writer.WriteNumber("uiScale", clean.UiScale);
            writer.WriteBoolean("useSystemDpi", clean.UseSystemDpi);
            writer.WriteString("density", clean.Density.ToString());
            writer.WriteString("rounding", clean.Rounding.ToString());
            writer.WriteBoolean("useCustomAccent", clean.UseCustomAccent);
            WriteColorArray(writer, "customAccentRgb", clean.CustomAccentRgb);
            writer.WriteBoolean("playmodeTintEnabled", clean.PlaymodeTintEnabled);
            WriteColorArray(writer, "playmodeTintColor", clean.PlaymodeTintColor);
            writer.WriteBoolean("alternatingRows", clean.AlternatingRows);
            writer.WriteBoolean("showShortcutHelperBar", clean.ShowShortcutHelperBar);

            writer.WriteBoolean("reopenLastProject", clean.ReopenLastProject);
            writer.WriteBoolean("autoSaveOnPlay", clean.AutoSaveOnPlay);
            writer.WriteBoolean("hotReloadEnabled", clean.HotReloadEnabled);
            writer.WriteBoolean("enableMultiViewport", clean.EnableMultiViewport);
            writer.WriteString("assetBrowserMode", clean.AssetBrowserMode.ToString());
            writer.WriteNumber("assetThumbnailSize", clean.AssetThumbnailSize);

            writer.WriteString("activeLayoutName", clean.ActiveLayoutName);
            writer.WriteString("activeLayoutPreset", clean.ActiveLayoutPreset.ToString());

            writer.WriteStartArray("recentProjects");
            if (clean.RecentProjects != null)
            {
                for (int i = 0; i < clean.RecentProjects.Count; i++)
                {
                    writer.WriteStringValue(clean.RecentProjects[i]);
                }
            }

            writer.WriteEndArray();

            writer.WriteStartObject("toolbar");
            writer.WriteBoolean("showWorkspaceSwitcher", clean.Toolbar.ShowWorkspaceSwitcher);
            writer.WriteBoolean("showSaveUndoRedo", clean.Toolbar.ShowSaveUndoRedo);
            writer.WriteBoolean("showTransport", clean.Toolbar.ShowTransport);
            writer.WriteBoolean("showPackButton", clean.Toolbar.ShowPackButton);
            writer.WriteBoolean("showSelectionHistory", clean.Toolbar.ShowSelectionHistory);
            writer.WriteBoolean("showSearchButton", clean.Toolbar.ShowSearchButton);
            writer.WriteBoolean("showLayoutDropdown", clean.Toolbar.ShowLayoutDropdown);
            writer.WriteBoolean("showPreferencesButton", clean.Toolbar.ShowPreferencesButton);
            writer.WriteBoolean("showWorkspaceLabels", clean.Toolbar.ShowWorkspaceLabels);
            writer.WriteString("preset", clean.Toolbar.Preset.ToString());
            writer.WriteEndObject();

            writer.WriteStartObject("overlays");
            writer.WriteBoolean("showOverlays", clean.Overlays.ShowOverlays);
            writer.WriteBoolean("showToolsRail", clean.Overlays.ShowToolsRail);
            writer.WriteBoolean("showToolSettings", clean.Overlays.ShowToolSettings);
            writer.WriteBoolean("showGridSnap", clean.Overlays.ShowGridSnap);
            writer.WriteBoolean("showViewOptions", clean.Overlays.ShowViewOptions);
            writer.WriteBoolean("showOrientationGizmo", clean.Overlays.ShowOrientationGizmo);
            writer.WriteBoolean("showViewportStats", clean.Overlays.ShowViewportStats);
            writer.WriteNumber("opacity", clean.Overlays.Opacity);
            writer.WriteNumber("collapsedMask", clean.Overlays.CollapsedMask);
            writer.WriteString("preset", clean.Overlays.Preset.ToString());
            writer.WriteEndObject();

            writer.WriteStartObject("panels");
            writer.WriteBoolean("hierarchy", clean.Panels.Hierarchy);
            writer.WriteBoolean("viewport", clean.Panels.Viewport);
            writer.WriteBoolean("inspector", clean.Panels.Inspector);
            writer.WriteBoolean("assetBrowser", clean.Panels.AssetBrowser);
            writer.WriteBoolean("console", clean.Panels.Console);
            writer.WriteBoolean("preferences", clean.Panels.Preferences);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static bool TryDeserializeJson(string json, out EditorPreferencesData data)
    {
        data = EditorPreferencesData.CreateDefault();
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (TryReadString(root, "theme", out string? themeStr) &&
                TryParseThemePreset(themeStr, out EditorThemePreset theme))
            {
                data.Theme = theme;
            }

            if (TryReadFloat(root, "uiScale", out float uiScale))
            {
                data.UiScale = uiScale;
            }

            if (TryReadBool(root, "useSystemDpi", out bool useSystemDpi))
            {
                data.UseSystemDpi = useSystemDpi;
            }

            if (TryReadString(root, "density", out string? densityStr) &&
                TryParseDensityPreset(densityStr, out EditorDensityPreset density))
            {
                data.Density = density;
            }

            if (TryReadString(root, "rounding", out string? roundingStr) &&
                TryParseRoundingPreset(roundingStr, out EditorRoundingPreset rounding))
            {
                data.Rounding = rounding;
            }

            if (TryReadBool(root, "useCustomAccent", out bool useCustomAccent))
            {
                data.UseCustomAccent = useCustomAccent;
            }

            if (TryReadColorArray(root, "customAccentRgb", out Vector4 customAccent))
            {
                data.CustomAccentRgb = customAccent;
            }

            if (TryReadBool(root, "playmodeTintEnabled", out bool playmodeTintEnabled))
            {
                data.PlaymodeTintEnabled = playmodeTintEnabled;
            }

            if (TryReadColorArray(root, "playmodeTintColor", out Vector4 playmodeTint))
            {
                data.PlaymodeTintColor = playmodeTint;
            }

            if (TryReadBool(root, "alternatingRows", out bool alternatingRows))
            {
                data.AlternatingRows = alternatingRows;
            }

            if (TryReadBool(root, "showShortcutHelperBar", out bool showShortcutHelperBar))
            {
                data.ShowShortcutHelperBar = showShortcutHelperBar;
            }

            if (TryReadBool(root, "reopenLastProject", out bool reopenLastProject))
            {
                data.ReopenLastProject = reopenLastProject;
            }

            if (TryReadBool(root, "autoSaveOnPlay", out bool autoSaveOnPlay))
            {
                data.AutoSaveOnPlay = autoSaveOnPlay;
            }

            if (TryReadBool(root, "hotReloadEnabled", out bool hotReloadEnabled))
            {
                data.HotReloadEnabled = hotReloadEnabled;
            }

            if (TryReadBool(root, "enableMultiViewport", out bool enableMultiViewport))
            {
                data.EnableMultiViewport = enableMultiViewport;
            }

            if (TryReadString(root, "assetBrowserMode", out string? browserModeStr) &&
                TryParseAssetBrowserColumnMode(browserModeStr, out AssetBrowserColumnMode browserMode))
            {
                data.AssetBrowserMode = browserMode;
            }

            if (TryReadFloat(root, "assetThumbnailSize", out float thumbSize))
            {
                data.AssetThumbnailSize = thumbSize;
            }

            if (TryReadString(root, "activeLayoutName", out string? layoutName) &&
                !string.IsNullOrWhiteSpace(layoutName))
            {
                data.ActiveLayoutName = layoutName;
            }

            if (TryReadString(root, "activeLayoutPreset", out string? layoutPresetStr) &&
                TryParseLayoutPreset(layoutPresetStr, out EditorLayoutPreset layoutPreset))
            {
                data.ActiveLayoutPreset = layoutPreset;
            }

            if (root.TryGetProperty("recentProjects", out JsonElement recentsElem) &&
                recentsElem.ValueKind == JsonValueKind.Array)
            {
                data.RecentProjects.Clear();
                foreach (JsonElement item in recentsElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? p = item.GetString();
                        if (!string.IsNullOrWhiteSpace(p))
                        {
                            data.RecentProjects.Add(p);
                        }
                    }
                }
            }

            if (root.TryGetProperty("toolbar", out JsonElement tb) && tb.ValueKind == JsonValueKind.Object)
            {
                if (TryReadString(tb, "preset", out string? tbPresetStr) &&
                    TryParseToolbarPreset(tbPresetStr, out EditorToolbarPreset tbPreset))
                {
                    data.Toolbar = EditorToolbarConfig.FromPreset(tbPreset);
                }

                if (TryReadBool(tb, "showWorkspaceSwitcher", out bool v0))
                {
                    data.Toolbar.ShowWorkspaceSwitcher = v0;
                }

                if (TryReadBool(tb, "showSaveUndoRedo", out bool v1))
                {
                    data.Toolbar.ShowSaveUndoRedo = v1;
                }

                if (TryReadBool(tb, "showTransport", out bool v2))
                {
                    data.Toolbar.ShowTransport = v2;
                }

                if (TryReadBool(tb, "showPackButton", out bool v3))
                {
                    data.Toolbar.ShowPackButton = v3;
                }

                if (TryReadBool(tb, "showSelectionHistory", out bool v4))
                {
                    data.Toolbar.ShowSelectionHistory = v4;
                }

                if (TryReadBool(tb, "showSearchButton", out bool v5))
                {
                    data.Toolbar.ShowSearchButton = v5;
                }

                if (TryReadBool(tb, "showLayoutDropdown", out bool v6))
                {
                    data.Toolbar.ShowLayoutDropdown = v6;
                }

                if (TryReadBool(tb, "showPreferencesButton", out bool v7))
                {
                    data.Toolbar.ShowPreferencesButton = v7;
                }

                if (TryReadBool(tb, "showWorkspaceLabels", out bool v8))
                {
                    data.Toolbar.ShowWorkspaceLabels = v8;
                }
            }

            if (root.TryGetProperty("overlays", out JsonElement ov) && ov.ValueKind == JsonValueKind.Object)
            {
                if (TryReadString(ov, "preset", out string? ovPresetStr) &&
                    TryParseOverlayPreset(ovPresetStr, out EditorOverlayPreset ovPreset))
                {
                    data.Overlays = EditorOverlayConfig.FromPreset(ovPreset);
                }

                if (TryReadBool(ov, "showOverlays", out bool o0))
                {
                    data.Overlays.ShowOverlays = o0;
                }

                if (TryReadBool(ov, "showToolsRail", out bool o1))
                {
                    data.Overlays.ShowToolsRail = o1;
                }

                if (TryReadBool(ov, "showToolSettings", out bool o2))
                {
                    data.Overlays.ShowToolSettings = o2;
                }

                if (TryReadBool(ov, "showGridSnap", out bool o3))
                {
                    data.Overlays.ShowGridSnap = o3;
                }

                if (TryReadBool(ov, "showViewOptions", out bool o4))
                {
                    data.Overlays.ShowViewOptions = o4;
                }

                if (TryReadBool(ov, "showOrientationGizmo", out bool o5))
                {
                    data.Overlays.ShowOrientationGizmo = o5;
                }

                if (TryReadBool(ov, "showViewportStats", out bool o6))
                {
                    data.Overlays.ShowViewportStats = o6;
                }

                if (TryReadFloat(ov, "opacity", out float opacity))
                {
                    data.Overlays.Opacity = opacity;
                }

                if (TryReadUInt(ov, "collapsedMask", out uint collapsedMask))
                {
                    data.Overlays.CollapsedMask = collapsedMask;
                }
            }

            if (root.TryGetProperty("panels", out JsonElement pn) && pn.ValueKind == JsonValueKind.Object)
            {
                if (TryReadBool(pn, "hierarchy", out bool p0))
                {
                    data.Panels.Hierarchy = p0;
                }

                if (TryReadBool(pn, "viewport", out bool p1))
                {
                    data.Panels.Viewport = p1;
                }

                if (TryReadBool(pn, "inspector", out bool p2))
                {
                    data.Panels.Inspector = p2;
                }

                if (TryReadBool(pn, "assetBrowser", out bool p3))
                {
                    data.Panels.AssetBrowser = p3;
                }

                if (TryReadBool(pn, "console", out bool p4))
                {
                    data.Panels.Console = p4;
                }

                if (TryReadBool(pn, "preferences", out bool p5))
                {
                    data.Panels.Preferences = p5;
                }
            }

            data.Sanitize();
            return true;
        }
        catch
        {
            data = EditorPreferencesData.CreateDefault();
            return false;
        }
    }

    private static void WriteTextAtomically(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = path + ".tmp";
        File.WriteAllText(tempPath, content, Encoding.UTF8);
        File.Move(tempPath, path, overwrite: true);
    }

    private static void WriteColorArray(Utf8JsonWriter writer, string propertyName, Vector4 color)
    {
        writer.WriteStartArray(propertyName);
        writer.WriteNumberValue(color.X);
        writer.WriteNumberValue(color.Y);
        writer.WriteNumberValue(color.Z);
        writer.WriteNumberValue(color.W);
        writer.WriteEndArray();
    }

    private static bool TryReadColorArray(JsonElement obj, string name, out Vector4 color)
    {
        color = Vector4.One;
        if (!obj.TryGetProperty(name, out JsonElement elem) || elem.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        float r = 0f;
        float g = 0f;
        float b = 0f;
        float a = 1f;
        int idx = 0;
        foreach (JsonElement item in elem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetSingle(out float v))
            {
                return false;
            }

            if (idx == 0)
            {
                r = v;
            }
            else if (idx == 1)
            {
                g = v;
            }
            else if (idx == 2)
            {
                b = v;
            }
            else if (idx == 3)
            {
                a = v;
            }

            idx++;
        }

        if (idx < 3)
        {
            return false;
        }

        color = new Vector4(r, g, b, a);
        return true;
    }

    private static bool TryReadString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out JsonElement elem) || elem.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = elem.GetString();
        return value != null;
    }

    private static bool TryReadBool(JsonElement obj, string name, out bool value)
    {
        value = false;
        if (!obj.TryGetProperty(name, out JsonElement elem))
        {
            return false;
        }

        if (elem.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (elem.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        return false;
    }

    private static bool TryReadFloat(JsonElement obj, string name, out float value)
    {
        value = 0f;
        if (!obj.TryGetProperty(name, out JsonElement elem) || elem.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        return elem.TryGetSingle(out value);
    }

    private static bool TryReadUInt(JsonElement obj, string name, out uint value)
    {
        value = 0u;
        if (!obj.TryGetProperty(name, out JsonElement elem) || elem.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        return elem.TryGetUInt32(out value);
    }

    private static string NormalizeToken(string value)
    {
        Span<char> buf = stackalloc char[64];
        int len = 0;
        for (int i = 0; i < value.Length && len < buf.Length; i++)
        {
            char c = value[i];
            if (char.IsLetterOrDigit(c))
            {
                buf[len++] = char.ToLowerInvariant(c);
            }
        }

        return new string(buf.Slice(0, len));
    }
}
