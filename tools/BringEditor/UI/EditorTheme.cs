using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using BringEditor.Core;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

/// <summary>
/// Curated accent swatch definition displayed in the Appearance preferences panel.
/// </summary>
public readonly struct EditorAccentSwatch
{
    public readonly string Name;
    public readonly Vector4 Color;

    public EditorAccentSwatch(string name, Vector4 color)
    {
        Name = name;
        Color = color;
    }
}

/// <summary>
/// Complete mutable semantic color palette for a Bring Editor theme preset.
/// </summary>
public struct EditorThemePalette
{
    public bool IsLightTheme;

    // Chrome, dock gutters, panels & elevation surfaces
    public Vector4 BgChrome;
    public Vector4 BgGutter;
    public Vector4 BgCanvas;
    public Vector4 BgPanel;
    public Vector4 BgPanelAlt;
    public Vector4 BgSubPanel;
    public Vector4 BgElevated;
    public Vector4 BgSectionHeader;
    public Vector4 BgCard;
    public Vector4 BgCardHover;
    public Vector4 BgOverlay;
    public Vector4 BgPopup;
    public Vector4 BgInput;
    public Vector4 BgInputHover;
    public Vector4 BgInputActive;
    public Vector4 BgButton;
    public Vector4 BgButtonHover;
    public Vector4 BgButtonActive;

    // Tabs & rows
    public Vector4 TabInactive;
    public Vector4 TabHovered;
    public Vector4 TabActive;
    public Vector4 TabOverline;
    public Vector4 SelectionBg;
    public Vector4 FocusBorder;
    public Vector4 ZebraRowEven;
    public Vector4 ZebraRowOdd;
    public Vector4 RowHover;

    // Borders & hairlines
    public Vector4 BorderSubtle;
    public Vector4 BorderLight;
    public Vector4 TreeLineColor;

    // Typography
    public Vector4 TextPrimary;
    public Vector4 TextSecondary;
    public Vector4 TextMuted;
    public Vector4 TextOnAccent;

    // Brand & semantic accents
    public Vector4 AccentPrimary;
    public Vector4 AccentBright;
    public Vector4 AccentSoftBg;
    public Vector4 AccentSoftHover;

    public Vector4 Success;
    public Vector4 SuccessFill;
    public Vector4 SuccessHover;
    public Vector4 SuccessActive;

    public Vector4 Warning;
    public Vector4 WarningFill;
    public Vector4 WarningHover;
    public Vector4 WarningActive;

    public Vector4 Danger;
    public Vector4 DangerFill;
    public Vector4 DangerHover;
    public Vector4 DangerActive;

    // Axis RGB pills
    public Vector4 AxisX;
    public Vector4 AxisXHover;
    public Vector4 AxisY;
    public Vector4 AxisYHover;
    public Vector4 AxisZ;
    public Vector4 AxisZHover;

    // Category / kind semantic colors
    public Vector4 KindModel3D;
    public Vector4 KindSprite2D;
    public Vector4 KindRig2D;
    public Vector4 KindVfx;
    public Vector4 KindLight;
    public Vector4 KindCamera;
    public Vector4 KindText;
    public Vector4 KindCollider;
    public Vector4 KindMarker;
    public Vector4 KindUiContainer;
    public Vector4 KindUiAction;
    public Vector4 KindUiInput;
}

/// <summary>
/// Unity 7-inspired studio theme engine: embedded Inter + JetBrains Mono + Lucide icon font setup,
/// 5 switchable palettes (Unity 7 Graphite default, Bring Obsidian, Midnight Slate, Light Studio, High Contrast),
/// custom accent derivation, Playmode chrome tinting, and non-compounding ImGui 1.92 density/rounding/DPI scaling.
/// </summary>
public static unsafe class EditorTheme
{
    public const float DefaultFontSize = 14.5f;
    public const float SemiBoldFontSize = 14.5f;
    public const float MonoFontSize = 13.0f;
    public const float IconFontSize = 14.5f;

    // Lucide icons occupy y=[0..1000] above baseline (ascent=1000, descent=0) while Inter has
    // ascent=1984 / descent=-494 / capHeight=1490 (cap center == FontSize * 0.5). Shifting merged
    // Lucide glyphs downward by ~|primary descent| aligns icons linearly with text cap/optical center
    // across every UI scale and dynamic PushFont size in ImGui 1.92.
    public const float RegularIconOffsetY = 2.75f;
    public const float MonoIconOffsetY = 2.75f;

    public const float BaseTopToolbarHeight = 34.0f;
    public const float BaseStatusBarHeight = 22.0f;

    private static readonly EditorAccentSwatch[] s_accentSwatches =
    {
        new EditorAccentSwatch("Unity Blue", Hex(0x3A79BB)),
        new EditorAccentSwatch("Azure", Hex(0x3B82F6)),
        new EditorAccentSwatch("Emerald", Hex(0x2EAD6B)),
        new EditorAccentSwatch("Amber Gold", Hex(0xD98A1A)),
        new EditorAccentSwatch("Crimson", Hex(0xD9465F)),
        new EditorAccentSwatch("Violet", Hex(0x8B5CF6)),
    };

    private static EditorThemePalette s_palette = CreatePresetPalette(EditorThemePreset.Unity7Graphite);
    private static EditorThemePreset s_activeTheme = EditorThemePreset.Unity7Graphite;
    private static EditorDensityPreset s_activeDensity = EditorDensityPreset.Default;
    private static EditorRoundingPreset s_activeRounding = EditorRoundingPreset.Standard;
    private static float s_activeScale = 1.0f;
    private static float s_activeDpiScale = 1.0f;
    private static bool s_isPlayModeTinted;

    public static float TopToolbarHeight => MathF.Round(BaseTopToolbarHeight * s_activeScale);

    public static float StatusBarHeight => MathF.Round(BaseStatusBarHeight * s_activeScale);

    public static EditorThemePreset ActiveTheme => s_activeTheme;

    public static EditorDensityPreset ActiveDensity => s_activeDensity;

    public static EditorRoundingPreset ActiveRounding => s_activeRounding;

    public static float ActiveScale => s_activeScale;

    public static float ActiveDpiScale => s_activeDpiScale;

    public static bool IsPlayModeTinted => s_isPlayModeTinted;

    public static ref readonly EditorThemePalette Palette => ref s_palette;

    // Semantic theme properties (backward-compatible with all existing BringEditor call sites)
    public static bool IsLightTheme => s_palette.IsLightTheme;

    public static Vector4 BgChrome => s_palette.BgChrome;

    public static Vector4 BgGutter => s_palette.BgGutter;

