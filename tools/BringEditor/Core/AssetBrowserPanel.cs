using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using BringEditor.ImGuiBackend;
using BringEditor.UI;
using BringEngine.Core.Math;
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
    Fonts = 8,
    Shaders = 9,
}

public readonly struct ProjectAssetItem
{
    public readonly string FullPath;
    public readonly string RelativePath;
    public readonly string RelativeDir;
    public readonly string FileName;
    public readonly AssetCategory Category;
    public readonly long SizeBytes;
    public readonly string CanonicalKey;
    public readonly bool IsStandaloneTexture;
    public readonly bool HasPackSlice;
    public readonly bool HasPackPivot;
    public readonly Vec2 PackPivot;
    public readonly bool IsGltfExternalTexture;
    public readonly bool IsPackIndexed;

    public bool IsRig2D => Category == AssetCategory.Art2D &&
                           FileName.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase);

    public bool IsImage2D => Category == AssetCategory.Art2D && !IsRig2D;

    public ProjectAssetItem(
        string fullPath,
        string relativePath,
        string fileName,
        AssetCategory category,
        long sizeBytes,
        string? canonicalKey = null,
        bool isStandaloneTexture = false,
        bool hasPackSlice = false,
        bool hasPackPivot = false,
        Vec2 packPivot = default,
        bool isGltfExternalTexture = false,
        bool isPackIndexed = false)
    {
        FullPath = fullPath;
        RelativePath = relativePath;
        int slash = relativePath.LastIndexOf('/');
        RelativeDir = slash > 0 ? relativePath.Substring(0, slash) : string.Empty;
        FileName = fileName;
        Category = category;
        SizeBytes = sizeBytes;
        CanonicalKey = !string.IsNullOrWhiteSpace(canonicalKey) ? canonicalKey : relativePath;
        IsStandaloneTexture = isStandaloneTexture;
        HasPackSlice = hasPackSlice;
        HasPackPivot = hasPackPivot;
        PackPivot = hasPackPivot ? packPivot : new Vec2(0.5f, 0.5f);
        IsGltfExternalTexture = isGltfExternalTexture;
        IsPackIndexed = isPackIndexed;
    }
}

public sealed class AssetFolderNode
{
    public readonly string Name;
    public readonly string RelativePath;
    public readonly List<AssetFolderNode> Children = new();
    public int DirectAssetCount;
    public int RecursiveAssetCount;

    public AssetFolderNode(string name, string relativePath)
    {
        Name = name;
        RelativePath = relativePath;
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
    EditSpriteSlice = 6,
    AssignLookToLevel = 7,
    AssignToUi = 8,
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
/// Two-pane studio Asset Browser scoped strictly to canonical <c>assets/</c> and <c>raw_assets/</c>
/// content roots (Unreal Content-directory model), with collapsible folder tree, clickable breadcrumbs,
/// category filters, lazy GPU 2D image thumbnails, and Grid/List views. Top-level compiled <c>bundles/</c>
/// (<c>.bpack</c>) outputs are not mounted, and any stray <c>.bpack</c> files are ignored by <see cref="TryClassify"/>.
/// </summary>
public sealed class AssetBrowserPanel
{
    private static readonly StringComparison s_pathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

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
        "Tiles",
        "Fonts",
        "Shaders",
    };

    private readonly List<ProjectAssetItem> _items = new(128);
    private readonly List<ProjectAssetItem> _modelAssets = new(32);
    private readonly List<ProjectAssetItem> _spriteRegionAssets = new(64);
    private readonly List<ProjectAssetItem> _standaloneTextureAssets = new(16);
    private readonly List<ProjectAssetItem> _allSpriteAssets = new(64);
    private readonly List<ProjectAssetItem> _rig2DAssets = new(16);
    private readonly List<ProjectAssetItem> _vfxAssets = new(16);
    private readonly List<ProjectAssetItem> _lookAssets = new(16);
    private readonly List<ProjectAssetItem> _tilemapAssets = new(16);
    private readonly List<ProjectAssetItem> _fontAssets = new(16);
    private readonly List<ProjectAssetItem> _shaderAssets = new(16);

    private AssetPickerOption[] _modelPickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _spriteRegionPickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _standaloneTexturePickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _allSpritePickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _rig2DPickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _vfxPickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _lookPickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _tilemapPickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _fontPickerOptions = Array.Empty<AssetPickerOption>();
    private AssetPickerOption[] _shaderPickerOptions = Array.Empty<AssetPickerOption>();

    private AssetFolderNode _rootFolder = new("Project", string.Empty);
    private string _projectRoot = string.Empty;
    private string _selectedFolderRel = string.Empty;
    private string _searchFilter = string.Empty;
    private AssetCategory _selectedCategory = AssetCategory.All;
    private int _selectedIndex = -1;
    private int _revision;
    private bool _gridView = true;
    private bool _includeSubfolders = true;
    private bool _hasAssetsDir;
    private bool _hasRawAssetsDir;
    private bool _manualRefreshTriggered;

    public string ProjectRoot => _projectRoot;

    public IReadOnlyList<ProjectAssetItem> Items => _items;

    public IReadOnlyList<ProjectAssetItem> ModelAssets => _modelAssets;

    public IReadOnlyList<ProjectAssetItem> SpriteRegionAssets => _spriteRegionAssets;

    public IReadOnlyList<ProjectAssetItem> StandaloneTextureAssets => _standaloneTextureAssets;

    public IReadOnlyList<ProjectAssetItem> AllSpriteAssets => _allSpriteAssets;

    public IReadOnlyList<ProjectAssetItem> Rig2DAssets => _rig2DAssets;

    public IReadOnlyList<ProjectAssetItem> VfxAssets => _vfxAssets;

    public IReadOnlyList<ProjectAssetItem> LookAssets => _lookAssets;

    public IReadOnlyList<ProjectAssetItem> TilemapAssets => _tilemapAssets;

    public IReadOnlyList<ProjectAssetItem> FontAssets => _fontAssets;

    public IReadOnlyList<ProjectAssetItem> ShaderAssets => _shaderAssets;

    public IReadOnlyList<AssetPickerOption> ModelPickerOptions => _modelPickerOptions;

    public IReadOnlyList<AssetPickerOption> SpriteRegionPickerOptions => _spriteRegionPickerOptions;

    public IReadOnlyList<AssetPickerOption> StandaloneTexturePickerOptions => _standaloneTexturePickerOptions;

    public IReadOnlyList<AssetPickerOption> AllSpritePickerOptions => _allSpritePickerOptions;

    public IReadOnlyList<AssetPickerOption> Rig2DPickerOptions => _rig2DPickerOptions;

    public IReadOnlyList<AssetPickerOption> VfxPickerOptions => _vfxPickerOptions;

    public IReadOnlyList<AssetPickerOption> LookPickerOptions => _lookPickerOptions;

    public IReadOnlyList<AssetPickerOption> TilemapPickerOptions => _tilemapPickerOptions;

    public IReadOnlyList<AssetPickerOption> FontPickerOptions => _fontPickerOptions;

    public IReadOnlyList<AssetPickerOption> ShaderPickerOptions => _shaderPickerOptions;

    public int Revision => _revision;

    public AssetFolderNode RootFolder => _rootFolder;

    public string SelectedFolderRelative => _selectedFolderRel;

    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set => _includeSubfolders = value;
    }

