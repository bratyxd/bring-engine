using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using BringEditor.Core;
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
using BringEngine.Simulation.Collision;
using BringEngine.Simulation.Particles;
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

public enum LevelViewportMode : byte
{
    View3D = 0,
    View2D = 1,
}

public enum LevelHierarchyActionKind : byte
{
    None = 0,
    SaveScene = 1,
    SaveSceneAs = 2,
    UnloadScene = 3,
    OpenSceneAdditive = 4,
    ReloadScene = 5,
}

public readonly struct LevelHierarchyAction
{
    public readonly LevelHierarchyActionKind Kind;
    public readonly int SceneIndex;

    public LevelHierarchyAction(LevelHierarchyActionKind kind, int sceneIndex)
    {
        Kind = kind;
        SceneIndex = sceneIndex;
    }
}

public enum LevelInspectorActionKind : byte
{
    None = 0,
    OpenLookPreset = 1,
    OpenVfxPreset = 2,
}

public readonly struct LevelInspectorAction
{
    public readonly LevelInspectorActionKind Kind;
    public readonly string TargetPath;

    public LevelInspectorAction(LevelInspectorActionKind kind, string targetPath)
    {
        Kind = kind;
        TargetPath = targetPath;
    }
}

/// <summary>
/// Read-only Hierarchy search item descriptor exposed for Command Palette (<c>Ctrl+K</c>)
/// and cross-workspace quick navigation.
/// </summary>
public readonly struct LevelHierarchySearchItem
{
    public readonly int SceneIndex;
    public readonly LevelSelectionKind Kind;
    public readonly int Index;
    public readonly string Name;
    public readonly string Subtitle;
    public readonly string Icon;

    public LevelHierarchySearchItem(
        int sceneIndex,
        LevelSelectionKind kind,
        int index,
        string name,
        string subtitle,
        string icon)
    {
        SceneIndex = sceneIndex;
        Kind = kind;
        Index = index;
        Name = name;
        Subtitle = subtitle;
        Icon = icon;
    }
}

public enum LookPresetResolutionKind : byte
{
    None = 0,
    ProjectAsset = 1,
    ExternalResolved = 2,
    MissingOrInvalid = 3,
}

public readonly struct LookPresetResolution
{
    public readonly LookPresetResolutionKind Kind;
    public readonly int MatchedAssetIndex;
    public readonly string ResolvedFullPath;
    public readonly string DisplayLabel;

    public bool CanOpenInLookDev =>
        (Kind == LookPresetResolutionKind.ProjectAsset || Kind == LookPresetResolutionKind.ExternalResolved) &&
        !string.IsNullOrEmpty(ResolvedFullPath);

    public bool IsUnresolved => Kind == LookPresetResolutionKind.MissingOrInvalid;

    public LookPresetResolution(
        LookPresetResolutionKind kind,
        int matchedAssetIndex,
        string resolvedFullPath,
        string displayLabel)
    {
        Kind = kind;
        MatchedAssetIndex = matchedAssetIndex;
        ResolvedFullPath = resolvedFullPath;
        DisplayLabel = displayLabel;
    }
}

public readonly struct VfxPresetResolution
{
    public readonly LookPresetResolutionKind Kind;
    public readonly int MatchedAssetIndex;
    public readonly string ResolvedFullPath;
    public readonly string DisplayLabel;

    public bool CanOpenInVfx =>
        (Kind == LookPresetResolutionKind.ProjectAsset || Kind == LookPresetResolutionKind.ExternalResolved) &&
        !string.IsNullOrEmpty(ResolvedFullPath);

    public bool IsUnresolved => Kind == LookPresetResolutionKind.MissingOrInvalid;

    public VfxPresetResolution(
        LookPresetResolutionKind kind,
        int matchedAssetIndex,
        string resolvedFullPath,
        string displayLabel)
    {
        Kind = kind;
        MatchedAssetIndex = matchedAssetIndex;
        ResolvedFullPath = resolvedFullPath;
        DisplayLabel = displayLabel;
    }
}

public readonly struct TilemapAssetResolution
{
    public readonly LookPresetResolutionKind Kind;
    public readonly int MatchedAssetIndex;
    public readonly string ResolvedFullPath;
    public readonly string DisplayLabel;

    public bool IsUnresolved => Kind == LookPresetResolutionKind.MissingOrInvalid;

    public TilemapAssetResolution(
        LookPresetResolutionKind kind,
        int matchedAssetIndex,
        string resolvedFullPath,
        string displayLabel)
    {
        Kind = kind;
        MatchedAssetIndex = matchedAssetIndex;
        ResolvedFullPath = resolvedFullPath;
        DisplayLabel = displayLabel;
    }
}

/// <summary>
/// Represents one loaded <see cref="LevelDocument"/> inside the multi-scene Level workspace,
/// owning its own isolated <see cref="SceneId"/> and spawned entity mapping in <see cref="EngineWorld"/>.
/// </summary>
public sealed class LevelSceneSlot
{
    public readonly LevelDocument Doc;
    public readonly SceneId RuntimeSceneId;
    public readonly List<EntityId> ObjectEntities = new();
    public readonly List<(bool HasBounds, Vec3 Min, Vec3 Max)> ObjectLocalBounds = new();
    public readonly Dictionary<int, (VfxCompoundInstance Instance, int[] InitialBursts)> ObjectVfxInstances = new();
    public readonly HashSet<int> CollapsedObjectIndices = new();
    public bool SceneCollapsed;
    public bool ObjectsSectionCollapsed;
    public bool CollidersSectionCollapsed;
    public bool MarkersSectionCollapsed;
    internal int LastObservedDocLoadRevision;
    public bool Visible = true;

    public LevelSceneSlot(LevelDocument doc, SceneId runtimeSceneId, bool visible = true)
    {
        Doc = doc;
        RuntimeSceneId = runtimeSceneId;
        Visible = visible;
        LastObservedDocLoadRevision = doc.LoadRevision;
    }
}

/// <summary>
/// Workspace 2 — Level &amp; Multi-Scene (Additive Sub-Scene) Placement Studio with live Bring Engine 3D/2D preview,
/// Unity-style camera navigation, interactive 3D gizmos, cross-scene ray picking, hierarchy/inspector,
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
        "Tilemap",
    };

    private static readonly StringComparison s_pathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private static readonly string[] s_colliderKindNames = { "Box3D", "Sphere3D", "Box2D", "Circle2D" };
    private static readonly string[] s_propertyKindNames = { "Float", "Int", "Bool", "String" };
    private static readonly string[] s_billboardNames = { "None", "Spherical", "CylindricalY" };
    private static readonly string[] s_spriteBlendNames = { "AlphaBlend", "AlphaCutout", "Additive" };
    private static readonly string[] s_spriteDrawNames = { "Simple", "Sliced", "SlicedNoCenter" };
    private static readonly string[] s_camProjNames = { "Perspective", "Orthographic" };
    private static readonly string[] s_alignHNames = { "Left", "Center", "Right" };
    private static readonly string[] s_alignVNames = { "Top", "Middle", "Bottom" };

    public const float Min2DOrthoHeight = 0.5f;
    public const float Max2DOrthoHeight = 250f;
    public const float Default2DOrthoHeight = 12f;
    public const float Camera2DZ = 20f;
    public const float Camera2DNear = -480f;
    public const float Camera2DFar = 520f;

    private const float SpritePickMinHalfZ = 0.05f;

    public GizmoSettings Gizmos = GizmoSettings.Default;

    private readonly List<LevelSceneSlot> _scenes = new();
    private readonly List<SceneId> _pendingDestroyScenes = new();
    private string _projectRoot = string.Empty;

    private SceneId _editorCameraScene = SceneId.Create(2u, 1u);
    private uint _nextSceneSlotIndex = 100u;
    private uint _sceneSlotGeneration = 1u;
    private int _nextAdditiveSceneNumber = 1;
    private int _activeSceneIndex;
    private int _selectedSceneIndex;

    private CameraHandle _editorCamera;
    private LookPresetData _activeLookPreset = LookPresetData.Default;
    private SceneLighting _baseLookLighting = SceneLighting.Default;
    private SceneLighting _levelLighting = SceneLighting.Default;

    private bool _sceneDirty = true;
    private bool _lookDirty;
    private bool _postFxShaderNeedsEnsure = true;
    private bool _isActive;

    // Stage assets, asset browser & Tier 1/Tier 2 extension hosts
    private PreviewStageAssets? _stageAssets;
    private AssetBrowserPanel? _lastAssetBrowser;
    private EditorSchemaRegistry? _schemaRegistry;
    private EditorPluginHost? _pluginHost;
    private Func<EditorPluginContext>? _pluginContextProvider;
    private readonly List<EditorSceneMarkerInfo> _sceneMarkerInfoScratch = new(32);
    private int _pendingPluginMarkerUndoScene = -1;
    private int _pendingPluginMarkerUndoMarkerIndex = -1;

    // Live VFX playback controls for selected ParticleEmitter objects
    private bool _vfxPreviewPaused;
    private float _vfxPreviewTimeScale = 1.0f;
    private bool _vfxPendingStepFrame;
    private string _cachedVfxShaderErrorPath = string.Empty;
    private long _cachedVfxShaderErrorWriteTicks = long.MinValue;
    private readonly List<string> _cachedVfxLayerShaderNames = new(8);
    private readonly List<int> _cachedVfxLayerInitialBursts = new(8);

    // Event-driven Look, VFX, Tilemap & Rig2D resolution caches (zero per-frame disk I/O)
    private IReadOnlyList<ProjectAssetItem>? _cachedLookAssetsRef;
    private int _cachedLookRev = int.MinValue;
    private int _cachedLookCount = -1;
    private string _cachedLookRoot = string.Empty;
    private string _cachedLookRawPath = string.Empty;
    private LookPresetResolution _cachedLookResolution;

    private IReadOnlyList<ProjectAssetItem>? _fallbackLookOptSrc;
    private int _fallbackLookOptRev = int.MinValue;
    private int _fallbackLookOptCount = -1;
    private AssetPickerOption[] _fallbackLookPickerOptions = Array.Empty<AssetPickerOption>();

    private IReadOnlyList<ProjectAssetItem>? _cachedVfxAssetsRef;
    private int _cachedVfxRev = int.MinValue;
    private int _cachedVfxCount = -1;
    private string _cachedVfxRoot = string.Empty;
    private readonly Dictionary<string, VfxPresetResolution> _cachedVfxResolutions = new(StringComparer.Ordinal);

    private IReadOnlyList<ProjectAssetItem>? _cachedTilemapAssetsRef;
    private int _cachedTilemapRev = int.MinValue;
    private int _cachedTilemapCount = -1;
    private string _cachedTilemapRoot = string.Empty;
    private readonly Dictionary<string, TilemapAssetResolution> _cachedTilemapResolutions = new(StringComparer.Ordinal);

    private nint _cachedRigTablePtr;
    private Rig2DAssetHandle _cachedRigSecondaryHandle = Rig2DAssetHandle.Invalid;
    private StringId _cachedRigName;
    private nint _cachedRigClipsPtr;
    private nint _cachedRigSkinsPtr;
    private int _cachedRigClipCount = -1;
    private int _cachedRigSkinCount = -1;
    private readonly List<AssetPickerOption> _cachedRigSecondaryOptions = new(16);

    internal int CachedVfxResolutionCount => _cachedVfxResolutions.Count;

    internal int CachedTilemapResolutionCount => _cachedTilemapResolutions.Count;

    private LevelSelectionKind _selectionKind = LevelSelectionKind.None;
    private int _selectionIndex = -1;
    private GizmoDragState _gizmoDrag;
    private LevelViewportTool _activeTool = LevelViewportTool.Move;
    private GizmoCoordinateSpace _coordinateSpace = GizmoCoordinateSpace.World;
    private EditorConsoleLog? _lastConsoleLog;
    private bool _inspectorLocked;
    private int _lockedSceneIndex = -1;
    private LevelSelectionKind _lockedSelectionKind = LevelSelectionKind.None;
    private int _lockedSelectionIndex = -1;
    private readonly struct VisibleLevelHierarchyRow
    {
        public readonly int SceneIndex;
        public readonly LevelSelectionKind Kind;
        public readonly int Index;

        public VisibleLevelHierarchyRow(int sceneIndex, LevelSelectionKind kind, int index)
        {
            SceneIndex = sceneIndex;
            Kind = kind;
            Index = index;
        }
    }

    private string _hierarchySearch = string.Empty;
    private int _hierarchyRowCounter;
    private bool _hierarchyAllExpanded = true;
    private readonly HierarchyTreeIndex _objectTreeScratch = new();
    private readonly List<int> _collapseRemapScratch = new(32);
    private readonly List<HierarchyCollapsedIdentity> _undoCollapseIdentitiesScratch = new(32);
    private readonly List<VisibleLevelHierarchyRow> _visibleHierarchyRows = new(64);
    private byte[] _objSearchMatchMask = Array.Empty<byte>();
    private int _lastVisibleHierarchyRowCount;
    private float _lastHierarchyContentHeight;
    private bool _pendingFocusFromHierarchy;
    private int _pendingFocusScene = -1;
    private LevelSelectionKind _pendingFocusKind = LevelSelectionKind.None;
    private int _pendingFocusIndex = -1;
    private string _importTilemapPath = string.Empty;
    private bool _openImportModal;
    private int _importModalDrawnFrame = -1;

    // Unity-style 3D camera state
    private Vec3 _camPos = new Vec3(7.5f, 6.2f, 9.2f);
    private float _camYaw = 0.68f;
    private float _camPitch = -0.42f;
    private Vec3 _orbitPivot = Vec3.Zero;
    private float _orbitDist = 12.5f;

    // 2D orthographic XY viewport state (kept independent so 3D <-> 2D toggles never drift pitch/yaw)
    private LevelViewportMode _viewportMode = LevelViewportMode.View3D;
    private Vec2 _cam2DCenter = Vec2.Zero;
    private float _cam2DOrthoHeight = Default2DOrthoHeight;
    private bool _isPanning2D;

    public LevelWorkspace()
    {
        var initialDoc = new LevelDocument();
        _scenes.Add(new LevelSceneSlot(initialDoc, AllocateSceneSlotId()));
        _activeSceneIndex = 0;
        _selectedSceneIndex = 0;
    }

    public IReadOnlyList<LevelSceneSlot> Scenes => _scenes;

    public int ActiveSceneIndex => _activeSceneIndex;

    public LevelSceneSlot ActiveScene => _scenes[_activeSceneIndex];

    public LevelDocument Doc => _scenes[_activeSceneIndex].Doc;

    public int SelectedSceneIndex => _selectedSceneIndex;

    public LevelSceneSlot SelectedScene => (_selectedSceneIndex >= 0 && _selectedSceneIndex < _scenes.Count)
        ? _scenes[_selectedSceneIndex]
        : _scenes[_activeSceneIndex];

    public int TargetSceneIndex => HasValidSelection() ? _selectedSceneIndex : _activeSceneIndex;

    public LevelSceneSlot TargetScene => _scenes[TargetSceneIndex];

    public bool IsVfxPreviewPaused
    {
        get => _vfxPreviewPaused;
        set => _vfxPreviewPaused = value;
    }

    public float VfxPreviewTimeScale
    {
        get => _vfxPreviewTimeScale;
        set => _vfxPreviewTimeScale = float.IsFinite(value) ? Math.Clamp(value, 0.05f, 2.0f) : 1.0f;
    }

    internal float ComputeVfxPreviewStepDt(float rawDt)
    {
        float safeDt = float.IsFinite(rawDt) && rawDt > 0f ? rawDt : 0f;
        if (_vfxPreviewPaused)
        {
            return ConsumeVfxStepFrame() ? (1f / 60f) : 0f;
        }

        return safeDt * _vfxPreviewTimeScale;
    }

    public bool ConsumeVfxStepFrame()
    {
        bool step = _vfxPendingStepFrame;
        _vfxPendingStepFrame = false;
        return step;
    }

    public void SetExtensionHosts(
        EditorSchemaRegistry? schemaRegistry,
        EditorPluginHost? pluginHost,
        Func<EditorPluginContext>? pluginContextProvider = null)
    {
        _schemaRegistry = schemaRegistry;
        _pluginHost = pluginHost;
        _pluginContextProvider = pluginContextProvider;
    }

    public void SetAssetBrowserReference(AssetBrowserPanel? assetBrowser)
    {
        _lastAssetBrowser = assetBrowser;
    }

    public bool ContainsSceneSlot(LevelSceneSlot? slot)
    {
        if (slot == null)
        {
            return false;
        }

        for (int i = 0; i < _scenes.Count; i++)
        {
            if (ReferenceEquals(_scenes[i], slot))
            {
                return true;
            }
        }

        return false;
    }

    public bool HasAnyDirtyScene
    {
        get
        {
            for (int i = 0; i < _scenes.Count; i++)
            {
                if (_scenes[i].Doc.IsDirty)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public CameraHandle Camera => _editorCamera;

    public LevelSelectionKind SelectionKind => _selectionKind;

    public int SelectionIndex => _selectionIndex;

    internal Vec3 OrbitPivot => _orbitPivot;

    public LevelViewportMode ViewportMode => _viewportMode;

    public bool Is2DMode => _viewportMode == LevelViewportMode.View2D;

    public Vec2 Camera2DCenter => _cam2DCenter;

    public float Camera2DOrthoHeight => _cam2DOrthoHeight;

    internal float Camera3DYaw => _camYaw;

    internal float Camera3DPitch => _camPitch;

    internal bool IsGizmoDragging => _gizmoDrag.IsDragging;

    internal int GizmoActiveAxis => _gizmoDrag.ActiveAxis;

    public LevelViewportTool ActiveTool => _activeTool;

    public GizmoCoordinateSpace CoordinateSpace
    {
        get => _coordinateSpace;
        set => _coordinateSpace = value;
    }

    public bool IsInspectorLocked
    {
        get => _inspectorLocked;
        set => SetInspectorLocked(value);
    }

    public void SetInspectorLocked(bool locked)
    {
        if (locked)
        {
            if (HasValidSelection())
            {
                _inspectorLocked = true;
                _lockedSceneIndex = _selectedSceneIndex;
                _lockedSelectionKind = _selectionKind;
                _lockedSelectionIndex = _selectionIndex;
            }
            else
            {
                _inspectorLocked = false;
                _lockedSceneIndex = -1;
                _lockedSelectionKind = LevelSelectionKind.None;
                _lockedSelectionIndex = -1;
            }
        }
        else
        {
            UnlockInspector();
        }
    }

    public void UnlockInspector()
    {
        _inspectorLocked = false;
        _lockedSceneIndex = -1;
        _lockedSelectionKind = LevelSelectionKind.None;
        _lockedSelectionIndex = -1;
    }

    internal int LockedSceneIndexForTest => _lockedSceneIndex;

    internal LevelSelectionKind LockedSelectionKindForTest => _lockedSelectionKind;

    internal int LockedSelectionIndexForTest => _lockedSelectionIndex;

    public void SetActiveTool(LevelViewportTool tool)
    {
        _activeTool = tool;
        switch (tool)
        {
            case LevelViewportTool.Move:
                SetGizmoMode(GizmoMode.Translate);
                break;

            case LevelViewportTool.Rotate:
                SetGizmoMode(GizmoMode.Rotate);
                break;

            case LevelViewportTool.Scale:
                SetGizmoMode(GizmoMode.Scale);
                break;

            default:
                _gizmoDrag = GizmoDragState.None;
                break;
        }
    }

    public void SetGizmoMode(GizmoMode mode)
    {
        if (Gizmos.Mode != mode)
        {
            Gizmos.Mode = mode;
            _gizmoDrag = GizmoDragState.None;
        }

        _activeTool = mode switch
        {
            GizmoMode.Rotate => LevelViewportTool.Rotate,
            GizmoMode.Scale => LevelViewportTool.Scale,
            _ => LevelViewportTool.Move,
        };
    }

    public void ResetEditorCamera()
    {
        if (Is2DMode)
        {
            _cam2DCenter = Vec2.Zero;
            _cam2DOrthoHeight = Default2DOrthoHeight;
            return;
        }

        _camPos = new Vec3(7.5f, 6.2f, 9.2f);
        _camYaw = 0.68f;
        _camPitch = -0.42f;
        _orbitPivot = Vec3.Zero;
        _orbitDist = 12.5f;
    }

    public void ApplyCameraOrientationSnap(CameraOrientationSnap snap)
    {
        if (snap == CameraOrientationSnap.None)
        {
            return;
        }

        if (snap == CameraOrientationSnap.Toggle2D3D)
        {
            SetViewportMode(Is2DMode ? LevelViewportMode.View3D : LevelViewportMode.View2D);
            return;
        }

        if (snap == CameraOrientationSnap.Reset)
        {
            ResetEditorCamera();
            return;
        }

        if (Is2DMode)
        {
            SetViewportMode(LevelViewportMode.View3D);
        }

        switch (snap)
        {
            case CameraOrientationSnap.PosX:
                _camYaw = DetMath.HalfPi;
                _camPitch = 0f;
                break;

            case CameraOrientationSnap.NegX:
                _camYaw = -DetMath.HalfPi;
                _camPitch = 0f;
                break;

            case CameraOrientationSnap.PosY:
                _camYaw = 0f;
                _camPitch = -1.46f;
                break;

            case CameraOrientationSnap.NegY:
                _camYaw = 0f;
                _camPitch = 1.46f;
                break;

            case CameraOrientationSnap.PosZ:
                _camYaw = 0f;
                _camPitch = 0f;
                break;

            case CameraOrientationSnap.NegZ:
                _camYaw = DetMath.Pi;
                _camPitch = 0f;
                break;
        }

        _orbitDist = Math.Clamp(_orbitDist, 2.0f, 150f);
        _camPos = _orbitPivot - ComputeCameraForward() * _orbitDist;
    }

    /// <summary>
    /// Creates an identity-transform <see cref="LevelObjectKind.Empty"/> parent container and reparents
    /// the currently selected object beneath it (<c>Ctrl+Shift+G</c>), matching Bring Engine's canonical
    /// grouped <c>.blevel.json</c> hierarchy convention.
    /// </summary>
    public void RequestOpenImportTilemapModal()
    {
        _openImportModal = true;
    }

    public bool TryGroupSelectedUnderEmpty(EditorConsoleLog? log = null, string? groupName = null)
    {
        if (_selectionKind != LevelSelectionKind.Object || (uint)_selectedSceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelDocument doc = _scenes[_selectedSceneIndex].Doc;
        int selIdx = _selectionIndex;
        if ((uint)selIdx >= (uint)doc.Objects.Count)
        {
            return false;
        }

        _gizmoDrag = default;
        LevelObjectData selectedObj = doc.Objects[selIdx];
        int origParent = selectedObj.ParentIndex;
        string selName = selectedObj.Name.Length > 0 ? selectedObj.Name.ToString() : $"Object_{selIdx}";
        string finalGroupName = string.IsNullOrWhiteSpace(groupName) ? $"{selName}_Group" : groupName.Trim();

        int insertIndex = selIdx;
        LevelObjectData emptyParent = LevelObjectData.Default;
        emptyParent.Id = StringId.Hash($"{finalGroupName}_{doc.Objects.Count}");
        emptyParent.Name = FixedString64.From(finalGroupName);
        emptyParent.Kind = LevelObjectKind.Empty;
        emptyParent.ParentIndex = origParent >= insertIndex ? origParent + 1 : origParent;
        emptyParent.Position = Vec3.Zero;
        emptyParent.RotationEulerDeg = Vec3.Zero;
        emptyParent.Scale = Vec3.One;
        emptyParent.Visible = 1;

        doc.Objects.Insert(insertIndex, emptyParent);

        int shiftedSelectedIdx = selIdx + 1;
        for (int i = 0; i < doc.Objects.Count; i++)
        {
            if (i == insertIndex)
            {
                continue;
            }

            LevelObjectData item = doc.Objects[i];
            if (i == shiftedSelectedIdx)
            {
                item.ParentIndex = insertIndex;
                doc.Objects[i] = item;
            }
            else if (item.ParentIndex >= insertIndex)
            {
                item.ParentIndex++;
                doc.Objects[i] = item;
            }
        }

        if (_inspectorLocked &&
            _lockedSceneIndex == _selectedSceneIndex &&
            _lockedSelectionKind == LevelSelectionKind.Object &&
            _lockedSelectionIndex >= insertIndex)
        {
            _lockedSelectionIndex++;
        }

        LevelSceneSlot slot = _scenes[_selectedSceneIndex];
        EnsureSceneCollapseSynced(slot);
        HierarchyCollapseSystem.RemapForInsert(slot.CollapsedObjectIndices, insertIndex, _collapseRemapScratch);
        slot.SceneCollapsed = false;
        slot.ObjectsSectionCollapsed = false;
        if (emptyParent.ParentIndex >= 0)
        {
            ExpandObjectAncestors(_selectedSceneIndex, emptyParent.ParentIndex, includeSelf: true);
        }

        PruneCollapsedObjects(_selectedSceneIndex);

        SetSelection(_selectedSceneIndex, LevelSelectionKind.Object, insertIndex);
        doc.CommitUndo();
        _sceneDirty = true;
        log?.Info($"Grouped '{selName}' under Empty parent '{finalGroupName}' in '{doc.DisplayName}'.");
        return true;
    }

    public bool IsObjectCollapsed(int sceneIndex, int objectIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        if ((uint)objectIndex >= (uint)slot.Doc.Objects.Count)
        {
            return false;
        }

        return slot.CollapsedObjectIndices.Contains(objectIndex);
    }

    public bool SetObjectCollapsed(int sceneIndex, int objectIndex, bool collapsed)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        if ((uint)objectIndex >= (uint)slot.Doc.Objects.Count)
        {
            return false;
        }

        RebuildObjectTreeAndPrune(slot);
        if (collapsed)
        {
            if (!_objectTreeScratch.HasChildren(objectIndex))
            {
                return false;
            }

            bool added = slot.CollapsedObjectIndices.Add(objectIndex);
            UpdateHierarchyAllExpandedFlag();
            return added;
        }

        bool removed = slot.CollapsedObjectIndices.Remove(objectIndex);
        UpdateHierarchyAllExpandedFlag();
        return removed;
    }

    public bool ToggleObjectCollapsed(int sceneIndex, int objectIndex)
    {
        return SetObjectCollapsed(sceneIndex, objectIndex, !IsObjectCollapsed(sceneIndex, objectIndex));
    }

    public bool IsSceneCollapsed(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        return slot.SceneCollapsed;
    }

    public void SetSceneCollapsed(int sceneIndex, bool collapsed)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        slot.SceneCollapsed = collapsed;
        UpdateHierarchyAllExpandedFlag();
    }

    public bool IsSectionCollapsed(int sceneIndex, LevelSelectionKind sectionKind)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        return sectionKind switch
        {
            LevelSelectionKind.Object => slot.ObjectsSectionCollapsed,
            LevelSelectionKind.Collider => slot.CollidersSectionCollapsed,
            LevelSelectionKind.Marker => slot.MarkersSectionCollapsed,
            _ => false,
        };
    }

    public void SetSectionCollapsed(int sceneIndex, LevelSelectionKind sectionKind, bool collapsed)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        switch (sectionKind)
        {
            case LevelSelectionKind.Object:
                slot.ObjectsSectionCollapsed = collapsed;
                break;

            case LevelSelectionKind.Collider:
                slot.CollidersSectionCollapsed = collapsed;
                break;

            case LevelSelectionKind.Marker:
                slot.MarkersSectionCollapsed = collapsed;
                break;
        }

        UpdateHierarchyAllExpandedFlag();
    }

    public void ExpandObjectAncestors(int sceneIndex, int objectIndex, bool includeSelf = false)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        if ((uint)objectIndex >= (uint)slot.Doc.Objects.Count || slot.CollapsedObjectIndices.Count == 0)
        {
            return;
        }

        RebuildObjectTreeScratch(slot.Doc);
        HierarchyCollapseSystem.ExpandAncestors(slot.CollapsedObjectIndices, _objectTreeScratch, objectIndex, includeSelf);
        UpdateHierarchyAllExpandedFlag();
    }

    public void RevealInHierarchy(int sceneIndex, LevelSelectionKind kind, int index)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        slot.SceneCollapsed = false;
        switch (kind)
        {
            case LevelSelectionKind.Object:
                slot.ObjectsSectionCollapsed = false;
                ExpandObjectAncestors(sceneIndex, index, includeSelf: false);
                break;

            case LevelSelectionKind.Collider:
                slot.CollidersSectionCollapsed = false;
                break;

            case LevelSelectionKind.Marker:
                slot.MarkersSectionCollapsed = false;
                break;
        }

        UpdateHierarchyAllExpandedFlag();
    }

    public void SetAllHierarchyExpanded(bool expanded)
    {
        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            EnsureSceneCollapseSynced(slot);
            RebuildObjectTreeScratch(slot.Doc);
            if (expanded)
            {
                slot.SceneCollapsed = false;
                slot.ObjectsSectionCollapsed = false;
                slot.CollidersSectionCollapsed = false;
                slot.MarkersSectionCollapsed = false;
                HierarchyCollapseSystem.ExpandAll(slot.CollapsedObjectIndices);
            }
            else
            {
                slot.SceneCollapsed = true;
                slot.ObjectsSectionCollapsed = true;
                slot.CollidersSectionCollapsed = true;
                slot.MarkersSectionCollapsed = true;
                HierarchyCollapseSystem.CollapseAllParents(slot.CollapsedObjectIndices, _objectTreeScratch);
            }
        }

        _hierarchyAllExpanded = expanded;
    }

    public void CollapseRepresentativeHierarchyForVerify()
    {
        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            EnsureSceneCollapseSynced(slot);
            slot.SceneCollapsed = false;
            slot.ObjectsSectionCollapsed = false;
            slot.CollidersSectionCollapsed = false;
            slot.MarkersSectionCollapsed = false;
            RebuildObjectTreeScratch(slot.Doc);
            HierarchyCollapseSystem.ApplyRepresentativeCollapsedPreset(slot.CollapsedObjectIndices, _objectTreeScratch);
        }

        UpdateHierarchyAllExpandedFlag();
    }

    public bool IsObjectEffectivelyVisible(int sceneIndex, int objectIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        return slot.Visible && IsObjectEffectivelyVisible(slot.Doc.Objects, objectIndex);
    }

    internal static bool IsObjectEffectivelyVisible(List<LevelObjectData> objects, int objectIndex)
    {
        int count = objects.Count;
        if ((uint)objectIndex >= (uint)count)
        {
            return false;
        }

        int cur = objectIndex;
        int guard = count;
        while ((uint)cur < (uint)count && guard-- > 0)
        {
            LevelObjectData curObj = objects[cur];
            if (curObj.Visible == 0)
            {
                return false;
            }

            int p = curObj.ParentIndex;
            if (p < 0 || p == cur)
            {
                break;
            }

            cur = p;
        }

        return true;
    }

    internal static bool IsObjectHiddenByAncestor(List<LevelObjectData> objects, int objectIndex, int parentIndex)
    {
        return (uint)parentIndex < (uint)objects.Count &&
               parentIndex != objectIndex &&
               !IsObjectEffectivelyVisible(objects, parentIndex);
    }

    public bool SetObjectVisible(int sceneIndex, int objectIndex, bool visible)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelDocument doc = _scenes[sceneIndex].Doc;
        if ((uint)objectIndex >= (uint)doc.Objects.Count)
        {
            return false;
        }

        byte target = (byte)(visible ? 1 : 0);
        LevelObjectData obj = doc.Objects[objectIndex];
        if (obj.Visible == target)
        {
            return false;
        }

        obj.Visible = target;
        doc.Objects[objectIndex] = obj;
        doc.CommitUndo();
        _sceneDirty = true;
        return true;
    }

    public void HideRepresentativeParentForVerify()
    {
        if ((uint)_activeSceneIndex >= (uint)_scenes.Count)
        {
            return;
        }

        LevelSceneSlot slot = _scenes[_activeSceneIndex];
        LevelDocument doc = slot.Doc;
        EnsureSceneCollapseSynced(slot);
        slot.SceneCollapsed = false;
        slot.ObjectsSectionCollapsed = false;
        slot.CollapsedObjectIndices.Clear();
        RebuildObjectTreeScratch(doc);

        int firstVisibleRootParent = -1;
        int targetParent = -1;
        for (int i = 0; i < doc.Objects.Count; i++)
        {
            if (_objectTreeScratch.IsRoot(i) && _objectTreeScratch.HasChildren(i) && doc.Objects[i].Visible != 0)
            {
                if (firstVisibleRootParent < 0)
                {
                    firstVisibleRootParent = i;
                }
                else
                {
                    targetParent = i;
                    break;
                }
            }
        }

        if (targetParent < 0)
        {
            targetParent = firstVisibleRootParent;
        }

        if (targetParent >= 0)
        {
            LevelObjectData obj = doc.Objects[targetParent];
            obj.Visible = 0;
            doc.Objects[targetParent] = obj;
            _sceneDirty = true;
            SetSelection(_activeSceneIndex, LevelSelectionKind.Object, targetParent);
        }

        UpdateHierarchyAllExpandedFlag();
    }

    public bool ReparentObject(int sceneIndex, int objectIndex, int newParentIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        LevelDocument doc = slot.Doc;
        EnsureSceneCollapseSynced(slot);
        if ((uint)objectIndex >= (uint)doc.Objects.Count)
        {
            return false;
        }

        if (newParentIndex >= 0)
        {
            if ((uint)newParentIndex >= (uint)doc.Objects.Count ||
                newParentIndex == objectIndex ||
                doc.WouldCreateParentCycle(objectIndex, newParentIndex))
            {
                return false;
            }
        }
        else
        {
            newParentIndex = -1;
        }

        LevelObjectData obj = doc.Objects[objectIndex];
        if (obj.ParentIndex == newParentIndex)
        {
            return false;
        }

        obj.ParentIndex = newParentIndex;
        doc.Objects[objectIndex] = obj;
        slot.SceneCollapsed = false;
        if (newParentIndex >= 0)
        {
            slot.ObjectsSectionCollapsed = false;
            ExpandObjectAncestors(sceneIndex, newParentIndex, includeSelf: true);
        }

        PruneCollapsedObjects(sceneIndex);
        doc.CommitUndo();
        _sceneDirty = true;
        return true;
    }

    public bool HandleHierarchyKeyboardStep(bool up, bool down, bool left, bool right)
    {
        if (!up && !down && !left && !right)
        {
            return false;
        }

        bool hasSearch = !string.IsNullOrWhiteSpace(_hierarchySearch);
        if (up || down)
        {
            CollectVisibleHierarchyRowsIntoList(hasSearch);
            if (_visibleHierarchyRows.Count == 0)
            {
                return false;
            }

            int pos = -1;
            for (int i = 0; i < _visibleHierarchyRows.Count; i++)
            {
                VisibleLevelHierarchyRow r = _visibleHierarchyRows[i];
                if (r.SceneIndex == _selectedSceneIndex && r.Kind == _selectionKind && r.Index == _selectionIndex)
                {
                    pos = i;
                    break;
                }
            }

            VisibleLevelHierarchyRow target;
            if (up)
            {
                target = pos > 0
                    ? _visibleHierarchyRows[pos - 1]
                    : (pos < 0 ? _visibleHierarchyRows[_visibleHierarchyRows.Count - 1] : _visibleHierarchyRows[0]);
            }
            else
            {
                target = (pos >= 0 && pos + 1 < _visibleHierarchyRows.Count)
                    ? _visibleHierarchyRows[pos + 1]
                    : (pos < 0 ? _visibleHierarchyRows[0] : _visibleHierarchyRows[_visibleHierarchyRows.Count - 1]);
            }

            SetSelection(target.SceneIndex, target.Kind, target.Index);
            return true;
        }

        if (_selectionKind != LevelSelectionKind.Object || (uint)_selectedSceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[_selectedSceneIndex];
        EnsureSceneCollapseSynced(slot);
        if ((uint)_selectionIndex >= (uint)slot.Doc.Objects.Count)
        {
            return false;
        }

        RebuildObjectTreeAndPrune(slot);
        ComputeObjectSearchMatchMask(slot.Doc, hasSearch);

        if (left)
        {
            bool hasChildren = _objectTreeScratch.HasChildren(_selectionIndex);
            bool searchForced = hasSearch && HasObjSearchMatchInDescendants(_selectionIndex);
            if (hasChildren && !slot.CollapsedObjectIndices.Contains(_selectionIndex) && !searchForced)
            {
                slot.CollapsedObjectIndices.Add(_selectionIndex);
                UpdateHierarchyAllExpandedFlag();
                return true;
            }

            int parent = _objectTreeScratch.GetParent(_selectionIndex);
            if (parent >= 0)
            {
                SetSelection(_selectedSceneIndex, LevelSelectionKind.Object, parent);
                return true;
            }

            return false;
        }

        if (right && _objectTreeScratch.HasChildren(_selectionIndex))
        {
            if (slot.CollapsedObjectIndices.Contains(_selectionIndex))
            {
                slot.CollapsedObjectIndices.Remove(_selectionIndex);
                UpdateHierarchyAllExpandedFlag();
                return true;
            }

            int child = _objectTreeScratch.GetFirstChild(_selectionIndex);
            while (child >= 0)
            {
                if (!hasSearch || HasObjSearchMatchInSelfOrDescendants(child))
                {
                    SetSelection(_selectedSceneIndex, LevelSelectionKind.Object, child);
                    return true;
                }

                child = _objectTreeScratch.GetNextSibling(child);
            }
        }

        return false;
    }

    internal int LastVisibleHierarchyRowCount => _lastVisibleHierarchyRowCount;

    internal float LastHierarchyContentHeight => _lastHierarchyContentHeight;

    internal bool IsHierarchyAllExpandedForTest => _hierarchyAllExpanded;

    internal void SetHierarchySearchForTest(string? search)
    {
        _hierarchySearch = search ?? string.Empty;
    }

    internal int GetCollapsedObjectCountForTest(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return 0;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        return slot.CollapsedObjectIndices.Count;
    }

    internal void RebuildVisibleHierarchySnapshotForTest()
    {
        CollectVisibleHierarchyRowsIntoList(!string.IsNullOrWhiteSpace(_hierarchySearch));
        _lastVisibleHierarchyRowCount = _visibleHierarchyRows.Count;
    }

    public void CollectHierarchySearchItems(List<LevelHierarchySearchItem> results)
    {
        if (results == null)
        {
            return;
        }

        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelDocument doc = _scenes[s].Doc;
            string sceneTag = GetShortSceneLabel(doc.DisplayName);

            for (int i = 0; i < doc.Objects.Count; i++)
            {
                LevelObjectData obj = doc.Objects[i];
                string name = obj.Name.Length > 0 ? obj.Name.ToString() : $"Object_{i}";
                results.Add(new LevelHierarchySearchItem(
                    s,
                    LevelSelectionKind.Object,
                    i,
                    name,
                    $"{obj.Kind} · {sceneTag}",
                    GetObjectKindIcon(obj.Kind)));
            }

            for (int i = 0; i < doc.Colliders.Count; i++)
            {
                LevelColliderData col = doc.Colliders[i];
                string name = col.Name.Length > 0 ? col.Name.ToString() : $"Collider_{i}";
                results.Add(new LevelHierarchySearchItem(
                    s,
                    LevelSelectionKind.Collider,
                    i,
                    name,
                    $"Collider ({col.Kind}) · {sceneTag}",
                    EditorIcons.SquareDashed));
            }

            for (int i = 0; i < doc.Markers.Count; i++)
            {
                LevelMarkerData mk = doc.Markers[i];
                string name = mk.Name.Length > 0 ? mk.Name.ToString() : $"Marker_{i}";
                string kindText = mk.KindText.Length > 0 ? mk.KindText.ToString() : "Marker";
                results.Add(new LevelHierarchySearchItem(
                    s,
                    LevelSelectionKind.Marker,
                    i,
                    name,
                    $"Marker ({kindText}) · {sceneTag}",
                    EditorIcons.MapPin));
            }
        }
    }

    public bool TrySelectByHistoryEntry(in EditorSelectionHistoryEntry entry)
    {
        if ((uint)entry.SubIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSelectionKind kind = (LevelSelectionKind)entry.Kind;
        LevelDocument doc = _scenes[entry.SubIndex].Doc;
        bool valid = kind switch
        {
            LevelSelectionKind.Object => (uint)entry.Index < (uint)doc.Objects.Count,
            LevelSelectionKind.Collider => (uint)entry.Index < (uint)doc.Colliders.Count,
            LevelSelectionKind.Marker => (uint)entry.Index < (uint)doc.Markers.Count,
            _ => false,
        };

        if (!valid)
        {
            return false;
        }

        SetSelection(entry.SubIndex, kind, entry.Index);
        RevealInHierarchy(entry.SubIndex, kind, entry.Index);
        return true;
    }

    public bool TryGetCurrentSelectionEntry(out EditorSelectionHistoryEntry entry)
    {
        if (!HasValidSelection())
        {
            entry = default;
            return false;
        }

        string label = GetCurrentSelectionSummary();
        string key = $"level:{_selectedSceneIndex}:{(int)_selectionKind}:{_selectionIndex}";
        entry = new EditorSelectionHistoryEntry(
            key,
            label,
            workspace: 1,
            kind: (int)_selectionKind,
            index: _selectionIndex,
            subIndex: _selectedSceneIndex);
        return true;
    }

    public string GetCurrentSelectionSummary()
    {
        if (!HasValidSelection())
        {
            return "No Selection";
        }

        LevelDocument doc = _scenes[_selectedSceneIndex].Doc;
        if (_selectionKind == LevelSelectionKind.Object)
        {
            LevelObjectData obj = doc.Objects[_selectionIndex];
            string name = obj.Name.Length > 0 ? obj.Name.ToString() : $"Object_{_selectionIndex}";
            return $"{name} ({obj.Kind})";
        }

        if (_selectionKind == LevelSelectionKind.Collider)
        {
            LevelColliderData col = doc.Colliders[_selectionIndex];
            string name = col.Name.Length > 0 ? col.Name.ToString() : $"Collider_{_selectionIndex}";
            return $"{name} ({col.Kind})";
        }

        if (_selectionKind == LevelSelectionKind.Marker)
        {
            LevelMarkerData mk = doc.Markers[_selectionIndex];
            string name = mk.Name.Length > 0 ? mk.Name.ToString() : $"Marker_{_selectionIndex}";
            return $"{name} (Marker)";
        }

        return "No Selection";
    }

    public void SetViewportMode(LevelViewportMode mode)
    {
        if (_viewportMode != mode)
        {
            _viewportMode = mode;
            _gizmoDrag = GizmoDragState.None;
            _isPanning2D = false;
        }
    }

    public void SetViewportMode(LevelViewportMode mode, ref EngineWorld world)
    {
        SetViewportMode(mode);
        UpdateEditorCameraData(ref world);
    }

    public void Set2DCamera(Vec2 center, float orthoHeight)
    {
        if (float.IsFinite(center.X) && float.IsFinite(center.Y))
        {
            _cam2DCenter = center;
        }

        if (float.IsFinite(orthoHeight))
        {
            _cam2DOrthoHeight = Math.Clamp(orthoHeight, Min2DOrthoHeight, Max2DOrthoHeight);
        }
    }

    public void Pan2DByScreenDelta(Vector2 screenDelta, float viewportHeight)
    {
        if (!float.IsFinite(screenDelta.X) || !float.IsFinite(screenDelta.Y) ||
            !float.IsFinite(viewportHeight) || viewportHeight <= 1e-3f)
        {
            return;
        }

        float worldUnitsPerPixel = _cam2DOrthoHeight / viewportHeight;
        _cam2DCenter = new Vec2(
            _cam2DCenter.X - screenDelta.X * worldUnitsPerPixel,
            _cam2DCenter.Y + screenDelta.Y * worldUnitsPerPixel);
    }

    public void Pan2DByWorldDelta(Vec2 worldDelta)
    {
        if (!float.IsFinite(worldDelta.X) || !float.IsFinite(worldDelta.Y))
        {
            return;
        }

        _cam2DCenter += worldDelta;
    }

    public void Zoom2DByWheel(float wheelDelta)
    {
        if (!float.IsFinite(wheelDelta) || MathF.Abs(wheelDelta) <= 1e-4f)
        {
            return;
        }

        float clampedWheel = Math.Clamp(wheelDelta, -120f, 120f);
        float factor = MathF.Pow(0.88f, clampedWheel);
        _cam2DOrthoHeight = Math.Clamp(_cam2DOrthoHeight * factor, Min2DOrthoHeight, Max2DOrthoHeight);
    }

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets, string projectRoot)
    {
        _stageAssets = stageAssets;
        _projectRoot = projectRoot ?? string.Empty;
        InvalidateLookResolutionCache();
        _editorCameraScene = SceneId.Create(2u, 1u);
        if (_scenes.Count == 0)
        {
            var initialDoc = new LevelDocument();
            _scenes.Add(new LevelSceneSlot(initialDoc, AllocateSceneSlotId()));
            _activeSceneIndex = 0;
            _selectedSceneIndex = 0;
        }

        _sceneDirty = true;
        RebuildScene(ref world, ref alloc, stageAssets, _projectRoot);
        if (ActiveScene.Doc.Objects.Count > 1)
        {
            SetSelection(_activeSceneIndex, LevelSelectionKind.Object, 1);
        }
    }

    public void Dispose(ref EngineWorld world, ref EngineAllocators alloc)
    {
        _pendingPluginMarkerUndoScene = -1;
        _pendingPluginMarkerUndoMarkerIndex = -1;
        _gizmoDrag = default;
        _isPanning2D = false;
        _visibleHierarchyRows.Clear();
        _undoCollapseIdentitiesScratch.Clear();
        _collapseRemapScratch.Clear();
        InvalidateLookResolutionCache();
        if (world.Entities.Capacity <= 0)
        {
            _pendingDestroyScenes.Clear();
            for (int i = 0; i < _scenes.Count; i++)
            {
                _scenes[i].ObjectEntities.Clear();
                _scenes[i].ObjectLocalBounds.Clear();
                _scenes[i].ObjectVfxInstances.Clear();
            }

            _editorCamera = CameraHandle.Invalid;
            return;
        }

        if (_editorCameraScene.IsValid)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _editorCameraScene, ref alloc.Scratch);
        }

        for (int i = 0; i < _pendingDestroyScenes.Count; i++)
        {
            if (_pendingDestroyScenes[i].IsValid)
            {
                EngineWorldSystem.DestroySceneObjects(ref world, _pendingDestroyScenes[i], ref alloc.Scratch);
            }
        }

        _pendingDestroyScenes.Clear();

        for (int i = 0; i < _scenes.Count; i++)
        {
            LevelSceneSlot slot = _scenes[i];
            if (slot.RuntimeSceneId.IsValid)
            {
                EngineWorldSystem.DestroySceneObjects(ref world, slot.RuntimeSceneId, ref alloc.Scratch);
            }

            slot.ObjectEntities.Clear();
            slot.ObjectLocalBounds.Clear();
            slot.ObjectVfxInstances.Clear();
        }

        _editorCamera = CameraHandle.Invalid;
    }

    public bool SetActiveScene(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        if (_activeSceneIndex != sceneIndex)
        {
            _activeSceneIndex = sceneIndex;
            _sceneDirty = true;
            InvalidateLookResolutionCache();
        }

        return true;
    }

    public bool SetSceneVisible(int sceneIndex, bool visible)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        if (slot.Visible == visible)
        {
            return true;
        }

        slot.Visible = visible;
        _gizmoDrag = default;
        _sceneDirty = true;
        return true;
    }

    public void ResetToSingleNewScene(bool withStarterContent = true)
    {
        QueueAllScenesForDestroy();
        _scenes.Clear();
        _nextAdditiveSceneNumber = 1;

        var doc = new LevelDocument();
        if (!withStarterContent)
        {
            doc.NewEmpty("untitled_level");
        }

        _scenes.Add(new LevelSceneSlot(doc, AllocateSceneSlotId()));
        _activeSceneIndex = 0;
        _selectedSceneIndex = 0;
        _selectionKind = LevelSelectionKind.None;
        _selectionIndex = -1;
        _visibleHierarchyRows.Clear();
        UnlockInspector();
        _gizmoDrag = default;
        _sceneDirty = true;
        UpdateHierarchyAllExpandedFlag();
        InvalidateLookResolutionCache();
    }

    public bool OpenSceneSingle(string filePath, out string error)
    {
        var doc = new LevelDocument();
        if (!doc.TryLoadFromFile(filePath, out error))
        {
            return false;
        }

        QueueAllScenesForDestroy();
        _scenes.Clear();

        _scenes.Add(new LevelSceneSlot(doc, AllocateSceneSlotId()));
        _activeSceneIndex = 0;
        _selectedSceneIndex = 0;
        _selectionKind = LevelSelectionKind.None;
        _selectionIndex = -1;
        _visibleHierarchyRows.Clear();
        UnlockInspector();
        _gizmoDrag = default;
        _sceneDirty = true;
        UpdateHierarchyAllExpandedFlag();
        InvalidateLookResolutionCache();
        return true;
    }

    public bool OpenSceneAdditive(string filePath, out string error, out int openedSceneIndex, out bool alreadyOpen)
    {
        openedSceneIndex = -1;
        alreadyOpen = false;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "Level file path cannot be empty.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex)
        {
            error = $"Invalid level file path '{filePath}': {ex.Message}";
            return false;
        }

        int existingIdx = FindSceneIndexByFilePath(fullPath);
        if (existingIdx >= 0)
        {
            alreadyOpen = true;
            openedSceneIndex = existingIdx;
            SetActiveScene(existingIdx);
            error = string.Empty;
            return true;
        }

        var doc = new LevelDocument();
        if (!doc.TryLoadFromFile(fullPath, out error))
        {
            return false;
        }

        var slot = new LevelSceneSlot(doc, AllocateSceneSlotId());
        _scenes.Add(slot);
        openedSceneIndex = _scenes.Count - 1;
        _activeSceneIndex = openedSceneIndex;
        _gizmoDrag = default;
        _sceneDirty = true;
        UpdateHierarchyAllExpandedFlag();
        InvalidateLookResolutionCache();
        return true;
    }

    public int AddNewAdditiveScene(string? baseName = null)
    {
        string name = string.IsNullOrWhiteSpace(baseName)
            ? $"sub_scene_{_nextAdditiveSceneNumber++}"
            : baseName;
        var doc = new LevelDocument();
        doc.NewEmpty(name);
        var slot = new LevelSceneSlot(doc, AllocateSceneSlotId());
        _scenes.Add(slot);
        int idx = _scenes.Count - 1;
        _activeSceneIndex = idx;
        _gizmoDrag = default;
        _sceneDirty = true;
        UpdateHierarchyAllExpandedFlag();
        InvalidateLookResolutionCache();
        return idx;
    }

    public bool UnloadScene(int sceneIndex, ref EngineWorld world, ref EngineAllocators alloc, out string unloadedName)
    {
        unloadedName = string.Empty;
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        unloadedName = slot.Doc.DisplayName;
        _pendingPluginMarkerUndoScene = -1;
        _pendingPluginMarkerUndoMarkerIndex = -1;
        if (world.Entities.Capacity > 0 && slot.RuntimeSceneId.IsValid)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, slot.RuntimeSceneId, ref alloc.Scratch);
        }

        slot.ObjectEntities.Clear();
        slot.ObjectLocalBounds.Clear();
        slot.ObjectVfxInstances.Clear();
        _visibleHierarchyRows.Clear();
        _gizmoDrag = default;

        if (_scenes.Count == 1)
        {
            var emptyDoc = new LevelDocument();
            emptyDoc.NewEmpty("untitled_level");
            _scenes[0] = new LevelSceneSlot(emptyDoc, AllocateSceneSlotId());
            _activeSceneIndex = 0;
            _selectedSceneIndex = 0;
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            UnlockInspector();
            _sceneDirty = true;
            UpdateHierarchyAllExpandedFlag();
            InvalidateLookResolutionCache();
            if (world.Entities.Capacity > 0)
            {
                RefreshPointLightsLive(in world);
            }

            return true;
        }

        _scenes.RemoveAt(sceneIndex);

        if (_activeSceneIndex == sceneIndex)
        {
            _activeSceneIndex = Math.Clamp(sceneIndex, 0, _scenes.Count - 1);
        }
        else if (_activeSceneIndex > sceneIndex)
        {
            _activeSceneIndex--;
        }

        if (_selectedSceneIndex == sceneIndex)
        {
            _selectedSceneIndex = _activeSceneIndex;
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
        }
        else if (_selectedSceneIndex > sceneIndex)
        {
            _selectedSceneIndex--;
        }

        if (_inspectorLocked)
        {
            if (_lockedSceneIndex == sceneIndex)
            {
                UnlockInspector();
            }
            else if (_lockedSceneIndex > sceneIndex)
            {
                _lockedSceneIndex--;
            }
        }

        _sceneDirty = true;
        UpdateHierarchyAllExpandedFlag();
        InvalidateLookResolutionCache();
        ValidateSelection();
        if (world.Entities.Capacity > 0)
        {
            RefreshPointLightsLive(in world);
        }

        return true;
    }

    public bool MoveSelectedObjectToScene(int targetSceneIndex, EditorConsoleLog? console = null)
    {
        if (_selectionKind != LevelSelectionKind.Object)
        {
            return false;
        }

        return MoveObjectToScene(_selectedSceneIndex, _selectionIndex, targetSceneIndex, console);
    }

    public bool MoveObjectToScene(int sourceSceneIndex, int objectIndex, int targetSceneIndex, EditorConsoleLog? console = null)
    {
        if ((uint)sourceSceneIndex >= (uint)_scenes.Count ||
            (uint)targetSceneIndex >= (uint)_scenes.Count ||
            targetSceneIndex == sourceSceneIndex)
        {
            return false;
        }

        LevelSceneSlot srcSlot = _scenes[sourceSceneIndex];
        LevelSceneSlot dstSlot = _scenes[targetSceneIndex];
        LevelDocument srcDoc = srcSlot.Doc;
        LevelDocument dstDoc = dstSlot.Doc;

        int rootIdx = objectIndex;
        int srcCount = srcDoc.Objects.Count;
        if ((uint)rootIdx >= (uint)srcCount)
        {
            return false;
        }

        // Collect target root and all descendants in topological BFS order (parent always precedes children)
        bool[] inSubtree = new bool[srcCount];
        var movedOrder = new List<int>(8);
        inSubtree[rootIdx] = true;
        movedOrder.Add(rootIdx);

        int cursor = 0;
        while (cursor < movedOrder.Count)
        {
            int cur = movedOrder[cursor++];
            for (int i = 0; i < srcCount; i++)
            {
                if (!inSubtree[i] && srcDoc.Objects[i].ParentIndex == cur)
                {
                    inSubtree[i] = true;
                    movedOrder.Add(i);
                }
            }
        }

        int dstBase = dstDoc.Objects.Count;
        int[] oldToDst = new int[srcCount];
        for (int i = 0; i < srcCount; i++)
        {
            oldToDst[i] = -1;
        }

        for (int k = 0; k < movedOrder.Count; k++)
        {
            oldToDst[movedOrder[k]] = dstBase + k;
        }

        // Append subtree into destination scene with remapped ParentIndex (detached root -> -1)
        for (int k = 0; k < movedOrder.Count; k++)
        {
            int oldIdx = movedOrder[k];
            LevelObjectData obj = srcDoc.Objects[oldIdx];
            if (k == 0)
            {
                if (obj.ParentIndex >= 0 &&
                    TryComposeWorldTransform(srcDoc.Objects, oldIdx, out Vec3 worldPos, out Vec3 worldEulerDeg, out Vec3 worldScale))
                {
                    obj.Position = worldPos;
                    obj.RotationEulerDeg = worldEulerDeg;
                    obj.Scale = worldScale;
                }

                obj.ParentIndex = -1;
            }
            else
            {
                int oldParent = obj.ParentIndex;
                obj.ParentIndex = (oldParent >= 0 && oldParent < srcCount && oldToDst[oldParent] >= 0)
                    ? oldToDst[oldParent]
                    : dstBase;
            }

            dstDoc.Objects.Add(obj);
        }

        // Remove moved objects from source scene and remap remaining ParentIndex values cleanly
        int[] srcRemap = new int[srcCount];
        int nextSrcIdx = 0;
        for (int i = 0; i < srcCount; i++)
        {
            srcRemap[i] = inSubtree[i] ? -1 : nextSrcIdx++;
        }

        var kept = new List<LevelObjectData>(nextSrcIdx);
        for (int i = 0; i < srcCount; i++)
        {
            if (inSubtree[i])
            {
                continue;
            }

            LevelObjectData obj = srcDoc.Objects[i];
            if (obj.ParentIndex >= 0 && obj.ParentIndex < srcCount)
            {
                obj.ParentIndex = srcRemap[obj.ParentIndex];
            }
            else if (obj.ParentIndex >= srcCount)
            {
                obj.ParentIndex = -1;
            }

            kept.Add(obj);
        }

        string rootName = dstDoc.Objects[dstBase].Name.Length > 0
            ? dstDoc.Objects[dstBase].Name.ToString()
            : $"Object_{dstBase}";

        srcDoc.Objects.Clear();
        srcDoc.Objects.AddRange(kept);

        // Preserve collapsed parent states for moved subtree in destination scene and remap surviving source indices
        EnsureSceneCollapseSynced(srcSlot);
        EnsureSceneCollapseSynced(dstSlot);
        if (srcSlot.CollapsedObjectIndices.Count > 0)
        {
            for (int k = 0; k < movedOrder.Count; k++)
            {
                int oldIdx = movedOrder[k];
                if (srcSlot.CollapsedObjectIndices.Contains(oldIdx))
                {
                    dstSlot.CollapsedObjectIndices.Add(oldToDst[oldIdx]);
                }
            }

            HierarchyCollapseSystem.RemapFromTable(srcSlot.CollapsedObjectIndices, srcRemap, _collapseRemapScratch);
        }

        dstSlot.SceneCollapsed = false;
        dstSlot.ObjectsSectionCollapsed = false;
        PruneCollapsedObjects(sourceSceneIndex);
        PruneCollapsedObjects(targetSceneIndex);
        UpdateHierarchyAllExpandedFlag();

        srcDoc.CommitUndo();
        dstDoc.CommitUndo();

        // Remap active selection if it resided in the source scene
        if (_selectedSceneIndex == sourceSceneIndex && _selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)srcCount)
        {
            if (inSubtree[_selectionIndex])
            {
                SetSelection(targetSceneIndex, LevelSelectionKind.Object, oldToDst[_selectionIndex]);
            }
            else if (srcRemap[_selectionIndex] >= 0)
            {
                SetSelection(sourceSceneIndex, LevelSelectionKind.Object, srcRemap[_selectionIndex]);
            }
            else
            {
                SetSelection(targetSceneIndex, LevelSelectionKind.Object, dstBase);
            }
        }

        // Remap locked Inspector target if it resided in the source scene
        if (_inspectorLocked && _lockedSceneIndex == sourceSceneIndex && _lockedSelectionKind == LevelSelectionKind.Object)
        {
            if ((uint)_lockedSelectionIndex < (uint)srcCount)
            {
                if (inSubtree[_lockedSelectionIndex])
                {
                    _lockedSceneIndex = targetSceneIndex;
                    _lockedSelectionIndex = oldToDst[_lockedSelectionIndex];
                }
                else if (srcRemap[_lockedSelectionIndex] >= 0)
                {
                    _lockedSelectionIndex = srcRemap[_lockedSelectionIndex];
                }
                else
                {
                    UnlockInspector();
                }
            }
            else
            {
                UnlockInspector();
            }
        }

        _sceneDirty = true;

        console?.Info($"Moved '{rootName}' ({movedOrder.Count} object(s)) from '{srcDoc.DisplayName}' to '{dstDoc.DisplayName}'.");
        return true;
    }

    public int FindSceneIndexByFilePath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return -1;
        }

        string normalizedTarget;
        try
        {
            normalizedTarget = Path.GetFullPath(fullPath);
        }
        catch
        {
            return -1;
        }

        StringComparison comparison = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        for (int i = 0; i < _scenes.Count; i++)
        {
            string? scenePath = _scenes[i].Doc.FilePath;
            if (string.IsNullOrEmpty(scenePath))
            {
                continue;
            }

            try
            {
                if (string.Equals(Path.GetFullPath(scenePath), normalizedTarget, comparison))
                {
                    return i;
                }
            }
            catch
            {
            }
        }

        return -1;
    }

    public bool ReloadSceneAt(int sceneIndex, out string error)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            error = $"Scene index {sceneIndex} is out of range.";
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        if (string.IsNullOrWhiteSpace(slot.Doc.FilePath))
        {
            error = $"Scene '{slot.Doc.DisplayName}' has not been saved to disk yet.";
            return false;
        }

        if (!slot.Doc.TryLoadFromFile(slot.Doc.FilePath, out error))
        {
            return false;
        }

        slot.CollapsedObjectIndices.Clear();
        slot.SceneCollapsed = false;
        slot.ObjectsSectionCollapsed = false;
        slot.CollidersSectionCollapsed = false;
        slot.MarkersSectionCollapsed = false;
        slot.LastObservedDocLoadRevision = slot.Doc.LoadRevision;
        _visibleHierarchyRows.Clear();
        UpdateHierarchyAllExpandedFlag();

        if (_selectedSceneIndex == sceneIndex)
        {
            _gizmoDrag = default;
            ValidateSelection();
        }

        if (_inspectorLocked && _lockedSceneIndex == sceneIndex)
        {
            UnlockInspector();
        }

        _sceneDirty = true;
        InvalidateLookResolutionCache();
        return true;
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
            _isPanning2D = false;
            HideAllOwnedSceneVisuals(ref world);
        }
        else if (changed)
        {
            _sceneDirty = true;
        }
    }

    internal bool IsSceneDirty => _sceneDirty;

    public void MarkSceneDirty()
    {
        _sceneDirty = true;
        _postFxShaderNeedsEnsure = true;
    }

    public void Select(LevelSelectionKind kind, int index)
    {
        Select(_activeSceneIndex, kind, index);
    }

    public void Select(int sceneIndex, LevelSelectionKind kind, int index)
    {
        SetSelection(sceneIndex, kind, index);
        ValidateSelection();
    }

    private void SetSelection(int sceneIndex, LevelSelectionKind kind, int index)
    {
        _selectedSceneIndex = (uint)sceneIndex < (uint)_scenes.Count ? sceneIndex : _activeSceneIndex;
        _selectionKind = kind;
        _selectionIndex = index;
        _gizmoDrag = default;
    }

    public void GetActiveLightingAndPostFx(out SceneLighting lighting, out PostFxSettings postFx)
    {
        GetActiveLightingAndPostFx(gpu: null, out lighting, out postFx);
    }

    public void GetActiveLightingAndPostFx(GpuContext* gpu, out SceneLighting lighting, out PostFxSettings postFx)
    {
        LookDataSystem.ApplyTo(in _activeLookPreset, gpu, out _, out postFx);
        lighting = _levelLighting;
    }

    public void EnsureSynced(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets, string projectRoot)
    {
        _stageAssets = stageAssets;
        if (!string.IsNullOrWhiteSpace(projectRoot) &&
            !string.Equals(_projectRoot, projectRoot, StringComparison.Ordinal))
        {
            _projectRoot = projectRoot;
            InvalidateLookResolutionCache();
            _postFxShaderNeedsEnsure = true;
        }

        if (_sceneDirty)
        {
            RebuildScene(ref world, ref alloc, stageAssets, projectRoot);
        }
        else if (_lookDirty)
        {
            EnsureActiveLookPostFxShaderCompiled(ref world, stageAssets, projectRoot);
            RefreshPointLightsLive(in world);
            _lookDirty = false;
        }
        else if (_postFxShaderNeedsEnsure)
        {
            EnsureActiveLookPostFxShaderCompiled(ref world, stageAssets, projectRoot);
        }

        UpdateEditorCameraData(ref world);
    }

    private void EnsureActiveLookPostFxShaderCompiled(ref EngineWorld world, PreviewStageAssets? stageAssets, string projectRoot)
    {
        _postFxShaderNeedsEnsure = false;
        if (stageAssets == null || _activeLookPreset.CustomPostFxShaderName.Length <= 0)
        {
            return;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        string shaderKey = _activeLookPreset.CustomPostFxShaderName.ToString();
        stageAssets.TryEnsureProjectPostFxShaderLoaded(effectiveRoot, shaderKey, ref world, _lastConsoleLog, out _);
    }

    public void InvalidateLookResolutionCache()
    {
        _cachedLookAssetsRef = null;
        _cachedLookRev = int.MinValue;
        _cachedLookCount = -1;
        _cachedLookRoot = string.Empty;
        _cachedLookRawPath = string.Empty;
        _fallbackLookOptSrc = null;
        _fallbackLookOptRev = int.MinValue;
        _fallbackLookOptCount = -1;
        _fallbackLookPickerOptions = Array.Empty<AssetPickerOption>();
        InvalidateVfxResolutionCache();
        InvalidateTilemapResolutionCache();
        InvalidateRigSecondaryCache();
    }

    public void InvalidateRigSecondaryCache()
    {
        _cachedRigTablePtr = 0;
        _cachedRigSecondaryHandle = Rig2DAssetHandle.Invalid;
        _cachedRigName = default;
        _cachedRigClipsPtr = 0;
        _cachedRigSkinsPtr = 0;
        _cachedRigClipCount = -1;
        _cachedRigSkinCount = -1;
        _cachedRigSecondaryOptions.Clear();
    }

    public void InvalidateVfxResolutionCache()
    {
        _cachedVfxAssetsRef = null;
        _cachedVfxRev = int.MinValue;
        _cachedVfxCount = -1;
        _cachedVfxRoot = string.Empty;
        _cachedVfxResolutions.Clear();
    }

    public void InvalidateTilemapResolutionCache()
    {
        _cachedTilemapAssetsRef = null;
        _cachedTilemapRev = int.MinValue;
        _cachedTilemapCount = -1;
        _cachedTilemapRoot = string.Empty;
        _cachedTilemapResolutions.Clear();
    }

    public static bool KindUsesAssetName(LevelObjectKind kind)
    {
        return kind is not (LevelObjectKind.Empty or LevelObjectKind.PointLight or LevelObjectKind.Camera);
    }

    public static bool KindUsesSecondaryAssetName(LevelObjectKind kind)
    {
        return kind == LevelObjectKind.Rig2D;
    }

    public bool SetObjectAssetName(int sceneIndex, int objectIndex, string? newAssetName, bool isStandaloneSprite = false)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelDocument doc = _scenes[sceneIndex].Doc;
        if ((uint)objectIndex >= (uint)doc.Objects.Count)
        {
            return false;
        }

        LevelObjectData obj = doc.Objects[objectIndex];
        string normalized = NormalizeObjectAssetValue(obj.Kind, newAssetName);
        if (string.Equals(obj.AssetName.ToString(), normalized, StringComparison.Ordinal))
        {
            return false;
        }

        obj.AssetName = FixedString256.From(normalized);
        if (obj.Kind == LevelObjectKind.Sprite &&
            isStandaloneSprite &&
            obj.SpriteDrawMode != SpriteDrawMode.Simple)
        {
            obj.SpriteDrawMode = SpriteDrawMode.Simple;
        }

        doc.Objects[objectIndex] = obj;
        doc.CommitUndo();
        _sceneDirty = true;
        InvalidateVfxResolutionCache();
        InvalidateTilemapResolutionCache();
        return true;
    }

    public bool SetObjectSecondaryAssetName(int sceneIndex, int objectIndex, string? newSecondaryAssetName)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelDocument doc = _scenes[sceneIndex].Doc;
        if ((uint)objectIndex >= (uint)doc.Objects.Count)
        {
            return false;
        }

        LevelObjectData obj = doc.Objects[objectIndex];
        string normalized = string.IsNullOrWhiteSpace(newSecondaryAssetName) ? string.Empty : newSecondaryAssetName.Trim();
        if (string.Equals(obj.SecondaryAssetName.ToString(), normalized, StringComparison.Ordinal))
        {
            return false;
        }

        obj.SecondaryAssetName = FixedString256.From(normalized);
        doc.Objects[objectIndex] = obj;
        doc.CommitUndo();
        _sceneDirty = true;
        return true;
    }

    private static string NormalizeObjectAssetValue(LevelObjectKind kind, string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return string.Empty;
        }

        if (kind == LevelObjectKind.Tilemap ||
            (kind == LevelObjectKind.ParticleEmitter && rawValue.Trim().EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase)))
        {
            return NormalizeLookRelativePath(rawValue);
        }

        return rawValue.Trim();
    }

    internal static bool TryResolveVfxLexicalPath(string projectRoot, string? rawPath, out string fullPath, bool allowAbsolute = true)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0 ||
            !trimmed.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return TryResolveProjectContainedLexicalPath(projectRoot, trimmed, out fullPath, allowAbsolute);
    }

    internal static bool TryResolveVfxFilePath(string projectRoot, string? rawPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "VFX preset path cannot be empty.";
            return false;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            error = $"Invalid VFX preset path '{rawPath}': contains null character.";
            return false;
        }

        if (!trimmed.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Expected a .vfx.json preset file: '{trimmed}'.";
            return false;
        }

        if (!TryResolveVfxLexicalPath(projectRoot, trimmed, out string resolved))
        {
            error = $"Invalid or out-of-project VFX preset path: '{trimmed}'.";
            return false;
        }

        if (!File.Exists(resolved))
        {
            error = $"VFX preset file not found: '{resolved}'.";
            return false;
        }

        fullPath = resolved;
        return true;
    }

    public VfxPresetResolution ResolveVfxPreset(
        string? rawVfxPresetPath,
        IReadOnlyList<ProjectAssetItem>? vfxAssets,
        int assetsRevision,
        string? projectRootOverride = null)
    {
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRootOverride) ? projectRootOverride : _projectRoot;
        string raw = rawVfxPresetPath ?? string.Empty;
        int listCount = vfxAssets?.Count ?? -1;

        bool sameEpoch = _cachedVfxRev == assetsRevision &&
            _cachedVfxCount == listCount &&
            ReferenceEquals(_cachedVfxAssetsRef, vfxAssets) &&
            string.Equals(_cachedVfxRoot, effectiveRoot, StringComparison.Ordinal);

        if (sameEpoch && _cachedVfxResolutions.TryGetValue(raw, out VfxPresetResolution cached))
        {
            return cached;
        }

        if (!sameEpoch || _cachedVfxResolutions.Count >= 64)
        {
            _cachedVfxResolutions.Clear();
            _cachedVfxAssetsRef = vfxAssets;
            _cachedVfxRev = assetsRevision;
            _cachedVfxCount = listCount;
            _cachedVfxRoot = effectiveRoot;
        }

        VfxPresetResolution resolved = ComputeVfxPresetResolution(raw, vfxAssets, effectiveRoot);
        _cachedVfxResolutions[raw] = resolved;
        return resolved;
    }

    public TilemapAssetResolution ResolveTilemapAsset(
        string? rawTilemapPath,
        IReadOnlyList<ProjectAssetItem>? tilemapAssets,
        int assetsRevision,
        string? projectRootOverride = null)
    {
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRootOverride) ? projectRootOverride : _projectRoot;
        string raw = rawTilemapPath ?? string.Empty;
        int listCount = tilemapAssets?.Count ?? -1;

        bool sameEpoch = _cachedTilemapRev == assetsRevision &&
            _cachedTilemapCount == listCount &&
            ReferenceEquals(_cachedTilemapAssetsRef, tilemapAssets) &&
            string.Equals(_cachedTilemapRoot, effectiveRoot, StringComparison.Ordinal);

        if (sameEpoch && _cachedTilemapResolutions.TryGetValue(raw, out TilemapAssetResolution cached))
        {
            return cached;
        }

        if (!sameEpoch || _cachedTilemapResolutions.Count >= 64)
        {
            _cachedTilemapResolutions.Clear();
            _cachedTilemapAssetsRef = tilemapAssets;
            _cachedTilemapRev = assetsRevision;
            _cachedTilemapCount = listCount;
            _cachedTilemapRoot = effectiveRoot;
        }

        TilemapAssetResolution resolved = ComputeTilemapAssetResolution(raw, tilemapAssets, effectiveRoot);
        _cachedTilemapResolutions[raw] = resolved;
        return resolved;
    }

    /// <summary>
    /// Event-driven, generational-handle-cached list of available animation clips and skins on the
    /// loaded <see cref="Rig2DAssetData"/> matching <paramref name="rigAssetKey"/> (zero per-frame allocations).
    /// Clips are listed first, matching <see cref="LevelDataSystem.InstantiateVisuals"/> clip-before-skin priority.
    /// </summary>
    public IReadOnlyList<AssetPickerOption> GetRig2DSecondaryOptions(
        in EngineWorld world,
        string? rigAssetKey,
        out bool rigLoaded)
    {
        rigLoaded = false;
        if (string.IsNullOrWhiteSpace(rigAssetKey) || world.Rigs.Assets == null || world.Rigs.MaxAssets <= 0)
        {
            return Array.Empty<AssetPickerOption>();
        }

        Rig2DAssetHandle handle = Rig2DSystem.FindAsset(in world.Rigs, StringId.Hash(rigAssetKey.Trim()));
        Rig2DAssetData* asset = Rig2DSystem.TryGetAsset(in world.Rigs, handle);
        if (asset == null)
        {
            return Array.Empty<AssetPickerOption>();
        }

        rigLoaded = true;
        nint tablePtr = (nint)world.Rigs.Assets;
        StringId assetName = asset->Name;
        nint clipsPtr = (nint)asset->Clips;
        nint skinsPtr = (nint)asset->Skins;
        int clipCount = asset->Clips != null && asset->ClipCount > 0 ? asset->ClipCount : 0;
        int skinCount = asset->Skins != null && asset->SkinCount > 0 ? asset->SkinCount : 0;

        if (tablePtr == _cachedRigTablePtr &&
            handle == _cachedRigSecondaryHandle &&
            assetName == _cachedRigName &&
            clipsPtr == _cachedRigClipsPtr &&
            skinsPtr == _cachedRigSkinsPtr &&
            clipCount == _cachedRigClipCount &&
            skinCount == _cachedRigSkinCount)
        {
            return _cachedRigSecondaryOptions;
        }

        _cachedRigSecondaryOptions.Clear();
        _cachedRigTablePtr = tablePtr;
        _cachedRigSecondaryHandle = handle;
        _cachedRigName = assetName;
        _cachedRigClipsPtr = clipsPtr;
        _cachedRigSkinsPtr = skinsPtr;
        _cachedRigClipCount = clipCount;
        _cachedRigSkinCount = skinCount;

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < clipCount; i++)
        {
            ref readonly Rig2DAnimClipData clip = ref asset->Clips[i];
            if (clip.NameText.Length <= 0)
            {
                continue;
            }

            string name = clip.NameText.ToString();
            if (seenNames.Add(name))
            {
                _cachedRigSecondaryOptions.Add(new AssetPickerOption(
                    value: name,
                    displayLabel: name,
                    icon: EditorIcons.Play,
                    badge: "Clip",
                    tooltip: $"Animation clip '{name}' ({clip.Duration:F2}s)"));
            }
        }

        int clipOptionCount = _cachedRigSecondaryOptions.Count;
        if (clipOptionCount > 1)
        {
            _cachedRigSecondaryOptions.Sort(0, clipOptionCount, Comparer<AssetPickerOption>.Create(ComparePickerOptions));
        }

        for (int i = 0; i < skinCount; i++)
        {
            ref readonly Rig2DSkinData skin = ref asset->Skins[i];
            if (skin.NameText.Length <= 0)
            {
                continue;
            }

            string name = skin.NameText.ToString();
            if (seenNames.Add(name))
            {
                _cachedRigSecondaryOptions.Add(new AssetPickerOption(
                    value: name,
                    displayLabel: name,
                    icon: EditorIcons.Palette,
                    badge: "Skin",
                    tooltip: $"Rig skin '{name}'"));
            }
        }

        int skinOptionCount = _cachedRigSecondaryOptions.Count - clipOptionCount;
        if (skinOptionCount > 1)
        {
            _cachedRigSecondaryOptions.Sort(clipOptionCount, skinOptionCount, Comparer<AssetPickerOption>.Create(ComparePickerOptions));
        }

        return _cachedRigSecondaryOptions;
    }

    private static int ComparePickerOptions(AssetPickerOption a, AssetPickerOption b)
    {
        int cmp = string.Compare(a.Value, b.Value, StringComparison.OrdinalIgnoreCase);
        return cmp != 0 ? cmp : string.Compare(a.Value, b.Value, StringComparison.Ordinal);
    }

    public static string NormalizeLookRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized.Substring(2);
        }

        return normalized;
    }

    internal static bool TryResolveLookLexicalPath(string projectRoot, string? rawPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0 ||
            !trimmed.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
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
                    return false;
                }

                fullPath = Path.GetFullPath(osPath);
                return true;
            }

            if (string.IsNullOrWhiteSpace(projectRoot) || projectRoot.IndexOf('\0') >= 0)
            {
                return false;
            }

            string fullRoot = Path.GetFullPath(projectRoot);
            string fullRootWithSep = (fullRoot.EndsWith(Path.DirectorySeparatorChar) || fullRoot.EndsWith(Path.AltDirectorySeparatorChar))
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            string combined = Path.GetFullPath(Path.Combine(fullRoot, osPath));
            if (!combined.StartsWith(fullRootWithSep, s_pathComparison))
            {
                return false;
            }

            fullPath = combined;
            return true;
        }
        catch
        {
            fullPath = string.Empty;
            return false;
        }
    }

    internal static bool TryResolveLookFilePath(string projectRoot, string? rawPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Look preset path cannot be empty.";
            return false;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            error = $"Invalid Look preset path '{rawPath}': contains null character.";
            return false;
        }

        if (!trimmed.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Expected a .look.json preset file: '{trimmed}'.";
            return false;
        }

        if (!TryResolveLookLexicalPath(projectRoot, trimmed, out string resolved))
        {
            error = $"Invalid or out-of-project Look preset path: '{trimmed}'.";
            return false;
        }

        if (!File.Exists(resolved))
        {
            error = $"Look preset file not found: '{resolved}'.";
            return false;
        }

        fullPath = resolved;
        return true;
    }

    public LookPresetResolution ResolveLookPreset(
        string? rawLookPresetPath,
        IReadOnlyList<ProjectAssetItem>? lookAssets,
        int lookAssetsRevision,
        string? projectRootOverride = null)
    {
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRootOverride) ? projectRootOverride : _projectRoot;
        string raw = rawLookPresetPath ?? string.Empty;
        int listCount = lookAssets?.Count ?? -1;

        if (_cachedLookRev == lookAssetsRevision &&
            _cachedLookCount == listCount &&
            ReferenceEquals(_cachedLookAssetsRef, lookAssets) &&
            string.Equals(_cachedLookRoot, effectiveRoot, StringComparison.Ordinal) &&
            string.Equals(_cachedLookRawPath, raw, StringComparison.Ordinal))
        {
            return _cachedLookResolution;
        }

        LookPresetResolution resolved = ComputeLookPresetResolution(raw, lookAssets, effectiveRoot);
        _cachedLookAssetsRef = lookAssets;
        _cachedLookRev = lookAssetsRevision;
        _cachedLookCount = listCount;
        _cachedLookRoot = effectiveRoot;
        _cachedLookRawPath = raw;
        _cachedLookResolution = resolved;
        return resolved;
    }

    public bool SetSceneLookPreset(int sceneIndex, string? newLookPresetPath, EditorConsoleLog? log = null)
    {
        EngineWorld emptyWorld = default;
        return SetSceneLookPreset(sceneIndex, newLookPresetPath, ref emptyWorld, log);
    }

    public bool SetSceneLookPreset(int sceneIndex, string? newLookPresetPath, ref EngineWorld world, EditorConsoleLog? log = null)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelDocument doc = _scenes[sceneIndex].Doc;
        string normalized = NormalizeLookRelativePath(newLookPresetPath);
        if (string.Equals(doc.LookPresetPath, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        doc.LookPresetPath = normalized;
        doc.CommitUndo();
        InvalidateLookResolutionCache();

        if (sceneIndex == _activeSceneIndex)
        {
            if (!RefreshActiveSceneLook(_projectRoot, in world, out string loadErr, keepExistingOnParseError: false) &&
                !string.IsNullOrEmpty(loadErr))
            {
                log?.Error($"Failed to load Look preset '{normalized}': {loadErr}");
            }
        }

        return true;
    }

    public bool DoesPathMatchActiveSceneLook(string? fullPath, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || (uint)_activeSceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        string activeLook = _scenes[_activeSceneIndex].Doc.LookPresetPath;
        if (string.IsNullOrWhiteSpace(activeLook))
        {
            return false;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        if (!TryResolveLookLexicalPath(effectiveRoot, fullPath, out string normalizedTarget) ||
            !TryResolveLookLexicalPath(effectiveRoot, activeLook, out string activeResolved))
        {
            return false;
        }

        return string.Equals(activeResolved, normalizedTarget, s_pathComparison);
    }

    public bool RefreshActiveSceneLookIfMissing(string projectRoot, in EngineWorld world)
    {
        InvalidateLookResolutionCache();
        if ((uint)_activeSceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        string activeLook = _scenes[_activeSceneIndex].Doc.LookPresetPath;
        if (string.IsNullOrWhiteSpace(activeLook))
        {
            return false;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        if (TryResolveLookFilePath(effectiveRoot, activeLook, out _, out _))
        {
            return false;
        }

        RefreshActiveSceneLook(effectiveRoot, in world, out _, keepExistingOnParseError: false);
        return true;
    }

    public bool TryReloadReferencedLook(
        string? changedFullPath,
        string? projectRoot,
        out bool matchedActiveScene,
        out string error)
    {
        EngineWorld emptyWorld = default;
        return TryReloadReferencedLook(changedFullPath, projectRoot, in emptyWorld, out matchedActiveScene, out error);
    }

    public bool TryReloadReferencedLook(
        string? changedFullPath,
        string? projectRoot,
        in EngineWorld world,
        out bool matchedActiveScene,
        out string error)
    {
        matchedActiveScene = false;
        error = string.Empty;
        InvalidateLookResolutionCache();

        if (!DoesPathMatchActiveSceneLook(changedFullPath, projectRoot))
        {
            return false;
        }

        matchedActiveScene = true;
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        return RefreshActiveSceneLook(effectiveRoot, in world, out error, keepExistingOnParseError: true);
    }

    internal static bool IsTilemapFileExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string trimmed = path.Trim();
        return trimmed.EndsWith(".ldtk", StringComparison.OrdinalIgnoreCase) ||
               trimmed.EndsWith(".ldtkl", StringComparison.OrdinalIgnoreCase) ||
               trimmed.EndsWith(".tmj", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryResolveProjectContainedLexicalPath(
        string projectRoot,
        string? rawPath,
        out string fullPath,
        bool allowAbsolute = true)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(projectRoot))
        {
            return false;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.IndexOf('\0') >= 0 || projectRoot.IndexOf('\0') >= 0)
        {
            return false;
        }

        if (!allowAbsolute &&
            (Path.IsPathRooted(trimmed) ||
             trimmed.StartsWith('/') ||
             trimmed.StartsWith('\\') ||
             (trimmed.Length >= 2 && trimmed[1] == ':' && char.IsLetter(trimmed[0]))))
        {
            return false;
        }

        if (!OperatingSystem.IsWindows() &&
            trimmed.Length >= 2 &&
            trimmed[1] == ':' &&
            char.IsLetter(trimmed[0]))
        {
            return false;
        }

        if (trimmed.StartsWith('\\') || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            string osRoot = !OperatingSystem.IsWindows() && projectRoot.IndexOf('\\') >= 0
                ? projectRoot.Replace('\\', '/')
                : projectRoot;
            string fullRoot = Path.GetFullPath(osRoot);
            string fullRootWithSep = (fullRoot.EndsWith(Path.DirectorySeparatorChar) || fullRoot.EndsWith(Path.AltDirectorySeparatorChar))
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;

            string osPath = !OperatingSystem.IsWindows() && trimmed.IndexOf('\\') >= 0
                ? trimmed.Replace('\\', '/')
                : trimmed;

            string resolved;
            if (Path.IsPathRooted(osPath))
            {
                if (!allowAbsolute || !Path.IsPathFullyQualified(osPath))
                {
                    return false;
                }

                resolved = Path.GetFullPath(osPath);
            }
            else
            {
                resolved = Path.GetFullPath(Path.Combine(fullRoot, osPath));
            }

            if (!resolved.StartsWith(fullRootWithSep, s_pathComparison))
            {
                return false;
            }

            fullPath = resolved;
            return true;
        }
        catch
        {
            fullPath = string.Empty;
            return false;
        }
    }

    public bool DoesAnyVisibleSceneReferenceVfx(string? fullPath, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath) ||
            !fullPath.Trim().EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        if (!TryResolveProjectContainedLexicalPath(effectiveRoot, fullPath, out string targetFull))
        {
            return false;
        }

        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            if (!slot.Visible)
            {
                continue;
            }

            List<LevelObjectData> objects = slot.Doc.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                LevelObjectData obj = objects[i];
                if (obj.Kind != LevelObjectKind.ParticleEmitter || obj.AssetName.Length == 0)
                {
                    continue;
                }

                string rawAsset = obj.AssetName.ToString();
                if (!rawAsset.Trim().EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryResolveProjectContainedLexicalPath(effectiveRoot, rawAsset, out string objFull, allowAbsolute: false) &&
                    string.Equals(objFull, targetFull, s_pathComparison))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryRefreshReferencedVfx(string? changedFullPath, string? projectRoot = null)
    {
        InvalidateVfxResolutionCache();
        if (!DoesAnyVisibleSceneReferenceVfx(changedFullPath, projectRoot))
        {
            return false;
        }

        _sceneDirty = true;
        return true;
    }

    public bool DoesAnyVisibleSceneReferenceTilemap(string? fullPath, string? projectRoot = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !IsTilemapFileExtension(fullPath))
        {
            return false;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        if (!TryResolveProjectContainedLexicalPath(effectiveRoot, fullPath, out string targetFull))
        {
            return false;
        }

        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            if (!slot.Visible)
            {
                continue;
            }

            List<LevelObjectData> objects = slot.Doc.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                LevelObjectData obj = objects[i];
                if (obj.Kind != LevelObjectKind.Tilemap || obj.AssetName.Length == 0)
                {
                    continue;
                }

                string rawAsset = obj.AssetName.ToString();
                if (!IsTilemapFileExtension(rawAsset))
                {
                    continue;
                }

                if (TryResolveProjectContainedLexicalPath(effectiveRoot, rawAsset, out string objFull) &&
                    string.Equals(objFull, targetFull, s_pathComparison))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryRefreshReferencedTilemap(string? changedFullPath, string? projectRoot = null)
    {
        InvalidateTilemapResolutionCache();
        if (!DoesAnyVisibleSceneReferenceTilemap(changedFullPath, projectRoot))
        {
            return false;
        }

        _sceneDirty = true;
        return true;
    }

    private static VfxPresetResolution ComputeVfxPresetResolution(
        string raw,
        IReadOnlyList<ProjectAssetItem>? vfxAssets,
        string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new VfxPresetResolution(
                LookPresetResolutionKind.None,
                matchedAssetIndex: -1,
                resolvedFullPath: string.Empty,
                displayLabel: "(None / Default)");
        }

        string trimmed = raw.Trim();
        if (!TryResolveVfxLexicalPath(projectRoot, trimmed, out string normalizedFull, allowAbsolute: false))
        {
            return new VfxPresetResolution(
                LookPresetResolutionKind.MissingOrInvalid,
                matchedAssetIndex: -1,
                resolvedFullPath: string.Empty,
                displayLabel: trimmed);
        }

        string normalizedRel = NormalizeLookRelativePath(trimmed);

        // 1. Fast in-memory lookup against AssetBrowserPanel's cached .vfx.json list (zero disk I/O)
        if (vfxAssets != null)
        {
            for (int i = 0; i < vfxAssets.Count; i++)
            {
                ProjectAssetItem item = vfxAssets[i];
                if (!item.FullPath.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool relMatch = string.Equals(item.RelativePath, normalizedRel, s_pathComparison);
                bool fullMatch = false;
                if (!relMatch)
                {
                    try
                    {
                        fullMatch = string.Equals(Path.GetFullPath(item.FullPath), normalizedFull, s_pathComparison);
                    }
                    catch
                    {
                        fullMatch = false;
                    }
                }

                if (relMatch || fullMatch)
                {
                    return new VfxPresetResolution(
                        LookPresetResolutionKind.ProjectAsset,
                        matchedAssetIndex: i,
                        resolvedFullPath: item.FullPath,
                        displayLabel: item.RelativePath);
                }
            }
        }

        // 2. One-shot fallback for project-contained non-assets/ paths (cached until path or AssetBrowser revision changes)
        try
        {
            if (File.Exists(normalizedFull))
            {
                return new VfxPresetResolution(
                    LookPresetResolutionKind.ExternalResolved,
                    matchedAssetIndex: -1,
                    resolvedFullPath: normalizedFull,
                    displayLabel: trimmed);
            }
        }
        catch
        {
        }

        return new VfxPresetResolution(
            LookPresetResolutionKind.MissingOrInvalid,
            matchedAssetIndex: -1,
            resolvedFullPath: string.Empty,
            displayLabel: trimmed);
    }

    private static TilemapAssetResolution ComputeTilemapAssetResolution(
        string raw,
        IReadOnlyList<ProjectAssetItem>? tilemapAssets,
        string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new TilemapAssetResolution(
                LookPresetResolutionKind.None,
                matchedAssetIndex: -1,
                resolvedFullPath: string.Empty,
                displayLabel: "(None / Default)");
        }

        string trimmed = raw.Trim();
        if (!IsTilemapFileExtension(trimmed) ||
            !TryResolveProjectContainedLexicalPath(projectRoot, trimmed, out string normalizedFull))
        {
            return new TilemapAssetResolution(
                LookPresetResolutionKind.MissingOrInvalid,
                matchedAssetIndex: -1,
                resolvedFullPath: string.Empty,
                displayLabel: trimmed);
        }

        string normalizedRel = NormalizeLookRelativePath(trimmed);

        if (tilemapAssets != null)
        {
            for (int i = 0; i < tilemapAssets.Count; i++)
            {
                ProjectAssetItem item = tilemapAssets[i];
                if (!IsTilemapFileExtension(item.FullPath))
                {
                    continue;
                }

                bool relMatch = string.Equals(item.RelativePath, normalizedRel, s_pathComparison);
                bool fullMatch = false;
                if (!relMatch)
                {
                    try
                    {
                        fullMatch = string.Equals(Path.GetFullPath(item.FullPath), normalizedFull, s_pathComparison);
                    }
                    catch
                    {
                        fullMatch = false;
                    }
                }

                if (relMatch || fullMatch)
                {
                    return new TilemapAssetResolution(
                        LookPresetResolutionKind.ProjectAsset,
                        matchedAssetIndex: i,
                        resolvedFullPath: item.FullPath,
                        displayLabel: item.RelativePath);
                }
            }
        }

        try
        {
            if (File.Exists(normalizedFull))
            {
                return new TilemapAssetResolution(
                    LookPresetResolutionKind.ExternalResolved,
                    matchedAssetIndex: -1,
                    resolvedFullPath: normalizedFull,
                    displayLabel: trimmed);
            }
        }
        catch
        {
        }

        return new TilemapAssetResolution(
            LookPresetResolutionKind.MissingOrInvalid,
            matchedAssetIndex: -1,
            resolvedFullPath: string.Empty,
            displayLabel: trimmed);
    }

    private static LookPresetResolution ComputeLookPresetResolution(
        string raw,
        IReadOnlyList<ProjectAssetItem>? lookAssets,
        string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new LookPresetResolution(
                LookPresetResolutionKind.None,
                matchedAssetIndex: -1,
                resolvedFullPath: string.Empty,
                displayLabel: "(None / Default)");
        }

        string trimmed = raw.Trim();
        if (!TryResolveLookLexicalPath(projectRoot, trimmed, out string normalizedFull))
        {
            return new LookPresetResolution(
                LookPresetResolutionKind.MissingOrInvalid,
                matchedAssetIndex: -1,
                resolvedFullPath: string.Empty,
                displayLabel: trimmed);
        }

        string normalizedRel = NormalizeLookRelativePath(trimmed);

        // 1. Fast in-memory lookup against AssetBrowserPanel's cached .look.json list (zero disk I/O)
        if (lookAssets != null)
        {
            for (int i = 0; i < lookAssets.Count; i++)
            {
                ProjectAssetItem item = lookAssets[i];
                if (!item.FullPath.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool relMatch = string.Equals(item.RelativePath, normalizedRel, s_pathComparison);
                bool fullMatch = false;
                if (!relMatch)
                {
                    try
                    {
                        fullMatch = string.Equals(Path.GetFullPath(item.FullPath), normalizedFull, s_pathComparison);
                    }
                    catch
                    {
                        fullMatch = false;
                    }
                }

                if (relMatch || fullMatch)
                {
                    return new LookPresetResolution(
                        LookPresetResolutionKind.ProjectAsset,
                        matchedAssetIndex: i,
                        resolvedFullPath: item.FullPath,
                        displayLabel: item.RelativePath);
                }
            }
        }

        // 2. One-shot fallback for external/non-canonical paths (cached until path or AssetBrowser revision changes)
        try
        {
            if (File.Exists(normalizedFull))
            {
                return new LookPresetResolution(
                    LookPresetResolutionKind.ExternalResolved,
                    matchedAssetIndex: -1,
                    resolvedFullPath: normalizedFull,
                    displayLabel: trimmed);
            }
        }
        catch
        {
        }

        return new LookPresetResolution(
            LookPresetResolutionKind.MissingOrInvalid,
            matchedAssetIndex: -1,
            resolvedFullPath: string.Empty,
            displayLabel: trimmed);
    }

    private bool LoadActiveSceneLook(string projectRoot, out string error, bool keepExistingOnParseError)
    {
        error = string.Empty;
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        if ((uint)_activeSceneIndex >= (uint)_scenes.Count)
        {
            _activeLookPreset = LookPresetData.Default;
            _baseLookLighting = SceneLighting.Default;
            _levelLighting = _baseLookLighting;
            return true;
        }

        LevelDocument activeDoc = _scenes[_activeSceneIndex].Doc;
        if (string.IsNullOrWhiteSpace(activeDoc.LookPresetPath) ||
            !TryResolveLookFilePath(effectiveRoot, activeDoc.LookPresetPath, out string resolvedLook, out _))
        {
            _activeLookPreset = LookPresetData.Default;
            _baseLookLighting = SceneLighting.Default;
            _levelLighting = _baseLookLighting;
            return true;
        }

        if (LookDataSystem.TryLoadFromFile(resolvedLook, out LookPresetData lookPreset, out string loadErr))
        {
            _activeLookPreset = lookPreset;
            LookDataSystem.ApplyTo(in _activeLookPreset, out _baseLookLighting, out _);
            _levelLighting = _baseLookLighting;
            return true;
        }

        error = loadErr;
        if (!keepExistingOnParseError)
        {
            _activeLookPreset = LookPresetData.Default;
            _baseLookLighting = SceneLighting.Default;
            _levelLighting = _baseLookLighting;
        }

        return false;
    }

    private bool RefreshActiveSceneLook(string projectRoot, in EngineWorld world, out string error, bool keepExistingOnParseError)
    {
        bool ok = LoadActiveSceneLook(projectRoot, out error, keepExistingOnParseError);
        if (ok || !keepExistingOnParseError)
        {
            _postFxShaderNeedsEnsure = true;
            if (world.Entities.Capacity > 0)
            {
                RefreshPointLightsLive(in world);
                _lookDirty = false;
            }
            else
            {
                _lookDirty = true;
            }
        }

        return ok;
    }

    public void RebuildScene(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets, string projectRoot)
    {
        _stageAssets = stageAssets;
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            _projectRoot = projectRoot;
        }

        _gizmoDrag = default;

        // Destroy isolated editor camera scene, any queued unloaded scenes, and all currently loaded scene slots
        if (_editorCameraScene.IsValid)
        {
            EngineWorldSystem.DestroySceneObjects(ref world, _editorCameraScene, ref alloc.Scratch);
        }

        for (int i = 0; i < _pendingDestroyScenes.Count; i++)
        {
            if (_pendingDestroyScenes[i].IsValid)
            {
                EngineWorldSystem.DestroySceneObjects(ref world, _pendingDestroyScenes[i], ref alloc.Scratch);
            }
        }

        _pendingDestroyScenes.Clear();

        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            if (slot.RuntimeSceneId.IsValid)
            {
                EngineWorldSystem.DestroySceneObjects(ref world, slot.RuntimeSceneId, ref alloc.Scratch);
            }

            slot.ObjectEntities.Clear();
            slot.ObjectLocalBounds.Clear();
            slot.ObjectVfxInstances.Clear();
        }

        _editorCamera = CameraSystem.CreatePerspective(
            ref world.Cameras,
            _camPos,
            _camPos + ComputeCameraForward(),
            fovYDeg: 55f,
            nearPlane: 0.1f,
            farPlane: 400f,
            ownerScene: _editorCameraScene,
            depthOrder: 0,
            layerMask: 0x0FFF_FFFFu);

        CameraData* camPtr = CameraSystem.TryGetPtr(in world.Cameras, _editorCamera);
        if (camPtr != null)
        {
            camPtr->ClearColor = new ColorF(0.06f, 0.08f, 0.12f, 1f);
            camPtr->Enabled = (byte)(_isActive ? 1 : 0);
        }

        UpdateEditorCameraData(ref world);

        // Load lighting & Post-FX from Active Scene's LookPresetPath and pre-compile custom Post-FX shader if present
        LoadActiveSceneLook(projectRoot, out _, keepExistingOnParseError: false);
        EnsureActiveLookPostFxShaderCompiled(ref world, stageAssets, projectRoot);

        // Instantiate every visible scene slot under its own isolated RuntimeSceneId
        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            if (!slot.Visible)
            {
                continue;
            }

            InstantiateSceneSlot(ref world, ref alloc, stageAssets, projectRoot, slot, _lastConsoleLog);
        }

        TransformSystem.PropagateHierarchy(ref world.Transforms);
        RefreshPointLightsLive(in world);

        if (!_isActive)
        {
            HideAllOwnedSceneVisuals(ref world);
        }

        _sceneDirty = false;
        _lookDirty = false;
        InvalidateLookResolutionCache();
        ValidateSelection();
    }

    private static void InstantiateSceneSlot(
        ref EngineWorld world,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        string projectRoot,
        LevelSceneSlot slot,
        EditorConsoleLog? console)
    {
        LevelDocument doc = slot.Doc;
        SceneId runtimeScene = slot.RuntimeSceneId;

        // Pre-load referenced external project assets & custom particle shaders before instantiation
        for (int i = 0; i < doc.Objects.Count; i++)
        {
            LevelObjectData obj = doc.Objects[i];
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
                stageAssets.TryEnsureProjectSpriteLoaded(projectRoot, assetKey, ref world, ref alloc);
            }
            else if (obj.Kind == LevelObjectKind.Rig2D)
            {
                stageAssets.TryEnsureProjectRig2DLoaded(projectRoot, assetKey, ref world, ref alloc);
            }
            else if (obj.Kind == LevelObjectKind.Text)
            {
                stageAssets.TryEnsureProjectFontLoaded(projectRoot, assetKey, ref world, ref alloc);
            }
            else if (obj.Kind == LevelObjectKind.ParticleEmitter)
            {
                if (assetKey.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                {
                    string? vfxFile = PreviewStageAssets.ResolveAssetFilePath(projectRoot, assetKey);
                    if (vfxFile != null && VfxDataSystem.TryLoadCompoundFromFile(vfxFile, out VfxCompoundData compound, out _))
                    {
                        for (int layerIdx = 0; layerIdx < compound.LayerCount; layerIdx++)
                        {
                            VfxLayerData layer = compound.GetLayer(layerIdx);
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
            }
        }

        ArenaMarker mark = alloc.Scratch.SaveMarker();
        try
        {
            LevelAssetData asset = doc.MaterializeIntoArena(ref alloc.Scratch);
            EntityId* spawned = doc.Objects.Count > 0 ? alloc.Scratch.Alloc<EntityId>(doc.Objects.Count, 16) : null;
            SceneLighting scratchLighting = SceneLighting.Default;

            LevelDataSystem.InstantiateVisuals(
                ref world,
                in asset,
                runtimeScene,
                ref scratchLighting,
                ref alloc.Scratch,
                spawned,
                doc.Objects.Count,
                baseDir: projectRoot,
                gpu: stageAssets.AttachedGpu);

            for (int i = 0; i < doc.Objects.Count; i++)
            {
                EntityId ent = spawned != null ? spawned[i] : EntityId.Invalid;
                slot.ObjectEntities.Add(ent);
                slot.ObjectLocalBounds.Add(default);

                if (!ent.IsValid)
                {
                    continue;
                }

                LevelObjectData obj = doc.Objects[i];
                byte effectiveVisible = IsObjectEffectivelyVisible(doc.Objects, i) ? (byte)1 : (byte)0;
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
                            runtimeScene,
                            obj.Color,
                            obj.LayerMask != 0u ? obj.LayerMask : 1u);
                        if (fallback.IsValid)
                        {
                            TransformSystem.SetParent(ref world.Transforms, fallback, ent);
                            for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
                            {
                                world.RenderComponents.MeshRenderers[m].Visible = effectiveVisible;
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
                            runtimeScene,
                            obj.Color,
                            obj.LayerMask != 0u ? obj.LayerMask : 1u);
                        if (fallback.IsValid)
                        {
                            TransformSystem.SetParent(ref world.Transforms, fallback, ent);
                            for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
                            {
                                world.RenderComponents.MeshRenderers[m].Visible = effectiveVisible;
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
                        runtimeScene,
                        obj.Color,
                        1u);
                    if (bulb.IsValid)
                    {
                        TransformSystem.SetParent(ref world.Transforms, bulb, ent);
                        for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
                        {
                            world.RenderComponents.MeshRenderers[m].Visible = effectiveVisible;
                            world.RenderComponents.MeshRenderers[m].CastShadow = 0;
                        }
                    }
                }
                else if (obj.Kind == LevelObjectKind.Text)
                {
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
                    for (int spIdx = 0; spIdx < world.RenderComponents.SpriteCount; spIdx++)
                    {
                        ref SpriteData sp = ref world.RenderComponents.Sprites[spIdx];
                        if (sp.Entity == ent && !sp.Texture.IsValid)
                        {
                            sp.Texture = stageAssets.WhiteTexture;
                        }
                    }
                }
                else if (obj.Kind == LevelObjectKind.ParticleEmitter &&
                         obj.AssetName.Length > 0 &&
                         !string.IsNullOrEmpty(projectRoot))
                {
                    string vfxKey = obj.AssetName.ToString();
                    if (vfxKey.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                    {
                        string? vfxFullPath = PreviewStageAssets.ResolveAssetFilePath(projectRoot, vfxKey);
                        if (!string.IsNullOrEmpty(vfxFullPath) &&
                            VfxDataSystem.TryLoadCompoundFromFile(vfxFullPath, out VfxCompoundData compound, out _))
                        {
                            // Re-spawn via SpawnCompound so slot.ObjectVfxInstances tracks exact layer-order handles
                            // regardless of ParticleTable slot reuse.
                            if (world.Particles.Emitters != null)
                            {
                                for (int e = 0; e < world.Particles.EmitterCapacity; e++)
                                {
                                    if (world.Particles.EmitterAlive[e] != 0 &&
                                        world.Particles.Emitters[e].OwnerScene == runtimeScene &&
                                        world.Particles.Emitters[e].FollowEntity == ent)
                                    {
                                        ParticleSystem.DestroyEmitter(ref world.Particles, world.Particles.Emitters[e].Handle);
                                    }
                                }
                            }

                            Vec3 worldPos = TransformSystem.GetWorldPosition(in world.Transforms, ent);
                            VfxCompoundInstance compoundInst = VfxDataSystem.SpawnCompound(
                                ref world,
                                in compound,
                                worldPos,
                                runtimeScene,
                                followEntity: ent,
                                gpu: stageAssets.AttachedGpu,
                                overrideLayerMask: obj.LayerMask,
                                forceDisabled: effectiveVisible == 0);

                            var bursts = new int[compoundInst.Count];
                            int count = Math.Min(compoundInst.Count, compound.LayerCount);
                            for (int l = 0; l < count; l++)
                            {
                                VfxLayerData layer = compound.GetLayer(l);
                                bursts[l] = (effectiveVisible != 0 && layer.Enabled != 0 && layer.Preset.Enabled != 0)
                                    ? layer.Preset.InitialBurst
                                    : 0;
                            }

                            slot.ObjectVfxInstances[i] = (compoundInst, bursts);
                        }
                    }
                }
                else if (obj.Kind == LevelObjectKind.Tilemap)
                {
                    SpawnTilemapPreviewChildren(
                        ref world,
                        ref alloc,
                        stageAssets,
                        projectRoot,
                        runtimeScene,
                        ent,
                        in obj,
                        effectiveVisible,
                        out bool hasBounds,
                        out Vec3 localMin,
                        out Vec3 localMax);
                    slot.ObjectLocalBounds[i] = (hasBounds, localMin, localMax);
                }
            }

            TransformSystem.PropagateHierarchy(ref world.Transforms);

            // Keep placed LevelObjectKind.Camera instances disabled so _editorCamera owns viewport rendering
            for (int c = 0; c < world.Cameras.Capacity; c++)
            {
                if (world.Cameras.Alive[c] == 0)
                {
                    continue;
                }

                ref CameraData cd = ref world.Cameras.Slots[c];
                if (cd.OwnerScene == runtimeScene)
                {
                    cd.Enabled = 0;
                }
            }

            // Ensure particle emitters without an explicit texture still get the soft radial glow texture
            for (int e = 0; e < world.Particles.EmitterCapacity; e++)
            {
                if (world.Particles.EmitterAlive[e] != 0 &&
                    world.Particles.Emitters[e].OwnerScene == runtimeScene &&
                    !world.Particles.Emitters[e].Texture.IsValid)
                {
                    world.Particles.Emitters[e].Texture = stageAssets.RadialGlowTexture;
                }
            }
        }
        finally
        {
            alloc.Scratch.Rollback(mark);
        }
    }

    public void SyncSelectedObjectTransformLive(ref EngineWorld world, int objectIndex)
    {
        SyncObjectTransformLive(ref world, SelectedScene, objectIndex);
    }

    private void SyncObjectTransformLive(ref EngineWorld world, LevelSceneSlot slot, int objectIndex)
    {
        if ((uint)objectIndex >= (uint)slot.Doc.Objects.Count || (uint)objectIndex >= (uint)slot.ObjectEntities.Count)
        {
            return;
        }

        EntityId ent = slot.ObjectEntities[objectIndex];
        if (!ent.IsValid)
        {
            return;
        }

        LevelObjectData obj = slot.Doc.Objects[objectIndex];
        TransformSystem.SetLocalPosition(ref world.Transforms, ent, obj.Position);
        TransformSystem.SetLocalRotation(ref world.Transforms, ent, LevelDataSystem.EulerDegToQuat(obj.RotationEulerDeg));
        TransformSystem.SetLocalScale(ref world.Transforms, ent, obj.Scale);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        RefreshPointLightsLive(in world);
    }

    public void HandleViewportInputAndOverlay(ref EngineWorld world, Vector2 vpMin, Vector2 vpSize, bool viewportHovered, float dt)
    {
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _editorCamera);
        if (cam == null)
        {
            return;
        }

        // Snapshot the camera state that actually rendered ViewportTextureId this frame so
        // overlays, gizmos, and screen-to-world picking stay 100% locked to the displayed image
        // even on the exact frame a 2D <-> 3D toggle or pan/zoom input occurs.
        CameraData renderedCam = *cam;
        bool renderedIs2D = renderedCam.Projection == CameraProjection.Orthographic;
        Vec2 rendered2DCenter = new Vec2(renderedCam.Position.X, renderedCam.Position.Y);
        float renderedOrthoHeight = (float.IsFinite(renderedCam.OrthoHeight) && renderedCam.OrthoHeight > 1e-4f)
            ? renderedCam.OrthoHeight
            : _cam2DOrthoHeight;

        // Attach Drag-and-Drop target directly to the Level Viewport Image submitted immediately prior
        HandleViewportAssetDragDrop(
            ref world,
            in renderedCam,
            vpMin,
            vpSize,
            renderedIs2D,
            out bool hasDragPreviewPos,
            out Vec3 dragPreviewWorldPos);

        if (_pendingFocusFromHierarchy)
        {
            _pendingFocusFromHierarchy = false;
            if ((uint)_pendingFocusScene < (uint)_scenes.Count && _pendingFocusKind != LevelSelectionKind.None)
            {
                SetSelection(_pendingFocusScene, _pendingFocusKind, _pendingFocusIndex);
                FocusSelected(in world);
            }
        }

        // Unity 7 floating translucent viewport overlays (submitted before mouse picking/drag so
        // overlay hit rects block accidental 3D picking or camera orbit on the exact same frame).
        string toolHint = _activeTool switch
        {
            LevelViewportTool.OrbitView => "View (Q)",
            LevelViewportTool.Rotate => "Rotate (E)",
            LevelViewportTool.Scale => "Scale (R)",
            _ => "Move (W)",
        };
        string spaceHint = _coordinateSpace == GizmoCoordinateSpace.Local ? "Local" : "World";
        string snapHint = Gizmos.SnapEnabled ? $" · Snap {Gizmos.SnapTranslate:0.##}" : string.Empty;
        bool hasNonDefaultVfxPlayback = _vfxPreviewPaused || MathF.Abs(_vfxPreviewTimeScale - 1.0f) > 1e-3f;
        string vfxHint = _vfxPreviewPaused
            ? " · VFX Paused"
            : (MathF.Abs(_vfxPreviewTimeScale - 1.0f) > 1e-3f ? $" · VFX {_vfxPreviewTimeScale:0.##}x" : string.Empty);
        string statsHint = renderedIs2D
            ? $"{toolHint} · {spaceHint} · 2D Ortho (H={renderedOrthoHeight:F1}){snapHint}{vfxHint}"
            : $"{toolHint} · {spaceHint} · RMB+WASD Fly · Alt+LMB Orbit{snapHint}{vfxHint}";

        LevelOverlayState ovState = new()
        {
            Tool = _activeTool,
            CoordinateSpace = _coordinateSpace,
            Is2DMode = Is2DMode,
            ShowGrid = Gizmos.ShowGrid,
            ShowWireframes = Gizmos.ShowWireframes,
            SnapEnabled = Gizmos.SnapEnabled,
            SnapTranslate = Gizmos.SnapTranslate,
            SnapRotateDeg = Gizmos.SnapRotateDeg,
            SnapScale = Gizmos.SnapScale,
            StatsText = statsHint,
            StatsAccentDot = (Gizmos.SnapEnabled || hasNonDefaultVfxPlayback) ? EditorTheme.Warning : EditorTheme.AccentBright,
            ViewMatrix = renderedCam.ViewMatrix,
        };

        LevelOverlayResult ovResult = EditorViewportOverlays.DrawLevelOverlays(
            vpMin,
            vpSize,
            ref EditorPreferencesSystem.Current.Overlays,
            ref ovState);

        if (ovResult.ToolChanged)
        {
            SetActiveTool(ovState.Tool);
        }

        if (ovResult.CoordinateSpaceChanged)
        {
            _coordinateSpace = ovState.CoordinateSpace;
        }

        if (ovResult.Mode2DChanged)
        {
            SetViewportMode(ovState.Is2DMode ? LevelViewportMode.View2D : LevelViewportMode.View3D);
        }

        if (ovResult.GridChanged)
        {
            Gizmos.ShowGrid = ovState.ShowGrid;
        }

        if (ovResult.WireframesChanged)
        {
            Gizmos.ShowWireframes = ovState.ShowWireframes;
        }

        if (ovResult.SnapChanged)
        {
            Gizmos.SnapEnabled = ovState.SnapEnabled;
            Gizmos.SnapTranslate = ovState.SnapTranslate;
            Gizmos.SnapRotateDeg = ovState.SnapRotateDeg;
            Gizmos.SnapScale = ovState.SnapScale;
        }

        if (ovResult.FocusSelectedClicked)
        {
            FocusSelected(in world);
        }

        if (ovResult.ResetCameraClicked)
        {
            ResetEditorCamera();
        }

        if (ovResult.ImportTilemapClicked)
        {
            _openImportModal = true;
        }

        if (ovResult.OrientationSnap != CameraOrientationSnap.None)
        {
            ApplyCameraOrientationSnap(ovResult.OrientationSnap);
        }

        if (ovResult.PreferencesChanged && EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
        }

        bool effectiveViewportHovered = viewportHovered &&
            !EditorViewportOverlays.IsOverlayHovered &&
            !EditorViewportOverlays.IsAnyOverlayActive;

        ImGuiIOPtr io = ImGui.GetIO();
        bool rmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Right);
        bool mmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Middle);
        bool altDown = io.KeyAlt;
        bool is2D = Is2DMode;

        // Hotkeys (when not flying/panning with RMB, not holding modifiers, not typing, and no popup/overlay active)
        bool anyPopupOrOverlay = ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel) ||
                                 EditorViewportOverlays.IsAnyOverlayActive;
        if (!io.WantTextInput && !rmbDown && !io.KeyCtrl && !io.KeyAlt && !io.KeySuper && !anyPopupOrOverlay)
        {
            if (!_gizmoDrag.IsDragging && ImGui.IsKeyPressed(ImGuiKey.Q))
            {
                SetActiveTool(LevelViewportTool.OrbitView);
            }
            else if (!_gizmoDrag.IsDragging && ImGui.IsKeyPressed(ImGuiKey.W))
            {
                SetGizmoMode(GizmoMode.Translate);
            }
            else if (!_gizmoDrag.IsDragging && ImGui.IsKeyPressed(ImGuiKey.E))
            {
                SetGizmoMode(GizmoMode.Rotate);
            }
            else if (!_gizmoDrag.IsDragging && ImGui.IsKeyPressed(ImGuiKey.R))
            {
                SetGizmoMode(GizmoMode.Scale);
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.F) && effectiveViewportHovered)
            {
                FocusSelected(in world);
            }
        }

        // Viewport camera controls (2D Orthographic XY pan/zoom vs. 3D Unity-style fly/orbit/pan/zoom)
        if (is2D)
        {
            bool orbitToolLmbPan = _activeTool == LevelViewportTool.OrbitView && ImGui.IsMouseDown(ImGuiMouseButton.Left);
            if (effectiveViewportHovered &&
                (ImGui.IsMouseClicked(ImGuiMouseButton.Right) ||
                 ImGui.IsMouseClicked(ImGuiMouseButton.Middle) ||
                 (_activeTool == LevelViewportTool.OrbitView && ImGui.IsMouseClicked(ImGuiMouseButton.Left))))
            {
                _isPanning2D = true;
            }

            if (!rmbDown && !mmbDown && !orbitToolLmbPan)
            {
                _isPanning2D = false;
            }

            if (_isPanning2D)
            {
                Vector2 delta = io.MouseDelta;
                if (delta.X != 0f || delta.Y != 0f)
                {
                    Pan2DByScreenDelta(delta, vpSize.Y);
                }
            }

            if (effectiveViewportHovered && !io.WantTextInput)
            {
                float panRate = _cam2DOrthoHeight * (io.KeyShift ? 1.6f : 0.7f) * Math.Max(0.001f, dt);
                if (rmbDown)
                {
                    if (ImGui.IsKeyDown(ImGuiKey.W))
                    {
                        Pan2DByWorldDelta(new Vec2(0f, panRate));
                    }

                    if (ImGui.IsKeyDown(ImGuiKey.S))
                    {
                        Pan2DByWorldDelta(new Vec2(0f, -panRate));
                    }

                    if (ImGui.IsKeyDown(ImGuiKey.D))
                    {
                        Pan2DByWorldDelta(new Vec2(panRate, 0f));
                    }

                    if (ImGui.IsKeyDown(ImGuiKey.A))
                    {
                        Pan2DByWorldDelta(new Vec2(-panRate, 0f));
                    }
                }
                else if (!io.KeyCtrl && !io.KeyAlt && !io.KeySuper)
                {
                    if (ImGui.IsKeyDown(ImGuiKey.UpArrow))
                    {
                        Pan2DByWorldDelta(new Vec2(0f, panRate));
                    }

                    if (ImGui.IsKeyDown(ImGuiKey.DownArrow))
                    {
                        Pan2DByWorldDelta(new Vec2(0f, -panRate));
                    }

                    if (ImGui.IsKeyDown(ImGuiKey.RightArrow))
                    {
                        Pan2DByWorldDelta(new Vec2(panRate, 0f));
                    }

                    if (ImGui.IsKeyDown(ImGuiKey.LeftArrow))
                    {
                        Pan2DByWorldDelta(new Vec2(-panRate, 0f));
                    }
                }

                if (MathF.Abs(io.MouseWheel) > 1e-4f)
                {
                    Zoom2DByWheel(io.MouseWheel);
                }
            }
        }
        else if (effectiveViewportHovered)
        {
            _isPanning2D = false;
            if (rmbDown)
            {
                Vector2 delta = io.MouseDelta;
                _camYaw -= delta.X * 0.0055f;
                _camPitch = Math.Clamp(_camPitch - delta.Y * 0.0055f, -1.48f, 1.48f);

                Vec3 fwd = ComputeCameraForward();
                Vec3 right = Vec3.Cross(fwd, Vec3.Up).Normalized();
                if (!io.WantTextInput)
                {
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
                }

                _orbitPivot = _camPos + fwd * _orbitDist;
            }
            else if ((altDown || _activeTool == LevelViewportTool.OrbitView) && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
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
        else
        {
            _isPanning2D = false;
        }

        // Write updated camera parameters for next frame while overlays below use renderedCam
        UpdateEditorCameraData(ref world);

        // Draw overlays & gizmos via ImDrawListPtr across all visible scenes
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(vpMin, vpMin + vpSize, true);

        if (Gizmos.ShowGrid)
        {
            if (renderedIs2D)
            {
                ViewportGizmos.DrawXYGrid(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, rendered2DCenter, renderedOrthoHeight);
            }
            else
            {
                ViewportGizmos.DrawGroundGrid(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, halfExtent: 14, spacing: 1f);
            }
        }

        if (Gizmos.ShowWireframes)
        {
            for (int s = 0; s < _scenes.Count; s++)
            {
                LevelSceneSlot slot = _scenes[s];
                if (!slot.Visible)
                {
                    continue;
                }

                LevelDocument doc = slot.Doc;
                bool isSelScene = s == _selectedSceneIndex;
                bool isActiveScene = s == _activeSceneIndex;

                for (int i = 0; i < doc.Colliders.Count; i++)
                {
                    bool sel = isSelScene && _selectionKind == LevelSelectionKind.Collider && _selectionIndex == i;
                    ViewportGizmos.DrawCollider(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, doc.Colliders[i], sel);
                }

                for (int i = 0; i < doc.Objects.Count; i++)
                {
                    LevelObjectData obj = doc.Objects[i];
                    bool sel = isSelScene && _selectionKind == LevelSelectionKind.Object && _selectionIndex == i;
                    bool effectiveVis = IsObjectEffectivelyVisible(doc.Objects, i);
                    if (!effectiveVis && !sel)
                    {
                        continue;
                    }

                    Vec3 worldPos = GetObjectWorldPos(in world, slot, i, obj.Position);

                    if (obj.Kind == LevelObjectKind.PointLight)
                    {
                        uint lCol = sel
                            ? ImGuiFieldHelpers.PackRgba(255, 232, 95, 240)
                            : ImGuiFieldHelpers.PackRgba(255, 210, 120, isActiveScene ? (byte)115 : (byte)80);
                        ViewportGizmos.DrawWireSphere(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, worldPos, Math.Max(0.4f, obj.LightRadius), lCol, sel ? 1.8f : 1.0f);
                    }
                    else if (obj.Kind == LevelObjectKind.ParticleEmitter)
                    {
                        uint eCol = sel
                            ? ImGuiFieldHelpers.PackRgba(255, 215, 85, 245)
                            : ImGuiFieldHelpers.PackRgba(255, 165, 70, isActiveScene ? (byte)150 : (byte)100);
                        ViewportGizmos.DrawWireSphere(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, worldPos, 0.35f, eCol, sel ? 1.8f : 1.0f);
                    }
                    else if (obj.Kind == LevelObjectKind.Camera)
                    {
                        Mat4 camMat = GetObjectWorldMatrix(in world, slot, i, in obj);
                        ViewportGizmos.DrawCameraWireframe(
                            draw,
                            in renderedCam.ViewProjMatrix,
                            vpMin,
                            vpSize,
                            in camMat,
                            in obj,
                            sel,
                            isActiveScene);
                    }
                    else if (obj.Kind == LevelObjectKind.Empty || sel)
                    {
                        Mat4 worldMat = GetObjectWorldMatrix(in world, slot, i, in obj);
                        uint boxCol = sel
                            ? ImGuiFieldHelpers.PackRgba(64, 224, 255, 245)
                            : ImGuiFieldHelpers.PackRgba(165, 175, 195, isActiveScene ? (byte)120 : (byte)82);
                        if (TryResolveObjectLocalBounds(in world, slot, i, in obj, out Vec3 localMin, out Vec3 localMax, out bool isFlat2D))
                        {
                            ViewportGizmos.DrawWireLocalBounds(
                                draw,
                                in renderedCam.ViewProjMatrix,
                                vpMin,
                                vpSize,
                                in worldMat,
                                localMin,
                                localMax,
                                boxCol,
                                sel ? 2.0f : 1.1f,
                                drawPivotCrosshair: sel && isFlat2D);
                        }
                        else
                        {
                            ViewportGizmos.DrawWireBoxMatrix(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, in worldMat, minWorldHalfExtent: 0.35f, halfExtentScale: 0.52f, boxCol, sel ? 2.0f : 1.1f);
                        }
                    }
                }

                for (int i = 0; i < doc.Markers.Count; i++)
                {
                    LevelMarkerData mk = doc.Markers[i];
                    bool sel = isSelScene && _selectionKind == LevelSelectionKind.Marker && _selectionIndex == i;
                    string label = mk.Name.Length > 0 ? mk.Name.ToString() : (mk.KindText.Length > 0 ? mk.KindText.ToString() : $"Marker_{i}");
                    ViewportGizmos.DrawMarkerDiamond(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, mk.Position, label, sel);
                }

                if (_schemaRegistry != null && _schemaRegistry.MarkerSchemas.Count > 0)
                {
                    int selMarkerIdx = isSelScene && _selectionKind == LevelSelectionKind.Marker ? _selectionIndex : -1;
                    _schemaRegistry.DrawMarkerGizmos(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, doc, selMarkerIdx);
                }
            }

            if (_pluginHost != null && _pluginHost.SceneGizmoCount > 0 && _pluginContextProvider != null)
            {
                DrawPluginSceneGizmos(draw, in renderedCam, vpMin, vpSize, renderedIs2D);
            }
        }

        if (hasDragPreviewPos)
        {
            uint dropCol = EditorTheme.ColorU32(EditorTheme.AccentBright, 0.95f);
            if (renderedIs2D)
            {
                ViewportGizmos.DrawWireCircle(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, dragPreviewWorldPos, Vec3.UnitX, Vec3.UnitY, 0.55f, dropCol, 2.0f, 20);
            }
            else
            {
                ViewportGizmos.DrawWireCircle(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, dragPreviewWorldPos, Vec3.UnitX, Vec3.UnitZ, 0.6f, dropCol, 2.0f, 20);
                ViewportGizmos.DrawLine3D(draw, in renderedCam.ViewProjMatrix, vpMin, vpSize, dragPreviewWorldPos, dragPreviewWorldPos + Vec3.Up * 0.75f, dropCol, 2.0f);
            }
        }

        // Interactive 3D / 2D Transform Gizmo on selected item (only when owning scene is visible and not in View/Orbit tool)
        bool gizmoConsumedMouse = false;
        bool gizmoEnabled = _activeTool != LevelViewportTool.OrbitView;
        LevelSceneSlot selSlot = SelectedScene;
        LevelDocument selDoc = selSlot.Doc;
        if (gizmoEnabled && selSlot.Visible && _selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)selDoc.Objects.Count)
        {
            LevelObjectData obj = selDoc.Objects[_selectionIndex];
            Vec3 worldPos = GetObjectWorldPos(in world, selSlot, _selectionIndex, obj.Position);
            Vec3 prevWorldPos = worldPos;
            Vec3 pos = worldPos;
            Vec3 rot = obj.RotationEulerDeg;
            Vec3 scl = obj.Scale;
            Quat gizmoOrient = _coordinateSpace == GizmoCoordinateSpace.Local
                ? ComposeObjectWorldRotation(selDoc.Objects, _selectionIndex)
                : Quat.Identity;

            bool moved = ViewportGizmos.ManipulateTransform(
                draw,
                in renderedCam.ViewProjMatrix,
                renderedCam.ShakenPosition,
                vpMin,
                vpSize,
                effectiveViewportHovered,
                in Gizmos,
                ref _gizmoDrag,
                ref pos,
                ref rot,
                ref scl,
                out bool commitUndo,
                out gizmoConsumedMouse,
                is2DMode: renderedIs2D,
                orthoHeight: renderedOrthoHeight,
                gizmoOrientation: gizmoOrient);

            if (moved)
            {
                Vec3 worldDelta = pos - prevWorldPos;
                if (obj.ParentIndex >= 0)
                {
                    obj.Position += WorldDeltaToParentLocal(in world, selSlot, obj.ParentIndex, worldDelta);
                }
                else
                {
                    obj.Position = pos;
                }

                obj.RotationEulerDeg = rot;
                obj.Scale = scl;
                selDoc.Objects[_selectionIndex] = obj;
                selDoc.IsDirty = true;
                SyncObjectTransformLive(ref world, selSlot, _selectionIndex);
            }

            if (commitUndo)
            {
                selDoc.CommitUndo();
            }
        }
        else if (gizmoEnabled && selSlot.Visible && _selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)selDoc.Colliders.Count)
        {
            LevelColliderData col = selDoc.Colliders[_selectionIndex];
            bool isSphere = col.Kind is LevelColliderKind.Sphere3D or LevelColliderKind.Circle2D;
            Vec3 pos = col.Center;
            Vec3 rot = Vec3.Zero;
            Vec3 scl = isSphere ? new Vec3(col.Radius, col.Radius, col.Radius) : col.HalfExtents;

            bool moved = ViewportGizmos.ManipulateTransform(
                draw,
                in renderedCam.ViewProjMatrix,
                renderedCam.ShakenPosition,
                vpMin,
                vpSize,
                effectiveViewportHovered,
                in Gizmos,
                ref _gizmoDrag,
                ref pos,
                ref rot,
                ref scl,
                out bool commitUndo,
                out gizmoConsumedMouse,
                is2DMode: renderedIs2D,
                orthoHeight: renderedOrthoHeight);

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

                selDoc.Colliders[_selectionIndex] = col;
                selDoc.IsDirty = true;
            }

            if (commitUndo)
            {
                selDoc.CommitUndo();
            }
        }
        else if (gizmoEnabled && selSlot.Visible && _selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)selDoc.Markers.Count)
        {
            LevelMarkerData mk = selDoc.Markers[_selectionIndex];
            Vec3 pos = mk.Position;
            Vec3 rot = mk.RotationEulerDeg;
            Vec3 scl = mk.Scale;
            Quat gizmoOrient = _coordinateSpace == GizmoCoordinateSpace.Local
                ? LevelDataSystem.EulerDegToQuat(mk.RotationEulerDeg)
                : Quat.Identity;

            bool moved = ViewportGizmos.ManipulateTransform(
                draw,
                in renderedCam.ViewProjMatrix,
                renderedCam.ShakenPosition,
                vpMin,
                vpSize,
                effectiveViewportHovered,
                in Gizmos,
                ref _gizmoDrag,
                ref pos,
                ref rot,
                ref scl,
                out bool commitUndo,
                out gizmoConsumedMouse,
                is2DMode: renderedIs2D,
                orthoHeight: renderedOrthoHeight,
                gizmoOrientation: gizmoOrient);

            if (moved)
            {
                mk.Position = pos;
                mk.RotationEulerDeg = rot;
                mk.Scale = scl;
                selDoc.Markers[_selectionIndex] = mk;
                selDoc.IsDirty = true;
            }

            if (commitUndo)
            {
                selDoc.CommitUndo();
            }
        }

        // Ray-pick on viewport LMB click when not over an overlay, gizmo, or Orbit tool
        if (effectiveViewportHovered &&
            (!altDown || renderedIs2D) &&
            !gizmoConsumedMouse &&
            _activeTool != LevelViewportTool.OrbitView &&
            ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            PickAtScreenPos(in world, in renderedCam, ImGui.GetMousePos(), vpMin, vpSize);
        }

        draw.PopClipRect();
    }

    public bool PickAtScreenPos(in EngineWorld world, in CameraData cam, Vector2 screenPos, Vector2 vpMin, Vector2 vpSize)
    {
        ViewportGizmos.ScreenToWorldRay(in cam, screenPos, vpMin, vpSize, out Vec3 rayOrigin, out Vec3 rayDir);
        return PickByRay(in world, rayOrigin, rayDir);
    }

    public bool PickAtScreenPos(in EngineWorld world, in Mat4 invViewProj, Vector2 screenPos, Vector2 vpMin, Vector2 vpSize)
    {
        ViewportGizmos.ScreenToRay(screenPos, vpMin, vpSize, in invViewProj, out Vec3 rayOrigin, out Vec3 rayDir);
        return PickByRay(in world, rayOrigin, rayDir);
    }

    public bool PickByRay(in EngineWorld world, Vec3 rayOrigin, Vec3 rayDir)
    {
        if (!float.IsFinite(rayOrigin.X) || !float.IsFinite(rayOrigin.Y) || !float.IsFinite(rayOrigin.Z) ||
            !float.IsFinite(rayDir.X) || !float.IsFinite(rayDir.Y) || !float.IsFinite(rayDir.Z) ||
            rayDir.LengthSq() <= 1e-12f)
        {
            SetSelection(_activeSceneIndex, LevelSelectionKind.None, -1);
            return false;
        }

        rayDir = rayDir.Normalized();

        const float ExactTieEps = 1e-4f;
        float bestT = float.MaxValue;
        uint bestVisitOrder = 0u;
        int bestScene = _activeSceneIndex;
        LevelSelectionKind bestKind = LevelSelectionKind.None;
        int bestIdx = -1;
        uint visitOrder = 0u;

        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            if (!slot.Visible)
            {
                continue;
            }

            LevelDocument doc = slot.Doc;
            for (int i = 0; i < doc.Markers.Count; i++)
            {
                if (ViewportGizmos.RayIntersectsSphere(rayOrigin, rayDir, doc.Markers[i].Position, 0.55f, out float t) &&
                    t < bestT - ExactTieEps)
                {
                    bestT = t;
                    bestVisitOrder = 0u;
                    bestScene = s;
                    bestKind = LevelSelectionKind.Marker;
                    bestIdx = i;
                }
            }

            for (int i = 0; i < doc.Objects.Count; i++)
            {
                LevelObjectData obj = doc.Objects[i];
                if (!IsObjectEffectivelyVisible(doc.Objects, i))
                {
                    continue;
                }

                uint objVisitOrder = visitOrder++;
                bool hit;
                float t;
                if (TryResolveObjectLocalBounds(in world, slot, i, in obj, out Vec3 localMin, out Vec3 localMax, out bool isFlat2D))
                {
                    Mat4 worldMat = GetObjectWorldMatrix(in world, slot, i, in obj);
                    float minHalfZ = isFlat2D ? SpritePickMinHalfZ : 0.05f;
                    hit = ViewportGizmos.RayIntersectsLocalAabb(rayOrigin, rayDir, in worldMat, localMin, localMax, minHalfZ, out t);
                }
                else
                {
                    Vec3 pos = GetObjectWorldPos(in world, slot, i, obj.Position);
                    Vec3 half = new Vec3(
                        Math.Max(0.4f, MathF.Abs(obj.Scale.X) * 0.5f),
                        Math.Max(0.4f, MathF.Abs(obj.Scale.Y) * 0.5f),
                        Math.Max(0.4f, MathF.Abs(obj.Scale.Z) * 0.5f));
                    hit = ViewportGizmos.RayIntersectsAabb(rayOrigin, rayDir, pos - half, pos + half, out t);
                }

                if (hit)
                {
                    bool strictlyCloser = t < bestT - ExactTieEps;
                    bool exactTieWin = MathF.Abs(t - bestT) <= ExactTieEps &&
                        bestKind == LevelSelectionKind.Object &&
                        objVisitOrder > bestVisitOrder;
                    if (strictlyCloser || exactTieWin)
                    {
                        bestT = t;
                        bestVisitOrder = objVisitOrder;
                        bestScene = s;
                        bestKind = LevelSelectionKind.Object;
                        bestIdx = i;
                    }
                }
            }

            for (int i = 0; i < doc.Colliders.Count; i++)
            {
                LevelColliderData col = doc.Colliders[i];
                bool hit;
                float ts;
                if (col.Kind is LevelColliderKind.Sphere3D or LevelColliderKind.Circle2D)
                {
                    hit = ViewportGizmos.RayIntersectsSphere(rayOrigin, rayDir, col.Center, Math.Max(0.25f, col.Radius), out ts);
                }
                else
                {
                    Vec3 half = col.Kind == LevelColliderKind.Box2D
                        ? new Vec3(MathF.Abs(col.HalfExtents.X), MathF.Abs(col.HalfExtents.Y), MathF.Max(0.05f, MathF.Abs(col.HalfExtents.Z)))
                        : new Vec3(MathF.Abs(col.HalfExtents.X), MathF.Abs(col.HalfExtents.Y), MathF.Abs(col.HalfExtents.Z));
                    hit = ViewportGizmos.RayIntersectsAabb(rayOrigin, rayDir, col.Center - half, col.Center + half, out ts);
                }

                if (hit && ts < bestT - ExactTieEps)
                {
                    bestT = ts;
                    bestVisitOrder = 0u;
                    bestScene = s;
                    bestKind = LevelSelectionKind.Collider;
                    bestIdx = i;
                }
            }
        }

        SetSelection(bestScene, bestKind, bestIdx);
        if (bestKind != LevelSelectionKind.None)
        {
            RevealInHierarchy(bestScene, bestKind, bestIdx);
        }

        return bestKind != LevelSelectionKind.None;
    }

    public void DrawViewportToolbar(EditorConsoleLog log, in EngineWorld world)
    {
        _lastConsoleLog = log;
        _ = world;

        // Backward-compatible minimal context strip while Wave 3 removes ##ViewportHeaderBar from EditorApp.
        // All interactive viewport tools live inside EditorViewportOverlays over the viewport canvas.
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        string sceneLabel = GetShortSceneLabel(ActiveScene.Doc.DisplayName);
        string modeLabel = Is2DMode ? "2D Orthographic" : "3D Perspective";
        ImGui.TextUnformatted($"{EditorIcons.Layers}  {sceneLabel}  ·  {modeLabel}");
        ImGui.PopStyleColor();

        string ovBtnLabel = $"Overlays {EditorIcons.ChevronDown}";
        float ovBtnW = ImGui.CalcTextSize(EditorIcons.SlidersHorizontal + " " + ovBtnLabel).X + 20f;
        float rightX = ImGui.GetWindowWidth() - ovBtnW - 8f;
        if (rightX > ImGui.GetCursorPosX() + 12f)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(rightX);
            if (EditorUi.ToolbarButton("LvHeaderOvMenu", EditorIcons.SlidersHorizontal, ovBtnLabel, "Configure floating viewport overlays (`)", height: 22f))
            {
                EditorViewportOverlays.OpenOverlaysMenu();
            }
        }

        DrawImportTilemapModal(log);
    }

    public LevelHierarchyAction DrawHierarchyPanel(EditorConsoleLog log)
    {
        bool dummyOpen = true;
        return DrawHierarchyPanelCore(log, useClosable: false, ref dummyOpen, ImGuiWindowFlags.None);
    }

    public LevelHierarchyAction DrawHierarchyPanel(
        EditorConsoleLog log,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return default;
        }

        return DrawHierarchyPanelCore(log, useClosable: true, ref isOpen, extraWindowFlags);
    }

    private LevelHierarchyAction DrawHierarchyPanelCore(
        EditorConsoleLog log,
        bool useClosable,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags)
    {
        _lastConsoleLog = log;
        LevelHierarchyAction pendingAction = default;
        bool windowOpen = useClosable
            ? ImGui.Begin(EditorPanels.Hierarchy, ref isOpen, extraWindowFlags)
            : ImGui.Begin(EditorPanels.Hierarchy, extraWindowFlags);
        if (!windowOpen)
        {
            ImGui.End();
            return pendingAction;
        }

        CountHierarchySearchMatches(out int matchedCount, out int totalCount);
        bool hasSearch = !string.IsNullOrWhiteSpace(_hierarchySearch);
        bool hasSel = HasValidSelection();
        bool canGroupObj = _selectionKind == LevelSelectionKind.Object && HasValidSelection();

        // Clean single-row Unity 7 Hierarchy header: [+] [Search + match badge] [Expand/Collapse] [⋮ Menu]
        float hdrH = MathF.Round(24f * EditorTheme.ActiveScale);
        if (EditorUi.ToolbarButton("LvAddBtn", EditorIcons.Plus, null, "Add object, collider, or marker to active scene", height: hdrH))
        {
            ImGui.OpenPopup("AddLevelElementPopup");
        }

        ImGui.SameLine(0f, 4f);
        string matchText = hasSearch ? $"{matchedCount}/{totalCount}" : $"{totalCount}";
        bool smBadge = EditorUi.PushMono(11.0f);
        float badgeW = ImGui.CalcTextSize(matchText).X + 12f;
        EditorUi.PopFont(smBadge);

        float rightBtnsW = hdrH * 2f + badgeW + 20f;
        float searchW = MathF.Max(64f, ImGui.GetContentRegionAvail().X - rightBtnsW);
        EditorUi.SearchInput("HierSearch", "Search...", ref _hierarchySearch, searchW, 64u, height: hdrH);

        ImGui.SameLine(0f, 4f);
        Vector4 badgeBg = hasSearch
            ? (matchedCount > 0 ? EditorTheme.SelectionBg : EditorTheme.DangerFill)
            : EditorTheme.BgSubPanel;
        Vector4 badgeTxt = hasSearch ? EditorTheme.TextOnAccent : EditorTheme.TextSecondary;
        bool smMatch = EditorUi.PushMono(11.0f);
        EditorUi.DrawPillBadge(matchText, badgeBg, badgeTxt, padX: 6f, padY: 2f, containerHeight: hdrH);
        EditorUi.PopFont(smMatch);
        EditorUi.Tooltip(hasSearch ? $"{matchedCount} of {totalCount} items match filter" : $"{totalCount} total scene items");

        ImGui.SameLine(0f, 4f);
        string toggleExpIcon = _hierarchyAllExpanded ? EditorIcons.Minimize2 : EditorIcons.Maximize2;
        if (EditorUi.ToolbarButton(
            "LvExpToggle",
            toggleExpIcon,
            null,
            _hierarchyAllExpanded ? "Collapse all hierarchy groups & parents" : "Expand all hierarchy groups & parents",
            height: hdrH))
        {
            SetAllHierarchyExpanded(!_hierarchyAllExpanded);
        }

        ImGui.SameLine(0f, 4f);
        if (EditorUi.ToolbarButton("LvHierMore", EditorIcons.MoreVertical, null, "Hierarchy & scene actions", height: hdrH))
        {
            ImGui.OpenPopup("LevelHierarchyActionsPopup");
        }

        if (ImGui.BeginPopup("LevelHierarchyActionsPopup"))
        {
            if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate Selected", "Ctrl+D", false, hasSel))
            {
                DuplicateSelected(log);
            }

            if (ImGui.MenuItem(EditorIcons.FolderPlus + "  Group Under Empty Parent", "Ctrl+Shift+G", false, canGroupObj))
            {
                TryGroupSelectedUnderEmpty(log);
            }

            if (ImGui.MenuItem(EditorIcons.Trash + "  Delete Selected", "Del", false, hasSel))
            {
                DeleteSelected(log);
            }

            ImGui.Separator();
            if (ImGui.MenuItem(EditorIcons.FolderPlus + "  New Additive Scene"))
            {
                int addedIdx = AddNewAdditiveScene();
                log.Info($"Added new additive scene '{_scenes[addedIdx].Doc.DisplayName}'.");
            }

            if (ImGui.MenuItem(EditorIcons.FolderOpen + "  Open Additive Scene..."))
            {
                pendingAction = new LevelHierarchyAction(LevelHierarchyActionKind.OpenSceneAdditive, -1);
            }

            if (ImGui.MenuItem(EditorIcons.Map + "  Import LDtk / Tiled Tilemap..."))
            {
                _openImportModal = true;
            }

            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup("AddLevelElementPopup"))
        {
            ImGuiFieldHelpers.TextDisabledUnformatted($"Target: {ActiveScene.Doc.DisplayName}");
            ImGui.Separator();

            if (ImGui.MenuItem(EditorIcons.Box + "  Empty Object"))
            {
                AddObject(LevelObjectKind.Empty, "Empty", string.Empty);
            }

            if (canGroupObj && ImGui.MenuItem(EditorIcons.FolderPlus + "  Group Selected Under Empty", "Ctrl+Shift+G"))
            {
                TryGroupSelectedUnderEmpty(log);
            }

            if (ImGui.MenuItem(EditorIcons.Cuboid + "  Preview Box (3D)"))
            {
                AddObject(LevelObjectKind.GltfModel, "Box", PreviewStageAssets.PreviewBoxAsset);
            }

            if (ImGui.MenuItem(EditorIcons.Cuboid + "  Preview Crystal (3D)"))
            {
                AddObject(LevelObjectKind.GltfModel, "Crystal", PreviewStageAssets.PreviewCrystalAsset);
            }

            if (ImGui.MenuItem(EditorIcons.Cuboid + "  Preview Sphere (3D)"))
            {
                AddObject(LevelObjectKind.GltfModel, "Sphere", PreviewStageAssets.PreviewSphereAsset);
            }

            if (ImGui.MenuItem(EditorIcons.Cuboid + "  glTF Model"))
            {
                AddObject(LevelObjectKind.GltfModel, "GltfModel", string.Empty);
            }

            if (ImGui.MenuItem(EditorIcons.Image + "  2D Sprite"))
            {
                AddObject(LevelObjectKind.Sprite, "Sprite", string.Empty);
            }

            if (ImGui.MenuItem(EditorIcons.Bone + "  Rig2D Character"))
            {
                AddObject(LevelObjectKind.Rig2D, "Rig2D", string.Empty);
            }

            if (ImGui.MenuItem(EditorIcons.Map + "  2D Tilemap"))
            {
                AddObject(LevelObjectKind.Tilemap, "Tilemap", string.Empty);
            }

            if (ImGui.MenuItem(EditorIcons.Sparkles + "  Particle Emitter"))
            {
                AddObject(LevelObjectKind.ParticleEmitter, "Emitter", string.Empty);
            }

            if (ImGui.MenuItem(EditorIcons.Lightbulb + "  Point Light"))
            {
                AddObject(LevelObjectKind.PointLight, "PointLight", string.Empty);
            }

            if (ImGui.MenuItem(EditorIcons.Camera + "  Camera"))
            {
                AddObject(LevelObjectKind.Camera, "Camera", string.Empty);
            }

            if (ImGui.MenuItem(EditorIcons.Type + "  3D Text"))
            {
                AddObject(LevelObjectKind.Text, "Text", string.Empty);
            }

            ImGui.Separator();
            if (ImGui.MenuItem(EditorIcons.SquareDashed + "  Collider: Box3D"))
            {
                AddCollider(LevelColliderKind.Box3D);
            }

            if (ImGui.MenuItem(EditorIcons.SquareDashed + "  Collider: Sphere3D"))
            {
                AddCollider(LevelColliderKind.Sphere3D);
            }

            if (ImGui.MenuItem(EditorIcons.SquareDashed + "  Collider: Box2D"))
            {
                AddCollider(LevelColliderKind.Box2D);
            }

            if (ImGui.MenuItem(EditorIcons.SquareDashed + "  Collider: Circle2D"))
            {
                AddCollider(LevelColliderKind.Circle2D);
            }

            ImGui.Separator();
            if (ImGui.MenuItem(EditorIcons.MapPin + "  Gameplay Marker"))
            {
                AddMarker("SpawnPoint", "PlayerSpawn");
            }

            ImGui.EndPopup();
        }

        ImGui.Dummy(new Vector2(0f, 3f));

        // Recessed hierarchy tree container with alternating zebra row shading
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 6f));
        if (ImGui.BeginChild("LevelHierarchyTree", Vector2.Zero, ImGuiChildFlags.Borders))
        {
            _hierarchyRowCounter = 0;
            _visibleHierarchyRows.Clear();
            float startCursorY = ImGui.GetCursorPosY();
            bool anyTreeMutated = false;

            // Unity-style collapsible scene list (Active Scene accented + per-scene controls)
            for (int s = 0; s < _scenes.Count && !anyTreeMutated; s++)
            {
                LevelSceneSlot slot = _scenes[s];
                LevelDocument doc = slot.Doc;
                EnsureSceneCollapseSynced(slot);
                RebuildObjectTreeAndPrune(slot);
                ComputeObjectSearchMatchMask(doc, hasSearch);
                bool hasAnyMatchingObj = !hasSearch || HasAnyMatchingObjectInMask(doc.Objects.Count);
                bool hasAnyMatchingCol = !hasSearch || HasAnyMatchingCollider(doc);
                bool hasAnyMatchingMkr = !hasSearch || HasAnyMatchingMarker(doc);
                bool isActiveScene = s == _activeSceneIndex;

                ImGui.PushID((int)slot.RuntimeSceneId.Raw);
                try
                {
                    if (isActiveScene)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Header, EditorTheme.SelectionBg);
                        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, EditorTheme.AccentSoftHover);
                        ImGui.PushStyleColor(ImGuiCol.HeaderActive, EditorTheme.AccentPrimary);
                    }
                    else if (!slot.Visible)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Header, EditorTheme.BgPanelAlt);
                        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, EditorTheme.BgCardHover);
                        ImGui.PushStyleColor(ImGuiCol.HeaderActive, EditorTheme.BgButtonHover);
                    }
                    else
                    {
                        ImGui.PushStyleColor(ImGuiCol.Header, EditorTheme.BgSectionHeader);
                        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, EditorTheme.BgCardHover);
                        ImGui.PushStyleColor(ImGuiCol.HeaderActive, EditorTheme.BgButtonHover);
                    }

                    string dirtyMark = doc.IsDirty ? "*" : string.Empty;
                    string activeTag = isActiveScene ? "  · Active" : string.Empty;
                    string hiddenTag = slot.Visible ? string.Empty : "  · Hidden";
                    string shortName = ImGuiFieldHelpers.SanitizeImGuiLabel(GetShortSceneLabel(doc.DisplayName));
                    string headerPrefix = $"{EditorIcons.Layers}  {shortName}{dirtyMark}{activeTag}{hiddenTag}";
                    string headerLabel = ImGuiFieldHelpers.AppendId(headerPrefix, "###SceneHeader");
                    bool sceneSearchOpen = hasSearch && (hasAnyMatchingObj || hasAnyMatchingCol || hasAnyMatchingMkr);
                    bool effectiveSceneOpen = !slot.SceneCollapsed || sceneSearchOpen;
                    ImGui.SetNextItemOpen(effectiveSceneOpen, ImGuiCond.Always);

                    bool boldHdr = isActiveScene && EditorUi.PushSemiBold();
                    if (isActiveScene)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextOnAccent);
                    }

                    bool sceneOpen = ImGui.CollapsingHeader(headerLabel, ImGuiTreeNodeFlags.DefaultOpen);
                    if (isActiveScene)
                    {
                        ImGui.PopStyleColor();
                    }

                    EditorUi.PopFont(boldHdr);
                    ImGui.PopStyleColor(3);

                    if (sceneOpen != effectiveSceneOpen)
                    {
                        if (!sceneSearchOpen)
                        {
                            slot.SceneCollapsed = !sceneOpen;
                            UpdateHierarchyAllExpandedFlag();
                        }
                        else
                        {
                            sceneOpen = true;
                        }
                    }

                    if (sceneSearchOpen && ImGui.IsItemHovered(EditorUi.TooltipHoveredFlags))
                    {
                        EditorUi.Tooltip("Expanded by active search filter");
                    }

                    // Right-click context menu on scene header
                    if (ImGui.BeginPopupContextItem("SceneContextMenu"))
                    {
                        ImGuiFieldHelpers.TextDisabledUnformatted(doc.DisplayName);
                        ImGui.Separator();
                        if (!isActiveScene && ImGui.MenuItem(EditorIcons.Check + "  Set Active Scene"))
                        {
                            SetActiveScene(s);
                        }

                        if (ImGui.MenuItem(slot.Visible ? EditorIcons.EyeOff + "  Hide Scene" : EditorIcons.Eye + "  Show Scene"))
                        {
                            SetSceneVisible(s, !slot.Visible);
                        }

                        if (ImGui.MenuItem(EditorIcons.Save + "  Save Scene"))
                        {
                            pendingAction = new LevelHierarchyAction(LevelHierarchyActionKind.SaveScene, s);
                        }

                        if (ImGui.MenuItem(EditorIcons.FilePlus + "  Save Scene As..."))
                        {
                            pendingAction = new LevelHierarchyAction(LevelHierarchyActionKind.SaveSceneAs, s);
                        }

                        if (ImGui.MenuItem(EditorIcons.Refresh + "  Reload Scene", string.Empty, false, !string.IsNullOrEmpty(doc.FilePath)))
                        {
                            pendingAction = new LevelHierarchyAction(LevelHierarchyActionKind.ReloadScene, s);
                        }

                        ImGui.Separator();
                        if (ImGui.MenuItem(EditorIcons.Trash + (_scenes.Count > 1 ? "  Unload Scene" : "  Clear Scene")))
                        {
                            pendingAction = new LevelHierarchyAction(LevelHierarchyActionKind.UnloadScene, s);
                        }

                        ImGui.EndPopup();
                    }

                    if (sceneOpen)
                    {
                        // Compact per-scene quick action strip with crisp readable counts
                        float scale = EditorTheme.ActiveScale;
                        float stripH = MathF.Round(MathF.Max(20f * scale, ImGui.GetFrameHeight()));
                        ImGui.Dummy(new Vector2(0f, 1f));
                        if (!isActiveScene)
                        {
                            if (EditorUi.ToolbarButton("SetAct", EditorIcons.Check, "Active", "Set as active editing scene", height: stripH))
                            {
                                SetActiveScene(s);
                            }

                            ImGui.SameLine(0f, 4f);
                        }

                        bool sceneVis = slot.Visible;
                        if (EditorUi.EyeToggleButton("##SceneVis", ref sceneVis, stripH))
                        {
                            SetSceneVisible(s, sceneVis);
                        }

                        ImGui.SameLine(0f, 4f);
                        if (EditorUi.ToolbarButton(
                            "ScSave",
                            EditorIcons.Save,
                            doc.IsDirty || string.IsNullOrEmpty(doc.FilePath) ? "Save*" : "Save",
                            "Save this scene",
                            height: stripH))
                        {
                            pendingAction = new LevelHierarchyAction(LevelHierarchyActionKind.SaveScene, s);
                        }

                        ImGui.SameLine(0f, 4f);
                        if (EditorUi.ToolbarButton(
                            "ScClear",
                            EditorIcons.Trash,
                            null,
                            _scenes.Count > 1 ? "Unload additive scene" : "Clear scene contents",
                            height: stripH))
                        {
                            pendingAction = new LevelHierarchyAction(LevelHierarchyActionKind.UnloadScene, s);
                        }

                        ImGui.SameLine(0f, 6f);
                        bool smallCounts = EditorUi.PushMono(11.5f);
                        float statsAvailW = ImGui.GetContentRegionAvail().X;
                        string fullStats = $"{doc.Objects.Count}O · {doc.Colliders.Count}C · {doc.Markers.Count}M";
                        string compactStats = $"{doc.Objects.Count}O/{doc.Colliders.Count}C/{doc.Markers.Count}M";
                        string totalStats = $"{doc.Objects.Count + doc.Colliders.Count + doc.Markers.Count}";
                        string shownStats = ImGui.CalcTextSize(fullStats).X <= statsAvailW
                            ? fullStats
                            : (ImGui.CalcTextSize(compactStats).X <= statsAvailW
                                ? compactStats
                                : EditorUi.TruncateTextWithEllipsis(totalStats, MathF.Max(12f, statsAvailW)));
                        Vector2 statsPos = ImGui.GetCursorScreenPos();
                        Vector2 statsSz = ImGui.CalcTextSize(shownStats);
                        ImGui.GetWindowDrawList().AddText(
                            new Vector2(MathF.Round(statsPos.X), EditorUi.CenteredTextY(statsPos.Y, stripH, statsSz.Y)),
                            EditorTheme.ColorU32(EditorTheme.TextSecondary),
                            shownStats);
                        ImGui.Dummy(new Vector2(statsSz.X, stripH));
                        if (!string.Equals(shownStats, fullStats, StringComparison.Ordinal))
                        {
                            EditorUi.Tooltip($"{doc.Objects.Count} Objects · {doc.Colliders.Count} Colliders · {doc.Markers.Count} Markers");
                        }

                        EditorUi.PopFont(smallCounts);

                        ImGui.Indent(6f);

                        float objIndent = MathF.Round(10f * scale);
                        float flatIndent = MathF.Round(18f * scale);

                        bool objectsSearchOpen = hasSearch && hasAnyMatchingObj;
                        bool effectiveObjectsOpen = !slot.ObjectsSectionCollapsed || objectsSearchOpen;
                        EditorUi.DrawHierarchyGroupHeader(
                            "##ObjectsNode",
                            EditorIcons.Boxes,
                            EditorTheme.KindModel3D,
                            "Objects",
                            doc.Objects.Count,
                            effectiveObjectsOpen,
                            out bool objectsToggled,
                            disclosureLocked: objectsSearchOpen);
                        if (objectsToggled && !objectsSearchOpen)
                        {
                            slot.ObjectsSectionCollapsed = !slot.ObjectsSectionCollapsed;
                            effectiveObjectsOpen = !slot.ObjectsSectionCollapsed;
                            UpdateHierarchyAllExpandedFlag();
                        }

                        if (effectiveObjectsOpen)
                        {
                            _hierarchyRowCounter = 0;
                            ImGui.PushID((int)LevelSelectionKind.Object);
                            ImGui.Indent(objIndent);
                            try
                            {
                                for (int i = 0; i < doc.Objects.Count && !anyTreeMutated; i++)
                                {
                                    if (_objectTreeScratch.IsRoot(i))
                                    {
                                        DrawObjectTreeNode(s, i, 0, hasSearch, ancestorHidden: !slot.Visible, log, ref anyTreeMutated);
                                    }
                                }
                            }
                            finally
                            {
                                ImGui.Unindent(objIndent);
                                ImGui.PopID();
                            }
                        }

                        bool collidersSearchOpen = hasSearch && hasAnyMatchingCol;
                        bool effectiveCollidersOpen = !slot.CollidersSectionCollapsed || collidersSearchOpen;
                        EditorUi.DrawHierarchyGroupHeader(
                            "##CollidersNode",
                            EditorIcons.SquareDashed,
                            EditorTheme.KindCollider,
                            "Colliders",
                            doc.Colliders.Count,
                            effectiveCollidersOpen,
                            out bool collidersToggled,
                            disclosureLocked: collidersSearchOpen);
                        if (collidersToggled && !collidersSearchOpen)
                        {
                            slot.CollidersSectionCollapsed = !slot.CollidersSectionCollapsed;
                            effectiveCollidersOpen = !slot.CollidersSectionCollapsed;
                            UpdateHierarchyAllExpandedFlag();
                        }

                        if (effectiveCollidersOpen)
                        {
                            _hierarchyRowCounter = 0;
                            ImGui.PushID((int)LevelSelectionKind.Collider);
                            ImGui.Indent(flatIndent);
                            try
                            {
                                for (int i = 0; i < doc.Colliders.Count && !anyTreeMutated; i++)
                                {
                                    LevelColliderData c = doc.Colliders[i];
                                    string rawLabel = c.Name.Length > 0 ? c.Name.ToString() : $"Collider_{i}";
                                    if (!MatchesSearch(rawLabel))
                                    {
                                        continue;
                                    }

                                    _visibleHierarchyRows.Add(new VisibleLevelHierarchyRow(s, LevelSelectionKind.Collider, i));
                                    bool selected = _selectedSceneIndex == s && _selectionKind == LevelSelectionKind.Collider && _selectionIndex == i;
                                    ImGui.PushID(i);
                                    try
                                    {
                                        bool dummyVis = true;
                                        HierarchyRowResult rowRes = EditorUi.DrawHierarchyRow(
                                            _hierarchyRowCounter++,
                                            depth: 0,
                                            EditorIcons.SquareDashed,
                                            EditorTheme.KindCollider,
                                            rawLabel,
                                            selected,
                                            muted: !slot.Visible,
                                            showEye: false,
                                            ref dummyVis,
                                            showFocusButton: true,
                                            contextPopupId: "ColRowCtx",
                                            tooltip: $"Collider · {c.Kind}");

                                        if (rowRes.SelectedClicked)
                                        {
                                            SetSelection(s, LevelSelectionKind.Collider, i);
                                        }

                                        if (rowRes.FocusClicked)
                                        {
                                            QueueFocusFromHierarchy(s, LevelSelectionKind.Collider, i);
                                        }

                                        if (ImGui.BeginPopup("ColRowCtx"))
                                        {
                                            SetSelection(s, LevelSelectionKind.Collider, i);
                                            if (ImGui.MenuItem(EditorIcons.Focus + "  Focus / Frame", "F"))
                                            {
                                                QueueFocusFromHierarchy(s, LevelSelectionKind.Collider, i);
                                            }

                                            if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate", "Ctrl+D"))
                                            {
                                                DuplicateSelected(log);
                                                anyTreeMutated = true;
                                            }

                                            ImGui.Separator();
                                            if (ImGui.MenuItem(EditorIcons.Trash + "  Delete", "Del"))
                                            {
                                                DeleteSelected(log);
                                                anyTreeMutated = true;
                                            }

                                            ImGui.EndPopup();
                                        }
                                    }
                                    finally
                                    {
                                        ImGui.PopID();
                                    }
                                }
                            }
                            finally
                            {
                                ImGui.Unindent(flatIndent);
                                ImGui.PopID();
                            }
                        }

                        bool markersSearchOpen = hasSearch && hasAnyMatchingMkr;
                        bool effectiveMarkersOpen = !slot.MarkersSectionCollapsed || markersSearchOpen;
                        EditorUi.DrawHierarchyGroupHeader(
                            "##MarkersNode",
                            EditorIcons.MapPin,
                            EditorTheme.KindMarker,
                            "Markers",
                            doc.Markers.Count,
                            effectiveMarkersOpen,
                            out bool markersToggled,
                            disclosureLocked: markersSearchOpen);
                        if (markersToggled && !markersSearchOpen)
                        {
                            slot.MarkersSectionCollapsed = !slot.MarkersSectionCollapsed;
                            effectiveMarkersOpen = !slot.MarkersSectionCollapsed;
                            UpdateHierarchyAllExpandedFlag();
                        }

                        if (effectiveMarkersOpen)
                        {
                            _hierarchyRowCounter = 0;
                            ImGui.PushID((int)LevelSelectionKind.Marker);
                            ImGui.Indent(flatIndent);
                            try
                            {
                                for (int i = 0; i < doc.Markers.Count && !anyTreeMutated; i++)
                                {
                                    LevelMarkerData mk = doc.Markers[i];
                                    string rawLabel = mk.Name.Length > 0 ? mk.Name.ToString() : $"Marker_{i}";
                                    if (!MatchesSearch(rawLabel))
                                    {
                                        continue;
                                    }

                                    _visibleHierarchyRows.Add(new VisibleLevelHierarchyRow(s, LevelSelectionKind.Marker, i));
                                    string rawKindTxt = mk.KindText.Length > 0 ? mk.KindText.ToString() : "Marker";
                                    bool selected = _selectedSceneIndex == s && _selectionKind == LevelSelectionKind.Marker && _selectionIndex == i;
                                    ImGui.PushID(i);
                                    try
                                    {
                                        bool dummyVis = true;
                                        HierarchyRowResult rowRes = EditorUi.DrawHierarchyRow(
                                            _hierarchyRowCounter++,
                                            depth: 0,
                                            EditorIcons.MapPin,
                                            EditorTheme.KindMarker,
                                            rawLabel,
                                            selected,
                                            muted: !slot.Visible,
                                            showEye: false,
                                            ref dummyVis,
                                            showFocusButton: true,
                                            contextPopupId: "MkrRowCtx",
                                            tooltip: $"Marker · {rawKindTxt}");

                                        if (rowRes.SelectedClicked)
                                        {
                                            SetSelection(s, LevelSelectionKind.Marker, i);
                                        }

                                        if (rowRes.FocusClicked)
                                        {
                                            QueueFocusFromHierarchy(s, LevelSelectionKind.Marker, i);
                                        }

                                        if (ImGui.BeginPopup("MkrRowCtx"))
                                        {
                                            SetSelection(s, LevelSelectionKind.Marker, i);
                                            if (ImGui.MenuItem(EditorIcons.Focus + "  Focus / Frame", "F"))
                                            {
                                                QueueFocusFromHierarchy(s, LevelSelectionKind.Marker, i);
                                            }

                                            if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate", "Ctrl+D"))
                                            {
                                                DuplicateSelected(log);
                                                anyTreeMutated = true;
                                            }

                                            ImGui.Separator();
                                            if (ImGui.MenuItem(EditorIcons.Trash + "  Delete", "Del"))
                                            {
                                                DeleteSelected(log);
                                                anyTreeMutated = true;
                                            }

                                            ImGui.EndPopup();
                                        }
                                    }
                                    finally
                                    {
                                        ImGui.PopID();
                                    }
                                }
                            }
                            finally
                            {
                                ImGui.Unindent(flatIndent);
                                ImGui.PopID();
                            }
                        }

                        ImGui.Unindent(6f);
                        ImGui.Dummy(new Vector2(0f, 4f));
                    }
                }
                finally
                {
                    ImGui.PopID();
                }
            }

            _lastVisibleHierarchyRowCount = _visibleHierarchyRows.Count;
            _lastHierarchyContentHeight = MathF.Max(0f, ImGui.GetCursorPosY() - startCursorY);

            ImGuiIOPtr navIo = ImGui.GetIO();
            if (!anyTreeMutated &&
                ImGui.IsWindowFocused(ImGuiFocusedFlags.ChildWindows) &&
                !navIo.WantTextInput &&
                !navIo.KeyCtrl &&
                !navIo.KeyAlt &&
                !navIo.KeySuper &&
                !ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            {
                bool navUp = ImGui.IsKeyPressed(ImGuiKey.UpArrow);
                bool navDown = ImGui.IsKeyPressed(ImGuiKey.DownArrow);
                bool navLeft = ImGui.IsKeyPressed(ImGuiKey.LeftArrow);
                bool navRight = ImGui.IsKeyPressed(ImGuiKey.RightArrow);
                if (navUp || navDown || navLeft || navRight)
                {
                    HandleHierarchyKeyboardStep(navUp, navDown, navLeft, navRight);
                }
            }
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        DrawImportTilemapModal(log);
        ImGui.End();
        return pendingAction;
    }

    public LevelInspectorAction DrawInspectorPanel(
        ref EngineWorld world,
        EditorConsoleLog? log = null,
        AssetBrowserPanel? assetBrowser = null)
    {
        bool dummyOpen = true;
        return DrawInspectorPanelCore(
            ref world,
            log,
            assetBrowser,
            assetBrowser?.LookAssets,
            assetBrowser?.Revision ?? 0,
            useClosable: false,
            ref dummyOpen,
            ImGuiWindowFlags.None);
    }

    public LevelInspectorAction DrawInspectorPanel(
        ref EngineWorld world,
        ref bool isOpen,
        EditorConsoleLog? log = null,
        AssetBrowserPanel? assetBrowser = null,
        ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return default;
        }

        return DrawInspectorPanelCore(
            ref world,
            log,
            assetBrowser,
            assetBrowser?.LookAssets,
            assetBrowser?.Revision ?? 0,
            useClosable: true,
            ref isOpen,
            extraWindowFlags);
    }

    public LevelInspectorAction DrawInspectorPanel(
        ref EngineWorld world,
        EditorConsoleLog? log,
        IReadOnlyList<ProjectAssetItem>? lookAssets,
        int lookAssetsRevision = 0)
    {
        bool dummyOpen = true;
        return DrawInspectorPanelCore(
            ref world,
            log,
            assetBrowser: null,
            lookAssets,
            lookAssetsRevision,
            useClosable: false,
            ref dummyOpen,
            ImGuiWindowFlags.None);
    }

    private LevelInspectorAction DrawInspectorPanelCore(
        ref EngineWorld world,
        EditorConsoleLog? log,
        AssetBrowserPanel? assetBrowser,
        IReadOnlyList<ProjectAssetItem>? lookAssets,
        int lookAssetsRevision,
        bool useClosable,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags)
    {
        if (log != null)
        {
            _lastConsoleLog = log;
        }

        if (assetBrowser != null)
        {
            _lastAssetBrowser = assetBrowser;
        }

        LevelInspectorAction pendingAction = default;
        bool windowOpen = useClosable
            ? ImGui.Begin(EditorPanels.Inspector, ref isOpen, extraWindowFlags)
            : ImGui.Begin(EditorPanels.Inspector, extraWindowFlags);
        if (!windowOpen)
        {
            ImGui.End();
            return pendingAction;
        }

        try
        {
            bool hasTarget;
            int inspectedSceneIdx;
            LevelSelectionKind inspectedKind;
            int inspectedIdx;

            if (_inspectorLocked && IsValidTarget(_lockedSceneIndex, _lockedSelectionKind, _lockedSelectionIndex))
            {
                hasTarget = true;
                inspectedSceneIdx = _lockedSceneIndex;
                inspectedKind = _lockedSelectionKind;
                inspectedIdx = _lockedSelectionIndex;
            }
            else
            {
                if (_inspectorLocked)
                {
                    UnlockInspector();
                }

                hasTarget = HasValidSelection();
                inspectedSceneIdx = hasTarget ? _selectedSceneIndex : _activeSceneIndex;
                inspectedKind = hasTarget ? _selectionKind : LevelSelectionKind.None;
                inspectedIdx = hasTarget ? _selectionIndex : -1;
            }

            if (_pendingPluginMarkerUndoScene >= 0)
            {
                bool targetChanged = !hasTarget ||
                    inspectedKind != LevelSelectionKind.Marker ||
                    inspectedSceneIdx != _pendingPluginMarkerUndoScene ||
                    inspectedIdx != _pendingPluginMarkerUndoMarkerIndex;
                FlushPendingPluginMarkerUndo(forceCommit: targetChanged);
            }

            LevelSceneSlot inspectedSlot = _scenes[inspectedSceneIdx];
            LevelDocument inspectedDoc = inspectedSlot.Doc;

            ImGui.PushID((int)inspectedSlot.RuntimeSceneId.Raw);
            try
            {
                bool inspectingParticleEmitter = hasTarget &&
                    inspectedKind == LevelSelectionKind.Object &&
                    (uint)inspectedIdx < (uint)inspectedDoc.Objects.Count &&
                    inspectedDoc.Objects[inspectedIdx].Kind == LevelObjectKind.ParticleEmitter;
                if (!inspectingParticleEmitter &&
                    (_vfxPreviewPaused || MathF.Abs(_vfxPreviewTimeScale - 1.0f) > 1e-3f))
                {
                    float vfxBarH = MathF.Round(21f * EditorTheme.ActiveScale);
                    string vfxStateLabel = _vfxPreviewPaused
                        ? "Level VFX Paused"
                        : $"Level VFX {_vfxPreviewTimeScale:0.##}x";
                    EditorUi.DrawPillBadge(
                        vfxStateLabel,
                        new Vector4(EditorTheme.WarningFill.X, EditorTheme.WarningFill.Y, EditorTheme.WarningFill.Z, 0.28f),
                        EditorTheme.Warning,
                        padX: 7f,
                        padY: 1f,
                        containerHeight: vfxBarH);
                    ImGui.SameLine(0f, 6f);
                    if (EditorUi.ToolbarButton(
                        "LvVfxBannerReset",
                        _vfxPreviewPaused ? EditorIcons.Play : EditorIcons.RotateCcw,
                        _vfxPreviewPaused ? "Resume" : "Reset 1x",
                        "Resume Level particle simulation at 1.0x speed",
                        height: vfxBarH))
                    {
                        _vfxPreviewPaused = false;
                        _vfxPreviewTimeScale = 1.0f;
                    }

                    ImGui.Dummy(new Vector2(0f, 2f));
                }
                // Owning scene breadcrumb row + right-aligned Unity 7 Inspector Lock padlock
                bool isActiveScene = inspectedSceneIdx == _activeSceneIndex;
                string dirtyMark = inspectedDoc.IsDirty ? "*" : string.Empty;
                float lockBtnSize = MathF.Round(MathF.Max(20f * EditorTheme.ActiveScale, ImGui.GetFrameHeight()));

                ImGui.AlignTextToFramePadding();
                ImGui.PushStyleColor(ImGuiCol.Text, isActiveScene ? EditorTheme.AccentBright : EditorTheme.TextSecondary);
                ImGui.TextUnformatted(EditorIcons.Layers);
                ImGui.PopStyleColor();
                ImGui.SameLine(0f, 6f);
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
                ImGui.TextUnformatted($"{inspectedDoc.DisplayName}{dirtyMark}");
                ImGui.PopStyleColor();
                ImGui.SameLine(0f, 6f);
                EditorUi.DrawPillBadge(
                    isActiveScene ? "Active" : "Additive",
                    isActiveScene ? EditorTheme.SelectionBg : EditorTheme.BgElevated,
                    isActiveScene ? EditorTheme.TextOnAccent : EditorTheme.TextSecondary,
                    padX: 6f,
                    padY: 1f,
                    containerHeight: lockBtnSize);

                if (!inspectedSlot.Visible)
                {
                    ImGui.SameLine(0f, 5f);
                    EditorUi.DrawPillBadge("Hidden", EditorTheme.WarningFill, EditorTheme.TextOnAccent, padX: 6f, padY: 1f, containerHeight: lockBtnSize);
                }

                float lockRightX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - lockBtnSize;
                if (lockRightX > ImGui.GetCursorPosX() + 6f)
                {
                    ImGui.SameLine();
                    ImGui.SetCursorPosX(lockRightX);
                }
                else
                {
                    ImGui.SameLine(0f, 6f);
                }

                bool lockState = _inspectorLocked;
                string lockTooltip = lockState
                    ? "Inspector Locked — pinned to current target (click to unlock)"
                    : (hasTarget
                        ? "Lock Inspector to current selection"
                        : "Select an item to lock the Inspector");
                if (EditorUi.PanelHeaderLockButton("LvInspLock", ref lockState, lockTooltip))
                {
                    SetInspectorLocked(lockState);
                }

                if (EditorUi.BeginSection("InspLevelDoc", EditorIcons.FileJson, "Level Document", defaultOpen: false))
                {
                    LookPresetResolution lookResolution = default;
                    if (EditorUi.BeginPropertyGrid("LvDocGrid"))
                    {
                        if (EditorUi.PropertyText("Level Name", ref inspectedDoc.Name, 60u, out bool c1))
                        {
                            inspectedDoc.IsDirty = true;
                        }

                        if (c1)
                        {
                            inspectedDoc.CommitUndo();
                        }

                        lookResolution = DrawLookPresetPickerRow(
                            ref world,
                            inspectedSceneIdx,
                            inspectedDoc,
                            assetBrowser,
                            lookAssets,
                            lookAssetsRevision,
                            log,
                            ref pendingAction);

                        EditorUi.EndPropertyGrid();
                    }

                    if (lookResolution.IsUnresolved)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Warning);
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextUnformatted($"{EditorIcons.AlertTriangle} Missing or invalid Look preset: {inspectedDoc.LookPresetPath}");
                        ImGui.PopTextWrapPos();
                        ImGui.PopStyleColor();
                    }

                    if (isActiveScene &&
                        _stageAssets != null &&
                        _activeLookPreset.CustomPostFxShaderName.Length > 0 &&
                        _stageAssets.TryGetPostFxShaderCompileError(_activeLookPreset.CustomPostFxShaderName.ToString(), out string postFxErr))
                    {
                        DrawInlineShaderCompileErrorBadge("Post-FX", _activeLookPreset.CustomPostFxShaderName.ToString(), postFxErr);
                    }

                    if (!string.IsNullOrEmpty(inspectedDoc.TilemapPath))
                    {
                        ImGui.Spacing();
                        ImGuiFieldHelpers.TextDisabledUnformatted($"Legacy Tilemap Header: {inspectedDoc.TilemapPath}");
                        if (EditorUi.ToolbarButton(
                                "ConvertLegacyTilemap",
                                EditorIcons.Map,
                                "Convert to Tilemap Object",
                                "Move legacy header tilemapPath into a LevelObjectKind.Tilemap object in Objects",
                                height: 22f))
                        {
                            MigrateLegacyHeaderTilemap(inspectedSceneIdx);
                        }
                    }

                    if (!isActiveScene)
                    {
                        ImGuiFieldHelpers.TextDisabledUnformatted("Note: Active Scene Look Preset drives viewport lighting.");
                    }

                    EditorUi.EndSection();
                }

                if (hasTarget && inspectedKind == LevelSelectionKind.Object)
                {
                    DrawObjectInspector(ref world, inspectedSceneIdx, inspectedIdx, log, assetBrowser, ref pendingAction);
                }
                else if (hasTarget && inspectedKind == LevelSelectionKind.Collider)
                {
                    DrawColliderInspector(inspectedSceneIdx, inspectedIdx);
                }
                else if (hasTarget && inspectedKind == LevelSelectionKind.Marker)
                {
                    DrawMarkerInspector(inspectedSceneIdx, inspectedIdx, assetBrowser);
                }
                else
                {
                    EditorUi.DrawWrappedEmptyState(
                        EditorIcons.MousePointer,
                        "No Selection",
                        "Select an Object, Collider, or Marker in the Hierarchy or click in the Viewport to inspect its properties.");
                }
            }
            finally
            {
                ImGui.PopID();
            }
        }
        finally
        {
            ImGui.End();
        }

        return pendingAction;
    }

    private IReadOnlyList<AssetPickerOption> GetLookPickerOptions(
        AssetBrowserPanel? assetBrowser,
        IReadOnlyList<ProjectAssetItem>? lookAssets,
        int lookAssetsRevision)
    {
        if (assetBrowser != null)
        {
            return assetBrowser.LookPickerOptions;
        }

        if (lookAssets == null || lookAssets.Count == 0)
        {
            return Array.Empty<AssetPickerOption>();
        }

        if (ReferenceEquals(_fallbackLookOptSrc, lookAssets) &&
            _fallbackLookOptRev == lookAssetsRevision &&
            _fallbackLookOptCount == lookAssets.Count)
        {
            return _fallbackLookPickerOptions;
        }

        var built = new AssetPickerOption[lookAssets.Count];
        for (int i = 0; i < lookAssets.Count; i++)
        {
            ProjectAssetItem item = lookAssets[i];
            built[i] = new AssetPickerOption(item.RelativePath, item.RelativePath, EditorIcons.Sun, null, item.RelativePath);
        }

        _fallbackLookOptSrc = lookAssets;
        _fallbackLookOptRev = lookAssetsRevision;
        _fallbackLookOptCount = lookAssets.Count;
        _fallbackLookPickerOptions = built;
        return built;
    }

    private LookPresetResolution DrawLookPresetPickerRow(
        ref EngineWorld world,
        int inspectedSceneIdx,
        LevelDocument inspectedDoc,
        AssetBrowserPanel? assetBrowser,
        IReadOnlyList<ProjectAssetItem>? lookAssets,
        int lookAssetsRevision,
        EditorConsoleLog? log,
        ref LevelInspectorAction pendingAction)
    {
        LookPresetResolution res = ResolveLookPreset(inspectedDoc.LookPresetPath, lookAssets, lookAssetsRevision);
        IReadOnlyList<AssetPickerOption> options = GetLookPickerOptions(assetBrowser, lookAssets, lookAssetsRevision);

        AssetPickerValueStatus pickerStatus = res.Kind switch
        {
            LookPresetResolutionKind.ProjectAsset => AssetPickerValueStatus.MatchedOption,
            LookPresetResolutionKind.ExternalResolved => AssetPickerValueStatus.ResolvedCustom,
            LookPresetResolutionKind.MissingOrInvalid => AssetPickerValueStatus.MissingOrInvalid,
            _ => AssetPickerValueStatus.None,
        };

        string valueTooltip = res.Kind switch
        {
            LookPresetResolutionKind.ProjectAsset => $"Look preset: '{res.DisplayLabel}'",
            LookPresetResolutionKind.ExternalResolved => $"External Look preset (outside assets/): '{res.ResolvedFullPath}'",
            _ => "Using Bring Engine default scene lighting and Post-FX.",
        };

        string missingTooltip = $"Missing or invalid Look preset: '{inspectedDoc.LookPresetPath}'.\nPath is preserved in the level document; pick another preset or (None / Default) to replace it.";

        string openTooltip = res.Kind switch
        {
            LookPresetResolutionKind.ProjectAsset => $"Open '{res.DisplayLabel}' in VFX & Look-Dev workspace",
            LookPresetResolutionKind.ExternalResolved => $"Open external Look preset '{res.ResolvedFullPath}' in VFX & Look-Dev workspace",
            LookPresetResolutionKind.MissingOrInvalid => $"Cannot open in Look-Dev: '{res.DisplayLabel}' could not be resolved to an existing .look.json file.",
            _ => "Select a .look.json preset to open it in VFX & Look-Dev.",
        };

        AssetPickerResult pick = EditorUi.AssetPickerCombo(
            id: "LookPresetPicker",
            rowLabel: "Look Preset",
            currentValue: inspectedDoc.LookPresetPath,
            options: options,
            emptyDisplayLabel: "(None / Default)",
            emptyListHint: "No .look.json files found in assets/",
            rowTooltip: "Lighting & Post-FX preset (.look.json) for this scene",
            valueTooltip: valueTooltip,
            missingTooltip: missingTooltip,
            customIcon: EditorIcons.Sun,
            customBadge: "External",
            statusOverride: pickerStatus,
            matchedIndexOverride: res.MatchedAssetIndex,
            displayLabelOverride: res.DisplayLabel,
            caseSensitiveMatch: false,
            actionButton: new AssetPickerActionButton(
                id: "OpenLookDev",
                icon: EditorIcons.Sun,
                fullLabel: "Open in Look-Dev",
                shortLabel: "Look-Dev",
                tooltip: openTooltip,
                enabled: res.CanOpenInLookDev));

        if (pick.Changed)
        {
            SetSceneLookPreset(inspectedSceneIdx, pick.NewValue, ref world, log);
            res = ResolveLookPreset(inspectedDoc.LookPresetPath, lookAssets, lookAssetsRevision);
        }

        if (TryAcceptInspectorAssetDrop(AssetCategory.Look, requireRig2D: false, requireImage2D: false, assetBrowser, out string droppedLookPath, out _))
        {
            SetSceneLookPreset(inspectedSceneIdx, droppedLookPath, ref world, log);
            res = ResolveLookPreset(inspectedDoc.LookPresetPath, lookAssets, lookAssetsRevision);
        }

        if (pick.ActionClicked && res.CanOpenInLookDev)
        {
            pendingAction = new LevelInspectorAction(LevelInspectorActionKind.OpenLookPreset, res.ResolvedFullPath);
        }

        return res;
    }

    public bool TrySpawnDroppedAssetAtWorldPos(
        string droppedRelativePath,
        Vec3 worldPos,
        ref EngineWorld world,
        AssetBrowserPanel? assetBrowser = null,
        EditorConsoleLog? log = null)
    {
        if (string.IsNullOrWhiteSpace(droppedRelativePath))
        {
            return false;
        }

        string trimmed = droppedRelativePath.Trim().Replace('\\', '/');
        if (TryFindAssetItemByPath(assetBrowser, trimmed, out ProjectAssetItem matched))
        {
            string targetSceneName = ActiveScene.Doc.DisplayName;
            if (matched.Category == AssetCategory.Models3D)
            {
                AddObjectAt(LevelObjectKind.GltfModel, Path.GetFileNameWithoutExtension(matched.FileName), matched.CanonicalKey, worldPos);
                log?.Info($"Dropped 3D model '{matched.CanonicalKey}' into '{targetSceneName}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
                return true;
            }

            if (matched.Category == AssetCategory.Vfx)
            {
                AddObjectAt(LevelObjectKind.ParticleEmitter, Path.GetFileNameWithoutExtension(matched.FileName), matched.RelativePath, worldPos);
                log?.Info($"Dropped VFX emitter '{matched.RelativePath}' into '{targetSceneName}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
                return true;
            }

            if (matched.Category == AssetCategory.Art2D)
            {
                bool isRig = matched.IsRig2D;
                LevelObjectKind kind = isRig ? LevelObjectKind.Rig2D : LevelObjectKind.Sprite;
                string baseName = isRig
                    ? Rig2DCompiler.StripRig2DExtension(matched.FileName)
                    : Path.GetFileNameWithoutExtension(matched.FileName);
                Vec2? pivotOverride = !isRig && !matched.IsStandaloneTexture && matched.HasPackPivot ? matched.PackPivot : null;
                SpriteDrawMode? drawModeOverride = !isRig && !matched.IsStandaloneTexture && matched.HasPackSlice ? SpriteDrawMode.Sliced : null;
                AddObjectAt(kind, baseName, matched.CanonicalKey, worldPos, pivotOverride, drawModeOverride);
                log?.Info($"Dropped {kind} '{matched.CanonicalKey}' into '{targetSceneName}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
                return true;
            }

            if (matched.Category == AssetCategory.Tilemaps)
            {
                AddObjectAt(LevelObjectKind.Tilemap, Path.GetFileNameWithoutExtension(matched.FileName), matched.RelativePath, worldPos);
                log?.Info($"Dropped Tilemap '{matched.RelativePath}' into '{targetSceneName}'.");
                return true;
            }

            if (matched.Category == AssetCategory.Fonts)
            {
                AddObjectAt(LevelObjectKind.Text, Path.GetFileNameWithoutExtension(matched.FileName), matched.CanonicalKey, worldPos);
                log?.Info($"Dropped Text with font '{matched.CanonicalKey}' into '{targetSceneName}'.");
                return true;
            }

            if (matched.Category == AssetCategory.Look)
            {
                SetSceneLookPreset(_activeSceneIndex, matched.RelativePath, ref world, log);
                log?.Info($"Applied dropped Look preset '{matched.RelativePath}' to '{targetSceneName}'.");
                return true;
            }

            return false;
        }

        string fileName = Path.GetFileName(trimmed);
        if (fileName.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            AddObjectAt(LevelObjectKind.GltfModel, Path.GetFileNameWithoutExtension(fileName), trimmed, worldPos);
            log?.Info($"Dropped 3D model '{trimmed}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
            return true;
        }

        if (fileName.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            AddObjectAt(LevelObjectKind.ParticleEmitter, Path.GetFileNameWithoutExtension(fileName), NormalizeLookRelativePath(trimmed), worldPos);
            log?.Info($"Dropped VFX emitter '{trimmed}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
            return true;
        }

        if (fileName.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase))
        {
            AddObjectAt(LevelObjectKind.Rig2D, Rig2DCompiler.StripRig2DExtension(fileName), trimmed, worldPos);
            log?.Info($"Dropped Rig2D '{trimmed}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
            return true;
        }

        if (fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            AddObjectAt(LevelObjectKind.Sprite, Path.GetFileNameWithoutExtension(fileName), trimmed, worldPos);
            log?.Info($"Dropped Sprite '{trimmed}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
            return true;
        }

        if (IsTilemapFileExtension(fileName))
        {
            AddObjectAt(LevelObjectKind.Tilemap, Path.GetFileNameWithoutExtension(fileName), NormalizeLookRelativePath(trimmed), worldPos);
            log?.Info($"Dropped Tilemap '{trimmed}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
            return true;
        }

        if (fileName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase))
        {
            AddObjectAt(LevelObjectKind.Text, Path.GetFileNameWithoutExtension(fileName), trimmed, worldPos);
            log?.Info($"Dropped Text with font '{trimmed}' at ({worldPos.X:F2}, {worldPos.Y:F2}, {worldPos.Z:F2}).");
            return true;
        }

        if (fileName.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
            SetSceneLookPreset(_activeSceneIndex, trimmed, ref world, log);
            log?.Info($"Applied dropped Look preset '{trimmed}'.");
            return true;
        }

        return false;
    }

    private void HandleViewportAssetDragDrop(
        ref EngineWorld world,
        in CameraData renderedCam,
        Vector2 vpMin,
        Vector2 vpSize,
        bool renderedIs2D,
        out bool hasDragPreviewPos,
        out Vec3 dragPreviewWorldPos)
    {
        hasDragPreviewPos = false;
        dragPreviewWorldPos = Vec3.Zero;

        if (!ImGui.BeginDragDropTarget())
        {
            return;
        }

        try
        {
            ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload(
                AssetBrowserPanel.DragDropPayloadType,
                ImGuiDragDropFlags.AcceptBeforeDelivery);
            if (payload.Handle != null && payload.Data != null && payload.DataSize > 0)
            {
                Vec3 dropPos = ComputeDropWorldPosition(in renderedCam, ImGui.GetMousePos(), vpMin, vpSize, renderedIs2D);
                hasDragPreviewPos = true;
                dragPreviewWorldPos = dropPos;

                if (payload.IsDelivery())
                {
                    string droppedPath = Encoding.UTF8.GetString((byte*)payload.Data, payload.DataSize);
                    TrySpawnDroppedAssetAtWorldPos(droppedPath, dropPos, ref world, _lastAssetBrowser, _lastConsoleLog);
                }
            }
        }
        finally
        {
            ImGui.EndDragDropTarget();
        }
    }

    public Vec3 ComputeDropWorldPosition(
        in CameraData renderedCam,
        Vector2 mousePos,
        Vector2 vpMin,
        Vector2 vpSize,
        bool renderedIs2D)
    {
        ViewportGizmos.ScreenToWorldRay(in renderedCam, mousePos, vpMin, vpSize, out Vec3 rayOrigin, out Vec3 rayDir);
        Vec3 fallbackTarget = renderedIs2D && IsFiniteVec3(renderedCam.Position)
            ? new Vec3(renderedCam.Position.X, renderedCam.Position.Y, 0f)
            : Vec3.Zero;
        return ComputeDropWorldPositionFromRay(
            rayOrigin,
            rayDir,
            renderedIs2D,
            _orbitDist,
            fallbackTarget,
            Gizmos.SnapEnabled,
            Gizmos.SnapTranslate);
    }

    public static Vec3 ComputeDropWorldPositionFromRay(
        Vec3 rayOrigin,
        Vec3 rayDir,
        bool renderedIs2D,
        float orbitDist,
        Vec3 fallbackTarget,
        bool snapEnabled,
        float snapTranslate)
    {
        Vec3 safeFallback = IsFiniteVec3(fallbackTarget)
            ? (renderedIs2D ? new Vec3(fallbackTarget.X, fallbackTarget.Y, 0f) : fallbackTarget)
            : Vec3.Zero;

        if (!IsFiniteVec3(rayOrigin) || !IsFiniteVec3(rayDir) || rayDir.LengthSq() <= 1e-10f)
        {
            return safeFallback;
        }

        Vec3 hit;
        if (renderedIs2D)
        {
            const float Max2DRayT = 10000f;
            if (MathF.Abs(rayDir.Z) > 1e-5f)
            {
                float t = -rayOrigin.Z / rayDir.Z;
                if (float.IsFinite(t) && MathF.Abs(t) <= Max2DRayT)
                {
                    hit = rayOrigin + rayDir * t;
                    hit.Z = 0f;
                }
                else
                {
                    hit = new Vec3(rayOrigin.X, rayOrigin.Y, 0f);
                }
            }
            else
            {
                hit = new Vec3(rayOrigin.X, rayOrigin.Y, 0f);
            }

            if (!IsFiniteVec3(hit))
            {
                return safeFallback;
            }

            if (snapEnabled && float.IsFinite(snapTranslate) && snapTranslate > 1e-4f)
            {
                hit.X = MathF.Round(hit.X / snapTranslate) * snapTranslate;
                hit.Y = MathF.Round(hit.Y / snapTranslate) * snapTranslate;
            }
        }
        else
        {
            bool hitGround = false;
            hit = safeFallback;
            if (MathF.Abs(rayDir.Y) > 1e-5f)
            {
                float t = -rayOrigin.Y / rayDir.Y;
                if (float.IsFinite(t) && t > 0.05f && t < 200f)
                {
                    hit = rayOrigin + rayDir * t;
                    hit.Y = 0f;
                    hitGround = true;
                }
            }

            if (!hitGround)
            {
                float safeOrbitDist = float.IsFinite(orbitDist) ? orbitDist : 8f;
                float fallbackDist = Math.Clamp(safeOrbitDist * 0.6f, 2f, 12f);
                hit = rayOrigin + rayDir * fallbackDist;
            }

            if (!IsFiniteVec3(hit))
            {
                return safeFallback;
            }

            if (snapEnabled && float.IsFinite(snapTranslate) && snapTranslate > 1e-4f)
            {
                hit.X = MathF.Round(hit.X / snapTranslate) * snapTranslate;
                hit.Z = MathF.Round(hit.Z / snapTranslate) * snapTranslate;
            }
        }

        return IsFiniteVec3(hit) ? hit : safeFallback;
    }

    private static bool IsFiniteVec3(Vec3 v)
    {
        return float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }

    private static bool TryFindAssetItemByPath(AssetBrowserPanel? assetBrowser, string normalizedRelPath, out ProjectAssetItem matched)
    {
        matched = default;
        if (assetBrowser == null || string.IsNullOrWhiteSpace(normalizedRelPath))
        {
            return false;
        }

        IReadOnlyList<ProjectAssetItem> items = assetBrowser.Items;
        for (int i = 0; i < items.Count; i++)
        {
            ProjectAssetItem candidate = items[i];
            if (string.Equals(candidate.RelativePath, normalizedRelPath, s_pathComparison) ||
                string.Equals(candidate.CanonicalKey, normalizedRelPath, s_pathComparison))
            {
                matched = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool TryAcceptInspectorAssetDrop(
        AssetCategory expectedCategory,
        bool requireRig2D,
        bool requireImage2D,
        AssetBrowserPanel? assetBrowser,
        out string resolvedValue,
        out bool isStandaloneSprite)
    {
        resolvedValue = string.Empty;
        isStandaloneSprite = false;

        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        float cellLeftX = MathF.Min(itemMin.X, ImGui.GetCursorScreenPos().X);
        ImRect dropRect = new ImRect(new Vector2(cellLeftX, itemMin.Y), itemMax);
        uint dropId = ImGui.GetID($"##InspAssetDrop_{(int)expectedCategory}_{(requireRig2D ? 1 : 0)}_{(requireImage2D ? 1 : 0)}");

        if (!ImGuiP.BeginDragDropTargetCustom(dropRect, dropId))
        {
            return false;
        }

        try
        {
            ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload(AssetBrowserPanel.DragDropPayloadType);
            if (payload.Handle == null || payload.Data == null || payload.DataSize <= 0)
            {
                return false;
            }

            string droppedPath = Encoding.UTF8.GetString((byte*)payload.Data, payload.DataSize).Trim().Replace('\\', '/');
            if (string.IsNullOrEmpty(droppedPath))
            {
                return false;
            }

            if (TryFindAssetItemByPath(assetBrowser, droppedPath, out ProjectAssetItem item))
            {
                if (item.Category != expectedCategory)
                {
                    return false;
                }

                if (requireRig2D && !item.IsRig2D)
                {
                    return false;
                }

                if (requireImage2D && !item.IsImage2D)
                {
                    return false;
                }

                isStandaloneSprite = item.IsStandaloneTexture;
                resolvedValue = expectedCategory is AssetCategory.Vfx or AssetCategory.Look or AssetCategory.Tilemaps
                    ? item.RelativePath
                    : item.CanonicalKey;
                return !string.IsNullOrWhiteSpace(resolvedValue);
            }

            if (!AssetBrowserPanel.TryClassify(droppedPath, out AssetCategory inferred) || inferred != expectedCategory)
            {
                return false;
            }

            bool isRig = droppedPath.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase);
            if (requireRig2D && !isRig)
            {
                return false;
            }

            if (requireImage2D && isRig)
            {
                return false;
            }

            resolvedValue = droppedPath;
            return true;
        }
        finally
        {
            ImGui.EndDragDropTarget();
        }
    }

    private void DrawPluginSceneGizmos(
        ImDrawListPtr draw,
        in CameraData renderedCam,
        Vector2 vpMin,
        Vector2 vpSize,
        bool renderedIs2D)
    {
        if (_pluginHost == null || _pluginContextProvider == null)
        {
            return;
        }

        _sceneMarkerInfoScratch.Clear();
        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            if (!slot.Visible)
            {
                continue;
            }

            LevelDocument doc = slot.Doc;
            bool isSelScene = s == _selectedSceneIndex;
            for (int m = 0; m < doc.Markers.Count; m++)
            {
                LevelMarkerData mk = doc.Markers[m];
                bool isSel = isSelScene && _selectionKind == LevelSelectionKind.Marker && _selectionIndex == m;
                ReadOnlyMemory<LevelPropertyData> propMem = ReadOnlyMemory<LevelPropertyData>.Empty;
                if (mk.PropertyCount > 0 && mk.PropertyStart >= 0 && mk.PropertyStart + mk.PropertyCount <= doc.Properties.Count)
                {
                    var slice = new LevelPropertyData[mk.PropertyCount];
                    for (int p = 0; p < mk.PropertyCount; p++)
                    {
                        slice[p] = doc.Properties[mk.PropertyStart + p];
                    }

                    propMem = slice;
                }

                _sceneMarkerInfoScratch.Add(new EditorSceneMarkerInfo(s, m, isSel, in mk, propMem));
            }
        }

        EditorSelectedKind selKind = _selectionKind switch
        {
            LevelSelectionKind.Object => EditorSelectedKind.Object,
            LevelSelectionKind.Collider => EditorSelectedKind.Collider,
            LevelSelectionKind.Marker => EditorSelectedKind.Marker,
            _ => EditorSelectedKind.None,
        };

        bool hasSelObj = false;
        LevelObjectData selObj = default;
        bool hasSelMk = false;
        LevelMarkerData selMk = default;
        if ((uint)_selectedSceneIndex < (uint)_scenes.Count)
        {
            LevelDocument selDoc = _scenes[_selectedSceneIndex].Doc;
            if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)selDoc.Objects.Count)
            {
                hasSelObj = true;
                selObj = selDoc.Objects[_selectionIndex];
            }
            else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)selDoc.Markers.Count)
            {
                hasSelMk = true;
                selMk = selDoc.Markers[_selectionIndex];
            }
        }

        EditorPluginContext pluginCtx = _pluginContextProvider();
        var viewportCtx = new EditorViewportContext(
            in renderedCam.ViewProjMatrix,
            renderedCam.ShakenPosition,
            vpMin,
            vpSize,
            draw,
            pluginCtx,
            is2DMode: renderedIs2D,
            selectedKind: selKind,
            selectedSceneIndex: _selectedSceneIndex,
            selectedIndex: _selectionIndex,
            hasSelectedObject: hasSelObj,
            selectedObject: in selObj,
            hasSelectedMarker: hasSelMk,
            selectedMarker: in selMk,
            markers: _sceneMarkerInfoScratch);

        _pluginHost.DrawSceneGizmos(in viewportCtx, _lastConsoleLog);
    }

    public void InsertAssetFromBrowser(ProjectAssetItem item, EditorConsoleLog log)
    {
        string targetSceneName = ActiveScene.Doc.DisplayName;
        if (item.Category == AssetCategory.Models3D)
        {
            string key = item.CanonicalKey;
            AddObject(LevelObjectKind.GltfModel, Path.GetFileNameWithoutExtension(item.FileName), key);
            log.Info($"Inserted 3D model '{key}' into '{targetSceneName}'.");
        }
        else if (item.Category == AssetCategory.Vfx)
        {
            AddObject(LevelObjectKind.ParticleEmitter, Path.GetFileNameWithoutExtension(item.FileName), item.RelativePath);
            log.Info($"Inserted VFX emitter '{item.RelativePath}' into '{targetSceneName}'.");
        }
        else if (item.Category == AssetCategory.Art2D)
        {
            bool isRig = item.FileName.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase);
            LevelObjectKind kind = isRig ? LevelObjectKind.Rig2D : LevelObjectKind.Sprite;
            string key = item.CanonicalKey;
            string baseName = isRig
                ? Rig2DCompiler.StripRig2DExtension(item.FileName)
                : Path.GetFileNameWithoutExtension(item.FileName);
            Vec2? pivotOverride = !isRig && !item.IsStandaloneTexture && item.HasPackPivot ? item.PackPivot : null;
            SpriteDrawMode? drawModeOverride = !isRig && !item.IsStandaloneTexture && item.HasPackSlice ? SpriteDrawMode.Sliced : null;
            AddObject(kind, baseName, key, pivotOverride, drawModeOverride);
            log.Info($"Inserted {kind} '{key}' into '{targetSceneName}'.");
        }
        else if (item.Category == AssetCategory.Tilemaps)
        {
            AddObject(LevelObjectKind.Tilemap, Path.GetFileNameWithoutExtension(item.FileName), item.RelativePath);
            log.Info($"Inserted Tilemap '{item.RelativePath}' into '{targetSceneName}'.");
        }
        else if (item.Category == AssetCategory.Fonts)
        {
            string key = item.CanonicalKey;
            AddObject(LevelObjectKind.Text, Path.GetFileNameWithoutExtension(item.FileName), key);
            log.Info($"Inserted Text with font '{key}' into '{targetSceneName}'.");
        }
    }

    public bool ImportTilemapFromFile(string path, out string summary, out string error, string? projectRoot = null)
    {
        const long MaxTilemapFileBytes = 16L * 1024L * 1024L;
        summary = string.Empty;
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _projectRoot;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = $"Tilemap file not found: '{path}'.";
            return false;
        }

        string? resolvedPath = PreviewStageAssets.ResolveAssetFilePath(effectiveRoot, path, allowExternalAbsolute: true);
        if (resolvedPath == null || !File.Exists(resolvedPath))
        {
            error = $"Tilemap file not found: '{path}'.";
            return false;
        }

        byte[] bytes;
        try
        {
            var fi = new FileInfo(resolvedPath);
            if (!fi.Exists)
            {
                error = $"Tilemap file not found: '{path}'.";
                return false;
            }

            if (fi.Length <= 0)
            {
                error = $"Tilemap file is empty: '{path}'.";
                return false;
            }

            if (fi.Length > MaxTilemapFileBytes)
            {
                error = $"Tilemap file exceeds maximum supported size (16 MB): '{path}'.";
                return false;
            }

            bytes = File.ReadAllBytes(resolvedPath);
        }
        catch (Exception ex)
        {
            error = $"Failed to read tilemap file '{path}': {ex.Message}";
            return false;
        }

        string storedPath = ToProjectRelativeOrRawPath(resolvedPath, effectiveRoot);
        bool isLdtk = resolvedPath.EndsWith(".ldtk", StringComparison.OrdinalIgnoreCase) ||
                      resolvedPath.EndsWith(".ldtkl", StringComparison.OrdinalIgnoreCase);
        return ImportTilemapFromBytes(bytes, isLdtk, out summary, out error, commitUndo: true, sourceAssetPath: storedPath);
    }

    public bool ImportTilemapFromBytes(
        ReadOnlySpan<byte> utf8,
        bool isLdtk,
        out string summary,
        out string error,
        bool commitUndo = true,
        string? sourceAssetPath = null)
    {
        summary = string.Empty;
        LevelDocument targetDoc = ActiveScene.Doc;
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

            string baseName = map.Name.Length > 0
                ? map.Name.ToString()
                : (!string.IsNullOrWhiteSpace(sourceAssetPath) ? Path.GetFileNameWithoutExtension(sourceAssetPath) : "Tilemap");
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = "Tilemap";
            }

            LevelObjectData tilemapRoot = LevelObjectData.Default;
            tilemapRoot.Id = StringId.Hash($"{baseName}_{targetDoc.Objects.Count}");
            tilemapRoot.Name = FixedString64.From(baseName);
            tilemapRoot.Kind = LevelObjectKind.Tilemap;
            tilemapRoot.AssetName = FixedString256.From(sourceAssetPath ?? string.Empty);
            tilemapRoot.Position = Vec3.Zero;
            tilemapRoot.TilemapPixelsPerUnit = opts.PixelsPerUnit;
            tilemapRoot.TilemapLevelIndex = opts.LevelIndex;
            int tilemapRootIndex = targetDoc.Objects.Count;
            targetDoc.Objects.Add(tilemapRoot);

            float tileWorld = map.HasCollision != 0
                ? map.Collision.TileSize.ToFloat()
                : (map.TilePixelSize > 0 && opts.PixelsPerUnit > 0f ? map.TilePixelSize / opts.PixelsPerUnit : 1f);
            if (tileWorld <= 0.01f)
            {
                tileWorld = 1f;
            }

            int addedTiles = 0;
            const int MaxPreviewTiles = 256;

            // Only bake inline preview tile objects for raw in-memory imports without a file path;
            // file-backed Tilemap objects render their live preview directly under the Tilemap entity.
            if (string.IsNullOrWhiteSpace(sourceAssetPath))
            {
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
                        tileObj.ParentIndex = tilemapRootIndex;
                        tileObj.Kind = LevelObjectKind.GltfModel;
                        tileObj.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                        tileObj.Position = new Vec3((cell.CellX + 0.5f) * tileWorld, (cell.CellY + 0.5f) * tileWorld, -cell.LayerIndex * 0.1f);
                        tileObj.Scale = new Vec3(tileWorld * 0.96f, tileWorld * 0.96f, tileWorld * 0.5f);
                        tileObj.Color = new ColorF(0.32f + (cell.TileId % 5) * 0.12f, 0.58f, 0.72f, 1f);
                        targetDoc.Objects.Add(tileObj);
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
                            tileObj.ParentIndex = tilemapRootIndex;
                            tileObj.Kind = LevelObjectKind.GltfModel;
                            tileObj.AssetName = FixedString256.From(PreviewStageAssets.PreviewBoxAsset);
                            tileObj.Position = new Vec3((x + 0.5f) * tileWorld, (y + 0.5f) * tileWorld, 0f);
                            tileObj.Scale = new Vec3(tileWorld * 0.96f, tileWorld * 0.96f, tileWorld * 0.5f);
                            tileObj.Color = tt == TileCellKind.OneWayPlatform
                                ? new ColorF(0.45f, 0.85f, 0.55f, 1f)
                                : new ColorF(0.42f, 0.50f, 0.62f, 1f);
                            targetDoc.Objects.Add(tileObj);
                            addedTiles++;
                        }
                    }
                }
            }

            int addedColliders = 0;
            if (map.Colliders != null && map.ColliderCount > 0)
            {
                for (int i = 0; i < map.ColliderCount; i++)
                {
                    targetDoc.Colliders.Add(map.Colliders[i]);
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
                    mk.PropertyStart = origCount > 0 ? targetDoc.Properties.Count : 0;
                    mk.PropertyCount = 0;

                    if (origCount > 0 && map.Properties != null)
                    {
                        for (int p = 0; p < origCount; p++)
                        {
                            int srcIdx = origStart + p;
                            if ((uint)srcIdx < (uint)map.PropertyCount)
                            {
                                targetDoc.Properties.Add(map.Properties[srcIdx]);
                                mk.PropertyCount++;
                            }
                        }
                    }

                    targetDoc.Markers.Add(mk);
                    addedMarkers++;
                }
            }

            ActiveScene.SceneCollapsed = false;
            ActiveScene.ObjectsSectionCollapsed = false;
            UpdateHierarchyAllExpandedFlag();
            SetSelection(_activeSceneIndex, LevelSelectionKind.Object, tilemapRootIndex);
            if (commitUndo)
            {
                targetDoc.CommitUndo();
            }

            _sceneDirty = true;
            summary = !string.IsNullOrWhiteSpace(sourceAssetPath)
                ? $"Added {(isLdtk ? "LDtk" : "Tiled")} Tilemap '{baseName}' into '{targetDoc.DisplayName}' ({map.GridWidth}x{map.GridHeight}): +{addedColliders} colliders, +{addedMarkers} markers."
                : $"Imported {(isLdtk ? "LDtk" : "Tiled")} '{map.Name}' into '{targetDoc.DisplayName}' ({map.GridWidth}x{map.GridHeight}): +1 tilemap, +{addedTiles} preview tiles, +{addedColliders} colliders, +{addedMarkers} markers.";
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
        if (!HasValidSelection())
        {
            return;
        }

        LevelDocument doc = SelectedScene.Doc;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)doc.Objects.Count)
        {
            LevelObjectData copy = doc.Objects[_selectionIndex];
            string newName = $"{(copy.Name.Length > 0 ? copy.Name.ToString() : "Object")}_Copy";
            copy.Name = FixedString64.From(newName);
            copy.Id = StringId.Hash($"{newName}_{doc.Objects.Count}");
            copy.Position += new Vec3(0.75f, 0f, 0f);
            doc.Objects.Add(copy);
            _selectionIndex = doc.Objects.Count - 1;
            SelectedScene.SceneCollapsed = false;
            SelectedScene.ObjectsSectionCollapsed = false;
            if (copy.ParentIndex >= 0)
            {
                ExpandObjectAncestors(_selectedSceneIndex, copy.ParentIndex, includeSelf: true);
            }

            UpdateHierarchyAllExpandedFlag();
            doc.CommitUndo();
            _sceneDirty = true;
            log.Info($"Duplicated object '{newName}' in '{doc.DisplayName}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)doc.Colliders.Count)
        {
            LevelColliderData copy = doc.Colliders[_selectionIndex];
            string newName = $"{(copy.Name.Length > 0 ? copy.Name.ToString() : "Collider")}_Copy";
            copy.Name = FixedString64.From(newName);
            copy.Id = StringId.Hash($"{newName}_{doc.Colliders.Count}");
            copy.Center += new Vec3(0.75f, 0f, 0f);
            doc.Colliders.Add(copy);
            _selectionIndex = doc.Colliders.Count - 1;
            SelectedScene.SceneCollapsed = false;
            SelectedScene.CollidersSectionCollapsed = false;
            UpdateHierarchyAllExpandedFlag();
            doc.CommitUndo();
            log.Info($"Duplicated collider '{newName}' in '{doc.DisplayName}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)doc.Markers.Count)
        {
            LevelMarkerData src = doc.Markers[_selectionIndex];
            LevelMarkerData copy = src;
            string newName = $"{(copy.Name.Length > 0 ? copy.Name.ToString() : "Marker")}_Copy";
            copy.Name = FixedString64.From(newName);
            copy.Id = StringId.Hash($"{newName}_{doc.Markers.Count}");
            copy.Position += new Vec3(0.75f, 0f, 0f);
            copy.PropertyStart = src.PropertyCount > 0 ? doc.Properties.Count : 0;
            copy.PropertyCount = 0;

            for (int p = 0; p < src.PropertyCount; p++)
            {
                int srcIdx = src.PropertyStart + p;
                if ((uint)srcIdx < (uint)doc.Properties.Count)
                {
                    doc.Properties.Add(doc.Properties[srcIdx]);
                    copy.PropertyCount++;
                }
            }

            doc.Markers.Add(copy);
            _selectionIndex = doc.Markers.Count - 1;
            SelectedScene.SceneCollapsed = false;
            SelectedScene.MarkersSectionCollapsed = false;
            UpdateHierarchyAllExpandedFlag();
            doc.CommitUndo();
            log.Info($"Duplicated marker '{newName}' in '{doc.DisplayName}'.");
        }
    }

    public void DeleteSelected(EditorConsoleLog log)
    {
        _gizmoDrag = default;
        if (!HasValidSelection())
        {
            return;
        }

        LevelDocument doc = SelectedScene.Doc;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)doc.Objects.Count)
        {
            int deletedIndex = _selectionIndex;
            LevelSceneSlot slot = SelectedScene;
            EnsureSceneCollapseSynced(slot);
            AdjustLockedIndexForDeletion(_selectedSceneIndex, LevelSelectionKind.Object, deletedIndex);
            string name = doc.Objects[deletedIndex].Name.ToString();
            doc.RemoveObjectAt(deletedIndex);
            HierarchyCollapseSystem.RemapForSingleRemoval(slot.CollapsedObjectIndices, deletedIndex, _collapseRemapScratch);
            PruneCollapsedObjects(_selectedSceneIndex);
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            doc.CommitUndo();
            _sceneDirty = true;
            log.Info($"Deleted object '{name}' from '{doc.DisplayName}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)doc.Colliders.Count)
        {
            AdjustLockedIndexForDeletion(_selectedSceneIndex, LevelSelectionKind.Collider, _selectionIndex);
            string name = doc.Colliders[_selectionIndex].Name.ToString();
            doc.Colliders.RemoveAt(_selectionIndex);
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            doc.CommitUndo();
            log.Info($"Deleted collider '{name}' from '{doc.DisplayName}'.");
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)doc.Markers.Count)
        {
            AdjustLockedIndexForDeletion(_selectedSceneIndex, LevelSelectionKind.Marker, _selectionIndex);
            string name = doc.Markers[_selectionIndex].Name.ToString();
            doc.RemoveMarkerAt(_selectionIndex);
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            doc.CommitUndo();
            log.Info($"Deleted marker '{name}' from '{doc.DisplayName}'.");
        }
    }

    private void AdjustLockedIndexForDeletion(int sceneIndex, LevelSelectionKind kind, int deletedIndex)
    {
        if (!_inspectorLocked || _lockedSceneIndex != sceneIndex || _lockedSelectionKind != kind)
        {
            return;
        }

        if (_lockedSelectionIndex == deletedIndex)
        {
            UnlockInspector();
        }
        else if (_lockedSelectionIndex > deletedIndex)
        {
            _lockedSelectionIndex--;
        }
    }

    public bool TryUndo()
    {
        return TryUndoScene(TargetSceneIndex);
    }

    public bool TryRedo()
    {
        return TryRedoScene(TargetSceneIndex);
    }

    public bool TryUndoScene(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        _gizmoDrag = default;
        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        CaptureCollapsedObjectIdentities(slot, _undoCollapseIdentitiesScratch);
        if (!slot.Doc.TryUndo())
        {
            _undoCollapseIdentitiesScratch.Clear();
            return false;
        }

        if (_inspectorLocked && _lockedSceneIndex == sceneIndex && !IsValidTarget(_lockedSceneIndex, _lockedSelectionKind, _lockedSelectionIndex))
        {
            UnlockInspector();
        }

        RestoreCollapsedObjectIdentities(slot, _undoCollapseIdentitiesScratch);
        _undoCollapseIdentitiesScratch.Clear();
        UpdateHierarchyAllExpandedFlag();
        _sceneDirty = true;
        InvalidateLookResolutionCache();
        ValidateSelection();
        return true;
    }

    public bool TryRedoScene(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        _gizmoDrag = default;
        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        CaptureCollapsedObjectIdentities(slot, _undoCollapseIdentitiesScratch);
        if (!slot.Doc.TryRedo())
        {
            _undoCollapseIdentitiesScratch.Clear();
            return false;
        }

        if (_inspectorLocked && _lockedSceneIndex == sceneIndex && !IsValidTarget(_lockedSceneIndex, _lockedSelectionKind, _lockedSelectionIndex))
        {
            UnlockInspector();
        }

        RestoreCollapsedObjectIdentities(slot, _undoCollapseIdentitiesScratch);
        _undoCollapseIdentitiesScratch.Clear();
        UpdateHierarchyAllExpandedFlag();
        _sceneDirty = true;
        InvalidateLookResolutionCache();
        ValidateSelection();
        return true;
    }

    private void AddObject(
        LevelObjectKind kind,
        string baseName,
        string assetName,
        Vec2? spritePivotOverride = null,
        SpriteDrawMode? spriteDrawModeOverride = null)
    {
        Vec3 defaultPos = new Vec3(0f, kind == LevelObjectKind.PointLight ? 2.5f : (kind == LevelObjectKind.Tilemap ? 0f : 0.5f), 0f);
        AddObjectAt(kind, baseName, assetName, defaultPos, spritePivotOverride, spriteDrawModeOverride);
    }

    private void AddObjectAt(
        LevelObjectKind kind,
        string baseName,
        string assetName,
        Vec3 worldPos,
        Vec2? spritePivotOverride = null,
        SpriteDrawMode? spriteDrawModeOverride = null)
    {
        _gizmoDrag = default;
        LevelDocument doc = ActiveScene.Doc;
        int n = doc.Objects.Count + 1;
        string name = $"{baseName}_{n}";
        LevelObjectData obj = LevelObjectData.Default;
        obj.Id = StringId.Hash(name);
        obj.Name = FixedString64.From(name);
        obj.Kind = kind;
        obj.AssetName = FixedString256.From(assetName);
        obj.Position = worldPos;
        if (kind == LevelObjectKind.Sprite)
        {
            if (spritePivotOverride.HasValue)
            {
                obj.SpritePivot = spritePivotOverride.Value;
            }

            if (spriteDrawModeOverride.HasValue)
            {
                obj.SpriteDrawMode = spriteDrawModeOverride.Value;
            }
        }
        else if (kind == LevelObjectKind.Text)
        {
            obj.TextContent = FixedString256.From("Bring Engine");
            obj.TextScale = 0.03f;
        }
        else if (kind == LevelObjectKind.Tilemap)
        {
            obj.TilemapPixelsPerUnit = 16f;
            obj.TilemapLevelIndex = 0;
        }

        doc.Objects.Add(obj);
        ActiveScene.SceneCollapsed = false;
        ActiveScene.ObjectsSectionCollapsed = false;
        if (obj.ParentIndex >= 0)
        {
            ExpandObjectAncestors(_activeSceneIndex, obj.ParentIndex, includeSelf: true);
        }

        UpdateHierarchyAllExpandedFlag();
        SetSelection(_activeSceneIndex, LevelSelectionKind.Object, doc.Objects.Count - 1);
        doc.CommitUndo();
        _sceneDirty = true;
    }

    private void AddCollider(LevelColliderKind kind)
    {
        _gizmoDrag = default;
        LevelDocument doc = ActiveScene.Doc;
        int n = doc.Colliders.Count + 1;
        string name = $"{kind}_{n}";
        doc.Colliders.Add(new LevelColliderData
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
        ActiveScene.SceneCollapsed = false;
        ActiveScene.CollidersSectionCollapsed = false;
        UpdateHierarchyAllExpandedFlag();
        SetSelection(_activeSceneIndex, LevelSelectionKind.Collider, doc.Colliders.Count - 1);
        doc.CommitUndo();
    }

    private void AddMarker(string baseName, string kindText)
    {
        _gizmoDrag = default;
        LevelDocument doc = ActiveScene.Doc;
        int n = doc.Markers.Count + 1;
        string name = $"{baseName}_{n}";
        doc.Markers.Add(new LevelMarkerData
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
        ActiveScene.SceneCollapsed = false;
        ActiveScene.MarkersSectionCollapsed = false;
        UpdateHierarchyAllExpandedFlag();
        SetSelection(_activeSceneIndex, LevelSelectionKind.Marker, doc.Markers.Count - 1);
        doc.CommitUndo();
    }

    private static void CaptureCollapsedObjectIdentities(LevelSceneSlot slot, List<HierarchyCollapsedIdentity> dst)
    {
        dst.Clear();
        if (slot.CollapsedObjectIndices.Count == 0)
        {
            return;
        }

        List<LevelObjectData> objs = slot.Doc.Objects;
        int count = objs.Count;
        foreach (int idx in slot.CollapsedObjectIndices)
        {
            if ((uint)idx >= (uint)count)
            {
                continue;
            }

            LevelObjectData target = objs[idx];
            int rank = 0;
            for (int j = 0; j < idx; j++)
            {
                if (objs[j].Id == target.Id && objs[j].Name.Equals(target.Name))
                {
                    rank++;
                }
            }

            dst.Add(new HierarchyCollapsedIdentity(target.Id, target.Name, rank));
        }
    }

    private void RestoreCollapsedObjectIdentities(LevelSceneSlot slot, List<HierarchyCollapsedIdentity> saved)
    {
        slot.CollapsedObjectIndices.Clear();
        if (saved.Count == 0)
        {
            return;
        }

        RebuildObjectTreeScratch(slot.Doc);
        List<LevelObjectData> objs = slot.Doc.Objects;
        int count = objs.Count;
        for (int s = 0; s < saved.Count; s++)
        {
            HierarchyCollapsedIdentity ident = saved[s];
            int seen = 0;
            int fallbackIdx = -1;
            for (int i = 0; i < count; i++)
            {
                if (objs[i].Id == ident.Id && objs[i].Name.Equals(ident.Name))
                {
                    if (seen == ident.OccurrenceRank)
                    {
                        if (_objectTreeScratch.HasChildren(i))
                        {
                            slot.CollapsedObjectIndices.Add(i);
                        }

                        fallbackIdx = -1;
                        break;
                    }

                    if (fallbackIdx < 0 && _objectTreeScratch.HasChildren(i) && !slot.CollapsedObjectIndices.Contains(i))
                    {
                        fallbackIdx = i;
                    }

                    seen++;
                }
            }

            if (fallbackIdx >= 0)
            {
                slot.CollapsedObjectIndices.Add(fallbackIdx);
            }
        }
    }

    private void EnsureSceneCollapseSynced(LevelSceneSlot slot)
    {
        if (slot.LastObservedDocLoadRevision != slot.Doc.LoadRevision)
        {
            slot.CollapsedObjectIndices.Clear();
            slot.SceneCollapsed = false;
            slot.ObjectsSectionCollapsed = false;
            slot.CollidersSectionCollapsed = false;
            slot.MarkersSectionCollapsed = false;
            slot.LastObservedDocLoadRevision = slot.Doc.LoadRevision;
            _visibleHierarchyRows.Clear();
            UpdateHierarchyAllExpandedFlag();
        }
    }

    private void RebuildObjectTreeScratch(LevelDocument doc)
    {
        int count = doc.Objects.Count;
        _objectTreeScratch.BeginBuild(count);
        for (int i = 0; i < count; i++)
        {
            _objectTreeScratch.SetParent(i, doc.Objects[i].ParentIndex);
        }

        _objectTreeScratch.FinishBuild();
    }

    private void RebuildObjectTreeAndPrune(LevelSceneSlot slot)
    {
        RebuildObjectTreeScratch(slot.Doc);
        HierarchyCollapseSystem.Prune(slot.CollapsedObjectIndices, _objectTreeScratch, _collapseRemapScratch);
    }

    private void PruneCollapsedObjects(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        EnsureSceneCollapseSynced(slot);
        RebuildObjectTreeAndPrune(slot);
        UpdateHierarchyAllExpandedFlag();
    }

    private void UpdateHierarchyAllExpandedFlag()
    {
        bool anyExpanded = false;
        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            if (slot.LastObservedDocLoadRevision != slot.Doc.LoadRevision)
            {
                slot.CollapsedObjectIndices.Clear();
                slot.SceneCollapsed = false;
                slot.ObjectsSectionCollapsed = false;
                slot.CollidersSectionCollapsed = false;
                slot.MarkersSectionCollapsed = false;
                slot.LastObservedDocLoadRevision = slot.Doc.LoadRevision;
            }

            if (!slot.SceneCollapsed &&
                (!slot.ObjectsSectionCollapsed || !slot.CollidersSectionCollapsed || !slot.MarkersSectionCollapsed))
            {
                anyExpanded = true;
                break;
            }
        }

        _hierarchyAllExpanded = anyExpanded;
    }

    private void ComputeObjectSearchMatchMask(LevelDocument doc, bool hasSearch)
    {
        int count = doc.Objects.Count;
        if (_objSearchMatchMask.Length < count)
        {
            _objSearchMatchMask = new byte[Math.Max(32, count * 2)];
        }

        if (!hasSearch)
        {
            for (int i = 0; i < count; i++)
            {
                _objSearchMatchMask[i] = 3;
            }

            return;
        }

        for (int i = 0; i < count; i++)
        {
            string label = doc.Objects[i].Name.Length > 0 ? doc.Objects[i].Name.ToString() : $"Object_{i}";
            _objSearchMatchMask[i] = MatchesSearch(label) ? (byte)1 : (byte)0;
        }

        for (int i = 0; i < count; i++)
        {
            if (_objectTreeScratch.IsRoot(i))
            {
                PropagateObjSearchMask(i, 0);
            }
        }
    }

    private bool PropagateObjSearchMask(int index, int depth)
    {
        if ((uint)index >= (uint)_objectTreeScratch.Count || depth > HierarchyTreeIndex.MaxDepth)
        {
            return false;
        }

        bool anyDescendant = false;
        if (depth < HierarchyTreeIndex.MaxDepth)
        {
            int child = _objectTreeScratch.GetFirstChild(index);
            while (child >= 0)
            {
                if (PropagateObjSearchMask(child, depth + 1))
                {
                    anyDescendant = true;
                }

                child = _objectTreeScratch.GetNextSibling(child);
            }
        }

        if (anyDescendant)
        {
            _objSearchMatchMask[index] |= 2;
        }

        return _objSearchMatchMask[index] != 0;
    }

    private bool HasObjSearchMatchInSelfOrDescendants(int index)
    {
        return (uint)index < (uint)_objSearchMatchMask.Length && _objSearchMatchMask[index] != 0;
    }

    private bool HasObjSearchMatchInDescendants(int index)
    {
        return (uint)index < (uint)_objSearchMatchMask.Length && (_objSearchMatchMask[index] & 2) != 0;
    }

    private bool HasAnyMatchingObjectInMask(int objectCount)
    {
        for (int i = 0; i < objectCount && i < _objSearchMatchMask.Length; i++)
        {
            if (_objSearchMatchMask[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private bool HasAnyMatchingCollider(LevelDocument doc)
    {
        for (int i = 0; i < doc.Colliders.Count; i++)
        {
            string label = doc.Colliders[i].Name.Length > 0 ? doc.Colliders[i].Name.ToString() : $"Collider_{i}";
            if (MatchesSearch(label))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasAnyMatchingMarker(LevelDocument doc)
    {
        for (int i = 0; i < doc.Markers.Count; i++)
        {
            string label = doc.Markers[i].Name.Length > 0 ? doc.Markers[i].Name.ToString() : $"Marker_{i}";
            if (MatchesSearch(label))
            {
                return true;
            }
        }

        return false;
    }

    private void CollectVisibleHierarchyRowsIntoList(bool hasSearch)
    {
        _visibleHierarchyRows.Clear();
        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelSceneSlot slot = _scenes[s];
            LevelDocument doc = slot.Doc;
            EnsureSceneCollapseSynced(slot);
            RebuildObjectTreeAndPrune(slot);
            ComputeObjectSearchMatchMask(doc, hasSearch);

            bool hasAnyMatchingObj = !hasSearch || HasAnyMatchingObjectInMask(doc.Objects.Count);
            bool hasAnyMatchingCol = !hasSearch || HasAnyMatchingCollider(doc);
            bool hasAnyMatchingMkr = !hasSearch || HasAnyMatchingMarker(doc);
            bool sceneSearchOpen = hasSearch && (hasAnyMatchingObj || hasAnyMatchingCol || hasAnyMatchingMkr);
            if (slot.SceneCollapsed && !sceneSearchOpen)
            {
                continue;
            }

            bool effectiveObjectsOpen = !slot.ObjectsSectionCollapsed || (hasSearch && hasAnyMatchingObj);
            if (effectiveObjectsOpen)
            {
                for (int i = 0; i < doc.Objects.Count; i++)
                {
                    if (_objectTreeScratch.IsRoot(i))
                    {
                        CollectVisibleObjectSubtree(s, slot, i, 0, hasSearch);
                    }
                }
            }

            bool effectiveCollidersOpen = !slot.CollidersSectionCollapsed || (hasSearch && hasAnyMatchingCol);
            if (effectiveCollidersOpen)
            {
                for (int i = 0; i < doc.Colliders.Count; i++)
                {
                    string rawLabel = doc.Colliders[i].Name.Length > 0 ? doc.Colliders[i].Name.ToString() : $"Collider_{i}";
                    if (MatchesSearch(rawLabel))
                    {
                        _visibleHierarchyRows.Add(new VisibleLevelHierarchyRow(s, LevelSelectionKind.Collider, i));
                    }
                }
            }

            bool effectiveMarkersOpen = !slot.MarkersSectionCollapsed || (hasSearch && hasAnyMatchingMkr);
            if (effectiveMarkersOpen)
            {
                for (int i = 0; i < doc.Markers.Count; i++)
                {
                    string rawLabel = doc.Markers[i].Name.Length > 0 ? doc.Markers[i].Name.ToString() : $"Marker_{i}";
                    if (MatchesSearch(rawLabel))
                    {
                        _visibleHierarchyRows.Add(new VisibleLevelHierarchyRow(s, LevelSelectionKind.Marker, i));
                    }
                }
            }
        }
    }

    private void CollectVisibleObjectSubtree(int sceneIdx, LevelSceneSlot slot, int index, int depth, bool hasSearch)
    {
        if ((uint)index >= (uint)slot.Doc.Objects.Count || depth > HierarchyTreeIndex.MaxDepth)
        {
            return;
        }

        if (hasSearch && !HasObjSearchMatchInSelfOrDescendants(index))
        {
            return;
        }

        _visibleHierarchyRows.Add(new VisibleLevelHierarchyRow(sceneIdx, LevelSelectionKind.Object, index));

        bool hasChildren = depth < HierarchyTreeIndex.MaxDepth && _objectTreeScratch.HasChildren(index);
        bool isCollapsed = hasChildren && slot.CollapsedObjectIndices.Contains(index);
        bool effectiveExpanded = !isCollapsed || (hasSearch && HasObjSearchMatchInDescendants(index));
        if (hasChildren && effectiveExpanded)
        {
            int child = _objectTreeScratch.GetFirstChild(index);
            while (child >= 0)
            {
                CollectVisibleObjectSubtree(sceneIdx, slot, child, depth + 1, hasSearch);
                child = _objectTreeScratch.GetNextSibling(child);
            }
        }
    }

    private void DrawObjectTreeNode(int sceneIdx, int index, int depth, bool hasSearch, bool ancestorHidden, EditorConsoleLog log, ref bool treeMutated)
    {
        LevelSceneSlot slot = _scenes[sceneIdx];
        LevelDocument doc = slot.Doc;
        if (treeMutated || (uint)index >= (uint)doc.Objects.Count || depth > HierarchyTreeIndex.MaxDepth)
        {
            return;
        }

        if (hasSearch && !HasObjSearchMatchInSelfOrDescendants(index))
        {
            return;
        }

        LevelObjectData obj = doc.Objects[index];
        string rawLabel = obj.Name.Length > 0 ? obj.Name.ToString() : $"Object_{index}";
        bool hasChildren = depth < HierarchyTreeIndex.MaxDepth && _objectTreeScratch.HasChildren(index);
        int descendantCount = hasChildren ? _objectTreeScratch.GetDescendantCount(index) : 0;
        bool isCollapsed = hasChildren && slot.CollapsedObjectIndices.Contains(index);
        bool searchForcedOpen = hasChildren && hasSearch && HasObjSearchMatchInDescendants(index);
        bool effectiveExpanded = !isCollapsed || searchForcedOpen;

        _visibleHierarchyRows.Add(new VisibleLevelHierarchyRow(sceneIdx, LevelSelectionKind.Object, index));

        ImGui.PushID(index);
        try
        {
            bool vis = obj.Visible != 0;
            bool effectivelyVisible = vis && !ancestorHidden;
            bool selected = _selectedSceneIndex == sceneIdx && _selectionKind == LevelSelectionKind.Object && _selectionIndex == index;
            HierarchyRowResult rowRes = EditorUi.DrawHierarchyRow(
                _hierarchyRowCounter++,
                depth,
                GetObjectKindIcon(obj.Kind),
                GetObjectKindColor(obj.Kind),
                rawLabel,
                selected,
                muted: !effectivelyVisible,
                showEye: true,
                ref vis,
                showFocusButton: true,
                contextPopupId: "ObjRowCtx",
                tooltip: $"{obj.Kind} · #{index}",
                hasChildren: hasChildren,
                isExpanded: effectiveExpanded,
                reserveDisclosureSlot: true,
                hiddenDescendantCount: descendantCount,
                disclosureLocked: searchForcedOpen,
                hiddenByAncestor: ancestorHidden);

            if (rowRes.ToggleExpandClicked && hasChildren && !searchForcedOpen)
            {
                if (isCollapsed)
                {
                    slot.CollapsedObjectIndices.Remove(index);
                    isCollapsed = false;
                }
                else
                {
                    slot.CollapsedObjectIndices.Add(index);
                    isCollapsed = true;
                }

                effectiveExpanded = !isCollapsed;
                UpdateHierarchyAllExpandedFlag();
            }

            if (rowRes.VisibilityToggled)
            {
                obj.Visible = (byte)(vis ? 1 : 0);
                doc.Objects[index] = obj;
                doc.CommitUndo();
                _sceneDirty = true;
            }

            if (rowRes.SelectedClicked)
            {
                SetSelection(sceneIdx, LevelSelectionKind.Object, index);
            }

            if (rowRes.FocusClicked)
            {
                QueueFocusFromHierarchy(sceneIdx, LevelSelectionKind.Object, index);
            }

            if (ImGui.BeginPopup("ObjRowCtx"))
            {
                SetSelection(sceneIdx, LevelSelectionKind.Object, index);
                if (hasChildren && !searchForcedOpen)
                {
                    string toggleLabel = isCollapsed
                        ? $"{EditorIcons.ChevronRight}  Expand ({descendantCount})"
                        : $"{EditorIcons.ChevronDown}  Collapse ({descendantCount})";
                    if (ImGui.MenuItem(toggleLabel))
                    {
                        if (isCollapsed)
                        {
                            slot.CollapsedObjectIndices.Remove(index);
                            isCollapsed = false;
                        }
                        else
                        {
                            slot.CollapsedObjectIndices.Add(index);
                            isCollapsed = true;
                        }

                        effectiveExpanded = !isCollapsed;
                        UpdateHierarchyAllExpandedFlag();
                    }

                    ImGui.Separator();
                }

                if (ImGui.MenuItem(EditorIcons.Focus + "  Focus / Frame", "F"))
                {
                    QueueFocusFromHierarchy(sceneIdx, LevelSelectionKind.Object, index);
                }

                if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate", "Ctrl+D"))
                {
                    DuplicateSelected(log);
                    treeMutated = true;
                }

                if (ImGui.MenuItem(EditorIcons.FolderPlus + "  Group Under Empty Parent", "Ctrl+Shift+G"))
                {
                    TryGroupSelectedUnderEmpty(log);
                    treeMutated = true;
                }

                string visMenuLabel;
                if (ancestorHidden)
                {
                    visMenuLabel = vis
                        ? EditorIcons.EyeOff + "  Hide Locally (Parent Hidden)"
                        : EditorIcons.Eye + "  Mark Visible Locally (Parent Hidden)";
                }
                else if (hasChildren)
                {
                    visMenuLabel = vis
                        ? EditorIcons.EyeOff + "  Hide Object & Children"
                        : EditorIcons.Eye + "  Show Object & Children";
                }
                else
                {
                    visMenuLabel = vis
                        ? EditorIcons.EyeOff + "  Hide Object"
                        : EditorIcons.Eye + "  Show Object";
                }

                if (ImGui.MenuItem(visMenuLabel))
                {
                    LevelObjectData curObj = doc.Objects[index];
                    curObj.Visible = (byte)(curObj.Visible != 0 ? 0 : 1);
                    doc.Objects[index] = curObj;
                    doc.CommitUndo();
                    _sceneDirty = true;
                    vis = curObj.Visible != 0;
                }

                ImGui.Separator();
                if (ImGui.MenuItem(EditorIcons.Trash + "  Delete", "Del"))
                {
                    DeleteSelected(log);
                    treeMutated = true;
                }

                ImGui.EndPopup();
            }

            bool childAncestorHidden = ancestorHidden || !vis;
            if (!treeMutated && hasChildren && effectiveExpanded)
            {
                int child = _objectTreeScratch.GetFirstChild(index);
                while (child >= 0 && !treeMutated)
                {
                    DrawObjectTreeNode(sceneIdx, child, depth + 1, hasSearch, childAncestorHidden, log, ref treeMutated);
                    child = _objectTreeScratch.GetNextSibling(child);
                }
            }
        }
        finally
        {
            ImGui.PopID();
        }
    }

    private void DrawObjectInspector(
        ref EngineWorld world,
        int sceneIdx,
        int idx,
        EditorConsoleLog? log,
        AssetBrowserPanel? assetBrowser,
        ref LevelInspectorAction pendingAction)
    {
        ImGui.PushID((int)LevelSelectionKind.Object);
        ImGui.PushID(idx);
        try
        {
            LevelSceneSlot slot = _scenes[sceneIdx];
            LevelDocument doc = slot.Doc;
            LevelObjectData obj = doc.Objects[idx];
            bool transformChanged = false;
            bool structChanged = false;
            bool commit = false;
            bool parentChanged = false;
            int newParentIndex = obj.ParentIndex;

            string objTitle = obj.Name.Length > 0 ? obj.Name.ToString() : $"Object_{idx}";
            Vector4 kindCol = GetObjectKindColor(obj.Kind);
            EditorUi.DrawInspectorHeader(
                GetObjectKindIcon(obj.Kind),
                kindCol,
                objTitle,
                obj.Kind.ToString(),
                kindCol,
                $"Object #{idx}");

            if (EditorUi.BeginPropertyGrid("ObjBasicGrid"))
            {
                try
                {
                    if (_scenes.Count > 1)
                    {
                        EditorUi.PropertyRow("Scene");
                        string movePreview = ImGuiFieldHelpers.SanitizeImGuiLabel($"{sceneIdx}: {doc.DisplayName}");
                        if (ImGui.BeginCombo("##MoveScene", movePreview))
                        {
                            try
                            {
                                for (int targetIdx = 0; targetIdx < _scenes.Count; targetIdx++)
                                {
                                    if (targetIdx == sceneIdx)
                                    {
                                        continue;
                                    }

                                    ImGui.PushID(targetIdx);
                                    try
                                    {
                                        string targetLabel = ImGuiFieldHelpers.SanitizeImGuiLabel($"{targetIdx}: {_scenes[targetIdx].Doc.DisplayName}");
                                        if (ImGui.Selectable(targetLabel, false))
                                        {
                                            if (MoveObjectToScene(sceneIdx, idx, targetIdx, log))
                                            {
                                                return;
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        ImGui.PopID();
                                    }
                                }
                            }
                            finally
                            {
                                ImGui.EndCombo();
                            }
                        }
                    }

                    if (EditorUi.PropertyText("Name", ref obj.Name, out bool nameCommit))
                    {
                        obj.Id = obj.Name.ToStringId();
                        doc.IsDirty = true;
                    }

                    commit |= nameCommit;

                    int kindIdx = (int)obj.Kind;
                    if (EditorUi.PropertyCombo("Kind", ref kindIdx, s_objectKindNames))
                    {
                        obj.Kind = (LevelObjectKind)kindIdx;
                        structChanged = true;
                        commit = true;
                    }

                    // Parent selector dropdown (within owning scene)
                    EditorUi.PropertyRow("Parent");
                    string parentPreview = obj.ParentIndex >= 0 && obj.ParentIndex < doc.Objects.Count
                        ? ImGuiFieldHelpers.SanitizeImGuiLabel($"{obj.ParentIndex}: {doc.Objects[obj.ParentIndex].Name}")
                        : "<Root>";
                    if (ImGui.BeginCombo("##ObjParent", parentPreview))
                    {
                        if (ImGui.Selectable("<Root>", obj.ParentIndex < 0))
                        {
                            obj.ParentIndex = -1;
                            parentChanged = true;
                            newParentIndex = -1;
                            structChanged = true;
                            commit = true;
                        }

                        for (int p = 0; p < doc.Objects.Count; p++)
                        {
                            if (p == idx || doc.WouldCreateParentCycle(idx, p))
                            {
                                continue;
                            }

                            ImGui.PushID(p);
                            string pLabel = ImGuiFieldHelpers.SanitizeImGuiLabel($"{p}: {doc.Objects[p].Name}");
                            if (ImGui.Selectable(pLabel, obj.ParentIndex == p))
                            {
                                obj.ParentIndex = p;
                                parentChanged = true;
                                newParentIndex = p;
                                structChanged = true;
                                commit = true;
                            }

                            ImGui.PopID();
                        }

                        ImGui.EndCombo();
                    }

                    EditorUi.PropertyRow("Visible");
                    if (ImGuiFieldHelpers.CheckboxByte("##ObjVis", ref obj.Visible))
                    {
                        structChanged = true;
                        commit = true;
                    }

                    if (obj.Visible != 0)
                    {
                        bool hiddenByParent = IsObjectHiddenByAncestor(doc.Objects, idx, obj.ParentIndex);
                        if (hiddenByParent || !slot.Visible)
                        {
                            ImGui.SameLine(0f, 8f);
                            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextMuted);
                            ImGui.TextUnformatted(hiddenByParent ? "(hidden by parent)" : "(scene hidden)");
                            ImGui.PopStyleColor();
                        }
                    }

                    EditorUi.PropertyRow("Cast Shadow");
                    if (ImGuiFieldHelpers.CheckboxByte("##ObjShadow", ref obj.CastShadow))
                    {
                        structChanged = true;
                        commit = true;
                    }
                }
                finally
                {
                    EditorUi.EndPropertyGrid();
                }
            }

            ImGui.Dummy(new Vector2(0f, 4f));

            string transformTitle = obj.ParentIndex >= 0
                ? "Transform (Local)"
                : "Transform";
            bool transformSectionOpen = EditorUi.BeginSectionWithAction(
                "ObjTransform",
                transformTitle,
                EditorIcons.Move,
                EditorIcons.RotateCcw,
                "Reset Transform to Identity (Position 0, Rotation 0, Scale 1)",
                out bool resetTransformClicked,
                defaultOpen: true);

            if (resetTransformClicked)
            {
                obj.Position = Vec3.Zero;
                obj.RotationEulerDeg = Vec3.Zero;
                obj.Scale = Vec3.One;
                transformChanged = true;
                commit = true;
            }

            if (transformSectionOpen)
            {
                if (EditorUi.BeginPropertyGrid("ObjTransformGrid", 84f))
                {
                    transformChanged |= EditorUi.PropertyVec3("Position", ref obj.Position, out bool cPos, 0.05f, resetValue: 0f);
                    commit |= cPos;
                    DrawModifiedPropertyRowAccent(!IsNearVec3(obj.Position, Vec3.Zero));

                    transformChanged |= EditorUi.PropertyVec3("Rotation", ref obj.RotationEulerDeg, out bool cRot, 0.5f, resetValue: 0f, format: "%.1f");
                    commit |= cRot;
                    DrawModifiedPropertyRowAccent(!IsNearVec3(obj.RotationEulerDeg, Vec3.Zero));

                    transformChanged |= EditorUi.PropertyVec3("Scale", ref obj.Scale, out bool cScl, 0.02f, resetValue: 1f, min: 0.01f, max: 200f);
                    commit |= cScl;
                    DrawModifiedPropertyRowAccent(!IsNearVec3(obj.Scale, Vec3.One));

                    EditorUi.EndPropertyGrid();
                }

                EditorUi.EndSection();
            }

            if (EditorUi.BeginSection("ObjAppearance", EditorIcons.Palette, "Asset & Appearance", defaultOpen: true))
            {
                if (EditorUi.BeginPropertyGrid("ObjAppearanceGrid"))
                {
                    if (KindUsesAssetName(obj.Kind))
                    {
                        DrawObjectAssetPickerRows(
                            in world,
                            ref obj,
                            assetBrowser,
                            ref structChanged,
                            ref commit,
                            ref pendingAction);
                    }

                    if (EditorUi.PropertyColor4("Tint Color", ref obj.Color, out bool cCol))
                    {
                        structChanged = true;
                    }

                    commit |= cCol;
                    DrawModifiedPropertyRowAccent(!IsNearColor(obj.Color, ColorF.White));

                    if (EditorUi.PropertyLayerMask("Layer Mask", ref obj.LayerMask, out bool maskCommitted))
                    {
                        structChanged = true;
                    }

                    commit |= maskCommitted;
                    DrawModifiedPropertyRowAccent(obj.LayerMask != 1u);

                    EditorUi.EndPropertyGrid();
                }

                EditorUi.EndSection();
            }

            // Kind-specific properties
            if (obj.Kind == LevelObjectKind.Sprite && EditorUi.BeginSection("ObjSprite", EditorIcons.Image, "Sprite Settings", defaultOpen: true))
            {
                if (EditorUi.BeginPropertyGrid("ObjSpriteGrid"))
                {
                    if (EditorUi.PropertyVec2("Sprite Size", ref obj.SpriteSize, out bool cSz, 0.05f, 1f, 0.01f, 100f))
                    {
                        structChanged = true;
                    }

                    commit |= cSz;

                    if (EditorUi.PropertyVec2("Sprite Pivot", ref obj.SpritePivot, out bool cPv, 0.01f, 0.5f, 0f, 1f))
                    {
                        structChanged = true;
                    }

                    commit |= cPv;

                    int bb = (int)obj.SpriteBillboard;
                    if (EditorUi.PropertyCombo("Billboard", ref bb, s_billboardNames))
                    {
                        obj.SpriteBillboard = (SpriteBillboardMode)bb;
                        structChanged = true;
                        commit = true;
                    }

                    int bl = (int)obj.SpriteBlend;
                    if (EditorUi.PropertyCombo("Blend Mode", ref bl, s_spriteBlendNames))
                    {
                        obj.SpriteBlend = (SpriteBlendMode)bl;
                        structChanged = true;
                        commit = true;
                    }

                    int dm = (int)obj.SpriteDrawMode;
                    if (EditorUi.PropertyCombo("Draw Mode", ref dm, s_spriteDrawNames))
                    {
                        obj.SpriteDrawMode = (SpriteDrawMode)dm;
                        structChanged = true;
                        commit = true;
                    }

                    EditorUi.EndPropertyGrid();
                }

                EditorUi.EndSection();
            }
            else if (obj.Kind == LevelObjectKind.PointLight && EditorUi.BeginSection("ObjLight", EditorIcons.Lightbulb, "Point Light", defaultOpen: true))
            {
                if (EditorUi.BeginPropertyGrid("ObjLightGrid"))
                {
                    if (EditorUi.PropertyFloat("Radius", ref obj.LightRadius, out bool cLr, 0.1f, 0.1f, 100f, "%.2f"))
                    {
                        structChanged = true;
                    }

                    commit |= cLr;

                    if (EditorUi.PropertyFloat("Intensity", ref obj.LightIntensity, out bool cLi, 0.05f, 0f, 25f, "%.2f"))
                    {
                        structChanged = true;
                    }

                    commit |= cLi;

                    EditorUi.EndPropertyGrid();
                }

                EditorUi.EndSection();
            }
            else if (obj.Kind == LevelObjectKind.Camera && EditorUi.BeginSection("ObjCamera", EditorIcons.Camera, "Camera", defaultOpen: true))
            {
                if (EditorUi.BeginPropertyGrid("ObjCameraGrid"))
                {
                    int proj = (int)obj.CameraProjection;
                    if (EditorUi.PropertyCombo("Projection", ref proj, s_camProjNames))
                    {
                        obj.CameraProjection = (CameraProjection)proj;
                        commit = true;
                    }

                    bool isOrthoCam = obj.CameraProjection == CameraProjection.Orthographic;
                    string fovOrthoLabel = isOrthoCam ? "Ortho Height" : "FOV (Deg)";
                    float fovOrthoMin = isOrthoCam ? 0.5f : 1f;
                    float fovOrthoMax = isOrthoCam ? 500f : 170f;
                    if (EditorUi.PropertyFloat(fovOrthoLabel, ref obj.CameraFovOrOrtho, out bool cFov, 0.5f, fovOrthoMin, fovOrthoMax, "%.1f"))
                    {
                        doc.IsDirty = true;
                    }

                    commit |= cFov;

                    float nearMin = isOrthoCam ? -500f : 0.01f;
                    float nearMax = isOrthoCam ? 500f : 100f;
                    if (EditorUi.PropertyFloat("Near", ref obj.CameraNear, out bool cNear, 0.05f, nearMin, nearMax, "%.2f"))
                    {
                        doc.IsDirty = true;
                    }

                    commit |= cNear;

                    if (EditorUi.PropertyFloat("Far", ref obj.CameraFar, out bool cFar, 1f, 1f, 5000f, "%.1f"))
                    {
                        doc.IsDirty = true;
                    }

                    commit |= cFar;

                    if (EditorUi.PropertyInt("Depth Order", ref obj.CameraDepthOrder, out bool cOrd))
                    {
                        commit = true;
                    }

                    commit |= cOrd;

                    EditorUi.EndPropertyGrid();
                }

                EditorUi.EndSection();
            }
            else if (obj.Kind == LevelObjectKind.Text && EditorUi.BeginSection("ObjText", EditorIcons.Type, "Text Settings", defaultOpen: true))
            {
                if (EditorUi.BeginPropertyGrid("ObjTextGrid"))
                {
                    if (EditorUi.PropertyText("Text Content", ref obj.TextContent, out bool cTxt))
                    {
                        structChanged = true;
                    }

                    commit |= cTxt;

                    if (EditorUi.PropertyFloat("Text Scale", ref obj.TextScale, out bool cTs, 0.002f, 0.001f, 5f, "%.3f"))
                    {
                        structChanged = true;
                    }

                    commit |= cTs;

                    int ah = (int)obj.TextAlignH;
                    if (EditorUi.PropertyCombo("Align H", ref ah, s_alignHNames))
                    {
                        obj.TextAlignH = (TextAlignmentH)ah;
                        structChanged = true;
                        commit = true;
                    }

                    int av = (int)obj.TextAlignV;
                    if (EditorUi.PropertyCombo("Align V", ref av, s_alignVNames))
                    {
                        obj.TextAlignV = (TextAlignmentV)av;
                        structChanged = true;
                        commit = true;
                    }

                    EditorUi.EndPropertyGrid();
                }

                EditorUi.EndSection();
            }
            else if (obj.Kind == LevelObjectKind.Tilemap && EditorUi.BeginSection("ObjTilemap", EditorIcons.Map, "Tilemap Settings", defaultOpen: true))
            {
                if (EditorUi.BeginPropertyGrid("ObjTilemapGrid"))
                {
                    if (obj.TilemapPixelsPerUnit <= 0f || !float.IsFinite(obj.TilemapPixelsPerUnit))
                    {
                        obj.TilemapPixelsPerUnit = 16f;
                    }

                    if (EditorUi.PropertyFloat("Pixels / Unit", ref obj.TilemapPixelsPerUnit, out bool cPpu, 0.5f, 1f, 512f, "%.1f", "Pixels per world unit when converting tile cells to world coordinates"))
                    {
                        obj.TilemapPixelsPerUnit = Math.Clamp(float.IsFinite(obj.TilemapPixelsPerUnit) ? obj.TilemapPixelsPerUnit : 16f, 1f, 512f);
                        doc.IsDirty = true;
                    }

                    if (cPpu)
                    {
                        obj.TilemapPixelsPerUnit = Math.Clamp(float.IsFinite(obj.TilemapPixelsPerUnit) ? obj.TilemapPixelsPerUnit : 16f, 1f, 512f);
                        structChanged = true;
                        commit = true;
                    }

                    int lvlIdx = Math.Clamp(obj.TilemapLevelIndex, 0, 1024);
                    if (EditorUi.PropertyDragInt("LDtk Level Index", ref lvlIdx, out bool cLvlIdx, 1f, 0, 1024, "Zero-based level index inside multi-level .ldtk world files"))
                    {
                        obj.TilemapLevelIndex = Math.Clamp(lvlIdx, 0, 1024);
                        doc.IsDirty = true;
                    }

                    if (cLvlIdx)
                    {
                        obj.TilemapLevelIndex = Math.Clamp(lvlIdx, 0, 1024);
                        structChanged = true;
                        commit = true;
                    }

                    EditorUi.EndPropertyGrid();
                }

                ImGuiFieldHelpers.TextDisabledUnformatted("Add multiple Tilemap objects per level (each has its own transform, Z depth, and .ldtk/.tmj file).");
                EditorUi.EndSection();
            }
            else if (obj.Kind == LevelObjectKind.ParticleEmitter &&
                     EditorUi.BeginSection("ObjVfxPlayback", EditorIcons.Sparkles, "Live VFX Playback", defaultOpen: true))
            {
                DrawParticleEmitterPlaybackSection(ref world, slot, idx, in obj);
                EditorUi.EndSection();
            }

            doc.Objects[idx] = obj;
            if (parentChanged)
            {
                slot.SceneCollapsed = false;
                if (newParentIndex >= 0)
                {
                    slot.ObjectsSectionCollapsed = false;
                    ExpandObjectAncestors(sceneIdx, newParentIndex, includeSelf: true);
                }

                PruneCollapsedObjects(sceneIdx);
            }

            if (transformChanged && !structChanged)
            {
                doc.IsDirty = true;
                SyncObjectTransformLive(ref world, slot, idx);
            }

            if (structChanged)
            {
                doc.IsDirty = true;
                _sceneDirty = true;
            }

            if (commit)
            {
                doc.CommitUndo();
            }
        }
        finally
        {
            ImGui.PopID();
            ImGui.PopID();
        }
    }

    private void DrawObjectAssetPickerRows(
        in EngineWorld world,
        ref LevelObjectData obj,
        AssetBrowserPanel? assetBrowser,
        ref bool structChanged,
        ref bool commit,
        ref LevelInspectorAction pendingAction)
    {
        string currentAsset = obj.AssetName.Length > 0 ? obj.AssetName.ToString() : string.Empty;
        string trimmedAsset = string.IsNullOrWhiteSpace(currentAsset) ? string.Empty : currentAsset.Trim();
        int assetsRev = assetBrowser?.Revision ?? 0;

        switch (obj.Kind)
        {
            case LevelObjectKind.GltfModel:
            {
                IReadOnlyList<AssetPickerOption>? options = assetBrowser?.ModelPickerOptions;
                ResolveCanonicalKeyStatus(
                    trimmedAsset,
                    options,
                    isBuiltIn: PreviewStageAssets.IsBuiltInModelKey(trimmedAsset),
                    isLoadedInWorld: trimmedAsset.Length > 0 && world.Assets.GltfByName.Capacity > 0 &&
                                     AssetSystem.FindGltf(in world.Assets, StringId.Hash(trimmedAsset)).IsValid,
                    out AssetPickerValueStatus status,
                    out int matchedIdx,
                    out string? customBadge);

                AssetPickerResult res = EditorUi.AssetPickerCombo(
                    id: "ObjModelAsset",
                    rowLabel: "3D Model",
                    currentValue: currentAsset,
                    options: options,
                    emptyDisplayLabel: "(None / Preview Box)",
                    emptyListHint: "No .glb or .gltf models found in raw_assets/",
                    rowTooltip: "Canonical packed 3D model key (raw_assets/<bundle>/... .glb/.gltf)",
                    missingTooltip: $"Missing 3D model key '{trimmedAsset}'.\nValue is preserved; pick a project model or (None / Preview Box) to replace it.",
                    customIcon: EditorIcons.Cuboid,
                    customBadge: customBadge,
                    statusOverride: status,
                    matchedIndexOverride: matchedIdx);

                if (res.Changed)
                {
                    obj.AssetName = FixedString256.From(res.NewValue);
                    structChanged = true;
                    commit = true;
                }

                if (TryAcceptInspectorAssetDrop(AssetCategory.Models3D, requireRig2D: false, requireImage2D: false, assetBrowser, out string droppedModel, out _))
                {
                    obj.AssetName = FixedString256.From(droppedModel);
                    structChanged = true;
                    commit = true;
                }

                break;
            }

            case LevelObjectKind.Sprite:
            {
                IReadOnlyList<AssetPickerOption>? options = assetBrowser?.AllSpritePickerOptions;
                bool loadedInWorld = trimmedAsset.Length > 0 &&
                    ((world.Assets.SpriteRegionByName.Capacity > 0 && AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash(trimmedAsset), out _)) ||
                     (world.Assets.TextureByName.Capacity > 0 && AssetSystem.FindTexture(in world.Assets, StringId.Hash(trimmedAsset)).IsValid));
                ResolveCanonicalKeyStatus(
                    trimmedAsset,
                    options,
                    isBuiltIn: PreviewStageAssets.IsBuiltInTextureKey(trimmedAsset),
                    isLoadedInWorld: loadedInWorld,
                    out AssetPickerValueStatus status,
                    out int matchedIdx,
                    out string? customBadge);

                AssetPickerResult res = EditorUi.AssetPickerCombo(
                    id: "ObjSpriteAsset",
                    rowLabel: "Sprite / Texture",
                    currentValue: currentAsset,
                    options: options,
                    emptyDisplayLabel: "(None / White Quad)",
                    emptyListHint: "No 2D sprites found in raw_assets/",
                    rowTooltip: "Canonical sprite region key (Atlased / 9-Slice) or standalone texture key",
                    missingTooltip: $"Missing sprite or texture key '{trimmedAsset}'.\nValue is preserved; pick a sprite or (None / White Quad) to replace it.",
                    customIcon: EditorIcons.Image,
                    customBadge: customBadge,
                    statusOverride: status,
                    matchedIndexOverride: matchedIdx);

                if (res.Changed)
                {
                    obj.AssetName = FixedString256.From(res.NewValue);
                    if (assetBrowser != null &&
                        (uint)res.MatchedOptionIndex < (uint)assetBrowser.AllSpriteAssets.Count &&
                        assetBrowser.AllSpriteAssets[res.MatchedOptionIndex].IsStandaloneTexture &&
                        obj.SpriteDrawMode != SpriteDrawMode.Simple)
                    {
                        obj.SpriteDrawMode = SpriteDrawMode.Simple;
                    }

                    structChanged = true;
                    commit = true;
                }

                if (TryAcceptInspectorAssetDrop(AssetCategory.Art2D, requireRig2D: false, requireImage2D: true, assetBrowser, out string droppedSprite, out bool droppedStandalone))
                {
                    obj.AssetName = FixedString256.From(droppedSprite);
                    if (droppedStandalone && obj.SpriteDrawMode != SpriteDrawMode.Simple)
                    {
                        obj.SpriteDrawMode = SpriteDrawMode.Simple;
                    }

                    structChanged = true;
                    commit = true;
                }

                break;
            }

            case LevelObjectKind.Rig2D:
            {
                IReadOnlyList<AssetPickerOption>? options = assetBrowser?.Rig2DPickerOptions;
                bool loadedInWorld = trimmedAsset.Length > 0 &&
                    world.Rigs.Assets != null &&
                    world.Rigs.MaxAssets > 0 &&
                    Rig2DSystem.FindAsset(in world.Rigs, StringId.Hash(trimmedAsset)).IsValid;
                ResolveCanonicalKeyStatus(
                    trimmedAsset,
                    options,
                    isBuiltIn: false,
                    isLoadedInWorld: loadedInWorld,
                    out AssetPickerValueStatus status,
                    out int matchedIdx,
                    out string? customBadge);

                AssetPickerResult res = EditorUi.AssetPickerCombo(
                    id: "ObjRig2DAsset",
                    rowLabel: "Rig2D Asset",
                    currentValue: currentAsset,
                    options: options,
                    emptyDisplayLabel: "(None)",
                    emptyListHint: "No .rig2d.json files found in raw_assets/",
                    rowTooltip: "Canonical Rig2D key compiled from raw_assets/<bundle>/... .rig2d.json",
                    missingTooltip: $"Missing Rig2D key '{trimmedAsset}'.\nValue is preserved; pick a project Rig2D or (None) to replace it.",
                    customIcon: EditorIcons.Bone,
                    customBadge: customBadge,
                    statusOverride: status,
                    matchedIndexOverride: matchedIdx);

                if (res.Changed)
                {
                    obj.AssetName = FixedString256.From(res.NewValue);
                    structChanged = true;
                    commit = true;
                }

                if (TryAcceptInspectorAssetDrop(AssetCategory.Art2D, requireRig2D: true, requireImage2D: false, assetBrowser, out string droppedRig, out _))
                {
                    obj.AssetName = FixedString256.From(droppedRig);
                    structChanged = true;
                    commit = true;
                }

                // Rig2D SecondaryAssetName: initial animation clip or skin from loaded Rig2DAssetData
                IReadOnlyList<AssetPickerOption> secondaryOptions = GetRig2DSecondaryOptions(
                    in world,
                    obj.AssetName.Length > 0 ? obj.AssetName.ToString() : string.Empty,
                    out bool rigLoaded);
                string currentSec = obj.SecondaryAssetName.Length > 0 ? obj.SecondaryAssetName.ToString() : string.Empty;
                string trimmedSec = string.IsNullOrWhiteSpace(currentSec) ? string.Empty : currentSec.Trim();
                string secMissingTip = rigLoaded
                    ? $"Clip or skin '{trimmedSec}' was not found on loaded Rig2D '{obj.AssetName}'.\nValue is preserved; pick an available clip/skin or (Default Pose / Skin)."
                    : $"Rig2D '{obj.AssetName}' is not loaded; cannot verify clip or skin '{trimmedSec}'.\nValue is preserved cleanly.";

                AssetPickerResult secRes = EditorUi.AssetPickerCombo(
                    id: "ObjRig2DSecondary",
                    rowLabel: "Clip / Skin",
                    currentValue: currentSec,
                    options: secondaryOptions,
                    emptyDisplayLabel: "(Default Pose / Skin)",
                    emptyListHint: rigLoaded ? "No named clips or skins on this Rig2D" : "Select a valid Rig2D asset first",
                    rowTooltip: "Initial Rig2D animation clip or skin name (LevelData evaluates clips before skins)",
                    missingTooltip: secMissingTip);

                if (secRes.Changed)
                {
                    obj.SecondaryAssetName = FixedString256.From(secRes.NewValue);
                    structChanged = true;
                    commit = true;
                }

                break;
            }

            case LevelObjectKind.ParticleEmitter:
            {
                IReadOnlyList<ProjectAssetItem>? vfxAssets = assetBrowser?.VfxAssets;
                VfxPresetResolution vfxRes = ResolveVfxPreset(currentAsset, vfxAssets, assetsRev);

                AssetPickerValueStatus pickerStatus;
                int matchedIdx = vfxRes.MatchedAssetIndex;
                string? customIcon = EditorIcons.Sparkles;
                string? customBadge = "External";
                string valueTip;
                string missingTip = $"Missing or invalid VFX preset: '{trimmedAsset}'.\nPath is preserved; pick a .vfx.json preset or (None / Default) to replace it.";

                if (vfxRes.Kind == LookPresetResolutionKind.None)
                {
                    pickerStatus = AssetPickerValueStatus.None;
                    valueTip = "Using default inline particle emitter settings.";
                }
                else if (vfxRes.Kind == LookPresetResolutionKind.ProjectAsset)
                {
                    pickerStatus = AssetPickerValueStatus.MatchedOption;
                    valueTip = $"VFX preset: '{vfxRes.DisplayLabel}'";
                }
                else if (vfxRes.Kind == LookPresetResolutionKind.ExternalResolved)
                {
                    pickerStatus = AssetPickerValueStatus.ResolvedCustom;
                    valueTip = $"Project VFX preset (outside assets/): '{vfxRes.DisplayLabel}'";
                }
                else if (!trimmedAsset.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase) &&
                         (PreviewStageAssets.IsBuiltInTextureKey(trimmedAsset) ||
                          (world.Assets.SpriteRegionByName.Capacity > 0 && AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash(trimmedAsset), out _)) ||
                          (world.Assets.TextureByName.Capacity > 0 && AssetSystem.FindTexture(in world.Assets, StringId.Hash(trimmedAsset)).IsValid)))
                {
                    pickerStatus = AssetPickerValueStatus.ResolvedCustom;
                    customIcon = EditorIcons.Image;
                    customBadge = "Sprite/Tex";
                    valueTip = $"Inline particle texture/region: '{trimmedAsset}' (select a .vfx.json preset for full emitter authoring).";
                }
                else
                {
                    pickerStatus = AssetPickerValueStatus.MissingOrInvalid;
                    valueTip = missingTip;
                }

                string openVfxTip = vfxRes.Kind switch
                {
                    LookPresetResolutionKind.ProjectAsset => $"Open '{vfxRes.DisplayLabel}' in VFX & Look-Dev workspace",
                    LookPresetResolutionKind.ExternalResolved => $"Open '{vfxRes.DisplayLabel}' in VFX & Look-Dev workspace",
                    LookPresetResolutionKind.MissingOrInvalid => $"Cannot open in VFX: '{vfxRes.DisplayLabel}' could not be resolved to an existing .vfx.json file.",
                    _ => "Select a .vfx.json preset to open it in VFX & Look-Dev.",
                };

                AssetPickerResult res = EditorUi.AssetPickerCombo(
                    id: "ObjVfxAsset",
                    rowLabel: "VFX Preset",
                    currentValue: currentAsset,
                    options: assetBrowser?.VfxPickerOptions,
                    emptyDisplayLabel: "(None / Default)",
                    emptyListHint: "No .vfx.json files found in assets/",
                    rowTooltip: "Particle emitter preset (.vfx.json) relative to project root",
                    valueTooltip: valueTip,
                    missingTooltip: missingTip,
                    customIcon: customIcon,
                    customBadge: customBadge,
                    statusOverride: pickerStatus,
                    matchedIndexOverride: matchedIdx,
                    displayLabelOverride: vfxRes.DisplayLabel,
                    caseSensitiveMatch: false,
                    actionButton: new AssetPickerActionButton(
                        id: "OpenVfxPreset",
                        icon: EditorIcons.Sparkles,
                        fullLabel: "Open in VFX",
                        shortLabel: "VFX",
                        tooltip: openVfxTip,
                        enabled: vfxRes.CanOpenInVfx));

                if (res.Changed)
                {
                    obj.AssetName = FixedString256.From(NormalizeLookRelativePath(res.NewValue));
                    InvalidateVfxResolutionCache();
                    vfxRes = ResolveVfxPreset(obj.AssetName.ToString(), vfxAssets, assetsRev);
                    structChanged = true;
                    commit = true;
                }

                if (TryAcceptInspectorAssetDrop(AssetCategory.Vfx, requireRig2D: false, requireImage2D: false, assetBrowser, out string droppedVfx, out _))
                {
                    obj.AssetName = FixedString256.From(NormalizeLookRelativePath(droppedVfx));
                    InvalidateVfxResolutionCache();
                    vfxRes = ResolveVfxPreset(obj.AssetName.ToString(), vfxAssets, assetsRev);
                    structChanged = true;
                    commit = true;
                }

                if (res.ActionClicked && vfxRes.CanOpenInVfx)
                {
                    pendingAction = new LevelInspectorAction(LevelInspectorActionKind.OpenVfxPreset, vfxRes.ResolvedFullPath);
                }

                break;
            }

            case LevelObjectKind.Text:
            {
                IReadOnlyList<AssetPickerOption>? options = assetBrowser?.FontPickerOptions;
                bool loadedInWorld = trimmedAsset.Length > 0 &&
                    world.Assets.FontByName.Capacity > 0 &&
                    AssetSystem.FindFont(in world.Assets, StringId.Hash(trimmedAsset)).IsValid;
                ResolveCanonicalKeyStatus(
                    trimmedAsset,
                    options,
                    isBuiltIn: PreviewStageAssets.IsBuiltInFontKey(trimmedAsset),
                    isLoadedInWorld: loadedInWorld,
                    out AssetPickerValueStatus status,
                    out int matchedIdx,
                    out string? customBadge);

                AssetPickerResult res = EditorUi.AssetPickerCombo(
                    id: "ObjFontAsset",
                    rowLabel: "Font",
                    currentValue: currentAsset,
                    options: options,
                    emptyDisplayLabel: "(None / Default Font)",
                    emptyListHint: "No .ttf fonts found in raw_assets/",
                    rowTooltip: "Canonical SDF font key from raw_assets/<bundle>/... .ttf (or pack.json font name)",
                    missingTooltip: $"Missing font key '{trimmedAsset}'.\nValue is preserved; pick a project .ttf font or (None / Default Font) to replace it.",
                    customIcon: EditorIcons.Type,
                    customBadge: customBadge,
                    statusOverride: status,
                    matchedIndexOverride: matchedIdx);

                if (res.Changed)
                {
                    obj.AssetName = FixedString256.From(res.NewValue);
                    structChanged = true;
                    commit = true;
                }

                if (TryAcceptInspectorAssetDrop(AssetCategory.Fonts, requireRig2D: false, requireImage2D: false, assetBrowser, out string droppedFont, out _))
                {
                    obj.AssetName = FixedString256.From(droppedFont);
                    structChanged = true;
                    commit = true;
                }

                break;
            }

            case LevelObjectKind.Tilemap:
            {
                IReadOnlyList<ProjectAssetItem>? tilemapAssets = assetBrowser?.TilemapAssets;
                TilemapAssetResolution tileRes = ResolveTilemapAsset(currentAsset, tilemapAssets, assetsRev);
                AssetPickerValueStatus pickerStatus = tileRes.Kind switch
                {
                    LookPresetResolutionKind.ProjectAsset => AssetPickerValueStatus.MatchedOption,
                    LookPresetResolutionKind.ExternalResolved => AssetPickerValueStatus.ResolvedCustom,
                    LookPresetResolutionKind.MissingOrInvalid => AssetPickerValueStatus.MissingOrInvalid,
                    _ => AssetPickerValueStatus.None,
                };

                string valueTip = tileRes.Kind switch
                {
                    LookPresetResolutionKind.ProjectAsset => $"Tilemap: '{tileRes.DisplayLabel}'",
                    LookPresetResolutionKind.ExternalResolved => $"Project tilemap (outside assets/): '{tileRes.DisplayLabel}'",
                    _ => "No tilemap file assigned.",
                };

                AssetPickerResult res = EditorUi.AssetPickerCombo(
                    id: "ObjTilemapAsset",
                    rowLabel: "Tilemap File",
                    currentValue: currentAsset,
                    options: assetBrowser?.TilemapPickerOptions,
                    emptyDisplayLabel: "(None)",
                    emptyListHint: "No .ldtk, .ldtkl, or .tmj tilemaps found in assets/",
                    rowTooltip: "Project-relative path to .ldtk, .ldtkl, or .tmj tilemap file",
                    valueTooltip: valueTip,
                    missingTooltip: $"Missing or invalid tilemap file: '{trimmedAsset}'.\nPath is preserved; pick a tilemap or (None) to replace it.",
                    customIcon: EditorIcons.Map,
                    customBadge: "External",
                    statusOverride: pickerStatus,
                    matchedIndexOverride: tileRes.MatchedAssetIndex,
                    displayLabelOverride: tileRes.DisplayLabel,
                    caseSensitiveMatch: false);

                if (res.Changed)
                {
                    obj.AssetName = FixedString256.From(NormalizeLookRelativePath(res.NewValue));
                    InvalidateTilemapResolutionCache();
                    structChanged = true;
                    commit = true;
                }

                if (TryAcceptInspectorAssetDrop(AssetCategory.Tilemaps, requireRig2D: false, requireImage2D: false, assetBrowser, out string droppedTilemap, out _))
                {
                    obj.AssetName = FixedString256.From(NormalizeLookRelativePath(droppedTilemap));
                    InvalidateTilemapResolutionCache();
                    structChanged = true;
                    commit = true;
                }

                break;
            }
        }
    }

    private void DrawParticleEmitterPlaybackSection(
        ref EngineWorld world,
        LevelSceneSlot slot,
        int objectIndex,
        in LevelObjectData obj)
    {
        EntityId ent = (uint)objectIndex < (uint)slot.ObjectEntities.Count
            ? slot.ObjectEntities[objectIndex]
            : EntityId.Invalid;

        int emitterCount = 0;
        int activeParticles = 0;
        if (ent.IsValid && world.Particles.Emitters != null)
        {
            for (int e = 0; e < world.Particles.EmitterCapacity; e++)
            {
                if (world.Particles.EmitterAlive[e] != 0 &&
                    world.Particles.Emitters[e].FollowEntity == ent)
                {
                    emitterCount++;
                    activeParticles += world.Particles.Emitters[e].ActiveParticleCount;
                }
            }
        }

        float scale = EditorTheme.ActiveScale;
        float btnH = MathF.Round(23f * scale);

        ImGuiFieldHelpers.TextDisabledUnformatted(
            $"{emitterCount} layer{(emitterCount == 1 ? string.Empty : "s")} · {activeParticles} active particle{(activeParticles == 1 ? string.Empty : "s")}{(_vfxPreviewPaused ? " · Paused" : string.Empty)}");

        if (EditorUi.ToolbarButton(
            "LvVfxPlayPause",
            _vfxPreviewPaused ? EditorIcons.Play : EditorIcons.Pause,
            _vfxPreviewPaused ? "Play" : "Pause",
            _vfxPreviewPaused ? "Resume live particle simulation in Level Viewport" : "Pause particle simulation in Level Viewport",
            fill: _vfxPreviewPaused ? EditorTheme.SelectionBg : null,
            height: btnH))
        {
            _vfxPreviewPaused = !_vfxPreviewPaused;
        }

        ImGui.SameLine(0f, 4f);
        if (EditorUi.ToolbarButton(
            "LvVfxStep",
            EditorIcons.StepForward,
            "1/60s",
            "Pause and advance particle simulation by one 1/60s frame",
            height: btnH))
        {
            _vfxPreviewPaused = true;
            _vfxPendingStepFrame = true;
        }

        ImGui.SameLine(0f, 4f);
        string? vfxAssetKey = obj.AssetName.Length > 0 ? obj.AssetName.ToString() : null;
        if (!string.IsNullOrEmpty(vfxAssetKey) &&
            vfxAssetKey.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            RefreshSelectedVfxShaderNamesCache(vfxAssetKey);
        }
        else
        {
            _cachedVfxShaderErrorPath = string.Empty;
            _cachedVfxShaderErrorWriteTicks = long.MinValue;
            _cachedVfxLayerShaderNames.Clear();
            _cachedVfxLayerInitialBursts.Clear();
        }

        if (EditorUi.ToolbarButton(
            "LvVfxRestart",
            EditorIcons.Restart,
            "Restart",
            "Reset & respawn particles for this emitter object",
            height: btnH))
        {
            if (slot.ObjectVfxInstances.TryGetValue(objectIndex, out (VfxCompoundInstance Instance, int[] InitialBursts) vfxRec) &&
                vfxRec.Instance.Count > 0 &&
                world.Particles.Emitters != null)
            {
                for (int l = 0; l < vfxRec.Instance.Count; l++)
                {
                    EmitterHandle handle = vfxRec.Instance.GetEmitter(l);
                    ParticleEmitterData* emPtr = ParticleSystem.TryGetEmitter(in world.Particles, handle);
                    if (emPtr == null)
                    {
                        continue;
                    }

                    uint seed = emPtr->Seed != 0u ? emPtr->Seed : (uint)(l + 1);
                    int burst = (emPtr->Enabled != 0 && l < vfxRec.InitialBursts.Length) ? vfxRec.InitialBursts[l] : 0;
                    ParticleSystem.ResetEmitterState(ref world.Particles, handle, seed, burst);
                }
            }
            else if (ent.IsValid && world.Particles.Emitters != null && emitterCount > 0)
            {
                int matchedIdx = 0;
                for (int e = 0; e < world.Particles.EmitterCapacity; e++)
                {
                    if (world.Particles.EmitterAlive[e] != 0 &&
                        world.Particles.Emitters[e].FollowEntity == ent)
                    {
                        ref readonly ParticleEmitterData em = ref world.Particles.Emitters[e];
                        EmitterHandle handle = em.Handle;
                        uint seed = em.Seed != 0u
                            ? em.Seed
                            : (uint)(e + 1);
                        int burst = (em.Enabled != 0 && matchedIdx < _cachedVfxLayerInitialBursts.Count)
                            ? _cachedVfxLayerInitialBursts[matchedIdx]
                            : 0;
                        ParticleSystem.ResetEmitterState(ref world.Particles, handle, seed, burst);
                        matchedIdx++;
                    }
                }
            }
            else
            {
                _sceneDirty = true;
            }
        }

        ImGui.SameLine(0f, 4f);
        if (EditorUi.ToolbarButton(
            "LvVfxBurst",
            EditorIcons.Zap,
            "Burst",
            "Emit an immediate burst on all emitter layers of this object",
            enabled: ent.IsValid && emitterCount > 0,
            height: btnH))
        {
            if (slot.ObjectVfxInstances.TryGetValue(objectIndex, out (VfxCompoundInstance Instance, int[] InitialBursts) vfxRec) &&
                vfxRec.Instance.Count > 0 &&
                world.Particles.Emitters != null)
            {
                for (int l = 0; l < vfxRec.Instance.Count; l++)
                {
                    EmitterHandle handle = vfxRec.Instance.GetEmitter(l);
                    ParticleEmitterData* emPtr = ParticleSystem.TryGetEmitter(in world.Particles, handle);
                    if (emPtr == null || emPtr->Enabled == 0)
                    {
                        continue;
                    }

                    int configuredBurst = l < vfxRec.InitialBursts.Length ? vfxRec.InitialBursts[l] : 0;
                    if (configuredBurst <= 0 && emPtr->BurstCount > 0 && emPtr->Bursts[0].Count > 0)
                    {
                        configuredBurst = emPtr->Bursts[0].Count;
                    }

                    int burstCount = configuredBurst > 0 ? configuredBurst : 24;
                    ParticleSystem.Burst(ref world.Particles, handle, burstCount);
                }
            }
            else if (ent.IsValid && world.Particles.Emitters != null)
            {
                int matchedIdx = 0;
                for (int e = 0; e < world.Particles.EmitterCapacity; e++)
                {
                    if (world.Particles.EmitterAlive[e] != 0 &&
                        world.Particles.Emitters[e].FollowEntity == ent)
                    {
                        ref readonly ParticleEmitterData em = ref world.Particles.Emitters[e];
                        int layerIdx = matchedIdx++;
                        if (em.Enabled == 0)
                        {
                            continue;
                        }

                        int configuredBurst = layerIdx < _cachedVfxLayerInitialBursts.Count
                            ? _cachedVfxLayerInitialBursts[layerIdx]
                            : 0;
                        if (configuredBurst <= 0 && em.BurstCount > 0 && em.Bursts[0].Count > 0)
                        {
                            configuredBurst = em.Bursts[0].Count;
                        }

                        int burstCount = configuredBurst > 0 ? configuredBurst : 24;
                        ParticleSystem.Burst(ref world.Particles, em.Handle, burstCount);
                    }
                }
            }
        }

        ImGui.Dummy(new Vector2(0f, 3f));

        float timeScale = _vfxPreviewTimeScale;
        float resetBtnW = EditorUi.MeasureToolbarButtonWidth(EditorIcons.RotateCcw, "1x");
        float sliderW = MathF.Max(80f, ImGui.GetContentRegionAvail().X - resetBtnW - 6f);
        ImGui.SetNextItemWidth(sliderW);
        if (ImGui.SliderFloat("##LvVfxTimeScale", ref timeScale, 0.05f, 2.0f, "Time Scale: %.2fx", ImGuiSliderFlags.ClampOnInput))
        {
            _vfxPreviewTimeScale = Math.Clamp(float.IsFinite(timeScale) ? timeScale : 1.0f, 0.05f, 2.0f);
        }

        ImGui.SameLine(0f, 6f);
        if (EditorUi.ToolbarButton("LvVfxResetScale", EditorIcons.RotateCcw, "1x", "Reset preview time scale to 1.0x", height: ImGui.GetFrameHeight()))
        {
            _vfxPreviewTimeScale = 1.0f;
        }

        if (_stageAssets != null && _cachedVfxLayerShaderNames.Count > 0)
        {
            for (int s = 0; s < _cachedVfxLayerShaderNames.Count; s++)
            {
                string shaderName = _cachedVfxLayerShaderNames[s];
                if (_stageAssets.TryGetParticleShaderCompileError(shaderName, out string compileErr))
                {
                    DrawInlineShaderCompileErrorBadge("Particle", shaderName, compileErr);
                }
            }
        }
    }

    private void RefreshSelectedVfxShaderNamesCache(string vfxAssetKey)
    {
        string? fullPath = PreviewStageAssets.ResolveAssetFilePath(_projectRoot, vfxAssetKey);
        if (string.IsNullOrEmpty(fullPath))
        {
            _cachedVfxShaderErrorPath = string.Empty;
            _cachedVfxShaderErrorWriteTicks = long.MinValue;
            _cachedVfxLayerShaderNames.Clear();
            _cachedVfxLayerInitialBursts.Clear();
            return;
        }

        long writeTicks = 0L;
        try
        {
            writeTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;
        }
        catch
        {
            writeTicks = -1L;
        }

        if (string.Equals(_cachedVfxShaderErrorPath, fullPath, s_pathComparison) &&
            _cachedVfxShaderErrorWriteTicks == writeTicks)
        {
            return;
        }

        _cachedVfxShaderErrorPath = fullPath;
        _cachedVfxShaderErrorWriteTicks = writeTicks;
        _cachedVfxLayerShaderNames.Clear();
        _cachedVfxLayerInitialBursts.Clear();

        if (!VfxDataSystem.TryLoadCompoundFromFile(fullPath, out VfxCompoundData compound, out _))
        {
            return;
        }

        for (int i = 0; i < compound.LayerCount; i++)
        {
            VfxLayerData layer = compound.GetLayer(i);
            _cachedVfxLayerInitialBursts.Add((layer.Enabled != 0 && layer.Preset.Enabled != 0) ? layer.Preset.InitialBurst : 0);

            if (layer.Preset.CustomShaderName.Length > 0)
            {
                string name = layer.Preset.CustomShaderName.ToString();
                if (!_cachedVfxLayerShaderNames.Contains(name))
                {
                    _cachedVfxLayerShaderNames.Add(name);
                }
            }
        }
    }

    private static void DrawInlineShaderCompileErrorBadge(string kindLabel, string shaderKey, string errorMessage)
    {
        ImGui.Dummy(new Vector2(0f, 3f));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(EditorTheme.DangerFill.X, EditorTheme.DangerFill.Y, EditorTheme.DangerFill.Z, 0.22f));
        ImGui.PushStyleColor(ImGuiCol.Border, EditorTheme.Danger);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 6f));
        if (ImGui.BeginChild($"##ShaderErr_{kindLabel}_{shaderKey}", new Vector2(0f, 0f), ImGuiChildFlags.Borders | ImGuiChildFlags.AutoResizeY))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Danger);
            bool bold = EditorUi.PushSemiBold(12.0f);
            ImGui.TextUnformatted($"{EditorIcons.AlertTriangle} {kindLabel} Shader Error: {shaderKey}");
            EditorUi.PopFont(bold);
            ImGui.PushTextWrapPos(0f);
            ImGui.TextUnformatted(errorMessage);
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor();
            ImGuiFieldHelpers.TextDisabledUnformatted("Using built-in fallback shader until fixed.");
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
    }

    private static void ResolveCanonicalKeyStatus(
        string trimmedKey,
        IReadOnlyList<AssetPickerOption>? options,
        bool isBuiltIn,
        bool isLoadedInWorld,
        out AssetPickerValueStatus status,
        out int matchedIndex,
        out string? customBadge)
    {
        matchedIndex = -1;
        customBadge = null;

        if (trimmedKey.Length == 0)
        {
            status = AssetPickerValueStatus.None;
            return;
        }

        if (options != null)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].Value, trimmedKey, StringComparison.Ordinal))
                {
                    matchedIndex = i;
                    status = AssetPickerValueStatus.MatchedOption;
                    return;
                }
            }
        }

        if (isBuiltIn)
        {
            status = AssetPickerValueStatus.ResolvedCustom;
            customBadge = "Built-in";
            return;
        }

        if (isLoadedInWorld)
        {
            status = AssetPickerValueStatus.ResolvedCustom;
            customBadge = "Loaded";
            return;
        }

        status = AssetPickerValueStatus.MissingOrInvalid;
    }

    private void DrawColliderInspector(int sceneIdx, int idx)
    {
        ImGui.PushID((int)LevelSelectionKind.Collider);
        ImGui.PushID(idx);
        try
        {
            LevelDocument doc = _scenes[sceneIdx].Doc;
            LevelColliderData col = doc.Colliders[idx];
            bool commit = false;

            string colTitle = col.Name.Length > 0 ? col.Name.ToString() : $"Collider_{idx}";
            EditorUi.DrawInspectorHeader(EditorIcons.SquareDashed, EditorTheme.KindCollider, colTitle, col.Kind.ToString(), EditorTheme.KindCollider, $"Collider #{idx}");

            if (EditorUi.BeginPropertyGrid("ColliderGrid", 98f))
            {
                if (EditorUi.PropertyText("Name", ref col.Name, out bool cName))
                {
                    col.Id = col.Name.ToStringId();
                    doc.IsDirty = true;
                }

                commit |= cName;

                int kindIdx = (int)col.Kind;
                if (EditorUi.PropertyCombo("Shape Kind", ref kindIdx, s_colliderKindNames))
                {
                    col.Kind = (LevelColliderKind)kindIdx;
                    doc.IsDirty = true;
                    commit = true;
                }

                if (EditorUi.PropertyVec3("Center", ref col.Center, out bool cCenter, 0.05f, 0f))
                {
                    doc.IsDirty = true;
                }

                commit |= cCenter;

                if (col.Kind is LevelColliderKind.Box3D or LevelColliderKind.Box2D)
                {
                    if (EditorUi.PropertyVec3("Half Extents", ref col.HalfExtents, out bool cHe, 0.02f, 0.5f, 0.01f, 500f))
                    {
                        doc.IsDirty = true;
                    }

                    commit |= cHe;
                }
                else
                {
                    if (EditorUi.PropertyFloat("Radius", ref col.Radius, out bool cRad, 0.02f, 0.05f, 500f, "%.2f"))
                    {
                        doc.IsDirty = true;
                    }

                    commit |= cRad;
                }

                if (EditorUi.PropertyLayerMask("Layer Mask", ref col.LayerMask, out bool maskCommitted))
                {
                    doc.IsDirty = true;
                }

                commit |= maskCommitted;

                if (EditorUi.PropertyByteBool("Is Trigger", ref col.IsTrigger))
                {
                    doc.IsDirty = true;
                    commit = true;
                }

                EditorUi.EndPropertyGrid();
            }

            doc.Colliders[idx] = col;
            if (commit)
            {
                doc.CommitUndo();
            }
        }
        finally
        {
            ImGui.PopID();
            ImGui.PopID();
        }
    }

    private void FlushPendingPluginMarkerUndo(bool forceCommit)
    {
        if (_pendingPluginMarkerUndoScene < 0)
        {
            return;
        }

        if (!forceCommit && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            return;
        }

        int sceneIdx = _pendingPluginMarkerUndoScene;
        _pendingPluginMarkerUndoScene = -1;
        _pendingPluginMarkerUndoMarkerIndex = -1;

        if ((uint)sceneIdx < (uint)_scenes.Count)
        {
            _scenes[sceneIdx].Doc.CommitUndo();
        }
    }

    private void DrawMarkerInspector(int sceneIdx, int idx, AssetBrowserPanel? assetBrowser)
    {
        ImGui.PushID((int)LevelSelectionKind.Marker);
        ImGui.PushID(idx);
        try
        {
            LevelDocument doc = _scenes[sceneIdx].Doc;
            LevelMarkerData mk = doc.Markers[idx];
            bool commit = false;

            string mkTitle = mk.Name.Length > 0 ? mk.Name.ToString() : $"Marker_{idx}";
            string mkKind = mk.KindText.Length > 0 ? mk.KindText.ToString() : "Marker";
            EditorUi.DrawInspectorHeader(EditorIcons.MapPin, EditorTheme.KindMarker, mkTitle, mkKind, EditorTheme.KindMarker, $"Marker #{idx}");

            if (EditorUi.BeginPropertyGrid("MarkerGrid", 98f))
            {
                if (EditorUi.PropertyText("Name", ref mk.Name, out bool cName))
                {
                    mk.Id = mk.Name.ToStringId();
                    doc.IsDirty = true;
                }

                commit |= cName;

                if (EditorUi.PropertyText("Marker Kind", ref mk.KindText, out bool cKind))
                {
                    mk.Kind = mk.KindText.ToStringId();
                    doc.IsDirty = true;
                }

                commit |= cKind;

                if (EditorUi.PropertyVec3("Position", ref mk.Position, out bool cPos, 0.05f, 0f))
                {
                    doc.IsDirty = true;
                }

                commit |= cPos;
                DrawModifiedPropertyRowAccent(!IsNearVec3(mk.Position, Vec3.Zero));

                if (EditorUi.PropertyVec3("Rotation", ref mk.RotationEulerDeg, out bool cRot, 0.5f, 0f, format: "%.1f"))
                {
                    doc.IsDirty = true;
                }

                commit |= cRot;
                DrawModifiedPropertyRowAccent(!IsNearVec3(mk.RotationEulerDeg, Vec3.Zero));

                if (EditorUi.PropertyVec3("Scale", ref mk.Scale, out bool cScl, 0.02f, 1f, 0.01f, 100f))
                {
                    doc.IsDirty = true;
                }

                commit |= cScl;
                DrawModifiedPropertyRowAccent(!IsNearVec3(mk.Scale, Vec3.One));

                EditorUi.EndPropertyGrid();
            }

            doc.Markers[idx] = mk;
            ImGui.Dummy(new Vector2(0f, 4f));

            // Tier 2 C# Plugin Marker Inspector takes priority over Tier 1 .bschema.json Marker Inspector
            string activeKindText = mk.KindText.Length > 0 ? mk.KindText.ToString() : string.Empty;
            bool drewCustomMarkerInspector = false;

            if (!string.IsNullOrEmpty(activeKindText) &&
                _pluginHost != null &&
                _pluginHost.HasMarkerInspector(activeKindText) &&
                _pluginContextProvider != null)
            {
                EditorPluginContext pluginCtx = _pluginContextProvider();
                var markerCtx = new EditorMarkerInspectorContext(
                    sceneIndex: sceneIdx,
                    markerIndex: idx,
                    marker: in mk,
                    editor: pluginCtx,
                    getPropertyCount: () => (uint)idx < (uint)doc.Markers.Count ? doc.Markers[idx].PropertyCount : 0,
                    getPropertyAt: localIdx =>
                    {
                        LevelMarkerData curMk = doc.Markers[idx];
                        return doc.Properties[curMk.PropertyStart + localIdx];
                    },
                    setPropertyAt: (localIdx, propVal) =>
                    {
                        LevelMarkerData curMk = doc.Markers[idx];
                        doc.Properties[curMk.PropertyStart + localIdx] = propVal;
                        doc.IsDirty = true;
                    },
                    addProperty: propVal =>
                    {
                        doc.AddMarkerProperty(idx, propVal);
                        doc.IsDirty = true;
                    },
                    removePropertyAt: localIdx =>
                    {
                        doc.RemoveMarkerProperty(idx, localIdx);
                        doc.IsDirty = true;
                    });

                if (_pluginHost.TryDrawMarkerInspector(markerCtx, out bool pluginModified, _lastConsoleLog))
                {
                    drewCustomMarkerInspector = true;
                    if (pluginModified)
                    {
                        doc.IsDirty = true;
                        if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
                        {
                            _pendingPluginMarkerUndoScene = sceneIdx;
                            _pendingPluginMarkerUndoMarkerIndex = idx;
                        }
                        else
                        {
                            commit = true;
                        }
                    }
                }
            }

            if (!drewCustomMarkerInspector &&
                !string.IsNullOrEmpty(activeKindText) &&
                _schemaRegistry != null &&
                _schemaRegistry.HasMarkerSchema(activeKindText))
            {
                if (_schemaRegistry.TryDrawMarkerInspector(
                        doc,
                        idx,
                        out bool schemaModified,
                        out bool schemaCommitUndo,
                        assetBrowser?.Items,
                        _lastConsoleLog))
                {
                    drewCustomMarkerInspector = true;
                    if (schemaModified)
                    {
                        doc.IsDirty = true;
                    }

                    if (schemaCommitUndo)
                    {
                        commit = true;
                    }
                }
            }

            mk = doc.Markers[idx];
            string rawPropsTitle = drewCustomMarkerInspector
                ? $"Raw Properties ({mk.PropertyCount})"
                : $"Custom Properties ({mk.PropertyCount})";
            if (EditorUi.BeginSection("MarkerProps", EditorIcons.SlidersHorizontal, rawPropsTitle, defaultOpen: !drewCustomMarkerInspector))
            {
                if (EditorUi.ToolbarButton("AddMarkerProp", EditorIcons.Plus, "Add Property", "Add custom typed property to marker", height: 22f))
                {
                    doc.AddMarkerProperty(idx, new LevelPropertyData
                    {
                        Key = StringId.Hash($"prop_{mk.PropertyCount}"),
                        KeyText = FixedString64.From($"prop_{mk.PropertyCount}"),
                        Kind = LevelPropertyKind.Float,
                        FloatValue = 1f,
                    });
                    doc.CommitUndo();
                    EditorUi.EndSection();
                    return;
                }

                ImGui.Dummy(new Vector2(0f, 2f));

                mk = doc.Markers[idx];
                for (int p = 0; p < mk.PropertyCount; p++)
                {
                    int absIdx = mk.PropertyStart + p;
                    if ((uint)absIdx >= (uint)doc.Properties.Count)
                    {
                        break;
                    }

                    LevelPropertyData prop = doc.Properties[absIdx];
                    ImGui.PushID(p);
                    try
                    {
                        ImGui.SetNextItemWidth(92f);
                        if (ImGuiFieldHelpers.InputFixed64("##Key", ref prop.KeyText))
                        {
                            prop.Key = prop.KeyText.ToStringId();
                            doc.IsDirty = true;
                        }

                        commit |= ImGui.IsItemDeactivatedAfterEdit();

                        ImGui.SameLine(0f, 4f);
                        ImGui.SetNextItemWidth(68f);
                        int pk = (int)prop.Kind;
                        if (ImGui.Combo("##Kind", ref pk, s_propertyKindNames, s_propertyKindNames.Length))
                        {
                            prop.Kind = (LevelPropertyKind)pk;
                            doc.IsDirty = true;
                            commit = true;
                        }

                        ImGui.SameLine(0f, 4f);
                        float valW = MathF.Max(60f, ImGui.GetContentRegionAvail().X - 28f);
                        ImGui.SetNextItemWidth(valW);
                        if (prop.Kind == LevelPropertyKind.Float)
                        {
                            if (EditorUi.NumericDragFloat("##Val", ref prop.FloatValue, out bool cVal, 0.05f))
                            {
                                doc.IsDirty = true;
                            }

                            commit |= cVal;
                        }
                        else if (prop.Kind == LevelPropertyKind.Int)
                        {
                            if (EditorUi.NumericDragInt("##Val", ref prop.IntValue, out bool cVal, 1f))
                            {
                                prop.FloatValue = prop.IntValue;
                                doc.IsDirty = true;
                            }

                            commit |= cVal;
                        }
                        else if (prop.Kind == LevelPropertyKind.Bool)
                        {
                            bool b = prop.IntValue != 0;
                            if (ImGui.Checkbox("##Val", ref b))
                            {
                                prop.IntValue = b ? 1 : 0;
                                prop.FloatValue = prop.IntValue;
                                doc.IsDirty = true;
                                commit = true;
                            }
                        }
                        else
                        {
                            if (ImGuiFieldHelpers.InputFixed256("##Val", ref prop.StringValue))
                            {
                                doc.IsDirty = true;
                            }

                            commit |= ImGui.IsItemDeactivatedAfterEdit();
                        }

                        doc.Properties[absIdx] = prop;

                        ImGui.SameLine(0f, 4f);
                        if (EditorUi.ToolbarButton("DelProp", EditorIcons.Close, null, "Remove property", height: ImGui.GetFrameHeight()))
                        {
                            doc.RemoveMarkerProperty(idx, p);
                            doc.CommitUndo();
                            EditorUi.EndSection();
                            return;
                        }
                    }
                    finally
                    {
                        ImGui.PopID();
                    }
                }

                EditorUi.EndSection();
            }

            if (commit)
            {
                doc.CommitUndo();
            }
        }
        finally
        {
            ImGui.PopID();
            ImGui.PopID();
        }
    }

    public void DrawModals(EditorConsoleLog log)
    {
        DrawImportTilemapModal(log);
    }

    private void DrawImportTilemapModal(EditorConsoleLog log)
    {
        int frame = ImGui.GetFrameCount();
        if (_importModalDrawnFrame == frame)
        {
            return;
        }

        _importModalDrawnFrame = frame;

        if (_openImportModal)
        {
            ImGui.OpenPopup(EditorIcons.Map + "  Import LDtk / Tiled Tilemap###ImportTilemapModal");
            _openImportModal = false;
        }

        ImGuiViewportPtr vp = ImGui.GetMainViewport();
        Vector2 center = vp.Pos + vp.Size * 0.5f;
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        if (ImGui.BeginPopupModal(EditorIcons.Map + "  Import LDtk / Tiled Tilemap###ImportTilemapModal", ImGuiWindowFlags.AlwaysAutoResize))
        {
            bool bold = EditorUi.PushSemiBold();
            ImGui.TextUnformatted($"Target scene: {ActiveScene.Doc.DisplayName}");
            EditorUi.PopFont(bold);
            ImGuiFieldHelpers.TextDisabledUnformatted("Enter path to an .ldtk, .ldtkl, or Tiled .tmj file:");
            ImGui.SetNextItemWidth(460f);
            bool mono = EditorUi.PushMono();
            ImGui.InputText("##TilemapPath", ref _importTilemapPath, 260);
            EditorUi.PopFont(mono);

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            if (EditorUi.ToolbarButton(
                "ImpTileOk",
                EditorIcons.Download,
                "Import Tilemap",
                fill: EditorTheme.AccentSoftBg,
                hover: EditorTheme.AccentSoftHover,
                active: EditorTheme.AccentPrimary,
                height: 28f))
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
            if (EditorUi.ToolbarButton("ImpTileCancel", EditorIcons.Close, "Cancel", height: 28f))
            {
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private static string GetObjectKindIcon(LevelObjectKind kind) => kind switch
    {
        LevelObjectKind.GltfModel => EditorIcons.Cuboid,
        LevelObjectKind.Sprite => EditorIcons.Image,
        LevelObjectKind.Rig2D => EditorIcons.Bone,
        LevelObjectKind.ParticleEmitter => EditorIcons.Sparkles,
        LevelObjectKind.PointLight => EditorIcons.Lightbulb,
        LevelObjectKind.Camera => EditorIcons.Camera,
        LevelObjectKind.Text => EditorIcons.Type,
        LevelObjectKind.Tilemap => EditorIcons.Map,
        _ => EditorIcons.Box,
    };

    private static Vector4 GetObjectKindColor(LevelObjectKind kind) => kind switch
    {
        LevelObjectKind.GltfModel => EditorTheme.KindModel3D,
        LevelObjectKind.Sprite => EditorTheme.KindSprite2D,
        LevelObjectKind.Rig2D => EditorTheme.KindRig2D,
        LevelObjectKind.ParticleEmitter => EditorTheme.KindVfx,
        LevelObjectKind.PointLight => EditorTheme.KindLight,
        LevelObjectKind.Camera => EditorTheme.KindCamera,
        LevelObjectKind.Text => EditorTheme.KindText,
        LevelObjectKind.Tilemap => EditorTheme.KindCamera,
        _ => EditorTheme.TextSecondary,
    };

    internal void MigrateLegacyHeaderTilemap(int sceneIndex)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return;
        }

        LevelDocument doc = _scenes[sceneIndex].Doc;
        if (string.IsNullOrWhiteSpace(doc.TilemapPath))
        {
            return;
        }

        string legacyPath = ToProjectRelativeOrRawPath(doc.TilemapPath, _projectRoot);
        string name = Path.GetFileNameWithoutExtension(legacyPath);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "Tilemap";
        }

        LevelObjectData obj = LevelObjectData.Default;
        obj.Id = StringId.Hash($"{name}_{doc.Objects.Count}");
        obj.Name = FixedString64.From(name);
        obj.Kind = LevelObjectKind.Tilemap;
        obj.AssetName = FixedString256.From(legacyPath);
        obj.Position = Vec3.Zero;
        obj.TilemapPixelsPerUnit = 16f;
        obj.TilemapLevelIndex = 0;

        doc.Objects.Add(obj);
        doc.TilemapPath = string.Empty;
        _scenes[sceneIndex].SceneCollapsed = false;
        _scenes[sceneIndex].ObjectsSectionCollapsed = false;
        UpdateHierarchyAllExpandedFlag();
        SetSelection(sceneIndex, LevelSelectionKind.Object, doc.Objects.Count - 1);
        doc.CommitUndo();
        _sceneDirty = true;
    }

    private static string ToProjectRelativeOrRawPath(string path, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return path.Replace('\\', '/');
        }

        try
        {
            string fullRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullPath = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(fullRoot, path));
            StringComparison cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, cmp))
            {
                return Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
            }
        }
        catch
        {
        }

        return path.Replace('\\', '/');
    }

    private static void SpawnTilemapPreviewChildren(
        ref EngineWorld world,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        string projectRoot,
        SceneId runtimeScene,
        EntityId parentEntity,
        in LevelObjectData obj,
        byte effectiveVisible,
        out bool hasBounds,
        out Vec3 localMin,
        out Vec3 localMax)
    {
        const long MaxTilemapFileBytes = 16L * 1024L * 1024L;
        const int MaxPreviewTiles = 256;
        uint layerMask = obj.LayerMask != 0u ? obj.LayerMask : 1u;
        int spawnedPreviewCount = 0;
        hasBounds = false;
        localMin = Vec3.Zero;
        localMax = Vec3.Zero;

        if (obj.AssetName.Length > 0)
        {
            string rawAsset = obj.AssetName.ToString();
            string? resolved = PreviewStageAssets.ResolveAssetFilePath(projectRoot, rawAsset);
            if (resolved != null)
            {
                try
                {
                    var fi = new FileInfo(resolved);
                    if (fi.Exists && fi.Length > 0 && fi.Length <= MaxTilemapFileBytes)
                    {
                        byte[] bytes = File.ReadAllBytes(resolved);
                        bool isLdtk = resolved.EndsWith(".ldtk", StringComparison.OrdinalIgnoreCase) ||
                                      resolved.EndsWith(".ldtkl", StringComparison.OrdinalIgnoreCase);
                        nuint cap = (nuint)Math.Max(512 * 1024, bytes.Length * 12 + 131072);
                        LinearArena arena = LinearArena.Create(cap, StringId.Hash("TilemapPreview").Value);
                        try
                        {
                            TilemapImportOptions opts = TilemapImportOptions.Default;
                            opts.PixelsPerUnit = obj.TilemapPixelsPerUnit > 0f && float.IsFinite(obj.TilemapPixelsPerUnit)
                                ? obj.TilemapPixelsPerUnit
                                : 16f;
                            opts.LevelIndex = Math.Max(0, obj.TilemapLevelIndex);

                            bool loaded = isLdtk
                                ? LdtkImporter.TryLoadFromBytes(bytes, ref arena, in opts, out ImportedTilemapData map, out _)
                                : TiledImporter.TryLoadFromBytes(bytes, ref arena, in opts, out map, out _);
                            if (loaded)
                            {
                                float tileWorld = map.HasCollision != 0
                                    ? map.Collision.TileSize.ToFloat()
                                    : (map.TilePixelSize > 0 && opts.PixelsPerUnit > 0f ? map.TilePixelSize / opts.PixelsPerUnit : 1f);
                                if (tileWorld <= 0.01f)
                                {
                                    tileWorld = 1f;
                                }

                                if (map.VisualTiles != null && map.VisualTileCount > 0)
                                {
                                    int limit = Math.Min(map.VisualTileCount, MaxPreviewTiles);
                                    for (int i = 0; i < limit; i++)
                                    {
                                        TileVisualCellData cell = map.VisualTiles[i];
                                        ColorF tint = new(
                                            (0.32f + (cell.TileId % 5) * 0.12f) * obj.Color.R,
                                            0.58f * obj.Color.G,
                                            0.72f * obj.Color.B,
                                            obj.Color.A);
                                        Vec3 localPos = new Vec3((cell.CellX + 0.5f) * tileWorld, (cell.CellY + 0.5f) * tileWorld, -cell.LayerIndex * 0.1f);
                                        Vec3 localScale = new Vec3(tileWorld * 0.96f, tileWorld * 0.96f, tileWorld * 0.5f);
                                        SpawnPreviewTileBox(
                                            ref world,
                                            ref alloc,
                                            stageAssets,
                                            runtimeScene,
                                            parentEntity,
                                            localPos,
                                            localScale,
                                            tint,
                                            layerMask,
                                            effectiveVisible,
                                            obj.CastShadow);
                                        AccumulateLocalBoxBounds(localPos, localScale, ref hasBounds, ref localMin, ref localMax);
                                        spawnedPreviewCount++;
                                    }
                                }
                                else if (map.HasCollision != 0 && map.Collision.Cells != null)
                                {
                                    for (int y = 0; y < map.GridHeight && spawnedPreviewCount < MaxPreviewTiles; y++)
                                    {
                                        for (int x = 0; x < map.GridWidth && spawnedPreviewCount < MaxPreviewTiles; x++)
                                        {
                                            TileCellKind tt = map.Collision.Cells[y * map.Collision.Width + x];
                                            if (tt == TileCellKind.Empty)
                                            {
                                                continue;
                                            }

                                            ColorF baseCol = tt == TileCellKind.OneWayPlatform
                                                ? new ColorF(0.45f, 0.85f, 0.55f, 1f)
                                                : new ColorF(0.42f, 0.50f, 0.62f, 1f);
                                            ColorF tint = new(baseCol.R * obj.Color.R, baseCol.G * obj.Color.G, baseCol.B * obj.Color.B, obj.Color.A);
                                            Vec3 localPos = new Vec3((x + 0.5f) * tileWorld, (y + 0.5f) * tileWorld, 0f);
                                            Vec3 localScale = new Vec3(tileWorld * 0.96f, tileWorld * 0.96f, tileWorld * 0.5f);
                                            SpawnPreviewTileBox(
                                                ref world,
                                                ref alloc,
                                                stageAssets,
                                                runtimeScene,
                                                parentEntity,
                                                localPos,
                                                localScale,
                                                tint,
                                                layerMask,
                                                effectiveVisible,
                                                obj.CastShadow);
                                            AccumulateLocalBoxBounds(localPos, localScale, ref hasBounds, ref localMin, ref localMax);
                                            spawnedPreviewCount++;
                                        }
                                    }
                                }
                            }
                        }
                        finally
                        {
                            arena.Dispose();
                        }
                    }
                }
                catch
                {
                }
            }
        }

        if (spawnedPreviewCount == 0)
        {
            Vec3 fallbackPos = Vec3.Zero;
            Vec3 fallbackScale = new Vec3(2.0f, 2.0f, 0.08f);
            SpawnPreviewTileBox(
                ref world,
                ref alloc,
                stageAssets,
                runtimeScene,
                parentEntity,
                fallbackPos,
                fallbackScale,
                new ColorF(0.34f * obj.Color.R, 0.78f * obj.Color.G, 0.76f * obj.Color.B, obj.Color.A),
                layerMask,
                effectiveVisible,
                castShadow: 0);
            AccumulateLocalBoxBounds(fallbackPos, fallbackScale, ref hasBounds, ref localMin, ref localMax);
        }
    }

    private static void AccumulateLocalBoxBounds(Vec3 localPos, Vec3 localScale, ref bool hasBounds, ref Vec3 localMin, ref Vec3 localMax)
    {
        Vec3 half = new Vec3(MathF.Abs(localScale.X) * 0.5f, MathF.Abs(localScale.Y) * 0.5f, MathF.Abs(localScale.Z) * 0.5f);
        Vec3 boxMin = localPos - half;
        Vec3 boxMax = localPos + half;
        if (!hasBounds)
        {
            localMin = boxMin;
            localMax = boxMax;
            hasBounds = true;
        }
        else
        {
            localMin = Vec3.Min(localMin, boxMin);
            localMax = Vec3.Max(localMax, boxMax);
        }
    }

    private static void ComputeTransformedAabb(
        in Mat4 worldMat,
        Vec3 localMin,
        Vec3 localMax,
        float minHalfExtent,
        out Vec3 worldMin,
        out Vec3 worldMax)
    {
        Vec3 c0 = Mat4.TransformPoint(in worldMat, new Vec3(localMin.X, localMin.Y, localMin.Z));
        worldMin = c0;
        worldMax = c0;

        for (int corner = 1; corner < 8; corner++)
        {
            Vec3 p = new Vec3(
                (corner & 1) != 0 ? localMax.X : localMin.X,
                (corner & 2) != 0 ? localMax.Y : localMin.Y,
                (corner & 4) != 0 ? localMax.Z : localMin.Z);
            Vec3 wp = Mat4.TransformPoint(in worldMat, p);
            worldMin = Vec3.Min(worldMin, wp);
            worldMax = Vec3.Max(worldMax, wp);
        }

        Vec3 center = (worldMin + worldMax) * 0.5f;
        Vec3 half = (worldMax - worldMin) * 0.5f;
        half = new Vec3(
            Math.Max(minHalfExtent, half.X),
            Math.Max(minHalfExtent, half.Y),
            Math.Max(minHalfExtent, half.Z));
        worldMin = center - half;
        worldMax = center + half;
    }

    private static void SpawnPreviewTileBox(
        ref EngineWorld world,
        ref EngineAllocators alloc,
        PreviewStageAssets stageAssets,
        SceneId runtimeScene,
        EntityId parentEntity,
        Vec3 localPos,
        Vec3 localScale,
        ColorF color,
        uint layerMask,
        byte visible,
        byte castShadow)
    {
        int meshBefore = world.RenderComponents.MeshRendererCount;
        EntityId tileEnt = GltfLoader.Instantiate(
            ref world,
            ref alloc.Scratch,
            stageAssets.BoxGltf,
            localPos,
            Quat.Identity,
            localScale,
            runtimeScene,
            color,
            layerMask);
        if (tileEnt.IsValid)
        {
            TransformSystem.SetParent(ref world.Transforms, tileEnt, parentEntity);
            for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
            {
                world.RenderComponents.MeshRenderers[m].Visible = visible;
                world.RenderComponents.MeshRenderers[m].CastShadow = castShadow;
            }
        }
    }

    public static bool TryComputeSpriteLocalBounds(in LevelObjectData obj, out Vec3 localMin, out Vec3 localMax)
    {
        float sx = (float.IsFinite(obj.SpriteSize.X) && obj.SpriteSize.X > 0f) ? obj.SpriteSize.X : 1f;
        float sy = (float.IsFinite(obj.SpriteSize.Y) && obj.SpriteSize.Y > 0f) ? obj.SpriteSize.Y : 1f;
        float px = float.IsFinite(obj.SpritePivot.X) ? obj.SpritePivot.X : 0.5f;
        float py = float.IsFinite(obj.SpritePivot.Y) ? obj.SpritePivot.Y : 0.5f;
        localMin = new Vec3(-px * sx, -py * sy, 0f);
        localMax = new Vec3((1f - px) * sx, (1f - py) * sy, 0f);
        return true;
    }

    public static bool TryComputeRig2DLocalBounds(
        in EngineWorld world,
        in LevelObjectData obj,
        out Vec3 localMin,
        out Vec3 localMax,
        out bool isFlat2D)
    {
        if (obj.AssetName.Length > 0 && world.Rigs.Assets != null && world.Rigs.MaxAssets > 0)
        {
            Rig2DAssetHandle handle = Rig2DSystem.FindAsset(in world.Rigs, obj.AssetName.ToStringId());
            Rig2DAssetData* asset = Rig2DSystem.TryGetAsset(in world.Rigs, handle);
            if (asset != null)
            {
                float invPpu = (float.IsFinite(asset->PixelsPerUnit) && asset->PixelsPerUnit > 1e-5f) ? (1f / asset->PixelsPerUnit) : 0.01f;
                float bw = (float.IsFinite(asset->BoundsSize.X) && asset->BoundsSize.X > 1e-3f) ? asset->BoundsSize.X : 256f;
                float bh = (float.IsFinite(asset->BoundsSize.Y) && asset->BoundsSize.Y > 1e-3f) ? asset->BoundsSize.Y : 256f;
                float ox = float.IsFinite(asset->OriginOffset.X) ? asset->OriginOffset.X : 0f;
                float oy = float.IsFinite(asset->OriginOffset.Y) ? asset->OriginOffset.Y : 0f;
                localMin = new Vec3((-bw * 0.5f - ox) * invPpu, -oy * invPpu, 0f);
                localMax = new Vec3((bw * 0.5f - ox) * invPpu, (bh - oy) * invPpu, 0f);
                isFlat2D = true;
                return true;
            }
        }

        // Unloaded Rig2D fallback matching the 0.8 x 1.4 x 0.15 placeholder box
        localMin = new Vec3(-0.4f, -0.7f, -0.075f);
        localMax = new Vec3(0.4f, 0.7f, 0.075f);
        isFlat2D = false;
        return true;
    }

    private static bool TryResolveObjectLocalBounds(
        in EngineWorld world,
        LevelSceneSlot slot,
        int idx,
        in LevelObjectData obj,
        out Vec3 localMin,
        out Vec3 localMax,
        out bool isFlat2D)
    {
        switch (obj.Kind)
        {
            case LevelObjectKind.Sprite:
                isFlat2D = true;
                return TryComputeSpriteLocalBounds(in obj, out localMin, out localMax);

            case LevelObjectKind.Rig2D:
                return TryComputeRig2DLocalBounds(in world, in obj, out localMin, out localMax, out isFlat2D);

            case LevelObjectKind.Tilemap:
                if ((uint)idx < (uint)slot.ObjectLocalBounds.Count && slot.ObjectLocalBounds[idx].HasBounds)
                {
                    (_, localMin, localMax) = slot.ObjectLocalBounds[idx];
                    isFlat2D = false;
                    return true;
                }

                break;

            case LevelObjectKind.Camera:
                localMin = new Vec3(-0.38f, -0.25f, -0.45f);
                localMax = new Vec3(0.38f, 0.25f, 0.45f);
                isFlat2D = false;
                return true;
        }

        localMin = Vec3.Zero;
        localMax = Vec3.Zero;
        isFlat2D = false;
        return false;
    }

    internal void FocusSelected(in EngineWorld world)
    {
        Vec3 target = Vec3.Zero;
        float focusSpanX = 2.0f;
        float focusSpanY = 2.0f;
        bool hasExplicitOrthoHeight = false;
        float explicitOrthoHeight = Default2DOrthoHeight;

        LevelSceneSlot slot = SelectedScene;
        LevelDocument doc = slot.Doc;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex < (uint)doc.Objects.Count)
        {
            LevelObjectData obj = doc.Objects[_selectionIndex];
            target = GetObjectWorldPos(in world, slot, _selectionIndex, obj.Position);

            if (Is2DMode)
            {
                if (obj.Kind == LevelObjectKind.Camera && obj.CameraProjection == CameraProjection.Orthographic)
                {
                    float camH = (float.IsFinite(obj.CameraFovOrOrtho) && obj.CameraFovOrOrtho > 1e-4f) ? obj.CameraFovOrOrtho : 10f;
                    hasExplicitOrthoHeight = true;
                    explicitOrthoHeight = camH * 1.35f;
                }
                else if (TryResolveObjectLocalBounds(in world, slot, _selectionIndex, in obj, out Vec3 lMin, out Vec3 lMax, out _))
                {
                    Mat4 worldMat = GetObjectWorldMatrix(in world, slot, _selectionIndex, in obj);
                    ComputeTransformedAabb(in worldMat, lMin, lMax, minHalfExtent: 0.05f, out Vec3 wMin, out Vec3 wMax);
                    target = (wMin + wMax) * 0.5f;
                    focusSpanX = MathF.Max(0.25f, wMax.X - wMin.X);
                    focusSpanY = MathF.Max(0.25f, wMax.Y - wMin.Y);
                }
                else
                {
                    focusSpanX = MathF.Max(0.5f, MathF.Abs(obj.Scale.X));
                    focusSpanY = MathF.Max(0.5f, MathF.Abs(obj.Scale.Y));
                }
            }
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex < (uint)doc.Colliders.Count)
        {
            LevelColliderData col = doc.Colliders[_selectionIndex];
            target = col.Center;
            if (col.Kind is LevelColliderKind.Sphere3D or LevelColliderKind.Circle2D)
            {
                float d = MathF.Max(0.5f, MathF.Abs(col.Radius) * 2f);
                focusSpanX = d;
                focusSpanY = d;
            }
            else
            {
                focusSpanX = MathF.Max(0.5f, MathF.Abs(col.HalfExtents.X) * 2f);
                focusSpanY = MathF.Max(0.5f, MathF.Abs(col.HalfExtents.Y) * 2f);
            }
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex < (uint)doc.Markers.Count)
        {
            target = doc.Markers[_selectionIndex].Position;
            focusSpanX = 2.0f;
            focusSpanY = 2.0f;
        }
        else if (Is2DMode)
        {
            hasExplicitOrthoHeight = true;
            explicitOrthoHeight = Default2DOrthoHeight;
        }

        if (Is2DMode)
        {
            _cam2DCenter = new Vec2(target.X, target.Y);
            float desiredH = hasExplicitOrthoHeight
                ? explicitOrthoHeight
                : MathF.Max(focusSpanY * 2.0f, MathF.Max(focusSpanX * 1.25f, 4.0f));
            _cam2DOrthoHeight = Math.Clamp(desiredH, Min2DOrthoHeight, Max2DOrthoHeight);
            return;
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

        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _editorCamera);
        if (cam == null)
        {
            return;
        }

        if (_viewportMode == LevelViewportMode.View2D)
        {
            cam->Projection = CameraProjection.Orthographic;
            cam->OrthoHeight = Math.Clamp(_cam2DOrthoHeight, Min2DOrthoHeight, Max2DOrthoHeight);
            cam->NearPlane = Camera2DNear;
            cam->FarPlane = Camera2DFar;
            cam->Position = new Vec3(_cam2DCenter.X, _cam2DCenter.Y, Camera2DZ);
            cam->LookTarget = new Vec3(_cam2DCenter.X, _cam2DCenter.Y, Camera2DZ - 1f);
            cam->Up = Vec3.Up;
        }
        else
        {
            cam->Projection = CameraProjection.Perspective;
            cam->FovYDeg = 55f;
            cam->NearPlane = 0.1f;
            cam->FarPlane = 400f;
            cam->Position = _camPos;
            cam->LookTarget = _camPos + ComputeCameraForward();
            cam->Up = Vec3.Up;
        }
    }

    private void RefreshPointLightsLive(in EngineWorld world)
    {
        _levelLighting.PointLightPos0 = _baseLookLighting.PointLightPos0;
        _levelLighting.PointLightPos1 = _baseLookLighting.PointLightPos1;
        _levelLighting.PointLightPos2 = _baseLookLighting.PointLightPos2;
        _levelLighting.PointLightPos3 = _baseLookLighting.PointLightPos3;
        _levelLighting.PointLightColor0 = _baseLookLighting.PointLightColor0;
        _levelLighting.PointLightColor1 = _baseLookLighting.PointLightColor1;
        _levelLighting.PointLightColor2 = _baseLookLighting.PointLightColor2;
        _levelLighting.PointLightColor3 = _baseLookLighting.PointLightColor3;

        int lightSlot = 0;

        // Prioritize Active Scene point lights first
        if ((uint)_activeSceneIndex < (uint)_scenes.Count)
        {
            CollectScenePointLights(in world, _scenes[_activeSceneIndex], ref lightSlot);
        }

        // Fill remaining slots from other visible scenes in order
        for (int s = 0; s < _scenes.Count && lightSlot < 4; s++)
        {
            if (s == _activeSceneIndex)
            {
                continue;
            }

            CollectScenePointLights(in world, _scenes[s], ref lightSlot);
        }
    }

    private void CollectScenePointLights(in EngineWorld world, LevelSceneSlot sceneSlot, ref int lightSlot)
    {
        if (!sceneSlot.Visible)
        {
            return;
        }

        LevelDocument doc = sceneSlot.Doc;
        for (int i = 0; i < doc.Objects.Count && lightSlot < 4; i++)
        {
            LevelObjectData obj = doc.Objects[i];
            if (obj.Kind == LevelObjectKind.PointLight && IsObjectEffectivelyVisible(doc.Objects, i))
            {
                Vec3 pos = GetObjectWorldPos(in world, sceneSlot, i, obj.Position);
                _levelLighting.SetPointLight(lightSlot++, pos, Math.Max(0.1f, obj.LightRadius), obj.Color, Math.Max(0f, obj.LightIntensity));
            }
        }
    }

    internal Vec3 WorldDeltaToParentLocal(in EngineWorld world, int parentIndex, Vec3 worldDelta)
    {
        return WorldDeltaToParentLocal(in world, ActiveScene, parentIndex, worldDelta);
    }

    private static Vec3 WorldDeltaToParentLocal(in EngineWorld world, LevelSceneSlot slot, int parentIndex, Vec3 worldDelta)
    {
        if ((uint)parentIndex < (uint)slot.ObjectEntities.Count && slot.ObjectEntities[parentIndex].IsValid)
        {
            Mat4 parentWorld = TransformSystem.GetWorldMatrix(in world.Transforms, slot.ObjectEntities[parentIndex]);
            if (Mat4.TryInvert(in parentWorld, out Mat4 invParent))
            {
                return Mat4.TransformVector(in invParent, worldDelta);
            }
        }

        return worldDelta;
    }

    internal bool ApplyWorldTranslationDelta(ref EngineWorld world, int objectIndex, Vec3 worldDelta)
    {
        return ApplyWorldTranslationDelta(ref world, _activeSceneIndex, objectIndex, worldDelta);
    }

    internal bool ApplyWorldTranslationDelta(ref EngineWorld world, int sceneIndex, int objectIndex, Vec3 worldDelta)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        LevelDocument doc = slot.Doc;
        if ((uint)objectIndex >= (uint)doc.Objects.Count)
        {
            return false;
        }

        LevelObjectData obj = doc.Objects[objectIndex];
        if (obj.ParentIndex >= 0)
        {
            obj.Position += WorldDeltaToParentLocal(in world, slot, obj.ParentIndex, worldDelta);
        }
        else
        {
            obj.Position += worldDelta;
        }

        doc.Objects[objectIndex] = obj;
        doc.IsDirty = true;
        SyncObjectTransformLive(ref world, slot, objectIndex);
        return true;
    }

    internal bool TryGetObjectLocalBounds(int idx, out Vec3 min, out Vec3 max)
    {
        return TryGetObjectLocalBounds(_activeSceneIndex, idx, out min, out max);
    }

    internal bool TryGetObjectLocalBounds(int sceneIndex, int idx, out Vec3 min, out Vec3 max)
    {
        min = Vec3.Zero;
        max = Vec3.Zero;
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        if ((uint)idx >= (uint)slot.ObjectLocalBounds.Count || !slot.ObjectLocalBounds[idx].HasBounds)
        {
            return false;
        }

        min = slot.ObjectLocalBounds[idx].Min;
        max = slot.ObjectLocalBounds[idx].Max;
        return true;
    }

    internal Vec3 GetObjectWorldPosition(in EngineWorld world, int idx)
    {
        return GetObjectWorldPosition(in world, _activeSceneIndex, idx);
    }

    internal Vec3 GetObjectWorldPosition(in EngineWorld world, int sceneIndex, int idx)
    {
        if ((uint)sceneIndex >= (uint)_scenes.Count)
        {
            return Vec3.Zero;
        }

        LevelSceneSlot slot = _scenes[sceneIndex];
        Vec3 fallback = (uint)idx < (uint)slot.Doc.Objects.Count ? slot.Doc.Objects[idx].Position : Vec3.Zero;
        return GetObjectWorldPos(in world, slot, idx, fallback);
    }

    private static Mat4 GetObjectWorldMatrix(in EngineWorld world, LevelSceneSlot slot, int idx, in LevelObjectData obj)
    {
        if ((uint)idx < (uint)slot.ObjectEntities.Count && slot.ObjectEntities[idx].IsValid)
        {
            int d = TransformSystem.GetDenseIndex(in world.Transforms, slot.ObjectEntities[idx]);
            if (d >= 0)
            {
                return world.Transforms.WorldMatrix[d];
            }
        }

        return Mat4.CreateTRS(obj.Position, LevelDataSystem.EulerDegToQuat(obj.RotationEulerDeg), obj.Scale);
    }

    private static Vec3 GetObjectWorldPos(in EngineWorld world, LevelSceneSlot slot, int idx, Vec3 fallback)
    {
        if ((uint)idx < (uint)slot.ObjectEntities.Count && slot.ObjectEntities[idx].IsValid)
        {
            int d = TransformSystem.GetDenseIndex(in world.Transforms, slot.ObjectEntities[idx]);
            if (d >= 0)
            {
                return world.Transforms.WorldPosition[d];
            }
        }

        return fallback;
    }

    private void HideAllOwnedSceneVisuals(ref EngineWorld world)
    {
        for (int i = 0; i < world.RenderComponents.MeshRendererCount; i++)
        {
            if (IsOwnedLevelScene(world.RenderComponents.MeshRenderers[i].OwnerScene))
            {
                world.RenderComponents.MeshRenderers[i].Visible = 0;
            }
        }

        for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
        {
            if (IsOwnedLevelScene(world.RenderComponents.Sprites[i].OwnerScene))
            {
                world.RenderComponents.Sprites[i].Visible = 0;
            }
        }

        for (int i = 0; i < world.RenderComponents.TextCount; i++)
        {
            if (IsOwnedLevelScene(world.RenderComponents.Texts[i].OwnerScene))
            {
                world.RenderComponents.Texts[i].Visible = 0;
            }
        }

        for (int i = 0; i < world.Rigs.InstanceCount; i++)
        {
            if (IsOwnedLevelScene(world.Rigs.Instances[i].OwnerScene))
            {
                world.Rigs.Instances[i].Visible = 0;
            }
        }

        for (int i = 0; i < world.Particles.EmitterCapacity; i++)
        {
            if (world.Particles.EmitterAlive[i] != 0 && IsOwnedLevelScene(world.Particles.Emitters[i].OwnerScene))
            {
                world.Particles.Emitters[i].Enabled = 0;
            }
        }
    }

    private bool IsOwnedLevelScene(SceneId sceneId)
    {
        if (!sceneId.IsValid)
        {
            return false;
        }

        for (int s = 0; s < _scenes.Count; s++)
        {
            if (_scenes[s].RuntimeSceneId == sceneId)
            {
                return true;
            }
        }

        for (int i = 0; i < _pendingDestroyScenes.Count; i++)
        {
            if (_pendingDestroyScenes[i] == sceneId)
            {
                return true;
            }
        }

        return false;
    }

    internal void SetSceneSlotCursorForTest(uint nextIndex, uint generation)
    {
        _nextSceneSlotIndex = nextIndex;
        _sceneSlotGeneration = generation;
    }

    internal SceneId AllocateSceneSlotIdForTest()
    {
        return AllocateSceneSlotId();
    }

    private SceneId AllocateSceneSlotId()
    {
        const uint MinSlotIndex = 100u;
        int maxAttempts = _scenes.Count + _pendingDestroyScenes.Count + 2;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (_nextSceneSlotIndex > HandlePacking.IndexMask)
            {
                _nextSceneSlotIndex = MinSlotIndex;
                _sceneSlotGeneration = HandlePacking.NextGeneration(_sceneSlotGeneration);
            }

            uint idx = _nextSceneSlotIndex++;
            SceneId candidate = SceneId.Create(idx, _sceneSlotGeneration);
            if (!IsOwnedLevelScene(candidate))
            {
                return candidate;
            }
        }

        _nextSceneSlotIndex = MinSlotIndex;
        _sceneSlotGeneration = HandlePacking.NextGeneration(_sceneSlotGeneration);
        return SceneId.Create(_nextSceneSlotIndex++, _sceneSlotGeneration);
    }

    private static Quat ComposeObjectWorldRotation(IReadOnlyList<LevelObjectData> objects, int objectIndex)
    {
        int count = objects.Count;
        if ((uint)objectIndex >= (uint)count)
        {
            return Quat.Identity;
        }

        int parentIdx = objects[objectIndex].ParentIndex;
        if (parentIdx < 0)
        {
            return LevelDataSystem.EulerDegToQuat(objects[objectIndex].RotationEulerDeg).Normalized();
        }

        bool[] visited = new bool[count];
        var chain = new List<int>(8);
        int cur = objectIndex;
        while ((uint)cur < (uint)count && !visited[cur])
        {
            visited[cur] = true;
            chain.Add(cur);
            cur = objects[cur].ParentIndex;
        }

        Quat accum = Quat.Identity;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            Quat localRot = LevelDataSystem.EulerDegToQuat(objects[chain[i]].RotationEulerDeg);
            accum = Quat.Multiply(accum, localRot).Normalized();
        }

        return accum;
    }

    private static bool TryComposeWorldTransform(
        IReadOnlyList<LevelObjectData> objects,
        int objectIndex,
        out Vec3 worldPos,
        out Vec3 worldEulerDeg,
        out Vec3 worldScale)
    {
        worldPos = Vec3.Zero;
        worldEulerDeg = Vec3.Zero;
        worldScale = Vec3.One;

        int count = objects.Count;
        if ((uint)objectIndex >= (uint)count)
        {
            return false;
        }

        bool[] visited = new bool[count];
        var chain = new List<int>(8);
        int cur = objectIndex;
        while ((uint)cur < (uint)count && !visited[cur])
        {
            visited[cur] = true;
            chain.Add(cur);
            cur = objects[cur].ParentIndex;
        }

        if (chain.Count <= 1)
        {
            return false;
        }

        Mat4 worldMat = Mat4.Identity;
        Quat accumQuat = Quat.Identity;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            LevelObjectData node = objects[chain[i]];
            Quat localRot = LevelDataSystem.EulerDegToQuat(node.RotationEulerDeg);
            Mat4 localMat = Mat4.CreateTRS(node.Position, localRot, node.Scale);
            worldMat = Mat4.Multiply(in worldMat, in localMat);
            accumQuat = Quat.Multiply(accumQuat, localRot).Normalized();
        }

        worldPos = new Vec3(worldMat.C3.X, worldMat.C3.Y, worldMat.C3.Z);

        Vec3 c0 = new Vec3(worldMat.C0.X, worldMat.C0.Y, worldMat.C0.Z);
        Vec3 c1 = new Vec3(worldMat.C1.X, worldMat.C1.Y, worldMat.C1.Z);
        Vec3 c2 = new Vec3(worldMat.C2.X, worldMat.C2.Y, worldMat.C2.Z);

        float sx = c0.Length();
        float sy = c1.Length();
        float sz = c2.Length();

        float det = Vec3.Dot(c0, Vec3.Cross(c1, c2));
        if (det < 0f)
        {
            sx = -sx;
        }

        worldScale = new Vec3(sx, sy, sz);

        if (MathF.Abs(sx) < 1e-6f || MathF.Abs(sy) < 1e-6f || MathF.Abs(sz) < 1e-6f)
        {
            worldEulerDeg = LevelDataSystem.QuatToEulerDeg(accumQuat);
            return true;
        }

        Vec3 r0 = (c0 / sx).Normalized();
        Vec3 r1Raw = c1 / sy;
        Vec3 ortho1 = r1Raw - r0 * Vec3.Dot(r0, r1Raw);
        if (ortho1.LengthSq() < 1e-12f)
        {
            worldEulerDeg = LevelDataSystem.QuatToEulerDeg(accumQuat);
            return true;
        }

        Vec3 r1 = ortho1.Normalized();
        Vec3 r2 = Vec3.Cross(r0, r1);
        Quat worldRot = RotationMatrixToQuat(r0, r1, r2);
        worldEulerDeg = LevelDataSystem.QuatToEulerDeg(worldRot);
        return true;
    }

    private static Quat RotationMatrixToQuat(Vec3 r0, Vec3 r1, Vec3 r2)
    {
        float m00 = r0.X;
        float m01 = r1.X;
        float m02 = r2.X;
        float m10 = r0.Y;
        float m11 = r1.Y;
        float m12 = r2.Y;
        float m20 = r0.Z;
        float m21 = r1.Z;
        float m22 = r2.Z;

        float trace = m00 + m11 + m22;
        if (trace > 0f)
        {
            float s = DetMath.Sqrt(trace + 1f) * 2f;
            return new Quat((m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, 0.25f * s).Normalized();
        }

        if (m00 > m11 && m00 > m22)
        {
            float s = DetMath.Sqrt(DetMath.Max(1e-12f, 1f + m00 - m11 - m22)) * 2f;
            return new Quat(0.25f * s, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s).Normalized();
        }

        if (m11 > m22)
        {
            float s = DetMath.Sqrt(DetMath.Max(1e-12f, 1f + m11 - m00 - m22)) * 2f;
            return new Quat((m01 + m10) / s, 0.25f * s, (m12 + m21) / s, (m02 - m20) / s).Normalized();
        }

        float sz = DetMath.Sqrt(DetMath.Max(1e-12f, 1f + m22 - m00 - m11)) * 2f;
        return new Quat((m02 + m20) / sz, (m12 + m21) / sz, 0.25f * sz, (m10 - m01) / sz).Normalized();
    }

    private void QueueAllScenesForDestroy()
    {
        _pendingPluginMarkerUndoScene = -1;
        _pendingPluginMarkerUndoMarkerIndex = -1;
        for (int i = 0; i < _scenes.Count; i++)
        {
            SceneId sid = _scenes[i].RuntimeSceneId;
            if (sid.IsValid)
            {
                _pendingDestroyScenes.Add(sid);
            }

            _scenes[i].ObjectEntities.Clear();
            _scenes[i].ObjectLocalBounds.Clear();
            _scenes[i].ObjectVfxInstances.Clear();
        }
    }

    private static string GetShortSceneLabel(string displayName)
    {
        if (displayName.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase))
        {
            return displayName.Substring(0, displayName.Length - ".blevel.json".Length);
        }

        if (displayName.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
        {
            return displayName.Substring(0, displayName.Length - ".level.json".Length);
        }

        return displayName;
    }

    private bool MatchesSearch(string text)
    {
        return string.IsNullOrWhiteSpace(_hierarchySearch) ||
               text.Contains(_hierarchySearch, StringComparison.OrdinalIgnoreCase);
    }

    private void CountHierarchySearchMatches(out int matched, out int total)
    {
        matched = 0;
        total = 0;
        for (int s = 0; s < _scenes.Count; s++)
        {
            LevelDocument doc = _scenes[s].Doc;
            for (int i = 0; i < doc.Objects.Count; i++)
            {
                total++;
                string label = doc.Objects[i].Name.Length > 0 ? doc.Objects[i].Name.ToString() : $"Object_{i}";
                if (MatchesSearch(label))
                {
                    matched++;
                }
            }

            for (int i = 0; i < doc.Colliders.Count; i++)
            {
                total++;
                string label = doc.Colliders[i].Name.Length > 0 ? doc.Colliders[i].Name.ToString() : $"Collider_{i}";
                if (MatchesSearch(label))
                {
                    matched++;
                }
            }

            for (int i = 0; i < doc.Markers.Count; i++)
            {
                total++;
                string label = doc.Markers[i].Name.Length > 0 ? doc.Markers[i].Name.ToString() : $"Marker_{i}";
                if (MatchesSearch(label))
                {
                    matched++;
                }
            }
        }
    }

    private void QueueFocusFromHierarchy(int sceneIndex, LevelSelectionKind kind, int index)
    {
        SetSelection(sceneIndex, kind, index);
        _pendingFocusFromHierarchy = true;
        _pendingFocusScene = sceneIndex;
        _pendingFocusKind = kind;
        _pendingFocusIndex = index;
    }

    private static void DrawModifiedPropertyRowAccent(bool modified)
    {
        if (!modified)
        {
            return;
        }

        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        Vector2 winPos = ImGui.GetWindowPos();
        Vector2 winSize = ImGui.GetWindowSize();
        float leftX = winPos.X + 2f;
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(winPos, winPos + winSize, false);
        EditorUi.DrawModifiedAccentBar(new Vector2(leftX, itemMin.Y), new Vector2(leftX + 2f, itemMax.Y));
        draw.PopClipRect();
    }

    private static bool IsNearVec3(Vec3 a, Vec3 b)
    {
        return MathF.Abs(a.X - b.X) < 1e-4f &&
               MathF.Abs(a.Y - b.Y) < 1e-4f &&
               MathF.Abs(a.Z - b.Z) < 1e-4f;
    }

    private static bool IsNearColor(ColorF a, ColorF b)
    {
        return MathF.Abs(a.R - b.R) < 1e-3f &&
               MathF.Abs(a.G - b.G) < 1e-3f &&
               MathF.Abs(a.B - b.B) < 1e-3f &&
               MathF.Abs(a.A - b.A) < 1e-3f;
    }

    private bool IsValidTarget(int sceneIndex, LevelSelectionKind kind, int index)
    {
        if (kind == LevelSelectionKind.None || (uint)sceneIndex >= (uint)_scenes.Count)
        {
            return false;
        }

        LevelDocument doc = _scenes[sceneIndex].Doc;
        return kind switch
        {
            LevelSelectionKind.Object => (uint)index < (uint)doc.Objects.Count,
            LevelSelectionKind.Collider => (uint)index < (uint)doc.Colliders.Count,
            LevelSelectionKind.Marker => (uint)index < (uint)doc.Markers.Count,
            _ => false,
        };
    }

    public bool HasValidSelection()
    {
        return IsValidTarget(_selectedSceneIndex, _selectionKind, _selectionIndex);
    }

    private void ValidateSelection()
    {
        if (_scenes.Count == 0)
        {
            _activeSceneIndex = 0;
            _selectedSceneIndex = 0;
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            return;
        }

        _activeSceneIndex = Math.Clamp(_activeSceneIndex, 0, _scenes.Count - 1);
        if ((uint)_selectedSceneIndex >= (uint)_scenes.Count)
        {
            _selectedSceneIndex = _activeSceneIndex;
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
            return;
        }

        LevelDocument doc = _scenes[_selectedSceneIndex].Doc;
        if (_selectionKind == LevelSelectionKind.Object && (uint)_selectionIndex >= (uint)doc.Objects.Count)
        {
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
        }
        else if (_selectionKind == LevelSelectionKind.Collider && (uint)_selectionIndex >= (uint)doc.Colliders.Count)
        {
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
        }
        else if (_selectionKind == LevelSelectionKind.Marker && (uint)_selectionIndex >= (uint)doc.Markers.Count)
        {
            _selectionKind = LevelSelectionKind.None;
            _selectionIndex = -1;
        }

        if (_inspectorLocked && !IsValidTarget(_lockedSceneIndex, _lockedSelectionKind, _lockedSelectionIndex))
        {
            UnlockInspector();
        }
    }
}
