using System;
using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Localization;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.RenderData;

namespace BringEngine.Simulation.Ui;

public enum UiLayoutDirection : byte
{
    Column = 0,  // Children flow top-to-bottom
    Row = 1,     // Children flow left-to-right
    Overlay = 2, // Children stack at container origin / anchor
    Grid = 3,    // Left-to-right wrapping grid of fixed-width cells
}

public enum UiSizingMode : byte
{
    Fit = 0,     // Shrink-wrap to children or text intrinsic size
    Fixed = 1,   // Exact pixel size
    Grow = 2,    // Expand proportionally (FlexWeight) to fill remaining parent main-axis space
    Percent = 3, // Percentage [0..1] of parent's inner size
}

public enum UiAlign : byte
{
    Start = 0,
    Center = 1,
    End = 2,
    Stretch = 3,
}

public enum UiJustify : byte
{
    Start = 0,
    Center = 1,
    End = 2,
    SpaceBetween = 3,
}

public enum UiAnchor : byte
{
    None = 0,         // Normal flex flow child
    TopLeft = 1,
    TopCenter = 2,
    TopRight = 3,
    MiddleLeft = 4,
    Center = 5,
    MiddleRight = 6,
    BottomLeft = 7,
    BottomCenter = 8,
    BottomRight = 9,
}

public enum UiNodeKind : byte
{
    Container = 0,
    ScrollArea = 1,
    Label = 2,
    Image = 3,
    Button = 4,
    Toggle = 5,
    Slider = 6,
    ProgressBar = 7,
    TextInput = 8,
}

public enum UiScaleMode : byte
{
    ConstantPixelSize = 0,  // 1:1 with window pixels (virtual = window)
    Expand = 1,             // Uniform scale keeping full reference canvas visible without cropping (min axis scale)
    MatchWidthOrHeight = 2, // Log2-blended scale between width (0) and height (1)
    Shrink = 3,             // Uniform scale filling window without extra margin (max axis scale)
}

[StructLayout(LayoutKind.Sequential)]
public struct UiSize
{
    public UiSizingMode Mode;
    public float Value; // Pixels for Fixed, [0..1] for Percent, weight for Grow (0 treated as 1), min size for Fit

    public static UiSize Fit(float minPixels = 0f) => new UiSize { Mode = UiSizingMode.Fit, Value = minPixels };
    public static UiSize Fixed(float pixels) => new UiSize { Mode = UiSizingMode.Fixed, Value = pixels };
    public static UiSize Grow(float weight = 1f) => new UiSize { Mode = UiSizingMode.Grow, Value = weight <= 0f ? 1f : weight };
    public static UiSize Percent(float fraction01) => new UiSize { Mode = UiSizingMode.Percent, Value = fraction01 };
}

[StructLayout(LayoutKind.Sequential)]
public struct UiEdges
{
    public float Left;
    public float Bottom;
    public float Right;
    public float Top;

    public static UiEdges All(float v) => new UiEdges { Left = v, Bottom = v, Right = v, Top = v };
    public static UiEdges Symmetric(float horizontal, float vertical) => new UiEdges { Left = horizontal, Right = horizontal, Bottom = vertical, Top = vertical };
    public static UiEdges Create(float left, float bottom, float right, float top) => new UiEdges { Left = left, Bottom = bottom, Right = right, Top = top };
}

