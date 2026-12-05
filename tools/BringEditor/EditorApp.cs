using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text;
using BringEditor.Core;
using BringEditor.ImGuiBackend;
using BringEditor.Workspaces;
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
    public string? OpenFile;
    public EditorWorkspaceKind InitialWorkspace = EditorWorkspaceKind.Level;
    public bool ExplicitWorkspace;
    public string? GameExePath;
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
    private readonly Dictionary<string, long> _recentInternalSaves = new(StringComparer.OrdinalIgnoreCase);

    // File modals
    private bool _openFileModal;
    private bool _saveAsModal;
    private string _modalFilePath = string.Empty;
    private string _saveAsTarget = "active"; // "active", "vfx", "look", "level", "ui"
    private string _lastWindowTitle = string.Empty;

    public EditorApp(EditorLaunchOptions options)
    {
        _options = options;
        _activeWorkspace = options.InitialWorkspace;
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
                title: "Bring Editor",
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

            if (!string.IsNullOrWhiteSpace(_options.OpenFile))
            {
                OpenDocumentFile(_options.OpenFile, ref world, ref alloc, projectRoot);
            }

            SwitchWorkspace(_activeWorkspace, ref world);

            // Start hot-reload watcher in interactive mode
            if (!captureMode && Directory.Exists(projectRoot))
            {
                watchPtr = alloc.Persistent.Alloc<AssetWatchState>(1, 64);
                AssetWatchSystem.Start(watchPtr, ref alloc.Persistent, maxWatches: 16, eventCapacity: 128, pollIntervalMs: 120, debounceMs: 80);
                _projectWatch = AssetWatchSystem.WatchDirectory(watchPtr, projectRoot, ".json", recursive: true);
            }

            _console.Info($"Bring Editor initialized. Project: '{projectRoot}'.");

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
            if (watchPtr != null)
            {
                if (_projectWatch.IsValid)
                {
                    AssetWatchSystem.Unwatch(watchPtr, _projectWatch);
                    _projectWatch = AssetWatchHandle.Invalid;
                }

                AssetWatchSystem.Stop(watchPtr);
            }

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
                    _levelWorkspace.Doc.NewDefault();
                    _levelWorkspace.MarkSceneDirty();
                    SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                    _console.Info("Created new Level document.");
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
                    _modalFilePath = projectRoot;
                    _openFileModal = true;
                }

                if (ImGui.MenuItem("Save", "Ctrl+S"))
                {
                    SaveActiveDocument();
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
                if (ImGui.MenuItem("Launch Game"))
                {
                    LaunchTargetGame(projectRoot);
                }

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

            ImGui.Separator();
            ImGuiFieldHelpers.TextDisabledUnformatted(GetActiveDocumentBanner());

            ImGui.EndMainMenuBar();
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
            _levelWorkspace.DrawHierarchyPanel(_console);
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
            _levelWorkspace.DrawInspectorPanel(ref world);
        }
        else
        {
            _uiWorkspace.DrawInspectorPanel();
        }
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
        ImGuiIOPtr io = ImGui.GetIO();
        bool ctrl = io.KeyCtrl;
        bool uiPreviewActive = _activeWorkspace == EditorWorkspaceKind.Ui && _uiWorkspace.InteractivePreview;
        bool suppressDeleteDuplicate = io.WantTextInput ||
            _uiWorkspace.WantsOsTextInput ||
            (uiPreviewActive && _lastViewportHovered);

        if (ctrl && ImGui.IsKeyPressed(ImGuiKey.S))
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
            if (string.IsNullOrEmpty(_levelWorkspace.Doc.FilePath))
            {
                BeginSaveAs("level", _assetBrowser.ProjectRoot);
            }
            else if (_levelWorkspace.Doc.Save(out err))
            {
                RecordInternalSave(_levelWorkspace.Doc.FilePath);
                _console.Info($"Saved Level: '{_levelWorkspace.Doc.FilePath}'");
            }
            else
            {
                _console.Error($"Save Level failed: {err}");
            }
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

    private void BeginSaveAs(string target, string projectRoot)
    {
        _saveAsTarget = target;
        string defaultFile = target switch
        {
            "vfx" => _vfxWorkspace.VfxDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.VfxDoc.DisplayName),
            "look" => _vfxWorkspace.LookDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.LookDoc.DisplayName),
            "level" => _levelWorkspace.Doc.FilePath ?? Path.Combine(projectRoot, _levelWorkspace.Doc.DisplayName),
            "ui" => _uiWorkspace.Doc.FilePath ?? Path.Combine(projectRoot, _uiWorkspace.Doc.DisplayName),
            _ => _activeWorkspace switch
            {
                EditorWorkspaceKind.VfxLook => _vfxWorkspace.IsLookTabActive
                    ? (_vfxWorkspace.LookDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.LookDoc.DisplayName))
                    : (_vfxWorkspace.VfxDoc.FilePath ?? Path.Combine(projectRoot, _vfxWorkspace.VfxDoc.DisplayName)),
                EditorWorkspaceKind.Level => _levelWorkspace.Doc.FilePath ?? Path.Combine(projectRoot, _levelWorkspace.Doc.DisplayName),
                _ => _uiWorkspace.Doc.FilePath ?? Path.Combine(projectRoot, _uiWorkspace.Doc.DisplayName),
            },
        };
        _modalFilePath = defaultFile;
        _saveAsModal = true;
    }

    private void ReloadActiveDocument(ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        string? path = _activeWorkspace switch
        {
            EditorWorkspaceKind.VfxLook => _vfxWorkspace.IsLookTabActive
                ? (_vfxWorkspace.LookDoc.FilePath ?? _vfxWorkspace.VfxDoc.FilePath)
                : (_vfxWorkspace.VfxDoc.FilePath ?? _vfxWorkspace.LookDoc.FilePath),
            EditorWorkspaceKind.Level => _levelWorkspace.Doc.FilePath,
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

    internal void OpenDocumentFile(string path, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        if (!TryResolveDocumentFilePath(projectRoot, path, out string full, out string pathErr))
        {
            _console.Error(pathErr);
            return;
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
            }
            else
            {
                _console.Error($"Failed to open VFX preset: {err}");
            }
        }
        else if (full.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
            if (_vfxWorkspace.LookDoc.TryLoadFromFile(full, out string err))
            {
                _vfxWorkspace.SelectLookTab();
                SwitchWorkspace(EditorWorkspaceKind.VfxLook, ref world);
                _console.Info($"Opened Look preset: '{full}'");
            }
            else
            {
                _console.Error($"Failed to open Look preset: {err}");
            }
        }
        else if (full.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
                 full.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
        {
            if (_levelWorkspace.Doc.TryLoadFromFile(full, out string err))
            {
                _levelWorkspace.MarkSceneDirty();
                SwitchWorkspace(EditorWorkspaceKind.Level, ref world);
                _console.Info($"Opened Level: '{full}'");
            }
            else
            {
                _console.Error($"Failed to open Level: {err}");
            }
        }
        else if (full.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase))
        {
            if (_uiWorkspace.Doc.TryLoadFromFile(full, out string err))
            {
                _uiWorkspace.MarkLayoutDirty();
                SwitchWorkspace(EditorWorkspaceKind.Ui, ref world);
                _console.Info($"Opened UI Layout: '{full}'");
            }
            else
            {
                _console.Error($"Failed to open UI Layout: {err}");
            }
        }
        else
        {
            _console.Warn($"Unsupported authoring file extension: '{full}'.");
        }
    }

    private void HandleAssetBrowserAction(AssetBrowserAction action, ref EngineWorld world, ref EngineAllocators alloc, string projectRoot)
    {
        switch (action.Kind)
        {
            case AssetBrowserActionKind.OpenDocument:
                OpenDocumentFile(action.Item.FullPath, ref world, ref alloc, projectRoot);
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
            ImGui.TextUnformatted("Path (.vfx.json, .look.json, .blevel.json, .ui.json):");
            ImGui.SetNextItemWidth(440f);
            ImGui.InputText("##OpenPath", ref _modalFilePath, 260);
            if (ImGui.Button("Open"))
            {
                OpenDocumentFile(_modalFilePath, ref world, ref alloc, projectRoot);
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
            ImGui.TextUnformatted("Output file path:");
            ImGui.SetNextItemWidth(440f);
            ImGui.InputText("##SavePath", ref _modalFilePath, 260);
            if (ImGui.Button("Save"))
            {
                string err;
                bool ok;
                string? savedPath = null;
                string target = _saveAsTarget == "active"
                    ? (_activeWorkspace == EditorWorkspaceKind.VfxLook
                        ? (_vfxWorkspace.IsLookTabActive ? "look" : "vfx")
                        : (_activeWorkspace == EditorWorkspaceKind.Level ? "level" : "ui"))
                    : _saveAsTarget;

                if (target == "vfx")
                {
                    ok = _vfxWorkspace.VfxDoc.SaveAs(_modalFilePath, out err);
                    savedPath = _vfxWorkspace.VfxDoc.FilePath;
                }
                else if (target == "look")
                {
                    ok = _vfxWorkspace.LookDoc.SaveAs(_modalFilePath, out err);
                    savedPath = _vfxWorkspace.LookDoc.FilePath;
                }
                else if (target == "level")
                {
                    ok = _levelWorkspace.Doc.SaveAs(_modalFilePath, out err);
                    savedPath = _levelWorkspace.Doc.FilePath;
                }
                else
                {
                    ok = _uiWorkspace.Doc.SaveAs(_modalFilePath, out err);
                    savedPath = _uiWorkspace.Doc.FilePath;
                }

                if (ok)
                {
                    RecordInternalSave(savedPath ?? _modalFilePath);
                    _console.Info($"Saved '{_modalFilePath}'.");
                    _assetBrowser.Refresh();
                    ImGui.CloseCurrentPopup();
                }
                else
                {
                    _console.Error($"Save failed: {err}");
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
            {
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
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
        }

        if (changedAny)
        {
            _stageAssets.ClearFailedCache();
            _assetBrowser.Refresh();
        }
    }

    private void LaunchTargetGame(string projectRoot)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_options.GameExePath) && File.Exists(_options.GameExePath))
            {
                string fullExe = Path.GetFullPath(_options.GameExePath);
                var exePsi = new ProcessStartInfo(fullExe)
                {
                    WorkingDirectory = Path.GetDirectoryName(fullExe) ?? projectRoot,
                    UseShellExecute = false,
                };
                using Process? proc = Process.Start(exePsi);
                if (proc == null)
                {
                    _console.Error($"Failed to launch game: '{fullExe}'.");
                    return;
                }

                _console.Info($"Launched game: '{fullExe}'");
                return;
            }

            string showcaseProj = Path.Combine(projectRoot, "src", "ShowcaseGame", "ShowcaseGame.csproj");
            if (!File.Exists(showcaseProj))
            {
                string directProj = Path.Combine(projectRoot, "ShowcaseGame.csproj");
                if (File.Exists(directProj))
                {
                    showcaseProj = directProj;
                }
            }

            if (File.Exists(showcaseProj))
            {
                var psi = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = projectRoot,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("run");
                psi.ArgumentList.Add("--project");
                psi.ArgumentList.Add(showcaseProj);
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("Release");
                using Process? proc = Process.Start(psi);
                if (proc == null)
                {
                    _console.Error($"Failed to launch ShowcaseGame via '{showcaseProj}'.");
                    return;
                }

                _console.Info($"Launched ShowcaseGame via '{showcaseProj}'.");
                return;
            }

            _console.Warn("No game executable found. Pass --game-exe <path> or open a workspace with ShowcaseGame.");
        }
        catch (Exception ex)
        {
            _console.Error($"Failed to launch game: {ex.Message}");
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
            $"Level: {_levelWorkspace.Doc.DisplayName}{(_levelWorkspace.Doc.IsDirty ? "*" : "")}",
        _ =>
            $"UI: {_uiWorkspace.Doc.DisplayName}{(_uiWorkspace.Doc.IsDirty ? "*" : "")}",
    };

    private void UpdateWindowTitle(ref PlatformWindow win)
    {
        string title = $"Bring Editor — {GetActiveDocumentBanner()}";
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

                Console.WriteLine($"[BringEditor --headless] PASS: VFX+Look (particles={world.Particles.ParticleCount}), Level ({levelReload.Objects.Count} objs, {levelReload.Colliders.Count} cols, {levelReload.Markers.Count} markers), UI ({uiReload.Nodes.Count} nodes, hit={centerPick}).");
                Console.WriteLine($"[BringEditor --headless] {ldtkSummary}");
                Console.WriteLine($"[BringEditor --headless] {tiledSummary}");
            }
            finally
            {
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
}
