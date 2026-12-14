using System;
using System.IO;
using System.Text;
using BringEngine.Assets;
using BringEngine.Assets.Atlases;
using BringEngine.Assets.Compression;
using BringEngine.Assets.Packing;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using StbImageWriteSharp;

namespace BringEngine.Tests;

public static unsafe class NineSliceUiScalingTests
{
    public static void RunAll(bool headlessOnly = false)
    {
        _ = headlessOnly;
        Console.WriteLine("=== 9-Slice UI Scaling Regression Suite ===");
        Assert.Run("NineSliceLayout_AspectPreservingShrinkTallerShorterNarrowerAndSliceScale", &TestComputeNineSliceLayoutAspectAndClamping);
        Assert.Run("NineSliceLayout_ThreeSliceZeroMiddleSpanOversizedAndNonFiniteGuards", &TestThreeSliceAndZeroMiddleSpanLayouts);
        Assert.Run("NineSliceBatchRenderer_AtlasGeometryCoverageFlipAsymmetricAndSliceScale", &TestBatchRendererNineSliceGeometryFlipAtlasAndCoverage);
        Assert.Run("NineSliceUiPipeline_ImageAndContainerPackedVsLooseParityAndZeroGc", &TestUiPipelineImageAndContainerPackedVsLooseParityAndZeroGc);
    }

    private static void TestComputeNineSliceLayoutAspectAndClamping()
    {
        // 1. Shorter than original source height (256 -> 100), but still >= B+T (48): exact source pixel borders preserved.
        NineSliceLayout standard = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(300f, 100f),
            sourcePixelSize: new Vec2(512f, 256f),
            sliceBorders: new Vec4(32f, 24f, 32f, 24f));
        Assert.Near(32f, standard.Borders.X, 1e-4f, "Standard shorter panel keeps Left=32");
        Assert.Near(24f, standard.Borders.Y, 1e-4f, "Standard shorter panel keeps Bottom=24");
        Assert.Near(32f, standard.Borders.Z, 1e-4f, "Standard shorter panel keeps Right=32");
        Assert.Near(24f, standard.Borders.W, 1e-4f, "Standard shorter panel keeps Top=24");
        Assert.Near(32f / 300f, standard.XCut.Y, 1e-5f, "Standard XCut[1] matches Left/dstW");
        Assert.Near(1f - (32f / 300f), standard.XCut.Z, 1e-5f, "Standard XCut[2] matches 1-Right/dstW");
        Assert.Near(0.24f, standard.YCut.Y, 1e-5f, "Standard YCut[1] matches Bottom/dstH");
        Assert.Near(0.76f, standard.YCut.Z, 1e-5f, "Standard YCut[2] matches 1-Top/dstH");
        Assert.Near(32f / 512f, standard.UvBorders.X, 1e-5f, "Standard UV Left matches 32/512");
        Assert.Near(24f / 256f, standard.UvBorders.Y, 1e-5f, "Standard UV Bottom matches 24/256");

