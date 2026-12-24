using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using BringEditor.Core;
using BringEditor.ImGuiBackend;
using BringEditor.UI;
using BringEditor.Workspaces;
using BringEngine;
using BringEngine.Assets;
using BringEngine.Assets.Compression;
using BringEngine.Assets.Data;
using BringEngine.Assets.Gltf;
using BringEngine.Assets.Packing;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Storage;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;
using SDL3;
using StbImageWriteSharp;

namespace BringEditor;

public enum EditorWorkspaceKind : byte
{
    VfxLook = 0,
    Level = 1,
    Ui = 2,
}

public enum EditorVerifyShotKind : byte
{
    Default = 0,
    Inspector = 1,
    Preferences = 2,
    Palette = 3,
    OverlaysMenu = 4,
    HierarchyCollapsed = 5,
    HierarchyHidden = 6,
}

public sealed class EditorLaunchOptions
{
    public const int DefaultVerifyWidth = 1280;
    public const int DefaultVerifyHeight = 720;
    public const int MinVerifyWidth = 640;
    public const int MaxVerifyWidth = 3840;
    public const int MinVerifyHeight = 480;
    public const int MaxVerifyHeight = 2160;
    public const string DefaultVerifyOutName = "editor_verify.png";

    public string ProjectDir = Directory.GetCurrentDirectory();
    public string? ProjectName;
    public string? ProjectFilePath;
    public bool HasProjectData;
    public BringProjectData ProjectData;
    public string? OpenFile;
    public readonly List<string> AdditiveScenes = new();
    public EditorWorkspaceKind InitialWorkspace = EditorWorkspaceKind.Level;
    public bool ExplicitWorkspace;
    public bool ExplicitProjectOrFile;
    public string? GameExePath;
    public bool ExplicitGameExe;
    public bool Headless;
    public bool VerifyRender;
    public string? VerifyOutDir;
    public int VerifyWidth = DefaultVerifyWidth;
    public int VerifyHeight = DefaultVerifyHeight;
    public string VerifyOutName = DefaultVerifyOutName;
    public bool HasThemeOverride;
    public EditorThemePreset ThemeOverride = EditorThemePreset.Unity7Graphite;
    public bool HasLayoutOverride;
    public EditorLayoutPreset LayoutOverride = EditorLayoutPreset.Default;
    public bool HasUiScaleOverride;
    public float UiScaleOverride = EditorPreferencesData.DefaultUiScale;
    public bool HasDensityOverride;
    public EditorDensityPreset DensityOverride = EditorDensityPreset.Default;
    public EditorVerifyShotKind VerifyShot = EditorVerifyShotKind.Default;
    public bool ShowHelp;
}

/// <summary>
/// Main Bring Editor Studio application hosting the 3 visual workspaces (VFX &amp; Look-Dev, Level Placement, UI Layout),
/// ImGui DockSpace shell, SDL3_gpu offscreen Bring Engine viewport rendering, hot-reload watcher, and headless/GPU verifiers.
/// </summary>
public sealed unsafe class EditorApp
{
    private readonly EditorLaunchOptions _options;
    private readonly EditorConsoleLog _console = new();
    private readonly AssetBrowserPanel _assetBrowser = new();
    private readonly PreviewStageAssets _stageAssets = new();
    private readonly VfxLookWorkspace _vfxWorkspace = new();
    private readonly LevelWorkspace _levelWorkspace = new();
    private readonly UiWorkspace _uiWorkspace = new();
    private readonly ImGuiSdl3GpuRenderer _imguiRenderer = new();
    private readonly EditorPlayController _playController = new();
    private readonly EditorPackController _packController = new();
    private readonly EditorThumbnailCache _thumbnailCache = new();
    private readonly SpriteSliceEditor _spriteSliceEditor = new();

    private static readonly string[] s_trackedPanelTitles =
    {
        EditorPanels.Hierarchy,
        EditorPanels.Viewport,
        EditorPanels.Inspector,
        EditorPanels.AssetBrowser,
        EditorPanels.Console,
        EditorPanels.Preferences,
    };

    private EditorWorkspaceKind _activeWorkspace;
    private string _projectRoot = string.Empty;
    private bool _quitRequested;

    // Unity 7 shell, layout, command palette, preferences & selection history state
    private EditorLayoutState _layoutState = EditorLayoutState.CreateDefault();
    private EditorCommandPaletteState _commandPaletteState = EditorCommandPaletteState.CreateDefault();
    private EditorPreferencesWindowState _preferencesWindowState = EditorPreferencesWindowState.CreateDefault();
    private EditorSelectionHistory _selectionHistory = EditorSelectionHistory.Create();
    private readonly List<CommandPaletteItem> _commandPaletteItems = new(160);
    private readonly List<LevelHierarchySearchItem> _levelSearchScratch = new(64);
    private readonly List<UiHierarchySearchItem> _uiSearchScratch = new(64);
    private readonly List<SearchableAssetInfo> _assetSearchScratch = new(128);
    private bool _hasLastSelectionEntry;
    private EditorSelectionHistoryEntry _lastSelectionEntry;
    private bool _suppressSelectionHistoryRecord;
    private Vector2 _lastDockPos;
    private Vector2 _lastDockSize;
    private uint _lastDockSpaceId;
    private bool _focusConsoleNextFrame;
    private bool _focusPreferencesNextFrame;
    private bool _centerPreferencesNextFrame;
    private bool _pendingVfxStepFrame;
    private float _lastDisplayDpiScale = 1.0f;
    private bool _lastAppliedPlayModeActive;
    private bool _themeDirty = true;
    private bool _preferencesDirty;
    private bool _verifyShotApplied;

    // Offscreen viewport dimensions (updated from ImGui Viewport panel each frame)
    private uint _viewportRenderWidth = 960u;
    private uint _viewportRenderHeight = 540u;
    private Vector2 _lastViewportMin;
    private Vector2 _lastViewportSize = new Vector2(960f, 540f);
    private bool _lastViewportHovered;

    // Play / smart-pack state
    private bool _autoPackStaleOnPlay = true;
    private bool _pendingPlayAfterPack;
    private bool _wasWindowFocused = true;

    private readonly struct InternalSaveStamp
    {
        public readonly long TimestampTicks;
        public readonly long FileLength;
        public readonly long LastWriteUtcTicks;

        public InternalSaveStamp(long timestampTicks, long fileLength, long lastWriteUtcTicks)
        {
            TimestampTicks = timestampTicks;
            FileLength = fileLength;
            LastWriteUtcTicks = lastWriteUtcTicks;
        }
    }

    // Hot-reload state
    private bool _hotReloadEnabled = true;
    private AssetWatchState* _activeWatchPtr;
    private AssetWatchHandle _assetsWatch = AssetWatchHandle.Invalid;
    private AssetWatchHandle _rawAssetsWatch = AssetWatchHandle.Invalid;
    private AssetWatchHandle _projectWatch = AssetWatchHandle.Invalid;
    private string _watchedProjectRoot = string.Empty;
    private int _hotReloadEventCount;
    private readonly Dictionary<string, InternalSaveStamp> _recentInternalSaves = new(
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    internal bool HasAssetsWatch => _assetsWatch.IsValid;

    internal bool HasRawAssetsWatch => _rawAssetsWatch.IsValid;

    internal bool HasProjectFallbackWatch => _projectWatch.IsValid;

    internal AssetWatchHandle AssetsWatch => _assetsWatch;

    internal AssetWatchHandle RawAssetsWatch => _rawAssetsWatch;

    internal AssetWatchHandle ProjectFallbackWatch => _projectWatch;

    internal int HotReloadEventCount => _hotReloadEventCount;

    internal enum PendingDestructiveActionKind : byte
    {
        None = 0,
        NewVfx = 1,
        NewLook = 2,
        NewLevel = 3,
        NewUi = 4,
        UnloadScene = 5,
        OpenDocument = 6,
    }

    private readonly struct PendingDestructiveAction
    {
        public readonly PendingDestructiveActionKind Kind;
        public readonly string TargetPath;
        public readonly LevelSceneSlot? SceneSlot;

        public PendingDestructiveAction(
            PendingDestructiveActionKind kind,
            string targetPath = "",
            LevelSceneSlot? sceneSlot = null)
        {
            Kind = kind;
            TargetPath = targetPath;
            SceneSlot = sceneSlot;
        }
    }

    private readonly struct PendingSaveAsEntry
    {
        public readonly string Target;
        public readonly LevelSceneSlot? SceneSlot;

        public PendingSaveAsEntry(string target, LevelSceneSlot? sceneSlot = null)
        {
            Target = target;
            SceneSlot = sceneSlot;
        }
    }

    // File modals
    private bool _openFileModal;
    private bool _openFileAdditiveMode;
    private bool _saveAsModal;
    private bool _confirmQuitModal;
    private bool _quitAfterSaveAll;
    private bool _confirmActionModal;
    private PendingDestructiveAction _pendingAction;
    private bool _executePendingActionAfterSave;
    private string _modalFilePath = string.Empty;
    private string _saveAsTarget = "active"; // "active", "vfx", "look", "level", "level_slot", "ui"
    private LevelSceneSlot? _saveAsSceneSlot;
    private readonly Queue<PendingSaveAsEntry> _pendingSaveAsQueue = new();
    private string _lastWindowTitle = string.Empty;

    // Project manifest (.bproj) state
    private string? _projectName;
    private string? _projectFilePath;
    private bool _hasProjectData;
    private BringProjectData _projectData;
    private float _smoothedDt = 1f / 60f;

    public EditorApp(EditorLaunchOptions options)
    {
        _options = options;
        _activeWorkspace = options.InitialWorkspace;
        _projectName = options.ProjectName;
        _projectFilePath = options.ProjectFilePath;
        _hasProjectData = options.HasProjectData;
        _projectData = options.ProjectData;
        _playController.Source = options.ExplicitGameExe
            ? EditorPlaySource.PublishedExe
            : EditorPlaySource.BuildAndPlay;
    }

    public int RunInteractiveOrVerifyRender()
    {
        bool captureMode = _options.VerifyRender;
        _projectRoot = string.IsNullOrWhiteSpace(_options.ProjectDir)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(_options.ProjectDir);

        bool persistPrefs = !captureMode && !_options.Headless;
        EditorPreferencesSystem.Initialize(persistToDisk: persistPrefs);
        bool loadedPersistedPrefs = persistPrefs &&
                                    !string.IsNullOrEmpty(EditorPreferencesSystem.PreferencesFilePath) &&
                                    File.Exists(EditorPreferencesSystem.PreferencesFilePath);
        if (loadedPersistedPrefs)
        {
            SyncAppFromPreferences();
        }
        else
        {
            EditorPreferencesSystem.Current.AutoSaveOnPlay = _playController.AutoSaveOnPlay;
            EditorPreferencesSystem.Current.HotReloadEnabled = _hotReloadEnabled;
        }

        if (persistPrefs &&
            !_options.ExplicitProjectOrFile &&
            !_hasProjectData &&
            EditorPreferencesSystem.Current.ReopenLastProject)
        {
            TryApplyReopenLastProjectAtStartup();
        }

        ApplyLaunchPreferenceOverrides();

        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 32 * 1024 * 1024,
            frameBytes: 8 * 1024 * 1024,
            scratchBytes: 16 * 1024 * 1024,
            dynamicBytes: 4 * 1024 * 1024);

        PlatformWindow win = default;
        EngineWorld world = default;
        GpuContext* gpuPtr = null;
        AssetWatchState* watchPtr = null;
        ImGuiContextPtr imguiCtx = default;
        bool imguiCreated = false;

        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 4096, maxParticles: 16384);
            _stageAssets.Initialize(ref world, ref alloc);

            win = PlatformSystem.InitWindow(
                title: string.IsNullOrWhiteSpace(_projectName) ? "Bring Editor" : $"Bring Editor — {_projectName}",
                width: captureMode ? _options.VerifyWidth : 1440,
                height: captureMode ? _options.VerifyHeight : 900,
                hidden: captureMode,
                mode: WindowMode.Windowed);

            gpuPtr = alloc.Persistent.Alloc<GpuContext>(1, 64);
            GpuSystem.Init(gpuPtr, win.Window, ref alloc.Persistent, ref world.Assets, debugMode: false, maxShaders: 128);
            ShaderSystem.CompileBuiltinShaders(ref *gpuPtr);
            _stageAssets.AttachGpu(gpuPtr, ref world);

            imguiCtx = ImGui.CreateContext();
            ImGui.SetCurrentContext(imguiCtx);
            imguiCreated = true;
            ImGuiSdl3Input.ConfigureContext();

            _lastDisplayDpiScale = captureMode ? 1.0f : ImGuiSdl3Input.GetDisplayScale(win.Window);
            _lastAppliedPlayModeActive = false;
            EditorTheme.Apply(in EditorPreferencesSystem.Current, _lastDisplayDpiScale, isPlayModeActive: false);
            _themeDirty = false;

            _imguiRenderer.Initialize(in *gpuPtr);

            _assetBrowser.SetProjectRoot(_projectRoot);
            _stageAssets.RefreshProjectIndex(_projectRoot);
            _stageAssets.LogPendingIndexWarnings(_console);
            _packController.RefreshStaleStatus(_projectRoot);

            _vfxWorkspace.Initialize(ref world, ref alloc, _stageAssets);
            _levelWorkspace.Initialize(ref world, ref alloc, _stageAssets, _projectRoot);
            _uiWorkspace.Initialize(ref world, ref alloc, _stageAssets, _projectRoot);

            bool openedPrimaryLevel = false;
            if (!string.IsNullOrWhiteSpace(_options.OpenFile))
            {
                openedPrimaryLevel = OpenDocumentFile(_options.OpenFile, ref world, ref alloc, _projectRoot) &&
                                     _activeWorkspace == EditorWorkspaceKind.Level;
            }

            if (_options.AdditiveScenes.Count > 0)
            {
                for (int i = 0; i < _options.AdditiveScenes.Count; i++)
                {
                    OpenSceneAdditiveFile(_options.AdditiveScenes[i], ref world, _projectRoot);
                }

                if (openedPrimaryLevel)
                {
                    _levelWorkspace.SetActiveScene(0);
                }
            }

            ApplyStartupWorkspace(ref world);

            if (!captureMode)
            {
                string recentTarget = !string.IsNullOrWhiteSpace(_projectFilePath) ? _projectFilePath : _projectRoot;
                EditorPreferencesSystem.PushRecentProject(recentTarget, saveIfPersisting: true);
            }

            // Start hot-reload watcher in interactive mode (prefer canonical assets/ and raw_assets/ roots)
            if (!captureMode && Directory.Exists(_projectRoot))
            {
                watchPtr = alloc.Persistent.Alloc<AssetWatchState>(1, 64);
                AssetWatchSystem.Start(watchPtr, ref alloc.Persistent, maxWatches: 16, eventCapacity: AssetWatchState.DefaultEventCapacity, pollIntervalMs: 120, debounceMs: 80);
                _activeWatchPtr = watchPtr;
                StartProjectWatches(watchPtr, _projectRoot);
            }

            if (!string.IsNullOrWhiteSpace(_projectFilePath))
            {
                _console.Info($"Bring Editor initialized. Project: '{_projectName}' ('{_projectFilePath}').");
            }
            else
            {
                _console.Info($"Bring Editor initialized. Project: '{_projectRoot}'.");
            }

            if (captureMode)
            {
                return RunVerifyRenderFrames(ref win, ref world, ref alloc, gpuPtr, _projectRoot);
            }

            ImGuiSdl3InputBridgeData bridgeData = new ImGuiSdl3InputBridgeData
            {
                Window = win.Window,
                LogicalWidth = win.LogicalWidth,
                LogicalHeight = win.LogicalHeight,
                PixelWidth = win.PixelWidth,
                PixelHeight = win.PixelHeight,
                Enabled = 1,
            };

            while (!_quitRequested)
            {
                float dt = PlatformSystem.PollDeltaSeconds(ref win);
                if (dt <= 0f)
                {
                    dt = 1f / 60f;
                }

                bridgeData.LogicalWidth = win.LogicalWidth;
                bridgeData.LogicalHeight = win.LogicalHeight;
                bridgeData.PixelWidth = win.PixelWidth;
                bridgeData.PixelHeight = win.PixelHeight;

                PlatformSystem.PollEvents(ref win, ref world.Input, &ImGuiSdl3Input.OnRawSdlEvent, &bridgeData);
                bool isWindowFocused = world.Input.IsWindowFocused;
                if (!_wasWindowFocused && isWindowFocused)
                {
                    if (watchPtr != null && _hotReloadEnabled)
                    {
                        PollHotReloadEvents(watchPtr, _projectRoot, ref world);
                    }

                    HandleWindowFocusRegained(_projectRoot, ref world, watchPtr);
                }

                _wasWindowFocused = isWindowFocused;

                if (win.Closed != 0)
                {
                    win.Closed = 0;
                    world.Input.QuitRequested = 0;
                    RequestQuit();
                    if (_quitRequested)
                    {
                        break;
                    }

                    // If user closed from taskbar while minimized, restore & raise so the unsaved-changes dialog is visible
                    if (win.Window != nint.Zero &&
                        (win.Minimized != 0 || (SDL.GetWindowFlags(win.Window) & SDL.WindowFlags.Minimized) != 0))
                    {
                        SDL.RestoreWindow(win.Window);
                        SDL.RaiseWindow(win.Window);
                        win.Minimized = 0;
                    }
                }

                if (win.Minimized != 0 || (win.Window != nint.Zero && (SDL.GetWindowFlags(win.Window) & SDL.WindowFlags.Minimized) != 0))
                {
                    _playController.Poll(_console);
                    PollPackAndPendingPlay(_projectRoot, ref world, out bool launchPlayWhileMinimized, watchPtr);
                    if (launchPlayWhileMinimized)
                    {
                        LaunchPlayNow(_projectRoot);
                    }

                    SDL.Delay(16u);
                    continue;
                }

                if (watchPtr != null && _hotReloadEnabled)
                {
                    PollHotReloadEvents(watchPtr, _projectRoot, ref world);
                }

                ExecuteSingleFrame(ref win, ref world, ref alloc, gpuPtr, _projectRoot, dt, captureToOffscreen: false);
                UpdateWindowTitle(ref win);
            }

            return 0;
        }
        finally
        {
            if (EditorPreferencesSystem.PersistToDisk && _preferencesDirty)
            {
                EditorPreferencesSystem.Save();
                _preferencesDirty = false;
            }

            _playController.Dispose();
            _packController.Dispose();

            if (watchPtr != null)
            {
                _activeWatchPtr = null;
                StopProjectWatches(watchPtr);
                AssetWatchSystem.Stop(watchPtr);
            }

            _vfxWorkspace.Dispose(ref world, ref alloc);
            _levelWorkspace.Dispose(ref world, ref alloc);
            _uiWorkspace.Dispose();
            _thumbnailCache.Dispose(_imguiRenderer);
            _imguiRenderer.Dispose();

            if (imguiCreated)
            {
                ImGui.DestroyContext(imguiCtx);
                ImGuiSdl3Input.Shutdown();
                EditorTheme.ResetFontRefs();
            }

            if (gpuPtr != null)
            {
                _stageAssets.DetachGpu(ref world);
                GpuSystem.Dispose(ref *gpuPtr, ref world.Assets);
            }

            PlatformSystem.Shutdown(ref win);

            _stageAssets.Dispose(ref world);

            alloc.Dispose();
        }
    }

    private int RunVerifyRenderFrames(
        ref PlatformWindow win,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        GpuContext* gpuPtr,
        string projectRoot)
    {
        string outDir = string.IsNullOrWhiteSpace(_options.VerifyOutDir)
            ? Path.Combine(Directory.GetCurrentDirectory(), "editor_verify_out")
            : Path.GetFullPath(_options.VerifyOutDir);
        Directory.CreateDirectory(outDir);

        _verifyShotApplied = false;
        const int TotalFrames = 8;
        _thumbnailCache.MaxUploadsPerFrame = 12;
        for (int f = 0; f < TotalFrames; f++)
        {
            if (f == 2)
            {
                ApplyVerifyShotIfNeeded();
            }

            bool finalFrame = f == TotalFrames - 1;
            ExecuteSingleFrame(ref win, ref world, ref alloc, gpuPtr, projectRoot, dt: 1f / 60f, captureToOffscreen: true, waitForFence: finalFrame);
        }

        string safeOutName = Program.SanitizeVerifyOutName(_options.VerifyOutName);
        string pngPath = Path.Combine(outDir, safeOutName);
        GpuSystem.SaveCaptureTextureToPng(ref *gpuPtr, pngPath);

        int w = (int)gpuPtr->CaptureWidth;
        int h = (int)gpuPtr->CaptureHeight;
        byte[] rgba = new byte[w * h * 4];
        bool readOk = GpuSystem.ReadCaptureTextureRgba(ref *gpuPtr, rgba);
        if (!readOk || w <= 0 || h <= 0)
        {
            Console.Error.WriteLine("[BringEditor --verify-render] FAIL: Could not read CaptureColorTexture.");
            return 2;
        }

        int nonBlack = 0;
        int brightPixels = 0;
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            int sum = rgba[o] + rgba[o + 1] + rgba[o + 2];
            if (sum > 24)
            {
                nonBlack++;
            }

            if (sum > 180)
            {
                brightPixels++;
            }
        }

        Console.WriteLine($"[BringEditor --verify-render] Captured {w}x{h} -> '{pngPath}' (nonBlack={nonBlack}, bright={brightPixels})");
        if (nonBlack < 10000 || !File.Exists(pngPath))
        {
            Console.Error.WriteLine("[BringEditor --verify-render] FAIL: Captured image appears mostly black or missing.");
            return 3;
        }

        return 0;
    }

    private void ApplyVerifyShotIfNeeded()
    {
        if (_verifyShotApplied)
        {
            return;
        }

        _verifyShotApplied = true;
        switch (_options.VerifyShot)
        {
            case EditorVerifyShotKind.Inspector:
                if (_activeWorkspace == EditorWorkspaceKind.Level)
                {
                    LevelDocument activeDoc = _levelWorkspace.ActiveScene.Doc;
                    if (activeDoc.Objects.Count > 0)
                    {
                        int targetIdx = 0;
                        for (int i = 0; i < activeDoc.Objects.Count; i++)
                        {
                            if (activeDoc.Objects[i].Kind != LevelObjectKind.Empty)
                            {
                                targetIdx = i;
                                break;
                            }
                        }

                        _levelWorkspace.Select(LevelSelectionKind.Object, targetIdx);
                    }
                }
                else if (_activeWorkspace == EditorWorkspaceKind.Ui)
                {
                    if (_uiWorkspace.Doc.Nodes.Count > 0)
                    {
                        int targetNode = _uiWorkspace.Doc.Nodes.Count > 1 ? 1 : 0;
                        EditorSelectionHistoryEntry entry = new("verify_ui", "verify_ui", workspace: 2, kind: 0, index: targetNode, subIndex: 0);
                        _uiWorkspace.TrySelectByHistoryEntry(in entry);
                    }
                }
                else
                {
                    _vfxWorkspace.SelectVfxTab();
                }

                break;

            case EditorVerifyShotKind.Preferences:
                EditorPreferencesSystem.Current.Panels.Preferences = true;
                _preferencesWindowState.ActiveTab = PreferencesTab.Appearance;
                _focusPreferencesNextFrame = true;
                _centerPreferencesNextFrame = true;
                break;

            case EditorVerifyShotKind.Palette:
                EditorCommandPalette.Open(ref _commandPaletteState, CommandPaletteCategory.All);
                break;

            case EditorVerifyShotKind.OverlaysMenu:
                Vector2 anchor = new(
                    _lastViewportMin.X + MathF.Max(220f, _lastViewportSize.X - 18f),
                    _lastViewportMin.Y + MathF.Max(220f, _lastViewportSize.Y - 40f));
                EditorViewportOverlays.OpenOverlaysMenu(anchor);
                break;

            case EditorVerifyShotKind.HierarchyCollapsed:
                if (_activeWorkspace == EditorWorkspaceKind.Level)
                {
                    _levelWorkspace.CollapseRepresentativeHierarchyForVerify();
                }
                else if (_activeWorkspace == EditorWorkspaceKind.Ui)
                {
                    _uiWorkspace.CollapseRepresentativeHierarchyForVerify();
                }

                break;

            case EditorVerifyShotKind.HierarchyHidden:
                if (_activeWorkspace == EditorWorkspaceKind.Level)
                {
                    _levelWorkspace.HideRepresentativeParentForVerify();
                }
                else if (_activeWorkspace == EditorWorkspaceKind.Ui)
                {
                    _uiWorkspace.HideRepresentativeParentForVerify();
                }

                break;
        }
    }

    private void ApplyLaunchPreferenceOverrides()
    {
        ref EditorPreferencesData prefs = ref EditorPreferencesSystem.Current;
        if (_options.HasThemeOverride)
        {
            prefs.Theme = _options.ThemeOverride;
        }

        if (_options.HasUiScaleOverride)
        {
            prefs.UiScale = _options.UiScaleOverride;
        }

        if (_options.HasDensityOverride)
        {
            prefs.Density = _options.DensityOverride;
        }

        if (_options.HasLayoutOverride)
        {
            prefs.ActiveLayoutPreset = _options.LayoutOverride;
            prefs.ActiveLayoutName = EditorLayoutManager.GetPresetDisplayName(_options.LayoutOverride);
            EditorLayoutManager.RequestBuiltInPreset(ref _layoutState, _options.LayoutOverride);
        }

        prefs.Sanitize();
    }

    private void SyncAppFromPreferences()
    {
        ref readonly EditorPreferencesData prefs = ref EditorPreferencesSystem.Current;
        _hotReloadEnabled = prefs.HotReloadEnabled;
        _playController.AutoSaveOnPlay = prefs.AutoSaveOnPlay;
    }

    private void MarkPreferencesModified(bool saveImmediately = true)
    {
        _preferencesDirty = true;
        if (saveImmediately && EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
            _preferencesDirty = false;
        }
    }

    private void ExecuteSingleFrame(
        ref PlatformWindow win,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        GpuContext* gpuPtr,
        string projectRoot,
        float dt,
        bool captureToOffscreen,
        bool waitForFence = false)
    {
        alloc.BeginFrame();

        // 1. Step active Bring Engine workspace & render viewport offscreen to gpuPtr->SceneColorTexture
        uint vpW = _activeWorkspace == EditorWorkspaceKind.Ui
            ? (uint)Math.Clamp(_uiWorkspace.CanvasWidth, 64, 4096)
            : Math.Clamp(_viewportRenderWidth, 64u, 4096u);
        uint vpH = _activeWorkspace == EditorWorkspaceKind.Ui
            ? (uint)Math.Clamp(_uiWorkspace.CanvasHeight, 64, 4096)
            : Math.Clamp(_viewportRenderHeight, 64u, 4096u);

        SceneLighting lighting;
        PostFxSettings postFx;
        float simDt = dt;

        if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            _vfxWorkspace.EnsureAssetsSynced(ref world, projectRoot, ref alloc, _stageAssets);
            _vfxWorkspace.StepCamera(ref world);
            _vfxWorkspace.GetActiveLightingAndPostFx(gpuPtr, out lighting, out postFx);
            if (_vfxWorkspace.IsPlaying)
            {
                simDt = dt;
            }
            else if (_pendingVfxStepFrame)
            {
                _vfxWorkspace.PrepareStepFrame(ref world);
                simDt = 1f / 60f;
                _pendingVfxStepFrame = false;
            }
            else
            {
                simDt = 0f;
            }
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelWorkspace.EnsureSynced(ref world, ref alloc, _stageAssets, projectRoot);
            _levelWorkspace.GetActiveLightingAndPostFx(gpuPtr, out lighting, out postFx);
        }
        else
        {
            _uiWorkspace.StepAndSync(ref world, ref alloc, in world.Input, _lastViewportMin, _lastViewportSize, _lastViewportHovered, dt, projectRoot, _console);
            _uiWorkspace.GetActiveLightingAndPostFx(out lighting, out postFx);
        }

        EngineWorldSystem.StepCoreSystems(ref world, ref alloc, simDt, vpW, vpH);

        BatchRenderer.UploadPendingAssets(ref *gpuPtr, ref world);
        BatchRenderer.ExtractRenderPacket(
            GpuSystem.GetBuiltinShaders(in *gpuPtr),
            in world,
            in lighting,
            in postFx,
            ref alloc.Frame,
            ref alloc.Scratch,
            out RenderPacket packet);

        BatchRenderer.SubmitRenderPacket(
            ref *gpuPtr,
            in packet,
            captureToOffscreen: false,
            measureGpuWithFence: false,
            presentToSwapchain: false,
            overrideTargetWidth: vpW,
            overrideTargetHeight: vpH);

        _imguiRenderer.SetExternalTexture(
            ImGuiSdl3GpuRenderer.ViewportTextureId,
            gpuPtr->SceneColorTexture,
            (int)gpuPtr->SceneColorWidth,
            (int)gpuPtr->SceneColorHeight);

        // 2. Apply live theme/DPI/playmode-tint updates cleanly before ImGui.NewFrame()
        float displayDpi = captureToOffscreen ? 1.0f : ImGuiSdl3Input.GetDisplayScale(win.Window);
        bool isPlayModeActive = _playController.State == EditorPlayState.Running;
        if (_themeDirty ||
            MathF.Abs(displayDpi - _lastDisplayDpiScale) > 0.01f ||
            isPlayModeActive != _lastAppliedPlayModeActive)
        {
            _lastDisplayDpiScale = displayDpi;
            _lastAppliedPlayModeActive = isPlayModeActive;
            _themeDirty = false;
            EditorTheme.Apply(in EditorPreferencesSystem.Current, displayDpi, isPlayModeActive);
        }

        // 3. Build Dear ImGui Studio Frame
        ImGuiSdl3Input.BeginFrame(
            ref win,
            dt,
            allowTextInputSync: !captureToOffscreen,
            forceOffscreenDimensions: captureToOffscreen,
            offscreenWidth: _options.VerifyWidth,
            offscreenHeight: _options.VerifyHeight,
            extraWantTextInput: _uiWorkspace.WantsOsTextInput);
        _thumbnailCache.BeginFrame(_imguiRenderer);
        ImGui.NewFrame();

        _playController.Poll(_console);
        PollPackAndPendingPlay(projectRoot, ref world, out bool launchPlayNow, _activeWatchPtr);
        if (launchPlayNow)
        {
            LaunchPlayNow(projectRoot);
        }

        if (dt > 1e-5f && dt < 0.5f)
        {
            _smoothedDt = _smoothedDt * 0.90f + dt * 0.10f;
        }

        HandleGlobalShortcuts(ref world, ref alloc, projectRoot);
        DrawDockSpaceAndMainMenuBar(ref world, ref alloc, projectRoot);
        DrawActiveWorkspacePanels(ref world, ref alloc, projectRoot, dt);
        DrawFallbackOverlaysMenuPopup();

        ref EditorPanelVisibility panels = ref EditorPreferencesSystem.Current.Panels;

        if (EditorLayoutManager.ShouldRenderPanel(in _layoutState, EditorPanels.AssetBrowser, panels.AssetBrowser))
        {
            ImGuiWindowFlags abFlags = EditorLayoutManager.PreparePanelWindow(in _layoutState, EditorPanels.AssetBrowser, _lastDockPos, _lastDockSize);
            bool prevOpen = panels.AssetBrowser;
            AssetBrowserAction browserAction = _assetBrowser.DrawPanel(ref panels.AssetBrowser, _thumbnailCache, _imguiRenderer, abFlags);
            if (prevOpen != panels.AssetBrowser)
            {
                if (!panels.AssetBrowser && EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.AssetBrowser))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
            }

            if (_assetBrowser.ConsumeManualRefreshSignal())
            {
                HandleManualAssetRefresh(projectRoot, ref world, _activeWatchPtr, invalidateThumbnails: false);
            }

            if (browserAction.Kind != AssetBrowserActionKind.None)
            {
                HandleAssetBrowserAction(browserAction, ref world, ref alloc, projectRoot);
            }
        }

        if (EditorLayoutManager.ShouldRenderPanel(in _layoutState, EditorPanels.Console, panels.Console))
        {
            ImGuiWindowFlags conFlags = EditorLayoutManager.PreparePanelWindow(in _layoutState, EditorPanels.Console, _lastDockPos, _lastDockSize);
            if (_focusConsoleNextFrame)
            {
                ImGui.SetNextWindowFocus();
                _focusConsoleNextFrame = false;
            }

            bool prevOpen = panels.Console;
            _console.DrawPanel(ref panels.Console, conFlags);
            if (prevOpen != panels.Console)
            {
                if (!panels.Console && EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Console))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
            }
        }

        DrawPreferencesPanel();

        if (EditorLayoutManager.DrawSaveLayoutModal(ref _layoutState, ref EditorPreferencesSystem.Current))
        {
            _console.Info($"Saved layout preset '{_layoutState.ActiveLayoutName}'.");
            MarkPreferencesModified();
        }

        DrawCommandPalette(ref world, ref alloc, projectRoot);

        DrawStudioStatusBar(ref world, ref alloc, projectRoot);
        DrawFileModals(ref world, ref alloc, projectRoot);
        _levelWorkspace.DrawModals(_console);
        if (_spriteSliceEditor.DrawModal(_thumbnailCache, _imguiRenderer, _console))
        {
            RecordInternalSave(_spriteSliceEditor.PackJsonPath);
            _assetBrowser.Refresh();
            _stageAssets.RefreshProjectIndex(projectRoot, ref world, reloadLoadedAssets: false);
            _stageAssets.LogPendingIndexWarnings(_console);
            _levelWorkspace.MarkSceneDirty();
            _uiWorkspace.MarkAssetsDirty();
            _vfxWorkspace.MarkAssetsDirty();
            _packController.RefreshStaleStatus(projectRoot);
        }

        DrawConfirmUnsavedActionModal(ref world, ref alloc, projectRoot);
        DrawConfirmQuitModal(projectRoot, ref world);

        UpdateFocusedPanelTracking();
        TrackSelectionHistory();

        ImGui.Render();
        ImGuiSdl3Input.EndFrame(
            ref win,
            allowTextInputSync: !captureToOffscreen,
            extraWantTextInput: _uiWorkspace.WantsOsTextInput);

        // 4. Submit ImGui to swapchain or CaptureColorTexture
        _imguiRenderer.Render(
            ref *gpuPtr,
            ImGui.GetDrawData(),
            captureToOffscreen: captureToOffscreen,
            captureWidth: captureToOffscreen ? (uint)_options.VerifyWidth : 0u,
            captureHeight: captureToOffscreen ? (uint)_options.VerifyHeight : 0u,
            waitForFence: waitForFence);
    }

    private EditorShellState BuildShellState()
    {
        bool hasLatestLog = _console.TryGetLatestEntry(out EditorLogEntry latestLog);
        uint vpW = _activeWorkspace == EditorWorkspaceKind.Ui ? (uint)_uiWorkspace.CanvasWidth : _viewportRenderWidth;
        uint vpH = _activeWorkspace == EditorWorkspaceKind.Ui ? (uint)_uiWorkspace.CanvasHeight : _viewportRenderHeight;
        float fps = _smoothedDt > 1e-5f ? 1f / _smoothedDt : 60f;
        float frameMs = _smoothedDt * 1000f;

        return new EditorShellState
        {
            ActiveWorkspace = _activeWorkspace,
            ProjectName = _projectName ?? string.Empty,
            EngineVersion = EngineInfo.Version,
            ActiveDocumentBanner = GetActiveDocumentBanner(),
            IsActiveDocumentDirty = IsActiveDocumentDirty(),
            CanUndo = CanActiveWorkspaceUndo(),
            CanRedo = CanActiveWorkspaceRedo(),
            IsLevel2DMode = _levelWorkspace.Is2DMode,
            ShowReferenceGrid = _levelWorkspace.Gizmos.ShowGrid,
            ShowWireframes = _levelWorkspace.Gizmos.ShowWireframes,
            PlayState = _playController.State,
            IsPlayPaused = _activeWorkspace == EditorWorkspaceKind.VfxLook && !_vfxWorkspace.IsPlaying,
            CanPauseOrStep = _activeWorkspace == EditorWorkspaceKind.VfxLook,
            PlaySource = _playController.Source,
            LaunchWindowed = _playController.LaunchWindowed,
            AutoSaveOnPlay = _playController.AutoSaveOnPlay,
            AutoPackStaleOnPlay = _autoPackStaleOnPlay,
            PendingPlayAfterPack = _pendingPlayAfterPack,
            IsPacking = _packController.IsPacking,
            PackProgress = _packController.Progress,
            PackStatusLabel = _packController.StatusLabel,
            PackCurrentBundle = _packController.CurrentBundle,
            HasStaleBundles = _packController.HasStaleBundles,
            StaleBundleCount = _packController.StaleBundleCount,
            StaleBundlesSummary = _packController.StaleBundlesSummary,
            HotReloadEnabled = _hotReloadEnabled,
            HotReloadEventCount = _hotReloadEventCount,
            CanGoBack = _selectionHistory.CanGoBack,
            CanGoForward = _selectionHistory.CanGoForward,
            BackTooltip = _selectionHistory.TryPeekBack(out EditorSelectionHistoryEntry backEntry) ? backEntry.Label : null,
            ForwardTooltip = _selectionHistory.TryPeekForward(out EditorSelectionHistoryEntry fwdEntry) ? fwdEntry.Label : null,
            LatestConsoleMessage = hasLatestLog ? latestLog.Message : string.Empty,
            LatestConsoleLevel = hasLatestLog ? latestLog.Level : EditorLogLevel.Info,
            ConsoleInfoCount = _console.InfoCount,
            ConsoleWarnCount = _console.WarnCount,
            ConsoleErrorCount = _console.ErrorCount,
            Fps = fps,
            FrameMs = frameMs,
            ViewportWidth = vpW,
            ViewportHeight = vpH,
            ActiveLayoutLabel = EditorLayoutManager.GetActiveLayoutDisplayLabel(in _layoutState),
            MaximizedPanelLabel = EditorLayoutManager.HasMaximizedPanel(in _layoutState)
                ? EditorLayoutManager.GetPanelDisplayName(_layoutState.MaximizedPanelTitle)
                : null,
            RecentProjects = EditorPreferencesSystem.Current.RecentProjects,
        };
    }

    private void DrawDockSpaceAndMainMenuBar(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        ImGuiViewportPtr mainViewport = ImGui.GetMainViewport();
        EditorShellState shellState = BuildShellState();
        EditorShellActions shellActions = default;

        // 1. Main Menu Bar
        EditorShellChrome.DrawMainMenuBar(in shellState, ref _layoutState, ref EditorPreferencesSystem.Current, ref shellActions);

        // 2. Unity 7 3-Zone Global Main Toolbar directly below menu bar
        float topY = MathF.Max(mainViewport.Pos.Y + ImGui.GetFrameHeight(), mainViewport.WorkPos.Y);
        EditorShellChrome.DrawMainToolbar(
            in shellState,
            ref _layoutState,
            ref EditorPreferencesSystem.Current,
            ref shellActions,
            new Vector2(mainViewport.Pos.X, topY),
            mainViewport.Size.X);

        HandleShellActions(in shellActions, ref world, ref alloc, projectRoot);

        // 3. Borderless central DockSpace host strictly between top toolbar and bottom status bar
        float dockY = topY + EditorTheme.TopToolbarHeight;
        float dockH = MathF.Max(120f, mainViewport.Pos.Y + mainViewport.Size.Y - dockY - EditorTheme.StatusBarHeight);
        Vector2 dockPos = new(mainViewport.Pos.X, dockY);
        Vector2 dockSize = new(mainViewport.Size.X, dockH);
        _lastDockPos = dockPos;
        _lastDockSize = dockSize;

        ImGui.SetNextWindowPos(dockPos);
        ImGui.SetNextWindowSize(dockSize);
        ImGui.SetNextWindowViewport(mainViewport.ID);

        ImGuiWindowFlags hostFlags = ImGuiWindowFlags.NoTitleBar |
                                     ImGuiWindowFlags.NoCollapse |
                                     ImGuiWindowFlags.NoResize |
                                     ImGuiWindowFlags.NoMove |
                                     ImGuiWindowFlags.NoBringToFrontOnFocus |
                                     ImGuiWindowFlags.NoNavFocus |
                                     ImGuiWindowFlags.NoDocking;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, EditorTheme.BgGutter);
        bool dockHostOpen = ImGui.Begin("##BringStudioDockHost", hostFlags);
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(3);

        if (dockHostOpen)
        {
            uint dockspaceId = ImGui.GetID("BringStudioDockSpace");
            _lastDockSpaceId = dockspaceId;
            ImGui.DockSpace(dockspaceId, Vector2.Zero, ImGuiDockNodeFlags.PassthruCentralNode);

            EditorLayoutManager.ApplyPendingLayoutIfNeeded(
                ref _layoutState,
                ref EditorPreferencesSystem.Current,
                dockspaceId,
                dockPos,
                dockSize);
        }

        ImGui.End();
    }

    private void DrawFallbackOverlaysMenuPopup()
    {
        if (EditorViewportOverlays.IsOverlaysMenuHandledThisFrame)
        {
            return;
        }

        ImGuiWindowFlags hostFlags = ImGuiWindowFlags.NoTitleBar |
                                     ImGuiWindowFlags.NoCollapse |
                                     ImGuiWindowFlags.NoResize |
                                     ImGuiWindowFlags.NoMove |
                                     ImGuiWindowFlags.NoBringToFrontOnFocus |
                                     ImGuiWindowFlags.NoNavFocus |
                                     ImGuiWindowFlags.NoDocking;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        if (ImGui.Begin("##BringStudioDockHost", hostFlags))
        {
            if (EditorViewportOverlays.DrawOverlaysMenuPopup(ref EditorPreferencesSystem.Current.Overlays))
            {
                MarkPreferencesModified();
            }
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    private void TryApplyReopenLastProjectAtStartup()
    {
        List<string>? recents = EditorPreferencesSystem.Current.RecentProjects;
        if (recents == null || recents.Count == 0)
        {
            return;
        }

        for (int i = 0; i < recents.Count; i++)
        {
            string candidate = recents[i];
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string fullTarget;
            try
            {
                fullTarget = Path.GetFullPath(candidate.Trim());
            }
            catch
            {
                continue;
            }

            if (File.Exists(fullTarget) && fullTarget.EndsWith(".bproj", StringComparison.OrdinalIgnoreCase))
            {
                if (!BringProjectSystem.TryLoadFromFile(fullTarget, out BringProjectData projData, out _))
                {
                    continue;
                }

                string dir = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
                _projectRoot = dir;
                _hasProjectData = true;
                _projectData = projData;
                _projectFilePath = fullTarget;
                _projectName = projData.Name.ToString();
                if (!_options.ExplicitWorkspace)
                {
                    _activeWorkspace = Program.MapProjectWorkspace(projData.DefaultWorkspace);
                }

                if (string.IsNullOrWhiteSpace(_options.OpenFile) &&
                    projData.StartupScene.Length > 0 &&
                    BringProjectSystem.TryResolveProjectPath(_projectRoot, projData.StartupScene.ToString().AsSpan(), out string startupPath) &&
                    File.Exists(startupPath))
                {
                    _options.OpenFile = startupPath;
                }

                return;
            }

            if (Directory.Exists(fullTarget))
            {
                _projectRoot = fullTarget;
                if (BringProjectSystem.TryFindInDirectory(fullTarget, out string foundBproj, out BringProjectData foundData, out _))
                {
                    _hasProjectData = true;
                    _projectData = foundData;
                    _projectFilePath = foundBproj;
                    _projectName = foundData.Name.ToString();
                    if (!_options.ExplicitWorkspace)
                    {
                        _activeWorkspace = Program.MapProjectWorkspace(foundData.DefaultWorkspace);
                    }

                    if (string.IsNullOrWhiteSpace(_options.OpenFile) &&
                        foundData.StartupScene.Length > 0 &&
                        BringProjectSystem.TryResolveProjectPath(_projectRoot, foundData.StartupScene.ToString().AsSpan(), out string startupPath) &&
                        File.Exists(startupPath))
                    {
                        _options.OpenFile = startupPath;
                    }
                }
                else
                {
                    _projectName = DeriveProjectNameFromDirectory(fullTarget);
                }

                return;
            }
        }
    }

    private void DrawStudioStatusBar(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        ImGuiViewportPtr mainViewport = ImGui.GetMainViewport();
        float barY = mainViewport.Pos.Y + mainViewport.Size.Y - EditorTheme.StatusBarHeight;
        EditorShellState shellState = BuildShellState();
        EditorShellActions statusActions = default;

        EditorShellChrome.DrawStatusBar(
            in shellState,
            ref EditorPreferencesSystem.Current,
            ref statusActions,
            new Vector2(mainViewport.Pos.X, barY),
            mainViewport.Size.X);

        HandleShellActions(in statusActions, ref world, ref alloc, projectRoot);
    }

    private void HandleShellActions(
        in EditorShellActions actions,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        string projectRoot)
    {
        if (actions.NewVfx)
        {
            RequestGuardedAction(PendingDestructiveActionKind.NewVfx, ref world, ref alloc, projectRoot);
        }

        if (actions.NewLook)
        {
            RequestGuardedAction(PendingDestructiveActionKind.NewLook, ref world, ref alloc, projectRoot);
        }

        if (actions.NewLevel)
        {
            RequestGuardedAction(PendingDestructiveActionKind.NewLevel, ref world, ref alloc, projectRoot);
        }

        if (actions.NewAdditiveScene)
        {
            int addedIdx = _levelWorkspace.AddNewAdditiveScene();
            SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            _console.Info($"Added new additive scene '{_levelWorkspace.Scenes[addedIdx].Doc.DisplayName}'.");
        }

        if (actions.NewUi)
        {
            RequestGuardedAction(PendingDestructiveActionKind.NewUi, ref world, ref alloc, projectRoot);
        }

        if (actions.OpenFile)
        {
            _openFileAdditiveMode = false;
            _modalFilePath = projectRoot;
            _openFileModal = true;
        }

        if (actions.OpenSceneAdditive)
        {
            _openFileAdditiveMode = true;
            _modalFilePath = projectRoot;
            _openFileModal = true;
        }

        if (!string.IsNullOrWhiteSpace(actions.OpenRecentProjectPath))
        {
            OpenRecentProject(actions.OpenRecentProjectPath, ref world, ref alloc);
        }

        if (actions.ImportTilemap)
        {
            if (_activeWorkspace != EditorWorkspaceKind.Level)
            {
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            }

            if (EditorLayoutManager.HasMaximizedPanel(in _layoutState))
            {
                EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
            }

            _levelWorkspace.RequestOpenImportTilemapModal();
        }

        if (actions.Save)
        {
            SaveActiveDocument(in world, projectRoot);
        }

        if (actions.SaveAllScenes)
        {
            SaveAllLevelScenes();
        }

        if (actions.SaveAs)
        {
            BeginSaveAs("active", projectRoot);
        }

        if (actions.SaveVfxAs)
        {
            BeginSaveAs("vfx", projectRoot);
        }

        if (actions.SaveLookAs)
        {
            BeginSaveAs("look", projectRoot);
        }

        if (actions.ReloadFromDisk)
        {
            ReloadActiveDocument(ref world, ref alloc, projectRoot);
        }

        if (actions.SaveProjectManifest)
        {
            SaveProjectManifest(projectRoot, out _, out _);
        }

        if (actions.Exit)
        {
            RequestQuit();
        }

        if (actions.Undo)
        {
            PerformUndo(ref world, ref alloc, projectRoot);
        }

        if (actions.Redo)
        {
            PerformRedo(ref world, ref alloc, projectRoot);
        }

        if (actions.Duplicate)
        {
            PerformDuplicate();
        }

        if (actions.Delete)
        {
            PerformDelete();
        }

        if (actions.GroupUnderEmpty && _activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelWorkspace.TryGroupSelectedUnderEmpty(_console);
        }

        if (actions.OpenPreferences)
        {
            OpenPreferencesPanel(actions.OpenPreferencesTab);
        }

        if (actions.SwitchTo2D)
        {
            if (_activeWorkspace != EditorWorkspaceKind.Level)
            {
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            }

            _levelWorkspace.SetViewportMode(LevelViewportMode.View2D);
        }

        if (actions.SwitchTo3D)
        {
            if (_activeWorkspace != EditorWorkspaceKind.Level)
            {
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            }

            _levelWorkspace.SetViewportMode(LevelViewportMode.View3D);
        }

        if (actions.ToggleReferenceGrid)
        {
            _levelWorkspace.Gizmos.ShowGrid = !_levelWorkspace.Gizmos.ShowGrid;
        }

        if (actions.ToggleWireframes)
        {
            _levelWorkspace.Gizmos.ShowWireframes = !_levelWorkspace.Gizmos.ShowWireframes;
        }

        if (actions.FocusSelected && _activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelWorkspace.FocusSelected(in world);
        }

        if (actions.ThemeOrStyleChanged)
        {
            _themeDirty = true;
            MarkPreferencesModified();
        }
        else if (actions.PreferencesChanged || actions.ToggleOverlays)
        {
            MarkPreferencesModified();
        }

        if (actions.SwitchWorkspaceRequested)
        {
            SwitchWorkspace(actions.RequestedWorkspace, ref world);
        }

        if (actions.OpenSaveLayoutModal)
        {
            _layoutState.OpenSaveLayoutModalRequested = true;
        }

        if (actions.ToggleMaximizeActivePanel)
        {
            EditorLayoutManager.ToggleMaximizePanel(ref _layoutState, GetMaximizeTargetPanelTitle());
        }

        if (actions.PlayOrRestart)
        {
            StartOrRestartPlay(projectRoot, in world);
        }

        if (actions.StopPlay)
        {
            StopPlay();
        }

        if (actions.TogglePause && _activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            _vfxWorkspace.IsPlaying = !_vfxWorkspace.IsPlaying;
        }

        if (actions.StepFrame && _activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            _vfxWorkspace.IsPlaying = false;
            _pendingVfxStepFrame = true;
        }

        if (actions.PlaySourceChanged)
        {
            _playController.Source = actions.NewPlaySource;
        }

        if (actions.ToggleLaunchWindowed)
        {
            _playController.LaunchWindowed = !_playController.LaunchWindowed;
        }

        if (actions.ToggleAutoSaveOnPlay)
        {
            _playController.AutoSaveOnPlay = !_playController.AutoSaveOnPlay;
            EditorPreferencesSystem.Current.AutoSaveOnPlay = _playController.AutoSaveOnPlay;
            MarkPreferencesModified();
        }

        if (actions.ToggleAutoPackStaleOnPlay)
        {
            _autoPackStaleOnPlay = !_autoPackStaleOnPlay;
        }

        if (actions.PackAssets)
        {
            RunBringPacker(projectRoot);
        }

        if (actions.CancelPack)
        {
            CancelAssetPacking();
        }

        if (actions.OpenSpriteSliceEditor)
        {
            OpenSpriteSliceEditorFromSelection(projectRoot);
        }

        if (actions.ToggleHotReload)
        {
            _hotReloadEnabled = !_hotReloadEnabled;
            EditorPreferencesSystem.Current.HotReloadEnabled = _hotReloadEnabled;
            MarkPreferencesModified();
        }

        if (actions.OpenCommandPalette)
        {
            EditorCommandPalette.Open(ref _commandPaletteState);
        }

        if (actions.SelectionBack)
        {
            NavigateSelectionHistory(forward: false, ref world);
        }

        if (actions.SelectionForward)
        {
            NavigateSelectionHistory(forward: true, ref world);
        }

        if (actions.OpenConsole)
        {
            EditorPreferencesSystem.Current.Panels.Console = true;
            if (EditorLayoutManager.HasMaximizedPanel(in _layoutState) &&
                !EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Console))
            {
                EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
            }

            _focusConsoleNextFrame = true;
            MarkPreferencesModified();
        }

        if (actions.ResetPreferences)
        {
            EditorPreferencesSystem.ResetToDefaults(saveIfPersisting: EditorPreferencesSystem.PersistToDisk);
            SyncAppFromPreferences();
            _themeDirty = true;
            EditorLayoutManager.ResetToDefault(
                ref _layoutState,
                ref EditorPreferencesSystem.Current,
                _lastDockSpaceId,
                _lastDockPos,
                _lastDockSize);
            _preferencesDirty = false;
            _console.Info("Reset editor preferences and docking layout to defaults.");
        }
    }

    private void OpenPreferencesPanel(PreferencesTab? tab = null)
    {
        if (tab.HasValue)
        {
            _preferencesWindowState.ActiveTab = tab.Value;
        }

        bool wasOpen = EditorPreferencesSystem.Current.Panels.Preferences;
        EditorPreferencesSystem.Current.Panels.Preferences = true;
        if (EditorLayoutManager.HasMaximizedPanel(in _layoutState) &&
            !EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Preferences))
        {
            EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
        }

        _focusPreferencesNextFrame = true;
        if (!wasOpen)
        {
            _centerPreferencesNextFrame = true;
        }

        MarkPreferencesModified();
    }

    private void OpenSpriteSliceEditorFromSelection(string projectRoot)
    {
        if (_assetBrowser.TryGetSelectedAsset(out ProjectAssetItem selected) && selected.IsImage2D)
        {
            _spriteSliceEditor.Open(selected.FullPath, projectRoot, _console);
            return;
        }

        if (_assetBrowser.SpriteRegionAssets.Count > 0)
        {
            _spriteSliceEditor.Open(_assetBrowser.SpriteRegionAssets[0].FullPath, projectRoot, _console);
            return;
        }

        _console.Warn("Select a PNG/JPG sprite in the Asset Browser to open the Sprite Slice Editor.");
    }

    private void OpenRecentProject(string targetPath, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (HasAnyUnsavedChanges())
        {
            _console.Warn("Save or discard unsaved changes before switching projects.");
            return;
        }

        string trimmed = targetPath.Trim();
        string fullTarget;
        try
        {
            fullTarget = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            _console.Error($"Invalid recent project path '{targetPath}': {ex.Message}");
            return;
        }

        string newRoot;
        string? newBprojPath = null;
        BringProjectData newProjectData = default;
        bool hasNewProj = false;

        if (File.Exists(fullTarget) && fullTarget.EndsWith(".bproj", StringComparison.OrdinalIgnoreCase))
        {
            if (!BringProjectSystem.TryLoadFromFile(fullTarget, out newProjectData, out string loadErr))
            {
                _console.Error($"Failed to open recent project '{fullTarget}': {loadErr}");
                return;
            }

            hasNewProj = true;
            newBprojPath = fullTarget;
            newRoot = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
        }
        else if (Directory.Exists(fullTarget))
        {
            newRoot = fullTarget;
            if (BringProjectSystem.TryFindInDirectory(newRoot, out string foundPath, out BringProjectData foundData, out _))
            {
                hasNewProj = true;
                newBprojPath = foundPath;
                newProjectData = foundData;
            }
        }
        else
        {
            _console.Error($"Recent project path no longer exists: '{fullTarget}'.");
            return;
        }

        _projectRoot = newRoot;
        _hasProjectData = hasNewProj;
        _projectData = newProjectData;
        _projectFilePath = newBprojPath;
        _projectName = hasNewProj ? newProjectData.Name.ToString() : DeriveProjectNameFromDirectory(newRoot);

        _thumbnailCache.InvalidateAll();
        _assetBrowser.SetProjectRoot(_projectRoot);
        _stageAssets.RefreshProjectIndex(_projectRoot, ref world, reloadLoadedAssets: true);
        _stageAssets.LogPendingIndexWarnings(_console);
        _packController.RefreshStaleStatus(_projectRoot);
        _uiWorkspace.SetProjectRoot(_projectRoot);

        if (_activeWatchPtr != null)
        {
            StopProjectWatches(_activeWatchPtr);
            StartProjectWatches(_activeWatchPtr, _projectRoot);
        }

        if (hasNewProj &&
            newProjectData.StartupScene.Length > 0 &&
            BringProjectSystem.TryResolveProjectPath(_projectRoot, newProjectData.StartupScene.ToString().AsSpan(), out string startupPath) &&
            File.Exists(startupPath))
        {
            OpenDocumentFile(startupPath, ref world, ref alloc, _projectRoot);
        }

        EditorPreferencesSystem.PushRecentProject(newBprojPath ?? _projectRoot, saveIfPersisting: true);
        _console.Info($"Opened project '{_projectName}' ('{_projectRoot}').");
    }

    private void DrawPreferencesPanel()
    {
        ref EditorPanelVisibility panels = ref EditorPreferencesSystem.Current.Panels;
        if (!EditorLayoutManager.ShouldRenderPanel(in _layoutState, EditorPanels.Preferences, panels.Preferences))
        {
            return;
        }

        ImGuiWindowFlags prefFlags = EditorLayoutManager.PreparePanelWindow(in _layoutState, EditorPanels.Preferences, _lastDockPos, _lastDockSize);
        if (_focusPreferencesNextFrame)
        {
            ImGui.SetNextWindowFocus();
            _focusPreferencesNextFrame = false;
        }

        if (_centerPreferencesNextFrame && !EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Preferences))
        {
            ImGuiViewportPtr vp = ImGui.GetMainViewport();
            float scale = EditorTheme.ActiveScale;
            float prefW = MathF.Min(MathF.Round(760f * scale), MathF.Max(560f, vp.Size.X - 80f));
            float prefH = MathF.Min(MathF.Round(510f * scale), MathF.Max(360f, vp.Size.Y - 110f));
            Vector2 center = vp.Pos + vp.Size * 0.5f;
            ImGui.SetNextWindowPos(center, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
            ImGui.SetNextWindowSize(new Vector2(prefW, prefH), ImGuiCond.Always);
            _centerPreferencesNextFrame = false;
        }

        bool prevOpen = panels.Preferences;
        EditorPreferencesWindow.Draw(
            ref _preferencesWindowState,
            ref EditorPreferencesSystem.Current,
            ref _layoutState,
            ref panels.Preferences,
            prefFlags,
            out bool themeOrStyleChanged,
            out bool resetLayoutRequested,
            out bool saveLayoutRequested,
            out EditorLayoutPreset? applyPresetRequested,
            out string? loadUserLayoutRequested);

        if (prevOpen != panels.Preferences)
        {
            if (!panels.Preferences && EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Preferences))
            {
                EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
            }

            MarkPreferencesModified();
        }

        if (themeOrStyleChanged)
        {
            _themeDirty = true;
            MarkPreferencesModified();
        }

        if (resetLayoutRequested)
        {
            EditorLayoutManager.ResetToDefault(
                ref _layoutState,
                ref EditorPreferencesSystem.Current,
                _lastDockSpaceId,
                _lastDockPos,
                _lastDockSize);
            MarkPreferencesModified();
        }

        if (saveLayoutRequested)
        {
            _layoutState.OpenSaveLayoutModalRequested = true;
        }

        if (applyPresetRequested.HasValue)
        {
            EditorLayoutManager.RequestBuiltInPreset(ref _layoutState, applyPresetRequested.Value);
            MarkPreferencesModified();
        }

        if (!string.IsNullOrEmpty(loadUserLayoutRequested))
        {
            EditorLayoutManager.RequestUserLayout(ref _layoutState, loadUserLayoutRequested);
            MarkPreferencesModified();
        }

        if (_preferencesWindowState.DirtyFlag)
        {
            _preferencesWindowState.DirtyFlag = false;
            SyncAppFromPreferences();
            MarkPreferencesModified();
        }
    }

    private void DrawCommandPalette(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (!_commandPaletteState.IsOpen)
        {
            return;
        }

        PopulateCommandPaletteItems();
        if (EditorCommandPalette.Draw(
                ref _commandPaletteState,
                CollectionsMarshal.AsSpan(_commandPaletteItems),
                out CommandPaletteItem executed))
        {
            ExecuteCommandPaletteItem(in executed, ref world, ref alloc, projectRoot);
        }
    }

    private void PopulateCommandPaletteItems()
    {
        _commandPaletteItems.Clear();

        // 1. Core Studio Actions
        _commandPaletteItems.Add(new CommandPaletteItem("act:save", "Save Active Document", "File", CommandPaletteCategory.Actions, EditorIcons.Save, "Ctrl+S"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:save_all", "Save All Level Scenes", "File", CommandPaletteCategory.Actions, EditorIcons.Save, "Ctrl+Shift+S"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:undo", "Undo", "Edit", CommandPaletteCategory.Actions, EditorIcons.Undo, "Ctrl+Z"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:redo", "Redo", "Edit", CommandPaletteCategory.Actions, EditorIcons.Redo, "Ctrl+Y"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:duplicate", "Duplicate Selected", "Edit", CommandPaletteCategory.Actions, EditorIcons.Copy, "Ctrl+D"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:delete", "Delete Selected", "Edit", CommandPaletteCategory.Actions, EditorIcons.Trash, "Del"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:group_empty", "Group Selected Under Empty Parent", "Level Hierarchy", CommandPaletteCategory.Actions, EditorIcons.FolderPlus, "Ctrl+Shift+G"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:play", "Play / Restart Game", "Tools", CommandPaletteCategory.Actions, EditorIcons.Play, "F5"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:stop", "Stop Game / Build", "Tools", CommandPaletteCategory.Actions, EditorIcons.Stop, "Shift+F5"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:pack", "Pack Asset Bundles (raw_assets -> bundles)", "Tools", CommandPaletteCategory.Actions, EditorIcons.Package));
        _commandPaletteItems.Add(new CommandPaletteItem("act:ws_level", "Switch to Level Placement Workspace", "Workspace", CommandPaletteCategory.Actions, EditorIcons.Layers));
        _commandPaletteItems.Add(new CommandPaletteItem("act:ws_ui", "Switch to UI Layout Designer Workspace", "Workspace", CommandPaletteCategory.Actions, EditorIcons.LayoutTemplate));
        _commandPaletteItems.Add(new CommandPaletteItem("act:ws_vfx", "Switch to VFX & Look-Dev Workspace", "Workspace", CommandPaletteCategory.Actions, EditorIcons.Sparkles));
        _commandPaletteItems.Add(new CommandPaletteItem("act:toggle_2d3d", "Toggle Level 2D / 3D Viewport", "Viewport", CommandPaletteCategory.Actions, EditorIcons.Cuboid));
        _commandPaletteItems.Add(new CommandPaletteItem("act:focus", "Focus Selected in Viewport", "Viewport", CommandPaletteCategory.Actions, EditorIcons.Focus, "F"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:overlays_menu", "Open Viewport Overlays Menu", "Viewport", CommandPaletteCategory.Actions, EditorIcons.Eye, "`"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:hot_reload", "Toggle Live Hot-Reload Watcher", "Tools", CommandPaletteCategory.Actions, EditorIcons.Radio));
        _commandPaletteItems.Add(new CommandPaletteItem("act:prefs", "Open Editor Preferences", "Edit", CommandPaletteCategory.Actions, EditorIcons.Settings, "Ctrl+,"));
        _commandPaletteItems.Add(new CommandPaletteItem("act:hist_back", "Selection History Back", "Navigation", CommandPaletteCategory.Actions, EditorIcons.ChevronLeft, "Ctrl+Shift+["));
        _commandPaletteItems.Add(new CommandPaletteItem("act:hist_fwd", "Selection History Forward", "Navigation", CommandPaletteCategory.Actions, EditorIcons.ChevronRight, "Ctrl+Shift+]"));

        // 2. Panels & Layouts
        _commandPaletteItems.Add(new CommandPaletteItem("panel:toggle_max", "Maximize / Restore Active Panel", "Window", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.Maximize2, "Shift+Space"));
        _commandPaletteItems.Add(new CommandPaletteItem("panel:hierarchy", "Toggle Hierarchy Panel", "Window", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.FolderTree));
        _commandPaletteItems.Add(new CommandPaletteItem("panel:viewport", "Toggle Viewport Panel", "Window", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.Monitor));
        _commandPaletteItems.Add(new CommandPaletteItem("panel:inspector", "Toggle Inspector Panel", "Window", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.SlidersHorizontal));
        _commandPaletteItems.Add(new CommandPaletteItem("panel:assetbrowser", "Toggle Asset Browser Panel", "Window", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.FolderOpen));
        _commandPaletteItems.Add(new CommandPaletteItem("panel:console", "Show & Focus Console Panel", "Window", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.Terminal));
        _commandPaletteItems.Add(new CommandPaletteItem("panel:preferences", "Show & Focus Preferences Panel", "Window", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.Settings, "Ctrl+,"));

        for (int i = 0; i <= (int)EditorLayoutPreset.FocusedViewport; i++)
        {
            EditorLayoutPreset preset = (EditorLayoutPreset)i;
            _commandPaletteItems.Add(new CommandPaletteItem(
                "layout:preset",
                $"Layout: {EditorLayoutManager.GetPresetDisplayName(preset)}",
                "Built-in Docking Layout",
                CommandPaletteCategory.PanelsAndLayouts,
                EditorIcons.LayoutGrid,
                string.Empty,
                payloadIndex: i));
        }

        string[] userLayouts = EditorPreferencesSystem.ListUserLayouts();
        for (int i = 0; i < userLayouts.Length; i++)
        {
            _commandPaletteItems.Add(new CommandPaletteItem(
                "layout:user",
                $"Layout: {userLayouts[i]}",
                "Saved User Layout",
                CommandPaletteCategory.PanelsAndLayouts,
                EditorIcons.Star,
                string.Empty,
                payloadIndex: i,
                payloadString: userLayouts[i]));
        }

        _commandPaletteItems.Add(new CommandPaletteItem("layout:save", "Save Current Layout...", "Layouts", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.Save));
        _commandPaletteItems.Add(new CommandPaletteItem("layout:reset", "Reset Default Layout", "Layouts", CommandPaletteCategory.PanelsAndLayouts, EditorIcons.RotateCcw));

        // 3. Themes, Densities & Rounding
        for (int i = 0; i <= (int)EditorThemePreset.HighContrast; i++)
        {
            EditorThemePreset theme = (EditorThemePreset)i;
            _commandPaletteItems.Add(new CommandPaletteItem(
                "theme:preset",
                $"Theme: {EditorTheme.GetThemeDisplayName(theme)}",
                "Appearance Theme",
                CommandPaletteCategory.Themes,
                EditorIcons.Palette,
                string.Empty,
                payloadIndex: i));
        }

        for (int i = 0; i <= (int)EditorDensityPreset.Comfortable; i++)
        {
            EditorDensityPreset density = (EditorDensityPreset)i;
            _commandPaletteItems.Add(new CommandPaletteItem(
                "density:preset",
                $"Density: {density}",
                "UI Spacing Density",
                CommandPaletteCategory.Themes,
                EditorIcons.SlidersHorizontal,
                string.Empty,
                payloadIndex: i));
        }

        // 4. Current Workspace Scene Objects / UI Widgets
        if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelSearchScratch.Clear();
            _levelWorkspace.CollectHierarchySearchItems(_levelSearchScratch);
            for (int i = 0; i < _levelSearchScratch.Count; i++)
            {
                LevelHierarchySearchItem item = _levelSearchScratch[i];
                _commandPaletteItems.Add(new CommandPaletteItem(
                    "obj:level",
                    item.Name,
                    item.Subtitle,
                    CommandPaletteCategory.SceneObjects,
                    item.Icon,
                    string.Empty,
                    payloadIndex: i));
            }
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Ui)
        {
            _uiSearchScratch.Clear();
            _uiWorkspace.CollectHierarchySearchItems(_uiSearchScratch);
            for (int i = 0; i < _uiSearchScratch.Count; i++)
            {
                UiHierarchySearchItem item = _uiSearchScratch[i];
                _commandPaletteItems.Add(new CommandPaletteItem(
                    "obj:ui",
                    item.Name,
                    $"{item.Kind} · #{item.Id}",
                    CommandPaletteCategory.SceneObjects,
                    item.Icon,
                    string.Empty,
                    payloadIndex: item.Index));
            }
        }
        else
        {
            _commandPaletteItems.Add(new CommandPaletteItem("obj:vfx_tab", "VFX Particle Emitter", "VFX & Look-Dev Tab", CommandPaletteCategory.SceneObjects, EditorIcons.Sparkles, string.Empty, payloadIndex: 0));
            _commandPaletteItems.Add(new CommandPaletteItem("obj:vfx_tab", "Scene Lighting & Shadows", "VFX & Look-Dev Tab", CommandPaletteCategory.SceneObjects, EditorIcons.Sun, string.Empty, payloadIndex: 1));
            _commandPaletteItems.Add(new CommandPaletteItem("obj:vfx_tab", "Post-FX & Tone Mapping", "VFX & Look-Dev Tab", CommandPaletteCategory.SceneObjects, EditorIcons.Palette, string.Empty, payloadIndex: 2));
        }

        // 5. Project Assets
        _assetSearchScratch.Clear();
        _assetBrowser.CollectSearchableAssets(_assetSearchScratch);
        for (int i = 0; i < _assetSearchScratch.Count; i++)
        {
            SearchableAssetInfo asset = _assetSearchScratch[i];
            _commandPaletteItems.Add(new CommandPaletteItem(
                "asset:select",
                asset.FileName,
                $"{asset.CategoryLabel} · {asset.RelativePath}",
                CommandPaletteCategory.Assets,
                asset.Icon,
                string.Empty,
                payloadIndex: asset.ItemIndex,
                payloadString: asset.RelativePath));
        }
    }

    private void ExecuteCommandPaletteItem(
        in CommandPaletteItem item,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        string projectRoot)
    {
        switch (item.Id)
        {
            case "act:save":
                SaveActiveDocument(in world, projectRoot);
                break;

            case "act:save_all":
                SaveAllLevelScenes();
                break;

            case "act:undo":
                PerformUndo(ref world, ref alloc, projectRoot);
                break;

            case "act:redo":
                PerformRedo(ref world, ref alloc, projectRoot);
                break;

            case "act:duplicate":
                PerformDuplicate();
                break;

            case "act:delete":
                PerformDelete();
                break;

            case "act:group_empty":
                if (_activeWorkspace == EditorWorkspaceKind.Level)
                {
                    _levelWorkspace.TryGroupSelectedUnderEmpty(_console);
                }

                break;

            case "act:play":
                StartOrRestartPlay(projectRoot, in world);
                break;

            case "act:stop":
                StopPlay();
                break;

            case "act:pack":
                RunBringPacker(projectRoot);
                break;

            case "act:ws_level":
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                break;

            case "act:ws_ui":
                SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                break;

            case "act:ws_vfx":
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                break;

            case "act:toggle_2d3d":
                if (_activeWorkspace != EditorWorkspaceKind.Level)
                {
                    SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                }

                _levelWorkspace.SetViewportMode(_levelWorkspace.Is2DMode ? LevelViewportMode.View3D : LevelViewportMode.View2D);
                break;

            case "act:focus":
                if (_activeWorkspace == EditorWorkspaceKind.Level)
                {
                    _levelWorkspace.FocusSelected(in world);
                }
                else if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
                {
                    _vfxWorkspace.ResetOrbitCamera();
                }

                break;

            case "act:overlays_menu":
                EditorViewportOverlays.OpenOverlaysMenu();
                break;

            case "act:hot_reload":
                _hotReloadEnabled = !_hotReloadEnabled;
                EditorPreferencesSystem.Current.HotReloadEnabled = _hotReloadEnabled;
                MarkPreferencesModified();
                break;

            case "act:prefs":
                OpenPreferencesPanel();
                break;

            case "act:hist_back":
                NavigateSelectionHistory(forward: false, ref world);
                break;

            case "act:hist_fwd":
                NavigateSelectionHistory(forward: true, ref world);
                break;

            case "panel:toggle_max":
                EditorLayoutManager.ToggleMaximizePanel(ref _layoutState, GetMaximizeTargetPanelTitle());
                break;

            case "panel:hierarchy":
                EditorPreferencesSystem.Current.Panels.Hierarchy = !EditorPreferencesSystem.Current.Panels.Hierarchy;
                if (EditorLayoutManager.HasMaximizedPanel(in _layoutState))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
                break;

            case "panel:viewport":
                EditorPreferencesSystem.Current.Panels.Viewport = !EditorPreferencesSystem.Current.Panels.Viewport;
                if (EditorLayoutManager.HasMaximizedPanel(in _layoutState))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
                break;

            case "panel:inspector":
                EditorPreferencesSystem.Current.Panels.Inspector = !EditorPreferencesSystem.Current.Panels.Inspector;
                if (EditorLayoutManager.HasMaximizedPanel(in _layoutState))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
                break;

            case "panel:assetbrowser":
                EditorPreferencesSystem.Current.Panels.AssetBrowser = !EditorPreferencesSystem.Current.Panels.AssetBrowser;
                if (EditorLayoutManager.HasMaximizedPanel(in _layoutState))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
                break;

            case "panel:console":
                EditorPreferencesSystem.Current.Panels.Console = true;
                if (EditorLayoutManager.HasMaximizedPanel(in _layoutState) &&
                    !EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Console))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                _focusConsoleNextFrame = true;
                MarkPreferencesModified();
                break;

            case "panel:preferences":
                OpenPreferencesPanel();
                break;

            case "layout:preset":
                if (item.PayloadIndex >= 0 && item.PayloadIndex <= (int)EditorLayoutPreset.FocusedViewport)
                {
                    EditorLayoutPreset preset = (EditorLayoutPreset)item.PayloadIndex;
                    EditorLayoutManager.RequestBuiltInPreset(ref _layoutState, preset);
                    EditorPreferencesSystem.Current.ActiveLayoutPreset = preset;
                    EditorPreferencesSystem.Current.ActiveLayoutName = EditorLayoutManager.GetPresetDisplayName(preset);
                    MarkPreferencesModified();
                }

                break;

            case "layout:user":
                if (!string.IsNullOrWhiteSpace(item.PayloadString))
                {
                    EditorLayoutManager.RequestUserLayout(ref _layoutState, item.PayloadString);
                    EditorPreferencesSystem.Current.ActiveLayoutName = item.PayloadString;
                    MarkPreferencesModified();
                }

                break;

            case "layout:save":
                _layoutState.OpenSaveLayoutModalRequested = true;
                break;

            case "layout:reset":
                EditorLayoutManager.ResetToDefault(
                    ref _layoutState,
                    ref EditorPreferencesSystem.Current,
                    _lastDockSpaceId,
                    _lastDockPos,
                    _lastDockSize);
                MarkPreferencesModified();
                break;

            case "theme:preset":
                if (item.PayloadIndex >= 0 && item.PayloadIndex <= (int)EditorThemePreset.HighContrast)
                {
                    EditorPreferencesSystem.Current.Theme = (EditorThemePreset)item.PayloadIndex;
                    _themeDirty = true;
                    MarkPreferencesModified();
                }

                break;

            case "density:preset":
                if (item.PayloadIndex >= 0 && item.PayloadIndex <= (int)EditorDensityPreset.Comfortable)
                {
                    EditorPreferencesSystem.Current.Density = (EditorDensityPreset)item.PayloadIndex;
                    _themeDirty = true;
                    MarkPreferencesModified();
                }

                break;

            case "obj:level":
                if ((uint)item.PayloadIndex < (uint)_levelSearchScratch.Count)
                {
                    LevelHierarchySearchItem hit = _levelSearchScratch[item.PayloadIndex];
                    EditorSelectionHistoryEntry entry = new(
                        $"level:{hit.SceneIndex}:{(int)hit.Kind}:{hit.Index}",
                        hit.Name,
                        workspace: (int)EditorWorkspaceKind.Level,
                        kind: (int)hit.Kind,
                        index: hit.Index,
                        subIndex: hit.SceneIndex);
                    if (_levelWorkspace.TrySelectByHistoryEntry(in entry))
                    {
                        _levelWorkspace.FocusSelected(in world);
                    }
                }

                break;

            case "obj:ui":
                if (item.PayloadIndex >= 0)
                {
                    EditorSelectionHistoryEntry entry = new(
                        $"ui:{item.PayloadIndex}",
                        item.Title,
                        workspace: (int)EditorWorkspaceKind.Ui,
                        kind: 0,
                        index: item.PayloadIndex,
                        subIndex: 0);
                    _uiWorkspace.TrySelectByHistoryEntry(in entry);
                }

                break;

            case "obj:vfx_tab":
                if (item.PayloadIndex == 1)
                {
                    _vfxWorkspace.SelectLookTab();
                }
                else if (item.PayloadIndex == 2)
                {
                    _vfxWorkspace.SelectPostFxTab();
                }
                else
                {
                    _vfxWorkspace.SelectVfxTab();
                }

                break;

            case "asset:select":
                if (!string.IsNullOrWhiteSpace(item.PayloadString))
                {
                    EditorPreferencesSystem.Current.Panels.AssetBrowser = true;
                    if (EditorLayoutManager.HasMaximizedPanel(in _layoutState) &&
                        !EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.AssetBrowser))
                    {
                        EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                    }

                    if (_assetBrowser.TrySelectAssetByPath(item.PayloadString, out ProjectAssetItem selectedAsset))
                    {
                        if (IsSupportedAuthoringExtension(selectedAsset.FullPath))
                        {
                            RequestGuardedAction(
                                PendingDestructiveActionKind.OpenDocument,
                                ref world,
                                ref alloc,
                                projectRoot,
                                targetPath: selectedAsset.FullPath);
                        }
                        else
                        {
                            _console.Info($"Revealed asset in Asset Browser: '{selectedAsset.RelativePath}'.");
                        }
                    }
                }

                break;
        }
    }

    private void TrackSelectionHistory()
    {
        bool hasEntry = TryGetActiveWorkspaceSelectionEntry(out EditorSelectionHistoryEntry current);
        if (_suppressSelectionHistoryRecord)
        {
            _suppressSelectionHistoryRecord = false;
            _hasLastSelectionEntry = hasEntry;
            _lastSelectionEntry = current;
            return;
        }

        if (!hasEntry)
        {
            return;
        }

        if (!_hasLastSelectionEntry || !_lastSelectionEntry.EqualsEntry(in current))
        {
            _hasLastSelectionEntry = true;
            _lastSelectionEntry = current;
            _selectionHistory.Push(in current);
        }
    }

    private bool TryGetActiveWorkspaceSelectionEntry(out EditorSelectionHistoryEntry entry)
    {
        return _activeWorkspace switch
        {
            EditorWorkspaceKind.Level => _levelWorkspace.TryGetCurrentSelectionEntry(out entry),
            EditorWorkspaceKind.Ui => _uiWorkspace.TryGetCurrentSelectionEntry(out entry),
            _ => _vfxWorkspace.TryGetCurrentSelectionEntry(out entry),
        };
    }

    private void NavigateSelectionHistory(bool forward, ref EngineWorld world)
    {
        EditorSelectionHistoryEntry target;
        bool ok = forward
            ? _selectionHistory.GoForward(out target)
            : _selectionHistory.GoBack(out target);
        if (!ok)
        {
            return;
        }

        _suppressSelectionHistoryRecord = true;
        EditorWorkspaceKind targetWs = target.Workspace switch
        {
            0 => EditorWorkspaceKind.VfxLook,
            2 => EditorWorkspaceKind.Ui,
            _ => EditorWorkspaceKind.Level,
        };

        if (_activeWorkspace != targetWs)
        {
            SwitchWorkspace(targetWs, ref world);
        }

        bool selected = targetWs switch
        {
            EditorWorkspaceKind.Level => _levelWorkspace.TrySelectByHistoryEntry(in target),
            EditorWorkspaceKind.Ui => _uiWorkspace.TrySelectByHistoryEntry(in target),
            _ => _vfxWorkspace.TrySelectByHistoryEntry(in target),
        };

        if (selected)
        {
            _hasLastSelectionEntry = true;
            _lastSelectionEntry = target;
        }
    }

    private void UpdateFocusedPanelTracking()
    {
        ImGuiContextPtr ctx = ImGui.GetCurrentContext();
        if (ctx.Handle == null)
        {
            return;
        }

        string? navTitle = MatchPanelWindow(ctx.NavWindow);
        if (navTitle != null)
        {
            EditorLayoutManager.TrackFocusedPanel(ref _layoutState, navTitle);
        }
    }

    private string? GetMaximizeTargetPanelTitle()
    {
        ImGuiContextPtr ctx = ImGui.GetCurrentContext();
        if (ctx.Handle != null)
        {
            string? hoveredTitle = MatchPanelWindow(ctx.HoveredWindow);
            if (hoveredTitle != null)
            {
                return hoveredTitle;
            }

            string? navTitle = MatchPanelWindow(ctx.NavWindow);
            if (navTitle != null)
            {
                return navTitle;
            }
        }

        return _layoutState.LastFocusedPanelTitle;
    }

    private static string? MatchPanelWindow(ImGuiWindowPtr window)
    {
        if (window.Handle == null)
        {
            return null;
        }

        ImGuiWindowPtr root = window.RootWindow;
        if (root.Handle == null)
        {
            root = window;
        }

        for (int i = 0; i < s_trackedPanelTitles.Length; i++)
        {
            ImGuiWindowPtr candidate = ImGuiP.FindWindowByName(s_trackedPanelTitles[i]);
            if (candidate.Handle != null && candidate.Handle == root.Handle)
            {
                return s_trackedPanelTitles[i];
            }
        }

        return null;
    }

    private bool CanActiveWorkspaceUndo() => _activeWorkspace switch
    {
        EditorWorkspaceKind.VfxLook => _vfxWorkspace.IsLookTabActive ? _vfxWorkspace.LookDoc.Undo.CanUndo : _vfxWorkspace.VfxDoc.Undo.CanUndo,
        EditorWorkspaceKind.Level => _levelWorkspace.TargetScene.Doc.Undo.CanUndo,
        _ => _uiWorkspace.Doc.Undo.CanUndo,
    };

    private bool CanActiveWorkspaceRedo() => _activeWorkspace switch
    {
        EditorWorkspaceKind.VfxLook => _vfxWorkspace.IsLookTabActive ? _vfxWorkspace.LookDoc.Undo.CanRedo : _vfxWorkspace.VfxDoc.Undo.CanRedo,
        EditorWorkspaceKind.Level => _levelWorkspace.TargetScene.Doc.Undo.CanRedo,
        _ => _uiWorkspace.Doc.Undo.CanRedo,
    };

    private bool IsActiveDocumentDirty()
    {
        if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            return _vfxWorkspace.VfxDoc.IsDirty || _vfxWorkspace.LookDoc.IsDirty;
        }

        if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
            {
                if (_levelWorkspace.Scenes[i].Doc.IsDirty)
                {
                    return true;
                }
            }

            return false;
        }

        return _uiWorkspace.Doc.IsDirty;
    }

    private void DrawActiveWorkspacePanels(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot, float dt)
    {
        ref EditorPanelVisibility panels = ref EditorPreferencesSystem.Current.Panels;

        // 1. Left Hierarchy panel (closable & maximizable)
        if (EditorLayoutManager.ShouldRenderPanel(in _layoutState, EditorPanels.Hierarchy, panels.Hierarchy))
        {
            ImGuiWindowFlags hierFlags = EditorLayoutManager.PreparePanelWindow(in _layoutState, EditorPanels.Hierarchy, _lastDockPos, _lastDockSize);
            bool prevOpen = panels.Hierarchy;
            if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
            {
                _vfxWorkspace.DrawHierarchyPanel(ref world, projectRoot, ref alloc, _stageAssets, _console, ref panels.Hierarchy, hierFlags);
            }
            else if (_activeWorkspace == EditorWorkspaceKind.Level)
            {
                LevelHierarchyAction hierAction = _levelWorkspace.DrawHierarchyPanel(_console, ref panels.Hierarchy, hierFlags);
                HandleLevelHierarchyAction(hierAction, ref world, ref alloc, projectRoot);
            }
            else
            {
                _uiWorkspace.DrawHierarchyPanel(_console, ref panels.Hierarchy, hierFlags);
            }

            if (prevOpen != panels.Hierarchy)
            {
                if (!panels.Hierarchy && EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Hierarchy))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
            }
        }

        // 2. Center Live Bring Engine Viewport (full edge-to-edge canvas with Unity 7 floating translucent overlays)
        if (EditorLayoutManager.ShouldRenderPanel(in _layoutState, EditorPanels.Viewport, panels.Viewport))
        {
            ImGuiWindowFlags vpFlags = EditorLayoutManager.PreparePanelWindow(in _layoutState, EditorPanels.Viewport, _lastDockPos, _lastDockSize);
            bool prevOpen = panels.Viewport;

            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, EditorTheme.BgCanvas);
            if (ImGui.Begin(EditorPanels.Viewport, ref panels.Viewport, vpFlags))
            {
                if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
                {
                    EditorLayoutManager.TrackFocusedPanel(ref _layoutState, EditorPanels.Viewport);
                }

                Vector2 avail = ImGui.GetContentRegionAvail();
                float availW = Math.Max(64f, avail.X);
                float availH = Math.Max(64f, avail.Y);

                Vector2 drawSize = new Vector2(availW, availH);
                if (_activeWorkspace == EditorWorkspaceKind.Ui)
                {
                    float padW = Math.Max(64f, availW - 24f);
                    float padH = Math.Max(64f, availH - 24f);
                    float targetAspect = (float)_uiWorkspace.CanvasWidth / Math.Max(1, _uiWorkspace.CanvasHeight);
                    float availAspect = padW / padH;
                    if (availAspect > targetAspect)
                    {
                        drawSize = new Vector2(padH * targetAspect, padH);
                    }
                    else
                    {
                        drawSize = new Vector2(padW, padW / targetAspect);
                    }

                    Vector2 cursor = ImGui.GetCursorPos();
                    ImGui.SetCursorPos(cursor + (new Vector2(availW, availH) - drawSize) * 0.5f);
                }
                else
                {
                    ImGuiIOPtr io = ImGui.GetIO();
                    _viewportRenderWidth = (uint)Math.Clamp((int)(drawSize.X * io.DisplayFramebufferScale.X), 64, 4096);
                    _viewportRenderHeight = (uint)Math.Clamp((int)(drawSize.Y * io.DisplayFramebufferScale.Y), 64, 4096);
                }

                Vector2 imgMin = ImGui.GetCursorScreenPos();
                ImGui.Image(ImGuiSdl3GpuRenderer.MakeTextureRef(ImGuiSdl3GpuRenderer.ViewportTextureId), drawSize);
                bool hovered = ImGui.IsItemHovered();

                if (_activeWorkspace == EditorWorkspaceKind.Ui)
                {
                    ImGui.GetWindowDrawList().AddRect(
                        imgMin - new Vector2(1f, 1f),
                        imgMin + drawSize + new Vector2(1f, 1f),
                        EditorTheme.ColorU32(EditorTheme.BorderLight, 0.65f),
                        0f,
                        ImDrawFlags.None,
                        1f);
                }

                _lastViewportMin = imgMin;
                _lastViewportSize = drawSize;

                if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
                {
                    _vfxWorkspace.DrawViewportOverlay(ref world, projectRoot, ref alloc, _stageAssets, _console, imgMin, drawSize);
                    bool effectiveHovered = hovered && !EditorViewportOverlays.IsOverlayHovered && !EditorViewportOverlays.IsAnyOverlayActive;
                    _lastViewportHovered = effectiveHovered;
                    _vfxWorkspace.HandleViewportCameraInput(effectiveHovered);
                }
                else if (_activeWorkspace == EditorWorkspaceKind.Level)
                {
                    _levelWorkspace.HandleViewportInputAndOverlay(ref world, imgMin, drawSize, hovered, dt);
                    _lastViewportHovered = hovered && !EditorViewportOverlays.IsOverlayHovered && !EditorViewportOverlays.IsAnyOverlayActive;
                }
                else
                {
                    _uiWorkspace.HandleViewportSelectionAndOverlay(imgMin, drawSize, hovered);
                    _lastViewportHovered = hovered && !EditorViewportOverlays.IsOverlayHovered && !EditorViewportOverlays.IsAnyOverlayActive;
                }
            }
            else
            {
                _lastViewportHovered = false;
            }

            ImGui.End();
            ImGui.PopStyleColor();
            ImGui.PopStyleVar();

            if (prevOpen != panels.Viewport)
            {
                if (!panels.Viewport && EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Viewport))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
            }
        }
        else
        {
            _lastViewportHovered = false;
        }

        // 3. Right Inspector panel (closable & maximizable)
        if (EditorLayoutManager.ShouldRenderPanel(in _layoutState, EditorPanels.Inspector, panels.Inspector))
        {
            ImGuiWindowFlags inspFlags = EditorLayoutManager.PreparePanelWindow(in _layoutState, EditorPanels.Inspector, _lastDockPos, _lastDockSize);
            bool prevOpen = panels.Inspector;
            if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
            {
                _vfxWorkspace.DrawInspectorPanel(ref world, projectRoot, ref alloc, _stageAssets, ref panels.Inspector, _assetBrowser, inspFlags);
            }
            else if (_activeWorkspace == EditorWorkspaceKind.Level)
            {
                LevelInspectorAction inspAction = _levelWorkspace.DrawInspectorPanel(
                    ref world,
                    ref panels.Inspector,
                    _console,
                    _assetBrowser,
                    inspFlags);
                HandleLevelInspectorAction(inspAction, ref world, ref alloc, projectRoot);
            }
            else
            {
                _uiWorkspace.DrawInspectorPanel(in world, ref panels.Inspector, _assetBrowser, inspFlags);
            }

            if (prevOpen != panels.Inspector)
            {
                if (!panels.Inspector && EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Inspector))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
            }
        }
    }

    internal void ApplyStartupWorkspace(ref EngineWorld world)
    {
        SwitchWorkspace(_options.ExplicitWorkspace ? _options.InitialWorkspace : _activeWorkspace, ref world);
    }

    private void SwitchWorkspace(EditorWorkspaceKind target, ref EngineWorld world)
    {
        _activeWorkspace = target;
        _vfxWorkspace.SetActive(ref world, target == EditorWorkspaceKind.VfxLook);
        _levelWorkspace.SetActive(ref world, target == EditorWorkspaceKind.Level);
        _uiWorkspace.SetActive(ref world, target == EditorWorkspaceKind.Ui);
    }

    internal static bool IsPrimaryShortcutModifierDown(bool isMacOs, bool keyCtrl, bool keySuper)
    {
        return isMacOs ? (keySuper || keyCtrl) : keyCtrl;
    }

    internal static bool ShouldSuppressUndoRedoShortcuts(bool wantTextInput, bool uiWantsOsTextInput)
    {
        return wantTextInput || uiWantsOsTextInput;
    }

    internal static bool ShouldSuppressDeleteDuplicateShortcuts(
        bool wantTextInput,
        bool uiWantsOsTextInput,
        bool uiPreviewActive,
        bool viewportHovered)
    {
        return wantTextInput || uiWantsOsTextInput || (uiPreviewActive && viewportHovered);
    }

    private void HandleGlobalShortcuts(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        bool primaryMod = IsPrimaryShortcutModifierDown(OperatingSystem.IsMacOS(), io.KeyCtrl, io.KeySuper);

        // Ctrl+K / Ctrl+P toggles Command Palette even while its search input is focused
        if (primaryMod && !io.KeyAlt && !io.KeyShift && (ImGui.IsKeyPressed(ImGuiKey.K) || ImGui.IsKeyPressed(ImGuiKey.P)))
        {
            EditorCommandPalette.Toggle(ref _commandPaletteState);
            return;
        }

        // Command Palette owns keyboard focus while open
        if (_commandPaletteState.IsOpen)
        {
            return;
        }

        bool uiPreviewActive = _activeWorkspace == EditorWorkspaceKind.Ui && _uiWorkspace.InteractivePreview;
        bool suppressTextHotkeys = ShouldSuppressUndoRedoShortcuts(io.WantTextInput, _uiWorkspace.WantsOsTextInput);
        bool suppressDeleteDuplicate = ShouldSuppressDeleteDuplicateShortcuts(
            io.WantTextInput,
            _uiWorkspace.WantsOsTextInput,
            uiPreviewActive,
            _lastViewportHovered);

        if (primaryMod && !io.KeyAlt && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Comma))
        {
            if (EditorPreferencesSystem.Current.Panels.Preferences)
            {
                EditorPreferencesSystem.Current.Panels.Preferences = false;
                if (EditorLayoutManager.IsPanelMaximized(in _layoutState, EditorPanels.Preferences))
                {
                    EditorLayoutManager.RestoreMaximizedPanel(ref _layoutState);
                }

                MarkPreferencesModified();
            }
            else
            {
                OpenPreferencesPanel();
            }

            return;
        }

        if (!primaryMod && !io.KeyAlt && io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Space) && !suppressTextHotkeys)
        {
            EditorLayoutManager.ToggleMaximizePanel(ref _layoutState, GetMaximizeTargetPanelTitle());
            return;
        }

        if (!primaryMod &&
            !io.KeyAlt &&
            !io.KeyShift &&
            ImGui.IsKeyPressed(ImGuiKey.GraveAccent) &&
            !suppressTextHotkeys &&
            !ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
        {
            EditorViewportOverlays.OpenOverlaysMenu();
            return;
        }

        if (primaryMod && io.KeyShift && !io.KeyAlt && ImGui.IsKeyPressed(ImGuiKey.G) && !suppressTextHotkeys)
        {
            if (_activeWorkspace == EditorWorkspaceKind.Level)
            {
                _levelWorkspace.TryGroupSelectedUnderEmpty(_console);
            }

            return;
        }

        if (primaryMod && io.KeyShift && !io.KeyAlt && ImGui.IsKeyPressed(ImGuiKey.LeftBracket) && !suppressTextHotkeys)
        {
            NavigateSelectionHistory(forward: false, ref world);
            return;
        }

        if (primaryMod && io.KeyShift && !io.KeyAlt && ImGui.IsKeyPressed(ImGuiKey.RightBracket) && !suppressTextHotkeys)
        {
            NavigateSelectionHistory(forward: true, ref world);
            return;
        }

        if (!primaryMod && !io.KeyAlt && io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.F5))
        {
            if (_playController.IsActive || _pendingPlayAfterPack)
            {
                StopPlay();
            }
        }
        else if (!primaryMod && !io.KeyAlt && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.F5))
        {
            StartOrRestartPlay(projectRoot, in world);
        }
        else if (primaryMod && io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.S))
        {
            if (_activeWorkspace == EditorWorkspaceKind.Level)
            {
                SaveAllLevelScenes();
            }
        }
        else if (primaryMod && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.S))
        {
            SaveActiveDocument(in world, projectRoot);
        }
        else if (primaryMod && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Z) && !suppressTextHotkeys)
        {
            PerformUndo(ref world, ref alloc, projectRoot);
        }
        else if (((primaryMod && ImGui.IsKeyPressed(ImGuiKey.Y)) || (primaryMod && io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Z))) && !suppressTextHotkeys)
        {
            PerformRedo(ref world, ref alloc, projectRoot);
        }
        else if (primaryMod && ImGui.IsKeyPressed(ImGuiKey.D) && !suppressDeleteDuplicate)
        {
            PerformDuplicate();
        }
        else if (ImGui.IsKeyPressed(ImGuiKey.Delete) && !suppressDeleteDuplicate)
        {
            PerformDelete();
        }
    }

    private void PerformUndo(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        bool ok = _activeWorkspace switch
        {
            EditorWorkspaceKind.VfxLook => _vfxWorkspace.TryUndo(ref world, projectRoot, ref alloc, _stageAssets),
            EditorWorkspaceKind.Level => _levelWorkspace.TryUndo(),
            EditorWorkspaceKind.Ui => _uiWorkspace.TryUndo(),
            _ => false,
        };
        if (ok)
        {
            _console.Info("Undo applied.");
        }
    }

    private void PerformRedo(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        bool ok = _activeWorkspace switch
        {
            EditorWorkspaceKind.VfxLook => _vfxWorkspace.TryRedo(ref world, projectRoot, ref alloc, _stageAssets),
            EditorWorkspaceKind.Level => _levelWorkspace.TryRedo(),
            EditorWorkspaceKind.Ui => _uiWorkspace.TryRedo(),
            _ => false,
        };
        if (ok)
        {
            _console.Info("Redo applied.");
        }
    }

    private void PerformDuplicate()
    {
        if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelWorkspace.DuplicateSelected(_console);
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Ui)
        {
            _uiWorkspace.DuplicateSelected(_console);
        }
    }

    private void PerformDelete()
    {
        if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelWorkspace.DeleteSelected(_console);
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Ui)
        {
            _uiWorkspace.DeleteSelected(_console);
        }
    }

    internal void SaveActiveDocument(in EngineWorld world, string? projectRoot = null)
    {
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _assetBrowser.ProjectRoot;
        string err;
        if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            if (_vfxWorkspace.IsLookTabActive)
            {
                if (_vfxWorkspace.VfxDoc.IsDirty && !string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath))
                {
                    if (_vfxWorkspace.VfxDoc.Save(out err))
                    {
                        RecordInternalSave(_vfxWorkspace.VfxDoc.FilePath);
                        _console.Info($"Saved VFX preset: '{_vfxWorkspace.VfxDoc.FilePath}'");
                        OnVfxPresetSaved(_vfxWorkspace.VfxDoc.FilePath, effectiveRoot);
                    }
                    else
                    {
                        _console.Error($"Save VFX failed: {err}");
                    }
                }

                if (string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath))
                {
                    BeginSaveAs("look", effectiveRoot);
                }
                else if (_vfxWorkspace.LookDoc.Save(out err))
                {
                    RecordInternalSave(_vfxWorkspace.LookDoc.FilePath);
                    _console.Info($"Saved Look preset: '{_vfxWorkspace.LookDoc.FilePath}'");
                    OnLookPresetSaved(_vfxWorkspace.LookDoc.FilePath, effectiveRoot, in world);
                }
                else
                {
                    _console.Error($"Save Look failed: {err}");
                }
            }
            else
            {
                if (_vfxWorkspace.LookDoc.IsDirty && !string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath))
                {
                    if (_vfxWorkspace.LookDoc.Save(out err))
                    {
                        RecordInternalSave(_vfxWorkspace.LookDoc.FilePath);
                        _console.Info($"Saved Look preset: '{_vfxWorkspace.LookDoc.FilePath}'");
                        OnLookPresetSaved(_vfxWorkspace.LookDoc.FilePath, effectiveRoot, in world);
                    }
                    else
                    {
                        _console.Error($"Save Look failed: {err}");
                    }
                }

                if (string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath))
                {
                    BeginSaveAs("vfx", effectiveRoot);
                }
                else if (_vfxWorkspace.VfxDoc.Save(out err))
                {
                    RecordInternalSave(_vfxWorkspace.VfxDoc.FilePath);
                    _console.Info($"Saved VFX preset: '{_vfxWorkspace.VfxDoc.FilePath}'");
                    OnVfxPresetSaved(_vfxWorkspace.VfxDoc.FilePath, effectiveRoot);
                }
                else
                {
                    _console.Error($"Save VFX failed: {err}");
                }
            }
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            SaveLevelScene(_levelWorkspace.TargetSceneIndex);
        }
        else
        {
            if (string.IsNullOrEmpty(_uiWorkspace.Doc.FilePath))
            {
                BeginSaveAs("ui", effectiveRoot);
            }
            else if (_uiWorkspace.Doc.Save(out err))
            {
                RecordInternalSave(_uiWorkspace.Doc.FilePath);
                _console.Info($"Saved UI Layout: '{_uiWorkspace.Doc.FilePath}'");
            }
            else
            {
                _console.Error($"Save UI Layout failed: {err}");
            }
        }
    }

    private bool SaveLevelScene(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_levelWorkspace.Scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _levelWorkspace.Scenes[sceneIndex];
        if (string.IsNullOrEmpty(slot.Doc.FilePath))
        {
            BeginSaveAsLevelScene(sceneIndex, _assetBrowser.ProjectRoot);
            return false;
        }

        if (slot.Doc.Save(out string err))
        {
            RecordInternalSave(slot.Doc.FilePath);
            _console.Info($"Saved Level: '{slot.Doc.FilePath}'");
            return true;
        }

        _console.Error($"Save Level failed: {err}");
        return false;
    }

    private void SaveAllLevelScenes()
    {
        _quitAfterSaveAll = false;
        _pendingSaveAsQueue.Clear();
        int savedCount = 0;

        for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
        {
            LevelSceneSlot slot = _levelWorkspace.Scenes[i];
            if (!slot.Doc.IsDirty)
            {
                continue;
            }

            if (string.IsNullOrEmpty(slot.Doc.FilePath))
            {
                _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("level_slot", slot));
                continue;
            }

            if (slot.Doc.Save(out string err))
            {
                RecordInternalSave(slot.Doc.FilePath);
                savedCount++;
                _console.Info($"Saved Level: '{slot.Doc.FilePath}'");
            }
            else
            {
                _console.Error($"Save Level failed for '{slot.Doc.DisplayName}': {err}");
            }
        }

        if (savedCount > 0)
        {
            _assetBrowser.Refresh();
        }

        if (_pendingSaveAsQueue.Count > 0)
        {
            int queuedTotal = _pendingSaveAsQueue.Count;
            if (TryPromptNextPendingSaveAs(_assetBrowser.ProjectRoot) && _saveAsSceneSlot != null)
            {
                _console.Info($"Prompting Save As for {queuedTotal} unsaved scene(s), starting with '{_saveAsSceneSlot.Doc.DisplayName}' (saved {savedCount} pathed scene(s)).");
            }
        }
        else if (savedCount > 0)
        {
            _console.Info($"Saved all dirty scenes ({savedCount} file(s)).");
        }
        else
        {
            _console.Info("All open scenes are already clean.");
        }
    }

    internal static string GetDefaultSaveAsPath(string projectRoot, string target, string displayName)
    {
        string subDir = target switch
        {
            "vfx" => Path.Combine("assets", "vfx"),
            "look" => Path.Combine("assets", "looks"),
            "ui" => Path.Combine("assets", "ui"),
            "level" or "level_slot" => Path.Combine("assets", "scenes"),
            _ => "assets",
        };
        return Path.Combine(projectRoot, subDir, displayName);
    }

    internal static bool TryResolveSaveAsFilePath(string projectRoot, string path, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Output file path cannot be empty.";
            return false;
        }

        try
        {
            string trimmed = path.Trim();
            string candidate = Path.IsPathRooted(trimmed)
                ? trimmed
                : Path.Combine(projectRoot, trimmed);
            fullPath = Path.GetFullPath(candidate);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid file path '{path}': {ex.Message}";
            return false;
        }
    }

    private void BeginSaveAs(string target, string projectRoot, bool clearPendingQueue = true)
    {
        if (clearPendingQueue)
        {
            _quitAfterSaveAll = false;
            _executePendingActionAfterSave = false;
            _pendingAction = default;
            _pendingSaveAsQueue.Clear();
        }

        if (target == "level" || (target == "active" && _activeWorkspace == EditorWorkspaceKind.Level))
        {
            BeginSaveAsLevelScene(_levelWorkspace.TargetSceneIndex, projectRoot, clearPendingQueue);
            return;
        }

        _saveAsTarget = target;
        _saveAsSceneSlot = null;
        string defaultFile = target switch
        {
            "vfx" => _vfxWorkspace.VfxDoc.FilePath ?? GetDefaultSaveAsPath(projectRoot, "vfx", _vfxWorkspace.VfxDoc.DisplayName),
            "look" => _vfxWorkspace.LookDoc.FilePath ?? GetDefaultSaveAsPath(projectRoot, "look", _vfxWorkspace.LookDoc.DisplayName),
            "ui" => _uiWorkspace.Doc.FilePath ?? GetDefaultSaveAsPath(projectRoot, "ui", _uiWorkspace.Doc.DisplayName),
            _ => _activeWorkspace switch
            {
                EditorWorkspaceKind.VfxLook => _vfxWorkspace.IsLookTabActive
                    ? (_vfxWorkspace.LookDoc.FilePath ?? GetDefaultSaveAsPath(projectRoot, "look", _vfxWorkspace.LookDoc.DisplayName))
                    : (_vfxWorkspace.VfxDoc.FilePath ?? GetDefaultSaveAsPath(projectRoot, "vfx", _vfxWorkspace.VfxDoc.DisplayName)),
                _ => _uiWorkspace.Doc.FilePath ?? GetDefaultSaveAsPath(projectRoot, "ui", _uiWorkspace.Doc.DisplayName),
            },
        };
        _modalFilePath = defaultFile;
        _saveAsModal = true;
    }

    private void BeginSaveAsLevelScene(int sceneIndex, string projectRoot, bool clearPendingQueue = true)
    {
        if (clearPendingQueue)
        {
            _quitAfterSaveAll = false;
            _executePendingActionAfterSave = false;
            _pendingAction = default;
            _pendingSaveAsQueue.Clear();
        }

        if ((uint)sceneIndex >= (uint)_levelWorkspace.Scenes.Count)
        {
            return;
        }

        BeginSaveAsLevelSceneSlot(_levelWorkspace.Scenes[sceneIndex], projectRoot);
    }

    private void BeginSaveAsLevelSceneSlot(LevelSceneSlot slot, string projectRoot)
    {
        _saveAsTarget = "level_slot";
        _saveAsSceneSlot = slot;
        _modalFilePath = slot.Doc.FilePath ?? GetDefaultSaveAsPath(projectRoot, "level_slot", slot.Doc.DisplayName);
        _saveAsModal = true;
    }

    private bool TryPromptNextPendingSaveAs(string projectRoot)
    {
        while (_pendingSaveAsQueue.Count > 0)
        {
            PendingSaveAsEntry next = _pendingSaveAsQueue.Dequeue();
            if (next.Target == "level_slot")
            {
                if (next.SceneSlot == null ||
                    !_levelWorkspace.ContainsSceneSlot(next.SceneSlot) ||
                    !next.SceneSlot.Doc.IsDirty ||
                    !string.IsNullOrEmpty(next.SceneSlot.Doc.FilePath))
                {
                    continue;
                }

                BeginSaveAsLevelSceneSlot(next.SceneSlot, projectRoot);
                return true;
            }

            if (next.Target == "vfx")
            {
                if (!_vfxWorkspace.VfxDoc.IsDirty || !string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath))
                {
                    continue;
                }

                BeginSaveAs("vfx", projectRoot, clearPendingQueue: false);
                return true;
            }

            if (next.Target == "look")
            {
                if (!_vfxWorkspace.LookDoc.IsDirty || !string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath))
                {
                    continue;
                }

                BeginSaveAs("look", projectRoot, clearPendingQueue: false);
                return true;
            }

            if (next.Target == "ui")
            {
                if (!_uiWorkspace.Doc.IsDirty || !string.IsNullOrEmpty(_uiWorkspace.Doc.FilePath))
                {
                    continue;
                }

                BeginSaveAs("ui", projectRoot, clearPendingQueue: false);
                return true;
            }
        }

        return false;
    }

    internal bool HasAnyUnsavedChanges()
    {
        if (_vfxWorkspace.VfxDoc.IsDirty || _vfxWorkspace.LookDoc.IsDirty || _uiWorkspace.Doc.IsDirty)
        {
            return true;
        }

        if (_spriteSliceEditor.HasUnsavedChanges)
        {
            return true;
        }

        for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
        {
            if (_levelWorkspace.Scenes[i].Doc.IsDirty)
            {
                return true;
            }
        }

        return false;
    }

    internal List<string> GetUnsavedDocumentLabels()
    {
        var labels = new List<string>(8);
        for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
        {
            LevelDocument doc = _levelWorkspace.Scenes[i].Doc;
            if (doc.IsDirty)
            {
                string suffix = string.IsNullOrEmpty(doc.FilePath) ? " (new file)" : string.Empty;
                labels.Add($"Level: {doc.DisplayName}{suffix}");
            }
        }

        if (_vfxWorkspace.VfxDoc.IsDirty)
        {
            string suffix = string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath) ? " (new file)" : string.Empty;
            labels.Add($"VFX Preset: {_vfxWorkspace.VfxDoc.DisplayName}{suffix}");
        }

        if (_vfxWorkspace.LookDoc.IsDirty)
        {
            string suffix = string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath) ? " (new file)" : string.Empty;
            labels.Add($"Look Preset: {_vfxWorkspace.LookDoc.DisplayName}{suffix}");
        }

        if (_uiWorkspace.Doc.IsDirty)
        {
            string suffix = string.IsNullOrEmpty(_uiWorkspace.Doc.FilePath) ? " (new file)" : string.Empty;
            labels.Add($"UI Layout: {_uiWorkspace.Doc.DisplayName}{suffix}");
        }

        if (_spriteSliceEditor.HasUnsavedChanges)
        {
            labels.Add(_spriteSliceEditor.DisplayTargetLabel);
        }

        return labels;
    }

    internal void RequestQuit()
    {
        _pendingPlayAfterPack = false;
        _confirmActionModal = false;
        _executePendingActionAfterSave = false;
        _pendingAction = default;

        if (!HasAnyUnsavedChanges())
        {
            _quitAfterSaveAll = false;
            _confirmQuitModal = false;
            _quitRequested = true;
            return;
        }

        if (_spriteSliceEditor.IsOpen)
        {
            _spriteSliceEditor.SuspendForExternalModal();
        }

        _saveAsModal = false;
        _confirmQuitModal = true;
    }

    internal void DiscardChangesAndQuit()
    {
        _pendingPlayAfterPack = false;
        _confirmQuitModal = false;
        _confirmActionModal = false;
        _quitAfterSaveAll = false;
        _executePendingActionAfterSave = false;
        _pendingAction = default;
        _pendingSaveAsQueue.Clear();
        _saveAsSceneSlot = null;
        _saveAsModal = false;
        _spriteSliceEditor.CloseDiscard();
        _quitRequested = true;
    }

    internal void CancelQuit()
    {
        _confirmQuitModal = false;
        _quitAfterSaveAll = false;
        _pendingSaveAsQueue.Clear();
        _saveAsSceneSlot = null;
        _saveAsModal = false;
        _spriteSliceEditor.ResumeFromExternalModal();
    }

    internal bool BeginSaveAllAndQuit(string projectRoot)
    {
        EngineWorld emptyWorld = default;
        return BeginSaveAllAndQuit(projectRoot, ref emptyWorld);
    }

    internal bool BeginSaveAllAndQuit(string projectRoot, ref EngineWorld world)
    {
        _pendingPlayAfterPack = false;
        _confirmQuitModal = false;
        _confirmActionModal = false;
        _executePendingActionAfterSave = false;
        _pendingAction = default;
        _pendingSaveAsQueue.Clear();
        _quitAfterSaveAll = true;
        int savedCount = 0;
        bool anyFailed = false;

        if (_spriteSliceEditor.HasUnsavedChanges)
        {
            if (_spriteSliceEditor.TrySaveCurrent(_console))
            {
                RecordInternalSave(_spriteSliceEditor.PackJsonPath);
                _assetBrowser.Refresh();
                _stageAssets.RefreshProjectIndex(projectRoot, ref world, reloadLoadedAssets: false);
                _stageAssets.LogPendingIndexWarnings(_console);
                _levelWorkspace.MarkSceneDirty();
                _uiWorkspace.MarkAssetsDirty();
                _vfxWorkspace.MarkAssetsDirty();
                _packController.RefreshStaleStatus(projectRoot);
                savedCount++;
            }
            else
            {
                anyFailed = true;
            }
        }

        for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
        {
            LevelSceneSlot slot = _levelWorkspace.Scenes[i];
            if (!slot.Doc.IsDirty)
            {
                continue;
            }

            if (string.IsNullOrEmpty(slot.Doc.FilePath))
            {
                _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("level_slot", slot));
                continue;
            }

            if (slot.Doc.Save(out string err))
            {
                RecordInternalSave(slot.Doc.FilePath);
                savedCount++;
                _console.Info($"Saved Level: '{slot.Doc.FilePath}'");
            }
            else
            {
                anyFailed = true;
                _console.Error($"Save Level failed for '{slot.Doc.DisplayName}': {err}");
            }
        }

        if (_vfxWorkspace.VfxDoc.IsDirty)
        {
            if (string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath))
            {
                _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("vfx"));
            }
            else if (_vfxWorkspace.VfxDoc.Save(out string err))
            {
                RecordInternalSave(_vfxWorkspace.VfxDoc.FilePath);
                savedCount++;
                _console.Info($"Saved VFX Preset: '{_vfxWorkspace.VfxDoc.FilePath}'");
                OnVfxPresetSaved(_vfxWorkspace.VfxDoc.FilePath, projectRoot, allowBrowserRefresh: false);
            }
            else
            {
                anyFailed = true;
                _console.Error($"Save VFX Preset failed: {err}");
            }
        }

        if (_vfxWorkspace.LookDoc.IsDirty)
        {
            if (string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath))
            {
                _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("look"));
            }
            else if (_vfxWorkspace.LookDoc.Save(out string err))
            {
                RecordInternalSave(_vfxWorkspace.LookDoc.FilePath);
                savedCount++;
                _console.Info($"Saved Look Preset: '{_vfxWorkspace.LookDoc.FilePath}'");
                OnLookPresetSaved(_vfxWorkspace.LookDoc.FilePath, projectRoot, in world, allowBrowserRefresh: false);
            }
            else
            {
                anyFailed = true;
                _console.Error($"Save Look Preset failed: {err}");
            }
        }

        if (_uiWorkspace.Doc.IsDirty)
        {
            if (string.IsNullOrEmpty(_uiWorkspace.Doc.FilePath))
            {
                _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("ui"));
            }
            else if (_uiWorkspace.Doc.Save(out string err))
            {
                RecordInternalSave(_uiWorkspace.Doc.FilePath);
                savedCount++;
                _console.Info($"Saved UI Layout: '{_uiWorkspace.Doc.FilePath}'");
            }
            else
            {
                anyFailed = true;
                _console.Error($"Save UI Layout failed: {err}");
            }
        }

        if (savedCount > 0)
        {
            _assetBrowser.Refresh();
        }

        if (anyFailed)
        {
            _quitAfterSaveAll = false;
            _pendingSaveAsQueue.Clear();
            _saveAsSceneSlot = null;
            _spriteSliceEditor.ResumeFromExternalModal();
            _console.Warn("Quit aborted because one or more documents failed to save.");
            return false;
        }

        if (_pendingSaveAsQueue.Count > 0)
        {
            if (TryPromptNextPendingSaveAs(projectRoot))
            {
                return true;
            }
        }

        _quitAfterSaveAll = false;
        if (!HasAnyUnsavedChanges())
        {
            _quitRequested = true;
            return true;
        }

        return false;
    }

    private void DrawConfirmQuitModal(string projectRoot, ref EngineWorld world)
    {
        const string PopupId = EditorIcons.AlertTriangle + "  Unsaved Changes###ConfirmQuitModal";
        if (_confirmQuitModal)
        {
            if (!HasAnyUnsavedChanges())
            {
                _confirmQuitModal = false;
                _quitRequested = true;
                return;
            }

            ImGui.OpenPopup(PopupId);
            _confirmQuitModal = false;
        }

        ImGuiViewportPtr vp = ImGui.GetMainViewport();
        Vector2 center = vp.Pos + vp.Size * 0.5f;
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(450f, 0f), ImGuiCond.Appearing);
        if (ImGui.BeginPopupModal(PopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            List<string> dirtyDocs = GetUnsavedDocumentLabels();

            bool bold = EditorUi.PushSemiBold(14.0f);
            ImGui.TextUnformatted("Save changes before closing Bring Editor?");
            EditorUi.PopFont(bold);
            ImGuiFieldHelpers.TextDisabledUnformatted("Your unsaved edits will be lost if you close without saving:");

            ImGui.Spacing();
            float listHeight = Math.Clamp(dirtyDocs.Count * 22f + 12f, 44f, 150f);
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 6f));
            if (ImGui.BeginChild("UnsavedQuitList", new Vector2(420f, listHeight), ImGuiChildFlags.Borders))
            {
                for (int i = 0; i < dirtyDocs.Count; i++)
                {
                    ImGui.TextColored(EditorTheme.Warning, EditorIcons.CircleDot);
                    ImGui.SameLine(0f, 8f);
                    ImGui.TextUnformatted(dirtyDocs[i]);
                }
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            if (EditorUi.ToolbarButton(
                "QuitSaveAll",
                EditorIcons.Save,
                "Save & Quit",
                "Save all unsaved documents (prompting Save As for new files) and close Bring Editor",
                fill: EditorTheme.SuccessFill,
                hover: EditorTheme.SuccessHover,
                active: EditorTheme.SuccessActive,
                height: 28f))
            {
                BeginSaveAllAndQuit(projectRoot, ref world);
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine(0f, 8f);
            if (EditorUi.ToolbarButton(
                "QuitDontSave",
                EditorIcons.Trash,
                "Don't Save",
                "Discard all unsaved changes and close Bring Editor immediately",
                fill: EditorTheme.DangerFill,
                hover: EditorTheme.DangerHover,
                active: EditorTheme.DangerActive,
                height: 28f))
            {
                DiscardChangesAndQuit();
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine(0f, 8f);
            if (EditorUi.ToolbarButton("QuitCancel", EditorIcons.Close, "Cancel", "Return to Bring Editor without closing", height: 28f) ||
                ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                CancelQuit();
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    internal bool RequestGuardedAction(
        PendingDestructiveActionKind kind,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        string projectRoot,
        string? targetPath = null,
        LevelSceneSlot? sceneSlot = null)
    {
        string resolvedPath = targetPath ?? string.Empty;
        if (kind == PendingDestructiveActionKind.OpenDocument)
        {
            if (!TryResolveDocumentFilePath(projectRoot, resolvedPath, out string fullPath, out string pathErr))
            {
                _console.Error(pathErr);
                return false;
            }

            resolvedPath = fullPath;
            if (!IsSupportedAuthoringExtension(resolvedPath))
            {
                OpenDocumentFile(resolvedPath, ref world, ref alloc, projectRoot);
                return false;
            }
        }
        else if (kind == PendingDestructiveActionKind.UnloadScene)
        {
            if (sceneSlot == null || !_levelWorkspace.ContainsSceneSlot(sceneSlot))
            {
                return false;
            }
        }

        var action = new PendingDestructiveAction(kind, resolvedPath, sceneSlot);
        List<string> dirtyDocs = GetAffectedUnsavedDocumentLabels(in action);
        if (dirtyDocs.Count == 0)
        {
            return ExecuteDestructiveAction(in action, ref world, ref alloc, projectRoot);
        }

        _pendingAction = action;
        _executePendingActionAfterSave = false;
        _confirmActionModal = true;
        if (_spriteSliceEditor.IsOpen)
        {
            _spriteSliceEditor.SuspendForExternalModal();
        }

        return false;
    }

    internal bool BeginSaveAndContinuePendingAction(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        _confirmActionModal = false;
        _quitAfterSaveAll = false;
        _pendingSaveAsQueue.Clear();
        _saveAsSceneSlot = null;
        _executePendingActionAfterSave = true;

        if (_pendingAction.Kind == PendingDestructiveActionKind.None)
        {
            _executePendingActionAfterSave = false;
            _spriteSliceEditor.ResumeFromExternalModal();
            return true;
        }

        int savedCount = 0;
        bool anyFailed = false;
        CollectAndSaveAffectedDocuments(in _pendingAction, projectRoot, in world, ref savedCount, ref anyFailed);

        if (savedCount > 0)
        {
            _assetBrowser.Refresh();
        }

        if (anyFailed)
        {
            _executePendingActionAfterSave = false;
            _pendingSaveAsQueue.Clear();
            _saveAsSceneSlot = null;
            _pendingAction = default;
            _spriteSliceEditor.ResumeFromExternalModal();
            _console.Warn("Action aborted because one or more documents failed to save.");
            return false;
        }

        if (_pendingSaveAsQueue.Count > 0 && TryPromptNextPendingSaveAs(projectRoot))
        {
            return true;
        }

        _executePendingActionAfterSave = false;
        PendingDestructiveAction toRun = _pendingAction;
        _pendingAction = default;
        bool executed = ExecuteDestructiveAction(in toRun, ref world, ref alloc, projectRoot);
        _spriteSliceEditor.ResumeFromExternalModal();
        return executed;
    }

    internal void DiscardAndContinuePendingAction(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        _confirmActionModal = false;
        _executePendingActionAfterSave = false;
        _pendingSaveAsQueue.Clear();
        _saveAsSceneSlot = null;
        _saveAsModal = false;
        PendingDestructiveAction toRun = _pendingAction;
        _pendingAction = default;
        if (toRun.Kind != PendingDestructiveActionKind.None)
        {
            _ = ExecuteDestructiveAction(in toRun, ref world, ref alloc, projectRoot);
        }

        _spriteSliceEditor.ResumeFromExternalModal();
    }

    internal void CancelPendingAction()
    {
        _confirmActionModal = false;
        _executePendingActionAfterSave = false;
        _pendingSaveAsQueue.Clear();
        _saveAsSceneSlot = null;
        _saveAsModal = false;
        _pendingAction = default;
        _spriteSliceEditor.ResumeFromExternalModal();
    }

    private static bool IsSupportedAuthoringExtension(string fullPath)
    {
        return fullPath.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase) ||
               fullPath.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase) ||
               fullPath.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
               fullPath.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase) ||
               fullPath.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase);
    }

    private List<string> GetAffectedUnsavedDocumentLabels(in PendingDestructiveAction action)
    {
        var labels = new List<string>(4);
        switch (action.Kind)
        {
            case PendingDestructiveActionKind.NewVfx:
                AppendIfDirtyVfx(labels);
                break;

            case PendingDestructiveActionKind.NewLook:
                AppendIfDirtyLook(labels);
                break;

            case PendingDestructiveActionKind.NewLevel:
                AppendAllDirtyLevels(labels);
                break;

            case PendingDestructiveActionKind.NewUi:
                AppendIfDirtyUi(labels);
                break;

            case PendingDestructiveActionKind.UnloadScene:
                if (action.SceneSlot != null &&
                    _levelWorkspace.ContainsSceneSlot(action.SceneSlot) &&
                    action.SceneSlot.Doc.IsDirty)
                {
                    string suffix = string.IsNullOrEmpty(action.SceneSlot.Doc.FilePath) ? " (new file)" : string.Empty;
                    labels.Add($"Level: {action.SceneSlot.Doc.DisplayName}{suffix}");
                }

                break;

            case PendingDestructiveActionKind.OpenDocument:
                if (action.TargetPath.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                {
                    AppendIfDirtyVfx(labels);
                }
                else if (action.TargetPath.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
                {
                    AppendIfDirtyLook(labels);
                }
                else if (action.TargetPath.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
                         action.TargetPath.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
                {
                    AppendAllDirtyLevels(labels);
                }
                else if (action.TargetPath.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase))
                {
                    AppendIfDirtyUi(labels);
                }

                break;
        }

        return labels;
    }

    private void AppendIfDirtyVfx(List<string> labels)
    {
        if (_vfxWorkspace.VfxDoc.IsDirty)
        {
            string suffix = string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath) ? " (new file)" : string.Empty;
            labels.Add($"VFX Preset: {_vfxWorkspace.VfxDoc.DisplayName}{suffix}");
        }
    }

    private void AppendIfDirtyLook(List<string> labels)
    {
        if (_vfxWorkspace.LookDoc.IsDirty)
        {
            string suffix = string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath) ? " (new file)" : string.Empty;
            labels.Add($"Look Preset: {_vfxWorkspace.LookDoc.DisplayName}{suffix}");
        }
    }

    private void AppendIfDirtyUi(List<string> labels)
    {
        if (_uiWorkspace.Doc.IsDirty)
        {
            string suffix = string.IsNullOrEmpty(_uiWorkspace.Doc.FilePath) ? " (new file)" : string.Empty;
            labels.Add($"UI Layout: {_uiWorkspace.Doc.DisplayName}{suffix}");
        }
    }

    private void AppendAllDirtyLevels(List<string> labels)
    {
        for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
        {
            LevelDocument doc = _levelWorkspace.Scenes[i].Doc;
            if (doc.IsDirty)
            {
                string suffix = string.IsNullOrEmpty(doc.FilePath) ? " (new file)" : string.Empty;
                labels.Add($"Level: {doc.DisplayName}{suffix}");
            }
        }
    }

    private void CollectAndSaveAffectedDocuments(
        in PendingDestructiveAction action,
        string projectRoot,
        in EngineWorld world,
        ref int savedCount,
        ref bool anyFailed)
    {
        switch (action.Kind)
        {
            case PendingDestructiveActionKind.NewVfx:
                SaveOrQueueVfx(projectRoot, ref savedCount, ref anyFailed);
                break;

            case PendingDestructiveActionKind.NewLook:
                SaveOrQueueLook(projectRoot, in world, ref savedCount, ref anyFailed);
                break;

            case PendingDestructiveActionKind.NewLevel:
                SaveOrQueueAllLevels(ref savedCount, ref anyFailed);
                break;

            case PendingDestructiveActionKind.NewUi:
                SaveOrQueueUi(ref savedCount, ref anyFailed);
                break;

            case PendingDestructiveActionKind.UnloadScene:
                if (action.SceneSlot != null && _levelWorkspace.ContainsSceneSlot(action.SceneSlot))
                {
                    SaveOrQueueLevelSlot(action.SceneSlot, ref savedCount, ref anyFailed);
                }

                break;

            case PendingDestructiveActionKind.OpenDocument:
                if (action.TargetPath.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                {
                    SaveOrQueueVfx(projectRoot, ref savedCount, ref anyFailed);
                }
                else if (action.TargetPath.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
                {
                    SaveOrQueueLook(projectRoot, in world, ref savedCount, ref anyFailed);
                }
                else if (action.TargetPath.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
                         action.TargetPath.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
                {
                    SaveOrQueueAllLevels(ref savedCount, ref anyFailed);
                }
                else if (action.TargetPath.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase))
                {
                    SaveOrQueueUi(ref savedCount, ref anyFailed);
                }

                break;
        }
    }

    private void SaveOrQueueVfx(string projectRoot, ref int savedCount, ref bool anyFailed)
    {
        if (!_vfxWorkspace.VfxDoc.IsDirty)
        {
            return;
        }

        if (string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath))
        {
            _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("vfx"));
        }
        else if (_vfxWorkspace.VfxDoc.Save(out string err))
        {
            RecordInternalSave(_vfxWorkspace.VfxDoc.FilePath);
            savedCount++;
            _console.Info($"Saved VFX Preset: '{_vfxWorkspace.VfxDoc.FilePath}'");
            OnVfxPresetSaved(_vfxWorkspace.VfxDoc.FilePath, projectRoot, allowBrowserRefresh: false);
        }
        else
        {
            anyFailed = true;
            _console.Error($"Save VFX Preset failed: {err}");
        }
    }

    private void SaveOrQueueLook(string projectRoot, in EngineWorld world, ref int savedCount, ref bool anyFailed)
    {
        if (!_vfxWorkspace.LookDoc.IsDirty)
        {
            return;
        }

        if (string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath))
        {
            _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("look"));
        }
        else if (_vfxWorkspace.LookDoc.Save(out string err))
        {
            RecordInternalSave(_vfxWorkspace.LookDoc.FilePath);
            savedCount++;
            _console.Info($"Saved Look Preset: '{_vfxWorkspace.LookDoc.FilePath}'");
            OnLookPresetSaved(_vfxWorkspace.LookDoc.FilePath, projectRoot, in world, allowBrowserRefresh: false);
        }
        else
        {
            anyFailed = true;
            _console.Error($"Save Look Preset failed: {err}");
        }
    }

    private void SaveOrQueueUi(ref int savedCount, ref bool anyFailed)
    {
        if (!_uiWorkspace.Doc.IsDirty)
        {
            return;
        }

        if (string.IsNullOrEmpty(_uiWorkspace.Doc.FilePath))
        {
            _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("ui"));
        }
        else if (_uiWorkspace.Doc.Save(out string err))
        {
            RecordInternalSave(_uiWorkspace.Doc.FilePath);
            savedCount++;
            _console.Info($"Saved UI Layout: '{_uiWorkspace.Doc.FilePath}'");
        }
        else
        {
            anyFailed = true;
            _console.Error($"Save UI Layout failed: {err}");
        }
    }

    private void SaveOrQueueAllLevels(ref int savedCount, ref bool anyFailed)
    {
        for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
        {
            SaveOrQueueLevelSlot(_levelWorkspace.Scenes[i], ref savedCount, ref anyFailed);
        }
    }

    private void SaveOrQueueLevelSlot(LevelSceneSlot slot, ref int savedCount, ref bool anyFailed)
    {
        if (!slot.Doc.IsDirty)
        {
            return;
        }

        if (string.IsNullOrEmpty(slot.Doc.FilePath))
        {
            _pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("level_slot", slot));
        }
        else if (slot.Doc.Save(out string err))
        {
            RecordInternalSave(slot.Doc.FilePath);
            savedCount++;
            _console.Info($"Saved Level: '{slot.Doc.FilePath}'");
        }
        else
        {
            anyFailed = true;
            _console.Error($"Save Level failed for '{slot.Doc.DisplayName}': {err}");
        }
    }

    private bool ExecuteDestructiveAction(
        in PendingDestructiveAction action,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        string projectRoot)
    {
        switch (action.Kind)
        {
            case PendingDestructiveActionKind.NewVfx:
                _vfxWorkspace.VfxDoc.NewDefault();
                _vfxWorkspace.SpawnActiveEmitter(ref world, _stageAssets);
                _vfxWorkspace.SelectVfxTab();
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                _console.Info("Created new VFX preset.");
                return true;

            case PendingDestructiveActionKind.NewLook:
                _vfxWorkspace.LookDoc.NewDefault();
                _vfxWorkspace.SelectLookTab();
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                _console.Info("Created new Look preset.");
                return true;

            case PendingDestructiveActionKind.NewLevel:
                _levelWorkspace.ResetToSingleNewScene(withStarterContent: false);
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                _console.Info("Created new empty Level document.");
                return true;

            case PendingDestructiveActionKind.NewUi:
                _uiWorkspace.Doc.NewDefault();
                _uiWorkspace.UnlockInspector();
                _uiWorkspace.MarkLayoutDirty();
                SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                _console.Info("Created new UI Layout document.");
                return true;

            case PendingDestructiveActionKind.UnloadScene:
                if (action.SceneSlot != null)
                {
                    int idx = -1;
                    for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
                    {
                        if (_levelWorkspace.Scenes[i] == action.SceneSlot)
                        {
                            idx = i;
                            break;
                        }
                    }

                    if (idx >= 0)
                    {
                        bool wasSingleScene = _levelWorkspace.Scenes.Count == 1;
                        if (_levelWorkspace.UnloadScene(idx, ref world, ref alloc, out string unloadedName))
                        {
                            _console.Info(wasSingleScene
                                ? $"Cleared scene '{unloadedName}'."
                                : $"Unloaded scene '{unloadedName}'.");
                        }
                    }
                }

                return true;

            case PendingDestructiveActionKind.OpenDocument:
                return OpenDocumentFile(action.TargetPath, ref world, ref alloc, projectRoot);

            default:
                return true;
        }
    }

    private static string GetDestructiveActionHeading(PendingDestructiveActionKind kind) => kind switch
    {
        PendingDestructiveActionKind.NewVfx => "Save changes before creating a new VFX preset?",
        PendingDestructiveActionKind.NewLook => "Save changes before creating a new Look preset?",
        PendingDestructiveActionKind.NewLevel => "Save changes before creating a new Level?",
        PendingDestructiveActionKind.NewUi => "Save changes before creating a new UI Layout?",
        PendingDestructiveActionKind.UnloadScene => "Save changes before unloading this scene?",
        PendingDestructiveActionKind.OpenDocument => "Save changes before opening another document?",
        _ => "Save changes before continuing?",
    };

    private void DrawConfirmUnsavedActionModal(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        const string PopupId = EditorIcons.AlertTriangle + "  Unsaved Changes###ConfirmUnsavedActionModal";
        if (_confirmActionModal)
        {
            List<string> checkDirty = GetAffectedUnsavedDocumentLabels(in _pendingAction);
            if (checkDirty.Count == 0)
            {
                _confirmActionModal = false;
                PendingDestructiveAction toRun = _pendingAction;
                _pendingAction = default;
                ExecuteDestructiveAction(in toRun, ref world, ref alloc, projectRoot);
                _spriteSliceEditor.ResumeFromExternalModal();
                return;
            }

            ImGui.OpenPopup(PopupId);
            _confirmActionModal = false;
        }

        ImGuiViewportPtr vp = ImGui.GetMainViewport();
        Vector2 center = vp.Pos + vp.Size * 0.5f;
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(450f, 0f), ImGuiCond.Appearing);
        if (ImGui.BeginPopupModal(PopupId, ImGuiWindowFlags.AlwaysAutoResize))
        {
            List<string> dirtyDocs = GetAffectedUnsavedDocumentLabels(in _pendingAction);

            bool bold = EditorUi.PushSemiBold(14.0f);
            ImGui.TextUnformatted(GetDestructiveActionHeading(_pendingAction.Kind));
            EditorUi.PopFont(bold);
            ImGuiFieldHelpers.TextDisabledUnformatted("Your unsaved edits will be lost if you continue without saving:");

            ImGui.Spacing();
            float listHeight = Math.Clamp(dirtyDocs.Count * 22f + 12f, 44f, 150f);
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 6f));
            if (ImGui.BeginChild("UnsavedActionList", new Vector2(420f, listHeight), ImGuiChildFlags.Borders))
            {
                for (int i = 0; i < dirtyDocs.Count; i++)
                {
                    ImGui.TextColored(EditorTheme.Warning, EditorIcons.CircleDot);
                    ImGui.SameLine(0f, 8f);
                    ImGui.TextUnformatted(dirtyDocs[i]);
                }
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            if (EditorUi.ToolbarButton(
                "ActSaveContinue",
                EditorIcons.Save,
                "Save & Continue",
                "Save affected documents (prompting Save As for new files) and continue",
                fill: EditorTheme.SuccessFill,
                hover: EditorTheme.SuccessHover,
                active: EditorTheme.SuccessActive,
                height: 28f))
            {
                BeginSaveAndContinuePendingAction(ref world, ref alloc, projectRoot);
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine(0f, 8f);
            if (EditorUi.ToolbarButton(
                "ActDontSave",
                EditorIcons.Trash,
                "Don't Save",
                "Discard unsaved edits on affected documents and continue",
                fill: EditorTheme.DangerFill,
                hover: EditorTheme.DangerHover,
                active: EditorTheme.DangerActive,
                height: 28f))
            {
                DiscardAndContinuePendingAction(ref world, ref alloc, projectRoot);
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine(0f, 8f);
            if (EditorUi.ToolbarButton("ActCancel", EditorIcons.Close, "Cancel", "Cancel action and keep current documents", height: 28f) ||
                ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                CancelPendingAction();
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private bool ReloadLevelScene(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_levelWorkspace.Scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _levelWorkspace.Scenes[sceneIndex];
        if (string.IsNullOrEmpty(slot.Doc.FilePath))
        {
            _console.Warn($"Scene '{slot.Doc.DisplayName}' has not been saved to disk yet.");
            return false;
        }

        _stageAssets.ClearFailedCache();
        if (_levelWorkspace.ReloadSceneAt(sceneIndex, out string err))
        {
            _console.Info($"Reloaded Level scene: '{slot.Doc.FilePath}'");
            return true;
        }

        _console.Error($"Failed to reload Level scene: {err}");
        return false;
    }

    private void ReloadActiveDocument(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            ReloadLevelScene(_levelWorkspace.TargetSceneIndex);
            return;
        }

        string? path = _activeWorkspace switch
        {
            EditorWorkspaceKind.VfxLook => _vfxWorkspace.IsLookTabActive
                ? (_vfxWorkspace.LookDoc.FilePath ?? _vfxWorkspace.VfxDoc.FilePath)
                : (_vfxWorkspace.VfxDoc.FilePath ?? _vfxWorkspace.LookDoc.FilePath),
            EditorWorkspaceKind.Ui => _uiWorkspace.Doc.FilePath,
            _ => null,
        };

        if (string.IsNullOrEmpty(path))
        {
            _console.Warn("Current document has not been saved to disk yet.");
            return;
        }

        OpenDocumentFile(path, ref world, ref alloc, projectRoot);
    }

    internal static bool TryResolveDocumentFilePath(string projectRoot, string path, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "File path cannot be empty.";
            return false;
        }

        string trimmed = path.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            error = $"Invalid file path '{path}': contains null character.";
            return false;
        }

        try
        {
            string osPath = !OperatingSystem.IsWindows() && trimmed.IndexOf('\\') >= 0
                ? trimmed.Replace('\\', '/')
                : trimmed;

            if (Path.IsPathRooted(osPath))
            {
                if (!Path.IsPathFullyQualified(osPath))
                {
                    error = $"Invalid partially-rooted file path '{path}'.";
                    return false;
                }

                fullPath = Path.GetFullPath(osPath);
            }
            else if (!string.IsNullOrWhiteSpace(projectRoot))
            {
                if (projectRoot.IndexOf('\0') >= 0)
                {
                    error = "Invalid project root path.";
                    return false;
                }

                fullPath = Path.GetFullPath(Path.Combine(projectRoot, osPath));
            }
            else
            {
                fullPath = Path.GetFullPath(osPath);
            }

            if (!File.Exists(fullPath))
            {
                error = $"File not found: '{fullPath}'.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid file path '{path}': {ex.Message}";
            return false;
        }
    }

    internal bool OpenDocumentFile(string path, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (!TryResolveDocumentFilePath(projectRoot, path, out string full, out string pathErr))
        {
            _console.Error(pathErr);
            return false;
        }

        _stageAssets.ClearFailedCache();

        if (full.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            if (_vfxWorkspace.VfxDoc.TryLoadFromFile(full, out string err))
            {
                _vfxWorkspace.SyncEmitterLive(ref world, projectRoot, ref alloc, _stageAssets);
                _vfxWorkspace.SelectVfxTab();
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                _console.Info($"Opened VFX preset: '{full}'");
                return true;
            }

            _console.Error($"Failed to open VFX preset: {err}");
            return false;
        }

        if (full.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
            if (_vfxWorkspace.LookDoc.TryLoadFromFile(full, out string err))
            {
                _vfxWorkspace.SelectLookTab();
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                _console.Info($"Opened Look preset: '{full}'");
                return true;
            }

            _console.Error($"Failed to open Look preset: {err}");
            return false;
        }

        if (full.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
            full.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
        {
            if (_levelWorkspace.OpenSceneSingle(full, out string err))
            {
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                _console.Info($"Opened Level: '{full}'");
                return true;
            }

            _console.Error($"Failed to open Level: {err}");
            return false;
        }

        if (full.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase))
        {
            if (_uiWorkspace.Doc.TryLoadFromFile(full, out string err))
            {
                _uiWorkspace.UnlockInspector();
                _uiWorkspace.MarkLayoutDirty();
                SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                _console.Info($"Opened UI Layout: '{full}'");
                return true;
            }

            _console.Error($"Failed to open UI Layout: {err}");
            return false;
        }

        _console.Warn($"Unsupported authoring file extension: '{full}'.");
        return false;
    }

    internal bool OpenSceneAdditiveFile(string path, ref EngineWorld world, string projectRoot)
    {
        if (!TryResolveDocumentFilePath(projectRoot, path, out string full, out string pathErr))
        {
            _console.Error(pathErr);
            return false;
        }

        if (!full.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) &&
            !full.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
        {
            _console.Warn($"Additive open requires a .blevel.json file: '{full}'.");
            return false;
        }

        _stageAssets.ClearFailedCache();
        if (_levelWorkspace.OpenSceneAdditive(full, out string err, out int openedIdx, out bool alreadyOpen))
        {
            SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            if (alreadyOpen)
            {
                _console.Info($"Focused already-open scene #{openedIdx}: '{full}'");
            }
            else
            {
                _console.Info($"Opened additive scene #{openedIdx}: '{full}'");
            }

            return true;
        }

        _console.Error($"Failed to open additive Level: {err}");
        return false;
    }

    private void HandleLevelHierarchyAction(LevelHierarchyAction action, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        switch (action.Kind)
        {
            case LevelHierarchyActionKind.SaveScene:
                SaveLevelScene(action.SceneIndex);
                break;

            case LevelHierarchyActionKind.SaveSceneAs:
                BeginSaveAsLevelScene(action.SceneIndex, projectRoot);
                break;

            case LevelHierarchyActionKind.ReloadScene:
                ReloadLevelScene(action.SceneIndex);
                break;

            case LevelHierarchyActionKind.UnloadScene:
                if ((uint)action.SceneIndex < (uint)_levelWorkspace.Scenes.Count)
                {
                    RequestGuardedAction(
                        PendingDestructiveActionKind.UnloadScene,
                        ref world,
                        ref alloc,
                        projectRoot,
                        sceneSlot: _levelWorkspace.Scenes[action.SceneIndex]);
                }

                break;

            case LevelHierarchyActionKind.OpenSceneAdditive:
                _openFileAdditiveMode = true;
                _modalFilePath = projectRoot;
                _openFileModal = true;
                break;
        }
    }

    private void HandleLevelInspectorAction(LevelInspectorAction action, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (action.Kind == LevelInspectorActionKind.OpenLookPreset)
        {
            OpenLookPresetInLookDev(action.TargetPath, ref world, ref alloc, projectRoot);
        }
        else if (action.Kind == LevelInspectorActionKind.OpenVfxPreset)
        {
            OpenVfxPresetInVfxWorkspace(action.TargetPath, ref world, ref alloc, projectRoot);
        }
    }

    internal bool OpenVfxPresetInVfxWorkspace(string? path, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (!LevelWorkspace.TryResolveVfxFilePath(projectRoot, path, out string fullPath, out string pathErr))
        {
            _console.Error(pathErr);
            return false;
        }

        if (_vfxWorkspace.VfxDoc.IsDirty && AreSameFilePath(_vfxWorkspace.VfxDoc.FilePath, fullPath))
        {
            _vfxWorkspace.SelectVfxTab();
            SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
            _console.Info($"Focused open VFX preset in VFX & Look-Dev: '{fullPath}'");
            return true;
        }

        if (!VfxDataSystem.TryLoadFromFile(fullPath, out _, out string parseErr))
        {
            _console.Error($"Failed to open VFX preset: {parseErr}");
            return false;
        }

        return RequestGuardedAction(
            PendingDestructiveActionKind.OpenDocument,
            ref world,
            ref alloc,
            projectRoot,
            targetPath: fullPath);
    }

    internal bool OpenLookPresetInLookDev(string? path, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (!LevelWorkspace.TryResolveLookFilePath(projectRoot, path, out string fullPath, out string pathErr))
        {
            _console.Error(pathErr);
            return false;
        }

        if (_vfxWorkspace.LookDoc.IsDirty && AreSameFilePath(_vfxWorkspace.LookDoc.FilePath, fullPath))
        {
            _vfxWorkspace.SelectLookTab();
            SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
            _console.Info($"Focused open Look preset in VFX & Look-Dev: '{fullPath}'");
            return true;
        }

        return RequestGuardedAction(
            PendingDestructiveActionKind.OpenDocument,
            ref world,
            ref alloc,
            projectRoot,
            targetPath: fullPath);
    }

    internal void HandleWindowFocusRegained(string projectRoot, ref EngineWorld world, AssetWatchState* watchPtr = null)
    {
        AssetWatchState* effectiveWatch = watchPtr != null ? watchPtr : _activeWatchPtr;
        if (effectiveWatch != null && _hotReloadEnabled)
        {
            PollHotReloadEvents(effectiveWatch, projectRoot, ref world);
        }

        EnsureProjectWatchesAttached(effectiveWatch, projectRoot);
        _thumbnailCache.InvalidateStaleEntries();
        _packController.RefreshStaleStatus(projectRoot);
        _assetBrowser.Refresh();
        _stageAssets.RefreshProjectIndex(projectRoot, ref world, reloadLoadedAssets: false);
        _stageAssets.LogPendingIndexWarnings(_console);
        _levelWorkspace.MarkSceneDirty();
        _uiWorkspace.MarkAssetsDirty();
        _vfxWorkspace.MarkAssetsDirty();
        _levelWorkspace.RefreshActiveSceneLookIfMissing(projectRoot, in world);
    }

    internal void HandleManualAssetRefresh(
        string projectRoot,
        ref EngineWorld world,
        AssetWatchState* watchPtr = null,
        bool invalidateThumbnails = true)
    {
        AssetWatchState* effectiveWatch = watchPtr != null ? watchPtr : _activeWatchPtr;
        EnsureProjectWatchesAttached(effectiveWatch, projectRoot);
        if (invalidateThumbnails)
        {
            _thumbnailCache.InvalidateAll();
        }

        _stageAssets.RefreshProjectIndex(projectRoot, ref world, reloadLoadedAssets: true);
        _stageAssets.LogPendingIndexWarnings(_console);
        _levelWorkspace.MarkSceneDirty();
        _uiWorkspace.MarkAssetsDirty();
        _vfxWorkspace.MarkAssetsDirty();
        _packController.RefreshStaleStatus(projectRoot);
    }

    internal void OnVfxPresetSaved(string? savedPath, string projectRoot, bool allowBrowserRefresh = true)
    {
        if (string.IsNullOrWhiteSpace(savedPath))
        {
            return;
        }

        if (allowBrowserRefresh && !_assetBrowser.ContainsVfxPath(savedPath))
        {
            _assetBrowser.Refresh();
        }

        _stageAssets.ClearFailedCache();
        if (_levelWorkspace.TryRefreshReferencedVfx(savedPath, projectRoot))
        {
            _console.Info($"Refreshed level viewport from saved VFX preset '{Path.GetFileName(savedPath)}'.");
        }
    }

    internal void OnLookPresetSaved(string? savedPath, string projectRoot, in EngineWorld world, bool allowBrowserRefresh = true)
    {
        if (string.IsNullOrWhiteSpace(savedPath))
        {
            return;
        }

        if (allowBrowserRefresh && !_assetBrowser.ContainsLookPath(savedPath))
        {
            _assetBrowser.Refresh();
        }

        if (_levelWorkspace.TryReloadReferencedLook(savedPath, projectRoot, in world, out bool matchedActive, out string reloadErr))
        {
            if (matchedActive)
            {
                _console.Info($"Refreshed active level lighting from saved Look preset '{Path.GetFileName(savedPath)}'.");
            }
        }
        else if (matchedActive && !string.IsNullOrEmpty(reloadErr))
        {
            _console.Error($"Failed to refresh active level Look preset: {reloadErr}");
        }
    }

    internal void OnLookPresetSaved(string? savedPath, string projectRoot, bool allowBrowserRefresh = true)
    {
        EngineWorld emptyWorld = default;
        OnLookPresetSaved(savedPath, projectRoot, in emptyWorld, allowBrowserRefresh);
    }

    private static bool AreSameFilePath(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
        {
            return false;
        }

        try
        {
            string normA = !OperatingSystem.IsWindows() && pathA.IndexOf('\\') >= 0 ? pathA.Replace('\\', '/') : pathA;
            string normB = !OperatingSystem.IsWindows() && pathB.IndexOf('\\') >= 0 ? pathB.Replace('\\', '/') : pathB;
            StringComparison cmp = OperatingSystem.IsLinux()
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
            return string.Equals(Path.GetFullPath(normA), Path.GetFullPath(normB), cmp);
        }
        catch
        {
            return false;
        }
    }

    private void HandleAssetBrowserAction(AssetBrowserAction action, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        switch (action.Kind)
        {
            case AssetBrowserActionKind.OpenDocument:
                RequestGuardedAction(
                    PendingDestructiveActionKind.OpenDocument,
                    ref world,
                    ref alloc,
                    projectRoot,
                    targetPath: action.Item.FullPath);
                break;

            case AssetBrowserActionKind.OpenDocumentAdditive:
                OpenSceneAdditiveFile(action.Item.FullPath, ref world, projectRoot);
                break;

            case AssetBrowserActionKind.InsertIntoLevel:
                _levelWorkspace.InsertAssetFromBrowser(action.Item, _console);
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                break;

            case AssetBrowserActionKind.ImportTilemap:
                if (_levelWorkspace.ImportTilemapFromFile(action.Item.FullPath, out string summary, out string err, projectRoot))
                {
                    SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                    _console.Info(summary);
                }
                else
                {
                    _console.Error($"Tilemap import failed: {err}");
                }

                break;

            case AssetBrowserActionKind.AssignToVfx:
                _vfxWorkspace.AssignTextureFromBrowser(action.Item, ref world, projectRoot, ref alloc, _stageAssets);
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                if (_vfxWorkspace.VfxDoc.Preset.SpriteRegionName.Length > 0)
                {
                    _console.Info($"Assigned VFX sprite region '{_vfxWorkspace.VfxDoc.Preset.SpriteRegionName}'.");
                }
                else
                {
                    _console.Info($"Assigned VFX texture '{_vfxWorkspace.VfxDoc.Preset.TextureName}'.");
                }

                break;

            case AssetBrowserActionKind.EditSpriteSlice:
                _spriteSliceEditor.Open(action.Item.FullPath, projectRoot, _console);
                break;

            case AssetBrowserActionKind.AssignLookToLevel:
                _levelWorkspace.SetSceneLookPreset(_levelWorkspace.ActiveSceneIndex, action.Item.RelativePath, ref world, _console);
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                _console.Info($"Assigned Look preset '{action.Item.RelativePath}' to '{_levelWorkspace.ActiveScene.Doc.DisplayName}'.");
                break;

            case AssetBrowserActionKind.AssignToUi:
                if (_uiWorkspace.AssignAssetFromBrowser(action.Item, _console))
                {
                    SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                }

                break;
        }
    }

    private void DrawFileModals(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        ImGuiViewportPtr vp = ImGui.GetMainViewport();

        if (_openFileModal)
        {
            ImGui.OpenPopup(EditorIcons.FolderOpen + "  Open Authoring File###OpenAuthoringFile");
            _openFileModal = false;
        }

        Vector2 center = vp.Pos + vp.Size * 0.5f;
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        if (ImGui.BeginPopupModal(EditorIcons.FolderOpen + "  Open Authoring File###OpenAuthoringFile", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGuiFieldHelpers.TextDisabledUnformatted(_openFileAdditiveMode
                ? "Level scene path (.blevel.json) to open additively:"
                : "Authoring file path (.vfx.json, .look.json, .blevel.json, .ui.json):");
            ImGui.SetNextItemWidth(480f);
            bool mono = EditorUi.PushMono();
            ImGui.InputText("##OpenPath", ref _modalFilePath, 260);
            EditorUi.PopFont(mono);

            ImGui.Spacing();
            ImGui.Checkbox("Open Additive (.blevel.json)", ref _openFileAdditiveMode);
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            if (EditorUi.ToolbarButton(
                "ModalOpenOk",
                EditorIcons.FolderOpen,
                _openFileAdditiveMode ? "Open Additive" : "Open File",
                fill: EditorTheme.AccentSoftBg,
                hover: EditorTheme.AccentSoftHover,
                active: EditorTheme.AccentPrimary,
                height: 28f))
            {
                if (_openFileAdditiveMode)
                {
                    OpenSceneAdditiveFile(_modalFilePath, ref world, projectRoot);
                }
                else
                {
                    RequestGuardedAction(
                        PendingDestructiveActionKind.OpenDocument,
                        ref world,
                        ref alloc,
                        projectRoot,
                        targetPath: _modalFilePath);
                }

                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (EditorUi.ToolbarButton("ModalOpenCancel", EditorIcons.Close, "Cancel", height: 28f))
            {
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }

        if (_saveAsModal)
        {
            ImGui.OpenPopup(EditorIcons.Save + "  Save Document As###SaveDocumentAs");
            _saveAsModal = false;
        }

        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        if (ImGui.BeginPopupModal(EditorIcons.Save + "  Save Document As###SaveDocumentAs", ImGuiWindowFlags.AlwaysAutoResize))
        {
            string effectiveTarget = ResolveEffectiveSaveAsTarget();
            bool bold = EditorUi.PushSemiBold();
            ImGui.TextUnformatted(GetSaveAsTargetDisplayLabel(effectiveTarget));
            EditorUi.PopFont(bold);
            ImGuiFieldHelpers.TextDisabledUnformatted("Output file path:");
            ImGui.SetNextItemWidth(480f);
            bool mono = EditorUi.PushMono();
            ImGui.InputText("##SavePath", ref _modalFilePath, 260);
            EditorUi.PopFont(mono);

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            if (EditorUi.ToolbarButton(
                "ModalSaveOk",
                EditorIcons.Save,
                "Save Document",
                fill: EditorTheme.SuccessFill,
                hover: EditorTheme.SuccessHover,
                active: EditorTheme.SuccessActive,
                height: 28f))
            {
                if (TryCommitSaveAs(projectRoot, ref world, ref alloc, out _))
                {
                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.SameLine();
            if (EditorUi.ToolbarButton("ModalSaveCancel", EditorIcons.Close, "Cancel", height: 28f) ||
                ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                _saveAsSceneSlot = null;
                _pendingSaveAsQueue.Clear();
                _quitAfterSaveAll = false;
                _executePendingActionAfterSave = false;
                _pendingAction = default;
                _spriteSliceEditor.ResumeFromExternalModal();
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private string ResolveEffectiveSaveAsTarget()
    {
        if (_saveAsTarget != "active")
        {
            return _saveAsTarget;
        }

        if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            return _vfxWorkspace.IsLookTabActive ? "look" : "vfx";
        }

        return _activeWorkspace == EditorWorkspaceKind.Level ? "level" : "ui";
    }

    private string GetSaveAsTargetDisplayLabel(string target)
    {
        return target switch
        {
            "vfx" => $"Target VFX Preset: {_vfxWorkspace.VfxDoc.DisplayName}",
            "look" => $"Target Look Preset: {_vfxWorkspace.LookDoc.DisplayName}",
            "level_slot" => _saveAsSceneSlot != null && _levelWorkspace.ContainsSceneSlot(_saveAsSceneSlot)
                ? $"Target Level Scene: {_saveAsSceneSlot.Doc.DisplayName}"
                : "Target Level Scene: <unavailable>",
            "level" => $"Target Level Scene: {_levelWorkspace.TargetScene.Doc.DisplayName}",
            "ui" => $"Target UI Layout: {_uiWorkspace.Doc.DisplayName}",
            _ => $"Unknown Save As Target: {target}",
        };
    }

    internal bool TryCommitSaveAs(string projectRoot, out string error)
    {
        return TryCommitSaveAsCore(projectRoot, hasWorld: false, world: null, alloc: null, out error);
    }

    internal bool TryCommitSaveAs(string projectRoot, ref EngineWorld world, ref EngineAllocators alloc, out string error)
    {
        fixed (EngineWorld* wPtr = &world)
        fixed (EngineAllocators* aPtr = &alloc)
        {
            return TryCommitSaveAsCore(projectRoot, hasWorld: true, world: wPtr, alloc: aPtr, out error);
        }
    }

    private bool TryCommitSaveAsCore(
        string projectRoot,
        bool hasWorld,
        EngineWorld* world,
        EngineAllocators* alloc,
        out string error)
    {
        error = string.Empty;
        if (!TryResolveSaveAsFilePath(projectRoot, _modalFilePath, out string resolvedPath, out error))
        {
            _console.Error($"Save failed: {error}");
            return false;
        }

        bool ok;
        string? savedPath = null;
        string target = ResolveEffectiveSaveAsTarget();

        if (target == "vfx")
        {
            ok = _vfxWorkspace.VfxDoc.SaveAs(resolvedPath, out error);
            savedPath = _vfxWorkspace.VfxDoc.FilePath;
        }
        else if (target == "look")
        {
            ok = _vfxWorkspace.LookDoc.SaveAs(resolvedPath, out error);
            savedPath = _vfxWorkspace.LookDoc.FilePath;
        }
        else if (target == "level_slot")
        {
            if (_saveAsSceneSlot == null || !_levelWorkspace.ContainsSceneSlot(_saveAsSceneSlot))
            {
                error = "Target level scene is no longer open.";
                _console.Error($"Save failed: {error}");
                return false;
            }

            if (!TryValidateLevelSaveAsPath(projectRoot, resolvedPath, _saveAsSceneSlot, out error))
            {
                _console.Error($"Save failed: {error}");
                return false;
            }

            ok = _saveAsSceneSlot.Doc.SaveAs(resolvedPath, out error);
            savedPath = _saveAsSceneSlot.Doc.FilePath;
        }
        else if (target == "level")
        {
            LevelSceneSlot targetSlot = _levelWorkspace.TargetScene;
            if (!TryValidateLevelSaveAsPath(projectRoot, resolvedPath, targetSlot, out error))
            {
                _console.Error($"Save failed: {error}");
                return false;
            }

            ok = targetSlot.Doc.SaveAs(resolvedPath, out error);
            savedPath = targetSlot.Doc.FilePath;
        }
        else if (target == "ui")
        {
            ok = _uiWorkspace.Doc.SaveAs(resolvedPath, out error);
            savedPath = _uiWorkspace.Doc.FilePath;
        }
        else
        {
            error = $"Invalid Save As target '{_saveAsTarget}'.";
            _console.Error($"Save failed: {error}");
            return false;
        }

        if (ok)
        {
            string effectiveSavedPath = savedPath ?? resolvedPath;
            RecordInternalSave(effectiveSavedPath);
            _console.Info($"Saved '{effectiveSavedPath}'.");
            _assetBrowser.Refresh();
            if (target == "look")
            {
                if (hasWorld && world != null)
                {
                    OnLookPresetSaved(effectiveSavedPath, projectRoot, in *world, allowBrowserRefresh: false);
                }
                else
                {
                    OnLookPresetSaved(effectiveSavedPath, projectRoot, allowBrowserRefresh: false);
                }
            }
            else if (target == "vfx")
            {
                OnVfxPresetSaved(effectiveSavedPath, projectRoot, allowBrowserRefresh: false);
            }

            _saveAsSceneSlot = null;
            if (!TryPromptNextPendingSaveAs(projectRoot))
            {
                if (_quitAfterSaveAll)
                {
                    _quitAfterSaveAll = false;
                    if (!HasAnyUnsavedChanges())
                    {
                        _quitRequested = true;
                    }
                    else
                    {
                        _spriteSliceEditor.ResumeFromExternalModal();
                    }
                }
                else if (_executePendingActionAfterSave)
                {
                    _executePendingActionAfterSave = false;
                    PendingDestructiveAction toRun = _pendingAction;
                    _pendingAction = default;
                    if (hasWorld && world != null && alloc != null && toRun.Kind != PendingDestructiveActionKind.None)
                    {
                        _ = ExecuteDestructiveAction(in toRun, ref *world, ref *alloc, projectRoot);
                    }

                    _spriteSliceEditor.ResumeFromExternalModal();
                }
            }

            return true;
        }

        _console.Error($"Save failed: {error}");
        return false;
    }

    private bool TryValidateLevelSaveAsPath(string projectRoot, string path, LevelSceneSlot targetSlot, out string error)
    {
        if (!TryResolveSaveAsFilePath(projectRoot, path, out string fullPath, out error))
        {
            return false;
        }

        int existingIdx = _levelWorkspace.FindSceneIndexByFilePath(fullPath);
        if (existingIdx >= 0 && _levelWorkspace.Scenes[existingIdx] != targetSlot)
        {
            error = $"Path '{fullPath}' is already open in another scene ('{_levelWorkspace.Scenes[existingIdx].Doc.DisplayName}').";
            return false;
        }

        return true;
    }

    private static bool TryNormalizeSavePath(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
        {
            return false;
        }

        try
        {
            string osPath = !OperatingSystem.IsWindows() && path.IndexOf('\\') >= 0
                ? path.Replace('\\', '/')
                : path;
            normalized = Path.GetFullPath(osPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RecordInternalSave(string? path)
    {
        if (!TryNormalizeSavePath(path, out string normalized))
        {
            return;
        }

        try
        {
            var fi = new FileInfo(normalized);
            if (!fi.Exists)
            {
                return;
            }

            _recentInternalSaves[normalized] = new InternalSaveStamp(
                Stopwatch.GetTimestamp(),
                fi.Length,
                fi.LastWriteTimeUtc.Ticks);
        }
        catch
        {
        }
    }

    private bool IsSuppressedInternalSave(string fullPath, long eventFileLength = -1L, long eventLastWriteUtcTicks = -1L)
    {
        if (_recentInternalSaves.Count == 0 || !TryNormalizeSavePath(fullPath, out string normalized))
        {
            return false;
        }

        if (!_recentInternalSaves.TryGetValue(normalized, out InternalSaveStamp saved))
        {
            return false;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - saved.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs > 500.0)
        {
            _recentInternalSaves.Remove(normalized);
            return false;
        }

        long curLen;
        long curTicks;
        if (eventFileLength >= 0L && eventLastWriteUtcTicks >= 0L)
        {
            curLen = eventFileLength;
            curTicks = eventLastWriteUtcTicks;
        }
        else
        {
            try
            {
                var fi = new FileInfo(normalized);
                if (!fi.Exists)
                {
                    _recentInternalSaves.Remove(normalized);
                    return false;
                }

                curLen = fi.Length;
                curTicks = fi.LastWriteTimeUtc.Ticks;
            }
            catch
            {
                _recentInternalSaves.Remove(normalized);
                return false;
            }
        }

        _recentInternalSaves.Remove(normalized);
        return curLen == saved.FileLength && curTicks == saved.LastWriteUtcTicks;
    }

    internal void StartProjectWatches(AssetWatchState* watchPtr, string projectRoot)
    {
        StopProjectWatches(watchPtr);
        _ = EnsureProjectWatchesAttached(watchPtr, projectRoot);
    }

    /// <summary>
    /// Event-driven watch attachment (called at startup, window focus regain, manual Asset Browser refresh,
    /// and Pack completion — ZERO per-frame disk I/O). Watches <c>assets/</c> and <c>raw_assets/</c> with
    /// <c>"*"</c> so media, tilemaps, shaders, rigs, fonts, and JSON edits fire live events, and automatically
    /// attaches watches if <c>assets/</c> or <c>raw_assets/</c> is created after editor startup.
    /// </summary>
    internal bool EnsureProjectWatchesAttached(AssetWatchState* watchPtr, string projectRoot)
    {
        if (watchPtr == null || string.IsNullOrWhiteSpace(projectRoot) || projectRoot.IndexOf('\0') >= 0)
        {
            return false;
        }

        string fullRoot;
        try
        {
            string osRoot = !OperatingSystem.IsWindows() && projectRoot.IndexOf('\\') >= 0
                ? projectRoot.Replace('\\', '/')
                : projectRoot;
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(osRoot));
        }
        catch
        {
            return false;
        }

        if (!Directory.Exists(fullRoot))
        {
            return false;
        }

        StringComparison pathCmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.IsNullOrEmpty(_watchedProjectRoot) &&
            !string.Equals(_watchedProjectRoot, fullRoot, pathCmp))
        {
            StopProjectWatches(watchPtr);
        }

        if (_assetsWatch.IsValid && _rawAssetsWatch.IsValid)
        {
            if (_projectWatch.IsValid)
            {
                AssetWatchSystem.Unwatch(watchPtr, _projectWatch);
                _projectWatch = AssetWatchHandle.Invalid;
            }

            return false;
        }

        bool attachedAny = false;
        string assetsDir = Path.Combine(fullRoot, EditorPackController.AssetsFolderName);
        string rawAssetsDir = Path.Combine(fullRoot, EditorPackController.RawAssetsFolderName);

        if (!_assetsWatch.IsValid && Directory.Exists(assetsDir))
        {
            _assetsWatch = AssetWatchSystem.WatchDirectory(
                watchPtr,
                assetsDir,
                "*",
                recursive: true,
                flags: AssetWatchFlags.SkipBuildAndHiddenDirs);
            if (_assetsWatch.IsValid)
            {
                attachedAny = true;
            }
        }

        if (!_rawAssetsWatch.IsValid && Directory.Exists(rawAssetsDir))
        {
            _rawAssetsWatch = AssetWatchSystem.WatchDirectory(
                watchPtr,
                rawAssetsDir,
                "*",
                recursive: true,
                flags: AssetWatchFlags.SkipBuildAndHiddenDirs);
            if (_rawAssetsWatch.IsValid)
            {
                attachedAny = true;
            }
        }

        if (_assetsWatch.IsValid || _rawAssetsWatch.IsValid)
        {
            if (_projectWatch.IsValid)
            {
                AssetWatchSystem.Unwatch(watchPtr, _projectWatch);
                _projectWatch = AssetWatchHandle.Invalid;
            }
        }
        else if (!_projectWatch.IsValid)
        {
            _projectWatch = AssetWatchSystem.WatchDirectory(
                watchPtr,
                fullRoot,
                "*",
                recursive: true,
                flags: AssetWatchFlags.SkipBuildAndHiddenDirs | AssetWatchFlags.SkipTopLevelBundlesAndBuild);
            if (_projectWatch.IsValid)
            {
                attachedAny = true;
            }
        }

        if (_assetsWatch.IsValid || _rawAssetsWatch.IsValid || _projectWatch.IsValid)
        {
            _watchedProjectRoot = fullRoot;
        }

        return attachedAny;
    }

    internal void StopProjectWatches(AssetWatchState* watchPtr)
    {
        if (watchPtr != null)
        {
            if (_assetsWatch.IsValid)
            {
                AssetWatchSystem.Unwatch(watchPtr, _assetsWatch);
            }

            if (_rawAssetsWatch.IsValid)
            {
                AssetWatchSystem.Unwatch(watchPtr, _rawAssetsWatch);
            }

            if (_projectWatch.IsValid)
            {
                AssetWatchSystem.Unwatch(watchPtr, _projectWatch);
            }
        }

        _assetsWatch = AssetWatchHandle.Invalid;
        _rawAssetsWatch = AssetWatchHandle.Invalid;
        _projectWatch = AssetWatchHandle.Invalid;
        _watchedProjectRoot = string.Empty;
    }

    private static bool IsRelativePathInsideRoot(string relativePath)
    {
        return !Path.IsPathRooted(relativePath) &&
            !relativePath.Equals("..", StringComparison.Ordinal) &&
            !relativePath.StartsWith("../", StringComparison.Ordinal) &&
            !relativePath.StartsWith("..\\", StringComparison.Ordinal);
    }

    internal static bool IsIgnoredHotReloadPath(string fullPath, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        if (fullPath.IndexOf('\0') >= 0)
        {
            return true;
        }

        string candidate = fullPath;
        bool hasProjectRelativeRoot = false;
        try
        {
            string normalizedFull = !OperatingSystem.IsWindows() && fullPath.IndexOf('\\') >= 0
                ? fullPath.Replace('\\', '/')
                : fullPath;
            bool fullIsRooted = Path.IsPathRooted(normalizedFull);

            if (!string.IsNullOrWhiteSpace(projectRoot) && projectRoot.IndexOf('\0') < 0)
            {
                string normalizedRoot = !OperatingSystem.IsWindows() && projectRoot.IndexOf('\\') >= 0
                    ? projectRoot.Replace('\\', '/')
                    : projectRoot;
                bool rootIsRooted = Path.IsPathRooted(normalizedRoot);

                string absRoot = Path.GetFullPath(normalizedRoot);
                string rel;
                if (fullIsRooted)
                {
                    rel = Path.GetRelativePath(absRoot, Path.GetFullPath(normalizedFull));
                }
                else if (rootIsRooted)
                {
                    rel = Path.GetRelativePath(absRoot, Path.GetFullPath(Path.Combine(absRoot, normalizedFull)));
                }
                else
                {
                    // Both projectRoot and fullPath are relative: try CWD-relative first
                    // (e.g. ("rel_proj/bundles/common.bpack", "rel_proj")), then fall back
                    // to project-relative (e.g. ("bundles/common.bpack", "rel_proj")).
                    rel = Path.GetRelativePath(absRoot, Path.GetFullPath(normalizedFull));
                    if (!IsRelativePathInsideRoot(rel))
                    {
                        rel = Path.GetRelativePath(absRoot, Path.GetFullPath(Path.Combine(absRoot, normalizedFull)));
                    }
                }

                if (IsRelativePathInsideRoot(rel))
                {
                    candidate = rel;
                    hasProjectRelativeRoot = true;
                }
            }
            else if (!fullIsRooted)
            {
                string cwd = Path.GetFullPath(Directory.GetCurrentDirectory());
                string rel = Path.GetRelativePath(cwd, Path.GetFullPath(Path.Combine(cwd, normalizedFull)));
                if (IsRelativePathInsideRoot(rel))
                {
                    candidate = rel;
                    hasProjectRelativeRoot = true;
                }
            }
        }
        catch
        {
        }

        string[] segments = candidate.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        string fileName = segments[segments.Length - 1];
        if (IsIgnoredHotReloadFileName(fileName))
        {
            return true;
        }

        // Check directory segments (exclude the final file name segment)
        int dirCount = segments.Length - 1;
        if (hasProjectRelativeRoot && dirCount > 0)
        {
            int topIdx = 0;
            while (topIdx < dirCount && segments[topIdx].Equals(".", StringComparison.Ordinal))
            {
                topIdx++;
            }

            if (topIdx < dirCount)
            {
                string topDir = segments[topIdx];
                if (topDir.Equals(EditorPackController.BundlesFolderName, StringComparison.OrdinalIgnoreCase) ||
                    topDir.Equals("build", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        for (int i = 0; i < dirCount; i++)
        {
            string seg = segments[i];
            if ((seg[0] == '.' && !seg.Equals(".", StringComparison.Ordinal) && !seg.Equals("..", StringComparison.Ordinal)) ||
                seg.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("dist", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIgnoredHotReloadFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        // Dotfiles (.DS_Store, .gitignore, .foo.png.swp, .#lock, etc.)
        if (fileName[0] == '.')
        {
            return true;
        }

        // Trailing tilde backups (hero.png~, main.blevel.json~)
        if (fileName[fileName.Length - 1] == '~')
        {
            return true;
        }

        // Office temp locks (~$...) and Emacs auto-saves (#...#)
        if (fileName.StartsWith("~$", StringComparison.Ordinal) ||
            (fileName.Length >= 2 && fileName[0] == '#' && fileName[fileName.Length - 1] == '#'))
        {
            return true;
        }

        // OS metadata files
        if (fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("ehthumbs.db", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("ehthumbs_vista.db", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Icon\r", StringComparison.Ordinal))
        {
            return true;
        }

        // Atomic-save temp, backup, editor swap, IDE safe-write, partial download, and lock files
        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".temp", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".swp", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".swo", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".swn", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".swx", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".orig", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".lck", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith("___jb_tmp___", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith("___jb_old___", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPreviewMediaAssetPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        if (fullPath.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string ext = Path.GetExtension(fullPath);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".tga", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".glb", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bglb", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".brig", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bpack", StringComparison.OrdinalIgnoreCase);
    }

    private void PollHotReloadEvents(AssetWatchState* watchPtr, string projectRoot, ref EngineWorld world)
    {
        List<(string Full, string Rel, long FileLength, long LastWriteUtcTicks)>? batch = null;
        while (AssetWatchSystem.PollChanged(watchPtr, out AssetWatchEvent ev))
        {
            string full = ev.FullPath.Length > 0 ? ev.FullPath.ToString() : string.Empty;
            string rel = ev.RelativePath.Length > 0 ? ev.RelativePath.ToString() : full;
            batch ??= new List<(string Full, string Rel, long FileLength, long LastWriteUtcTicks)>(8);
            batch.Add((full, rel, ev.FileLength, ev.LastWriteUtcTicks));
        }

        if (batch != null)
        {
            _ = ProcessHotReloadEntries(batch, projectRoot, ref world);
        }
    }

    internal int ProcessHotReloadPaths(IReadOnlyList<string> fullPaths, string projectRoot, ref EngineWorld world)
    {
        if (fullPaths == null || fullPaths.Count == 0)
        {
            return 0;
        }

        var batch = new List<(string Full, string Rel, long FileLength, long LastWriteUtcTicks)>(fullPaths.Count);
        for (int i = 0; i < fullPaths.Count; i++)
        {
            string full = fullPaths[i] ?? string.Empty;
            string rel = full;
            if (!string.IsNullOrWhiteSpace(full) && !string.IsNullOrWhiteSpace(projectRoot))
            {
                try
                {
                    rel = Path.GetRelativePath(projectRoot, full).Replace('\\', '/');
                }
                catch
                {
                    rel = full;
                }
            }

            batch.Add((full, rel, -1L, -1L));
        }

        return ProcessHotReloadEntries(batch, projectRoot, ref world);
    }

    private int ProcessHotReloadEntries(
        List<(string Full, string Rel, long FileLength, long LastWriteUtcTicks)> entries,
        string projectRoot,
        ref EngineWorld world)
    {
        bool hadFailedBefore = _stageAssets.HasFailedAssets;
        int processedCount = 0;
        bool packJsonChanged = false;
        List<string>? changedMediaPaths = null;

        for (int i = 0; i < entries.Count; i++)
        {
            string full = entries[i].Full;
            string rel = entries[i].Rel;

            if (!string.IsNullOrEmpty(full) &&
                (IsIgnoredHotReloadPath(full, projectRoot) ||
                 IsSuppressedInternalSave(full, entries[i].FileLength, entries[i].LastWriteUtcTicks)))
            {
                continue;
            }

            _hotReloadEventCount++;
            processedCount++;

            if (!string.IsNullOrEmpty(full))
            {
                if (string.Equals(Path.GetFileName(full), "pack.json", StringComparison.OrdinalIgnoreCase))
                {
                    packJsonChanged = true;
                }
                else if (IsPreviewMediaAssetPath(full) ||
                         _stageAssets.ContainsLoadedFile(full) ||
                         _stageAssets.ContainsFailedFile(full))
                {
                    changedMediaPaths ??= new List<string>(4);
                    changedMediaPaths.Add(full);
                }
            }

            _console.Info($"[Hot-Reload] Detected file change: '{rel}'");

            if (!string.IsNullOrEmpty(full))
            {
                if (full.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) &&
                    _stageAssets.InvalidateProjectShaderIfAffected(full, ref world))
                {
                    _uiWorkspace.MarkAssetsDirty();
                }

                HandleHotReloadFileChanged(full, projectRoot, in world);
            }
        }

        if (processedCount > 0)
        {
            bool mediaAssetChanged = changedMediaPaths != null && changedMediaPaths.Count > 0;
            if (packJsonChanged || mediaAssetChanged)
            {
                _stageAssets.RefreshProjectIndexForHotReload(
                    projectRoot,
                    changedMediaPaths,
                    ref world,
                    out bool reloadedProjectAssets,
                    out bool syncedRegionsInPlace,
                    out bool workspacesNeedRefresh);
                _stageAssets.LogPendingIndexWarnings(_console);

                if (reloadedProjectAssets || syncedRegionsInPlace || workspacesNeedRefresh || hadFailedBefore)
                {
                    _levelWorkspace.MarkSceneDirty();
                    _uiWorkspace.MarkAssetsDirty();
                    _vfxWorkspace.MarkAssetsDirty();
                }
            }

            _assetBrowser.Refresh();
            _packController.RefreshStaleStatus(projectRoot);
        }

        return processedCount;
    }

    internal void HandleHotReloadFileChanged(string fullPath, string projectRoot, in EngineWorld world)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        if (EditorThumbnailCache.IsSupportedImageFile(fullPath))
        {
            _thumbnailCache.InvalidatePath(fullPath);
        }

        int sceneIdx = _levelWorkspace.FindSceneIndexByFilePath(fullPath);
        if (sceneIdx >= 0)
        {
            LevelSceneSlot slot = _levelWorkspace.Scenes[sceneIdx];
            if (slot.Doc.IsDirty)
            {
                _console.Warn($"[Hot-Reload] Skipping auto-reload of '{slot.Doc.DisplayName}' due to unsaved local edits.");
            }
            else if (_levelWorkspace.ReloadSceneAt(sceneIdx, out string reloadErr))
            {
                _stageAssets.ClearFailedCache();
                _console.Info($"[Hot-Reload] Reloaded level scene '{slot.Doc.DisplayName}'.");
            }
            else
            {
                _console.Error($"[Hot-Reload] Failed to reload '{slot.Doc.DisplayName}': {reloadErr}");
            }
        }

        if (fullPath.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
            if (AreSameFilePath(_vfxWorkspace.LookDoc.FilePath, fullPath))
            {
                if (_vfxWorkspace.LookDoc.IsDirty)
                {
                    _console.Warn($"[Hot-Reload] Skipping auto-reload of Look preset '{_vfxWorkspace.LookDoc.DisplayName}' due to unsaved local edits.");
                }
                else if (File.Exists(fullPath))
                {
                    if (_vfxWorkspace.LookDoc.TryLoadFromFile(fullPath, out string lookErr))
                    {
                        _console.Info($"[Hot-Reload] Reloaded Look preset '{_vfxWorkspace.LookDoc.DisplayName}'.");
                    }
                    else
                    {
                        _console.Error($"[Hot-Reload] Failed to reload Look preset '{_vfxWorkspace.LookDoc.DisplayName}': {lookErr}");
                    }
                }
            }

            if (_levelWorkspace.TryReloadReferencedLook(fullPath, projectRoot, in world, out bool matchedActive, out string levelLookErr))
            {
                if (matchedActive)
                {
                    _console.Info($"[Hot-Reload] Refreshed active level lighting from Look preset '{Path.GetFileName(fullPath)}'.");
                }
            }
            else if (matchedActive && !string.IsNullOrEmpty(levelLookErr))
            {
                _console.Error($"[Hot-Reload] Failed to refresh active level Look preset: {levelLookErr}");
            }
        }

        if (fullPath.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            if (AreSameFilePath(_vfxWorkspace.VfxDoc.FilePath, fullPath))
            {
                if (_vfxWorkspace.VfxDoc.IsDirty)
                {
                    _console.Warn($"[Hot-Reload] Skipping auto-reload of VFX preset '{_vfxWorkspace.VfxDoc.DisplayName}' due to unsaved local edits.");
                }
                else if (File.Exists(fullPath))
                {
                    if (_vfxWorkspace.VfxDoc.TryLoadFromFile(fullPath, out string vfxErr))
                    {
                        _stageAssets.ClearFailedCache();
                        _vfxWorkspace.MarkAssetsDirty();
                        _console.Info($"[Hot-Reload] Reloaded VFX preset '{_vfxWorkspace.VfxDoc.DisplayName}'.");
                    }
                    else
                    {
                        _console.Error($"[Hot-Reload] Failed to reload VFX preset '{_vfxWorkspace.VfxDoc.DisplayName}': {vfxErr}");
                    }
                }
            }

            if (_levelWorkspace.TryRefreshReferencedVfx(fullPath, projectRoot))
            {
                _stageAssets.ClearFailedCache();
                _console.Info($"[Hot-Reload] Refreshed level viewport from VFX preset '{Path.GetFileName(fullPath)}'.");
            }
        }

        if (fullPath.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase) &&
            AreSameFilePath(_uiWorkspace.Doc.FilePath, fullPath))
        {
            if (_uiWorkspace.Doc.IsDirty)
            {
                _console.Warn($"[Hot-Reload] Skipping auto-reload of UI layout '{_uiWorkspace.Doc.DisplayName}' due to unsaved local edits.");
            }
            else if (File.Exists(fullPath))
            {
                if (_uiWorkspace.Doc.TryLoadFromFile(fullPath, out string uiErr))
                {
                    _stageAssets.ClearFailedCache();
                    _uiWorkspace.UnlockInspector();
                    _uiWorkspace.MarkLayoutDirty();
                    _console.Info($"[Hot-Reload] Reloaded UI layout '{_uiWorkspace.Doc.DisplayName}'.");
                }
                else
                {
                    _console.Error($"[Hot-Reload] Failed to reload UI layout '{_uiWorkspace.Doc.DisplayName}': {uiErr}");
                }
            }
        }

        if (LevelWorkspace.IsTilemapFileExtension(fullPath) &&
            _levelWorkspace.TryRefreshReferencedTilemap(fullPath, projectRoot))
        {
            _console.Info($"[Hot-Reload] Refreshed level viewport from tilemap '{Path.GetFileName(fullPath)}'.");
        }
    }

    internal bool PreparePlayLaunch(string projectRoot)
    {
        EngineWorld emptyWorld = default;
        return PreparePlayLaunch(projectRoot, in emptyWorld);
    }

    internal bool PreparePlayLaunch(string projectRoot, in EngineWorld world)
    {
        if (_playController.State == EditorPlayState.Building)
        {
            _console.Info("[Build] Build already in progress (press Shift+F5 to cancel).");
            return false;
        }

        if (_playController.AutoSaveOnPlay)
        {
            AutoSavePathedDirtyDocuments(projectRoot, in world);
        }

        if (_packController.IsPacking)
        {
            if (_playController.State == EditorPlayState.Running)
            {
                _playController.Stop(_console);
            }

            _pendingPlayAfterPack = true;
            _console.Info("[Play] Waiting for active asset pack to finish before launching...");
            return false;
        }

        if (_autoPackStaleOnPlay)
        {
            if (_packController.StartPackStale(projectRoot, _console, out int staleCount, out string staleError))
            {
                if (_playController.State == EditorPlayState.Running)
                {
                    _playController.Stop(_console);
                }

                _pendingPlayAfterPack = true;
                _console.Info($"[Play] Packing {staleCount} stale bundle(s) before launch...");
                return false;
            }

            if (!string.IsNullOrEmpty(staleError))
            {
                _console.Error($"[Play] Launch aborted: {staleError}");
                return false;
            }
        }

        return true;
    }

    private void LaunchPlayNow(string projectRoot)
    {
        BringProjectData projData = GetEffectiveProjectData(projectRoot);
        _playController.StartPlay(projectRoot, in projData, _options.GameExePath, _options.ExplicitGameExe, _console);
    }

    internal void PollPackAndPendingPlay(string projectRoot, out bool shouldLaunchPlayNow)
    {
        EngineWorld emptyWorld = default;
        PollPackAndPendingPlay(projectRoot, ref emptyWorld, out shouldLaunchPlayNow, watchPtr: null);
    }

    internal void PollPackAndPendingPlay(string projectRoot, ref EngineWorld world, out bool shouldLaunchPlayNow, AssetWatchState* watchPtr = null)
    {
        shouldLaunchPlayNow = false;
        _packController.Poll(_console, out bool refreshAssetsAfterPack, out EditorPackOutcome packOutcome);
        if (packOutcome != EditorPackOutcome.None)
        {
            AssetWatchState* effectiveWatch = watchPtr != null ? watchPtr : _activeWatchPtr;
            EnsureProjectWatchesAttached(effectiveWatch, projectRoot);
            _packController.RefreshStaleStatus(projectRoot);
        }

        if (refreshAssetsAfterPack)
        {
            _assetBrowser.Refresh();
            _thumbnailCache.InvalidateStaleEntries();
            _stageAssets.RefreshProjectIndex(projectRoot, ref world, reloadLoadedAssets: true);
            _stageAssets.LogPendingIndexWarnings(_console);
            _levelWorkspace.MarkSceneDirty();
            _uiWorkspace.MarkAssetsDirty();
            _vfxWorkspace.MarkAssetsDirty();
        }

        if (_pendingPlayAfterPack && packOutcome != EditorPackOutcome.None)
        {
            _pendingPlayAfterPack = false;
            if (packOutcome == EditorPackOutcome.Succeeded)
            {
                shouldLaunchPlayNow = true;
            }
            else if (packOutcome == EditorPackOutcome.Cancelled)
            {
                _console.Warn("[Play] Launch aborted because asset packing was cancelled.");
            }
            else
            {
                _console.Error("[Play] Launch aborted because asset packing did not succeed.");
            }
        }
    }

    private void StartOrRestartPlay(string projectRoot, in EngineWorld world)
    {
        if (PreparePlayLaunch(projectRoot, in world))
        {
            LaunchPlayNow(projectRoot);
        }
    }

    internal void StopPlay()
    {
        bool hadPendingPackPlay = _pendingPlayAfterPack;
        _pendingPlayAfterPack = false;
        if (hadPendingPackPlay && _packController.IsPacking)
        {
            _packController.Cancel();
            _console.Warn("[Play] Cancelled pending launch while packing assets.");
        }

        _playController.Stop(_console);
    }

    private void CancelAssetPacking()
    {
        if (_pendingPlayAfterPack)
        {
            _pendingPlayAfterPack = false;
            _console.Warn("[Play] Cancelled pending launch while packing assets.");
        }

        _packController.Cancel();
    }

    internal int AutoSavePathedDirtyDocuments(string? projectRoot = null)
    {
        EngineWorld emptyWorld = default;
        return AutoSavePathedDirtyDocuments(projectRoot, in emptyWorld);
    }

    internal int AutoSavePathedDirtyDocuments(string? projectRoot, in EngineWorld world)
    {
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _assetBrowser.ProjectRoot;
        int savedCount = 0;
        int unpathedCount = 0;

        if (_vfxWorkspace.VfxDoc.IsDirty)
        {
            if (!string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath))
            {
                if (_vfxWorkspace.VfxDoc.Save(out string err))
                {
                    RecordInternalSave(_vfxWorkspace.VfxDoc.FilePath);
                    savedCount++;
                    OnVfxPresetSaved(_vfxWorkspace.VfxDoc.FilePath, effectiveRoot, allowBrowserRefresh: false);
                }
                else
                {
                    _console.Error($"[Play] Auto-save VFX failed: {err}");
                }
            }
            else
            {
                unpathedCount++;
            }
        }

        if (_vfxWorkspace.LookDoc.IsDirty)
        {
            if (!string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath))
            {
                if (_vfxWorkspace.LookDoc.Save(out string err))
                {
                    RecordInternalSave(_vfxWorkspace.LookDoc.FilePath);
                    savedCount++;
                    OnLookPresetSaved(_vfxWorkspace.LookDoc.FilePath, effectiveRoot, in world, allowBrowserRefresh: false);
                }
                else
                {
                    _console.Error($"[Play] Auto-save Look failed: {err}");
                }
            }
            else
            {
                unpathedCount++;
            }
        }

        for (int i = 0; i < _levelWorkspace.Scenes.Count; i++)
        {
            LevelSceneSlot slot = _levelWorkspace.Scenes[i];
            if (!slot.Doc.IsDirty)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(slot.Doc.FilePath))
            {
                if (slot.Doc.Save(out string err))
                {
                    RecordInternalSave(slot.Doc.FilePath);
                    savedCount++;
                }
                else
                {
                    _console.Error($"[Play] Auto-save Level failed for '{slot.Doc.DisplayName}': {err}");
                }
            }
            else
            {
                unpathedCount++;
            }
        }

        if (_uiWorkspace.Doc.IsDirty)
        {
            if (!string.IsNullOrEmpty(_uiWorkspace.Doc.FilePath))
            {
                if (_uiWorkspace.Doc.Save(out string err))
                {
                    RecordInternalSave(_uiWorkspace.Doc.FilePath);
                    savedCount++;
                }
                else
                {
                    _console.Error($"[Play] Auto-save UI Layout failed: {err}");
                }
            }
            else
            {
                unpathedCount++;
            }
        }

        if (savedCount > 0)
        {
            _console.Info($"[Play] Auto-saved {savedCount} dirty document(s) before Play.");
            _assetBrowser.Refresh();
        }

        if (unpathedCount > 0)
        {
            _console.Warn($"[Play] {unpathedCount} unsaved document(s) have no file path yet (use Save As to persist); continuing Play.");
        }

        return savedCount;
    }

    private BringProjectData GetEffectiveProjectData(string projectRoot)
    {
        if (_hasProjectData)
        {
            return _projectData;
        }

        if (!string.IsNullOrWhiteSpace(_projectFilePath) &&
            BringProjectSystem.TryLoadFromFile(_projectFilePath, out BringProjectData loaded, out _))
        {
            return loaded;
        }

        if (BringProjectSystem.TryFindInDirectory(projectRoot, out _, out BringProjectData discovered, out _))
        {
            return discovered;
        }

        return default;
    }

    internal bool SaveProjectManifest(string projectRoot, out string savedPath, out string error)
    {
        savedPath = string.Empty;
        error = string.Empty;

        try
        {
            string fullRoot = string.IsNullOrWhiteSpace(projectRoot)
                ? Directory.GetCurrentDirectory()
                : Path.GetFullPath(projectRoot);
            Directory.CreateDirectory(fullRoot);

            string targetPath;
            if (!string.IsNullOrWhiteSpace(_projectFilePath))
            {
                targetPath = Path.GetFullPath(_projectFilePath);
            }
            else if (BringProjectSystem.TryFindInDirectory(fullRoot, out string existingBproj, out _, out _))
            {
                targetPath = existingBproj;
            }
            else
            {
                string defaultName = !string.IsNullOrWhiteSpace(_projectName)
                    ? _projectName.Trim()
                    : DeriveProjectNameFromDirectory(fullRoot);
                string fileStem = SanitizeProjectFileStem(defaultName);
                targetPath = Path.Combine(fullRoot, fileStem + ".bproj");
            }

            BringProjectData data;
            if (File.Exists(targetPath) && BringProjectSystem.TryLoadFromFile(targetPath, out BringProjectData onDisk, out _))
            {
                data = onDisk;
            }
            else if (_hasProjectData)
            {
                data = _projectData;
            }
            else
            {
                data = BringProjectData.Default;
                string derivedName = !string.IsNullOrWhiteSpace(_projectName)
                    ? _projectName.Trim()
                    : DeriveProjectNameFromDirectory(fullRoot);
                data.Name = FixedString64.From(derivedName);
                if (BringProjectSystem.TryDetectGameCsproj(fullRoot, in data, out string detectedCsproj) &&
                    TryMakeRelativePathUnderRoot(fullRoot, detectedCsproj, out string relCsproj))
                {
                    data.ProjectFile = FixedString256.From(relCsproj);
                }

                if (!string.IsNullOrWhiteSpace(_options.GameExePath) &&
                    BringProjectSystem.TryResolveProjectPath(fullRoot, _options.GameExePath.AsSpan(), out string explicitGameExe) &&
                    File.Exists(explicitGameExe) &&
                    BringProjectSystem.IsPlatformRunnableFile(explicitGameExe) &&
                    TryMakeRelativePathUnderRoot(fullRoot, explicitGameExe, out string relExplicitExe))
                {
                    data.GameExe = FixedString256.From(relExplicitExe);
                }
                else if (BringProjectSystem.TryDetectGameExecutable(fullRoot, in data, out string detectedExe) &&
                         TryMakeRelativePathUnderRoot(fullRoot, detectedExe, out string relDetectedExe))
                {
                    data.GameExe = FixedString256.From(relDetectedExe);
                }
            }

            if (data.SchemaVersion < 1)
            {
                data.SchemaVersion = BringProjectData.CurrentSchemaVersion;
            }

            if (data.Name.Length <= 0)
            {
                string fallbackName = !string.IsNullOrWhiteSpace(_projectName)
                    ? _projectName.Trim()
                    : DeriveProjectNameFromDirectory(fullRoot);
                data.Name = FixedString64.From(fallbackName);
            }

            // Update engine_version only if blank
            if (data.EngineVersion.Length <= 0)
            {
                data.EngineVersion = FixedString64.From(BringProjectSystem.NormalizeEngineVersion(EngineInfo.Version.AsSpan()));
            }

            // Update default_workspace to match active workspace
            data.DefaultWorkspace = _activeWorkspace switch
            {
                EditorWorkspaceKind.VfxLook => BringProjectWorkspace.Vfx,
                EditorWorkspaceKind.Ui => BringProjectWorkspace.Ui,
                _ => BringProjectWorkspace.Level,
            };

            // Update startup_scene when a primary level is open and resides inside projectRoot
            if (_levelWorkspace.Scenes.Count > 0)
            {
                string? primaryLevelPath = _levelWorkspace.Scenes[0].Doc.FilePath;
                if (!string.IsNullOrWhiteSpace(primaryLevelPath) &&
                    TryMakeRelativePathUnderRoot(fullRoot, primaryLevelPath, out string relStartup))
                {
                    data.StartupScene = FixedString256.From(relStartup);
                }
            }

            BringProjectSystem.SaveToFile(targetPath, in data);
            RecordInternalSave(targetPath);

            _projectFilePath = targetPath;
            _projectName = data.Name.ToString();
            _projectData = data;
            _hasProjectData = true;
            savedPath = targetPath;

            _console.Info($"Saved project manifest: '{targetPath}'");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _console.Error($"Failed to save project manifest (.bproj): {error}");
            return false;
        }
    }

    private static string DeriveProjectNameFromDirectory(string fullRoot)
    {
        string trimmed = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? "Untitled" : leaf;
    }

    private static string SanitizeProjectFileStem(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Untitled";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        string trimmed = name.Trim();
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            bool isInvalid = false;
            for (int j = 0; j < invalid.Length; j++)
            {
                if (c == invalid[j])
                {
                    isInvalid = true;
                    break;
                }
            }

            sb.Append(isInvalid ? '_' : c);
        }

        string cleaned = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Untitled" : cleaned;
    }

    private static bool TryMakeRelativePathUnderRoot(string rootDir, string filePath, out string relativePosix)
    {
        relativePosix = string.Empty;
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullFile = Path.GetFullPath(filePath);
            string rel = Path.GetRelativePath(fullRoot, fullFile);
            if (string.IsNullOrEmpty(rel) ||
                Path.IsPathRooted(rel) ||
                rel == "." ||
                rel == ".." ||
                rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }

            relativePosix = rel.Replace('\\', '/');
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RunBringPacker(string projectRoot)
    {
        _packController.StartPackAll(projectRoot, _console);
    }

    private string GetActiveDocumentBanner() => _activeWorkspace switch
    {
        EditorWorkspaceKind.VfxLook =>
            $"VFX: {_vfxWorkspace.VfxDoc.DisplayName}{(_vfxWorkspace.VfxDoc.IsDirty ? "*" : "")}  |  Look: {_vfxWorkspace.LookDoc.DisplayName}{(_vfxWorkspace.LookDoc.IsDirty ? "*" : "")}",
        EditorWorkspaceKind.Level =>
            GetLevelDocumentBanner(),
        _ =>
            $"UI: {_uiWorkspace.Doc.DisplayName}{(_uiWorkspace.Doc.IsDirty ? "*" : "")}",
    };

    private string GetLevelDocumentBanner()
    {
        int sceneCount = _levelWorkspace.Scenes.Count;
        int additiveCount = sceneCount - 1;
        int activeIdx = _levelWorkspace.ActiveSceneIndex;
        string activeName = _levelWorkspace.ActiveScene.Doc.DisplayName;
        string activeDirty = _levelWorkspace.ActiveScene.Doc.IsDirty ? "*" : string.Empty;

        int dirtyAdditiveCount = 0;
        for (int i = 0; i < sceneCount; i++)
        {
            if (i != activeIdx && _levelWorkspace.Scenes[i].Doc.IsDirty)
            {
                dirtyAdditiveCount++;
            }
        }

        if (additiveCount <= 0)
        {
            return $"Level: {activeName}{activeDirty}";
        }

        return dirtyAdditiveCount > 0
            ? $"Level: {activeName}{activeDirty} (+{additiveCount} additive, {dirtyAdditiveCount} dirty)"
            : $"Level: {activeName}{activeDirty} (+{additiveCount} additive)";
    }

    internal string BuildWindowTitle()
    {
        string banner = GetActiveDocumentBanner();
        if (!string.IsNullOrWhiteSpace(_projectName))
        {
            return $"Bring Editor — {_projectName} — {banner}";
        }

        return $"Bring Editor — {banner}";
    }

    private void UpdateWindowTitle(ref PlatformWindow win)
    {
        string title = BuildWindowTitle();
        if (!string.Equals(title, _lastWindowTitle, StringComparison.Ordinal))
        {
            _lastWindowTitle = title;
            PlatformSystem.SetWindowTitle(ref win, title);
        }
    }

    /// <summary>
    /// Deterministic, non-GPU CLI self-test (<c>--headless</c>) verifying all 3 workspaces, JSON round-trip save/load,
    /// Undo/Redo, 3D gizmo projection &amp; ray picking, LDtk &amp; Tiled tilemap import, UI layout hit-testing,
    /// and zero native memory leaks (<c>NativeMemoryTracker.LiveBytes == 0</c>).
    /// </summary>
    public static int RunHeadlessSelfTest(EditorLaunchOptions? launchOptions = null)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bring_editor_selftest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        long liveBefore = NativeMemoryTracker.LiveBytes;
        try
        {
            EngineAllocators alloc = EngineAllocators.Create(
                persistentBytes: 16 * 1024 * 1024,
                frameBytes: 4 * 1024 * 1024,
                scratchBytes: 8 * 1024 * 1024,
                dynamicBytes: 2 * 1024 * 1024);

            EngineWorld world = default;
            var stageAssets = new PreviewStageAssets();
            var vfxWs = new VfxLookWorkspace();
            var levelWs = new LevelWorkspace();
            var uiWs = new UiWorkspace();

            try
            {
                world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 1024, maxParticles: 4096);
                stageAssets.Initialize(ref world, ref alloc);

                // --- 1. Workspace 1: VFX & Look-Dev ---
                vfxWs.Initialize(ref world, ref alloc, stageAssets);
                vfxWs.SetActive(ref world, true);
                vfxWs.VfxDoc.Preset.EmitRate = 120f;
                vfxWs.VfxDoc.Preset.InitialBurst = 12;
                vfxWs.VfxDoc.CommitUndo();
                vfxWs.VfxDoc.Preset.EmitRate = 240f;
                vfxWs.VfxDoc.CommitUndo();
                if (!vfxWs.TryUndo(ref world, tempDir, ref alloc, stageAssets) || MathF.Abs(vfxWs.VfxDoc.Preset.EmitRate - 120f) > 1e-3f)
                {
                    throw new InvalidOperationException("VFX Undo failed.");
                }

                if (!vfxWs.TryRedo(ref world, tempDir, ref alloc, stageAssets) || MathF.Abs(vfxWs.VfxDoc.Preset.EmitRate - 240f) > 1e-3f)
                {
                    throw new InvalidOperationException("VFX Redo failed.");
                }

                for (int step = 0; step < 15; step++)
                {
                    alloc.BeginFrame();
                    vfxWs.StepCamera(ref world);
                    EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);
                }

                if (world.Particles.ParticleCount <= 0)
                {
                    throw new InvalidOperationException("VfxLookWorkspace emitted 0 particles in headless simulation.");
                }

                string vfxPath = Path.Combine(tempDir, "test.vfx.json");
                string lookPath = Path.Combine(tempDir, "test.look.json");
                if (!vfxWs.VfxDoc.SaveAs(vfxPath, out string err))
                {
                    throw new InvalidOperationException($"VFX save failed: {err}");
                }

                vfxWs.LookDoc.Preset.Lighting.SunIntensity = 2.75f;
                vfxWs.LookDoc.Preset.PostFx.BloomIntensity = 0.65f;
                vfxWs.LookDoc.CommitUndo();
                if (!vfxWs.LookDoc.SaveAs(lookPath, out err))
                {
                    throw new InvalidOperationException($"Look save failed: {err}");
                }

                var vfxReload = new VfxDocument();
                if (!vfxReload.TryLoadFromFile(vfxPath, out err) || MathF.Abs(vfxReload.Preset.EmitRate - 240f) > 1e-3f)
                {
                    throw new InvalidOperationException($"VFX reload round-trip failed: {err}");
                }

                var lookReload = new LookDocument();
                if (!lookReload.TryLoadFromFile(lookPath, out err) || MathF.Abs(lookReload.Preset.PostFx.BloomIntensity - 0.65f) > 1e-3f)
                {
                    throw new InvalidOperationException($"Look reload round-trip failed: {err}");
                }

                // P2-M6: Look-tab routing & Undo/Redo on LookDoc
                vfxWs.SelectLookTab();
                if (!vfxWs.IsLookTabActive)
                {
                    throw new InvalidOperationException("VfxLookWorkspace.SelectLookTab failed to activate Look tab.");
                }

                vfxWs.ApplyLookTemplate("neon");
                if (!vfxWs.TryUndo(ref world, tempDir, ref alloc, stageAssets) ||
                    MathF.Abs(vfxWs.LookDoc.Preset.PostFx.BloomIntensity - 0.65f) > 1e-3f)
                {
                    throw new InvalidOperationException("VfxLookWorkspace Look-tab Undo failed.");
                }

                vfxWs.SetActive(ref world, false);

                // --- 2. Workspace 2: Level Placement + Gizmo Math + LDtk/Tiled Import ---
                levelWs.Initialize(ref world, ref alloc, stageAssets, tempDir);
                levelWs.SetActive(ref world, true);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

                CameraData* levelCam = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);
                if (levelCam == null)
                {
                    throw new InvalidOperationException("LevelWorkspace camera invalid.");
                }

                // Gizmo projection, clipping, and ray picking check
                Vector2 vpMin = new Vector2(100f, 60f);
                Vector2 vpSize = new Vector2(960f, 540f);
                if (!ViewportGizmos.WorldToScreen(new Vec3(0f, 0.2f, 0f), in levelCam->ViewProjMatrix, vpMin, vpSize, out Vector2 heroScreen, out float clipW) || clipW <= 0f)
                {
                    throw new InvalidOperationException("ViewportGizmos.WorldToScreen failed on hero crystal.");
                }

                if (!ViewportGizmos.TryProjectClippedSegment(new Vec3(0f, 0f, 0f), new Vec3(0f, 0f, 50f), in levelCam->ViewProjMatrix, vpMin, vpSize, out _, out _))
                {
                    throw new InvalidOperationException("ViewportGizmos.TryProjectClippedSegment failed.");
                }

                if (!levelWs.PickAtScreenPos(in world, in levelCam->InvViewProjMatrix, heroScreen, vpMin, vpSize))
                {
                    throw new InvalidOperationException("LevelWorkspace ray picking failed on visible hero object.");
                }

                // Undo/Redo check on LevelDocument
                int initialObjs = levelWs.Doc.Objects.Count;
                levelWs.Doc.Objects.Add(LevelObjectData.Default);
                levelWs.Doc.CommitUndo();
                if (!levelWs.TryUndo() || levelWs.Doc.Objects.Count != initialObjs)
                {
                    throw new InvalidOperationException("LevelWorkspace Undo failed.");
                }

                if (!levelWs.TryRedo() || levelWs.Doc.Objects.Count != initialObjs + 1)
                {
                    throw new InvalidOperationException("LevelWorkspace Redo failed.");
                }

                // P2-H5: Parent-child world-space gizmo origin, parent-local delta conversion, and FocusSelected
                int parentIdx = levelWs.Doc.Objects.Count;
                LevelObjectData parentObj = LevelObjectData.Default;
                parentObj.Id = StringId.Hash("gizmo_parent");
                parentObj.Name = FixedString64.From("GizmoParent");
                parentObj.Kind = LevelObjectKind.Empty;
                parentObj.Position = new Vec3(10f, 0f, 0f);
                parentObj.RotationEulerDeg = new Vec3(0f, 90f, 0f);
                levelWs.Doc.Objects.Add(parentObj);

                int childIdx = levelWs.Doc.Objects.Count;
                LevelObjectData childObj = LevelObjectData.Default;
                childObj.Id = StringId.Hash("gizmo_child");
                childObj.Name = FixedString64.From("GizmoChild");
                childObj.Kind = LevelObjectKind.Empty;
                childObj.ParentIndex = parentIdx;
                childObj.Position = new Vec3(1f, 0f, 0f);
                levelWs.Doc.Objects.Add(childObj);
                levelWs.Doc.CommitUndo();

                levelWs.MarkSceneDirty();
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                Vec3 childWorldBefore = levelWs.GetObjectWorldPosition(in world, childIdx);
                if (Vec3.Distance(childWorldBefore, new Vec3(10f, 0f, -1f)) > 1e-2f)
                {
                    throw new InvalidOperationException($"Parented child world position mismatch: {childWorldBefore}.");
                }

                if (!levelWs.ApplyWorldTranslationDelta(ref world, childIdx, new Vec3(2f, 0f, 0f)))
                {
                    throw new InvalidOperationException("ApplyWorldTranslationDelta failed for parented child.");
                }

                Vec3 childWorldAfter = levelWs.GetObjectWorldPosition(in world, childIdx);
                if (Vec3.Distance(childWorldAfter, new Vec3(12f, 0f, -1f)) > 1e-2f)
                {
                    throw new InvalidOperationException($"World-to-parent-local gizmo conversion mismatch: {childWorldAfter}.");
                }

                levelWs.Select(LevelSelectionKind.Object, childIdx);
                levelWs.FocusSelected(in world);
                if (Vec3.Distance(levelWs.OrbitPivot, childWorldAfter) > 1e-2f)
                {
                    throw new InvalidOperationException($"FocusSelected used local pos instead of world pos: pivot={levelWs.OrbitPivot}, expected={childWorldAfter}.");
                }

                // LDtk & Tiled import check
                ReadOnlySpan<byte> sampleLdtk = "{\"defaultGridSize\":16,\"levels\":[{\"identifier\":\"LdtkStage\",\"pxWid\":32,\"pxHei\":32,\"layerInstances\":[{\"__type\":\"IntGrid\",\"__cWid\":2,\"__cHei\":2,\"__gridSize\":16,\"intGridCsv\":[1,0,1,1]},{\"__type\":\"Entities\",\"__cWid\":2,\"__cHei\":2,\"__gridSize\":16,\"entityInstances\":[{\"__identifier\":\"EnemySpawn\",\"px\":[16,16],\"fieldInstances\":[{\"__identifier\":\"hp\",\"__type\":\"Int\",\"__value\":50}]}]}]}]}"u8;
                if (!levelWs.ImportTilemapFromBytes(sampleLdtk, isLdtk: true, out string ldtkSummary, out err))
                {
                    throw new InvalidOperationException($"LDtk import failed: {err}");
                }

                ReadOnlySpan<byte> sampleTiled = "{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"name\":\"Ground\",\"width\":2,\"height\":2,\"data\":[1,0,1,1]},{\"type\":\"objectgroup\",\"name\":\"Triggers\",\"objects\":[{\"name\":\"GoalZone\",\"type\":\"Goal\",\"x\":8,\"y\":8,\"width\":16,\"height\":16}]}]}"u8;
                if (!levelWs.ImportTilemapFromBytes(sampleTiled, isLdtk: false, out string tiledSummary, out err))
                {
                    throw new InvalidOperationException($"Tiled import failed: {err}");
                }

                // P2-M3: Single-Undo on ImportTilemapFromFile + multi-tilemap LevelObjectKind.Tilemap + legacy header migration
                string tmjFile = Path.Combine(tempDir, "single_undo_test.tmj");
                File.WriteAllBytes(tmjFile, sampleTiled.ToArray());
                int objsBeforeImport = levelWs.Doc.Objects.Count;
                int undoCursorBeforeImport = levelWs.Doc.Undo.Cursor;
                if (!levelWs.ImportTilemapFromFile(tmjFile, out _, out err, tempDir))
                {
                    throw new InvalidOperationException($"ImportTilemapFromFile failed: {err}");
                }

                if (levelWs.Doc.Objects.Count != objsBeforeImport + 1 ||
                    levelWs.Doc.Objects[^1].Kind != LevelObjectKind.Tilemap ||
                    !string.Equals(levelWs.Doc.Objects[^1].AssetName.ToString(), "single_undo_test.tmj", StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(levelWs.Doc.TilemapPath))
                {
                    throw new InvalidOperationException("ImportTilemapFromFile did not add a clean LevelObjectKind.Tilemap object without polluting legacy TilemapPath.");
                }

                if (levelWs.Doc.Undo.Cursor != undoCursorBeforeImport + 1)
                {
                    throw new InvalidOperationException($"ImportTilemapFromFile committed multiple undo steps (before={undoCursorBeforeImport}, after={levelWs.Doc.Undo.Cursor}).");
                }

                if (!levelWs.TryUndo() || levelWs.Doc.Objects.Count != objsBeforeImport)
                {
                    throw new InvalidOperationException("Single Undo did not revert ImportTilemapFromFile cleanly.");
                }

                // Multi-tilemap support: project-relative 2-level .ldtk import (IntGrid + visual-only Tiles layer),
                // live preview scaling (tilePixelSize / PixelsPerUnit), off-origin PickByRay, and Save/Reload round-trip
                string tilemapDir = Path.Combine(tempDir, "assets", "tilemaps");
                Directory.CreateDirectory(tilemapDir);
                string multiStagePath = Path.Combine(tilemapDir, "multi_stage.ldtk");
                ReadOnlySpan<byte> multiStageLdtk = "{\"defaultGridSize\":16,\"levels\":[{\"identifier\":\"Stage0\",\"pxWid\":80,\"pxHei\":32,\"layerInstances\":[{\"__type\":\"IntGrid\",\"__cWid\":5,\"__cHei\":2,\"__gridSize\":16,\"intGridCsv\":[0,0,0,0,0,1,1,0,0,1]}]},{\"identifier\":\"Stage1VisualOnly\",\"pxWid\":64,\"pxHei\":64,\"layerInstances\":[{\"__type\":\"Tiles\",\"__cWid\":4,\"__cHei\":4,\"__gridSize\":16,\"gridTiles\":[{\"px\":[32,16],\"t\":3,\"f\":0}]}]}]}"u8;
                File.WriteAllBytes(multiStagePath, multiStageLdtk.ToArray());

                if (!levelWs.ImportTilemapFromFile("assets/tilemaps/multi_stage.ldtk", out _, out err, tempDir))
                {
                    throw new InvalidOperationException($"Project-relative ImportTilemapFromFile failed: {err}");
                }

                int firstTmIdx = levelWs.Doc.Objects.Count - 1;
                LevelObjectData firstTm = levelWs.Doc.Objects[firstTmIdx];
                if (firstTm.Kind != LevelObjectKind.Tilemap ||
                    firstTm.AssetName.ToString() != "assets/tilemaps/multi_stage.ldtk")
                {
                    throw new InvalidOperationException($"Project-relative ImportTilemapFromFile stored unexpected asset path: '{firstTm.AssetName}'.");
                }

                firstTm.Position = new Vec3(-20f, 4f, 0f);
                levelWs.Doc.Objects[firstTmIdx] = firstTm;

                if (!levelWs.ImportTilemapFromFile("assets/tilemaps/multi_stage.ldtk", out _, out err, tempDir))
                {
                    throw new InvalidOperationException($"Second multi-tilemap ImportTilemapFromFile failed: {err}");
                }

                int secondTmIdx = levelWs.Doc.Objects.Count - 1;
                LevelObjectData secondTm = levelWs.Doc.Objects[secondTmIdx];
                secondTm.Position = new Vec3(8f, 0f, -1f);
                secondTm.TilemapPixelsPerUnit = 32f;
                secondTm.TilemapLevelIndex = 1;
                levelWs.Doc.Objects[secondTmIdx] = secondTm;
                levelWs.RebuildScene(ref world, ref alloc, stageAssets, tempDir);

                Vec3 secondTmWorld = levelWs.GetObjectWorldPosition(in world, secondTmIdx);
                if (Vec3.Distance(secondTmWorld, new Vec3(8f, 0f, -1f)) > 1e-3f)
                {
                    throw new InvalidOperationException($"Second Tilemap world position mismatch: {secondTmWorld}.");
                }

                if (!levelWs.TryGetObjectLocalBounds(secondTmIdx, out Vec3 tm2LocalMin, out Vec3 tm2LocalMax) ||
                    Vec3.Distance(tm2LocalMin, new Vec3(1.01f, 1.01f, -0.125f)) > 1e-3f ||
                    Vec3.Distance(tm2LocalMax, new Vec3(1.49f, 1.49f, 0.125f)) > 1e-3f)
                {
                    throw new InvalidOperationException($"Visual-only LDtk Level 1 preview bounds did not respect TilePixelSize/PixelsPerUnit (16/32=0.5): min={tm2LocalMin}, max={tm2LocalMax}.");
                }

                // Off-origin ray pick against cell (4, 0) on firstTm (4.5 units away from firstTm.Position)
                if (!levelWs.PickByRay(in world, new Vec3(-15.5f, 4.5f, 6f), new Vec3(0f, 0f, -1f)) ||
                    levelWs.SelectionKind != LevelSelectionKind.Object ||
                    levelWs.SelectionIndex != firstTmIdx)
                {
                    throw new InvalidOperationException($"PickByRay failed on off-origin Tilemap cell (4, 0): kind={levelWs.SelectionKind}, idx={levelWs.SelectionIndex}, expected={firstTmIdx}.");
                }

                // Off-origin ray pick against visual-only cell (2, 2) on secondTm (1.77 units away from secondTm.Position)
                if (!levelWs.PickByRay(in world, new Vec3(9.25f, 1.25f, 4f), new Vec3(0f, 0f, -1f)) ||
                    levelWs.SelectionKind != LevelSelectionKind.Object ||
                    levelWs.SelectionIndex != secondTmIdx)
                {
                    throw new InvalidOperationException($"PickByRay failed on off-origin visual-only Tilemap cell (2, 2): kind={levelWs.SelectionKind}, idx={levelWs.SelectionIndex}, expected={secondTmIdx}.");
                }

                // Legacy header migration converts doc.TilemapPath into a normalized LevelObjectKind.Tilemap object and clears doc.TilemapPath
                int beforeMigrateCount = levelWs.Doc.Objects.Count;
                levelWs.Doc.TilemapPath = "./assets/tilemaps/legacy_room.ldtk";
                levelWs.MigrateLegacyHeaderTilemap(levelWs.ActiveSceneIndex);
                if (!string.IsNullOrEmpty(levelWs.Doc.TilemapPath) ||
                    levelWs.Doc.Objects.Count != beforeMigrateCount + 1 ||
                    levelWs.Doc.Objects[^1].Kind != LevelObjectKind.Tilemap ||
                    levelWs.Doc.Objects[^1].AssetName.ToString() != "assets/tilemaps/legacy_room.ldtk")
                {
                    throw new InvalidOperationException($"MigrateLegacyHeaderTilemap failed to normalize legacy header path: '{levelWs.Doc.Objects[^1].AssetName}'.");
                }

                string subDir = Path.Combine(tempDir, "sub");
                Directory.CreateDirectory(subDir);
                string relLevelPath = Path.Combine("sub", "rel_test.blevel.json");
                string absRelLevelPath = Path.Combine(tempDir, relLevelPath);
                if (!levelWs.Doc.SaveAs(absRelLevelPath, out err))
                {
                    throw new InvalidOperationException($"Relative level save failed: {err}");
                }

                var testApp = new EditorApp(new EditorLaunchOptions { ProjectDir = tempDir, Headless = true });
                testApp._vfxWorkspace.Initialize(ref world, ref alloc, stageAssets);
                testApp._levelWorkspace.Initialize(ref world, ref alloc, stageAssets, tempDir);
                testApp._uiWorkspace.Initialize(ref world, ref alloc, stageAssets);
                try
                {
                    testApp.OpenDocumentFile(string.Empty, ref world, ref alloc, tempDir);
                    testApp.OpenDocumentFile("bad\0path.blevel.json", ref world, ref alloc, tempDir);
                    testApp.OpenDocumentFile("missing.blevel.json", ref world, ref alloc, tempDir);
                    testApp.OpenDocumentFile(relLevelPath, ref world, ref alloc, tempDir);
                    if (!string.Equals(testApp._levelWorkspace.Doc.FilePath, Path.GetFullPath(absRelLevelPath), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("OpenDocumentFile did not resolve relative path against projectRoot.");
                    }

                    // P2-C2: Dynamic %s%n%p preset/node names safe in document model & banner formatting
                    testApp._vfxWorkspace.VfxDoc.Preset.Name = FixedString64.From("fx_%s%n%p");
                    testApp._vfxWorkspace.VfxDoc.FilePath = null;
                    testApp._vfxWorkspace.LookDoc.Preset.Name = FixedString64.From("lk_%s%n%p");
                    testApp._vfxWorkspace.LookDoc.FilePath = null;
                    testApp.SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                    string pctBanner = testApp.GetActiveDocumentBanner();
                    if (!pctBanner.Contains("fx_%s%n%p", StringComparison.Ordinal) ||
                        !pctBanner.Contains("lk_%s%n%p", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Banner formatting altered printf-like name: '{pctBanner}'.");
                    }

                    byte[] pctVfxBytes = VfxDataSystem.SerializeToUtf8(in testApp._vfxWorkspace.VfxDoc.Preset, indented: false);
                    if (!VfxDataSystem.TryLoadFromBytes(pctVfxBytes, out VfxPresetData pctVfxReload, out err) ||
                        pctVfxReload.Name.ToString() != "fx_%s%n%p")
                    {
                        throw new InvalidOperationException($"VFX %s%n%p round-trip failed: {err}");
                    }
                }
                finally
                {
                    testApp._levelWorkspace.Dispose(ref world, ref alloc);
                    testApp._uiWorkspace.Dispose();
                }

                string levelPath = Path.Combine(tempDir, "test.blevel.json");
                if (!levelWs.Doc.SaveAs(levelPath, out err))
                {
                    throw new InvalidOperationException($"Level save failed: {err}");
                }

                var levelReload = new LevelDocument();
                if (!levelReload.TryLoadFromFile(levelPath, out err) ||
                    levelReload.Objects.Count != levelWs.Doc.Objects.Count ||
                    levelReload.Markers.Count != levelWs.Doc.Markers.Count)
                {
                    throw new InvalidOperationException($"Level reload round-trip mismatch: {err}");
                }

                LevelObjectData reloadedSecondTm = levelReload.Objects[secondTmIdx];
                if (reloadedSecondTm.Kind != LevelObjectKind.Tilemap ||
                    reloadedSecondTm.AssetName.ToString() != "assets/tilemaps/multi_stage.ldtk" ||
                    MathF.Abs(reloadedSecondTm.TilemapPixelsPerUnit - 32f) > 1e-4f ||
                    reloadedSecondTm.TilemapLevelIndex != 1)
                {
                    throw new InvalidOperationException($"Reloaded Tilemap fields mismatch: kind={reloadedSecondTm.Kind}, asset='{reloadedSecondTm.AssetName}', ppu={reloadedSecondTm.TilemapPixelsPerUnit}, lvl={reloadedSecondTm.TilemapLevelIndex}.");
                }

                // --- 2b. Unity-Style Multi-Scene (Additive Sub-Scene) Regression Suite ---
                string sceneAPath = Path.Combine(tempDir, "scene_a.blevel.json");
                string sceneBPath = Path.Combine(tempDir, "scene_b.blevel.json");

                var docA = new LevelDocument();
                docA.NewEmpty("scene_a");
                LevelObjectData aParent = LevelObjectData.Default;
                aParent.Id = StringId.Hash("parent_prop");
                aParent.Name = FixedString64.From("ParentProp");
                aParent.Kind = LevelObjectKind.GltfModel;
                aParent.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                aParent.Position = new Vec3(-2.5f, 0.5f, 0f);
                aParent.Scale = Vec3.One;
                docA.Objects.Add(aParent);

                LevelObjectData aChild = LevelObjectData.Default;
                aChild.Id = StringId.Hash("child_prop");
                aChild.Name = FixedString64.From("ChildProp");
                aChild.Kind = LevelObjectKind.GltfModel;
                aChild.AssetName = FixedString256.From(PreviewStageAssets.PreviewCrystalAsset);
                aChild.ParentIndex = 0;
                aChild.Position = new Vec3(0f, 1.2f, 0f);
                aChild.Scale = new Vec3(0.6f, 0.6f, 0.6f);
                docA.Objects.Add(aChild);

                LevelObjectData aLight = LevelObjectData.Default;
                aLight.Id = StringId.Hash("light_a");
                aLight.Name = FixedString64.From("LightA");
                aLight.Kind = LevelObjectKind.PointLight;
                aLight.Position = new Vec3(-3f, 3f, 2f);
                aLight.Color = new ColorF(1f, 0.7f, 0.4f, 1f);
                aLight.LightRadius = 12f;
                aLight.LightIntensity = 2.5f;
                docA.Objects.Add(aLight);

                if (!docA.SaveAs(sceneAPath, out err))
                {
                    throw new InvalidOperationException($"Multi-scene save A failed: {err}");
                }

                var docB = new LevelDocument();
                docB.NewEmpty("scene_b");
                LevelObjectData bTarget = LevelObjectData.Default;
                bTarget.Id = StringId.Hash("scene_b_target");
                bTarget.Name = FixedString64.From("SceneBTarget");
                bTarget.Kind = LevelObjectKind.GltfModel;
                bTarget.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                bTarget.Position = new Vec3(3.5f, 0.5f, 0f);
                bTarget.Scale = new Vec3(1.2f, 1.2f, 1.2f);
                docB.Objects.Add(bTarget);

                LevelObjectData bLight = LevelObjectData.Default;
                bLight.Id = StringId.Hash("light_b");
                bLight.Name = FixedString64.From("LightB");
                bLight.Kind = LevelObjectKind.PointLight;
                bLight.Position = new Vec3(4f, 3f, -2f);
                bLight.Color = new ColorF(0.4f, 0.8f, 1f, 1f);
                bLight.LightRadius = 10f;
                bLight.LightIntensity = 1.8f;
                docB.Objects.Add(bLight);

                if (!docB.SaveAs(sceneBPath, out err))
                {
                    throw new InvalidOperationException($"Multi-scene save B failed: {err}");
                }

                levelWs.SetActive(ref world, true);
                if (!levelWs.OpenSceneSingle(sceneAPath, out err) || levelWs.Scenes.Count != 1 || levelWs.ActiveSceneIndex != 0)
                {
                    throw new InvalidOperationException($"OpenSceneSingle(A) failed: {err}");
                }

                if (!levelWs.OpenSceneAdditive(sceneBPath, out err, out int idxB, out bool alreadyOpenB) ||
                    levelWs.Scenes.Count != 2 || idxB != 1 || alreadyOpenB)
                {
                    throw new InvalidOperationException($"OpenSceneAdditive(B) failed: {err}");
                }

                // Duplicate additive open must focus existing scene without duplicating
                if (!levelWs.OpenSceneAdditive(sceneBPath, out err, out int idxBDup, out bool alreadyOpenDup) ||
                    levelWs.Scenes.Count != 2 || idxBDup != 1 || !alreadyOpenDup || levelWs.ActiveSceneIndex != 1)
                {
                    throw new InvalidOperationException($"Duplicate OpenSceneAdditive(B) did not deduplicate cleanly (count={levelWs.Scenes.Count}, alreadyOpen={alreadyOpenDup}).");
                }

                // Add new additive Scene C + prop + point light
                int idxC = levelWs.AddNewAdditiveScene("scene_c");
                if (levelWs.Scenes.Count != 3 || idxC != 2 || levelWs.ActiveSceneIndex != 2)
                {
                    throw new InvalidOperationException($"AddNewAdditiveScene failed (count={levelWs.Scenes.Count}, idxC={idxC}).");
                }

                LevelObjectData cProp = LevelObjectData.Default;
                cProp.Id = StringId.Hash("scene_c_prop");
                cProp.Name = FixedString64.From("SceneCProp");
                cProp.Kind = LevelObjectKind.GltfModel;
                cProp.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                cProp.Position = new Vec3(0f, 0.5f, -4f);
                levelWs.Scenes[2].Doc.Objects.Add(cProp);

                LevelObjectData cLight = LevelObjectData.Default;
                cLight.Id = StringId.Hash("light_c");
                cLight.Name = FixedString64.From("LightC");
                cLight.Kind = LevelObjectKind.PointLight;
                cLight.Position = new Vec3(0f, 4f, -4f);
                cLight.Color = new ColorF(0.6f, 1f, 0.5f, 1f);
                cLight.LightRadius = 9f;
                cLight.LightIntensity = 1.5f;
                levelWs.Scenes[2].Doc.Objects.Add(cLight);
                levelWs.Scenes[2].Doc.CommitUndo();

                SceneId sidA = levelWs.Scenes[0].RuntimeSceneId;
                SceneId sidB = levelWs.Scenes[1].RuntimeSceneId;
                SceneId sidC = levelWs.Scenes[2].RuntimeSceneId;
                if (sidA == sidB || sidA == sidC || sidB == sidC)
                {
                    throw new InvalidOperationException("Loaded additive scenes did not receive distinct RuntimeSceneIds.");
                }

                // Hide Scene B, set Active Scene to Scene A, rebuild and verify isolated RuntimeSceneIds + lighting
                levelWs.SetActiveScene(0);
                levelWs.SetSceneVisible(1, false);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

                int countA = CountSceneEntities(in world, sidA, ref alloc.Scratch);
                int countBHidden = CountSceneEntities(in world, sidB, ref alloc.Scratch);
                int countC = CountSceneEntities(in world, sidC, ref alloc.Scratch);
                if (countA <= 0 || countBHidden != 0 || countC <= 0)
                {
                    throw new InvalidOperationException($"Multi-scene visibility isolation failed (A={countA}, B_hidden={countBHidden}, C={countC}).");
                }

                levelWs.GetActiveLightingAndPostFx(out SceneLighting hiddenBLighting, out _);
                if (MathF.Abs(hiddenBLighting.PointLightPos0.X - (-3f)) > 1e-2f ||
                    MathF.Abs(hiddenBLighting.PointLightPos1.Z - (-4f)) > 1e-2f ||
                    hiddenBLighting.PointLightColor2.W > 1e-4f)
                {
                    throw new InvalidOperationException("Active Scene + cross-scene point light aggregation mismatch when Scene B is hidden.");
                }

                // Re-show Scene B and verify all 3 scenes spawn entities & aggregate point lights (Active Scene A first)
                levelWs.SetSceneVisible(1, true);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

                int countBVisible = CountSceneEntities(in world, sidB, ref alloc.Scratch);
                if (countBVisible <= 0)
                {
                    throw new InvalidOperationException("Re-shown Scene B spawned 0 entities.");
                }

                levelWs.GetActiveLightingAndPostFx(out SceneLighting allVisibleLighting, out _);
                if (MathF.Abs(allVisibleLighting.PointLightPos0.X - (-3f)) > 1e-2f ||
                    MathF.Abs(allVisibleLighting.PointLightPos1.X - 4f) > 1e-2f ||
                    MathF.Abs(allVisibleLighting.PointLightPos2.Z - (-4f)) > 1e-2f)
                {
                    throw new InvalidOperationException("Cross-scene point light aggregation order mismatch (expected Active A, then B, then C).");
                }

                // Move parented root object (with child!) from Scene A to Scene B and verify Undo on both scenes
                int aCountBeforeMove = levelWs.Scenes[0].Doc.Objects.Count;
                int bCountBeforeMove = levelWs.Scenes[1].Doc.Objects.Count;
                levelWs.Select(0, LevelSelectionKind.Object, 0);
                var multiLog = new EditorConsoleLog();
                if (!levelWs.MoveSelectedObjectToScene(1, multiLog))
                {
                    throw new InvalidOperationException("MoveSelectedObjectToScene(0 -> 1) failed.");
                }

                if (levelWs.Scenes[0].Doc.Objects.Count != aCountBeforeMove - 2 ||
                    levelWs.Scenes[1].Doc.Objects.Count != bCountBeforeMove + 2 ||
                    levelWs.SelectedSceneIndex != 1 ||
                    levelWs.SelectionIndex != bCountBeforeMove ||
                    levelWs.Scenes[1].Doc.Objects[bCountBeforeMove].ParentIndex != -1 ||
                    levelWs.Scenes[1].Doc.Objects[bCountBeforeMove + 1].ParentIndex != bCountBeforeMove ||
                    levelWs.Scenes[1].Doc.Objects[bCountBeforeMove + 1].Name.ToString() != "ChildProp")
                {
                    throw new InvalidOperationException("MoveSelectedObjectToScene did not preserve parent-child hierarchy cleanly.");
                }

                if (!levelWs.TryUndoScene(1) || !levelWs.TryUndoScene(0) ||
                    levelWs.Scenes[0].Doc.Objects.Count != aCountBeforeMove ||
                    levelWs.Scenes[0].Doc.Objects[1].ParentIndex != 0 ||
                    levelWs.Scenes[1].Doc.Objects.Count != bCountBeforeMove)
                {
                    throw new InvalidOperationException("Undo on Scene A and Scene B did not cleanly restore pre-move hierarchy.");
                }

                // Reload Scene A & Scene B in-place so both are clean while preserving additive Scene C
                if (!levelWs.ReloadSceneAt(0, out err) || !levelWs.ReloadSceneAt(1, out err) ||
                    levelWs.Scenes[0].Doc.IsDirty || levelWs.Scenes[1].Doc.IsDirty || levelWs.Scenes.Count != 3)
                {
                    throw new InvalidOperationException($"ReloadSceneAt failed to cleanly restore scenes in-place: {err}");
                }

                // Ray pick across multiple open scenes -> selects SceneBTarget in Scene B, edit marks ONLY Scene B dirty
                levelWs.Select(1, LevelSelectionKind.Object, 0);
                levelWs.FocusSelected(in world);
                levelWs.Select(0, LevelSelectionKind.None, -1);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

                CameraData* multiCam = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);
                if (multiCam == null ||
                    !ViewportGizmos.WorldToScreen(new Vec3(3.5f, 0.5f, 0f), in multiCam->ViewProjMatrix, vpMin, vpSize, out Vector2 sceneBScreen, out float bClipW) ||
                    bClipW <= 0f)
                {
                    throw new InvalidOperationException("Failed to project Scene B target object to screen.");
                }

                if (!levelWs.PickAtScreenPos(in world, in multiCam->InvViewProjMatrix, sceneBScreen, vpMin, vpSize) ||
                    levelWs.SelectedSceneIndex != 1 ||
                    levelWs.SelectionKind != LevelSelectionKind.Object ||
                    levelWs.SelectionIndex != 0)
                {
                    throw new InvalidOperationException($"Cross-scene ray pick failed (got scene={levelWs.SelectedSceneIndex}, kind={levelWs.SelectionKind}, idx={levelWs.SelectionIndex}).");
                }

                if (!levelWs.ApplyWorldTranslationDelta(ref world, levelWs.SelectedSceneIndex, levelWs.SelectionIndex, new Vec3(0.5f, 0f, 0f)))
                {
                    throw new InvalidOperationException("ApplyWorldTranslationDelta on picked Scene B object failed.");
                }

                levelWs.SelectedScene.Doc.CommitUndo();
                if (!levelWs.Scenes[1].Doc.IsDirty || levelWs.Scenes[0].Doc.IsDirty || !levelWs.HasAnyDirtyScene)
                {
                    throw new InvalidOperationException("Dirty state isolation failed: editing Scene B must dirty ONLY Scene B (Scene A must remain clean).");
                }

                // Unload Scene C and Scene B -> verify EngineWorld immediately cleans up their RuntimeSceneId entities
                if (!levelWs.UnloadScene(2, ref world, ref alloc, out _) ||
                    levelWs.Scenes.Count != 2 ||
                    CountSceneEntities(in world, sidC, ref alloc.Scratch) != 0)
                {
                    throw new InvalidOperationException("UnloadScene(C) did not clean up Scene C entities.");
                }

                if (!levelWs.UnloadScene(1, ref world, ref alloc, out _) ||
                    levelWs.Scenes.Count != 1 ||
                    CountSceneEntities(in world, sidB, ref alloc.Scratch) != 0)
                {
                    throw new InvalidOperationException("UnloadScene(B) did not clean up Scene B entities.");
                }

                // --- 2c. Multi-Scene Review Fix Regression Tests (#1..#10) ---

                // #6: ImGui label sanitization keeps "%s%n%p" intact while neutralizing "##" / "###" / "####"
                string sanTwo = ImGuiFieldHelpers.SanitizeImGuiLabel("Room##Secret");
                string sanThree = ImGuiFieldHelpers.SanitizeImGuiLabel("Node###Override");
                string sanFour = ImGuiFieldHelpers.SanitizeImGuiLabel("Four####Hash");
                string sanPct = ImGuiFieldHelpers.SanitizeImGuiLabel("obj_%s%n%p");
                if (sanTwo != "Room# #Secret" || sanThree != "Node# # #Override" || sanFour != "Four# # # #Hash" ||
                    sanThree.Contains("##", StringComparison.Ordinal) || sanFour.Contains("##", StringComparison.Ordinal) ||
                    sanPct != "obj_%s%n%p")
                {
                    throw new InvalidOperationException($"SanitizeImGuiLabel mismatch: '{sanTwo}', '{sanThree}', '{sanFour}', '{sanPct}'.");
                }

                // #7: FindSceneIndexByFilePath and OpenSceneAdditive deduplicate unnormalized relative paths
                if (!levelWs.OpenSceneSingle(sceneAPath, out err) ||
                    !levelWs.OpenSceneAdditive(sceneBPath, out err, out _, out _))
                {
                    throw new InvalidOperationException($"Re-open A+B failed: {err}");
                }

                string unnormPathB = Path.Combine(tempDir, "sub", "..", "scene_b.blevel.json");
                if (levelWs.FindSceneIndexByFilePath(unnormPathB) != 1 ||
                    !levelWs.OpenSceneAdditive(unnormPathB, out err, out int unnormIdxB, out bool unnormDup) ||
                    !unnormDup || unnormIdxB != 1 || levelWs.Scenes.Count != 2)
                {
                    throw new InvalidOperationException($"Unnormalized path deduplication failed for '{unnormPathB}'.");
                }

                // #1: Move child object (under translated+rotated+scaled parent, with grandchild) across scenes
                levelWs.ResetToSingleNewScene(withStarterContent: false);
                LevelDocument moveSrcDoc = levelWs.Scenes[0].Doc;
                LevelObjectData moveParent = LevelObjectData.Default;
                moveParent.Id = StringId.Hash("move_parent");
                moveParent.Name = FixedString64.From("MoveParent");
                moveParent.Kind = LevelObjectKind.Empty;
                moveParent.Position = new Vec3(4f, 1.5f, -2f);
                moveParent.RotationEulerDeg = new Vec3(10f, 90f, -15f);
                moveParent.Scale = new Vec3(2f, 2f, 2f);
                moveSrcDoc.Objects.Add(moveParent);

                LevelObjectData moveChild = LevelObjectData.Default;
                moveChild.Id = StringId.Hash("move_child");
                moveChild.Name = FixedString64.From("MoveChild");
                moveChild.Kind = LevelObjectKind.GltfModel;
                moveChild.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                moveChild.ParentIndex = 0;
                moveChild.Position = new Vec3(1f, 0.5f, 2f);
                moveChild.RotationEulerDeg = new Vec3(15f, 30f, 0f);
                moveChild.Scale = new Vec3(0.5f, 0.5f, 0.5f);
                moveSrcDoc.Objects.Add(moveChild);

                LevelObjectData moveGrandchild = LevelObjectData.Default;
                moveGrandchild.Id = StringId.Hash("move_grandchild");
                moveGrandchild.Name = FixedString64.From("MoveGrandchild");
                moveGrandchild.Kind = LevelObjectKind.GltfModel;
                moveGrandchild.AssetName = FixedString256.From(PreviewStageAssets.PreviewCrystalAsset);
                moveGrandchild.ParentIndex = 1;
                moveGrandchild.Position = new Vec3(-2f, 1f, 0.5f);
                moveGrandchild.RotationEulerDeg = new Vec3(0f, -45f, 20f);
                moveGrandchild.Scale = new Vec3(1.2f, 0.8f, 1.5f);
                moveSrcDoc.Objects.Add(moveGrandchild);
                moveSrcDoc.CommitUndo();

                int moveDstIdx = levelWs.AddNewAdditiveScene("move_dst");
                levelWs.SetActiveScene(0);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

                Vec3 expectedChildWorld = levelWs.GetObjectWorldPosition(in world, 0, 1);
                Vec3 expectedGrandchildWorld = levelWs.GetObjectWorldPosition(in world, 0, 2);

                // Hide Scene 0 to prove MoveSelectedObjectToScene composes world TRS directly from document data
                levelWs.SetSceneVisible(0, false);
                levelWs.Select(0, LevelSelectionKind.Object, 1);
                if (!levelWs.MoveSelectedObjectToScene(moveDstIdx, multiLog))
                {
                    throw new InvalidOperationException("MoveSelectedObjectToScene(child) failed.");
                }

                levelWs.SetSceneVisible(0, true);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

                Vec3 actualChildWorld = levelWs.GetObjectWorldPosition(in world, moveDstIdx, 0);
                Vec3 actualGrandchildWorld = levelWs.GetObjectWorldPosition(in world, moveDstIdx, 1);
                if (Vec3.Distance(expectedChildWorld, actualChildWorld) > 1e-3f ||
                    Vec3.Distance(expectedGrandchildWorld, actualGrandchildWorld) > 1e-3f)
                {
                    throw new InvalidOperationException($"MoveSelectedObjectToScene child/grandchild world drift: child {expectedChildWorld}->{actualChildWorld}, grandchild {expectedGrandchildWorld}->{actualGrandchildWorld}.");
                }

                if (!levelWs.TryUndoScene(moveDstIdx) || !levelWs.TryUndoScene(0) ||
                    levelWs.Scenes[0].Doc.Objects.Count != 3 ||
                    levelWs.Scenes[0].Doc.Objects[1].ParentIndex != 0 ||
                    levelWs.Scenes[0].Doc.Objects[2].ParentIndex != 1 ||
                    levelWs.Scenes[moveDstIdx].Doc.Objects.Count != 0)
                {
                    throw new InvalidOperationException("Dual-scene Undo did not restore moved child/grandchild hierarchy.");
                }

                // #1b: Out-of-order parent indices (child index < parent index) + zero-scale ancestor NaN guard
                levelWs.ResetToSingleNewScene(withStarterContent: false);
                LevelDocument oooSrc = levelWs.Scenes[0].Doc;
                LevelObjectData oooGrandchild = LevelObjectData.Default;
                oooGrandchild.Id = StringId.Hash("ooo_gc");
                oooGrandchild.Name = FixedString64.From("OooGrandchild");
                oooGrandchild.Kind = LevelObjectKind.Empty;
                oooGrandchild.ParentIndex = 1;
                oooGrandchild.Position = new Vec3(0f, 0f, 3f);
                oooSrc.Objects.Add(oooGrandchild);

                LevelObjectData oooChild = LevelObjectData.Default;
                oooChild.Id = StringId.Hash("ooo_child");
                oooChild.Name = FixedString64.From("OooChild");
                oooChild.Kind = LevelObjectKind.Empty;
                oooChild.ParentIndex = 2;
                oooChild.Position = new Vec3(2f, 0f, 0f);
                oooChild.RotationEulerDeg = new Vec3(0f, 45f, 0f);
                oooSrc.Objects.Add(oooChild);

                LevelObjectData oooParent = LevelObjectData.Default;
                oooParent.Id = StringId.Hash("ooo_parent");
                oooParent.Name = FixedString64.From("OooParent");
                oooParent.Kind = LevelObjectKind.Empty;
                oooParent.ParentIndex = -1;
                oooParent.Position = new Vec3(5f, 2f, -3f);
                oooParent.RotationEulerDeg = new Vec3(0f, 90f, 0f);
                oooParent.Scale = new Vec3(-2f, 2f, 2f);
                oooSrc.Objects.Add(oooParent);

                LevelObjectData oooSibling = LevelObjectData.Default;
                oooSibling.Id = StringId.Hash("ooo_sibling");
                oooSibling.Name = FixedString64.From("OooSibling");
                oooSibling.Kind = LevelObjectKind.Empty;
                oooSibling.ParentIndex = 2;
                oooSibling.Position = new Vec3(0f, 1f, 0f);
                oooSrc.Objects.Add(oooSibling);
                oooSrc.CommitUndo();

                int oooDstIdx = levelWs.AddNewAdditiveScene("ooo_dst");
                levelWs.SetActiveScene(0);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                Vec3 expOooChild = levelWs.GetObjectWorldPosition(in world, 0, 1);
                Vec3 expOooGrandchild = levelWs.GetObjectWorldPosition(in world, 0, 0);

                levelWs.Select(0, LevelSelectionKind.Object, 1);
                if (!levelWs.MoveSelectedObjectToScene(oooDstIdx, multiLog))
                {
                    throw new InvalidOperationException("MoveSelectedObjectToScene failed on out-of-order indices.");
                }

                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                Vec3 actOooChild = levelWs.GetObjectWorldPosition(in world, oooDstIdx, 0);
                Vec3 actOooGrandchild = levelWs.GetObjectWorldPosition(in world, oooDstIdx, 1);
                if (Vec3.Distance(expOooChild, actOooChild) > 1e-3f ||
                    Vec3.Distance(expOooGrandchild, actOooGrandchild) > 1e-3f ||
                    levelWs.Scenes[oooDstIdx].Doc.Objects[0].ParentIndex != -1 ||
                    levelWs.Scenes[oooDstIdx].Doc.Objects[1].ParentIndex != 0 ||
                    levelWs.Scenes[0].Doc.Objects.Count != 2 ||
                    levelWs.Scenes[0].Doc.Objects[1].ParentIndex != 0)
                {
                    throw new InvalidOperationException("Out-of-order parent index move/remap failed.");
                }

                // Zero-scale ancestor NaN check
                LevelObjectData zeroParent = LevelObjectData.Default;
                zeroParent.Name = FixedString64.From("ZeroParent");
                zeroParent.Scale = Vec3.Zero;
                zeroParent.RotationEulerDeg = new Vec3(15f, 35f, 0f);
                levelWs.Scenes[0].Doc.Objects.Add(zeroParent);
                int zeroParentIdx = levelWs.Scenes[0].Doc.Objects.Count - 1;

                LevelObjectData zeroChild = LevelObjectData.Default;
                zeroChild.Name = FixedString64.From("ZeroChild");
                zeroChild.ParentIndex = zeroParentIdx;
                levelWs.Scenes[0].Doc.Objects.Add(zeroChild);
                int zeroChildIdx = levelWs.Scenes[0].Doc.Objects.Count - 1;
                levelWs.Select(0, LevelSelectionKind.Object, zeroChildIdx);
                if (!levelWs.MoveSelectedObjectToScene(oooDstIdx, multiLog))
                {
                    throw new InvalidOperationException("MoveSelectedObjectToScene failed under zero-scale ancestor.");
                }

                LevelObjectData movedZero = levelWs.Scenes[oooDstIdx].Doc.Objects[^1];
                if (!float.IsFinite(movedZero.Position.X) || !float.IsFinite(movedZero.RotationEulerDeg.Y) || !float.IsFinite(movedZero.Scale.X))
                {
                    throw new InvalidOperationException("Zero-scale ancestor fallback produced NaN/Infinity.");
                }

                // #3: Moving parent of a PointLight immediately updates shader PointLightPos via SyncObjectTransformLive
                levelWs.ResetToSingleNewScene(withStarterContent: false);
                int bLightSceneIdx = levelWs.AddNewAdditiveScene("light_parent_b");
                levelWs.SetActiveScene(0);
                LevelDocument bLightDoc = levelWs.Scenes[bLightSceneIdx].Doc;

                LevelObjectData lightParent = LevelObjectData.Default;
                lightParent.Id = StringId.Hash("light_parent");
                lightParent.Name = FixedString64.From("LightParent");
                lightParent.Kind = LevelObjectKind.Empty;
                lightParent.Position = new Vec3(1f, 0f, 0f);
                bLightDoc.Objects.Add(lightParent);

                LevelObjectData childLight = LevelObjectData.Default;
                childLight.Id = StringId.Hash("child_point_light");
                childLight.Name = FixedString64.From("ChildPointLight");
                childLight.Kind = LevelObjectKind.PointLight;
                childLight.ParentIndex = 0;
                childLight.Position = new Vec3(0f, 2f, 1f);
                childLight.LightIntensity = 2f;
                childLight.LightRadius = 8f;
                bLightDoc.Objects.Add(childLight);
                bLightDoc.CommitUndo();

                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                if (!levelWs.ApplyWorldTranslationDelta(ref world, bLightSceneIdx, 0, new Vec3(5f, 1f, -2f)))
                {
                    throw new InvalidOperationException("ApplyWorldTranslationDelta on PointLight parent failed.");
                }

                levelWs.GetActiveLightingAndPostFx(out SceneLighting parentMovedLighting, out _);
                Vec3 movedLightWorld = new Vec3(
                    parentMovedLighting.PointLightPos0.X,
                    parentMovedLighting.PointLightPos0.Y,
                    parentMovedLighting.PointLightPos0.Z);
                if (Vec3.Distance(movedLightWorld, new Vec3(6f, 3f, -1f)) > 1e-2f)
                {
                    throw new InvalidOperationException($"PointLight child shader position did not refresh immediately on parent move (got {movedLightWorld}).");
                }

                // #4: IsOwnedLevelScene includes _pendingDestroyScenes when HideAllOwnedSceneVisuals runs before EnsureSynced
                levelWs.ResetToSingleNewScene(withStarterContent: false);
                LevelObjectData pendingMesh = LevelObjectData.Default;
                pendingMesh.Name = FixedString64.From("PendingMesh");
                pendingMesh.Kind = LevelObjectKind.GltfModel;
                pendingMesh.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                levelWs.Scenes[0].Doc.Objects.Add(pendingMesh);

                LevelObjectData pendingEmitter = LevelObjectData.Default;
                pendingEmitter.Name = FixedString64.From("PendingEmitter");
                pendingEmitter.Kind = LevelObjectKind.ParticleEmitter;
                levelWs.Scenes[0].Doc.Objects.Add(pendingEmitter);
                levelWs.MarkSceneDirty();
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);

                SceneId pendingOldSid = levelWs.Scenes[0].RuntimeSceneId;
                levelWs.ResetToSingleNewScene(withStarterContent: false);
                levelWs.SetActive(ref world, false);

                for (int m = 0; m < world.RenderComponents.MeshRendererCount; m++)
                {
                    if (world.RenderComponents.MeshRenderers[m].OwnerScene == pendingOldSid &&
                        world.RenderComponents.MeshRenderers[m].Visible != 0)
                    {
                        throw new InvalidOperationException("HideAllOwnedSceneVisuals missed mesh in _pendingDestroyScenes.");
                    }
                }

                for (int e = 0; e < world.Particles.EmitterCapacity; e++)
                {
                    if (world.Particles.EmitterAlive[e] != 0 &&
                        world.Particles.Emitters[e].OwnerScene == pendingOldSid &&
                        world.Particles.Emitters[e].Enabled != 0)
                    {
                        throw new InvalidOperationException("HideAllOwnedSceneVisuals missed emitter in _pendingDestroyScenes.");
                    }
                }

                // #8: AllocateSceneSlotId wraparound generation bump and collision skip
                levelWs.SetActive(ref world, true);
                levelWs.SetSceneSlotCursorForTest(HandlePacking.IndexMask, 1u);
                SceneId wrapLast = levelWs.AllocateSceneSlotIdForTest();
                SceneId wrapNext = levelWs.AllocateSceneSlotIdForTest();
                if (wrapLast.Index != HandlePacking.IndexMask || wrapLast.Generation != 1u ||
                    wrapNext.Index != 100u || wrapNext.Generation != 2u)
                {
                    throw new InvalidOperationException($"AllocateSceneSlotId wraparound mismatch: last=({wrapLast.Index},{wrapLast.Generation}), next=({wrapNext.Index},{wrapNext.Generation}).");
                }

                SceneId occupiedSid = levelWs.Scenes[0].RuntimeSceneId;
                levelWs.SetSceneSlotCursorForTest(occupiedSid.Index, occupiedSid.Generation);
                SceneId skippedSid = levelWs.AllocateSceneSlotIdForTest();
                if (skippedSid == occupiedSid)
                {
                    throw new InvalidOperationException("AllocateSceneSlotId did not skip an active owned SceneId.");
                }

                // #10a: Monotonic sub_scene_N naming + UnloadScene when Scenes.Count == 1
                levelWs.ResetToSingleNewScene(withStarterContent: false);
                int addIdx1 = levelWs.AddNewAdditiveScene();
                int addIdx2 = levelWs.AddNewAdditiveScene();
                if (levelWs.Scenes[addIdx1].Doc.DisplayName != "sub_scene_1.blevel.json" ||
                    levelWs.Scenes[addIdx2].Doc.DisplayName != "sub_scene_2.blevel.json")
                {
                    throw new InvalidOperationException("Initial monotonic additive scene naming mismatch.");
                }

                if (!levelWs.UnloadScene(addIdx1, ref world, ref alloc, out _))
                {
                    throw new InvalidOperationException("UnloadScene(addIdx1) failed.");
                }

                int addIdx3 = levelWs.AddNewAdditiveScene();
                if (levelWs.Scenes[addIdx3].Doc.DisplayName != "sub_scene_3.blevel.json")
                {
                    throw new InvalidOperationException($"Expected monotonic sub_scene_3 after unloading sub_scene_1, got '{levelWs.Scenes[addIdx3].Doc.DisplayName}'.");
                }

                while (levelWs.Scenes.Count > 1)
                {
                    levelWs.UnloadScene(levelWs.Scenes.Count - 1, ref world, ref alloc, out _);
                }

                LevelObjectData clearObj = LevelObjectData.Default;
                clearObj.Name = FixedString64.From("ObjToClear");
                clearObj.Kind = LevelObjectKind.GltfModel;
                clearObj.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                levelWs.Scenes[0].Doc.Objects.Add(clearObj);
                levelWs.MarkSceneDirty();
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempDir);
                SceneId clearedSid = levelWs.Scenes[0].RuntimeSceneId;

                if (!levelWs.UnloadScene(0, ref world, ref alloc, out _) ||
                    levelWs.Scenes.Count != 1 ||
                    levelWs.Scenes[0].Doc.Objects.Count != 0 ||
                    levelWs.Scenes[0].Doc.IsDirty ||
                    !string.IsNullOrEmpty(levelWs.Scenes[0].Doc.FilePath) ||
                    CountSceneEntities(in world, clearedSid, ref alloc.Scratch) != 0)
                {
                    throw new InvalidOperationException("UnloadScene when Scenes.Count == 1 did not reset cleanly.");
                }

                levelWs.SetActive(ref world, false);

                // #2, #5, #9, #10b: EditorApp multi-scene SaveAll queue, stale _saveAsSceneSlot safety, banner, TargetSceneIndex, OpenSceneAdditiveFile, ExplicitWorkspace, Cleared log
                var multiApp = new EditorApp(new EditorLaunchOptions
                {
                    ProjectDir = tempDir,
                    InitialWorkspace = EditorWorkspaceKind.Ui,
                    ExplicitWorkspace = true,
                    Headless = true,
                });
                multiApp._vfxWorkspace.Initialize(ref world, ref alloc, stageAssets);
                multiApp._levelWorkspace.Initialize(ref world, ref alloc, stageAssets, tempDir);
                multiApp._uiWorkspace.Initialize(ref world, ref alloc, stageAssets);
                try
                {
                    // #9: Explicit --workspace preserved after OpenDocumentFile
                    if (!multiApp.OpenDocumentFile(sceneAPath, ref world, ref alloc, tempDir))
                    {
                        throw new InvalidOperationException("multiApp.OpenDocumentFile(sceneA) failed.");
                    }

                    multiApp.ApplyStartupWorkspace(ref world);
                    if (multiApp._activeWorkspace != EditorWorkspaceKind.Ui)
                    {
                        throw new InvalidOperationException($"Explicit --workspace was overridden (expected Ui, got {multiApp._activeWorkspace}).");
                    }

                    multiApp.SwitchWorkspace(EditorWorkspaceKind.Level, ref world);

                    // #10b: OpenSceneAdditiveFile rejects missing / non-.blevel.json and resolves relative paths
                    if (multiApp.OpenSceneAdditiveFile("non_existent_additive.blevel.json", ref world, tempDir) ||
                        multiApp.OpenSceneAdditiveFile("test.vfx.json", ref world, tempDir) ||
                        !multiApp.OpenSceneAdditiveFile(relLevelPath, ref world, tempDir))
                    {
                        throw new InvalidOperationException("OpenSceneAdditiveFile validation/relative path behavior failed.");
                    }

                    // #5: Banner * only on dirty Active Scene; TargetSceneIndex follows selection
                    multiApp._levelWorkspace.OpenSceneSingle(sceneAPath, out err);
                    multiApp._levelWorkspace.OpenSceneAdditive(sceneBPath, out err, out _, out _);
                    multiApp._levelWorkspace.SetActiveScene(0);
                    multiApp._levelWorkspace.Scenes[1].Doc.Objects.Add(LevelObjectData.Default);
                    multiApp._levelWorkspace.Scenes[1].Doc.CommitUndo();
                    multiApp._levelWorkspace.Select(1, LevelSelectionKind.Object, 0);

                    if (multiApp._levelWorkspace.TargetSceneIndex != 1)
                    {
                        throw new InvalidOperationException($"TargetSceneIndex expected 1, got {multiApp._levelWorkspace.TargetSceneIndex}.");
                    }

                    string multiBanner = multiApp.GetActiveDocumentBanner();
                    if (multiBanner.Contains("scene_a.blevel.json*", StringComparison.Ordinal) ||
                        !multiBanner.Contains("1 dirty", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Banner dirty indicator mismatch: '{multiBanner}'.");
                    }

                    multiApp._levelWorkspace.Select(0, LevelSelectionKind.None, -1);
                    if (multiApp._levelWorkspace.TargetSceneIndex != 0)
                    {
                        throw new InvalidOperationException("TargetSceneIndex did not fall back to ActiveSceneIndex when unselected.");
                    }

                    // #2: SaveAllLevelScenes with 1 pathed dirty + 2 unsaved dirty scenes
                    multiApp._levelWorkspace.OpenSceneSingle(sceneAPath, out err);
                    multiApp._levelWorkspace.Scenes[0].Doc.Objects.Add(LevelObjectData.Default);
                    multiApp._levelWorkspace.Scenes[0].Doc.CommitUndo();

                    int uIdx1 = multiApp._levelWorkspace.AddNewAdditiveScene("unsaved_one");
                    multiApp._levelWorkspace.Scenes[uIdx1].Doc.Objects.Add(LevelObjectData.Default);
                    multiApp._levelWorkspace.Scenes[uIdx1].Doc.CommitUndo();

                    int uIdx2 = multiApp._levelWorkspace.AddNewAdditiveScene("unsaved_two");
                    multiApp._levelWorkspace.Scenes[uIdx2].Doc.Objects.Add(LevelObjectData.Default);
                    multiApp._levelWorkspace.Scenes[uIdx2].Doc.CommitUndo();

                    LevelSceneSlot pathedSlot = multiApp._levelWorkspace.Scenes[0];
                    LevelSceneSlot unsavedSlot1 = multiApp._levelWorkspace.Scenes[uIdx1];
                    LevelSceneSlot unsavedSlot2 = multiApp._levelWorkspace.Scenes[uIdx2];

                    multiApp.SaveAllLevelScenes();
                    if (pathedSlot.Doc.IsDirty ||
                        !multiApp._saveAsModal ||
                        multiApp._saveAsTarget != "level_slot" ||
                        !ReferenceEquals(multiApp._saveAsSceneSlot, unsavedSlot1) ||
                        multiApp._pendingSaveAsQueue.Count != 1 ||
                        !ReferenceEquals(multiApp._pendingSaveAsQueue.Peek().SceneSlot, unsavedSlot2))
                    {
                        throw new InvalidOperationException("SaveAllLevelScenes did not save pathed scene and queue both unsaved dirty scenes.");
                    }

                    // Duplicate open path rejection
                    multiApp._modalFilePath = sceneAPath;
                    if (multiApp.TryCommitSaveAs(tempDir, out _))
                    {
                        throw new InvalidOperationException("TryCommitSaveAs allowed overwriting a path already open in another scene slot.");
                    }

                    // Complete Save As for unsavedSlot1 -> drains to unsavedSlot2
                    string savedU1 = Path.Combine(tempDir, "unsaved_one_saved.blevel.json");
                    multiApp._modalFilePath = savedU1;
                    if (!multiApp.TryCommitSaveAs(tempDir, out err) ||
                        unsavedSlot1.Doc.IsDirty ||
                        !multiApp._saveAsModal ||
                        !ReferenceEquals(multiApp._saveAsSceneSlot, unsavedSlot2) ||
                        multiApp._pendingSaveAsQueue.Count != 0)
                    {
                        throw new InvalidOperationException($"SaveAll queue did not advance from unsaved1 to unsaved2: {err}");
                    }

                    // Complete Save As for unsavedSlot2 -> finishes queue
                    string savedU2 = Path.Combine(tempDir, "unsaved_two_saved.blevel.json");
                    multiApp._modalFilePath = savedU2;
                    multiApp._saveAsModal = false;
                    if (!multiApp.TryCommitSaveAs(tempDir, out err) ||
                        unsavedSlot2.Doc.IsDirty ||
                        multiApp._saveAsSceneSlot != null ||
                        multiApp._pendingSaveAsQueue.Count != 0)
                    {
                        throw new InvalidOperationException($"SaveAll queue did not complete cleanly on unsaved2: {err}");
                    }

                    // Stale/unloaded _saveAsSceneSlot must fail and NEVER write UI JSON
                    multiApp._levelWorkspace.UnloadScene(2, ref world, ref alloc, out _);
                    string staleForbiddenPath = Path.Combine(tempDir, "stale_must_not_write_ui.json");
                    multiApp._saveAsTarget = "level_slot";
                    multiApp._saveAsSceneSlot = unsavedSlot2;
                    multiApp._modalFilePath = staleForbiddenPath;
                    if (multiApp.TryCommitSaveAs(tempDir, out _) || File.Exists(staleForbiddenPath))
                    {
                        throw new InvalidOperationException("Stale/unloaded _saveAsSceneSlot wrote a file (UI JSON fallback bug)!");
                    }

                    // #10: Sole-scene Unload via HandleLevelHierarchyAction logs "Cleared scene ..."
                    while (multiApp._levelWorkspace.Scenes.Count > 1)
                    {
                        multiApp._levelWorkspace.UnloadScene(multiApp._levelWorkspace.Scenes.Count - 1, ref world, ref alloc, out _);
                    }

                    multiApp._console.Clear();
                    multiApp.HandleLevelHierarchyAction(new LevelHierarchyAction(LevelHierarchyActionKind.UnloadScene, 0), ref world, ref alloc, tempDir);
                    bool foundClearedLog = false;
                    for (int e = 0; e < multiApp._console.Entries.Count; e++)
                    {
                        if (multiApp._console.Entries[e].Message.StartsWith("Cleared scene ", StringComparison.Ordinal))
                        {
                            foundClearedLog = true;
                            break;
                        }
                    }

                    if (!foundClearedLog)
                    {
                        throw new InvalidOperationException("Unloading sole remaining scene did not log 'Cleared scene ...'.");
                    }
                }
                finally
                {
                    multiApp._levelWorkspace.Dispose(ref world, ref alloc);
                    multiApp._uiWorkspace.Dispose();
                }

                levelWs.SetActive(ref world, false);

                // --- 3. Workspace 3: UI Layout Designer ---
                uiWs.Initialize(ref world, ref alloc, stageAssets);
                uiWs.SetActive(ref world, true);
                InputState uiInput = default;
                uiWs.StepHeadlessLayout(ref world, in uiInput, 1f / 60f);

                int centerPick = uiWs.PickNodeAtCanvasPoint(uiWs.CanvasWidth * 0.5f, uiWs.CanvasHeight * 0.5f);
                if (centerPick < 0)
                {
                    throw new InvalidOperationException("UiWorkspace.PickNodeAtCanvasPoint failed to hit centered UI card.");
                }

                // P2-H3: UiWorkspace.WantsOsTextInput activating on focused TextInput and receiving UTF-8 text
                uiWs.InteractivePreview = true;
                if (uiWs.WantsOsTextInput)
                {
                    throw new InvalidOperationException("UiWorkspace.WantsOsTextInput should be false before focusing a TextInput.");
                }

                if (!uiWs.TryGetNodeCanvasCenter("player_name", out Vec2 textInputCenter))
                {
                    throw new InvalidOperationException("Could not find player_name TextInput node center.");
                }

                InputState clickInput = default;
                clickInput.BeginFrame();
                clickInput.MouseX = textInputCenter.X;
                clickInput.MouseY = uiWs.CanvasHeight - textInputCenter.Y;
                clickInput.MouseButtonsDown = 1u;
                uiWs.StepHeadlessLayout(ref world, in clickInput, 1f / 60f);

                clickInput.BeginFrame();
                clickInput.MouseX = textInputCenter.X;
                clickInput.MouseY = uiWs.CanvasHeight - textInputCenter.Y;
                clickInput.MouseButtonsDown = 0u;
                uiWs.StepHeadlessLayout(ref world, in clickInput, 1f / 60f);

                if (!uiWs.WantsOsTextInput)
                {
                    throw new InvalidOperationException("UiWorkspace.WantsOsTextInput did not activate after clicking TextInput widget.");
                }

                InputState typeInput = default;
                typeInput.BeginFrame();
                typeInput.MouseX = textInputCenter.X;
                typeInput.MouseY = uiWs.CanvasHeight - textInputCenter.Y;
                typeInput.AppendTextInputUtf8("XYZ"u8);
                uiWs.StepHeadlessLayout(ref world, in typeInput, 1f / 60f);

                if (!uiWs.TryGetLiveTextInput("player_name", out string typedResult) ||
                    !typedResult.Contains("XYZ", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"UiWorkspace live TextInput did not receive UTF-8 text (got '{typedResult}').");
                }

                uiWs.InteractivePreview = false;

                int uiCountBefore = uiWs.Doc.Nodes.Count;
                UiLayoutNodeData extra = uiWs.Doc.Nodes[1];
                extra.IdText = FixedString64.From("extra_lbl");
                extra.Id = extra.IdText.ToStringId();
                extra.Name = FixedString64.From("ExtraLabel");
                uiWs.Doc.Nodes.Add(extra);
                uiWs.Doc.CommitUndo();
                if (!uiWs.TryUndo() || uiWs.Doc.Nodes.Count != uiCountBefore)
                {
                    throw new InvalidOperationException("UiWorkspace Undo failed.");
                }

                if (!uiWs.TryRedo() || uiWs.Doc.Nodes.Count != uiCountBefore + 1)
                {
                    throw new InvalidOperationException("UiWorkspace Redo failed.");
                }

                string uiPath = Path.Combine(tempDir, "test.ui.json");
                if (!uiWs.Doc.SaveAs(uiPath, out err))
                {
                    throw new InvalidOperationException($"UI save failed: {err}");
                }

                var uiReload = new UiDocument();
                if (!uiReload.TryLoadFromFile(uiPath, out err) || uiReload.Nodes.Count != uiWs.Doc.Nodes.Count)
                {
                    throw new InvalidOperationException($"UI reload round-trip mismatch: {err}");
                }

                // P2-M1: 200-node UiDocument rebuild without _layoutArena overflow
                for (int n = 0; n < 200; n++)
                {
                    var lbl = new UiLayoutNodeData
                    {
                        IdText = FixedString64.From($"bulk_lbl_{n}"),
                        Name = FixedString64.From(n == 0 ? "btn_%s%n%p" : $"BulkLabel_{n}"),
                        ParentIndex = 0,
                        Kind = UiNodeKind.Label,
                        Style = UiStyle.DefaultLabel(default, 0.45f),
                        Text = FixedString256.From($"Item {n}"),
                        Visible = 1,
                    };
                    lbl.Id = lbl.IdText.ToStringId();
                    uiWs.Doc.Nodes.Add(lbl);
                }

                uiWs.MarkLayoutDirty();
                uiWs.StepHeadlessLayout(ref world, in uiInput, 1f / 60f);
                if (uiWs.Doc.Nodes.Count < 200)
                {
                    throw new InvalidOperationException("200-node UiDocument stress check count mismatch.");
                }

                // --- 4. .bproj Project Manifest, CLI TryParseArgs & Save Project (.bproj) ---
                string bprojProjectDir = Path.Combine(tempDir, "sample_bproj_game");
                Directory.CreateDirectory(Path.Combine(bprojProjectDir, "levels"));
                string startupLevelPath = Path.Combine(bprojProjectDir, "levels", "start.blevel.json");
                File.Copy(levelPath, startupLevelPath, overwrite: true);

                string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
                string sampleGameExeRel = $"dist/HeadlessArena{exeExt}";
                string sampleGameExeFull = Path.Combine(bprojProjectDir, "dist", $"HeadlessArena{exeExt}");
                CreateDummyRunnableFile(sampleGameExeFull);

                BringProjectData initialProj = BringProjectData.Default;
                initialProj.Name = FixedString64.From("Headless Arena");
                initialProj.EngineVersion = FixedString64.From("v0.18.0");
                initialProj.ProjectFile = FixedString256.From("src/HeadlessArena.csproj");
                initialProj.GameExe = FixedString256.From(sampleGameExeRel);
                initialProj.StartupScene = FixedString256.From("levels/start.blevel.json");
                initialProj.DefaultWorkspace = BringProjectWorkspace.Vfx;

                string sampleBprojPath = Path.Combine(bprojProjectDir, "HeadlessArena.bproj");
                BringProjectSystem.SaveToFile(sampleBprojPath, in initialProj);

                // Positional .bproj load
                if (!Program.TryParseArgs(new[] { sampleBprojPath }, out EditorLaunchOptions posOpts, out string parseErr))
                {
                    throw new InvalidOperationException($"Program.TryParseArgs positional .bproj failed: {parseErr}");
                }

                if (posOpts.ProjectName != "Headless Arena" ||
                    !string.Equals(posOpts.ProjectFilePath, Path.GetFullPath(sampleBprojPath), StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetFullPath(posOpts.ProjectDir), Path.GetFullPath(bprojProjectDir), StringComparison.OrdinalIgnoreCase) ||
                    posOpts.InitialWorkspace != EditorWorkspaceKind.VfxLook ||
                    posOpts.ExplicitWorkspace ||
                    !string.Equals(posOpts.OpenFile, Path.GetFullPath(startupLevelPath), StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(posOpts.GameExePath, Path.GetFullPath(sampleGameExeFull), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Program.TryParseArgs positional .bproj populated unexpected defaults.");
                }

                // Foreign-OS game_exe in .bproj must NOT populate GameExePath
                string foreignExt = OperatingSystem.IsWindows() ? string.Empty : ".exe";
                string foreignExeFull = Path.Combine(bprojProjectDir, "dist", $"ForeignArena{foreignExt}");
                CreateDummyRunnableFile(foreignExeFull);
                BringProjectData foreignProj = initialProj;
                foreignProj.GameExe = FixedString256.From($"dist/ForeignArena{foreignExt}");
                string foreignBprojPath = Path.Combine(bprojProjectDir, "ForeignCheck.bproj");
                BringProjectSystem.SaveToFile(foreignBprojPath, in foreignProj);
                if (!Program.TryParseArgs(new[] { foreignBprojPath }, out EditorLaunchOptions foreignOpts, out parseErr) ||
                    foreignOpts.GameExePath != null)
                {
                    throw new InvalidOperationException($"Foreign-OS game_exe should not populate GameExePath (got '{foreignOpts.GameExePath}', err='{parseErr}').");
                }

                File.Delete(foreignBprojPath);

                // Bare no-arg launch inside a project folder auto-discovers CWD .bproj
                string prevCwd = Directory.GetCurrentDirectory();
                try
                {
                    Directory.SetCurrentDirectory(bprojProjectDir);
                    if (!Program.TryParseArgs(Array.Empty<string>(), out EditorLaunchOptions cwdOpts, out parseErr) ||
                        cwdOpts.ProjectName != "Headless Arena" ||
                        cwdOpts.InitialWorkspace != EditorWorkspaceKind.VfxLook)
                    {
                        throw new InvalidOperationException($"Program.TryParseArgs CWD .bproj auto-discovery failed: {parseErr}");
                    }
                }
                finally
                {
                    Directory.SetCurrentDirectory(prevCwd);
                }

                // Explicit CLI overrides must win both BEFORE and AFTER positional .bproj
                string overrideExe = Path.Combine(bprojProjectDir, "custom.exe");
                string[][] overrideOrders =
                {
                    new[] { sampleBprojPath, "--workspace", "ui", "--open", vfxPath, "--game-exe", overrideExe },
                    new[] { "--workspace", "ui", "--open", vfxPath, "--game-exe", overrideExe, sampleBprojPath },
                };
                for (int o = 0; o < overrideOrders.Length; o++)
                {
                    if (!Program.TryParseArgs(overrideOrders[o], out EditorLaunchOptions ovOpts, out parseErr) ||
                        ovOpts.InitialWorkspace != EditorWorkspaceKind.Ui ||
                        !ovOpts.ExplicitWorkspace ||
                        ovOpts.OpenFile != vfxPath ||
                        ovOpts.GameExePath != overrideExe ||
                        ovOpts.ProjectName != "Headless Arena")
                    {
                        throw new InvalidOperationException($"Program.TryParseArgs CLI override order[{o}] failed: {parseErr}");
                    }
                }

                // --project <dir> and positional <dir> auto-discover *.bproj
                if (!Program.TryParseArgs(new[] { "--project", bprojProjectDir }, out EditorLaunchOptions dirOpts, out parseErr) ||
                    dirOpts.ProjectName != "Headless Arena" ||
                    dirOpts.InitialWorkspace != EditorWorkspaceKind.VfxLook)
                {
                    throw new InvalidOperationException($"Program.TryParseArgs --project auto-discovery failed: {parseErr}");
                }

                if (!Program.TryParseArgs(new[] { bprojProjectDir }, out EditorLaunchOptions posDirOpts, out parseErr) ||
                    posDirOpts.ProjectName != "Headless Arena")
                {
                    throw new InvalidOperationException($"Program.TryParseArgs positional directory failed: {parseErr}");
                }

                // Positional authoring file behaves like --open
                if (!Program.TryParseArgs(new[] { vfxPath }, out EditorLaunchOptions posFileOpts, out parseErr) ||
                    posFileOpts.OpenFile != vfxPath ||
                    posFileOpts.InitialWorkspace != EditorWorkspaceKind.VfxLook)
                {
                    throw new InvalidOperationException($"Program.TryParseArgs positional authoring file failed: {parseErr}");
                }

                // Multiple positional args and missing .bproj fail cleanly
                if (Program.TryParseArgs(new[] { sampleBprojPath, vfxPath }, out _, out _))
                {
                    throw new InvalidOperationException("Program.TryParseArgs accepted multiple positional arguments.");
                }

                if (Program.TryParseArgs(new[] { Path.Combine(bprojProjectDir, "missing.bproj") }, out _, out _))
                {
                    throw new InvalidOperationException("Program.TryParseArgs accepted missing .bproj file.");
                }

                // EditorApp window title & File -> Save Project (.bproj)
                var projApp = new EditorApp(posOpts);
                projApp._vfxWorkspace.Initialize(ref world, ref alloc, stageAssets);
                projApp._levelWorkspace.Initialize(ref world, ref alloc, stageAssets, bprojProjectDir);
                projApp._uiWorkspace.Initialize(ref world, ref alloc, stageAssets);
                try
                {
                    string winTitle = projApp.BuildWindowTitle();
                    if (!winTitle.StartsWith("Bring Editor — Headless Arena — ", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Window title did not include project name: '{winTitle}'.");
                    }

                    // Open a level inside projectRoot and switch workspace to UI -> SaveProjectManifest updates startup_scene & default_workspace while preserving engine_version & project_file
                    string secondLevel = Path.Combine(bprojProjectDir, "levels", "arena_two.blevel.json");
                    File.Copy(levelPath, secondLevel, overwrite: true);
                    if (!projApp.OpenDocumentFile(secondLevel, ref world, ref alloc, bprojProjectDir))
                    {
                        throw new InvalidOperationException("projApp.OpenDocumentFile(secondLevel) failed.");
                    }

                    projApp.SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                    if (!projApp.SaveProjectManifest(bprojProjectDir, out string savedBprojPath, out string saveProjErr))
                    {
                        throw new InvalidOperationException($"SaveProjectManifest failed: {saveProjErr}");
                    }

                    string savedProjJson = File.ReadAllText(savedBprojPath);
                    if (savedProjJson.Contains("\"assets_dir\"", StringComparison.Ordinal) ||
                        savedProjJson.Contains("\"raw_assets_dir\"", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("SaveProjectManifest serialized deprecated assets_dir/raw_assets_dir keys.");
                    }

                    if (!BringProjectSystem.TryLoadFromFile(savedBprojPath, out BringProjectData reloadedProj, out string reloadProjErr) ||
                        reloadedProj.Name.ToString() != "Headless Arena" ||
                        reloadedProj.EngineVersion.ToString() != "0.18.0" ||
                        reloadedProj.ProjectFile.ToString() != "src/HeadlessArena.csproj" ||
                        reloadedProj.StartupScene.ToString() != "levels/arena_two.blevel.json" ||
                        reloadedProj.DefaultWorkspace != BringProjectWorkspace.Ui)
                    {
                        throw new InvalidOperationException($"SaveProjectManifest reload mismatch: {reloadProjErr}");
                    }

                    // Blank engine_version is populated with EngineInfo.Version on SaveProjectManifest; external level does not clobber startup_scene
                    BringProjectData blankVerProj = reloadedProj;
                    blankVerProj.EngineVersion = default;
                    BringProjectSystem.SaveToFile(savedBprojPath, in blankVerProj);
                    if (!projApp.OpenDocumentFile(levelPath, ref world, ref alloc, tempDir))
                    {
                        throw new InvalidOperationException("projApp.OpenDocumentFile(outside level) failed.");
                    }

                    if (!projApp.SaveProjectManifest(bprojProjectDir, out _, out saveProjErr) ||
                        !BringProjectSystem.TryLoadFromFile(savedBprojPath, out BringProjectData filledVerProj, out reloadProjErr) ||
                        filledVerProj.EngineVersion.ToString() != BringProjectSystem.NormalizeEngineVersion(EngineInfo.Version.AsSpan()) ||
                        filledVerProj.StartupScene.ToString() != "levels/arena_two.blevel.json")
                    {
                        throw new InvalidOperationException($"SaveProjectManifest blank engine_version / outside-level guard failed: {saveProjErr} {reloadProjErr}");
                    }
                }
                finally
                {
                    projApp._levelWorkspace.Dispose(ref world, ref alloc);
                    projApp._uiWorkspace.Dispose();
                }

                // Fresh SaveProjectManifest (no pre-existing .bproj) auto-populates game_exe from dist/
                string freshProjDir = Path.Combine(tempDir, "FreshGame");
                string freshDistExe = Path.Combine(freshProjDir, "dist", $"FreshGame{exeExt}");
                CreateDummyRunnableFile(freshDistExe);
                var freshApp = new EditorApp(new EditorLaunchOptions { ProjectDir = freshProjDir, Headless = true });
                freshApp._vfxWorkspace.Initialize(ref world, ref alloc, stageAssets);
                freshApp._levelWorkspace.Initialize(ref world, ref alloc, stageAssets, freshProjDir);
                freshApp._uiWorkspace.Initialize(ref world, ref alloc, stageAssets);
                try
                {
                    if (!freshApp.SaveProjectManifest(freshProjDir, out string freshSavedPath, out string freshErr))
                    {
                        throw new InvalidOperationException($"Fresh SaveProjectManifest failed: {freshErr}");
                    }

                    if (!BringProjectSystem.TryLoadFromFile(freshSavedPath, out BringProjectData freshLoaded, out string freshReloadErr) ||
                        freshLoaded.GameExe.ToString() != $"dist/FreshGame{exeExt}")
                    {
                        throw new InvalidOperationException($"Fresh SaveProjectManifest did not auto-populate game_exe (got '{freshLoaded.GameExe}', err='{freshReloadErr}').");
                    }
                }
                finally
                {
                    freshApp._levelWorkspace.Dispose(ref world, ref alloc);
                    freshApp._uiWorkspace.Dispose();
                }

                // --- 5. EditorPlayController Plan Resolution, ExplicitGameExe, Auto-Save & Live Process Streaming ---
                if (posOpts.ExplicitGameExe)
                {
                    throw new InvalidOperationException("Program.TryParseArgs set ExplicitGameExe=true for .bproj-populated game_exe.");
                }

                if (!Program.TryParseArgs(new[] { sampleBprojPath, "--game-exe", sampleGameExeFull }, out EditorLaunchOptions expGameOpts, out parseErr) ||
                    !expGameOpts.ExplicitGameExe)
                {
                    throw new InvalidOperationException($"Program.TryParseArgs did not set ExplicitGameExe=true for --game-exe: {parseErr}");
                }

                var defaultSourceApp = new EditorApp(posOpts);
                var explicitSourceApp = new EditorApp(expGameOpts);
                if (defaultSourceApp._playController.Source != EditorPlaySource.BuildAndPlay ||
                    explicitSourceApp._playController.Source != EditorPlaySource.PublishedExe)
                {
                    throw new InvalidOperationException("EditorApp did not initialize EditorPlayController.Source from ExplicitGameExe.");
                }

                // ResolvePlayPlan: both .csproj and dist/Game[.exe] present
                string playBothDir = Path.Combine(tempDir, "play_both");
                string playCsproj = Path.Combine(playBothDir, "src", "PlayGame.csproj");
                Directory.CreateDirectory(Path.GetDirectoryName(playCsproj)!);
                File.WriteAllText(playCsproj, "<Project />");
                string playDistExe = Path.Combine(playBothDir, "dist", $"PlayGame{exeExt}");
                CreateDummyRunnableFile(playDistExe);

                BringProjectData playBothData = BringProjectData.Default;
                playBothData.Name = FixedString64.From("PlayGame");
                playBothData.ProjectFile = FixedString256.From("src/PlayGame.csproj");
                playBothData.GameExe = FixedString256.From($"dist/PlayGame{exeExt}");

                EditorPlayPlan buildPlanWin = EditorPlayController.ResolvePlayPlan(
                    playBothDir, in playBothData, playDistExe, explicitGameExe: false, EditorPlaySource.BuildAndPlay, launchWindowed: true);
                if (buildPlanWin.Kind != EditorPlayPlanKind.BuildAndRunCsproj ||
                    !string.Equals(buildPlanWin.TargetPath, Path.GetFullPath(playCsproj), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"BuildAndPlay with both .csproj and dist exe did not pick BuildAndRunCsproj (got {buildPlanWin.Kind}).");
                }

                ProcessStartInfo buildRunWinPsi = buildPlanWin.CreateRunStartInfo();
                if (buildRunWinPsi.ArgumentList.Count < 2 ||
                    buildRunWinPsi.ArgumentList[^2] != "--" ||
                    buildRunWinPsi.ArgumentList[^1] != "--windowed")
                {
                    throw new InvalidOperationException("BuildAndRunCsproj LaunchWindowed=true did not append '-- --windowed'.");
                }

                EditorPlayPlan buildPlanFull = EditorPlayController.ResolvePlayPlan(
                    playBothDir, in playBothData, playDistExe, explicitGameExe: false, EditorPlaySource.BuildAndPlay, launchWindowed: false);
                ProcessStartInfo buildRunFullPsi = buildPlanFull.CreateRunStartInfo();
                if (buildRunFullPsi.ArgumentList.Contains("--windowed"))
                {
                    throw new InvalidOperationException("BuildAndRunCsproj LaunchWindowed=false unexpectedly appended '--windowed'.");
                }

                EditorPlayPlan pubPlanWin = EditorPlayController.ResolvePlayPlan(
                    playBothDir, in playBothData, playDistExe, explicitGameExe: false, EditorPlaySource.PublishedExe, launchWindowed: true);
                if (pubPlanWin.Kind != EditorPlayPlanKind.RunExecutable ||
                    !string.Equals(pubPlanWin.TargetPath, Path.GetFullPath(playDistExe), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"PublishedExe with both .csproj and dist exe did not pick RunExecutable (got {pubPlanWin.Kind}).");
                }

                ProcessStartInfo pubRunWinPsi = pubPlanWin.CreateRunStartInfo();
                if (pubRunWinPsi.ArgumentList.Count != 1 || pubRunWinPsi.ArgumentList[0] != "--windowed")
                {
                    throw new InvalidOperationException("RunExecutable LaunchWindowed=true did not append '--windowed'.");
                }

                EditorPlayPlan pubPlanFull = EditorPlayController.ResolvePlayPlan(
                    playBothDir, in playBothData, playDistExe, explicitGameExe: false, EditorPlaySource.PublishedExe, launchWindowed: false);
                if (pubPlanFull.CreateRunStartInfo().ArgumentList.Count != 0)
                {
                    throw new InvalidOperationException("RunExecutable LaunchWindowed=false unexpectedly appended arguments.");
                }

                // Fallback: BuildAndPlay with ONLY dist exe (no .csproj) -> RunExecutable
                string playExeOnlyDir = Path.Combine(tempDir, "play_exe_only");
                string exeOnlyBin = Path.Combine(playExeOnlyDir, "dist", $"OnlyBin{exeExt}");
                CreateDummyRunnableFile(exeOnlyBin);
                BringProjectData exeOnlyData = BringProjectData.Default;
                exeOnlyData.Name = FixedString64.From("OnlyBin");
                EditorPlayPlan fallbackToExe = EditorPlayController.ResolvePlayPlan(
                    playExeOnlyDir, in exeOnlyData, null, explicitGameExe: false, EditorPlaySource.BuildAndPlay, launchWindowed: true);
                if (fallbackToExe.Kind != EditorPlayPlanKind.RunExecutable ||
                    !string.Equals(fallbackToExe.TargetPath, Path.GetFullPath(exeOnlyBin), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"BuildAndPlay without .csproj did not fall back to RunExecutable (got {fallbackToExe.Kind}).");
                }

                // Fallback: PublishedExe with ONLY .csproj (no dist exe) -> BuildAndRunCsproj
                string playCsprojOnlyDir = Path.Combine(tempDir, "play_csproj_only");
                string csprojOnlyPath = Path.Combine(playCsprojOnlyDir, "src", "OnlySrc.csproj");
                Directory.CreateDirectory(Path.GetDirectoryName(csprojOnlyPath)!);
                File.WriteAllText(csprojOnlyPath, "<Project />");
                BringProjectData csprojOnlyData = BringProjectData.Default;
                csprojOnlyData.Name = FixedString64.From("OnlySrc");
                EditorPlayPlan fallbackToBuild = EditorPlayController.ResolvePlayPlan(
                    playCsprojOnlyDir, in csprojOnlyData, null, explicitGameExe: false, EditorPlaySource.PublishedExe, launchWindowed: true);
                if (fallbackToBuild.Kind != EditorPlayPlanKind.BuildAndRunCsproj ||
                    !string.Equals(fallbackToBuild.TargetPath, Path.GetFullPath(csprojOnlyPath), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"PublishedExe without dist exe did not fall back to BuildAndRunCsproj (got {fallbackToBuild.Kind}).");
                }

                // Foreign-OS game_exe (no fallback .csproj or runnable dist exe) rejected cleanly
                string playForeignDir = Path.Combine(tempDir, "play_foreign_only");
                string foreignOnlyExe = Path.Combine(playForeignDir, "dist", $"ForeignOnly{foreignExt}");
                CreateDummyRunnableFile(foreignOnlyExe);
                BringProjectData foreignOnlyData = BringProjectData.Default;
                foreignOnlyData.GameExe = FixedString256.From($"dist/ForeignOnly{foreignExt}");
                EditorPlayPlan rejectedForeign = EditorPlayController.ResolvePlayPlan(
                    playForeignDir, in foreignOnlyData, foreignOnlyExe, explicitGameExe: true, EditorPlaySource.PublishedExe, launchWindowed: true);
                if (rejectedForeign.Kind != EditorPlayPlanKind.None || string.IsNullOrEmpty(rejectedForeign.Error))
                {
                    throw new InvalidOperationException($"Foreign-OS game_exe was not rejected cleanly (got {rejectedForeign.Kind}).");
                }

                // Explicit CLI --game-exe missing or foreign-OS in PublishedExe mode must NOT fall back to another dist/ exe or .csproj
                string missingExplicitExe = Path.Combine(playBothDir, "dist", $"MissingOverride{exeExt}");
                EditorPlayPlan rejectedMissingExplicit = EditorPlayController.ResolvePlayPlan(
                    playBothDir, in playBothData, missingExplicitExe, explicitGameExe: true, EditorPlaySource.PublishedExe, launchWindowed: true);
                if (rejectedMissingExplicit.Kind != EditorPlayPlanKind.None || string.IsNullOrEmpty(rejectedMissingExplicit.Error))
                {
                    throw new InvalidOperationException($"Explicit missing --game-exe fell back unexpectedly (got {rejectedMissingExplicit.Kind}).");
                }

                string foreignExplicitInBoth = Path.Combine(playBothDir, "dist", $"ForeignOverride{foreignExt}");
                CreateDummyRunnableFile(foreignExplicitInBoth);
                EditorPlayPlan rejectedForeignExplicit = EditorPlayController.ResolvePlayPlan(
                    playBothDir, in playBothData, foreignExplicitInBoth, explicitGameExe: true, EditorPlaySource.PublishedExe, launchWindowed: true);
                if (rejectedForeignExplicit.Kind != EditorPlayPlanKind.None || string.IsNullOrEmpty(rejectedForeignExplicit.Error))
                {
                    throw new InvalidOperationException($"Explicit foreign-OS --game-exe fell back unexpectedly (got {rejectedForeignExplicit.Kind}).");
                }

                // ClassifyOutputLine regression checks (MSBuild errors/warnings, game log prefixes, stderr)
                if (EditorPlayController.ClassifyOutputLine("Foo.cs(10,5): error CS1002: ; expected", isErrorStream: false, isBuild: true) != EditorLogLevel.Error ||
                    EditorPlayController.ClassifyOutputLine("Build FAILED.", isErrorStream: false, isBuild: true) != EditorLogLevel.Error ||
                    EditorPlayController.ClassifyOutputLine("Foo.cs(12,5): warning CS0168: unused", isErrorStream: false, isBuild: true) != EditorLogLevel.Warn ||
                    EditorPlayController.ClassifyOutputLine("  BringEngine -> bin/BringEngine.dll", isErrorStream: false, isBuild: true) != EditorLogLevel.Info ||
                    EditorPlayController.ClassifyOutputLine("Foo.cs(12,5): warning CS0168: unused", isErrorStream: true, isBuild: true) != EditorLogLevel.Warn ||
                    EditorPlayController.ClassifyOutputLine("Unhandled MSBuild exception", isErrorStream: true, isBuild: true) != EditorLogLevel.Error ||
                    EditorPlayController.ClassifyOutputLine("[ERROR] Shader compile failed", isErrorStream: false, isBuild: false) != EditorLogLevel.Error ||
                    EditorPlayController.ClassifyOutputLine("[FATAL] GPU device lost", isErrorStream: false, isBuild: false) != EditorLogLevel.Error ||
                    EditorPlayController.ClassifyOutputLine("[WARN] Missing optional texture", isErrorStream: false, isBuild: false) != EditorLogLevel.Warn ||
                    EditorPlayController.ClassifyOutputLine("[INFO] Arena started", isErrorStream: false, isBuild: false) != EditorLogLevel.Info ||
                    EditorPlayController.ClassifyOutputLine("Native stderr diagnostic", isErrorStream: true, isBuild: false) != EditorLogLevel.Error)
                {
                    throw new InvalidOperationException("EditorPlayController.ClassifyOutputLine classification mismatch.");
                }

                // AutoSavePathedDirtyDocuments saves pathed dirty docs without opening modals and leaves unpathed dirty docs untouched
                var autoSaveApp = new EditorApp(new EditorLaunchOptions { ProjectDir = tempDir, Headless = true });
                autoSaveApp._vfxWorkspace.Initialize(ref world, ref alloc, stageAssets);
                autoSaveApp._levelWorkspace.Initialize(ref world, ref alloc, stageAssets, tempDir);
                autoSaveApp._uiWorkspace.Initialize(ref world, ref alloc, stageAssets);
                try
                {
                    autoSaveApp._vfxWorkspace.VfxDoc.TryLoadFromFile(vfxPath, out _);
                    autoSaveApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 333f;
                    autoSaveApp._vfxWorkspace.VfxDoc.CommitUndo();

                    // Unpathed dirty Look doc should not block auto-save
                    autoSaveApp._vfxWorkspace.LookDoc.NewDefault();
                    autoSaveApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 3.1f;
                    autoSaveApp._vfxWorkspace.LookDoc.CommitUndo();

                    int autoSavedCount = autoSaveApp.AutoSavePathedDirtyDocuments();
                    if (autoSavedCount != 1 || autoSaveApp._vfxWorkspace.VfxDoc.IsDirty || !autoSaveApp._vfxWorkspace.LookDoc.IsDirty || autoSaveApp._saveAsModal)
                    {
                        throw new InvalidOperationException($"AutoSavePathedDirtyDocuments unexpected result (saved={autoSavedCount}, vfxDirty={autoSaveApp._vfxWorkspace.VfxDoc.IsDirty}, lookDirty={autoSaveApp._vfxWorkspace.LookDoc.IsDirty}, modal={autoSaveApp._saveAsModal}).");
                    }
                }
                finally
                {
                    autoSaveApp._levelWorkspace.Dispose(ref world, ref alloc);
                    autoSaveApp._uiWorkspace.Dispose();
                    autoSaveApp._playController.Dispose();
                }

                // Live process lifecycle, stdout console streaming via Poll(), LastExitCode == 0, Stop() & Dispose()
                var livePlay = new EditorPlayController();
                var liveConsole = new EditorConsoleLog();
                try
                {
                    ProcessStartInfo verPsi = EditorPlayPlan.CreateRedirectedStartInfo("dotnet", tempDir);
                    verPsi.ArgumentList.Add("--version");
                    if (!livePlay.StartCustomCommandForTest(verPsi, "dotnet --version", liveConsole))
                    {
                        throw new InvalidOperationException("EditorPlayController failed to start 'dotnet --version'.");
                    }

                    long playDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 15L);
                    while (livePlay.State != EditorPlayState.Idle && Stopwatch.GetTimestamp() < playDeadline)
                    {
                        livePlay.Poll(liveConsole);
                        Thread.Sleep(15);
                    }

                    livePlay.Poll(liveConsole);
                    if (livePlay.State != EditorPlayState.Idle || livePlay.LastExitCode != 0)
                    {
                        throw new InvalidOperationException($"EditorPlayController live run did not exit cleanly (state={livePlay.State}, exitCode={livePlay.LastExitCode}).");
                    }

                    bool sawGameStdout = false;
                    bool sawExitLine = false;
                    for (int e = 0; e < liveConsole.Entries.Count; e++)
                    {
                        string msg = liveConsole.Entries[e].Message;
                        if (msg.StartsWith("[Game] ", StringComparison.Ordinal))
                        {
                            sawGameStdout = true;
                        }

                        if (msg.Contains("Game exited (code 0)", StringComparison.Ordinal))
                        {
                            sawExitLine = true;
                        }
                    }

                    if (!sawGameStdout || !sawExitLine)
                    {
                        throw new InvalidOperationException($"EditorPlayController live streaming missed expected output (stdout={sawGameStdout}, exit={sawExitLine}).");
                    }

                    // Safe no-op Stop() when Idle
                    livePlay.Stop(liveConsole);
                    if (livePlay.State != EditorPlayState.Idle)
                    {
                        throw new InvalidOperationException("EditorPlayController.Stop on Idle did not stay Idle.");
                    }

                    // Active Stop() on a running child process + StartPlay with invalid plan must NOT stop active process
                    ProcessStartInfo longRunningPsi;
                    if (OperatingSystem.IsWindows())
                    {
                        longRunningPsi = EditorPlayPlan.CreateRedirectedStartInfo("cmd.exe", tempDir);
                        longRunningPsi.ArgumentList.Add("/c");
                        longRunningPsi.ArgumentList.Add("ping -n 15 127.0.0.1 >nul");
                    }
                    else
                    {
                        longRunningPsi = EditorPlayPlan.CreateRedirectedStartInfo("sleep", tempDir);
                        longRunningPsi.ArgumentList.Add("15");
                    }

                    if (!livePlay.StartCustomCommandForTest(longRunningPsi, "long_running_test", liveConsole) ||
                        livePlay.State != EditorPlayState.Running)
                    {
                        throw new InvalidOperationException($"EditorPlayController failed to enter Running state for stop test (state={livePlay.State}).");
                    }

                    // Invalid StartPlay while running must leave active process Running
                    string emptyPlayDir = Path.Combine(tempDir, "empty_play_dir");
                    Directory.CreateDirectory(emptyPlayDir);
                    BringProjectData emptyPlayData = BringProjectData.Default;
                    if (livePlay.StartPlay(emptyPlayDir, in emptyPlayData, null, explicitGameExe: false, liveConsole) ||
                        livePlay.State != EditorPlayState.Running)
                    {
                        throw new InvalidOperationException($"StartPlay with invalid plan stopped active process (state={livePlay.State}).");
                    }

                    liveConsole.Clear();
                    livePlay.Stop(liveConsole);
                    if (livePlay.State != EditorPlayState.Idle)
                    {
                        throw new InvalidOperationException($"Stop() on active running process did not transition immediately to Idle (state={livePlay.State}).");
                    }

                    Thread.Sleep(120);
                    livePlay.Poll(liveConsole);
                    bool sawStoppedMsg = false;
                    for (int e = 0; e < liveConsole.Entries.Count; e++)
                    {
                        string msg = liveConsole.Entries[e].Message;
                        if (msg.Contains("Stopped 'long_running_test'", StringComparison.Ordinal))
                        {
                            sawStoppedMsg = true;
                        }

                        if (msg.Contains("Game exited", StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException($"Cancelled session emitted stale exit log: '{msg}'.");
                        }
                    }

                    if (!sawStoppedMsg)
                    {
                        throw new InvalidOperationException("Stop() on running process did not emit '[Play] Stopped ...' log.");
                    }
                }
                finally
                {
                    livePlay.Dispose();
                }

                // 6. Studio UI theme, embedded fonts & Console severity counter verification
                var counterConsole = new EditorConsoleLog();
                counterConsole.Info("i1");
                counterConsole.Warn("w1");
                counterConsole.Error("e1");
                if (counterConsole.InfoCount != 1 || counterConsole.WarnCount != 1 || counterConsole.ErrorCount != 1)
                {
                    throw new InvalidOperationException($"EditorConsoleLog initial counts mismatch ({counterConsole.InfoCount}/{counterConsole.WarnCount}/{counterConsole.ErrorCount}).");
                }

                for (int i = 0; i < EditorConsoleLog.MaxEntries; i++)
                {
                    counterConsole.Info($"fill_{i}");
                }

                if (counterConsole.Entries.Count != EditorConsoleLog.MaxEntries ||
                    counterConsole.InfoCount != EditorConsoleLog.MaxEntries ||
                    counterConsole.WarnCount != 0 ||
                    counterConsole.ErrorCount != 0)
                {
                    throw new InvalidOperationException($"EditorConsoleLog ring eviction counts mismatch (total={counterConsole.Entries.Count}, inf={counterConsole.InfoCount}, wrn={counterConsole.WarnCount}, err={counterConsole.ErrorCount}).");
                }

                counterConsole.Clear();
                if (counterConsole.Entries.Count != 0 || counterConsole.InfoCount != 0 || counterConsole.WarnCount != 0 || counterConsole.ErrorCount != 0)
                {
                    throw new InvalidOperationException("EditorConsoleLog.Clear did not reset severity counters.");
                }

                counterConsole.Info("Headless studio UI info entry");
                counterConsole.Warn("Headless studio UI warning entry");
                counterConsole.Error("Headless studio UI error entry");

                var headlessBrowser = new AssetBrowserPanel();
                headlessBrowser.SetProjectRoot(tempDir);

                for (int iter = 0; iter < 2; iter++)
                {
                    ImGuiContextPtr themeTestCtx = ImGui.CreateContext();
                    try
                    {
                        ImGui.SetCurrentContext(themeTestCtx);
                        ImGuiSdl3Input.ConfigureContext();
                        if (!EditorTheme.HasCustomFonts ||
                            EditorTheme.FontRegular.Handle == null ||
                            EditorTheme.FontSemiBold.Handle == null ||
                            EditorTheme.FontMono.Handle == null)
                        {
                            throw new InvalidOperationException($"EditorTheme failed to load embedded Inter / JetBrains Mono / Lucide studio fonts on iteration {iter}.");
                        }

                        if (iter == 1)
                        {
                            ImGuiIOPtr io = ImGui.GetIO();
                            Vec3 testVec3 = new(1f, 2f, 3f);
                            UiEdges testEdges = new()
                            {
                                Left = 4f,
                                Right = 6f,
                                Top = 8f,
                                Bottom = 10f,
                            };
                            Vector2 tooltipTarget = new(120f, 80f);

                            // Run multiple 60 Hz headless frames so ImGuiHoveredFlags.DelayShort activates EditorUi.Tooltip and verifies zero ImGui stack imbalances
                            for (int f = 0; f < 12; f++)
                            {
                                io.DisplaySize = new Vector2(1280f, 720f);
                                io.DeltaTime = 1f / 60f;
                                if (f > 0)
                                {
                                    io.AddMousePosEvent(tooltipTarget.X, tooltipTarget.Y);
                                }

                                ImGui.NewFrame();

                                counterConsole.DrawPanel();
                                _ = headlessBrowser.DrawPanel();

                                ImGui.SetNextWindowPos(new Vector2(40f, 40f), ImGuiCond.Always);
                                ImGui.SetNextWindowSize(new Vector2(420f, 320f), ImGuiCond.Always);
                                if (ImGui.Begin("##HeadlessUiSelfTest"))
                                {
                                    if (EditorUi.BeginSection("HeadlessSec", EditorIcons.SlidersHorizontal, "Headless Properties", defaultOpen: true))
                                    {
                                        if (EditorUi.BeginPropertyGrid("HeadlessGrid"))
                                        {
                                            EditorUi.PropertyVec3("Position", ref testVec3, out _, tooltip: "Headless Vec3 tooltip");
                                            EditorUi.PropertyEdges4("Padding", ref testEdges, out _, tooltip: "Headless Edges4 tooltip");
                                            EditorUi.EndPropertyGrid();
                                        }

                                        EditorUi.ToolbarButton("HeadlessTipBtn", EditorIcons.Info, "Hover Target", "Headless tooltip verification");
                                        if (f == 0)
                                        {
                                            Vector2 rMin = ImGui.GetItemRectMin();
                                            Vector2 rMax = ImGui.GetItemRectMax();
                                            tooltipTarget = (rMin + rMax) * 0.5f;
                                        }

                                        EditorUi.Tooltip("Explicit headless tooltip check");
                                        EditorUi.EndSection();
                                    }
                                }

                                ImGui.End();
                                ImGui.Render();
                            }
                        }
                    }
                    finally
                    {
                        ImGui.DestroyContext(themeTestCtx);
                        EditorTheme.ResetFontRefs();
                    }

                    if (EditorTheme.HasCustomFonts ||
                        EditorTheme.FontRegular.Handle != null ||
                        EditorTheme.FontSemiBold.Handle != null ||
                        EditorTheme.FontMono.Handle != null)
                    {
                        throw new InvalidOperationException($"EditorTheme.ResetFontRefs did not clear font handles on iteration {iter}.");
                    }
                }

                // 7. Asset Browser canonical scope (assets/ + raw_assets/ only; top-level bundles/ not mounted & .bpack ignored), EditorPackController, Thumbnails, 9-Slice & UI Anchors
                string treeProjDir = Path.Combine(tempDir, "tree_proj");
                Directory.CreateDirectory(Path.Combine(treeProjDir, "assets", "scenes"));
                Directory.CreateDirectory(Path.Combine(treeProjDir, "assets", "ui"));
                Directory.CreateDirectory(Path.Combine(treeProjDir, "assets", "bundles"));
                Directory.CreateDirectory(Path.Combine(treeProjDir, "bundles"));
                Directory.CreateDirectory(Path.Combine(treeProjDir, "raw_assets", "common", "ui"));
                Directory.CreateDirectory(Path.Combine(treeProjDir, "build"));
                Directory.CreateDirectory(Path.Combine(treeProjDir, "_art_workspace"));
                File.WriteAllText(Path.Combine(treeProjDir, "assets", "scenes", "main.blevel.json"), "{}");
                File.WriteAllText(Path.Combine(treeProjDir, "assets", "ui", "hud.ui.json"), "{}");
                File.WriteAllBytes(Path.Combine(treeProjDir, "assets", "bundles", "common.bpack"), new byte[] { 1, 2, 3, 4 });
                File.WriteAllBytes(Path.Combine(treeProjDir, "assets", "legacy.bpack"), new byte[] { 1, 2, 3, 4 });
                File.WriteAllBytes(Path.Combine(treeProjDir, "bundles", "common.bpack"), new byte[] { 1, 2, 3, 4 });
                File.WriteAllBytes(Path.Combine(treeProjDir, "bundles", "stray_ignored.png"), new byte[] { 137, 80, 78, 71 });
                File.WriteAllText(Path.Combine(treeProjDir, "bundles", "stray_ignored.blevel.json"), "{}");
                File.WriteAllBytes(Path.Combine(treeProjDir, "build", "screenshot.png"), new byte[] { 137, 80, 78, 71 });
                File.WriteAllBytes(Path.Combine(treeProjDir, "_art_workspace", "draft.png"), new byte[] { 137, 80, 78, 71 });
                string testImgPath = Path.Combine(treeProjDir, "raw_assets", "common", "ui", "panel.png");
                File.WriteAllBytes(testImgPath, new byte[] { 137, 80, 78, 71 });
                string testPackJsonPath = Path.Combine(treeProjDir, "raw_assets", "common", "pack.json");
                File.WriteAllText(testPackJsonPath, "{\"compression\":\"lz4\",\"sprites\":[{\"path\":\"other.png\",\"name\":\"other\"}]}\n");

                if (AssetBrowserPanel.TryClassify("common.bpack", out _))
                {
                    throw new InvalidOperationException("AssetBrowserPanel.TryClassify should ignore compiled .bpack archives.");
                }

                var treeBrowser = new AssetBrowserPanel();
                treeBrowser.SetProjectRoot(treeProjDir);
                if (treeBrowser.Items.Count != 3 || treeBrowser.RootFolder.RecursiveAssetCount != 3 || treeBrowser.RootFolder.Children.Count != 2)
                {
                    throw new InvalidOperationException($"AssetBrowserPanel canonical scope mismatch (items={treeBrowser.Items.Count}, rootRec={treeBrowser.RootFolder.RecursiveAssetCount}, rootChildren={treeBrowser.RootFolder.Children.Count}).");
                }

                for (int rc = 0; rc < treeBrowser.RootFolder.Children.Count; rc++)
                {
                    if (string.Equals(treeBrowser.RootFolder.Children[rc].Name, EditorPackController.BundlesFolderName, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("AssetBrowserPanel must not mount top-level bundles/ folder.");
                    }
                }

                // Legitimate user-authored content placed inside assets/bundles/ must NOT be hidden (only .bpack files are skipped)
                string userAuthoredInAssetsBundles = Path.Combine(treeProjDir, "assets", "bundles", "custom_scene.blevel.json");
                File.WriteAllText(userAuthoredInAssetsBundles, "{}");
                treeBrowser.Refresh();
                if (treeBrowser.Items.Count != 4)
                {
                    throw new InvalidOperationException($"AssetBrowserPanel should show legitimate authored files inside assets/bundles/ (expected 4, got {treeBrowser.Items.Count}).");
                }

                File.Delete(userAuthoredInAssetsBundles);
                treeBrowser.Refresh();
                if (treeBrowser.Items.Count != 3)
                {
                    throw new InvalidOperationException($"AssetBrowserPanel refresh after cleanup expected 3, got {treeBrowser.Items.Count}.");
                }

                treeBrowser.SelectFolder("raw_assets/common");
                treeBrowser.IncludeSubfolders = true;
                if (treeBrowser.CountMatchingItems() != 1)
                {
                    throw new InvalidOperationException($"AssetBrowserPanel recursive folder filter expected 1, got {treeBrowser.CountMatchingItems()}.");
                }

                treeBrowser.IncludeSubfolders = false;
                if (treeBrowser.CountMatchingItems() != 0)
                {
                    throw new InvalidOperationException($"AssetBrowserPanel direct folder filter expected 0, got {treeBrowser.CountMatchingItems()}.");
                }

                // EditorPackController canonical multi-bundle & required raw_assets/ resolution (-> top-level bundles/<bundle>.bpack)
                string missingRawProj = Path.Combine(tempDir, "pack_missing_raw");
                Directory.CreateDirectory(missingRawProj);
                List<EditorPackJob> missingJobs = EditorPackController.ResolvePackJobs(missingRawProj, out _, out string missingErr);
                if (missingJobs.Count != 0 || !missingErr.Contains("raw_assets", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"EditorPackController expected missing raw_assets error, got count={missingJobs.Count}, err='{missingErr}'.");
                }

                string multiBundleProj = Path.Combine(tempDir, "pack_multi");
                Directory.CreateDirectory(Path.Combine(multiBundleProj, "raw_assets", "common", "ui"));
                Directory.CreateDirectory(Path.Combine(multiBundleProj, "raw_assets", "level1"));
                Directory.CreateDirectory(Path.Combine(multiBundleProj, "raw_assets", "empty_dir"));
                File.WriteAllBytes(Path.Combine(multiBundleProj, "raw_assets", "common", "ui", "panel.png"), new byte[] { 137, 80, 78, 71 });
                File.WriteAllBytes(Path.Combine(multiBundleProj, "raw_assets", "level1", "prop.png"), new byte[] { 137, 80, 78, 71 });
                File.WriteAllBytes(Path.Combine(multiBundleProj, "raw_assets", "stray.png"), new byte[] { 137, 80, 78, 71 });
                List<EditorPackJob> multiJobs = EditorPackController.ResolvePackJobs(multiBundleProj, out List<string> multiWarnings, out string multiErr);
                string multiOut0 = multiJobs.Count > 0 ? multiJobs[0].OutputPackPath.Replace('\\', '/') : string.Empty;
                string multiOut1 = multiJobs.Count > 1 ? multiJobs[1].OutputPackPath.Replace('\\', '/') : string.Empty;
                if (!string.IsNullOrEmpty(multiErr) ||
                    multiJobs.Count != 2 ||
                    multiJobs[0].BundleName != "common" ||
                    multiJobs[1].BundleName != "level1" ||
                    !multiOut0.EndsWith("/bundles/common.bpack", StringComparison.OrdinalIgnoreCase) ||
                    multiOut0.Contains("/assets/bundles/", StringComparison.OrdinalIgnoreCase) ||
                    !multiOut1.EndsWith("/bundles/level1.bpack", StringComparison.OrdinalIgnoreCase) ||
                    multiOut1.Contains("/assets/bundles/", StringComparison.OrdinalIgnoreCase) ||
                    multiWarnings.Count != 1)
                {
                    throw new InvalidOperationException($"EditorPackController multi-bundle resolution mismatch (count={multiJobs.Count}, out0='{multiOut0}', out1='{multiOut1}', warnings={multiWarnings.Count}, err='{multiErr}').");
                }

                string singleRootPackProj = Path.Combine(tempDir, "pack_root_json");
                Directory.CreateDirectory(Path.Combine(singleRootPackProj, "raw_assets"));
                File.WriteAllText(Path.Combine(singleRootPackProj, "raw_assets", "pack.json"), "{}\n");
                List<EditorPackJob> rootJobs = EditorPackController.ResolvePackJobs(singleRootPackProj, out _, out string rootErr);
                string rootOut0 = rootJobs.Count > 0 ? rootJobs[0].OutputPackPath.Replace('\\', '/') : string.Empty;
                if (!string.IsNullOrEmpty(rootErr) ||
                    rootJobs.Count != 1 ||
                    rootJobs[0].BundleName != "common" ||
                    !rootOut0.EndsWith("/bundles/common.bpack", StringComparison.OrdinalIgnoreCase) ||
                    rootOut0.Contains("/assets/bundles/", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"EditorPackController root pack.json resolution mismatch (count={rootJobs.Count}, out0='{rootOut0}', err='{rootErr}').");
                }

                string looseRootProj = Path.Combine(tempDir, "pack_loose_root");
                Directory.CreateDirectory(Path.Combine(looseRootProj, "raw_assets"));
                File.WriteAllBytes(Path.Combine(looseRootProj, "raw_assets", "hero.png"), new byte[] { 137, 80, 78, 71 });
                List<EditorPackJob> looseJobs = EditorPackController.ResolvePackJobs(looseRootProj, out _, out string looseErr);
                string looseOut0 = looseJobs.Count > 0 ? looseJobs[0].OutputPackPath.Replace('\\', '/') : string.Empty;
                if (!string.IsNullOrEmpty(looseErr) ||
                    looseJobs.Count != 1 ||
                    looseJobs[0].BundleName != "common" ||
                    !looseOut0.EndsWith("/bundles/common.bpack", StringComparison.OrdinalIgnoreCase) ||
                    looseOut0.Contains("/assets/bundles/", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"EditorPackController loose root resolution mismatch (count={looseJobs.Count}, out0='{looseOut0}', err='{looseErr}').");
                }

                string emptyRawProj = Path.Combine(tempDir, "pack_empty_raw");
                Directory.CreateDirectory(Path.Combine(emptyRawProj, "raw_assets", "common"));
                File.WriteAllText(Path.Combine(emptyRawProj, "raw_assets", "common", ".gitkeep"), string.Empty);
                List<EditorPackJob> emptyJobs = EditorPackController.ResolvePackJobs(emptyRawProj, out _, out string emptyErr);
                if (emptyJobs.Count != 0 || string.IsNullOrEmpty(emptyErr))
                {
                    throw new InvalidOperationException($"EditorPackController expected empty raw_assets error, got count={emptyJobs.Count}.");
                }

                // EditorPackController.ClassifyPackOutputLine regression checks
                if (EditorPackController.ClassifyPackOutputLine("Foo.cs(10,5): error CS1002: ; expected", isErrorStream: false) != EditorLogLevel.Error ||
                    EditorPackController.ClassifyPackOutputLine("[BringPacker] ERROR: Missing pack.json", isErrorStream: false) != EditorLogLevel.Error ||
                    EditorPackController.ClassifyPackOutputLine("[BringPacker] FAIL: Loose texture detected", isErrorStream: false) != EditorLogLevel.Error ||
                    EditorPackController.ClassifyPackOutputLine("Build FAILED.", isErrorStream: false) != EditorLogLevel.Error ||
                    EditorPackController.ClassifyPackOutputLine("Foo.cs(12,5): warning CS0168: unused", isErrorStream: false) != EditorLogLevel.Warn ||
                    EditorPackController.ClassifyPackOutputLine("[BringPacker] WARN: Oversized sprite", isErrorStream: false) != EditorLogLevel.Warn ||
                    EditorPackController.ClassifyPackOutputLine("[BringPacker] Packed 12 sprites -> common.bpack", isErrorStream: false) != EditorLogLevel.Info ||
                    EditorPackController.ClassifyPackOutputLine("Foo.cs(12,5): warning CS0168: unused", isErrorStream: true) != EditorLogLevel.Warn ||
                    EditorPackController.ClassifyPackOutputLine("Fatal stderr failure", isErrorStream: true) != EditorLogLevel.Error)
                {
                    throw new InvalidOperationException("EditorPackController.ClassifyPackOutputLine classification mismatch.");
                }

                // EditorPackController bounded-queue oldest-drop / newest-preservation check
                var packQueueCtrl = new EditorPackController();
                var packQueueConsole = new EditorConsoleLog();
                try
                {
                    const string PackSentinel = "[Pack] Finished: sentinel";
                    int overflowTotal = EditorPackController.MaxQueuedLogLines + 25;
                    for (int q = 0; q < overflowTotal - 1; q++)
                    {
                        packQueueCtrl.EnqueueLog(EditorLogLevel.Info, $"[Pack] Line {q}");
                    }

                    packQueueCtrl.EnqueueLog(EditorLogLevel.Info, PackSentinel);
                    packQueueCtrl.Poll(packQueueConsole, out _);

                    bool sawDroppedWarn = false;
                    bool sawSentinel = false;
                    for (int e = 0; e < packQueueConsole.Entries.Count; e++)
                    {
                        EditorLogEntry entry = packQueueConsole.Entries[e];
                        if (entry.Level == EditorLogLevel.Warn && entry.Message.Contains("Dropped 25 queued log line(s)", StringComparison.Ordinal))
                        {
                            sawDroppedWarn = true;
                        }

                        if (entry.Message == PackSentinel)
                        {
                            sawSentinel = true;
                        }
                    }

                    if (!sawDroppedWarn || !sawSentinel)
                    {
                        throw new InvalidOperationException($"EditorPackController queue overflow check failed (droppedWarn={sawDroppedWarn}, sentinel={sawSentinel}).");
                    }
                }
                finally
                {
                    packQueueCtrl.Dispose();
                }

                // EditorPackController async lifecycle (Start -> Poll -> Cancel -> Dispose) & atomic .bpack.tmp preservation
                string stageTestDir = Path.Combine(tempDir, "pack_stage_test");
                string stageRawDir = Path.Combine(stageTestDir, "raw_assets", "common");
                string stageBundlesDir = Path.Combine(stageTestDir, "bundles");
                Directory.CreateDirectory(stageRawDir);
                Directory.CreateDirectory(stageBundlesDir);
                string stageBpackPath = Path.Combine(stageBundlesDir, "common.bpack");
                string stageTmpPath = stageBpackPath + ".tmp";
                File.WriteAllText(stageBpackPath, "VALID_BPACK_V1", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                var stageJob = new EditorPackJob("common", stageRawDir, stageBpackPath);

                var stagePackCtrl = new EditorPackController();
                var stagePackConsole = new EditorConsoleLog();
                try
                {
                    // 1) Failing staged write: writes garbage to .tmp and exits non-zero -> preserves VALID_BPACK_V1 and deletes .tmp
                    ProcessStartInfo failStagePsi = OperatingSystem.IsWindows()
                        ? CreateShellCommandStartInfo("cmd.exe", stageBundlesDir, "/c", "echo GARBAGE>common.bpack.tmp & exit /b 1")
                        : CreateShellCommandStartInfo("/bin/sh", stageBundlesDir, "-c", "printf 'GARBAGE' > common.bpack.tmp; exit 1");

                    if (!stagePackCtrl.StartCustomStageForTest(stageJob, failStagePsi, stagePackConsole))
                    {
                        throw new InvalidOperationException("EditorPackController failed to start failing stage test.");
                    }

                    long stageDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 15L);
                    bool failRefresh = false;
                    EditorPackOutcome failOutcome = EditorPackOutcome.None;
                    while (stagePackCtrl.IsPacking && Stopwatch.GetTimestamp() < stageDeadline)
                    {
                        stagePackCtrl.Poll(stagePackConsole, out bool r, out EditorPackOutcome o);
                        failRefresh |= r;
                        if (o != EditorPackOutcome.None)
                        {
                            failOutcome = o;
                        }

                        Thread.Sleep(15);
                    }

                    stagePackCtrl.Poll(stagePackConsole, out bool failFinalRefresh, out EditorPackOutcome failFinalOutcome);
                    failRefresh |= failFinalRefresh;
                    if (failFinalOutcome != EditorPackOutcome.None)
                    {
                        failOutcome = failFinalOutcome;
                    }

                    if (stagePackCtrl.IsPacking ||
                        failRefresh ||
                        failOutcome != EditorPackOutcome.Failed ||
                        File.Exists(stageTmpPath) ||
                        File.ReadAllText(stageBpackPath) != "VALID_BPACK_V1")
                    {
                        throw new InvalidOperationException($"EditorPackController failing stage corrupted output or leaked .tmp (packing={stagePackCtrl.IsPacking}, refresh={failRefresh}, outcome={failOutcome}, tmpExists={File.Exists(stageTmpPath)}).");
                    }

                    // 2) Cancelled staged run: writes garbage to .tmp then sleeps; Cancel() terminates cleanly, preserves VALID_BPACK_V1, deletes .tmp
                    ProcessStartInfo cancelStagePsi = OperatingSystem.IsWindows()
                        ? CreateShellCommandStartInfo("cmd.exe", stageBundlesDir, "/c", "echo PARTIAL>common.bpack.tmp & ping -n 15 127.0.0.1 >nul")
                        : CreateShellCommandStartInfo("/bin/sh", stageBundlesDir, "-c", "printf 'PARTIAL' > common.bpack.tmp; sleep 15");

                    if (!stagePackCtrl.StartCustomStageForTest(stageJob, cancelStagePsi, stagePackConsole))
                    {
                        throw new InvalidOperationException("EditorPackController failed to start cancel stage test.");
                    }

                    long waitTmpDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 3L);
                    while (!File.Exists(stageTmpPath) && stagePackCtrl.IsPacking && Stopwatch.GetTimestamp() < waitTmpDeadline)
                    {
                        Thread.Sleep(15);
                    }

                    stagePackCtrl.Cancel();
                    long cancelDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 10L);
                    bool cancelRefresh = false;
                    EditorPackOutcome cancelOutcome = EditorPackOutcome.None;
                    while (stagePackCtrl.IsPacking && Stopwatch.GetTimestamp() < cancelDeadline)
                    {
                        stagePackCtrl.Poll(stagePackConsole, out bool r, out EditorPackOutcome o);
                        cancelRefresh |= r;
                        if (o != EditorPackOutcome.None)
                        {
                            cancelOutcome = o;
                        }

                        Thread.Sleep(15);
                    }

                    stagePackCtrl.Poll(stagePackConsole, out bool cancelFinalRefresh, out EditorPackOutcome cancelFinalOutcome);
                    cancelRefresh |= cancelFinalRefresh;
                    if (cancelFinalOutcome != EditorPackOutcome.None)
                    {
                        cancelOutcome = cancelFinalOutcome;
                    }

                    if (stagePackCtrl.IsPacking ||
                        cancelRefresh ||
                        cancelOutcome != EditorPackOutcome.Cancelled ||
                        File.Exists(stageTmpPath) ||
                        File.ReadAllText(stageBpackPath) != "VALID_BPACK_V1")
                    {
                        throw new InvalidOperationException($"EditorPackController cancelled stage corrupted output or leaked .tmp (packing={stagePackCtrl.IsPacking}, refresh={cancelRefresh}, outcome={cancelOutcome}, tmpExists={File.Exists(stageTmpPath)}).");
                    }

                    // 3) Succeeding staged run: writes NEW_BPACK_V2 to .tmp and exits 0 -> atomically promotes to common.bpack, deletes .tmp, triggers refresh
                    ProcessStartInfo okStagePsi = OperatingSystem.IsWindows()
                        ? CreateShellCommandStartInfo("cmd.exe", stageBundlesDir, "/c", "echo NEW_BPACK_V2>common.bpack.tmp")
                        : CreateShellCommandStartInfo("/bin/sh", stageBundlesDir, "-c", "printf 'NEW_BPACK_V2' > common.bpack.tmp");

                    if (!stagePackCtrl.StartCustomStageForTest(stageJob, okStagePsi, stagePackConsole))
                    {
                        throw new InvalidOperationException("EditorPackController failed to start succeeding stage test.");
                    }

                    long okDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 15L);
                    bool okRefresh = false;
                    EditorPackOutcome okOutcome = EditorPackOutcome.None;
                    while (stagePackCtrl.IsPacking && Stopwatch.GetTimestamp() < okDeadline)
                    {
                        stagePackCtrl.Poll(stagePackConsole, out bool r, out EditorPackOutcome o);
                        okRefresh |= r;
                        if (o != EditorPackOutcome.None)
                        {
                            okOutcome = o;
                        }

                        Thread.Sleep(15);
                    }

                    stagePackCtrl.Poll(stagePackConsole, out bool okFinalRefresh, out EditorPackOutcome okFinalOutcome);
                    okRefresh |= okFinalRefresh;
                    if (okFinalOutcome != EditorPackOutcome.None)
                    {
                        okOutcome = okFinalOutcome;
                    }

                    if (stagePackCtrl.IsPacking ||
                        !okRefresh ||
                        okOutcome != EditorPackOutcome.Succeeded ||
                        File.Exists(stageTmpPath) ||
                        File.ReadAllText(stageBpackPath).Trim() != "NEW_BPACK_V2")
                    {
                        throw new InvalidOperationException($"EditorPackController succeeding stage failed atomic promotion (packing={stagePackCtrl.IsPacking}, refresh={okRefresh}, outcome={okOutcome}, tmpExists={File.Exists(stageTmpPath)}, content='{File.ReadAllText(stageBpackPath)}').");
                    }

                    bool sawTopLevelBundlesLog = false;
                    for (int e = 0; e < stagePackConsole.Entries.Count; e++)
                    {
                        string msg = stagePackConsole.Entries[e].Message;
                        if (msg.Contains("into 'bundles/'", StringComparison.Ordinal))
                        {
                            sawTopLevelBundlesLog = true;
                        }

                        if (msg.Contains("assets/bundles", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException($"EditorPackController console output still referenced legacy 'assets/bundles': '{msg}'.");
                        }
                    }

                    if (!sawTopLevelBundlesLog)
                    {
                        throw new InvalidOperationException("EditorPackController console output did not log packing into top-level 'bundles/'.");
                    }
                }
                finally
                {
                    stagePackCtrl.Dispose();
                }

                // Box-filter downscale (4x2 -> 2x1) & fit rect math
                byte[] srcRgba = new byte[4 * 2 * 4];
                for (int px = 0; px < 8; px++)
                {
                    srcRgba[px * 4 + 0] = 200;
                    srcRgba[px * 4 + 1] = 100;
                    srcRgba[px * 4 + 2] = 50;
                    srcRgba[px * 4 + 3] = 255;
                }

                byte[] down = EditorThumbnailCache.DownscaleRgbaBox(srcRgba, 4, 2, 2, out int dw, out int dh);
                if (dw != 2 || dh != 1 || down.Length != 8 || down[0] != 200 || down[1] != 100 || down[2] != 50 || down[3] != 255)
                {
                    throw new InvalidOperationException($"EditorThumbnailCache.DownscaleRgbaBox unexpected output ({dw}x{dh}, len={down.Length}).");
                }

                // Overflowing dimensions (30000x30000 on tiny span) & corrupt / oversized PNG headers fail gracefully with no exception
                byte[] tinySpan = new byte[16];
                byte[] overflowDown = EditorThumbnailCache.DownscaleRgbaBox(tinySpan, 30000, 30000, 96, out int odw, out int odh);
                if (overflowDown.Length != 0 || odw != 0 || odh != 0)
                {
                    throw new InvalidOperationException($"EditorThumbnailCache.DownscaleRgbaBox did not reject overflowing dimensions ({odw}x{odh}, len={overflowDown.Length}).");
                }

                byte[] badPngBytes = { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0 };
                if (EditorThumbnailCache.TryValidateImageHeader(badPngBytes, out _, out _))
                {
                    throw new InvalidOperationException("EditorThumbnailCache.TryValidateImageHeader accepted truncated/corrupt PNG bytes.");
                }

                // Synthetic PNG IHDR declaring 20000x20000 (> 16384 limit) must be rejected before full decode
                byte[] hugeIhdrPng =
                {
                    137, 80, 78, 71, 13, 10, 26, 10,
                    0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
                    0x00, 0x00, 0x4E, 0x20, // width = 20000
                    0x00, 0x00, 0x4E, 0x20, // height = 20000
                    8, 6, 0, 0, 0,
                    0, 0, 0, 0,
                };
                if (EditorThumbnailCache.TryValidateImageHeader(hugeIhdrPng, out _, out _))
                {
                    throw new InvalidOperationException("EditorThumbnailCache.TryValidateImageHeader accepted 20000x20000 PNG header.");
                }

                // SpriteSliceEditor pack.json round-trip (preserving unrelated keys & 0-slice removal)
                string resolvedPack = SpriteSliceEditor.ResolveTargetPackJsonPath(testImgPath, treeProjDir);
                if (!string.Equals(Path.GetFullPath(resolvedPack), Path.GetFullPath(testPackJsonPath), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"SpriteSliceEditor resolved wrong pack.json: '{resolvedPack}'.");
                }

                if (!SpriteSliceEditor.TrySaveSpriteMetaToPackJson(resolvedPack, "ui/panel.png", spriteName: null, new Vec4(12f, 16f, 14f, 18f), new Vec2(0.25f, 0.75f), savePivot: true, out string sliceErr))
                {
                    throw new InvalidOperationException($"SpriteSliceEditor save failed: {sliceErr}");
                }

                string packText = File.ReadAllText(resolvedPack);
                if (!packText.Contains("\"compression\": \"lz4\"", StringComparison.Ordinal) || !packText.Contains("\"other.png\"", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("SpriteSliceEditor save did not preserve unrelated pack.json fields.");
                }

                if (!SpriteSliceEditor.TryLoadSpriteMetaFromPackJson(resolvedPack, "ui/panel.png", out Vec4 loadedSlice, out Vec2 loadedPivot, out bool loadedHasPivot) ||
                    !loadedHasPivot ||
                    MathF.Abs(loadedSlice.X - 12f) > 1e-3f || MathF.Abs(loadedSlice.Y - 16f) > 1e-3f ||
                    MathF.Abs(loadedSlice.Z - 14f) > 1e-3f || MathF.Abs(loadedSlice.W - 18f) > 1e-3f ||
                    MathF.Abs(loadedPivot.X - 0.25f) > 1e-3f || MathF.Abs(loadedPivot.Y - 0.75f) > 1e-3f)
                {
                    throw new InvalidOperationException($"SpriteSliceEditor round-trip mismatch: slice={loadedSlice}, pivot={loadedPivot}, hasPivot={loadedHasPivot}.");
                }

                if (!SpriteSliceEditor.TrySaveSpriteMetaToPackJson(resolvedPack, "ui/panel.png", spriteName: null, Vec4.Zero, new Vec2(0.5f, 0.5f), savePivot: false, out sliceErr))
                {
                    throw new InvalidOperationException($"SpriteSliceEditor 0-slice reset failed: {sliceErr}");
                }

                if (!SpriteSliceEditor.TryLoadSpriteMetaFromPackJson(resolvedPack, "ui/panel.png", out Vec4 resetSlice, out _, out bool resetHasPivot) ||
                    resetSlice.X != 0f || resetSlice.Y != 0f || resetSlice.Z != 0f || resetSlice.W != 0f || resetHasPivot)
                {
                    throw new InvalidOperationException($"SpriteSliceEditor 0-slice reset did not clear slice/pivot: {resetSlice}, hasPivot={resetHasPivot}.");
                }

                // SpriteSliceEditor cross-folder collision, JSON comments & trailing commas, and omitted "name" preservation
                string collisionPack = Path.Combine(treeProjDir, "collision_pack.json");
                File.WriteAllText(
                    collisionPack,
                    "{\n  // pack comment\n  \"sprites\": [\n    { \"path\": \"hud/panel.png\", \"name\": \"panel\", \"slice\": [4, 4, 4, 4], },\n  ],\n}\n");
                if (!SpriteSliceEditor.TrySaveSpriteMetaToPackJson(collisionPack, "ui/panel.png", spriteName: null, new Vec4(10f, 12f, 14f, 16f), new Vec2(0.5f, 0.5f), savePivot: false, out sliceErr))
                {
                    throw new InvalidOperationException($"SpriteSliceEditor collision save failed: {sliceErr}");
                }

                JsonNode? colRoot = JsonNode.Parse(File.ReadAllText(collisionPack));
                if (colRoot is not JsonObject colObj || colObj["sprites"] is not JsonArray colSprites || colSprites.Count != 2)
                {
                    throw new InvalidOperationException($"SpriteSliceEditor collision pack expected 2 sprite entries, got {(colRoot?["sprites"] as JsonArray)?.Count ?? -1}.");
                }

                JsonObject? hudEntry = colSprites[0] as JsonObject;
                JsonObject? uiEntry = colSprites[1] as JsonObject;
                if (hudEntry?["path"]?.GetValue<string>() != "hud/panel.png" ||
                    hudEntry?["name"]?.GetValue<string>() != "panel" ||
                    uiEntry?["path"]?.GetValue<string>() != "ui/panel.png" ||
                    uiEntry?["name"] != null)
                {
                    throw new InvalidOperationException($"SpriteSliceEditor collision entries mismatch: hud={hudEntry?.ToJsonString()}, ui={uiEntry?.ToJsonString()}.");
                }

                // SpriteSliceEditor.ResolveTargetPackJsonPath falls back to bundle root <root>/raw_assets/<bundle>/pack.json when none exists
                string noPackProj = Path.Combine(tempDir, "nopack_proj");
                string noPackImg = Path.Combine(noPackProj, "raw_assets", "common", "ui", "panel.png");
                Directory.CreateDirectory(Path.GetDirectoryName(noPackImg)!);
                File.WriteAllBytes(noPackImg, badPngBytes);
                string resolvedBundlePack = SpriteSliceEditor.ResolveTargetPackJsonPath(noPackImg, noPackProj);
                string expectedBundlePack = Path.Combine(noPackProj, "raw_assets", "common", "pack.json");
                if (!string.Equals(Path.GetFullPath(resolvedBundlePack), Path.GetFullPath(expectedBundlePack), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"ResolveTargetPackJsonPath expected bundle root '{expectedBundlePack}', got '{resolvedBundlePack}'.");
                }

                // SpriteSliceEditor !hasPreview must NOT clobber loaded borders > 128 px
                if (!SpriteSliceEditor.TrySaveSpriteMetaToPackJson(expectedBundlePack, "ui/panel.png", spriteName: null, new Vec4(180f, 180f, 180f, 180f), new Vec2(0.5f, 0.5f), savePivot: false, out sliceErr))
                {
                    throw new InvalidOperationException($"SpriteSliceEditor >128 border fixture save failed: {sliceErr}");
                }

                var sliceEditorCheck = new SpriteSliceEditor();
                sliceEditorCheck.Open(noPackImg, noPackProj, new EditorConsoleLog());
                sliceEditorCheck.SyncBordersForPreview(hasPreview: false, srcW: 0, srcH: 0);
                Vec4 preservedBorders = sliceEditorCheck.CurrentBorders;
                if (MathF.Abs(preservedBorders.X - 180f) > 1e-3f ||
                    MathF.Abs(preservedBorders.Y - 180f) > 1e-3f ||
                    MathF.Abs(preservedBorders.Z - 180f) > 1e-3f ||
                    MathF.Abs(preservedBorders.W - 180f) > 1e-3f)
                {
                    throw new InvalidOperationException($"SpriteSliceEditor clobbered >128px borders when !hasPreview: {preservedBorders}.");
                }

                // UI Anchor screen-point mapping across corners & center
                Vector2 aCenter = UiWorkspace.ComputeAnchorScreenPoint(UiAnchor.Center, new Vector2(100f, 50f), new Vector2(300f, 250f));
                Vector2 aBr = UiWorkspace.ComputeAnchorScreenPoint(UiAnchor.BottomRight, new Vector2(100f, 50f), new Vector2(300f, 250f));
                Vector2 aTl = UiWorkspace.ComputeAnchorScreenPoint(UiAnchor.TopLeft, new Vector2(100f, 50f), new Vector2(300f, 250f));
                if (Vector2.Distance(aCenter, new Vector2(200f, 150f)) > 0.01f ||
                    Vector2.Distance(aBr, new Vector2(300f, 250f)) > 0.01f ||
                    Vector2.Distance(aTl, new Vector2(100f, 50f)) > 0.01f)
                {
                    throw new InvalidOperationException($"UiWorkspace.ComputeAnchorScreenPoint mismatch: center={aCenter}, br={aBr}, tl={aTl}.");
                }

                // UiWorkspace.ComputeParentInnerRect matches UiSystem padded container innerRect and TopLeft-anchored child position
                LinearArena innerTestArena = LinearArena.Create(256 * 1024, StringId.Hash("UiInnerRectTest").Value);
                try
                {
                    UiContext innerUi = UiContext.Create(
                        ref innerTestArena,
                        stageAssets.WhiteTexture,
                        stageAssets.DefaultFont,
                        maxNodes: 32,
                        maxWidgets: 32,
                        frameTextBytes: 2048);
                    InputState emptyInput = default;
                    UiSystem.BeginFrame(ref innerUi, in emptyInput, 1280, 720, 1f / 60f, 1280, 720);

                    UiStyle paddedParentStyle = UiStyle.DefaultContainer();
                    paddedParentStyle.Anchor = UiAnchor.BottomLeft;
                    paddedParentStyle.AnchorOffset = new Vec2(50f, 40f);
                    paddedParentStyle.Width = UiSize.Fixed(300f);
                    paddedParentStyle.Height = UiSize.Fixed(200f);
                    paddedParentStyle.Padding = new UiEdges
                    {
                        Left = 20f,
                        Right = 10f,
                        Top = 30f,
                        Bottom = 15f,
                    };

                    int parentNodeIdx = UiSystem.BeginContainer(ref innerUi, StringId.Hash("padded_parent"), in paddedParentStyle);

                    UiStyle anchoredChildStyle = UiStyle.DefaultContainer();
                    anchoredChildStyle.Anchor = UiAnchor.TopLeft;
                    anchoredChildStyle.AnchorOffset = Vec2.Zero;
                    anchoredChildStyle.Width = UiSize.Fixed(80f);
                    anchoredChildStyle.Height = UiSize.Fixed(40f);
                    int childNodeIdx = UiSystem.Panel(ref innerUi, StringId.Hash("tl_child"), in anchoredChildStyle);

                    UiSystem.EndContainer(ref innerUi);
                    UiSystem.EndFrameAndLayout(ref innerUi, in emptyInput);

                    Vector4 innerRect = UiWorkspace.ComputeParentInnerRect(in innerUi.Nodes[parentNodeIdx]);
                    Vec4 childRect = innerUi.Nodes[childNodeIdx].ResolvedRect;
                    if (MathF.Abs(innerRect.X - 70f) > 0.01f ||
                        MathF.Abs(innerRect.Y - 55f) > 0.01f ||
                        MathF.Abs(innerRect.Z - 270f) > 0.01f ||
                        MathF.Abs(innerRect.W - 155f) > 0.01f ||
                        MathF.Abs(childRect.X - innerRect.X) > 0.01f ||
                        MathF.Abs((childRect.Y + childRect.W) - (innerRect.Y + innerRect.W)) > 0.01f)
                    {
                        throw new InvalidOperationException($"UiWorkspace.ComputeParentInnerRect mismatch: inner={innerRect}, child={childRect}.");
                    }
                }
                finally
                {
                    innerTestArena.Dispose();
                }

                // Minimal starter main.blevel.json schema verification (mirrors template/assets/scenes/main.blevel.json)
                const string StarterMainLevelJson = """
                {
                  "schemaVersion": 1,
                  "name": "main",
                  "lookPresetPath": "",
                  "objects": [
                    {
                      "name": "Ground",
                      "parentIndex": -1,
                      "kind": "GltfModel",
                      "position": [0, -0.25, 0],
                      "rotationEulerDeg": [0, 0, 0],
                      "scale": [12, 0.5, 12],
                      "assetName": "__preview_box__",
                      "color": [0.24, 0.28, 0.35, 1]
                    },
                    {
                      "name": "KeyLight",
                      "parentIndex": -1,
                      "kind": "PointLight",
                      "position": [-2.5, 3, 2.5],
                      "lightRadius": 12,
                      "lightIntensity": 2
                    }
                  ],
                  "colliders": [
                    {
                      "name": "GroundCollider",
                      "kind": "Box3D",
                      "center": [0, -0.25, 0],
                      "halfExtents": [6, 0.25, 6]
                    }
                  ],
                  "markers": [
                    {
                      "name": "PlayerSpawn",
                      "kind": "PlayerSpawn",
                      "position": [0, 0, 0],
                      "properties": []
                    }
                  ]
                }
                """;
                string starterLevelFile = Path.Combine(tempDir, "starter_template_main.blevel.json");
                File.WriteAllText(starterLevelFile, StarterMainLevelJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                var starterDoc = new LevelDocument();
                if (!starterDoc.TryLoadFromFile(starterLevelFile, out string starterErr) ||
                    starterDoc.Name != "main" ||
                    starterDoc.Objects.Count != 2 ||
                    starterDoc.Colliders.Count != 1 ||
                    starterDoc.Markers.Count != 1)
                {
                    throw new InvalidOperationException($"Starter main.blevel.json load mismatch: err='{starterErr}', name='{starterDoc.Name}', objs={starterDoc.Objects.Count}, cols={starterDoc.Colliders.Count}, mkrs={starterDoc.Markers.Count}.");
                }

                // 8. Unsaved Changes Quit Confirmation (Unity-style Save & Quit / Don't Save / Cancel)
                var quitApp = new EditorApp(new EditorLaunchOptions { ProjectDir = tempDir, Headless = true });
                quitApp._vfxWorkspace.Initialize(ref world, ref alloc, stageAssets);
                quitApp._levelWorkspace.Initialize(ref world, ref alloc, stageAssets, tempDir);
                quitApp._uiWorkspace.Initialize(ref world, ref alloc, stageAssets);
                try
                {
                    // Clean editor quits immediately without modal
                    if (quitApp.HasAnyUnsavedChanges())
                    {
                        throw new InvalidOperationException("Freshly initialized EditorApp reported unexpected unsaved changes.");
                    }

                    quitApp.RequestQuit();
                    if (!quitApp._quitRequested || quitApp._confirmQuitModal)
                    {
                        throw new InvalidOperationException("Clean RequestQuit did not quit immediately.");
                    }

                    // Reset quit flag, dirty pathed Level + unpathed VFX + unpathed UI -> prompts confirmation
                    quitApp._quitRequested = false;
                    string quitLevelPath = Path.Combine(tempDir, "quit_level.blevel.json");
                    if (!quitApp._levelWorkspace.Doc.SaveAs(quitLevelPath, out err))
                    {
                        throw new InvalidOperationException($"Quit test level initial save failed: {err}");
                    }

                    quitApp._levelWorkspace.Doc.Name = "quit_level_edited";
                    quitApp._levelWorkspace.Doc.IsDirty = true;
                    quitApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 88f;
                    quitApp._vfxWorkspace.VfxDoc.IsDirty = true;
                    quitApp._uiWorkspace.Doc.Name = "quit_ui_edited";
                    quitApp._uiWorkspace.Doc.IsDirty = true;

                    quitApp.RequestQuit();
                    List<string> unsavedLabels = quitApp.GetUnsavedDocumentLabels();
                    if (quitApp._quitRequested || !quitApp._confirmQuitModal || unsavedLabels.Count != 3)
                    {
                        throw new InvalidOperationException($"Dirty RequestQuit expected confirm modal + 3 dirty docs, got quit={quitApp._quitRequested}, modal={quitApp._confirmQuitModal}, labels={unsavedLabels.Count}.");
                    }

                    // Cancel keeps editor open
                    quitApp.CancelQuit();
                    if (quitApp._quitRequested || quitApp._confirmQuitModal || quitApp._quitAfterSaveAll)
                    {
                        throw new InvalidOperationException("CancelQuit did not clear modal/quit flags.");
                    }

                    // Save & Quit saves pathed Level immediately and queues unpathed VFX -> UI -> sets _quitRequested once all saved
                    if (!quitApp.BeginSaveAllAndQuit(tempDir) ||
                        quitApp._levelWorkspace.Doc.IsDirty ||
                        quitApp._quitRequested ||
                        !quitApp._quitAfterSaveAll ||
                        !quitApp._saveAsModal ||
                        quitApp._saveAsTarget != "vfx" ||
                        quitApp._pendingSaveAsQueue.Count != 1)
                    {
                        throw new InvalidOperationException("BeginSaveAllAndQuit did not save pathed Level and queue unpathed VFX -> UI.");
                    }

                    quitApp._modalFilePath = Path.Combine(tempDir, "quit_saved.vfx.json");
                    quitApp._saveAsModal = false;
                    if (!quitApp.TryCommitSaveAs(tempDir, out err) ||
                        quitApp._vfxWorkspace.VfxDoc.IsDirty ||
                        quitApp._quitRequested ||
                        !quitApp._saveAsModal ||
                        quitApp._saveAsTarget != "ui")
                    {
                        throw new InvalidOperationException($"BeginSaveAllAndQuit did not advance from VFX to UI: {err}");
                    }

                    quitApp._modalFilePath = Path.Combine(tempDir, "quit_saved.ui.json");
                    quitApp._saveAsModal = false;
                    if (!quitApp.TryCommitSaveAs(tempDir, out err) ||
                        quitApp._uiWorkspace.Doc.IsDirty ||
                        quitApp.HasAnyUnsavedChanges() ||
                        !quitApp._quitRequested ||
                        quitApp._quitAfterSaveAll)
                    {
                        throw new InvalidOperationException($"BeginSaveAllAndQuit did not quit after saving final queued UI document: {err}");
                    }

                    // Don't Save discards dirty edits and quits immediately
                    quitApp._quitRequested = false;
                    quitApp._uiWorkspace.Doc.IsDirty = true;
                    quitApp.RequestQuit();
                    if (!quitApp._confirmQuitModal || quitApp._quitRequested)
                    {
                        throw new InvalidOperationException("Dirty UI RequestQuit did not trigger confirmation modal.");
                    }

                    quitApp.DiscardChangesAndQuit();
                    if (!quitApp._quitRequested || quitApp._confirmQuitModal || !quitApp._uiWorkspace.Doc.IsDirty)
                    {
                        throw new InvalidOperationException("DiscardChangesAndQuit did not request immediate quit without saving.");
                    }

                    // 9. PR Review Regression Suite (all 10 verified fixes)
                    // 9a. [Fix 1] Dirty SpriteSliceEditor survives quit-prompt preemption, CancelQuit clears stale queues, Save & Quit writes pack.json
                    quitApp._quitRequested = false;
                    quitApp._uiWorkspace.Doc.IsDirty = false;
                    string sliceProjDir = Path.Combine(tempDir, "slice_quit_proj");
                    string sliceImgPath = Path.Combine(sliceProjDir, "raw_assets", "ui", "btn.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(sliceImgPath)!);
                    File.WriteAllBytes(sliceImgPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
                    quitApp._spriteSliceEditor.Open(sliceImgPath, sliceProjDir, quitApp._console);
                    quitApp._spriteSliceEditor.SetEditsForTest(new Vec4(10f, 12f, 14f, 16f), new Vec2(0.25f, 0.75f), hasCustomPivot: true, hasPreview: true);
                    if (!quitApp._spriteSliceEditor.IsOpen || !quitApp._spriteSliceEditor.HasUnsavedChanges || !quitApp.HasAnyUnsavedChanges())
                    {
                        throw new InvalidOperationException("Dirty SpriteSliceEditor did not report HasUnsavedChanges.");
                    }

                    // Closing dirty SpriteSliceEditor must prompt instead of silently discarding
                    if (quitApp._spriteSliceEditor.RequestClose() || !quitApp._spriteSliceEditor.IsConfirmClosePending || !quitApp._spriteSliceEditor.IsOpen || !quitApp._spriteSliceEditor.HasUnsavedChanges)
                    {
                        throw new InvalidOperationException("Dirty SpriteSliceEditor.RequestClose silently closed instead of prompting.");
                    }

                    quitApp._spriteSliceEditor.CancelCloseConfirm();
                    if (quitApp._spriteSliceEditor.IsConfirmClosePending || !quitApp._spriteSliceEditor.OpenRequested || !quitApp._spriteSliceEditor.HasUnsavedChanges)
                    {
                        throw new InvalidOperationException("SpriteSliceEditor.CancelCloseConfirm did not restore dirty editor state.");
                    }

                    // RequestQuit suspends SpriteSliceEditor modal without clearing IsOpen/HasUnsavedChanges
                    quitApp._pendingSaveAsQueue.Enqueue(new PendingSaveAsEntry("vfx"));
                    quitApp._saveAsSceneSlot = quitApp._levelWorkspace.Scenes[0];
                    quitApp.RequestQuit();
                    List<string> sliceQuitLabels = quitApp.GetUnsavedDocumentLabels();
                    if (!quitApp._confirmQuitModal ||
                        !quitApp._spriteSliceEditor.IsSuspendedForExternalModal ||
                        !quitApp._spriteSliceEditor.HasUnsavedChanges ||
                        sliceQuitLabels.Count != 1)
                    {
                        throw new InvalidOperationException($"SpriteSliceEditor lost unsaved state on RequestQuit: modal={quitApp._confirmQuitModal}, suspended={quitApp._spriteSliceEditor.IsSuspendedForExternalModal}, dirty={quitApp._spriteSliceEditor.HasUnsavedChanges}, labels={sliceQuitLabels.Count}.");
                    }

                    // CancelQuit clears stale _pendingSaveAsQueue & _saveAsSceneSlot and resumes SpriteSliceEditor
                    quitApp.CancelQuit();
                    if (quitApp._pendingSaveAsQueue.Count != 0 ||
                        quitApp._saveAsSceneSlot != null ||
                        quitApp._spriteSliceEditor.IsSuspendedForExternalModal ||
                        !quitApp._spriteSliceEditor.OpenRequested ||
                        !quitApp._spriteSliceEditor.HasUnsavedChanges)
                    {
                        throw new InvalidOperationException("CancelQuit did not clear stale SaveAs queue/slot or resume SpriteSliceEditor.");
                    }

                    // Save & Quit persists pack.json and records internal save suppression
                    quitApp.RequestQuit();
                    if (!quitApp.BeginSaveAllAndQuit(sliceProjDir) ||
                        !quitApp._quitRequested ||
                        quitApp._spriteSliceEditor.HasUnsavedChanges ||
                        !quitApp.IsSuppressedInternalSave(quitApp._spriteSliceEditor.PackJsonPath))
                    {
                        throw new InvalidOperationException("BeginSaveAllAndQuit failed to save dirty SpriteSliceEditor or suppress pack.json hot-reload.");
                    }

                    if (!SpriteSliceEditor.TryLoadSpriteMetaFromPackJson(
                            quitApp._spriteSliceEditor.PackJsonPath,
                            "btn.png",
                            out Vec4 savedSlice,
                            out Vec2 savedPivot,
                            out bool savedHasPivot) ||
                        MathF.Abs(savedSlice.X - 10f) > 0.01f ||
                        MathF.Abs(savedSlice.Y - 12f) > 0.01f ||
                        MathF.Abs(savedSlice.Z - 14f) > 0.01f ||
                        MathF.Abs(savedSlice.W - 16f) > 0.01f ||
                        !savedHasPivot ||
                        MathF.Abs(savedPivot.X - 0.25f) > 0.01f ||
                        MathF.Abs(savedPivot.Y - 0.75f) > 0.01f)
                    {
                        throw new InvalidOperationException($"SpriteSliceEditor Save & Quit pack.json mismatch: slice={savedSlice}, pivot={savedPivot}, hasPivot={savedHasPivot}.");
                    }

                    // !hasPreview blocks TrySaveCurrent while keeping dirty state intact
                    quitApp._spriteSliceEditor.SetEditsForTest(new Vec4(4f, 4f, 4f, 4f), new Vec2(0.5f, 0.5f), hasCustomPivot: false, hasPreview: false);
                    if (quitApp._spriteSliceEditor.TrySaveCurrent(quitApp._console) || !quitApp._spriteSliceEditor.HasUnsavedChanges)
                    {
                        throw new InvalidOperationException("SpriteSliceEditor allowed saving when preview was unavailable.");
                    }

                    quitApp._spriteSliceEditor.CloseDiscard();

                    // 9b. [Fix 2 & Fix 7] Shortcut text-input suppression & macOS Cmd primary modifier
                    if (!ShouldSuppressUndoRedoShortcuts(wantTextInput: true, uiWantsOsTextInput: false) ||
                        !ShouldSuppressUndoRedoShortcuts(wantTextInput: false, uiWantsOsTextInput: true) ||
                        ShouldSuppressUndoRedoShortcuts(wantTextInput: false, uiWantsOsTextInput: false) ||
                        !ShouldSuppressDeleteDuplicateShortcuts(wantTextInput: true, uiWantsOsTextInput: false, uiPreviewActive: false, viewportHovered: false) ||
                        !ShouldSuppressDeleteDuplicateShortcuts(wantTextInput: false, uiWantsOsTextInput: true, uiPreviewActive: false, viewportHovered: false) ||
                        !ShouldSuppressDeleteDuplicateShortcuts(wantTextInput: false, uiWantsOsTextInput: false, uiPreviewActive: true, viewportHovered: true) ||
                        ShouldSuppressDeleteDuplicateShortcuts(wantTextInput: false, uiWantsOsTextInput: false, uiPreviewActive: true, viewportHovered: false))
                    {
                        throw new InvalidOperationException("Global shortcut suppression helper failed text-input / UI preview assertions.");
                    }

                    if (IsPrimaryShortcutModifierDown(isMacOs: false, keyCtrl: false, keySuper: true) ||
                        !IsPrimaryShortcutModifierDown(isMacOs: false, keyCtrl: true, keySuper: false) ||
                        !IsPrimaryShortcutModifierDown(isMacOs: true, keyCtrl: false, keySuper: true) ||
                        !IsPrimaryShortcutModifierDown(isMacOs: true, keyCtrl: true, keySuper: false) ||
                        IsPrimaryShortcutModifierDown(isMacOs: true, keyCtrl: false, keySuper: false))
                    {
                        throw new InvalidOperationException("IsPrimaryShortcutModifierDown failed Windows/Linux/macOS assertions.");
                    }

                    // 9c. [Fix 3] Canonical Save As defaults under assets/{scenes,vfx,looks,ui}/ & projectRoot-relative Save As resolution + duplicate scene check
                    string saveAsProj = Path.Combine(tempDir, "save_as_proj");
                    Directory.CreateDirectory(saveAsProj);
                    string defLevel = GetDefaultSaveAsPath(saveAsProj, "level_slot", "hero.blevel.json");
                    string defVfx = GetDefaultSaveAsPath(saveAsProj, "vfx", "spark.vfx.json");
                    string defLook = GetDefaultSaveAsPath(saveAsProj, "look", "noon.look.json");
                    string defUi = GetDefaultSaveAsPath(saveAsProj, "ui", "hud.ui.json");
                    if (!string.Equals(defLevel, Path.Combine(saveAsProj, "assets", "scenes", "hero.blevel.json"), StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(defVfx, Path.Combine(saveAsProj, "assets", "vfx", "spark.vfx.json"), StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(defLook, Path.Combine(saveAsProj, "assets", "looks", "noon.look.json"), StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(defUi, Path.Combine(saveAsProj, "assets", "ui", "hud.ui.json"), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Canonical Save As defaults mismatch: level='{defLevel}', vfx='{defVfx}', look='{defLook}', ui='{defUi}'.");
                    }

                    quitApp._levelWorkspace.ResetToSingleNewScene(withStarterContent: false);
                    quitApp.BeginSaveAsLevelScene(0, saveAsProj);
                    if (!quitApp._modalFilePath.StartsWith(Path.Combine(saveAsProj, "assets", "scenes"), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"BeginSaveAsLevelScene did not default under assets/scenes/: '{quitApp._modalFilePath}'.");
                    }

                    // Relative path must resolve against saveAsProj (not process CWD)
                    quitApp._modalFilePath = "assets/scenes/rel_saved.blevel.json";
                    quitApp._saveAsModal = false;
                    string expectedRelSaved = Path.GetFullPath(Path.Combine(saveAsProj, "assets", "scenes", "rel_saved.blevel.json"));
                    if (!quitApp.TryCommitSaveAs(saveAsProj, out err) ||
                        !File.Exists(expectedRelSaved) ||
                        !string.Equals(quitApp._levelWorkspace.Scenes[0].Doc.FilePath, expectedRelSaved, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Relative Save As failed to write inside projectRoot: err='{err}', expected='{expectedRelSaved}', actual='{quitApp._levelWorkspace.Scenes[0].Doc.FilePath}'.");
                    }

                    // Second open scene trying to Save As to the same relative path must fail duplicate collision check
                    int dupSceneIdx = quitApp._levelWorkspace.AddNewAdditiveScene("dup_test");
                    quitApp.BeginSaveAsLevelScene(dupSceneIdx, saveAsProj);
                    quitApp._modalFilePath = "assets/scenes/rel_saved.blevel.json";
                    quitApp._saveAsModal = false;
                    if (quitApp.TryCommitSaveAs(saveAsProj, out _))
                    {
                        throw new InvalidOperationException("Relative Save As bypassed duplicate open-scene collision validation.");
                    }

                    quitApp._saveAsSceneSlot = null;

                    // 9d. [Fix 4] Hot-reload path filtering ignores top-level bundles/ + build/ and bin/obj/.git/dist/node_modules/.vs, while allowing assets/ + raw_assets/
                    string parentNamedBundlesProj = Path.Combine(tempDir, "bundles", "nested_proj");
                    string parentNamedBuildProj = Path.Combine(tempDir, "build", "nested_proj");
                    if (!IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "bin", "Release", "net10.0", "App.deps.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "obj", "project.assets.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, ".git", "hooks.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "dist", "manifest.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "node_modules", "pkg", "package.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, ".vs", "settings.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "bundles", "common.bpack"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "bundles", "meta.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "bundles", "sub", "data.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "build", "verify", "out.json"), saveAsProj) ||
                        !IsIgnoredHotReloadPath("bundles/common.bpack", saveAsProj) ||
                        !IsIgnoredHotReloadPath("./bundles/meta.json", string.Empty) ||
                        !IsIgnoredHotReloadPath("bundles/common.bpack", "rel_proj") ||
                        !IsIgnoredHotReloadPath("rel_proj/bundles/common.bpack", "rel_proj") ||
                        !IsIgnoredHotReloadPath("build/out.json", "rel_proj") ||
                        !IsIgnoredHotReloadPath("bundles\\common.bpack", saveAsProj) ||
                        !IsIgnoredHotReloadPath("BUNDLES/common.bpack", saveAsProj) ||
                        !IsIgnoredHotReloadPath("Build/out.json", saveAsProj) ||
                        !IsIgnoredHotReloadPath("assets/../bundles/meta.json", saveAsProj) ||
                        !IsIgnoredHotReloadPath("assets/../bundles/meta.json", "rel_proj") ||
                        IsIgnoredHotReloadPath("other_proj/bundles/common.bpack", "rel_proj") ||
                        IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "bundles_foo", "data.json"), saveAsProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "build_cache", "data.json"), saveAsProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "assets", "scenes", "main.blevel.json"), saveAsProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "raw_assets", "core", "pack.json"), saveAsProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "assets", "bundles", "custom.blevel.json"), saveAsProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "raw_assets", "bundles", "pack.json"), saveAsProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(saveAsProj, "assets", "scenes", "build", "room.blevel.json"), saveAsProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(parentNamedBundlesProj, "assets", "scenes", "main.blevel.json"), parentNamedBundlesProj) ||
                        IsIgnoredHotReloadPath(Path.Combine(parentNamedBuildProj, "assets", "scenes", "main.blevel.json"), parentNamedBuildProj))
                    {
                        throw new InvalidOperationException("IsIgnoredHotReloadPath failed directory exclusion checks.");
                    }

                    // 9e. [Fix 5] EditorPlayPlan.CreateBuildStartInfo passes --disable-build-servers and -nr:false
                    var buildPlan = new EditorPlayPlan(
                        EditorPlayPlanKind.BuildAndRunCsproj,
                        Path.Combine(saveAsProj, "Game.csproj"),
                        saveAsProj,
                        "Game",
                        launchWindowed: true,
                        fallbackNote: string.Empty,
                        error: string.Empty);
                    ProcessStartInfo buildPsi = buildPlan.CreateBuildStartInfo();
                    if (!buildPsi.ArgumentList.Contains("--disable-build-servers") ||
                        !buildPsi.ArgumentList.Contains("-nr:false"))
                    {
                        throw new InvalidOperationException("EditorPlayPlan.CreateBuildStartInfo is missing --disable-build-servers or -nr:false.");
                    }

                    // 9f. [Fix 6] EditorUi.TooltipHoveredFlags includes AllowWhenDisabled
                    if ((EditorUi.TooltipHoveredFlags & ImGuiHoveredFlags.AllowWhenDisabled) == 0 ||
                        (EditorUi.TooltipHoveredFlags & ImGuiHoveredFlags.DelayShort) == 0)
                    {
                        throw new InvalidOperationException("EditorUi.TooltipHoveredFlags must include DelayShort | AllowWhenDisabled.");
                    }

                    // 9g. [Fix 7] Clipboard native buffer lifecycle (UTF-8 round-trip + 0 native leaks on shutdown)
                    long clipBytesBefore = NativeMemoryTracker.LiveBytes;
                    byte* clipPtr1 = ImGuiSdl3Input.StoreClipboardUtf8("assets/scenes/arena.blevel.json");
                    string? clipRead1 = Marshal.PtrToStringUTF8((nint)clipPtr1);
                    byte* clipPtr2 = ImGuiSdl3Input.StoreClipboardUtf8("日本語/path/clip.json");
                    string? clipRead2 = Marshal.PtrToStringUTF8((nint)clipPtr2);
                    ImGuiSdl3Input.Shutdown();
                    long clipBytesAfter = NativeMemoryTracker.LiveBytes;
                    if (clipRead1 != "assets/scenes/arena.blevel.json" ||
                        clipRead2 != "日本語/path/clip.json" ||
                        clipBytesAfter != clipBytesBefore)
                    {
                        throw new InvalidOperationException($"Clipboard native buffer test failed: read1='{clipRead1}', read2='{clipRead2}', leak={clipBytesAfter - clipBytesBefore}.");
                    }

                    // 9h. [Fix 8] Guarded destructive UI actions (New VFX/Look/Level/UI, UnloadScene, OpenDocument)
                    quitApp._vfxWorkspace.VfxDoc.NewDefault();
                    quitApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 123f;
                    quitApp._vfxWorkspace.VfxDoc.IsDirty = true;
                    if (quitApp.RequestGuardedAction(PendingDestructiveActionKind.NewVfx, ref world, ref alloc, saveAsProj) ||
                        !quitApp._confirmActionModal ||
                        MathF.Abs(quitApp._vfxWorkspace.VfxDoc.Preset.EmitRate - 123f) > 0.01f)
                    {
                        throw new InvalidOperationException("Guarded NewVfx did not pause on dirty VFX document.");
                    }

                    quitApp.CancelPendingAction();
                    if (quitApp._confirmActionModal || MathF.Abs(quitApp._vfxWorkspace.VfxDoc.Preset.EmitRate - 123f) > 0.01f)
                    {
                        throw new InvalidOperationException("CancelPendingAction did not cancel without discarding dirty VFX.");
                    }

                    // Save & Continue on unpathed dirty VFX -> Save As -> executes NewVfx on commit
                    quitApp.RequestGuardedAction(PendingDestructiveActionKind.NewVfx, ref world, ref alloc, saveAsProj);
                    if (!quitApp.BeginSaveAndContinuePendingAction(ref world, ref alloc, saveAsProj) ||
                        !quitApp._saveAsModal ||
                        quitApp._saveAsTarget != "vfx" ||
                        !quitApp._executePendingActionAfterSave)
                    {
                        throw new InvalidOperationException("BeginSaveAndContinuePendingAction did not queue Save As for unpathed VFX.");
                    }

                    quitApp._modalFilePath = "assets/vfx/guarded_saved.vfx.json";
                    quitApp._saveAsModal = false;
                    if (!quitApp.TryCommitSaveAs(saveAsProj, ref world, ref alloc, out err) ||
                        !File.Exists(Path.Combine(saveAsProj, "assets", "vfx", "guarded_saved.vfx.json")) ||
                        quitApp._vfxWorkspace.VfxDoc.IsDirty ||
                        quitApp._vfxWorkspace.VfxDoc.FilePath != null)
                    {
                        throw new InvalidOperationException($"Guarded Save & Continue for unpathed NewVfx failed: {err}");
                    }

                    // Guarded UnloadScene on dirty scene -> Discard & Continue unloads additive scene
                    LevelSceneSlot dirtyAdditive = quitApp._levelWorkspace.Scenes[1];
                    dirtyAdditive.Doc.Name = "dirty_additive";
                    dirtyAdditive.Doc.IsDirty = true;
                    if (quitApp.RequestGuardedAction(PendingDestructiveActionKind.UnloadScene, ref world, ref alloc, saveAsProj, sceneSlot: dirtyAdditive) ||
                        !quitApp._confirmActionModal ||
                        quitApp._levelWorkspace.Scenes.Count != 2)
                    {
                        throw new InvalidOperationException("Guarded UnloadScene did not prompt on dirty scene.");
                    }

                    quitApp.DiscardAndContinuePendingAction(ref world, ref alloc, saveAsProj);
                    if (quitApp._confirmActionModal || quitApp._levelWorkspace.Scenes.Count != 1)
                    {
                        throw new InvalidOperationException("DiscardAndContinuePendingAction did not unload dirty scene.");
                    }

                    // Guarded OpenDocument on dirty pathed Level -> Save & Continue saves dirty level then opens target
                    quitApp._levelWorkspace.Scenes[0].Doc.Name = "before_open_guard";
                    quitApp._levelWorkspace.Scenes[0].Doc.IsDirty = true;
                    string secondLevelFile = Path.Combine(saveAsProj, "assets", "scenes", "target_open.blevel.json");
                    var targetLevelDoc = new LevelDocument();
                    targetLevelDoc.NewEmpty("target_open_loaded");
                    if (!targetLevelDoc.SaveAs(secondLevelFile, out err))
                    {
                        throw new InvalidOperationException($"Failed to create target open level fixture: {err}");
                    }

                    if (quitApp.RequestGuardedAction(PendingDestructiveActionKind.OpenDocument, ref world, ref alloc, saveAsProj, targetPath: secondLevelFile) ||
                        !quitApp._confirmActionModal ||
                        quitApp._levelWorkspace.Scenes[0].Doc.Name != "before_open_guard")
                    {
                        throw new InvalidOperationException("Guarded OpenDocument did not prompt on dirty level.");
                    }

                    if (!quitApp.BeginSaveAndContinuePendingAction(ref world, ref alloc, saveAsProj) ||
                        quitApp._levelWorkspace.Scenes[0].Doc.Name != "target_open_loaded" ||
                        quitApp._levelWorkspace.Scenes[0].Doc.IsDirty)
                    {
                        throw new InvalidOperationException("Guarded OpenDocument Save & Continue did not save then open target level.");
                    }

                    // Verify previous dirty level was actually persisted to disk before opening target
                    var checkSavedPrev = new LevelDocument();
                    if (!checkSavedPrev.TryLoadFromFile(expectedRelSaved, out err) || checkSavedPrev.Name != "before_open_guard")
                    {
                        throw new InvalidOperationException($"Guarded OpenDocument Save & Continue did not persist previous dirty level: err='{err}', name='{checkSavedPrev.Name}'.");
                    }

                    // 9i. [Fix 9] ImGuiFieldHelpers.AppendId prevents trailing '#' from forming '###'
                    string idBc = ImGuiFieldHelpers.AppendId("C#", "##BcRoot");
                    string idUi = ImGuiFieldHelpers.AppendId("Slot#", "##unode");
                    string idObj = ImGuiFieldHelpers.AppendId("Obj#", "###obj");
                    string idDouble = ImGuiFieldHelpers.AppendId("A##B#", "##id");
                    string idNormal = ImGuiFieldHelpers.AppendId("Normal", "##id");
                    if (idBc != "C# ##BcRoot" || idBc.Contains("###", StringComparison.Ordinal) ||
                        idUi != "Slot# ##unode" || idUi.Contains("###", StringComparison.Ordinal) ||
                        idObj != "Obj# ###obj" ||
                        idDouble != "A# #B# ##id" || idDouble.Contains("###", StringComparison.Ordinal) ||
                        idNormal != "Normal##id")
                    {
                        throw new InvalidOperationException($"ImGuiFieldHelpers.AppendId mismatch: bc='{idBc}', ui='{idUi}', obj='{idObj}', dbl='{idDouble}', norm='{idNormal}'.");
                    }

                    // 9j. [Fix 10] Compact-file LinearArena sizing loads 1,500-object .blevel.json and 1,000-node .ui.json without OOM
                    var compactLevelSb = new StringBuilder(8192);
                    compactLevelSb.Append("{\"schemaVersion\":1,\"name\":\"compact_1500\",\"objects\":[");
                    for (int ci = 0; ci < 1500; ci++)
                    {
                        if (ci > 0)
                        {
                            compactLevelSb.Append(',');
                        }

                        compactLevelSb.Append("{}");
                    }

                    compactLevelSb.Append("]}");
                    byte[] compactLevelBytes = Encoding.UTF8.GetBytes(compactLevelSb.ToString());
                    var compactLevelDoc = new LevelDocument();
                    if (!compactLevelDoc.TryLoadFromBytes(compactLevelBytes, out err) || compactLevelDoc.Objects.Count != 1500)
                    {
                        throw new InvalidOperationException($"Compact 1,500-object LevelDocument load failed: err='{err}', count={compactLevelDoc.Objects.Count}.");
                    }

                    var compactUiSb = new StringBuilder(8192);
                    compactUiSb.Append("{\"schemaVersion\":1,\"name\":\"compact_1000\",\"nodes\":[");
                    for (int ci = 0; ci < 1000; ci++)
                    {
                        if (ci > 0)
                        {
                            compactUiSb.Append(',');
                        }

                        compactUiSb.Append("{}");
                    }

                    compactUiSb.Append("]}");
                    byte[] compactUiBytes = Encoding.UTF8.GetBytes(compactUiSb.ToString());
                    var compactUiDoc = new UiDocument();
                    if (!compactUiDoc.TryLoadFromBytes(compactUiBytes, out err) || compactUiDoc.Nodes.Count != 1000)
                    {
                        throw new InvalidOperationException($"Compact 1,000-node UiDocument load failed: err='{err}', count={compactUiDoc.Nodes.Count}.");
                    }

                    // 9k. Smart Packing: stale detection, RefreshStaleStatus summaries, and pending-play-after-pack transitions
                    DateTime baseUtc = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

                    // (a) No raw_assets/ and empty scaffolded raw_assets/ return 0 stale with empty error
                    List<EditorPackJob> noRawStale = EditorPackController.ResolveStalePackJobs(missingRawProj, out bool noRawExists, out _, out string noRawStaleErr);
                    if (noRawExists || noRawStale.Count != 0 || !string.IsNullOrEmpty(noRawStaleErr))
                    {
                        throw new InvalidOperationException($"ResolveStalePackJobs missing raw_assets mismatch (exists={noRawExists}, count={noRawStale.Count}, err='{noRawStaleErr}').");
                    }

                    List<EditorPackJob> emptyRawStale = EditorPackController.ResolveStalePackJobs(emptyRawProj, out bool emptyRawExists, out _, out string emptyRawStaleErr);
                    if (!emptyRawExists || emptyRawStale.Count != 0 || !string.IsNullOrEmpty(emptyRawStaleErr))
                    {
                        throw new InvalidOperationException($"ResolveStalePackJobs empty raw_assets mismatch (exists={emptyRawExists}, count={emptyRawStale.Count}, err='{emptyRawStaleErr}').");
                    }

                    // (b) & (c) Multi-bundle stale checks: missing, 0-byte, up-to-date, pack.json touch, and file deletion (dir mtime)
                    string smartProj = Path.Combine(tempDir, "smart_pack_proj");
                    string smartCommonDir = Path.Combine(smartProj, "raw_assets", "common");
                    string smartLevelDir = Path.Combine(smartProj, "raw_assets", "level1");
                    string smartBundlesDir = Path.Combine(smartProj, "bundles");
                    string smartLegacyBundlesDir = Path.Combine(smartProj, "assets", "bundles");
                    Directory.CreateDirectory(smartCommonDir);
                    Directory.CreateDirectory(smartLevelDir);
                    Directory.CreateDirectory(smartBundlesDir);
                    Directory.CreateDirectory(smartLegacyBundlesDir);

                    string smartCommonPackJson = Path.Combine(smartCommonDir, "pack.json");
                    string smartCommonPng = Path.Combine(smartCommonDir, "panel.png");
                    string smartLevelPngA = Path.Combine(smartLevelDir, "prop_a.png");
                    string smartLevelPngB = Path.Combine(smartLevelDir, "prop_b.png");
                    File.WriteAllText(smartCommonPackJson, "{}\n");
                    File.WriteAllBytes(smartCommonPng, new byte[] { 137, 80, 78, 71 });
                    File.WriteAllBytes(smartLevelPngA, new byte[] { 137, 80, 78, 71 });
                    File.WriteAllBytes(smartLevelPngB, new byte[] { 137, 80, 78, 71 });

                    File.SetLastWriteTimeUtc(smartCommonPackJson, baseUtc);
                    File.SetLastWriteTimeUtc(smartCommonPng, baseUtc);
                    File.SetLastWriteTimeUtc(smartLevelPngA, baseUtc);
                    File.SetLastWriteTimeUtc(smartLevelPngB, baseUtc);
                    Directory.SetLastWriteTimeUtc(smartCommonDir, baseUtc);
                    Directory.SetLastWriteTimeUtc(smartLevelDir, baseUtc);

                    // Legacy assets/bundles/common.bpack does NOT satisfy top-level bundles/common.bpack stale check
                    string legacyCommonBpack = Path.Combine(smartLegacyBundlesDir, "common.bpack");
                    File.WriteAllBytes(legacyCommonBpack, new byte[] { 1, 2, 3, 4 });
                    File.SetLastWriteTimeUtc(legacyCommonBpack, baseUtc.AddSeconds(30));

                    // Missing top-level bundles/*.bpack -> both bundles stale (even with fresh legacy assets/bundles/common.bpack)
                    List<EditorPackJob> missingBpackStale = EditorPackController.ResolveStalePackJobs(smartProj, out bool smartHasRaw, out _, out string smartErr);
                    if (!smartHasRaw || !string.IsNullOrEmpty(smartErr) || missingBpackStale.Count != 2)
                    {
                        throw new InvalidOperationException($"Missing .bpack stale check expected 2, got count={missingBpackStale.Count}, err='{smartErr}'.");
                    }

                    // 0-byte .bpack -> still stale even with newer timestamp
                    string commonBpack = Path.Combine(smartBundlesDir, "common.bpack");
                    string levelBpack = Path.Combine(smartBundlesDir, "level1.bpack");
                    File.WriteAllBytes(commonBpack, Array.Empty<byte>());
                    File.WriteAllBytes(levelBpack, new byte[] { 1, 2, 3, 4 });
                    File.SetLastWriteTimeUtc(commonBpack, baseUtc.AddSeconds(30));
                    File.SetLastWriteTimeUtc(levelBpack, baseUtc.AddSeconds(30));
                    List<EditorPackJob> zeroByteStale = EditorPackController.ResolveStalePackJobs(smartProj, out _, out _, out smartErr);
                    if (!string.IsNullOrEmpty(smartErr) || zeroByteStale.Count != 1 || zeroByteStale[0].BundleName != "common")
                    {
                        throw new InvalidOperationException($"0-byte .bpack stale check expected only 'common', got count={zeroByteStale.Count}.");
                    }

                    // Both non-empty .bpack newer than all inputs -> 0 stale
                    File.WriteAllBytes(commonBpack, new byte[] { 1, 2, 3, 4 });
                    File.SetLastWriteTimeUtc(commonBpack, baseUtc.AddSeconds(30));
                    File.SetLastWriteTimeUtc(levelBpack, baseUtc.AddSeconds(30));
                    List<EditorPackJob> freshStale = EditorPackController.ResolveStalePackJobs(smartProj, out _, out _, out smartErr);
                    if (!string.IsNullOrEmpty(smartErr) || freshStale.Count != 0)
                    {
                        throw new InvalidOperationException($"Up-to-date .bpack check expected 0 stale, got {freshStale.Count}.");
                    }

                    // Touching raw_assets/common/pack.json newer than common.bpack -> ONLY common stale
                    File.SetLastWriteTimeUtc(smartCommonPackJson, baseUtc.AddSeconds(60));
                    List<EditorPackJob> commonOnlyStale = EditorPackController.ResolveStalePackJobs(smartProj, out _, out _, out smartErr);
                    if (!string.IsNullOrEmpty(smartErr) || commonOnlyStale.Count != 1 || commonOnlyStale[0].BundleName != "common")
                    {
                        throw new InvalidOperationException($"pack.json touch expected only 'common' stale, got count={commonOnlyStale.Count}.");
                    }

                    // Bring common up-to-date, then delete a file inside raw_assets/level1/ (dir mtime newer than level1.bpack) -> ONLY level1 stale
                    File.SetLastWriteTimeUtc(commonBpack, baseUtc.AddSeconds(90));
                    File.Delete(smartLevelPngB);
                    Directory.SetLastWriteTimeUtc(smartLevelDir, baseUtc.AddSeconds(120));
                    List<EditorPackJob> deletedFileStale = EditorPackController.ResolveStalePackJobs(smartProj, out _, out _, out smartErr);
                    if (!string.IsNullOrEmpty(smartErr) || deletedFileStale.Count != 1 || deletedFileStale[0].BundleName != "level1")
                    {
                        throw new InvalidOperationException($"File deletion dir-mtime check expected only 'level1' stale, got count={deletedFileStale.Count}.");
                    }

                    // (d) RefreshStaleStatus updates StaleBundleCount, HasStaleBundles, StaleBundlesSummary (incl. >3 cap)
                    quitApp._packController.RefreshStaleStatus(smartProj);
                    if (!quitApp._packController.HasStaleBundles ||
                        quitApp._packController.StaleBundleCount != 1 ||
                        quitApp._packController.StaleBundlesSummary != "level1")
                    {
                        throw new InvalidOperationException($"RefreshStaleStatus single-stale mismatch: count={quitApp._packController.StaleBundleCount}, summary='{quitApp._packController.StaleBundlesSummary}'.");
                    }

                    File.SetLastWriteTimeUtc(levelBpack, baseUtc.AddSeconds(150));
                    quitApp._packController.RefreshStaleStatus(smartProj);
                    if (quitApp._packController.HasStaleBundles ||
                        quitApp._packController.StaleBundleCount != 0 ||
                        quitApp._packController.StaleBundlesSummary.Length != 0)
                    {
                        throw new InvalidOperationException($"RefreshStaleStatus clean mismatch: count={quitApp._packController.StaleBundleCount}, summary='{quitApp._packController.StaleBundlesSummary}'.");
                    }

                    string manyBundlesProj = Path.Combine(tempDir, "smart_pack_many");
                    for (int mb = 1; mb <= 5; mb++)
                    {
                        string mbDir = Path.Combine(manyBundlesProj, "raw_assets", $"b{mb}");
                        Directory.CreateDirectory(mbDir);
                        File.WriteAllBytes(Path.Combine(mbDir, "a.png"), new byte[] { 137, 80, 78, 71 });
                    }

                    quitApp._packController.RefreshStaleStatus(manyBundlesProj);
                    if (!quitApp._packController.HasStaleBundles ||
                        quitApp._packController.StaleBundleCount != 5 ||
                        quitApp._packController.StaleBundlesSummary != "b1, b2, b3 (+2 more)")
                    {
                        throw new InvalidOperationException($"RefreshStaleStatus summary cap mismatch: count={quitApp._packController.StaleBundleCount}, summary='{quitApp._packController.StaleBundlesSummary}'.");
                    }

                    // (d2) StartPackStale on an up-to-date project syncs cached stale status back to clean (0 stale)
                    bool startedCleanStale = quitApp._packController.StartPackStale(smartProj, quitApp._console, out int syncedStaleCount, out string syncedStaleErr);
                    if (startedCleanStale ||
                        syncedStaleCount != 0 ||
                        !string.IsNullOrEmpty(syncedStaleErr) ||
                        quitApp._packController.HasStaleBundles ||
                        quitApp._packController.StaleBundleCount != 0 ||
                        quitApp._packController.StaleBundlesSummary.Length != 0)
                    {
                        throw new InvalidOperationException($"StartPackStale stale-cache sync mismatch (started={startedCleanStale}, count={syncedStaleCount}, err='{syncedStaleErr}', cached={quitApp._packController.StaleBundleCount}).");
                    }

                    // (d3) Single-bundle root mode (raw_assets/pack.json) & ignored loose files / ignored subdirs do not trigger false stale positives
                    string rootSmartProj = Path.Combine(tempDir, "smart_pack_root_mode");
                    string rootSmartRawDir = Path.Combine(rootSmartProj, "raw_assets");
                    string rootSmartBundlesDir = Path.Combine(rootSmartProj, "bundles");
                    Directory.CreateDirectory(rootSmartRawDir);
                    Directory.CreateDirectory(rootSmartBundlesDir);
                    string rootSmartPackJson = Path.Combine(rootSmartRawDir, "pack.json");
                    string rootSmartBpack = Path.Combine(rootSmartBundlesDir, "common.bpack");
                    File.WriteAllText(rootSmartPackJson, "{}\n");
                    File.SetLastWriteTimeUtc(rootSmartPackJson, baseUtc);
                    Directory.SetLastWriteTimeUtc(rootSmartRawDir, baseUtc);

                    List<EditorPackJob> rootMissingStale = EditorPackController.ResolveStalePackJobs(rootSmartProj, out bool rootHasRaw, out _, out string rootStaleErr);
                    if (!rootHasRaw || !string.IsNullOrEmpty(rootStaleErr) || rootMissingStale.Count != 1 || rootMissingStale[0].BundleName != "common")
                    {
                        throw new InvalidOperationException($"Single-bundle root missing .bpack stale check failed (hasRaw={rootHasRaw}, count={rootMissingStale.Count}, err='{rootStaleErr}').");
                    }

                    File.WriteAllBytes(rootSmartBpack, new byte[] { 1, 2, 3, 4 });
                    File.SetLastWriteTimeUtc(rootSmartBpack, baseUtc.AddSeconds(30));
                    List<EditorPackJob> rootFreshStale = EditorPackController.ResolveStalePackJobs(rootSmartProj, out _, out _, out rootStaleErr);
                    if (!string.IsNullOrEmpty(rootStaleErr) || rootFreshStale.Count != 0)
                    {
                        throw new InvalidOperationException($"Single-bundle root up-to-date check expected 0 stale, got {rootFreshStale.Count}.");
                    }

                    File.SetLastWriteTimeUtc(rootSmartPackJson, baseUtc.AddSeconds(60));
                    List<EditorPackJob> rootTouchedStale = EditorPackController.ResolveStalePackJobs(rootSmartProj, out _, out _, out rootStaleErr);
                    if (!string.IsNullOrEmpty(rootStaleErr) || rootTouchedStale.Count != 1 || rootTouchedStale[0].BundleName != "common")
                    {
                        throw new InvalidOperationException($"Single-bundle root touch check expected 1 stale ('common'), got {rootTouchedStale.Count}.");
                    }

                    // Ignored loose files (.DS_Store, Thumbs.db) and ignored subdir (.git/HEAD) newer than .bpack must NOT cause false stale positives
                    string ignoredDsStore = Path.Combine(smartCommonDir, ".DS_Store");
                    string ignoredThumbs = Path.Combine(smartCommonDir, "Thumbs.db");
                    string ignoredGitDir = Path.Combine(smartCommonDir, ".git");
                    string ignoredGitHead = Path.Combine(ignoredGitDir, "HEAD");
                    Directory.CreateDirectory(ignoredGitDir);
                    File.WriteAllBytes(ignoredDsStore, new byte[] { 1, 2 });
                    File.WriteAllBytes(ignoredThumbs, new byte[] { 3, 4 });
                    File.WriteAllText(ignoredGitHead, "ref: refs/heads/main\n");
                    File.SetLastWriteTimeUtc(ignoredDsStore, baseUtc.AddSeconds(200));
                    File.SetLastWriteTimeUtc(ignoredThumbs, baseUtc.AddSeconds(200));
                    File.SetLastWriteTimeUtc(ignoredGitHead, baseUtc.AddSeconds(200));
                    Directory.SetLastWriteTimeUtc(ignoredGitDir, baseUtc.AddSeconds(200));
                    // Pin parent dir mtime <= .bpack (commonBpack is at baseUtc + 90s)
                    Directory.SetLastWriteTimeUtc(smartCommonDir, baseUtc);

                    List<EditorPackJob> ignoredFilesStale = EditorPackController.ResolveStalePackJobs(smartProj, out _, out _, out smartErr);
                    if (!string.IsNullOrEmpty(smartErr) || ignoredFilesStale.Count != 0)
                    {
                        throw new InvalidOperationException($"Ignored loose files / .git subdir falsely marked bundle stale (count={ignoredFilesStale.Count}, err='{smartErr}').");
                    }

                    // (d4) ResolveBringPackerTool: prefers sibling BringPacker[.exe] over csproj, falls back to csproj, errors when neither exists
                    string toolTestRoot = Path.Combine(tempDir, "resolve_packer_tool");
                    string fakeEngineRoot = Path.Combine(toolTestRoot, "engine");
                    string fakeProjDir = Path.Combine(fakeEngineRoot, "games", "mygame");
                    string fakeBaseWithSibling = Path.Combine(toolTestRoot, "editor_bin_with_sibling");
                    string fakeBaseEmpty = Path.Combine(toolTestRoot, "editor_bin_empty");
                    string isolatedProjDir = Path.Combine(toolTestRoot, "isolated_proj");
                    string fakePackerCsproj = Path.Combine(fakeEngineRoot, "tools", "BringPacker", "BringPacker.csproj");
                    string siblingPackerName = OperatingSystem.IsWindows() ? "BringPacker.exe" : "BringPacker";
                    string fakeSiblingExe = Path.Combine(fakeBaseWithSibling, siblingPackerName);
                    Directory.CreateDirectory(fakeProjDir);
                    Directory.CreateDirectory(fakeBaseWithSibling);
                    Directory.CreateDirectory(fakeBaseEmpty);
                    Directory.CreateDirectory(isolatedProjDir);
                    Directory.CreateDirectory(Path.GetDirectoryName(fakePackerCsproj)!);
                    File.WriteAllText(fakePackerCsproj, "<Project />\n");
                    File.WriteAllBytes(fakeSiblingExe, new byte[] { 0x4D, 0x5A });

                    if (!EditorPackController.ResolveBringPackerTool(fakeProjDir, fakeBaseWithSibling, out string resolvedSibling, out bool siblingIsCsproj, out string siblingErr) ||
                        siblingIsCsproj ||
                        !string.Equals(resolvedSibling, fakeSiblingExe, StringComparison.OrdinalIgnoreCase) ||
                        !string.IsNullOrEmpty(siblingErr))
                    {
                        throw new InvalidOperationException($"ResolveBringPackerTool did not prefer sibling executable (path='{resolvedSibling}', isCsproj={siblingIsCsproj}, err='{siblingErr}').");
                    }

                    if (!EditorPackController.ResolveBringPackerTool(fakeProjDir, fakeBaseEmpty, out string resolvedCsproj, out bool fallbackIsCsproj, out string fallbackErr) ||
                        !fallbackIsCsproj ||
                        !string.Equals(Path.GetFullPath(resolvedCsproj), Path.GetFullPath(fakePackerCsproj), StringComparison.OrdinalIgnoreCase) ||
                        !string.IsNullOrEmpty(fallbackErr))
                    {
                        throw new InvalidOperationException($"ResolveBringPackerTool did not fall back to BringPacker.csproj (path='{resolvedCsproj}', isCsproj={fallbackIsCsproj}, err='{fallbackErr}').");
                    }

                    if (EditorPackController.ResolveBringPackerTool(isolatedProjDir, fakeBaseEmpty, out _, out _, out string missingToolErr) ||
                        string.IsNullOrEmpty(missingToolErr))
                    {
                        throw new InvalidOperationException($"ResolveBringPackerTool expected failure with error when neither sibling nor csproj exists (err='{missingToolErr}').");
                    }

                    // (f) Pending-play-after-pack state machine on EditorApp
                    quitApp._autoPackStaleOnPlay = true;
                    quitApp._pendingPlayAfterPack = false;

                    // Clean project (no raw_assets) -> PreparePlayLaunch returns true immediately
                    if (!quitApp.PreparePlayLaunch(missingRawProj) || quitApp._pendingPlayAfterPack)
                    {
                        throw new InvalidOperationException("PreparePlayLaunch did not launch immediately for project without raw_assets.");
                    }

                    // Up-to-date project -> PreparePlayLaunch returns true immediately
                    if (!quitApp.PreparePlayLaunch(smartProj) || quitApp._pendingPlayAfterPack)
                    {
                        throw new InvalidOperationException("PreparePlayLaunch did not launch immediately for up-to-date bundles.");
                    }

                    // Auto-pack disabled -> launches immediately even with stale bundles
                    quitApp._autoPackStaleOnPlay = false;
                    if (!quitApp.PreparePlayLaunch(manyBundlesProj) || quitApp._pendingPlayAfterPack)
                    {
                        throw new InvalidOperationException("PreparePlayLaunch did not bypass stale check when Auto-Pack is disabled.");
                    }

                    quitApp._autoPackStaleOnPlay = true;

                    // Active pack succeeds -> PreparePlayLaunch queues _pendingPlayAfterPack and Poll triggers launch
                    string pendingTestDir = Path.Combine(tempDir, "pending_play_stage");
                    string pendingRawDir = Path.Combine(pendingTestDir, "raw_assets", "common");
                    string pendingBundlesDir = Path.Combine(pendingTestDir, "bundles");
                    Directory.CreateDirectory(pendingRawDir);
                    Directory.CreateDirectory(pendingBundlesDir);
                    string pendingBpackPath = Path.Combine(pendingBundlesDir, "common.bpack");
                    var pendingJob = new EditorPackJob("common", pendingRawDir, pendingBpackPath);

                    ProcessStartInfo pendingOkPsi = OperatingSystem.IsWindows()
                        ? CreateShellCommandStartInfo("cmd.exe", pendingBundlesDir, "/c", "echo OK_PLAY>common.bpack.tmp")
                        : CreateShellCommandStartInfo("/bin/sh", pendingBundlesDir, "-c", "printf 'OK_PLAY' > common.bpack.tmp");
                    using (var okGate = new ManualResetEventSlim(false))
                    {
                        try
                        {
                            if (!quitApp._packController.StartCustomStageForTest(pendingJob, pendingOkPsi, quitApp._console, okGate))
                            {
                                throw new InvalidOperationException("Failed to start pending-play success stage.");
                            }

                            if (quitApp.PreparePlayLaunch(pendingTestDir) || !quitApp._pendingPlayAfterPack)
                            {
                                throw new InvalidOperationException("PreparePlayLaunch did not defer launch while packing.");
                            }
                        }
                        finally
                        {
                            okGate.Set();
                        }

                        bool triggeredLaunchOnOk = false;
                        long pendingDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 15L);
                        while ((quitApp._packController.IsPacking || quitApp._pendingPlayAfterPack) && Stopwatch.GetTimestamp() < pendingDeadline)
                        {
                            quitApp.PollPackAndPendingPlay(pendingTestDir, out bool launchNow);
                            triggeredLaunchOnOk |= launchNow;
                            Thread.Sleep(15);
                        }

                        quitApp.PollPackAndPendingPlay(pendingTestDir, out bool launchNowFinalOk);
                        triggeredLaunchOnOk |= launchNowFinalOk;
                        if (!triggeredLaunchOnOk || quitApp._pendingPlayAfterPack)
                        {
                            throw new InvalidOperationException($"Pending play failed to launch after succeeding pack (triggered={triggeredLaunchOnOk}, pending={quitApp._pendingPlayAfterPack}).");
                        }
                    }

                    // Active pack fails -> PreparePlayLaunch queues _pendingPlayAfterPack and Poll aborts launch
                    ProcessStartInfo pendingFailPsi = OperatingSystem.IsWindows()
                        ? CreateShellCommandStartInfo("cmd.exe", pendingBundlesDir, "/c", "exit /b 1")
                        : CreateShellCommandStartInfo("/bin/sh", pendingBundlesDir, "-c", "exit 1");
                    using (var failGate = new ManualResetEventSlim(false))
                    {
                        try
                        {
                            if (!quitApp._packController.StartCustomStageForTest(pendingJob, pendingFailPsi, quitApp._console, failGate))
                            {
                                throw new InvalidOperationException("Failed to start pending-play fail stage.");
                            }

                            if (quitApp.PreparePlayLaunch(pendingTestDir) || !quitApp._pendingPlayAfterPack)
                            {
                                throw new InvalidOperationException("PreparePlayLaunch did not defer launch on failing pack test.");
                            }
                        }
                        finally
                        {
                            failGate.Set();
                        }

                        bool triggeredLaunchOnFail = false;
                        long pendingDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 15L);
                        while ((quitApp._packController.IsPacking || quitApp._pendingPlayAfterPack) && Stopwatch.GetTimestamp() < pendingDeadline)
                        {
                            quitApp.PollPackAndPendingPlay(pendingTestDir, out bool launchNow);
                            triggeredLaunchOnFail |= launchNow;
                            Thread.Sleep(15);
                        }

                        quitApp.PollPackAndPendingPlay(pendingTestDir, out bool launchNowFinalFail);
                        triggeredLaunchOnFail |= launchNowFinalFail;
                        if (triggeredLaunchOnFail || quitApp._pendingPlayAfterPack)
                        {
                            throw new InvalidOperationException($"Pending play erroneously launched after failed pack (triggered={triggeredLaunchOnFail}, pending={quitApp._pendingPlayAfterPack}).");
                        }
                    }

                    // StopPlay during pending pack -> cancels pack and clears _pendingPlayAfterPack without launching
                    ProcessStartInfo pendingCancelPsi = OperatingSystem.IsWindows()
                        ? CreateShellCommandStartInfo("cmd.exe", pendingBundlesDir, "/c", "ping -n 15 127.0.0.1 >nul")
                        : CreateShellCommandStartInfo("/bin/sh", pendingBundlesDir, "-c", "sleep 15");
                    if (!quitApp._packController.StartCustomStageForTest(pendingJob, pendingCancelPsi, quitApp._console))
                    {
                        throw new InvalidOperationException("Failed to start pending-play cancel stage.");
                    }

                    if (quitApp.PreparePlayLaunch(pendingTestDir) || !quitApp._pendingPlayAfterPack)
                    {
                        throw new InvalidOperationException("PreparePlayLaunch did not defer launch on cancel pack test.");
                    }

                    quitApp.StopPlay();
                    if (quitApp._pendingPlayAfterPack)
                    {
                        throw new InvalidOperationException("StopPlay did not immediately clear _pendingPlayAfterPack.");
                    }

                    bool triggeredLaunchOnCancel = false;
                    long cancelPendingDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 10L);
                    while (quitApp._packController.IsPacking && Stopwatch.GetTimestamp() < cancelPendingDeadline)
                    {
                        quitApp.PollPackAndPendingPlay(pendingTestDir, out bool launchNow);
                        triggeredLaunchOnCancel |= launchNow;
                        Thread.Sleep(15);
                    }

                    quitApp.PollPackAndPendingPlay(pendingTestDir, out bool launchNowFinalCancel);
                    triggeredLaunchOnCancel |= launchNowFinalCancel;
                    if (triggeredLaunchOnCancel || quitApp._packController.IsPacking || quitApp._pendingPlayAfterPack)
                    {
                        throw new InvalidOperationException($"StopPlay failed to abort pending pack cleanly (triggered={triggeredLaunchOnCancel}, packing={quitApp._packController.IsPacking}, pending={quitApp._pendingPlayAfterPack}).");
                    }
                }
                finally
                {
                    quitApp._levelWorkspace.Dispose(ref world, ref alloc);
                    quitApp._uiWorkspace.Dispose();
                    quitApp._stageAssets.UnloadProjectAssets(ref world);
                    quitApp._playController.Dispose();
                    quitApp._packController.Dispose();
                }

                // 10. Level Look Preset Picker, Open-in-Look-Dev Guard & Live Look Sync Self-Test
                RunLookPresetPickerSelfTest(tempDir, ref world, ref alloc, stageAssets);

                // 11. Wave 1: Canonical Asset Keys, pack.json/.bpack Parity Across All 3 Workspaces & Path-Safety Self-Test
                RunAssetKeyParitySelfTest(tempDir, ref world, ref alloc, stageAssets);

                // 12. Wave 2: Full "*" Hot-Reload, Late Watch Attachment, VFX/UI/Tilemap Live Sync & Thumbnail/Preview Invalidation
                RunHotReloadAndCacheInvalidationSelfTest(tempDir);

                // 13. Wave 3: Generalized Event-Driven Asset Pickers Across Level, VFX, and UI Inspectors
                RunGeneralizedAssetPickersSelfTest(tempDir);

                // 14. Wave 4: Lean 2D Viewport Ergonomics (2D/3D Ortho Toggle, XY Grid, Accurate Sprite/Rig2D Picking & Camera Frames)
                RunLevel2DViewportErgonomicsSelfTest(tempDir);

                // 15. Wave 5: Headless Launch-Project Verification Regression Tests (startup_scene, project-relative --open, missing startup_scene, missing --add-scene)
                RunLaunchProjectHeadlessVerificationSelfTest(tempDir);

                // 15b. Keyboard Numeric Input Regression Tests (ConfigDragClickToInputText, ImGuiSdl3Input key/text routing, EditorUi numeric widgets, SpriteSliceEditor)
                RunNumericKeyboardInputSelfTest(tempDir);

                // 15c. Integrated UiWorkspace Canvas Scaler & SliceScale Regression Tests (round-trip, Undo/Redo, ComputeVirtualCanvasSize + StepHeadlessLayout camera/viewport sync)
                RunUiCanvasScalerAndSliceScaleSelfTest(tempDir);

                // 15d. UI Shader Authoring, Browser Assignment & Real HTML-Imported main_menu.ui.json Self-Test
                RunUiShaderAndHtmlImportSelfTest(tempDir);

                // 15e. Unity 7 UI Overhaul Self-Test (Preferences JSON/layouts/in-memory safety, Themes/Scale non-compounding, LayoutManager, CommandPalette fuzzy scorer, SelectionHistory, CLI QA flags)
                RunUnity7UiOverhaulSelfTest(tempDir);

                // 16. Optional launch-project headless verification (e.g. BringEditor src/ShowcaseGame/ShowcaseGame.bproj --headless)
                if (ShouldRunLaunchProjectHeadlessVerification(launchOptions))
                {
                    RunLaunchProjectHeadlessVerification(launchOptions!);
                }

                Console.WriteLine($"[BringEditor --headless] PASS: VFX+Look (particles={world.Particles.ParticleCount}), Level ({levelReload.Objects.Count} objs, {levelReload.Colliders.Count} cols, {levelReload.Markers.Count} markers + multi-scene additive + LookPreset picker/sync verified), UI ({uiReload.Nodes.Count} nodes, hit={centerPick}), .bproj CLI/save, PlayController, PackController, Studio UI, FolderTree/Thumbnails/9-Slice/Anchors/QuitGuard, AssetKey/3-Workspace Parity, HotReload/CacheInvalidation, GeneralizedPickers, Level2DErgonomics, LaunchProjectVerification verified.");
                Console.WriteLine($"[BringEditor --headless] {ldtkSummary}");
                Console.WriteLine($"[BringEditor --headless] {tiledSummary}");
            }
            finally
            {
                levelWs.Dispose(ref world, ref alloc);
                uiWs.Dispose();
                stageAssets.Dispose(ref world);

                alloc.Dispose();
            }

            long liveAfter = NativeMemoryTracker.LiveBytes;
            if (liveAfter != liveBefore)
            {
                Console.Error.WriteLine($"[BringEditor --headless] FAIL: Native memory leak detected (before={liveBefore}, after={liveAfter}).");
                return 4;
            }

            Console.WriteLine($"[BringEditor --headless] NativeMemoryTracker.LiveBytes == {liveAfter} (0 leaks).");
            return 0;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static void RunLookPresetPickerSelfTest(
        string tempDir,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        string lookProj = Path.Combine(tempDir, "look_picker_proj");
        string looksDir = Path.Combine(lookProj, "assets", "looks");
        string scenesDir = Path.Combine(lookProj, "assets", "scenes");
        string uiDir = Path.Combine(lookProj, "assets", "ui");
        string extLooksDir = Path.Combine(lookProj, "external_looks");
        Directory.CreateDirectory(looksDir);
        Directory.CreateDirectory(scenesDir);
        Directory.CreateDirectory(uiDir);
        Directory.CreateDirectory(extLooksDir);

        string dayPath = Path.Combine(looksDir, "day.look.json");
        string nightPath = Path.Combine(looksDir, "night.look.json");
        string legacyPath = Path.Combine(extLooksDir, "legacy.look.json");
        string scenePath = Path.Combine(scenesDir, "arena.blevel.json");
        string uiPath = Path.Combine(uiDir, "hud.ui.json");

        LookPresetData dayPreset = LookPresetData.Default;
        dayPreset.Name = FixedString64.From("day");
        dayPreset.Lighting.SunIntensity = 2.40f;
        dayPreset.PostFx.BloomIntensity = 0.25f;
        LookDataSystem.SaveToFile(dayPath, in dayPreset, indented: true);

        LookPresetData nightPreset = LookPresetData.Default;
        nightPreset.Name = FixedString64.From("night");
        nightPreset.Lighting.SunIntensity = 0.45f;
        nightPreset.PostFx.BloomIntensity = 0.92f;
        LookDataSystem.SaveToFile(nightPath, in nightPreset, indented: true);

        LookPresetData legacyPreset = LookPresetData.Default;
        legacyPreset.Name = FixedString64.From("legacy");
        legacyPreset.Lighting.SunIntensity = 1.65f;
        legacyPreset.PostFx.BloomIntensity = 0.55f;
        LookDataSystem.SaveToFile(legacyPath, in legacyPreset, indented: true);

        File.WriteAllText(uiPath, "{\"schemaVersion\":1,\"name\":\"hud\",\"nodes\":[]}\n");

        var arenaDoc = new LevelDocument();
        arenaDoc.NewEmpty("arena");
        LevelObjectData arenaLight = LevelObjectData.Default;
        arenaLight.Id = StringId.Hash("arena_pt_light");
        arenaLight.Name = FixedString64.From("ArenaPointLight");
        arenaLight.Kind = LevelObjectKind.PointLight;
        arenaLight.Position = new Vec3(2f, 3f, -1f);
        arenaLight.Color = new ColorF(1f, 0.75f, 0.4f, 1f);
        arenaLight.LightRadius = 11f;
        arenaLight.LightIntensity = 2.2f;
        arenaDoc.Objects.Add(arenaLight);
        if (!arenaDoc.SaveAs(scenePath, out string err))
        {
            throw new InvalidOperationException($"Look picker test scene save failed: {err}");
        }

        var lookApp = new EditorApp(new EditorLaunchOptions { ProjectDir = lookProj, Headless = true });
        lookApp._assetBrowser.SetProjectRoot(lookProj);
        lookApp._vfxWorkspace.Initialize(ref world, ref alloc, stageAssets);
        lookApp._levelWorkspace.Initialize(ref world, ref alloc, stageAssets, lookProj);
        lookApp._uiWorkspace.Initialize(ref world, ref alloc, stageAssets);
        try
        {
            // 1. Event-driven AssetBrowserPanel LookAssets discovery (sorted normalized relative paths)
            if (lookApp._assetBrowser.LookAssets.Count != 2 ||
                lookApp._assetBrowser.LookAssets[0].RelativePath != "assets/looks/day.look.json" ||
                lookApp._assetBrowser.LookAssets[1].RelativePath != "assets/looks/night.look.json" ||
                lookApp._assetBrowser.Revision <= 0)
            {
                throw new InvalidOperationException($"AssetBrowserPanel.LookAssets discovery mismatch (count={lookApp._assetBrowser.LookAssets.Count}, rev={lookApp._assetBrowser.Revision}).");
            }

            if (!lookApp._assetBrowser.ContainsLookPath("assets/looks/day.look.json") ||
                !lookApp._assetBrowser.ContainsLookPath("./assets\\looks\\night.look.json") ||
                !lookApp._assetBrowser.ContainsLookPath(dayPath) ||
                lookApp._assetBrowser.ContainsLookPath("external_looks/legacy.look.json") ||
                lookApp._assetBrowser.ContainsLookPath("assets/looks/missing.look.json"))
            {
                throw new InvalidOperationException("AssetBrowserPanel.ContainsLookPath matching failed.");
            }

            // 2. LookPreset resolution states & zero per-frame disk I/O cache behavior
            LevelWorkspace lv = lookApp._levelWorkspace;
            IReadOnlyList<ProjectAssetItem> looks = lookApp._assetBrowser.LookAssets;
            int rev = lookApp._assetBrowser.Revision;

            LookPresetResolution resNone = lv.ResolveLookPreset(string.Empty, looks, rev);
            if (resNone.Kind != LookPresetResolutionKind.None || resNone.CanOpenInLookDev || resNone.IsUnresolved)
            {
                throw new InvalidOperationException("ResolveLookPreset empty path did not resolve to None.");
            }

            LookPresetResolution resDay = lv.ResolveLookPreset("assets/looks/day.look.json", looks, rev);
            if (resDay.Kind != LookPresetResolutionKind.ProjectAsset ||
                resDay.MatchedAssetIndex != 0 ||
                !resDay.CanOpenInLookDev ||
                resDay.IsUnresolved)
            {
                throw new InvalidOperationException($"ResolveLookPreset project asset mismatch: kind={resDay.Kind}, idx={resDay.MatchedAssetIndex}.");
            }

            LookPresetResolution resUnnormNight = lv.ResolveLookPreset("./assets\\looks\\night.look.json", looks, rev);
            if (resUnnormNight.Kind != LookPresetResolutionKind.ProjectAsset ||
                resUnnormNight.MatchedAssetIndex != 1 ||
                !resUnnormNight.CanOpenInLookDev)
            {
                throw new InvalidOperationException($"ResolveLookPreset unnormalized relative path failed: kind={resUnnormNight.Kind}, idx={resUnnormNight.MatchedAssetIndex}.");
            }

            LookPresetResolution resMissing = lv.ResolveLookPreset("assets/looks/deleted.look.json", looks, rev);
            if (resMissing.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                resMissing.CanOpenInLookDev ||
                !resMissing.IsUnresolved ||
                resMissing.DisplayLabel != "assets/looks/deleted.look.json")
            {
                throw new InvalidOperationException("ResolveLookPreset missing path did not preserve display label or mark unresolved.");
            }

            LookPresetResolution resNonLook = lv.ResolveLookPreset("assets/scenes/arena.blevel.json", looks, rev);
            if (resNonLook.Kind != LookPresetResolutionKind.MissingOrInvalid || resNonLook.CanOpenInLookDev || !resNonLook.IsUnresolved)
            {
                throw new InvalidOperationException("ResolveLookPreset accepted a non-.look.json file as resolvable.");
            }

            LookPresetResolution resBadChars = lv.ResolveLookPreset("bad\0path.look.json", looks, rev);
            if (resBadChars.Kind != LookPresetResolutionKind.MissingOrInvalid || resBadChars.CanOpenInLookDev)
            {
                throw new InvalidOperationException("ResolveLookPreset failed malformed path guard.");
            }

            // Cache hit proof: resolve external path, delete file without bumping revision -> stays cached (zero disk I/O),
            // then Refresh() bumps revision -> resolves to MissingOrInvalid
            LookPresetResolution resExt = lv.ResolveLookPreset("external_looks/legacy.look.json", looks, rev);
            if (resExt.Kind != LookPresetResolutionKind.ExternalResolved || !resExt.CanOpenInLookDev || resExt.IsUnresolved)
            {
                throw new InvalidOperationException($"ResolveLookPreset external look failed: kind={resExt.Kind}.");
            }

            File.Delete(legacyPath);
            LookPresetResolution resExtCached = lv.ResolveLookPreset("external_looks/legacy.look.json", looks, rev);
            if (resExtCached.Kind != LookPresetResolutionKind.ExternalResolved)
            {
                throw new InvalidOperationException("ResolveLookPreset performed per-frame disk I/O instead of serving cached result.");
            }

            lookApp._assetBrowser.Refresh();
            LookPresetResolution resExtAfterRefresh = lv.ResolveLookPreset(
                "external_looks/legacy.look.json",
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            if (resExtAfterRefresh.Kind != LookPresetResolutionKind.MissingOrInvalid || resExtAfterRefresh.CanOpenInLookDev)
            {
                throw new InvalidOperationException("ResolveLookPreset did not invalidate cache after AssetBrowserPanel.Refresh().");
            }

            LookDataSystem.SaveToFile(legacyPath, in legacyPreset, indented: true);
            lookApp._assetBrowser.Refresh();

            // 3. SetSceneLookPreset, Undo/Redo, Clear to (None / Default), PointLight preservation & additive isolation
            if (!lookApp.OpenDocumentFile(scenePath, ref world, ref alloc, lookProj))
            {
                throw new InvalidOperationException("Failed to open look picker test scene.");
            }

            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            if (lv.ActiveScene.Doc.IsDirty)
            {
                throw new InvalidOperationException("Freshly opened scene should be clean.");
            }

            if (!lv.SetSceneLookPreset(0, "assets/looks/day.look.json", ref world) ||
                !lv.ActiveScene.Doc.IsDirty ||
                lv.ActiveScene.Doc.LookPresetPath != "assets/looks/day.look.json")
            {
                throw new InvalidOperationException("SetSceneLookPreset(day) did not update document or dirty flag.");
            }

            lv.GetActiveLightingAndPostFx(out SceneLighting dayLight, out PostFxSettings dayFx);
            if (MathF.Abs(dayLight.SunIntensity - 2.40f) > 1e-3f ||
                MathF.Abs(dayFx.BloomIntensity - 0.25f) > 1e-3f ||
                MathF.Abs(dayLight.PointLightPos0.X - 2f) > 1e-2f)
            {
                throw new InvalidOperationException($"SetSceneLookPreset(day) lighting mismatch (sun={dayLight.SunIntensity}, bloom={dayFx.BloomIntensity}, ptX={dayLight.PointLightPos0.X}).");
            }

            int undoCursorAfterDay = lv.ActiveScene.Doc.Undo.Cursor;
            if (lv.SetSceneLookPreset(0, "assets/looks/day.look.json", ref world) ||
                lv.ActiveScene.Doc.Undo.Cursor != undoCursorAfterDay)
            {
                throw new InvalidOperationException("Re-selecting identical LookPresetPath pushed a redundant Undo entry.");
            }

            if (!lv.SetSceneLookPreset(0, "assets/looks/night.look.json", ref world))
            {
                throw new InvalidOperationException("SetSceneLookPreset(night) failed.");
            }

            lv.GetActiveLightingAndPostFx(out SceneLighting nightLight, out PostFxSettings nightFx);
            if (MathF.Abs(nightLight.SunIntensity - 0.45f) > 1e-3f ||
                MathF.Abs(nightFx.BloomIntensity - 0.92f) > 1e-3f)
            {
                throw new InvalidOperationException($"SetSceneLookPreset(night) lighting mismatch (sun={nightLight.SunIntensity}, bloom={nightFx.BloomIntensity}).");
            }

            // Clear back to (None / Default)
            if (!lv.SetSceneLookPreset(0, string.Empty, ref world) ||
                !string.IsNullOrEmpty(lv.ActiveScene.Doc.LookPresetPath))
            {
                throw new InvalidOperationException("Clearing LookPresetPath back to (None / Default) failed.");
            }

            lv.GetActiveLightingAndPostFx(out SceneLighting clearedLight, out PostFxSettings clearedFx);
            if (MathF.Abs(clearedLight.SunIntensity - SceneLighting.Default.SunIntensity) > 1e-3f ||
                MathF.Abs(clearedFx.BloomIntensity - PostFxSettings.Default.BloomIntensity) > 1e-3f ||
                MathF.Abs(clearedLight.PointLightPos0.X - 2f) > 1e-2f)
            {
                throw new InvalidOperationException("Clearing LookPresetPath did not restore default lighting/Post-FX while keeping scene PointLights.");
            }

            // Undo -> night -> Undo -> day -> Redo -> night
            if (!lv.TryUndo() || lv.ActiveScene.Doc.LookPresetPath != "assets/looks/night.look.json")
            {
                throw new InvalidOperationException("First Undo did not restore night.look.json.");
            }

            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting undoNightLight, out _);
            if (MathF.Abs(undoNightLight.SunIntensity - 0.45f) > 1e-3f)
            {
                throw new InvalidOperationException("Viewport lighting did not refresh after LookPresetPath Undo.");
            }

            if (!lv.TryUndo() || lv.ActiveScene.Doc.LookPresetPath != "assets/looks/day.look.json")
            {
                throw new InvalidOperationException("Second Undo did not restore day.look.json.");
            }

            if (!lv.TryRedo() || lv.ActiveScene.Doc.LookPresetPath != "assets/looks/night.look.json")
            {
                throw new InvalidOperationException("Redo did not restore night.look.json.");
            }

            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);

            // Additive scene LookPreset isolation, non-active Open in Look-Dev, SetActiveScene switch & Undo
            int addSceneIdx = lv.AddNewAdditiveScene("look_additive");
            lv.SetActiveScene(0);
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            if (!lv.SetSceneLookPreset(addSceneIdx, "assets/looks/day.look.json", ref world) ||
                lv.Scenes[addSceneIdx].Doc.LookPresetPath != "assets/looks/day.look.json")
            {
                throw new InvalidOperationException("Setting LookPresetPath on additive scene failed.");
            }

            lv.GetActiveLightingAndPostFx(out SceneLighting stillNightLight, out _);
            if (MathF.Abs(stillNightLight.SunIntensity - 0.45f) > 1e-3f)
            {
                throw new InvalidOperationException("Editing additive scene LookPresetPath unexpectedly mutated Active Scene viewport lighting.");
            }

            // OpenLookPresetInLookDev from non-active inspected scene resolves and opens its Look preset
            LookPresetResolution nonActiveRes = lv.ResolveLookPreset(
                lv.Scenes[addSceneIdx].Doc.LookPresetPath,
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            if (!nonActiveRes.CanOpenInLookDev ||
                !lookApp.OpenLookPresetInLookDev(nonActiveRes.ResolvedFullPath, ref world, ref alloc, lookProj) ||
                lookApp._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                !AreSameFilePath(lookApp._vfxWorkspace.LookDoc.FilePath, dayPath))
            {
                throw new InvalidOperationException("OpenLookPresetInLookDev failed from non-active additive scene.");
            }

            lookApp.SwitchWorkspace(EditorWorkspaceKind.Level, ref world);

            // Switch Active Scene to additive -> Active lighting updates to day.look.json; Undo restores defaults
            lv.SetActiveScene(addSceneIdx);
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting switchedAddLight, out PostFxSettings switchedAddFx);
            if (MathF.Abs(switchedAddLight.SunIntensity - 2.40f) > 1e-3f ||
                MathF.Abs(switchedAddFx.BloomIntensity - 0.25f) > 1e-3f)
            {
                throw new InvalidOperationException($"SetActiveScene to additive scene did not apply its Look preset (sun={switchedAddLight.SunIntensity}).");
            }

            if (!lv.TryUndoScene(addSceneIdx) || !string.IsNullOrEmpty(lv.Scenes[addSceneIdx].Doc.LookPresetPath))
            {
                throw new InvalidOperationException("Undo on additive scene did not restore empty LookPresetPath.");
            }

            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting undoAddLight, out _);
            if (MathF.Abs(undoAddLight.SunIntensity - SceneLighting.Default.SunIntensity) > 1e-3f)
            {
                throw new InvalidOperationException($"Undo on active additive scene did not restore default lighting (sun={undoAddLight.SunIntensity}).");
            }

            lv.SetActiveScene(0);
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.UnloadScene(addSceneIdx, ref world, ref alloc, out _);
            if (!lv.Scenes[0].Doc.Save(out err) || lv.Scenes[0].Doc.IsDirty)
            {
                throw new InvalidOperationException($"Saving test scene failed: {err}");
            }

            // 4. OpenLookPresetInLookDev routing & unsaved Look document guard
            if (lookApp.OpenLookPresetInLookDev("assets/looks/missing.look.json", ref world, ref alloc, lookProj) ||
                lookApp.OpenLookPresetInLookDev(scenePath, ref world, ref alloc, lookProj) ||
                lookApp._activeWorkspace != EditorWorkspaceKind.Level ||
                lookApp._confirmActionModal)
            {
                throw new InvalidOperationException("OpenLookPresetInLookDev accepted missing or non-.look.json file.");
            }

            if (!lookApp.OpenLookPresetInLookDev(nightPath, ref world, ref alloc, lookProj) ||
                lookApp._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                !lookApp._vfxWorkspace.IsLookTabActive ||
                !AreSameFilePath(lookApp._vfxWorkspace.LookDoc.FilePath, nightPath))
            {
                throw new InvalidOperationException("OpenLookPresetInLookDev failed to open clean night.look.json in VFX & Look-Dev.");
            }

            // Dirty different LookDoc -> pauses with confirmation modal, Save & Continue saves + live-syncs Level + opens day
            lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 3.33f;
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            lookApp.SwitchWorkspace(EditorWorkspaceKind.Level, ref world);

            if (lookApp.OpenLookPresetInLookDev(dayPath, ref world, ref alloc, lookProj) ||
                !lookApp._confirmActionModal ||
                lookApp._activeWorkspace != EditorWorkspaceKind.Level ||
                MathF.Abs(lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity - 3.33f) > 1e-3f)
            {
                throw new InvalidOperationException("OpenLookPresetInLookDev clobbered dirty LookDoc instead of prompting.");
            }

            lookApp.CancelPendingAction();
            if (lookApp._confirmActionModal || !lookApp._vfxWorkspace.LookDoc.IsDirty)
            {
                throw new InvalidOperationException("CancelPendingAction did not preserve dirty LookDoc.");
            }

            lookApp.OpenLookPresetInLookDev(dayPath, ref world, ref alloc, lookProj);
            if (!lookApp.BeginSaveAndContinuePendingAction(ref world, ref alloc, lookProj) ||
                lookApp._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                !lookApp._vfxWorkspace.IsLookTabActive ||
                !AreSameFilePath(lookApp._vfxWorkspace.LookDoc.FilePath, dayPath))
            {
                throw new InvalidOperationException("BeginSaveAndContinuePendingAction did not save dirty Look and open day.look.json.");
            }

            // Saving night.look.json during Save & Continue must have live-refreshed Active Scene lighting (still referencing night.look.json)
            lv.GetActiveLightingAndPostFx(out SceneLighting savedViaGuardLight, out _);
            if (MathF.Abs(savedViaGuardLight.SunIntensity - 3.33f) > 1e-3f || lv.ActiveScene.Doc.IsDirty)
            {
                throw new InvalidOperationException($"Save & Continue on referenced Look preset did not live-refresh Level (sun={savedViaGuardLight.SunIntensity}, levelDirty={lv.ActiveScene.Doc.IsDirty}).");
            }

            // Discard & Continue opens night.look.json without saving dirty edits to day.look.json
            lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 9.90f;
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            lookApp.SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            lookApp.OpenLookPresetInLookDev(nightPath, ref world, ref alloc, lookProj);
            lookApp.DiscardAndContinuePendingAction(ref world, ref alloc, lookProj);
            if (lookApp._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                !AreSameFilePath(lookApp._vfxWorkspace.LookDoc.FilePath, nightPath) ||
                !LookDataSystem.TryLoadFromFile(dayPath, out LookPresetData checkDayDisk, out _) ||
                MathF.Abs(checkDayDisk.Lighting.SunIntensity - 2.40f) > 1e-3f)
            {
                throw new InvalidOperationException("DiscardAndContinuePendingAction failed to discard dirty day.look.json and open night.look.json.");
            }

            // Dirty SAME LookDoc already open -> focuses VFX & Look-Dev directly without clobbering or prompting
            lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 4.44f;
            lookApp._vfxWorkspace.LookDoc.Preset.PostFx.BloomIntensity = 0.77f;
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            lookApp.SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            if (!lookApp.OpenLookPresetInLookDev(nightPath, ref world, ref alloc, lookProj) ||
                lookApp._confirmActionModal ||
                lookApp._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                !lookApp._vfxWorkspace.IsLookTabActive ||
                !lookApp._vfxWorkspace.LookDoc.IsDirty ||
                MathF.Abs(lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity - 4.44f) > 1e-3f)
            {
                throw new InvalidOperationException("OpenLookPresetInLookDev did not focus already-open dirty Look preset without clobbering.");
            }

            // 5a. Live Look sync on SaveActiveDocument in VfxLookWorkspace
            lookApp.SaveActiveDocument(in world, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting savedActiveLight, out PostFxSettings savedActiveFx);
            if (lookApp._vfxWorkspace.LookDoc.IsDirty ||
                MathF.Abs(savedActiveLight.SunIntensity - 4.44f) > 1e-3f ||
                MathF.Abs(savedActiveFx.BloomIntensity - 0.77f) > 1e-3f ||
                MathF.Abs(savedActiveLight.PointLightPos0.X - 2f) > 1e-2f ||
                lv.ActiveScene.Doc.IsDirty)
            {
                throw new InvalidOperationException($"SaveActiveDocument on referenced Look did not live-refresh Level (sun={savedActiveLight.SunIntensity}, bloom={savedActiveFx.BloomIntensity}, ptX={savedActiveLight.PointLightPos0.X}, levelDirty={lv.ActiveScene.Doc.IsDirty}).");
            }

            // 5b. Live Look sync on Save As in VfxLookWorkspace (when Level references target path)
            string createdLookRel = "assets/looks/created_via_saveas.look.json";
            lv.SetSceneLookPreset(0, createdLookRel, ref world);
            if (!lv.ResolveLookPreset(lv.ActiveScene.Doc.LookPresetPath, lookApp._assetBrowser.LookAssets, lookApp._assetBrowser.Revision).IsUnresolved)
            {
                throw new InvalidOperationException("Non-existent SaveAs target look should initially resolve as MissingOrInvalid.");
            }

            lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 5.55f;
            lookApp._vfxWorkspace.LookDoc.Preset.PostFx.BloomIntensity = 0.42f;
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            lookApp._saveAsTarget = "look";
            lookApp._modalFilePath = createdLookRel;
            lookApp._saveAsModal = false;
            if (!lookApp.TryCommitSaveAs(lookProj, ref world, ref alloc, out err))
            {
                throw new InvalidOperationException($"Look SaveAs failed: {err}");
            }

            lv.GetActiveLightingAndPostFx(out SceneLighting saveAsLight, out PostFxSettings saveAsFx);
            LookPresetResolution afterSaveAsRes = lv.ResolveLookPreset(
                lv.ActiveScene.Doc.LookPresetPath,
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            if (afterSaveAsRes.Kind != LookPresetResolutionKind.ProjectAsset ||
                MathF.Abs(saveAsLight.SunIntensity - 5.55f) > 1e-3f ||
                MathF.Abs(saveAsFx.BloomIntensity - 0.42f) > 1e-3f)
            {
                throw new InvalidOperationException($"Look SaveAs did not refresh AssetBrowser + Level lighting (kind={afterSaveAsRes.Kind}, sun={saveAsLight.SunIntensity}, bloom={saveAsFx.BloomIntensity}).");
            }

            // 5c. Live Look sync on Hot-Reload external edit, unrelated file, malformed JSON, dirty LookDoc guard & deletion
            lv.SetSceneLookPreset(0, "assets/looks/day.look.json", ref world);
            lv.ActiveScene.Doc.Save(out _);
            lookApp.OpenDocumentFile(dayPath, ref world, ref alloc, lookProj);

            LookPresetData extDayUpdate = dayPreset;
            extDayUpdate.Lighting.SunIntensity = 6.25f;
            extDayUpdate.PostFx.BloomIntensity = 0.88f;
            LookDataSystem.SaveToFile(dayPath, in extDayUpdate, indented: true);

            lookApp.HandleHotReloadFileChanged(dayPath, lookProj, in world);
            lv.GetActiveLightingAndPostFx(out SceneLighting hrLight, out PostFxSettings hrFx);
            if (MathF.Abs(hrLight.SunIntensity - 6.25f) > 1e-3f ||
                MathF.Abs(hrFx.BloomIntensity - 0.88f) > 1e-3f ||
                MathF.Abs(hrLight.PointLightPos0.X - 2f) > 1e-2f ||
                lv.ActiveScene.Doc.IsDirty ||
                MathF.Abs(lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity - 6.25f) > 1e-3f)
            {
                throw new InvalidOperationException($"Hot-reload external edit on referenced Look failed (sun={hrLight.SunIntensity}, bloom={hrFx.BloomIntensity}, lookDocSun={lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity}).");
            }

            // Unrelated Look edit does not disturb Active Scene lighting
            LookPresetData extNightUpdate = nightPreset;
            extNightUpdate.Lighting.SunIntensity = 0.11f;
            LookDataSystem.SaveToFile(nightPath, in extNightUpdate, indented: true);
            lookApp.HandleHotReloadFileChanged(nightPath, lookProj, in world);
            lv.GetActiveLightingAndPostFx(out SceneLighting afterUnrelatedLight, out _);
            if (MathF.Abs(afterUnrelatedLight.SunIntensity - 6.25f) > 1e-3f)
            {
                throw new InvalidOperationException($"Unrelated Look hot-reload altered Active Scene lighting (sun={afterUnrelatedLight.SunIntensity}).");
            }

            // Malformed external JSON preserves last valid Level lighting instead of blanking out
            File.WriteAllText(dayPath, "{ invalid json");
            lookApp.HandleHotReloadFileChanged(dayPath, lookProj, in world);
            lv.GetActiveLightingAndPostFx(out SceneLighting afterBadJsonLight, out _);
            if (MathF.Abs(afterBadJsonLight.SunIntensity - 6.25f) > 1e-3f)
            {
                throw new InvalidOperationException($"Malformed Look hot-reload wiped valid Level lighting (sun={afterBadJsonLight.SunIntensity}).");
            }

            // Dirty LookDoc is NOT overwritten by hot-reload, while Level still updates to valid on-disk Look
            lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 7.77f;
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            LookPresetData validDayAgain = dayPreset;
            validDayAgain.Lighting.SunIntensity = 2.95f;
            LookDataSystem.SaveToFile(dayPath, in validDayAgain, indented: true);
            lookApp.HandleHotReloadFileChanged(dayPath, lookProj, in world);
            lv.GetActiveLightingAndPostFx(out SceneLighting afterDirtyDocHrLight, out _);
            if (MathF.Abs(afterDirtyDocHrLight.SunIntensity - 2.95f) > 1e-3f ||
                MathF.Abs(lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity - 7.77f) > 1e-3f ||
                !lookApp._vfxWorkspace.LookDoc.IsDirty)
            {
                throw new InvalidOperationException("Hot-reload failed dirty LookDoc preservation or Level refresh.");
            }

            // External deletion of referenced Look falls back cleanly to defaults & marks missing
            File.Delete(dayPath);
            lookApp.HandleHotReloadFileChanged(dayPath, lookProj, in world);
            lookApp._assetBrowser.Refresh();
            lv.GetActiveLightingAndPostFx(out SceneLighting afterDeleteLight, out PostFxSettings afterDeleteFx);
            LookPresetResolution afterDeleteRes = lv.ResolveLookPreset(
                lv.ActiveScene.Doc.LookPresetPath,
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            if (MathF.Abs(afterDeleteLight.SunIntensity - SceneLighting.Default.SunIntensity) > 1e-3f ||
                MathF.Abs(afterDeleteFx.BloomIntensity - PostFxSettings.Default.BloomIntensity) > 1e-3f ||
                MathF.Abs(afterDeleteLight.PointLightPos0.X - 2f) > 1e-2f ||
                !afterDeleteRes.IsUnresolved ||
                afterDeleteRes.CanOpenInLookDev)
            {
                throw new InvalidOperationException("Deleted referenced Look did not fall back to defaults or report MissingOrInvalid.");
            }

            // 6. Cross-OS backslash paths & path safety (.. traversal, partially-rooted, CWD isolation, non-.look.json)
            LookDataSystem.SaveToFile(dayPath, in dayPreset, indented: true);
            lookApp._assetBrowser.Refresh();

            // 6a. Cross-OS backslash LookPresetPath across ResolveLookPreset, LoadActiveSceneLook, DoesPathMatchActiveSceneLook, OpenLookPresetInLookDev
            LookPresetResolution bsDayRes = lv.ResolveLookPreset(
                "./assets\\looks\\day.look.json",
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            LookPresetResolution bsExtRes = lv.ResolveLookPreset(
                "external_looks\\legacy.look.json",
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            if (bsDayRes.Kind != LookPresetResolutionKind.ProjectAsset ||
                !bsDayRes.CanOpenInLookDev ||
                bsExtRes.Kind != LookPresetResolutionKind.ExternalResolved ||
                !bsExtRes.CanOpenInLookDev)
            {
                throw new InvalidOperationException($"Cross-OS backslash ResolveLookPreset failed (day={bsDayRes.Kind}, ext={bsExtRes.Kind}).");
            }

            lv.ActiveScene.Doc.LookPresetPath = "./assets\\looks\\day.look.json";
            lv.MarkSceneDirty();
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting bsDayLight, out PostFxSettings bsDayFx);
            if (MathF.Abs(bsDayLight.SunIntensity - 2.40f) > 1e-3f ||
                MathF.Abs(bsDayFx.BloomIntensity - 0.25f) > 1e-3f ||
                MathF.Abs(bsDayLight.PointLightPos0.X - 2f) > 1e-2f ||
                !lv.DoesPathMatchActiveSceneLook(dayPath, lookProj))
            {
                throw new InvalidOperationException($"Cross-OS backslash day Look load/match failed (sun={bsDayLight.SunIntensity}, match={lv.DoesPathMatchActiveSceneLook(dayPath, lookProj)}).");
            }

            lv.ActiveScene.Doc.LookPresetPath = "external_looks\\legacy.look.json";
            lv.MarkSceneDirty();
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting bsExtLight, out PostFxSettings bsExtFx);
            if (MathF.Abs(bsExtLight.SunIntensity - 1.65f) > 1e-3f ||
                MathF.Abs(bsExtFx.BloomIntensity - 0.55f) > 1e-3f ||
                MathF.Abs(bsExtLight.PointLightPos0.X - 2f) > 1e-2f ||
                !lv.DoesPathMatchActiveSceneLook(legacyPath, lookProj))
            {
                throw new InvalidOperationException($"Cross-OS backslash external Look load/match failed (sun={bsExtLight.SunIntensity}).");
            }

            lookApp._vfxWorkspace.LookDoc.IsDirty = false;
            if (!lookApp.OpenLookPresetInLookDev("./assets\\looks\\day.look.json", ref world, ref alloc, lookProj) ||
                !AreSameFilePath(lookApp._vfxWorkspace.LookDoc.FilePath, dayPath) ||
                !lookApp.OpenLookPresetInLookDev("external_looks\\legacy.look.json", ref world, ref alloc, lookProj) ||
                !AreSameFilePath(lookApp._vfxWorkspace.LookDoc.FilePath, legacyPath))
            {
                throw new InvalidOperationException("OpenLookPresetInLookDev failed on cross-OS backslash Look paths.");
            }

            lookApp.SwitchWorkspace(EditorWorkspaceKind.Level, ref world);

            // 6b. Path safety: relative .. traversal escaping projectRoot rejected & raw path preserved
            string outsideLookPath = Path.Combine(tempDir, "outside_escape.look.json");
            LookPresetData outsidePreset = LookPresetData.Default;
            outsidePreset.Name = FixedString64.From("outside_escape");
            outsidePreset.Lighting.SunIntensity = 7.77f;
            LookDataSystem.SaveToFile(outsideLookPath, in outsidePreset, indented: true);

            LookPresetResolution traversalRes = lv.ResolveLookPreset(
                "../outside_escape.look.json",
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            if (traversalRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                traversalRes.CanOpenInLookDev ||
                traversalRes.DisplayLabel != "../outside_escape.look.json")
            {
                throw new InvalidOperationException($"Relative '..' traversal Look path was not rejected (kind={traversalRes.Kind}).");
            }

            lv.ActiveScene.Doc.LookPresetPath = "../outside_escape.look.json";
            lv.MarkSceneDirty();
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting traversalLight, out _);
            if (lv.ActiveScene.Doc.LookPresetPath != "../outside_escape.look.json" ||
                MathF.Abs(traversalLight.SunIntensity - SceneLighting.Default.SunIntensity) > 1e-3f ||
                lv.DoesPathMatchActiveSceneLook(outsideLookPath, lookProj) ||
                lookApp.OpenLookPresetInLookDev("../outside_escape.look.json", ref world, ref alloc, lookProj))
            {
                throw new InvalidOperationException("Relative '..' traversal Look path leaked outside projectRoot.");
            }

            // 6c. Partially-rooted paths rejected on Windows
            if (OperatingSystem.IsWindows())
            {
                LookPresetResolution partialDriveRes = lv.ResolveLookPreset(
                    "C:partial_drive.look.json",
                    lookApp._assetBrowser.LookAssets,
                    lookApp._assetBrowser.Revision);
                LookPresetResolution partialSlashRes = lv.ResolveLookPreset(
                    "/partial_root.look.json",
                    lookApp._assetBrowser.LookAssets,
                    lookApp._assetBrowser.Revision);
                if (partialDriveRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                    partialSlashRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                    TryResolveDocumentFilePath(lookProj, "C:partial_drive.look.json", out _, out _) ||
                    TryResolveDocumentFilePath(lookProj, "/partial_root.look.json", out _, out _))
                {
                    throw new InvalidOperationException("Partially-rooted Windows path was not rejected.");
                }
            }

            // 6d. CWD bleed isolation: file exists in process CWD but NOT under projectRoot
            string cwdBleedDir = Path.Combine(tempDir, "cwd_bleed_isolated");
            Directory.CreateDirectory(cwdBleedDir);
            string cwdOnlyLookPath = Path.Combine(cwdBleedDir, "cwd_only.look.json");
            LookPresetData cwdPreset = LookPresetData.Default;
            cwdPreset.Name = FixedString64.From("cwd_only");
            cwdPreset.Lighting.SunIntensity = 8.88f;
            LookDataSystem.SaveToFile(cwdOnlyLookPath, in cwdPreset, indented: true);

            string prevCwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(cwdBleedDir);
                lv.InvalidateLookResolutionCache();
                LookPresetResolution cwdRes = lv.ResolveLookPreset(
                    "cwd_only.look.json",
                    lookApp._assetBrowser.LookAssets,
                    lookApp._assetBrowser.Revision);
                lv.ActiveScene.Doc.LookPresetPath = "cwd_only.look.json";
                lv.MarkSceneDirty();
                lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
                lv.GetActiveLightingAndPostFx(out SceneLighting cwdLight, out _);
                if (cwdRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                    TryResolveDocumentFilePath(lookProj, "cwd_only.look.json", out _, out _) ||
                    MathF.Abs(cwdLight.SunIntensity - SceneLighting.Default.SunIntensity) > 1e-3f ||
                    lookApp.OpenLookPresetInLookDev("cwd_only.look.json", ref world, ref alloc, lookProj))
                {
                    throw new InvalidOperationException("CWD bleed isolation failed: relative Look path resolved outside projectRoot via process CWD.");
                }
            }
            finally
            {
                Directory.SetCurrentDirectory(prevCwd);
            }

            // 6e. Non-.look.json rejected by LoadActiveSceneLook & DoesPathMatchActiveSceneLook
            lv.ActiveScene.Doc.LookPresetPath = "assets/scenes/arena.blevel.json";
            lv.MarkSceneDirty();
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting nonLookLight, out _);
            if (lv.ActiveScene.Doc.LookPresetPath != "assets/scenes/arena.blevel.json" ||
                MathF.Abs(nonLookLight.SunIntensity - SceneLighting.Default.SunIntensity) > 1e-3f ||
                lv.DoesPathMatchActiveSceneLook(scenePath, lookProj))
            {
                throw new InvalidOperationException("Non-.look.json scene file was accepted by LoadActiveSceneLook or DoesPathMatchActiveSceneLook.");
            }

            lv.ActiveScene.Doc.LookPresetPath = "assets/ui/hud.ui.json";
            if (lv.DoesPathMatchActiveSceneLook(uiPath, lookProj))
            {
                throw new InvalidOperationException("Non-.look.json UI file matched DoesPathMatchActiveSceneLook.");
            }

            // 7. CustomPostFxShaderName parity in LevelWorkspace (picker set, Save, Save As, hot-reload, malformed JSON)
            string customFxRel = "assets/looks/custom_fx.look.json";
            string customFxPath = Path.Combine(looksDir, "custom_fx.look.json");
            LookPresetData customFxPreset = LookPresetData.Default;
            customFxPreset.Name = FixedString64.From("custom_fx");
            customFxPreset.Lighting.SunIntensity = 1.90f;
            customFxPreset.PostFx.BloomIntensity = 0.66f;
            customFxPreset.CustomPostFxShaderName = FixedString256.From("custom_vignette");
            LookDataSystem.SaveToFile(customFxPath, in customFxPreset, indented: true);
            lookApp._assetBrowser.Refresh();

            ShaderHandle vignetteHandle = ShaderHandle.Create(7u, 1u);
            ShaderHandle crtHandle = ShaderHandle.Create(9u, 1u);
            GpuShaderSlot* fakeShaders = stackalloc GpuShaderSlot[2];
            fakeShaders[0] = default;
            fakeShaders[0].Handle = vignetteHandle;
            fakeShaders[0].Name = StringId.Hash("custom_vignette");
            fakeShaders[0].Alive = 1;
            fakeShaders[1] = default;
            fakeShaders[1].Handle = crtHandle;
            fakeShaders[1].Name = StringId.Hash("custom_crt");
            fakeShaders[1].Alive = 1;
            GpuContext fakeGpu = default;
            fakeGpu.Initialized = 1;
            fakeGpu.Shaders = fakeShaders;
            fakeGpu.MaxShaders = 2;

            lv.SetSceneLookPreset(0, customFxRel, ref world, lookApp._console);
            lv.GetActiveLightingAndPostFx(&fakeGpu, out SceneLighting customFxLight, out PostFxSettings customFxPost);
            lv.GetActiveLightingAndPostFx(out _, out PostFxSettings customFxNoGpuPost);
            if (customFxPost.CustomShader != vignetteHandle ||
                customFxNoGpuPost.CustomShader != ShaderHandle.Invalid ||
                MathF.Abs(customFxLight.SunIntensity - 1.90f) > 1e-3f ||
                MathF.Abs(customFxLight.PointLightPos0.X - 2f) > 1e-2f)
            {
                throw new InvalidOperationException($"CustomPostFxShaderName picker resolution mismatch (handle={customFxPost.CustomShader.Raw}).");
            }

            // Save in VFX & Look-Dev updates CustomPostFxShaderName live
            if (!lookApp.OpenDocumentFile(customFxPath, ref world, ref alloc, lookProj))
            {
                throw new InvalidOperationException("Failed to open custom_fx.look.json.");
            }

            lookApp._vfxWorkspace.LookDoc.Preset.CustomPostFxShaderName = FixedString256.From("custom_crt");
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            lookApp.SaveActiveDocument(in world, lookProj);
            lv.GetActiveLightingAndPostFx(&fakeGpu, out _, out PostFxSettings afterSaveShaderPost);
            if (afterSaveShaderPost.CustomShader != crtHandle)
            {
                throw new InvalidOperationException($"CustomPostFxShaderName did not update on SaveActiveDocument (handle={afterSaveShaderPost.CustomShader.Raw}).");
            }

            // IsSuppressedInternalSave immediately suppresses internal save echo for saved path only
            if (!lookApp.IsSuppressedInternalSave(customFxPath) ||
                lookApp.IsSuppressedInternalSave(uiPath))
            {
                throw new InvalidOperationException("IsSuppressedInternalSave did not match freshly saved Look preset.");
            }

            // Save As updates CustomPostFxShaderName live for referenced target
            string customFxSaveAsRel = "assets/looks/custom_fx_saveas.look.json";
            lv.SetSceneLookPreset(0, customFxSaveAsRel, ref world, lookApp._console);
            lookApp._vfxWorkspace.LookDoc.Preset.CustomPostFxShaderName = FixedString256.From("custom_crt");
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            lookApp._saveAsTarget = "look";
            lookApp._modalFilePath = customFxSaveAsRel;
            lookApp._saveAsModal = false;
            if (!lookApp.TryCommitSaveAs(lookProj, ref world, ref alloc, out err))
            {
                throw new InvalidOperationException($"CustomPostFxShaderName SaveAs failed: {err}");
            }

            lv.GetActiveLightingAndPostFx(&fakeGpu, out _, out PostFxSettings afterSaveAsShaderPost);
            if (afterSaveAsShaderPost.CustomShader != crtHandle)
            {
                throw new InvalidOperationException("CustomPostFxShaderName did not resolve after SaveAs.");
            }

            // Hot-reload external edit & malformed JSON preserve CustomPostFxShaderName
            string customFxSaveAsFull = Path.Combine(looksDir, "custom_fx_saveas.look.json");
            LookPresetData hrShaderUpdate = customFxPreset;
            hrShaderUpdate.CustomPostFxShaderName = FixedString256.From("custom_vignette");
            LookDataSystem.SaveToFile(customFxSaveAsFull, in hrShaderUpdate, indented: true);
            lookApp.HandleHotReloadFileChanged(customFxSaveAsFull, lookProj, in world);
            lv.GetActiveLightingAndPostFx(&fakeGpu, out _, out PostFxSettings afterHrShaderPost);
            if (afterHrShaderPost.CustomShader != vignetteHandle)
            {
                throw new InvalidOperationException("CustomPostFxShaderName did not update on hot-reload.");
            }

            File.WriteAllText(customFxSaveAsFull, "{ broken custom shader json");
            lookApp.HandleHotReloadFileChanged(customFxSaveAsFull, lookProj, in world);
            lv.GetActiveLightingAndPostFx(&fakeGpu, out _, out PostFxSettings afterBadHrShaderPost);
            if (afterBadHrShaderPost.CustomShader != vignetteHandle)
            {
                throw new InvalidOperationException("Malformed Look hot-reload cleared valid CustomPostFxShaderName.");
            }

            lv.SetSceneLookPreset(0, string.Empty, ref world, lookApp._console);
            lv.GetActiveLightingAndPostFx(&fakeGpu, out _, out PostFxSettings clearedShaderPost);
            if (clearedShaderPost.CustomShader != ShaderHandle.Invalid)
            {
                throw new InvalidOperationException("Clearing Look preset did not clear CustomPostFxShaderName.");
            }

            // 8. Corrupt Look handling, AssignLookToLevel, AutoSavePathedDirtyDocuments, Focus regain, Project switch
            string corruptPath = Path.Combine(looksDir, "corrupt.look.json");
            File.WriteAllText(corruptPath, "{ invalid corrupt look json");
            lookApp._assetBrowser.Refresh();

            // Clean LookDoc on nightPath in Level workspace; OpenLookPresetInLookDev on corrupt file returns false & preserves LookDoc/workspace
            if (!lookApp.OpenDocumentFile(nightPath, ref world, ref alloc, lookProj))
            {
                throw new InvalidOperationException("Failed to open night.look.json before corrupt Look test.");
            }

            float nightSunBeforeCorrupt = lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity;
            lookApp.SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
            int errorsBeforeCorruptOpen = lookApp._console.ErrorCount;
            bool openedCorrupt = lookApp.OpenLookPresetInLookDev(corruptPath, ref world, ref alloc, lookProj);
            if (openedCorrupt ||
                lookApp._console.ErrorCount <= errorsBeforeCorruptOpen ||
                lookApp._activeWorkspace != EditorWorkspaceKind.Level ||
                !AreSameFilePath(lookApp._vfxWorkspace.LookDoc.FilePath, nightPath) ||
                MathF.Abs(lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity - nightSunBeforeCorrupt) > 1e-3f)
            {
                throw new InvalidOperationException("OpenLookPresetInLookDev on corrupt .look.json did not fail cleanly or mutated LookDoc/workspace.");
            }

            // Picker selection on corrupt Look logs parse error to console
            int errorsBeforeCorruptPick = lookApp._console.ErrorCount;
            lv.SetSceneLookPreset(0, "assets/looks/corrupt.look.json", ref world, lookApp._console);
            if (lookApp._console.ErrorCount <= errorsBeforeCorruptPick)
            {
                throw new InvalidOperationException("SetSceneLookPreset on corrupt .look.json did not log a parse error.");
            }

            // AssetBrowserActionKind.AssignLookToLevel assigns valid Look, switches to Level, and logs error on corrupt Look
            ProjectAssetItem? dayBrowserItem = null;
            ProjectAssetItem? corruptBrowserItem = null;
            for (int i = 0; i < lookApp._assetBrowser.LookAssets.Count; i++)
            {
                ProjectAssetItem item = lookApp._assetBrowser.LookAssets[i];
                if (item.RelativePath == "assets/looks/day.look.json")
                {
                    dayBrowserItem = item;
                }
                else if (item.RelativePath == "assets/looks/corrupt.look.json")
                {
                    corruptBrowserItem = item;
                }
            }

            if (!dayBrowserItem.HasValue || !corruptBrowserItem.HasValue)
            {
                throw new InvalidOperationException("Expected day.look.json and corrupt.look.json in AssetBrowserPanel.LookAssets.");
            }

            lookApp.SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
            lookApp.HandleAssetBrowserAction(
                new AssetBrowserAction(AssetBrowserActionKind.AssignLookToLevel, dayBrowserItem.Value),
                ref world,
                ref alloc,
                lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting assignedDayLight, out _);
            if (lookApp._activeWorkspace != EditorWorkspaceKind.Level ||
                lv.ActiveScene.Doc.LookPresetPath != "assets/looks/day.look.json" ||
                MathF.Abs(assignedDayLight.SunIntensity - 2.40f) > 1e-3f ||
                MathF.Abs(assignedDayLight.PointLightPos0.X - 2f) > 1e-2f)
            {
                throw new InvalidOperationException("AssetBrowserActionKind.AssignLookToLevel failed to assign day.look.json.");
            }

            int errorsBeforeAssignCorrupt = lookApp._console.ErrorCount;
            lookApp.HandleAssetBrowserAction(
                new AssetBrowserAction(AssetBrowserActionKind.AssignLookToLevel, corruptBrowserItem.Value),
                ref world,
                ref alloc,
                lookProj);
            if (lookApp._console.ErrorCount <= errorsBeforeAssignCorrupt)
            {
                throw new InvalidOperationException("AssignLookToLevel on corrupt .look.json did not log a parse error.");
            }

            // AutoSavePathedDirtyDocuments Look live-sync preserves PointLights & refreshes AssetBrowser exactly once for external Look
            lv.SetSceneLookPreset(0, "external_looks/legacy.look.json", ref world, lookApp._console);
            lv.ActiveScene.Doc.Save(out _);
            if (!lookApp.OpenDocumentFile(legacyPath, ref world, ref alloc, lookProj))
            {
                throw new InvalidOperationException("Failed to open legacy.look.json for AutoSave test.");
            }

            lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 3.75f;
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            int revBeforeAutoSave = lookApp._assetBrowser.Revision;
            int autoSaved = lookApp.AutoSavePathedDirtyDocuments(lookProj, in world);
            lv.GetActiveLightingAndPostFx(out SceneLighting autoSavedLight, out _);
            if (autoSaved != 1 ||
                lookApp._assetBrowser.Revision != revBeforeAutoSave + 1 ||
                MathF.Abs(autoSavedLight.SunIntensity - 3.75f) > 1e-3f ||
                MathF.Abs(autoSavedLight.PointLightPos0.X - 2f) > 1e-2f)
            {
                throw new InvalidOperationException($"AutoSavePathedDirtyDocuments Look live-sync mismatch (saved={autoSaved}, revDelta={lookApp._assetBrowser.Revision - revBeforeAutoSave}, sun={autoSavedLight.SunIntensity}, ptX={autoSavedLight.PointLightPos0.X}).");
            }

            // AutoSavePathedDirtyDocuments without world sets _lookDirty; EnsureSynced refreshes PointLights without re-reading disk
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lookApp._vfxWorkspace.LookDoc.Preset.Lighting.SunIntensity = 4.15f;
            lookApp._vfxWorkspace.LookDoc.CommitUndo();
            int autoSavedNoWorld = lookApp.AutoSavePathedDirtyDocuments(lookProj);
            File.WriteAllText(legacyPath, "{ broken after autosave");
            lv.EnsureSynced(ref world, ref alloc, stageAssets, lookProj);
            lv.GetActiveLightingAndPostFx(out SceneLighting deferredPtLight, out _);
            if (autoSavedNoWorld != 1 ||
                MathF.Abs(deferredPtLight.SunIntensity - 4.15f) > 1e-3f ||
                MathF.Abs(deferredPtLight.PointLightPos0.X - 2f) > 1e-2f)
            {
                throw new InvalidOperationException($"EnsureSynced(_lookDirty) re-read disk or lost PointLights (sun={deferredPtLight.SunIntensity}, ptX={deferredPtLight.PointLightPos0.X}).");
            }

            LookDataSystem.SaveToFile(legacyPath, in legacyPreset, indented: true);

            // Window focus regain after external Look deletion refreshes AssetBrowser & falls back to default lighting (preserving PointLights)
            lv.SetSceneLookPreset(0, "assets/looks/day.look.json", ref world, lookApp._console);
            int revBeforeFocusRegain = lookApp._assetBrowser.Revision;
            File.Delete(dayPath);
            lookApp.HandleWindowFocusRegained(lookProj, ref world);
            lv.GetActiveLightingAndPostFx(out SceneLighting focusRegainLight, out _);
            LookPresetResolution focusRegainRes = lv.ResolveLookPreset(
                lv.ActiveScene.Doc.LookPresetPath,
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision);
            if (lookApp._assetBrowser.Revision <= revBeforeFocusRegain ||
                focusRegainRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                focusRegainRes.CanOpenInLookDev ||
                MathF.Abs(focusRegainLight.SunIntensity - SceneLighting.Default.SunIntensity) > 1e-3f ||
                MathF.Abs(focusRegainLight.PointLightPos0.X - 2f) > 1e-2f)
            {
                throw new InvalidOperationException($"Window focus regain after Look deletion failed (kind={focusRegainRes.Kind}, sun={focusRegainLight.SunIntensity}, ptX={focusRegainLight.PointLightPos0.X}).");
            }

            LookDataSystem.SaveToFile(dayPath, in dayPreset, indented: true);
            lookApp._assetBrowser.Refresh();

            // Project switch (SetProjectRoot) invalidates cached LookPreset resolution cleanly
            string lookProjB = Path.Combine(tempDir, "look_picker_proj_b");
            string looksDirB = Path.Combine(lookProjB, "assets", "looks");
            Directory.CreateDirectory(looksDirB);
            LookPresetData desertPreset = LookPresetData.Default;
            desertPreset.Name = FixedString64.From("desert");
            LookDataSystem.SaveToFile(Path.Combine(looksDirB, "desert.look.json"), in desertPreset, indented: true);

            LookPresetResolution beforeSwitchRes = lv.ResolveLookPreset(
                "assets/looks/day.look.json",
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision,
                lookProj);
            if (beforeSwitchRes.Kind != LookPresetResolutionKind.ProjectAsset)
            {
                throw new InvalidOperationException("Expected day.look.json to resolve in project A before project switch.");
            }

            lookApp._assetBrowser.SetProjectRoot(lookProjB);
            LookPresetResolution afterSwitchDayRes = lv.ResolveLookPreset(
                "assets/looks/day.look.json",
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision,
                lookProjB);
            LookPresetResolution afterSwitchDesertRes = lv.ResolveLookPreset(
                "assets/looks/desert.look.json",
                lookApp._assetBrowser.LookAssets,
                lookApp._assetBrowser.Revision,
                lookProjB);
            if (afterSwitchDayRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                afterSwitchDesertRes.Kind != LookPresetResolutionKind.ProjectAsset)
            {
                throw new InvalidOperationException($"Project switch SetProjectRoot cache invalidation failed (day={afterSwitchDayRes.Kind}, desert={afterSwitchDesertRes.Kind}).");
            }

            lookApp._assetBrowser.SetProjectRoot(lookProj);

            // 9. Headless ImGui draw verification across all LookPreset states & narrow widths (0 ImGui stack imbalances)
            string[] inspectorLookStates =
            {
                string.Empty,
                "assets/looks/night.look.json",
                "external_looks/legacy.look.json",
                "assets/looks/deleted_missing.look.json",
            };
            float[] inspectorWidths = { 400f, 240f, 200f };
            ImGuiContextPtr inspCtx = ImGui.CreateContext();
            try
            {
                ImGui.SetCurrentContext(inspCtx);
                ImGuiSdl3Input.ConfigureContext();
                ImGuiIOPtr io = ImGui.GetIO();
                for (int w = 0; w < inspectorWidths.Length; w++)
                {
                    float inspW = inspectorWidths[w];
                    for (int s = 0; s < inspectorLookStates.Length; s++)
                    {
                        lv.ActiveScene.Doc.LookPresetPath = inspectorLookStates[s];
                        lv.InvalidateLookResolutionCache();
                        io.DisplaySize = new Vector2(1280f, 720f);
                        io.DeltaTime = 1f / 60f;
                        ImGui.NewFrame();
                        ImGui.SetNextWindowPos(new Vector2(820f, 40f), ImGuiCond.Always);
                        ImGui.SetNextWindowSize(new Vector2(inspW, 620f), ImGuiCond.Always);
                        if (ImGui.Begin(EditorPanels.Inspector))
                        {
                            ImGui.PushID((int)lv.ActiveScene.RuntimeSceneId.Raw);
                            ImGui.GetStateStorage().SetBool(ImGui.GetID("InspLevelDoc"), true);
                            ImGui.PopID();
                        }

                        ImGui.End();
                        _ = lv.DrawInspectorPanel(ref world, lookApp._console, lookApp._assetBrowser.LookAssets, lookApp._assetBrowser.Revision);
                        ImGui.Render();
                    }
                }
            }
            finally
            {
                ImGui.DestroyContext(inspCtx);
                EditorTheme.ResetFontRefs();
            }
        }
        finally
        {
            lookApp._levelWorkspace.Dispose(ref world, ref alloc);
            lookApp._uiWorkspace.Dispose();
            lookApp._stageAssets.UnloadProjectAssets(ref world);
            lookApp._playController.Dispose();
            lookApp._packController.Dispose();
        }
    }

    private static void RunAssetKeyParitySelfTest(
        string tempDir,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        long liveBeforeParity = NativeMemoryTracker.LiveBytes;

        string projDir = Path.Combine(tempDir, "asset_parity_proj");
        string rawCommonDir = Path.Combine(projDir, "raw_assets", "common");
        string uiRawDir = Path.Combine(rawCommonDir, "ui");
        string vfxRawDir = Path.Combine(rawCommonDir, "vfx");
        string texRawDir = Path.Combine(rawCommonDir, "textures");
        string partsRawDir = Path.Combine(rawCommonDir, "parts");
        string rigsRawDir = Path.Combine(rawCommonDir, "rigs");
        string propsRawDir = Path.Combine(rawCommonDir, "props");
        string fontsRawDir = Path.Combine(rawCommonDir, "fonts");
        string vfxAssetsDir = Path.Combine(projDir, "assets", "vfx");
        string tilemapAssetsDir = Path.Combine(projDir, "assets", "tilemaps");
        string bundlesDir = Path.Combine(projDir, "bundles");

        Directory.CreateDirectory(uiRawDir);
        Directory.CreateDirectory(vfxRawDir);
        Directory.CreateDirectory(texRawDir);
        Directory.CreateDirectory(partsRawDir);
        Directory.CreateDirectory(rigsRawDir);
        Directory.CreateDirectory(propsRawDir);
        Directory.CreateDirectory(fontsRawDir);
        Directory.CreateDirectory(vfxAssetsDir);
        Directory.CreateDirectory(tilemapAssetsDir);
        Directory.CreateDirectory(bundlesDir);

        // Write real valid 16x16 PNGs, GLB, TTF, Rig2D JSON, VFX JSON, Tilemap TMJ, and pack.json
        string panelPng = Path.Combine(uiRawDir, "panel.png");
        string sparkPng = Path.Combine(vfxRawDir, "spark.png");
        string noisePng = Path.Combine(texRawDir, "noise.png");
        string bodyPartPng = Path.Combine(partsRawDir, "body.png");
        string fx0PartPng = Path.Combine(partsRawDir, "fx_0.png");
        string fx1PartPng = Path.Combine(partsRawDir, "fx_1.png");
        WriteSolidTestPng(panelPng, 16, 16, 40, 140, 220, 255);
        WriteSolidTestPng(sparkPng, 16, 16, 255, 200, 60, 255);
        WriteSolidTestPng(noisePng, 16, 16, 180, 180, 180, 255);
        WriteSolidTestPng(bodyPartPng, 16, 16, 90, 220, 110, 255);
        WriteSolidTestPng(fx0PartPng, 16, 16, 255, 90, 90, 255);
        WriteSolidTestPng(fx1PartPng, 16, 16, 255, 180, 90, 255);

        string crateGlbPath = Path.Combine(propsRawDir, "crate.glb");
        byte[] crateGlbBytes = GlbBuilder.BuildGlb(GlbBuilder.CreateBoxSpec(Vec3.One, ColorF.White, metallic: 0.1f, roughness: 0.6f));
        File.WriteAllBytes(crateGlbPath, crateGlbBytes);

        string fontTtfPath = Path.Combine(fontsRawDir, "main.ttf");
        using (Stream? fontStream = typeof(EditorApp).Assembly.GetManifestResourceStream("BringEditor.Fonts.Inter-Regular.ttf"))
        {
            if (fontStream == null)
            {
                throw new InvalidOperationException("Embedded Inter-Regular.ttf resource missing for asset key parity self-test.");
            }

            using var fs = new FileStream(fontTtfPath, FileMode.Create, FileAccess.Write, FileShare.None);
            fontStream.CopyTo(fs);
        }

        string rigJsonPath = Path.Combine(rigsRawDir, "hero.rig2d.json");
        const string HeroRigJson = """
            {
              "name": "hero",
              "pixelsPerUnit": 100,
              "bones": [
                { "name": "root", "x": 0, "y": 0 }
              ],
              "slots": [
                { "name": "body_slot", "bone": "root", "attachment": "body_att" },
                { "name": "fx_slot", "bone": "root", "attachment": "fx_seq" }
              ],
              "skins": {
                "default": {
                  "body_slot": {
                    "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                  },
                  "fx_slot": {
                    "fx_seq": { "type": "sequence", "frames": ["parts/fx_0", "parts/fx_1"], "width": 16, "height": 16, "fps": 12 }
                  }
                }
              },
              "animations": {
                "idle": { "duration": 0.5 }
              }
            }
            """;
        File.WriteAllText(rigJsonPath, HeroRigJson, new UTF8Encoding(false));

        string packJsonPath = Path.Combine(rawCommonDir, "pack.json");
        const string PackJson = """
            {
              "compression": "lz4",
              "sprites": [
                { "path": "ui/panel.png", "name": "hud_panel", "slice": [4, 5, 6, 7], "pivot": [0.25, 0.75] },
                { "path": "textures/noise.png", "name": "tile_noise", "atlas": false, "wrap": true, "nearest": true }
              ],
              "fonts": [
                { "path": "fonts/main.ttf", "name": "game_font", "pixel_size": 48, "atlas_size": 512, "sdf_padding": 6 }
              ]
            }
            """;
        File.WriteAllText(packJsonPath, PackJson, new UTF8Encoding(false));

        string vfxPresetPath = Path.Combine(vfxAssetsDir, "ember.vfx.json");
        VfxPresetData emberPreset = VfxPresetData.Default;
        emberPreset.Name = FixedString64.From("ember");
        emberPreset.SpriteRegionName = FixedString256.From("vfx/spark");
        emberPreset.TextureName = default;
        emberPreset.InitialBurst = 4;
        VfxDataSystem.SaveToFile(vfxPresetPath, in emberPreset, indented: true);

        string tmjPath = Path.Combine(tilemapAssetsDir, "map.tmj");
        const string SimpleTmj = """
            {
              "width": 2,
              "height": 2,
              "tilewidth": 16,
              "tileheight": 16,
              "layers": [
                { "name": "solid", "type": "tilelayer", "width": 2, "height": 2, "data": [1, 1, 0, 1] }
              ]
            }
            """;
        File.WriteAllText(tmjPath, SimpleTmj, new UTF8Encoding(false));

        // Corrupt stale bundles/common.bpack must be ignored when raw_assets/common/ exists
        File.WriteAllBytes(Path.Combine(bundlesDir, "common.bpack"), new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });

        var parityLevelWs = new LevelWorkspace();
        var parityVfxWs = new VfxLookWorkspace();
        var parityUiWs = new UiWorkspace();
        var consoleLog = new EditorConsoleLog();

        try
        {
            // 1. AssetBrowserPanel canonical key emission (honoring pack.json name overrides, atlas:false, slice, pivot)
            var browser = new AssetBrowserPanel();
            browser.SetProjectRoot(projDir);

            ProjectAssetItem? crateItem = null;
            ProjectAssetItem? panelItem = null;
            ProjectAssetItem? sparkItem = null;
            ProjectAssetItem? noiseItem = null;
            ProjectAssetItem? rigItem = null;
            ProjectAssetItem? vfxItem = null;
            ProjectAssetItem? tmjItem = null;

            for (int i = 0; i < browser.Items.Count; i++)
            {
                ProjectAssetItem it = browser.Items[i];
                if (it.RelativePath == "raw_assets/common/props/crate.glb")
                {
                    crateItem = it;
                }
                else if (it.RelativePath == "raw_assets/common/ui/panel.png")
                {
                    panelItem = it;
                }
                else if (it.RelativePath == "raw_assets/common/vfx/spark.png")
                {
                    sparkItem = it;
                }
                else if (it.RelativePath == "raw_assets/common/textures/noise.png")
                {
                    noiseItem = it;
                }
                else if (it.RelativePath == "raw_assets/common/rigs/hero.rig2d.json")
                {
                    rigItem = it;
                }
                else if (it.RelativePath == "assets/vfx/ember.vfx.json")
                {
                    vfxItem = it;
                }
                else if (it.RelativePath == "assets/tilemaps/map.tmj")
                {
                    tmjItem = it;
                }
            }

            if (!crateItem.HasValue || crateItem.Value.CanonicalKey != "props/crate" ||
                !panelItem.HasValue || panelItem.Value.CanonicalKey != "hud_panel" || panelItem.Value.IsStandaloneTexture || !panelItem.Value.HasPackSlice || !panelItem.Value.HasPackPivot ||
                MathF.Abs(panelItem.Value.PackPivot.X - 0.25f) > 1e-3f || MathF.Abs(panelItem.Value.PackPivot.Y - 0.75f) > 1e-3f ||
                !sparkItem.HasValue || sparkItem.Value.CanonicalKey != "vfx/spark" || sparkItem.Value.IsStandaloneTexture ||
                !noiseItem.HasValue || noiseItem.Value.CanonicalKey != "tile_noise" || !noiseItem.Value.IsStandaloneTexture ||
                !rigItem.HasValue || rigItem.Value.CanonicalKey != "rigs/hero" ||
                !vfxItem.HasValue || vfxItem.Value.CanonicalKey != "assets/vfx/ember.vfx.json" ||
                !tmjItem.HasValue || tmjItem.Value.CanonicalKey != "assets/tilemaps/map.tmj")
            {
                throw new InvalidOperationException("AssetBrowserPanel canonical key / pack.json metadata emission mismatch.");
            }

            // 2. Refresh project index and verify stale common.bpack is excluded when raw_assets/common/ exists
            stageAssets.RefreshProjectIndex(projDir, ref world);
            if (stageAssets.ProjectIndex.FallbackBpackPaths.Count != 0)
            {
                throw new InvalidOperationException("FallbackBpackPaths must exclude bundles whose raw_assets/<bundle>/ directory exists.");
            }

            // 3. LevelWorkspace: InsertAssetFromBrowser canonical key emission + 9-slice, Text font, Rig2D part regions, glTF & VFX parity
            parityLevelWs.Initialize(ref world, ref alloc, stageAssets, projDir);
            parityLevelWs.SetActive(ref world, true);
            parityLevelWs.ActiveScene.Doc.NewEmpty("parity_level");

            parityLevelWs.InsertAssetFromBrowser(crateItem.Value, consoleLog);
            parityLevelWs.InsertAssetFromBrowser(panelItem.Value, consoleLog);
            parityLevelWs.InsertAssetFromBrowser(noiseItem.Value, consoleLog);
            parityLevelWs.InsertAssetFromBrowser(rigItem.Value, consoleLog);
            parityLevelWs.InsertAssetFromBrowser(vfxItem.Value, consoleLog);
            parityLevelWs.InsertAssetFromBrowser(tmjItem.Value, consoleLog);

            LevelObjectData textObj = LevelObjectData.Default;
            textObj.Id = StringId.Hash("title_text");
            textObj.Name = FixedString64.From("TitleText");
            textObj.Kind = LevelObjectKind.Text;
            textObj.AssetName = FixedString256.From("game_font");
            textObj.TextContent = FixedString256.From("Parity OK");
            parityLevelWs.ActiveScene.Doc.Objects.Add(textObj);
            parityLevelWs.MarkSceneDirty();

            if (parityLevelWs.ActiveScene.Doc.Objects[0].AssetName.ToString() != "props/crate" ||
                parityLevelWs.ActiveScene.Doc.Objects[1].AssetName.ToString() != "hud_panel" ||
                parityLevelWs.ActiveScene.Doc.Objects[1].SpriteDrawMode != SpriteDrawMode.Sliced ||
                MathF.Abs(parityLevelWs.ActiveScene.Doc.Objects[1].SpritePivot.X - 0.25f) > 1e-3f ||
                parityLevelWs.ActiveScene.Doc.Objects[2].AssetName.ToString() != "tile_noise" ||
                parityLevelWs.ActiveScene.Doc.Objects[3].Kind != LevelObjectKind.Rig2D ||
                parityLevelWs.ActiveScene.Doc.Objects[3].AssetName.ToString() != "rigs/hero" ||
                !parityLevelWs.ActiveScene.Doc.Objects[3].Name.ToString().StartsWith("hero_", StringComparison.Ordinal) ||
                parityLevelWs.ActiveScene.Doc.Objects[4].AssetName.ToString() != "assets/vfx/ember.vfx.json" ||
                parityLevelWs.ActiveScene.Doc.Objects[5].AssetName.ToString() != "assets/tilemaps/map.tmj")
            {
                throw new InvalidOperationException("LevelWorkspace.InsertAssetFromBrowser emitted unexpected canonical keys or sprite defaults.");
            }

            parityLevelWs.EnsureSynced(ref world, ref alloc, stageAssets, projDir);

            // Verify GltfModel resolved
            if (!AssetSystem.FindGltf(in world.Assets, StringId.Hash("props/crate")).IsValid)
            {
                throw new InvalidOperationException("LevelWorkspace failed to resolve canonical GltfModel 'props/crate'.");
            }

            // Verify 9-slice SpriteRegionData & spawned SpriteData preserve slice borders + pivot
            if (!AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("hud_panel"), out SpriteRegionData hudRegion) ||
                !hudRegion.AtlasTexture.IsValid ||
                hudRegion.AtlasTexture == stageAssets.WhiteTexture ||
                MathF.Abs(hudRegion.SliceBorders.X - 4f) > 1e-3f ||
                MathF.Abs(hudRegion.SliceBorders.Y - 5f) > 1e-3f ||
                MathF.Abs(hudRegion.SliceBorders.Z - 6f) > 1e-3f ||
                MathF.Abs(hudRegion.SliceBorders.W - 7f) > 1e-3f ||
                MathF.Abs(hudRegion.Pivot.X - 0.25f) > 1e-3f ||
                MathF.Abs(hudRegion.Pivot.Y - 0.75f) > 1e-3f)
            {
                throw new InvalidOperationException("LevelWorkspace failed to register 9-slice SpriteRegionData for 'hud_panel'.");
            }

            EntityId panelEnt = parityLevelWs.ActiveScene.ObjectEntities[1];
            bool foundSlicedLevelSprite = false;
            for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
            {
                ref readonly SpriteData sp = ref world.RenderComponents.Sprites[i];
                if (sp.Entity == panelEnt)
                {
                    foundSlicedLevelSprite = sp.Texture == hudRegion.AtlasTexture &&
                                             sp.DrawMode == SpriteDrawMode.Sliced &&
                                             MathF.Abs(sp.SliceBorders.X - 4f) <= 1e-3f &&
                                             MathF.Abs(sp.SliceBorders.W - 7f) <= 1e-3f;
                    break;
                }
            }

            if (!foundSlicedLevelSprite)
            {
                throw new InvalidOperationException("Spawned Level SpriteData did not preserve 9-slice borders or atlas texture.");
            }

            // Verify standalone ("atlas": false) texture is NOT registered as SpriteRegionData, IS registered as TextureHandle with wrap+nearest
            if (AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("tile_noise"), out _))
            {
                throw new InvalidOperationException("Standalone texture 'tile_noise' (atlas:false) must not register as SpriteRegionData.");
            }

            TextureHandle noiseTexH = AssetSystem.FindTexture(in world.Assets, StringId.Hash("tile_noise"));
            TextureAssetData* noiseTexPtr = AssetSystem.TryGetTexture(in world.Assets, noiseTexH);
            if (!noiseTexH.IsValid || noiseTexPtr == null || noiseTexPtr->ClampEdge != 0 || noiseTexPtr->NearestFilter != 1)
            {
                throw new InvalidOperationException("Standalone texture 'tile_noise' did not resolve with wrap=true & nearest=true.");
            }

            // Verify Level Text preloaded real project .ttf SDF font
            FontHandle gameFontH = AssetSystem.FindFont(in world.Assets, StringId.Hash("game_font"));
            if (!gameFontH.IsValid || gameFontH == stageAssets.DefaultFont)
            {
                throw new InvalidOperationException("LevelWorkspace failed to preload project .ttf font 'game_font'.");
            }

            EntityId textEnt = parityLevelWs.ActiveScene.ObjectEntities[6];
            bool foundCustomLevelTextFont = false;
            for (int i = 0; i < world.RenderComponents.TextCount; i++)
            {
                ref readonly TextData td = ref world.RenderComponents.Texts[i];
                if (td.Entity == textEnt)
                {
                    foundCustomLevelTextFont = td.Font == gameFontH;
                    break;
                }
            }

            if (!foundCustomLevelTextFont)
            {
                throw new InvalidOperationException("Spawned Level TextData fell back to DefaultFont instead of using 'game_font'.");
            }

            // Verify Rig2D loaded AND registered real attachment + sequence SpriteRegionData (not white silhouettes)
            if (!Rig2DSystem.FindAsset(in world.Rigs, StringId.Hash("rigs/hero")).IsValid ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/body"), out SpriteRegionData bodyReg) ||
                !bodyReg.AtlasTexture.IsValid || bodyReg.AtlasTexture == stageAssets.WhiteTexture ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/fx_0"), out SpriteRegionData fx0Reg) ||
                !fx0Reg.AtlasTexture.IsValid || fx0Reg.AtlasTexture == stageAssets.WhiteTexture ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/fx_1"), out SpriteRegionData fx1Reg) ||
                !fx1Reg.AtlasTexture.IsValid || fx1Reg.AtlasTexture == stageAssets.WhiteTexture)
            {
                throw new InvalidOperationException("Rig2D 'rigs/hero' failed to register real attachment or sequence part SpriteRegionData.");
            }

            // Verify Level ParticleEmitter referencing assets/vfx/ember.vfx.json resolved SpriteRegionName "vfx/spark"
            if (!AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("vfx/spark"), out SpriteRegionData sparkReg) ||
                !sparkReg.AtlasTexture.IsValid)
            {
                throw new InvalidOperationException("Level ParticleEmitter '.vfx.json' failed to preload SpriteRegionName 'vfx/spark'.");
            }

            EntityId vfxEnt = parityLevelWs.ActiveScene.ObjectEntities[4];
            bool foundLevelVfxTex = false;
            for (int e = 0; e < world.Particles.EmitterCapacity; e++)
            {
                if (world.Particles.EmitterAlive[e] != 0 && world.Particles.Emitters[e].FollowEntity == vfxEnt)
                {
                    foundLevelVfxTex = world.Particles.Emitters[e].Texture == sparkReg.AtlasTexture;
                    break;
                }
            }

            if (!foundLevelVfxTex)
            {
                throw new InvalidOperationException("Level ParticleEmitter did not bind 'vfx/spark' SpriteRegionData texture.");
            }

            // Verify case-sensitive canonical key parity (wrong casing must NOT match runtime StringId)
            if (stageAssets.TryEnsureProjectSpriteRegionLoaded(projDir, "HUD_PANEL", ref world, ref alloc))
            {
                throw new InvalidOperationException("Canonical sprite region key lookup must be case-sensitive to match runtime StringId.Hash.");
            }

            // 4. Live pack.json slice/pivot update on RefreshProjectIndex(projDir, ref world)
            if (!SpriteSliceEditor.TrySaveSpriteMetaToPackJson(packJsonPath, "ui/panel.png", "hud_panel", new Vec4(2f, 3f, 4f, 5f), new Vec2(0.5f, 0.0f), savePivot: true, out string sliceErr))
            {
                throw new InvalidOperationException($"Failed to update pack.json for live slice refresh test: {sliceErr}");
            }

            stageAssets.RefreshProjectIndex(projDir, ref world);
            if (!AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("hud_panel"), out SpriteRegionData updatedHudReg) ||
                MathF.Abs(updatedHudReg.SliceBorders.X - 2f) > 1e-3f ||
                MathF.Abs(updatedHudReg.SliceBorders.W - 5f) > 1e-3f ||
                MathF.Abs(updatedHudReg.Pivot.Y - 0.0f) > 1e-3f)
            {
                throw new InvalidOperationException("RefreshProjectIndex did not synchronize updated pack.json slice borders & pivot to live SpriteRegionData.");
            }

            // 5. UiWorkspace: 9-slice Container, Image region, and custom .ttf Font resolution
            parityUiWs.Initialize(ref world, ref alloc, stageAssets, projDir);
            parityUiWs.SetActive(ref world, true);
            parityUiWs.Doc.Nodes.Clear();

            UiStyle panelStyle = UiStyle.DefaultPanel();
            panelStyle.Width = UiSize.Fixed(300f);
            panelStyle.Height = UiSize.Fixed(180f);
            parityUiWs.Doc.Nodes.Add(new UiLayoutNodeData
            {
                Id = StringId.Hash("hud_root"),
                IdText = FixedString64.From("hud_root"),
                Name = FixedString64.From("HudRoot"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                AtlasRegionName = FixedString256.From("hud_panel"),
                Style = panelStyle,
                Visible = 1,
            });

            UiStyle imgStyle = UiStyle.DefaultContainer();
            imgStyle.Width = UiSize.Fixed(48f);
            imgStyle.Height = UiSize.Fixed(48f);
            parityUiWs.Doc.Nodes.Add(new UiLayoutNodeData
            {
                Id = StringId.Hash("spark_icon"),
                IdText = FixedString64.From("spark_icon"),
                Name = FixedString64.From("SparkIcon"),
                ParentIndex = 0,
                Kind = UiNodeKind.Image,
                AtlasRegionName = FixedString256.From("vfx/spark"),
                Style = imgStyle,
                Visible = 1,
            });

            UiStyle lblStyle = UiStyle.DefaultLabel(default, 0.5f);
            parityUiWs.Doc.Nodes.Add(new UiLayoutNodeData
            {
                Id = StringId.Hash("hud_title"),
                IdText = FixedString64.From("hud_title"),
                Name = FixedString64.From("HudTitle"),
                ParentIndex = 0,
                Kind = UiNodeKind.Label,
                Text = FixedString256.From("Bring UI"),
                FontName = FixedString256.From("game_font"),
                Style = lblStyle,
                Visible = 1,
            });
            parityUiWs.MarkLayoutDirty();

            InputState uiInput = default;
            parityUiWs.StepHeadlessLayout(ref world, ref alloc, in uiInput, 1f / 60f, projDir);

            bool uiPanelResolved = false;
            bool uiImageResolved = false;
            for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
            {
                ref readonly SpriteData sp = ref world.RenderComponents.Sprites[i];
                if ((sp.LayerMask & (1u << 31)) == 0u || sp.Visible == 0)
                {
                    continue;
                }

                if (sp.Texture == updatedHudReg.AtlasTexture &&
                    sp.DrawMode == SpriteDrawMode.Sliced &&
                    MathF.Abs(sp.SliceBorders.X - 2f) <= 1e-3f &&
                    MathF.Abs(sp.SliceBorders.W - 5f) <= 1e-3f)
                {
                    uiPanelResolved = true;
                }

                if (sp.Texture == sparkReg.AtlasTexture)
                {
                    uiImageResolved = true;
                }
            }

            bool uiFontResolved = false;
            for (int i = 0; i < world.RenderComponents.TextCount; i++)
            {
                ref readonly TextData td = ref world.RenderComponents.Texts[i];
                if ((td.LayerMask & (1u << 31)) != 0u && td.Visible != 0 && td.Font == gameFontH)
                {
                    uiFontResolved = true;
                    break;
                }
            }

            if (!uiPanelResolved || !uiImageResolved || !uiFontResolved)
            {
                throw new InvalidOperationException($"UiWorkspace failed to resolve project assets (panel9Slice={uiPanelResolved}, image={uiImageResolved}, font={uiFontResolved}).");
            }

            // 6. VfxLookWorkspace: browser assignment sets SpriteRegionName for atlased sprites & TextureName for standalone
            parityVfxWs.Initialize(ref world, ref alloc, stageAssets);
            parityVfxWs.SetActive(ref world, true);

            parityVfxWs.AssignTextureFromBrowser(sparkItem.Value, ref world, projDir, ref alloc, stageAssets);
            ParticleEmitterData* vfxEmAtlased = ParticleSystem.TryGetEmitter(in world.Particles, parityVfxWs.Emitter);
            if (parityVfxWs.VfxDoc.Preset.SpriteRegionName.ToString() != "vfx/spark" ||
                parityVfxWs.VfxDoc.Preset.TextureName.Length != 0 ||
                vfxEmAtlased == null ||
                vfxEmAtlased->Texture != sparkReg.AtlasTexture)
            {
                throw new InvalidOperationException("VfxLookWorkspace.AssignTextureFromBrowser failed for atlased sprite 'vfx/spark'.");
            }

            parityVfxWs.AssignTextureFromBrowser(noiseItem.Value, ref world, projDir, ref alloc, stageAssets);
            ParticleEmitterData* vfxEmStandalone = ParticleSystem.TryGetEmitter(in world.Particles, parityVfxWs.Emitter);
            if (parityVfxWs.VfxDoc.Preset.TextureName.ToString() != "tile_noise" ||
                parityVfxWs.VfxDoc.Preset.SpriteRegionName.Length != 0 ||
                vfxEmStandalone == null ||
                vfxEmStandalone->Texture != noiseTexH)
            {
                throw new InvalidOperationException("VfxLookWorkspace.AssignTextureFromBrowser failed for standalone texture 'tile_noise'.");
            }

            // String overload also resolves raw_assets path -> canonical SpriteRegionName
            parityVfxWs.AssignTextureFromBrowser("raw_assets/common/vfx/spark.png", ref world, projDir, ref alloc, stageAssets);
            if (parityVfxWs.VfxDoc.Preset.SpriteRegionName.ToString() != "vfx/spark" ||
                parityVfxWs.VfxDoc.Preset.TextureName.Length != 0)
            {
                throw new InvalidOperationException("VfxLookWorkspace string AssignTextureFromBrowser did not normalize raw_assets path to canonical SpriteRegionName.");
            }

            // 7. Legacy raw_assets/... path fallback across Gltf, Sprite (with pack.json slice!), Font, Rig2D, and Texture
            if (!stageAssets.TryEnsureProjectGltfLoaded(projDir, "raw_assets/common/props/crate.glb", ref world, ref alloc) ||
                !AssetSystem.FindGltf(in world.Assets, StringId.Hash("raw_assets/common/props/crate.glb")).IsValid)
            {
                throw new InvalidOperationException("Legacy raw_assets Gltf fallback failed.");
            }

            if (!stageAssets.TryEnsureProjectSpriteLoaded(projDir, "raw_assets/common/ui/panel.png", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("raw_assets/common/ui/panel.png"), out SpriteRegionData legacyPanelReg) ||
                MathF.Abs(legacyPanelReg.SliceBorders.X - 2f) > 1e-3f)
            {
                throw new InvalidOperationException("Legacy raw_assets Sprite fallback failed or dropped pack.json slice borders.");
            }

            if (!stageAssets.TryEnsureProjectFontLoaded(projDir, "raw_assets/common/fonts/main.ttf", ref world, ref alloc) ||
                !AssetSystem.FindFont(in world.Assets, StringId.Hash("raw_assets/common/fonts/main.ttf")).IsValid)
            {
                throw new InvalidOperationException("Legacy raw_assets Font fallback failed.");
            }

            if (!stageAssets.TryEnsureProjectRig2DLoaded(projDir, "raw_assets/common/rigs/hero.rig2d.json", ref world, ref alloc) ||
                !Rig2DSystem.FindAsset(in world.Rigs, StringId.Hash("raw_assets/common/rigs/hero.rig2d.json")).IsValid)
            {
                throw new InvalidOperationException("Legacy raw_assets Rig2D fallback failed.");
            }

            // Strict atlased-vs-standalone split (P1-2): canonical atlased key must NOT register in TextureByName
            if (stageAssets.TryEnsureProjectTextureLoaded(projDir, "hud_panel", ref world, ref alloc) ||
                AssetSystem.FindTexture(in world.Assets, StringId.Hash("hud_panel")).IsValid)
            {
                throw new InvalidOperationException("TryEnsureProjectTextureLoaded must reject canonical key of atlased sprite 'hud_panel'.");
            }

            // Legacy raw_assets/... path fallback still works for TextureName when matched via path
            if (!stageAssets.TryEnsureProjectTextureLoaded(projDir, "raw_assets/common/vfx/spark.png", ref world, ref alloc) ||
                !AssetSystem.FindTexture(in world.Assets, StringId.Hash("raw_assets/common/vfx/spark.png")).IsValid)
            {
                throw new InvalidOperationException("Legacy raw_assets Texture fallback failed.");
            }

            // 8. Single-root raw_assets/pack.json mode
            string singleRootProj = Path.Combine(tempDir, "single_root_pack_proj");
            string singleRawDir = Path.Combine(singleRootProj, "raw_assets");
            Directory.CreateDirectory(singleRawDir);
            WriteSolidTestPng(Path.Combine(singleRawDir, "icon.png"), 8, 8, 255, 255, 255, 255);
            File.WriteAllText(Path.Combine(singleRawDir, "pack.json"), "{\"sprites\":[{\"path\":\"icon.png\",\"name\":\"star_icon\"}]}\n");
            var singleBrowser = new AssetBrowserPanel();
            singleBrowser.SetProjectRoot(singleRootProj);
            if (singleBrowser.Items.Count != 1 || singleBrowser.Items[0].CanonicalKey != "star_icon")
            {
                throw new InvalidOperationException($"Single-root raw_assets/pack.json canonical key mismatch (count={singleBrowser.Items.Count}).");
            }

            // 9. Cross-OS & Path-Safety Guards (P0-2: backslash norm, \0, leading '\', UNC, .. escape, external abs, CWD bleed)
            string outsideSecret = Path.Combine(tempDir, "outside_secret.png");
            WriteSolidTestPng(outsideSecret, 8, 8, 255, 0, 255, 255);

            string? backslashResolved = PreviewStageAssets.ResolveAssetFilePath(projDir, "raw_assets\\common\\ui\\panel.png");
            if (backslashResolved == null || !AreSameFilePath(backslashResolved, panelPng))
            {
                throw new InvalidOperationException("ResolveAssetFilePath failed to normalize backslash separators cross-OS.");
            }

            string leadingBackslashProj = "\\" + projDir.TrimStart('\\', '/') + "\\raw_assets\\common\\ui\\panel.png";
            string uncProjPath = "\\\\" + projDir.TrimStart('\\', '/') + "\\raw_assets\\common\\ui\\panel.png";
            if (PreviewStageAssets.ResolveAssetFilePath(projDir, "raw_assets/common/ui/panel.png\0") != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "../outside_secret.png") != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "raw_assets/../../outside_secret.png") != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, outsideSecret) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "\\raw_assets\\common\\ui\\panel.png", allowExternalAbsolute: false) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "\\raw_assets\\common\\ui\\panel.png", allowExternalAbsolute: true) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, leadingBackslashProj, allowExternalAbsolute: false) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, leadingBackslashProj, allowExternalAbsolute: true) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "\\\\server\\share\\a.png", allowExternalAbsolute: false) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "\\\\server\\share\\a.png", allowExternalAbsolute: true) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "//server/share/a.png", allowExternalAbsolute: false) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "//server/share/a.png", allowExternalAbsolute: true) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, uncProjPath, allowExternalAbsolute: false) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, uncProjPath, allowExternalAbsolute: true) != null ||
                PreviewStageAssets.ResolveAssetFilePath(projDir, "C:raw_assets/common/ui/panel.png") != null ||
                PreviewStageAssets.ResolveAssetFilePath(string.Empty, "raw_assets/common/ui/panel.png") != null)
            {
                throw new InvalidOperationException("ResolveAssetFilePath accepted an unsafe, UNC, leading-backslash, or escaping path.");
            }

            string cwdBleedDir = Path.Combine(tempDir, "parity_cwd_bleed");
            Directory.CreateDirectory(cwdBleedDir);
            WriteSolidTestPng(Path.Combine(cwdBleedDir, "cwd_only.png"), 8, 8, 10, 20, 30, 255);
            string prevCwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(cwdBleedDir);
                if (PreviewStageAssets.ResolveAssetFilePath(projDir, "cwd_only.png") != null ||
                    stageAssets.TryEnsureProjectTextureLoaded(projDir, "cwd_only.png", ref world, ref alloc))
                {
                    throw new InvalidOperationException("PreviewStageAssets allowed CWD cross-project bleed.");
                }
            }
            finally
            {
                Directory.SetCurrentDirectory(prevCwd);
            }

            // 10. Compiled bundles/*.bpack fallback when raw sources are absent + clean project switch unload
            string bpackOnlyProj = Path.Combine(tempDir, "bpack_only_proj");
            string bpackOutPath = Path.Combine(bpackOnlyProj, "bundles", "common.bpack");
            _ = AssetPackBuilder.BuildPackFromDirectory(
                rawCommonDir,
                bpackOutPath,
                compression: PackCompressionMode.Lz4,
                atlasCompression: TextureCompressionPolicy.None,
                gltfTextureCompression: TextureCompressionPolicy.None);

            stageAssets.RefreshProjectIndex(bpackOnlyProj, ref world);
            if (stageAssets.ProjectIndex.FallbackBpackPaths.Count != 1 ||
                AssetSystem.FindGltf(in world.Assets, StringId.Hash("raw_assets/common/props/crate.glb")).IsValid)
            {
                throw new InvalidOperationException("Switching project root did not unload previous project assets or index fallback .bpack.");
            }

            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(bpackOnlyProj, "hud_panel", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("hud_panel"), out SpriteRegionData packedHudReg) ||
                MathF.Abs(packedHudReg.SliceBorders.X - 2f) > 1e-3f ||
                !stageAssets.TryEnsureProjectTextureLoaded(bpackOnlyProj, "tile_noise", ref world, ref alloc) ||
                !stageAssets.TryEnsureProjectGltfLoaded(bpackOnlyProj, "props/crate", ref world, ref alloc) ||
                !stageAssets.TryEnsureProjectFontLoaded(bpackOnlyProj, "game_font", ref world, ref alloc) ||
                !stageAssets.TryEnsureProjectRig2DLoaded(bpackOnlyProj, "rigs/hero", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/body"), out _))
            {
                throw new InvalidOperationException("Raw-absent bundles/*.bpack fallback failed to resolve packed runtime assets.");
            }

            // 10b. P2-1: Missing key lookup via 3-arg UiWorkspace.StepHeadlessLayout after fallback .bpack load allocates 0 persistent bytes
            parityUiWs.SetProjectRoot(bpackOnlyProj);
            parityUiWs.Doc.Nodes.Clear();
            UiStyle missingImgStyle = UiStyle.DefaultContainer();
            missingImgStyle.Width = UiSize.Fixed(32f);
            missingImgStyle.Height = UiSize.Fixed(32f);
            parityUiWs.Doc.Nodes.Add(new UiLayoutNodeData
            {
                Id = StringId.Hash("missing_img_node"),
                IdText = FixedString64.From("missing_img_node"),
                Name = FixedString64.From("MissingImg"),
                ParentIndex = -1,
                Kind = UiNodeKind.Image,
                AtlasRegionName = FixedString256.From("nonexistent_ui_region_key"),
                Style = missingImgStyle,
                Visible = 1,
            });
            UiStyle missingLblStyle = UiStyle.DefaultLabel(default, 0.5f);
            parityUiWs.Doc.Nodes.Add(new UiLayoutNodeData
            {
                Id = StringId.Hash("missing_lbl_node"),
                IdText = FixedString64.From("missing_lbl_node"),
                Name = FixedString64.From("MissingLbl"),
                ParentIndex = -1,
                Kind = UiNodeKind.Label,
                Text = FixedString256.From("Fallback"),
                FontName = FixedString256.From("nonexistent_ui_font_key"),
                Style = missingLblStyle,
                Visible = 1,
            });
            parityUiWs.MarkLayoutDirty();
            long liveBeforeMissingLookup = NativeMemoryTracker.LiveBytes;
            parityUiWs.StepHeadlessLayout(ref world, in uiInput, 1f / 60f);
            long liveAfterMissingLookup = NativeMemoryTracker.LiveBytes;
            if (liveAfterMissingLookup != liveBeforeMissingLookup)
            {
                throw new InvalidOperationException($"Missing UI key lookup after fallback .bpack load allocated persistent bytes (before={liveBeforeMissingLookup}, after={liveAfterMissingLookup}).");
            }

            // 11. P0-1: Project-switch via no-world ResolveSpriteAssignment & 1-arg RefreshProjectIndex must not poison or leak
            string projA = Path.Combine(tempDir, "switch_proj_a");
            string projB = Path.Combine(tempDir, "switch_proj_b");
            string projARaw = Path.Combine(projA, "raw_assets", "common");
            string projBRaw = Path.Combine(projB, "raw_assets", "common");
            Directory.CreateDirectory(projARaw);
            Directory.CreateDirectory(projBRaw);
            WriteSolidTestPng(Path.Combine(projARaw, "panel.png"), 12, 12, 200, 40, 40, 255);
            WriteSolidTestPng(Path.Combine(projARaw, "only_a.png"), 8, 8, 10, 20, 30, 255);
            File.WriteAllText(Path.Combine(projARaw, "pack.json"), "{\"sprites\":[{\"path\":\"panel.png\",\"name\":\"hud_panel\",\"slice\":[1,2,3,4]}]}\n");
            WriteSolidTestPng(Path.Combine(projBRaw, "panel.png"), 24, 24, 40, 200, 40, 255);
            File.WriteAllText(Path.Combine(projBRaw, "pack.json"), "{\"sprites\":[{\"path\":\"panel.png\",\"name\":\"hud_panel\",\"slice\":[7,8,9,10]}]}\n");

            stageAssets.UnloadProjectAssets(ref world);
            long liveBeforeSwitchTest = NativeMemoryTracker.LiveBytes;
            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(projA, "hud_panel", ref world, ref alloc) ||
                !stageAssets.TryEnsureProjectSpriteRegionLoaded(projA, "only_a", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("hud_panel"), out SpriteRegionData regA) ||
                MathF.Abs(regA.PixelSize.X - 12f) > 1e-3f)
            {
                throw new InvalidOperationException("P0-1 setup failed to load Project A assets.");
            }

            // Call no-world ResolveSpriteAssignment against Project B, then load colliding key from Project B
            stageAssets.ResolveSpriteAssignment(projB, "raw_assets/common/panel.png", out string resolvedBKey, out bool resolvedBStandalone);
            if (resolvedBKey != "hud_panel" || resolvedBStandalone)
            {
                throw new InvalidOperationException("ResolveSpriteAssignment failed for Project B.");
            }

            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(projB, "hud_panel", ref world, ref alloc) ||
                AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("only_a"), out _) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("hud_panel"), out SpriteRegionData regB) ||
                MathF.Abs(regB.PixelSize.X - 24f) > 1e-3f ||
                MathF.Abs(regB.SliceBorders.X - 7f) > 1e-3f)
            {
                throw new InvalidOperationException("P0-1 regression: ResolveSpriteAssignment(projB) left Project A assets loaded / poisoned 'hud_panel'.");
            }

            // Also verify 1-arg RefreshProjectIndex(projA) followed by ref-world load of projA unloads Project B cleanly
            stageAssets.RefreshProjectIndex(projA);
            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(projA, "hud_panel", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("hud_panel"), out SpriteRegionData regA2) ||
                MathF.Abs(regA2.PixelSize.X - 12f) > 1e-3f)
            {
                throw new InvalidOperationException("P0-1 regression: 1-arg RefreshProjectIndex(projA) failed to unload Project B before loading Project A.");
            }

            stageAssets.UnloadProjectAssets(ref world);
            if (NativeMemoryTracker.LiveBytes != liveBeforeSwitchTest)
            {
                throw new InvalidOperationException("P0-1 regression: project-switch sequence leaked native memory.");
            }

            // 12. P1-1: Same-project refresh on atlas:false <-> true, pack.json rename, .png & .bpack disk update, and PollPackAndPendingPlay
            string reloadProj = Path.Combine(tempDir, "reload_parity_proj");
            string reloadRaw = Path.Combine(reloadProj, "raw_assets", "common");
            Directory.CreateDirectory(reloadRaw);
            string reloadPng = Path.Combine(reloadRaw, "tile.png");
            string reloadPack = Path.Combine(reloadRaw, "pack.json");
            WriteSolidTestPng(reloadPng, 16, 16, 100, 150, 200, 255);
            File.WriteAllText(reloadPack, "{\"sprites\":[{\"path\":\"tile.png\",\"name\":\"tile_a\",\"atlas\":false,\"wrap\":true,\"nearest\":true}]}\n");

            long liveBeforeReloadTest = NativeMemoryTracker.LiveBytes;
            if (!stageAssets.TryEnsureProjectTextureLoaded(reloadProj, "tile_a", ref world, ref alloc) ||
                !AssetSystem.FindTexture(in world.Assets, StringId.Hash("tile_a")).IsValid)
            {
                throw new InvalidOperationException("P1-1 setup failed to load initial standalone texture 'tile_a'.");
            }

            // Flip atlas:false -> atlas:true and refresh (default reloadLoadedAssets:false detects structural change)
            File.WriteAllText(reloadPack, "{\"sprites\":[{\"path\":\"tile.png\",\"name\":\"tile_a\",\"atlas\":true,\"slice\":[2,2,2,2]}]}\n");
            stageAssets.RefreshProjectIndex(reloadProj, ref world);
            if (AssetSystem.FindTexture(in world.Assets, StringId.Hash("tile_a")).IsValid ||
                !stageAssets.TryEnsureProjectSpriteRegionLoaded(reloadProj, "tile_a", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("tile_a"), out SpriteRegionData flippedRegion) ||
                MathF.Abs(flippedRegion.SliceBorders.X - 2f) > 1e-3f)
            {
                throw new InvalidOperationException("P1-1 regression: flipping atlas:false -> true + RefreshProjectIndex did not reload world.Assets.");
            }

            // Rename in pack.json ("tile_a" -> "tile_b") and refresh
            File.WriteAllText(reloadPack, "{\"sprites\":[{\"path\":\"tile.png\",\"name\":\"tile_b\",\"atlas\":true,\"slice\":[3,3,3,3]}]}\n");
            stageAssets.RefreshProjectIndex(reloadProj, ref world);
            if (AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("tile_a"), out _) ||
                !stageAssets.TryEnsureProjectSpriteRegionLoaded(reloadProj, "tile_b", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("tile_b"), out SpriteRegionData renamedReg) ||
                MathF.Abs(renamedReg.SliceBorders.X - 3f) > 1e-3f)
            {
                throw new InvalidOperationException("P1-1 regression: renaming sprite in pack.json + RefreshProjectIndex left stale key.");
            }

            // Overwrite .png on disk (16x16 -> 32x32) and refresh
            WriteSolidTestPng(reloadPng, 32, 32, 220, 60, 60, 255);
            stageAssets.RefreshProjectIndex(reloadProj, ref world, reloadLoadedAssets: true);
            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(reloadProj, "tile_b", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("tile_b"), out SpriteRegionData resizedReg) ||
                MathF.Abs(resizedReg.PixelSize.X - 32f) > 1e-3f)
            {
                throw new InvalidOperationException("P1-1 regression: updating .png on disk + RefreshProjectIndex did not reload updated dimensions.");
            }

            // Rebuild fallback .bpack with a new sprite and verify RefreshProjectIndex invalidates _loadedBpackPaths
            string bpackUpdateProj = Path.Combine(tempDir, "bpack_update_proj");
            string bpackUpdateOut = Path.Combine(bpackUpdateProj, "bundles", "common.bpack");
            _ = AssetPackBuilder.BuildPackFromDirectory(reloadRaw, bpackUpdateOut, PackCompressionMode.Lz4, TextureCompressionPolicy.None, TextureCompressionPolicy.None);
            stageAssets.RefreshProjectIndex(bpackUpdateProj, ref world);
            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(bpackUpdateProj, "tile_b", ref world, ref alloc) ||
                stageAssets.TryEnsureProjectSpriteRegionLoaded(bpackUpdateProj, "extra_bpack_icon", ref world, ref alloc))
            {
                throw new InvalidOperationException("P1-1 .bpack setup mismatch.");
            }

            WriteSolidTestPng(Path.Combine(reloadRaw, "extra_bpack_icon.png"), 16, 16, 40, 255, 180, 255);
            _ = AssetPackBuilder.BuildPackFromDirectory(reloadRaw, bpackUpdateOut, PackCompressionMode.Lz4, TextureCompressionPolicy.None, TextureCompressionPolicy.None);
            stageAssets.RefreshProjectIndex(bpackUpdateProj, ref world, reloadLoadedAssets: true);
            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(bpackUpdateProj, "extra_bpack_icon", ref world, ref alloc))
            {
                throw new InvalidOperationException("P1-1 regression: updating .bpack on disk + RefreshProjectIndex did not reload new .bpack contents.");
            }

            stageAssets.UnloadProjectAssets(ref world);
            if (NativeMemoryTracker.LiveBytes != liveBeforeReloadTest)
            {
                throw new InvalidOperationException("P1-1 regression: same-project reload sequence leaked native memory.");
            }

            // Deterministic zero-sleep PollPackAndPendingPlay verification (invalidates _loadedBpackPaths & marks Level/UI/VFX dirty)
            var packPollApp = new EditorApp(new EditorLaunchOptions { ProjectDir = bpackUpdateProj, Headless = true });
            EngineAllocators packAlloc = EngineAllocators.Create(
                persistentBytes: 12 * 1024 * 1024,
                frameBytes: 1 * 1024 * 1024,
                scratchBytes: 4 * 1024 * 1024,
                dynamicBytes: 1 * 1024 * 1024);
            EngineWorld packWorld = default;
            try
            {
                packWorld = EngineWorld.Create(ref packAlloc.Persistent, maxEntities: 256, maxParticles: 512);
                packPollApp._stageAssets.Initialize(ref packWorld, ref packAlloc);
                packPollApp._stageAssets.RefreshProjectIndex(bpackUpdateProj, ref packWorld);
                if (!packPollApp._stageAssets.TryEnsureProjectSpriteRegionLoaded(bpackUpdateProj, "tile_b", ref packWorld, ref packAlloc))
                {
                    throw new InvalidOperationException("P1-1 PollPackAndPendingPlay setup failed to load 'tile_b'.");
                }

                int revBeforePack = packPollApp._stageAssets.IndexRevision;
                packPollApp._levelWorkspace.Initialize(ref packWorld, ref packAlloc, packPollApp._stageAssets, bpackUpdateProj);
                packPollApp._levelWorkspace.EnsureSynced(ref packWorld, ref packAlloc, packPollApp._stageAssets, bpackUpdateProj);
                packPollApp._uiWorkspace.Initialize(ref packWorld, ref packAlloc, packPollApp._stageAssets, bpackUpdateProj);
                packPollApp._uiWorkspace.PreloadReferencedAssets(ref packWorld, ref packAlloc, bpackUpdateProj);
                packPollApp._vfxWorkspace.Initialize(ref packWorld, ref packAlloc, packPollApp._stageAssets);
                packPollApp._vfxWorkspace.SyncEmitterLive(ref packWorld, bpackUpdateProj, ref packAlloc, packPollApp._stageAssets);

                packPollApp._packController.SimulateCompletionForTest(EditorPackOutcome.Succeeded, anySuccess: true);
                packPollApp.PollPackAndPendingPlay(bpackUpdateProj, ref packWorld, out _);
                if (packPollApp._stageAssets.IndexRevision <= revBeforePack ||
                    AssetSystem.TryFindSpriteRegion(in packWorld.Assets, StringId.Hash("tile_b"), out _) ||
                    !packPollApp._levelWorkspace.IsSceneDirty ||
                    !packPollApp._uiWorkspace.IsAssetsDirty ||
                    !packPollApp._vfxWorkspace.AssetsDirty)
                {
                    throw new InvalidOperationException("P1-1 regression: PollPackAndPendingPlay did not refresh project index, unload stale assets, or mark Level/UI/VFX workspaces dirty.");
                }
            }
            finally
            {
                packPollApp._vfxWorkspace.Dispose(ref packWorld, ref packAlloc);
                packPollApp._levelWorkspace.Dispose(ref packWorld, ref packAlloc);
                packPollApp._uiWorkspace.Dispose();
                packPollApp._stageAssets.Dispose(ref packWorld);
                packPollApp._packController.Dispose();
                packPollApp._playController.Dispose();
                packAlloc.Dispose();
            }

            // 13. P1-2: AssetPackBuilder & EditorPackController parity gaps
            string p12Proj = Path.Combine(tempDir, "p12_parity_proj");
            string p12RawEmpty = Path.Combine(p12Proj, "raw_assets", "empty_b");
            string p12RawReal = Path.Combine(p12Proj, "raw_assets", "main");
            Directory.CreateDirectory(p12RawEmpty);
            Directory.CreateDirectory(p12RawReal);
            string p12EmptyFallbackBpack = Path.Combine(p12Proj, "bundles", "empty_b.bpack");
            _ = AssetPackBuilder.BuildPackFromDirectory(reloadRaw, p12EmptyFallbackBpack, PackCompressionMode.Lz4, TextureCompressionPolicy.None, TextureCompressionPolicy.None);

            // %20 glTF external texture exclusion
            WriteSolidTestPng(Path.Combine(p12RawReal, "my tex.png"), 8, 8, 120, 130, 140, 255);
            File.WriteAllText(
                Path.Combine(p12RawReal, "prop.gltf"),
                "{\"asset\":{\"version\":\"2.0\"},\"images\":[{\"uri\":\"my%20tex.png\"}]}\n");

            // Standalone sprite with "slice" & "pivot" must NOT emit HasPackSlice/HasPackPivot or SpriteDrawMode.Sliced
            WriteSolidTestPng(Path.Combine(p12RawReal, "solo.png"), 16, 16, 200, 100, 50, 255);
            // Atlased sprite with wrap:true, nearest:true must still use atlas defaults (ClampEdge=1, Nearest=0)
            WriteSolidTestPng(Path.Combine(p12RawReal, "atlased_flags.png"), 16, 16, 50, 100, 200, 255);
            // .brig file must be excluded from RigsByKey (AssetPack packs .brig as RawBlob)
            File.WriteAllBytes(Path.Combine(p12RawReal, "raw_blob.brig"), new byte[] { 0x42, 0x52, 0x49, 0x47, 0x01, 0x00, 0x00, 0x00 });
            // Font path matching parity with AssetPack.cs:
            // - extensionless path ("fonts/strict") must NOT match TryFindFontMeta
            // - trimmed / backslash / leading "./" path (" ./fonts\\norm_font.ttf ") MUST normalize and match
            Directory.CreateDirectory(Path.Combine(p12RawReal, "fonts"));
            File.Copy(fontTtfPath, Path.Combine(p12RawReal, "fonts", "strict.ttf"), overwrite: true);
            File.Copy(fontTtfPath, Path.Combine(p12RawReal, "fonts", "norm_font.ttf"), overwrite: true);
            File.WriteAllText(
                Path.Combine(p12RawReal, "pack.json"),
                """
                {
                  "sprites": [
                    { "path": "solo.png", "name": "solo_tex", "atlas": false, "slice": [4, 4, 4, 4], "pivot": [0.1, 0.9] },
                    { "path": "atlased_flags.png", "name": "atlased_flags", "wrap": true, "nearest": true }
                  ],
                  "fonts": [
                    { "path": "fonts/strict", "name": "wrong_no_ext" },
                    { "path": " ./fonts\\norm_font.ttf ", "name": "norm_dot_slash_font" }
                  ]
                }
                """);

            stageAssets.RefreshProjectIndex(p12Proj, ref world);
            if (stageAssets.ProjectIndex.FallbackBpackPaths.Count != 1 ||
                !AreSameFilePath(stageAssets.ProjectIndex.FallbackBpackPaths[0], p12EmptyFallbackBpack))
            {
                throw new InvalidOperationException("P1-2 regression: empty raw_assets/<bundle>/ shadowed bundles/<bundle>.bpack.");
            }

            if (stageAssets.ProjectIndex.SpritesByKey.ContainsKey("my tex"))
            {
                throw new InvalidOperationException("P1-2 regression: %20 URI glTF external texture was not excluded from SpritesByKey.");
            }

            if (stageAssets.ProjectIndex.RigsByKey.ContainsKey("raw_blob"))
            {
                throw new InvalidOperationException("P1-2 regression: .brig file must be excluded from RigsByKey.");
            }

            if (!stageAssets.ProjectIndex.FontsByKey.ContainsKey("fonts/strict") ||
                stageAssets.ProjectIndex.FontsByKey.ContainsKey("wrong_no_ext") ||
                !stageAssets.ProjectIndex.FontsByKey.ContainsKey("norm_dot_slash_font") ||
                stageAssets.ProjectIndex.FontsByKey.ContainsKey("fonts/norm_font"))
            {
                throw new InvalidOperationException("P1-2 regression: TryFindFontMeta / pack.json path matching diverged from AssetPack.cs.");
            }

            // Verify atlased sprite ignores per-sprite wrap/nearest and uses packed atlas defaults
            if (!stageAssets.TryEnsureProjectSpriteRegionLoaded(p12Proj, "atlased_flags", ref world, ref alloc) ||
                !AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("atlased_flags"), out SpriteRegionData atlFlagsReg))
            {
                throw new InvalidOperationException("P1-2 setup failed to load 'atlased_flags'.");
            }

            TextureAssetData* atlFlagsTex = AssetSystem.TryGetTexture(in world.Assets, atlFlagsReg.AtlasTexture);
            if (atlFlagsTex == null || atlFlagsTex->ClampEdge != 1 || atlFlagsTex->NearestFilter != 0)
            {
                throw new InvalidOperationException("P1-2 regression: atlased sprite region did not enforce packed atlas defaults (ClampEdge=1, NearestFilter=0).");
            }

            var p12Browser = new AssetBrowserPanel();
            p12Browser.SetProjectRoot(p12Proj);
            ProjectAssetItem? soloBrowserItem = null;
            for (int i = 0; i < p12Browser.Items.Count; i++)
            {
                if (p12Browser.Items[i].RelativePath == "raw_assets/main/solo.png")
                {
                    soloBrowserItem = p12Browser.Items[i];
                    break;
                }
            }

            if (!soloBrowserItem.HasValue ||
                !soloBrowserItem.Value.IsStandaloneTexture ||
                soloBrowserItem.Value.HasPackSlice ||
                soloBrowserItem.Value.HasPackPivot)
            {
                throw new InvalidOperationException("P1-2 regression: standalone sprite with 'slice'/'pivot' must suppress HasPackSlice and HasPackPivot.");
            }

            int beforeSoloCount = parityLevelWs.ActiveScene.Doc.Objects.Count;
            parityLevelWs.InsertAssetFromBrowser(soloBrowserItem.Value, consoleLog);
            if (parityLevelWs.ActiveScene.Doc.Objects[beforeSoloCount].SpriteDrawMode != SpriteDrawMode.Simple)
            {
                throw new InvalidOperationException("P1-2 regression: standalone sprite with 'slice' was not inserted as SpriteDrawMode.Simple.");
            }

            // 14. P1-3: Rig2D part region parity & loading defects
            string p13Proj = Path.Combine(tempDir, "p13_rig_proj");
            string p13Raw = Path.Combine(p13Proj, "raw_assets", "common");
            string p13RigsDir = Path.Combine(p13Raw, "rigs");
            string p13RigsPartsDir = Path.Combine(p13RigsDir, "parts");
            string p13LegacyDir = Path.Combine(p13Proj, "assets", "legacy_rigs");
            string p13LegacyPartsDir = Path.Combine(p13LegacyDir, "parts");
            Directory.CreateDirectory(p13RigsPartsDir);
            Directory.CreateDirectory(p13LegacyPartsDir);

            // Standalone (atlas:false) part in bundle + nested rigs/parts/sub_only.png that packs as "rigs/parts/sub_only"
            WriteSolidTestPng(Path.Combine(p13Raw, "solo_part.png"), 16, 16, 255, 0, 0, 255);
            WriteSolidTestPng(Path.Combine(p13RigsPartsDir, "sub_only.png"), 16, 16, 0, 255, 0, 255);
            File.WriteAllText(p13Raw + Path.DirectorySeparatorChar + "pack.json", "{\"sprites\":[{\"path\":\"solo_part.png\",\"atlas\":false}]}\n");

            const string BadAliasRigJson = """
                {
                  "name": "bad_alias",
                  "pixelsPerUnit": 100,
                  "bones": [{ "name": "root", "x": 0, "y": 0 }],
                  "slots": [
                    { "name": "s_solo", "bone": "root", "attachment": "a_solo" },
                    { "name": "s_sub", "bone": "root", "attachment": "a_sub" }
                  ],
                  "skins": {
                    "default": {
                      "s_solo": { "a_solo": { "type": "region", "image": "solo_part", "width": 16, "height": 16 } },
                      "s_sub": { "a_sub": { "type": "region", "image": "parts/sub_only", "width": 16, "height": 16 } }
                    }
                  },
                  "animations": { "idle": { "duration": 0.5 } }
                }
                """;
            File.WriteAllText(Path.Combine(p13RigsDir, "bad_alias.rig2d.json"), BadAliasRigJson, new UTF8Encoding(false));

            // Legacy loose rig outside raw_assets/<bundle>/ with type:"none" + image-then-path last-property-wins + fallback .bpack present
            WriteSolidTestPng(Path.Combine(p13LegacyPartsDir, "ignored_none.png"), 16, 16, 80, 80, 80, 255);
            WriteSolidTestPng(Path.Combine(p13LegacyPartsDir, "first.png"), 16, 16, 255, 255, 0, 255);
            WriteSolidTestPng(Path.Combine(p13LegacyPartsDir, "second.png"), 16, 16, 0, 255, 255, 255);
            const string LegacyLooseRigJson = """
                {
                  "name": "loose",
                  "pixelsPerUnit": 100,
                  "bones": [{ "name": "root", "x": 0, "y": 0 }],
                  "slots": [
                    { "name": "s_none", "bone": "root", "attachment": "a_none" },
                    { "name": "s_win", "bone": "root", "attachment": "a_win" }
                  ],
                  "skins": {
                    "default": {
                      "s_none": { "a_none": { "type": "none", "image": "parts/ignored_none", "width": 16, "height": 16 } },
                      "s_win": { "a_win": { "type": "region", "image": "parts/first", "path": "parts/second", "width": 16, "height": 16 } }
                    }
                  },
                  "animations": { "idle": { "duration": 0.5 } }
                }
                """;
            File.WriteAllText(Path.Combine(p13LegacyDir, "loose.rig2d.json"), LegacyLooseRigJson, new UTF8Encoding(false));
            // Raw-absent fallback bundle "extra.bpack" containing "tile_b" — must NOT be loaded when legacy loose rig resolves all parts via Way 2
            string p13FallbackExtraBpack = Path.Combine(p13Proj, "bundles", "extra.bpack");
            _ = AssetPackBuilder.BuildPackFromDirectory(reloadRaw, p13FallbackExtraBpack, PackCompressionMode.Lz4, TextureCompressionPolicy.None, TextureCompressionPolicy.None);

            stageAssets.RefreshProjectIndex(p13Proj, ref world);
            if (!stageAssets.TryEnsureProjectRig2DLoaded(p13Proj, "rigs/bad_alias", ref world, ref alloc))
            {
                throw new InvalidOperationException("P1-3 setup failed to load 'rigs/bad_alias'.");
            }

            if (AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("solo_part"), out _))
            {
                throw new InvalidOperationException("P1-3 regression: atlas:false Rig2D part 'solo_part' was registered as SpriteRegionData.");
            }

            if (AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/sub_only"), out _))
            {
                throw new InvalidOperationException("P1-3 regression: rig inside raw_assets/common/rigs/ falsely aliased rigs/parts/sub_only.png to 'parts/sub_only'.");
            }

            // Now unload (so fallback extra.bpack isn't already loaded from bad_alias) and test legacy loose rig alone
            stageAssets.UnloadProjectAssets(ref world);
            if (!stageAssets.TryEnsureProjectRig2DLoaded(p13Proj, "assets/legacy_rigs/loose.rig2d.json", ref world, ref alloc))
            {
                throw new InvalidOperationException("P1-3 setup failed to load legacy loose rig.");
            }

            if (!AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/second"), out _) ||
                AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/first"), out _) ||
                AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("parts/ignored_none"), out _) ||
                AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash("tile_b"), out _))
            {
                throw new InvalidOperationException("P1-3 regression: legacy loose rig part resolution failed last-property-wins, type:none skip, or unnecessarily loaded fallback .bpack.");
            }

            // 15. P2-2: Cross-bundle duplicate key collision warning logged once per refresh
            string dupProj = Path.Combine(tempDir, "dup_collision_proj");
            string dupBundleA = Path.Combine(dupProj, "raw_assets", "bundle_a");
            string dupBundleB = Path.Combine(dupProj, "raw_assets", "bundle_b");
            Directory.CreateDirectory(dupBundleA);
            Directory.CreateDirectory(dupBundleB);
            WriteSolidTestPng(Path.Combine(dupBundleA, "shared.png"), 8, 8, 255, 0, 0, 255);
            WriteSolidTestPng(Path.Combine(dupBundleB, "shared.png"), 8, 8, 0, 0, 255, 255);

            stageAssets.RefreshProjectIndex(dupProj, ref world);
            var dupLog = new EditorConsoleLog();
            stageAssets.LogPendingIndexWarnings(dupLog);
            stageAssets.LogPendingIndexWarnings(dupLog);
            if (stageAssets.LastIndexWarnings.Count != 1 || dupLog.WarnCount != 1)
            {
                throw new InvalidOperationException($"P2-2 regression: expected 1 cross-bundle collision warning logged once per refresh (warnings={stageAssets.LastIndexWarnings.Count}, logged={dupLog.WarnCount}).");
            }
        }
        finally
        {
            parityLevelWs.Dispose(ref world, ref alloc);
            parityUiWs.Dispose();
            parityVfxWs.Dispose(ref world, ref alloc);
            stageAssets.UnloadProjectAssets(ref world);
        }

        // Verify parityVfxWs cleaned up all SceneId(1,1) stage objects
        if (CountSceneEntities(in world, SceneId.Create(1u, 1u), ref alloc.Scratch) != 0)
        {
            throw new InvalidOperationException("RunAssetKeyParitySelfTest left leaked VfxLookWorkspace SceneId(1,1) entities after teardown.");
        }

        // 16. Zero native memory leaks across project asset loads, switches, .bpack fallback, and unload
        long liveAfterParity = NativeMemoryTracker.LiveBytes;
        if (liveAfterParity != liveBeforeParity)
        {
            throw new InvalidOperationException($"RunAssetKeyParitySelfTest leaked native memory (before={liveBeforeParity}, after={liveAfterParity}).");
        }

        // Built-in procedural PreviewBundle assets must remain intact after UnloadProjectAssets
        if (!AssetSystem.FindTexture(in world.Assets, StringId.Hash(PreviewStageAssets.WhiteTextureName)).IsValid ||
            !AssetSystem.FindFont(in world.Assets, StringId.Hash(PreviewStageAssets.DefaultFontName)).IsValid ||
            !AssetSystem.FindGltf(in world.Assets, StringId.Hash(PreviewStageAssets.PreviewBoxAsset)).IsValid)
        {
            throw new InvalidOperationException("UnloadProjectAssets unexpectedly unloaded PreviewBundle built-in assets.");
        }
    }

    private static void RunHotReloadAndCacheInvalidationSelfTest(string tempDir)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;

        string proj = Path.Combine(tempDir, "wave2_hotreload_proj");
        string scenesDir = Path.Combine(proj, "assets", "scenes");
        string vfxDir = Path.Combine(proj, "assets", "vfx");
        string uiDir = Path.Combine(proj, "assets", "ui");
        string mapsDir = Path.Combine(proj, "assets", "maps");
        string shadersDir = Path.Combine(proj, "assets", "shaders");
        string rawCommonDir = Path.Combine(proj, "raw_assets", "common");
        string rawUiDir = Path.Combine(rawCommonDir, "ui");
        string rawModelsDir = Path.Combine(rawCommonDir, "models");
        string bundlesDir = Path.Combine(proj, "bundles");

        Directory.CreateDirectory(scenesDir);
        Directory.CreateDirectory(vfxDir);
        Directory.CreateDirectory(uiDir);
        Directory.CreateDirectory(mapsDir);
        Directory.CreateDirectory(shadersDir);
        Directory.CreateDirectory(rawUiDir);
        Directory.CreateDirectory(rawModelsDir);
        Directory.CreateDirectory(bundlesDir);

        // 1. IsIgnoredHotReloadPath: temp/swap/backup/partial/OS noise/dotfiles/dotdirs vs real assets
        string[] ignoredCases =
        {
            Path.Combine(scenesDir, "main.blevel.json.tmp"),
            Path.Combine(vfxDir, "fire.vfx.json.1234abcd.tmp"),
            Path.Combine(vfxDir, "fire.vfx.json.bak"),
            Path.Combine(rawUiDir, "panel.png~"),
            Path.Combine(rawUiDir, ".panel.png.swp"),
            Path.Combine(rawUiDir, "panel.png.swp"),
            Path.Combine(rawUiDir, "panel.png.swo"),
            Path.Combine(rawUiDir, "panel.png.part"),
            Path.Combine(rawUiDir, "panel.png.crdownload"),
            Path.Combine(rawUiDir, "panel.png.partial"),
            Path.Combine(rawUiDir, "panel.png.orig"),
            Path.Combine(rawUiDir, "panel.png.lock"),
            Path.Combine(rawUiDir, "panel.png.lck"),
            Path.Combine(rawUiDir, "panel.png.temp"),
            Path.Combine(scenesDir, "#main.blevel.json#"),
            Path.Combine(rawUiDir, "~$sheet.xlsx"),
            Path.Combine(rawUiDir, ".DS_Store"),
            Path.Combine(rawUiDir, "Thumbs.db"),
            Path.Combine(rawUiDir, "Desktop.ini"),
            Path.Combine(rawCommonDir, ".hidden", "secret.png"),
            Path.Combine(proj, "assets", ".vscode", "settings.json"),
            Path.Combine(bundlesDir, "common.bpack"),
            Path.Combine(bundlesDir, "common.bpack.tmp"),
            Path.Combine(scenesDir, "main.blevel.json___jb_tmp___"),
            Path.Combine(scenesDir, "main.blevel.json___jb_old___"),
            Path.Combine(rawUiDir, "null\0char.png"),
            Path.Combine(proj, "build", "preview.png"),
            Path.Combine(proj, "dist", "hero.png"),
            Path.Combine(proj, "bin", "debug.png"),
            Path.Combine(proj, "obj", "cache.png"),
        };

        for (int i = 0; i < ignoredCases.Length; i++)
        {
            if (!IsIgnoredHotReloadPath(ignoredCases[i], proj))
            {
                throw new InvalidOperationException($"IsIgnoredHotReloadPath failed to ignore noise path '{ignoredCases[i]}'.");
            }
        }

        string[] watchedCases =
        {
            Path.Combine(rawUiDir, "panel.png"),
            Path.Combine(rawUiDir, "bg.jpg"),
            Path.Combine(rawUiDir, "bg.jpeg"),
            Path.Combine(rawUiDir, "hero~1.png"),
            Path.Combine(rawUiDir, "#1_icon.png"),
            Path.Combine(rawUiDir, "my.sprite.png"),
            Path.Combine(proj, "assets", "bundles", "foo.png"),
            Path.Combine(rawCommonDir, "build", "brick.png"),
            Path.Combine(rawModelsDir, "prop.glb"),
            Path.Combine(rawModelsDir, "prop.gltf"),
            Path.Combine(rawModelsDir, "prop.bin"),
            Path.Combine(rawCommonDir, "fonts", "main.ttf"),
            Path.Combine(rawCommonDir, "rigs", "hero.rig2d.json"),
            Path.Combine(rawCommonDir, "pack.json"),
            Path.Combine(mapsDir, "dungeon.ldtk"),
            Path.Combine(mapsDir, "dungeon.ldtkl"),
            Path.Combine(mapsDir, "town.tmj"),
            Path.Combine(shadersDir, "water.hlsl"),
            Path.Combine(vfxDir, "fire.vfx.json"),
            Path.Combine(uiDir, "hud.ui.json"),
            Path.Combine(scenesDir, "primary.blevel.json"),
        };

        for (int i = 0; i < watchedCases.Length; i++)
        {
            if (IsIgnoredHotReloadPath(watchedCases[i], proj))
            {
                throw new InvalidOperationException($"IsIgnoredHotReloadPath falsely ignored valid asset path '{watchedCases[i]}'.");
            }
        }

        // Relative projectRoot handling: top-level bundles/build ignored while nested assets/bundles and raw_assets/.../build are watched
        if (!IsIgnoredHotReloadPath("rel_proj/bundles/common.bpack", "rel_proj") ||
            !IsIgnoredHotReloadPath("bundles/common.bpack", "rel_proj") ||
            IsIgnoredHotReloadPath("rel_proj/assets/bundles/foo.png", "rel_proj") ||
            IsIgnoredHotReloadPath("assets/bundles/foo.png", "rel_proj") ||
            IsIgnoredHotReloadPath("rel_proj/raw_assets/common/build/brick.png", "rel_proj") ||
            IsIgnoredHotReloadPath("raw_assets/common/build/brick.png", "rel_proj"))
        {
            throw new InvalidOperationException("IsIgnoredHotReloadPath failed relative projectRoot top-level vs nested folder classification.");
        }

        // Write media, pack.json, VFX, UI, tilemap, and level files for end-to-end deterministic tests
        DateTime baseUtc = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);

        string panelPng = Path.Combine(rawUiDir, "panel.png");
        string otherPng = Path.Combine(rawUiDir, "other.png");
        string propGlb = Path.Combine(rawModelsDir, "prop.glb");
        string packJson = Path.Combine(rawCommonDir, "pack.json");
        string commonBpack = Path.Combine(bundlesDir, "common.bpack");

        WriteSolidTestPng(panelPng, 8, 8, 255, 0, 0, 255);
        WriteSolidTestPng(otherPng, 8, 8, 0, 255, 0, 255);
        File.WriteAllBytes(propGlb, GlbBuilder.BuildGlb(GlbBuilder.CreateBoxSpec(new Vec3(1f, 1f, 1f), ColorF.White, metallic: 0.1f, roughness: 0.5f)));
        File.WriteAllText(
            packJson,
            "{\n  \"sprites\": [\n    { \"path\": \"ui/panel.png\", \"slice\": [2, 2, 2, 2], \"pivot\": [0.5, 0.5] }\n  ]\n}\n",
            new UTF8Encoding(false));

        File.SetLastWriteTimeUtc(panelPng, baseUtc);
        File.SetLastWriteTimeUtc(otherPng, baseUtc);
        File.SetLastWriteTimeUtc(propGlb, baseUtc);
        File.SetLastWriteTimeUtc(packJson, baseUtc);
        Directory.SetLastWriteTimeUtc(rawUiDir, baseUtc);
        Directory.SetLastWriteTimeUtc(rawModelsDir, baseUtc);
        Directory.SetLastWriteTimeUtc(rawCommonDir, baseUtc);

        File.WriteAllBytes(commonBpack, new byte[] { 1, 2, 3, 4 });
        File.SetLastWriteTimeUtc(commonBpack, baseUtc.AddSeconds(60));

        string fireVfxPath = Path.Combine(vfxDir, "fire.vfx.json");
        string sparkVfxPath = Path.Combine(vfxDir, "spark.vfx.json");
        string hiddenVfxPath = Path.Combine(vfxDir, "hidden_only.vfx.json");
        string uiPath = Path.Combine(uiDir, "hud.ui.json");
        string ldtkPath = Path.Combine(mapsDir, "dungeon.ldtk");
        string tmjPath = Path.Combine(mapsDir, "town.tmj");
        string primaryScenePath = Path.Combine(scenesDir, "primary.blevel.json");
        string additiveScenePath = Path.Combine(scenesDir, "additive.blevel.json");
        string hiddenScenePath = Path.Combine(scenesDir, "hidden.blevel.json");

        VfxPresetData firePreset = VfxPresetData.Default;
        firePreset.Name = FixedString64.From("fire");
        firePreset.EmitRate = 24f;
        firePreset.SpriteRegionName = FixedString256.From("ui/panel");
        VfxDataSystem.SaveToFile(fireVfxPath, in firePreset, indented: true);

        VfxPresetData sparkPreset = VfxPresetData.Default;
        sparkPreset.Name = FixedString64.From("spark");
        sparkPreset.EmitRate = 18f;
        VfxDataSystem.SaveToFile(sparkVfxPath, in sparkPreset, indented: true);

        VfxPresetData hiddenPreset = VfxPresetData.Default;
        hiddenPreset.Name = FixedString64.From("hidden_only");
        hiddenPreset.EmitRate = 9f;
        VfxDataSystem.SaveToFile(hiddenVfxPath, in hiddenPreset, indented: true);

        const string Ldtk1Tile = "{\"defaultGridSize\":16,\"levels\":[{\"identifier\":\"L0\",\"pxWid\":32,\"pxHei\":32,\"layerInstances\":[{\"__type\":\"IntGrid\",\"__cWid\":2,\"__cHei\":2,\"__gridSize\":16,\"intGridCsv\":[1,0,0,0]}]}]}";
        const string Ldtk4Tiles = "{\"defaultGridSize\":16,\"levels\":[{\"identifier\":\"L0\",\"pxWid\":32,\"pxHei\":32,\"layerInstances\":[{\"__type\":\"IntGrid\",\"__cWid\":2,\"__cHei\":2,\"__gridSize\":16,\"intGridCsv\":[1,1,1,1]}]}]}";
        const string Tmj1Tile = "{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"name\":\"Ground\",\"width\":2,\"height\":2,\"data\":[1,0,0,0]}]}";
        const string Tmj3Tiles = "{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"name\":\"Ground\",\"width\":2,\"height\":2,\"data\":[1,1,1,0]}]}";

        File.WriteAllText(ldtkPath, Ldtk1Tile, new UTF8Encoding(false));
        File.WriteAllText(tmjPath, Tmj1Tile, new UTF8Encoding(false));

        // Initial 2-node UI layout with panel SpriteRegion
        var uiSeedDoc = new UiDocument();
        uiSeedDoc.Name = "hud";
        uiSeedDoc.Nodes.Clear();
        UiStyle uiRootStyle = UiStyle.DefaultContainer();
        uiRootStyle.Width = UiSize.Fixed(120f);
        uiRootStyle.Height = UiSize.Fixed(60f);
        var uiRoot = new UiLayoutNodeData
        {
            Id = StringId.Hash("root_panel"),
            IdText = FixedString64.From("root_panel"),
            Name = FixedString64.From("RootPanel"),
            ParentIndex = -1,
            Kind = UiNodeKind.Image,
            AtlasRegionName = FixedString256.From("ui/panel"),
            Style = uiRootStyle,
            Visible = 1,
        };
        uiSeedDoc.Nodes.Add(uiRoot);
        var uiChild = new UiLayoutNodeData
        {
            Id = StringId.Hash("child_lbl"),
            IdText = FixedString64.From("child_lbl"),
            Name = FixedString64.From("ChildLabel"),
            ParentIndex = 0,
            Kind = UiNodeKind.Label,
            Style = UiStyle.DefaultLabel(default, 0.45f),
            Text = FixedString256.From("Initial"),
            Visible = 1,
        };
        uiSeedDoc.Nodes.Add(uiChild);
        if (!uiSeedDoc.SaveAs(uiPath, out string saveErr))
        {
            throw new InvalidOperationException($"Wave 2 UI setup save failed: {saveErr}");
        }

        // Primary scene: Sprite (ui/panel), GltfModel (models/prop), ParticleEmitter (fire.vfx.json), Tilemap (dungeon.ldtk)
        var primaryDoc = new LevelDocument();
        primaryDoc.NewEmpty("primary");
        LevelObjectData spriteObj = LevelObjectData.Default;
        spriteObj.Id = StringId.Hash("spr_panel");
        spriteObj.Name = FixedString64.From("PanelSprite");
        spriteObj.Kind = LevelObjectKind.Sprite;
        spriteObj.AssetName = FixedString256.From("ui/panel");
        spriteObj.SpriteDrawMode = SpriteDrawMode.Sliced;
        primaryDoc.Objects.Add(spriteObj);

        LevelObjectData modelObj = LevelObjectData.Default;
        modelObj.Id = StringId.Hash("mdl_prop");
        modelObj.Name = FixedString64.From("PropModel");
        modelObj.Kind = LevelObjectKind.GltfModel;
        modelObj.AssetName = FixedString256.From("models/prop");
        primaryDoc.Objects.Add(modelObj);

        LevelObjectData fireEmitterObj = LevelObjectData.Default;
        fireEmitterObj.Id = StringId.Hash("em_fire");
        fireEmitterObj.Name = FixedString64.From("FireEmitter");
        fireEmitterObj.Kind = LevelObjectKind.ParticleEmitter;
        fireEmitterObj.AssetName = FixedString256.From("assets/vfx/fire.vfx.json");
        primaryDoc.Objects.Add(fireEmitterObj);

        LevelObjectData ldtkObj = LevelObjectData.Default;
        ldtkObj.Id = StringId.Hash("map_dungeon");
        ldtkObj.Name = FixedString64.From("DungeonMap");
        ldtkObj.Kind = LevelObjectKind.Tilemap;
        ldtkObj.AssetName = FixedString256.From("assets/maps/dungeon.ldtk");
        primaryDoc.Objects.Add(ldtkObj);

        if (!primaryDoc.SaveAs(primaryScenePath, out saveErr))
        {
            throw new InvalidOperationException($"Wave 2 primary scene save failed: {saveErr}");
        }

        // Visible additive scene: ParticleEmitter (spark.vfx.json), Tilemap (town.tmj)
        var additiveDoc = new LevelDocument();
        additiveDoc.NewEmpty("additive");
        LevelObjectData sparkEmitterObj = LevelObjectData.Default;
        sparkEmitterObj.Id = StringId.Hash("em_spark");
        sparkEmitterObj.Name = FixedString64.From("SparkEmitter");
        sparkEmitterObj.Kind = LevelObjectKind.ParticleEmitter;
        sparkEmitterObj.AssetName = FixedString256.From("assets/vfx/spark.vfx.json");
        additiveDoc.Objects.Add(sparkEmitterObj);

        LevelObjectData tmjObj = LevelObjectData.Default;
        tmjObj.Id = StringId.Hash("map_town");
        tmjObj.Name = FixedString64.From("TownMap");
        tmjObj.Kind = LevelObjectKind.Tilemap;
        tmjObj.AssetName = FixedString256.From("assets/maps/town.tmj");
        additiveDoc.Objects.Add(tmjObj);

        if (!additiveDoc.SaveAs(additiveScenePath, out saveErr))
        {
            throw new InvalidOperationException($"Wave 2 additive scene save failed: {saveErr}");
        }

        // Hidden additive scene: ParticleEmitter (hidden_only.vfx.json)
        var hiddenDoc = new LevelDocument();
        hiddenDoc.NewEmpty("hidden");
        LevelObjectData hiddenEmitterObj = LevelObjectData.Default;
        hiddenEmitterObj.Id = StringId.Hash("em_hidden");
        hiddenEmitterObj.Name = FixedString64.From("HiddenEmitter");
        hiddenEmitterObj.Kind = LevelObjectKind.ParticleEmitter;
        hiddenEmitterObj.AssetName = FixedString256.From("assets/vfx/hidden_only.vfx.json");
        hiddenDoc.Objects.Add(hiddenEmitterObj);

        if (!hiddenDoc.SaveAs(hiddenScenePath, out saveErr))
        {
            throw new InvalidOperationException($"Wave 2 hidden scene save failed: {saveErr}");
        }

        EngineAllocators localAlloc = EngineAllocators.Create(
            persistentBytes: 16 * 1024 * 1024,
            frameBytes: 2 * 1024 * 1024,
            scratchBytes: 8 * 1024 * 1024,
            dynamicBytes: 1 * 1024 * 1024);
        EngineWorld localWorld = EngineWorld.Create(ref localAlloc.Persistent, maxEntities: 2048, maxParticles: 4096);
        AssetWatchState* watchPtr = null;

        var hotApp = new EditorApp(new EditorLaunchOptions { ProjectDir = proj, Headless = true });
        try
        {
            hotApp._stageAssets.Initialize(ref localWorld, ref localAlloc);
            hotApp._assetBrowser.SetProjectRoot(proj);
            hotApp._stageAssets.RefreshProjectIndex(proj);
            hotApp._packController.RefreshStaleStatus(proj);
            hotApp._vfxWorkspace.Initialize(ref localWorld, ref localAlloc, hotApp._stageAssets);
            hotApp._levelWorkspace.Initialize(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            hotApp._uiWorkspace.Initialize(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            if (hotApp._packController.HasStaleBundles)
            {
                throw new InvalidOperationException("Wave 2 setup expected up-to-date common.bpack (HasStaleBundles == false).");
            }

            // Open primary + additive + hidden scenes, VFX, and UI documents
            if (!hotApp.OpenDocumentFile(primaryScenePath, ref localWorld, ref localAlloc, proj) ||
                !hotApp.OpenSceneAdditiveFile(additiveScenePath, ref localWorld, proj) ||
                !hotApp.OpenSceneAdditiveFile(hiddenScenePath, ref localWorld, proj) ||
                !hotApp._levelWorkspace.SetSceneVisible(2, false) ||
                !hotApp.OpenDocumentFile(fireVfxPath, ref localWorld, ref localAlloc, proj) ||
                !hotApp.OpenDocumentFile(uiPath, ref localWorld, ref localAlloc, proj))
            {
                throw new InvalidOperationException("Wave 2 setup failed to open test authoring documents.");
            }

            // Sync all 3 workspaces so project assets are loaded into hotApp._stageAssets
            InputState emptyInput = default;
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            hotApp._vfxWorkspace.EnsureAssetsSynced(ref localWorld, proj, ref localAlloc, hotApp._stageAssets);
            hotApp._uiWorkspace.StepHeadlessLayout(ref localWorld, ref localAlloc, in emptyInput, 1f / 60f, proj);

            // Ignored noise files in ProcessHotReloadPaths must be completely filtered out
            int eventsBeforeNoise = hotApp.HotReloadEventCount;
            int noiseProcessed = hotApp.ProcessHotReloadPaths(
                new[] { Path.Combine(rawUiDir, "panel.png.tmp"), Path.Combine(rawUiDir, ".DS_Store"), Path.Combine(rawUiDir, "Thumbs.db") },
                proj,
                ref localWorld);
            if (noiseProcessed != 0 || hotApp.HotReloadEventCount != eventsBeforeNoise)
            {
                throw new InvalidOperationException($"ProcessHotReloadPaths failed to ignore noise files (processed={noiseProcessed}).");
            }

            // 2a. Clean .vfx.json hot-reload -> reloads live VfxDoc + marks VfxWorkspace & LevelWorkspace dirty
            firePreset.EmitRate = 77f;
            VfxDataSystem.SaveToFile(fireVfxPath, in firePreset, indented: true);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            // Preserve unsaved local scene edit across referenced .vfx.json hot-reload
            LevelObjectData editedModel = hotApp._levelWorkspace.Scenes[0].Doc.Objects[1];
            editedModel.Position = new Vec3(42f, 0f, 0f);
            hotApp._levelWorkspace.Scenes[0].Doc.Objects[1] = editedModel;
            hotApp._levelWorkspace.Scenes[0].Doc.CommitUndo();
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            uint bundleGenBeforeVfx = hotApp._stageAssets.ProjectBundle.Generation;
            hotApp.ProcessHotReloadPaths(new[] { fireVfxPath }, proj, ref localWorld);

            if (MathF.Abs(hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate - 77f) > 1e-3f ||
                hotApp._vfxWorkspace.VfxDoc.IsDirty ||
                !hotApp._vfxWorkspace.AssetsDirty ||
                !hotApp._levelWorkspace.IsSceneDirty ||
                hotApp._stageAssets.ProjectBundle.Generation != bundleGenBeforeVfx ||
                !hotApp._levelWorkspace.Scenes[0].Doc.IsDirty ||
                MathF.Abs(hotApp._levelWorkspace.Scenes[0].Doc.Objects[1].Position.X - 42f) > 1e-3f)
            {
                throw new InvalidOperationException("Clean .vfx.json hot-reload did not reload VfxDoc, preserve dirty level edits, or avoid unnecessary asset unload.");
            }

            hotApp._vfxWorkspace.EnsureAssetsSynced(ref localWorld, proj, ref localAlloc, hotApp._stageAssets);
            ParticleEmitterData* liveVfxEm = ParticleSystem.TryGetEmitter(in localWorld.Particles, hotApp._vfxWorkspace.Emitter);
            if (liveVfxEm == null || MathF.Abs(liveVfxEm->EmitRate - 77f) > 1e-3f)
            {
                throw new InvalidOperationException("VfxLookWorkspace live emitter did not update after clean .vfx.json hot-reload.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            if (!TryFindSceneEmitterRate(in localWorld, hotApp._levelWorkspace.Scenes[0].RuntimeSceneId, out float levelFireRate) ||
                MathF.Abs(levelFireRate - 77f) > 1e-3f)
            {
                throw new InvalidOperationException($"LevelWorkspace fire emitter did not pick up hot-reloaded EmitRate=77 (got {levelFireRate}).");
            }

            // 2b. Dirty .vfx.json hot-reload -> skips VfxDoc reload with warning, preserves local edits, still refreshes LevelWorkspace
            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 123f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            firePreset.EmitRate = 33f;
            VfxDataSystem.SaveToFile(fireVfxPath, in firePreset, indented: true);
            int warnsBeforeDirtyVfx = hotApp._console.WarnCount;
            hotApp.ProcessHotReloadPaths(new[] { fireVfxPath }, proj, ref localWorld);
            if (hotApp._console.WarnCount != warnsBeforeDirtyVfx + 1 ||
                MathF.Abs(hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate - 123f) > 1e-3f ||
                !hotApp._vfxWorkspace.VfxDoc.IsDirty ||
                !hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("Dirty .vfx.json hot-reload did not warn & preserve VfxDoc edits while refreshing LevelWorkspace.");
            }

            // 2c. Clean .ui.json hot-reload (shrinking node count from 2 -> 1 clamps selection immediately in MarkLayoutDirty and after layout sync)
            hotApp._uiWorkspace.StepHeadlessLayout(ref localWorld, ref localAlloc, in emptyInput, 1f / 60f, proj);
            hotApp._uiWorkspace.SelectNodeForTest(1);
            if (hotApp._uiWorkspace.SelectedNodeIndex != 1)
            {
                throw new InvalidOperationException("Wave 2 UI setup failed to select node index 1 before shrinking 2 -> 1.");
            }

            var uiReloadDoc = new UiDocument();
            uiReloadDoc.Name = "hud_reloaded";
            uiReloadDoc.Nodes.Clear();
            var reloadedRoot = new UiLayoutNodeData
            {
                Id = StringId.Hash("reloaded_root"),
                IdText = FixedString64.From("reloaded_root"),
                Name = FixedString64.From("ReloadedRoot"),
                ParentIndex = -1,
                Kind = UiNodeKind.Image,
                AtlasRegionName = FixedString256.From("ui/panel"),
                Style = uiRootStyle,
                Visible = 1,
            };
            uiReloadDoc.Nodes.Add(reloadedRoot);
            if (!uiReloadDoc.SaveAs(uiPath, out saveErr))
            {
                throw new InvalidOperationException($"Wave 2 UI reload fixture save failed: {saveErr}");
            }

            hotApp.ProcessHotReloadPaths(new[] { uiPath }, proj, ref localWorld);
            if (hotApp._uiWorkspace.Doc.Nodes.Count != 1 ||
                hotApp._uiWorkspace.Doc.Nodes[0].Name.ToString() != "ReloadedRoot" ||
                hotApp._uiWorkspace.Doc.IsDirty ||
                !hotApp._uiWorkspace.IsLayoutDirty ||
                hotApp._uiWorkspace.SelectedNodeIndex != 0)
            {
                throw new InvalidOperationException($"Clean .ui.json hot-reload did not reload UiWorkspace.Doc, mark layout dirty, and clamp SelectedNodeIndex immediately (got {hotApp._uiWorkspace.SelectedNodeIndex}).");
            }

            hotApp._uiWorkspace.StepHeadlessLayout(ref localWorld, ref localAlloc, in emptyInput, 1f / 60f, proj);
            if (hotApp._uiWorkspace.IsLayoutDirty || hotApp._uiWorkspace.SelectedNodeIndex != 0)
            {
                throw new InvalidOperationException($"UiWorkspace did not sync layout or preserve clamped SelectedNodeIndex==0 after clean hot-reload (got {hotApp._uiWorkspace.SelectedNodeIndex}).");
            }

            // 2d. Dirty .ui.json hot-reload -> skips with warning & preserves edits
            hotApp._uiWorkspace.Doc.Nodes.Add(new UiLayoutNodeData
            {
                Id = StringId.Hash("local_unsaved_lbl"),
                IdText = FixedString64.From("local_unsaved_lbl"),
                Name = FixedString64.From("LocalUnsavedLabel"),
                ParentIndex = 0,
                Kind = UiNodeKind.Label,
                Style = UiStyle.DefaultLabel(default, 0.45f),
                Text = FixedString256.From("Unsaved"),
                Visible = 1,
            });
            hotApp._uiWorkspace.Doc.CommitUndo();
            if (!hotApp._uiWorkspace.Doc.IsDirty || hotApp._uiWorkspace.Doc.Nodes.Count != 2)
            {
                throw new InvalidOperationException("Wave 2 dirty UI setup failed.");
            }

            int warnsBeforeDirtyUi = hotApp._console.WarnCount;
            hotApp.ProcessHotReloadPaths(new[] { uiPath }, proj, ref localWorld);
            if (hotApp._console.WarnCount != warnsBeforeDirtyUi + 1 ||
                !hotApp._uiWorkspace.Doc.IsDirty ||
                hotApp._uiWorkspace.Doc.Nodes.Count != 2)
            {
                throw new InvalidOperationException("Dirty .ui.json hot-reload did not warn and preserve local UI edits.");
            }

            // 3. OnVfxPresetSaved across ALL VFX save paths (Save both tabs, Save As, Auto-Save, Save-before-action, Save & Quit)
            // 3a. SaveActiveDocument (VFX tab active)
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            hotApp._activeWorkspace = EditorWorkspaceKind.VfxLook;
            hotApp._vfxWorkspace.SelectVfxTab();
            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 55f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            hotApp.SaveActiveDocument(in localWorld, proj);
            if (!hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("SaveActiveDocument (VFX tab) did not trigger OnVfxPresetSaved to refresh LevelWorkspace.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            if (!TryFindSceneEmitterRate(in localWorld, hotApp._levelWorkspace.Scenes[0].RuntimeSceneId, out float savedRateVfxTab) ||
                MathF.Abs(savedRateVfxTab - 55f) > 1e-3f)
            {
                throw new InvalidOperationException($"LevelWorkspace did not reflect SaveActiveDocument VFX EmitRate=55 (got {savedRateVfxTab}).");
            }

            // 3b. SaveActiveDocument (Look tab active while pathed VfxDoc is dirty)
            string dummyLookPath = Path.Combine(proj, "assets", "looks", "temp.look.json");
            Directory.CreateDirectory(Path.GetDirectoryName(dummyLookPath)!);
            hotApp._vfxWorkspace.LookDoc.SaveAs(dummyLookPath, out _);
            hotApp._vfxWorkspace.SelectLookTab();
            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 61f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            hotApp.SaveActiveDocument(in localWorld, proj);
            if (!hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("SaveActiveDocument (Look tab with dirty VfxDoc) did not trigger OnVfxPresetSaved.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            // 3c. TryCommitSaveAs targeting additive scene's spark.vfx.json
            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 64f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            hotApp.BeginSaveAs("vfx", proj);
            hotApp._modalFilePath = sparkVfxPath;
            if (!hotApp.TryCommitSaveAs(proj, ref localWorld, ref localAlloc, out string saveAsErr) ||
                !hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException($"TryCommitSaveAs (VFX) did not trigger OnVfxPresetSaved for visible additive scene (err='{saveAsErr}').");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            if (!TryFindSceneEmitterRate(in localWorld, hotApp._levelWorkspace.Scenes[1].RuntimeSceneId, out float additiveSparkRate) ||
                MathF.Abs(additiveSparkRate - 64f) > 1e-3f)
            {
                throw new InvalidOperationException($"Visible additive scene did not refresh spark.vfx.json EmitRate=64 after Save As (got {additiveSparkRate}).");
            }

            // 3d. AutoSavePathedDirtyDocuments
            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 68f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            int autoSavedVfx = hotApp.AutoSavePathedDirtyDocuments(proj, in localWorld);
            if (autoSavedVfx < 1 || !hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException($"AutoSavePathedDirtyDocuments did not trigger OnVfxPresetSaved (saved={autoSavedVfx}).");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            // 3e. Save-before-action (BeginSaveAndContinuePendingAction -> NewVfx)
            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 71f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            bool immediateNew = hotApp.RequestGuardedAction(PendingDestructiveActionKind.NewVfx, ref localWorld, ref localAlloc, proj);
            if (immediateNew || !hotApp.BeginSaveAndContinuePendingAction(ref localWorld, ref localAlloc, proj) || !hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("BeginSaveAndContinuePendingAction (VFX) did not trigger OnVfxPresetSaved.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            // 3f. Save & Quit (BeginSaveAllAndQuit)
            if (!hotApp.OpenDocumentFile(fireVfxPath, ref localWorld, ref localAlloc, proj))
            {
                throw new InvalidOperationException("Failed to re-open fire.vfx.json for BeginSaveAllAndQuit VFX test.");
            }

            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 73f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            hotApp.BeginSaveAllAndQuit(proj, ref localWorld);
            hotApp._quitRequested = false;
            if (!hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("BeginSaveAllAndQuit (VFX) did not trigger OnVfxPresetSaved.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            // 3g. Hidden-only VFX must NOT mark LevelWorkspace dirty
            hotApp.OnVfxPresetSaved(hiddenVfxPath, proj);
            if (hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("OnVfxPresetSaved spuriously marked LevelWorkspace dirty for a hidden-only scene's VFX.");
            }

            // 3h. External .ldtk and .tmj tilemap hot-reload refreshes LevelWorkspace without losing unsaved edits
            LevelObjectData editedBeforeTilemap = hotApp._levelWorkspace.Scenes[0].Doc.Objects[1];
            editedBeforeTilemap.Position = new Vec3(43f, 0f, 0f);
            hotApp._levelWorkspace.Scenes[0].Doc.Objects[1] = editedBeforeTilemap;
            hotApp._levelWorkspace.Scenes[0].Doc.CommitUndo();
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            int ldtkEntitiesBefore = CountSceneEntities(in localWorld, hotApp._levelWorkspace.Scenes[0].RuntimeSceneId, ref localAlloc.Scratch);
            File.WriteAllText(ldtkPath, Ldtk4Tiles, new UTF8Encoding(false));
            hotApp.ProcessHotReloadPaths(new[] { ldtkPath }, proj, ref localWorld);
            if (!hotApp._levelWorkspace.IsSceneDirty ||
                !hotApp._levelWorkspace.Scenes[0].Doc.IsDirty ||
                MathF.Abs(hotApp._levelWorkspace.Scenes[0].Doc.Objects[1].Position.X - 43f) > 1e-3f)
            {
                throw new InvalidOperationException("External .ldtk hot-reload did not mark LevelWorkspace dirty or lost unsaved scene edits.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            int ldtkEntitiesAfter = CountSceneEntities(in localWorld, hotApp._levelWorkspace.Scenes[0].RuntimeSceneId, ref localAlloc.Scratch);
            if (ldtkEntitiesAfter <= ldtkEntitiesBefore)
            {
                throw new InvalidOperationException($"LevelWorkspace did not rebuild updated .ldtk tiles (before={ldtkEntitiesBefore}, after={ldtkEntitiesAfter}).");
            }

            int tmjEntitiesBefore = CountSceneEntities(in localWorld, hotApp._levelWorkspace.Scenes[1].RuntimeSceneId, ref localAlloc.Scratch);
            File.WriteAllText(tmjPath, Tmj3Tiles, new UTF8Encoding(false));
            hotApp.ProcessHotReloadPaths(new[] { tmjPath }, proj, ref localWorld);
            if (!hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("External .tmj hot-reload did not mark LevelWorkspace dirty for visible additive scene.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            int tmjEntitiesAfter = CountSceneEntities(in localWorld, hotApp._levelWorkspace.Scenes[1].RuntimeSceneId, ref localAlloc.Scratch);
            if (tmjEntitiesAfter <= tmjEntitiesBefore)
            {
                throw new InvalidOperationException($"LevelWorkspace did not rebuild updated .tmj tiles (before={tmjEntitiesBefore}, after={tmjEntitiesAfter}).");
            }

            // 4a. Fast in-place slice-only pack.json hot-reload (NO ProjectBundle unload, updates SpriteRegionData in-place)
            uint bundleGenBeforeSlice = hotApp._stageAssets.ProjectBundle.Generation;
            File.WriteAllText(
                packJson,
                "{\n  \"sprites\": [\n    { \"path\": \"ui/panel.png\", \"slice\": [3, 4, 5, 6], \"pivot\": [0.25, 0.75] }\n  ]\n}\n",
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(packJson, baseUtc.AddSeconds(120));

            hotApp.ProcessHotReloadPaths(new[] { packJson }, proj, ref localWorld);
            if (hotApp._stageAssets.ProjectBundle.Generation != bundleGenBeforeSlice ||
                !AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("ui/panel"), out SpriteRegionData inPlaceRegion) ||
                MathF.Abs(inPlaceRegion.SliceBorders.X - 3f) > 1e-4f ||
                MathF.Abs(inPlaceRegion.SliceBorders.W - 6f) > 1e-4f ||
                MathF.Abs(inPlaceRegion.Pivot.X - 0.25f) > 1e-4f ||
                !hotApp._levelWorkspace.IsSceneDirty ||
                !hotApp._uiWorkspace.IsAssetsDirty ||
                !hotApp._vfxWorkspace.AssetsDirty ||
                !hotApp._packController.HasStaleBundles)
            {
                throw new InvalidOperationException("Slice-only pack.json hot-reload did not sync SpriteRegionData in-place or update stale Pack status.");
            }

            // Reset common.bpack fresh again before testing .png hot-reload
            File.SetLastWriteTimeUtc(commonBpack, baseUtc.AddSeconds(180));
            hotApp._packController.RefreshStaleStatus(proj);
            if (hotApp._packController.HasStaleBundles)
            {
                throw new InvalidOperationException("Wave 2 setup expected fresh common.bpack before .png edit.");
            }

            // 4b. External .png hot-reload updates Pack * stale badge, invokes EditorThumbnailCache.InvalidatePath, and reloads pixels
            hotApp._thumbnailCache.SeedThumbnailForTest(panelPng, textureId: 101UL, width: 8, height: 8);
            hotApp._thumbnailCache.SeedFullPreviewForTest(panelPng, textureId: 102UL, width: 8, height: 8);
            hotApp._thumbnailCache.SeedThumbnailForTest(otherPng, textureId: 103UL, width: 8, height: 8);

            WriteSolidTestPng(panelPng, 16, 16, 0, 0, 255, 255);
            File.SetLastWriteTimeUtc(panelPng, baseUtc.AddSeconds(240));
            uint bundleGenBeforePng = hotApp._stageAssets.ProjectBundle.Generation;

            hotApp.ProcessHotReloadPaths(new[] { panelPng }, proj, ref localWorld);
            if (!hotApp._packController.HasStaleBundles ||
                hotApp._thumbnailCache.ContainsThumbnail(panelPng) ||
                hotApp._thumbnailCache.HasFullPreviewFor(panelPng) ||
                hotApp._thumbnailCache.PendingReleaseCount != 2 ||
                !hotApp._thumbnailCache.ContainsThumbnail(otherPng) ||
                hotApp._stageAssets.ProjectBundle.Generation == bundleGenBeforePng)
            {
                throw new InvalidOperationException("External .png hot-reload did not flip Pack *, invalidate panel thumbnail/preview, preserve unrelated thumbnail, or reload PreviewStageAssets.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            hotApp._uiWorkspace.StepHeadlessLayout(ref localWorld, ref localAlloc, in emptyInput, 1f / 60f, proj);
            hotApp._vfxWorkspace.EnsureAssetsSynced(ref localWorld, proj, ref localAlloc, hotApp._stageAssets);

            if (!AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("ui/panel"), out SpriteRegionData reloadedPanelRegion) ||
                (int)reloadedPanelRegion.PixelSize.X != 16 ||
                (int)reloadedPanelRegion.PixelSize.Y != 16)
            {
                throw new InvalidOperationException("Reloaded ui/panel SpriteRegionData did not reflect new 16x16 PNG dimensions.");
            }

            TextureAssetData* panelTexPtr = AssetSystem.TryGetTexture(in localWorld.Assets, reloadedPanelRegion.AtlasTexture);
            if (panelTexPtr == null || panelTexPtr->Pixels == null || panelTexPtr->Pixels[0] != 0 || panelTexPtr->Pixels[2] != 255)
            {
                throw new InvalidOperationException("Reloaded ui/panel texture pixels did not update to blue (0,0,255,255).");
            }

            // 4c. Same-size + same-mtime .png overwrite via hot-reload still reloads reliably
            DateTime pinnedUtc = File.GetLastWriteTimeUtc(panelPng);
            WriteSolidTestPng(panelPng, 16, 16, 255, 255, 0, 255);
            File.SetLastWriteTimeUtc(panelPng, pinnedUtc);
            hotApp.ProcessHotReloadPaths(new[] { panelPng }, proj, ref localWorld);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            if (!AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("ui/panel"), out SpriteRegionData sameTickRegion))
            {
                throw new InvalidOperationException("Same-tick .png hot-reload failed to re-register ui/panel.");
            }

            TextureAssetData* sameTickTexPtr = AssetSystem.TryGetTexture(in localWorld.Assets, sameTickRegion.AtlasTexture);
            if (sameTickTexPtr == null || sameTickTexPtr->Pixels == null || sameTickTexPtr->Pixels[0] != 255 || sameTickTexPtr->Pixels[1] != 255 || sameTickTexPtr->Pixels[2] != 0)
            {
                throw new InvalidOperationException("Same-tick .png hot-reload did not reload yellow (255,255,0,255) pixels.");
            }

            // 3i. P1-3: Internal save echo is suppressed when stamp matches, while immediate external overwrite (<500ms) is NOT suppressed
            hotApp._activeWorkspace = EditorWorkspaceKind.VfxLook;
            hotApp._vfxWorkspace.SelectVfxTab();
            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 81f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            hotApp.SaveActiveDocument(in localWorld, proj);
            int echoProcessed = hotApp.ProcessHotReloadPaths(new[] { fireVfxPath }, proj, ref localWorld);
            if (echoProcessed != 0)
            {
                throw new InvalidOperationException($"Unchanged-stamp echo right after SaveActiveDocument was not suppressed (processed={echoProcessed}).");
            }

            hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate = 82f;
            hotApp._vfxWorkspace.VfxDoc.CommitUndo();
            hotApp.SaveActiveDocument(in localWorld, proj);
            VfxPresetData externalOverride = firePreset;
            externalOverride.Name = FixedString64.From("fire_external_override_within_500ms");
            externalOverride.EmitRate = 99f;
            VfxDataSystem.SaveToFile(fireVfxPath, in externalOverride, indented: true);
            int externalWithin500Processed = hotApp.ProcessHotReloadPaths(new[] { fireVfxPath }, proj, ref localWorld);
            if (externalWithin500Processed != 1 ||
                MathF.Abs(hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate - 99f) > 1e-3f)
            {
                throw new InvalidOperationException($"Immediate external overwrite within 500ms of SaveActiveDocument was falsely suppressed (processed={externalWithin500Processed}, emitRate={hotApp._vfxWorkspace.VfxDoc.Preset.EmitRate}).");
            }

            // 4d. Focus regain stale thumbnail invalidation (invalidates changed other.png, preserves unchanged panel.png)
            hotApp._thumbnailCache.SeedThumbnailForTest(panelPng, textureId: 201UL, width: 16, height: 16);
            hotApp._thumbnailCache.SeedThumbnailForTest(otherPng, textureId: 202UL, width: 8, height: 8);
            WriteSolidTestPng(otherPng, 12, 12, 128, 64, 255, 255);
            File.SetLastWriteTimeUtc(otherPng, baseUtc.AddSeconds(300));
            hotApp.HandleWindowFocusRegained(proj, ref localWorld);
            if (hotApp._thumbnailCache.ContainsThumbnail(otherPng) ||
                !hotApp._thumbnailCache.ContainsThumbnail(panelPng))
            {
                throw new InvalidOperationException("HandleWindowFocusRegained did not selectively invalidate stale other.png thumbnail while keeping unchanged panel.png.");
            }

            // 4d2. P2-4 & P2-2: Failed thumbnail/full-preview entries invalidate on InvalidateStaleEntries even with unchanged stamp;
            //      HandleManualAssetRefresh(invalidateThumbnails: false) avoids double invalidation
            hotApp._thumbnailCache.SeedThumbnailForTest(panelPng, textureId: 0UL, width: 0, height: 0, failed: true);
            hotApp._thumbnailCache.SeedFullPreviewForTest(otherPng, textureId: 0UL, width: 0, height: 0, failed: true);
            int failedInvalidated = hotApp._thumbnailCache.InvalidateStaleEntries();
            if (failedInvalidated != 2 ||
                hotApp._thumbnailCache.ContainsThumbnail(panelPng) ||
                hotApp._thumbnailCache.HasFullPreviewFor(otherPng))
            {
                throw new InvalidOperationException($"InvalidateStaleEntries did not evict failed thumbnail & full preview with unchanged stamps (invalidated={failedInvalidated}).");
            }

            hotApp._thumbnailCache.SeedThumbnailForTest(panelPng, textureId: 205UL, width: 16, height: 16);
            hotApp.HandleManualAssetRefresh(proj, ref localWorld, invalidateThumbnails: false);
            if (!hotApp._thumbnailCache.ContainsThumbnail(panelPng))
            {
                throw new InvalidOperationException("HandleManualAssetRefresh(invalidateThumbnails: false) unexpectedly discarded freshly uploaded thumbnail.");
            }

            hotApp.HandleManualAssetRefresh(proj, ref localWorld, invalidateThumbnails: true);
            if (hotApp._thumbnailCache.ContainsThumbnail(panelPng))
            {
                throw new InvalidOperationException("HandleManualAssetRefresh(invalidateThumbnails: true) did not invalidate thumbnails.");
            }

            // 4e. External .glb hot-reload reloads updated mesh bounds cleanly
            File.WriteAllBytes(propGlb, GlbBuilder.BuildGlb(GlbBuilder.CreateBoxSpec(new Vec3(4f, 4f, 4f), ColorF.White, metallic: 0.2f, roughness: 0.4f)));
            File.SetLastWriteTimeUtc(propGlb, baseUtc.AddSeconds(360));
            hotApp.ProcessHotReloadPaths(new[] { propGlb }, proj, ref localWorld);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            GltfHandle propHandle = AssetSystem.FindGltf(in localWorld.Assets, StringId.Hash("models/prop"));
            GltfModelAssetData* propPtr = AssetSystem.TryGetGltf(in localWorld.Assets, propHandle);
            if (propPtr == null || MathF.Abs((propPtr->OverallBounds.Max.X - propPtr->OverallBounds.Min.X) - 4f) > 0.05f)
            {
                throw new InvalidOperationException("External .glb hot-reload did not reload updated 4x4x4 box bounds.");
            }

            // 4f. P2-1: .gltf companion .bin/.png (existing edit + missing-then-created .png) & Rig2D part .png hot-reload
            string extGltfPath = Path.Combine(rawModelsDir, "ext_tri.gltf");
            string extBinPath = Path.Combine(rawModelsDir, "ext_tri.bin");
            string extTexPath = Path.Combine(rawModelsDir, "ext_albedo.png");
            string lateGltfPath = Path.Combine(rawModelsDir, "late_tri.gltf");
            string lateBinPath = Path.Combine(rawModelsDir, "late_tri.bin");
            string lateTexPath = Path.Combine(rawModelsDir, "late_albedo.png");
            string sentinelGltfPath = Path.Combine(rawModelsDir, "sentinel_tri.gltf");
            string sentinelBinPath = Path.Combine(rawModelsDir, "sentinel_tri.bin");
            string sentinelMissingPng = Path.Combine(rawModelsDir, "sentinel_unused.png");

            WriteSolidTestPng(extTexPath, 8, 8, 255, 0, 0, 255);
            WriteExternalTestGltf(extGltfPath, extBinPath, "ext_tri.bin", "ext_albedo.png", scale: 1f);
            WriteExternalTestGltf(lateGltfPath, lateBinPath, "late_tri.bin", "late_albedo.png", scale: 1f);
            WriteExternalTestGltf(sentinelGltfPath, sentinelBinPath, "sentinel_tri.bin", textureUri: null, scale: 1f, extraUnusedImageUri: "sentinel_unused.png");

            string rawRigsDir = Path.Combine(rawCommonDir, "rigs");
            Directory.CreateDirectory(rawRigsDir);
            string rigBodyPng = Path.Combine(rawRigsDir, "body.png");
            string rigHeroPath = Path.Combine(rawRigsDir, "hero.rig2d.json");
            WriteSolidTestPng(rigBodyPng, 8, 8, 255, 0, 0, 255);
            const string HotRigJson = """
                {
                  "name": "hero",
                  "pixelsPerUnit": 100,
                  "bones": [{ "name": "root", "x": 0, "y": 0 }],
                  "slots": [{ "name": "s_body", "bone": "root", "attachment": "a_body" }],
                  "skins": {
                    "default": {
                      "s_body": { "a_body": { "type": "region", "image": "rigs/body", "width": 8, "height": 8 } }
                    }
                  },
                  "animations": { "idle": { "duration": 0.5 } }
                }
                """;
            File.WriteAllText(rigHeroPath, HotRigJson, new UTF8Encoding(false));

            LevelObjectData extModelObj = LevelObjectData.Default;
            extModelObj.Id = StringId.Hash("mdl_ext_tri");
            extModelObj.Name = FixedString64.From("ExtTriModel");
            extModelObj.Kind = LevelObjectKind.GltfModel;
            extModelObj.AssetName = FixedString256.From("models/ext_tri");
            hotApp._levelWorkspace.Scenes[0].Doc.Objects.Add(extModelObj);

            LevelObjectData lateModelObj = LevelObjectData.Default;
            lateModelObj.Id = StringId.Hash("mdl_late_tri");
            lateModelObj.Name = FixedString64.From("LateTriModel");
            lateModelObj.Kind = LevelObjectKind.GltfModel;
            lateModelObj.AssetName = FixedString256.From("models/late_tri");
            hotApp._levelWorkspace.Scenes[0].Doc.Objects.Add(lateModelObj);

            LevelObjectData sentinelModelObj = LevelObjectData.Default;
            sentinelModelObj.Id = StringId.Hash("mdl_sentinel_tri");
            sentinelModelObj.Name = FixedString64.From("SentinelTriModel");
            sentinelModelObj.Kind = LevelObjectKind.GltfModel;
            sentinelModelObj.AssetName = FixedString256.From("models/sentinel_tri");
            hotApp._levelWorkspace.Scenes[0].Doc.Objects.Add(sentinelModelObj);

            LevelObjectData rigObj = LevelObjectData.Default;
            rigObj.Id = StringId.Hash("rig_hero");
            rigObj.Name = FixedString64.From("HeroRig");
            rigObj.Kind = LevelObjectKind.Rig2D;
            rigObj.AssetName = FixedString256.From("rigs/hero");
            hotApp._levelWorkspace.Scenes[0].Doc.Objects.Add(rigObj);

            hotApp._stageAssets.RefreshProjectIndex(proj, ref localWorld, reloadLoadedAssets: true);
            hotApp._levelWorkspace.MarkSceneDirty();
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            // Verify sentinel missing companion tracked without false reload while absent
            if (!hotApp._stageAssets.ContainsLoadedFile(sentinelMissingPng))
            {
                throw new InvalidOperationException("P2-1 regression: missing .gltf companion image was not recorded with sentinel stamp.");
            }

            uint genBeforeAbsentCheck = hotApp._stageAssets.ProjectBundle.Generation;
            hotApp.HandleWindowFocusRegained(proj, ref localWorld);
            if (hotApp._stageAssets.ProjectBundle.Generation != genBeforeAbsentCheck)
            {
                throw new InvalidOperationException("P2-1 regression: still-absent sentinel .gltf companion triggered spurious ProjectBundle reload.");
            }

            // Create sentinel missing companion -> focus regain detects creation via HaveLoadedFilesChangedOnDisk
            WriteSolidTestPng(sentinelMissingPng, 8, 8, 0, 128, 255, 255);
            hotApp.HandleWindowFocusRegained(proj, ref localWorld);
            if (hotApp._stageAssets.ProjectBundle.Generation == genBeforeAbsentCheck)
            {
                throw new InvalidOperationException("P2-1 regression: newly created sentinel .gltf companion did not trigger ProjectBundle reload.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);

            // Edit existing .gltf companion .bin (scale 1 -> 5) and companion .png (red -> cyan)
            WriteExternalTestGltfBin(extBinPath, scale: 5f);
            hotApp.ProcessHotReloadPaths(new[] { extBinPath }, proj, ref localWorld);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            GltfModelAssetData* extPtrAfterBin = AssetSystem.TryGetGltf(in localWorld.Assets, AssetSystem.FindGltf(in localWorld.Assets, StringId.Hash("models/ext_tri")));
            if (extPtrAfterBin == null || MathF.Abs((extPtrAfterBin->OverallBounds.Max.X - extPtrAfterBin->OverallBounds.Min.X) - 5f) > 0.05f)
            {
                throw new InvalidOperationException("P2-1 regression: .gltf companion .bin hot-reload did not reload updated 5.0 bounds.");
            }

            WriteSolidTestPng(extTexPath, 8, 8, 0, 255, 255, 255);
            hotApp.ProcessHotReloadPaths(new[] { extTexPath }, proj, ref localWorld);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            GltfModelAssetData* extPtrAfterPng = AssetSystem.TryGetGltf(in localWorld.Assets, AssetSystem.FindGltf(in localWorld.Assets, StringId.Hash("models/ext_tri")));
            MaterialAssetData* extMat = (extPtrAfterPng != null && extPtrAfterPng->PrimitiveCount > 0)
                ? AssetSystem.TryGetMaterial(in localWorld.Assets, extPtrAfterPng->Primitives[0].Material)
                : null;
            TextureAssetData* extTex = extMat != null ? AssetSystem.TryGetTexture(in localWorld.Assets, extMat->BaseColorTexture) : null;
            if (extTex == null || extTex->Pixels == null || extTex->Pixels[0] != 0 || extTex->Pixels[1] != 255 || extTex->Pixels[2] != 255)
            {
                throw new InvalidOperationException("P2-1 regression: .gltf companion .png hot-reload did not reload updated cyan texture pixels.");
            }

            // Missing-at-load .gltf companion .png (late_albedo.png): clear failed key cache first via OpenDocumentFile, then create .png
            if (AssetSystem.FindGltf(in localWorld.Assets, StringId.Hash("models/late_tri")).IsValid)
            {
                throw new InvalidOperationException("P2-1 setup expected models/late_tri to fail while late_albedo.png is missing.");
            }

            hotApp._stageAssets.ClearFailedCache();
            WriteSolidTestPng(lateTexPath, 8, 8, 0, 255, 0, 255);
            hotApp.ProcessHotReloadPaths(new[] { lateTexPath }, proj, ref localWorld);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            GltfModelAssetData* latePtr = AssetSystem.TryGetGltf(in localWorld.Assets, AssetSystem.FindGltf(in localWorld.Assets, StringId.Hash("models/late_tri")));
            MaterialAssetData* lateMat = (latePtr != null && latePtr->PrimitiveCount > 0)
                ? AssetSystem.TryGetMaterial(in localWorld.Assets, latePtr->Primitives[0].Material)
                : null;
            TextureAssetData* lateTex = lateMat != null ? AssetSystem.TryGetTexture(in localWorld.Assets, lateMat->BaseColorTexture) : null;
            if (lateTex == null || lateTex->Pixels == null || lateTex->Pixels[0] != 0 || lateTex->Pixels[1] != 255 || lateTex->Pixels[2] != 0)
            {
                throw new InvalidOperationException("P2-1 regression: creating missing-at-load .gltf companion .png did not hot-reload models/late_tri with green texture.");
            }

            // Rig2D part .png hot-reload (red -> green)
            WriteSolidTestPng(rigBodyPng, 8, 8, 0, 255, 0, 255);
            hotApp.ProcessHotReloadPaths(new[] { rigBodyPng }, proj, ref localWorld);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            if (!AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("rigs/body"), out SpriteRegionData rigBodyRegion))
            {
                throw new InvalidOperationException("P2-1 regression: Rig2D part region 'rigs/body' missing after hot-reload.");
            }

            TextureAssetData* rigBodyTex = AssetSystem.TryGetTexture(in localWorld.Assets, rigBodyRegion.AtlasTexture);
            if (rigBodyTex == null || rigBodyTex->Pixels == null || rigBodyTex->Pixels[0] != 0 || rigBodyTex->Pixels[1] != 255 || rigBodyTex->Pixels[2] != 0)
            {
                throw new InvalidOperationException("P2-1 regression: Rig2D part .png hot-reload did not update 'rigs/body' pixels to green.");
            }

            // Canonical raw_assets/<bundle>/ Rig2D whose part PNG starts corrupt (rig loads, HasFailedAssets == false) -> recovers when part PNG is fixed
            string rigCorruptArmPng = Path.Combine(rawRigsDir, "corrupt_arm.png");
            string rigCorruptPartJsonPath = Path.Combine(rawRigsDir, "corrupt_part_rig.rig2d.json");
            File.WriteAllBytes(rigCorruptArmPng, new byte[] { 9, 8, 7, 6, 5, 4 });
            const string CorruptPartRigJson = """
                {
                  "name": "corrupt_part_rig",
                  "pixelsPerUnit": 100,
                  "bones": [{ "name": "root", "x": 0, "y": 0 }],
                  "slots": [{ "name": "s_arm", "bone": "root", "attachment": "a_arm" }],
                  "skins": {
                    "default": {
                      "s_arm": { "a_arm": { "type": "region", "image": "rigs/corrupt_arm", "width": 8, "height": 8 } }
                    }
                  },
                  "animations": { "idle": { "duration": 0.5 } }
                }
                """;
            File.WriteAllText(rigCorruptPartJsonPath, CorruptPartRigJson, new UTF8Encoding(false));

            LevelObjectData corruptPartRigObj = LevelObjectData.Default;
            corruptPartRigObj.Id = StringId.Hash("rig_corrupt_part");
            corruptPartRigObj.Name = FixedString64.From("CorruptPartRig");
            corruptPartRigObj.Kind = LevelObjectKind.Rig2D;
            corruptPartRigObj.AssetName = FixedString256.From("rigs/corrupt_part_rig");
            hotApp._levelWorkspace.Scenes[0].Doc.Objects.Add(corruptPartRigObj);

            hotApp._stageAssets.RefreshProjectIndex(proj, ref localWorld, reloadLoadedAssets: true);
            hotApp._levelWorkspace.MarkSceneDirty();
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            if (!Rig2DSystem.FindAsset(in localWorld.Rigs, StringId.Hash("rigs/corrupt_part_rig")).IsValid ||
                AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("rigs/corrupt_arm"), out _) ||
                hotApp._stageAssets.HasFailedAssets ||
                !hotApp._stageAssets.ContainsFailedFile(rigCorruptArmPng))
            {
                throw new InvalidOperationException("P1-1 Rig2D corrupt-part setup expected rig loaded, part missing, HasFailedAssets==false, and corrupt_arm.png tracked in _failedFilePaths.");
            }

            WriteSolidTestPng(rigCorruptArmPng, 8, 8, 0, 0, 255, 255);
            hotApp.ProcessHotReloadPaths(new[] { rigCorruptArmPng }, proj, ref localWorld);
            if (!hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("P1-1 regression: fixing corrupt canonical Rig2D part .png did not dirty LevelWorkspace.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, proj);
            if (!AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("rigs/corrupt_arm"), out SpriteRegionData recoveredArmRegion))
            {
                throw new InvalidOperationException("P1-1 regression: canonical Rig2D part 'rigs/corrupt_arm' did not load after corrupt .png was fixed.");
            }

            TextureAssetData* recoveredArmTex = AssetSystem.TryGetTexture(in localWorld.Assets, recoveredArmRegion.AtlasTexture);
            if (recoveredArmTex == null || recoveredArmTex->Pixels == null || recoveredArmTex->Pixels[0] != 0 || recoveredArmTex->Pixels[1] != 0 || recoveredArmTex->Pixels[2] != 255)
            {
                throw new InvalidOperationException("P1-1 regression: recovered canonical Rig2D part 'rigs/corrupt_arm' did not load blue (0,0,255,255) pixels.");
            }

            // 4g. P1-1: Failed/missing preview media recovery
            // (a) Missing .png created while hasLoadedState == false after an unrelated non-media hot-reload
            string p11Proj = Path.Combine(tempDir, "wave2_p11_recovery_proj");
            string p11ScenesDir = Path.Combine(p11Proj, "assets", "scenes");
            string p11UiDir = Path.Combine(p11Proj, "assets", "ui");
            string p11ShadersDir = Path.Combine(p11Proj, "assets", "shaders");
            string p11RawUiDir = Path.Combine(p11Proj, "raw_assets", "common", "ui");
            Directory.CreateDirectory(p11ScenesDir);
            Directory.CreateDirectory(p11UiDir);
            Directory.CreateDirectory(p11ShadersDir);
            Directory.CreateDirectory(p11RawUiDir);

            string p11UnloadedHealthyPng = Path.Combine(p11RawUiDir, "unused_healthy.png");
            string p11MissingPng = Path.Combine(p11RawUiDir, "late_created.png");
            string p11CorruptPng = Path.Combine(p11RawUiDir, "corrupt_recover.png");
            string p11ShaderPath = Path.Combine(p11ShadersDir, "unrelated.hlsl");
            string p11ScenePath = Path.Combine(p11ScenesDir, "p11.blevel.json");
            string p11UiPath = Path.Combine(p11UiDir, "p11.ui.json");

            WriteSolidTestPng(p11UnloadedHealthyPng, 8, 8, 10, 20, 30, 255);
            File.WriteAllText(p11ShaderPath, "// shader\n", new UTF8Encoding(false));

            var p11SceneDoc = new LevelDocument();
            p11SceneDoc.NewEmpty("p11_scene");
            LevelObjectData p11MissingObj = LevelObjectData.Default;
            p11MissingObj.Id = StringId.Hash("spr_late_created");
            p11MissingObj.Name = FixedString64.From("LateCreated");
            p11MissingObj.Kind = LevelObjectKind.Sprite;
            p11MissingObj.AssetName = FixedString256.From("ui/late_created");
            p11SceneDoc.Objects.Add(p11MissingObj);
            if (!p11SceneDoc.SaveAs(p11ScenePath, out saveErr))
            {
                throw new InvalidOperationException($"P1-1 scene save failed: {saveErr}");
            }

            var p11UiDoc = new UiDocument();
            p11UiDoc.Name = "p11_ui";
            p11UiDoc.Nodes.Clear();
            p11UiDoc.Nodes.Add(new UiLayoutNodeData
            {
                Id = StringId.Hash("p11_lbl"),
                IdText = FixedString64.From("p11_lbl"),
                Name = FixedString64.From("P11Label"),
                ParentIndex = -1,
                Kind = UiNodeKind.Label,
                Style = UiStyle.DefaultLabel(default, 0.45f),
                Text = FixedString256.From("Before"),
                Visible = 1,
            });
            if (!p11UiDoc.SaveAs(p11UiPath, out saveErr))
            {
                throw new InvalidOperationException($"P1-1 UI save failed: {saveErr}");
            }

            hotApp._stageAssets.UnloadProjectAssets(ref localWorld);
            hotApp._stageAssets.RefreshProjectIndex(p11Proj, ref localWorld, reloadLoadedAssets: true);
            hotApp._levelWorkspace.OpenSceneSingle(p11ScenePath, out _);
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, p11Proj);
            if (AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("ui/late_created"), out _))
            {
                throw new InvalidOperationException("P1-1(a) setup expected ui/late_created to be missing initially.");
            }

            // Unrelated non-media hot-reload must NOT wipe failed-asset recovery state
            File.WriteAllText(p11ShaderPath, "// shader v2\n", new UTF8Encoding(false));
            hotApp.ProcessHotReloadPaths(new[] { p11ShaderPath }, p11Proj, ref localWorld);

            // Creating the missing .png while hasLoadedState == false must dirty LevelWorkspace and load it
            WriteSolidTestPng(p11MissingPng, 10, 10, 64, 128, 255, 255);
            hotApp.ProcessHotReloadPaths(new[] { p11MissingPng }, p11Proj, ref localWorld);
            if (!hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("P1-1(a) regression: creating missing .png while hasLoadedState==false did not dirty LevelWorkspace.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, p11Proj);
            if (!AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("ui/late_created"), out SpriteRegionData lateCreatedRegion) ||
                (int)lateCreatedRegion.PixelSize.X != 10)
            {
                throw new InvalidOperationException("P1-1(a) regression: LevelWorkspace did not load newly created ui/late_created sprite.");
            }

            // (a2) Healthy unloaded .png edit while hasLoadedState == false must still no-op (not dirty workspaces)
            hotApp._stageAssets.UnloadProjectAssets(ref localWorld);
            hotApp._levelWorkspace.Scenes[0].Doc.Objects.Clear();
            hotApp._levelWorkspace.MarkSceneDirty();
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, p11Proj);
            WriteSolidTestPng(p11UnloadedHealthyPng, 8, 8, 11, 22, 33, 255);
            hotApp.ProcessHotReloadPaths(new[] { p11UnloadedHealthyPng }, p11Proj, ref localWorld);
            if (hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("P1-1 regression: editing a healthy unloaded .png while hasLoadedState==false spuriously dirtied LevelWorkspace.");
            }

            // (b) Corrupt .png fixed on disk in the same batch as a clean .ui.json reload AND after OpenDocumentFile
            File.WriteAllBytes(p11CorruptPng, new byte[] { 1, 2, 3, 4, 5, 6 });
            LevelObjectData p11CorruptObj = LevelObjectData.Default;
            p11CorruptObj.Id = StringId.Hash("spr_corrupt_recover");
            p11CorruptObj.Name = FixedString64.From("CorruptRecover");
            p11CorruptObj.Kind = LevelObjectKind.Sprite;
            p11CorruptObj.AssetName = FixedString256.From("ui/corrupt_recover");
            hotApp._levelWorkspace.Scenes[0].Doc.Objects.Add(p11CorruptObj);
            hotApp._stageAssets.RefreshProjectIndex(p11Proj, ref localWorld, reloadLoadedAssets: true);
            hotApp._levelWorkspace.MarkSceneDirty();
            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, p11Proj);
            if (AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("ui/corrupt_recover"), out _))
            {
                throw new InvalidOperationException("P1-1(b) setup expected corrupt_recover.png to fail decoding initially.");
            }

            // OpenDocumentFile calls ClearFailedCache() -> _failedFilePaths must survive
            if (!hotApp.OpenDocumentFile(p11UiPath, ref localWorld, ref localAlloc, p11Proj))
            {
                throw new InvalidOperationException("P1-1(b) setup failed to open p11.ui.json.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, p11Proj);

            // Fix corrupt_recover.png on disk and update clean p11.ui.json in the SAME hot-reload batch
            WriteSolidTestPng(p11CorruptPng, 12, 12, 255, 0, 255, 255);
            UiLayoutNodeData updatedP11UiNode = p11UiDoc.Nodes[0];
            updatedP11UiNode.Text = FixedString256.From("After");
            p11UiDoc.Nodes[0] = updatedP11UiNode;
            if (!p11UiDoc.SaveAs(p11UiPath, out saveErr))
            {
                throw new InvalidOperationException($"P1-1(b) UI update save failed: {saveErr}");
            }

            hotApp.ProcessHotReloadPaths(new[] { p11UiPath, p11CorruptPng }, p11Proj, ref localWorld);
            if (!hotApp._levelWorkspace.IsSceneDirty)
            {
                throw new InvalidOperationException("P1-1(b) regression: fixing corrupt .png in the same batch as clean .ui.json after OpenDocumentFile did not dirty LevelWorkspace.");
            }

            hotApp._levelWorkspace.EnsureSynced(ref localWorld, ref localAlloc, hotApp._stageAssets, p11Proj);
            if (!AssetSystem.TryFindSpriteRegion(in localWorld.Assets, StringId.Hash("ui/corrupt_recover"), out SpriteRegionData recoveredCorruptRegion) ||
                (int)recoveredCorruptRegion.PixelSize.X != 12 ||
                (int)recoveredCorruptRegion.PixelSize.Y != 12)
            {
                throw new InvalidOperationException("P1-1(b) regression: LevelWorkspace did not load recovered ui/corrupt_recover 12x12 sprite.");
            }

            // 5. Late-created raw_assets/ & assets/ directory watch attachment, P1-2 skip flags & P1-4 trailing separator (zero-sleep)
            string lateProj = Path.Combine(tempDir, "wave2_late_watch_proj");
            Directory.CreateDirectory(lateProj);
            watchPtr = localAlloc.Persistent.Alloc<AssetWatchState>(1, 64);
            AssetWatchSystem.Start(watchPtr, ref localAlloc.Persistent, maxWatches: 16, eventCapacity: 64, pollIntervalMs: 120, debounceMs: 40);

            hotApp.StartProjectWatches(watchPtr, lateProj);
            if (hotApp.HasAssetsWatch || hotApp.HasRawAssetsWatch || !hotApp.HasProjectFallbackWatch)
            {
                throw new InvalidOperationException("StartProjectWatches on empty project did not attach fallback project watch.");
            }

            if (!AssetWatchSystem.TryGetWatchFlags(watchPtr, hotApp.ProjectFallbackWatch, out AssetWatchFlags fallbackFlags) ||
                fallbackFlags != (AssetWatchFlags.SkipBuildAndHiddenDirs | AssetWatchFlags.SkipTopLevelBundlesAndBuild))
            {
                throw new InvalidOperationException($"P1-2 regression: fallback _projectWatch did not register SkipBuildAndHiddenDirs | SkipTopLevelBundlesAndBuild (got {fallbackFlags}).");
            }

            // Late-create assets/ -> focus regain attaches _assetsWatch and removes fallback _projectWatch
            Directory.CreateDirectory(Path.Combine(lateProj, "assets"));
            hotApp.HandleWindowFocusRegained(lateProj, ref localWorld, watchPtr);
            if (!hotApp.HasAssetsWatch || hotApp.HasRawAssetsWatch || hotApp.HasProjectFallbackWatch)
            {
                throw new InvalidOperationException("Focus regain failed to attach late-created assets/ watch and drop fallback watch.");
            }

            if (!AssetWatchSystem.TryGetWatchFlags(watchPtr, hotApp.AssetsWatch, out AssetWatchFlags assetsWatchFlags) ||
                assetsWatchFlags != AssetWatchFlags.SkipBuildAndHiddenDirs)
            {
                throw new InvalidOperationException($"P1-2 regression: _assetsWatch did not register SkipBuildAndHiddenDirs (got {assetsWatchFlags}).");
            }

            // Late-create raw_assets/ -> manual Asset Browser refresh attaches _rawAssetsWatch
            Directory.CreateDirectory(Path.Combine(lateProj, "raw_assets", "common"));
            hotApp.HandleManualAssetRefresh(lateProj, ref localWorld, watchPtr);
            if (!hotApp.HasAssetsWatch || !hotApp.HasRawAssetsWatch || hotApp.HasProjectFallbackWatch)
            {
                throw new InvalidOperationException("Manual Asset Browser refresh failed to attach late-created raw_assets/ watch.");
            }

            if (!AssetWatchSystem.TryGetWatchFlags(watchPtr, hotApp.RawAssetsWatch, out AssetWatchFlags rawWatchFlags) ||
                rawWatchFlags != AssetWatchFlags.SkipBuildAndHiddenDirs)
            {
                throw new InvalidOperationException($"P1-2 regression: _rawAssetsWatch did not register SkipBuildAndHiddenDirs (got {rawWatchFlags}).");
            }

            // Already attached -> idempotent false return with zero re-attachment (including trailing separator P1-4)
            AssetWatchHandle prevAssetsHandle = hotApp.AssetsWatch;
            AssetWatchHandle prevRawHandle = hotApp.RawAssetsWatch;
            if (hotApp.EnsureProjectWatchesAttached(watchPtr, lateProj))
            {
                throw new InvalidOperationException("EnsureProjectWatchesAttached returned true when both canonical watches were already active.");
            }

            if (hotApp.EnsureProjectWatchesAttached(watchPtr, lateProj + Path.DirectorySeparatorChar) ||
                hotApp.AssetsWatch != prevAssetsHandle ||
                hotApp.RawAssetsWatch != prevRawHandle ||
                hotApp.HasProjectFallbackWatch)
            {
                throw new InvalidOperationException("P1-4 regression: EnsureProjectWatchesAttached with trailing directory separator tore down or re-attached active watches.");
            }

            // Reverse order: start with only raw_assets/, then late-create assets/
            string lateProjRev = Path.Combine(tempDir, "wave2_late_watch_rev_proj");
            Directory.CreateDirectory(Path.Combine(lateProjRev, "raw_assets", "common"));
            hotApp.StartProjectWatches(watchPtr, lateProjRev);
            if (hotApp.HasAssetsWatch || !hotApp.HasRawAssetsWatch || hotApp.HasProjectFallbackWatch)
            {
                throw new InvalidOperationException("StartProjectWatches with only raw_assets/ did not attach _rawAssetsWatch cleanly.");
            }

            Directory.CreateDirectory(Path.Combine(lateProjRev, "assets"));
            if (!hotApp.EnsureProjectWatchesAttached(watchPtr, lateProjRev) ||
                !hotApp.HasAssetsWatch ||
                !hotApp.HasRawAssetsWatch ||
                hotApp.HasProjectFallbackWatch)
            {
                throw new InvalidOperationException("EnsureProjectWatchesAttached failed to attach late-created assets/ when raw_assets/ already existed.");
            }
        }
        finally
        {
            if (watchPtr != null)
            {
                hotApp.StopProjectWatches(watchPtr);
                AssetWatchSystem.Stop(watchPtr);
            }

            hotApp._playController.Dispose();
            hotApp._packController.Dispose();
            hotApp._vfxWorkspace.Dispose(ref localWorld, ref localAlloc);
            hotApp._levelWorkspace.Dispose(ref localWorld, ref localAlloc);
            hotApp._uiWorkspace.Dispose();
            hotApp._thumbnailCache.Dispose(hotApp._imguiRenderer);
            hotApp._stageAssets.Dispose(ref localWorld);
            localAlloc.Dispose();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunHotReloadAndCacheInvalidationSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void RunGeneralizedAssetPickersSelfTest(string tempDir)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;

        string proj = Path.Combine(tempDir, "wave3_pickers_proj");
        string rawCommon = Path.Combine(proj, "raw_assets", "common");
        string rawExtra = Path.Combine(proj, "raw_assets", "extra");
        string rawUi = Path.Combine(rawCommon, "ui");
        string rawVfx = Path.Combine(rawCommon, "vfx");
        string rawExtraVfx = Path.Combine(rawExtra, "vfx");
        string rawTex = Path.Combine(rawCommon, "textures");
        string rawProps = Path.Combine(rawCommon, "props");
        string rawRigs = Path.Combine(rawCommon, "rigs");
        string rawParts = Path.Combine(rawCommon, "parts");
        string rawFonts = Path.Combine(rawCommon, "fonts");
        string rawShaders = Path.Combine(rawCommon, "shaders");
        string assetsVfx = Path.Combine(proj, "assets", "vfx");
        string assetsLooks = Path.Combine(proj, "assets", "looks");
        string assetsScenes = Path.Combine(proj, "assets", "scenes");
        string assetsTilemaps = Path.Combine(proj, "assets", "tilemaps");
        string assetsShaders = Path.Combine(proj, "assets", "shaders");
        string assetsPostFxShaders = Path.Combine(assetsShaders, "postfx");
        string extVfxDir = Path.Combine(proj, "ext_vfx");
        string extTileDir = Path.Combine(proj, "ext_tilemaps");
        string bundlesDir = Path.Combine(proj, "bundles");

        Directory.CreateDirectory(rawUi);
        Directory.CreateDirectory(rawVfx);
        Directory.CreateDirectory(rawExtraVfx);
        Directory.CreateDirectory(rawTex);
        Directory.CreateDirectory(rawProps);
        Directory.CreateDirectory(rawRigs);
        Directory.CreateDirectory(rawParts);
        Directory.CreateDirectory(rawFonts);
        Directory.CreateDirectory(rawShaders);
        Directory.CreateDirectory(assetsVfx);
        Directory.CreateDirectory(assetsLooks);
        Directory.CreateDirectory(assetsScenes);
        Directory.CreateDirectory(assetsTilemaps);
        Directory.CreateDirectory(assetsPostFxShaders);
        Directory.CreateDirectory(extVfxDir);
        Directory.CreateDirectory(extTileDir);
        Directory.CreateDirectory(bundlesDir);

        // 1. Author test media & documents covering every picker category
        WriteSolidTestPng(Path.Combine(rawUi, "panel.png"), 16, 16, 40, 120, 220, 255);
        WriteSolidTestPng(Path.Combine(rawVfx, "spark.png"), 16, 16, 255, 200, 60, 255);
        WriteSolidTestPng(Path.Combine(rawExtraVfx, "spark.png"), 16, 16, 220, 90, 40, 255);
        WriteSolidTestPng(Path.Combine(rawTex, "noise.png"), 16, 16, 160, 160, 160, 255);
        WriteSolidTestPng(Path.Combine(rawParts, "body.png"), 16, 16, 90, 210, 110, 255);

        byte[] crateGlb = GlbBuilder.BuildGlb(GlbBuilder.CreateBoxSpec(Vec3.One, ColorF.White, metallic: 0.1f, roughness: 0.6f));
        File.WriteAllBytes(Path.Combine(rawProps, "crate.glb"), crateGlb);

        string extGltfPath = Path.Combine(rawProps, "ext_model.gltf");
        string extBinPath = Path.Combine(rawProps, "ext_model.bin");
        string extAlbedoPath = Path.Combine(rawProps, "ext_albedo.png");
        WriteSolidTestPng(extAlbedoPath, 16, 16, 200, 50, 180, 255);
        WriteExternalTestGltf(extGltfPath, extBinPath, "ext_model.bin", "ext_albedo.png", scale: 1.0f);

        string mainFontPath = Path.Combine(rawFonts, "main.ttf");
        string bodyFontPath = Path.Combine(rawFonts, "body.ttf");
        string looseFontPath = Path.Combine(proj, "assets", "loose_font.ttf");
        using (Stream? fontStream = typeof(EditorApp).Assembly.GetManifestResourceStream("BringEditor.Fonts.Inter-Regular.ttf"))
        {
            if (fontStream == null)
            {
                throw new InvalidOperationException("Embedded Inter-Regular.ttf missing for Wave 3 self-test.");
            }

            using var ms = new MemoryStream();
            fontStream.CopyTo(ms);
            byte[] fontBytes = ms.ToArray();
            File.WriteAllBytes(mainFontPath, fontBytes);
            File.WriteAllBytes(bodyFontPath, fontBytes);
            File.WriteAllBytes(looseFontPath, fontBytes);
        }

        string rigPath = Path.Combine(rawRigs, "hero.rig2d.json");
        const string HeroRigV1 = """
            {
              "name": "hero",
              "pixelsPerUnit": 100,
              "bones": [
                { "name": "root", "x": 0, "y": 0 }
              ],
              "slots": [
                { "name": "body_slot", "bone": "root", "attachment": "body_att" }
              ],
              "skins": {
                "default": {
                  "body_slot": {
                    "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                  }
                },
                "armored": {
                  "body_slot": {
                    "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                  }
                },
                "idle": {
                  "body_slot": {
                    "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                  }
                }
              },
              "animations": {
                "idle": { "duration": 0.5 },
                "attack": { "duration": 0.35 }
              }
            }
            """;
        File.WriteAllText(rigPath, HeroRigV1, new UTF8Encoding(false));

        const string CommonPackJson = """
            {
              "compression": "lz4",
              "sprites": [
                { "path": "ui/panel.png", "name": "hud_panel", "slice": [4, 4, 4, 4] },
                { "path": "textures/noise.png", "name": "tile_noise", "atlas": false }
              ],
              "fonts": [
                { "path": "fonts/main.ttf", "name": "game_font", "pixelSize": 48, "atlasSize": 512, "sdfPadding": 6 }
              ]
            }
            """;
        File.WriteAllText(Path.Combine(rawCommon, "pack.json"), CommonPackJson, new UTF8Encoding(false));

        File.WriteAllText(Path.Combine(assetsShaders, "hologram_energy.hlsl"), "// dummy shader\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(assetsPostFxShaders, "filmic_grade.hlsl"), "// dummy postfx shader\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(rawShaders, "spark_custom.hlsl"), "// dummy raw shader\n", new UTF8Encoding(false));

        VfxPresetData firePreset = VfxPresetData.Default;
        firePreset.Name = FixedString64.From("fire");
        firePreset.EmitRate = 55f;
        string fireVfxPath = Path.Combine(assetsVfx, "fire.vfx.json");
        VfxDataSystem.SaveToFile(fireVfxPath, in firePreset, indented: true);

        VfxPresetData icePreset = VfxPresetData.Default;
        icePreset.Name = FixedString64.From("ice");
        icePreset.EmitRate = 28f;
        string iceVfxPath = Path.Combine(assetsVfx, "ice.vfx.json");
        VfxDataSystem.SaveToFile(iceVfxPath, in icePreset, indented: true);

        string corruptVfxPath = Path.Combine(assetsVfx, "corrupt.vfx.json");
        File.WriteAllText(corruptVfxPath, "{ broken vfx json", new UTF8Encoding(false));

        VfxPresetData strayRawVfx = VfxPresetData.Default;
        strayRawVfx.Name = FixedString64.From("stray");
        VfxDataSystem.SaveToFile(Path.Combine(rawCommon, "stray.vfx.json"), in strayRawVfx, indented: true);

        VfxPresetData extVfxPreset = VfxPresetData.Default;
        extVfxPreset.Name = FixedString64.From("ext_custom");
        extVfxPreset.EmitRate = 42f;
        string extVfxPath = Path.Combine(extVfxDir, "custom.vfx.json");
        VfxDataSystem.SaveToFile(extVfxPath, in extVfxPreset, indented: true);

        VfxPresetData outsideVfx = VfxPresetData.Default;
        outsideVfx.Name = FixedString64.From("outside");
        string outsideVfxPath = Path.Combine(tempDir, "outside_vfx.vfx.json");
        VfxDataSystem.SaveToFile(outsideVfxPath, in outsideVfx, indented: true);

        LookPresetData dayLook = LookPresetData.Default;
        dayLook.Name = FixedString64.From("day");
        string dayLookPath = Path.Combine(assetsLooks, "day.look.json");
        LookDataSystem.SaveToFile(dayLookPath, in dayLook, indented: true);

        const string MinimalTmj = """
            {
              "type": "map",
              "width": 2,
              "height": 2,
              "tilewidth": 16,
              "tileheight": 16,
              "layers": [
                { "name": "solid", "type": "tilelayer", "width": 2, "height": 2, "data": [1, 0, 0, 1] }
              ]
            }
            """;
        const string MinimalLdtk = """
            {
              "jsonVersion": "1.5.3",
              "levels": [
                {
                  "identifier": "L0",
                  "pxWid": 32,
                  "pxHei": 32,
                  "layerInstances": [
                    { "__identifier": "Collisions", "__type": "IntGrid", "__cWid": 2, "__cHei": 2, "__gridSize": 16, "intGridCsv": [1, 0, 0, 1] }
                  ]
                }
              ]
            }
            """;
        string dungeonTmjPath = Path.Combine(assetsTilemaps, "dungeon.tmj");
        string overworldLdtkPath = Path.Combine(assetsTilemaps, "overworld.ldtk");
        string extTmjPath = Path.Combine(extTileDir, "legacy.tmj");
        File.WriteAllText(dungeonTmjPath, MinimalTmj, new UTF8Encoding(false));
        File.WriteAllText(overworldLdtkPath, MinimalLdtk, new UTF8Encoding(false));
        File.WriteAllText(extTmjPath, MinimalTmj, new UTF8Encoding(false));

        // Stray non-pack-indexed media & stray raw_assets/ tilemap must be excluded from packed-key & tilemap pickers
        WriteSolidTestPng(Path.Combine(proj, "assets", "loose_sheet.png"), 16, 16, 180, 40, 90, 255);
        File.WriteAllBytes(Path.Combine(proj, "assets", "loose_model.glb"), crateGlb);
        File.WriteAllText(Path.Combine(proj, "assets", "loose_rig.rig2d.json"), HeroRigV1, new UTF8Encoding(false));
        WriteSolidTestPng(Path.Combine(proj, "raw_assets", "unbundled.png"), 16, 16, 50, 180, 190, 255);
        File.WriteAllText(Path.Combine(rawCommon, "stray_map.tmj"), MinimalTmj, new UTF8Encoding(false));

        // Stray .bpack files must remain excluded everywhere
        File.WriteAllBytes(Path.Combine(proj, "assets", "stray.bpack"), new byte[] { 0x42, 0x50, 0x4B, 0x31 });
        File.WriteAllBytes(Path.Combine(bundlesDir, "common.bpack"), new byte[] { 0x42, 0x50, 0x4B, 0x31 });

        // Built-in model key contract: only the 4 built-in glTF keys are valid models (CheckerFloorAsset is a MeshAssetData only)
        if (!PreviewStageAssets.IsBuiltInModelKey(PreviewStageAssets.PreviewBoxAsset) ||
            !PreviewStageAssets.IsBuiltInModelKey(PreviewStageAssets.PreviewCrystalAsset) ||
            !PreviewStageAssets.IsBuiltInModelKey(PreviewStageAssets.PreviewSphereAsset) ||
            !PreviewStageAssets.IsBuiltInModelKey(PreviewStageAssets.PreviewPillarAsset) ||
            PreviewStageAssets.IsBuiltInModelKey(PreviewStageAssets.CheckerFloorAsset))
        {
            throw new InvalidOperationException("PreviewStageAssets.IsBuiltInModelKey contract mismatch (CheckerFloorAsset must not be a built-in model key).");
        }

        // 2. Verify AssetBrowserPanel.TryClassify & typed cached picker lists (ZERO per-frame disk I/O)
        if (!AssetBrowserPanel.TryClassify("fonts/main.ttf", out AssetCategory ttfCat) || ttfCat != AssetCategory.Fonts ||
            !AssetBrowserPanel.TryClassify("assets/shaders/hologram_energy.hlsl", out AssetCategory hlslCat) || hlslCat != AssetCategory.Shaders ||
            AssetBrowserPanel.TryClassify("bundles/common.bpack", out _))
        {
            throw new InvalidOperationException("AssetBrowserPanel.TryClassify failed for .ttf, .hlsl, or .bpack exclusion.");
        }

        EngineAllocators localAlloc = EngineAllocators.Create(
            persistentBytes: 16 * 1024 * 1024,
            frameBytes: 2 * 1024 * 1024,
            scratchBytes: 8 * 1024 * 1024,
            dynamicBytes: 1 * 1024 * 1024);
        EngineWorld localWorld = EngineWorld.Create(ref localAlloc.Persistent, maxEntities: 2048, maxParticles: 4096);
        var app = new EditorApp(new EditorLaunchOptions { Headless = true, ProjectDir = proj });
        try
        {
            app._stageAssets.Initialize(ref localWorld, ref localAlloc);
            app._vfxWorkspace.Initialize(ref localWorld, ref localAlloc, app._stageAssets);
            app._levelWorkspace.Initialize(ref localWorld, ref localAlloc, app._stageAssets, proj);
            app._uiWorkspace.Initialize(ref localWorld, ref localAlloc, app._stageAssets, proj);
            app._assetBrowser.SetProjectRoot(proj);
            app._stageAssets.RefreshProjectIndex(proj);

            AssetBrowserPanel browser = app._assetBrowser;
            for (int i = 0; i < browser.Items.Count; i++)
            {
                if (browser.Items[i].FileName.EndsWith(".bpack", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Compiled .bpack leaked into AssetBrowserPanel.Items: '{browser.Items[i].RelativePath}'.");
                }
            }

            // Reference stability proves cached lists/options are built once in Refresh() with zero per-frame allocations
            if (!ReferenceEquals(browser.ModelPickerOptions, browser.ModelPickerOptions) ||
                !ReferenceEquals(browser.SpriteRegionPickerOptions, browser.SpriteRegionPickerOptions) ||
                !ReferenceEquals(browser.StandaloneTexturePickerOptions, browser.StandaloneTexturePickerOptions) ||
                !ReferenceEquals(browser.AllSpritePickerOptions, browser.AllSpritePickerOptions) ||
                !ReferenceEquals(browser.Rig2DPickerOptions, browser.Rig2DPickerOptions) ||
                !ReferenceEquals(browser.VfxPickerOptions, browser.VfxPickerOptions) ||
                !ReferenceEquals(browser.LookPickerOptions, browser.LookPickerOptions) ||
                !ReferenceEquals(browser.TilemapPickerOptions, browser.TilemapPickerOptions) ||
                !ReferenceEquals(browser.FontPickerOptions, browser.FontPickerOptions) ||
                !ReferenceEquals(browser.ShaderPickerOptions, browser.ShaderPickerOptions))
            {
                throw new InvalidOperationException("AssetBrowserPanel picker option arrays are not cached stably across reads.");
            }

            AssertPickerOptionValues(browser.ModelPickerOptions, new[] { "props/crate", "props/ext_model" }, "ModelPickerOptions");
            AssertPickerOptionValues(browser.SpriteRegionPickerOptions, new[] { "hud_panel", "parts/body", "vfx/spark" }, "SpriteRegionPickerOptions");
            AssertPickerOptionValues(browser.StandaloneTexturePickerOptions, new[] { "tile_noise" }, "StandaloneTexturePickerOptions");
            AssertPickerOptionValues(browser.AllSpritePickerOptions, new[] { "hud_panel", "parts/body", "tile_noise", "vfx/spark" }, "AllSpritePickerOptions");
            AssertPickerOptionValues(browser.Rig2DPickerOptions, new[] { "rigs/hero" }, "Rig2DPickerOptions");
            AssertPickerOptionValues(browser.VfxPickerOptions, new[] { "assets/vfx/corrupt.vfx.json", "assets/vfx/fire.vfx.json", "assets/vfx/ice.vfx.json" }, "VfxPickerOptions");
            AssertPickerOptionValues(browser.LookPickerOptions, new[] { "assets/looks/day.look.json" }, "LookPickerOptions");
            AssertPickerOptionValues(browser.TilemapPickerOptions, new[] { "assets/tilemaps/dungeon.tmj", "assets/tilemaps/overworld.ldtk" }, "TilemapPickerOptions");
            AssertPickerOptionValues(browser.FontPickerOptions, new[] { "fonts/body", "game_font" }, "FontPickerOptions");
            AssertPickerOptionValues(browser.ShaderPickerOptions, new[] { "hologram_energy", "postfx/filmic_grade", "spark_custom" }, "ShaderPickerOptions");

            // Verify stray non-pack-indexed media & raw_assets/ tilemap were scanned into Items yet excluded from picker lists
            ProjectAssetItem looseSheetItem = FindItemByRelativePath(browser.Items, "assets/loose_sheet.png");
            ProjectAssetItem looseModelItem = FindItemByRelativePath(browser.Items, "assets/loose_model.glb");
            ProjectAssetItem looseRigItem = FindItemByRelativePath(browser.Items, "assets/loose_rig.rig2d.json");
            ProjectAssetItem looseFontItem = FindItemByRelativePath(browser.Items, "assets/loose_font.ttf");
            ProjectAssetItem unbundledPngItem = FindItemByRelativePath(browser.Items, "raw_assets/unbundled.png");
            _ = FindItemByRelativePath(browser.Items, "raw_assets/common/stray_map.tmj");
            if (looseSheetItem.IsPackIndexed ||
                looseModelItem.IsPackIndexed ||
                looseRigItem.IsPackIndexed ||
                looseFontItem.IsPackIndexed ||
                unbundledPngItem.IsPackIndexed)
            {
                throw new InvalidOperationException("Stray assets/ or unbundled raw_assets/ media was unexpectedly marked IsPackIndexed.");
            }

            // Verify 9-Slice and Standalone badges
            if (browser.SpriteRegionPickerOptions[0].Badge != "9-Slice" ||
                browser.StandaloneTexturePickerOptions[0].Badge != "Standalone")
            {
                throw new InvalidOperationException("Expected 9-Slice and Standalone picker badges on indexed sprite options.");
            }

            // 3. LevelWorkspace kind-filtered asset visibility rules
            if (LevelWorkspace.KindUsesAssetName(LevelObjectKind.Empty) ||
                LevelWorkspace.KindUsesAssetName(LevelObjectKind.PointLight) ||
                LevelWorkspace.KindUsesAssetName(LevelObjectKind.Camera) ||
                !LevelWorkspace.KindUsesAssetName(LevelObjectKind.GltfModel) ||
                !LevelWorkspace.KindUsesAssetName(LevelObjectKind.Sprite) ||
                !LevelWorkspace.KindUsesAssetName(LevelObjectKind.Rig2D) ||
                !LevelWorkspace.KindUsesAssetName(LevelObjectKind.ParticleEmitter) ||
                !LevelWorkspace.KindUsesAssetName(LevelObjectKind.Text) ||
                !LevelWorkspace.KindUsesAssetName(LevelObjectKind.Tilemap))
            {
                throw new InvalidOperationException("LevelWorkspace.KindUsesAssetName visibility matrix mismatch.");
            }

            for (int k = 0; k <= (int)LevelObjectKind.Tilemap; k++)
            {
                LevelObjectKind kind = (LevelObjectKind)k;
                bool expectedSec = kind == LevelObjectKind.Rig2D;
                if (LevelWorkspace.KindUsesSecondaryAssetName(kind) != expectedSec)
                {
                    throw new InvalidOperationException($"LevelWorkspace.KindUsesSecondaryAssetName mismatch for {kind}.");
                }
            }

            // 4. LevelWorkspace pickers, Undo/Redo, standalone sprite draw-mode clamp, VFX & Tilemap cache + path safety
            LevelWorkspace lv = app._levelWorkspace;
            lv.ResetToSingleNewScene(withStarterContent: false);

            var spriteObj = LevelObjectData.Default;
            spriteObj.Name = FixedString64.From("PanelSprite");
            spriteObj.Kind = LevelObjectKind.Sprite;
            spriteObj.SpriteDrawMode = SpriteDrawMode.Sliced;
            spriteObj.AssetName = FixedString256.From("hud_panel");
            lv.ActiveScene.Doc.Objects.Add(spriteObj);

            var rigObj = LevelObjectData.Default;
            rigObj.Name = FixedString64.From("HeroRig");
            rigObj.Kind = LevelObjectKind.Rig2D;
            rigObj.AssetName = FixedString256.From("rigs/hero");
            rigObj.SecondaryAssetName = FixedString256.From("idle");
            lv.ActiveScene.Doc.Objects.Add(rigObj);

            var vfxObj = LevelObjectData.Default;
            vfxObj.Name = FixedString64.From("FireEmitter");
            vfxObj.Kind = LevelObjectKind.ParticleEmitter;
            vfxObj.AssetName = FixedString256.From("assets/vfx/fire.vfx.json");
            lv.ActiveScene.Doc.Objects.Add(vfxObj);

            lv.ActiveScene.Doc.CommitUndo();
            lv.ActiveScene.Doc.IsDirty = false;
            lv.MarkSceneDirty();
            lv.EnsureSynced(ref localWorld, ref localAlloc, app._stageAssets, proj);

            // No-op SetObjectAssetName does not dirty or push undo
            if (lv.SetObjectAssetName(0, 0, "hud_panel") || lv.ActiveScene.Doc.IsDirty)
            {
                throw new InvalidOperationException("No-op SetObjectAssetName dirtied level document.");
            }

            // Switching Sprite to standalone texture clamps Sliced -> Simple + Undo/Redo restores cleanly
            if (!lv.SetObjectAssetName(0, 0, "tile_noise", isStandaloneSprite: true) ||
                lv.ActiveScene.Doc.Objects[0].AssetName.ToString() != "tile_noise" ||
                lv.ActiveScene.Doc.Objects[0].SpriteDrawMode != SpriteDrawMode.Simple ||
                !lv.ActiveScene.Doc.IsDirty)
            {
                throw new InvalidOperationException("SetObjectAssetName failed to switch Sprite to standalone texture or clamp Sliced -> Simple.");
            }

            if (!lv.TryUndo() ||
                lv.ActiveScene.Doc.Objects[0].AssetName.ToString() != "hud_panel" ||
                lv.ActiveScene.Doc.Objects[0].SpriteDrawMode != SpriteDrawMode.Sliced)
            {
                throw new InvalidOperationException("LevelWorkspace Undo failed to restore Sprite AssetName and SpriteDrawMode.");
            }

            if (!lv.TryRedo() ||
                lv.ActiveScene.Doc.Objects[0].AssetName.ToString() != "tile_noise" ||
                lv.ActiveScene.Doc.Objects[0].SpriteDrawMode != SpriteDrawMode.Simple)
            {
                throw new InvalidOperationException("LevelWorkspace Redo failed to re-apply Sprite AssetName.");
            }

            lv.TryUndo();

            // Rig2D SecondaryAssetName clip/skin discovery (clips first, clip-shadowed 'idle' skin omitted, handle-cached)
            IReadOnlyList<AssetPickerOption> rigSecOpts1 = lv.GetRig2DSecondaryOptions(in localWorld, "rigs/hero", out bool rigLoaded1);
            IReadOnlyList<AssetPickerOption> rigSecOpts2 = lv.GetRig2DSecondaryOptions(in localWorld, "rigs/hero", out bool rigLoaded2);
            if (!rigLoaded1 || !rigLoaded2 || !ReferenceEquals(rigSecOpts1, rigSecOpts2))
            {
                throw new InvalidOperationException("GetRig2DSecondaryOptions did not cache options for loaded Rig2D handle.");
            }

            AssertPickerOptionValues(rigSecOpts1, new[] { "attack", "idle", "armored", "default" }, "Rig2DSecondaryOptions");
            if (rigSecOpts1[0].Badge != "Clip" ||
                rigSecOpts1[1].Badge != "Clip" ||
                rigSecOpts1[2].Badge != "Skin" ||
                rigSecOpts1[3].Badge != "Skin")
            {
                throw new InvalidOperationException("Rig2DSecondaryOptions badges did not order Clips before Skins.");
            }

            IReadOnlyList<AssetPickerOption> missingRigSec = lv.GetRig2DSecondaryOptions(in localWorld, "rigs/missing_rig", out bool missingRigLoaded);
            if (missingRigLoaded || missingRigSec.Count != 0)
            {
                throw new InvalidOperationException("Unloaded Rig2D unexpectedly reported loaded secondary options.");
            }

            // World-swap / handle-reuse regression: a fresh EngineWorld with a different Rig2D having identical (clipCount, skinCount)
            // at the exact same slot 0 / gen 1 handle must NOT serve stale cached clip/skin options.
            EngineAllocators altRigAlloc = EngineAllocators.Create(
                persistentBytes: 4 * 1024 * 1024,
                frameBytes: 512 * 1024,
                scratchBytes: 1 * 1024 * 1024,
                dynamicBytes: 256 * 1024);
            try
            {
                EngineWorld altRigWorld = EngineWorld.Create(ref altRigAlloc.Persistent, maxEntities: 64, maxParticles: 64);
                const string AltRigSameCounts = """
                    {
                      "name": "hero_alt",
                      "pixelsPerUnit": 100,
                      "bones": [
                        { "name": "root", "x": 0, "y": 0 }
                      ],
                      "slots": [
                        { "name": "body_slot", "bone": "root", "attachment": "body_att" }
                      ],
                      "skins": {
                        "default": {
                          "body_slot": {
                            "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                          }
                        },
                        "shadow": {
                          "body_slot": {
                            "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                          }
                        },
                        "dash": {
                          "body_slot": {
                            "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                          }
                        }
                      },
                      "animations": {
                        "dash": { "duration": 0.25 },
                        "jump": { "duration": 0.45 }
                      }
                    }
                    """;
                byte[] altRigBrig = Rig2DCompiler.CompileFromJsonBytes(Encoding.UTF8.GetBytes(AltRigSameCounts), "hero_alt");
                Rig2DAssetHandle altRigHandle = Rig2DLoader.LoadFromMemory(
                    altRigBrig,
                    ref altRigAlloc.Persistent,
                    ref altRigWorld.Rigs,
                    BundleId.Invalid,
                    nameOverride: StringId.Hash("rigs/hero"));
                Rig2DAssetHandle origRigHandle = Rig2DSystem.FindAsset(in localWorld.Rigs, StringId.Hash("rigs/hero"));
                if (!altRigHandle.IsValid || altRigHandle != origRigHandle)
                {
                    throw new InvalidOperationException($"Expected fresh-world Rig2D handle collision (orig={origRigHandle}, alt={altRigHandle}).");
                }

                IReadOnlyList<AssetPickerOption> altRigOpts = lv.GetRig2DSecondaryOptions(in altRigWorld, "rigs/hero", out bool altRigLoaded);
                if (!altRigLoaded)
                {
                    throw new InvalidOperationException("GetRig2DSecondaryOptions failed to detect Rig2D in fresh EngineWorld.");
                }

                AssertPickerOptionValues(altRigOpts, new[] { "dash", "jump", "default", "shadow" }, "Rig2DSecondaryOptionsFreshWorld");
                if (altRigOpts[0].Badge != "Clip" ||
                    altRigOpts[1].Badge != "Clip" ||
                    altRigOpts[2].Badge != "Skin" ||
                    altRigOpts[3].Badge != "Skin")
                {
                    throw new InvalidOperationException("Fresh-world Rig2DSecondaryOptions badges did not order Clips before Skins.");
                }

                lv.InvalidateLookResolutionCache();
                IReadOnlyList<AssetPickerOption> restoredRigOpts = lv.GetRig2DSecondaryOptions(in localWorld, "rigs/hero", out bool restoredRigLoaded);
                if (!restoredRigLoaded)
                {
                    throw new InvalidOperationException("GetRig2DSecondaryOptions failed to rebuild after InvalidateLookResolutionCache.");
                }

                AssertPickerOptionValues(restoredRigOpts, new[] { "attack", "idle", "armored", "default" }, "Rig2DSecondaryOptionsRestored");
            }
            finally
            {
                altRigAlloc.Dispose();
            }

            // SecondaryAssetName Undo/Redo
            if (lv.SetObjectSecondaryAssetName(0, 1, "idle") ||
                !lv.SetObjectSecondaryAssetName(0, 1, "attack") ||
                lv.ActiveScene.Doc.Objects[1].SecondaryAssetName.ToString() != "attack" ||
                !lv.TryUndo() ||
                lv.ActiveScene.Doc.Objects[1].SecondaryAssetName.ToString() != "idle" ||
                !lv.TryRedo() ||
                lv.ActiveScene.Doc.Objects[1].SecondaryAssetName.ToString() != "attack")
            {
                throw new InvalidOperationException("SetObjectSecondaryAssetName Undo/Redo verification failed.");
            }

            // Rig2D hot-reload adds new clip 'run' -> generational handle change automatically refreshes cached secondary options
            const string HeroRigV2 = """
                {
                  "name": "hero",
                  "pixelsPerUnit": 100,
                  "bones": [
                    { "name": "root", "x": 0, "y": 0 }
                  ],
                  "slots": [
                    { "name": "body_slot", "bone": "root", "attachment": "body_att" }
                  ],
                  "skins": {
                    "default": {
                      "body_slot": {
                        "body_att": { "type": "region", "image": "parts/body", "width": 32, "height": 32 }
                      }
                    }
                  },
                  "animations": {
                    "idle": { "duration": 0.5 },
                    "attack": { "duration": 0.35 },
                    "run": { "duration": 0.4 }
                  }
                }
                """;
            File.WriteAllText(rigPath, HeroRigV2, new UTF8Encoding(false));
            app.ProcessHotReloadPaths(new[] { rigPath }, proj, ref localWorld);
            lv.EnsureSynced(ref localWorld, ref localAlloc, app._stageAssets, proj);
            IReadOnlyList<AssetPickerOption> rigSecReloaded = lv.GetRig2DSecondaryOptions(in localWorld, "rigs/hero", out bool rigLoadedAfter);
            if (!rigLoadedAfter)
            {
                throw new InvalidOperationException("Reloaded Rig2D did not report loaded secondary options.");
            }

            AssertPickerOptionValues(rigSecReloaded, new[] { "attack", "idle", "run", "default" }, "Rig2DSecondaryOptionsReloaded");

            // Event-driven VFX & Tilemap resolution cache proof (zero per-frame File.Exists) + path safety
            VfxPresetResolution projVfxRes = lv.ResolveVfxPreset("assets/vfx/fire.vfx.json", browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution extVfxRes = lv.ResolveVfxPreset("ext_vfx/custom.vfx.json", browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution travVfxRes = lv.ResolveVfxPreset("../outside_vfx.vfx.json", browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution nonVfxRes = lv.ResolveVfxPreset("assets/looks/day.look.json", browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution rootedAbsVfxRes = lv.ResolveVfxPreset(fireVfxPath, browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution leadingSlashVfxRes = lv.ResolveVfxPreset("/assets/vfx/fire.vfx.json", browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution leadingBackslashVfxRes = lv.ResolveVfxPreset("\\assets\\vfx\\fire.vfx.json", browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution driveRelVfxRes = lv.ResolveVfxPreset("C:assets/vfx/fire.vfx.json", browser.VfxAssets, browser.Revision, proj);
            if (projVfxRes.Kind != LookPresetResolutionKind.ProjectAsset || !projVfxRes.CanOpenInVfx ||
                extVfxRes.Kind != LookPresetResolutionKind.ExternalResolved || !extVfxRes.CanOpenInVfx ||
                travVfxRes.Kind != LookPresetResolutionKind.MissingOrInvalid || travVfxRes.CanOpenInVfx ||
                nonVfxRes.Kind != LookPresetResolutionKind.MissingOrInvalid || nonVfxRes.CanOpenInVfx ||
                rootedAbsVfxRes.Kind != LookPresetResolutionKind.MissingOrInvalid || rootedAbsVfxRes.CanOpenInVfx ||
                leadingSlashVfxRes.Kind != LookPresetResolutionKind.MissingOrInvalid || leadingSlashVfxRes.CanOpenInVfx ||
                leadingBackslashVfxRes.Kind != LookPresetResolutionKind.MissingOrInvalid || leadingBackslashVfxRes.CanOpenInVfx ||
                driveRelVfxRes.Kind != LookPresetResolutionKind.MissingOrInvalid || driveRelVfxRes.CanOpenInVfx)
            {
                throw new InvalidOperationException(
                    $"ResolveVfxPreset classification mismatch (proj={projVfxRes.Kind}, ext={extVfxRes.Kind}, trav={travVfxRes.Kind}, nonVfx={nonVfxRes.Kind}, abs={rootedAbsVfxRes.Kind}, slash={leadingSlashVfxRes.Kind}, bslash={leadingBackslashVfxRes.Kind}, drive={driveRelVfxRes.Kind}).");
            }

            // Delete ext_vfx/custom.vfx.json without refreshing -> cache hit still returns ExternalResolved (proves 0 disk I/O)
            File.Delete(extVfxPath);
            VfxPresetResolution cachedExtVfxRes = lv.ResolveVfxPreset("ext_vfx/custom.vfx.json", browser.VfxAssets, browser.Revision, proj);
            if (cachedExtVfxRes.Kind != LookPresetResolutionKind.ExternalResolved)
            {
                throw new InvalidOperationException("ResolveVfxPreset hit disk instead of serving cached resolution.");
            }

            browser.Refresh();
            VfxPresetResolution afterDeleteVfxRes = lv.ResolveVfxPreset("ext_vfx/custom.vfx.json", browser.VfxAssets, browser.Revision, proj);
            if (afterDeleteVfxRes.Kind != LookPresetResolutionKind.MissingOrInvalid || afterDeleteVfxRes.CanOpenInVfx)
            {
                throw new InvalidOperationException("ResolveVfxPreset did not invalidate cache after AssetBrowserPanel.Refresh().");
            }

            VfxDataSystem.SaveToFile(extVfxPath, in extVfxPreset, indented: true);
            browser.Refresh();

            TilemapAssetResolution projTileRes = lv.ResolveTilemapAsset("assets/tilemaps/dungeon.tmj", browser.TilemapAssets, browser.Revision, proj);
            TilemapAssetResolution extTileRes = lv.ResolveTilemapAsset("ext_tilemaps/legacy.tmj", browser.TilemapAssets, browser.Revision, proj);
            TilemapAssetResolution travTileRes = lv.ResolveTilemapAsset("../outside_tilemap.tmj", browser.TilemapAssets, browser.Revision, proj);
            if (projTileRes.Kind != LookPresetResolutionKind.ProjectAsset ||
                extTileRes.Kind != LookPresetResolutionKind.ExternalResolved ||
                travTileRes.Kind != LookPresetResolutionKind.MissingOrInvalid)
            {
                throw new InvalidOperationException($"ResolveTilemapAsset classification mismatch (proj={projTileRes.Kind}, ext={extTileRes.Kind}, trav={travTileRes.Kind}).");
            }

            File.Delete(extTmjPath);
            TilemapAssetResolution cachedTileRes = lv.ResolveTilemapAsset("ext_tilemaps/legacy.tmj", browser.TilemapAssets, browser.Revision, proj);
            if (cachedTileRes.Kind != LookPresetResolutionKind.ExternalResolved)
            {
                throw new InvalidOperationException("ResolveTilemapAsset hit disk instead of serving cached resolution.");
            }

            browser.Refresh();
            TilemapAssetResolution afterDeleteTileRes = lv.ResolveTilemapAsset("ext_tilemaps/legacy.tmj", browser.TilemapAssets, browser.Revision, proj);
            if (afterDeleteTileRes.Kind != LookPresetResolutionKind.MissingOrInvalid)
            {
                throw new InvalidOperationException("ResolveTilemapAsset did not invalidate cache after Refresh().");
            }

            File.WriteAllText(extTmjPath, MinimalTmj, new UTF8Encoding(false));
            browser.Refresh();

            // Cache invalidation on projectRoot change + bounded cache growth (> 64 distinct keys) for VFX & Tilemap
            string altProjRoot = Path.Combine(tempDir, "wave3_alt_root");
            Directory.CreateDirectory(altProjRoot);
            VfxPresetResolution vfxPrimeRes = lv.ResolveVfxPreset("ext_vfx/custom.vfx.json", browser.VfxAssets, browser.Revision, proj);
            VfxPresetResolution vfxAltRootRes = lv.ResolveVfxPreset("ext_vfx/custom.vfx.json", browser.VfxAssets, browser.Revision, altProjRoot);
            VfxPresetResolution vfxBackRootRes = lv.ResolveVfxPreset("ext_vfx/custom.vfx.json", browser.VfxAssets, browser.Revision, proj);
            if (vfxPrimeRes.Kind != LookPresetResolutionKind.ExternalResolved ||
                vfxAltRootRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                vfxBackRootRes.Kind != LookPresetResolutionKind.ExternalResolved)
            {
                throw new InvalidOperationException(
                    $"ResolveVfxPreset failed to invalidate cache on projectRoot change (prime={vfxPrimeRes.Kind}, alt={vfxAltRootRes.Kind}, back={vfxBackRootRes.Kind}).");
            }

            TilemapAssetResolution tilePrimeRes = lv.ResolveTilemapAsset("ext_tilemaps/legacy.tmj", browser.TilemapAssets, browser.Revision, proj);
            TilemapAssetResolution tileAltRootRes = lv.ResolveTilemapAsset("ext_tilemaps/legacy.tmj", browser.TilemapAssets, browser.Revision, altProjRoot);
            TilemapAssetResolution tileBackRootRes = lv.ResolveTilemapAsset("ext_tilemaps/legacy.tmj", browser.TilemapAssets, browser.Revision, proj);
            if (tilePrimeRes.Kind != LookPresetResolutionKind.ExternalResolved ||
                tileAltRootRes.Kind != LookPresetResolutionKind.MissingOrInvalid ||
                tileBackRootRes.Kind != LookPresetResolutionKind.ExternalResolved)
            {
                throw new InvalidOperationException(
                    $"ResolveTilemapAsset failed to invalidate cache on projectRoot change (prime={tilePrimeRes.Kind}, alt={tileAltRootRes.Kind}, back={tileBackRootRes.Kind}).");
            }

            for (int i = 0; i < 80; i++)
            {
                _ = lv.ResolveVfxPreset($"assets/vfx/bounded_{i}.vfx.json", browser.VfxAssets, browser.Revision, proj);
                _ = lv.ResolveTilemapAsset($"assets/tilemaps/bounded_{i}.tmj", browser.TilemapAssets, browser.Revision, proj);
                if (lv.CachedVfxResolutionCount > 64 || lv.CachedTilemapResolutionCount > 64)
                {
                    throw new InvalidOperationException(
                        $"Resolution cache exceeded 64-entry bound at iteration {i} (vfx={lv.CachedVfxResolutionCount}, tilemap={lv.CachedTilemapResolutionCount}).");
                }
            }

            if (lv.CachedVfxResolutionCount == 0 || lv.CachedTilemapResolutionCount == 0)
            {
                throw new InvalidOperationException("Resolution caches unexpectedly empty after bounded-growth lookups.");
            }

            // 5. "Open in VFX" action workflow (clean, same clean file, project-contained full path, edge rejections, dirty guard, same dirty file focus, corrupt rejection, non-active additive scene)
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            if (!app.OpenVfxPresetInVfxWorkspace("assets/vfx/fire.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                app._vfxWorkspace.ActiveInspectorTab != 0 ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, fireVfxPath) ||
                app._vfxWorkspace.VfxDoc.IsDirty)
            {
                throw new InvalidOperationException("Clean OpenVfxPresetInVfxWorkspace failed to open fire.vfx.json in VFX tab.");
            }

            // 5.0a Already-open CLEAN same .vfx.json -> switches cleanly without prompting or dirtying
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            if (!app.OpenVfxPresetInVfxWorkspace("assets/vfx/fire.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app._confirmActionModal ||
                app._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                app._vfxWorkspace.ActiveInspectorTab != 0 ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, fireVfxPath) ||
                app._vfxWorkspace.VfxDoc.IsDirty)
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace on already-open clean file failed.");
            }

            // 5.0b Project-contained full/absolute path still opens cleanly in OpenVfxPresetInVfxWorkspace (while ResolveVfxPreset rejected it above)
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            if (!app.OpenVfxPresetInVfxWorkspace(fireVfxPath, ref localWorld, ref localAlloc, proj) ||
                app._confirmActionModal ||
                app._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                app._vfxWorkspace.ActiveInspectorTab != 0 ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, fireVfxPath))
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace failed to open project-contained full path.");
            }

            // 5.0c Invalid/unsafe OpenVfxPresetInVfxWorkspace inputs (non-.vfx.json, traversal, NUL, leading backslash, UNC, empty projectRoot)
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            int errBeforeEdgeVfxOpen = app._console.ErrorCount;
            if (app.OpenVfxPresetInVfxWorkspace("assets/looks/day.look.json", ref localWorld, ref localAlloc, proj) ||
                app.OpenVfxPresetInVfxWorkspace("../outside_vfx.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app.OpenVfxPresetInVfxWorkspace("assets/vfx/fire.vfx.json\0", ref localWorld, ref localAlloc, proj) ||
                app.OpenVfxPresetInVfxWorkspace("\\assets\\vfx\\fire.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app.OpenVfxPresetInVfxWorkspace("//host/share/a.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app.OpenVfxPresetInVfxWorkspace("assets/vfx/fire.vfx.json", ref localWorld, ref localAlloc, string.Empty) ||
                app._confirmActionModal ||
                app._activeWorkspace != EditorWorkspaceKind.Level ||
                app._console.ErrorCount < errBeforeEdgeVfxOpen + 6)
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace did not reject invalid/unsafe path edge cases cleanly.");
            }

            // Dirty fire.vfx.json and return to Level
            app._vfxWorkspace.VfxDoc.Preset.EmitRate = 123f;
            app._vfxWorkspace.VfxDoc.CommitUndo();
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);

            // 5a. Same dirty file -> focuses VFX tab directly WITHOUT prompting or clobbering unsaved edits
            if (!app.OpenVfxPresetInVfxWorkspace("assets/vfx/fire.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app._confirmActionModal ||
                app._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                app._vfxWorkspace.ActiveInspectorTab != 0 ||
                MathF.Abs(app._vfxWorkspace.VfxDoc.Preset.EmitRate - 123f) > 1e-3f ||
                !app._vfxWorkspace.VfxDoc.IsDirty)
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace on already-open dirty file prompted or clobbered edits.");
            }

            // 5b. Corrupt .vfx.json while VfxDoc is dirty -> rejected cleanly WITHOUT unsaved prompt or mutating VfxDoc/workspace
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            int errBeforeDirtyCorrupt = app._console.ErrorCount;
            if (app.OpenVfxPresetInVfxWorkspace("assets/vfx/corrupt.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app._confirmActionModal ||
                app._console.ErrorCount <= errBeforeDirtyCorrupt ||
                app._activeWorkspace != EditorWorkspaceKind.Level ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, fireVfxPath) ||
                MathF.Abs(app._vfxWorkspace.VfxDoc.Preset.EmitRate - 123f) > 1e-3f)
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace on corrupt .vfx.json with dirty VfxDoc failed to reject cleanly.");
            }

            // 5c. Different valid .vfx.json while VfxDoc is dirty -> dirty guard triggers; Cancel keeps fire dirty; Save & Continue saves fire (refreshing level) & opens ice
            if (app.OpenVfxPresetInVfxWorkspace("assets/vfx/ice.vfx.json", ref localWorld, ref localAlloc, proj) ||
                !app._confirmActionModal)
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace did not trigger dirty-VFX guard for different valid target.");
            }

            app.CancelPendingAction();
            if (app._confirmActionModal || !app._vfxWorkspace.VfxDoc.IsDirty || app._activeWorkspace != EditorWorkspaceKind.Level)
            {
                throw new InvalidOperationException("CancelPendingAction did not preserve dirty VFX and Level workspace.");
            }

            lv.EnsureSynced(ref localWorld, ref localAlloc, app._stageAssets, proj);
            _ = app.OpenVfxPresetInVfxWorkspace("assets/vfx/ice.vfx.json", ref localWorld, ref localAlloc, proj);
            app.BeginSaveAndContinuePendingAction(ref localWorld, ref localAlloc, proj);
            if (app._confirmActionModal ||
                app._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                app._vfxWorkspace.ActiveInspectorTab != 0 ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, iceVfxPath) ||
                !lv.IsSceneDirty)
            {
                throw new InvalidOperationException("Save & Continue on OpenVfxPresetInVfxWorkspace failed to save fire, dirty referencing Level, and open ice.");
            }

            // Confirm fire.vfx.json on disk actually persisted EmitRate == 123
            if (!VfxDataSystem.TryLoadFromFile(fireVfxPath, out VfxPresetData savedFire, out _) ||
                MathF.Abs(savedFire.EmitRate - 123f) > 1e-3f)
            {
                throw new InvalidOperationException("Save & Continue did not persist dirty fire.vfx.json edits.");
            }

            // 5d. Discard & Continue discards dirty ice edits and opens fire
            app._vfxWorkspace.VfxDoc.Preset.EmitRate = 321f;
            app._vfxWorkspace.VfxDoc.CommitUndo();
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            _ = app.OpenVfxPresetInVfxWorkspace("assets/vfx/fire.vfx.json", ref localWorld, ref localAlloc, proj);
            if (!app._confirmActionModal)
            {
                throw new InvalidOperationException("Expected pending action before Discard & Continue.");
            }

            app.DiscardAndContinuePendingAction(ref localWorld, ref localAlloc, proj);
            if (app._confirmActionModal ||
                app._activeWorkspace != EditorWorkspaceKind.VfxLook ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, fireVfxPath) ||
                app._vfxWorkspace.VfxDoc.IsDirty)
            {
                throw new InvalidOperationException("Discard & Continue failed to discard dirty VFX and open fire.vfx.json.");
            }

            // 5e. Corrupt .vfx.json while VfxDoc is clean -> rejected cleanly
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            int errBeforeCleanCorrupt = app._console.ErrorCount;
            if (app.OpenVfxPresetInVfxWorkspace("assets/vfx/corrupt.vfx.json", ref localWorld, ref localAlloc, proj) ||
                app._console.ErrorCount <= errBeforeCleanCorrupt ||
                app._activeWorkspace != EditorWorkspaceKind.Level ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, fireVfxPath))
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace on corrupt .vfx.json with clean VfxDoc failed.");
            }

            // 5f. Non-active additive scene ParticleEmitter -> Open in VFX works cleanly
            var addDoc = new LevelDocument();
            addDoc.NewEmpty("additive_vfx");
            var addVfxObj = LevelObjectData.Default;
            addVfxObj.Name = FixedString64.From("AdditiveIceVfx");
            addVfxObj.Kind = LevelObjectKind.ParticleEmitter;
            addVfxObj.AssetName = FixedString256.From("assets/vfx/ice.vfx.json");
            addDoc.Objects.Add(addVfxObj);
            string addScenePath = Path.Combine(assetsScenes, "additive_vfx.blevel.json");
            if (!addDoc.SaveAs(addScenePath, out string addSaveErr))
            {
                throw new InvalidOperationException($"Failed to save additive scene: {addSaveErr}");
            }

            if (!app.OpenSceneAdditiveFile(addScenePath, ref localWorld, proj) || lv.Scenes.Count < 2)
            {
                throw new InvalidOperationException("Failed to open additive scene for Open in VFX test.");
            }

            lv.SetActiveScene(0);
            lv.Select(1, LevelSelectionKind.Object, 0);
            string addObjAsset = lv.Scenes[1].Doc.Objects[0].AssetName.ToString();
            VfxPresetResolution addObjVfxRes = lv.ResolveVfxPreset(addObjAsset, browser.VfxAssets, browser.Revision, proj);
            if (!addObjVfxRes.CanOpenInVfx ||
                !app.OpenVfxPresetInVfxWorkspace(addObjVfxRes.ResolvedFullPath, ref localWorld, ref localAlloc, proj) ||
                !AreSameFilePath(app._vfxWorkspace.VfxDoc.FilePath, iceVfxPath))
            {
                throw new InvalidOperationException("OpenVfxPresetInVfxWorkspace failed for ParticleEmitter in non-active additive scene.");
            }

            // Font "+Level" browser insertion creates Text object with canonical key
            ProjectAssetItem gameFontItem = FindItemByCanonicalKey(browser.FontAssets, "game_font");
            int countBeforeFontInsert = lv.ActiveScene.Doc.Objects.Count;
            lv.Select(0, LevelSelectionKind.None, -1);
            lv.InsertAssetFromBrowser(gameFontItem, app._console);
            if (lv.ActiveScene.Doc.Objects.Count != countBeforeFontInsert + 1 ||
                lv.ActiveScene.Doc.Objects[countBeforeFontInsert].Kind != LevelObjectKind.Text ||
                lv.ActiveScene.Doc.Objects[countBeforeFontInsert].AssetName.ToString() != "game_font")
            {
                throw new InvalidOperationException("InsertAssetFromBrowser for .ttf font did not insert Text object with canonical font key.");
            }

            // 6. VfxLookWorkspace pickers (SpriteRegionName, TextureName, CustomShaderName, CustomPostFxShaderName)
            VfxLookWorkspace vfxWs = app._vfxWorkspace;
            vfxWs.SelectVfxTab();
            vfxWs.VfxDoc.NewDefault();
            vfxWs.LookDoc.NewDefault();

            if (!vfxWs.SetVfxSpriteRegionName("hud_panel", ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.SetVfxSpriteRegionName("hud_panel", ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.VfxDoc.Preset.SpriteRegionName.ToString() != "hud_panel" ||
                !vfxWs.VfxDoc.IsDirty)
            {
                throw new InvalidOperationException("VfxLookWorkspace.SetVfxSpriteRegionName failed or did not guard no-op.");
            }

            if (!vfxWs.SetVfxTextureName("tile_noise", ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.VfxDoc.Preset.TextureName.ToString() != "tile_noise" ||
                !vfxWs.SetVfxCustomShaderName("hologram_energy", ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.VfxDoc.Preset.CustomShaderName.ToString() != "hologram_energy")
            {
                throw new InvalidOperationException("VfxLookWorkspace TextureName or CustomShaderName setter failed.");
            }

            if (!vfxWs.TryUndo(ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.VfxDoc.Preset.CustomShaderName.Length != 0 ||
                !vfxWs.TryRedo(ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.VfxDoc.Preset.CustomShaderName.ToString() != "hologram_energy")
            {
                throw new InvalidOperationException("VfxLookWorkspace VFX picker Undo/Redo failed.");
            }

            vfxWs.SelectPostFxTab();
            if (!vfxWs.SetLookCustomPostFxShaderName("postfx/filmic_grade") ||
                vfxWs.SetLookCustomPostFxShaderName("postfx/filmic_grade") ||
                vfxWs.LookDoc.Preset.CustomPostFxShaderName.ToString() != "postfx/filmic_grade" ||
                !vfxWs.LookDoc.IsDirty ||
                !vfxWs.TryUndo(ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.LookDoc.Preset.CustomPostFxShaderName.Length != 0 ||
                !vfxWs.TryRedo(ref localWorld, proj, ref localAlloc, app._stageAssets) ||
                vfxWs.LookDoc.Preset.CustomPostFxShaderName.ToString() != "postfx/filmic_grade")
            {
                throw new InvalidOperationException("VfxLookWorkspace Look CustomPostFxShaderName picker Undo/Redo failed.");
            }

            // 7. UiWorkspace pickers + AssetBrowserActionKind.AssignToUi
            if (!UiWorkspace.KindUsesFont(UiNodeKind.Label) ||
                !UiWorkspace.KindUsesFont(UiNodeKind.Button) ||
                !UiWorkspace.KindUsesFont(UiNodeKind.Toggle) ||
                !UiWorkspace.KindUsesFont(UiNodeKind.TextInput) ||
                UiWorkspace.KindUsesFont(UiNodeKind.Container) ||
                UiWorkspace.KindUsesFont(UiNodeKind.ScrollArea) ||
                UiWorkspace.KindUsesFont(UiNodeKind.Image) ||
                UiWorkspace.KindUsesFont(UiNodeKind.Slider) ||
                UiWorkspace.KindUsesFont(UiNodeKind.ProgressBar))
            {
                throw new InvalidOperationException("UiWorkspace.KindUsesFont matrix mismatch.");
            }

            UiWorkspace uiWs = app._uiWorkspace;
            uiWs.Doc.Nodes.Clear();
            var uiRoot = new UiLayoutNodeData
            {
                Id = StringId.Hash("root"),
                IdText = FixedString64.From("root"),
                Name = FixedString64.From("Root"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                Style = UiStyle.DefaultContainer(),
                Visible = 1,
            };
            var uiImg = new UiLayoutNodeData
            {
                Id = StringId.Hash("banner"),
                IdText = FixedString64.From("banner"),
                Name = FixedString64.From("Banner"),
                ParentIndex = 0,
                Kind = UiNodeKind.Image,
                Style = UiStyle.DefaultContainer(),
                Visible = 1,
            };
            var uiLabel = new UiLayoutNodeData
            {
                Id = StringId.Hash("title"),
                IdText = FixedString64.From("title"),
                Name = FixedString64.From("Title"),
                ParentIndex = 0,
                Kind = UiNodeKind.Label,
                Style = UiStyle.DefaultLabel(default, 0.45f),
                Text = FixedString256.From("Hello"),
                Visible = 1,
            };
            var uiBtn = new UiLayoutNodeData
            {
                Id = StringId.Hash("play"),
                IdText = FixedString64.From("play"),
                Name = FixedString64.From("Play"),
                ParentIndex = 0,
                Kind = UiNodeKind.Button,
                Style = UiStyle.DefaultButton(default),
                Text = FixedString256.From("Play"),
                Visible = 1,
            };
            var uiSlider = new UiLayoutNodeData
            {
                Id = StringId.Hash("vol"),
                IdText = FixedString64.From("vol"),
                Name = FixedString64.From("Volume"),
                ParentIndex = 0,
                Kind = UiNodeKind.Slider,
                Style = UiStyle.DefaultContainer(),
                MinValue = 0f,
                MaxValue = 1f,
                DefaultFloat = 0.5f,
                Visible = 1,
            };
            uiWs.Doc.Nodes.Add(uiRoot);
            uiWs.Doc.Nodes.Add(uiImg);
            uiWs.Doc.Nodes.Add(uiLabel);
            uiWs.Doc.Nodes.Add(uiBtn);
            uiWs.Doc.Nodes.Add(uiSlider);
            uiWs.Doc.CommitUndo();
            uiWs.Doc.IsDirty = false;
            uiWs.PreloadReferencedAssets(ref localWorld, ref localAlloc, proj);

            ProjectAssetItem hudPanelItem = FindItemByCanonicalKey(browser.SpriteRegionAssets, "hud_panel");
            ProjectAssetItem tileNoiseItem = FindItemByCanonicalKey(browser.StandaloneTextureAssets, "tile_noise");
            ProjectAssetItem modelItem = FindItemByCanonicalKey(browser.ModelAssets, "props/crate");
            ProjectAssetItem? gltfExtTexItem = null;
            for (int i = 0; i < browser.Items.Count; i++)
            {
                if (browser.Items[i].IsGltfExternalTexture)
                {
                    gltfExtTexItem = browser.Items[i];
                    break;
                }
            }

            if (!gltfExtTexItem.HasValue)
            {
                throw new InvalidOperationException("Expected glTF external companion texture ext_albedo.png to be flagged IsGltfExternalTexture.");
            }

            // 7a. AssignToUi with atlased sprite -> succeeds, switches to UI, sets AtlasRegionName, commits Undo, marks dirty
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            uiWs.SelectNodeForTest(1); // Image
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, hudPanelItem), ref localWorld, ref localAlloc, proj);
            if (app._activeWorkspace != EditorWorkspaceKind.Ui ||
                uiWs.Doc.Nodes[1].AtlasRegionName.ToString() != "hud_panel" ||
                !uiWs.Doc.IsDirty ||
                !uiWs.IsLayoutDirty ||
                !uiWs.IsAssetsDirty)
            {
                throw new InvalidOperationException("AssignToUi failed for atlased sprite on Image widget.");
            }

            uiWs.PreloadReferencedAssets(ref localWorld, ref localAlloc, proj);
            if (!uiWs.TryUndo() ||
                uiWs.Doc.Nodes[1].AtlasRegionName.Length != 0 ||
                !uiWs.IsAssetsDirty ||
                !uiWs.TryRedo() ||
                uiWs.Doc.Nodes[1].AtlasRegionName.ToString() != "hud_panel" ||
                !uiWs.IsAssetsDirty)
            {
                throw new InvalidOperationException("UiWorkspace Undo/Redo after AssignToUi failed or did not mark assets dirty.");
            }

            // 7b. AssignToUi with .ttf font on Label -> succeeds
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            uiWs.SelectNodeForTest(2); // Label
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, gameFontItem), ref localWorld, ref localAlloc, proj);
            if (app._activeWorkspace != EditorWorkspaceKind.Ui ||
                uiWs.Doc.Nodes[2].FontName.ToString() != "game_font")
            {
                throw new InvalidOperationException("AssignToUi failed for .ttf font on Label widget.");
            }

            // 7c. Rejections: font on non-text Image, standalone texture, glTF companion texture, non-UI category, no selection, and non-pack-indexed loose media
            app.SwitchWorkspace(EditorWorkspaceKind.Level, ref localWorld);
            uiWs.SelectNodeForTest(1); // Image (does not use font)
            int warnsBeforeUiReject = app._console.WarnCount;
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, gameFontItem), ref localWorld, ref localAlloc, proj);
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, tileNoiseItem), ref localWorld, ref localAlloc, proj);
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, gltfExtTexItem.Value), ref localWorld, ref localAlloc, proj);
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, modelItem), ref localWorld, ref localAlloc, proj);
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, looseSheetItem), ref localWorld, ref localAlloc, proj);
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, unbundledPngItem), ref localWorld, ref localAlloc, proj);
            uiWs.SelectNodeForTest(2); // Label (uses font, so rejection proves !IsPackIndexed check)
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, looseFontItem), ref localWorld, ref localAlloc, proj);
            uiWs.SelectNodeForTest(-1);
            app.HandleAssetBrowserAction(new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, hudPanelItem), ref localWorld, ref localAlloc, proj);
            if (app._activeWorkspace != EditorWorkspaceKind.Level ||
                app._console.WarnCount < warnsBeforeUiReject + 8 ||
                uiWs.Doc.Nodes[1].AtlasRegionName.ToString() != "hud_panel" ||
                uiWs.Doc.Nodes[1].FontName.Length != 0 ||
                uiWs.Doc.Nodes[2].FontName.ToString() != "game_font")
            {
                throw new InvalidOperationException("AssignToUi did not reject invalid or non-pack-indexed UI assignments cleanly with warnings.");
            }

            // 8. Narrow-inspector headless ImGui draw verification across ALL 3 workspaces + AssetBrowser (0 ImGui stack imbalances)
            lv.ResetToSingleNewScene(withStarterContent: false);
            LevelObjectKind[] allKinds =
            {
                LevelObjectKind.Empty,
                LevelObjectKind.GltfModel,
                LevelObjectKind.Sprite,
                LevelObjectKind.Rig2D,
                LevelObjectKind.PointLight,
                LevelObjectKind.Camera,
                LevelObjectKind.ParticleEmitter,
                LevelObjectKind.Text,
                LevelObjectKind.Tilemap,
            };
            string[] validAssetsByKind =
            {
                string.Empty,
                "props/crate",
                "hud_panel",
                "rigs/hero",
                string.Empty,
                string.Empty,
                "assets/vfx/fire.vfx.json",
                "game_font",
                "assets/tilemaps/dungeon.tmj",
            };
            string[] edgeAssetsByKind =
            {
                "ignored_empty",
                "missing/model_key",
                "__editor_glow__",
                "rigs/missing_rig",
                "ignored_light",
                "ignored_cam",
                "assets/vfx/missing_vfx.vfx.json",
                "missing_font_key",
                "assets/tilemaps/missing_map.tmj",
            };

            for (int k = 0; k < allKinds.Length; k++)
            {
                var o = LevelObjectData.Default;
                o.Name = FixedString64.From($"Obj_{allKinds[k]}");
                o.Kind = allKinds[k];
                o.AssetName = FixedString256.From(validAssetsByKind[k]);
                if (allKinds[k] == LevelObjectKind.Rig2D)
                {
                    o.SecondaryAssetName = FixedString256.From("idle");
                }

                lv.ActiveScene.Doc.Objects.Add(o);
            }

            lv.MarkSceneDirty();
            lv.EnsureSynced(ref localWorld, ref localAlloc, app._stageAssets, proj);

            float[] narrowWidths = { 400f, 240f, 200f };
            ImGuiContextPtr ctx = ImGui.CreateContext();
            try
            {
                ImGui.SetCurrentContext(ctx);
                ImGuiSdl3Input.ConfigureContext();
                ImGuiIOPtr io = ImGui.GetIO();
                io.DisplaySize = new Vector2(1280f, 720f);
                io.DeltaTime = 1f / 60f;

                for (int w = 0; w < narrowWidths.Length; w++)
                {
                    float inspW = narrowWidths[w];

                    // 8a. Level Inspector across all 9 kinds (valid + edge/missing + empty)
                    for (int k = 0; k < allKinds.Length; k++)
                    {
                        for (int pass = 0; pass < 3; pass++)
                        {
                            LevelObjectData obj = lv.ActiveScene.Doc.Objects[k];
                            obj.AssetName = pass switch
                            {
                                0 => FixedString256.From(validAssetsByKind[k]),
                                1 => FixedString256.From(edgeAssetsByKind[k]),
                                _ => default,
                            };
                            if (allKinds[k] == LevelObjectKind.Rig2D)
                            {
                                obj.SecondaryAssetName = pass switch
                                {
                                    0 => FixedString256.From("idle"),
                                    1 => FixedString256.From("missing_clip_name"),
                                    _ => default,
                                };
                            }

                            lv.ActiveScene.Doc.Objects[k] = obj;
                            lv.Select(0, LevelSelectionKind.Object, k);

                            ImGui.NewFrame();
                            ImGui.SetNextWindowPos(new Vector2(820f, 40f), ImGuiCond.Always);
                            ImGui.SetNextWindowSize(new Vector2(inspW, 620f), ImGuiCond.Always);
                            _ = lv.DrawInspectorPanel(ref localWorld, app._console, browser);
                            ImGui.Render();
                        }
                    }

                    // 8b. VFX & Look-Dev Inspector (VFX Flipbook open + PostFxCustom open, valid / missing / empty)
                    for (int pass = 0; pass < 3; pass++)
                    {
                        vfxWs.VfxDoc.Preset.SpriteRegionName = pass switch
                        {
                            0 => FixedString256.From("hud_panel"),
                            1 => FixedString256.From("missing_region"),
                            _ => default,
                        };
                        vfxWs.VfxDoc.Preset.TextureName = pass switch
                        {
                            0 => FixedString256.From("tile_noise"),
                            1 => FixedString256.From("__editor_glow__"),
                            _ => FixedString256.From("missing_tex"),
                        };
                        vfxWs.VfxDoc.Preset.CustomShaderName = pass switch
                        {
                            0 => FixedString256.From("hologram_energy"),
                            1 => FixedString256.From("missing_vfx_shader"),
                            _ => default,
                        };
                        vfxWs.LookDoc.Preset.CustomPostFxShaderName = pass switch
                        {
                            0 => FixedString256.From("postfx/filmic_grade"),
                            1 => FixedString256.From("missing_postfx_shader"),
                            _ => default,
                        };

                        // Draw VFX tab with VfxFlipbook forced open
                        vfxWs.SelectVfxTab();
                        ImGui.NewFrame();
                        ImGui.SetNextWindowPos(new Vector2(820f, 40f), ImGuiCond.Always);
                        ImGui.SetNextWindowSize(new Vector2(inspW, 620f), ImGuiCond.Always);
                        if (ImGui.Begin(EditorPanels.Inspector))
                        {
                            ImGui.GetStateStorage().SetBool(ImGui.GetID("VfxFlipbook"), true);
                        }

                        ImGui.End();
                        vfxWs.DrawInspectorPanel(ref localWorld, proj, ref localAlloc, app._stageAssets, browser);
                        ImGui.Render();

                        // Draw Post-FX tab with PostFxCustom forced open
                        vfxWs.SelectPostFxTab();
                        ImGui.NewFrame();
                        ImGui.SetNextWindowPos(new Vector2(820f, 40f), ImGuiCond.Always);
                        ImGui.SetNextWindowSize(new Vector2(inspW, 620f), ImGuiCond.Always);
                        if (ImGui.Begin(EditorPanels.Inspector))
                        {
                            ImGui.GetStateStorage().SetBool(ImGui.GetID("PostFxCustom"), true);
                        }

                        ImGui.End();
                        vfxWs.DrawInspectorPanel(ref localWorld, proj, ref localAlloc, app._stageAssets, browser);
                        ImGui.Render();
                    }

                    // 8c. UI Inspector across Container, Image, Label, Button, Slider (valid / missing / empty)
                    for (int n = 0; n < uiWs.Doc.Nodes.Count; n++)
                    {
                        for (int pass = 0; pass < 3; pass++)
                        {
                            UiLayoutNodeData uNode = uiWs.Doc.Nodes[n];
                            uNode.AtlasRegionName = pass switch
                            {
                                0 => FixedString256.From("hud_panel"),
                                1 => FixedString256.From("missing_ui_region"),
                                _ => default,
                            };
                            uNode.FontName = pass switch
                            {
                                0 => FixedString256.From("game_font"),
                                1 => FixedString256.From("missing_ui_font"),
                                _ => default,
                            };
                            uiWs.Doc.Nodes[n] = uNode;
                            uiWs.SelectNodeForTest(n);

                            ImGui.NewFrame();
                            ImGui.SetNextWindowPos(new Vector2(820f, 40f), ImGuiCond.Always);
                            ImGui.SetNextWindowSize(new Vector2(inspW, 620f), ImGuiCond.Always);
                            uiWs.DrawInspectorPanel(in localWorld, browser);
                            ImGui.Render();
                        }
                    }
                }

                // 8d. AssetBrowserPanel headless ImGui draw in Grid + List mode with Fonts & Shaders categories
                browser.GridView = true;
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new Vector2(20f, 460f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(760f, 220f), ImGuiCond.Always);
                _ = browser.DrawPanel();
                ImGui.Render();

                browser.GridView = false;
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new Vector2(20f, 460f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(760f, 220f), ImGuiCond.Always);
                _ = browser.DrawPanel();
                ImGui.Render();
            }
            finally
            {
                ImGui.DestroyContext(ctx);
                EditorTheme.ResetFontRefs();
            }
        }
        finally
        {
            app._playController.Dispose();
            app._packController.Dispose();
            app._vfxWorkspace.Dispose(ref localWorld, ref localAlloc);
            app._levelWorkspace.Dispose(ref localWorld, ref localAlloc);
            app._uiWorkspace.Dispose();
            app._thumbnailCache.Dispose(app._imguiRenderer);
            app._stageAssets.Dispose(ref localWorld);
            localAlloc.Dispose();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunGeneralizedAssetPickersSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void RunLevel2DViewportErgonomicsSelfTest(string tempDir)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        string proj = Path.Combine(tempDir, "wave4_2d_ergonomics_proj");
        string rawCommon = Path.Combine(proj, "raw_assets", "common");
        string rawSprites = Path.Combine(rawCommon, "sprites");
        string rawRigs = Path.Combine(rawCommon, "rigs");
        string rawParts = Path.Combine(rawCommon, "parts");
        Directory.CreateDirectory(rawSprites);
        Directory.CreateDirectory(rawRigs);
        Directory.CreateDirectory(rawParts);

        WriteSolidTestPng(Path.Combine(rawSprites, "hero_card.png"), 16, 16, 80, 180, 240, 255);
        WriteSolidTestPng(Path.Combine(rawParts, "torso.png"), 16, 16, 220, 120, 70, 255);

        // Rig2D with explicit non-default pixelsPerUnit=100, origin=[50, 100], size=[300, 400]
        // Local bounds: X in [(-150 - 50)/100, (150 - 50)/100] = [-2.0, +1.0], Y in [(0 - 100)/100, (400 - 100)/100] = [-1.0, +3.0]
        const string TestRigJson = """
            {
              "name": "scout",
              "pixelsPerUnit": 100,
              "origin": [50, 100],
              "size": [300, 400],
              "bones": [
                { "name": "root", "x": 0, "y": 0 }
              ],
              "slots": [
                { "name": "body", "bone": "root", "attachment": "body_att" }
              ],
              "skins": {
                "default": {
                  "body": {
                    "body_att": { "type": "region", "image": "parts/torso", "width": 64, "height": 64 }
                  }
                }
              }
            }
            """;
        File.WriteAllText(Path.Combine(rawRigs, "scout.rig2d.json"), TestRigJson, new UTF8Encoding(false));

        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 16 * 1024 * 1024,
            frameBytes: 4 * 1024 * 1024,
            scratchBytes: 8 * 1024 * 1024,
            dynamicBytes: 2 * 1024 * 1024);
        EngineWorld world = default;
        var stageAssets = new PreviewStageAssets();
        var levelWs = new LevelWorkspace();
        var console = new EditorConsoleLog();

        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 512, maxParticles: 512);
            stageAssets.Initialize(ref world, ref alloc);
            stageAssets.RefreshProjectIndex(proj, ref world, reloadLoadedAssets: false);

            levelWs.Initialize(ref world, ref alloc, stageAssets, proj);
            levelWs.SetActive(ref world, true);
            levelWs.ResetToSingleNewScene(withStarterContent: false);

            // Author test objects: off-center Sprites with (0,0) and (1,1) pivots, depth-separated overlapping Sprites,
            // loaded Rig2D, unloaded Rig2D, Perspective Camera, Orthographic Camera, Box2D Collider, and Marker
            LevelDocument doc = levelWs.ActiveScene.Doc;

            LevelObjectData spriteA = LevelObjectData.Default;
            spriteA.Id = StringId.Hash("sprite_a");
            spriteA.Name = FixedString64.From("SpriteA_BL");
            spriteA.Kind = LevelObjectKind.Sprite;
            spriteA.AssetName = FixedString256.From("sprites/hero_card");
            spriteA.Position = new Vec3(5f, 3f, 0f);
            spriteA.SpriteSize = new Vec2(4f, 2f);
            spriteA.SpritePivot = new Vec2(0f, 0f); // World X in [5, 9], Y in [3, 5]
            doc.Objects.Add(spriteA);
            int spriteAIdx = 0;

            LevelObjectData spriteB = LevelObjectData.Default;
            spriteB.Id = StringId.Hash("sprite_b");
            spriteB.Name = FixedString64.From("SpriteB_TR");
            spriteB.Kind = LevelObjectKind.Sprite;
            spriteB.AssetName = FixedString256.From("sprites/hero_card");
            spriteB.Position = new Vec3(-4f, 2f, 0f);
            spriteB.SpriteSize = new Vec2(3f, 2f);
            spriteB.SpritePivot = new Vec2(1f, 1f); // World X in [-7, -4], Y in [0, 2]
            doc.Objects.Add(spriteB);
            int spriteBIdx = 1;

            LevelObjectData rigLoaded = LevelObjectData.Default;
            rigLoaded.Id = StringId.Hash("rig_loaded");
            rigLoaded.Name = FixedString64.From("RigScout");
            rigLoaded.Kind = LevelObjectKind.Rig2D;
            rigLoaded.AssetName = FixedString256.From("rigs/scout");
            rigLoaded.Position = new Vec3(12f, -3f, 0f); // World X in [10, 13], Y in [-4, 0]
            doc.Objects.Add(rigLoaded);
            int rigLoadedIdx = 2;

            LevelObjectData rigMissing = LevelObjectData.Default;
            rigMissing.Id = StringId.Hash("rig_missing");
            rigMissing.Name = FixedString64.From("RigMissing");
            rigMissing.Kind = LevelObjectKind.Rig2D;
            rigMissing.AssetName = FixedString256.From("rigs/missing_rig");
            rigMissing.Position = new Vec3(-12f, -3f, 0f); // Fallback X in [-12.4, -11.6], Y in [-3.7, -2.3]
            doc.Objects.Add(rigMissing);
            int rigMissingIdx = 3;

            LevelObjectData camPersp = LevelObjectData.Default;
            camPersp.Id = StringId.Hash("cam_persp");
            camPersp.Name = FixedString64.From("MainCam3D");
            camPersp.Kind = LevelObjectKind.Camera;
            camPersp.Position = new Vec3(0f, 4f, 12f);
            camPersp.RotationEulerDeg = new Vec3(0f, 90f, 0f);
            camPersp.CameraProjection = CameraProjection.Perspective;
            camPersp.CameraFovOrOrtho = 60f;
            camPersp.CameraNear = 0.2f;
            camPersp.CameraFar = 500f;
            doc.Objects.Add(camPersp);
            int camPerspIdx = 4;

            LevelObjectData camOrtho = LevelObjectData.Default;
            camOrtho.Id = StringId.Hash("cam_ortho");
            camOrtho.Name = FixedString64.From("Cam2D");
            camOrtho.Kind = LevelObjectKind.Camera;
            camOrtho.Position = new Vec3(-1f, -6f, 10f);
            camOrtho.CameraProjection = CameraProjection.Orthographic;
            camOrtho.CameraFovOrOrtho = 14f;
            camOrtho.CameraNear = -100f;
            camOrtho.CameraFar = 500f;
            doc.Objects.Add(camOrtho);
            int camOrthoIdx = 5;

            // Overlapping sprites with distinct Z offsets (Z=0.05 closer to camera vs Z=0 farther)
            // spriteFg is added BEFORE spriteBg to verify closer Z wins over visit order
            LevelObjectData spriteFg = LevelObjectData.Default;
            spriteFg.Id = StringId.Hash("sprite_fg");
            spriteFg.Name = FixedString64.From("SpriteFg");
            spriteFg.Kind = LevelObjectKind.Sprite;
            spriteFg.Position = new Vec3(0f, -2f, 0.05f);
            spriteFg.SpriteSize = new Vec2(2f, 2f);
            spriteFg.SpritePivot = new Vec2(0.5f, 0.5f);
            doc.Objects.Add(spriteFg);
            int spriteFgIdx = 6;

            LevelObjectData spriteBg = LevelObjectData.Default;
            spriteBg.Id = StringId.Hash("sprite_bg");
            spriteBg.Name = FixedString64.From("SpriteBg");
            spriteBg.Kind = LevelObjectKind.Sprite;
            spriteBg.Position = new Vec3(0f, -2f, 0f);
            spriteBg.SpriteSize = new Vec2(2f, 2f);
            spriteBg.SpritePivot = new Vec2(0.5f, 0.5f);
            doc.Objects.Add(spriteBg);

            doc.Colliders.Add(new LevelColliderData
            {
                Id = StringId.Hash("box2d_col"),
                Name = FixedString64.From("Floor2D"),
                Kind = LevelColliderKind.Box2D,
                Center = new Vec3(2f, -8f, 0f),
                HalfExtents = new Vec3(3f, 0.5f, 0f),
                LayerMask = 1u,
            });
            doc.Markers.Add(new LevelMarkerData
            {
                Id = StringId.Hash("spawn_2d"),
                Name = FixedString64.From("Spawn2D"),
                Kind = StringId.Hash("PlayerSpawn"),
                KindText = FixedString64.From("PlayerSpawn"),
                Position = new Vec3(-8f, 6f, 0f),
                Scale = Vec3.One,
            });
            doc.CommitUndo();

            levelWs.MarkSceneDirty();
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

            // 1. Default 3D mode verification + 3D <-> 2D toggle + zero yaw/pitch drift
            if (levelWs.Is2DMode || levelWs.ViewportMode != LevelViewportMode.View3D)
            {
                throw new InvalidOperationException("LevelWorkspace must default to 3D viewport mode.");
            }

            float savedYaw = levelWs.Camera3DYaw;
            float savedPitch = levelWs.Camera3DPitch;

            CameraData* camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);
            if (camPtr == null || camPtr->Projection != CameraProjection.Perspective || MathF.Abs(camPtr->FovYDeg - 55f) > 1e-3f)
            {
                throw new InvalidOperationException("3D mode did not configure Perspective camera with 55 deg FOV.");
            }

            levelWs.SetViewportMode(LevelViewportMode.View2D, ref world);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);
            if (camPtr == null ||
                camPtr->Projection != CameraProjection.Orthographic ||
                Vec3.Distance(camPtr->Forward, new Vec3(0f, 0f, -1f)) > 1e-4f ||
                Vec3.Distance(camPtr->CameraUp, Vec3.Up) > 1e-4f ||
                camPtr->NearPlane >= 0f ||
                camPtr->FarPlane <= 0f)
            {
                throw new InvalidOperationException("2D mode did not configure Orthographic camera facing -Z with safe Z=0 clip range.");
            }

            // Verify Z=0 and Z=+-100 project cleanly inside [0, 1] clip depth
            if (!CameraSystem.WorldToScreen(in *camPtr, new Vec3(0f, 0f, 0f), 960f, 540f, out Vec3 z0Scr) ||
                z0Scr.Z <= 0.01f || z0Scr.Z >= 0.99f ||
                !CameraSystem.WorldToScreen(in *camPtr, new Vec3(0f, 0f, 100f), 960f, 540f, out _) ||
                !CameraSystem.WorldToScreen(in *camPtr, new Vec3(0f, 0f, -100f), 960f, 540f, out _))
            {
                throw new InvalidOperationException("2D Orthographic near/far planes clipped Z=0 or Z=+-100 objects.");
            }

            // 2. Ortho zoom clamping & monotonic wheel zoom
            levelWs.Set2DCamera(Vec2.Zero, 10f);
            levelWs.Zoom2DByWheel(float.NaN);
            levelWs.Zoom2DByWheel(float.PositiveInfinity);
            if (MathF.Abs(levelWs.Camera2DOrthoHeight - 10f) > 1e-4f)
            {
                throw new InvalidOperationException("Zoom2DByWheel mutated ortho height on non-finite wheel input.");
            }

            levelWs.Zoom2DByWheel(1f);
            float zoomedIn = levelWs.Camera2DOrthoHeight;
            levelWs.Zoom2DByWheel(-2f);
            float zoomedOut = levelWs.Camera2DOrthoHeight;
            if (!(zoomedIn < 10f && zoomedOut > 10f))
            {
                throw new InvalidOperationException($"Zoom2DByWheel was not monotonic (in={zoomedIn}, out={zoomedOut}).");
            }

            levelWs.Zoom2DByWheel(1000f);
            if (MathF.Abs(levelWs.Camera2DOrthoHeight - LevelWorkspace.Min2DOrthoHeight) > 1e-4f)
            {
                throw new InvalidOperationException($"Zoom2DByWheel failed min clamp: {levelWs.Camera2DOrthoHeight}.");
            }

            levelWs.Zoom2DByWheel(-1000f);
            if (MathF.Abs(levelWs.Camera2DOrthoHeight - LevelWorkspace.Max2DOrthoHeight) > 1e-4f)
            {
                throw new InvalidOperationException($"Zoom2DByWheel failed max clamp: {levelWs.Camera2DOrthoHeight}.");
            }

            // 3. Exact 1:1 XY pan math verification
            Vector2 vpMin = new Vector2(80f, 40f);
            Vector2 vpSize = new Vector2(960f, 540f);
            levelWs.Set2DCamera(Vec2.Zero, 10.8f); // 10.8 / 540 = 0.02 world units per pixel
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);

            Vec3 panAnchorWorld = new Vec3(2.5f, -1.25f, 0f);
            if (!ViewportGizmos.WorldToScreen(panAnchorWorld, in camPtr->ViewProjMatrix, vpMin, vpSize, out Vector2 anchorScreenBefore, out _))
            {
                throw new InvalidOperationException("WorldToScreen failed in 2D mode before pan.");
            }

            Vector2 dragDeltaPx = new Vector2(75f, -40f);
            levelWs.Pan2DByScreenDelta(dragDeltaPx, vpSize.Y);
            if (MathF.Abs(levelWs.Camera2DCenter.X - (-1.5f)) > 1e-3f ||
                MathF.Abs(levelWs.Camera2DCenter.Y - (-0.8f)) > 1e-3f)
            {
                throw new InvalidOperationException($"Pan2DByScreenDelta math mismatch: center={levelWs.Camera2DCenter}.");
            }

            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);

            if (!ViewportGizmos.WorldToScreen(panAnchorWorld, in camPtr->ViewProjMatrix, vpMin, vpSize, out Vector2 anchorScreenAfter, out _) ||
                Vector2.Distance(anchorScreenAfter - anchorScreenBefore, dragDeltaPx) > 0.25f)
            {
                throw new InvalidOperationException($"2D XY pan did not match 1:1 screen delta (expected={dragDeltaPx}, got={anchorScreenAfter - anchorScreenBefore}).");
            }

            // 3b. P1-3: Zero, negative, tiny, and non-finite viewportHeight must be ignored (never teleport)
            Vec2 centerBeforeInvalidPan = levelWs.Camera2DCenter;
            levelWs.Pan2DByScreenDelta(new Vector2(60f, -45f), 0f);
            levelWs.Pan2DByScreenDelta(new Vector2(60f, -45f), -25f);
            levelWs.Pan2DByScreenDelta(new Vector2(60f, -45f), 1e-4f);
            levelWs.Pan2DByScreenDelta(new Vector2(60f, -45f), float.NaN);
            levelWs.Pan2DByScreenDelta(new Vector2(60f, -45f), float.PositiveInfinity);
            if (MathF.Abs(levelWs.Camera2DCenter.X - centerBeforeInvalidPan.X) > 1e-6f ||
                MathF.Abs(levelWs.Camera2DCenter.Y - centerBeforeInvalidPan.Y) > 1e-6f)
            {
                throw new InvalidOperationException($"Pan2DByScreenDelta mutated center on invalid viewportHeight: before={centerBeforeInvalidPan}, after={levelWs.Camera2DCenter}.");
            }

            // 4. FocusSelected ('F') in 2D mode on Sprite (non-center pivot), Collider, Marker, and Ortho Camera
            levelWs.Select(LevelSelectionKind.Object, spriteAIdx);
            levelWs.FocusSelected(in world);
            // SpriteA occupies X:[5,9], Y:[3,5] -> true visual center is (7, 4), NOT raw origin (5, 3)!
            if (MathF.Abs(levelWs.Camera2DCenter.X - 7f) > 1e-2f ||
                MathF.Abs(levelWs.Camera2DCenter.Y - 4f) > 1e-2f ||
                levelWs.Camera2DOrthoHeight < 4f)
            {
                throw new InvalidOperationException($"FocusSelected in 2D mode did not frame SpriteA visual center (7,4): center={levelWs.Camera2DCenter}, H={levelWs.Camera2DOrthoHeight}.");
            }

            levelWs.Select(LevelSelectionKind.Collider, 0);
            levelWs.FocusSelected(in world);
            if (MathF.Abs(levelWs.Camera2DCenter.X - 2f) > 1e-2f || MathF.Abs(levelWs.Camera2DCenter.Y - (-8f)) > 1e-2f)
            {
                throw new InvalidOperationException($"FocusSelected in 2D mode failed on Box2D collider: center={levelWs.Camera2DCenter}.");
            }

            levelWs.Select(LevelSelectionKind.Marker, 0);
            levelWs.FocusSelected(in world);
            if (MathF.Abs(levelWs.Camera2DCenter.X - (-8f)) > 1e-2f || MathF.Abs(levelWs.Camera2DCenter.Y - 6f) > 1e-2f)
            {
                throw new InvalidOperationException($"FocusSelected in 2D mode failed on Marker: center={levelWs.Camera2DCenter}.");
            }

            levelWs.Select(LevelSelectionKind.Object, camOrthoIdx);
            levelWs.FocusSelected(in world);
            if (MathF.Abs(levelWs.Camera2DCenter.X - (-1f)) > 1e-2f ||
                MathF.Abs(levelWs.Camera2DCenter.Y - (-6f)) > 1e-2f ||
                MathF.Abs(levelWs.Camera2DOrthoHeight - 14f * 1.35f) > 1e-2f)
            {
                throw new InvalidOperationException($"FocusSelected in 2D mode failed on Orthographic Camera: center={levelWs.Camera2DCenter}, H={levelWs.Camera2DOrthoHeight}.");
            }

            // 5. Orthographic ScreenToWorldRay parallel rays + exact Sprite & Rig2D bounds picking in 2D mode
            levelWs.Set2DCamera(new Vec2(2f, 0f), 24f);
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);

            ViewportGizmos.ScreenToWorldRay(in *camPtr, vpMin + new Vector2(120f, 90f), vpMin, vpSize, out Vec3 orthoO1, out Vec3 orthoD1);
            ViewportGizmos.ScreenToWorldRay(in *camPtr, vpMin + new Vector2(820f, 410f), vpMin, vpSize, out Vec3 orthoO2, out Vec3 orthoD2);
            ViewportGizmos.ScreenToRay(vpMin + new Vector2(120f, 90f), vpMin, vpSize, in camPtr->InvViewProjMatrix, out Vec3 invO1, out Vec3 invD1);
            if (Vec3.Distance(orthoD1, new Vec3(0f, 0f, -1f)) > 1e-4f ||
                Vec3.Distance(orthoD2, new Vec3(0f, 0f, -1f)) > 1e-4f ||
                Vec3.Distance(orthoO1, orthoO2) < 5f ||
                Vec3.Distance(orthoO1, invO1) > 1e-2f ||
                Vec3.Distance(orthoD1, invD1) > 1e-4f)
            {
                throw new InvalidOperationException($"Orthographic ScreenToWorldRay did not produce parallel near-plane rays matching InvViewProj (o1={orthoO1}, d1={orthoD1}, o2={orthoO2}, d2={orthoD2}).");
            }

            // Exact local bounds sanity on Sprite & Rig2D
            if (!LevelWorkspace.TryComputeRig2DLocalBounds(in world, in rigLoaded, out Vec3 rigLMin, out Vec3 rigLMax, out bool rigFlat) ||
                !rigFlat ||
                Vec3.Distance(rigLMin, new Vec3(-2f, -1f, 0f)) > 1e-3f ||
                Vec3.Distance(rigLMax, new Vec3(1f, 3f, 0f)) > 1e-3f)
            {
                throw new InvalidOperationException($"Rig2D local bounds mismatch: min={rigLMin}, max={rigLMax}, flat={rigFlat}.");
            }

            if (!LevelWorkspace.TryComputeRig2DLocalBounds(in world, in rigMissing, out Vec3 missLMin, out Vec3 missLMax, out bool missFlat) ||
                missFlat ||
                Vec3.Distance(missLMin, new Vec3(-0.4f, -0.7f, -0.075f)) > 1e-3f ||
                Vec3.Distance(missLMax, new Vec3(0.4f, 0.7f, 0.075f)) > 1e-3f)
            {
                throw new InvalidOperationException($"Unloaded Rig2D fallback bounds mismatch: min={missLMin}, max={missLMax}.");
            }

            void AssertPickWorldPoint(in CameraData activeCam, Vec3 worldPt, bool expectHit, int expectedObjIdx, string label)
            {
                if (!ViewportGizmos.WorldToScreen(worldPt, in activeCam.ViewProjMatrix, vpMin, vpSize, out Vector2 sp, out _))
                {
                    throw new InvalidOperationException($"WorldToScreen failed for pick test '{label}' at {worldPt}.");
                }

                bool hit = levelWs.PickAtScreenPos(in world, in activeCam, sp, vpMin, vpSize);
                if (expectHit)
                {
                    if (!hit || levelWs.SelectionKind != LevelSelectionKind.Object || levelWs.SelectionIndex != expectedObjIdx)
                    {
                        throw new InvalidOperationException($"Pick test '{label}' expected Object #{expectedObjIdx} at {worldPt}, got hit={hit}, kind={levelWs.SelectionKind}, idx={levelWs.SelectionIndex}.");
                    }
                }
                else if (hit && levelWs.SelectionKind == LevelSelectionKind.Object && levelWs.SelectionIndex == expectedObjIdx)
                {
                    throw new InvalidOperationException($"Pick test '{label}' unexpectedly hit Object #{expectedObjIdx} outside bounds at {worldPt}.");
                }
            }

            // 2D Orthographic hits & misses
            AssertPickWorldPoint(in *camPtr, new Vec3(8.5f, 4.6f, 0f), expectHit: true, spriteAIdx, "2D SpriteA(0,0) far corner hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(4.8f, 4.0f, 0f), expectHit: false, spriteAIdx, "2D SpriteA(0,0) left outside miss");
            AssertPickWorldPoint(in *camPtr, new Vec3(-6.6f, 0.4f, 0f), expectHit: true, spriteBIdx, "2D SpriteB(1,1) far corner hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(-3.8f, 1.0f, 0f), expectHit: false, spriteBIdx, "2D SpriteB(1,1) right outside miss");
            AssertPickWorldPoint(in *camPtr, new Vec3(10.4f, -0.4f, 0f), expectHit: true, rigLoadedIdx, "2D Rig2D bounds corner hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(13.2f, -2.0f, 0f), expectHit: false, rigLoadedIdx, "2D Rig2D right outside miss");
            AssertPickWorldPoint(in *camPtr, new Vec3(11.5f, 0.2f, 0f), expectHit: false, rigLoadedIdx, "2D Rig2D top outside miss");
            AssertPickWorldPoint(in *camPtr, new Vec3(-12.0f, -3.0f, 0f), expectHit: true, rigMissingIdx, "2D Unloaded Rig2D fallback hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(0f, -2f, 0.05f), expectHit: true, spriteFgIdx, "2D Closer-Z sprite win");

            // 5b. P2-1: Non-finite rayOrigin / rayDir / bounds must never false-positive in RayIntersectsAabb/Sphere or PickByRay
            if (ViewportGizmos.RayIntersectsAabb(new Vec3(float.NaN, 0f, 20f), new Vec3(0f, 0f, -1f), new Vec3(-1f, -1f, -1f), new Vec3(1f, 1f, 1f), out float nanHitT) || nanHitT != 0f ||
                ViewportGizmos.RayIntersectsAabb(new Vec3(float.PositiveInfinity, 0f, 20f), new Vec3(0f, 0f, -1f), new Vec3(-1f, -1f, -1f), new Vec3(1f, 1f, 1f), out nanHitT) || nanHitT != 0f ||
                ViewportGizmos.RayIntersectsAabb(new Vec3(0f, 0f, 20f), new Vec3(0f, float.NaN, -1f), new Vec3(-1f, -1f, -1f), new Vec3(1f, 1f, 1f), out nanHitT) || nanHitT != 0f ||
                ViewportGizmos.RayIntersectsAabb(new Vec3(0f, 0f, 20f), new Vec3(0f, 0f, -1f), new Vec3(float.NaN, -1f, -1f), new Vec3(1f, 1f, 1f), out nanHitT) || nanHitT != 0f ||
                ViewportGizmos.RayIntersectsSphere(new Vec3(float.NaN, 0f, 20f), new Vec3(0f, 0f, -1f), Vec3.Zero, 1f, out nanHitT) || nanHitT != 0f)
            {
                throw new InvalidOperationException("RayIntersectsAabb/Sphere returned a false-positive hit on non-finite input.");
            }

            if (levelWs.PickByRay(in world, new Vec3(float.NaN, 0f, 20f), new Vec3(0f, 0f, -1f)) ||
                levelWs.SelectionKind != LevelSelectionKind.None ||
                levelWs.PickByRay(in world, new Vec3(float.NegativeInfinity, 0f, 20f), new Vec3(0f, 0f, -1f)) ||
                levelWs.SelectionKind != LevelSelectionKind.None)
            {
                throw new InvalidOperationException("PickByRay failed to reject non-finite rayOrigin.");
            }

            // 5c. P2-3: Parented, rotated, negatively-scaled, zero-Z-scaled Sprite/Rig2D/Camera picking
            //           + Additive multi-scene coplanar tie-break + Hidden additive sub-scene skip
            LevelObjectData xformParent = LevelObjectData.Default;
            xformParent.Id = StringId.Hash("xform_parent");
            xformParent.Name = FixedString64.From("XformParent");
            xformParent.Kind = LevelObjectKind.Empty;
            xformParent.Position = new Vec3(20f, 10f, 0f);
            xformParent.RotationEulerDeg = new Vec3(0f, 0f, 90f);
            doc.Objects.Add(xformParent);
            int xformParentIdx = doc.Objects.Count - 1;

            // Local [0,4]x[0,2], Scale (-1,1,0) -> [-4,0]x[0,2], local Pos (2,0,0) -> [-2,2]x[0,2]
            // Parent RotZ=+90 deg -> [-2,0]x[-2,2], Parent Pos (20,10,0) -> World X:[18,20], Y:[8,12]
            LevelObjectData xformSprite = LevelObjectData.Default;
            xformSprite.Id = StringId.Hash("xform_sprite");
            xformSprite.Name = FixedString64.From("XformSprite");
            xformSprite.Kind = LevelObjectKind.Sprite;
            xformSprite.AssetName = FixedString256.From("sprites/hero_card");
            xformSprite.ParentIndex = xformParentIdx;
            xformSprite.Position = new Vec3(2f, 0f, 0f);
            xformSprite.Scale = new Vec3(-1f, 1f, 0f);
            xformSprite.SpriteSize = new Vec2(4f, 2f);
            xformSprite.SpritePivot = new Vec2(0f, 0f);
            doc.Objects.Add(xformSprite);
            int xformSpriteIdx = doc.Objects.Count - 1;

            // Rig local [-2,1]x[-1,3], Scale (-1,1,0) -> [-1,2]x[-1,3], RotZ=+90 -> [-3,1]x[-1,2]
            // Pos (28,10,0) -> World X:[25,29], Y:[9,12]
            LevelObjectData xformRig = LevelObjectData.Default;
            xformRig.Id = StringId.Hash("xform_rig");
            xformRig.Name = FixedString64.From("XformRig");
            xformRig.Kind = LevelObjectKind.Rig2D;
            xformRig.AssetName = FixedString256.From("rigs/scout");
            xformRig.Position = new Vec3(28f, 10f, 0f);
            xformRig.RotationEulerDeg = new Vec3(0f, 0f, 90f);
            xformRig.Scale = new Vec3(-1f, 1f, 0f);
            doc.Objects.Add(xformRig);
            int xformRigIdx = doc.Objects.Count - 1;

            // Parented Camera at parent-local (0,-14,0) -> world (34,10,0), RotZ=45 (world 135), Scale (-2,2,0)
            LevelObjectData xformCam = LevelObjectData.Default;
            xformCam.Id = StringId.Hash("xform_cam");
            xformCam.Name = FixedString64.From("XformCam");
            xformCam.Kind = LevelObjectKind.Camera;
            xformCam.ParentIndex = xformParentIdx;
            xformCam.Position = new Vec3(0f, -14f, 0f);
            xformCam.RotationEulerDeg = new Vec3(0f, 0f, 45f);
            xformCam.Scale = new Vec3(-2f, 2f, 0f);
            xformCam.CameraProjection = CameraProjection.Orthographic;
            xformCam.CameraFovOrOrtho = 10f;
            doc.Objects.Add(xformCam);
            int xformCamIdx = doc.Objects.Count - 1;

            // Additive sub-scene (Scene 1) with coplanar Sprite at index 0 overlapping Scene 0's spriteFg (same Z=0.05)
            int additiveSceneIdx = levelWs.AddNewAdditiveScene("AdditiveCoplanar");
            LevelDocument additiveDoc = levelWs.Scenes[additiveSceneIdx].Doc;
            LevelObjectData additiveSprite = LevelObjectData.Default;
            additiveSprite.Id = StringId.Hash("additive_sprite_top");
            additiveSprite.Name = FixedString64.From("AdditiveTop");
            additiveSprite.Kind = LevelObjectKind.Sprite;
            additiveSprite.Position = new Vec3(0f, -2f, 0.05f);
            additiveSprite.SpriteSize = new Vec2(2f, 2f);
            additiveSprite.SpritePivot = new Vec2(0.5f, 0.5f);
            additiveDoc.Objects.Add(additiveSprite);
            levelWs.SetActiveScene(0);

            levelWs.Set2DCamera(new Vec2(26f, 10f), 16f);
            levelWs.MarkSceneDirty();
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);

            AssertPickWorldPoint(in *camPtr, new Vec3(19.0f, 11.5f, 0f), expectHit: true, xformSpriteIdx, "2D Parented/Rotated/NegScale/ZeroZ Sprite hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(20.4f, 10.0f, 0f), expectHit: false, xformSpriteIdx, "2D Parented/Rotated/NegScale/ZeroZ Sprite outside miss");
            AssertPickWorldPoint(in *camPtr, new Vec3(25.4f, 11.6f, 0f), expectHit: true, xformRigIdx, "2D Rotated/NegScale/ZeroZ Rig2D hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(29.3f, 10.5f, 0f), expectHit: false, xformRigIdx, "2D Rotated/NegScale/ZeroZ Rig2D outside miss");
            AssertPickWorldPoint(in *camPtr, new Vec3(34.35f, 9.65f, 0f), expectHit: true, xformCamIdx, "2D Parented/Rotated/NegScale/ZeroZ Camera hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(35.1f, 10.0f, 0f), expectHit: false, xformCamIdx, "2D Parented/Rotated/NegScale/ZeroZ Camera outside miss");

            // Additive coplanar pick: Scene 1 index 0 MUST beat Scene 0's coplanar spriteFg when both are visible
            levelWs.Set2DCamera(new Vec2(0f, -2f), 12f);
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);

            if (!ViewportGizmos.WorldToScreen(new Vec3(0f, -2f, 0.05f), in camPtr->ViewProjMatrix, vpMin, vpSize, out Vector2 coplanarSp, out _) ||
                !levelWs.PickAtScreenPos(in world, in *camPtr, coplanarSp, vpMin, vpSize) ||
                levelWs.SelectedSceneIndex != additiveSceneIdx ||
                levelWs.SelectionKind != LevelSelectionKind.Object ||
                levelWs.SelectionIndex != 0)
            {
                throw new InvalidOperationException($"Additive coplanar tie-break failed: expected Scene {additiveSceneIdx} Obj #0, got Scene {levelWs.SelectedSceneIndex} {levelWs.SelectionKind} #{levelWs.SelectionIndex}.");
            }

            // Hidden additive sub-scene MUST be skipped in 2D mode, falling through to Scene 0's spriteFg
            levelWs.SetSceneVisible(additiveSceneIdx, false);
            if (!levelWs.PickAtScreenPos(in world, in *camPtr, coplanarSp, vpMin, vpSize) ||
                levelWs.SelectedSceneIndex != 0 ||
                levelWs.SelectionKind != LevelSelectionKind.Object ||
                levelWs.SelectionIndex != spriteFgIdx)
            {
                throw new InvalidOperationException($"Hidden additive sub-scene skip failed: expected Scene 0 Obj #{spriteFgIdx}, got Scene {levelWs.SelectedSceneIndex} {levelWs.SelectionKind} #{levelWs.SelectionIndex}.");
            }

            levelWs.UnloadScene(additiveSceneIdx, ref world, ref alloc, out _);
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);

            // 6. Switch back to 3D Perspective and verify size-accurate Sprite & Rig2D picking + zero yaw/pitch drift
            levelWs.SetViewportMode(LevelViewportMode.View3D, ref world);
            if (MathF.Abs(levelWs.Camera3DYaw - savedYaw) > 1e-6f ||
                MathF.Abs(levelWs.Camera3DPitch - savedPitch) > 1e-6f)
            {
                throw new InvalidOperationException("3D camera yaw/pitch drifted during 2D mode operations.");
            }

            // Aim 3D perspective camera cleanly at the XY plane so all test sprites/rigs are in view
            levelWs.Select(LevelSelectionKind.Object, spriteAIdx);
            levelWs.FocusSelected(in world);
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);
            if (camPtr == null || camPtr->Projection != CameraProjection.Perspective)
            {
                throw new InvalidOperationException("Toggling back to 3D mode did not restore Perspective camera.");
            }

            AssertPickWorldPoint(in *camPtr, new Vec3(8.5f, 4.6f, 0f), expectHit: true, spriteAIdx, "3D SpriteA(0,0) far corner hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(4.7f, 4.0f, 0f), expectHit: false, spriteAIdx, "3D SpriteA(0,0) outside miss");

            levelWs.Select(LevelSelectionKind.Object, spriteBIdx);
            levelWs.FocusSelected(in world);
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);

            AssertPickWorldPoint(in *camPtr, new Vec3(-6.6f, 0.4f, 0f), expectHit: true, spriteBIdx, "3D SpriteB(1,1) far corner hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(-3.7f, 1.0f, 0f), expectHit: false, spriteBIdx, "3D SpriteB(1,1) outside miss");

            levelWs.Select(LevelSelectionKind.Object, rigLoadedIdx);
            levelWs.FocusSelected(in world);
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
            camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);

            AssertPickWorldPoint(in *camPtr, new Vec3(10.4f, -0.4f, 0f), expectHit: true, rigLoadedIdx, "3D Rig2D bounds corner hit");
            AssertPickWorldPoint(in *camPtr, new Vec3(13.3f, -2.0f, 0f), expectHit: false, rigLoadedIdx, "3D Rig2D outside miss");

            // 7. Camera Frustum & Orthographic Framing Wireframe Geometry Verification
            static bool IsFiniteVec3(Vec3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

            Mat4 perspCamMat = Mat4.CreateTRS(camPersp.Position, LevelDataSystem.EulerDegToQuat(camPersp.RotationEulerDeg), Vec3.One);
            CameraWireframeGeometry perspGeom = ViewportGizmos.ComputeCameraWireframe(
                in perspCamMat,
                camPersp.CameraProjection,
                camPersp.CameraFovOrOrtho,
                camPersp.CameraNear,
                camPersp.CameraFar);

            float expectedFarHalfH = ViewportGizmos.MaxPerspectiveCameraPreviewFar * DetMath.Tan(30f * DetMath.Deg2Rad);
            float expectedFarHalfW = expectedFarHalfH * (16f / 9f);
            if (!IsFiniteVec3(perspGeom.NearBL) || !IsFiniteVec3(perspGeom.FarTR) || !IsFiniteVec3(perspGeom.UpTipPeak) ||
                MathF.Abs(perspGeom.PreviewNear - 0.2f) > 1e-4f ||
                MathF.Abs(perspGeom.PreviewFar - ViewportGizmos.MaxPerspectiveCameraPreviewFar) > 1e-4f ||
                MathF.Abs(perspGeom.FarHalfH - expectedFarHalfH) > 1e-3f ||
                MathF.Abs(perspGeom.FarHalfW - expectedFarHalfW) > 1e-3f ||
                MathF.Abs((perspGeom.FarHalfW / perspGeom.FarHalfH) - (16f / 9f)) > 1e-4f ||
                Vec3.Distance(perspGeom.Forward, new Vec3(-1f, 0f, 0f)) > 1e-3f)
            {
                throw new InvalidOperationException($"Perspective camera wireframe geometry mismatch (near={perspGeom.PreviewNear}, far={perspGeom.PreviewFar}, farH={perspGeom.FarHalfH}, fwd={perspGeom.Forward}).");
            }

            Mat4 orthoCamMat = Mat4.CreateTRS(camOrtho.Position, Quat.Identity, Vec3.One);
            CameraWireframeGeometry orthoGeom = ViewportGizmos.ComputeCameraWireframe(
                in orthoCamMat,
                camOrtho.CameraProjection,
                camOrtho.CameraFovOrOrtho,
                camOrtho.CameraNear,
                camOrtho.CameraFar);

            float expectedOrthoHalfH = 7f; // Full OrthoHeight = 14f -> halfH = 7f matching CameraTable.cs
            float expectedOrthoHalfW = expectedOrthoHalfH * (16f / 9f);
            if (!IsFiniteVec3(orthoGeom.NearBL) || !IsFiniteVec3(orthoGeom.FarTR) || !IsFiniteVec3(orthoGeom.UpTipPeak) ||
                MathF.Abs(orthoGeom.NearHalfH - expectedOrthoHalfH) > 1e-4f ||
                MathF.Abs(orthoGeom.FarHalfH - expectedOrthoHalfH) > 1e-4f ||
                MathF.Abs(orthoGeom.NearHalfW - expectedOrthoHalfW) > 1e-3f ||
                MathF.Abs(orthoGeom.FarHalfW - expectedOrthoHalfW) > 1e-3f ||
                MathF.Abs(Vec3.Distance(orthoGeom.FarBL, orthoGeom.FarBR) - expectedOrthoHalfW * 2f) > 1e-3f ||
                MathF.Abs(Vec3.Distance(orthoGeom.FarBL, orthoGeom.FarTL) - 14f) > 1e-3f ||
                orthoGeom.PreviewFar <= orthoGeom.PreviewNear)
            {
                throw new InvalidOperationException($"Orthographic camera wireframe geometry mismatch (nearH={orthoGeom.NearHalfH}, farW={orthoGeom.FarHalfW}, near={orthoGeom.PreviewNear}, far={orthoGeom.PreviewFar}).");
            }

            // 8. Headless ImGui Render Pass in BOTH 2D and 3D modes with Sprite, Rig2D, and Camera selected
            //    + Simulated RMB drag & Alt+LMB drag in 2D mode confirming zero pitch/yaw tilt drift
            ImGuiContextPtr ctx = ImGui.CreateContext();
            try
            {
                ImGui.SetCurrentContext(ctx);
                ImGuiSdl3Input.ConfigureContext();
                ImGuiIOPtr io = ImGui.GetIO();
                io.DisplaySize = new Vector2(1280f, 720f);
                io.DeltaTime = 1f / 60f;

                int[] testSelectionIndices = { spriteAIdx, rigLoadedIdx, camPerspIdx, camOrthoIdx };
                GizmoMode[] testGizmoModes = { GizmoMode.Translate, GizmoMode.Rotate, GizmoMode.Scale };
                LevelViewportMode[] testViewModes = { LevelViewportMode.View2D, LevelViewportMode.View3D };

                for (int vm = 0; vm < testViewModes.Length; vm++)
                {
                    levelWs.SetViewportMode(testViewModes[vm], ref world);
                    float yawBeforeImGui = levelWs.Camera3DYaw;
                    float pitchBeforeImGui = levelWs.Camera3DPitch;

                    levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
                    alloc.BeginFrame();
                    EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);

                    for (int sIdx = 0; sIdx < testSelectionIndices.Length; sIdx++)
                    {
                        levelWs.Select(LevelSelectionKind.Object, testSelectionIndices[sIdx]);
                        levelWs.Gizmos.Mode = testGizmoModes[sIdx % testGizmoModes.Length];

                        if (testViewModes[vm] == LevelViewportMode.View2D)
                        {
                            // Simulate Alt+LMB drag and RMB drag in 2D mode -> must never tilt 3D yaw/pitch
                            io.AddKeyEvent(ImGuiKey.ModAlt, sIdx == 0);
                            io.AddMousePosEvent(vpMin.X + 200f + sIdx * 20f, vpMin.Y + 180f + sIdx * 10f);
                            io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, sIdx == 1);
                            io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, sIdx == 0);
                        }
                        else
                        {
                            io.AddKeyEvent(ImGuiKey.ModAlt, false);
                            io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, false);
                            io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                        }

                        ImGui.NewFrame();
                        ImGui.SetNextWindowPos(vpMin, ImGuiCond.Always);
                        ImGui.SetNextWindowSize(vpSize, ImGuiCond.Always);
                        if (ImGui.Begin("Wave4ViewportTest"))
                        {
                            levelWs.DrawViewportToolbar(console, in world);
                            levelWs.HandleViewportInputAndOverlay(ref world, vpMin, vpSize, viewportHovered: true, dt: 1f / 60f);
                        }

                        ImGui.End();

                        ImGui.SetNextWindowPos(new Vector2(880f, 40f), ImGuiCond.Always);
                        ImGui.SetNextWindowSize(new Vector2(360f, 620f), ImGuiCond.Always);
                        _ = levelWs.DrawInspectorPanel(ref world, console, assetBrowser: null);
                        ImGui.Render();
                    }

                    if (testViewModes[vm] == LevelViewportMode.View2D &&
                        (MathF.Abs(levelWs.Camera3DYaw - yawBeforeImGui) > 1e-6f ||
                         MathF.Abs(levelWs.Camera3DPitch - pitchBeforeImGui) > 1e-6f))
                    {
                        throw new InvalidOperationException("Simulated 2D RMB / Alt+LMB viewport drags drifted 3D yaw or pitch.");
                    }
                }

                // Reset simulated input state before targeted regression assertions
                io.AddKeyEvent(ImGuiKey.ModAlt, false);
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, false);
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Middle, false);

                void RunViewportFrame(Vector2 frameVpMin, Vector2 frameVpSize, bool hovered)
                {
                    ImGui.NewFrame();
                    ImGui.SetNextWindowPos(frameVpMin, ImGuiCond.Always);
                    ImGui.SetNextWindowSize(frameVpSize, ImGuiCond.Always);
                    if (ImGui.Begin("Wave4ViewportTest"))
                    {
                        levelWs.HandleViewportInputAndOverlay(ref world, frameVpMin, frameVpSize, viewportHovered: hovered, dt: 1f / 60f);
                    }

                    ImGui.End();
                    ImGui.Render();
                }

                // 9. P1-1: 1-frame toggle snapshot parity (1-arg SetViewportMode preserves renderedCam for current frame, updates world camera for next frame)
                levelWs.SetViewportMode(LevelViewportMode.View3D, ref world);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
                camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);
                if (camPtr == null || camPtr->Projection != CameraProjection.Perspective)
                {
                    throw new InvalidOperationException("P1-1 setup failed: expected Perspective camera.");
                }

                levelWs.SetViewportMode(LevelViewportMode.View2D);
                if (camPtr->Projection != CameraProjection.Perspective)
                {
                    throw new InvalidOperationException("P1-1 regression: 1-arg SetViewportMode(View2D) mutated rendered world camera before HandleViewportInputAndOverlay.");
                }

                RunViewportFrame(vpMin, vpSize, hovered: false);
                if (camPtr->Projection != CameraProjection.Orthographic)
                {
                    throw new InvalidOperationException("P1-1 regression: HandleViewportInputAndOverlay did not apply pending View2D camera update for the next frame.");
                }

                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);
                levelWs.SetViewportMode(LevelViewportMode.View3D);
                if (camPtr->Projection != CameraProjection.Orthographic)
                {
                    throw new InvalidOperationException("P1-1 regression: 1-arg SetViewportMode(View3D) mutated rendered world camera before HandleViewportInputAndOverlay.");
                }

                RunViewportFrame(vpMin, vpSize, hovered: false);
                if (camPtr->Projection != CameraProjection.Perspective)
                {
                    throw new InvalidOperationException("P1-1 regression: HandleViewportInputAndOverlay did not apply pending View3D camera update for the next frame.");
                }

                // 10. P1-3: External RMB/MMB drags must never pan 2D camera on hover; viewport-initiated RMB drag pans 1:1
                levelWs.SetViewportMode(LevelViewportMode.View2D, ref world);
                levelWs.Set2DCamera(Vec2.Zero, 10.8f); // 10.8 / 540 = 0.02 world units/px
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, vpSize.X, vpSize.Y);

                // Neutral frame
                io.AddMousePosEvent(vpMin.X - 40f, vpMin.Y + 120f);
                RunViewportFrame(vpMin, vpSize, hovered: false);

                // Press RMB outside viewport, then drag inside viewport -> must NOT pan
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, true);
                RunViewportFrame(vpMin, vpSize, hovered: false);
                io.AddMousePosEvent(vpMin.X + 220f, vpMin.Y + 180f);
                RunViewportFrame(vpMin, vpSize, hovered: true);
                if (MathF.Abs(levelWs.Camera2DCenter.X) > 1e-6f || MathF.Abs(levelWs.Camera2DCenter.Y) > 1e-6f)
                {
                    throw new InvalidOperationException($"P1-3 regression: external RMB drag panned 2D camera to {levelWs.Camera2DCenter}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, false);
                RunViewportFrame(vpMin, vpSize, hovered: false);

                // Press MMB outside viewport, then drag inside viewport -> must NOT pan
                io.AddMousePosEvent(vpMin.X - 20f, vpMin.Y + 120f);
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Middle, true);
                RunViewportFrame(vpMin, vpSize, hovered: false);
                io.AddMousePosEvent(vpMin.X + 260f, vpMin.Y + 210f);
                RunViewportFrame(vpMin, vpSize, hovered: true);
                if (MathF.Abs(levelWs.Camera2DCenter.X) > 1e-6f || MathF.Abs(levelWs.Camera2DCenter.Y) > 1e-6f)
                {
                    throw new InvalidOperationException($"P1-3 regression: external MMB drag panned 2D camera to {levelWs.Camera2DCenter}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Middle, false);
                RunViewportFrame(vpMin, vpSize, hovered: true);

                // Press RMB inside viewport and drag (+50, -25) px -> center must shift (-1.0, -0.5)
                io.AddMousePosEvent(vpMin.X + 260f, vpMin.Y + 210f);
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, true);
                RunViewportFrame(vpMin, vpSize, hovered: true);
                io.AddMousePosEvent(vpMin.X + 310f, vpMin.Y + 185f);
                RunViewportFrame(vpMin, vpSize, hovered: true);
                if (MathF.Abs(levelWs.Camera2DCenter.X - (-1.0f)) > 1e-3f || MathF.Abs(levelWs.Camera2DCenter.Y - (-0.5f)) > 1e-3f)
                {
                    throw new InvalidOperationException($"P1-3 regression: viewport-initiated RMB pan mismatch: {levelWs.Camera2DCenter}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, false);
                RunViewportFrame(vpMin, vpSize, hovered: true);

                // 11. P1-2: Interactive 2D gizmo drags (Translate X/Y/XY-compact/center-origin, Rotate Z + center guard,
                //           Scale X/Y + snap + undo, and mid-drag mode switch guards)
                Vector2 compactVpSize = new Vector2(640f, 360f); // targetPx = 52px, orthoHeight = 10 -> 36 px/unit
                levelWs.Select(0, LevelSelectionKind.Object, spriteAIdx);
                levelWs.Set2DCamera(new Vec2(5f, 3f), 10f);
                levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
                alloc.BeginFrame();
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, compactVpSize.X, compactVpSize.Y);
                camPtr = CameraSystem.TryGetPtr(in world.Cameras, levelWs.Camera);
                doc.CommitUndo();

                if (!ViewportGizmos.WorldToScreen(doc.Objects[spriteAIdx].Position, in camPtr->ViewProjMatrix, vpMin, compactVpSize, out Vector2 gizOrigin, out _))
                {
                    throw new InvalidOperationException("WorldToScreen failed for 2D gizmo drag test.");
                }

                void SyncAndStepCompact()
                {
                    levelWs.EnsureSynced(ref world, ref alloc, stageAssets, proj);
                    alloc.BeginFrame();
                    EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, compactVpSize.X, compactVpSize.Y);
                }

                void BeginHoverReset(Vector2 pos)
                {
                    io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                    io.AddMousePosEvent(pos.X, pos.Y);
                    RunViewportFrame(vpMin, compactVpSize, hovered: true);
                }

                // 11a. Translate X axis + undo
                levelWs.SetGizmoMode(GizmoMode.Translate);
                levelWs.Gizmos.SnapEnabled = false;
                BeginHoverReset(gizOrigin + new Vector2(40f, 0f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.IsGizmoDragging || levelWs.GizmoActiveAxis != 0)
                {
                    throw new InvalidOperationException($"2D Translate X failed to engage axis 0 (dragging={levelWs.IsGizmoDragging}, axis={levelWs.GizmoActiveAxis}).");
                }

                io.AddMousePosEvent(gizOrigin.X + 76f, gizOrigin.Y - 18f); // +36px X (+1.0 unit), off-axis Y ignored
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                Vec3 posAfterX = doc.Objects[spriteAIdx].Position;
                if (MathF.Abs(posAfterX.X - 6.0f) > 0.05f || MathF.Abs(posAfterX.Y - 3.0f) > 1e-4f || MathF.Abs(posAfterX.Z) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate X drag mismatch: {posAfterX}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.TryUndo() || Vec3.Distance(doc.Objects[spriteAIdx].Position, new Vec3(5f, 3f, 0f)) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate X undo failed: {doc.Objects[spriteAIdx].Position}.");
                }

                SyncAndStepCompact();

                // 11b. Translate Y axis + undo
                BeginHoverReset(gizOrigin + new Vector2(0f, -40f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.IsGizmoDragging || levelWs.GizmoActiveAxis != 1)
                {
                    throw new InvalidOperationException($"2D Translate Y failed to engage axis 1 (dragging={levelWs.IsGizmoDragging}, axis={levelWs.GizmoActiveAxis}).");
                }

                io.AddMousePosEvent(gizOrigin.X + 20f, gizOrigin.Y - 76f); // -36px Y (+1.0 world Y), off-axis X ignored
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                Vec3 posAfterY = doc.Objects[spriteAIdx].Position;
                if (MathF.Abs(posAfterY.X - 5.0f) > 1e-4f || MathF.Abs(posAfterY.Y - 4.0f) > 0.05f || MathF.Abs(posAfterY.Z) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate Y drag mismatch: {posAfterY}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.TryUndo() || Vec3.Distance(doc.Objects[spriteAIdx].Position, new Vec3(5f, 3f, 0f)) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate Y undo failed: {doc.Objects[spriteAIdx].Position}.");
                }

                SyncAndStepCompact();

                // 11c. Translate XY plane handle near compact bottom-left corner (+12px, -12px) + undo
                BeginHoverReset(gizOrigin + new Vector2(12f, -12f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.IsGizmoDragging || levelWs.GizmoActiveAxis != 3)
                {
                    throw new InvalidOperationException($"P1-2 regression: compact XY plane handle stolen by X/Y axis (dragging={levelWs.IsGizmoDragging}, axis={levelWs.GizmoActiveAxis}).");
                }

                io.AddMousePosEvent(gizOrigin.X + 48f, gizOrigin.Y - 30f); // (+36px, -18px) -> (+1.0, +0.5)
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                Vec3 posAfterXy = doc.Objects[spriteAIdx].Position;
                if (MathF.Abs(posAfterXy.X - 6.0f) > 0.05f || MathF.Abs(posAfterXy.Y - 3.5f) > 0.05f || MathF.Abs(posAfterXy.Z) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate XY quad drag mismatch: {posAfterXy}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.TryUndo() || Vec3.Distance(doc.Objects[spriteAIdx].Position, new Vec3(5f, 3f, 0f)) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate XY quad undo failed: {doc.Objects[spriteAIdx].Position}.");
                }

                SyncAndStepCompact();

                // 11d. Translate center-origin (nearOrigin) grab -> must engage XY plane (axis 3), NOT axis 0
                BeginHoverReset(gizOrigin + new Vector2(2f, 0f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.IsGizmoDragging || levelWs.GizmoActiveAxis != 3)
                {
                    throw new InvalidOperationException($"P1-2 regression: center-origin nearOrigin grab failed to engage XY plane axis 3 (dragging={levelWs.IsGizmoDragging}, axis={levelWs.GizmoActiveAxis}).");
                }

                io.AddMousePosEvent(gizOrigin.X - 16f, gizOrigin.Y + 36f); // (-18px, +36px) -> (-0.5, -1.0)
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                Vec3 posAfterCenter = doc.Objects[spriteAIdx].Position;
                if (MathF.Abs(posAfterCenter.X - 4.5f) > 0.05f || MathF.Abs(posAfterCenter.Y - 2.0f) > 0.05f || MathF.Abs(posAfterCenter.Z) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate center-origin drag mismatch: {posAfterCenter}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.TryUndo() || Vec3.Distance(doc.Objects[spriteAIdx].Position, new Vec3(5f, 3f, 0f)) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Translate center-origin undo failed: {doc.Objects[spriteAIdx].Position}.");
                }

                SyncAndStepCompact();

                // 11e. Rotate Z drag + center-origin dead-zone guard + undo
                levelWs.SetGizmoMode(GizmoMode.Rotate);
                levelWs.Gizmos.SnapEnabled = false;
                float ringPx = 52f * 0.85f;
                BeginHoverReset(gizOrigin + new Vector2(ringPx, 0f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.IsGizmoDragging || levelWs.GizmoActiveAxis != 2)
                {
                    throw new InvalidOperationException($"2D Rotate Z ring failed to engage axis 2 (dragging={levelWs.IsGizmoDragging}, axis={levelWs.GizmoActiveAxis}).");
                }

                io.AddMousePosEvent(gizOrigin.X, gizOrigin.Y - ringPx); // +90 deg CCW
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                float rotAfterQuarter = doc.Objects[spriteAIdx].RotationEulerDeg.Z;
                if (MathF.Abs(rotAfterQuarter - 90f) > 2f)
                {
                    throw new InvalidOperationException($"2D Rotate Z drag mismatch: rotZ={rotAfterQuarter}.");
                }

                // Drag directly onto gizOrigin (distSq < 16) -> must NOT spike to 0 deg
                io.AddMousePosEvent(gizOrigin.X + 1f, gizOrigin.Y);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                float rotAtCenter = doc.Objects[spriteAIdx].RotationEulerDeg.Z;
                if (MathF.Abs(rotAtCenter - rotAfterQuarter) > 1e-3f)
                {
                    throw new InvalidOperationException($"P1-2 regression: Rotate Z spiked across origin2D (before={rotAfterQuarter}, atCenter={rotAtCenter}).");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.TryUndo() || MathF.Abs(doc.Objects[spriteAIdx].RotationEulerDeg.Z) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Rotate Z undo failed: rotZ={doc.Objects[spriteAIdx].RotationEulerDeg.Z}.");
                }

                SyncAndStepCompact();

                // 11f. Scale X & Scale Y drags with snapping + undo
                levelWs.SetGizmoMode(GizmoMode.Scale);
                levelWs.Gizmos.SnapEnabled = true;
                levelWs.Gizmos.SnapScale = 0.25f;
                BeginHoverReset(gizOrigin + new Vector2(40f, 0f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.IsGizmoDragging || levelWs.GizmoActiveAxis != 0)
                {
                    throw new InvalidOperationException($"2D Scale X failed to engage axis 0 (dragging={levelWs.IsGizmoDragging}, axis={levelWs.GizmoActiveAxis}).");
                }

                io.AddMousePosEvent(gizOrigin.X + 95f, gizOrigin.Y); // +55px -> +55/36*0.65 = 0.993 -> snaps to +1.0 -> Scale.X = 2.0
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                Vec3 sclAfterX = doc.Objects[spriteAIdx].Scale;
                if (MathF.Abs(sclAfterX.X - 2.0f) > 1e-3f || MathF.Abs(sclAfterX.Y - 1.0f) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Scale X snapped drag mismatch: {sclAfterX}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.TryUndo() || Vec3.Distance(doc.Objects[spriteAIdx].Scale, Vec3.One) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Scale X undo failed: {doc.Objects[spriteAIdx].Scale}.");
                }

                SyncAndStepCompact();

                BeginHoverReset(gizOrigin + new Vector2(0f, -40f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.IsGizmoDragging || levelWs.GizmoActiveAxis != 1)
                {
                    throw new InvalidOperationException($"2D Scale Y failed to engage axis 1 (dragging={levelWs.IsGizmoDragging}, axis={levelWs.GizmoActiveAxis}).");
                }

                io.AddMousePosEvent(gizOrigin.X, gizOrigin.Y - 95f); // -55px Y -> snaps to +1.0 -> Scale.Y = 2.0
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                Vec3 sclAfterY = doc.Objects[spriteAIdx].Scale;
                if (MathF.Abs(sclAfterY.X - 1.0f) > 1e-4f || MathF.Abs(sclAfterY.Y - 2.0f) > 1e-3f)
                {
                    throw new InvalidOperationException($"2D Scale Y snapped drag mismatch: {sclAfterY}.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (!levelWs.TryUndo() || Vec3.Distance(doc.Objects[spriteAIdx].Scale, Vec3.One) > 1e-4f)
                {
                    throw new InvalidOperationException($"2D Scale Y undo failed: {doc.Objects[spriteAIdx].Scale}.");
                }

                SyncAndStepCompact();

                // 11g. Mid-drag mode switch guard: W/E/R hotkey ignored during active drag; SetGizmoMode clears _gizmoDrag
                levelWs.SetGizmoMode(GizmoMode.Translate);
                levelWs.Gizmos.SnapEnabled = false;
                BeginHoverReset(gizOrigin + new Vector2(40f, 0f));
                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                io.AddKeyEvent(ImGuiKey.R, true);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
                if (levelWs.Gizmos.Mode != GizmoMode.Translate || !levelWs.IsGizmoDragging)
                {
                    throw new InvalidOperationException("P1-2 regression: R hotkey mutated Gizmos.Mode mid-drag.");
                }

                io.AddKeyEvent(ImGuiKey.R, false);
                levelWs.SetGizmoMode(GizmoMode.Scale);
                if (levelWs.Gizmos.Mode != GizmoMode.Scale || levelWs.IsGizmoDragging)
                {
                    throw new InvalidOperationException("P1-2 regression: SetGizmoMode did not clear active gizmo drag state.");
                }

                io.AddMouseButtonEvent((int)ImGuiMouseButton.Left, false);
                RunViewportFrame(vpMin, compactVpSize, hovered: true);
            }
            finally
            {
                ImGui.DestroyContext(ctx);
                EditorTheme.ResetFontRefs();
            }
        }
        finally
        {
            levelWs.Dispose(ref world, ref alloc);
            stageAssets.Dispose(ref world);
            alloc.Dispose();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunLevel2DViewportErgonomicsSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void AssertPickerOptionValues(IReadOnlyList<AssetPickerOption> options, string[] expectedValues, string listName)
    {
        if (options.Count != expectedValues.Length)
        {
            string actual = string.Join(", ", GetOptionValues(options));
            string expected = string.Join(", ", expectedValues);
            throw new InvalidOperationException($"{listName} count mismatch: expected [{expected}] ({expectedValues.Length}), got [{actual}] ({options.Count}).");
        }

        for (int i = 0; i < expectedValues.Length; i++)
        {
            if (!string.Equals(options[i].Value, expectedValues[i], StringComparison.Ordinal))
            {
                string actual = string.Join(", ", GetOptionValues(options));
                string expected = string.Join(", ", expectedValues);
                throw new InvalidOperationException($"{listName}[{i}] mismatch: expected [{expected}], got [{actual}].");
            }
        }
    }

    private static string[] GetOptionValues(IReadOnlyList<AssetPickerOption> options)
    {
        var values = new string[options.Count];
        for (int i = 0; i < options.Count; i++)
        {
            values[i] = options[i].Value;
        }

        return values;
    }

    private static ProjectAssetItem FindItemByCanonicalKey(IReadOnlyList<ProjectAssetItem> items, string canonicalKey)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].CanonicalKey, canonicalKey, StringComparison.Ordinal))
            {
                return items[i];
            }
        }

        throw new InvalidOperationException($"Expected indexed asset with canonical key '{canonicalKey}'.");
    }

    private static ProjectAssetItem FindItemByRelativePath(IReadOnlyList<ProjectAssetItem> items, string relativePath)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                return items[i];
            }
        }

        throw new InvalidOperationException($"Expected scanned asset with relative path '{relativePath}'.");
    }

    private static bool TryFindSceneEmitterRate(in EngineWorld world, SceneId sceneId, out float emitRate)
    {
        for (int i = 0; i < world.Particles.EmitterCapacity; i++)
        {
            if (world.Particles.EmitterAlive[i] != 0 && world.Particles.Emitters[i].OwnerScene == sceneId)
            {
                emitRate = world.Particles.Emitters[i].EmitRate;
                return true;
            }
        }

        emitRate = 0f;
        return false;
    }

    private static void WriteSolidTestPng(string path, int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            rgba[o + 0] = r;
            rgba[o + 1] = g;
            rgba[o + 2] = b;
            rgba[o + 3] = a;
        }

        var writer = new ImageWriter();
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        writer.WritePng(rgba, width, height, ColorComponents.RedGreenBlueAlpha, fs);
    }

    private static void WriteExternalTestGltfBin(string binPath, float scale)
    {
        byte[] bin = new byte[68];
        using (var ms = new MemoryStream(bin))
        using (var bw = new BinaryWriter(ms))
        {
            // 3 positions (36 bytes)
            bw.Write(0f);
            bw.Write(0f);
            bw.Write(0f);
            bw.Write(scale);
            bw.Write(0f);
            bw.Write(0f);
            bw.Write(0f);
            bw.Write(scale);
            bw.Write(0f);

            // 3 UVs (24 bytes)
            bw.Write(0f);
            bw.Write(0f);
            bw.Write(1f);
            bw.Write(0f);
            bw.Write(0f);
            bw.Write(1f);

            // 3 indices (6 bytes) + 2 bytes padding
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            bw.Write((ushort)0);
        }

        File.WriteAllBytes(binPath, bin);
    }

    private static void WriteExternalTestGltf(
        string gltfPath,
        string binPath,
        string binUri,
        string? textureUri,
        float scale,
        string? extraUnusedImageUri = null)
    {
        WriteExternalTestGltfBin(binPath, scale);

        var sb = new StringBuilder(512);
        sb.Append("{\n");
        sb.Append("  \"asset\": { \"version\": \"2.0\" },\n");
        sb.Append("  \"scene\": 0,\n");
        sb.Append("  \"scenes\": [{ \"nodes\": [0] }],\n");
        sb.Append("  \"nodes\": [{ \"mesh\": 0 }],\n");
        sb.Append("  \"buffers\": [{ \"uri\": \"").Append(binUri).Append("\", \"byteLength\": 68 }],\n");
        sb.Append("  \"bufferViews\": [\n");
        sb.Append("    { \"buffer\": 0, \"byteOffset\": 0, \"byteLength\": 36 },\n");
        sb.Append("    { \"buffer\": 0, \"byteOffset\": 36, \"byteLength\": 24 },\n");
        sb.Append("    { \"buffer\": 0, \"byteOffset\": 60, \"byteLength\": 6 }\n");
        sb.Append("  ],\n");
        sb.Append("  \"accessors\": [\n");
        sb.Append("    { \"bufferView\": 0, \"componentType\": 5126, \"count\": 3, \"type\": \"VEC3\", \"min\": [0, 0, 0], \"max\": [").Append(scale.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(", ").Append(scale.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(", 0] },\n");
        sb.Append("    { \"bufferView\": 1, \"componentType\": 5126, \"count\": 3, \"type\": \"VEC2\" },\n");
        sb.Append("    { \"bufferView\": 2, \"componentType\": 5123, \"count\": 3, \"type\": \"SCALAR\" }\n");
        sb.Append("  ],\n");

        if (!string.IsNullOrEmpty(textureUri))
        {
            sb.Append("  \"images\": [{ \"uri\": \"").Append(textureUri).Append("\" }],\n");
            sb.Append("  \"textures\": [{ \"source\": 0 }],\n");
            sb.Append("  \"materials\": [{ \"pbrMetallicRoughness\": { \"baseColorTexture\": { \"index\": 0 } } }],\n");
            sb.Append("  \"meshes\": [{ \"primitives\": [{ \"attributes\": { \"POSITION\": 0, \"TEXCOORD_0\": 1 }, \"indices\": 2, \"material\": 0 }] }]\n");
        }
        else if (!string.IsNullOrEmpty(extraUnusedImageUri))
        {
            sb.Append("  \"images\": [{ \"uri\": \"").Append(extraUnusedImageUri).Append("\" }],\n");
            sb.Append("  \"materials\": [{ \"pbrMetallicRoughness\": { \"baseColorFactor\": [1, 1, 1, 1] } }],\n");
            sb.Append("  \"meshes\": [{ \"primitives\": [{ \"attributes\": { \"POSITION\": 0, \"TEXCOORD_0\": 1 }, \"indices\": 2, \"material\": 0 }] }]\n");
        }
        else
        {
            sb.Append("  \"meshes\": [{ \"primitives\": [{ \"attributes\": { \"POSITION\": 0, \"TEXCOORD_0\": 1 }, \"indices\": 2 }] }]\n");
        }

        sb.Append("}\n");
        File.WriteAllText(gltfPath, sb.ToString(), new UTF8Encoding(false));
    }

    private static ProcessStartInfo CreateShellCommandStartInfo(string shellExe, string workingDir, string flag, string command)
    {
        ProcessStartInfo psi = EditorPackController.CreateRedirectedStartInfo(shellExe, workingDir);
        psi.ArgumentList.Add(flag);
        psi.ArgumentList.Add(command);
        return psi;
    }

    private static void CreateDummyRunnableFile(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, "#!/bin/sh\nexit 0\n"u8.ToArray());
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static bool ShouldRunLaunchProjectHeadlessVerification(EditorLaunchOptions? launchOptions)
    {
        return launchOptions != null &&
               (!string.IsNullOrWhiteSpace(launchOptions.ProjectFilePath) ||
                !string.IsNullOrWhiteSpace(launchOptions.OpenFile) ||
                launchOptions.AdditiveScenes.Count > 0);
    }

    private static void RunLaunchProjectHeadlessVerification(EditorLaunchOptions launchOptions)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        string projectRoot = string.IsNullOrWhiteSpace(launchOptions.ProjectDir)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(launchOptions.ProjectDir);

        if (launchOptions.HasProjectData && launchOptions.ProjectData.StartupScene.Length > 0)
        {
            if (!BringProjectSystem.TryResolveProjectPath(
                    projectRoot,
                    launchOptions.ProjectData.StartupScene.ToString().AsSpan(),
                    out string resolvedStartup) ||
                !File.Exists(resolvedStartup))
            {
                throw new InvalidOperationException(
                    $"Project '{launchOptions.ProjectName}' declares startup_scene '{launchOptions.ProjectData.StartupScene}', which could not be resolved under '{projectRoot}'.");
            }
        }

        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 32 * 1024 * 1024,
            frameBytes: 8 * 1024 * 1024,
            scratchBytes: 16 * 1024 * 1024,
            dynamicBytes: 4 * 1024 * 1024);

        EngineWorld world = default;
        var app = new EditorApp(launchOptions);
        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 4096, maxParticles: 16384);
            app._stageAssets.Initialize(ref world, ref alloc);
            app._assetBrowser.SetProjectRoot(projectRoot);
            app._stageAssets.RefreshProjectIndex(projectRoot);
            app._packController.RefreshStaleStatus(projectRoot);

            app._vfxWorkspace.Initialize(ref world, ref alloc, app._stageAssets);
            app._levelWorkspace.Initialize(ref world, ref alloc, app._stageAssets, projectRoot);
            app._uiWorkspace.Initialize(ref world, ref alloc, app._stageAssets, projectRoot);

            if (!string.IsNullOrWhiteSpace(launchOptions.OpenFile))
            {
                if (!app.OpenDocumentFile(launchOptions.OpenFile, ref world, ref alloc, projectRoot))
                {
                    throw new InvalidOperationException($"Failed to open startup document '{launchOptions.OpenFile}' in headless project verification.");
                }
            }

            for (int i = 0; i < launchOptions.AdditiveScenes.Count; i++)
            {
                string additivePath = launchOptions.AdditiveScenes[i];
                if (!app.OpenSceneAdditiveFile(additivePath, ref world, projectRoot))
                {
                    throw new InvalidOperationException($"Failed to open additive scene '{additivePath}' in headless project verification.");
                }
            }

            app.ApplyStartupWorkspace(ref world);
            alloc.BeginFrame();
            if (app._activeWorkspace == EditorWorkspaceKind.Level)
            {
                app._levelWorkspace.EnsureSynced(ref world, ref alloc, app._stageAssets, projectRoot);
            }
            else if (app._activeWorkspace == EditorWorkspaceKind.VfxLook)
            {
                app._vfxWorkspace.EnsureAssetsSynced(ref world, projectRoot, ref alloc, app._stageAssets);
                app._vfxWorkspace.StepCamera(ref world);
            }
            else if (app._activeWorkspace == EditorWorkspaceKind.Ui)
            {
                app._uiWorkspace.StepHeadlessLayout(ref world, ref alloc, in world.Input, 1f / 60f, projectRoot);
            }

            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 960f, 540f);

            int sceneCount = app._levelWorkspace.Scenes.Count;
            int primaryObjCount = sceneCount > 0 ? app._levelWorkspace.Scenes[0].Doc.Objects.Count : 0;
            Console.WriteLine(
                $"[BringEditor --headless] Verified project '{launchOptions.ProjectName ?? projectRoot}': " +
                $"workspace={app._activeWorkspace}, assets={app._assetBrowser.Items.Count}, " +
                $"startup='{launchOptions.OpenFile ?? "(none)"}', scenes={sceneCount}, objects={primaryObjCount}.");
        }
        finally
        {
            app._vfxWorkspace.Dispose(ref world, ref alloc);
            app._levelWorkspace.Dispose(ref world, ref alloc);
            app._uiWorkspace.Dispose();
            app._stageAssets.Dispose(ref world);
            app._playController.Dispose();
            app._packController.Dispose();
            alloc.Dispose();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunLaunchProjectHeadlessVerification leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void RunLaunchProjectHeadlessVerificationSelfTest(string tempRoot)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        string testProjDir = Path.Combine(tempRoot, "launch_project_verify");
        string scenesDir = Path.Combine(testProjDir, "assets", "scenes");
        string uiDir = Path.Combine(testProjDir, "assets", "ui");
        string vfxDir = Path.Combine(testProjDir, "assets", "vfx");
        Directory.CreateDirectory(scenesDir);
        Directory.CreateDirectory(uiDir);
        Directory.CreateDirectory(vfxDir);

        string mainScenePath = Path.Combine(scenesDir, "main.blevel.json");
        var levelDoc = new LevelDocument();
        levelDoc.NewDefault();
        if (!levelDoc.SaveAs(mainScenePath, out string saveErr))
        {
            throw new InvalidOperationException($"Failed to save test level: {saveErr}");
        }

        string uiDocPath = Path.Combine(uiDir, "hud.ui.json");
        var uiDoc = new UiDocument();
        uiDoc.NewDefault();
        if (!uiDoc.SaveAs(uiDocPath, out saveErr))
        {
            throw new InvalidOperationException($"Failed to save test UI layout: {saveErr}");
        }

        string vfxDocPath = Path.Combine(vfxDir, "spark.vfx.json");
        var vfxDoc = new VfxDocument();
        vfxDoc.NewDefault();
        if (!vfxDoc.SaveAs(vfxDocPath, out saveErr))
        {
            throw new InvalidOperationException($"Failed to save test VFX preset: {saveErr}");
        }

        string validBprojPath = Path.Combine(testProjDir, "ValidGame.bproj");
        BringProjectData validProj = BringProjectData.Default;
        validProj.Name = FixedString64.From("ValidGame");
        validProj.DefaultWorkspace = BringProjectWorkspace.Level;
        validProj.StartupScene = FixedString256.From("assets/scenes/main.blevel.json");
        BringProjectSystem.SaveToFile(validBprojPath, in validProj);

        // (a) Valid .bproj + startup_scene
        if (!Program.TryParseArgs(new[] { validBprojPath, "--headless" }, out EditorLaunchOptions validOpts, out string parseErr))
        {
            throw new InvalidOperationException($"TryParseArgs failed for valid .bproj: {parseErr}");
        }

        if (!ShouldRunLaunchProjectHeadlessVerification(validOpts))
        {
            throw new InvalidOperationException("ShouldRunLaunchProjectHeadlessVerification returned false for valid .bproj.");
        }

        RunLaunchProjectHeadlessVerification(validOpts);

        // (b) Valid .bproj + project-relative --open assets/ui/hud.ui.json override (plus VFX override for workspace sync coverage)
        if (!Program.TryParseArgs(
                new[] { validBprojPath, "--open", "assets/ui/hud.ui.json", "--headless" },
                out EditorLaunchOptions relUiOpts,
                out parseErr))
        {
            throw new InvalidOperationException($"TryParseArgs failed for project-relative UI --open: {parseErr}");
        }

        RunLaunchProjectHeadlessVerification(relUiOpts);

        if (!Program.TryParseArgs(
                new[] { validBprojPath, "--open", "assets/vfx/spark.vfx.json", "--headless" },
                out EditorLaunchOptions relVfxOpts,
                out parseErr))
        {
            throw new InvalidOperationException($"TryParseArgs failed for project-relative VFX --open: {parseErr}");
        }

        RunLaunchProjectHeadlessVerification(relVfxOpts);

        // (c) .bproj with missing startup_scene must throw — both alone and even when a valid absolute --open file is also supplied
        string brokenBprojPath = Path.Combine(testProjDir, "BrokenStartup.bproj");
        BringProjectData brokenProj = BringProjectData.Default;
        brokenProj.Name = FixedString64.From("BrokenStartup");
        brokenProj.DefaultWorkspace = BringProjectWorkspace.Level;
        brokenProj.StartupScene = FixedString256.From("assets/scenes/does_not_exist.blevel.json");
        BringProjectSystem.SaveToFile(brokenBprojPath, in brokenProj);

        if (!Program.TryParseArgs(new[] { brokenBprojPath, "--headless" }, out EditorLaunchOptions brokenOpts, out parseErr))
        {
            throw new InvalidOperationException($"TryParseArgs failed for broken .bproj: {parseErr}");
        }

        bool threwBrokenStartup = false;
        try
        {
            RunLaunchProjectHeadlessVerification(brokenOpts);
        }
        catch (InvalidOperationException)
        {
            threwBrokenStartup = true;
        }

        if (!threwBrokenStartup)
        {
            throw new InvalidOperationException("Expected RunLaunchProjectHeadlessVerification to throw for missing startup_scene.");
        }

        if (!Program.TryParseArgs(
                new[] { brokenBprojPath, "--open", uiDocPath, "--headless" },
                out EditorLaunchOptions brokenWithAbsOpenOpts,
                out parseErr))
        {
            throw new InvalidOperationException($"TryParseArgs failed for broken .bproj + absolute --open: {parseErr}");
        }

        bool threwBrokenWithOpen = false;
        try
        {
            RunLaunchProjectHeadlessVerification(brokenWithAbsOpenOpts);
        }
        catch (InvalidOperationException)
        {
            threwBrokenWithOpen = true;
        }

        if (!threwBrokenWithOpen)
        {
            throw new InvalidOperationException("Expected RunLaunchProjectHeadlessVerification to throw for missing startup_scene even with --open override.");
        }

        // (d) Missing --add-scene must throw (both with .bproj and standalone --add-scene trigger guard)
        if (!Program.TryParseArgs(
                new[] { validBprojPath, "--add-scene", "assets/scenes/missing_additive.blevel.json", "--headless" },
                out EditorLaunchOptions missingAddWithProjOpts,
                out parseErr))
        {
            throw new InvalidOperationException($"TryParseArgs failed for .bproj + missing --add-scene: {parseErr}");
        }

        bool threwMissingAdditiveWithProj = false;
        try
        {
            RunLaunchProjectHeadlessVerification(missingAddWithProjOpts);
        }
        catch (InvalidOperationException)
        {
            threwMissingAdditiveWithProj = true;
        }

        if (!threwMissingAdditiveWithProj)
        {
            throw new InvalidOperationException("Expected RunLaunchProjectHeadlessVerification to throw for missing --add-scene with .bproj.");
        }

        if (!Program.TryParseArgs(
                new[] { "--add-scene", Path.Combine(scenesDir, "missing_standalone.blevel.json"), "--headless" },
                out EditorLaunchOptions standaloneAddOpts,
                out parseErr))
        {
            throw new InvalidOperationException($"TryParseArgs failed for standalone --add-scene: {parseErr}");
        }

        if (!ShouldRunLaunchProjectHeadlessVerification(standaloneAddOpts))
        {
            throw new InvalidOperationException("ShouldRunLaunchProjectHeadlessVerification must return true when only --add-scene is passed.");
        }

        bool threwStandaloneAdditive = false;
        try
        {
            RunLaunchProjectHeadlessVerification(standaloneAddOpts);
        }
        catch (InvalidOperationException)
        {
            threwStandaloneAdditive = true;
        }

        if (!threwStandaloneAdditive)
        {
            throw new InvalidOperationException("Expected RunLaunchProjectHeadlessVerification to throw for standalone missing --add-scene.");
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunLaunchProjectHeadlessVerificationSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void SendSyntheticSdlMouseMove(float x, float y)
    {
        SDL.Event ev = default;
        ev.Type = (uint)SDL.EventType.MouseMotion;
        ev.Motion.X = x;
        ev.Motion.Y = y;
        ImGuiSdl3Input.OnRawSdlEvent(in ev, null);
    }

    private static void SendSyntheticSdlMouseButton(byte sdlButton, bool down)
    {
        SDL.Event ev = default;
        ev.Type = (uint)(down ? SDL.EventType.MouseButtonDown : SDL.EventType.MouseButtonUp);
        ev.Button.Button = sdlButton;
        ImGuiSdl3Input.OnRawSdlEvent(in ev, null);
    }

    private static void SendSyntheticSdlKey(SDL.Keycode keycode, SDL.Scancode scancode, bool down, SDL.Keymod mod = SDL.Keymod.None)
    {
        SDL.Event ev = default;
        ev.Type = (uint)(down ? SDL.EventType.KeyDown : SDL.EventType.KeyUp);
        ev.Key.Key = keycode;
        ev.Key.Scancode = scancode;
        ev.Key.Mod = mod;
        ImGuiSdl3Input.OnRawSdlEvent(in ev, null);
    }

    private static void SendSyntheticSdlTextInput(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* p = utf8)
        {
            SDL.Event ev = default;
            ev.Type = (uint)SDL.EventType.TextInput;
            ev.Text.Text = (nint)p;
            ImGuiSdl3Input.OnRawSdlEvent(in ev, null);
        }
    }

    private static void RunNumericKeyboardInputSelfTest(string tempRoot)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;

        // 1. Pure helpers: WantTextInput sync, slider flag clamping, and SDL3 Keycode+Scancode mapping
        if (ImGuiSdl3Input.ComputeDesiredTextInputActive(false, false) ||
            !ImGuiSdl3Input.ComputeDesiredTextInputActive(true, false) ||
            !ImGuiSdl3Input.ComputeDesiredTextInputActive(false, true) ||
            !ImGuiSdl3Input.ComputeDesiredTextInputActive(true, true))
        {
            throw new InvalidOperationException("ImGuiSdl3Input.ComputeDesiredTextInputActive failed truth-table verification.");
        }

        ImGuiSliderFlags unboundedFloatFlags = EditorUi.ComputeNumericSliderFlags(0f, 0f);
        ImGuiSliderFlags boundedFloatFlags = EditorUi.ComputeNumericSliderFlags(10f, 100f);
        ImGuiSliderFlags zeroClampFloatFlags = EditorUi.ComputeNumericSliderFlags(0f, 0f, clampZeroRange: true);
        ImGuiSliderFlags nanFloatFlags = EditorUi.ComputeNumericSliderFlags(float.NaN, 10f);
        ImGuiSliderFlags unboundedIntFlags = EditorUi.ComputeNumericSliderFlags(0, 0);
        ImGuiSliderFlags boundedIntFlags = EditorUi.ComputeNumericSliderFlags(0, 128);
        ImGuiSliderFlags zeroClampIntFlags = EditorUi.ComputeNumericSliderFlags(0, 0, clampZeroRange: true);

        if (unboundedFloatFlags != ImGuiSliderFlags.None ||
            boundedFloatFlags != ImGuiSliderFlags.ClampOnInput ||
            zeroClampFloatFlags != ImGuiSliderFlags.AlwaysClamp ||
            nanFloatFlags != ImGuiSliderFlags.None ||
            unboundedIntFlags != ImGuiSliderFlags.None ||
            boundedIntFlags != ImGuiSliderFlags.ClampOnInput ||
            zeroClampIntFlags != ImGuiSliderFlags.AlwaysClamp ||
            (boundedFloatFlags & ImGuiSliderFlags.NoInput) != 0 ||
            (boundedIntFlags & ImGuiSliderFlags.NoInput) != 0)
        {
            throw new InvalidOperationException("EditorUi.ComputeNumericSliderFlags returned unexpected flags.");
        }

        if (ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Alpha0, SDL.Scancode.Alpha0) != ImGuiKey.Key0 ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Alpha9, SDL.Scancode.Alpha9) != ImGuiKey.Key9 ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Alpha4, SDL.Scancode.Kp4) != ImGuiKey.Keypad4 ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.Kp0) != ImGuiKey.Keypad0 ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.KpPeriod) != ImGuiKey.KeypadDecimal ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.KpComma) != ImGuiKey.KeypadDecimal ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.DecimalSeparator) != ImGuiKey.KeypadDecimal ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.KpMinus) != ImGuiKey.KeypadSubtract ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.KpPlus) != ImGuiKey.KeypadAdd ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.KpEnter) != ImGuiKey.KeypadEnter ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.Return2) != ImGuiKey.Enter ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Backspace, SDL.Scancode.Backspace) != ImGuiKey.Backspace ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Delete, SDL.Scancode.Delete) != ImGuiKey.Delete ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Escape, SDL.Scancode.Escape) != ImGuiKey.Escape ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Home, SDL.Scancode.Home) != ImGuiKey.Home ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.End, SDL.Scancode.End) != ImGuiKey.End ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Minus, SDL.Scancode.Minus) != ImGuiKey.Minus ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.Period, SDL.Scancode.Period) != ImGuiKey.Period ||
            ImGuiSdl3Input.MapKeyEvent(SDL.Keycode.A, SDL.Scancode.Q) != ImGuiKey.A ||
            ImGuiSdl3Input.MapKeyEvent(0, SDL.Scancode.V) != ImGuiKey.V)
        {
            throw new InvalidOperationException("ImGuiSdl3Input.MapKeyEvent failed keypad/layout/fallback key mapping checks.");
        }

        // 2. Real headless Dear ImGui keyboard numeric input test across every EditorUi numeric control + SpriteSliceEditor
        string sliceTestDir = Path.Combine(tempRoot, "numeric_slice_test");
        Directory.CreateDirectory(sliceTestDir);
        string sliceImgPath = Path.Combine(sliceTestDir, "panel.png");
        File.WriteAllBytes(sliceImgPath, new byte[] { 137, 80, 78, 71 });
        var sliceConsole = new EditorConsoleLog();
        var sliceEditor = new SpriteSliceEditor();
        sliceEditor.Open(sliceImgPath, sliceTestDir, sliceConsole);
        sliceEditor.SyncBordersForPreview(hasPreview: true, srcW: 128, srcH: 64);
        EditorThumbnailInfo dummyThumb = new(1UL, 128, 64, 128, 64, failed: false);

        ImGuiContextPtr ctx = ImGui.CreateContext();
        try
        {
            ImGui.SetCurrentContext(ctx);
            ImGuiSdl3Input.ConfigureContext();
            ImGuiIOPtr io = ImGui.GetIO();
            if (!io.ConfigDragClickToInputText)
            {
                throw new InvalidOperationException("ImGuiSdl3Input.ConfigureContext must enable io.ConfigDragClickToInputText.");
            }

            int boundedInt = 10;
            bool boundedIntCommitted = false;
            int zeroClampInt = 0;
            float unboundedFloat = 5f;
            float boundedFloat = 25f;
            Vec2 anchorOffset = Vec2.Zero;
            Vec3 position = Vec3.Zero;
            UiEdges padding = default;
            Vec4 uvRect = new(0f, 0f, 1f, 1f);
            float exposure = 1.0f;
            int blurPasses = 2;
            float inlineFloat = 1.0f;
            int inlineInt = 7;
            float narrowSlider = 2.0f;

            Vector2 boundedIntCenter = default;
            Vector2 zeroClampIntCenter = default;
            Vector2 unboundedFloatCenter = default;
            Vector2 boundedFloatCenter = default;
            Vector2 anchorOffsetXCenter = default;
            Vector2 positionXCenter = default;
            Vector2 paddingLCenter = default;
            Vector2 uvRectXCenter = default;
            Vector2 exposureNumCenter = default;
            Vector2 exposureTrackCenter = default;
            Vector2 blurPassesNumCenter = default;
            Vector2 inlineFloatCenter = default;
            Vector2 inlineIntCenter = default;
            Vector2 narrowSliderCenter = default;

            void StepFrame(float dt = 1f / 60f)
            {
                io.DisplaySize = new Vector2(1280f, 720f);
                io.DeltaTime = dt;
                ImGui.NewFrame();

                ImGui.SetNextWindowPos(new Vector2(20f, 20f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(400f, 640f), ImGuiCond.Always);
                if (ImGui.Begin("##NumericInputTestMain", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize))
                {
                    if (EditorUi.BeginPropertyGrid("NumericTestGrid", 114f))
                    {
                        EditorUi.PropertyDragInt("BoundedInt", ref boundedInt, out bool cBi, 1f, 0, 128);
                        boundedIntCommitted |= cBi;
                        Vector2 rMin = ImGui.GetItemRectMin();
                        Vector2 rMax = ImGui.GetItemRectMax();
                        float col1MinX = rMin.X;
                        float col1W = MathF.Max(100f, rMax.X - rMin.X);
                        boundedIntCenter = (rMin + rMax) * 0.5f;

                        EditorUi.PropertyDragInt("ZeroClampInt", ref zeroClampInt, out _, 1f, 0, 0, clampZeroRange: true);
                        zeroClampIntCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;

                        EditorUi.PropertyFloat("UnboundedFloat", ref unboundedFloat, out _, 0.1f, 0f, 0f, "%.2f");
                        unboundedFloatCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;

                        EditorUi.PropertyFloat("BoundedFloat", ref boundedFloat, out _, 0.1f, 10f, 100f, "%.2f");
                        boundedFloatCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;

                        EditorUi.PropertyVec2("AnchorOffset", ref anchorOffset, out _, 1f, 0f, format: "%.0f");
                        rMin = ImGui.GetItemRectMin();
                        rMax = ImGui.GetItemRectMax();
                        float vec2CellW = MathF.Max(46f, (col1W - 5f) * 0.5f);
                        float vec2DragW = MathF.Max(26f, vec2CellW - 19f);
                        anchorOffsetXCenter = new Vector2(col1MinX + 19f + vec2DragW * 0.5f, (rMin.Y + rMax.Y) * 0.5f);

                        EditorUi.PropertyVec3("Position", ref position, out _, 0.05f, 0f, format: "%.2f");
                        rMin = ImGui.GetItemRectMin();
                        rMax = ImGui.GetItemRectMax();
                        float vec3CellW = MathF.Max(36f, (col1W - 6f) / 3f);
                        float vec3DragW = MathF.Max(20f, vec3CellW - 17f);
                        positionXCenter = new Vector2(col1MinX + 17f + vec3DragW * 0.5f, (rMin.Y + rMax.Y) * 0.5f);

                        EditorUi.PropertyEdges4("Padding", ref padding, out _, 1f);
                        rMin = ImGui.GetItemRectMin();
                        rMax = ImGui.GetItemRectMax();
                        float edgeRowH = rMax.Y - rMin.Y;
                        float edgePairW = MathF.Max(46f, (col1W - 5f) * 0.5f);
                        float edgeDragW = MathF.Max(26f, edgePairW - 19f);
                        paddingLCenter = new Vector2(
                            col1MinX + 19f + edgeDragW * 0.5f,
                            rMin.Y - ImGui.GetStyle().ItemSpacing.Y - edgeRowH * 0.5f);

                        EditorUi.PropertyVec4("UvRect", ref uvRect, out _, 0.01f, new Vec4(0f, 0f, 1f, 1f), 0f, 1f, "%.2f");
                        rMin = ImGui.GetItemRectMin();
                        rMax = ImGui.GetItemRectMax();
                        float vec4RowH = rMax.Y - rMin.Y;
                        uvRectXCenter = new Vector2(
                            col1MinX + 19f + edgeDragW * 0.5f,
                            rMin.Y - ImGui.GetStyle().ItemSpacing.Y - vec4RowH * 0.5f);

                        EditorUi.PropertySliderFloat("Exposure", ref exposure, 0.1f, 4f, out _, "%.2f");
                        rMin = ImGui.GetItemRectMin();
                        rMax = ImGui.GetItemRectMax();
                        exposureNumCenter = (rMin + rMax) * 0.5f;
                        exposureTrackCenter = new Vector2((col1MinX + (rMin.X - 4f)) * 0.5f, (rMin.Y + rMax.Y) * 0.5f);

                        EditorUi.PropertySliderInt("BlurPasses", ref blurPasses, 1, 6, out _);
                        blurPassesNumCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;

                        EditorUi.EndPropertyGrid();
                    }

                    ImGui.SetNextItemWidth(120f);
                    EditorUi.NumericDragFloat("##InlineFloat", ref inlineFloat, out _, 0.05f, 0.05f, 10f, "%.2f");
                    inlineFloatCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;

                    ImGui.SameLine();
                    ImGui.SetNextItemWidth(120f);
                    EditorUi.NumericDragInt("##InlineInt", ref inlineInt, out _, 1f);
                    inlineIntCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;
                }

                ImGui.End();

                ImGui.SetNextWindowPos(new Vector2(440f, 20f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(190f, 140f), ImGuiCond.Always);
                if (ImGui.Begin("##NumericInputTestNarrow", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize))
                {
                    if (EditorUi.BeginPropertyGrid("NarrowGrid", 76f))
                    {
                        EditorUi.PropertySliderFloat("Narrow", ref narrowSlider, 0f, 10f, out _, "%.2f");
                        narrowSliderCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;
                        EditorUi.EndPropertyGrid();
                    }
                }

                ImGui.End();

                ImGui.SetNextWindowPos(new Vector2(650f, 20f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(310f, 620f), ImGuiCond.Always);
                if (ImGui.Begin("##NumericInputTestSlice", ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize))
                {
                    sliceEditor.DrawControlsPane(hasPreview: true, in dummyThumb, 128, 64);
                }

                ImGui.End();
                ImGui.Render();
            }

            void SingleClick(Vector2 pos)
            {
                // Advance past Dear ImGui's double-click window so repeated clicks on the same control
                // always test single-click ConfigDragClickToInputText rather than coalescing into a double-click.
                StepFrame(0.35f);
                SendSyntheticSdlMouseMove(pos.X, pos.Y);
                StepFrame();
                SendSyntheticSdlMouseButton(1, down: true);
                StepFrame();
                SendSyntheticSdlMouseButton(1, down: false);
                StepFrame();
                // Allow ConfigDragClickToInputText TempInput activation and Dear ImGui's WantTextInputNextFrame -> io.WantTextInput latch on NewFrame().
                StepFrame();
                StepFrame();
            }

            void DoubleClick(Vector2 pos)
            {
                // Ensure the first click starts cleanly outside any prior click's double-click window.
                StepFrame(0.35f);
                SendSyntheticSdlMouseMove(pos.X, pos.Y);
                StepFrame();
                SendSyntheticSdlMouseButton(1, down: true);
                StepFrame();
                SendSyntheticSdlMouseButton(1, down: false);
                StepFrame();
                SendSyntheticSdlMouseButton(1, down: true);
                StepFrame();
                SendSyntheticSdlMouseButton(1, down: false);
                StepFrame();
                // Allow SetKeyboardFocusHere() -> TempInput activation and Dear ImGui's WantTextInputNextFrame -> io.WantTextInput latch on NewFrame().
                StepFrame();
                StepFrame();
            }

            void PressKey(SDL.Keycode kc, SDL.Scancode sc, SDL.Keymod mod = SDL.Keymod.None)
            {
                SendSyntheticSdlKey(kc, sc, down: true, mod);
                StepFrame();
                SendSyntheticSdlKey(kc, sc, down: false, SDL.Keymod.None);
                StepFrame();
            }

            void TypeText(string txt)
            {
                SendSyntheticSdlTextInput(txt);
                StepFrame();
            }

            // Initial layout frames to settle window/item rects
            StepFrame();
            StepFrame();

            // 2a. Single-click PropertyDragInt -> type "42" -> Enter
            SingleClick(boundedIntCenter);
            if (!io.WantTextInput)
            {
                throw new InvalidOperationException("Single-clicking PropertyDragInt did not activate io.WantTextInput.");
            }

            TypeText("42");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (boundedInt != 42 || !boundedIntCommitted || io.WantTextInput)
            {
                throw new InvalidOperationException($"PropertyDragInt manual input mismatch: val={boundedInt}, committed={boundedIntCommitted}, wantText={io.WantTextInput}.");
            }

            // 2b. ClampOnInput on bounded PropertyDragInt [0..128] and zero-range clampZeroRange [0..0]
            SingleClick(boundedIntCenter);
            TypeText("999");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (boundedInt != 128)
            {
                throw new InvalidOperationException($"PropertyDragInt ClampOnInput failed: expected 128, got {boundedInt}.");
            }

            SingleClick(zeroClampIntCenter);
            TypeText("55");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (zeroClampInt != 0)
            {
                throw new InvalidOperationException($"PropertyDragInt clampZeroRange failed: expected 0, got {zeroClampInt}.");
            }

            // 2c. Unbounded PropertyFloat: negative decimal + KpEnter, then Backspace/LeftArrow/Delete, then Escape cancel
            SingleClick(unboundedFloatCenter);
            TypeText("-125.75");
            PressKey(SDL.Keycode.KpEnter, SDL.Scancode.KpEnter);
            if (MathF.Abs(unboundedFloat - (-125.75f)) > 1e-3f)
            {
                throw new InvalidOperationException($"Unbounded PropertyFloat negative/decimal/KpEnter mismatch: got {unboundedFloat}.");
            }

            SingleClick(unboundedFloatCenter);
            TypeText("1234");
            PressKey(SDL.Keycode.Backspace, SDL.Scancode.Backspace);
            PressKey(SDL.Keycode.Left, SDL.Scancode.Left);
            PressKey(SDL.Keycode.Left, SDL.Scancode.Left);
            PressKey(SDL.Keycode.Delete, SDL.Scancode.Delete);
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(unboundedFloat - 13f) > 1e-3f)
            {
                throw new InvalidOperationException($"PropertyFloat Backspace/Arrow/Delete edit mismatch: expected 13, got {unboundedFloat}.");
            }

            SingleClick(unboundedFloatCenter);
            TypeText("888");
            PressKey(SDL.Keycode.Escape, SDL.Scancode.Escape);
            if (MathF.Abs(unboundedFloat - 13f) > 1e-3f)
            {
                throw new InvalidOperationException($"PropertyFloat Escape cancel did not revert: expected 13, got {unboundedFloat}.");
            }

            // Ctrl+A (Cmd+A on macOS) select-all after moving cursor to end, then overwrite with new negative float
            SingleClick(unboundedFloatCenter);
            PressKey(SDL.Keycode.End, SDL.Scancode.End);
            SDL.Keymod selectAllMod = io.ConfigMacOSXBehaviors ? SDL.Keymod.LGUI : SDL.Keymod.LCtrl;
            PressKey(SDL.Keycode.A, SDL.Scancode.A, selectAllMod);
            TypeText("-4.5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(unboundedFloat - (-4.5f)) > 1e-3f)
            {
                throw new InvalidOperationException($"PropertyFloat Ctrl+A select-all overwrite mismatch: expected -4.5, got {unboundedFloat}.");
            }

            // 2d. Bounded PropertyFloat clamping [10..100]
            SingleClick(boundedFloatCenter);
            TypeText("500");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(boundedFloat - 100f) > 1e-3f)
            {
                throw new InvalidOperationException($"Bounded PropertyFloat upper clamp failed: expected 100, got {boundedFloat}.");
            }

            SingleClick(boundedFloatCenter);
            TypeText("-5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(boundedFloat - 10f) > 1e-3f)
            {
                throw new InvalidOperationException($"Bounded PropertyFloat lower clamp failed: expected 10, got {boundedFloat}.");
            }

            // 2e. PropertyVec2 + Tab skipping Y reset pill (UI Anchor Offset workflow)
            SingleClick(anchorOffsetXCenter);
            TypeText("240");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("-80");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(anchorOffset.X - 240f) > 1e-2f || MathF.Abs(anchorOffset.Y - (-80f)) > 1e-2f)
            {
                throw new InvalidOperationException($"PropertyVec2 Tab keyboard input mismatch: got {anchorOffset}.");
            }

            // 2f. PropertyVec3 + Tab across X -> Y -> Z (Level Position workflow)
            SingleClick(positionXCenter);
            TypeText("1.5");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("2.5");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("-3.5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(position.X - 1.5f) > 1e-2f ||
                MathF.Abs(position.Y - 2.5f) > 1e-2f ||
                MathF.Abs(position.Z - (-3.5f)) > 1e-2f)
            {
                throw new InvalidOperationException($"PropertyVec3 Tab keyboard input mismatch: got {position}.");
            }

            // 2g. PropertyEdges4 + Tab across L -> R -> T -> B (UI Padding workflow)
            SingleClick(paddingLCenter);
            TypeText("12");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("16");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("8");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("20");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(padding.Left - 12f) > 1e-2f ||
                MathF.Abs(padding.Right - 16f) > 1e-2f ||
                MathF.Abs(padding.Top - 8f) > 1e-2f ||
                MathF.Abs(padding.Bottom - 20f) > 1e-2f)
            {
                throw new InvalidOperationException($"PropertyEdges4 Tab keyboard input mismatch: L={padding.Left}, R={padding.Right}, T={padding.Top}, B={padding.Bottom}.");
            }

            // 2h. PropertyVec4 + Tab across X -> Y -> Z -> W with [0..1] clamping
            SingleClick(uvRectXCenter);
            TypeText("0.25");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("0.5");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("0.75");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("1.5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(uvRect.X - 0.25f) > 1e-2f ||
                MathF.Abs(uvRect.Y - 0.5f) > 1e-2f ||
                MathF.Abs(uvRect.Z - 0.75f) > 1e-2f ||
                MathF.Abs(uvRect.W - 1.0f) > 1e-2f)
            {
                throw new InvalidOperationException($"PropertyVec4 Tab keyboard input/clamp mismatch: got {uvRect}.");
            }

            // 2i. PropertySliderFloat: single-click numeric box, double-click slider track, AND Ctrl+Click slider track
            SingleClick(exposureNumCenter);
            TypeText("2.75");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(exposure - 2.75f) > 1e-2f)
            {
                throw new InvalidOperationException($"PropertySliderFloat numeric box input mismatch: expected 2.75, got {exposure}.");
            }

            DoubleClick(exposureTrackCenter);
            if (!io.WantTextInput)
            {
                throw new InvalidOperationException("Double-clicking PropertySliderFloat track did not focus numeric input.");
            }

            TypeText("1.5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(exposure - 1.5f) > 1e-2f)
            {
                throw new InvalidOperationException($"PropertySliderFloat slider double-click input mismatch: expected 1.5, got {exposure}.");
            }

            // Ctrl+Click (Cmd+Click on macOS) on slider track redirects to numeric box without opening empty track TempInput
            SDL.Keycode trackModKey = io.ConfigMacOSXBehaviors ? SDL.Keycode.LGUI : SDL.Keycode.LCtrl;
            SDL.Scancode trackModScan = io.ConfigMacOSXBehaviors ? SDL.Scancode.LGUI : SDL.Scancode.LCtrl;
            SDL.Keymod trackModFlag = io.ConfigMacOSXBehaviors ? SDL.Keymod.LGUI : SDL.Keymod.LCtrl;
            StepFrame(0.35f);
            SendSyntheticSdlMouseMove(exposureTrackCenter.X, exposureTrackCenter.Y);
            StepFrame();
            SendSyntheticSdlKey(trackModKey, trackModScan, down: true, trackModFlag);
            StepFrame();
            SendSyntheticSdlMouseButton(1, down: true);
            StepFrame();
            SendSyntheticSdlMouseButton(1, down: false);
            StepFrame();
            SendSyntheticSdlKey(trackModKey, trackModScan, down: false, SDL.Keymod.None);
            StepFrame();
            StepFrame();
            if (!io.WantTextInput || MathF.Abs(exposure - 1.5f) > 1e-2f)
            {
                throw new InvalidOperationException($"Ctrl+Click on PropertySliderFloat track did not redirect cleanly to numeric box: wantText={io.WantTextInput}, exposure={exposure}.");
            }

            TypeText("3.25");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(exposure - 3.25f) > 1e-2f)
            {
                throw new InvalidOperationException($"PropertySliderFloat Ctrl+Click keyboard input mismatch: expected 3.25, got {exposure}.");
            }

            // 2j. PropertySliderInt: single-click numeric box + clamp
            SingleClick(blurPassesNumCenter);
            TypeText("5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (blurPasses != 5)
            {
                throw new InvalidOperationException($"PropertySliderInt manual input mismatch: expected 5, got {blurPasses}.");
            }

            SingleClick(blurPassesNumCenter);
            TypeText("99");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (blurPasses != 6)
            {
                throw new InvalidOperationException($"PropertySliderInt clamp failed: expected 6, got {blurPasses}.");
            }

            // 2k. Narrow-panel (<120px) PropertySliderFloat double-click fallback
            DoubleClick(narrowSliderCenter);
            StepFrame();
            if (!io.WantTextInput)
            {
                throw new InvalidOperationException("Double-clicking narrow PropertySliderFloat did not activate keyboard input.");
            }

            TypeText("7.5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(narrowSlider - 7.5f) > 1e-2f)
            {
                throw new InvalidOperationException($"Narrow PropertySliderFloat keyboard input mismatch: expected 7.5, got {narrowSlider}.");
            }

            // 2l. Standalone NumericDragFloat & NumericDragInt (used by snap step & marker properties)
            SingleClick(inlineFloatCenter);
            TypeText("2.5");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(inlineFloat - 2.5f) > 1e-2f)
            {
                throw new InvalidOperationException($"NumericDragFloat standalone input mismatch: expected 2.5, got {inlineFloat}.");
            }

            SingleClick(inlineIntCenter);
            TypeText("-42");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (inlineInt != -42)
            {
                throw new InvalidOperationException($"NumericDragInt standalone input mismatch: expected -42, got {inlineInt}.");
            }

            // 2m. Click-and-drag scrubbing STILL works smoothly without entering text-input mode
            float beforeDrag = unboundedFloat;
            StepFrame(0.35f);
            SendSyntheticSdlMouseMove(unboundedFloatCenter.X, unboundedFloatCenter.Y);
            StepFrame();
            SendSyntheticSdlMouseButton(1, down: true);
            StepFrame();
            SendSyntheticSdlMouseMove(unboundedFloatCenter.X + 60f, unboundedFloatCenter.Y);
            StepFrame();
            SendSyntheticSdlMouseButton(1, down: false);
            StepFrame();
            // Step settle frames matching SingleClick so any accidental TempInput activation would latch io.WantTextInput = true.
            StepFrame();
            StepFrame();
            if (unboundedFloat <= beforeDrag + 0.5f || io.WantTextInput)
            {
                throw new InvalidOperationException($"Click-and-drag scrubbing regressed: before={beforeDrag}, after={unboundedFloat}, wantText={io.WantTextInput}.");
            }

            // 2n. Real SpriteSliceEditor 9-slice Left/Right/Top/Bottom + Pivot keyboard entry & clamping
            SingleClick(sliceEditor.LastLeftInputCenterForTest);
            TypeText("20");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("24");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("12");
            PressKey(SDL.Keycode.Tab, SDL.Scancode.Tab);
            TypeText("14");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);

            Vec4 borders = sliceEditor.CurrentBorders;
            if (!sliceEditor.HasUnsavedChanges ||
                MathF.Abs(borders.X - 20f) > 0.01f ||
                MathF.Abs(borders.Y - 14f) > 0.01f ||
                MathF.Abs(borders.Z - 24f) > 0.01f ||
                MathF.Abs(borders.W - 12f) > 0.01f)
            {
                throw new InvalidOperationException($"SpriteSliceEditor keyboard border entry mismatch: borders={borders}, dirty={sliceEditor.HasUnsavedChanges}.");
            }

            // Clamping Left against srcW - Right (128 - 24 = 104)
            SingleClick(sliceEditor.LastLeftInputCenterForTest);
            TypeText("500");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(sliceEditor.CurrentBorders.X - 104f) > 0.01f)
            {
                throw new InvalidOperationException($"SpriteSliceEditor Left clamp failed: expected 104, got {sliceEditor.CurrentBorders.X}.");
            }

            // Pivot Y keyboard entry
            SingleClick(sliceEditor.LastPivotYInputCenterForTest);
            TypeText("0.25");
            PressKey(SDL.Keycode.Return, SDL.Scancode.Return);
            if (MathF.Abs(sliceEditor.CurrentPivot.Y - 0.25f) > 0.01f)
            {
                throw new InvalidOperationException($"SpriteSliceEditor Pivot Y keyboard input mismatch: expected 0.25, got {sliceEditor.CurrentPivot.Y}.");
            }

            // 2o. SpriteSliceEditor 9-slice preview parity (uniform aspect-preserving shrink, 3-slice cross-axis scaling, zero-middle fill)
            SpriteSliceEditor.ComputeStretchedNineSlicePreviewLayout(
                dstW: 260f, dstH: 52f, srcW: 512, srcH: 256,
                bLeft: 64f, bBottom: 64f, bRight: 64f, bTop: 64f,
                out float pDl, out float pDr, out float pDt, out float pDb,
                out _, out _, out _, out _);
            if (MathF.Abs(pDl - 26f) > 0.01f || MathF.Abs(pDr - 26f) > 0.01f || MathF.Abs(pDt - 26f) > 0.01f || MathF.Abs(pDb - 26f) > 0.01f)
            {
                throw new InvalidOperationException($"SpriteSliceEditor preview uniform shrink mismatch: dl={pDl}, dr={pDr}, dt={pDt}, db={pDb}.");
            }

            SpriteSliceEditor.ComputeStretchedNineSlicePreviewLayout(
                dstW: 260f, dstH: 52f, srcW: 512, srcH: 256,
                bLeft: 64f, bBottom: 0f, bRight: 64f, bTop: 0f,
                out float hDl, out float hDr, out float hDt, out float hDb,
                out _, out _, out _, out _);
            if (MathF.Abs(hDl - 13f) > 0.01f || MathF.Abs(hDr - 13f) > 0.01f || hDt != 0f || hDb != 0f)
            {
                throw new InvalidOperationException($"SpriteSliceEditor preview horizontal 3-slice cross-axis scaling mismatch: dl={hDl}, dr={hDr}, dt={hDt}, db={hDb}.");
            }

            SpriteSliceEditor.ComputeStretchedNineSlicePreviewLayout(
                dstW: 260f, dstH: 52f, srcW: 256, srcH: 256,
                bLeft: 32f, bBottom: 128f, bRight: 32f, bTop: 128f,
                out float zDl, out float zDr, out float zDt, out float zDb,
                out _, out _, out _, out _);
            if (MathF.Abs(zDl - 6.5f) > 0.01f || MathF.Abs(zDr - 6.5f) > 0.01f || MathF.Abs((zDt + zDb) - 52f) > 0.01f)
            {
                throw new InvalidOperationException($"SpriteSliceEditor preview zero-middle-span fill mismatch: dl={zDl}, dr={zDr}, dt={zDt}, db={zDb}.");
            }

            // Non-finite borders (NaN / +Infinity / -Infinity) must sanitize cleanly without propagating NaN
            SpriteSliceEditor.ComputeStretchedNineSlicePreviewLayout(
                dstW: 260f, dstH: 52f, srcW: 256, srcH: 128,
                bLeft: float.NaN, bBottom: float.PositiveInfinity, bRight: 32f, bTop: float.NegativeInfinity,
                out float nfDl, out float nfDr, out float nfDt, out float nfDb,
                out float nfUL, out float nfUR, out float nfVT, out float nfVB);
            if (!float.IsFinite(nfDl) || !float.IsFinite(nfDr) || !float.IsFinite(nfDt) || !float.IsFinite(nfDb) ||
                !float.IsFinite(nfUL) || !float.IsFinite(nfUR) || !float.IsFinite(nfVT) || !float.IsFinite(nfVB) ||
                nfDl != 0f || MathF.Abs(nfDr - 13f) > 0.01f || nfDt != 0f || nfDb != 0f ||
                nfUL != 0f || MathF.Abs(nfUR - 0.125f) > 1e-4f || nfVT != 0f || nfVB != 0f)
            {
                throw new InvalidOperationException(
                    $"SpriteSliceEditor preview NaN/Infinity border sanitization mismatch: dl={nfDl}, dr={nfDr}, dt={nfDt}, db={nfDb}, uL={nfUL}, uR={nfUR}, vT={nfVT}, vB={nfVB}.");
            }

            SpriteSliceEditor.ComputeStretchedNineSlicePreviewLayout(
                dstW: float.NaN, dstH: float.PositiveInfinity, srcW: 0, srcH: -16,
                bLeft: float.NaN, bBottom: float.NaN, bRight: float.PositiveInfinity, bTop: float.NegativeInfinity,
                out float allNfDl, out float allNfDr, out float allNfDt, out float allNfDb,
                out float allNfUL, out float allNfUR, out float allNfVT, out float allNfVB);
            if (!float.IsFinite(allNfDl) || !float.IsFinite(allNfDr) || !float.IsFinite(allNfDt) || !float.IsFinite(allNfDb) ||
                !float.IsFinite(allNfUL) || !float.IsFinite(allNfUR) || !float.IsFinite(allNfVT) || !float.IsFinite(allNfVB) ||
                allNfDl != 0f || allNfDr != 0f || allNfDt != 0f || allNfDb != 0f)
            {
                throw new InvalidOperationException(
                    $"SpriteSliceEditor preview all-non-finite guard failed: dl={allNfDl}, dr={allNfDr}, dt={allNfDt}, db={allNfDb}.");
            }

            Console.WriteLine("[BringEditor --headless] Numeric keyboard input self-test PASSED.");
        }
        finally
        {
            ImGui.DestroyContext(ctx);
            ImGuiSdl3Input.Shutdown();
            EditorTheme.ResetFontRefs();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunNumericKeyboardInputSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void RunUiCanvasScalerAndSliceScaleSelfTest(string tempRoot)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        string scalerDir = Path.Combine(tempRoot, "ui_canvas_scaler_test");
        Directory.CreateDirectory(scalerDir);
        string uiPath = Path.Combine(scalerDir, "scaler_hud.ui.json");

        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 2 * 1024 * 1024,
            scratchBytes: 4 * 1024 * 1024,
            dynamicBytes: 1 * 1024 * 1024);
        EngineWorld world = default;
        var stageAssets = new PreviewStageAssets();
        var scalerWs = new UiWorkspace();

        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 256, maxParticles: 64);
            stageAssets.Initialize(ref world, ref alloc);
            scalerWs.Initialize(ref world, ref alloc, stageAssets);
            scalerWs.SetActive(ref world, true);

            // Register a 9-slice region on the preview white texture to verify SliceScale propagation
            const string SliceRegionName = "scaler_test_9slice";
            SpriteRegionData slicedRegion = new SpriteRegionData
            {
                Name = StringId.Hash(SliceRegionName),
                AtlasTexture = stageAssets.WhiteTexture,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(128f, 64f),
                SliceBorders = new Vec4(24f, 24f, 24f, 24f),
                Valid = 1,
            };
            AssetSystem.RegisterSpriteRegion(ref world.Assets, slicedRegion);

            // 1. Seed UiDocument baseline state (Expand, ScaleMatch=1.0, SliceScale=1.0)
            UiDocument doc = scalerWs.Doc;
            doc.Name = "scaler_hud";
            doc.ReferenceWidth = 1920f;
            doc.ReferenceHeight = 1080f;
            doc.ScaleMode = UiScaleMode.Expand;
            doc.ScaleMatch = 1f;
            doc.Nodes.Clear();

            UiLayoutNodeData rootPanel = new UiLayoutNodeData
            {
                IdText = FixedString64.From("scaler_root"),
                Id = StringId.Hash("scaler_root"),
                Name = FixedString64.From("ScalerRoot"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                AtlasRegionName = FixedString256.From(SliceRegionName),
                Style = UiStyle.DefaultPanel(ColorF.White),
                Visible = 1,
            };
            rootPanel.Style.Anchor = UiAnchor.Center;
            rootPanel.Style.Width = UiSize.Fixed(360f);
            rootPanel.Style.Height = UiSize.Fixed(120f);
            rootPanel.Style.SliceScale = 1f;
            doc.Nodes.Add(rootPanel);
            doc.Undo.Reset(doc.SerializeToUtf8(indented: false));
            doc.IsDirty = false;

            // 2. Mutate ScaleMode, ScaleMatch, and node Style.SliceScale, commit Undo, and verify file round-trip
            doc.ScaleMode = UiScaleMode.MatchWidthOrHeight;
            doc.ScaleMatch = 0.35f;
            UiLayoutNodeData editedNode = doc.Nodes[0];
            editedNode.Style.SliceScale = 0.45f;
            doc.Nodes[0] = editedNode;
            doc.CommitUndo();

            if (!doc.SaveAs(uiPath, out string saveErr))
            {
                throw new InvalidOperationException($"UiDocument.SaveAs failed for Canvas Scaler test: {saveErr}");
            }

            var reloadedDoc = new UiDocument();
            if (!reloadedDoc.TryLoadFromFile(uiPath, out string loadErr))
            {
                throw new InvalidOperationException($"UiDocument.TryLoadFromFile failed for Canvas Scaler test: {loadErr}");
            }

            if (MathF.Abs(reloadedDoc.ReferenceWidth - 1920f) > 1e-3f ||
                MathF.Abs(reloadedDoc.ReferenceHeight - 1080f) > 1e-3f ||
                reloadedDoc.ScaleMode != UiScaleMode.MatchWidthOrHeight ||
                MathF.Abs(reloadedDoc.ScaleMatch - 0.35f) > 1e-4f ||
                reloadedDoc.Nodes.Count != 1 ||
                MathF.Abs(reloadedDoc.Nodes[0].Style.SliceScale - 0.45f) > 1e-4f)
            {
                throw new InvalidOperationException(
                    $"UiDocument Canvas Scaler/SliceScale round-trip mismatch: ref={reloadedDoc.ReferenceWidth}x{reloadedDoc.ReferenceHeight}, mode={reloadedDoc.ScaleMode}, match={reloadedDoc.ScaleMatch}, sliceScale={(reloadedDoc.Nodes.Count > 0 ? reloadedDoc.Nodes[0].Style.SliceScale : -1f)}.");
            }

            // 3. Verify Undo/Redo restores ScaleMode, ScaleMatch, and SliceScale
            if (!scalerWs.TryUndo() ||
                doc.ScaleMode != UiScaleMode.Expand ||
                MathF.Abs(doc.ScaleMatch - 1f) > 1e-4f ||
                MathF.Abs(doc.Nodes[0].Style.SliceScale - 1f) > 1e-4f)
            {
                throw new InvalidOperationException(
                    $"UiWorkspace.TryUndo did not restore ScaleMode/ScaleMatch/SliceScale: mode={doc.ScaleMode}, match={doc.ScaleMatch}, sliceScale={doc.Nodes[0].Style.SliceScale}.");
            }

            if (!scalerWs.TryRedo() ||
                doc.ScaleMode != UiScaleMode.MatchWidthOrHeight ||
                MathF.Abs(doc.ScaleMatch - 0.35f) > 1e-4f ||
                MathF.Abs(doc.Nodes[0].Style.SliceScale - 0.45f) > 1e-4f)
            {
                throw new InvalidOperationException(
                    $"UiWorkspace.TryRedo did not restore ScaleMode/ScaleMatch/SliceScale: mode={doc.ScaleMode}, match={doc.ScaleMatch}, sliceScale={doc.Nodes[0].Style.SliceScale}.");
            }

            // 4. Verify ComputeVirtualCanvasSize + StepHeadlessLayout syncs _uiCamera, _uiCtx viewport, and SpriteData.SliceScale
            // Case A: 1920x1080 ref on 1280x800 Steam Deck canvas in Expand -> 1920x1200 virtual canvas
            doc.ScaleMode = UiScaleMode.Expand;
            doc.ScaleMatch = 1f;
            scalerWs.SetCanvasSizeForTest(1280, 800);
            scalerWs.ComputeVirtualCanvasSize(out float expandW, out float expandH);
            if (MathF.Abs(expandW - 1920f) > 1e-2f || MathF.Abs(expandH - 1200f) > 1e-2f)
            {
                throw new InvalidOperationException($"UiWorkspace.ComputeVirtualCanvasSize Expand (1920x1080 on 1280x800) mismatch: got {expandW}x{expandH}.");
            }

            scalerWs.MarkLayoutDirty();
            InputState emptyInput = default;
            scalerWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);

            if (MathF.Abs(scalerWs.LiveViewportWidthForTest - 1920f) > 1e-2f ||
                MathF.Abs(scalerWs.LiveViewportHeightForTest - 1200f) > 1e-2f)
            {
                throw new InvalidOperationException(
                    $"UiWorkspace.StepHeadlessLayout did not sync _uiCtx viewport (Expand): got {scalerWs.LiveViewportWidthForTest}x{scalerWs.LiveViewportHeightForTest}.");
            }

            if (!CameraSystem.TryReadCamera(in world.Cameras, scalerWs.UiCameraForTest, out CameraData expandCam) ||
                MathF.Abs(expandCam.OrthoHeight - 1200f) > 1e-2f ||
                MathF.Abs(expandCam.Position.X - 960f) > 1e-2f ||
                MathF.Abs(expandCam.Position.Y - 600f) > 1e-2f ||
                MathF.Abs(expandCam.LookTarget.X - 960f) > 1e-2f ||
                MathF.Abs(expandCam.LookTarget.Y - 600f) > 1e-2f)
            {
                throw new InvalidOperationException(
                    $"UiWorkspace.StepHeadlessLayout did not sync _uiCamera (Expand): orthoH={expandCam.OrthoHeight}, pos={expandCam.Position}, target={expandCam.LookTarget}.");
            }

            if (world.RenderComponents.SpriteCount < 1 ||
                world.RenderComponents.Sprites[0].DrawMode != SpriteDrawMode.Sliced ||
                MathF.Abs(world.RenderComponents.Sprites[0].SliceScale - 0.45f) > 1e-4f)
            {
                throw new InvalidOperationException(
                    $"UiWorkspace.StepHeadlessLayout did not propagate Sliced/SliceScale=0.45 to sprite: count={world.RenderComponents.SpriteCount}, mode={(world.RenderComponents.SpriteCount > 0 ? world.RenderComponents.Sprites[0].DrawMode : SpriteDrawMode.Simple)}, sliceScale={(world.RenderComponents.SpriteCount > 0 ? world.RenderComponents.Sprites[0].SliceScale : -1f)}.");
            }

            // Case B: MatchWidthOrHeight (match=1.0) on 1280x800 -> 1728x1080 virtual canvas
            doc.ScaleMode = UiScaleMode.MatchWidthOrHeight;
            doc.ScaleMatch = 1f;
            scalerWs.ComputeVirtualCanvasSize(out float matchW, out float matchH);
            if (MathF.Abs(matchW - 1728f) > 1e-2f || MathF.Abs(matchH - 1080f) > 1e-2f)
            {
                throw new InvalidOperationException($"UiWorkspace.ComputeVirtualCanvasSize Match=1 (1920x1080 on 1280x800) mismatch: got {matchW}x{matchH}.");
            }

            scalerWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);
            bool gotMatchCam = CameraSystem.TryReadCamera(in world.Cameras, scalerWs.UiCameraForTest, out CameraData matchCam);
            if (MathF.Abs(scalerWs.LiveViewportWidthForTest - 1728f) > 1e-2f ||
                MathF.Abs(scalerWs.LiveViewportHeightForTest - 1080f) > 1e-2f ||
                !gotMatchCam ||
                MathF.Abs(matchCam.OrthoHeight - 1080f) > 1e-2f ||
                MathF.Abs(matchCam.Position.X - 864f) > 1e-2f ||
                MathF.Abs(matchCam.Position.Y - 540f) > 1e-2f)
            {
                throw new InvalidOperationException(
                    $"UiWorkspace.StepHeadlessLayout did not update _uiCtx/_uiCamera for Match=1: vp={scalerWs.LiveViewportWidthForTest}x{scalerWs.LiveViewportHeightForTest}, orthoH={matchCam.OrthoHeight}, pos={matchCam.Position}.");
            }

            // Case C: ConstantPixelSize on 1280x800 -> 1280x800 virtual canvas
            doc.ScaleMode = UiScaleMode.ConstantPixelSize;
            scalerWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);
            bool gotPixelCam = CameraSystem.TryReadCamera(in world.Cameras, scalerWs.UiCameraForTest, out CameraData pixelCam);
            if (MathF.Abs(scalerWs.LiveViewportWidthForTest - 1280f) > 1e-2f ||
                MathF.Abs(scalerWs.LiveViewportHeightForTest - 800f) > 1e-2f ||
                !gotPixelCam ||
                MathF.Abs(pixelCam.OrthoHeight - 800f) > 1e-2f ||
                MathF.Abs(pixelCam.Position.X - 640f) > 1e-2f ||
                MathF.Abs(pixelCam.Position.Y - 400f) > 1e-2f)
            {
                throw new InvalidOperationException(
                    $"UiWorkspace.StepHeadlessLayout did not update _uiCtx/_uiCamera for ConstantPixelSize: vp={scalerWs.LiveViewportWidthForTest}x{scalerWs.LiveViewportHeightForTest}, orthoH={pixelCam.OrthoHeight}, pos={pixelCam.Position}.");
            }

            Console.WriteLine("[BringEditor --headless] UI Canvas Scaler & SliceScale self-test PASSED.");
        }
        finally
        {
            scalerWs.Dispose();
            stageAssets.Dispose(ref world);
            alloc.Dispose();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunUiCanvasScalerAndSliceScaleSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static string? TryFindRepoRelativeFile(string relativePath)
    {
        string[] seeds = { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        for (int s = 0; s < seeds.Length; s++)
        {
            string? dir = seeds[s];
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, relativePath);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }

                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        return null;
    }

    private static void RunUiShaderAndHtmlImportSelfTest(string tempRoot)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        string shaderTestDir = Path.Combine(tempRoot, "ui_shader_self_test");
        Directory.CreateDirectory(shaderTestDir);
        string uiPath = Path.Combine(shaderTestDir, "shader_hud.ui.json");

        // Verify built-in UI shader key helpers
        if (PreviewStageAssets.BuiltInUiShaderKeys.Length != 4 ||
            !PreviewStageAssets.IsBuiltInUiShaderKey(BuiltInUiShaders.RoundedPanel) ||
            !PreviewStageAssets.IsBuiltInUiShaderKey(BuiltInUiShaders.Sheen) ||
            !PreviewStageAssets.IsBuiltInUiShaderKey(BuiltInUiShaders.RadialFill) ||
            !PreviewStageAssets.IsBuiltInUiShaderKey(BuiltInUiShaders.Gradient) ||
            PreviewStageAssets.IsBuiltInUiShaderKey("assets/shaders/custom.hlsl"))
        {
            throw new InvalidOperationException("PreviewStageAssets built-in UI shader helpers failed validation.");
        }

        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 2 * 1024 * 1024,
            scratchBytes: 4 * 1024 * 1024,
            dynamicBytes: 1 * 1024 * 1024);
        EngineWorld world = default;
        var stageAssets = new PreviewStageAssets();
        var uiWs = new UiWorkspace();
        var console = new EditorConsoleLog();

        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 512, maxParticles: 64);
            stageAssets.Initialize(ref world, ref alloc);
            uiWs.Initialize(ref world, ref alloc, stageAssets, shaderTestDir);
            uiWs.SetActive(ref world, true);

            // Headless no-GPU TryEnsureProjectUiShaderLoaded must safely no-op without throwing
            if (stageAssets.TryEnsureProjectUiShaderLoaded(shaderTestDir, BuiltInUiShaders.RoundedPanel, ref world, console))
            {
                throw new InvalidOperationException("Headless no-GPU mode unexpectedly reported built-in shader registered without prior registration.");
            }

            // Regression (P2-1): empty/whitespace projectRoot must NOT poison failed-shader cache or log spurious warnings,
            // and non-reload RefreshProjectIndex / RefreshProjectIndexForHotReload paths must clear failed shader entries.
            GpuContext fakeGpu = new GpuContext { Initialized = 1, Device = (nint)1 };
            stageAssets.AttachGpu(&fakeGpu, ref world);
            try
            {
                int warnsBeforeEmptyRoot = console.WarnCount;
                if (stageAssets.TryEnsureProjectUiShaderLoaded(string.Empty, "missing_ui_shader", ref world, console) ||
                    stageAssets.TryEnsureProjectUiShaderLoaded("   ", "missing_ui_shader", ref world, console) ||
                    stageAssets.HasFailedShaders ||
                    console.WarnCount != warnsBeforeEmptyRoot)
                {
                    throw new InvalidOperationException("Empty/whitespace projectRoot unexpectedly poisoned failed-shader cache or logged a warning.");
                }

                // Missing shader under a real projectRoot caches failure and warns once
                int warnsBeforeMissing = console.WarnCount;
                if (stageAssets.TryEnsureProjectUiShaderLoaded(shaderTestDir, "missing_ui_shader", ref world, console) ||
                    !stageAssets.HasFailedShaders ||
                    console.WarnCount != warnsBeforeMissing + 1)
                {
                    throw new InvalidOperationException("Missing project UI shader did not cache failure or warn once.");
                }

                // Second attempt while cached must not re-warn
                if (stageAssets.TryEnsureProjectUiShaderLoaded(shaderTestDir, "missing_ui_shader", ref world, console) ||
                    console.WarnCount != warnsBeforeMissing + 1)
                {
                    throw new InvalidOperationException("Cached missing project UI shader unexpectedly re-warned.");
                }

                // RefreshProjectIndex(string) must clear failed shader entries
                stageAssets.RefreshProjectIndex(shaderTestDir);
                if (stageAssets.HasFailedShaders)
                {
                    throw new InvalidOperationException("RefreshProjectIndex(string) did not clear failed shader entries.");
                }

                // Re-populate failed shader entry and confirm RefreshProjectIndexForHotReload clears it too
                _ = stageAssets.TryEnsureProjectUiShaderLoaded(shaderTestDir, "missing_ui_shader", ref world, console);
                if (!stageAssets.HasFailedShaders)
                {
                    throw new InvalidOperationException("Expected failed shader cache to re-populate after RefreshProjectIndex.");
                }

                stageAssets.RefreshProjectIndexForHotReload(shaderTestDir, null, ref world, out _, out _, out _);
                if (stageAssets.HasFailedShaders)
                {
                    throw new InvalidOperationException("RefreshProjectIndexForHotReload did not clear failed shader entries.");
                }
            }
            finally
            {
                stageAssets.DetachGpu(ref world);
            }

            // Register mock valid ShaderHandles for all 4 built-in UI shaders in AssetRegistry
            ShaderHandle hRounded = ShaderHandle.Create(11u, 1u);
            ShaderHandle hSheen = ShaderHandle.Create(12u, 1u);
            ShaderHandle hRadial = ShaderHandle.Create(13u, 1u);
            ShaderHandle hGradient = ShaderHandle.Create(14u, 1u);
            ShaderHandle hTextFx = ShaderHandle.Create(15u, 1u);
            AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.RoundedPanelId, hRounded);
            AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.SheenId, hSheen);
            AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.RadialFillId, hRadial);
            AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.GradientId, hGradient);
            AssetSystem.RegisterShader(ref world.Assets, StringId.Hash("gold_text"), hTextFx);

            // 1. UiDocument shader fields save/load round-trip + Undo/Redo
            UiDocument doc = uiWs.Doc;
            doc.Name = "shader_hud";
            doc.ReferenceWidth = 1920f;
            doc.ReferenceHeight = 1080f;
            doc.ScaleMode = UiScaleMode.Expand;
            doc.Nodes.Clear();

            UiLayoutNodeData btn = new UiLayoutNodeData
            {
                IdText = FixedString64.From("hero_btn"),
                Id = StringId.Hash("hero_btn"),
                Name = FixedString64.From("HeroButton"),
                ParentIndex = -1,
                Kind = UiNodeKind.Button,
                Text = FixedString256.From("PLAY"),
                Style = UiStyle.DefaultButton(default),
                Visible = 1,
            };
            btn.Style.Anchor = UiAnchor.Center;
            btn.Style.Width = UiSize.Fixed(260f);
            btn.Style.Height = UiSize.Fixed(64f);
            doc.Nodes.Add(btn);
            doc.Undo.Reset(doc.SerializeToUtf8(indented: false));
            doc.IsDirty = false;

            UiLayoutNodeData mutated = doc.Nodes[0];
            mutated.ShaderName = FixedString256.From(BuiltInUiShaders.Sheen);
            mutated.TextShaderName = FixedString256.From("gold_text");
            mutated.Style.ShaderParams = new Vec4(0.65f, 0.2f, 0.5f, 0.35f);
            mutated.Style.BlendMode = SpriteBlendMode.Additive;
            doc.Nodes[0] = mutated;
            doc.CommitUndo();

            if (!doc.SaveAs(uiPath, out string saveErr))
            {
                throw new InvalidOperationException($"UiDocument.SaveAs failed for UI shader test: {saveErr}");
            }

            var reloaded = new UiDocument();
            if (!reloaded.TryLoadFromFile(uiPath, out string loadErr))
            {
                throw new InvalidOperationException($"UiDocument.TryLoadFromFile failed for UI shader test: {loadErr}");
            }

            if (reloaded.Nodes.Count != 1 ||
                reloaded.Nodes[0].ShaderName.ToString() != BuiltInUiShaders.Sheen ||
                reloaded.Nodes[0].TextShaderName.ToString() != "gold_text" ||
                reloaded.Nodes[0].Style.BlendMode != SpriteBlendMode.Additive ||
                MathF.Abs(reloaded.Nodes[0].Style.ShaderParams.X - 0.65f) > 1e-4f ||
                MathF.Abs(reloaded.Nodes[0].Style.ShaderParams.Y - 0.2f) > 1e-4f ||
                MathF.Abs(reloaded.Nodes[0].Style.ShaderParams.Z - 0.5f) > 1e-4f ||
                MathF.Abs(reloaded.Nodes[0].Style.ShaderParams.W - 0.35f) > 1e-4f)
            {
                throw new InvalidOperationException("UiDocument shader fields round-trip mismatch.");
            }

            // Undo must restore empty shader fields & AlphaBlend; Redo must restore them
            if (!uiWs.TryUndo() ||
                doc.Nodes[0].ShaderName.Length != 0 ||
                doc.Nodes[0].TextShaderName.Length != 0 ||
                doc.Nodes[0].Style.BlendMode != SpriteBlendMode.AlphaBlend ||
                MathF.Abs(doc.Nodes[0].Style.ShaderParams.X) > 1e-5f)
            {
                throw new InvalidOperationException("UiWorkspace.TryUndo did not restore UI shader fields.");
            }

            if (!uiWs.TryRedo() ||
                doc.Nodes[0].ShaderName.ToString() != BuiltInUiShaders.Sheen ||
                doc.Nodes[0].TextShaderName.ToString() != "gold_text" ||
                doc.Nodes[0].Style.BlendMode != SpriteBlendMode.Additive ||
                MathF.Abs(doc.Nodes[0].Style.ShaderParams.Z - 0.5f) > 1e-4f)
            {
                throw new InvalidOperationException("UiWorkspace.TryRedo did not restore UI shader fields.");
            }

            // Verify AssetBrowserPanel .hlsl shader assignment to selected UI node
            uiWs.SelectNodeForTest(0);
            var shaderItem = new ProjectAssetItem(
                Path.Combine(shaderTestDir, "assets", "shaders", "holo_ui.hlsl"),
                "assets/shaders/holo_ui.hlsl",
                "holo_ui.hlsl",
                AssetCategory.Shaders,
                128L,
                canonicalKey: "holo_ui");
            if (!uiWs.AssignAssetFromBrowser(shaderItem, console) ||
                doc.Nodes[0].ShaderName.ToString() != "holo_ui")
            {
                throw new InvalidOperationException("UiWorkspace.AssignAssetFromBrowser failed to assign .hlsl shader.");
            }

            // 2. Load real tools/BringUiImport/examples/main_menu.ui.json when present relative to repo root
            string? mainMenuPath = TryFindRepoRelativeFile(Path.Combine("tools", "BringUiImport", "examples", "main_menu.ui.json"));
            if (!string.IsNullOrEmpty(mainMenuPath))
            {
                if (!doc.TryLoadFromFile(mainMenuPath, out string mmErr))
                {
                    throw new InvalidOperationException($"Failed loading real example '{mainMenuPath}': {mmErr}");
                }

                if (doc.Nodes.Count < 10 ||
                    MathF.Abs(doc.ReferenceWidth - 1920f) > 1e-2f ||
                    MathF.Abs(doc.ReferenceHeight - 1080f) > 1e-2f ||
                    doc.ScaleMode != UiScaleMode.Expand)
                {
                    throw new InvalidOperationException($"Unexpected main_menu.ui.json header/nodes: count={doc.Nodes.Count}, ref={doc.ReferenceWidth}x{doc.ReferenceHeight}, mode={doc.ScaleMode}.");
                }

                uiWs.SetCanvasSizeForTest(1920, 1080);
                uiWs.MarkLayoutDirty();
                InputState emptyInput = default;
                uiWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);

                bool sawRounded = false;
                bool sawSheen = false;
                bool sawRadialAdditive = false;
                bool sawGradient = false;
                for (int s = 0; s < world.RenderComponents.SpriteCount; s++)
                {
                    SpriteData sp = world.RenderComponents.Sprites[s];
                    if (sp.Visible == 0)
                    {
                        continue;
                    }

                    if (sp.CustomShader == hRounded)
                    {
                        sawRounded = true;
                    }
                    else if (sp.CustomShader == hSheen)
                    {
                        sawSheen = true;
                    }
                    else if (sp.CustomShader == hRadial && sp.BlendMode == SpriteBlendMode.Additive)
                    {
                        sawRadialAdditive = true;
                    }
                    else if (sp.CustomShader == hGradient)
                    {
                        sawGradient = true;
                    }
                }

                if (!sawRounded || !sawSheen || !sawRadialAdditive || !sawGradient)
                {
                    throw new InvalidOperationException(
                        $"main_menu.ui.json StepHeadlessLayout missing built-in UI shader sprites (rounded={sawRounded}, sheen={sawSheen}, radialAdditive={sawRadialAdditive}, gradient={sawGradient}).");
                }
            }

            Console.WriteLine($"[BringEditor --headless] UI Shader & HTML Import self-test PASSED (main_menu={(mainMenuPath != null ? "verified" : "skipped")}).");
        }
        finally
        {
            uiWs.Dispose();
            stageAssets.Dispose(ref world);
            alloc.Dispose();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunUiShaderAndHtmlImportSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void RunUnity7UiOverhaulSelfTest(string tempRoot)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        string prefsTempDir = Path.Combine(tempRoot, "unity7_prefs_test");
        Directory.CreateDirectory(prefsTempDir);

        ImGuiContextPtr prevCtx = ImGui.GetCurrentContext();
        ImGuiContextPtr testCtx = default;
        bool createdCtx = false;

        try
        {
            // 1. EditorPreferencesSystem: strictly in-memory when persistToDisk == false (never touches user AppData)
            string appDataDir = PlatformPaths.ResolveAppDataDirectory(EditorPreferencesSystem.AppFolderName);
            string appDataPrefsPath = Path.Combine(appDataDir, EditorPreferencesSystem.PreferencesFileName);
            bool appDataExistedBefore = File.Exists(appDataPrefsPath);
            DateTime appDataWriteBefore = appDataExistedBefore ? File.GetLastWriteTimeUtc(appDataPrefsPath) : DateTime.MinValue;

            EditorPreferencesSystem.Initialize(persistToDisk: false);
            if (EditorPreferencesSystem.PersistToDisk || !string.IsNullOrEmpty(EditorPreferencesSystem.PreferencesFilePath))
            {
                throw new InvalidOperationException("EditorPreferencesSystem(persistToDisk: false) must remain strictly in-memory.");
            }

            EditorPreferencesSystem.Current.Theme = EditorThemePreset.LightStudio;
            EditorPreferencesSystem.Current.UiScale = 1.25f;
            if (EditorPreferencesSystem.Save())
            {
                throw new InvalidOperationException("EditorPreferencesSystem.Save() must return false when persistToDisk == false.");
            }

            bool appDataExistedAfter = File.Exists(appDataPrefsPath);
            DateTime appDataWriteAfter = appDataExistedAfter ? File.GetLastWriteTimeUtc(appDataPrefsPath) : DateTime.MinValue;
            if (appDataExistedBefore != appDataExistedAfter || appDataWriteBefore != appDataWriteAfter)
            {
                throw new InvalidOperationException("EditorPreferencesSystem touched user AppData while persistToDisk == false.");
            }

            // 2. JSON round-trip & clamping/sanitization
            EditorPreferencesData sample = EditorPreferencesData.CreateDefault();
            sample.Theme = EditorThemePreset.MidnightSlate;
            sample.UiScale = 1.35f;
            sample.UseSystemDpi = false;
            sample.Density = EditorDensityPreset.Comfortable;
            sample.Rounding = EditorRoundingPreset.Soft;
            sample.UseCustomAccent = true;
            sample.CustomAccentRgb = new Vector4(0.18f, 0.68f, 0.42f, 1.0f);
            sample.PlaymodeTintEnabled = true;
            sample.PlaymodeTintColor = new Vector4(0.32f, 0.50f, 0.72f, 1.0f);
            sample.AlternatingRows = false;
            sample.ShowShortcutHelperBar = false;
            sample.ReopenLastProject = false;
            sample.AutoSaveOnPlay = true;
            sample.HotReloadEnabled = false;
            sample.AssetBrowserMode = AssetBrowserColumnMode.OneColumn;
            sample.AssetThumbnailSize = 112f;
            sample.ActiveLayoutPreset = EditorLayoutPreset.TwoByThree;
            sample.ActiveLayoutName = "2 by 3";
            sample.RecentProjects.Add("C:/Projects/Alpha/Alpha.bproj");
            sample.Toolbar = EditorToolbarConfig.FromPreset(EditorToolbarPreset.Compact);
            sample.Overlays = EditorOverlayConfig.FromPreset(EditorOverlayPreset.Minimal);
            sample.Overlays.Opacity = 0.78f;
            sample.Overlays.SetCollapsed(EditorOverlayConfig.CollapseToolsRail, true);
            sample.Panels.Console = false;

            string json = EditorPreferencesSystem.SerializeToJson(in sample);
            if (!EditorPreferencesSystem.TryDeserializeJson(json, out EditorPreferencesData roundTrip))
            {
                throw new InvalidOperationException("EditorPreferencesSystem.TryDeserializeJson failed on valid serialized JSON.");
            }

            if (roundTrip.Theme != EditorThemePreset.MidnightSlate ||
                MathF.Abs(roundTrip.UiScale - 1.35f) > 1e-3f ||
                roundTrip.UseSystemDpi ||
                roundTrip.Density != EditorDensityPreset.Comfortable ||
                roundTrip.Rounding != EditorRoundingPreset.Soft ||
                !roundTrip.UseCustomAccent ||
                roundTrip.AlternatingRows ||
                roundTrip.ShowShortcutHelperBar ||
                !roundTrip.AutoSaveOnPlay ||
                roundTrip.HotReloadEnabled ||
                roundTrip.AssetBrowserMode != AssetBrowserColumnMode.OneColumn ||
                MathF.Abs(roundTrip.AssetThumbnailSize - 112f) > 1e-2f ||
                roundTrip.ActiveLayoutPreset != EditorLayoutPreset.TwoByThree ||
                roundTrip.Toolbar.Preset != EditorToolbarPreset.Compact ||
                roundTrip.Overlays.Preset != EditorOverlayPreset.Minimal ||
                MathF.Abs(roundTrip.Overlays.Opacity - 0.78f) > 1e-3f ||
                !roundTrip.Overlays.IsCollapsed(EditorOverlayConfig.CollapseToolsRail) ||
                roundTrip.Panels.Console ||
                roundTrip.RecentProjects.Count != 1)
            {
                throw new InvalidOperationException("EditorPreferencesSystem JSON round-trip field mismatch.");
            }

            // Clamping / invalid value sanitization
            EditorPreferencesData dirtyPrefs = EditorPreferencesData.CreateDefault();
            dirtyPrefs.Theme = (EditorThemePreset)99;
            dirtyPrefs.UiScale = 9.5f;
            dirtyPrefs.Density = (EditorDensityPreset)77;
            dirtyPrefs.Rounding = (EditorRoundingPreset)55;
            dirtyPrefs.AssetThumbnailSize = -25f;
            dirtyPrefs.Overlays.Opacity = 4.2f;
            dirtyPrefs.ActiveLayoutPreset = (EditorLayoutPreset)42;
            dirtyPrefs.ActiveLayoutName = "   ";
            for (int i = 0; i < 15; i++)
            {
                dirtyPrefs.RecentProjects.Add($"proj_{i}");
            }

            dirtyPrefs.Sanitize();
            if (dirtyPrefs.Theme != EditorThemePreset.Unity7Graphite ||
                MathF.Abs(dirtyPrefs.UiScale - EditorPreferencesData.MaxUiScale) > 1e-4f ||
                dirtyPrefs.Density != EditorDensityPreset.Default ||
                dirtyPrefs.Rounding != EditorRoundingPreset.Standard ||
                MathF.Abs(dirtyPrefs.AssetThumbnailSize - EditorPreferencesData.MinThumbnailSize) > 1e-4f ||
                MathF.Abs(dirtyPrefs.Overlays.Opacity - EditorOverlayConfig.MaxOpacity) > 1e-4f ||
                dirtyPrefs.ActiveLayoutPreset != EditorLayoutPreset.Default ||
                dirtyPrefs.ActiveLayoutName != "Default" ||
                dirtyPrefs.RecentProjects.Count != EditorPreferencesData.MaxRecentProjects)
            {
                throw new InvalidOperationException("EditorPreferencesData.Sanitize did not clamp out-of-range fields cleanly.");
            }

            // Temp-directory disk persistence & named layout .ini CRUD (zero AppData writes)
            EditorPreferencesSystem.Initialize(persistToDisk: true, overrideDirectory: prefsTempDir);
            EditorPreferencesSystem.Current = sample;
            if (!EditorPreferencesSystem.Save() || !File.Exists(EditorPreferencesSystem.PreferencesFilePath))
            {
                throw new InvalidOperationException("EditorPreferencesSystem failed to save preferences.json into isolated temp directory.");
            }

            EditorPreferencesSystem.Current.Theme = EditorThemePreset.Unity7Graphite;
            if (!EditorPreferencesSystem.Load() || EditorPreferencesSystem.Current.Theme != EditorThemePreset.MidnightSlate)
            {
                throw new InvalidOperationException("EditorPreferencesSystem.Load failed to restore persisted temp preferences.");
            }

            const string TestIni = "[Window][Viewport]\nPos=100,60\nSize=800,500\n";
            if (!EditorPreferencesSystem.SaveLayoutIni("../My Studio/Layout..", TestIni))
            {
                throw new InvalidOperationException("EditorPreferencesSystem.SaveLayoutIni failed.");
            }

            string safeLayoutName = EditorPreferencesSystem.SanitizeLayoutName("../My Studio/Layout..");
            if (safeLayoutName.Contains("..", StringComparison.Ordinal) ||
                safeLayoutName.Contains('/', StringComparison.Ordinal) ||
                safeLayoutName.Contains('\\', StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"SanitizeLayoutName allowed unsafe characters: '{safeLayoutName}'.");
            }

            if (!EditorPreferencesSystem.TryLoadLayoutIni(safeLayoutName, out string loadedIni) || loadedIni != TestIni)
            {
                throw new InvalidOperationException("EditorPreferencesSystem.TryLoadLayoutIni failed round-trip.");
            }

            string[] listedLayouts = EditorPreferencesSystem.ListUserLayouts();
            bool foundSavedLayout = false;
            for (int i = 0; i < listedLayouts.Length; i++)
            {
                if (string.Equals(listedLayouts[i], safeLayoutName, StringComparison.OrdinalIgnoreCase))
                {
                    foundSavedLayout = true;
                    break;
                }
            }

            if (!foundSavedLayout)
            {
                throw new InvalidOperationException("EditorPreferencesSystem.ListUserLayouts missing saved layout.");
            }

            if (!EditorPreferencesSystem.DeleteLayoutIni(safeLayoutName) || EditorPreferencesSystem.TryLoadLayoutIni(safeLayoutName, out _))
            {
                throw new InvalidOperationException("EditorPreferencesSystem.DeleteLayoutIni failed to remove saved layout.");
            }

            // 3. EditorTheme.Apply across all 5 themes, custom accent, 3 densities, 3 roundings, Playmode tint, and zero compounding
            testCtx = ImGui.CreateContext();
            ImGui.SetCurrentContext(testCtx);
            createdCtx = true;
            ImGuiIOPtr testIo = ImGui.GetIO();
            testIo.IniFilename = null;

            for (int t = 0; t <= (int)EditorThemePreset.HighContrast; t++)
            {
                EditorThemePreset preset = (EditorThemePreset)t;
                EditorPreferencesData p = EditorPreferencesData.CreateDefault();
                p.Theme = preset;
                EditorTheme.Apply(in p, displayDpiScale: 1.0f, isPlayModeActive: false);
                if (EditorTheme.ActiveTheme != preset || EditorTheme.IsLightTheme != (preset == EditorThemePreset.LightStudio))
                {
                    throw new InvalidOperationException($"EditorTheme.Apply failed for preset {preset}.");
                }
            }

            EditorPreferencesData accentPrefs = EditorPreferencesData.CreateDefault();
            accentPrefs.UseCustomAccent = true;
            accentPrefs.CustomAccentRgb = new Vector4(0.85f, 0.25f, 0.35f, 1.0f);
            EditorTheme.Apply(in accentPrefs, displayDpiScale: 1.0f, isPlayModeActive: false);
            if (MathF.Abs(EditorTheme.AccentPrimary.X - 0.85f) > 1e-3f || MathF.Abs(EditorTheme.TabOverline.X - 0.85f) > 1e-3f)
            {
                throw new InvalidOperationException("EditorTheme.Apply did not apply custom accent color.");
            }

            float[] densityFramePadY = new float[3];
            float[] densityItemSpaceY = new float[3];
            for (int d = 0; d < 3; d++)
            {
                EditorPreferencesData dp = EditorPreferencesData.CreateDefault();
                dp.Density = (EditorDensityPreset)d;
                EditorTheme.Apply(in dp, displayDpiScale: 1.0f, isPlayModeActive: false);
                densityFramePadY[d] = ImGui.GetStyle().FramePadding.Y;
                densityItemSpaceY[d] = ImGui.GetStyle().ItemSpacing.Y;
            }

            if (!(densityFramePadY[0] < densityFramePadY[1] && densityFramePadY[1] < densityFramePadY[2]) ||
                !(densityItemSpaceY[0] < densityItemSpaceY[1] && densityItemSpaceY[1] < densityItemSpaceY[2]))
            {
                throw new InvalidOperationException("EditorTheme density presets did not produce strictly increasing padding/spacing.");
            }

            float[] roundVals = new float[3];
            for (int r = 0; r < 3; r++)
            {
                EditorPreferencesData rp = EditorPreferencesData.CreateDefault();
                rp.Rounding = (EditorRoundingPreset)r;
                EditorTheme.Apply(in rp, displayDpiScale: 1.0f, isPlayModeActive: false);
                roundVals[r] = ImGui.GetStyle().FrameRounding;
            }

            if (!(roundVals[0] < roundVals[1] && roundVals[1] < roundVals[2]))
            {
                throw new InvalidOperationException("EditorTheme rounding presets did not produce strictly increasing FrameRounding.");
            }

            EditorPreferencesData playPrefs = EditorPreferencesData.CreateDefault();
            playPrefs.PlaymodeTintEnabled = true;
            EditorTheme.Apply(in playPrefs, displayDpiScale: 1.0f, isPlayModeActive: false);
            Vector4 normalChrome = EditorTheme.BgChrome;
            EditorTheme.Apply(in playPrefs, displayDpiScale: 1.0f, isPlayModeActive: true);
            if (!EditorTheme.IsPlayModeTinted || Vector4.Distance(normalChrome, EditorTheme.BgChrome) < 1e-3f)
            {
                throw new InvalidOperationException("EditorTheme Playmode tint failed to tint chrome when active.");
            }

            // Repeated scale application: zero compounding of all ImGuiStyle metrics at both 1.5f and 0.85f (B1)
            float[] scaleTests = { 1.5f, 0.85f };
            for (int st = 0; st < scaleTests.Length; st++)
            {
                EditorPreferencesData scalePrefs = EditorPreferencesData.CreateDefault();
                scalePrefs.UiScale = scaleTests[st];
                EditorTheme.Apply(in scalePrefs, displayDpiScale: 1.5f, isPlayModeActive: false);
                Vector2 fpFirst = ImGui.GetStyle().FramePadding;
                Vector2 isFirst = ImGui.GetStyle().ItemSpacing;
                Vector2 wpFirst = ImGui.GetStyle().WindowPadding;
                float fontScaleFirst = ImGui.GetStyle().FontScaleMain;
                float borderHoverFirst = ImGui.GetStyle().WindowBorderHoverPadding;
                float scrollbarFirst = ImGui.GetStyle().ScrollbarSize;
                float grabMinFirst = ImGui.GetStyle().GrabMinSize;
                float dockSepFirst = ImGui.GetStyle().DockingSeparatorSize;
                float tabOverlineFirst = ImGui.GetStyle().TabBarOverlineSize;

                for (int iter = 0; iter < 10; iter++)
                {
                    EditorTheme.Apply(in scalePrefs, displayDpiScale: 1.5f, isPlayModeActive: false);
                }

                if (Vector2.Distance(fpFirst, ImGui.GetStyle().FramePadding) > 1e-4f ||
                    Vector2.Distance(isFirst, ImGui.GetStyle().ItemSpacing) > 1e-4f ||
                    Vector2.Distance(wpFirst, ImGui.GetStyle().WindowPadding) > 1e-4f ||
                    MathF.Abs(fontScaleFirst - ImGui.GetStyle().FontScaleMain) > 1e-4f ||
                    MathF.Abs(borderHoverFirst - ImGui.GetStyle().WindowBorderHoverPadding) > 1e-4f ||
                    MathF.Abs(scrollbarFirst - ImGui.GetStyle().ScrollbarSize) > 1e-4f ||
                    MathF.Abs(grabMinFirst - ImGui.GetStyle().GrabMinSize) > 1e-4f ||
                    MathF.Abs(dockSepFirst - ImGui.GetStyle().DockingSeparatorSize) > 1e-4f ||
                    MathF.Abs(tabOverlineFirst - ImGui.GetStyle().TabBarOverlineSize) > 1e-4f)
                {
                    throw new InvalidOperationException($"Repeated EditorTheme.Apply calls compounded ImGuiStyle metrics at UiScale={scaleTests[st]}.");
                }
            }

            // 4. EditorLayoutManager: preset labels, panel visibility, startup preservation, maximize/restore (B3)
            HashSet<string> presetLabels = new(StringComparer.Ordinal);
            for (int lp = 0; lp <= (int)EditorLayoutPreset.FocusedViewport; lp++)
            {
                string label = EditorLayoutManager.GetPresetDisplayName((EditorLayoutPreset)lp);
                string desc = EditorLayoutManager.GetPresetDescription((EditorLayoutPreset)lp);
                if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(desc) || !presetLabels.Add(label))
                {
                    throw new InvalidOperationException($"Invalid or duplicate layout preset metadata for {(EditorLayoutPreset)lp}.");
                }
            }

            EditorLayoutState layState = EditorLayoutState.CreateDefault();
            if (!EditorLayoutManager.ShouldRenderPanel(in layState, EditorPanels.Viewport, isPanelVisible: true) ||
                EditorLayoutManager.ShouldRenderPanel(in layState, EditorPanels.Inspector, isPanelVisible: false))
            {
                throw new InvalidOperationException("EditorLayoutManager.ShouldRenderPanel visibility check failed.");
            }

            if (!EditorLayoutManager.ToggleMaximizePanel(ref layState, EditorPanels.Viewport) ||
                !EditorLayoutManager.HasMaximizedPanel(in layState) ||
                !EditorLayoutManager.IsPanelMaximized(in layState, EditorPanels.Viewport) ||
                !EditorLayoutManager.ShouldRenderPanel(in layState, EditorPanels.Viewport, isPanelVisible: true) ||
                EditorLayoutManager.ShouldRenderPanel(in layState, EditorPanels.Viewport, isPanelVisible: false) ||
                EditorLayoutManager.ShouldRenderPanel(in layState, EditorPanels.Inspector, isPanelVisible: true))
            {
                throw new InvalidOperationException("EditorLayoutManager.ToggleMaximizePanel failed to isolate maximized panel or respect panel visibility.");
            }

            if (EditorLayoutManager.ToggleMaximizePanel(ref layState, EditorPanels.Viewport) ||
                EditorLayoutManager.HasMaximizedPanel(in layState) ||
                !EditorLayoutManager.ShouldRenderPanel(in layState, EditorPanels.Inspector, isPanelVisible: true))
            {
                throw new InvalidOperationException("EditorLayoutManager.ToggleMaximizePanel failed to restore panels.");
            }

            // Startup layout build must preserve persisted hidden panels (B3)
            EditorPreferencesData startupLayoutPrefs = EditorPreferencesData.CreateDefault();
            startupLayoutPrefs.Panels.Console = false;
            EditorLayoutState startupLayState = EditorLayoutState.CreateDefault();
            EditorLayoutManager.ApplyPendingLayoutIfNeeded(
                ref startupLayState,
                ref startupLayoutPrefs,
                dockSpaceId: 12345u,
                dockPos: Vector2.Zero,
                dockSize: new Vector2(1280f, 720f));
            if (startupLayoutPrefs.Panels.Console)
            {
                throw new InvalidOperationException("Startup layout build wiped persisted prefs.Panels.Console == false.");
            }

            // FocusedViewport -> Default restores hidden panels
            EditorLayoutManager.ApplyBuiltInPreset(
                ref startupLayState,
                ref startupLayoutPrefs,
                EditorLayoutPreset.FocusedViewport,
                dockSpaceId: 12345u,
                dockPos: Vector2.Zero,
                dockSize: new Vector2(1280f, 720f));
            if (startupLayoutPrefs.Panels.Hierarchy || startupLayoutPrefs.Panels.Console || startupLayoutPrefs.Panels.AssetBrowser)
            {
                throw new InvalidOperationException("FocusedViewport preset did not hide secondary panels.");
            }

            EditorLayoutManager.ApplyBuiltInPreset(
                ref startupLayState,
                ref startupLayoutPrefs,
                EditorLayoutPreset.Default,
                dockSpaceId: 12345u,
                dockPos: Vector2.Zero,
                dockSize: new Vector2(1280f, 720f));
            if (!startupLayoutPrefs.Panels.Hierarchy || !startupLayoutPrefs.Panels.Console || !startupLayoutPrefs.Panels.AssetBrowser)
            {
                throw new InvalidOperationException("Switching FocusedViewport -> Default did not restore standard panels.");
            }

            // All-hidden fallback restores standard panels on startup
            EditorPreferencesData allHiddenPrefs = EditorPreferencesData.CreateDefault();
            allHiddenPrefs.Panels.Hierarchy = false;
            allHiddenPrefs.Panels.Viewport = false;
            allHiddenPrefs.Panels.Inspector = false;
            allHiddenPrefs.Panels.AssetBrowser = false;
            allHiddenPrefs.Panels.Console = false;
            EditorLayoutState allHiddenState = EditorLayoutState.CreateDefault();
            EditorLayoutManager.ApplyPendingLayoutIfNeeded(
                ref allHiddenState,
                ref allHiddenPrefs,
                dockSpaceId: 12346u,
                dockPos: Vector2.Zero,
                dockSize: new Vector2(1280f, 720f));
            if (!allHiddenPrefs.Panels.Viewport || !allHiddenPrefs.Panels.Hierarchy)
            {
                throw new InvalidOperationException("Startup layout build did not recover when all 5 standard panels were hidden.");
            }

            // 5. EditorCommandPalette.ComputeFuzzyScore ordering invariants
            int scoreExact = EditorCommandPalette.ComputeFuzzyScore("Save", "Save", "File");
            int scorePrefix = EditorCommandPalette.ComputeFuzzyScore("Sav", "Save", "File");
            int scoreWordBoundary = EditorCommandPalette.ComputeFuzzyScore("Layout", "Save Layout", "Window");
            int scoreAcronym = EditorCommandPalette.ComputeFuzzyScore("SL", "Save Layout", "Window");
            int scoreSubstring = EditorCommandPalette.ComputeFuzzyScore("ave", "Save", "File");
            int scoreSubseq = EditorCommandPalette.ComputeFuzzyScore("svly", "Save Layout", "Window");
            int scoreMiss = EditorCommandPalette.ComputeFuzzyScore("zzz", "Save Layout", "Window");
            int scoreMulti = EditorCommandPalette.ComputeFuzzyScore("light theme", "Light Studio", "Appearance Theme");

            if (!(scoreExact > scorePrefix &&
                  scorePrefix > scoreWordBoundary &&
                  scoreWordBoundary > scoreSubstring &&
                  scoreAcronym > scoreSubseq &&
                  scoreSubseq > 0 &&
                  scoreMiss == 0 &&
                  scoreMulti > 0))
            {
                throw new InvalidOperationException(
                    $"EditorCommandPalette.ComputeFuzzyScore ordering invariant violated (exact={scoreExact}, prefix={scorePrefix}, wb={scoreWordBoundary}, acronym={scoreAcronym}, sub={scoreSubstring}, seq={scoreSubseq}, miss={scoreMiss}, multi={scoreMulti}).");
            }

            // 6. EditorSelectionHistory: push, dedup, back/forward, branch truncation, 50-entry wraparound
            EditorSelectionHistory history = EditorSelectionHistory.Create();
            if (history.Count != 0 || history.CanGoBack || history.CanGoForward)
            {
                throw new InvalidOperationException("Fresh EditorSelectionHistory should be empty.");
            }

            history.Push("k0", "Obj 0", workspace: 1, kind: 1, index: 0, subIndex: 0);
            history.Push("k0", "Obj 0", workspace: 1, kind: 1, index: 0, subIndex: 0);
            if (history.Count != 1)
            {
                throw new InvalidOperationException("EditorSelectionHistory failed to deduplicate consecutive identical pushes.");
            }

            history.Push("k1", "Obj 1", workspace: 1, kind: 1, index: 1, subIndex: 0);
            history.Push("k2", "Obj 2", workspace: 1, kind: 1, index: 2, subIndex: 0);
            if (!history.TryPeekBack(out EditorSelectionHistoryEntry peekBack1) || peekBack1.Label != "Obj 1" ||
                history.TryPeekForward(out _))
            {
                throw new InvalidOperationException("EditorSelectionHistory.TryPeekBack/TryPeekForward failed.");
            }

            if (!history.CanGoBack || history.CanGoForward || !history.GoBack(out EditorSelectionHistoryEntry back1) || back1.Key != "k1")
            {
                throw new InvalidOperationException("EditorSelectionHistory.GoBack failed.");
            }

            if (!history.TryPeekForward(out EditorSelectionHistoryEntry peekFwd1) || peekFwd1.Label != "Obj 2")
            {
                throw new InvalidOperationException("EditorSelectionHistory.TryPeekForward failed after GoBack.");
            }

            if (!history.CanGoForward || !history.GoForward(out EditorSelectionHistoryEntry fwd1) || fwd1.Key != "k2")
            {
                throw new InvalidOperationException("EditorSelectionHistory.GoForward failed.");
            }

            // Branch truncation after GoBack + new Push
            _ = history.GoBack(out _);
            history.Push("k_branch", "Branch", workspace: 1, kind: 1, index: 99, subIndex: 0);
            if (history.CanGoForward || history.Count != 3 || !history.TryGetCurrent(out EditorSelectionHistoryEntry curBranch) || curBranch.Key != "k_branch")
            {
                throw new InvalidOperationException("EditorSelectionHistory failed to truncate forward branch on new push.");
            }

            // 50-entry wraparound check
            history.Clear();
            for (int i = 0; i < 75; i++)
            {
                history.Push($"item_{i}", $"Item {i}", workspace: 1, kind: 1, index: i, subIndex: 0);
            }

            if (history.Count != EditorSelectionHistory.Capacity || history.CanGoForward)
            {
                throw new InvalidOperationException($"EditorSelectionHistory wraparound count mismatch (count={history.Count}).");
            }

            int backSteps = 0;
            EditorSelectionHistoryEntry oldest = default;
            while (history.GoBack(out EditorSelectionHistoryEntry stepEntry))
            {
                oldest = stepEntry;
                backSteps++;
            }

            if (backSteps != EditorSelectionHistory.Capacity - 1 || oldest.Key != "item_25")
            {
                throw new InvalidOperationException($"EditorSelectionHistory wraparound oldest mismatch (steps={backSteps}, oldest={oldest.Key}).");
            }

            // 7. Wave 3 CLI QA & Style flag parsing
            string[] cliArgs =
            {
                "--verify-render",
                "--verify-width", "1600",
                "--verify-height", "900",
                "--verify-out-name", "../nested/level_shot.png",
                "--theme", "light",
                "--layout", "2by3",
                "--ui-scale", "1.25",
                "--density", "compact",
                "--verify-shot", "inspector",
            };
            if (!Program.TryParseArgs(cliArgs, out EditorLaunchOptions parsedOpts, out string cliErr))
            {
                throw new InvalidOperationException($"Program.TryParseArgs failed on valid Wave 3 CLI flags: {cliErr}");
            }

            if (parsedOpts.VerifyWidth != 1600 ||
                parsedOpts.VerifyHeight != 900 ||
                parsedOpts.VerifyOutName != "level_shot.png" ||
                !parsedOpts.HasThemeOverride || parsedOpts.ThemeOverride != EditorThemePreset.LightStudio ||
                !parsedOpts.HasLayoutOverride || parsedOpts.LayoutOverride != EditorLayoutPreset.TwoByThree ||
                !parsedOpts.HasUiScaleOverride || MathF.Abs(parsedOpts.UiScaleOverride - 1.25f) > 1e-4f ||
                !parsedOpts.HasDensityOverride || parsedOpts.DensityOverride != EditorDensityPreset.Compact ||
                parsedOpts.VerifyShot != EditorVerifyShotKind.Inspector)
            {
                throw new InvalidOperationException("Program.TryParseArgs produced unexpected values for Wave 3 CLI flags.");
            }

            string[] clampArgs = { "--verify-width", "100", "--verify-height", "9999", "--ui-scale", "4.0" };
            if (!Program.TryParseArgs(clampArgs, out EditorLaunchOptions clampedOpts, out cliErr) ||
                clampedOpts.VerifyWidth != EditorLaunchOptions.MinVerifyWidth ||
                clampedOpts.VerifyHeight != EditorLaunchOptions.MaxVerifyHeight ||
                MathF.Abs(clampedOpts.UiScaleOverride - EditorPreferencesData.MaxUiScale) > 1e-4f)
            {
                throw new InvalidOperationException("Program.TryParseArgs failed to clamp extreme QA dimensions/scale.");
            }

            if (Program.TryParseArgs(new[] { "--theme", "invalid-theme" }, out _, out _) ||
                Program.TryParseArgs(new[] { "--layout", "invalid-layout" }, out _, out _) ||
                Program.TryParseArgs(new[] { "--density", "invalid-density" }, out _, out _) ||
                Program.TryParseArgs(new[] { "--verify-shot", "invalid-shot" }, out _, out _))
            {
                throw new InvalidOperationException("Program.TryParseArgs accepted invalid enum CLI values.");
            }

            // Missing trailing values on CLI flags must fail cleanly (P8)
            string[] missingValueFlags =
            {
                "--verify-width",
                "--verify-height",
                "--verify-out-name",
                "--theme",
                "--layout",
                "--ui-scale",
                "--density",
                "--verify-shot",
            };
            for (int mf = 0; mf < missingValueFlags.Length; mf++)
            {
                if (Program.TryParseArgs(new[] { missingValueFlags[mf] }, out _, out _))
                {
                    throw new InvalidOperationException($"Program.TryParseArgs accepted missing trailing value for '{missingValueFlags[mf]}'.");
                }
            }

            // 8. RecentProjects dedup & corrupt preferences.json recovery + AutoSaveOnPlay default (B10, P8)
            if (!EditorPreferencesData.CreateDefault().AutoSaveOnPlay)
            {
                throw new InvalidOperationException("EditorPreferencesData.CreateDefault().AutoSaveOnPlay must be true.");
            }

            EditorPreferencesData dupRecents = EditorPreferencesData.CreateDefault();
            dupRecents.RecentProjects.Add("C:/Proj/Alpha.bproj");
            dupRecents.RecentProjects.Add("C:/Proj/Beta.bproj");
            dupRecents.RecentProjects.Add("C:/Proj/Alpha.bproj");
            dupRecents.RecentProjects.Add("   ");
            dupRecents.Sanitize();
            if (dupRecents.RecentProjects.Count != 2 || dupRecents.RecentProjects[0] != "C:/Proj/Alpha.bproj" || dupRecents.RecentProjects[1] != "C:/Proj/Beta.bproj")
            {
                throw new InvalidOperationException("EditorPreferencesData.Sanitize did not deduplicate RecentProjects cleanly.");
            }

            string corruptPrefsDir = Path.Combine(tempRoot, "corrupt_prefs_test");
            Directory.CreateDirectory(corruptPrefsDir);
            File.WriteAllText(Path.Combine(corruptPrefsDir, EditorPreferencesSystem.PreferencesFileName), "{ this is not valid json !!!");
            EditorPreferencesSystem.Initialize(persistToDisk: true, overrideDirectory: corruptPrefsDir);
            if (EditorPreferencesSystem.Current.Theme != EditorThemePreset.Unity7Graphite ||
                !EditorPreferencesSystem.Current.AutoSaveOnPlay)
            {
                throw new InvalidOperationException("Corrupt preferences.json did not recover cleanly to factory defaults.");
            }

            // 9. Inspector Lock (LevelWorkspace + UiWorkspace) and VFX Play/Pause/Step regression tests (B2, B4)
            RunWorkspaceLockAndVfxPlaySelfTests(tempRoot);

            // 10. Per-parent Hierarchy collapse/expand across Level Objects and UI Widgets (multi-level, search, mutations, keyboard, ImGui height)
            if (!Program.TryParseArgs(new[] { "--verify-shot", "hierarchy-collapsed" }, out EditorLaunchOptions hierShotOpts, out _) ||
                hierShotOpts.VerifyShot != EditorVerifyShotKind.HierarchyCollapsed)
            {
                throw new InvalidOperationException("Program.TryParseArgs failed to parse '--verify-shot hierarchy-collapsed'.");
            }

            if (!Program.TryParseArgs(new[] { "--verify-shot", "hierarchy-hidden" }, out EditorLaunchOptions hiddenShotOpts, out _) ||
                hiddenShotOpts.VerifyShot != EditorVerifyShotKind.HierarchyHidden)
            {
                throw new InvalidOperationException("Program.TryParseArgs failed to parse '--verify-shot hierarchy-hidden'.");
            }

            RunHierarchyParentCollapseSelfTests(tempRoot);
            RunHierarchicalVisibilitySelfTests(tempRoot);

            Console.WriteLine("[BringEditor --headless] Unity 7 UI Overhaul self-test PASSED (Preferences, Themes/Scale non-compounding, LayoutManager, CommandPalette, SelectionHistory, CLI QA flags, InspectorLock, VfxPlayStep).");
        }
        finally
        {
            EditorPreferencesSystem.Initialize(persistToDisk: false);
            if (createdCtx)
            {
                ImGui.SetCurrentContext(testCtx);
                ImGui.DestroyContext(testCtx);
                ImGui.SetCurrentContext(prevCtx);
                EditorTheme.ResetFontRefs();
            }
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunUnity7UiOverhaulSelfTest leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void RunWorkspaceLockAndVfxPlaySelfTests(string tempRoot)
    {
        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 1 * 1024 * 1024,
            scratchBytes: 4 * 1024 * 1024,
            dynamicBytes: 1 * 1024 * 1024);
        EngineWorld world = default;
        var stageAssets = new PreviewStageAssets();
        var levelWs = new LevelWorkspace();
        var uiWs = new UiWorkspace();
        var vfxWs = new VfxLookWorkspace();
        var console = new EditorConsoleLog();

        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 512, maxParticles: 1024);
            stageAssets.Initialize(ref world, ref alloc);

            // A. LevelWorkspace Inspector Lock across DeleteSelected (before/after/at), MoveObjectToScene, and UnloadScene (B2)
            levelWs.Initialize(ref world, ref alloc, stageAssets, tempRoot);
            levelWs.SetActive(ref world, true);
            levelWs.ResetToSingleNewScene(withStarterContent: false);
            LevelDocument sc0 = levelWs.Scenes[0].Doc;
            for (int i = 0; i < 4; i++)
            {
                LevelObjectData o = LevelObjectData.Default;
                o.Name = FixedString64.From($"obj_{i}");
                o.Id = o.Name.ToStringId();
                sc0.Objects.Add(o);
            }

            sc0.CommitUndo();

            // Lock onto obj_2 (index 2)
            levelWs.Select(0, LevelSelectionKind.Object, 2);
            levelWs.SetInspectorLocked(true);
            if (!levelWs.IsInspectorLocked || levelWs.LockedSelectionIndexForTest != 2)
            {
                throw new InvalidOperationException("LevelWorkspace failed to lock Inspector onto obj_2.");
            }

            // Delete obj_3 (after locked index 2) -> locked index must stay 2 (still obj_2)
            levelWs.Select(0, LevelSelectionKind.Object, 3);
            levelWs.DeleteSelected(console);
            if (!levelWs.IsInspectorLocked || levelWs.LockedSelectionIndexForTest != 2 || sc0.Objects[2].Name.ToString() != "obj_2")
            {
                throw new InvalidOperationException("LevelWorkspace lock drifted when deleting an object after locked index.");
            }

            // Delete obj_0 (before locked index 2) -> locked index must decrement to 1 (still obj_2)
            levelWs.Select(0, LevelSelectionKind.Object, 0);
            levelWs.DeleteSelected(console);
            if (!levelWs.IsInspectorLocked || levelWs.LockedSelectionIndexForTest != 1 || sc0.Objects[1].Name.ToString() != "obj_2")
            {
                throw new InvalidOperationException("LevelWorkspace lock did not decrement when deleting an object before locked index.");
            }

            // Move locked obj_2 (scene 0, idx 1) to scene 1 while obj_1 (scene 0, idx 0) is selected -> must move obj_2, NOT obj_1!
            int scene1Idx = levelWs.AddNewAdditiveScene("sub_lock_target");
            levelWs.Select(0, LevelSelectionKind.Object, 0);
            if (!levelWs.MoveObjectToScene(0, 1, scene1Idx, console))
            {
                throw new InvalidOperationException("LevelWorkspace.MoveObjectToScene failed for locked object.");
            }

            if (sc0.Objects.Count != 1 || sc0.Objects[0].Name.ToString() != "obj_1" ||
                levelWs.Scenes[scene1Idx].Doc.Objects.Count != 1 || levelWs.Scenes[scene1Idx].Doc.Objects[0].Name.ToString() != "obj_2" ||
                !levelWs.IsInspectorLocked || levelWs.LockedSceneIndexForTest != scene1Idx || levelWs.LockedSelectionIndexForTest != 0)
            {
                throw new InvalidOperationException("LevelWorkspace.MoveObjectToScene moved wrong object or failed to remap Inspector Lock.");
            }

            // Unload scene 0 (before locked scene 1) -> locked scene index must decrement to 0
            if (!levelWs.UnloadScene(0, ref world, ref alloc, out _) ||
                !levelWs.IsInspectorLocked ||
                levelWs.LockedSceneIndexForTest != 0 ||
                levelWs.Scenes[0].Doc.Objects[0].Name.ToString() != "obj_2")
            {
                throw new InvalidOperationException("LevelWorkspace.UnloadScene failed to decrement locked scene index.");
            }

            // Delete at locked index (scene 0, idx 0) -> must unlock
            levelWs.Select(0, LevelSelectionKind.Object, 0);
            levelWs.DeleteSelected(console);
            if (levelWs.IsInspectorLocked)
            {
                throw new InvalidOperationException("LevelWorkspace did not unlock Inspector when locked object was deleted.");
            }

            // Unload locked scene -> must unlock
            int extraSceneIdx = levelWs.AddNewAdditiveScene("sub_unload_locked");
            LevelObjectData extraObj = LevelObjectData.Default;
            extraObj.Name = FixedString64.From("extra_obj");
            extraObj.Id = extraObj.Name.ToStringId();
            levelWs.Scenes[extraSceneIdx].Doc.Objects.Add(extraObj);
            levelWs.Select(extraSceneIdx, LevelSelectionKind.Object, 0);
            levelWs.SetInspectorLocked(true);
            if (!levelWs.UnloadScene(extraSceneIdx, ref world, ref alloc, out _) || levelWs.IsInspectorLocked)
            {
                throw new InvalidOperationException("LevelWorkspace did not unlock Inspector when locked scene was unloaded.");
            }

            // B. UiWorkspace Inspector Lock across MoveNodeSibling and DeleteSelected (B2)
            uiWs.Initialize(ref world, ref alloc, stageAssets, tempRoot);
            uiWs.Doc.Nodes.Clear();
            UiLayoutNodeData rootNode = new()
            {
                ParentIndex = -1,
                Visible = 1,
                Name = FixedString64.From("Root"),
                IdText = FixedString64.From("root"),
            };
            rootNode.Id = rootNode.IdText.ToStringId();
            uiWs.Doc.Nodes.Add(rootNode);

            for (int c = 0; c < 3; c++)
            {
                UiLayoutNodeData child = new()
                {
                    ParentIndex = 0,
                    Visible = 1,
                    Name = FixedString64.From($"Child_{c}"),
                    IdText = FixedString64.From($"child_{c}"),
                };
                child.Id = child.IdText.ToStringId();
                uiWs.Doc.Nodes.Add(child);
            }

            uiWs.Doc.CommitUndo();

            // Lock onto Child_1 (index 2) and move it up -> swaps with Child_0 (index 1)
            uiWs.SelectNodeForTest(2);
            uiWs.SetInspectorLocked(true);
            int movedNodeIdx = uiWs.MoveNodeSibling(2, -1);
            if (movedNodeIdx != 1 || !uiWs.IsInspectorLocked || uiWs.LockedNodeIndexForTest != 1 || uiWs.Doc.Nodes[1].Name.ToString() != "Child_1")
            {
                throw new InvalidOperationException("UiWorkspace.MoveNodeSibling failed to remap locked widget index.");
            }

            // Delete Child_2 (index 3, after locked index 1) -> lock stays at 1
            uiWs.SelectNodeForTest(3);
            uiWs.DeleteSelected(console);
            if (!uiWs.IsInspectorLocked || uiWs.LockedNodeIndexForTest != 1 || uiWs.Doc.Nodes[1].Name.ToString() != "Child_1")
            {
                throw new InvalidOperationException("UiWorkspace.DeleteSelected corrupted locked widget after deletion.");
            }

            // Move Child_1 down to index 2, then delete Child_0 (index 1, before locked index 2) -> lock decrements to 1
            _ = uiWs.MoveNodeSibling(1, 1);
            uiWs.SelectNodeForTest(1);
            uiWs.DeleteSelected(console);
            if (!uiWs.IsInspectorLocked || uiWs.LockedNodeIndexForTest != 1 || uiWs.Doc.Nodes[1].Name.ToString() != "Child_1")
            {
                throw new InvalidOperationException("UiWorkspace.DeleteSelected did not decrement locked widget index.");
            }

            // Delete locked widget (index 1) -> unlocks
            uiWs.SelectNodeForTest(1);
            uiWs.DeleteSelected(console);
            if (uiWs.IsInspectorLocked)
            {
                throw new InvalidOperationException("UiWorkspace.DeleteSelected did not unlock when locked widget was deleted.");
            }

            // C. VfxLookWorkspace Pause -> Sync -> Resume -> EnsureAssetsSynced & StepFrame (B4)
            vfxWs.Initialize(ref world, ref alloc, stageAssets);
            vfxWs.SetActive(ref world, active: true);
            vfxWs.IsPlaying = false;
            vfxWs.EnsureAssetsSynced(ref world, tempRoot, ref alloc, stageAssets);
            ParticleEmitterData* emPtr = ParticleSystem.TryGetEmitter(in world.Particles, vfxWs.EmitterForTest);
            if (emPtr == null || emPtr->Enabled != 0)
            {
                throw new InvalidOperationException("VfxLookWorkspace emitter was not disabled after IsPlaying = false + sync.");
            }

            // StepFrame must temporarily re-enable emitter for stepped tick, then next paused sync disables it again
            vfxWs.PrepareStepFrame(ref world);
            emPtr = ParticleSystem.TryGetEmitter(in world.Particles, vfxWs.EmitterForTest);
            if (emPtr == null || emPtr->Enabled == 0)
            {
                throw new InvalidOperationException("VfxLookWorkspace.PrepareStepFrame did not enable emitter for stepped tick.");
            }

            vfxWs.EnsureAssetsSynced(ref world, tempRoot, ref alloc, stageAssets);
            emPtr = ParticleSystem.TryGetEmitter(in world.Particles, vfxWs.EmitterForTest);
            if (emPtr == null || emPtr->Enabled != 0)
            {
                throw new InvalidOperationException("VfxLookWorkspace emitter did not return to disabled after stepped tick while paused.");
            }

            // Resume via IsPlaying = true must re-enable emitter on EnsureAssetsSynced
            vfxWs.IsPlaying = true;
            vfxWs.EnsureAssetsSynced(ref world, tempRoot, ref alloc, stageAssets);
            emPtr = ParticleSystem.TryGetEmitter(in world.Particles, vfxWs.EmitterForTest);
            if (emPtr == null || emPtr->Enabled == 0)
            {
                throw new InvalidOperationException("VfxLookWorkspace IsPlaying = true did not re-enable GPU emitter on EnsureAssetsSynced.");
            }
        }
        finally
        {
            uiWs.Dispose();
            levelWs.Dispose(ref world, ref alloc);
            stageAssets.Dispose(ref world);
            alloc.Dispose();
        }
    }

    private static void RunHierarchyParentCollapseSelfTests(string tempRoot)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 1 * 1024 * 1024,
            scratchBytes: 4 * 1024 * 1024,
            dynamicBytes: 1 * 1024 * 1024);
        EngineWorld world = default;
        var stageAssets = new PreviewStageAssets();
        var levelWs = new LevelWorkspace();
        var uiWs = new UiWorkspace();
        var console = new EditorConsoleLog();

        ImGuiContextPtr prevCtx = ImGui.GetCurrentContext();
        ImGuiContextPtr hierCtx = ImGui.CreateContext();
        ImGui.SetCurrentContext(hierCtx);
        ImGuiSdl3Input.ConfigureContext();
        ImGuiIOPtr io = ImGui.GetIO();
        io.IniFilename = null;
        EditorPreferencesData defaultPrefs = EditorPreferencesData.CreateDefault();
        EditorTheme.Apply(in defaultPrefs, displayDpiScale: 1.0f, isPlayModeActive: false);

        void DrawLevelHierarchyFrame()
        {
            io.DisplaySize = new Vector2(1280f, 720f);
            io.DeltaTime = 1f / 60f;
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(new Vector2(20f, 20f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(280f, 600f), ImGuiCond.Always);
            _ = levelWs.DrawHierarchyPanel(console);
            ImGui.Render();
        }

        void DrawUiHierarchyFrame()
        {
            io.DisplaySize = new Vector2(1280f, 720f);
            io.DeltaTime = 1f / 60f;
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(new Vector2(20f, 20f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(280f, 600f), ImGuiCond.Always);
            uiWs.DrawHierarchyPanel(console);
            ImGui.Render();
        }

        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 512, maxParticles: 1024);
            stageAssets.Initialize(ref world, ref alloc);

            // =========================================================================
            // A. Level Objects multi-level parent collapse/expand (root -> child-parent -> grandchild-parent -> leaf)
            // =========================================================================
            levelWs.Initialize(ref world, ref alloc, stageAssets, tempRoot);
            levelWs.ResetToSingleNewScene(withStarterContent: false);
            LevelDocument lvDoc = levelWs.Scenes[0].Doc;

            LevelObjectData MakeObj(string name, int parentIndex, LevelObjectKind kind = LevelObjectKind.Empty)
            {
                LevelObjectData o = LevelObjectData.Default;
                o.Name = FixedString64.From(name);
                o.Id = o.Name.ToStringId();
                o.ParentIndex = parentIndex;
                o.Kind = kind;
                return o;
            }

            // 0: RootEnv -> 1: SubRoom (child-who-is-also-a-parent!) -> 2: SubProps (grandchild-parent!) -> 3: Torch (leaf)
            //            -> 4: Floor (leaf under RootEnv)
            // 5: RootLighting -> 6: KeyLight (leaf)
            // 7: LoneLeaf (root leaf, 0 children)
            lvDoc.Objects.Add(MakeObj("RootEnv", -1));
            lvDoc.Objects.Add(MakeObj("SubRoom", 0));
            lvDoc.Objects.Add(MakeObj("SubProps", 1));
            lvDoc.Objects.Add(MakeObj("Torch", 2, LevelObjectKind.GltfModel));
            lvDoc.Objects.Add(MakeObj("Floor", 0, LevelObjectKind.GltfModel));
            lvDoc.Objects.Add(MakeObj("RootLighting", -1));
            lvDoc.Objects.Add(MakeObj("KeyLight", 5, LevelObjectKind.PointLight));
            lvDoc.Objects.Add(MakeObj("LoneLeaf", -1, LevelObjectKind.GltfModel));
            lvDoc.Colliders.Add(new LevelColliderData { Id = StringId.Hash("col_floor"), Name = FixedString64.From("FloorCol"), Kind = LevelColliderKind.Box3D });
            lvDoc.Markers.Add(new LevelMarkerData { Id = StringId.Hash("mk_spawn"), Name = FixedString64.From("Spawn0"), Kind = StringId.Hash("Spawn"), KindText = FixedString64.From("Spawn") });
            lvDoc.CommitUndo();

            // Leaf cannot be collapsed
            if (levelWs.SetObjectCollapsed(0, 7, true) || levelWs.IsObjectCollapsed(0, 7))
            {
                throw new InvalidOperationException("LevelWorkspace allowed collapsing a leaf object with 0 children.");
            }

            // Warm-up + measure fully expanded ImGui row count and content height (8 objects + 1 collider + 1 marker = 10 rows)
            DrawLevelHierarchyFrame();
            int lvRowsExpanded = levelWs.LastVisibleHierarchyRowCount;
            float lvHeightExpanded = levelWs.LastHierarchyContentHeight;
            if (lvRowsExpanded != 10 || lvHeightExpanded <= 0f)
            {
                throw new InvalidOperationException($"LevelHierarchy expanded expected 10 visible rows, got {lvRowsExpanded} (h={lvHeightExpanded}).");
            }

            // Collapse nested child-parent SubRoom (1) -> hides SubProps (2) and Torch (3) -> 8 rows, strictly smaller height!
            if (!levelWs.SetObjectCollapsed(0, 1, true) || !levelWs.IsObjectCollapsed(0, 1))
            {
                throw new InvalidOperationException("LevelWorkspace failed to collapse nested child-parent SubRoom.");
            }

            DrawLevelHierarchyFrame();
            int lvRowsSubCollapsed = levelWs.LastVisibleHierarchyRowCount;
            float lvHeightSubCollapsed = levelWs.LastHierarchyContentHeight;
            if (lvRowsSubCollapsed != 8 || !(lvHeightSubCollapsed < lvHeightExpanded))
            {
                throw new InvalidOperationException($"Collapsing nested child-parent SubRoom expected 8 rows & smaller height (rows={lvRowsSubCollapsed}, h={lvHeightSubCollapsed} vs {lvHeightExpanded}).");
            }

            // Collapse RootEnv (0) -> hides SubRoom (1), SubProps (2), Torch (3), Floor (4) -> 6 rows, strictly smaller height!
            if (!levelWs.SetObjectCollapsed(0, 0, true))
            {
                throw new InvalidOperationException("LevelWorkspace failed to collapse root parent RootEnv.");
            }

            DrawLevelHierarchyFrame();
            int lvRowsRootCollapsed = levelWs.LastVisibleHierarchyRowCount;
            float lvHeightRootCollapsed = levelWs.LastHierarchyContentHeight;
            if (lvRowsRootCollapsed != 6 || !(lvHeightRootCollapsed < lvHeightSubCollapsed))
            {
                throw new InvalidOperationException($"Collapsing RootEnv expected 6 rows & smaller height (rows={lvRowsRootCollapsed}, h={lvHeightRootCollapsed} vs {lvHeightSubCollapsed}).");
            }

            // Re-expanding RootEnv (0) MUST preserve SubRoom (1)'s collapsed state (8 rows, NOT 10)!
            if (!levelWs.SetObjectCollapsed(0, 0, false) || !levelWs.IsObjectCollapsed(0, 1))
            {
                throw new InvalidOperationException("Re-expanding RootEnv did not preserve nested SubRoom collapsed state.");
            }

            DrawLevelHierarchyFrame();
            if (levelWs.LastVisibleHierarchyRowCount != 8)
            {
                throw new InvalidOperationException($"After re-expanding RootEnv with SubRoom still collapsed expected 8 rows, got {levelWs.LastVisibleHierarchyRowCount}.");
            }

            // Search while collapsed: searching "Torch" must temporarily reveal RootEnv -> SubRoom -> SubProps -> Torch without clobbering SubRoom's collapsed flag!
            levelWs.SetObjectCollapsed(0, 0, true);
            levelWs.SetSectionCollapsed(0, LevelSelectionKind.Object, true);
            levelWs.SetHierarchySearchForTest("Torch");
            DrawLevelHierarchyFrame();
            if (levelWs.LastVisibleHierarchyRowCount != 4)
            {
                throw new InvalidOperationException($"Search 'Torch' while collapsed expected 4 ancestor+match rows, got {levelWs.LastVisibleHierarchyRowCount}.");
            }

            // Clearing search restores collapsed states cleanly!
            levelWs.SetHierarchySearchForTest(string.Empty);
            if (!levelWs.IsObjectCollapsed(0, 0) || !levelWs.IsObjectCollapsed(0, 1) || !levelWs.IsSectionCollapsed(0, LevelSelectionKind.Object))
            {
                throw new InvalidOperationException("Search filter permanently overwrote saved Level collapsed state.");
            }

            levelWs.SetSectionCollapsed(0, LevelSelectionKind.Object, false);
            levelWs.SetObjectCollapsed(0, 0, false);

            // Keyboard navigation: Up/Down walks visible rows (skipping collapsed descendants of SubRoom), Left collapses/jumps to parent, Right expands/enters child
            levelWs.Select(0, LevelSelectionKind.Object, 1); // SubRoom (currently collapsed)
            DrawLevelHierarchyFrame();
            if (!levelWs.HandleHierarchyKeyboardStep(up: false, down: true, left: false, right: false) ||
                levelWs.SelectionKind != LevelSelectionKind.Object ||
                levelWs.SelectionIndex != 4)
            {
                throw new InvalidOperationException($"Down arrow from collapsed SubRoom should jump to Floor (4), got kind={levelWs.SelectionKind} idx={levelWs.SelectionIndex}.");
            }

            // Up back to SubRoom (1), then Right expands SubRoom, then Right enters SubProps (2), then Left jumps back to SubRoom (1), then Left collapses SubRoom (1)
            levelWs.HandleHierarchyKeyboardStep(up: true, down: false, left: false, right: false);
            if (levelWs.SelectionIndex != 1)
            {
                throw new InvalidOperationException("Up arrow failed to return to SubRoom (1).");
            }

            levelWs.HandleHierarchyKeyboardStep(up: false, down: false, left: false, right: true);
            if (levelWs.IsObjectCollapsed(0, 1))
            {
                throw new InvalidOperationException("Right arrow failed to expand collapsed SubRoom.");
            }

            levelWs.HandleHierarchyKeyboardStep(up: false, down: false, left: false, right: true);
            if (levelWs.SelectionIndex != 2)
            {
                throw new InvalidOperationException($"Right arrow on expanded SubRoom should select first child SubProps (2), got {levelWs.SelectionIndex}.");
            }

            levelWs.HandleHierarchyKeyboardStep(up: false, down: false, left: true, right: false);
            if (!levelWs.IsObjectCollapsed(0, 2))
            {
                throw new InvalidOperationException("Left arrow on expanded child-parent SubProps (2) should collapse it.");
            }

            levelWs.HandleHierarchyKeyboardStep(up: false, down: false, left: true, right: false);
            if (levelWs.SelectionIndex != 1)
            {
                throw new InvalidOperationException($"Second Left arrow on collapsed SubProps should jump to parent SubRoom (1), got {levelWs.SelectionIndex}.");
            }

            // Expand All / Collapse All (B1: also collapses SceneCollapsed explicitly; search reveals while preserving SceneCollapsed; keyboard nav skips collapsed scene)
            levelWs.SetAllHierarchyExpanded(false);
            DrawLevelHierarchyFrame();
            if (levelWs.LastVisibleHierarchyRowCount != 0 ||
                !levelWs.IsSceneCollapsed(0) ||
                levelWs.IsHierarchyAllExpandedForTest ||
                !levelWs.IsObjectCollapsed(0, 0) ||
                !levelWs.IsObjectCollapsed(0, 5))
            {
                throw new InvalidOperationException("LevelWorkspace.SetAllHierarchyExpanded(false) did not collapse scene, sections, and all parent objects.");
            }

            // B1: Search while scene itself is collapsed must reveal RootEnv -> SubRoom -> SubProps -> Torch without clobbering SceneCollapsed!
            levelWs.SetHierarchySearchForTest("Torch");
            DrawLevelHierarchyFrame();
            if (levelWs.LastVisibleHierarchyRowCount != 4)
            {
                throw new InvalidOperationException($"Search 'Torch' with SceneCollapsed expected 4 rows, got {levelWs.LastVisibleHierarchyRowCount}.");
            }

            levelWs.SetHierarchySearchForTest(string.Empty);
            if (!levelWs.IsSceneCollapsed(0) || !levelWs.IsObjectCollapsed(0, 0))
            {
                throw new InvalidOperationException("Search while SceneCollapsed overwrote SceneCollapsed or object collapsed state.");
            }

            // B1 + B3: Keyboard Down when scene is collapsed must skip collapsed scene (0 visible rows -> returns false)
            if (levelWs.HandleHierarchyKeyboardStep(up: false, down: true, left: false, right: false))
            {
                throw new InvalidOperationException("HandleHierarchyKeyboardStep stepped into rows of a collapsed scene.");
            }

            // B1: RevealInHierarchy uncollapses SceneCollapsed + ObjectsSectionCollapsed + strict ancestors
            levelWs.RevealInHierarchy(0, LevelSelectionKind.Object, 3); // Torch
            if (levelWs.IsSceneCollapsed(0) ||
                levelWs.IsSectionCollapsed(0, LevelSelectionKind.Object) ||
                levelWs.IsObjectCollapsed(0, 0) ||
                levelWs.IsObjectCollapsed(0, 1) ||
                levelWs.IsObjectCollapsed(0, 2) ||
                !levelWs.IsHierarchyAllExpandedForTest)
            {
                throw new InvalidOperationException("RevealInHierarchy failed to uncollapse scene, Objects section, and strict ancestors.");
            }

            // B6: DuplicateSelected on Collider & Marker reveals collapsed scene/section
            levelWs.SetAllHierarchyExpanded(false);
            levelWs.Select(0, LevelSelectionKind.Collider, 0);
            levelWs.DuplicateSelected(console);
            if (levelWs.IsSceneCollapsed(0) || levelWs.IsSectionCollapsed(0, LevelSelectionKind.Collider) || !levelWs.IsHierarchyAllExpandedForTest)
            {
                throw new InvalidOperationException("DuplicateSelected(Collider) did not uncollapse scene and Colliders section.");
            }

            levelWs.SetAllHierarchyExpanded(false);
            levelWs.Select(0, LevelSelectionKind.Marker, 0);
            levelWs.DuplicateSelected(console);
            if (levelWs.IsSceneCollapsed(0) || levelWs.IsSectionCollapsed(0, LevelSelectionKind.Marker) || !levelWs.IsHierarchyAllExpandedForTest)
            {
                throw new InvalidOperationException("DuplicateSelected(Marker) did not uncollapse scene and Markers section.");
            }

            // Clean up duplicated collider & marker so counts return to 10
            levelWs.Select(0, LevelSelectionKind.Collider, 1);
            levelWs.DeleteSelected(console);
            levelWs.Select(0, LevelSelectionKind.Marker, 1);
            levelWs.DeleteSelected(console);

            levelWs.SetAllHierarchyExpanded(true);
            DrawLevelHierarchyFrame();
            if (levelWs.LastVisibleHierarchyRowCount != 10 || levelWs.GetCollapsedObjectCountForTest(0) != 0)
            {
                throw new InvalidOperationException("LevelWorkspace.SetAllHierarchyExpanded(true) did not expand all sections and parent objects.");
            }

            // B3: Immediate keyboard Down right after collapsing SubRoom(1) WITHOUT an intervening DrawLevelHierarchyFrame MUST skip hidden SubProps(2)/Torch(3)!
            levelWs.Select(0, LevelSelectionKind.Object, 1);
            levelWs.SetObjectCollapsed(0, 1, true);
            if (!levelWs.HandleHierarchyKeyboardStep(up: false, down: true, left: false, right: false) ||
                levelWs.SelectionIndex != 4)
            {
                throw new InvalidOperationException($"B3: Down arrow right after SetObjectCollapsed without redraw landed on {levelWs.SelectionIndex} instead of Floor (4).");
            }

            levelWs.SetObjectCollapsed(0, 1, false);

            // Reparenting under collapsed parent auto-expands target parent, and losing last child prunes old parent!
            levelWs.SetObjectCollapsed(0, 5, true); // Collapse RootLighting (parent of KeyLight=6)
            levelWs.SetObjectCollapsed(0, 2, true); // Collapse SubProps (parent of Torch=3)
            if (!levelWs.ReparentObject(0, 6, 2))
            {
                throw new InvalidOperationException("LevelWorkspace.ReparentObject(KeyLight -> SubProps) failed.");
            }

            if (levelWs.IsObjectCollapsed(0, 2) || levelWs.IsObjectCollapsed(0, 5))
            {
                throw new InvalidOperationException("ReparentObject did not expand target parent SubProps and prune now-childless RootLighting.");
            }

            // TryGroupSelectedUnderEmpty remaps collapsed indices cleanly (collapse SubProps=2, then group SubRoom=1 -> SubProps shifts from 2 to 3)
            levelWs.SetObjectCollapsed(0, 2, true);
            levelWs.Select(0, LevelSelectionKind.Object, 1);
            if (!levelWs.TryGroupSelectedUnderEmpty(console, "GroupedSub"))
            {
                throw new InvalidOperationException("LevelWorkspace.TryGroupSelectedUnderEmpty failed.");
            }

            if (levelWs.IsObjectCollapsed(0, 2) || !levelWs.IsObjectCollapsed(0, 3))
            {
                throw new InvalidOperationException("TryGroupSelectedUnderEmpty did not remap collapsed index from 2 to 3.");
            }

            // B2: Undo/Redo after TryGroupSelectedUnderEmpty must keep SubProps collapsed at its restored index (2 -> undo -> 2, redo -> 3) instead of collapsing wrong object!
            if (!levelWs.TryUndoScene(0) || !levelWs.IsObjectCollapsed(0, 2) || levelWs.IsObjectCollapsed(0, 3))
            {
                throw new InvalidOperationException("B2: LevelWorkspace.TryUndoScene after grouping collapsed the wrong object index.");
            }

            if (!levelWs.TryRedoScene(0) || levelWs.IsObjectCollapsed(0, 2) || !levelWs.IsObjectCollapsed(0, 3))
            {
                throw new InvalidOperationException("B2: LevelWorkspace.TryRedoScene after grouping did not restore SubProps collapsed at index 3.");
            }

            // MoveObjectToScene preserves collapsed state in destination scene and reveals collapsed destination scene (B1, B6)
            int scene1Idx = levelWs.AddNewAdditiveScene("sub_hier_move");
            levelWs.SetSceneCollapsed(scene1Idx, true);
            levelWs.SetSectionCollapsed(scene1Idx, LevelSelectionKind.Object, true);
            if (!levelWs.MoveObjectToScene(0, 1, scene1Idx, console))
            {
                throw new InvalidOperationException("MoveObjectToScene failed for grouped subtree.");
            }

            // In scene 1, GroupedSub(0) -> SubRoom(1) -> SubProps(2) (SubProps was collapsed!)
            if (levelWs.IsSceneCollapsed(scene1Idx) ||
                levelWs.IsSectionCollapsed(scene1Idx, LevelSelectionKind.Object) ||
                !levelWs.IsObjectCollapsed(scene1Idx, 2) ||
                levelWs.GetCollapsedObjectCountForTest(0) != 0)
            {
                throw new InvalidOperationException("MoveObjectToScene failed to reveal destination scene or transfer collapsed parent state.");
            }

            // B6: Deleting a collapsed parent (GroupedSub=0) promotes child SubRoom(1->0) and preserves nested collapsed SubProps(2->1), and Undo restores SubProps at 2!
            levelWs.SetObjectCollapsed(scene1Idx, 0, true);
            levelWs.Select(scene1Idx, LevelSelectionKind.Object, 0);
            levelWs.DeleteSelected(console);
            if (levelWs.IsObjectCollapsed(scene1Idx, 0) || !levelWs.IsObjectCollapsed(scene1Idx, 1))
            {
                throw new InvalidOperationException("Deleting collapsed parent did not preserve promoted child SubProps collapsed state at remapped index 1.");
            }

            if (!levelWs.TryUndoScene(scene1Idx) || !levelWs.IsObjectCollapsed(scene1Idx, 2) || levelWs.IsObjectCollapsed(scene1Idx, 1))
            {
                throw new InvalidOperationException("B2: LevelWorkspace.TryUndoScene after deleting parent collapsed the wrong index.");
            }

            // Delete child before collapsed parent remaps index cleanly; deleting last child prunes parent
            levelWs.SetObjectCollapsed(scene1Idx, 2, true);
            // Delete Torch (3) and KeyLight (4) -> SubProps (2) loses all children and gets pruned
            levelWs.Select(scene1Idx, LevelSelectionKind.Object, 4);
            levelWs.DeleteSelected(console);
            if (!levelWs.IsObjectCollapsed(scene1Idx, 2))
            {
                throw new InvalidOperationException("Deleting one of two children unexpectedly uncollapsed SubProps.");
            }

            levelWs.Select(scene1Idx, LevelSelectionKind.Object, 3);
            levelWs.DeleteSelected(console);
            if (levelWs.IsObjectCollapsed(scene1Idx, 2))
            {
                throw new InvalidOperationException("Deleting last child did not prune newly childless SubProps from collapsed set.");
            }

            // Undo restores child cleanly without stale crashes
            if (!levelWs.TryUndoScene(scene1Idx))
            {
                throw new InvalidOperationException("LevelWorkspace.TryUndoScene failed.");
            }

            // B6: ResetToSingleNewScene after SetAllHierarchyExpanded(false) must restore _hierarchyAllExpanded == true
            levelWs.SetAllHierarchyExpanded(false);
            if (levelWs.IsHierarchyAllExpandedForTest)
            {
                throw new InvalidOperationException("Expected _hierarchyAllExpanded == false after SetAllHierarchyExpanded(false).");
            }

            // Regression: collapsing a parent object and hovering/scrolling across Objects, Colliders, and Markers
            // with overlapping 0-based indices MUST NOT trigger Dear ImGui's duplicate-ID conflict error (##Tooltip_Error)!
            levelWs.ResetToSingleNewScene(withStarterContent: false);
            LevelDocument idDoc = levelWs.Scenes[0].Doc;
            idDoc.Objects.Add(MakeObj("Environment", -1));
            for (int c = 0; c < 5; c++)
            {
                idDoc.Objects.Add(MakeObj($"env_{c}", 0, LevelObjectKind.GltfModel));
            }

            idDoc.Objects.Add(MakeObj("Props", -1)); // index 6 — matches Colliders[6] and Markers[6]!
            for (int c = 0; c < 4; c++)
            {
                idDoc.Objects.Add(MakeObj($"prop_{c}", 6, LevelObjectKind.GltfModel));
            }

            for (int c = 0; c < 8; c++)
            {
                idDoc.Colliders.Add(new LevelColliderData { Id = StringId.Hash($"col_{c}"), Name = FixedString64.From($"col_{c}"), Kind = LevelColliderKind.Box3D });
                idDoc.Markers.Add(new LevelMarkerData { Id = StringId.Hash($"mk_{c}"), Name = FixedString64.From($"mk_{c}"), Kind = StringId.Hash("Spawn"), KindText = FixedString64.From("Spawn") });
            }

            idDoc.CommitUndo();
            levelWs.SetObjectCollapsed(0, 6, true); // Collapse Props (index 6)
            for (float scanY = 110f; scanY <= 580f; scanY += 16f)
            {
                io.AddMousePosEvent(130f, scanY);
                if (MathF.Abs(scanY - 254f) < 1f)
                {
                    io.AddMouseWheelEvent(0f, -1f);
                }

                DrawLevelHierarchyFrame();
                DrawLevelHierarchyFrame();
                if (hierCtx.Handle->HoveredIdPreviousFrameItemCount > 1)
                {
                    throw new InvalidOperationException(
                        $"LevelHierarchy ImGui ID conflict detected at y={scanY} (HoveredId=0x{hierCtx.Handle->HoveredIdPreviousFrame:X8}, ItemCount={hierCtx.Handle->HoveredIdPreviousFrameItemCount}).");
                }
            }

            io.AddMousePosEvent(-1000f, -1000f);
            DrawLevelHierarchyFrame();
            ImGuiWindowPtr errTooltipWin = ImGuiP.FindWindowByName("##Tooltip_Error");
            if (errTooltipWin.Handle != null && errTooltipWin.Active)
            {
                throw new InvalidOperationException("LevelHierarchy triggered Dear ImGui ##Tooltip_Error on collapsed parent hover/scroll.");
            }

            // Save & ReloadSceneAt resets collapse state cleanly
            levelWs.ResetToSingleNewScene(withStarterContent: false);
            LevelDocument reloadDoc = levelWs.Scenes[0].Doc;
            reloadDoc.Objects.Add(MakeObj("ReloadRoot", -1));
            reloadDoc.Objects.Add(MakeObj("ReloadChild", 0, LevelObjectKind.GltfModel));
            reloadDoc.CommitUndo();
            string saveLvPath = Path.Combine(tempRoot, "hier_reload_test.blevel.json");
            if (!reloadDoc.SaveAs(saveLvPath, out string saveLvErr))
            {
                throw new InvalidOperationException($"Failed to save test level: {saveLvErr}");
            }

            levelWs.SetObjectCollapsed(0, 0, true);
            if (!levelWs.ReloadSceneAt(0, out string reloadLvErr) ||
                levelWs.GetCollapsedObjectCountForTest(0) != 0 ||
                levelWs.IsSceneCollapsed(0))
            {
                throw new InvalidOperationException($"ReloadSceneAt failed to clear stale collapse state: {reloadLvErr}");
            }

            levelWs.SetAllHierarchyExpanded(false);
            levelWs.ResetToSingleNewScene(withStarterContent: false);
            if (!levelWs.IsHierarchyAllExpandedForTest)
            {
                throw new InvalidOperationException("B6: ResetToSingleNewScene did not resync _hierarchyAllExpanded to true.");
            }

            // =========================================================================
            // B. UI Widgets multi-level parent collapse/expand (4 nesting levels)
            // =========================================================================
            uiWs.Initialize(ref world, ref alloc, stageAssets, tempRoot);
            uiWs.Doc.Nodes.Clear();

            UiLayoutNodeData MakeUi(string id, string name, int parentIndex, UiNodeKind kind)
            {
                UiLayoutNodeData n = new()
                {
                    ParentIndex = parentIndex,
                    Kind = kind,
                    Visible = 1,
                    IdText = FixedString64.From(id),
                    Name = FixedString64.From(name),
                    Style = UiStyle.DefaultContainer(),
                };
                n.Id = n.IdText.ToStringId();
                return n;
            }

            // 0: RootDock -> 1: SkillsRow -> 2: SkillCard0 -> 3: SkillIcon0 (leaf)
            //                                              -> 4: SkillCd0 (leaf)
            //                             -> 5: SkillCard1 -> 6: SkillIcon1 (leaf)
            //             -> 7: HpRow -> 8: HpBar (leaf)
            // 9: HintBanner (root leaf)
            uiWs.Doc.Nodes.Add(MakeUi("root_dock", "RootDock", -1, UiNodeKind.Container));
            uiWs.Doc.Nodes.Add(MakeUi("skills_row", "SkillsRow", 0, UiNodeKind.Container));
            uiWs.Doc.Nodes.Add(MakeUi("skill_card_0", "SkillCard0", 1, UiNodeKind.Container));
            uiWs.Doc.Nodes.Add(MakeUi("skill_icon_0", "SkillIcon0", 2, UiNodeKind.Image));
            uiWs.Doc.Nodes.Add(MakeUi("skill_cd_0", "SkillCd0", 2, UiNodeKind.Label));
            uiWs.Doc.Nodes.Add(MakeUi("skill_card_1", "SkillCard1", 1, UiNodeKind.Container));
            uiWs.Doc.Nodes.Add(MakeUi("skill_icon_1", "SkillIcon1", 5, UiNodeKind.Image));
            uiWs.Doc.Nodes.Add(MakeUi("hp_row", "HpRow", 0, UiNodeKind.Container));
            uiWs.Doc.Nodes.Add(MakeUi("hp_bar", "HpBar", 7, UiNodeKind.ProgressBar));
            uiWs.Doc.Nodes.Add(MakeUi("hint_banner", "HintBanner", -1, UiNodeKind.Label));
            uiWs.Doc.CommitUndo();

            // Leaf widget cannot be collapsed
            if (uiWs.SetNodeCollapsed(9, true) || uiWs.IsNodeCollapsed(9))
            {
                throw new InvalidOperationException("UiWorkspace allowed collapsing a leaf widget.");
            }

            DrawUiHierarchyFrame();
            int uiRowsExpanded = uiWs.LastVisibleHierarchyRowCount;
            float uiHeightExpanded = uiWs.LastHierarchyContentHeight;
            if (uiRowsExpanded != 10 || uiHeightExpanded <= 0f)
            {
                throw new InvalidOperationException($"UI Hierarchy expanded expected 10 rows, got {uiRowsExpanded} (h={uiHeightExpanded}).");
            }

            // Collapse grandchild parent SkillCard0 (2) -> hides SkillIcon0 (3), SkillCd0 (4) -> 8 rows, smaller height
            if (!uiWs.SetNodeCollapsed(2, true))
            {
                throw new InvalidOperationException("UiWorkspace failed to collapse nested parent SkillCard0.");
            }

            DrawUiHierarchyFrame();
            int uiRowsCardCollapsed = uiWs.LastVisibleHierarchyRowCount;
            float uiHeightCardCollapsed = uiWs.LastHierarchyContentHeight;
            if (uiRowsCardCollapsed != 8 || !(uiHeightCardCollapsed < uiHeightExpanded))
            {
                throw new InvalidOperationException($"UI collapsing SkillCard0 expected 8 rows & smaller height (rows={uiRowsCardCollapsed}, h={uiHeightCardCollapsed} vs {uiHeightExpanded}).");
            }

            // Collapse parent SkillsRow (1) -> hides SkillCard0, SkillIcon0, SkillCd0, SkillCard1, SkillIcon1 -> 5 rows, even smaller height
            if (!uiWs.SetNodeCollapsed(1, true))
            {
                throw new InvalidOperationException("UiWorkspace failed to collapse child-parent SkillsRow.");
            }

            DrawUiHierarchyFrame();
            int uiRowsRowCollapsed = uiWs.LastVisibleHierarchyRowCount;
            float uiHeightRowCollapsed = uiWs.LastHierarchyContentHeight;
            if (uiRowsRowCollapsed != 5 || !(uiHeightRowCollapsed < uiHeightCardCollapsed))
            {
                throw new InvalidOperationException($"UI collapsing SkillsRow expected 5 rows & smaller height (rows={uiRowsRowCollapsed}, h={uiHeightRowCollapsed} vs {uiHeightCardCollapsed}).");
            }

            // Collapse RootDock (0) -> 2 visible rows (RootDock + HintBanner)
            uiWs.SetNodeCollapsed(0, true);
            DrawUiHierarchyFrame();
            if (uiWs.LastVisibleHierarchyRowCount != 2 || !(uiWs.LastHierarchyContentHeight < uiHeightRowCollapsed))
            {
                throw new InvalidOperationException($"UI collapsing RootDock expected 2 rows, got {uiWs.LastVisibleHierarchyRowCount}.");
            }

            // Search while deeply collapsed: "SkillCd0" must reveal RootDock -> SkillsRow -> SkillCard0 -> SkillCd0 (4 rows) and preserve collapsed flags!
            uiWs.SetHierarchySearchForTest("SkillCd0");
            DrawUiHierarchyFrame();
            if (uiWs.LastVisibleHierarchyRowCount != 4)
            {
                throw new InvalidOperationException($"UI search 'SkillCd0' while collapsed expected 4 rows, got {uiWs.LastVisibleHierarchyRowCount}.");
            }

            uiWs.SetHierarchySearchForTest(string.Empty);
            if (!uiWs.IsNodeCollapsed(0) || !uiWs.IsNodeCollapsed(1) || !uiWs.IsNodeCollapsed(2))
            {
                throw new InvalidOperationException("UI search filter clobbered saved collapsed states.");
            }

            // Expand RootDock (0) -> SkillsRow (1) stays collapsed (5 rows)
            uiWs.SetNodeCollapsed(0, false);
            DrawUiHierarchyFrame();
            if (uiWs.LastVisibleHierarchyRowCount != 5)
            {
                throw new InvalidOperationException($"UI re-expanding RootDock expected 5 rows, got {uiWs.LastVisibleHierarchyRowCount}.");
            }

            // Keyboard navigation (B3): immediate Down after Left collapse WITHOUT redraw skips all 5 hidden descendants!
            uiWs.SetNodeCollapsed(1, false);
            DrawUiHierarchyFrame();
            uiWs.SelectNodeForTest(1);
            if (!uiWs.HandleHierarchyKeyboardStep(up: false, down: false, left: true, right: false) || !uiWs.IsNodeCollapsed(1))
            {
                throw new InvalidOperationException("UI Left arrow failed to collapse SkillsRow (1).");
            }

            if (!uiWs.HandleHierarchyKeyboardStep(up: false, down: true, left: false, right: false) || uiWs.SelectedNodeIndex != 7)
            {
                throw new InvalidOperationException($"B3: UI Down arrow immediately after Left collapse without redraw should select HpRow (7), got {uiWs.SelectedNodeIndex}.");
            }

            // MoveNodeSibling swaps collapsed state along with the moved parent (swap SkillsRow=1 and HpRow=7 -> SkillsRow becomes 7 and stays collapsed!)
            int movedSkillsIdx = uiWs.MoveNodeSibling(1, 1);
            uiWs.Doc.CommitUndo();
            if (movedSkillsIdx != 7 || !uiWs.IsNodeCollapsed(7) || uiWs.IsNodeCollapsed(1))
            {
                throw new InvalidOperationException($"UiWorkspace.MoveNodeSibling did not swap collapsed state with moved parent (newIdx={movedSkillsIdx}).");
            }

            // B2: Undo after MoveNodeSibling must restore SkillsRow(1) collapsed and keep HpRow(7) expanded (NOT collapse HpRow!)
            if (!uiWs.TryUndo() || !uiWs.IsNodeCollapsed(1) || uiWs.IsNodeCollapsed(7))
            {
                throw new InvalidOperationException("B2: UiWorkspace.TryUndo after MoveNodeSibling collapsed HpRow instead of restoring SkillsRow.");
            }

            // B2: Redo puts SkillsRow back at index 7 collapsed and HpRow at index 1 expanded
            if (!uiWs.TryRedo() || !uiWs.IsNodeCollapsed(7) || uiWs.IsNodeCollapsed(1))
            {
                throw new InvalidOperationException("B2: UiWorkspace.TryRedo after MoveNodeSibling did not restore SkillsRow collapsed at index 7.");
            }

            // DeleteSelected on HpRow (1, along with its HpBar child=8) removes 2 nodes and remaps surviving collapsed SkillsRow (7 -> 6) cleanly!
            uiWs.SelectNodeForTest(1);
            uiWs.DeleteSelected(console);
            int skillsIdxAfterDel = -1;
            for (int i = 0; i < uiWs.Doc.Nodes.Count; i++)
            {
                if (uiWs.Doc.Nodes[i].IdText.ToString() == "skills_row")
                {
                    skillsIdxAfterDel = i;
                    break;
                }
            }

            if (skillsIdxAfterDel != 6 || !uiWs.IsNodeCollapsed(skillsIdxAfterDel))
            {
                throw new InvalidOperationException($"UiWorkspace.DeleteSelected remapped SkillsRow to {skillsIdxAfterDel} without preserving its collapsed state.");
            }

            // B6: Deleting a sibling right after a collapsed parent must NOT land selection on a hidden descendant inside the collapsed parent!
            // Layout: Root(0) -> CollapsedGroup(1) -> HiddenChild(2), SiblingToDelete(3)
            uiWs.Doc.Nodes.Clear();
            uiWs.Doc.Nodes.Add(MakeUi("sel_root", "SelRoot", -1, UiNodeKind.Container));
            uiWs.Doc.Nodes.Add(MakeUi("sel_grp", "SelGrp", 0, UiNodeKind.Container));
            uiWs.Doc.Nodes.Add(MakeUi("sel_hidden", "SelHidden", 1, UiNodeKind.Label));
            uiWs.Doc.Nodes.Add(MakeUi("sel_del", "SelDel", 0, UiNodeKind.Label));
            uiWs.Doc.CommitUndo();
            uiWs.ResetHierarchyCollapseState();
            uiWs.SetNodeCollapsed(1, true);
            uiWs.SelectNodeForTest(3);
            uiWs.DeleteSelected(console);
            if (uiWs.SelectedNodeIndex != 1 || !uiWs.IsNodeCollapsed(1))
            {
                throw new InvalidOperationException($"B6: UiWorkspace.DeleteSelected landed selection on hidden descendant {uiWs.SelectedNodeIndex} instead of visible collapsed parent 1.");
            }

            // SetAllHierarchyExpanded(false) / (true)
            uiWs.Doc.NewDefault();
            uiWs.SetAllHierarchyExpanded(false);
            DrawUiHierarchyFrame();
            if (uiWs.LastVisibleHierarchyRowCount != 1)
            {
                throw new InvalidOperationException($"UiWorkspace.SetAllHierarchyExpanded(false) on default doc expected 1 root row, got {uiWs.LastVisibleHierarchyRowCount}.");
            }

            uiWs.SetAllHierarchyExpanded(true);
            DrawUiHierarchyFrame();
            if (uiWs.LastVisibleHierarchyRowCount != uiWs.Doc.Nodes.Count || uiWs.CollapsedNodeCountForTest != 0)
            {
                throw new InvalidOperationException("UiWorkspace.SetAllHierarchyExpanded(true) did not expand all nodes.");
            }

            // Doc.NewDefault() increments LoadRevision and automatically clears stale collapsed indices without explicit workspace reset
            uiWs.SetNodeCollapsed(0, true);
            if (uiWs.CollapsedNodeCountForTest == 0)
            {
                throw new InvalidOperationException("UiWorkspace failed to collapse root node before NewDefault test.");
            }

            uiWs.Doc.NewDefault();
            if (uiWs.CollapsedNodeCountForTest != 0)
            {
                throw new InvalidOperationException("UiWorkspace retained stale collapse state after Doc.NewDefault().");
            }

            // Representative verify preset collapses nested UI parents cleanly
            uiWs.CollapseRepresentativeHierarchyForVerify();
            DrawUiHierarchyFrame();
            if (uiWs.CollapsedNodeCountForTest == 0 || uiWs.LastVisibleHierarchyRowCount >= uiWs.Doc.Nodes.Count)
            {
                throw new InvalidOperationException("UiWorkspace.CollapseRepresentativeHierarchyForVerify did not collapse any parent nodes.");
            }

            // =========================================================================
            // C. B4 Cycle-breaking forest, >MaxDepth safety, and 0-GC steady-state check
            // =========================================================================
            var cycleTree = new HierarchyTreeIndex();

            // 2-node cycle: 0 -> 1 -> 0 must break into acyclic tree with 1 root and 2 reachable nodes
            cycleTree.BeginBuild(2);
            cycleTree.SetParent(0, 1);
            cycleTree.SetParent(1, 0);
            cycleTree.FinishBuild();
            int roots2 = (cycleTree.IsRoot(0) ? 1 : 0) + (cycleTree.IsRoot(1) ? 1 : 0);
            int rootIdx2 = cycleTree.IsRoot(0) ? 0 : 1;
            if (roots2 != 1 || cycleTree.GetDescendantCount(rootIdx2) != 1)
            {
                throw new InvalidOperationException($"B4: 2-node cycle did not break into reachable 2-node tree (roots={roots2}, desc={cycleTree.GetDescendantCount(rootIdx2)}).");
            }

            // 3-node cycle with child: 0 -> 1 -> 2 -> 0, plus child 3 -> 1 must keep all 4 nodes reachable
            cycleTree.BeginBuild(4);
            cycleTree.SetParent(0, 1);
            cycleTree.SetParent(1, 2);
            cycleTree.SetParent(2, 0);
            cycleTree.SetParent(3, 1);
            cycleTree.FinishBuild();
            int roots3 = 0;
            int totalReachable3 = 0;
            for (int i = 0; i < 4; i++)
            {
                if (cycleTree.IsRoot(i))
                {
                    roots3++;
                    totalReachable3 += 1 + cycleTree.GetDescendantCount(i);
                }
            }

            if (roots3 != 1 || totalReachable3 != 4)
            {
                throw new InvalidOperationException($"B4: 3-node cycle + child dropped nodes (roots={roots3}, reachable={totalReachable3}).");
            }

            // >MaxDepth chain (depth 0 .. MaxDepth + 2): node at MaxDepth must report HasChildren == false and 0 descendants (no dead chevrons!)
            int chainLen = HierarchyTreeIndex.MaxDepth + 3;
            cycleTree.BeginBuild(chainLen);
            cycleTree.SetParent(0, -1);
            for (int i = 1; i < chainLen; i++)
            {
                cycleTree.SetParent(i, i - 1);
            }

            cycleTree.FinishBuild();
            if (!cycleTree.HasChildren(HierarchyTreeIndex.MaxDepth - 1) ||
                cycleTree.GetDescendantCount(HierarchyTreeIndex.MaxDepth - 1) != 1 ||
                cycleTree.HasChildren(HierarchyTreeIndex.MaxDepth) ||
                cycleTree.GetDescendantCount(HierarchyTreeIndex.MaxDepth) != 0 ||
                cycleTree.GetDescendantCount(0) != HierarchyTreeIndex.MaxDepth)
            {
                throw new InvalidOperationException($"B4: >MaxDepth chain misreported children/descendants (atMaxHasChildren={cycleTree.HasChildren(HierarchyTreeIndex.MaxDepth)}, rootDesc={cycleTree.GetDescendantCount(0)}).");
            }

            // 0-GC steady-state check on HierarchyTreeIndex + HierarchyCollapseSystem.Prune + ExpandAncestors
            var gcCollapsed = new HashSet<int>(8) { 0, 1 };
            var gcScratch = new List<int>(8);
            void RunSteadyStateTreeStep()
            {
                cycleTree.BeginBuild(8);
                cycleTree.SetParent(0, -1);
                cycleTree.SetParent(1, 0);
                cycleTree.SetParent(2, 1);
                cycleTree.SetParent(3, 2);
                cycleTree.SetParent(4, 0);
                cycleTree.SetParent(5, -1);
                cycleTree.SetParent(6, 5);
                cycleTree.SetParent(7, -1);
                cycleTree.FinishBuild();
                HierarchyCollapseSystem.Prune(gcCollapsed, cycleTree, gcScratch);
                HierarchyCollapseSystem.ExpandAncestors(gcCollapsed, cycleTree, 3, includeSelf: false);
                gcCollapsed.Add(0);
                gcCollapsed.Add(1);
            }

            RunSteadyStateTreeStep(); // warm-up
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 64; iter++)
            {
                RunSteadyStateTreeStep();
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            if (gcAfter != gcBefore)
            {
                throw new InvalidOperationException($"Steady-state HierarchyTreeIndex + CollapseSystem allocated {gcAfter - gcBefore} bytes (expected 0).");
            }

            Console.WriteLine("[BringEditor --headless] Hierarchy parent collapse/expand self-test PASSED (Level + UI multi-level trees, content height reduction, search reveal, mutations/undo/reload, cycles/MaxDepth, keyboard nav, 0 GC, 0 leaks).");
        }
        finally
        {
            uiWs.Dispose();
            levelWs.Dispose(ref world, ref alloc);
            stageAssets.Dispose(ref world);
            alloc.Dispose();
            ImGui.SetCurrentContext(hierCtx);
            ImGui.DestroyContext(hierCtx);
            ImGui.SetCurrentContext(prevCtx);
            EditorTheme.ResetFontRefs();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunHierarchyParentCollapseSelfTests leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static void RunHierarchicalVisibilitySelfTests(string tempRoot)
    {
        long liveBefore = NativeMemoryTracker.LiveBytes;
        EngineAllocators alloc = EngineAllocators.Create(
            persistentBytes: 8 * 1024 * 1024,
            frameBytes: 1 * 1024 * 1024,
            scratchBytes: 4 * 1024 * 1024,
            dynamicBytes: 1 * 1024 * 1024);
        EngineWorld world = default;
        var stageAssets = new PreviewStageAssets();
        var levelWs = new LevelWorkspace();
        var uiWs = new UiWorkspace();
        var console = new EditorConsoleLog();

        ImGuiContextPtr prevCtx = ImGui.GetCurrentContext();
        ImGuiContextPtr visCtx = ImGui.CreateContext();
        ImGui.SetCurrentContext(visCtx);
        ImGuiSdl3Input.ConfigureContext();
        ImGuiIOPtr io = ImGui.GetIO();
        io.IniFilename = null;
        EditorPreferencesData defaultPrefs = EditorPreferencesData.CreateDefault();
        EditorTheme.Apply(in defaultPrefs, displayDpiScale: 1.0f, isPlayModeActive: false);

        void DrawLevelPanelsFrame()
        {
            io.DisplaySize = new Vector2(1280f, 720f);
            io.DeltaTime = 1f / 60f;
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(new Vector2(20f, 20f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(280f, 520f), ImGuiCond.Always);
            _ = levelWs.DrawHierarchyPanel(console);
            ImGui.SetNextWindowPos(new Vector2(320f, 20f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(320f, 520f), ImGuiCond.Always);
            _ = levelWs.DrawInspectorPanel(ref world, console);
            ImGui.Render();
        }

        void DrawUiPanelsFrame()
        {
            io.DisplaySize = new Vector2(1280f, 720f);
            io.DeltaTime = 1f / 60f;
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(new Vector2(20f, 20f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(280f, 520f), ImGuiCond.Always);
            uiWs.DrawHierarchyPanel(console);
            ImGui.SetNextWindowPos(new Vector2(320f, 20f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(320f, 520f), ImGuiCond.Always);
            uiWs.DrawInspectorPanel(in world);
            ImGui.Render();
        }

        int CountVisibleMeshesForParentOrSelf(in EngineWorld w, EntityId rootEnt)
        {
            int visCount = 0;
            for (int m = 0; m < w.RenderComponents.MeshRendererCount; m++)
            {
                ref readonly MeshRendererData mr = ref w.RenderComponents.MeshRenderers[m];
                if (mr.Visible == 0)
                {
                    continue;
                }

                EntityId cur = mr.Entity;
                int guard = 16;
                while (cur.IsValid && guard-- > 0)
                {
                    if (cur == rootEnt)
                    {
                        visCount++;
                        break;
                    }

                    int td = TransformSystem.GetDenseIndex(in w.Transforms, cur);
                    cur = td >= 0 ? w.Transforms.Parent[td] : EntityId.Invalid;
                }
            }

            return visCount;
        }

        try
        {
            world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 512, maxParticles: 1024);
            stageAssets.Initialize(ref world, ref alloc);

            // =========================================================================
            // A. LevelWorkspace hierarchical effective visibility (multi-level + all kinds + picking + lights + undo)
            // =========================================================================
            levelWs.Initialize(ref world, ref alloc, stageAssets, tempRoot);
            levelWs.SetActive(ref world, true);
            levelWs.ResetToSingleNewScene(withStarterContent: false);
            LevelDocument lvDoc = levelWs.Scenes[0].Doc;

            LevelObjectData MakeObj(string name, int parentIndex, LevelObjectKind kind, Vec3 pos, byte visible = 1)
            {
                LevelObjectData o = LevelObjectData.Default;
                o.Id = StringId.Hash(name);
                o.Name = FixedString64.From(name);
                o.ParentIndex = parentIndex;
                o.Kind = kind;
                o.Position = pos;
                o.Visible = visible;
                if (kind == LevelObjectKind.PointLight)
                {
                    o.LightRadius = 10f;
                    o.LightIntensity = 2.5f;
                    o.Color = new ColorF(1f, 0.5f, 0.2f, 1f);
                }
                else if (kind == LevelObjectKind.Text)
                {
                    o.TextContent = FixedString256.From("ChildText");
                }

                return o;
            }

            // [0] GroupRoot -> [1] SubGroup -> [2..9] diverse children ([9] locally hidden)
            // [10] IndependentMesh (root sibling, must remain unaffected)
            lvDoc.Objects.Add(MakeObj("GroupRoot", -1, LevelObjectKind.Empty, Vec3.Zero));
            lvDoc.Objects.Add(MakeObj("SubGroup", 0, LevelObjectKind.Empty, Vec3.Zero));
            lvDoc.Objects.Add(MakeObj("ChildMesh", 1, LevelObjectKind.GltfModel, new Vec3(14f, 0f, 0f)));
            lvDoc.Objects.Add(MakeObj("ChildSprite", 1, LevelObjectKind.Sprite, new Vec3(2f, 0f, 0f)));
            lvDoc.Objects.Add(MakeObj("ChildLight", 1, LevelObjectKind.PointLight, new Vec3(0f, 3f, 0f)));
            lvDoc.Objects.Add(MakeObj("ChildVfx", 1, LevelObjectKind.ParticleEmitter, new Vec3(4f, 0f, 0f)));
            lvDoc.Objects.Add(MakeObj("ChildText", 1, LevelObjectKind.Text, new Vec3(6f, 0f, 0f)));
            lvDoc.Objects.Add(MakeObj("ChildTilemap", 1, LevelObjectKind.Tilemap, new Vec3(8f, 0f, 0f)));
            lvDoc.Objects.Add(MakeObj("ChildRigFallback", 1, LevelObjectKind.Rig2D, new Vec3(10f, 0f, 0f)));
            lvDoc.Objects.Add(MakeObj("LocalHiddenSibling", 1, LevelObjectKind.GltfModel, new Vec3(12f, 0f, 0f), visible: 0));
            lvDoc.Objects.Add(MakeObj("IndependentMesh", -1, LevelObjectKind.GltfModel, new Vec3(-6f, 0f, 0f)));
            lvDoc.CommitUndo();
            levelWs.MarkSceneDirty();
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempRoot);

            for (int i = 0; i <= 8; i++)
            {
                if (!levelWs.IsObjectEffectivelyVisible(0, i))
                {
                    throw new InvalidOperationException($"Expected initial object[{i}] effectively visible.");
                }
            }

            if (levelWs.IsObjectEffectivelyVisible(0, 9) || !levelWs.IsObjectEffectivelyVisible(0, 10))
            {
                throw new InvalidOperationException("Initial local-hidden sibling / independent mesh effective visibility mismatch.");
            }

            levelWs.GetActiveLightingAndPostFx(out SceneLighting initialLight, out _);
            if (initialLight.PointLightColor0.W <= 0f)
            {
                throw new InvalidOperationException("Expected visible child PointLight to populate SceneLighting.PointLightColor0.");
            }

            if (!levelWs.PickByRay(in world, new Vec3(14f, 0f, 5f), new Vec3(0f, 0f, -1f)) ||
                levelWs.SelectionKind != LevelSelectionKind.Object ||
                levelWs.SelectionIndex != 2)
            {
                throw new InvalidOperationException("Expected initial ray to pick visible ChildMesh (index 2).");
            }

            // 1. Hide GroupRoot (index 0): all descendants [1..9] become effectively hidden while [10] stays visible
            if (!levelWs.SetObjectVisible(0, 0, false))
            {
                throw new InvalidOperationException("SetObjectVisible(0, 0, false) failed.");
            }

            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempRoot);

            for (int i = 0; i <= 9; i++)
            {
                if (levelWs.IsObjectEffectivelyVisible(0, i))
                {
                    throw new InvalidOperationException($"Hiding GroupRoot must hide descendant[{i}] effectively.");
                }
            }

            if (!levelWs.IsObjectEffectivelyVisible(0, 10))
            {
                throw new InvalidOperationException("Hiding GroupRoot must not hide IndependentMesh[10].");
            }

            // Verify non-destructive local flags preserved
            if (lvDoc.Objects[1].Visible != 1 || lvDoc.Objects[2].Visible != 1 || lvDoc.Objects[9].Visible != 0)
            {
                throw new InvalidOperationException("Hiding parent must preserve each child's local Visible flag.");
            }

            // Verify EngineWorld spawned components for children are all hidden while IndependentMesh[10] stays visible
            LevelSceneSlot slot0 = levelWs.Scenes[0];
            if (CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[2]) != 0 ||
                CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[4]) != 0 ||
                CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[7]) != 0 ||
                CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[8]) != 0 ||
                CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[9]) != 0 ||
                CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[10]) == 0)
            {
                throw new InvalidOperationException("EngineWorld MeshRenderer effective visibility mismatch after hiding GroupRoot.");
            }

            for (int sp = 0; sp < world.RenderComponents.SpriteCount; sp++)
            {
                if (world.RenderComponents.Sprites[sp].Entity == slot0.ObjectEntities[3] &&
                    world.RenderComponents.Sprites[sp].Visible != 0)
                {
                    throw new InvalidOperationException("Hidden parent's ChildSprite remained Visible != 0.");
                }
            }

            for (int t = 0; t < world.RenderComponents.TextCount; t++)
            {
                if (world.RenderComponents.Texts[t].Entity == slot0.ObjectEntities[6] &&
                    world.RenderComponents.Texts[t].Visible != 0)
                {
                    throw new InvalidOperationException("Hidden parent's ChildText remained Visible != 0.");
                }
            }

            for (int em = 0; em < world.Particles.EmitterCapacity; em++)
            {
                if (world.Particles.EmitterAlive[em] != 0 &&
                    world.Particles.Emitters[em].FollowEntity == slot0.ObjectEntities[5] &&
                    world.Particles.Emitters[em].Enabled != 0)
                {
                    throw new InvalidOperationException("Hidden parent's ChildVfx emitter remained Enabled != 0.");
                }
            }

            levelWs.GetActiveLightingAndPostFx(out SceneLighting hiddenLight, out _);
            if (hiddenLight.PointLightColor0.W > 0f)
            {
                throw new InvalidOperationException("Hiding GroupRoot did not extinguish child PointLight in SceneLighting.");
            }

            // Picking must skip hidden ChildMesh[2] while still picking visible IndependentMesh[10]
            if (levelWs.PickByRay(in world, new Vec3(14f, 0f, 5f), new Vec3(0f, 0f, -1f)))
            {
                throw new InvalidOperationException("PickByRay hit ChildMesh even though its ancestor GroupRoot is hidden.");
            }

            if (!levelWs.PickByRay(in world, new Vec3(-6f, 0f, 5f), new Vec3(0f, 0f, -1f)) ||
                levelWs.SelectionIndex != 10)
            {
                throw new InvalidOperationException("PickByRay failed to pick visible IndependentMesh[10] while GroupRoot was hidden.");
            }

            // Exercise Level Hierarchy + Inspector UI rendering with hidden parent & selected child
            levelWs.Select(LevelSelectionKind.Object, 2);
            DrawLevelPanelsFrame();

            // 2. Show GroupRoot while collapsed -> restores [0..8] while preserving LocalHiddenSibling[9]
            levelWs.SetObjectCollapsed(0, 0, true);
            if (!levelWs.SetObjectVisible(0, 0, true))
            {
                throw new InvalidOperationException("SetObjectVisible(0, 0, true) failed.");
            }

            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempRoot);
            if (!levelWs.IsObjectEffectivelyVisible(0, 2) ||
                !levelWs.IsObjectEffectivelyVisible(0, 4) ||
                levelWs.IsObjectEffectivelyVisible(0, 9))
            {
                throw new InvalidOperationException("Re-showing GroupRoot must restore visible descendants and preserve LocalHiddenSibling[9].");
            }

            if (CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[2]) == 0 ||
                CountVisibleMeshesForParentOrSelf(in world, slot0.ObjectEntities[9]) != 0)
            {
                throw new InvalidOperationException("Re-showing GroupRoot did not restore ChildMesh / keep LocalHiddenSibling hidden.");
            }

            levelWs.GetActiveLightingAndPostFx(out SceneLighting restoredLight, out _);
            if (restoredLight.PointLightColor0.W <= 0f)
            {
                throw new InvalidOperationException("Re-showing GroupRoot did not restore child PointLight.");
            }

            if (!levelWs.PickByRay(in world, new Vec3(14f, 0f, 5f), new Vec3(0f, 0f, -1f)) ||
                levelWs.SelectionIndex != 2)
            {
                throw new InvalidOperationException("Re-showing GroupRoot did not restore ray picking on ChildMesh[2].");
            }

            // 3. Hide collapsed SubGroup[1] -> children hidden even when collapsed; Undo/Redo round-trip
            levelWs.SetObjectCollapsed(0, 0, false);
            levelWs.SetObjectCollapsed(0, 1, true);
            levelWs.SetObjectVisible(0, 1, false);
            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempRoot);
            if (levelWs.IsObjectEffectivelyVisible(0, 2) || levelWs.PickByRay(in world, new Vec3(14f, 0f, 5f), new Vec3(0f, 0f, -1f)))
            {
                throw new InvalidOperationException("Hiding collapsed SubGroup[1] must hide ChildMesh[2].");
            }

            if (!levelWs.TryUndoScene(0))
            {
                throw new InvalidOperationException("TryUndoScene(0) failed after hiding SubGroup.");
            }

            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempRoot);
            if (!levelWs.IsObjectEffectivelyVisible(0, 2) || levelWs.IsObjectEffectivelyVisible(0, 9))
            {
                throw new InvalidOperationException("Undo after hiding SubGroup did not restore ChildMesh[2] while keeping LocalHiddenSibling[9] hidden.");
            }

            if (!levelWs.TryRedoScene(0))
            {
                throw new InvalidOperationException("TryRedoScene(0) failed.");
            }

            levelWs.EnsureSynced(ref world, ref alloc, stageAssets, tempRoot);
            if (levelWs.IsObjectEffectivelyVisible(0, 2))
            {
                throw new InvalidOperationException("Redo after hiding SubGroup did not re-hide ChildMesh[2].");
            }

            // 4. Whole-scene hide reflects through IsObjectEffectivelyVisible + Hierarchy draw
            levelWs.SetSceneVisible(0, false);
            if (levelWs.IsObjectEffectivelyVisible(0, 10))
            {
                throw new InvalidOperationException("Hiding scene 0 must report IsObjectEffectivelyVisible == false for all objects.");
            }

            DrawLevelPanelsFrame();
            levelWs.SetSceneVisible(0, true);
            if (!levelWs.IsObjectEffectivelyVisible(0, 10))
            {
                throw new InvalidOperationException("Re-showing scene 0 did not restore IndependentMesh[10] effective visibility.");
            }

            // 5. Cycle safety & out-of-range ParentIndex guard (B1) on LevelWorkspace
            var cyclicObjs = new List<LevelObjectData>
            {
                MakeObj("CycA", 1, LevelObjectKind.Empty, Vec3.Zero, visible: 1),
                MakeObj("CycB", 0, LevelObjectKind.Empty, Vec3.Zero, visible: 1),
                MakeObj("MalformedOutOfRange", 99, LevelObjectKind.Empty, Vec3.Zero, visible: 1),
                MakeObj("MalformedSelfParent", 3, LevelObjectKind.Empty, Vec3.Zero, visible: 1),
            };
            _ = LevelWorkspace.IsObjectEffectivelyVisible(cyclicObjs, 0);
            if (!LevelWorkspace.IsObjectEffectivelyVisible(cyclicObjs, 2) ||
                LevelWorkspace.IsObjectHiddenByAncestor(cyclicObjs, 2, cyclicObjs[2].ParentIndex) ||
                !LevelWorkspace.IsObjectEffectivelyVisible(cyclicObjs, 3) ||
                LevelWorkspace.IsObjectHiddenByAncestor(cyclicObjs, 3, cyclicObjs[3].ParentIndex))
            {
                throw new InvalidOperationException("B1: Out-of-range or self-parent LevelObjectData must not report hidden-by-parent.");
            }

            LevelObjectData cycHidden = cyclicObjs[1];
            cycHidden.Visible = 0;
            cyclicObjs[1] = cycHidden;
            if (LevelWorkspace.IsObjectEffectivelyVisible(cyclicObjs, 0) ||
                !LevelWorkspace.IsObjectHiddenByAncestor(cyclicObjs, 0, cyclicObjs[0].ParentIndex))
            {
                throw new InvalidOperationException("Cyclic parent chain with hidden node must return false and report hidden-by-parent.");
            }

            // 6. Verify-shot helper hides a representative parent cleanly
            levelWs.TryUndoScene(0);
            levelWs.HideRepresentativeParentForVerify();
            if (levelWs.IsObjectEffectivelyVisible(0, 0) || levelWs.IsObjectEffectivelyVisible(0, 2))
            {
                throw new InvalidOperationException("LevelWorkspace.HideRepresentativeParentForVerify did not hide parent & descendants.");
            }

            // =========================================================================
            // B. UiWorkspace hierarchical effective visibility (multi-level + layout/picking + undo)
            // =========================================================================
            levelWs.SetActive(ref world, false);
            uiWs.Initialize(ref world, ref alloc, stageAssets, tempRoot);
            uiWs.SetActive(ref world, true);
            uiWs.SetCanvasSizeForTest(1280, 720);
            uiWs.Doc.Nodes.Clear();

            UiStyle dockStyle = UiStyle.DefaultPanel();
            dockStyle.Direction = UiLayoutDirection.Column;
            dockStyle.Width = UiSize.Fixed(520f);
            dockStyle.Height = UiSize.Fixed(360f);
            dockStyle.Padding = UiEdges.All(10f);
            dockStyle.Gap = 8f;
            dockStyle.Anchor = UiAnchor.TopLeft;

            UiStyle rowStyle = UiStyle.DefaultPanel();
            rowStyle.Direction = UiLayoutDirection.Row;
            rowStyle.Width = UiSize.Fixed(480f);
            rowStyle.Height = UiSize.Fixed(120f);
            rowStyle.Padding = UiEdges.All(8f);
            rowStyle.Gap = 8f;

            UiStyle hpPanelStyle = UiStyle.DefaultPanel();
            hpPanelStyle.Direction = UiLayoutDirection.Column;
            hpPanelStyle.Width = UiSize.Fixed(220f);
            hpPanelStyle.Height = UiSize.Fixed(90f);
            hpPanelStyle.Padding = UiEdges.All(6f);

            UiStyle lblStyle = UiStyle.DefaultLabel(FontHandle.Invalid);
            lblStyle.Width = UiSize.Fixed(180f);
            lblStyle.Height = UiSize.Fixed(30f);

            UiStyle btnStyle = UiStyle.DefaultButton(FontHandle.Invalid);
            btnStyle.Width = UiSize.Fixed(180f);
            btnStyle.Height = UiSize.Fixed(40f);

            UiLayoutNodeData MakeUi(string id, string name, int parent, UiNodeKind kind, UiStyle style, byte visible = 1)
            {
                return new UiLayoutNodeData
                {
                    Id = StringId.Hash(id),
                    IdText = FixedString64.From(id),
                    Name = FixedString64.From(name),
                    ParentIndex = parent,
                    Kind = kind,
                    Text = FixedString256.From(name),
                    Style = style,
                    Visible = visible,
                };
            }

            // [0] RootDock -> [1] VitalsRow -> [2] HpPanel -> [3] HpLabel, [4] HiddenBadge (visible=0)
            //              -> [5] SiblingBtn
            uiWs.Doc.Nodes.Add(MakeUi("root_dock", "RootDock", -1, UiNodeKind.Container, dockStyle));
            uiWs.Doc.Nodes.Add(MakeUi("vitals_row", "VitalsRow", 0, UiNodeKind.Container, rowStyle));
            uiWs.Doc.Nodes.Add(MakeUi("hp_panel", "HpPanel", 1, UiNodeKind.Container, hpPanelStyle));
            uiWs.Doc.Nodes.Add(MakeUi("hp_label", "HpLabel", 2, UiNodeKind.Label, lblStyle));
            uiWs.Doc.Nodes.Add(MakeUi("hidden_badge", "HiddenBadge", 2, UiNodeKind.Label, lblStyle, visible: 0));
            uiWs.Doc.Nodes.Add(MakeUi("sibling_btn", "SiblingBtn", 0, UiNodeKind.Button, btnStyle));
            uiWs.Doc.CommitUndo();
            uiWs.MarkLayoutDirty();

            InputState emptyInput = default;
            uiWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);

            if (!uiWs.IsNodeEffectivelyVisible(3) || uiWs.IsNodeEffectivelyVisible(4) || !uiWs.IsNodeEffectivelyVisible(5))
            {
                throw new InvalidOperationException("Initial UI effective visibility mismatch.");
            }

            if (!uiWs.TryGetNodeCanvasCenter("hp_label", out Vec2 hpCenter) ||
                uiWs.PickNodeAtCanvasPoint(hpCenter.X, hpCenter.Y) != 3 ||
                uiWs.TryGetNodeCanvasCenter("hidden_badge", out _) ||
                !uiWs.TryGetNodeCanvasCenter("sibling_btn", out _))
            {
                throw new InvalidOperationException("Initial UI layout/picking mismatch before hiding parent.");
            }

            // Hide VitalsRow[1] -> HpPanel[2] and HpLabel[3] vanish from layout & picking, SiblingBtn[5] stays live
            if (!uiWs.SetNodeVisible(1, false))
            {
                throw new InvalidOperationException("UiWorkspace.SetNodeVisible(1, false) failed.");
            }

            uiWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);

            if (uiWs.IsNodeEffectivelyVisible(1) ||
                uiWs.IsNodeEffectivelyVisible(2) ||
                uiWs.IsNodeEffectivelyVisible(3) ||
                uiWs.IsNodeEffectivelyVisible(4) ||
                !uiWs.IsNodeEffectivelyVisible(0) ||
                !uiWs.IsNodeEffectivelyVisible(5))
            {
                throw new InvalidOperationException("Hiding UI VitalsRow[1] did not propagate effective visibility to nested descendants.");
            }

            if (uiWs.Doc.Nodes[2].Visible != 1 || uiWs.Doc.Nodes[3].Visible != 1 || uiWs.Doc.Nodes[4].Visible != 0)
            {
                throw new InvalidOperationException("Hiding UI parent must preserve child local Visible flags.");
            }

            if (uiWs.TryGetNodeCanvasCenter("hp_panel", out _) ||
                uiWs.TryGetNodeCanvasCenter("hp_label", out _) ||
                uiWs.PickNodeAtCanvasPoint(hpCenter.X, hpCenter.Y) == 3 ||
                !uiWs.TryGetNodeCanvasCenter("sibling_btn", out _))
            {
                throw new InvalidOperationException("Hidden UI parent's descendants must not render or pick in UiWorkspace.");
            }

            // Exercise UI Hierarchy + Inspector rendering on hidden-by-parent child (HpPanel[2])
            uiWs.SelectNodeForTest(2);
            DrawUiPanelsFrame();

            // Re-show VitalsRow[1] -> restores HpPanel/HpLabel while preserving HiddenBadge[4]
            if (!uiWs.SetNodeVisible(1, true))
            {
                throw new InvalidOperationException("UiWorkspace.SetNodeVisible(1, true) failed.");
            }

            uiWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);
            if (!uiWs.IsNodeEffectivelyVisible(3) ||
                uiWs.IsNodeEffectivelyVisible(4) ||
                !uiWs.TryGetNodeCanvasCenter("hp_label", out _) ||
                uiWs.TryGetNodeCanvasCenter("hidden_badge", out _))
            {
                throw new InvalidOperationException("Re-showing UI parent did not restore visible descendants while preserving local-hidden HiddenBadge.");
            }

            // Undo / Redo on UI parent visibility
            if (!uiWs.TryUndo())
            {
                throw new InvalidOperationException("UiWorkspace.TryUndo failed.");
            }

            uiWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);
            if (uiWs.IsNodeEffectivelyVisible(3) || uiWs.TryGetNodeCanvasCenter("hp_label", out _))
            {
                throw new InvalidOperationException("UI Undo did not re-hide VitalsRow descendants.");
            }

            if (!uiWs.TryRedo())
            {
                throw new InvalidOperationException("UiWorkspace.TryRedo failed.");
            }

            uiWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);
            if (!uiWs.IsNodeEffectivelyVisible(3) || uiWs.IsNodeEffectivelyVisible(4))
            {
                throw new InvalidOperationException("UI Redo did not restore VitalsRow descendants while preserving HiddenBadge.");
            }

            // Verify-shot helper hides nested parent VitalsRow[1] cleanly
            uiWs.HideRepresentativeParentForVerify();
            uiWs.StepHeadlessLayout(ref world, in emptyInput, 1f / 60f);
            if (uiWs.IsNodeEffectivelyVisible(1) ||
                uiWs.IsNodeEffectivelyVisible(3) ||
                !uiWs.IsNodeHiddenByAncestor(2, uiWs.Doc.Nodes[2].ParentIndex) ||
                uiWs.TryGetNodeCanvasCenter("hp_label", out _))
            {
                throw new InvalidOperationException("UiWorkspace.HideRepresentativeParentForVerify did not hide nested parent & descendants.");
            }

            // B1: Out-of-range and self-parent UI node must not report hidden-by-parent
            if (uiWs.IsNodeHiddenByAncestor(0, 999) || uiWs.IsNodeHiddenByAncestor(0, 0))
            {
                throw new InvalidOperationException("B1: Out-of-range or self-parent UI node falsely reported hidden-by-parent.");
            }

            Console.WriteLine("[BringEditor --headless] Hierarchical show/hide visibility self-test PASSED (Level + UI recursive effective visibility, all object kinds, lights, picking, local-hidden preservation, undo/redo, cycle safety, 0 leaks).");
        }
        finally
        {
            uiWs.Dispose();
            levelWs.Dispose(ref world, ref alloc);
            stageAssets.Dispose(ref world);
            alloc.Dispose();
            ImGui.SetCurrentContext(visCtx);
            ImGui.DestroyContext(visCtx);
            ImGui.SetCurrentContext(prevCtx);
            EditorTheme.ResetFontRefs();
        }

        long liveAfter = NativeMemoryTracker.LiveBytes;
        if (liveAfter != liveBefore)
        {
            throw new InvalidOperationException($"RunHierarchicalVisibilitySelfTests leaked native memory (before={liveBefore}, after={liveAfter}).");
        }
    }

    private static int CountSceneEntities(in EngineWorld world, SceneId sceneId, ref LinearArena scratch)
    {
        ArenaMarker mark = scratch.SaveMarker();
        try
        {
            return EntitySystem.CollectByScene(in world.Entities, sceneId, ref scratch).Length;
        }
        finally
        {
            scratch.Rollback(mark);
        }
    }
}
