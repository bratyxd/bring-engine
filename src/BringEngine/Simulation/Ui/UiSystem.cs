using System;
using System.Runtime.CompilerServices;
using System.Text;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Localization;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.World;

namespace BringEngine.Simulation.Ui;

/// <summary>
/// Zero-OOP, Zero-GC data-oriented UI layout, hit-testing, scroll clipping, spatial keyboard/gamepad focus navigation,
/// widget interaction, and pooled RenderComponentTables sync engine.
/// Works 100% headlessly for unit tests and integrates directly with Bring Engine's orthographic UI camera and GPU scissor clipping.
/// </summary>
public static unsafe class UiSystem
{
    private const float ScrollWheelPixelsPerNotch = 42f;
    private const float GamepadStickScrollSpeed = 280f;
    private const float FocusNavDeadzone = 0.45f;

    /// <summary>
    /// Binds an optional <see cref="LocalizationTable"/> pointer to <paramref name="ui"/> so non-editable UI strings
    /// (<see cref="Label"/>, <see cref="Button"/>, <see cref="Toggle"/>, and declarative <c>.ui.json</c> widgets)
    /// prefixed with <c>"@loc:"</c> resolve automatically via <see cref="LocalizationSystem.ResolveTextUtf8"/> with 0 GC.
    /// Persists across <see cref="BeginFrame"/> calls until replaced or cleared via <see cref="ClearLocalization"/>.
    /// Call <see cref="ClearLocalization"/> before disposing or relocating the target <see cref="LocalizationTable"/>;
    /// if the bound table is disposed (<see cref="LocalizationTable.IsValid"/> is <c>false</c>), strings pass through literally.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetLocalization(ref UiContext ui, LocalizationTable* loc)
    {
        ui.ActiveLocalization = loc;
    }

    /// <summary>
    /// Unbinds any active <see cref="LocalizationTable"/> from <paramref name="ui"/>, restoring literal pass-through.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ClearLocalization(ref UiContext ui)
    {
        ui.ActiveLocalization = null;
    }

    /// <summary>
    /// Computes the scaled virtual UI canvas dimensions (<paramref name="virtualWidth"/> × <paramref name="virtualHeight"/>)
    /// for a target window size using the specified <see cref="UiScaleMode"/> (0 GC, deterministic).
    /// </summary>
    public static void ComputeScaledViewport(
        float refWidth,
        float refHeight,
        float windowWidth,
        float windowHeight,
        UiScaleMode mode,
        float matchWidthOrHeight,
        out float virtualWidth,
        out float virtualHeight)
    {
        float safeRefW = float.IsFinite(refWidth) && refWidth > 0f ? refWidth : 1280f;
        float safeRefH = float.IsFinite(refHeight) && refHeight > 0f ? refHeight : 720f;
        float safeWinW = float.IsFinite(windowWidth) && windowWidth > 0f ? windowWidth : safeRefW;
        float safeWinH = float.IsFinite(windowHeight) && windowHeight > 0f ? windowHeight : safeRefH;

        if (mode == UiScaleMode.ConstantPixelSize)
        {
            virtualWidth = safeWinW;
            virtualHeight = safeWinH;
            return;
        }

        float scaleX = safeWinW / safeRefW;
        float scaleY = safeWinH / safeRefH;
        if (!float.IsFinite(scaleX) || scaleX <= 0f || !float.IsFinite(scaleY) || scaleY <= 0f)
        {
            virtualWidth = safeRefW;
            virtualHeight = safeRefH;
            return;
        }

        float scale;
        switch (mode)
        {
            case UiScaleMode.Shrink:
                scale = DetMath.Max(scaleX, scaleY);
                break;

            case UiScaleMode.MatchWidthOrHeight:
            {
                float match = float.IsFinite(matchWidthOrHeight)
                    ? DetMath.Clamp01(matchWidthOrHeight)
                    : UiLayoutAsset.DefaultScaleMatch;
                if (match <= 0f)
                {
                    scale = scaleX;
                }
                else if (match >= 1f)
                {
                    scale = scaleY;
                }
                else
                {
                    // Equivalent to 2^(lerp(log2(scaleX), log2(scaleY), match)) via deterministic DetMath (zero libm)
                    scale = DetMath.Exp(DetMath.Lerp(DetMath.Log(scaleX), DetMath.Log(scaleY), match));
                }

                break;
            }

            case UiScaleMode.Expand:
            default:
                scale = DetMath.Min(scaleX, scaleY);
                break;
        }

        if (!float.IsFinite(scale) || scale <= 0f)
        {
            virtualWidth = safeRefW;
            virtualHeight = safeRefH;
            return;
        }

        float vw = safeWinW / scale;
        float vh = safeWinH / scale;
        if (!float.IsFinite(vw) || vw <= 0f || !float.IsFinite(vh) || vh <= 0f)
        {
            virtualWidth = safeRefW;
            virtualHeight = safeRefH;
            return;
        }

        virtualWidth = vw;
        virtualHeight = vh;
    }

