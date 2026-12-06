using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

/// <summary>
/// Bring Obsidian Studio theme: embedded Inter + JetBrains Mono + Lucide icon font setup,
/// refined dark graphite surface hierarchy, semantic accents, and ImGui 1.92 docking styling.
/// </summary>
public static unsafe class EditorTheme
{
    public const float DefaultFontSize = 14.5f;
    public const float SemiBoldFontSize = 14.5f;
    public const float MonoFontSize = 13.0f;
    public const float IconFontSize = 14.5f;

    public const float TopToolbarHeight = 38.0f;
    public const float StatusBarHeight = 24.0f;

    // Core dark graphite surface hierarchy
    public static readonly Vector4 BgCanvas = new(0.051f, 0.057f, 0.070f, 1.00f);
    public static readonly Vector4 BgPanel = new(0.090f, 0.098f, 0.118f, 1.00f);
    public static readonly Vector4 BgSubPanel = new(0.071f, 0.078f, 0.094f, 1.00f);
    public static readonly Vector4 BgElevated = new(0.122f, 0.133f, 0.161f, 1.00f);
    public static readonly Vector4 BgCard = new(0.110f, 0.120f, 0.145f, 1.00f);
    public static readonly Vector4 BgCardHover = new(0.145f, 0.161f, 0.196f, 1.00f);
    public static readonly Vector4 BgInput = new(0.059f, 0.065f, 0.080f, 1.00f);
    public static readonly Vector4 BgInputHover = new(0.086f, 0.098f, 0.122f, 1.00f);
    public static readonly Vector4 BgInputActive = new(0.106f, 0.125f, 0.165f, 1.00f);
    public static readonly Vector4 BgButton = new(0.149f, 0.165f, 0.200f, 1.00f);
    public static readonly Vector4 BgButtonHover = new(0.196f, 0.218f, 0.267f, 1.00f);
    public static readonly Vector4 BgButtonActive = new(0.165f, 0.340f, 0.560f, 1.00f);

    // Borders & hairlines
    public static readonly Vector4 BorderSubtle = new(0.180f, 0.200f, 0.247f, 0.85f);
    public static readonly Vector4 BorderLight = new(0.245f, 0.275f, 0.340f, 0.92f);
    public static readonly Vector4 TreeLineColor = new(0.220f, 0.247f, 0.306f, 0.72f);

    // Typography colors
    public static readonly Vector4 TextPrimary = new(0.918f, 0.933f, 0.957f, 1.00f);
    public static readonly Vector4 TextSecondary = new(0.640f, 0.678f, 0.745f, 1.00f);
    public static readonly Vector4 TextMuted = new(0.440f, 0.478f, 0.549f, 1.00f);

    // Brand & semantic accents
    public static readonly Vector4 AccentPrimary = new(0.231f, 0.565f, 0.965f, 1.00f);
    public static readonly Vector4 AccentBright = new(0.353f, 0.706f, 1.000f, 1.00f);
    public static readonly Vector4 AccentSoftBg = new(0.157f, 0.322f, 0.525f, 0.92f);
    public static readonly Vector4 AccentSoftHover = new(0.196f, 0.400f, 0.647f, 0.96f);

    public static readonly Vector4 Success = new(0.220f, 0.780f, 0.470f, 1.00f);
    public static readonly Vector4 SuccessFill = new(0.137f, 0.525f, 0.306f, 1.00f);
    public static readonly Vector4 SuccessHover = new(0.173f, 0.620f, 0.365f, 1.00f);
    public static readonly Vector4 SuccessActive = new(0.110f, 0.431f, 0.247f, 1.00f);

    public static readonly Vector4 Warning = new(0.965f, 0.710f, 0.240f, 1.00f);
    public static readonly Vector4 WarningFill = new(0.698f, 0.467f, 0.114f, 1.00f);
    public static readonly Vector4 WarningHover = new(0.796f, 0.545f, 0.149f, 1.00f);
    public static readonly Vector4 WarningActive = new(0.580f, 0.380f, 0.086f, 1.00f);