    public static Vector4 BgCanvas => s_palette.BgCanvas;

    public static Vector4 BgPanel => s_palette.BgPanel;

    public static Vector4 BgPanelAlt => s_palette.BgPanelAlt;

    public static Vector4 BgSubPanel => s_palette.BgSubPanel;

    public static Vector4 BgElevated => s_palette.BgElevated;

    public static Vector4 BgSectionHeader => s_palette.BgSectionHeader;

    public static Vector4 BgCard => s_palette.BgCard;

    public static Vector4 BgCardHover => s_palette.BgCardHover;

    public static Vector4 BgOverlay => s_palette.BgOverlay;

    public static Vector4 BgPopup => s_palette.BgPopup;

    public static Vector4 BgInput => s_palette.BgInput;

    public static Vector4 BgInputHover => s_palette.BgInputHover;

    public static Vector4 BgInputActive => s_palette.BgInputActive;

    public static Vector4 BgButton => s_palette.BgButton;

    public static Vector4 BgButtonHover => s_palette.BgButtonHover;

    public static Vector4 BgButtonActive => s_palette.BgButtonActive;

    public static Vector4 TabInactive => s_palette.TabInactive;

    public static Vector4 TabHovered => s_palette.TabHovered;

    public static Vector4 TabActive => s_palette.TabActive;

    public static Vector4 TabOverline => s_palette.TabOverline;

    public static Vector4 SelectionBg => s_palette.SelectionBg;

    public static Vector4 FocusBorder => s_palette.FocusBorder;

    public static Vector4 ZebraRowEven => s_palette.ZebraRowEven;

    public static Vector4 ZebraRowOdd => s_palette.ZebraRowOdd;

    public static Vector4 RowHover => s_palette.RowHover;

    public static Vector4 BorderSubtle => s_palette.BorderSubtle;

    public static Vector4 BorderLight => s_palette.BorderLight;

    public static Vector4 TreeLineColor => s_palette.TreeLineColor;

    public static Vector4 TextPrimary => s_palette.TextPrimary;

    public static Vector4 TextSecondary => s_palette.TextSecondary;

    public static Vector4 TextMuted => s_palette.TextMuted;

    public static Vector4 TextOnAccent => s_palette.TextOnAccent;

    public static Vector4 AccentPrimary => s_palette.AccentPrimary;

    public static Vector4 AccentBright => s_palette.AccentBright;

    public static Vector4 AccentSoftBg => s_palette.AccentSoftBg;

    public static Vector4 AccentSoftHover => s_palette.AccentSoftHover;

    public static Vector4 Success => s_palette.Success;

    public static Vector4 SuccessFill => s_palette.SuccessFill;

    public static Vector4 SuccessHover => s_palette.SuccessHover;

    public static Vector4 SuccessActive => s_palette.SuccessActive;

    public static Vector4 Warning => s_palette.Warning;

    public static Vector4 WarningFill => s_palette.WarningFill;

    public static Vector4 WarningHover => s_palette.WarningHover;

    public static Vector4 WarningActive => s_palette.WarningActive;

    public static Vector4 Danger => s_palette.Danger;

    public static Vector4 DangerFill => s_palette.DangerFill;

    public static Vector4 DangerHover => s_palette.DangerHover;

    public static Vector4 DangerActive => s_palette.DangerActive;

    public static Vector4 AxisX => s_palette.AxisX;

    public static Vector4 AxisXHover => s_palette.AxisXHover;

    public static Vector4 AxisY => s_palette.AxisY;

    public static Vector4 AxisYHover => s_palette.AxisYHover;

    public static Vector4 AxisZ => s_palette.AxisZ;

    public static Vector4 AxisZHover => s_palette.AxisZHover;

    public static Vector4 KindModel3D => s_palette.KindModel3D;

    public static Vector4 KindSprite2D => s_palette.KindSprite2D;

    public static Vector4 KindRig2D => s_palette.KindRig2D;

    public static Vector4 KindVfx => s_palette.KindVfx;

    public static Vector4 KindLight => s_palette.KindLight;

    public static Vector4 KindCamera => s_palette.KindCamera;

    public static Vector4 KindText => s_palette.KindText;

    public static Vector4 KindCollider => s_palette.KindCollider;

    public static Vector4 KindMarker => s_palette.KindMarker;

    public static Vector4 KindUiContainer => s_palette.KindUiContainer;

    public static Vector4 KindUiAction => s_palette.KindUiAction;

    public static Vector4 KindUiInput => s_palette.KindUiInput;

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

    public static string GetThemeDisplayName(EditorThemePreset preset)
    {
        switch (preset)
        {
            case EditorThemePreset.Unity7Graphite:
                return "Unity 7 Graphite";

            case EditorThemePreset.BringObsidian:
                return "Bring Obsidian";

            case EditorThemePreset.MidnightSlate:
                return "Midnight Slate";

            case EditorThemePreset.LightStudio:
                return "Light Studio";

            case EditorThemePreset.HighContrast:
                return "High Contrast";

            default:
                return "Unity 7 Graphite";
        }
    }

    public static ReadOnlySpan<EditorAccentSwatch> GetAccentSwatches()
    {
        return s_accentSwatches;
    }

    public static EditorThemePalette CreatePresetPalette(EditorThemePreset preset)
    {
        switch (preset)
        {
            case EditorThemePreset.BringObsidian:
                return CreateBringObsidianPalette();

            case EditorThemePreset.MidnightSlate:
                return CreateMidnightSlatePalette();

            case EditorThemePreset.LightStudio:
                return CreateLightStudioPalette();

            case EditorThemePreset.HighContrast:
                return CreateHighContrastPalette();

            default:
                return CreateUnity7GraphitePalette();
        }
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
        Apply();
    }

    public static void ApplyStudioStyle()
    {
        Apply();
    }

    public static void Apply()
    {
        Apply(in EditorPreferencesSystem.Current, s_activeDpiScale, s_isPlayModeTinted);
    }

