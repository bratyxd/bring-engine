using System;
using System.Numerics;
using BringEditor.Core;
using BringEngine.Core.Math;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

public enum LevelViewportTool : byte
{
    OrbitView = 0,
    Move = 1,
    Rotate = 2,
    Scale = 3,
}

public enum GizmoCoordinateSpace : byte
{
    World = 0,
    Local = 1,
}

public enum UiViewportTool : byte
{
    SelectMove = 0,
    ResizeAnchors = 1,
}

public enum VfxBackdropPreset : byte
{
    StudioDark = 0,
    NeutralMid = 1,
    PitchBlack = 2,
    SkyLight = 3,
}

public enum VfxMotionPathMode : byte
{
    Stationary = 0,
    Orbit = 1,
    Figure8 = 2,
    LinearSweep = 3,
}

public enum CameraOrientationSnap : byte
{
    None = 0,
    PosX = 1,
    NegX = 2,
    PosY = 3,
    NegY = 4,
    PosZ = 5,
    NegZ = 6,
    Toggle2D3D = 7,
    Reset = 8,
}

public struct LevelOverlayState
{
    public LevelViewportTool Tool;
    public GizmoCoordinateSpace CoordinateSpace;
    public bool Is2DMode;
    public bool ShowGrid;
    public bool ShowWireframes;
    public bool SnapEnabled;
    public float SnapTranslate;
    public float SnapRotateDeg;
    public float SnapScale;
    public string StatsText;
    public Vector4 StatsAccentDot;
    public Mat4 ViewMatrix;
}

public struct LevelOverlayResult
{
    public bool ToolChanged;
    public bool CoordinateSpaceChanged;
    public bool Mode2DChanged;
    public bool GridChanged;
    public bool WireframesChanged;
    public bool SnapChanged;
    public bool FocusSelectedClicked;
    public bool ResetCameraClicked;
    public bool ImportTilemapClicked;
    public CameraOrientationSnap OrientationSnap;
    public bool PreferencesChanged;
}

public struct UiOverlayState
{
    public UiViewportTool Tool;
    public int ResolutionPresetIndex;
    public int CanvasWidth;
    public int CanvasHeight;
    public bool InteractivePreview;
    public bool ShowOverlays;
    public float ZoomPercent;
    public string StatsText;
    public Vector4 StatsAccentDot;
}

public struct UiOverlayResult
{
    public bool ToolChanged;
    public bool ResolutionChanged;
    public bool InteractivePreviewChanged;
    public bool ShowOverlaysChanged;
    public bool FitZoomClicked;
    public bool ResetZoomClicked;
    public bool PreferencesChanged;
}

public struct VfxOverlayState
{
    public bool IsPlaying;
    public bool ShowGrid;
    public bool ShowEmitterShape;
    public bool ShowFloor;
    public bool ShowProps;
    public VfxBackdropPreset Backdrop;
    public int LiveParticleCount;
    public string StatsText;
    public Vector4 StatsAccentDot;
    public Mat4 ViewMatrix;
    public float TimeScale;
    public bool AutoReplay;
    public float AutoReplayInterval;
    public VfxMotionPathMode MotionPath;
    public float MotionSpeed;
    public float MotionRadius;
    public bool SceneContextEnabled;
    public bool ShowTimeline;
    public int BurstCount;
    public float BottomReservedHeight;
}

public struct VfxOverlayResult
{
    public bool PlayPauseToggled;
    public bool BurstClicked;
    public bool ResetSimClicked;
    public bool GridChanged;
    public bool EmitterShapeChanged;
    public bool FloorChanged;
    public bool PropsChanged;
    public bool BackdropChanged;
    public bool ResetCameraClicked;
    public CameraOrientationSnap OrientationSnap;
    public bool PreferencesChanged;
    public bool TimeScaleChanged;
    public bool AutoReplayChanged;
    public bool AutoReplayIntervalChanged;
    public bool MotionPathChanged;
    public bool MotionParamsChanged;
    public bool SceneContextChanged;
    public bool ShowTimelineChanged;
}

/// <summary>
/// Unity 7-inspired translucent, floating, collapsible viewport overlays rendered inside the
/// active workspace viewport canvas (Left Tools Rail, Top Tool Settings / Grid &amp; Snap / View Options strip,
/// Top-Right clickable flat Orientation Gizmo, Bottom-Left Stats chip, and Backtick Overlays Menu).
/// Zero OOP; tracks exact screen-space hit bounds so clicking an overlay never leaks into 3D picking or camera drag.
/// </summary>
public static class EditorViewportOverlays
{
    public const string OverlaysPopupId = "##ViewportOverlaysPopup";

    private const float BaseInset = 8f;
    private const float OverlayGap = 6f;
    private const int MaxOverlayRects = 24;

    private static readonly float[] s_translateSnapPresets = { 0.25f, 0.5f, 1.0f, 2.0f };
    private static readonly float[] s_rotateSnapPresets = { 15f, 45f, 90f };
    private static readonly float[] s_vfxTimeScalePresets = { 0.25f, 0.5f, 1.0f, 2.0f };
    private static readonly string[] s_vfxMotionPathLabels =
    {
        "Stationary",
        "Orbit",
        "Figure-8",
        "Linear Sweep",
    };

    private static readonly string[] s_vfxMotionPathShortLabels =
    {
        "Static",
        "Orbit",
        "Fig-8",
        "Sweep",
    };

    private static readonly string[] s_uiPresetLabels =
    {
        "1280x720 (16:9)",
        "1920x1080 (16:9)",
        "1280x800 (Steam Deck)",
        "2560x1080 (21:9)",
        "Custom",
    };

    private static readonly int[] s_uiPresetWidths = { 1280, 1920, 1280, 2560, 1280 };
    private static readonly int[] s_uiPresetHeights = { 720, 1080, 800, 1080, 720 };

    private static readonly string[] s_vfxBackdropLabels =
    {
        "Studio Dark",
        "Neutral Mid",
        "Pitch Black",
        "Sky Light",
    };

    private static readonly string[] s_axisLabels = { "X", "-X", "Y", "-Y", "Z", "-Z" };

    private static readonly string[] s_axisTooltips =
    {
        "Snap to Right View (+X)",
        "Snap to Left View (-X)",
        "Snap to Top View (+Y)",
        "Snap to Bottom View (-Y)",
        "Snap to Front View (+Z)",
        "Snap to Back View (-Z)",
    };

    private readonly struct OverlayScreenRect
    {
        public readonly Vector2 Min;
        public readonly Vector2 Max;

        public OverlayScreenRect(Vector2 min, Vector2 max)
        {
            Min = min;
            Max = max;
        }

        public bool Contains(Vector2 pt)
        {
            return pt.X >= Min.X && pt.X <= Max.X && pt.Y >= Min.Y && pt.Y <= Max.Y;
        }
    }

    private struct OrientationAxisItem
    {
        public CameraOrientationSnap Snap;
        public int AxisIndex;
        public Vec3 ViewDir;
        public Vector4 Color;
        public bool IsPositive;
    }

    private static readonly OverlayScreenRect[] s_currentRects = new OverlayScreenRect[MaxOverlayRects];
    private static readonly OverlayScreenRect[] s_previousRects = new OverlayScreenRect[MaxOverlayRects];
    private static int s_currentRectCount;
    private static int s_previousRectCount;

    private static bool s_isOverlayHovered;
    private static bool s_isAnyOverlayActive;
    private static bool s_openOverlaysPopupRequested;
    private static bool s_hasPopupAnchorPos;
    private static Vector2 s_popupAnchorPos;
    private static int s_popupHandledFrame = -1;

    public static bool IsOverlayHovered => s_isOverlayHovered;

    public static bool IsAnyOverlayActive => s_isAnyOverlayActive;

    /// <summary>
    /// Returns true if <paramref name="screenPoint"/> falls inside any currently or most-recently rendered viewport overlay.
    /// Useful when camera input runs before overlay submission (e.g. VFX workspace).
    /// </summary>
    public static bool IsPointOverOverlay(Vector2 screenPoint)
    {
        for (int i = 0; i < s_currentRectCount; i++)
        {
            if (s_currentRects[i].Contains(screenPoint))
            {
                return true;
            }
        }

        for (int i = 0; i < s_previousRectCount; i++)
        {
            if (s_previousRects[i].Contains(screenPoint))
            {
                return true;
            }
        }

        return false;
    }

    public static void OpenOverlaysMenu()
    {
        s_openOverlaysPopupRequested = true;
        s_hasPopupAnchorPos = false;
    }

    public static void OpenOverlaysMenu(Vector2 screenPos)
    {
        s_openOverlaysPopupRequested = true;
        s_hasPopupAnchorPos = true;
        s_popupAnchorPos = screenPos;
    }

    public static string GetVfxBackdropLabel(VfxBackdropPreset preset)
    {
        int idx = (int)preset;
        if ((uint)idx < (uint)s_vfxBackdropLabels.Length)
        {
            return s_vfxBackdropLabels[idx];
        }

        return s_vfxBackdropLabels[0];
    }

    public static string GetVfxMotionPathLabel(VfxMotionPathMode mode)
    {
        int idx = (int)mode;
        if ((uint)idx < (uint)s_vfxMotionPathLabels.Length)
        {
            return s_vfxMotionPathLabels[idx];
        }

        return s_vfxMotionPathLabels[0];
    }

    /// <summary>
    /// Registers an additional custom viewport overlay screen rect (such as the docked VFX Timeline Scrubber)
    /// into the current frame's hit-mask so clicking or dragging inside it never leaks into viewport camera input.
    /// </summary>
    public static void RegisterExternalOverlayRect(Vector2 min, Vector2 max, bool hovered, bool active)
    {
        if (s_currentRectCount < MaxOverlayRects)
        {
            s_currentRects[s_currentRectCount++] = new OverlayScreenRect(min, max);
        }

        Vector2 mouse = ImGui.GetMousePos();
        bool inside = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
        if (hovered || inside)
        {
            s_isOverlayHovered = true;
        }

        if (active || (inside && ImGui.IsMouseDown(ImGuiMouseButton.Left)))
        {
            s_isAnyOverlayActive = true;
        }
    }

    public static ColorF GetVfxBackdropClearColor(VfxBackdropPreset preset)
    {
        switch (preset)
        {
            case VfxBackdropPreset.NeutralMid:
                return new ColorF(0.18f, 0.19f, 0.21f, 1.0f);

            case VfxBackdropPreset.PitchBlack:
                return new ColorF(0.012f, 0.014f, 0.018f, 1.0f);

            case VfxBackdropPreset.SkyLight:
                return new ColorF(0.46f, 0.55f, 0.67f, 1.0f);

            default:
                return new ColorF(0.05f, 0.07f, 0.11f, 1.0f);
        }
    }

