using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using BringEditor.Core;
using BringEditor.ImGuiBackend;
using BringEditor.Sdk;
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
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;

namespace BringEditor.Workspaces;

/// <summary>
/// Workspace 1 — Live VFX Particle v2 Studio &amp; Look-Dev (SceneLighting + PostFxSettings) Studio.
/// Supports multi-layer compound emitters, zero-build live HLSL particle &amp; Post-FX shader compilation,
/// curve/gradient/flipbook authoring widgets, deterministic timeline scrubbing, emitter motion paths,
/// one-shot auto-replay, and project <c>.blevel.json</c> scene context preview.
/// </summary>
public sealed unsafe class VfxLookWorkspace
{
    public const uint StageLayerMask = 1u << 28;
    public const ulong FlipbookPreviewTextureId = 2UL;

    private static readonly Vec3 s_baseEmitterOrigin = new Vec3(0f, 0.35f, 0f);
    private static readonly string[] s_shapeNames = { "Point", "Sphere", "Box", "Cone", "CircleXZ" };
    private static readonly string[] s_blendNames = { "Alpha", "Additive" };
    private static readonly string[] s_flipbookNames = { "OverLifetime", "Loop", "Hold", "PingPong", "RandomStatic" };
    private static readonly string[] s_toneMapNames = { "ACES Filmic", "Reinhard", "None" };
    private static readonly string[] s_shadowSizeLabels = { "512", "1024", "2048", "4096" };
    private static readonly uint[] s_shadowSizeValues = { 512u, 1024u, 2048u, 4096u };

    public readonly VfxDocument VfxDoc = new();
    public readonly LookDocument LookDoc = new();

    private SceneId _stageScene;
    private SceneId _contextScene;
    private CameraHandle _camera;
    private VfxCompoundInstance _compoundInstance;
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
    private bool _showTimeline = true;
    private VfxBackdropPreset _backdrop = VfxBackdropPreset.StudioDark;
    private bool _stageBuilt;
    private bool _isActive;
    private bool _assetsDirty;
    private bool _pendingSyncEmitter;
    private bool _pendingRespawnEmitter;
    private bool _pendingBurstTrigger;
    private int _pendingBurstOverride = -1;
    private bool _hasPendingScrub;
    private float _pendingScrubTime;
    private int _activeInspectorTab; // 0 = VFX, 1 = Lighting, 2 = Post-FX
    private int _pendingInspectorTab = -1;

    // Playback, time scale, auto-replay & motion path
    private float _timeScale = 1.0f;
    private bool _autoReplay = true;
    private float _autoReplayInterval = 2.0f;
    private float _autoReplayCooldown;
    private float _simElapsedTime;
    private VfxMotionPathMode _motionPath = VfxMotionPathMode.Stationary;
    private float _motionSpeed = 1.5f;
    private float _motionRadius = 2.0f;
    private float _motionPathTime;
    private bool _pendingMotionPositionSync;
    private int _customBurstCount;

    // Look Post-FX shader sync tracking
    private string _lastSyncedPostFxShaderKey = string.Empty;
    private string _lastSyncedProjectRoot = string.Empty;
    private bool _pendingLookShaderSync = true;

    // Optional Scene Context (.blevel.json) behind live VFX emitter
    private bool _sceneContextEnabled;
    private bool _sceneContextLoaded;
    private bool _sceneContextDirty;
    private string? _explicitSceneContextLevelPath;
    private string? _loadedSceneContextPath;
    private LookPresetData _sceneContextLook = LookPresetData.Default;
    private bool _hasSceneContextLook;

    private ImGuiSdl3GpuRenderer? _imguiRenderer;
    private EditorConsoleLog? _lastConsole;

    public CameraHandle Camera => _camera;

    public EmitterHandle Emitter => GetActiveOrFirstEmitter();

    public VfxCompoundInstance CompoundInstance => _compoundInstance;

    public bool AssetsDirty => _assetsDirty;

    public int ActiveInspectorTab => _activeInspectorTab;

    public bool IsLookTabActive => _activeInspectorTab != 0;

    public VfxBackdropPreset Backdrop
    {
        get => _backdrop;
        set => _backdrop = value;
    }

    public float TimeScale
    {
        get => _timeScale;
        set => _timeScale = Math.Clamp(float.IsFinite(value) ? value : 1.0f, 0.05f, 2.0f);
    }

    public bool AutoReplay
    {
        get => _autoReplay;
        set => _autoReplay = value;
    }

    public float AutoReplayInterval
    {
        get => _autoReplayInterval;
        set => _autoReplayInterval = Math.Clamp(float.IsFinite(value) ? value : 2.0f, 0.1f, 30.0f);
    }

    public VfxMotionPathMode MotionPath
    {
        get => _motionPath;
        set
        {
            if (_motionPath != value)
            {
                _motionPath = value;
                _motionPathTime = 0f;
                _pendingMotionPositionSync = true;
            }
        }
    }

    public float MotionSpeed
    {
        get => _motionSpeed;
        set => _motionSpeed = Math.Clamp(float.IsFinite(value) ? value : 1.5f, 0.1f, 12.0f);
    }

    public float MotionRadius
    {
        get => _motionRadius;
        set => _motionRadius = Math.Clamp(float.IsFinite(value) ? value : 2.0f, 0.25f, 10.0f);
    }

    public bool ShowTimeline
    {
        get => _showTimeline;
        set => _showTimeline = value;
    }

    public float SimulationTime => _simElapsedTime;

    public int CustomBurstCount
    {
        get => _customBurstCount;
        set => _customBurstCount = Math.Clamp(value, 0, 2000);
    }

    public bool SceneContextEnabled
    {
        get => _sceneContextEnabled;
        set
        {
            if (_sceneContextEnabled != value)
            {
                _sceneContextEnabled = value;
                _sceneContextDirty = true;
            }
        }
    }

    public string? ActiveSceneContextLevelPath => _loadedSceneContextPath;

    public void SetSceneContextLevelPath(string? levelPath)
    {
        string? normalized = string.IsNullOrWhiteSpace(levelPath) ? null : levelPath.Trim();
        if (!string.Equals(_explicitSceneContextLevelPath, normalized, StringComparison.Ordinal))
        {
            _explicitSceneContextLevelPath = normalized;
            _sceneContextDirty = true;
        }
    }

    public void SetImGuiRenderer(ImGuiSdl3GpuRenderer? renderer)
    {
        if (!ReferenceEquals(_imguiRenderer, renderer))
        {
            ClearFlipbookPreviewTexture(_imguiRenderer);
            _imguiRenderer = renderer;
            ClearFlipbookPreviewTexture(_imguiRenderer);
        }
    }

    private static void ClearFlipbookPreviewTexture(ImGuiSdl3GpuRenderer? renderer)
    {
        renderer?.SetExternalTexture(FlipbookPreviewTextureId, nint.Zero, 0, 0);
    }

    public string GetCurrentSelectionSummary()
    {
        return _activeInspectorTab switch
        {
            1 => $"Lighting ({LookDoc.DisplayName})",
            2 => $"Post-FX ({LookDoc.DisplayName})",
            _ => VfxDoc.IsCompound
                ? $"VFX ({VfxDoc.DisplayName} · L{VfxDoc.ActiveLayerIndex + 1}/{VfxDoc.LayerCount})"
                : $"VFX ({VfxDoc.DisplayName})",
        };
    }

    public bool TryGetCurrentSelectionEntry(out EditorSelectionHistoryEntry entry)
    {
        entry = new EditorSelectionHistoryEntry(
            key: $"vfx:{_activeInspectorTab}:{VfxDoc.ActiveLayerIndex}",
            label: GetCurrentSelectionSummary(),
            workspace: 0,
            kind: _activeInspectorTab,
            index: _activeInspectorTab,
            subIndex: VfxDoc.ActiveLayerIndex);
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
        if (entry.Kind == 0 && entry.SubIndex >= 0 && entry.SubIndex < VfxDoc.LayerCount)
        {
            VfxDoc.ActiveLayerIndex = entry.SubIndex;
        }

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
        ClearFlipbookPreviewTexture(_imguiRenderer);
        _assetsDirty = true;
        _pendingLookShaderSync = true;
        if (_sceneContextEnabled)
        {
            _sceneContextDirty = true;
        }
    }

    public void EnsureAssetsSynced(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console = null)
    {
        if (console != null)
        {
            _lastConsole = console;
        }

        EditorConsoleLog? activeConsole = console ?? _lastConsole;
        bool rootChanged = !string.Equals(_lastSyncedProjectRoot, projectRoot ?? string.Empty, StringComparison.Ordinal);
        if (rootChanged)
        {
            _lastSyncedProjectRoot = projectRoot ?? string.Empty;
            _pendingLookShaderSync = true;
            if (_sceneContextEnabled)
            {
                _sceneContextDirty = true;
            }
        }

        if (_pendingRespawnEmitter)
        {
            _pendingRespawnEmitter = false;
            _pendingSyncEmitter = false;
            _assetsDirty = false;
            SpawnActiveEmitter(ref world, projectRoot ?? string.Empty, ref alloc, stageAssets, activeConsole);
        }
        else if (_assetsDirty || _pendingSyncEmitter)
        {
            _assetsDirty = false;
            _pendingSyncEmitter = false;
            SyncEmitterLive(ref world, projectRoot ?? string.Empty, ref alloc, stageAssets, activeConsole);
        }

        EnsureLookPostFxShaderSynced(projectRoot ?? string.Empty, ref world, stageAssets, activeConsole);

        if (_sceneContextDirty)
        {
            _sceneContextDirty = false;
            SyncSceneContext(ref world, projectRoot ?? string.Empty, ref alloc, stageAssets, activeConsole);
        }

        if (_pendingMotionPositionSync)
        {
            _pendingMotionPositionSync = false;
            SnapEmittersToAnchor(ref world, ComputeEmitterAnchorPosition(_motionPathTime));
        }

        if (_hasPendingScrub)
        {
            float targetT = _pendingScrubTime;
            _hasPendingScrub = false;
            ScrubToTime(ref world, targetT);
        }

        if (_pendingBurstTrigger)
        {
            int burstOverride = _pendingBurstOverride;
            _pendingBurstTrigger = false;
            _pendingBurstOverride = -1;
            TriggerBurst(ref world, burstOverride);
        }
    }

