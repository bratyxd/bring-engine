using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

public enum AssetCategory : byte
{
    All = 0,
    Levels = 1,
    Vfx = 2,
    Look = 3,
    Ui = 4,
    Models3D = 5,
    Art2D = 6,
    Tilemaps = 7,
    Packs = 8,
}

public readonly struct ProjectAssetItem
{
    public readonly string FullPath;
    public readonly string RelativePath;
    public readonly string FileName;
    public readonly AssetCategory Category;
    public readonly long SizeBytes;

    public ProjectAssetItem(string fullPath, string relativePath, string fileName, AssetCategory category, long sizeBytes)
    {
        FullPath = fullPath;
        RelativePath = relativePath;
        FileName = fileName;
        Category = category;
        SizeBytes = sizeBytes;
    }
}

public enum AssetBrowserActionKind : byte
{
    None = 0,
    OpenDocument = 1,
    InsertIntoLevel = 2,
    ImportTilemap = 3,
    AssignToVfx = 4,
    OpenDocumentAdditive = 5,
}

public readonly struct AssetBrowserAction
{
    public readonly AssetBrowserActionKind Kind;
    public readonly ProjectAssetItem Item;

    public AssetBrowserAction(AssetBrowserActionKind kind, ProjectAssetItem item)
    {
        Kind = kind;
        Item = item;
    }
}

/// <summary>
/// Project directory scanner &amp; categorized Asset Browser panel for Bring Editor.
/// </summary>
public sealed class AssetBrowserPanel
{
    private static readonly string[] s_ignoredDirs = { "bin", "obj", ".git", ".vs", "dist", "node_modules" };

    private static readonly string[] s_categoryLabels =
    {
        "All",
        "Levels",
        "VFX",
        "Look",
        "UI",
        "3D",
        "2D",
        "Tilemaps",
        "Packs",
    };

    private readonly List<ProjectAssetItem> _items = new(128);
    private string _projectRoot = string.Empty;
    private string _searchFilter = string.Empty;
    private AssetCategory _selectedCategory = AssetCategory.All;
    private int _selectedIndex = -1;

    public string ProjectRoot => _projectRoot;

    public IReadOnlyList<ProjectAssetItem> Items => _items;

    public void SetProjectRoot(string rootDir)
    {
        _projectRoot = string.IsNullOrWhiteSpace(rootDir) ? Directory.GetCurrentDirectory() : Path.GetFullPath(rootDir);
        Refresh();
    }

