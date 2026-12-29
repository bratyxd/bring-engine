using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading.Tasks;
using System.Xml.Linq;
using BringEditor.Sdk;
using BringEngine.Assets.Data;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

public enum EditorPluginStatus : byte
{
    Loaded = 0,
    Faulted = 1,
    LoadFailed = 2,
    Unloaded = 3,
}

public sealed class EditorPluginInfo
{
    public string Id { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Author { get; init; } = string.Empty;

    public string SourceSpec { get; init; } = string.Empty;

    public string AssemblyPath { get; init; } = string.Empty;

    public string ShadowAssemblyPath { get; init; } = string.Empty;

    public EditorPluginStatus Status
    {
        get; init;
    }

    public string LastError { get; init; } = string.Empty;

    public int WindowCount
    {
        get; init;
    }

    public int MarkerInspectorCount
    {
        get; init;
    }

    public int AssetEditorCount
    {
        get; init;
    }

    public int SceneGizmoCount
    {
        get; init;
    }

    public int CommandCount
    {
        get; init;
    }

    public int AssetContextActionCount
    {
        get; init;
    }
}

public sealed class EditorPluginWindowInfo
{
    public string PluginId { get; init; } = string.Empty;

    public string Id { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string MenuPath { get; init; } = string.Empty;

    public bool DefaultOpen
    {
        get; init;
    }

    public bool IsOpen
    {
        get; init;
    }

    public bool IsFaulted
    {
        get; init;
    }
}

public sealed class EditorPluginCommandInfo
{
    public string PluginId { get; init; } = string.Empty;

    public string Id { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public string ShortcutHint { get; init; } = string.Empty;

    public bool IsFaulted
    {
        get; init;
    }
}

public sealed class EditorPluginAssetEditorInfo
{
    public string PluginId { get; init; } = string.Empty;

    public string Extension { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public bool IsFaulted
    {
        get; init;
    }
}

public sealed class EditorPluginAssetContextActionInfo
{
    public string PluginId { get; init; } = string.Empty;

    public string Id { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public bool IsFaulted
    {
        get; init;
    }
}

/// <summary>
/// Tier 2 collectible <see cref="AssemblyLoadContext"/> plugin host for BringEditor.
/// Loads game-specific C# editor plugins declared in <c>.bproj</c> <c>"editor_plugins"</c> (or auto-discovered
/// under <c>editor/*.Editor.dll</c>) via Windows-safe shadow copying, supports on-demand <c>.csproj</c> builds,
/// isolates plugin exceptions per plugin, and cleanly unloads assemblies on reload/shutdown.
/// </summary>
public sealed unsafe class EditorPluginHost : IDisposable
{
    private const int DefaultBuildTimeoutMs = 120_000;

    private static readonly HashSet<string> s_sharedHostAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BringEngine",
        "BringEditor.Sdk",
        "Hexa.NET.ImGui",
        "HexaGen.Runtime",
        "SDL3-CS",
    };

    private static readonly HashSet<string> s_shadowSkipExactStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "BringEngine",
        "BringEditor",
        "BringEditor.Sdk",
        "Hexa.NET.ImGui",
        "HexaGen.Runtime",
        "SDL3-CS",
        "SDL3",
        "libSDL3",
        "SDL3_shadercross",
        "libSDL3_shadercross",
        "cimgui",
        "libcimgui",
        "StbImageSharp",
        "StbTrueTypeSharp",
        "NVorbis",
    };

    private static bool s_prunedStaleShadowDirs;

    private sealed class PluginAssemblyLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver? _resolver;
        private readonly string _shadowDir;

        public PluginAssemblyLoadContext(string name, string shadowPluginDllPath, string shadowDir)
            : base(name, isCollectible: true)
        {
            _shadowDir = shadowDir;
            try
            {
                _resolver = new AssemblyDependencyResolver(shadowPluginDllPath);
            }
            catch
            {
                _resolver = null;
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName))
            {
                return null;
            }

            if (s_sharedHostAssemblies.Contains(simpleName))
            {
                return null;
            }

            if (simpleName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                simpleName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                simpleName.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
                simpleName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string shadowCandidate = Path.Combine(_shadowDir, simpleName + ".dll");
            if (File.Exists(shadowCandidate))
            {
                return LoadFromAssemblyPath(shadowCandidate);
            }

            string? resolvedPath = _resolver?.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
            {
                return LoadFromAssemblyPath(resolvedPath);
            }

            return null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            string? resolvedPath = _resolver?.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
            {
                return LoadUnmanagedDllFromPath(resolvedPath);
            }

            return nint.Zero;
        }
    }

    private sealed class LoadedAssemblySlot
    {
        public readonly string SourceSpec;
        public readonly string SourceAssemblyPath;
        public readonly string? SourceProjectDir;
        public readonly string ShadowDir;
        public readonly string ShadowAssemblyPath;
        public PluginAssemblyLoadContext? LoadContext;

        public LoadedAssemblySlot(
            string sourceSpec,
            string sourceAssemblyPath,
            string? sourceProjectDir,
            string shadowDir,
            string shadowAssemblyPath,
            PluginAssemblyLoadContext? loadContext)
        {
            SourceSpec = sourceSpec;
            SourceAssemblyPath = sourceAssemblyPath;
            SourceProjectDir = sourceProjectDir;
            ShadowDir = shadowDir;
            ShadowAssemblyPath = shadowAssemblyPath;
            LoadContext = loadContext;
        }
    }

    private sealed class PluginRecord
    {
        public string Id = string.Empty;
        public string DisplayName = string.Empty;
        public string Version = string.Empty;
        public string Author = string.Empty;
        public string SourceSpec = string.Empty;
        public string AssemblyPath = string.Empty;
        public string ShadowAssemblyPath = string.Empty;
        public EditorPluginStatus Status = EditorPluginStatus.Loaded;
        public string LastError = string.Empty;
        public Action? UnregisterCallback;
        public int WindowCount;
        public int MarkerInspectorCount;
        public int AssetEditorCount;
        public int SceneGizmoCount;
        public int CommandCount;
        public int AssetContextActionCount;

        public bool IsActive => Status == EditorPluginStatus.Loaded;
    }

    private sealed class WindowSlot
    {
        public readonly PluginRecord Owner;
        public readonly EditorPluginWindowRegistration Registration;
        public bool IsOpen;

        public WindowSlot(PluginRecord owner, EditorPluginWindowRegistration registration, bool isOpen)
        {
            Owner = owner;
            Registration = registration;
            IsOpen = isOpen;
        }
    }

    private sealed class MarkerInspectorSlot
    {
        public readonly PluginRecord Owner;
        public readonly EditorPluginMarkerInspectorRegistration Registration;

        public MarkerInspectorSlot(PluginRecord owner, EditorPluginMarkerInspectorRegistration registration)
        {
            Owner = owner;
            Registration = registration;
        }
    }

    private sealed class AssetEditorSlot
    {
        public readonly PluginRecord Owner;
        public readonly EditorPluginAssetEditorRegistration Registration;

        public AssetEditorSlot(PluginRecord owner, EditorPluginAssetEditorRegistration registration)
        {
            Owner = owner;
            Registration = registration;
        }
    }

    private sealed class SceneGizmoSlot
    {
        public readonly PluginRecord Owner;
        public readonly EditorPluginSceneGizmoRegistration Registration;

        public SceneGizmoSlot(PluginRecord owner, EditorPluginSceneGizmoRegistration registration)
        {
            Owner = owner;
            Registration = registration;
        }
    }

    private sealed class CommandSlot
    {
        public readonly PluginRecord Owner;
        public readonly EditorPluginCommandRegistration Registration;

        public CommandSlot(PluginRecord owner, EditorPluginCommandRegistration registration)
        {
            Owner = owner;
            Registration = registration;
        }
    }

    private sealed class AssetContextActionSlot
    {
        public readonly PluginRecord Owner;
        public readonly EditorPluginAssetContextActionRegistration Registration;

        public AssetContextActionSlot(PluginRecord owner, EditorPluginAssetContextActionRegistration registration)
        {
            Owner = owner;
            Registration = registration;
        }
    }

    private static readonly StringComparison s_pathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private readonly List<LoadedAssemblySlot> _assemblySlots = new();
    private readonly List<PluginRecord> _plugins = new();
    private readonly List<WindowSlot> _windows = new();
    private readonly List<MarkerInspectorSlot> _markerInspectors = new();
    private readonly List<AssetEditorSlot> _assetEditors = new();
    private readonly List<SceneGizmoSlot> _sceneGizmos = new();
    private readonly List<CommandSlot> _commands = new();
    private readonly List<AssetContextActionSlot> _assetContextActions = new();