    /// <summary>
    /// Renders Unity 7 floating overlays inside the Level workspace viewport canvas.
    /// </summary>
    public static LevelOverlayResult DrawLevelOverlays(
        Vector2 viewportImageMin,
        Vector2 viewportImageSize,
        ref EditorOverlayConfig overlays,
        ref LevelOverlayState state)
    {
        BeginViewportOverlayPass(viewportImageMin, viewportImageSize);
        LevelOverlayResult result = default;

        if (viewportImageSize.X < 140f || viewportImageSize.Y < 100f)
        {
            result.PreferencesChanged |= DrawOverlaysMenuPopup(ref overlays);
            return result;
        }

        float scale = EditorTheme.ActiveScale;
        float inset = MathF.Round(BaseInset * scale);
        float gap = MathF.Round(OverlayGap * scale);
        Vector2 vpMax = viewportImageMin + viewportImageSize;

        // Backtick hotkey inside hovered/focused viewport opens Overlays Menu
        CheckBacktickHotkey(viewportImageMin, vpMax);

        float railRightX = viewportImageMin.X + inset;
        if (overlays.ShowOverlays && overlays.ShowToolsRail)
        {
            Vector2 railPos = new(viewportImageMin.X + inset, viewportImageMin.Y + inset);
            bool railCollapsed = overlays.IsCollapsed(EditorOverlayConfig.CollapseToolsRail);
            Vector2 railSize = DrawLevelToolsRail(railPos, viewportImageMin, vpMax, overlays.Opacity, ref railCollapsed, ref state, ref result);
            if (railCollapsed != overlays.IsCollapsed(EditorOverlayConfig.CollapseToolsRail))
            {
                overlays.SetCollapsed(EditorOverlayConfig.CollapseToolsRail, railCollapsed);
                result.PreferencesChanged = true;
            }

            railRightX = railPos.X + railSize.X + gap;
        }

        // Top-right flat clickable Orientation Gizmo
        float gizmoLeftX = vpMax.X - inset;
        if (overlays.ShowOverlays && overlays.ShowOrientationGizmo)
        {
            CameraOrientationSnap snap = DrawOrientationGizmo(
                viewportImageMin,
                vpMax,
                inset,
                overlays.Opacity,
                in state.ViewMatrix,
                allow2DToggle: true,
                is2DMode: state.Is2DMode,
                out Vector2 gizmoMin);
            gizmoLeftX = gizmoMin.X - gap;

            if (snap == CameraOrientationSnap.Toggle2D3D)
            {
                state.Is2DMode = !state.Is2DMode;
                result.Mode2DChanged = true;
            }
            else if (snap != CameraOrientationSnap.None)
            {
                result.OrientationSnap = snap;
            }
        }

        // Top floating strip (Tool Settings + Grid/Snap + View Options)
        if (overlays.ShowOverlays && (overlays.ShowToolSettings || overlays.ShowGridSnap || overlays.ShowViewOptions))
        {
            float maxStripW = MathF.Max(80f, gizmoLeftX - railRightX);
            Vector2 stripPos = new(railRightX, viewportImageMin.Y + inset);
            bool stripCollapsed = overlays.IsCollapsed(EditorOverlayConfig.CollapseToolSettings);
            DrawLevelTopStrip(
                stripPos,
                maxStripW,
                viewportImageMin,
                vpMax,
                ref overlays,
                ref stripCollapsed,
                ref state,
                ref result);

            if (stripCollapsed != overlays.IsCollapsed(EditorOverlayConfig.CollapseToolSettings))
            {
                overlays.SetCollapsed(EditorOverlayConfig.CollapseToolSettings, stripCollapsed);
                result.PreferencesChanged = true;
            }
        }

        // Bottom-right subtle Overlays Menu trigger (always reachable even in Clean Canvas mode)
        float menuTriggerLeftX = DrawOverlaysMenuTrigger(viewportImageMin, vpMax, inset, overlays.ShowOverlays ? overlays.Opacity : 0.65f, overlays.ShowOverlays);

        // Bottom-left compact stats HUD chip
        if (overlays.ShowOverlays && overlays.ShowViewportStats && !string.IsNullOrEmpty(state.StatsText))
        {
            float maxStatsW = MathF.Max(80f, menuTriggerLeftX - (viewportImageMin.X + inset) - gap);
            DrawBottomLeftStatsChip(
                viewportImageMin,
                vpMax,
                inset,
                maxStatsW,
                overlays.Opacity,
                state.StatsText,
                state.StatsAccentDot);
        }

        result.PreferencesChanged |= DrawOverlaysMenuPopup(ref overlays);
        TrackActivePopups();
        return result;
    }

    /// <summary>
    /// Renders Unity 7 floating overlays inside the UI Layout workspace viewport canvas.
    /// </summary>
    public static UiOverlayResult DrawUiOverlays(
        Vector2 viewportImageMin,
        Vector2 viewportImageSize,
        ref EditorOverlayConfig overlays,
        ref UiOverlayState state)
    {
        BeginViewportOverlayPass(viewportImageMin, viewportImageSize);
        UiOverlayResult result = default;

        if (viewportImageSize.X < 140f || viewportImageSize.Y < 100f)
        {
            result.PreferencesChanged |= DrawOverlaysMenuPopup(ref overlays);
            return result;
        }

        float scale = EditorTheme.ActiveScale;
        float inset = MathF.Round(BaseInset * scale);
        float gap = MathF.Round(OverlayGap * scale);
        Vector2 vpMax = viewportImageMin + viewportImageSize;

        CheckBacktickHotkey(viewportImageMin, vpMax);

        float railRightX = viewportImageMin.X + inset;
        if (overlays.ShowOverlays && overlays.ShowToolsRail)
        {
            Vector2 railPos = new(viewportImageMin.X + inset, viewportImageMin.Y + inset);
            bool railCollapsed = overlays.IsCollapsed(EditorOverlayConfig.CollapseToolsRail);
            Vector2 railSize = DrawUiToolsRail(railPos, viewportImageMin, vpMax, overlays.Opacity, ref railCollapsed, ref state, ref result);
            if (railCollapsed != overlays.IsCollapsed(EditorOverlayConfig.CollapseToolsRail))
            {
                overlays.SetCollapsed(EditorOverlayConfig.CollapseToolsRail, railCollapsed);
                result.PreferencesChanged = true;
            }

            railRightX = railPos.X + railSize.X + gap;
        }

        // Top floating strip (Resolution preset + Interactive + Guides + Fit/Reset zoom)
        if (overlays.ShowOverlays && (overlays.ShowToolSettings || overlays.ShowGridSnap || overlays.ShowViewOptions))
        {
            float maxStripW = MathF.Max(80f, (vpMax.X - inset) - railRightX);
            Vector2 stripPos = new(railRightX, viewportImageMin.Y + inset);
            bool stripCollapsed = overlays.IsCollapsed(EditorOverlayConfig.CollapseToolSettings);
            DrawUiTopStrip(
                stripPos,
                maxStripW,
                viewportImageMin,
                vpMax,
                ref overlays,
                ref stripCollapsed,
                ref state,
                ref result);

            if (stripCollapsed != overlays.IsCollapsed(EditorOverlayConfig.CollapseToolSettings))
            {
                overlays.SetCollapsed(EditorOverlayConfig.CollapseToolSettings, stripCollapsed);
                result.PreferencesChanged = true;
            }
        }

        float menuTriggerLeftX = DrawOverlaysMenuTrigger(viewportImageMin, vpMax, inset, overlays.ShowOverlays ? overlays.Opacity : 0.65f, overlays.ShowOverlays);

        if (overlays.ShowOverlays && overlays.ShowViewportStats && !string.IsNullOrEmpty(state.StatsText))
        {
            float maxStatsW = MathF.Max(80f, menuTriggerLeftX - (viewportImageMin.X + inset) - gap);
            DrawBottomLeftStatsChip(
                viewportImageMin,
                vpMax,
                inset,
                maxStatsW,
                overlays.Opacity,
                state.StatsText,
                state.StatsAccentDot);
        }

        result.PreferencesChanged |= DrawOverlaysMenuPopup(ref overlays);
        TrackActivePopups();
        return result;
    }

    /// <summary>
    /// Renders Unity 7 floating overlays inside the VFX &amp; Look-Dev workspace viewport canvas.
    /// </summary>
    public static VfxOverlayResult DrawVfxOverlays(
        Vector2 viewportImageMin,
        Vector2 viewportImageSize,
        ref EditorOverlayConfig overlays,
        ref VfxOverlayState state)
    {
        BeginViewportOverlayPass(viewportImageMin, viewportImageSize);
        VfxOverlayResult result = default;

        if (viewportImageSize.X < 140f || viewportImageSize.Y < 100f)
        {
            result.PreferencesChanged |= DrawOverlaysMenuPopup(ref overlays);
            return result;
        }

        float scale = EditorTheme.ActiveScale;
        float inset = MathF.Round(BaseInset * scale);
        float gap = MathF.Round(OverlayGap * scale);
        Vector2 vpMax = viewportImageMin + viewportImageSize;

        CheckBacktickHotkey(viewportImageMin, vpMax);

        float railRightX = viewportImageMin.X + inset;
        if (overlays.ShowOverlays && overlays.ShowToolsRail)
        {
            Vector2 railPos = new(viewportImageMin.X + inset, viewportImageMin.Y + inset);
            bool railCollapsed = overlays.IsCollapsed(EditorOverlayConfig.CollapseToolsRail);
            Vector2 railSize = DrawVfxToolsRail(railPos, viewportImageMin, vpMax, overlays.Opacity, ref railCollapsed, ref state, ref result);
            if (railCollapsed != overlays.IsCollapsed(EditorOverlayConfig.CollapseToolsRail))
            {
                overlays.SetCollapsed(EditorOverlayConfig.CollapseToolsRail, railCollapsed);
                result.PreferencesChanged = true;
            }

            railRightX = railPos.X + railSize.X + gap;
        }

        float gizmoLeftX = vpMax.X - inset;
        if (overlays.ShowOverlays && overlays.ShowOrientationGizmo)
        {
            CameraOrientationSnap snap = DrawOrientationGizmo(
                viewportImageMin,
                vpMax,
                inset,
                overlays.Opacity,
                in state.ViewMatrix,
                allow2DToggle: false,
                is2DMode: false,
                out Vector2 gizmoMin);
            gizmoLeftX = gizmoMin.X - gap;

            if (snap == CameraOrientationSnap.Reset)
            {
                result.ResetCameraClicked = true;
            }
            else if (snap != CameraOrientationSnap.None)
            {
                result.OrientationSnap = snap;
            }
        }

        if (overlays.ShowOverlays && (overlays.ShowToolSettings || overlays.ShowGridSnap || overlays.ShowViewOptions))
        {
            float maxStripW = MathF.Max(80f, gizmoLeftX - railRightX);
            Vector2 stripPos = new(railRightX, viewportImageMin.Y + inset);
            bool stripCollapsed = overlays.IsCollapsed(EditorOverlayConfig.CollapseToolSettings);
            DrawVfxTopStrip(
                stripPos,
                maxStripW,
                viewportImageMin,
                vpMax,
                ref overlays,
                ref stripCollapsed,
                ref state,
                ref result);

            if (stripCollapsed != overlays.IsCollapsed(EditorOverlayConfig.CollapseToolSettings))
            {
                overlays.SetCollapsed(EditorOverlayConfig.CollapseToolSettings, stripCollapsed);
                result.PreferencesChanged = true;
            }
        }

        float bottomReserve = float.IsFinite(state.BottomReservedHeight) && state.BottomReservedHeight > 0f
            ? state.BottomReservedHeight
            : 0f;
        Vector2 bottomVpMax = new(vpMax.X, MathF.Max(viewportImageMin.Y + 72f, vpMax.Y - bottomReserve));

        float menuTriggerLeftX = DrawOverlaysMenuTrigger(viewportImageMin, bottomVpMax, inset, overlays.ShowOverlays ? overlays.Opacity : 0.65f, overlays.ShowOverlays);

        if (overlays.ShowOverlays && overlays.ShowViewportStats && !string.IsNullOrEmpty(state.StatsText))
        {
            float maxStatsW = MathF.Max(80f, menuTriggerLeftX - (viewportImageMin.X + inset) - gap);
            DrawBottomLeftStatsChip(
                viewportImageMin,
                bottomVpMax,
                inset,
                maxStatsW,
                overlays.Opacity,
                state.StatsText,
                state.StatsAccentDot);
        }

        result.PreferencesChanged |= DrawOverlaysMenuPopup(ref overlays);
        TrackActivePopups();
        return result;
    }

