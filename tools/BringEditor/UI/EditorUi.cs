using System;
using System.Collections.Generic;
using System.Numerics;
using BringEditor.Core;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Ui;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

/// <summary>
/// Canonical panel titles shared between DockBuilder and ImGui.Begin calls so tab icons and docking always stay in sync.
/// </summary>
public static class EditorPanels
{
    public const string Hierarchy = EditorIcons.FolderTree + " Hierarchy###Hierarchy";
    public const string Viewport = EditorIcons.Monitor + " Viewport###Viewport";
    public const string Inspector = EditorIcons.SlidersHorizontal + " Inspector###Inspector";
    public const string AssetBrowser = EditorIcons.FolderOpen + " Asset Browser###AssetBrowser";
    public const string Console = EditorIcons.Terminal + " Console###Console";
    public const string Preferences = EditorIcons.Settings + " Preferences###Preferences";
}

public enum AssetPickerValueStatus : byte
{
    None = 0,
    MatchedOption = 1,
    ResolvedCustom = 2,
    MissingOrInvalid = 3,
}

public readonly struct AssetPickerOption
{
    public readonly string Value;
    public readonly string DisplayLabel;
    public readonly string? Icon;
    public readonly string? Badge;
    public readonly string? Tooltip;

    public AssetPickerOption(
        string value,
        string? displayLabel = null,
        string? icon = null,
        string? badge = null,
        string? tooltip = null)
    {
        Value = value ?? string.Empty;
        DisplayLabel = string.IsNullOrEmpty(displayLabel) ? Value : displayLabel;
        Icon = icon;
        Badge = badge;
        Tooltip = tooltip;
    }
}

public readonly struct AssetPickerActionButton
{
    public readonly string Id;
    public readonly string Icon;
    public readonly string FullLabel;
    public readonly string? ShortLabel;
    public readonly string Tooltip;
    public readonly bool Enabled;

    public AssetPickerActionButton(
        string id,
        string icon,
        string fullLabel,
        string? shortLabel,
        string tooltip,
        bool enabled)
    {
        Id = id;
        Icon = icon;
        FullLabel = fullLabel;
        ShortLabel = shortLabel;
        Tooltip = tooltip;
        Enabled = enabled;
    }
}

public readonly struct AssetPickerResult
{
    public readonly bool Changed;
    public readonly string NewValue;
    public readonly bool ActionClicked;
    public readonly AssetPickerValueStatus Status;
    public readonly int MatchedOptionIndex;

    public AssetPickerResult(
        bool changed,
        string newValue,
        bool actionClicked,
        AssetPickerValueStatus status,
        int matchedOptionIndex)
    {
        Changed = changed;
        NewValue = newValue;
        ActionClicked = actionClicked;
        Status = status;
        MatchedOptionIndex = matchedOptionIndex;
    }
}

public readonly struct HierarchyRowResult
{
    public readonly bool SelectedClicked;
    public readonly bool VisibilityToggled;
    public readonly bool FocusClicked;
    public readonly bool ToggleExpandClicked;
    public readonly bool Hovered;

    public HierarchyRowResult(
        bool selectedClicked,
        bool visibilityToggled,
        bool focusClicked,
        bool hovered,
        bool toggleExpandClicked = false)
    {
        SelectedClicked = selectedClicked;
        VisibilityToggled = visibilityToggled;
        FocusClicked = focusClicked;
        ToggleExpandClicked = toggleExpandClicked;
        Hovered = hovered;
    }
}

/// <summary>
/// Reusable zero-OOP studio UI widgets and 2-column property grid primitives for Bring Editor.
/// Renders entirely inside the single batched Dear ImGui draw pass with zero extra GPU passes.
/// </summary>
public static unsafe class EditorUi
{
    private static readonly string[] s_smallCountStrings = BuildSmallCountStrings();

    private static string[] BuildSmallCountStrings()
    {
        var arr = new string[257];
        for (int i = 0; i < arr.Length; i++)
        {
            arr[i] = i.ToString();
        }

        return arr;
    }

    private static string GetCachedCountText(int count)
    {
        return (uint)count < (uint)s_smallCountStrings.Length
            ? s_smallCountStrings[count]
            : count.ToString();
    }
    public static float CenteredTextY(float minY, float containerHeight, float textHeight)
    {
        return MathF.Floor(minY + (containerHeight - textHeight) * 0.5f);
    }

    public static bool PushSemiBold(float sizeOverride = 0f)
    {
        if (!EditorTheme.HasCustomFonts || EditorTheme.FontSemiBold.Handle == null)
        {
            return false;
        }

        ImGui.PushFont(EditorTheme.FontSemiBold, sizeOverride > 0f ? sizeOverride : EditorTheme.SemiBoldFontSize);
        return true;
    }

    public static bool PushMono(float sizeOverride = 0f)
    {
        if (!EditorTheme.HasCustomFonts || EditorTheme.FontMono.Handle == null)
        {
            return false;
        }

        ImGui.PushFont(EditorTheme.FontMono, sizeOverride > 0f ? sizeOverride : EditorTheme.MonoFontSize);
        return true;
    }

    public static bool PushFontSize(float size)
    {
        if (!EditorTheme.HasCustomFonts || EditorTheme.FontRegular.Handle == null)
        {
            return false;
        }

        ImGui.PushFont(EditorTheme.FontRegular, size);
        return true;
    }

    public static void PopFont(bool pushed)
    {
        if (pushed)
        {
            ImGui.PopFont();
        }
    }

    internal const ImGuiHoveredFlags TooltipHoveredFlags = ImGuiHoveredFlags.DelayShort | ImGuiHoveredFlags.AllowWhenDisabled;

    public static void Tooltip(string? text)
    {
        if (string.IsNullOrEmpty(text) || !ImGui.IsItemHovered(TooltipHoveredFlags))
        {
            return;
        }

        DrawTooltipBody(text);
    }