    private readonly Dictionary<string, bool> _persistedWindowOpenStates = new(StringComparer.Ordinal);
    private readonly List<WeakReference> _unloadingContexts = new();
    private readonly List<string> _shadowDirsPendingCleanup = new();

    // Immutable snapshots rebuilt on load/fault/window-toggle so callers never retain live plugin objects
    private EditorPluginInfo[] _pluginSnapshots = Array.Empty<EditorPluginInfo>();
    private EditorPluginWindowInfo[] _windowSnapshots = Array.Empty<EditorPluginWindowInfo>();
    private EditorPluginCommandInfo[] _commandSnapshots = Array.Empty<EditorPluginCommandInfo>();
    private EditorPluginAssetEditorInfo[] _assetEditorSnapshots = Array.Empty<EditorPluginAssetEditorInfo>();
    private EditorPluginAssetContextActionInfo[] _assetContextActionSnapshots = Array.Empty<EditorPluginAssetContextActionInfo>();

    private string _loadedProjectRoot = string.Empty;
    private bool _hasPendingSourceChanges;
    private bool _disposed;
    private int _revision;

    public bool BuildCsprojOnLoad { get; set; } = true;

    public bool AutoRebuildCsprojOnSourceChange
    {
        get; set;
    }

    public bool AutoDiscoverEditorDlls { get; set; } = true;

    public int Revision => _revision;

    public bool HasPendingSourceChanges => _hasPendingSourceChanges;

    public IReadOnlyList<EditorPluginInfo> LoadedPlugins => _pluginSnapshots;

    public IReadOnlyList<EditorPluginWindowInfo> Windows => _windowSnapshots;

    public IReadOnlyList<EditorPluginCommandInfo> Commands => _commandSnapshots;

    public IReadOnlyList<EditorPluginAssetEditorInfo> AssetEditors => _assetEditorSnapshots;

    public IReadOnlyList<EditorPluginAssetContextActionInfo> AssetContextActions => _assetContextActionSnapshots;

    public int MarkerInspectorCount => _markerInspectors.Count;

    public int SceneGizmoCount => _sceneGizmos.Count;

    public int ActivePluginCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _plugins.Count; i++)
            {
                if (_plugins[i].Status == EditorPluginStatus.Loaded)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int FaultedPluginCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _plugins.Count; i++)
            {
                if (_plugins[i].Status == EditorPluginStatus.Faulted)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int LiveUnloadingContextCount
    {
        get
        {
            PruneDeadUnloadingReferences();
            return _unloadingContexts.Count;
        }
    }

    public int LoadForProject(
        string? projectRoot,
        in BringProjectData projectData,
        bool hasProjectData,
        EditorConsoleLog? console = null,
        bool? buildCsproj = null)
    {
        UnloadAll(waitForGcCollect: false, console: console);
        _hasPendingSourceChanges = false;
        _loadedProjectRoot = string.IsNullOrWhiteSpace(projectRoot) ? string.Empty : Path.GetFullPath(projectRoot);
        _revision++;

        if (string.IsNullOrEmpty(_loadedProjectRoot))
        {
            RebuildSnapshots();
            return 0;
        }

        bool shouldBuild = buildCsproj ?? BuildCsprojOnLoad;
        var loadedAssemblyPaths = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        // 1. Explicit plugins declared in .bproj "editor_plugins"
        if (hasProjectData)
        {
            string[] configured = BringProjectSystem.GetEditorPluginPaths(in projectData);
            for (int i = 0; i < configured.Length; i++)
            {
                string spec = configured[i];
                LoadConfiguredPluginSpec(_loadedProjectRoot, spec, shouldBuild, loadedAssemblyPaths, console);
            }
        }

        // 2. Optional auto-discovery in <projectRoot>/editor/*.Editor.dll
        if (AutoDiscoverEditorDlls)
        {
            string editorDir = Path.Combine(_loadedProjectRoot, "editor");
            if (Directory.Exists(editorDir))
            {
                try
                {
                    string[] discovered = Directory.GetFiles(editorDir, "*.Editor.dll", SearchOption.TopDirectoryOnly);
                    Array.Sort(discovered, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < discovered.Length; i++)
                    {
                        string fullDll = Path.GetFullPath(discovered[i]);
                        if (loadedAssemblyPaths.Contains(fullDll))
                        {
                            continue;
                        }

                        LoadPluginFromAssemblyPathInternal(
                            dllPath: fullDll,
                            sourceSpec: Path.GetRelativePath(_loadedProjectRoot, fullDll).Replace('\\', '/'),
                            sourceProjectDir: editorDir,
                            loadedAssemblyPaths: loadedAssemblyPaths,
                            console: console);
                    }
                }
                catch (Exception ex)
                {
                    console?.Warn($"Failed scanning '{editorDir}' for *.Editor.dll plugins: {ex.Message}");
                }
            }
        }

        RebuildSnapshots();
        return ActivePluginCount;
    }

    public int Reload(
        string? projectRoot,
        in BringProjectData projectData,
        bool hasProjectData,
        EditorConsoleLog? console = null,
        bool? buildCsproj = null)
    {
        return LoadForProject(projectRoot, in projectData, hasProjectData, console, buildCsproj);
    }

    public bool LoadPluginFromAssemblyPath(
        string dllPath,
        EditorConsoleLog? console = null,
        string? sourceSpec = null)
    {
        if (string.IsNullOrWhiteSpace(dllPath))
        {
            console?.Error("Plugin DLL path must not be empty.");
            return false;
        }

        string fullDll = Path.GetFullPath(dllPath);
        var loadedSet = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _assemblySlots.Count; i++)
        {
            loadedSet.Add(_assemblySlots[i].SourceAssemblyPath);
        }

        bool ok = LoadPluginFromAssemblyPathInternal(
            dllPath: fullDll,
            sourceSpec: string.IsNullOrWhiteSpace(sourceSpec) ? fullDll : sourceSpec,
            sourceProjectDir: Path.GetDirectoryName(fullDll),
            loadedAssemblyPaths: loadedSet,
            console: console);
        _revision++;
        RebuildSnapshots();
        return ok;
    }

    public bool LoadPluginFromCsprojPath(
        string csprojPath,
        EditorConsoleLog? console = null,
        bool buildProject = true)
    {
        if (string.IsNullOrWhiteSpace(csprojPath))
        {
            console?.Error("Plugin .csproj path must not be empty.");
            return false;
        }

        string fullCsproj = Path.GetFullPath(csprojPath);
        string? projectDir = Path.GetDirectoryName(fullCsproj);
        var loadedSet = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _assemblySlots.Count; i++)
        {
            loadedSet.Add(_assemblySlots[i].SourceAssemblyPath);
        }

        bool ok = LoadCsprojPluginInternal(
            fullCsproj,
            sourceSpec: fullCsproj,
            buildProject: buildProject,
            loadedAssemblyPaths: loadedSet,
            console: console);
        if (ok && projectDir != null)
        {
            _hasPendingSourceChanges = false;
        }

        _revision++;
        RebuildSnapshots();
        return ok;
    }

    /// <summary>
    /// Unloads all loaded plugins, clears every registration table and delegate reference,
    /// calls <see cref="AssemblyLoadContext.Unload"/> on each collectible context, and optionally
    /// runs GC collection cycles to verify collectible ALC reclamation.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool UnloadAll(bool waitForGcCollect = false, int maxGcIterations = 12, EditorConsoleLog? console = null)
    {
        UnloadAllCore(console);
        RebuildSnapshots();

        if (waitForGcCollect)
        {
            int iterations = Math.Max(1, maxGcIterations);
            for (int i = 0; i < iterations; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                PruneDeadUnloadingReferences();
                if (_unloadingContexts.Count == 0)
                {
                    break;
                }
            }
        }

        TryCleanupShadowDirectories();
        return LiveUnloadingContextCount == 0;
    }

    public bool IsWindowOpen(string windowId)
    {
        for (int i = 0; i < _windows.Count; i++)
        {
            if (string.Equals(_windows[i].Registration.Id, windowId, StringComparison.Ordinal))
            {
                return _windows[i].IsOpen;
            }
        }

        return false;
    }