    public static readonly Vector4 Danger = new(0.945f, 0.360f, 0.370f, 1.00f);
    public static readonly Vector4 DangerFill = new(0.706f, 0.204f, 0.220f, 1.00f);
    public static readonly Vector4 DangerHover = new(0.816f, 0.255f, 0.275f, 1.00f);
    public static readonly Vector4 DangerActive = new(0.580f, 0.157f, 0.173f, 1.00f);

    // Axis RGB pills (calibrated for dark slate backgrounds)
    public static readonly Vector4 AxisX = new(0.796f, 0.263f, 0.282f, 1.00f);
    public static readonly Vector4 AxisXHover = new(0.886f, 0.333f, 0.353f, 1.00f);
    public static readonly Vector4 AxisY = new(0.243f, 0.635f, 0.341f, 1.00f);
    public static readonly Vector4 AxisYHover = new(0.310f, 0.725f, 0.412f, 1.00f);
    public static readonly Vector4 AxisZ = new(0.239f, 0.506f, 0.855f, 1.00f);
    public static readonly Vector4 AxisZHover = new(0.318f, 0.596f, 0.937f, 1.00f);

    // Category / kind semantic colors
    public static readonly Vector4 KindModel3D = new(0.450f, 0.740f, 1.000f, 1.00f);
    public static readonly Vector4 KindSprite2D = new(0.960f, 0.500f, 0.720f, 1.00f);
    public static readonly Vector4 KindRig2D = new(0.780f, 0.560f, 1.000f, 1.00f);
    public static readonly Vector4 KindVfx = new(1.000f, 0.680f, 0.280f, 1.00f);
    public static readonly Vector4 KindLight = new(0.980f, 0.840f, 0.340f, 1.00f);
    public static readonly Vector4 KindCamera = new(0.340f, 0.860f, 0.820f, 1.00f);
    public static readonly Vector4 KindText = new(0.820f, 0.860f, 0.940f, 1.00f);
    public static readonly Vector4 KindCollider = new(0.340f, 0.850f, 0.550f, 1.00f);
    public static readonly Vector4 KindMarker = new(0.820f, 0.540f, 1.000f, 1.00f);
    public static readonly Vector4 KindUiContainer = new(0.450f, 0.740f, 1.000f, 1.00f);
    public static readonly Vector4 KindUiAction = new(0.320f, 0.820f, 0.580f, 1.00f);
    public static readonly Vector4 KindUiInput = new(0.980f, 0.720f, 0.340f, 1.00f);

    public static ImFontPtr FontRegular
    {
        get; private set;
    }

    public static ImFontPtr FontSemiBold
    {
        get; private set;
    }

    public static ImFontPtr FontMono
    {
        get; private set;
    }

    public static bool HasCustomFonts
    {
        get; private set;
    }

    // Pinned Object Heap (POH) glyph ranges: never move in memory across dynamic ImGui 1.92 atlas frames.
    // Inter v4 ships private-use glyphs in 0xE000..0xF8FF that would otherwise shadow merged Lucide icons.
    private static readonly uint[] s_puaExcludeRanges = CreatePinnedRange(0xE000u, 0xF8FFu);
    private static readonly uint[] s_lucideGlyphRanges = CreatePinnedRange(0xE038u, 0xE8D6u);

    private static uint[] CreatePinnedRange(uint start, uint end)
    {
        uint[] arr = GC.AllocateArray<uint>(3, pinned: true);
        arr[0] = start;
        arr[1] = end;
        arr[2] = 0u;
        return arr;
    }

    public static void ResetFontRefs()
    {
        FontRegular = default;
        FontSemiBold = default;
        FontMono = default;
        HasCustomFonts = false;
    }

    public static void InitializeFontsAndTheme()
    {
        ResetFontRefs();
        LoadEmbeddedFonts();
        ApplyStudioStyle();
    }

