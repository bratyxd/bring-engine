using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using BringEditor.UI;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

public enum EditorLogLevel : byte
{
    Info = 0,
    Warn = 1,
    Error = 2,
}

public readonly struct EditorLogEntry
{
    public readonly DateTime Timestamp;
    public readonly EditorLogLevel Level;
    public readonly string Message;

    public EditorLogEntry(DateTime timestamp, EditorLogLevel level, string message)
    {
        Timestamp = timestamp;
        Level = level;
        Message = message;
    }
}

/// <summary>
/// Grouped console entry returned by <see cref="EditorConsoleLog.BuildCollapsedSnapshot"/>
/// when Console "Collapse Duplicates" mode is active.
/// </summary>
public readonly struct CollapsedConsoleEntry
{
    public readonly int SampleEntryIndex;
    public readonly EditorLogEntry Sample;
    public readonly int RepeatCount;

    public CollapsedConsoleEntry(int sampleEntryIndex, EditorLogEntry sample, int repeatCount)
    {
        SampleEntryIndex = sampleEntryIndex;
        Sample = sample;
        RepeatCount = repeatCount;
    }
}

/// <summary>
/// Bounded ring log displayed in the Bring Editor Console panel, with live severity counts,
/// latest-entry preview accessor for the Unity 7 Status Bar, duplicate collapse grouping,
/// and closable panel rendering.
/// </summary>
public sealed class EditorConsoleLog
{
    public const int MaxEntries = 512;

    private readonly List<EditorLogEntry> _entries = new(128);
    private readonly List<CollapsedConsoleEntry> _collapsedScratch = new(64);
    private readonly Dictionary<(EditorLogLevel Level, string Message), int> _collapseMapScratch = new(64);
    private bool _autoScroll = true;
    private bool _scrollToBottom;
    private bool _collapseDuplicates;
    private bool _showInfo = true;
    private bool _showWarn = true;
    private bool _showError = true;
    private string _filterText = string.Empty;
    private int _selectedEntryIndex = -1;
    private int _infoCount;
    private int _warnCount;
    private int _errorCount;

    public IReadOnlyList<EditorLogEntry> Entries => _entries;

    public int Count => _entries.Count;

    public int InfoCount => _infoCount;

    public int WarnCount => _warnCount;

    public int ErrorCount => _errorCount;

    public bool CollapseDuplicates
    {
        get => _collapseDuplicates;
        set => _collapseDuplicates = value;
    }

    public bool AutoScroll
    {
        get => _autoScroll;
        set => _autoScroll = value;
    }

    public bool ShowInfo
    {
        get => _showInfo;
        set => _showInfo = value;
    }

    public bool ShowWarn
    {
        get => _showWarn;
        set => _showWarn = value;
    }

    public bool ShowError
    {
        get => _showError;
        set => _showError = value;
    }

    public string FilterText
    {
        get => _filterText;
        set => _filterText = value ?? string.Empty;
    }

    public int SelectedEntryIndex
    {
        get => _selectedEntryIndex;
        set => _selectedEntryIndex = (value >= 0 && value < _entries.Count) ? value : -1;
    }

    public void Info(string message) => Add(EditorLogLevel.Info, message);

    public void Warn(string message) => Add(EditorLogLevel.Warn, message);

    public void Error(string message) => Add(EditorLogLevel.Error, message);

    public void Add(EditorLogLevel level, string message)
    {
        if (_entries.Count >= MaxEntries)
        {
            DecrementCount(_entries[0].Level);
            _entries.RemoveAt(0);
            if (_selectedEntryIndex == 0)
            {
                _selectedEntryIndex = -1;
            }
            else if (_selectedEntryIndex > 0)
            {
                _selectedEntryIndex--;
            }
        }

        _entries.Add(new EditorLogEntry(DateTime.Now, level, message ?? string.Empty));
        IncrementCount(level);
        if (_autoScroll)
        {
            _scrollToBottom = true;
        }
    }

    public void Clear()
    {
        _entries.Clear();
        _collapsedScratch.Clear();
        _collapseMapScratch.Clear();
        _selectedEntryIndex = -1;
        _infoCount = 0;
        _warnCount = 0;
        _errorCount = 0;
    }

    public bool TryGetLatestEntry(out EditorLogEntry entry)
    {
        if (_entries.Count == 0)
        {
            entry = default;
            return false;
        }

        entry = _entries[_entries.Count - 1];
        return true;
    }

    public bool TryGetSelectedEntry(out EditorLogEntry entry)
    {
        if (_selectedEntryIndex >= 0 && _selectedEntryIndex < _entries.Count)
        {
            entry = _entries[_selectedEntryIndex];
            return true;
        }

        entry = default;
        return false;
    }

    public int BuildCollapsedSnapshot(List<CollapsedConsoleEntry> destination, bool applyActiveFilters = false)
    {
        if (destination == null)
        {
            return 0;
        }

        destination.Clear();
        _collapseMapScratch.Clear();

        bool hasFilter = applyActiveFilters && !string.IsNullOrWhiteSpace(_filterText);
        for (int i = 0; i < _entries.Count; i++)
        {
            EditorLogEntry entry = _entries[i];
            if (applyActiveFilters && !MatchesFilters(in entry, hasFilter))
            {
                continue;
            }

            (EditorLogLevel, string) key = (entry.Level, entry.Message);
            if (_collapseMapScratch.TryGetValue(key, out int groupIdx))
            {
                CollapsedConsoleEntry existing = destination[groupIdx];
                destination[groupIdx] = new CollapsedConsoleEntry(i, entry, existing.RepeatCount + 1);
            }
            else
            {
                _collapseMapScratch[key] = destination.Count;
                destination.Add(new CollapsedConsoleEntry(i, entry, 1));
            }
        }

        return destination.Count;
    }

    public void DrawPanel()
    {
        bool open = true;
        DrawPanelCore(closable: false, ref open, ImGuiWindowFlags.None);
    }

    public void DrawPanel(ref bool isOpen, ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return;
        }