    /// <summary>
    /// Computes the scaled virtual UI canvas dimensions directly from a <see cref="UiLayoutAsset"/>'s reference resolution
    /// and canvas scaler settings (0 GC, deterministic).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ComputeScaledViewport(
        in UiLayoutAsset asset,
        float windowWidth,
        float windowHeight,
        out float virtualWidth,
        out float virtualHeight)
    {
        ComputeScaledViewport(
            asset.ReferenceWidth,
            asset.ReferenceHeight,
            windowWidth,
            windowHeight,
            asset.ScaleMode,
            asset.ScaleMatch,
            out virtualWidth,
            out virtualHeight);
    }

    /// <summary>
    /// Starts a new UI frame, converts pointer input to virtual UI Y-up coordinates, runs hit-testing against
    /// last frame's resolved rects/clip rects, and processes mouse wheel / gamepad scroll &amp; focus state.
    /// </summary>
    public static void BeginFrame(
        ref UiContext ui,
        in InputState input,
        float viewportWidth,
        float viewportHeight,
        float deltaTime,
        float windowWidth = 0f,
        float windowHeight = 0f)
    {
        ui.FrameIndex++;
        ui.NodeCount = 0;
        ui.ParentStackDepth = 0;
        ui.ParentOverflowDepth = 0;
        ui.FrameTextUsed = 0;
        ui.ConsumedMouse = 0;
        ui.ConsumedKeyboard = 0;
        ui.WantsOsTextInput = 0;
        ui.WantsMultilineTextInput = 0;
        ui.FocusedTextInputRect = default;
        ui.FocusedTextInputCaretPos = default;

        ui.ViewportWidth = float.IsFinite(viewportWidth) && viewportWidth > 1f ? viewportWidth : 1280f;
        ui.ViewportHeight = float.IsFinite(viewportHeight) && viewportHeight > 1f ? viewportHeight : 720f;
        ui.WindowWidth = float.IsFinite(windowWidth) && windowWidth > 1f ? windowWidth : ui.ViewportWidth;
        ui.WindowHeight = float.IsFinite(windowHeight) && windowHeight > 1f ? windowHeight : ui.ViewportHeight;
        ui.DeltaTime = float.IsFinite(deltaTime) && deltaTime >= 0f ? deltaTime : 0f;
        ui.CaretBlinkClock += ui.DeltaTime;

        float visibleW = ui.ViewportHeight * (ui.WindowWidth / ui.WindowHeight);
        float xOrigin = (ui.ViewportWidth - visibleW) * 0.5f;
        float mouseUiX = xOrigin + (input.MouseX / ui.WindowWidth) * visibleW;
        float mouseUiY = ui.ViewportHeight - (input.MouseY / ui.WindowHeight) * ui.ViewportHeight;
        ui.MouseUiPos = new Vec2(mouseUiX, mouseUiY);
        ui.MouseWheelY = input.MouseWheelY;

        ui.MouseDown = (byte)(input.IsMouseDown(0) ? 1 : 0);
        ui.MousePressed = (byte)(input.IsMousePressed(0) ? 1 : 0);
        ui.MouseReleased = (byte)(input.IsMouseReleased(0) ? 1 : 0);

        ui.ConfirmPressed = (byte)((input.IsKeyPressed(KeyCode.Return) ||
                                    input.IsKeyPressed(KeyCode.KpEnter) ||
                                    input.IsKeyPressed(KeyCode.Space) ||
                                    input.IsGamepadButtonPressed(GamepadButton.South)) ? 1 : 0);
        ui.CancelPressed = (byte)((input.IsKeyPressed(KeyCode.Escape) ||
                                   input.IsGamepadButtonPressed(GamepadButton.East)) ? 1 : 0);

        // Hit-test previous frame's widget rects (highest ZOrder wins, strictly respecting scissor clip rects)
        StringId topHit = StringId.Empty;
        int topZ = int.MinValue;
        StringId topHitScrollOwner = StringId.Empty;
        bool topHitFocusable = false;
        ulong prevFrame = ui.FrameIndex > 1 ? ui.FrameIndex - 1 : 0UL;

        for (int i = 0; i < ui.WidgetStates.Capacity; i++)
        {
            if (ui.WidgetStates.States[i] != 1)
            {
                continue;
            }

            ref readonly UiWidgetState st = ref ui.WidgetStates.Values[i];
            if (st.LastSeenFrame != prevFrame)
            {
                continue;
            }

            if (!PointInClippedRect(ui.MouseUiPos, in st.PrevRect, st.PrevHasClip != 0, in st.PrevClipRect))
            {
                continue;
            }

            if (st.PrevZOrder >= topZ)
            {
                topZ = st.PrevZOrder;
                topHit = st.Id;
                topHitScrollOwner = st.PrevScrollOwnerId;
                topHitFocusable = st.PrevFocusable != 0;
            }
        }

        ui.HoveredId = topHit;
        ui.HoveredScrollId = topHitScrollOwner;

        if (ui.HoveredId.IsValid || ui.ActiveDragId.IsValid)
        {
            ui.ConsumedMouse = 1;
        }

        if (ui.MousePressed != 0)
        {
            ui.PressedId = ui.HoveredId;
            if (ui.HoveredId.IsValid)
            {
                ui.FocusNavActive = 0;
            }

            if (!topHit.IsValid || !topHitFocusable)
            {
                ui.FocusedId = StringId.Empty;
            }
        }

        if (ui.MouseReleased != 0)
        {
            ui.ActiveDragId = StringId.Empty;
        }

        // Scroll hovered ScrollArea with mouse wheel or right stick
        if (ui.HoveredScrollId.IsValid && ui.WidgetStates.TryGet(ui.HoveredScrollId.Value, out UiWidgetState scrollSt))
        {
            float deltaScroll = 0f;
            if (DetMath.Abs(ui.MouseWheelY) > 1e-4f)
            {
                deltaScroll -= ui.MouseWheelY * ScrollWheelPixelsPerNotch;
            }

            Vec2 rStick = input.GetGamepadRightStick(0, 0.2f);
            if (DetMath.Abs(rStick.Y) > 0.01f)
            {
                deltaScroll -= rStick.Y * GamepadStickScrollSpeed * ui.DeltaTime;
            }

            if (DetMath.Abs(deltaScroll) > 1e-4f)
            {
                float maxScroll = DetMath.Max(0f, scrollSt.ContentHeight - scrollSt.PrevRect.W);
                scrollSt.ScrollY = DetMath.Clamp(scrollSt.ScrollY + deltaScroll, 0f, maxScroll);
                ui.WidgetStates.Set(ui.HoveredScrollId.Value, scrollSt);
                ui.ConsumedMouse = 1;
            }
        }

        // Push implicit root canvas node (index 0)
        UiStyle rootStyle = UiStyle.DefaultContainer();
        rootStyle.Direction = UiLayoutDirection.Overlay;
        rootStyle.Width = UiSize.Fixed(ui.ViewportWidth);
        rootStyle.Height = UiSize.Fixed(ui.ViewportHeight);
        rootStyle.Padding = default;
        rootStyle.Gap = 0f;
        int rootIdx = PushNode(ref ui, StringId.Hash("__ui_root__"), UiNodeKind.Container, in rootStyle, focusable: false, interactive: false);
        ui.ParentStack[0] = rootIdx;
        ui.ParentStackDepth = 1;
    }

    /// <summary>
    /// Begins a layout container (Row, Column, Overlay, or Grid). Always pair with EndContainer.
    /// </summary>
    public static int BeginContainer(ref UiContext ui, StringId id, in UiStyle style)
    {
        if (ui.ParentOverflowDepth > 0 || ui.ParentStackDepth >= ui.MaxParentStack)
        {
            ui.ParentOverflowDepth++;
            return -1;
        }

        int idx = PushNode(ref ui, id, UiNodeKind.Container, in style, focusable: false, interactive: style.BlockPointer != 0);
        if (idx >= 0)
        {
            ui.ParentStack[ui.ParentStackDepth++] = idx;
        }
        else
        {
            ui.ParentOverflowDepth++;
        }

        return idx;
    }

    public static void EndContainer(ref UiContext ui)
    {
        if (ui.ParentOverflowDepth > 0)
        {
            ui.ParentOverflowDepth--;
            return;
        }

        if (ui.ParentStackDepth > 1)
        {
            ui.ParentStackDepth--;
        }
    }

    /// <summary>
    /// Begins a vertically scrollable clipped container (scissor-clipped to inner rect, mouse wheel + gamepad scrollable).
    /// Always pair with EndScrollArea.
    /// </summary>
    public static int BeginScrollArea(ref UiContext ui, StringId id, in UiStyle style)
    {
        if (ui.ParentOverflowDepth > 0 || ui.ParentStackDepth >= ui.MaxParentStack)
        {
            ui.ParentOverflowDepth++;
            return -1;
        }

        UiStyle scrollStyle = style;
        scrollStyle.ClipChildren = 1;
        scrollStyle.BlockPointer = 1;
        int idx = PushNode(ref ui, id, UiNodeKind.ScrollArea, in scrollStyle, focusable: false, interactive: true);
        if (idx >= 0)
        {
            ui.ParentStack[ui.ParentStackDepth++] = idx;
        }
        else
        {
            ui.ParentOverflowDepth++;
        }

        return idx;
    }

    public static void EndScrollArea(ref UiContext ui) => EndContainer(ref ui);

    /// <summary>
    /// Adds a non-interactive decorative panel or spacer.
    /// </summary>
    public static int Panel(ref UiContext ui, StringId id, in UiStyle style)
    {
        return PushNode(ref ui, id, UiNodeKind.Container, in style, focusable: false, interactive: style.BlockPointer != 0);
    }

    /// <summary>
    /// Adds a static or rich-text Unicode label (auto-measures intrinsic size via TextLayoutSystem).
    /// </summary>
    public static int Label(ref UiContext ui, StringId id, ReadOnlySpan<char> text, in UiStyle style, in AssetRegistry assets)
    {
        int idx = PushNode(ref ui, id, UiNodeKind.Label, in style, focusable: false, interactive: style.BlockPointer != 0);
        if (idx < 0)
        {
            return -1;
        }

        StageText(ref ui, idx, text);
        MeasureNodeTextIntrinsic(ref ui, idx, in assets);
        return idx;
    }

    /// <summary>
    /// Adds an atlas sprite/icon image widget.
    /// </summary>
    public static int Image(ref UiContext ui, StringId id, in SpriteRegionData region, in UiStyle style, ColorF? tint = null)
    {
        int idx = PushNode(ref ui, id, UiNodeKind.Image, in style, focusable: false, interactive: style.BlockPointer != 0);
        if (idx < 0)
        {
            return -1;
        }

        ui.Nodes[idx].ImageRegion = region;
        ui.Nodes[idx].ImageTint = tint ?? ColorF.White;
        if (region.Valid != 0)
        {
            if (style.Width.Mode == UiSizingMode.Fit)
            {
                ui.Nodes[idx].IntrinsicSize.X = region.PixelSize.X;
            }

            if (style.Height.Mode == UiSizingMode.Fit)
            {
                ui.Nodes[idx].IntrinsicSize.Y = region.PixelSize.Y;
            }
        }

        return idx;
    }

    /// <summary>
    /// Adds a clickable/focusable button (mouse click OR Enter/Space/Gamepad South when focused).
    /// Returns true on the exact frame the button is activated.
    /// </summary>
    public static bool Button(ref UiContext ui, StringId id, ReadOnlySpan<char> label, in UiStyle style, in AssetRegistry assets)
    {
        bool disabled = style.Disabled != 0;
        int idx = PushNode(ref ui, id, UiNodeKind.Button, in style, focusable: !disabled, interactive: !disabled);
        if (idx < 0)
        {
            return false;
        }

        StageText(ref ui, idx, label);
        MeasureNodeTextIntrinsic(ref ui, idx, in assets);

        if (disabled)
        {
            return false;
        }

        bool hovered = ui.HoveredId == id;
        bool pressed = ui.PressedId == id && ui.MouseDown != 0;
        bool focused = ui.FocusedId == id;

        ui.Nodes[idx].IsHovered = (byte)(hovered ? 1 : 0);
        ui.Nodes[idx].IsPressed = (byte)(pressed ? 1 : 0);
        ui.Nodes[idx].IsFocused = (byte)(focused ? 1 : 0);

        bool clicked = false;
        if (ui.MouseReleased != 0 && ui.PressedId == id && hovered)
        {
            clicked = true;
            ui.FocusedId = id;
        }
        else if (focused && ui.ConfirmPressed != 0)
        {
            clicked = true;
            ui.ConsumedKeyboard = 1;
        }

        return clicked;
    }

    /// <summary>
    /// Adds a checkbox / boolean toggle widget. Returns true when value changes.
    /// </summary>
    public static bool Toggle(ref UiContext ui, StringId id, ReadOnlySpan<char> label, ref bool isChecked, in UiStyle style, in AssetRegistry assets)
    {
        bool disabled = style.Disabled != 0;
        int idx = PushNode(ref ui, id, UiNodeKind.Toggle, in style, focusable: !disabled, interactive: !disabled);
        if (idx < 0)
        {
            return false;
        }

        StageText(ref ui, idx, label);
        MeasureNodeTextIntrinsic(ref ui, idx, in assets);
        ui.Nodes[idx].IntrinsicSize.X += 30f; // Reserve toggle indicator box

        if (disabled)
        {
            ui.Nodes[idx].Checked = (byte)(isChecked ? 1 : 0);
            return false;
        }

        bool hovered = ui.HoveredId == id;
        bool pressed = ui.PressedId == id && ui.MouseDown != 0;
        bool focused = ui.FocusedId == id;

        ui.Nodes[idx].IsHovered = (byte)(hovered ? 1 : 0);
        ui.Nodes[idx].IsPressed = (byte)(pressed ? 1 : 0);
        ui.Nodes[idx].IsFocused = (byte)(focused ? 1 : 0);

        bool mouseClicked = ui.MouseReleased != 0 && ui.PressedId == id && hovered;
        bool keyConfirm = focused && ui.ConfirmPressed != 0;
        bool changed = false;
        if (mouseClicked || keyConfirm)
        {
            isChecked = !isChecked;
            changed = true;
            if (mouseClicked)
            {
                ui.FocusedId = id;
            }

            if (keyConfirm)
            {
                ui.ConsumedKeyboard = 1;
            }
        }

        ui.Nodes[idx].Checked = (byte)(isChecked ? 1 : 0);
        return changed;
    }

    /// <summary>
    /// Adds a horizontal slider supporting mouse dragging and keyboard/gamepad Left/Right adjustment when focused.
    /// Returns true when value changes.
    /// </summary>
    public static bool Slider(
        ref UiContext ui,
        StringId id,
        ref float value,
        float minValue,
        float maxValue,
        in UiStyle style,
        in InputState input,
        float keyboardStep = 0.05f)
    {
        bool disabled = style.Disabled != 0;
        int idx = PushNode(ref ui, id, UiNodeKind.Slider, in style, focusable: !disabled, interactive: !disabled);
        if (idx < 0)
        {
            return false;
        }

        float span = maxValue - minValue;
        float norm = span > 1e-6f ? DetMath.Clamp01((value - minValue) / span) : 0f;
        bool changed = false;

        if (!disabled)
        {
            bool hovered = ui.HoveredId == id;
            bool focused = ui.FocusedId == id;
            if (ui.MousePressed != 0 && hovered)
            {
                ui.ActiveDragId = id;
                ui.FocusedId = id;
                focused = true;
            }

            bool dragging = ui.ActiveDragId == id && ui.MouseDown != 0;
            ui.Nodes[idx].IsHovered = (byte)(hovered ? 1 : 0);
            ui.Nodes[idx].IsPressed = (byte)(dragging ? 1 : 0);
            ui.Nodes[idx].IsFocused = (byte)(focused ? 1 : 0);

            if (dragging && ui.WidgetStates.TryGet(id.Value, out UiWidgetState st) && st.PrevRect.Z > 1f)
            {
                float newNorm = DetMath.Clamp01((ui.MouseUiPos.X - st.PrevRect.X) / st.PrevRect.Z);
                if (DetMath.Abs(newNorm - norm) > 1e-5f)
                {
                    norm = newNorm;
                    value = minValue + norm * span;
                    changed = true;
                }
            }
            else if (focused)
            {
                int dir = 0;
                if (input.IsKeyPressed(KeyCode.Right) || input.IsGamepadButtonPressed(GamepadButton.DPadRight))
                {
                    dir = 1;
                }
                else if (input.IsKeyPressed(KeyCode.Left) || input.IsGamepadButtonPressed(GamepadButton.DPadLeft))
                {
                    dir = -1;
                }

                if (dir != 0)
                {
                    float newNorm = DetMath.Clamp01(norm + dir * keyboardStep);
                    if (DetMath.Abs(newNorm - norm) > 1e-5f)
                    {
                        norm = newNorm;
                        value = minValue + norm * span;
                        changed = true;
                        ui.ConsumedKeyboard = 1;
                    }
                }
            }
        }

        ui.Nodes[idx].Value01 = norm;
        return changed;
    }

    /// <summary>
    /// Adds a non-interactive horizontal progress bar.
    /// </summary>
    public static int ProgressBar(ref UiContext ui, StringId id, float progress01, in UiStyle style)
    {
        int idx = PushNode(ref ui, id, UiNodeKind.ProgressBar, in style, focusable: false, interactive: false);
        if (idx >= 0)
        {
            ui.Nodes[idx].Value01 = DetMath.Clamp01(progress01);
        }

        return idx;
    }

    /// <summary>
    /// Adds an interactive UTF-8 single-line or multiline text input box bound to a FixedString256 buffer (0 GC).
    /// Supports CJK / Unicode IME live composition (rendered inline with underline), UTF-8 rune-safe editing &amp;
    /// truncation, and opt-in multiline editing (<see cref="UiStyle.Multiline"/> = 1).
    /// Sets <c>ui.WantsOsTextInput = 1</c> and <c>ui.FocusedTextInputRect</c> when focused so the Main Thread
    /// enables <c>PlatformSystem.StartTextInput</c> and <c>PlatformSystem.SetTextInputAreaFromUiRect</c>.
    /// Returns true whenever the committed buffer text changes.
    /// </summary>
    public static bool TextInput(
        ref UiContext ui,
        StringId id,
        ref FixedString256 buffer,
        in UiStyle style,
        in InputState input,
        in AssetRegistry assets)
    {
        bool disabled = style.Disabled != 0;
        bool multiline = style.Multiline != 0;
        UiStyle effectiveStyle = style;
        effectiveStyle.RichTextEnabled = 0; // Keep editable TextInput literal so '<' never desyncs caret/IME positions
        if (multiline)
        {
            effectiveStyle.WrapText = 1;
        }

        int idx = PushNode(ref ui, id, UiNodeKind.TextInput, in effectiveStyle, focusable: !disabled, interactive: !disabled);
        if (idx < 0)
        {
            return false;
        }

        bool changed = false;
        int caret = buffer.Length;
        if (ui.WidgetStates.TryGet(id.Value, out UiWidgetState existing))
        {
            caret = ClampAndSnapUtf8Caret(in buffer, existing.CaretBytePos);
        }

        bool focused = false;
        if (!disabled)
        {
            bool hovered = ui.HoveredId == id;
            bool clickedOther = ui.MousePressed != 0 && ui.HoveredId.IsValid && ui.HoveredId != id;
            if (clickedOther && ui.FocusedId == id)
            {
                ui.FocusedId = StringId.Empty;
            }

            if (ui.MousePressed != 0 && hovered)
            {
                ui.FocusedId = id;
                caret = buffer.Length;
                ui.CaretBlinkClock = 0f;
            }

            focused = ui.FocusedId == id;
            bool suppressKeysForIme = input.SuppressEditingKeysForIme;
            if (focused && ui.CancelPressed != 0 && !suppressKeysForIme)
            {
                ui.FocusedId = StringId.Empty;
                focused = false;
                ui.ConsumedKeyboard = 1;
            }

            ui.Nodes[idx].IsHovered = (byte)(hovered ? 1 : 0);
            ui.Nodes[idx].IsFocused = (byte)(focused ? 1 : 0);

            if (focused)
            {
                ui.WantsOsTextInput = 1;
                ui.WantsMultilineTextInput = (byte)(multiline ? 1 : 0);
                ui.ConsumedKeyboard = 1;

                bool insertedReturnNewline = false;
                if (!suppressKeysForIme)
                {
                    if (input.IsKeyPressed(KeyCode.Left) && caret > 0)
                    {
                        caret = MovePrevUtf8Rune(in buffer, caret);
                        ui.CaretBlinkClock = 0f;
                    }
                    else if (input.IsKeyPressed(KeyCode.Right) && caret < buffer.Length)
                    {
                        caret = MoveNextUtf8Rune(in buffer, caret);
                        ui.CaretBlinkClock = 0f;
                    }
                    else if (input.IsKeyPressed(KeyCode.Home))
                    {
                        caret = multiline ? FindLineStart(in buffer, caret) : 0;
                        ui.CaretBlinkClock = 0f;
                    }
                    else if (input.IsKeyPressed(KeyCode.End))
                    {
                        caret = multiline ? FindLineEnd(in buffer, caret) : buffer.Length;
                        ui.CaretBlinkClock = 0f;
                    }
                    else if (multiline && input.IsKeyPressed(KeyCode.Up))
                    {
                        caret = MoveCaretVerticalLine(in buffer, caret, -1);
                        ui.CaretBlinkClock = 0f;
                    }
                    else if (multiline && input.IsKeyPressed(KeyCode.Down))
                    {
                        caret = MoveCaretVerticalLine(in buffer, caret, 1);
                        ui.CaretBlinkClock = 0f;
                    }

                    if (input.IsKeyPressed(KeyCode.Backspace) && caret > 0)
                    {
                        int prev = MovePrevUtf8Rune(in buffer, caret);
                        DeleteUtf8Range(ref buffer, prev, caret - prev);
                        caret = prev;
                        changed = true;
                        ui.CaretBlinkClock = 0f;
                    }
                    else if (input.IsKeyPressed(KeyCode.Delete) && caret < buffer.Length)
                    {
                        int next = MoveNextUtf8Rune(in buffer, caret);
                        DeleteUtf8Range(ref buffer, caret, next - caret);
                        changed = true;
                        ui.CaretBlinkClock = 0f;
                    }
                    else if (multiline && (input.IsKeyPressed(KeyCode.Return) || input.IsKeyPressed(KeyCode.KpEnter)))
                    {
                        byte newline = (byte)'\n';
                        int insertedNl = InsertUtf8At(ref buffer, caret, new ReadOnlySpan<byte>(&newline, 1));
                        if (insertedNl > 0)
                        {
                            caret += insertedNl;
                            changed = true;
                            insertedReturnNewline = true;
                            ui.CaretBlinkClock = 0f;
                        }
                    }
                }

                if (input.HasTextInput)
                {
                    byte* typedBuf = stackalloc byte[InputState.MaxTextInputBytes];
                    byte* filteredBuf = stackalloc byte[InputState.MaxTextInputBytes];
                    int typedLen = input.CopyTextInputUtf8(new Span<byte>(typedBuf, InputState.MaxTextInputBytes));
                    int filteredLen = FilterTypedUtf8(
                        new ReadOnlySpan<byte>(typedBuf, typedLen),
                        new Span<byte>(filteredBuf, InputState.MaxTextInputBytes),
                        allowNewlines: multiline);
                    ReadOnlySpan<byte> toInsert = new ReadOnlySpan<byte>(filteredBuf, filteredLen);
                    if (insertedReturnNewline && !toInsert.IsEmpty && toInsert[0] == (byte)'\n')
                    {
                        toInsert = toInsert.Slice(1);
                    }

                    if (!toInsert.IsEmpty)
                    {
                        int inserted = InsertUtf8At(ref buffer, caret, toInsert);
                        if (inserted > 0)
                        {
                            caret += inserted;
                            changed = true;
                            ui.CaretBlinkClock = 0f;
                        }
                    }
                }
            }
        }

        ui.Nodes[idx].CaretBytePos = caret;

        if (focused && input.IsImeComposing)
        {
            byte* imeBuf = stackalloc byte[InputState.MaxImeCompositionBytes];
            int imeLen = input.CopyImeCompositionUtf8(new Span<byte>(imeBuf, InputState.MaxImeCompositionBytes));
            if (imeLen > 0)
            {
                ReadOnlySpan<byte> committed = buffer.AsUtf8Span();
                int safeCaret = Math.Clamp(caret, 0, committed.Length);
                StageUtf8WithImeComposition(
                    ref ui,
                    idx,
                    committed.Slice(0, safeCaret),
                    new ReadOnlySpan<byte>(imeBuf, imeLen),
                    committed.Slice(safeCaret),
                    input.ImeCursorChars,
                    input.ImeSelectionLengthChars);
            }
            else
            {
                StageUtf8Bytes(ref ui, idx, buffer.AsUtf8Span());
            }
        }
        else
        {
            StageUtf8Bytes(ref ui, idx, buffer.AsUtf8Span());
        }

        MeasureNodeTextIntrinsic(ref ui, idx, in assets);
        return changed;
    }

    /// <summary>
    /// Convenience helper for an interactive UTF-8 multiline text input box (enables <c>Multiline = 1</c> and
    /// CJK-aware <c>WrapText = 1</c>, with Enter / Shift+Enter newline insertion and live IME composition).
    /// </summary>
    public static bool MultilineTextInput(
        ref UiContext ui,
        StringId id,
        ref FixedString256 buffer,
        in UiStyle style,
        in InputState input,
        in AssetRegistry assets)
    {
        UiStyle mlStyle = style;
        mlStyle.Multiline = 1;
        mlStyle.WrapText = 1;
        return TextInput(ref ui, id, ref buffer, in mlStyle, in input, in assets);
    }

    /// <summary>
    /// Completes the UI tree for this frame, runs the 2-pass Flexbox-lite layout solver, resolves nested scissor clip rects,
    /// performs keyboard/gamepad spatial focus navigation, and updates persistent WidgetStates.
    /// </summary>
    public static void EndFrameAndLayout(ref UiContext ui, in InputState input)
    {
        if (ui.NodeCount <= 0)
        {
            return;
        }

        // Pass 1: Bottom-up intrinsic measurement
        MeasureSubtree(ref ui, 0);

        // Pass 2: Top-down final rect, clip rect, and z-order resolution
        int zCounter = 0;
        ui.Nodes[0].ResolvedRect = new Vec4(0f, 0f, ui.ViewportWidth, ui.ViewportHeight);
        ui.Nodes[0].HasResolvedClip = 0;
        ui.Nodes[0].ResolvedClip = default;
        LayoutSubtree(ref ui, 0, ref zCounter, hasParentClip: false, parentClip: default);

        // Evict stale widget states before persisting when load factor exceeds 75%
        int evictThreshold = (ui.WidgetStates.Capacity * 3) / 4;
        if (ui.WidgetStates.Count >= evictThreshold)
        {
            EvictStaleWidgetStates(ref ui, 2UL);
        }

        // Persist rects, clip rects, and scroll heights for next frame's hit-testing
        for (int i = 1; i < ui.NodeCount; i++)
        {
            ref UiNodeData n = ref ui.Nodes[i];
            if (!n.Id.IsValid)
            {
                continue;
            }

            bool isScroll = n.Kind == UiNodeKind.ScrollArea;
            if (n.Interactive == 0 && n.Focusable == 0 && !isScroll && n.Style.BlockPointer == 0)
            {
                continue;
            }

            UiWidgetState st = default;
            bool existed = ui.WidgetStates.TryGet(n.Id.Value, out UiWidgetState prev);
            if (existed)
            {
                st = prev;
            }

            st.Id = n.Id;
            st.PrevScrollOwnerId = isScroll
                ? n.Id
                : (n.ScrollOwnerNode >= 0 ? ui.Nodes[n.ScrollOwnerNode].Id : StringId.Empty);
            st.PrevRect = n.ResolvedRect;
            st.PrevClipRect = n.ResolvedClip;
            st.PrevHasClip = n.HasResolvedClip;
            st.PrevFocusable = n.Focusable;
            st.PrevZOrder = n.ZOrder;
            st.LastSeenFrame = ui.FrameIndex;
            st.WasHovered = n.IsHovered;
            st.WasPressed = n.IsPressed;
            st.WasFocused = n.IsFocused;
            st.Scrollable = (byte)(isScroll ? 1 : 0);
            if (n.Kind == UiNodeKind.TextInput)
            {
                st.CaretBytePos = n.CaretBytePos;
                if (n.IsFocused != 0)
                {
                    ui.FocusedTextInputRect = n.ResolvedRect;
                    ui.FocusedTextInputCaretPos = new Vec2(
                        n.ResolvedRect.X + n.Style.Padding.Left,
                        n.ResolvedRect.Y + n.ResolvedRect.W * 0.5f);
                }
            }

            if (isScroll)
            {
                st.ContentHeight = n.ContentHeight;
                float maxScroll = DetMath.Max(0f, st.ContentHeight - n.ResolvedRect.W);
                st.ScrollY = DetMath.Clamp(st.ScrollY, 0f, maxScroll);
            }

            if (existed || ui.WidgetStates.Count + 1 < ui.WidgetStates.Capacity)
            {
                ui.WidgetStates.Set(n.Id.Value, st);
            }
            else
            {
                EvictStaleWidgetStates(ref ui, 2UL);
                if (ui.WidgetStates.Count + 1 >= ui.WidgetStates.Capacity)
                {
                    EvictStaleWidgetStates(ref ui, 1UL);
                }

                if (ui.WidgetStates.Count + 1 < ui.WidgetStates.Capacity)
                {
                    ui.WidgetStates.Set(n.Id.Value, st);
                }
            }
        }

        // Spatial keyboard & gamepad focus navigation (skip arrow nav when a TextInput is actively consuming text)
        ProcessFocusNavigation(ref ui, in input);

        if (ui.WidgetStates.Count >= evictThreshold)
        {
            EvictStaleWidgetStates(ref ui, 2UL);
        }

        if (ui.MouseReleased != 0)
        {
            ui.PressedId = StringId.Empty;
        }
    }

    /// <summary>
    /// Synchronizes all resolved UI nodes into EngineWorld's RenderComponentTables using UiContext's reusable entity/handle pools.
    /// Zero per-frame entity churn and 0 GC allocations.
    /// </summary>
    public static void SyncToWorld(ref UiContext ui, ref EngineWorld world, SceneId uiScene)
    {
        if (ui.PoolOwnerScene != uiScene && (ui.PoolSpriteAllocated > 0 || ui.PoolTextAllocated > 0))
        {
            ClearWorldPool(ref ui, ref world);
        }

        ui.PoolOwnerScene = uiScene;
        int spriteUsed = 0;
        int textUsed = 0;

        for (int i = 1; i < ui.NodeCount; i++)
        {
            ref readonly UiNodeData n = ref ui.Nodes[i];
            if (n.ResolvedRect.Z <= 0.1f || n.ResolvedRect.W <= 0.1f)
            {
                continue;
            }

            short order = (short)Math.Clamp(ui.BaseOverlayOrder + n.ZOrder * 3, short.MinValue, short.MaxValue - 4);
            ColorF bg = ResolveBackgroundColor(in n);

            if (n.Kind == UiNodeKind.Image && n.ImageRegion.Valid != 0)
            {
                EmitPooledSprite(
                    ref ui,
                    ref world,
                    uiScene,
                    ref spriteUsed,
                    in n.ResolvedRect,
                    n.HasResolvedClip,
                    in n.ResolvedClip,
                    in n.ImageRegion,
                    n.ImageTint,
                    order,
                    n.Style.SliceScale,
                    n.Style.CustomShader,
                    n.Style.ShaderParams,
                    n.Style.BlendMode);
            }
            else if (bg.A > 0.002f)
            {
                EmitPooledSprite(
                    ref ui,
                    ref world,
                    uiScene,
                    ref spriteUsed,
                    in n.ResolvedRect,
                    n.HasResolvedClip,
                    in n.ResolvedClip,
                    in n.Style.BackgroundRegion,
                    bg,
                    order,
                    n.Style.SliceScale,
                    n.Style.CustomShader,
                    n.Style.ShaderParams,
                    n.Style.BlendMode);
            }

            // Focus highlight bar for keyboard/gamepad navigation clarity
            if (n.IsFocused != 0 && n.Style.FocusedBorderColor.A > 0.002f)
            {
                Vec4 focusBar = new Vec4(n.ResolvedRect.X, n.ResolvedRect.Y, 4f, n.ResolvedRect.W);
                SpriteRegionData solid = default;
                EmitPooledSprite(
                    ref ui,
                    ref world,
                    uiScene,
                    ref spriteUsed,
                    in focusBar,
                    n.HasResolvedClip,
                    in n.ResolvedClip,
                    in solid,
                    n.Style.FocusedBorderColor,
                    (short)(order + 1));
            }

            if (n.Kind == UiNodeKind.ProgressBar || n.Kind == UiNodeKind.Slider)
            {
                float pad = 3f;
                float innerW = DetMath.Max(0f, n.ResolvedRect.Z - pad * 2f);
                float innerH = DetMath.Max(2f, n.ResolvedRect.W - pad * 2f);
                float fillW = innerW * DetMath.Clamp01(n.Value01);
                if (fillW > 0.5f)
                {
                    Vec4 fillRect = new Vec4(n.ResolvedRect.X + pad, n.ResolvedRect.Y + pad, fillW, innerH);
                    SpriteRegionData solid = default;
                    EmitPooledSprite(
                        ref ui,
                        ref world,
                        uiScene,
                        ref spriteUsed,
                        in fillRect,
                        n.HasResolvedClip,
                        in n.ResolvedClip,
                        in solid,
                        n.Style.AccentColor,
                        (short)(order + 1));
                }

                if (n.Kind == UiNodeKind.Slider)
                {
                    float knobW = 10f;
                    float knobX = n.ResolvedRect.X + DetMath.Clamp01(n.Value01) * DetMath.Max(0f, n.ResolvedRect.Z - knobW);
                    Vec4 knobRect = new Vec4(knobX, n.ResolvedRect.Y - 2f, knobW, n.ResolvedRect.W + 4f);
                    SpriteRegionData solid = default;
                    EmitPooledSprite(
                        ref ui,
                        ref world,
                        uiScene,
                        ref spriteUsed,
                        in knobRect,
                        n.HasResolvedClip,
                        in n.ResolvedClip,
                        in solid,
                        ColorF.White,
                        (short)(order + 2));
                }
            }
            else if (n.Kind == UiNodeKind.Toggle)
            {
                float boxSz = DetMath.Min(20f, DetMath.Max(12f, n.ResolvedRect.W - 8f));
                Vec4 boxRect = new Vec4(
                    n.ResolvedRect.X + n.Style.Padding.Left,
                    n.ResolvedRect.Y + (n.ResolvedRect.W - boxSz) * 0.5f,
                    boxSz,
                    boxSz);
                SpriteRegionData solid = default;
                ColorF boxCol = n.Checked != 0 ? n.Style.AccentColor : new ColorF(0.22f, 0.25f, 0.34f, 1f);
                EmitPooledSprite(
                    ref ui,
                    ref world,
                    uiScene,
                    ref spriteUsed,
                    in boxRect,
                    n.HasResolvedClip,
                    in n.ResolvedClip,
                    in solid,
                    boxCol,
                    (short)(order + 1));
            }

            if (n.Kind == UiNodeKind.Label || n.Kind == UiNodeKind.Button || n.Kind == UiNodeKind.Toggle || n.Kind == UiNodeKind.TextInput)
            {
                FontHandle font = n.Style.Font.IsValid ? n.Style.Font : ui.DefaultFont;
                if (font.IsValid)
                {
                    float extraLeft = n.Kind == UiNodeKind.Toggle ? 28f : 0f;
                    float innerX = n.ResolvedRect.X + n.Style.Padding.Left + extraLeft;
                    float innerY = n.ResolvedRect.Y + n.Style.Padding.Bottom;
                    float innerW = DetMath.Max(1f, n.ResolvedRect.Z - n.Style.Padding.Left - n.Style.Padding.Right - extraLeft);
                    float innerH = DetMath.Max(1f, n.ResolvedRect.W - n.Style.Padding.Bottom - n.Style.Padding.Top);

                    float textX = n.Style.TextAlignH switch
                    {
                        TextAlignmentH.Center => innerX + innerW * 0.5f,
                        TextAlignmentH.Right => innerX + innerW,
                        _ => innerX,
                    };
                    float textY = n.Style.TextAlignV switch
                    {
                        TextAlignmentV.Top => innerY + innerH,
                        TextAlignmentV.Bottom => innerY,
                        _ => innerY + innerH * 0.5f,
                    };

                    bool wantsWrap = n.Style.WrapText != 0 || n.Style.Multiline != 0 || n.Style.MaxLines > 1;
                    bool wantsAutoFit = n.Style.TextAutoSize == TextAutoSizeMode.ShrinkToFit || n.Style.TextAutoSize == TextAutoSizeMode.BestFit;
                    bool wantsEllipsis = n.Style.TextOverflow == TextOverflowMode.Ellipsis;
                    float emitMaxWidth = (wantsWrap || wantsAutoFit || wantsEllipsis) ? innerW : 0f;
                    float emitMaxHeight = (wantsAutoFit || wantsEllipsis) ? innerH : 0f;
                    int emitMaxLines = n.Style.MaxLines > 0
                        ? n.Style.MaxLines
                        : ((wantsAutoFit || wantsEllipsis) && !wantsWrap ? 1 : 0);

                    Vec4 textInputBoxClip = n.HasResolvedClip != 0
                        ? IntersectRect(in n.ResolvedClip, in n.ResolvedRect)
                        : n.ResolvedRect;
                    byte textHasClip = n.Kind == UiNodeKind.TextInput ? (byte)1 : n.HasResolvedClip;
                    Vec4 textClipRect = n.Kind == UiNodeKind.TextInput ? textInputBoxClip : n.ResolvedClip;

                    ReadOnlySpan<byte> utf8 = n.TextByteLength > 0
                        ? new ReadOnlySpan<byte>(ui.FrameTextBytes + n.TextOffset, n.TextByteLength)
                        : ReadOnlySpan<byte>.Empty;

                    if (n.TextByteLength > 0)
                    {
                        ColorF txtCol = n.Style.Disabled != 0 ? n.Style.DisabledColor : n.Style.TextColor;

                        EmitPooledText(
                            ref ui,
                            ref world,
                            uiScene,
                            ref textUsed,
                            new Vec3(textX, textY, 0f),
                            font,
                            utf8,
                            in n.Style,
                            txtCol,
                            emitMaxWidth,
                            emitMaxHeight,
                            emitMaxLines,
                            textHasClip,
                            in textClipRect,
                            (short)(order + 2));
                    }

                    // Focused TextInput: emit live IME composition underline, caret sprite, and OS IME anchor coordinates
                    if (n.Kind == UiNodeKind.TextInput && n.IsFocused != 0)
                    {
                        FontAssetData* fontPtr = AssetSystem.TryGetFont(in world.Assets, font);
                        if (fontPtr != null)
                        {
                            float baseScale = float.IsFinite(n.Style.FontScale) && n.Style.FontScale > 1e-4f ? n.Style.FontScale : 0.45f;
                            float lineSp = float.IsFinite(n.Style.LineSpacing) && n.Style.LineSpacing > 0f ? n.Style.LineSpacing : 1.15f;
                            float effScale;
                            TextCaretLayoutResult caretRes;
                            TextCaretLayoutResult imeStartRes = default;
                            TextCaretLayoutResult imeEndRes = default;
                            bool hasImeSpan = n.ImeByteLength > 0 && n.ImeStartByte >= 0 && n.ImeStartByte + n.ImeByteLength <= utf8.Length;
                            bool hasSelSpan = false;
                            TextCaretLayoutResult selStartRes = default;
                            TextCaretLayoutResult selEndRes = default;

                            fixed (AssetRegistry* assetsPtr = &world.Assets)
                            {
                                effScale = wantsAutoFit && !utf8.IsEmpty
                                    ? TextLayoutSystem.ComputeAutoFitScale(
                                        utf8,
                                        in *fontPtr,
                                        baseScale,
                                        n.Style.TextAutoSize,
                                        emitMaxWidth,
                                        emitMaxHeight,
                                        n.Style.MinFontScale,
                                        n.Style.MaxFontScale,
                                        emitMaxLines,
                                        letterSpacing: 0f,
                                        lineSpacing: lineSp,
                                        richTextEnabled: false,
                                        allowWrap: wantsWrap,
                                        mutableFont: fontPtr,
                                        assets: assetsPtr)
                                    : baseScale;

                                int displayCaretByte = n.CaretBytePos;
                                if (hasImeSpan)
                                {
                                    ReadOnlySpan<byte> compUtf8 = utf8.Slice(n.ImeStartByte, n.ImeByteLength);
                                    int imeCursorByteInComp = n.ImeCursorChars >= 0
                                        ? Utf8ByteOffsetForCodepointIndex(compUtf8, n.ImeCursorChars)
                                        : n.ImeByteLength;
                                    displayCaretByte = n.ImeStartByte + imeCursorByteInComp;
                                }

                                caretRes = TextLayoutSystem.MeasureCaretPositionUtf8(
                                    utf8,
                                    displayCaretByte,
                                    in *fontPtr,
                                    effScale,
                                    maxWidth: wantsWrap ? innerW : 0f,
                                    alignH: n.Style.TextAlignH,
                                    alignV: n.Style.TextAlignV,
                                    letterSpacing: 0f,
                                    lineSpacing: lineSp,
                                    mutableFont: fontPtr,
                                    assets: assetsPtr);

                                if (hasImeSpan)
                                {
                                    imeStartRes = TextLayoutSystem.MeasureCaretPositionUtf8(
                                        utf8,
                                        n.ImeStartByte,
                                        in *fontPtr,
                                        effScale,
                                        maxWidth: wantsWrap ? innerW : 0f,
                                        alignH: n.Style.TextAlignH,
                                        alignV: n.Style.TextAlignV,
                                        letterSpacing: 0f,
                                        lineSpacing: lineSp,
                                        mutableFont: fontPtr,
                                        assets: assetsPtr);
                                    imeEndRes = TextLayoutSystem.MeasureCaretPositionUtf8(
                                        utf8,
                                        n.ImeStartByte + n.ImeByteLength,
                                        in *fontPtr,
                                        effScale,
                                        maxWidth: wantsWrap ? innerW : 0f,
                                        alignH: n.Style.TextAlignH,
                                        alignV: n.Style.TextAlignV,
                                        letterSpacing: 0f,
                                        lineSpacing: lineSp,
                                        mutableFont: fontPtr,
                                        assets: assetsPtr);

                                    if (n.ImeSelectionLengthChars > 0)
                                    {
                                        ReadOnlySpan<byte> compUtf8 = utf8.Slice(n.ImeStartByte, n.ImeByteLength);
                                        int selStartCp = n.ImeCursorChars >= 0 ? n.ImeCursorChars : 0;
                                        int selStartByte = n.ImeStartByte + Utf8ByteOffsetForCodepointIndex(compUtf8, selStartCp);
                                        int selEndByte = n.ImeStartByte + Utf8ByteOffsetForCodepointIndex(compUtf8, selStartCp + n.ImeSelectionLengthChars);
                                        if (selEndByte > selStartByte)
                                        {
                                            selStartRes = TextLayoutSystem.MeasureCaretPositionUtf8(
                                                utf8,
                                                selStartByte,
                                                in *fontPtr,
                                                effScale,
                                                maxWidth: wantsWrap ? innerW : 0f,
                                                alignH: n.Style.TextAlignH,
                                                alignV: n.Style.TextAlignV,
                                                letterSpacing: 0f,
                                                lineSpacing: lineSp,
                                                mutableFont: fontPtr,
                                                assets: assetsPtr);
                                            selEndRes = TextLayoutSystem.MeasureCaretPositionUtf8(
                                                utf8,
                                                selEndByte,
                                                in *fontPtr,
                                                effScale,
                                                maxWidth: wantsWrap ? innerW : 0f,
                                                alignH: n.Style.TextAlignH,
                                                alignV: n.Style.TextAlignV,
                                                letterSpacing: 0f,
                                                lineSpacing: lineSp,
                                                mutableFont: fontPtr,
                                                assets: assetsPtr);
                                            hasSelSpan = true;
                                        }
                                    }
                                }
                            }

                            ui.FocusedTextInputRect = n.ResolvedRect;
                            ui.FocusedTextInputCaretPos = new Vec2(textX + caretRes.CaretX, textY + caretRes.CaretY);

                            SpriteRegionData solid = default;

                            if (hasImeSpan)
                            {
                                ColorF imeUnderlineCol = n.Style.AccentColor.A > 0.01f
                                    ? n.Style.AccentColor
                                    : new ColorF(0.35f, 0.85f, 1f, 1f);

                                EmitMultilineUnderline(
                                    ref ui,
                                    ref world,
                                    uiScene,
                                    ref spriteUsed,
                                    in imeStartRes,
                                    in imeEndRes,
                                    textX,
                                    textY,
                                    innerX,
                                    innerW,
                                    thickness: 2f,
                                    in textInputBoxClip,
                                    imeUnderlineCol,
                                    (short)(order + 2));

                                if (hasSelSpan)
                                {
                                    ColorF selCol = n.Style.FocusedBorderColor.A > 0.01f
                                        ? n.Style.FocusedBorderColor
                                        : ColorF.White;
                                    EmitMultilineUnderline(
                                        ref ui,
                                        ref world,
                                        uiScene,
                                        ref spriteUsed,
                                        in selStartRes,
                                        in selEndRes,
                                        textX,
                                        textY,
                                        innerX,
                                        innerW,
                                        thickness: 3.5f,
                                        in textInputBoxClip,
                                        selCol,
                                        (short)(order + 2));
                                }
                            }

                            bool showCaret = ((int)(ui.CaretBlinkClock * 2f) & 1) == 0;
                            if (showCaret)
                            {
                                float caretH = DetMath.Max(8f, caretRes.LineTopY - caretRes.LineBottomY);
                                Vec4 caretRect = new Vec4(
                                    textX + caretRes.CaretX,
                                    textY + caretRes.LineBottomY,
                                    2f,
                                    caretH);
                                ColorF caretCol = n.Style.TextColor.A > 0.01f ? n.Style.TextColor : ColorF.White;
                                EmitPooledSprite(
                                    ref ui,
                                    ref world,
                                    uiScene,
                                    ref spriteUsed,
                                    in caretRect,
                                    1,
                                    in textInputBoxClip,
                                    in solid,
                                    caretCol,
                                    (short)(order + 2));
                            }
                        }
                    }
                }
            }
        }

        // Hide unused pooled renderables cleanly (0 destroy churn) and clear shader state
        for (int s = spriteUsed; s < ui.PoolSpriteAllocated; s++)
        {
            SpriteData* sp = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[s]);
            if (sp != null)
            {
                sp->Visible = 0;
                sp->CustomShader = ShaderHandle.Invalid;
                sp->CustomParams = default;
                sp->BlendMode = SpriteBlendMode.AlphaBlend;
            }
        }

        for (int t = textUsed; t < ui.PoolTextAllocated; t++)
        {
            TextData* td = RenderComponentSystem.TryGetText(in world.RenderComponents, ui.PoolTextHandles[t]);
            if (td != null)
            {
                td->Visible = 0;
                td->CustomShader = ShaderHandle.Invalid;
                td->CustomParams = default;
                td->AutoSizeMode = TextAutoSizeMode.None;
                td->OverflowMode = TextOverflowMode.Overflow;
                td->MaxWidth = 0f;
                td->MaxHeight = 0f;
                td->MinFontScale = 0f;
                td->MaxFontScale = 0f;
                td->MaxLines = 0;
            }
        }
    }

    /// <summary>
    /// Destroys all pooled EngineWorld entities owned by UiContext (call on scene unload or teardown).
    /// </summary>
    public static void ClearWorldPool(ref UiContext ui, ref EngineWorld world)
    {
        for (int i = 0; i < ui.PoolSpriteAllocated; i++)
        {
            if (ui.PoolSpriteEntities[i].IsValid)
            {
                EngineWorldSystem.DestroyEntity(ref world, ui.PoolSpriteEntities[i]);
            }

            ui.PoolSpriteEntities[i] = EntityId.Invalid;
            ui.PoolSpriteHandles[i] = SpriteHandle.Invalid;
        }

        for (int i = 0; i < ui.PoolTextAllocated; i++)
        {
            if (ui.PoolTextEntities[i].IsValid)
            {
                EngineWorldSystem.DestroyEntity(ref world, ui.PoolTextEntities[i]);
            }

            ui.PoolTextEntities[i] = EntityId.Invalid;
            ui.PoolTextHandles[i] = TextHandle.Invalid;
        }

        ui.PoolSpriteAllocated = 0;
        ui.PoolTextAllocated = 0;
        ui.PoolOwnerScene = SceneId.Invalid;
    }

    /// <summary>
    /// Returns the resolved rect (x, y, width, height) in virtual UI pixels for a widget laid out on the current frame.
    /// </summary>
    public static bool TryGetNodeRect(in UiContext ui, StringId id, out Vec4 rect)
    {
        for (int i = 1; i < ui.NodeCount; i++)
        {
            if (ui.Nodes[i].Id == id)
            {
                rect = ui.Nodes[i].ResolvedRect;
                return true;
            }
        }

        rect = default;
        return false;
    }

    private static int PushNode(ref UiContext ui, StringId id, UiNodeKind kind, in UiStyle style, bool focusable, bool interactive)
    {
        if (ui.ParentOverflowDepth > 0 || ui.NodeCount >= ui.MaxNodes)
        {
            return -1;
        }

        int idx = ui.NodeCount++;
        int parent = ui.ParentStackDepth > 0 ? ui.ParentStack[ui.ParentStackDepth - 1] : -1;
        int scrollOwner = -1;
        for (int s = ui.ParentStackDepth - 1; s >= 0; s--)
        {
            int anc = ui.ParentStack[s];
            if (ui.Nodes[anc].Kind == UiNodeKind.ScrollArea)
            {
                scrollOwner = anc;
                break;
            }
        }

        ui.Nodes[idx] = new UiNodeData
        {
            Id = id,
            Kind = kind,
            ParentIndex = parent,
            FirstChild = -1,
            NextSibling = -1,
            LastChild = -1,
            ChildCount = 0,
            ScrollOwnerNode = scrollOwner,
            Style = style,
            Focusable = (byte)(focusable ? 1 : 0),
            Interactive = (byte)(interactive ? 1 : 0),
        };

        if (parent >= 0)
        {
            ref UiNodeData p = ref ui.Nodes[parent];
            if (p.FirstChild < 0)
            {
                p.FirstChild = idx;
                p.LastChild = idx;
            }
            else
            {
                ui.Nodes[p.LastChild].NextSibling = idx;
                p.LastChild = idx;
            }

            p.ChildCount++;
        }

        return idx;
    }

    private static void StageText(ref UiContext ui, int nodeIdx, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return;
        }

        LocalizationTable* loc = ui.ActiveLocalization;
        if (loc != null && loc->IsValid && IsLocRefChars(text))
        {
            int rawBytesNeeded = Encoding.UTF8.GetByteCount(text);
            if (rawBytesNeeded <= 0)
            {
                return;
            }

            const int StackLocKeyBytes = 512;
            if (rawBytesNeeded <= StackLocKeyBytes)
            {
                byte* keyScratch = stackalloc byte[StackLocKeyBytes];
                int written = Encoding.UTF8.GetBytes(text, new Span<byte>(keyScratch, rawBytesNeeded));
                LocalizationSystem.ResolveTextUtf8(in *loc, new ReadOnlySpan<byte>(keyScratch, written), out ReadOnlySpan<byte> resolved);
                StageUtf8Bytes(ref ui, nodeIdx, resolved);
            }
            else
            {
                nuint allocSize = (nuint)rawBytesNeeded;
                byte* keyScratch = (byte*)NativeMemoryTracker.AlignedAlloc(allocSize, 64);
                try
                {
                    int written = Encoding.UTF8.GetBytes(text, new Span<byte>(keyScratch, rawBytesNeeded));
                    LocalizationSystem.ResolveTextUtf8(in *loc, new ReadOnlySpan<byte>(keyScratch, written), out ReadOnlySpan<byte> resolved);
                    StageUtf8Bytes(ref ui, nodeIdx, resolved);
                }
                finally
                {
                    NativeMemoryTracker.AlignedFree(keyScratch, allocSize);
                }
            }

            return;
        }

        int bytesNeeded = Encoding.UTF8.GetByteCount(text);
        if (bytesNeeded <= 0 || ui.FrameTextUsed + bytesNeeded > ui.FrameTextCapacity)
        {
            return;
        }

        int offset = ui.FrameTextUsed;
        int encoded = Encoding.UTF8.GetBytes(text, new Span<byte>(ui.FrameTextBytes + offset, bytesNeeded));
        ui.FrameTextUsed += encoded;
        ui.Nodes[nodeIdx].TextOffset = offset;
        ui.Nodes[nodeIdx].TextByteLength = encoded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLocRefChars(ReadOnlySpan<char> text)
    {
        return text.Length >= 5 &&
            text[0] == '@' &&
            text[1] == 'l' &&
            text[2] == 'o' &&
            text[3] == 'c' &&
            text[4] == ':';
    }

    private static void StageUtf8Bytes(ref UiContext ui, int nodeIdx, ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || ui.FrameTextUsed + utf8.Length > ui.FrameTextCapacity)
        {
            return;
        }

        int offset = ui.FrameTextUsed;
        utf8.CopyTo(new Span<byte>(ui.FrameTextBytes + offset, utf8.Length));
        ui.FrameTextUsed += utf8.Length;
        ui.Nodes[nodeIdx].TextOffset = offset;
        ui.Nodes[nodeIdx].TextByteLength = utf8.Length;
    }

    private static void StageUtf8WithImeComposition(
        ref UiContext ui,
        int nodeIdx,
        ReadOnlySpan<byte> beforeCaret,
        ReadOnlySpan<byte> imeComposition,
        ReadOnlySpan<byte> afterCaret,
        short imeCursorChars,
        short imeSelectionLengthChars)
    {
        int totalLen = beforeCaret.Length + imeComposition.Length + afterCaret.Length;
        if (totalLen <= 0 || ui.FrameTextUsed + totalLen > ui.FrameTextCapacity)
        {
            StageUtf8Bytes(ref ui, nodeIdx, beforeCaret);
            return;
        }

        int offset = ui.FrameTextUsed;
        byte* dst = ui.FrameTextBytes + offset;
        if (!beforeCaret.IsEmpty)
        {
            beforeCaret.CopyTo(new Span<byte>(dst, beforeCaret.Length));
        }

        if (!imeComposition.IsEmpty)
        {
            imeComposition.CopyTo(new Span<byte>(dst + beforeCaret.Length, imeComposition.Length));
        }

        if (!afterCaret.IsEmpty)
        {
            afterCaret.CopyTo(new Span<byte>(dst + beforeCaret.Length + imeComposition.Length, afterCaret.Length));
        }

        ui.FrameTextUsed += totalLen;
        ref UiNodeData node = ref ui.Nodes[nodeIdx];
        node.TextOffset = offset;
        node.TextByteLength = totalLen;
        node.ImeStartByte = beforeCaret.Length;
        node.ImeByteLength = imeComposition.Length;
        node.ImeCursorChars = imeCursorChars;
        node.ImeSelectionLengthChars = imeSelectionLengthChars;
    }

    private static void MeasureNodeTextIntrinsic(ref UiContext ui, int nodeIdx, in AssetRegistry assets)
    {
        ref UiNodeData n = ref ui.Nodes[nodeIdx];
        if (n.TextByteLength <= 0)
        {
            return;
        }

        FontHandle fh = n.Style.Font.IsValid ? n.Style.Font : ui.DefaultFont;
        FontAssetData* font = AssetSystem.TryGetFont(in assets, fh);
        if (font == null)
        {
            return;
        }

        float scale = float.IsFinite(n.Style.FontScale) && n.Style.FontScale > 1e-4f ? n.Style.FontScale : 0.45f;
        float lineSp = float.IsFinite(n.Style.LineSpacing) && n.Style.LineSpacing > 0f ? n.Style.LineSpacing : 1.15f;
        bool wantsWrap = n.Style.WrapText != 0 || n.Style.Multiline != 0 || n.Style.MaxLines > 1;
        float extraLeft = n.Kind == UiNodeKind.Toggle ? 28f : 0f;
        float fixedInnerW = n.Style.Width.Mode == UiSizingMode.Fixed
            ? DetMath.Max(1f, n.Style.Width.Value - n.Style.Padding.Left - n.Style.Padding.Right - extraLeft)
            : 0f;
        float fixedInnerH = n.Style.Height.Mode == UiSizingMode.Fixed
            ? DetMath.Max(1f, n.Style.Height.Value - n.Style.Padding.Bottom - n.Style.Padding.Top)
            : 0f;

        ReadOnlySpan<byte> utf8 = new ReadOnlySpan<byte>(ui.FrameTextBytes + n.TextOffset, n.TextByteLength);
        if ((n.Style.TextAutoSize == TextAutoSizeMode.ShrinkToFit || n.Style.TextAutoSize == TextAutoSizeMode.BestFit) &&
            (fixedInnerW > 0f || fixedInnerH > 0f))
        {
            int maxL = n.Style.MaxLines > 0 ? n.Style.MaxLines : (!wantsWrap ? 1 : 0);
            scale = TextLayoutSystem.ComputeAutoFitScale(
                utf8,
                in *font,
                scale,
                n.Style.TextAutoSize,
                fixedInnerW,
                fixedInnerH,
                n.Style.MinFontScale,
                n.Style.MaxFontScale,
                maxL,
                letterSpacing: 0f,
                lineSpacing: lineSp,
                richTextEnabled: n.Style.RichTextEnabled != 0,
                allowWrap: wantsWrap);
        }

        float maxW = wantsWrap ? fixedInnerW : 0f;
        TextMeasureResult res = TextLayoutSystem.MeasureTextUtf8(
            utf8,
            in *font,
            scale,
            maxWidth: maxW,
            letterSpacing: 0f,
            lineSpacing: lineSp,
            richTextEnabled: n.Style.RichTextEnabled != 0);

        n.IntrinsicSize = new Vec2(
            res.Size.X + n.Style.Padding.Left + n.Style.Padding.Right,
            res.Size.Y + n.Style.Padding.Bottom + n.Style.Padding.Top);
    }

    private static void MeasureSubtree(ref UiContext ui, int nodeIdx)
    {
        ref UiNodeData n = ref ui.Nodes[nodeIdx];
        int child = n.FirstChild;
        while (child >= 0)
        {
            MeasureSubtree(ref ui, child);
            child = ui.Nodes[child].NextSibling;
        }

        float padH = n.Style.Padding.Left + n.Style.Padding.Right;
        float padV = n.Style.Padding.Bottom + n.Style.Padding.Top;
        float flowW = 0f;
        float flowH = 0f;
        int flowCount = 0;

        if (n.Style.Direction == UiLayoutDirection.Grid)
        {
            float availW = n.Style.Width.Mode == UiSizingMode.Fixed
                ? DetMath.Max(1f, n.Style.Width.Value - padH)
                : ui.ViewportWidth;
            float rowW = 0f;
            float rowH = 0f;
            float totalW = 0f;
            float totalH = 0f;
            float crossGap = n.Style.CrossGap > 0f ? n.Style.CrossGap : n.Style.Gap;

            child = n.FirstChild;
            while (child >= 0)
            {
                ref readonly UiNodeData c = ref ui.Nodes[child];
                if (c.Style.Anchor == UiAnchor.None)
                {
                    float cw = c.IntrinsicSize.X;
                    float ch = c.IntrinsicSize.Y;
                    if (rowW > 0f && rowW + n.Style.Gap + cw > availW)
                    {
                        totalW = DetMath.Max(totalW, rowW);
                        totalH += rowH + crossGap;
                        rowW = cw;
                        rowH = ch;
                    }
                    else
                    {
                        rowW = rowW > 0f ? rowW + n.Style.Gap + cw : cw;
                        rowH = DetMath.Max(rowH, ch);
                    }
                }

                child = c.NextSibling;
            }

            totalW = DetMath.Max(totalW, rowW);
            totalH += rowH;
            flowW = totalW;
            flowH = totalH;
        }
        else
        {
            child = n.FirstChild;
            while (child >= 0)
            {
                ref readonly UiNodeData c = ref ui.Nodes[child];
                if (c.Style.Anchor == UiAnchor.None)
                {
                    float cw = c.IntrinsicSize.X;
                    float ch = c.IntrinsicSize.Y;
                    if (n.Style.Direction == UiLayoutDirection.Row)
                    {
                        flowW += cw;
                        flowH = DetMath.Max(flowH, ch);
                    }
                    else if (n.Style.Direction == UiLayoutDirection.Column)
                    {
                        flowW = DetMath.Max(flowW, cw);
                        flowH += ch;
                    }
                    else
                    {
                        flowW = DetMath.Max(flowW, cw);
                        flowH = DetMath.Max(flowH, ch);
                    }

                    flowCount++;
                }

                child = c.NextSibling;
            }

            if (flowCount > 1)
            {
                float gaps = (flowCount - 1) * n.Style.Gap;
                if (n.Style.Direction == UiLayoutDirection.Row)
                {
                    flowW += gaps;
                }
                else if (n.Style.Direction == UiLayoutDirection.Column)
                {
                    flowH += gaps;
                }
            }
        }

        float contentW = DetMath.Max(n.IntrinsicSize.X, flowW + padH);
        float contentH = DetMath.Max(n.IntrinsicSize.Y, flowH + padV);

        float resolvedW = n.Style.Width.Mode switch
        {
            UiSizingMode.Fixed => n.Style.Width.Value,
            UiSizingMode.Fit => DetMath.Max(n.Style.Width.Value, contentW),
            _ => contentW,
        };
        float resolvedH = n.Style.Height.Mode switch
        {
            UiSizingMode.Fixed => n.Style.Height.Value,
            UiSizingMode.Fit => DetMath.Max(n.Style.Height.Value, contentH),
            _ => contentH,
        };

        // Preserve full content height separately on ScrollArea for scroll clamping without breaking parent Fit sizing
        if (n.Kind == UiNodeKind.ScrollArea)
        {
            n.ContentHeight = contentH;
        }

        n.IntrinsicSize = new Vec2(resolvedW, resolvedH);
    }

    private static void LayoutSubtree(ref UiContext ui, int nodeIdx, ref int zCounter, bool hasParentClip, Vec4 parentClip)
    {
        ref UiNodeData n = ref ui.Nodes[nodeIdx];
        n.ZOrder = zCounter++;
        n.HasResolvedClip = (byte)(hasParentClip ? 1 : 0);
        n.ResolvedClip = parentClip;

        Vec4 innerRect = new Vec4(
            n.ResolvedRect.X + n.Style.Padding.Left,
            n.ResolvedRect.Y + n.Style.Padding.Bottom,
            DetMath.Max(0f, n.ResolvedRect.Z - n.Style.Padding.Left - n.Style.Padding.Right),
            DetMath.Max(0f, n.ResolvedRect.W - n.Style.Padding.Bottom - n.Style.Padding.Top));

        bool childHasClip = hasParentClip;
        Vec4 childClip = parentClip;
        if (n.Style.ClipChildren != 0)
        {
            childClip = hasParentClip ? IntersectRect(in parentClip, in innerRect) : innerRect;
            childHasClip = true;
        }

        float scrollOffsetY = 0f;
        if (n.Kind == UiNodeKind.ScrollArea && ui.WidgetStates.TryGet(n.Id.Value, out UiWidgetState scrollSt))
        {
            float maxScroll = DetMath.Max(0f, n.ContentHeight - n.ResolvedRect.W);
            scrollOffsetY = DetMath.Clamp(scrollSt.ScrollY, 0f, maxScroll);
        }

        // First compute flow totals for Grow & JustifyContent
        int flowCount = 0;
        float fixedMainTotal = 0f;
        float growWeightTotal = 0f;
        bool isRow = n.Style.Direction == UiLayoutDirection.Row;
        bool isCol = n.Style.Direction == UiLayoutDirection.Column;

        int child = n.FirstChild;
        while (child >= 0)
        {
            ref UiNodeData c = ref ui.Nodes[child];
            if (c.Style.Anchor == UiAnchor.None && (isRow || isCol))
            {
                flowCount++;
                UiSize mainSz = isRow ? c.Style.Width : c.Style.Height;
                float parentMain = isRow ? innerRect.Z : innerRect.W;
                if (mainSz.Mode == UiSizingMode.Grow)
                {
                    growWeightTotal += mainSz.Value > 0f ? mainSz.Value : 1f;
                }
                else if (mainSz.Mode == UiSizingMode.Percent)
                {
                    fixedMainTotal += parentMain * DetMath.Clamp(mainSz.Value, 0f, 1f);
                }
                else if (mainSz.Mode == UiSizingMode.Fixed)
                {
                    fixedMainTotal += mainSz.Value;
                }
                else
                {
                    fixedMainTotal += isRow ? c.IntrinsicSize.X : c.IntrinsicSize.Y;
                }
            }

            child = c.NextSibling;
        }

        float totalGap = flowCount > 1 ? (flowCount - 1) * n.Style.Gap : 0f;
        float mainAvail = isRow ? innerRect.Z : innerRect.W;
        float remainingMain = DetMath.Max(0f, mainAvail - fixedMainTotal - totalGap);
        float extraGap = 0f;
        float mainCursor = 0f;

        if (growWeightTotal <= 0f && flowCount > 0)
        {
            if (n.Style.JustifyContent == UiJustify.Center)
            {
                mainCursor = remainingMain * 0.5f;
            }
            else if (n.Style.JustifyContent == UiJustify.End)
            {
                mainCursor = remainingMain;
            }
            else if (n.Style.JustifyContent == UiJustify.SpaceBetween && flowCount > 1)
            {
                extraGap = remainingMain / (flowCount - 1);
            }
        }

        float gridX = 0f;
        float gridY = 0f;
        float gridRowH = 0f;
        float crossGap = n.Style.CrossGap > 0f ? n.Style.CrossGap : n.Style.Gap;

        child = n.FirstChild;
        while (child >= 0)
        {
            ref UiNodeData c = ref ui.Nodes[child];
            bool isFlowChild = c.Style.Anchor == UiAnchor.None;
            float cw = ResolveAxisSize(
                c.Style.Width,
                c.IntrinsicSize.X,
                innerRect.Z,
                (isFlowChild && isRow) ? remainingMain : innerRect.Z,
                (isFlowChild && isRow) ? growWeightTotal : 0f,
                !isRow && n.Style.AlignItems == UiAlign.Stretch);
            float ch = ResolveAxisSize(
                c.Style.Height,
                c.IntrinsicSize.Y,
                innerRect.W,
                (isFlowChild && isCol) ? remainingMain : innerRect.W,
                (isFlowChild && isCol) ? growWeightTotal : 0f,
                !isCol && n.Style.AlignItems == UiAlign.Stretch);

            float cx;
            float cy;
            if (c.Style.Anchor != UiAnchor.None)
            {
                ResolveAnchoredPos(in innerRect, c.Style.Anchor, c.Style.AnchorOffset, cw, ch, out cx, out cy);
            }
            else if (isRow)
            {
                cx = innerRect.X + mainCursor;
                cy = n.Style.AlignItems switch
                {
                    UiAlign.Center => innerRect.Y + (innerRect.W - ch) * 0.5f,
                    UiAlign.End => innerRect.Y,
                    _ => innerRect.Y + innerRect.W - ch, // Top-aligned start in Y-up UI
                };
                mainCursor += cw + n.Style.Gap + extraGap;
            }
            else if (isCol)
            {
                cx = n.Style.AlignItems switch
                {
                    UiAlign.Center => innerRect.X + (innerRect.Z - cw) * 0.5f,
                    UiAlign.End => innerRect.X + innerRect.Z - cw,
                    _ => innerRect.X,
                };
                // Flow top-to-bottom from top of innerRect, shifted up by scrollOffsetY
                cy = innerRect.Y + innerRect.W - mainCursor - ch + scrollOffsetY;
                mainCursor += ch + n.Style.Gap + extraGap;
            }
            else if (n.Style.Direction == UiLayoutDirection.Grid)
            {
                if (gridX > 0f && gridX + n.Style.Gap + cw > innerRect.Z)
                {
                    gridX = 0f;
                    gridY += gridRowH + crossGap;
                    gridRowH = 0f;
                }

                cx = innerRect.X + gridX;
                cy = innerRect.Y + innerRect.W - gridY - ch + scrollOffsetY;
                gridX += cw + n.Style.Gap;
                gridRowH = DetMath.Max(gridRowH, ch);
            }
            else // Overlay
            {
                cx = n.Style.AlignItems switch
                {
                    UiAlign.Center => innerRect.X + (innerRect.Z - cw) * 0.5f,
                    UiAlign.End => innerRect.X + innerRect.Z - cw,
                    _ => innerRect.X,
                };
                cy = innerRect.Y + innerRect.W - ch;
            }

            c.ResolvedRect = new Vec4(cx, cy, cw, ch);
            LayoutSubtree(ref ui, child, ref zCounter, childHasClip, childClip);
            child = c.NextSibling;
        }
    }

    private static float ResolveAxisSize(UiSize sz, float intrinsic, float parentInner, float remainingMain, float totalWeight, bool stretchCross)
    {
        return sz.Mode switch
        {
            UiSizingMode.Fixed => sz.Value,
            UiSizingMode.Percent => parentInner * DetMath.Clamp(sz.Value, 0f, 1f),
            UiSizingMode.Grow => totalWeight > 0f ? remainingMain * ((sz.Value > 0f ? sz.Value : 1f) / totalWeight) : parentInner,
            _ => stretchCross ? DetMath.Max(intrinsic, parentInner) : intrinsic,
        };
    }

    private static void ResolveAnchoredPos(in Vec4 parent, UiAnchor anchor, Vec2 offset, float w, float h, out float x, out float y)
    {
        x = anchor switch
        {
            UiAnchor.TopCenter or UiAnchor.Center or UiAnchor.BottomCenter => parent.X + (parent.Z - w) * 0.5f,
            UiAnchor.TopRight or UiAnchor.MiddleRight or UiAnchor.BottomRight => parent.X + parent.Z - w,
            _ => parent.X,
        };
        y = anchor switch
        {
            UiAnchor.TopLeft or UiAnchor.TopCenter or UiAnchor.TopRight => parent.Y + parent.W - h,
            UiAnchor.MiddleLeft or UiAnchor.Center or UiAnchor.MiddleRight => parent.Y + (parent.W - h) * 0.5f,
            _ => parent.Y,
        };
        x += offset.X;
        y += offset.Y;
    }

    private static void ProcessFocusNavigation(ref UiContext ui, in InputState input)
    {
        // Validate current focus still exists this frame
        int focusedNode = -1;
        int firstFocusable = -1;
        for (int i = 1; i < ui.NodeCount; i++)
        {
            if (ui.Nodes[i].Focusable == 0)
            {
                continue;
            }

            if (firstFocusable < 0)
            {
                firstFocusable = i;
            }

            if (ui.FocusedId.IsValid && ui.Nodes[i].Id == ui.FocusedId)
            {
                focusedNode = i;
            }
        }

        if (firstFocusable < 0)
        {
            ui.FocusedId = StringId.Empty;
            return;
        }

        if (ui.FocusedId.IsValid && focusedNode < 0)
        {
            ui.FocusedId = StringId.Empty;
        }

        bool activeTextInput = focusedNode >= 0 && ui.Nodes[focusedNode].Kind == UiNodeKind.TextInput;
        bool activeSlider = focusedNode >= 0 && ui.Nodes[focusedNode].Kind == UiNodeKind.Slider;

        // Tab / Shift+Tab linear cycling (suppressed while active TextInput has live IME composition so IME candidate Tab works)
        if (input.IsKeyPressed(KeyCode.Tab))
        {
            if (activeTextInput && input.SuppressEditingKeysForIme)
            {
                ui.ConsumedKeyboard = 1;
                return;
            }

            bool reverse = input.IsKeyDown(KeyCode.LeftShift) || input.IsKeyDown(KeyCode.RightShift);
            int nextIdx = FindLinearFocusable(in ui, focusedNode, reverse ? -1 : 1);
            if (nextIdx >= 0)
            {
                ApplyFocusAndScrollIntoView(ref ui, nextIdx);
                ui.ConsumedKeyboard = 1;
            }

            return;
        }

        if (activeTextInput)
        {
            return;
        }

        Vec2 navDir = Vec2.Zero;
        if (input.IsKeyPressed(KeyCode.Up) || input.IsGamepadButtonPressed(GamepadButton.DPadUp))
        {
            navDir = new Vec2(0f, 1f);
        }
        else if (input.IsKeyPressed(KeyCode.Down) || input.IsGamepadButtonPressed(GamepadButton.DPadDown))
        {
            navDir = new Vec2(0f, -1f);
        }
        else if (!activeSlider && (input.IsKeyPressed(KeyCode.Left) || input.IsGamepadButtonPressed(GamepadButton.DPadLeft)))
        {
            navDir = new Vec2(-1f, 0f);
        }
        else if (!activeSlider && (input.IsKeyPressed(KeyCode.Right) || input.IsGamepadButtonPressed(GamepadButton.DPadRight)))
        {
            navDir = new Vec2(1f, 0f);
        }
        else
        {
            // Left stick discrete navigation with repeat cooldown
            Vec2 lStick = input.GetGamepadLeftStick(0, FocusNavDeadzone);
            if (lStick.X * lStick.X + lStick.Y * lStick.Y > 0.01f)
            {
                ui.NavRepeatTimer -= ui.DeltaTime;
                if (ui.NavRepeatTimer <= 0f)
                {
                    if (DetMath.Abs(lStick.X) > DetMath.Abs(lStick.Y))
                    {
                        if (!activeSlider)
                        {
                            navDir = new Vec2(lStick.X > 0f ? 1f : -1f, 0f);
                        }
                    }
                    else
                    {
                        navDir = new Vec2(0f, lStick.Y > 0f ? 1f : -1f);
                    }

                    ui.NavRepeatTimer = 0.22f;
                }
            }
            else
            {
                ui.NavRepeatTimer = 0f;
            }
        }

        if (navDir.X * navDir.X + navDir.Y * navDir.Y <= 0f)
        {
            return;
        }

        ui.FocusNavActive = 1;
        ui.ConsumedKeyboard = 1;
        if (focusedNode < 0)
        {
            ApplyFocusAndScrollIntoView(ref ui, firstFocusable);
            return;
        }

        int bestIdx = FindSpatialFocusable(in ui, focusedNode, navDir);
        if (bestIdx >= 0)
        {
            ApplyFocusAndScrollIntoView(ref ui, bestIdx);
        }
    }

    private static int FindLinearFocusable(in UiContext ui, int currentIdx, int step)
    {
        if (currentIdx < 0)
        {
            for (int i = 1; i < ui.NodeCount; i++)
            {
                if (ui.Nodes[i].Focusable != 0)
                {
                    return i;
                }
            }

            return -1;
        }

        int idx = currentIdx;
        for (int tries = 0; tries < ui.NodeCount; tries++)
        {
            idx += step;
            if (idx >= ui.NodeCount)
            {
                idx = 1;
            }
            else if (idx < 1)
            {
                idx = ui.NodeCount - 1;
            }

            if (ui.Nodes[idx].Focusable != 0)
            {
                return idx;
            }
        }

        return currentIdx;
    }

    private static int FindSpatialFocusable(in UiContext ui, int currentIdx, Vec2 dir)
    {
        Vec4 curR = ui.Nodes[currentIdx].ResolvedRect;
        Vec2 curC = new Vec2(curR.X + curR.Z * 0.5f, curR.Y + curR.W * 0.5f);

        int bestIdx = -1;
        float bestScore = float.MaxValue;
        for (int i = 1; i < ui.NodeCount; i++)
        {
            if (i == currentIdx || ui.Nodes[i].Focusable == 0)
            {
                continue;
            }

            Vec4 r = ui.Nodes[i].ResolvedRect;
            Vec2 c = new Vec2(r.X + r.Z * 0.5f, r.Y + r.W * 0.5f);
            Vec2 d = c - curC;
            float along = d.X * dir.X + d.Y * dir.Y;
            if (along <= 1f)
            {
                continue;
            }

            float perp = DetMath.Abs(d.X * dir.Y - d.Y * dir.X);
            float score = along + perp * 2.5f;
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private static void ApplyFocusAndScrollIntoView(ref UiContext ui, int nodeIdx)
    {
        ui.FocusedId = ui.Nodes[nodeIdx].Id;
        int scrollNode = ui.Nodes[nodeIdx].ScrollOwnerNode;
        if (scrollNode > 0 && ui.WidgetStates.TryGet(ui.Nodes[scrollNode].Id.Value, out UiWidgetState scrollSt))
        {
            ref readonly UiNodeData sn = ref ui.Nodes[scrollNode];
            Vec4 viewR = sn.ResolvedRect;
            Vec4 innerRect = new Vec4(
                viewR.X + sn.Style.Padding.Left,
                viewR.Y + sn.Style.Padding.Bottom,
                DetMath.Max(0f, viewR.Z - sn.Style.Padding.Left - sn.Style.Padding.Right),
                DetMath.Max(0f, viewR.W - sn.Style.Padding.Bottom - sn.Style.Padding.Top));
            Vec4 itemR = ui.Nodes[nodeIdx].ResolvedRect;
            float scrollY = scrollSt.ScrollY;

            // If item is below the padded scroll viewport bottom, scroll down (+scrollY)
            if (itemR.Y < innerRect.Y)
            {
                scrollY += (innerRect.Y - itemR.Y);
            }
            // If item is above the padded scroll viewport top, scroll up (-scrollY)
            else if (itemR.Y + itemR.W > innerRect.Y + innerRect.W)
            {
                scrollY -= ((itemR.Y + itemR.W) - (innerRect.Y + innerRect.W));
            }

            float maxScroll = DetMath.Max(0f, scrollSt.ContentHeight - viewR.W);
            scrollSt.ScrollY = DetMath.Clamp(scrollY, 0f, maxScroll);
            ui.WidgetStates.Set(sn.Id.Value, scrollSt);
        }
    }

    private static ColorF ResolveBackgroundColor(in UiNodeData n)
    {
        if (n.Style.Disabled != 0)
        {
            return n.Style.DisabledColor;
        }

        if (n.IsPressed != 0 && n.Style.PressedColor.A > 0.002f)
        {
            return n.Style.PressedColor;
        }

        if ((n.IsHovered != 0 || (n.IsFocused != 0)) && n.Style.HoverColor.A > 0.002f)
        {
            return n.Style.HoverColor;
        }

        return n.Style.BackgroundColor;
    }

    private static void EmitPooledSprite(
        ref UiContext ui,
        ref EngineWorld world,
        SceneId scene,
        ref int poolCursor,
        in Vec4 rect,
        byte hasClip,
        in Vec4 clipRect,
        in SpriteRegionData region,
        ColorF color,
        short overlayOrder,
        float sliceScale = 1f,
        ShaderHandle customShader = default,
        Vec4 shaderParams = default,
        SpriteBlendMode blendMode = SpriteBlendMode.AlphaBlend)
    {
        if (poolCursor >= ui.PoolSpriteCapacity)
        {
            return;
        }

        int slot = poolCursor++;
        EntityId ent = EntityId.Invalid;
        SpriteHandle sh = SpriteHandle.Invalid;
        SpriteData* sp = null;
        if (slot < ui.PoolSpriteAllocated)
        {
            ent = ui.PoolSpriteEntities[slot];
            sh = ui.PoolSpriteHandles[slot];
            if (EntitySystem.IsAlive(in world.Entities, ent) && TransformSystem.GetDenseIndex(in world.Transforms, ent) >= 0)
            {
                sp = RenderComponentSystem.TryGetSprite(in world.RenderComponents, sh);
            }
        }

        if (sp == null)
        {
            if (EntitySystem.IsAlive(in world.Entities, ent))
            {
                EngineWorldSystem.DestroyEntity(ref world, ent);
            }
            else if (sh.IsValid)
            {
                RenderComponentSystem.RemoveSprite(ref world.RenderComponents, sh);
            }

            ent = EntitySystem.Spawn(ref world.Entities, scene);
            TransformSystem.Add(ref world.Transforms, ent, new Vec3(rect.X, rect.Y, 0f));
            sh = RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = ent,
                OwnerScene = scene,
                Texture = ui.WhiteTexture,
                Size = new Vec2(rect.Z, rect.W),
                Pivot = Vec2.Zero,
                Color = color,
                LayerMask = ui.UiLayerMask,
                OverlayOrder = overlayOrder,
                DepthTest = 0,
                Visible = 1,
            });
            ui.PoolSpriteEntities[slot] = ent;
            ui.PoolSpriteHandles[slot] = sh;
            if (slot >= ui.PoolSpriteAllocated)
            {
                ui.PoolSpriteAllocated = slot + 1;
            }

            sp = RenderComponentSystem.TryGetSprite(in world.RenderComponents, sh);
            if (sp == null)
            {
                return;
            }
        }
        else
        {
            TransformSystem.SetLocalPosition(ref world.Transforms, ent, new Vec3(rect.X, rect.Y, 0f));
        }

        sp->Size = new Vec2(rect.Z, rect.W);
        sp->Pivot = Vec2.Zero;
        sp->Color = color;
        sp->LayerMask = ui.UiLayerMask;
        sp->OverlayOrder = overlayOrder;
        sp->DepthTest = 0;
        sp->HasClipRect = hasClip;
        sp->ClipRect = clipRect;
        sp->Visible = 1;

        SpriteBlendMode safeBlend = (byte)blendMode <= (byte)SpriteBlendMode.Additive
            ? blendMode
            : SpriteBlendMode.AlphaBlend;
        sp->CustomShader = customShader;
        sp->CustomParams = customShader.IsValid || safeBlend == SpriteBlendMode.AlphaCutout
            ? shaderParams
            : default;
        sp->BlendMode = safeBlend;

        if (region.Valid != 0)
        {
            sp->Texture = region.AtlasTexture;
            sp->UvRect = region.UvRect;
            sp->SliceBorders = region.SliceBorders;
            sp->SourcePixelSize = region.PixelSize;
            sp->SliceScale = (float.IsFinite(sliceScale) && sliceScale > 0f) ? sliceScale : 1f;
            bool sliced =
                (float.IsFinite(region.SliceBorders.X) && region.SliceBorders.X > 0f) ||
                (float.IsFinite(region.SliceBorders.Y) && region.SliceBorders.Y > 0f) ||
                (float.IsFinite(region.SliceBorders.Z) && region.SliceBorders.Z > 0f) ||
                (float.IsFinite(region.SliceBorders.W) && region.SliceBorders.W > 0f);
            sp->DrawMode = sliced ? SpriteDrawMode.Sliced : SpriteDrawMode.Simple;
        }
        else
        {
            sp->Texture = ui.WhiteTexture;
            sp->UvRect = new Vec4(0f, 0f, 1f, 1f);
            sp->SliceBorders = default;
            sp->SourcePixelSize = default;
            sp->SliceScale = 1f;
            sp->DrawMode = SpriteDrawMode.Simple;
        }
    }

    private static void EmitPooledText(
        ref UiContext ui,
        ref EngineWorld world,
        SceneId scene,
        ref int poolCursor,
        Vec3 pos,
        FontHandle font,
        ReadOnlySpan<byte> utf8,
        in UiStyle style,
        ColorF color,
        float maxWidth,
        float maxHeight,
        int maxLines,
        byte hasClip,
        in Vec4 clipRect,
        short overlayOrder)
    {
        if (poolCursor >= ui.PoolTextCapacity)
        {
            return;
        }

        int slot = poolCursor++;
        EntityId ent = EntityId.Invalid;
        TextHandle th = TextHandle.Invalid;
        TextData* td = null;
        if (slot < ui.PoolTextAllocated)
        {
            ent = ui.PoolTextEntities[slot];
            th = ui.PoolTextHandles[slot];
            if (EntitySystem.IsAlive(in world.Entities, ent) && TransformSystem.GetDenseIndex(in world.Transforms, ent) >= 0)
            {
                td = RenderComponentSystem.TryGetText(in world.RenderComponents, th);
            }
        }

        if (td == null)
        {
            if (EntitySystem.IsAlive(in world.Entities, ent))
            {
                EngineWorldSystem.DestroyEntity(ref world, ent);
            }
            else if (th.IsValid)
            {
                RenderComponentSystem.RemoveText(ref world.RenderComponents, th);
            }

            ent = EntitySystem.Spawn(ref world.Entities, scene);
            TransformSystem.Add(ref world.Transforms, ent, pos);
            TextData init = RenderComponentSystem.DefaultHudText(ent, font, ReadOnlySpan<char>.Empty, scene);
            init.LayerMask = ui.UiLayerMask;
            init.AnimFlags = TextAnimFlags.None;
            init.ShadowColor = ColorF.Transparent;
            init.OutlineWidth = 0.06f;
            th = RenderComponentSystem.AddText(ref world.RenderComponents, in init);
            ui.PoolTextEntities[slot] = ent;
            ui.PoolTextHandles[slot] = th;
            if (slot >= ui.PoolTextAllocated)
            {
                ui.PoolTextAllocated = slot + 1;
            }
        }
        else
        {
            TransformSystem.SetLocalPosition(ref world.Transforms, ent, pos);
        }

        RenderComponentSystem.SetTextUtf8(ref world.RenderComponents, th, utf8);
        td = RenderComponentSystem.TryGetText(in world.RenderComponents, th);
        if (td == null)
        {
            return;
        }

        td->Font = font;
        td->FontScale = float.IsFinite(style.FontScale) && style.FontScale > 1e-4f ? style.FontScale : 0.45f;
        td->LineSpacing = float.IsFinite(style.LineSpacing) && style.LineSpacing > 0f ? style.LineSpacing : 1.15f;
        td->MaxWidth = float.IsFinite(maxWidth) && maxWidth > 0f ? maxWidth : 0f;
        td->MaxHeight = float.IsFinite(maxHeight) && maxHeight > 0f ? maxHeight : 0f;
        td->MinFontScale = float.IsFinite(style.MinFontScale) && style.MinFontScale > 0f ? style.MinFontScale : 0f;
        td->MaxFontScale = float.IsFinite(style.MaxFontScale) && style.MaxFontScale > 0f ? style.MaxFontScale : 0f;
        td->MaxLines = maxLines > 0 ? maxLines : 0;
        td->AutoSizeMode = (byte)style.TextAutoSize <= (byte)TextAutoSizeMode.BestFit
            ? style.TextAutoSize
            : TextAutoSizeMode.None;
        td->OverflowMode = (byte)style.TextOverflow <= (byte)TextOverflowMode.Ellipsis
            ? style.TextOverflow
            : TextOverflowMode.Overflow;
        td->AlignH = style.TextAlignH;
        td->AlignV = style.TextAlignV;
        td->Color = color;
        td->SecondaryColor = color;
        td->RichTextEnabled = style.RichTextEnabled;
        td->LayerMask = ui.UiLayerMask;
        td->OverlayOrder = overlayOrder;
        td->HasClipRect = hasClip;
        td->ClipRect = clipRect;
        td->CustomShader = style.TextCustomShader;
        td->CustomParams = style.TextCustomShader.IsValid ? style.ShaderParams : default;
        td->Visible = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PointInClippedRect(Vec2 pt, in Vec4 rect, bool hasClip, in Vec4 clip)
    {
        if (pt.X < rect.X || pt.X > rect.X + rect.Z || pt.Y < rect.Y || pt.Y > rect.Y + rect.W)
        {
            return false;
        }

        if (hasClip)
        {
            if (pt.X < clip.X || pt.X > clip.X + clip.Z || pt.Y < clip.Y || pt.Y > clip.Y + clip.W)
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vec4 IntersectRect(in Vec4 a, in Vec4 b)
    {
        float x0 = DetMath.Max(a.X, b.X);
        float y0 = DetMath.Max(a.Y, b.Y);
        float x1 = DetMath.Min(a.X + a.Z, b.X + b.Z);
        float y1 = DetMath.Min(a.Y + a.W, b.Y + b.W);
        return new Vec4(x0, y0, DetMath.Max(0f, x1 - x0), DetMath.Max(0f, y1 - y0));
    }

    private static void EvictStaleWidgetStates(ref UiContext ui, ulong minStaleAge)
    {
        for (int i = 0; i < ui.WidgetStates.Capacity; i++)
        {
            if (ui.WidgetStates.States[i] != 1)
            {
                continue;
            }

            ref readonly UiWidgetState st = ref ui.WidgetStates.Values[i];
            if (st.LastSeenFrame + minStaleAge < ui.FrameIndex &&
                st.Id != ui.FocusedId &&
                st.Id != ui.ActiveDragId)
            {
                ui.WidgetStates.Remove(ui.WidgetStates.Keys[i]);
            }
        }
    }

    private static int ClampAndSnapUtf8Caret(in FixedString256 buf, int bytePos)
    {
        ReadOnlySpan<byte> s = buf.AsUtf8Span();
        int p = Math.Clamp(bytePos, 0, s.Length);
        while (p > 0 && p < s.Length && (s[p] & 0xC0) == 0x80)
        {
            p--;
        }

        return p;
    }

    private static int MovePrevUtf8Rune(in FixedString256 buf, int bytePos)
    {
        ReadOnlySpan<byte> s = buf.AsUtf8Span();
        int p = Math.Clamp(bytePos, 0, s.Length);
        if (p <= 0)
        {
            return 0;
        }

        p--;
        while (p > 0 && (s[p] & 0xC0) == 0x80)
        {
            p--;
        }

        return p;
    }

    private static int MoveNextUtf8Rune(in FixedString256 buf, int bytePos)
    {
        ReadOnlySpan<byte> s = buf.AsUtf8Span();
        int p = Math.Clamp(bytePos, 0, s.Length);
        if (p >= s.Length)
        {
            return s.Length;
        }

        p++;
        while (p < s.Length && (s[p] & 0xC0) == 0x80)
        {
            p++;
        }

        return p;
    }

    private static void DeleteUtf8Range(ref FixedString256 buf, int start, int count)
    {
        if (count <= 0 || start < 0 || start + count > buf.Length)
        {
            return;
        }

        int tail = buf.Length - (start + count);
        for (int i = 0; i < tail; i++)
        {
            buf.Data[start + i] = buf.Data[start + count + i];
        }

        buf.Length -= count;
    }

    private static int InsertUtf8At(ref FixedString256 buf, int pos, ReadOnlySpan<byte> insert)
    {
        int avail = FixedString256.MaxBytes - buf.Length;
        if (avail <= 0 || insert.IsEmpty)
        {
            return 0;
        }

        int len = insert.Length > avail ? avail : insert.Length;
        len = TrimUtf8SpanToCompleteRunes(insert, len);
        if (len <= 0)
        {
            return 0;
        }

        int clampedPos = ClampAndSnapUtf8Caret(in buf, pos);
        int tail = buf.Length - clampedPos;
        for (int i = tail - 1; i >= 0; i--)
        {
            buf.Data[clampedPos + len + i] = buf.Data[clampedPos + i];
        }

        for (int i = 0; i < len; i++)
        {
            buf.Data[clampedPos + i] = insert[i];
        }

        buf.Length += len;
        return len;
    }

    private static int TrimUtf8SpanToCompleteRunes(ReadOnlySpan<byte> utf8, int maxLen)
    {
        int end = maxLen < utf8.Length ? maxLen : utf8.Length;
        if (end <= 0)
        {
            return 0;
        }

        int minSearch = end > 4 ? end - 4 : 0;
        int idx = end - 1;
        while (idx >= minSearch && (utf8[idx] & 0xC0) == 0x80)
        {
            idx--;
        }

        if (idx < minSearch)
        {
            return minSearch;
        }

        byte lead = utf8[idx];
        int expected;
        if ((lead & 0x80) == 0)
        {
            expected = 1;
        }
        else if ((lead & 0xE0) == 0xC0)
        {
            expected = 2;
        }
        else if ((lead & 0xF0) == 0xE0)
        {
            expected = 3;
        }
        else if ((lead & 0xF8) == 0xF0)
        {
            expected = 4;
        }
        else
        {
            return idx;
        }

        int actual = end - idx;
        if (actual < expected)
        {
            return idx;
        }

        if (actual > expected)
        {
            return idx + expected;
        }

        return end;
    }

    private static int FilterTypedUtf8(ReadOnlySpan<byte> src, Span<byte> dst, bool allowNewlines)
    {
        int outLen = 0;
        int i = 0;
        while (i < src.Length && outLen < dst.Length)
        {
            byte b = src[i];
            if (b == (byte)'\r')
            {
                if (i + 1 < src.Length && src[i + 1] == (byte)'\n')
                {
                    i++;
                }

                if (allowNewlines)
                {
                    dst[outLen++] = (byte)'\n';
                }

                i++;
                continue;
            }

            if (b == (byte)'\n')
            {
                if (allowNewlines)
                {
                    dst[outLen++] = (byte)'\n';
                }

                i++;
                continue;
            }

            if (b < 0x20 || b == 0x7F)
            {
                i++;
                continue;
            }

            dst[outLen++] = b;
            i++;
        }

        return TrimUtf8SpanToCompleteRunes(dst, outLen);
    }

    private static int Utf8ByteOffsetForCodepointIndex(ReadOnlySpan<byte> utf8, int codepointIndex)
    {
        if (codepointIndex <= 0 || utf8.IsEmpty)
        {
            return 0;
        }

        int bytePos = 0;
        int cpCount = 0;
        while (bytePos < utf8.Length && cpCount < codepointIndex)
        {
            bytePos++;
            while (bytePos < utf8.Length && (utf8[bytePos] & 0xC0) == 0x80)
            {
                bytePos++;
            }

            cpCount++;
        }

        return bytePos;
    }

    private static void EmitMultilineUnderline(
        ref UiContext ui,
        ref EngineWorld world,
        SceneId uiScene,
        ref int spriteUsed,
        in TextCaretLayoutResult startRes,
        in TextCaretLayoutResult endRes,
        float textX,
        float textY,
        float innerX,
        float innerW,
        float thickness,
        in Vec4 boxClip,
        ColorF color,
        short overlayOrder)
    {
        SpriteRegionData solid = default;
        if (startRes.LineIndex == endRes.LineIndex)
        {
            float ulW = DetMath.Max(4f, endRes.CaretX - startRes.CaretX);
            Vec4 ulRect = new Vec4(textX + startRes.CaretX, textY + startRes.LineBottomY, ulW, thickness);
            EmitPooledSprite(
                ref ui,
                ref world,
                uiScene,
                ref spriteUsed,
                in ulRect,
                1,
                in boxClip,
                in solid,
                color,
                overlayOrder);
            return;
        }

        float firstLineW = DetMath.Max(4f, (innerX + innerW) - (textX + startRes.CaretX));
        Vec4 ulFirst = new Vec4(textX + startRes.CaretX, textY + startRes.LineBottomY, firstLineW, thickness);
        EmitPooledSprite(
            ref ui,
            ref world,
            uiScene,
            ref spriteUsed,
            in ulFirst,
            1,
            in boxClip,
            in solid,
            color,
            overlayOrder);

        float stepH = startRes.LineHeight > 1e-3f ? startRes.LineHeight : endRes.LineHeight;
        for (int line = startRes.LineIndex + 1; line < endRes.LineIndex; line++)
        {
            float midY = textY + startRes.LineBottomY - (line - startRes.LineIndex) * stepH;
            Vec4 ulMid = new Vec4(innerX, midY, DetMath.Max(4f, innerW), thickness);
            EmitPooledSprite(
                ref ui,
                ref world,
                uiScene,
                ref spriteUsed,
                in ulMid,
                1,
                in boxClip,
                in solid,
                color,
                overlayOrder);
        }

        float lastLineW = DetMath.Max(4f, (textX + endRes.CaretX) - innerX);
        Vec4 ulLast = new Vec4(innerX, textY + endRes.LineBottomY, lastLineW, thickness);
        EmitPooledSprite(
            ref ui,
            ref world,
            uiScene,
            ref spriteUsed,
            in ulLast,
            1,
            in boxClip,
            in solid,
            color,
            overlayOrder);
    }

    private static int FindLineStart(in FixedString256 buf, int bytePos)
    {
        ReadOnlySpan<byte> s = buf.AsUtf8Span();
        int p = Math.Clamp(bytePos, 0, s.Length);
        while (p > 0 && s[p - 1] != (byte)'\n')
        {
            p--;
        }

        return p;
    }

    private static int FindLineEnd(in FixedString256 buf, int bytePos)
    {
        ReadOnlySpan<byte> s = buf.AsUtf8Span();
        int lineStart = FindLineStart(in buf, bytePos);
        int p = Math.Clamp(bytePos, 0, s.Length);
        while (p < s.Length && s[p] != (byte)'\n')
        {
            p++;
        }

        if (p > lineStart && s[p - 1] == (byte)'\r')
        {
            p--;
        }

        return p;
    }

    private static int MoveCaretVerticalLine(in FixedString256 buf, int bytePos, int lineDelta)
    {
        ReadOnlySpan<byte> s = buf.AsUtf8Span();
        int p = ClampAndSnapUtf8Caret(in buf, bytePos);
        int curStart = FindLineStart(in buf, p);
        int curEnd = FindLineEnd(in buf, p);
        int effectiveP = p > curEnd ? curEnd : p;

        // Count Unicode codepoints (runes) from curStart to effectiveP so CJK & Latin columns align cleanly
        int colRunes = 0;
        int scan = curStart;
        while (scan < effectiveP)
        {
            if (s[scan] == (byte)'\r')
            {
                scan++;
                continue;
            }

            scan++;
            while (scan < effectiveP && (s[scan] & 0xC0) == 0x80)
            {
                scan++;
            }

            colRunes++;
        }

        int targetStart;
        int targetEnd;
        if (lineDelta < 0)
        {
            if (curStart <= 0)
            {
                return 0;
            }

            targetStart = FindLineStart(in buf, curStart - 1);
            targetEnd = FindLineEnd(in buf, targetStart);
        }
        else
        {
            int nlIdx = curEnd;
            while (nlIdx < s.Length && s[nlIdx] != (byte)'\n')
            {
                nlIdx++;
            }

            if (nlIdx >= s.Length)
            {
                return curEnd;
            }

            targetStart = nlIdx + 1;
            targetEnd = FindLineEnd(in buf, targetStart);
        }

        int dst = targetStart;
        int walked = 0;
        while (dst < targetEnd && walked < colRunes)
        {
            if (s[dst] == (byte)'\r')
            {
                dst++;
                continue;
            }

            dst++;
            while (dst < targetEnd && (s[dst] & 0xC0) == 0x80)
            {
                dst++;
            }

            walked++;
        }

        return dst;
    }
}
