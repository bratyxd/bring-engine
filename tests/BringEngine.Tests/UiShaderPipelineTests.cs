using System;
using System.IO;
using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.World;
using SDL3;

namespace BringEngine.Tests;

public static unsafe class UiShaderPipelineTests
{
    public static void RunAll(bool headlessOnly = false)
    {
        Console.WriteLine("Running UI Shader Pipeline Tests...");
        Assert.Run("SpriteGpuInstance_Layout144B_And_NineSliceLocalUvContinuityAndFlips", &TestSpriteGpuInstanceLocalUvContinuityAndFlips);
        Assert.Run("AssetRegistry_NamedShaderLookup_ZeroGcZeroLeak_And_CompactArena", &TestNamedShaderLookupZeroGcAndCompactArena);
        Assert.Run("ShaderCross_SpirvReflectMsl_SpriteAndBuiltInUiShaders", &TestBuiltInUiShadersSpirvAndMsl);

        if (!headlessOnly)
        {
            Assert.Run("Gpu_BuiltInUiShaders_CompileRegisterProtectAndRender", &TestGpuBuiltInUiShadersCompileRegisterAndRender);
            Assert.Run("Gpu_InstancedQuad_RejectsMismatchedBindingsCleanly", &TestGpuInstancedQuadRejectsMismatchedBindingsCleanly);
        }
    }

    private static void TestSpriteGpuInstanceLocalUvContinuityAndFlips()
    {
        NativeMemoryTracker.ResetStatsForTest();

        Assert.Equal(144, sizeof(SpriteGpuInstance), "SpriteGpuInstance must be exactly 144 bytes");
        Assert.Equal(0, (int)Marshal.OffsetOf<SpriteGpuInstance>(nameof(SpriteGpuInstance.Model)), "Model offset == 0");
        Assert.Equal(64, (int)Marshal.OffsetOf<SpriteGpuInstance>(nameof(SpriteGpuInstance.UvRect)), "UvRect offset == 64");
        Assert.Equal(80, (int)Marshal.OffsetOf<SpriteGpuInstance>(nameof(SpriteGpuInstance.Color)), "Color offset == 80");
        Assert.Equal(96, (int)Marshal.OffsetOf<SpriteGpuInstance>(nameof(SpriteGpuInstance.CustomParams)), "CustomParams offset == 96");
        Assert.Equal(112, (int)Marshal.OffsetOf<SpriteGpuInstance>(nameof(SpriteGpuInstance.LocalUvRect)), "LocalUvRect offset == 112");
        Assert.Equal(128, (int)Marshal.OffsetOf<SpriteGpuInstance>(nameof(SpriteGpuInstance.LocalSizeAndFlags)), "LocalSizeAndFlags offset == 128");

        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 512 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        var bundleArena = LinearArena.Create(1 * 1024 * 1024);
        var bundleId = BundleId.Create(77, 1);

        try
        {
            CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
            TextureHandle tex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("ui_sh_atlas"));

            // Register an asymmetric 9-slice region inside an atlas sub-rect
            var region = new SpriteRegionData
            {
                Name = StringId.Hash("ui_sh_panel"),
                OwnerBundle = bundleId,
                AtlasTexture = tex,
                UvRect = new Vec4(0.1f, 0.2f, 0.5f, 0.4f),
                PixelSize = new Vec2(100f, 100f),
                SliceBorders = new Vec4(10f, 20f, 30f, 40f), // Left=10, Bottom=20, Right=30, Top=40
                Pivot = Vec2.Zero,
                Valid = 1,
            };
            AssetSystem.RegisterSpriteRegion(ref world.Assets, in region);

            // 4 simple sprites covering all (FlipX, FlipY) combinations
            for (int mode = 0; mode < 4; mode++)
            {
                byte fx = (byte)((mode & 1) != 0 ? 1 : 0);
                byte fy = (byte)((mode & 2) != 0 ? 1 : 0);
                EntityId ent = EntitySystem.Spawn(ref world.Entities);
                TransformSystem.Add(ref world.Transforms, ent, new Vec3(20f + mode * 150f, 20f, 0f));
                SpriteHandle sh = RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
                {
                    Entity = ent,
                    Texture = tex,
                    Size = new Vec2(120f, 60f),
                    Pivot = Vec2.Zero,
                    UvRect = region.UvRect,
                    Color = ColorF.White,
                    SliceScale = 0f, // 0 must normalize to 1.0 in LocalSizeAndFlags.z
                    LayerMask = 1u << 31,
                    OverlayOrder = (short)(10 + mode),
                    BlendMode = SpriteBlendMode.AlphaBlend,
                    DrawMode = SpriteDrawMode.Simple,
                    FlipX = fx,
                    FlipY = fy,
                    Visible = 1,
                    DepthTest = 0,
                });

                ShaderHandle dummyCustom = ShaderHandle.Create(3, 1);
                Assert.True(RenderComponentSystem.SetSpriteCustomShader(ref world.RenderComponents, sh, dummyCustom), "SetSpriteCustomShader succeeds");
                Assert.True(RenderComponentSystem.TryReadSprite(in world.RenderComponents, sh, out SpriteData readBack), "TryReadSprite succeeds");
                Assert.Equal(dummyCustom.Raw, readBack.CustomShader.Raw, "CustomShader stored cleanly");
                Assert.True(RenderComponentSystem.SetSpriteCustomShader(ref world.RenderComponents, sh, ShaderHandle.Invalid), "Reset CustomShader to Invalid");
            }

            // 4 9-sliced sprites covering all (FlipX, FlipY) combinations with sliceScale = 0.5
            Vec2 slicedSize = new Vec2(300f, 160f);
            for (int mode = 0; mode < 4; mode++)
            {
                byte fx = (byte)((mode & 1) != 0 ? 1 : 0);
                byte fy = (byte)((mode & 2) != 0 ? 1 : 0);
                EntityId ent = EntitySystem.Spawn(ref world.Entities);
                TransformSystem.Add(ref world.Transforms, ent, new Vec3(40f + mode * 310f, 140f, 0f));
                SpriteData sp = RenderComponentSystem.DefaultUiSlicedPanel(
                    ent,
                    in region,
                    slicedSize,
                    overlayOrder: (short)(20 + mode),
                    sliceScale: 0.5f);
                sp.FlipX = fx;
                sp.FlipY = fy;
                RenderComponentSystem.AddSprite(ref world.RenderComponents, in sp);
            }