        DrawPanelCore(closable: true, ref isOpen, extraWindowFlags);
    }

    private void DrawPanelCore(bool closable, ref bool isOpen, ImGuiWindowFlags extraWindowFlags)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 5f));
        bool visible = closable
            ? ImGui.Begin(EditorPanels.Console, ref isOpen, extraWindowFlags)
            : ImGui.Begin(EditorPanels.Console, extraWindowFlags);
        ImGui.PopStyleVar();
        if (!visible)
        {
            ImGui.End();
            return;
        }

        float scale = EditorTheme.ActiveScale;
        float toolbarH = MathF.Round(22f * scale);

        // Unity 7 single-row console toolbar
        if (EditorUi.ToolbarButton("ConsoleClear", EditorIcons.Trash, "Clear", "Clear console entries", enabled: _entries.Count > 0, height: toolbarH))
        {
            Clear();
        }

        ImGui.SameLine(0f, 4f);
        EditorUi.IconTogglePill("ConsoleCollapse", EditorIcons.Copy, "Collapse", ref _collapseDuplicates, "Collapse identical console messages with repeat counts", height: toolbarH, padX: 7f);

        ImGui.SameLine(0f, 4f);
        EditorUi.IconTogglePill("ConsoleAutoScroll", EditorIcons.ArrowDown, "Follow", ref _autoScroll, "Auto-scroll to latest entry", height: toolbarH, padX: 7f);

        ImGui.SameLine(0f, 4f);
        EditorUi.VerticalSeparator(MathF.Round(16f * scale), 3f);
        ImGui.SameLine(0f, 4f);

        // Severity filter pills with live counts (theme-aware)
        EditorUi.IconTogglePill("FilterInf", EditorIcons.Info, _infoCount.ToString(), ref _showInfo, "Toggle Info messages", EditorTheme.SelectionBg, height: toolbarH, padX: 7f);
        ImGui.SameLine(0f, 4f);
        EditorUi.IconTogglePill("FilterWrn", EditorIcons.AlertTriangle, _warnCount.ToString(), ref _showWarn, "Toggle Warnings", EditorTheme.WarningFill, height: toolbarH, padX: 7f);
        ImGui.SameLine(0f, 4f);
        EditorUi.IconTogglePill("FilterErr", EditorIcons.CircleX, _errorCount.ToString(), ref _showError, "Toggle Errors", EditorTheme.DangerFill, height: toolbarH, padX: 7f);

        ImGui.SameLine(0f, 6f);
        float searchW = MathF.Min(MathF.Round(240f * scale), MathF.Max(MathF.Round(90f * scale), ImGui.GetContentRegionAvail().X));
        EditorUi.SearchInput("ConsoleSearch", "Filter logs...", ref _filterText, searchW, height: toolbarH);

        ImGui.Dummy(new Vector2(0f, 3f));

        bool hasSelected = TryGetSelectedEntry(out EditorLogEntry selectedEntry);
        float availH = ImGui.GetContentRegionAvail().Y;
        bool showDetails = hasSelected && availH >= MathF.Round(115f * scale);
        float detailsH = showDetails ? MathF.Round(42f * scale) : 0f;
        float scrollH = showDetails ? MathF.Max(48f, availH - detailsH - 4f) : 0f;

        // Recessed log surface
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 4f));
        if (ImGui.BeginChild("ConsoleScrollRegion", new Vector2(0f, scrollH), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
        {
            bool mono = EditorUi.PushMono();
            bool hasFilter = !string.IsNullOrWhiteSpace(_filterText);
            int shown = 0;

            ImGuiTableFlags tableFlags = ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings;
            if (EditorPreferencesSystem.Current.AlternatingRows)
            {
                tableFlags |= ImGuiTableFlags.RowBg;
            }

            int colCount = _collapseDuplicates ? 4 : 3;
            bool clearRequested = false;
            if (ImGui.BeginTable("ConsoleLogTable", colCount, tableFlags))
            {
                ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, MathF.Round(64f * scale));
                ImGui.TableSetupColumn("Level", ImGuiTableColumnFlags.WidthFixed, MathF.Round(44f * scale));
                ImGui.TableSetupColumn("Message", ImGuiTableColumnFlags.WidthStretch);
                if (_collapseDuplicates)
                {
                    ImGui.TableSetupColumn("Count", ImGuiTableColumnFlags.WidthFixed, MathF.Round(46f * scale));
                }

                if (_collapseDuplicates)
                {
                    int groupCount = BuildCollapsedSnapshot(_collapsedScratch, applyActiveFilters: true);
                    for (int g = 0; g < groupCount; g++)
                    {
                        CollapsedConsoleEntry group = _collapsedScratch[g];
                        shown++;
                        DrawConsoleTableRow(g, group.SampleEntryIndex, in group.Sample, group.RepeatCount, showCountColumn: true, hasSelected, in selectedEntry, ref clearRequested);
                    }
                }
                else
                {
                    for (int i = 0; i < _entries.Count; i++)
                    {
                        EditorLogEntry entry = _entries[i];
                        if (!MatchesFilters(in entry, hasFilter))
                        {
                            continue;
                        }

                        shown++;
                        DrawConsoleTableRow(i, i, in entry, repeatCount: 1, showCountColumn: false, hasSelected, in selectedEntry, ref clearRequested);
                    }
                }

                ImGui.EndTable();
            }

            if (clearRequested)
            {
                Clear();
                hasSelected = false;
                showDetails = false;
            }

            EditorUi.PopFont(mono);

            if (shown == 0)
            {
                EditorUi.DrawWrappedEmptyState(
                    EditorIcons.Terminal,
                    _entries.Count == 0 ? "Console is clear" : "No matching console entries",
                    _entries.Count == 0
                        ? "Editor events, asset warnings, and build diagnostics will appear here."
                        : "Adjust the severity toggles or search filter above to view hidden messages.");
            }

            if (_scrollToBottom)
            {
                ImGui.SetScrollHereY(1.0f);
                _scrollToBottom = false;
            }
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();

        if (showDetails)
        {
            ImGui.Dummy(new Vector2(0f, 3f));
            DrawSelectedEntryDetailBar(in selectedEntry, detailsH, scale);
        }

        ImGui.End();
    }

    private void DrawConsoleTableRow(
        int rowId,
        int entryIndex,
        in EditorLogEntry entry,
        int repeatCount,
        bool showCountColumn,
        bool hasSelected,
        in EditorLogEntry selectedEntry,
        ref bool clearRequested)
    {
        ImGui.TableNextRow();
        ImGui.PushID(rowId);

        bool selected = showCountColumn
            ? (hasSelected && entry.Level == selectedEntry.Level && string.Equals(entry.Message, selectedEntry.Message, StringComparison.Ordinal))
            : _selectedEntryIndex == entryIndex;
        (string tag, Vector4 sevCol, Vector4 msgCol) = GetSeverityColors(entry.Level);

        // Col 0: Timestamp + full-row selectable
        ImGui.TableSetColumnIndex(0);
        float textH = ImGui.GetTextLineHeight();
        float rowH = MathF.Round(textH + 4f);
        float textOffsetY = EditorUi.CenteredTextY(0f, rowH, textH);
        if (ImGui.Selectable("##logRow", selected, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap, new Vector2(0f, rowH)))
        {
            _selectedEntryIndex = entryIndex;
        }

        if (ImGui.BeginPopupContextItem("##logRowCtx"))
        {
            _selectedEntryIndex = entryIndex;
            if (ImGui.MenuItem(EditorIcons.Copy + " Copy Message"))
            {
                ImGui.SetClipboardText(entry.Message);
            }

            if (ImGui.MenuItem(EditorIcons.Trash + " Clear Console"))
            {
                clearRequested = true;
            }

            ImGui.EndPopup();
        }

        ImGui.SameLine(0f, 0f);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + textOffsetY);
        ImGui.PushStyleColor(ImGuiCol.Text, selected && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : EditorTheme.TextMuted);
        ImGui.TextUnformatted($"{entry.Timestamp:HH:mm:ss}");
        ImGui.PopStyleColor();

        // Col 1: Severity badge pill
        ImGui.TableSetColumnIndex(1);
        Vector2 badgeMin = ImGui.GetCursorScreenPos();
        Vector2 tagSz = ImGui.CalcTextSize(tag);
        float badgeH = rowH;
        Vector2 badgeMax = new(badgeMin.X + tagSz.X + 10f, badgeMin.Y + badgeH);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        float bgAlpha = EditorTheme.IsLightTheme ? 0.16f : 0.24f;
        draw.AddRectFilled(badgeMin, badgeMax, EditorTheme.ColorU32(sevCol, bgAlpha), 3f);
        draw.AddText(
            new Vector2(MathF.Round(badgeMin.X + 5f), EditorUi.CenteredTextY(badgeMin.Y, badgeH, tagSz.Y)),
            EditorTheme.ColorU32(selected && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : sevCol),
            tag);
        ImGui.Dummy(new Vector2(tagSz.X + 10f, badgeH));

        // Col 2: Wrapped message
        ImGui.TableSetColumnIndex(2);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + textOffsetY);
        ImGui.PushStyleColor(ImGuiCol.Text, selected && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : msgCol);
        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted(entry.Message);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();

        // Col 3 (optional): Collapse repeat count pill
        if (showCountColumn)
        {
            ImGui.TableSetColumnIndex(3);
            string countText = repeatCount > 999 ? "999+" : repeatCount.ToString();
            Vector2 cMin = ImGui.GetCursorScreenPos();
            Vector2 cSz = ImGui.CalcTextSize(countText);
            float pillW = MathF.Max(22f, cSz.X + 10f);
            float pillH = rowH;
            Vector2 cMax = new(cMin.X + pillW, cMin.Y + pillH);
            Vector4 pillBg = repeatCount > 1 ? EditorTheme.BgButton : EditorTheme.BgPanelAlt;
            draw.AddRectFilled(cMin, cMax, EditorTheme.ColorU32(pillBg), pillH * 0.5f);
            draw.AddRect(cMin, cMax, EditorTheme.ColorU32(EditorTheme.BorderSubtle), pillH * 0.5f, ImDrawFlags.None, 1f);
            draw.AddText(
                new Vector2(MathF.Round(cMin.X + (pillW - cSz.X) * 0.5f), EditorUi.CenteredTextY(cMin.Y, pillH, cSz.Y)),
                EditorTheme.ColorU32(repeatCount > 1 ? EditorTheme.TextPrimary : EditorTheme.TextMuted),
                countText);
            ImGui.Dummy(new Vector2(pillW, pillH));
        }

        ImGui.PopID();
    }

    private void DrawSelectedEntryDetailBar(in EditorLogEntry entry, float height, float scale)
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgPanelAlt);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 4f));
        if (ImGui.BeginChild("ConsoleDetailBar", new Vector2(0f, height), ImGuiChildFlags.Borders))
        {
            (string tag, Vector4 sevCol, _) = GetSeverityColors(entry.Level);
            bool mono = EditorUi.PushMono(12.0f);

            ImGui.PushStyleColor(ImGuiCol.Text, sevCol);
            ImGui.TextUnformatted($"[{entry.Timestamp:HH:mm:ss}] [{tag}]");
            ImGui.PopStyleColor();
            ImGui.SameLine(0f, 8f);

            float rightButtonsW = MathF.Round(74f * scale);
            float msgW = MathF.Max(40f, ImGui.GetContentRegionAvail().X - rightButtonsW);
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + msgW);
            ImGui.TextUnformatted(entry.Message);
            ImGui.PopTextWrapPos();
            EditorUi.PopFont(mono);

            float btnY = 4f;
            float availW = ImGui.GetWindowWidth();
            ImGui.SetCursorPos(new Vector2(MathF.Max(8f, availW - rightButtonsW), btnY));
            if (EditorUi.ToolbarButton("ConsoleCopySel", EditorIcons.Copy, null, "Copy selected message", height: MathF.Round(20f * scale)))
            {
                ImGui.SetClipboardText(entry.Message);
            }

            ImGui.SameLine(0f, 4f);
            if (EditorUi.ToolbarButton("ConsoleCloseSel", EditorIcons.Close, null, "Close details", height: MathF.Round(20f * scale)))
            {
                _selectedEntryIndex = -1;
            }
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
    }

    private bool MatchesFilters(in EditorLogEntry entry, bool hasFilter)
    {
        if ((entry.Level == EditorLogLevel.Info && !_showInfo) ||
            (entry.Level == EditorLogLevel.Warn && !_showWarn) ||
            (entry.Level == EditorLogLevel.Error && !_showError))
        {
            return false;
        }

        if (hasFilter && !entry.Message.Contains(_filterText, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static (string Tag, Vector4 SeverityColor, Vector4 MessageColor) GetSeverityColors(EditorLogLevel level)
    {
        switch (level)
        {
            case EditorLogLevel.Error:
                return (
                    "ERR",
                    EditorTheme.Danger,
                    EditorTheme.IsLightTheme ? EditorTheme.Danger : new Vector4(1.00f, 0.66f, 0.66f, 1.0f));

            case EditorLogLevel.Warn:
                return (
                    "WRN",
                    EditorTheme.Warning,
                    EditorTheme.IsLightTheme ? EditorTheme.Warning : new Vector4(1.00f, 0.86f, 0.52f, 1.0f));

            default:
                return (
                    "INF",
                    EditorTheme.AccentBright,
                    EditorTheme.TextPrimary);
        }
    }

    private void IncrementCount(EditorLogLevel level)
    {
        if (level == EditorLogLevel.Error)
        {
            _errorCount++;
        }
        else if (level == EditorLogLevel.Warn)
        {
            _warnCount++;
        }
        else
        {
            _infoCount++;
        }
    }

    private void DecrementCount(EditorLogLevel level)
    {
        if (level == EditorLogLevel.Error)
        {
            if (_errorCount > 0)
            {
                _errorCount--;
            }
        }
        else if (level == EditorLogLevel.Warn)
        {
            if (_warnCount > 0)
            {
                _warnCount--;
            }
        }
        else
        {
            if (_infoCount > 0)
            {
                _infoCount--;
            }
        }
    }
}

/// <summary>
/// Compact UTF-8 JSON snapshot Undo/Redo stack (capped at <see cref="MaxSnapshots"/> entries).
/// </summary>
public sealed class EditorUndoStack
{
    public const int MaxSnapshots = 64;

    private readonly List<byte[]> _snapshots = new(MaxSnapshots);
    private int _cursor = -1;

    public int Count => _snapshots.Count;

    public int Cursor => _cursor;

    public bool CanUndo => _cursor > 0;

    public bool CanRedo => _cursor >= 0 && _cursor + 1 < _snapshots.Count;

    public void Reset(byte[] initialSnapshot)
    {
        _snapshots.Clear();
        _snapshots.Add(initialSnapshot);
        _cursor = 0;
    }

    public bool Push(byte[] snapshot)
    {
        if (_cursor >= 0 && _cursor < _snapshots.Count && _snapshots[_cursor].AsSpan().SequenceEqual(snapshot))
        {
            return false;
        }

        if (_cursor + 1 < _snapshots.Count)
        {
            _snapshots.RemoveRange(_cursor + 1, _snapshots.Count - (_cursor + 1));
        }

        _snapshots.Add(snapshot);
        if (_snapshots.Count > MaxSnapshots)
        {
            _snapshots.RemoveAt(0);
        }

        _cursor = _snapshots.Count - 1;
        return true;
    }

    public bool TryUndo(out byte[] snapshot)
    {
        if (!CanUndo)
        {
            snapshot = Array.Empty<byte>();
            return false;
        }

        _cursor--;
        snapshot = _snapshots[_cursor];
        return true;
    }

    public bool TryRedo(out byte[] snapshot)
    {
        if (!CanRedo)
        {
            snapshot = Array.Empty<byte>();
            return false;
        }

        _cursor++;
        snapshot = _snapshots[_cursor];
        return true;
    }
}

/// <summary>
/// Authoring document wrapping single-emitter and multi-layer compound <see cref="VfxCompoundData"/>
/// with JSON round-trip, dirty tracking, layer operations, and Undo/Redo.
/// </summary>
public sealed class VfxDocument
{
    public VfxCompoundData Compound;
    public string? FilePath;
    public bool IsDirty;
    public readonly EditorUndoStack Undo = new();

    private int _activeLayerIndex;

    public VfxDocument()
    {
        NewDefault();
    }

    public int LayerCount => Math.Clamp(Compound.LayerCount, 1, VfxCompoundData.MaxLayers);

    public bool IsCompound => Compound.IsCompound != 0 || Compound.LayerCount > 1;

    public int ActiveLayerIndex
    {
        get => ClampActiveLayerIndex();
        set => _activeLayerIndex = Math.Clamp(value, 0, Math.Max(0, LayerCount - 1));
    }

    public ref VfxPresetData Preset
    {
        get
        {
            EnsureAtLeastOneLayer();
            return ref Compound.Layers[ClampActiveLayerIndex()].Preset;
        }
    }

    public ref VfxPresetData Data => ref Preset;

    public ref VfxLayerData ActiveLayer
    {
        get
        {
            EnsureAtLeastOneLayer();
            return ref Compound.Layers[ClampActiveLayerIndex()];
        }
    }

    public ref VfxLayerData GetLayerRef(int index)
    {
        EnsureAtLeastOneLayer();
        int clamped = Math.Clamp(index, 0, LayerCount - 1);
        return ref Compound.Layers[clamped];
    }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrEmpty(FilePath))
            {
                return Path.GetFileName(FilePath);
            }

            EnsureAtLeastOneLayer();
            if (IsCompound && Compound.Name.Length > 0)
            {
                return $"{Compound.Name}.vfx.json";
            }

            ref readonly VfxPresetData activePreset = ref Compound.Layers[ClampActiveLayerIndex()].Preset;
            return $"{(activePreset.Name.Length > 0 ? activePreset.Name.ToString() : "untitled")}.vfx.json";
        }
    }

    public void NewDefault()
    {
        Compound = VfxCompoundData.Default;
        Compound.Layers[0].Enabled = 1;
        _activeLayerIndex = 0;
        FilePath = null;
        IsDirty = false;
        Undo.Reset(VfxDataSystem.SerializeCompoundToUtf8(in Compound, indented: false));
    }

    public void CommitUndo()
    {
        PrepareCompoundForSerialization();
        byte[] snap = VfxDataSystem.SerializeCompoundToUtf8(in Compound, indented: false);
        if (Undo.Push(snap))
        {
            IsDirty = true;
        }
    }

    public bool TryUndo()
    {
        if (!Undo.TryUndo(out byte[] snap))
        {
            return false;
        }

        if (!VfxDataSystem.TryLoadCompoundFromBytes(snap, out VfxCompoundData loaded, out _))
        {
            _ = Undo.TryRedo(out _);
            return false;
        }

        NormalizeLoadedCompound(ref loaded);
        Compound = loaded;
        _activeLayerIndex = ClampActiveLayerIndex();
        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!VfxDataSystem.TryLoadCompoundFromBytes(snap, out VfxCompoundData loaded, out _))
        {
            _ = Undo.TryUndo(out _);
            return false;
        }

        NormalizeLoadedCompound(ref loaded);
        Compound = loaded;
        _activeLayerIndex = ClampActiveLayerIndex();
        IsDirty = true;
        return true;
    }

    public bool TryLoadFromBytes(ReadOnlySpan<byte> jsonUtf8, out string error)
    {
        if (!VfxDataSystem.TryLoadCompoundFromBytes(jsonUtf8, out VfxCompoundData loaded, out error))
        {
            return false;
        }

        NormalizeLoadedCompound(ref loaded);
        Compound = loaded;
        _activeLayerIndex = 0;
        IsDirty = false;
        Undo.Reset(VfxDataSystem.SerializeCompoundToUtf8(in Compound, indented: false));
        return true;
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (!VfxDataSystem.TryLoadCompoundFromFile(path, out VfxCompoundData loaded, out error))
        {
            return false;
        }

        NormalizeLoadedCompound(ref loaded);
        Compound = loaded;
        _activeLayerIndex = 0;
        FilePath = Path.GetFullPath(path);
        IsDirty = false;
        Undo.Reset(VfxDataSystem.SerializeCompoundToUtf8(in Compound, indented: false));
        return true;
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for VFX document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            PrepareCompoundForSerialization();
            VfxDataSystem.SaveCompoundToFile(fullPath, in Compound, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool AddLayer(string? name = null)
    {
        EnsureAtLeastOneLayer();
        if (Compound.LayerCount >= VfxCompoundData.MaxLayers)
        {
            return false;
        }

        int newIdx = Compound.LayerCount;
        VfxPresetData preset = VfxPresetData.Default;
        preset.Name = FixedString64.From(string.IsNullOrWhiteSpace(name) ? $"layer_{newIdx + 1}" : name.Trim());
        preset.Seed = (uint)(1337 + newIdx * 7919);

        VfxLayerData layer = VfxLayerData.FromPreset(in preset, Vec3.Zero, enabled: true);
        return AddLayer(in layer);
    }

    public bool AddLayer(in VfxLayerData layer)
    {
        EnsureAtLeastOneLayer();
        if (Compound.LayerCount >= VfxCompoundData.MaxLayers)
        {
            return false;
        }

        if (Compound.Name.Length == 0 && Compound.LayerCount > 0)
        {
            Compound.Name = Compound.Layers[0].Preset.Name;
        }

        if (!Compound.TryAddLayer(in layer))
        {
            return false;
        }

        Compound.IsCompound = 1;
        _activeLayerIndex = Compound.LayerCount - 1;
        IsDirty = true;
        CommitUndo();
        return true;
    }

    public bool DuplicateLayer(int index)
    {
        EnsureAtLeastOneLayer();
        int count = Compound.LayerCount;
        if (count >= VfxCompoundData.MaxLayers || index < 0 || index >= count)
        {
            return false;
        }

        VfxLayerData copy = Compound.GetLayer(index);
        string baseName = copy.Preset.Name.Length > 0 ? copy.Preset.Name.ToString() : $"layer_{index + 1}";
        copy.Preset.Name = FixedString64.From($"{baseName}_copy");
        copy.Preset.Seed = unchecked(copy.Preset.Seed + 7919u);
        if (copy.Preset.Seed == 0u)
        {
            copy.Preset.Seed = 1337u;
        }

        int insertAt = index + 1;
        for (int i = count; i > insertAt; i--)
        {
            Compound.Layers[i] = Compound.Layers[i - 1];
        }

        Compound.Layers[insertAt] = copy;
        Compound.LayerCount = count + 1;
        Compound.IsCompound = 1;
        if (Compound.Name.Length == 0)
        {
            Compound.Name = Compound.Layers[0].Preset.Name;
        }

        _activeLayerIndex = insertAt;
        IsDirty = true;
        CommitUndo();
        return true;
    }

    public bool RemoveLayer(int index)
    {
        EnsureAtLeastOneLayer();
        if (Compound.LayerCount <= 1 || index < 0 || index >= Compound.LayerCount)
        {
            return false;
        }

        if (!Compound.RemoveLayer(index))
        {
            return false;
        }

        if (Compound.LayerCount == 1 &&
            Compound.Layers[0].LocalOffset.Equals(Vec3.Zero) &&
            Compound.Layers[0].Enabled != 0)
        {
            Compound.IsCompound = 0;
            Compound.Name = Compound.Layers[0].Preset.Name;
        }

        if (_activeLayerIndex >= Compound.LayerCount)
        {
            _activeLayerIndex = Compound.LayerCount - 1;
        }
        else if (_activeLayerIndex > index)
        {
            _activeLayerIndex--;
        }

        IsDirty = true;
        CommitUndo();
        return true;
    }

    public bool MoveLayer(int index, int delta)
    {
        EnsureAtLeastOneLayer();
        int target = index + delta;
        if (delta == 0 || index < 0 || index >= Compound.LayerCount || target < 0 || target >= Compound.LayerCount)
        {
            return false;
        }

        VfxLayerData tmp = Compound.Layers[index];
        Compound.Layers[index] = Compound.Layers[target];
        Compound.Layers[target] = tmp;

        if (_activeLayerIndex == index)
        {
            _activeLayerIndex = target;
        }
        else if (_activeLayerIndex == target)
        {
            _activeLayerIndex = index;
        }

        IsDirty = true;
        CommitUndo();
        return true;
    }

    public bool SetLayerEnabled(int index, bool enabled, bool commitUndo = true)
    {
        EnsureAtLeastOneLayer();
        if (index < 0 || index >= Compound.LayerCount)
        {
            return false;
        }

        byte flag = (byte)(enabled ? 1 : 0);
        bool changed = Compound.Layers[index].Enabled != flag;
        Compound.Layers[index].Enabled = flag;

        if (!IsCompound && index == 0)
        {
            if (Compound.Layers[0].Preset.Enabled != flag)
            {
                Compound.Layers[0].Preset.Enabled = flag;
                changed = true;
            }
        }

        if (!changed)
        {
            return false;
        }

        IsDirty = true;
        if (commitUndo)
        {
            CommitUndo();
        }

        return true;
    }

    public bool SetLayerOffset(int index, Vec3 localOffset, bool commitUndo = true)
    {
        EnsureAtLeastOneLayer();
        if (index < 0 || index >= Compound.LayerCount)
        {
            return false;
        }

        Vec3 sanitized = new(
            float.IsFinite(localOffset.X) ? localOffset.X : 0f,
            float.IsFinite(localOffset.Y) ? localOffset.Y : 0f,
            float.IsFinite(localOffset.Z) ? localOffset.Z : 0f);

        if (Compound.Layers[index].LocalOffset.Equals(sanitized))
        {
            return false;
        }

        Compound.Layers[index].LocalOffset = sanitized;
        if (!sanitized.Equals(Vec3.Zero))
        {
            Compound.IsCompound = 1;
            if (Compound.Name.Length == 0)
            {
                Compound.Name = Compound.Layers[0].Preset.Name;
            }
        }

        IsDirty = true;
        if (commitUndo)
        {
            CommitUndo();
        }

        return true;
    }

    public void SetCompound(in VfxCompoundData compound, bool commitUndo = true)
    {
        VfxCompoundData copy = compound;
        NormalizeLoadedCompound(ref copy);
        Compound = copy;
        _activeLayerIndex = 0;
        IsDirty = true;
        if (commitUndo)
        {
            CommitUndo();
        }
    }

    private void EnsureAtLeastOneLayer()
    {
        if (Compound.LayerCount <= 0)
        {
            Compound = VfxCompoundData.Default;
            Compound.Layers[0].Enabled = 1;
            _activeLayerIndex = 0;
        }
        else if (Compound.LayerCount > VfxCompoundData.MaxLayers)
        {
            Compound.LayerCount = VfxCompoundData.MaxLayers;
        }
    }

    private int ClampActiveLayerIndex()
    {
        int count = LayerCount;
        if (_activeLayerIndex < 0)
        {
            _activeLayerIndex = 0;
        }
        else if (_activeLayerIndex >= count)
        {
            _activeLayerIndex = count - 1;
        }

        return _activeLayerIndex;
    }

    private void PrepareCompoundForSerialization()
    {
        EnsureAtLeastOneLayer();
        if (Compound.LayerCount > 1)
        {
            Compound.IsCompound = 1;
        }
        else if (Compound.IsCompound == 0)
        {
            Compound.Name = Compound.Layers[0].Preset.Name;
            if (!Compound.Layers[0].LocalOffset.Equals(Vec3.Zero))
            {
                Compound.IsCompound = 1;
            }
        }

        if (Compound.IsCompound != 0 && Compound.Name.Length == 0)
        {
            Compound.Name = Compound.Layers[0].Preset.Name;
        }
    }

    private static void NormalizeLoadedCompound(ref VfxCompoundData loaded)
    {
        if (loaded.LayerCount <= 0)
        {
            loaded = VfxCompoundData.Default;
        }
        else if (loaded.LayerCount > VfxCompoundData.MaxLayers)
        {
            loaded.LayerCount = VfxCompoundData.MaxLayers;
        }

        if (loaded.IsCompound == 0 && loaded.LayerCount == 1)
        {
            loaded.Layers[0].Enabled = loaded.Layers[0].Preset.Enabled;
            loaded.Name = loaded.Layers[0].Preset.Name;
        }
    }
}

/// <summary>
/// Authoring document wrapping <see cref="LookPresetData"/> with JSON round-trip, dirty tracking, and Undo/Redo.
/// </summary>
public sealed class LookDocument
{
    public LookPresetData Preset;
    public string? FilePath;
    public bool IsDirty;
    public readonly EditorUndoStack Undo = new();

    public LookDocument()
    {
        NewDefault();
    }

    public string DisplayName => string.IsNullOrEmpty(FilePath)
        ? $"{(Preset.Name.Length > 0 ? Preset.Name.ToString() : "untitled")}.look.json"
        : Path.GetFileName(FilePath);

    public void NewDefault()
    {
        Preset = LookPresetData.Default;
        FilePath = null;
        IsDirty = false;
        Undo.Reset(LookDataSystem.SerializeToUtf8(in Preset, indented: false));
    }

    public void CommitUndo()
    {
        byte[] snap = LookDataSystem.SerializeToUtf8(in Preset, indented: false);
        if (Undo.Push(snap))
        {
            IsDirty = true;
        }
    }

    public bool TryUndo()
    {
        if (!Undo.TryUndo(out byte[] snap))
        {
            return false;
        }

        if (!LookDataSystem.TryLoadFromBytes(snap, out LookPresetData loaded, out _))
        {
            return false;
        }

        Preset = loaded;
        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!LookDataSystem.TryLoadFromBytes(snap, out LookPresetData loaded, out _))
        {
            return false;
        }

        Preset = loaded;
        IsDirty = true;
        return true;
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (!LookDataSystem.TryLoadFromFile(path, out LookPresetData loaded, out error))
        {
            return false;
        }

        Preset = loaded;
        FilePath = Path.GetFullPath(path);
        IsDirty = false;
        Undo.Reset(LookDataSystem.SerializeToUtf8(in Preset, indented: false));
        return true;
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for Look preset document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            LookDataSystem.SaveToFile(fullPath, in Preset, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

/// <summary>
/// Authoring document wrapping <see cref="LevelAssetData"/> tables with guaranteed leak-free arena marshaling,
/// marker property maintenance, JSON round-trip, and Undo/Redo.
/// </summary>
public sealed unsafe class LevelDocument
{
    public string Name = "starter_level";
    public string LookPresetPath = string.Empty;
    public string TilemapPath = string.Empty;
    public readonly List<LevelObjectData> Objects = new();
    public readonly List<LevelColliderData> Colliders = new();
    public readonly List<LevelMarkerData> Markers = new();
    public readonly List<LevelPropertyData> Properties = new();
    public string? FilePath;
    public bool IsDirty;
    public int LoadRevision
    {
        get; private set;
    }
    public readonly EditorUndoStack Undo = new();

    public LevelDocument()
    {
        NewDefault();
    }

    public string DisplayName => string.IsNullOrEmpty(FilePath)
        ? $"{(string.IsNullOrWhiteSpace(Name) ? "untitled" : Name)}.blevel.json"
        : Path.GetFileName(FilePath);

    public void NewDefault()
    {
        Name = "starter_level";
        LookPresetPath = string.Empty;
        TilemapPath = string.Empty;
        Objects.Clear();
        Colliders.Clear();
        Markers.Clear();
        Properties.Clear();

        LevelObjectData floor = LevelObjectData.Default;
        floor.Id = StringId.Hash("ground_platform");
        floor.Name = FixedString64.From("GroundPlatform");
        floor.Kind = LevelObjectKind.GltfModel;
        floor.AssetName = FixedString256.From("__preview_box__");
        floor.Position = new Vec3(0f, -0.25f, 0f);
        floor.Scale = new Vec3(14f, 0.5f, 14f);
        floor.Color = new ColorF(0.24f, 0.28f, 0.35f, 1f);
        Objects.Add(floor);

        LevelObjectData pillar = LevelObjectData.Default;
        pillar.Id = StringId.Hash("center_crystal");
        pillar.Name = FixedString64.From("HeroCrystal");
        pillar.Kind = LevelObjectKind.GltfModel;
        pillar.AssetName = FixedString256.From("__preview_crystal__");
        pillar.Position = new Vec3(0f, 0.2f, 0f);
        pillar.Scale = new Vec3(1.1f, 1.1f, 1.1f);
        pillar.Color = new ColorF(0.25f, 0.85f, 1.0f, 1f);
        Objects.Add(pillar);

        LevelObjectData crate = LevelObjectData.Default;
        crate.Id = StringId.Hash("crate_01");
        crate.Name = FixedString64.From("Crate01");
        crate.Kind = LevelObjectKind.GltfModel;
        crate.AssetName = FixedString256.From("__preview_box__");
        crate.Position = new Vec3(3.0f, 0.5f, -1.5f);
        crate.RotationEulerDeg = new Vec3(0f, 25f, 0f);
        crate.Scale = new Vec3(1.2f, 1.0f, 1.2f);
        crate.Color = new ColorF(0.82f, 0.54f, 0.28f, 1f);
        Objects.Add(crate);

        LevelObjectData light = LevelObjectData.Default;
        light.Id = StringId.Hash("key_point_light");
        light.Name = FixedString64.From("WarmPointLight");
        light.Kind = LevelObjectKind.PointLight;
        light.Position = new Vec3(-2.5f, 2.8f, 2.2f);
        light.Color = new ColorF(1.0f, 0.82f, 0.55f, 1f);
        light.LightRadius = 10f;
        light.LightIntensity = 2.4f;
        Objects.Add(light);

        LevelObjectData emitter = LevelObjectData.Default;
        emitter.Id = StringId.Hash("spark_emitter");
        emitter.Name = FixedString64.From("SparkEmitter");
        emitter.Kind = LevelObjectKind.ParticleEmitter;
        emitter.Position = new Vec3(0f, 2.2f, 0f);
        emitter.Color = ColorF.Gold;
        Objects.Add(emitter);

        Colliders.Add(new LevelColliderData
        {
            Id = StringId.Hash("floor_collider"),
            Name = FixedString64.From("FloorCollider"),
            Kind = LevelColliderKind.Box3D,
            Center = new Vec3(0f, -0.25f, 0f),
            HalfExtents = new Vec3(7f, 0.25f, 7f),
            Radius = 0.5f,
            LayerMask = 1u,
            IsTrigger = 0,
        });

        Properties.Add(new LevelPropertyData
        {
            Key = StringId.Hash("team"),
            KeyText = FixedString64.From("team"),
            Kind = LevelPropertyKind.Int,
            IntValue = 1,
            FloatValue = 1f,
        });

        Markers.Add(new LevelMarkerData
        {
            Id = StringId.Hash("player_spawn_0"),
            Name = FixedString64.From("PlayerSpawn0"),
            Kind = StringId.Hash("PlayerSpawn"),
            KindText = FixedString64.From("PlayerSpawn"),
            Position = new Vec3(-3.0f, 0.0f, 3.0f),
            RotationEulerDeg = Vec3.Zero,
            Scale = Vec3.One,
            PropertyStart = 0,
            PropertyCount = 1,
        });

        FilePath = null;
        IsDirty = false;
        LoadRevision++;
        Undo.Reset(SerializeToUtf8(indented: false));
    }

    public void NewEmpty(string? name = null)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "empty_scene" : name;
        LookPresetPath = string.Empty;
        TilemapPath = string.Empty;
        Objects.Clear();
        Colliders.Clear();
        Markers.Clear();
        Properties.Clear();
        FilePath = null;
        IsDirty = false;
        LoadRevision++;
        Undo.Reset(SerializeToUtf8(indented: false));
    }

    public LevelAssetData MaterializeIntoArena(ref LinearArena dstArena)
    {
        LevelObjectData* objs = Objects.Count > 0 ? dstArena.Alloc<LevelObjectData>(Objects.Count, 64) : null;
        for (int i = 0; i < Objects.Count; i++)
        {
            objs[i] = Objects[i];
        }

        LevelColliderData* cols = Colliders.Count > 0 ? dstArena.Alloc<LevelColliderData>(Colliders.Count, 64) : null;
        for (int i = 0; i < Colliders.Count; i++)
        {
            cols[i] = Colliders[i];
        }

        LevelMarkerData* mks = Markers.Count > 0 ? dstArena.Alloc<LevelMarkerData>(Markers.Count, 64) : null;
        for (int i = 0; i < Markers.Count; i++)
        {
            mks[i] = Markers[i];
        }

        LevelPropertyData* props = Properties.Count > 0 ? dstArena.Alloc<LevelPropertyData>(Properties.Count, 64) : null;
        for (int i = 0; i < Properties.Count; i++)
        {
            props[i] = Properties[i];
        }

        return new LevelAssetData
        {
            SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
            Name = FixedString64.From(Name),
            LookPresetPath = FixedString256.From(LookPresetPath),
            TilemapPath = FixedString256.From(TilemapPath),
            Objects = objs,
            ObjectCount = Objects.Count,
            Colliders = cols,
            ColliderCount = Colliders.Count,
            Markers = mks,
            MarkerCount = Markers.Count,
            Properties = props,
            PropertyCount = Properties.Count,
        };
    }

    public byte[] SerializeToUtf8(bool indented = true)
    {
        nuint bytesNeeded = EstimateArenaBytes();
        LinearArena arena = LinearArena.Create(bytesNeeded, StringId.Hash("LevelDocSerialize").Value);
        try
        {
            LevelAssetData asset = MaterializeIntoArena(ref arena);
            return LevelDataSystem.SerializeToUtf8(in asset, indented);
        }
        finally
        {
            arena.Dispose();
        }
    }

    internal static nuint EstimateLoadArenaBytes(ReadOnlySpan<byte> utf8)
    {
        const ulong MinBytes = 256UL * 1024UL;
        const ulong MaxBytes = 256UL * 1024UL * 1024UL;
        const ulong HeaderMargin = 65536UL;

        int braceCount = utf8.Count((byte)'{');
        ulong maxElemBytes = (ulong)Math.Max(
            Math.Max(sizeof(LevelObjectData), sizeof(LevelColliderData)),
            Math.Max(sizeof(LevelMarkerData), sizeof(LevelPropertyData)));
        ulong byBraceCount = braceCount > 0
            ? Math.Min(MaxBytes, (ulong)braceCount * maxElemBytes + HeaderMargin)
            : MinBytes;
        ulong byUtf8Size = Math.Min(MaxBytes, (ulong)Math.Max(0, utf8.Length) * 8UL + HeaderMargin);
        ulong needed = Math.Max(MinBytes, Math.Max(byBraceCount, byUtf8Size));
        return (nuint)Math.Min(MaxBytes, needed);
    }

    public bool TryLoadFromBytes(ReadOnlySpan<byte> utf8, out string error)
    {
        nuint arenaCap = EstimateLoadArenaBytes(utf8);
        LinearArena arena = LinearArena.Create(arenaCap, StringId.Hash("LevelDocLoad").Value);
        try
        {
            if (!LevelDataSystem.TryLoadFromBytes(utf8, ref arena, out LevelAssetData loaded, out error))
            {
                return false;
            }

            CopyFromAsset(in loaded);
            return true;
        }
        finally
        {
            arena.Dispose();
        }
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"Level file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (!TryLoadFromBytes(bytes, out error))
            {
                return false;
            }

            FilePath = Path.GetFullPath(path);
            IsDirty = false;
            LoadRevision++;
            Undo.Reset(SerializeToUtf8(indented: false));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for Level document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        LinearArena arena = LinearArena.Create(EstimateArenaBytes(), StringId.Hash("LevelDocSave").Value);
        try
        {
            string fullPath = Path.GetFullPath(path);
            LevelAssetData asset = MaterializeIntoArena(ref arena);
            LevelDataSystem.SaveToFile(fullPath, in asset, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            arena.Dispose();
        }
    }

    public void CommitUndo()
    {
        byte[] snap = SerializeToUtf8(indented: false);
        if (Undo.Push(snap))
        {
            IsDirty = true;
        }
    }

    public bool TryUndo()
    {
        if (!Undo.TryUndo(out byte[] snap))
        {
            return false;
        }

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool WouldCreateParentCycle(int childIndex, int newParentIndex)
    {
        if (newParentIndex < 0)
        {
            return false;
        }

        if (childIndex == newParentIndex)
        {
            return true;
        }

        int cur = newParentIndex;
        int guard = Objects.Count + 1;
        while (cur >= 0 && cur < Objects.Count && guard-- > 0)
        {
            if (cur == childIndex)
            {
                return true;
            }

            cur = Objects[cur].ParentIndex;
        }

        return false;
    }

    public void RemoveObjectAt(int index)
    {
        if ((uint)index >= (uint)Objects.Count)
        {
            return;
        }

        int removedParent = Objects[index].ParentIndex;
        Objects.RemoveAt(index);
        for (int i = 0; i < Objects.Count; i++)
        {
            LevelObjectData obj = Objects[i];
            if (obj.ParentIndex == index)
            {
                obj.ParentIndex = removedParent > index ? removedParent - 1 : removedParent;
            }
            else if (obj.ParentIndex > index)
            {
                obj.ParentIndex--;
            }

            Objects[i] = obj;
        }
    }

    public void AddMarkerProperty(int markerIndex, LevelPropertyData property)
    {
        if ((uint)markerIndex >= (uint)Markers.Count)
        {
            return;
        }

        LevelMarkerData mk = Markers[markerIndex];
        int insertPos = mk.PropertyCount > 0
            ? Math.Clamp(mk.PropertyStart + mk.PropertyCount, 0, Properties.Count)
            : Properties.Count;
        if (mk.PropertyCount <= 0)
        {
            mk.PropertyStart = insertPos;
        }

        Properties.Insert(insertPos, property);
        mk.PropertyCount++;
        Markers[markerIndex] = mk;

        for (int i = 0; i < Markers.Count; i++)
        {
            if (i == markerIndex)
            {
                continue;
            }

            LevelMarkerData other = Markers[i];
            if (other.PropertyCount > 0 && other.PropertyStart >= insertPos)
            {
                other.PropertyStart++;
                Markers[i] = other;
            }
        }
    }

    public void RemoveMarkerProperty(int markerIndex, int localPropIndex)
    {
        if ((uint)markerIndex >= (uint)Markers.Count)
        {
            return;
        }

        LevelMarkerData mk = Markers[markerIndex];
        if ((uint)localPropIndex >= (uint)mk.PropertyCount)
        {
            return;
        }

        int absIdx = mk.PropertyStart + localPropIndex;
        if ((uint)absIdx >= (uint)Properties.Count)
        {
            return;
        }

        Properties.RemoveAt(absIdx);
        mk.PropertyCount--;
        if (mk.PropertyCount <= 0)
        {
            mk.PropertyStart = 0;
            mk.PropertyCount = 0;
        }

        Markers[markerIndex] = mk;

        for (int i = 0; i < Markers.Count; i++)
        {
            if (i == markerIndex)
            {
                continue;
            }

            LevelMarkerData other = Markers[i];
            if (other.PropertyCount > 0 && other.PropertyStart > absIdx)
            {
                other.PropertyStart--;
                Markers[i] = other;
            }
        }
    }

    public void RemoveMarkerAt(int markerIndex)
    {
        if ((uint)markerIndex >= (uint)Markers.Count)
        {
            return;
        }

        LevelMarkerData mk = Markers[markerIndex];
        int propStart = mk.PropertyStart;
        int propCount = mk.PropertyCount;
        Markers.RemoveAt(markerIndex);

        if (propCount > 0 && propStart >= 0 && propStart + propCount <= Properties.Count)
        {
            Properties.RemoveRange(propStart, propCount);
            for (int i = 0; i < Markers.Count; i++)
            {
                LevelMarkerData other = Markers[i];
                if (other.PropertyCount > 0 && other.PropertyStart > propStart)
                {
                    other.PropertyStart -= propCount;
                    Markers[i] = other;
                }
            }
        }
    }

    private void CopyFromAsset(in LevelAssetData loaded)
    {
        Name = loaded.Name.Length > 0 ? loaded.Name.ToString() : "level";
        LookPresetPath = loaded.LookPresetPath.Length > 0 ? loaded.LookPresetPath.ToString() : string.Empty;
        TilemapPath = loaded.TilemapPath.Length > 0 ? loaded.TilemapPath.ToString() : string.Empty;

        Objects.Clear();
        if (loaded.Objects != null && loaded.ObjectCount > 0)
        {
            for (int i = 0; i < loaded.ObjectCount; i++)
            {
                Objects.Add(loaded.Objects[i]);
            }
        }

        Colliders.Clear();
        if (loaded.Colliders != null && loaded.ColliderCount > 0)
        {
            for (int i = 0; i < loaded.ColliderCount; i++)
            {
                Colliders.Add(loaded.Colliders[i]);
            }
        }

        Markers.Clear();
        if (loaded.Markers != null && loaded.MarkerCount > 0)
        {
            for (int i = 0; i < loaded.MarkerCount; i++)
            {
                Markers.Add(loaded.Markers[i]);
            }
        }

        Properties.Clear();
        if (loaded.Properties != null && loaded.PropertyCount > 0)
        {
            for (int i = 0; i < loaded.PropertyCount; i++)
            {
                Properties.Add(loaded.Properties[i]);
            }
        }
    }

    private nuint EstimateArenaBytes()
    {
        ulong total = 16384UL;
        total += (ulong)Objects.Count * (ulong)sizeof(LevelObjectData) + 256UL;
        total += (ulong)Colliders.Count * (ulong)sizeof(LevelColliderData) + 256UL;
        total += (ulong)Markers.Count * (ulong)sizeof(LevelMarkerData) + 256UL;
        total += (ulong)Properties.Count * (ulong)sizeof(LevelPropertyData) + 256UL;
        return (nuint)Math.Max(65536UL, total * 2UL);
    }
}

/// <summary>
/// Authoring document wrapping <see cref="UiLayoutAsset"/> nodes with guaranteed leak-free arena marshaling,
/// tree editing helpers, JSON round-trip, and Undo/Redo.
/// </summary>
public sealed unsafe class UiDocument
{
    public string Name = "hud_main";
    public float ReferenceWidth = 1280f;
    public float ReferenceHeight = 720f;
    public UiScaleMode ScaleMode = UiLayoutAsset.DefaultScaleMode;
    public float ScaleMatch = UiLayoutAsset.DefaultScaleMatch;
    public readonly List<UiLayoutNodeData> Nodes = new();
    public string? FilePath;
    public bool IsDirty;
    public int LoadRevision
    {
        get; private set;
    }
    public readonly EditorUndoStack Undo = new();

    public UiDocument()
    {
        NewDefault();
    }

    public string DisplayName => string.IsNullOrEmpty(FilePath)
        ? $"{(string.IsNullOrWhiteSpace(Name) ? "untitled" : Name)}.ui.json"
        : Path.GetFileName(FilePath);

    public void NewDefault()
    {
        Name = "hud_main";
        ReferenceWidth = 1280f;
        ReferenceHeight = 720f;
        ScaleMode = UiLayoutAsset.DefaultScaleMode;
        ScaleMatch = UiLayoutAsset.DefaultScaleMatch;
        Nodes.Clear();

        // 0: Centered card panel
        UiStyle cardStyle = UiStyle.DefaultPanel(new ColorF(0.08f, 0.11f, 0.17f, 0.94f));
        cardStyle.Direction = UiLayoutDirection.Column;
        cardStyle.Anchor = UiAnchor.Center;
        cardStyle.Width = UiSize.Fixed(440f);
        cardStyle.Height = UiSize.Fit(320f);
        cardStyle.Padding = UiEdges.All(20f);
        cardStyle.Gap = 12f;
        cardStyle.AlignItems = UiAlign.Stretch;

        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("root_panel"),
            IdText = FixedString64.From("root_panel"),
            Name = FixedString64.From("MainMenuCard"),
            ParentIndex = -1,
            Kind = UiNodeKind.Container,
            Style = cardStyle,
            Visible = 1,
        });

        // 1: Header title label
        UiStyle titleStyle = UiStyle.DefaultLabel(default, 0.62f, new ColorF(0.32f, 0.86f, 1.0f, 1f));
        titleStyle.TextAlignH = TextAlignmentH.Center;
        titleStyle.Width = UiSize.Grow(1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("title_label"),
            IdText = FixedString64.From("title_label"),
            Name = FixedString64.From("TitleLabel"),
            ParentIndex = 0,
            Kind = UiNodeKind.Label,
            Style = titleStyle,
            Text = FixedString256.From("BRING ENGINE HUD"),
            Visible = 1,
        });

        // 2: Health progress bar
        UiStyle hpStyle = UiStyle.DefaultProgressBar(380f, 22f);
        hpStyle.Width = UiSize.Grow(1f);
        hpStyle.AccentColor = new ColorF(0.24f, 0.85f, 0.48f, 1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("hp_bar"),
            IdText = FixedString64.From("hp_bar"),
            Name = FixedString64.From("HealthBar"),
            ParentIndex = 0,
            Kind = UiNodeKind.ProgressBar,
            Style = hpStyle,
            MinValue = 0f,
            MaxValue = 100f,
            DefaultFloat = 76f,
            Visible = 1,
        });

        // 3: Volume slider
        UiStyle sliderStyle = UiStyle.DefaultProgressBar(380f, 24f);
        sliderStyle.Width = UiSize.Grow(1f);
        sliderStyle.AccentColor = new ColorF(0.28f, 0.72f, 0.98f, 1f);
        sliderStyle.BlockPointer = 1;
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("volume_slider"),
            IdText = FixedString64.From("volume_slider"),
            Name = FixedString64.From("MasterVolume"),
            ParentIndex = 0,
            Kind = UiNodeKind.Slider,
            Style = sliderStyle,
            MinValue = 0f,
            MaxValue = 1f,
            DefaultFloat = 0.7f,
            Visible = 1,
        });

        // 4: Toggle checkbox
        UiStyle toggleStyle = UiStyle.DefaultButton(default);
        toggleStyle.Width = UiSize.Grow(1f);
        toggleStyle.Height = UiSize.Fixed(36f);
        toggleStyle.TextAlignH = TextAlignmentH.Left;
        toggleStyle.BackgroundColor = new ColorF(0.12f, 0.16f, 0.24f, 0.95f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("vsync_toggle"),
            IdText = FixedString64.From("vsync_toggle"),
            Name = FixedString64.From("VsyncToggle"),
            ParentIndex = 0,
            Kind = UiNodeKind.Toggle,
            Style = toggleStyle,
            Text = FixedString256.From("Enable Bloom & Post-FX"),
            DefaultBool = 1,
            Visible = 1,
        });

        // 5: Text input
        UiStyle inputStyle = UiStyle.DefaultButton(default);
        inputStyle.Width = UiSize.Grow(1f);
        inputStyle.Height = UiSize.Fixed(36f);
        inputStyle.TextAlignH = TextAlignmentH.Left;
        inputStyle.BackgroundColor = new ColorF(0.06f, 0.08f, 0.13f, 0.98f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("player_name"),
            IdText = FixedString64.From("player_name"),
            Name = FixedString64.From("PlayerNameInput"),
            ParentIndex = 0,
            Kind = UiNodeKind.TextInput,
            Style = inputStyle,
            Text = FixedString256.From("Pilot_01"),
            Visible = 1,
        });

        // 6: Action button row
        UiStyle rowStyle = UiStyle.DefaultContainer();
        rowStyle.Direction = UiLayoutDirection.Row;
        rowStyle.Width = UiSize.Grow(1f);
        rowStyle.Height = UiSize.Fit(42f);
        rowStyle.Padding = default;
        rowStyle.Gap = 10f;
        rowStyle.JustifyContent = UiJustify.SpaceBetween;
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("button_row"),
            IdText = FixedString64.From("button_row"),
            Name = FixedString64.From("ButtonRow"),
            ParentIndex = 0,
            Kind = UiNodeKind.Container,
            Style = rowStyle,
            Visible = 1,
        });

        // 7: Play button
        UiStyle playBtn = UiStyle.DefaultButton(default);
        playBtn.Width = UiSize.Grow(1f);
        playBtn.Height = UiSize.Fixed(42f);
        playBtn.BackgroundColor = new ColorF(0.16f, 0.48f, 0.72f, 1f);
        playBtn.HoverColor = new ColorF(0.22f, 0.62f, 0.88f, 1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("play_btn"),
            IdText = FixedString64.From("play_btn"),
            Name = FixedString64.From("PlayButton"),
            ParentIndex = 6,
            Kind = UiNodeKind.Button,
            Style = playBtn,
            Text = FixedString256.From("Launch Mission"),
            Visible = 1,
        });

        // 8: Quit button
        UiStyle quitBtn = UiStyle.DefaultButton(default);
        quitBtn.Width = UiSize.Fixed(120f);
        quitBtn.Height = UiSize.Fixed(42f);
        quitBtn.BackgroundColor = new ColorF(0.24f, 0.16f, 0.20f, 1f);
        quitBtn.HoverColor = new ColorF(0.36f, 0.20f, 0.25f, 1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("quit_btn"),
            IdText = FixedString64.From("quit_btn"),
            Name = FixedString64.From("QuitButton"),
            ParentIndex = 6,
            Kind = UiNodeKind.Button,
            Style = quitBtn,
            Text = FixedString256.From("Back"),
            Visible = 1,
        });

        FilePath = null;
        IsDirty = false;
        LoadRevision++;
        Undo.Reset(SerializeToUtf8(indented: false));
    }

    public UiLayoutAsset MaterializeIntoArena(ref LinearArena dstArena)
    {
        UiLayoutNodeData* nodes = Nodes.Count > 0 ? dstArena.Alloc<UiLayoutNodeData>(Nodes.Count, 64) : null;
        for (int i = 0; i < Nodes.Count; i++)
        {
            UiLayoutNodeData n = Nodes[i];
            if (n.IdText.Length > 0)
            {
                n.Id = n.IdText.ToStringId();
            }

            nodes[i] = n;
        }

        return new UiLayoutAsset
        {
            SchemaVersion = UiLayoutAsset.CurrentSchemaVersion,
            Name = FixedString64.From(Name),
            ReferenceWidth = float.IsFinite(ReferenceWidth) && ReferenceWidth > 1f ? ReferenceWidth : 1280f,
            ReferenceHeight = float.IsFinite(ReferenceHeight) && ReferenceHeight > 1f ? ReferenceHeight : 720f,
            ScaleMode = (byte)ScaleMode <= (byte)UiScaleMode.Shrink ? ScaleMode : UiLayoutAsset.DefaultScaleMode,
            ScaleMatch = float.IsFinite(ScaleMatch) ? DetMath.Clamp01(ScaleMatch) : UiLayoutAsset.DefaultScaleMatch,
            Nodes = nodes,
            NodeCount = Nodes.Count,
        };
    }

    public byte[] SerializeToUtf8(bool indented = true)
    {
        LinearArena arena = LinearArena.Create(EstimateArenaBytes(), StringId.Hash("UiDocSerialize").Value);
        try
        {
            UiLayoutAsset asset = MaterializeIntoArena(ref arena);
            return UiLayoutSystem.SerializeToUtf8(in asset, indented);
        }
        finally
        {
            arena.Dispose();
        }
    }

    internal static nuint EstimateLoadArenaBytes(ReadOnlySpan<byte> utf8)
    {
        const ulong MinBytes = 256UL * 1024UL;
        const ulong MaxBytes = 256UL * 1024UL * 1024UL;
        const ulong HeaderMargin = 65536UL;

        int braceCount = utf8.Count((byte)'{');
        ulong elemBytes = (ulong)sizeof(UiLayoutNodeData);
        ulong byBraceCount = braceCount > 0
            ? Math.Min(MaxBytes, (ulong)braceCount * elemBytes + HeaderMargin)
            : MinBytes;
        ulong byUtf8Size = Math.Min(MaxBytes, (ulong)Math.Max(0, utf8.Length) * 12UL + HeaderMargin);
        ulong needed = Math.Max(MinBytes, Math.Max(byBraceCount, byUtf8Size));
        return (nuint)Math.Min(MaxBytes, needed);
    }

    public bool TryLoadFromBytes(ReadOnlySpan<byte> utf8, out string error)
    {
        nuint arenaCap = EstimateLoadArenaBytes(utf8);
        LinearArena arena = LinearArena.Create(arenaCap, StringId.Hash("UiDocLoad").Value);
        try
        {
            if (!UiLayoutSystem.TryLoadFromBytes(utf8, ref arena, out UiLayoutAsset loaded, out error))
            {
                return false;
            }

            Name = loaded.Name.Length > 0 ? loaded.Name.ToString() : "ui_layout";
            ReferenceWidth = float.IsFinite(loaded.ReferenceWidth) && loaded.ReferenceWidth > 1f ? loaded.ReferenceWidth : 1280f;
            ReferenceHeight = float.IsFinite(loaded.ReferenceHeight) && loaded.ReferenceHeight > 1f ? loaded.ReferenceHeight : 720f;
            ScaleMode = (byte)loaded.ScaleMode <= (byte)UiScaleMode.Shrink ? loaded.ScaleMode : UiLayoutAsset.DefaultScaleMode;
            ScaleMatch = float.IsFinite(loaded.ScaleMatch) ? DetMath.Clamp01(loaded.ScaleMatch) : UiLayoutAsset.DefaultScaleMatch;
            Nodes.Clear();
            if (loaded.Nodes != null && loaded.NodeCount > 0)
            {
                for (int i = 0; i < loaded.NodeCount; i++)
                {
                    Nodes.Add(loaded.Nodes[i]);
                }
            }

            return true;
        }
        finally
        {
            arena.Dispose();
        }
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"UI layout file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (!TryLoadFromBytes(bytes, out error))
            {
                return false;
            }

            FilePath = Path.GetFullPath(path);
            IsDirty = false;
            LoadRevision++;
            Undo.Reset(SerializeToUtf8(indented: false));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for UI layout document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        LinearArena arena = LinearArena.Create(EstimateArenaBytes(), StringId.Hash("UiDocSave").Value);
        try
        {
            string fullPath = Path.GetFullPath(path);
            UiLayoutAsset asset = MaterializeIntoArena(ref arena);
            UiLayoutSystem.SaveToFile(fullPath, in asset, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            arena.Dispose();
        }
    }

    public void CommitUndo()
    {
        byte[] snap = SerializeToUtf8(indented: false);
        if (Undo.Push(snap))
        {
            IsDirty = true;
        }
    }

    public bool TryUndo()
    {
        if (!Undo.TryUndo(out byte[] snap))
        {
            return false;
        }

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool WouldCreateCycle(int nodeIndex, int newParentIndex)
    {
        if (newParentIndex < 0)
        {
            return false;
        }

        if (nodeIndex == newParentIndex)
        {
            return true;
        }

        int cur = newParentIndex;
        int guard = Nodes.Count + 1;
        while (cur >= 0 && cur < Nodes.Count && guard-- > 0)
        {
            if (cur == nodeIndex)
            {
                return true;
            }

            cur = Nodes[cur].ParentIndex;
        }

        return false;
    }

    public void RemoveNodeSubtree(int index)
    {
        if ((uint)index >= (uint)Nodes.Count)
        {
            return;
        }

        bool[] removeMask = new bool[Nodes.Count];
        removeMask[index] = true;
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < Nodes.Count; i++)
            {
                if (!removeMask[i])
                {
                    int p = Nodes[i].ParentIndex;
                    if (p >= 0 && p < Nodes.Count && removeMask[p])
                    {
                        removeMask[i] = true;
                        changed = true;
                    }
                }
            }
        }

        int[] remap = new int[Nodes.Count];
        int nextIdx = 0;
        for (int i = 0; i < Nodes.Count; i++)
        {
            remap[i] = removeMask[i] ? -1 : nextIdx++;
        }

        var kept = new List<UiLayoutNodeData>(nextIdx);
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (removeMask[i])
            {
                continue;
            }

            UiLayoutNodeData n = Nodes[i];
            if (n.ParentIndex >= 0 && n.ParentIndex < remap.Length)
            {
                n.ParentIndex = remap[n.ParentIndex];
            }

            kept.Add(n);
        }

        Nodes.Clear();
        Nodes.AddRange(kept);
    }

    public int MoveNodeSibling(int index, int delta)
    {
        if ((uint)index >= (uint)Nodes.Count || delta == 0)
        {
            return index;
        }

        int parent = Nodes[index].ParentIndex;
        var siblings = new List<int>();
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].ParentIndex == parent)
            {
                siblings.Add(i);
            }
        }

        int pos = siblings.IndexOf(index);
        int targetPos = pos + delta;
        if (pos < 0 || targetPos < 0 || targetPos >= siblings.Count)
        {
            return index;
        }

        int idxA = siblings[pos];
        int idxB = siblings[targetPos];

        // Swap indices idxA and idxB in Nodes and fix all ParentIndex pointers referencing them
        UiLayoutNodeData tmp = Nodes[idxA];
        Nodes[idxA] = Nodes[idxB];
        Nodes[idxB] = tmp;

        for (int i = 0; i < Nodes.Count; i++)
        {
            UiLayoutNodeData n = Nodes[i];
            if (n.ParentIndex == idxA)
            {
                n.ParentIndex = idxB;
                Nodes[i] = n;
            }
            else if (n.ParentIndex == idxB)
            {
                n.ParentIndex = idxA;
                Nodes[i] = n;
            }
        }

        return idxB;
    }

    private nuint EstimateArenaBytes()
    {
        ulong total = 16384UL + (ulong)Nodes.Count * (ulong)sizeof(UiLayoutNodeData) * 2UL;
        return (nuint)Math.Max(65536UL, total);
    }
}