    public void Dispose(ref EngineWorld world, ref EngineAllocators alloc)
    {
        ClearFlipbookPreviewTexture(_imguiRenderer);

        if (_contextScene.IsValid && world.Entities.Capacity > 0)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _contextScene, ref alloc.Scratch);
        }

        _sceneContextLoaded = false;

        if (_stageBuilt && _stageScene.IsValid)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _stageScene, ref alloc.Scratch);
            _stageBuilt = false;
        }
        else if (_compoundInstance.Count > 0)
        {
            VfxDataSystem.DestroyCompound(ref world, ref _compoundInstance);
        }

        _compoundInstance = default;
        _camera = CameraHandle.Invalid;
        _floorEntity = EntityId.Invalid;
        _pillarEntity = EntityId.Invalid;
        _sphereEntity = EntityId.Invalid;
        _crystalEntity = EntityId.Invalid;
        _loadedSceneContextPath = null;
        _hasSceneContextLook = false;
        _isActive = false;
        _assetsDirty = false;
        _pendingLookShaderSync = true;
        _lastSyncedPostFxShaderKey = string.Empty;
        _imguiRenderer = null;
        _lastConsole = null;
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

    internal EmitterHandle EmitterForTest => GetActiveOrFirstEmitter();

    public int GetTotalActiveParticleCount(in EngineWorld world)
    {
        int total = 0;
        int count = Math.Clamp(_compoundInstance.Count, 0, VfxCompoundData.MaxLayers);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = _compoundInstance.GetEmitter(i);
            if (h.IsValid)
            {
                total += ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, h);
            }
        }

        return total;
    }

    public void PrepareStepFrame(ref EngineWorld world)
    {
        if (!_isActive)
        {
            return;
        }

        int count = Math.Min(_compoundInstance.Count, VfxDoc.LayerCount);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = _compoundInstance.GetEmitter(i);
            if (!h.IsValid)
            {
                continue;
            }

            VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
            if (layer.Enabled != 0 && layer.Preset.Enabled != 0)
            {
                ParticleSystem.SetEmitterEnabled(ref world.Particles, h, enabled: true);
                _pendingSyncEmitter = true;
            }
        }
    }

    /// <summary>
    /// Updates motion-path emitter positioning, handles one-shot auto-replay when all finite layers finish,
    /// applies single-frame step enablement, and returns the time-scaled <c>simDt</c> to pass into
    /// <see cref="EngineWorldSystem.StepCoreSystems"/>.
    /// </summary>
    public float PrepareSimulationStep(ref EngineWorld world, float rawDt, bool stepSingleFrame)
    {
        float safeRawDt = (float.IsFinite(rawDt) && rawDt > 0f) ? MathF.Min(rawDt, 0.1f) : 0f;
        if (!_isActive)
        {
            return 0f;
        }

        if (_playing)
        {
            float simDt = safeRawDt * _timeScale;
            _simElapsedTime += simDt;
            _motionPathTime += simDt;

            if (_motionPath != VfxMotionPathMode.Stationary)
            {
                MoveEmittersAlongAnchor(ref world, ComputeEmitterAnchorPosition(_motionPathTime));
            }
            else if (_pendingMotionPositionSync)
            {
                _pendingMotionPositionSync = false;
                SnapEmittersToAnchor(ref world, s_baseEmitterOrigin);
            }

            if (_autoReplay && AreAllEnabledLayersFinished(in world.Particles))
            {
                _autoReplayCooldown += safeRawDt;
                if (_autoReplayCooldown >= _autoReplayInterval)
                {
                    _autoReplayCooldown = 0f;
                    _simElapsedTime = 0f;
                    _motionPathTime = 0f;
                    ResetCompoundEmittersInPlace(ref world);
                }
            }
            else
            {
                _autoReplayCooldown = 0f;
            }

            return simDt;
        }

        if (stepSingleFrame)
        {
            PrepareStepFrame(ref world);
            const float FixedStep = 1f / 60f;
            _simElapsedTime += FixedStep;
            _motionPathTime += FixedStep;
            if (_motionPath != VfxMotionPathMode.Stationary)
            {
                MoveEmittersAlongAnchor(ref world, ComputeEmitterAnchorPosition(_motionPathTime));
            }

            return FixedStep;
        }

        if (_pendingMotionPositionSync)
        {
            _pendingMotionPositionSync = false;
            SnapEmittersToAnchor(ref world, ComputeEmitterAnchorPosition(_motionPathTime));
        }

        return 0f;
    }

    /// <summary>
    /// Pauses playback and deterministically reseeds + fast-forwards all layers of the live compound VFX
    /// to exact simulation time <paramref name="targetTimeSeconds"/>.
    /// </summary>
    public void ScrubToTime(ref EngineWorld world, float targetTimeSeconds)
    {
        float targetT = (float.IsFinite(targetTimeSeconds) && targetTimeSeconds > 0f) ? targetTimeSeconds : 0f;
        _playing = false;
        _simElapsedTime = targetT;
        _motionPathTime = targetT;
        _autoReplayCooldown = 0f;

        Vec3 anchor = ComputeEmitterAnchorPosition(targetT);
        int count = Math.Min(_compoundInstance.Count, VfxDoc.LayerCount);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = _compoundInstance.GetEmitter(i);
            ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in world.Particles, h);
            if (em == null)
            {
                continue;
            }

            VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
            Vec3 layerPos = anchor + layer.LocalOffset;
            em->Position = layerPos;
            em->PrevPosition = layerPos;
            em->Enabled = (byte)((layer.Enabled != 0 && layer.Preset.Enabled != 0) ? 1 : 0);
        }

        VfxDataSystem.ReseedAndFastForwardCompound(
            ref world.Particles,
            in _compoundInstance,
            in VfxDoc.Compound,
            targetT,
            fixedStep: 1f / 60f);

        // Leave paused after deterministic fast-forward
        ApplyEmitterEnableState(ref world);
    }

    public int ResolveEffectiveBurstCount(int countOverride = -1)
    {
        if (countOverride > 0)
        {
            return countOverride;
        }

        if (_customBurstCount > 0)
        {
            return _customBurstCount;
        }

        int initial = VfxDoc.Preset.InitialBurst;
        return initial > 0 ? initial : 24;
    }

    public void TriggerBurst(ref EngineWorld world, int countOverride = -1)
    {
        EmitterHandle target = GetActiveOrFirstEmitter();
        if (!target.IsValid)
        {
            return;
        }

        int count = ResolveEffectiveBurstCount(countOverride);
        ParticleSystem.Burst(ref world.Particles, target, count);
    }

    public void ResetSimulation(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console = null)
    {
        _simElapsedTime = 0f;
        _motionPathTime = 0f;
        _autoReplayCooldown = 0f;
        SpawnActiveEmitter(ref world, projectRoot, ref alloc, stageAssets, console);
    }

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        _stageScene = SceneId.Create(1u, 1u);
        _contextScene = SceneId.Create(4u, 1u);
        RebuildStage(ref world, ref alloc, stageAssets);
    }

    public void SetActive(ref EngineWorld world, bool active)
    {
        _isActive = active;
        if (_camera.IsValid)
        {
            CameraSystem.SetEnabled(ref world.Cameras, _camera, active);
        }

        ApplyEmitterEnableState(ref world);
        SyncPropVisibility(ref world);
    }

    public void RebuildStage(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        ClearFlipbookPreviewTexture(_imguiRenderer);

        if (_contextScene.IsValid && world.Entities.Capacity > 0)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _contextScene, ref alloc.Scratch);
        }

        _sceneContextLoaded = false;
        _loadedSceneContextPath = null;
        _hasSceneContextLook = false;

        if (_stageBuilt)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _stageScene, ref alloc.Scratch);
        }

        _compoundInstance = default;
        _simElapsedTime = 0f;
        _motionPathTime = 0f;
        _autoReplayCooldown = 0f;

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

        // 3. Live Compound Particle Emitters at stage origin
        SpawnActiveEmitter(ref world, stageAssets);
        if (_sceneContextEnabled)
        {
            _sceneContextDirty = true;
        }

        SyncPropVisibility(ref world);
        _stageBuilt = true;
    }

    public void SpawnActiveEmitter(ref EngineWorld world, PreviewStageAssets stageAssets)
    {
        if (_compoundInstance.Count > 0)
        {
            VfxDataSystem.DestroyCompound(ref world, ref _compoundInstance);
        }

        _simElapsedTime = 0f;
        _motionPathTime = 0f;
        _autoReplayCooldown = 0f;

        VfxCompoundData eff = BuildEffectiveStageCompound(in VfxDoc.Compound);
        Vec3 anchor = ComputeEmitterAnchorPosition(0f);

        _compoundInstance = VfxDataSystem.SpawnCompound(
            ref world,
            in eff,
            anchor,
            ownerScene: _stageScene,
            followEntity: EntityId.Invalid,
            gpu: stageAssets.AttachedGpu,
            overrideLayerMask: StageLayerMask,
            forceDisabled: false);

        ApplyEmitterEnableState(ref world);
    }

    public void SpawnActiveEmitter(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console = null)
    {
        _assetsDirty = false;
        EnsureVfxPresetAssetsLoaded(projectRoot, ref world, ref alloc, stageAssets, console ?? _lastConsole);
        SpawnActiveEmitter(ref world, stageAssets);
    }

    public void SyncEmitterLive(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console = null)
    {
        _assetsDirty = false;
        EnsureVfxPresetAssetsLoaded(projectRoot, ref world, ref alloc, stageAssets, console ?? _lastConsole);

        if (_compoundInstance.Count <= 0)
        {
            SpawnActiveEmitter(ref world, stageAssets);
            return;
        }

        VfxCompoundData eff = BuildEffectiveStageCompound(in VfxDoc.Compound);
        Vec3 anchor = ComputeEmitterAnchorPosition(_motionPathTime);

        VfxDataSystem.SyncCompound(
            ref world,
            ref _compoundInstance,
            in eff,
            anchor,
            ownerScene: _stageScene,
            followEntity: EntityId.Invalid,
            gpu: stageAssets.AttachedGpu,
            overrideLayerMask: StageLayerMask,
            forceDisabled: false);

        ApplyEmitterEnableState(ref world);
    }

    private void EnsureVfxPresetAssetsLoaded(
        string projectRoot,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console)
    {
        int layerCount = VfxDoc.LayerCount;
        for (int i = 0; i < layerCount; i++)
        {
            VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
            if (layer.Preset.SpriteRegionName.Length > 0)
            {
                stageAssets.TryEnsureProjectSpriteRegionLoaded(projectRoot, layer.Preset.SpriteRegionName.ToString(), ref world, ref alloc);
            }

            if (layer.Preset.TextureName.Length > 0)
            {
                stageAssets.TryEnsureProjectTextureLoaded(projectRoot, layer.Preset.TextureName.ToString(), ref world, ref alloc);
            }

            if (layer.Preset.CustomShaderName.Length > 0)
            {
                stageAssets.TryEnsureProjectParticleShaderLoaded(
                    projectRoot,
                    layer.Preset.CustomShaderName.ToString(),
                    ref world,
                    console,
                    out _);
            }
        }
    }

    private void EnsureLookPostFxShaderSynced(
        string projectRoot,
        ref EngineWorld world,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console)
    {
        string curKey = LookDoc.Preset.CustomPostFxShaderName.Length > 0
            ? LookDoc.Preset.CustomPostFxShaderName.ToString()
            : string.Empty;

        if (!_pendingLookShaderSync && string.Equals(curKey, _lastSyncedPostFxShaderKey, StringComparison.Ordinal))
        {
            return;
        }

        _pendingLookShaderSync = false;
        _lastSyncedPostFxShaderKey = curKey;

        if (curKey.Length > 0)
        {
            stageAssets.TryEnsureProjectPostFxShaderLoaded(projectRoot, curKey, ref world, console, out _);
        }
    }

    public void GetActiveLightingAndPostFx(GpuContext* gpu, out SceneLighting lighting, out PostFxSettings postFx)
    {
        if (_sceneContextEnabled && _sceneContextLoaded && _hasSceneContextLook && _activeInspectorTab == 0 && !LookDoc.IsDirty)
        {
            LookDataSystem.ApplyTo(in _sceneContextLook, gpu, out lighting, out postFx);
            return;
        }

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
        VfxOverlayResult ovResult = DrawViewportOverlayCore(in world, vpMin, vpSize, out bool scrubbed, out float scrubbedTime, out bool burstsMod, out bool burstsCommit);

        if (ovResult.PlayPauseToggled)
        {
            _pendingSyncEmitter = true;
        }

        if (ovResult.BurstClicked)
        {
            _pendingBurstTrigger = true;
            _pendingBurstOverride = -1;
        }

        if (ovResult.ResetSimClicked)
        {
            _pendingRespawnEmitter = true;
        }

        if (burstsMod)
        {
            VfxDoc.IsDirty = true;
            _pendingSyncEmitter = true;
        }

        if (burstsCommit)
        {
            VfxDoc.CommitUndo();
        }

        if (scrubbed)
        {
            _playing = false;
            _hasPendingScrub = true;
            _pendingScrubTime = scrubbedTime;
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
        _lastConsole = log;
        VfxOverlayResult ovResult = DrawViewportOverlayCore(in world, vpMin, vpSize, out bool scrubbed, out float scrubbedTime, out bool burstsMod, out bool burstsCommit);

        if (ovResult.PlayPauseToggled)
        {
            SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets, log);
        }

        if (ovResult.BurstClicked)
        {
            TriggerBurst(ref world);
        }

        if (ovResult.ResetSimClicked)
        {
            ResetSimulation(ref world, projectRoot, ref alloc, stageAssets, log);
        }

        if (burstsMod)
        {
            VfxDoc.IsDirty = true;
            SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets, log);
            if (!_playing && _simElapsedTime > 0f)
            {
                ScrubToTime(ref world, _simElapsedTime);
            }
        }

        if (burstsCommit)
        {
            VfxDoc.CommitUndo();
        }

        if (scrubbed)
        {
            ScrubToTime(ref world, scrubbedTime);
        }
    }

    private VfxOverlayResult DrawViewportOverlayCore(
        in EngineWorld world,
        Vector2 vpMin,
        Vector2 vpSize,
        out bool scrubbed,
        out float scrubbedTime,
        out bool burstsModified,
        out bool burstsCommitUndo)
    {
        scrubbed = false;
        scrubbedTime = _simElapsedTime;
        burstsModified = false;
        burstsCommitUndo = false;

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
            Vec3 anchor = ComputeEmitterAnchorPosition(_motionPathTime);
            if (_motionPath != VfxMotionPathMode.Stationary)
            {
                DrawMotionPathGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize);
            }

            int layerCount = VfxDoc.LayerCount;
            for (int i = 0; i < layerCount; i++)
            {
                VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
                if (layer.Enabled == 0 && i != VfxDoc.ActiveLayerIndex)
                {
                    continue;
                }

                ViewportGizmos.DrawEmitterShape(
                    draw,
                    in cam->ViewProjMatrix,
                    vpMin,
                    vpSize,
                    anchor + layer.LocalOffset,
                    in layer.Preset);
            }
        }

        // Visualize active point lights from LookDoc
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos0, LookDoc.Preset.Lighting.PointLightColor0, "L0");
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos1, LookDoc.Preset.Lighting.PointLightColor1, "L1");
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos2, LookDoc.Preset.Lighting.PointLightColor2, "L2");
        DrawPointLightGizmo(draw, in cam->ViewProjMatrix, vpMin, vpSize, LookDoc.Preset.Lighting.PointLightPos3, LookDoc.Preset.Lighting.PointLightColor3, "L3");

        draw.PopClipRect();

        float scale = EditorTheme.ActiveScale;
        float timelineHeight = MathF.Round(60f * scale);
        bool canDrawTimeline = _showTimeline &&
                               EditorPreferencesSystem.Current.Overlays.ShowOverlays &&
                               vpSize.X >= 220f &&
                               vpSize.Y >= 160f;
        float reservedBottom = canDrawTimeline ? timelineHeight + MathF.Round(6f * scale) : 0f;

        int liveParticles = GetTotalActiveParticleCount(in world);
        string simState = _playing ? $"{_timeScale:0.##}x" : "Paused";
        string layerInfo = VfxDoc.LayerCount > 1 ? $" · {VfxDoc.LayerCount} layers" : string.Empty;
        string sceneTag = _sceneContextEnabled && _sceneContextLoaded ? " · Scene" : string.Empty;
        VfxOverlayState ovState = new()
        {
            IsPlaying = _playing,
            ShowGrid = _showGrid,
            ShowEmitterShape = _showEmitterShape,
            ShowFloor = _showFloor,
            ShowProps = _showProps,
            Backdrop = _backdrop,
            LiveParticleCount = liveParticles,
            StatsText = $"{EditorIcons.Sparkles}  {liveParticles} particles{layerInfo}{sceneTag} · {simState} · RMB/Alt+LMB Orbit · F Reset",
            StatsAccentDot = _playing ? EditorTheme.Success : EditorTheme.Warning,
            ViewMatrix = cam->ViewMatrix,
            TimeScale = _timeScale,
            AutoReplay = _autoReplay,
            AutoReplayInterval = _autoReplayInterval,
            MotionPath = _motionPath,
            MotionSpeed = _motionSpeed,
            MotionRadius = _motionRadius,
            SceneContextEnabled = _sceneContextEnabled,
            ShowTimeline = _showTimeline,
            BurstCount = ResolveEffectiveBurstCount(),
            BottomReservedHeight = reservedBottom,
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

        if (ovResult.TimeScaleChanged)
        {
            TimeScale = ovState.TimeScale;
        }

        if (ovResult.AutoReplayChanged)
        {
            AutoReplay = ovState.AutoReplay;
        }

        if (ovResult.AutoReplayIntervalChanged)
        {
            AutoReplayInterval = ovState.AutoReplayInterval;
        }

        if (ovResult.MotionPathChanged)
        {
            MotionPath = ovState.MotionPath;
        }

        if (ovResult.MotionParamsChanged)
        {
            MotionSpeed = ovState.MotionSpeed;
            MotionRadius = ovState.MotionRadius;
        }

        if (ovResult.SceneContextChanged)
        {
            SceneContextEnabled = ovState.SceneContextEnabled;
        }

        if (ovResult.ShowTimelineChanged)
        {
            _showTimeline = ovState.ShowTimeline;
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

        // Docked deterministic timeline scrubber overlay (drawn AFTER DrawVfxOverlays and registered in overlay hit-mask)
        if (canDrawTimeline)
        {
            DrawDockedTimelineOverlay(
                vpMin,
                vpSize,
                timelineHeight,
                EditorPreferencesSystem.Current.Overlays.Opacity,
                out scrubbed,
                out scrubbedTime,
                out burstsModified,
                out burstsCommitUndo);
        }

        return ovResult;
    }

    private void DrawDockedTimelineOverlay(
        Vector2 vpMin,
        Vector2 vpSize,
        float height,
        float opacity,
        out bool scrubbed,
        out float scrubbedTime,
        out bool burstsModified,
        out bool commitUndo)
    {
        scrubbed = false;
        scrubbedTime = _simElapsedTime;
        burstsModified = false;
        commitUndo = false;

        float scale = EditorTheme.ActiveScale;
        float inset = MathF.Round(8f * scale);
        float width = MathF.Max(180f, vpSize.X - inset * 2f);
        Vector2 pos = new(vpMin.X + inset, vpMin.Y + vpSize.Y - height - inset);

        float clampedAlpha = Math.Clamp(opacity, 0.35f, 0.96f);
        Vector4 bg = new(EditorTheme.BgOverlay.X, EditorTheme.BgOverlay.Y, EditorTheme.BgOverlay.Z, clampedAlpha);
        Vector4 borderCol = EditorTheme.IsLightTheme
            ? new Vector4(EditorTheme.BorderSubtle.X, EditorTheme.BorderSubtle.Y, EditorTheme.BorderSubtle.Z, 0.90f)
            : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.55f);

        ImGui.SetCursorScreenPos(pos);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, bg);
        ImGui.PushStyleColor(ImGuiCol.Border, borderCol);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, MathF.Max(4f, ImGui.GetStyle().ChildRounding + 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 5f));

        ImGuiWindowFlags winFlags = ImGuiWindowFlags.NoScrollbar |
                                    ImGuiWindowFlags.NoScrollWithMouse |
                                    ImGuiWindowFlags.NoSavedSettings;
        if (ImGui.BeginChild("##OvVfxTimelineBar", new Vector2(width, height), ImGuiChildFlags.Borders, winFlags))
        {
            ref VfxPresetData activePreset = ref VfxDoc.Preset;
            float dur = activePreset.Duration > 0f ? activePreset.StartDelay + activePreset.Duration : 0f;
            EditorVfxWidgets.DrawPlaybackTimeline(
                "VfxViewportTimeline",
                _simElapsedTime,
                dur,
                _playing,
                ref activePreset,
                out scrubbedTime,
                out scrubbed,
                out burstsModified,
                out commitUndo,
                new Vector2(MathF.Max(140f, ImGui.GetContentRegionAvail().X), MathF.Max(26f, height - 10f)));

            Vector2 childMin = ImGui.GetWindowPos();
            Vector2 childMax = childMin + ImGui.GetWindowSize();
            bool hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.ChildWindows);
            bool active = ImGui.IsAnyItemActive();
            EditorViewportOverlays.RegisterExternalOverlayRect(childMin, childMax, hovered, active);
        }

        ImGui.EndChild();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);
    }

    public void DrawViewportToolbar(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets, EditorConsoleLog log)
    {
        _ = projectRoot;
        _ = alloc;
        _ = stageAssets;
        _lastConsole = log;

        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        string status = _playing ? "Playing" : "Paused";
        ImGui.TextUnformatted($"{EditorIcons.Sparkles}  VFX & Look Stage  ·  {status}  ·  {GetTotalActiveParticleCount(in world)} particles");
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
        _lastConsole = log;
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
        int liveCount = GetTotalActiveParticleCount(in world);
        EditorUi.DrawInspectorHeader(
            EditorIcons.Sparkles,
            EditorTheme.KindVfx,
            "VFX & Look Stage",
            $"{liveCount} Live",
            _playing ? EditorTheme.Success : EditorTheme.Warning,
            $"{vfxStem}{(VfxDoc.IsDirty ? "*" : "")}  ·  {lookStem}{(LookDoc.IsDirty ? "*" : "")}");

        // Compound Multi-Emitter Layers section
        DrawEmitterLayersSection(ref world, projectRoot, ref alloc, stageAssets, log);

        if (EditorUi.BeginSection("VfxStarterPresets", EditorIcons.Flame, "VFX Starter Presets", defaultOpen: true))
        {
            if (EditorUi.PresetCardButton("PresetSparks", EditorIcons.Sparkles, new Vector4(1.00f, 0.78f, 0.28f, 1f), "Golden Sparks", "Stretched additive embers with HDR gradient"))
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

            if (EditorUi.PresetCardButton("PresetCompoundBlast", EditorIcons.Layers, new Vector4(1.00f, 0.56f, 0.18f, 1f), "Compound Explosion", "3-layer one-shot: Core Flash + Embers + Smoke"))
            {
                ApplyCompoundExplosionTemplate(ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied compound VFX template: Compound Explosion (3 layers)");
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

    private void DrawEmitterLayersSection(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog log)
    {
        int layerCount = VfxDoc.LayerCount;
        bool open = EditorUi.BeginSectionWithAction(
            "VfxEmitterLayers",
            $"Emitter Layers ({layerCount}/{VfxCompoundData.MaxLayers})",
            EditorIcons.Layers,
            EditorIcons.Plus,
            "Add new emitter layer (up to 8)",
            out bool addHeaderClicked,
            defaultOpen: true);

        bool layersChanged = false;
        if (addHeaderClicked && layerCount < VfxCompoundData.MaxLayers)
        {
            if (VfxDoc.AddLayer())
            {
                layersChanged = true;
                SelectVfxTab();
                log.Info($"Added VFX emitter layer #{VfxDoc.LayerCount}.");
            }
        }

        if (open)
        {
            float btnH = MathF.Round(22f * EditorTheme.ActiveScale);
            int activeIdx = VfxDoc.ActiveLayerIndex;

            if (EditorUi.ToolbarButton("VfxLayerAdd", EditorIcons.Plus, "Add", "Add a new emitter layer", enabled: layerCount < VfxCompoundData.MaxLayers, height: btnH))
            {
                if (VfxDoc.AddLayer())
                {
                    layersChanged = true;
                    SelectVfxTab();
                }
            }

            ImGui.SameLine(0f, 3f);
            if (EditorUi.ToolbarButton("VfxLayerDup", EditorIcons.Copy, null, "Duplicate active emitter layer", enabled: layerCount < VfxCompoundData.MaxLayers, height: btnH))
            {
                if (VfxDoc.DuplicateLayer(activeIdx))
                {
                    layersChanged = true;
                    SelectVfxTab();
                }
            }

            ImGui.SameLine(0f, 3f);
            if (EditorUi.ToolbarButton("VfxLayerUp", EditorIcons.ArrowUp, null, "Move layer up", enabled: activeIdx > 0, height: btnH))
            {
                if (VfxDoc.MoveLayer(activeIdx, -1))
                {
                    layersChanged = true;
                }
            }

            ImGui.SameLine(0f, 3f);
            if (EditorUi.ToolbarButton("VfxLayerDn", EditorIcons.ArrowDown, null, "Move layer down", enabled: activeIdx + 1 < layerCount, height: btnH))
            {
                if (VfxDoc.MoveLayer(activeIdx, 1))
                {
                    layersChanged = true;
                }
            }

            ImGui.SameLine(0f, 3f);
            if (EditorUi.ToolbarButton("VfxLayerDel", EditorIcons.Trash, null, "Delete active emitter layer (min 1)", enabled: layerCount > 1, height: btnH))
            {
                if (VfxDoc.RemoveLayer(activeIdx))
                {
                    layersChanged = true;
                }
            }

            ImGui.Dummy(new Vector2(0f, 3f));

            // Optional compound root name when multi-layer
            if (VfxDoc.IsCompound && EditorUi.BeginPropertyGrid("VfxCompoundNameGrid", 82f))
            {
                if (EditorUi.PropertyText("Effect Name", ref VfxDoc.Compound.Name, out bool compNameCommit, "Root compound .vfx.json name"))
                {
                    VfxDoc.IsDirty = true;
                }

                if (compNameCommit)
                {
                    VfxDoc.CommitUndo();
                }

                EditorUi.EndPropertyGrid();
                ImGui.Dummy(new Vector2(0f, 2f));
            }

            // Layer list with Eye toggle + active particle count badge
            layerCount = VfxDoc.LayerCount;
            activeIdx = VfxDoc.ActiveLayerIndex;
            int pendingDuplicate = -1;
            int pendingDelete = -1;
            int pendingMoveFrom = -1;
            int pendingMoveDelta = 0;

            for (int i = 0; i < layerCount; i++)
            {
                ImGui.PushID(i);
                VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
                bool isSelected = i == activeIdx;
                bool isLayerEnabled = VfxDoc.IsCompound ? layer.Enabled != 0 : (layer.Enabled != 0 && layer.Preset.Enabled != 0);
                int layerParticles = ParticleSystem.GetEmitterActiveParticleCount(in world.Particles, _compoundInstance.GetEmitter(i));
                string layerName = layer.Preset.Name.Length > 0 ? layer.Preset.Name.ToString() : $"Layer {i + 1}";

                bool visibleFlag = isLayerEnabled;
                string ctxId = $"##VfxLayerCtx_{i}";
                HierarchyRowResult row = EditorUi.DrawHierarchyRow(
                    rowIndex: i,
                    depth: 0,
                    icon: EditorIcons.Sparkles,
                    iconColor: isLayerEnabled ? EditorTheme.KindVfx : EditorTheme.TextMuted,
                    label: $"{layerName}  ({layerParticles})",
                    selected: isSelected,
                    muted: !isLayerEnabled,
                    showEye: true,
                    visible: ref visibleFlag,
                    showFocusButton: false,
                    contextPopupId: ctxId,
                    tooltip: $"Layer #{i + 1}: {layerName}\nOffset: ({layer.LocalOffset.X:0.##}, {layer.LocalOffset.Y:0.##}, {layer.LocalOffset.Z:0.##})\nLive particles: {layerParticles}");

                if (row.SelectedClicked)
                {
                    VfxDoc.ActiveLayerIndex = i;
                    SelectVfxTab();
                }

                if (row.VisibilityToggled)
                {
                    if (VfxDoc.SetLayerEnabled(i, visibleFlag))
                    {
                        layersChanged = true;
                    }
                }

                if (ImGui.BeginPopup(ctxId))
                {
                    if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate Layer", string.Empty, false, layerCount < VfxCompoundData.MaxLayers))
                    {
                        pendingDuplicate = i;
                    }

                    if (ImGui.MenuItem(EditorIcons.ArrowUp + "  Move Up", string.Empty, false, i > 0))
                    {
                        pendingMoveFrom = i;
                        pendingMoveDelta = -1;
                    }

                    if (ImGui.MenuItem(EditorIcons.ArrowDown + "  Move Down", string.Empty, false, i + 1 < layerCount))
                    {
                        pendingMoveFrom = i;
                        pendingMoveDelta = 1;
                    }

                    ImGui.Separator();
                    if (ImGui.MenuItem(EditorIcons.Trash + "  Delete Layer", string.Empty, false, layerCount > 1))
                    {
                        pendingDelete = i;
                    }

                    ImGui.EndPopup();
                }

                ImGui.PopID();
            }

            if (pendingDuplicate >= 0 && VfxDoc.DuplicateLayer(pendingDuplicate))
            {
                layersChanged = true;
            }
            else if (pendingMoveFrom >= 0 && VfxDoc.MoveLayer(pendingMoveFrom, pendingMoveDelta))
            {
                layersChanged = true;
            }
            else if (pendingDelete >= 0 && VfxDoc.RemoveLayer(pendingDelete))
            {
                layersChanged = true;
            }

            // Active layer LocalOffset editor directly in the Hierarchy Layers panel
            ImGui.Dummy(new Vector2(0f, 3f));
            if (EditorUi.BeginPropertyGrid("VfxLayerOffsetGrid", 82f))
            {
                ref VfxLayerData activeLayer = ref VfxDoc.ActiveLayer;
                Vec3 offset = activeLayer.LocalOffset;
                if (EditorUi.PropertyVec3("Local Offset", ref offset, out bool offsetCommit, 0.02f, 0f, -50f, 50f, "%.2f", "Position offset of the active layer relative to the VFX anchor"))
                {
                    if (VfxDoc.SetLayerOffset(VfxDoc.ActiveLayerIndex, offset, commitUndo: false))
                    {
                        layersChanged = true;
                    }
                }

                if (offsetCommit)
                {
                    VfxDoc.CommitUndo();
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (layersChanged)
        {
            SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets, log);
        }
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

        DrawInspectorSubTabBar();
        ImGui.Dummy(new Vector2(0f, 4f));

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
            DrawPostFxInspector(ref world, projectRoot, stageAssets, assetBrowser);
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
        _pendingLookShaderSync = true;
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
            _pendingLookShaderSync = true;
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
            _pendingLookShaderSync = true;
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
        string headerBadge = VfxDoc.LayerCount > 1
            ? $"L{VfxDoc.ActiveLayerIndex + 1}/{VfxDoc.LayerCount} · {p.Shape}"
            : p.Shape.ToString();
        EditorUi.DrawInspectorHeader(EditorIcons.Sparkles, EditorTheme.KindVfx, emitterTitle, headerBadge, EditorTheme.KindVfx);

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
                if (!VfxDoc.IsCompound && VfxDoc.ActiveLayerIndex == 0)
                {
                    VfxDoc.Compound.Layers[0].Enabled = p.Enabled;
                }

                changed = true;
                commit = true;
            }

            if (EditorUi.PropertyByteBool("World Space", ref p.WorldSpace))
            {
                changed = true;
                commit = true;
            }

            if (EditorUi.PropertyLayerMask(
                "Layer Mask",
                ref p.LayerMask,
                out bool maskCommit,
                "32-bit hex camera visibility mask saved to .vfx.json (preview stage isolation does not overwrite this value)"))
            {
                changed = true;
            }

            commit |= maskCommit;

            EditorUi.EndPropertyGrid();
        }

        ImGui.Dummy(new Vector2(0f, 4f));

        // 1. Lifecycle & Emission (Particle v2)
        if (EditorUi.BeginSection("VfxEmission", EditorIcons.Flame, "Lifecycle & Emission", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("VfxEmissionGrid", 108f))
            {
                changed |= EditorUi.PropertyFloat("Duration (s)", ref p.Duration, out bool cDur, 0.05f, 0f, 120f, "%.2f", "0 = continuous/infinite emitter");
                commit |= cDur;

                if (EditorUi.PropertyByteBool("Looping", ref p.Looping, "Repeat emission when Duration > 0 (disable for one-shot bursts)"))
                {
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyFloat("Start Delay (s)", ref p.StartDelay, out bool cDelay, 0.02f, 0f, 30f, "%.2f", "Seconds before emission and bursts begin");
                commit |= cDelay;

                if (EditorUi.PropertyByteBool("Prewarm", ref p.Prewarm, "Deterministically pre-simulate one full cycle on spawn"))
                {
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyFloat("Emit Rate (/s)", ref p.EmitRate, out bool cRate, 0.5f, 0f, 5000f, "%.1f");
                commit |= cRate;

                changed |= EditorUi.PropertyFloat("Rate / Distance", ref p.RateOverDistance, out bool cRod, 0.25f, 0f, 500f, "%.2f", "Particles spawned per world unit of emitter travel");
                commit |= cRod;

                changed |= EditorUi.PropertyDragInt("Initial Burst", ref p.InitialBurst, out bool cBurst, 1f, 0, 2000);
                commit |= cBurst;

                changed |= EditorUi.PropertyDragInt("Max Particles", ref p.PerEmitterMaxParticles, out bool cMaxP, 1f, 0, 16384, "Per-emitter particle cap (0 = unlimited within table capacity)");
                commit |= cMaxP;

                changed |= EditorUi.PropertyVec3("Shape Extents", ref p.ShapeExtents, out bool cExt, 0.02f, 0.3f, 0f, 50f);
                commit |= cExt;

                changed |= EditorUi.PropertyVec3("Base Direction", ref p.BaseDirection, out bool cDir, 0.02f, 0f, -1f, 1f);
                commit |= cDir;

                float spreadDeg = p.SpreadAngleRad * DetMath.Rad2Deg;
                if (EditorUi.PropertySliderFloat("Spread (deg)", ref spreadDeg, 0f, 180f, out bool cSpr, "%.1f°"))
                {
                    p.SpreadAngleRad = spreadDeg * DetMath.Deg2Rad;
                    changed = true;
                }

                commit |= cSpr;

                int seed = (int)Math.Clamp(p.Seed, 1u, (uint)int.MaxValue);
                if (EditorUi.PropertyDragInt("Seed", ref seed, out bool cSeed, 1f, 1, int.MaxValue))
                {
                    p.Seed = (uint)Math.Max(1, seed);
                    changed = true;
                }

                commit |= cSeed;

                EditorUi.EndPropertyGrid();
            }

            // Quick interactive burst trigger + custom burst count
            ImGui.Dummy(new Vector2(0f, 3f));
            float burstBtnH = MathF.Round(22f * EditorTheme.ActiveScale);
            int effBurst = ResolveEffectiveBurstCount();
            if (EditorUi.ToolbarButton(
                "VfxQuickBurst",
                EditorIcons.Flame,
                $"Burst (+{effBurst})",
                "Emit an immediate burst on the active emitter layer",
                height: burstBtnH))
            {
                TriggerBurst(ref world);
            }

            ImGui.SameLine(0f, 6f);
            ImGui.SetNextItemWidth(MathF.Max(70f, ImGui.GetContentRegionAvail().X));
            int customBurst = _customBurstCount;
            if (EditorUi.NumericDragInt("##CustomBurstCnt", ref customBurst, out _, 1f, 0, 2000, customBurst > 0 ? "Custom: %d" : "Custom: Auto"))
            {
                _customBurstCount = Math.Clamp(customBurst, 0, 2000);
            }

            EditorUi.Tooltip("Override burst button particle count (0 = use Initial Burst, or 24 if Initial Burst is 0)");

            // Scheduled Burst Events (0..8)
            ImGui.Dummy(new Vector2(0f, 4f));
            DrawScheduledBurstsSubSection(ref p, ref changed, ref commit);

            EditorUi.EndSection();
        }

        // 2. Lifetime, Speed, Size & Rotation (Particle v2)
        if (EditorUi.BeginSection("VfxLife", EditorIcons.Activity, "Lifetime, Size & Rotation", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("VfxLifeGrid", 112f))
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

                if (p.UseSizeCurve == 0)
                {
                    changed |= EditorUi.PropertyFloat("End Size Min", ref p.EndSizeMin, out bool c7, 0.01f, 0f, 20f, "%.3f");
                    commit |= c7;
                    changed |= EditorUi.PropertyFloat("End Size Max", ref p.EndSizeMax, out bool c8, 0.01f, 0f, 20f, "%.3f");
                    commit |= c8;
                    if (p.EndSizeMax < p.EndSizeMin)
                    {
                        p.EndSizeMax = p.EndSizeMin;
                    }
                }

                float startRotMinDeg = p.StartRotationMin * DetMath.Rad2Deg;
                if (EditorUi.PropertyFloat("Start Rot Min", ref startRotMinDeg, out bool cSrMin, 1f, -360f, 360f, "%.1f°", "Initial particle rotation minimum (degrees)"))
                {
                    p.StartRotationMin = startRotMinDeg * DetMath.Deg2Rad;
                    if (p.StartRotationMax < p.StartRotationMin)
                    {
                        p.StartRotationMax = p.StartRotationMin;
                    }

                    changed = true;
                }

                commit |= cSrMin;

                float startRotMaxDeg = p.StartRotationMax * DetMath.Rad2Deg;
                if (EditorUi.PropertyFloat("Start Rot Max", ref startRotMaxDeg, out bool cSrMax, 1f, -360f, 360f, "%.1f°", "Initial particle rotation maximum (degrees)"))
                {
                    p.StartRotationMax = startRotMaxDeg * DetMath.Deg2Rad;
                    if (p.StartRotationMax < p.StartRotationMin)
                    {
                        p.StartRotationMin = p.StartRotationMax;
                    }

                    changed = true;
                }

                commit |= cSrMax;

                changed |= EditorUi.PropertyFloat("Angular Min", ref p.AngularVelMin, out bool c9, 0.05f, -30f, 30f, "%.2f");
                commit |= c9;
                changed |= EditorUi.PropertyFloat("Angular Max", ref p.AngularVelMax, out bool c10, 0.05f, -30f, 30f, "%.2f");
                commit |= c10;
                if (p.AngularVelMax < p.AngularVelMin)
                {
                    p.AngularVelMax = p.AngularVelMin;
                }

                if (EditorUi.PropertyByteBool("Stretched", ref p.StretchedBillboard, "Align & stretch billboard along projected particle velocity"))
                {
                    if (p.StretchedBillboard != 0 && p.VelocityStretchScale <= 0f)
                    {
                        p.VelocityStretchScale = ParticleSystem.DefaultVelocityStretchScale;
                    }
                    else if (p.StretchedBillboard == 0)
                    {
                        p.VelocityStretchScale = 0f;
                    }

                    changed = true;
                    commit = true;
                }

                if (EditorUi.PropertyFloat(
                    "Stretch Scale",
                    ref p.VelocityStretchScale,
                    out bool cStretch,
                    0.05f,
                    0f,
                    20f,
                    "%.2f",
                    "Velocity-aligned stretch multiplier (0 = off; >0 enables stretched billboards)"))
                {
                    p.StretchedBillboard = (byte)(p.VelocityStretchScale > 1e-4f ? 1 : 0);
                    changed = true;
                }

                commit |= cStretch;

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        // 3. Forces, Color Gradient & Curves (Particle v2 + EditorVfxWidgets)
        if (EditorUi.BeginSection("VfxForces", EditorIcons.Palette, "Forces, Color & Curves", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("VfxForcesGrid", 112f))
            {
                changed |= EditorUi.PropertyVec3("Gravity", ref p.Gravity, out bool c1, 0.05f, 0f);
                commit |= c1;

                changed |= EditorUi.PropertyFloat("Drag", ref p.Drag, out bool c2, 0.02f, 0f, 20f, "%.2f");
                commit |= c2;

                changed |= EditorUi.PropertyFloat("Turbulence", ref p.Turbulence, out bool c3, 0.02f, 0f, 20f, "%.2f");
                commit |= c3;

                if (EditorUi.PropertyByteBool("Color Gradient", ref p.UseColorGradient, "Use 8-stop HDR color gradient instead of 2-color linear lerp"))
                {
                    if (p.UseColorGradient != 0 && p.ColorGradient.Count < 2)
                    {
                        p.ColorGradient = ColorGradient8.DefaultTwoStop(p.StartColor, p.EndColor);
                    }

                    changed = true;
                    commit = true;
                }

                if (p.UseColorGradient == 0)
                {
                    changed |= EditorUi.PropertyColor4("Start Color", ref p.StartColor, out bool c4);
                    commit |= c4;

                    changed |= EditorUi.PropertyColor4("End Color", ref p.EndColor, out bool c5);
                    commit |= c5;
                }

                EditorUi.EndPropertyGrid();
            }

            if (p.UseColorGradient == 0)
            {
                if (EditorUi.ToolbarButton(
                    "VfxCopyToGrad",
                    EditorIcons.Palette,
                    "Copy Start/End → Gradient",
                    "Initialize 2-stop HDR Color Gradient from Start Color & End Color and enable Gradient mode",
                    height: MathF.Round(22f * EditorTheme.ActiveScale)))
                {
                    p.ColorGradient = ColorGradient8.DefaultTwoStop(p.StartColor, p.EndColor);
                    p.UseColorGradient = 1;
                    changed = true;
                    commit = true;
                }
            }
            else
            {
                ImGui.Dummy(new Vector2(0f, 2f));
                if (EditorVfxWidgets.DrawColorGradientEditor("VfxColorGradientEditor", ref p.ColorGradient, out bool gradCommit))
                {
                    changed = true;
                }

                commit |= gradCommit;
            }

            ImGui.Dummy(new Vector2(0f, 5f));

            // Size Curve over Lifetime
            if (EditorUi.BeginPropertyGrid("VfxSizeCurveToggleGrid", 112f))
            {
                if (EditorUi.PropertyByteBool("Size Curve", ref p.UseSizeCurve, "Multiply StartSize by 8-key FloatCurve8 over normalized particle lifetime"))
                {
                    if (p.UseSizeCurve != 0 && p.SizeCurve.Count <= 0)
                    {
                        p.SizeCurve = FloatCurve8.DefaultLinear(1f, 0.1f);
                    }

                    changed = true;
                    commit = true;
                }

                EditorUi.EndPropertyGrid();
            }

            if (p.UseSizeCurve != 0)
            {
                if (EditorVfxWidgets.DrawFloatCurveEditor("VfxSizeCurveEditor", ref p.SizeCurve, 0f, 3f, out bool sizeCommit))
                {
                    changed = true;
                }

                commit |= sizeCommit;
            }

            ImGui.Dummy(new Vector2(0f, 4f));

            // Speed Curve over Lifetime
            if (EditorUi.BeginPropertyGrid("VfxSpeedCurveToggleGrid", 112f))
            {
                if (EditorUi.PropertyByteBool("Speed Curve", ref p.UseSpeedCurve, "Multiply particle integration speed by 8-key FloatCurve8 over lifetime"))
                {
                    if (p.UseSpeedCurve != 0 && p.SpeedCurve.Count <= 0)
                    {
                        p.SpeedCurve = FloatCurve8.DefaultConstant(1f);
                    }

                    changed = true;
                    commit = true;
                }

                EditorUi.EndPropertyGrid();
            }

            if (p.UseSpeedCurve != 0)
            {
                if (EditorVfxWidgets.DrawFloatCurveEditor("VfxSpeedCurveEditor", ref p.SpeedCurve, 0f, 3f, out bool speedCommit))
                {
                    changed = true;
                }

                commit |= speedCommit;
            }

            EditorUi.EndSection();
        }

        // 4. Flipbook, Textures & Shaders (Live Custom Shader Compilation + Error Badge + CustomParams)
        string curVfxShader = p.CustomShaderName.Length > 0 ? p.CustomShaderName.ToString() : string.Empty;
        bool hasParticleShaderError = curVfxShader.Length > 0 && stageAssets.TryGetParticleShaderCompileError(curVfxShader, out string particleShaderErr);
        if (!hasParticleShaderError)
        {
            particleShaderErr = string.Empty;
        }

        bool flipbookSectionDefaultOpen = hasParticleShaderError || p.AtlasColumns > 1 || p.AtlasRows > 1 || curVfxShader.Length > 0;
        if (EditorUi.BeginSection("VfxFlipbook", EditorIcons.Image, "Flipbook, Textures & Shaders", defaultOpen: flipbookSectionDefaultOpen))
        {
            if (EditorUi.BeginPropertyGrid("VfxFlipbookGrid", 112f))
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

                IReadOnlyList<AssetPickerOption>? shaderOptions = assetBrowser?.ShaderPickerOptions;
                AssetPickerResult shaderPick = EditorUi.AssetPickerCombo(
                    "VfxCustomShaderPicker",
                    "Custom Shader",
                    curVfxShader,
                    shaderOptions,
                    emptyDisplayLabel: "(None / Built-in Particle)",
                    emptyListHint: "No .hlsl shaders found in assets/ or raw_assets/",
                    rowTooltip: "Optional custom particle HLSL shader compiled live with zero game build (empty = built-in particle shader)",
                    missingTooltip: $"Shader '{curVfxShader.Trim()}' was not found among project .hlsl files under assets/ or raw_assets/.\nCustom runtime shader key is preserved; pick a project shader or (None / Built-in Particle) to clear.",
                    customIcon: EditorIcons.FileCode,
                    caseSensitiveMatch: true);
                if (shaderPick.Changed)
                {
                    p.CustomShaderName = FixedString256.From(shaderPick.NewValue);
                    curVfxShader = shaderPick.NewValue;
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyVec4(
                    "Custom Params",
                    ref p.CustomParams,
                    out bool cParams,
                    0.02f,
                    Vec4.Zero,
                    tooltip: "Per-emitter Vec4 custom parameters forwarded to ParticleGpuInstance.CustomParams (TEXCOORD4)");
                commit |= cParams;

                EditorUi.EndPropertyGrid();
            }

            // Inline shader compile status / error badge
            if (curVfxShader.Length > 0)
            {
                if (stageAssets.TryGetParticleShaderCompileError(curVfxShader, out string liveErr))
                {
                    DrawShaderErrorBadge(
                        "Particle Shader Compile Error",
                        liveErr,
                        "Falling back safely to built-in particle shader until fixed.");
                }
                else if (stageAssets.TryGetCompiledProjectShader(curVfxShader, ShaderVertexLayout.InstancedQuad, out _))
                {
                    DrawShaderCompiledBadge($"Live compiled: {curVfxShader}");
                }
            }

            // Interactive Flipbook Atlas Preview widget
            ImGui.Dummy(new Vector2(0f, 4f));
            ImTextureID previewTexId = ResolveFlipbookPreviewTexture(in world, stageAssets, in p, out Vector2 uvMin, out Vector2 uvMax);
            int previewCols = Math.Max(1, (int)p.AtlasColumns);
            int previewRows = Math.Max(1, (int)p.AtlasRows);
            int highlightFrame = ComputePreviewFlipbookFrame(in p, previewCols, previewRows);
            EditorVfxWidgets.DrawFlipbookAtlasPreview(
                "VfxFlipbookAtlasPreview",
                previewTexId,
                previewCols,
                previewRows,
                p.FlipbookFrameCount,
                highlightFrame,
                uvMin,
                uvMax);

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

    private static void DrawScheduledBurstsSubSection(ref VfxPresetData p, ref bool changed, ref bool commit)
    {
        int burstCount = Math.Clamp(p.BurstCount, 0, ParticleBurstEvent.MaxBursts);
        bool open = EditorUi.BeginSectionWithAction(
            "VfxScheduledBursts",
            $"Scheduled Bursts ({burstCount}/{ParticleBurstEvent.MaxBursts})",
            EditorIcons.Zap,
            EditorIcons.Plus,
            "Add scheduled burst event (up to 8)",
            out bool addClicked,
            defaultOpen: burstCount > 0);

        if (addClicked && burstCount < ParticleBurstEvent.MaxBursts)
        {
            float defaultTime = burstCount > 0 ? p.Bursts[burstCount - 1].Time + 0.25f : 0f;
            p.Bursts[burstCount] = ParticleBurstEvent.Create(defaultTime, 24, cycles: 1, interval: 0f, probability: 1f);
            p.BurstCount = burstCount + 1;
            burstCount = p.BurstCount;
            changed = true;
            commit = true;
        }

        if (!open)
        {
            return;
        }

        if (burstCount == 0)
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("No scheduled bursts. Click + above or on the Timeline.");
        }
        else
        {
            int removeIdx = -1;
            for (int b = 0; b < burstCount; b++)
            {
                ImGui.PushID(b);
                ParticleBurstEvent ev = p.Bursts[b];
                bool rowChanged = false;

                ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 4f));
                if (ImGui.BeginChild("##BurstCard", new Vector2(0f, 0f), ImGuiChildFlags.Borders | ImGuiChildFlags.AutoResizeY))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted($"Burst #{b}");
                    ImGui.SameLine();
                    float delX = ImGui.GetCursorPosX() + MathF.Max(4f, ImGui.GetContentRegionAvail().X - 24f);
                    if (delX > ImGui.GetCursorPosX())
                    {
                        ImGui.SetCursorPosX(delX);
                    }

                    if (EditorUi.ToolbarButton("BurstDel", EditorIcons.Trash, null, "Remove burst", height: 20f))
                    {
                        removeIdx = b;
                    }

                    if (EditorUi.BeginPropertyGrid($"BurstGrid_{b}", 78f))
                    {
                        rowChanged |= EditorUi.PropertyFloat("Time (s)", ref ev.Time, out bool cT, 0.02f, 0f, 120f, "%.2f");
                        commit |= cT;
                        rowChanged |= EditorUi.PropertyDragInt("Count", ref ev.Count, out bool cC, 1f, 0, 2000);
                        commit |= cC;
                        rowChanged |= EditorUi.PropertyDragInt("Cycles", ref ev.Cycles, out bool cCy, 1f, 0, 999, "0 = infinite cycles while active");
                        commit |= cCy;
                        rowChanged |= EditorUi.PropertyFloat("Interval", ref ev.Interval, out bool cInt, 0.02f, 0f, 60f, "%.2f");
                        commit |= cInt;
                        rowChanged |= EditorUi.PropertySliderFloat("Probability", ref ev.Probability, 0f, 1f, out bool cPr, "%.2f");
                        commit |= cPr;
                        EditorUi.EndPropertyGrid();
                    }
                }

                ImGui.EndChild();
                ImGui.PopStyleVar();
                ImGui.PopStyleColor();

                if (rowChanged)
                {
                    ev.Time = MathF.Max(0f, ev.Time);
                    ev.Count = Math.Max(0, ev.Count);
                    ev.Cycles = Math.Max(0, ev.Cycles);
                    ev.Interval = MathF.Max(0f, ev.Interval);
                    ev.Probability = Math.Clamp(ev.Probability, 0f, 1f);
                    p.Bursts[b] = ev;
                    changed = true;
                }

                ImGui.PopID();
            }

            if (removeIdx >= 0 && removeIdx < burstCount)
            {
                for (int k = removeIdx; k < burstCount - 1; k++)
                {
                    p.Bursts[k] = p.Bursts[k + 1];
                }

                p.Bursts[burstCount - 1] = default;
                p.BurstCount = burstCount - 1;
                changed = true;
                commit = true;
            }
        }

        EditorUi.EndSection();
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

    private void DrawPostFxInspector(ref EngineWorld world, string projectRoot, PreviewStageAssets stageAssets, AssetBrowserPanel? assetBrowser)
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

        string curPostShader = LookDoc.Preset.CustomPostFxShaderName.Length > 0
            ? LookDoc.Preset.CustomPostFxShaderName.ToString()
            : string.Empty;
        bool hasPostFxError = curPostShader.Length > 0 && stageAssets.TryGetPostFxShaderCompileError(curPostShader, out _);

        if (EditorUi.BeginSection("PostFxCustom", EditorIcons.FileCode, "Custom Post-FX Shader", defaultOpen: hasPostFxError || curPostShader.Length > 0))
        {
            if (EditorUi.BeginPropertyGrid("PostFxCustomGrid"))
            {
                AssetPickerResult postShaderPick = EditorUi.AssetPickerCombo(
                    "LookCustomPostFxShaderPicker",
                    "Shader Name",
                    curPostShader,
                    assetBrowser?.ShaderPickerOptions,
                    emptyDisplayLabel: "(None / Built-in Post-FX)",
                    emptyListHint: "No .hlsl shaders found in assets/ or raw_assets/",
                    rowTooltip: "Optional custom FullscreenPostFx HLSL shader compiled live with zero game build (empty = built-in Post-FX)",
                    missingTooltip: $"Post-FX shader '{curPostShader.Trim()}' was not found among project .hlsl files under assets/ or raw_assets/.\nCustom runtime shader key is preserved; pick a project shader or (None / Built-in Post-FX) to clear.",
                    customIcon: EditorIcons.FileCode,
                    caseSensitiveMatch: true);
                if (postShaderPick.Changed)
                {
                    LookDoc.Preset.CustomPostFxShaderName = FixedString256.From(postShaderPick.NewValue);
                    curPostShader = postShaderPick.NewValue;
                    _pendingLookShaderSync = true;
                    LookDoc.IsDirty = true;
                    commit = true;

                    if (curPostShader.Length > 0)
                    {
                        stageAssets.TryEnsureProjectPostFxShaderLoaded(projectRoot, curPostShader, ref world, _lastConsole, out _);
                    }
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

            if (curPostShader.Length > 0)
            {
                if (stageAssets.TryGetPostFxShaderCompileError(curPostShader, out string postErr))
                {
                    DrawShaderErrorBadge(
                        "Post-FX Shader Compile Error",
                        postErr,
                        "Falling back safely to built-in Post-FX pipeline until fixed.");
                }
                else if (stageAssets.TryGetCompiledProjectShader(curPostShader, ShaderVertexLayout.FullscreenPostFx, out _))
                {
                    DrawShaderCompiledBadge($"Live compiled: {curPostShader}");
                }
            }

            EditorUi.EndSection();
        }

        if (commit)
        {
            LookDoc.CommitUndo();
        }
    }

    private static void DrawShaderErrorBadge(string title, string errorMessage, string fallbackNote)
    {
        ImGui.Dummy(new Vector2(0f, 3f));
        Vector4 bg = new(EditorTheme.DangerFill.X, EditorTheme.DangerFill.Y, EditorTheme.DangerFill.Z, EditorTheme.IsLightTheme ? 0.14f : 0.24f);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, bg);
        ImGui.PushStyleColor(ImGuiCol.Border, EditorTheme.Danger);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 6f));
        if (ImGui.BeginChild("##ShaderErrCard", new Vector2(0f, 0f), ImGuiChildFlags.Borders | ImGuiChildFlags.AutoResizeY))
        {
            bool bold = EditorUi.PushSemiBold();
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Danger);
            ImGui.TextWrapped($"{EditorIcons.CircleX}  {title}");
            ImGui.PopStyleColor();
            EditorUi.PopFont(bold);

            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                bool mono = EditorUi.PushMono(11.5f);
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextPrimary);
                ImGui.TextWrapped(errorMessage);
                ImGui.PopStyleColor();
                EditorUi.PopFont(mono);
            }

            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
            ImGui.TextWrapped(fallbackNote);
            ImGui.PopStyleColor();
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
    }

    private static void DrawShaderCompiledBadge(string message)
    {
        ImGui.Dummy(new Vector2(0f, 2f));
        Vector4 bg = new(EditorTheme.Success.X, EditorTheme.Success.Y, EditorTheme.Success.Z, EditorTheme.IsLightTheme ? 0.14f : 0.18f);
        EditorUi.DrawPillBadge($"{EditorIcons.Check}  {message}", bg, EditorTheme.Success, padX: 8f, padY: 2f);
    }

    internal ImTextureID ResolveFlipbookPreviewTexture(
        in EngineWorld world,
        PreviewStageAssets stageAssets,
        in VfxPresetData preset,
        out Vector2 uvMin,
        out Vector2 uvMax)
    {
        uvMin = Vector2.Zero;
        uvMax = Vector2.One;

        TextureHandle texHandle = TextureHandle.Invalid;
        Vec4 uvRect = preset.BaseUvRect;

        if (preset.SpriteRegionName.Length > 0 &&
            AssetSystem.TryFindSpriteRegion(in world.Assets, preset.SpriteRegionName.ToStringId(), out SpriteRegionData region))
        {
            texHandle = region.AtlasTexture;
            uvRect = region.UvRect;
        }
        else if (preset.TextureName.Length > 0)
        {
            texHandle = AssetSystem.FindTexture(in world.Assets, preset.TextureName.ToStringId());
        }
        else
        {
            texHandle = stageAssets.RadialGlowTexture;
        }

        if (uvRect.Z > 1e-4f && uvRect.W > 1e-4f)
        {
            uvMin = new Vector2(uvRect.X, uvRect.Y);
            uvMax = new Vector2(uvRect.X + uvRect.Z, uvRect.Y + uvRect.W);
        }

        if (_imguiRenderer == null || !_imguiRenderer.IsInitialized || !stageAssets.HasAttachedGpu || !texHandle.IsValid)
        {
            ClearFlipbookPreviewTexture(_imguiRenderer);
            return default;
        }

        TextureAssetData* texAsset = AssetSystem.TryGetTexture(in world.Assets, texHandle);
        GpuContext* gpu = stageAssets.AttachedGpu;
        if (texAsset == null || gpu == null || texAsset->GpuSlot < 0 || texAsset->GpuSlot >= gpu->MaxTextures)
        {
            ClearFlipbookPreviewTexture(_imguiRenderer);
            return default;
        }

        GpuTextureSlot gpuSlot = gpu->Textures[texAsset->GpuSlot];
        if (gpuSlot.Alive == 0 || gpuSlot.Texture == nint.Zero)
        {
            ClearFlipbookPreviewTexture(_imguiRenderer);
            return default;
        }

        _imguiRenderer.SetExternalTexture(FlipbookPreviewTextureId, gpuSlot.Texture, gpuSlot.Width, gpuSlot.Height);
        return new ImTextureID((nuint)FlipbookPreviewTextureId);
    }

    private int ComputePreviewFlipbookFrame(in VfxPresetData p, int cols, int rows)
    {
        int totalCells = Math.Max(1, cols * rows);
        int activeFrames = (p.FlipbookFrameCount > 0 && p.FlipbookFrameCount < totalCells) ? p.FlipbookFrameCount : totalCells;
        if (activeFrames <= 1)
        {
            return 0;
        }

        float t = _simElapsedTime;
        switch (p.FlipbookMode)
        {
            case ParticleFlipbookMode.Loop:
            {
                float fps = p.FlipbookFps > 0f ? p.FlipbookFps : activeFrames / MathF.Max(0.25f, p.LifetimeMax);
                return (int)MathF.Floor(MathF.Max(0f, t) * fps) % activeFrames;
            }

            case ParticleFlipbookMode.Hold:
            {
                float fps = p.FlipbookFps > 0f ? p.FlipbookFps : activeFrames / MathF.Max(0.25f, p.LifetimeMax);
                return Math.Clamp((int)MathF.Floor(MathF.Max(0f, t) * fps), 0, activeFrames - 1);
            }

            case ParticleFlipbookMode.PingPong:
            {
                float fps = p.FlipbookFps > 0f ? p.FlipbookFps : activeFrames / MathF.Max(0.25f, p.LifetimeMax);
                int cycle = Math.Max(1, (activeFrames - 1) * 2);
                int step = (int)MathF.Floor(MathF.Max(0f, t) * fps) % cycle;
                return step < activeFrames ? step : (cycle - step);
            }

            case ParticleFlipbookMode.RandomStatic:
                return 0;

            default:
            {
                float life = MathF.Max(0.1f, p.LifetimeMax);
                float norm = (MathF.Max(0f, t) % life) / life;
                return Math.Clamp((int)(norm * activeFrames), 0, activeFrames - 1);
            }
        }
    }

    private void SyncSceneContext(
        ref EngineWorld world,
        string projectRoot,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console)
    {
        // Always tear down previous scene context cleanly to guarantee zero leaks (even after partial instantiation failure)
        if (_contextScene.IsValid && world.Entities.Capacity > 0)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _contextScene, ref alloc.Scratch);
        }

        _sceneContextLoaded = false;
        _loadedSceneContextPath = null;
        _hasSceneContextLook = false;

        if (!_sceneContextEnabled)
        {
            SyncPropVisibility(ref world);
            return;
        }

        if (!TryResolveSceneContextLevelPath(projectRoot, out string levelPath))
        {
            console?.Warn("[VFX Scene Context] No .blevel.json found in project (checked .bproj startup_scene and assets/scenes/). Staying on Studio Stage.");
            SyncPropVisibility(ref world);
            return;
        }

        ArenaMarker mark = alloc.Scratch.SaveMarker();
        try
        {
            if (!LevelDataSystem.TryLoadFromFile(levelPath, ref alloc.Scratch, out LevelAssetData levelData, out string loadErr))
            {
                console?.Warn($"[VFX Scene Context] Failed to load '{levelPath}': {loadErr}");
                SyncPropVisibility(ref world);
                return;
            }

            // Pre-load external assets referenced by level objects
            PreloadSceneContextAssets(in levelData, projectRoot, ref world, ref alloc, stageAssets, console);

            // Load level's optional Look preset as baseline lighting/Post-FX
            LookPresetData contextLook = LookPresetData.Default;
            bool loadedLook = false;
            if (levelData.LookPresetPath.Length > 0)
            {
                string? lookFile = PreviewStageAssets.ResolveAssetFilePath(projectRoot, levelData.LookPresetPath.ToString());
                if (lookFile != null && LookDataSystem.TryLoadFromFile(lookFile, out LookPresetData parsedLook, out _))
                {
                    contextLook = parsedLook;
                    loadedLook = true;
                    if (contextLook.CustomPostFxShaderName.Length > 0)
                    {
                        stageAssets.TryEnsureProjectPostFxShaderLoaded(projectRoot, contextLook.CustomPostFxShaderName.ToString(), ref world, console, out _);
                    }
                }
            }

            SceneLighting ctxLighting = contextLook.Lighting;
            LevelDataSystem.InstantiateVisuals(
                ref world,
                in levelData,
                _contextScene,
                ref ctxLighting,
                ref alloc.Scratch,
                outObjectEntities: null,
                outObjectEntitiesCap: 0,
                baseDir: projectRoot,
                gpu: stageAssets.AttachedGpu);

            contextLook.Lighting = ctxLighting;
            _sceneContextLook = contextLook;
            _hasSceneContextLook = loadedLook || levelData.ObjectCount > 0;

            IsolateContextSceneToStageLayer(ref world);
            _sceneContextLoaded = true;
            _loadedSceneContextPath = levelPath;
            console?.Info($"[VFX Scene Context] Loaded '{Path.GetFileName(levelPath)}' behind live VFX stage.");
        }
        catch (Exception ex)
        {
            if (_contextScene.IsValid && world.Entities.Capacity > 0)
            {
                EngineWorldSystem.DestroySceneObjects(ref world, _contextScene, ref alloc.Scratch);
            }

            _sceneContextLoaded = false;
            _loadedSceneContextPath = null;
            _hasSceneContextLook = false;
            console?.Warn($"[VFX Scene Context] Failed instantiating '{levelPath}': {ex.Message}");
        }
        finally
        {
            alloc.Scratch.Rollback(mark);
        }

        SyncPropVisibility(ref world);
    }

    private bool TryResolveSceneContextLevelPath(string projectRoot, out string fullPath)
    {
        fullPath = string.Empty;
        if (!string.IsNullOrWhiteSpace(_explicitSceneContextLevelPath))
        {
            if (BringProjectSystem.TryResolveProjectPath(projectRoot, _explicitSceneContextLevelPath.AsSpan(), out string explicitFull) &&
                File.Exists(explicitFull))
            {
                fullPath = explicitFull;
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            return false;
        }

        // 1. Project .bproj startup_scene
        if (BringProjectSystem.TryFindInDirectory(projectRoot, out _, out BringProjectData projData, out _) &&
            projData.StartupScene.Length > 0 &&
            BringProjectSystem.TryResolveProjectPath(projectRoot, projData.StartupScene.ToString().AsSpan(), out string startupFull) &&
            File.Exists(startupFull) &&
            startupFull.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase))
        {
            fullPath = startupFull;
            return true;
        }

        // 2. First *.blevel.json under assets/scenes/
        string scenesDir = Path.Combine(projectRoot, "assets", "scenes");
        if (Directory.Exists(scenesDir))
        {
            string[] candidates = Directory.GetFiles(scenesDir, "*.blevel.json", SearchOption.AllDirectories);
            if (candidates.Length > 0)
            {
                Array.Sort(candidates, StringComparer.OrdinalIgnoreCase);
                fullPath = Path.GetFullPath(candidates[0]);
                return true;
            }
        }

        // 3. Fallback: any *.blevel.json under assets/
        string assetsDir = Path.Combine(projectRoot, "assets");
        if (Directory.Exists(assetsDir))
        {
            string[] candidates = Directory.GetFiles(assetsDir, "*.blevel.json", SearchOption.AllDirectories);
            if (candidates.Length > 0)
            {
                Array.Sort(candidates, StringComparer.OrdinalIgnoreCase);
                fullPath = Path.GetFullPath(candidates[0]);
                return true;
            }
        }

        return false;
    }

    private static void PreloadSceneContextAssets(
        in LevelAssetData level,
        string projectRoot,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        EditorConsoleLog? console)
    {
        if (level.Objects == null || level.ObjectCount <= 0)
        {
            return;
        }

        for (int i = 0; i < level.ObjectCount; i++)
        {
            ref readonly LevelObjectData obj = ref level.Objects[i];
            if (obj.AssetName.Length == 0)
            {
                continue;
            }

            string assetKey = obj.AssetName.ToString();
            switch (obj.Kind)
            {
                case LevelObjectKind.GltfModel:
                    stageAssets.TryEnsureProjectGltfLoaded(projectRoot, assetKey, ref world, ref alloc);
                    break;

                case LevelObjectKind.Sprite:
                    stageAssets.TryEnsureProjectSpriteLoaded(projectRoot, assetKey, ref world, ref alloc);
                    break;

                case LevelObjectKind.Rig2D:
                    stageAssets.TryEnsureProjectRig2DLoaded(projectRoot, assetKey, ref world, ref alloc);
                    break;

                case LevelObjectKind.Text:
                    stageAssets.TryEnsureProjectFontLoaded(projectRoot, assetKey, ref world, ref alloc);
                    break;

                case LevelObjectKind.ParticleEmitter:
                    if (assetKey.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                    {
                        string? vfxFile = PreviewStageAssets.ResolveAssetFilePath(projectRoot, assetKey);
                        if (vfxFile != null && VfxDataSystem.TryLoadCompoundFromFile(vfxFile, out VfxCompoundData comp, out _))
                        {
                            for (int l = 0; l < comp.LayerCount; l++)
                            {
                                VfxLayerData layer = comp.GetLayer(l);
                                if (layer.Preset.SpriteRegionName.Length > 0)
                                {
                                    stageAssets.TryEnsureProjectSpriteRegionLoaded(projectRoot, layer.Preset.SpriteRegionName.ToString(), ref world, ref alloc);
                                }

                                if (layer.Preset.TextureName.Length > 0)
                                {
                                    stageAssets.TryEnsureProjectTextureLoaded(projectRoot, layer.Preset.TextureName.ToString(), ref world, ref alloc);
                                }

                                if (layer.Preset.CustomShaderName.Length > 0)
                                {
                                    stageAssets.TryEnsureProjectParticleShaderLoaded(projectRoot, layer.Preset.CustomShaderName.ToString(), ref world, console, out _);
                                }
                            }
                        }
                    }
                    else
                    {
                        stageAssets.TryEnsureProjectSpriteLoaded(projectRoot, assetKey, ref world, ref alloc);
                    }

                    break;
            }
        }
    }

    private void IsolateContextSceneToStageLayer(ref EngineWorld world)
    {
        for (int i = 0; i < world.RenderComponents.MeshRendererCount; i++)
        {
            ref MeshRendererData mr = ref world.RenderComponents.MeshRenderers[i];
            if (mr.OwnerScene == _contextScene)
            {
                mr.LayerMask = StageLayerMask;
            }
        }

        for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
        {
            ref SpriteData sp = ref world.RenderComponents.Sprites[i];
            if (sp.OwnerScene == _contextScene)
            {
                sp.LayerMask = StageLayerMask;
            }
        }

        for (int i = 0; i < world.RenderComponents.TextCount; i++)
        {
            ref TextData td = ref world.RenderComponents.Texts[i];
            if (td.OwnerScene == _contextScene)
            {
                td.LayerMask = StageLayerMask;
            }
        }

        for (int i = 0; i < world.Rigs.InstanceCount; i++)
        {
            ref Rig2DInstanceData rig = ref world.Rigs.Instances[i];
            if (rig.OwnerScene == _contextScene)
            {
                rig.LayerMask = StageLayerMask;
            }
        }

        for (int i = 0; i < world.Particles.EmitterCapacity; i++)
        {
            if (world.Particles.EmitterAlive[i] != 0 && world.Particles.Emitters[i].OwnerScene == _contextScene)
            {
                world.Particles.Emitters[i].LayerMask = StageLayerMask;
            }
        }

        // Never allow level cameras from scene context to hijack VFX viewport rendering
        for (int i = 0; i < world.Cameras.Capacity; i++)
        {
            if (world.Cameras.Alive[i] != 0 && world.Cameras.Slots[i].OwnerScene == _contextScene)
            {
                world.Cameras.Slots[i].Enabled = 0;
            }
        }
    }

    private static VfxCompoundData BuildEffectiveStageCompound(in VfxCompoundData source)
    {
        VfxCompoundData copy = source;
        int count = Math.Clamp(copy.LayerCount, 1, VfxCompoundData.MaxLayers);
        copy.LayerCount = count;
        for (int i = 0; i < count; i++)
        {
            VfxLayerData layer = copy.GetLayer(i);
            if (layer.Preset.TextureName.Length == 0 && layer.Preset.SpriteRegionName.Length == 0)
            {
                layer.Preset.TextureName = FixedString256.From(PreviewStageAssets.GlowTextureName);
                copy.Layers[i] = layer;
            }
        }

        return copy;
    }

    private void ApplyEmitterEnableState(ref EngineWorld world)
    {
        int count = Math.Min(_compoundInstance.Count, VfxDoc.LayerCount);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = _compoundInstance.GetEmitter(i);
            if (!h.IsValid)
            {
                continue;
            }

            VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
            bool active = _isActive && _playing && layer.Enabled != 0 && layer.Preset.Enabled != 0;
            ParticleSystem.SetEmitterEnabled(ref world.Particles, h, active);
        }
    }

    private EmitterHandle GetActiveOrFirstEmitter()
    {
        int activeIdx = VfxDoc.ActiveLayerIndex;
        EmitterHandle h = _compoundInstance.GetEmitter(activeIdx);
        if (h.IsValid)
        {
            return h;
        }

        return _compoundInstance.GetEmitter(0);
    }

    private Vec3 ComputeEmitterAnchorPosition(float t)
    {
        float angle = t * _motionSpeed;
        float r = _motionRadius;
        return _motionPath switch
        {
            VfxMotionPathMode.Orbit => new Vec3(DetMath.Cos(angle) * r, s_baseEmitterOrigin.Y, DetMath.Sin(angle) * r),
            VfxMotionPathMode.Figure8 => new Vec3(DetMath.Sin(angle) * r, s_baseEmitterOrigin.Y + DetMath.Cos(angle) * 0.25f, DetMath.Sin(angle * 2f) * r * 0.5f),
            VfxMotionPathMode.LinearSweep => new Vec3(DetMath.Sin(angle) * r, s_baseEmitterOrigin.Y, 0f),
            _ => s_baseEmitterOrigin,
        };
    }

    private void MoveEmittersAlongAnchor(ref EngineWorld world, Vec3 anchor)
    {
        int count = Math.Min(_compoundInstance.Count, VfxDoc.LayerCount);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = _compoundInstance.GetEmitter(i);
            if (!h.IsValid)
            {
                continue;
            }

            Vec3 target = anchor + VfxDoc.Compound.GetLayer(i).LocalOffset;
            ParticleSystem.SetEmitterPosition(ref world.Particles, h, target);
        }
    }

    private void SnapEmittersToAnchor(ref EngineWorld world, Vec3 anchor)
    {
        int count = Math.Min(_compoundInstance.Count, VfxDoc.LayerCount);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = _compoundInstance.GetEmitter(i);
            ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in world.Particles, h);
            if (em == null)
            {
                continue;
            }

            Vec3 target = anchor + VfxDoc.Compound.GetLayer(i).LocalOffset;
            em->Position = target;
            em->PrevPosition = target;
        }
    }

    private void ResetCompoundEmittersInPlace(ref EngineWorld world)
    {
        Vec3 anchor = ComputeEmitterAnchorPosition(0f);
        int count = Math.Min(_compoundInstance.Count, VfxDoc.LayerCount);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = _compoundInstance.GetEmitter(i);
            ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in world.Particles, h);
            if (em == null)
            {
                continue;
            }

            VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
            Vec3 pos = anchor + layer.LocalOffset;
            em->Position = pos;
            em->PrevPosition = pos;

            bool layerActive = _isActive && _playing && layer.Enabled != 0 && layer.Preset.Enabled != 0;
            uint seed = layer.Preset.Seed != 0u ? layer.Preset.Seed : 1337u;
            int burst = (layerActive && layer.Preset.InitialBurst > 0) ? layer.Preset.InitialBurst : 0;
            if (layerActive && layer.Preset.Prewarm != 0)
            {
                em->Seed = seed;
                em->Enabled = 1;
                ParticleSystem.PrewarmEmitter(ref world.Particles, h, fixedStep: 1f / 60f, initialBurst: burst);
            }
            else
            {
                ParticleSystem.ResetEmitterState(ref world.Particles, h, seed, burst);
                em->Enabled = (byte)(layerActive ? 1 : 0);
            }
        }
    }

    private bool AreAllEnabledLayersFinished(in ParticleTable table)
    {
        int count = Math.Min(_compoundInstance.Count, VfxDoc.LayerCount);
        bool anyFiniteEnabled = false;
        for (int i = 0; i < count; i++)
        {
            VfxLayerData layer = VfxDoc.Compound.GetLayer(i);
            if (layer.Enabled == 0 || layer.Preset.Enabled == 0)
            {
                continue;
            }

            EmitterHandle h = _compoundInstance.GetEmitter(i);
            ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in table, h);
            if (em == null)
            {
                continue;
            }

            bool isFiniteDuration = float.IsFinite(em->Duration) && em->Duration > 0f && em->Looping == 0;
            bool isPureOneShotBurst = !isFiniteDuration &&
                                      em->Duration <= 0f &&
                                      em->EmitRate <= 0f &&
                                      em->RateOverDistance <= 0f &&
                                      (layer.Preset.InitialBurst > 0 || em->BurstCount > 0);
            if (!isFiniteDuration && !isPureOneShotBurst)
            {
                return false;
            }

            anyFiniteEnabled = true;

            if (em->ActiveParticleCount > 0 || em->PendingBurst > 0)
            {
                return false;
            }

            if (isFiniteDuration)
            {
                if (!ParticleSystem.IsEmitterFinished(in table, h))
                {
                    return false;
                }
            }
            else
            {
                // Pure one-shot burst without Duration: ensure all finite burst cycles have elapsed
                float delay = (float.IsFinite(em->StartDelay) && em->StartDelay > 0f) ? em->StartDelay : 0f;
                float lastBurstEnd = delay;
                int bCount = Math.Clamp(em->BurstCount, 0, ParticleBurstEvent.MaxBursts);
                for (int b = 0; b < bCount; b++)
                {
                    ParticleBurstEvent ev = em->Bursts[b];
                    if (ev.Cycles <= 0)
                    {
                        return false;
                    }

                    float bEnd = delay + MathF.Max(0f, ev.Time) + Math.Max(0, ev.Cycles - 1) * MathF.Max(0f, ev.Interval);
                    if (bEnd > lastBurstEnd)
                    {
                        lastBurstEnd = bEnd;
                    }
                }

                if (em->ElapsedTime < lastBurstEnd + 0.05f)
                {
                    return false;
                }
            }
        }

        return anyFiniteEnabled;
    }

    private void DrawMotionPathGizmo(ImDrawListPtr draw, in Mat4 viewProj, Vector2 vpMin, Vector2 vpSize)
    {
        uint pathCol = ImGuiFieldHelpers.PackRgba(255, 198, 88, 130);
        const int Segments = 48;
        float period = DetMath.TwoPi / MathF.Max(0.1f, _motionSpeed);
        Vec3 prev = ComputeEmitterAnchorPosition(0f);
        for (int s = 1; s <= Segments; s++)
        {
            float t = (period * s) / Segments;
            Vec3 cur = ComputeEmitterAnchorPosition(t);
            ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, prev, cur, pathCol, 1.4f);
            prev = cur;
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
                p.UseColorGradient = 1;
                p.ColorGradient = default;
                p.ColorGradient.SetStop(0, 0f, new Vec4(2.6f, 1.8f, 0.45f, 0.95f));
                p.ColorGradient.SetStop(1, 0.45f, new Vec4(1.5f, 0.42f, 0.08f, 0.85f));
                p.ColorGradient.SetStop(2, 1f, new Vec4(0.4f, 0.06f, 0.02f, 0f));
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
                p.UseColorGradient = 1;
                p.ColorGradient = default;
                p.ColorGradient.SetStop(0, 0f, new Vec4(1.0f, 2.8f, 3.4f, 1f));
                p.ColorGradient.SetStop(1, 0.5f, new Vec4(0.45f, 1.1f, 2.5f, 0.85f));
                p.ColorGradient.SetStop(2, 1f, new Vec4(0.55f, 0.20f, 1.0f, 0f));
                break;

            default:
                p.Name = FixedString64.From("golden_sparks");
                p.EmitRate = 55f;
                p.StretchedBillboard = 1;
                p.VelocityStretchScale = ParticleSystem.DefaultVelocityStretchScale;
                p.UseColorGradient = 1;
                p.ColorGradient = default;
                p.ColorGradient.SetStop(0, 0f, new Vec4(3.2f, 2.5f, 0.7f, 1f));
                p.ColorGradient.SetStop(1, 0.55f, new Vec4(1.8f, 0.65f, 0.1f, 0.9f));
                p.ColorGradient.SetStop(2, 1f, new Vec4(0.8f, 0.15f, 0.03f, 0f));
                break;
        }

        VfxDoc.Preset = p;
        VfxDoc.CommitUndo();
        SelectVfxTab();
        SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
    }

    private void ApplyCompoundExplosionTemplate(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        VfxCompoundData comp = default;
        comp.Name = FixedString64.From("compound_explosion");
        comp.IsCompound = 1;

        // Layer 0: Core HDR Flash
        VfxPresetData flash = VfxPresetData.Default;
        flash.Name = FixedString64.From("core_flash");
        flash.Shape = ParticleShape.Point;
        flash.BlendMode = ParticleBlendMode.Additive;
        flash.Duration = 0.45f;
        flash.Looping = 0;
        flash.EmitRate = 0f;
        flash.InitialBurst = 0;
        flash.BurstCount = 1;
        flash.Bursts[0] = ParticleBurstEvent.Create(0f, 6, cycles: 1);
        flash.LifetimeMin = 0.18f;
        flash.LifetimeMax = 0.35f;
        flash.SpeedMin = 0.1f;
        flash.SpeedMax = 0.5f;
        flash.StartSizeMin = 1.1f;
        flash.StartSizeMax = 1.6f;
        flash.Gravity = Vec3.Zero;
        flash.UseSizeCurve = 1;
        flash.SizeCurve = FloatCurve8.DefaultSmooth(0.4f, 1.8f);
        flash.UseColorGradient = 1;
        flash.ColorGradient = default;
        flash.ColorGradient.SetStop(0, 0f, new Vec4(4.0f, 3.4f, 1.8f, 1f));
        flash.ColorGradient.SetStop(1, 0.4f, new Vec4(2.4f, 0.9f, 0.2f, 0.85f));
        flash.ColorGradient.SetStop(2, 1f, new Vec4(0.6f, 0.1f, 0.02f, 0f));
        comp.TryAddLayer(VfxLayerData.FromPreset(in flash, new Vec3(0f, 0.2f, 0f), enabled: true));

        // Layer 1: Stretched Embers
        VfxPresetData embers = VfxPresetData.Default;
        embers.Name = FixedString64.From("embers");
        embers.Shape = ParticleShape.Sphere;
        embers.ShapeExtents = new Vec3(0.25f, 0.25f, 0.25f);
        embers.BlendMode = ParticleBlendMode.Additive;
        embers.Duration = 0.6f;
        embers.Looping = 0;
        embers.EmitRate = 0f;
        embers.BurstCount = 1;
        embers.Bursts[0] = ParticleBurstEvent.Create(0.02f, 48, cycles: 1);
        embers.SpreadAngleRad = DetMath.Pi;
        embers.LifetimeMin = 0.45f;
        embers.LifetimeMax = 1.05f;
        embers.SpeedMin = 3.2f;
        embers.SpeedMax = 7.5f;
        embers.StartSizeMin = 0.09f;
        embers.StartSizeMax = 0.18f;
        embers.EndSizeMin = 0.02f;
        embers.EndSizeMax = 0.04f;
        embers.Gravity = new Vec3(0f, -6.5f, 0f);
        embers.Drag = 1.2f;
        embers.StretchedBillboard = 1;
        embers.VelocityStretchScale = 3.0f;
        embers.UseColorGradient = 1;
        embers.ColorGradient = default;
        embers.ColorGradient.SetStop(0, 0f, new Vec4(3.5f, 2.2f, 0.5f, 1f));
        embers.ColorGradient.SetStop(1, 0.6f, new Vec4(1.6f, 0.45f, 0.06f, 0.9f));
        embers.ColorGradient.SetStop(2, 1f, new Vec4(0.5f, 0.08f, 0.02f, 0f));
        embers.Seed = 2029u;
        comp.TryAddLayer(VfxLayerData.FromPreset(in embers, new Vec3(0f, 0.2f, 0f), enabled: true));

        // Layer 2: Rising Smoke Plume
        VfxPresetData smoke = VfxPresetData.Default;
        smoke.Name = FixedString64.From("smoke_plume");
        smoke.Shape = ParticleShape.Sphere;
        smoke.ShapeExtents = new Vec3(0.4f, 0.3f, 0.4f);
        smoke.BlendMode = ParticleBlendMode.Alpha;
        smoke.Duration = 0.8f;
        smoke.Looping = 0;
        smoke.StartDelay = 0.06f;
        smoke.EmitRate = 18f;
        smoke.BurstCount = 1;
        smoke.Bursts[0] = ParticleBurstEvent.Create(0f, 16, cycles: 1);
        smoke.LifetimeMin = 1.1f;
        smoke.LifetimeMax = 1.9f;
        smoke.SpeedMin = 0.8f;
        smoke.SpeedMax = 2.0f;
        smoke.StartSizeMin = 0.45f;
        smoke.StartSizeMax = 0.75f;
        smoke.Gravity = new Vec3(0f, 1.4f, 0f);
        smoke.Drag = 1.5f;
        smoke.Turbulence = 0.55f;
        smoke.UseSizeCurve = 1;
        smoke.SizeCurve = FloatCurve8.DefaultSmooth(0.7f, 2.4f);
        smoke.UseColorGradient = 1;
        smoke.ColorGradient = default;
        smoke.ColorGradient.SetStop(0, 0f, new Vec4(0.45f, 0.38f, 0.34f, 0.65f));
        smoke.ColorGradient.SetStop(1, 0.45f, new Vec4(0.28f, 0.29f, 0.32f, 0.48f));
        smoke.ColorGradient.SetStop(2, 1f, new Vec4(0.18f, 0.19f, 0.22f, 0f));
        smoke.Seed = 4093u;
        comp.TryAddLayer(VfxLayerData.FromPreset(in smoke, new Vec3(0f, 0.4f, 0f), enabled: true));

        VfxDoc.SetCompound(in comp, commitUndo: true);
        SelectVfxTab();
        ResetSimulation(ref world, projectRoot, ref alloc, stageAssets);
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
        _pendingLookShaderSync = true;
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
        bool showContext = _isActive && _sceneContextEnabled && _sceneContextLoaded;
        byte floorVis = (byte)(_isActive && !showContext && _showFloor ? 1 : 0);
        byte propVis = (byte)(_isActive && !showContext && _showProps ? 1 : 0);
        byte ctxVis = (byte)(showContext ? 1 : 0);

        for (int i = 0; i < world.RenderComponents.MeshRendererCount; i++)
        {
            ref MeshRendererData mr = ref world.RenderComponents.MeshRenderers[i];
            if (mr.OwnerScene == _stageScene)
            {
                mr.Visible = mr.Entity == _floorEntity ? floorVis : propVis;
            }
            else if (mr.OwnerScene == _contextScene)
            {
                mr.Visible = ctxVis;
            }
        }

        if (_sceneContextLoaded)
        {
            for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
            {
                ref SpriteData sp = ref world.RenderComponents.Sprites[i];
                if (sp.OwnerScene == _contextScene)
                {
                    sp.Visible = ctxVis;
                }
            }

            for (int i = 0; i < world.RenderComponents.TextCount; i++)
            {
                ref TextData td = ref world.RenderComponents.Texts[i];
                if (td.OwnerScene == _contextScene)
                {
                    td.Visible = ctxVis;
                }
            }

            for (int i = 0; i < world.Rigs.InstanceCount; i++)
            {
                ref Rig2DInstanceData rig = ref world.Rigs.Instances[i];
                if (rig.OwnerScene == _contextScene)
                {
                    rig.Visible = ctxVis;
                }
            }

            for (int i = 0; i < world.Particles.EmitterCapacity; i++)
            {
                if (world.Particles.EmitterAlive[i] != 0 && world.Particles.Emitters[i].OwnerScene == _contextScene)
                {
                    world.Particles.Emitters[i].Enabled = ctxVis;
                }
            }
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
