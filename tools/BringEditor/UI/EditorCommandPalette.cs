using System;
using System.Collections.Generic;
using System.Numerics;
using BringEditor.Core;
using Hexa.NET.ImGui;

namespace BringEditor.UI;

public enum CommandPaletteCategory : byte
{
    All = 0,
    Actions = 1,
    PanelsAndLayouts = 2,
    SceneObjects = 3,
    Assets = 4,
    Themes = 5,
}

/// <summary>
/// Single searchable entry displayed in the Unity 7 Command Palette (<c>Ctrl+K</c>).
/// </summary>
public struct CommandPaletteItem
{
    public string Id;
    public string Title;
    public string Subtitle;
    public CommandPaletteCategory Category;
    public string Icon;
    public string Shortcut;
    public int PayloadIndex;
    public string PayloadString;

    public CommandPaletteItem(
        string id,
        string title,
        string subtitle,
        CommandPaletteCategory category,
        string icon = "",
        string shortcut = "",
        int payloadIndex = -1,
        string payloadString = "")
    {
        Id = id ?? string.Empty;
        Title = title ?? string.Empty;
        Subtitle = subtitle ?? string.Empty;
        Category = category;
        Icon = icon ?? string.Empty;
        Shortcut = shortcut ?? string.Empty;
        PayloadIndex = payloadIndex;
        PayloadString = payloadString ?? string.Empty;
    }
}

/// <summary>
/// Pure data state for <see cref="EditorCommandPalette"/>.
/// </summary>
public struct EditorCommandPaletteState
{
    public bool IsOpen;
    public bool FocusInputNextFrame;
    public bool OpenedThisFrame;
    public string Query;
    public CommandPaletteCategory ActiveCategory;
    public int SelectedIndex;
    public bool ScrollToSelection;
    public int LastMatchCount;

    public static EditorCommandPaletteState CreateDefault()
    {
        return new EditorCommandPaletteState
        {
            IsOpen = false,
            FocusInputNextFrame = false,
            OpenedThisFrame = false,
            Query = string.Empty,
            ActiveCategory = CommandPaletteCategory.All,
            SelectedIndex = 0,
            ScrollToSelection = false,
            LastMatchCount = 0,
        };
    }
}

/// <summary>
/// Centered floating Unity 7 Command Palette &amp; Quick Search overlay (<c>Ctrl+K</c> / <c>Ctrl+P</c>)
/// with provider category tabs, deterministic fuzzy scoring, full keyboard navigation, and shortcut chips.
/// </summary>
public static class EditorCommandPalette
{
    private readonly struct ScoredMatch
    {
        public readonly int ItemIndex;
        public readonly int Score;

        public ScoredMatch(int itemIndex, int score)
        {
            ItemIndex = itemIndex;
            Score = score;
        }
    }

    private static readonly List<ScoredMatch> s_matches = new(128);

    public static void Open(
        ref EditorCommandPaletteState state,
        CommandPaletteCategory initialCategory = CommandPaletteCategory.All)
    {
        state.IsOpen = true;
        state.FocusInputNextFrame = true;
        state.OpenedThisFrame = true;
        state.Query = string.Empty;
        state.ActiveCategory = initialCategory;
        state.SelectedIndex = 0;
        state.ScrollToSelection = true;
    }

    public static void Close(ref EditorCommandPaletteState state)
    {
        state.IsOpen = false;
        state.FocusInputNextFrame = false;
        state.OpenedThisFrame = false;
    }

    public static void Toggle(
        ref EditorCommandPaletteState state,
        CommandPaletteCategory initialCategory = CommandPaletteCategory.All)
    {
        if (state.IsOpen)
        {
            Close(ref state);
        }
        else
        {
            Open(ref state, initialCategory);
        }
    }

    public static string GetCategoryDisplayName(CommandPaletteCategory category)
    {
        switch (category)
        {
            case CommandPaletteCategory.Actions:
                return "Actions";

            case CommandPaletteCategory.PanelsAndLayouts:
                return "Panels & Layouts";

            case CommandPaletteCategory.SceneObjects:
                return "Objects";

            case CommandPaletteCategory.Assets:
                return "Assets";

            case CommandPaletteCategory.Themes:
                return "Themes";

            default:
                return "All";
        }
    }

