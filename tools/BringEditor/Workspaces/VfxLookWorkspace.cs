using System;
using System.Collections.Generic;
using System.Numerics;
using BringEditor.Core;
using BringEditor.UI;
using BringEngine.Assets;
using BringEngine.Assets.Data;
using BringEngine.Assets.Gltf;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;

namespace BringEditor.Workspaces;

/// <summary>
/// Workspace 1 — Live VFX Particle Emitter &amp; Look-Dev (SceneLighting + PostFxSettings) Studio.
/// </summary>
public sealed unsafe class VfxLookWorkspace
{
    public const uint StageLayerMask = 1u << 28;

    private static readonly string[] s_shapeNames = { "Point", "Sphere", "Box", "Cone", "CircleXZ" };
    private static readonly string[] s_blendNames = { "Alpha", "Additive" };
    private static readonly string[] s_flipbookNames = { "OverLifetime", "Loop", "Hold", "PingPong", "RandomStatic" };
    private static readonly string[] s_toneMapNames = { "ACES Filmic", "Reinhard", "None" };
    private static readonly string[] s_shadowSizeLabels = { "512", "1024", "2048", "4096" };
    private static readonly uint[] s_shadowSizeValues = { 512u, 1024u, 2048u, 4096u };

    public readonly VfxDocument VfxDoc = new();
    public readonly LookDocument LookDoc = new();

    private SceneId _stageScene;
    private CameraHandle _camera;
    private EmitterHandle _emitter;
    private EntityId _floorEntity;
    private EntityId _pillarEntity;
    private EntityId _sphereEntity;
    private EntityId _crystalEntity;

    private float _orbitYaw = 0.62f;
    private float _orbitPitch = 0.42f;
    private float _orbitDistance = 7.2f;
    private Vec3 _orbitTarget = new Vec3(0f, 1.1f, 0f);

    private bool _playing = true;
    private bool _showFloor = true;
    private bool _showProps = true;
    private bool _showGrid = true;
    private bool _showEmitterShape = true;
    private VfxBackdropPreset _backdrop = VfxBackdropPreset.StudioDark;
    private bool _stageBuilt;
    private bool _isActive;
    private bool _assetsDirty;
    private bool _pendingSyncEmitter;
    private bool _pendingRespawnEmitter;
    private int _pendingBurstCount;
    private int _activeInspectorTab; // 0 = VFX, 1 = Lighting, 2 = Post-FX
    private int _pendingInspectorTab = -1;

    public CameraHandle Camera => _camera;

    public EmitterHandle Emitter => _emitter;

    public bool AssetsDirty => _assetsDirty;

    public int ActiveInspectorTab => _activeInspectorTab;

    public bool IsLookTabActive => _activeInspectorTab != 0;

    public VfxBackdropPreset Backdrop
    {
        get => _backdrop;
        set => _backdrop = value;
    }

    public string GetCurrentSelectionSummary()
    {
        return _activeInspectorTab switch
        {
            1 => $"Lighting ({LookDoc.DisplayName})",
            2 => $"Post-FX ({LookDoc.DisplayName})",
            _ => $"VFX ({VfxDoc.DisplayName})",
        };
    }

    public bool TryGetCurrentSelectionEntry(out EditorSelectionHistoryEntry entry)
    {
        entry = new EditorSelectionHistoryEntry(
            key: $"vfx:{_activeInspectorTab}",
            label: GetCurrentSelectionSummary(),
            workspace: 0,
            kind: _activeInspectorTab,
            index: _activeInspectorTab,
            subIndex: 0);
        return true;
    }

    public bool TrySelectByHistoryEntry(in EditorSelectionHistoryEntry entry)
    {
        if ((uint)entry.Kind > 2u)
        {
            return false;
        }

        _activeInspectorTab = entry.Kind;
        _pendingInspectorTab = entry.Kind;
        return true;
    }

    public void ResetOrbitCamera()
    {
        _orbitYaw = 0.62f;
        _orbitPitch = 0.42f;
        _orbitDistance = 7.2f;
        _orbitTarget = new Vec3(0f, 1.1f, 0f);
    }

    public void ApplyCameraOrientationSnap(CameraOrientationSnap snap)
    {
        switch (snap)
        {
            case CameraOrientationSnap.PosX:
                _orbitYaw = DetMath.HalfPi;
                _orbitPitch = 0f;
                break;

            case CameraOrientationSnap.NegX:
                _orbitYaw = -DetMath.HalfPi;
                _orbitPitch = 0f;
                break;

            case CameraOrientationSnap.PosY:
                _orbitYaw = 0f;
                _orbitPitch = 1.44f;
                break;

            case CameraOrientationSnap.NegY:
                _orbitYaw = 0f;
                _orbitPitch = -1.34f;
                break;

            case CameraOrientationSnap.PosZ:
                _orbitYaw = 0f;
                _orbitPitch = 0f;
                break;

            case CameraOrientationSnap.NegZ:
                _orbitYaw = DetMath.Pi;
                _orbitPitch = 0f;
                break;

            case CameraOrientationSnap.Reset:
                ResetOrbitCamera();
                break;
        }
    }

    public void MarkAssetsDirty()
    {
        _assetsDirty = true;
    }

    public void EnsureAssetsSynced(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (_pendingRespawnEmitter)
        {
            _pendingRespawnEmitter = false;
            _pendingSyncEmitter = false;
            _assetsDirty = false;
            SpawnActiveEmitter(ref world, projectRoot, ref alloc, stageAssets);
        }
        else if (_assetsDirty || _pendingSyncEmitter)
        {
            _assetsDirty = false;
            _pendingSyncEmitter = false;
            SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
        }

        if (_pendingBurstCount > 0)
        {
            int burst = _pendingBurstCount;
            _pendingBurstCount = 0;
            if (_emitter.IsValid)
            {
                ParticleSystem.Burst(ref world.Particles, _emitter, burst);
            }
        }
    }