    public static void Apply(
        in EditorPreferencesData prefs,
        float displayDpiScale = 1.0f,
        bool isPlayModeActive = false)
    {
        float clampedUiScale = float.IsFinite(prefs.UiScale)
            ? Math.Clamp(prefs.UiScale, EditorPreferencesData.MinUiScale, EditorPreferencesData.MaxUiScale)
            : EditorPreferencesData.DefaultUiScale;
        float clampedDpi = float.IsFinite(displayDpiScale)
            ? Math.Clamp(displayDpiScale, 1.0f, 3.0f)
            : 1.0f;

        EditorThemePalette pal = CreatePresetPalette(prefs.Theme);

        if (prefs.UseCustomAccent)
        {
            ApplyCustomAccent(ref pal, prefs.CustomAccentRgb);
        }

        bool playTint = isPlayModeActive && prefs.PlaymodeTintEnabled;
        if (playTint)
        {
            ApplyPlaymodeTint(ref pal, prefs.PlaymodeTintColor);
        }

        s_palette = pal;
        s_activeTheme = prefs.Theme;
        s_activeDensity = prefs.Density;
        s_activeRounding = prefs.Rounding;
        s_activeScale = clampedUiScale;
        s_activeDpiScale = clampedDpi;
        s_isPlayModeTinted = playTint;

        if (ImGui.GetCurrentContext().Handle == null)
        {
            return;
        }

        if (pal.IsLightTheme)
        {
            ImGui.StyleColorsLight();
        }
        else
        {
            ImGui.StyleColorsDark();
        }

        ImGuiStylePtr style = ImGui.GetStyle();

        // Reset every size metric to an explicit unscaled baseline before scaling so repeated Apply() calls never compound.
        ResetBaseStyleMetrics(style, prefs.Density, prefs.Rounding);

        // Apply geometry scaling once on the clean baseline.
        style.ScaleAllSizes(clampedUiScale);

        // ImGui 1.92 dynamic font scaling (zero atlas rebuild!)
        style.FontSizeBase = HasCustomFonts ? DefaultFontSize : 13.0f;
        style.FontScaleMain = clampedUiScale;
        style.FontScaleDpi = prefs.UseSystemDpi ? clampedDpi : 1.0f;

        ApplyColorsToImGuiStyle(style, in pal);
    }

    public static uint ColorU32(Vector4 color)
    {
        return ImGui.ColorConvertFloat4ToU32(color);
    }

    public static uint ColorU32(Vector4 color, float alphaOverride)
    {
        return ImGui.ColorConvertFloat4ToU32(new Vector4(color.X, color.Y, color.Z, alphaOverride));
    }

    private static void ResetBaseStyleMetrics(
        ImGuiStylePtr style,
        EditorDensityPreset density,
        EditorRoundingPreset rounding)
    {
        style.Alpha = 1.0f;
        style.DisabledAlpha = 0.60f;
        style.MainScale = 1.0f;
        style.WindowBorderHoverPadding = 4.0f;
        style.WindowMinSize = new Vector2(32.0f, 32.0f);
        style.WindowTitleAlign = new Vector2(0.0f, 0.5f);
        style.WindowMenuButtonPosition = ImGuiDir.None;
        style.ColorButtonPosition = ImGuiDir.Right;
        style.ButtonTextAlign = new Vector2(0.5f, 0.5f);
        style.SelectableTextAlign = new Vector2(0.0f, 0.5f);
        style.SeparatorTextAlign = new Vector2(0.0f, 0.5f);
        style.TableAngledHeadersAngle = 35.0f * (MathF.PI / 180.0f);
        style.TableAngledHeadersTextAlign = new Vector2(0.5f, 0.0f);
        style.CurveTessellationTol = 1.25f;
        style.CircleTessellationMaxError = 0.30f;
        style.DisplayWindowPadding = new Vector2(12.0f, 12.0f);
        style.DisplaySafeAreaPadding = new Vector2(3.0f, 3.0f);
        style.MouseCursorScale = 1.0f;
        style.TouchExtraPadding = Vector2.Zero;
        style.ColumnsMinSpacing = 6.0f;
        style.LogSliderDeadzone = 4.0f;
        style.TabMinWidthBase = 1.0f;
        style.TabMinWidthShrink = 64.0f;
        style.TabCloseButtonMinWidthSelected = 0.0f;
        style.TabCloseButtonMinWidthUnselected = 0.0f;

        // Density presets: Compact (~18px rows), Default (~21px rows), Comfortable (~24px rows)
        switch (density)
        {
            case EditorDensityPreset.Compact:
                style.WindowPadding = new Vector2(6.0f, 6.0f);
                style.FramePadding = new Vector2(6.0f, 2.0f);
                style.CellPadding = new Vector2(4.0f, 2.0f);
                style.ItemSpacing = new Vector2(5.0f, 3.0f);
                style.ItemInnerSpacing = new Vector2(4.0f, 3.0f);
                style.IndentSpacing = 14.0f;
                style.ScrollbarSize = 9.0f;
                style.GrabMinSize = 9.0f;
                break;

            case EditorDensityPreset.Comfortable:
                style.WindowPadding = new Vector2(10.0f, 9.0f);
                style.FramePadding = new Vector2(9.0f, 5.0f);
                style.CellPadding = new Vector2(6.0f, 4.0f);
                style.ItemSpacing = new Vector2(8.0f, 6.0f);
                style.ItemInnerSpacing = new Vector2(6.0f, 5.0f);
                style.IndentSpacing = 18.0f;
                style.ScrollbarSize = 11.0f;
                style.GrabMinSize = 11.0f;
                break;

            default:
                style.WindowPadding = new Vector2(8.0f, 7.0f);
                style.FramePadding = new Vector2(7.0f, 3.5f);
                style.CellPadding = new Vector2(5.0f, 2.5f);
                style.ItemSpacing = new Vector2(6.0f, 4.5f);
                style.ItemInnerSpacing = new Vector2(5.0f, 4.0f);
                style.IndentSpacing = 16.0f;
                style.ScrollbarSize = 10.0f;
                style.GrabMinSize = 10.0f;
                break;
        }

        // Crisp 1px hairlines, 2px Unity 7 tab overline, and 2px dock gutters
        style.WindowBorderSize = 0.0f;
        style.ChildBorderSize = 1.0f;
        style.PopupBorderSize = 1.0f;
        style.FrameBorderSize = 1.0f;
        style.TabBorderSize = 0.0f;
        style.TabBarBorderSize = 1.0f;
        style.TabBarOverlineSize = 2.0f;
        style.DockingSeparatorSize = 2.0f;
        style.ImageBorderSize = 0.0f;

        // Rounding presets
        style.WindowRounding = 0.0f;
        switch (rounding)
        {
            case EditorRoundingPreset.Sharp:
                style.ChildRounding = 2.0f;
                style.FrameRounding = 2.0f;
                style.PopupRounding = 3.0f;
                style.ScrollbarRounding = 3.0f;
                style.GrabRounding = 2.0f;
                style.TabRounding = 2.0f;
                break;

            case EditorRoundingPreset.Soft:
                style.ChildRounding = 6.0f;
                style.FrameRounding = 6.0f;
                style.PopupRounding = 8.0f;
                style.ScrollbarRounding = 10.0f;
                style.GrabRounding = 5.0f;
                style.TabRounding = 6.0f;
                break;

            default:
                style.ChildRounding = 4.0f;
                style.FrameRounding = 4.0f;
                style.PopupRounding = 5.0f;
                style.ScrollbarRounding = 8.0f;
                style.GrabRounding = 3.0f;
                style.TabRounding = 4.0f;
                break;
        }

        // Native ImGui 1.92 tree guide lines
        style.TreeLinesFlags = ImGuiTreeNodeFlags.DrawLinesToNodes;
        style.TreeLinesSize = 1.0f;
        style.TreeLinesRounding = 3.0f;

        style.SeparatorTextBorderSize = 1.0f;
        style.SeparatorTextPadding = new Vector2(12.0f, 2.0f);
    }