            // 1 hollow SlicedNoCenter panel (8 sub-quads)
            EntityId hollowEnt = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, hollowEnt, new Vec3(40f, 360f, 0f));
            SpriteData hollow = RenderComponentSystem.DefaultUiSlicedPanel(hollowEnt, in region, new Vec2(240f, 120f), overlayOrder: 30, sliceScale: 0.75f);
            hollow.DrawMode = SpriteDrawMode.SlicedNoCenter;
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in hollow);

            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 1280, 720);
            var shaders = new RenderShaderDefaults { Sprite = ShaderHandle.Create(1, 1) };

            alloc.BeginFrame();
            BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet);

            Assert.Equal(4 + (4 * 9) + 8, packet.Sprites.Count, "4 simple + 36 sliced + 8 hollow = 48 sprite instances");
            Assert.Equal(1, packet.SpriteBatches.Count, "All sprites sharing atlas & shader merge into 1 instanced batch");

            // Check simple sprites
            for (int mode = 0; mode < 4; mode++)
            {
                bool fx = (mode & 1) != 0;
                bool fy = (mode & 2) != 0;
                SpriteGpuInstance inst = packet.Sprites[mode];
                Assert.Near(120f, inst.LocalSizeAndFlags.X, 1e-4f, $"Simple[{mode}] fullWidth");
                Assert.Near(60f, inst.LocalSizeAndFlags.Y, 1e-4f, $"Simple[{mode}] fullHeight");
                Assert.Near(1f, inst.LocalSizeAndFlags.Z, 1e-4f, $"Simple[{mode}] default sliceScale == 1");
                Assert.Near(fx ? 1f : 0f, inst.LocalUvRect.X, 1e-5f, $"Simple[{mode}] LocalUvRect.X");
                Assert.Near(fy ? 1f : 0f, inst.LocalUvRect.Y, 1e-5f, $"Simple[{mode}] LocalUvRect.Y");
                Assert.Near(fx ? -1f : 1f, inst.LocalUvRect.Z, 1e-5f, $"Simple[{mode}] LocalUvRect.Z");
                Assert.Near(fy ? -1f : 1f, inst.LocalUvRect.W, 1e-5f, $"Simple[{mode}] LocalUvRect.W");
            }

            // Check 9-slice LocalUv continuity across all 4 flip modes
            for (int mode = 0; mode < 4; mode++)
            {
                bool fx = (mode & 1) != 0;
                bool fy = (mode & 2) != 0;
                int baseIdx = 4 + mode * 9;
                Vec2 widgetOrigin = new Vec2(40f + mode * 310f, 140f);
                VerifyNineSliceLocalUvGrid(in packet, baseIdx, widgetOrigin, slicedSize, expectedSliceScale: 0.5f, fx, fy, $"SlicedMode{mode}");
            }

            // Check hollow SlicedNoCenter retains exact full widget LocalSizeAndFlags & outer corner LocalUvs
            int hollowBase = 4 + 36;
            for (int i = 0; i < 8; i++)
            {
                SpriteGpuInstance inst = packet.Sprites[hollowBase + i];
                Assert.Near(240f, inst.LocalSizeAndFlags.X, 1e-4f, "Hollow fullWidth == 240");
                Assert.Near(120f, inst.LocalSizeAndFlags.Y, 1e-4f, "Hollow fullHeight == 120");
                Assert.Near(0.75f, inst.LocalSizeAndFlags.Z, 1e-4f, "Hollow sliceScale == 0.75");
            }

            // Bottom-left sub-quad (index 0) vertex 0 (qUv = (0, 1)) -> LocalUv = (0, 1)
            Vec2 hollowBl = EvalLocalUv(in packet.Sprites[hollowBase + 0], new Vec2(0f, 1f));
            Assert.Near(0f, hollowBl.X, 1e-5f, "Hollow BL LocalUv.x == 0");
            Assert.Near(1f, hollowBl.Y, 1e-5f, "Hollow BL LocalUv.y == 1");

            // Top-right sub-quad (index 7) vertex 2 (qUv = (1, 0)) -> LocalUv = (1, 0)
            Vec2 hollowTr = EvalLocalUv(in packet.Sprites[hollowBase + 7], new Vec2(1f, 0f));
            Assert.Near(1f, hollowTr.X, 1e-5f, "Hollow TR LocalUv.x == 1");
            Assert.Near(0f, hollowTr.Y, 1e-5f, "Hollow TR LocalUv.y == 0");

            // Zero-GC hot loop check for ExtractRenderPacket with LocalUvRect population
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 30; f++)
            {
                alloc.BeginFrame();
                BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out packet);
            }
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "ExtractRenderPacket with LocalUvRect allocates 0 GC bytes");

            // Regression: AlphaCutout defaults CustomParams.X -> 0.5 ONLY on the built-in sprite shader,
            // preserving CustomParams.X <= 0 (e.g. fill=0, angle<=0, radius=0) on custom/UI shaders.
            ShaderHandle customUiSh = ShaderHandle.Create(9, 1);

            EntityId cutoutDefaultEnt = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, cutoutDefaultEnt, new Vec3(40f, 520f, 0f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = cutoutDefaultEnt,
                Texture = tex,
                Size = new Vec2(64f, 64f),
                Pivot = Vec2.Zero,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = ColorF.White,
                CustomParams = new Vec4(0f, 0f, 0f, 0f),
                LayerMask = 1u << 31,
                OverlayOrder = 40,
                BlendMode = SpriteBlendMode.AlphaCutout,
                DrawMode = SpriteDrawMode.Simple,
                Visible = 1,
                DepthTest = 0,
            });

            EntityId cutoutCustomZeroEnt = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, cutoutCustomZeroEnt, new Vec3(120f, 520f, 0f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = cutoutCustomZeroEnt,
                Texture = tex,
                CustomShader = customUiSh,
                Size = new Vec2(64f, 64f),
                Pivot = Vec2.Zero,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = ColorF.White,
                CustomParams = new Vec4(0f, 0.25f, 0.2f, 1f),
                LayerMask = 1u << 31,
                OverlayOrder = 41,
                BlendMode = SpriteBlendMode.AlphaCutout,
                DrawMode = SpriteDrawMode.Simple,
                Visible = 1,
                DepthTest = 0,
            });

            EntityId cutoutCustomNegEnt = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, cutoutCustomNegEnt, new Vec3(200f, 520f, 0f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = cutoutCustomNegEnt,
                Texture = tex,
                CustomShader = customUiSh,
                Size = new Vec2(64f, 64f),
                Pivot = Vec2.Zero,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = ColorF.White,
                CustomParams = new Vec4(-0.75f, 8f, 0.65f, 0f),
                LayerMask = 1u << 31,
                OverlayOrder = 42,
                BlendMode = SpriteBlendMode.AlphaCutout,
                DrawMode = SpriteDrawMode.Simple,
                Visible = 1,
                DepthTest = 0,
            });

            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, 1280, 720);
            alloc.BeginFrame();
            BatchRenderer.ExtractRenderPacket(in shaders, in world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out packet);
            Assert.Equal(51, packet.Sprites.Count, "48 prior + 3 AlphaCutout test sprites extracted");
            Assert.Near(0.5f, packet.Sprites[48].CustomParams.X, 1e-6f, "Default sprite AlphaCutout gets 0.5 alphaCutoff fallback");
            Assert.Near(0f, packet.Sprites[49].CustomParams.X, 1e-6f, "Custom shader AlphaCutout preserves CustomParams.X == 0");
            Assert.Near(-0.75f, packet.Sprites[50].CustomParams.X, 1e-6f, "Custom shader AlphaCutout preserves CustomParams.X < 0");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after SpriteGpuInstance LocalUv tests");
    }

    private static void VerifyNineSliceLocalUvGrid(
        in RenderPacket packet,
        int baseIdx,
        Vec2 widgetOrigin,
        Vec2 widgetSize,
        float expectedSliceScale,
        bool flipX,
        bool flipY,
        string label)
    {
        // QuadPositions / QuadUvs matching sprite_3d.hlsl:
        // v0 = BL (0,0) -> qUv (0,1)
        // v1 = BR (1,0) -> qUv (1,1)
        // v2 = TR (1,1) -> qUv (1,0)
        // v3 = TL (0,1) -> qUv (0,0)
        Span<Vec2> quadPos = stackalloc Vec2[4];
        quadPos[0] = new Vec2(0f, 0f);
        quadPos[1] = new Vec2(1f, 0f);
        quadPos[2] = new Vec2(1f, 1f);
        quadPos[3] = new Vec2(0f, 1f);

        Span<Vec2> quadUv = stackalloc Vec2[4];
        quadUv[0] = new Vec2(0f, 1f);
        quadUv[1] = new Vec2(1f, 1f);
        quadUv[2] = new Vec2(1f, 0f);
        quadUv[3] = new Vec2(0f, 0f);

        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                SpriteGpuInstance inst = packet.Sprites[baseIdx + row * 3 + col];
                Assert.Near(widgetSize.X, inst.LocalSizeAndFlags.X, 1e-4f, $"{label}[{row},{col}] fullWidth");
                Assert.Near(widgetSize.Y, inst.LocalSizeAndFlags.Y, 1e-4f, $"{label}[{row},{col}] fullHeight");
                Assert.Near(expectedSliceScale, inst.LocalSizeAndFlags.Z, 1e-4f, $"{label}[{row},{col}] sliceScale");

                // Every corner of every sub-quad must evaluate to exact widget-normalized LocalUv matching simple sprite math
                for (int v = 0; v < 4; v++)
                {
                    float wx = (inst.Model.C3.X + inst.Model.C0.X * quadPos[v].X - widgetOrigin.X) / widgetSize.X;
                    float wyUp = (inst.Model.C3.Y + inst.Model.C1.Y * quadPos[v].Y - widgetOrigin.Y) / widgetSize.Y;
                    float expectedU = flipX ? (1f - wx) : wx;
                    float expectedV = flipY ? wyUp : (1f - wyUp);

                    Vec2 actual = EvalLocalUv(in inst, quadUv[v]);
                    Assert.Near(expectedU, actual.X, 1e-5f, $"{label}[{row},{col}] v{v} LocalUv.x");
                    Assert.Near(expectedV, actual.Y, 1e-5f, $"{label}[{row},{col}] v{v} LocalUv.y");
                }
            }
        }

        // Verify exact horizontal seam continuity (right edge of col == left edge of col+1)
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 2; col++)
            {
                SpriteGpuInstance left = packet.Sprites[baseIdx + row * 3 + col];
                SpriteGpuInstance right = packet.Sprites[baseIdx + row * 3 + col + 1];
                Vec2 leftTopRight = EvalLocalUv(in left, new Vec2(1f, 0f));
                Vec2 rightTopLeft = EvalLocalUv(in right, new Vec2(0f, 0f));
                Vec2 leftBotRight = EvalLocalUv(in left, new Vec2(1f, 1f));
                Vec2 rightBotLeft = EvalLocalUv(in right, new Vec2(0f, 1f));

                Assert.Near(leftTopRight.X, rightTopLeft.X, 1e-6f, $"{label} H-seam TR/TL X row={row} col={col}");
                Assert.Near(leftTopRight.Y, rightTopLeft.Y, 1e-6f, $"{label} H-seam TR/TL Y row={row} col={col}");
                Assert.Near(leftBotRight.X, rightBotLeft.X, 1e-6f, $"{label} H-seam BR/BL X row={row} col={col}");
                Assert.Near(leftBotRight.Y, rightBotLeft.Y, 1e-6f, $"{label} H-seam BR/BL Y row={row} col={col}");
            }
        }

        // Verify exact vertical seam continuity (top edge of row == bottom edge of row+1)
        for (int row = 0; row < 2; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                SpriteGpuInstance lower = packet.Sprites[baseIdx + row * 3 + col];
                SpriteGpuInstance upper = packet.Sprites[baseIdx + (row + 1) * 3 + col];
                Vec2 lowerTopLeft = EvalLocalUv(in lower, new Vec2(0f, 0f));
                Vec2 upperBotLeft = EvalLocalUv(in upper, new Vec2(0f, 1f));
                Vec2 lowerTopRight = EvalLocalUv(in lower, new Vec2(1f, 0f));
                Vec2 upperBotRight = EvalLocalUv(in upper, new Vec2(1f, 1f));

                Assert.Near(lowerTopLeft.X, upperBotLeft.X, 1e-6f, $"{label} V-seam TL/BL X row={row} col={col}");
                Assert.Near(lowerTopLeft.Y, upperBotLeft.Y, 1e-6f, $"{label} V-seam TL/BL Y row={row} col={col}");
                Assert.Near(lowerTopRight.X, upperBotRight.X, 1e-6f, $"{label} V-seam TR/BR X row={row} col={col}");
                Assert.Near(lowerTopRight.Y, upperBotRight.Y, 1e-6f, $"{label} V-seam TR/BR Y row={row} col={col}");
            }
        }

        // Verify outer corners of the whole widget
        Vec2 tl = EvalLocalUv(in packet.Sprites[baseIdx + 2 * 3 + 0], new Vec2(0f, 0f));
        Vec2 tr = EvalLocalUv(in packet.Sprites[baseIdx + 2 * 3 + 2], new Vec2(1f, 0f));
        Vec2 bl = EvalLocalUv(in packet.Sprites[baseIdx + 0 * 3 + 0], new Vec2(0f, 1f));
        Vec2 br = EvalLocalUv(in packet.Sprites[baseIdx + 0 * 3 + 2], new Vec2(1f, 1f));

        Assert.Near(flipX ? 1f : 0f, tl.X, 1e-6f, $"{label} widget TL X");
        Assert.Near(flipY ? 1f : 0f, tl.Y, 1e-6f, $"{label} widget TL Y");
        Assert.Near(flipX ? 0f : 1f, tr.X, 1e-6f, $"{label} widget TR X");
        Assert.Near(flipY ? 1f : 0f, tr.Y, 1e-6f, $"{label} widget TR Y");
        Assert.Near(flipX ? 1f : 0f, bl.X, 1e-6f, $"{label} widget BL X");
        Assert.Near(flipY ? 0f : 1f, bl.Y, 1e-6f, $"{label} widget BL Y");
        Assert.Near(flipX ? 0f : 1f, br.X, 1e-6f, $"{label} widget BR X");
        Assert.Near(flipY ? 0f : 1f, br.Y, 1e-6f, $"{label} widget BR Y");
    }

    private static Vec2 EvalLocalUv(in SpriteGpuInstance inst, Vec2 qUv)
    {
        return new Vec2(
            inst.LocalUvRect.X + qUv.X * inst.LocalUvRect.Z,
            inst.LocalUvRect.Y + qUv.Y * inst.LocalUvRect.W);
    }

    private static void TestNamedShaderLookupZeroGcAndCompactArena()
    {
        NativeMemoryTracker.ResetStatsForTest();

        // Compact 256 KB arena verifies ShaderByName keeps memory lean and never overflows small test arenas
        var compactArena = LinearArena.Create(256 * 1024);
        try
        {
            AssetRegistry reg = AssetRegistry.Create(
                ref compactArena,
                maxMeshes: 4,
                maxTextures: 8,
                maxMaterials: 4,
                maxFonts: 2,
                maxGltfs: 2,
                maxSpriteRegions: 4,
                maxShaders: 64);

            Assert.True(compactArena.Offset < 64 * 1024, $"Compact AssetRegistry fits cleanly ({compactArena.Offset} bytes)");

            // Default/uninitialized AssetRegistry must safely return false/Invalid without throwing
            AssetRegistry emptyReg = default;
            Assert.True(!AssetSystem.RegisterShader(ref emptyReg, BuiltInUiShaders.RoundedPanelId, ShaderHandle.Create(1, 1)), "Uninitialized registry rejects RegisterShader");
            Assert.True(!AssetSystem.TryFindShader(in emptyReg, BuiltInUiShaders.RoundedPanelId, out ShaderHandle emptyOut), "Uninitialized registry TryFindShader returns false");
            Assert.True(!emptyOut.IsValid, "Uninitialized TryFindShader outputs Invalid");
            Assert.True(!AssetSystem.FindShader(in emptyReg, BuiltInUiShaders.RoundedPanelId).IsValid, "Uninitialized FindShader returns Invalid");
            Assert.True(!AssetSystem.UnregisterShader(ref emptyReg, BuiltInUiShaders.RoundedPanelId), "Uninitialized UnregisterShader returns false");

            ShaderHandle shA = ShaderHandle.Create(10, 1);
            ShaderHandle shB = ShaderHandle.Create(11, 2);
            ShaderHandle shA2 = ShaderHandle.Create(12, 3);
            StringId idA = BuiltInUiShaders.RoundedPanelId;
            StringId idB = StringId.Hash("game/custom_card_foil");

            // Invalid name/handle rejected
            Assert.True(!AssetSystem.RegisterShader(ref reg, StringId.Empty, shA), "Invalid name rejected");
            Assert.True(!AssetSystem.RegisterShader(ref reg, idA, ShaderHandle.Invalid), "Invalid shader handle rejected");

            // Happy path register / lookup / overwrite / unregister
            Assert.True(AssetSystem.RegisterShader(ref reg, idA, shA), "RegisterShader A succeeds");
            Assert.True(AssetSystem.RegisterShader(ref reg, idB, shB), "RegisterShader B succeeds");

            Assert.True(AssetSystem.TryFindShader(in reg, idA, out ShaderHandle foundA), "TryFindShader A succeeds");
            Assert.Equal(shA.Raw, foundA.Raw, "Found shader A matches");
            Assert.Equal(shB.Raw, AssetSystem.FindShader(in reg, idB).Raw, "FindShader B matches");
            Assert.True(!AssetSystem.TryFindShader(in reg, StringId.Hash("nonexistent"), out ShaderHandle missing), "Missing shader returns false");
            Assert.True(!missing.IsValid, "Missing shader handle is Invalid");

            // Overwrite existing entry in place
            Assert.True(AssetSystem.RegisterShader(ref reg, idA, shA2), "Overwrite shader A succeeds");
            Assert.Equal(shA2.Raw, AssetSystem.FindShader(in reg, idA).Raw, "Overwritten shader A updated");

            // Unregister
            Assert.True(AssetSystem.UnregisterShader(ref reg, idA), "UnregisterShader A returns true");
            Assert.True(!AssetSystem.UnregisterShader(ref reg, idA), "Second UnregisterShader A returns false");
            Assert.True(!AssetSystem.TryFindShader(in reg, idA, out _), "Unregistered shader A no longer found");
            Assert.Equal(shB.Raw, AssetSystem.FindShader(in reg, idB).Raw, "Unrelated shader B preserved");

            // Zero-GC hot-path verification
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                AssetSystem.RegisterShader(ref reg, idA, shA);
                bool hit = AssetSystem.TryFindShader(in reg, idA, out ShaderHandle tmp);
                ShaderHandle direct = AssetSystem.FindShader(in reg, idB);
                AssetSystem.UnregisterShader(ref reg, idA);
                if (!hit || tmp != shA || direct != shB)
                {
                    throw new Exception("Unexpected shader lookup mismatch in zero-GC loop.");
                }
            }
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "Register/TryFind/Find/Unregister shader allocates 0 GC bytes");

            // ResetAllGpuSlots clears stale shader handles
            AssetSystem.ResetAllGpuSlots(ref reg);
            Assert.True(!AssetSystem.FindShader(in reg, idB).IsValid, "ResetAllGpuSlots clears ShaderByName");

            // Capacity saturation returns false instead of throwing
            var tinyArena = LinearArena.Create(64 * 1024);
            try
            {
                AssetRegistry tiny = AssetRegistry.Create(ref tinyArena, 2, 2, 2, 1, 1, 1, maxShaders: 4);
                int cap = tiny.ShaderByName.Capacity;
                for (int i = 0; i < cap; i++)
                {
                    StringId k = new StringId((ulong)(i + 1000));
                    Assert.True(AssetSystem.RegisterShader(ref tiny, k, ShaderHandle.Create((uint)i, 1)), $"Fill slot {i}/{cap}");
                }

                Assert.True(!AssetSystem.RegisterShader(ref tiny, new StringId(999999UL), ShaderHandle.Create(1, 2)), "Full ShaderByName returns false cleanly");
                // Overwriting existing key when full still succeeds
                Assert.True(AssetSystem.RegisterShader(ref tiny, new StringId(1000UL), ShaderHandle.Create(5, 2)), "Overwrite existing key when full succeeds");
            }
            finally
            {
                tinyArena.Dispose();
            }
        }
        finally
        {
            compactArena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after AssetRegistry named shader tests");
    }

    private static void TestBuiltInUiShadersSpirvAndMsl()
    {
        NativeMemoryTracker.ResetStatsForTest();
        Assert.True(ShaderCross.Init(), "ShaderCross.Init succeeded for UI shaders");
        try
        {
            string shadersDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            string[] files =
            [
                "sprite_3d.hlsl",
                "ui_rounded_panel.hlsl",
                "ui_sheen.hlsl",
                "ui_radial_fill.hlsl",
                "ui_gradient.hlsl",
            ];

            foreach (string file in files)
            {
                string fullPath = Path.Combine(shadersDir, file);
                Assert.True(File.Exists(fullPath), $"UI shader file exists: {fullPath}");
                string src = File.ReadAllText(fullPath);

                foreach (var (entry, stage) in new[] { ("VSMain", ShaderCross.ShaderStage.Vertex), ("PSMain", ShaderCross.ShaderStage.Fragment) })
                {
                    nint spirvPtr = ShaderCross.CompileSPIRVFromHLSL(src, entry, stage, out nuint spirvSize);
                    Assert.True(spirvPtr != nint.Zero && spirvSize > 0, $"SPIR-V compiled: {file} ({entry})");
                    try
                    {
                        nint metaPtr = ShaderCross.ReflectGraphicsSPIRV(spirvPtr, spirvSize, 0);
                        Assert.True(metaPtr != nint.Zero, $"SPIR-V reflected: {file} ({entry})");
                        try
                        {
                            var meta = *(ShaderCross.GraphicsShaderMetadata*)metaPtr;
                            if (stage == ShaderCross.ShaderStage.Fragment)
                            {
                                Assert.Equal(1u, meta.ResourceInfo.NumSamplers, $"{file} PSMain reflects 1 sampler (SpriteTex)");
                            }
                            else
                            {
                                Assert.Equal(1u, meta.ResourceInfo.NumStorageBuffers, $"{file} VSMain reflects 1 storage buffer (Sprites)");
                                Assert.Equal(2u, meta.ResourceInfo.NumUniformBuffers, $"{file} VSMain reflects 2 uniform buffers (Camera+Batch)");
                            }
                        }
                        finally
                        {
                            SDL.Free(metaPtr);
                        }

                        var info = new ShaderCross.SPIRVInfo
                        {
                            ByteCode = spirvPtr,
                            ByteCodeSize = spirvSize,
                            ManagedEntrypoint = entry,
                            ShaderStage = stage,
                            Props = 0,
                        };
                        nint mslPtr = ShaderCross.TranspileMSLFromSPIRV(in info);
                        Assert.True(mslPtr != nint.Zero, $"MSL transpiled: {file} ({entry})");
                        try
                        {
                            string mslCode = Marshal.PtrToStringUTF8(mslPtr) ?? string.Empty;
                            string expectedToken = stage == ShaderCross.ShaderStage.Vertex ? "vertex" : "fragment";
                            Assert.True(mslCode.Contains(expectedToken), $"MSL contains '{expectedToken}' for {file} ({entry})");
                        }
                        finally
                        {
                            SDL.Free(mslPtr);
                        }
                    }
                    finally
                    {
                        SDL.Free(spirvPtr);
                    }
                }
            }
        }
        finally
        {
            ShaderCross.Quit();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after UI shader SPIR-V/MSL test");
    }

    private static void TestGpuBuiltInUiShadersCompileRegisterAndRender()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 4 * 1024 * 1024, 2 * 1024 * 1024, 256 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 64);
        var bundleArena = LinearArena.Create(1 * 1024 * 1024);
        var bundleId = BundleId.Create(88, 1);

        const int W = 320;
        const int H = 180;
        PlatformWindow window = PlatformSystem.InitWindow("BringEngine Built-In UI Shaders GPU Test", W, H, hidden: true);
        GpuContext* gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
        GpuSystem.Init(gpu, window.Window, ref alloc.Persistent, ref world.Assets, debugMode: true);

        try
        {
            ShaderSystem.CompileBuiltinShaders(ref *gpu);

            Assert.True(gpu->BuiltinUiRoundedPanelShader.IsValid, "BuiltinUiRoundedPanelShader compiled");
            Assert.True(gpu->BuiltinUiSheenShader.IsValid, "BuiltinUiSheenShader compiled");
            Assert.True(gpu->BuiltinUiRadialFillShader.IsValid, "BuiltinUiRadialFillShader compiled");
            Assert.True(gpu->BuiltinUiGradientShader.IsValid, "BuiltinUiGradientShader compiled");

            // Verify layout, samplers, pipelines, and built-in release protection
            ShaderHandle* uiHandles = stackalloc ShaderHandle[4]
            {
                gpu->BuiltinUiRoundedPanelShader,
                gpu->BuiltinUiSheenShader,
                gpu->BuiltinUiRadialFillShader,
                gpu->BuiltinUiGradientShader,
            };
            for (int i = 0; i < 4; i++)
            {
                GpuShaderSlot* slot = ShaderSystem.TryGetShader(in *gpu, uiHandles[i]);
                Assert.True(slot != null, $"UI shader slot[{i}] alive");
                Assert.Equal((byte)ShaderVertexLayout.InstancedQuad, (byte)slot->Layout, $"UI shader[{i}] layout == InstancedQuad");
                Assert.Equal((byte)1, slot->FragmentSamplerCount, $"UI shader[{i}] FragmentSamplerCount == 1");
                Assert.True(slot->PipelineOverlayNoDepth != nint.Zero, $"UI shader[{i}] PipelineOverlayNoDepth built");
                Assert.True(slot->PipelineAlphaBlend != nint.Zero, $"UI shader[{i}] PipelineAlphaBlend built");
                Assert.True(slot->PipelineAdditiveNoDepth != nint.Zero, $"UI shader[{i}] PipelineAdditiveNoDepth built");
                Assert.True(!ShaderSystem.ReleaseShader(ref *gpu, uiHandles[i]), $"ReleaseShader refuses built-in UI shader[{i}]");
            }

            // RegisterBuiltInUiShaders + TryGetBuiltInUiShader (0 GC)
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            int regCount = ShaderSystem.RegisterBuiltInUiShaders(in *gpu, ref world.Assets);
            bool gotRounded = ShaderSystem.TryGetBuiltInUiShader(in *gpu, BuiltInUiShaders.RoundedPanelId, out ShaderHandle hRounded);
            bool gotSheen = ShaderSystem.TryGetBuiltInUiShader(in *gpu, BuiltInUiShaders.SheenId, out ShaderHandle hSheen);
            bool gotRadial = ShaderSystem.TryGetBuiltInUiShader(in *gpu, BuiltInUiShaders.RadialFillId, out ShaderHandle hRadial);
            bool gotGradient = ShaderSystem.TryGetBuiltInUiShader(in *gpu, BuiltInUiShaders.GradientId, out ShaderHandle hGradient);
            bool gotUnknown = ShaderSystem.TryGetBuiltInUiShader(in *gpu, StringId.Hash("builtin/unknown"), out ShaderHandle hUnknown);
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(0L, gcAfter - gcBefore, "RegisterBuiltInUiShaders + TryGetBuiltInUiShader allocate 0 GC bytes");
            Assert.Equal(4, regCount, "RegisterBuiltInUiShaders registered all 4 shaders");
            Assert.True(gotRounded && hRounded == gpu->BuiltinUiRoundedPanelShader, "TryGetBuiltInUiShader RoundedPanel");
            Assert.True(gotSheen && hSheen == gpu->BuiltinUiSheenShader, "TryGetBuiltInUiShader Sheen");
            Assert.True(gotRadial && hRadial == gpu->BuiltinUiRadialFillShader, "TryGetBuiltInUiShader RadialFill");
            Assert.True(gotGradient && hGradient == gpu->BuiltinUiGradientShader, "TryGetBuiltInUiShader Gradient");
            Assert.True(!gotUnknown && !hUnknown.IsValid, "TryGetBuiltInUiShader returns false for unknown name");

            Assert.Equal(hRounded.Raw, AssetSystem.FindShader(in world.Assets, StringId.Hash(BuiltInUiShaders.RoundedPanel)).Raw, "AssetSystem.FindShader RoundedPanel");
            Assert.Equal(hSheen.Raw, AssetSystem.FindShader(in world.Assets, StringId.Hash(BuiltInUiShaders.Sheen)).Raw, "AssetSystem.FindShader Sheen");
            Assert.Equal(hRadial.Raw, AssetSystem.FindShader(in world.Assets, StringId.Hash(BuiltInUiShaders.RadialFill)).Raw, "AssetSystem.FindShader RadialFill");
            Assert.Equal(hGradient.Raw, AssetSystem.FindShader(in world.Assets, StringId.Hash(BuiltInUiShaders.Gradient)).Raw, "AssetSystem.FindShader Gradient");

            // Render all 4 built-in UI shaders offscreen and verify pixels!
            CameraHandle cam = CameraSystem.CreateOrthographicUI(ref world.Cameras, W, H, depthOrder: 0, layerMask: 1u << 31);
            CameraData* camPtr = CameraSystem.TryGetPtr(in world.Cameras, cam);
            camPtr->ClearFlags = CameraClearFlags.SolidColor;
            camPtr->ClearColor = new ColorF(0f, 0f, 0f, 1f);

            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("ui_sh_white"));
            var panelReg = new SpriteRegionData
            {
                Name = StringId.Hash("ui_sh_white_9s"),
                OwnerBundle = bundleId,
                AtlasTexture = whiteTex,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                PixelSize = new Vec2(64f, 64f),
                SliceBorders = new Vec4(16f, 16f, 16f, 16f),
                Pivot = Vec2.Zero,
                Valid = 1,
            };

            // 1. 9-sliced Rounded Panel at (10, 80), 120x80, radius=24px
            EntityId eRounded = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, eRounded, new Vec3(10f, 80f, 0f));
            SpriteData spRounded = RenderComponentSystem.DefaultUiSlicedPanel(eRounded, in panelReg, new Vec2(120f, 80f), overlayOrder: 1);
            spRounded.Color = new ColorF(0.2f, 0.6f, 1.0f, 1.0f);
            spRounded.CustomShader = hRounded;
            spRounded.CustomParams = new Vec4(24f, 0f, 0f, 0f);
            RenderComponentSystem.AddSprite(ref world.RenderComponents, in spRounded);

            // 2. Radial Fill donut at (150, 80), 80x80, fill=0.25 (12 -> 3 o'clock CW), inner=0.2
            EntityId eRadial = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, eRadial, new Vec3(150f, 80f, 0f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = eRadial,
                Texture = whiteTex,
                CustomShader = hRadial,
                Size = new Vec2(80f, 80f),
                Pivot = Vec2.Zero,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.0f, 1.0f, 0.2f, 1.0f),
                CustomParams = new Vec4(0.25f, 0.0f, 0.2f, 1.0f),
                LayerMask = 1u << 31,
                OverlayOrder = 2,
                BlendMode = SpriteBlendMode.AlphaBlend,
                DrawMode = SpriteDrawMode.Simple,
                Visible = 1,
                DepthTest = 0,
            });

            // 3. Vertical Gradient panel at (240, 80), 70x80, angle=0 (top->bottom), endFactor=0.35
            EntityId eGrad = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, eGrad, new Vec3(240f, 80f, 0f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = eGrad,
                Texture = whiteTex,
                CustomShader = hGradient,
                Size = new Vec2(70f, 80f),
                Pivot = Vec2.Zero,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.9f, 0.9f, 0.9f, 1.0f),
                CustomParams = new Vec4(0.0f, 0.0f, 0.35f, 0.0f),
                LayerMask = 1u << 31,
                OverlayOrder = 3,
                BlendMode = SpriteBlendMode.AlphaBlend,
                DrawMode = SpriteDrawMode.Simple,
                Visible = 1,
                DepthTest = 0,
            });

            // 4. Sheen panel at (10, 10), 120x50, speed=0.5, width=0.2, intensity=0.5, tilt=0.4
            EntityId eSheen = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, eSheen, new Vec3(10f, 10f, 0f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = eSheen,
                Texture = whiteTex,
                CustomShader = hSheen,
                Size = new Vec2(120f, 50f),
                Pivot = Vec2.Zero,
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0.5f, 0.5f, 0.5f, 1.0f),
                CustomParams = new Vec4(0.5f, 0.2f, 0.5f, 0.4f),
                LayerMask = 1u << 31,
                OverlayOrder = 4,
                BlendMode = SpriteBlendMode.AlphaBlend,
                DrawMode = SpriteDrawMode.Simple,
                Visible = 1,
                DepthTest = 0,
            });

            // Step to t = 1.0s so frac(t * 0.5) = 0.5 places sheen peak dead-center of widget 4
            world.TotalTime = 1.0f - (1f / 60f);
            byte[] rgba = new byte[W * H * 4];
            GpuSystem.EnsureCaptureTarget(ref *gpu, W, H);
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 1f / 60f, W, H);
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, captureToOffscreen: true);
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgba), "Read UI shader capture");

            // Helper: UI (x, y) Y-up -> capture buffer index (top-down)
            static int Pix(int uiX, int uiY) => ((H - 1 - uiY) * W + uiX) * 4;

            // 1. Rounded 9-slice panel: top-left corner masked out, center opaque blue
            int roundCorner = Pix(12, 158);
            int roundCenter = Pix(70, 120);
            Assert.True(rgba[roundCorner + 0] < 15 && rgba[roundCorner + 1] < 15 && rgba[roundCorner + 2] < 15,
                $"Rounded panel corner masked to black, got ({rgba[roundCorner]},{rgba[roundCorner + 1]},{rgba[roundCorner + 2]})");
            Assert.True(rgba[roundCenter + 2] > 200 && rgba[roundCenter + 1] > 110,
                $"Rounded panel center rendered blue, got ({rgba[roundCenter]},{rgba[roundCenter + 1]},{rgba[roundCenter + 2]})");

            // 2. Radial donut fill: 1:30 filled green, center hole & 10:30 masked out
            int radFilled = Pix(210, 140);
            int radHole = Pix(190, 120);
            int radEmpty = Pix(170, 140);
            Assert.True(rgba[radFilled + 1] > 200 && rgba[radFilled + 0] < 30,
                $"Radial fill 1:30 quadrant lit green, got ({rgba[radFilled]},{rgba[radFilled + 1]},{rgba[radFilled + 2]})");
            Assert.True(rgba[radHole + 1] < 15, $"Radial donut center hole masked out, got G={rgba[radHole + 1]}");
            Assert.True(rgba[radEmpty + 1] < 15, $"Radial fill 10:30 quadrant masked out, got G={rgba[radEmpty + 1]}");

            // 3. Gradient: top brighter than bottom
            int gradTop = Pix(275, 152);
            int gradBot = Pix(275, 88);
            Assert.True(rgba[gradTop + 0] > rgba[gradBot + 0] + 40 && rgba[gradBot + 0] > 40,
                $"Gradient top ({rgba[gradTop]}) brighter than bottom ({rgba[gradBot]})");

            // 4. Sheen: center brightened by sweep band relative to far corner
            int sheenCenter = Pix(70, 35);
            int sheenCorner = Pix(16, 55);
            Assert.True(rgba[sheenCenter + 0] > rgba[sheenCorner + 0] + 30,
                $"Sheen center ({rgba[sheenCenter]}) brighter than unlit corner ({rgba[sheenCorner]})");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            GpuSystem.Dispose(ref *gpu, ref world.Assets);
            PlatformSystem.Shutdown(ref window);
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after GPU built-in UI shaders test");
    }

    private static void TestGpuInstancedQuadRejectsMismatchedBindingsCleanly()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 64, 32);

        PlatformWindow window = PlatformSystem.InitWindow("BringEngine InstancedQuad Validation Test", 160, 120, hidden: true);
        GpuContext* gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
        GpuSystem.Init(gpu, window.Window, ref alloc.Persistent, ref world.Assets, debugMode: true);

        static int CountAliveShaderSlots(in GpuContext ctx)
        {
            int alive = 0;
            for (int i = 0; i < ctx.MaxShaders; i++)
            {
                if (ctx.Shaders[i].Alive != 0)
                {
                    alive++;
                }
            }

            return alive;
        }

        try
        {
            int slotsBefore = CountAliveShaderSlots(in *gpu);

            // 1. Mesh3D-style shader with vertex attribute inputs + 2 VS storage buffers must be rejected for InstancedQuad
            const string Mesh3DStyleHlsl = """
                #pragma pack_matrix(column_major)

                struct VSInput
                {
                    float3 Position : TEXCOORD0;
                    float2 Uv       : TEXCOORD1;
                    uint   InstId   : SV_InstanceID;
                };

                StructuredBuffer<float4> Buf0 : register(t0, space0);
                StructuredBuffer<float4> Buf1 : register(t1, space0);

                struct PSInput
                {
                    float4 ClipPos : SV_Position;
                    float2 Uv      : TEXCOORD0;
                };

                PSInput VSMain(VSInput input)
                {
                    PSInput o;
                    float4 b = Buf0[input.InstId] + Buf1[input.InstId];
                    o.ClipPos = float4(input.Position + b.xyz, 1.0);
                    o.Uv = input.Uv;
                    return o;
                }

                float4 PSMain(PSInput input) : SV_Target0
                {
                    return float4(input.Uv, 0.0, 1.0);
                }
                """;

            bool threwMesh3D = false;
            try
            {
                _ = ShaderSystem.CompileFromSource(
                    ref *gpu,
                    Mesh3DStyleHlsl,
                    "bad_mesh3d_as_instanced_quad",
                    ShaderVertexLayout.InstancedQuad,
                    SDL.GPUCullMode.None);
            }
            catch (InvalidOperationException ex)
            {
                threwMesh3D = ex.Message.Contains("InstancedQuad", StringComparison.Ordinal);
            }

            Assert.True(threwMesh3D, "Mesh3D shader with vertex inputs & 2 VS storage buffers throws InvalidOperationException for InstancedQuad");
            Assert.Equal(slotsBefore, CountAliveShaderSlots(in *gpu), "Zero GPU shader slots leaked after rejected Mesh3D VS compile");

            // 2. Valid InstancedQuad VS + 2-sampler fragment shader must be rejected (and cleanly release the already-created VS)
            const string TwoSamplerPsHlsl = """
                #pragma pack_matrix(column_major)

                struct PSInput
                {
                    float4 ClipPos : SV_Position;
                    float2 Uv      : TEXCOORD0;
                };

                PSInput VSMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
                {
                    PSInput o;
                    o.ClipPos = float4(0.0, 0.0, 0.0, 1.0);
                    o.Uv = float2(0.5, 0.5);
                    return o;
                }

                SamplerState Samp0 : register(s0, space2);
                Texture2D Tex0     : register(t0, space2);
                SamplerState Samp1 : register(s1, space2);
                Texture2D Tex1     : register(t1, space2);

                float4 PSMain(PSInput input) : SV_Target0
                {
                    return Tex0.Sample(Samp0, input.Uv) + Tex1.Sample(Samp1, input.Uv);
                }
                """;

            bool threwTwoSampler = false;
            try
            {
                _ = ShaderSystem.CompileFromSource(
                    ref *gpu,
                    TwoSamplerPsHlsl,
                    "bad_2sampler_instanced_quad",
                    ShaderVertexLayout.InstancedQuad,
                    SDL.GPUCullMode.None);
            }
            catch (InvalidOperationException ex)
            {
                threwTwoSampler = ex.Message.Contains("InstancedQuad", StringComparison.Ordinal);
            }

            Assert.True(threwTwoSampler, "2-sampler fragment shader throws InvalidOperationException for InstancedQuad");
            Assert.Equal(slotsBefore, CountAliveShaderSlots(in *gpu), "Zero GPU shader slots leaked after rejected 2-sampler PS compile");

            // 3. Valid 0-sampler procedural InstancedQuad shader compiles and releases cleanly afterwards
            const string ValidProceduralUiHlsl = """
                #pragma pack_matrix(column_major)

                struct PSInput
                {
                    float4 ClipPos : SV_Position;
                    float2 Uv      : TEXCOORD0;
                };

                PSInput VSMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
                {
                    PSInput o;
                    o.ClipPos = float4(0.0, 0.0, 0.0, 1.0);
                    o.Uv = float2(0.5, 0.5);
                    return o;
                }

                float4 PSMain(PSInput input) : SV_Target0
                {
                    return float4(input.Uv, 1.0, 1.0);
                }
                """;

            ShaderHandle validHandle = ShaderSystem.CompileFromSource(
                ref *gpu,
                ValidProceduralUiHlsl,
                "valid_procedural_instanced_quad",
                ShaderVertexLayout.InstancedQuad,
                SDL.GPUCullMode.None);
            Assert.True(validHandle.IsValid, "Valid procedural InstancedQuad shader compiles cleanly after rejections");
            Assert.Equal(slotsBefore + 1, CountAliveShaderSlots(in *gpu), "Valid shader occupies exactly 1 slot");
            Assert.True(ShaderSystem.ReleaseShader(ref *gpu, validHandle), "Valid shader releases cleanly");
            Assert.Equal(slotsBefore, CountAliveShaderSlots(in *gpu), "Releasing valid shader returns slot count to baseline");
        }
        finally
        {
            GpuSystem.Dispose(ref *gpu, ref world.Assets);
            PlatformSystem.Shutdown(ref window);
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after GPU InstancedQuad validation test");
    }
}