    public bool SetWindowOpen(string windowId, bool isOpen)
    {
        for (int i = 0; i < _windows.Count; i++)
        {
            if (string.Equals(_windows[i].Registration.Id, windowId, StringComparison.Ordinal))
            {
                _windows[i].IsOpen = isOpen;
                _persistedWindowOpenStates[windowId] = isOpen;
                RebuildSnapshots();
                return true;
            }
        }

        return false;
    }

    public bool ToggleWindow(string windowId)
    {
        for (int i = 0; i < _windows.Count; i++)
        {
            if (string.Equals(_windows[i].Registration.Id, windowId, StringComparison.Ordinal))
            {
                bool next = !_windows[i].IsOpen;
                _windows[i].IsOpen = next;
                _persistedWindowOpenStates[windowId] = next;
                RebuildSnapshots();
                return true;
            }
        }

        return false;
    }

    public void DrawWindows(EditorPluginContext context, EditorConsoleLog? console = null)
    {
        if (context == null)
        {
            return;
        }

        bool hasImGuiContext = ImGui.GetCurrentContext().Handle != null;
        bool stateChanged = false;

        for (int i = 0; i < _windows.Count; i++)
        {
            WindowSlot slot = _windows[i];
            if (!slot.IsOpen || !slot.Owner.IsActive)
            {
                continue;
            }

            if (hasImGuiContext)
            {
                bool open = slot.IsOpen;
                string winTitle = $"{slot.Registration.Title}###BringPluginWin_{slot.Registration.Id}";
                bool visible = ImGui.Begin(winTitle, ref open);
                try
                {
                    if (visible)
                    {
                        slot.Registration.OnDraw(context);
                    }
                }
                catch (Exception ex)
                {
                    FaultPlugin(slot.Owner, $"Window '{slot.Registration.Id}'", ex, console);
                    stateChanged = true;
                }
                finally
                {
                    ImGui.End();
                }

                if (open != slot.IsOpen)
                {
                    slot.IsOpen = open;
                    _persistedWindowOpenStates[slot.Registration.Id] = open;
                    stateChanged = true;
                }
            }
            else
            {
                try
                {
                    slot.Registration.OnDraw(context);
                }
                catch (Exception ex)
                {
                    FaultPlugin(slot.Owner, $"Window '{slot.Registration.Id}'", ex, console);
                    stateChanged = true;
                }
            }
        }

        if (stateChanged)
        {
            RebuildSnapshots();
        }
    }

    public bool HasMarkerInspector(string? markerKind)
    {
        if (string.IsNullOrWhiteSpace(markerKind))
        {
            return false;
        }

        string trimmed = markerKind.Trim();
        for (int i = 0; i < _markerInspectors.Count; i++)
        {
            MarkerInspectorSlot slot = _markerInspectors[i];
            if (slot.Owner.IsActive &&
                string.Equals(slot.Registration.MarkerKind, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryDrawMarkerInspector(
        EditorMarkerInspectorContext context,
        out bool modified,
        EditorConsoleLog? console = null)
    {
        modified = false;
        if (context == null || string.IsNullOrWhiteSpace(context.Kind))
        {
            return false;
        }

        bool drewAny = false;
        bool faultedAny = false;
        string kind = context.Kind.Trim();

        for (int i = 0; i < _markerInspectors.Count; i++)
        {
            MarkerInspectorSlot slot = _markerInspectors[i];
            if (!slot.Owner.IsActive ||
                !string.Equals(slot.Registration.MarkerKind, kind, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                bool result = slot.Registration.OnDraw(context);
                drewAny = true;
                if (result || context.WasModified)
                {
                    modified = true;
                }
            }
            catch (Exception ex)
            {
                FaultPlugin(slot.Owner, $"MarkerInspector '{kind}'", ex, console);
                faultedAny = true;
            }
        }

        if (faultedAny)
        {
            RebuildSnapshots();
        }

        return drewAny;
    }

    public void DrawSceneGizmos(in EditorViewportContext context, EditorConsoleLog? console = null)
    {
        bool faultedAny = false;
        for (int i = 0; i < _sceneGizmos.Count; i++)
        {
            SceneGizmoSlot slot = _sceneGizmos[i];
            if (!slot.Owner.IsActive)
            {
                continue;
            }

            try
            {
                slot.Registration.OnDraw(context);
            }
            catch (Exception ex)
            {
                FaultPlugin(slot.Owner, $"SceneGizmo '{slot.Registration.Id}'", ex, console);
                faultedAny = true;
            }
        }

        if (faultedAny)
        {
            RebuildSnapshots();
        }
    }

    public bool TryExecuteCommand(string commandId, EditorPluginContext context, EditorConsoleLog? console = null)
    {
        if (string.IsNullOrWhiteSpace(commandId) || context == null)
        {
            return false;
        }

        for (int i = 0; i < _commands.Count; i++)
        {
            CommandSlot slot = _commands[i];
            if (!string.Equals(slot.Registration.Id, commandId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!slot.Owner.IsActive)
            {
                return false;
            }

            try
            {
                slot.Registration.OnExecute(context);
                return true;
            }
            catch (Exception ex)
            {
                FaultPlugin(slot.Owner, $"Command '{commandId}'", ex, console);
                RebuildSnapshots();
                return false;
            }
        }

        return false;
    }

    public bool HasAssetEditor(string? filePathOrExtension)
    {
        return FindAssetEditorSlot(filePathOrExtension) != null;
    }

    public bool TryFindAssetEditor(string? filePathOrExtension, out EditorPluginAssetEditorInfo? info)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(filePathOrExtension);
        if (slot == null)
        {
            info = null;
            return false;
        }

        info = new EditorPluginAssetEditorInfo
        {
            PluginId = slot.Owner.Id,
            Extension = slot.Registration.Extension,
            DisplayName = string.IsNullOrWhiteSpace(slot.Registration.Callbacks.DisplayName)
                ? slot.Registration.Extension
                : slot.Registration.Callbacks.DisplayName,
            IsFaulted = !slot.Owner.IsActive,
        };
        return true;
    }

    public bool TryLoadAssetEditor(
        string extensionOrPath,
        EditorAssetEditorContext context,
        string filePath,
        EditorConsoleLog? console = null)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(extensionOrPath);
        if (slot == null || context == null)
        {
            return false;
        }

        if (slot.Registration.Callbacks.OnLoad == null)
        {
            return true;
        }

        try
        {
            return slot.Registration.Callbacks.OnLoad(context, filePath);
        }
        catch (Exception ex)
        {
            FaultPlugin(slot.Owner, $"AssetEditor.OnLoad '{slot.Registration.Extension}'", ex, console);
            RebuildSnapshots();
            return false;
        }
    }

    public bool TrySaveAssetEditor(
        string extensionOrPath,
        EditorAssetEditorContext context,
        string filePath,
        EditorConsoleLog? console = null)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(extensionOrPath);
        if (slot == null || context == null)
        {
            return false;
        }

        if (slot.Registration.Callbacks.OnSave == null)
        {
            return false;
        }

        try
        {
            return slot.Registration.Callbacks.OnSave(context, filePath);
        }
        catch (Exception ex)
        {
            FaultPlugin(slot.Owner, $"AssetEditor.OnSave '{slot.Registration.Extension}'", ex, console);
            RebuildSnapshots();
            return false;
        }
    }

    public bool TryDrawAssetEditor(
        string extensionOrPath,
        EditorAssetEditorContext context,
        EditorConsoleLog? console = null)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(extensionOrPath);
        if (slot == null || context == null || slot.Registration.Callbacks.OnDraw == null)
        {
            return false;
        }

        try
        {
            slot.Registration.Callbacks.OnDraw(context);
            return true;
        }
        catch (Exception ex)
        {
            FaultPlugin(slot.Owner, $"AssetEditor.OnDraw '{slot.Registration.Extension}'", ex, console);
            RebuildSnapshots();
            return false;
        }
    }

    public bool IsAssetEditorDirty(string extensionOrPath, EditorConsoleLog? console = null)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(extensionOrPath);
        if (slot == null || slot.Registration.Callbacks.IsDirty == null)
        {
            return false;
        }

        try
        {
            return slot.Registration.Callbacks.IsDirty();
        }
        catch (Exception ex)
        {
            FaultPlugin(slot.Owner, $"AssetEditor.IsDirty '{slot.Registration.Extension}'", ex, console);
            RebuildSnapshots();
            return false;
        }
    }

    public byte[]? TryCaptureAssetEditorUndoSnapshot(string extensionOrPath, EditorConsoleLog? console = null)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(extensionOrPath);
        if (slot == null || slot.Registration.Callbacks.CaptureUndoSnapshot == null)
        {
            return null;
        }

        try
        {
            return slot.Registration.Callbacks.CaptureUndoSnapshot();
        }
        catch (Exception ex)
        {
            FaultPlugin(slot.Owner, $"AssetEditor.CaptureUndoSnapshot '{slot.Registration.Extension}'", ex, console);
            RebuildSnapshots();
            return null;
        }
    }