/// <summary>
/// Declarative unmanaged style descriptor for containers and widgets (supports 9-slice atlas regions and solid colors).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct UiStyle
{
    public UiLayoutDirection Direction;
    public UiSize Width;
    public UiSize Height;
    public UiEdges Padding;
    public float Gap;
    public float CrossGap; // Row gap for Grid layout (0 -> uses Gap)
    public UiAlign AlignItems;
    public UiJustify JustifyContent;
    public UiAnchor Anchor;
    public Vec2 AnchorOffset;

    // Background visual (optional 9-slice or simple sprite region; falls back to DefaultWhiteTexture when BackgroundColor.A > 0)
    public SpriteRegionData BackgroundRegion;
    public float SliceScale; // 9-slice border scale multiplier (<= 0 treated as 1.0; e.g. 0.5 for 2x HD art, or widgetH/srcH)
    public ColorF BackgroundColor;
    public ColorF HoverColor;
    public ColorF PressedColor;
    public ColorF FocusedBorderColor;
    public ColorF AccentColor;
    public ColorF TextColor;
    public ColorF DisabledColor;

    public FontHandle Font;
    public float FontScale;
    public float LineSpacing;
    public TextAlignmentH TextAlignH;
    public TextAlignmentV TextAlignV;
    public byte RichTextEnabled;
    public byte WrapText;
    public byte ClipChildren;
    public byte BlockPointer;
    public byte Disabled;

    // Optional custom shader & blend overrides (Invalid / AlphaBlend = default built-in sprite / SDF text shader)
    public ShaderHandle CustomShader;
    public ShaderHandle TextCustomShader;
    public Vec4 ShaderParams;
    public SpriteBlendMode BlendMode;

    // Optional opt-in localization text auto-fit, overflow truncation & multiline text input (0 = disabled by default)
    public TextAutoSizeMode TextAutoSize;
    public TextOverflowMode TextOverflow;
    public float MinFontScale;
    public float MaxFontScale;
    public int MaxLines;
    public byte Multiline; // 1 = multiline TextInput (Enter inserts newline, wraps CJK/Latin text)

    public static UiStyle DefaultContainer() => new UiStyle
    {
        Direction = UiLayoutDirection.Column,
        Width = UiSize.Fit(),
        Height = UiSize.Fit(),
        Padding = UiEdges.All(8f),
        Gap = 6f,
        AlignItems = UiAlign.Start,
        JustifyContent = UiJustify.Start,
        Anchor = UiAnchor.None,
        SliceScale = 1f,
        BackgroundColor = ColorF.Transparent,
        HoverColor = ColorF.Transparent,
        PressedColor = ColorF.Transparent,
        FocusedBorderColor = new ColorF(0.35f, 0.85f, 1f, 1f),
        AccentColor = new ColorF(0.25f, 0.72f, 0.98f, 1f),
        TextColor = ColorF.White,
        DisabledColor = new ColorF(0.45f, 0.48f, 0.54f, 0.75f),
        FontScale = 0.45f,
        LineSpacing = 1.15f,
        TextAlignH = TextAlignmentH.Left,
        TextAlignV = TextAlignmentV.Middle,
        BlockPointer = 0,
        CustomShader = ShaderHandle.Invalid,
        TextCustomShader = ShaderHandle.Invalid,
        ShaderParams = Vec4.Zero,
        BlendMode = SpriteBlendMode.AlphaBlend,
    };

    public static UiStyle DefaultPanel(ColorF? bg = null)
    {
        UiStyle s = DefaultContainer();
        s.BackgroundColor = bg ?? new ColorF(0.08f, 0.10f, 0.16f, 0.94f);
        s.Padding = UiEdges.All(12f);
        s.Gap = 8f;
        s.BlockPointer = 1;
        return s;
    }

    public static UiStyle DefaultButton(FontHandle font)
    {
        UiStyle s = DefaultContainer();
        s.Width = UiSize.Fixed(180f);
        s.Height = UiSize.Fixed(40f);
        s.Padding = UiEdges.Symmetric(14f, 8f);
        s.BackgroundColor = new ColorF(0.16f, 0.21f, 0.32f, 0.96f);
        s.HoverColor = new ColorF(0.24f, 0.32f, 0.48f, 0.98f);
        s.PressedColor = new ColorF(0.11f, 0.15f, 0.24f, 1f);
        s.TextColor = ColorF.White;
        s.Font = font;
        s.FontScale = 0.45f;
        s.TextAlignH = TextAlignmentH.Center;
        s.TextAlignV = TextAlignmentV.Middle;
        s.BlockPointer = 1;
        return s;
    }

    public static UiStyle DefaultLabel(FontHandle font, float fontScale = 0.42f, ColorF? color = null)
    {
        UiStyle s = DefaultContainer();
        s.Padding = default;
        s.Font = font;
        s.FontScale = fontScale;
        s.TextColor = color ?? ColorF.White;
        s.TextAlignH = TextAlignmentH.Left;
        s.TextAlignV = TextAlignmentV.Top;
        return s;
    }

    public static UiStyle DefaultProgressBar(float width = 200f, float height = 16f)
    {
        UiStyle s = DefaultContainer();
        s.Width = UiSize.Fixed(width);
        s.Height = UiSize.Fixed(height);
        s.Padding = UiEdges.All(2f);
        s.BackgroundColor = new ColorF(0.08f, 0.11f, 0.18f, 0.96f);
        s.AccentColor = new ColorF(0.25f, 0.78f, 1.0f, 1f);
        s.BlockPointer = 0;
        return s;
    }
}