    public static void ApplyStudioStyle()
    {
        ImGui.StyleColorsDark();
        ImGuiStylePtr style = ImGui.GetStyle();

        // Font base size for ImGui 1.92 dynamic typography
        style.FontSizeBase = HasCustomFonts ? DefaultFontSize : 13.0f;

        // Clean docked-studio geometry & breathing room
        style.WindowPadding = new Vector2(8f, 8f);
        style.FramePadding = new Vector2(7f, 4f);
        style.CellPadding = new Vector2(5f, 3f);
        style.ItemSpacing = new Vector2(7f, 5f);
        style.ItemInnerSpacing = new Vector2(5f, 4f);
        style.IndentSpacing = 16f;
        style.ScrollbarSize = 10f;
        style.GrabMinSize = 10f;

        // Crisp borders & modern docked panel gutters
        style.WindowBorderSize = 0f;
        style.ChildBorderSize = 1f;
        style.PopupBorderSize = 1f;
        style.FrameBorderSize = 1f;
        style.TabBorderSize = 0f;
        style.TabBarBorderSize = 1f;
        style.TabBarOverlineSize = 2f;
        style.DockingSeparatorSize = 2f;

        // Subtle modern rounding
        style.WindowRounding = 0f;
        style.ChildRounding = 5f;
        style.FrameRounding = 4f;
        style.PopupRounding = 6f;
        style.ScrollbarRounding = 9f;
        style.GrabRounding = 3f;
        style.TabRounding = 5f;

        // Remove cluttered collapse triangle from docked panel tabs
        style.WindowMenuButtonPosition = ImGuiDir.None;
        style.WindowTitleAlign = new Vector2(0.0f, 0.5f);
        style.ColorButtonPosition = ImGuiDir.Right;

        // Native ImGui 1.92 tree guide lines in Hierarchy panels
        style.TreeLinesFlags = ImGuiTreeNodeFlags.DrawLinesToNodes;
        style.TreeLinesSize = 1.0f;
        style.TreeLinesRounding = 4.0f;

        style.SeparatorTextBorderSize = 1.0f;
        style.SeparatorTextPadding = new Vector2(12f, 2f);

        Span<Vector4> c = style.Colors;

        // Text
        c[(int)ImGuiCol.Text] = TextPrimary;
        c[(int)ImGuiCol.TextDisabled] = TextMuted;
        c[(int)ImGuiCol.TextSelectedBg] = new Vector4(AccentPrimary.X, AccentPrimary.Y, AccentPrimary.Z, 0.34f);
        c[(int)ImGuiCol.TextLink] = AccentBright;

        // Windows & surfaces
        c[(int)ImGuiCol.WindowBg] = BgPanel;
        c[(int)ImGuiCol.ChildBg] = BgSubPanel;
        c[(int)ImGuiCol.PopupBg] = new Vector4(0.106f, 0.116f, 0.141f, 0.98f);
        c[(int)ImGuiCol.MenuBarBg] = new Vector4(0.067f, 0.075f, 0.090f, 1.00f);
        c[(int)ImGuiCol.Border] = BorderSubtle;
        c[(int)ImGuiCol.BorderShadow] = Vector4.Zero;

        // Inputs & frames
        c[(int)ImGuiCol.FrameBg] = BgInput;
        c[(int)ImGuiCol.FrameBgHovered] = BgInputHover;
        c[(int)ImGuiCol.FrameBgActive] = BgInputActive;
        c[(int)ImGuiCol.InputTextCursor] = AccentBright;

        // Title bars & docking
        c[(int)ImGuiCol.TitleBg] = BgCanvas;
        c[(int)ImGuiCol.TitleBgActive] = new Vector4(0.067f, 0.075f, 0.092f, 1.00f);
        c[(int)ImGuiCol.TitleBgCollapsed] = BgCanvas;
        c[(int)ImGuiCol.DockingEmptyBg] = BgCanvas;
        c[(int)ImGuiCol.DockingPreview] = new Vector4(AccentPrimary.X, AccentPrimary.Y, AccentPrimary.Z, 0.45f);

        // Tabs with top accent overline
        c[(int)ImGuiCol.Tab] = new Vector4(0.067f, 0.075f, 0.092f, 1.00f);
        c[(int)ImGuiCol.TabHovered] = new Vector4(0.145f, 0.165f, 0.208f, 1.00f);
        c[(int)ImGuiCol.TabSelected] = BgPanel;
        c[(int)ImGuiCol.TabSelectedOverline] = AccentPrimary;
        c[(int)ImGuiCol.TabDimmed] = new Vector4(0.063f, 0.070f, 0.086f, 1.00f);
        c[(int)ImGuiCol.TabDimmedSelected] = BgPanel;
        c[(int)ImGuiCol.TabDimmedSelectedOverline] = new Vector4(AccentPrimary.X, AccentPrimary.Y, AccentPrimary.Z, 0.35f);

        // Scrollbars
        c[(int)ImGuiCol.ScrollbarBg] = new Vector4(0.055f, 0.061f, 0.075f, 0.65f);
        c[(int)ImGuiCol.ScrollbarGrab] = new Vector4(0.220f, 0.245f, 0.300f, 0.90f);
        c[(int)ImGuiCol.ScrollbarGrabHovered] = new Vector4(0.300f, 0.335f, 0.410f, 1.00f);
        c[(int)ImGuiCol.ScrollbarGrabActive] = AccentPrimary;

        // Interactive controls
        c[(int)ImGuiCol.CheckMark] = AccentBright;
        c[(int)ImGuiCol.SliderGrab] = AccentPrimary;
        c[(int)ImGuiCol.SliderGrabActive] = AccentBright;

        c[(int)ImGuiCol.Button] = BgButton;
        c[(int)ImGuiCol.ButtonHovered] = BgButtonHover;
        c[(int)ImGuiCol.ButtonActive] = BgButtonActive;

        c[(int)ImGuiCol.Header] = new Vector4(0.149f, 0.169f, 0.212f, 0.88f);
        c[(int)ImGuiCol.HeaderHovered] = new Vector4(0.192f, 0.224f, 0.286f, 0.95f);
        c[(int)ImGuiCol.HeaderActive] = AccentSoftBg;

        // Separators, grips & trees
        c[(int)ImGuiCol.Separator] = BorderSubtle;
        c[(int)ImGuiCol.SeparatorHovered] = new Vector4(AccentPrimary.X, AccentPrimary.Y, AccentPrimary.Z, 0.72f);
        c[(int)ImGuiCol.SeparatorActive] = AccentPrimary;

        c[(int)ImGuiCol.ResizeGrip] = new Vector4(0.250f, 0.280f, 0.345f, 0.25f);
        c[(int)ImGuiCol.ResizeGripHovered] = new Vector4(AccentPrimary.X, AccentPrimary.Y, AccentPrimary.Z, 0.72f);
        c[(int)ImGuiCol.ResizeGripActive] = AccentBright;

        c[(int)ImGuiCol.TreeLines] = TreeLineColor;

        // Tables
        c[(int)ImGuiCol.TableHeaderBg] = BgElevated;
        c[(int)ImGuiCol.TableBorderStrong] = BorderSubtle;
        c[(int)ImGuiCol.TableBorderLight] = new Vector4(0.155f, 0.172f, 0.212f, 0.65f);
        c[(int)ImGuiCol.TableRowBg] = Vector4.Zero;
        c[(int)ImGuiCol.TableRowBgAlt] = new Vector4(1.00f, 1.00f, 1.00f, 0.022f);

        // Modals & navigation
        c[(int)ImGuiCol.ModalWindowDimBg] = new Vector4(0.020f, 0.024f, 0.034f, 0.66f);
        c[(int)ImGuiCol.NavCursor] = AccentPrimary;
        c[(int)ImGuiCol.DragDropTarget] = AccentBright;
    }

