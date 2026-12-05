using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using BringEditor.Core;
using BringEngine.Assets;
using BringEngine.Assets.Data;
using BringEngine.Assets.Gltf;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Collision;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;

namespace BringEditor.Workspaces;

public enum LevelSelectionKind : byte
{
    None = 0,
    Object = 1,
    Collider = 2,
    Marker = 3,
}

/// <summary>
/// Workspace 2 — Level &amp; Scene Placement Studio with live Bring Engine 3D/2D preview,
/// Unity-style camera navigation, interactive 3D gizmos, ray picking, hierarchy/inspector,
/// and LDtk / Tiled (<c>.ldtk</c>/<c>.tmj</c>) tilemap import preview.
/// </summary>
public sealed unsafe class LevelWorkspace
{
    private static readonly string[] s_objectKindNames =
    {
        "Empty",
        "GltfModel",
        "Sprite",
        "Rig2D",
        "ParticleEmitter",
        "PointLight",
        "Camera",
        "Text",
    };

    private static readonly string[] s_colliderKindNames = { "Box3D", "Sphere3D", "Box2D", "Circle2D" };
    private static readonly string[] s_propertyKindNames = { "Float", "Int", "Bool", "String" };
    private static readonly string[] s_billboardNames = { "None", "Spherical", "CylindricalY" };
    private static readonly string[] s_spriteBlendNames = { "AlphaBlend", "AlphaCutout", "Additive" };
    private static readonly string[] s_spriteDrawNames = { "Simple", "Sliced", "SlicedNoCenter" };
    private static readonly string[] s_camProjNames = { "Perspective", "Orthographic" };
    private static readonly string[] s_alignHNames = { "Left", "Center", "Right" };
    private static readonly string[] s_alignVNames = { "Top", "Middle", "Bottom" };

    public readonly LevelDocument Doc = new();
    public GizmoSettings Gizmos = GizmoSettings.Default;

    private SceneId _levelScene;
    private CameraHandle _editorCamera;
    private SceneLighting _levelLighting = SceneLighting.Default;
    private PostFxSettings _levelPostFx = PostFxSettings.Default;

    private readonly List<EntityId> _objectEntities = new();
    private bool _sceneDirty = true;
    private bool _isActive;

    private LevelSelectionKind _selectionKind = LevelSelectionKind.None;
    private int _selectionIndex = -1;
    private GizmoDragState _gizmoDrag;
    private string _hierarchySearch = string.Empty;
    private string _importTilemapPath = string.Empty;
    private bool _openImportModal;

    // Unity-style camera state
    private Vec3 _camPos = new Vec3(7.5f, 6.2f, 9.2f);
    private float _camYaw = 0.68f;
    private float _camPitch = -0.42f;
    private Vec3 _orbitPivot = Vec3.Zero;
    private float _orbitDist = 12.5f;

    public CameraHandle Camera => _editorCamera;

    public LevelSelectionKind SelectionKind => _selectionKind;

    public int SelectionIndex => _selectionIndex;

