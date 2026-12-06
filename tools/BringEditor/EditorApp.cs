using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using BringEditor.Core;
using BringEditor.ImGuiBackend;
using BringEditor.Workspaces;
using BringEngine;
using BringEngine.Assets;
using BringEngine.Assets.Data;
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
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;
using SDL3;

namespace BringEditor;

public enum EditorWorkspaceKind : byte
{
    VfxLook = 0,
    Level = 1,
    Ui = 2,
}

public sealed class EditorLaunchOptions
{
    public string ProjectDir = Directory.GetCurrentDirectory();
    public string? ProjectName;
    public string? ProjectFilePath;
    public bool HasProjectData;
    public BringProjectData ProjectData;
    public string? OpenFile;
    public readonly List<string> AdditiveScenes = new();
    public EditorWorkspaceKind InitialWorkspace = EditorWorkspaceKind.Level;
    public bool ExplicitWorkspace;
    public string? GameExePath;
    public bool ExplicitGameExe;
    public bool Headless;
    public bool VerifyRender;
    public string? VerifyOutDir;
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

    private EditorWorkspaceKind _activeWorkspace;
    private bool _dockLayoutBuilt;
    private bool _quitRequested;

    // Offscreen viewport dimensions (updated from ImGui Viewport panel each frame)
    private uint _viewportRenderWidth = 960u;
    private uint _viewportRenderHeight = 540u;
    private Vector2 _lastViewportMin;
    private Vector2 _lastViewportSize = new Vector2(960f, 540f);
    private bool _lastViewportHovered;

    // Hot-reload state
    private bool _hotReloadEnabled = true;
    private AssetWatchHandle _projectWatch = AssetWatchHandle.Invalid;
    private int _hotReloadEventCount;
    private readonly Dictionary<string, long> _recentInternalSaves = new(
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    // File modals
    private bool _openFileModal;
    private bool _openFileAdditiveMode;
    private bool _saveAsModal;
    private string _modalFilePath = string.Empty;
    private string _saveAsTarget = "active"; // "active", "vfx", "look", "level", "level_slot", "ui"
    private LevelSceneSlot? _saveAsSceneSlot;
    private readonly Queue<LevelSceneSlot> _pendingSaveAsQueue = new();
    private string _lastWindowTitle = string.Empty;

    // Project manifest (.bproj) state
    private string? _projectName;
    private string? _projectFilePath;
    private bool _hasProjectData;
    private BringProjectData _projectData;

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
        string projectRoot = string.IsNullOrWhiteSpace(_options.ProjectDir)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(_options.ProjectDir);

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
                width: captureMode ? 1280 : 1440,
                height: captureMode ? 720 : 900,
                hidden: captureMode,
                mode: WindowMode.Windowed);

            gpuPtr = alloc.Persistent.Alloc<GpuContext>(1, 64);
            GpuSystem.Init(gpuPtr, win.Window, ref alloc.Persistent, ref world.Assets, debugMode: false);
            ShaderSystem.CompileBuiltinShaders(ref *gpuPtr);

            imguiCtx = ImGui.CreateContext();
            ImGui.SetCurrentContext(imguiCtx);
            imguiCreated = true;
            ImGuiSdl3Input.ConfigureContext();
            _imguiRenderer.Initialize(in *gpuPtr);

            _assetBrowser.SetProjectRoot(projectRoot);

            _vfxWorkspace.Initialize(ref world, ref alloc, _stageAssets);
            _levelWorkspace.Initialize(ref world, ref alloc, _stageAssets, projectRoot);
            _uiWorkspace.Initialize(ref world, ref alloc, _stageAssets);

            bool openedPrimaryLevel = false;
            if (!string.IsNullOrWhiteSpace(_options.OpenFile))
            {
                openedPrimaryLevel = OpenDocumentFile(_options.OpenFile, ref world, ref alloc, projectRoot) &&
                                     _activeWorkspace == EditorWorkspaceKind.Level;
            }

            if (_options.AdditiveScenes.Count > 0)
            {
                for (int i = 0; i < _options.AdditiveScenes.Count; i++)
                {
                    OpenSceneAdditiveFile(_options.AdditiveScenes[i], ref world, projectRoot);
                }

                if (openedPrimaryLevel)
                {
                    _levelWorkspace.SetActiveScene(0);
                }
            }

            ApplyStartupWorkspace(ref world);

            // Start hot-reload watcher in interactive mode
            if (!captureMode && Directory.Exists(projectRoot))
            {
                watchPtr = alloc.Persistent.Alloc<AssetWatchState>(1, 64);
                AssetWatchSystem.Start(watchPtr, ref alloc.Persistent, maxWatches: 16, eventCapacity: 128, pollIntervalMs: 120, debounceMs: 80);
                _projectWatch = AssetWatchSystem.WatchDirectory(watchPtr, projectRoot, ".json", recursive: true);
            }

            if (!string.IsNullOrWhiteSpace(_projectFilePath))
            {
                _console.Info($"Bring Editor initialized. Project: '{_projectName}' ('{_projectFilePath}').");
            }
            else
            {
                _console.Info($"Bring Editor initialized. Project: '{projectRoot}'.");
            }