    /// <summary>
    /// Pure deterministic fuzzy matcher ranking matches cleanly:
    /// exact match &gt; exact prefix &gt; acronym / word-boundary &gt; contiguous substring &gt; ordered subsequence.
    /// Returns <c>0</c> when the query does not match.
    /// </summary>
    public static int ComputeFuzzyScore(string? query, string? title, string? subtitle)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return 1;
        }

        string safeTitle = title ?? string.Empty;
        string safeSubtitle = subtitle ?? string.Empty;
        ReadOnlySpan<char> trimmed = query.AsSpan().Trim();

        int totalScore = 0;
        int tokenCount = 0;
        int pos = 0;

        while (pos < trimmed.Length)
        {
            while (pos < trimmed.Length && char.IsWhiteSpace(trimmed[pos]))
            {
                pos++;
            }

            if (pos >= trimmed.Length)
            {
                break;
            }

            int start = pos;
            while (pos < trimmed.Length && !char.IsWhiteSpace(trimmed[pos]))
            {
                pos++;
            }

            ReadOnlySpan<char> token = trimmed.Slice(start, pos - start);
            int titleScore = ScoreSingleToken(token, safeTitle.AsSpan(), isTitle: true);
            int subScore = safeSubtitle.Length > 0
                ? ScoreSingleToken(token, safeSubtitle.AsSpan(), isTitle: false)
                : 0;
            int bestTokenScore = Math.Max(titleScore, subScore);

            if (bestTokenScore <= 0)
            {
                return 0;
            }

            totalScore += bestTokenScore;
            tokenCount++;
        }

        return tokenCount > 0 ? totalScore : 1;
    }

    /// <summary>
    /// Appends active plugin-registered commands and toggleable plugin windows from
    /// <paramref name="pluginHost"/> into <paramref name="destination"/> for quick search execution.
    /// </summary>
    public static void AppendPluginEntries(
        List<CommandPaletteItem> destination,
        EditorPluginHost? pluginHost)
    {
        if (destination == null || pluginHost == null)
        {
            return;
        }

        IReadOnlyList<EditorPluginCommandInfo> commands = pluginHost.Commands;
        for (int i = 0; i < commands.Count; i++)
        {
            EditorPluginCommandInfo cmd = commands[i];
            if (cmd.IsFaulted || string.IsNullOrWhiteSpace(cmd.Id))
            {
                continue;
            }

            string subtitle = string.IsNullOrWhiteSpace(cmd.Category)
                ? "Plugin Command"
                : $"Plugin · {cmd.Category}";
            destination.Add(new CommandPaletteItem(
                id: "plugin:cmd",
                title: string.IsNullOrWhiteSpace(cmd.Label) ? cmd.Id : cmd.Label,
                subtitle: subtitle,
                category: CommandPaletteCategory.Actions,
                icon: EditorIcons.Zap,
                shortcut: cmd.ShortcutHint ?? string.Empty,
                payloadIndex: i,
                payloadString: cmd.Id));
        }

        IReadOnlyList<EditorPluginWindowInfo> windows = pluginHost.Windows;
        for (int i = 0; i < windows.Count; i++)
        {
            EditorPluginWindowInfo win = windows[i];
            if (win.IsFaulted || string.IsNullOrWhiteSpace(win.Id))
            {
                continue;
            }

            destination.Add(new CommandPaletteItem(
                id: "plugin:win",
                title: $"Toggle Window: {win.Title}",
                subtitle: win.IsOpen ? "Plugin Window (Open)" : "Plugin Window",
                category: CommandPaletteCategory.PanelsAndLayouts,
                icon: EditorIcons.AppWindow,
                shortcut: string.Empty,
                payloadIndex: i,
                payloadString: win.Id));
        }
    }

    public static bool Draw(
        ref EditorCommandPaletteState state,
        ReadOnlySpan<CommandPaletteItem> items,
        out CommandPaletteItem executedItem)
    {
        executedItem = default;
        if (!state.IsOpen)
        {
            state.LastMatchCount = 0;
            return false;
        }

        state.Query ??= string.Empty;

        // Build & sort filtered match list deterministically
        BuildSortedMatches(in state, items);
        state.LastMatchCount = s_matches.Count;

        if (s_matches.Count == 0)
        {
            state.SelectedIndex = 0;
        }
        else if (state.SelectedIndex < 0)
        {
            state.SelectedIndex = 0;
        }
        else if (state.SelectedIndex >= s_matches.Count)
        {
            state.SelectedIndex = s_matches.Count - 1;
        }

        ImGuiViewportPtr vp = ImGui.GetMainViewport();
        float scale = EditorTheme.ActiveScale;
        float maxW = MathF.Max(280f, vp.Size.X - MathF.Round(32f * scale));
        float paletteW = MathF.Min(MathF.Round(580f * scale), maxW);
        float maxH = MathF.Max(220f, vp.Size.Y * 0.72f);
        float paletteH = MathF.Min(MathF.Round(450f * scale), maxH);
        float paletteX = vp.Pos.X + MathF.Round((vp.Size.X - paletteW) * 0.5f);
        float paletteY = vp.Pos.Y + MathF.Max(MathF.Round(46f * scale), MathF.Round(vp.Size.Y * 0.11f));

        // 1. Translucent backdrop scrim to dim underlying panels and dismiss cleanly on outside click
        bool closeRequested = false;
        ImGui.SetNextWindowPos(vp.Pos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(vp.Size, ImGuiCond.Always);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        Vector4 scrimCol = EditorTheme.IsLightTheme
            ? new Vector4(0.08f, 0.08f, 0.10f, 0.24f)
            : new Vector4(0.02f, 0.02f, 0.03f, 0.42f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, scrimCol);

        ImGuiWindowFlags backdropFlags = ImGuiWindowFlags.NoTitleBar |
                                         ImGuiWindowFlags.NoResize |
                                         ImGuiWindowFlags.NoMove |
                                         ImGuiWindowFlags.NoScrollbar |
                                         ImGuiWindowFlags.NoScrollWithMouse |
                                         ImGuiWindowFlags.NoCollapse |
                                         ImGuiWindowFlags.NoDocking |
                                         ImGuiWindowFlags.NoSavedSettings |
                                         ImGuiWindowFlags.NoNav |
                                         ImGuiWindowFlags.NoFocusOnAppearing;

        if (ImGui.Begin("##BringCommandPaletteBackdrop", backdropFlags))
        {
            if (ImGui.InvisibleButton("##PaletteBackdropDismiss", vp.Size) && !state.OpenedThisFrame)
            {
                closeRequested = true;
            }
        }

        ImGui.End();
        ImGui.PopStyleColor();
        ImGui.PopStyleVar(3);

        // 2. Centered floating Unity 7 Command Palette window
        ImGui.SetNextWindowPos(new Vector2(paletteX, paletteY), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(paletteW, paletteH), ImGuiCond.Always);
        if (state.FocusInputNextFrame)
        {
            ImGui.SetNextWindowFocus();
        }

        float popupRounding = MathF.Max(6f, ImGui.GetStyle().PopupRounding + 1f);
        Vector4 panelBg = new(EditorTheme.BgPopup.X, EditorTheme.BgPopup.Y, EditorTheme.BgPopup.Z, 0.97f);
        Vector4 borderCol = EditorTheme.BorderLight;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, popupRounding);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1.0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(MathF.Round(10f * scale), MathF.Round(10f * scale)));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, panelBg);
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(borderCol.X, borderCol.Y, borderCol.Z, 0.85f));

        ImGuiWindowFlags paletteFlags = ImGuiWindowFlags.NoTitleBar |
                                        ImGuiWindowFlags.NoResize |
                                        ImGuiWindowFlags.NoMove |
                                        ImGuiWindowFlags.NoCollapse |
                                        ImGuiWindowFlags.NoScrollbar |
                                        ImGuiWindowFlags.NoScrollWithMouse |
                                        ImGuiWindowFlags.NoDocking |
                                        ImGuiWindowFlags.NoSavedSettings;

        bool executed = false;
        if (ImGui.Begin("##BringCommandPalette", paletteFlags))
        {
            // Handle keyboard shortcuts while palette is open
            if (ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                closeRequested = true;
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.DownArrow))
            {
                if (s_matches.Count > 0)
                {
                    state.SelectedIndex = (state.SelectedIndex + 1) % s_matches.Count;
                    state.ScrollToSelection = true;
                }
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.UpArrow))
            {
                if (s_matches.Count > 0)
                {
                    state.SelectedIndex = (state.SelectedIndex - 1 + s_matches.Count) % s_matches.Count;
                    state.ScrollToSelection = true;
                }
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.PageDown))
            {
                if (s_matches.Count > 0)
                {
                    state.SelectedIndex = Math.Min(s_matches.Count - 1, state.SelectedIndex + 8);
                    state.ScrollToSelection = true;
                }
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.PageUp))
            {
                if (s_matches.Count > 0)
                {
                    state.SelectedIndex = Math.Max(0, state.SelectedIndex - 8);
                    state.ScrollToSelection = true;
                }
            }
            else if (ImGui.IsKeyPressed(ImGuiKey.Tab))
            {
                int dir = ImGui.GetIO().KeyShift ? -1 : 1;
                int catCount = (int)CommandPaletteCategory.Themes + 1;
                int nextCat = ((int)state.ActiveCategory + dir + catCount) % catCount;
                state.ActiveCategory = (CommandPaletteCategory)nextCat;
                state.SelectedIndex = 0;
                state.ScrollToSelection = true;
                state.FocusInputNextFrame = true;
                BuildSortedMatches(in state, items);
                state.LastMatchCount = s_matches.Count;
            }

            // Search input header
            bool queryChanged = DrawSearchHeader(ref state, scale);
            if (queryChanged)
            {
                state.SelectedIndex = 0;
                state.ScrollToSelection = true;
                BuildSortedMatches(in state, items);
                state.LastMatchCount = s_matches.Count;
            }

            if (!state.OpenedThisFrame &&
                (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false)) &&
                s_matches.Count > 0 &&
                (uint)state.SelectedIndex < (uint)s_matches.Count)
            {
                executedItem = items[s_matches[state.SelectedIndex].ItemIndex];
                executed = true;
            }

            ImGui.Dummy(new Vector2(0f, MathF.Round(4f * scale)));

            // Provider category tabs
            if (DrawCategoryTabs(ref state, scale))
            {
                state.SelectedIndex = 0;
                state.ScrollToSelection = true;
                state.FocusInputNextFrame = true;
                BuildSortedMatches(in state, items);
                state.LastMatchCount = s_matches.Count;
            }

            ImGui.Dummy(new Vector2(0f, MathF.Round(4f * scale)));

            // Results list region (snap height to whole rows so the bottom item is never sliced in half)
            float footerH = MathF.Round(24f * scale);
            float rowH = MathF.Round(30f * scale);
            float rowSpacing = ImGui.GetStyle().ItemSpacing.Y;
            float availListH = MathF.Max(rowH + 10f, ImGui.GetContentRegionAvail().Y - footerH - MathF.Round(4f * scale));
            int wholeRows = Math.Max(1, (int)MathF.Floor((availListH - 10f + rowSpacing) / (rowH + rowSpacing)));
            float listH = MathF.Min(availListH, 10f + wholeRows * rowH + Math.Max(0, wholeRows - 1) * rowSpacing);
            float leftoverH = MathF.Max(0f, availListH - listH);

            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleColor(ImGuiCol.Border, EditorTheme.BorderLight);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4f, 4f));
            if (ImGui.BeginChild("##PaletteResults", new Vector2(0f, listH), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
            {
                if (s_matches.Count == 0)
                {
                    EditorUi.DrawWrappedEmptyState(
                        EditorIcons.Search,
                        "No matching commands",
                        "Try another keyword or press Tab to switch provider category.");
                }
                else
                {
                    for (int i = 0; i < s_matches.Count; i++)
                    {
                        CommandPaletteItem item = items[s_matches[i].ItemIndex];
                        bool isSelected = i == state.SelectedIndex;
                        if (DrawResultRow(i, in item, isSelected, rowH, scale))
                        {
                            executedItem = item;
                            executed = true;
                        }

                        if (isSelected && state.ScrollToSelection)
                        {
                            ImGui.SetScrollHereY(0.5f);
                            state.ScrollToSelection = false;
                        }
                    }
                }
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor(2);

            if (leftoverH > 0.5f)
            {
                ImGui.Dummy(new Vector2(0f, leftoverH));
            }

            // Bottom match-count & keyboard hint footer
            DrawFooter(s_matches.Count, items.Length, scale);
        }

        ImGui.End();
        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar(3);

        state.OpenedThisFrame = false;

        if (executed || closeRequested)
        {
            Close(ref state);
        }

        return executed;
    }

    private static bool DrawSearchHeader(
        ref EditorCommandPaletteState state,
        float scale)
    {
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        bool hasText = !string.IsNullOrEmpty(state.Query);
        float clearBtnW = hasText ? MathF.Round(26f * scale) : 0f;
        float inputW = MathF.Max(80f, availW - (hasText ? clearBtnW + 4f : 0f));

        Vector2 startPos = ImGui.GetCursorScreenPos();
        float padLeft = MathF.Round(28f * scale);
        float padY = MathF.Round(6f * scale);

        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(padLeft, padY));
        ImGui.PushStyleColor(ImGuiCol.FrameBg, EditorTheme.BgInput);
        ImGui.PushStyleColor(ImGuiCol.Border, EditorTheme.FocusBorder);

        if (state.FocusInputNextFrame)
        {
            ImGui.SetKeyboardFocusHere();
            state.FocusInputNextFrame = false;
        }

        ImGui.SetNextItemWidth(inputW);
        bool changed = ImGui.InputTextWithHint(
            "##PaletteQuery",
            "Type a command, layout, object, asset, or theme...",
            ref state.Query,
            128u);

        float frameH = ImGui.GetFrameHeight();

        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar();

        // Magnifying glass leading icon
        Vector2 iconSz = ImGui.CalcTextSize(EditorIcons.Search);
        ImGui.GetWindowDrawList().AddText(
            new Vector2(MathF.Round(startPos.X + 9f * scale), EditorUi.CenteredTextY(startPos.Y, frameH, iconSz.Y)),
            EditorTheme.ColorU32(EditorTheme.AccentPrimary),
            EditorIcons.Search);

        if (hasText)
        {
            ImGui.SameLine(0f, 4f);
            if (EditorUi.ToolbarButton("PaletteClear", EditorIcons.Close, null, "Clear search query", height: frameH))
            {
                state.Query = string.Empty;
                state.FocusInputNextFrame = true;
                changed = true;
            }
        }

        return changed;
    }

    private static bool DrawCategoryTabs(ref EditorCommandPaletteState state, float scale)
    {
        bool changed = false;
        float tabH = MathF.Round(22f * scale);

        for (int i = 0; i <= (int)CommandPaletteCategory.Themes; i++)
        {
            CommandPaletteCategory cat = (CommandPaletteCategory)i;
            bool active = state.ActiveCategory == cat;
            string label = GetCategoryDisplayName(cat);
            if (i > 0)
            {
                ImGui.SameLine(0f, MathF.Round(4f * scale));
            }

            if (DrawCategoryChip($"##PalCat_{i}", label, active, tabH, scale))
            {
                if (!active)
                {
                    state.ActiveCategory = cat;
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool DrawCategoryChip(string id, string label, bool active, float height, float scale)
    {
        bool small = EditorUi.PushFontSize(12.5f);
        Vector2 textSz = ImGui.CalcTextSize(label);
        float w = textSz.X + MathF.Round(14f * scale);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + w, min.Y + height);

        bool clicked = ImGui.InvisibleButton(id, new Vector2(w, height));
        bool hovered = ImGui.IsItemHovered();

        float rounding = MathF.Max(3f, ImGui.GetStyle().FrameRounding);
        Vector4 bg = active
            ? EditorTheme.SelectionBg
            : (hovered ? EditorTheme.BgButtonHover : EditorTheme.BgButton);
        Vector4 border = active ? EditorTheme.FocusBorder : EditorTheme.BorderSubtle;
        Vector4 textCol = active
            ? EditorTheme.TextOnAccent
            : (hovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, EditorTheme.ColorU32(bg), rounding);
        draw.AddRect(min, max, EditorTheme.ColorU32(border), rounding, ImDrawFlags.None, 1f);
        draw.AddText(
            new Vector2(MathF.Round(min.X + (w - textSz.X) * 0.5f), EditorUi.CenteredTextY(min.Y, height, textSz.Y)),
            EditorTheme.ColorU32(textCol),
            label);

        EditorUi.PopFont(small);
        return clicked;
    }

    private static bool DrawResultRow(
        int rowIndex,
        in CommandPaletteItem item,
        bool isSelected,
        float rowHeight,
        float scale)
    {
        float availW = MathF.Max(100f, ImGui.GetContentRegionAvail().X);
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(min.X + availW, min.Y + rowHeight);

        ImGui.PushID(rowIndex);
        bool clicked = ImGui.InvisibleButton("##pal_row", new Vector2(availW, rowHeight));
        bool hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        float rounding = MathF.Min(4f, ImGui.GetStyle().FrameRounding);

        if (isSelected)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.SelectionBg), rounding);
            draw.AddRectFilled(
                new Vector2(min.X, min.Y + 3f),
                new Vector2(min.X + 2.5f, max.Y - 3f),
                EditorTheme.ColorU32(EditorTheme.FocusBorder),
                1f);
        }
        else if (hovered)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.RowHover), rounding);
        }
        else if ((rowIndex & 1) == 1)
        {
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(EditorTheme.ZebraRowOdd, 0.55f), rounding);
        }

        // Right-aligned shortcut chip (measured first so title/subtitle clips cleanly before it)
        float rightLimitX = max.X - MathF.Round(8f * scale);
        if (!string.IsNullOrWhiteSpace(item.Shortcut))
        {
            bool mono = EditorUi.PushMono(11.5f);
            Vector2 scSz = ImGui.CalcTextSize(item.Shortcut);
            float chipW = scSz.X + MathF.Round(10f * scale);
            float chipH = MathF.Round(MathF.Min(rowHeight - 8f, scSz.Y + 4f));
            Vector2 chipMin = new(rightLimitX - chipW, MathF.Round(min.Y + (rowHeight - chipH) * 0.5f));
            Vector2 chipMax = chipMin + new Vector2(chipW, chipH);

            Vector4 chipBg = isSelected
                ? new Vector4(0f, 0f, 0f, 0.24f)
                : EditorTheme.BgInput;
            Vector4 chipBorder = isSelected
                ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.35f)
                : EditorTheme.BorderSubtle;
            Vector4 chipText = isSelected ? EditorTheme.TextOnAccent : EditorTheme.TextSecondary;

            draw.AddRectFilled(chipMin, chipMax, EditorTheme.ColorU32(chipBg), 3f);
            draw.AddRect(chipMin, chipMax, EditorTheme.ColorU32(chipBorder), 3f, ImDrawFlags.None, 1f);
            draw.AddText(
                new Vector2(MathF.Round(chipMin.X + 5f * scale), EditorUi.CenteredTextY(chipMin.Y, chipH, scSz.Y)),
                EditorTheme.ColorU32(chipText),
                item.Shortcut);

            EditorUi.PopFont(mono);
            rightLimitX = chipMin.X - MathF.Round(8f * scale);
        }

        // Icon
        string icon = !string.IsNullOrEmpty(item.Icon) ? item.Icon : GetDefaultIconForCategory(item.Category);
        Vector2 iconSz = ImGui.CalcTextSize(icon);
        float iconX = min.X + MathF.Round(10f * scale);
        Vector4 iconCol = isSelected ? EditorTheme.TextOnAccent : GetCategoryColor(item.Category);
        draw.AddText(
            new Vector2(MathF.Round(iconX), EditorUi.CenteredTextY(min.Y, rowHeight, iconSz.Y)),
            EditorTheme.ColorU32(iconCol),
            icon);

        // Title + muted subtitle (clipped cleanly before shortcut chip)
        float textX = iconX + MathF.Round(22f * scale);
        float textMaxX = MathF.Max(textX + 20f, rightLimitX);
        draw.PushClipRect(new Vector2(textX, min.Y), new Vector2(textMaxX, max.Y), true);

        bool bold = EditorUi.PushSemiBold();
        Vector2 titleSz = ImGui.CalcTextSize(item.Title);
        Vector4 titleCol = isSelected ? EditorTheme.TextOnAccent : EditorTheme.TextPrimary;
        draw.AddText(
            new Vector2(MathF.Round(textX), EditorUi.CenteredTextY(min.Y, rowHeight, titleSz.Y)),
            EditorTheme.ColorU32(titleCol),
            item.Title);
        EditorUi.PopFont(bold);

        if (!string.IsNullOrWhiteSpace(item.Subtitle))
        {
            float subX = textX + titleSz.X + MathF.Round(8f * scale);
            if (subX < textMaxX - 16f)
            {
                bool small = EditorUi.PushFontSize(12.5f);
                Vector2 subSz = ImGui.CalcTextSize(item.Subtitle);
                Vector4 subCol = isSelected
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.78f)
                    : EditorTheme.TextMuted;
                draw.AddText(
                    new Vector2(MathF.Round(subX), EditorUi.CenteredTextY(min.Y, rowHeight, subSz.Y)),
                    EditorTheme.ColorU32(subCol),
                    item.Subtitle);
                EditorUi.PopFont(small);
            }
        }

        draw.PopClipRect();
        return clicked;
    }

    private static void DrawFooter(int matchCount, int totalCount, float scale)
    {
        bool small = EditorUi.PushFontSize(12.0f);
        ImGui.Dummy(new Vector2(0f, MathF.Round(2f * scale)));

        string countStr = matchCount == totalCount
            ? $"{matchCount} item{(matchCount == 1 ? string.Empty : "s")}"
            : $"{matchCount} of {totalCount} matches";
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextMuted);
        ImGui.TextUnformatted(countStr);

        string hints = $"{EditorIcons.ArrowUp}{EditorIcons.ArrowDown} Navigate  ·  Enter Run  ·  Tab Category  ·  Esc Close";
        float hintW = ImGui.CalcTextSize(hints).X;
        float contentMaxX = ImGui.GetWindowWidth() - ImGui.GetStyle().WindowPadding.X;
        float rightX = MathF.Max(ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X + 12f, contentMaxX - hintW);
        ImGui.SameLine();
        ImGui.SetCursorPosX(rightX);
        ImGui.TextUnformatted(hints);
        ImGui.PopStyleColor();

        EditorUi.PopFont(small);
    }

    private static void BuildSortedMatches(in EditorCommandPaletteState state, ReadOnlySpan<CommandPaletteItem> items)
    {
        s_matches.Clear();
        for (int i = 0; i < items.Length; i++)
        {
            CommandPaletteItem item = items[i];
            if (state.ActiveCategory != CommandPaletteCategory.All && item.Category != state.ActiveCategory)
            {
                continue;
            }

            int score = ComputeFuzzyScore(state.Query, item.Title, item.Subtitle);
            if (score > 0)
            {
                s_matches.Add(new ScoredMatch(i, score));
            }
        }

        s_matches.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.ItemIndex.CompareTo(b.ItemIndex);
        });
    }

    private static int ScoreSingleToken(ReadOnlySpan<char> token, ReadOnlySpan<char> text, bool isTitle)
    {
        if (token.Length == 0 || text.Length == 0 || token.Length > text.Length)
        {
            return 0;
        }

        int raw = 0;

        // 1. Exact equality
        if (token.Length == text.Length && EqualsIgnoreCase(token, text))
        {
            raw = 10000;
        }
        // 2. Exact prefix
        else if (StartsWithIgnoreCase(text, token))
        {
            raw = 8500 - Math.Min(500, (text.Length - token.Length) * 8);
        }
        else
        {
            // 3. Word-boundary substring or acronym match
            int subIdx = IndexOfIgnoreCase(text, token);
            if (subIdx > 0 && IsWordBoundary(text, subIdx))
            {
                raw = 6800 - Math.Min(400, subIdx * 10);
            }
            else if (TryScoreAcronym(token, text, out int acronymScore))
            {
                raw = acronymScore;
            }
            // 4. Mid-word contiguous substring
            else if (subIdx >= 0)
            {
                raw = 5000 - Math.Min(500, subIdx * 12);
            }
            // 5. Ordered subsequence
            else if (TryScoreSubsequence(token, text, out int seqScore))
            {
                raw = seqScore;
            }
        }

        if (raw <= 0)
        {
            return 0;
        }

        return isTitle ? raw : Math.Max(1, (raw * 45) / 100);
    }

    private static bool TryScoreAcronym(ReadOnlySpan<char> token, ReadOnlySpan<char> text, out int score)
    {
        score = 0;
        if (token.Length < 2)
        {
            return false;
        }

        int ti = 0;
        int firstMatch = -1;
        int lastMatch = -1;
        for (int i = 0; i < text.Length && ti < token.Length; i++)
        {
            if (IsWordBoundary(text, i) && ToLowerAsciiInvariant(text[i]) == ToLowerAsciiInvariant(token[ti]))
            {
                if (firstMatch < 0)
                {
                    firstMatch = i;
                }

                lastMatch = i;
                ti++;
            }
        }

        if (ti < token.Length)
        {
            return false;
        }

        int spanPenalty = Math.Min(400, (lastMatch - firstMatch) * 6);
        score = 6400 - spanPenalty;
        return true;
    }

    private static bool TryScoreSubsequence(ReadOnlySpan<char> token, ReadOnlySpan<char> text, out int score)
    {
        score = 0;
        int ti = 0;
        int consecutive = 0;
        int boundaryHits = 0;
        int lastIdx = -1;
        int gapTotal = 0;

        for (int i = 0; i < text.Length && ti < token.Length; i++)
        {
            if (ToLowerAsciiInvariant(text[i]) == ToLowerAsciiInvariant(token[ti]))
            {
                if (lastIdx >= 0)
                {
                    if (i == lastIdx + 1)
                    {
                        consecutive++;
                    }
                    else
                    {
                        gapTotal += i - lastIdx - 1;
                    }
                }

                if (IsWordBoundary(text, i))
                {
                    boundaryHits++;
                }

                lastIdx = i;
                ti++;
            }
        }

        if (ti < token.Length)
        {
            return false;
        }

        score = Math.Max(800, 1800 + consecutive * 140 + boundaryHits * 110 - Math.Min(900, gapTotal * 18));
        return true;
    }

    private static bool IsWordBoundary(ReadOnlySpan<char> text, int index)
    {
        if (index <= 0)
        {
            return true;
        }

        char prev = text[index - 1];
        char curr = text[index];
        if (prev == ' ' || prev == '_' || prev == '-' || prev == '/' || prev == '\\' || prev == '.' || prev == ':' || prev == '(')
        {
            return true;
        }

        return char.IsLower(prev) && char.IsUpper(curr);
    }

    private static bool EqualsIgnoreCase(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (ToLowerAsciiInvariant(a[i]) != ToLowerAsciiInvariant(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool StartsWithIgnoreCase(ReadOnlySpan<char> text, ReadOnlySpan<char> prefix)
    {
        if (prefix.Length > text.Length)
        {
            return false;
        }

        for (int i = 0; i < prefix.Length; i++)
        {
            if (ToLowerAsciiInvariant(text[i]) != ToLowerAsciiInvariant(prefix[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static int IndexOfIgnoreCase(ReadOnlySpan<char> text, ReadOnlySpan<char> needle)
    {
        int limit = text.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (ToLowerAsciiInvariant(text[i + j]) != ToLowerAsciiInvariant(needle[j]))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }

    private static char ToLowerAsciiInvariant(char c)
    {
        if (c >= 'A' && c <= 'Z')
        {
            return (char)(c + ('a' - 'A'));
        }

        return char.ToLowerInvariant(c);
    }

    private static string GetDefaultIconForCategory(CommandPaletteCategory category)
    {
        switch (category)
        {
            case CommandPaletteCategory.Actions:
                return EditorIcons.Zap;

            case CommandPaletteCategory.PanelsAndLayouts:
                return EditorIcons.LayoutGrid;

            case CommandPaletteCategory.SceneObjects:
                return EditorIcons.Box;

            case CommandPaletteCategory.Assets:
                return EditorIcons.File;

            case CommandPaletteCategory.Themes:
                return EditorIcons.Palette;

            default:
                return EditorIcons.Command;
        }
    }

    private static Vector4 GetCategoryColor(CommandPaletteCategory category)
    {
        switch (category)
        {
            case CommandPaletteCategory.Actions:
                return EditorTheme.AccentBright;

            case CommandPaletteCategory.PanelsAndLayouts:
                return EditorTheme.KindUiContainer;

            case CommandPaletteCategory.SceneObjects:
                return EditorTheme.KindModel3D;

            case CommandPaletteCategory.Assets:
                return EditorTheme.KindVfx;

            case CommandPaletteCategory.Themes:
                return EditorTheme.KindRig2D;

            default:
                return EditorTheme.TextSecondary;
        }
    }
}