        // 2. Regression: HD image rendered shorter than B+T (512x256, borders 64x64 at 300x48).
        //    Uniform shrink min(1, 48/128) = 0.375 keeps corners exact 24x24 (1:1 aspect), never squashed 64x24!
        NineSliceLayout shorterHd = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(300f, 48f),
            sourcePixelSize: new Vec2(512f, 256f),
            sliceBorders: new Vec4(64f, 64f, 64f, 64f));
        Assert.Near(24f, shorterHd.Borders.X, 1e-4f, "Shorter HD panel Left uniformly shrinks to 24px");
        Assert.Near(24f, shorterHd.Borders.Y, 1e-4f, "Shorter HD panel Bottom uniformly shrinks to 24px");
        Assert.Near(24f, shorterHd.Borders.Z, 1e-4f, "Shorter HD panel Right uniformly shrinks to 24px");
        Assert.Near(24f, shorterHd.Borders.W, 1e-4f, "Shorter HD panel Top uniformly shrinks to 24px");
        Assert.Near(24f / 300f, shorterHd.XCut.Y, 1e-5f, "Shorter HD panel leaves 252px horizontal middle");
        Assert.Near(0.5f, shorterHd.YCut.Y, 1e-5f, "Shorter HD panel YCut[1] meets seamlessly at 0.5");
        Assert.Near(0.5f, shorterHd.YCut.Z, 1e-5f, "Shorter HD panel YCut[2] meets seamlessly at 0.5");

        // 3. Regression: Auto-25% asymmetric borders (512x256, [128,64,128,64]) at 400x64 -> 64x32 (exact 2:1 corner aspect).
        NineSliceLayout auto25 = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(400f, 64f),
            sourcePixelSize: new Vec2(512f, 256f),
            sliceBorders: new Vec4(128f, 64f, 128f, 64f));
        Assert.Near(64f, auto25.Borders.X, 1e-4f, "Auto-25% shorter HD Left shrinks to 64px");
        Assert.Near(32f, auto25.Borders.Y, 1e-4f, "Auto-25% shorter HD Bottom shrinks to 32px");
        Assert.Near(2f, auto25.Borders.X / auto25.Borders.Y, 1e-4f, "Auto-25% corner aspect ratio 2:1 preserved");

        // 4. Taller than original (64x64 -> 200x320): borders stay fixed, center stretches vertically & horizontally.
        NineSliceLayout taller = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(200f, 320f),
            sourcePixelSize: new Vec2(64f, 64f),
            sliceBorders: new Vec4(16f, 12f, 16f, 12f));
        Assert.Near(16f, taller.Borders.X, 1e-4f, "Taller panel Left stays 16px");
        Assert.Near(12f, taller.Borders.Y, 1e-4f, "Taller panel Bottom stays 12px");
        Assert.Near(168f, (taller.XCut.Z - taller.XCut.Y) * 200f, 1e-3f, "Taller panel horizontal middle == 168px");
        Assert.Near(296f, (taller.YCut.Z - taller.YCut.Y) * 320f, 1e-3f, "Taller panel vertical middle == 296px");

        // 5. Narrower than L+R (512x256, [64,64,64,64] at 48x300): uniform shrink preserves 1:1 corners (24x24).
        NineSliceLayout narrower = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(48f, 300f),
            sourcePixelSize: new Vec2(512f, 256f),
            sliceBorders: new Vec4(64f, 64f, 64f, 64f));
        Assert.Near(24f, narrower.Borders.X, 1e-4f, "Narrow panel Left shrinks uniformly to 24px");
        Assert.Near(24f, narrower.Borders.Y, 1e-4f, "Narrow panel Bottom shrinks uniformly to 24px");
        Assert.Near(0.5f, narrower.XCut.Y, 1e-5f, "Narrow panel XCut meets seamlessly at 0.5");
        Assert.Near(0.5f, narrower.XCut.Z, 1e-5f, "Narrow panel XCut[2] meets seamlessly at 0.5");
        Assert.Near(252f, (narrower.YCut.Z - narrower.YCut.Y) * 300f, 1e-3f, "Narrow panel vertical middle == 252px");

        // 6. Smaller than borders on BOTH axes (64x64, [16,12,16,12] at 10x8): shrink = min(10/32, 8/24) = 0.3125 -> 5 x 3.75.
        NineSliceLayout tinyBoth = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(10f, 8f),
            sourcePixelSize: new Vec2(64f, 64f),
            sliceBorders: new Vec4(16f, 12f, 16f, 12f));
        Assert.Near(5f, tinyBoth.Borders.X, 1e-4f, "Tiny both-axes Left == 5px");
        Assert.Near(3.75f, tinyBoth.Borders.Y, 1e-4f, "Tiny both-axes Bottom == 3.75px");
        Assert.Near(16f / 12f, tinyBoth.Borders.X / tinyBoth.Borders.Y, 1e-4f, "Tiny both-axes corner aspect 4:3 preserved");

        // 7. Explicit sliceScale (0.5f) for HD image where dstH >= B+T, plus invalid <=0/NaN fallback to 1f.
        NineSliceLayout scaled = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(300f, 80f),
            sourcePixelSize: new Vec2(512f, 256f),
            sliceBorders: new Vec4(64f, 32f, 64f, 32f),
            sliceScale: 0.5f);
        Assert.Near(32f, scaled.Borders.X, 1e-4f, "SliceScale 0.5 halves Left to 32px");
        Assert.Near(16f, scaled.Borders.Y, 1e-4f, "SliceScale 0.5 halves Bottom to 16px");
        Assert.Near(236f, (scaled.XCut.Z - scaled.XCut.Y) * 300f, 1e-3f, "SliceScale 0.5 center width == 236px");
        Assert.Near(48f, (scaled.YCut.Z - scaled.YCut.Y) * 80f, 1e-3f, "SliceScale 0.5 center height == 48px");

        NineSliceLayout invalidScale = BatchRenderer.ComputeNineSliceLayout(
            targetSize: new Vec2(300f, 80f),
            sourcePixelSize: new Vec2(512f, 256f),
            sliceBorders: new Vec4(64f, 32f, 64f, 32f),
            sliceScale: float.NaN);
        Assert.Near(64f, invalidScale.Borders.X, 1e-4f, "NaN SliceScale falls back to 1.0");
        Assert.Near(32f, invalidScale.Borders.Y, 1e-4f, "NaN SliceScale keeps Bottom=32");
    }

    private static void TestThreeSliceAndZeroMiddleSpanLayouts()
    {
        // 1. Horizontal 3-slice (512x128, [64, 0, 64, 0]): caps scale with dstH / srcH!
        NineSliceLayout hShort = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(300f, 64f), new Vec2(512f, 128f), new Vec4(64f, 0f, 64f, 0f));
        Assert.Near(32f, hShort.Borders.X, 1e-4f, "Horizontal 3-slice at half height scales Left cap 64 -> 32px");
        Assert.Near(32f, hShort.Borders.Z, 1e-4f, "Horizontal 3-slice at half height scales Right cap 64 -> 32px");
        Assert.Near(0f, hShort.Borders.Y, 1e-5f, "Horizontal 3-slice Bottom stays 0");
        Assert.Near(0f, hShort.YCut.Y, 1e-5f, "Horizontal 3-slice YCut[1] == 0");
        Assert.Near(1f, hShort.YCut.Z, 1e-5f, "Horizontal 3-slice YCut[2] == 1");

        NineSliceLayout hTall = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(400f, 256f), new Vec2(512f, 128f), new Vec4(64f, 0f, 64f, 0f));
        Assert.Near(128f, hTall.Borders.X, 1e-4f, "Horizontal 3-slice at double height scales Left cap 64 -> 128px");
        Assert.Near(128f, hTall.Borders.Z, 1e-4f, "Horizontal 3-slice at double height scales Right cap 64 -> 128px");
        Assert.Near(144f, (hTall.XCut.Z - hTall.XCut.Y) * 400f, 1e-3f, "Horizontal 3-slice middle == 144px");

        NineSliceLayout hClamped = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(40f, 64f), new Vec2(512f, 128f), new Vec4(64f, 0f, 64f, 0f));
        Assert.Near(20f, hClamped.Borders.X, 1e-4f, "Horizontal 3-slice clamps caps cleanly when dstW < scaled L+R");
        Assert.Near(20f, hClamped.Borders.Z, 1e-4f, "Horizontal 3-slice Right cap == 20px");

        // 2. Vertical 3-slice (128x512, [0, 64, 0, 64]): caps scale with dstW / srcW!
        NineSliceLayout vNarrow = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(64f, 300f), new Vec2(128f, 512f), new Vec4(0f, 64f, 0f, 64f));
        Assert.Near(32f, vNarrow.Borders.Y, 1e-4f, "Vertical 3-slice at half width scales Bottom cap 64 -> 32px");
        Assert.Near(32f, vNarrow.Borders.W, 1e-4f, "Vertical 3-slice at half width scales Top cap 64 -> 32px");
        Assert.Near(0f, vNarrow.Borders.X, 1e-5f, "Vertical 3-slice Left stays 0");

        NineSliceLayout vWide = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(256f, 400f), new Vec2(128f, 512f), new Vec4(0f, 64f, 0f, 64f));
        Assert.Near(128f, vWide.Borders.Y, 1e-4f, "Vertical 3-slice at double width scales Bottom cap 64 -> 128px");
        Assert.Near(128f, vWide.Borders.W, 1e-4f, "Vertical 3-slice at double width scales Top cap 64 -> 128px");

        // 3. Zero vertical middle span (512x128 with [64, 64, 64, 64], B+T == srcH): no center hole at taller OR shorter heights!
        NineSliceLayout zeroMidVertTall = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(360f, 256f), new Vec2(512f, 128f), new Vec4(64f, 64f, 64f, 64f));
        Assert.Near(128f, zeroMidVertTall.Borders.X, 1e-4f, "Zero-vert-mid taller Left matches vertical ratio (128px)");
        Assert.Near(128f, zeroMidVertTall.Borders.Y, 1e-4f, "Zero-vert-mid taller Bottom fills half height (128px)");
        Assert.Near(128f, zeroMidVertTall.Borders.W, 1e-4f, "Zero-vert-mid taller Top fills half height (128px)");
        Assert.Near(0.5f, zeroMidVertTall.YCut.Y, 1e-5f, "Zero-vert-mid YCut[1] == 0.5 (zero transparent hole)");
        Assert.Near(0.5f, zeroMidVertTall.YCut.Z, 1e-5f, "Zero-vert-mid YCut[2] == 0.5 (zero transparent hole)");

        NineSliceLayout zeroMidVertNarrowTall = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(100f, 256f), new Vec2(512f, 128f), new Vec4(64f, 64f, 64f, 64f));
        Assert.Near(50f, zeroMidVertNarrowTall.Borders.X, 1e-4f, "Zero-vert-mid narrow+tall Left clamps to 50px");
        Assert.Near(128f, zeroMidVertNarrowTall.Borders.Y, 1e-4f, "Zero-vert-mid narrow+tall Bottom still fills 128px with no hole");
        Assert.Near(128f, zeroMidVertNarrowTall.Borders.W, 1e-4f, "Zero-vert-mid narrow+tall Top still fills 128px with no hole");

        // 4. Zero horizontal middle span (128x512 with [64, 64, 64, 64], L+R == srcW): no horizontal hole!
        NineSliceLayout zeroMidHoriz = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(256f, 360f), new Vec2(128f, 512f), new Vec4(64f, 64f, 64f, 64f));
        Assert.Near(128f, zeroMidHoriz.Borders.X, 1e-4f, "Zero-horiz-mid Left fills 128px");
        Assert.Near(128f, zeroMidHoriz.Borders.Z, 1e-4f, "Zero-horiz-mid Right fills 128px");
        Assert.Near(128f, zeroMidHoriz.Borders.Y, 1e-4f, "Zero-horiz-mid Bottom matches horizontal ratio (128px)");
        Assert.Near(0.5f, zeroMidHoriz.XCut.Y, 1e-5f, "Zero-horiz-mid XCut[1] == 0.5");
        Assert.Near(0.5f, zeroMidHoriz.XCut.Z, 1e-5f, "Zero-horiz-mid XCut[2] == 0.5");

        // 5. Zero middle on BOTH axes & oversized borders (64x64 with [40, 40, 40, 40]): fills 100% of dstW x dstH.
        NineSliceLayout oversized = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(100f, 50f), new Vec2(64f, 64f), new Vec4(40f, 40f, 40f, 40f));
        Assert.Near(0.5f, oversized.UvBorders.X, 1e-5f, "Oversized UV Left clamped to 0.5");
        Assert.Near(0.5f, oversized.UvBorders.Z, 1e-5f, "Oversized UV Right clamped to 0.5");
        Assert.Near(50f, oversized.Borders.X, 1e-4f, "Oversized Left fills half of 100px");
        Assert.Near(25f, oversized.Borders.Y, 1e-4f, "Oversized Bottom fills half of 50px");
        Assert.Near(0.5f, oversized.XCut.Y, 1e-5f, "Oversized XCut[1] == 0.5");
        Assert.Near(0.5f, oversized.YCut.Y, 1e-5f, "Oversized YCut[1] == 0.5");

        // 6. Non-finite / negative guard safety: never emits NaN or inverted cuts.
        NineSliceLayout dirty = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(100f, 50f),
            new Vec2(float.NaN, -10f),
            new Vec4(float.NaN, float.PositiveInfinity, -5f, 10f),
            sliceScale: float.PositiveInfinity);
        Assert.True(float.IsFinite(dirty.XCut.Y) && float.IsFinite(dirty.XCut.Z) && dirty.XCut.Y <= dirty.XCut.Z, "Dirty XCut stays finite and monotonic");
        Assert.True(float.IsFinite(dirty.YCut.Y) && float.IsFinite(dirty.YCut.Z) && dirty.YCut.Y <= dirty.YCut.Z, "Dirty YCut stays finite and monotonic");
        Assert.Near(0f, dirty.Borders.X, 1e-5f, "NaN Left sanitized to 0");
        Assert.Near(0f, dirty.Borders.Y, 1e-5f, "Infinity Bottom sanitized to 0");
        Assert.Near(0f, dirty.Borders.Z, 1e-5f, "Negative Right sanitized to 0");
        Assert.Near(10f, dirty.Borders.W, 1e-4f, "Valid Top border preserved cleanly");

        // 7. Extreme finite sliceScale (float.MaxValue): double intermediate avoids Inf*0=NaN overflow.
        NineSliceLayout hugeScale = BatchRenderer.ComputeNineSliceLayout(
            new Vec2(100f, 100f),
            new Vec2(64f, 64f),
            new Vec4(16f, 12f, 16f, 12f),
            sliceScale: float.MaxValue);
        Assert.True(float.IsFinite(hugeScale.Borders.X) && float.IsFinite(hugeScale.Borders.Y), "Extreme sliceScale produces finite borders");
        Assert.Near(50f, hugeScale.Borders.X, 1e-3f, "Extreme sliceScale converges to Left=50px");
        Assert.Near(37.5f, hugeScale.Borders.Y, 1e-3f, "Extreme sliceScale converges to Bottom=37.5px (exact 4:3 aspect)");
    }

    private static void TestBatchRendererNineSliceGeometryFlipAtlasAndCoverage()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 512 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 256);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var bundleId = BundleId.Create(90, 1);

        try
        {
            byte[] hdPanelPx = MakeSolidRgba(512, 256, 180, 210, 250, 255);
            byte[] bar3Px = MakeSolidRgba(512, 128, 220, 180, 90, 255);
            byte[] asymPx = MakeSolidRgba(100, 100, 90, 220, 140, 255);

            fixed (byte* pHd = hdPanelPx)
            fixed (byte* pBar = bar3Px)
            fixed (byte* pAsym = asymPx)
            {
                Span<AtlasSourceImage> sources = stackalloc AtlasSourceImage[3];
                sources[0] = new AtlasSourceImage
                {
                    Name = StringId.Hash("hd_panel"),
                    RgbaPixels = pHd,
                    Width = 512,
                    Height = 256,
                    SliceBorders = new Vec4(64f, 64f, 64f, 64f),
                };
                sources[1] = new AtlasSourceImage
                {
                    Name = StringId.Hash("bar_3slice"),
                    RgbaPixels = pBar,
                    Width = 512,
                    Height = 128,
                    SliceBorders = new Vec4(64f, 0f, 64f, 0f),
                };
                sources[2] = new AtlasSourceImage
                {
                    Name = StringId.Hash("asym_panel"),
                    RgbaPixels = pAsym,
                    Width = 100,
                    Height = 100,
                    SliceBorders = new Vec4(10f, 20f, 30f, 40f),
                };

                AtlasBuildOptions opts = AtlasBuildOptions.Default();
                AtlasPacker.BuildAndRegisterInBundle(sources, in opts, "nineslice_test_atlas", ref bundleArena, ref world.Assets, bundleId);
            }

            SpriteRegionData* rHd = AssetSystem.TryGetSpriteRegion(in world.Assets, StringId.Hash("hd_panel"));
            SpriteRegionData* rBar = AssetSystem.TryGetSpriteRegion(in world.Assets, StringId.Hash("bar_3slice"));
            SpriteRegionData* rAsym = AssetSystem.TryGetSpriteRegion(in world.Assets, StringId.Hash("asym_panel"));
            Assert.True(rHd != null && rBar != null && rAsym != null, "All 3 atlas regions registered");

            TextureAssetData* atlasTex = AssetSystem.TryGetTexture(in world.Assets, rHd->AtlasTexture);
            Assert.True(atlasTex != null, "Atlas texture found");
            atlasTex->GpuSlot = 7;

            CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);

            // Sprite 0: HD 4-border panel (512x256, [64,64,64,64]) at shorter 300x48 -> 6 sub-quads (2 rows x 3 cols), 24x24 corners
            EntityId e0 = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, e0, new Vec3(20f, 40f, 0f));
            SpriteData s0 = RenderComponentSystem.DefaultUiSlicedPanel(e0, in *rHd, new Vec2(300f, 48f), overlayOrder: 10);
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in s0);

            // Sprite 1: Horizontal 3-slice (512x128, [64,0,64,0]) at shorter 300x64 -> 3 sub-quads (32, 236, 32)
            EntityId e1 = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, e1, new Vec3(20f, 120f, 0f));
            SpriteData s1 = RenderComponentSystem.DefaultUiSlicedPanel(e1, in *rBar, new Vec2(300f, 64f), overlayOrder: 20);
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in s1);

            // Sprite 2: Horizontal 3-slice (512x128, [64,0,64,0]) at taller 400x256 -> 3 sub-quads (128, 144, 128)
            EntityId e2 = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, e2, new Vec3(360f, 120f, 0f));
            SpriteData s2 = RenderComponentSystem.DefaultUiSlicedPanel(e2, in *rBar, new Vec2(400f, 256f), overlayOrder: 30);
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in s2);

            // Sprite 3: Zero vertical middle span (512x128 with override [64,64,64,64]) at taller 360x256 -> 6 sub-quads, ZERO hole!
            EntityId e3 = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, e3, new Vec3(800f, 120f, 0f));
            SpriteData s3 = RenderComponentSystem.DefaultUiSlicedPanel(
                e3,
                in *rBar,
                new Vec2(360f, 256f),
                overlayOrder: 40,
                overrideBorders: new Vec4(64f, 64f, 64f, 64f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in s3);

            // Sprite 4: Asymmetric [10, 20, 30, 40] with FlipX=1, FlipY=1 at 200x150 -> 9 sub-quads with swapped borders & exact flipped atlas UVs
            EntityId e4 = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, e4, new Vec3(20f, 420f, 0f));
            SpriteData s4 = RenderComponentSystem.DefaultUiSlicedPanel(e4, in *rAsym, new Vec2(200f, 150f), overlayOrder: 50);
            s4.FlipX = 1;
            s4.FlipY = 1;
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in s4);

            // Sprite 5: Handle-safe SetSpriteSliceScale(0.5f) on HD 512x256 [64,32,64,32] at 300x80 -> 9 sub-quads with 32x16 corners
            EntityId e5 = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, e5, new Vec3(360f, 420f, 0f));
            SpriteData s5 = RenderComponentSystem.DefaultUiSlicedPanel(
                e5,
                in *rHd,
                new Vec2(300f, 80f),
                overlayOrder: 60,
                overrideBorders: new Vec4(64f, 32f, 64f, 32f));
            SpriteHandle h5 = RenderComponentSystem.AddSprite(ref world.RenderComponents, in s5);
            Assert.True(RenderComponentSystem.SetSpriteSliceScale(ref world.RenderComponents, h5, float.NaN), "SetSpriteSliceScale accepts handle and sanitizes NaN");
            Assert.True(RenderComponentSystem.TryReadSprite(in world.RenderComponents, h5, out SpriteData readBack5), "TryReadSprite succeeds for h5");
            Assert.Near(1f, readBack5.SliceScale, 1e-5f, "SetSpriteSliceScale sanitizes NaN to 1.0");
            Assert.True(RenderComponentSystem.SetSpriteSliceScale(ref world.RenderComponents, h5, 0.5f), "SetSpriteSliceScale succeeds on valid handle");
            Assert.True(!RenderComponentSystem.SetSpriteSliceScale(ref world.RenderComponents, SpriteHandle.Invalid, 0.5f), "SetSpriteSliceScale returns false on invalid handle");

            // Sprite 6: Hollow SlicedNoCenter (HD 512x256 [64,32,64,32], sliceScale=0.5) at 300x80 -> 8 sub-quads
            EntityId e6 = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, e6, new Vec3(720f, 420f, 0f));
            SpriteData s6 = RenderComponentSystem.DefaultUiSlicedPanel(
                e6,
                in *rHd,
                new Vec2(300f, 80f),
                overlayOrder: 70,
                overrideBorders: new Vec4(64f, 32f, 64f, 32f),
                sliceScale: 0.5f);
            s6.DrawMode = SpriteDrawMode.SlicedNoCenter;
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in s6);

            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 1280, 720);
            var shaders = new RenderShaderDefaults { Sprite = ShaderHandle.Create(1, 1) };

            alloc.BeginFrame();
            BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet);

            const int ExpectedTotal = 6 + 3 + 3 + 6 + 9 + 9 + 8;
            Assert.Equal(ExpectedTotal, packet.Sprites.Count, "Exact sub-quad count across all 7 sliced sprites (44)");
            Assert.Equal(1, packet.SpriteBatches.Count, "All 7 sliced sprites from same atlas merge into 1 single GPU draw call");

            // Verify Sprite 0 (indices 0..5): 300x48 HD panel
            AssertFullCoverageAndValidUvs(in packet, 0, 6, new Vec2(20f, 40f), new Vec2(300f, 48f), rHd->UvRect, "HD shorter 300x48");
            Assert.Near(24f, packet.Sprites[0].Model.C0.X, 0.01f, "HD shorter BL corner width == 24px");
            Assert.Near(24f, packet.Sprites[0].Model.C1.Y, 0.01f, "HD shorter BL corner height == 24px");
            Assert.Near(252f, packet.Sprites[1].Model.C0.X, 0.01f, "HD shorter bottom-middle width == 252px");

            // Verify Sprite 1 (indices 6..8): 300x64 horizontal 3-slice
            AssertFullCoverageAndValidUvs(in packet, 6, 3, new Vec2(20f, 120f), new Vec2(300f, 64f), rBar->UvRect, "3-slice short 300x64");
            Assert.Near(32f, packet.Sprites[6].Model.C0.X, 0.01f, "3-slice short left cap == 32px");
            Assert.Near(236f, packet.Sprites[7].Model.C0.X, 0.01f, "3-slice short middle == 236px");
            Assert.Near(32f, packet.Sprites[8].Model.C0.X, 0.01f, "3-slice short right cap == 32px");

            // Verify Sprite 2 (indices 9..11): 400x256 horizontal 3-slice
            AssertFullCoverageAndValidUvs(in packet, 9, 3, new Vec2(360f, 120f), new Vec2(400f, 256f), rBar->UvRect, "3-slice tall 400x256");
            Assert.Near(128f, packet.Sprites[9].Model.C0.X, 0.01f, "3-slice tall left cap == 128px");
            Assert.Near(144f, packet.Sprites[10].Model.C0.X, 0.01f, "3-slice tall middle == 144px");
            Assert.Near(128f, packet.Sprites[11].Model.C0.X, 0.01f, "3-slice tall right cap == 128px");

            // Verify Sprite 3 (indices 12..17): zero vertical middle span at taller 360x256
            AssertFullCoverageAndValidUvs(in packet, 12, 6, new Vec2(800f, 120f), new Vec2(360f, 256f), rBar->UvRect, "Zero-vert-mid 360x256");
            Assert.Near(128f, packet.Sprites[12].Model.C0.X, 0.01f, "Zero-vert-mid BL corner width == 128px");
            Assert.Near(128f, packet.Sprites[12].Model.C1.Y, 0.01f, "Zero-vert-mid BL corner height == 128px");
            Assert.Near(128f, packet.Sprites[15].Model.C1.Y, 0.01f, "Zero-vert-mid TL corner height == 128px (no center gap)");

            // Verify Sprite 4 (indices 18..26): asymmetric FlipX + FlipY
            AssertFullCoverageAndValidUvs(in packet, 18, 9, new Vec2(20f, 420f), new Vec2(200f, 150f), rAsym->UvRect, "Flipped asymmetric 200x150");
            SpriteGpuInstance flippedBl = packet.Sprites[18];
            SpriteGpuInstance flippedTr = packet.Sprites[26];
            Assert.Near(30f, flippedBl.Model.C0.X, 0.01f, "Flipped BL width equals source Right (30px)");
            Assert.Near(40f, flippedBl.Model.C1.Y, 0.01f, "Flipped BL height equals source Top (40px)");
            Assert.True(flippedBl.UvRect.Z < 0f && flippedBl.UvRect.W < 0f, "Flipped BL UV spans are negative");
            Assert.Near(rAsym->UvRect.X + rAsym->UvRect.Z, flippedBl.UvRect.X, 1e-4f, "Flipped BL starts at atlas Right edge u");
            Assert.Near(rAsym->UvRect.Y + 0.40f * rAsym->UvRect.W, flippedBl.UvRect.Y, 1e-4f, "Flipped BL inner seam hits source Top v=0.40");
            Assert.Near(10f, flippedTr.Model.C0.X, 0.01f, "Flipped TR width equals source Left (10px)");
            Assert.Near(20f, flippedTr.Model.C1.Y, 0.01f, "Flipped TR height equals source Bottom (20px)");

            // Verify Sprite 5 (indices 27..35): SetSpriteSliceScale(0.5f)
            AssertFullCoverageAndValidUvs(in packet, 27, 9, new Vec2(360f, 420f), new Vec2(300f, 80f), rHd->UvRect, "SetSpriteSliceScale 0.5");
            Assert.Near(32f, packet.Sprites[27].Model.C0.X, 0.01f, "SetSpriteSliceScale(0.5) BL corner width == 32px");
            Assert.Near(16f, packet.Sprites[27].Model.C1.Y, 0.01f, "SetSpriteSliceScale(0.5) BL corner height == 16px");
            Assert.Near(236f, packet.Sprites[31].Model.C0.X, 0.01f, "SetSpriteSliceScale(0.5) center width == 236px");
            Assert.Near(48f, packet.Sprites[31].Model.C1.Y, 0.01f, "SetSpriteSliceScale(0.5) center height == 48px");

            // Verify Sprite 6 (indices 36..43): SlicedNoCenter omits exact center area (236 * 48)
            float hollowArea = 0f;
            for (int k = 36; k < 44; k++)
            {
                hollowArea += DetMath.Abs(packet.Sprites[k].Model.C0.X) * DetMath.Abs(packet.Sprites[k].Model.C1.Y);
            }

            Assert.Near((300f * 80f) - (236f * 48f), hollowArea, 0.1f, "SlicedNoCenter emits exact border area without center");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after BatchRenderer 9-slice tests");
    }

    private static void TestUiPipelineImageAndContainerPackedVsLooseParityAndZeroGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tmpRoot = Path.Combine(Path.GetTempPath(), "bring_nineslice_ui_" + Guid.NewGuid().ToString("N"));
        string rawDir = Path.Combine(tmpRoot, "raw_common");
        string bpackPath = Path.Combine(tmpRoot, "common.bpack");

        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 512 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 256);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var layoutArena = LinearArena.Create(512 * 1024);
        var bundleId = BundleId.Create(91, 1);
        var looseBundleId = BundleId.Create(92, 1);

        try
        {
            Directory.CreateDirectory(Path.Combine(rawDir, "ui"));
            File.WriteAllBytes(Path.Combine(rawDir, "ui", "panel_hd.png"), MakePngFromRgba(MakeSolidRgba(256, 128, 200, 220, 255, 255), 256, 128));
            File.WriteAllBytes(Path.Combine(rawDir, "ui", "bar_3slice.png"), MakePngFromRgba(MakeSolidRgba(256, 64, 255, 200, 120, 255), 256, 64));

            // Exercise pack.json path normalization ("./ui\\panel_hd.png") and negative slice float clamping (-5 -> 0).
            const string PackJson = """
            {
              "compression": "lz4",
              "atlas_compression": "none",
              "max_atlas_size": 1024,
              "atlas_padding": 2,
              "sprites": [
                { "path": " ./ui\\panel_hd.png ", "name": "ui/panel_hd", "slice": [32, 32, 32, 32] },
                { "path": "ui/bar_3slice.png", "name": "ui/bar_3slice", "slice": [32, -5, 32, 0] }
              ]
            }
            """;
            File.WriteAllText(Path.Combine(rawDir, "pack.json"), PackJson, Encoding.UTF8);

            AssetPackBuildSummary summary = AssetPackBuilder.BuildPackFromDirectory(rawDir, bpackPath, PackCompressionMode.Lz4);
            Assert.Equal(2, summary.AtlasedSpriteCount, "Packed 2 UI sprite regions into .bpack");

            int loadedEntries = AssetPackLoader.LoadIntoBundle(bpackPath, ref bundleArena, ref alloc.Scratch, ref world, bundleId);
            Assert.True(loadedEntries > 0, "Loaded .bpack into bundle");

            SpriteRegionData* rPanel = AssetSystem.TryGetSpriteRegion(in world.Assets, StringId.Hash("ui/panel_hd"));
            SpriteRegionData* rBar = AssetSystem.TryGetSpriteRegion(in world.Assets, StringId.Hash("ui/bar_3slice"));
            Assert.True(rPanel != null && rBar != null, "Both packed 9-slice regions resolved");
            Assert.Near(32f, rPanel->SliceBorders.X, 1e-4f, "Normalized ./ui\\panel_hd.png preserved Left=32");
            Assert.Near(32f, rPanel->SliceBorders.W, 1e-4f, "Normalized ./ui\\panel_hd.png preserved Top=32");
            Assert.Near(256f, rPanel->PixelSize.X, 1e-4f, "Packed panel_hd PixelSize.X == 256");
            Assert.Near(128f, rPanel->PixelSize.Y, 1e-4f, "Packed panel_hd PixelSize.Y == 128");
            Assert.Near(32f, rBar->SliceBorders.X, 1e-4f, "Packed bar_3slice Left == 32");
            Assert.Near(0f, rBar->SliceBorders.Y, 1e-5f, "Negative slice border clamped to 0 in AssetPackBuilder");
            Assert.Equal(rPanel->AtlasTexture.Raw, rBar->AtlasTexture.Raw, "Both UI sprites packed onto the same atlas texture");

            TextureAssetData* atlasTex = AssetSystem.TryGetTexture(in world.Assets, rPanel->AtlasTexture);
            Assert.True(atlasTex != null, "Packed atlas texture resolved");
            atlasTex->GpuSlot = 11;

            // Load declarative .ui.json containing Container, Image, Button, and taller Image using the packed atlas.
            ReadOnlySpan<byte> uiJson = """
            {
              "schemaVersion": 1,
              "name": "nineslice_scaling_test",
              "referenceWidth": 1280,
              "referenceHeight": 720,
              "root": {
                "id": "root_col",
                "kind": "Container",
                "style": {
                  "direction": "Column",
                  "width": "400px",
                  "height": "400px",
                  "padding": 10,
                  "gap": 8,
                  "backgroundColor": [0, 0, 0, 0]
                },
                "children": [
                  {
                    "id": "panel_container",
                    "kind": "Container",
                    "atlasRegion": "ui/panel_hd",
                    "style": {
                      "width": "300px",
                      "height": "40px",
                      "backgroundColor": [1, 1, 1, 1]
                    }
                  },
                  {
                    "id": "panel_image",
                    "kind": "Image",
                    "atlasRegion": "ui/panel_hd",
                    "style": {
                      "width": "300px",
                      "height": "40px",
                      "backgroundColor": [1, 1, 1, 1]
                    }
                  },
                  {
                    "id": "bar_button",
                    "kind": "Button",
                    "atlasRegion": "ui/bar_3slice",
                    "text": "",
                    "style": {
                      "width": "240px",
                      "height": "32px",
                      "backgroundColor": [1, 1, 1, 1]
                    }
                  },
                  {
                    "id": "bar_image_tall",
                    "kind": "Image",
                    "atlasRegion": "ui/bar_3slice",
                    "style": {
                      "width": "240px",
                      "height": "128px",
                      "backgroundColor": [1, 1, 1, 1]
                    }
                  }
                ]
              }
            }
            """u8;

            Assert.True(UiLayoutSystem.TryLoadFromBytes(uiJson, ref layoutArena, out UiLayoutAsset layout, out string err), $"Loaded UI layout ({err})");
            UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in layout);
            UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
            CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);

            InputState input = default;
            var shaders = new RenderShaderDefaults { Sprite = ShaderHandle.Create(1, 1) };
            SceneId uiScene = default;

            // Warmup frame: allocates pooled UI sprite entities & verifies Container vs Image parity + single draw call!
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in layout, ref state, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 1280, 720);
            alloc.BeginFrame();
            BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet);

            // Container (6) + Image (6) + Button 3-slice (3) + Tall Image 3-slice (3) = 18 quads in 1 draw call
            Assert.Equal(18, packet.Sprites.Count, "Container(6) + Image(6) + Button(3) + TallImage(3) == 18 sub-quads");
            Assert.Equal(1, packet.SpriteBatches.Count, "All 9-slice UI containers, buttons, and images batch into 1 draw call");

            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("panel_container"), out Vec4 contRect), "panel_container rect resolved");
            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("panel_image"), out Vec4 imgRect), "panel_image rect resolved");
            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("bar_button"), out Vec4 btnRect), "bar_button rect resolved");
            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("bar_image_tall"), out Vec4 tallRect), "bar_image_tall rect resolved");

            // Container and Image produce identical 20x20 aspect-preserved corners (shrink = 40/64 = 0.625)
            AssertFullCoverageAndValidUvs(in packet, 0, 6, new Vec2(contRect.X, contRect.Y), new Vec2(300f, 40f), rPanel->UvRect, "UI Container 300x40");
            AssertFullCoverageAndValidUvs(in packet, 6, 6, new Vec2(imgRect.X, imgRect.Y), new Vec2(300f, 40f), rPanel->UvRect, "UI Image 300x40");
            Assert.Near(20f, packet.Sprites[0].Model.C0.X, 0.01f, "UI Container BL corner width == 20px");
            Assert.Near(20f, packet.Sprites[0].Model.C1.Y, 0.01f, "UI Container BL corner height == 20px");
            Assert.Near(20f, packet.Sprites[6].Model.C0.X, 0.01f, "UI Image BL corner width == 20px (matches Container)");
            Assert.Near(20f, packet.Sprites[6].Model.C1.Y, 0.01f, "UI Image BL corner height == 20px (matches Container)");
            Assert.Near(260f, packet.Sprites[1].Model.C0.X, 0.01f, "UI Container bottom middle == 260px");
            Assert.Near(260f, packet.Sprites[7].Model.C0.X, 0.01f, "UI Image bottom middle == 260px");

            // Button 3-slice (240x32, half original 64px height -> 16px caps) & Tall Image 3-slice (240x128, 2x height -> 64px caps)
            AssertFullCoverageAndValidUvs(in packet, 12, 3, new Vec2(btnRect.X, btnRect.Y), new Vec2(240f, 32f), rBar->UvRect, "UI Button 3-slice 240x32");
            AssertFullCoverageAndValidUvs(in packet, 15, 3, new Vec2(tallRect.X, tallRect.Y), new Vec2(240f, 128f), rBar->UvRect, "UI Image 3-slice 240x128");
            Assert.Near(16f, packet.Sprites[12].Model.C0.X, 0.01f, "UI Button 3-slice left cap scales to 16px at half height");
            Assert.Near(208f, packet.Sprites[13].Model.C0.X, 0.01f, "UI Button 3-slice middle == 208px");
            Assert.Near(64f, packet.Sprites[15].Model.C0.X, 0.01f, "UI Tall Image 3-slice left cap scales to 64px at double height");
            Assert.Near(112f, packet.Sprites[16].Model.C0.X, 0.01f, "UI Tall Image 3-slice middle == 112px");

            // Zero-GC hot loop verification across 30 consecutive UI layout + sync + render extraction frames
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int frame = 0; frame < 30; frame++)
            {
                UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
                UiLayoutSystem.Render(ref ui, in layout, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
                EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 1280, 720);
                alloc.BeginFrame();
                BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out packet);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "9-slice UI layout + SyncToWorld + ExtractRenderPacket allocates 0 GC bytes");

            // Loose raw_assets region parity check (mirrors BringEditor PreviewStageAssets registration: UvRect=(0,0,1,1))
            TextureHandle looseTex = AssetSystem.RegisterTexture(ref world.Assets, new TextureAssetData
            {
                OwnerBundle = looseBundleId,
                Name = StringId.Hash("loose_panel_tex"),
                Pixels = null,
                Width = 256,
                Height = 128,
                Format = TexturePixelFormat.Rgba8,
                Channels = 4,
                Srgb = 1,
                ClampEdge = 1,
                GpuSlot = 12,
            });
            var looseRegion = new SpriteRegionData
            {
                Name = StringId.Hash("loose/panel_hd"),
                OwnerBundle = looseBundleId,
                AtlasTexture = looseTex,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(256f, 128f),
                SliceBorders = new Vec4(32f, 32f, 32f, 32f),
                Pivot = new Vec2(0.5f, 0.5f),
                Valid = 1,
            };
            AssetSystem.RegisterSpriteRegion(ref world.Assets, in looseRegion);

            UiStyle looseImgStyle = UiStyle.DefaultContainer();
            looseImgStyle.Width = UiSize.Fixed(300f);
            looseImgStyle.Height = UiSize.Fixed(40f);
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.Image(ref ui, StringId.Hash("loose_img"), in looseRegion, in looseImgStyle, ColorF.White);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 1280, 720);
            alloc.BeginFrame();
            BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket loosePacket);

            Assert.Equal(6, loosePacket.Sprites.Count, "Loose raw_assets 9-slice UI Image emits identical 6 sub-quads");
            Assert.Near(20f, loosePacket.Sprites[0].Model.C0.X, 0.01f, "Loose UI Image BL corner width == 20px (matches packed .bpack)");
            Assert.Near(20f, loosePacket.Sprites[0].Model.C1.Y, 0.01f, "Loose UI Image BL corner height == 20px (matches packed .bpack)");
            Assert.Near(260f, loosePacket.Sprites[1].Model.C0.X, 0.01f, "Loose UI Image middle width == 260px (matches packed .bpack)");
            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("loose_img"), out Vec4 looseRect), "Loose UI Image rect resolved");
            AssertFullCoverageAndValidUvs(in loosePacket, 0, 6, new Vec2(looseRect.X, looseRect.Y), new Vec2(300f, 40f), looseRegion.UvRect, "Loose UI Image 300x40");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, looseBundleId);
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            layoutArena.Dispose();
            bundleArena.Dispose();
            alloc.Dispose();
            if (Directory.Exists(tmpRoot))
            {
                Directory.Delete(tmpRoot, recursive: true);
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after 9-slice UI pipeline tests");
    }

    private static void AssertFullCoverageAndValidUvs(
        in RenderPacket packet,
        int startIdx,
        int count,
        Vec2 origin,
        Vec2 size,
        Vec4 regionUv,
        string label)
    {
        float uMinBound = DetMath.Min(regionUv.X, regionUv.X + regionUv.Z) - 1e-4f;
        float uMaxBound = DetMath.Max(regionUv.X, regionUv.X + regionUv.Z) + 1e-4f;
        float vMinBound = DetMath.Min(regionUv.Y, regionUv.Y + regionUv.W) - 1e-4f;
        float vMaxBound = DetMath.Max(regionUv.Y, regionUv.Y + regionUv.W) + 1e-4f;

        float totalArea = 0f;
        for (int i = 0; i < count; i++)
        {
            SpriteGpuInstance inst = packet.Sprites[startIdx + i];
            float qx = inst.Model.C3.X;
            float qy = inst.Model.C3.Y;
            float qw = inst.Model.C0.X;
            float qh = inst.Model.C1.Y;

            Assert.True(float.IsFinite(qx) && float.IsFinite(qy) && float.IsFinite(qw) && float.IsFinite(qh), $"{label}: sub-quad {i} finite");
            Assert.True(qw > 0f && qh > 0f, $"{label}: sub-quad {i} positive size");
            Assert.True(qx >= origin.X - 0.02f && qx + qw <= origin.X + size.X + 0.02f, $"{label}: sub-quad {i} X inside bounds");
            Assert.True(qy >= origin.Y - 0.02f && qy + qh <= origin.Y + size.Y + 0.02f, $"{label}: sub-quad {i} Y inside bounds");

            float u0 = inst.UvRect.X;
            float u1 = inst.UvRect.X + inst.UvRect.Z;
            float v0 = inst.UvRect.Y;
            float v1 = inst.UvRect.Y + inst.UvRect.W;
            Assert.True(DetMath.Min(u0, u1) >= uMinBound && DetMath.Max(u0, u1) <= uMaxBound, $"{label}: sub-quad {i} U inside atlas region");
            Assert.True(DetMath.Min(v0, v1) >= vMinBound && DetMath.Max(v0, v1) <= vMaxBound, $"{label}: sub-quad {i} V inside atlas region");

            totalArea += qw * qh;
        }

        Assert.Near(size.X * size.Y, totalArea, 0.1f, $"{label}: sub-quad area sums cleanly to dstW*dstH (no holes or overlaps)");
    }

    private static byte[] MakeSolidRgba(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] data = new byte[w * h * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i + 0] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = a;
        }

        return data;
    }

    private static byte[] MakePngFromRgba(byte[] rgba, int w, int h)
    {
        using var ms = new MemoryStream();
        var writer = new ImageWriter();
        writer.WritePng(rgba, w, h, ColorComponents.RedGreenBlueAlpha, ms);
        return ms.ToArray();
    }
}