    public static uint ColorU32(Vector4 color)
    {
        return ImGui.ColorConvertFloat4ToU32(color);
    }

    public static uint ColorU32(Vector4 color, float alphaOverride)
    {
        return ImGui.ColorConvertFloat4ToU32(new Vector4(color.X, color.Y, color.Z, alphaOverride));
    }

    private static void LoadEmbeddedFonts()
    {
        Assembly asm = typeof(EditorTheme).Assembly;
        byte[]? interRegular = ReadEmbeddedResource(asm, "BringEditor.Fonts.Inter-Regular.ttf");
        byte[]? interSemiBold = ReadEmbeddedResource(asm, "BringEditor.Fonts.Inter-SemiBold.ttf");
        byte[]? jbMono = ReadEmbeddedResource(asm, "BringEditor.Fonts.JetBrainsMonoNL-Regular.ttf");
        byte[]? lucideIcons = ReadEmbeddedResource(asm, "BringEditor.Fonts.lucide.ttf");

        if (interRegular == null || interRegular.Length == 0)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        io.Fonts.Clear();

        FontRegular = AddFontWithOptionalIcons(io, interRegular, DefaultFontSize, lucideIcons, IconFontSize, iconOffsetY: 1.0f);
        if (FontRegular.Handle == null)
        {
            io.Fonts.AddFontDefault();
            io.FontDefault = default;
            return;
        }

        FontSemiBold = interSemiBold != null && interSemiBold.Length > 0
            ? AddFontWithOptionalIcons(io, interSemiBold, SemiBoldFontSize, lucideIcons, IconFontSize, iconOffsetY: 1.0f)
            : FontRegular;
        if (FontSemiBold.Handle == null)
        {
            FontSemiBold = FontRegular;
        }

        FontMono = jbMono != null && jbMono.Length > 0
            ? AddFontWithOptionalIcons(io, jbMono, MonoFontSize, lucideIcons, MonoFontSize, iconOffsetY: 0.5f)
            : FontRegular;
        if (FontMono.Handle == null)
        {
            FontMono = FontRegular;
        }

        io.FontDefault = FontRegular;
        HasCustomFonts = true;
    }

