using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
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
    Custom = 10,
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
    OpenCustomAsset = 9,
    PluginContextAction = 10,
}

public readonly struct AssetBrowserAction
{
    public readonly AssetBrowserActionKind Kind;
    public readonly ProjectAssetItem Item;
    public readonly string ExtraPayload;

    public AssetBrowserAction(AssetBrowserActionKind kind, ProjectAssetItem item, string extraPayload = "")
    {
        Kind = kind;
        Item = item;
        ExtraPayload = extraPayload ?? string.Empty;
    }
}

/// <summary>
/// Read-only asset metadata record exposed for Wave 3 Command Palette (<c>Ctrl+K</c>) search &amp; jump integration.
/// </summary>
public readonly struct SearchableAssetInfo
{
    public readonly string RelativePath;
    public readonly string FileName;
    public readonly string CanonicalKey;
    public readonly AssetCategory Category;
    public readonly string Icon;
    public readonly string CategoryLabel;
    public readonly int ItemIndex;

    public SearchableAssetInfo(
        string relativePath,
        string fileName,
        string canonicalKey,
        AssetCategory category,
        string icon,
        string categoryLabel,
        int itemIndex)
    {
        RelativePath = relativePath;
        FileName = fileName;
        CanonicalKey = canonicalKey;
        Category = category;
        Icon = icon;
        CategoryLabel = categoryLabel;
        ItemIndex = itemIndex;
    }
}

/// <summary>
/// Two-pane studio Asset Browser scoped strictly to canonical <c>assets/</c> and <c>raw_assets/</c>
/// content roots (Unreal Content-directory model), with collapsible folder tree, clickable breadcrumbs,
/// category filters, lazy GPU 2D image thumbnails, and Grid/List views. Top-level compiled <c>bundles/</c>
/// (<c>.bpack</c>) outputs are not mounted, and any stray <c>.bpack</c> files are ignored by <see cref="TryClassify"/>.
/// </summary>
public sealed unsafe class AssetBrowserPanel
{
    public const string DragDropPayloadType = "BRING_ASSET_PATH";
    public const float ListModeThresholdPx = 52.0f;
    private const float DefaultFolderTreeWidth = 185.0f;
    private const float MinFolderTreeWidth = 130.0f;
    private const float MaxFolderTreeWidth = 320.0f;

    private static readonly StringComparison s_pathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    private static readonly string[] s_ignoredDirs = { "bin", "obj", ".git", ".vs", "dist", "node_modules" };

    private static readonly AssetCategory[] s_dropdownCategoryOrder =
    {
        AssetCategory.All,
        AssetCategory.Levels,
        AssetCategory.Ui,
        AssetCategory.Vfx,
        AssetCategory.Look,
        AssetCategory.Models3D,
        AssetCategory.Art2D,
        AssetCategory.Tilemaps,
        AssetCategory.Fonts,
        AssetCategory.Shaders,
        AssetCategory.Custom,
    };

    private readonly List<ProjectAssetItem> _items = new(128);
    private readonly Dictionary<string, List<int>> _directItemsByFolder = new(s_pathComparer);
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
    private float _folderTreeWidth = DefaultFolderTreeWidth;
    private float _lastGridThumbnailSize = EditorPreferencesData.DefaultThumbnailSize;
    private float _lastSyncedPrefThumbSize = float.NaN;
    private bool _scrollToSelected;
    private string _scrollRevealFolderRel = string.Empty;
    private int _lastVisibleCount;
    private EditorSchemaRegistry? _schemaRegistry;
    private EditorPluginHost? _pluginHost;
    private EditorConsoleLog? _console;
    private readonly List<EditorPluginAssetContextActionInfo> _pluginContextScratch = new(8);

    public void SetExtensionProviders(
        EditorSchemaRegistry? schemaRegistry,
        EditorPluginHost? pluginHost,
        EditorConsoleLog? console = null)
    {
        _schemaRegistry = schemaRegistry;
        _pluginHost = pluginHost;
        _console = console;
    }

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

    public AssetCategory SelectedCategory
    {
        get => _selectedCategory;
        set => _selectedCategory = value;
    }

    public string SearchFilter
    {
        get => _searchFilter;
        set => _searchFilter = value ?? string.Empty;
    }

    public float FolderTreeWidth
    {
        get => _folderTreeWidth;
        set => _folderTreeWidth = float.IsFinite(value)
            ? Math.Clamp(value, MinFolderTreeWidth, MaxFolderTreeWidth)
            : DefaultFolderTreeWidth;
    }

    internal bool GridView
    {
        get => _gridView;
        set => _gridView = value;
    }

    public bool TryGetSelectedAsset(out ProjectAssetItem item)
    {
        if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
        {
            item = _items[_selectedIndex];
            return true;
        }

        item = default;
        return false;
    }