/// <summary>
/// Persistent per-widget state retained across frames by StringId (0 GC).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct UiWidgetState
{
    public StringId Id;
    public StringId PrevScrollOwnerId;
    public Vec4 PrevRect;       // (x, y, width, height) in virtual UI Y-up coordinates
    public Vec4 PrevClipRect;
    public byte PrevHasClip;
    public byte PrevFocusable;
    public int PrevZOrder;
    public float ScrollY;
    public float ContentHeight;
    public int CaretBytePos;
    public ulong LastSeenFrame;
    public byte WasHovered;
    public byte WasPressed;
    public byte WasFocused;
    public byte Scrollable;
}

/// <summary>
/// Single UI tree node built during a frame before layout resolution.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct UiNodeData
{
    public StringId Id;
    public UiNodeKind Kind;
    public int ParentIndex;
    public int FirstChild;
    public int NextSibling;
    public int LastChild;
    public int ChildCount;
    public int ScrollOwnerNode; // Enclosing ScrollArea node index (-1 if none)

    public UiStyle Style;
    public Vec2 IntrinsicSize;
    public float ContentHeight;
    public Vec4 ResolvedRect;   // (x, y, width, height) in virtual UI Y-up space
    public Vec4 ResolvedClip;
    public byte HasResolvedClip;
    public int ZOrder;

    // Text payload slice inside UiContext.FrameTextBytes (0 GC, supports >252 bytes)
    public int TextOffset;
    public int TextByteLength;

    // Widget-specific payload
    public float Value01;       // ProgressBar / Slider normalized [0..1]
    public byte Checked;        // Toggle state
    public byte Focusable;
    public byte Interactive;
    public byte IsHovered;
    public byte IsPressed;
    public byte IsFocused;
    public int CaretBytePos;
    public int ImeStartByte;              // Byte offset inside staged TextBytes where live IME composition starts
    public int ImeByteLength;             // Byte length of live IME composition inside staged TextBytes (0 = none)
    public short ImeCursorChars;          // IME composition cursor in Unicode codepoints (-1 if unset)
    public short ImeSelectionLengthChars; // IME composition selected clause length in Unicode codepoints (-1 if unset)
    public SpriteRegionData ImageRegion;
    public ColorF ImageTint;
}