            if (captureMode)
            {
                return RunVerifyRenderFrames(ref win, ref world, ref alloc, gpuPtr, projectRoot);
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

            while (win.Closed == 0 && !_quitRequested)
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
                if (win.Closed != 0)
                {
                    break;
                }

                if (win.Minimized != 0 || (win.Window != nint.Zero && (SDL.GetWindowFlags(win.Window) & SDL.WindowFlags.Minimized) != 0))
                {
                    SDL.Delay(16u);
                    continue;
                }

                if (watchPtr != null && _hotReloadEnabled)
                {
                    PollHotReloadEvents(watchPtr);
                }

                ExecuteSingleFrame(ref win, ref world, ref alloc, gpuPtr, projectRoot, dt, captureToOffscreen: false);
                UpdateWindowTitle(ref win);
            }

            return 0;
        }
        finally
        {
            _playController.Dispose();

            if (watchPtr != null)
            {
                if (_projectWatch.IsValid)
                {
                    AssetWatchSystem.Unwatch(watchPtr, _projectWatch);
                    _projectWatch = AssetWatchHandle.Invalid;
                }

                AssetWatchSystem.Stop(watchPtr);
            }

            _levelWorkspace.Dispose(ref world, ref alloc);
            _uiWorkspace.Dispose();
            _imguiRenderer.Dispose();

            if (imguiCreated)
            {
                ImGui.DestroyContext(imguiCtx);
            }

            if (gpuPtr != null)
            {
                GpuSystem.Dispose(ref *gpuPtr, ref world.Assets);
            }

            PlatformSystem.Shutdown(ref win);

            if (world.Assets.MaxFonts > 0)
            {
                AssetSystem.UnloadByBundle(ref world.Assets, _stageAssets.PreviewBundle);
            }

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

        const int TotalFrames = 6;
        for (int f = 0; f < TotalFrames; f++)
        {
            bool finalFrame = f == TotalFrames - 1;
            ExecuteSingleFrame(ref win, ref world, ref alloc, gpuPtr, projectRoot, dt: 1f / 60f, captureToOffscreen: true, waitForFence: finalFrame);
        }

        string pngPath = Path.Combine(outDir, "editor_verify.png");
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
            _vfxWorkspace.StepCamera(ref world);
            _vfxWorkspace.GetActiveLightingAndPostFx(gpuPtr, out lighting, out postFx);
            simDt = _vfxWorkspace.IsPlaying ? dt : 0f;
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelWorkspace.EnsureSynced(ref world, ref alloc, _stageAssets, projectRoot);
            _levelWorkspace.GetActiveLightingAndPostFx(out lighting, out postFx);
        }
        else
        {
            _uiWorkspace.StepAndSync(ref world, in world.Input, _lastViewportMin, _lastViewportSize, _lastViewportHovered, dt);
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

        // 2. Build Dear ImGui Studio Frame
        ImGuiSdl3Input.BeginFrame(
            ref win,
            dt,
            allowTextInputSync: !captureToOffscreen,
            forceOffscreenDimensions: captureToOffscreen,
            offscreenWidth: 1280,
            offscreenHeight: 720,
            extraWantTextInput: _uiWorkspace.WantsOsTextInput);
        ImGui.NewFrame();

        _playController.Poll(_console);
        HandleGlobalShortcuts(ref world, ref alloc, projectRoot);
        DrawDockSpaceAndMainMenuBar(ref world, ref alloc, projectRoot);
        DrawActiveWorkspacePanels(ref world, ref alloc, projectRoot, dt);

        AssetBrowserAction browserAction = _assetBrowser.DrawPanel();
        if (browserAction.Kind != AssetBrowserActionKind.None)
        {
            HandleAssetBrowserAction(browserAction, ref world, ref alloc, projectRoot);
        }

        _console.DrawPanel();
        DrawFileModals(ref world, ref alloc, projectRoot);

        ImGui.Render();

        // 3. Submit ImGui to swapchain or CaptureColorTexture
        _imguiRenderer.Render(
            ref *gpuPtr,
            ImGui.GetDrawData(),
            captureToOffscreen: captureToOffscreen,
            captureWidth: captureToOffscreen ? 1280u : 0u,
            captureHeight: captureToOffscreen ? 720u : 0u,
            waitForFence: waitForFence);
    }

    private void DrawDockSpaceAndMainMenuBar(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        ImGuiViewportPtr mainViewport = ImGui.GetMainViewport();
        uint dockspaceId = ImGui.DockSpaceOverViewport(0u, mainViewport, ImGuiDockNodeFlags.PassthruCentralNode);

        if (!_dockLayoutBuilt && dockspaceId != 0u)
        {
            _dockLayoutBuilt = true;
            BuildDefaultDockLayout(dockspaceId, mainViewport);
        }

        if (ImGui.BeginMainMenuBar())
        {
            if (ImGui.BeginMenu("File"))
            {
                if (ImGui.MenuItem("New VFX Preset"))
                {
                    _vfxWorkspace.VfxDoc.NewDefault();
                    _vfxWorkspace.SpawnActiveEmitter(ref world, _stageAssets);
                    _vfxWorkspace.SelectVfxTab();
                    SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                    _console.Info("Created new VFX preset.");
                }

                if (ImGui.MenuItem("New Look Preset"))
                {
                    _vfxWorkspace.LookDoc.NewDefault();
                    _vfxWorkspace.SelectLookTab();
                    SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                    _console.Info("Created new Look preset.");
                }

                if (ImGui.MenuItem("New Level"))
                {
                    _levelWorkspace.ResetToSingleNewScene(withStarterContent: false);
                    SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                    _console.Info("Created new empty Level document.");
                }

                if (ImGui.MenuItem("New Additive Scene"))
                {
                    int addedIdx = _levelWorkspace.AddNewAdditiveScene();
                    SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                    _console.Info($"Added new additive scene '{_levelWorkspace.Scenes[addedIdx].Doc.DisplayName}'.");
                }

                if (ImGui.MenuItem("New UI Layout"))
                {
                    _uiWorkspace.Doc.NewDefault();
                    _uiWorkspace.MarkLayoutDirty();
                    SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                    _console.Info("Created new UI Layout document.");
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Open File..."))
                {
                    _openFileAdditiveMode = false;
                    _modalFilePath = projectRoot;
                    _openFileModal = true;
                }

                if (ImGui.MenuItem("Open Scene Additive..."))
                {
                    _openFileAdditiveMode = true;
                    _modalFilePath = projectRoot;
                    _openFileModal = true;
                }

                if (ImGui.MenuItem("Save", "Ctrl+S"))
                {
                    SaveActiveDocument();
                }

                if (ImGui.MenuItem("Save All Scenes", "Ctrl+Shift+S", false, _activeWorkspace == EditorWorkspaceKind.Level))
                {
                    SaveAllLevelScenes();
                }

                if (ImGui.MenuItem("Save As..."))
                {
                    BeginSaveAs("active", projectRoot);
                }

                if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
                {
                    if (ImGui.MenuItem("Save VFX As..."))
                    {
                        BeginSaveAs("vfx", projectRoot);
                    }

                    if (ImGui.MenuItem("Save Look As..."))
                    {
                        BeginSaveAs("look", projectRoot);
                    }
                }

                if (ImGui.MenuItem("Reload From Disk"))
                {
                    ReloadActiveDocument(ref world, ref alloc, projectRoot);
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Save Project (.bproj)"))
                {
                    SaveProjectManifest(projectRoot, out _, out _);
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Exit"))
                {
                    _quitRequested = true;
                }

                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu("Edit"))
            {
                if (ImGui.MenuItem("Undo", "Ctrl+Z"))
                {
                    PerformUndo(ref world, ref alloc, projectRoot);
                }

                if (ImGui.MenuItem("Redo", "Ctrl+Y"))
                {
                    PerformRedo(ref world, ref alloc, projectRoot);
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Duplicate", "Ctrl+D"))
                {
                    PerformDuplicate();
                }

                if (ImGui.MenuItem("Delete", "Del"))
                {
                    PerformDelete();
                }

                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu("Workspace"))
            {
                if (ImGui.MenuItem("1. VFX & Look-Dev", string.Empty, _activeWorkspace == EditorWorkspaceKind.VfxLook))
                {
                    SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                }

                if (ImGui.MenuItem("2. Level Placement", string.Empty, _activeWorkspace == EditorWorkspaceKind.Level))
                {
                    SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                }

                if (ImGui.MenuItem("3. UI Layout Designer", string.Empty, _activeWorkspace == EditorWorkspaceKind.Ui))
                {
                    SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                }

                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu("Tools"))
            {
                EditorPlayState playState = _playController.State;
                string playMenuLabel = playState == EditorPlayState.Running ? "Restart Game" : "Play / Restart Game";
                if (ImGui.MenuItem(playMenuLabel, "F5", false, playState != EditorPlayState.Building))
                {
                    StartOrRestartPlay(projectRoot);
                }

                if (ImGui.MenuItem("Stop Game", "Shift+F5", false, playState != EditorPlayState.Idle))
                {
                    StopPlay();
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Build & Play (Source .csproj)", string.Empty, _playController.Source == EditorPlaySource.BuildAndPlay))
                {
                    _playController.Source = EditorPlaySource.BuildAndPlay;
                }

                if (ImGui.MenuItem("Launch Published Exe (dist/)", string.Empty, _playController.Source == EditorPlaySource.PublishedExe))
                {
                    _playController.Source = EditorPlaySource.PublishedExe;
                }

                bool launchWindowed = _playController.LaunchWindowed;
                if (ImGui.MenuItem("Launch Windowed (--windowed)", string.Empty, ref launchWindowed))
                {
                    _playController.LaunchWindowed = launchWindowed;
                }

                bool autoSaveOnPlay = _playController.AutoSaveOnPlay;
                if (ImGui.MenuItem("Auto-Save Pathed Docs on Play", string.Empty, ref autoSaveOnPlay))
                {
                    _playController.AutoSaveOnPlay = autoSaveOnPlay;
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Pack Assets (BringPacker)"))
                {
                    RunBringPacker(projectRoot);
                }

                ImGui.Separator();
                ImGui.MenuItem($"Hot-Reload Watcher ({(_hotReloadEnabled ? "ON" : "OFF")}, {_hotReloadEventCount} events)", string.Empty, ref _hotReloadEnabled);
                if (ImGui.MenuItem("Reset Dock Layout"))
                {
                    _dockLayoutBuilt = false;
                }

                ImGui.EndMenu();
            }

            // Quick workspace switcher pills on the menu bar
            ImGui.Separator();
            DrawWorkspacePill("VFX & Look", EditorWorkspaceKind.VfxLook, ref world);
            DrawWorkspacePill("Level", EditorWorkspaceKind.Level, ref world);
            DrawWorkspacePill("UI Layout", EditorWorkspaceKind.Ui, ref world);

            // Out-of-process Play / Stop controls
            ImGui.Separator();
            DrawPlayToolbarControls(projectRoot);

            ImGui.Separator();
            ImGuiFieldHelpers.TextDisabledUnformatted(GetActiveDocumentBanner());

            ImGui.EndMainMenuBar();
        }
    }

    private void DrawPlayToolbarControls(string projectRoot)
    {
        EditorPlayState playState = _playController.State;
        if (playState == EditorPlayState.Idle)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.16f, 0.56f, 0.28f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.22f, 0.66f, 0.34f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.12f, 0.44f, 0.22f, 1f));
            if (ImGui.SmallButton("Play"))
            {
                StartOrRestartPlay(projectRoot);
            }

            ImGui.PopStyleColor(3);
            if (ImGui.IsItemHovered())
            {
                string modeLabel = _playController.Source == EditorPlaySource.BuildAndPlay
                    ? "Build & Play"
                    : "Published Exe";
                ImGui.BeginTooltip();
                ImGui.TextUnformatted($"Play game (F5) — {modeLabel}");
                ImGui.EndTooltip();
            }
        }
        else if (playState == EditorPlayState.Building)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.76f, 0.50f, 0.12f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.86f, 0.58f, 0.16f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.62f, 0.40f, 0.08f, 1f));
            if (ImGui.SmallButton("Stop (Building...)"))
            {
                StopPlay();
            }

            ImGui.PopStyleColor(3);
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted("Cancel build (Shift+F5)");
                ImGui.EndTooltip();
            }
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.74f, 0.20f, 0.20f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.86f, 0.26f, 0.26f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.60f, 0.14f, 0.14f, 1f));
            if (ImGui.SmallButton("Stop"))
            {
                StopPlay();
            }

            ImGui.PopStyleColor(3);
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted("Stop running game (Shift+F5)");
                ImGui.EndTooltip();
            }

            if (ImGui.SmallButton("Restart"))
            {
                StartOrRestartPlay(projectRoot);
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted("Stop and relaunch game (F5)");
                ImGui.EndTooltip();
            }
        }
    }

    private void DrawWorkspacePill(string label, EditorWorkspaceKind kind, ref EngineWorld world)
    {
        bool active = _activeWorkspace == kind;
        if (active)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.52f, 0.78f, 1f));
        }

        if (ImGui.SmallButton(label) && !active)
        {
            SwitchWorkspace(kind, ref world);
        }

        if (active)
        {
            ImGui.PopStyleColor();
        }
    }

    private void BuildDefaultDockLayout(uint dockspaceId, ImGuiViewportPtr mainViewport)
    {
        ImGuiP.DockBuilderRemoveNode(dockspaceId);
        ImGuiP.DockBuilderAddNode(dockspaceId, ImGuiDockNodeFlags.None);
        ImGuiP.DockBuilderSetNodePos(dockspaceId, mainViewport.WorkPos);
        ImGuiP.DockBuilderSetNodeSize(dockspaceId, mainViewport.WorkSize);

        uint dockMain = dockspaceId;
        uint dockLeft = 0u;
        uint dockRight = 0u;
        uint dockBottom = 0u;

        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Left, 0.20f, &dockLeft, &dockMain);
        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Right, 0.30f, &dockRight, &dockMain);
        ImGuiP.DockBuilderSplitNode(dockMain, ImGuiDir.Down, 0.25f, &dockBottom, &dockMain);

        ImGuiP.DockBuilderDockWindow("Hierarchy", dockLeft);
        ImGuiP.DockBuilderDockWindow("Viewport", dockMain);
        ImGuiP.DockBuilderDockWindow("Inspector", dockRight);
        ImGuiP.DockBuilderDockWindow("Asset Browser", dockBottom);
        ImGuiP.DockBuilderDockWindow("Console", dockBottom);
        ImGuiP.DockBuilderFinish(dockspaceId);
    }

    private void DrawActiveWorkspacePanels(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot, float dt)
    {
        // 1. Left Hierarchy panel
        if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            _vfxWorkspace.DrawHierarchyPanel(ref world, projectRoot, ref alloc, _stageAssets, _console);
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            LevelHierarchyAction hierAction = _levelWorkspace.DrawHierarchyPanel(_console);
            HandleLevelHierarchyAction(hierAction, ref world, ref alloc, projectRoot);
        }
        else
        {
            _uiWorkspace.DrawHierarchyPanel(_console);
        }

        // 2. Center Live Bring Engine Viewport
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4f, 4f));
        if (ImGui.Begin("Viewport"))
        {
            if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
            {
                _vfxWorkspace.DrawViewportToolbar(ref world, projectRoot, ref alloc, _stageAssets, _console);
            }
            else if (_activeWorkspace == EditorWorkspaceKind.Level)
            {
                _levelWorkspace.DrawViewportToolbar(_console, in world);
            }
            else
            {
                _uiWorkspace.DrawViewportToolbar();
            }

            ImGui.Separator();

            Vector2 avail = ImGui.GetContentRegionAvail();
            float availW = Math.Max(64f, avail.X);
            float availH = Math.Max(64f, avail.Y);

            Vector2 drawSize = new Vector2(availW, availH);
            if (_activeWorkspace == EditorWorkspaceKind.Ui)
            {
                float targetAspect = (float)_uiWorkspace.CanvasWidth / Math.Max(1, _uiWorkspace.CanvasHeight);
                float availAspect = availW / availH;
                if (availAspect > targetAspect)
                {
                    drawSize = new Vector2(availH * targetAspect, availH);
                }
                else
                {
                    drawSize = new Vector2(availW, availW / targetAspect);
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

            _lastViewportMin = imgMin;
            _lastViewportSize = drawSize;
            _lastViewportHovered = hovered;

            if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
            {
                _vfxWorkspace.HandleViewportCameraInput(hovered);
                _vfxWorkspace.DrawViewportOverlay(in world, imgMin, drawSize);
            }
            else if (_activeWorkspace == EditorWorkspaceKind.Level)
            {
                _levelWorkspace.HandleViewportInputAndOverlay(ref world, imgMin, drawSize, hovered, dt);
            }
            else
            {
                _uiWorkspace.HandleViewportSelectionAndOverlay(imgMin, drawSize, hovered);
            }
        }

        ImGui.End();
        ImGui.PopStyleVar();

        // 3. Right Inspector panel
        if (_activeWorkspace == EditorWorkspaceKind.VfxLook)
        {
            _vfxWorkspace.DrawInspectorPanel(ref world, projectRoot, ref alloc, _stageAssets);
        }
        else if (_activeWorkspace == EditorWorkspaceKind.Level)
        {
            _levelWorkspace.DrawInspectorPanel(ref world, _console);
        }
        else
        {
            _uiWorkspace.DrawInspectorPanel();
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

    private void HandleGlobalShortcuts(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        bool ctrl = io.KeyCtrl;
        bool uiPreviewActive = _activeWorkspace == EditorWorkspaceKind.Ui && _uiWorkspace.InteractivePreview;
        bool suppressDeleteDuplicate = io.WantTextInput ||
            _uiWorkspace.WantsOsTextInput ||
            (uiPreviewActive && _lastViewportHovered);

        if (!ctrl && !io.KeyAlt && io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.F5))
        {
            if (_playController.IsActive)
            {
                StopPlay();
            }
        }
        else if (!ctrl && !io.KeyAlt && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.F5))
        {
            StartOrRestartPlay(projectRoot);
        }
        else if (ctrl && io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.S))
        {
            if (_activeWorkspace == EditorWorkspaceKind.Level)
            {
                SaveAllLevelScenes();
            }
        }
        else if (ctrl && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.S))
        {
            SaveActiveDocument();
        }
        else if (ctrl && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Z))
        {
            PerformUndo(ref world, ref alloc, projectRoot);
        }
        else if ((ctrl && ImGui.IsKeyPressed(ImGuiKey.Y)) || (ctrl && io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Z)))
        {
            PerformRedo(ref world, ref alloc, projectRoot);
        }
        else if (ctrl && ImGui.IsKeyPressed(ImGuiKey.D) && !suppressDeleteDuplicate)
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

    private void SaveActiveDocument()
    {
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
                    }
                    else
                    {
                        _console.Error($"Save VFX failed: {err}");
                    }
                }

                if (string.IsNullOrEmpty(_vfxWorkspace.LookDoc.FilePath))
                {
                    BeginSaveAs("look", _assetBrowser.ProjectRoot);
                }
                else if (_vfxWorkspace.LookDoc.Save(out err))
                {
                    RecordInternalSave(_vfxWorkspace.LookDoc.FilePath);
                    _console.Info($"Saved Look preset: '{_vfxWorkspace.LookDoc.FilePath}'");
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
                    }
                    else
                    {
                        _console.Error($"Save Look failed: {err}");
                    }
                }

                if (string.IsNullOrEmpty(_vfxWorkspace.VfxDoc.FilePath))
                {
                    BeginSaveAs("vfx", _assetBrowser.ProjectRoot);
                }
                else if (_vfxWorkspace.VfxDoc.Save(out err))
                {
                    RecordInternalSave(_vfxWorkspace.VfxDoc.FilePath);
                    _console.Info($"Saved VFX preset: '{_vfxWorkspace.VfxDoc.FilePath}'");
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
                BeginSaveAs("ui", _assetBrowser.ProjectRoot);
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
                _pendingSaveAsQueue.Enqueue(slot);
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

    private void BeginSaveAs(string target, string projectRoot)
    {
        _pendingSaveAsQueue.Clear();
        if (target == "level" || (target == "active" && _activeWorkspace == EditorWorkspaceKind.Level))
        {
            BeginSaveAsLevelScene(_levelWorkspace.TargetSceneIndex, projectRoot);
            return;
        }

        _saveAsTarget = target;
        _saveAsSceneSlot = null;
        string defaultFile = target switch
        {
            "vfx" => _vfxWorkspace.VfxDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.VfxDoc.DisplayName),
            "look" => _vfxWorkspace.LookDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.LookDoc.DisplayName),
            "ui" => _uiWorkspace.Doc.FilePath ?? Path.Combine(projectRoot, _uiWorkspace.Doc.DisplayName),
            _ => _activeWorkspace switch
            {
                EditorWorkspaceKind.VfxLook => _vfxWorkspace.IsLookTabActive
                    ? (_vfxWorkspace.LookDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.LookDoc.DisplayName))
                    : (_vfxWorkspace.VfxDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.VfxDoc.DisplayName)),
                _ => _uiWorkspace.Doc.FilePath ?? Path.Combine(projectRoot, _uiWorkspace.Doc.DisplayName),
            },
        };
        _modalFilePath = defaultFile;
        _saveAsModal = true;
    }

    private void BeginSaveAsLevelScene(int sceneIndex, string projectRoot, bool clearPendingQueue = true)
    {
        if (clearPendingQueue)
        {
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
        _modalFilePath = slot.Doc.FilePath ?? Path.Combine(projectRoot, slot.Doc.DisplayName);
        _saveAsModal = true;
    }

    private bool TryPromptNextPendingSaveAs(string projectRoot)
    {
        while (_pendingSaveAsQueue.Count > 0)
        {
            LevelSceneSlot next = _pendingSaveAsQueue.Dequeue();
            if (!_levelWorkspace.ContainsSceneSlot(next) || !next.Doc.IsDirty || !string.IsNullOrEmpty(next.Doc.FilePath))
            {
                continue;
            }

            BeginSaveAsLevelSceneSlot(next, projectRoot);
            return true;
        }

        return false;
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

        try
        {
            string? resolved = PreviewStageAssets.ResolveAssetFilePath(projectRoot, path);
            string candidate = resolved ?? (Path.IsPathRooted(path) ? path : Path.Combine(projectRoot, path));
            fullPath = Path.GetFullPath(candidate);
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
                bool wasSingleScene = _levelWorkspace.Scenes.Count == 1;
                if (_levelWorkspace.UnloadScene(action.SceneIndex, ref world, ref alloc, out string unloadedName))
                {
                    _console.Info(wasSingleScene
                        ? $"Cleared scene '{unloadedName}'."
                        : $"Unloaded scene '{unloadedName}'.");
                }

                break;

            case LevelHierarchyActionKind.OpenSceneAdditive:
                _openFileAdditiveMode = true;
                _modalFilePath = projectRoot;
                _openFileModal = true;
                break;
        }
    }

    private void HandleAssetBrowserAction(AssetBrowserAction action, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        switch (action.Kind)
        {
            case AssetBrowserActionKind.OpenDocument:
                OpenDocumentFile(action.Item.FullPath, ref world, ref alloc, projectRoot);
                break;

            case AssetBrowserActionKind.OpenDocumentAdditive:
                OpenSceneAdditiveFile(action.Item.FullPath, ref world, projectRoot);
                break;

            case AssetBrowserActionKind.InsertIntoLevel:
                _levelWorkspace.InsertAssetFromBrowser(action.Item, _console);
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                break;

            case AssetBrowserActionKind.ImportTilemap:
                if (_levelWorkspace.ImportTilemapFromFile(action.Item.FullPath, out string summary, out string err))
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
                _vfxWorkspace.AssignTextureFromBrowser(action.Item.RelativePath, ref world, projectRoot, ref alloc, _stageAssets);
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                _console.Info($"Assigned VFX texture '{action.Item.RelativePath}'.");
                break;
        }
    }

    private void DrawFileModals(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (_openFileModal)
        {
            ImGui.OpenPopup("Open Authoring File");
            _openFileModal = false;
        }

        if (ImGui.BeginPopupModal("Open Authoring File", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextUnformatted(_openFileAdditiveMode
                ? "Level scene path (.blevel.json) to open additively:"
                : "Path (.vfx.json, .look.json, .blevel.json, .ui.json):");
            ImGui.SetNextItemWidth(440f);
            ImGui.InputText("##OpenPath", ref _modalFilePath, 260);
            ImGui.Checkbox("Open Additive (.blevel.json)", ref _openFileAdditiveMode);
            if (ImGui.Button(_openFileAdditiveMode ? "Open Additive" : "Open"))
            {
                if (_openFileAdditiveMode)
                {
                    OpenSceneAdditiveFile(_modalFilePath, ref world, projectRoot);
                }
                else
                {
                    OpenDocumentFile(_modalFilePath, ref world, ref alloc, projectRoot);
                }

                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
            {
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }

        if (_saveAsModal)
        {
            ImGui.OpenPopup("Save Document As");
            _saveAsModal = false;
        }

        if (ImGui.BeginPopupModal("Save Document As", ImGuiWindowFlags.AlwaysAutoResize))
        {
            string effectiveTarget = ResolveEffectiveSaveAsTarget();
            ImGui.TextUnformatted(GetSaveAsTargetDisplayLabel(effectiveTarget));
            ImGui.TextUnformatted("Output file path:");
            ImGui.SetNextItemWidth(440f);
            ImGui.InputText("##SavePath", ref _modalFilePath, 260);
            if (ImGui.Button("Save"))
            {
                if (TryCommitSaveAs(projectRoot, out _))
                {
                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
            {
                _saveAsSceneSlot = null;
                _pendingSaveAsQueue.Clear();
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
        error = string.Empty;
        bool ok;
        string? savedPath = null;
        string target = ResolveEffectiveSaveAsTarget();

        if (target == "vfx")
        {
            ok = _vfxWorkspace.VfxDoc.SaveAs(_modalFilePath, out error);
            savedPath = _vfxWorkspace.VfxDoc.FilePath;
        }
        else if (target == "look")
        {
            ok = _vfxWorkspace.LookDoc.SaveAs(_modalFilePath, out error);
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

            if (!TryValidateLevelSaveAsPath(_modalFilePath, _saveAsSceneSlot, out error))
            {
                _console.Error($"Save failed: {error}");
                return false;
            }

            ok = _saveAsSceneSlot.Doc.SaveAs(_modalFilePath, out error);
            savedPath = _saveAsSceneSlot.Doc.FilePath;
        }
        else if (target == "level")
        {
            LevelSceneSlot targetSlot = _levelWorkspace.TargetScene;
            if (!TryValidateLevelSaveAsPath(_modalFilePath, targetSlot, out error))
            {
                _console.Error($"Save failed: {error}");
                return false;
            }

            ok = targetSlot.Doc.SaveAs(_modalFilePath, out error);
            savedPath = targetSlot.Doc.FilePath;
        }
        else if (target == "ui")
        {
            ok = _uiWorkspace.Doc.SaveAs(_modalFilePath, out error);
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
            RecordInternalSave(savedPath ?? _modalFilePath);
            _console.Info($"Saved '{savedPath ?? _modalFilePath}'.");
            _assetBrowser.Refresh();
            _saveAsSceneSlot = null;
            TryPromptNextPendingSaveAs(projectRoot);
            return true;
        }

        _console.Error($"Save failed: {error}");
        return false;
    }

    private bool TryValidateLevelSaveAsPath(string path, LevelSceneSlot targetSlot, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Output file path cannot be empty.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            error = $"Invalid file path '{path}': {ex.Message}";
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

    private void RecordInternalSave(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            string normalized = Path.GetFullPath(path);
            _recentInternalSaves[normalized] = Stopwatch.GetTimestamp();
        }
        catch
        {
        }
    }

    private bool IsSuppressedInternalSave(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || _recentInternalSaves.Count == 0)
        {
            return false;
        }

        try
        {
            string normalized = Path.GetFullPath(fullPath);
            if (_recentInternalSaves.TryGetValue(normalized, out long savedTick))
            {
                double elapsedMs = (Stopwatch.GetTimestamp() - savedTick) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs <= 500.0)
                {
                    return true;
                }

                _recentInternalSaves.Remove(normalized);
            }
        }
        catch
        {
        }

        return false;
    }

    private void PollHotReloadEvents(AssetWatchState* watchPtr)
    {
        bool changedAny = false;
        while (AssetWatchSystem.PollChanged(watchPtr, out AssetWatchEvent ev))
        {
            string full = ev.FullPath.Length > 0 ? ev.FullPath.ToString() : string.Empty;
            if (!string.IsNullOrEmpty(full) && IsSuppressedInternalSave(full))
            {
                continue;
            }

            _hotReloadEventCount++;
            changedAny = true;
            string rel = ev.RelativePath.Length > 0 ? ev.RelativePath.ToString() : full;
            _console.Info($"[Hot-Reload] Detected file change: '{rel}'");

            if (!string.IsNullOrEmpty(full))
            {
                int sceneIdx = _levelWorkspace.FindSceneIndexByFilePath(full);
                if (sceneIdx >= 0)
                {
                    LevelSceneSlot slot = _levelWorkspace.Scenes[sceneIdx];
                    if (slot.Doc.IsDirty)
                    {
                        _console.Warn($"[Hot-Reload] Skipping auto-reload of '{slot.Doc.DisplayName}' due to unsaved local edits.");
                    }
                    else if (_levelWorkspace.ReloadSceneAt(sceneIdx, out string reloadErr))
                    {
                        _console.Info($"[Hot-Reload] Reloaded level scene '{slot.Doc.DisplayName}'.");
                    }
                    else
                    {
                        _console.Error($"[Hot-Reload] Failed to reload '{slot.Doc.DisplayName}': {reloadErr}");
                    }
                }
            }
        }

        if (changedAny)
        {
            _stageAssets.ClearFailedCache();
            _assetBrowser.Refresh();
        }
    }

    private void StartOrRestartPlay(string projectRoot)
    {
        if (_playController.State == EditorPlayState.Building)
        {
            _console.Info("[Build] Build already in progress (press Shift+F5 to cancel).");
            return;
        }

        if (_playController.AutoSaveOnPlay)
        {
            AutoSavePathedDirtyDocuments();
        }

        BringProjectData projData = GetEffectiveProjectData(projectRoot);
        _playController.StartPlay(projectRoot, in projData, _options.GameExePath, _options.ExplicitGameExe, _console);
    }

    private void StopPlay()
    {
        _playController.Stop(_console);
    }

    internal int AutoSavePathedDirtyDocuments()
    {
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
        try
        {
            string? rawDir = ResolvePackerInputDirectory(projectRoot);
            if (rawDir == null)
            {
                _console.Warn($"No raw_assets directory or pack.json found under '{projectRoot}'.");
                return;
            }

            string outPack = Path.Combine(projectRoot, "assets", "content.bpack");
            string? outDir = Path.GetDirectoryName(outPack);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            string exeName = OperatingSystem.IsWindows() ? "BringPacker.exe" : "BringPacker";
            string siblingPacker = Path.Combine(AppContext.BaseDirectory, exeName);
            ProcessStartInfo psi;

            if (File.Exists(siblingPacker))
            {
                psi = new ProcessStartInfo(siblingPacker)
                {
                    WorkingDirectory = projectRoot,
                    UseShellExecute = false,
                };
            }
            else
            {
                string? packerProj = FindBringPackerProject(projectRoot) ?? FindBringPackerProject(AppContext.BaseDirectory);
                if (packerProj == null)
                {
                    _console.Warn($"BringPacker executable not found beside '{AppContext.BaseDirectory}' and BringPacker.csproj not found in ancestor directories of '{projectRoot}'.");
                    return;
                }

                psi = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = projectRoot,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("run");
                psi.ArgumentList.Add("--project");
                psi.ArgumentList.Add(packerProj);
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("Release");
                psi.ArgumentList.Add("--");
            }

            psi.ArgumentList.Add("--input");
            psi.ArgumentList.Add(rawDir);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(outPack);

            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                _console.Error("Failed to start BringPacker process.");
                return;
            }

            _console.Info($"Started BringPacker: '{rawDir}' -> '{outPack}'.");
        }
        catch (Exception ex)
        {
            _console.Error($"Failed to run BringPacker: {ex.Message}");
        }
    }

    private static string? ResolvePackerInputDirectory(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return null;
        }

        string rawAssets = Path.Combine(projectRoot, "raw_assets");
        if (Directory.Exists(rawAssets))
        {
            return rawAssets;
        }

        string rootPackJson = Path.Combine(projectRoot, "pack.json");
        if (File.Exists(rootPackJson))
        {
            return projectRoot;
        }

        return null;
    }

    private static string? FindBringPackerProject(string startDir)
    {
        if (string.IsNullOrWhiteSpace(startDir))
        {
            return null;
        }

        try
        {
            DirectoryInfo? dir = new DirectoryInfo(Path.GetFullPath(startDir));
            for (int depth = 0; depth < 8 && dir != null; depth++)
            {
                string candidate = Path.Combine(dir.FullName, "tools", "BringPacker", "BringPacker.csproj");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return null;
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
    public static int RunHeadlessSelfTest()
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

                // P2-M3: Single-Undo on ImportTilemapFromFile + invalid/relative OpenDocumentFile safety
                string tmjFile = Path.Combine(tempDir, "single_undo_test.tmj");
                File.WriteAllBytes(tmjFile, sampleTiled.ToArray());
                int objsBeforeImport = levelWs.Doc.Objects.Count;
                int undoCursorBeforeImport = levelWs.Doc.Undo.Cursor;
                if (!levelWs.ImportTilemapFromFile(tmjFile, out _, out err))
                {
                    throw new InvalidOperationException($"ImportTilemapFromFile failed: {err}");
                }

                if (levelWs.Doc.Undo.Cursor != undoCursorBeforeImport + 1)
                {
                    throw new InvalidOperationException($"ImportTilemapFromFile committed multiple undo steps (before={undoCursorBeforeImport}, after={levelWs.Doc.Undo.Cursor}).");
                }

                if (!levelWs.TryUndo() || levelWs.Doc.Objects.Count != objsBeforeImport)
                {
                    throw new InvalidOperationException("Single Undo did not revert ImportTilemapFromFile cleanly.");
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
                        !ReferenceEquals(multiApp._pendingSaveAsQueue.Peek(), unsavedSlot2))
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
                initialProj.AssetsDir = FixedString256.From("assets");
                initialProj.RawAssetsDir = FixedString256.From("raw_assets");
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

                Console.WriteLine($"[BringEditor --headless] PASS: VFX+Look (particles={world.Particles.ParticleCount}), Level ({levelReload.Objects.Count} objs, {levelReload.Colliders.Count} cols, {levelReload.Markers.Count} markers + multi-scene additive verified), UI ({uiReload.Nodes.Count} nodes, hit={centerPick}), .bproj CLI/save & PlayController verified.");
                Console.WriteLine($"[BringEditor --headless] {ldtkSummary}");
                Console.WriteLine($"[BringEditor --headless] {tiledSummary}");
            }
            finally
            {
                levelWs.Dispose(ref world, ref alloc);
                uiWs.Dispose();
                if (world.Assets.MaxFonts > 0)
                {
                    AssetSystem.UnloadByBundle(ref world.Assets, stageAssets.PreviewBundle);
                }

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
