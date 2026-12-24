using System;
using System.Collections.Generic;
using System.Numerics;
using BringEditor.Core;
using BringEditor.UI;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;

namespace BringEditor.Workspaces;

/// <summary>
/// Read-only UI Hierarchy search descriptor exposed for Command Palette (<c>Ctrl+K</c>).
/// </summary>
public readonly struct UiHierarchySearchItem
{
    public readonly int Index;
    public readonly string Id;
    public readonly string Name;
    public readonly UiNodeKind Kind;
    public readonly string Icon;

    public UiHierarchySearchItem(int index, string id, string name, UiNodeKind kind, string icon)
    {
        Index = index;
        Id = id;
        Name = name;
        Kind = kind;
        Icon = icon;
    }
}

/// <summary>
/// Workspace 3 — Visual UI Layout Designer rendering Bring Engine's live <see cref="UiSystem"/> +
/// <see cref="UiLayoutSystem"/> into an orthographic UI camera viewport with resolution presets,
/// interactive preview mode, selection/clip/anchor overlays, and complete <see cref="UiStyle"/> editing.
/// </summary>
public sealed unsafe class UiWorkspace
{
    private static readonly string[] s_presetLabels =
    {
        "1280x720 (16:9)",
        "1920x1080 (16:9)",
        "1280x800 (Steam Deck)",
        "2560x1080 (21:9)",
        "Custom",
    };

    private static readonly int[] s_presetWidths = { 1280, 1920, 1280, 2560, 1280 };
    private static readonly int[] s_presetHeights = { 720, 1080, 800, 1080, 720 };

    private static readonly string[] s_nodeKindNames =
    {
        "Container",
        "ScrollArea",
        "Label",
        "Image",
        "Button",
        "Toggle",
        "Slider",
        "ProgressBar",
        "TextInput",
    };

    private static readonly string[] s_directionNames = { "Column", "Row", "Overlay", "Grid" };
    private static readonly string[] s_sizingNames = { "Fit", "Fixed", "Grow", "Percent" };
    private static readonly string[] s_alignNames = { "Start", "Center", "End", "Stretch" };
    private static readonly string[] s_justifyNames = { "Start", "Center", "End", "SpaceBetween" };
    private static readonly string[] s_anchorNames =
    {
        "None",
        "TopLeft",
        "TopCenter",
        "TopRight",
        "MiddleLeft",
        "Center",
        "MiddleRight",
        "BottomLeft",
        "BottomCenter",
        "BottomRight",
    };

    private static readonly string[] s_alignHNames = { "Left", "Center", "Right" };
    private static readonly string[] s_alignVNames = { "Top", "Middle", "Bottom" };
    private static readonly string[] s_scaleModeNames =
    {
        "ConstantPixelSize",
        "Expand",
        "MatchWidthOrHeight",
        "Shrink",
    };

    private static readonly string[] s_blendModeNames =
    {
        "AlphaBlend",
        "AlphaCutout",
        "Additive",
    };

    private static readonly AssetPickerOption[] s_builtInUiShaderOptions =
    {
        new AssetPickerOption(
            value: BuiltInUiShaders.RoundedPanel,
            displayLabel: BuiltInUiShaders.RoundedPanel,
            icon: EditorIcons.FileCode,
            badge: "Built-in",
            tooltip: "Analytical SDF rounded panel\nParams: X=radius (px), Y=borderWidth (px), Z=borderRimBoost, W=vertGradient"),
        new AssetPickerOption(
            value: BuiltInUiShaders.Sheen,
            displayLabel: BuiltInUiShaders.Sheen,
            icon: EditorIcons.FileCode,
            badge: "Built-in",
            tooltip: "Animated glossy foil sheen (9-slice continuous)\nParams: X=speed, Y=bandWidth, Z=intensity, W=slope"),
        new AssetPickerOption(
            value: BuiltInUiShaders.RadialFill,
            displayLabel: BuiltInUiShaders.RadialFill,
            icon: EditorIcons.FileCode,
            badge: "Built-in",
            tooltip: "360-degree radial cooldown/gauge mask\nParams: X=fill01, Y=startTurns, Z=innerRadius, W=dir (>=0 CW)"),
        new AssetPickerOption(
            value: BuiltInUiShaders.Gradient,
            displayLabel: BuiltInUiShaders.Gradient,
            icon: EditorIcons.FileCode,
            badge: "Built-in",
            tooltip: "Angled 2-stop rounded gradient\nParams: X=angleRad (0=top->bottom), Y=radius (px), Z=endBrightness, W=vignette"),
    };

    public readonly UiDocument Doc = new();

    private SceneId _uiScene;
    private CameraHandle _uiCamera;
    private UiContext _uiCtx;
    private LinearArena _layoutArena;
    private UiLayoutAsset _liveAsset;
    private UiLayoutState _liveState;
    private InputState _previewInput;
    private PreviewStageAssets? _stageAssets;
    private string _projectRoot = string.Empty;

    private int _resolutionPresetIndex;
    private int _canvasWidth = 1280;
    private int _canvasHeight = 720;
    private bool _interactivePreview;
    private bool _showOverlays = true;
    private bool _layoutDirty = true;
    private bool _assetsPreloadDirty = true;
    private bool _isActive;
    private bool _initialized;
    private bool _previewMouseDragging;

    private int _selectedNodeIndex = -1;
    private UiViewportTool _activeTool = UiViewportTool.SelectMove;
    private float _viewportZoomPercent = 100f;
    private string _hierarchySearch = string.Empty;
    private int _hierarchyRowCounter;
    private bool _hierarchyAllExpanded = true;
    private readonly HashSet<int> _collapsedNodeIndices = new();
    private readonly HierarchyTreeIndex _uiTreeScratch = new();
    private readonly List<int> _collapseRemapScratch = new(32);
    private readonly List<HierarchyCollapsedIdentity> _undoCollapseIdentitiesScratch = new(32);
    private readonly List<int> _visibleHierarchyNodes = new(64);
    private byte[] _uiSearchMatchMask = Array.Empty<byte>();
    private int _lastObservedDocLoadRevision;
    private int _lastVisibleHierarchyRowCount;
    private float _lastHierarchyContentHeight;
    private bool _inspectorLocked;
    private int _lockedNodeIndex = -1;
    private string _lastInteractionNote = "Design mode (click widgets to select)";
    private AssetPickerOption[] _cachedUiShaderOptions = s_builtInUiShaderOptions;
    private AssetBrowserPanel? _cachedUiShaderBrowser;
    private int _cachedUiShaderBrowserRevision = -1;

    public UiWorkspace()
    {
        _lastObservedDocLoadRevision = Doc.LoadRevision;
    }

    public int CanvasWidth => _canvasWidth;

    public int CanvasHeight => _canvasHeight;

    public void ComputeVirtualCanvasSize(out float virtualWidth, out float virtualHeight)
    {
        UiSystem.ComputeScaledViewport(
            Doc.ReferenceWidth,
            Doc.ReferenceHeight,
            _canvasWidth,
            _canvasHeight,
            Doc.ScaleMode,
            Doc.ScaleMatch,
            out virtualWidth,
            out virtualHeight);
    }

    public bool InteractivePreview
    {
        get => _interactivePreview;
        set => _interactivePreview = value;
    }

    public bool WantsOsTextInput => _isActive && _interactivePreview && _uiCtx.WantsOsTextInput != 0;

    public int SelectedNodeIndex => _selectedNodeIndex;

    public UiViewportTool ActiveTool => _activeTool;

    public bool IsInspectorLocked
    {
        get => _inspectorLocked;
        set => SetInspectorLocked(value);
    }

    public void SetInspectorLocked(bool locked)
    {
        if (locked && (uint)_selectedNodeIndex < (uint)Doc.Nodes.Count)
        {
            _inspectorLocked = true;
            _lockedNodeIndex = _selectedNodeIndex;
        }
        else
        {
            UnlockInspector();
        }
    }

    public void UnlockInspector()
    {
        _inspectorLocked = false;
        _lockedNodeIndex = -1;
    }

    internal int LockedNodeIndexForTest => _lockedNodeIndex;

    public int MoveNodeSibling(int index, int delta)
    {
        EnsureCollapseStateSyncedWithDoc();
        int newIdx = Doc.MoveNodeSibling(index, delta);
        if (newIdx != index)
        {
            HierarchyCollapseSystem.SwapIndices(_collapsedNodeIndices, index, newIdx);
            if (_inspectorLocked)
            {
                if (_lockedNodeIndex == index)
                {
                    _lockedNodeIndex = newIdx;
                }
                else if (_lockedNodeIndex == newIdx)
                {
                    _lockedNodeIndex = index;
                }
            }
        }

        return newIdx;
    }

    public bool IsNodeCollapsed(int nodeIndex)
    {
        EnsureCollapseStateSyncedWithDoc();
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        return _collapsedNodeIndices.Contains(nodeIndex);
    }

    public bool SetNodeCollapsed(int nodeIndex, bool collapsed)
    {
        EnsureCollapseStateSyncedWithDoc();
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        RebuildUiTreeAndPrune();
        if (collapsed)
        {
            if (!_uiTreeScratch.HasChildren(nodeIndex))
            {
                return false;
            }

            bool added = _collapsedNodeIndices.Add(nodeIndex);
            UpdateHierarchyAllExpandedFlag();
            return added;
        }

        bool removed = _collapsedNodeIndices.Remove(nodeIndex);
        UpdateHierarchyAllExpandedFlag();
        return removed;
    }

    public bool ToggleNodeCollapsed(int nodeIndex)
    {
        return SetNodeCollapsed(nodeIndex, !IsNodeCollapsed(nodeIndex));
    }

    public void ExpandNodeAncestors(int nodeIndex, bool includeSelf = false)
    {
        EnsureCollapseStateSyncedWithDoc();
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count || _collapsedNodeIndices.Count == 0)
        {
            return;
        }