    private static void DrawTooltipBody(string text)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(9f, 6f));
        if (ImGui.BeginTooltip())
        {
            ImGui.PushTextWrapPos(320f);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }

        ImGui.PopStyleVar();
    }

    public static void VerticalSeparator(float height = 18f, float horizontalPadding = 4f)
    {
        Vector2 pos = ImGui.GetCursorScreenPos();
        float lineH = ImGui.GetFrameHeight();
        float y0 = pos.Y + MathF.Max(0f, (lineH - height) * 0.5f);
        float x = pos.X + horizontalPadding;
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(x, y0),
            new Vector2(x, y0 + height),
            EditorTheme.ColorU32(EditorTheme.BorderSubtle),
            1.0f);
        ImGui.Dummy(new Vector2(horizontalPadding * 2f + 1f, lineH));
    }

    public static void DrawPillBadge(
        string text,
        Vector4 bgColor,
        Vector4 textColor,
        float padX = 7f,
        float padY = 2f,
        float containerHeight = 0f)
    {
        Vector2 textSize = ImGui.CalcTextSize(text);
        Vector2 size = new(textSize.X + padX * 2f, textSize.Y + padY * 2f);
        Vector2 pos = ImGui.GetCursorScreenPos();
        float frameH = containerHeight > 0f ? containerHeight : ImGui.GetFrameHeight();
        float offsetY = MathF.Round(MathF.Max(0f, (frameH - size.Y) * 0.5f));
        Vector2 min = new(pos.X, pos.Y + offsetY);
        Vector2 max = min + size;

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bgColor), size.Y * 0.5f);
        draw.AddText(
            new Vector2(MathF.Round(min.X + padX), CenteredTextY(min.Y, size.Y, textSize.Y)),
            EditorTheme.ColorU32(textColor),
            text);
        ImGui.Dummy(new Vector2(size.X, MathF.Max(frameH, size.Y)));
    }

    public static void DrawInspectorHeader(
        string icon,
        Vector4 iconColor,
        string title,
        string badgeText,
        Vector4 badgeColor,
        string? subtitle = null)
    {
        float scale = EditorTheme.ActiveScale;
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        bool hasSubtitle = !string.IsNullOrEmpty(subtitle);
        float cardH = hasSubtitle ? MathF.Round(54f * scale) : MathF.Round(42f * scale);
        float rounding = MathF.Max(3f, ImGui.GetStyle().ChildRounding);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + availW, min.Y + cardH);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.BgSectionHeader), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(EditorTheme.BorderSubtle), rounding, ImDrawFlags.None, 1f);

        // Left accent icon tile
        float iconBox = MathF.Round(28f * scale);
        float padX = MathF.Round(8f * scale);
        Vector2 iconMin = new(min.X + padX, MathF.Round(min.Y + (cardH - iconBox) * 0.5f));
        Vector2 iconMax = iconMin + new Vector2(iconBox, iconBox);
        draw.AddRectFilled(iconMin, iconMax, EditorTheme.ColorU32(iconColor, EditorTheme.IsLightTheme ? 0.14f : 0.18f), 4f);
        draw.AddRect(iconMin, iconMax, EditorTheme.ColorU32(iconColor, 0.48f), 4f, ImDrawFlags.None, 1f);

        Vector2 iconSz = ImGui.CalcTextSize(icon);
        draw.AddText(
            new Vector2(MathF.Round(iconMin.X + (iconBox - iconSz.X) * 0.5f), CenteredTextY(iconMin.Y, iconBox, iconSz.Y)),
            EditorTheme.ColorU32(iconColor),
            icon);

        // Badge pill on right
        Vector2 badgeTextSz = ImGui.CalcTextSize(badgeText);
        float badgePadX = MathF.Round(7f * scale);
        float badgeW = badgeTextSz.X + badgePadX * 2f;
        float badgeH = MathF.Round(badgeTextSz.Y + 4f);
        float topLineY = MathF.Round(min.Y + 8f * scale);
        Vector2 badgeMin = new(
            max.X - badgeW - padX,
            hasSubtitle ? topLineY : MathF.Round(min.Y + (cardH - badgeH) * 0.5f));
        Vector2 badgeMax = badgeMin + new Vector2(badgeW, badgeH);
        draw.AddRectFilled(badgeMin, badgeMax, EditorTheme.ColorU32(badgeColor, EditorTheme.IsLightTheme ? 0.14f : 0.18f), badgeH * 0.5f);
        draw.AddRect(badgeMin, badgeMax, EditorTheme.ColorU32(badgeColor, 0.48f), badgeH * 0.5f, ImDrawFlags.None, 1f);
        draw.AddText(
            new Vector2(MathF.Round(badgeMin.X + badgePadX), CenteredTextY(badgeMin.Y, badgeH, badgeTextSz.Y)),
            EditorTheme.ColorU32(badgeColor),
            badgeText);

        // Title & optional subtitle (clipped before badge)
        float textX = iconMax.X + MathF.Round(9f * scale);
        float textMaxX = MathF.Max(textX + 20f, badgeMin.X - 6f);
        bool boldPushed = PushSemiBold();
        Vector2 titleSz = ImGui.CalcTextSize(title);
        float titleY = hasSubtitle
            ? CenteredTextY(badgeMin.Y, badgeH, titleSz.Y)
            : CenteredTextY(min.Y, cardH, titleSz.Y);
        draw.PushClipRect(new Vector2(textX, min.Y), new Vector2(textMaxX, max.Y), true);
        draw.AddText(new Vector2(MathF.Round(textX), titleY), EditorTheme.ColorU32(EditorTheme.TextPrimary), title);
        draw.PopClipRect();
        PopFont(boldPushed);

        if (hasSubtitle)
        {
            draw.PushClipRect(new Vector2(textX, min.Y), new Vector2(max.X - padX, max.Y), true);
            draw.AddText(new Vector2(MathF.Round(textX), MathF.Round(min.Y + 30f * scale)), EditorTheme.ColorU32(EditorTheme.TextMuted), subtitle!);
            draw.PopClipRect();
        }

        ImGui.Dummy(new Vector2(availW, cardH));
        ImGui.Spacing();
    }

    public static bool BeginSection(string id, string icon, string title, bool defaultOpen = true)
    {
        return BeginSectionCore(id, title, icon, actionIcon: null, actionTooltip: null, out _, defaultOpen);
    }

    public static bool BeginSectionWithAction(
        string id,
        string title,
        string? icon,
        string actionIcon,
        string actionTooltip,
        out bool actionClicked,
        bool defaultOpen = true)
    {
        return BeginSectionCore(id, title, icon, actionIcon, actionTooltip, out actionClicked, defaultOpen);
    }

    private static bool BeginSectionCore(
        string id,
        string title,
        string? icon,
        string? actionIcon,
        string? actionTooltip,
        out bool actionClicked,
        bool defaultOpen)
    {
        actionClicked = false;
        uint storageId = ImGui.GetID(id);
        ImGuiStoragePtr storage = ImGui.GetStateStorage();
        bool isOpen = storage.GetBool(storageId, defaultOpen);

        float scale = EditorTheme.ActiveScale;
        float availW = MathF.Max(60f, ImGui.GetContentRegionAvail().X);
        float headerH = MathF.Round(MathF.Max(22f * scale, ImGui.GetFrameHeight() + 2f));
        float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
        bool hasAction = !string.IsNullOrEmpty(actionIcon);
        float actionW = hasAction ? MathF.Min(MathF.Round(24f * scale), availW * 0.3f) : 0f;
        float mainHitW = MathF.Max(32f, availW - actionW);

        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + availW, min.Y + headerH);

        ImGui.PushID(id);
        bool headerClicked = ImGui.InvisibleButton("##sec_hdr", new Vector2(mainHitW, headerH));
        bool headerHovered = ImGui.IsItemHovered();

        bool actionHovered = false;
        Vector2 actionMin = new(max.X - actionW, min.Y);
        if (hasAction)
        {
            ImGui.SameLine(0f, 0f);
            actionClicked = ImGui.InvisibleButton("##sec_act", new Vector2(actionW, headerH));
            actionHovered = ImGui.IsItemHovered();
            Tooltip(actionTooltip);
        }

        ImGui.PopID();

        if (headerClicked)
        {
            isOpen = !isOpen;
            storage.SetBool(storageId, isOpen);
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector4 bg = headerHovered ? EditorTheme.BgCardHover : EditorTheme.BgSectionHeader;
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(EditorTheme.BorderSubtle), rounding, ImDrawFlags.None, 1f);

        if (isOpen)
        {
            draw.AddRectFilled(
                new Vector2(min.X + 1f, min.Y + 3f),
                new Vector2(min.X + 3f, max.Y - 3f),
                EditorTheme.ColorU32(EditorTheme.AccentPrimary),
                1.0f);
        }

        string chevron = isOpen ? EditorIcons.ChevronDown : EditorIcons.ChevronRight;
        Vector2 chevSz = ImGui.CalcTextSize(chevron);
        float chevX = min.X + MathF.Round(8f * scale);
        draw.AddText(
            new Vector2(MathF.Round(chevX), CenteredTextY(min.Y, headerH, chevSz.Y)),
            EditorTheme.ColorU32(EditorTheme.TextSecondary),
            chevron);

        float labelX = chevX + chevSz.X + MathF.Round(4f * scale);
        float labelMaxX = hasAction ? actionMin.X - 4f : max.X - 6f;
        draw.PushClipRect(new Vector2(labelX, min.Y), new Vector2(MathF.Max(labelX + 12f, labelMaxX), max.Y), true);

        if (!string.IsNullOrEmpty(icon))
        {
            Vector2 icSz = ImGui.CalcTextSize(icon);
            draw.AddText(
                new Vector2(MathF.Round(labelX), CenteredTextY(min.Y, headerH, icSz.Y)),
                EditorTheme.ColorU32(isOpen ? EditorTheme.AccentPrimary : EditorTheme.TextSecondary),
                icon);
            labelX += icSz.X + MathF.Round(6f * scale);
        }

        bool bold = PushSemiBold();
        Vector2 textSz = ImGui.CalcTextSize(title);
        draw.AddText(
            new Vector2(MathF.Round(labelX), CenteredTextY(min.Y, headerH, textSz.Y)),
            EditorTheme.ColorU32(EditorTheme.TextPrimary),
            title);
        PopFont(bold);
        draw.PopClipRect();

        if (hasAction)
        {
            Vector2 actInnerMin = new(actionMin.X + 2f, min.Y + 2f);
            Vector2 actInnerMax = new(max.X - 2f, max.Y - 2f);
            if (actionHovered)
            {
                draw.AddRectFilled(actInnerMin, actInnerMax, EditorTheme.ColorU32(EditorTheme.BgButtonHover), 3f);
            }

            Vector2 actSz = ImGui.CalcTextSize(actionIcon!);
            draw.AddText(
                new Vector2(MathF.Round(actionMin.X + (actionW - actSz.X) * 0.5f), CenteredTextY(min.Y, headerH, actSz.Y)),
                EditorTheme.ColorU32(actionHovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary),
                actionIcon!);
        }

        if (isOpen)
        {
            ImGui.Dummy(new Vector2(0f, 2f));
        }

        return isOpen;
    }

    public static void EndSection()
    {
        ImGui.Dummy(new Vector2(0f, 4f));
    }

    public static void DrawZebraRowBackground(int rowIndex, float rowHeight, bool enabled = true)
    {
        if (!enabled || (rowIndex & 1) == 0 || rowHeight <= 0f)
        {
            return;
        }

        Vector2 cursor = ImGui.GetCursorScreenPos();
        Vector2 winPos = ImGui.GetWindowPos();
        float x0 = winPos.X;
        float rightEdge = cursor.X + ImGui.GetContentRegionAvail().X + ImGui.GetStyle().WindowPadding.X;
        float x1 = MathF.Min(winPos.X + ImGui.GetWindowWidth(), rightEdge);
        if (x1 <= x0)
        {
            return;
        }

        ImGui.GetWindowDrawList().AddRectFilled(
            new Vector2(x0, cursor.Y),
            new Vector2(x1, cursor.Y + rowHeight),
            EditorTheme.ColorU32(EditorTheme.ZebraRowOdd));
    }

    /// <summary>
    /// Renders a collapsible Hierarchy section header (e.g. Objects, Colliders, Markers) sharing the exact
    /// disclosure chevron glyph, vertical centerline, count pill, and hover styling used by parent rows below it.
    /// </summary>
    public static bool DrawHierarchyGroupHeader(
        string id,
        string icon,
        Vector4 iconColor,
        string title,
        int itemCount,
        bool isExpanded,
        out bool toggled,
        bool disclosureLocked = false)
    {
        float scale = EditorTheme.ActiveScale;
        float rowH = MathF.Round(MathF.Max(22f * scale, ImGui.GetFrameHeight()));
        Vector2 rowStart = ImGui.GetCursorScreenPos();
        float availW = MathF.Max(40f, ImGui.GetContentRegionAvail().X);
        float rowRightX = rowStart.X + availW;

        Vector2 winPos = ImGui.GetWindowPos();
        float bandMinX = winPos.X;
        float rightContentEdge = rowRightX + ImGui.GetStyle().WindowPadding.X;
        float bandMaxX = MathF.Min(winPos.X + ImGui.GetWindowWidth(), rightContentEdge);
        Vector2 bandMin = new(bandMinX, rowStart.Y);
        Vector2 bandMax = new(MathF.Max(bandMinX + 1f, bandMaxX), rowStart.Y + rowH);

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f));
        bool clicked = ImGui.InvisibleButton(id, new Vector2(availW, rowH));
        bool hovered = ImGui.IsItemHovered();
        bool tooltipHovered = ImGui.IsItemHovered(TooltipHoveredFlags);
        ImGui.PopStyleVar();

        toggled = !disclosureLocked && clicked;
        if (tooltipHovered && disclosureLocked)
        {
            DrawTooltipBody("Expanded by active search filter");
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        if (hovered && !disclosureLocked)
        {
            draw.AddRectFilled(bandMin, bandMax, EditorTheme.ColorU32(EditorTheme.RowHover));
        }
        else
        {
            draw.AddRectFilled(bandMin, bandMax, EditorTheme.ColorU32(EditorTheme.BgSectionHeader, EditorTheme.IsLightTheme ? 0.55f : 0.45f));
        }

        // 1. Disclosure chevron aligned identically to parent row chevrons
        float chevW = MathF.Round(18f * scale);
        float chevGap = MathF.Round(2f * scale);
        string chevIcon = isExpanded ? EditorIcons.ChevronDown : EditorIcons.ChevronRight;
        Vector2 chevSz = ImGui.CalcTextSize(chevIcon);
        Vector4 collapsedAccent = EditorTheme.IsLightTheme ? EditorTheme.AccentPrimary : EditorTheme.AccentBright;
        Vector4 chevCol = disclosureLocked
            ? EditorTheme.TextMuted
            : (hovered
                ? EditorTheme.TextPrimary
                : (isExpanded ? EditorTheme.TextSecondary : collapsedAccent));
        draw.AddText(
            new Vector2(MathF.Round(rowStart.X + (chevW - chevSz.X) * 0.5f), CenteredTextY(rowStart.Y, rowH, chevSz.Y)),
            EditorTheme.ColorU32(chevCol),
            chevIcon);

        // 2. Right-aligned count pill
        string countText = GetCachedCountText(Math.Max(0, itemCount));
        bool countFont = PushMono(11.0f);
        Vector2 countSz = ImGui.CalcTextSize(countText);
        PopFont(countFont);
        float pillPadX = MathF.Round(5f * scale);
        float pillW = MathF.Max(MathF.Round(18f * scale), countSz.X + pillPadX * 2f);
        float pillH = MathF.Round(MathF.Min(rowH - 4f, countSz.Y + 2f));
        float rightEdge = rowRightX - MathF.Round(4f * scale);

        // 3. Section icon + SemiBold title
        float iconX = rowStart.X + chevW + chevGap;
        Vector2 iconSz = ImGui.CalcTextSize(icon);
        float titleX = iconX + iconSz.X + MathF.Round(6f * scale);
        bool canDrawCount = (rightEdge - pillW) >= titleX + MathF.Round(22f * scale);
        float titleRightEdge = canDrawCount ? (rightEdge - pillW - MathF.Round(5f * scale)) : rightEdge;

        if (iconX < rowRightX)
        {
            Vector4 icCol = itemCount > 0 ? iconColor : EditorTheme.TextMuted;
            draw.PushClipRect(new Vector2(rowStart.X, rowStart.Y), new Vector2(rowRightX, rowStart.Y + rowH), true);
            draw.AddText(
                new Vector2(MathF.Round(iconX), CenteredTextY(rowStart.Y, rowH, iconSz.Y)),
                EditorTheme.ColorU32(icCol),
                icon);
            draw.PopClipRect();
        }

        float titleMaxW = titleRightEdge - titleX;
        if (titleMaxW > 2f)
        {
            bool bold = PushSemiBold();
            string clippedTitle = TruncateTextWithEllipsis(title, titleMaxW);
            Vector2 titleSz = ImGui.CalcTextSize(clippedTitle);
            draw.PushClipRect(new Vector2(titleX, rowStart.Y), new Vector2(titleRightEdge, rowStart.Y + rowH), true);
            draw.AddText(
                new Vector2(MathF.Round(titleX), CenteredTextY(rowStart.Y, rowH, titleSz.Y)),
                EditorTheme.ColorU32(EditorTheme.TextPrimary),
                clippedTitle);
            draw.PopClipRect();
            PopFont(bold);
        }

        if (canDrawCount)
        {
            Vector2 pMin = new(MathF.Round(rightEdge - pillW), MathF.Round(rowStart.Y + (rowH - pillH) * 0.5f));
            Vector2 pMax = new(pMin.X + pillW, pMin.Y + pillH);
            draw.AddRectFilled(pMin, pMax, EditorTheme.ColorU32(EditorTheme.BgSubPanel), pillH * 0.5f);
            draw.AddRect(pMin, pMax, EditorTheme.ColorU32(EditorTheme.BorderSubtle), pillH * 0.5f, ImDrawFlags.None, 1f);
            bool cFont = PushMono(11.0f);
            draw.AddText(
                new Vector2(MathF.Round(pMin.X + (pillW - countSz.X) * 0.5f), CenteredTextY(pMin.Y, pillH, countSz.Y)),
                EditorTheme.ColorU32(itemCount > 0 ? EditorTheme.TextSecondary : EditorTheme.TextMuted),
                countText);
            PopFont(cFont);
        }

        return isExpanded;
    }

    /// <summary>
    /// Renders a pixel-aligned full-width hierarchy row (used by Level Objects/Colliders/Markers and UI Widgets)
    /// where the zebra stripe, selection highlight, hover band, optional disclosure chevron, optional eye toggle,
    /// kind icon, ellipsized name, optional collapsed descendant pill, and optional hover focus button all share
    /// one exact vertical centerline with zero Selectable offset drift.
    /// </summary>
    public static HierarchyRowResult DrawHierarchyRow(
        int rowIndex,
        int depth,
        string icon,
        Vector4 iconColor,
        string label,
        bool selected,
        bool muted,
        bool showEye,
        ref bool visible,
        bool showFocusButton,
        string? contextPopupId = null,
        string? tooltip = null,
        bool hasChildren = false,
        bool isExpanded = true,
        bool reserveDisclosureSlot = false,
        int hiddenDescendantCount = 0,
        bool disclosureLocked = false,
        bool hiddenByAncestor = false)
    {
        float scale = EditorTheme.ActiveScale;
        float rowH = MathF.Round(ImGui.GetFrameHeight());
        Vector2 rowStart = ImGui.GetCursorScreenPos();
        float availW = MathF.Max(40f, ImGui.GetContentRegionAvail().X);
        float rowRightX = rowStart.X + availW;

        Vector2 winPos = ImGui.GetWindowPos();
        float bandMinX = winPos.X;
        float rightContentEdge = rowRightX + ImGui.GetStyle().WindowPadding.X;
        float bandMaxX = MathF.Min(winPos.X + ImGui.GetWindowWidth(), rightContentEdge);
        Vector2 bandMin = new(bandMinX, rowStart.Y);
        Vector2 bandMax = new(MathF.Max(bandMinX + 1f, bandMaxX), rowStart.Y + rowH);

        bool showDisclosureSlot = hasChildren || reserveDisclosureSlot;
        float chevW = showDisclosureSlot ? MathF.Round(18f * scale) : 0f;
        float chevGap = showDisclosureSlot ? MathF.Round(2f * scale) : 0f;
        float eyeW = showEye ? MathF.Round(20f * scale) : 0f;
        Vector2 iconSz = ImGui.CalcTextSize(icon);
        float eyeToIconGap = showEye ? MathF.Round(5f * scale) : MathF.Round(2f * scale);
        float iconToNameGap = MathF.Round(6f * scale);
        float minContentW = chevW + chevGap + eyeW + eyeToIconGap + iconSz.X + iconToNameGap + MathF.Round(16f * scale);
        float maxIndentPx = MathF.Max(0f, availW - minContentW);
        float indentPx = MathF.Min(Math.Max(0, depth) * MathF.Round(14f * scale), maxIndentPx);

        Vector2 chevMin = new(rowStart.X + indentPx, rowStart.Y);
        Vector2 chevMax = new(MathF.Min(rowRightX, chevMin.X + chevW), rowStart.Y + rowH);
        float clampedChevW = MathF.Max(0f, chevMax.X - chevMin.X);
        bool canShowChevron = hasChildren && clampedChevW >= 4f;

        float afterChevX = showDisclosureSlot ? (chevMax.X + chevGap) : (rowStart.X + indentPx);
        Vector2 eyeMin = new(afterChevX, rowStart.Y);
        Vector2 eyeMax = new(MathF.Min(rowRightX, eyeMin.X + eyeW), rowStart.Y + rowH);
        float clampedEyeW = MathF.Max(0f, eyeMax.X - eyeMin.X);
        bool canShowEye = showEye && clampedEyeW >= 4f;

        float iconX = showEye
            ? (eyeMax.X + eyeToIconGap)
            : (afterChevX + eyeToIconGap);
        float nameX = iconX + iconSz.X + iconToNameGap;

        float focusW = showFocusButton ? MathF.Min(MathF.Round(20f * scale), availW) : 0f;
        Vector2 focusMin = new(MathF.Max(rowStart.X, rowRightX - focusW), rowStart.Y);
        Vector2 focusMax = new(focusMin.X + focusW, rowStart.Y + rowH);
        bool canShowFocus = showFocusButton && focusW > 0f && focusMin.X >= iconX + iconSz.X + MathF.Round(4f * scale);

        Vector2 mouse = ImGui.GetMousePos();
        bool bandHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) &&
            mouse.X >= rowStart.X && mouse.X < rowRightX &&
            mouse.Y >= rowStart.Y && mouse.Y < rowStart.Y + rowH;

        bool chevClicked = false;
        bool chevHovered = false;
        bool chevPopupHovered = false;
        bool chevTooltipHovered = false;

        bool eyeClicked = false;
        bool eyeHovered = false;
        bool eyePopupHovered = false;
        bool eyeTooltipHovered = false;

        bool focusClicked = false;
        bool focusHovered = false;
        bool focusPopupHovered = false;
        bool focusTooltipHovered = false;

        bool rowClicked;
        bool rowHovered;
        bool rowPopupHovered;
        bool rowTooltipHovered;

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f));

        if (canShowChevron && !disclosureLocked)
        {
            ImGui.SetCursorScreenPos(chevMin);
            chevClicked = ImGui.InvisibleButton("##hchev", new Vector2(clampedChevW, rowH));
            chevHovered = ImGui.IsItemHovered();
            chevPopupHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByPopup);
            chevTooltipHovered = ImGui.IsItemHovered(TooltipHoveredFlags);
        }

        if (canShowEye)
        {
            ImGui.SetCursorScreenPos(eyeMin);
            eyeClicked = ImGui.InvisibleButton("##heye", new Vector2(clampedEyeW, rowH));
            eyeHovered = ImGui.IsItemHovered();
            eyePopupHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByPopup);
            eyeTooltipHovered = ImGui.IsItemHovered(TooltipHoveredFlags);
        }

        if (canShowFocus && (bandHovered || chevHovered || eyeHovered))
        {
            ImGui.SetCursorScreenPos(focusMin);
            focusClicked = ImGui.InvisibleButton("##hfoc", new Vector2(focusW, rowH));
            focusHovered = ImGui.IsItemHovered();
            focusPopupHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByPopup);
            focusTooltipHovered = ImGui.IsItemHovered(TooltipHoveredFlags);
        }

        ImGui.SetCursorScreenPos(rowStart);
        rowClicked = ImGui.InvisibleButton("##hrow", new Vector2(availW, rowH));
        rowHovered = ImGui.IsItemHovered();
        rowPopupHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByPopup);
        rowTooltipHovered = ImGui.IsItemHovered(TooltipHoveredFlags);

        ImGui.PopStyleVar();

        bool lockedChevHovered = canShowChevron &&
            disclosureLocked &&
            rowTooltipHovered &&
            mouse.X >= chevMin.X && mouse.X < chevMax.X &&
            mouse.Y >= chevMin.Y && mouse.Y < chevMax.Y;

        if (lockedChevHovered)
        {
            DrawTooltipBody("Expanded by active search filter");
        }
        else if (chevTooltipHovered)
        {
            string chevTip = isExpanded
                ? (hiddenDescendantCount > 0
                    ? $"Collapse ({hiddenDescendantCount} {(hiddenDescendantCount == 1 ? "child" : "descendants")})"
                    : "Collapse")
                : (hiddenDescendantCount > 0
                    ? $"Expand ({hiddenDescendantCount} hidden)"
                    : "Expand");
            DrawTooltipBody(chevTip);
        }
        else if (eyeTooltipHovered)
        {
            string eyeTip;
            if (hiddenByAncestor)
            {
                eyeTip = visible
                    ? "Hidden by parent (local: Visible — click to also hide locally)"
                    : "Hidden (and parent is hidden — click to show when parent is visible)";
            }
            else if (hasChildren)
            {
                eyeTip = visible ? "Hide item & children in viewport" : "Show item & children in viewport";
            }
            else
            {
                eyeTip = visible ? "Hide in viewport" : "Show in viewport";
            }

            DrawTooltipBody(eyeTip);
        }
        else if (focusTooltipHovered)
        {
            DrawTooltipBody("Focus / Frame in Viewport (F)");
        }
        else if (rowTooltipHovered && !string.IsNullOrEmpty(tooltip))
        {
            DrawTooltipBody(tooltip);
        }

        bool anyHover = rowHovered || chevHovered || eyeHovered || focusHovered;
        bool anyPopupHover = rowPopupHovered || chevPopupHovered || eyePopupHovered || focusPopupHovered;
        ImGuiIOPtr io = ImGui.GetIO();
        float dragThreshold = io.MouseDragThreshold;
        if (!string.IsNullOrEmpty(contextPopupId) &&
            anyPopupHover &&
            ImGui.IsMouseReleased(ImGuiMouseButton.Right) &&
            io.MouseDragMaxDistanceSqr[(int)ImGuiMouseButton.Right] < dragThreshold * dragThreshold)
        {
            ImGui.OpenPopup(contextPopupId);
        }

        bool visibilityToggled = false;
        if (eyeClicked)
        {
            visible = !visible;
            visibilityToggled = true;
        }

        bool rowDoubleClicked = hasChildren &&
            !disclosureLocked &&
            rowHovered &&
            !chevHovered &&
            !eyeHovered &&
            !focusHovered &&
            ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
        bool toggleExpandClicked = !disclosureLocked && (chevClicked || rowDoubleClicked);
        bool selectedClicked = rowClicked && !chevClicked && !eyeClicked && !focusClicked;

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        bool darkSelected = selected && !EditorTheme.IsLightTheme;

        // 1. Edge-to-edge row fill (Selected > Hovered > Alternating Zebra)
        if (selected)
        {
            Vector4 selFill = EditorTheme.IsLightTheme
                ? new Vector4(
                    EditorTheme.BgPanel.X + (EditorTheme.SelectionBg.X - EditorTheme.BgPanel.X) * 0.38f,
                    EditorTheme.BgPanel.Y + (EditorTheme.SelectionBg.Y - EditorTheme.BgPanel.Y) * 0.38f,
                    EditorTheme.BgPanel.Z + (EditorTheme.SelectionBg.Z - EditorTheme.BgPanel.Z) * 0.38f,
                    1.0f)
                : EditorTheme.SelectionBg;
            draw.AddRectFilled(bandMin, bandMax, EditorTheme.ColorU32(selFill));
            draw.AddRectFilled(
                new Vector2(bandMin.X, bandMin.Y),
                new Vector2(bandMin.X + 2.5f, bandMax.Y),
                EditorTheme.ColorU32(EditorTheme.FocusBorder));
        }
        else if (anyHover)
        {
            draw.AddRectFilled(bandMin, bandMax, EditorTheme.ColorU32(EditorTheme.RowHover));
        }
        else if (EditorPreferencesSystem.Current.AlternatingRows && (rowIndex & 1) == 1)
        {
            draw.AddRectFilled(bandMin, bandMax, EditorTheme.ColorU32(EditorTheme.ZebraRowOdd));
        }

        // 2. Disclosure chevron for parent rows (matches top-level section chevrons)
        if (canShowChevron)
        {
            if (chevHovered && !disclosureLocked)
            {
                draw.AddRectFilled(
                    new Vector2(chevMin.X + 1f, chevMin.Y + 1f),
                    new Vector2(chevMax.X - 1f, chevMax.Y - 1f),
                    EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.7f),
                    3f);
            }

            string chevIcon = isExpanded ? EditorIcons.ChevronDown : EditorIcons.ChevronRight;
            Vector2 chevSz = ImGui.CalcTextSize(chevIcon);
            Vector4 collapsedAccent = EditorTheme.IsLightTheme ? EditorTheme.AccentPrimary : EditorTheme.AccentBright;
            Vector4 chevCol = darkSelected
                ? EditorTheme.TextOnAccent
                : (disclosureLocked
                    ? EditorTheme.TextMuted
                    : (chevHovered
                        ? EditorTheme.TextPrimary
                        : (isExpanded ? EditorTheme.TextSecondary : collapsedAccent)));
            draw.PushClipRect(chevMin, chevMax, true);
            draw.AddText(
                new Vector2(MathF.Round(chevMin.X + (clampedChevW - chevSz.X) * 0.5f), CenteredTextY(rowStart.Y, rowH, chevSz.Y)),
                EditorTheme.ColorU32(chevCol),
                chevIcon);
            draw.PopClipRect();
        }

        // 3. Eye toggle icon
        if (canShowEye)
        {
            if (eyeHovered)
            {
                draw.AddRectFilled(
                    new Vector2(eyeMin.X + 1f, eyeMin.Y + 1f),
                    new Vector2(eyeMax.X - 1f, eyeMax.Y - 1f),
                    EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.7f),
                    3f);
            }

            bool effectivelyVisible = visible && !hiddenByAncestor;
            string eyeIcon = effectivelyVisible ? EditorIcons.Eye : EditorIcons.EyeOff;
            Vector2 eyeSz = ImGui.CalcTextSize(eyeIcon);
            Vector4 eyeCol;
            if (effectivelyVisible)
            {
                eyeCol = darkSelected
                    ? EditorTheme.TextOnAccent
                    : (eyeHovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary);
            }
            else if (eyeHovered)
            {
                eyeCol = EditorTheme.Warning;
            }
            else if (visible && hiddenByAncestor)
            {
                eyeCol = darkSelected
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.58f)
                    : new Vector4(
                        EditorTheme.TextMuted.X,
                        EditorTheme.TextMuted.Y,
                        EditorTheme.TextMuted.Z,
                        EditorTheme.IsLightTheme ? 0.62f : 0.56f);
            }
            else
            {
                eyeCol = darkSelected
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.72f)
                    : EditorTheme.TextMuted;
            }

            draw.PushClipRect(eyeMin, eyeMax, true);
            draw.AddText(
                new Vector2(MathF.Round(eyeMin.X + (clampedEyeW - eyeSz.X) * 0.5f), CenteredTextY(rowStart.Y, rowH, eyeSz.Y)),
                EditorTheme.ColorU32(eyeCol),
                eyeIcon);
            draw.PopClipRect();
        }

        // 4. Object / widget type icon
        if (iconX < rowRightX)
        {
            Vector4 resolvedIconCol = muted
                ? (darkSelected
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.68f)
                    : EditorTheme.TextMuted)
                : iconColor;
            draw.PushClipRect(new Vector2(rowStart.X, rowStart.Y), new Vector2(rowRightX, rowStart.Y + rowH), true);
            draw.AddText(
                new Vector2(MathF.Round(iconX), CenteredTextY(rowStart.Y, rowH, iconSz.Y)),
                EditorTheme.ColorU32(resolvedIconCol),
                icon);
            draw.PopClipRect();
        }

        // 5. Optional compact hidden-descendant count badge on collapsed parents
        bool showCollapsedBadge = hasChildren && !isExpanded && hiddenDescendantCount > 0;
        float badgeW = 0f;
        float badgeH = 0f;
        string badgeText = string.Empty;
        Vector2 badgeTextSz = Vector2.Zero;
        if (showCollapsedBadge)
        {
            badgeText = GetCachedCountText(hiddenDescendantCount);
            bool badgeFont = PushMono(11.0f);
            badgeTextSz = ImGui.CalcTextSize(badgeText);
            PopFont(badgeFont);
            float badgePadX = MathF.Round(5f * scale);
            badgeW = MathF.Max(MathF.Round(18f * scale), badgeTextSz.X + badgePadX * 2f);
            badgeH = MathF.Round(MathF.Min(rowH - 4f, badgeTextSz.Y + 2f));
        }

        float rightCursorX = (canShowFocus && anyHover)
            ? focusMin.X - MathF.Round(4f * scale)
            : rowRightX - MathF.Round(4f * scale);
        bool canDrawCollapsedBadge = showCollapsedBadge && (rightCursorX - badgeW) >= nameX + MathF.Round(18f * scale);

        // 6. Cleanly ellipsized object / widget name on the exact same vertical centerline
        float nameRightEdge = canDrawCollapsedBadge
            ? (rightCursorX - badgeW - MathF.Round(5f * scale))
            : rightCursorX;
        float nameMaxW = nameRightEdge - nameX;
        if (nameMaxW > 2f)
        {
            string clippedName = TruncateTextWithEllipsis(label, nameMaxW);
            Vector2 nameSz = ImGui.CalcTextSize(clippedName);
            Vector4 nameCol = muted
                ? (darkSelected
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.72f)
                    : EditorTheme.TextMuted)
                : (darkSelected ? EditorTheme.TextOnAccent : EditorTheme.TextPrimary);
            draw.PushClipRect(new Vector2(nameX, rowStart.Y), new Vector2(nameRightEdge, rowStart.Y + rowH), true);
            draw.AddText(
                new Vector2(MathF.Round(nameX), CenteredTextY(rowStart.Y, rowH, nameSz.Y)),
                EditorTheme.ColorU32(nameCol),
                clippedName);
            draw.PopClipRect();
        }

        if (canDrawCollapsedBadge)
        {
            Vector2 bMin = new(MathF.Round(rightCursorX - badgeW), MathF.Round(rowStart.Y + (rowH - badgeH) * 0.5f));
            Vector2 bMax = new(bMin.X + badgeW, bMin.Y + badgeH);
            Vector4 pillBg = darkSelected
                ? new Vector4(1f, 1f, 1f, 0.18f)
                : EditorTheme.BgPanelAlt;
            Vector4 pillBorder = darkSelected
                ? new Vector4(1f, 1f, 1f, 0.30f)
                : EditorTheme.BorderSubtle;
            Vector4 pillTxt = darkSelected
                ? EditorTheme.TextOnAccent
                : EditorTheme.TextSecondary;
            draw.AddRectFilled(bMin, bMax, EditorTheme.ColorU32(pillBg), badgeH * 0.5f);
            draw.AddRect(bMin, bMax, EditorTheme.ColorU32(pillBorder), badgeH * 0.5f, ImDrawFlags.None, 1f);
            bool badgeFont = PushMono(11.0f);
            draw.AddText(
                new Vector2(MathF.Round(bMin.X + (badgeW - badgeTextSz.X) * 0.5f), CenteredTextY(bMin.Y, badgeH, badgeTextSz.Y)),
                EditorTheme.ColorU32(pillTxt),
                badgeText);
            PopFont(badgeFont);
        }

        // 7. Optional right-aligned Focus button on hover
        if (canShowFocus && anyHover)
        {
            if (focusHovered)
            {
                draw.AddRectFilled(
                    new Vector2(focusMin.X + 1f, focusMin.Y + 1f),
                    new Vector2(focusMax.X - 1f, focusMax.Y - 1f),
                    EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.85f),
                    3f);
            }

            Vector2 focSz = ImGui.CalcTextSize(EditorIcons.Focus);
            Vector4 focCol = focusHovered
                ? EditorTheme.AccentBright
                : (darkSelected ? EditorTheme.TextOnAccent : EditorTheme.TextSecondary);
            draw.AddText(
                new Vector2(MathF.Round(focusMin.X + (focusW - focSz.X) * 0.5f), CenteredTextY(rowStart.Y, rowH, focSz.Y)),
                EditorTheme.ColorU32(focCol),
                EditorIcons.Focus);
        }

        return new HierarchyRowResult(selectedClicked, visibilityToggled, focusClicked, anyHover, toggleExpandClicked);
    }

    public static void DrawModifiedAccentBar(Vector2 min, Vector2 max)
    {
        float y0 = min.Y + 1f;
        float y1 = MathF.Max(y0 + 2f, max.Y - 1f);
        ImGui.GetWindowDrawList().AddRectFilled(
            new Vector2(min.X, y0),
            new Vector2(min.X + 2f, y1),
            EditorTheme.ColorU32(EditorTheme.AccentPrimary));
    }

    public static void DrawWrappedEmptyState(string icon, string title, string subtitle)
    {
        float availW = MathF.Max(80f, ImGui.GetContentRegionAvail().X);
        float pad = 10f;
        float wrapW = MathF.Max(48f, availW - pad * 2f);

        ImGui.Dummy(new Vector2(0f, 6f));
        ImGui.Indent(pad);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapW);

        if (!string.IsNullOrEmpty(icon) || !string.IsNullOrEmpty(title))
        {
            if (!string.IsNullOrEmpty(icon))
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextMuted);
                ImGui.TextUnformatted(icon);
                ImGui.PopStyleColor();
                if (!string.IsNullOrEmpty(title))
                {
                    ImGui.SameLine(0f, 6f);
                }
            }

            if (!string.IsNullOrEmpty(title))
            {
                bool bold = PushSemiBold();
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextPrimary);
                ImGui.TextWrapped(title);
                ImGui.PopStyleColor();
                PopFont(bold);
            }
        }

        if (!string.IsNullOrEmpty(subtitle))
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextMuted);
            ImGui.TextWrapped(subtitle);
            ImGui.PopStyleColor();
        }

        ImGui.PopTextWrapPos();
        ImGui.Unindent(pad);
    }

    public static bool BeginViewportOverlay(string id, Vector2 topLeft, float opacity, bool border = true)
    {
        float clampedAlpha = Math.Clamp(opacity, 0.25f, 1.0f);
        Vector4 bg = new(EditorTheme.BgOverlay.X, EditorTheme.BgOverlay.Y, EditorTheme.BgOverlay.Z, clampedAlpha);
        Vector4 borderCol = EditorTheme.IsLightTheme
            ? new Vector4(EditorTheme.BorderSubtle.X, EditorTheme.BorderSubtle.Y, EditorTheme.BorderSubtle.Z, 0.90f)
            : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.55f);

        ImGui.SetCursorScreenPos(topLeft);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, bg);
        ImGui.PushStyleColor(ImGuiCol.Border, borderCol);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, MathF.Max(4f, ImGui.GetStyle().ChildRounding + 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(5f, 4f));

        ImGuiChildFlags childFlags = ImGuiChildFlags.AlwaysAutoResize |
                                     ImGuiChildFlags.AutoResizeX |
                                     ImGuiChildFlags.AutoResizeY |
                                     ImGuiChildFlags.AlwaysUseWindowPadding;
        if (border)
        {
            childFlags |= ImGuiChildFlags.Borders;
        }

        ImGuiWindowFlags winFlags = ImGuiWindowFlags.NoScrollbar |
                                    ImGuiWindowFlags.NoScrollWithMouse |
                                    ImGuiWindowFlags.NoSavedSettings;
        return ImGui.BeginChild(id, Vector2.Zero, childFlags, winFlags);
    }

    public static void EndViewportOverlay()
    {
        ImGui.EndChild();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);
    }

    public static bool OverlayIconButton(string id, string icon, string tooltip, bool active, float size = 26f)
    {
        float scaledSize = MathF.Round(size * EditorTheme.ActiveScale);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + scaledSize, min.Y + scaledSize);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##ov_ibtn", new Vector2(scaledSize, scaledSize));
        bool hovered = ImGui.IsItemHovered();
        bool held = ImGui.IsItemActive();
        ImGui.PopID();
        Tooltip(tooltip);

        float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();

        Vector4 iconCol;
        if (active)
        {
            Vector4 bg = hovered ? EditorTheme.AccentSoftHover : EditorTheme.SelectionBg;
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
            draw.AddRect(min, max, EditorTheme.ColorU32(EditorTheme.FocusBorder), rounding, ImDrawFlags.None, 1f);
            iconCol = EditorTheme.TextOnAccent;
        }
        else if (held)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.BgButtonActive), rounding);
            iconCol = EditorTheme.TextPrimary;
        }
        else if (hovered)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.85f), rounding);
            iconCol = EditorTheme.TextPrimary;
        }
        else
        {
            iconCol = EditorTheme.TextSecondary;
        }

        Vector2 sz = ImGui.CalcTextSize(icon);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (scaledSize - sz.X) * 0.5f), CenteredTextY(min.Y, scaledSize, sz.Y)),
            EditorTheme.ColorU32(iconCol),
            icon);

        return clicked;
    }

    public static bool OverlayToggleChip(string id, string icon, string label, bool active, string tooltip)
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
        bool clicked = ImGui.InvisibleButton("##ov_chip", new Vector2(w, height));
        bool hovered = ImGui.IsItemHovered();
        bool held = ImGui.IsItemActive();
        ImGui.PopID();
        Tooltip(tooltip);

        float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
        Vector4 bg;
        Vector4 border;
        Vector4 textCol;
        if (active)
        {
            bg = hovered ? EditorTheme.AccentSoftHover : EditorTheme.SelectionBg;
            border = EditorTheme.FocusBorder;
            textCol = EditorTheme.TextOnAccent;
        }
        else if (held)
        {
            bg = EditorTheme.BgButtonActive;
            border = EditorTheme.BorderLight;
            textCol = EditorTheme.TextPrimary;
        }
        else if (hovered)
        {
            bg = EditorTheme.BgButtonHover;
            border = EditorTheme.BorderLight;
            textCol = EditorTheme.TextPrimary;
        }
        else
        {
            bg = new Vector4(EditorTheme.BgButton.X, EditorTheme.BgButton.Y, EditorTheme.BgButton.Z, 0.55f);
            border = EditorTheme.BorderSubtle;
            textCol = EditorTheme.TextSecondary;
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (w - textSz.X) * 0.5f), CenteredTextY(min.Y, height, textSz.Y)),
            EditorTheme.ColorU32(textCol),
            display);

        return clicked;
    }

    public static bool DrawAccentSwatch(string id, Vector4 color, bool selected, string tooltip, float size = 22f)
    {
        float scaledSize = MathF.Round(size * EditorTheme.ActiveScale);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + scaledSize, min.Y + scaledSize);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##swatch", new Vector2(scaledSize, scaledSize));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();
        Tooltip(tooltip);

        float rounding = MathF.Max(3f, ImGui.GetStyle().FrameRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(new Vector4(color.X, color.Y, color.Z, 1.0f)), rounding);

        if (selected)
        {
            draw.AddRect(
                new Vector2(min.X - 1.5f, min.Y - 1.5f),
                new Vector2(max.X + 1.5f, max.Y + 1.5f),
                EditorTheme.ColorU32(EditorTheme.TextPrimary),
                rounding + 1f,
                ImDrawFlags.None,
                1.75f);

            Vector4 checkCol = EditorTheme.RelativeLuminance(color) > 0.55f
                ? new Vector4(0.06f, 0.06f, 0.06f, 1.0f)
                : new Vector4(1.00f, 1.00f, 1.00f, 1.0f);
            Vector2 checkSz = ImGui.CalcTextSize(EditorIcons.Check);
            draw.AddText(
                new Vector2(MathF.Round(min.X + (scaledSize - checkSz.X) * 0.5f), CenteredTextY(min.Y, scaledSize, checkSz.Y)),
                EditorTheme.ColorU32(checkCol),
                EditorIcons.Check);
        }
        else
        {
            Vector4 borderCol = hovered ? EditorTheme.TextPrimary : EditorTheme.BorderSubtle;
            draw.AddRect(min, max, EditorTheme.ColorU32(borderCol), rounding, ImDrawFlags.None, hovered ? 1.5f : 1.0f);
        }

        return clicked;
    }

    public static bool PanelHeaderLockButton(string id, ref bool locked, string tooltip)
    {
        float size = MathF.Round(MathF.Max(20f * EditorTheme.ActiveScale, ImGui.GetFrameHeight()));
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + size, min.Y + size);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##lock_btn", new Vector2(size, size));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        if (clicked)
        {
            locked = !locked;
        }

        Tooltip(tooltip);

        float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        string icon = locked ? EditorIcons.Lock : EditorIcons.Unlock;

        Vector4 iconCol;
        if (locked)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(hovered ? EditorTheme.AccentSoftHover : EditorTheme.SelectionBg), rounding);
            draw.AddRect(min, max, EditorTheme.ColorU32(EditorTheme.FocusBorder), rounding, ImDrawFlags.None, 1f);
            iconCol = EditorTheme.TextOnAccent;
        }
        else if (hovered)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.BgButtonHover), rounding);
            iconCol = EditorTheme.TextPrimary;
        }
        else
        {
            iconCol = EditorTheme.TextMuted;
        }

        Vector2 sz = ImGui.CalcTextSize(icon);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (size - sz.X) * 0.5f), CenteredTextY(min.Y, size, sz.Y)),
            EditorTheme.ColorU32(iconCol),
            icon);

        return clicked;
    }

    public static bool BeginPropertyGrid(string id, float labelColumnWidth = 114f)
    {
        ImGuiTableFlags flags = ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings;
        if (!ImGui.BeginTable(id, 2, flags))
        {
            return false;
        }

        ImGui.TableSetupColumn("PropertyLabel", ImGuiTableColumnFlags.WidthFixed, labelColumnWidth);
        ImGui.TableSetupColumn("PropertyValue", ImGuiTableColumnFlags.WidthStretch);
        return true;
    }

    public static void EndPropertyGrid()
    {
        ImGui.EndTable();
    }

    public static void PropertyRow(string label, string? tooltip = null)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextSecondary);
        ImGui.TextUnformatted(label);
        ImGui.PopStyleColor();
        Tooltip(tooltip);

        ImGui.TableSetColumnIndex(1);
        ImGui.SetNextItemWidth(-1f);
    }

    public static bool PropertyText(string label, ref FixedString64 text, out bool committed, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGuiFieldHelpers.InputFixed64("##v", ref text);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyText(string label, ref FixedString256 text, out bool committed, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGuiFieldHelpers.InputFixed256("##v", ref text);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyText(string label, ref string text, uint maxLength, out bool committed, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGui.InputText("##v", ref text, maxLength);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyCombo(string label, ref int current, string[] items, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGui.Combo("##v", ref current, items, items.Length);
        ImGui.PopID();
        return changed;
    }

    /// <summary>
    /// Computes Dear ImGui slider/drag flags that always preserve manual keyboard entry (never setting
    /// <see cref="ImGuiSliderFlags.NoInput"/>) while clamping typed values whenever an explicit range is supplied.
    /// </summary>
    public static ImGuiSliderFlags ComputeNumericSliderFlags(float min, float max, bool clampZeroRange = false)
    {
        if (float.IsFinite(min) && float.IsFinite(max))
        {
            if (min < max)
            {
                return ImGuiSliderFlags.ClampOnInput;
            }

            if (clampZeroRange && min == max)
            {
                return ImGuiSliderFlags.AlwaysClamp;
            }
        }

        return ImGuiSliderFlags.None;
    }

    /// <summary>
    /// Integer overload of <see cref="ComputeNumericSliderFlags(float, float, bool)"/>.
    /// </summary>
    public static ImGuiSliderFlags ComputeNumericSliderFlags(int min, int max, bool clampZeroRange = false)
    {
        if (min < max)
        {
            return ImGuiSliderFlags.ClampOnInput;
        }

        if (clampZeroRange && min == max)
        {
            return ImGuiSliderFlags.AlwaysClamp;
        }

        return ImGuiSliderFlags.None;
    }

    internal static float ComputeSliderDragSpeed(float min, float max)
    {
        float span = max - min;
        return float.IsFinite(span) && span > 0f
            ? Math.Clamp(span * 0.005f, 1e-5f, 0.5f)
            : 0.05f;
    }

    /// <summary>
    /// Standalone numeric float field supporting single-click keyboard entry (via
    /// <see cref="ImGuiIO.ConfigDragClickToInputText"/>), click-and-drag scrubbing, range clamping on manual input,
    /// and non-finite input rejection.
    /// </summary>
    public static bool NumericDragFloat(
        string id,
        ref float value,
        out bool committed,
        float speed = 0.05f,
        float min = 0f,
        float max = 0f,
        string format = "%.3f",
        bool clampZeroRange = false)
    {
        float prev = value;
        ImGuiSliderFlags flags = ComputeNumericSliderFlags(min, max, clampZeroRange);
        bool changed = ImGui.DragFloat(id, ref value, speed, min, max, format, flags);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        if (changed && !float.IsFinite(value))
        {
            value = prev;
            changed = false;
        }

        return changed;
    }

    /// <summary>
    /// Standalone numeric integer field supporting single-click keyboard entry (via
    /// <see cref="ImGuiIO.ConfigDragClickToInputText"/>), click-and-drag scrubbing, and range clamping on manual input.
    /// </summary>
    public static bool NumericDragInt(
        string id,
        ref int value,
        out bool committed,
        float speed = 1f,
        int min = 0,
        int max = 0,
        string format = "%d",
        bool clampZeroRange = false)
    {
        ImGuiSliderFlags flags = ComputeNumericSliderFlags(min, max, clampZeroRange);
        bool changed = ImGui.DragInt(id, ref value, speed, min, max, format, flags);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        return changed;
    }

    public static bool PropertyFloat(
        string label,
        ref float value,
        out bool committed,
        float speed = 0.05f,
        float min = 0f,
        float max = 0f,
        string format = "%.3f",
        string? tooltip = null,
        bool clampZeroRange = false)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = NumericDragFloat("##v", ref value, out committed, speed, min, max, format, clampZeroRange);
        ImGui.PopID();
        return changed;
    }

    public static bool PropertySliderFloat(
        string label,
        ref float value,
        float min,
        float max,
        out bool committed,
        string format = "%.3f",
        string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);

        float prev = value;
        bool clampZero = float.IsFinite(min) && float.IsFinite(max) && min == max;
        ImGuiSliderFlags flags = ComputeNumericSliderFlags(min, max, clampZero);
        uint focusKey = ImGui.GetID("##dc_focus");
        ImGuiStoragePtr storage = ImGui.GetStateStorage();

        bool changed;
        float availW = ImGui.GetContentRegionAvail().X;
        if (availW >= 120f)
        {
            const float Gap = 4f;
            float numW = Math.Clamp(availW * 0.36f, 58f, 80f);
            float sliderW = MathF.Max(48f, availW - numW - Gap);
            ImGuiIOPtr io = ImGui.GetIO();
            bool ctrlOrCmd = io.KeyCtrl || (io.ConfigMacOSXBehaviors && io.KeySuper);
            int focusMode = storage.GetInt(focusKey, 0);

            ImGui.PushItemFlag(ImGuiItemFlags.NoTabStop, true);
            ImGui.SetNextItemWidth(sliderW);
            bool sliderChanged = ImGui.SliderFloat("##s", ref value, min, max, string.Empty, flags | ImGuiSliderFlags.NoInput);
            bool sliderDeactivated = ImGui.IsItemDeactivatedAfterEdit();
            if (sliderChanged && !float.IsFinite(value))
            {
                value = prev;
                sliderChanged = false;
            }

            bool sliderHovered = ImGui.IsItemHovered();
            if (sliderHovered && ctrlOrCmd && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                value = prev;
                sliderChanged = false;
                focusMode = 2;
                storage.SetInt(focusKey, 2);
            }
            else if (sliderHovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                focusMode = 1;
                storage.SetInt(focusKey, 1);
            }

            ImGui.PopItemFlag();

            if (focusMode != 0 && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                focusMode = 0;
                storage.SetInt(focusKey, 0);
            }

            if (focusMode == 2)
            {
                value = prev;
                sliderChanged = false;
                sliderDeactivated = false;
            }

            ImGui.SameLine(0f, Gap);
            if (focusMode != 0 && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                storage.SetInt(focusKey, 0);
                ImGui.SetKeyboardFocusHere();
            }

            ImGui.SetNextItemWidth(numW);
            bool numChanged = NumericDragFloat(
                "##v",
                ref value,
                out bool numDeactivated,
                ComputeSliderDragSpeed(min, max),
                min,
                max,
                format,
                clampZero);

            changed = sliderChanged || numChanged;
            committed = sliderDeactivated || numDeactivated;
        }
        else
        {
            int focusStage = storage.GetInt(focusKey, 0);
            if (focusStage == 1 && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                focusStage = 0;
                storage.SetInt(focusKey, 0);
            }

            if (focusStage == 2)
            {
                focusStage = 0;
                storage.SetInt(focusKey, 0);
                ImGui.SetKeyboardFocusHere();
            }

            ImGui.SetNextItemWidth(-1f);
            changed = ImGui.SliderFloat("##v", ref value, min, max, format, flags);
            committed = ImGui.IsItemDeactivatedAfterEdit();
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                storage.SetInt(focusKey, 1);
            }
            else if (focusStage == 1 && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                storage.SetInt(focusKey, 2);
            }

            if (changed && !float.IsFinite(value))
            {
                value = prev;
                changed = false;
            }
        }

        ImGui.PopID();
        return changed;
    }

    public static bool PropertySliderInt(
        string label,
        ref int value,
        int min,
        int max,
        out bool committed,
        string format = "%d",
        string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);

        bool clampZero = min == max;
        ImGuiSliderFlags flags = ComputeNumericSliderFlags(min, max, clampZero);
        uint focusKey = ImGui.GetID("##dc_focus");
        ImGuiStoragePtr storage = ImGui.GetStateStorage();

        bool changed;
        float availW = ImGui.GetContentRegionAvail().X;
        if (availW >= 120f)
        {
            const float Gap = 4f;
            int prev = value;
            float numW = Math.Clamp(availW * 0.34f, 52f, 72f);
            float sliderW = MathF.Max(48f, availW - numW - Gap);
            ImGuiIOPtr io = ImGui.GetIO();
            bool ctrlOrCmd = io.KeyCtrl || (io.ConfigMacOSXBehaviors && io.KeySuper);
            int focusMode = storage.GetInt(focusKey, 0);

            ImGui.PushItemFlag(ImGuiItemFlags.NoTabStop, true);
            ImGui.SetNextItemWidth(sliderW);
            bool sliderChanged = ImGui.SliderInt("##s", ref value, min, max, string.Empty, flags | ImGuiSliderFlags.NoInput);
            bool sliderDeactivated = ImGui.IsItemDeactivatedAfterEdit();
            bool sliderHovered = ImGui.IsItemHovered();
            if (sliderHovered && ctrlOrCmd && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                value = prev;
                sliderChanged = false;
                focusMode = 2;
                storage.SetInt(focusKey, 2);
            }
            else if (sliderHovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                focusMode = 1;
                storage.SetInt(focusKey, 1);
            }

            ImGui.PopItemFlag();

            if (focusMode != 0 && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                focusMode = 0;
                storage.SetInt(focusKey, 0);
            }

            if (focusMode == 2)
            {
                value = prev;
                sliderChanged = false;
                sliderDeactivated = false;
            }

            ImGui.SameLine(0f, Gap);
            if (focusMode != 0 && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                storage.SetInt(focusKey, 0);
                ImGui.SetKeyboardFocusHere();
            }

            ImGui.SetNextItemWidth(numW);
            bool numChanged = NumericDragInt("##v", ref value, out bool numDeactivated, 0.25f, min, max, format, clampZero);

            changed = sliderChanged || numChanged;
            committed = sliderDeactivated || numDeactivated;
        }
        else
        {
            int focusStage = storage.GetInt(focusKey, 0);
            if (focusStage == 1 && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                focusStage = 0;
                storage.SetInt(focusKey, 0);
            }

            if (focusStage == 2)
            {
                focusStage = 0;
                storage.SetInt(focusKey, 0);
                ImGui.SetKeyboardFocusHere();
            }

            ImGui.SetNextItemWidth(-1f);
            changed = ImGui.SliderInt("##v", ref value, min, max, format, flags);
            committed = ImGui.IsItemDeactivatedAfterEdit();
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                storage.SetInt(focusKey, 1);
            }
            else if (focusStage == 1 && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                storage.SetInt(focusKey, 2);
            }
        }

        ImGui.PopID();
        return changed;
    }

    public static bool PropertyInt(string label, ref int value, out bool committed, int step = 1, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGui.InputInt("##v", ref value, step);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyDragInt(
        string label,
        ref int value,
        out bool committed,
        float speed = 1f,
        int min = 0,
        int max = 0,
        string? tooltip = null,
        bool clampZeroRange = false)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = NumericDragInt("##v", ref value, out committed, speed, min, max, "%d", clampZeroRange);
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyBool(string label, ref bool value, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGui.Checkbox("##v", ref value);
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyByteBool(string label, ref byte flag, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGuiFieldHelpers.CheckboxByte("##v", ref flag);
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyColor4(string label, ref ColorF color, out bool committed, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGuiFieldHelpers.EditColor4("##v", ref color);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyColor3(string label, ref ColorF color, out bool committed, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool changed = ImGuiFieldHelpers.EditColor3("##v", ref color);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.PopID();
        return changed;
    }

    public static bool PropertyLayerMask(string label, ref uint mask, out bool committed, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        ImGui.PushID(label);
        bool mono = PushMono();
        bool changed = ImGuiFieldHelpers.EditLayerMask("##v", ref mask, out committed);
        PopFont(mono);
        ImGui.PopID();
        return changed;
    }

    /// <summary>
    /// Studio-grade RGB color-coded X / Y / Z vector control (clicking X/Y/Z resets that component).
    /// </summary>
    public static bool PropertyVec3(
        string label,
        ref Vec3 value,
        out bool committed,
        float speed = 0.05f,
        float resetValue = 0f,
        float min = 0f,
        float max = 0f,
        string format = "%.2f",
        string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        return DrawVec3Control(label, ref value, out committed, speed, resetValue, min, max, format);
    }

    public static bool PropertyVec2(
        string label,
        ref Vec2 value,
        out bool committed,
        float speed = 0.05f,
        float resetValue = 0f,
        float min = 0f,
        float max = 0f,
        string format = "%.2f",
        string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        return DrawVec2Control(label, ref value, out committed, speed, resetValue, min, max, format);
    }

    public static bool PropertyVec4(
        string label,
        ref Vec4 value,
        out bool committed,
        float speed = 0.02f,
        Vec4 resetValue = default,
        float min = 0f,
        float max = 0f,
        string format = "%.2f",
        string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        return DrawVec4Control(label, ref value, out committed, speed, resetValue, min, max, format);
    }

    public static bool PropertyEdges4(string label, ref UiEdges edges, out bool committed, float speed = 1f, string? tooltip = null)
    {
        PropertyRow(label, tooltip);
        bool changed = false;
        committed = false;

        ImGui.PushID(label);
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        float gap = 5f;
        float pairW = MathF.Max(46f, (availW - gap) * 0.5f);
        float tagW = 18f;
        float dragW = MathF.Max(26f, pairW - tagW - 1f);

        // Row 1: Left / Right
        changed |= DrawTaggedAxisFloat("L", "##L", ref edges.Left, EditorTheme.BgElevated, EditorTheme.BgButtonHover, tagW, dragW, speed, 0f, 0f, "%.0f", 0f, ref committed);
        ImGui.SameLine(0f, gap);
        changed |= DrawTaggedAxisFloat("R", "##R", ref edges.Right, EditorTheme.BgElevated, EditorTheme.BgButtonHover, tagW, dragW, speed, 0f, 0f, "%.0f", 0f, ref committed);

        // Row 2: Top / Bottom
        changed |= DrawTaggedAxisFloat("T", "##T", ref edges.Top, EditorTheme.BgElevated, EditorTheme.BgButtonHover, tagW, dragW, speed, 0f, 0f, "%.0f", 0f, ref committed);
        ImGui.SameLine(0f, gap);
        changed |= DrawTaggedAxisFloat("B", "##B", ref edges.Bottom, EditorTheme.BgElevated, EditorTheme.BgButtonHover, tagW, dragW, speed, 0f, 0f, "%.0f", 0f, ref committed);

        ImGui.PopID();
        return changed;
    }

    public static bool DrawVec3Control(
        string id,
        ref Vec3 value,
        out bool committed,
        float speed = 0.05f,
        float resetValue = 0f,
        float min = 0f,
        float max = 0f,
        string format = "%.2f")
    {
        bool changed = false;
        committed = false;

        ImGui.PushID(id);
        float availW = MathF.Max(115f, ImGui.GetContentRegionAvail().X);
        float groupGap = 3f;
        float cellW = MathF.Max(36f, (availW - groupGap * 2f) / 3f);
        float pillW = 16f;
        float dragW = MathF.Max(20f, cellW - pillW - 1f);

        float x = value.X;
        float y = value.Y;
        float z = value.Z;

        changed |= DrawTaggedAxisFloat("X", "##X", ref x, EditorTheme.AxisX, EditorTheme.AxisXHover, pillW, dragW, speed, min, max, format, resetValue, ref committed);
        ImGui.SameLine(0f, groupGap);
        changed |= DrawTaggedAxisFloat("Y", "##Y", ref y, EditorTheme.AxisY, EditorTheme.AxisYHover, pillW, dragW, speed, min, max, format, resetValue, ref committed);
        ImGui.SameLine(0f, groupGap);
        changed |= DrawTaggedAxisFloat("Z", "##Z", ref z, EditorTheme.AxisZ, EditorTheme.AxisZHover, pillW, dragW, speed, min, max, format, resetValue, ref committed);

        if (changed)
        {
            value = new Vec3(x, y, z);
        }

        ImGui.PopID();
        return changed;
    }

    public static bool DrawVec2Control(
        string id,
        ref Vec2 value,
        out bool committed,
        float speed = 0.05f,
        float resetValue = 0f,
        float min = 0f,
        float max = 0f,
        string format = "%.2f")
    {
        bool changed = false;
        committed = false;

        ImGui.PushID(id);
        float availW = MathF.Max(100f, ImGui.GetContentRegionAvail().X);
        float groupGap = 5f;
        float cellW = MathF.Max(46f, (availW - groupGap) * 0.5f);
        float pillW = 18f;
        float dragW = MathF.Max(26f, cellW - pillW - 1f);

        float x = value.X;
        float y = value.Y;

        changed |= DrawTaggedAxisFloat("X", "##X", ref x, EditorTheme.AxisX, EditorTheme.AxisXHover, pillW, dragW, speed, min, max, format, resetValue, ref committed);
        ImGui.SameLine(0f, groupGap);
        changed |= DrawTaggedAxisFloat("Y", "##Y", ref y, EditorTheme.AxisY, EditorTheme.AxisYHover, pillW, dragW, speed, min, max, format, resetValue, ref committed);

        if (changed)
        {
            value = new Vec2(x, y);
        }

        ImGui.PopID();
        return changed;
    }

    public static bool DrawVec4Control(
        string id,
        ref Vec4 value,
        out bool committed,
        float speed = 0.02f,
        Vec4 resetValue = default,
        float min = 0f,
        float max = 0f,
        string format = "%.2f")
    {
        bool changed = false;
        committed = false;

        ImGui.PushID(id);
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        float gap = 5f;
        float pairW = MathF.Max(46f, (availW - gap) * 0.5f);
        float pillW = 18f;
        float dragW = MathF.Max(26f, pairW - pillW - 1f);

        float x = value.X;
        float y = value.Y;
        float z = value.Z;
        float w = value.W;

        changed |= DrawTaggedAxisFloat("X", "##X", ref x, EditorTheme.AxisX, EditorTheme.AxisXHover, pillW, dragW, speed, min, max, format, resetValue.X, ref committed);
        ImGui.SameLine(0f, gap);
        changed |= DrawTaggedAxisFloat("Y", "##Y", ref y, EditorTheme.AxisY, EditorTheme.AxisYHover, pillW, dragW, speed, min, max, format, resetValue.Y, ref committed);

        changed |= DrawTaggedAxisFloat("Z", "##Z", ref z, EditorTheme.AxisZ, EditorTheme.AxisZHover, pillW, dragW, speed, min, max, format, resetValue.Z, ref committed);
        ImGui.SameLine(0f, gap);
        changed |= DrawTaggedAxisFloat("W", "##W", ref w, EditorTheme.BgElevated, EditorTheme.BgButtonHover, pillW, dragW, speed, min, max, format, resetValue.W, ref committed);

        if (changed)
        {
            value = new Vec4(x, y, z, w);
        }

        ImGui.PopID();
        return changed;
    }

    private static bool DrawTaggedAxisFloat(
        string axisLabel,
        string dragId,
        ref float val,
        Vector4 pillColor,
        Vector4 pillHover,
        float pillW,
        float dragW,
        float speed,
        float min,
        float max,
        string format,
        float resetValue,
        ref bool committed)
    {
        bool changed = false;
        float h = ImGui.GetFrameHeight();

        // Compact colored axis pill button (skip Tab stop so keyboard Tab flows straight across numeric fields)
        Vector4 pillTextCol = EditorTheme.RelativeLuminance(pillColor) > 0.58f
            ? new Vector4(0.06f, 0.06f, 0.06f, 1.0f)
            : new Vector4(0.98f, 0.98f, 0.98f, 1.0f);
        ImGui.PushItemFlag(ImGuiItemFlags.NoTabStop, true);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0f, ImGui.GetStyle().FramePadding.Y));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, MathF.Min(3f, ImGui.GetStyle().FrameRounding));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, pillColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, pillHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, pillColor);
        ImGui.PushStyleColor(ImGuiCol.Text, pillTextCol);
        bool bold = PushSemiBold(12.5f);
        if (ImGui.Button(axisLabel, new Vector2(pillW, h)))
        {
            val = resetValue;
            changed = true;
            committed = true;
        }

        PopFont(bold);
        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(3);
        ImGui.PopItemFlag();
        Tooltip($"Reset {axisLabel} to {resetValue:G}");

        ImGui.SameLine(0f, 1f);
        ImGui.SetNextItemWidth(dragW);
        if (NumericDragFloat(dragId, ref val, out bool dragCommitted, speed, min, max, format))
        {
            changed = true;
        }

        if (dragCommitted)
        {
            committed = true;
        }

        return changed;
    }

    public static bool SegmentedButton(
        string id,
        string label,
        bool active,
        bool first,
        bool last,
        float minWidth = 0f,
        float height = 24f,
        string? tooltip = null)
    {
        Vector2 textSz = ImGui.CalcTextSize(label);
        float w = MathF.Max(minWidth, textSz.X + 18f);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + w, min.Y + height);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##seg", new Vector2(w, height));
        bool hovered = ImGui.IsItemHovered();
        bool held = ImGui.IsItemActive();
        ImGui.PopID();
        Tooltip(tooltip);

        ImDrawFlags roundFlags = ImDrawFlags.RoundCornersNone;
        if (first && last)
        {
            roundFlags = ImDrawFlags.RoundCornersAll;
        }
        else if (first)
        {
            roundFlags = ImDrawFlags.RoundCornersLeft;
        }
        else if (last)
        {
            roundFlags = ImDrawFlags.RoundCornersRight;
        }

        Vector4 bg;
        Vector4 textCol;
        if (active)
        {
            bg = hovered ? EditorTheme.AccentSoftHover : EditorTheme.SelectionBg;
            textCol = EditorTheme.TextOnAccent;
        }
        else if (held)
        {
            bg = EditorTheme.BgButtonActive;
            textCol = EditorTheme.TextPrimary;
        }
        else if (hovered)
        {
            bg = EditorTheme.BgButtonHover;
            textCol = EditorTheme.TextPrimary;
        }
        else
        {
            bg = EditorTheme.BgButton;
            textCol = EditorTheme.TextSecondary;
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        float rounding = MathF.Max(2f, ImGui.GetStyle().FrameRounding);
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding, roundFlags);
        draw.AddRect(
            min,
            max,
            EditorTheme.ColorU32(active ? EditorTheme.FocusBorder : EditorTheme.BorderSubtle),
            rounding,
            roundFlags,
            1f);

        bool bold = active && PushSemiBold();
        Vector2 drawSz = ImGui.CalcTextSize(label);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (w - drawSz.X) * 0.5f), CenteredTextY(min.Y, height, drawSz.Y)),
            EditorTheme.ColorU32(textCol),
            label);
        PopFont(bold);

        if (!last)
        {
            ImGui.SameLine(0f, -1f);
        }

        return clicked;
    }

    public static bool IconTogglePill(
        string id,
        string icon,
        string? label,
        ref bool value,
        string? tooltip = null,
        Vector4? activeBg = null,
        float height = 24f,
        float padX = 9f)
    {
        string display = string.IsNullOrEmpty(label) ? icon : $"{icon} {label}";
        Vector2 textSz = ImGui.CalcTextSize(display);
        float effPadX = string.IsNullOrEmpty(label) ? MathF.Min(padX, 7f) : padX;
        float w = textSz.X + effPadX * 2f;

        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + w, min.Y + height);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##tgl", new Vector2(w, height));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();
        Tooltip(tooltip);

        if (clicked)
        {
            value = !value;
        }

        Vector4 onBg = activeBg ?? EditorTheme.SelectionBg;
        Vector4 bg = value
            ? (hovered ? new Vector4(MathF.Min(1f, onBg.X + 0.06f), MathF.Min(1f, onBg.Y + 0.06f), MathF.Min(1f, onBg.Z + 0.06f), 1f) : onBg)
            : (hovered ? EditorTheme.BgButtonHover : EditorTheme.BgButton);
        Vector4 border = value ? EditorTheme.FocusBorder : EditorTheme.BorderSubtle;
        Vector4 textCol = value
            ? (EditorTheme.RelativeLuminance(bg) > 0.58f ? new Vector4(0.06f, 0.06f, 0.06f, 1.0f) : EditorTheme.TextOnAccent)
            : (hovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary);

        float rounding = MathF.Max(2f, ImGui.GetStyle().FrameRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (w - textSz.X) * 0.5f), CenteredTextY(min.Y, height, textSz.Y)),
            EditorTheme.ColorU32(textCol),
            display);

        return clicked;
    }

    public static float MeasureToolbarButtonWidth(string icon, string? label)
    {
        string display = string.IsNullOrEmpty(label) ? icon : $"{icon} {label}";
        Vector2 textSz = ImGui.CalcTextSize(display);
        float padX = string.IsNullOrEmpty(label) ? 7f : 9f;
        return textSz.X + padX * 2f;
    }

    public static bool ToolbarButton(
        string id,
        string icon,
        string? label,
        string? tooltip = null,
        bool enabled = true,
        Vector4? fill = null,
        Vector4? hover = null,
        Vector4? active = null,
        float height = 24f)
    {
        string display = string.IsNullOrEmpty(label) ? icon : $"{icon} {label}";
        Vector2 textSz = ImGui.CalcTextSize(display);
        float w = MeasureToolbarButtonWidth(icon, label);

        ImGui.BeginDisabled(!enabled);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + w, min.Y + height);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##tbtn", new Vector2(w, height));
        bool hovered = enabled && ImGui.IsItemHovered();
        bool held = enabled && ImGui.IsItemActive();
        ImGui.PopID();
        ImGui.EndDisabled();

        Tooltip(tooltip);

        Vector4 baseFill = fill ?? EditorTheme.BgButton;
        Vector4 hoverFill = hover ?? EditorTheme.BgButtonHover;
        Vector4 activeFill = active ?? EditorTheme.BgButtonActive;

        Vector4 bg = held ? activeFill : (hovered ? hoverFill : baseFill);
        float alpha = enabled ? 1.0f : 0.58f;
        Vector4 textCol;
        if (!enabled)
        {
            textCol = EditorTheme.TextMuted;
        }
        else if (fill.HasValue)
        {
            textCol = EditorTheme.RelativeLuminance(bg) > 0.58f
                ? new Vector4(0.06f, 0.06f, 0.06f, 1.0f)
                : EditorTheme.TextOnAccent;
        }
        else
        {
            textCol = EditorTheme.TextPrimary;
        }

        float rounding = MathF.Max(2f, ImGui.GetStyle().FrameRounding);
        Vector4 borderCol = fill.HasValue
            ? new Vector4(hoverFill.X, hoverFill.Y, hoverFill.Z, 0.85f * alpha)
            : new Vector4(EditorTheme.BorderSubtle.X, EditorTheme.BorderSubtle.Y, EditorTheme.BorderSubtle.Z, alpha);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg, bg.W * alpha), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(borderCol), rounding, ImDrawFlags.None, 1f);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (w - textSz.X) * 0.5f), CenteredTextY(min.Y, height, textSz.Y)),
            EditorTheme.ColorU32(textCol),
            display);

        return enabled && clicked;
    }

    public static bool SearchInput(
        string id,
        string hint,
        ref string value,
        float width = -1f,
        uint maxLen = 128u,
        float height = 0f)
    {
        ImGui.PushID(id);
        float scale = EditorTheme.ActiveScale;
        float avail = width > 0f ? width : MathF.Max(80f, ImGui.GetContentRegionAvail().X);
        bool hasText = !string.IsNullOrEmpty(value);
        float clearBtnW = hasText ? MathF.Round(22f * scale) : 0f;
        float inputW = MathF.Max(48f, avail - (hasText ? clearBtnW + 3f : 0f));

        Vector2 startPos = ImGui.GetCursorScreenPos();
        float iconPadLeft = MathF.Round(24f * scale);
        float framePadY = height > 0f
            ? MathF.Max(1f, (height - ImGui.GetFontSize()) * 0.5f)
            : ImGui.GetStyle().FramePadding.Y;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(iconPadLeft, framePadY));
        ImGui.SetNextItemWidth(inputW);
        bool changed = ImGui.InputTextWithHint("##q", hint, ref value, maxLen);
        float frameH = ImGui.GetFrameHeight();
        ImGui.PopStyleVar();

        // Overlay crisp leading magnifying glass icon inside the input frame
        Vector2 iconSz = ImGui.CalcTextSize(EditorIcons.Search);
        ImGui.GetWindowDrawList().AddText(
            new Vector2(MathF.Round(startPos.X + 7f * scale), CenteredTextY(startPos.Y, frameH, iconSz.Y)),
            EditorTheme.ColorU32(hasText ? EditorTheme.AccentPrimary : EditorTheme.TextMuted),
            EditorIcons.Search);

        if (hasText)
        {
            ImGui.SameLine(0f, 3f);
            if (ImGui.Button(EditorIcons.Close + "##clr", new Vector2(clearBtnW, frameH)))
            {
                value = string.Empty;
                changed = true;
            }

            Tooltip("Clear search");
        }

        ImGui.PopID();
        return changed;
    }

    public static bool EyeToggleButton(string id, ref bool visible, float height = 0f)
    {
        float h = height > 0f ? height : MathF.Round(ImGui.GetFrameHeight());
        float w = MathF.Round(20f * EditorTheme.ActiveScale);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + w, min.Y + h);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##eye", new Vector2(w, h));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        if (clicked)
        {
            visible = !visible;
        }

        string icon = visible ? EditorIcons.Eye : EditorIcons.EyeOff;
        Vector4 col = visible
            ? (hovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary)
            : (hovered ? EditorTheme.Warning : EditorTheme.TextMuted);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        if (hovered)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.BgButtonHover, 0.7f), 3f);
        }

        Vector2 sz = ImGui.CalcTextSize(icon);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (w - sz.X) * 0.5f), CenteredTextY(min.Y, h, sz.Y)),
            EditorTheme.ColorU32(col),
            icon);

        Tooltip(visible ? "Hide in viewport" : "Show in viewport");
        return clicked;
    }

    public static bool PresetCardButton(string id, string icon, Vector4 swatchColor, string title, string subtitle)
    {
        float scale = EditorTheme.ActiveScale;
        float availW = MathF.Max(100f, ImGui.GetContentRegionAvail().X);
        float cardH = MathF.Round(44f * scale);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + availW, min.Y + cardH);

        ImGui.PushID(id);
        bool clicked = ImGui.InvisibleButton("##preset", new Vector2(availW, cardH));
        bool hovered = ImGui.IsItemHovered();
        bool held = ImGui.IsItemActive();
        ImGui.PopID();

        float rounding = MathF.Max(3f, ImGui.GetStyle().ChildRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector4 bg = held ? EditorTheme.SelectionBg : (hovered ? EditorTheme.BgCardHover : EditorTheme.BgCard);
        Vector4 border = hovered ? new Vector4(swatchColor.X, swatchColor.Y, swatchColor.Z, 0.75f) : EditorTheme.BorderSubtle;
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);

        // Left swatch accent stripe
        draw.AddRectFilled(
            new Vector2(min.X + 1f, min.Y + 6f),
            new Vector2(min.X + 4f, max.Y - 6f),
            EditorTheme.ColorU32(swatchColor),
            2f);

        // Icon badge
        float icBox = MathF.Round(26f * scale);
        Vector2 icMin = new(min.X + MathF.Round(11f * scale), MathF.Round(min.Y + (cardH - icBox) * 0.5f));
        Vector2 icMax = icMin + new Vector2(icBox, icBox);
        draw.AddRectFilled(icMin, icMax, EditorTheme.ColorU32(swatchColor, EditorTheme.IsLightTheme ? 0.14f : 0.18f), 4f);
        Vector2 icSz = ImGui.CalcTextSize(icon);
        draw.AddText(
            new Vector2(MathF.Round(icMin.X + (icBox - icSz.X) * 0.5f), CenteredTextY(icMin.Y, icBox, icSz.Y)),
            EditorTheme.ColorU32(swatchColor),
            icon);

        Vector4 titleCol = held ? EditorTheme.TextOnAccent : EditorTheme.TextPrimary;
        Vector4 subtitleCol = held ? EditorTheme.TextOnAccent : EditorTheme.TextMuted;
        float textX = icMax.X + MathF.Round(9f * scale);
        float textMaxW = MathF.Max(20f, max.X - 8f - textX);
        draw.PushClipRect(new Vector2(textX, min.Y), new Vector2(max.X - 8f, max.Y), true);
        bool bold = PushSemiBold(13.5f);
        string clippedTitle = TruncateTextWithEllipsis(title, textMaxW);
        draw.AddText(new Vector2(MathF.Round(textX), MathF.Round(min.Y + 6f * scale)), EditorTheme.ColorU32(titleCol), clippedTitle);
        PopFont(bold);

        bool small = PushFontSize(12.0f);
        string clippedSubtitle = TruncateTextWithEllipsis(subtitle, textMaxW);
        draw.AddText(new Vector2(MathF.Round(textX), MathF.Round(min.Y + 23f * scale)), EditorTheme.ColorU32(subtitleCol), clippedSubtitle);
        PopFont(small);
        draw.PopClipRect();

        if (hovered)
        {
            Tooltip(string.IsNullOrEmpty(subtitle) ? title : $"{title}\n{subtitle}");
        }

        return clicked;
    }

    public static string TruncateTextWithEllipsis(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0f)
        {
            return string.Empty;
        }

        if (ImGui.CalcTextSize(text).X <= maxWidth)
        {
            return text;
        }

        const string Ellipsis = "...";
        float ellipsisW = ImGui.CalcTextSize(Ellipsis).X;
        if (maxWidth <= ellipsisW)
        {
            return Ellipsis;
        }

        float targetW = maxWidth - ellipsisW;
        int lo = 0;
        int hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (ImGui.CalcTextSize(text.Substring(0, mid)).X <= targetW)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (lo > 0 && char.IsHighSurrogate(text[lo - 1]))
        {
            lo--;
        }

        while (lo > 0 && (text[lo - 1] == '.' || text[lo - 1] == ' '))
        {
            lo--;
        }

        return lo <= 0 ? Ellipsis : string.Concat(text.AsSpan(0, lo), Ellipsis);
    }

    public static void DrawViewportHudPill(
        ImDrawListPtr draw,
        Vector2 anchor,
        string text,
        bool alignRight = false,
        bool alignBottom = false,
        Vector4? accentDot = null)
    {
        bool small = PushFontSize(12.5f);
        Vector2 textSz = ImGui.CalcTextSize(text);
        float dotSpace = accentDot.HasValue ? 12f : 0f;
        const float PadX = 9f;
        const float PadY = 4f;
        Vector2 size = new(textSz.X + PadX * 2f + dotSpace, textSz.Y + PadY * 2f);

        Vector2 min = new(
            alignRight ? anchor.X - size.X : anchor.X,
            alignBottom ? anchor.Y - size.Y : anchor.Y);
        Vector2 max = min + size;

        float rounding = MathF.Max(4f, ImGui.GetStyle().ChildRounding);
        Vector4 pillBg = new(EditorTheme.BgOverlay.X, EditorTheme.BgOverlay.Y, EditorTheme.BgOverlay.Z, 0.88f);
        Vector4 pillBorder = EditorTheme.IsLightTheme
            ? new Vector4(EditorTheme.BorderSubtle.X, EditorTheme.BorderSubtle.Y, EditorTheme.BorderSubtle.Z, 0.85f)
            : new Vector4(EditorTheme.BorderLight.X, EditorTheme.BorderLight.Y, EditorTheme.BorderLight.Z, 0.55f);

        draw.AddRectFilled(min, max, EditorTheme.ColorU32(pillBg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(pillBorder), rounding, ImDrawFlags.None, 1f);

        float textX = min.X + PadX;
        if (accentDot.HasValue)
        {
            draw.AddCircleFilled(
                new Vector2(min.X + PadX + 3.5f, min.Y + size.Y * 0.5f),
                3.2f,
                EditorTheme.ColorU32(accentDot.Value),
                12);
            textX += dotSpace;
        }

        draw.AddText(new Vector2(textX, min.Y + PadY), EditorTheme.ColorU32(EditorTheme.TextSecondary), text);
        PopFont(small);
    }

    /// <summary>
    /// Reusable studio-styled, narrow-inspector-safe event-driven asset picker row inside an
    /// <see cref="BeginPropertyGrid"/> table. Performs zero per-frame disk I/O, provides a
    /// <c>(None / Default)</c> clear entry, preserves custom/missing/unresolved values without wiping
    /// them (with amber warning styling + tooltip), and supports an optional adaptive right-side action button.
    /// </summary>
    public static AssetPickerResult AssetPickerCombo(
        string id,
        string rowLabel,
        string? currentValue,
        IReadOnlyList<AssetPickerOption>? options,
        string emptyDisplayLabel = "(None / Default)",
        string emptyListHint = "No matching project assets found",
        string? rowTooltip = null,
        string? valueTooltip = null,
        string? missingTooltip = null,
        string? customIcon = null,
        string? customBadge = null,
        AssetPickerValueStatus? statusOverride = null,
        int matchedIndexOverride = -2,
        string? displayLabelOverride = null,
        bool caseSensitiveMatch = true,
        AssetPickerActionButton? actionButton = null)
    {
        PropertyRow(rowLabel, rowTooltip);

        string trimmed = string.IsNullOrWhiteSpace(currentValue) ? string.Empty : currentValue.Trim();
        int matchedIndex = -1;
        AssetPickerValueStatus status;

        if (statusOverride.HasValue)
        {
            status = statusOverride.Value;
            if (matchedIndexOverride >= -1)
            {
                matchedIndex = (options != null && (uint)matchedIndexOverride < (uint)options.Count)
                    ? matchedIndexOverride
                    : -1;
            }
            else if (status == AssetPickerValueStatus.MatchedOption && options != null && trimmed.Length > 0)
            {
                StringComparison cmp = caseSensitiveMatch ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                for (int i = 0; i < options.Count; i++)
                {
                    if (string.Equals(options[i].Value, trimmed, cmp))
                    {
                        matchedIndex = i;
                        break;
                    }
                }
            }
        }
        else if (trimmed.Length == 0)
        {
            status = AssetPickerValueStatus.None;
        }
        else
        {
            StringComparison cmp = caseSensitiveMatch ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (options != null)
            {
                for (int i = 0; i < options.Count; i++)
                {
                    if (string.Equals(options[i].Value, trimmed, cmp))
                    {
                        matchedIndex = i;
                        break;
                    }
                }
            }

            status = matchedIndex >= 0
                ? AssetPickerValueStatus.MatchedOption
                : AssetPickerValueStatus.MissingOrInvalid;
        }

        string displayLabel;
        if (!string.IsNullOrEmpty(displayLabelOverride))
        {
            displayLabel = displayLabelOverride;
        }
        else if (status == AssetPickerValueStatus.None)
        {
            displayLabel = emptyDisplayLabel;
        }
        else if (matchedIndex >= 0 && options != null)
        {
            displayLabel = options[matchedIndex].DisplayLabel;
        }
        else
        {
            displayLabel = trimmed;
        }

        bool changed = false;
        string newValue = currentValue ?? string.Empty;
        bool actionClicked = false;

        ImGui.PushID(id);
        try
        {
            const float Gap = 4f;
            const float MinComboWForLabel = 96f;
            const float MinComboW = 32f;

            string? effectiveBtnLabel = null;
            float comboW = -1f;

            if (actionButton.HasValue)
            {
                AssetPickerActionButton btn = actionButton.Value;
                float rawAvailW = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
                float fullBtnW = ImGui.CalcTextSize(string.IsNullOrEmpty(btn.FullLabel) ? btn.Icon : $"{btn.Icon} {btn.FullLabel}").X + 18f;
                float shortBtnW = !string.IsNullOrEmpty(btn.ShortLabel)
                    ? ImGui.CalcTextSize($"{btn.Icon} {btn.ShortLabel}").X + 18f
                    : fullBtnW;
                float iconBtnW = ImGui.CalcTextSize(btn.Icon).X + 14f;

                float btnW;
                if (!string.IsNullOrEmpty(btn.FullLabel) && rawAvailW - fullBtnW - Gap >= MinComboWForLabel)
                {
                    effectiveBtnLabel = btn.FullLabel;
                    btnW = fullBtnW;
                }
                else if (!string.IsNullOrEmpty(btn.ShortLabel) && rawAvailW - shortBtnW - Gap >= MinComboWForLabel)
                {
                    effectiveBtnLabel = btn.ShortLabel;
                    btnW = shortBtnW;
                }
                else
                {
                    effectiveBtnLabel = null;
                    btnW = iconBtnW;
                }

                comboW = MathF.Max(MinComboW, rawAvailW - btnW - Gap);
            }

            string sanitizedDisplay = ImGuiFieldHelpers.SanitizeImGuiLabel(displayLabel);
            bool isMissing = status == AssetPickerValueStatus.MissingOrInvalid;
            string previewLabel = isMissing
                ? $"{EditorIcons.AlertTriangle} {sanitizedDisplay}"
                : sanitizedDisplay;

            ImGui.SetNextItemWidth(comboW);
            if (isMissing)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Warning);
            }

            bool comboOpen = ImGui.BeginCombo("##AssetPickerCombo", previewLabel, ImGuiComboFlags.HeightLarge);
            if (isMissing)
            {
                ImGui.PopStyleColor();
            }

            if (comboOpen)
            {
                try
                {
                    bool isNone = status == AssetPickerValueStatus.None;
                    string noneLabel = ImGuiFieldHelpers.AppendId(emptyDisplayLabel, "###PickerNone");
                    if (ImGui.Selectable(noneLabel, isNone))
                    {
                        if (!isNone)
                        {
                            changed = true;
                            newValue = string.Empty;
                            status = AssetPickerValueStatus.None;
                            matchedIndex = -1;
                        }
                    }

                    if (isNone)
                    {
                        ImGui.SetItemDefaultFocus();
                    }

                    if (!isNone && matchedIndex < 0)
                    {
                        ImGui.Separator();
                        if (isMissing)
                        {
                            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Warning);
                            string missingEntry = ImGuiFieldHelpers.AppendId(
                                $"{EditorIcons.AlertTriangle}  {displayLabel} (Missing)",
                                "###PickerCurrentCustom");
                            ImGui.Selectable(missingEntry, true);
                            ImGui.PopStyleColor();
                        }
                        else
                        {
                            string badge = string.IsNullOrEmpty(customBadge) ? "Custom" : customBadge;
                            string prefix = string.IsNullOrEmpty(customIcon) ? string.Empty : $"{customIcon}  ";
                            string customEntry = ImGuiFieldHelpers.AppendId(
                                $"{prefix}{displayLabel} ({badge})",
                                "###PickerCurrentCustom");
                            ImGui.Selectable(customEntry, true);
                        }

                        ImGui.SetItemDefaultFocus();
                    }

                    ImGui.Separator();
                    if (options != null && options.Count > 0)
                    {
                        for (int i = 0; i < options.Count; i++)
                        {
                            AssetPickerOption opt = options[i];
                            bool isSelected = matchedIndex == i;
                            ImGui.PushID(i);
                            try
                            {
                                string prefix = string.IsNullOrEmpty(opt.Icon) ? string.Empty : $"{opt.Icon}  ";
                                string suffix = string.IsNullOrEmpty(opt.Badge) ? string.Empty : $"  [{opt.Badge}]";
                                string itemLabel = ImGuiFieldHelpers.AppendId($"{prefix}{opt.DisplayLabel}{suffix}", "###PickerOpt");
                                if (ImGui.Selectable(itemLabel, isSelected))
                                {
                                    if (!isSelected || !string.Equals(trimmed, opt.Value, StringComparison.Ordinal))
                                    {
                                        changed = true;
                                        newValue = opt.Value;
                                        status = AssetPickerValueStatus.MatchedOption;
                                        matchedIndex = i;
                                    }
                                }

                                if (!string.IsNullOrEmpty(opt.Tooltip))
                                {
                                    Tooltip(opt.Tooltip);
                                }

                                if (isSelected)
                                {
                                    ImGui.SetItemDefaultFocus();
                                }
                            }
                            finally
                            {
                                ImGui.PopID();
                            }
                        }
                    }
                    else
                    {
                        ImGuiFieldHelpers.TextDisabledUnformatted(emptyListHint);
                    }
                }
                finally
                {
                    ImGui.EndCombo();
                }
            }
            else
            {
                string? comboTooltip;
                if (isMissing)
                {
                    comboTooltip = !string.IsNullOrEmpty(missingTooltip)
                        ? missingTooltip
                        : $"Missing or unresolved asset: '{trimmed}'.\nValue is preserved; pick another asset or {emptyDisplayLabel} to replace it.";
                }
                else if (!string.IsNullOrEmpty(valueTooltip))
                {
                    comboTooltip = valueTooltip;
                }
                else if (matchedIndex >= 0 && options != null && !string.IsNullOrEmpty(options[matchedIndex].Tooltip))
                {
                    comboTooltip = options[matchedIndex].Tooltip;
                }
                else if (status == AssetPickerValueStatus.None)
                {
                    comboTooltip = !string.IsNullOrEmpty(rowTooltip)
                        ? rowTooltip
                        : $"Using {emptyDisplayLabel}.";
                }
                else
                {
                    comboTooltip = $"Asset: '{displayLabel}'";
                }

                Tooltip(comboTooltip);
            }

            if (actionButton.HasValue)
            {
                AssetPickerActionButton btn = actionButton.Value;
                ImGui.SameLine(0f, Gap);
                if (ToolbarButton(
                    btn.Id,
                    btn.Icon,
                    effectiveBtnLabel,
                    btn.Tooltip,
                    enabled: btn.Enabled,
                    height: ImGui.GetFrameHeight()))
                {
                    actionClicked = true;
                }
            }
        }
        finally
        {
            ImGui.PopID();
        }

        return new AssetPickerResult(changed, newValue, actionClicked, status, matchedIndex);
    }
}