/// <summary>
/// Small ImGui inspector binding helpers for Bring Engine unmanaged math &amp; fixed-string types.
/// </summary>
public static class ImGuiFieldHelpers
{
    public static bool DragVec3(string label, ref Vec3 v, float speed = 0.05f, float min = 0f, float max = 0f)
    {
        Vector3 n = new Vector3(v.X, v.Y, v.Z);
        bool hasRange = float.IsFinite(min) && float.IsFinite(max) && min < max;
        float safeMin = hasRange ? min : 0f;
        float safeMax = hasRange ? max : 0f;
        ImGuiSliderFlags flags = hasRange ? ImGuiSliderFlags.ClampOnInput : ImGuiSliderFlags.None;
        if (ImGui.DragFloat3(label, ref n, speed, safeMin, safeMax, "%.3f", flags))
        {
            if (!float.IsFinite(n.X) || !float.IsFinite(n.Y) || !float.IsFinite(n.Z))
            {
                return false;
            }

            v = new Vec3(n.X, n.Y, n.Z);
            return true;
        }

        return false;
    }

    public static bool DragVec2(string label, ref Vec2 v, float speed = 0.05f, float min = 0f, float max = 0f)
    {
        Vector2 n = new Vector2(v.X, v.Y);
        bool hasRange = float.IsFinite(min) && float.IsFinite(max) && min < max;
        float safeMin = hasRange ? min : 0f;
        float safeMax = hasRange ? max : 0f;
        ImGuiSliderFlags flags = hasRange ? ImGuiSliderFlags.ClampOnInput : ImGuiSliderFlags.None;
        if (ImGui.DragFloat2(label, ref n, speed, safeMin, safeMax, "%.3f", flags))
        {
            if (!float.IsFinite(n.X) || !float.IsFinite(n.Y))
            {
                return false;
            }

            v = new Vec2(n.X, n.Y);
            return true;
        }

        return false;
    }