    private static void ApplyColorsToImGuiStyle(ImGuiStylePtr style, in EditorThemePalette p)
    {
        Span<Vector4> c = style.Colors;

        // Text
        c[(int)ImGuiCol.Text] = p.TextPrimary;
        c[(int)ImGuiCol.TextDisabled] = p.TextMuted;
        c[(int)ImGuiCol.TextSelectedBg] = new Vector4(p.SelectionBg.X, p.SelectionBg.Y, p.SelectionBg.Z, p.IsLightTheme ? 0.34f : 0.45f);
        c[(int)ImGuiCol.TextLink] = p.AccentBright;

        // Windows & surfaces
        c[(int)ImGuiCol.WindowBg] = p.BgPanel;
        c[(int)ImGuiCol.ChildBg] = p.BgSubPanel;
        c[(int)ImGuiCol.PopupBg] = p.BgPopup;
        c[(int)ImGuiCol.MenuBarBg] = p.BgChrome;
        c[(int)ImGuiCol.Border] = p.BorderSubtle;
        c[(int)ImGuiCol.BorderShadow] = Vector4.Zero;

        // Inputs & frames
        c[(int)ImGuiCol.FrameBg] = p.BgInput;
        c[(int)ImGuiCol.FrameBgHovered] = p.BgInputHover;
        c[(int)ImGuiCol.FrameBgActive] = p.BgInputActive;
        c[(int)ImGuiCol.InputTextCursor] = p.FocusBorder;

        // Title bars & docking
        c[(int)ImGuiCol.TitleBg] = p.BgChrome;
        c[(int)ImGuiCol.TitleBgActive] = p.BgChrome;
        c[(int)ImGuiCol.TitleBgCollapsed] = p.BgChrome;
        c[(int)ImGuiCol.DockingEmptyBg] = p.BgGutter;
        c[(int)ImGuiCol.DockingPreview] = new Vector4(p.AccentPrimary.X, p.AccentPrimary.Y, p.AccentPrimary.Z, 0.45f);

        // Tabs with Unity 7 2px accent overline
        c[(int)ImGuiCol.Tab] = p.TabInactive;
        c[(int)ImGuiCol.TabHovered] = p.TabHovered;
        c[(int)ImGuiCol.TabSelected] = p.TabActive;
        c[(int)ImGuiCol.TabSelectedOverline] = p.TabOverline;
        c[(int)ImGuiCol.TabDimmed] = p.TabInactive;
        c[(int)ImGuiCol.TabDimmedSelected] = p.TabActive;
        c[(int)ImGuiCol.TabDimmedSelectedOverline] = new Vector4(p.TabOverline.X, p.TabOverline.Y, p.TabOverline.Z, 0.50f);

        // Scrollbars
        c[(int)ImGuiCol.ScrollbarBg] = p.IsLightTheme
            ? new Vector4(p.BgPanel.X * 0.92f, p.BgPanel.Y * 0.92f, p.BgPanel.Z * 0.92f, 0.70f)
            : new Vector4(p.BgChrome.X, p.BgChrome.Y, p.BgChrome.Z, 0.55f);
        c[(int)ImGuiCol.ScrollbarGrab] = p.IsLightTheme
            ? new Vector4(0.62f, 0.62f, 0.62f, 0.90f)
            : new Vector4(0.36f, 0.36f, 0.36f, 0.92f);
        c[(int)ImGuiCol.ScrollbarGrabHovered] = p.IsLightTheme
            ? new Vector4(0.50f, 0.50f, 0.50f, 1.00f)
            : new Vector4(0.46f, 0.46f, 0.46f, 1.00f);
        c[(int)ImGuiCol.ScrollbarGrabActive] = p.AccentPrimary;

        // Interactive controls
        c[(int)ImGuiCol.CheckMark] = p.IsLightTheme ? p.AccentPrimary : p.AccentBright;
        c[(int)ImGuiCol.SliderGrab] = p.AccentPrimary;
        c[(int)ImGuiCol.SliderGrabActive] = p.AccentBright;

        c[(int)ImGuiCol.Button] = p.BgButton;
        c[(int)ImGuiCol.ButtonHovered] = p.BgButtonHover;
        c[(int)ImGuiCol.ButtonActive] = p.BgButtonActive;

        // Selectable / TreeNode selection highlight (kept high-contrast against ImGuiCol.Text on both dark & light themes)
        Vector4 headerSelected = p.IsLightTheme
            ? Blend(p.BgPanel, p.SelectionBg, 0.38f)
            : p.SelectionBg;
        Vector4 headerHovered = p.IsLightTheme
            ? Blend(p.BgPanel, p.SelectionBg, 0.24f)
            : p.RowHover;
        Vector4 headerActive = p.IsLightTheme
            ? Blend(p.BgPanel, p.SelectionBg, 0.50f)
            : p.AccentSoftHover;

        c[(int)ImGuiCol.Header] = headerSelected;
        c[(int)ImGuiCol.HeaderHovered] = headerHovered;
        c[(int)ImGuiCol.HeaderActive] = headerActive;

        // Separators, grips & trees
        c[(int)ImGuiCol.Separator] = p.IsLightTheme
            ? p.BorderSubtle
            : Blend(p.BgPanel, p.BorderSubtle, 0.55f);
        c[(int)ImGuiCol.SeparatorHovered] = new Vector4(p.FocusBorder.X, p.FocusBorder.Y, p.FocusBorder.Z, 0.78f);
        c[(int)ImGuiCol.SeparatorActive] = p.FocusBorder;

        c[(int)ImGuiCol.ResizeGrip] = new Vector4(p.BorderLight.X, p.BorderLight.Y, p.BorderLight.Z, 0.28f);
        c[(int)ImGuiCol.ResizeGripHovered] = new Vector4(p.FocusBorder.X, p.FocusBorder.Y, p.FocusBorder.Z, 0.78f);
        c[(int)ImGuiCol.ResizeGripActive] = p.FocusBorder;

        c[(int)ImGuiCol.TreeLines] = p.TreeLineColor;

        // Tables
        c[(int)ImGuiCol.TableHeaderBg] = p.BgSectionHeader;
        c[(int)ImGuiCol.TableBorderStrong] = p.BorderSubtle;
        c[(int)ImGuiCol.TableBorderLight] = new Vector4(p.BorderSubtle.X, p.BorderSubtle.Y, p.BorderSubtle.Z, 0.65f);
        c[(int)ImGuiCol.TableRowBg] = Vector4.Zero;
        c[(int)ImGuiCol.TableRowBgAlt] = p.IsLightTheme
            ? new Vector4(0.00f, 0.00f, 0.00f, 0.032f)
            : new Vector4(1.00f, 1.00f, 1.00f, 0.028f);

        // Modals & navigation
        c[(int)ImGuiCol.ModalWindowDimBg] = p.IsLightTheme
            ? new Vector4(0.10f, 0.10f, 0.12f, 0.42f)
            : new Vector4(0.04f, 0.04f, 0.05f, 0.64f);
        c[(int)ImGuiCol.NavCursor] = p.FocusBorder;
        c[(int)ImGuiCol.DragDropTarget] = p.AccentBright;
    }