    internal bool GridView
    {
        get => _gridView;
        set => _gridView = value;
    }

    public bool ConsumeManualRefreshSignal()
    {
        bool triggered = _manualRefreshTriggered;
        _manualRefreshTriggered = false;
        return triggered;
    }

    public void SelectFolder(string relativeFolder)
    {
        _selectedFolderRel = NormalizeFolderRel(relativeFolder);
    }

    public void SetProjectRoot(string rootDir)
    {
        _projectRoot = string.IsNullOrWhiteSpace(rootDir) ? Directory.GetCurrentDirectory() : Path.GetFullPath(rootDir);
        _selectedFolderRel = string.Empty;
        Refresh();
    }

    public void Refresh()
    {
        string? prevSelectedPath = (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            ? _items[_selectedIndex].FullPath
            : null;

        _items.Clear();
        ClearTypedAssetCaches();
        _revision++;
        _selectedIndex = -1;
        _hasAssetsDir = false;
        _hasRawAssetsDir = false;
        string rootLabel = string.IsNullOrWhiteSpace(_projectRoot)
            ? "Project"
            : (Path.GetFileName(_projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } n ? n : "Project");
        _rootFolder = new AssetFolderNode(rootLabel, string.Empty);

        if (string.IsNullOrWhiteSpace(_projectRoot) || !Directory.Exists(_projectRoot))
        {
            _selectedFolderRel = string.Empty;
            return;
        }

        // Canonical 3-folder layout: mount strictly assets/ (authored docs) + raw_assets/ (source media).
        // Top-level bundles/ (compiled .bpack outputs) is intentionally not mounted; stray .bpack files
        // under assets/ or raw_assets/ are defensively ignored by TryClassify (without hiding user folders).
        string assetsDir = Path.Combine(_projectRoot, EditorPackController.AssetsFolderName);
        string rawAssetsDir = Path.Combine(_projectRoot, EditorPackController.RawAssetsFolderName);
        _hasAssetsDir = Directory.Exists(assetsDir);
        _hasRawAssetsDir = Directory.Exists(rawAssetsDir);

        if (_hasAssetsDir)
        {
            ScanDirectory(assetsDir, depth: 1, packIndex: null);
        }

        if (_hasRawAssetsDir)
        {
            ProjectAssetIndex packIndex = PreviewStageAssets.BuildProjectAssetIndex(_projectRoot);
            ScanDirectory(rawAssetsDir, depth: 1, packIndex: packIndex);
        }

        _items.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : s_pathComparer.Compare(a.RelativePath, b.RelativePath);
        });

        RebuildTypedAssetCaches();

        RebuildFolderTree();

        if (!string.IsNullOrEmpty(_selectedFolderRel) && FindFolderNode(_rootFolder, _selectedFolderRel) == null)
        {
            _selectedFolderRel = string.Empty;
        }