        RebuildUiTreeScratch();
        HierarchyCollapseSystem.ExpandAncestors(_collapsedNodeIndices, _uiTreeScratch, nodeIndex, includeSelf);
        UpdateHierarchyAllExpandedFlag();
    }

    public void SetAllHierarchyExpanded(bool expanded)
    {
        EnsureCollapseStateSyncedWithDoc();
        RebuildUiTreeScratch();
        if (expanded)
        {
            HierarchyCollapseSystem.ExpandAll(_collapsedNodeIndices);
        }
        else
        {
            HierarchyCollapseSystem.CollapseAllParents(_collapsedNodeIndices, _uiTreeScratch);
        }

        _hierarchyAllExpanded = expanded;
    }

    public void ResetHierarchyCollapseState()
    {
        _collapsedNodeIndices.Clear();
        _visibleHierarchyNodes.Clear();
        _hierarchyAllExpanded = true;
        _lastObservedDocLoadRevision = Doc.LoadRevision;
    }

    public void CollapseRepresentativeHierarchyForVerify()
    {
        EnsureCollapseStateSyncedWithDoc();
        RebuildUiTreeScratch();
        HierarchyCollapseSystem.ApplyRepresentativeCollapsedPreset(_collapsedNodeIndices, _uiTreeScratch);
        UpdateHierarchyAllExpandedFlag();
    }

    public bool IsNodeEffectivelyVisible(int nodeIndex)
    {
        List<UiLayoutNodeData> nodes = Doc.Nodes;
        int count = nodes.Count;
        if ((uint)nodeIndex >= (uint)count)
        {
            return false;
        }

        int cur = nodeIndex;
        int guard = count;
        while ((uint)cur < (uint)count && guard-- > 0)
        {
            UiLayoutNodeData curNode = nodes[cur];
            if (curNode.Visible == 0)
            {
                return false;
            }

            int p = curNode.ParentIndex;
            if (p < 0 || p == cur)
            {
                break;
            }

            cur = p;
        }

        return true;
    }

    internal bool IsNodeHiddenByAncestor(int nodeIndex, int parentIndex)
    {
        return (uint)parentIndex < (uint)Doc.Nodes.Count &&
               parentIndex != nodeIndex &&
               !IsNodeEffectivelyVisible(parentIndex);
    }

    public bool SetNodeVisible(int nodeIndex, bool visible)
    {
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        byte target = (byte)(visible ? 1 : 0);
        UiLayoutNodeData node = Doc.Nodes[nodeIndex];
        if (node.Visible == target)
        {
            return false;
        }

        node.Visible = target;
        Doc.Nodes[nodeIndex] = node;
        Doc.CommitUndo();
        _layoutDirty = true;
        return true;
    }

    public void HideRepresentativeParentForVerify()
    {
        EnsureCollapseStateSyncedWithDoc();
        _collapsedNodeIndices.Clear();
        RebuildUiTreeScratch();

        int firstVisibleRootParent = -1;
        int targetParent = -1;
        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            if (!_uiTreeScratch.HasChildren(i) || !IsNodeEffectivelyVisible(i))
            {
                continue;
            }

            if (_uiTreeScratch.IsRoot(i))
            {
                if (firstVisibleRootParent < 0)
                {
                    firstVisibleRootParent = i;
                }
            }
            else
            {
                targetParent = i;
                break;
            }
        }

        if (targetParent < 0)
        {
            targetParent = firstVisibleRootParent;
        }

        if (targetParent >= 0)
        {
            UiLayoutNodeData node = Doc.Nodes[targetParent];
            node.Visible = 0;
            Doc.Nodes[targetParent] = node;
            _layoutDirty = true;

            int firstChild = _uiTreeScratch.GetFirstChild(targetParent);
            _selectedNodeIndex = firstChild >= 0 ? firstChild : targetParent;
        }

        UpdateHierarchyAllExpandedFlag();
    }

    public bool ReparentNode(int nodeIndex, int newParentIndex)
    {
        EnsureCollapseStateSyncedWithDoc();
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        if (newParentIndex >= 0)
        {
            if ((uint)newParentIndex >= (uint)Doc.Nodes.Count ||
                newParentIndex == nodeIndex ||
                Doc.WouldCreateCycle(nodeIndex, newParentIndex))
            {
                return false;
            }
        }
        else
        {
            newParentIndex = -1;
        }

        UiLayoutNodeData node = Doc.Nodes[nodeIndex];
        if (node.ParentIndex == newParentIndex)
        {
            return false;
        }

        node.ParentIndex = newParentIndex;
        Doc.Nodes[nodeIndex] = node;
        if (newParentIndex >= 0)
        {
            ExpandNodeAncestors(newParentIndex, includeSelf: true);
        }

        PruneCollapsedNodes();
        Doc.CommitUndo();
        _layoutDirty = true;
        return true;
    }

    public bool HandleHierarchyKeyboardStep(bool up, bool down, bool left, bool right)
    {
        EnsureCollapseStateSyncedWithDoc();
        if (!up && !down && !left && !right)
        {
            return false;
        }

        RebuildUiTreeAndPrune();
        bool hasSearch = !string.IsNullOrWhiteSpace(_hierarchySearch);
        ComputeUiSearchMatchMask(hasSearch);

        if (up || down)
        {
            CollectVisibleUiNodesIntoList(hasSearch);
            if (_visibleHierarchyNodes.Count == 0)
            {
                return false;
            }

            int pos = _visibleHierarchyNodes.IndexOf(_selectedNodeIndex);
            if (up)
            {
                _selectedNodeIndex = pos > 0
                    ? _visibleHierarchyNodes[pos - 1]
                    : (pos < 0 ? _visibleHierarchyNodes[_visibleHierarchyNodes.Count - 1] : _visibleHierarchyNodes[0]);
            }
            else
            {
                _selectedNodeIndex = (pos >= 0 && pos + 1 < _visibleHierarchyNodes.Count)
                    ? _visibleHierarchyNodes[pos + 1]
                    : (pos < 0 ? _visibleHierarchyNodes[0] : _visibleHierarchyNodes[_visibleHierarchyNodes.Count - 1]);
            }

            return true;
        }

        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        if (left)
        {
            bool hasChildren = _uiTreeScratch.HasChildren(_selectedNodeIndex);
            bool searchForced = hasSearch && HasSearchMatchInDescendants(_selectedNodeIndex);
            if (hasChildren && !_collapsedNodeIndices.Contains(_selectedNodeIndex) && !searchForced)
            {
                _collapsedNodeIndices.Add(_selectedNodeIndex);
                UpdateHierarchyAllExpandedFlag();
                return true;
            }

            int parent = _uiTreeScratch.GetParent(_selectedNodeIndex);
            if (parent >= 0)
            {
                _selectedNodeIndex = parent;
                return true;
            }

            return false;
        }

        if (right && _uiTreeScratch.HasChildren(_selectedNodeIndex))
        {
            if (_collapsedNodeIndices.Contains(_selectedNodeIndex))
            {
                _collapsedNodeIndices.Remove(_selectedNodeIndex);
                UpdateHierarchyAllExpandedFlag();
                return true;
            }

            int child = _uiTreeScratch.GetFirstChild(_selectedNodeIndex);
            while (child >= 0)
            {
                if (!hasSearch || HasSearchMatchInSelfOrDescendants(child))
                {
                    _selectedNodeIndex = child;
                    return true;
                }

                child = _uiTreeScratch.GetNextSibling(child);
            }
        }

        return false;
    }

    internal int LastVisibleHierarchyRowCount => _lastVisibleHierarchyRowCount;

    internal float LastHierarchyContentHeight => _lastHierarchyContentHeight;

    internal int CollapsedNodeCountForTest
    {
        get
        {
            EnsureCollapseStateSyncedWithDoc();
            return _collapsedNodeIndices.Count;
        }
    }

    internal IReadOnlyList<int> VisibleHierarchyNodesForTest => _visibleHierarchyNodes;

    internal void SetHierarchySearchForTest(string? search)
    {
        _hierarchySearch = search ?? string.Empty;
    }

    internal void RebuildVisibleHierarchySnapshotForTest()
    {
        EnsureCollapseStateSyncedWithDoc();
        RebuildUiTreeAndPrune();
        bool hasSearch = !string.IsNullOrWhiteSpace(_hierarchySearch);
        ComputeUiSearchMatchMask(hasSearch);
        CollectVisibleUiNodesIntoList(hasSearch);
        _lastVisibleHierarchyRowCount = _visibleHierarchyNodes.Count;
    }

    public void CollectHierarchySearchItems(List<UiHierarchySearchItem> results)
    {
        if (results == null)
        {
            return;
        }

        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            UiLayoutNodeData node = Doc.Nodes[i];
            string id = node.IdText.Length > 0 ? node.IdText.ToString() : $"node_{i}";
            string name = node.Name.Length > 0 ? node.Name.ToString() : id;
            results.Add(new UiHierarchySearchItem(i, id, name, node.Kind, GetUiKindIcon(node.Kind)));
        }
    }

    public bool TrySelectByHistoryEntry(in EditorSelectionHistoryEntry entry)
    {
        if ((uint)entry.Index >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        _selectedNodeIndex = entry.Index;
        ExpandNodeAncestors(entry.Index, includeSelf: false);
        return true;
    }

    public bool TryGetCurrentSelectionEntry(out EditorSelectionHistoryEntry entry)
    {
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            entry = default;
            return false;
        }

        UiLayoutNodeData node = Doc.Nodes[_selectedNodeIndex];
        string name = node.Name.Length > 0 ? node.Name.ToString() : node.IdText.ToString();
        entry = new EditorSelectionHistoryEntry(
            key: $"ui:{_selectedNodeIndex}:{node.IdText}",
            label: $"{name} ({node.Kind})",
            workspace: 2,
            kind: (int)node.Kind,
            index: _selectedNodeIndex,
            subIndex: 0);
        return true;
    }

    public string GetCurrentSelectionSummary()
    {
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            return "No Widget Selected";
        }

        UiLayoutNodeData node = Doc.Nodes[_selectedNodeIndex];
        string name = node.Name.Length > 0 ? node.Name.ToString() : node.IdText.ToString();
        return $"{name} ({node.Kind})";
    }

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets, string projectRoot = "")
    {
        _stageAssets = stageAssets;
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            _projectRoot = projectRoot;
        }

        if (_initialized)
        {
            _assetsPreloadDirty = true;
            return;
        }

        _uiScene = SceneId.Create(3u, 1u);
        _uiCtx = UiContext.Create(
            ref alloc.Persistent,
            stageAssets.WhiteTexture,
            stageAssets.DefaultFont,
            maxNodes: 512,
            maxWidgets: 512,
            frameTextBytes: 32768,
            uiLayerMask: 1u << 31,
            baseOverlayOrder: 100);

        _layoutArena = LinearArena.Create(256 * 1024, StringId.Hash("UiWorkspaceLayout").Value);

        ComputeVirtualCanvasSize(out float virtualW, out float virtualH);
        _uiCamera = CameraSystem.CreateOrthographicUI(
            ref world.Cameras,
            virtualW,
            virtualH,
            _uiScene,
            depthOrder: 100,
            layerMask: 1u << 31);

        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _uiCamera);
        if (cam != null)
        {
            cam->ClearFlags = CameraClearFlags.SolidColor;
            cam->ClearColor = new ColorF(0.05f, 0.07f, 0.11f, 1f);
            cam->Enabled = 0;
        }

        _layoutDirty = true;
        _assetsPreloadDirty = true;
        _selectedNodeIndex = Doc.Nodes.Count > 0 ? 0 : -1;
        _initialized = true;
    }

    public void SetProjectRoot(string projectRoot)
    {
        _projectRoot = projectRoot ?? string.Empty;
        _assetsPreloadDirty = true;
    }

    public void SetActive(ref EngineWorld world, bool active)
    {
        _isActive = active;
        if (!active)
        {
            _previewMouseDragging = false;
        }

        if (_uiCamera.IsValid)
        {
            CameraSystem.SetEnabled(ref world.Cameras, _uiCamera, active);
        }
    }

    public void MarkLayoutDirty()
    {
        if (_selectedNodeIndex >= Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.Nodes.Count > 0 ? Doc.Nodes.Count - 1 : -1;
        }

        _layoutDirty = true;
        _assetsPreloadDirty = true;
    }

    internal void SelectNodeForTest(int index)
    {
        _selectedNodeIndex = index;
    }

    internal void SetCanvasSizeForTest(int width, int height)
    {
        _canvasWidth = Math.Clamp(width, 320, 4096);
        _canvasHeight = Math.Clamp(height, 240, 2160);
        _resolutionPresetIndex = s_presetLabels.Length - 1;
    }

    internal CameraHandle UiCameraForTest => _uiCamera;

    internal float LiveViewportWidthForTest => _uiCtx.ViewportWidth;

    internal float LiveViewportHeightForTest => _uiCtx.ViewportHeight;

    internal bool IsLayoutDirty => _layoutDirty;

    internal bool IsAssetsDirty => _assetsPreloadDirty;

    public void MarkAssetsDirty()
    {
        _assetsPreloadDirty = true;
    }

    public void PreloadReferencedAssets(
        ref EngineWorld world,
        ref EngineAllocators alloc,
        string? projectRootOverride = null,
        EditorConsoleLog? console = null)
    {
        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRootOverride) ? projectRootOverride : _projectRoot;
        if (_stageAssets == null)
        {
            _assetsPreloadDirty = false;
            return;
        }

        bool hasRoot = !string.IsNullOrWhiteSpace(effectiveRoot);
        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            UiLayoutNodeData node = Doc.Nodes[i];
            if (hasRoot && node.AtlasRegionName.Length > 0)
            {
                _stageAssets.TryEnsureProjectSpriteRegionLoaded(effectiveRoot, node.AtlasRegionName.ToString(), ref world, ref alloc);
            }

            if (hasRoot && node.FontName.Length > 0)
            {
                _stageAssets.TryEnsureProjectFontLoaded(effectiveRoot, node.FontName.ToString(), ref world, ref alloc);
            }

            if (node.ShaderName.Length > 0)
            {
                _stageAssets.TryEnsureProjectUiShaderLoaded(effectiveRoot, node.ShaderName.ToString(), ref world, console);
            }

            if (node.TextShaderName.Length > 0)
            {
                _stageAssets.TryEnsureProjectUiShaderLoaded(effectiveRoot, node.TextShaderName.ToString(), ref world, console);
            }
        }

        _assetsPreloadDirty = false;
    }

    private void PreloadReferencedAssetsOptionalScratch(ref EngineWorld world)
    {
        if (_stageAssets == null)
        {
            _assetsPreloadDirty = false;
            return;
        }

        bool hasRoot = !string.IsNullOrWhiteSpace(_projectRoot);
        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            UiLayoutNodeData node = Doc.Nodes[i];
            if (hasRoot && node.AtlasRegionName.Length > 0)
            {
                _stageAssets.TryEnsureProjectSpriteRegionLoadedOptionalScratch(_projectRoot, node.AtlasRegionName.ToString(), ref world);
            }

            if (hasRoot && node.FontName.Length > 0)
            {
                _stageAssets.TryEnsureProjectFontLoadedOptionalScratch(_projectRoot, node.FontName.ToString(), ref world);
            }

            if (node.ShaderName.Length > 0)
            {
                _stageAssets.TryEnsureProjectUiShaderLoaded(_projectRoot, node.ShaderName.ToString(), ref world);
            }

            if (node.TextShaderName.Length > 0)
            {
                _stageAssets.TryEnsureProjectUiShaderLoaded(_projectRoot, node.TextShaderName.ToString(), ref world);
            }
        }

        _assetsPreloadDirty = false;
    }

    public void GetActiveLightingAndPostFx(out SceneLighting lighting, out PostFxSettings postFx)
    {
        lighting = SceneLighting.Default;
        postFx = PostFxSettings.Disabled;
    }

    public void StepAndSync(
        ref EngineWorld world,
        ref EngineAllocators alloc,
        in InputState rawPlatformInput,
        Vector2 vpMin,
        Vector2 vpSize,
        bool viewportHovered,
        float dt,
        string? projectRoot = null,
        EditorConsoleLog? console = null)
    {
        if (!_initialized)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(projectRoot) &&
            !string.Equals(_projectRoot, projectRoot, StringComparison.Ordinal))
        {
            _projectRoot = projectRoot;
            _assetsPreloadDirty = true;
        }

        if (_layoutDirty)
        {
            RebuildLiveLayout();
            _assetsPreloadDirty = true;
        }

        if (_assetsPreloadDirty)
        {
            PreloadReferencedAssets(ref world, ref alloc, _projectRoot, console);
        }

        // Keep orthographic UI camera aligned with scaled virtual canvas dimensions
        ComputeVirtualCanvasSize(out float virtualW, out float virtualH);
        CameraSystem.SyncOrthographicUI(ref world.Cameras, _uiCamera, virtualW, virtualH);
        CameraSystem.SetEnabled(ref world.Cameras, _uiCamera, _isActive);

        if (!_isActive)
        {
            return;
        }

        // Build input state for UI layout preview (only feeds real pointer/keyboard when InteractivePreview is ON)
        _previewInput.BeginFrame();
        bool overlayBlockingPreview = EditorViewportOverlays.IsPointOverOverlay(ImGui.GetMousePos()) || EditorViewportOverlays.IsAnyOverlayActive;
        bool effectivePreviewHovered = viewportHovered && !overlayBlockingPreview;
        if (_interactivePreview && vpSize.X > 1f && vpSize.Y > 1f)
        {
            bool lmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
            if (effectivePreviewHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _previewMouseDragging = true;
            }
            else if (!lmbDown)
            {
                _previewMouseDragging = false;
            }

            if (effectivePreviewHovered || _previewMouseDragging)
            {
                Vector2 mouse = ImGui.GetMousePos();
                float nx = (mouse.X - vpMin.X) / vpSize.X;
                float ny = (mouse.Y - vpMin.Y) / vpSize.Y;
                _previewInput.MouseX = Math.Clamp(nx, 0f, 1f) * _canvasWidth;
                _previewInput.MouseY = Math.Clamp(ny, 0f, 1f) * _canvasHeight;
            }
            else
            {
                _previewInput.MouseX = -10000f;
                _previewInput.MouseY = -10000f;
            }

            if ((effectivePreviewHovered || _previewMouseDragging) && lmbDown)
            {
                _previewInput.MouseButtonsDown |= 1u;
            }
            else
            {
                _previewInput.MouseButtonsDown &= ~1u;
            }

            if (effectivePreviewHovered)
            {
                _previewInput.MouseWheelY = ImGui.GetIO().MouseWheel;
            }

            // Forward typing & navigation keys for live UI widgets when ImGui itself is not capturing text
            if (!ImGui.GetIO().WantTextInput)
            {
                _previewInput.SetKey(KeyCode.Backspace, rawPlatformInput.IsKeyDown(KeyCode.Backspace));
                _previewInput.SetKey(KeyCode.Delete, rawPlatformInput.IsKeyDown(KeyCode.Delete));
                _previewInput.SetKey(KeyCode.Left, rawPlatformInput.IsKeyDown(KeyCode.Left));
                _previewInput.SetKey(KeyCode.Right, rawPlatformInput.IsKeyDown(KeyCode.Right));
                _previewInput.SetKey(KeyCode.Up, rawPlatformInput.IsKeyDown(KeyCode.Up));
                _previewInput.SetKey(KeyCode.Down, rawPlatformInput.IsKeyDown(KeyCode.Down));
                _previewInput.SetKey(KeyCode.Home, rawPlatformInput.IsKeyDown(KeyCode.Home));
                _previewInput.SetKey(KeyCode.End, rawPlatformInput.IsKeyDown(KeyCode.End));
                _previewInput.SetKey(KeyCode.Return, rawPlatformInput.IsKeyDown(KeyCode.Return));
                _previewInput.SetKey(KeyCode.KpEnter, rawPlatformInput.IsKeyDown(KeyCode.KpEnter));
                _previewInput.SetKey(KeyCode.Escape, rawPlatformInput.IsKeyDown(KeyCode.Escape));
                _previewInput.SetKey(KeyCode.Space, rawPlatformInput.IsKeyDown(KeyCode.Space));
                _previewInput.SetKey(KeyCode.Tab, rawPlatformInput.IsKeyDown(KeyCode.Tab));
                _previewInput.SetKey(KeyCode.LeftShift, rawPlatformInput.IsKeyDown(KeyCode.LeftShift));
                _previewInput.SetKey(KeyCode.RightShift, rawPlatformInput.IsKeyDown(KeyCode.RightShift));

                if (rawPlatformInput.HasTextInput)
                {
                    Span<byte> utf8Buf = stackalloc byte[InputState.MaxTextInputBytes];
                    int len = rawPlatformInput.CopyTextInputUtf8(utf8Buf);
                    if (len > 0)
                    {
                        _previewInput.AppendTextInputUtf8(utf8Buf.Slice(0, len));
                    }
                }
            }
            else
            {
                ClearPreviewKeys();
            }
        }
        else
        {
            _previewMouseDragging = false;
            _previewInput.MouseButtonsDown = 0u;
            _previewInput.MouseX = -10000f;
            _previewInput.MouseY = -10000f;
            ClearPreviewKeys();
        }

        UiSystem.BeginFrame(ref _uiCtx, in _previewInput, virtualW, virtualH, dt, _canvasWidth, _canvasHeight);
        UiLayoutSystem.Render(ref _uiCtx, in _liveAsset, ref _liveState, in _previewInput, in world.Assets);
        UiSystem.EndFrameAndLayout(ref _uiCtx, in _previewInput);
        UiSystem.SyncToWorld(ref _uiCtx, ref world, _uiScene);

        // Observe interactive widget clicks/changes for toolbar status readout
        if (_interactivePreview && _liveState.Widgets != null)
        {
            for (int i = 0; i < _liveAsset.NodeCount && i < _liveState.WidgetCount; i++)
            {
                if (_liveState.Widgets[i].Clicked != 0)
                {
                    _lastInteractionNote = $"Clicked '{_liveAsset.Nodes[i].Name}'";
                }
                else if (_liveState.Widgets[i].Changed != 0)
                {
                    UiLayoutNodeData nd = _liveAsset.Nodes[i];
                    _lastInteractionNote = nd.Kind == UiNodeKind.Toggle
                        ? $"Toggle '{nd.Name}' = {_liveState.Widgets[i].BoolValue != 0}"
                        : (nd.Kind == UiNodeKind.Slider
                            ? $"Slider '{nd.Name}' = {_liveState.Widgets[i].FloatValue:F2}"
                            : $"Edited '{nd.Name}'");
                }
            }
        }
    }

    public void StepHeadlessLayout(ref EngineWorld world, in InputState input, float dt)
    {
        if (!_initialized)
        {
            return;
        }

        if (_layoutDirty)
        {
            RebuildLiveLayout();
            _assetsPreloadDirty = true;
        }

        if (_assetsPreloadDirty)
        {
            PreloadReferencedAssetsOptionalScratch(ref world);
        }

        ComputeVirtualCanvasSize(out float virtualW, out float virtualH);
        CameraSystem.SyncOrthographicUI(ref world.Cameras, _uiCamera, virtualW, virtualH);
        UiSystem.BeginFrame(ref _uiCtx, in input, virtualW, virtualH, dt, _canvasWidth, _canvasHeight);
        UiLayoutSystem.Render(ref _uiCtx, in _liveAsset, ref _liveState, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref _uiCtx, in input);
        UiSystem.SyncToWorld(ref _uiCtx, ref world, _uiScene);
    }

    public void StepHeadlessLayout(ref EngineWorld world, ref EngineAllocators alloc, in InputState input, float dt, string? projectRoot = null)
    {
        if (!_initialized)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(projectRoot) &&
            !string.Equals(_projectRoot, projectRoot, StringComparison.Ordinal))
        {
            _projectRoot = projectRoot;
            _assetsPreloadDirty = true;
        }

        if (_layoutDirty)
        {
            RebuildLiveLayout();
            _assetsPreloadDirty = true;
        }

        if (_assetsPreloadDirty)
        {
            PreloadReferencedAssets(ref world, ref alloc, _projectRoot);
        }

        ComputeVirtualCanvasSize(out float virtualW, out float virtualH);
        CameraSystem.SyncOrthographicUI(ref world.Cameras, _uiCamera, virtualW, virtualH);
        UiSystem.BeginFrame(ref _uiCtx, in input, virtualW, virtualH, dt, _canvasWidth, _canvasHeight);
        UiLayoutSystem.Render(ref _uiCtx, in _liveAsset, ref _liveState, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref _uiCtx, in input);
        UiSystem.SyncToWorld(ref _uiCtx, ref world, _uiScene);
    }

    public int PickNodeAtCanvasPoint(float uiX, float uiY)
    {
        int bestDocIdx = -1;
        int bestZ = int.MinValue;
        for (int i = 1; i < _uiCtx.NodeCount; i++)
        {
            ref readonly UiNodeData n = ref _uiCtx.Nodes[i];
            Vec4 r = n.ResolvedRect;
            if (uiX >= r.X && uiX <= r.X + r.Z && uiY >= r.Y && uiY <= r.Y + r.W)
            {
                if (n.ZOrder >= bestZ)
                {
                    int docIdx = FindDocNodeById(n.Id);
                    if (docIdx >= 0)
                    {
                        bestZ = n.ZOrder;
                        bestDocIdx = docIdx;
                    }
                }
            }
        }

        return bestDocIdx;
    }

    public void HandleViewportSelectionAndOverlay(Vector2 vpMin, Vector2 vpSize, bool viewportHovered)
    {
        if (vpSize.X <= 1f || vpSize.Y <= 1f)
        {
            return;
        }

        ComputeVirtualCanvasSize(out float scaledVirtualW, out float scaledVirtualH);
        float overlayVirtualW = (_uiCtx.NodeCount > 0 && _uiCtx.ViewportWidth > 1f) ? _uiCtx.ViewportWidth : scaledVirtualW;
        float overlayVirtualH = (_uiCtx.NodeCount > 0 && _uiCtx.ViewportHeight > 1f) ? _uiCtx.ViewportHeight : scaledVirtualH;

        bool scaledDiffers =
            MathF.Abs(scaledVirtualW - _canvasWidth) > 0.5f ||
            MathF.Abs(scaledVirtualH - _canvasHeight) > 0.5f;
        string resLabel = scaledDiffers
            ? $"{_canvasWidth}×{_canvasHeight} · Virtual {scaledVirtualW:F0}×{scaledVirtualH:F0} ({Doc.ScaleMode})"
            : $"{_canvasWidth}×{_canvasHeight}";

        // Draw floating Unity 7 viewport overlays before click picking so overlays block canvas selection.
        UiOverlayState ovState = new()
        {
            Tool = _activeTool,
            ResolutionPresetIndex = _resolutionPresetIndex,
            CanvasWidth = _canvasWidth,
            CanvasHeight = _canvasHeight,
            InteractivePreview = _interactivePreview,
            ShowOverlays = _showOverlays,
            ZoomPercent = _viewportZoomPercent,
            StatsText = $"{resLabel} · {_lastInteractionNote}",
            StatsAccentDot = _interactivePreview ? EditorTheme.Success : EditorTheme.AccentBright,
        };

        UiOverlayResult ovResult = EditorViewportOverlays.DrawUiOverlays(
            vpMin,
            vpSize,
            ref EditorPreferencesSystem.Current.Overlays,
            ref ovState);

        if (ovResult.ToolChanged)
        {
            _activeTool = ovState.Tool;
            _lastInteractionNote = _activeTool == UiViewportTool.ResizeAnchors
                ? "Anchor & bounds mode (inspect margins & pins)"
                : "Design mode (click widgets to select)";
        }

        if (ovResult.ResolutionChanged)
        {
            _resolutionPresetIndex = ovState.ResolutionPresetIndex;
            _canvasWidth = Math.Clamp(ovState.CanvasWidth, 320, 4096);
            _canvasHeight = Math.Clamp(ovState.CanvasHeight, 240, 2160);
        }

        if (ovResult.InteractivePreviewChanged)
        {
            _interactivePreview = ovState.InteractivePreview;
            _lastInteractionNote = _interactivePreview
                ? "Interactive Preview ON (click/drag widgets live)"
                : "Design mode (click widgets to select)";
        }

        if (ovResult.ShowOverlaysChanged)
        {
            _showOverlays = ovState.ShowOverlays;
        }

        if (ovResult.FitZoomClicked)
        {
            _viewportZoomPercent = 100f;
            _lastInteractionNote = "Canvas fit to viewport (100%)";
        }
        else if (ovResult.ResetZoomClicked)
        {
            _viewportZoomPercent = 100f;
            _resolutionPresetIndex = 0;
            _canvasWidth = s_presetWidths[0];
            _canvasHeight = s_presetHeights[0];
            _lastInteractionNote = "Reset canvas to 1280×720 (100%)";
        }

        if (ovResult.PreferencesChanged && EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
        }

        bool effectiveHovered = viewportHovered &&
            !EditorViewportOverlays.IsOverlayHovered &&
            !EditorViewportOverlays.IsAnyOverlayActive;

        // Design-mode click picking
        if (!_interactivePreview && effectiveHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Vector2 mouse = ImGui.GetMousePos();
            float uiX = ((mouse.X - vpMin.X) / vpSize.X) * overlayVirtualW;
            float uiY = (1f - (mouse.Y - vpMin.Y) / vpSize.Y) * overlayVirtualH;
            _selectedNodeIndex = PickNodeAtCanvasPoint(uiX, uiY);
            if (_selectedNodeIndex >= 0)
            {
                ExpandNodeAncestors(_selectedNodeIndex, includeSelf: false);
            }
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(vpMin, vpMin + vpSize, true);

        if (_showOverlays && !_interactivePreview)
        {
            float sx = vpSize.X / MathF.Max(1f, overlayVirtualW);
            float sy = vpSize.Y / MathF.Max(1f, overlayVirtualH);

            // Subtle guides for all nodes
            for (int i = 1; i < _uiCtx.NodeCount; i++)
            {
                ref readonly UiNodeData n = ref _uiCtx.Nodes[i];
                int docIdx = FindDocNodeById(n.Id);
                bool selected = docIdx >= 0 && docIdx == _selectedNodeIndex;
                Vector2 rMin = UiRectToScreenMin(in n.ResolvedRect, vpMin, sx, sy, overlayVirtualH);
                Vector2 rMax = UiRectToScreenMax(in n.ResolvedRect, vpMin, sx, sy, overlayVirtualH);

                if (!selected)
                {
                    draw.AddRect(rMin, rMax, ImGuiFieldHelpers.PackRgba(120, 150, 190, _activeTool == UiViewportTool.ResizeAnchors ? (byte)95 : (byte)50), 0f, ImDrawFlags.None, 1f);
                    continue;
                }

                // Highlight selected widget rect
                uint selCol = EditorTheme.ColorU32(EditorTheme.AccentBright);
                draw.AddRect(rMin, rMax, selCol, 0f, ImDrawFlags.None, 2.0f);

                // Crisp corner handles
                float handleHalf = _activeTool == UiViewportTool.ResizeAnchors ? 4.5f : 3.5f;
                draw.AddRectFilled(rMin - new Vector2(handleHalf, handleHalf), rMin + new Vector2(handleHalf, handleHalf), selCol, 1.5f);
                draw.AddRectFilled(rMax - new Vector2(handleHalf, handleHalf), rMax + new Vector2(handleHalf, handleHalf), selCol, 1.5f);
                draw.AddRectFilled(new Vector2(rMax.X - handleHalf, rMin.Y - handleHalf), new Vector2(rMax.X + handleHalf, rMin.Y + handleHalf), selCol, 1.5f);
                draw.AddRectFilled(new Vector2(rMin.X - handleHalf, rMax.Y - handleHalf), new Vector2(rMin.X + handleHalf, rMax.Y + handleHalf), selCol, 1.5f);

                // Clip rect outline (amber) if clipped
                if (n.HasResolvedClip != 0)
                {
                    Vector2 cMin = UiRectToScreenMin(in n.ResolvedClip, vpMin, sx, sy, overlayVirtualH);
                    Vector2 cMax = UiRectToScreenMax(in n.ResolvedClip, vpMin, sx, sy, overlayVirtualH);
                    draw.AddRect(cMin, cMax, EditorTheme.ColorU32(EditorTheme.Warning, 0.88f), 0f, ImDrawFlags.None, 1.5f);
                }

                // Anchor & rect badge + parent anchor pin overlay (anchored against parent's padded innerRect per UiSystem)
                UiLayoutNodeData docNode = Doc.Nodes[docIdx];
                if (docNode.Style.Anchor != UiAnchor.None)
                {
                    Vector4 parentInner = n.ParentIndex > 0 && n.ParentIndex < _uiCtx.NodeCount
                        ? ComputeParentInnerRect(in _uiCtx.Nodes[n.ParentIndex])
                        : new Vector4(0f, 0f, overlayVirtualW, overlayVirtualH);
                    Vec4 parentInnerVec = new(parentInner.X, parentInner.Y, parentInner.Z, parentInner.W);
                    Vector2 parentMin = UiRectToScreenMin(in parentInnerVec, vpMin, sx, sy, overlayVirtualH);
                    Vector2 parentMax = UiRectToScreenMax(in parentInnerVec, vpMin, sx, sy, overlayVirtualH);

                    DrawAnchorPinOverlay(draw, docNode.Style.Anchor, parentMin, parentMax, rMin, rMax, docNode.Style.AnchorOffset);
                }

                string badge = $"{docNode.Name}  [{docNode.Style.Anchor}]  {n.ResolvedRect.Z:F0}×{n.ResolvedRect.W:F0}";
                bool sm = EditorUi.PushFontSize(12.0f);
                Vector2 textSize = ImGui.CalcTextSize(badge);
                Vector2 badgePos = new Vector2(rMin.X, Math.Max(vpMin.Y + 4f, rMin.Y - textSize.Y - 8f));
                draw.AddRectFilled(badgePos - new Vector2(6f, 2f), badgePos + textSize + new Vector2(6f, 3f), EditorTheme.ColorU32(EditorTheme.BgOverlay, 0.92f), 4f);
                draw.AddRect(badgePos - new Vector2(6f, 2f), badgePos + textSize + new Vector2(6f, 3f), EditorTheme.ColorU32(EditorTheme.FocusBorder, 0.78f), 4f, ImDrawFlags.None, 1f);
                draw.AddText(badgePos, EditorTheme.ColorU32(EditorTheme.TextPrimary), badge);
                EditorUi.PopFont(sm);
            }
        }

        draw.PopClipRect();
    }

    public void DrawViewportToolbar()
    {
        // Backward-compatible minimal context strip while Wave 3 removes ##ViewportHeaderBar from EditorApp.
        // All interactive viewport controls live inside EditorViewportOverlays over the viewport canvas.
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        string modeText = _interactivePreview ? "Interactive Preview" : "Design Mode";
        ImGui.TextUnformatted($"{EditorIcons.LayoutTemplate}  {Doc.DisplayName}  ·  {_canvasWidth}×{_canvasHeight}  ·  {modeText}");
        ImGui.PopStyleColor();

        string ovBtnLabel = $"Overlays {EditorIcons.ChevronDown}";
        float ovBtnW = ImGui.CalcTextSize(EditorIcons.SlidersHorizontal + " " + ovBtnLabel).X + 20f;
        float rightX = ImGui.GetWindowWidth() - ovBtnW - 8f;
        if (rightX > ImGui.GetCursorPosX() + 12f)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(rightX);
            if (EditorUi.ToolbarButton("UiHeaderOvMenu", EditorIcons.SlidersHorizontal, ovBtnLabel, "Configure floating viewport overlays (`)", height: 22f))
            {
                EditorViewportOverlays.OpenOverlaysMenu();
            }
        }
    }

    public void DrawHierarchyPanel(EditorConsoleLog log)
    {
        bool dummyOpen = true;
        DrawHierarchyPanelCore(log, useClosable: false, ref dummyOpen, ImGuiWindowFlags.None);
    }

    public void DrawHierarchyPanel(
        EditorConsoleLog log,
        ref bool isOpen,
        ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return;
        }

        DrawHierarchyPanelCore(log, useClosable: true, ref isOpen, extraWindowFlags);
    }

    private void DrawHierarchyPanelCore(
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

        CountUiSearchMatches(out int matchedCount, out int totalCount);
        bool hasSearch = !string.IsNullOrWhiteSpace(_hierarchySearch);
        bool hasSel = (uint)_selectedNodeIndex < (uint)Doc.Nodes.Count;
        float hdrH = MathF.Round(24f * EditorTheme.ActiveScale);

        // Clean single-row Unity 7 UI Hierarchy header: [+] [Search + match badge] [Expand/Collapse] [⋮ Actions]
        if (EditorUi.ToolbarButton("UiAddWidget", EditorIcons.Plus, null, "Add new UI widget", height: hdrH))
        {
            ImGui.OpenPopup("AddUiWidgetPopup");
        }

        ImGui.SameLine(0f, 4f);
        string matchText = hasSearch ? $"{matchedCount}/{totalCount}" : $"{totalCount}";
        bool smBadge = EditorUi.PushMono(11.0f);
        float badgeW = ImGui.CalcTextSize(matchText).X + 12f;
        EditorUi.PopFont(smBadge);

        float rightBtnsW = hdrH * 2f + badgeW + 20f;
        float searchW = MathF.Max(64f, ImGui.GetContentRegionAvail().X - rightBtnsW);
        EditorUi.SearchInput("UiHierSearch", "Search widgets...", ref _hierarchySearch, searchW, 64u, height: hdrH);

        ImGui.SameLine(0f, 4f);
        Vector4 badgeBg = hasSearch
            ? (matchedCount > 0 ? EditorTheme.SelectionBg : EditorTheme.DangerFill)
            : EditorTheme.BgSubPanel;
        Vector4 badgeTxt = hasSearch ? EditorTheme.TextOnAccent : EditorTheme.TextSecondary;
        bool smMatch = EditorUi.PushMono(11.0f);
        EditorUi.DrawPillBadge(matchText, badgeBg, badgeTxt, padX: 6f, padY: 2f, containerHeight: hdrH);
        EditorUi.PopFont(smMatch);
        EditorUi.Tooltip(hasSearch ? $"{matchedCount} of {totalCount} widgets match filter" : $"{totalCount} total UI widgets");

        ImGui.SameLine(0f, 4f);
        string toggleExpIcon = _hierarchyAllExpanded ? EditorIcons.Minimize2 : EditorIcons.Maximize2;
        if (EditorUi.ToolbarButton(
            "UiExpToggle",
            toggleExpIcon,
            null,
            _hierarchyAllExpanded ? "Collapse all parent widgets" : "Expand all parent widgets",
            height: hdrH))
        {
            SetAllHierarchyExpanded(!_hierarchyAllExpanded);
        }

        ImGui.SameLine(0f, 4f);
        if (EditorUi.ToolbarButton("UiHierMore", EditorIcons.MoreVertical, null, "Widget actions (Duplicate, Reorder, Delete)", height: hdrH))
        {
            ImGui.OpenPopup("UiHierarchyActionsPopup");
        }

        if (ImGui.BeginPopup("UiHierarchyActionsPopup"))
        {
            if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate Selected", "Ctrl+D", false, hasSel))
            {
                DuplicateSelected(log);
            }

            if (ImGui.MenuItem(EditorIcons.ArrowUp + "  Move Sibling Up", string.Empty, false, hasSel))
            {
                _selectedNodeIndex = MoveNodeSibling(_selectedNodeIndex, -1);
                Doc.CommitUndo();
                _layoutDirty = true;
            }

            if (ImGui.MenuItem(EditorIcons.ArrowDown + "  Move Sibling Down", string.Empty, false, hasSel))
            {
                _selectedNodeIndex = MoveNodeSibling(_selectedNodeIndex, 1);
                Doc.CommitUndo();
                _layoutDirty = true;
            }

            ImGui.Separator();
            if (ImGui.MenuItem(EditorIcons.Trash + "  Delete Selected", "Del", false, hasSel))
            {
                DeleteSelected(log);
            }

            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup("AddUiWidgetPopup"))
        {
            for (int k = 0; k < s_nodeKindNames.Length; k++)
            {
                UiNodeKind kind = (UiNodeKind)k;
                if (ImGui.MenuItem($"{GetUiKindIcon(kind)}  {s_nodeKindNames[k]}"))
                {
                    AddNode(kind);
                }
            }

            ImGui.EndPopup();
        }

        ImGui.Dummy(new Vector2(0f, 3f));

        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4f, 4f));
        if (ImGui.BeginChild("UiHierarchyTree", Vector2.Zero, ImGuiChildFlags.Borders))
        {
            EnsureCollapseStateSyncedWithDoc();
            RebuildUiTreeAndPrune();
            ComputeUiSearchMatchMask(hasSearch);

            _hierarchyRowCounter = 0;
            _visibleHierarchyNodes.Clear();
            float startCursorY = ImGui.GetCursorPosY();
            bool treeMutated = false;

            for (int i = 0; i < Doc.Nodes.Count && !treeMutated; i++)
            {
                if (_uiTreeScratch.IsRoot(i))
                {
                    DrawUiTreeNode(i, 0, hasSearch, ancestorHidden: false, log, ref treeMutated);
                }
            }

            _lastVisibleHierarchyRowCount = _visibleHierarchyNodes.Count;
            _lastHierarchyContentHeight = MathF.Max(0f, ImGui.GetCursorPosY() - startCursorY);

            ImGuiIOPtr navIo = ImGui.GetIO();
            if (!treeMutated &&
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
        ImGui.End();
    }

    public static bool KindUsesAtlasRegion(UiNodeKind kind)
    {
        _ = kind;
        return true;
    }

    public static bool KindUsesFont(UiNodeKind kind)
    {
        return kind is UiNodeKind.Label or UiNodeKind.Button or UiNodeKind.Toggle or UiNodeKind.TextInput;
    }

    public bool SetNodeAtlasRegionName(int nodeIndex, string? value)
    {
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        UiLayoutNodeData node = Doc.Nodes[nodeIndex];
        string current = node.AtlasRegionName.Length > 0 ? node.AtlasRegionName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        node.AtlasRegionName = FixedString256.From(normalized);
        Doc.Nodes[nodeIndex] = node;
        Doc.CommitUndo();
        _layoutDirty = true;
        _assetsPreloadDirty = true;
        return true;
    }

    public bool SetNodeFontName(int nodeIndex, string? value)
    {
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        UiLayoutNodeData node = Doc.Nodes[nodeIndex];
        string current = node.FontName.Length > 0 ? node.FontName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        node.FontName = FixedString256.From(normalized);
        Doc.Nodes[nodeIndex] = node;
        Doc.CommitUndo();
        _layoutDirty = true;
        _assetsPreloadDirty = true;
        return true;
    }

    public bool SetNodeShaderName(int nodeIndex, string? value)
    {
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        UiLayoutNodeData node = Doc.Nodes[nodeIndex];
        string current = node.ShaderName.Length > 0 ? node.ShaderName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        node.ShaderName = FixedString256.From(normalized);
        Doc.Nodes[nodeIndex] = node;
        Doc.CommitUndo();
        _layoutDirty = true;
        _assetsPreloadDirty = true;
        return true;
    }

    public bool SetNodeTextShaderName(int nodeIndex, string? value)
    {
        if ((uint)nodeIndex >= (uint)Doc.Nodes.Count)
        {
            return false;
        }

        string normalized = string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        UiLayoutNodeData node = Doc.Nodes[nodeIndex];
        string current = node.TextShaderName.Length > 0 ? node.TextShaderName.ToString() : string.Empty;
        if (string.Equals(current, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        node.TextShaderName = FixedString256.From(normalized);
        Doc.Nodes[nodeIndex] = node;
        Doc.CommitUndo();
        _layoutDirty = true;
        _assetsPreloadDirty = true;
        return true;
    }

    public bool AssignAssetFromBrowser(ProjectAssetItem item, EditorConsoleLog log)
    {
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            log.Warn("Select a UI widget in the UI Layout workspace before assigning an asset.");
            return false;
        }

        UiLayoutNodeData node = Doc.Nodes[_selectedNodeIndex];
        string nodeLabel = node.Name.Length > 0 ? node.Name.ToString() : node.IdText.ToString();

        if (item.Category == AssetCategory.Fonts)
        {
            if (!item.IsPackIndexed)
            {
                log.Warn($"Cannot assign non-pack-indexed font '{item.RelativePath}' to UI widget '{nodeLabel}'. Place .ttf fonts inside a raw_assets/<bundle>/ folder.");
                return false;
            }

            if (!KindUsesFont(node.Kind))
            {
                log.Warn($"UI widget '{nodeLabel}' ({node.Kind}) does not use a font (only Label, Button, Toggle, and TextInput support fonts).");
                return false;
            }

            string fontKey = !string.IsNullOrWhiteSpace(item.CanonicalKey) ? item.CanonicalKey.Trim() : item.RelativePath;
            if (string.IsNullOrEmpty(fontKey))
            {
                log.Warn($"Font asset '{item.FileName}' has no valid key.");
                return false;
            }

            if (SetNodeFontName(_selectedNodeIndex, fontKey))
            {
                log.Info($"Assigned UI font '{fontKey}' to '{nodeLabel}'.");
            }
            else
            {
                log.Info($"UI widget '{nodeLabel}' already uses font '{fontKey}'.");
            }

            return true;
        }

        if (item.IsImage2D)
        {
            if (item.IsGltfExternalTexture)
            {
                log.Warn($"Cannot assign glTF model texture '{item.FileName}' to UI widget '{nodeLabel}'. UI requires an atlased sprite region.");
                return false;
            }

            if (!item.IsPackIndexed)
            {
                log.Warn($"Cannot assign non-pack-indexed image '{item.RelativePath}' to UI widget '{nodeLabel}'. Place UI sprites inside a raw_assets/<bundle>/ folder.");
                return false;
            }

            if (item.IsStandaloneTexture)
            {
                log.Warn($"Cannot assign standalone texture '{item.CanonicalKey}' (\"atlas\": false) to UI widget '{nodeLabel}'. UI requires an atlased sprite region.");
                return false;
            }

            string regionKey = !string.IsNullOrWhiteSpace(item.CanonicalKey) ? item.CanonicalKey.Trim() : item.RelativePath;
            if (string.IsNullOrEmpty(regionKey))
            {
                log.Warn($"Sprite asset '{item.FileName}' has no valid canonical key.");
                return false;
            }

            if (SetNodeAtlasRegionName(_selectedNodeIndex, regionKey))
            {
                log.Info($"Assigned UI atlas region '{regionKey}' to '{nodeLabel}'.");
            }
            else
            {
                log.Info($"UI widget '{nodeLabel}' already uses atlas region '{regionKey}'.");
            }

            return true;
        }

        if (item.Category == AssetCategory.Shaders)
        {
            string shaderKey = !string.IsNullOrWhiteSpace(item.CanonicalKey) ? item.CanonicalKey.Trim() : item.RelativePath;
            if (string.IsNullOrEmpty(shaderKey))
            {
                log.Warn($"Shader asset '{item.FileName}' has no valid key.");
                return false;
            }

            if (SetNodeShaderName(_selectedNodeIndex, shaderKey))
            {
                log.Info($"Assigned UI shader '{shaderKey}' to '{nodeLabel}'.");
            }
            else
            {
                log.Info($"UI widget '{nodeLabel}' already uses shader '{shaderKey}'.");
            }

            return true;
        }

        log.Warn($"Asset '{item.FileName}' ({item.Category}) cannot be assigned to a UI widget. Pick an atlased sprite region, .ttf font, or .hlsl shader.");
        return false;
    }

    public void DrawInspectorPanel()
    {
        EngineWorld emptyWorld = default;
        DrawInspectorPanel(in emptyWorld, null);
    }

    public void DrawInspectorPanel(in EngineWorld world, AssetBrowserPanel? assetBrowser = null)
    {
        bool dummyOpen = true;
        DrawInspectorPanelCore(in world, assetBrowser, useClosable: false, ref dummyOpen, ImGuiWindowFlags.None);
    }

    public void DrawInspectorPanel(
        in EngineWorld world,
        ref bool isOpen,
        AssetBrowserPanel? assetBrowser = null,
        ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return;
        }

        DrawInspectorPanelCore(in world, assetBrowser, useClosable: true, ref isOpen, extraWindowFlags);
    }

    private void DrawInspectorPanelCore(
        in EngineWorld world,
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

        int inspectedIndex;
        if (_inspectorLocked && (uint)_lockedNodeIndex < (uint)Doc.Nodes.Count)
        {
            inspectedIndex = _lockedNodeIndex;
        }
        else
        {
            if (_inspectorLocked)
            {
                UnlockInspector();
            }

            inspectedIndex = _selectedNodeIndex;
        }

        bool hasTarget = (uint)inspectedIndex < (uint)Doc.Nodes.Count;

        // Top UI document breadcrumb + right-aligned Inspector Lock padlock
        float lockBtnSize = MathF.Round(MathF.Max(20f * EditorTheme.ActiveScale, ImGui.GetFrameHeight()));
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.AccentBright);
        ImGui.TextUnformatted(EditorIcons.LayoutTemplate);
        ImGui.PopStyleColor();
        ImGui.SameLine(0f, 6f);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        ImGui.TextUnformatted($"{Doc.DisplayName}{(Doc.IsDirty ? "*" : string.Empty)}");
        ImGui.PopStyleColor();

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
            ? "Inspector Locked — pinned to current widget (click to unlock)"
            : (hasTarget ? "Lock Inspector to current widget" : "Select a widget to lock Inspector");
        if (EditorUi.PanelHeaderLockButton("UiInspLock", ref lockState, lockTooltip))
        {
            SetInspectorLocked(lockState);
        }

        if (EditorUi.BeginSection("UiDocSection", EditorIcons.LayoutTemplate, "UI Layout Document", defaultOpen: false))
        {
            if (EditorUi.BeginPropertyGrid("UiDocGrid"))
            {
                bool docCommit = false;
                if (EditorUi.PropertyText("Layout Name", ref Doc.Name, 60u, out bool c1))
                {
                    Doc.IsDirty = true;
                }

                docCommit |= c1;

                if (EditorUi.PropertyFloat("Ref Width", ref Doc.ReferenceWidth, out bool c2, 2f, 320f, 4096f, "%.0f"))
                {
                    Doc.ReferenceWidth = DetMath.Clamp(Doc.ReferenceWidth, 320f, 4096f);
                    Doc.IsDirty = true;
                }

                docCommit |= c2;

                if (EditorUi.PropertyFloat("Ref Height", ref Doc.ReferenceHeight, out bool c3, 2f, 240f, 2160f, "%.0f"))
                {
                    Doc.ReferenceHeight = DetMath.Clamp(Doc.ReferenceHeight, 240f, 2160f);
                    Doc.IsDirty = true;
                }

                docCommit |= c3;

                int scaleModeIdx = (uint)Doc.ScaleMode <= (uint)UiScaleMode.Shrink
                    ? (int)Doc.ScaleMode
                    : (int)UiLayoutAsset.DefaultScaleMode;
                if (EditorUi.PropertyCombo(
                    "Scale Mode",
                    ref scaleModeIdx,
                    s_scaleModeNames,
                    "How virtual UI coordinates scale relative to Ref Width / Ref Height across window resolutions"))
                {
                    Doc.ScaleMode = (UiScaleMode)scaleModeIdx;
                    Doc.IsDirty = true;
                    docCommit = true;
                }

                if (Doc.ScaleMode == UiScaleMode.MatchWidthOrHeight)
                {
                    if (EditorUi.PropertySliderFloat(
                        "Scale Match",
                        ref Doc.ScaleMatch,
                        0f,
                        1f,
                        out bool c4,
                        "%.2f",
                        "0.00 = Match Width, 0.50 = Balanced (Log2), 1.00 = Match Height"))
                    {
                        Doc.ScaleMatch = DetMath.Clamp01(Doc.ScaleMatch);
                        Doc.IsDirty = true;
                    }

                    docCommit |= c4;
                }

                if (docCommit)
                {
                    Doc.CommitUndo();
                    _layoutDirty = true;
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (!hasTarget)
        {
            EditorUi.DrawWrappedEmptyState(
                EditorIcons.LayoutTemplate,
                "No Widget Selected",
                "Select a UI widget in the Hierarchy or click inside the Viewport to inspect its layout and style.");
            ImGui.End();
            return;
        }

        UiLayoutNodeData node = Doc.Nodes[inspectedIndex];
        bool changed = false;
        bool commit = false;
        bool parentChanged = false;
        int newParentIndex = node.ParentIndex;

        string widgetTitle = node.Name.Length > 0 ? node.Name.ToString() : node.IdText.ToString();
        Vector4 kindCol = GetUiKindColor(node.Kind);
        EditorUi.DrawInspectorHeader(
            GetUiKindIcon(node.Kind),
            kindCol,
            widgetTitle,
            node.Kind.ToString(),
            kindCol,
            $"Widget #{inspectedIndex}  ·  id: {node.IdText}");

        if (EditorUi.BeginPropertyGrid("UiBasicGrid", 98f))
        {
            if (EditorUi.PropertyText("Id", ref node.IdText, out bool cId))
            {
                node.Id = node.IdText.ToStringId();
                changed = true;
            }

            commit |= cId;

            changed |= EditorUi.PropertyText("Name", ref node.Name, out bool cName);
            commit |= cName;

            int kindIdx = (int)node.Kind;
            if (EditorUi.PropertyCombo("Kind", ref kindIdx, s_nodeKindNames))
            {
                node.Kind = (UiNodeKind)kindIdx;
                changed = true;
                commit = true;
            }

            EditorUi.PropertyRow("Parent");
            string parentPreview = node.ParentIndex >= 0 && node.ParentIndex < Doc.Nodes.Count
                ? ImGuiFieldHelpers.SanitizeImGuiLabel($"{node.ParentIndex}: {Doc.Nodes[node.ParentIndex].Name}")
                : "<Canvas Root>";
            if (ImGui.BeginCombo("##UiParent", parentPreview))
            {
                if (ImGui.Selectable("<Canvas Root>", node.ParentIndex < 0))
                {
                    node.ParentIndex = -1;
                    parentChanged = true;
                    newParentIndex = -1;
                    changed = true;
                    commit = true;
                }

                for (int p = 0; p < Doc.Nodes.Count; p++)
                {
                    if (p == inspectedIndex || Doc.WouldCreateCycle(inspectedIndex, p))
                    {
                        continue;
                    }

                    if (Doc.Nodes[p].Kind is not (UiNodeKind.Container or UiNodeKind.ScrollArea))
                    {
                        continue;
                    }

                    ImGui.PushID(p);
                    string pLabel = ImGuiFieldHelpers.SanitizeImGuiLabel($"{p}: {Doc.Nodes[p].Name}");
                    if (ImGui.Selectable(pLabel, node.ParentIndex == p))
                    {
                        node.ParentIndex = p;
                        parentChanged = true;
                        newParentIndex = p;
                        changed = true;
                        commit = true;
                    }

                    ImGui.PopID();
                }

                ImGui.EndCombo();
            }

            if (EditorUi.PropertyByteBool("Visible", ref node.Visible))
            {
                changed = true;
                commit = true;
            }

            if (node.Visible != 0 && IsNodeHiddenByAncestor(inspectedIndex, node.ParentIndex))
            {
                ImGui.SameLine(0f, 8f);
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextMuted);
                ImGui.TextUnformatted("(hidden by parent)");
                ImGui.PopStyleColor();
            }

            EditorUi.EndPropertyGrid();
        }

        ImGui.Dummy(new Vector2(0f, 4f));

        if (EditorUi.BeginSection("UiContent", EditorIcons.Type, "Content & Widget Values", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("UiContentGrid", 98f))
            {
                if (KindUsesFont(node.Kind))
                {
                    changed |= EditorUi.PropertyText("Text", ref node.Text, out bool c1);
                    commit |= c1;
                }

                if (KindUsesAtlasRegion(node.Kind))
                {
                    string curRegion = node.AtlasRegionName.Length > 0 ? node.AtlasRegionName.ToString() : string.Empty;
                    IReadOnlyList<AssetPickerOption>? regionOptions = assetBrowser?.SpriteRegionPickerOptions;
                    AssetPickerValueStatus regionStatus = ResolveSpriteRegionStatus(in world, curRegion, regionOptions, out int regionMatchIdx, out string? regionCustomBadge);
                    AssetPickerResult regionPick = EditorUi.AssetPickerCombo(
                        "UiNodeAtlasRegionPicker",
                        "Atlas Region",
                        curRegion,
                        regionOptions,
                        emptyDisplayLabel: node.Kind == UiNodeKind.Image ? "None (Solid Rect)" : "None (Solid Fill)",
                        emptyListHint: "No atlased sprite regions found in raw_assets/",
                        rowTooltip: node.Kind == UiNodeKind.Image
                            ? "Atlased sprite region rendered by this Image widget (supports 9-slice)"
                            : "Optional atlased 9-slice sprite region used as widget background",
                        missingTooltip: $"Atlas region '{curRegion.Trim()}' was not found in indexed atlased raw_assets/.\nStandalone textures (\"atlas\": false) cannot be used as UI atlas regions.\nValue is preserved; pick an atlased sprite or clear to default.",
                        customIcon: EditorIcons.Image,
                        customBadge: regionCustomBadge,
                        statusOverride: regionStatus,
                        matchedIndexOverride: regionMatchIdx,
                        caseSensitiveMatch: true);
                    if (regionPick.Changed)
                    {
                        node.AtlasRegionName = FixedString256.From(regionPick.NewValue);
                        changed = true;
                        commit = true;
                    }

                    if (node.AtlasRegionName.Length > 0)
                    {
                        float sliceScale = float.IsFinite(node.Style.SliceScale) && node.Style.SliceScale > 0f
                            ? node.Style.SliceScale
                            : 1f;
                        if (EditorUi.PropertyFloat(
                            "Slice Scale",
                            ref sliceScale,
                            out bool cSliceScale,
                            0.02f,
                            0.05f,
                            8f,
                            "%.2f",
                            "9-slice border thickness multiplier (1.0 = 1:1 source px; use e.g. 0.5 for 2x HD sprites, or widgetHeight/imageHeight)"))
                        {
                            node.Style.SliceScale = DetMath.Clamp(sliceScale, 0.05f, 8f);
                            changed = true;
                        }

                        commit |= cSliceScale;

                        string trimmedRegion = node.AtlasRegionName.ToString().Trim();
                        StringId nodeId = node.IdText.Length > 0 ? node.IdText.ToStringId() : node.Id;
                        if (trimmedRegion.Length > 0 &&
                            world.Assets.SpriteRegionByName.Capacity > 0 &&
                            AssetSystem.TryFindSpriteRegion(in world.Assets, StringId.Hash(trimmedRegion), out SpriteRegionData loadedReg) &&
                            loadedReg.Valid != 0 &&
                            loadedReg.PixelSize.Y > 0.5f &&
                            TryGetNodeResolvedHeight(nodeId, out float resolvedH) &&
                            resolvedH > 0.5f)
                        {
                            float fitRatio = DetMath.Clamp(resolvedH / loadedReg.PixelSize.Y, 0.05f, 8f);
                            EditorUi.PropertyRow("Fit Slice", $"Set Slice Scale to widget height / source height ({resolvedH:F0} / {loadedReg.PixelSize.Y:F0} = {fitRatio:F2})");
                            if (ImGui.SmallButton("Fit H##UiFitSliceScaleH"))
                            {
                                node.Style.SliceScale = fitRatio;
                                changed = true;
                                commit = true;
                            }
                        }
                    }
                }

                if (KindUsesFont(node.Kind))
                {
                    string curFont = node.FontName.Length > 0 ? node.FontName.ToString() : string.Empty;
                    IReadOnlyList<AssetPickerOption>? fontOptions = assetBrowser?.FontPickerOptions;
                    AssetPickerValueStatus fontStatus = ResolveFontStatus(in world, curFont, fontOptions, out int fontMatchIdx, out string? fontCustomBadge);
                    AssetPickerResult fontPick = EditorUi.AssetPickerCombo(
                        "UiNodeFontPicker",
                        "Font Name",
                        curFont,
                        fontOptions,
                        emptyDisplayLabel: "Default Font",
                        emptyListHint: "No .ttf fonts found in raw_assets/",
                        rowTooltip: "SDF font canonical key (empty = default UI font)",
                        missingTooltip: $"Font '{curFont.Trim()}' was not found in indexed .ttf fonts or loaded runtime fonts.\nValue is preserved; pick a .ttf font or Default Font to clear.",
                        customIcon: EditorIcons.Type,
                        customBadge: fontCustomBadge,
                        statusOverride: fontStatus,
                        matchedIndexOverride: fontMatchIdx,
                        caseSensitiveMatch: true);
                    if (fontPick.Changed)
                    {
                        node.FontName = FixedString256.From(fontPick.NewValue);
                        changed = true;
                        commit = true;
                    }
                }

                if (node.Kind is UiNodeKind.Slider or UiNodeKind.ProgressBar)
                {
                    changed |= EditorUi.PropertyFloat("Min Value", ref node.MinValue, out bool c4, 0.1f, format: "%.2f");
                    commit |= c4;
                    changed |= EditorUi.PropertyFloat("Max Value", ref node.MaxValue, out bool c5, 0.1f, format: "%.2f");
                    commit |= c5;
                    changed |= EditorUi.PropertyFloat("Default", ref node.DefaultFloat, out bool c6, 0.1f, node.MinValue, Math.Max(node.MinValue + 0.01f, node.MaxValue), "%.2f");
                    commit |= c6;
                }
                else if (node.Kind == UiNodeKind.Toggle)
                {
                    if (EditorUi.PropertyByteBool("Default On", ref node.DefaultBool))
                    {
                        changed = true;
                        commit = true;
                    }
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        bool shadersOpen = EditorUi.BeginSectionWithAction(
            "UiShaders",
            "Shaders & Blending",
            EditorIcons.FileCode,
            EditorIcons.RotateCcw,
            "Reset shader parameters and blend mode to default",
            out bool resetShaders,
            defaultOpen: true);
        if (resetShaders)
        {
            node.Style.BlendMode = SpriteBlendMode.AlphaBlend;
            node.Style.ShaderParams = Vec4.Zero;
            changed = true;
            commit = true;
        }

        if (shadersOpen)
        {
            if (EditorUi.BeginPropertyGrid("UiShadersGrid", 98f))
            {
                string curShader = node.ShaderName.Length > 0 ? node.ShaderName.ToString() : string.Empty;
                IReadOnlyList<AssetPickerOption> uiShaderOptions = GetUiShaderPickerOptions(assetBrowser);
                AssetPickerValueStatus shaderStatus = ResolveUiShaderStatus(in world, curShader, uiShaderOptions, assetBrowser, out int shaderMatchIdx, out string? shaderCustomBadge);
                AssetPickerResult shaderPick = EditorUi.AssetPickerCombo(
                    "UiNodeShaderPicker",
                    "Shader",
                    curShader,
                    uiShaderOptions,
                    emptyDisplayLabel: "Default UI Sprite",
                    emptyListHint: "No custom .hlsl shaders found in assets/shaders/",
                    rowTooltip: "Built-in UI shader or project assets/shaders/*.hlsl shader applied to this widget's sprite/background",
                    valueTooltip: string.IsNullOrEmpty(curShader)
                        ? "None — using default built-in UI Sprite shader."
                        : $"UI Shader: '{curShader}'",
                    missingTooltip: $"Shader '{curShader.Trim()}' was not found in built-in UI shaders, project .hlsl shaders, or loaded runtime shaders.\nValue is preserved; pick a shader or Default UI Sprite to clear.",
                    customIcon: EditorIcons.FileCode,
                    customBadge: shaderCustomBadge,
                    statusOverride: shaderStatus,
                    matchedIndexOverride: shaderMatchIdx,
                    caseSensitiveMatch: true);
                if (shaderPick.Changed)
                {
                    string normalizedShader = string.IsNullOrWhiteSpace(shaderPick.NewValue) ? string.Empty : shaderPick.NewValue.Trim();
                    node.ShaderName = FixedString256.From(normalizedShader);
                    changed = true;
                    commit = true;
                    curShader = normalizedShader;
                }

                DrawUiModifiedAccent(node.ShaderName.Length > 0);

                if (KindUsesFont(node.Kind))
                {
                    string curTextShader = node.TextShaderName.Length > 0 ? node.TextShaderName.ToString() : string.Empty;
                    IReadOnlyList<AssetPickerOption>? textShaderOptions = assetBrowser?.ShaderPickerOptions;
                    AssetPickerValueStatus textShaderStatus = ResolveTextShaderStatus(in world, curTextShader, textShaderOptions, assetBrowser, out int textShaderMatchIdx, out string? textShaderCustomBadge);
                    AssetPickerResult textShaderPick = EditorUi.AssetPickerCombo(
                        "UiNodeTextShaderPicker",
                        "Text Shader",
                        curTextShader,
                        textShaderOptions,
                        emptyDisplayLabel: "Default SDF Text",
                        emptyListHint: "No .hlsl shaders found in assets/shaders/",
                        rowTooltip: "Optional custom HLSL shader applied to this widget's SDF text",
                        valueTooltip: string.IsNullOrEmpty(curTextShader)
                            ? "None — using default built-in SDF Text shader."
                            : $"Text Shader: '{curTextShader}'",
                        missingTooltip: $"Text shader '{curTextShader.Trim()}' was not found in project .hlsl shaders or loaded runtime shaders.\nValue is preserved; pick a project shader or Default SDF Text to clear.",
                        customIcon: EditorIcons.FileCode,
                        customBadge: textShaderCustomBadge,
                        statusOverride: textShaderStatus,
                        matchedIndexOverride: textShaderMatchIdx,
                        caseSensitiveMatch: true);
                    if (textShaderPick.Changed)
                    {
                        string normalizedTextShader = string.IsNullOrWhiteSpace(textShaderPick.NewValue) ? string.Empty : textShaderPick.NewValue.Trim();
                        node.TextShaderName = FixedString256.From(normalizedTextShader);
                        changed = true;
                        commit = true;
                    }

                    DrawUiModifiedAccent(node.TextShaderName.Length > 0);
                }

                int blendIdx = (uint)node.Style.BlendMode <= (uint)SpriteBlendMode.Additive
                    ? (int)node.Style.BlendMode
                    : (int)SpriteBlendMode.AlphaBlend;
                if (EditorUi.PropertyCombo(
                    "Blend Mode",
                    ref blendIdx,
                    s_blendModeNames,
                    "Sprite/UI GPU blend mode (AlphaBlend = standard, AlphaCutout = masked, Additive = glowing overlays/gauges)"))
                {
                    node.Style.BlendMode = (SpriteBlendMode)blendIdx;
                    changed = true;
                    commit = true;
                }

                DrawUiModifiedAccent(node.Style.BlendMode != SpriteBlendMode.AlphaBlend);

                changed |= EditorUi.PropertyVec4(
                    "Shader Params",
                    ref node.Style.ShaderParams,
                    out bool cShaderParams,
                    speed: 0.02f,
                    resetValue: Vec4.Zero,
                    format: "%.3f",
                    tooltip: GetShaderParamsTooltip(curShader));
                commit |= cShaderParams;
                DrawUiModifiedAccent(
                    MathF.Abs(node.Style.ShaderParams.X) > 1e-4f ||
                    MathF.Abs(node.Style.ShaderParams.Y) > 1e-4f ||
                    MathF.Abs(node.Style.ShaderParams.Z) > 1e-4f ||
                    MathF.Abs(node.Style.ShaderParams.W) > 1e-4f);

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("UiLayout", EditorIcons.LayoutGrid, "Layout & Sizing", defaultOpen: true))
        {
            if (EditorUi.BeginPropertyGrid("UiLayoutGrid"))
            {
                int dir = (int)node.Style.Direction;
                if (EditorUi.PropertyCombo("Direction", ref dir, s_directionNames))
                {
                    node.Style.Direction = (UiLayoutDirection)dir;
                    changed = true;
                    commit = true;
                }

                EditorUi.PropertyRow("Anchor", "9-point parent anchor preset or Flex Flow (None)");
                if (DrawAnchorPresetGrid(ref node.Style.Anchor))
                {
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyVec2("Anchor Offset", ref node.Style.AnchorOffset, out bool cOff, 1f, 0f, format: "%.0f");
                commit |= cOff;

                int wMode = (int)node.Style.Width.Mode;
                if (EditorUi.PropertyCombo("Width Mode", ref wMode, s_sizingNames))
                {
                    node.Style.Width.Mode = (UiSizingMode)wMode;
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyFloat("Width Value", ref node.Style.Width.Value, out bool cW, node.Style.Width.Mode == UiSizingMode.Percent ? 0.01f : 1f, 0f, 4096f, node.Style.Width.Mode == UiSizingMode.Percent ? "%.2f" : "%.0f");
                commit |= cW;

                int hMode = (int)node.Style.Height.Mode;
                if (EditorUi.PropertyCombo("Height Mode", ref hMode, s_sizingNames))
                {
                    node.Style.Height.Mode = (UiSizingMode)hMode;
                    changed = true;
                    commit = true;
                }

                changed |= EditorUi.PropertyFloat("Height Value", ref node.Style.Height.Value, out bool cH, node.Style.Height.Mode == UiSizingMode.Percent ? 0.01f : 1f, 0f, 4096f, node.Style.Height.Mode == UiSizingMode.Percent ? "%.2f" : "%.0f");
                commit |= cH;

                changed |= EditorUi.PropertyEdges4("Padding", ref node.Style.Padding, out bool cPad, 0.5f, "Left / Right / Top / Bottom padding in UI pixels");
                commit |= cPad;

                changed |= EditorUi.PropertyFloat("Gap", ref node.Style.Gap, out bool cGap, 0.5f, 0f, 200f, "%.0f");
                commit |= cGap;

                changed |= EditorUi.PropertyFloat("Cross Gap", ref node.Style.CrossGap, out bool cCgap, 0.5f, 0f, 200f, "%.0f");
                commit |= cCgap;

                int align = (int)node.Style.AlignItems;
                if (EditorUi.PropertyCombo("Align Items", ref align, s_alignNames))
                {
                    node.Style.AlignItems = (UiAlign)align;
                    changed = true;
                    commit = true;
                }

                int justify = (int)node.Style.JustifyContent;
                if (EditorUi.PropertyCombo("Justify", ref justify, s_justifyNames))
                {
                    node.Style.JustifyContent = (UiJustify)justify;
                    changed = true;
                    commit = true;
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("UiColors", EditorIcons.Palette, "Colors & Typography", defaultOpen: false))
        {
            if (EditorUi.BeginPropertyGrid("UiColorsGrid"))
            {
                changed |= EditorUi.PropertyColor4("Background", ref node.Style.BackgroundColor, out bool c1);
                commit |= c1;
                changed |= EditorUi.PropertyColor4("Hover", ref node.Style.HoverColor, out bool c2);
                commit |= c2;
                changed |= EditorUi.PropertyColor4("Pressed", ref node.Style.PressedColor, out bool c3);
                commit |= c3;
                changed |= EditorUi.PropertyColor4("Focus Border", ref node.Style.FocusedBorderColor, out bool c4);
                commit |= c4;
                changed |= EditorUi.PropertyColor4("Accent", ref node.Style.AccentColor, out bool c5);
                commit |= c5;
                changed |= EditorUi.PropertyColor4("Text Color", ref node.Style.TextColor, out bool c6);
                commit |= c6;
                changed |= EditorUi.PropertyColor4("Disabled", ref node.Style.DisabledColor, out bool c7);
                commit |= c7;

                changed |= EditorUi.PropertyFloat("Font Scale", ref node.Style.FontScale, out bool c8, 0.01f, 0.1f, 3f, "%.2f");
                commit |= c8;
                changed |= EditorUi.PropertyFloat("Line Spacing", ref node.Style.LineSpacing, out bool c9, 0.02f, 0.5f, 3f, "%.2f");
                commit |= c9;

                int th = (int)node.Style.TextAlignH;
                if (EditorUi.PropertyCombo("Text Align H", ref th, s_alignHNames))
                {
                    node.Style.TextAlignH = (TextAlignmentH)th;
                    changed = true;
                    commit = true;
                }

                int tv = (int)node.Style.TextAlignV;
                if (EditorUi.PropertyCombo("Text Align V", ref tv, s_alignVNames))
                {
                    node.Style.TextAlignV = (TextAlignmentV)tv;
                    changed = true;
                    commit = true;
                }

                EditorUi.PropertyRow("Text Flags");
                if (ImGuiFieldHelpers.CheckboxByte("Rich Text", ref node.Style.RichTextEnabled))
                {
                    changed = true;
                    commit = true;
                }

                ImGui.SameLine(0f, 10f);
                if (ImGuiFieldHelpers.CheckboxByte("Wrap", ref node.Style.WrapText))
                {
                    changed = true;
                    commit = true;
                }

                EditorUi.PropertyRow("Behavior");
                if (ImGuiFieldHelpers.CheckboxByte("Clip", ref node.Style.ClipChildren))
                {
                    changed = true;
                    commit = true;
                }

                ImGui.SameLine(0f, 10f);
                if (ImGuiFieldHelpers.CheckboxByte("Block Ptr", ref node.Style.BlockPointer))
                {
                    changed = true;
                    commit = true;
                }

                if (EditorUi.PropertyByteBool("Disabled", ref node.Style.Disabled))
                {
                    changed = true;
                    commit = true;
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        if (changed)
        {
            Doc.Nodes[inspectedIndex] = node;
            if (parentChanged)
            {
                if (newParentIndex >= 0)
                {
                    ExpandNodeAncestors(newParentIndex, includeSelf: true);
                }

                PruneCollapsedNodes();
            }

            Doc.IsDirty = true;
            _layoutDirty = true;
            _assetsPreloadDirty = true;
        }

        if (commit)
        {
            Doc.CommitUndo();
        }

        ImGui.End();
    }

    public void DuplicateSelected(EditorConsoleLog log)
    {
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            return;
        }

        UiLayoutNodeData copy = Doc.Nodes[_selectedNodeIndex];
        string newId = $"{(copy.IdText.Length > 0 ? copy.IdText.ToString() : "node")}_{Doc.Nodes.Count}";
        string newName = $"{(copy.Name.Length > 0 ? copy.Name.ToString() : "Widget")}_Copy";
        copy.IdText = FixedString64.From(newId);
        copy.Id = copy.IdText.ToStringId();
        copy.Name = FixedString64.From(newName);
        Doc.Nodes.Add(copy);
        _selectedNodeIndex = Doc.Nodes.Count - 1;
        if (copy.ParentIndex >= 0)
        {
            ExpandNodeAncestors(copy.ParentIndex, includeSelf: true);
        }

        Doc.CommitUndo();
        _layoutDirty = true;
        log.Info($"Duplicated UI widget '{newName}'.");
    }

    public void DeleteSelected(EditorConsoleLog log)
    {
        EnsureCollapseStateSyncedWithDoc();
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            return;
        }

        int deletedIndex = _selectedNodeIndex;
        int count = Doc.Nodes.Count;
        bool needMask = (_inspectorLocked && (uint)_lockedNodeIndex < (uint)count) || _collapsedNodeIndices.Count > 0;
        if (needMask)
        {
            bool[] removeMask = new bool[count];
            removeMask[deletedIndex] = true;
            bool expanded = true;
            while (expanded)
            {
                expanded = false;
                for (int i = 0; i < count; i++)
                {
                    if (!removeMask[i])
                    {
                        int p = Doc.Nodes[i].ParentIndex;
                        if (p >= 0 && p < count && removeMask[p])
                        {
                            removeMask[i] = true;
                            expanded = true;
                        }
                    }
                }
            }

            if (_inspectorLocked && (uint)_lockedNodeIndex < (uint)count)
            {
                if (removeMask[_lockedNodeIndex])
                {
                    UnlockInspector();
                }
                else
                {
                    int removedBefore = 0;
                    for (int i = 0; i < _lockedNodeIndex; i++)
                    {
                        if (removeMask[i])
                        {
                            removedBefore++;
                        }
                    }

                    _lockedNodeIndex -= removedBefore;
                }
            }
            else if (_inspectorLocked)
            {
                UnlockInspector();
            }

            if (_collapsedNodeIndices.Count > 0)
            {
                int[] remap = new int[count];
                int nextIdx = 0;
                for (int i = 0; i < count; i++)
                {
                    remap[i] = removeMask[i] ? -1 : nextIdx++;
                }

                HierarchyCollapseSystem.RemapFromTable(_collapsedNodeIndices, remap, _collapseRemapScratch);
            }
        }
        else if (_inspectorLocked)
        {
            UnlockInspector();
        }

        string name = Doc.Nodes[deletedIndex].Name.ToString();
        Doc.RemoveNodeSubtree(deletedIndex);
        PruneCollapsedNodes();
        int nextSel = Doc.Nodes.Count > 0 ? Math.Min(deletedIndex, Doc.Nodes.Count - 1) : -1;
        if (nextSel >= 0)
        {
            nextSel = HierarchyCollapseSystem.ResolveHighestCollapsedAncestor(_collapsedNodeIndices, _uiTreeScratch, nextSel);
        }

        _selectedNodeIndex = nextSel;
        Doc.CommitUndo();
        _layoutDirty = true;
        log.Info($"Deleted UI widget '{name}'.");
    }

    public bool TryUndo()
    {
        EnsureCollapseStateSyncedWithDoc();
        CaptureCollapsedNodeIdentities(_undoCollapseIdentitiesScratch);
        if (!Doc.TryUndo())
        {
            _undoCollapseIdentitiesScratch.Clear();
            return false;
        }

        UnlockInspector();
        RestoreCollapsedNodeIdentities(_undoCollapseIdentitiesScratch);
        _undoCollapseIdentitiesScratch.Clear();
        UpdateHierarchyAllExpandedFlag();
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.Nodes.Count > 0 ? 0 : -1;
        }

        _layoutDirty = true;
        _assetsPreloadDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        EnsureCollapseStateSyncedWithDoc();
        CaptureCollapsedNodeIdentities(_undoCollapseIdentitiesScratch);
        if (!Doc.TryRedo())
        {
            _undoCollapseIdentitiesScratch.Clear();
            return false;
        }

        UnlockInspector();
        RestoreCollapsedNodeIdentities(_undoCollapseIdentitiesScratch);
        _undoCollapseIdentitiesScratch.Clear();
        UpdateHierarchyAllExpandedFlag();
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.Nodes.Count > 0 ? 0 : -1;
        }

        _layoutDirty = true;
        _assetsPreloadDirty = true;
        return true;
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

    private static AssetPickerValueStatus ResolveFontStatus(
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

        if (PreviewStageAssets.IsBuiltInFontKey(trimmed))
        {
            customBadge = "Built-in";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        if (world.Assets.FontByName.Capacity > 0 &&
            AssetSystem.FindFont(in world.Assets, StringId.Hash(trimmed)).IsValid)
        {
            customBadge = "Loaded";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        return AssetPickerValueStatus.MissingOrInvalid;
    }

    private IReadOnlyList<AssetPickerOption> GetUiShaderPickerOptions(AssetBrowserPanel? assetBrowser)
    {
        if (assetBrowser == null)
        {
            return s_builtInUiShaderOptions;
        }

        if (ReferenceEquals(_cachedUiShaderBrowser, assetBrowser) &&
            _cachedUiShaderBrowserRevision == assetBrowser.Revision)
        {
            return _cachedUiShaderOptions;
        }

        IReadOnlyList<AssetPickerOption> projectOptions = assetBrowser.ShaderPickerOptions;
        int extra = 0;
        for (int i = 0; i < projectOptions.Count; i++)
        {
            if (!PreviewStageAssets.IsBuiltInUiShaderKey(projectOptions[i].Value))
            {
                extra++;
            }
        }

        if (extra == 0)
        {
            _cachedUiShaderOptions = s_builtInUiShaderOptions;
        }
        else
        {
            var combined = new AssetPickerOption[s_builtInUiShaderOptions.Length + extra];
            Array.Copy(s_builtInUiShaderOptions, combined, s_builtInUiShaderOptions.Length);
            int write = s_builtInUiShaderOptions.Length;
            for (int i = 0; i < projectOptions.Count; i++)
            {
                if (!PreviewStageAssets.IsBuiltInUiShaderKey(projectOptions[i].Value))
                {
                    combined[write++] = projectOptions[i];
                }
            }

            _cachedUiShaderOptions = combined;
        }

        _cachedUiShaderBrowser = assetBrowser;
        _cachedUiShaderBrowserRevision = assetBrowser.Revision;
        return _cachedUiShaderOptions;
    }

    private static AssetPickerValueStatus ResolveUiShaderStatus(
        in EngineWorld world,
        string? rawValue,
        IReadOnlyList<AssetPickerOption>? options,
        AssetBrowserPanel? assetBrowser,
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

        if (PreviewStageAssets.IsBuiltInUiShaderKey(trimmed))
        {
            customBadge = "Built-in";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        if (IsIndexedProjectShaderPath(assetBrowser, trimmed))
        {
            customBadge = "Project";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        if (world.Assets.ShaderByName.Capacity > 0 &&
            AssetSystem.TryFindShader(in world.Assets, StringId.Hash(trimmed), out _))
        {
            customBadge = "Loaded";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        return AssetPickerValueStatus.MissingOrInvalid;
    }

    private static AssetPickerValueStatus ResolveTextShaderStatus(
        in EngineWorld world,
        string? rawValue,
        IReadOnlyList<AssetPickerOption>? options,
        AssetBrowserPanel? assetBrowser,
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

        if (IsIndexedProjectShaderPath(assetBrowser, trimmed))
        {
            customBadge = "Project";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        if (world.Assets.ShaderByName.Capacity > 0 &&
            AssetSystem.TryFindShader(in world.Assets, StringId.Hash(trimmed), out _))
        {
            customBadge = "Loaded";
            return AssetPickerValueStatus.ResolvedCustom;
        }

        return AssetPickerValueStatus.MissingOrInvalid;
    }

    private static bool IsIndexedProjectShaderPath(AssetBrowserPanel? assetBrowser, string shaderKey)
    {
        if (assetBrowser == null || string.IsNullOrWhiteSpace(shaderKey))
        {
            return false;
        }

        string normalized = shaderKey.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized.Substring(2);
        }

        IReadOnlyList<ProjectAssetItem> shaders = assetBrowser.ShaderAssets;
        StringComparison pathCmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (int i = 0; i < shaders.Count; i++)
        {
            if (string.Equals(shaders[i].CanonicalKey, normalized, StringComparison.Ordinal) ||
                string.Equals(shaders[i].RelativePath, normalized, pathCmp))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetShaderParamsTooltip(string? shaderKey)
    {
        string trimmed = string.IsNullOrWhiteSpace(shaderKey) ? string.Empty : shaderKey.Trim();
        if (string.Equals(trimmed, BuiltInUiShaders.RoundedPanel, StringComparison.Ordinal))
        {
            return "builtin/ui_rounded_panel:\nX = corner radius (px)\nY = border width (px)\nZ = border rim boost (>0 brighter, <0 darker)\nW = vertical gradient strength";
        }

        if (string.Equals(trimmed, BuiltInUiShaders.Sheen, StringComparison.Ordinal))
        {
            return "builtin/ui_sheen:\nX = sweep speed (<=0 defaults to 0.6)\nY = band width (<=0 defaults to 0.18)\nZ = intensity (<=0 defaults to 0.45)\nW = diagonal slope";
        }

        if (string.Equals(trimmed, BuiltInUiShaders.RadialFill, StringComparison.Ordinal))
        {
            return "builtin/ui_radial_fill:\nX = fill fraction [0..1]\nY = start angle offset (turns, 0 = 12 o'clock)\nZ = inner ring radius [0..0.5] (0 = pie, >0 = donut)\nW = direction (>=0 clockwise, <0 counter-clockwise)";
        }

        if (string.Equals(trimmed, BuiltInUiShaders.Gradient, StringComparison.Ordinal))
        {
            return "builtin/ui_gradient:\nX = angle in radians (0 = top-to-bottom)\nY = corner radius (px)\nZ = end-stop brightness factor (<=0 defaults to 0.65)\nW = radial highlight / vignette strength";
        }

        return "Custom float4 [X, Y, Z, W] parameters forwarded to SpriteData.CustomParams (and TextData.CustomParams when Text Shader is set)";
    }

    public void Dispose()
    {
        _layoutArena.Dispose();
        _liveAsset = default;
        _liveState = default;
        _stageAssets = null;
        _projectRoot = string.Empty;
        _collapsedNodeIndices.Clear();
        _collapseRemapScratch.Clear();
        _undoCollapseIdentitiesScratch.Clear();
        _visibleHierarchyNodes.Clear();
        _assetsPreloadDirty = true;
        _initialized = false;
    }

    private void AddNode(UiNodeKind kind)
    {
        int parent = -1;
        if ((uint)_selectedNodeIndex < (uint)Doc.Nodes.Count)
        {
            UiLayoutNodeData sel = Doc.Nodes[_selectedNodeIndex];
            parent = sel.Kind is UiNodeKind.Container or UiNodeKind.ScrollArea
                ? _selectedNodeIndex
                : sel.ParentIndex;
        }
        else if (Doc.Nodes.Count > 0 && Doc.Nodes[0].Kind is UiNodeKind.Container or UiNodeKind.ScrollArea)
        {
            parent = 0;
        }

        int n = Doc.Nodes.Count + 1;
        string id = $"{kind.ToString().ToLowerInvariant()}_{n}";
        UiStyle style = kind switch
        {
            UiNodeKind.Container => UiStyle.DefaultPanel(),
            UiNodeKind.ScrollArea => CreateDefaultScrollStyle(),
            UiNodeKind.Label => UiStyle.DefaultLabel(default, 0.48f),
            UiNodeKind.Button or UiNodeKind.Toggle or UiNodeKind.TextInput => UiStyle.DefaultButton(default),
            UiNodeKind.Slider or UiNodeKind.ProgressBar => UiStyle.DefaultProgressBar(220f, 22f),
            _ => UiStyle.DefaultContainer(),
        };

        if (kind == UiNodeKind.Image)
        {
            style.Width = UiSize.Fixed(64f);
            style.Height = UiSize.Fixed(64f);
            style.BackgroundColor = new ColorF(0.28f, 0.65f, 0.90f, 1f);
        }

        Doc.Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash(id),
            IdText = FixedString64.From(id),
            Name = FixedString64.From($"{kind}{n}"),
            ParentIndex = parent,
            Kind = kind,
            Style = style,
            Text = kind is UiNodeKind.Label or UiNodeKind.Button or UiNodeKind.Toggle or UiNodeKind.TextInput
                ? FixedString256.From($"{kind} {n}")
                : default,
            MinValue = 0f,
            MaxValue = kind == UiNodeKind.ProgressBar ? 100f : 1f,
            DefaultFloat = kind == UiNodeKind.ProgressBar ? 60f : 0.5f,
            DefaultBool = 1,
            Visible = 1,
        });

        _selectedNodeIndex = Doc.Nodes.Count - 1;
        if (parent >= 0)
        {
            ExpandNodeAncestors(parent, includeSelf: true);
        }

        Doc.CommitUndo();
        _layoutDirty = true;
    }

    private static UiStyle CreateDefaultScrollStyle()
    {
        UiStyle s = UiStyle.DefaultPanel();
        s.Width = UiSize.Grow(1f);
        s.Height = UiSize.Fixed(180f);
        s.ClipChildren = 1;
        return s;
    }

    private void RebuildLiveLayout()
    {
        ulong needed = Math.Max(
            256UL * 1024UL,
            (ulong)Doc.Nodes.Count * (ulong)(sizeof(UiLayoutNodeData) + sizeof(UiLayoutWidgetRuntime) + 64) + 65536UL);
        if ((nuint)needed > _layoutArena.Capacity)
        {
            LinearArena grown = LinearArena.Create((nuint)needed, StringId.Hash("UiWorkspaceLayout").Value);
            _layoutArena.Dispose();
            _layoutArena = grown;
        }
        else
        {
            _layoutArena.Reset();
        }

        _liveAsset = Doc.MaterializeIntoArena(ref _layoutArena);
        _liveState = UiLayoutSystem.CreateState(ref _layoutArena, in _liveAsset);
        if (_selectedNodeIndex >= Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.Nodes.Count > 0 ? Doc.Nodes.Count - 1 : -1;
        }

        _layoutDirty = false;
    }

    internal bool TryGetNodeCanvasCenter(string idText, out Vec2 center)
    {
        StringId id = StringId.Hash(idText);
        for (int i = 1; i < _uiCtx.NodeCount; i++)
        {
            ref readonly UiNodeData n = ref _uiCtx.Nodes[i];
            if (n.Id == id)
            {
                Vec4 r = n.ResolvedRect;
                center = new Vec2(r.X + r.Z * 0.5f, r.Y + r.W * 0.5f);
                return true;
            }
        }

        center = Vec2.Zero;
        return false;
    }

    private bool TryGetNodeResolvedHeight(StringId id, out float height)
    {
        if (id.IsValid)
        {
            for (int i = 1; i < _uiCtx.NodeCount; i++)
            {
                if (_uiCtx.Nodes[i].Id == id)
                {
                    height = _uiCtx.Nodes[i].ResolvedRect.W;
                    return true;
                }
            }
        }

        height = 0f;
        return false;
    }

    internal bool TryGetLiveTextInput(string idText, out string text)
    {
        if (UiLayoutSystem.TryGetTextInput(in _liveState, StringId.Hash(idText), out FixedString256 val))
        {
            text = val.ToString();
            return true;
        }

        text = string.Empty;
        return false;
    }

    private void ClearPreviewKeys()
    {
        _previewInput.SetKey(KeyCode.Backspace, false);
        _previewInput.SetKey(KeyCode.Delete, false);
        _previewInput.SetKey(KeyCode.Left, false);
        _previewInput.SetKey(KeyCode.Right, false);
        _previewInput.SetKey(KeyCode.Up, false);
        _previewInput.SetKey(KeyCode.Down, false);
        _previewInput.SetKey(KeyCode.Home, false);
        _previewInput.SetKey(KeyCode.End, false);
        _previewInput.SetKey(KeyCode.Return, false);
        _previewInput.SetKey(KeyCode.KpEnter, false);
        _previewInput.SetKey(KeyCode.Escape, false);
        _previewInput.SetKey(KeyCode.Space, false);
        _previewInput.SetKey(KeyCode.Tab, false);
        _previewInput.SetKey(KeyCode.LeftShift, false);
        _previewInput.SetKey(KeyCode.RightShift, false);
    }

    private bool MatchesUiSearch(string name, string idText)
    {
        if (string.IsNullOrWhiteSpace(_hierarchySearch))
        {
            return true;
        }

        return name.Contains(_hierarchySearch, StringComparison.OrdinalIgnoreCase) ||
               idText.Contains(_hierarchySearch, StringComparison.OrdinalIgnoreCase);
    }

    private void CountUiSearchMatches(out int matched, out int total)
    {
        matched = 0;
        total = Doc.Nodes.Count;
        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            UiLayoutNodeData node = Doc.Nodes[i];
            string name = node.Name.Length > 0 ? node.Name.ToString() : string.Empty;
            string id = node.IdText.Length > 0 ? node.IdText.ToString() : string.Empty;
            if (MatchesUiSearch(name, id))
            {
                matched++;
            }
        }
    }

    private static void DrawUiModifiedAccent(bool modified)
    {
        if (!modified)
        {
            return;
        }

        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        float leftX = ImGui.GetWindowPos().X + MathF.Max(2f, ImGui.GetStyle().WindowPadding.X - 5f);
        EditorUi.DrawModifiedAccentBar(new Vector2(leftX, itemMin.Y), new Vector2(leftX + 2f, itemMax.Y));
    }

    private void CaptureCollapsedNodeIdentities(List<HierarchyCollapsedIdentity> dst)
    {
        dst.Clear();
        if (_collapsedNodeIndices.Count == 0)
        {
            return;
        }

        List<UiLayoutNodeData> nodes = Doc.Nodes;
        int count = nodes.Count;
        foreach (int idx in _collapsedNodeIndices)
        {
            if ((uint)idx >= (uint)count)
            {
                continue;
            }

            UiLayoutNodeData target = nodes[idx];
            StringId targetId = target.IdText.Length > 0 ? target.IdText.ToStringId() : target.Id;
            int rank = 0;
            for (int j = 0; j < idx; j++)
            {
                StringId otherId = nodes[j].IdText.Length > 0 ? nodes[j].IdText.ToStringId() : nodes[j].Id;
                if (otherId == targetId && nodes[j].Name.Equals(target.Name))
                {
                    rank++;
                }
            }

            dst.Add(new HierarchyCollapsedIdentity(targetId, target.Name, rank));
        }
    }

    private void RestoreCollapsedNodeIdentities(List<HierarchyCollapsedIdentity> saved)
    {
        _collapsedNodeIndices.Clear();
        if (saved.Count == 0)
        {
            return;
        }

        RebuildUiTreeScratch();
        List<UiLayoutNodeData> nodes = Doc.Nodes;
        int count = nodes.Count;
        for (int s = 0; s < saved.Count; s++)
        {
            HierarchyCollapsedIdentity ident = saved[s];
            int seen = 0;
            int fallbackIdx = -1;
            for (int i = 0; i < count; i++)
            {
                StringId nodeId = nodes[i].IdText.Length > 0 ? nodes[i].IdText.ToStringId() : nodes[i].Id;
                if (nodeId == ident.Id && nodes[i].Name.Equals(ident.Name))
                {
                    if (seen == ident.OccurrenceRank)
                    {
                        if (_uiTreeScratch.HasChildren(i))
                        {
                            _collapsedNodeIndices.Add(i);
                        }

                        fallbackIdx = -1;
                        break;
                    }

                    if (fallbackIdx < 0 && _uiTreeScratch.HasChildren(i) && !_collapsedNodeIndices.Contains(i))
                    {
                        fallbackIdx = i;
                    }

                    seen++;
                }
            }

            if (fallbackIdx >= 0)
            {
                _collapsedNodeIndices.Add(fallbackIdx);
            }
        }
    }

    private void EnsureCollapseStateSyncedWithDoc()
    {
        if (_lastObservedDocLoadRevision != Doc.LoadRevision)
        {
            _collapsedNodeIndices.Clear();
            _visibleHierarchyNodes.Clear();
            _hierarchyAllExpanded = true;
            _lastObservedDocLoadRevision = Doc.LoadRevision;
        }
    }

    private void RebuildUiTreeScratch()
    {
        int count = Doc.Nodes.Count;
        _uiTreeScratch.BeginBuild(count);
        for (int i = 0; i < count; i++)
        {
            _uiTreeScratch.SetParent(i, Doc.Nodes[i].ParentIndex);
        }

        _uiTreeScratch.FinishBuild();
    }

    private void RebuildUiTreeAndPrune()
    {
        RebuildUiTreeScratch();
        HierarchyCollapseSystem.Prune(_collapsedNodeIndices, _uiTreeScratch, _collapseRemapScratch);
        UpdateHierarchyAllExpandedFlag();
    }

    private void PruneCollapsedNodes()
    {
        EnsureCollapseStateSyncedWithDoc();
        RebuildUiTreeAndPrune();
    }

    private void UpdateHierarchyAllExpandedFlag()
    {
        if (_collapsedNodeIndices.Count == 0)
        {
            _hierarchyAllExpanded = true;
            return;
        }

        int parentCount = 0;
        for (int i = 0; i < _uiTreeScratch.Count; i++)
        {
            if (_uiTreeScratch.HasChildren(i))
            {
                parentCount++;
            }
        }

        _hierarchyAllExpanded = parentCount == 0 || _collapsedNodeIndices.Count < parentCount;
    }

    private void ComputeUiSearchMatchMask(bool hasSearch)
    {
        int count = Doc.Nodes.Count;
        if (_uiSearchMatchMask.Length < count)
        {
            _uiSearchMatchMask = new byte[Math.Max(32, count * 2)];
        }

        if (!hasSearch)
        {
            for (int i = 0; i < count; i++)
            {
                _uiSearchMatchMask[i] = 3;
            }

            return;
        }

        for (int i = 0; i < count; i++)
        {
            UiLayoutNodeData node = Doc.Nodes[i];
            string name = node.Name.Length > 0 ? node.Name.ToString() : string.Empty;
            string id = node.IdText.Length > 0 ? node.IdText.ToString() : string.Empty;
            _uiSearchMatchMask[i] = MatchesUiSearch(name, id) ? (byte)1 : (byte)0;
        }

        for (int i = 0; i < count; i++)
        {
            if (_uiTreeScratch.IsRoot(i))
            {
                PropagateUiSearchMask(i, 0);
            }
        }
    }

    private bool PropagateUiSearchMask(int index, int depth)
    {
        if ((uint)index >= (uint)_uiTreeScratch.Count || depth > HierarchyTreeIndex.MaxDepth)
        {
            return false;
        }

        bool anyDescendant = false;
        if (depth < HierarchyTreeIndex.MaxDepth)
        {
            int child = _uiTreeScratch.GetFirstChild(index);
            while (child >= 0)
            {
                if (PropagateUiSearchMask(child, depth + 1))
                {
                    anyDescendant = true;
                }

                child = _uiTreeScratch.GetNextSibling(child);
            }
        }

        if (anyDescendant)
        {
            _uiSearchMatchMask[index] |= 2;
        }

        return _uiSearchMatchMask[index] != 0;
    }

    private bool HasSearchMatchInSelfOrDescendants(int index)
    {
        return (uint)index < (uint)_uiSearchMatchMask.Length && _uiSearchMatchMask[index] != 0;
    }

    private bool HasSearchMatchInDescendants(int index)
    {
        return (uint)index < (uint)_uiSearchMatchMask.Length && (_uiSearchMatchMask[index] & 2) != 0;
    }

    private void CollectVisibleUiNodesIntoList(bool hasSearch)
    {
        _visibleHierarchyNodes.Clear();
        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            if (_uiTreeScratch.IsRoot(i))
            {
                CollectVisibleUiSubtree(i, 0, hasSearch);
            }
        }
    }

    private void CollectVisibleUiSubtree(int index, int depth, bool hasSearch)
    {
        if ((uint)index >= (uint)Doc.Nodes.Count || depth > HierarchyTreeIndex.MaxDepth)
        {
            return;
        }

        if (hasSearch && !HasSearchMatchInSelfOrDescendants(index))
        {
            return;
        }

        _visibleHierarchyNodes.Add(index);

        bool hasChildren = depth < HierarchyTreeIndex.MaxDepth && _uiTreeScratch.HasChildren(index);
        bool isCollapsed = hasChildren && _collapsedNodeIndices.Contains(index);
        bool effectiveExpanded = !isCollapsed || (hasSearch && HasSearchMatchInDescendants(index));
        if (hasChildren && effectiveExpanded)
        {
            int child = _uiTreeScratch.GetFirstChild(index);
            while (child >= 0)
            {
                CollectVisibleUiSubtree(child, depth + 1, hasSearch);
                child = _uiTreeScratch.GetNextSibling(child);
            }
        }
    }

    private void DrawUiTreeNode(int index, int depth, bool hasSearch, bool ancestorHidden, EditorConsoleLog log, ref bool treeMutated)
    {
        if (treeMutated || (uint)index >= (uint)Doc.Nodes.Count || depth > HierarchyTreeIndex.MaxDepth)
        {
            return;
        }

        if (hasSearch && !HasSearchMatchInSelfOrDescendants(index))
        {
            return;
        }

        UiLayoutNodeData node = Doc.Nodes[index];
        string label = node.Name.Length > 0 ? node.Name.ToString() : node.IdText.ToString();
        bool hasChildren = depth < HierarchyTreeIndex.MaxDepth && _uiTreeScratch.HasChildren(index);
        int descendantCount = hasChildren ? _uiTreeScratch.GetDescendantCount(index) : 0;
        bool isCollapsed = hasChildren && _collapsedNodeIndices.Contains(index);
        bool searchForcedOpen = hasChildren && hasSearch && HasSearchMatchInDescendants(index);
        bool effectiveExpanded = !isCollapsed || searchForcedOpen;

        _visibleHierarchyNodes.Add(index);

        ImGui.PushID(index);
        try
        {
            bool vis = node.Visible != 0;
            bool effectivelyVisible = vis && !ancestorHidden;
            bool selected = _selectedNodeIndex == index;
            HierarchyRowResult rowRes = EditorUi.DrawHierarchyRow(
                _hierarchyRowCounter++,
                depth,
                GetUiKindIcon(node.Kind),
                GetUiKindColor(node.Kind),
                label,
                selected,
                muted: !effectivelyVisible,
                showEye: true,
                ref vis,
                showFocusButton: false,
                contextPopupId: "UiNodeRowCtx",
                tooltip: $"{node.Kind} · id: {node.IdText}",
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
                    _collapsedNodeIndices.Remove(index);
                    isCollapsed = false;
                }
                else
                {
                    _collapsedNodeIndices.Add(index);
                    isCollapsed = true;
                }

                effectiveExpanded = !isCollapsed;
                UpdateHierarchyAllExpandedFlag();
            }

            if (rowRes.VisibilityToggled)
            {
                node.Visible = (byte)(vis ? 1 : 0);
                Doc.Nodes[index] = node;
                Doc.CommitUndo();
                _layoutDirty = true;
            }

            if (rowRes.SelectedClicked)
            {
                _selectedNodeIndex = index;
            }

            if (ImGui.BeginPopup("UiNodeRowCtx"))
            {
                _selectedNodeIndex = index;
                if (hasChildren && !searchForcedOpen)
                {
                    string toggleLabel = isCollapsed
                        ? $"{EditorIcons.ChevronRight}  Expand ({descendantCount})"
                        : $"{EditorIcons.ChevronDown}  Collapse ({descendantCount})";
                    if (ImGui.MenuItem(toggleLabel))
                    {
                        if (isCollapsed)
                        {
                            _collapsedNodeIndices.Remove(index);
                            isCollapsed = false;
                        }
                        else
                        {
                            _collapsedNodeIndices.Add(index);
                            isCollapsed = true;
                        }

                        effectiveExpanded = !isCollapsed;
                        UpdateHierarchyAllExpandedFlag();
                    }

                    ImGui.Separator();
                }

                if (ImGui.MenuItem(EditorIcons.Copy + "  Duplicate", "Ctrl+D"))
                {
                    DuplicateSelected(log);
                    treeMutated = true;
                }

                if (ImGui.MenuItem(EditorIcons.ArrowUp + "  Move Up"))
                {
                    _selectedNodeIndex = MoveNodeSibling(index, -1);
                    Doc.CommitUndo();
                    _layoutDirty = true;
                    treeMutated = true;
                }

                if (ImGui.MenuItem(EditorIcons.ArrowDown + "  Move Down"))
                {
                    _selectedNodeIndex = MoveNodeSibling(index, 1);
                    Doc.CommitUndo();
                    _layoutDirty = true;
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
                        ? EditorIcons.EyeOff + "  Hide Widget & Children"
                        : EditorIcons.Eye + "  Show Widget & Children";
                }
                else
                {
                    visMenuLabel = vis
                        ? EditorIcons.EyeOff + "  Hide Widget"
                        : EditorIcons.Eye + "  Show Widget";
                }

                if (ImGui.MenuItem(visMenuLabel))
                {
                    UiLayoutNodeData cur = Doc.Nodes[index];
                    cur.Visible = (byte)(cur.Visible != 0 ? 0 : 1);
                    Doc.Nodes[index] = cur;
                    Doc.CommitUndo();
                    _layoutDirty = true;
                    vis = cur.Visible != 0;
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
                int child = _uiTreeScratch.GetFirstChild(index);
                while (child >= 0 && !treeMutated)
                {
                    DrawUiTreeNode(child, depth + 1, hasSearch, childAncestorHidden, log, ref treeMutated);
                    child = _uiTreeScratch.GetNextSibling(child);
                }
            }
        }
        finally
        {
            ImGui.PopID();
        }
    }

    private static string GetUiKindIcon(UiNodeKind kind) => kind switch
    {
        UiNodeKind.Container => EditorIcons.PanelTop,
        UiNodeKind.ScrollArea => EditorIcons.Scroll,
        UiNodeKind.Label => EditorIcons.Type,
        UiNodeKind.Image => EditorIcons.Image,
        UiNodeKind.Button => EditorIcons.MousePointerClick,
        UiNodeKind.Toggle => EditorIcons.ToggleRight,
        UiNodeKind.Slider => EditorIcons.Sliders,
        UiNodeKind.ProgressBar => EditorIcons.Gauge,
        UiNodeKind.TextInput => EditorIcons.TextCursorInput,
        _ => EditorIcons.Box,
    };

    private static Vector4 GetUiKindColor(UiNodeKind kind) => kind switch
    {
        UiNodeKind.Container or UiNodeKind.ScrollArea => EditorTheme.KindUiContainer,
        UiNodeKind.Button or UiNodeKind.Toggle => EditorTheme.KindUiAction,
        UiNodeKind.Slider or UiNodeKind.ProgressBar or UiNodeKind.TextInput => EditorTheme.KindUiInput,
        UiNodeKind.Image => EditorTheme.KindSprite2D,
        _ => EditorTheme.KindText,
    };

    private int FindDocNodeById(StringId id)
    {
        if (!id.IsValid)
        {
            return -1;
        }

        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            StringId nodeId = Doc.Nodes[i].IdText.Length > 0 ? Doc.Nodes[i].IdText.ToStringId() : Doc.Nodes[i].Id;
            if (nodeId == id)
            {
                return i;
            }
        }

        return -1;
    }

    public static Vector4 ComputeParentInnerRect(in UiNodeData parent)
    {
        float ix = parent.ResolvedRect.X + parent.Style.Padding.Left;
        float iy = parent.ResolvedRect.Y + parent.Style.Padding.Bottom;
        float iw = MathF.Max(0f, parent.ResolvedRect.Z - parent.Style.Padding.Left - parent.Style.Padding.Right);
        float ih = MathF.Max(0f, parent.ResolvedRect.W - parent.Style.Padding.Bottom - parent.Style.Padding.Top);
        return new Vector4(ix, iy, iw, ih);
    }

    public static Vector2 ComputeAnchorScreenPoint(UiAnchor anchor, Vector2 rectMin, Vector2 rectMax)
    {
        float cx = (rectMin.X + rectMax.X) * 0.5f;
        float cy = (rectMin.Y + rectMax.Y) * 0.5f;
        return anchor switch
        {
            UiAnchor.TopLeft => new Vector2(rectMin.X, rectMin.Y),
            UiAnchor.TopCenter => new Vector2(cx, rectMin.Y),
            UiAnchor.TopRight => new Vector2(rectMax.X, rectMin.Y),
            UiAnchor.MiddleLeft => new Vector2(rectMin.X, cy),
            UiAnchor.Center => new Vector2(cx, cy),
            UiAnchor.MiddleRight => new Vector2(rectMax.X, cy),
            UiAnchor.BottomLeft => new Vector2(rectMin.X, rectMax.Y),
            UiAnchor.BottomCenter => new Vector2(cx, rectMax.Y),
            UiAnchor.BottomRight => new Vector2(rectMax.X, rectMax.Y),
            _ => new Vector2(rectMin.X, rectMin.Y),
        };
    }

    private static bool DrawAnchorPresetGrid(ref UiAnchor anchor)
    {
        bool changed = false;
        ImGui.PushID("UiAnchorPresetGrid");

        const float CellW = 24f;
        const float CellH = 20f;
        const float Gap = 2f;

        Vector2 gridOrigin = ImGui.GetCursorScreenPos();
        ImDrawListPtr draw = ImGui.GetWindowDrawList();

        // Compact 3x3 visual preset grid (TopLeft..BottomRight)
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                if (col > 0)
                {
                    ImGui.SameLine(0f, Gap);
                }

                UiAnchor cellAnchor = (UiAnchor)(1 + row * 3 + col);
                bool active = anchor == cellAnchor;
                Vector2 min = ImGui.GetCursorScreenPos();
                Vector2 max = min + new Vector2(CellW, CellH);

                ImGui.PushID((int)cellAnchor);
                bool clicked = ImGui.InvisibleButton("##anc", new Vector2(CellW, CellH));
                bool hovered = ImGui.IsItemHovered();
                ImGui.PopID();

                if (clicked && anchor != cellAnchor)
                {
                    anchor = cellAnchor;
                    changed = true;
                }

                EditorUi.Tooltip(s_anchorNames[(int)cellAnchor]);

                Vector4 bg = active
                    ? EditorTheme.AccentSoftBg
                    : (hovered ? EditorTheme.BgButtonHover : EditorTheme.BgInput);
                Vector4 border = active ? EditorTheme.AccentPrimary : EditorTheme.BorderSubtle;

                draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), 3f);
                draw.AddRect(min, max, EditorTheme.ColorU32(border), 3f, ImDrawFlags.None, 1f);

                // Tiny schematic anchor dot inside the cell
                float dotX = min.X + 5f + col * ((CellW - 10f) * 0.5f);
                float dotY = min.Y + 5f + row * ((CellH - 10f) * 0.5f);
                draw.AddRect(min + new Vector2(4f, 4f), max - new Vector2(4f, 4f), EditorTheme.ColorU32(EditorTheme.TextMuted, 0.35f), 1f, ImDrawFlags.None, 1f);
                draw.AddCircleFilled(
                    new Vector2(dotX, dotY),
                    active ? 2.6f : 2.0f,
                    EditorTheme.ColorU32(active ? EditorTheme.Warning : EditorTheme.TextSecondary),
                    10);
            }
        }

        // Right of the 3x3 grid: Flow (None) pill + current anchor name
        Vector2 afterGridPos = ImGui.GetCursorScreenPos();
        float gridRightX = gridOrigin.X + CellW * 3f + Gap * 2f + 8f;
        ImGui.SetCursorScreenPos(new Vector2(gridRightX, gridOrigin.Y));

        bool isFlow = anchor == UiAnchor.None;
        if (EditorUi.IconTogglePill("AnchorFlowNone", EditorIcons.List, "Flow", ref isFlow, "Use normal parent Flexbox flow (UiAnchor.None)", height: 22f))
        {
            if (isFlow && anchor != UiAnchor.None)
            {
                anchor = UiAnchor.None;
                changed = true;
            }
            else if (!isFlow && anchor == UiAnchor.None)
            {
                anchor = UiAnchor.Center;
                changed = true;
            }
        }

        ImGui.SetCursorScreenPos(new Vector2(gridRightX, gridOrigin.Y + 26f));
        bool sm = EditorUi.PushFontSize(12.0f);
        ImGui.PushStyleColor(ImGuiCol.Text, anchor == UiAnchor.None ? EditorTheme.TextMuted : EditorTheme.AccentBright);
        int anchorIdx = (uint)anchor < (uint)s_anchorNames.Length ? (int)anchor : 0;
        ImGui.TextUnformatted(s_anchorNames[anchorIdx]);
        ImGui.PopStyleColor();
        EditorUi.PopFont(sm);

        // Restore cursor neatly below the 3x3 grid and commit table cell bounds (ImGui 1.92 requirement)
        ImGui.SetCursorScreenPos(new Vector2(gridOrigin.X, MathF.Max(afterGridPos.Y, gridOrigin.Y + CellH * 3f + Gap * 2f + 2f)));
        ImGui.Dummy(Vector2.Zero);
        ImGui.PopID();
        return changed;
    }

    private static void DrawAnchorPinOverlay(
        ImDrawListPtr draw,
        UiAnchor anchor,
        Vector2 parentMin,
        Vector2 parentMax,
        Vector2 widgetMin,
        Vector2 widgetMax,
        Vec2 anchorOffset)
    {
        Vector2 pinPt = ComputeAnchorScreenPoint(anchor, parentMin, parentMax);
        Vector2 widgetPt = ComputeAnchorScreenPoint(anchor, widgetMin, widgetMax);
        uint pinCol = EditorTheme.ColorU32(EditorTheme.Warning, 0.95f);
        uint lineCol = EditorTheme.ColorU32(EditorTheme.Warning, 0.65f);

        // Dashed offset line when offset separates pin from widget reference point
        Vector2 diff = widgetPt - pinPt;
        float dist = diff.Length();
        if (dist > 3f)
        {
            Vector2 dir = diff / dist;
            const float DashLen = 5f;
            const float GapLen = 4f;
            for (float d = 0f; d < dist; d += DashLen + GapLen)
            {
                float d1 = MathF.Min(dist, d + DashLen);
                draw.AddLine(pinPt + dir * d, pinPt + dir * d1, lineCol, 1.3f);
            }

            if (MathF.Abs(anchorOffset.X) > 0.5f || MathF.Abs(anchorOffset.Y) > 0.5f)
            {
                Vector2 mid = (pinPt + widgetPt) * 0.5f + new Vector2(6f, -8f);
                string offTxt = $"{anchorOffset.X:+0;-0;0}, {anchorOffset.Y:+0;-0;0}";
                bool sm = EditorUi.PushFontSize(11.0f);
                Vector2 tsz = ImGui.CalcTextSize(offTxt);
                draw.AddRectFilled(mid - new Vector2(4f, 1f), mid + tsz + new Vector2(4f, 2f), EditorTheme.ColorU32(new Vector4(0.08f, 0.08f, 0.10f, 0.88f)), 3f);
                draw.AddText(mid, pinCol, offTxt);
                EditorUi.PopFont(sm);
            }
        }

        // Crisp 4-petal Unity-style anchor pin crosshair at parent anchor point
        const float Arm = 7f;
        const float Inner = 3f;
        draw.AddTriangleFilled(pinPt + new Vector2(-Inner, -Arm), pinPt + new Vector2(Inner, -Arm), pinPt + new Vector2(0f, -Inner + 1f), pinCol);
        draw.AddTriangleFilled(pinPt + new Vector2(-Inner, Arm), pinPt + new Vector2(Inner, Arm), pinPt + new Vector2(0f, Inner - 1f), pinCol);
        draw.AddTriangleFilled(pinPt + new Vector2(-Arm, -Inner), pinPt + new Vector2(-Arm, Inner), pinPt + new Vector2(-Inner + 1f, 0f), pinCol);
        draw.AddTriangleFilled(pinPt + new Vector2(Arm, -Inner), pinPt + new Vector2(Arm, Inner), pinPt + new Vector2(Inner - 1f, 0f), pinCol);
        draw.AddCircleFilled(pinPt, 2.2f, EditorTheme.ColorU32(EditorTheme.TextPrimary), 10);
    }

    private static Vector2 UiRectToScreenMin(in Vec4 rect, Vector2 vpMin, float sx, float sy, float virtualHeight)
    {
        return new Vector2(
            vpMin.X + rect.X * sx,
            vpMin.Y + (virtualHeight - (rect.Y + rect.W)) * sy);
    }

    private static Vector2 UiRectToScreenMax(in Vec4 rect, Vector2 vpMin, float sx, float sy, float virtualHeight)
    {
        return new Vector2(
            vpMin.X + (rect.X + rect.Z) * sx,
            vpMin.Y + (virtualHeight - rect.Y) * sy);
    }
}
