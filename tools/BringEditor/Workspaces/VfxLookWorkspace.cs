using System;
using System.Numerics;
using BringEditor.Core;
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
    private bool _stageBuilt;
    private bool _isActive;
    private int _activeInspectorTab; // 0 = VFX, 1 = Lighting, 2 = Post-FX
    private int _pendingInspectorTab = -1;

    public CameraHandle Camera => _camera;

    public EmitterHandle Emitter => _emitter;

    public int ActiveInspectorTab => _activeInspectorTab;

    public bool IsLookTabActive => _activeInspectorTab != 0;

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

    public bool IsPlaying
    {
        get => _playing;
        set => _playing = value;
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

    public void SyncEmitterLive(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (VfxDoc.Preset.TextureName.Length > 0)
        {
            stageAssets.TryEnsureProjectTextureLoaded(projectRoot, VfxDoc.Preset.TextureName.ToString(), ref world, ref alloc);
        }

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

    public void GetActiveLightingAndPostFx(GpuContext* gpu, out SceneLighting lighting, out PostFxSettings postFx)
    {
        LookDataSystem.ApplyTo(in LookDoc.Preset, gpu, out lighting, out postFx);
    }

    public void StepCamera(ref EngineWorld world)
    {
        CameraSystem.SetPositionAndTarget(ref world.Cameras, _camera, ComputeCameraPosition(), _orbitTarget);
        SyncPropVisibility(ref world);
    }

    public void HandleViewportCameraInput(bool viewportHovered)
    {
        if (!viewportHovered)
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
            _orbitYaw = 0.62f;
            _orbitPitch = 0.42f;
            _orbitDistance = 7.2f;
            _orbitTarget = new Vec3(0f, 1.1f, 0f);
        }
    }

    public void DrawViewportOverlay(in EngineWorld world, Vector2 vpMin, Vector2 vpSize)
    {
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _camera);
        if (cam == null)
        {
            return;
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

        ViewportGizmos.DrawAxisTriad(draw, in cam->ViewMatrix, vpMin, vpSize);
        draw.PopClipRect();
    }

    public void DrawViewportToolbar(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets, EditorConsoleLog log)
    {
        if (ImGui.SmallButton(_playing ? "Pause" : "Play"))
        {
            _playing = !_playing;
            SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Burst (+24)"))
        {
            if (_emitter.IsValid)
            {
                ParticleSystem.Burst(ref world.Particles, _emitter, 24);
            }
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Reset"))
        {
            SpawnActiveEmitter(ref world, stageAssets);
        }

        ImGui.SameLine();
        ImGui.Checkbox("Grid", ref _showGrid);
        ImGui.SameLine();
        ImGui.Checkbox("Shape", ref _showEmitterShape);
        ImGui.SameLine();
        ImGui.Checkbox("Floor", ref _showFloor);
        ImGui.SameLine();
        ImGui.Checkbox("Props", ref _showProps);

        ImGui.SameLine();
        ImGuiFieldHelpers.TextDisabledUnformatted($"| Particles: {world.Particles.ParticleCount} | RMB/Alt+LMB Orbit, Wheel Zoom, F Reset");
        _ = log;
    }

    public void DrawHierarchyPanel(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets, EditorConsoleLog log)
    {
        if (!ImGui.Begin("Hierarchy"))
        {
            ImGui.End();
            return;
        }

        ImGui.TextColored(new Vector4(0.35f, 0.85f, 1f, 1f), "VFX & Look-Dev Stage");
        ImGui.Separator();

        ImGui.TextUnformatted($"VFX: {VfxDoc.DisplayName}{(VfxDoc.IsDirty ? " *" : "")}");
        ImGui.TextUnformatted($"Look: {LookDoc.DisplayName}{(LookDoc.IsDirty ? " *" : "")}");
        ImGuiFieldHelpers.TextDisabledUnformatted($"Live Particles: {world.Particles.ParticleCount}");

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("VFX Starter Presets", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGui.Button("Golden Sparks", new Vector2(-1f, 0f)))
            {
                ApplyVfxTemplate("sparks", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Golden Sparks");
            }

            if (ImGui.Button("Campfire Plume", new Vector2(-1f, 0f)))
            {
                ApplyVfxTemplate("fire", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Campfire Plume");
            }

            if (ImGui.Button("Soft Smoke", new Vector2(-1f, 0f)))
            {
                ApplyVfxTemplate("smoke", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Soft Smoke");
            }

            if (ImGui.Button("Arcane Nova", new Vector2(-1f, 0f)))
            {
                ApplyVfxTemplate("nova", ref world, projectRoot, ref alloc, stageAssets);
                log.Info("Applied VFX template: Arcane Nova");
            }
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Look-Dev Presets", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGui.Button("Studio Daylight", new Vector2(-1f, 0f)))
            {
                ApplyLookTemplate("daylight");
                log.Info("Applied Look preset: Studio Daylight");
            }

            if (ImGui.Button("Warm Sunset", new Vector2(-1f, 0f)))
            {
                ApplyLookTemplate("sunset");
                log.Info("Applied Look preset: Warm Sunset");
            }

            if (ImGui.Button("Neon Bloom Night", new Vector2(-1f, 0f)))
            {
                ApplyLookTemplate("neon");
                log.Info("Applied Look preset: Neon Bloom Night");
            }
        }

        ImGui.End();
    }

    public void DrawInspectorPanel(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (!ImGui.Begin("Inspector"))
        {
            ImGui.End();
            return;
        }

        ImGui.PushItemWidth(-140f);
        if (ImGui.BeginTabBar("VfxLookInspectorTabs"))
        {
            ImGuiTabItemFlags vfxFlags = _pendingInspectorTab == 0 ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("VFX Emitter", vfxFlags))
            {
                _activeInspectorTab = 0;
                DrawVfxInspector(ref world, projectRoot, ref alloc, stageAssets);
                ImGui.EndTabItem();
            }

            ImGuiTabItemFlags lightFlags = _pendingInspectorTab == 1 ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("Lighting", lightFlags))
            {
                _activeInspectorTab = 1;
                DrawLightingInspector();
                ImGui.EndTabItem();
            }

            ImGuiTabItemFlags postFlags = _pendingInspectorTab == 2 ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("Post-FX", postFlags))
            {
                _activeInspectorTab = 2;
                DrawPostFxInspector();
                ImGui.EndTabItem();
            }

            _pendingInspectorTab = -1;
            ImGui.EndTabBar();
        }

        ImGui.PopItemWidth();
        ImGui.End();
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

    public void AssignTextureFromBrowser(string relativePath, ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        VfxDoc.Preset.TextureName = FixedString256.From(relativePath);
        VfxDoc.CommitUndo();
        SelectVfxTab();
        SyncEmitterLive(ref world, projectRoot, ref alloc, stageAssets);
    }

    private void DrawVfxInspector(ref EngineWorld world, string projectRoot, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        ref VfxPresetData p = ref VfxDoc.Preset;
        bool changed = false;
        bool commit = false;

        if (ImGuiFieldHelpers.InputFixed64("Name", ref p.Name))
        {
            changed = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        int shapeIdx = (int)p.Shape;
        if (ImGui.Combo("Shape", ref shapeIdx, s_shapeNames, s_shapeNames.Length))
        {
            p.Shape = (ParticleShape)shapeIdx;
            changed = true;
            commit = true;
        }

        int blendIdx = (int)p.BlendMode;
        if (ImGui.Combo("Blend Mode", ref blendIdx, s_blendNames, s_blendNames.Length))
        {
            p.BlendMode = (ParticleBlendMode)blendIdx;
            changed = true;
            commit = true;
        }

        if (ImGuiFieldHelpers.CheckboxByte("Enabled", ref p.Enabled))
        {
            changed = true;
            commit = true;
        }

        ImGui.SameLine();
        if (ImGuiFieldHelpers.CheckboxByte("World Space", ref p.WorldSpace))
        {
            changed = true;
            commit = true;
        }

        if (ImGuiFieldHelpers.CheckboxByte("Stretched Billboard", ref p.StretchedBillboard))
        {
            changed = true;
            commit = true;
        }

        if (ImGui.CollapsingHeader("Emission & Shape", ImGuiTreeNodeFlags.DefaultOpen))
        {
            changed |= ImGui.DragFloat("Emit Rate (/s)", ref p.EmitRate, 0.5f, 0f, 5000f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGui.DragInt("Initial Burst", ref p.InitialBurst, 1f, 0, 2000);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.DragVec3("Shape Extents", ref p.ShapeExtents, 0.02f, 0f, 50f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.DragVec3("Base Direction", ref p.BaseDirection, 0.02f, -1f, 1f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            float spreadDeg = p.SpreadAngleRad * DetMath.Rad2Deg;
            if (ImGui.SliderFloat("Spread (deg)", ref spreadDeg, 0f, 180f))
            {
                p.SpreadAngleRad = spreadDeg * DetMath.Deg2Rad;
                changed = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int seed = (int)p.Seed;
            if (ImGui.InputInt("Seed", ref seed))
            {
                p.Seed = (uint)Math.Max(1, seed);
                changed = true;
                commit = true;
            }
        }

        if (ImGui.CollapsingHeader("Lifetime, Speed & Size", ImGuiTreeNodeFlags.DefaultOpen))
        {
            changed |= ImGui.DragFloat("Lifetime Min", ref p.LifetimeMin, 0.02f, 0.02f, 30f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGui.DragFloat("Lifetime Max", ref p.LifetimeMax, 0.02f, 0.02f, 30f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            if (p.LifetimeMax < p.LifetimeMin)
            {
                p.LifetimeMax = p.LifetimeMin;
            }

            changed |= ImGui.DragFloat("Speed Min", ref p.SpeedMin, 0.05f, -50f, 100f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGui.DragFloat("Speed Max", ref p.SpeedMax, 0.05f, -50f, 100f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            if (p.SpeedMax < p.SpeedMin)
            {
                p.SpeedMax = p.SpeedMin;
            }

            changed |= ImGui.DragFloat("Start Size Min", ref p.StartSizeMin, 0.01f, 0.005f, 20f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGui.DragFloat("Start Size Max", ref p.StartSizeMax, 0.01f, 0.005f, 20f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            if (p.StartSizeMax < p.StartSizeMin)
            {
                p.StartSizeMax = p.StartSizeMin;
            }

            changed |= ImGui.DragFloat("End Size Min", ref p.EndSizeMin, 0.01f, 0f, 20f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGui.DragFloat("End Size Max", ref p.EndSizeMax, 0.01f, 0f, 20f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            if (p.EndSizeMax < p.EndSizeMin)
            {
                p.EndSizeMax = p.EndSizeMin;
            }

            changed |= ImGui.DragFloat("Angular Vel Min", ref p.AngularVelMin, 0.05f, -30f, 30f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGui.DragFloat("Angular Vel Max", ref p.AngularVelMax, 0.05f, -30f, 30f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            if (p.AngularVelMax < p.AngularVelMin)
            {
                p.AngularVelMax = p.AngularVelMin;
            }
        }

        if (ImGui.CollapsingHeader("Forces & Color", ImGuiTreeNodeFlags.DefaultOpen))
        {
            changed |= ImGuiFieldHelpers.DragVec3("Gravity", ref p.Gravity, 0.05f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGui.DragFloat("Drag", ref p.Drag, 0.02f, 0f, 20f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGui.DragFloat("Turbulence", ref p.Turbulence, 0.02f, 0f, 20f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.EditColor4("Start Color", ref p.StartColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.EditColor4("End Color", ref p.EndColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (ImGui.CollapsingHeader("Flipbook & Assets"))
        {
            int cols = Math.Max(1, (int)p.AtlasColumns);
            if (ImGui.DragInt("Atlas Columns", ref cols, 1f, 1, 64))
            {
                p.AtlasColumns = (byte)Math.Clamp(cols, 1, 255);
                changed = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int rows = Math.Max(1, (int)p.AtlasRows);
            if (ImGui.DragInt("Atlas Rows", ref rows, 1f, 1, 64))
            {
                p.AtlasRows = (byte)Math.Clamp(rows, 1, 255);
                changed = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int fbMode = (int)p.FlipbookMode;
            if (ImGui.Combo("Flipbook Mode", ref fbMode, s_flipbookNames, s_flipbookNames.Length))
            {
                p.FlipbookMode = (ParticleFlipbookMode)fbMode;
                changed = true;
                commit = true;
            }

            changed |= ImGui.DragFloat("Flipbook FPS", ref p.FlipbookFps, 0.25f, 0f, 120f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int fbCount = p.FlipbookFrameCount;
            if (ImGui.DragInt("Frame Count (0=all)", ref fbCount, 1f, 0, 256))
            {
                p.FlipbookFrameCount = (ushort)Math.Clamp(fbCount, 0, 65535);
                changed = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.CheckboxByte("Random Start Frame", ref p.FlipbookRandomStart))
            {
                changed = true;
                commit = true;
            }

            if (ImGuiFieldHelpers.CheckboxByte("Cross-Frame Blend", ref p.FlipbookBlend))
            {
                changed = true;
                commit = true;
            }

            changed |= ImGuiFieldHelpers.DragVec4("Base UV Rect", ref p.BaseUvRect, 0.01f, 0f, 1f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.InputFixed256("Texture Name", ref p.TextureName);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.InputFixed256("Sprite Region", ref p.SpriteRegionName);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.InputFixed256("Custom Shader", ref p.CustomShaderName);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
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

        if (ImGuiFieldHelpers.InputFixed64("Preset Name", ref LookDoc.Preset.Name))
        {
            LookDoc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        if (ImGui.CollapsingHeader("Sun & Atmosphere", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Vec3 sun = l.SunDirection.LengthSq() > 1e-6f ? l.SunDirection.Normalized() : new Vec3(0.45f, 0.85f, 0.35f).Normalized();
            float elevationDeg = MathF.Asin(Math.Clamp(sun.Y, -1f, 1f)) * DetMath.Rad2Deg;
            float azimuthDeg = MathF.Atan2(sun.X, sun.Z) * DetMath.Rad2Deg;

            bool sunMoved = false;
            sunMoved |= ImGui.SliderFloat("Sun Azimuth (deg)", ref azimuthDeg, -180f, 180f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            sunMoved |= ImGui.SliderFloat("Sun Elevation (deg)", ref elevationDeg, 4f, 89f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            if (sunMoved)
            {
                float azRad = azimuthDeg * DetMath.Deg2Rad;
                float elRad = elevationDeg * DetMath.Deg2Rad;
                float cosEl = DetMath.Cos(elRad);
                l.SunDirection = new Vec3(DetMath.Sin(azRad) * cosEl, DetMath.Sin(elRad), DetMath.Cos(azRad) * cosEl).Normalized();
                LookDoc.IsDirty = true;
            }

            if (ImGui.SliderFloat("Sun Intensity", ref l.SunIntensity, 0f, 8f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.EditColor3("Sun Color", ref l.SunColor))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.EditColor3("Ambient Sky", ref l.AmbientSky))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.EditColor3("Ambient Ground", ref l.AmbientGround))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.EditColor3("Fog Color", ref l.FogColor))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Fog Density", ref l.FogDensity, 0f, 0.15f, "%.4f"))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (ImGui.CollapsingHeader("Directional Shadows", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGuiFieldHelpers.CheckboxByte("Shadows Enabled", ref l.ShadowsEnabled))
            {
                LookDoc.IsDirty = true;
                commit = true;
            }

            if (ImGuiFieldHelpers.DragVec3("Shadow Center", ref l.ShadowCenter, 0.1f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Shadow Distance", ref l.ShadowDistance, 4f, 120f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Shadow Bias", ref l.ShadowBias, 0f, 0.02f, "%.5f"))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Normal Bias", ref l.ShadowNormalBias, 0f, 0.25f, "%.4f"))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Shadow Strength", ref l.ShadowStrength, 0f, 1f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int sizeIdx = Array.IndexOf(s_shadowSizeValues, l.ShadowMapSize);
            if (sizeIdx < 0)
            {
                sizeIdx = 2;
            }

            if (ImGui.Combo("Shadow Map Size", ref sizeIdx, s_shadowSizeLabels, s_shadowSizeLabels.Length))
            {
                l.ShadowMapSize = s_shadowSizeValues[sizeIdx];
                LookDoc.IsDirty = true;
                commit = true;
            }
        }

        if (ImGui.CollapsingHeader("Point Lights (0..3)"))
        {
            commit |= DrawPointLightEditor(0, ref l.PointLightPos0, ref l.PointLightColor0);
            commit |= DrawPointLightEditor(1, ref l.PointLightPos1, ref l.PointLightColor1);
            commit |= DrawPointLightEditor(2, ref l.PointLightPos2, ref l.PointLightColor2);
            commit |= DrawPointLightEditor(3, ref l.PointLightPos3, ref l.PointLightColor3);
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
        if (ImGui.TreeNode($"Point Light {index}"))
        {
            bool active = posRad.W > 0f && colInt.W > 0f;
            if (ImGui.Checkbox("Active", ref active))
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
            if (ImGuiFieldHelpers.DragVec3("Position", ref pos, 0.05f))
            {
                posRad.X = pos.X;
                posRad.Y = pos.Y;
                posRad.Z = pos.Z;
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            float radius = posRad.W;
            if (ImGui.DragFloat("Radius", ref radius, 0.1f, 0f, 100f))
            {
                posRad.W = radius;
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            ColorF col = new ColorF(colInt.X, colInt.Y, colInt.Z, 1f);
            if (ImGuiFieldHelpers.EditColor3("Color", ref col))
            {
                colInt.X = col.R;
                colInt.Y = col.G;
                colInt.Z = col.B;
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            float intensity = colInt.W;
            if (ImGui.DragFloat("Intensity", ref intensity, 0.05f, 0f, 20f))
            {
                colInt.W = intensity;
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
            ImGui.TreePop();
        }

        ImGui.PopID();
        return commit;
    }

    private void DrawPostFxInspector()
    {
        ref PostFxSettings p = ref LookDoc.Preset.PostFx;
        bool commit = false;

        if (ImGuiFieldHelpers.CheckboxByte("Post-FX Enabled", ref p.Enabled))
        {
            LookDoc.IsDirty = true;
            commit = true;
        }

        if (ImGui.CollapsingHeader("HDR Bloom", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGuiFieldHelpers.CheckboxByte("Bloom Enabled", ref p.BloomEnabled))
            {
                LookDoc.IsDirty = true;
                commit = true;
            }

            if (ImGui.SliderFloat("Threshold", ref p.BloomThreshold, 0f, 4f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Soft Knee", ref p.BloomSoftKnee, 0f, 1f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Intensity", ref p.BloomIntensity, 0f, 2.5f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int passes = Math.Clamp((int)p.BloomBlurPasses, 1, 6);
            if (ImGui.SliderInt("Blur Passes", ref passes, 1, 6))
            {
                p.BloomBlurPasses = (byte)passes;
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (ImGui.CollapsingHeader("Tone Mapping & Color Grading", ImGuiTreeNodeFlags.DefaultOpen))
        {
            int toneIdx = (int)p.ToneMap;
            if (ImGui.Combo("Tone Map", ref toneIdx, s_toneMapNames, s_toneMapNames.Length))
            {
                p.ToneMap = (ToneMapMode)toneIdx;
                LookDoc.IsDirty = true;
                commit = true;
            }

            if (ImGui.SliderFloat("Exposure", ref p.Exposure, 0.1f, 4f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Gamma", ref p.Gamma, 0.5f, 2.5f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Saturation", ref p.Saturation, 0f, 2.5f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Contrast", ref p.Contrast, 0.2f, 2.5f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Vignette Intensity", ref p.VignetteIntensity, 0f, 1f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.SliderFloat("Vignette Smoothness", ref p.VignetteSmoothness, 0.05f, 1f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (ImGui.CollapsingHeader("Custom Post-FX Shader"))
        {
            if (ImGuiFieldHelpers.InputFixed256("Custom Shader Name", ref LookDoc.Preset.CustomPostFxShaderName))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.DragVec4("Custom Params 0", ref p.CustomParams0, 0.02f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.DragVec4("Custom Params 1", ref p.CustomParams1, 0.02f))
            {
                LookDoc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (commit)
        {
            LookDoc.CommitUndo();
        }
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