        if (!string.IsNullOrEmpty(prevSelectedPath))
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].FullPath, prevSelectedPath, s_pathComparison))
                {
                    _selectedIndex = i;
                    break;
                }
            }
        }
    }

    public bool ContainsLookPath(string? fullOrRelativePath)
    {
        return ContainsPathInList(_lookAssets, fullOrRelativePath);
    }

    public bool ContainsVfxPath(string? fullOrRelativePath)
    {
        return ContainsPathInList(_vfxAssets, fullOrRelativePath);
    }

    public bool ContainsTilemapPath(string? fullOrRelativePath)
    {
        return ContainsPathInList(_tilemapAssets, fullOrRelativePath);
    }

    public bool ContainsAssetPath(string? fullOrRelativePath)
    {
        return ContainsPathInList(_items, fullOrRelativePath);
    }

    private void ClearTypedAssetCaches()
    {
        _modelAssets.Clear();
        _spriteRegionAssets.Clear();
        _standaloneTextureAssets.Clear();
        _allSpriteAssets.Clear();
        _rig2DAssets.Clear();
        _vfxAssets.Clear();
        _lookAssets.Clear();
        _tilemapAssets.Clear();
        _fontAssets.Clear();
        _shaderAssets.Clear();

        _modelPickerOptions = Array.Empty<AssetPickerOption>();
        _spriteRegionPickerOptions = Array.Empty<AssetPickerOption>();
        _standaloneTexturePickerOptions = Array.Empty<AssetPickerOption>();
        _allSpritePickerOptions = Array.Empty<AssetPickerOption>();
        _rig2DPickerOptions = Array.Empty<AssetPickerOption>();
        _vfxPickerOptions = Array.Empty<AssetPickerOption>();
        _lookPickerOptions = Array.Empty<AssetPickerOption>();
        _tilemapPickerOptions = Array.Empty<AssetPickerOption>();
        _fontPickerOptions = Array.Empty<AssetPickerOption>();
        _shaderPickerOptions = Array.Empty<AssetPickerOption>();
    }

    private void RebuildTypedAssetCaches()
    {
        var seenModelKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenSpriteKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenRigKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenFontKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenShaderKeys = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem item = _items[i];
            switch (item.Category)
            {
                case AssetCategory.Models3D:
                    if (item.IsPackIndexed && seenModelKeys.Add(item.CanonicalKey))
                    {
                        _modelAssets.Add(item);
                    }

                    break;

                case AssetCategory.Art2D:
                    if (item.IsRig2D)
                    {
                        if (item.IsPackIndexed && seenRigKeys.Add(item.CanonicalKey))
                        {
                            _rig2DAssets.Add(item);
                        }
                    }
                    else if (item.IsPackIndexed && !item.IsGltfExternalTexture && seenSpriteKeys.Add(item.CanonicalKey))
                    {
                        if (item.IsStandaloneTexture)
                        {
                            _standaloneTextureAssets.Add(item);
                        }
                        else
                        {
                            _spriteRegionAssets.Add(item);
                        }

                        _allSpriteAssets.Add(item);
                    }

                    break;

                case AssetCategory.Vfx:
                    if (item.RelativePath.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        _vfxAssets.Add(item);
                    }

                    break;

                case AssetCategory.Look:
                    if (item.RelativePath.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        _lookAssets.Add(item);
                    }

                    break;

                case AssetCategory.Tilemaps:
                    if (item.RelativePath.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        _tilemapAssets.Add(item);
                    }

                    break;

                case AssetCategory.Fonts:
                    if (item.IsPackIndexed && seenFontKeys.Add(item.CanonicalKey))
                    {
                        _fontAssets.Add(item);
                    }

                    break;

                case AssetCategory.Shaders:
                    if (seenShaderKeys.Add(item.CanonicalKey))
                    {
                        _shaderAssets.Add(item);
                    }

                    break;
            }
        }

        SortByCanonicalKey(_modelAssets);
        SortByCanonicalKey(_spriteRegionAssets);
        SortByCanonicalKey(_standaloneTextureAssets);
        SortByCanonicalKey(_allSpriteAssets);
        SortByCanonicalKey(_rig2DAssets);
        SortByCanonicalKey(_fontAssets);
        SortByCanonicalKey(_shaderAssets);

        _modelPickerOptions = BuildCanonicalPickerOptions(_modelAssets, EditorIcons.Cuboid, badgeKind: 0);
        _spriteRegionPickerOptions = BuildCanonicalPickerOptions(_spriteRegionAssets, EditorIcons.Image, badgeKind: 1);
        _standaloneTexturePickerOptions = BuildCanonicalPickerOptions(_standaloneTextureAssets, EditorIcons.Image, badgeKind: 2);
        _allSpritePickerOptions = BuildCanonicalPickerOptions(_allSpriteAssets, EditorIcons.Image, badgeKind: 3);
        _rig2DPickerOptions = BuildCanonicalPickerOptions(_rig2DAssets, EditorIcons.Bone, badgeKind: 0);
        _vfxPickerOptions = BuildPathPickerOptions(_vfxAssets, EditorIcons.Sparkles);
        _lookPickerOptions = BuildPathPickerOptions(_lookAssets, EditorIcons.Sun);
        _tilemapPickerOptions = BuildPathPickerOptions(_tilemapAssets, EditorIcons.Map);
        _fontPickerOptions = BuildCanonicalPickerOptions(_fontAssets, EditorIcons.Type, badgeKind: 0);
        _shaderPickerOptions = BuildCanonicalPickerOptions(_shaderAssets, EditorIcons.FileCode, badgeKind: 0);
    }

    private static void SortByCanonicalKey(List<ProjectAssetItem> list)
    {
        list.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a.CanonicalKey, b.CanonicalKey, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = string.Compare(a.CanonicalKey, b.CanonicalKey, StringComparison.Ordinal);
            if (cmp != 0)
            {
                return cmp;
            }

            return s_pathComparer.Compare(a.RelativePath, b.RelativePath);
        });
    }

    private static AssetPickerOption[] BuildCanonicalPickerOptions(List<ProjectAssetItem> items, string icon, int badgeKind)
    {
        if (items.Count == 0)
        {
            return Array.Empty<AssetPickerOption>();
        }

        var result = new AssetPickerOption[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            ProjectAssetItem item = items[i];
            string? badge = badgeKind switch
            {
                1 => item.HasPackSlice ? "9-Slice" : null,
                2 => "Standalone",
                3 => item.IsStandaloneTexture ? "Standalone" : (item.HasPackSlice ? "9-Slice" : "Atlas"),
                _ => null,
            };

            string tooltip = badgeKind switch
            {
                1 => item.HasPackSlice
                    ? $"{item.RelativePath}\nKey: {item.CanonicalKey} (Atlased · 9-Slice)"
                    : $"{item.RelativePath}\nKey: {item.CanonicalKey} (Atlased)",
                2 => $"{item.RelativePath}\nKey: {item.CanonicalKey} (Standalone · atlas: false)",
                3 => item.IsStandaloneTexture
                    ? $"{item.RelativePath}\nKey: {item.CanonicalKey} (Standalone · atlas: false)"
                    : (item.HasPackSlice
                        ? $"{item.RelativePath}\nKey: {item.CanonicalKey} (Atlased · 9-Slice)"
                        : $"{item.RelativePath}\nKey: {item.CanonicalKey} (Atlased)"),
                _ => $"{item.RelativePath}\nKey: {item.CanonicalKey}",
            };

            result[i] = new AssetPickerOption(
                value: item.CanonicalKey,
                displayLabel: item.CanonicalKey,
                icon: icon,
                badge: badge,
                tooltip: tooltip);
        }

        return result;
    }

    private static AssetPickerOption[] BuildPathPickerOptions(List<ProjectAssetItem> items, string icon)
    {
        if (items.Count == 0)
        {
            return Array.Empty<AssetPickerOption>();
        }

        var result = new AssetPickerOption[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            ProjectAssetItem item = items[i];
            result[i] = new AssetPickerOption(
                value: item.RelativePath,
                displayLabel: item.RelativePath,
                icon: icon,
                badge: null,
                tooltip: item.RelativePath);
        }

        return result;
    }

    private bool ContainsPathInList(List<ProjectAssetItem> list, string? fullOrRelativePath)
    {
        if (string.IsNullOrWhiteSpace(fullOrRelativePath) || list.Count == 0)
        {
            return false;
        }

        string trimmed = fullOrRelativePath.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            return false;
        }

        string normalizedRel = trimmed.Replace('\\', '/');
        while (normalizedRel.StartsWith("./", StringComparison.Ordinal))
        {
            normalizedRel = normalizedRel.Substring(2);
        }

        string? normalizedFull = null;
        try
        {
            string osPath = !OperatingSystem.IsWindows() && trimmed.IndexOf('\\') >= 0
                ? trimmed.Replace('\\', '/')
                : trimmed;

            if (Path.IsPathRooted(osPath))
            {
                if (Path.IsPathFullyQualified(osPath))
                {
                    normalizedFull = Path.GetFullPath(osPath);
                }
            }
            else if (!string.IsNullOrWhiteSpace(_projectRoot))
            {
                normalizedFull = Path.GetFullPath(Path.Combine(_projectRoot, osPath));
            }
        }
        catch
        {
            normalizedFull = null;
        }

        for (int i = 0; i < list.Count; i++)
        {
            ProjectAssetItem item = list[i];
            if (string.Equals(item.RelativePath, normalizedRel, s_pathComparison))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(normalizedFull) &&
                string.Equals(item.FullPath, normalizedFull, s_pathComparison))
            {
                return true;
            }
        }

        return false;
    }

    public int CountMatchingItems()
    {
        int count = 0;
        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem item = _items[i];
            if (MatchesFilter(in item))
            {
                count++;
            }
        }

        return count;
    }

    public AssetBrowserAction DrawPanel(EditorThumbnailCache? thumbnails = null, ImGuiSdl3GpuRenderer? renderer = null)
    {
        AssetBrowserAction pending = default;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 6f));
        bool open = ImGui.Begin(EditorPanels.AssetBrowser);
        ImGui.PopStyleVar();
        if (!open)
        {
            ImGui.End();
            return pending;
        }

        float totalW = MathF.Max(260f, ImGui.GetContentRegionAvail().X);
        float treeW = Math.Clamp(totalW * 0.22f, 144f, 210f);

        // Left pane: collapsible project folder tree
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(5f, 5f));
        if (ImGui.BeginChild("AssetFolderTreePane", new Vector2(treeW, 0f), ImGuiChildFlags.Borders))
        {
            DrawFolderTreeNode(_rootFolder, depth: 0);
        }

        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();

        ImGui.SameLine(0f, 6f);

        // Right pane: toolbar, breadcrumbs, category pills & Grid/List content
        if (ImGui.BeginChild("AssetBrowserMainPane", Vector2.Zero, ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (EditorUi.ToolbarButton("AssetRefresh", EditorIcons.Refresh, null, "Rescan project assets and refresh thumbnails", height: 22f))
            {
                Refresh();
                thumbnails?.InvalidateAll();
                _manualRefreshTriggered = true;
            }

            ImGui.SameLine(0f, 5f);
            EditorUi.SearchInput("AssetSearch", "Filter assets...", ref _searchFilter, 175f);

            ImGui.SameLine(0f, 6f);
            EditorUi.IconTogglePill("AssetSubfolders", EditorIcons.FolderTree, "Sub", ref _includeSubfolders, "Include assets inside subfolders", height: 22f);

            ImGui.SameLine(0f, 6f);
            if (EditorUi.SegmentedButton("AssetViewGrid", EditorIcons.LayoutGrid, _gridView, first: true, last: false, minWidth: 26f, height: 22f, tooltip: "Grid card view with 2D image thumbnails"))
            {
                _gridView = true;
            }

            if (EditorUi.SegmentedButton("AssetViewList", EditorIcons.List, !_gridView, first: false, last: true, minWidth: 26f, height: 22f, tooltip: "List table view"))
            {
                _gridView = false;
            }

            ImGui.SameLine(0f, 8f);
            DrawFolderBreadcrumbs();

            // Category filter strip (wraps cleanly onto a second row on narrow docks)
            const float PillPadX = 6.5f;
            const float PillGap = 3f;
            float rowMaxW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
            float rowUsedW = 0f;
            for (int i = 0; i < s_categoryLabels.Length; i++)
            {
                AssetCategory cat = (AssetCategory)i;
                string catIcon = CategoryIcon(cat);
                string catLabel = s_categoryLabels[i];
                float pillW = ImGui.CalcTextSize($"{catIcon} {catLabel}").X + PillPadX * 2f;

                if (i > 0)
                {
                    if (rowUsedW + PillGap + pillW <= rowMaxW)
                    {
                        ImGui.SameLine(0f, PillGap);
                        rowUsedW += PillGap + pillW;
                    }
                    else
                    {
                        rowUsedW = pillW;
                    }
                }
                else
                {
                    rowUsedW = pillW;
                }

                bool active = _selectedCategory == cat;
                Vector4? catAccent = i == 0 ? null : new Vector4(CategoryColor(cat).X * 0.42f, CategoryColor(cat).Y * 0.42f, CategoryColor(cat).Z * 0.42f, 0.92f);
                bool toggled = active;
                if (EditorUi.IconTogglePill($"Cat_{i}", catIcon, catLabel, ref toggled, null, catAccent, height: 21f, padX: PillPadX))
                {
                    _selectedCategory = cat;
                }
            }

            ImGui.Dummy(new Vector2(0f, 2f));

            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 6f));
            if (ImGui.BeginChild("AssetBrowserContent", Vector2.Zero, ImGuiChildFlags.Borders))
            {
                pending = _gridView
                    ? DrawGridView(thumbnails, renderer)
                    : DrawListView(thumbnails, renderer);
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();
        }

        ImGui.EndChild();
        ImGui.End();
        return pending;
    }

    private void DrawFolderBreadcrumbs()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 2f));
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, EditorTheme.BgButtonHover);

        if (ImGui.SmallButton(ImGuiFieldHelpers.AppendId(_rootFolder.Name, "##BcRoot")))
        {
            _selectedFolderRel = string.Empty;
        }

        if (!string.IsNullOrEmpty(_selectedFolderRel))
        {
            string[] parts = _selectedFolderRel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string accum = string.Empty;
            for (int i = 0; i < parts.Length; i++)
            {
                accum = i == 0 ? parts[i] : $"{accum}/{parts[i]}";
                ImGui.SameLine(0f, 2f);
                ImGuiFieldHelpers.TextDisabledUnformatted("/");
                ImGui.SameLine(0f, 2f);
                if (ImGui.SmallButton(ImGuiFieldHelpers.AppendId(parts[i], $"##Bc_{i}")))
                {
                    _selectedFolderRel = accum;
                }
            }
        }

        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar();
    }

    private void DrawFolderTreeNode(AssetFolderNode node, int depth)
    {
        bool selected = string.Equals(_selectedFolderRel, node.RelativePath, s_pathComparison);
        bool hasChildren = node.Children.Count > 0;

        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow |
                                   ImGuiTreeNodeFlags.OpenOnDoubleClick |
                                   ImGuiTreeNodeFlags.SpanAvailWidth;
        if (!hasChildren)
        {
            flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;
        }

        if (depth == 0 || (depth == 1 && (node.Name.Equals("assets", StringComparison.OrdinalIgnoreCase) || node.Name.Equals("raw_assets", StringComparison.OrdinalIgnoreCase))))
        {
            flags |= ImGuiTreeNodeFlags.DefaultOpen;
        }

        if (selected)
        {
            flags |= ImGuiTreeNodeFlags.Selected;
        }

        ImGui.PushID(string.IsNullOrEmpty(node.RelativePath) ? "__root__" : node.RelativePath);
        string icon = selected || (hasChildren && depth == 0) ? EditorIcons.FolderOpen : EditorIcons.Folder;
        string cleanName = ImGuiFieldHelpers.SanitizeImGuiLabel(node.Name);
        bool open = ImGui.TreeNodeEx($"{icon} {cleanName} ({node.RecursiveAssetCount})###DirNode", flags);

        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen())
        {
            _selectedFolderRel = node.RelativePath;
        }

        if (hasChildren && open)
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                DrawFolderTreeNode(node.Children[i], depth + 1);
            }

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private AssetBrowserAction DrawGridView(EditorThumbnailCache? thumbnails, ImGuiSdl3GpuRenderer? renderer)
    {
        AssetBrowserAction pending = default;
        float availW = MathF.Max(100f, ImGui.GetContentRegionAvail().X);
        const float CardW = 104f;
        const float CardH = 68f;
        const float Gap = 8f;
        int cols = Math.Max(1, (int)((availW + Gap) / (CardW + Gap)));
        int col = 0;
        int visibleCount = 0;

        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem item = _items[i];
            if (!MatchesFilter(in item))
            {
                continue;
            }

            visibleCount++;
            if (col > 0)
            {
                ImGui.SameLine(0f, Gap);
            }

            ImGui.PushID(i);
            bool selected = _selectedIndex == i;
            Vector2 min = ImGui.GetCursorScreenPos();
            Vector2 max = min + new Vector2(CardW, CardH);
            bool clicked = ImGui.InvisibleButton("##card", new Vector2(CardW, CardH));
            bool hovered = ImGui.IsItemHovered();
            bool cardDelayHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort);

            if (clicked)
            {
                _selectedIndex = i;
            }

            if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                _selectedIndex = i;
                pending = DefaultActionFor(item);
            }

            if (ImGui.BeginPopupContextItem("##cardCtx"))
            {
                _selectedIndex = i;
                AssetBrowserAction ctxAct = DrawItemContextMenu(in item);
                if (ctxAct.Kind != AssetBrowserActionKind.None)
                {
                    pending = ctxAct;
                }

                ImGui.EndPopup();
            }

            Vector4 catCol = CategoryColor(item.Category);
            Vector4 cardBg = selected
                ? new Vector4(0.145f, 0.240f, 0.375f, 0.95f)
                : (hovered ? EditorTheme.BgCardHover : EditorTheme.BgCard);
            Vector4 borderCol = selected
                ? EditorTheme.AccentPrimary
                : (hovered ? new Vector4(catCol.X, catCol.Y, catCol.Z, 0.65f) : EditorTheme.BorderSubtle);

            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(cardBg), 6f);
            draw.AddRect(min, max, EditorTheme.ColorU32(borderCol), 6f, ImDrawFlags.None, selected ? 1.5f : 1f);

            // Top category accent bar
            draw.AddRectFilled(
                new Vector2(min.X + 1f, min.Y + 1f),
                new Vector2(max.X - 1f, min.Y + 4f),
                EditorTheme.ColorU32(catCol, 0.85f),
                6f,
                ImDrawFlags.RoundCornersTop);

            bool hasThumb = false;
            EditorThumbnailInfo thumbInfo = default;
            if (item.Category == AssetCategory.Art2D &&
                thumbnails != null &&
                renderer != null &&
                EditorThumbnailCache.IsSupportedImageFile(item.FullPath))
            {
                hasThumb = thumbnails.TryGetThumbnail(item.FullPath, renderer, out thumbInfo);
            }

            if (hasThumb)
            {
                Vector2 boxMin = new(min.X + 6f, min.Y + 6f);
                Vector2 boxMax = new(max.X - 6f, min.Y + 37f);
                EditorThumbnailCache.DrawCheckerboard(draw, boxMin, boxMax, cellSize: 6f);
                EditorThumbnailCache.ComputeFitRect(
                    boxMin + new Vector2(1f, 1f),
                    boxMax - new Vector2(1f, 1f),
                    thumbInfo.PreviewWidth,
                    thumbInfo.PreviewHeight,
                    out Vector2 fitMin,
                    out Vector2 fitMax);
                draw.AddImage(ImGuiSdl3GpuRenderer.MakeTextureRef(thumbInfo.TextureId), fitMin, fitMax);
                draw.AddRect(boxMin, boxMax, EditorTheme.ColorU32(EditorTheme.BorderSubtle, 0.7f), 2f, ImDrawFlags.None, 1f);
            }
            else
            {
                // Large centered category icon
                string icon = CategoryIcon(item.Category);
                bool bigIcon = EditorUi.PushFontSize(20f);
                Vector2 iconSz = ImGui.CalcTextSize(icon);
                draw.AddText(
                    new Vector2(min.X + (CardW - iconSz.X) * 0.5f, min.Y + 9f),
                    EditorTheme.ColorU32(catCol),
                    icon);
                EditorUi.PopFont(bigIcon);

                // Category micro-tag top-right
                bool microFont = EditorUi.PushFontSize(10.0f);
                string shortTag = CategoryShortTag(item.Category);
                Vector2 tagSz = ImGui.CalcTextSize(shortTag);
                draw.AddText(
                    new Vector2(max.X - tagSz.X - 6f, min.Y + 6f),
                    EditorTheme.ColorU32(EditorTheme.TextMuted),
                    shortTag);
                EditorUi.PopFont(microFont);
            }

            // File name & size at bottom (clipped cleanly)
            bool labelFont = EditorUi.PushFontSize(11.5f);
            draw.PushClipRect(new Vector2(min.X + 5f, min.Y + 38f), new Vector2(max.X - 5f, max.Y - 2f), true);
            Vector2 nameSz = ImGui.CalcTextSize(item.FileName);
            float nameX = nameSz.X <= (CardW - 10f) ? min.X + (CardW - nameSz.X) * 0.5f : min.X + 6f;
            draw.AddText(new Vector2(nameX, min.Y + 39f), EditorTheme.ColorU32(EditorTheme.TextPrimary), item.FileName);

            string metaStr = hasThumb
                ? $"{thumbInfo.SourceWidth}×{thumbInfo.SourceHeight}"
                : FormatBytes(item.SizeBytes);
            Vector2 szDim = ImGui.CalcTextSize(metaStr);
            draw.AddText(new Vector2(min.X + (CardW - szDim.X) * 0.5f, min.Y + 52f), EditorTheme.ColorU32(EditorTheme.TextMuted), metaStr);
            draw.PopClipRect();
            EditorUi.PopFont(labelFont);

            if (cardDelayHovered)
            {
                DrawAssetHoverTooltip(in item, hasThumb, in thumbInfo);
            }

            ImGui.PopID();

            col++;
            if (col >= cols)
            {
                col = 0;
            }
        }

        if (visibleCount == 0)
        {
            DrawEmptyStateMessage();
        }

        return pending;
    }

    private void DrawEmptyStateMessage()
    {
        if (!_hasAssetsDir && !_hasRawAssetsDir)
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("No canonical 'assets/' or 'raw_assets/' content folders found in this project.");
        }
        else if (_items.Count == 0)
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("No assets yet in 'assets/' or 'raw_assets/'. Place scenes/UI/VFX/looks in 'assets/' and raw art/3D in 'raw_assets/<bundle>/'.");
        }
        else
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("No matching assets in this folder.");
        }
    }

    private AssetBrowserAction DrawListView(EditorThumbnailCache? thumbnails, ImGuiSdl3GpuRenderer? renderer)
    {
        AssetBrowserAction pending = default;
        int visibleCount = 0;
        if (ImGui.BeginTable("AssetBrowserTable", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable | ImGuiTableFlags.NoSavedSettings))
        {
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 82f);
            ImGui.TableSetupColumn("Asset Path", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, 76f);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 236f);
            ImGui.TableHeadersRow();

            for (int i = 0; i < _items.Count; i++)
            {
                ProjectAssetItem item = _items[i];
                if (!MatchesFilter(in item))
                {
                    continue;
                }

                visibleCount++;
                ImGui.TableNextRow();
                ImGui.PushID(i);

                bool isImage = item.Category == AssetCategory.Art2D && EditorThumbnailCache.IsSupportedImageFile(item.FullPath);
                EditorThumbnailInfo thumbInfo = default;
                bool hasThumb = isImage && thumbnails != null && renderer != null && thumbnails.TryGetThumbnail(item.FullPath, renderer, out thumbInfo);

                ImGui.TableSetColumnIndex(0);
                if (hasThumb)
                {
                    Vector2 p = ImGui.GetCursorScreenPos();
                    Vector2 boxMax = p + new Vector2(18f, 18f);
                    EditorThumbnailCache.DrawCheckerboard(ImGui.GetWindowDrawList(), p, boxMax, cellSize: 4f);
                    EditorThumbnailCache.ComputeFitRect(p, boxMax, thumbInfo.PreviewWidth, thumbInfo.PreviewHeight, out Vector2 fMin, out Vector2 fMax);
                    ImGui.GetWindowDrawList().AddImage(ImGuiSdl3GpuRenderer.MakeTextureRef(thumbInfo.TextureId), fMin, fMax);
                    ImGui.Dummy(new Vector2(18f, 18f));
                    ImGui.SameLine(0f, 6f);
                    ImGui.TextColored(CategoryColor(item.Category), CategoryShortTag(item.Category));
                }
                else
                {
                    Vector4 catCol = CategoryColor(item.Category);
                    ImGui.TextColored(catCol, $"{CategoryIcon(item.Category)} {CategoryShortTag(item.Category)}");
                }

                ImGui.TableSetColumnIndex(1);
                bool selected = _selectedIndex == i;
                if (ImGui.Selectable(ImGuiFieldHelpers.SanitizeImGuiLabel(item.RelativePath), selected, ImGuiSelectableFlags.AllowDoubleClick))
                {
                    _selectedIndex = i;
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    {
                        pending = DefaultActionFor(item);
                    }
                }

                if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
                {
                    DrawAssetHoverTooltip(in item, hasThumb, in thumbInfo);
                }

                if (ImGui.BeginPopupContextItem("##listCtx"))
                {
                    _selectedIndex = i;
                    AssetBrowserAction ctxAct = DrawItemContextMenu(in item);
                    if (ctxAct.Kind != AssetBrowserActionKind.None)
                    {
                        pending = ctxAct;
                    }

                    ImGui.EndPopup();
                }

                ImGui.TableSetColumnIndex(2);
                bool mono = EditorUi.PushMono();
                ImGuiFieldHelpers.TextDisabledUnformatted(FormatBytes(item.SizeBytes));
                EditorUi.PopFont(mono);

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
                    else if (item.Category == AssetCategory.Look)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("Set Look"))
                        {
                            pending = new AssetBrowserAction(AssetBrowserActionKind.AssignLookToLevel, item);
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

                    if (isImage)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("9-Slice"))
                        {
                            pending = new AssetBrowserAction(AssetBrowserActionKind.EditSpriteSlice, item);
                        }

                        ImGui.SameLine();
                        if (ImGui.SmallButton("VFX"))
                        {
                            pending = new AssetBrowserAction(AssetBrowserActionKind.AssignToVfx, item);
                        }

                        if (item.IsPackIndexed && !item.IsStandaloneTexture && !item.IsGltfExternalTexture)
                        {
                            ImGui.SameLine();
                            if (ImGui.SmallButton("UI"))
                            {
                                pending = new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item);
                            }
                        }
                    }
                }
                else if (item.Category == AssetCategory.Fonts)
                {
                    if (item.IsPackIndexed)
                    {
                        if (ImGui.SmallButton("UI"))
                        {
                            pending = new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item);
                        }

                        ImGui.SameLine();
                    }

                    if (ImGui.SmallButton("+Level"))
                    {
                        pending = new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item);
                    }
                }
                else if (item.Category == AssetCategory.Shaders)
                {
                    if (ImGui.SmallButton("UI"))
                    {
                        pending = new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item);
                    }
                }
                else
                {
                    ImGuiFieldHelpers.TextDisabledUnformatted("-");
                }

                ImGui.PopID();
            }

            ImGui.EndTable();

            if (visibleCount == 0)
            {
                ImGui.Spacing();
                DrawEmptyStateMessage();
            }
        }

        return pending;
    }

    private static void DrawAssetHoverTooltip(in ProjectAssetItem item, bool hasThumb, in EditorThumbnailInfo thumbInfo)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(9f, 7f));
        if (ImGui.BeginTooltip())
        {
            if (hasThumb)
            {
                Vector2 boxMin = ImGui.GetCursorScreenPos();
                Vector2 boxMax = boxMin + new Vector2(128f, 128f);
                ImDrawListPtr draw = ImGui.GetWindowDrawList();
                EditorThumbnailCache.DrawCheckerboard(draw, boxMin, boxMax, cellSize: 8f);
                EditorThumbnailCache.ComputeFitRect(boxMin + new Vector2(2f, 2f), boxMax - new Vector2(2f, 2f), thumbInfo.PreviewWidth, thumbInfo.PreviewHeight, out Vector2 fMin, out Vector2 fMax);
                draw.AddImage(ImGuiSdl3GpuRenderer.MakeTextureRef(thumbInfo.TextureId), fMin, fMax);
                draw.AddRect(boxMin, boxMax, EditorTheme.ColorU32(EditorTheme.BorderLight, 0.7f), 3f, ImDrawFlags.None, 1f);
                ImGui.Dummy(new Vector2(128f, 128f));
                ImGui.Spacing();
            }

            bool bold = EditorUi.PushSemiBold(13.0f);
            ImGui.TextUnformatted(item.FileName);
            EditorUi.PopFont(bold);
            ImGuiFieldHelpers.TextDisabledUnformatted(item.RelativePath);
            if (!string.Equals(item.CanonicalKey, item.RelativePath, StringComparison.Ordinal))
            {
                string keyText = item.IsStandaloneTexture
                    ? $"Key: {item.CanonicalKey} (standalone)"
                    : $"Key: {item.CanonicalKey}";
                ImGuiFieldHelpers.TextDisabledUnformatted(keyText);
            }

            string details = hasThumb
                ? $"{thumbInfo.SourceWidth}×{thumbInfo.SourceHeight} px  ·  {FormatBytes(item.SizeBytes)}  ·  Right-click for 9-Slice"
                : $"{FormatBytes(item.SizeBytes)}  ·  Double-click or Right-click for actions";
            ImGuiFieldHelpers.TextDisabledUnformatted(details);
            ImGui.EndTooltip();
        }

        ImGui.PopStyleVar();
    }

    private static AssetBrowserAction DrawItemContextMenu(in ProjectAssetItem item)
    {
        AssetBrowserAction act = default;
        if (item.Category is AssetCategory.Levels or AssetCategory.Vfx or AssetCategory.Look or AssetCategory.Ui)
        {
            if (ImGui.MenuItem(EditorIcons.FolderOpen + " Open Document"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.OpenDocument, item);
            }

            if (item.Category == AssetCategory.Levels && ImGui.MenuItem(EditorIcons.Layers + " Open Additive Scene"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.OpenDocumentAdditive, item);
            }

            if (item.Category == AssetCategory.Vfx && ImGui.MenuItem(EditorIcons.Plus + " Insert Emitter into Level"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item);
            }

            if (item.Category == AssetCategory.Look && ImGui.MenuItem(EditorIcons.Sun + " Apply Look to Active Level"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.AssignLookToLevel, item);
            }
        }
        else if (item.Category == AssetCategory.Tilemaps)
        {
            if (ImGui.MenuItem(EditorIcons.Map + " Import Tilemap to Level"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.ImportTilemap, item);
            }
        }
        else if (item.Category is AssetCategory.Models3D or AssetCategory.Art2D)
        {
            if (item.Category == AssetCategory.Art2D &&
                EditorThumbnailCache.IsSupportedImageFile(item.FullPath) &&
                ImGui.MenuItem(EditorIcons.Grid + " Edit 9-Slice & Pivot (pack.json)..."))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.EditSpriteSlice, item);
            }

            if (ImGui.MenuItem(EditorIcons.Plus + " Insert into Active Level"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item);
            }

            if (item.Category == AssetCategory.Art2D &&
                EditorThumbnailCache.IsSupportedImageFile(item.FullPath) &&
                ImGui.MenuItem(EditorIcons.Sparkles + " Assign as VFX Texture"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.AssignToVfx, item);
            }

            if (item.Category == AssetCategory.Art2D &&
                EditorThumbnailCache.IsSupportedImageFile(item.FullPath) &&
                item.IsPackIndexed &&
                !item.IsStandaloneTexture &&
                !item.IsGltfExternalTexture &&
                ImGui.MenuItem(EditorIcons.LayoutTemplate + " Assign to Selected UI Node"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item);
            }
        }
        else if (item.Category == AssetCategory.Fonts)
        {
            if (item.IsPackIndexed &&
                ImGui.MenuItem(EditorIcons.LayoutTemplate + " Assign Font to Selected UI Node"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item);
            }

            if (ImGui.MenuItem(EditorIcons.Plus + " Insert Text into Active Level"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item);
            }
        }
        else if (item.Category == AssetCategory.Shaders)
        {
            if (ImGui.MenuItem(EditorIcons.LayoutTemplate + " Assign Shader to Selected UI Node"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item);
            }

            ImGuiFieldHelpers.TextDisabledUnformatted($"Shader key: {item.CanonicalKey}");
            ImGuiFieldHelpers.TextDisabledUnformatted("Also selectable in VFX, Post-FX & UI Inspectors");
        }
        else
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("No actions available");
        }

        return act;
    }

    private bool MatchesFilter(in ProjectAssetItem item)
    {
        if (!string.IsNullOrEmpty(_selectedFolderRel))
        {
            if (_includeSubfolders)
            {
                bool exact = string.Equals(item.RelativeDir, _selectedFolderRel, s_pathComparison);
                bool under = item.RelativeDir.Length > _selectedFolderRel.Length &&
                             item.RelativeDir.StartsWith(_selectedFolderRel, s_pathComparison) &&
                             item.RelativeDir[_selectedFolderRel.Length] == '/';
                if (!exact && !under)
                {
                    return false;
                }
            }
            else if (!string.Equals(item.RelativeDir, _selectedFolderRel, s_pathComparison))
            {
                return false;
            }
        }
        else if (!_includeSubfolders && !string.IsNullOrEmpty(item.RelativeDir))
        {
            return false;
        }

        if (_selectedCategory != AssetCategory.All && item.Category != _selectedCategory)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(_searchFilter) &&
            !item.RelativePath.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void RebuildFolderTree()
    {
        _rootFolder.Children.Clear();
        _rootFolder.DirectAssetCount = 0;
        _rootFolder.RecursiveAssetCount = 0;

        if (_hasAssetsDir)
        {
            _rootFolder.Children.Add(new AssetFolderNode(EditorPackController.AssetsFolderName, EditorPackController.AssetsFolderName));
        }

        if (_hasRawAssetsDir)
        {
            _rootFolder.Children.Add(new AssetFolderNode(EditorPackController.RawAssetsFolderName, EditorPackController.RawAssetsFolderName));
        }

        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem item = _items[i];
            _rootFolder.RecursiveAssetCount++;
            if (string.IsNullOrEmpty(item.RelativeDir))
            {
                _rootFolder.DirectAssetCount++;
                continue;
            }

            string[] parts = item.RelativeDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
            AssetFolderNode cur = _rootFolder;
            string accum = string.Empty;
            for (int p = 0; p < parts.Length; p++)
            {
                accum = p == 0 ? parts[p] : $"{accum}/{parts[p]}";
                AssetFolderNode? child = null;
                for (int c = 0; c < cur.Children.Count; c++)
                {
                    if (string.Equals(cur.Children[c].Name, parts[p], s_pathComparison))
                    {
                        child = cur.Children[c];
                        break;
                    }
                }

                if (child == null)
                {
                    child = new AssetFolderNode(parts[p], accum);
                    cur.Children.Add(child);
                }

                child.RecursiveAssetCount++;
                cur = child;
            }

            cur.DirectAssetCount++;
        }

        SortFolderTreeRecursive(_rootFolder);
    }

    private static void SortFolderTreeRecursive(AssetFolderNode node)
    {
        node.Children.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : s_pathComparer.Compare(a.Name, b.Name);
        });
        for (int i = 0; i < node.Children.Count; i++)
        {
            SortFolderTreeRecursive(node.Children[i]);
        }
    }

    private static AssetFolderNode? FindFolderNode(AssetFolderNode node, string relativePath)
    {
        if (string.Equals(node.RelativePath, relativePath, s_pathComparison))
        {
            return node;
        }

        for (int i = 0; i < node.Children.Count; i++)
        {
            AssetFolderNode? found = FindFolderNode(node.Children[i], relativePath);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private static string NormalizeFolderRel(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel))
        {
            return string.Empty;
        }

        return rel.Replace('\\', '/').Trim().Trim('/');
    }

    private static AssetBrowserAction DefaultActionFor(ProjectAssetItem item) => item.Category switch
    {
        AssetCategory.Levels or AssetCategory.Vfx or AssetCategory.Look or AssetCategory.Ui =>
            new AssetBrowserAction(AssetBrowserActionKind.OpenDocument, item),
        AssetCategory.Tilemaps =>
            new AssetBrowserAction(AssetBrowserActionKind.ImportTilemap, item),
        AssetCategory.Models3D or AssetCategory.Art2D =>
            new AssetBrowserAction(AssetBrowserActionKind.InsertIntoLevel, item),
        AssetCategory.Fonts =>
            item.IsPackIndexed ? new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item) : default,
        _ => default,
    };

    private void ScanDirectory(string dir, int depth, ProjectAssetIndex? packIndex)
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
                    string fullFile = Path.GetFullPath(file);
                    string canonicalKey = rel;
                    bool isStandalone = false;
                    bool hasPackSlice = false;
                    bool hasPackPivot = false;
                    Vec2 packPivot = new Vec2(0.5f, 0.5f);
                    bool isGltfExternalTexture = false;
                    bool isPackIndexed = false;

                    if (cat == AssetCategory.Shaders)
                    {
                        canonicalKey = DeriveShaderCanonicalKey(rel, fullFile, packIndex);
                    }
                    else if (packIndex != null)
                    {
                        if (packIndex.ByFullPath.TryGetValue(fullFile, out IndexedProjectAsset indexed) ||
                            packIndex.ByProjectRelPath.TryGetValue(rel, out indexed))
                        {
                            canonicalKey = indexed.CanonicalKey;
                            isStandalone = indexed.OptOutAtlas;
                            hasPackSlice = !isStandalone && indexed.HasSliceBorders;
                            hasPackPivot = !isStandalone && indexed.HasPivot;
                            packPivot = hasPackPivot ? indexed.Pivot : new Vec2(0.5f, 0.5f);
                            isPackIndexed = true;
                        }
                        else if (cat == AssetCategory.Art2D &&
                                 !Path.GetFileName(file).EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase) &&
                                 IsInsideAnyBundleRoot(fullFile, packIndex.IndexedBundleRoots))
                        {
                            isGltfExternalTexture = true;
                        }
                    }

                    _items.Add(new ProjectAssetItem(
                        file,
                        rel,
                        Path.GetFileName(file),
                        cat,
                        len,
                        canonicalKey,
                        isStandalone,
                        hasPackSlice,
                        hasPackPivot,
                        packPivot,
                        isGltfExternalTexture,
                        isPackIndexed));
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

                ScanDirectory(sub, depth + 1, packIndex);
            }
        }
        catch
        {
        }
    }

    private static bool IsIgnoredDirectory(string dirName)
    {
        if (dirName.StartsWith('.'))
        {
            return true;
        }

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

        if (ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Fonts;
            return true;
        }

        if (ext.Equals(".hlsl", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.Shaders;
            return true;
        }

        // Compiled .bpack archives and other non-authoring files are intentionally excluded.
        category = AssetCategory.All;
        return false;
    }

    internal static string DeriveShaderCanonicalKey(string relativePath, string fullPath, ProjectAssetIndex? packIndex)
    {
        string normalized = relativePath.Replace('\\', '/').Trim();
        string candidate = normalized;

        if (normalized.StartsWith("assets/shaders/", StringComparison.OrdinalIgnoreCase) &&
            normalized.Length > "assets/shaders/".Length)
        {
            candidate = normalized.Substring("assets/shaders/".Length);
        }
        else if (normalized.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) &&
                 normalized.Length > "assets/".Length)
        {
            candidate = normalized.Substring("assets/".Length);
        }
        else if (packIndex != null && TryGetBundleRelativePath(fullPath, packIndex.IndexedBundleRoots, out string bundleRel))
        {
            candidate = bundleRel.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) &&
                        bundleRel.Length > "shaders/".Length
                ? bundleRel.Substring("shaders/".Length)
                : bundleRel;
        }
        else if (normalized.StartsWith("raw_assets/", StringComparison.OrdinalIgnoreCase) &&
                 normalized.Length > "raw_assets/".Length)
        {
            string afterRaw = normalized.Substring("raw_assets/".Length);
            candidate = afterRaw.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) &&
                        afterRaw.Length > "shaders/".Length
                ? afterRaw.Substring("shaders/".Length)
                : afterRaw;
        }

        if (candidate.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) &&
            candidate.Length > ".hlsl".Length)
        {
            candidate = candidate.Substring(0, candidate.Length - ".hlsl".Length);
        }

        return string.IsNullOrWhiteSpace(candidate) ? normalized : candidate;
    }

    private static bool IsInsideAnyBundleRoot(string fullFilePath, List<string> bundleRoots)
    {
        for (int i = 0; i < bundleRoots.Count; i++)
        {
            if (fullFilePath.StartsWith(bundleRoots[i], s_pathComparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetBundleRelativePath(string fullFilePath, List<string> bundleRoots, out string bundleRel)
    {
        for (int i = 0; i < bundleRoots.Count; i++)
        {
            if (fullFilePath.StartsWith(bundleRoots[i], s_pathComparison))
            {
                bundleRel = Path.GetRelativePath(bundleRoots[i], fullFilePath).Replace('\\', '/');
                return true;
            }
        }

        bundleRel = string.Empty;
        return false;
    }

    private static string CategoryShortTag(AssetCategory cat) => cat switch
    {
        AssetCategory.Levels => "LEVEL",
        AssetCategory.Vfx => "VFX",
        AssetCategory.Look => "LOOK",
        AssetCategory.Ui => "UI",
        AssetCategory.Models3D => "3D",
        AssetCategory.Art2D => "2D",
        AssetCategory.Tilemaps => "TILE",
        AssetCategory.Fonts => "FONT",
        AssetCategory.Shaders => "HLSL",
        _ => "ALL",
    };

    private static string CategoryIcon(AssetCategory cat) => cat switch
    {
        AssetCategory.Levels => EditorIcons.Layers,
        AssetCategory.Vfx => EditorIcons.Sparkles,
        AssetCategory.Look => EditorIcons.Sun,
        AssetCategory.Ui => EditorIcons.LayoutTemplate,
        AssetCategory.Models3D => EditorIcons.Cuboid,
        AssetCategory.Art2D => EditorIcons.Image,
        AssetCategory.Tilemaps => EditorIcons.Map,
        AssetCategory.Fonts => EditorIcons.Type,
        AssetCategory.Shaders => EditorIcons.FileCode,
        _ => EditorIcons.Folder,
    };

    private static Vector4 CategoryColor(AssetCategory cat) => cat switch
    {
        AssetCategory.Levels => EditorTheme.KindCollider,
        AssetCategory.Vfx => EditorTheme.KindVfx,
        AssetCategory.Look => EditorTheme.KindLight,
        AssetCategory.Ui => EditorTheme.KindModel3D,
        AssetCategory.Models3D => EditorTheme.KindRig2D,
        AssetCategory.Art2D => EditorTheme.KindSprite2D,
        AssetCategory.Tilemaps => EditorTheme.KindCamera,
        AssetCategory.Fonts => EditorTheme.KindText,
        AssetCategory.Shaders => EditorTheme.AccentBright,
        _ => EditorTheme.TextPrimary,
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
