using System;
using System.IO;
using System.Text;
using BringEngine.Assets;
using BringEngine.Assets.Bundles;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Gltf;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;

namespace ShowcaseGame.View;

/// <summary>
/// Canonical 3-folder asset path helpers and BundleLoader callbacks for ShowcaseGame.
/// Loads compressed runtime media from <c>bundles/common.bpack</c> (compiled from <c>raw_assets/common/</c>)
/// with a zero-disk-write procedural fallback if the compiled bundle is absent.
/// </summary>
public static unsafe class GameAssets
{
    public static string BaseDir => AppContext.BaseDirectory;
    public static string AssetsDir => Path.Combine(AppContext.BaseDirectory, "assets");
    public static string ShadersDir => Path.Combine(AssetsDir, "shaders");
    public static string ScenesDir => Path.Combine(AssetsDir, "scenes");
    public static string LooksDir => Path.Combine(AssetsDir, "looks");
    public static string VfxDir => Path.Combine(AssetsDir, "vfx");
    public static string UiDir => Path.Combine(AssetsDir, "ui");
    public static string CommonPackPath => Path.Combine(AppContext.BaseDirectory, "bundles", "common.bpack");

    /// <summary>
    /// Registers the shared <c>common</c> bundle from compiled <c>bundles/common.bpack</c> when present
    /// (with runtime-generated font/procedural extras via post-load hook), falling back cleanly to
    /// in-memory procedural generation if <c>common.bpack</c> is absent.
    /// </summary>
    public static BundleId RegisterCommonBundle(ref BundleManager bundles)
    {
        string packPath = CommonPackPath;
        if (File.Exists(packPath) && Encoding.UTF8.GetByteCount(packPath) <= FixedString256.MaxBytes)
        {
            return BundleSystem.RegisterPack(
                ref bundles,
                "common",
                8 * 1024 * 1024,
                packPath,
                postLoadHook: &LoadCommonRuntimeExtras);
        }

        return BundleSystem.Register(ref bundles, "common", 8 * 1024 * 1024, &LoadCommonFallback);
    }

    /// <summary>
    /// Post-load hook for <c>bundles/common.bpack</c>: registers the runtime system SDF font and
    /// small procedural helper textures not stored as loose files.
    /// </summary>
    public static void LoadCommonRuntimeExtras(ref BundleLoadContext ctx)
    {
        ref var arena = ref *ctx.BundleArena;
        ref var assets = ref ctx.World->Assets;

        SdfFontLoader.BakeSdfFromSystemOrFile(null, ref arena, ref assets, ctx.Bundle, StringId.Hash("main_font"), pixelSize: 64f, atlasSize: 1024, sdfPadding: 8);
        TextureLoader.CreateSolidColor(Color32.White, ref arena, ref assets, ctx.Bundle, StringId.Hash("white"));
        TextureLoader.CreateArcadeSpriteSheet(64, ref arena, ref assets, ctx.Bundle, StringId.Hash("arcade_sheet"));

        if (!AssetSystem.TryFindSpriteRegion(in assets, StringId.Hash("vfx/radial_glow"), out _))
        {
            TextureHandle glowTex = AssetSystem.FindTexture(in assets, StringId.Hash("radial_glow"));
            if (!glowTex.IsValid)
            {
                glowTex = TextureLoader.CreateRadialGlow(64, ref arena, ref assets, ctx.Bundle, StringId.Hash("radial_glow"));
            }

            AssetSystem.RegisterSpriteRegion(ref assets, new SpriteRegionData
            {
                Name = StringId.Hash("vfx/radial_glow"),
                OwnerBundle = ctx.Bundle,
                AtlasTexture = glowTex,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(64f, 64f),
                SliceBorders = Vec4.Zero,
                Pivot = new Vec2(0.5f, 0.5f),
            });
        }

        if (!AssetSystem.TryFindSpriteRegion(in assets, StringId.Hash("ui/hud_panel"), out _))
        {
            TextureHandle panelTex = CreateFallbackHudPanelTexture(64, ref arena, ref assets, ctx.Bundle, StringId.Hash("ui/hud_panel_fallback"));
            AssetSystem.RegisterSpriteRegion(ref assets, new SpriteRegionData
            {
                Name = StringId.Hash("ui/hud_panel"),
                OwnerBundle = ctx.Bundle,
                AtlasTexture = panelTex,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(64f, 64f),
                SliceBorders = new Vec4(10f, 10f, 10f, 10f),
                Pivot = new Vec2(0.5f, 0.5f),
            });
        }

        if (!AssetSystem.FindTexture(in assets, StringId.Hash("textures/arena_grid")).IsValid)
        {
            TextureLoader.CreateCheckerGrid(
                256,
                8,
                new Color32(28, 36, 54, 255),
                new Color32(20, 26, 42, 255),
                new Color32(45, 115, 165, 255),
                ref arena,
                ref assets,
                ctx.Bundle,
                StringId.Hash("textures/arena_grid"));
        }
    }