    public static bool DragVec4(string label, ref Vec4 v, float speed = 0.01f, float min = 0f, float max = 0f)
    {
        Vector4 n = new Vector4(v.X, v.Y, v.Z, v.W);
        bool hasRange = float.IsFinite(min) && float.IsFinite(max) && min < max;
        float safeMin = hasRange ? min : 0f;
        float safeMax = hasRange ? max : 0f;
        ImGuiSliderFlags flags = hasRange ? ImGuiSliderFlags.ClampOnInput : ImGuiSliderFlags.None;
        if (ImGui.DragFloat4(label, ref n, speed, safeMin, safeMax, "%.3f", flags))
        {
            if (!float.IsFinite(n.X) || !float.IsFinite(n.Y) || !float.IsFinite(n.Z) || !float.IsFinite(n.W))
            {
                return false;
            }

            v = new Vec4(n.X, n.Y, n.Z, n.W);
            return true;
        }

        return false;
    }

    public static bool EditColor4(string label, ref ColorF c)
    {
        Vector4 n = new Vector4(c.R, c.G, c.B, c.A);
        if (ImGui.ColorEdit4(label, ref n))
        {
            c = new ColorF(n.X, n.Y, n.Z, n.W);
            return true;
        }

        return false;
    }

    public static bool EditColor3(string label, ref ColorF c)
    {
        Vector3 n = new Vector3(c.R, c.G, c.B);
        if (ImGui.ColorEdit3(label, ref n))
        {
            c = new ColorF(n.X, n.Y, n.Z, c.A);
            return true;
        }

        return false;
    }