    private static void ApplyCustomAccent(ref EditorThemePalette pal, Vector4 customRgb)
    {
        Vector4 accent = new(
            Math.Clamp(customRgb.X, 0.0f, 1.0f),
            Math.Clamp(customRgb.Y, 0.0f, 1.0f),
            Math.Clamp(customRgb.Z, 0.0f, 1.0f),
            1.0f);

        pal.AccentPrimary = accent;
        pal.FocusBorder = accent;
        pal.TabOverline = accent;
        pal.AccentBright = pal.IsLightTheme
            ? Blend(accent, Vector4.Zero, 0.16f)
            : Blend(accent, Vector4.One, 0.22f);
        pal.SelectionBg = pal.IsLightTheme
            ? accent
            : Blend(accent, Hex(0x181818), 0.22f);
        pal.AccentSoftBg = pal.SelectionBg;
        pal.AccentSoftHover = Blend(pal.SelectionBg, Vector4.One, 0.10f);
        pal.BgButtonActive = Blend(pal.BgButton, accent, 0.45f);
        pal.TextOnAccent = RelativeLuminance(pal.SelectionBg) > 0.56f
            ? Hex(0x090909)
            : Hex(0xFFFFFF);
    }

    private static void ApplyPlaymodeTint(ref EditorThemePalette pal, Vector4 tintColor)
    {
        Vector4 tint = new(
            Math.Clamp(tintColor.X, 0.0f, 1.0f),
            Math.Clamp(tintColor.Y, 0.0f, 1.0f),
            Math.Clamp(tintColor.Z, 0.0f, 1.0f),
            1.0f);

        float chromeStrength = pal.IsLightTheme ? 0.24f : 0.26f;
        float tabStrength = pal.IsLightTheme ? 0.16f : 0.18f;

        pal.BgChrome = Blend(pal.BgChrome, tint, chromeStrength);
        pal.BgGutter = Blend(pal.BgGutter, tint, chromeStrength * 0.85f);
        pal.TabInactive = Blend(pal.TabInactive, tint, tabStrength);
        pal.TabActive = Blend(pal.TabActive, tint, tabStrength * 0.75f);
    }

    private static EditorThemePalette CreateUnity7GraphitePalette()
    {
        return new EditorThemePalette
        {
            IsLightTheme = false,

            // Exact Unity 7.0 USS Dark Graphite surface ramp
            BgChrome = Hex(0x191919),
            BgGutter = Hex(0x141414),
            BgCanvas = Hex(0x191919),
            BgPanel = Hex(0x383838),
            BgPanelAlt = Hex(0x333333),
            BgSubPanel = Hex(0x2E2E2E),
            BgElevated = Hex(0x3E3E3E),
            BgSectionHeader = Hex(0x3E3E3E),
            BgCard = Hex(0x333333),
            BgCardHover = Hex(0x474747),
            BgOverlay = Hex(0x262626, 0.90f),
            BgPopup = Hex(0x313131, 0.98f),
            BgInput = Hex(0x2A2A2A),
            BgInputHover = Hex(0x343434),
            BgInputActive = Hex(0x263240),
            BgButton = Hex(0x515151),
            BgButtonHover = Hex(0x616161),
            BgButtonActive = Hex(0x46607C),

            TabInactive = Hex(0x353535),
            TabHovered = Hex(0x454545),
            TabActive = Hex(0x3C3C3C),
            TabOverline = Hex(0x3A79BB),
            SelectionBg = Hex(0x2C5D87),
            FocusBorder = Hex(0x3A79BB),
            ZebraRowEven = Hex(0x383838),
            ZebraRowOdd = Hex(0x3F3F3F),
            RowHover = Hex(0x474747),

            BorderSubtle = Hex(0x4C4C4C),
            BorderLight = Hex(0x666666),
            TreeLineColor = Hex(0x5E5E5E, 0.78f),

            TextPrimary = Hex(0xEEEEEE),
            TextSecondary = Hex(0xD2D2D2),
            TextMuted = Hex(0x8A8A8A),
            TextOnAccent = Hex(0xFFFFFF),

            AccentPrimary = Hex(0x3A79BB),
            AccentBright = Hex(0x4C7EFF),
            AccentSoftBg = Hex(0x2C5D87),
            AccentSoftHover = Hex(0x366D9C),

            Success = Hex(0x46A758),
            SuccessFill = Hex(0x2D7A3E),
            SuccessHover = Hex(0x38914B),
            SuccessActive = Hex(0x236231),

            Warning = Hex(0xF4BC02),
            WarningFill = Hex(0x9E7508),
            WarningHover = Hex(0xB8890D),
            WarningActive = Hex(0x805E06),

            Danger = Hex(0xD32222),
            DangerFill = Hex(0xA61D1D),
            DangerHover = Hex(0xC22525),
            DangerActive = Hex(0x851616),

            AxisX = Hex(0xE5484D),
            AxisXHover = Hex(0xF05E63),
            AxisY = Hex(0x46A758),
            AxisYHover = Hex(0x58B86A),
            AxisZ = Hex(0x3B82F6),
            AxisZHover = Hex(0x5596FA),

            KindModel3D = Hex(0x6CB4FF),
            KindSprite2D = Hex(0xF57CB8),
            KindRig2D = Hex(0xC792FF),
            KindVfx = Hex(0xFFA94D),
            KindLight = Hex(0xFAD655),
            KindCamera = Hex(0x56DCD2),
            KindText = Hex(0xD2DCEF),
            KindCollider = Hex(0x56D88C),
            KindMarker = Hex(0xD08AFF),
            KindUiContainer = Hex(0x6CB4FF),
            KindUiAction = Hex(0x52D194),
            KindUiInput = Hex(0xFAB857),
        };
    }