    private static ImFontPtr AddFontWithOptionalIcons(
        ImGuiIOPtr io,
        byte[] primaryBytes,
        float primarySize,
        byte[]? iconBytes,
        float iconSize,
        float iconOffsetY)
    {
        ImFontPtr font = AddOwnedFontFromBytes(io, primaryBytes, primarySize, mergeMode: false, glyphOffsetY: 0f);
        if (font.Handle != null && iconBytes != null && iconBytes.Length > 0)
        {
            AddOwnedFontFromBytes(io, iconBytes, iconSize, mergeMode: true, glyphOffsetY: iconOffsetY);
        }

        return font;
    }

    private static ImFontPtr AddOwnedFontFromBytes(
        ImGuiIOPtr io,
        byte[] fontBytes,
        float sizePixels,
        bool mergeMode,
        float glyphOffsetY)
    {
        void* nativeBuf = ImGui.MemAlloc((nuint)fontBytes.Length);
        if (nativeBuf == null)
        {
            return default;
        }

        fixed (byte* src = fontBytes)
        {
            Buffer.MemoryCopy(src, nativeBuf, (ulong)fontBytes.Length, (ulong)fontBytes.Length);
        }

        ImFontConfigPtr cfg = ImGui.ImFontConfig();
        try
        {
            cfg.FontDataOwnedByAtlas = true;
            cfg.MergeMode = mergeMode;
            cfg.PixelSnapH = true;
            cfg.OversampleH = 2;
            cfg.OversampleV = 2;
            if (MathF.Abs(glyphOffsetY) > 1e-4f)
            {
                cfg.GlyphOffset = new Vector2(0f, glyphOffsetY);
            }

            if (!mergeMode)
            {
                fixed (uint* exclPtr = s_puaExcludeRanges)
                {
                    cfg.GlyphExcludeRanges = exclPtr;
                }

                ImFontPtr added = io.Fonts.AddFontFromMemoryTTF(nativeBuf, fontBytes.Length, sizePixels, cfg);
                if (added.Handle == null)
                {
                    ImGui.MemFree(nativeBuf);
                }

                return added;
            }
            else
            {
                fixed (uint* rangePtr = s_lucideGlyphRanges)
                {
                    ImFontPtr added = io.Fonts.AddFontFromMemoryTTF(nativeBuf, fontBytes.Length, sizePixels, cfg, rangePtr);
                    if (added.Handle == null)
                    {
                        ImGui.MemFree(nativeBuf);
                    }

                    return added;
                }
            }
        }
        catch
        {
            ImGui.MemFree(nativeBuf);
            throw;
        }
        finally
        {
            ImGui.Destroy(cfg);
        }
    }

    private static byte[]? ReadEmbeddedResource(Assembly asm, string resourceName)
    {
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return null;
        }

        using var ms = new MemoryStream((int)Math.Min(stream.Length, 4 * 1024 * 1024));
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