    /// <summary>
    /// Zero-disk-write procedural fallback used only if <c>bundles/common.bpack</c> is not present.
    /// </summary>
    public static void LoadCommonFallback(ref BundleLoadContext ctx)
    {
        LoadCommonRuntimeExtras(ref ctx);

        ref var arena = ref *ctx.BundleArena;
        ref var scratch = ref *ctx.ScratchArena;
        ref var assets = ref ctx.World->Assets;
        ref var anims = ref ctx.World->Animations;

        LoadProceduralGlb(
            GlbBuilder.BuildGlb(GlbBuilder.CreateHeroMechSpec(new ColorF(0.18f, 0.52f, 0.95f, 1f), ColorF.Cyan), includeDemoAnimation: true),
            StringId.Hash("models/hero_mech"),
            ref arena,
            ref scratch,
            ref assets,
            ref anims,
            ctx.Bundle);

        LoadProceduralGlb(
            GlbBuilder.BuildGlb(GlbBuilder.CreateCrystalSpec(0.68f, 1.85f, new ColorF(0.95f, 0.22f, 0.42f, 1f), new Vec3(0.45f, 0.05f, 0.18f), skinned: true), includeDemoAnimation: true),
            StringId.Hash("models/sentinel_crystal"),
            ref arena,
            ref scratch,
            ref assets,
            ref anims,
            ctx.Bundle);

        LoadProceduralGlb(
            GlbBuilder.BuildGlb(GlbBuilder.CreateCrystalSpec(0.75f, 2.0f, new ColorF(0.78f, 0.28f, 1.0f, 1f), new Vec3(0.35f, 0.08f, 0.55f), skinned: true), includeDemoAnimation: true),
            StringId.Hash("models/orbital_sentinel"),
            ref arena,
            ref scratch,
            ref assets,
            ref anims,
            ctx.Bundle);

        LoadProceduralGlb(
            GlbBuilder.BuildGlb(GlbBuilder.CreateBoxSpec(new Vec3(1.5f, 4.2f, 1.5f), new ColorF(0.24f, 0.29f, 0.40f, 1f), new Vec3(0.03f, 0.08f, 0.14f), metallic: 0.45f, roughness: 0.38f), includeDemoAnimation: false),
            StringId.Hash("models/arena_pillar"),
            ref arena,
            ref scratch,
            ref assets,
            ref anims,
            ctx.Bundle);

        LoadProceduralGlb(
            GlbBuilder.BuildGlb(GlbBuilder.CreateCrystalSpec(1.35f, 3.2f, new ColorF(0.15f, 0.85f, 1.0f, 0.85f), new Vec3(0.1f, 0.5f, 0.8f), skinned: false), includeDemoAnimation: false),
            StringId.Hash("models/energy_core"),
            ref arena,
            ref scratch,
            ref assets,
            ref anims,
            ctx.Bundle);
    }