    private static EditorThemePalette CreateBringObsidianPalette()
    {
        // Preserves the legacy Bring Obsidian Studio dark slate palette verbatim.
        return new EditorThemePalette
        {
            IsLightTheme = false,

            BgChrome = new Vector4(0.067f, 0.075f, 0.090f, 1.00f),
            BgGutter = new Vector4(0.051f, 0.057f, 0.070f, 1.00f),
            BgCanvas = new Vector4(0.051f, 0.057f, 0.070f, 1.00f),
            BgPanel = new Vector4(0.090f, 0.098f, 0.118f, 1.00f),
            BgPanelAlt = new Vector4(0.080f, 0.088f, 0.106f, 1.00f),
            BgSubPanel = new Vector4(0.071f, 0.078f, 0.094f, 1.00f),
            BgElevated = new Vector4(0.122f, 0.133f, 0.161f, 1.00f),
            BgSectionHeader = new Vector4(0.122f, 0.133f, 0.161f, 1.00f),
            BgCard = new Vector4(0.110f, 0.120f, 0.145f, 1.00f),
            BgCardHover = new Vector4(0.145f, 0.161f, 0.196f, 1.00f),
            BgOverlay = new Vector4(0.055f, 0.063f, 0.082f, 0.88f),
            BgPopup = new Vector4(0.106f, 0.116f, 0.141f, 0.98f),
            BgInput = new Vector4(0.059f, 0.065f, 0.080f, 1.00f),
            BgInputHover = new Vector4(0.086f, 0.098f, 0.122f, 1.00f),
            BgInputActive = new Vector4(0.106f, 0.125f, 0.165f, 1.00f),
            BgButton = new Vector4(0.149f, 0.165f, 0.200f, 1.00f),
            BgButtonHover = new Vector4(0.196f, 0.218f, 0.267f, 1.00f),
            BgButtonActive = new Vector4(0.165f, 0.340f, 0.560f, 1.00f),

            TabInactive = new Vector4(0.067f, 0.075f, 0.092f, 1.00f),
            TabHovered = new Vector4(0.145f, 0.165f, 0.208f, 1.00f),
            TabActive = new Vector4(0.090f, 0.098f, 0.118f, 1.00f),
            TabOverline = new Vector4(0.231f, 0.565f, 0.965f, 1.00f),
            SelectionBg = new Vector4(0.157f, 0.322f, 0.525f, 0.92f),
            FocusBorder = new Vector4(0.231f, 0.565f, 0.965f, 1.00f),
            ZebraRowEven = new Vector4(0.090f, 0.098f, 0.118f, 1.00f),
            ZebraRowOdd = new Vector4(0.112f, 0.123f, 0.149f, 1.00f),
            RowHover = new Vector4(0.192f, 0.224f, 0.286f, 0.95f),

            BorderSubtle = new Vector4(0.180f, 0.200f, 0.247f, 0.85f),
            BorderLight = new Vector4(0.245f, 0.275f, 0.340f, 0.92f),
            TreeLineColor = new Vector4(0.220f, 0.247f, 0.306f, 0.72f),

            TextPrimary = new Vector4(0.918f, 0.933f, 0.957f, 1.00f),
            TextSecondary = new Vector4(0.640f, 0.678f, 0.745f, 1.00f),
            TextMuted = new Vector4(0.440f, 0.478f, 0.549f, 1.00f),
            TextOnAccent = Hex(0xFFFFFF),

            AccentPrimary = new Vector4(0.231f, 0.565f, 0.965f, 1.00f),
            AccentBright = new Vector4(0.353f, 0.706f, 1.000f, 1.00f),
            AccentSoftBg = new Vector4(0.157f, 0.322f, 0.525f, 0.92f),
            AccentSoftHover = new Vector4(0.196f, 0.400f, 0.647f, 0.96f),

            Success = new Vector4(0.220f, 0.780f, 0.470f, 1.00f),
            SuccessFill = new Vector4(0.137f, 0.525f, 0.306f, 1.00f),
            SuccessHover = new Vector4(0.173f, 0.620f, 0.365f, 1.00f),
            SuccessActive = new Vector4(0.110f, 0.431f, 0.247f, 1.00f),

            Warning = new Vector4(0.965f, 0.710f, 0.240f, 1.00f),
            WarningFill = new Vector4(0.698f, 0.467f, 0.114f, 1.00f),
            WarningHover = new Vector4(0.796f, 0.545f, 0.149f, 1.00f),
            WarningActive = new Vector4(0.580f, 0.380f, 0.086f, 1.00f),

            Danger = new Vector4(0.945f, 0.360f, 0.370f, 1.00f),
            DangerFill = new Vector4(0.706f, 0.204f, 0.220f, 1.00f),
            DangerHover = new Vector4(0.816f, 0.255f, 0.275f, 1.00f),
            DangerActive = new Vector4(0.580f, 0.157f, 0.173f, 1.00f),

            AxisX = new Vector4(0.796f, 0.263f, 0.282f, 1.00f),
            AxisXHover = new Vector4(0.886f, 0.333f, 0.353f, 1.00f),
            AxisY = new Vector4(0.243f, 0.635f, 0.341f, 1.00f),
            AxisYHover = new Vector4(0.310f, 0.725f, 0.412f, 1.00f),
            AxisZ = new Vector4(0.239f, 0.506f, 0.855f, 1.00f),
            AxisZHover = new Vector4(0.318f, 0.596f, 0.937f, 1.00f),

            KindModel3D = new Vector4(0.450f, 0.740f, 1.000f, 1.00f),
            KindSprite2D = new Vector4(0.960f, 0.500f, 0.720f, 1.00f),
            KindRig2D = new Vector4(0.780f, 0.560f, 1.000f, 1.00f),
            KindVfx = new Vector4(1.000f, 0.680f, 0.280f, 1.00f),
            KindLight = new Vector4(0.980f, 0.840f, 0.340f, 1.00f),
            KindCamera = new Vector4(0.340f, 0.860f, 0.820f, 1.00f),
            KindText = new Vector4(0.820f, 0.860f, 0.940f, 1.00f),
            KindCollider = new Vector4(0.340f, 0.850f, 0.550f, 1.00f),
            KindMarker = new Vector4(0.820f, 0.540f, 1.000f, 1.00f),
            KindUiContainer = new Vector4(0.450f, 0.740f, 1.000f, 1.00f),
            KindUiAction = new Vector4(0.320f, 0.820f, 0.580f, 1.00f),
            KindUiInput = new Vector4(0.980f, 0.720f, 0.340f, 1.00f),
        };
    }