    internal Vec3 OrbitPivot => _orbitPivot;

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets, string projectRoot)
    {
        _levelScene = SceneId.Create(2u, 1u);
        _sceneDirty = true;
        RebuildScene(ref world, ref alloc, stageAssets, projectRoot);
        if (Doc.Objects.Count > 1)
        {
            _selectionKind = LevelSelectionKind.Object;
            _selectionIndex = 1;
        }
    }

    public void SetActive(ref EngineWorld world, bool active)
    {
        bool changed = _isActive != active;
        _isActive = active;
        if (_editorCamera.IsValid)
        {
            CameraSystem.SetEnabled(ref world.Cameras, _editorCamera, active);
        }

        if (!active)
        {
            _gizmoDrag = default;
            for (int i = 0; i < world.RenderComponents.MeshRendererCount; i++)
            {
                if (world.RenderComponents.MeshRenderers[i].OwnerScene == _levelScene)
                {
                    world.RenderComponents.MeshRenderers[i].Visible = 0;
                }
            }

            for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
            {
                if (world.RenderComponents.Sprites[i].OwnerScene == _levelScene)
                {
                    world.RenderComponents.Sprites[i].Visible = 0;
                }
            }

            for (int i = 0; i < world.RenderComponents.TextCount; i++)
            {
                if (world.RenderComponents.Texts[i].OwnerScene == _levelScene)
                {
                    world.RenderComponents.Texts[i].Visible = 0;
                }
            }

            for (int i = 0; i < world.Particles.EmitterCapacity; i++)
            {
                if (world.Particles.EmitterAlive[i] != 0 && world.Particles.Emitters[i].OwnerScene == _levelScene)
                {
                    world.Particles.Emitters[i].Enabled = 0;
                }
            }
        }
        else if (changed)
        {
            _sceneDirty = true;
        }
    }

    public void MarkSceneDirty()
    {
        _sceneDirty = true;
    }

    public void Select(LevelSelectionKind kind, int index)
    {
        SetSelection(kind, index);
        ValidateSelection();
    }

    private void SetSelection(LevelSelectionKind kind, int index)
    {
        _selectionKind = kind;
        _selectionIndex = index;
        _gizmoDrag = default;
    }

    public void GetActiveLightingAndPostFx(out SceneLighting lighting, out PostFxSettings postFx)
    {
        lighting = _levelLighting;
        postFx = _levelPostFx;
    }

    public void EnsureSynced(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets, string projectRoot)
    {
        if (_sceneDirty)
        {
            RebuildScene(ref world, ref alloc, stageAssets, projectRoot);
        }

        UpdateEditorCameraData(ref world);
    }

    public void RebuildScene(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets, string projectRoot)
    {
        _gizmoDrag = default;
        EngineWorldSystem.DestroySceneObjects(ref world, _levelScene, ref alloc.Scratch);
        _objectEntities.Clear();

        _editorCamera = CameraSystem.CreatePerspective(
            ref world.Cameras,
            _camPos,
            _camPos + ComputeCameraForward(),
            fovYDeg: 55f,
            nearPlane: 0.1f,
            farPlane: 400f,
            ownerScene: _levelScene,
            depthOrder: 0,
            layerMask: 0x0FFF_FFFFu);

        CameraData* camPtr = CameraSystem.TryGetPtr(in world.Cameras, _editorCamera);
        if (camPtr != null)
        {
            camPtr->ClearColor = new ColorF(0.06f, 0.08f, 0.12f, 1f);
            camPtr->Enabled = (byte)(_isActive ? 1 : 0);
        }

        _levelLighting = SceneLighting.Default;
        _levelPostFx = PostFxSettings.Default;
        if (!string.IsNullOrWhiteSpace(Doc.LookPresetPath))
        {
            string? resolvedLook = PreviewStageAssets.ResolveAssetFilePath(projectRoot, Doc.LookPresetPath);
            if (resolvedLook != null && LookDataSystem.TryLoadFromFile(resolvedLook, out LookPresetData lookPreset, out _))
            {
                LookDataSystem.ApplyTo(in lookPreset, out _levelLighting, out _levelPostFx);
            }
        }

        // Pre-load referenced external project assets before instantiation
        for (int i = 0; i < Doc.Objects.Count; i++)
        {
            LevelObjectData obj = Doc.Objects[i];
            if (obj.AssetName.Length == 0)
            {
                continue;
            }

            string assetKey = obj.AssetName.ToString();
            if (obj.Kind == LevelObjectKind.GltfModel)
            {
                stageAssets.TryEnsureProjectGltfLoaded(projectRoot, assetKey, ref world, ref alloc);
            }
            else if (obj.Kind == LevelObjectKind.Sprite)
            {
                stageAssets.TryEnsureProjectTextureLoaded(projectRoot, assetKey, ref world, ref alloc);
            }
            else if (obj.Kind == LevelObjectKind.Rig2D)
            {
                stageAssets.TryEnsureProjectRig2DLoaded(projectRoot, assetKey, ref world, ref alloc);
            }
        }

        ArenaMarker mark = alloc.Scratch.SaveMarker();
        try
        {
            LevelAssetData asset = Doc.MaterializeIntoArena(ref alloc.Scratch);
            EntityId* spawned = Doc.Objects.Count > 0 ? alloc.Scratch.Alloc<EntityId>(Doc.Objects.Count, 16) : null;

            LevelDataSystem.InstantiateVisuals(
                ref world,
                in asset,
                _levelScene,
                ref _levelLighting,
                ref alloc.Scratch,
                spawned,
                Doc.Objects.Count,
                baseDir: projectRoot);

            for (int i = 0; i < Doc.Objects.Count; i++)
            {
                EntityId ent = spawned != null ? spawned[i] : EntityId.Invalid;
                _objectEntities.Add(ent);

                if (!ent.IsValid)
                {
                    continue;
                }

                LevelObjectData obj = Doc.Objects[i];
                if (obj.Kind == LevelObjectKind.GltfModel)
                {
                    bool hasAsset = obj.AssetName.Length > 0 && AssetSystem.FindGltf(in world.Assets, obj.AssetName.ToStringId()).IsValid;
                    if (!hasAsset)
                    {
                        int meshBefore = world.RenderComponents.MeshRendererCount;
                        EntityId fallback = GltfLoader.Instantiate(
                            ref world,
                            ref alloc.Scratch,
                            stageAssets.BoxGltf,
                            Vec3.Zero,
                            Quat.Identity,
                            Vec3.One,
                            _levelScene,
                            obj.Color,
                            obj.LayerMask != 0u ? obj.LayerMask : 1u);
                        if (fallback.IsValid)
                        {
                            TransformSystem.SetParent(ref world.Transforms, fallback, ent);
                            for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
                            {
                                world.RenderComponents.MeshRenderers[m].Visible = obj.Visible;
                                world.RenderComponents.MeshRenderers[m].CastShadow = obj.CastShadow;
                            }
                        }
                    }
                }
                else if (obj.Kind == LevelObjectKind.Rig2D)
                {
                    bool hasAsset = obj.AssetName.Length > 0 && Rig2DSystem.FindAsset(in world.Rigs, obj.AssetName.ToStringId()).IsValid;
                    if (!hasAsset)
                    {
                        int meshBefore = world.RenderComponents.MeshRendererCount;
                        EntityId fallback = GltfLoader.Instantiate(
                            ref world,
                            ref alloc.Scratch,
                            stageAssets.BoxGltf,
                            Vec3.Zero,
                            Quat.Identity,
                            new Vec3(0.8f, 1.4f, 0.15f),
                            _levelScene,
                            obj.Color,
                            obj.LayerMask != 0u ? obj.LayerMask : 1u);
                        if (fallback.IsValid)
                        {
                            TransformSystem.SetParent(ref world.Transforms, fallback, ent);
                            for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
                            {
                                world.RenderComponents.MeshRenderers[m].Visible = obj.Visible;
                                world.RenderComponents.MeshRenderers[m].CastShadow = obj.CastShadow;
                            }
                        }
                    }
                }
                else if (obj.Kind == LevelObjectKind.PointLight)
                {
                    int meshBefore = world.RenderComponents.MeshRendererCount;
                    EntityId bulb = GltfLoader.Instantiate(
                        ref world,
                        ref alloc.Scratch,
                        stageAssets.SphereGltf,
                        Vec3.Zero,
                        Quat.Identity,
                        new Vec3(0.28f, 0.28f, 0.28f),
                        _levelScene,
                        obj.Color,
                        1u);
                    if (bulb.IsValid)
                    {
                        TransformSystem.SetParent(ref world.Transforms, bulb, ent);
                        for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
                        {
                            world.RenderComponents.MeshRenderers[m].Visible = obj.Visible;
                            world.RenderComponents.MeshRenderers[m].CastShadow = 0;
                        }
                    }
                }
                else if (obj.Kind == LevelObjectKind.Text)
                {
                    // Ensure preview text has a valid default font if no named font was assigned
                    for (int t = 0; t < world.RenderComponents.TextCount; t++)
                    {
                        ref TextData td = ref world.RenderComponents.Texts[t];
                        if (td.Entity == ent && !td.Font.IsValid)
                        {
                            td.Font = stageAssets.DefaultFont;
                        }
                    }
                }
                else if (obj.Kind == LevelObjectKind.Sprite)
                {
                    for (int s = 0; s < world.RenderComponents.SpriteCount; s++)
                    {
                        ref SpriteData sp = ref world.RenderComponents.Sprites[s];
                        if (sp.Entity == ent && !sp.Texture.IsValid)
                        {
                            sp.Texture = stageAssets.WhiteTexture;
                        }
                    }
                }
            }

            // Keep placed LevelObjectKind.Camera instances disabled in the editor viewport so _editorCamera owns rendering
            for (int c = 0; c < world.Cameras.Capacity; c++)
            {
                if (world.Cameras.Alive[c] == 0)
                {
                    continue;
                }

                ref CameraData cd = ref world.Cameras.Slots[c];
                if (cd.OwnerScene == _levelScene && cd.Handle != _editorCamera)
                {
                    cd.Enabled = 0;
                }
            }

            // Ensure particle emitters without an explicit texture still get the soft radial glow texture
            for (int e = 0; e < world.Particles.EmitterCapacity; e++)
            {
                if (world.Particles.EmitterAlive[e] != 0 &&
                    world.Particles.Emitters[e].OwnerScene == _levelScene &&
                    !world.Particles.Emitters[e].Texture.IsValid)
                {
                    world.Particles.Emitters[e].Texture = stageAssets.RadialGlowTexture;
                }
            }

            TransformSystem.PropagateHierarchy(ref world.Transforms);
        }
        finally
        {
            alloc.Scratch.Rollback(mark);
        }

        _sceneDirty = false;
        ValidateSelection();
    }

    public void SyncSelectedObjectTransformLive(ref EngineWorld world, int objectIndex)
    {
        if ((uint)objectIndex >= (uint)Doc.Objects.Count || (uint)objectIndex >= (uint)_objectEntities.Count)
        {
            return;
        }

        EntityId ent = _objectEntities[objectIndex];
        if (!ent.IsValid)
        {
            return;
        }

        LevelObjectData obj = Doc.Objects[objectIndex];
        TransformSystem.SetLocalPosition(ref world.Transforms, ent, obj.Position);
        TransformSystem.SetLocalRotation(ref world.Transforms, ent, LevelDataSystem.EulerDegToQuat(obj.RotationEulerDeg));
        TransformSystem.SetLocalScale(ref world.Transforms, ent, obj.Scale);
        TransformSystem.PropagateHierarchy(ref world.Transforms);

        if (obj.Kind == LevelObjectKind.PointLight)
        {
            RefreshPointLightsLive(in world);
        }
    }

    public void HandleViewportInputAndOverlay(ref EngineWorld world, Vector2 vpMin, Vector2 vpSize, bool viewportHovered, float dt)
    {
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _editorCamera);
        if (cam == null)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        bool rmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Right);
        bool altDown = io.KeyAlt;

        // Hotkeys (when not flying and not typing)
        if (!io.WantTextInput && !rmbDown)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.W))
            {
                Gizmos.Mode = GizmoMode.Translate;
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.E))
            {
                Gizmos.Mode = GizmoMode.Rotate;
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.R))
            {
                Gizmos.Mode = GizmoMode.Scale;
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.F) && viewportHovered)
            {
                FocusSelected(in world);
            }
        }

        // Unity-style viewport camera controls
        if (viewportHovered)
        {
            if (rmbDown)
            {
                Vector2 delta = io.MouseDelta;
                _camYaw -= delta.X * 0.0055f;
                _camPitch = Math.Clamp(_camPitch - delta.Y * 0.0055f, -1.48f, 1.48f);

                Vec3 fwd = ComputeCameraForward();
                Vec3 right = Vec3.Cross(fwd, Vec3.Up).Normalized();
                float speed = (io.KeyShift ? 18f : 6.5f) * Math.Max(0.001f, dt);

                if (ImGui.IsKeyDown(ImGuiKey.W))
                {
                    _camPos += fwd * speed;
                }

                if (ImGui.IsKeyDown(ImGuiKey.S))
                {
                    _camPos -= fwd * speed;
                }

                if (ImGui.IsKeyDown(ImGuiKey.D))
                {
                    _camPos += right * speed;
                }

                if (ImGui.IsKeyDown(ImGuiKey.A))
                {
                    _camPos -= right * speed;
                }

                if (ImGui.IsKeyDown(ImGuiKey.E))
                {
                    _camPos += Vec3.Up * speed;
                }

                if (ImGui.IsKeyDown(ImGuiKey.Q))
                {
                    _camPos -= Vec3.Up * speed;
                }

                _orbitPivot = _camPos + fwd * _orbitDist;
            }
            else if (altDown && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                Vector2 delta = io.MouseDelta;
                _camYaw -= delta.X * 0.007f;
                _camPitch = Math.Clamp(_camPitch - delta.Y * 0.007f, -1.45f, 1.45f);
                Vec3 fwd = ComputeCameraForward();
                _camPos = _orbitPivot - fwd * _orbitDist;
            }
            else if (ImGui.IsMouseDragging(ImGuiMouseButton.Middle))
            {
                Vector2 delta = io.MouseDelta;
                Vec3 fwd = ComputeCameraForward();
                Vec3 right = Vec3.Cross(fwd, Vec3.Up).Normalized();
                Vec3 up = Vec3.Cross(right, fwd).Normalized();
                float panSpeed = Math.Max(0.004f, _orbitDist * 0.0016f);
                Vec3 pan = (-right * delta.X + up * delta.Y) * panSpeed;
                _camPos += pan;
                _orbitPivot += pan;
            }

            if (MathF.Abs(io.MouseWheel) > 1e-4f)
            {
                float zoom = io.MouseWheel * Math.Max(0.35f, _orbitDist * 0.14f);
                _camPos += ComputeCameraForward() * zoom;
                _orbitDist = Math.Clamp(Vec3.Distance(_camPos, _orbitPivot), 1.0f, 150f);
            }
        }

        // Draw overlays & gizmos via ImDrawListPtr
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(vpMin, vpMin + vpSize, true);

        if (Gizmos.ShowGrid)
        {
            ViewportGizmos.DrawGroundGrid(draw, in cam->ViewProjMatrix, vpMin, vpSize, halfExtent: 14, spacing: 1f);
        }

        if (Gizmos.ShowWireframes)
        {
            for (int i = 0; i < Doc.Colliders.Count; i++)
            {
                bool sel = _selectionKind == LevelSelectionKind.Collider && _selectionIndex == i;
                ViewportGizmos.DrawCollider(draw, in cam->ViewProjMatrix, vpMin, vpSize, Doc.Colliders[i], sel);
            }

            for (int i = 0; i < Doc.Objects.Count; i++)
            {
                LevelObjectData obj = Doc.Objects[i];
                bool sel = _selectionKind == LevelSelectionKind.Object && _selectionIndex == i;
                Vec3 worldPos = GetObjectWorldPos(in world, i, obj.Position);

                if (obj.Kind == LevelObjectKind.PointLight)
                {
                    uint lCol = sel
                        ? ImGuiFieldHelpers.PackRgba(255, 232, 95, 240)
                        : ImGuiFieldHelpers.PackRgba(255, 210, 120, 110);
                    ViewportGizmos.DrawWireSphere(draw, in cam->ViewProjMatrix, vpMin, vpSize, worldPos, Math.Max(0.4f, obj.LightRadius), lCol, sel ? 1.8f : 1.0f);
                }
                else if (obj.Kind == LevelObjectKind.Camera)
                {
                    uint cCol = sel
                        ? ImGuiFieldHelpers.PackRgba(100, 230, 255, 255)
                        : ImGuiFieldHelpers.PackRgba(120, 185, 230, 175);
                    ViewportGizmos.DrawWireBox(draw, in cam->ViewProjMatrix, vpMin, vpSize, worldPos, new Vec3(0.45f, 0.3f, 0.55f), LevelDataSystem.EulerDegToQuat(obj.RotationEulerDeg), cCol, 1.5f);
                }
                else if (obj.Kind == LevelObjectKind.Empty || sel)
                {
                    Mat4 worldMat = GetObjectWorldMatrix(in world, i, in obj);
                    uint boxCol = sel
                        ? ImGuiFieldHelpers.PackRgba(64, 224, 255, 245)
                        : ImGuiFieldHelpers.PackRgba(165, 175, 195, 120);
                    ViewportGizmos.DrawWireBoxMatrix(draw, in cam->ViewProjMatrix, vpMin, vpSize, in worldMat, minWorldHalfExtent: 0.35f, halfExtentScale: 0.52f, boxCol, sel ? 2.0f : 1.1f);
                }
            }

            for (int i = 0; i < Doc.Markers.Count; i++)
            {
                LevelMarkerData mk = Doc.Markers[i];
                bool sel = _selectionKind == LevelSelectionKind.Marker && _selectionIndex == i;
                string label = mk.Name.Length > 0 ? mk.Name.ToString() : (mk.KindText.Length > 0 ? mk.KindText.ToString() : $"Marker_{i}");
                ViewportGizmos.DrawMarkerDiamond(draw, in cam->ViewProjMatrix, vpMin, vpSize, mk.Position, label, sel);
            }
        }

        // Interactive 3D Transform Gizmo on selected item
        bool gizmoConsumedMouse = false;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)Doc.Objects.Count)
        {
            LevelObjectData obj = Doc.Objects[_selectionIndex];
            Vec3 worldPos = GetObjectWorldPos(in world, _selectionIndex, obj.Position);
            Vec3 prevWorldPos = worldPos;
            Vec3 pos = worldPos;
            Vec3 rot = obj.RotationEulerDeg;
            Vec3 scl = obj.Scale;

            bool moved = ViewportGizmos.ManipulateTransform(
                draw,
                in cam->ViewProjMatrix,
                cam->ShakenPosition,
                vpMin,
                vpSize,
                viewportHovered,
                in Gizmos,
                ref _gizmoDrag,
                ref pos,
                ref rot,
                ref scl,
                out bool commitUndo,
                out gizmoConsumedMouse);

            if (moved)
            {
                Vec3 worldDelta = pos - prevWorldPos;
                if (obj.ParentIndex >= 0)
                {
                    obj.Position += WorldDeltaToParentLocal(in world, obj.ParentIndex, worldDelta);
                }
                else
                {
                    obj.Position = pos;
                }

                obj.RotationEulerDeg = rot;
                obj.Scale = scl;
                Doc.Objects[_selectionIndex] = obj;
                Doc.IsDirty = true;
                SyncSelectedObjectTransformLive(ref world, _selectionIndex);
            }

            if (commitUndo)
            {
                Doc.CommitUndo();
            }
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)Doc.Colliders.Count)
        {
            LevelColliderData col = Doc.Colliders[_selectionIndex];
            bool isSphere = col.Kind is LevelColliderKind.Sphere3D or LevelColliderKind.Circle2D;
            Vec3 pos = col.Center;
            Vec3 rot = Vec3.Zero;
            Vec3 scl = isSphere ? new Vec3(col.Radius, col.Radius, col.Radius) : col.HalfExtents;

            bool moved = ViewportGizmos.ManipulateTransform(
                draw,
                in cam->ViewProjMatrix,
                cam->ShakenPosition,
                vpMin,
                vpSize,
                viewportHovered,
                in Gizmos,
                ref _gizmoDrag,
                ref pos,
                ref rot,
                ref scl,
                out bool commitUndo,
                out gizmoConsumedMouse);

            if (moved)
            {
                col.Center = pos;
                if (Gizmos.Mode == GizmoMode.Scale)
                {
                    if (isSphere)
                    {
                        float nextRadius = _gizmoDrag.ActiveAxis switch
                        {
                            1 => scl.Y,
                            2 => scl.Z,
                            _ => scl.X,
                        };
                        col.Radius = Math.Max(0.05f, nextRadius);
                    }
                    else
                    {
                        col.HalfExtents = new Vec3(Math.Max(0.05f, scl.X), Math.Max(0.05f, scl.Y), Math.Max(0.05f, scl.Z));
                    }
                }

                Doc.Colliders[_selectionIndex] = col;
                Doc.IsDirty = true;
            }

            if (commitUndo)
            {
                Doc.CommitUndo();
            }
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)Doc.Markers.Count)
        {
            LevelMarkerData mk = Doc.Markers[_selectionIndex];
            Vec3 pos = mk.Position;
            Vec3 rot = mk.RotationEulerDeg;
            Vec3 scl = mk.Scale;

            bool moved = ViewportGizmos.ManipulateTransform(
                draw,
                in cam->ViewProjMatrix,
                cam->ShakenPosition,
                vpMin,
                vpSize,
                viewportHovered,
                in Gizmos,
                ref _gizmoDrag,
                ref pos,
                ref rot,
                ref scl,
                out bool commitUndo,
                out gizmoConsumedMouse);

            if (moved)
            {
                mk.Position = pos;
                mk.RotationEulerDeg = rot;
                mk.Scale = scl;
                Doc.Markers[_selectionIndex] = mk;
                Doc.IsDirty = true;
            }

            if (commitUndo)
            {
                Doc.CommitUndo();
            }
        }

        // Ray-pick on viewport LMB click when not using gizmo or Alt-orbit
        if (viewportHovered && !altDown && !gizmoConsumedMouse && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            PickAtScreenPos(in world, in cam->InvViewProjMatrix, ImGui.GetMousePos(), vpMin, vpSize);
        }

        ViewportGizmos.DrawAxisTriad(draw, in cam->ViewMatrix, vpMin, vpSize);
        draw.PopClipRect();
    }

    public bool PickAtScreenPos(in EngineWorld world, in Mat4 invViewProj, Vector2 screenPos, Vector2 vpMin, Vector2 vpSize)
    {
        ViewportGizmos.ScreenToRay(screenPos, vpMin, vpSize, in invViewProj, out Vec3 rayOrigin, out Vec3 rayDir);
        return PickByRay(in world, rayOrigin, rayDir);
    }

    public bool PickByRay(in EngineWorld world, Vec3 rayOrigin, Vec3 rayDir)
    {
        float bestT = float.MaxValue;
        LevelSelectionKind bestKind = LevelSelectionKind.None;
        int bestIdx = -1;

        for (int i = 0; i < Doc.Markers.Count; i++)
        {
            if (ViewportGizmos.RayIntersectsSphere(rayOrigin, rayDir, Doc.Markers[i].Position, 0.55f, out float t) && t < bestT)
            {
                bestT = t;
                bestKind = LevelSelectionKind.Marker;
                bestIdx = i;
            }
        }

        for (int i = 0; i < Doc.Objects.Count; i++)
        {
            LevelObjectData obj = Doc.Objects[i];
            Vec3 pos = GetObjectWorldPos(in world, i, obj.Position);
            Vec3 half = new Vec3(
                Math.Max(0.4f, MathF.Abs(obj.Scale.X) * 0.5f),
                Math.Max(0.4f, MathF.Abs(obj.Scale.Y) * 0.5f),
                Math.Max(0.4f, MathF.Abs(obj.Scale.Z) * 0.5f));
            if (ViewportGizmos.RayIntersectsAabb(rayOrigin, rayDir, pos - half, pos + half, out float t) && t < bestT)
            {
                bestT = t;
                bestKind = LevelSelectionKind.Object;
                bestIdx = i;
            }
        }

        for (int i = 0; i < Doc.Colliders.Count; i++)
        {
            LevelColliderData col = Doc.Colliders[i];
            bool hit = col.Kind is LevelColliderKind.Sphere3D or LevelColliderKind.Circle2D
                ? ViewportGizmos.RayIntersectsSphere(rayOrigin, rayDir, col.Center, Math.Max(0.25f, col.Radius), out float ts)
                : ViewportGizmos.RayIntersectsAabb(rayOrigin, rayDir, col.Center - col.HalfExtents, col.Center + col.HalfExtents, out ts);
            if (hit && ts < bestT)
            {
                bestT = ts;
                bestKind = LevelSelectionKind.Collider;
                bestIdx = i;
            }
        }

        SetSelection(bestKind, bestIdx);
        return bestKind != LevelSelectionKind.None;
    }

    public void DrawViewportToolbar(EditorConsoleLog log, in EngineWorld world)
    {
        DrawModeButton("Move (W)", GizmoMode.Translate);
        ImGui.SameLine();
        DrawModeButton("Rotate (E)", GizmoMode.Rotate);
        ImGui.SameLine();
        DrawModeButton("Scale (R)", GizmoMode.Scale);

        ImGui.SameLine();
        ImGui.Checkbox("Snap", ref Gizmos.SnapEnabled);
        if (Gizmos.SnapEnabled)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(48f);
            ImGui.DragFloat("##SnapT", ref Gizmos.SnapTranslate, 0.05f, 0.05f, 10f, "%.2f");
        }

        ImGui.SameLine();
        ImGui.Checkbox("Grid", ref Gizmos.ShowGrid);
        ImGui.SameLine();
        ImGui.Checkbox("Wire", ref Gizmos.ShowWireframes);

        ImGui.SameLine();
        if (ImGui.SmallButton("Focus (F)"))
        {
            FocusSelected(in world);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Import .ldtk/.tmj"))
        {
            _openImportModal = true;
        }

        ImGui.SameLine();
        ImGuiFieldHelpers.TextDisabledUnformatted("| RMB+WASD Fly, Alt+LMB Orbit, MMB Pan");

        DrawImportTilemapModal(log);
    }

    public void DrawHierarchyPanel(EditorConsoleLog log)
    {
        if (!ImGui.Begin("Hierarchy"))
        {
            ImGui.End();
            return;
        }

        if (ImGui.Button("+ Add"))
        {
            ImGui.OpenPopup("AddLevelElementPopup");
        }

        ImGui.SameLine();
        if (ImGui.Button("Dup"))
        {
            DuplicateSelected(log);
        }

        ImGui.SameLine();
        if (ImGui.Button("Del"))
        {
            DeleteSelected(log);
        }

        if (ImGui.BeginPopup("AddLevelElementPopup"))
        {
            if (ImGui.MenuItem("Empty Object"))
            {
                AddObject(LevelObjectKind.Empty, "Empty", string.Empty);
            }

            if (ImGui.MenuItem("Preview Box (3D)"))
            {
                AddObject(LevelObjectKind.GltfModel, "Box", PreviewStageAssets.PreviewBoxAsset);
            }

            if (ImGui.MenuItem("Preview Crystal (3D)"))
            {
                AddObject(LevelObjectKind.GltfModel, "Crystal", PreviewStageAssets.PreviewCrystalAsset);
            }

            if (ImGui.MenuItem("Preview Sphere (3D)"))
            {
                AddObject(LevelObjectKind.GltfModel, "Sphere", PreviewStageAssets.PreviewSphereAsset);
            }

            if (ImGui.MenuItem("glTF Model"))
            {
                AddObject(LevelObjectKind.GltfModel, "GltfModel", string.Empty);
            }

            if (ImGui.MenuItem("2D Sprite"))
            {
                AddObject(LevelObjectKind.Sprite, "Sprite", string.Empty);
            }

            if (ImGui.MenuItem("Rig2D Character"))
            {
                AddObject(LevelObjectKind.Rig2D, "Rig2D", string.Empty);
            }

            if (ImGui.MenuItem("Particle Emitter"))
            {
                AddObject(LevelObjectKind.ParticleEmitter, "Emitter", string.Empty);
            }

            if (ImGui.MenuItem("Point Light"))
            {
                AddObject(LevelObjectKind.PointLight, "PointLight", string.Empty);
            }

            if (ImGui.MenuItem("Camera"))
            {
                AddObject(LevelObjectKind.Camera, "Camera", string.Empty);
            }

            if (ImGui.MenuItem("3D Text"))
            {
                AddObject(LevelObjectKind.Text, "Text", string.Empty);
            }

            ImGui.Separator();
            if (ImGui.MenuItem("Collider: Box3D"))
            {
                AddCollider(LevelColliderKind.Box3D);
            }

            if (ImGui.MenuItem("Collider: Sphere3D"))
            {
                AddCollider(LevelColliderKind.Sphere3D);
            }

            if (ImGui.MenuItem("Collider: Box2D"))
            {
                AddCollider(LevelColliderKind.Box2D);
            }

            if (ImGui.MenuItem("Collider: Circle2D"))
            {
                AddCollider(LevelColliderKind.Circle2D);
            }

            ImGui.Separator();
            if (ImGui.MenuItem("Gameplay Marker"))
            {
                AddMarker("SpawnPoint", "PlayerSpawn");
            }

            ImGui.EndPopup();
        }

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputText("##HierSearch", ref _hierarchySearch, 64);
        ImGui.Separator();

        if (ImGui.CollapsingHeader($"Objects ({Doc.Objects.Count})", ImGuiTreeNodeFlags.DefaultOpen))
        {
            for (int i = 0; i < Doc.Objects.Count; i++)
            {
                if (Doc.Objects[i].ParentIndex < 0)
                {
                    DrawObjectTreeNode(i, 0);
                }
            }
        }

        if (ImGui.CollapsingHeader($"Colliders ({Doc.Colliders.Count})", ImGuiTreeNodeFlags.DefaultOpen))
        {
            for (int i = 0; i < Doc.Colliders.Count; i++)
            {
                LevelColliderData c = Doc.Colliders[i];
                string label = c.Name.Length > 0 ? c.Name.ToString() : $"Collider_{i}";
                if (!MatchesSearch(label))
                {
                    continue;
                }

                bool selected = _selectionKind == LevelSelectionKind.Collider && _selectionIndex == i;
                if (ImGui.Selectable($"[Col] {label} ({c.Kind})##col_{i}", selected))
                {
                    SetSelection(LevelSelectionKind.Collider, i);
                }
            }
        }

        if (ImGui.CollapsingHeader($"Markers ({Doc.Markers.Count})", ImGuiTreeNodeFlags.DefaultOpen))
        {
            for (int i = 0; i < Doc.Markers.Count; i++)
            {
                LevelMarkerData mk = Doc.Markers[i];
                string label = mk.Name.Length > 0 ? mk.Name.ToString() : $"Marker_{i}";
                if (!MatchesSearch(label))
                {
                    continue;
                }

                bool selected = _selectionKind == LevelSelectionKind.Marker && _selectionIndex == i;
                string kindTxt = mk.KindText.Length > 0 ? mk.KindText.ToString() : "Marker";
                if (ImGui.Selectable($"[Mkr] {label} <{kindTxt}>##mkr_{i}", selected))
                {
                    SetSelection(LevelSelectionKind.Marker, i);
                }
            }
        }

        ImGui.End();
    }

    public void DrawInspectorPanel(ref EngineWorld world)
    {
        if (!ImGui.Begin("Inspector"))
        {
            ImGui.End();
            return;
        }

        ImGui.PushItemWidth(-130f);

        if (ImGui.CollapsingHeader("Level Document"))
        {
            bool docEdited = false;
            if (ImGui.InputText("Level Name", ref Doc.Name, 60))
            {
                Doc.IsDirty = true;
            }

            docEdited |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.InputText("Look Preset Path", ref Doc.LookPresetPath, 240))
            {
                Doc.IsDirty = true;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                docEdited = true;
                _sceneDirty = true;
            }

            if (ImGui.InputText("Tilemap Path", ref Doc.TilemapPath, 240))
            {
                Doc.IsDirty = true;
            }

            docEdited |= ImGui.IsItemDeactivatedAfterEdit();

            if (docEdited)
            {
                Doc.CommitUndo();
            }
        }

        ImGui.Separator();

        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)Doc.Objects.Count)
        {
            DrawObjectInspector(ref world, _selectionIndex);
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)Doc.Colliders.Count)
        {
            DrawColliderInspector(_selectionIndex);
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)Doc.Markers.Count)
        {
            DrawMarkerInspector(_selectionIndex);
        }
        else
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("Select an Object, Collider, or Marker in the Hierarchy or click in the Viewport.");
        }

        ImGui.PopItemWidth();
        ImGui.End();
    }

    public void InsertAssetFromBrowser(ProjectAssetItem item, EditorConsoleLog log)
    {
        if (item.Category == AssetCategory.Models3D)
        {
            AddObject(LevelObjectKind.GltfModel, Path.GetFileNameWithoutExtension(item.FileName), item.RelativePath);
            log.Info($"Inserted 3D model '{item.RelativePath}' into Level.");
        }
        else if (item.Category == AssetCategory.Vfx)
        {
            AddObject(LevelObjectKind.ParticleEmitter, Path.GetFileNameWithoutExtension(item.FileName), item.RelativePath);
            log.Info($"Inserted VFX emitter '{item.RelativePath}' into Level.");
        }
        else if (item.Category == AssetCategory.Art2D)
        {
            LevelObjectKind kind = item.FileName.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase)
                ? LevelObjectKind.Rig2D
                : LevelObjectKind.Sprite;
            AddObject(kind, Path.GetFileNameWithoutExtension(item.FileName), item.RelativePath);
            log.Info($"Inserted {kind} '{item.RelativePath}' into Level.");
        }
    }

    public bool ImportTilemapFromFile(string path, out string summary, out string error)
    {
        summary = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"Tilemap file not found: '{path}'.";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            error = $"Failed to read tilemap file '{path}': {ex.Message}";
            return false;
        }

        bool isLdtk = path.EndsWith(".ldtk", StringComparison.OrdinalIgnoreCase) ||
                      path.EndsWith(".ldtkl", StringComparison.OrdinalIgnoreCase);
        bool ok = ImportTilemapFromBytes(bytes, isLdtk, out summary, out error, commitUndo: false);
        if (ok)
        {
            Doc.TilemapPath = path;
            Doc.CommitUndo();
        }

        return ok;
    }

    public bool ImportTilemapFromBytes(ReadOnlySpan<byte> utf8, bool isLdtk, out string summary, out string error, bool commitUndo = true)
    {
        summary = string.Empty;
        nuint cap = (nuint)Math.Max(512 * 1024, utf8.Length * 12 + 131072);
        LinearArena arena = LinearArena.Create(cap, StringId.Hash("TilemapImport").Value);
        try
        {
            TilemapImportOptions opts = TilemapImportOptions.Default;
            bool loaded = isLdtk
                ? LdtkImporter.TryLoadFromBytes(utf8, ref arena, in opts, out ImportedTilemapData map, out error)
                : TiledImporter.TryLoadFromBytes(utf8, ref arena, in opts, out map, out error);
            if (!loaded)
            {
                return false;
            }

            float tileWorld = map.HasCollision != 0 ? map.Collision.TileSize.ToFloat() : 1f;
            if (tileWorld <= 0.01f)
            {
                tileWorld = 1f;
            }

            int addedTiles = 0;
            const int MaxPreviewTiles = 256;

            if (map.VisualTiles != null && map.VisualTileCount > 0)
            {
                int limit = Math.Min(map.VisualTileCount, MaxPreviewTiles);
                for (int i = 0; i < limit; i++)
                {
                    TileVisualCellData cell = map.VisualTiles[i];
                    LevelObjectData tileObj = LevelObjectData.Default;
                    string tName = $"Tile_{cell.CellX}_{cell.CellY}";
                    tileObj.Id = StringId.Hash(tName);
                    tileObj.Name = FixedString64.From(tName);
                    tileObj.Kind = LevelObjectKind.GltfModel;
                    tileObj.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                    tileObj.Position = new Vec3((cell.CellX + 0.5f) * tileWorld, (cell.CellY + 0.5f) * tileWorld, -cell.LayerIndex * 0.1f);
                    tileObj.Scale = new Vec3(tileWorld * 0.96f, tileWorld * 0.96f, tileWorld * 0.5f);
                    tileObj.Color = new ColorF(0.32f + (cell.TileId % 5) * 0.12f, 0.58f, 0.72f, 1f);
                    Doc.Objects.Add(tileObj);
                    addedTiles++;
                }
            }
            else if (map.HasCollision != 0 && map.Collision.Cells != null)
            {
                for (int y = 0; y < map.GridHeight && addedTiles < MaxPreviewTiles; y++)
                {
                    for (int x = 0; x < map.GridWidth && addedTiles < MaxPreviewTiles; x++)
                    {
                        TileCellKind tt = map.Collision.Cells[y * map.Collision.Width + x];
                        if (tt == TileCellKind.Empty)
                        {
                            continue;
                        }

                        LevelObjectData tileObj = LevelObjectData.Default;
                        string tName = $"SolidTile_{x}_{y}";
                        tileObj.Id = StringId.Hash(tName);
                        tileObj.Name = FixedString64.From(tName);
                        tileObj.Kind = LevelObjectKind.GltfModel;
                        tileObj.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                        tileObj.Position = new Vec3((x + 0.5f) * tileWorld, (y + 0.5f) * tileWorld, 0f);
                        tileObj.Scale = new Vec3(tileWorld * 0.96f, tileWorld * 0.96f, tileWorld * 0.5f);
                        tileObj.Color = tt == TileCellKind.OneWayPlatform
                            ? new ColorF(0.45f, 0.85f, 0.55f, 1f)
                            : new ColorF(0.42f, 0.50f, 0.62f, 1f);
                        Doc.Objects.Add(tileObj);
                        addedTiles++;
                    }
                }
            }

            int addedColliders = 0;
            if (map.Colliders != null && map.ColliderCount > 0)
            {
                for (int i = 0; i < map.ColliderCount; i++)
                {
                    Doc.Colliders.Add(map.Colliders[i]);
                    addedColliders++;
                }
            }

            int addedMarkers = 0;
            if (map.Markers != null && map.MarkerCount > 0)
            {
                for (int i = 0; i < map.MarkerCount; i++)
                {
                    LevelMarkerData mk = map.Markers[i];
                    int origStart = mk.PropertyStart;
                    int origCount = mk.PropertyCount;
                    mk.PropertyStart = origCount > 0 ? Doc.Properties.Count : 0;
                    mk.PropertyCount = 0;

                    if (origCount > 0 && map.Properties != null)
                    {
                        for (int p = 0; p < origCount; p++)
                        {
                            int srcIdx = origStart + p;
                            if ((uint)srcIdx < (uint)map.PropertyCount)
                            {
                                Doc.Properties.Add(map.Properties[srcIdx]);
                                mk.PropertyCount++;
                            }
                        }
                    }

                    Doc.Markers.Add(mk);
                    addedMarkers++;
                }
            }

            if (commitUndo)
            {
                Doc.CommitUndo();
            }

            _sceneDirty = true;
            summary = $"Imported {(isLdtk ? "LDtk" : "Tiled")} '{map.Name}' ({map.GridWidth}x{map.GridHeight}): +{addedTiles} preview tiles, +{addedColliders} colliders, +{addedMarkers} markers.";
            error = string.Empty;
            return true;
        }
        finally
        {
            arena.Dispose();
        }
    }

    public void DuplicateSelected(EditorConsoleLog log)
    {
        _gizmoDrag = default;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)Doc.Objects.Count)
        {
            LevelObjectData copy = Doc.Objects[_selectionIndex];
            string newName = $"{(copy.Name.Length > 0 ? copy.Name.ToString() : "Object")}_Copy";
            copy.Name = FixedString64.From(newName);
            copy.Id = StringId.Hash($"{newName}_{Doc.Objects.Count}");
            copy.Position += new Vec3(0.75f, 0f, 0f);
            Doc.Objects.Add(copy);
            _selectionIndex = Doc.Objects.Count - 1;
            Doc.CommitUndo();
            _sceneDirty = true;
            log.Info($"Duplicated object '{newName}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)Doc.Colliders.Count)
        {
            LevelColliderData copy = Doc.Colliders[_selectionIndex];
            string newName = $"{(copy.Name.Length > 0 ? copy.Name.ToString() : "Collider")}_Copy";
            copy.Name = FixedString64.From(newName);
            copy.Id = StringId.Hash($"{newName}_{Doc.Colliders.Count}");
            copy.Center += new Vec3(0.75f, 0f, 0f);
            Doc.Colliders.Add(copy);
            _selectionIndex = Doc.Colliders.Count - 1;
            Doc.CommitUndo();
            log.Info($"Duplicated collider '{newName}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)Doc.Markers.Count)
        {
            LevelMarkerData src = Doc.Markers[_selectionIndex];
            LevelMarkerData copy = src;
            string newName = $"{(copy.Name.Length > 0 ? copy.Name.ToString() : "Marker")}_Copy";
            copy.Name = FixedString64.From(newName);
            copy.Id = StringId.Hash($"{newName}_{Doc.Markers.Count}");
            copy.Position += new Vec3(0.75f, 0f, 0f);
            copy.PropertyStart = src.PropertyCount > 0 ? Doc.Properties.Count : 0;
            copy.PropertyCount = 0;

            for (int p = 0; p < src.PropertyCount; p++)
            {
                int srcIdx = src.PropertyStart + p;
                if ((uint)srcIdx < (uint)Doc.Properties.Count)
                {
                    Doc.Properties.Add(Doc.Properties[srcIdx]);
                    copy.PropertyCount++;
                }
            }

            Doc.Markers.Add(copy);
            _selectionIndex = Doc.Markers.Count - 1;
            Doc.CommitUndo();
            log.Info($"Duplicated marker '{newName}'.");
        }
    }

    public void DeleteSelected(EditorConsoleLog log)
    {
        _gizmoDrag = default;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)Doc.Objects.Count)
        {
            string name = Doc.Objects[_selectionIndex].Name.ToString();
            Doc.RemoveObjectAt(_selectionIndex);
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            Doc.CommitUndo();
            _sceneDirty = true;
            log.Info($"Deleted object '{name}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)Doc.Colliders.Count)
        {
            string name = Doc.Colliders[_selectionIndex].Name.ToString();
            Doc.Colliders.RemoveAt(_selectionIndex);
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            Doc.CommitUndo();
            log.Info($"Deleted collider '{name}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)Doc.Markers.Count)
        {
            string name = Doc.Markers[_selectionIndex].Name.ToString();
            Doc.RemoveMarkerAt(_selectionIndex);
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            Doc.CommitUndo();
            log.Info($"Deleted marker '{name}'.");
        }
    }

    public bool TryUndo()
    {
        _gizmoDrag = default;
        if (!Doc.TryUndo())
        {
            return false;
        }

        _sceneDirty = true;
        ValidateSelection();
        return true;
    }

    public bool TryRedo()
    {
        _gizmoDrag = default;
        if (!Doc.TryRedo())
        {
            return false;
        }

        _sceneDirty = true;
        ValidateSelection();
        return true;
    }

    private void AddObject(LevelObjectKind kind, string baseName, string assetName)
    {
        _gizmoDrag = default;
        int n = Doc.Objects.Count + 1;
        string name = $"{baseName}_{n}";
        LevelObjectData obj = LevelObjectData.Default;
        obj.Id = StringId.Hash(name);
        obj.Name = FixedString64.From(name);
        obj.Kind = kind;
        obj.AssetName = FixedString256.From(assetName);
        obj.Position = new Vec3(0f, kind == LevelObjectKind.PointLight ? 2.5f : 0.5f, 0f);
        if (kind == LevelObjectKind.Text)
        {
            obj.TextContent = FixedString256.From("Bring Engine");
            obj.TextScale = 0.03f;
        }

        Doc.Objects.Add(obj);
        _selectionKind = LevelSelectionKind.Object;
        _selectionIndex = Doc.Objects.Count - 1;
        Doc.CommitUndo();
        _sceneDirty = true;
    }

    private void AddCollider(LevelColliderKind kind)
    {
        _gizmoDrag = default;
        int n = Doc.Colliders.Count + 1;
        string name = $"{kind}_{n}";
        Doc.Colliders.Add(new LevelColliderData
        {
            Id = StringId.Hash(name),
            Name = FixedString64.From(name),
            Kind = kind,
            Center = new Vec3(0f, 0.5f, 0f),
            HalfExtents = new Vec3(0.5f, 0.5f, 0.5f),
            Radius = 0.6f,
            LayerMask = 1u,
            IsTrigger = 0,
        });
        _selectionKind = LevelSelectionKind.Collider;
        _selectionIndex = Doc.Colliders.Count - 1;
        Doc.CommitUndo();
    }

    private void AddMarker(string baseName, string kindText)
    {
        _gizmoDrag = default;
        int n = Doc.Markers.Count + 1;
        string name = $"{baseName}_{n}";
        Doc.Markers.Add(new LevelMarkerData
        {
            Id = StringId.Hash(name),
            Name = FixedString64.From(name),
            Kind = StringId.Hash(kindText),
            KindText = FixedString64.From(kindText),
            Position = new Vec3(0f, 0.5f, 0f),
            RotationEulerDeg = Vec3.Zero,
            Scale = Vec3.One,
            PropertyStart = 0,
            PropertyCount = 0,
        });
        _selectionKind = LevelSelectionKind.Marker;
        _selectionIndex = Doc.Markers.Count - 1;
        Doc.CommitUndo();
    }

    private void DrawObjectTreeNode(int index, int depth)
    {
        if ((uint)index >= (uint)Doc.Objects.Count || depth > 16)
        {
            return;
        }

        LevelObjectData obj = Doc.Objects[index];
        string label = obj.Name.Length > 0 ? obj.Name.ToString() : $"Object_{index}";

        bool hasChildren = false;
        for (int i = 0; i < Doc.Objects.Count; i++)
        {
            if (Doc.Objects[i].ParentIndex == index)
            {
                hasChildren = true;
                break;
            }
        }

        if (!MatchesSearch(label) && !hasChildren)
        {
            return;
        }

        ImGui.PushID(index);
        if (depth > 0)
        {
            ImGui.Indent(14f);
        }

        bool vis = obj.Visible != 0;
        if (ImGui.Checkbox("##vis", ref vis))
        {
            obj.Visible = (byte)(vis ? 1 : 0);
            Doc.Objects[index] = obj;
            Doc.CommitUndo();
            _sceneDirty = true;
        }

        ImGui.SameLine();
        bool selected = _selectionKind == LevelSelectionKind.Object && _selectionIndex == index;
        if (ImGui.Selectable($"[{obj.Kind}] {label}", selected))
        {
            SetSelection(LevelSelectionKind.Object, index);
        }

        if (hasChildren)
        {
            for (int i = 0; i < Doc.Objects.Count; i++)
            {
                if (Doc.Objects[i].ParentIndex == index)
                {
                    DrawObjectTreeNode(i, depth + 1);
                }
            }
        }

        if (depth > 0)
        {
            ImGui.Unindent(14f);
        }

        ImGui.PopID();
    }

    private void DrawObjectInspector(ref EngineWorld world, int idx)
    {
        LevelObjectData obj = Doc.Objects[idx];
        bool transformChanged = false;
        bool structChanged = false;
        bool commit = false;

        ImGui.TextColored(new Vector4(0.35f, 0.85f, 1f, 1f), $"Object #{idx}");

        if (ImGuiFieldHelpers.InputFixed64("Name", ref obj.Name))
        {
            obj.Id = obj.Name.ToStringId();
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        int kindIdx = (int)obj.Kind;
        if (ImGui.Combo("Kind", ref kindIdx, s_objectKindNames, s_objectKindNames.Length))
        {
            obj.Kind = (LevelObjectKind)kindIdx;
            structChanged = true;
            commit = true;
        }

        // Parent selector dropdown
        string parentPreview = obj.ParentIndex >= 0 && obj.ParentIndex < Doc.Objects.Count
            ? $"{obj.ParentIndex}: {Doc.Objects[obj.ParentIndex].Name}"
            : "<Root>";
        if (ImGui.BeginCombo("Parent", parentPreview))
        {
            if (ImGui.Selectable("<Root>", obj.ParentIndex < 0))
            {
                obj.ParentIndex = -1;
                structChanged = true;
                commit = true;
            }

            for (int p = 0; p < Doc.Objects.Count; p++)
            {
                if (p == idx || Doc.WouldCreateParentCycle(idx, p))
                {
                    continue;
                }

                string pLabel = $"{p}: {Doc.Objects[p].Name}";
                if (ImGui.Selectable(pLabel, obj.ParentIndex == p))
                {
                    obj.ParentIndex = p;
                    structChanged = true;
                    commit = true;
                }
            }

            ImGui.EndCombo();
        }

        if (ImGuiFieldHelpers.CheckboxByte("Visible", ref obj.Visible))
        {
            structChanged = true;
            commit = true;
        }

        ImGui.SameLine();
        if (ImGuiFieldHelpers.CheckboxByte("Cast Shadow", ref obj.CastShadow))
        {
            structChanged = true;
            commit = true;
        }

        if (ImGui.CollapsingHeader("Transform", ImGuiTreeNodeFlags.DefaultOpen))
        {
            transformChanged |= ImGuiFieldHelpers.DragVec3("Position", ref obj.Position, 0.05f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            transformChanged |= ImGuiFieldHelpers.DragVec3("Rotation (deg)", ref obj.RotationEulerDeg, 0.5f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            transformChanged |= ImGuiFieldHelpers.DragVec3("Scale", ref obj.Scale, 0.02f, 0.01f, 200f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (ImGui.CollapsingHeader("Asset & Appearance", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGuiFieldHelpers.InputFixed256("Asset Key", ref obj.AssetName))
            {
                Doc.IsDirty = true;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                structChanged = true;
                commit = true;
            }

            if (ImGuiFieldHelpers.InputFixed256("Secondary Asset", ref obj.SecondaryAssetName))
            {
                Doc.IsDirty = true;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                structChanged = true;
                commit = true;
            }

            if (ImGuiFieldHelpers.EditColor4("Tint Color", ref obj.Color))
            {
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.EditLayerMask("Layer Mask", ref obj.LayerMask, out bool maskCommitted))
            {
                structChanged = true;
            }

            commit |= maskCommitted;

            int sortLayer = obj.SortingLayer;
            if (ImGui.DragInt("Sorting Layer", ref sortLayer, 1f, short.MinValue, short.MaxValue))
            {
                obj.SortingLayer = (short)sortLayer;
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int sortOrder = obj.OrderInLayer;
            if (ImGui.DragInt("Order In Layer", ref sortOrder, 1f, short.MinValue, short.MaxValue))
            {
                obj.OrderInLayer = (short)sortOrder;
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        // Kind-specific properties
        if (obj.Kind == LevelObjectKind.Sprite && ImGui.CollapsingHeader("Sprite Settings", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGuiFieldHelpers.DragVec2("Sprite Size", ref obj.SpriteSize, 0.05f, 0.01f, 100f))
            {
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGuiFieldHelpers.DragVec2("Sprite Pivot", ref obj.SpritePivot, 0.01f, 0f, 1f))
            {
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int bb = (int)obj.SpriteBillboard;
            if (ImGui.Combo("Billboard", ref bb, s_billboardNames, s_billboardNames.Length))
            {
                obj.SpriteBillboard = (SpriteBillboardMode)bb;
                structChanged = true;
                commit = true;
            }

            int bl = (int)obj.SpriteBlend;
            if (ImGui.Combo("Blend Mode", ref bl, s_spriteBlendNames, s_spriteBlendNames.Length))
            {
                obj.SpriteBlend = (SpriteBlendMode)bl;
                structChanged = true;
                commit = true;
            }

            int dm = (int)obj.SpriteDrawMode;
            if (ImGui.Combo("Draw Mode", ref dm, s_spriteDrawNames, s_spriteDrawNames.Length))
            {
                obj.SpriteDrawMode = (SpriteDrawMode)dm;
                structChanged = true;
                commit = true;
            }
        }
        else if (obj.Kind == LevelObjectKind.PointLight && ImGui.CollapsingHeader("Point Light", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGui.DragFloat("Light Radius", ref obj.LightRadius, 0.1f, 0.1f, 100f))
            {
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.DragFloat("Light Intensity", ref obj.LightIntensity, 0.05f, 0f, 25f))
            {
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }
        else if (obj.Kind == LevelObjectKind.Camera && ImGui.CollapsingHeader("Camera", ImGuiTreeNodeFlags.DefaultOpen))
        {
            int proj = (int)obj.CameraProjection;
            if (ImGui.Combo("Projection", ref proj, s_camProjNames, s_camProjNames.Length))
            {
                obj.CameraProjection = (CameraProjection)proj;
                commit = true;
            }

            if (ImGui.DragFloat("FOV / OrthoHeight", ref obj.CameraFovOrOrtho, 0.5f, 1f, 170f))
            {
                Doc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.DragFloat("Near", ref obj.CameraNear, 0.05f, 0.01f, 100f))
            {
                Doc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.DragFloat("Far", ref obj.CameraFar, 1f, 1f, 5000f))
            {
                Doc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.InputInt("Depth Order", ref obj.CameraDepthOrder))
            {
                commit = true;
            }
        }
        else if (obj.Kind == LevelObjectKind.Text && ImGui.CollapsingHeader("Text Settings", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGuiFieldHelpers.InputFixed256("Text Content", ref obj.TextContent))
            {
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.DragFloat("Text Scale", ref obj.TextScale, 0.002f, 0.001f, 5f))
            {
                structChanged = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int ah = (int)obj.TextAlignH;
            if (ImGui.Combo("Align H", ref ah, s_alignHNames, s_alignHNames.Length))
            {
                obj.TextAlignH = (TextAlignmentH)ah;
                structChanged = true;
                commit = true;
            }

            int av = (int)obj.TextAlignV;
            if (ImGui.Combo("Align V", ref av, s_alignVNames, s_alignVNames.Length))
            {
                obj.TextAlignV = (TextAlignmentV)av;
                structChanged = true;
                commit = true;
            }
        }

        Doc.Objects[idx] = obj;
        if (transformChanged && !structChanged)
        {
            Doc.IsDirty = true;
            SyncSelectedObjectTransformLive(ref world, idx);
        }

        if (structChanged)
        {
            Doc.IsDirty = true;
            _sceneDirty = true;
        }

        if (commit)
        {
            Doc.CommitUndo();
        }
    }

    private void DrawColliderInspector(int idx)
    {
        LevelColliderData col = Doc.Colliders[idx];
        bool commit = false;

        ImGui.TextColored(new Vector4(0.35f, 0.90f, 0.55f, 1f), $"Collider #{idx}");
        if (ImGuiFieldHelpers.InputFixed64("Name", ref col.Name))
        {
            col.Id = col.Name.ToStringId();
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        int kindIdx = (int)col.Kind;
        if (ImGui.Combo("Shape Kind", ref kindIdx, s_colliderKindNames, s_colliderKindNames.Length))
        {
            col.Kind = (LevelColliderKind)kindIdx;
            Doc.IsDirty = true;
            commit = true;
        }

        if (ImGuiFieldHelpers.DragVec3("Center", ref col.Center, 0.05f))
        {
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        if (col.Kind is LevelColliderKind.Box3D or LevelColliderKind.Box2D)
        {
            if (ImGuiFieldHelpers.DragVec3("Half Extents", ref col.HalfExtents, 0.02f, 0.01f, 500f))
            {
                Doc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }
        else
        {
            if (ImGui.DragFloat("Radius", ref col.Radius, 0.02f, 0.05f, 500f))
            {
                Doc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (ImGuiFieldHelpers.EditLayerMask("Layer Mask", ref col.LayerMask, out bool maskCommitted))
        {
            Doc.IsDirty = true;
        }

        commit |= maskCommitted;

        if (ImGuiFieldHelpers.CheckboxByte("Is Trigger", ref col.IsTrigger))
        {
            Doc.IsDirty = true;
            commit = true;
        }

        Doc.Colliders[idx] = col;
        if (commit)
        {
            Doc.CommitUndo();
        }
    }

    private void DrawMarkerInspector(int idx)
    {
        LevelMarkerData mk = Doc.Markers[idx];
        bool commit = false;

        ImGui.TextColored(new Vector4(0.84f, 0.52f, 1.0f, 1f), $"Marker #{idx}");

        if (ImGuiFieldHelpers.InputFixed64("Name", ref mk.Name))
        {
            mk.Id = mk.Name.ToStringId();
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        if (ImGuiFieldHelpers.InputFixed64("Marker Kind", ref mk.KindText))
        {
            mk.Kind = mk.KindText.ToStringId();
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        if (ImGuiFieldHelpers.DragVec3("Position", ref mk.Position, 0.05f))
        {
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        if (ImGuiFieldHelpers.DragVec3("Rotation (deg)", ref mk.RotationEulerDeg, 0.5f))
        {
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        if (ImGuiFieldHelpers.DragVec3("Scale", ref mk.Scale, 0.02f, 0.01f, 100f))
        {
            Doc.IsDirty = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        Doc.Markers[idx] = mk;

        ImGui.Separator();
        ImGui.TextUnformatted($"Custom Properties ({mk.PropertyCount})");
        ImGui.SameLine();
        if (ImGui.SmallButton("+ Property"))
        {
            Doc.AddMarkerProperty(idx, new LevelPropertyData
            {
                Key = StringId.Hash($"prop_{mk.PropertyCount}"),
                KeyText = FixedString64.From($"prop_{mk.PropertyCount}"),
                Kind = LevelPropertyKind.Float,
                FloatValue = 1f,
            });
            Doc.CommitUndo();
            return;
        }

        mk = Doc.Markers[idx];
        for (int p = 0; p < mk.PropertyCount; p++)
        {
            int absIdx = mk.PropertyStart + p;
            if ((uint)absIdx >= (uint)Doc.Properties.Count)
            {
                break;
            }

            LevelPropertyData prop = Doc.Properties[absIdx];
            ImGui.PushID(p);

            ImGui.SetNextItemWidth(95f);
            if (ImGuiFieldHelpers.InputFixed64("##Key", ref prop.KeyText))
            {
                prop.Key = prop.KeyText.ToStringId();
                Doc.IsDirty = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            ImGui.SameLine();
            ImGui.SetNextItemWidth(68f);
            int pk = (int)prop.Kind;
            if (ImGui.Combo("##Kind", ref pk, s_propertyKindNames, s_propertyKindNames.Length))
            {
                prop.Kind = (LevelPropertyKind)pk;
                Doc.IsDirty = true;
                commit = true;
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(90f);
            if (prop.Kind == LevelPropertyKind.Float)
            {
                if (ImGui.DragFloat("##Val", ref prop.FloatValue, 0.05f))
                {
                    Doc.IsDirty = true;
                }

                commit |= ImGui.IsItemDeactivatedAfterEdit();
            }
            else if (prop.Kind == LevelPropertyKind.Int)
            {
                if (ImGui.DragInt("##Val", ref prop.IntValue, 1f))
                {
                    prop.FloatValue = prop.IntValue;
                    Doc.IsDirty = true;
                }

                commit |= ImGui.IsItemDeactivatedAfterEdit();
            }
            else if (prop.Kind == LevelPropertyKind.Bool)
            {
                bool b = prop.IntValue != 0;
                if (ImGui.Checkbox("##Val", ref b))
                {
                    prop.IntValue = b ? 1 : 0;
                    prop.FloatValue = prop.IntValue;
                    Doc.IsDirty = true;
                    commit = true;
                }
            }
            else
            {
                if (ImGuiFieldHelpers.InputFixed256("##Val", ref prop.StringValue))
                {
                    Doc.IsDirty = true;
                }

                commit |= ImGui.IsItemDeactivatedAfterEdit();
            }

            Doc.Properties[absIdx] = prop;

            ImGui.SameLine();
            if (ImGui.SmallButton("X"))
            {
                Doc.RemoveMarkerProperty(idx, p);
                Doc.CommitUndo();
                ImGui.PopID();
                return;
            }

            ImGui.PopID();
        }

        if (commit)
        {
            Doc.CommitUndo();
        }
    }

    private void DrawImportTilemapModal(EditorConsoleLog log)
    {
        if (_openImportModal)
        {
            ImGui.OpenPopup("Import LDtk / Tiled Tilemap");
            _openImportModal = false;
        }

        if (ImGui.BeginPopupModal("Import LDtk / Tiled Tilemap", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextUnformatted("Enter path to an .ldtk, .ldtkl, or Tiled .tmj file:");
            ImGui.SetNextItemWidth(420f);
            ImGui.InputText("##TilemapPath", ref _importTilemapPath, 260);
            if (ImGui.Button("Import"))
            {
                if (ImportTilemapFromFile(_importTilemapPath, out string summary, out string err))
                {
                    log.Info(summary);
                    ImGui.CloseCurrentPopup();
                }
                else
                {
                    log.Error($"Tilemap import failed: {err}");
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

    private void DrawModeButton(string label, GizmoMode mode)
    {
        bool active = Gizmos.Mode == mode;
        if (active)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.52f, 0.78f, 1f));
        }

        if (ImGui.SmallButton(label))
        {
            Gizmos.Mode = mode;
        }

        if (active)
        {
            ImGui.PopStyleColor();
        }
    }

    internal void FocusSelected(in EngineWorld world)
    {
        Vec3 target = Vec3.Zero;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)Doc.Objects.Count)
        {
            target = GetObjectWorldPos(in world, _selectionIndex, Doc.Objects[_selectionIndex].Position);
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)Doc.Colliders.Count)
        {
            target = Doc.Colliders[_selectionIndex].Center;
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)Doc.Markers.Count)
        {
            target = Doc.Markers[_selectionIndex].Position;
        }

        _orbitPivot = target;
        _orbitDist = 6.5f;
        _camPos = _orbitPivot - ComputeCameraForward() * _orbitDist;
    }

    private Vec3 ComputeCameraForward()
    {
        float cp = DetMath.Cos(_camPitch);
        return new Vec3(
            -DetMath.Sin(_camYaw) * cp,
            DetMath.Sin(_camPitch),
            -DetMath.Cos(_camYaw) * cp).Normalized();
    }

    private void UpdateEditorCameraData(ref EngineWorld world)
    {
        if (!_editorCamera.IsValid)
        {
            return;
        }

        CameraSystem.SetPositionAndTarget(ref world.Cameras, _editorCamera, _camPos, _camPos + ComputeCameraForward());
    }

    private void RefreshPointLightsLive(in EngineWorld world)
    {
        _levelLighting.PointLightPos0 = default;
        _levelLighting.PointLightPos1 = default;
        _levelLighting.PointLightPos2 = default;
        _levelLighting.PointLightPos3 = default;
        _levelLighting.PointLightColor0 = default;
        _levelLighting.PointLightColor1 = default;
        _levelLighting.PointLightColor2 = default;
        _levelLighting.PointLightColor3 = default;

        int slot = 0;
        for (int i = 0; i < Doc.Objects.Count && slot < 4; i++)
        {
            LevelObjectData obj = Doc.Objects[i];
            if (obj.Kind == LevelObjectKind.PointLight && obj.Visible != 0)
            {
                Vec3 pos = GetObjectWorldPos(in world, i, obj.Position);
                _levelLighting.SetPointLight(slot++, pos, Math.Max(0.1f, obj.LightRadius), obj.Color, Math.Max(0f, obj.LightIntensity));
            }
        }
    }

    internal Vec3 WorldDeltaToParentLocal(in EngineWorld world, int parentIndex, Vec3 worldDelta)
    {
        if ((uint)parentIndex < (uint)_objectEntities.Count && _objectEntities[parentIndex].IsValid)
        {
            Mat4 parentWorld = TransformSystem.GetWorldMatrix(in world.Transforms, _objectEntities[parentIndex]);
            if (Mat4.TryInvert(in parentWorld, out Mat4 invParent))
            {
                return Mat4.TransformVector(in invParent, worldDelta);
            }
        }

        return worldDelta;
    }

    internal bool ApplyWorldTranslationDelta(ref EngineWorld world, int objectIndex, Vec3 worldDelta)
    {
        if ((uint)objectIndex >= (uint)Doc.Objects.Count)
        {
            return false;
        }

        LevelObjectData obj = Doc.Objects[objectIndex];
        if (obj.ParentIndex >= 0)
        {
            obj.Position += WorldDeltaToParentLocal(in world, obj.ParentIndex, worldDelta);
        }
        else
        {
            obj.Position += worldDelta;
        }

        Doc.Objects[objectIndex] = obj;
        Doc.IsDirty = true;
        SyncSelectedObjectTransformLive(ref world, objectIndex);
        return true;
    }

    internal Vec3 GetObjectWorldPosition(in EngineWorld world, int idx)
    {
        Vec3 fallback = (uint)idx < (uint)Doc.Objects.Count ? Doc.Objects[idx].Position : Vec3.Zero;
        return GetObjectWorldPos(in world, idx, fallback);
    }

    private Mat4 GetObjectWorldMatrix(in EngineWorld world, int idx, in LevelObjectData obj)
    {
        if ((uint)idx < (uint)_objectEntities.Count && _objectEntities[idx].IsValid)
        {
            int d = TransformSystem.GetDenseIndex(in world.Transforms, _objectEntities[idx]);
            if (d >= 0)
            {
                return world.Transforms.WorldMatrix[d];
            }
        }

        return Mat4.CreateTRS(obj.Position, LevelDataSystem.EulerDegToQuat(obj.RotationEulerDeg), obj.Scale);
    }

    private Vec3 GetObjectWorldPos(in EngineWorld world, int idx, Vec3 fallback)
    {
        if ((uint)idx < (uint)_objectEntities.Count && _objectEntities[idx].IsValid)
        {
            int d = TransformSystem.GetDenseIndex(in world.Transforms, _objectEntities[idx]);
            if (d >= 0)
            {
                return world.Transforms.WorldPosition[d];
            }
        }

        return fallback;
    }

    private bool MatchesSearch(string text)
    {
        return string.IsNullOrWhiteSpace(_hierarchySearch) ||
               text.Contains(_hierarchySearch, StringComparison.OrdinalIgnoreCase);
    }

    private void ValidateSelection()
    {
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex >= (uint)Doc.Objects.Count)
        {
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex >= (uint)Doc.Colliders.Count)
        {
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex >= (uint)Doc.Markers.Count)
        {
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
        }
    }
}
