using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BringEngine.Assets;
using BringEngine.Assets.Compression;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Gltf;
using BringEngine.Assets.Packing;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Animation;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.World;
using SDL3;
using StbImageSharp;

namespace BringEditor.Core;

public enum ProjectIndexedAssetKind : byte
{
    None = 0,
    Sprite = 1,
    GltfModel = 2,
    Font = 3,
    Rig2D = 4,
}

public readonly struct IndexedProjectAsset
{
    public readonly string CanonicalKey;
    public readonly string BundleName;
    public readonly string BundleRelativePath;
    public readonly string ProjectRelativePath;
    public readonly string FullPath;
    public readonly ProjectIndexedAssetKind Kind;
    public readonly bool OptOutAtlas;
    public readonly bool Nearest;
    public readonly bool ClampEdge;
    public readonly Vec4 SliceBorders;
    public readonly Vec2 Pivot;
    public readonly bool HasPivot;
    public readonly float FontPixelSize;
    public readonly int FontAtlasSize;
    public readonly int FontSdfPadding;

    public IndexedProjectAsset(
        string canonicalKey,
        string bundleName,
        string bundleRelativePath,
        string projectRelativePath,
        string fullPath,
        ProjectIndexedAssetKind kind,
        bool optOutAtlas = false,
        bool nearest = false,
        bool clampEdge = true,
        Vec4 sliceBorders = default,
        Vec2 pivot = default,
        bool hasPivot = false,
        float fontPixelSize = 64f,
        int fontAtlasSize = 1024,
        int fontSdfPadding = 8)
    {
        CanonicalKey = canonicalKey;
        BundleName = bundleName;
        BundleRelativePath = bundleRelativePath;
        ProjectRelativePath = projectRelativePath;
        FullPath = fullPath;
        Kind = kind;
        OptOutAtlas = optOutAtlas;
        Nearest = optOutAtlas && nearest;
        ClampEdge = !optOutAtlas || clampEdge;
        SliceBorders = optOutAtlas ? Vec4.Zero : sliceBorders;
        Pivot = (!optOutAtlas && hasPivot) ? pivot : new Vec2(0.5f, 0.5f);
        HasPivot = !optOutAtlas && hasPivot;
        FontPixelSize = fontPixelSize;
        FontAtlasSize = fontAtlasSize;
        FontSdfPadding = fontSdfPadding;
    }

    public bool HasSliceBorders =>
        !OptOutAtlas && (SliceBorders.X > 0f || SliceBorders.Y > 0f || SliceBorders.Z > 0f || SliceBorders.W > 0f);
}

public sealed class ProjectAssetIndex
{
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    public string ProjectRoot = string.Empty;

    // Canonical runtime keys are case-sensitive (exact match with StringId.Hash / .bpack runtime lookup).
    public readonly Dictionary<string, IndexedProjectAsset> SpritesByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<ulong, IndexedProjectAsset> SpritesByKeyHash = new();
    public readonly Dictionary<string, IndexedProjectAsset> GltfsByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<string, IndexedProjectAsset> FontsByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<string, IndexedProjectAsset> RigsByKey = new(StringComparer.Ordinal);

    // Project-relative & absolute file path maps for legacy raw_assets/... fallback and AssetBrowser lookup.
    public readonly Dictionary<string, IndexedProjectAsset> ByProjectRelPath = new(s_pathComparer);
    public readonly Dictionary<string, IndexedProjectAsset> ByFullPath = new(s_pathComparer);

    // Full paths (with trailing separator) of indexed raw_assets/<bundle>/ directories.
    public readonly List<string> IndexedBundleRoots = new();

    // Compiled bundles/<bundle>.bpack files whose raw_assets/<bundle>/ source directory is absent.
    public readonly List<string> FallbackBpackPaths = new();

    // Cross-bundle duplicate canonical key diagnostics collected during index refresh.
    public readonly List<string> DuplicateKeyWarnings = new();

    public void Clear()
    {
        ProjectRoot = string.Empty;
        SpritesByKey.Clear();
        SpritesByKeyHash.Clear();
        GltfsByKey.Clear();
        FontsByKey.Clear();
        RigsByKey.Clear();
        ByProjectRelPath.Clear();
        ByFullPath.Clear();
        IndexedBundleRoots.Clear();
        FallbackBpackPaths.Clear();
        DuplicateKeyWarnings.Clear();
    }
}

/// <summary>
/// Shared procedural preview assets (checker floor, radial particle glow, SDF font, primitive PBR glTF meshes)
/// plus event-driven indexed on-demand loaders for project <c>raw_assets/&lt;bundle&gt;/</c> + <c>pack.json</c>
/// (with raw-absent <c>bundles/*.bpack</c> fallback and legacy <c>raw_assets/...</c> compatibility).
/// </summary>
public sealed unsafe class PreviewStageAssets
{
    public const string PreviewBoxAsset = "__preview_box__";
    public const string PreviewCrystalAsset = "__preview_crystal__";
    public const string PreviewSphereAsset = "__preview_sphere__";
    public const string PreviewPillarAsset = "__preview_pillar__";
    public const string CheckerFloorAsset = "__preview_floor__";
    public const string GlowTextureName = "__editor_glow__";
    public const string WhiteTextureName = "__editor_white__";
    public const string CheckerTextureName = "__editor_checker__";
    public const string DefaultFontName = "__editor_font__";