    public static bool InputFixed64(string label, ref FixedString64 text)
    {
        string s = text.Length > 0 ? text.ToString() : string.Empty;
        if (ImGui.InputText(label, ref s, 60))
        {
            text = FixedString64.From(s);
            return true;
        }

        return false;
    }

    public static bool InputFixed256(string label, ref FixedString256 text)
    {
        string s = text.Length > 0 ? text.ToString() : string.Empty;
        if (ImGui.InputText(label, ref s, 250))
        {
            text = FixedString256.From(s);
            return true;
        }

        return false;
    }

    public static bool CheckboxByte(string label, ref byte flag)
    {
        bool b = flag != 0;
        if (ImGui.Checkbox(label, ref b))
        {
            flag = (byte)(b ? 1 : 0);
            return true;
        }

        return false;
    }

    public static void TextDisabledUnformatted(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    public static string SanitizeImGuiLabel(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (!text.Contains("##", StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + 4);
        bool prevHash = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '#')
            {
                if (prevHash)
                {
                    sb.Append(' ');
                }

                sb.Append('#');
                prevHash = true;
            }
            else
            {
                sb.Append(ch);
                prevHash = false;
            }
        }

        return sb.ToString();
    }

    public static string AppendId(string? label, string suffixId)
    {
        string clean = SanitizeImGuiLabel(label);
        if (string.IsNullOrEmpty(suffixId))
        {
            return clean;
        }

        string suffix = suffixId.StartsWith("##", StringComparison.Ordinal)
            ? suffixId
            : $"##{suffixId}";
        return clean.EndsWith('#') ? $"{clean} {suffix}" : $"{clean}{suffix}";
    }

    public static unsafe bool EditLayerMask(string label, ref uint mask, out bool committed)
    {
        uint val = mask;
        bool changed = ImGui.InputScalar(
            label,
            ImGuiDataType.U32,
            &val,
            null,
            null,
            "%08X",
            ImGuiInputTextFlags.CharsHexadecimal | ImGuiInputTextFlags.CharsUppercase);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        if (changed)
        {
            mask = val == 0u ? 1u : val;
            return true;
        }

        return false;
    }

    public static uint PackRgba(byte r, byte g, byte b, byte a = 255)
    {
        return (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);
    }
}