/// <summary>
/// Central arena-backed unmanaged UI layout, input routing, focus navigation, and render-pool context (0 GC).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct UiContext
{
    public const int DefaultMaxNodes = 1024;
    public const int DefaultMaxWidgets = 1024;
    public const int DefaultFrameTextBytes = 65536;
    public const int DefaultMaxParentStack = 64;

    // Per-frame node tree (cleared in O(1) on BeginFrame)
    public UiNodeData* Nodes;
    public int NodeCount;
    public int MaxNodes;

    public int* ParentStack;
    public int ParentStackDepth;
    public int MaxParentStack;
    public int ParentOverflowDepth;

    // Per-frame UTF-8 text staging buffer (supports long & rich text with 0 GC)
    public byte* FrameTextBytes;
    public int FrameTextUsed;
    public int FrameTextCapacity;

    // Persistent widget states keyed by StringId
    public NativeHashMap<UiWidgetState> WidgetStates;

    // Frame input & viewport state
    public float ViewportWidth;
    public float ViewportHeight;
    public float WindowWidth;
    public float WindowHeight;
    public Vec2 MouseUiPos;
    public float MouseWheelY;
    public float DeltaTime;
    public float CaretBlinkClock;
    public float NavRepeatTimer;
    public ulong FrameIndex;

    public StringId HoveredId;
    public StringId PressedId;
    public StringId FocusedId;
    public StringId ActiveDragId;
    public StringId HoveredScrollId;
    public byte MouseDown;
    public byte MousePressed;
    public byte MouseReleased;
    public byte ConfirmPressed;
    public byte CancelPressed;
    public byte ConsumedMouse;
    public byte ConsumedKeyboard;
    public byte WantsOsTextInput;
    public byte WantsMultilineTextInput;  // 1 when focused TextInput has Style.Multiline != 0
    public byte FocusNavActive; // 1 once keyboard/gamepad focus navigation is used
    public Vec4 FocusedTextInputRect;     // Resolved virtual UI Y-up rect (x, y, w, h) of focused TextInput (for OS IME)
    public Vec2 FocusedTextInputCaretPos; // Resolved virtual UI Y-up caret position (x, y) inside focused TextInput

    // Reusable UI render pool in EngineWorld (0 entity churn per frame!)
    public TextureHandle WhiteTexture;
    public FontHandle DefaultFont;
    public LocalizationTable* ActiveLocalization;
    public uint UiLayerMask;
    public short BaseOverlayOrder;

    public EntityId* PoolSpriteEntities;
    public SpriteHandle* PoolSpriteHandles;
    public int PoolSpriteCapacity;
    public int PoolSpriteAllocated;

    public EntityId* PoolTextEntities;
    public TextHandle* PoolTextHandles;
    public int PoolTextCapacity;
    public int PoolTextAllocated;

    public SceneId PoolOwnerScene;

    public static UiContext Create(
        ref LinearArena persistentArena,
        TextureHandle whiteTexture,
        FontHandle defaultFont = default,
        int maxNodes = DefaultMaxNodes,
        int maxWidgets = DefaultMaxWidgets,
        int frameTextBytes = DefaultFrameTextBytes,
        uint uiLayerMask = 1u << 31,
        short baseOverlayOrder = 100)
    {
        if (maxNodes < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(maxNodes));
        }

        if (maxWidgets < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWidgets));
        }

        if (frameTextBytes < 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(frameTextBytes));
        }

        ArenaMarker mark = persistentArena.SaveMarker();
        try
        {
            int spritePoolCap = maxNodes * 2;
            int textPoolCap = maxNodes;

            return new UiContext
            {
                Nodes = persistentArena.Alloc<UiNodeData>(maxNodes, 64),
                NodeCount = 0,
                MaxNodes = maxNodes,

                ParentStack = persistentArena.AllocUninitialized<int>(DefaultMaxParentStack, 16),
                ParentStackDepth = 0,
                MaxParentStack = DefaultMaxParentStack,
                ParentOverflowDepth = 0,

                FrameTextBytes = persistentArena.AllocUninitialized<byte>(frameTextBytes, 64),
                FrameTextUsed = 0,
                FrameTextCapacity = frameTextBytes,

                WidgetStates = NativeHashMap<UiWidgetState>.Create(ref persistentArena, maxWidgets),

                WhiteTexture = whiteTexture,
                DefaultFont = defaultFont,
                ActiveLocalization = null,
                UiLayerMask = uiLayerMask,
                BaseOverlayOrder = baseOverlayOrder,

                PoolSpriteEntities = persistentArena.Alloc<EntityId>(spritePoolCap, 64),
                PoolSpriteHandles = persistentArena.Alloc<SpriteHandle>(spritePoolCap, 64),
                PoolSpriteCapacity = spritePoolCap,
                PoolSpriteAllocated = 0,

                PoolTextEntities = persistentArena.Alloc<EntityId>(textPoolCap, 64),
                PoolTextHandles = persistentArena.Alloc<TextHandle>(textPoolCap, 64),
                PoolTextCapacity = textPoolCap,
                PoolTextAllocated = 0,
            };
        }
        catch
        {
            persistentArena.Rollback(mark);
            throw;
        }
    }
}