    public static bool IsBuiltInModelKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        return string.Equals(key, PreviewBoxAsset, StringComparison.Ordinal) ||
               string.Equals(key, PreviewCrystalAsset, StringComparison.Ordinal) ||
               string.Equals(key, PreviewSphereAsset, StringComparison.Ordinal) ||
               string.Equals(key, PreviewPillarAsset, StringComparison.Ordinal);
    }

    public static bool IsBuiltInTextureKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        return string.Equals(key, GlowTextureName, StringComparison.Ordinal) ||
               string.Equals(key, WhiteTextureName, StringComparison.Ordinal) ||
               string.Equals(key, CheckerTextureName, StringComparison.Ordinal);
    }

    public static bool IsBuiltInFontKey(string? key)
    {
        return !string.IsNullOrEmpty(key) &&
               string.Equals(key, DefaultFontName, StringComparison.Ordinal);
    }

    public static readonly string[] BuiltInUiShaderKeys =
    {
        BuiltInUiShaders.RoundedPanel,
        BuiltInUiShaders.Sheen,
        BuiltInUiShaders.RadialFill,
        BuiltInUiShaders.Gradient,
    };

    public static bool IsBuiltInUiShaderKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        return string.Equals(key, BuiltInUiShaders.RoundedPanel, StringComparison.Ordinal) ||
               string.Equals(key, BuiltInUiShaders.Sheen, StringComparison.Ordinal) ||
               string.Equals(key, BuiltInUiShaders.RadialFill, StringComparison.Ordinal) ||
               string.Equals(key, BuiltInUiShaders.Gradient, StringComparison.Ordinal);
    }

    private const nuint DefaultProjectArenaBytes = 8u * 1024u * 1024u;
    private const int MaxIndexScanDepth = 10;
    private const int MaxIndexedFilesPerBundle = 8192;
    private const int ShaderLayoutCount = 4; // Mesh3D=0, InstancedQuad=1, Rig2DMesh=2, FullscreenPostFx=3
    private const int MinReservedGpuSlotsForTier2 = 8;
    private const int MinReservedAssetShaderSlotsForTier2 = 8;

    private static readonly StringComparison s_pathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    private static readonly JsonDocumentOptions s_jsonDocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly string[] s_ignoredSubdirs = { "bin", "obj", ".git", ".vs", "dist", "node_modules" };

    private struct PackSpriteMeta
    {
        public string RelativePath;
        public string Name;
        public Vec4 SliceBorders;
        public Vec2 Pivot;
        public bool HasPivot;
        public bool OptOutAtlas;
        public bool Nearest;
        public bool ClampEdge;
    }

    private struct PackFontMeta
    {
        public string RelativePath;
        public string Name;
        public float PixelSize;
        public int AtlasSize;
        public int SdfPadding;
    }

    private readonly struct RegisteredRegionRecord
    {
        public readonly int SlotIndex;
        public readonly string Key;
        public readonly string FullPath;

        public RegisteredRegionRecord(int slotIndex, string key, string fullPath)
        {
            SlotIndex = slotIndex;
            Key = key;
            FullPath = fullPath;
        }
    }

    private readonly struct LoadedFileStamp
    {
        public readonly long Length;
        public readonly long LastWriteTicksUtc;

        public LoadedFileStamp(long length, long lastWriteTicksUtc)
        {
            Length = length;
            LastWriteTicksUtc = lastWriteTicksUtc;
        }
    }

    private readonly struct RegisteredProjectShaderRecord
    {
        public readonly StringId KeyHash;
        public readonly ShaderHandle Handle;
        public readonly string CanonicalFile;
        public readonly ShaderVertexLayout Layout;
        public readonly bool IsPrimary;

        public RegisteredProjectShaderRecord(
            StringId keyHash,
            ShaderHandle handle,
            string canonicalFile,
            ShaderVertexLayout layout,
            bool isPrimary)
        {
            KeyHash = keyHash;
            Handle = handle;
            CanonicalFile = canonicalFile;
            Layout = layout;
            IsPrimary = isPrimary;
        }
    }

    private readonly struct GpuShaderAliasRecord
    {
        public readonly int SlotIndex;
        public readonly StringId KeyHash;
        public readonly bool IsPrimary;

        public GpuShaderAliasRecord(int slotIndex, StringId keyHash, bool isPrimary)
        {
            SlotIndex = slotIndex;
            KeyHash = keyHash;
            IsPrimary = isPrimary;
        }
    }

    private sealed class CompiledProjectShaderEntry
    {
        public readonly ShaderHandle Handle;
        public readonly string CanonicalFile;
        public readonly ShaderVertexLayout Layout;
        public readonly string PrimaryName;
        public readonly StringId PrimaryKeyHash;
        public readonly LoadedFileStamp FileStamp;
        public readonly List<GpuShaderAliasRecord> GpuAliasSlots = new(8);
        public readonly List<RegisteredProjectShaderRecord> AssetKeys = new(8);

        public CompiledProjectShaderEntry(
            ShaderHandle handle,
            string canonicalFile,
            ShaderVertexLayout layout,
            string primaryName,
            StringId primaryKeyHash,
            LoadedFileStamp fileStamp)
        {
            Handle = handle;
            CanonicalFile = canonicalFile;
            Layout = layout;
            PrimaryName = primaryName;
            PrimaryKeyHash = primaryKeyHash;
            FileStamp = fileStamp;
        }
    }

    private readonly struct FailedShaderEntry
    {
        public readonly string CanonicalFile;
        public readonly LoadedFileStamp FileStamp;
        public readonly bool HasFileStamp;
        public readonly string ErrorMessage;

        public FailedShaderEntry(
            string canonicalFile,
            LoadedFileStamp fileStamp,
            bool hasFileStamp,
            string errorMessage)
        {
            CanonicalFile = canonicalFile;
            FileStamp = fileStamp;
            HasFileStamp = hasFileStamp;
            ErrorMessage = errorMessage;
        }
    }

    private readonly struct ShaderRegistrationCandidate
    {
        public readonly string Key;
        public readonly bool IsPrimary;

        public ShaderRegistrationCandidate(string key, bool isPrimary)
        {
            Key = key;
            IsPrimary = isPrimary;
        }
    }

    private static Dictionary<string, T>[] CreateShaderFileDictionaries<T>()
    {
        var arr = new Dictionary<string, T>[ShaderLayoutCount];
        for (int i = 0; i < ShaderLayoutCount; i++)
        {
            arr[i] = new Dictionary<string, T>(s_pathComparer);
        }

        return arr;
    }

    private static Dictionary<string, T>[] CreateShaderKeyDictionaries<T>()
    {
        var arr = new Dictionary<string, T>[ShaderLayoutCount];
        for (int i = 0; i < ShaderLayoutCount; i++)
        {
            arr[i] = new Dictionary<string, T>(StringComparer.Ordinal);
        }

        return arr;
    }

    public BundleId PreviewBundle;
    public BundleId ProjectBundle;
    public TextureHandle WhiteTexture;
    public TextureHandle CheckerTexture;
    public TextureHandle RadialGlowTexture;
    public FontHandle DefaultFont;
    public GltfHandle BoxGltf;
    public GltfHandle CrystalGltf;
    public GltfHandle SphereGltf;
    public GltfHandle PillarGltf;
    public MeshHandle FloorMesh;
    public MaterialHandle FloorMaterial;

    private readonly ProjectAssetIndex _projectIndex = new();
    private readonly HashSet<string> _loadedAssetKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedAssetKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedFilePaths = new(s_pathComparer);
    private readonly Dictionary<string, TextureHandle> _loadedRegionTexturesByFile = new(s_pathComparer);
    private readonly List<RegisteredRegionRecord> _registeredProjectRegions = new(32);
    private readonly HashSet<string> _loadedBpackPaths = new(s_pathComparer);
    private readonly Dictionary<string, LoadedFileStamp> _loadedFileStamps = new(s_pathComparer);

    private GpuContext* _gpu;
    private readonly Dictionary<string, CompiledProjectShaderEntry>[] _compiledProjectShadersByFile = CreateShaderFileDictionaries<CompiledProjectShaderEntry>();
    private readonly List<RegisteredProjectShaderRecord> _registeredProjectShaders = new(32);
    private readonly HashSet<ulong> _pendingUnregisterShaderKeys = new();
    private readonly Dictionary<string, FailedShaderEntry>[] _failedShadersByKey = CreateShaderKeyDictionaries<FailedShaderEntry>();
    private readonly Dictionary<string, FailedShaderEntry>[] _failedShadersByFile = CreateShaderFileDictionaries<FailedShaderEntry>();

    private LinearArena[] _projectArenas = Array.Empty<LinearArena>();
    private int _projectArenaCount;
    private string _indexedProjectRoot = string.Empty;
    private string _loadedAssetsProjectRoot = string.Empty;
    private int _indexRevision;
    private int _loggedWarningsRevision = -1;

    public int IndexRevision => _indexRevision;

    public string IndexedProjectRoot => _indexedProjectRoot;

    public ProjectAssetIndex ProjectIndex => _projectIndex;

    public IReadOnlyList<string> LastIndexWarnings => _projectIndex.DuplicateKeyWarnings;

    public bool HasAttachedGpu => _gpu != null && _gpu->Initialized != 0 && _gpu->Device != nint.Zero;

    public GpuContext* AttachedGpu => _gpu;

    public int CompiledProjectShaderCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < ShaderLayoutCount; i++)
            {
                count += _compiledProjectShadersByFile[i].Count;
            }

            return count;
        }
    }

    internal bool HasFailedAssets => _failedAssetKeys.Count > 0;

    internal bool HasFailedShaders
    {
        get
        {
            for (int i = 0; i < ShaderLayoutCount; i++)
            {
                if (_failedShadersByKey[i].Count > 0 || _failedShadersByFile[i].Count > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal bool ContainsLoadedFile(string fullPath)
    {
        return _loadedFileStamps.Count > 0 &&
               TryCanonicalizePath(fullPath, out string canonical) &&
               _loadedFileStamps.ContainsKey(canonical);
    }

    internal bool ContainsFailedFile(string fullPath)
    {
        return _failedFilePaths.Count > 0 &&
               TryCanonicalizePath(fullPath, out string canonical) &&
               _failedFilePaths.Contains(canonical);
    }

    private static bool TryCanonicalizePath(string? fullPath, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(fullPath) || fullPath.IndexOf('\0') >= 0)
        {
            return false;
        }

        try
        {
            string osPath = !OperatingSystem.IsWindows() && fullPath.IndexOf('\\') >= 0
                ? fullPath.Replace('\\', '/')
                : fullPath;
            canonical = Path.GetFullPath(osPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RecordFailedFilePath(string? fullPath)
    {
        if (TryCanonicalizePath(fullPath, out string canonical))
        {
            _failedFilePaths.Add(canonical);
        }
    }

    private void ClearFailedFilePath(string? fullPath)
    {
        if (TryCanonicalizePath(fullPath, out string canonical))
        {
            _failedFilePaths.Remove(canonical);
        }
    }

    public void LogPendingIndexWarnings(EditorConsoleLog console)
    {
        if (_loggedWarningsRevision == _indexRevision)
        {
            return;
        }

        _loggedWarningsRevision = _indexRevision;
        for (int i = 0; i < _projectIndex.DuplicateKeyWarnings.Count; i++)
        {
            console.Warn($"[Assets] {_projectIndex.DuplicateKeyWarnings[i]}");
        }
    }

    public void ClearFailedCache()
    {
        _failedAssetKeys.Clear();
        ClearFailedShaders();
    }

    private void ClearFailedShaders()
    {
        for (int i = 0; i < ShaderLayoutCount; i++)
        {
            _failedShadersByKey[i].Clear();
            _failedShadersByFile[i].Clear();
        }
    }

    /// <summary>
    /// Attaches an active <see cref="GpuContext"/> and registers Bring Engine's built-in UI shaders into
    /// <paramref name="world"/>'s <see cref="AssetRegistry"/> (safe no-op in headless no-GPU mode).
    /// </summary>
    public void AttachGpu(GpuContext* gpu, ref EngineWorld world)
    {
        if (_gpu != null && _gpu != gpu)
        {
            ReleaseProjectShaders(ref world);
        }

        _gpu = gpu;
        if (HasAttachedGpu)
        {
            _ = ShaderSystem.RegisterBuiltInUiShaders(in *_gpu, ref world.Assets);
        }
    }

    /// <summary>
    /// Releases all editor-compiled custom project shaders and detaches the active <see cref="GpuContext"/>.
    /// Call before <see cref="GpuSystem.Dispose"/>.
    /// </summary>
    public void DetachGpu(ref EngineWorld world)
    {
        ReleaseProjectShaders(ref world);
        _gpu = null;
    }

    /// <summary>
    /// Releases all custom compiled project shaders across all <see cref="ShaderVertexLayout"/>s from the GPU
    /// and unregisters their keys from <paramref name="world"/>. Built-in engine shaders remain registered.
    /// </summary>
    public void ReleaseProjectShaders(ref EngineWorld world)
    {
        fixed (AssetRegistry* assetsPtr = &world.Assets)
        {
            _ = ReleaseAllProjectShadersCore(assetsPtr);
        }
    }

    /// <summary>
    /// Invalidates cached project shaders for an edited <c>.hlsl</c> file across all layouts, or invalidates
    /// all cached project shaders when <paramref name="changedPath"/> is <see langword="null"/> or whitespace.
    /// Releases stale GPU pipelines and alias slots cleanly via <see cref="ShaderSystem.ReleaseShader"/> and
    /// clears compile error caches so the next frame recompiles and previews the updated shader live.
    /// </summary>
    public bool InvalidateProjectShaders(string? changedPath = null)
    {
        return InvalidateProjectShadersCore(assetsPtr: null, changedPath);
    }

    /// <summary>
    /// Invalidates cached project shaders for an edited <c>.hlsl</c> file (or all project shaders when
    /// <paramref name="changedPath"/> is <see langword="null"/> or whitespace) and immediately unregisters
    /// their keys from <paramref name="world"/>'s <see cref="AssetRegistry"/>.
    /// </summary>
    public bool InvalidateProjectShaders(ref EngineWorld world, string? changedPath = null)
    {
        fixed (AssetRegistry* assetsPtr = &world.Assets)
        {
            return InvalidateProjectShadersCore(assetsPtr, changedPath);
        }
    }

    /// <summary>
    /// Invalidates a single edited <c>.hlsl</c> project shader across all layouts (or retries previously
    /// failed shader lookups) without disturbing unrelated project media assets.
    /// </summary>
    public bool InvalidateProjectShaderIfAffected(string? fullPath, ref EngineWorld world)
    {
        if (!TryCanonicalizeShaderChangedPath(fullPath, out string canonical) ||
            !canonical.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        fixed (AssetRegistry* assetsPtr = &world.Assets)
        {
            return InvalidateSingleShaderFileCore(assetsPtr, canonical);
        }
    }

    /// <summary>
    /// Retrieves the cached compile/resolution error diagnostic for <paramref name="shaderKey"/> under
    /// <paramref name="layout"/> so Workspace Inspectors can display an inline error badge while falling
    /// back to the built-in shader cleanly.
    /// </summary>
    public bool TryGetShaderCompileError(string? shaderKey, ShaderVertexLayout layout, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(shaderKey))
        {
            return false;
        }

        int layoutIdx = (int)layout;
        if ((uint)layoutIdx >= (uint)ShaderLayoutCount)
        {
            return false;
        }

        string trimmed = shaderKey.Trim();
        if (_failedShadersByKey[layoutIdx].TryGetValue(trimmed, out FailedShaderEntry byKey) &&
            !string.IsNullOrEmpty(byKey.ErrorMessage))
        {
            error = byKey.ErrorMessage;
            return true;
        }

        string norm = NormalizeRelativeKey(trimmed);
        if (!string.Equals(norm, trimmed, StringComparison.Ordinal) &&
            _failedShadersByKey[layoutIdx].TryGetValue(norm, out FailedShaderEntry byNorm) &&
            !string.IsNullOrEmpty(byNorm.ErrorMessage))
        {
            error = byNorm.ErrorMessage;
            return true;
        }

        string activeRoot = !string.IsNullOrEmpty(_loadedAssetsProjectRoot) ? _loadedAssetsProjectRoot : _indexedProjectRoot;
        if (!string.IsNullOrEmpty(activeRoot) &&
            TryResolveProjectShaderFilePath(activeRoot, trimmed, out string fullPath) &&
            TryCanonicalizePath(fullPath, out string canonical) &&
            _failedShadersByFile[layoutIdx].TryGetValue(canonical, out FailedShaderEntry byFile) &&
            !string.IsNullOrEmpty(byFile.ErrorMessage))
        {
            error = byFile.ErrorMessage;
            return true;
        }

        if (TryCanonicalizePath(trimmed, out string directCanonical) &&
            _failedShadersByFile[layoutIdx].TryGetValue(directCanonical, out FailedShaderEntry byDirectFile) &&
            !string.IsNullOrEmpty(byDirectFile.ErrorMessage))
        {
            error = byDirectFile.ErrorMessage;
            return true;
        }

        return false;
    }

    public bool TryGetParticleShaderCompileError(string? shaderKey, out string error)
    {
        return TryGetShaderCompileError(shaderKey, ShaderVertexLayout.InstancedQuad, out error);
    }

    public bool TryGetPostFxShaderCompileError(string? shaderKey, out string error)
    {
        return TryGetShaderCompileError(shaderKey, ShaderVertexLayout.FullscreenPostFx, out error);
    }

    public bool TryGetUiShaderCompileError(string? shaderKey, out string error)
    {
        return TryGetShaderCompileError(shaderKey, ShaderVertexLayout.InstancedQuad, out error);
    }

    /// <summary>
    /// Looks up an already-compiled live project shader handle for <paramref name="shaderKey"/> and
    /// <paramref name="layout"/> (returns <see langword="false"/> if not compiled or stale).
    /// </summary>
    public bool TryGetCompiledProjectShader(string? shaderKey, ShaderVertexLayout layout, out ShaderHandle handle)
    {
        handle = ShaderHandle.Invalid;
        if (string.IsNullOrWhiteSpace(shaderKey))
        {
            return false;
        }

        int layoutIdx = (int)layout;
        if ((uint)layoutIdx >= (uint)ShaderLayoutCount)
        {
            return false;
        }

        string trimmed = shaderKey.Trim();
        string activeRoot = !string.IsNullOrEmpty(_loadedAssetsProjectRoot) ? _loadedAssetsProjectRoot : _indexedProjectRoot;
        if (!string.IsNullOrEmpty(activeRoot) &&
            TryResolveProjectShaderFilePath(activeRoot, trimmed, out string fullPath) &&
            TryCanonicalizePath(fullPath, out string canonical) &&
            _compiledProjectShadersByFile[layoutIdx].TryGetValue(canonical, out CompiledProjectShaderEntry? entry) &&
            IsCompiledGpuHandleAlive(entry.Handle, layout))
        {
            handle = entry.Handle;
            return true;
        }

        StringId keyId = StringId.Hash(trimmed);
        foreach (CompiledProjectShaderEntry candidate in _compiledProjectShadersByFile[layoutIdx].Values)
        {
            if (candidate.PrimaryKeyHash == keyId && IsCompiledGpuHandleAlive(candidate.Handle, layout))
            {
                handle = candidate.Handle;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Generalized zero-build project HLSL shader compiler &amp; cache keyed by <c>(canonicalFilePath, layout)</c>.
    /// Compiles via <see cref="ShaderSystem.CompileFromFile"/> with layout-appropriate pipeline settings
    /// (<see cref="ShaderVertexLayout.InstancedQuad"/> for UI/particles, <see cref="ShaderVertexLayout.FullscreenPostFx"/>
    /// for Post-FX, <see cref="ShaderVertexLayout.Mesh3D"/> for 3D materials, <see cref="ShaderVertexLayout.Rig2DMesh"/>
    /// for 2D rigs), registers all alias keys expected by both <c>AuthoringJsonHelper.ResolveShaderByName</c>
    /// (<see cref="GpuContext.Shaders"/>) and <see cref="AssetRegistry.ShaderByName"/>, detects file timestamp
    /// changes automatically, and records compile error diagnostics without per-frame spam.
    /// </summary>
    public bool TryEnsureProjectShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ShaderVertexLayout layout,
        ref EngineWorld world,
        EditorConsoleLog? console,
        out string? compileError)
    {
        compileError = null;
        FlushPendingShaderUnregistrations(ref world.Assets);

        if (string.IsNullOrWhiteSpace(shaderKey))
        {
            return false;
        }

        int layoutIdx = (int)layout;
        if ((uint)layoutIdx >= (uint)ShaderLayoutCount)
        {
            compileError = $"Unsupported shader vertex layout '{layout}'.";
            return false;
        }

        string trimmed = shaderKey.Trim();
        StringId keyId = StringId.Hash(trimmed);

        // 1. Built-in UI shaders (InstancedQuad only)
        if (IsBuiltInUiShaderKey(trimmed))
        {
            if (layout == ShaderVertexLayout.InstancedQuad)
            {
                if (AssetSystem.TryFindShader(in world.Assets, keyId, out _))
                {
                    return true;
                }

                if (HasAttachedGpu)
                {
                    _ = ShaderSystem.RegisterBuiltInUiShaders(in *_gpu, ref world.Assets);
                    return AssetSystem.TryFindShader(in world.Assets, keyId, out _);
                }

                return false;
            }

            if (HasAttachedGpu && !string.IsNullOrWhiteSpace(projectRoot))
            {
                if (_failedShadersByKey[layoutIdx].TryGetValue(trimmed, out FailedShaderEntry existingUiMismatch))
                {
                    compileError = existingUiMismatch.ErrorMessage;
                    return false;
                }

                string mismatchMsg = $"Built-in UI shader '{trimmed}' uses InstancedQuad layout and cannot be used with {layout}.";
                _failedShadersByKey[layoutIdx][trimmed] = new FailedShaderEntry(string.Empty, default, hasFileStamp: false, mismatchMsg);
                console?.Warn($"[Shader] {mismatchMsg}");
                compileError = mismatchMsg;
            }

            return false;
        }

        // 2. Externally registered shaders (built-in engine shaders or headless test mocks not owned by PreviewStageAssets)
        if (TryMatchExternalShader(keyId, layout, in world.Assets))
        {
            return true;
        }

        // 3. Guard empty projectRoot and headless no-GPU mode (never poison failed cache or spam logs)
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return false;
        }

        if (!HasAttachedGpu)
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        // 4. Resolve .hlsl file path on disk (with strict projectRoot containment)
        if (!TryResolveProjectShaderFilePath(projectRoot, trimmed, out string fullPath) ||
            !TryCanonicalizePath(fullPath, out string canonicalFile))
        {
            // Evict any previously-compiled entry for this layout whose source file was deleted on disk.
            EvictDeletedCompiledShadersForLayout(layoutIdx, ref world.Assets);

            if (_failedShadersByKey[layoutIdx].TryGetValue(trimmed, out FailedShaderEntry existingMissing) &&
                string.IsNullOrEmpty(existingMissing.CanonicalFile))
            {
                compileError = existingMissing.ErrorMessage;
                return false;
            }

            string missingMsg = $"{GetLayoutDisplayLabel(layout)} shader '{trimmed}' not found under project assets/shaders/.";
            _failedShadersByKey[layoutIdx][trimmed] = new FailedShaderEntry(string.Empty, default, hasFileStamp: false, missingMsg);
            console?.Warn($"[Shader] {GetLayoutDisplayLabel(layout)} shader '{trimmed}' not found under project assets/shaders/; using default fallback shader.");
            compileError = missingMsg;
            return false;
        }

        bool hasCurrentStamp = TryReadFileStamp(canonicalFile, out LoadedFileStamp currentStamp);

        // 5. Check compiled cache keyed by (canonicalFile, layout) + live timestamp check
        if (_compiledProjectShadersByFile[layoutIdx].TryGetValue(canonicalFile, out CompiledProjectShaderEntry? existing))
        {
            bool gpuAlive = IsCompiledGpuHandleAlive(existing.Handle, layout);
            bool stampChanged = !hasCurrentStamp || !FileStampsEqual(existing.FileStamp, currentStamp);
            if (gpuAlive && !stampChanged)
            {
                if (!EnsureRequestedKeyRegistered(existing, trimmed, keyId, ref world.Assets, out string? aliasErr))
                {
                    if (!string.IsNullOrEmpty(aliasErr))
                    {
                        _failedShadersByKey[layoutIdx][trimmed] = new FailedShaderEntry(canonicalFile, currentStamp, hasCurrentStamp, aliasErr);
                        console?.Error($"[Shader] {aliasErr}");
                        compileError = aliasErr;
                    }

                    return false;
                }

                _failedShadersByKey[layoutIdx].Remove(trimmed);
                if (string.IsNullOrEmpty(_loadedAssetsProjectRoot))
                {
                    _loadedAssetsProjectRoot = NormalizeProjectRoot(projectRoot);
                }

                return true;
            }

            // Source file changed on disk or GPU handle was invalidated: release old pipelines & recompile live.
            fixed (AssetRegistry* assetsPtr = &world.Assets)
            {
                ReleaseCompiledEntryCore(existing, assetsPtr);
            }
        }

        // 6. Check cached compile failure for (canonicalFile, layout) — re-attempt only when timestamp changes
        if (_failedShadersByFile[layoutIdx].TryGetValue(canonicalFile, out FailedShaderEntry fileFail))
        {
            if (hasCurrentStamp && fileFail.HasFileStamp && FileStampsEqual(fileFail.FileStamp, currentStamp))
            {
                _failedShadersByKey[layoutIdx][trimmed] = fileFail;
                compileError = fileFail.ErrorMessage;
                return false;
            }

            ClearFailureForFile(layoutIdx, canonicalFile);
        }

        // 7. Compile via ShaderSystem.CompileFromFile with layout-exact cull/pipeline settings
        try
        {
            EnsureFreeGpuSlotsForCompile(minFreeSlots: 1);

            SDL.GPUCullMode cullMode = GetDefaultCullMode(layout);
            ShaderHandle compiled = ShaderSystem.CompileFromFile(
                ref *_gpu,
                canonicalFile,
                trimmed,
                layout,
                cullMode);

            if (!compiled.IsValid)
            {
                string invalidMsg = $"Failed compiling {GetLayoutDisplayLabel(layout)} shader '{trimmed}' ('{canonicalFile}'): invalid shader handle.";
                RecordCompileFailure(layoutIdx, trimmed, canonicalFile, currentStamp, hasCurrentStamp, invalidMsg, console);
                compileError = invalidMsg;
                return false;
            }

            GpuShaderSlot* compiledSlot = ShaderSystem.TryGetShader(in *_gpu, compiled);
            if (compiledSlot == null)
            {
                string slotMsg = $"Failed compiling {GetLayoutDisplayLabel(layout)} shader '{trimmed}' ('{canonicalFile}'): shader slot not active.";
                RecordCompileFailure(layoutIdx, trimmed, canonicalFile, currentStamp, hasCurrentStamp, slotMsg, console);
                compileError = slotMsg;
                return false;
            }

            if (layout == ShaderVertexLayout.FullscreenPostFx && compiledSlot->FragmentSamplerCount > 2)
            {
                byte samplerCount = compiledSlot->FragmentSamplerCount;
                ShaderSystem.ReleaseShader(ref *_gpu, compiled);
                string samplerMsg = $"Post-FX shader '{trimmed}' requires {samplerCount} fragment samplers (max 2 supported: s0/t0 scene color, s1/t1 bloom).";
                RecordCompileFailure(layoutIdx, trimmed, canonicalFile, currentStamp, hasCurrentStamp, samplerMsg, console);
                compileError = samplerMsg;
                return false;
            }

            // Reclaim any stale Tier 2 GPU alias slot of the same layout that previously held the same primary key hash.
            ReclaimConflictingTier2GpuAlias(keyId, layout, exceptHandle: compiled);

            var entry = new CompiledProjectShaderEntry(
                compiled,
                canonicalFile,
                layout,
                trimmed,
                keyId,
                currentStamp);

            List<ShaderRegistrationCandidate> candidates = CollectShaderRegistrationKeys(projectRoot, canonicalFile, trimmed);
            if (!RegisterCompiledShaderAliases(entry, candidates, ref world.Assets, out string? regErr))
            {
                fixed (AssetRegistry* assetsPtr = &world.Assets)
                {
                    ReleaseCompiledEntryCore(entry, assetsPtr);
                }

                string failMsg = !string.IsNullOrEmpty(regErr)
                    ? regErr
                    : $"Failed registering {GetLayoutDisplayLabel(layout)} shader '{trimmed}' (AssetRegistry shader table full).";
                RecordCompileFailure(layoutIdx, trimmed, canonicalFile, currentStamp, hasCurrentStamp, failMsg, console);
                compileError = failMsg;
                return false;
            }

            _compiledProjectShadersByFile[layoutIdx][canonicalFile] = entry;
            ClearFailureForFile(layoutIdx, canonicalFile);
            for (int i = 0; i < candidates.Count; i++)
            {
                _failedShadersByKey[layoutIdx].Remove(candidates[i].Key);
            }

            if (string.IsNullOrEmpty(_loadedAssetsProjectRoot))
            {
                _loadedAssetsProjectRoot = NormalizeProjectRoot(projectRoot);
            }

            console?.Info($"[Shader] Compiled {GetLayoutDisplayLabel(layout)} shader '{trimmed}' from '{canonicalFile}'.");
            return true;
        }
        catch (Exception ex)
        {
            string errMsg = !string.IsNullOrWhiteSpace(ex.Message) ? ex.Message.Trim() : ex.GetType().Name;
            RecordCompileFailure(layoutIdx, trimmed, canonicalFile, currentStamp, hasCurrentStamp, errMsg, console);
            compileError = errMsg;
            return false;
        }
    }

    public bool TryEnsureProjectShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ShaderVertexLayout layout,
        ref EngineWorld world,
        EditorConsoleLog? console = null)
    {
        return TryEnsureProjectShaderLoaded(projectRoot, shaderKey, layout, ref world, console, out _);
    }

    /// <summary>
    /// Ensures a custom project particle <c>.hlsl</c> shader is compiled with
    /// <see cref="ShaderVertexLayout.InstancedQuad"/> and registered for zero-build live preview.
    /// </summary>
    public bool TryEnsureProjectParticleShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ref EngineWorld world,
        EditorConsoleLog? console,
        out string? compileError)
    {
        return TryEnsureProjectShaderLoaded(projectRoot, shaderKey, ShaderVertexLayout.InstancedQuad, ref world, console, out compileError);
    }

    public bool TryEnsureProjectParticleShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ref EngineWorld world,
        EditorConsoleLog? console = null)
    {
        return TryEnsureProjectShaderLoaded(projectRoot, shaderKey, ShaderVertexLayout.InstancedQuad, ref world, console, out _);
    }

    /// <summary>
    /// Ensures a custom project fullscreen Post-FX <c>.hlsl</c> shader is compiled with
    /// <see cref="ShaderVertexLayout.FullscreenPostFx"/> and registered for zero-build live preview.
    /// </summary>
    public bool TryEnsureProjectPostFxShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ref EngineWorld world,
        EditorConsoleLog? console,
        out string? compileError)
    {
        return TryEnsureProjectShaderLoaded(projectRoot, shaderKey, ShaderVertexLayout.FullscreenPostFx, ref world, console, out compileError);
    }

    public bool TryEnsureProjectPostFxShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ref EngineWorld world,
        EditorConsoleLog? console = null)
    {
        return TryEnsureProjectShaderLoaded(projectRoot, shaderKey, ShaderVertexLayout.FullscreenPostFx, ref world, console, out _);
    }

    /// <summary>
    /// Ensures a built-in UI shader or project <c>assets/shaders/*.hlsl</c> UI shader is compiled with
    /// <see cref="ShaderVertexLayout.InstancedQuad"/> and registered in <paramref name="world"/>'s
    /// <see cref="AssetRegistry"/>. Safely skips GPU compilation in headless mode and caches failures so
    /// errors log once instead of spamming or crashing.
    /// </summary>
    public bool TryEnsureProjectUiShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ref EngineWorld world,
        EditorConsoleLog? console = null)
    {
        return TryEnsureProjectShaderLoaded(projectRoot, shaderKey, ShaderVertexLayout.InstancedQuad, ref world, console, out _);
    }

    public bool TryEnsureProjectUiShaderLoaded(
        string? projectRoot,
        string shaderKey,
        ref EngineWorld world,
        EditorConsoleLog? console,
        out string? compileError)
    {
        return TryEnsureProjectShaderLoaded(projectRoot, shaderKey, ShaderVertexLayout.InstancedQuad, ref world, console, out compileError);
    }

    public static bool TryResolveProjectShaderFilePath(string projectRoot, string shaderKey, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(shaderKey))
        {
            return false;
        }

        string normalized = shaderKey.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized.Substring(2);
        }

        if (normalized.Length == 0)
        {
            return false;
        }

        bool hasHlslExt = normalized.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase);
        string withExt = hasHlslExt ? normalized : normalized + ".hlsl";

        string? resolved = ResolveAssetFilePath(projectRoot, withExt, allowExternalAbsolute: false);
        if (resolved == null && !normalized.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
        {
            resolved = ResolveAssetFilePath(projectRoot, "assets/shaders/" + withExt, allowExternalAbsolute: false);
            if (resolved == null)
            {
                resolved = ResolveAssetFilePath(projectRoot, "assets/" + withExt, allowExternalAbsolute: false);
            }
        }

        if (resolved == null && !normalized.StartsWith("raw_assets/", StringComparison.OrdinalIgnoreCase))
        {
            resolved = ResolveAssetFilePath(projectRoot, "raw_assets/shaders/" + withExt, allowExternalAbsolute: false);
            if (resolved == null)
            {
                resolved = ResolveAssetFilePath(projectRoot, "raw_assets/" + withExt, allowExternalAbsolute: false);
            }

            if (resolved == null)
            {
                resolved = TryResolveShaderUnderRawAssetBundles(projectRoot, withExt);
            }
        }

        if (resolved == null &&
            normalized.IndexOf('/') < 0 &&
            normalized.IndexOf(':') < 0 &&
            !Path.IsPathRooted(normalized))
        {
            resolved = TryFindShaderByFileNameUnderAssetsShaders(projectRoot, withExt);
        }

        if (resolved != null && resolved.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
        {
            fullPath = resolved;
            return true;
        }

        return false;
    }

    private static string? TryResolveShaderUnderRawAssetBundles(string projectRoot, string withExt)
    {
        if (!TryResolveContainedRelativePath(projectRoot, "raw_assets", out string rawDir) || !Directory.Exists(rawDir))
        {
            return null;
        }

        try
        {
            string[] bundleDirs = Directory.GetDirectories(rawDir);
            Array.Sort(bundleDirs, static (a, b) =>
            {
                int cmp = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : s_pathComparer.Compare(a, b);
            });

            for (int i = 0; i < bundleDirs.Length; i++)
            {
                string bundleName = Path.GetFileName(bundleDirs[i]);
                if (string.IsNullOrWhiteSpace(bundleName) || IsIgnoredDirectoryName(bundleName))
                {
                    continue;
                }

                string? inBundleShaders = ResolveAssetFilePath(projectRoot, $"raw_assets/{bundleName}/shaders/{withExt}", allowExternalAbsolute: false);
                if (inBundleShaders != null)
                {
                    return inBundleShaders;
                }

                string? inBundle = ResolveAssetFilePath(projectRoot, $"raw_assets/{bundleName}/{withExt}", allowExternalAbsolute: false);
                if (inBundle != null)
                {
                    return inBundle;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? TryFindShaderByFileNameUnderAssetsShaders(string projectRoot, string fileNameWithExt)
    {
        if (!TryResolveContainedRelativePath(projectRoot, "assets/shaders", out string shadersDir) ||
            !Directory.Exists(shadersDir))
        {
            return null;
        }

        var files = new List<string>(32);
        CollectBundleFiles(shadersDir, depth: 0, files);
        if (files.Count == 0)
        {
            return null;
        }

        files.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : s_pathComparer.Compare(a, b);
        });

        for (int i = 0; i < files.Count; i++)
        {
            string candidate = files[i];
            if (string.Equals(Path.GetFileName(candidate), fileNameWithExt, s_pathComparison))
            {
                string? verified = ResolveAssetFilePath(projectRoot, candidate, allowExternalAbsolute: false);
                if (verified != null)
                {
                    return verified;
                }
            }
        }

        return null;
    }

    private static SDL.GPUCullMode GetDefaultCullMode(ShaderVertexLayout layout) => layout switch
    {
        ShaderVertexLayout.Mesh3D => SDL.GPUCullMode.Back,
        _ => SDL.GPUCullMode.None,
    };

    private static string GetLayoutDisplayLabel(ShaderVertexLayout layout) => layout switch
    {
        ShaderVertexLayout.Mesh3D => "Mesh3D",
        ShaderVertexLayout.InstancedQuad => "InstancedQuad",
        ShaderVertexLayout.Rig2DMesh => "Rig2DMesh",
        ShaderVertexLayout.FullscreenPostFx => "Post-FX",
        _ => layout.ToString(),
    };

    private static bool TryReadFileStamp(string fullPath, out LoadedFileStamp stamp)
    {
        stamp = default;
        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
            {
                return false;
            }

            stamp = new LoadedFileStamp(fi.Length, fi.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool FileStampsEqual(LoadedFileStamp a, LoadedFileStamp b)
    {
        return a.Length == b.Length && a.LastWriteTicksUtc == b.LastWriteTicksUtc;
    }

    private bool IsCompiledGpuHandleAlive(ShaderHandle handle, ShaderVertexLayout expectedLayout)
    {
        if (!handle.IsValid || !HasAttachedGpu || _gpu->Shaders == null || _gpu->MaxShaders <= 0)
        {
            return false;
        }

        GpuShaderSlot* slot = ShaderSystem.TryGetShader(in *_gpu, handle);
        return slot != null && slot->Layout == expectedLayout;
    }

    private bool IsManagedProjectShaderHandle(ShaderHandle handle)
    {
        if (!handle.IsValid)
        {
            return false;
        }

        for (int li = 0; li < ShaderLayoutCount; li++)
        {
            foreach (CompiledProjectShaderEntry entry in _compiledProjectShadersByFile[li].Values)
            {
                if (entry.Handle == handle)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryMatchExternalShader(StringId keyId, ShaderVertexLayout layout, in AssetRegistry assets)
    {
        if (!keyId.IsValid)
        {
            return false;
        }

        if (layout == ShaderVertexLayout.InstancedQuad &&
            AssetSystem.TryFindShader(in assets, keyId, out ShaderHandle regHandle) &&
            !IsManagedProjectShaderHandle(regHandle))
        {
            if (!HasAttachedGpu || _gpu->Shaders == null || _gpu->MaxShaders <= 0)
            {
                return true;
            }

            GpuShaderSlot* regSlot = ShaderSystem.TryGetShader(in *_gpu, regHandle);
            if (regSlot != null && regSlot->Layout == layout)
            {
                return true;
            }
        }

        if (HasAttachedGpu && _gpu->Shaders != null && _gpu->MaxShaders > 0)
        {
            for (int i = 0; i < _gpu->MaxShaders; i++)
            {
                ref readonly GpuShaderSlot slot = ref _gpu->Shaders[i];
                if (slot.Alive == 0 || slot.Name != keyId)
                {
                    continue;
                }

                if (IsManagedProjectShaderHandle(slot.Handle))
                {
                    continue;
                }

                GpuShaderSlot* realSlot = ShaderSystem.TryGetShader(in *_gpu, slot.Handle);
                if (realSlot != null && realSlot->Layout == layout)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void FlushPendingShaderUnregistrations(ref AssetRegistry assets)
    {
        if (_pendingUnregisterShaderKeys.Count == 0)
        {
            return;
        }

        if (assets.ShaderByName.States != null && assets.ShaderByName.Capacity > 0)
        {
            foreach (ulong rawKey in _pendingUnregisterShaderKeys)
            {
                var id = new StringId(rawKey);
                if (!HasRegisteredProjectShaderRecordForKey(id))
                {
                    AssetSystem.UnregisterShader(ref assets, id);
                }
            }
        }

        _pendingUnregisterShaderKeys.Clear();
    }

    private bool HasRegisteredProjectShaderRecordForKey(StringId keyHash)
    {
        for (int i = 0; i < _registeredProjectShaders.Count; i++)
        {
            if (_registeredProjectShaders[i].KeyHash == keyHash)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryCanonicalizeShaderChangedPath(string? changedPath, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(changedPath) || changedPath.IndexOf('\0') >= 0)
        {
            return false;
        }

        string trimmed = changedPath.Trim();
        string osPath = !OperatingSystem.IsWindows() && trimmed.IndexOf('\\') >= 0
            ? trimmed.Replace('\\', '/')
            : trimmed;

        if (Path.IsPathRooted(osPath))
        {
            return TryCanonicalizePath(osPath, out canonical);
        }

        string activeRoot = !string.IsNullOrEmpty(_loadedAssetsProjectRoot) ? _loadedAssetsProjectRoot : _indexedProjectRoot;
        if (!string.IsNullOrEmpty(activeRoot))
        {
            if (TryResolveProjectShaderFilePath(activeRoot, trimmed, out string resolved) &&
                TryCanonicalizePath(resolved, out canonical))
            {
                return true;
            }

            if (TryResolveContainedRelativePath(activeRoot, trimmed, out string contained) &&
                TryCanonicalizePath(contained, out canonical))
            {
                return true;
            }
        }

        return TryCanonicalizePath(osPath, out canonical);
    }

    private bool InvalidateProjectShadersCore(AssetRegistry* assetsPtr, string? changedPath)
    {
        if (string.IsNullOrWhiteSpace(changedPath))
        {
            return ReleaseAllProjectShadersCore(assetsPtr);
        }

        if (!TryCanonicalizeShaderChangedPath(changedPath, out string canonical))
        {
            return false;
        }

        if (!canonical.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase))
        {
            bool matchesCompiled = false;
            for (int li = 0; li < ShaderLayoutCount; li++)
            {
                if (_compiledProjectShadersByFile[li].ContainsKey(canonical))
                {
                    matchesCompiled = true;
                    break;
                }
            }

            if (!matchesCompiled)
            {
                return false;
            }
        }

        return InvalidateSingleShaderFileCore(assetsPtr, canonical);
    }

    private bool ReleaseAllProjectShadersCore(AssetRegistry* assetsPtr)
    {
        bool affected = CompiledProjectShaderCount > 0 ||
                        _registeredProjectShaders.Count > 0 ||
                        HasFailedShaders ||
                        _pendingUnregisterShaderKeys.Count > 0;

        if (assetsPtr != null && assetsPtr->ShaderByName.States != null && assetsPtr->ShaderByName.Capacity > 0)
        {
            for (int i = 0; i < _registeredProjectShaders.Count; i++)
            {
                AssetSystem.UnregisterShader(ref *assetsPtr, _registeredProjectShaders[i].KeyHash);
            }

            foreach (ulong rawKey in _pendingUnregisterShaderKeys)
            {
                AssetSystem.UnregisterShader(ref *assetsPtr, new StringId(rawKey));
            }

            _pendingUnregisterShaderKeys.Clear();
        }
        else
        {
            for (int i = 0; i < _registeredProjectShaders.Count; i++)
            {
                _pendingUnregisterShaderKeys.Add(_registeredProjectShaders[i].KeyHash.Value);
            }
        }

        bool hasGpuShaders = HasAttachedGpu && _gpu->Shaders != null && _gpu->MaxShaders > 0;
        for (int li = 0; li < ShaderLayoutCount; li++)
        {
            foreach (CompiledProjectShaderEntry entry in _compiledProjectShadersByFile[li].Values)
            {
                if (hasGpuShaders)
                {
                    ClearEntryGpuAliasSlots(entry);
                    if (entry.Handle.IsValid)
                    {
                        ShaderSystem.ReleaseShader(ref *_gpu, entry.Handle);
                    }
                }
                else
                {
                    entry.GpuAliasSlots.Clear();
                }

                entry.AssetKeys.Clear();
            }

            _compiledProjectShadersByFile[li].Clear();
        }

        _registeredProjectShaders.Clear();
        ClearFailedShaders();
        return affected;
    }

    private bool InvalidateSingleShaderFileCore(AssetRegistry* assetsPtr, string canonicalFile)
    {
        bool affected = false;

        for (int li = 0; li < ShaderLayoutCount; li++)
        {
            if (_compiledProjectShadersByFile[li].TryGetValue(canonicalFile, out CompiledProjectShaderEntry? entry))
            {
                ReleaseCompiledEntryCore(entry, assetsPtr);
                affected = true;
            }

            if (_failedShadersByFile[li].Remove(canonicalFile))
            {
                affected = true;
            }

            if (_failedShadersByKey[li].Count > 0)
            {
                List<string>? toRemove = null;
                foreach (KeyValuePair<string, FailedShaderEntry> kv in _failedShadersByKey[li])
                {
                    // Clear failures bound to this edited file AND unresolved missing-file entries (in case this file now satisfies them).
                    if (string.IsNullOrEmpty(kv.Value.CanonicalFile) ||
                        string.Equals(kv.Value.CanonicalFile, canonicalFile, s_pathComparison))
                    {
                        toRemove ??= new List<string>(4);
                        toRemove.Add(kv.Key);
                    }
                }

                if (toRemove != null)
                {
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        _failedShadersByKey[li].Remove(toRemove[i]);
                    }

                    affected = true;
                }
            }
        }

        return affected;
    }

    private void ReleaseCompiledEntryCore(CompiledProjectShaderEntry entry, AssetRegistry* assetsPtr)
    {
        int layoutIdx = (int)entry.Layout;
        if ((uint)layoutIdx < (uint)ShaderLayoutCount &&
            _compiledProjectShadersByFile[layoutIdx].TryGetValue(entry.CanonicalFile, out CompiledProjectShaderEntry? current) &&
            ReferenceEquals(current, entry))
        {
            _compiledProjectShadersByFile[layoutIdx].Remove(entry.CanonicalFile);
        }

        // Remove AssetRegistry records for this entry
        for (int i = _registeredProjectShaders.Count - 1; i >= 0; i--)
        {
            RegisteredProjectShaderRecord rec = _registeredProjectShaders[i];
            if (rec.Handle == entry.Handle &&
                rec.Layout == entry.Layout &&
                string.Equals(rec.CanonicalFile, entry.CanonicalFile, s_pathComparison))
            {
                _registeredProjectShaders.RemoveAt(i);
            }
        }

        for (int i = 0; i < entry.AssetKeys.Count; i++)
        {
            StringId keyHash = entry.AssetKeys[i].KeyHash;
            if (HasRegisteredProjectShaderRecordForKey(keyHash))
            {
                continue;
            }

            if (assetsPtr != null && assetsPtr->ShaderByName.States != null && assetsPtr->ShaderByName.Capacity > 0)
            {
                AssetSystem.UnregisterShader(ref *assetsPtr, keyHash);
                _pendingUnregisterShaderKeys.Remove(keyHash.Value);
            }
            else
            {
                _pendingUnregisterShaderKeys.Add(keyHash.Value);
            }
        }

        entry.AssetKeys.Clear();

        if (HasAttachedGpu && _gpu->Shaders != null && _gpu->MaxShaders > 0)
        {
            ClearEntryGpuAliasSlots(entry);
            if (entry.Handle.IsValid)
            {
                ShaderSystem.ReleaseShader(ref *_gpu, entry.Handle);
            }
        }
        else
        {
            entry.GpuAliasSlots.Clear();
        }
    }

    private void ClearEntryGpuAliasSlots(CompiledProjectShaderEntry entry)
    {
        if (!HasAttachedGpu || _gpu->Shaders == null || _gpu->MaxShaders <= 0)
        {
            entry.GpuAliasSlots.Clear();
            return;
        }

        for (int i = 0; i < entry.GpuAliasSlots.Count; i++)
        {
            int slotIdx = entry.GpuAliasSlots[i].SlotIndex;
            if ((uint)slotIdx >= (uint)_gpu->MaxShaders)
            {
                continue;
            }

            ref GpuShaderSlot slot = ref _gpu->Shaders[slotIdx];
            if (slot.Alive != 0 &&
                slot.Handle == entry.Handle &&
                slot.VertexShader == nint.Zero &&
                slot.FragmentShader == nint.Zero)
            {
                slot = default;
            }
        }

        entry.GpuAliasSlots.Clear();
    }

    private void EvictDeletedCompiledShadersForLayout(int layoutIdx, ref AssetRegistry assets)
    {
        if (_compiledProjectShadersByFile[layoutIdx].Count == 0)
        {
            return;
        }

        List<CompiledProjectShaderEntry>? deleted = null;
        foreach (CompiledProjectShaderEntry entry in _compiledProjectShadersByFile[layoutIdx].Values)
        {
            if (!File.Exists(entry.CanonicalFile))
            {
                deleted ??= new List<CompiledProjectShaderEntry>(2);
                deleted.Add(entry);
            }
        }

        if (deleted != null)
        {
            fixed (AssetRegistry* assetsPtr = &assets)
            {
                for (int i = 0; i < deleted.Count; i++)
                {
                    ReleaseCompiledEntryCore(deleted[i], assetsPtr);
                }
            }
        }
    }

    private void ClearFailureForFile(int layoutIdx, string canonicalFile)
    {
        _failedShadersByFile[layoutIdx].Remove(canonicalFile);
        if (_failedShadersByKey[layoutIdx].Count == 0)
        {
            return;
        }

        List<string>? toRemove = null;
        foreach (KeyValuePair<string, FailedShaderEntry> kv in _failedShadersByKey[layoutIdx])
        {
            if (string.Equals(kv.Value.CanonicalFile, canonicalFile, s_pathComparison))
            {
                toRemove ??= new List<string>(4);
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                _failedShadersByKey[layoutIdx].Remove(toRemove[i]);
            }
        }
    }

    private void RecordCompileFailure(
        int layoutIdx,
        string trimmedKey,
        string canonicalFile,
        LoadedFileStamp stamp,
        bool hasStamp,
        string errorMessage,
        EditorConsoleLog? console)
    {
        var fail = new FailedShaderEntry(canonicalFile, stamp, hasStamp, errorMessage);
        _failedShadersByFile[layoutIdx][canonicalFile] = fail;
        _failedShadersByKey[layoutIdx][trimmedKey] = fail;
        console?.Error($"[Shader] Failed compiling {GetLayoutDisplayLabel((ShaderVertexLayout)layoutIdx)} shader '{trimmedKey}' ('{canonicalFile}'): {errorMessage}");
    }

    private List<ShaderRegistrationCandidate> CollectShaderRegistrationKeys(
        string projectRoot,
        string canonicalFile,
        string trimmedRequestedKey)
    {
        var primary = new List<string>(4);
        var secondary = new List<string>(10);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        static void AddUnique(List<string> list, HashSet<string> seenSet, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                string v = value.Trim();
                if (v.Length > 0 && seenSet.Add(v))
                {
                    list.Add(v);
                }
            }
        }

        // Tier 1: exact requested key + normalized requested key
        AddUnique(primary, seen, trimmedRequestedKey);
        string normReq = NormalizeRelativeKey(trimmedRequestedKey);
        AddUnique(primary, seen, normReq);

        string normRoot = NormalizeProjectRoot(projectRoot);
        if (!string.IsNullOrEmpty(normRoot))
        {
            try
            {
                string projRel = Path.GetRelativePath(normRoot, canonicalFile).Replace('\\', '/');
                if (!string.IsNullOrWhiteSpace(projRel) &&
                    !projRel.StartsWith("..", StringComparison.Ordinal) &&
                    !Path.IsPathRooted(projRel))
                {
                    string projRelStem = StripExtension(projRel);
                    if (projRel.StartsWith("assets/shaders/", StringComparison.OrdinalIgnoreCase) &&
                        projRel.Length > "assets/shaders/".Length)
                    {
                        string underShaders = projRel.Substring("assets/shaders/".Length);
                        string underShadersStem = StripExtension(underShaders);
                        string underAssets = projRel.Substring("assets/".Length);
                        string underAssetsStem = StripExtension(underAssets);

                        AddUnique(primary, seen, underShadersStem);
                        AddUnique(primary, seen, projRel);

                        AddUnique(secondary, seen, underShaders);
                        AddUnique(secondary, seen, underAssets);
                        AddUnique(secondary, seen, underAssetsStem);
                        AddUnique(secondary, seen, projRelStem);
                    }
                    else if (projRel.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) &&
                             projRel.Length > "assets/".Length)
                    {
                        string underAssets = projRel.Substring("assets/".Length);
                        string underAssetsStem = StripExtension(underAssets);

                        AddUnique(primary, seen, underAssetsStem);
                        AddUnique(primary, seen, projRel);

                        AddUnique(secondary, seen, underAssets);
                        AddUnique(secondary, seen, projRelStem);
                    }
                    else if (projRel.StartsWith("raw_assets/", StringComparison.OrdinalIgnoreCase) &&
                             projRel.Length > "raw_assets/".Length)
                    {
                        string afterRaw = projRel.Substring("raw_assets/".Length);
                        string? bundleRel = null;
                        for (int b = 0; b < _projectIndex.IndexedBundleRoots.Count; b++)
                        {
                            if (canonicalFile.StartsWith(_projectIndex.IndexedBundleRoots[b], s_pathComparison))
                            {
                                bundleRel = Path.GetRelativePath(_projectIndex.IndexedBundleRoots[b], canonicalFile).Replace('\\', '/');
                                break;
                            }
                        }

                        string derived = bundleRel != null
                            ? (bundleRel.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) && bundleRel.Length > "shaders/".Length
                                ? bundleRel.Substring("shaders/".Length)
                                : bundleRel)
                            : (afterRaw.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) && afterRaw.Length > "shaders/".Length
                                ? afterRaw.Substring("shaders/".Length)
                                : afterRaw);

                        AddUnique(primary, seen, StripExtension(derived));
                        AddUnique(primary, seen, projRel);

                        AddUnique(secondary, seen, derived);
                        AddUnique(secondary, seen, afterRaw);
                        AddUnique(secondary, seen, StripExtension(afterRaw));
                        AddUnique(secondary, seen, projRelStem);
                    }
                    else
                    {
                        AddUnique(primary, seen, projRel);
                        AddUnique(secondary, seen, projRelStem);
                    }
                }
            }
            catch
            {
            }
        }

        // Tier 2: filename, stem, and canonical full path (native & forward-slash)
        string fileName = Path.GetFileName(canonicalFile);
        string stem = Path.GetFileNameWithoutExtension(canonicalFile);
        AddUnique(secondary, seen, fileName);
        AddUnique(secondary, seen, stem);
        AddUnique(secondary, seen, canonicalFile);
        string canonicalForward = canonicalFile.Replace('\\', '/');
        AddUnique(secondary, seen, canonicalForward);

        var result = new List<ShaderRegistrationCandidate>(primary.Count + secondary.Count);
        for (int i = 0; i < primary.Count; i++)
        {
            result.Add(new ShaderRegistrationCandidate(primary[i], isPrimary: true));
        }

        for (int i = 0; i < secondary.Count; i++)
        {
            result.Add(new ShaderRegistrationCandidate(secondary[i], isPrimary: false));
        }

        return result;
    }

    private bool RegisterCompiledShaderAliases(
        CompiledProjectShaderEntry entry,
        List<ShaderRegistrationCandidate> candidates,
        ref AssetRegistry assets,
        out string? error)
    {
        error = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            ShaderRegistrationCandidate cand = candidates[i];
            if (IsBuiltInUiShaderKey(cand.Key))
            {
                continue;
            }

            StringId aliasId = StringId.Hash(cand.Key);
            if (!aliasId.IsValid)
            {
                continue;
            }

            bool isRequestedKey = aliasId == entry.PrimaryKeyHash;

            // 1. Register in AssetRegistry.ShaderByName (used by UiLayoutAsset / AssetSystem.TryFindShader)
            bool assetOk = TryRegisterAssetShaderKey(entry, aliasId, cand.IsPrimary, ref assets);
            if (!assetOk && isRequestedKey && entry.Layout == ShaderVertexLayout.InstancedQuad)
            {
                error = $"Failed registering {GetLayoutDisplayLabel(entry.Layout)} shader '{cand.Key}' (AssetRegistry shader table full).";
                return false;
            }

            // 2. Register in GpuContext.Shaders so AuthoringJsonHelper.ResolveShaderByName immediately resolves it
            //    (the primary requested key is already on _gpu->Shaders[entry.Handle.Index].Name via CompileFromFile).
            if (!isRequestedKey)
            {
                _ = TryRegisterGpuShaderAliasSlot(entry, aliasId, cand.IsPrimary);
            }
        }

        return true;
    }

    private bool EnsureRequestedKeyRegistered(
        CompiledProjectShaderEntry entry,
        string trimmedKey,
        StringId keyId,
        ref AssetRegistry assets,
        out string? error)
    {
        error = null;
        if (IsBuiltInUiShaderKey(trimmedKey))
        {
            return true;
        }

        bool assetOk = TryRegisterAssetShaderKey(entry, keyId, isPrimary: true, ref assets);
        if (!assetOk && entry.Layout == ShaderVertexLayout.InstancedQuad)
        {
            error = $"Failed to register {GetLayoutDisplayLabel(entry.Layout)} shader alias '{trimmedKey}' (AssetRegistry shader table full).";
            return false;
        }

        if (keyId != entry.PrimaryKeyHash)
        {
            _ = TryRegisterGpuShaderAliasSlot(entry, keyId, isPrimary: true);
        }

        return true;
    }

    private bool TryRegisterAssetShaderKey(
        CompiledProjectShaderEntry entry,
        StringId keyHash,
        bool isPrimary,
        ref AssetRegistry assets)
    {
        if (assets.ShaderByName.States == null || assets.ShaderByName.Capacity <= 0)
        {
            return false;
        }

        // Check if this entry already owns this key
        for (int i = 0; i < entry.AssetKeys.Count; i++)
        {
            if (entry.AssetKeys[i].KeyHash == keyHash)
            {
                if (isPrimary && !entry.AssetKeys[i].IsPrimary)
                {
                    var promoted = new RegisteredProjectShaderRecord(keyHash, entry.Handle, entry.CanonicalFile, entry.Layout, isPrimary: true);
                    entry.AssetKeys[i] = promoted;
                    for (int r = 0; r < _registeredProjectShaders.Count; r++)
                    {
                        RegisteredProjectShaderRecord rec = _registeredProjectShaders[r];
                        if (rec.KeyHash == keyHash && rec.Handle == entry.Handle && rec.Layout == entry.Layout)
                        {
                            _registeredProjectShaders[r] = promoted;
                        }
                    }
                }

                _pendingUnregisterShaderKeys.Remove(keyHash.Value);
                return AssetSystem.RegisterShader(ref assets, keyHash, entry.Handle);
            }
        }

        // Check for existing occupant in AssetRegistry.ShaderByName
        if (AssetSystem.TryFindShader(in assets, keyHash, out ShaderHandle existingHandle))
        {
            if (existingHandle == entry.Handle)
            {
                var rec = new RegisteredProjectShaderRecord(keyHash, entry.Handle, entry.CanonicalFile, entry.Layout, isPrimary);
                entry.AssetKeys.Add(rec);
                _registeredProjectShaders.Add(rec);
                _pendingUnregisterShaderKeys.Remove(keyHash.Value);
                return true;
            }

            if (!isPrimary)
            {
                return false;
            }

            // Reclaim only if currently owned by a Tier 2 alias of another managed project shader
            if (!TryReclaimTier2AssetKey(keyHash, ref assets))
            {
                // Preserve existing built-in or Tier 1 owner (especially InstancedQuad UI owners)
                return entry.Layout != ShaderVertexLayout.InstancedQuad;
            }
        }

        int freeSlots = assets.ShaderByName.Capacity - assets.ShaderByName.Count;
        if (!isPrimary && freeSlots <= MinReservedAssetShaderSlotsForTier2)
        {
            return false;
        }

        if (freeSlots <= 0 && isPrimary)
        {
            _ = TryReclaimAnyTier2AssetKey(ref assets);
        }

        if (!AssetSystem.RegisterShader(ref assets, keyHash, entry.Handle))
        {
            return false;
        }

        var record = new RegisteredProjectShaderRecord(keyHash, entry.Handle, entry.CanonicalFile, entry.Layout, isPrimary);
        entry.AssetKeys.Add(record);
        _registeredProjectShaders.Add(record);
        _pendingUnregisterShaderKeys.Remove(keyHash.Value);
        return true;
    }

    private bool TryReclaimTier2AssetKey(StringId keyHash, ref AssetRegistry assets)
    {
        for (int i = _registeredProjectShaders.Count - 1; i >= 0; i--)
        {
            RegisteredProjectShaderRecord rec = _registeredProjectShaders[i];
            if (rec.KeyHash != keyHash)
            {
                continue;
            }

            if (rec.IsPrimary)
            {
                return false;
            }

            _registeredProjectShaders.RemoveAt(i);
            RemoveAssetKeyFromEntry(rec);
            AssetSystem.UnregisterShader(ref assets, keyHash);
            return true;
        }

        return false;
    }

    private bool TryReclaimAnyTier2AssetKey(ref AssetRegistry assets)
    {
        for (int i = _registeredProjectShaders.Count - 1; i >= 0; i--)
        {
            RegisteredProjectShaderRecord rec = _registeredProjectShaders[i];
            if (rec.IsPrimary)
            {
                continue;
            }

            _registeredProjectShaders.RemoveAt(i);
            RemoveAssetKeyFromEntry(rec);
            if (!HasRegisteredProjectShaderRecordForKey(rec.KeyHash))
            {
                AssetSystem.UnregisterShader(ref assets, rec.KeyHash);
            }

            return true;
        }

        return false;
    }

    private void RemoveAssetKeyFromEntry(RegisteredProjectShaderRecord rec)
    {
        int li = (int)rec.Layout;
        if ((uint)li >= (uint)ShaderLayoutCount)
        {
            return;
        }

        if (_compiledProjectShadersByFile[li].TryGetValue(rec.CanonicalFile, out CompiledProjectShaderEntry? owner))
        {
            for (int k = owner.AssetKeys.Count - 1; k >= 0; k--)
            {
                if (owner.AssetKeys[k].KeyHash == rec.KeyHash)
                {
                    owner.AssetKeys.RemoveAt(k);
                }
            }
        }
    }

    private bool TryRegisterGpuShaderAliasSlot(CompiledProjectShaderEntry entry, StringId aliasId, bool isPrimary)
    {
        if (!HasAttachedGpu || _gpu->Shaders == null || _gpu->MaxShaders <= 0)
        {
            return false;
        }

        // Check if aliasId is already present in GpuContext.Shaders for the same layout
        int existingSlotIdx = -1;
        for (int i = 0; i < _gpu->MaxShaders; i++)
        {
            if (_gpu->Shaders[i].Alive != 0 &&
                _gpu->Shaders[i].Name == aliasId &&
                _gpu->Shaders[i].Layout == entry.Layout)
            {
                existingSlotIdx = i;
                break;
            }
        }

        if (existingSlotIdx >= 0)
        {
            if (_gpu->Shaders[existingSlotIdx].Handle == entry.Handle)
            {
                if (isPrimary)
                {
                    for (int i = 0; i < entry.GpuAliasSlots.Count; i++)
                    {
                        GpuShaderAliasRecord rec = entry.GpuAliasSlots[i];
                        if (rec.SlotIndex == existingSlotIdx && !rec.IsPrimary)
                        {
                            entry.GpuAliasSlots[i] = new GpuShaderAliasRecord(rec.SlotIndex, rec.KeyHash, isPrimary: true);
                            break;
                        }
                    }
                }

                return true;
            }

            if (!isPrimary)
            {
                return false;
            }

            if (!ReclaimConflictingTier2GpuAlias(aliasId, entry.Layout, exceptHandle: entry.Handle))
            {
                return false;
            }
        }

        int freeCount = CountFreeGpuShaderSlots();
        if (!isPrimary && freeCount <= MinReservedGpuSlotsForTier2)
        {
            return false;
        }

        if (freeCount <= 0 && isPrimary)
        {
            EnsureFreeGpuSlotsForCompile(minFreeSlots: 1);
        }

        // Allocate lightweight alias slots from the end of GpuContext.Shaders backwards so real compiled shaders
        // stay at low indices and primary keys always win in AuthoringJsonHelper.ResolveShaderByName.
        int slotIdx = -1;
        for (int i = _gpu->MaxShaders - 1; i >= 0; i--)
        {
            if (_gpu->Shaders[i].Alive == 0)
            {
                slotIdx = i;
                break;
            }
        }

        if (slotIdx < 0)
        {
            return false;
        }

        // All GPU shader/pipeline pointers stay nint.Zero so GpuSystem.Dispose never double-releases anything.
        _gpu->Shaders[slotIdx] = new GpuShaderSlot
        {
            Handle = entry.Handle,
            Name = aliasId,
            Layout = entry.Layout,
            Alive = 1,
        };
        entry.GpuAliasSlots.Add(new GpuShaderAliasRecord(slotIdx, aliasId, isPrimary));
        return true;
    }

    private int CountFreeGpuShaderSlots()
    {
        if (!HasAttachedGpu || _gpu->Shaders == null || _gpu->MaxShaders <= 0)
        {
            return 0;
        }

        int free = 0;
        for (int i = 0; i < _gpu->MaxShaders; i++)
        {
            if (_gpu->Shaders[i].Alive == 0)
            {
                free++;
            }
        }

        return free;
    }

    private void EnsureFreeGpuSlotsForCompile(int minFreeSlots)
    {
        if (!HasAttachedGpu || _gpu->Shaders == null || _gpu->MaxShaders <= 0)
        {
            return;
        }

        int free = CountFreeGpuShaderSlots();
        if (free >= minFreeSlots)
        {
            return;
        }

        for (int li = 0; li < ShaderLayoutCount && free < minFreeSlots; li++)
        {
            foreach (CompiledProjectShaderEntry entry in _compiledProjectShadersByFile[li].Values)
            {
                for (int i = entry.GpuAliasSlots.Count - 1; i >= 0 && free < minFreeSlots; i--)
                {
                    GpuShaderAliasRecord rec = entry.GpuAliasSlots[i];
                    if (rec.IsPrimary)
                    {
                        continue;
                    }

                    if ((uint)rec.SlotIndex < (uint)_gpu->MaxShaders)
                    {
                        ref GpuShaderSlot slot = ref _gpu->Shaders[rec.SlotIndex];
                        if (slot.Alive != 0 &&
                            slot.Handle == entry.Handle &&
                            slot.VertexShader == nint.Zero &&
                            slot.FragmentShader == nint.Zero)
                        {
                            slot = default;
                            free++;
                        }
                    }

                    entry.GpuAliasSlots.RemoveAt(i);
                }
            }
        }
    }

    private bool ReclaimConflictingTier2GpuAlias(StringId keyHash, ShaderVertexLayout layout, ShaderHandle exceptHandle)
    {
        if (!HasAttachedGpu || _gpu->Shaders == null || _gpu->MaxShaders <= 0)
        {
            return false;
        }

        int layoutIdx = (int)layout;
        if ((uint)layoutIdx >= (uint)ShaderLayoutCount)
        {
            return false;
        }

        bool reclaimed = false;
        foreach (CompiledProjectShaderEntry entry in _compiledProjectShadersByFile[layoutIdx].Values)
        {
            if (entry.Handle == exceptHandle || entry.Layout != layout)
            {
                continue;
            }

            for (int i = entry.GpuAliasSlots.Count - 1; i >= 0; i--)
            {
                GpuShaderAliasRecord rec = entry.GpuAliasSlots[i];
                if (rec.KeyHash != keyHash || rec.IsPrimary)
                {
                    continue;
                }

                if ((uint)rec.SlotIndex < (uint)_gpu->MaxShaders)
                {
                    ref GpuShaderSlot slot = ref _gpu->Shaders[rec.SlotIndex];
                    if (slot.Alive != 0 &&
                        slot.Handle == entry.Handle &&
                        slot.VertexShader == nint.Zero &&
                        slot.FragmentShader == nint.Zero)
                    {
                        slot = default;
                    }
                }

                entry.GpuAliasSlots.RemoveAt(i);
                reclaimed = true;
            }
        }

        return reclaimed;
    }

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc)
    {
        PreviewBundle = BundleId.Create(1u, 1u);
        ProjectBundle = BundleId.Create(2u, 1u);

        WhiteTexture = TextureLoader.CreateSolidColor(
            Color32.White,
            ref alloc.Persistent,
            ref world.Assets,
            PreviewBundle,
            StringId.Hash(WhiteTextureName));

        CheckerTexture = CreateCheckerTexture(
            128,
            16,
            ref alloc.Persistent,
            ref world.Assets,
            PreviewBundle,
            StringId.Hash(CheckerTextureName));

        RadialGlowTexture = TextureLoader.CreateRadialGlow(
            64,
            ref alloc.Persistent,
            ref world.Assets,
            PreviewBundle,
            StringId.Hash(GlowTextureName));

        DefaultFont = SdfFontLoader.BakeSdfFromSystemOrFile(
            preferredTtfPath: null,
            ref alloc.Persistent,
            ref world.Assets,
            PreviewBundle,
            StringId.Hash(DefaultFontName),
            pixelSize: 42f,
            atlasSize: 512,
            sdfPadding: 6);

        // Register built-in preview PBR glTF models
        byte[] boxGlb = GlbBuilder.BuildGlb(GlbBuilder.CreateBoxSpec(Vec3.One, ColorF.White, metallic: 0.12f, roughness: 0.50f));
        BoxGltf = GltfLoader.LoadFromMemory(boxGlb, null, ref alloc.Persistent, ref alloc.Scratch, ref world.Assets, ref world.Animations, PreviewBundle, StringId.Hash(PreviewBoxAsset));

        byte[] crystalGlb = GlbBuilder.BuildGlb(GlbBuilder.CreateCrystalSpec(0.55f, 1.8f, ColorF.White, new Vec3(0.18f, 0.36f, 0.52f), skinned: false));
        CrystalGltf = GltfLoader.LoadFromMemory(crystalGlb, null, ref alloc.Persistent, ref alloc.Scratch, ref world.Assets, ref world.Animations, PreviewBundle, StringId.Hash(PreviewCrystalAsset));

        byte[] sphereGlb = GlbBuilder.BuildGlb(CreateUvSphereSpec(0.65f, 16, 12, ColorF.White, metallic: 0.35f, roughness: 0.25f));
        SphereGltf = GltfLoader.LoadFromMemory(sphereGlb, null, ref alloc.Persistent, ref alloc.Scratch, ref world.Assets, ref world.Animations, PreviewBundle, StringId.Hash(PreviewSphereAsset));

        byte[] pillarGlb = GlbBuilder.BuildGlb(GlbBuilder.CreateBoxSpec(new Vec3(0.75f, 2.4f, 0.75f), new ColorF(0.72f, 0.78f, 0.86f, 1f), metallic: 0.55f, roughness: 0.28f));
        PillarGltf = GltfLoader.LoadFromMemory(pillarGlb, null, ref alloc.Persistent, ref alloc.Scratch, ref world.Assets, ref world.Animations, PreviewBundle, StringId.Hash(PreviewPillarAsset));

        // Checkerboard ground plane mesh & material for VFX/Look stage
        CreateFloorMeshAndMaterial(ref world, ref alloc.Persistent);
    }

    /// <summary>
    /// Refreshes the in-memory index of <c>raw_assets/&lt;bundle&gt;/</c> + <c>pack.json</c> and raw-absent
    /// <c>bundles/*.bpack</c> files for <paramref name="projectRoot"/> (event-driven; never called per-frame).
    /// </summary>
    public void RefreshProjectIndex(string projectRoot)
    {
        string normalizedRoot = NormalizeProjectRoot(projectRoot);
        bool switchedProject = !string.IsNullOrEmpty(_indexedProjectRoot) &&
            !string.Equals(_indexedProjectRoot, normalizedRoot, s_pathComparison);
        if (switchedProject && CompiledProjectShaderCount > 0)
        {
            _ = InvalidateProjectShaders(changedPath: null);
        }

        BuildProjectAssetIndexInto(normalizedRoot, _projectIndex);
        _indexedProjectRoot = normalizedRoot;
        _indexRevision++;
        _failedAssetKeys.Clear();
        ClearFailedShaders();
    }

    /// <summary>
    /// Refreshes the project index and synchronizes live <see cref="SpriteRegionData"/> 9-slice borders &amp; pivots
    /// (unloading stale project assets cleanly if <paramref name="projectRoot"/> switched to a different project,
    /// if <paramref name="reloadLoadedAssets"/> is <see langword="true"/>, or if structural metadata / loaded files changed).
    /// </summary>
    public void RefreshProjectIndex(string projectRoot, ref EngineWorld world, bool reloadLoadedAssets = false)
    {
        string normalizedRoot = NormalizeProjectRoot(projectRoot);
        bool hasLoadedState = HasLoadedProjectState();
        bool switchedLoadedProject = hasLoadedState &&
            (string.IsNullOrEmpty(_loadedAssetsProjectRoot) ||
             !string.Equals(_loadedAssetsProjectRoot, normalizedRoot, s_pathComparison));
        bool switchedIndexedProject = !string.IsNullOrEmpty(_indexedProjectRoot) &&
            !string.Equals(_indexedProjectRoot, normalizedRoot, s_pathComparison);

        if (switchedLoadedProject || switchedIndexedProject || reloadLoadedAssets)
        {
            UnloadProjectAssets(ref world);
            RefreshProjectIndex(normalizedRoot);
            return;
        }

        if (!hasLoadedState)
        {
            RefreshProjectIndex(normalizedRoot);
            return;
        }

        var nextIndex = new ProjectAssetIndex();
        BuildProjectAssetIndexInto(normalizedRoot, nextIndex);
        bool requiresReload = HasStructuralIndexChange(_projectIndex, nextIndex) || HaveLoadedFilesChangedOnDisk();
        CopyIndexInto(nextIndex, _projectIndex);
        _indexedProjectRoot = normalizedRoot;
        _indexRevision++;
        _failedAssetKeys.Clear();
        ClearFailedShaders();

        if (requiresReload)
        {
            UnloadProjectAssets(ref world);
        }
        else
        {
            _ = SyncRegisteredSpriteRegionMetadata(ref world);
        }
    }

    /// <summary>
    /// Targeted hot-reload index refresh: keeps fast in-place <see cref="SpriteRegionData"/> updates for
    /// slice/pivot-only <c>pack.json</c> edits, avoids thrashing when unrelated unloaded files change, and
    /// cleanly unloads/reloads project assets whenever a loaded media file (even on same-size/same-tick
    /// overwrites) or structural index metadata changes.
    /// </summary>
    public void RefreshProjectIndexForHotReload(
        string projectRoot,
        IReadOnlyList<string>? changedPaths,
        ref EngineWorld world,
        out bool reloadedProjectAssets,
        out bool syncedRegionsInPlace,
        out bool workspacesNeedRefresh)
    {
        reloadedProjectAssets = false;
        syncedRegionsInPlace = false;
        workspacesNeedRefresh = false;

        string normalizedRoot = NormalizeProjectRoot(projectRoot);
        bool hasLoadedState = HasLoadedProjectState();
        bool switchedLoadedProject = hasLoadedState &&
            (string.IsNullOrEmpty(_loadedAssetsProjectRoot) ||
             !string.Equals(_loadedAssetsProjectRoot, normalizedRoot, s_pathComparison));
        bool switchedIndexedProject = !string.IsNullOrEmpty(_indexedProjectRoot) &&
            !string.Equals(_indexedProjectRoot, normalizedRoot, s_pathComparison);

        if (switchedLoadedProject || switchedIndexedProject)
        {
            UnloadProjectAssets(ref world);
            RefreshProjectIndex(normalizedRoot);
            reloadedProjectAssets = hasLoadedState;
            workspacesNeedRefresh = true;
            return;
        }

        bool changedFailedFile = false;
        if (changedPaths != null && _failedFilePaths.Count > 0)
        {
            for (int i = 0; i < changedPaths.Count; i++)
            {
                if (ContainsFailedFile(changedPaths[i]))
                {
                    changedFailedFile = true;
                    break;
                }
            }
        }

        var nextIndex = new ProjectAssetIndex();
        BuildProjectAssetIndexInto(normalizedRoot, nextIndex);
        bool structuralChange = HasStructuralIndexChange(_projectIndex, nextIndex);

        if (!hasLoadedState)
        {
            CopyIndexInto(nextIndex, _projectIndex);
            _indexedProjectRoot = normalizedRoot;
            _indexRevision++;
            _failedAssetKeys.Clear();
            ClearFailedShaders();
            workspacesNeedRefresh = structuralChange || changedFailedFile;
            return;
        }

        bool changedLoadedFile = false;
        if (changedPaths != null)
        {
            for (int i = 0; i < changedPaths.Count; i++)
            {
                if (ContainsLoadedFile(changedPaths[i]))
                {
                    changedLoadedFile = true;
                    break;
                }
            }
        }

        bool requiresReload = changedLoadedFile ||
                              changedFailedFile ||
                              structuralChange ||
                              HaveLoadedFilesChangedOnDisk();
        CopyIndexInto(nextIndex, _projectIndex);
        _indexedProjectRoot = normalizedRoot;
        _indexRevision++;
        _failedAssetKeys.Clear();
        ClearFailedShaders();

        if (requiresReload)
        {
            UnloadProjectAssets(ref world);
            reloadedProjectAssets = true;
            workspacesNeedRefresh = true;
        }
        else
        {
            syncedRegionsInPlace = SyncRegisteredSpriteRegionMetadata(ref world);
            workspacesNeedRefresh = syncedRegionsInPlace;
        }
    }

    /// <summary>
    /// Unloads all project-owned preview assets from <paramref name="world"/> and disposes all project arenas
    /// without disturbing the built-in procedural <see cref="PreviewBundle"/> assets.
    /// </summary>
    public void UnloadProjectAssets(ref EngineWorld world)
    {
        if (ProjectBundle.IsValid)
        {
            if (world.Assets.MaxFonts > 0 && world.Assets.Meshes != null)
            {
                AssetSystem.UnloadByBundle(ref world.Assets, ProjectBundle);
            }

            if (world.Animations.MaxClips > 0 && world.Animations.Clips != null)
            {
                AnimationSystem.UnregisterByBundle(ref world.Animations, ProjectBundle);
            }

            if (world.Rigs.MaxAssets > 0 && world.Rigs.Assets != null)
            {
                Rig2DSystem.UnregisterByBundle(ref world.Rigs, ProjectBundle);
            }

            ProjectBundle = BundleId.Create(2u, HandlePacking.NextGeneration(ProjectBundle.Generation));
        }

        ReleaseProjectShaders(ref world);
        DisposeProjectArenasOnly();
        _loadedAssetKeys.Clear();
        _failedAssetKeys.Clear();
        _failedFilePaths.Clear();
        _loadedRegionTexturesByFile.Clear();
        _registeredProjectRegions.Clear();
        _loadedBpackPaths.Clear();
        _loadedFileStamps.Clear();
        _loadedAssetsProjectRoot = string.Empty;
    }

    /// <summary>
    /// Releases both project-owned arenas/assets and procedural <see cref="PreviewBundle"/> resources cleanly.
    /// </summary>
    public void Dispose(ref EngineWorld world)
    {
        UnloadProjectAssets(ref world);

        if (PreviewBundle.IsValid)
        {
            if (world.Assets.MaxFonts > 0 && world.Assets.Meshes != null)
            {
                AssetSystem.UnloadByBundle(ref world.Assets, PreviewBundle);
            }

            if (world.Animations.MaxClips > 0 && world.Animations.Clips != null)
            {
                AnimationSystem.UnregisterByBundle(ref world.Animations, PreviewBundle);
            }

            if (world.Rigs.MaxAssets > 0 && world.Rigs.Assets != null)
            {
                Rig2DSystem.UnregisterByBundle(ref world.Rigs, PreviewBundle);
            }
        }

        _projectIndex.Clear();
        _indexedProjectRoot = string.Empty;
        _loadedAssetsProjectRoot = string.Empty;
        _gpu = null;
    }

    /// <summary>
    /// Resolves a browser/relative image path or canonical key into its canonical packed runtime key
    /// and whether <c>pack.json</c> marks it as standalone (<c>"atlas": false</c>).
    /// </summary>
    public void ResolveSpriteAssignment(string projectRoot, string rawOrCanonicalKey, out string canonicalKey, out bool isStandalone)
    {
        canonicalKey = string.Empty;
        isStandalone = false;

        if (string.IsNullOrWhiteSpace(rawOrCanonicalKey))
        {
            return;
        }

        EnsureIndexForRootNoWorld(projectRoot);
        ResolveSpriteAssignmentCore(projectRoot, rawOrCanonicalKey, out canonicalKey, out isStandalone);
    }

    /// <summary>
    /// Resolves a browser/relative image path or canonical key into its canonical packed runtime key
    /// while ensuring any loaded project assets in <paramref name="world"/> stay synchronized with <paramref name="projectRoot"/>.
    /// </summary>
    public void ResolveSpriteAssignment(string projectRoot, string rawOrCanonicalKey, ref EngineWorld world, out string canonicalKey, out bool isStandalone)
    {
        canonicalKey = string.Empty;
        isStandalone = false;

        if (string.IsNullOrWhiteSpace(rawOrCanonicalKey))
        {
            return;
        }

        EnsureIndexForRoot(projectRoot, ref world);
        ResolveSpriteAssignmentCore(projectRoot, rawOrCanonicalKey, out canonicalKey, out isStandalone);
    }

    private void ResolveSpriteAssignmentCore(string projectRoot, string rawOrCanonicalKey, out string canonicalKey, out bool isStandalone)
    {
        string trimmed = rawOrCanonicalKey.Trim();
        string normRel = NormalizeRelativeKey(trimmed);

        if (_projectIndex.SpritesByKey.TryGetValue(normRel, out IndexedProjectAsset byKey))
        {
            canonicalKey = byKey.CanonicalKey;
            isStandalone = byKey.OptOutAtlas;
            return;
        }

        if (_projectIndex.ByProjectRelPath.TryGetValue(normRel, out IndexedProjectAsset byRel) &&
            byRel.Kind == ProjectIndexedAssetKind.Sprite)
        {
            canonicalKey = byRel.CanonicalKey;
            isStandalone = byRel.OptOutAtlas;
            return;
        }

        string? resolvedFile = ResolveAssetFilePath(projectRoot, trimmed);
        if (resolvedFile != null &&
            _projectIndex.ByFullPath.TryGetValue(resolvedFile, out IndexedProjectAsset byFull) &&
            byFull.Kind == ProjectIndexedAssetKind.Sprite)
        {
            canonicalKey = byFull.CanonicalKey;
            isStandalone = byFull.OptOutAtlas;
            return;
        }

        canonicalKey = normRel;
        isStandalone = false;
    }

    public bool TryEnsureProjectGltfLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        if (AssetSystem.FindGltf(in world.Assets, id).IsValid)
        {
            return true;
        }

        string cacheKey = "gltf:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        string? fullPath = null;
        string normKey = NormalizeRelativeKey(assetKey);
        if (_projectIndex.GltfsByKey.TryGetValue(assetKey, out IndexedProjectAsset indexed) ||
            (!string.Equals(normKey, assetKey, StringComparison.Ordinal) && _projectIndex.GltfsByKey.TryGetValue(normKey, out indexed)))
        {
            fullPath = indexed.FullPath;
        }
        else if (_projectIndex.ByProjectRelPath.TryGetValue(normKey, out IndexedProjectAsset legacyIndexed) &&
                 legacyIndexed.Kind == ProjectIndexedAssetKind.GltfModel)
        {
            fullPath = legacyIndexed.FullPath;
        }
        else
        {
            string? resolved = ResolveAssetFilePath(projectRoot, assetKey);
            if (resolved != null && IsGltfExtension(Path.GetExtension(resolved)))
            {
                fullPath = resolved;
            }
        }

        if (fullPath != null && File.Exists(fullPath))
        {
            if (TryLoadGltfIntoProjectArena(fullPath, id, ref world, ref alloc.Scratch))
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }

            RecordFailedFilePath(fullPath);
            RecordGltfCompanionFileStamps(fullPath, recordAsFailed: true);
            _failedAssetKeys.Add(cacheKey);
            return false;
        }

        if (EnsureFallbackBpacksLoaded(ref world, ref alloc.Scratch) &&
            AssetSystem.FindGltf(in world.Assets, id).IsValid)
        {
            _loadedAssetKeys.Add(cacheKey);
            return true;
        }

        _failedAssetKeys.Add(cacheKey);
        return false;
    }

    /// <summary>
    /// Ensures a sprite asset (used by <c>LevelObjectKind.Sprite</c> or particle emitters) is loaded into
    /// <paramref name="world"/> with full <c>pack.json</c> parity: registers <see cref="SpriteRegionData"/>
    /// (including 9-slice borders &amp; pivot) for atlased sprites, or standalone <see cref="TextureHandle"/>
    /// when <c>pack.json</c> specifies <c>"atlas": false</c>.
    /// </summary>
    public bool TryEnsureProjectSpriteLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        if (AssetSystem.TryFindSpriteRegion(in world.Assets, id, out _) ||
            AssetSystem.FindTexture(in world.Assets, id).IsValid)
        {
            return true;
        }

        string spriteCacheKey = "sprite:" + assetKey;
        if (_loadedAssetKeys.Contains(spriteCacheKey) || _failedAssetKeys.Contains(spriteCacheKey))
        {
            return false;
        }

        if (TryResolveSpriteEntry(projectRoot, assetKey, out IndexedProjectAsset entry, out string? looseFilePath, out _))
        {
            bool loaded = entry.Kind == ProjectIndexedAssetKind.Sprite && entry.OptOutAtlas
                ? TryEnsureProjectTextureLoadedCore(projectRoot, assetKey, entry, entry.FullPath, ref world, ref alloc.Scratch)
                : TryEnsureProjectSpriteRegionLoadedCore(projectRoot, assetKey, entry, looseFilePath, ref world, ref alloc.Scratch);
            if (loaded)
            {
                _loadedAssetKeys.Add(spriteCacheKey);
                return true;
            }

            _failedAssetKeys.Add(spriteCacheKey);
            return false;
        }

        if (EnsureFallbackBpacksLoaded(ref world, ref alloc.Scratch) &&
            (AssetSystem.TryFindSpriteRegion(in world.Assets, id, out _) ||
             AssetSystem.FindTexture(in world.Assets, id).IsValid))
        {
            _loadedAssetKeys.Add(spriteCacheKey);
            return true;
        }

        _failedAssetKeys.Add(spriteCacheKey);
        _failedAssetKeys.Add("region:" + assetKey);
        _failedAssetKeys.Add("tex:" + assetKey);
        return false;
    }

    public bool TryEnsureProjectSpriteRegionLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        return TryEnsureProjectSpriteRegionLoadedWithScratch(projectRoot, assetKey, ref world, ref alloc.Scratch);
    }

    internal bool TryEnsureProjectSpriteRegionLoadedOptionalScratch(string projectRoot, string assetKey, ref EngineWorld world)
    {
        LinearArena tempScratch = default;
        try
        {
            return TryEnsureProjectSpriteRegionLoadedCoreOptional(projectRoot, assetKey, ref world, ref tempScratch);
        }
        finally
        {
            if (tempScratch.IsValid)
            {
                tempScratch.Dispose();
            }
        }
    }

    private bool TryEnsureProjectSpriteRegionLoadedWithScratch(string projectRoot, string assetKey, ref EngineWorld world, ref LinearArena scratch)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        if (AssetSystem.TryFindSpriteRegion(in world.Assets, id, out _))
        {
            return true;
        }

        string cacheKey = "region:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        if (TryResolveSpriteEntry(projectRoot, assetKey, out IndexedProjectAsset entry, out string? looseFilePath, out _))
        {
            // Strict runtime parity: sprites marked "atlas": false in pack.json are standalone textures, not SpriteRegions.
            if (entry.Kind == ProjectIndexedAssetKind.Sprite && entry.OptOutAtlas)
            {
                _failedAssetKeys.Add(cacheKey);
                return false;
            }

            return TryEnsureProjectSpriteRegionLoadedCore(projectRoot, assetKey, entry, looseFilePath, ref world, ref scratch);
        }

        if (EnsureFallbackBpacksLoaded(ref world, ref scratch) &&
            AssetSystem.TryFindSpriteRegion(in world.Assets, id, out _))
        {
            _loadedAssetKeys.Add(cacheKey);
            return true;
        }

        _failedAssetKeys.Add(cacheKey);
        return false;
    }

    private bool TryEnsureProjectSpriteRegionLoadedCoreOptional(string projectRoot, string assetKey, ref EngineWorld world, ref LinearArena lazyScratch)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        if (AssetSystem.TryFindSpriteRegion(in world.Assets, id, out _))
        {
            return true;
        }

        string cacheKey = "region:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        if (TryResolveSpriteEntry(projectRoot, assetKey, out IndexedProjectAsset entry, out string? looseFilePath, out _))
        {
            if (entry.Kind == ProjectIndexedAssetKind.Sprite && entry.OptOutAtlas)
            {
                _failedAssetKeys.Add(cacheKey);
                return false;
            }

            return TryEnsureProjectSpriteRegionLoadedCore(projectRoot, assetKey, entry, looseFilePath, ref world, ref lazyScratch);
        }

        if (HasUnloadedFallbackBpacks())
        {
            if (!lazyScratch.IsValid)
            {
                lazyScratch = LinearArena.Create(8u * 1024u * 1024u, StringId.Hash("PreviewStageLazyScratch").Value);
            }

            if (EnsureFallbackBpacksLoaded(ref world, ref lazyScratch) &&
                AssetSystem.TryFindSpriteRegion(in world.Assets, id, out _))
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }
        }

        _failedAssetKeys.Add(cacheKey);
        return false;
    }

    public bool TryEnsureProjectTextureLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        if (AssetSystem.FindTexture(in world.Assets, id).IsValid)
        {
            return true;
        }

        string cacheKey = "tex:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        if (TryResolveSpriteEntry(projectRoot, assetKey, out IndexedProjectAsset entry, out string? looseFilePath, out bool matchedByCanonicalKey))
        {
            // Strict runtime parity: canonical keys of atlased (!OptOutAtlas) sprites live only in SpriteRegions,
            // never in TextureByName. Keep legacy raw_assets/... path fallback only when matched via path.
            if (matchedByCanonicalKey && entry.Kind == ProjectIndexedAssetKind.Sprite && !entry.OptOutAtlas)
            {
                _failedAssetKeys.Add(cacheKey);
                return false;
            }

            string? targetPath = entry.Kind == ProjectIndexedAssetKind.Sprite ? entry.FullPath : looseFilePath;
            if (targetPath != null)
            {
                return TryEnsureProjectTextureLoadedCore(projectRoot, assetKey, entry, targetPath, ref world, ref alloc.Scratch);
            }
        }

        if (EnsureFallbackBpacksLoaded(ref world, ref alloc.Scratch) &&
            AssetSystem.FindTexture(in world.Assets, id).IsValid)
        {
            _loadedAssetKeys.Add(cacheKey);
            return true;
        }

        _failedAssetKeys.Add(cacheKey);
        return false;
    }

    public bool TryEnsureProjectFontLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        return TryEnsureProjectFontLoadedWithScratch(projectRoot, assetKey, ref world, ref alloc.Scratch);
    }

    internal bool TryEnsureProjectFontLoadedOptionalScratch(string projectRoot, string assetKey, ref EngineWorld world)
    {
        LinearArena tempScratch = default;
        try
        {
            return TryEnsureProjectFontLoadedCoreOptional(projectRoot, assetKey, ref world, ref tempScratch);
        }
        finally
        {
            if (tempScratch.IsValid)
            {
                tempScratch.Dispose();
            }
        }
    }

    private bool TryEnsureProjectFontLoadedWithScratch(string projectRoot, string assetKey, ref EngineWorld world, ref LinearArena scratch)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        if (AssetSystem.FindFont(in world.Assets, id).IsValid)
        {
            return true;
        }

        string cacheKey = "font:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        if (TryResolveFontEntry(projectRoot, assetKey, out IndexedProjectAsset entry, out string? fullPath) &&
            fullPath != null &&
            File.Exists(fullPath))
        {
            float pxSize = entry.Kind == ProjectIndexedAssetKind.Font && float.IsFinite(entry.FontPixelSize) && entry.FontPixelSize > 0f
                ? entry.FontPixelSize
                : 64f;
            int atlasSize = entry.Kind == ProjectIndexedAssetKind.Font && entry.FontAtlasSize >= 16 && entry.FontAtlasSize <= 16384
                ? entry.FontAtlasSize
                : 1024;
            int sdfPad = entry.Kind == ProjectIndexedAssetKind.Font && entry.FontSdfPadding > 0
                ? entry.FontSdfPadding
                : 8;

            if (TryLoadFontIntoProjectArena(fullPath, id, pxSize, atlasSize, sdfPad, ref world))
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }

            RecordFailedFilePath(fullPath);
            _failedAssetKeys.Add(cacheKey);
            return false;
        }

        if (EnsureFallbackBpacksLoaded(ref world, ref scratch) &&
            AssetSystem.FindFont(in world.Assets, id).IsValid)
        {
            _loadedAssetKeys.Add(cacheKey);
            return true;
        }

        _failedAssetKeys.Add(cacheKey);
        return false;
    }

    private bool TryEnsureProjectFontLoadedCoreOptional(string projectRoot, string assetKey, ref EngineWorld world, ref LinearArena lazyScratch)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        if (AssetSystem.FindFont(in world.Assets, id).IsValid)
        {
            return true;
        }

        string cacheKey = "font:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        if (TryResolveFontEntry(projectRoot, assetKey, out IndexedProjectAsset entry, out string? fullPath) &&
            fullPath != null &&
            File.Exists(fullPath))
        {
            float pxSize = entry.Kind == ProjectIndexedAssetKind.Font && float.IsFinite(entry.FontPixelSize) && entry.FontPixelSize > 0f
                ? entry.FontPixelSize
                : 64f;
            int atlasSize = entry.Kind == ProjectIndexedAssetKind.Font && entry.FontAtlasSize >= 16 && entry.FontAtlasSize <= 16384
                ? entry.FontAtlasSize
                : 1024;
            int sdfPad = entry.Kind == ProjectIndexedAssetKind.Font && entry.FontSdfPadding > 0
                ? entry.FontSdfPadding
                : 8;

            if (TryLoadFontIntoProjectArena(fullPath, id, pxSize, atlasSize, sdfPad, ref world))
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }

            RecordFailedFilePath(fullPath);
            _failedAssetKeys.Add(cacheKey);
            return false;
        }

        if (HasUnloadedFallbackBpacks())
        {
            if (!lazyScratch.IsValid)
            {
                lazyScratch = LinearArena.Create(8u * 1024u * 1024u, StringId.Hash("PreviewStageLazyScratch").Value);
            }

            if (EnsureFallbackBpacksLoaded(ref world, ref lazyScratch) &&
                AssetSystem.FindFont(in world.Assets, id).IsValid)
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }
        }

        _failedAssetKeys.Add(cacheKey);
        return false;
    }

    public bool TryEnsureProjectRig2DLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        EnsureIndexForRoot(projectRoot, ref world);

        StringId id = StringId.Hash(assetKey);
        Rig2DAssetHandle existing = Rig2DSystem.FindAsset(in world.Rigs, id);
        if (existing.IsValid)
        {
            return true;
        }

        string cacheKey = "rig2d:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        string? fullPath = null;
        string normKey = NormalizeRelativeKey(assetKey);
        if (_projectIndex.RigsByKey.TryGetValue(assetKey, out IndexedProjectAsset indexed) ||
            (!string.Equals(normKey, assetKey, StringComparison.Ordinal) && _projectIndex.RigsByKey.TryGetValue(normKey, out indexed)))
        {
            fullPath = indexed.FullPath;
        }
        else if (_projectIndex.ByProjectRelPath.TryGetValue(normKey, out IndexedProjectAsset legacyIndexed) &&
                 legacyIndexed.Kind == ProjectIndexedAssetKind.Rig2D)
        {
            fullPath = legacyIndexed.FullPath;
        }
        else
        {
            string? resolved = ResolveAssetFilePath(projectRoot, assetKey);
            if (resolved != null && IsRig2DFile(resolved))
            {
                fullPath = resolved;
            }
        }

        if (fullPath != null && File.Exists(fullPath))
        {
            try
            {
                byte[] brigBytes = fullPath.EndsWith(".brig", StringComparison.OrdinalIgnoreCase)
                    ? File.ReadAllBytes(fullPath)
                    : Rig2DCompiler.CompileFromFile(fullPath);

                Rig2DAssetHandle handle = TryLoadRig2DIntoProjectArena(brigBytes, id, ref world);
                if (handle.IsValid)
                {
                    RecordLoadedFileStamp(fullPath);
                    PreloadRig2DPartRegions(projectRoot, fullPath, handle, ref world, ref alloc.Scratch);
                    _loadedAssetKeys.Add(cacheKey);
                    return true;
                }

                RecordFailedFilePath(fullPath);
                _failedAssetKeys.Add(cacheKey);
                return false;
            }
            catch
            {
                RecordFailedFilePath(fullPath);
                _failedAssetKeys.Add(cacheKey);
                return false;
            }
        }

        if (EnsureFallbackBpacksLoaded(ref world, ref alloc.Scratch) &&
            Rig2DSystem.FindAsset(in world.Rigs, id).IsValid)
        {
            _loadedAssetKeys.Add(cacheKey);
            return true;
        }

        _failedAssetKeys.Add(cacheKey);
        return false;
    }

    /// <summary>
    /// Resolves a project file path safely with strict cross-OS containment:
    /// normalizes <c>\</c> to <c>/</c> on non-Windows, rejects <c>\0</c>, partially-rooted paths,
    /// Windows drive prefixes on non-Windows, <c>..</c> traversal escaping <paramref name="projectRoot"/>,
    /// and never falls back to the process current working directory.
    /// </summary>
    public static string? ResolveAssetFilePath(string projectRoot, string assetKey, bool allowExternalAbsolute = false)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return null;
        }

        string trimmed = assetKey.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            return null;
        }

        // Reject Windows drive-letter paths on non-Windows (e.g. "C:\foo" or "C:foo")
        if (!OperatingSystem.IsWindows() &&
            trimmed.Length >= 2 &&
            trimmed[1] == ':' &&
            char.IsLetter(trimmed[0]))
        {
            return null;
        }

        // Reject Windows root-relative ("\foo") and UNC ("\\host\share" or "//host/share") paths
        // on all OSes BEFORE normalizing '\' -> '/' on non-Windows.
        if (trimmed.StartsWith('\\') || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        string osPath = !OperatingSystem.IsWindows() && trimmed.IndexOf('\\') >= 0
            ? trimmed.Replace('\\', '/')
            : trimmed;

        bool hasRoot = !string.IsNullOrWhiteSpace(projectRoot) && projectRoot.IndexOf('\0') < 0;
        string? fullRoot = null;
        string? fullRootWithSep = null;
        if (hasRoot)
        {
            try
            {
                string osRoot = !OperatingSystem.IsWindows() && projectRoot.IndexOf('\\') >= 0
                    ? projectRoot.Replace('\\', '/')
                    : projectRoot;
                fullRoot = Path.GetFullPath(osRoot);
                fullRootWithSep = (fullRoot.EndsWith(Path.DirectorySeparatorChar) || fullRoot.EndsWith(Path.AltDirectorySeparatorChar))
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;
            }
            catch
            {
                return null;
            }
        }

        try
        {
            if (Path.IsPathRooted(osPath))
            {
                // Reject partially-rooted paths (e.g. "\foo\bar" or "C:relative" on Windows).
                if (!Path.IsPathFullyQualified(osPath))
                {
                    return null;
                }

                string fullAbs = Path.GetFullPath(osPath);
                if (!allowExternalAbsolute)
                {
                    if (fullRootWithSep == null || !fullAbs.StartsWith(fullRootWithSep, s_pathComparison))
                    {
                        return null;
                    }
                }

                return File.Exists(fullAbs) ? fullAbs : null;
            }

            // Relative paths require a valid projectRoot and must remain strictly inside it (never CWD bleed).
            if (fullRoot == null || fullRootWithSep == null)
            {
                return null;
            }

            string combined = Path.GetFullPath(Path.Combine(fullRoot, osPath));
            if (!combined.StartsWith(fullRootWithSep, s_pathComparison))
            {
                return null;
            }

            return File.Exists(combined) ? combined : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Builds a standalone <see cref="ProjectAssetIndex"/> for <paramref name="projectRoot"/> using the exact
    /// bundle-discovery and <c>pack.json</c> rules of <see cref="AssetPackBuilder.BuildPackFromDirectory"/>.
    /// </summary>
    public static ProjectAssetIndex BuildProjectAssetIndex(string projectRoot)
    {
        var index = new ProjectAssetIndex();
        BuildProjectAssetIndexInto(NormalizeProjectRoot(projectRoot), index);
        return index;
    }

    private static void BuildProjectAssetIndexInto(string normalizedRoot, ProjectAssetIndex index)
    {
        index.Clear();
        index.ProjectRoot = normalizedRoot;
        if (string.IsNullOrEmpty(normalizedRoot) || !Directory.Exists(normalizedRoot))
        {
            return;
        }

        var activeRawBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<EditorPackJob> packJobs = EditorPackController.ResolvePackJobs(normalizedRoot, out _, out _);
        for (int b = 0; b < packJobs.Count; b++)
        {
            EditorPackJob job = packJobs[b];
            activeRawBundles.Add(job.BundleName);
            IndexBundleDirectory(normalizedRoot, job.BundleName, job.InputDir, index);
        }

        // Collect raw-absent compiled bundles/<bundle>.bpack fallbacks (never shadow active raw_assets/<bundle>/).
        string bundlesDir = Path.Combine(normalizedRoot, EditorPackController.BundlesFolderName);
        if (Directory.Exists(bundlesDir))
        {
            try
            {
                string[] bpacks = Directory.GetFiles(bundlesDir, "*.bpack", SearchOption.TopDirectoryOnly);
                Array.Sort(bpacks, static (a, b) =>
                {
                    int cmp = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                    return cmp != 0 ? cmp : s_pathComparer.Compare(a, b);
                });

                for (int i = 0; i < bpacks.Length; i++)
                {
                    string bundleName = Path.GetFileNameWithoutExtension(bpacks[i]);
                    if (!string.IsNullOrWhiteSpace(bundleName) && !activeRawBundles.Contains(bundleName))
                    {
                        index.FallbackBpackPaths.Add(Path.GetFullPath(bpacks[i]));
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static void IndexBundleDirectory(string projectRoot, string bundleName, string bundleDir, ProjectAssetIndex index)
    {
        string fullBundleDir = Path.GetFullPath(bundleDir);
        string fullBundleDirWithSep = (fullBundleDir.EndsWith(Path.DirectorySeparatorChar) || fullBundleDir.EndsWith(Path.AltDirectorySeparatorChar))
            ? fullBundleDir
            : fullBundleDir + Path.DirectorySeparatorChar;
        index.IndexedBundleRoots.Add(fullBundleDirWithSep);

        ParsePackMetadataLenient(Path.Combine(fullBundleDir, "pack.json"), out PackSpriteMeta[] spriteMetas, out PackFontMeta[] fontMetas);

        var files = new List<string>(64);
        CollectBundleFiles(fullBundleDir, depth: 0, files);
        files.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : s_pathComparer.Compare(a, b);
        });

        HashSet<string>? gltfExternalImages = CollectGltfExternalTexturePaths(files);

        for (int i = 0; i < files.Count; i++)
        {
            string fullFile = Path.GetFullPath(files[i]);
            string bundleRel = Path.GetRelativePath(fullBundleDir, fullFile).Replace('\\', '/');
            if (bundleRel.Equals("pack.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string projRel = Path.GetRelativePath(projectRoot, fullFile).Replace('\\', '/');
            string ext = Path.GetExtension(fullFile).ToLowerInvariant();
            string defaultKey = StripExtension(bundleRel);

            if (IsImageExtension(ext))
            {
                if (gltfExternalImages != null && gltfExternalImages.Contains(fullFile))
                {
                    continue;
                }

                bool hasMeta = TryFindSpriteMeta(spriteMetas, bundleRel, defaultKey, out PackSpriteMeta sm);
                string finalName = (hasMeta && !string.IsNullOrEmpty(sm.Name)) ? sm.Name : defaultKey;
                bool optOutAtlas = hasMeta && sm.OptOutAtlas;
                var item = new IndexedProjectAsset(
                    canonicalKey: finalName,
                    bundleName: bundleName,
                    bundleRelativePath: bundleRel,
                    projectRelativePath: projRel,
                    fullPath: fullFile,
                    kind: ProjectIndexedAssetKind.Sprite,
                    optOutAtlas: optOutAtlas,
                    nearest: optOutAtlas && hasMeta && sm.Nearest,
                    clampEdge: !optOutAtlas || !hasMeta || sm.ClampEdge,
                    sliceBorders: optOutAtlas ? Vec4.Zero : (hasMeta ? sm.SliceBorders : Vec4.Zero),
                    pivot: (!optOutAtlas && hasMeta && sm.HasPivot) ? sm.Pivot : new Vec2(0.5f, 0.5f),
                    hasPivot: !optOutAtlas && hasMeta && sm.HasPivot);

                if (index.SpritesByKey.TryAdd(finalName, item))
                {
                    index.SpritesByKeyHash.TryAdd(StringId.Hash(finalName).Value, item);
                }
                else if (index.SpritesByKey.TryGetValue(finalName, out IndexedProjectAsset existing) &&
                         !string.Equals(existing.FullPath, item.FullPath, s_pathComparison))
                {
                    index.DuplicateKeyWarnings.Add(
                        $"Duplicate Sprite key '{finalName}': keeping '{existing.BundleName}/{existing.BundleRelativePath}', ignoring '{bundleName}/{bundleRel}' (runtime AssetRegistry uses last-loaded bundle).");
                }

                index.ByProjectRelPath.TryAdd(projRel, item);
                index.ByFullPath.TryAdd(fullFile, item);
            }
            else if (IsGltfExtension(ext))
            {
                var item = new IndexedProjectAsset(
                    canonicalKey: defaultKey,
                    bundleName: bundleName,
                    bundleRelativePath: bundleRel,
                    projectRelativePath: projRel,
                    fullPath: fullFile,
                    kind: ProjectIndexedAssetKind.GltfModel);

                if (!index.GltfsByKey.TryAdd(defaultKey, item) &&
                    index.GltfsByKey.TryGetValue(defaultKey, out IndexedProjectAsset existing) &&
                    !string.Equals(existing.FullPath, item.FullPath, s_pathComparison))
                {
                    index.DuplicateKeyWarnings.Add(
                        $"Duplicate GltfModel key '{defaultKey}': keeping '{existing.BundleName}/{existing.BundleRelativePath}', ignoring '{bundleName}/{bundleRel}' (runtime AssetRegistry uses last-loaded bundle).");
                }

                index.ByProjectRelPath.TryAdd(projRel, item);
                index.ByFullPath.TryAdd(fullFile, item);
            }
            else if (ext == ".ttf")
            {
                bool hasMeta = TryFindFontMeta(fontMetas, bundleRel, defaultKey, out PackFontMeta fm);
                string finalName = (hasMeta && !string.IsNullOrEmpty(fm.Name)) ? fm.Name : defaultKey;
                float pxSize = hasMeta && fm.PixelSize > 0f && float.IsFinite(fm.PixelSize) ? fm.PixelSize : 64f;
                int aSize = hasMeta && fm.AtlasSize >= 16 && fm.AtlasSize <= 16384 ? fm.AtlasSize : 1024;
                int sdfPad = hasMeta && fm.SdfPadding > 0 ? fm.SdfPadding : 8;

                var item = new IndexedProjectAsset(
                    canonicalKey: finalName,
                    bundleName: bundleName,
                    bundleRelativePath: bundleRel,
                    projectRelativePath: projRel,
                    fullPath: fullFile,
                    kind: ProjectIndexedAssetKind.Font,
                    fontPixelSize: pxSize,
                    fontAtlasSize: aSize,
                    fontSdfPadding: sdfPad);

                if (!index.FontsByKey.TryAdd(finalName, item) &&
                    index.FontsByKey.TryGetValue(finalName, out IndexedProjectAsset existing) &&
                    !string.Equals(existing.FullPath, item.FullPath, s_pathComparison))
                {
                    index.DuplicateKeyWarnings.Add(
                        $"Duplicate Font key '{finalName}': keeping '{existing.BundleName}/{existing.BundleRelativePath}', ignoring '{bundleName}/{bundleRel}' (runtime AssetRegistry uses last-loaded bundle).");
                }

                index.ByProjectRelPath.TryAdd(projRel, item);
                index.ByFullPath.TryAdd(fullFile, item);
            }
            else if (bundleRel.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase))
            {
                string rigKey = Rig2DCompiler.StripRig2DExtension(bundleRel);
                var item = new IndexedProjectAsset(
                    canonicalKey: rigKey,
                    bundleName: bundleName,
                    bundleRelativePath: bundleRel,
                    projectRelativePath: projRel,
                    fullPath: fullFile,
                    kind: ProjectIndexedAssetKind.Rig2D);

                if (!index.RigsByKey.TryAdd(rigKey, item) &&
                    index.RigsByKey.TryGetValue(rigKey, out IndexedProjectAsset existing) &&
                    !string.Equals(existing.FullPath, item.FullPath, s_pathComparison))
                {
                    index.DuplicateKeyWarnings.Add(
                        $"Duplicate Rig2D key '{rigKey}': keeping '{existing.BundleName}/{existing.BundleRelativePath}', ignoring '{bundleName}/{bundleRel}' (runtime AssetRegistry uses last-loaded bundle).");
                }

                index.ByProjectRelPath.TryAdd(projRel, item);
                index.ByFullPath.TryAdd(fullFile, item);
            }
        }
    }

    private static void CollectBundleFiles(string dir, int depth, List<string> output)
    {
        if (depth > MaxIndexScanDepth || output.Count >= MaxIndexedFilesPerBundle)
        {
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string fn = Path.GetFileName(file);
                if (fn.StartsWith('.') || fn.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                output.Add(file);
                if (output.Count >= MaxIndexedFilesPerBundle)
                {
                    return;
                }
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (IsIgnoredDirectoryName(name))
                {
                    continue;
                }

                CollectBundleFiles(sub, depth + 1, output);
            }
        }
        catch
        {
        }
    }

    private static HashSet<string>? CollectGltfExternalTexturePaths(List<string> files)
    {
        HashSet<string>? externalImages = null;
        for (int i = 0; i < files.Count; i++)
        {
            if (!files[i].EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                string dir = Path.GetDirectoryName(files[i]) ?? ".";
                byte[] raw = File.ReadAllBytes(files[i]);
                using JsonDocument doc = JsonDocument.Parse(StripUtf8Bom(raw), s_jsonDocOptions);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("images", out JsonElement imgs) ||
                    imgs.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement img in imgs.EnumerateArray())
                {
                    if (img.ValueKind != JsonValueKind.Object ||
                        !img.TryGetProperty("uri", out JsonElement uriEl) ||
                        uriEl.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string uri = uriEl.GetString() ?? string.Empty;
                    if (string.IsNullOrEmpty(uri) || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (PackCompressionSystem.TryResolveSafeRelativePath(dir, uri, out string fullImg))
                    {
                        externalImages ??= new HashSet<string>(s_pathComparer);
                        externalImages.Add(fullImg);
                    }
                }
            }
            catch
            {
            }
        }

        return externalImages;
    }

    private static void ParsePackMetadataLenient(string packJsonPath, out PackSpriteMeta[] sprites, out PackFontMeta[] fonts)
    {
        sprites = Array.Empty<PackSpriteMeta>();
        fonts = Array.Empty<PackFontMeta>();

        if (!File.Exists(packJsonPath))
        {
            return;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(packJsonPath);
            using JsonDocument doc = JsonDocument.Parse(StripUtf8Bom(raw), s_jsonDocOptions);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("sprites", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<PackSpriteMeta>(spEl.GetArrayLength());
                foreach (JsonElement item in spEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var sm = new PackSpriteMeta
                    {
                        RelativePath = item.TryGetProperty("path", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String
                            ? NormalizeRelativeKey(pEl.GetString() ?? string.Empty)
                            : string.Empty,
                        Name = item.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                            ? (nEl.GetString() ?? string.Empty).Trim()
                            : string.Empty,
                        OptOutAtlas = item.TryGetProperty("atlas", out JsonElement aEl) &&
                                      (aEl.ValueKind == JsonValueKind.False || (aEl.ValueKind == JsonValueKind.True && !aEl.GetBoolean())),
                        Nearest = item.TryGetProperty("nearest", out JsonElement nrEl) && nrEl.ValueKind == JsonValueKind.True,
                        ClampEdge = !item.TryGetProperty("wrap", out JsonElement wEl) || wEl.ValueKind != JsonValueKind.True,
                        SliceBorders = Vec4.Zero,
                        Pivot = new Vec2(0.5f, 0.5f),
                        HasPivot = false,
                    };

                    if (item.TryGetProperty("slice", out JsonElement slEl) &&
                        slEl.ValueKind == JsonValueKind.Array &&
                        slEl.GetArrayLength() == 4)
                    {
                        float s0 = ReadNonNegativeFloat(slEl[0], 0f);
                        float s1 = ReadNonNegativeFloat(slEl[1], 0f);
                        float s2 = ReadNonNegativeFloat(slEl[2], 0f);
                        float s3 = ReadNonNegativeFloat(slEl[3], 0f);
                        sm.SliceBorders = new Vec4(s0, s1, s2, s3);
                    }

                    if (item.TryGetProperty("pivot", out JsonElement pvEl) &&
                        pvEl.ValueKind == JsonValueKind.Array &&
                        pvEl.GetArrayLength() == 2)
                    {
                        float px = Math.Clamp(ReadFiniteFloat(pvEl[0], 0.5f), 0f, 1f);
                        float py = Math.Clamp(ReadFiniteFloat(pvEl[1], 0.5f), 0f, 1f);
                        sm.Pivot = new Vec2(px, py);
                        sm.HasPivot = true;
                    }

                    list.Add(sm);
                }

                sprites = list.ToArray();
            }

            if (root.TryGetProperty("fonts", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<PackFontMeta>(fEl.GetArrayLength());
                foreach (JsonElement item in fEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var fm = new PackFontMeta
                    {
                        RelativePath = item.TryGetProperty("path", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String
                            ? NormalizeRelativeKey(pEl.GetString() ?? string.Empty)
                            : string.Empty,
                        Name = item.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                            ? (nEl.GetString() ?? string.Empty).Trim()
                            : string.Empty,
                        PixelSize = item.TryGetProperty("pixel_size", out JsonElement psEl) ? ReadFiniteFloat(psEl, 64f) : 64f,
                        AtlasSize = item.TryGetProperty("atlas_size", out JsonElement asEl) ? ReadInt(asEl, 1024) : 1024,
                        SdfPadding = item.TryGetProperty("sdf_padding", out JsonElement sp2El) ? ReadInt(sp2El, 8) : 8,
                    };
                    list.Add(fm);
                }

                fonts = list.ToArray();
            }
        }
        catch
        {
            sprites = Array.Empty<PackSpriteMeta>();
            fonts = Array.Empty<PackFontMeta>();
        }
    }

    private static bool TryFindSpriteMeta(PackSpriteMeta[] list, string rel, string key, out PackSpriteMeta meta)
    {
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i].RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
                list[i].RelativePath.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                list[i].Name.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                meta = list[i];
                return true;
            }
        }

        meta = default;
        return false;
    }

    private static bool TryFindFontMeta(PackFontMeta[] list, string rel, string key, out PackFontMeta meta)
    {
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i].RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
                list[i].Name.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                meta = list[i];
                return true;
            }
        }

        meta = default;
        return false;
    }

    private bool HasLoadedProjectState()
    {
        return _projectArenaCount > 0 ||
               _loadedAssetKeys.Count > 0 ||
               _loadedBpackPaths.Count > 0 ||
               _loadedRegionTexturesByFile.Count > 0 ||
               _registeredProjectRegions.Count > 0 ||
               _loadedFileStamps.Count > 0 ||
               CompiledProjectShaderCount > 0 ||
               _registeredProjectShaders.Count > 0;
    }

    private bool HasUnloadedFallbackBpacks()
    {
        for (int i = 0; i < _projectIndex.FallbackBpackPaths.Count; i++)
        {
            if (!_loadedBpackPaths.Contains(_projectIndex.FallbackBpackPaths[i]))
            {
                return true;
            }
        }

        return false;
    }

    private void RecordLoadedFileStamp(string fullPath)
    {
        if (!TryCanonicalizePath(fullPath, out string canonical))
        {
            return;
        }

        try
        {
            var fi = new FileInfo(canonical);
            if (fi.Exists)
            {
                _loadedFileStamps[canonical] = new LoadedFileStamp(fi.Length, fi.LastWriteTimeUtc.Ticks);
                _failedFilePaths.Remove(canonical);
            }
        }
        catch
        {
        }
    }

    private void RecordMissingCompanionFileStamp(string fullPath)
    {
        if (TryCanonicalizePath(fullPath, out string canonical) && !_loadedFileStamps.ContainsKey(canonical))
        {
            _loadedFileStamps[canonical] = new LoadedFileStamp(-1L, -1L);
        }
    }

    private void RecordGltfCompanionFileStamps(string gltfFullPath, bool recordAsFailed = false)
    {
        if (string.IsNullOrEmpty(gltfFullPath) ||
            !gltfFullPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            string dir = Path.GetDirectoryName(gltfFullPath) ?? ".";
            byte[] raw = File.ReadAllBytes(gltfFullPath);
            using JsonDocument doc = JsonDocument.Parse(StripUtf8Bom(raw), s_jsonDocOptions);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            RecordGltfUriArrayStamps(root, "images", dir, recordAsFailed);
            RecordGltfUriArrayStamps(root, "buffers", dir, recordAsFailed);
        }
        catch
        {
        }
    }

    private void RecordGltfUriArrayStamps(JsonElement root, string propertyName, string gltfDir, bool recordAsFailed)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("uri", out JsonElement uriEl) ||
                uriEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string uri = uriEl.GetString() ?? string.Empty;
            if (string.IsNullOrEmpty(uri) || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (PackCompressionSystem.TryResolveSafeRelativePath(gltfDir, uri, out string companionFull))
            {
                if (recordAsFailed)
                {
                    RecordFailedFilePath(companionFull);
                }
                else if (File.Exists(companionFull))
                {
                    RecordLoadedFileStamp(companionFull);
                }
                else
                {
                    RecordMissingCompanionFileStamp(companionFull);
                }
            }
        }
    }

    private bool HaveLoadedFilesChangedOnDisk()
    {
        foreach (KeyValuePair<string, LoadedFileStamp> kv in _loadedFileStamps)
        {
            try
            {
                var fi = new FileInfo(kv.Key);
                if (kv.Value.Length < 0L)
                {
                    if (fi.Exists)
                    {
                        return true;
                    }

                    continue;
                }

                if (!fi.Exists ||
                    fi.Length != kv.Value.Length ||
                    fi.LastWriteTimeUtc.Ticks != kv.Value.LastWriteTicksUtc)
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasStructuralIndexChange(ProjectAssetIndex prev, ProjectAssetIndex next)
    {
        if (prev.SpritesByKey.Count != next.SpritesByKey.Count ||
            prev.GltfsByKey.Count != next.GltfsByKey.Count ||
            prev.FontsByKey.Count != next.FontsByKey.Count ||
            prev.RigsByKey.Count != next.RigsByKey.Count ||
            prev.FallbackBpackPaths.Count != next.FallbackBpackPaths.Count)
        {
            return true;
        }

        for (int i = 0; i < prev.FallbackBpackPaths.Count; i++)
        {
            if (!string.Equals(prev.FallbackBpackPaths[i], next.FallbackBpackPaths[i], s_pathComparison))
            {
                return true;
            }
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in prev.SpritesByKey)
        {
            if (!next.SpritesByKey.TryGetValue(kv.Key, out IndexedProjectAsset b))
            {
                return true;
            }

            IndexedProjectAsset a = kv.Value;
            if (!string.Equals(a.FullPath, b.FullPath, s_pathComparison) ||
                a.OptOutAtlas != b.OptOutAtlas ||
                (a.OptOutAtlas && (a.Nearest != b.Nearest || a.ClampEdge != b.ClampEdge)))
            {
                return true;
            }
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in prev.GltfsByKey)
        {
            if (!next.GltfsByKey.TryGetValue(kv.Key, out IndexedProjectAsset b) ||
                !string.Equals(kv.Value.FullPath, b.FullPath, s_pathComparison))
            {
                return true;
            }
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in prev.FontsByKey)
        {
            if (!next.FontsByKey.TryGetValue(kv.Key, out IndexedProjectAsset b))
            {
                return true;
            }

            IndexedProjectAsset a = kv.Value;
            if (!string.Equals(a.FullPath, b.FullPath, s_pathComparison) ||
                MathF.Abs(a.FontPixelSize - b.FontPixelSize) > 1e-4f ||
                a.FontAtlasSize != b.FontAtlasSize ||
                a.FontSdfPadding != b.FontSdfPadding)
            {
                return true;
            }
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in prev.RigsByKey)
        {
            if (!next.RigsByKey.TryGetValue(kv.Key, out IndexedProjectAsset b) ||
                !string.Equals(kv.Value.FullPath, b.FullPath, s_pathComparison))
            {
                return true;
            }
        }

        return false;
    }

    private static void CopyIndexInto(ProjectAssetIndex src, ProjectAssetIndex dst)
    {
        dst.Clear();
        dst.ProjectRoot = src.ProjectRoot;

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in src.SpritesByKey)
        {
            dst.SpritesByKey[kv.Key] = kv.Value;
        }

        foreach (KeyValuePair<ulong, IndexedProjectAsset> kv in src.SpritesByKeyHash)
        {
            dst.SpritesByKeyHash[kv.Key] = kv.Value;
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in src.GltfsByKey)
        {
            dst.GltfsByKey[kv.Key] = kv.Value;
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in src.FontsByKey)
        {
            dst.FontsByKey[kv.Key] = kv.Value;
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in src.RigsByKey)
        {
            dst.RigsByKey[kv.Key] = kv.Value;
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in src.ByProjectRelPath)
        {
            dst.ByProjectRelPath[kv.Key] = kv.Value;
        }

        foreach (KeyValuePair<string, IndexedProjectAsset> kv in src.ByFullPath)
        {
            dst.ByFullPath[kv.Key] = kv.Value;
        }

        for (int i = 0; i < src.IndexedBundleRoots.Count; i++)
        {
            dst.IndexedBundleRoots.Add(src.IndexedBundleRoots[i]);
        }

        for (int i = 0; i < src.FallbackBpackPaths.Count; i++)
        {
            dst.FallbackBpackPaths.Add(src.FallbackBpackPaths[i]);
        }

        for (int i = 0; i < src.DuplicateKeyWarnings.Count; i++)
        {
            dst.DuplicateKeyWarnings.Add(src.DuplicateKeyWarnings[i]);
        }
    }

    private void EnsureIndexForRoot(string projectRoot, ref EngineWorld world)
    {
        string normalizedRoot = NormalizeProjectRoot(projectRoot);
        bool loadedMismatch = HasLoadedProjectState() &&
            (string.IsNullOrEmpty(_loadedAssetsProjectRoot) ||
             !string.Equals(_loadedAssetsProjectRoot, normalizedRoot, s_pathComparison));
        if (loadedMismatch)
        {
            UnloadProjectAssets(ref world);
        }

        if (!string.Equals(_indexedProjectRoot, normalizedRoot, s_pathComparison) || _indexRevision == 0)
        {
            RefreshProjectIndex(normalizedRoot, ref world);
        }

        _loadedAssetsProjectRoot = _indexedProjectRoot;
    }

    private void EnsureIndexForRootNoWorld(string projectRoot)
    {
        string normalizedRoot = NormalizeProjectRoot(projectRoot);
        if (string.Equals(_indexedProjectRoot, normalizedRoot, s_pathComparison) && _indexRevision > 0)
        {
            return;
        }

        RefreshProjectIndex(normalizedRoot);
    }

    private bool SyncRegisteredSpriteRegionMetadata(ref EngineWorld world)
    {
        if (_registeredProjectRegions.Count == 0 || world.Assets.SpriteRegions == null)
        {
            return false;
        }

        bool anyChanged = false;
        for (int i = _registeredProjectRegions.Count - 1; i >= 0; i--)
        {
            RegisteredRegionRecord rec = _registeredProjectRegions[i];
            if ((uint)rec.SlotIndex >= (uint)world.Assets.MaxSpriteRegions)
            {
                _registeredProjectRegions.RemoveAt(i);
                continue;
            }

            ref SpriteRegionData reg = ref world.Assets.SpriteRegions[rec.SlotIndex];
            if (reg.Valid == 0 || reg.OwnerBundle != ProjectBundle)
            {
                _registeredProjectRegions.RemoveAt(i);
                continue;
            }

            if (_projectIndex.ByFullPath.TryGetValue(rec.FullPath, out IndexedProjectAsset updated) &&
                updated.Kind == ProjectIndexedAssetKind.Sprite &&
                !updated.OptOutAtlas)
            {
                bool sliceChanged = MathF.Abs(reg.SliceBorders.X - updated.SliceBorders.X) > 1e-6f ||
                                    MathF.Abs(reg.SliceBorders.Y - updated.SliceBorders.Y) > 1e-6f ||
                                    MathF.Abs(reg.SliceBorders.Z - updated.SliceBorders.Z) > 1e-6f ||
                                    MathF.Abs(reg.SliceBorders.W - updated.SliceBorders.W) > 1e-6f;
                bool pivotChanged = MathF.Abs(reg.Pivot.X - updated.Pivot.X) > 1e-6f ||
                                    MathF.Abs(reg.Pivot.Y - updated.Pivot.Y) > 1e-6f;
                if (sliceChanged || pivotChanged)
                {
                    reg.SliceBorders = updated.SliceBorders;
                    reg.Pivot = updated.Pivot;
                    anyChanged = true;
                }
            }
        }

        return anyChanged;
    }

    private bool TryResolveSpriteEntry(
        string projectRoot,
        string assetKey,
        out IndexedProjectAsset indexed,
        out string? looseFilePath,
        out bool matchedByCanonicalKey)
    {
        indexed = default;
        looseFilePath = null;
        matchedByCanonicalKey = false;

        string normKey = NormalizeRelativeKey(assetKey);
        if (_projectIndex.SpritesByKey.TryGetValue(assetKey, out indexed) ||
            (!string.Equals(normKey, assetKey, StringComparison.Ordinal) && _projectIndex.SpritesByKey.TryGetValue(normKey, out indexed)))
        {
            looseFilePath = indexed.FullPath;
            matchedByCanonicalKey = true;
            return true;
        }

        if (_projectIndex.ByProjectRelPath.TryGetValue(normKey, out IndexedProjectAsset legacyIndexed) &&
            legacyIndexed.Kind == ProjectIndexedAssetKind.Sprite)
        {
            indexed = legacyIndexed;
            looseFilePath = legacyIndexed.FullPath;
            return true;
        }

        string? resolved = ResolveAssetFilePath(projectRoot, assetKey);
        if (resolved != null && IsImageExtension(Path.GetExtension(resolved)))
        {
            if (_projectIndex.ByFullPath.TryGetValue(resolved, out IndexedProjectAsset byFull) &&
                byFull.Kind == ProjectIndexedAssetKind.Sprite)
            {
                indexed = byFull;
            }

            looseFilePath = resolved;
            return true;
        }

        return false;
    }

    private bool TryResolveFontEntry(string projectRoot, string assetKey, out IndexedProjectAsset indexed, out string? fullPath)
    {
        indexed = default;
        fullPath = null;

        string normKey = NormalizeRelativeKey(assetKey);
        if (_projectIndex.FontsByKey.TryGetValue(assetKey, out indexed) ||
            (!string.Equals(normKey, assetKey, StringComparison.Ordinal) && _projectIndex.FontsByKey.TryGetValue(normKey, out indexed)))
        {
            fullPath = indexed.FullPath;
            return true;
        }

        if (_projectIndex.ByProjectRelPath.TryGetValue(normKey, out IndexedProjectAsset legacyIndexed) &&
            legacyIndexed.Kind == ProjectIndexedAssetKind.Font)
        {
            indexed = legacyIndexed;
            fullPath = legacyIndexed.FullPath;
            return true;
        }

        string? resolved = ResolveAssetFilePath(projectRoot, assetKey);
        if (resolved != null && IsFontExtension(Path.GetExtension(resolved)))
        {
            if (_projectIndex.ByFullPath.TryGetValue(resolved, out IndexedProjectAsset byFull) &&
                byFull.Kind == ProjectIndexedAssetKind.Font)
            {
                indexed = byFull;
            }

            fullPath = resolved;
            return true;
        }

        return false;
    }

    private bool TryEnsureProjectSpriteRegionLoadedCore(
        string projectRoot,
        string assetKey,
        in IndexedProjectAsset indexed,
        string? looseFilePath,
        ref EngineWorld world,
        ref LinearArena scratch)
    {
        _ = projectRoot;
        _ = scratch;
        string? filePath = indexed.Kind == ProjectIndexedAssetKind.Sprite ? indexed.FullPath : looseFilePath;
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            _failedAssetKeys.Add("region:" + assetKey);
            return false;
        }

        StringId id = StringId.Hash(assetKey);
        Vec4 slice = indexed.Kind == ProjectIndexedAssetKind.Sprite ? indexed.SliceBorders : Vec4.Zero;
        Vec2 pivot = indexed.Kind == ProjectIndexedAssetKind.Sprite ? indexed.Pivot : new Vec2(0.5f, 0.5f);

        // Strict atlas parity with AssetPack.cs (lines 408-410, 530-531): packed atlas pages always use ClampEdge=true, NearestFilter=false.
        if (!TryGetOrLoadRegionBackingTexture(filePath, clampEdge: true, nearest: false, ref world, out TextureHandle texH, out int width, out int height))
        {
            RecordFailedFilePath(filePath);
            _failedAssetKeys.Add("region:" + assetKey);
            return false;
        }

        try
        {
            int slot = AssetSystem.RegisterSpriteRegion(ref world.Assets, new SpriteRegionData
            {
                Name = id,
                OwnerBundle = ProjectBundle,
                AtlasTexture = texH,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(width, height),
                SliceBorders = slice,
                Pivot = pivot,
            });
            _registeredProjectRegions.Add(new RegisteredRegionRecord(slot, assetKey, filePath));
            _loadedAssetKeys.Add("region:" + assetKey);
            ClearFailedFilePath(filePath);
            return true;
        }
        catch
        {
            RecordFailedFilePath(filePath);
            _failedAssetKeys.Add("region:" + assetKey);
            return false;
        }
    }

    private bool TryEnsureProjectTextureLoadedCore(
        string projectRoot,
        string assetKey,
        in IndexedProjectAsset indexed,
        string filePath,
        ref EngineWorld world,
        ref LinearArena scratch)
    {
        _ = projectRoot;
        _ = scratch;
        if (!File.Exists(filePath))
        {
            _failedAssetKeys.Add("tex:" + assetKey);
            return false;
        }

        StringId id = StringId.Hash(assetKey);
        bool clampEdge = indexed.Kind != ProjectIndexedAssetKind.Sprite || indexed.ClampEdge;
        bool nearest = indexed.Kind == ProjectIndexedAssetKind.Sprite && indexed.Nearest;

        try
        {
            byte[] encoded = File.ReadAllBytes(filePath);
            ImageResult img = ImageResult.FromMemory(encoded, ColorComponents.RedGreenBlueAlpha);
            if (img.Width <= 0 || img.Height <= 0)
            {
                RecordFailedFilePath(filePath);
                _failedAssetKeys.Add("tex:" + assetKey);
                return false;
            }

            nuint needBytes = (nuint)checked((long)img.Width * img.Height * 4L + 1024L);
            int arenaSlot = AcquireProjectArenaSlot(needBytes);
            ref LinearArena arena = ref _projectArenas[arenaSlot];
            ArenaMarker mark = arena.SaveMarker();
            try
            {
                TextureHandle handle = TextureLoader.CreateFromRgba(
                    img.Data,
                    img.Width,
                    img.Height,
                    ref arena,
                    ref world.Assets,
                    ProjectBundle,
                    id,
                    srgb: true,
                    clampEdge: clampEdge,
                    nearest: nearest);
                if (handle.IsValid)
                {
                    RecordLoadedFileStamp(filePath);
                    _loadedAssetKeys.Add("tex:" + assetKey);
                    return true;
                }

                arena.Rollback(mark);
                ReclaimEmptyProjectArenaPage(arenaSlot);
            }
            catch
            {
                arena.Rollback(mark);
                ReclaimEmptyProjectArenaPage(arenaSlot);
                throw;
            }
        }
        catch
        {
        }

        RecordFailedFilePath(filePath);
        _failedAssetKeys.Add("tex:" + assetKey);
        return false;
    }

    private bool TryGetOrLoadRegionBackingTexture(
        string fullPath,
        bool clampEdge,
        bool nearest,
        ref EngineWorld world,
        out TextureHandle handle,
        out int width,
        out int height)
    {
        handle = TextureHandle.Invalid;
        width = 0;
        height = 0;

        if (_loadedRegionTexturesByFile.TryGetValue(fullPath, out TextureHandle cached))
        {
            TextureAssetData* texPtr = AssetSystem.TryGetTexture(in world.Assets, cached);
            if (texPtr != null && texPtr->OwnerBundle == ProjectBundle)
            {
                handle = cached;
                width = texPtr->Width;
                height = texPtr->Height;
                return true;
            }

            _loadedRegionTexturesByFile.Remove(fullPath);
        }

        try
        {
            byte[] encoded = File.ReadAllBytes(fullPath);
            ImageResult img = ImageResult.FromMemory(encoded, ColorComponents.RedGreenBlueAlpha);
            if (img.Width <= 0 || img.Height <= 0)
            {
                return false;
            }

            nuint needBytes = (nuint)checked((long)img.Width * img.Height * 4L + 1024L);
            int arenaSlot = AcquireProjectArenaSlot(needBytes);
            ref LinearArena arena = ref _projectArenas[arenaSlot];
            ArenaMarker mark = arena.SaveMarker();
            try
            {
                // Register backing texture with StringId.Empty so atlased regions do not pollute TextureByName.
                handle = TextureLoader.CreateFromRgba(
                    img.Data,
                    img.Width,
                    img.Height,
                    ref arena,
                    ref world.Assets,
                    ProjectBundle,
                    StringId.Empty,
                    srgb: true,
                    clampEdge: clampEdge,
                    nearest: nearest);
                if (!handle.IsValid)
                {
                    arena.Rollback(mark);
                    ReclaimEmptyProjectArenaPage(arenaSlot);
                    return false;
                }

                width = img.Width;
                height = img.Height;
                RecordLoadedFileStamp(fullPath);
                _loadedRegionTexturesByFile[fullPath] = handle;
                return true;
            }
            catch
            {
                arena.Rollback(mark);
                ReclaimEmptyProjectArenaPage(arenaSlot);
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private bool TryLoadGltfIntoProjectArena(string fullPath, StringId id, ref EngineWorld world, ref LinearArena scratch)
    {
        try
        {
            long fileLen = new FileInfo(fullPath).Length;
            nuint estBytes = (nuint)Math.Clamp(fileLen * 8L + 1024L * 1024L, 2L * 1024L * 1024L, 128L * 1024L * 1024L);
            nuint nextPageBytes = estBytes;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                int arenaSlot = AcquireProjectArenaSlot(nextPageBytes, forceNewPage: attempt > 0);
                ref LinearArena arena = ref _projectArenas[arenaSlot];
                ArenaMarker mark = arena.SaveMarker();
                nuint prevScratchPeak = scratch.PeakOffset;
                try
                {
                    GltfHandle handle = GltfLoader.LoadFromFile(
                        fullPath,
                        ref arena,
                        ref scratch,
                        ref world.Assets,
                        ref world.Animations,
                        ProjectBundle,
                        id);
                    if (handle.IsValid)
                    {
                        RecordLoadedFileStamp(fullPath);
                        RecordGltfCompanionFileStamps(fullPath);
                        return true;
                    }

                    arena.Rollback(mark);
                    ReclaimEmptyProjectArenaPage(arenaSlot);
                    return false;
                }
                catch (OutOfMemoryException ex) when (attempt == 0)
                {
                    bool shouldRetry = IsProjectArenaOverflow(ex, in arena, in scratch, hasScratch: true, prevScratchPeak, estBytes, out nuint retryBytes);
                    arena.Rollback(mark);
                    ReclaimEmptyProjectArenaPage(arenaSlot);
                    if (!shouldRetry)
                    {
                        return false;
                    }

                    nextPageBytes = retryBytes;
                }
                catch
                {
                    arena.Rollback(mark);
                    ReclaimEmptyProjectArenaPage(arenaSlot);
                    return false;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private bool TryLoadFontIntoProjectArena(string fullPath, StringId id, float pixelSize, int atlasSize, int sdfPadding, ref EngineWorld world)
    {
        try
        {
            byte[] ttfBytes = File.ReadAllBytes(fullPath);
            if (ttfBytes.Length == 0)
            {
                return false;
            }

            nuint estBytes = (nuint)Math.Max((long)atlasSize * atlasSize + 512L * 1024L, 1024L * 1024L);
            nuint nextPageBytes = estBytes;
            LinearArena noScratch = default;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                int arenaSlot = AcquireProjectArenaSlot(nextPageBytes, forceNewPage: attempt > 0);
                ref LinearArena arena = ref _projectArenas[arenaSlot];
                ArenaMarker mark = arena.SaveMarker();
                try
                {
                    FontHandle handle = SdfFontLoader.BakeSdfFromMemory(
                        ttfBytes,
                        ref arena,
                        ref world.Assets,
                        ProjectBundle,
                        id,
                        pixelSize,
                        atlasSize,
                        sdfPadding);
                    if (handle.IsValid)
                    {
                        RecordLoadedFileStamp(fullPath);
                        return true;
                    }

                    arena.Rollback(mark);
                    ReclaimEmptyProjectArenaPage(arenaSlot);
                    return false;
                }
                catch (OutOfMemoryException ex) when (attempt == 0)
                {
                    bool shouldRetry = IsProjectArenaOverflow(ex, in arena, in noScratch, hasScratch: false, 0u, estBytes, out nuint retryBytes);
                    arena.Rollback(mark);
                    ReclaimEmptyProjectArenaPage(arenaSlot);
                    if (!shouldRetry)
                    {
                        return false;
                    }

                    nextPageBytes = retryBytes;
                }
                catch
                {
                    arena.Rollback(mark);
                    ReclaimEmptyProjectArenaPage(arenaSlot);
                    return false;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private Rig2DAssetHandle TryLoadRig2DIntoProjectArena(byte[] brigBytes, StringId id, ref EngineWorld world)
    {
        nuint estBytes = (nuint)Math.Max((long)brigBytes.Length * 2L + 65536L, 256L * 1024L);
        nuint nextPageBytes = estBytes;
        LinearArena noScratch = default;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            int arenaSlot = AcquireProjectArenaSlot(nextPageBytes, forceNewPage: attempt > 0);
            ref LinearArena arena = ref _projectArenas[arenaSlot];
            ArenaMarker mark = arena.SaveMarker();
            try
            {
                Rig2DAssetHandle handle = Rig2DLoader.LoadFromMemory(
                    brigBytes,
                    ref arena,
                    ref world.Rigs,
                    ProjectBundle,
                    nameOverride: id,
                    defaultAtlas: WhiteTexture);
                if (handle.IsValid)
                {
                    return handle;
                }

                arena.Rollback(mark);
                ReclaimEmptyProjectArenaPage(arenaSlot);
                return Rig2DAssetHandle.Invalid;
            }
            catch (OutOfMemoryException ex) when (attempt == 0)
            {
                bool shouldRetry = IsProjectArenaOverflow(ex, in arena, in noScratch, hasScratch: false, 0u, estBytes, out nuint retryBytes);
                arena.Rollback(mark);
                ReclaimEmptyProjectArenaPage(arenaSlot);
                if (!shouldRetry)
                {
                    return Rig2DAssetHandle.Invalid;
                }

                nextPageBytes = retryBytes;
            }
            catch
            {
                arena.Rollback(mark);
                ReclaimEmptyProjectArenaPage(arenaSlot);
                return Rig2DAssetHandle.Invalid;
            }
        }

        return Rig2DAssetHandle.Invalid;
    }

    private void PreloadRig2DPartRegions(
        string projectRoot,
        string rigFullPath,
        Rig2DAssetHandle rigHandle,
        ref EngineWorld world,
        ref LinearArena scratch)
    {
        Rig2DAssetData* assetPtr = Rig2DSystem.TryGetAsset(in world.Rigs, rigHandle);
        if (assetPtr == null || assetPtr->AttachmentCount <= 0 || assetPtr->Attachments == null)
        {
            return;
        }

        bool anyUnresolved = false;
        for (int a = 0; a < assetPtr->AttachmentCount; a++)
        {
            ref readonly Rig2DAttachmentData att = ref assetPtr->Attachments[a];
            if (att.Kind == Rig2DAttachmentKind.None)
            {
                continue;
            }

            if (att.SpriteRegionName.IsValid && !TryEnsureRig2DRegionHashLoaded(att.SpriteRegionName, ref world))
            {
                anyUnresolved = true;
            }

            if (att.Kind == Rig2DAttachmentKind.Sequence &&
                att.SeqFrameCount > 0 &&
                assetPtr->SequenceFrameNames != null)
            {
                for (int f = 0; f < att.SeqFrameCount; f++)
                {
                    StringId frameKey = assetPtr->SequenceFrameNames[att.SeqFrameStart + f];
                    if (frameKey.IsValid && !TryEnsureRig2DRegionHashLoaded(frameKey, ref world))
                    {
                        anyUnresolved = true;
                    }
                }
            }
        }

        // Way 2: legacy loose .rig2d.json files OUTSIDE indexed raw_assets/<bundle>/ roots (rig-relative part folders).
        // Rigs inside indexed raw_assets/<bundle>/ roots MUST resolve strictly via bundle-relative SpriteRegionData keys
        // to match .bpack runtime packing (never falsely aliasing <bundle>/rigs/parts/body.png to "parts/body").
        if (anyUnresolved &&
            rigFullPath.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase) &&
            !IsInsideIndexedRawBundle(rigFullPath))
        {
            TryPreloadRig2DJsonRelativeParts(projectRoot, rigFullPath, ref world);
            anyUnresolved = HasUnresolvedRig2DPartRegions(assetPtr, in world);
        }

        // Way 3: check raw-absent fallback .bpack bundles only if any part is still missing
        if (anyUnresolved && HasUnloadedFallbackBpacks())
        {
            EnsureFallbackBpacksLoaded(ref world, ref scratch);
        }
    }

    private static bool HasUnresolvedRig2DPartRegions(Rig2DAssetData* assetPtr, in EngineWorld world)
    {
        for (int a = 0; a < assetPtr->AttachmentCount; a++)
        {
            ref readonly Rig2DAttachmentData att = ref assetPtr->Attachments[a];
            if (att.Kind == Rig2DAttachmentKind.None)
            {
                continue;
            }

            if (att.SpriteRegionName.IsValid && !AssetSystem.TryFindSpriteRegion(in world.Assets, att.SpriteRegionName, out _))
            {
                return true;
            }

            if (att.Kind == Rig2DAttachmentKind.Sequence &&
                att.SeqFrameCount > 0 &&
                assetPtr->SequenceFrameNames != null)
            {
                for (int f = 0; f < att.SeqFrameCount; f++)
                {
                    StringId frameKey = assetPtr->SequenceFrameNames[att.SeqFrameStart + f];
                    if (frameKey.IsValid && !AssetSystem.TryFindSpriteRegion(in world.Assets, frameKey, out _))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private bool IsInsideIndexedRawBundle(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || _projectIndex.IndexedBundleRoots.Count == 0)
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch
        {
            return false;
        }

        for (int i = 0; i < _projectIndex.IndexedBundleRoots.Count; i++)
        {
            if (normalized.StartsWith(_projectIndex.IndexedBundleRoots[i], s_pathComparison))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryEnsureRig2DRegionHashLoaded(StringId regionId, ref EngineWorld world)
    {
        if (AssetSystem.TryFindSpriteRegion(in world.Assets, regionId, out _))
        {
            return true;
        }

        if (!_projectIndex.SpritesByKeyHash.TryGetValue(regionId.Value, out IndexedProjectAsset indexed))
        {
            return false;
        }

        // Strict runtime parity: Rig2D parts resolve strictly via atlased SpriteRegionData, never standalone ("atlas": false) textures.
        if (indexed.OptOutAtlas || !File.Exists(indexed.FullPath))
        {
            return false;
        }

        if (!TryGetOrLoadRegionBackingTexture(indexed.FullPath, clampEdge: true, nearest: false, ref world, out TextureHandle texH, out int w, out int h))
        {
            RecordFailedFilePath(indexed.FullPath);
            return false;
        }

        try
        {
            int slot = AssetSystem.RegisterSpriteRegion(ref world.Assets, new SpriteRegionData
            {
                Name = regionId,
                OwnerBundle = ProjectBundle,
                AtlasTexture = texH,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(w, h),
                SliceBorders = indexed.SliceBorders,
                Pivot = indexed.Pivot,
            });
            _registeredProjectRegions.Add(new RegisteredRegionRecord(slot, indexed.CanonicalKey, indexed.FullPath));
            ClearFailedFilePath(indexed.FullPath);
            return true;
        }
        catch
        {
            RecordFailedFilePath(indexed.FullPath);
            return false;
        }
    }

    private void TryPreloadRig2DJsonRelativeParts(string projectRoot, string rigFullPath, ref EngineWorld world)
    {
        string? rigDir = Path.GetDirectoryName(rigFullPath);
        if (string.IsNullOrEmpty(rigDir))
        {
            return;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(rigFullPath);
            using JsonDocument doc = JsonDocument.Parse(StripUtf8Bom(raw), s_jsonDocOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("skins", out JsonElement skinsEl) ||
                skinsEl.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (JsonProperty skinProp in skinsEl.EnumerateObject())
            {
                if (skinProp.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (JsonProperty slotProp in skinProp.Value.EnumerateObject())
                {
                    if (slotProp.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (JsonProperty attProp in slotProp.Value.EnumerateObject())
                    {
                        if (attProp.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        bool isNoneType = false;
                        string rawImg = string.Empty;
                        foreach (JsonProperty fieldProp in attProp.Value.EnumerateObject())
                        {
                            if (fieldProp.Value.ValueKind != JsonValueKind.String)
                            {
                                continue;
                            }

                            if (fieldProp.NameEquals("type"))
                            {
                                string typeStr = fieldProp.Value.GetString() ?? string.Empty;
                                isNoneType = string.Equals(typeStr, "none", StringComparison.OrdinalIgnoreCase);
                            }
                            else if (fieldProp.NameEquals("image") || fieldProp.NameEquals("path"))
                            {
                                // Last property wins, matching Rig2DCompiler.cs:1382-1385.
                                rawImg = fieldProp.Value.GetString() ?? string.Empty;
                            }
                        }

                        if (isNoneType)
                        {
                            continue;
                        }

                        string regionStr = !string.IsNullOrEmpty(rawImg)
                            ? Rig2DCompiler.NormalizeRegionKey(rawImg)
                            : Rig2DCompiler.NormalizeRegionKey(attProp.Name);
                        TryLoadRigRelativePart(projectRoot, rigDir, rawImg, regionStr, ref world);

                        if (attProp.Value.TryGetProperty("frames", out JsonElement framesEl) && framesEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement fr in framesEl.EnumerateArray())
                            {
                                if (fr.ValueKind != JsonValueKind.String)
                                {
                                    continue;
                                }

                                string frameRaw = fr.GetString() ?? string.Empty;
                                if (!string.IsNullOrEmpty(frameRaw))
                                {
                                    TryLoadRigRelativePart(projectRoot, rigDir, frameRaw, Rig2DCompiler.NormalizeRegionKey(frameRaw), ref world);
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
        }
    }

    private void TryLoadRigRelativePart(string projectRoot, string rigDir, string rawImgPath, string normalizedRegionKey, ref EngineWorld world)
    {
        if (string.IsNullOrEmpty(normalizedRegionKey))
        {
            return;
        }

        StringId regionId = StringId.Hash(normalizedRegionKey);
        if (AssetSystem.TryFindSpriteRegion(in world.Assets, regionId, out _))
        {
            return;
        }

        string? partFile = FindRigPartImageFile(projectRoot, rigDir, !string.IsNullOrEmpty(rawImgPath) ? rawImgPath : normalizedRegionKey);
        if (partFile == null)
        {
            return;
        }

        if (!TryGetOrLoadRegionBackingTexture(partFile, clampEdge: true, nearest: false, ref world, out TextureHandle texH, out int w, out int h))
        {
            RecordFailedFilePath(partFile);
            return;
        }

        try
        {
            int slot = AssetSystem.RegisterSpriteRegion(ref world.Assets, new SpriteRegionData
            {
                Name = regionId,
                OwnerBundle = ProjectBundle,
                AtlasTexture = texH,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(w, h),
                SliceBorders = Vec4.Zero,
                Pivot = new Vec2(0.5f, 0.5f),
            });
            _registeredProjectRegions.Add(new RegisteredRegionRecord(slot, normalizedRegionKey, partFile));
            ClearFailedFilePath(partFile);
        }
        catch
        {
            RecordFailedFilePath(partFile);
        }
    }

    private static string? FindRigPartImageFile(string projectRoot, string rigDir, string rawCandidate)
    {
        string normalized = NormalizeRelativeKey(rawCandidate);
        if (string.IsNullOrEmpty(normalized) || normalized.IndexOf('\0') >= 0)
        {
            return null;
        }

        string[] exts = IsImageExtension(Path.GetExtension(normalized))
            ? new[] { string.Empty }
            : new[] { ".png", ".jpg", ".jpeg", ".bmp", ".tga" };

        for (int i = 0; i < exts.Length; i++)
        {
            string relCand = normalized + exts[i];
            if (TryResolveContainedRelativePath(rigDir, relCand, out string rigLocal) &&
                File.Exists(rigLocal) &&
                ResolveAssetFilePath(projectRoot, rigLocal) != null)
            {
                return rigLocal;
            }
        }

        return null;
    }

    private bool EnsureFallbackBpacksLoaded(ref EngineWorld world, ref LinearArena scratch)
    {
        if (!HasUnloadedFallbackBpacks())
        {
            return false;
        }

        bool loadedAny = false;
        for (int i = 0; i < _projectIndex.FallbackBpackPaths.Count; i++)
        {
            string bpackPath = _projectIndex.FallbackBpackPaths[i];
            if (_loadedBpackPaths.Contains(bpackPath))
            {
                continue;
            }

            _loadedBpackPaths.Add(bpackPath);
            if (!File.Exists(bpackPath))
            {
                continue;
            }

            try
            {
                long packFileLen = new FileInfo(bpackPath).Length;
                if (packFileLen <= 0)
                {
                    RecordFailedFilePath(bpackPath);
                    continue;
                }

                bool packLoaded = false;
                nuint estBytes = (nuint)Math.Clamp(packFileLen * 8L + 4L * 1024L * 1024L, 4L * 1024L * 1024L, 128L * 1024L * 1024L);
                nuint nextPageBytes = estBytes;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    int arenaSlot = AcquireProjectArenaSlot(nextPageBytes, forceNewPage: attempt > 0);
                    ref LinearArena arena = ref _projectArenas[arenaSlot];
                    ArenaMarker mark = arena.SaveMarker();
                    nuint prevScratchPeak = scratch.PeakOffset;
                    try
                    {
                        int count = AssetPackLoader.LoadIntoBundle(bpackPath, ref arena, ref scratch, ref world, ProjectBundle);
                        RecordLoadedFileStamp(bpackPath);
                        packLoaded = true;
                        if (count > 0)
                        {
                            loadedAny = true;
                        }
                        else
                        {
                            ReclaimEmptyProjectArenaPage(arenaSlot);
                        }

                        break;
                    }
                    catch (OutOfMemoryException ex) when (attempt == 0)
                    {
                        bool shouldRetry = IsProjectArenaOverflow(ex, in arena, in scratch, hasScratch: true, prevScratchPeak, estBytes, out nuint retryBytes);
                        arena.Rollback(mark);
                        ReclaimEmptyProjectArenaPage(arenaSlot);
                        if (!shouldRetry)
                        {
                            break;
                        }

                        nextPageBytes = retryBytes;
                    }
                    catch
                    {
                        arena.Rollback(mark);
                        ReclaimEmptyProjectArenaPage(arenaSlot);
                        break;
                    }
                }

                if (!packLoaded)
                {
                    RecordFailedFilePath(bpackPath);
                }
            }
            catch
            {
                RecordFailedFilePath(bpackPath);
            }
        }

        return loadedAny;
    }

    private static bool IsProjectArenaOverflow(
        OutOfMemoryException ex,
        in LinearArena arena,
        in LinearArena scratch,
        bool hasScratch,
        nuint prevScratchPeak,
        nuint estBytes,
        out nuint retryBytes)
    {
        const nuint MaxRetryArenaBytes = 256u * 1024u * 1024u;
        retryBytes = 0u;

        // Ignore OOMs from AssetRegistry/Rig2DTable slot exhaustion or managed heap; only retry LinearArena overflow.
        string msg = ex.Message ?? string.Empty;
        const string Prefix = "LinearArena overflow: requested ";
        if (!msg.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        // Parse "... requested <req> bytes ..., used <used>/<cap>."
        int bytesIdx = msg.IndexOf(" bytes", Prefix.Length, StringComparison.Ordinal);
        int usedIdx = msg.IndexOf(", used ", StringComparison.Ordinal);
        int slashIdx = usedIdx >= 0 ? msg.IndexOf('/', usedIdx + 7) : -1;
        int dotIdx = slashIdx >= 0 ? msg.IndexOf('.', slashIdx + 1) : -1;
        if (bytesIdx <= Prefix.Length || usedIdx < 0 || slashIdx <= usedIdx + 7 || dotIdx <= slashIdx + 1)
        {
            return false;
        }

        if (!ulong.TryParse(msg.AsSpan(Prefix.Length, bytesIdx - Prefix.Length), out ulong reqBytes) ||
            !ulong.TryParse(msg.AsSpan(usedIdx + 7, slashIdx - (usedIdx + 7)), out ulong usedBytes) ||
            !ulong.TryParse(msg.AsSpan(slashIdx + 1, dotIdx - (slashIdx + 1)), out ulong capBytes))
        {
            return false;
        }

        // If the overflowing arena's capacity does not match bundleArena, it came from scratch (retrying bundleArena won't help).
        if (capBytes != (ulong)arena.Capacity)
        {
            return false;
        }

        // Disambiguate when scratch happens to have the exact same capacity as bundleArena:
        // if the reported 'used' bytes exceed bundleArena's peak, the overflow mathematically came from scratch.
        if (hasScratch &&
            scratch.Capacity == arena.Capacity &&
            usedBytes > (ulong)arena.PeakOffset &&
            scratch.PeakOffset > prevScratchPeak)
        {
            return false;
        }

        // Guard against impossible arithmetic where bundleArena wasn't actually exceeded.
        if (usedBytes <= (ulong)arena.Capacity && reqBytes <= (ulong)arena.Capacity - usedBytes)
        {
            return false;
        }

        ulong needed = usedBytes + reqBytes + (256ul * 1024ul);
        ulong doubled = (ulong)estBytes * 2ul;
        ulong target = Math.Max(needed, doubled);
        if (target > MaxRetryArenaBytes)
        {
            return false;
        }

        retryBytes = (nuint)target;
        return true;
    }

    private int AcquireProjectArenaSlot(nuint minFreeBytes, bool forceNewPage = false)
    {
        nuint requested = minFreeBytes > 0u ? minFreeBytes : 64u * 1024u;
        if (!forceNewPage)
        {
            for (int i = 0; i < _projectArenaCount; i++)
            {
                if (_projectArenas[i].IsValid &&
                    _projectArenas[i].Capacity >= _projectArenas[i].Offset &&
                    (_projectArenas[i].Capacity - _projectArenas[i].Offset) >= requested)
                {
                    return i;
                }
            }
        }

        nuint pageSize = requested > DefaultProjectArenaBytes ? requested : DefaultProjectArenaBytes;
        if (_projectArenaCount >= _projectArenas.Length)
        {
            int newLen = _projectArenas.Length == 0 ? 4 : _projectArenas.Length * 2;
            Array.Resize(ref _projectArenas, newLen);
        }

        int slot = _projectArenaCount++;
        _projectArenas[slot] = LinearArena.Create(pageSize, StringId.Hash($"PreviewStageProjectArena_{slot}").Value);
        return slot;
    }

    private void ReclaimEmptyProjectArenaPage(int slotIndex)
    {
        if ((uint)slotIndex >= (uint)_projectArenaCount)
        {
            return;
        }

        if (_projectArenas[slotIndex].IsValid && _projectArenas[slotIndex].Offset == 0u)
        {
            _projectArenas[slotIndex].Dispose();
            for (int i = slotIndex; i < _projectArenaCount - 1; i++)
            {
                _projectArenas[i] = _projectArenas[i + 1];
            }

            _projectArenaCount--;
            _projectArenas[_projectArenaCount] = default;
        }
    }

    private void DisposeProjectArenasOnly()
    {
        for (int i = 0; i < _projectArenaCount; i++)
        {
            if (_projectArenas[i].IsValid)
            {
                _projectArenas[i].Dispose();
            }

            _projectArenas[i] = default;
        }

        _projectArenaCount = 0;
    }

    private static string NormalizeProjectRoot(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || projectRoot.IndexOf('\0') >= 0)
        {
            return string.Empty;
        }

        try
        {
            string osRoot = !OperatingSystem.IsWindows() && projectRoot.IndexOf('\\') >= 0
                ? projectRoot.Replace('\\', '/')
                : projectRoot;
            return Path.GetFullPath(osRoot);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string NormalizeRelativeKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string s = raw.Trim().Replace('\\', '/');
        while (s.StartsWith("./", StringComparison.Ordinal))
        {
            s = s.Substring(2);
        }

        return s;
    }

    private static bool TryResolveContainedRelativePath(string baseDir, string relPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(relPath))
        {
            return false;
        }

        string trimmed = relPath.Trim();
        if (trimmed.IndexOf('\0') >= 0 ||
            Path.IsPathRooted(trimmed) ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            (trimmed.Length >= 2 && trimmed[1] == ':' && char.IsLetter(trimmed[0])))
        {
            return false;
        }

        try
        {
            string fullBase = Path.GetFullPath(baseDir);
            string fullBaseWithSep = (fullBase.EndsWith(Path.DirectorySeparatorChar) || fullBase.EndsWith(Path.AltDirectorySeparatorChar))
                ? fullBase
                : fullBase + Path.DirectorySeparatorChar;
            string normRel = trimmed.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string combined = Path.GetFullPath(Path.Combine(fullBase, normRel));
            if (!combined.StartsWith(fullBaseWithSep, s_pathComparison))
            {
                return false;
            }

            fullPath = combined;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsIgnoredDirectoryName(string dirName)
    {
        if (dirName.StartsWith('.'))
        {
            return true;
        }

        for (int i = 0; i < s_ignoredSubdirs.Length; i++)
        {
            if (string.Equals(dirName, s_ignoredSubdirs[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsImageExtension(string ext) =>
        ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".tga", StringComparison.OrdinalIgnoreCase);

    private static bool IsGltfExtension(string ext) =>
        ext.Equals(".glb", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".bglb", StringComparison.OrdinalIgnoreCase);

    private static bool IsFontExtension(string ext) =>
        ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase);

    private static bool IsRig2DFile(string path) =>
        path.EndsWith(".rig2d.json", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".brig", StringComparison.OrdinalIgnoreCase);

    private static string StripExtension(string rel)
    {
        int dot = rel.LastIndexOf('.');
        int slash = rel.LastIndexOf('/');
        return dot > slash ? rel.Substring(0, dot) : rel;
    }

    private static ReadOnlyMemory<byte> StripUtf8Bom(byte[] data) =>
        (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            ? new ReadOnlyMemory<byte>(data, 3, data.Length - 3)
            : new ReadOnlyMemory<byte>(data);

    private static float ReadFiniteFloat(JsonElement el, float fallback)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float f) && float.IsFinite(f))
        {
            return f;
        }

        return fallback;
    }

    private static float ReadNonNegativeFloat(JsonElement el, float fallback)
    {
        float v = ReadFiniteFloat(el, fallback);
        return v >= 0f ? v : fallback;
    }

    private static int ReadInt(JsonElement el, int fallback)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
        {
            return v;
        }

        return fallback;
    }

    private void CreateFloorMeshAndMaterial(ref EngineWorld world, ref LinearArena arena)
    {
        const float Half = 8f;
        const float TileRepeat = 8f;

        Vertex3D* verts = arena.Alloc<Vertex3D>(4, 64);
        verts[0] = new Vertex3D { Position = new Vec3(-Half, 0f, Half), Normal = Vec3.Up, Uv0 = new Vec2(0f, TileRepeat), Color = Color32.White, JointWeights = new Vec4(1f, 0f, 0f, 0f) };
        verts[1] = new Vertex3D { Position = new Vec3(Half, 0f, Half), Normal = Vec3.Up, Uv0 = new Vec2(TileRepeat, TileRepeat), Color = Color32.White, JointWeights = new Vec4(1f, 0f, 0f, 0f) };
        verts[2] = new Vertex3D { Position = new Vec3(Half, 0f, -Half), Normal = Vec3.Up, Uv0 = new Vec2(TileRepeat, 0f), Color = Color32.White, JointWeights = new Vec4(1f, 0f, 0f, 0f) };
        verts[3] = new Vertex3D { Position = new Vec3(-Half, 0f, -Half), Normal = Vec3.Up, Uv0 = new Vec2(0f, 0f), Color = Color32.White, JointWeights = new Vec4(1f, 0f, 0f, 0f) };

        uint* indices = arena.Alloc<uint>(6, 16);
        indices[0] = 0u;
        indices[1] = 1u;
        indices[2] = 2u;
        indices[3] = 0u;
        indices[4] = 2u;
        indices[5] = 3u;

        FloorMesh = AssetSystem.RegisterMesh(ref world.Assets, new MeshAssetData
        {
            OwnerBundle = PreviewBundle,
            Name = StringId.Hash(CheckerFloorAsset),
            Vertices = verts,
            VertexCount = 4,
            Indices = indices,
            IndexCount = 6,
            LocalBounds = Bounds3.FromCenterExtents(Vec3.Zero, new Vec3(Half, 0.1f, Half)),
            HasSkinning = 0,
            GpuSlot = -1,
        });

        FloorMaterial = AssetSystem.RegisterMaterial(ref world.Assets, new MaterialAssetData
        {
            OwnerBundle = PreviewBundle,
            Name = StringId.Hash("__preview_floor_mat__"),
            BaseColorFactor = ColorF.White,
            BaseColorTexture = CheckerTexture,
            MetallicFactor = 0.08f,
            RoughnessFactor = 0.62f,
            AlphaMode = MaterialAlphaMode.Opaque,
            DoubleSided = 0,
        });
    }

    private static TextureHandle CreateCheckerTexture(
        int size,
        int cellSize,
        ref LinearArena arena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name)
    {
        byte* px = arena.AllocUninitialized<byte>(size * size * 4, 64);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                bool light = (((x / cellSize) + (y / cellSize)) & 1) == 0;
                bool border = (x % cellSize) == 0 || (y % cellSize) == 0;
                byte r = border ? (byte)64 : (light ? (byte)76 : (byte)54);
                byte g = border ? (byte)72 : (light ? (byte)84 : (byte)60);
                byte b = border ? (byte)86 : (light ? (byte)98 : (byte)74);
                int idx = (y * size + x) * 4;
                px[idx + 0] = r;
                px[idx + 1] = g;
                px[idx + 2] = b;
                px[idx + 3] = 255;
            }
        }

        return AssetSystem.RegisterTexture(ref assets, new TextureAssetData
        {
            OwnerBundle = bundle,
            Name = name,
            Pixels = px,
            Width = size,
            Height = size,
            Channels = 4,
            Srgb = 1,
            ClampEdge = 0,
            NearestFilter = 0,
        });
    }

    private static GlbBuilder.MeshSpec CreateUvSphereSpec(float radius, int slices, int stacks, ColorF baseColor, float metallic, float roughness)
    {
        int vertCount = (stacks + 1) * (slices + 1);
        int idxCount = stacks * slices * 6;
        Vec3[] pos = new Vec3[vertCount];
        Vec3[] nrm = new Vec3[vertCount];
        Vec2[] uv = new Vec2[vertCount];
        uint[] idx = new uint[idxCount];

        int v = 0;
        for (int st = 0; st <= stacks; st++)
        {
            float vFrac = (float)st / stacks;
            float phi = vFrac * DetMath.Pi;
            float sinPhi = DetMath.Sin(phi);
            float cosPhi = DetMath.Cos(phi);

            for (int sl = 0; sl <= slices; sl++)
            {
                float uFrac = (float)sl / slices;
                float theta = uFrac * DetMath.TwoPi;
                float nx = sinPhi * DetMath.Cos(theta);
                float ny = cosPhi;
                float nz = sinPhi * DetMath.Sin(theta);

                pos[v] = new Vec3(nx * radius, ny * radius, nz * radius);
                nrm[v] = new Vec3(nx, ny, nz).Normalized();
                uv[v] = new Vec2(uFrac, vFrac);
                v++;
            }
        }

        int k = 0;
        int stride = slices + 1;
        for (int st = 0; st < stacks; st++)
        {
            for (int sl = 0; sl < slices; sl++)
            {
                uint a = (uint)(st * stride + sl);
                uint b = (uint)(a + stride);
                uint c = (uint)(a + 1);
                uint d = (uint)(b + 1);

                idx[k++] = a;
                idx[k++] = c;
                idx[k++] = b;
                idx[k++] = c;
                idx[k++] = d;
                idx[k++] = b;
            }
        }

        return new GlbBuilder.MeshSpec
        {
            Positions = pos,
            Normals = nrm,
            Uvs = uv,
            Indices = idx,
            BaseColor = baseColor,
            Emissive = Vec3.Zero,
            Metallic = metallic,
            Roughness = roughness,
        };
    }
}