    public bool TryRestoreAssetEditorUndoSnapshot(string extensionOrPath, byte[] snapshot, EditorConsoleLog? console = null)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(extensionOrPath);
        if (slot == null || snapshot == null || slot.Registration.Callbacks.RestoreUndoSnapshot == null)
        {
            return false;
        }

        try
        {
            slot.Registration.Callbacks.RestoreUndoSnapshot(snapshot);
            return true;
        }
        catch (Exception ex)
        {
            FaultPlugin(slot.Owner, $"AssetEditor.RestoreUndoSnapshot '{slot.Registration.Extension}'", ex, console);
            RebuildSnapshots();
            return false;
        }
    }

    public void CloseAssetEditor(string extensionOrPath, EditorConsoleLog? console = null)
    {
        AssetEditorSlot? slot = FindAssetEditorSlot(extensionOrPath);
        if (slot == null || slot.Registration.Callbacks.OnClose == null)
        {
            return;
        }

        try
        {
            slot.Registration.Callbacks.OnClose();
        }
        catch (Exception ex)
        {
            FaultPlugin(slot.Owner, $"AssetEditor.OnClose '{slot.Registration.Extension}'", ex, console);
            RebuildSnapshots();
        }
    }

    public void CollectAssetContextActions(
        string assetRelativePath,
        List<EditorPluginAssetContextActionInfo> destination,
        EditorConsoleLog? console = null)
    {
        if (destination == null)
        {
            return;
        }

        destination.Clear();
        if (string.IsNullOrWhiteSpace(assetRelativePath))
        {
            return;
        }

        bool faultedAny = false;
        for (int i = 0; i < _assetContextActions.Count; i++)
        {
            AssetContextActionSlot slot = _assetContextActions[i];
            if (!slot.Owner.IsActive)
            {
                continue;
            }

            try
            {
                if (slot.Registration.CanApply(assetRelativePath))
                {
                    destination.Add(new EditorPluginAssetContextActionInfo
                    {
                        PluginId = slot.Owner.Id,
                        Id = slot.Registration.Id,
                        Label = slot.Registration.Label,
                        IsFaulted = false,
                    });
                }
            }
            catch (Exception ex)
            {
                FaultPlugin(slot.Owner, $"AssetContextAction.CanApply '{slot.Registration.Id}'", ex, console);
                faultedAny = true;
            }
        }

        if (faultedAny)
        {
            RebuildSnapshots();
        }
    }

    public bool TryExecuteAssetContextAction(
        string actionId,
        EditorPluginContext context,
        string assetRelativePath,
        EditorConsoleLog? console = null)
    {
        if (string.IsNullOrWhiteSpace(actionId) || context == null)
        {
            return false;
        }

        for (int i = 0; i < _assetContextActions.Count; i++)
        {
            AssetContextActionSlot slot = _assetContextActions[i];
            if (!string.Equals(slot.Registration.Id, actionId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!slot.Owner.IsActive)
            {
                return false;
            }

            try
            {
                slot.Registration.OnExecute(context, assetRelativePath ?? string.Empty);
                return true;
            }
            catch (Exception ex)
            {
                FaultPlugin(slot.Owner, $"AssetContextAction '{actionId}'", ex, console);
                RebuildSnapshots();
                return false;
            }
        }

        return false;
    }

    public void GetWatchedPluginOutputDirectories(List<string> destination)
    {
        if (destination == null)
        {
            return;
        }

        destination.Clear();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _assemblySlots.Count; i++)
        {
            string? dir = Path.GetDirectoryName(_assemblySlots[i].SourceAssemblyPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                string fullDir = Path.GetFullPath(dir);
                if (seen.Add(fullDir))
                {
                    destination.Add(fullDir);
                }
            }
        }
    }

    public bool IsLoadedPluginOutputAssemblyPath(string? changedPath)
    {
        if (string.IsNullOrWhiteSpace(changedPath) || _assemblySlots.Count == 0)
        {
            return false;
        }

        string fullChanged;
        try
        {
            fullChanged = Path.GetFullPath(changedPath);
        }
        catch
        {
            return false;
        }

        for (int i = 0; i < _assemblySlots.Count; i++)
        {
            if (string.Equals(_assemblySlots[i].SourceAssemblyPath, fullChanged, s_pathComparison))
            {
                return true;
            }
        }

        return false;
    }

    public bool WillWatchedFileTriggerPluginReload(string? changedPath, string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(changedPath))
        {
            return false;
        }

        string fullChanged;
        try
        {
            fullChanged = Path.GetFullPath(changedPath);
        }
        catch
        {
            return false;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot)
            ? Path.GetFullPath(projectRoot)
            : _loadedProjectRoot;

        string normalizedChanged = fullChanged.Replace('\\', '/');
        if (normalizedChanged.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (fullChanged.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < _assemblySlots.Count; i++)
            {
                if (string.Equals(_assemblySlots[i].SourceAssemblyPath, fullChanged, s_pathComparison))
                {
                    return true;
                }
            }

            if (AutoDiscoverEditorDlls &&
                !string.IsNullOrEmpty(effectiveRoot) &&
                fullChanged.EndsWith(".Editor.dll", StringComparison.OrdinalIgnoreCase))
            {
                string editorDir = Path.GetFullPath(Path.Combine(effectiveRoot, "editor"));
                string? changedDir = Path.GetDirectoryName(fullChanged);
                if (!string.IsNullOrEmpty(changedDir) && string.Equals(changedDir, editorDir, s_pathComparison))
                {
                    return true;
                }
            }
        }

        if (AutoRebuildCsprojOnSourceChange &&
            (fullChanged.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
             fullChanged.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            for (int i = 0; i < _assemblySlots.Count; i++)
            {
                string? projDir = _assemblySlots[i].SourceProjectDir;
                if (!string.IsNullOrEmpty(projDir) && IsPathInsideDirectory(fullChanged, projDir))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryHandleWatchedFileChanged(
        string? changedPath,
        string? projectRoot,
        in BringProjectData projectData,
        bool hasProjectData,
        EditorConsoleLog? console = null)
    {
        if (string.IsNullOrWhiteSpace(changedPath))
        {
            return false;
        }

        string fullChanged;
        try
        {
            fullChanged = Path.GetFullPath(changedPath);
        }
        catch
        {
            return false;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot)
            ? Path.GetFullPath(projectRoot)
            : _loadedProjectRoot;

        // Ignore compiler intermediate obj/ writes
        string normalizedChanged = fullChanged.Replace('\\', '/');
        if (normalizedChanged.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 1. Direct match against any loaded plugin output DLL or editor/*.Editor.dll -> hot-reload immediately
        if (fullChanged.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            bool matchedDll = false;
            for (int i = 0; i < _assemblySlots.Count; i++)
            {
                if (string.Equals(_assemblySlots[i].SourceAssemblyPath, fullChanged, s_pathComparison))
                {
                    matchedDll = true;
                    break;
                }
            }

            if (!matchedDll &&
                AutoDiscoverEditorDlls &&
                !string.IsNullOrEmpty(effectiveRoot) &&
                fullChanged.EndsWith(".Editor.dll", StringComparison.OrdinalIgnoreCase))
            {
                string editorDir = Path.GetFullPath(Path.Combine(effectiveRoot, "editor"));
                string? changedDir = Path.GetDirectoryName(fullChanged);
                if (!string.IsNullOrEmpty(changedDir) && string.Equals(changedDir, editorDir, s_pathComparison))
                {
                    matchedDll = true;
                }
            }

            if (matchedDll)
            {
                console?.Info($"Detected updated plugin assembly '{Path.GetFileName(fullChanged)}'; hot-reloading editor plugins...");
                Reload(effectiveRoot, in projectData, hasProjectData, console, buildCsproj: false);
                return true;
            }
        }

        // 2. Source .cs / .csproj change inside a loaded plugin project directory
        if (fullChanged.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
            fullChanged.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < _assemblySlots.Count; i++)
            {
                string? projDir = _assemblySlots[i].SourceProjectDir;
                if (!string.IsNullOrEmpty(projDir) && IsPathInsideDirectory(fullChanged, projDir))
                {
                    if (AutoRebuildCsprojOnSourceChange)
                    {
                        console?.Info($"Detected plugin source edit '{Path.GetFileName(fullChanged)}'; rebuilding and reloading plugins...");
                        Reload(effectiveRoot, in projectData, hasProjectData, console, buildCsproj: true);
                        return true;
                    }

                    if (!_hasPendingSourceChanges)
                    {
                        _hasPendingSourceChanges = true;
                        console?.Info($"Plugin source '{Path.GetFileName(fullChanged)}' changed. Click Reload Plugins to rebuild.");
                    }

                    return false;
                }
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        bool hasContextsToReclaim = _assemblySlots.Count > 0 || _unloadingContexts.Count > 0;
        UnloadAll(waitForGcCollect: hasContextsToReclaim, maxGcIterations: 3);
    }

    private void LoadConfiguredPluginSpec(
        string projectRoot,
        string spec,
        bool buildCsproj,
        HashSet<string> loadedAssemblyPaths,
        EditorConsoleLog? console)
    {
        if (!TryResolveContainedPluginPath(projectRoot, spec, out string resolvedPath, out string resolveErr))
        {
            RecordLoadFailure(spec, spec, resolveErr, console);
            return;
        }

        if (resolvedPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            LoadCsprojPluginInternal(resolvedPath, spec, buildCsproj, loadedAssemblyPaths, console);
        }
        else if (resolvedPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            LoadPluginFromAssemblyPathInternal(
                dllPath: resolvedPath,
                sourceSpec: spec,
                sourceProjectDir: Path.GetDirectoryName(resolvedPath),
                loadedAssemblyPaths: loadedAssemblyPaths,
                console: console);
        }
        else
        {
            RecordLoadFailure(spec, resolvedPath, $"Unsupported editor plugin entry '{spec}' (expected .csproj or .dll).", console);
        }
    }

    private static bool IsPathInsideDirectory(string candidateFullPath, string directoryPath)
    {
        string normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        string dirPrefix = Path.EndsInDirectorySeparator(normalizedDir)
            ? normalizedDir
            : normalizedDir + Path.DirectorySeparatorChar;
        return candidateFullPath.Length > dirPrefix.Length &&
            candidateFullPath.StartsWith(dirPrefix, s_pathComparison);
    }

    private static string ResolveCanonicalDirectoryPath(string fullDir)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullDir));
        try
        {
            if (Directory.Exists(normalized))
            {
                FileSystemInfo? target = Directory.ResolveLinkTarget(normalized, returnFinalTarget: true);
                if (target != null && !string.IsNullOrEmpty(target.FullName))
                {
                    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName));
                }
            }
        }
        catch
        {
        }

        return normalized;
    }

    private static bool TryResolveContainedPluginPath(
        string projectRoot,
        string spec,
        out string resolvedPath,
        out string error)
    {
        resolvedPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(spec))
        {
            error = $"Could not resolve plugin path '{spec}'.";
            return false;
        }

        string trimmed = spec.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            error = $"Rejected editor plugin path '{spec}': contains null character.";
            return false;
        }

        // Reject absolute, rooted, UNC, or drive-qualified specs outright.
        if (Path.IsPathRooted(trimmed) ||
            trimmed.StartsWith("/", StringComparison.Ordinal) ||
            trimmed.StartsWith("\\", StringComparison.Ordinal) ||
            (trimmed.Length >= 2 && trimmed[1] == ':'))
        {
            error = $"Rejected editor plugin path '{spec}': plugin paths must be relative to the project root.";
            return false;
        }

        string osRelative = !OperatingSystem.IsWindows() && trimmed.IndexOf('\\') >= 0
            ? trimmed.Replace('\\', '/')
            : trimmed;

        string fullProjectRoot;
        string canonicalRoot;
        string candidateFull;
        try
        {
            fullProjectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
            canonicalRoot = ResolveCanonicalDirectoryPath(fullProjectRoot);
            candidateFull = Path.GetFullPath(Path.Combine(fullProjectRoot, osRelative));
        }
        catch (Exception ex)
        {
            error = $"Could not resolve plugin path '{spec}': {ex.Message}";
            return false;
        }

        if (!IsPathInsideDirectory(candidateFull, fullProjectRoot))
        {
            error = $"Rejected editor plugin path '{spec}': resolved path escapes the project root.";
            return false;
        }

        // Verify neither the target file nor any existing ancestor directory inside the project is a symlink escaping the root.
        try
        {
            if (File.Exists(candidateFull))
            {
                FileSystemInfo? fileTarget = File.ResolveLinkTarget(candidateFull, returnFinalTarget: true);
                if (fileTarget != null && !string.IsNullOrEmpty(fileTarget.FullName))
                {
                    string targetFull = Path.GetFullPath(fileTarget.FullName);
                    if (!IsPathInsideDirectory(targetFull, canonicalRoot) &&
                        !IsPathInsideDirectory(targetFull, fullProjectRoot))
                    {
                        error = $"Rejected editor plugin path '{spec}': symlink target escapes the project root.";
                        return false;
                    }
                }
            }

            string? curDir = Path.GetDirectoryName(candidateFull);
            while (!string.IsNullOrEmpty(curDir) &&
                   IsPathInsideDirectory(curDir, fullProjectRoot))
            {
                if (Directory.Exists(curDir))
                {
                    FileSystemInfo? dirTarget = Directory.ResolveLinkTarget(curDir, returnFinalTarget: true);
                    if (dirTarget != null && !string.IsNullOrEmpty(dirTarget.FullName))
                    {
                        string targetDirFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dirTarget.FullName));
                        bool insideCanonical = string.Equals(targetDirFull, canonicalRoot, s_pathComparison) ||
                            IsPathInsideDirectory(targetDirFull, canonicalRoot);
                        bool insideLogical = string.Equals(targetDirFull, fullProjectRoot, s_pathComparison) ||
                            IsPathInsideDirectory(targetDirFull, fullProjectRoot);
                        if (!insideCanonical && !insideLogical)
                        {
                            error = $"Rejected editor plugin path '{spec}': directory symlink escapes the project root.";
                            return false;
                        }
                    }
                }

                string? parent = Path.GetDirectoryName(curDir);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, curDir, s_pathComparison))
                {
                    break;
                }

                curDir = parent;
            }
        }
        catch (Exception ex)
        {
            error = $"Rejected editor plugin path '{spec}': failed symlink containment check ({ex.Message}).";
            return false;
        }

        resolvedPath = candidateFull;
        return true;
    }

    private bool LoadCsprojPluginInternal(
        string csprojPath,
        string sourceSpec,
        bool buildProject,
        HashSet<string> loadedAssemblyPaths,
        EditorConsoleLog? console)
    {
        if (!File.Exists(csprojPath))
        {
            RecordLoadFailure(sourceSpec, csprojPath, $"Editor plugin project not found: '{csprojPath}'.", console);
            return false;
        }

        string assemblyName = ReadAssemblyNameFromCsproj(csprojPath);
        if (buildProject)
        {
            if (!TryBuildCsproj(csprojPath, console, out string buildErr))
            {
                RecordLoadFailure(sourceSpec, csprojPath, buildErr, console);
                return false;
            }
        }

        if (!TryLocateBuiltAssembly(csprojPath, assemblyName, out string builtDll))
        {
            string msg = $"Could not locate built assembly '{assemblyName}.dll' for plugin project '{csprojPath}'.";
            RecordLoadFailure(sourceSpec, csprojPath, msg, console);
            return false;
        }

        return LoadPluginFromAssemblyPathInternal(
            dllPath: builtDll,
            sourceSpec: sourceSpec,
            sourceProjectDir: Path.GetDirectoryName(csprojPath),
            loadedAssemblyPaths: loadedAssemblyPaths,
            console: console);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool LoadPluginFromAssemblyPathInternal(
        string dllPath,
        string sourceSpec,
        string? sourceProjectDir,
        HashSet<string> loadedAssemblyPaths,
        EditorConsoleLog? console)
    {
        if (!File.Exists(dllPath))
        {
            RecordLoadFailure(sourceSpec, dllPath, $"Editor plugin assembly not found: '{dllPath}'.", console);
            return false;
        }

        string fullDll = Path.GetFullPath(dllPath);
        if (!loadedAssemblyPaths.Add(fullDll))
        {
            return true;
        }

        string shadowDir;
        string shadowDll;
        try
        {
            shadowDir = CreateShadowCopyDirectory(fullDll, out shadowDll);
        }
        catch (Exception ex)
        {
            RecordLoadFailure(sourceSpec, fullDll, $"Failed shadow-copying plugin '{fullDll}': {ex.Message}", console);
            return false;
        }

        string alcName = $"BringEditorPlugin_{Path.GetFileNameWithoutExtension(fullDll)}_{Guid.NewGuid():N}";
        PluginAssemblyLoadContext? alc = new PluginAssemblyLoadContext(alcName, shadowDll, shadowDir);
        bool keepAlc = false;

        int pluginsBefore = _plugins.Count;
        int windowsBefore = _windows.Count;
        int markerInspectorsBefore = _markerInspectors.Count;
        int assetEditorsBefore = _assetEditors.Count;
        int sceneGizmosBefore = _sceneGizmos.Count;
        int commandsBefore = _commands.Count;
        int assetContextActionsBefore = _assetContextActions.Count;

        try
        {
            Assembly assembly = alc.LoadFromAssemblyPath(shadowDll);
            BringEditorPluginAttribute[] attrs = GetPluginAttributes(assembly);
            if (attrs.Length == 0)
            {
                RecordLoadFailure(
                    sourceSpec,
                    fullDll,
                    $"Plugin assembly '{Path.GetFileName(fullDll)}' declares no [assembly: BringEditorPlugin(typeof(...))] attribute.",
                    console);
                return false;
            }

            int registeredPluginCount = 0;
            bool allEntriesSucceeded = true;
            for (int i = 0; i < attrs.Length; i++)
            {
                BringEditorPluginAttribute attr = attrs[i];
                if (RegisterSinglePluginEntry(attr, sourceSpec, fullDll, shadowDll, console))
                {
                    registeredPluginCount++;
                }
                else
                {
                    allEntriesSucceeded = false;
                }
            }

            if (allEntriesSucceeded && registeredPluginCount == attrs.Length && registeredPluginCount > 0)
            {
                _assemblySlots.Add(new LoadedAssemblySlot(
                    sourceSpec,
                    fullDll,
                    sourceProjectDir,
                    shadowDir,
                    shadowDll,
                    alc));
                keepAlc = true;
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            RecordLoadFailure(sourceSpec, fullDll, $"Failed loading plugin assembly '{Path.GetFileName(fullDll)}': {ex.Message}", console);
            return false;
        }
        finally
        {
            if (!keepAlc)
            {
                RollbackRegistrationsForFailedAssembly(
                    pluginsBefore,
                    windowsBefore,
                    markerInspectorsBefore,
                    assetEditorsBefore,
                    sceneGizmosBefore,
                    commandsBefore,
                    assetContextActionsBefore,
                    console);

                _unloadingContexts.Add(new WeakReference(alc));
                _shadowDirsPendingCleanup.Add(shadowDir);
                alc.Unload();
                alc = null;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RollbackRegistrationsForFailedAssembly(
        int pluginsBefore,
        int windowsBefore,
        int markerInspectorsBefore,
        int assetEditorsBefore,
        int sceneGizmosBefore,
        int commandsBefore,
        int assetContextActionsBefore,
        EditorConsoleLog? console)
    {
        if (_windows.Count > windowsBefore)
        {
            _windows.RemoveRange(windowsBefore, _windows.Count - windowsBefore);
        }

        if (_markerInspectors.Count > markerInspectorsBefore)
        {
            _markerInspectors.RemoveRange(markerInspectorsBefore, _markerInspectors.Count - markerInspectorsBefore);
        }

        if (_assetEditors.Count > assetEditorsBefore)
        {
            _assetEditors.RemoveRange(assetEditorsBefore, _assetEditors.Count - assetEditorsBefore);
        }

        if (_sceneGizmos.Count > sceneGizmosBefore)
        {
            _sceneGizmos.RemoveRange(sceneGizmosBefore, _sceneGizmos.Count - sceneGizmosBefore);
        }

        if (_commands.Count > commandsBefore)
        {
            _commands.RemoveRange(commandsBefore, _commands.Count - commandsBefore);
        }

        if (_assetContextActions.Count > assetContextActionsBefore)
        {
            _assetContextActions.RemoveRange(assetContextActionsBefore, _assetContextActions.Count - assetContextActionsBefore);
        }

        for (int i = _plugins.Count - 1; i >= pluginsBefore; i--)
        {
            PluginRecord rec = _plugins[i];
            if (rec.UnregisterCallback != null)
            {
                try
                {
                    rec.UnregisterCallback();
                }
                catch (Exception ex)
                {
                    console?.Warn($"Plugin '{rec.DisplayName}' threw in Unregister() during rollback: {ex.Message}");
                }

                rec.UnregisterCallback = null;
            }

            if (rec.Status != EditorPluginStatus.LoadFailed)
            {
                _plugins.RemoveAt(i);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BringEditorPluginAttribute[] GetPluginAttributes(Assembly assembly)
    {
        var list = new List<BringEditorPluginAttribute>();
        foreach (BringEditorPluginAttribute attr in assembly.GetCustomAttributes<BringEditorPluginAttribute>())
        {
            list.Add(attr);
        }

        return list.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool RegisterSinglePluginEntry(
        BringEditorPluginAttribute attr,
        string sourceSpec,
        string fullDll,
        string shadowDll,
        EditorConsoleLog? console)
    {
        Type? entryType = attr.EntryType;
        if (entryType == null || entryType.ContainsGenericParameters)
        {
            string badId = entryType?.FullName ?? entryType?.Name ?? Path.GetFileNameWithoutExtension(fullDll);
            RecordLoadFailure(
                sourceSpec,
                fullDll,
                $"Plugin entry type '{badId}' must be a non-generic concrete type.",
                console,
                badId,
                badId);
            return false;
        }

        string pluginId = entryType.FullName ?? entryType.Name;
        string displayName = !string.IsNullOrWhiteSpace(attr.DisplayName) ? attr.DisplayName.Trim() : entryType.Name;
        string version = !string.IsNullOrWhiteSpace(attr.Version) ? attr.Version.Trim() : "1.0.0";
        string author = !string.IsNullOrWhiteSpace(attr.Author) ? attr.Author.Trim() : string.Empty;

        MethodInfo? registerMethod = entryType.GetMethod(
            "Register",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: new[] { typeof(EditorPluginRegistry) },
            modifiers: null);

        if (registerMethod == null ||
            registerMethod.ReturnType != typeof(void) ||
            registerMethod.ContainsGenericParameters)
        {
            RecordLoadFailure(
                sourceSpec,
                fullDll,
                $"Plugin entry type '{pluginId}' must define 'public static void Register(EditorPluginRegistry registry)'.",
                console,
                pluginId,
                displayName);
            return false;
        }

        MethodInfo? unregisterMethod = entryType.GetMethod(
            "Unregister",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);
        Action? unregisterCallback = null;
        if (unregisterMethod != null)
        {
            if (unregisterMethod.ReturnType != typeof(void) || unregisterMethod.ContainsGenericParameters)
            {
                RecordLoadFailure(
                    sourceSpec,
                    fullDll,
                    $"Plugin entry type '{pluginId}' defines invalid 'Unregister()' (must be non-generic 'public static void Unregister()').",
                    console,
                    pluginId,
                    displayName);
                return false;
            }

            try
            {
                unregisterCallback = (Action)Delegate.CreateDelegate(typeof(Action), unregisterMethod);
            }
            catch (Exception ex)
            {
                RecordLoadFailure(
                    sourceSpec,
                    fullDll,
                    $"Plugin entry type '{pluginId}' failed binding 'Unregister()': {ex.Message}",
                    console,
                    pluginId,
                    displayName);
                return false;
            }
        }

        var registry = new EditorPluginRegistry(pluginId);
        try
        {
            registerMethod.Invoke(null, new object[] { registry });
        }
        catch (TargetInvocationException tie)
        {
            Exception inner = tie.InnerException ?? tie;
            RecordLoadFailure(
                sourceSpec,
                fullDll,
                $"Plugin '{displayName}' threw in Register(): {inner.Message}",
                console,
                pluginId,
                displayName);
            return false;
        }
        catch (Exception ex)
        {
            RecordLoadFailure(
                sourceSpec,
                fullDll,
                $"Plugin '{displayName}' failed in Register(): {ex.Message}",
                console,
                pluginId,
                displayName);
            return false;
        }

        var record = new PluginRecord
        {
            Id = pluginId,
            DisplayName = displayName,
            Version = version,
            Author = author,
            SourceSpec = sourceSpec,
            AssemblyPath = fullDll,
            ShadowAssemblyPath = shadowDll,
            Status = EditorPluginStatus.Loaded,
            LastError = string.Empty,
            UnregisterCallback = unregisterCallback,
            WindowCount = registry.Windows.Count,
            MarkerInspectorCount = registry.MarkerInspectors.Count,
            AssetEditorCount = registry.AssetEditors.Count,
            SceneGizmoCount = registry.SceneGizmos.Count,
            CommandCount = registry.Commands.Count,
            AssetContextActionCount = registry.AssetContextActions.Count,
        };
        _plugins.Add(record);

        for (int i = 0; i < registry.Windows.Count; i++)
        {
            EditorPluginWindowRegistration win = registry.Windows[i];
            bool isOpen = _persistedWindowOpenStates.TryGetValue(win.Id, out bool savedOpen)
                ? savedOpen
                : win.DefaultOpen;
            _windows.Add(new WindowSlot(record, win, isOpen));
        }

        for (int i = 0; i < registry.MarkerInspectors.Count; i++)
        {
            _markerInspectors.Add(new MarkerInspectorSlot(record, registry.MarkerInspectors[i]));
        }

        for (int i = 0; i < registry.AssetEditors.Count; i++)
        {
            _assetEditors.Add(new AssetEditorSlot(record, registry.AssetEditors[i]));
        }

        for (int i = 0; i < registry.SceneGizmos.Count; i++)
        {
            _sceneGizmos.Add(new SceneGizmoSlot(record, registry.SceneGizmos[i]));
        }

        for (int i = 0; i < registry.Commands.Count; i++)
        {
            _commands.Add(new CommandSlot(record, registry.Commands[i]));
        }

        for (int i = 0; i < registry.AssetContextActions.Count; i++)
        {
            _assetContextActions.Add(new AssetContextActionSlot(record, registry.AssetContextActions[i]));
        }

        console?.Info(
            $"Loaded editor plugin '{displayName}' v{version} " +
            $"({record.WindowCount} win, {record.MarkerInspectorCount} marker, {record.AssetEditorCount} asset, " +
            $"{record.SceneGizmoCount} gizmo, {record.CommandCount} cmd, {record.AssetContextActionCount} ctx).");
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void UnloadAllCore(EditorConsoleLog? console)
    {
        for (int i = 0; i < _plugins.Count; i++)
        {
            PluginRecord rec = _plugins[i];
            if (rec.IsActive && rec.UnregisterCallback != null)
            {
                try
                {
                    rec.UnregisterCallback();
                }
                catch (Exception ex)
                {
                    console?.Warn($"Plugin '{rec.DisplayName}' threw in Unregister(): {ex.Message}");
                }
            }

            rec.UnregisterCallback = null;
            rec.Status = EditorPluginStatus.Unloaded;
        }

        _windows.Clear();
        _markerInspectors.Clear();
        _assetEditors.Clear();
        _sceneGizmos.Clear();
        _commands.Clear();
        _assetContextActions.Clear();
        _plugins.Clear();

        for (int i = 0; i < _assemblySlots.Count; i++)
        {
            LoadedAssemblySlot slot = _assemblySlots[i];
            if (slot.LoadContext != null)
            {
                _unloadingContexts.Add(new WeakReference(slot.LoadContext));
                slot.LoadContext.Unload();
                slot.LoadContext = null;
            }

            if (!string.IsNullOrEmpty(slot.ShadowDir))
            {
                _shadowDirsPendingCleanup.Add(slot.ShadowDir);
            }
        }

        _assemblySlots.Clear();
        _revision++;
    }

    private AssetEditorSlot? FindAssetEditorSlot(string? filePathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(filePathOrExtension) || _assetEditors.Count == 0)
        {
            return null;
        }

        string trimmed = filePathOrExtension.Trim();
        AssetEditorSlot? best = null;
        int bestLen = -1;

        for (int i = 0; i < _assetEditors.Count; i++)
        {
            AssetEditorSlot slot = _assetEditors[i];
            if (!slot.Owner.IsActive)
            {
                continue;
            }

            string ext = slot.Registration.Extension;
            if (ext.Length > bestLen && trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                best = slot;
                bestLen = ext.Length;
            }
        }

        return best;
    }

    private void FaultPlugin(PluginRecord record, string operation, Exception ex, EditorConsoleLog? console)
    {
        record.Status = EditorPluginStatus.Faulted;
        record.LastError = $"{operation}: {ex.Message}";
        console?.Error(
            $"Plugin '{record.DisplayName}' threw in {operation} and was disabled: {ex.Message}. " +
            "Fix the plugin and click Reload Plugins.");
    }

    private void RecordLoadFailure(
        string sourceSpec,
        string assemblyPath,
        string error,
        EditorConsoleLog? console,
        string? pluginId = null,
        string? displayName = null)
    {
        string fallbackName = Path.GetFileNameWithoutExtension(assemblyPath);
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            fallbackName = sourceSpec;
        }

        _plugins.Add(new PluginRecord
        {
            Id = !string.IsNullOrWhiteSpace(pluginId) ? pluginId : fallbackName,
            DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : fallbackName,
            SourceSpec = sourceSpec,
            AssemblyPath = assemblyPath,
            Status = EditorPluginStatus.LoadFailed,
            LastError = error,
        });
        console?.Error(error);
    }

    private void RebuildSnapshots()
    {
        if (_plugins.Count == 0)
        {
            _pluginSnapshots = Array.Empty<EditorPluginInfo>();
        }
        else
        {
            var arr = new EditorPluginInfo[_plugins.Count];
            for (int i = 0; i < _plugins.Count; i++)
            {
                PluginRecord r = _plugins[i];
                arr[i] = new EditorPluginInfo
                {
                    Id = r.Id,
                    DisplayName = r.DisplayName,
                    Version = r.Version,
                    Author = r.Author,
                    SourceSpec = r.SourceSpec,
                    AssemblyPath = r.AssemblyPath,
                    ShadowAssemblyPath = r.ShadowAssemblyPath,
                    Status = r.Status,
                    LastError = r.LastError,
                    WindowCount = r.WindowCount,
                    MarkerInspectorCount = r.MarkerInspectorCount,
                    AssetEditorCount = r.AssetEditorCount,
                    SceneGizmoCount = r.SceneGizmoCount,
                    CommandCount = r.CommandCount,
                    AssetContextActionCount = r.AssetContextActionCount,
                };
            }

            _pluginSnapshots = arr;
        }

        if (_windows.Count == 0)
        {
            _windowSnapshots = Array.Empty<EditorPluginWindowInfo>();
        }
        else
        {
            var arr = new EditorPluginWindowInfo[_windows.Count];
            for (int i = 0; i < _windows.Count; i++)
            {
                WindowSlot w = _windows[i];
                arr[i] = new EditorPluginWindowInfo
                {
                    PluginId = w.Owner.Id,
                    Id = w.Registration.Id,
                    Title = w.Registration.Title,
                    MenuPath = w.Registration.MenuPath,
                    DefaultOpen = w.Registration.DefaultOpen,
                    IsOpen = w.IsOpen,
                    IsFaulted = !w.Owner.IsActive,
                };
            }

            _windowSnapshots = arr;
        }

        if (_commands.Count == 0)
        {
            _commandSnapshots = Array.Empty<EditorPluginCommandInfo>();
        }
        else
        {
            var arr = new EditorPluginCommandInfo[_commands.Count];
            for (int i = 0; i < _commands.Count; i++)
            {
                CommandSlot c = _commands[i];
                arr[i] = new EditorPluginCommandInfo
                {
                    PluginId = c.Owner.Id,
                    Id = c.Registration.Id,
                    Category = c.Registration.Category,
                    Label = c.Registration.Label,
                    ShortcutHint = c.Registration.ShortcutHint,
                    IsFaulted = !c.Owner.IsActive,
                };
            }

            _commandSnapshots = arr;
        }

        if (_assetEditors.Count == 0)
        {
            _assetEditorSnapshots = Array.Empty<EditorPluginAssetEditorInfo>();
        }
        else
        {
            var arr = new EditorPluginAssetEditorInfo[_assetEditors.Count];
            for (int i = 0; i < _assetEditors.Count; i++)
            {
                AssetEditorSlot a = _assetEditors[i];
                arr[i] = new EditorPluginAssetEditorInfo
                {
                    PluginId = a.Owner.Id,
                    Extension = a.Registration.Extension,
                    DisplayName = string.IsNullOrWhiteSpace(a.Registration.Callbacks.DisplayName)
                        ? a.Registration.Extension
                        : a.Registration.Callbacks.DisplayName,
                    IsFaulted = !a.Owner.IsActive,
                };
            }

            _assetEditorSnapshots = arr;
        }

        if (_assetContextActions.Count == 0)
        {
            _assetContextActionSnapshots = Array.Empty<EditorPluginAssetContextActionInfo>();
        }
        else
        {
            var arr = new EditorPluginAssetContextActionInfo[_assetContextActions.Count];
            for (int i = 0; i < _assetContextActions.Count; i++)
            {
                AssetContextActionSlot a = _assetContextActions[i];
                arr[i] = new EditorPluginAssetContextActionInfo
                {
                    PluginId = a.Owner.Id,
                    Id = a.Registration.Id,
                    Label = a.Registration.Label,
                    IsFaulted = !a.Owner.IsActive,
                };
            }

            _assetContextActionSnapshots = arr;
        }
    }

    private void PruneDeadUnloadingReferences()
    {
        for (int i = _unloadingContexts.Count - 1; i >= 0; i--)
        {
            if (!_unloadingContexts[i].IsAlive)
            {
                _unloadingContexts.RemoveAt(i);
            }
        }
    }

    private void TryCleanupShadowDirectories()
    {
        for (int i = _shadowDirsPendingCleanup.Count - 1; i >= 0; i--)
        {
            string dir = _shadowDirsPendingCleanup[i];
            if (!Directory.Exists(dir))
            {
                _shadowDirsPendingCleanup.RemoveAt(i);
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                _shadowDirsPendingCleanup.RemoveAt(i);
            }
            catch
            {
                // Still mapped until GC finishes collecting the ALC; retry on next unload/dispose.
            }
        }
    }

    private static void PruneStaleShadowRootDirectories(string shadowRoot)
    {
        if (s_prunedStaleShadowDirs)
        {
            return;
        }

        s_prunedStaleShadowDirs = true;
        if (!Directory.Exists(shadowRoot))
        {
            return;
        }

        try
        {
            DateTime cutoffUtc = DateTime.UtcNow.AddHours(-1);
            string[] dirs = Directory.GetDirectories(shadowRoot);
            for (int i = 0; i < dirs.Length; i++)
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dirs[i]) < cutoffUtc)
                    {
                        Directory.Delete(dirs[i], recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static string CreateShadowCopyDirectory(string sourceDllPath, out string shadowDllPath)
    {
        string stem = SanitizeFileNameSegment(Path.GetFileNameWithoutExtension(sourceDllPath));
        string shadowRoot = Path.Combine(Path.GetTempPath(), "BringEditorPlugins");
        PruneStaleShadowRootDirectories(shadowRoot);
        string shadowDir = Path.Combine(shadowRoot, $"{stem}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(shadowDir);

        string dllFileName = Path.GetFileName(sourceDllPath);
        shadowDllPath = Path.Combine(shadowDir, dllFileName);
        File.Copy(sourceDllPath, shadowDllPath, overwrite: true);

        string? sourceDir = Path.GetDirectoryName(sourceDllPath);
        if (!string.IsNullOrEmpty(sourceDir) && Directory.Exists(sourceDir))
        {
            string pdbSource = Path.ChangeExtension(sourceDllPath, ".pdb");
            if (File.Exists(pdbSource))
            {
                File.Copy(pdbSource, Path.ChangeExtension(shadowDllPath, ".pdb"), overwrite: true);
            }

            string depsSource = Path.ChangeExtension(sourceDllPath, ".deps.json");
            if (File.Exists(depsSource))
            {
                File.Copy(depsSource, Path.ChangeExtension(shadowDllPath, ".deps.json"), overwrite: true);
            }

            // Copy plugin-local dependency DLLs/PDBs while skipping shared host assemblies
            string[] siblingFiles = Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly);
            for (int i = 0; i < siblingFiles.Length; i++)
            {
                string src = siblingFiles[i];
                string fileName = Path.GetFileName(src);
                if (string.Equals(fileName, dllFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ShouldSkipShadowCopyFile(fileName))
                {
                    continue;
                }

                string dst = Path.Combine(shadowDir, fileName);
                if (!File.Exists(dst))
                {
                    File.Copy(src, dst, overwrite: true);
                }
            }
        }

        return shadowDir;
    }

    public static bool ShouldSkipShadowCopyFile(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        return s_sharedHostAssemblies.Contains(stem) || s_shadowSkipExactStems.Contains(stem);
    }

    private static string ReadAssemblyNameFromCsproj(string csprojPath)
    {
        string fallback = Path.GetFileNameWithoutExtension(csprojPath);
        try
        {
            XDocument doc = XDocument.Load(csprojPath);
            if (doc.Root != null)
            {
                foreach (XElement elem in doc.Root.Descendants())
                {
                    if (string.Equals(elem.Name.LocalName, "AssemblyName", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = elem.Value.Trim();
                        if (val.Length > 0 && !val.Contains("$(", StringComparison.Ordinal))
                        {
                            return val;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return fallback;
    }

    private static bool TryBuildCsproj(string csprojPath, EditorConsoleLog? console, out string error)
    {
        error = string.Empty;
        string name = Path.GetFileName(csprojPath);
        console?.Info($"Building editor plugin '{name}' (Debug)...");

        try
        {
            string fullCsproj = Path.GetFullPath(csprojPath);
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = Path.GetDirectoryName(fullCsproj) ?? Directory.GetCurrentDirectory(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(fullCsproj);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Debug");
            psi.ArgumentList.Add("--nologo");

            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                error = $"Failed to launch 'dotnet build' for plugin '{name}'.";
                return false;
            }

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(DefaultBuildTimeoutMs))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                error = $"Timed out building editor plugin '{name}' after {DefaultBuildTimeoutMs / 1000}s.";
                return false;
            }

            Task.WaitAll(stdoutTask, stderrTask);
            string stdout = stdoutTask.Result;
            string stderr = stderrTask.Result;

            if (proc.ExitCode != 0)
            {
                string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
                if (detail.Length > 800)
                {
                    detail = detail.Substring(0, 800) + "...";
                }

                error = $"Failed to build editor plugin '{name}' (exit {proc.ExitCode}): {detail}";
                return false;
            }

            console?.Info($"Built editor plugin '{name}' successfully.");
            return true;
        }
        catch (Exception ex)
        {
            error = $"Error running 'dotnet build' for plugin '{name}': {ex.Message}";
            return false;
        }
    }

    private static bool TryLocateBuiltAssembly(string csprojPath, string assemblyName, out string dllPath)
    {
        dllPath = string.Empty;
        string? projDir = Path.GetDirectoryName(csprojPath);
        if (string.IsNullOrEmpty(projDir))
        {
            return false;
        }

        string fileName = assemblyName + ".dll";
        string preferredDebug = Path.Combine(projDir, "bin", "Debug", "net10.0", fileName);
        if (File.Exists(preferredDebug))
        {
            dllPath = Path.GetFullPath(preferredDebug);
            return true;
        }

        string preferredRelease = Path.Combine(projDir, "bin", "Release", "net10.0", fileName);
        if (File.Exists(preferredRelease))
        {
            dllPath = Path.GetFullPath(preferredRelease);
            return true;
        }

        string binDir = Path.Combine(projDir, "bin");
        if (!Directory.Exists(binDir))
        {
            return false;
        }

        try
        {
            string[] candidates = Directory.GetFiles(binDir, fileName, SearchOption.AllDirectories);
            string? newest = null;
            DateTime newestTime = DateTime.MinValue;
            for (int i = 0; i < candidates.Length; i++)
            {
                DateTime writeUtc = File.GetLastWriteTimeUtc(candidates[i]);
                if (newest == null || writeUtc > newestTime)
                {
                    newest = candidates[i];
                    newestTime = writeUtc;
                }
            }

            if (newest != null)
            {
                dllPath = Path.GetFullPath(newest);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static string SanitizeFileNameSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "plugin";
        }

        char[] chars = new char[raw.Length];
        int written = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
            {
                chars[written++] = c;
            }
            else
            {
                chars[written++] = '_';
            }
        }

        return written == 0 ? "plugin" : new string(chars, 0, written);
    }
}