    private static EditorThemePalette CreateMidnightSlatePalette()
    {
        return new EditorThemePalette
        {
            IsLightTheme = false,

            BgChrome = Hex(0x11161F),
            BgGutter = Hex(0x0B0F16),
            BgCanvas = Hex(0x11161F),
            BgPanel = Hex(0x1E2533),
            BgPanelAlt = Hex(0x1A202D),
            BgSubPanel = Hex(0x161C27),
            BgElevated = Hex(0x252E3F),
            BgSectionHeader = Hex(0x252E3F),
            BgCard = Hex(0x1B2230),
            BgCardHover = Hex(0x2C374C),
            BgOverlay = Hex(0x131924, 0.90f),
            BgPopup = Hex(0x1A212E, 0.98f),
            BgInput = Hex(0x141A24),
            BgInputHover = Hex(0x1C2433),
            BgInputActive = Hex(0x1C2D46),
            BgButton = Hex(0x2E394E),
            BgButtonHover = Hex(0x3A4863),
            BgButtonActive = Hex(0x295285),

            TabInactive = Hex(0x181E2A),
            TabHovered = Hex(0x283347),
            TabActive = Hex(0x222A3A),
            TabOverline = Hex(0x3B82F6),
            SelectionBg = Hex(0x244E7A),
            FocusBorder = Hex(0x3B82F6),
            ZebraRowEven = Hex(0x1E2533),
            ZebraRowOdd = Hex(0x242C3D),
            RowHover = Hex(0x2D384D),

            BorderSubtle = Hex(0x10151E),
            BorderLight = Hex(0x41506B),
            TreeLineColor = Hex(0x41506B, 0.74f),

            TextPrimary = Hex(0xEBF0F7),
            TextSecondary = Hex(0xBAC5D6),
            TextMuted = Hex(0x7B889E),
            TextOnAccent = Hex(0xFFFFFF),

            AccentPrimary = Hex(0x3B82F6),
            AccentBright = Hex(0x60A5FA),
            AccentSoftBg = Hex(0x244E7A),
            AccentSoftHover = Hex(0x2D5F94),

            Success = Hex(0x34D399),
            SuccessFill = Hex(0x1F8A5C),
            SuccessHover = Hex(0x27A46E),
            SuccessActive = Hex(0x186E49),

            Warning = Hex(0xFBBF24),
            WarningFill = Hex(0xA6740C),
            WarningHover = Hex(0xC28910),
            WarningActive = Hex(0x875D09),

            Danger = Hex(0xF87171),
            DangerFill = Hex(0xB42828),
            DangerHover = Hex(0xCE3232),
            DangerActive = Hex(0x911F1F),

            AxisX = Hex(0xE5484D),
            AxisXHover = Hex(0xF05E63),
            AxisY = Hex(0x3DB869),
            AxisYHover = Hex(0x4FCC7B),
            AxisZ = Hex(0x3B82F6),
            AxisZHover = Hex(0x5596FA),

            KindModel3D = Hex(0x74BCFF),
            KindSprite2D = Hex(0xF480B8),
            KindRig2D = Hex(0xC896FF),
            KindVfx = Hex(0xFFAE52),
            KindLight = Hex(0xFBD758),
            KindCamera = Hex(0x5ADFD5),
            KindText = Hex(0xD4DFEE),
            KindCollider = Hex(0x58DB8E),
            KindMarker = Hex(0xD28CFF),
            KindUiContainer = Hex(0x74BCFF),
            KindUiAction = Hex(0x52D496),
            KindUiInput = Hex(0xFCBA5A),
        };
    }

    private static EditorThemePalette CreateLightStudioPalette()
    {
        return new EditorThemePalette
        {
            IsLightTheme = true,

            // Unity 7 Light Studio ramp (lifted chrome for crisp text/icon legibility)
            BgChrome = Hex(0xAEAEAE),
            BgGutter = Hex(0x9C9C9C),
            BgCanvas = Hex(0xAEAEAE),
            BgPanel = Hex(0xC8C8C8),
            BgPanelAlt = Hex(0xC2C2C2),
            BgSubPanel = Hex(0xD6D6D6),
            BgElevated = Hex(0xD2D2D2),
            BgSectionHeader = Hex(0xD4D4D4),
            BgCard = Hex(0xD8D8D8),
            BgCardHover = Hex(0xE3E3E3),
            BgOverlay = Hex(0xDCDCDC, 0.92f),
            BgPopup = Hex(0xE2E2E2, 0.98f),
            BgInput = Hex(0xEDEDED),
            BgInputHover = Hex(0xF6F6F6),
            BgInputActive = Hex(0xFFFFFF),
            BgButton = Hex(0xDFDFDF),
            BgButtonHover = Hex(0xEAEAEA),
            BgButtonActive = Hex(0xB9D0EA),

            TabInactive = Hex(0xB6B6B6),
            TabHovered = Hex(0xC4C4C4),
            TabActive = Hex(0xCBCBCB),
            TabOverline = Hex(0x3A72B0),
            SelectionBg = Hex(0x3A72B0),
            FocusBorder = Hex(0x3A72B0),
            ZebraRowEven = Hex(0xC8C8C8),
            ZebraRowOdd = Hex(0xD3D3D3),
            RowHover = Hex(0xBDBDBD),

            BorderSubtle = Hex(0x939393),
            BorderLight = Hex(0x727272),
            TreeLineColor = Hex(0x808080, 0.78f),

            TextPrimary = Hex(0x090909),
            TextSecondary = Hex(0x262626),
            TextMuted = Hex(0x545454),
            TextOnAccent = Hex(0xFFFFFF),

            AccentPrimary = Hex(0x3A72B0),
            AccentBright = Hex(0x215896),
            AccentSoftBg = Hex(0x3A72B0),
            AccentSoftHover = Hex(0x2F629B),

            Success = Hex(0x1E7E3E),
            SuccessFill = Hex(0x278847),
            SuccessHover = Hex(0x2F9D53),
            SuccessActive = Hex(0x1D6B37),

            Warning = Hex(0x9E6700),
            WarningFill = Hex(0xC28208),
            WarningHover = Hex(0xD6910E),
            WarningActive = Hex(0x9E6805),

            Danger = Hex(0xB91C1C),
            DangerFill = Hex(0xC62828),
            DangerHover = Hex(0xDC3535),
            DangerActive = Hex(0x9E1E1E),

            AxisX = Hex(0xD13438),
            AxisXHover = Hex(0xE0464A),
            AxisY = Hex(0x2B8A3E),
            AxisYHover = Hex(0x379E4C),
            AxisZ = Hex(0x2563EB),
            AxisZHover = Hex(0x3B76F6),

            // Deeper saturated semantic icons for clear legibility on light #C8C8C8 panels
            KindModel3D = Hex(0x1D5FB8),
            KindSprite2D = Hex(0xB82E74),
            KindRig2D = Hex(0x7B32C4),
            KindVfx = Hex(0xC05A0A),
            KindLight = Hex(0x9A6B00),
            KindCamera = Hex(0x0F7A72),
            KindText = Hex(0x334155),
            KindCollider = Hex(0x1A7F46),
            KindMarker = Hex(0x8230C8),
            KindUiContainer = Hex(0x1D5FB8),
            KindUiAction = Hex(0x167D4F),
            KindUiInput = Hex(0xB86208),
        };
    }

