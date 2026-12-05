using System;
using System.Numerics;
using BringEditor.Core;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using Hexa.NET.ImGui;

namespace BringEditor.Workspaces;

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

    public readonly UiDocument Doc = new();

    private SceneId _uiScene;
    private CameraHandle _uiCamera;
    private UiContext _uiCtx;
    private LinearArena _layoutArena;
    private UiLayoutAsset _liveAsset;
    private UiLayoutState _liveState;
    private InputState _previewInput;

    private int _resolutionPresetIndex;
    private int _canvasWidth = 1280;
    private int _canvasHeight = 720;
    private bool _interactivePreview;
    private bool _showOverlays = true;
    private bool _layoutDirty = true;
    private bool _isActive;
    private bool _initialized;
    private bool _previewMouseDragging;

    private int _selectedNodeIndex = -1;
    private string _lastInteractionNote = "Design mode (click widgets to select)";

    public int CanvasWidth => _canvasWidth;

    public int CanvasHeight => _canvasHeight;

    public bool InteractivePreview
    {
        get => _interactivePreview;
        set => _interactivePreview = value;
    }

    public bool WantsOsTextInput => _isActive && _interactivePreview && _uiCtx.WantsOsTextInput != 0;

    public int SelectedNodeIndex => _selectedNodeIndex;

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc, PreviewStageAssets stageAssets)
    {
        if (_initialized)
        {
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
            baseOrderInLayer: 100);

        _layoutArena = LinearArena.Create(256 * 1024, StringId.Hash("UiWorkspaceLayout").Value);

        _uiCamera = CameraSystem.CreateOrthographicUI(
            ref world.Cameras,
            _canvasWidth,
            _canvasHeight,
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
        _selectedNodeIndex = Doc.Nodes.Count > 0 ? 0 : -1;
        _initialized = true;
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
        _layoutDirty = true;
    }

    public void GetActiveLightingAndPostFx(out SceneLighting lighting, out PostFxSettings postFx)
    {
        lighting = SceneLighting.Default;
        postFx = PostFxSettings.Disabled;
    }

    public void StepAndSync(
        ref EngineWorld world,
        in InputState rawPlatformInput,
        Vector2 vpMin,
        Vector2 vpSize,
        bool viewportHovered,
        float dt)
    {
        if (!_initialized)
        {
            return;
        }

        if (_layoutDirty)
        {
            RebuildLiveLayout();
        }

        // Keep orthographic UI camera aligned with current canvas preset dimensions
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, _uiCamera);
        if (cam != null)
        {
            cam->OrthoHeight = _canvasHeight;
            cam->Position = new Vec3(_canvasWidth * 0.5f, _canvasHeight * 0.5f, 10f);
            cam->LookTarget = new Vec3(_canvasWidth * 0.5f, _canvasHeight * 0.5f, 0f);
            cam->Enabled = (byte)(_isActive ? 1 : 0);
        }

        if (!_isActive)
        {
            return;
        }

        // Build input state for UI layout preview (only feeds real pointer/keyboard when InteractivePreview is ON)
        _previewInput.BeginFrame();
        if (_interactivePreview && vpSize.X > 1f && vpSize.Y > 1f)
        {
            bool lmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
            if (viewportHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _previewMouseDragging = true;
            }
            else if (!lmbDown)
            {
                _previewMouseDragging = false;
            }

            if (viewportHovered || _previewMouseDragging)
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

            if ((viewportHovered || _previewMouseDragging) && lmbDown)
            {
                _previewInput.MouseButtonsDown |= 1u;
            }
            else
            {
                _previewInput.MouseButtonsDown &= ~1u;
            }

            if (viewportHovered)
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

        UiSystem.BeginFrame(ref _uiCtx, in _previewInput, _canvasWidth, _canvasHeight, dt, _canvasWidth, _canvasHeight);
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
        }

        UiSystem.BeginFrame(ref _uiCtx, in input, _canvasWidth, _canvasHeight, dt, _canvasWidth, _canvasHeight);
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

        // Design-mode click picking
        if (!_interactivePreview && viewportHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Vector2 mouse = ImGui.GetMousePos();
            float uiX = ((mouse.X - vpMin.X) / vpSize.X) * _canvasWidth;
            float uiY = (1f - (mouse.Y - vpMin.Y) / vpSize.Y) * _canvasHeight;
            _selectedNodeIndex = PickNodeAtCanvasPoint(uiX, uiY);
        }

        if (!_showOverlays || _interactivePreview)
        {
            return;
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(vpMin, vpMin + vpSize, true);

        float sx = vpSize.X / Math.Max(1, _canvasWidth);
        float sy = vpSize.Y / Math.Max(1, _canvasHeight);

        // Subtle guides for all nodes
        for (int i = 1; i < _uiCtx.NodeCount; i++)
        {
            ref readonly UiNodeData n = ref _uiCtx.Nodes[i];
            int docIdx = FindDocNodeById(n.Id);
            bool selected = docIdx >= 0 && docIdx == _selectedNodeIndex;
            Vector2 rMin = UiRectToScreenMin(in n.ResolvedRect, vpMin, sx, sy);
            Vector2 rMax = UiRectToScreenMax(in n.ResolvedRect, vpMin, sx, sy);

            if (!selected)
            {
                draw.AddRect(rMin, rMax, ImGuiFieldHelpers.PackRgba(120, 150, 190, 55), 0f, ImDrawFlags.None, 1f);
                continue;
            }

            // Highlight selected widget rect
            uint selCol = ImGuiFieldHelpers.PackRgba(64, 224, 255, 245);
            draw.AddRect(rMin, rMax, selCol, 0f, ImDrawFlags.None, 2.2f);

            // Corner handles
            const float HandleHalf = 3.5f;
            draw.AddRectFilled(rMin - new Vector2(HandleHalf, HandleHalf), rMin + new Vector2(HandleHalf, HandleHalf), selCol);
            draw.AddRectFilled(rMax - new Vector2(HandleHalf, HandleHalf), rMax + new Vector2(HandleHalf, HandleHalf), selCol);
            draw.AddRectFilled(new Vector2(rMax.X - HandleHalf, rMin.Y - HandleHalf), new Vector2(rMax.X + HandleHalf, rMin.Y + HandleHalf), selCol);
            draw.AddRectFilled(new Vector2(rMin.X - HandleHalf, rMax.Y - HandleHalf), new Vector2(rMin.X + HandleHalf, rMax.Y + HandleHalf), selCol);

            // Clip rect outline (amber) if clipped
            if (n.HasResolvedClip != 0)
            {
                Vector2 cMin = UiRectToScreenMin(in n.ResolvedClip, vpMin, sx, sy);
                Vector2 cMax = UiRectToScreenMax(in n.ResolvedClip, vpMin, sx, sy);
                draw.AddRect(cMin, cMax, ImGuiFieldHelpers.PackRgba(255, 184, 52, 220), 0f, ImDrawFlags.None, 1.5f);
            }

            // Anchor & rect badge
            UiLayoutNodeData docNode = Doc.Nodes[docIdx];
            string badge = $"{docNode.Name} [{docNode.Style.Anchor}] {n.ResolvedRect.Z:F0}x{n.ResolvedRect.W:F0}";
            Vector2 badgePos = new Vector2(rMin.X, Math.Max(vpMin.Y + 2f, rMin.Y - 18f));
            Vector2 textSize = ImGui.CalcTextSize(badge);
            draw.AddRectFilled(badgePos - new Vector2(3f, 1f), badgePos + textSize + new Vector2(4f, 2f), ImGuiFieldHelpers.PackRgba(12, 24, 36, 220), 3f);
            draw.AddText(badgePos, selCol, badge);
        }

        draw.PopClipRect();
    }

    public void DrawViewportToolbar()
    {
        ImGui.SetNextItemWidth(175f);
        if (ImGui.Combo("##UiResPreset", ref _resolutionPresetIndex, s_presetLabels, s_presetLabels.Length))
        {
            if (_resolutionPresetIndex < 4)
            {
                _canvasWidth = s_presetWidths[_resolutionPresetIndex];
                _canvasHeight = s_presetHeights[_resolutionPresetIndex];
            }
        }

        if (_resolutionPresetIndex == 4)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(65f);
            if (ImGui.InputInt("##CW", ref _canvasWidth, 0))
            {
                _canvasWidth = Math.Clamp(_canvasWidth, 320, 4096);
            }

            ImGui.SameLine();
            ImGui.Text("x");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(65f);
            if (ImGui.InputInt("##CH", ref _canvasHeight, 0))
            {
                _canvasHeight = Math.Clamp(_canvasHeight, 240, 2160);
            }
        }

        ImGui.SameLine();
        if (ImGui.Checkbox("Interactive Preview", ref _interactivePreview))
        {
            _lastInteractionNote = _interactivePreview ? "Interactive Preview ON (click/drag widgets live)" : "Design mode (click widgets to select)";
        }

        ImGui.SameLine();
        ImGui.Checkbox("Overlays", ref _showOverlays);

        ImGui.SameLine();
        ImGuiFieldHelpers.TextDisabledUnformatted($"| {_canvasWidth}x{_canvasHeight} | {_lastInteractionNote}");
    }

    public void DrawHierarchyPanel(EditorConsoleLog log)
    {
        if (!ImGui.Begin("Hierarchy"))
        {
            ImGui.End();
            return;
        }

        if (ImGui.Button("+ Widget"))
        {
            ImGui.OpenPopup("AddUiWidgetPopup");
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

        ImGui.SameLine();
        if (ImGui.SmallButton("Up") && (uint)_selectedNodeIndex < (uint)Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.MoveNodeSibling(_selectedNodeIndex, -1);
            Doc.CommitUndo();
            _layoutDirty = true;
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Dn") && (uint)_selectedNodeIndex < (uint)Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.MoveNodeSibling(_selectedNodeIndex, 1);
            Doc.CommitUndo();
            _layoutDirty = true;
        }

        if (ImGui.BeginPopup("AddUiWidgetPopup"))
        {
            for (int k = 0; k < s_nodeKindNames.Length; k++)
            {
                if (ImGui.MenuItem(s_nodeKindNames[k]))
                {
                    AddNode((UiNodeKind)k);
                }
            }

            ImGui.EndPopup();
        }

        ImGui.Separator();

        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            if (Doc.Nodes[i].ParentIndex < 0)
            {
                DrawUiTreeNode(i, 0);
            }
        }

        ImGui.End();
    }

    public void DrawInspectorPanel()
    {
        if (!ImGui.Begin("Inspector"))
        {
            ImGui.End();
            return;
        }

        ImGui.PushItemWidth(-130f);

        if (ImGui.CollapsingHeader("UI Layout Document"))
        {
            bool docCommit = false;
            if (ImGui.InputText("Layout Name", ref Doc.Name, 60))
            {
                Doc.IsDirty = true;
            }

            docCommit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.DragFloat("Ref Width", ref Doc.ReferenceWidth, 2f, 320f, 4096f))
            {
                Doc.IsDirty = true;
            }

            docCommit |= ImGui.IsItemDeactivatedAfterEdit();

            if (ImGui.DragFloat("Ref Height", ref Doc.ReferenceHeight, 2f, 240f, 2160f))
            {
                Doc.IsDirty = true;
            }

            docCommit |= ImGui.IsItemDeactivatedAfterEdit();

            if (docCommit)
            {
                Doc.CommitUndo();
                _layoutDirty = true;
            }
        }

        ImGui.Separator();

        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("Select a UI widget in the Hierarchy or Viewport.");
            ImGui.PopItemWidth();
            ImGui.End();
            return;
        }

        UiLayoutNodeData node = Doc.Nodes[_selectedNodeIndex];
        bool changed = false;
        bool commit = false;

        ImGui.TextColored(new Vector4(0.35f, 0.85f, 1f, 1f), $"Widget #{_selectedNodeIndex} ({node.Kind})");

        if (ImGuiFieldHelpers.InputFixed64("Id", ref node.IdText))
        {
            node.Id = node.IdText.ToStringId();
            changed = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        if (ImGuiFieldHelpers.InputFixed64("Name", ref node.Name))
        {
            changed = true;
        }

        commit |= ImGui.IsItemDeactivatedAfterEdit();

        int kindIdx = (int)node.Kind;
        if (ImGui.Combo("Kind", ref kindIdx, s_nodeKindNames, s_nodeKindNames.Length))
        {
            node.Kind = (UiNodeKind)kindIdx;
            changed = true;
            commit = true;
        }

        string parentPreview = node.ParentIndex >= 0 && node.ParentIndex < Doc.Nodes.Count
            ? $"{node.ParentIndex}: {Doc.Nodes[node.ParentIndex].Name}"
            : "<Canvas Root>";
        if (ImGui.BeginCombo("Parent", parentPreview))
        {
            if (ImGui.Selectable("<Canvas Root>", node.ParentIndex < 0))
            {
                node.ParentIndex = -1;
                changed = true;
                commit = true;
            }

            for (int p = 0; p < Doc.Nodes.Count; p++)
            {
                if (p == _selectedNodeIndex || Doc.WouldCreateCycle(_selectedNodeIndex, p))
                {
                    continue;
                }

                if (Doc.Nodes[p].Kind is not (UiNodeKind.Container or UiNodeKind.ScrollArea))
                {
                    continue;
                }

                if (ImGui.Selectable($"{p}: {Doc.Nodes[p].Name}", node.ParentIndex == p))
                {
                    node.ParentIndex = p;
                    changed = true;
                    commit = true;
                }
            }

            ImGui.EndCombo();
        }

        if (ImGuiFieldHelpers.CheckboxByte("Visible", ref node.Visible))
        {
            changed = true;
            commit = true;
        }

        if (ImGui.CollapsingHeader("Content & Widget Values", ImGuiTreeNodeFlags.DefaultOpen))
        {
            changed |= ImGuiFieldHelpers.InputFixed256("Text", ref node.Text);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.InputFixed256("Atlas Region", ref node.AtlasRegionName);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGuiFieldHelpers.InputFixed256("Font Name", ref node.FontName);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            if (node.Kind is UiNodeKind.Slider or UiNodeKind.ProgressBar)
            {
                changed |= ImGui.DragFloat("Min Value", ref node.MinValue, 0.1f);
                commit |= ImGui.IsItemDeactivatedAfterEdit();
                changed |= ImGui.DragFloat("Max Value", ref node.MaxValue, 0.1f);
                commit |= ImGui.IsItemDeactivatedAfterEdit();
                changed |= ImGui.DragFloat("Default Float", ref node.DefaultFloat, 0.1f, node.MinValue, Math.Max(node.MinValue + 0.01f, node.MaxValue));
                commit |= ImGui.IsItemDeactivatedAfterEdit();
            }
            else if (node.Kind == UiNodeKind.Toggle)
            {
                if (ImGuiFieldHelpers.CheckboxByte("Default Checked", ref node.DefaultBool))
                {
                    changed = true;
                    commit = true;
                }
            }
        }

        if (ImGui.CollapsingHeader("Layout & Sizing", ImGuiTreeNodeFlags.DefaultOpen))
        {
            int dir = (int)node.Style.Direction;
            if (ImGui.Combo("Direction", ref dir, s_directionNames, s_directionNames.Length))
            {
                node.Style.Direction = (UiLayoutDirection)dir;
                changed = true;
                commit = true;
            }

            int anchor = (int)node.Style.Anchor;
            if (ImGui.Combo("Anchor", ref anchor, s_anchorNames, s_anchorNames.Length))
            {
                node.Style.Anchor = (UiAnchor)anchor;
                changed = true;
                commit = true;
            }

            changed |= ImGuiFieldHelpers.DragVec2("Anchor Offset", ref node.Style.AnchorOffset, 1f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int wMode = (int)node.Style.Width.Mode;
            if (ImGui.Combo("Width Mode", ref wMode, s_sizingNames, s_sizingNames.Length))
            {
                node.Style.Width.Mode = (UiSizingMode)wMode;
                changed = true;
                commit = true;
            }

            changed |= ImGui.DragFloat("Width Value", ref node.Style.Width.Value, node.Style.Width.Mode == UiSizingMode.Percent ? 0.01f : 1f, 0f, 4096f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int hMode = (int)node.Style.Height.Mode;
            if (ImGui.Combo("Height Mode", ref hMode, s_sizingNames, s_sizingNames.Length))
            {
                node.Style.Height.Mode = (UiSizingMode)hMode;
                changed = true;
                commit = true;
            }

            changed |= ImGui.DragFloat("Height Value", ref node.Style.Height.Value, node.Style.Height.Mode == UiSizingMode.Percent ? 0.01f : 1f, 0f, 4096f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            Vector4 pad = new Vector4(node.Style.Padding.Left, node.Style.Padding.Bottom, node.Style.Padding.Right, node.Style.Padding.Top);
            if (ImGui.DragFloat4("Padding (L/B/R/T)", ref pad, 0.5f, 0f, 200f))
            {
                node.Style.Padding = UiEdges.Create(pad.X, pad.Y, pad.Z, pad.W);
                changed = true;
            }

            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGui.DragFloat("Gap", ref node.Style.Gap, 0.5f, 0f, 200f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGui.DragFloat("Cross Gap", ref node.Style.CrossGap, 0.5f, 0f, 200f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int align = (int)node.Style.AlignItems;
            if (ImGui.Combo("Align Items", ref align, s_alignNames, s_alignNames.Length))
            {
                node.Style.AlignItems = (UiAlign)align;
                changed = true;
                commit = true;
            }

            int justify = (int)node.Style.JustifyContent;
            if (ImGui.Combo("Justify Content", ref justify, s_justifyNames, s_justifyNames.Length))
            {
                node.Style.JustifyContent = (UiJustify)justify;
                changed = true;
                commit = true;
            }
        }

        if (ImGui.CollapsingHeader("Colors & Typography"))
        {
            changed |= ImGuiFieldHelpers.EditColor4("Background", ref node.Style.BackgroundColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGuiFieldHelpers.EditColor4("Hover", ref node.Style.HoverColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGuiFieldHelpers.EditColor4("Pressed", ref node.Style.PressedColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGuiFieldHelpers.EditColor4("Focus Border", ref node.Style.FocusedBorderColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGuiFieldHelpers.EditColor4("Accent", ref node.Style.AccentColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGuiFieldHelpers.EditColor4("Text Color", ref node.Style.TextColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGuiFieldHelpers.EditColor4("Disabled Color", ref node.Style.DisabledColor);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            changed |= ImGui.DragFloat("Font Scale", ref node.Style.FontScale, 0.01f, 0.1f, 3f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();
            changed |= ImGui.DragFloat("Line Spacing", ref node.Style.LineSpacing, 0.02f, 0.5f, 3f);
            commit |= ImGui.IsItemDeactivatedAfterEdit();

            int th = (int)node.Style.TextAlignH;
            if (ImGui.Combo("Text Align H", ref th, s_alignHNames, s_alignHNames.Length))
            {
                node.Style.TextAlignH = (TextAlignmentH)th;
                changed = true;
                commit = true;
            }

            int tv = (int)node.Style.TextAlignV;
            if (ImGui.Combo("Text Align V", ref tv, s_alignVNames, s_alignVNames.Length))
            {
                node.Style.TextAlignV = (TextAlignmentV)tv;
                changed = true;
                commit = true;
            }

            if (ImGuiFieldHelpers.CheckboxByte("Rich Text", ref node.Style.RichTextEnabled))
            {
                changed = true;
                commit = true;
            }

            ImGui.SameLine();
            if (ImGuiFieldHelpers.CheckboxByte("Wrap Text", ref node.Style.WrapText))
            {
                changed = true;
                commit = true;
            }

            if (ImGuiFieldHelpers.CheckboxByte("Clip Children", ref node.Style.ClipChildren))
            {
                changed = true;
                commit = true;
            }

            ImGui.SameLine();
            if (ImGuiFieldHelpers.CheckboxByte("Block Pointer", ref node.Style.BlockPointer))
            {
                changed = true;
                commit = true;
            }

            if (ImGuiFieldHelpers.CheckboxByte("Disabled", ref node.Style.Disabled))
            {
                changed = true;
                commit = true;
            }
        }

        if (changed)
        {
            Doc.Nodes[_selectedNodeIndex] = node;
            Doc.IsDirty = true;
            _layoutDirty = true;
        }

        if (commit)
        {
            Doc.CommitUndo();
        }

        ImGui.PopItemWidth();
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
        Doc.CommitUndo();
        _layoutDirty = true;
        log.Info($"Duplicated UI widget '{newName}'.");
    }

    public void DeleteSelected(EditorConsoleLog log)
    {
        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            return;
        }

        string name = Doc.Nodes[_selectedNodeIndex].Name.ToString();
        Doc.RemoveNodeSubtree(_selectedNodeIndex);
        _selectedNodeIndex = Doc.Nodes.Count > 0 ? Math.Min(_selectedNodeIndex, Doc.Nodes.Count - 1) : -1;
        Doc.CommitUndo();
        _layoutDirty = true;
        log.Info($"Deleted UI widget '{name}'.");
    }

    public bool TryUndo()
    {
        if (!Doc.TryUndo())
        {
            return false;
        }

        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.Nodes.Count > 0 ? 0 : -1;
        }

        _layoutDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Doc.TryRedo())
        {
            return false;
        }

        if ((uint)_selectedNodeIndex >= (uint)Doc.Nodes.Count)
        {
            _selectedNodeIndex = Doc.Nodes.Count > 0 ? 0 : -1;
        }

        _layoutDirty = true;
        return true;
    }

    public void Dispose()
    {
        _layoutArena.Dispose();
        _liveAsset = default;
        _liveState = default;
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

    private void DrawUiTreeNode(int index, int depth)
    {
        if ((uint)index >= (uint)Doc.Nodes.Count || depth > 24)
        {
            return;
        }

        UiLayoutNodeData node = Doc.Nodes[index];
        ImGui.PushID(index);
        if (depth > 0)
        {
            ImGui.Indent(14f);
        }

        bool vis = node.Visible != 0;
        if (ImGui.Checkbox("##uvis", ref vis))
        {
            node.Visible = (byte)(vis ? 1 : 0);
            Doc.Nodes[index] = node;
            Doc.CommitUndo();
            _layoutDirty = true;
        }

        ImGui.SameLine();
        string label = node.Name.Length > 0 ? node.Name.ToString() : node.IdText.ToString();
        bool selected = _selectedNodeIndex == index;
        if (ImGui.Selectable($"[{node.Kind}] {label}", selected))
        {
            _selectedNodeIndex = index;
        }

        for (int i = 0; i < Doc.Nodes.Count; i++)
        {
            if (Doc.Nodes[i].ParentIndex == index)
            {
                DrawUiTreeNode(i, depth + 1);
            }
        }

        if (depth > 0)
        {
            ImGui.Unindent(14f);
        }

        ImGui.PopID();
    }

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

    private Vector2 UiRectToScreenMin(in Vec4 rect, Vector2 vpMin, float sx, float sy)
    {
        return new Vector2(
            vpMin.X + rect.X * sx,
            vpMin.Y + (_canvasHeight - (rect.Y + rect.W)) * sy);
    }

    private Vector2 UiRectToScreenMax(in Vec4 rect, Vector2 vpMin, float sx, float sy)
    {
        return new Vector2(
            vpMin.X + (rect.X + rect.Z) * sx,
            vpMin.Y + (_canvasHeight - rect.Y) * sy);
    }
}