    private static TextureHandle CreateFallbackHudPanelTexture(
        int size,
        ref LinearArena arena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name)
    {
        byte* px = arena.AllocUninitialized<byte>(checked(size * size * 4), 64);
        const float CornerRadius = 6f;
        const float OuterBorderWidth = 3f;
        const float InnerBevelWidth = 5f;

        float half = size * 0.5f;
        float boxHalf = half - CornerRadius;

        for (int y = 0; y < size; y++)
        {
            float py = MathF.Abs((y + 0.5f) - half);
            for (int x = 0; x < size; x++)
            {
                float pxCoord = MathF.Abs((x + 0.5f) - half);
                float dx = MathF.Max(pxCoord - boxHalf, 0f);
                float dy = MathF.Max(py - boxHalf, 0f);
                float outsideDist = DetMath.Sqrt(dx * dx + dy * dy) - CornerRadius;
                float edgeDist = MathF.Max(pxCoord - half, py - half);
                float signedDist = outsideDist > -CornerRadius ? outsideDist : edgeDist;

                byte r;
                byte g;
                byte b;
                byte a;
                if (signedDist > 0f)
                {
                    r = 0;
                    g = 0;
                    b = 0;
                    a = 0;
                }
                else if (signedDist > -OuterBorderWidth)
                {
                    r = 74;
                    g = 186;
                    b = 236;
                    a = 255;
                }
                else if (signedDist > -InnerBevelWidth)
                {
                    r = 24;
                    g = 34;
                    b = 52;
                    a = 246;
                }
                else
                {
                    r = 34;
                    g = 41;
                    b = 57;
                    a = 240;
                }

                int idx = (y * size + x) * 4;
                px[idx + 0] = r;
                px[idx + 1] = g;
                px[idx + 2] = b;
                px[idx + 3] = a;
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
            ClampEdge = 1,
        });
    }

    private static void LoadProceduralGlb(
        byte[] glbBytes,
        StringId name,
        ref LinearArena arena,
        ref LinearArena scratch,
        ref AssetRegistry assets,
        ref BringEngine.Simulation.Animation.AnimationTable anims,
        BundleId bundle)
    {
        GltfLoader.LoadFromMemory(glbBytes, null, ref arena, ref scratch, ref assets, ref anims, bundle, name);
    }

    /// <summary>
    /// Title scene dedicated bundle (unloaded immediately when switching to Arena).
    /// </summary>
    public static void LoadTitleBundle(ref BundleLoadContext ctx)
    {
        ref var arena = ref *ctx.BundleArena;
        ref var assets = ref ctx.World->Assets;

        CreateArenaFloorAsset(ref arena, ref assets, ctx.Bundle, StringId.Hash("title_floor_mesh"), StringId.Hash("title_floor_mat"), 18f);
    }

    /// <summary>
    /// Arena gameplay dedicated bundle (unloaded if returning to Title).
    /// </summary>
    public static void LoadArenaBundle(ref BundleLoadContext ctx)
    {
        ref var arena = ref *ctx.BundleArena;
        ref var assets = ref ctx.World->Assets;

        CreateArenaFloorAsset(ref arena, ref assets, ctx.Bundle, StringId.Hash("arena_floor_mesh"), StringId.Hash("arena_floor_mat"), 26f);
    }

    private static void CreateArenaFloorAsset(
        ref LinearArena arena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId meshName,
        StringId matName,
        float size)
    {
        float h = size * 0.5f;
        Vertex3D* verts = arena.Alloc<Vertex3D>(4, 64);
        verts[0] = new Vertex3D { Position = new Vec3(-h, 0f, h), Normal = Vec3.Up, Uv0 = new Vec2(0, 6), Color = Color32.White };
        verts[1] = new Vertex3D { Position = new Vec3(h, 0f, h), Normal = Vec3.Up, Uv0 = new Vec2(6, 6), Color = Color32.White };
        verts[2] = new Vertex3D { Position = new Vec3(h, 0f, -h), Normal = Vec3.Up, Uv0 = new Vec2(6, 0), Color = Color32.White };
        verts[3] = new Vertex3D { Position = new Vec3(-h, 0f, -h), Normal = Vec3.Up, Uv0 = new Vec2(0, 0), Color = Color32.White };

        uint* idx = arena.AllocUninitialized<uint>(6, 16);
        idx[0] = 0;
        idx[1] = 1;
        idx[2] = 2;
        idx[3] = 0;
        idx[4] = 2;
        idx[5] = 3;

        AssetSystem.RegisterMesh(ref assets, new MeshAssetData
        {
            OwnerBundle = bundle,
            Name = meshName,
            Vertices = verts,
            VertexCount = 4,
            Indices = idx,
            IndexCount = 6,
            LocalBounds = Bounds3.FromCenterExtents(Vec3.Zero, new Vec3(h, 0.2f, h)),
        });

        AssetSystem.RegisterMaterial(ref assets, new MaterialAssetData
        {
            OwnerBundle = bundle,
            Name = matName,
            BaseColorFactor = ColorF.White,
            BaseColorTexture = AssetSystem.FindTexture(in assets, StringId.Hash("textures/arena_grid")),
            MetallicFactor = 0.2f,
            RoughnessFactor = 0.55f,
        });
    }
}