    public void Refresh()
    {
        string? prevSelectedPath = (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            ? _items[_selectedIndex].FullPath
            : null;

        _items.Clear();
        _selectedIndex = -1;
        if (string.IsNullOrWhiteSpace(_projectRoot) || !Directory.Exists(_projectRoot))
        {
            return;
        }

        ScanDirectory(_projectRoot, depth: 0);
        _items.Sort(static (a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(prevSelectedPath))
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].FullPath, prevSelectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedIndex = i;
                    break;
                }
            }
        }
    }

    public AssetBrowserAction DrawPanel()
    {
        AssetBrowserAction pending = default;
        if (!ImGui.Begin("Asset Browser"))
        {
            ImGui.End();
            return pending;
        }

        if (ImGui.SmallButton("Refresh"))
        {
            Refresh();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(220f);
        ImGui.InputText("##AssetSearch", ref _searchFilter, 128);
        ImGui.SameLine();
        ImGuiFieldHelpers.TextDisabledUnformatted($"{_items.Count} assets in {_projectRoot}");

        // Category tabs
        for (int i = 0; i < s_categoryLabels.Length; i++)
        {
            if (i > 0)
            {
                ImGui.SameLine();
            }

            bool active = (int)_selectedCategory == i;
            if (active)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.18f, 0.48f, 0.70f, 1f));
            }

            if (ImGui.SmallButton(s_categoryLabels[i]))
            {
                _selectedCategory = (AssetCategory)i;
            }

            if (active)
            {
                ImGui.PopStyleColor();
            }
        }

        ImGui.Separator();

        if (ImGui.BeginTable("AssetBrowserTable", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable))
        {
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 78f);
            ImGui.TableSetupColumn("Asset Path", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, 76f);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 170f);
            ImGui.TableHeadersRow();

            for (int i = 0; i < _items.Count; i++)
            {
                ProjectAssetItem item = _items[i];
                if (_selectedCategory != AssetCategory.All && item.Category != _selectedCategory)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(_searchFilter) &&
                    !item.RelativePath.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ImGui.TableNextRow();
                ImGui.PushID(i);

                ImGui.TableSetColumnIndex(0);
                ImGui.TextColored(CategoryColor(item.Category), CategoryBadge(item.Category));

                ImGui.TableSetColumnIndex(1);
                bool selected = _selectedIndex == i;
                if (ImGui.Selectable(item.RelativePath, selected, ImGuiSelectableFlags.AllowDoubleClick))
                {
                    _selectedIndex = i;
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    {
                        pending = DefaultActionFor(item);
                    }
                }

                ImGui.TableSetColumnIndex(2);
                ImGuiFieldHelpers.TextDisabledUnformatted(FormatBytes(item.SizeBytes));

                ImGui.TableSetColumnIndex(3);
                if (item.Category is AssetCategory.Levels or AssetCategory.Vfx or AssetCategory.Look or AssetCategory.Ui)
                {
                    if (ImGui.SmallButton("Open"))
                    {
                        pending = new AssetBrowserAction(AssetBrowserActionKind.OpenDocument, item);
                    }

                    if (item.Category == AssetCategory.Levels)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("+Additive"))
                        {
                            pending = new AssetBrowserAction(AssetBrowserActionKind.OpenDocumentAdditive, item);
                        }
                    }
                    else if (item.Category == AssetCategory.Vfx)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("+Level"))
                        {
                            pending = new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item);
                        }
                    }
                }
                else if (item.Category == AssetCategory.Tilemaps)
                {
                    if (ImGui.SmallButton("Import to Level"))
                    {
                        pending = new AssetBrowserAction(AssetBrowserActionKind.ImportTilemap, item);
                    }
                }
                else if (item.Category is AssetCategory.Models3D or AssetCategory.Art2D)
                {
                    if (ImGui.SmallButton("+Level"))
                    {
                        pending = new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item);
                    }

                    if (item.Category == AssetCategory.Art2D && !item.FileName.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase))
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("VFX Tex"))
                        {
                            pending = new AssetBrowserAction(AssetBrowserActionKind.AssignToVfx, item);
                        }
                    }
                }
                else
                {
                    ImGuiFieldHelpers.TextDisabledUnformatted("-");
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        ImGui.End();
        return pending;
    }

    private static AssetBrowserAction DefaultActionFor(ProjectAssetItem item) => item.Category switch
    {
        AssetCategory.Levels or AssetCategory.Vfx or AssetCategory.Look or AssetCategory.Ui =>
            new AssetBrowserAction(AssetBrowserActionKind.OpenDocument, item),
        AssetCategory.Tilemaps =>
            new AssetBrowserAction(AssetBrowserActionKind.ImportTilemap, item),
        AssetCategory.Models3D or AssetCategory.Art2D =>
            new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item),
        _ => default,
    };

    private void ScanDirectory(string dir, int depth)
    {
        if (depth > 8 || _items.Count >= 4096)
        {
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                if (TryClassify(file, out AssetCategory cat))
                {
                    long len = 0;
                    try
                    {
                        len = new FileInfo(file).Length;
                    }
                    catch
                    {
                    }

                    string rel = Path.GetRelativePath(_projectRoot, file).Replace('\\', '/');
                    _items.Add(new ProjectAssetItem(file, rel, Path.GetFileName(file), cat, len));
                    if (_items.Count >= 4096)
                    {
                        return;
                    }
                }
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (IsIgnoredDirectory(name))
                {
                    continue;
                }

                ScanDirectory(sub, depth + 1);
            }
        }
        catch
        {
        }
    }

    private static bool IsIgnoredDirectory(string dirName)
    {
        for (int i = 0; i < s_ignoredDirs.Length; i++)
        {
            if (string.Equals(dirName, s_ignoredDirs[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryClassify(string path, out AssetCategory category)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith(".blevel.json", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Levels;
            return true;
        }

        if (name.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Vfx;
            return true;
        }

        if (name.EndsWith(".look.json", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Look;
            return true;
        }

        if (name.EndsWith(".ui.json", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Ui;
            return true;
        }

        if (name.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Art2D;
            return true;
        }

        string ext = Path.GetExtension(name);
        if (ext.Equals(".glb", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Models3D;
            return true;
        }

        if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Art2D;
            return true;
        }

        if (ext.Equals(".ldtk", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ldtkl", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".tmj", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Tilemaps;
            return true;
        }

        if (ext.Equals(".bpack", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Packs;
            return true;
        }

        category = AssetCategory.All;
        return false;
    }

    private static string CategoryBadge(AssetCategory cat) => cat switch
    {
        AssetCategory.Levels => "[LEVEL]",
        AssetCategory.Vfx => "[VFX]",
        AssetCategory.Look => "[LOOK]",
        AssetCategory.Ui => "[UI]",
        AssetCategory.Models3D => "[3D]",
        AssetCategory.Art2D => "[2D]",
        AssetCategory.Tilemaps => "[TILE]",
        AssetCategory.Packs => "[PACK]",
        _ => "[FILE]",
    };

    private static Vector4 CategoryColor(AssetCategory cat) => cat switch
    {
        AssetCategory.Levels => new Vector4(0.35f, 0.85f, 0.55f, 1f),
        AssetCategory.Vfx => new Vector4(1.00f, 0.68f, 0.28f, 1f),
        AssetCategory.Look => new Vector4(0.95f, 0.84f, 0.36f, 1f),
        AssetCategory.Ui => new Vector4(0.35f, 0.78f, 1.00f, 1f),
        AssetCategory.Models3D => new Vector4(0.74f, 0.58f, 1.00f, 1f),
        AssetCategory.Art2D => new Vector4(1.00f, 0.48f, 0.72f, 1f),
        AssetCategory.Tilemaps => new Vector4(0.45f, 0.92f, 0.85f, 1f),
        AssetCategory.Packs => new Vector4(0.68f, 0.72f, 0.80f, 1f),
        _ => new Vector4(0.85f, 0.88f, 0.92f, 1f),
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024L)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024L * 1024L)
        {
            return $"{bytes / 1024.0:F1} KB";
        }

        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
