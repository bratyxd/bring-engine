using System;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BringEditor.ImGuiBackend;
using BringEditor.UI;
using BringEngine.Core.Math;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

/// <summary>
/// Interactive visual 9-Slice border and Pivot editor for 2D sprites (<c>.png</c>/<c>.jpg</c>).
/// Reads and writes <c>"slice": [L, B, R, T]</c> and <c>"pivot": [X, Y]</c> entries directly inside
/// the nearest <c>pack.json</c> manifest used by <c>BringPacker</c> (preserving all unrelated fields).
/// </summary>
public sealed class SpriteSliceEditor
{
    private const string PopupTitle = EditorIcons.Grid + " Sprite 9-Slice & Pivot Editor###SpriteSliceEditorModal";
    private const string ConfirmClosePopupTitle = EditorIcons.AlertTriangle + "  Unsaved 9-Slice Changes###SpriteSliceConfirmCloseModal";

    private enum DragTarget : byte
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 3,
        Bottom = 4,
        Pivot = 5,
    }

    private static readonly string[] s_pivotShortLabels = { "TL", "TC", "TR", "ML", "C", "MR", "BL", "BC", "BR" };
    private static readonly Vec2[] s_pivotPresets =
    {
        new(0f, 1f), new(0.5f, 1f), new(1f, 1f),
        new(0f, 0.5f), new(0.5f, 0.5f), new(1f, 0.5f),
        new(0f, 0f), new(0.5f, 0f), new(1f, 0f),
    };

    private static readonly JsonDocumentOptions s_jsonDocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly StringComparison s_pathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private bool _openRequested;
    private bool _suspendedForExternalModal;
    private bool _confirmCloseModal;
    private bool _confirmCloseOpenRequested;
    private string _imageFullPath = string.Empty;
    private string _packJsonPath = string.Empty;
    private string _spriteRelPath = string.Empty;

    private float _left;
    private float _bottom;
    private float _right;
    private float _top;
    private Vec2 _pivot = new(0.5f, 0.5f);
    private bool _hasCustomPivot;
    private bool _isDirty;
    private bool _lastHasPreview;
    private DragTarget _activeDrag = DragTarget.None;
    private string _statusMessage = string.Empty;

    public bool IsOpen
    {
        get; private set;
    }

    public bool HasUnsavedChanges => IsOpen && _isDirty;

    public string PackJsonPath => _packJsonPath;

    internal bool IsSuspendedForExternalModal => _suspendedForExternalModal;

    internal bool IsConfirmClosePending => _confirmCloseModal;

    internal bool OpenRequested => _openRequested;

    public string DisplayTargetLabel => string.IsNullOrWhiteSpace(_spriteRelPath)
        ? "9-Slice (pack.json)"
        : $"9-Slice: {_spriteRelPath} (pack.json)";

    internal Vec4 CurrentBorders => new(_left, _bottom, _right, _top);

    internal Vec2 CurrentPivot => _pivot;

    internal Vector2 LastLeftInputCenterForTest
    {
        get; private set;
    }

    internal Vector2 LastPivotYInputCenterForTest
    {
        get; private set;
    }

    public void SuspendForExternalModal()
    {
        if (!IsOpen)
        {
            return;
        }

        _suspendedForExternalModal = true;
        _activeDrag = DragTarget.None;
    }

    public void ResumeFromExternalModal()
    {
        if (!_suspendedForExternalModal)
        {
            return;
        }

        _suspendedForExternalModal = false;
        if (IsOpen)
        {
            if (_confirmCloseModal)
            {
                _confirmCloseOpenRequested = true;
            }
            else
            {
                _openRequested = true;
            }
        }
    }

    public void CloseDiscard()
    {
        IsOpen = false;
        _isDirty = false;
        _openRequested = false;
        _suspendedForExternalModal = false;
        _confirmCloseModal = false;
        _confirmCloseOpenRequested = false;
        _activeDrag = DragTarget.None;
    }

    internal bool RequestClose()
    {
        if (!IsOpen)
        {
            return true;
        }

        _activeDrag = DragTarget.None;
        if (_isDirty)
        {
            _confirmCloseModal = true;
            _confirmCloseOpenRequested = true;
            return false;
        }

        CloseDiscard();
        return true;
    }

    internal void CancelCloseConfirm()
    {
        if (!_confirmCloseModal)
        {
            return;
        }

        _confirmCloseModal = false;
        _confirmCloseOpenRequested = false;
        if (IsOpen && !_suspendedForExternalModal)
        {
            _openRequested = true;
        }
    }

    internal void SetEditsForTest(Vec4 borders, Vec2 pivot, bool hasCustomPivot, bool hasPreview)
    {
        _left = borders.X;
        _bottom = borders.Y;
        _right = borders.Z;
        _top = borders.W;
        _pivot = pivot;
        _hasCustomPivot = hasCustomPivot;
        _lastHasPreview = hasPreview;
        _isDirty = true;
    }

    public bool TrySaveCurrent(EditorConsoleLog log)
    {
        if (!IsOpen || !_isDirty)
        {
            return true;
        }

        if (!_lastHasPreview)
        {
            const string Err = "Cannot save 9-Slice metadata while source image preview is unavailable.";
            _statusMessage = Err;
            log.Error($"[9-Slice] {Err}");
            return false;
        }

        Vec4 sliceVec = new(_left, _bottom, _right, _top);
        if (TrySaveSpriteMetaToPackJson(_packJsonPath, _spriteRelPath, spriteName: null, sliceVec, _pivot, _hasCustomPivot, out string err))
        {
            _isDirty = false;
            _statusMessage = "Saved to pack.json.";
            int lOut = (int)MathF.Round(_left);
            int bOut = (int)MathF.Round(_bottom);
            int rOut = (int)MathF.Round(_right);
            int tOut = (int)MathF.Round(_top);
            log.Info($"[9-Slice] Saved '{_spriteRelPath}' -> slice=[{lOut}, {bOut}, {rOut}, {tOut}], pivot=[{_pivot.X:F2}, {_pivot.Y:F2}] in '{_packJsonPath}'.");
            return true;
        }

        _statusMessage = $"Save failed: {err}";
        log.Error($"[9-Slice] Save failed: {err}");
        return false;
    }

    public void Open(string imageFullPath, string projectRoot, EditorConsoleLog log)
    {
        if (string.IsNullOrWhiteSpace(imageFullPath) || !File.Exists(imageFullPath))
        {
            log.Warn($"Cannot open 9-Slice editor: image file not found ('{imageFullPath}').");
            return;
        }

        _imageFullPath = Path.GetFullPath(imageFullPath);
        _packJsonPath = ResolveTargetPackJsonPath(_imageFullPath, projectRoot);
        string packDir = Path.GetDirectoryName(_packJsonPath) ?? Path.GetDirectoryName(_imageFullPath) ?? string.Empty;
        _spriteRelPath = Path.GetRelativePath(packDir, _imageFullPath).Replace('\\', '/');

        _left = 0f;
        _bottom = 0f;
        _right = 0f;
        _top = 0f;
        _pivot = new Vec2(0.5f, 0.5f);
        _hasCustomPivot = false;
        _isDirty = false;
        _lastHasPreview = false;
        _activeDrag = DragTarget.None;
        _statusMessage = string.Empty;

        if (File.Exists(_packJsonPath) &&
            TryLoadSpriteMetaFromPackJson(_packJsonPath, _spriteRelPath, out Vec4 slice, out Vec2 pivot, out bool hasPivot))
        {
            _left = MathF.Max(0f, slice.X);
            _bottom = MathF.Max(0f, slice.Y);
            _right = MathF.Max(0f, slice.Z);
            _top = MathF.Max(0f, slice.W);
            _pivot = pivot;
            _hasCustomPivot = hasPivot;
            _statusMessage = "Loaded metadata from pack.json.";
        }
        else if (!File.Exists(_packJsonPath))
        {
            _statusMessage = "No pack.json found yet — Save will create one beside this bundle.";
        }

        IsOpen = true;
        _suspendedForExternalModal = false;
        _confirmCloseModal = false;
        _confirmCloseOpenRequested = false;
        _openRequested = true;
    }

    internal void SyncBordersForPreview(bool hasPreview, int srcW, int srcH)
    {
        _lastHasPreview = hasPreview && srcW > 0 && srcH > 0;
        if (_lastHasPreview)
        {
            ClampBorders(srcW, srcH);
        }
        else
        {
            _activeDrag = DragTarget.None;
        }
    }

    public bool DrawModal(EditorThumbnailCache thumbnails, ImGuiSdl3GpuRenderer renderer, EditorConsoleLog log)
    {
        if (!IsOpen || _suspendedForExternalModal)
        {
            _activeDrag = DragTarget.None;
            return false;
        }

        bool savedAny = false;
        ImGuiViewportPtr vp = ImGui.GetMainViewport();
        Vector2 center = vp.Pos + vp.Size * 0.5f;

        if (_confirmCloseModal)
        {
            if (_confirmCloseOpenRequested)
            {
                ImGui.OpenPopup(ConfirmClosePopupTitle);
                _confirmCloseOpenRequested = false;
            }

            ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
            ImGui.SetNextWindowSize(new Vector2(430f, 0f), ImGuiCond.Appearing);
            if (ImGui.BeginPopupModal(ConfirmClosePopupTitle, ImGuiWindowFlags.AlwaysAutoResize))
            {
                bool bold = EditorUi.PushSemiBold(14.0f);
                ImGui.TextUnformatted("Save 9-Slice changes before closing?");
                EditorUi.PopFont(bold);
                ImGuiFieldHelpers.TextDisabledUnformatted(DisplayTargetLabel);

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                if (EditorUi.ToolbarButton(
                    "SliceCloseSave",
                    EditorIcons.Save,
                    "Save & Close",
                    _lastHasPreview
                        ? $"Write slice/pivot metadata to '{_packJsonPath}' and close"
                        : "Save disabled while image preview is unavailable",
                    enabled: _lastHasPreview,
                    fill: EditorTheme.SuccessFill,
                    hover: EditorTheme.SuccessHover,
                    active: EditorTheme.SuccessActive,
                    height: 28f))
                {
                    if (TrySaveCurrent(log))
                    {
                        savedAny = true;
                        CloseDiscard();
                        ImGui.CloseCurrentPopup();
                    }
                }

                ImGui.SameLine(0f, 8f);
                if (EditorUi.ToolbarButton(
                    "SliceCloseDiscard",
                    EditorIcons.Trash,
                    "Don't Save",
                    "Discard unsaved 9-Slice edits and close",
                    fill: EditorTheme.DangerFill,
                    hover: EditorTheme.DangerHover,
                    active: EditorTheme.DangerActive,
                    height: 28f))
                {
                    CloseDiscard();
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine(0f, 8f);
                if (EditorUi.ToolbarButton("SliceCloseCancel", EditorIcons.Close, "Cancel", "Return to 9-Slice Editor", height: 28f) ||
                    ImGui.IsKeyPressed(ImGuiKey.Escape))
                {
                    CancelCloseConfirm();
                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndPopup();
            }

            return savedAny;
        }

        if (_openRequested)
        {
            ImGui.OpenPopup(PopupTitle);
            _openRequested = false;
        }

        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(820f, 540f), ImGuiCond.Appearing);

        bool modalOpen = true;
        if (ImGui.BeginPopupModal(PopupTitle, ref modalOpen, ImGuiWindowFlags.NoCollapse))
        {
            bool hasPreview = thumbnails.TryGetFullPreview(_imageFullPath, renderer, out EditorThumbnailInfo preview) &&
                              preview.SourceWidth > 0 &&
                              preview.SourceHeight > 0;
            int srcW = hasPreview ? preview.SourceWidth : 0;
            int srcH = hasPreview ? preview.SourceHeight : 0;
            SyncBordersForPreview(hasPreview, srcW, srcH);

            float totalW = MathF.Max(460f, ImGui.GetContentRegionAvail().X);
            float rightW = 290f;
            float leftW = MathF.Max(260f, totalW - rightW - 10f);
            float bodyH = MathF.Max(260f, ImGui.GetContentRegionAvail().Y - 40f);

            // Left pane: interactive checkerboard canvas with draggable green 9-slice guides & blue pivot
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 8f));
            if (ImGui.BeginChild("SliceCanvasPane", new Vector2(leftW, bodyH), ImGuiChildFlags.Borders, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
            {
                DrawInteractiveSliceCanvas(hasPreview, in preview, srcW, srcH);
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();

            ImGui.SameLine(0f, 10f);

            // Right pane: exact inputs, presets, and live stretched 9-slice preview
            if (ImGui.BeginChild("SliceControlsPane", new Vector2(rightW, bodyH), ImGuiChildFlags.None))
            {
                DrawControlsPane(hasPreview, in preview, srcW, srcH);
            }

            ImGui.EndChild();

            ImGui.Dummy(new Vector2(0f, 4f));
            ImGui.Separator();
            ImGui.Dummy(new Vector2(0f, 3f));

            // Footer: target pack.json path + Save / Close actions
            if (EditorUi.ToolbarButton(
                "SliceSaveBtn",
                EditorIcons.Save,
                _isDirty ? "Save to pack.json *" : "Save to pack.json",
                hasPreview
                    ? $"Write slice/pivot metadata to '{_packJsonPath}'"
                    : "Save disabled while image preview is unavailable",
                enabled: hasPreview,
                fill: EditorTheme.SuccessFill,
                hover: EditorTheme.SuccessHover,
                active: EditorTheme.SuccessActive,
                height: 26f))
            {
                if (TrySaveCurrent(log))
                {
                    savedAny = true;
                }
            }

            ImGui.SameLine(0f, 6f);
            if (EditorUi.ToolbarButton("SliceCloseBtn", EditorIcons.Close, "Close", "Close 9-Slice Editor", height: 26f))
            {
                RequestClose();
                ImGui.CloseCurrentPopup();
            }

            if (!string.IsNullOrEmpty(_statusMessage))
            {
                ImGui.SameLine(0f, 12f);
                ImGui.AlignTextToFramePadding();
                ImGuiFieldHelpers.TextDisabledUnformatted(_statusMessage);
            }

            if (IsOpen && !_confirmCloseModal && !modalOpen)
            {
                RequestClose();
            }

            ImGui.EndPopup();
        }
        else
        {
            // Keep IsOpen and HasUnsavedChanges intact when preempted by another root-level modal
            // (such as Unsaved Changes on quit). Explicit dismissal is handled via RequestClose().
            _activeDrag = DragTarget.None;
        }

        return savedAny;
    }

    private void DrawInteractiveSliceCanvas(bool hasPreview, in EditorThumbnailInfo preview, int srcW, int srcH)
    {
        Vector2 avail = ImGui.GetContentRegionAvail();
        Vector2 canvasMin = ImGui.GetCursorScreenPos();
        Vector2 canvasMax = canvasMin + new Vector2(MathF.Max(64f, avail.X), MathF.Max(64f, avail.Y));

        ImGui.InvisibleButton("##SliceCanvasHit", canvasMax - canvasMin);
        bool hovered = ImGui.IsItemHovered();
        bool lmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        bool lmbClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        Vector2 mouse = ImGui.GetMousePos();

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(canvasMin, canvasMax, EditorTheme.ColorU32(EditorTheme.BgCanvas), 4f);

        if (!hasPreview || srcW <= 0 || srcH <= 0)
        {
            _activeDrag = DragTarget.None;
            const string UnavailableMsg = "Image preview unavailable — cannot decode source image";
            Vector2 msgSz = ImGui.CalcTextSize(UnavailableMsg);
            Vector2 center = (canvasMin + canvasMax) * 0.5f;
            draw.AddText(
                new Vector2(MathF.Max(canvasMin.X + 12f, center.X - msgSz.X * 0.5f), center.Y - msgSz.Y * 0.5f),
                EditorTheme.ColorU32(EditorTheme.TextMuted),
                UnavailableMsg);

            EditorUi.DrawViewportHudPill(
                draw,
                new Vector2(canvasMin.X + 8f, canvasMax.Y - 6f),
                "Preview unavailable  ·  Loaded 9-Slice borders preserved",
                alignRight: false,
                alignBottom: true,
                accentDot: EditorTheme.Warning);
            return;
        }

        Vector2 padMin = canvasMin + new Vector2(18f, 18f);
        Vector2 padMax = canvasMax - new Vector2(18f, 26f);
        EditorThumbnailCache.ComputeFitRect(padMin, padMax, srcW, srcH, out Vector2 imgMin, out Vector2 imgMax);

        EditorThumbnailCache.DrawCheckerboard(draw, imgMin, imgMax, cellSize: 10f);
        draw.AddImage(ImGuiSdl3GpuRenderer.MakeTextureRef(preview.TextureId), imgMin, imgMax);

        draw.AddRect(imgMin, imgMax, EditorTheme.ColorU32(EditorTheme.BorderLight, 0.85f), 0f, ImDrawFlags.None, 1f);

        float drawW = MathF.Max(1f, imgMax.X - imgMin.X);
        float drawH = MathF.Max(1f, imgMax.Y - imgMin.Y);

        float xLeft = imgMin.X + (_left / srcW) * drawW;
        float xRight = imgMax.X - (_right / srcW) * drawW;
        float yTop = imgMin.Y + (_top / srcH) * drawH;
        float yBottom = imgMax.Y - (_bottom / srcH) * drawH;

        Vector2 pivotPt = new(
            imgMin.X + _pivot.X * drawW,
            imgMax.Y - _pivot.Y * drawH);

        // Hit-testing for direct canvas handle dragging
        const float GrabRadius = 8f;
        DragTarget hoverTarget = DragTarget.None;
        if (hovered && _activeDrag == DragTarget.None)
        {
            if (Vector2.Distance(mouse, pivotPt) <= GrabRadius + 2f)
            {
                hoverTarget = DragTarget.Pivot;
            }
            else
            {
                float dL = MathF.Abs(mouse.X - xLeft);
                float dR = MathF.Abs(mouse.X - xRight);
                float dT = MathF.Abs(mouse.Y - yTop);
                float dB = MathF.Abs(mouse.Y - yBottom);
                float best = GrabRadius;

                if (mouse.Y >= imgMin.Y - 6f && mouse.Y <= imgMax.Y + 6f)
                {
                    if (dL < best)
                    {
                        best = dL;
                        hoverTarget = DragTarget.Left;
                    }

                    if (dR < best)
                    {
                        best = dR;
                        hoverTarget = DragTarget.Right;
                    }
                }

                if (mouse.X >= imgMin.X - 6f && mouse.X <= imgMax.X + 6f)
                {
                    if (dT < best)
                    {
                        best = dT;
                        hoverTarget = DragTarget.Top;
                    }

                    if (dB < best)
                    {
                        hoverTarget = DragTarget.Bottom;
                    }
                }
            }

            if (lmbClicked && hoverTarget != DragTarget.None)
            {
                _activeDrag = hoverTarget;
            }
        }

        if (_activeDrag != DragTarget.None)
        {
            if (!lmbDown)
            {
                _activeDrag = DragTarget.None;
            }
            else
            {
                switch (_activeDrag)
                {
                    case DragTarget.Left:
                        _left = MathF.Round(Math.Clamp((mouse.X - imgMin.X) / drawW * srcW, 0f, srcW - _right));
                        _isDirty = true;
                        break;
                    case DragTarget.Right:
                        _right = MathF.Round(Math.Clamp((imgMax.X - mouse.X) / drawW * srcW, 0f, srcW - _left));
                        _isDirty = true;
                        break;
                    case DragTarget.Top:
                        _top = MathF.Round(Math.Clamp((mouse.Y - imgMin.Y) / drawH * srcH, 0f, srcH - _bottom));
                        _isDirty = true;
                        break;
                    case DragTarget.Bottom:
                        _bottom = MathF.Round(Math.Clamp((imgMax.Y - mouse.Y) / drawH * srcH, 0f, srcH - _top));
                        _isDirty = true;
                        break;
                    case DragTarget.Pivot:
                        float px = Math.Clamp((mouse.X - imgMin.X) / drawW, 0f, 1f);
                        float py = Math.Clamp((imgMax.Y - mouse.Y) / drawH, 0f, 1f);
                        _pivot = new Vec2(MathF.Round(px * 20f) / 20f, MathF.Round(py * 20f) / 20f);
                        _hasCustomPivot = true;
                        _isDirty = true;
                        break;
                }

                ClampBorders(srcW, srcH);
                xLeft = imgMin.X + (_left / srcW) * drawW;
                xRight = imgMax.X - (_right / srcW) * drawW;
                yTop = imgMin.Y + (_top / srcH) * drawH;
                yBottom = imgMax.Y - (_bottom / srcH) * drawH;
                pivotPt = new Vector2(imgMin.X + _pivot.X * drawW, imgMax.Y - _pivot.Y * drawH);
            }
        }

        // Draw 4 emerald green 9-slice border lines & grab knobs
        DrawSliceLine(draw, new Vector2(xLeft, imgMin.Y - 4f), new Vector2(xLeft, imgMax.Y + 4f), _activeDrag == DragTarget.Left || hoverTarget == DragTarget.Left, isVertical: true);
        DrawSliceLine(draw, new Vector2(xRight, imgMin.Y - 4f), new Vector2(xRight, imgMax.Y + 4f), _activeDrag == DragTarget.Right || hoverTarget == DragTarget.Right, isVertical: true);
        DrawSliceLine(draw, new Vector2(imgMin.X - 4f, yTop), new Vector2(imgMax.X + 4f, yTop), _activeDrag == DragTarget.Top || hoverTarget == DragTarget.Top, isVertical: false);
        DrawSliceLine(draw, new Vector2(imgMin.X - 4f, yBottom), new Vector2(imgMax.X + 4f, yBottom), _activeDrag == DragTarget.Bottom || hoverTarget == DragTarget.Bottom, isVertical: false);

        // Draw blue Pivot crosshair
        bool pivotHot = _activeDrag == DragTarget.Pivot || hoverTarget == DragTarget.Pivot;
        uint pivCol = EditorTheme.ColorU32(pivotHot ? EditorTheme.Warning : EditorTheme.AccentBright);
        draw.AddCircle(pivotPt, pivotHot ? 7f : 5.5f, pivCol, 16, 1.8f);
        draw.AddLine(pivotPt - new Vector2(9f, 0f), pivotPt + new Vector2(9f, 0f), pivCol, 1.4f);
        draw.AddLine(pivotPt - new Vector2(0f, 9f), pivotPt + new Vector2(0f, 9f), pivCol, 1.4f);

        // Bottom canvas HUD pill
        bool isSliced = _left > 0f || _bottom > 0f || _right > 0f || _top > 0f;
        int lDisp = (int)MathF.Round(_left);
        int bDisp = (int)MathF.Round(_bottom);
        int rDisp = (int)MathF.Round(_right);
        int tDisp = (int)MathF.Round(_top);
        EditorUi.DrawViewportHudPill(
            draw,
            new Vector2(canvasMin.X + 8f, canvasMax.Y - 6f),
            $"{srcW}×{srcH} px  ·  {(isSliced ? $"9-Slice L:{lDisp} B:{bDisp} R:{rDisp} T:{tDisp}" : "0-Slice (Unsliced)")}  ·  Drag green lines or blue pivot",
            alignRight: false,
            alignBottom: true,
            accentDot: isSliced ? EditorTheme.Success : EditorTheme.TextMuted);
    }

    internal void DrawControlsPane(bool hasPreview, in EditorThumbnailInfo preview, int srcW, int srcH)
    {
        EditorUi.DrawInspectorHeader(
            EditorIcons.Image,
            EditorTheme.KindSprite2D,
            Path.GetFileName(_imageFullPath),
            hasPreview ? $"{srcW}×{srcH}" : "Unavailable",
            hasPreview ? EditorTheme.KindSprite2D : EditorTheme.Warning,
            _spriteRelPath);

        if (EditorUi.BeginSection("SliceBordersSec", EditorIcons.Grid, "9-Slice Borders (px)", defaultOpen: true))
        {
            ImGui.BeginDisabled(!hasPreview);
            if (EditorUi.BeginPropertyGrid("SliceBordersGrid", 72f))
            {
                int rInt = (int)MathF.Round(_right);
                int maxLeft = hasPreview ? Math.Max(0, srcW - rInt) : int.MaxValue;
                int l = (int)MathF.Round(_left);
                if (EditorUi.PropertyDragInt("Left", ref l, out _, 1f, 0, maxLeft, "Left 9-slice border in pixels (click to type or drag)", clampZeroRange: hasPreview) && hasPreview)
                {
                    _left = Math.Clamp(l, 0, maxLeft);
                    _isDirty = true;
                }

                LastLeftInputCenterForTest = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;

                int lInt = (int)MathF.Round(_left);
                int maxRight = hasPreview ? Math.Max(0, srcW - lInt) : int.MaxValue;
                int r = (int)MathF.Round(_right);
                if (EditorUi.PropertyDragInt("Right", ref r, out _, 1f, 0, maxRight, "Right 9-slice border in pixels (click to type or drag)", clampZeroRange: hasPreview) && hasPreview)
                {
                    _right = Math.Clamp(r, 0, maxRight);
                    _isDirty = true;
                }

                int bInt = (int)MathF.Round(_bottom);
                int maxTop = hasPreview ? Math.Max(0, srcH - bInt) : int.MaxValue;
                int t = (int)MathF.Round(_top);
                if (EditorUi.PropertyDragInt("Top", ref t, out _, 1f, 0, maxTop, "Top 9-slice border in pixels (click to type or drag)", clampZeroRange: hasPreview) && hasPreview)
                {
                    _top = Math.Clamp(t, 0, maxTop);
                    _isDirty = true;
                }

                int tInt = (int)MathF.Round(_top);
                int maxBottom = hasPreview ? Math.Max(0, srcH - tInt) : int.MaxValue;
                int b = (int)MathF.Round(_bottom);
                if (EditorUi.PropertyDragInt("Bottom", ref b, out _, 1f, 0, maxBottom, "Bottom 9-slice border in pixels (click to type or drag)", clampZeroRange: hasPreview) && hasPreview)
                {
                    _bottom = Math.Clamp(b, 0, maxBottom);
                    _isDirty = true;
                }

                EditorUi.EndPropertyGrid();
            }

            ImGui.EndDisabled();

            ImGui.Dummy(new Vector2(0f, 3f));
            if (EditorUi.ToolbarButton("SliceAuto25", EditorIcons.Sparkles, "Auto 25%", "Set all 4 borders to 25% of sprite size", enabled: hasPreview, height: 22f))
            {
                _left = MathF.Round(srcW * 0.25f);
                _right = MathF.Round(srcW * 0.25f);
                _top = MathF.Round(srcH * 0.25f);
                _bottom = MathF.Round(srcH * 0.25f);
                ClampBorders(srcW, srcH);
                _isDirty = true;
            }

            ImGui.SameLine(0f, 4f);
            if (EditorUi.ToolbarButton("SliceSym", EditorIcons.Copy, "Sym", "Copy Left/Top borders symmetrically to Right/Bottom", enabled: hasPreview, height: 22f))
            {
                _right = _left;
                _bottom = _top;
                ClampBorders(srcW, srcH);
                _isDirty = true;
            }

            ImGui.SameLine(0f, 4f);
            if (EditorUi.ToolbarButton("SliceReset0", EditorIcons.Trash, "0-Slice", "Clear borders back to 0 (standard unsliced sprite)", enabled: hasPreview, height: 22f))
            {
                _left = 0f;
                _bottom = 0f;
                _right = 0f;
                _top = 0f;
                _isDirty = true;
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("SlicePivotSec", EditorIcons.Crosshair, "Pivot", defaultOpen: true))
        {
            ImGui.BeginDisabled(!hasPreview);
            if (EditorUi.BeginPropertyGrid("SlicePivotGrid", 72f))
            {
                if (EditorUi.PropertyVec2("Pivot", ref _pivot, out _, 0.01f, 0.5f, 0f, 1f, "%.2f", "Normalized sprite pivot (0..1; click to type or drag)") && hasPreview)
                {
                    _pivot = new Vec2(Math.Clamp(_pivot.X, 0f, 1f), Math.Clamp(_pivot.Y, 0f, 1f));
                    _hasCustomPivot = true;
                    _isDirty = true;
                }

                LastPivotYInputCenterForTest = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;

                EditorUi.EndPropertyGrid();
            }

            ImGui.EndDisabled();

            ImGui.Dummy(new Vector2(0f, 2f));
            for (int i = 0; i < 9; i++)
            {
                if (i % 3 != 0)
                {
                    ImGui.SameLine(0f, 4f);
                }

                Vec2 preset = s_pivotPresets[i];
                bool active = MathF.Abs(_pivot.X - preset.X) < 0.01f && MathF.Abs(_pivot.Y - preset.Y) < 0.01f;
                if (EditorUi.ToolbarButton(
                    $"Piv_{i}",
                    s_pivotShortLabels[i],
                    null,
                    hasPreview
                        ? $"Set pivot to ({preset.X:F1}, {preset.Y:F1})"
                        : "Pivot editing disabled while image preview is unavailable",
                    enabled: hasPreview,
                    fill: active ? EditorTheme.AccentSoftBg : EditorTheme.BgButton,
                    hover: active ? EditorTheme.AccentSoftHover : EditorTheme.BgButtonHover,
                    height: 21f))
                {
                    _pivot = preset;
                    _hasCustomPivot = true;
                    _isDirty = true;
                }
            }

            EditorUi.EndSection();
        }

        if (EditorUi.BeginSection("SliceStretchPreview", EditorIcons.Monitor, "Stretched 9-Slice Preview", defaultOpen: true))
        {
            float previewW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
            const float PreviewH = 64f;
            Vector2 pMin = ImGui.GetCursorScreenPos();
            Vector2 pMax = pMin + new Vector2(previewW, PreviewH);
            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            EditorThumbnailCache.DrawCheckerboard(draw, pMin, pMax, cellSize: 8f);
            if (hasPreview)
            {
                DrawStretchedNineSlicePreview(draw, preview.TextureId, pMin + new Vector2(6f, 6f), pMax - new Vector2(6f, 6f), srcW, srcH, _left, _bottom, _right, _top);
            }

            draw.AddRect(pMin, pMax, EditorTheme.ColorU32(EditorTheme.BorderSubtle), 4f, ImDrawFlags.None, 1f);
            ImGui.Dummy(new Vector2(previewW, PreviewH));
            EditorUi.EndSection();
        }
    }

    private static void DrawSliceLine(ImDrawListPtr draw, Vector2 a, Vector2 b, bool highlighted, bool isVertical)
    {
        uint col = EditorTheme.ColorU32(highlighted ? EditorTheme.Warning : EditorTheme.Success, highlighted ? 1.0f : 0.90f);
        draw.AddLine(a, b, col, highlighted ? 2.2f : 1.5f);

        Vector2 mid = (a + b) * 0.5f;
        Vector2 knobHalf = isVertical ? new Vector2(3.5f, 7f) : new Vector2(7f, 3.5f);
        draw.AddRectFilled(mid - knobHalf, mid + knobHalf, col, 2f);
    }

    internal static void ComputeStretchedNineSlicePreviewLayout(
        float dstW,
        float dstH,
        int srcW,
        int srcH,
        float bLeft,
        float bBottom,
        float bRight,
        float bTop,
        out float dl,
        out float dr,
        out float dt,
        out float db,
        out float uL,
        out float uR,
        out float vT,
        out float vB)
    {
        float safeDstW = MathF.Max(1f, dstW);
        float safeDstH = MathF.Max(1f, dstH);
        float safeSrcW = MathF.Max(1f, srcW);
        float safeSrcH = MathF.Max(1f, srcH);

        uL = Math.Clamp(MathF.Max(0f, bLeft) / safeSrcW, 0f, 1f);
        uR = Math.Clamp(MathF.Max(0f, bRight) / safeSrcW, 0f, 1f);
        if (uL + uR > 1f)
        {
            float inv = 1f / (uL + uR);
            uL *= inv;
            uR *= inv;
        }

        vT = Math.Clamp(MathF.Max(0f, bTop) / safeSrcH, 0f, 1f);
        vB = Math.Clamp(MathF.Max(0f, bBottom) / safeSrcH, 0f, 1f);
        if (vT + vB > 1f)
        {
            float inv = 1f / (vT + vB);
            vT *= inv;
            vB *= inv;
        }

        float effL = uL * safeSrcW;
        float effR = uR * safeSrcW;
        float effT = vT * safeSrcH;
        float effB = vB * safeSrcH;
        float uMid = MathF.Max(0f, 1f - uL - uR);
        float vMid = MathF.Max(0f, 1f - vT - vB);

        dl = effL;
        dr = effR;
        dt = effT;
        db = effB;

        // Match BringEngine BatchRenderer.EmitNineSliceSubQuads:
        // 1-axis (3-slice) cross-axis aspect scaling and zero-middle-span axis scaling
        if ((effL > 1e-5f || effR > 1e-5f) && effT <= 1e-5f && effB <= 1e-5f)
        {
            float hScale = safeDstH / safeSrcH;
            dl *= hScale;
            dr *= hScale;
        }
        else if ((effT > 1e-5f || effB > 1e-5f) && effL <= 1e-5f && effR <= 1e-5f)
        {
            float wScale = safeDstW / safeSrcW;
            dt *= wScale;
            db *= wScale;
        }
        else if (vMid <= 1e-6f && uMid > 1e-6f && (effT + effB) > 1e-5f)
        {
            float hScale = safeDstH / (effT + effB);
            dl *= hScale;
            dr *= hScale;
            dt *= hScale;
            db *= hScale;
        }
        else if (uMid <= 1e-6f && vMid > 1e-6f && (effL + effR) > 1e-5f)
        {
            float wScale = safeDstW / (effL + effR);
            dl *= wScale;
            dr *= wScale;
            dt *= wScale;
            db *= wScale;
        }

        // Uniform aspect-preserving corner shrink when target is smaller than borders on either axis
        float shrink = 1f;
        if (dl + dr > safeDstW && dl + dr > 1e-5f)
        {
            shrink = MathF.Min(shrink, safeDstW / (dl + dr));
        }

        if (dt + db > safeDstH && dt + db > 1e-5f)
        {
            shrink = MathF.Min(shrink, safeDstH / (dt + db));
        }

        if (shrink < 1f)
        {
            dl *= shrink;
            dr *= shrink;
            dt *= shrink;
            db *= shrink;
        }

        // Close any zero-middle-span gap so borders always span the full destination box
        if (uMid <= 1e-6f && (dl + dr) > 1e-5f && (dl + dr) < safeDstW)
        {
            float fillX = safeDstW / (dl + dr);
            dl *= fillX;
            dr *= fillX;
        }

        if (vMid <= 1e-6f && (dt + db) > 1e-5f && (dt + db) < safeDstH)
        {
            float fillY = safeDstH / (dt + db);
            dt *= fillY;
            db *= fillY;
        }
    }

    private static void DrawStretchedNineSlicePreview(
        ImDrawListPtr draw,
        ulong textureId,
        Vector2 dstMin,
        Vector2 dstMax,
        int srcW,
        int srcH,
        float bLeft,
        float bBottom,
        float bRight,
        float bTop)
    {
        ImTextureRef texRef = ImGuiSdl3GpuRenderer.MakeTextureRef(textureId);
        float dstW = MathF.Max(1f, dstMax.X - dstMin.X);
        float dstH = MathF.Max(1f, dstMax.Y - dstMin.Y);

        if (bLeft <= 0f && bBottom <= 0f && bRight <= 0f && bTop <= 0f)
        {
            draw.AddImage(texRef, dstMin, dstMax);
            return;
        }

        ComputeStretchedNineSlicePreviewLayout(
            dstW,
            dstH,
            srcW,
            srcH,
            bLeft,
            bBottom,
            bRight,
            bTop,
            out float dl,
            out float dr,
            out float dt,
            out float db,
            out float uL,
            out float uR,
            out float vT,
            out float vB);

        float x1 = dstMin.X + dl;
        float x2 = MathF.Max(x1, dstMax.X - dr);
        float y1 = dstMin.Y + dt;
        float y2 = MathF.Max(y1, dstMax.Y - db);

        Span<float> xs = stackalloc float[4] { dstMin.X, x1, x2, dstMax.X };
        Span<float> ys = stackalloc float[4] { dstMin.Y, y1, y2, dstMax.Y };
        Span<float> us = stackalloc float[4] { 0f, uL, 1f - uR, 1f };
        Span<float> vs = stackalloc float[4] { 0f, vT, 1f - vB, 1f };

        for (int row = 0; row < 3; row++)
        {
            if (ys[row + 1] - ys[row] <= 0.1f || vs[row + 1] - vs[row] <= 1e-5f)
            {
                continue;
            }

            for (int col = 0; col < 3; col++)
            {
                if (xs[col + 1] - xs[col] <= 0.1f || us[col + 1] - us[col] <= 1e-5f)
                {
                    continue;
                }

                draw.AddImage(
                    texRef,
                    new Vector2(xs[col], ys[row]),
                    new Vector2(xs[col + 1], ys[row + 1]),
                    new Vector2(us[col], vs[row]),
                    new Vector2(us[col + 1], vs[row + 1]));
            }
        }
    }

    private void ClampBorders(int srcW, int srcH)
    {
        _left = Math.Clamp(_left, 0f, srcW);
        _right = Math.Clamp(_right, 0f, MathF.Max(0f, srcW - _left));
        _top = Math.Clamp(_top, 0f, srcH);
        _bottom = Math.Clamp(_bottom, 0f, MathF.Max(0f, srcH - _top));
    }

    public static string ResolveTargetPackJsonPath(string imageFullPath, string projectRoot)
    {
        string fullImage = Path.GetFullPath(imageFullPath);
        string fullRoot = string.IsNullOrWhiteSpace(projectRoot) ? string.Empty : Path.GetFullPath(projectRoot);
        string? dir = Path.GetDirectoryName(fullImage);
        string? cur = dir;

        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(cur); depth++)
        {
            string candidate = Path.Combine(cur, "pack.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (!string.IsNullOrEmpty(fullRoot) &&
                string.Equals(
                    cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    s_pathComparison))
            {
                break;
            }

            cur = Path.GetDirectoryName(cur);
        }

        // If inside <projectRoot>/raw_assets/<bundle>/..., target the bundle root pack.json
        if (!string.IsNullOrEmpty(fullRoot))
        {
            string relToRoot = Path.GetRelativePath(fullRoot, fullImage).Replace('\\', '/');
            if (!Path.IsPathRooted(relToRoot) && !relToRoot.StartsWith("..", StringComparison.Ordinal))
            {
                string[] parts = relToRoot.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && string.Equals(parts[0], "raw_assets", s_pathComparison))
                {
                    return Path.Combine(fullRoot, parts[0], parts[1], "pack.json");
                }
            }
        }

        // Default beside the image directory if no pack.json exists yet
        return Path.Combine(dir ?? fullRoot, "pack.json");
    }

    public static bool TryLoadSpriteMetaFromPackJson(
        string packJsonPath,
        string spriteRelPath,
        out Vec4 sliceBorders,
        out Vec2 pivot,
        out bool hasCustomPivot)
    {
        sliceBorders = Vec4.Zero;
        pivot = new Vec2(0.5f, 0.5f);
        hasCustomPivot = false;

        if (string.IsNullOrWhiteSpace(packJsonPath) || !File.Exists(packJsonPath))
        {
            return false;
        }

        try
        {
            string normTarget = NormalizeRelPath(spriteRelPath);
            JsonNode? root = JsonNode.Parse(File.ReadAllText(packJsonPath, Encoding.UTF8), nodeOptions: null, documentOptions: s_jsonDocOptions);
            if (root is not JsonObject rootObj || rootObj["sprites"] is not JsonArray spritesArr)
            {
                return false;
            }

            JsonObject? match = FindMatchingSpriteEntry(spritesArr, normTarget, explicitSpriteName: null);
            if (match == null)
            {
                return false;
            }

            if (match["slice"] is JsonArray sl && sl.Count == 4)
            {
                sliceBorders = new Vec4(
                    GetOptionalFloat(sl[0], 0f),
                    GetOptionalFloat(sl[1], 0f),
                    GetOptionalFloat(sl[2], 0f),
                    GetOptionalFloat(sl[3], 0f));
            }

            if (match["pivot"] is JsonArray pv && pv.Count == 2)
            {
                pivot = new Vec2(
                    Math.Clamp(GetOptionalFloat(pv[0], 0.5f), 0f, 1f),
                    Math.Clamp(GetOptionalFloat(pv[1], 0.5f), 0f, 1f));
                hasCustomPivot = true;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySaveSpriteMetaToPackJson(
        string packJsonPath,
        string spriteRelPath,
        string? spriteName,
        Vec4 sliceBorders,
        Vec2 pivot,
        bool savePivot,
        out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(packJsonPath))
        {
            error = "Target pack.json path is empty.";
            return false;
        }

        try
        {
            string fullPack = Path.GetFullPath(packJsonPath);
            string? dir = Path.GetDirectoryName(fullPack);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            JsonObject rootObj;
            if (File.Exists(fullPack))
            {
                JsonNode? parsed = JsonNode.Parse(File.ReadAllText(fullPack, Encoding.UTF8), nodeOptions: null, documentOptions: s_jsonDocOptions);
                if (parsed is not JsonObject existingObj)
                {
                    error = "Existing pack.json root is not a JSON object.";
                    return false;
                }

                rootObj = existingObj;
            }
            else
            {
                rootObj = new JsonObject();
            }

            if (rootObj["sprites"] is not JsonArray spritesArr)
            {
                spritesArr = new JsonArray();
                rootObj["sprites"] = spritesArr;
            }

            string normTarget = NormalizeRelPath(spriteRelPath);
            JsonObject? match = FindMatchingSpriteEntry(spritesArr, normTarget, spriteName);

            if (match == null)
            {
                match = new JsonObject
                {
                    ["path"] = normTarget,
                };
                if (!string.IsNullOrWhiteSpace(spriteName))
                {
                    match["name"] = spriteName.Trim();
                }

                spritesArr.Add(match);
            }
            else if (string.IsNullOrWhiteSpace(GetOptionalString(match, "path")))
            {
                match["path"] = normTarget;
            }

            bool hasSlice = sliceBorders.X > 0f || sliceBorders.Y > 0f || sliceBorders.Z > 0f || sliceBorders.W > 0f;
            if (hasSlice)
            {
                match["slice"] = new JsonArray(
                    (int)MathF.Round(MathF.Max(0f, sliceBorders.X)),
                    (int)MathF.Round(MathF.Max(0f, sliceBorders.Y)),
                    (int)MathF.Round(MathF.Max(0f, sliceBorders.Z)),
                    (int)MathF.Round(MathF.Max(0f, sliceBorders.W)));
            }
            else
            {
                match.Remove("slice");
            }

            bool isNonDefaultPivot = savePivot || MathF.Abs(pivot.X - 0.5f) > 1e-3f || MathF.Abs(pivot.Y - 0.5f) > 1e-3f;
            if (isNonDefaultPivot)
            {
                match["pivot"] = new JsonArray(
                    MathF.Round(Math.Clamp(pivot.X, 0f, 1f), 3),
                    MathF.Round(Math.Clamp(pivot.Y, 0f, 1f), 3));
            }
            else
            {
                match.Remove("pivot");
            }

            var writeOpts = new JsonSerializerOptions { WriteIndented = true };
            string json = rootObj.ToJsonString(writeOpts) + "\n";
            string tmpPath = fullPack + ".tmp";
            try
            {
                File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmpPath, fullPack, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                }

                throw;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static JsonObject? FindMatchingSpriteEntry(JsonArray spritesArr, string normTarget, string? explicitSpriteName)
    {
        string keyTarget = StripExtension(normTarget);
        bool isRootLevel = !normTarget.Contains('/');
        string? trimmedExplicit = string.IsNullOrWhiteSpace(explicitSpriteName) ? null : explicitSpriteName.Trim();

        // Pass 1: exact normalized "path" match (either with or without extension)
        for (int i = 0; i < spritesArr.Count; i++)
        {
            if (spritesArr[i] is not JsonObject item)
            {
                continue;
            }

            string itemPath = NormalizeRelPath(GetOptionalString(item, "path"));
            if (itemPath.Length > 0 &&
                (string.Equals(itemPath, normTarget, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(itemPath, keyTarget, StringComparison.OrdinalIgnoreCase)))
            {
                return item;
            }
        }

        // Pass 2: ONLY among entries whose "path" is missing/empty, match "name" == keyTarget
        // (or "name" == explicitSpriteName ONLY when normTarget is root-level with no '/').
        // Never match an entry whose explicit "path" refers to a different file.
        for (int i = 0; i < spritesArr.Count; i++)
        {
            if (spritesArr[i] is not JsonObject item)
            {
                continue;
            }

            string itemPath = NormalizeRelPath(GetOptionalString(item, "path"));
            if (itemPath.Length > 0)
            {
                continue;
            }

            string itemName = GetOptionalString(item, "name").Trim();
            if (itemName.Length == 0)
            {
                continue;
            }

            if (string.Equals(itemName, keyTarget, StringComparison.OrdinalIgnoreCase) ||
                (isRootLevel && trimmedExplicit != null && string.Equals(itemName, trimmedExplicit, StringComparison.OrdinalIgnoreCase)))
            {
                return item;
            }
        }

        return null;
    }

    private static string GetOptionalString(JsonObject obj, string prop)
    {
        return obj[prop] is JsonValue val && val.TryGetValue(out string? s) && s != null ? s : string.Empty;
    }

    private static float GetOptionalFloat(JsonNode? node, float fallback)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue(out float f))
            {
                return f;
            }

            if (val.TryGetValue(out double d))
            {
                return (float)d;
            }

            if (val.TryGetValue(out int i))
            {
                return i;
            }
        }

        return fallback;
    }

    private static string StripExtension(string normRel)
    {
        if (string.IsNullOrEmpty(normRel))
        {
            return string.Empty;
        }

        int slash = normRel.LastIndexOf('/');
        int dot = normRel.LastIndexOf('.');
        if (dot > slash)
        {
            return normRel.Substring(0, dot);
        }

        return normRel;
    }

    private static string NormalizeRelPath(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel))
        {
            return string.Empty;
        }

        string s = rel.Replace('\\', '/').Trim();
        while (s.StartsWith("./", StringComparison.Ordinal))
        {
            s = s.Substring(2);
        }

        return s;
    }
}
