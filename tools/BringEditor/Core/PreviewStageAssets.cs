using System;
using System.Collections.Generic;
using System.IO;
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Gltf;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.World;

namespace BringEditor.Core;

/// <summary>
/// Shared procedural preview assets (checker floor, radial particle glow, SDF font, primitive PBR glTF meshes)
/// plus cached on-demand loaders for project <c>.glb</c>/<c>.gltf</c>/<c>.png</c>/<c>.jpg</c> files.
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

    public BundleId PreviewBundle;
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

    private readonly HashSet<string> _loadedAssetKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedAssetKeys = new(StringComparer.OrdinalIgnoreCase);

    public void ClearFailedCache()
    {
        _failedAssetKeys.Clear();
    }

    public void Initialize(ref EngineWorld world, ref EngineAllocators alloc)
    {
        PreviewBundle = BundleId.Create(1u, 1u);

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

    public bool TryEnsureProjectGltfLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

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

        string? fullPath = ResolveAssetFilePath(projectRoot, assetKey);
        if (fullPath == null)
        {
            _failedAssetKeys.Add(cacheKey);
            return false;
        }

        try
        {
            GltfHandle handle = GltfLoader.LoadFromFile(
                fullPath,
                ref alloc.Persistent,
                ref alloc.Scratch,
                ref world.Assets,
                ref world.Animations,
                PreviewBundle,
                id);
            if (handle.IsValid)
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }

            _failedAssetKeys.Add(cacheKey);
            return false;
        }
        catch
        {
            _failedAssetKeys.Add(cacheKey);
            return false;
        }
    }

    public bool TryEnsureProjectTextureLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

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

        string? fullPath = ResolveAssetFilePath(projectRoot, assetKey);
        if (fullPath == null)
        {
            _failedAssetKeys.Add(cacheKey);
            return false;
        }

        try
        {
            TextureHandle handle = TextureLoader.LoadFromFile(
                fullPath,
                ref alloc.Persistent,
                ref world.Assets,
                PreviewBundle,
                id,
                srgb: true,
                clampEdge: true);
            if (handle.IsValid)
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }

            _failedAssetKeys.Add(cacheKey);
            return false;
        }
        catch
        {
            _failedAssetKeys.Add(cacheKey);
            return false;
        }
    }

    public bool TryEnsureProjectRig2DLoaded(string projectRoot, string assetKey, ref EngineWorld world, ref EngineAllocators alloc)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return false;
        }

        StringId id = StringId.Hash(assetKey);
        if (Rig2DSystem.FindAsset(in world.Rigs, id).IsValid)
        {
            return true;
        }

        string cacheKey = "rig2d:" + assetKey;
        if (_loadedAssetKeys.Contains(cacheKey) || _failedAssetKeys.Contains(cacheKey))
        {
            return false;
        }

        string? fullPath = ResolveAssetFilePath(projectRoot, assetKey);
        if (fullPath == null)
        {
            _failedAssetKeys.Add(cacheKey);
            return false;
        }

        try
        {
            byte[] brigBytes = fullPath.EndsWith(".brig", StringComparison.OrdinalIgnoreCase)
                ? File.ReadAllBytes(fullPath)
                : Rig2DCompiler.CompileFromFile(fullPath);

            Rig2DAssetHandle handle = Rig2DLoader.LoadFromMemory(
                brigBytes,
                ref alloc.Persistent,
                ref world.Rigs,
                PreviewBundle,
                nameOverride: id,
                defaultAtlas: WhiteTexture);

            if (handle.IsValid)
            {
                _loadedAssetKeys.Add(cacheKey);
                return true;
            }

            _failedAssetKeys.Add(cacheKey);
            return false;
        }
        catch
        {
            _failedAssetKeys.Add(cacheKey);
            return false;
        }
    }

    public static string? ResolveAssetFilePath(string projectRoot, string assetKey)
    {
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return null;
        }

        if (Path.IsPathRooted(assetKey) && File.Exists(assetKey))
        {
            return assetKey;
        }

        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            string combined = Path.Combine(projectRoot, assetKey);
            if (File.Exists(combined))
            {
                return combined;
            }
        }

        return File.Exists(assetKey) ? assetKey : null;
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