    public void Dispose(ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (_stageBuilt && _stageScene.IsValid)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _stageScene, ref alloc.Scratch);
            _stageBuilt = false;
        }
        else if (_emitter.IsValid)
        {
            ParticleSystem.DestroyEmitter(ref world.Particles, _emitter);
        }

        _emitter = EmitterHandle.Invalid;
        _camera = CameraHandle.Invalid;
        _floorEntity = EntityId.Invalid;
        _pillarEntity = EntityId.Invalid;
        _sphereEntity = EntityId.Invalid;
        _crystalEntity = EntityId.Invalid;
        _isActive = false;
        _assetsDirty = false;
    }

    public void SelectVfxTab()
    {
        _activeInspectorTab = 0;
        _pendingInspectorTab = 0;
    }

    public void SelectLookTab()
    {
        _activeInspectorTab = 1;
        _pendingInspectorTab = 1;
    }

    public void SelectPostFxTab()
    {
        _activeInspectorTab = 2;
        _pendingInspectorTab = 2;
    }

    public bool IsPlaying
    {
        get => _playing;
        set
        {
            if (_playing != value)
            {
                _playing = value;
                _pendingSyncEmitter = true;
            }
        }
    }

    internal EmitterHandle EmitterForTest => _emitter;

    public void PrepareStepFrame(ref EngineWorld world)
    {
        if (_emitter.IsValid && _isActive && VfxDoc.Preset.Enabled != 0)
        {
            ParticleSystem.SetEmitterEnabled(ref world.Particles, _emitter, enabled: true);
            _pendingSyncEmitter = true;
        }
    }

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        _stageScene = SceneId.Create(1u, 1u);
        RebuildStage(ref world, ref alloc, stageAssets);
    }

    public void SetActive(ref EngineWorld world, bool active)
    {
        _isActive = active;
        if (_camera.IsValid)
        {
            CameraSystem.SetEnabled(ref world.Cameras, _camera, active);
        }

        if (_emitter.IsValid)
        {
            ParticleSystem.SetEmitterEnabled(ref world.Particles, _emitter, active && _playing && VfxDoc.Preset.Enabled != 0);
        }

        SyncPropVisibility(ref world);
    }

    public void RebuildStage(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (_stageBuilt)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _stageScene, ref alloc.Scratch);
        }

        _camera = CameraSystem.CreatePerspective(
            ref world.Cameras,
            ComputeCameraPosition(),
            _orbitTarget,
            fovYDeg: 52f,
            nearPlane: 0.1f,
            farPlane: 160f,
            ownerScene: _stageScene,
            depthOrder: 0,
            layerMask: StageLayerMask);

        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam != null)
        {
            cam->ClearColor = new ColorF(0.05f, 0.07f, 0.11f, 1f);
        }

        // 1. Procedural checker floor
        _floorEntity = EntitySystem.Spawn(ref world.Entities, _stageScene);
        TransformSystem.Add(ref world.Transforms, _floorEntity, Vec3.Zero, Quat.Identity, Vec3.One);
        RenderComponentSystem.AddMeshRenderer(
            ref world.RenderComponents,
            _floorEntity,
            stageAssets.FloorMesh,
            stageAssets.FloorMaterial,
            _stageScene,
            ColorF.White,
            layerMask: StageLayerMask);
        if (world.RenderComponents.MeshRendererCount > 0)
        {
            ref MeshRendererData floorMr = ref world.RenderComponents.MeshRenderers[world.RenderComponents.MeshRendererCount - 1];
            floorMr.Visible = (byte)(_showFloor ? 1 : 0);
            floorMr.CastShadow = 0;
        }

        // 2. Reference PBR props (pillar, smooth sphere, emissive crystal)
        _pillarEntity = GltfLoader.Instantiate(
            ref world,
            ref alloc.Scratch,
            stageAssets.PillarGltf,
            new Vec3(-2.3f, 1.2f, -1.6f),
            Quat.FromAxisAngle(Vec3.UnitY, 0.35f),
            Vec3.One,
            _stageScene,
            new ColorF(0.85f, 0.90f, 0.96f, 1f),
            layerMask: StageLayerMask);

        _sphereEntity = GltfLoader.Instantiate(
            ref world,
            ref alloc.Scratch,
            stageAssets.SphereGltf,
            new Vec3(2.1f, 0.65f, -1.1f),
            Quat.Identity,
            Vec3.One,
            _stageScene,
            new ColorF(0.92f, 0.45f, 0.32f, 1f),
            layerMask: StageLayerMask);

        _crystalEntity = GltfLoader.Instantiate(
            ref world,
            ref alloc.Scratch,
            stageAssets.CrystalGltf,
            new Vec3(2.2f, 0.0f, 1.8f),
            Quat.FromAxisAngle(Vec3.UnitY, -0.5f),
            new Vec3(0.85f, 0.85f, 0.85f),
            _stageScene,
            new ColorF(0.35f, 0.88f, 1.0f, 1f),
            layerMask: StageLayerMask);

        // 3. Live Particle Emitter at stage origin (y=0.35)
        SpawnActiveEmitter(ref world, stageAssets);
        SyncPropVisibility(ref world);
        _stageBuilt = true;
    }

    public void SpawnActiveEmitter(ref EngineWorld world, PreviewStageAssets stageAssets)
    {
        if (_emitter.IsValid)
        {
            ParticleSystem.DestroyEmitter(ref world.Particles, _emitter);
            _emitter = EmitterHandle.Invalid;
        }

        VfxPresetData eff = VfxDoc.Preset;
        eff.LayerMask = StageLayerMask;
        if (eff.TextureName.Length == 0 && eff.SpriteRegionName.Length == 0)
        {
            eff.TextureName = FixedString256.From(PreviewStageAssets.GlowTextureName);
        }

        if (!_playing)
        {
            eff.Enabled = 0;
        }

        _emitter = VfxDataSystem.SpawnEmitter(ref world, in eff, new Vec3(0f, 0.35f, 0f), _stageScene);
        _ = stageAssets;
    }

    public void SpawnActiveEmitter(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        _assetsDirty = false;
        EnsureVfxPresetAssetsLoaded(projectRoot, ref world, ref alloc, stageAssets);
        SpawnActiveEmitter(ref world, stageAssets);
    }

    public void SyncEmitterLive(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        _assetsDirty = false;
        EnsureVfxPresetAssetsLoaded(projectRoot, ref world, ref alloc, stageAssets);

        if (!_emitter.IsValid)
        {
            SpawnActiveEmitter(ref world, stageAssets);
            return;
        }

        VfxPresetData eff = VfxDoc.Preset;
        eff.LayerMask = StageLayerMask;
        if (eff.TextureName.Length == 0 && eff.SpriteRegionName.Length == 0)
        {
            eff.TextureName = FixedString256.From(PreviewStageAssets.GlowTextureName);
        }

        if (!_playing)
        {
            eff.Enabled = 0;
        }

        VfxDataSystem.ApplyToEmitter(ref world, _emitter, in eff);
    }

    private void EnsureVfxPresetAssetsLoaded(string projectRoot, ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (VfxDoc.Preset.SpriteRegionName.Length > 0)
        {
            stageAssets.TryEnsureProjectSpriteRegionLoaded(projectRoot, VfxDoc.Preset.SpriteRegionName.ToString(), ref world, ref alloc);
        }

        if (VfxDoc.Preset.TextureName.Length > 0)
        {
            stageAssets.TryEnsureProjectTextureLoaded(projectRoot, VfxDoc.Preset.TextureName.ToString(), ref world, ref alloc);
        }
    }

    public void GetActiveLightingAndPostFx(GpuContext* gpu, out SceneLighting lighting, out PostFxSettings postFx)
    {
        LookDataSystem.ApplyTo(in LookDoc.Preset, gpu, out lighting, out postFx);
    }

    public void StepCamera(ref EngineWorld world)
    {
        CameraSystem.SetPositionAndTarget(ref world.Cameras, _camera, ComputeCameraPosition(), _orbitTarget);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam != null)
        {
            cam->ClearColor = EditorViewportOverlays.GetVfxBackdropClearColor(_backdrop);
        }

        SyncPropVisibility(ref world);
    }

    public void HandleViewportCameraInput(bool viewportHovered)
    {
        bool effectiveHovered = viewportHovered &&
            !EditorViewportOverlays.IsPointOverOverlay(ImGui.GetMousePos()) &&
            !EditorViewportOverlays.IsAnyOverlayActive;
        if (!effectiveHovered)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        bool orbitDrag = ImGui.IsMouseDragging(ImGuiMouseButton.Right) ||
                         (io.KeyAlt && ImGui.IsMouseDragging(ImGuiMouseButton.Left));
        if (orbitDrag)
        {
            Vector2 delta = io.MouseDelta;
            _orbitYaw -= delta.X * 0.0075f;
            _orbitPitch = Math.Clamp(_orbitPitch + delta.Y * 0.0075f, -1.35f, 1.45f);
        }

        if (ImGui.IsMouseDragging(ImGuiMouseButton.Middle))
        {
            Vector2 delta = io.MouseDelta;
            float panSpeed = _orbitDistance * 0.0018f;
            Vec3 right = new Vec3(DetMath.Cos(_orbitYaw), 0f, -DetMath.Sin(_orbitYaw));
            _orbitTarget -= right * (delta.X * panSpeed);
            _orbitTarget.Y += delta.Y * panSpeed;
        }

        if (MathF.Abs(io.MouseWheel) > 1e-4f)
        {
            _orbitDistance = Math.Clamp(_orbitDistance * MathF.Pow(0.88f, io.MouseWheel), 1.5f, 32f);
        }

        if (ImGui.IsKeyPressed(ImGuiKey.F) && !io.WantTextInput)
        {
            ResetOrbitCamera();
        }
    }

    public void DrawViewportOverlay(in EngineWorld world, Vector2 vpMin, Vector2 vpSize)
    {
        VfxOverlayResult ovResult = DrawViewportOverlayCore(in world, vpMin, vpSize);

        if (ovResult.PlayPauseToggled)
        {
            _pendingSyncEmitter = true;
        }

        if (ovResult.BurstClicked)
        {
            _pendingBurstCount += 24;
        }

        if (ovResult.ResetSimClicked)
        {
            _pendingRespawnEmitter = true;
        }
    }

    public void DrawViewportOverlay(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog log,
        Vector2 vpMin,
        Vector2 vpSize)
    {
        _ = log;
        VfxOverlayResult ovResult = DrawViewportOverlayCore(in world, vpMin, vpSize);

        if (ovResult.PlayPauseToggled)
        {
            SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
        }

        if (ovResult.BurstClicked && _emitter.IsValid)
        {
            ParticleSystem.Burst(ref world.Particles, _emitter, 24);
        }

        if (ovResult.ResetSimClicked)
        {
            SpawnActiveEmitter(ref world, projectRoot, ref alloc, stageAssets);
        }
    }

    private VfxOverlayResult DrawViewportOverlayCore(in EngineWorld world, Vector2 vpMin, Vector2 vpSize)
    {
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam == null)
        {
            return default;
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(vpMin, vpMin + vpSize, true);

        if (_showGrid)
        {
            ViewportGizmos.DrawGroundGrid(draw, in cam->ViewProjMatrix, vpMin, vpSize, halfExtent: 8, spacing: 1f);
        }

        if (_showEmitterShape)
        {
            ViewportGizmos.DrawEmitterShape(draw, in cam->ViewProjMatrix, vpMin, vpSize, new Vec3(0f, 0.35f, 0f), in VfxDoc.Preset);
        }

        // Visualize active point lights from LookDoc
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos0, LookDoc.Preset.Lighting.PointLightColor0, "L0");
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos1, LookDoc.Preset.Lighting.PointLightColor1, "L1");
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos2, LookDoc.Preset.Lighting.PointLightColor2, "L2");
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos3, LookDoc.Preset.Lighting.PointLightColor3, "L3");

        draw.PopClipRect();

        string simState = _playing ? "Playing" : "Paused";
        VfxOverlayState ovState = new()
        {
            IsPlaying = _playing,
            ShowGrid = _showGrid,
            ShowEmitterShape = _showEmitterShape,
            ShowFloor = _showFloor,
            ShowProps = _showProps,
            Backdrop = _backdrop,
            LiveParticleCount = world.Particles.ParticleCount,
            StatsText = $"{EditorIcons.Sparkles}  {world.Particles.ParticleCount} particles · {simState} · RMB/Alt+LMB Orbit · F Reset",
            StatsAccentDot = _playing ? EditorTheme.Success : EditorTheme.Warning,
            ViewMatrix = cam->ViewMatrix,
        };

        VfxOverlayResult ovResult = EditorViewportOverlays.DrawVfxOverlays(
            vpMin,
            vpSize,
            ref EditorPreferencesSystem.Current.Overlays,
            ref ovState);

        if (ovResult.PlayPauseToggled)
        {
            IsPlaying = ovState.IsPlaying;
        }

        if (ovResult.GridChanged)
        {
            _showGrid = ovState.ShowGrid;
        }

        if (ovResult.EmitterShapeChanged)
        {
            _showEmitterShape = ovState.ShowEmitterShape;
        }

        if (ovResult.FloorChanged)
        {
            _showFloor = ovState.ShowFloor;
        }

        if (ovResult.PropsChanged)
        {
            _showProps = ovState.ShowProps;
        }

        if (ovResult.BackdropChanged)
        {
            _backdrop = ovState.Backdrop;
        }

        if (ovResult.ResetCameraClicked)
        {
            ResetOrbitCamera();
        }

        if (ovResult.OrientationSnap != CameraOrientationSnap.None)
        {
            ApplyCameraOrientationSnap(ovResult.OrientationSnap);
        }

        if (ovResult.PreferencesChanged && EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
        }

        return ovResult;
    }

    public void DrawViewportToolbar(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets, EditorConsoleLog log)
    {
        _ = projectRoot;
        _ = alloc;
        _ = stageAssets;
        _ = log;

        // Backward-compatible minimal context strip while Wave 3 removes ##ViewportHeaderBar from EditorApp.
        // All interactive VFX simulation and display controls live inside EditorViewportOverlays over the viewport canvas.
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        string status = _playing ? "Playing" : "Paused";
        ImGui.TextUnformatted($"{EditorIcons.Sparkles}  VFX & Look Stage  ·  {status}  ·  {world.Particles.ParticleCount} particles");
        ImGui.PopStyleColor();

        string ovBtnLabel = $"Overlays {EditorIcons.ChevronDown}";
        float ovBtnW = ImGui.CalcTextSize(EditorIcons.SlidersHorizontal + " " + ovBtnLabel).X + 20f;
        float rightX = ImGui.GetWindowWidth() - ovBtnW - 8f;
        if (rightX > ImGui.GetCursorPosX() + 12f)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(rightX);
            if (EditorUi.ToolbarButton("VfxHeaderOvMenu", EditorIcons.SlidersHorizontal, ovBtnLabel, "Configure floating viewport overlays (`)", height: 22f))
            {
                EditorViewportOverlays.OpenOverlaysMenu();
            }
        }
    }

    public void DrawHierarchyPanel(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets, EditorConsoleLog log)
    {
        bool dummyOpen = true;
        DrawHierarchyPanelCore(ref world, projectRoot, ref alloc, stageAssets, log, useClosable: false, ref dummyOpen, ImGuiWindowFlags.None);
    }

    public void DrawHierarchyPanel(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog log,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return;
        }

        DrawHierarchyPanelCore(ref world, projectRoot, ref alloc, stageAssets, log, useClosable: true, ref isOpen, extraWindowFlags);
    }

    private void DrawHierarchyPanelCore(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog log,
        bool useClosable,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags)
    {
        bool windowOpen = useClosable
            ? ImGui.Begin(EditorPanels.Hierarchy, ref isOpen, extraWindowFlags)
            : ImGui.Begin(EditorPanels.Hierarchy, extraWindowFlags);
        if (!windowOpen)
        {
            ImGui.End();
            return;
        }

        // Active Stage summary card
        string vfxStem = VfxDoc.DisplayName.Replace(".vfx.json", string.Empty, StringComparison.OrdinalIgnoreCase);
        string lookStem = LookDoc.DisplayName.Replace(".look.json", string.Empty, StringComparison.OrdinalIgnoreCase);
        EditorUi.DrawInspectorHeader(
            EditorIcons.Sparkles,
            EditorTheme.KindVfx,
            "VFX & Look Stage",
            $"{world.Particles.ParticleCount} Live",
            _playing ? EditorTheme.Success : EditorTheme.Warning,
            $"{vfxStem}{(VfxDoc.IsDirty ? "*" : "")}  ·  {lookStem}{(LookDoc.IsDirty ? "*" : "")}");

        if (EditorUi.BeginSection("VfxStarterPresets", EditorIcons.Flame, "VFX Starter Presets", defaultOpen: true))
        {
            if (EditorUi.PresetCardButton("PresetSparks", EditorIcons.Sparkles, new Vector4(1.00f, 0.78f, 0.28f, 1f), "Golden Sparks", "Bright additive embers with gravity"))
            {
                ApplyVfxTemplate("sparks", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Golden Sparks");
            }

            if (EditorUi.PresetCardButton("PresetFire", EditorIcons.Flame, new Vector4(1.00f, 0.45f, 0.22f, 1f), "Campfire Plume", "Rising warm flame & buoyant heat"))
            {
                ApplyVfxTemplate("fire", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Campfire Plume");
            }

            if (EditorUi.PresetCardButton("PresetSmoke", EditorIcons.Cloud, new Vector4(0.64f, 0.70f, 0.78f, 1f), "Soft Smoke", "Alpha-blended expanding drift plume"))
            {
                ApplyVfxTemplate("smoke", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Soft Smoke");
            }

            if (EditorUi.PresetCardButton("PresetNova", EditorIcons.Zap, new Vector4(0.45f, 0.65f, 1.00f, 1f), "Arcane Nova", "Radial energy burst with HDR glow"))
            {
                ApplyVfxTemplate("nova", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Arcane Nova");
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("LookDevPresets", EditorIcons.Sun, "Look-Dev Presets", defaultOpen: true))
        {
            if (EditorUi.PresetCardButton("LookDaylight", EditorIcons.Sun, new Vector4(0.98f, 0.86f, 0.42f, 1f), "Studio Daylight", "Crisp directional sun & neutral shadows"))
            {
                ApplyLookTemplate("daylight");
                log.Info("Applied Look preset: Studio Daylight");
            }

            if (EditorUi.PresetCardButton("LookSunset", EditorIcons.Palette, new Vector4(0.98f, 0.56f, 0.30f, 1f), "Warm Sunset", "Golden-hour grazing light & warm fog"))
            {
                ApplyLookTemplate("sunset");
                log.Info("Applied Look preset: Warm Sunset");
            }

            if (EditorUi.PresetCardButton("LookNeon", EditorIcons.Moon, new Vector4(0.54f, 0.48f, 1.00f, 1f), "Neon Bloom Night", "Moody rim lighting & strong HDR bloom"))
            {
                ApplyLookTemplate("neon");
                log.Info("Applied Look preset: Neon Bloom Night");
            }

            EditorUi.EndSection();
        }

        ImGui.End();
    }

    public void DrawInspectorPanel(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        AssetBrowserPanel? assetBrowser = null)
    {
        bool dummyOpen = true;
        DrawInspectorPanelCore(ref world, projectRoot, ref alloc, stageAssets, assetBrowser, useClosable: false, ref dummyOpen, ImGuiWindowFlags.None);
    }

    public void DrawInspectorPanel(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        ref bool isOpen,
        AssetBrowserPanel? assetBrowser = null,
        ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return;
        }

        DrawInspectorPanelCore(ref world, projectRoot, ref alloc, stageAssets, assetBrowser, useClosable: true, ref isOpen, extraWindowFlags);
    }

    private void DrawInspectorPanelCore(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        AssetBrowserPanel? assetBrowser,
        bool useClosable,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags)
    {
        bool windowOpen = useClosable
            ? ImGui.Begin(EditorPanels.Inspector, ref isOpen, extraWindowFlags)
            : ImGui.Begin(EditorPanels.Inspector, extraWindowFlags);
        if (!windowOpen)
        {
            ImGui.End();
            return;
        }

        if (_pendingInspectorTab >= 0 && _pendingInspectorTab <= 2)
        {
            _activeInspectorTab = _pendingInspectorTab;
            _pendingInspectorTab = -1;
        }

        // Crisp Unity 7 segmented sub-tab bar (VFX | Lighting | Post-FX) with unmistakable active accent overline & fill
        DrawInspectorSubTabBar();
        ImGui.Dummy(new Vector2(0f, 4f));

        // Crisp frame border contrast so unchecked checkboxes and sliders read clearly on dark & light themes
        Vector4 crispControlBorder = EditorTheme.IsLightTheme
            ? EditorTheme.BorderSubtle
            : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.78f);
        ImGui.PushStyleColor(ImGuiCol.Border, crispControlBorder);

        if (_activeInspectorTab == 0)
        {
            DrawVfxInspector(ref world, projectRoot, ref alloc, stageAssets, assetBrowser);
        }
        else if (_activeInspectorTab == 1)
        {
            DrawLightingInspector();
        }
        else
        {
            DrawPostFxInspector(assetBrowser);
        }

        ImGui.PopStyleColor();
        ImGui.End();
    }

    private void DrawInspectorSubTabBar()
    {
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        float tabH = MathF.Round(28f * EditorTheme.ActiveScale);
        float tabW = MathF.Floor(availW / 3f);
        float rounding = MathF.Max(3f, ImGui.GetStyle().FrameRounding);

        Vector2 barMin = ImGui.GetCursorScreenPos();
        Vector2 barMax = new(barMin.X + availW, barMin.Y + tabH);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();

        // Recessed segmented pill trough behind tabs
        draw.AddRectFilled(barMin, barMax, EditorTheme.ColorU32(EditorTheme.BgSubPanel), rounding);
        draw.AddRect(barMin, barMax, EditorTheme.ColorU32(EditorTheme.BorderSubtle), rounding, ImDrawFlags.None, 1f);

        DrawSubTabItem(draw, 0, EditorIcons.Sparkles, "VFX", barMin.X, barMin.Y, tabW, tabH, rounding, ImDrawFlags.RoundCornersLeft);
        DrawSubTabItem(draw, 1, EditorIcons.Sun, "Lighting", barMin.X + tabW, barMin.Y, tabW, tabH, rounding, ImDrawFlags.RoundCornersNone);
        DrawSubTabItem(draw, 2, EditorIcons.WandSparkles, "Post-FX", barMin.X + tabW * 2f, barMin.Y, availW - tabW * 2f, tabH, rounding, ImDrawFlags.RoundCornersRight);

        ImGui.SetCursorScreenPos(new Vector2(barMin.X, barMax.Y));
        ImGui.Dummy(Vector2.Zero);
    }

    private void DrawSubTabItem(
        ImDrawListPtr draw,
        int tabIndex,
        string icon,
        string label,
        float x,
        float y,
        float width,
        float height,
        float rounding,
        ImDrawFlags roundFlags)
    {
        Vector2 min = new(x, y);
        Vector2 max = new(x + width, y + height);
        bool active = _activeInspectorTab == tabIndex;

        ImGui.SetCursorScreenPos(min);
        ImGui.PushID(tabIndex);
        bool clicked = ImGui.InvisibleButton("##VfxSubTab", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        if (clicked)
        {
            _activeInspectorTab = tabIndex;
        }

        if (active)
        {
            Vector4 activeBg = EditorTheme.SelectionBg;
            draw.AddRectFilled(
                new Vector2(min.X + 1f, min.Y + 1f),
                new Vector2(max.X - 1f, max.Y - 1f),
                EditorTheme.ColorU32(activeBg),
                MathF.Max(2f, rounding - 1f),
                roundFlags);

            // Signature Unity 7 2.5px bright top accent overline
            draw.AddRectFilled(
                new Vector2(min.X + 2f, min.Y + 1f),
                new Vector2(max.X - 2f, min.Y + 3.5f),
                EditorTheme.ColorU32(EditorTheme.AccentBright),
                1.0f);

            draw.AddRect(
                new Vector2(min.X + 0.5f, min.Y + 0.5f),
                new Vector2(max.X - 0.5f, max.Y - 0.5f),
                EditorTheme.ColorU32(EditorTheme.FocusBorder),
                rounding,
                roundFlags,
                1.0f);
        }
        else if (hovered)
        {
            draw.AddRectFilled(
                new Vector2(min.X + 1f, min.Y + 1f),
                new Vector2(max.X - 1f, max.Y - 1f),
                EditorTheme.ColorU32(EditorTheme.TabHovered),
                MathF.Max(2f, rounding - 1f),
                roundFlags);
        }

        if (tabIndex > 0 && !active && _activeInspectorTab != tabIndex - 1)
        {
            draw.AddLine(
                new Vector2(min.X, min.Y + 5f),
                new Vector2(min.X, max.Y - 5f),
                EditorTheme.ColorU32(EditorTheme.BorderSubtle),
                1.0f);
        }

        string display = $"{icon} {label}";
        bool bold = active && EditorUi.PushSemiBold();
        Vector2 txtSz = ImGui.CalcTextSize(display);
        Vector4 textCol = active
            ? EditorTheme.TextOnAccent
            : (hovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary);
        draw.PushClipRect(new Vector2(min.X + 3f, min.Y), new Vector2(max.X - 3f, max.Y), true);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (width - txtSz.X) * 0.5f), EditorUi.CenteredTextY(min.Y, height, txtSz.Y)),
            EditorTheme.ColorU32(textCol),
            display);
        draw.PopClipRect();
        EditorUi.PopFont(bold);
    }

    public bool SetVfxSpriteRegionName(
        string? value,
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        string current = VfxDoc.Preset.SpriteRegionName.Length > 0 ? VfxDoc.Preset.SpriteRegionName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        VfxDoc.Preset.SpriteRegionName = FixedString256.From(normalized);
        VfxDoc.CommitUndo();
        SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
        return true;
    }

    public bool SetVfxTextureName(
        string? value,
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        string current = VfxDoc.Preset.TextureName.Length > 0 ? VfxDoc.Preset.TextureName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        VfxDoc.Preset.TextureName = FixedString256.From(normalized);
        VfxDoc.CommitUndo();
        SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
        return true;
    }

    public bool SetVfxCustomShaderName(
        string? value,
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        string current = VfxDoc.Preset.CustomShaderName.Length > 0 ? VfxDoc.Preset.CustomShaderName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        VfxDoc.Preset.CustomShaderName = FixedString256.From(normalized);
        VfxDoc.CommitUndo();
        SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
        return true;
    }

    public bool SetLookCustomPostFxShaderName(string? value)
    {
        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        string current = LookDoc.Preset.CustomPostFxShaderName.Length > 0 ? LookDoc.Preset.CustomPostFxShaderName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        LookDoc.Preset.CustomPostFxShaderName = FixedString256.From(normalized);
        LookDoc.CommitUndo();
        return true;
    }

    public bool TryUndo(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (_activeInspectorTab == 0)
        {
            if (VfxDoc.TryUndo())
            {
                SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
                return true;
            }
        }
        else if (LookDoc.TryUndo())
        {
            return true;
        }

        return false;
    }

    public bool TryRedo(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (_activeInspectorTab == 0)
        {
            if (VfxDoc.TryRedo())
            {
                SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
                return true;
            }
        }
        else if (LookDoc.TryRedo())
        {
            return true;
        }

        return false;
    }

    public void AssignTextureFromBrowser(
        ProjectAssetItem item,
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        string key = item.CanonicalKey;
        bool isStandalone = item.IsStandaloneTexture;
        if (!string.IsNullOrWhiteSpace(item.FullPath))
        {
            stageAssets.ResolveSpriteAssignment(projectRoot, item.FullPath, ref world, out string resolvedKey, out bool resolvedStandalone);
            if (!string.IsNullOrEmpty(resolvedKey) &&
                !string.Equals(resolvedKey, item.FullPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                key = resolvedKey;
                isStandalone = resolvedStandalone;
            }
        }

        ApplyAssignedSpriteKey(key, isStandalone, ref world, projectRoot, ref alloc, stageAssets);
    }

    public void AssignTextureFromBrowser(
        string relativePath,
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        stageAssets.ResolveSpriteAssignment(projectRoot, relativePath, ref world, out string key, out bool isStandalone);
        ApplyAssignedSpriteKey(key, isStandalone, ref world, projectRoot, ref alloc, stageAssets);
    }

    private void ApplyAssignedSpriteKey(
        string canonicalKey,
        bool isStandalone,
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets)
    {
        if (isStandalone)
        {
            VfxDoc.Preset.TextureName = FixedString256.From(canonicalKey);
            VfxDoc.Preset.SpriteRegionName = default;
        }
        else
        {
            VfxDoc.Preset.SpriteRegionName = FixedString256.From(canonicalKey);
            VfxDoc.Preset.TextureName = default;
        }

        VfxDoc.CommitUndo();
        SelectVfxTab();
        SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
    }

    private void DrawVfxInspector(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        AssetBrowserPanel? assetBrowser)
    {
        ref VfxPresetData p = ref VfxDoc.Preset;
        bool changed = false;
        bool commit = false;

        string emitterTitle = p.Name.Length > 0 ? p.Name.ToString() : "Unnamed Emitter";
        EditorUi.DrawInspectorHeader(EditorIcons.Sparkles, EditorTheme.KindVfx, emitterTitle, p.Shape.ToString(), EditorTheme.KindVfx);

        if (EditorUi.BeginPropertyGrid("VfxBasicGrid"))
        {
            changed |= EditorUi.PropertyText("Name", ref p.Name, out bool nameCommit);
            commit |= nameCommit;

            int shapeIdx = (int)p.Shape;
            if (EditorUi.PropertyCombo("Shape", ref shapeIdx, s_shapeNames))
            {
                p.Shape = (ParticleShape)shapeIdx;
                changed = true;
                commit = true;
            }

            int blendIdx = (int)p.BlendMode;
            if (EditorUi.PropertyCombo("Blend Mode", ref blendIdx, s_blendNames))
            {
                p.BlendMode = (ParticleBlendMode)blendIdx;
                changed = true;
                commit = true;
            }

            if (EditorUi.PropertyByteBool("Enabled", ref p.Enabled))
            {
                changed = true;
                commit = true;
            }

            if (EditorUi.PropertyByteBool("World Space", ref p.WorldSpace))
            {
                changed = true;
                commit = true;
            }

            if (EditorUi.PropertyByteBool("Stretched", ref p.StretchedBillboard, "Stretch billboard along velocity vector"))
            {
                changed = true;
                commit = true;
            }

            EditorUi.EndPropertyGrid();
        }

        ImGui.Dummy(new Vector2(0f, 4f));

        if (EditorUi.BeginSection("VfxEmission", EditorIcons.Flame, "Emission & Shape", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("VfxEmissionGrid", 98f))
            {
                changed |= EditorUi.PropertyFloat("Emit Rate (/s)", ref p.EmitRate, out bool c1, 0.5f, 0f, 5000f, "%.1f");
                commit |= c1;

                changed |= EditorUi.PropertyDragInt("Initial Burst", ref p.InitialBurst, out bool c2, 1f, 0, 2000);
                commit |= c2;

                changed |= EditorUi.PropertyVec3("Shape Extents", ref p.ShapeExtents, out bool c3, 0.02f, 0.3f, 0f, 50f);
                commit |= c3;

                changed |= EditorUi.PropertyVec3("Base Direction", ref p.BaseDirection, out bool c4, 0.02f, 0f, -1f, 1f);
                commit |= c4;

                float spreadDeg = p.SpreadAngleRad * DetMath.Rad2Deg;
                if (EditorUi.PropertySliderFloat("Spread (deg)", ref spreadDeg, 0f, 180f, out bool c5, "%.1f°"))
                {
                    p.SpreadAngleRad = spreadDeg * DetMath.Deg2Rad;
                    changed = true;
                }

                commit |= c5;

                int seed = (int)Math.Clamp(p.Seed, 1u, (uint)int.MaxValue);
                if (EditorUi.PropertyDragInt("Seed", ref seed, out bool c6, 1f, 1, int.MaxValue))
                {
                    p.Seed = (uint)Math.Max(1, seed);
                    changed = true;
                }

                commit |= c6;
                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("VfxLife", EditorIcons.Activity, "Lifetime, Speed & Size", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("VfxLifeGrid"))
            {
                changed |= EditorUi.PropertyFloat("Lifetime Min", ref p.LifetimeMin, out bool c1, 0.02f, 0.02f, 30f, "%.2f");
                commit |= c1;
                changed |= EditorUi.PropertyFloat("Lifetime Max", ref p.LifetimeMax, out bool c2, 0.02f, 0.02f, 30f, "%.2f");
                commit |= c2;
                if (p.LifetimeMax < p.LifetimeMin)
                {
                    p.LifetimeMax = p.LifetimeMin;
                }

                changed |= EditorUi.PropertyFloat("Speed Min", ref p.SpeedMin, out bool c3, 0.05f, -50f, 100f, "%.2f");
                commit |= c3;
                changed |= EditorUi.PropertyFloat("Speed Max", ref p.SpeedMax, out bool c4, 0.05f, -50f, 100f, "%.2f");
                commit |= c4;
                if (p.SpeedMax < p.SpeedMin)
                {
                    p.SpeedMax = p.SpeedMin;
                }

                changed |= EditorUi.PropertyFloat("Start Size Min", ref p.StartSizeMin, out bool c5, 0.01f, 0.005f, 20f, "%.3f");
                commit |= c5;
                changed |= EditorUi.PropertyFloat("Start Size Max", ref p.StartSizeMax, out bool c6, 0.01f, 0.005f, 20f, "%.3f");
                commit |= c6;
                if (p.StartSizeMax < p.StartSizeMin)
                {
                    p.StartSizeMax = p.StartSizeMin;
                }

                changed |= EditorUi.PropertyFloat("End Size Min", ref p.EndSizeMin, out bool c7, 0.01f, 0f, 20f, "%.3f");
                commit |= c7;
                changed |= EditorUi.PropertyFloat("End Size Max", ref p.EndSizeMax, out bool c8, 0.01f, 0f, 20f, "%.3f");
                commit |= c8;
                if (p.EndSizeMax < p.EndSizeMin)
                {
                    p.EndSizeMax = p.EndSizeMin;
                }

                changed |= EditorUi.PropertyFloat("Angular Min", ref p.AngularVelMin, out bool c9, 0.05f, -30f, 30f, "%.2f");
                commit |= c9;
                changed |= EditorUi.PropertyFloat("Angular Max", ref p.AngularVelMax, out bool c10, 0.05f, -30f, 30f, "%.2f");
                commit |= c10;
                if (p.AngularVelMax < p.AngularVelMin)
                {
                    p.AngularVelMax = p.AngularVelMin;
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("VfxForces", EditorIcons.Palette, "Forces & Color", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("VfxForcesGrid", 98f))
            {
                changed |= EditorUi.PropertyVec3("Gravity", ref p.Gravity, out bool c1, 0.05f, 0f);
                commit |= c1;

                changed |= EditorUi.PropertyFloat("Drag", ref p.Drag, out bool c2, 0.02f, 0f, 20f, "%.2f");
                commit |= c2;

                changed |= EditorUi.PropertyFloat("Turbulence", ref p.Turbulence, out bool c3, 0.02f, 0f, 20f, "%.2f");
                commit |= c3;

                changed |= EditorUi.PropertyColor4("Start Color", ref p.StartColor, out bool c4);
                commit |= c4;

                changed |= EditorUi.PropertyColor4("End Color", ref p.EndColor, out bool c5);
                commit |= c5;

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("VfxFlipbook", EditorIcons.Image, "Flipbook & Assets", defaultOpen: false))
        {
            if (EditorUi.BeginPropertyGrid("VfxFlipbookGrid"))
            {
                int cols = Math.Max(1, (int)p.AtlasColumns);
                if (EditorUi.PropertyDragInt("Atlas Columns", ref cols, out bool c1, 1f, 1, 64))
                {
                    p.AtlasColumns = (byte)Math.Clamp(cols, 1, 255);
                    changed = true;
                }

                commit |= c1;

                int rows = Math.Max(1, (int)p.AtlasRows);
                if (EditorUi.PropertyDragInt("Atlas Rows", ref rows, out bool c2, 1f, 1, 64))
                {
                    p.AtlasRows = (byte)Math.Clamp(rows, 1, 255);
                    changed = true;
                }

                commit |= c2;

                int fbMode = (int)p.FlipbookMode;
                if (EditorUi.PropertyCombo("Flipbook Mode", ref fbMode, s_flipbookNames))
                {
                    p.FlipbookMode = (ParticleFlipbookMode)fbMode;
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyFloat("Flipbook FPS", ref p.FlipbookFps, out bool c3, 0.25f, 0f, 120f, "%.2f");
                commit |= c3;

                int fbCount = p.FlipbookFrameCount;
                if (EditorUi.PropertyDragInt("Frame Count", ref fbCount, out bool c4, 1f, 0, 256, "0 = use all atlas cells"))
                {
                    p.FlipbookFrameCount = (ushort)Math.Clamp(fbCount, 0, 65535);
                    changed = true;
                }

                commit |= c4;

                if (EditorUi.PropertyByteBool("Random Start", ref p.FlipbookRandomStart))
                {
                    changed = true;
                    commit = true;
                }

                if (EditorUi.PropertyByteBool("Cross-Blend", ref p.FlipbookBlend))
                {
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyVec4("Base UV Rect", ref p.BaseUvRect, out bool cUv, 0.01f, new Vec4(0f, 0f, 1f, 1f), 0f, 1f, "%.2f");
                commit |= cUv;

                string curRegion = p.SpriteRegionName.Length > 0 ? p.SpriteRegionName.ToString() : string.Empty;
                IReadOnlyList<AssetPickerOption>? regionOptions = assetBrowser?.SpriteRegionPickerOptions;
                AssetPickerValueStatus regionStatus = ResolveSpriteRegionStatus(in world, curRegion, regionOptions, out int regionMatchIdx, out string? regionCustomBadge);
                AssetPickerResult regionPick = EditorUi.AssetPickerCombo(
                    "VfxSpriteRegionPicker",
                    "Sprite Region",
                    curRegion,
                    regionOptions,
                    emptyDisplayLabel: "(None / Use Texture)",
                    emptyListHint: "No atlased sprite regions found in raw_assets/",
                    rowTooltip: "Atlased sprite region key (recommended for GPU-batched VFX flipbooks; takes priority over Texture Name)",
                    missingTooltip: $"Sprite region '{curRegion.Trim()}' was not found in indexed atlased raw_assets/.\nValue is preserved; pick an atlased sprite or (None / Use Texture) to clear.",
                    customIcon: EditorIcons.Image,
                    customBadge: regionCustomBadge,
                    statusOverride: regionStatus,
                    matchedIndexOverride: regionMatchIdx,
                    caseSensitiveMatch: true);
                if (regionPick.Changed)
                {
                    p.SpriteRegionName = FixedString256.From(regionPick.NewValue);
                    changed = true;
                    commit = true;
                }

                string curTexture = p.TextureName.Length > 0 ? p.TextureName.ToString() : string.Empty;
                IReadOnlyList<AssetPickerOption>? standaloneOptions = assetBrowser?.StandaloneTexturePickerOptions;
                AssetPickerValueStatus texStatus = ResolveStandaloneTextureStatus(in world, curTexture, standaloneOptions, out int texMatchIdx, out string? texCustomBadge);
                AssetPickerResult texPick = EditorUi.AssetPickerCombo(
                    "VfxTexturePicker",
                    "Texture Name",
                    curTexture,
                    standaloneOptions,
                    emptyDisplayLabel: "(None / Default Glow)",
                    emptyListHint: "No standalone textures (atlas: false) found in raw_assets/",
                    rowTooltip: p.SpriteRegionName.Length > 0
                        ? "Standalone texture key (used only when Sprite Region is empty)"
                        : "Standalone texture key (raw_assets with \"atlas\": false or built-in texture)",
                    missingTooltip: $"Texture '{curTexture.Trim()}' was not found among standalone (\"atlas\": false) raw_assets/ or loaded runtime textures.\nLegacy/custom value is preserved; pick a standalone texture or (None / Default Glow) to clear.",
                    customIcon: EditorIcons.Image,
                    customBadge: texCustomBadge,
                    statusOverride: texStatus,
                    matchedIndexOverride: texMatchIdx,
                    caseSensitiveMatch: true);
                if (texPick.Changed)
                {
                    p.TextureName = FixedString256.From(texPick.NewValue);
                    changed = true;
                    commit = true;
                }

                string curVfxShader = p.CustomShaderName.Length > 0 ? p.CustomShaderName.ToString() : string.Empty;
                IReadOnlyList<AssetPickerOption>? shaderOptions = assetBrowser?.ShaderPickerOptions;
                AssetPickerResult shaderPick = EditorUi.AssetPickerCombo(
                    "VfxCustomShaderPicker",
                    "Custom Shader",
                    curVfxShader,
                    shaderOptions,
                    emptyDisplayLabel: "(None / Built-in Particle)",
                    emptyListHint: "No .hlsl shaders found in assets/ or raw_assets/",
                    rowTooltip: "Optional custom particle HLSL shader key registered with ShaderSystem (empty = built-in particle shader)",
                    missingTooltip: $"Shader '{curVfxShader.Trim()}' was not found among project .hlsl files under assets/ or raw_assets/.\nCustom runtime shader key is preserved; pick a project shader or (None / Built-in Particle) to clear.",
                    customIcon: EditorIcons.FileCode,
                    caseSensitiveMatch: true);
                if (shaderPick.Changed)
                {
                    p.CustomShaderName = FixedString256.From(shaderPick.NewValue);
                    changed = true;
                    commit = true;
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (changed)
        {
            VfxDoc.IsDirty = true;
            SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
        }

        if (commit)
        {
            VfxDoc.CommitUndo();
        }
    }

    private void DrawLightingInspector()
    {
        ref SceneLighting l = ref LookDoc.Preset.Lighting;
        bool commit = false;

        string presetTitle = LookDoc.Preset.Name.Length > 0 ? LookDoc.Preset.Name.ToString() : "Look Preset";
        EditorUi.DrawInspectorHeader(EditorIcons.Sun, EditorTheme.KindLight, presetTitle, "Lighting", EditorTheme.KindLight);

        if (EditorUi.BeginPropertyGrid("LookNameGrid"))
        {
            if (EditorUi.PropertyText("Preset Name", ref LookDoc.Preset.Name, out bool nc))
            {
                LookDoc.IsDirty = true;
            }

            commit |= nc;
            EditorUi.EndPropertyGrid();
        }

        ImGui.Dummy(new Vector2(0f, 4f));

        if (EditorUi.BeginSection("LookSun", EditorIcons.Sun, "Sun & Atmosphere", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("LookSunGrid"))
            {
                Vec3 sun = l.SunDirection.LengthSq() > 1e-6f ? l.SunDirection.Normalized() : new Vec3(0.45f, 0.85f, 0.35f).Normalized();
                float elevationDeg = MathF.Asin(Math.Clamp(sun.Y, -1f, 1f)) * DetMath.Rad2Deg;
                float azimuthDeg = MathF.Atan2(sun.X, sun.Z) * DetMath.Rad2Deg;

                bool sunMoved = false;
                sunMoved |= EditorUi.PropertySliderFloat("Sun Azimuth", ref azimuthDeg, -180f, 180f, out bool cAz, "%.1f°");
                commit |= cAz;
                sunMoved |= EditorUi.PropertySliderFloat("Sun Elevation", ref elevationDeg, 4f, 89f, out bool cEl, "%.1f°");
                commit |= cEl;
                if (sunMoved)
                {
                    float azRad = azimuthDeg * DetMath.Deg2Rad;
                    float elRad = elevationDeg * DetMath.Deg2Rad;
                    float cosEl = DetMath.Cos(elRad);
                    l.SunDirection = new Vec3(DetMath.Sin(azRad) * cosEl, DetMath.Sin(elRad), DetMath.Cos(azRad) * cosEl).Normalized();
                    LookDoc.IsDirty = true;
                }

                if (EditorUi.PropertySliderFloat("Sun Intensity", ref l.SunIntensity, 0f, 8f, out bool cSi, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cSi;

                if (EditorUi.PropertyColor3("Sun Color", ref l.SunColor, out bool cSc))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cSc;

                if (EditorUi.PropertyColor3("Ambient Sky", ref l.AmbientSky, out bool cAs))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cAs;

                if (EditorUi.PropertyColor3("Ambient Ground", ref l.AmbientGround, out bool cAg))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cAg;

                if (EditorUi.PropertyColor3("Fog Color", ref l.FogColor, out bool cFc))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cFc;

                if (EditorUi.PropertySliderFloat("Fog Density", ref l.FogDensity, 0f, 0.15f, out bool cFd, "%.4f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cFd;

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("LookShadows", EditorIcons.Layers, "Directional Shadows", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("LookShadowGrid"))
            {
                if (EditorUi.PropertyByteBool("Enabled", ref l.ShadowsEnabled))
                {
                    LookDoc.IsDirty = true;
                    commit = true;
                }

                if (EditorUi.PropertyVec3("Shadow Center", ref l.ShadowCenter, out bool cSc, 0.1f, 0f))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cSc;

                if (EditorUi.PropertySliderFloat("Distance", ref l.ShadowDistance, 4f, 120f, out bool cSd, "%.1f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cSd;

                if (EditorUi.PropertySliderFloat("Shadow Bias", ref l.ShadowBias, 0f, 0.02f, out bool cSb, "%.5f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cSb;

                if (EditorUi.PropertySliderFloat("Normal Bias", ref l.ShadowNormalBias, 0f, 0.25f, out bool cNb, "%.4f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cNb;

                if (EditorUi.PropertySliderFloat("Strength", ref l.ShadowStrength, 0f, 1f, out bool cSs, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cSs;

                int sizeIdx = Array.IndexOf(s_shadowSizeValues, l.ShadowMapSize);
                if (sizeIdx < 0)
                {
                    sizeIdx = 2;
                }

                if (EditorUi.PropertyCombo("Map Size", ref sizeIdx, s_shadowSizeLabels))
                {
                    l.ShadowMapSize = s_shadowSizeValues[sizeIdx];
                    LookDoc.IsDirty = true;
                    commit = true;
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("LookPointLights", EditorIcons.Lightbulb, "Point Lights (0..3)", defaultOpen: false))
        {
            commit |= DrawPointLightEditor(0, ref l.PointLightPos0, ref l.PointLightColor0);
            commit |= DrawPointLightEditor(1, ref l.PointLightPos1, ref l.PointLightColor1);
            commit |= DrawPointLightEditor(2, ref l.PointLightPos2, ref l.PointLightColor2);
            commit |= DrawPointLightEditor(3, ref l.PointLightPos3, ref l.PointLightColor3);
            EditorUi.EndSection();
        }

        if (commit)
        {
            LookDoc.CommitUndo();
        }
    }

    private bool DrawPointLightEditor(int index, ref Vec4 posRad, ref Vec4 colInt)
    {
        bool commit = false;
        ImGui.PushID(index);
        if (ImGui.TreeNode($"{EditorIcons.Lightbulb}  Point Light {index}"))
        {
            if (EditorUi.BeginPropertyGrid($"PLGrid_{index}", 96f))
            {
                bool active = posRad.W > 0f && colInt.W > 0f;
                if (EditorUi.PropertyBool("Active", ref active))
                {
                    if (active)
                    {
                        if (posRad.W <= 0f)
                        {
                            posRad = new Vec4((index - 1.5f) * 2f, 2.0f, 1.5f, 8f);
                        }

                        if (colInt.W <= 0f)
                        {
                            colInt = new Vec4(1f, 0.85f, 0.65f, 2f);
                        }
                    }
                    else
                    {
                        posRad.W = 0f;
                        colInt.W = 0f;
                    }

                    LookDoc.IsDirty = true;
                    commit = true;
                }

                Vec3 pos = new Vec3(posRad.X, posRad.Y, posRad.Z);
                if (EditorUi.PropertyVec3("Position", ref pos, out bool cPos, 0.05f, 0f))
                {
                    posRad.X = pos.X;
                    posRad.Y = pos.Y;
                    posRad.Z = pos.Z;
                    LookDoc.IsDirty = true;
                }

                commit |= cPos;

                float radius = posRad.W;
                if (EditorUi.PropertyFloat("Radius", ref radius, out bool cRad, 0.1f, 0f, 100f, "%.2f"))
                {
                    posRad.W = radius;
                    LookDoc.IsDirty = true;
                }

                commit |= cRad;

                ColorF col = new ColorF(colInt.X, colInt.Y, colInt.Z, 1f);
                if (EditorUi.PropertyColor3("Color", ref col, out bool cCol))
                {
                    colInt.X = col.R;
                    colInt.Y = col.G;
                    colInt.Z = col.B;
                    LookDoc.IsDirty = true;
                }

                commit |= cCol;

                float intensity = colInt.W;
                if (EditorUi.PropertyFloat("Intensity", ref intensity, out bool cInt, 0.05f, 0f, 20f, "%.2f"))
                {
                    colInt.W = intensity;
                    LookDoc.IsDirty = true;
                }

                commit |= cInt;

                EditorUi.EndPropertyGrid();
            }

            ImGui.TreePop();
        }

        ImGui.PopID();
        return commit;
    }

    private void DrawPostFxInspector(AssetBrowserPanel? assetBrowser)
    {
        ref PostFxSettings p = ref LookDoc.Preset.PostFx;
        bool commit = false;

        EditorUi.DrawInspectorHeader(
            EditorIcons.WandSparkles,
            EditorTheme.AccentBright,
            "Post-Processing Stack",
            p.Enabled != 0 ? "Active" : "Bypassed",
            p.Enabled != 0 ? EditorTheme.Success : EditorTheme.TextMuted);

        if (EditorUi.BeginPropertyGrid("PostFxMasterGrid"))
        {
            if (EditorUi.PropertyByteBool("Post-FX Enabled", ref p.Enabled))
            {
                LookDoc.IsDirty = true;
                commit = true;
            }

            EditorUi.EndPropertyGrid();
        }

        if (p.Enabled == 0)
        {
            EditorUi.DrawWrappedEmptyState(
                EditorIcons.EyeOff,
                "Post-Processing Bypassed",
                "Enable Post-FX above to preview HDR Bloom, Tone Mapping, Vignette, and custom fullscreen shaders.");
        }

        ImGui.Dummy(new Vector2(0f, 4f));

        if (EditorUi.BeginSection("PostFxBloom", EditorIcons.Sparkles, "HDR Bloom", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("PostFxBloomGrid"))
            {
                if (EditorUi.PropertyByteBool("Bloom Enabled", ref p.BloomEnabled))
                {
                    LookDoc.IsDirty = true;
                    commit = true;
                }

                if (EditorUi.PropertySliderFloat("Threshold", ref p.BloomThreshold, 0f, 4f, out bool c1, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c1;

                if (EditorUi.PropertySliderFloat("Soft Knee", ref p.BloomSoftKnee, 0f, 1f, out bool c2, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c2;

                if (EditorUi.PropertySliderFloat("Intensity", ref p.BloomIntensity, 0f, 2.5f, out bool c3, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c3;

                int passes = Math.Clamp((int)p.BloomBlurPasses, 1, 6);
                if (EditorUi.PropertySliderInt("Blur Passes", ref passes, 1, 6, out bool cPasses))
                {
                    p.BloomBlurPasses = (byte)Math.Clamp(passes, 1, 6);
                    LookDoc.IsDirty = true;
                }

                commit |= cPasses;

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("PostFxTone", EditorIcons.Palette, "Tone Mapping & Color", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("PostFxToneGrid"))
            {
                int toneIdx = (int)p.ToneMap;
                if (EditorUi.PropertyCombo("Tone Map", ref toneIdx, s_toneMapNames))
                {
                    p.ToneMap = (ToneMapMode)toneIdx;
                    LookDoc.IsDirty = true;
                    commit = true;
                }

                if (EditorUi.PropertySliderFloat("Exposure", ref p.Exposure, 0.1f, 4f, out bool c1, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c1;

                if (EditorUi.PropertySliderFloat("Gamma", ref p.Gamma, 0.5f, 2.5f, out bool c2, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c2;

                if (EditorUi.PropertySliderFloat("Saturation", ref p.Saturation, 0f, 2.5f, out bool c3, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c3;

                if (EditorUi.PropertySliderFloat("Contrast", ref p.Contrast, 0.2f, 2.5f, out bool c4, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c4;

                if (EditorUi.PropertySliderFloat("Vignette", ref p.VignetteIntensity, 0f, 1f, out bool c5, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c5;

                if (EditorUi.PropertySliderFloat("Vignette Soft", ref p.VignetteSmoothness, 0.05f, 1f, out bool c6, "%.2f"))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= c6;

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("PostFxCustom", EditorIcons.FileCode, "Custom Post-FX Shader", defaultOpen: false))
        {
            if (EditorUi.BeginPropertyGrid("PostFxCustomGrid"))
            {
                string curPostShader = LookDoc.Preset.CustomPostFxShaderName.Length > 0
                    ? LookDoc.Preset.CustomPostFxShaderName.ToString()
                    : string.Empty;
                AssetPickerResult postShaderPick = EditorUi.AssetPickerCombo(
                    "LookCustomPostFxShaderPicker",
                    "Shader Name",
                    curPostShader,
                    assetBrowser?.ShaderPickerOptions,
                    emptyDisplayLabel: "(None / Built-in Post-FX)",
                    emptyListHint: "No .hlsl shaders found in assets/ or raw_assets/",
                    rowTooltip: "Optional custom FullscreenPostFx HLSL shader key registered with ShaderSystem (empty = built-in Post-FX)",
                    missingTooltip: $"Post-FX shader '{curPostShader.Trim()}' was not found among project .hlsl files under assets/ or raw_assets/.\nCustom runtime shader key is preserved; pick a project shader or (None / Built-in Post-FX) to clear.",
                    customIcon: EditorIcons.FileCode,
                    caseSensitiveMatch: true);
                if (postShaderPick.Changed)
                {
                    LookDoc.Preset.CustomPostFxShaderName = FixedString256.From(postShaderPick.NewValue);
                    LookDoc.IsDirty = true;
                    commit = true;
                }

                if (EditorUi.PropertyVec4("Params 0", ref p.CustomParams0, out bool cP0, 0.02f))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cP0;

                if (EditorUi.PropertyVec4("Params 1", ref p.CustomParams1, out bool cP1, 0.02f))
                {
                    LookDoc.IsDirty = true;
                }

                commit |= cP1;

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (commit)
        {
            LookDoc.CommitUndo();
        }
    }

    private static AssetPickerValueStatus ResolveSpriteRegionStatus(
        in EngineWorld world,
        string? rawValue,
        IReadOnlyList<AssetPickerOption>? options,
        out int matchedIndex,
        out string? customBadge)
    {
        matchedIndex = -1;
        customBadge = null;
        string trimmed = string.IsNullOrWhiteSpace(rawValue) ? string.Empty : rawValue.Trim();
        if (trimmed.Length == 0)
        {
            return AssetPickerValueStatus.None;
        }

        if (options != null)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].Value, trimmed, StringComparison.Ordinal))
                {
                    matchedIndex = i;
                    return AssetPickerValueStatus.MatchedOption;
                }
            }
        }

        if (world.Assets.SpriteRegionByName.Capacity > 0 &&
            AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash(trimmed), out _))
        {
            customBadge = "Loaded";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        return AssetPickerValueStatus.MissingOrInvalid;
    }

    private static AssetPickerValueStatus ResolveStandaloneTextureStatus(
        in EngineWorld world,
        string? rawValue,
        IReadOnlyList<AssetPickerOption>? options,
        out int matchedIndex,
        out string? customBadge)
    {
        matchedIndex = -1;
        customBadge = null;
        string trimmed = string.IsNullOrWhiteSpace(rawValue) ? string.Empty : rawValue.Trim();
        if (trimmed.Length == 0)
        {
            return AssetPickerValueStatus.None;
        }

        if (options != null)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].Value, trimmed, StringComparison.Ordinal))
                {
                    matchedIndex = i;
                    return AssetPickerValueStatus.MatchedOption;
                }
            }
        }

        if (PreviewStageAssets.IsBuiltInTextureKey(trimmed))
        {
            customBadge = "Built-in";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        if (world.Assets.TextureByName.Capacity > 0 &&
            AssetSystem.FindTexture(in world.Assets, StringId.Hash(trimmed)).IsValid)
        {
            customBadge = "Loaded";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        return AssetPickerValueStatus.MissingOrInvalid;
    }

    private void ApplyVfxTemplate(string template, ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        VfxPresetData p = VfxPresetData.Default;
        switch (template)
        {
            case "fire":
                p.Name = FixedString64.From("campfire_plume");
                p.Shape = ParticleShape.CircleXZ;
                p.ShapeExtents = new Vec3(0.45f, 0.1f, 0.45f);
                p.BlendMode = ParticleBlendMode.Additive;
                p.EmitRate = 65f;
                p.LifetimeMin = 0.6f;
                p.LifetimeMax = 1.25f;
                p.SpeedMin = 1.2f;
                p.SpeedMax = 2.6f;
                p.StartSizeMin = 0.35f;
                p.StartSizeMax = 0.6f;
                p.EndSizeMin = 0.05f;
                p.EndSizeMax = 0.12f;
                p.Gravity = new Vec3(0f, 1.8f, 0f);
                p.Turbulence = 0.85f;
                p.StartColor = new ColorF(1f, 0.72f, 0.18f, 0.95f);
                p.EndColor = new ColorF(0.95f, 0.14f, 0.02f, 0f);
                break;

            case "smoke":
                p.Name = FixedString64.From("soft_smoke");
                p.Shape = ParticleShape.CircleXZ;
                p.ShapeExtents = new Vec3(0.4f, 0.1f, 0.4f);
                p.BlendMode = ParticleBlendMode.Alpha;
                p.EmitRate = 24f;
                p.LifetimeMin = 1.8f;
                p.LifetimeMax = 3.0f;
                p.SpeedMin = 0.6f;
                p.SpeedMax = 1.2f;
                p.StartSizeMin = 0.35f;
                p.StartSizeMax = 0.55f;
                p.EndSizeMin = 1.1f;
                p.EndSizeMax = 1.6f;
                p.Gravity = new Vec3(0.25f, 0.65f, 0f);
                p.Drag = 0.6f;
                p.Turbulence = 0.4f;
                p.StartColor = new ColorF(0.62f, 0.66f, 0.72f, 0.45f);
                p.EndColor = new ColorF(0.45f, 0.48f, 0.54f, 0f);
                break;

            case "nova":
                p.Name = FixedString64.From("arcane_nova");
                p.Shape = ParticleShape.Sphere;
                p.ShapeExtents = new Vec3(0.4f, 0.4f, 0.4f);
                p.BlendMode = ParticleBlendMode.Additive;
                p.EmitRate = 90f;
                p.SpreadAngleRad = DetMath.Pi;
                p.SpeedMin = 2.0f;
                p.SpeedMax = 5.0f;
                p.StartSizeMin = 0.14f;
                p.StartSizeMax = 0.32f;
                p.EndSizeMin = 0.02f;
                p.EndSizeMax = 0.05f;
                p.Gravity = Vec3.Zero;
                p.Drag = 1.4f;
                p.Turbulence = 0.6f;
                p.StartColor = new ColorF(0.25f, 0.92f, 1.0f, 1f);
                p.EndColor = new ColorF(0.55f, 0.20f, 1.0f, 0f);
                break;

            default:
                p.Name = FixedString64.From("golden_sparks");
                p.EmitRate = 55f;
                p.StretchedBillboard = 1;
                break;
        }

        VfxDoc.Preset = p;
        VfxDoc.CommitUndo();
        SelectVfxTab();
        SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
    }

    internal void ApplyLookTemplate(string template)
    {
        LookPresetData l = LookPresetData.Default;
        switch (template)
        {
            case "sunset":
                l.Name = FixedString64.From("warm_sunset");
                l.Lighting.SunDirection = new Vec3(0.85f, 0.28f, 0.44f).Normalized();
                l.Lighting.SunIntensity = 2.1f;
                l.Lighting.SunColor = new ColorF(1.0f, 0.64f, 0.36f, 1f);
                l.Lighting.AmbientSky = new ColorF(0.32f, 0.24f, 0.42f, 1f);
                l.Lighting.AmbientGround = new ColorF(0.16f, 0.10f, 0.08f, 1f);
                l.Lighting.FogColor = new ColorF(0.26f, 0.16f, 0.20f, 1f);
                l.Lighting.FogDensity = 0.018f;
                l.PostFx.BloomThreshold = 0.85f;
                l.PostFx.BloomIntensity = 0.55f;
                l.PostFx.VignetteIntensity = 0.22f;
                break;

            case "neon":
                l.Name = FixedString64.From("neon_bloom_night");
                l.Lighting.SunDirection = new Vec3(-0.35f, 0.65f, -0.66f).Normalized();
                l.Lighting.SunIntensity = 0.45f;
                l.Lighting.SunColor = new ColorF(0.45f, 0.62f, 1.0f, 1f);
                l.Lighting.AmbientSky = new ColorF(0.10f, 0.14f, 0.26f, 1f);
                l.Lighting.AmbientGround = new ColorF(0.05f, 0.04f, 0.09f, 1f);
                l.Lighting.FogColor = new ColorF(0.04f, 0.05f, 0.11f, 1f);
                l.Lighting.FogDensity = 0.025f;
                l.Lighting.SetPointLight(0, new Vec3(-1.8f, 1.8f, 1.2f), 9f, new ColorF(0.2f, 0.9f, 1.0f, 1f), 3.0f);
                l.Lighting.SetPointLight(1, new Vec3(2.2f, 1.6f, 1.4f), 9f, new ColorF(1.0f, 0.25f, 0.72f, 1f), 2.8f);
                l.PostFx.BloomThreshold = 0.70f;
                l.PostFx.BloomIntensity = 0.75f;
                l.PostFx.Exposure = 1.15f;
                l.PostFx.Saturation = 1.2f;
                l.PostFx.VignetteIntensity = 0.28f;
                break;

            default:
                l.Name = FixedString64.From("studio_daylight");
                break;
        }

        LookDoc.Preset = l;
        LookDoc.CommitUndo();
        SelectLookTab();
    }

    private Vec3 ComputeCameraPosition()
    {
        float cp = DetMath.Cos(_orbitPitch);
        Vec3 offset = new Vec3(
            DetMath.Sin(_orbitYaw) * cp * _orbitDistance,
            DetMath.Sin(_orbitPitch) * _orbitDistance,
            DetMath.Cos(_orbitYaw) * cp * _orbitDistance);
        return _orbitTarget + offset;
    }

    private void SyncPropVisibility(ref EngineWorld world)
    {
        byte floorVis = (byte)(_isActive && _showFloor ? 1 : 0);
        byte propVis = (byte)(_isActive && _showProps ? 1 : 0);
        for (int i = 0; i < world.RenderComponents.MeshRendererCount; i++)
        {
            ref MeshRendererData mr = ref world.RenderComponents.MeshRenderers[i];
            if (mr.OwnerScene != _stageScene)
            {
                continue;
            }

            mr.Visible = mr.Entity == _floorEntity ? floorVis : propVis;
        }
    }

    private static void DrawPointLightGizmo(ImDrawListPtr draw, in Mat4 viewProj, Vector2 vpMin, Vector2 vpSize, Vec4 posRad, Vec4 colInt, string tag)
    {
        if (posRad.W <= 0.01f || colInt.W <= 0.01f)
        {
            return;
        }

        Vec3 pos = new Vec3(posRad.X, posRad.Y, posRad.Z);
        uint col = ImGuiFieldHelpers.PackRgba(
            (byte)Math.Clamp(colInt.X * 255f, 40f, 255f),
            (byte)Math.Clamp(colInt.Y * 255f, 40f, 255f),
            (byte)Math.Clamp(colInt.Z * 255f, 40f, 255f),
            175);
        ViewportGizmos.DrawWireSphere(draw, in viewProj, vpMin, vpSize, pos, 0.25f, col, 1.4f);
        if (ViewportGizmos.WorldToScreen(pos, in viewProj, vpMin, vpSize, out Vector2 sp, out _))
        {
            draw.AddText(sp + new Vector2(8f, -7f), col, tag);
        }
    }
}