    private static EditorThemePalette CreateHighContrastPalette()
    {
        return new EditorThemePalette
        {
            IsLightTheme = false,

            BgChrome = Hex(0x000000),
            BgGutter = Hex(0x000000),
            BgCanvas = Hex(0x000000),
            BgPanel = Hex(0x121212),
            BgPanelAlt = Hex(0x0D0D0D),
            BgSubPanel = Hex(0x080808),
            BgElevated = Hex(0x1E1E1E),
            BgSectionHeader = Hex(0x1E1E1E),
            BgCard = Hex(0x161616),
            BgCardHover = Hex(0x2A2A2A),
            BgOverlay = Hex(0x0A0A0A, 0.95f),
            BgPopup = Hex(0x101010, 0.99f),
            BgInput = Hex(0x000000),
            BgInputHover = Hex(0x161616),
            BgInputActive = Hex(0x0F2540),
            BgButton = Hex(0x242424),
            BgButtonHover = Hex(0x383838),
            BgButtonActive = Hex(0x1E62B0),

            TabInactive = Hex(0x0C0C0C),
            TabHovered = Hex(0x282828),
            TabActive = Hex(0x1C1C1C),
            TabOverline = Hex(0x4EA8FF),
            SelectionBg = Hex(0x1A5CA8),
            FocusBorder = Hex(0x4EA8FF),
            ZebraRowEven = Hex(0x121212),
            ZebraRowOdd = Hex(0x1C1C1C),
            RowHover = Hex(0x2B2B2B),

            BorderSubtle = Hex(0x787878),
            BorderLight = Hex(0xC0C0C0),
            TreeLineColor = Hex(0x909090, 0.90f),

            TextPrimary = Hex(0xFFFFFF),
            TextSecondary = Hex(0xE6E6E6),
            TextMuted = Hex(0xB4B4B4),
            TextOnAccent = Hex(0xFFFFFF),

            AccentPrimary = Hex(0x4EA8FF),
            AccentBright = Hex(0x80C4FF),
            AccentSoftBg = Hex(0x1A5CA8),
            AccentSoftHover = Hex(0x2570C7),

            Success = Hex(0x4ADE80),
            SuccessFill = Hex(0x167A3C),
            SuccessHover = Hex(0x1E964C),
            SuccessActive = Hex(0x10602E),

            Warning = Hex(0xFFD000),
            WarningFill = Hex(0x997400),
            WarningHover = Hex(0xB88C00),
            WarningActive = Hex(0x785A00),

            Danger = Hex(0xFF4D4D),
            DangerFill = Hex(0xB01818),
            DangerHover = Hex(0xCC2424),
            DangerActive = Hex(0x8A1212),

            AxisX = Hex(0xFF5252),
            AxisXHover = Hex(0xFF7070),
            AxisY = Hex(0x4ADE80),
            AxisYHover = Hex(0x6EE79A),
            AxisZ = Hex(0x4EA8FF),
            AxisZHover = Hex(0x74BDFF),

            KindModel3D = Hex(0x7CC4FF),
            KindSprite2D = Hex(0xFF88C8),
            KindRig2D = Hex(0xD4A2FF),
            KindVfx = Hex(0xFFB85C),
            KindLight = Hex(0xFFE066),
            KindCamera = Hex(0x66F0E6),
            KindText = Hex(0xFFFFFF),
            KindCollider = Hex(0x66EE99),
            KindMarker = Hex(0xE09EFF),
            KindUiContainer = Hex(0x7CC4FF),
            KindUiAction = Hex(0x66EAA8),
            KindUiInput = Hex(0xFFC466),
        };
    }

    private static Vector4 Hex(uint rgb, float alpha = 1.0f)
    {
        float r = ((rgb >> 16) & 0xFFu) / 255.0f;
        float g = ((rgb >> 8) & 0xFFu) / 255.0f;
        float b = (rgb & 0xFFu) / 255.0f;
        return new Vector4(r, g, b, alpha);
    }

    private static Vector4 Blend(Vector4 a, Vector4 b, float t)
    {
        float k = Math.Clamp(t, 0.0f, 1.0f);
        return new Vector4(
            a.X + (b.X - a.X) * k,
            a.Y + (b.Y - a.Y) * k,
            a.Z + (b.Z - a.Z) * k,
            a.W);
    }

    internal static float RelativeLuminance(Vector4 color)
    {
        return 0.2126f * color.X + 0.7152f * color.Y + 0.0722f * color.Z;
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

        FontRegular = AddFontWithOptionalIcons(io, interRegular, DefaultFontSize, lucideIcons, IconFontSize, iconOffsetY: RegularIconOffsetY);
        if (FontRegular.Handle == null)
        {
            io.Fonts.AddFontDefault();
            io.FontDefault = default;
            return;
        }

        FontSemiBold = interSemiBold != null && interSemiBold.Length > 0
            ? AddFontWithOptionalIcons(io, interSemiBold, SemiBoldFontSize, lucideIcons, IconFontSize, iconOffsetY: RegularIconOffsetY)
            : FontRegular;
        if (FontSemiBold.Handle == null)
        {
            FontSemiBold = FontRegular;
        }

        FontMono = jbMono != null && jbMono.Length > 0
            ? AddFontWithOptionalIcons(io, jbMono, MonoFontSize, lucideIcons, MonoFontSize, iconOffsetY: MonoIconOffsetY)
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