    /// <summary>
    /// Draws the Unity 7 Overlays Menu popup (<c>##ViewportOverlaysPopup</c>) when opened via
    /// the backtick (<c>`</c>) hotkey, overlay menu trigger, or Wave 3 menu/toolbar hook.
    /// </summary>
    public static bool DrawOverlaysMenuPopup(ref EditorOverlayConfig overlays)
    {
        int currentFrame = ImGui.GetFrameCount();
        if (s_popupHandledFrame == currentFrame)
        {
            return false;
        }

        s_popupHandledFrame = currentFrame;

        if (s_openOverlaysPopupRequested)
        {
            if (s_hasPopupAnchorPos)
            {
                ImGui.SetNextWindowPos(s_popupAnchorPos, ImGuiCond.Appearing, new Vector2(1.0f, 1.0f));
            }

            ImGui.OpenPopup(OverlaysPopupId);
            s_openOverlaysPopupRequested = false;
            s_hasPopupAnchorPos = false;
        }

        bool changed = false;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorTheme.BgPopup);
        bool popupOpen = ImGui.BeginPopup(OverlaysPopupId);
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();

        if (!popupOpen)
        {
            return false;
        }

        s_isOverlayHovered = true;
        s_isAnyOverlayActive = true;

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.Layers + "  Viewport Overlays");
        EditorUi.PopFont(bold);

        ImGui.SameLine(0f, 12f);
        ImGuiFieldHelpers.TextDisabledUnformatted("(`)");
        ImGui.Separator();

        // Quick Overlay Presets (Default / Minimal / Clean Canvas)
        bool isDefault = overlays.ShowOverlays && overlays.Preset == EditorOverlayPreset.Default;
        bool isMinimal = overlays.ShowOverlays && overlays.Preset == EditorOverlayPreset.Minimal;
        bool isClean = !overlays.ShowOverlays || overlays.Preset == EditorOverlayPreset.CleanCanvas;

        if (EditorUi.SegmentedButton("OvPreDef", "Default", isDefault, first: true, last: false, minWidth: 62f, height: 22f, tooltip: "Show all viewport overlays"))
        {
            float keepOpacity = overlays.Opacity;
            overlays = EditorOverlayConfig.FromPreset(EditorOverlayPreset.Default);
            overlays.Opacity = keepOpacity;
            changed = true;
        }

        if (EditorUi.SegmentedButton("OvPreMin", "Minimal", isMinimal, first: false, last: false, minWidth: 62f, height: 22f, tooltip: "Keep Tools Rail, Grid/Snap, and Orientation Gizmo"))
        {
            float keepOpacity = overlays.Opacity;
            overlays = EditorOverlayConfig.FromPreset(EditorOverlayPreset.Minimal);
            overlays.Opacity = keepOpacity;
            changed = true;
        }

        if (EditorUi.SegmentedButton("OvPreClean", "Clean Canvas", isClean, first: false, last: true, minWidth: 88f, height: 22f, tooltip: "Hide all overlays for unobstructed viewport framing"))
        {
            float keepOpacity = overlays.Opacity;
            overlays = EditorOverlayConfig.FromPreset(EditorOverlayPreset.CleanCanvas);
            overlays.Opacity = keepOpacity;
            changed = true;
        }

        ImGui.Dummy(new Vector2(0f, 3f));

        if (EditorUi.ToolbarButton("OvShowAll", EditorIcons.Eye, "Show All", "Enable all floating viewport overlays", height: 22f))
        {
            overlays.ShowOverlays = true;
            overlays.ShowToolsRail = true;
            overlays.ShowToolSettings = true;
            overlays.ShowGridSnap = true;
            overlays.ShowViewOptions = true;
            overlays.ShowOrientationGizmo = true;
            overlays.ShowViewportStats = true;
            overlays.CollapsedMask = 0u;
            overlays.Preset = EditorOverlayPreset.Default;
            changed = true;
        }

        ImGui.SameLine(0f, 6f);
        if (EditorUi.ToolbarButton("OvHideAll", EditorIcons.EyeOff, "Hide All", "Hide all overlays (press ` or click corner icon to restore)", height: 22f))
        {
            overlays.ShowOverlays = false;
            overlays.Preset = EditorOverlayPreset.CleanCanvas;
            changed = true;
        }

        ImGui.Separator();

        // Per-overlay eye visibility rows
        changed |= DrawOverlayVisibilityRow("OvEyeTools", "Tools Rail", ref overlays.ShowToolsRail, ref overlays);
        changed |= DrawOverlayVisibilityRow("OvEyeSettings", "Tool Settings", ref overlays.ShowToolSettings, ref overlays);
        changed |= DrawOverlayVisibilityRow("OvEyeGrid", "Grid & Snap", ref overlays.ShowGridSnap, ref overlays);
        changed |= DrawOverlayVisibilityRow("OvEyeView", "View Options", ref overlays.ShowViewOptions, ref overlays);
        changed |= DrawOverlayVisibilityRow("OvEyeGizmo", "Orientation Gizmo", ref overlays.ShowOrientationGizmo, ref overlays);
        changed |= DrawOverlayVisibilityRow("OvEyeStats", "Viewport Stats", ref overlays.ShowViewportStats, ref overlays);

        ImGui.Separator();

        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        ImGui.TextUnformatted("Opacity");
        ImGui.PopStyleColor();
        ImGui.SameLine(0f, 10f);
        ImGui.SetNextItemWidth(148f);
        float opacityPct = overlays.Opacity * 100f;
        if (ImGui.SliderFloat("##OvOpacitySlider", ref opacityPct, EditorOverlayConfig.MinOpacity * 100f, EditorOverlayConfig.MaxOpacity * 100f, "%.0f%%", ImGuiSliderFlags.ClampOnInput))
        {
            overlays.Opacity = Math.Clamp(opacityPct / 100f, EditorOverlayConfig.MinOpacity, EditorOverlayConfig.MaxOpacity);
            changed = true;
        }

        ImGui.EndPopup();
        return changed;
    }

    private static bool DrawOverlayVisibilityRow(string id, string label, ref bool visible, ref EditorOverlayConfig overlays)
    {
        bool changed = false;
        float rowH = MathF.Round(ImGui.GetFrameHeight());
        ImGui.PushID(id);
        if (EditorUi.EyeToggleButton("##eye", ref visible, rowH))
        {
            if (visible && !overlays.ShowOverlays)
            {
                overlays.ShowOverlays = true;
            }

            changed = true;
        }

        ImGui.SameLine(0f, 6f);
        ImGui.PushStyleColor(ImGuiCol.Text, visible && overlays.ShowOverlays ? EditorTheme.TextPrimary : EditorTheme.TextMuted);
        if (ImGui.Selectable(label, false, ImGuiSelectableFlags.NoAutoClosePopups, new Vector2(0f, rowH)))
        {
            visible = !visible;
            if (visible && !overlays.ShowOverlays)
            {
                overlays.ShowOverlays = true;
            }

            changed = true;
        }

        ImGui.PopStyleColor();
        ImGui.PopID();
        return changed;
    }

    private static Vector2 DrawLevelToolsRail(
        Vector2 pos,
        Vector2 vpMin,
        Vector2 vpMax,
        float opacity,
        ref bool collapsed,
        ref LevelOverlayState state,
        ref LevelOverlayResult result)
    {
        Vector2 clamped = ClampOverlayOrigin(pos, vpMin, vpMax, 38f, collapsed ? 36f : 186f);
        Vector2 actualSize = new(36f, collapsed ? 34f : 176f);

        if (EditorUi.BeginViewportOverlay("##OvLevelToolsRail", clamped, opacity, border: true))
        {
            if (collapsed)
            {
                string activeIcon = state.Tool switch
                {
                    LevelViewportTool.OrbitView => EditorIcons.Hand,
                    LevelViewportTool.Rotate => EditorIcons.Rotate,
                    LevelViewportTool.Scale => EditorIcons.Scale,
                    _ => EditorIcons.Move,
                };
                if (EditorUi.OverlayIconButton("OvRailExpand", activeIcon, "Expand Tools Rail", active: true, size: 24f))
                {
                    collapsed = false;
                }
            }
            else
            {
                if (DrawCollapseGripButton("OvRailGrip", horizontal: true, tooltip: "Collapse Tools Rail"))
                {
                    collapsed = true;
                }

                ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(2f, 3f));

                if (EditorUi.OverlayIconButton("OvToolOrbit", EditorIcons.Hand, "View / Orbit (Q)\nDrag LMB to orbit (3D) or pan (2D)", state.Tool == LevelViewportTool.OrbitView, size: 24f))
                {
                    if (state.Tool != LevelViewportTool.OrbitView)
                    {
                        state.Tool = LevelViewportTool.OrbitView;
                        result.ToolChanged = true;
                    }
                }

                if (EditorUi.OverlayIconButton("OvToolMove", EditorIcons.Move, "Move Tool (W)", state.Tool == LevelViewportTool.Move, size: 24f))
                {
                    if (state.Tool != LevelViewportTool.Move)
                    {
                        state.Tool = LevelViewportTool.Move;
                        result.ToolChanged = true;
                    }
                }

                if (EditorUi.OverlayIconButton("OvToolRot", EditorIcons.Rotate, "Rotate Tool (E)", state.Tool == LevelViewportTool.Rotate, size: 24f))
                {
                    if (state.Tool != LevelViewportTool.Rotate)
                    {
                        state.Tool = LevelViewportTool.Rotate;
                        result.ToolChanged = true;
                    }
                }

                if (EditorUi.OverlayIconButton("OvToolScl", EditorIcons.Scale, "Scale Tool (R)", state.Tool == LevelViewportTool.Scale, size: 24f))
                {
                    if (state.Tool != LevelViewportTool.Scale)
                    {
                        state.Tool = LevelViewportTool.Scale;
                        result.ToolChanged = true;
                    }
                }

                DrawHorizontalHairline(MathF.Round(24f * EditorTheme.ActiveScale));

                if (EditorUi.OverlayIconButton(
                    "OvTool2D3D",
                    state.Is2DMode ? "2D" : "3D",
                    state.Is2DMode ? "2D Orthographic Mode (click for 3D Perspective)" : "3D Perspective Mode (click for 2D Orthographic)",
                    state.Is2DMode,
                    size: 24f))
                {
                    state.Is2DMode = !state.Is2DMode;
                    result.Mode2DChanged = true;
                }

                ImGui.PopStyleVar();
            }

            RecordCurrentChildOverlay(out actualSize);
        }

        EditorUi.EndViewportOverlay();
        return actualSize;
    }

    private static void DrawLevelTopStrip(
        Vector2 startPos,
        float maxStripWidth,
        Vector2 vpMin,
        Vector2 vpMax,
        ref EditorOverlayConfig overlays,
        ref bool collapsed,
        ref LevelOverlayState state,
        ref LevelOverlayResult result)
    {
        float scale = EditorTheme.ActiveScale;
        Vector2 clamped = ClampOverlayOrigin(startPos, vpMin, vpMax, MathF.Min(maxStripWidth, 90f), 34f);

        if (EditorUi.BeginViewportOverlay("##OvLevelTopStrip", clamped, overlays.Opacity, border: true))
        {
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 2f));
            if (collapsed)
            {
                if (EditorUi.OverlayToggleChip("OvTopExpand", EditorIcons.SlidersHorizontal, "Tools", active: false, tooltip: "Expand Tool Settings, Grid/Snap & View Options"))
                {
                    collapsed = false;
                }
            }
            else
            {
                if (DrawCollapseGripButton("OvTopGrip", horizontal: false, tooltip: "Collapse Top Overlay Strip"))
                {
                    collapsed = true;
                }

                bool compactLabels = maxStripWidth < MathF.Round(390f * scale);
                bool drewGroup = false;

                // Group 1: Tool Settings (Local / World)
                if (overlays.ShowToolSettings)
                {
                    ImGui.SameLine(0f, 4f);
                    bool isLocal = state.CoordinateSpace == GizmoCoordinateSpace.Local;
                    string spaceLabel = compactLabels ? (isLocal ? "Loc" : "Wld") : (isLocal ? "Local" : "World");
                    if (EditorUi.OverlayToggleChip(
                        "OvCoordSpace",
                        isLocal ? EditorIcons.Box : EditorIcons.Compass,
                        spaceLabel,
                        isLocal,
                        "Toggle transform coordinate space (World / Local)"))
                    {
                        state.CoordinateSpace = isLocal ? GizmoCoordinateSpace.World : GizmoCoordinateSpace.Local;
                        result.CoordinateSpaceChanged = true;
                    }

                    drewGroup = true;
                }

                // Group 2: Grid & Snap
                if (overlays.ShowGridSnap)
                {
                    if (drewGroup)
                    {
                        ImGui.SameLine(0f, 4f);
                        DrawOverlayDivider();
                    }

                    ImGui.SameLine(0f, 4f);
                    if (DrawDisplayToggleChip(
                        "OvLvGrid",
                        EditorIcons.Grid,
                        compactLabels ? string.Empty : "Grid",
                        state.ShowGrid,
                        state.Is2DMode ? "Toggle 2D XY reference grid" : "Toggle 3D ground grid"))
                    {
                        state.ShowGrid = !state.ShowGrid;
                        result.GridChanged = true;
                    }

                    ImGui.SameLine(0f, 3f);
                    if (EditorUi.OverlayToggleChip(
                        "OvLvSnap",
                        EditorIcons.Magnet,
                        compactLabels ? string.Empty : "Snap",
                        state.SnapEnabled,
                        $"Toggle transform snapping (Move: {state.SnapTranslate:0.##}, Rot: {state.SnapRotateDeg:0.#}°)"))
                    {
                        state.SnapEnabled = !state.SnapEnabled;
                        result.SnapChanged = true;
                    }

                    ImGui.SameLine(0f, 2f);
                    string snapStepText = $"{state.SnapTranslate:0.##} {EditorIcons.ChevronDown}";
                    if (EditorUi.OverlayToggleChip(
                        "OvSnapDrop",
                        string.Empty,
                        snapStepText,
                        ImGui.IsPopupOpen("##OvSnapPopup"),
                        "Configure grid snap increments (Move / Rotate / Scale)"))
                    {
                        ImGui.OpenPopup("##OvSnapPopup");
                    }

                    DrawSnapSettingsPopup(ref state, ref result);
                    drewGroup = true;
                }

                // Group 3: View Options dropdown
                if (overlays.ShowViewOptions)
                {
                    if (drewGroup)
                    {
                        ImGui.SameLine(0f, 4f);
                        DrawOverlayDivider();
                    }

                    ImGui.SameLine(0f, 4f);
                    string viewLabel = compactLabels ? EditorIcons.ChevronDown : $"View {EditorIcons.ChevronDown}";
                    if (EditorUi.OverlayToggleChip(
                        "OvViewDrop",
                        EditorIcons.Eye,
                        viewLabel,
                        ImGui.IsPopupOpen("##OvViewPopup"),
                        "Viewport display, camera & tilemap import options"))
                    {
                        ImGui.OpenPopup("##OvViewPopup");
                    }

                    DrawLevelViewOptionsPopup(ref state, ref result);
                }
            }

            ImGui.PopStyleVar();
            RecordCurrentChildOverlay(out _);
        }

        EditorUi.EndViewportOverlay();
    }

    private static void DrawSnapSettingsPopup(ref LevelOverlayState state, ref LevelOverlayResult result)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorTheme.BgPopup);
        bool open = ImGui.BeginPopup("##OvSnapPopup");
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        if (!open)
        {
            return;
        }

        s_isOverlayHovered = true;
        s_isAnyOverlayActive = true;

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.Magnet + "  Grid & Snap Settings");
        EditorUi.PopFont(bold);
        ImGui.Separator();

        bool snapOn = state.SnapEnabled;
        if (ImGui.Checkbox("Enable Snapping", ref snapOn))
        {
            state.SnapEnabled = snapOn;
            result.SnapChanged = true;
        }

        ImGui.Dummy(new Vector2(0f, 3f));
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        ImGui.TextUnformatted("Move Increment");
        ImGui.PopStyleColor();

        for (int i = 0; i < s_translateSnapPresets.Length; i++)
        {
            float val = s_translateSnapPresets[i];
            bool active = MathF.Abs(state.SnapTranslate - val) < 1e-3f;
            if (EditorUi.SegmentedButton($"SnapT_{i}", $"{val:0.##}", active, first: i == 0, last: i == s_translateSnapPresets.Length - 1, minWidth: 42f, height: 22f))
            {
                state.SnapTranslate = val;
                state.SnapEnabled = true;
                result.SnapChanged = true;
            }
        }

        ImGui.SetNextItemWidth(174f);
        if (EditorUi.NumericDragFloat("##SnapTCustom", ref state.SnapTranslate, out _, 0.05f, 0.05f, 16f, "Move: %.2f"))
        {
            state.SnapTranslate = Math.Clamp(state.SnapTranslate, 0.05f, 16f);
            result.SnapChanged = true;
        }

        ImGui.Dummy(new Vector2(0f, 3f));
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        ImGui.TextUnformatted("Rotate Increment");
        ImGui.PopStyleColor();

        for (int i = 0; i < s_rotateSnapPresets.Length; i++)
        {
            float deg = s_rotateSnapPresets[i];
            bool active = MathF.Abs(state.SnapRotateDeg - deg) < 1e-2f;
            if (EditorUi.SegmentedButton($"SnapR_{i}", $"{deg:0}°", active, first: i == 0, last: i == s_rotateSnapPresets.Length - 1, minWidth: 56f, height: 22f))
            {
                state.SnapRotateDeg = deg;
                state.SnapEnabled = true;
                result.SnapChanged = true;
            }
        }

        ImGui.SetNextItemWidth(174f);
        if (EditorUi.NumericDragFloat("##SnapSCustom", ref state.SnapScale, out _, 0.05f, 0.05f, 4f, "Scale: %.2f"))
        {
            state.SnapScale = Math.Clamp(state.SnapScale, 0.05f, 4f);
            result.SnapChanged = true;
        }

        ImGui.EndPopup();
    }

    private static void DrawLevelViewOptionsPopup(ref LevelOverlayState state, ref LevelOverlayResult result)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorTheme.BgPopup);
        bool open = ImGui.BeginPopup("##OvViewPopup");
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        if (!open)
        {
            return;
        }

        s_isOverlayHovered = true;
        s_isAnyOverlayActive = true;

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.Eye + "  View Options");
        EditorUi.PopFont(bold);
        ImGui.Separator();

        bool showWire = state.ShowWireframes;
        if (ImGui.MenuItem(EditorIcons.Box + "  Show Wireframes", string.Empty, ref showWire))
        {
            state.ShowWireframes = showWire;
            result.WireframesChanged = true;
        }

        bool showGrid = state.ShowGrid;
        if (ImGui.MenuItem(EditorIcons.Grid + "  Show Reference Grid", string.Empty, ref showGrid))
        {
            state.ShowGrid = showGrid;
            result.GridChanged = true;
        }

        ImGui.Separator();
        if (ImGui.MenuItem(EditorIcons.Focus + "  Focus Selected", "F"))
        {
            result.FocusSelectedClicked = true;
        }

        if (ImGui.MenuItem(EditorIcons.RotateCcw + "  Reset Camera"))
        {
            result.ResetCameraClicked = true;
        }

        ImGui.Separator();
        if (ImGui.MenuItem(EditorIcons.Map + "  Import Tilemap (.ldtk / .tmj)..."))
        {
            result.ImportTilemapClicked = true;
        }

        ImGui.EndPopup();
    }

    private static Vector2 DrawUiToolsRail(
        Vector2 pos,
        Vector2 vpMin,
        Vector2 vpMax,
        float opacity,
        ref bool collapsed,
        ref UiOverlayState state,
        ref UiOverlayResult result)
    {
        Vector2 clamped = ClampOverlayOrigin(pos, vpMin, vpMax, 38f, collapsed ? 36f : 124f);
        Vector2 actualSize = new(36f, collapsed ? 34f : 116f);

        if (EditorUi.BeginViewportOverlay("##OvUiToolsRail", clamped, opacity, border: true))
        {
            if (collapsed)
            {
                string icon = state.InteractivePreview
                    ? EditorIcons.MousePointerClick
                    : (state.Tool == UiViewportTool.ResizeAnchors ? EditorIcons.Frame : EditorIcons.MousePointer);
                if (EditorUi.OverlayIconButton("OvUiRailExpand", icon, "Expand UI Tools Rail", active: true, size: 24f))
                {
                    collapsed = false;
                }
            }
            else
            {
                if (DrawCollapseGripButton("OvUiRailGrip", horizontal: true, tooltip: "Collapse Tools Rail"))
                {
                    collapsed = true;
                }

                ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(2f, 3f));

                bool isSelect = !state.InteractivePreview && state.Tool == UiViewportTool.SelectMove;
                if (EditorUi.OverlayIconButton("OvUiSelect", EditorIcons.MousePointer, "Select / Move Widget (Design Mode)", isSelect, size: 24f))
                {
                    if (state.InteractivePreview)
                    {
                        state.InteractivePreview = false;
                        result.InteractivePreviewChanged = true;
                    }

                    if (state.Tool != UiViewportTool.SelectMove)
                    {
                        state.Tool = UiViewportTool.SelectMove;
                        result.ToolChanged = true;
                    }
                }

                bool isAnchors = !state.InteractivePreview && state.Tool == UiViewportTool.ResizeAnchors;
                if (EditorUi.OverlayIconButton("OvUiAnchors", EditorIcons.Frame, "Resize & Anchor Guides Mode", isAnchors, size: 24f))
                {
                    if (state.InteractivePreview)
                    {
                        state.InteractivePreview = false;
                        result.InteractivePreviewChanged = true;
                    }

                    if (!state.ShowOverlays)
                    {
                        state.ShowOverlays = true;
                        result.ShowOverlaysChanged = true;
                    }

                    if (state.Tool != UiViewportTool.ResizeAnchors)
                    {
                        state.Tool = UiViewportTool.ResizeAnchors;
                        result.ToolChanged = true;
                    }
                }

                DrawHorizontalHairline(MathF.Round(24f * EditorTheme.ActiveScale));

                if (EditorUi.OverlayIconButton("OvUiPlay", EditorIcons.MousePointerClick, "Interactive Live Preview (Test Buttons/Sliders/Inputs)", state.InteractivePreview, size: 24f))
                {
                    state.InteractivePreview = !state.InteractivePreview;
                    result.InteractivePreviewChanged = true;
                }

                ImGui.PopStyleVar();
            }

            RecordCurrentChildOverlay(out actualSize);
        }

        EditorUi.EndViewportOverlay();
        return actualSize;
    }

    private static void DrawUiTopStrip(
        Vector2 startPos,
        float maxStripWidth,
        Vector2 vpMin,
        Vector2 vpMax,
        ref EditorOverlayConfig overlays,
        ref bool collapsed,
        ref UiOverlayState state,
        ref UiOverlayResult result)
    {
        float scale = EditorTheme.ActiveScale;
        Vector2 clamped = ClampOverlayOrigin(startPos, vpMin, vpMax, MathF.Min(maxStripWidth, 120f), 34f);

        if (EditorUi.BeginViewportOverlay("##OvUiTopStrip", clamped, overlays.Opacity, border: true))
        {
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 2f));
            if (collapsed)
            {
                if (EditorUi.OverlayToggleChip("OvUiTopExpand", EditorIcons.LayoutTemplate, $"{state.CanvasWidth}×{state.CanvasHeight}", active: false, tooltip: "Expand UI Viewport Overlay Strip"))
                {
                    collapsed = false;
                }
            }
            else
            {
                if (DrawCollapseGripButton("OvUiTopGrip", horizontal: false, tooltip: "Collapse Top Overlay Strip"))
                {
                    collapsed = true;
                }

                bool compact = maxStripWidth < MathF.Round(420f * scale);
                bool drewGroup = false;

                if (overlays.ShowToolSettings)
                {
                    ImGui.SameLine(0f, 4f);
                    string resPill = $"{state.CanvasWidth}×{state.CanvasHeight} {EditorIcons.ChevronDown}";
                    if (EditorUi.OverlayToggleChip(
                        "OvUiRes",
                        EditorIcons.Monitor,
                        resPill,
                        ImGui.IsPopupOpen("##OvUiResPopup"),
                        "Select preview canvas resolution preset or custom dimensions"))
                    {
                        ImGui.OpenPopup("##OvUiResPopup");
                    }

                    DrawUiResolutionPopup(ref state, ref result);
                    drewGroup = true;
                }

                if (overlays.ShowGridSnap || overlays.ShowViewOptions)
                {
                    if (drewGroup)
                    {
                        ImGui.SameLine(0f, 4f);
                        DrawOverlayDivider();
                    }

                    ImGui.SameLine(0f, 4f);
                    if (EditorUi.OverlayToggleChip(
                        "OvUiInter",
                        EditorIcons.MousePointerClick,
                        compact ? "Live" : "Interactive",
                        state.InteractivePreview,
                        "Toggle interactive widget preview inside the canvas"))
                    {
                        state.InteractivePreview = !state.InteractivePreview;
                        result.InteractivePreviewChanged = true;
                    }

                    ImGui.SameLine(0f, 3f);
                    if (DrawDisplayToggleChip(
                        "OvUiGuides",
                        EditorIcons.Frame,
                        compact ? string.Empty : "Guides",
                        state.ShowOverlays,
                        "Toggle selection bounds, clip rect, and anchor pin guides"))
                    {
                        state.ShowOverlays = !state.ShowOverlays;
                        result.ShowOverlaysChanged = true;
                    }

                    if (overlays.ShowViewOptions)
                    {
                        ImGui.SameLine(0f, 3f);
                        string zoomText = MathF.Abs(state.ZoomPercent - 100f) > 0.5f
                            ? $"{state.ZoomPercent:F0}%"
                            : "Fit";
                        if (EditorUi.OverlayToggleChip(
                            "OvUiFit",
                            EditorIcons.Maximize2,
                            zoomText,
                            false,
                            "Fit canvas to viewport (right-click for 100% reset)"))
                        {
                            result.FitZoomClicked = true;
                        }

                        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                        {
                            result.ResetZoomClicked = true;
                        }
                    }
                }
            }

            ImGui.PopStyleVar();
            RecordCurrentChildOverlay(out _);
        }

        EditorUi.EndViewportOverlay();
    }

    private static void DrawUiResolutionPopup(ref UiOverlayState state, ref UiOverlayResult result)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorTheme.BgPopup);
        bool open = ImGui.BeginPopup("##OvUiResPopup");
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        if (!open)
        {
            return;
        }

        s_isOverlayHovered = true;
        s_isAnyOverlayActive = true;

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.Monitor + "  Canvas Resolution");
        EditorUi.PopFont(bold);
        ImGui.Separator();

        for (int i = 0; i < 4; i++)
        {
            bool selected = state.ResolutionPresetIndex == i;
            if (ImGui.MenuItem(s_uiPresetLabels[i], string.Empty, selected))
            {
                state.ResolutionPresetIndex = i;
                state.CanvasWidth = s_uiPresetWidths[i];
                state.CanvasHeight = s_uiPresetHeights[i];
                result.ResolutionChanged = true;
            }
        }

        ImGui.Separator();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        ImGui.TextUnformatted("Custom Size");
        ImGui.PopStyleColor();

        int cw = state.CanvasWidth;
        int ch = state.CanvasHeight;
        ImGui.SetNextItemWidth(74f);
        if (EditorUi.NumericDragInt("##OvUiCW", ref cw, out _, 2f, 320, 4096))
        {
            state.CanvasWidth = Math.Clamp(cw, 320, 4096);
            state.ResolutionPresetIndex = 4;
            result.ResolutionChanged = true;
        }

        ImGui.SameLine(0f, 5f);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("×");
        ImGui.SameLine(0f, 5f);
        ImGui.SetNextItemWidth(74f);
        if (EditorUi.NumericDragInt("##OvUiCH", ref ch, out _, 2f, 240, 2160))
        {
            state.CanvasHeight = Math.Clamp(ch, 240, 2160);
            state.ResolutionPresetIndex = 4;
            result.ResolutionChanged = true;
        }

        ImGui.EndPopup();
    }

    private static Vector2 DrawVfxToolsRail(
        Vector2 pos,
        Vector2 vpMin,
        Vector2 vpMax,
        float opacity,
        ref bool collapsed,
        ref VfxOverlayState state,
        ref VfxOverlayResult result)
    {
        Vector2 clamped = ClampOverlayOrigin(pos, vpMin, vpMax, 38f, collapsed ? 36f : 244f);
        Vector2 actualSize = new(36f, collapsed ? 34f : 238f);

        if (EditorUi.BeginViewportOverlay("##OvVfxToolsRail", clamped, opacity, border: true))
        {
            if (collapsed)
            {
                if (EditorUi.OverlayIconButton("OvVfxRailExpand", state.IsPlaying ? EditorIcons.Sparkles : EditorIcons.Pause, "Expand VFX Tools Rail", active: true, size: 24f))
                {
                    collapsed = false;
                }
            }
            else
            {
                if (DrawCollapseGripButton("OvVfxRailGrip", horizontal: true, tooltip: "Collapse Tools Rail"))
                {
                    collapsed = true;
                }

                ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(2f, 3f));

                if (EditorUi.OverlayIconButton("OvVfxOrbit", EditorIcons.Orbit, "Orbit Camera (RMB / Alt+LMB) — Click to Reset Camera (F)", active: true, size: 24f))
                {
                    result.ResetCameraClicked = true;
                }

                DrawHorizontalHairline(MathF.Round(24f * EditorTheme.ActiveScale));

                if (EditorUi.OverlayIconButton(
                    "OvVfxPlay",
                    state.IsPlaying ? EditorIcons.Pause : EditorIcons.Play,
                    state.IsPlaying ? "Pause Particle Simulation" : "Play Particle Simulation",
                    !state.IsPlaying,
                    size: 24f))
                {
                    state.IsPlaying = !state.IsPlaying;
                    result.PlayPauseToggled = true;
                }

                int burstAmt = state.BurstCount > 0 ? state.BurstCount : 24;
                if (EditorUi.OverlayIconButton("OvVfxBurst", EditorIcons.Flame, $"Emit Immediate Burst (+{burstAmt} Particles)", active: false, size: 24f))
                {
                    result.BurstClicked = true;
                }

                if (EditorUi.OverlayIconButton("OvVfxReset", EditorIcons.Restart, "Reset / Respawn Emitter", active: false, size: 24f))
                {
                    result.ResetSimClicked = true;
                }

                DrawHorizontalHairline(MathF.Round(24f * EditorTheme.ActiveScale));

                if (EditorUi.OverlayIconButton(
                    "OvVfxRailAutoReplay",
                    EditorIcons.Refresh,
                    state.AutoReplay ? "Auto-Replay One-Shot VFX: ON" : "Auto-Replay One-Shot VFX: OFF",
                    state.AutoReplay,
                    size: 24f))
                {
                    state.AutoReplay = !state.AutoReplay;
                    result.AutoReplayChanged = true;
                }

                if (EditorUi.OverlayIconButton(
                    "OvVfxRailTimeline",
                    EditorIcons.Sliders,
                    state.ShowTimeline ? "Hide Deterministic Timeline Scrubber" : "Show Deterministic Timeline Scrubber",
                    state.ShowTimeline,
                    size: 24f))
                {
                    state.ShowTimeline = !state.ShowTimeline;
                    result.ShowTimelineChanged = true;
                }

                if (EditorUi.OverlayIconButton(
                    "OvVfxRailSceneCtx",
                    EditorIcons.Map,
                    state.SceneContextEnabled ? "Scene Context Active (Click for Studio Stage)" : "Preview in Project Level Scene Context (.blevel.json)",
                    state.SceneContextEnabled,
                    size: 24f))
                {
                    state.SceneContextEnabled = !state.SceneContextEnabled;
                    result.SceneContextChanged = true;
                }

                ImGui.PopStyleVar();
            }

            RecordCurrentChildOverlay(out actualSize);
        }

        EditorUi.EndViewportOverlay();
        return actualSize;
    }

    private static void DrawVfxTopStrip(
        Vector2 startPos,
        float maxStripWidth,
        Vector2 vpMin,
        Vector2 vpMax,
        ref EditorOverlayConfig overlays,
        ref bool collapsed,
        ref VfxOverlayState state,
        ref VfxOverlayResult result)
    {
        float scale = EditorTheme.ActiveScale;
        Vector2 clamped = ClampOverlayOrigin(startPos, vpMin, vpMax, MathF.Min(maxStripWidth, 100f), 34f);

        if (EditorUi.BeginViewportOverlay("##OvVfxTopStrip", clamped, overlays.Opacity, border: true))
        {
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 2f));
            if (collapsed)
            {
                if (EditorUi.OverlayToggleChip("OvVfxTopExpand", EditorIcons.SlidersHorizontal, "Stage", active: false, tooltip: "Expand VFX Stage & Playback Overlay Strip"))
                {
                    collapsed = false;
                }
            }
            else
            {
                if (DrawCollapseGripButton("OvVfxTopGrip", horizontal: false, tooltip: "Collapse Top Overlay Strip"))
                {
                    collapsed = true;
                }

                bool compact = maxStripWidth < MathF.Round(660f * scale);
                bool veryCompact = maxStripWidth < MathF.Round(460f * scale);
                bool drewGroup = false;

                // Group 1: Playback Speed, Auto-Replay, Motion Path & Timeline
                if (overlays.ShowToolSettings)
                {
                    ImGui.SameLine(0f, 4f);
                    float effScale = (float.IsFinite(state.TimeScale) && state.TimeScale > 0f) ? state.TimeScale : 1.0f;
                    string tsLabel = $"{effScale:0.##}x {EditorIcons.ChevronDown}";
                    if (EditorUi.OverlayToggleChip(
                        "OvVfxTimeScale",
                        EditorIcons.Gauge,
                        tsLabel,
                        ImGui.IsPopupOpen("##OvVfxTimeScalePopup") || MathF.Abs(effScale - 1.0f) > 0.01f,
                        "Simulation time scale (0.05x..2.0x) & auto-replay interval"))
                    {
                        ImGui.OpenPopup("##OvVfxTimeScalePopup");
                    }

                    DrawVfxTimeScalePopup(ref state, ref result);

                    ImGui.SameLine(0f, 3f);
                    if (DrawDisplayToggleChip(
                        "OvVfxAutoReplay",
                        EditorIcons.Refresh,
                        compact ? string.Empty : "Auto",
                        state.AutoReplay,
                        "Auto-replay finished one-shot VFX emitters"))
                    {
                        state.AutoReplay = !state.AutoReplay;
                        result.AutoReplayChanged = true;
                    }

                    ImGui.SameLine(0f, 3f);
                    int mpIdx = Math.Clamp((int)state.MotionPath, 0, s_vfxMotionPathShortLabels.Length - 1);
                    string mpLabel = veryCompact
                        ? EditorIcons.ChevronDown
                        : $"{s_vfxMotionPathShortLabels[mpIdx]} {EditorIcons.ChevronDown}";
                    if (EditorUi.OverlayToggleChip(
                        "OvVfxMotion",
                        EditorIcons.Activity,
                        mpLabel,
                        ImGui.IsPopupOpen("##OvVfxMotionPopup") || state.MotionPath != VfxMotionPathMode.Stationary,
                        $"Emitter motion path: {GetVfxMotionPathLabel(state.MotionPath)} (tests RateOverDistance & trails)"))
                    {
                        ImGui.OpenPopup("##OvVfxMotionPopup");
                    }

                    DrawVfxMotionPathPopup(ref state, ref result);

                    ImGui.SameLine(0f, 3f);
                    if (DrawDisplayToggleChip(
                        "OvVfxTimeline",
                        EditorIcons.Sliders,
                        compact ? string.Empty : "Timeline",
                        state.ShowTimeline,
                        "Toggle docked deterministic timeline scrubber & burst markers"))
                    {
                        state.ShowTimeline = !state.ShowTimeline;
                        result.ShowTimelineChanged = true;
                    }

                    drewGroup = true;
                }

                // Group 2: Grid & Emitter Shape
                if (overlays.ShowGridSnap)
                {
                    if (drewGroup)
                    {
                        ImGui.SameLine(0f, 4f);
                        DrawOverlayDivider();
                    }

                    ImGui.SameLine(0f, 4f);
                    if (DrawDisplayToggleChip("OvVfxGrid", EditorIcons.Grid, compact ? string.Empty : "Grid", state.ShowGrid, "Toggle ground reference grid"))
                    {
                        state.ShowGrid = !state.ShowGrid;
                        result.GridChanged = true;
                    }

                    ImGui.SameLine(0f, 3f);
                    if (DrawDisplayToggleChip("OvVfxShape", EditorIcons.Shapes, compact ? string.Empty : "Shape", state.ShowEmitterShape, "Toggle emitter shape & motion path wireframe"))
                    {
                        state.ShowEmitterShape = !state.ShowEmitterShape;
                        result.EmitterShapeChanged = true;
                    }

                    drewGroup = true;
                }

                // Group 3: Stage Context (Scene vs Studio Floor/Props) & Backdrop
                if (overlays.ShowViewOptions)
                {
                    if (drewGroup)
                    {
                        ImGui.SameLine(0f, 4f);
                        DrawOverlayDivider();
                    }

                    ImGui.SameLine(0f, 4f);
                    if (EditorUi.OverlayToggleChip(
                        "OvVfxSceneCtx",
                        EditorIcons.Map,
                        veryCompact ? string.Empty : "Scene",
                        state.SceneContextEnabled,
                        state.SceneContextEnabled
                            ? "Project .blevel.json scene context active — click to return to Studio Stage"
                            : "Preview VFX inside project startup .blevel.json scene context"))
                    {
                        state.SceneContextEnabled = !state.SceneContextEnabled;
                        result.SceneContextChanged = true;
                    }

                    if (!state.SceneContextEnabled)
                    {
                        ImGui.SameLine(0f, 3f);
                        if (DrawDisplayToggleChip("OvVfxFloor", EditorIcons.Layers, compact ? string.Empty : "Floor", state.ShowFloor, "Toggle reference floor mesh"))
                        {
                            state.ShowFloor = !state.ShowFloor;
                            result.FloorChanged = true;
                        }

                        ImGui.SameLine(0f, 3f);
                        if (DrawDisplayToggleChip("OvVfxProps", EditorIcons.Cuboid, compact ? string.Empty : "Props", state.ShowProps, "Toggle PBR reference lighting props"))
                        {
                            state.ShowProps = !state.ShowProps;
                            result.PropsChanged = true;
                        }
                    }

                    ImGui.SameLine(0f, 3f);
                    string bgLabel = compact ? EditorIcons.ChevronDown : $"Bg {EditorIcons.ChevronDown}";
                    if (EditorUi.OverlayToggleChip(
                        "OvVfxBg",
                        EditorIcons.Palette,
                        bgLabel,
                        ImGui.IsPopupOpen("##OvVfxBackdropPopup"),
                        $"Preview backdrop: {GetVfxBackdropLabel(state.Backdrop)}"))
                    {
                        ImGui.OpenPopup("##OvVfxBackdropPopup");
                    }

                    DrawVfxBackdropPopup(ref state, ref result);
                }
            }

            ImGui.PopStyleVar();
            RecordCurrentChildOverlay(out _);
        }

        EditorUi.EndViewportOverlay();
    }

    private static void DrawVfxTimeScalePopup(ref VfxOverlayState state, ref VfxOverlayResult result)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorTheme.BgPopup);
        bool open = ImGui.BeginPopup("##OvVfxTimeScalePopup");
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        if (!open)
        {
            return;
        }

        s_isOverlayHovered = true;
        s_isAnyOverlayActive = true;

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.Gauge + "  Simulation Time Scale");
        EditorUi.PopFont(bold);
        ImGui.Separator();

        float current = (float.IsFinite(state.TimeScale) && state.TimeScale > 0f) ? state.TimeScale : 1.0f;
        for (int i = 0; i < s_vfxTimeScalePresets.Length; i++)
        {
            float preset = s_vfxTimeScalePresets[i];
            bool active = MathF.Abs(current - preset) < 0.015f;
            if (EditorUi.SegmentedButton(
                $"VfxTs_{i}",
                $"{preset:0.##}x",
                active,
                first: i == 0,
                last: i == s_vfxTimeScalePresets.Length - 1,
                minWidth: 44f,
                height: 22f))
            {
                state.TimeScale = preset;
                current = preset;
                result.TimeScaleChanged = true;
            }
        }

        ImGui.Dummy(new Vector2(0f, 3f));
        ImGui.SetNextItemWidth(182f);
        if (EditorUi.NumericDragFloat("##VfxTsDrag", ref current, out _, 0.01f, 0.05f, 2.0f, "Scale: %.2fx"))
        {
            state.TimeScale = Math.Clamp(current, 0.05f, 2.0f);
            result.TimeScaleChanged = true;
        }

        ImGui.Separator();
        bool autoRep = state.AutoReplay;
        if (ImGui.Checkbox("Auto-Replay One-Shots", ref autoRep))
        {
            state.AutoReplay = autoRep;
            result.AutoReplayChanged = true;
        }

        float repInterval = (float.IsFinite(state.AutoReplayInterval) && state.AutoReplayInterval > 0f) ? state.AutoReplayInterval : 2.0f;
        ImGui.SetNextItemWidth(182f);
        if (EditorUi.NumericDragFloat("##VfxRepInt", ref repInterval, out _, 0.05f, 0.1f, 30.0f, "Delay: %.2fs"))
        {
            state.AutoReplayInterval = Math.Clamp(repInterval, 0.1f, 30.0f);
            result.AutoReplayIntervalChanged = true;
        }

        ImGui.EndPopup();
    }

    private static void DrawVfxMotionPathPopup(ref VfxOverlayState state, ref VfxOverlayResult result)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorTheme.BgPopup);
        bool open = ImGui.BeginPopup("##OvVfxMotionPopup");
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        if (!open)
        {
            return;
        }

        s_isOverlayHovered = true;
        s_isAnyOverlayActive = true;

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.Activity + "  Emitter Motion Path");
        EditorUi.PopFont(bold);
        ImGui.Separator();

        for (int i = 0; i < s_vfxMotionPathLabels.Length; i++)
        {
            VfxMotionPathMode mode = (VfxMotionPathMode)i;
            bool selected = state.MotionPath == mode;
            if (ImGui.MenuItem(s_vfxMotionPathLabels[i], string.Empty, selected))
            {
                state.MotionPath = mode;
                result.MotionPathChanged = true;
            }
        }

        if (state.MotionPath != VfxMotionPathMode.Stationary)
        {
            ImGui.Separator();
            float speed = (float.IsFinite(state.MotionSpeed) && state.MotionSpeed > 0f) ? state.MotionSpeed : 1.5f;
            float radius = (float.IsFinite(state.MotionRadius) && state.MotionRadius > 0f) ? state.MotionRadius : 2.0f;

            ImGui.SetNextItemWidth(168f);
            if (EditorUi.NumericDragFloat("##VfxMotSpeed", ref speed, out _, 0.05f, 0.1f, 12.0f, "Speed: %.2f"))
            {
                state.MotionSpeed = Math.Clamp(speed, 0.1f, 12.0f);
                result.MotionParamsChanged = true;
            }

            ImGui.SetNextItemWidth(168f);
            if (EditorUi.NumericDragFloat("##VfxMotRad", ref radius, out _, 0.05f, 0.25f, 10.0f, "Radius: %.2fm"))
            {
                state.MotionRadius = Math.Clamp(radius, 0.25f, 10.0f);
                result.MotionParamsChanged = true;
            }
        }

        ImGui.EndPopup();
    }

    private static void DrawVfxBackdropPopup(ref VfxOverlayState state, ref VfxOverlayResult result)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorTheme.BgPopup);
        bool open = ImGui.BeginPopup("##OvVfxBackdropPopup");
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        if (!open)
        {
            return;
        }

        s_isOverlayHovered = true;
        s_isAnyOverlayActive = true;

        bool bold = EditorUi.PushSemiBold();
        ImGui.TextUnformatted(EditorIcons.Palette + "  Preview Backdrop");
        EditorUi.PopFont(bold);
        ImGui.Separator();

        for (int i = 0; i < s_vfxBackdropLabels.Length; i++)
        {
            VfxBackdropPreset preset = (VfxBackdropPreset)i;
            bool selected = state.Backdrop == preset;
            if (ImGui.MenuItem(s_vfxBackdropLabels[i], string.Empty, selected))
            {
                state.Backdrop = preset;
                result.BackdropChanged = true;
            }
        }

        ImGui.Separator();
        if (ImGui.MenuItem(EditorIcons.RotateCcw + "  Reset Orbit Camera", "F"))
        {
            result.ResetCameraClicked = true;
        }

        ImGui.EndPopup();
    }

    private static CameraOrientationSnap DrawOrientationGizmo(
        Vector2 vpMin,
        Vector2 vpMax,
        float inset,
        float opacity,
        in Mat4 viewMatrix,
        bool allow2DToggle,
        bool is2DMode,
        out Vector2 gizmoMin)
    {
        float scale = EditorTheme.ActiveScale;
        float gizmoW = MathF.Round(74f * scale);
        float sphereH = MathF.Round(66f * scale);
        float pillH = MathF.Round(20f * scale);
        float totalH = sphereH + pillH + 6f;

        gizmoMin = new Vector2(
            MathF.Max(vpMin.X + inset, vpMax.X - gizmoW - inset),
            vpMin.Y + inset);

        CameraOrientationSnap clickedSnap = CameraOrientationSnap.None;

        // Lightweight translucent borderless Unity 7 orientation widget
        ImGui.SetCursorScreenPos(gizmoMin);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);

        ImGuiWindowFlags winFlags = ImGuiWindowFlags.NoScrollbar |
                                    ImGuiWindowFlags.NoScrollWithMouse |
                                    ImGuiWindowFlags.NoSavedSettings;

        if (ImGui.BeginChild("##OvOrientGizmo", new Vector2(gizmoW, totalH), ImGuiChildFlags.None, winFlags))
        {
            Vector2 childPos = ImGui.GetWindowPos();
            Vector2 center = new(childPos.X + gizmoW * 0.5f, childPos.Y + sphereH * 0.5f);
            float radius = MathF.Round(22f * scale);
            float discRadius = MathF.Round(31f * scale);

            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            Vector4 discBg = new(EditorTheme.BgOverlay.X, EditorTheme.BgOverlay.Y, EditorTheme.BgOverlay.Z, Math.Clamp(opacity * 0.72f, 0.25f, 0.88f));
            Vector4 discBorder = EditorTheme.IsLightTheme
                ? new Vector4(EditorTheme.BorderSubtle.X, EditorTheme.BorderSubtle.Y, EditorTheme.BorderSubtle.Z, 0.78f)
                : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.44f);

            draw.AddCircleFilled(center, discRadius, EditorTheme.ColorU32(discBg), 28);
            draw.AddCircle(center, discRadius, EditorTheme.ColorU32(discBorder), 28, 1.0f);

            // Interactive hit zone covering the axis sphere
            ImGui.SetCursorScreenPos(childPos);
            bool sphereClicked = ImGui.InvisibleButton("##OrientSphere", new Vector2(gizmoW, sphereH));
            bool sphereHovered = ImGui.IsItemHovered();
            Vector2 mouse = ImGui.GetMousePos();

            Span<OrientationAxisItem> items = stackalloc OrientationAxisItem[6];
            Vec3 vx = Mat4.TransformVector(in viewMatrix, Vec3.UnitX);
            Vec3 vy = Mat4.TransformVector(in viewMatrix, Vec3.UnitY);
            Vec3 vz = Mat4.TransformVector(in viewMatrix, Vec3.UnitZ);

            items[0] = new OrientationAxisItem { Snap = CameraOrientationSnap.PosX, AxisIndex = 0, ViewDir = vx, Color = EditorTheme.AxisX, IsPositive = true };
            items[1] = new OrientationAxisItem { Snap = CameraOrientationSnap.NegX, AxisIndex = 1, ViewDir = -vx, Color = EditorTheme.AxisX, IsPositive = false };
            items[2] = new OrientationAxisItem { Snap = CameraOrientationSnap.PosY, AxisIndex = 2, ViewDir = vy, Color = EditorTheme.AxisY, IsPositive = true };
            items[3] = new OrientationAxisItem { Snap = CameraOrientationSnap.NegY, AxisIndex = 3, ViewDir = -vy, Color = EditorTheme.AxisY, IsPositive = false };
            items[4] = new OrientationAxisItem { Snap = CameraOrientationSnap.PosZ, AxisIndex = 4, ViewDir = vz, Color = EditorTheme.AxisZ, IsPositive = true };
            items[5] = new OrientationAxisItem { Snap = CameraOrientationSnap.NegZ, AxisIndex = 5, ViewDir = -vz, Color = EditorTheme.AxisZ, IsPositive = false };

            // Depth-sort back-to-front (smaller ViewDir.Z is farther from camera in right-handed view space)
            for (int i = 1; i < 6; i++)
            {
                OrientationAxisItem key = items[i];
                int j = i - 1;
                while (j >= 0 && items[j].ViewDir.Z > key.ViewDir.Z)
                {
                    items[j + 1] = items[j];
                    j--;
                }

                items[j + 1] = key;
            }

            // Pick closest hovered axis endpoint (check front-most first)
            int hoveredAxisIdx = -1;
            bool centerHovered = false;
            if (sphereHovered)
            {
                for (int i = 5; i >= 0; i--)
                {
                    if (is2DMode && (items[i].Snap == CameraOrientationSnap.PosZ || items[i].Snap == CameraOrientationSnap.NegZ))
                    {
                        continue;
                    }

                    Vector2 tip = center + new Vector2(items[i].ViewDir.X * radius, -items[i].ViewDir.Y * radius);
                    float hitR = items[i].IsPositive ? 9.5f * scale : 7.5f * scale;
                    if (Vector2.DistanceSquared(mouse, tip) <= hitR * hitR)
                    {
                        hoveredAxisIdx = i;
                        break;
                    }
                }

                if (hoveredAxisIdx < 0 && Vector2.DistanceSquared(mouse, center) <= (7.5f * scale) * (7.5f * scale))
                {
                    centerHovered = true;
                }
            }

            // Draw axes back-to-front
            bool smallFont = EditorUi.PushFontSize(10.5f);
            for (int i = 0; i < 6; i++)
            {
                OrientationAxisItem item = items[i];
                if (is2DMode && (item.Snap == CameraOrientationSnap.PosZ || item.Snap == CameraOrientationSnap.NegZ))
                {
                    continue;
                }

                Vector2 tip = center + new Vector2(item.ViewDir.X * radius, -item.ViewDir.Y * radius);
                bool isHovered = hoveredAxisIdx == i;
                float depthAlpha = item.ViewDir.Z >= -0.05f ? 1.0f : 0.55f;

                if (item.IsPositive)
                {
                    uint lineCol = EditorTheme.ColorU32(item.Color, 0.90f * depthAlpha);
                    draw.AddLine(center, tip, lineCol, isHovered ? 2.6f : 2.0f);

                    float dotR = (isHovered ? 8.2f : 7.0f) * scale;
                    draw.AddCircleFilled(tip, dotR, EditorTheme.ColorU32(item.Color, isHovered ? 1.0f : 0.94f * depthAlpha), 16);
                    if (isHovered)
                    {
                        draw.AddCircle(tip, dotR + 1.0f, EditorTheme.ColorU32(EditorTheme.TextPrimary, 0.92f), 16, 1.3f);
                    }

                    string axisLabel = s_axisLabels[item.AxisIndex];
                    Vector2 lblSz = ImGui.CalcTextSize(axisLabel);
                    draw.AddText(
                        new Vector2(tip.X - lblSz.X * 0.5f, tip.Y - lblSz.Y * 0.5f),
                        EditorTheme.ColorU32(new Vector4(0.98f, 0.98f, 0.98f, 1.0f)),
                        axisLabel);
                }
                else
                {
                    float dotR = (isHovered ? 5.6f : 4.2f) * scale;
                    Vector4 negFill = isHovered
                        ? item.Color
                        : new Vector4(item.Color.X * 0.55f, item.Color.Y * 0.55f, item.Color.Z * 0.55f, 0.65f * depthAlpha);
                    draw.AddCircleFilled(tip, dotR, EditorTheme.ColorU32(negFill), 12);
                    draw.AddCircle(tip, dotR, EditorTheme.ColorU32(item.Color, isHovered ? 0.95f : 0.55f * depthAlpha), 12, 1.0f);
                }
            }

            EditorUi.PopFont(smallFont);

            // Center pivot hub
            float hubR = (centerHovered ? 5.2f : 4.2f) * scale;
            draw.AddCircleFilled(center, hubR, EditorTheme.ColorU32(centerHovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary, 0.90f), 12);
            draw.AddCircle(center, hubR, EditorTheme.ColorU32(EditorTheme.BorderSubtle, 0.90f), 12, 1.0f);

            if (hoveredAxisIdx >= 0)
            {
                EditorUi.Tooltip(s_axisTooltips[items[hoveredAxisIdx].AxisIndex]);
                if (sphereClicked)
                {
                    clickedSnap = items[hoveredAxisIdx].Snap;
                }
            }
            else if (centerHovered)
            {
                EditorUi.Tooltip("Reset Camera View");
                if (sphereClicked)
                {
                    clickedSnap = CameraOrientationSnap.Reset;
                }
            }
            else if (sphereHovered)
            {
                EditorUi.Tooltip("Click an axis (+X/+Y/+Z/-X/-Y/-Z) to orient camera");
            }

            // Bottom Persp / 2D pill button
            float pillW = MathF.Round(54f * scale);
            Vector2 pillMin = new(childPos.X + (gizmoW - pillW) * 0.5f, childPos.Y + sphereH + 2f);
            Vector2 pillMax = new(pillMin.X + pillW, pillMin.Y + pillH);
            ImGui.SetCursorScreenPos(pillMin);
            bool pillClicked = ImGui.InvisibleButton("##OrientProjPill", new Vector2(pillW, pillH));
            bool pillHovered = ImGui.IsItemHovered();

            string pillLabel = is2DMode ? "2D" : "Persp";
            Vector4 pillBg = is2DMode
                ? (pillHovered ? EditorTheme.AccentSoftHover : EditorTheme.SelectionBg)
                : (pillHovered ? EditorTheme.BgButtonHover : new Vector4(EditorTheme.BgOverlay.X, EditorTheme.BgOverlay.Y, EditorTheme.BgOverlay.Z, Math.Clamp(opacity, 0.45f, 0.95f)));
            Vector4 pillBorder = is2DMode
                ? EditorTheme.FocusBorder
                : (pillHovered ? EditorTheme.BorderLight : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.45f));
            Vector4 pillTextCol = is2DMode ? EditorTheme.TextOnAccent : EditorTheme.TextPrimary;

            float pillRound = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
            draw.AddRectFilled(pillMin, pillMax, EditorTheme.ColorU32(pillBg), pillRound);
            draw.AddRect(pillMin, pillMax, EditorTheme.ColorU32(pillBorder), pillRound, ImDrawFlags.None, 1f);

            bool smPill = EditorUi.PushFontSize(11.5f);
            Vector2 pTxtSz = ImGui.CalcTextSize(pillLabel);
            draw.AddText(
                new Vector2(pillMin.X + (pillW - pTxtSz.X) * 0.5f, pillMin.Y + (pillH - pTxtSz.Y) * 0.5f),
                EditorTheme.ColorU32(pillTextCol),
                pillLabel);
            EditorUi.PopFont(smPill);

            EditorUi.Tooltip(allow2DToggle
                ? (is2DMode ? "Switch to 3D Perspective view" : "Switch to 2D Orthographic view")
                : "Perspective orbit view (click to reset camera)");

            if (pillClicked)
            {
                clickedSnap = allow2DToggle ? CameraOrientationSnap.Toggle2D3D : CameraOrientationSnap.Reset;
            }

            RecordCurrentChildOverlay(out _);
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
        return clickedSnap;
    }

    private static float DrawOverlaysMenuTrigger(
        Vector2 vpMin,
        Vector2 vpMax,
        float inset,
        float opacity,
        bool overlaysVisible)
    {
        float scale = EditorTheme.ActiveScale;
        float btnH = MathF.Round(22f * scale);
        float btnW = MathF.Round(30f * scale);
        Vector2 pos = new(
            MathF.Max(vpMin.X + inset, vpMax.X - btnW - inset),
            MathF.Max(vpMin.Y + inset, vpMax.Y - btnH - inset));

        float leftEdgeX = pos.X;

        ImGui.SetCursorScreenPos(pos);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);

        ImGuiWindowFlags winFlags = ImGuiWindowFlags.NoScrollbar |
                                    ImGuiWindowFlags.NoScrollWithMouse |
                                    ImGuiWindowFlags.NoSavedSettings;

        if (ImGui.BeginChild("##OvMenuTrigger", new Vector2(btnW, btnH), ImGuiChildFlags.None, winFlags))
        {
            Vector2 min = ImGui.GetWindowPos();
            Vector2 max = min + new Vector2(btnW, btnH);
            bool clicked = ImGui.InvisibleButton("##OvTriggerBtn", new Vector2(btnW, btnH));
            bool hovered = ImGui.IsItemHovered();
            bool popupOpen = ImGui.IsPopupOpen(OverlaysPopupId);

            Vector4 bg = popupOpen
                ? EditorTheme.SelectionBg
                : (hovered
                    ? EditorTheme.BgButtonHover
                    : new Vector4(EditorTheme.BgOverlay.X, EditorTheme.BgOverlay.Y, EditorTheme.BgOverlay.Z, Math.Clamp(opacity, 0.35f, 0.92f)));
            Vector4 border = popupOpen
                ? EditorTheme.FocusBorder
                : (hovered ? EditorTheme.BorderLight : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.45f));
            Vector4 iconCol = popupOpen
                ? EditorTheme.TextOnAccent
                : (overlaysVisible ? EditorTheme.TextSecondary : EditorTheme.TextMuted);

            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
            draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);

            string icon = overlaysVisible ? EditorIcons.Layers : EditorIcons.EyeOff;
            Vector2 icSz = ImGui.CalcTextSize(icon);
            draw.AddText(
                new Vector2(min.X + (btnW - icSz.X) * 0.5f, min.Y + (btnH - icSz.Y) * 0.5f),
                EditorTheme.ColorU32(iconCol),
                icon);

            EditorUi.Tooltip("Viewport Overlays Menu (`)\nToggle overlays, presets & opacity");

            if (clicked)
            {
                OpenOverlaysMenu(new Vector2(max.X, min.Y - 4f));
            }

            RecordCurrentChildOverlay(out _);
            leftEdgeX = min.X;
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
        return leftEdgeX;
    }

    private static void DrawBottomLeftStatsChip(
        Vector2 vpMin,
        Vector2 vpMax,
        float inset,
        float maxWidth,
        float opacity,
        string statsText,
        Vector4 accentDot)
    {
        bool small = EditorUi.PushFontSize(12.0f);
        Vector2 textSz = ImGui.CalcTextSize(statsText);
        EditorUi.PopFont(small);

        float chipH = MathF.Round(22f * EditorTheme.ActiveScale);
        float padX = 8f;
        float dotSpace = accentDot.W > 0.01f ? 11f : 0f;
        float desiredW = textSz.X + padX * 2f + dotSpace;
        float chipW = MathF.Min(MathF.Max(60f, maxWidth), desiredW);

        Vector2 pos = new(
            vpMin.X + inset,
            MathF.Max(vpMin.Y + inset, vpMax.Y - chipH - inset));

        ImGui.SetCursorScreenPos(pos);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);

        ImGuiWindowFlags winFlags = ImGuiWindowFlags.NoScrollbar |
                                    ImGuiWindowFlags.NoScrollWithMouse |
                                    ImGuiWindowFlags.NoSavedSettings;

        if (ImGui.BeginChild("##OvStatsChip", new Vector2(chipW, chipH), ImGuiChildFlags.None, winFlags))
        {
            Vector2 min = ImGui.GetWindowPos();
            Vector2 max = min + new Vector2(chipW, chipH);
            ImDrawListPtr draw = ImGui.GetWindowDrawList();

            float clampedAlpha = Math.Clamp(opacity, 0.35f, 0.96f);
            Vector4 bg = new(EditorTheme.BgOverlay.X, EditorTheme.BgOverlay.Y, EditorTheme.BgOverlay.Z, clampedAlpha);
            Vector4 border = EditorTheme.IsLightTheme
                ? new Vector4(EditorTheme.BorderSubtle.X, EditorTheme.BorderSubtle.Y, EditorTheme.BorderSubtle.Z, 0.85f)
                : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.45f);

            float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
            draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);

            float textX = min.X + padX;
            if (accentDot.W > 0.01f)
            {
                draw.AddCircleFilled(
                    new Vector2(min.X + padX + 3.0f, min.Y + chipH * 0.5f),
                    3.0f,
                    EditorTheme.ColorU32(accentDot),
                    12);
                textX += dotSpace;
            }

            bool sm = EditorUi.PushFontSize(12.0f);
            draw.PushClipRect(new Vector2(textX, min.Y), new Vector2(max.X - padX, max.Y), true);
            draw.AddText(
                new Vector2(textX, min.Y + (chipH - textSz.Y) * 0.5f),
                EditorTheme.ColorU32(EditorTheme.TextSecondary),
                statsText);
            draw.PopClipRect();
            EditorUi.PopFont(sm);

            ImGui.InvisibleButton("##OvStatsHit", new Vector2(chipW, chipH));
            if (desiredW > chipW)
            {
                EditorUi.Tooltip(statsText);
            }

            RecordCurrentChildOverlay(out _);
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
    }

    private static bool DrawDisplayToggleChip(string id, string icon, string label, bool active, string tooltip)
    {
        bool hasLabel = !string.IsNullOrEmpty(label);
        string display = hasLabel
            ? (string.IsNullOrEmpty(icon) ? label : $"{icon} {label}")
            : icon;
        Vector2 textSz = ImGui.CalcTextSize(display);
        float height = MathF.Round(22f * EditorTheme.ActiveScale);
        float padX = hasLabel ? 7f : 6f;
        float w = MathF.Max(height, textSz.X + padX * 2f);

        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + w, min.Y + height);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##ov_dchip", new Vector2(w, height));
        bool hovered = ImGui.IsItemHovered();
        bool held = ImGui.IsItemActive();
        ImGui.PopID();
        EditorUi.Tooltip(tooltip);

        float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
        Vector4 bg;
        Vector4 border;
        Vector4 textCol;
        if (active)
        {
            bg = held
                ? EditorTheme.BgButtonActive
                : (hovered
                    ? EditorTheme.BgButtonHover
                    : new Vector4(EditorTheme.BgButton.X, EditorTheme.BgButton.Y, EditorTheme.BgButton.Z, 0.88f));
            border = hovered ? EditorTheme.FocusBorder : EditorTheme.BorderLight;
            textCol = EditorTheme.TextPrimary;
        }
        else if (held)
        {
            bg = EditorTheme.BgButtonActive;
            border = EditorTheme.BorderLight;
            textCol = EditorTheme.TextPrimary;
        }
        else if (hovered)
        {
            bg = new Vector4(EditorTheme.BgButtonHover.X, EditorTheme.BgButtonHover.Y, EditorTheme.BgButtonHover.Z, 0.75f);
            border = EditorTheme.BorderLight;
            textCol = EditorTheme.TextPrimary;
        }
        else
        {
            bg = new Vector4(EditorTheme.BgSubPanel.X, EditorTheme.BgSubPanel.Y, EditorTheme.BgSubPanel.Z, 0.45f);
            border = EditorTheme.BorderSubtle;
            textCol = EditorTheme.TextMuted;
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);

        if (active)
        {
            // Subtle Unity 7 2px bottom accent indicator bar (restrained vs. full saturated blue pills)
            draw.AddRectFilled(
                new Vector2(min.X + 4f, max.Y - 2.5f),
                new Vector2(max.X - 4f, max.Y - 0.5f),
                EditorTheme.ColorU32(EditorTheme.AccentPrimary),
                1.0f);
        }

        draw.AddText(
            new Vector2(min.X + (w - textSz.X) * 0.5f, min.Y + (height - textSz.Y) * 0.5f - (active ? 0.5f : 0f)),
            EditorTheme.ColorU32(textCol),
            display);

        return clicked;
    }

    private static bool DrawCollapseGripButton(string id, bool horizontal, string tooltip)
    {
        float scale = EditorTheme.ActiveScale;
        Vector2 size = horizontal
            ? new Vector2(MathF.Round(24f * scale), MathF.Round(12f * scale))
            : new Vector2(MathF.Round(12f * scale), MathF.Round(22f * scale));

        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = min + size;

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##grip", size);
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();
        EditorUi.Tooltip(tooltip);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        if (hovered)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.70f), 3f);
        }

        uint dotCol = EditorTheme.ColorU32(hovered ? EditorTheme.TextPrimary : EditorTheme.TextMuted, hovered ? 0.95f : 0.72f);
        Vector2 mid = (min + max) * 0.5f;
        if (horizontal)
        {
            draw.AddCircleFilled(new Vector2(mid.X - 4f, mid.Y), 1.3f, dotCol, 6);
            draw.AddCircleFilled(new Vector2(mid.X, mid.Y), 1.3f, dotCol, 6);
            draw.AddCircleFilled(new Vector2(mid.X + 4f, mid.Y), 1.3f, dotCol, 6);
        }
        else
        {
            draw.AddCircleFilled(new Vector2(mid.X, mid.Y - 4f), 1.3f, dotCol, 6);
            draw.AddCircleFilled(new Vector2(mid.X, mid.Y), 1.3f, dotCol, 6);
            draw.AddCircleFilled(new Vector2(mid.X, mid.Y + 4f), 1.3f, dotCol, 6);
        }

        return clicked;
    }

    private static void DrawOverlayDivider()
    {
        float h = MathF.Round(16f * EditorTheme.ActiveScale);
        float rowH = MathF.Round(22f * EditorTheme.ActiveScale);
        Vector2 pos = ImGui.GetCursorScreenPos();
        float y0 = pos.Y + (rowH - h) * 0.5f;
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(pos.X + 1f, y0),
            new Vector2(pos.X + 1f, y0 + h),
            EditorTheme.ColorU32(EditorTheme.BorderLight, 0.45f),
            1.0f);
        ImGui.Dummy(new Vector2(3f, rowH));
    }

    private static void DrawHorizontalHairline(float width)
    {
        Vector2 pos = ImGui.GetCursorScreenPos();
        float y = pos.Y + 2f;
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(pos.X + 2f, y),
            new Vector2(pos.X + width - 2f, y),
            EditorTheme.ColorU32(EditorTheme.BorderLight, 0.45f),
            1.0f);
        ImGui.Dummy(new Vector2(width, 5f));
    }

    private static void BeginViewportOverlayPass(Vector2 vpMin, Vector2 vpSize)
    {
        for (int i = 0; i < s_currentRectCount; i++)
        {
            s_previousRects[i] = s_currentRects[i];
        }

        s_previousRectCount = s_currentRectCount;
        s_currentRectCount = 0;
        s_isOverlayHovered = false;
        s_isAnyOverlayActive = false;

        _ = vpMin;
        _ = vpSize;
    }

    public static bool IsOverlaysMenuHandledThisFrame => s_popupHandledFrame == ImGui.GetFrameCount();

    private static void CheckBacktickHotkey(Vector2 vpMin, Vector2 vpMax)
    {
        _ = vpMin;
        _ = vpMax;

        ImGuiIOPtr io = ImGui.GetIO();
        if (io.WantTextInput || io.KeyCtrl || io.KeyAlt || io.KeySuper)
        {
            return;
        }

        if (ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
        {
            return;
        }

        bool viewportHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows);
        bool viewportFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.ChildWindows);
        if ((viewportHovered || viewportFocused) && ImGui.IsKeyPressed(ImGuiKey.GraveAccent))
        {
            OpenOverlaysMenu();
        }
    }

    private static void TrackActivePopups()
    {
        if (ImGui.IsPopupOpen(OverlaysPopupId))
        {
            s_isOverlayHovered = true;
            s_isAnyOverlayActive = true;
        }
    }

    private static void RecordCurrentChildOverlay(out Vector2 size)
    {
        Vector2 min = ImGui.GetWindowPos();
        size = ImGui.GetWindowSize();
        Vector2 max = min + size;

        if (s_currentRectCount < MaxOverlayRects)
        {
            s_currentRects[s_currentRectCount++] = new OverlayScreenRect(min, max);
        }

        Vector2 mouse = ImGui.GetMousePos();
        bool inside = mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y;
        bool hovered = inside || ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.ChildWindows);
        bool active = ImGui.IsAnyItemActive() || (hovered && ImGui.IsMouseDown(ImGuiMouseButton.Left));

        if (hovered)
        {
            s_isOverlayHovered = true;
        }

        if (active)
        {
            s_isAnyOverlayActive = true;
        }
    }

    private static Vector2 ClampOverlayOrigin(Vector2 desired, Vector2 vpMin, Vector2 vpMax, float estWidth, float estHeight)
    {
        float maxX = MathF.Max(vpMin.X + 2f, vpMax.X - estWidth - 2f);
        float maxY = MathF.Max(vpMin.Y + 2f, vpMax.Y - estHeight - 2f);
        return new Vector2(
            Math.Clamp(desired.X, vpMin.X + 2f, maxX),
            Math.Clamp(desired.Y, vpMin.Y + 2f, maxY));
    }
}