    public void CollectSearchableAssets(List<SearchableAssetInfo> destination)
    {
        if (destination == null)
        {
            return;
        }

        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem item = _items[i];
            destination.Add(new SearchableAssetInfo(
                item.RelativePath,
                item.FileName,
                item.CanonicalKey,
                item.Category,
                CategoryIcon(item.Category),
                GetCategoryLabel(item.Category),
                i));
        }
    }

    public bool TrySelectAssetByPath(string relativeOrFullPath)
    {
        return TrySelectAssetByPath(relativeOrFullPath, out _);
    }

    public bool TrySelectAssetByPath(string relativeOrFullPath, out ProjectAssetItem selectedItem)
    {
        selectedItem = default;
        if (string.IsNullOrWhiteSpace(relativeOrFullPath) || _items.Count == 0)
        {
            return false;
        }

        string trimmed = relativeOrFullPath.Trim();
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

        int matchedIndex = -1;
        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem candidate = _items[i];
            if (string.Equals(candidate.RelativePath, normalizedRel, s_pathComparison) ||
                (!string.IsNullOrEmpty(normalizedFull) && string.Equals(candidate.FullPath, normalizedFull, s_pathComparison)))
            {
                matchedIndex = i;
                break;
            }
        }

        if (matchedIndex < 0)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                ProjectAssetItem candidate = _items[i];
                if (string.Equals(candidate.CanonicalKey, normalizedRel, s_pathComparison))
                {
                    matchedIndex = i;
                    break;
                }
            }
        }

        if (matchedIndex < 0)
        {
            return false;
        }

        ProjectAssetItem matched = _items[matchedIndex];
        _selectedIndex = matchedIndex;
        _selectedFolderRel = matched.RelativeDir;
        if (_selectedCategory != AssetCategory.All && _selectedCategory != matched.Category)
        {
            _selectedCategory = AssetCategory.All;
        }

        if (!string.IsNullOrWhiteSpace(_searchFilter) &&
            !matched.RelativePath.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase))
        {
            _searchFilter = string.Empty;
        }

        _scrollToSelected = true;
        _scrollRevealFolderRel = matched.RelativeDir;
        selectedItem = matched;
        return true;
    }

    public static string GetCategoryIcon(AssetCategory category)
    {
        return CategoryIcon(category);
    }

    public static string GetCategoryLabel(AssetCategory category)
    {
        return CategoryDropdownLabel(category);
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
        bool open = true;
        return DrawPanelCore(closable: false, ref open, thumbnails, renderer, ImGuiWindowFlags.None);
    }

    public AssetBrowserAction DrawPanel(
        ref bool isOpen,
        EditorThumbnailCache? thumbnails = null,
        ImGuiSdl3GpuRenderer? renderer = null,
        ImGuiWindowFlags extraWindowFlags = ImGuiWindowFlags.None)
    {
        if (!isOpen)
        {
            return default;
        }

        return DrawPanelCore(closable: true, ref isOpen, thumbnails, renderer, extraWindowFlags);
    }

    private AssetBrowserAction DrawPanelCore(
        bool closable,
        ref bool isOpen,
        EditorThumbnailCache? thumbnails,
        ImGuiSdl3GpuRenderer? renderer,
        ImGuiWindowFlags extraWindowFlags)
    {
        AssetBrowserAction pending = default;
        ImGuiWindowFlags panelFlags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | extraWindowFlags;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 4f));
        bool visible = closable
            ? ImGui.Begin(EditorPanels.AssetBrowser, ref isOpen, panelFlags)
            : ImGui.Begin(EditorPanels.AssetBrowser, panelFlags);
        ImGui.PopStyleVar();
        if (!visible)
        {
            ImGui.End();
            return pending;
        }

        float scale = EditorTheme.ActiveScale;
        ref EditorPreferencesData prefs = ref EditorPreferencesSystem.Current;
        float prefThumbSize = float.IsFinite(prefs.AssetThumbnailSize)
            ? Math.Clamp(prefs.AssetThumbnailSize, EditorPreferencesData.MinThumbnailSize, EditorPreferencesData.MaxThumbnailSize)
            : EditorPreferencesData.DefaultThumbnailSize;

        if (!float.IsFinite(_lastSyncedPrefThumbSize) || MathF.Abs(prefThumbSize - _lastSyncedPrefThumbSize) > 0.01f)
        {
            _lastSyncedPrefThumbSize = prefThumbSize;
            _gridView = prefThumbSize > ListModeThresholdPx;
            if (prefThumbSize > ListModeThresholdPx)
            {
                _lastGridThumbnailSize = prefThumbSize;
            }
        }

        bool isOneColumn = prefs.AssetBrowserMode == AssetBrowserColumnMode.OneColumn;
        bool useDenseList = !_gridView || prefThumbSize <= ListModeThresholdPx;

        float panelOriginX = ImGui.GetCursorPosX();
        float totalAvailW = MathF.Max(180f, ImGui.GetContentRegionAvail().X);
        float footerH = MathF.Round(22f * scale);
        const float SectionGap = 4f;

        // 1. Unity 7 single-row top toolbar (guaranteed non-wrapping at any dock width)
        DrawSingleRowTopToolbar(thumbnails, scale, isOneColumn);

        // 2. Main content area stretching cleanly between top toolbar and bottom footer
        float contentStartY = ImGui.GetCursorPosY() + SectionGap;
        ImGui.SetCursorPos(new Vector2(panelOriginX, contentStartY));
        float contentH = MathF.Max(48f, ImGui.GetContentRegionAvail().Y - footerH - SectionGap);

        if (isOneColumn)
        {
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4f, 3f));
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 0f));
            if (ImGui.BeginChild("AssetBrowserOneCol", new Vector2(totalAvailW, contentH), ImGuiChildFlags.Borders))
            {
                pending = DrawOneColumnView(thumbnails, renderer, out _lastVisibleCount);
            }

            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor();
        }
        else
        {
            const float SplitterW = 5f;
            float minTreePx = MathF.Round(MinFolderTreeWidth * scale);
            float maxTreePx = MathF.Min(MathF.Round(MaxFolderTreeWidth * scale), MathF.Max(minTreePx, totalAvailW - MathF.Round(170f * scale)));
            float treePx = Math.Clamp(MathF.Round(_folderTreeWidth * scale), minTreePx, maxTreePx);

            // Left pane: collapsible project folder tree with seamless zebra rows & clean ellipsis
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4f, 3f));
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 0f));
            if (ImGui.BeginChild("AssetFolderTreePane", new Vector2(treePx, contentH), ImGuiChildFlags.Borders))
            {
                int rowIndex = 0;
                DrawFolderTreeNode(_rootFolder, depth: 0, ref rowIndex);
            }

            ImGui.EndChild();
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor();

            // Resizable vertical drag splitter
            ImGui.SameLine(0f, 0f);
            Vector2 splitMin = ImGui.GetCursorScreenPos();
            Vector2 splitMax = new(splitMin.X + SplitterW, splitMin.Y + contentH);
            ImGui.InvisibleButton("##AssetFolderSplitter", new Vector2(SplitterW, contentH));
            bool splitHovered = ImGui.IsItemHovered();
            bool splitActive = ImGui.IsItemActive();
            if (splitHovered || splitActive)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
            }

            if (splitActive)
            {
                float deltaUnscaled = ImGui.GetIO().MouseDelta.X / MathF.Max(0.5f, scale);
                _folderTreeWidth = Math.Clamp(_folderTreeWidth + deltaUnscaled, MinFolderTreeWidth, MaxFolderTreeWidth);
            }

            float lineX = MathF.Round((splitMin.X + splitMax.X) * 0.5f);
            Vector4 splitCol = splitActive
                ? EditorTheme.FocusBorder
                : (splitHovered ? EditorTheme.BorderLight : EditorTheme.BorderSubtle);
            ImGui.GetWindowDrawList().AddLine(
                new Vector2(lineX, splitMin.Y + 2f),
                new Vector2(lineX, splitMax.Y - 2f),
                EditorTheme.ColorU32(splitCol, splitHovered || splitActive ? 0.95f : 0.45f),
                splitHovered || splitActive ? 2f : 1f);

            ImGui.SameLine(0f, 0f);

            // Right pane: proportional thumbnail cards OR dense 1-column list view
            float rightW = MathF.Max(80f, totalAvailW - treePx - SplitterW);
            ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.BgSubPanel);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 4f));
            if (ImGui.BeginChild("AssetBrowserContent", new Vector2(rightW, contentH), ImGuiChildFlags.Borders))
            {
                pending = useDenseList
                    ? DrawListView(thumbnails, renderer, out _lastVisibleCount)
                    : DrawGridView(thumbnails, renderer, prefThumbSize, out _lastVisibleCount);
            }

            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();
        }

        _scrollToSelected = false;
        _scrollRevealFolderRel = string.Empty;

        // 3. Unity 7 bottom footer bar (selected asset path + count + thumbnail size slider)
        ImGui.SetCursorPos(new Vector2(panelOriginX, contentStartY + contentH + SectionGap));
        DrawFooterBar(totalAvailW, footerH, scale, isOneColumn, useDenseList, ref prefs);

        ImGui.End();
        return pending;
    }

    private void DrawSingleRowTopToolbar(EditorThumbnailCache? thumbnails, float scale, bool isOneColumn)
    {
        float toolbarH = MathF.Round(24f * scale);
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        float startX = ImGui.GetCursorPosX();
        float startY = ImGui.GetCursorPosY();
        const float Gap = 5f;

        // Compute exact right-pinned group width matching EditorUi.ToolbarButton & SegmentedButton padding
        float refreshBtnW = EditorUi.MeasureToolbarButtonWidth(EditorIcons.Refresh, null);
        float modeMinW = MathF.Round(26f * scale);
        float twoColBtnW = MathF.Max(modeMinW, ImGui.CalcTextSize(EditorIcons.Columns2).X + 18f);
        float oneColBtnW = MathF.Max(modeMinW, ImGui.CalcTextSize(EditorIcons.List).X + 18f);
        float modeGroupW = twoColBtnW + oneColBtnW - 1f;
        float rightGroupW = refreshBtnW + 4f + modeGroupW;

        // Left: Compact Category filter dropdown button
        bool isFiltered = _selectedCategory != AssetCategory.All;
        int activeCategoryCount = isFiltered ? CountItemsInCategory(_selectedCategory, respectFolder: !isOneColumn) : _items.Count;
        string catShort = CategoryShortLabel(_selectedCategory);
        string catBtnLabel = isFiltered
            ? $"{CategoryIcon(_selectedCategory)} {catShort} ({activeCategoryCount}) {EditorIcons.ChevronDown}"
            : $"{EditorIcons.SlidersHorizontal} All {EditorIcons.ChevronDown}";
        float catBtnW = MathF.Ceiling(ImGui.CalcTextSize(catBtnLabel).X + 14f * scale);

        Vector2 catMin = ImGui.GetCursorScreenPos();
        Vector2 catMax = new(catMin.X + catBtnW, catMin.Y + toolbarH);
        ImGui.PushID("AssetCategoryDropdown");
        bool catClicked = ImGui.InvisibleButton("##catBtn", new Vector2(catBtnW, toolbarH));
        bool catHovered = ImGui.IsItemHovered();
        ImGui.PopID();

        if (catClicked)
        {
            ImGui.OpenPopup("##AssetCategoryPopup");
        }

        Vector4 catBg = isFiltered
            ? (catHovered ? EditorTheme.AccentSoftHover : EditorTheme.SelectionBg)
            : (catHovered ? EditorTheme.BgButtonHover : EditorTheme.BgButton);
        Vector4 catBorder = isFiltered ? EditorTheme.FocusBorder : EditorTheme.BorderSubtle;
        Vector4 catText = isFiltered
            ? EditorTheme.TextOnAccent
            : (catHovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary);
        float rounding = MathF.Max(2f, ImGui.GetStyle().FrameRounding);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(catMin, catMax, EditorTheme.ColorU32(catBg), rounding);
        draw.AddRect(catMin, catMax, EditorTheme.ColorU32(catBorder), rounding, ImDrawFlags.None, 1f);
        Vector2 catLabelSz = ImGui.CalcTextSize(catBtnLabel);
        draw.AddText(
            new Vector2(MathF.Round(catMin.X + (catBtnW - catLabelSz.X) * 0.5f), EditorUi.CenteredTextY(catMin.Y, toolbarH, catLabelSz.Y)),
            EditorTheme.ColorU32(catText),
            catBtnLabel);
        EditorUi.Tooltip(isFiltered
            ? $"Category filter: {CategoryDropdownLabel(_selectedCategory)} ({activeCategoryCount} items)\nClick to switch or reset to All"
            : "Filter assets by category (All)");

        DrawCategoryFilterPopup(catMin, catMax, respectFolder: !isOneColumn);

        // Compact Subfolders icon toggle (Two Column mode only)
        float usedLeftW = catBtnW;
        if (!isOneColumn)
        {
            ImGui.SameLine(0f, Gap);
            EditorUi.IconTogglePill(
                "AssetSubfolders",
                EditorIcons.FolderTree,
                null,
                ref _includeSubfolders,
                _includeSubfolders ? "Including assets from subfolders (Click for direct folder only)" : "Direct folder only (Click to include subfolders)",
                height: toolbarH,
                padX: 6f);
            usedLeftW += Gap + ImGui.GetItemRectSize().X;
        }

        // Flexible middle budget for Search input + optional Breadcrumb trail (gracefully compacts on narrow Tall docks)
        float rawMiddleAvailW = availW - usedLeftW - rightGroupW - Gap * 2f;
        bool showSearch = rawMiddleAvailW >= 42f * scale;
        bool showBreadcrumbs = !isOneColumn && rawMiddleAvailW >= 255f * scale;
        float searchW = showBreadcrumbs
            ? Math.Clamp(rawMiddleAvailW * 0.48f, 130f * scale, 220f * scale)
            : MathF.Max(0f, rawMiddleAvailW);

        if (showSearch)
        {
            ImGui.SameLine(0f, Gap);
            EditorUi.SearchInput("AssetSearch", "Search assets...", ref _searchFilter, searchW, height: toolbarH);
        }

        if (showBreadcrumbs)
        {
            float crumbMaxW = rawMiddleAvailW - searchW - Gap * 2f;
            if (crumbMaxW >= 72f * scale)
            {
                ImGui.SameLine(0f, Gap + 2f);
                DrawFolderBreadcrumbs(crumbMaxW, toolbarH);
            }
        }

        // Right-aligned group: Refresh + Two Column / One Column layout toggle (never clips off right edge)
        float minRightX = usedLeftW + (showSearch ? searchW + Gap * 2f : Gap);
        float rightStartX = startX + MathF.Max(minRightX, availW - rightGroupW);
        ImGui.SetCursorPos(new Vector2(rightStartX, startY));
        if (EditorUi.ToolbarButton("AssetRefresh", EditorIcons.Refresh, null, "Rescan project assets and refresh thumbnails", height: toolbarH))
        {
            Refresh();
            thumbnails?.InvalidateAll();
            _manualRefreshTriggered = true;
        }

        ImGui.SameLine(0f, 4f);
        ref EditorPreferencesData prefs = ref EditorPreferencesSystem.Current;
        if (EditorUi.SegmentedButton(
            "AssetLayoutTwoCol",
            EditorIcons.Columns2,
            prefs.AssetBrowserMode == AssetBrowserColumnMode.TwoColumn,
            first: true,
            last: false,
            minWidth: modeMinW,
            height: toolbarH,
            tooltip: "Two Column Layout (Folder tree + cards/list)"))
        {
            if (prefs.AssetBrowserMode != AssetBrowserColumnMode.TwoColumn)
            {
                prefs.AssetBrowserMode = AssetBrowserColumnMode.TwoColumn;
                if (EditorPreferencesSystem.PersistToDisk)
                {
                    EditorPreferencesSystem.Save();
                }
            }
        }

        if (EditorUi.SegmentedButton(
            "AssetLayoutOneCol",
            EditorIcons.List,
            prefs.AssetBrowserMode == AssetBrowserColumnMode.OneColumn,
            first: false,
            last: true,
            minWidth: modeMinW,
            height: toolbarH,
            tooltip: "One Column Layout (Unified folder tree & asset list)"))
        {
            if (prefs.AssetBrowserMode != AssetBrowserColumnMode.OneColumn)
            {
                prefs.AssetBrowserMode = AssetBrowserColumnMode.OneColumn;
                if (EditorPreferencesSystem.PersistToDisk)
                {
                    EditorPreferencesSystem.Save();
                }
            }
        }

        // Ensure cursor advances cleanly below the exact single-row toolbar height
        ImGui.SetCursorPos(new Vector2(startX, startY + toolbarH));
    }

    private void DrawCategoryFilterPopup(Vector2 buttonMin, Vector2 buttonMax, bool respectFolder)
    {
        ImGui.SetNextWindowPos(new Vector2(buttonMin.X, buttonMax.Y + 2f), ImGuiCond.Appearing);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 6f));
        if (ImGui.BeginPopup("##AssetCategoryPopup"))
        {
            float scale = EditorTheme.ActiveScale;
            float popupMinW = MathF.Round(186f * scale);
            ImGui.Dummy(new Vector2(popupMinW, 0f));

            for (int i = 0; i < s_dropdownCategoryOrder.Length; i++)
            {
                AssetCategory cat = s_dropdownCategoryOrder[i];
                int count = cat == AssetCategory.All
                    ? CountItemsInFolderScope(respectFolder)
                    : CountItemsInCategory(cat, respectFolder);
                bool active = _selectedCategory == cat;

                ImGui.PushID((int)cat);
                Vector2 rowMin = ImGui.GetCursorScreenPos();
                float rowH = MathF.Max(20f * scale, ImGui.GetFrameHeight());
                float rowW = MathF.Max(popupMinW, ImGui.GetContentRegionAvail().X);
                bool clicked = ImGui.Selectable("##catOpt", active, ImGuiSelectableFlags.None, new Vector2(rowW, rowH));
                Vector2 itemMin = ImGui.GetItemRectMin();
                Vector2 itemMax = ImGui.GetItemRectMax();
                float itemH = itemMax.Y - itemMin.Y;

                ImDrawListPtr draw = ImGui.GetWindowDrawList();
                Vector4 catCol = cat == AssetCategory.All ? EditorTheme.TextSecondary : CategoryColor(cat);
                Vector4 textCol = active
                    ? (EditorTheme.IsLightTheme ? EditorTheme.TextPrimary : EditorTheme.TextOnAccent)
                    : EditorTheme.TextPrimary;
                Vector4 iconCol = active && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : catCol;

                string icon = cat == AssetCategory.All ? EditorIcons.Folder : CategoryIcon(cat);
                Vector2 iconSz = ImGui.CalcTextSize(icon);
                draw.AddText(new Vector2(MathF.Round(itemMin.X + 6f * scale), EditorUi.CenteredTextY(itemMin.Y, itemH, iconSz.Y)), EditorTheme.ColorU32(iconCol), icon);

                string label = CategoryDropdownLabel(cat);
                Vector2 labelSz = ImGui.CalcTextSize(label);
                draw.AddText(new Vector2(MathF.Round(itemMin.X + 26f * scale), EditorUi.CenteredTextY(itemMin.Y, itemH, labelSz.Y)), EditorTheme.ColorU32(textCol), label);

                string countText = count.ToString();
                Vector2 countSz = ImGui.CalcTextSize(countText);
                Vector4 countCol = active && !EditorTheme.IsLightTheme
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.80f)
                    : EditorTheme.TextMuted;
                draw.AddText(new Vector2(MathF.Round(itemMax.X - countSz.X - 6f * scale), EditorUi.CenteredTextY(itemMin.Y, itemH, countSz.Y)), EditorTheme.ColorU32(countCol), countText);

                if (clicked)
                {
                    _selectedCategory = cat;
                    ImGui.CloseCurrentPopup();
                }

                ImGui.PopID();

                if (i == 0)
                {
                    ImGui.Separator();
                }
            }

            ImGui.EndPopup();
        }

        ImGui.PopStyleVar();
    }

    private void DrawFolderBreadcrumbs(float maxWidth, float height)
    {
        Vector2 areaMin = ImGui.GetCursorScreenPos();
        Vector2 areaMax = new(areaMin.X + maxWidth, areaMin.Y + height);

        ImGui.PushClipRect(areaMin, areaMax, true);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, MathF.Max(1f, (height - ImGui.GetFontSize()) * 0.5f)));
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, EditorTheme.BgButtonHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, EditorTheme.BgButtonActive);

        if (ImGui.Button(ImGuiFieldHelpers.AppendId(_rootFolder.Name, "##BcRoot"), new Vector2(0f, height)))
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
                ImGui.AlignTextToFramePadding();
                ImGuiFieldHelpers.TextDisabledUnformatted("/");
                ImGui.SameLine(0f, 2f);
                if (ImGui.Button(ImGuiFieldHelpers.AppendId(parts[i], $"##Bc_{i}"), new Vector2(0f, height)))
                {
                    _selectedFolderRel = accum;
                }
            }
        }

        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar(2);
        ImGui.PopClipRect();
    }

    private void DrawFooterBar(
        float totalWidth,
        float footerH,
        float scale,
        bool isOneColumn,
        bool useDenseList,
        ref EditorPreferencesData prefs)
    {
        Vector2 barMin = ImGui.GetCursorScreenPos();
        Vector2 barMax = new(barMin.X + totalWidth, barMin.Y + footerH);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();

        draw.AddRectFilled(barMin, barMax, EditorTheme.ColorU32(EditorTheme.BgPanelAlt));
        draw.AddLine(barMin, new Vector2(barMax.X, barMin.Y), EditorTheme.ColorU32(EditorTheme.BorderSubtle), 1f);

        float sliderW = MathF.Round(86f * scale);
        float iconBtnW = MathF.Round(20f * scale);
        float rightPadding = 4f;
        float rightControlsW = iconBtnW + 5f + sliderW + rightPadding;
        float leftMaxX = MathF.Max(barMin.X + 40f, barMax.X - rightControlsW - 8f);
        float midY = (barMin.Y + barMax.Y) * 0.5f;

        // Left: Selected asset icon + full relative path + item count
        bool hasSelected = TryGetSelectedAsset(out ProjectAssetItem selectedItem);
        string leftIcon;
        Vector4 leftIconCol;
        string leftPrimary;
        string leftMeta;
        string fullTooltip;

        if (hasSelected)
        {
            leftIcon = CategoryIcon(selectedItem.Category);
            leftIconCol = CategoryColor(selectedItem.Category);
            leftPrimary = selectedItem.RelativePath;
            leftMeta = $"  ·  {FormatBytes(selectedItem.SizeBytes)}  ·  {_lastVisibleCount} {(_lastVisibleCount == 1 ? "item" : "items")}";
            fullTooltip = $"{selectedItem.RelativePath}\n{CategoryDropdownLabel(selectedItem.Category)}  ·  {FormatBytes(selectedItem.SizeBytes)}";
        }
        else
        {
            leftIcon = EditorIcons.FolderOpen;
            leftIconCol = EditorTheme.TextSecondary;
            leftPrimary = string.IsNullOrEmpty(_selectedFolderRel) ? _rootFolder.Name : _selectedFolderRel;
            leftMeta = _lastVisibleCount == _items.Count
                ? $"  ·  {_lastVisibleCount} {(_lastVisibleCount == 1 ? "item" : "items")}"
                : $"  ·  {_lastVisibleCount} / {_items.Count} items";
            fullTooltip = string.IsNullOrEmpty(_selectedFolderRel)
                ? $"{_rootFolder.Name} ({_lastVisibleCount} visible of {_items.Count} assets)"
                : $"{_selectedFolderRel} ({_lastVisibleCount} visible assets)";
        }

        bool smallFont = EditorUi.PushFontSize(12.0f);
        draw.PushClipRect(new Vector2(barMin.X + 4f, barMin.Y), new Vector2(leftMaxX, barMax.Y), true);

        Vector2 iconSz = ImGui.CalcTextSize(leftIcon);
        float textX = barMin.X + 6f;
        draw.AddText(new Vector2(textX, midY - iconSz.Y * 0.5f), EditorTheme.ColorU32(leftIconCol), leftIcon);
        textX += iconSz.X + 6f;

        Vector2 metaSz = ImGui.CalcTextSize(leftMeta);
        float availForPrimary = MathF.Max(20f, leftMaxX - textX - 4f);
        bool drawMeta = availForPrimary > metaSz.X + 60f * scale;
        float primaryBudget = drawMeta ? availForPrimary - metaSz.X : availForPrimary;
        string clippedPrimary = TruncateTextWithEllipsis(leftPrimary, primaryBudget);
        Vector2 primSz = ImGui.CalcTextSize(clippedPrimary);
        draw.AddText(
            new Vector2(textX, midY - primSz.Y * 0.5f),
            EditorTheme.ColorU32(hasSelected ? EditorTheme.TextPrimary : EditorTheme.TextSecondary),
            clippedPrimary);

        if (drawMeta)
        {
            draw.AddText(
                new Vector2(textX + primSz.X, midY - metaSz.Y * 0.5f),
                EditorTheme.ColorU32(EditorTheme.TextMuted),
                leftMeta);
        }

        draw.PopClipRect();
        EditorUi.PopFont(smallFont);

        // Hover target for full untruncated path tooltip
        ImGui.SetCursorScreenPos(barMin);
        ImGui.InvisibleButton("##AssetFooterPathHit", new Vector2(MathF.Max(16f, leftMaxX - barMin.X), footerH));
        EditorUi.Tooltip(fullTooltip);

        // Right: Grid/List quick toggle icon + Thumbnail Size Slider (48..140px)
        float rightStartX = barMax.X - rightControlsW;
        float ctrlH = MathF.Max(16f, footerH - 4f);
        float ctrlY = barMin.Y + (footerH - ctrlH) * 0.5f;

        ImGui.SetCursorScreenPos(new Vector2(rightStartX, ctrlY));
        Vector2 toggleMin = ImGui.GetCursorScreenPos();
        Vector2 toggleMax = new(toggleMin.X + iconBtnW, toggleMin.Y + ctrlH);
        ImGui.PushID("AssetFooterModeBtn");
        bool toggleClicked = ImGui.InvisibleButton("##modeIcon", new Vector2(iconBtnW, ctrlH));
        bool toggleHovered = ImGui.IsItemHovered();
        ImGui.PopID();

        if (toggleHovered)
        {
            draw.AddRectFilled(toggleMin, toggleMax, EditorTheme.ColorU32(EditorTheme.BgButtonHover), 3f);
        }

        string modeIcon = (isOneColumn || useDenseList) ? EditorIcons.List : EditorIcons.LayoutGrid;
        Vector2 mIconSz = ImGui.CalcTextSize(modeIcon);
        draw.AddText(
            new Vector2(toggleMin.X + (iconBtnW - mIconSz.X) * 0.5f, toggleMin.Y + (ctrlH - mIconSz.Y) * 0.5f),
            EditorTheme.ColorU32(toggleHovered ? EditorTheme.TextPrimary : EditorTheme.TextSecondary),
            modeIcon);
        EditorUi.Tooltip(useDenseList
            ? "Switch to Thumbnail Grid view"
            : "Switch to Dense 1-Column List view");

        if (toggleClicked)
        {
            if (isOneColumn)
            {
                prefs.AssetBrowserMode = AssetBrowserColumnMode.TwoColumn;
            }

            if (useDenseList)
            {
                float restoreSize = Math.Clamp(_lastGridThumbnailSize, ListModeThresholdPx + 12f, EditorPreferencesData.MaxThumbnailSize);
                prefs.AssetThumbnailSize = restoreSize;
                _lastSyncedPrefThumbSize = restoreSize;
                _gridView = true;
            }
            else
            {
                prefs.AssetThumbnailSize = EditorPreferencesData.MinThumbnailSize;
                _lastSyncedPrefThumbSize = EditorPreferencesData.MinThumbnailSize;
                _gridView = false;
            }

            if (EditorPreferencesSystem.PersistToDisk)
            {
                EditorPreferencesSystem.Save();
            }
        }

        // Compact Unity 7 thumbnail zoom slider
        ImGui.SetCursorScreenPos(new Vector2(rightStartX + iconBtnW + 5f, ctrlY));
        float sliderVal = Math.Clamp(prefs.AssetThumbnailSize, EditorPreferencesData.MinThumbnailSize, EditorPreferencesData.MaxThumbnailSize);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2f, MathF.Max(0f, (ctrlH - ImGui.GetFontSize()) * 0.5f)));
        ImGui.PushStyleVar(ImGuiStyleVar.GrabMinSize, MathF.Round(9f * scale));
        ImGui.SetNextItemWidth(sliderW);
        if (ImGui.SliderFloat("##AssetThumbSlider", ref sliderVal, EditorPreferencesData.MinThumbnailSize, EditorPreferencesData.MaxThumbnailSize, string.Empty, ImGuiSliderFlags.AlwaysClamp))
        {
            float clamped = Math.Clamp(sliderVal, EditorPreferencesData.MinThumbnailSize, EditorPreferencesData.MaxThumbnailSize);
            prefs.AssetThumbnailSize = clamped;
            _lastSyncedPrefThumbSize = clamped;
            if (isOneColumn && clamped > ListModeThresholdPx)
            {
                prefs.AssetBrowserMode = AssetBrowserColumnMode.TwoColumn;
            }

            if (clamped > ListModeThresholdPx)
            {
                _lastGridThumbnailSize = clamped;
                _gridView = true;
            }
            else
            {
                _gridView = false;
            }
        }

        if (ImGui.IsItemDeactivatedAfterEdit() && EditorPreferencesSystem.PersistToDisk)
        {
            EditorPreferencesSystem.Save();
        }

        EditorUi.Tooltip(sliderVal <= ListModeThresholdPx
            ? "Thumbnail Size: List View (drag right for thumbnail cards)"
            : $"Thumbnail Size: {sliderVal:F0}px (drag left for dense list view)");

        ImGui.PopStyleVar(2);
    }

    private void DrawFolderTreeNode(AssetFolderNode node, int depth, ref int rowIndex)
    {
        bool selected = string.Equals(_selectedFolderRel, node.RelativePath, s_pathComparison);
        bool hasChildren = node.Children.Count > 0;

        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow |
                                   ImGuiTreeNodeFlags.OpenOnDoubleClick |
                                   ImGuiTreeNodeFlags.SpanAvailWidth |
                                   ImGuiTreeNodeFlags.FramePadding;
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

        if (_scrollToSelected && IsAncestorOrSameFolder(node.RelativePath, _scrollRevealFolderRel) && hasChildren)
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        }

        ImGui.PushID(string.IsNullOrEmpty(node.RelativePath) ? "__root__" : node.RelativePath);
        float scale = EditorTheme.ActiveScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(MathF.Round(3f * scale), MathF.Round(2f * scale)));
        float rowH = MathF.Round(ImGui.GetFrameHeight());
        EditorUi.DrawZebraRowBackground(rowIndex, rowH, EditorPreferencesSystem.Current.AlternatingRows);
        rowIndex++;

        float rowStartX = ImGui.GetCursorScreenPos().X;
        bool open = ImGui.TreeNodeEx("###DirNode", flags);
        ImGui.PopStyleVar();

        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        float itemH = itemMax.Y - itemMin.Y;

        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen())
        {
            _selectedFolderRel = node.RelativePath;
        }

        // Draw folder icon, cleanly ellipsized folder name, and right-aligned asset count
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        float labelStartX = rowStartX + ImGui.GetTreeNodeToLabelSpacing();
        string countStr = node.RecursiveAssetCount.ToString();
        bool countFont = EditorUi.PushFontSize(12.0f);
        Vector2 countSz = ImGui.CalcTextSize(countStr);
        float countX = itemMax.X - countSz.X - 6f;
        Vector4 countCol = selected && !EditorTheme.IsLightTheme
            ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.78f)
            : EditorTheme.TextMuted;
        draw.AddText(new Vector2(MathF.Round(countX), EditorUi.CenteredTextY(itemMin.Y, itemH, countSz.Y)), EditorTheme.ColorU32(countCol), countStr);
        EditorUi.PopFont(countFont);

        string icon = selected || (hasChildren && open) ? EditorIcons.FolderOpen : EditorIcons.Folder;
        Vector2 iconSz = ImGui.CalcTextSize(icon);
        Vector4 iconCol = selected
            ? (EditorTheme.IsLightTheme ? EditorTheme.AccentBright : EditorTheme.TextOnAccent)
            : (depth == 0 ? EditorTheme.AccentPrimary : EditorTheme.TextSecondary);
        draw.AddText(new Vector2(MathF.Round(labelStartX), EditorUi.CenteredTextY(itemMin.Y, itemH, iconSz.Y)), EditorTheme.ColorU32(iconCol), icon);

        float nameX = labelStartX + iconSz.X + MathF.Round(5f * scale);
        float maxNameW = MathF.Max(14f, countX - nameX - 6f);
        string displayName = TruncateTextWithEllipsis(node.Name, maxNameW);
        Vector2 nameSz = ImGui.CalcTextSize(displayName);
        Vector4 nameCol = selected
            ? (EditorTheme.IsLightTheme ? EditorTheme.TextPrimary : EditorTheme.TextOnAccent)
            : EditorTheme.TextPrimary;
        draw.AddText(new Vector2(MathF.Round(nameX), EditorUi.CenteredTextY(itemMin.Y, itemH, nameSz.Y)), EditorTheme.ColorU32(nameCol), displayName);

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
        {
            string folderPath = string.IsNullOrEmpty(node.RelativePath) ? "(Project Root)" : node.RelativePath;
            EditorUi.Tooltip($"{node.Name}\n{folderPath}\n{node.RecursiveAssetCount} assets ({node.DirectAssetCount} direct)");
        }

        if (hasChildren && open)
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                DrawFolderTreeNode(node.Children[i], depth + 1, ref rowIndex);
            }

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private AssetBrowserAction DrawOneColumnView(
        EditorThumbnailCache? thumbnails,
        ImGuiSdl3GpuRenderer? renderer,
        out int visibleCount)
    {
        AssetBrowserAction pending = default;
        visibleCount = 0;
        bool hasQueryOrCat = _selectedCategory != AssetCategory.All || !string.IsNullOrWhiteSpace(_searchFilter);
        int rowIndex = 0;
        DrawOneColumnNode(_rootFolder, depth: 0, hasQueryOrCat, thumbnails, renderer, ref rowIndex, ref visibleCount, ref pending);

        if (visibleCount == 0)
        {
            DrawEmptyStateMessage();
        }

        return pending;
    }

    private void DrawOneColumnNode(
        AssetFolderNode node,
        int depth,
        bool hasQueryOrCat,
        EditorThumbnailCache? thumbnails,
        ImGuiSdl3GpuRenderer? renderer,
        ref int rowIndex,
        ref int visibleCount,
        ref AssetBrowserAction pending)
    {
        int subtreeMatches = hasQueryOrCat ? CountMatchingItemsInSubtree(node) : node.RecursiveAssetCount;
        if (hasQueryOrCat && depth > 0 && subtreeMatches == 0)
        {
            return;
        }

        bool folderSelected = string.Equals(_selectedFolderRel, node.RelativePath, s_pathComparison);
        bool hasDirectItems = _directItemsByFolder.TryGetValue(node.RelativePath, out List<int>? directIndices) && directIndices.Count > 0;
        bool hasChildren = node.Children.Count > 0 || hasDirectItems;

        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow |
                                   ImGuiTreeNodeFlags.OpenOnDoubleClick |
                                   ImGuiTreeNodeFlags.SpanAvailWidth |
                                   ImGuiTreeNodeFlags.FramePadding;
        if (!hasChildren)
        {
            flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;
        }

        if (depth <= 1)
        {
            flags |= ImGuiTreeNodeFlags.DefaultOpen;
        }

        if (folderSelected && _selectedIndex < 0)
        {
            flags |= ImGuiTreeNodeFlags.Selected;
        }

        if (hasChildren && (hasQueryOrCat || (_scrollToSelected && IsAncestorOrSameFolder(node.RelativePath, _scrollRevealFolderRel))))
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        }

        ImGui.PushID(string.IsNullOrEmpty(node.RelativePath) ? "__onecol_root__" : $"onecol_{node.RelativePath}");
        float scale = EditorTheme.ActiveScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(MathF.Round(3f * scale), MathF.Round(2f * scale)));
        float rowH = MathF.Round(ImGui.GetFrameHeight());
        EditorUi.DrawZebraRowBackground(rowIndex, rowH, EditorPreferencesSystem.Current.AlternatingRows);
        rowIndex++;

        float rowStartX = ImGui.GetCursorScreenPos().X;
        bool open = ImGui.TreeNodeEx("###OneColDir", flags);
        ImGui.PopStyleVar();

        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        float itemH = itemMax.Y - itemMin.Y;

        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen())
        {
            _selectedFolderRel = node.RelativePath;
            _selectedIndex = -1;
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        float labelStartX = rowStartX + ImGui.GetTreeNodeToLabelSpacing();
        string countStr = subtreeMatches.ToString();
        bool countFont = EditorUi.PushFontSize(12.0f);
        Vector2 countSz = ImGui.CalcTextSize(countStr);
        float countX = itemMax.X - countSz.X - 6f;
        draw.AddText(new Vector2(MathF.Round(countX), EditorUi.CenteredTextY(itemMin.Y, itemH, countSz.Y)), EditorTheme.ColorU32(EditorTheme.TextMuted), countStr);
        EditorUi.PopFont(countFont);

        string icon = open && hasChildren ? EditorIcons.FolderOpen : EditorIcons.Folder;
        Vector2 iconSz = ImGui.CalcTextSize(icon);
        Vector4 iconCol = depth == 0 ? EditorTheme.AccentPrimary : EditorTheme.TextSecondary;
        draw.AddText(new Vector2(MathF.Round(labelStartX), EditorUi.CenteredTextY(itemMin.Y, itemH, iconSz.Y)), EditorTheme.ColorU32(iconCol), icon);

        float nameX = labelStartX + iconSz.X + MathF.Round(5f * scale);
        float maxNameW = MathF.Max(16f, countX - nameX - 6f);
        string displayName = TruncateTextWithEllipsis(node.Name, maxNameW);
        Vector2 nameSz = ImGui.CalcTextSize(displayName);
        draw.AddText(new Vector2(MathF.Round(nameX), EditorUi.CenteredTextY(itemMin.Y, itemH, nameSz.Y)), EditorTheme.ColorU32(EditorTheme.TextPrimary), displayName);

        if (hasChildren && open)
        {
            for (int c = 0; c < node.Children.Count; c++)
            {
                DrawOneColumnNode(node.Children[c], depth + 1, hasQueryOrCat, thumbnails, renderer, ref rowIndex, ref visibleCount, ref pending);
            }

            if (directIndices != null)
            {
                for (int d = 0; d < directIndices.Count; d++)
                {
                    int idx = directIndices[d];
                    ProjectAssetItem item = _items[idx];
                    if (!MatchesCategoryAndSearch(in item))
                    {
                        continue;
                    }

                    visibleCount++;
                    AssetBrowserAction rowAct = DrawOneColumnAssetRow(idx, in item, thumbnails, renderer, ref rowIndex);
                    if (rowAct.Kind != AssetBrowserActionKind.None)
                    {
                        pending = rowAct;
                    }
                }
            }

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private AssetBrowserAction DrawOneColumnAssetRow(
        int itemIndex,
        in ProjectAssetItem item,
        EditorThumbnailCache? thumbnails,
        ImGuiSdl3GpuRenderer? renderer,
        ref int rowIndex)
    {
        AssetBrowserAction pending = default;
        float scale = EditorTheme.ActiveScale;
        float rowH = MathF.Max(MathF.Round(21f * scale), ImGui.GetFrameHeight());

        ImGui.PushID(itemIndex);
        EditorUi.DrawZebraRowBackground(rowIndex, rowH, EditorPreferencesSystem.Current.AlternatingRows);
        rowIndex++;

        bool selected = _selectedIndex == itemIndex;
        float rowStartX = ImGui.GetCursorScreenPos().X;
        float availW = MathF.Max(80f, ImGui.GetContentRegionAvail().X);

        if (ImGui.Selectable("##oneColAsset", selected, ImGuiSelectableFlags.AllowDoubleClick, new Vector2(availW, rowH)))
        {
            _selectedIndex = itemIndex;
            _selectedFolderRel = item.RelativeDir;
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                pending = DefaultActionFor(item);
            }
            else if (item.Category == AssetCategory.Custom)
            {
                pending = new AssetBrowserAction(AssetBrowserActionKind.OpenCustomAsset, item);
            }
        }

        if (_scrollToSelected && selected)
        {
            ImGui.SetScrollHereY(0.5f);
        }

        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        float itemH = itemMax.Y - itemMin.Y;
        float midY = (itemMin.Y + itemMax.Y) * 0.5f;

        bool isImage = item.Category == AssetCategory.Art2D && EditorThumbnailCache.IsSupportedImageFile(item.FullPath);
        EditorThumbnailInfo thumbInfo = default;
        bool hasThumb = isImage && thumbnails != null && renderer != null && thumbnails.TryGetThumbnail(item.FullPath, renderer, out thumbInfo);

        TryBeginAssetDragDropSource(in item, hasThumb, in thumbInfo);

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
        {
            DrawAssetHoverTooltip(in item, hasThumb, in thumbInfo);
        }

        if (ImGui.BeginPopupContextItem("##oneColCtx"))
        {
            _selectedIndex = itemIndex;
            _selectedFolderRel = item.RelativeDir;
            AssetBrowserAction ctxAct = DrawItemContextMenu(in item);
            if (ctxAct.Kind != AssetBrowserActionKind.None)
            {
                pending = ctxAct;
            }

            ImGui.EndPopup();
        }

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector4 catCol = CategoryColor(item.Category);
        float rightCursorX = itemMax.X - 6f;

        // Right-aligned size readout
        bool mono = EditorUi.PushMono(11.5f);
        string sizeStr = FormatBytes(item.SizeBytes);
        Vector2 sizeSz = ImGui.CalcTextSize(sizeStr);
        rightCursorX -= sizeSz.X;
        Vector4 metaCol = selected && !EditorTheme.IsLightTheme
            ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.78f)
            : EditorTheme.TextMuted;
        draw.AddText(new Vector2(MathF.Round(rightCursorX), EditorUi.CenteredTextY(itemMin.Y, itemH, sizeSz.Y)), EditorTheme.ColorU32(metaCol), sizeStr);
        EditorUi.PopFont(mono);

        // Right-aligned compact category badge
        rightCursorX -= 8f;
        bool badgeFont = EditorUi.PushFontSize(10.5f);
        string shortTag = CategoryShortTag(item.Category);
        Vector2 tagSz = ImGui.CalcTextSize(shortTag);
        float pillW = tagSz.X + 8f;
        float pillH = MathF.Round(tagSz.Y + 2f);
        rightCursorX -= pillW;
        Vector2 pillMin = new(MathF.Round(rightCursorX), MathF.Round(midY - pillH * 0.5f));
        Vector2 pillMax = pillMin + new Vector2(pillW, pillH);
        draw.AddRectFilled(pillMin, pillMax, EditorTheme.ColorU32(catCol, EditorTheme.IsLightTheme ? 0.16f : 0.22f), 3f);
        draw.AddText(
            new Vector2(MathF.Round(pillMin.X + 4f), EditorUi.CenteredTextY(pillMin.Y, pillH, tagSz.Y)),
            EditorTheme.ColorU32(selected && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : catCol),
            shortTag);
        EditorUi.PopFont(badgeFont);

        // Left: mini thumbnail or icon + filename
        float x = rowStartX + 4f;
        if (hasThumb)
        {
            float boxSz = MathF.Min(16f * scale, rowH - 4f);
            Vector2 bMin = new(MathF.Round(x), MathF.Round(midY - boxSz * 0.5f));
            Vector2 bMax = bMin + new Vector2(boxSz, boxSz);
            EditorThumbnailCache.DrawCheckerboard(draw, bMin, bMax, cellSize: 4f);
            EditorThumbnailCache.ComputeFitRect(bMin, bMax, thumbInfo.PreviewWidth, thumbInfo.PreviewHeight, out Vector2 fMin, out Vector2 fMax);
            draw.AddImage(ImGuiSdl3GpuRenderer.MakeTextureRef(thumbInfo.TextureId), fMin, fMax);
            x += boxSz + 6f;
        }
        else
        {
            string icon = CategoryIcon(item.Category);
            Vector2 iconSz = ImGui.CalcTextSize(icon);
            draw.AddText(new Vector2(MathF.Round(x), EditorUi.CenteredTextY(itemMin.Y, itemH, iconSz.Y)), EditorTheme.ColorU32(selected && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : catCol), icon);
            x += iconSz.X + 6f;
        }

        float nameBudget = MathF.Max(20f, rightCursorX - x - 8f);
        string displayName = TruncateTextWithEllipsis(item.FileName, nameBudget);
        Vector2 nameSz = ImGui.CalcTextSize(displayName);
        Vector4 nameCol = selected
            ? (EditorTheme.IsLightTheme ? EditorTheme.TextPrimary : EditorTheme.TextOnAccent)
            : EditorTheme.TextPrimary;
        draw.AddText(new Vector2(MathF.Round(x), EditorUi.CenteredTextY(itemMin.Y, itemH, nameSz.Y)), EditorTheme.ColorU32(nameCol), displayName);

        ImGui.PopID();
        return pending;
    }

    private AssetBrowserAction DrawGridView(
        EditorThumbnailCache? thumbnails,
        ImGuiSdl3GpuRenderer? renderer,
        float thumbnailSize,
        out int visibleCount)
    {
        AssetBrowserAction pending = default;
        float scale = EditorTheme.ActiveScale;
        float availW = MathF.Max(90f, ImGui.GetContentRegionAvail().X);

        // Proportional Unity 7 card sizing:
        // - At default 84px -> ~106x70px so a full card row (preview + readable filename + metadata) fits cleanly inside 1280x720 with zero clipping!
        // - Smoothly scales up to ~156x128px at max slider 140px.
        float clampedThumb = Math.Clamp(thumbnailSize, ListModeThresholdPx + 1f, EditorPreferencesData.MaxThumbnailSize);
        float cardWUnscaled;
        float cardHUnscaled;
        if (clampedThumb <= EditorPreferencesData.DefaultThumbnailSize)
        {
            float t = (clampedThumb - ListModeThresholdPx) / (EditorPreferencesData.DefaultThumbnailSize - ListModeThresholdPx);
            cardWUnscaled = 78f + t * 28f; // 78..106
            cardHUnscaled = 58f + t * 12f; // 58..70
        }
        else
        {
            float t = (clampedThumb - EditorPreferencesData.DefaultThumbnailSize) / (EditorPreferencesData.MaxThumbnailSize - EditorPreferencesData.DefaultThumbnailSize);
            cardWUnscaled = 106f + t * 50f; // 106..156
            cardHUnscaled = 70f + t * 58f;  // 70..128
        }

        float cardW = MathF.Round(cardWUnscaled * scale);
        float cardH = MathF.Round(cardHUnscaled * scale);
        float availH = ImGui.GetContentRegionAvail().Y;
        const float MinCompactCardH = 42f;
        if (availH >= MinCompactCardH + 2f && cardH > availH - 2f)
        {
            cardH = MathF.Max(MinCompactCardH, MathF.Floor(availH - 2f));
        }

        float gap = MathF.Round(7f * scale);
        bool showMetaLine = cardHUnscaled >= 64f && cardH >= MathF.Round(66f * scale);
        float textAreaH = showMetaLine
            ? MathF.Round(29f * scale)
            : MathF.Min(MathF.Round(18f * scale), MathF.Max(14f, cardH * 0.34f));

        int cols = Math.Max(1, (int)((availW + gap) / (cardW + gap)));
        int col = 0;
        visibleCount = 0;

        float rounding = MathF.Max(3f, ImGui.GetStyle().ChildRounding);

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
                ImGui.SameLine(0f, gap);
            }

            ImGui.PushID(i);
            bool selected = _selectedIndex == i;
            Vector2 min = ImGui.GetCursorScreenPos();
            Vector2 max = min + new Vector2(cardW, cardH);
            bool clicked = ImGui.InvisibleButton("##card", new Vector2(cardW, cardH));
            bool hovered = ImGui.IsItemHovered();
            bool cardDelayHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort);

            if (_scrollToSelected && selected)
            {
                ImGui.SetScrollHereY(0.5f);
            }

            if (clicked)
            {
                _selectedIndex = i;
                if (item.Category == AssetCategory.Custom)
                {
                    pending = new AssetBrowserAction(AssetBrowserActionKind.OpenCustomAsset, item);
                }
            }

            if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                _selectedIndex = i;
                pending = DefaultActionFor(item);
            }

            bool hasThumb = false;
            EditorThumbnailInfo thumbInfo = default;
            if (item.Category == AssetCategory.Art2D &&
                thumbnails != null &&
                renderer != null &&
                EditorThumbnailCache.IsSupportedImageFile(item.FullPath))
            {
                hasThumb = thumbnails.TryGetThumbnail(item.FullPath, renderer, out thumbInfo);
            }

            TryBeginAssetDragDropSource(in item, hasThumb, in thumbInfo);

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
                ? EditorTheme.SelectionBg
                : (hovered ? EditorTheme.BgCardHover : EditorTheme.BgCard);
            Vector4 borderCol = selected
                ? EditorTheme.FocusBorder
                : (hovered ? new Vector4(catCol.X, catCol.Y, catCol.Z, 0.72f) : EditorTheme.BorderSubtle);

            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(min, max, EditorTheme.ColorU32(cardBg), rounding);
            draw.AddRect(min, max, EditorTheme.ColorU32(borderCol), rounding, ImDrawFlags.None, selected ? 1.5f : 1f);

            // Crisp top category accent bar
            draw.AddRectFilled(
                new Vector2(min.X + 1f, min.Y + 1f),
                new Vector2(max.X - 1f, min.Y + 3.5f),
                EditorTheme.ColorU32(catCol, 0.90f),
                rounding,
                ImDrawFlags.RoundCornersTop);

            float previewTop = min.Y + 5f;
            float previewBottom = MathF.Max(previewTop + 16f, max.Y - textAreaH - 2f);
            float previewH = previewBottom - previewTop;

            if (hasThumb)
            {
                Vector2 boxMin = new(min.X + 5f, previewTop);
                Vector2 boxMax = new(max.X - 5f, previewBottom);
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
                // Centered category icon scaled proportionally to preview height
                string icon = CategoryIcon(item.Category);
                float iconFontPx = Math.Clamp(previewH * 0.56f, 16f, 34f);
                bool bigIcon = EditorUi.PushFontSize(iconFontPx);
                Vector2 iconSz = ImGui.CalcTextSize(icon);
                Vector4 iconCol = selected ? EditorTheme.TextOnAccent : catCol;
                draw.AddText(
                    new Vector2(min.X + (cardW - iconSz.X) * 0.5f, previewTop + (previewH - iconSz.Y) * 0.5f),
                    EditorTheme.ColorU32(iconCol),
                    icon);
                EditorUi.PopFont(bigIcon);

                // Compact category micro-tag top-right
                bool microFont = EditorUi.PushFontSize(9.5f);
                string shortTag = CategoryShortTag(item.Category);
                Vector2 tagSz = ImGui.CalcTextSize(shortTag);
                Vector4 tagCol = selected
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.78f)
                    : EditorTheme.TextMuted;
                draw.AddText(
                    new Vector2(max.X - tagSz.X - 5f, previewTop + 1f),
                    EditorTheme.ColorU32(tagCol),
                    shortTag);
                EditorUi.PopFont(microFont);
            }

            // Readable ellipsized filename & optional metadata line at card bottom
            Vector4 nameColor = selected ? EditorTheme.TextOnAccent : EditorTheme.TextPrimary;
            Vector4 metaColor = selected
                ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.78f)
                : EditorTheme.TextMuted;

            float textTop = previewBottom + 2f;
            float maxTextW = MathF.Max(20f, cardW - 10f);
            bool labelFont = EditorUi.PushFontSize(11.5f);
            string displayName = TruncateTextWithEllipsis(item.FileName, maxTextW);
            Vector2 nameSz = ImGui.CalcTextSize(displayName);
            float nameX = min.X + (cardW - nameSz.X) * 0.5f;
            draw.AddText(new Vector2(nameX, textTop), EditorTheme.ColorU32(nameColor), displayName);
            EditorUi.PopFont(labelFont);

            if (showMetaLine)
            {
                bool metaFont = EditorUi.PushFontSize(10.5f);
                string metaStr = hasThumb
                    ? $"{thumbInfo.SourceWidth}×{thumbInfo.SourceHeight}"
                    : FormatBytes(item.SizeBytes);
                string clippedMeta = TruncateTextWithEllipsis(metaStr, maxTextW);
                Vector2 szDim = ImGui.CalcTextSize(clippedMeta);
                draw.AddText(
                    new Vector2(min.X + (cardW - szDim.X) * 0.5f, textTop + nameSz.Y + 1f),
                    EditorTheme.ColorU32(metaColor),
                    clippedMeta);
                EditorUi.PopFont(metaFont);
            }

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
            EditorUi.DrawWrappedEmptyState(
                EditorIcons.FolderOpen,
                "No content folders found",
                "Expected canonical 'assets/' or 'raw_assets/' content folders in this project.");
        }
        else if (_items.Count == 0)
        {
            EditorUi.DrawWrappedEmptyState(
                EditorIcons.FolderOpen,
                "No project assets yet",
                "Place scenes, UI, VFX, and looks in 'assets/' and raw art or 3D models in 'raw_assets/<bundle>/'.");
        }
        else
        {
            EditorUi.DrawWrappedEmptyState(
                EditorIcons.Search,
                "No matching assets",
                "Try clearing the search query, switching the category filter back to All, or selecting another folder.");
        }
    }

    private AssetBrowserAction DrawListView(
        EditorThumbnailCache? thumbnails,
        ImGuiSdl3GpuRenderer? renderer,
        out int visibleCount)
    {
        AssetBrowserAction pending = default;
        visibleCount = 0;
        float scale = EditorTheme.ActiveScale;
        float availW = MathF.Max(140f, ImGui.GetContentRegionAvail().X);
        bool showFolderCol = availW >= 340f * scale;
        int colCount = showFolderCol ? 4 : 3;

        ImGuiTableFlags tableFlags = ImGuiTableFlags.BordersInnerV |
                                     ImGuiTableFlags.Resizable |
                                     ImGuiTableFlags.NoSavedSettings |
                                     ImGuiTableFlags.ScrollY;
        if (EditorPreferencesSystem.Current.AlternatingRows)
        {
            tableFlags |= ImGuiTableFlags.RowBg;
        }

        if (ImGui.BeginTable("AssetBrowserTable", colCount, tableFlags))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch, 1.35f);
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, MathF.Round(58f * scale));
            if (showFolderCol)
            {
                ImGui.TableSetupColumn("Folder", ImGuiTableColumnFlags.WidthStretch, 1.0f);
            }

            ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, MathF.Round(66f * scale));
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
                bool selected = _selectedIndex == i;
                Vector4 catCol = CategoryColor(item.Category);

                // Col 0: Type icon/thumbnail + filename (full-row selectable)
                ImGui.TableSetColumnIndex(0);
                float rowH = MathF.Max(MathF.Round(20f * scale), ImGui.GetFrameHeight());
                float cellStartX = ImGui.GetCursorScreenPos().X;
                if (ImGui.Selectable("##listRow", selected, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowDoubleClick, new Vector2(0f, rowH)))
                {
                    _selectedIndex = i;
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    {
                        pending = DefaultActionFor(item);
                    }
                    else if (item.Category == AssetCategory.Custom)
                    {
                        pending = new AssetBrowserAction(AssetBrowserActionKind.OpenCustomAsset, item);
                    }
                }

                if (_scrollToSelected && selected)
                {
                    ImGui.SetScrollHereY(0.5f);
                }

                Vector2 rowMin = ImGui.GetItemRectMin();
                Vector2 rowMax = ImGui.GetItemRectMax();
                float itemH = rowMax.Y - rowMin.Y;
                float midY = (rowMin.Y + rowMax.Y) * 0.5f;

                TryBeginAssetDragDropSource(in item, hasThumb, in thumbInfo);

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

                ImDrawListPtr draw = ImGui.GetWindowDrawList();
                float x = cellStartX + 2f;
                float col0Right = cellStartX + ImGui.GetColumnWidth() - 4f;
                if (hasThumb)
                {
                    float boxSz = MathF.Min(16f * scale, rowH - 4f);
                    Vector2 p = new(MathF.Round(x), MathF.Round(midY - boxSz * 0.5f));
                    Vector2 boxMax = p + new Vector2(boxSz, boxSz);
                    EditorThumbnailCache.DrawCheckerboard(draw, p, boxMax, cellSize: 4f);
                    EditorThumbnailCache.ComputeFitRect(p, boxMax, thumbInfo.PreviewWidth, thumbInfo.PreviewHeight, out Vector2 fMin, out Vector2 fMax);
                    draw.AddImage(ImGuiSdl3GpuRenderer.MakeTextureRef(thumbInfo.TextureId), fMin, fMax);
                    x += boxSz + 6f;
                }
                else
                {
                    string icon = CategoryIcon(item.Category);
                    Vector2 icSz = ImGui.CalcTextSize(icon);
                    draw.AddText(
                        new Vector2(MathF.Round(x), EditorUi.CenteredTextY(rowMin.Y, itemH, icSz.Y)),
                        EditorTheme.ColorU32(selected && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : catCol),
                        icon);
                    x += icSz.X + 6f;
                }

                float nameBudget = MathF.Max(20f, col0Right - x);
                string clippedName = TruncateTextWithEllipsis(item.FileName, nameBudget);
                Vector2 nameSz = ImGui.CalcTextSize(clippedName);
                Vector4 nameCol = selected
                    ? (EditorTheme.IsLightTheme ? EditorTheme.TextPrimary : EditorTheme.TextOnAccent)
                    : EditorTheme.TextPrimary;
                draw.AddText(new Vector2(MathF.Round(x), EditorUi.CenteredTextY(rowMin.Y, itemH, nameSz.Y)), EditorTheme.ColorU32(nameCol), clippedName);

                // Col 1: Compact category badge pill
                ImGui.TableSetColumnIndex(1);
                Vector2 badgeCellMin = ImGui.GetCursorScreenPos();
                bool badgeFont = EditorUi.PushFontSize(10.5f);
                string shortTag = CategoryShortTag(item.Category);
                Vector2 tagSz = ImGui.CalcTextSize(shortTag);
                float pillW = tagSz.X + 8f;
                float pillH = MathF.Round(tagSz.Y + 2f);
                Vector2 pillMin = new(MathF.Round(badgeCellMin.X + 2f), MathF.Round(midY - pillH * 0.5f));
                Vector2 pillMax = pillMin + new Vector2(pillW, pillH);
                draw.AddRectFilled(pillMin, pillMax, EditorTheme.ColorU32(catCol, EditorTheme.IsLightTheme ? 0.16f : 0.22f), 3f);
                draw.AddText(
                    new Vector2(MathF.Round(pillMin.X + 4f), EditorUi.CenteredTextY(pillMin.Y, pillH, tagSz.Y)),
                    EditorTheme.ColorU32(selected && !EditorTheme.IsLightTheme ? EditorTheme.TextOnAccent : catCol),
                    shortTag);
                EditorUi.PopFont(badgeFont);

                // Col 2 (optional): Relative folder path
                if (showFolderCol)
                {
                    ImGui.TableSetColumnIndex(2);
                    Vector2 dirPos = ImGui.GetCursorScreenPos();
                    float dirBudget = MathF.Max(20f, ImGui.GetColumnWidth() - 6f);
                    string dirText = string.IsNullOrEmpty(item.RelativeDir) ? "/" : item.RelativeDir;
                    string clippedDir = TruncateTextWithEllipsis(dirText, dirBudget);
                    Vector2 dirSz = ImGui.CalcTextSize(clippedDir);
                    Vector4 dirCol = selected && !EditorTheme.IsLightTheme
                        ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.80f)
                        : EditorTheme.TextMuted;
                    draw.AddText(new Vector2(MathF.Round(dirPos.X), EditorUi.CenteredTextY(rowMin.Y, itemH, dirSz.Y)), EditorTheme.ColorU32(dirCol), clippedDir);
                }

                // Last Col: Monospace size metadata
                ImGui.TableSetColumnIndex(showFolderCol ? 3 : 2);
                bool mono = EditorUi.PushMono(11.5f);
                Vector2 szPos = ImGui.GetCursorScreenPos();
                string sizeStr = FormatBytes(item.SizeBytes);
                Vector2 sizeSz = ImGui.CalcTextSize(sizeStr);
                Vector4 szCol = selected && !EditorTheme.IsLightTheme
                    ? new Vector4(EditorTheme.TextOnAccent.X, EditorTheme.TextOnAccent.Y, EditorTheme.TextOnAccent.Z, 0.80f)
                    : EditorTheme.TextMuted;
                draw.AddText(new Vector2(MathF.Round(szPos.X), EditorUi.CenteredTextY(rowMin.Y, itemH, sizeSz.Y)), EditorTheme.ColorU32(szCol), sizeStr);
                EditorUi.PopFont(mono);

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

    private static void TryBeginAssetDragDropSource(in ProjectAssetItem item, bool hasThumb, in EditorThumbnailInfo thumbInfo)
    {
        if (string.IsNullOrWhiteSpace(item.RelativePath))
        {
            return;
        }

        if (!ImGui.BeginDragDropSource(ImGuiDragDropFlags.None))
        {
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(item.RelativePath.Length);
        if (maxBytes <= 1024)
        {
            byte* stackBuf = stackalloc byte[1024];
            int written = Encoding.UTF8.GetBytes(item.RelativePath.AsSpan(), new Span<byte>(stackBuf, 1024));
            ImGui.SetDragDropPayload(DragDropPayloadType, stackBuf, (nuint)written);
        }
        else
        {
            byte[] heapBuf = Encoding.UTF8.GetBytes(item.RelativePath);
            fixed (byte* heapPtr = heapBuf)
            {
                ImGui.SetDragDropPayload(DragDropPayloadType, heapPtr, (nuint)heapBuf.Length);
            }
        }

        if (hasThumb)
        {
            Vector2 boxMin = ImGui.GetCursorScreenPos();
            Vector2 boxMax = boxMin + new Vector2(28f, 28f);
            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            EditorThumbnailCache.DrawCheckerboard(draw, boxMin, boxMax, cellSize: 4f);
            EditorThumbnailCache.ComputeFitRect(boxMin + new Vector2(1f, 1f), boxMax - new Vector2(1f, 1f), thumbInfo.PreviewWidth, thumbInfo.PreviewHeight, out Vector2 fMin, out Vector2 fMax);
            draw.AddImage(ImGuiSdl3GpuRenderer.MakeTextureRef(thumbInfo.TextureId), fMin, fMax);
            ImGui.Dummy(new Vector2(28f, 28f));
            ImGui.SameLine(0f, 8f);
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Text, CategoryColor(item.Category));
            ImGui.TextUnformatted(CategoryIcon(item.Category));
            ImGui.PopStyleColor();
            ImGui.SameLine(0f, 6f);
        }

        ImGui.BeginGroup();
        bool bold = EditorUi.PushSemiBold(12.5f);
        ImGui.TextUnformatted(item.FileName);
        EditorUi.PopFont(bold);
        ImGuiFieldHelpers.TextDisabledUnformatted(item.RelativePath);
        ImGui.EndGroup();

        ImGui.EndDragDropSource();
    }

    private AssetBrowserAction DrawItemContextMenu(in ProjectAssetItem item)
    {
        AssetBrowserAction act = default;
        bool drewBuiltInItems = false;

        if (item.Category is AssetCategory.Levels or AssetCategory.Vfx or AssetCategory.Look or AssetCategory.Ui)
        {
            drewBuiltInItems = true;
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
            drewBuiltInItems = true;
            if (ImGui.MenuItem(EditorIcons.Map + " Import Tilemap to Level"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.ImportTilemap, item);
            }
        }
        else if (item.Category is AssetCategory.Models3D or AssetCategory.Art2D)
        {
            drewBuiltInItems = true;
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
            drewBuiltInItems = true;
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
            drewBuiltInItems = true;
            if (ImGui.MenuItem(EditorIcons.LayoutTemplate + " Assign Shader to Selected UI Node"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.AssignToUi, item);
            }

            ImGuiFieldHelpers.TextDisabledUnformatted($"Shader key: {item.CanonicalKey}");
            ImGuiFieldHelpers.TextDisabledUnformatted("Also selectable in VFX, Post-FX & UI Inspectors");
        }
        else if (item.Category == AssetCategory.Custom)
        {
            drewBuiltInItems = true;
            if (ImGui.MenuItem(EditorIcons.FileJson + " Open in Inspector"))
            {
                act = new AssetBrowserAction(AssetBrowserActionKind.OpenCustomAsset, item);
            }
        }

        bool drewPluginItems = false;
        if (_pluginHost != null)
        {
            _pluginHost.CollectAssetContextActions(item.RelativePath, _pluginContextScratch, _console);
            if (_pluginContextScratch.Count > 0)
            {
                if (drewBuiltInItems)
                {
                    ImGui.Separator();
                }

                for (int i = 0; i < _pluginContextScratch.Count; i++)
                {
                    EditorPluginAssetContextActionInfo ctxInfo = _pluginContextScratch[i];
                    string menuLabel = ImGuiFieldHelpers.AppendId($"{EditorIcons.Zap} {ctxInfo.Label}", $"###PluginCtx_{ctxInfo.Id}");
                    if (ImGui.MenuItem(menuLabel))
                    {
                        act = new AssetBrowserAction(AssetBrowserActionKind.PluginContextAction, item, ctxInfo.Id);
                    }
                }

                drewPluginItems = true;
            }
        }

        if (!drewBuiltInItems && !drewPluginItems)
        {
            ImGuiFieldHelpers.TextDisabledUnformatted("No actions available");
        }

        return act;
    }

    private bool MatchesCategoryAndSearch(in ProjectAssetItem item)
    {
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

    private bool MatchesFolderScope(in ProjectAssetItem item)
    {
        if (!string.IsNullOrEmpty(_selectedFolderRel))
        {
            if (_includeSubfolders)
            {
                bool exact = string.Equals(item.RelativeDir, _selectedFolderRel, s_pathComparison);
                bool under = item.RelativeDir.Length > _selectedFolderRel.Length &&
                             item.RelativeDir.StartsWith(_selectedFolderRel, s_pathComparison) &&
                             item.RelativeDir[_selectedFolderRel.Length] == '/';
                return exact || under;
            }

            return string.Equals(item.RelativeDir, _selectedFolderRel, s_pathComparison);
        }

        return _includeSubfolders || string.IsNullOrEmpty(item.RelativeDir);
    }

    private bool MatchesFilter(in ProjectAssetItem item)
    {
        return MatchesFolderScope(in item) && MatchesCategoryAndSearch(in item);
    }

    private int CountItemsInFolderScope(bool respectFolder)
    {
        if (!respectFolder)
        {
            return _items.Count;
        }

        int count = 0;
        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem item = _items[i];
            if (MatchesFolderScope(in item))
            {
                count++;
            }
        }

        return count;
    }

    private int CountItemsInCategory(AssetCategory category, bool respectFolder)
    {
        int count = 0;
        for (int i = 0; i < _items.Count; i++)
        {
            ProjectAssetItem item = _items[i];
            if (respectFolder && !MatchesFolderScope(in item))
            {
                continue;
            }

            if (category == AssetCategory.All || item.Category == category)
            {
                count++;
            }
        }

        return count;
    }

    private int CountMatchingItemsInSubtree(AssetFolderNode node)
    {
        int count = 0;
        if (_directItemsByFolder.TryGetValue(node.RelativePath, out List<int>? direct))
        {
            for (int i = 0; i < direct.Count; i++)
            {
                ProjectAssetItem item = _items[direct[i]];
                if (MatchesCategoryAndSearch(in item))
                {
                    count++;
                }
            }
        }

        for (int c = 0; c < node.Children.Count; c++)
        {
            count += CountMatchingItemsInSubtree(node.Children[c]);
        }

        return count;
    }

    private static bool IsAncestorOrSameFolder(string candidateRel, string targetRel)
    {
        if (string.IsNullOrEmpty(candidateRel))
        {
            return true;
        }

        if (string.IsNullOrEmpty(targetRel))
        {
            return false;
        }

        if (string.Equals(candidateRel, targetRel, s_pathComparison))
        {
            return true;
        }

        return targetRel.Length > candidateRel.Length &&
               targetRel.StartsWith(candidateRel, s_pathComparison) &&
               targetRel[candidateRel.Length] == '/';
    }

    private static string TruncateTextWithEllipsis(string text, float maxWidth)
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

    private void RebuildFolderTree()
    {
        _rootFolder.Children.Clear();
        _rootFolder.DirectAssetCount = 0;
        _rootFolder.RecursiveAssetCount = 0;
        _directItemsByFolder.Clear();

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
            if (!_directItemsByFolder.TryGetValue(item.RelativeDir, out List<int>? directList))
            {
                directList = new List<int>(8);
                _directItemsByFolder[item.RelativeDir] = directList;
            }

            directList.Add(i);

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
        AssetCategory.Custom =>
            new AssetBrowserAction(AssetBrowserActionKind.OpenCustomAsset, item),
        _ => default,
    };

    private bool TryClassifyWithExtensions(string file, out AssetCategory category)
    {
        if (TryClassify(file, out category))
        {
            return true;
        }

        string fileName = Path.GetFileName(file);
        if (EditorSchemaRegistry.IsSchemaFilePath(fileName) ||
            string.Equals(fileName, "pack.json", StringComparison.OrdinalIgnoreCase))
        {
            category = AssetCategory.All;
            return false;
        }

        if ((_pluginHost != null && _pluginHost.HasAssetEditor(fileName)) ||
            (_schemaRegistry != null && _schemaRegistry.TryFindAssetSchema(fileName, out _)))
        {
            category = AssetCategory.Custom;
            return true;
        }

        category = AssetCategory.All;
        return false;
    }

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
                if (TryClassifyWithExtensions(file, out AssetCategory cat))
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

    private static string CategoryShortLabel(AssetCategory cat) => cat switch
    {
        AssetCategory.Levels => "Scenes",
        AssetCategory.Vfx => "VFX",
        AssetCategory.Look => "Looks",
        AssetCategory.Ui => "UI",
        AssetCategory.Models3D => "Models",
        AssetCategory.Art2D => "Textures",
        AssetCategory.Tilemaps => "Tiles",
        AssetCategory.Fonts => "Fonts",
        AssetCategory.Shaders => "Shaders",
        AssetCategory.Custom => "Custom",
        _ => "All",
    };

    private static string CategoryDropdownLabel(AssetCategory cat) => cat switch
    {
        AssetCategory.Levels => "Scenes / Levels",
        AssetCategory.Vfx => "VFX Presets",
        AssetCategory.Look => "Look Presets",
        AssetCategory.Ui => "UI Layouts",
        AssetCategory.Models3D => "3D Models",
        AssetCategory.Art2D => "2D Art & Textures",
        AssetCategory.Tilemaps => "Tilemaps",
        AssetCategory.Fonts => "Fonts",
        AssetCategory.Shaders => "Shaders",
        AssetCategory.Custom => "Custom Data Assets",
        _ => "All Assets",
    };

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
        AssetCategory.Custom => "DATA",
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
        AssetCategory.Custom => EditorIcons.FileJson,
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
        AssetCategory.Custom => EditorTheme.KindMarker,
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
