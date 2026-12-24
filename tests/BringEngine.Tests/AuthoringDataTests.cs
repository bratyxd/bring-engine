using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using BringEngine.Assets;
using BringEngine.Assets.Compression;
using BringEngine.Assets.Data;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Gltf;
using BringEngine.Assets.Packing;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Storage;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Collision;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using SDL3;

namespace BringEngine.Tests;

public static unsafe class AuthoringDataTests
{
    public static void RunAll(bool headlessOnly)
    {
        Console.WriteLine("\n=== Phase 1 & 2 Authoring Data, Tilemap Importers, UI Layout, AssetWatch & Offscreen Viewport Tests ===");
        Assert.Run("VfxAndLookJsonRoundTripAndBpack", &TestVfxAndLookJsonRoundTripAndBpack);
        Assert.Run("VfxAndLookRegressions", &TestVfxAndLookRegressions);
        Assert.Run("LevelDataRoundTripInstantiationAndQueries", &TestLevelDataRoundTripInstantiationAndQueries);
        Assert.Run("LevelData_OmitsSortingFields_AndLoadsLegacySortingJsonGracefully", &TestLevelDataLegacySortingCompatibility);
        Assert.Run("LevelData_ShowcaseArenaEmptyParentGrouping", &TestShowcaseArenaEmptyParentGrouping);
        Assert.Run("LevelDataRegressions", &TestLevelDataRegressions);
        Assert.Run("UiLayoutRoundTripInteractionAndZeroGc", &TestUiLayoutRoundTripInteractionAndZeroGc);
        Assert.Run("HierarchicalVisibility_LevelAndUiRuntimeAndZeroGc", &TestHierarchicalVisibilityLevelAndUi);
        Assert.Run("UiLayoutRegressions", &TestUiLayoutRegressions);
        Assert.Run("LdtkAndTiledImporters", &TestLdtkAndTiledImporters);
        Assert.Run("TilemapImporterRegressions", &TestTilemapImporterRegressions);
        Assert.Run("AssetWatchSystemHotReloadZeroGcAndShutdown", &TestAssetWatchSystemHotReloadZeroGcAndShutdown);
        Assert.Run("AssetWatchRegressions", &TestAssetWatchRegressions);
        Assert.Run("AssetWatchSkipDirectoriesNoOverflow", &TestAssetWatchSkipDirectoriesNoOverflow);
        Assert.Run("BringProjectFileRoundTripDiscoveryAndRegressions", &TestBringProjectFile);

        if (!headlessOnly)
        {
            Assert.Run("OffscreenSceneColorViewportHook", &TestOffscreenSceneColorViewportHook);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"br_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static void AtomicReplaceFile(string targetPath, byte[] content)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmpPath, content);
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    private static void AssertVec2Near(Vec2 expected, Vec2 actual, float eps, string label)
    {
        Assert.Near(expected.X, actual.X, eps, $"{label}.X");
        Assert.Near(expected.Y, actual.Y, eps, $"{label}.Y");
    }

    private static void AssertVec3Near(Vec3 expected, Vec3 actual, float eps, string label)
    {
        Assert.Near(expected.X, actual.X, eps, $"{label}.X");
        Assert.Near(expected.Y, actual.Y, eps, $"{label}.Y");
        Assert.Near(expected.Z, actual.Z, eps, $"{label}.Z");
    }

    private static void AssertVec4Near(Vec4 expected, Vec4 actual, float eps, string label)
    {
        Assert.Near(expected.X, actual.X, eps, $"{label}.X");
        Assert.Near(expected.Y, actual.Y, eps, $"{label}.Y");
        Assert.Near(expected.Z, actual.Z, eps, $"{label}.Z");
        Assert.Near(expected.W, actual.W, eps, $"{label}.W");
    }

    private static void AssertColorNear(ColorF expected, ColorF actual, float eps, string label)
    {
        Assert.Near(expected.R, actual.R, eps, $"{label}.R");
        Assert.Near(expected.G, actual.G, eps, $"{label}.G");
        Assert.Near(expected.B, actual.B, eps, $"{label}.B");
        Assert.Near(expected.A, actual.A, eps, $"{label}.A");
    }

    private static void AssertVfxPresetsEqual(in VfxPresetData expected, in VfxPresetData actual, string context)
    {
        Assert.Equal(expected.Name.ToString(), actual.Name.ToString(), $"{context}: Name");
        Assert.Equal(expected.TextureName.ToString(), actual.TextureName.ToString(), $"{context}: TextureName");
        Assert.Equal(expected.SpriteRegionName.ToString(), actual.SpriteRegionName.ToString(), $"{context}: SpriteRegionName");
        Assert.Equal(expected.CustomShaderName.ToString(), actual.CustomShaderName.ToString(), $"{context}: CustomShaderName");
        Assert.Equal((byte)expected.Shape, (byte)actual.Shape, $"{context}: Shape");
        Assert.Equal((byte)expected.BlendMode, (byte)actual.BlendMode, $"{context}: BlendMode");
        Assert.Equal(expected.Enabled, actual.Enabled, $"{context}: Enabled");
        Assert.Equal(expected.WorldSpace, actual.WorldSpace, $"{context}: WorldSpace");
        Assert.Equal(expected.StretchedBillboard, actual.StretchedBillboard, $"{context}: StretchedBillboard");
        Assert.Equal(expected.AtlasColumns, actual.AtlasColumns, $"{context}: AtlasColumns");
        Assert.Equal(expected.AtlasRows, actual.AtlasRows, $"{context}: AtlasRows");
        AssertVec3Near(expected.ShapeExtents, actual.ShapeExtents, 1e-4f, $"{context}: ShapeExtents");
        AssertVec3Near(expected.BaseDirection, actual.BaseDirection, 1e-4f, $"{context}: BaseDirection");
        Assert.Near(expected.SpreadAngleRad, actual.SpreadAngleRad, 1e-4f, $"{context}: SpreadAngleRad");
        Assert.Near(expected.EmitRate, actual.EmitRate, 1e-4f, $"{context}: EmitRate");
        Assert.Equal(expected.InitialBurst, actual.InitialBurst, $"{context}: InitialBurst");
        Assert.Near(expected.LifetimeMin, actual.LifetimeMin, 1e-4f, $"{context}: LifetimeMin");
        Assert.Near(expected.LifetimeMax, actual.LifetimeMax, 1e-4f, $"{context}: LifetimeMax");
        Assert.Near(expected.SpeedMin, actual.SpeedMin, 1e-4f, $"{context}: SpeedMin");
        Assert.Near(expected.SpeedMax, actual.SpeedMax, 1e-4f, $"{context}: SpeedMax");
        Assert.Near(expected.StartSizeMin, actual.StartSizeMin, 1e-4f, $"{context}: StartSizeMin");
        Assert.Near(expected.StartSizeMax, actual.StartSizeMax, 1e-4f, $"{context}: StartSizeMax");
        Assert.Near(expected.EndSizeMin, actual.EndSizeMin, 1e-4f, $"{context}: EndSizeMin");
        Assert.Near(expected.EndSizeMax, actual.EndSizeMax, 1e-4f, $"{context}: EndSizeMax");
        Assert.Near(expected.AngularVelMin, actual.AngularVelMin, 1e-4f, $"{context}: AngularVelMin");
        Assert.Near(expected.AngularVelMax, actual.AngularVelMax, 1e-4f, $"{context}: AngularVelMax");
        AssertVec3Near(expected.Gravity, actual.Gravity, 1e-4f, $"{context}: Gravity");
        Assert.Near(expected.Drag, actual.Drag, 1e-4f, $"{context}: Drag");
        Assert.Near(expected.Turbulence, actual.Turbulence, 1e-4f, $"{context}: Turbulence");
        AssertColorNear(expected.StartColor, actual.StartColor, 1e-4f, $"{context}: StartColor");
        AssertColorNear(expected.EndColor, actual.EndColor, 1e-4f, $"{context}: EndColor");
        Assert.Equal(expected.LayerMask, actual.LayerMask, $"{context}: LayerMask");
        Assert.Equal(expected.Seed, actual.Seed, $"{context}: Seed");
        AssertVec4Near(expected.BaseUvRect, actual.BaseUvRect, 1e-4f, $"{context}: BaseUvRect");
        Assert.Equal((byte)expected.FlipbookMode, (byte)actual.FlipbookMode, $"{context}: FlipbookMode");
        Assert.Equal(expected.FlipbookRandomStart, actual.FlipbookRandomStart, $"{context}: FlipbookRandomStart");
        Assert.Equal(expected.FlipbookBlend, actual.FlipbookBlend, $"{context}: FlipbookBlend");
        Assert.Equal(expected.FlipbookFrameCount, actual.FlipbookFrameCount, $"{context}: FlipbookFrameCount");
        Assert.Near(expected.FlipbookFps, actual.FlipbookFps, 1e-4f, $"{context}: FlipbookFps");
    }

    private static void AssertLookPresetsEqual(in LookPresetData expected, in LookPresetData actual, string context)
    {
        Assert.Equal(expected.Name.ToString(), actual.Name.ToString(), $"{context}: Name");
        Assert.Equal(expected.CustomPostFxShaderName.ToString(), actual.CustomPostFxShaderName.ToString(), $"{context}: CustomPostFxShaderName");

        AssertVec3Near(expected.Lighting.SunDirection, actual.Lighting.SunDirection, 1e-4f, $"{context}: SunDirection");
        Assert.Near(expected.Lighting.SunIntensity, actual.Lighting.SunIntensity, 1e-4f, $"{context}: SunIntensity");
        AssertColorNear(expected.Lighting.SunColor, actual.Lighting.SunColor, 1e-4f, $"{context}: SunColor");
        AssertColorNear(expected.Lighting.AmbientSky, actual.Lighting.AmbientSky, 1e-4f, $"{context}: AmbientSky");
        AssertColorNear(expected.Lighting.AmbientGround, actual.Lighting.AmbientGround, 1e-4f, $"{context}: AmbientGround");
        AssertColorNear(expected.Lighting.FogColor, actual.Lighting.FogColor, 1e-4f, $"{context}: FogColor");
        Assert.Near(expected.Lighting.FogDensity, actual.Lighting.FogDensity, 1e-5f, $"{context}: FogDensity");

        AssertVec4Near(expected.Lighting.PointLightPos0, actual.Lighting.PointLightPos0, 1e-4f, $"{context}: PointLightPos0");
        AssertVec4Near(expected.Lighting.PointLightColor0, actual.Lighting.PointLightColor0, 1e-4f, $"{context}: PointLightColor0");
        AssertVec4Near(expected.Lighting.PointLightPos1, actual.Lighting.PointLightPos1, 1e-4f, $"{context}: PointLightPos1");
        AssertVec4Near(expected.Lighting.PointLightColor1, actual.Lighting.PointLightColor1, 1e-4f, $"{context}: PointLightColor1");
        AssertVec4Near(expected.Lighting.PointLightPos2, actual.Lighting.PointLightPos2, 1e-4f, $"{context}: PointLightPos2");
        AssertVec4Near(expected.Lighting.PointLightColor2, actual.Lighting.PointLightColor2, 1e-4f, $"{context}: PointLightColor2");
        AssertVec4Near(expected.Lighting.PointLightPos3, actual.Lighting.PointLightPos3, 1e-4f, $"{context}: PointLightPos3");
        AssertVec4Near(expected.Lighting.PointLightColor3, actual.Lighting.PointLightColor3, 1e-4f, $"{context}: PointLightColor3");

        AssertVec3Near(expected.Lighting.ShadowCenter, actual.Lighting.ShadowCenter, 1e-4f, $"{context}: ShadowCenter");
        Assert.Near(expected.Lighting.ShadowDistance, actual.Lighting.ShadowDistance, 1e-4f, $"{context}: ShadowDistance");
        Assert.Near(expected.Lighting.ShadowBias, actual.Lighting.ShadowBias, 1e-5f, $"{context}: ShadowBias");
        Assert.Near(expected.Lighting.ShadowNormalBias, actual.Lighting.ShadowNormalBias, 1e-5f, $"{context}: ShadowNormalBias");
        Assert.Near(expected.Lighting.ShadowStrength, actual.Lighting.ShadowStrength, 1e-4f, $"{context}: ShadowStrength");
        Assert.Equal(expected.Lighting.ShadowMapSize, actual.Lighting.ShadowMapSize, $"{context}: ShadowMapSize");
        Assert.Equal(expected.Lighting.ShadowsEnabled, actual.Lighting.ShadowsEnabled, $"{context}: ShadowsEnabled");

        Assert.Equal(expected.PostFx.Enabled, actual.PostFx.Enabled, $"{context}: PostFx.Enabled");
        Assert.Equal(expected.PostFx.BloomEnabled, actual.PostFx.BloomEnabled, $"{context}: PostFx.BloomEnabled");
        Assert.Equal((byte)expected.PostFx.ToneMap, (byte)actual.PostFx.ToneMap, $"{context}: PostFx.ToneMap");
        Assert.Equal(expected.PostFx.BloomBlurPasses, actual.PostFx.BloomBlurPasses, $"{context}: PostFx.BloomBlurPasses");
        Assert.Near(expected.PostFx.Exposure, actual.PostFx.Exposure, 1e-4f, $"{context}: PostFx.Exposure");
        Assert.Near(expected.PostFx.Gamma, actual.PostFx.Gamma, 1e-4f, $"{context}: PostFx.Gamma");
        Assert.Near(expected.PostFx.BloomThreshold, actual.PostFx.BloomThreshold, 1e-4f, $"{context}: PostFx.BloomThreshold");
        Assert.Near(expected.PostFx.BloomSoftKnee, actual.PostFx.BloomSoftKnee, 1e-4f, $"{context}: PostFx.BloomSoftKnee");
        Assert.Near(expected.PostFx.BloomIntensity, actual.PostFx.BloomIntensity, 1e-4f, $"{context}: PostFx.BloomIntensity");
        Assert.Near(expected.PostFx.VignetteIntensity, actual.PostFx.VignetteIntensity, 1e-4f, $"{context}: PostFx.VignetteIntensity");
        Assert.Near(expected.PostFx.VignetteSmoothness, actual.PostFx.VignetteSmoothness, 1e-4f, $"{context}: PostFx.VignetteSmoothness");
        Assert.Near(expected.PostFx.Saturation, actual.PostFx.Saturation, 1e-4f, $"{context}: PostFx.Saturation");
        Assert.Near(expected.PostFx.Contrast, actual.PostFx.Contrast, 1e-4f, $"{context}: PostFx.Contrast");
        Assert.Equal(expected.PostFx.UiCameraDepthCutoff, actual.PostFx.UiCameraDepthCutoff, $"{context}: PostFx.UiCameraDepthCutoff");
        AssertVec4Near(expected.PostFx.CustomParams0, actual.PostFx.CustomParams0, 1e-4f, $"{context}: PostFx.CustomParams0");
        AssertVec4Near(expected.PostFx.CustomParams1, actual.PostFx.CustomParams1, 1e-4f, $"{context}: PostFx.CustomParams1");
    }

    // =========================================================================
    // 1. VFX & Look JSON Round-Trip, .bpack RawBlob Loading & Zero-GC Live Apply
    // =========================================================================

    private static void TestVfxAndLookJsonRoundTripAndBpack()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("vfxlook");
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        BundleId bundleId = BundleId.Create(1, 1);

        try
        {
            VfxPresetData expectedVfx = new VfxPresetData
            {
                Name = FixedString64.From("ember_fountain"),
                TextureName = FixedString256.From("vfx_ember_tex"),
                SpriteRegionName = FixedString256.From("vfx/ember_sheet"),
                CustomShaderName = FixedString256.From("shaders/custom_ember"),
                Shape = ParticleShape.CircleXZ,
                BlendMode = ParticleBlendMode.Alpha,
                Enabled = 1,
                WorldSpace = 0,
                StretchedBillboard = 1,
                AtlasColumns = 4,
                AtlasRows = 2,
                ShapeExtents = new Vec3(1.25f, 0.5f, 1.75f),
                BaseDirection = new Vec3(0.2f, 0.95f, -0.1f),
                SpreadAngleRad = 0.85f,
                EmitRate = 64.5f,
                InitialBurst = 24,
                LifetimeMin = 0.35f,
                LifetimeMax = 1.65f,
                SpeedMin = 2.1f,
                SpeedMax = 5.8f,
                StartSizeMin = 0.12f,
                StartSizeMax = 0.44f,
                EndSizeMin = 0.03f,
                EndSizeMax = 0.09f,
                AngularVelMin = -3.5f,
                AngularVelMax = 4.25f,
                Gravity = new Vec3(0.15f, -6.2f, -0.35f),
                Drag = 0.75f,
                Turbulence = 0.6f,
                StartColor = new ColorF(1.0f, 0.72f, 0.18f, 0.95f),
                EndColor = new ColorF(0.45f, 0.08f, 0.02f, 0.0f),
                LayerMask = 5u,
                Seed = 9001u,
                BaseUvRect = new Vec4(0.125f, 0.25f, 0.5f, 0.5f),
                FlipbookMode = ParticleFlipbookMode.PingPong,
                FlipbookRandomStart = 1,
                FlipbookBlend = 1,
                FlipbookFrameCount = 7,
                FlipbookFps = 18.5f,
            };

            SceneLighting customLighting = SceneLighting.Default;
            customLighting.SunDirection = new Vec3(-0.35f, 0.82f, -0.45f).Normalized();
            customLighting.SunIntensity = 2.35f;
            customLighting.SunColor = new ColorF(1.0f, 0.84f, 0.68f, 1.0f);
            customLighting.AmbientSky = new ColorF(0.18f, 0.24f, 0.42f, 1.0f);
            customLighting.AmbientGround = new ColorF(0.08f, 0.06f, 0.11f, 1.0f);
            customLighting.FogColor = new ColorF(0.14f, 0.11f, 0.19f, 1.0f);
            customLighting.FogDensity = 0.028f;
            customLighting.SetPointLight(0, new Vec3(3f, 2.5f, -1f), 9.5f, new ColorF(1.0f, 0.4f, 0.15f, 1.0f), 2.8f);
            customLighting.SetPointLight(1, new Vec3(-4f, 3.0f, 2f), 11.0f, new ColorF(0.2f, 0.7f, 1.0f, 1.0f), 1.9f);
            customLighting.SetPointLight(2, new Vec3(0f, 5.5f, -6f), 14.5f, new ColorF(0.4f, 1.0f, 0.5f, 1.0f), 2.2f);
            customLighting.SetPointLight(3, new Vec3(7f, 1.2f, 4f), 6.0f, new ColorF(0.95f, 0.25f, 0.85f, 1.0f), 3.4f);
            customLighting.ShadowCenter = new Vec3(4.5f, 0.0f, -3.5f);
            customLighting.ShadowDistance = 42.0f;
            customLighting.ShadowBias = 0.0024f;
            customLighting.ShadowNormalBias = 0.055f;
            customLighting.ShadowStrength = 0.82f;
            customLighting.ShadowMapSize = 1024u;
            customLighting.ShadowsEnabled = 1;

            PostFxSettings customPostFx = new PostFxSettings
            {
                Enabled = 1,
                BloomEnabled = 1,
                ToneMap = ToneMapMode.Reinhard,
                BloomBlurPasses = 4,
                Exposure = 1.25f,
                Gamma = 1.05f,
                BloomThreshold = 0.85f,
                BloomSoftKnee = 0.65f,
                BloomIntensity = 0.48f,
                VignetteIntensity = 0.32f,
                VignetteSmoothness = 0.58f,
                Saturation = 1.15f,
                Contrast = 1.08f,
                UiCameraDepthCutoff = 75,
                CustomShader = ShaderHandle.Invalid,
                CustomParams0 = new Vec4(0.1f, 0.2f, 0.3f, 0.4f),
                CustomParams1 = new Vec4(1.5f, -2.5f, 3.25f, 0.75f),
            };

            LookPresetData expectedLook = new LookPresetData
            {
                Name = FixedString64.From("dusk_citadel"),
                CustomPostFxShaderName = FixedString256.From("postfx/filmic_grade"),
                Lighting = customLighting,
                PostFx = customPostFx,
            };

            // 1. In-memory UTF-8 JSON round-trip
            byte[] vfxBytes = VfxDataSystem.SerializeToUtf8(in expectedVfx, indented: true);
            Assert.True(VfxDataSystem.TryLoadFromBytes(vfxBytes, out VfxPresetData loadedVfxMem, out string vfxErr), $"VFX TryLoadFromBytes ok ({vfxErr})");
            AssertVfxPresetsEqual(in expectedVfx, in loadedVfxMem, "VFX bytes round-trip");

            byte[] lookBytes = LookDataSystem.SerializeToUtf8(in expectedLook, indented: true);
            Assert.True(LookDataSystem.TryLoadFromBytes(lookBytes, out LookPresetData loadedLookMem, out string lookErr), $"Look TryLoadFromBytes ok ({lookErr})");
            AssertLookPresetsEqual(in expectedLook, in loadedLookMem, "Look bytes round-trip");

            LookDataSystem.ApplyTo(in loadedLookMem, out SceneLighting appliedLighting, out PostFxSettings appliedPostFx);
            Assert.Near(expectedLook.Lighting.SunIntensity, appliedLighting.SunIntensity, 1e-4f, "Look ApplyTo copies lighting");
            Assert.Near(expectedLook.PostFx.Exposure, appliedPostFx.Exposure, 1e-4f, "Look ApplyTo copies postFx");
            Assert.True(!appliedPostFx.CustomShader.IsValid, "Look ApplyTo without GpuContext keeps CustomShader invalid");

            // 2. Disk atomic SaveToFile -> TryLoadFromFile round-trip
            string rawDir = Path.Combine(tempDir, "raw");
            string vfxFilePath = Path.Combine(rawDir, "vfx", "ember.vfx.json");
            string lookFilePath = Path.Combine(rawDir, "looks", "dusk.look.json");
            VfxDataSystem.SaveToFile(vfxFilePath, in expectedVfx, indented: true);
            LookDataSystem.SaveToFile(lookFilePath, in expectedLook, indented: true);

            Assert.True(VfxDataSystem.TryLoadFromFile(vfxFilePath, out VfxPresetData loadedVfxDisk, out string vfxDiskErr), $"VFX TryLoadFromFile ok ({vfxDiskErr})");
            AssertVfxPresetsEqual(in expectedVfx, in loadedVfxDisk, "VFX file round-trip");

            Assert.True(LookDataSystem.TryLoadFromFile(lookFilePath, out LookPresetData loadedLookDisk, out string lookDiskErr), $"Look TryLoadFromFile ok ({lookDiskErr})");
            AssertLookPresetsEqual(in expectedLook, in loadedLookDisk, "Look file round-trip");

            // 3. Pack .vfx.json and .look.json into .bpack and load back via AssetPackLoader.TryReadRawBlob
            string bpackPath = Path.Combine(tempDir, "dist", "presets.bpack");
            AssetPackBuildSummary packSummary = AssetPackBuilder.BuildPackFromDirectory(rawDir, bpackPath, PackCompressionMode.Lz4);
            Assert.Equal(2, packSummary.RawBlobCount, "Both .vfx.json and .look.json packed as RawBlobs");

            ArenaMarker scratchMark = alloc.Scratch.SaveMarker();
            Assert.True(
                AssetPackLoader.TryReadRawBlob(bpackPath, StringId.Hash("vfx/ember.vfx.json"), ref alloc.Scratch, out NativeSlice<byte> packedVfxSlice),
                "TryReadRawBlob found vfx/ember.vfx.json");
            Assert.True(
                VfxDataSystem.TryLoadFromBytes(new ReadOnlySpan<byte>(packedVfxSlice.Ptr, packedVfxSlice.Length), out VfxPresetData loadedVfxPack, out string vfxPackErr),
                $"VFX loaded from .bpack ({vfxPackErr})");
            AssertVfxPresetsEqual(in expectedVfx, in loadedVfxPack, "VFX .bpack round-trip");

            Assert.True(
                AssetPackLoader.TryReadRawBlob(bpackPath, StringId.Hash("looks/dusk.look.json"), ref alloc.Scratch, out NativeSlice<byte> packedLookSlice),
                "TryReadRawBlob found looks/dusk.look.json");
            Assert.True(
                LookDataSystem.TryLoadFromBytes(new ReadOnlySpan<byte>(packedLookSlice.Ptr, packedLookSlice.Length), out LookPresetData loadedLookPack, out string lookPackErr),
                $"Look loaded from .bpack ({lookPackErr})");
            AssertLookPresetsEqual(in expectedLook, in loadedLookPack, "Look .bpack round-trip");
            alloc.Scratch.Rollback(scratchMark);

            // 4. Spawn emitter & verify 0-GC live ApplyToEmitter without clobbering runtime transform/ownership fields
            TextureHandle emberTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("vfx_ember_tex"));
            SceneId ownerScene = SceneId.Create(3, 1);
            EntityId followEntity = EntitySystem.Spawn(ref world.Entities, ownerScene);
            Vec3 spawnPos = new Vec3(4.25f, 1.5f, -7.75f);

            EmitterHandle emHandle = VfxDataSystem.SpawnEmitter(ref world, in loadedVfxPack, spawnPos, ownerScene, followEntity);
            Assert.True(emHandle.IsValid, "VfxDataSystem.SpawnEmitter returned valid handle");

            ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in world.Particles, emHandle);
            Assert.True(em != null, "Spawned emitter resolvable");
            Assert.Equal(emberTex, em->Texture, "SpawnEmitter resolved fallback TextureName");
            Assert.Equal(expectedVfx.InitialBurst, em->PendingBurst, "SpawnEmitter queued InitialBurst");
            Assert.Equal(followEntity, em->FollowEntity, "SpawnEmitter preserved FollowEntity");
            Assert.Equal(ownerScene, em->OwnerScene, "SpawnEmitter preserved OwnerScene");
            AssertVec3Near(spawnPos, em->Position, 1e-4f, "SpawnEmitter set Position");

            VfxPresetData updatedVfx = loadedVfxPack;
            updatedVfx.Shape = ParticleShape.Box;
            updatedVfx.BlendMode = ParticleBlendMode.Additive;
            updatedVfx.EmitRate = 128.0f;
            updatedVfx.Gravity = new Vec3(0f, 2.5f, 0f);
            updatedVfx.StartColor = new ColorF(0.1f, 0.9f, 1.0f, 1.0f);
            updatedVfx.EndColor = new ColorF(0.0f, 0.2f, 0.8f, 0.0f);
            updatedVfx.FlipbookMode = ParticleFlipbookMode.Loop;
            updatedVfx.FlipbookFps = 24.0f;

            // Warmup JIT
            Assert.True(VfxDataSystem.ApplyToEmitter(ref world, emHandle, in updatedVfx), "ApplyToEmitter warmup succeeded");

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++)
            {
                bool ok = VfxDataSystem.ApplyToEmitter(ref world, emHandle, in updatedVfx);
                Assert.True(ok, "ApplyToEmitter hot update succeeded");
            }

            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Assert.Equal(0L, gcDelta, "VfxDataSystem.ApplyToEmitter allocates 0 GC bytes");

            em = ParticleSystem.TryGetEmitter(in world.Particles, emHandle);
            Assert.True(em != null, "Emitter still alive after ApplyToEmitter");
            Assert.Equal((byte)ParticleShape.Box, (byte)em->Shape, "ApplyToEmitter updated Shape");
            Assert.Equal((byte)ParticleBlendMode.Additive, (byte)em->BlendMode, "ApplyToEmitter updated BlendMode");
            Assert.Near(128.0f, em->EmitRate, 1e-4f, "ApplyToEmitter updated EmitRate");
            AssertVec3Near(new Vec3(0f, 2.5f, 0f), em->Gravity, 1e-4f, "ApplyToEmitter updated Gravity");
            AssertColorNear(updatedVfx.StartColor, em->StartColor, 1e-4f, "ApplyToEmitter updated StartColor");
            Assert.Equal((byte)ParticleFlipbookMode.Loop, (byte)em->FlipbookMode, "ApplyToEmitter updated FlipbookMode");
            Assert.Near(24.0f, em->FlipbookFps, 1e-4f, "ApplyToEmitter updated FlipbookFps");
            AssertVec3Near(spawnPos, em->Position, 1e-4f, "ApplyToEmitter did NOT clobber Position");
            Assert.Equal(followEntity, em->FollowEntity, "ApplyToEmitter did NOT clobber FollowEntity");
            Assert.Equal(ownerScene, em->OwnerScene, "ApplyToEmitter did NOT clobber OwnerScene");
            Assert.Equal(expectedVfx.InitialBurst, em->PendingBurst, "ApplyToEmitter did NOT clobber PendingBurst");

            // 5. Malformed & invalid JSON fail cleanly with non-empty errors
            Assert.True(!VfxDataSystem.TryLoadFromBytes(ReadOnlySpan<byte>.Empty, out _, out string errEmptyVfx) && !string.IsNullOrEmpty(errEmptyVfx), "Empty VFX JSON rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{bad json"u8, out _, out string errBadVfx) && !string.IsNullOrEmpty(errBadVfx), "Malformed VFX JSON rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{\"schemaVersion\":99}"u8, out _, out string errVerVfx) && !string.IsNullOrEmpty(errVerVfx), "Unsupported VFX schemaVersion rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{\"emitRate\":-10}"u8, out _, out string errNegVfx) && !string.IsNullOrEmpty(errNegVfx), "Negative VFX emitRate rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{\"shape\":\"Pyramid\"}"u8, out _, out string errShapeVfx) && !string.IsNullOrEmpty(errShapeVfx), "Invalid VFX shape rejected");
            Assert.True(!VfxDataSystem.TryLoadFromBytes("{}{}"u8, out _, out string errTrailVfx) && !string.IsNullOrEmpty(errTrailVfx), "Trailing tokens in VFX JSON rejected");

            Assert.True(!LookDataSystem.TryLoadFromBytes(ReadOnlySpan<byte>.Empty, out _, out string errEmptyLook) && !string.IsNullOrEmpty(errEmptyLook), "Empty Look JSON rejected");
            Assert.True(!LookDataSystem.TryLoadFromBytes("[1,2,3]"u8, out _, out string errArrLook) && !string.IsNullOrEmpty(errArrLook), "Non-object Look JSON rejected");
            Assert.True(!LookDataSystem.TryLoadFromBytes("{\"postFx\":{\"exposure\":-1.0}}"u8, out _, out string errExpLook) && !string.IsNullOrEmpty(errExpLook), "Negative Look exposure rejected");
            Assert.True(
                !LookDataSystem.TryLoadFromBytes("{\"lighting\":{\"pointLights\":[{},{},{},{},{}]}}"u8, out _, out string errLightsLook) && !string.IsNullOrEmpty(errLightsLook),
                "Look JSON with >4 pointLights rejected");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "VFX & Look test zero native leaks");
    }

    // =========================================================================
    // 2. Level Data Round-Trip, Visual Instantiation, Queries & Rollback
    // =========================================================================

    private static void TestLevelDataRoundTripInstantiationAndQueries()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("leveldata");
        var alloc = EngineAllocators.Create(6 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var levelArena = LinearArena.Create(2 * 1024 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 128);
        BundleId bundleId = BundleId.Create(2, 1);

        try
        {
            // Verify EulerDegToQuat <-> QuatToEulerDeg consistency across general & gimbal-lock angles
            Vec3[] testEulers = new Vec3[]
            {
                new Vec3(0f, 90f, 0f),
                new Vec3(25f, -40f, 15f),
                new Vec3(-35f, 120f, -20f),
                new Vec3(90f, 35f, 0f),
            };
            Vec3 probeDir = new Vec3(0.4f, 0.7f, -0.5f).Normalized();
            for (int i = 0; i < testEulers.Length; i++)
            {
                Quat q1 = LevelDataSystem.EulerDegToQuat(testEulers[i]);
                Vec3 backDeg = LevelDataSystem.QuatToEulerDeg(q1);
                Quat q2 = LevelDataSystem.EulerDegToQuat(backDeg);
                AssertVec3Near(q1.Rotate(probeDir), q2.Rotate(probeDir), 1e-3f, $"Euler/Quat round-trip direction[{i}]");
            }

            // Prepare real assets referenced by level objects
            var heroSpec = GlbBuilder.CreateHeroMechSpec(ColorF.Blue, ColorF.Cyan);
            byte[] heroGlb = GlbBuilder.BuildGlb(in heroSpec, includeDemoAnimation: false);
            GltfHandle heroGltf = GltfLoader.LoadFromMemory(
                heroGlb,
                null,
                ref bundleArena,
                ref alloc.Scratch,
                ref world.Assets,
                ref world.Animations,
                bundleId,
                StringId.Hash("hero_mech"));
            Assert.True(heroGltf.IsValid, "Registered hero_mech glTF");

            TextureHandle propTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("prop_tex"));
            Assert.True(propTex.IsValid, "Registered prop_tex texture");

            FontHandle levelFont = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("level_font"), 32f, 512, 6);
            Assert.True(levelFont.IsValid, "Registered level_font SDF font");

            // Save relative .vfx.json preset referenced by the ParticleEmitter level object
            VfxPresetData torchPreset = VfxPresetData.Default;
            torchPreset.Name = FixedString64.From("torch_flame");
            torchPreset.Shape = ParticleShape.Box;
            torchPreset.EmitRate = 77.5f;
            torchPreset.InitialBurst = 12;
            VfxDataSystem.SaveToFile(Path.Combine(tempDir, "vfx", "torch.vfx.json"), in torchPreset);

            // Build LevelAssetData in levelArena
            LevelObjectData* objs = levelArena.Alloc<LevelObjectData>(7, 64);
            LevelColliderData* cols = levelArena.Alloc<LevelColliderData>(4, 64);
            LevelMarkerData* markers = levelArena.Alloc<LevelMarkerData>(3, 64);
            LevelPropertyData* props = levelArena.Alloc<LevelPropertyData>(6, 64);

            objs[0] = LevelObjectData.Default;
            objs[0].Name = FixedString64.From("sector_root");
            objs[0].Id = objs[0].Name.ToStringId();
            objs[0].ParentIndex = -1;
            objs[0].Kind = LevelObjectKind.Empty;
            objs[0].Position = new Vec3(10f, 2f, -5f);
            objs[0].RotationEulerDeg = new Vec3(0f, 90f, 0f);
            objs[0].Scale = Vec3.One;

            objs[1] = LevelObjectData.Default;
            objs[1].Name = FixedString64.From("mech_statue");
            objs[1].Id = objs[1].Name.ToStringId();
            objs[1].ParentIndex = 0;
            objs[1].Kind = LevelObjectKind.GltfModel;
            objs[1].Position = new Vec3(0f, 1f, 2f);
            objs[1].RotationEulerDeg = new Vec3(10f, 20f, -5f);
            objs[1].Scale = new Vec3(1.25f, 1.25f, 1.25f);
            objs[1].AssetName = FixedString256.From("hero_mech");
            objs[1].Color = new ColorF(0.9f, 0.95f, 1.0f, 1.0f);
            objs[1].CastShadow = 1;

            objs[2] = LevelObjectData.Default;
            objs[2].Name = FixedString64.From("banner_sprite");
            objs[2].Id = objs[2].Name.ToStringId();
            objs[2].ParentIndex = 0;
            objs[2].Kind = LevelObjectKind.Sprite;
            objs[2].Position = new Vec3(3f, 0.5f, 0f);
            objs[2].AssetName = FixedString256.From("prop_tex");
            objs[2].Color = new ColorF(1f, 0.8f, 0.2f, 1f);
            objs[2].SpriteSize = new Vec2(2.5f, 3.0f);
            objs[2].SpritePivot = new Vec2(0.5f, 0.0f);
            objs[2].SpriteBillboard = SpriteBillboardMode.CylindricalY;
            objs[2].SpriteBlend = SpriteBlendMode.Additive;
            objs[2].SpriteDrawMode = SpriteDrawMode.Simple;

            objs[3] = LevelObjectData.Default;
            objs[3].Name = FixedString64.From("torch_vfx");
            objs[3].Id = objs[3].Name.ToStringId();
            objs[3].ParentIndex = 0;
            objs[3].Kind = LevelObjectKind.ParticleEmitter;
            objs[3].Position = new Vec3(-2f, 1f, 0f);
            objs[3].AssetName = FixedString256.From("vfx/torch.vfx.json");
            objs[3].LayerMask = 3u;

            objs[4] = LevelObjectData.Default;
            objs[4].Name = FixedString64.From("key_light");
            objs[4].Id = objs[4].Name.ToStringId();
            objs[4].ParentIndex = 0;
            objs[4].Kind = LevelObjectKind.PointLight;
            objs[4].Position = new Vec3(0f, 4f, 0f);
            objs[4].Color = new ColorF(1.0f, 0.75f, 0.3f, 1.0f);
            objs[4].LightRadius = 14.0f;
            objs[4].LightIntensity = 3.2f;

            objs[5] = LevelObjectData.Default;
            objs[5].Name = FixedString64.From("main_cam");
            objs[5].Id = objs[5].Name.ToStringId();
            objs[5].ParentIndex = -1;
            objs[5].Kind = LevelObjectKind.Camera;
            objs[5].Position = new Vec3(0f, 8f, 12f);
            objs[5].RotationEulerDeg = new Vec3(-25f, 0f, 0f);
            objs[5].CameraProjection = CameraProjection.Perspective;
            objs[5].CameraFovOrOrtho = 55f;
            objs[5].CameraNear = 0.25f;
            objs[5].CameraFar = 400f;
            objs[5].CameraDepthOrder = 1;

            objs[6] = LevelObjectData.Default;
            objs[6].Name = FixedString64.From("sector_label");
            objs[6].Id = objs[6].Name.ToStringId();
            objs[6].ParentIndex = 0;
            objs[6].Kind = LevelObjectKind.Text;
            objs[6].Position = new Vec3(0f, 3f, 0f);
            objs[6].AssetName = FixedString256.From("level_font");
            objs[6].TextContent = FixedString256.From("Arena Sector A");
            objs[6].TextScale = 0.04f;
            objs[6].TextAlignH = TextAlignmentH.Center;
            objs[6].TextAlignV = TextAlignmentV.Top;

            cols[0] = new LevelColliderData
            {
                Name = FixedString64.From("floor_box"),
                Id = StringId.Hash("floor_box"),
                Kind = LevelColliderKind.Box3D,
                Center = new Vec3(0f, -0.5f, 0f),
                HalfExtents = new Vec3(20f, 0.5f, 20f),
                Radius = 0f,
                LayerMask = 1u,
                IsTrigger = 0,
            };
            cols[1] = new LevelColliderData
            {
                Name = FixedString64.From("goal_sphere"),
                Id = StringId.Hash("goal_sphere"),
                Kind = LevelColliderKind.Sphere3D,
                Center = new Vec3(12f, 2f, -4f),
                HalfExtents = Vec3.Zero,
                Radius = 2.5f,
                LayerMask = 2u,
                IsTrigger = 1,
            };
            cols[2] = new LevelColliderData
            {
                Name = FixedString64.From("wall_2d"),
                Id = StringId.Hash("wall_2d"),
                Kind = LevelColliderKind.Box2D,
                Center = new Vec3(-6f, 1f, 0f),
                HalfExtents = new Vec3(4f, 1f, 0f),
                Radius = 0f,
                LayerMask = 4u,
                IsTrigger = 0,
            };
            cols[3] = new LevelColliderData
            {
                Name = FixedString64.From("pickup_circle"),
                Id = StringId.Hash("pickup_circle"),
                Kind = LevelColliderKind.Circle2D,
                Center = new Vec3(2f, 1.5f, 0f),
                HalfExtents = Vec3.Zero,
                Radius = 1.75f,
                LayerMask = 8u,
                IsTrigger = 1,
            };

            props[0] = new LevelPropertyData
            {
                Key = StringId.Hash("moveSpeed"),
                KeyText = FixedString64.From("moveSpeed"),
                Kind = LevelPropertyKind.Float,
                FloatValue = 6.75f,
            };
            props[1] = new LevelPropertyData
            {
                Key = StringId.Hash("startingHp"),
                KeyText = FixedString64.From("startingHp"),
                Kind = LevelPropertyKind.Int,
                IntValue = 150,
                FloatValue = 150f,
            };
            props[2] = new LevelPropertyData
            {
                Key = StringId.Hash("canDoubleJump"),
                KeyText = FixedString64.From("canDoubleJump"),
                Kind = LevelPropertyKind.Bool,
                IntValue = 1,
                FloatValue = 1f,
            };
            props[3] = new LevelPropertyData
            {
                Key = StringId.Hash("loadout"),
                KeyText = FixedString64.From("loadout"),
                Kind = LevelPropertyKind.String,
                StringValue = FixedString256.From("plasma_rifle"),
            };
            props[4] = new LevelPropertyData
            {
                Key = StringId.Hash("waveCount"),
                KeyText = FixedString64.From("waveCount"),
                Kind = LevelPropertyKind.Int,
                IntValue = 3,
                FloatValue = 3f,
            };
            props[5] = new LevelPropertyData
            {
                Key = StringId.Hash("enemyType"),
                KeyText = FixedString64.From("enemyType"),
                Kind = LevelPropertyKind.String,
                StringValue = FixedString256.From("drone"),
            };

            markers[0] = new LevelMarkerData
            {
                Id = StringId.Hash("player_spawn_1"),
                Name = FixedString64.From("player_spawn_1"),
                Kind = StringId.Hash("PlayerSpawn"),
                KindText = FixedString64.From("PlayerSpawn"),
                Position = new Vec3(1f, 0.5f, 2f),
                RotationEulerDeg = new Vec3(0f, 180f, 0f),
                Scale = Vec3.One,
                PropertyStart = 0,
                PropertyCount = 4,
            };
            markers[1] = new LevelMarkerData
            {
                Id = StringId.Hash("spawner_a"),
                Name = FixedString64.From("spawner_a"),
                Kind = StringId.Hash("EnemySpawner"),
                KindText = FixedString64.From("EnemySpawner"),
                Position = new Vec3(-8f, 0f, -6f),
                RotationEulerDeg = Vec3.Zero,
                Scale = Vec3.One,
                PropertyStart = 4,
                PropertyCount = 1,
            };
            markers[2] = new LevelMarkerData
            {
                Id = StringId.Hash("spawner_b"),
                Name = FixedString64.From("spawner_b"),
                Kind = StringId.Hash("EnemySpawner"),
                KindText = FixedString64.From("EnemySpawner"),
                Position = new Vec3(8f, 0f, -6f),
                RotationEulerDeg = new Vec3(0f, -45f, 0f),
                Scale = new Vec3(2f, 2f, 2f),
                PropertyStart = 5,
                PropertyCount = 1,
            };

            LevelAssetData sourceLevel = new LevelAssetData
            {
                SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
                Name = FixedString64.From("arena_01"),
                LookPresetPath = FixedString256.From("looks/arena.look.json"),
                TilemapPath = FixedString256.From("maps/arena.ldtk"),
                Objects = objs,
                ObjectCount = 7,
                Colliders = cols,
                ColliderCount = 4,
                Markers = markers,
                MarkerCount = 3,
                Properties = props,
                PropertyCount = 6,
            };

            // Round-trip via SerializeToUtf8 -> TryLoadFromBytes
            byte[] levelBytes = LevelDataSystem.SerializeToUtf8(in sourceLevel, indented: true);
            string serializedLevelJson = Encoding.UTF8.GetString(levelBytes);
            Assert.True(!serializedLevelJson.Contains("\"sortingLayer\"", StringComparison.Ordinal), "Serialized level JSON omits sortingLayer");
            Assert.True(!serializedLevelJson.Contains("\"orderInLayer\"", StringComparison.Ordinal), "Serialized level JSON omits orderInLayer");
            Assert.True(LevelDataSystem.TryLoadFromBytes(levelBytes, ref levelArena, out LevelAssetData loadedBytes, out string bytesErr), $"Level TryLoadFromBytes ok ({bytesErr})");
            AssertLevelsEqual(in sourceLevel, in loadedBytes, "Level bytes round-trip");

            // Round-trip via SaveToFile -> TryLoadFromFile
            string levelPath = Path.Combine(tempDir, "arena_01.blevel.json");
            LevelDataSystem.SaveToFile(levelPath, in sourceLevel, indented: true);
            Assert.True(LevelDataSystem.TryLoadFromFile(levelPath, ref levelArena, out LevelAssetData loadedLevel, out string fileErr), $"Level TryLoadFromFile ok ({fileErr})");
            AssertLevelsEqual(in sourceLevel, in loadedLevel, "Level file round-trip");

            // Instantiate visuals into EngineWorld
            SceneId levelScene = SceneId.Create(5, 1);
            SceneLighting lighting = SceneLighting.Default;
            EntityId* spawnedEntities = stackalloc EntityId[7];

            LevelInstanceSummary summary = LevelDataSystem.InstantiateVisuals(
                ref world,
                in loadedLevel,
                levelScene,
                ref lighting,
                ref alloc.Scratch,
                spawnedEntities,
                7,
                baseDir: tempDir);

            Assert.True(summary.SpawnedEntities >= 7, $"Expected >= 7 entities (got {summary.SpawnedEntities})");
            Assert.True(summary.SpawnedMeshes > 0, "GltfModel object spawned meshes");
            Assert.Equal(1, summary.SpawnedSprites, "1 sprite spawned");
            Assert.Equal(1, summary.SpawnedEmitters, "1 particle emitter spawned");
            Assert.Equal(1, summary.SpawnedTexts, "1 world text spawned");
            Assert.Equal(1, summary.SpawnedCameras, "1 camera spawned");
            Assert.Equal(1, summary.AppliedPointLights, "1 point light applied to SceneLighting");

            // Verify relative .vfx.json preset was loaded into the live emitter
            bool foundTorchEmitter = false;
            for (int i = 0; i < world.Particles.EmitterCapacity; i++)
            {
                if (world.Particles.EmitterAlive[i] != 0)
                {
                    ref readonly ParticleEmitterData emData = ref world.Particles.Emitters[i];
                    if (emData.OwnerScene == levelScene)
                    {
                        foundTorchEmitter = true;
                        Assert.Equal((byte)ParticleShape.Box, (byte)emData.Shape, "Relative .vfx.json Shape applied");
                        Assert.Near(77.5f, emData.EmitRate, 1e-4f, "Relative .vfx.json EmitRate applied");
                        Assert.Equal(12, emData.PendingBurst, "Relative .vfx.json InitialBurst queued");
                        Assert.Equal(3u, emData.LayerMask, "Level object LayerMask override applied");
                    }
                }
            }

            Assert.True(foundTorchEmitter, "Found instantiated relative .vfx.json particle emitter");

            // Verify parent-child transform propagation
            TransformSystem.PropagateHierarchy(ref world.Transforms);
            Vec3 rootWorldPos = TransformSystem.GetWorldPosition(in world.Transforms, spawnedEntities[0]);
            Vec3 spriteWorldPos = TransformSystem.GetWorldPosition(in world.Transforms, spawnedEntities[2]);
            Vec3 expectedSpriteWorldPos = new Vec3(10f, 2f, -5f) + LevelDataSystem.EulerDegToQuat(new Vec3(0f, 90f, 0f)).Rotate(new Vec3(3f, 0.5f, 0f));
            AssertVec3Near(new Vec3(10f, 2f, -5f), rootWorldPos, 1e-3f, "Root world position");
            AssertVec3Near(expectedSpriteWorldPos, spriteWorldPos, 1e-3f, "Child sprite world position reflects parent rotation & offset");

            // Verify PointLight populated on SceneLighting at child's world position (10, 6, -5)
            AssertVec4Near(new Vec4(10f, 6f, -5f, 14f), lighting.PointLightPos0, 1e-3f, "PointLight0 world pos + radius");
            AssertVec4Near(new Vec4(1.0f, 0.75f, 0.3f, 3.2f), lighting.PointLightColor0, 1e-3f, "PointLight0 color + intensity");

            // Verify clean removal via EngineWorldSystem.DestroySceneObjects
            EngineWorldSystem.DestroySceneObjects(ref world, levelScene, ref alloc.Scratch);
            Assert.Equal(0, world.Entities.AliveCount, "DestroySceneObjects destroyed all level entities");
            Assert.Equal(0, world.RenderComponents.MeshRendererCount, "DestroySceneObjects removed all meshes");
            Assert.Equal(0, world.RenderComponents.SpriteCount, "DestroySceneObjects removed all sprites");
            Assert.Equal(0, world.RenderComponents.TextCount, "DestroySceneObjects removed all texts");
            Assert.Equal(0, world.Particles.ActiveEmitters, "DestroySceneObjects removed all emitters");
            Assert.Equal(0, world.Cameras.ActiveCount, "DestroySceneObjects removed all cameras");

            // Verify 0-GC marker & property queries
            StringId playerSpawnId = StringId.Hash("player_spawn_1");
            StringId spawnerKindId = StringId.Hash("EnemySpawner");
            StringId keyMoveSpeed = StringId.Hash("moveSpeed");
            StringId keyStartingHp = StringId.Hash("startingHp");
            StringId keyCanDoubleJump = StringId.Hash("canDoubleJump");
            StringId keyLoadout = StringId.Hash("loadout");
            Span<LevelMarkerData> spawnerBuf = stackalloc LevelMarkerData[4];

            Assert.True(LevelDataSystem.TryFindMarker(in loadedLevel, playerSpawnId, out LevelMarkerData spawnMk), "TryFindMarker found player_spawn_1");
            Assert.Equal(2, LevelDataSystem.CountMarkersByKind(in loadedLevel, spawnerKindId), "CountMarkersByKind found 2 EnemySpawner markers");
            int copied = LevelDataSystem.CopyMarkersByKind(in loadedLevel, spawnerKindId, spawnerBuf);
            Assert.Equal(2, copied, "CopyMarkersByKind copied 2 markers");
            Assert.Equal(StringId.Hash("spawner_a"), spawnerBuf[0].Id, "First EnemySpawner is spawner_a");
            Assert.Equal(StringId.Hash("spawner_b"), spawnerBuf[1].Id, "Second EnemySpawner is spawner_b");

            Assert.True(LevelDataSystem.TryGetProperty(in loadedLevel, in spawnMk, keyMoveSpeed, out LevelPropertyData pFloat), "Found Float property");
            Assert.Equal((byte)LevelPropertyKind.Float, (byte)pFloat.Kind, "Float kind exact");
            Assert.Near(6.75f, pFloat.FloatValue, 1e-4f, "Float value exact");

            Assert.True(LevelDataSystem.TryGetProperty(in loadedLevel, in spawnMk, keyStartingHp, out LevelPropertyData pInt), "Found Int property");
            Assert.Equal((byte)LevelPropertyKind.Int, (byte)pInt.Kind, "Int kind exact");
            Assert.Equal(150, pInt.IntValue, "Int value exact");

            Assert.True(LevelDataSystem.TryGetProperty(in loadedLevel, in spawnMk, keyCanDoubleJump, out LevelPropertyData pBool), "Found Bool property");
            Assert.Equal((byte)LevelPropertyKind.Bool, (byte)pBool.Kind, "Bool kind exact");
            Assert.Equal(1, pBool.IntValue, "Bool value exact");

            Assert.True(LevelDataSystem.TryGetProperty(in loadedLevel, in spawnMk, keyLoadout, out LevelPropertyData pStr), "Found String property");
            Assert.Equal((byte)LevelPropertyKind.String, (byte)pStr.Kind, "String kind exact");
            Assert.Equal("plasma_rifle", pStr.StringValue.ToString(), "String value exact");

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 32; iter++)
            {
                bool found = LevelDataSystem.TryFindMarker(in loadedLevel, playerSpawnId, out LevelMarkerData mkLoop);
                int cnt = LevelDataSystem.CountMarkersByKind(in loadedLevel, spawnerKindId);
                int cpy = LevelDataSystem.CopyMarkersByKind(in loadedLevel, spawnerKindId, spawnerBuf);
                bool hasProp = LevelDataSystem.TryGetProperty(in loadedLevel, in mkLoop, keyMoveSpeed, out _);
                Assert.True(found && cnt == 2 && cpy == 2 && hasProp, "0-GC marker/property query iteration valid");
            }

            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Assert.Equal(0L, gcDelta, "LevelDataSystem marker & property queries allocate 0 GC bytes");

            // Verify malformed JSON & parent cycle fail cleanly AND roll back dstArena.Offset
            nuint offsetBeforeMalformed = levelArena.Offset;
            Assert.True(
                !LevelDataSystem.TryLoadFromBytes("{\"objects\":[{\"name\":\"broken\""u8, ref levelArena, out _, out string badJsonErr) && !string.IsNullOrEmpty(badJsonErr),
                "Malformed level JSON rejected");
            Assert.Equal(offsetBeforeMalformed, levelArena.Offset, "Malformed level JSON rolled back dstArena.Offset");

            ReadOnlySpan<byte> cycleJson =
                "{\"schemaVersion\":1,\"name\":\"cyclic\",\"objects\":[{\"name\":\"a\",\"parentIndex\":1,\"kind\":\"Empty\"},{\"name\":\"b\",\"parentIndex\":0,\"kind\":\"Empty\"}]}"u8;
            nuint offsetBeforeCycle = levelArena.Offset;
            Assert.True(
                !LevelDataSystem.TryLoadFromBytes(cycleJson, ref levelArena, out _, out string cycleErr) && !string.IsNullOrEmpty(cycleErr),
                "Cyclic level parentIndex rejected");
            Assert.Equal(offsetBeforeCycle, levelArena.Offset, "Cyclic level JSON rolled back dstArena.Offset");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            levelArena.Dispose();
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "LevelData test zero native leaks");
    }

    private static void AssertLevelsEqual(in LevelAssetData expected, in LevelAssetData actual, string context)
    {
        Assert.Equal(expected.SchemaVersion, actual.SchemaVersion, $"{context}: SchemaVersion");
        Assert.Equal(expected.Name.ToString(), actual.Name.ToString(), $"{context}: Name");
        Assert.Equal(expected.LookPresetPath.ToString(), actual.LookPresetPath.ToString(), $"{context}: LookPresetPath");
        Assert.Equal(expected.TilemapPath.ToString(), actual.TilemapPath.ToString(), $"{context}: TilemapPath");
        Assert.Equal(expected.ObjectCount, actual.ObjectCount, $"{context}: ObjectCount");
        Assert.Equal(expected.ColliderCount, actual.ColliderCount, $"{context}: ColliderCount");
        Assert.Equal(expected.MarkerCount, actual.MarkerCount, $"{context}: MarkerCount");
        Assert.Equal(expected.PropertyCount, actual.PropertyCount, $"{context}: PropertyCount");

        for (int i = 0; i < expected.ObjectCount; i++)
        {
            ref readonly LevelObjectData eo = ref expected.Objects[i];
            ref readonly LevelObjectData ao = ref actual.Objects[i];
            Assert.Equal(eo.Id, ao.Id, $"{context}: Obj[{i}].Id");
            Assert.Equal(eo.Name.ToString(), ao.Name.ToString(), $"{context}: Obj[{i}].Name");
            Assert.Equal(eo.ParentIndex, ao.ParentIndex, $"{context}: Obj[{i}].ParentIndex");
            Assert.Equal((byte)eo.Kind, (byte)ao.Kind, $"{context}: Obj[{i}].Kind");
            AssertVec3Near(eo.Position, ao.Position, 1e-4f, $"{context}: Obj[{i}].Position");
            AssertVec3Near(eo.RotationEulerDeg, ao.RotationEulerDeg, 1e-4f, $"{context}: Obj[{i}].RotationEulerDeg");
            AssertVec3Near(eo.Scale, ao.Scale, 1e-4f, $"{context}: Obj[{i}].Scale");
            Assert.Equal(eo.AssetName.ToString(), ao.AssetName.ToString(), $"{context}: Obj[{i}].AssetName");
            Assert.Equal(eo.SecondaryAssetName.ToString(), ao.SecondaryAssetName.ToString(), $"{context}: Obj[{i}].SecondaryAssetName");
            Assert.Equal(eo.TextContent.ToString(), ao.TextContent.ToString(), $"{context}: Obj[{i}].TextContent");
            AssertColorNear(eo.Color, ao.Color, 1e-4f, $"{context}: Obj[{i}].Color");
            Assert.Equal(eo.LayerMask, ao.LayerMask, $"{context}: Obj[{i}].LayerMask");
            Assert.Equal(eo.Visible, ao.Visible, $"{context}: Obj[{i}].Visible");
            Assert.Equal(eo.CastShadow, ao.CastShadow, $"{context}: Obj[{i}].CastShadow");
            AssertVec2Near(eo.SpriteSize, ao.SpriteSize, 1e-4f, $"{context}: Obj[{i}].SpriteSize");
            AssertVec2Near(eo.SpritePivot, ao.SpritePivot, 1e-4f, $"{context}: Obj[{i}].SpritePivot");
            Assert.Equal((byte)eo.SpriteBillboard, (byte)ao.SpriteBillboard, $"{context}: Obj[{i}].SpriteBillboard");
            Assert.Equal((byte)eo.SpriteBlend, (byte)ao.SpriteBlend, $"{context}: Obj[{i}].SpriteBlend");
            Assert.Equal((byte)eo.SpriteDrawMode, (byte)ao.SpriteDrawMode, $"{context}: Obj[{i}].SpriteDrawMode");
            Assert.Near(eo.LightRadius, ao.LightRadius, 1e-4f, $"{context}: Obj[{i}].LightRadius");
            Assert.Near(eo.LightIntensity, ao.LightIntensity, 1e-4f, $"{context}: Obj[{i}].LightIntensity");
            Assert.Equal((byte)eo.CameraProjection, (byte)ao.CameraProjection, $"{context}: Obj[{i}].CameraProjection");
            Assert.Near(eo.CameraFovOrOrtho, ao.CameraFovOrOrtho, 1e-4f, $"{context}: Obj[{i}].CameraFovOrOrtho");
            Assert.Near(eo.CameraNear, ao.CameraNear, 1e-4f, $"{context}: Obj[{i}].CameraNear");
            Assert.Near(eo.CameraFar, ao.CameraFar, 1e-4f, $"{context}: Obj[{i}].CameraFar");
            Assert.Equal(eo.CameraDepthOrder, ao.CameraDepthOrder, $"{context}: Obj[{i}].CameraDepthOrder");
            Assert.Near(eo.TextScale, ao.TextScale, 1e-4f, $"{context}: Obj[{i}].TextScale");
            Assert.Equal((byte)eo.TextAlignH, (byte)ao.TextAlignH, $"{context}: Obj[{i}].TextAlignH");
            Assert.Equal((byte)eo.TextAlignV, (byte)ao.TextAlignV, $"{context}: Obj[{i}].TextAlignV");
            Assert.Near(eo.TilemapPixelsPerUnit, ao.TilemapPixelsPerUnit, 1e-4f, $"{context}: Obj[{i}].TilemapPixelsPerUnit");
            Assert.Equal(eo.TilemapLevelIndex, ao.TilemapLevelIndex, $"{context}: Obj[{i}].TilemapLevelIndex");
        }

        for (int i = 0; i < expected.ColliderCount; i++)
        {
            ref readonly LevelColliderData ec = ref expected.Colliders[i];
            ref readonly LevelColliderData ac = ref actual.Colliders[i];
            Assert.Equal(ec.Id, ac.Id, $"{context}: Col[{i}].Id");
            Assert.Equal(ec.Name.ToString(), ac.Name.ToString(), $"{context}: Col[{i}].Name");
            Assert.Equal((byte)ec.Kind, (byte)ac.Kind, $"{context}: Col[{i}].Kind");
            AssertVec3Near(ec.Center, ac.Center, 1e-4f, $"{context}: Col[{i}].Center");
            AssertVec3Near(ec.HalfExtents, ac.HalfExtents, 1e-4f, $"{context}: Col[{i}].HalfExtents");
            Assert.Near(ec.Radius, ac.Radius, 1e-4f, $"{context}: Col[{i}].Radius");
            Assert.Equal(ec.LayerMask, ac.LayerMask, $"{context}: Col[{i}].LayerMask");
            Assert.Equal(ec.IsTrigger, ac.IsTrigger, $"{context}: Col[{i}].IsTrigger");
        }

        for (int i = 0; i < expected.MarkerCount; i++)
        {
            ref readonly LevelMarkerData em = ref expected.Markers[i];
            ref readonly LevelMarkerData am = ref actual.Markers[i];
            Assert.Equal(em.Id, am.Id, $"{context}: Marker[{i}].Id");
            Assert.Equal(em.Name.ToString(), am.Name.ToString(), $"{context}: Marker[{i}].Name");
            Assert.Equal(em.Kind, am.Kind, $"{context}: Marker[{i}].Kind");
            Assert.Equal(em.KindText.ToString(), am.KindText.ToString(), $"{context}: Marker[{i}].KindText");
            AssertVec3Near(em.Position, am.Position, 1e-4f, $"{context}: Marker[{i}].Position");
            AssertVec3Near(em.RotationEulerDeg, am.RotationEulerDeg, 1e-4f, $"{context}: Marker[{i}].RotationEulerDeg");
            AssertVec3Near(em.Scale, am.Scale, 1e-4f, $"{context}: Marker[{i}].Scale");
            Assert.Equal(em.PropertyCount, am.PropertyCount, $"{context}: Marker[{i}].PropertyCount");
        }
    }

    // =========================================================================
    // 3. Declarative UI Layout Round-Trip, Interaction & Zero-GC Render
    // =========================================================================

    private static void TestUiLayoutRoundTripInteractionAndZeroGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("uilayout");
        var alloc = EngineAllocators.Create(6 * 1024 * 1024, 512 * 1024, 512 * 1024, 256 * 1024);
        var layoutArena = LinearArena.Create(1 * 1024 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 64);
        BundleId bundleId = BundleId.Create(3, 1);

        try
        {
            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("ui_white"));
            FontHandle uiFont = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("ui_font"), 32f, 512, 6);
            UiContext ui = UiContext.Create(ref alloc.Persistent, whiteTex, uiFont);
            SceneId uiScene = SceneId.Create(7, 1);

            // 1. Build flat nodes[] layout covering Container, Label, Button, Toggle, Slider, ProgressBar, TextInput, ScrollArea (+ child label)
            const int NodeCount = 9;
            UiLayoutNodeData* nodes = layoutArena.Alloc<UiLayoutNodeData>(NodeCount, 64);

            UiStyle rootStyle = UiStyle.DefaultPanel();
            rootStyle.Direction = UiLayoutDirection.Column;
            rootStyle.Width = UiSize.Fixed(420f);
            rootStyle.Height = UiSize.Fixed(560f);
            rootStyle.Padding = UiEdges.All(12f);
            rootStyle.Gap = 8f;
            rootStyle.Anchor = UiAnchor.BottomLeft;

            UiStyle labelStyle = UiStyle.DefaultLabel(FontHandle.Invalid);
            labelStyle.Width = UiSize.Fixed(360f);
            labelStyle.Height = UiSize.Fixed(28f);

            UiStyle btnStyle = UiStyle.DefaultButton(FontHandle.Invalid);
            btnStyle.Width = UiSize.Fixed(240f);
            btnStyle.Height = UiSize.Fixed(40f);

            UiStyle toggleStyle = UiStyle.DefaultButton(FontHandle.Invalid);
            toggleStyle.Width = UiSize.Fixed(240f);
            toggleStyle.Height = UiSize.Fixed(40f);

            UiStyle sliderStyle = UiStyle.DefaultContainer();
            sliderStyle.Width = UiSize.Fixed(300f);
            sliderStyle.Height = UiSize.Fixed(28f);
            sliderStyle.BackgroundColor = new ColorF(0.18f, 0.2f, 0.28f, 1f);
            sliderStyle.AccentColor = new ColorF(0.25f, 0.75f, 1f, 1f);

            UiStyle progressStyle = UiStyle.DefaultContainer();
            progressStyle.Width = UiSize.Fixed(300f);
            progressStyle.Height = UiSize.Fixed(24f);
            progressStyle.BackgroundColor = new ColorF(0.15f, 0.15f, 0.2f, 1f);
            progressStyle.AccentColor = new ColorF(0.2f, 0.9f, 0.4f, 1f);

            UiStyle inputStyle = UiStyle.DefaultButton(FontHandle.Invalid);
            inputStyle.Width = UiSize.Fixed(260f);
            inputStyle.Height = UiSize.Fixed(36f);

            UiStyle scrollStyle = UiStyle.DefaultPanel();
            scrollStyle.Direction = UiLayoutDirection.Column;
            scrollStyle.Width = UiSize.Fixed(360f);
            scrollStyle.Height = UiSize.Fixed(100f);
            scrollStyle.Padding = UiEdges.All(6f);
            scrollStyle.Gap = 4f;

            nodes[0] = new UiLayoutNodeData
            {
                Id = StringId.Hash("root_panel"),
                IdText = FixedString64.From("root_panel"),
                Name = FixedString64.From("RootPanel"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                Style = rootStyle,
                Visible = 1,
            };
            nodes[1] = new UiLayoutNodeData
            {
                Id = StringId.Hash("lbl_title"),
                IdText = FixedString64.From("lbl_title"),
                Name = FixedString64.From("TitleLabel"),
                ParentIndex = 0,
                Kind = UiNodeKind.Label,
                Style = labelStyle,
                Text = FixedString256.From("Settings Menu"),
                FontName = FixedString256.From("ui_font"),
                Visible = 1,
            };
            nodes[2] = new UiLayoutNodeData
            {
                Id = StringId.Hash("btn_apply"),
                IdText = FixedString64.From("btn_apply"),
                Name = FixedString64.From("ApplyButton"),
                ParentIndex = 0,
                Kind = UiNodeKind.Button,
                Style = btnStyle,
                Text = FixedString256.From("Apply"),
                FontName = FixedString256.From("ui_font"),
                Visible = 1,
            };
            nodes[3] = new UiLayoutNodeData
            {
                Id = StringId.Hash("chk_vsync"),
                IdText = FixedString64.From("chk_vsync"),
                Name = FixedString64.From("VSyncToggle"),
                ParentIndex = 0,
                Kind = UiNodeKind.Toggle,
                Style = toggleStyle,
                Text = FixedString256.From("VSync"),
                FontName = FixedString256.From("ui_font"),
                DefaultBool = 0,
                Visible = 1,
            };
            nodes[4] = new UiLayoutNodeData
            {
                Id = StringId.Hash("sld_volume"),
                IdText = FixedString64.From("sld_volume"),
                Name = FixedString64.From("VolumeSlider"),
                ParentIndex = 0,
                Kind = UiNodeKind.Slider,
                Style = sliderStyle,
                MinValue = 0f,
                MaxValue = 100f,
                DefaultFloat = 20f,
                Visible = 1,
            };
            nodes[5] = new UiLayoutNodeData
            {
                Id = StringId.Hash("bar_load"),
                IdText = FixedString64.From("bar_load"),
                Name = FixedString64.From("LoadBar"),
                ParentIndex = 0,
                Kind = UiNodeKind.ProgressBar,
                Style = progressStyle,
                MinValue = 0f,
                MaxValue = 1f,
                DefaultFloat = 0.25f,
                Visible = 1,
            };
            nodes[6] = new UiLayoutNodeData
            {
                Id = StringId.Hash("txt_player"),
                IdText = FixedString64.From("txt_player"),
                Name = FixedString64.From("PlayerInput"),
                ParentIndex = 0,
                Kind = UiNodeKind.TextInput,
                Style = inputStyle,
                Text = FixedString256.From("Pilot"),
                FontName = FixedString256.From("ui_font"),
                Visible = 1,
            };
            nodes[7] = new UiLayoutNodeData
            {
                Id = StringId.Hash("scr_notes"),
                IdText = FixedString64.From("scr_notes"),
                Name = FixedString64.From("NotesScroll"),
                ParentIndex = 0,
                Kind = UiNodeKind.ScrollArea,
                Style = scrollStyle,
                Visible = 1,
            };
            nodes[8] = new UiLayoutNodeData
            {
                Id = StringId.Hash("lbl_note_0"),
                IdText = FixedString64.From("lbl_note_0"),
                Name = FixedString64.From("NoteItem0"),
                ParentIndex = 7,
                Kind = UiNodeKind.Label,
                Style = labelStyle,
                Text = FixedString256.From("Scrollable Entry"),
                FontName = FixedString256.From("ui_font"),
                Visible = 1,
            };

            UiLayoutAsset sourceLayout = new UiLayoutAsset
            {
                SchemaVersion = UiLayoutAsset.CurrentSchemaVersion,
                Name = FixedString64.From("settings_hud"),
                ReferenceWidth = 1280f,
                ReferenceHeight = 720f,
                Nodes = nodes,
                NodeCount = NodeCount,
            };

            // Flat nodes + parentIndex round-trip via SerializeToUtf8 -> TryLoadFromBytes AND SaveToFile -> TryLoadFromFile
            byte[] layoutBytes = UiLayoutSystem.SerializeToUtf8(in sourceLayout, indented: true);
            Assert.True(UiLayoutSystem.TryLoadFromBytes(layoutBytes, ref layoutArena, out UiLayoutAsset loadedMem, out string memErr), $"UI layout TryLoadFromBytes ok ({memErr})");
            Assert.Equal(NodeCount, loadedMem.NodeCount, "Flat UI layout NodeCount preserved");
            Assert.Equal("settings_hud", loadedMem.Name.ToString(), "Flat UI layout Name preserved");
            Assert.Equal((byte)UiNodeKind.ScrollArea, (byte)loadedMem.Nodes[7].Kind, "ScrollArea kind preserved");
            Assert.Equal(7, loadedMem.Nodes[8].ParentIndex, "ScrollArea child ParentIndex preserved");
            Assert.Near(100f, loadedMem.Nodes[4].MaxValue, 1e-4f, "Slider MaxValue preserved");

            string uiPath = Path.Combine(tempDir, "settings.ui.json");
            UiLayoutSystem.SaveToFile(uiPath, in sourceLayout, indented: true);
            Assert.True(UiLayoutSystem.TryLoadFromFile(uiPath, ref layoutArena, out UiLayoutAsset loadedLayout, out string fileErr), $"UI layout TryLoadFromFile ok ({fileErr})");
            Assert.Equal(NodeCount, loadedLayout.NodeCount, "Disk UI layout NodeCount preserved");

            // 2. Verify nested children JSON loads cleanly into flattened parentIndex hierarchy
            ReadOnlySpan<byte> nestedJson = """
            {
              "schemaVersion": 1,
              "name": "nested_hud",
              "referenceWidth": 1280,
              "referenceHeight": 720,
              "root": {
                "id": "nested_root",
                "kind": "Container",
                "style": {
                  "direction": "Column",
                  "width": "320px",
                  "height": "fit",
                  "padding": [10, 12],
                  "backgroundColor": "#223344FF"
                },
                "children": [
                  {
                    "id": "nested_lbl",
                    "kind": "Label",
                    "text": "Nested Title"
                  },
                  {
                    "id": "nested_scroll",
                    "kind": "ScrollArea",
                    "children": [
                      {
                        "id": "nested_btn",
                        "kind": "Button",
                        "text": "Nested Go"
                      }
                    ]
                  }
                ]
              }
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(nestedJson, ref layoutArena, out UiLayoutAsset nestedLayout, out string nestedErr), $"Nested UI layout loaded ({nestedErr})");
            Assert.Equal(4, nestedLayout.NodeCount, "Nested UI layout flattened to 4 nodes");
            Assert.Equal(-1, nestedLayout.Nodes[0].ParentIndex, "Nested root ParentIndex == -1");
            Assert.Equal(0, nestedLayout.Nodes[1].ParentIndex, "Nested label parent is root (0)");
            Assert.Equal(0, nestedLayout.Nodes[2].ParentIndex, "Nested scroll parent is root (0)");
            Assert.Equal(2, nestedLayout.Nodes[3].ParentIndex, "Nested button parent is scroll (2)");
            Assert.Equal((byte)UiNodeKind.Button, (byte)nestedLayout.Nodes[3].Kind, "Nested button kind preserved");

            // 3. Create runtime state and simulate interactive frames
            UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in loadedLayout);
            StringId idLabel = StringId.Hash("lbl_title");
            StringId idButton = StringId.Hash("btn_apply");
            StringId idToggle = StringId.Hash("chk_vsync");
            StringId idSlider = StringId.Hash("sld_volume");
            StringId idProgress = StringId.Hash("bar_load");
            StringId idTextInput = StringId.Hash("txt_player");

            Assert.True(!UiLayoutSystem.GetToggle(in state, idToggle), "Initial toggle is false");
            Assert.Near(20f, UiLayoutSystem.GetSlider(in state, idSlider), 1e-4f, "Initial slider is 20");
            Assert.Near(0.25f, UiLayoutSystem.GetProgress(in state, idProgress), 1e-4f, "Initial progress is 0.25");
            Assert.True(UiLayoutSystem.TryGetTextInput(in state, idTextInput, out FixedString256 initInput) && initInput.ToString() == "Pilot", "Initial TextInput buffer copied");

            InputState input = default;

            void StepUiFrame(in InputState inp)
            {
                UiSystem.BeginFrame(ref ui, in inp, 1280f, 720f, 1f / 60f);
                UiLayoutSystem.Render(ref ui, in loadedLayout, ref state, in inp, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in inp);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            }

            // Frame 1: establish resolved rects
            StepUiFrame(in input);
            Assert.True(UiSystem.TryGetNodeRect(in ui, idButton, out Vec4 btnRect), "Button rect resolved");
            Assert.True(UiSystem.TryGetNodeRect(in ui, idToggle, out Vec4 toggleRect), "Toggle rect resolved");
            Assert.True(UiSystem.TryGetNodeRect(in ui, idSlider, out Vec4 sliderRect), "Slider rect resolved");

            // Simulate Button click (press -> release)
            input.BeginFrame();
            input.MouseX = btnRect.X + btnRect.Z * 0.5f;
            input.MouseY = 720f - (btnRect.Y + btnRect.W * 0.5f);
            input.MouseButtonsDown = 1u;
            StepUiFrame(in input);
            Assert.True(!UiLayoutSystem.WasClicked(in state, idButton), "Button not clicked yet on mouse press");

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            StepUiFrame(in input);
            Assert.True(UiLayoutSystem.WasClicked(in state, idButton), "Button WasClicked == true on mouse release");

            // Next frame clears transient WasClicked
            input.BeginFrame();
            StepUiFrame(in input);
            Assert.True(!UiLayoutSystem.WasClicked(in state, idButton), "Button WasClicked resets on next frame");

            // Simulate Toggle flip (press -> release)
            input.BeginFrame();
            input.MouseX = toggleRect.X + toggleRect.Z * 0.5f;
            input.MouseY = 720f - (toggleRect.Y + toggleRect.W * 0.5f);
            input.MouseButtonsDown = 1u;
            StepUiFrame(in input);

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            StepUiFrame(in input);
            Assert.True(UiLayoutSystem.WasChanged(in state, idToggle), "Toggle WasChanged == true on flip");
            Assert.True(UiLayoutSystem.GetToggle(in state, idToggle), "Toggle flipped to true");

            // Simulate Slider drag to 80% of [0..100]
            input.BeginFrame();
            input.MouseX = sliderRect.X + sliderRect.Z * 0.8f;
            input.MouseY = 720f - (sliderRect.Y + sliderRect.W * 0.5f);
            input.MouseButtonsDown = 1u;
            StepUiFrame(in input);
            Assert.True(UiLayoutSystem.WasChanged(in state, idSlider), "Slider WasChanged == true on drag");
            Assert.Near(80f, UiLayoutSystem.GetSlider(in state, idSlider), 0.5f, "Slider moved to ~80");

            // Release mouse and test SetText / SetProgress
            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            Assert.True(UiLayoutSystem.SetText(ref state, idLabel, "Updated Settings"), "SetText returned true");
            Assert.True(UiLayoutSystem.SetProgress(ref state, idProgress, 0.85f), "SetProgress returned true");
            StepUiFrame(in input);
            Assert.Near(0.85f, UiLayoutSystem.GetProgress(in state, idProgress), 1e-4f, "GetProgress reflects SetProgress");

            // 4. Warm up JIT for 3 steady-state frames, then assert 0 GC bytes allocated
            for (int w = 0; w < 3; w++)
            {
                input.BeginFrame();
                StepUiFrame(in input);
                _ = UiLayoutSystem.WasClicked(in state, idButton);
                _ = UiLayoutSystem.WasChanged(in state, idToggle);
                _ = UiLayoutSystem.GetToggle(in state, idToggle);
                _ = UiLayoutSystem.GetSlider(in state, idSlider);
                _ = UiLayoutSystem.GetProgress(in state, idProgress);
            }

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            input.BeginFrame();
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in loadedLayout, ref state, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            bool clickedSteady = UiLayoutSystem.WasClicked(in state, idButton);
            bool toggleSteady = UiLayoutSystem.GetToggle(in state, idToggle);
            float sliderSteady = UiLayoutSystem.GetSlider(in state, idSlider);
            float progressSteady = UiLayoutSystem.GetProgress(in state, idProgress);
            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;

            Assert.Equal(0L, gcDelta, "Steady-state UiLayoutSystem.Render + queries allocate 0 GC bytes");
            Assert.True(!clickedSteady && toggleSteady && sliderSteady > 70f && progressSteady > 0.8f, "Steady-state UI query values intact");

            // 5. Invalid & cyclic UI layout JSON fail cleanly and roll back dstArena.Offset
            nuint markBeforeBad = layoutArena.Offset;
            Assert.True(
                !UiLayoutSystem.TryLoadFromBytes("{\"nodes\":[{\"kind\":\"UnknownWidget\"}]}"u8, ref layoutArena, out _, out string badUiErr) && !string.IsNullOrEmpty(badUiErr),
                "Invalid UI node kind rejected");
            Assert.Equal(markBeforeBad, layoutArena.Offset, "Invalid UI layout rolled back dstArena.Offset");

            ReadOnlySpan<byte> cyclicUiJson =
                "{\"schemaVersion\":1,\"name\":\"cycle\",\"nodes\":[{\"id\":\"n0\",\"parentIndex\":1,\"kind\":\"Container\"},{\"id\":\"n1\",\"parentIndex\":0,\"kind\":\"Container\"}]}"u8;
            nuint markBeforeCycle = layoutArena.Offset;
            Assert.True(
                !UiLayoutSystem.TryLoadFromBytes(cyclicUiJson, ref layoutArena, out _, out string cycleUiErr) && !string.IsNullOrEmpty(cycleUiErr),
                "Cyclic UI layout parentIndex rejected");
            Assert.Equal(markBeforeCycle, layoutArena.Offset, "Cyclic UI layout rolled back dstArena.Offset");

            UiSystem.ClearWorldPool(ref ui, ref world);
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            layoutArena.Dispose();
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UI Layout test zero native leaks");
    }

    private static void TestHierarchicalVisibilityLevelAndUi()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("hier_vis");
        var alloc = EngineAllocators.Create(6 * 1024 * 1024, 512 * 1024, 512 * 1024, 256 * 1024);
        var levelArena = LinearArena.Create(1 * 1024 * 1024);
        var layoutArena = LinearArena.Create(1 * 1024 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 64);
        BundleId bundleId = BundleId.Create(9, 1);

        try
        {
            var heroSpec = GlbBuilder.CreateHeroMechSpec(ColorF.Blue, ColorF.Cyan);
            byte[] heroGlb = GlbBuilder.BuildGlb(in heroSpec, includeDemoAnimation: false);
            GltfHandle heroGltf = GltfLoader.LoadFromMemory(
                heroGlb,
                null,
                ref bundleArena,
                ref alloc.Scratch,
                ref world.Assets,
                ref world.Animations,
                bundleId,
                StringId.Hash("vis_mech"));
            Assert.True(heroGltf.IsValid, "Registered vis_mech glTF");

            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("vis_white"));
            Assert.True(whiteTex.IsValid, "Registered vis_white texture");

            FontHandle font = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("vis_font"), 32f, 512, 6);
            Assert.True(font.IsValid, "Registered vis_font SDF font");

            VfxPresetData burstPreset = VfxPresetData.Default;
            burstPreset.Name = FixedString64.From("burst_vfx");
            burstPreset.EmitRate = 40f;
            burstPreset.InitialBurst = 8;
            VfxDataSystem.SaveToFile(Path.Combine(tempDir, "vfx", "burst.vfx.json"), in burstPreset);

            // =========================================================================
            // 1. LevelDataSystem hierarchical visibility (3 levels + all visual kinds + cycle safety)
            // =========================================================================
            const int ObjCount = 12;
            LevelObjectData* objs = levelArena.Alloc<LevelObjectData>(ObjCount, 64);

            // HiddenRoot[0] (Visible=0) -> HiddenSub[1] (Visible=1) -> children [2..7] (all local Visible=1)
            objs[0] = LevelObjectData.Default;
            objs[0].Name = FixedString64.From("HiddenRoot");
            objs[0].Id = objs[0].Name.ToStringId();
            objs[0].ParentIndex = -1;
            objs[0].Kind = LevelObjectKind.Empty;
            objs[0].Visible = 0;

            objs[1] = LevelObjectData.Default;
            objs[1].Name = FixedString64.From("HiddenSub");
            objs[1].Id = objs[1].Name.ToStringId();
            objs[1].ParentIndex = 0;
            objs[1].Kind = LevelObjectKind.Empty;
            objs[1].Visible = 1;

            objs[2] = LevelObjectData.Default;
            objs[2].Name = FixedString64.From("HiddenChildMesh");
            objs[2].Id = objs[2].Name.ToStringId();
            objs[2].ParentIndex = 1;
            objs[2].Kind = LevelObjectKind.GltfModel;
            objs[2].AssetName = FixedString256.From("vis_mech");
            objs[2].Visible = 1;

            objs[3] = LevelObjectData.Default;
            objs[3].Name = FixedString64.From("HiddenChildSprite");
            objs[3].Id = objs[3].Name.ToStringId();
            objs[3].ParentIndex = 1;
            objs[3].Kind = LevelObjectKind.Sprite;
            objs[3].AssetName = FixedString256.From("vis_white");
            objs[3].Visible = 1;

            objs[4] = LevelObjectData.Default;
            objs[4].Name = FixedString64.From("HiddenChildVfx");
            objs[4].Id = objs[4].Name.ToStringId();
            objs[4].ParentIndex = 1;
            objs[4].Kind = LevelObjectKind.ParticleEmitter;
            objs[4].AssetName = FixedString256.From("vfx/burst.vfx.json");
            objs[4].Visible = 1;

            objs[5] = LevelObjectData.Default;
            objs[5].Name = FixedString64.From("HiddenChildLight");
            objs[5].Id = objs[5].Name.ToStringId();
            objs[5].ParentIndex = 1;
            objs[5].Kind = LevelObjectKind.PointLight;
            objs[5].Position = new Vec3(1f, 2f, 3f);
            objs[5].LightRadius = 10f;
            objs[5].LightIntensity = 3.0f;
            objs[5].Visible = 1;

            objs[6] = LevelObjectData.Default;
            objs[6].Name = FixedString64.From("HiddenChildCam");
            objs[6].Id = objs[6].Name.ToStringId();
            objs[6].ParentIndex = 1;
            objs[6].Kind = LevelObjectKind.Camera;
            objs[6].Visible = 1;

            objs[7] = LevelObjectData.Default;
            objs[7].Name = FixedString64.From("HiddenChildText");
            objs[7].Id = objs[7].Name.ToStringId();
            objs[7].ParentIndex = 1;
            objs[7].Kind = LevelObjectKind.Text;
            objs[7].AssetName = FixedString256.From("vis_font");
            objs[7].TextContent = FixedString256.From("Hidden");
            objs[7].Visible = 1;

            // VisibleRoot[8] -> VisibleMesh[9], VisibleLight[10], LocalHiddenMesh[11] (Visible=0)
            objs[8] = LevelObjectData.Default;
            objs[8].Name = FixedString64.From("VisibleRoot");
            objs[8].Id = objs[8].Name.ToStringId();
            objs[8].ParentIndex = -1;
            objs[8].Kind = LevelObjectKind.Empty;
            objs[8].Visible = 1;

            objs[9] = LevelObjectData.Default;
            objs[9].Name = FixedString64.From("VisibleMesh");
            objs[9].Id = objs[9].Name.ToStringId();
            objs[9].ParentIndex = 8;
            objs[9].Kind = LevelObjectKind.GltfModel;
            objs[9].AssetName = FixedString256.From("vis_mech");
            objs[9].Position = new Vec3(5f, 0f, 0f);
            objs[9].Visible = 1;

            objs[10] = LevelObjectData.Default;
            objs[10].Name = FixedString64.From("VisibleLight");
            objs[10].Id = objs[10].Name.ToStringId();
            objs[10].ParentIndex = 8;
            objs[10].Kind = LevelObjectKind.PointLight;
            objs[10].Position = new Vec3(8f, 4f, -2f);
            objs[10].LightRadius = 12f;
            objs[10].LightIntensity = 2.0f;
            objs[10].Visible = 1;

            objs[11] = LevelObjectData.Default;
            objs[11].Name = FixedString64.From("LocalHiddenMesh");
            objs[11].Id = objs[11].Name.ToStringId();
            objs[11].ParentIndex = 8;
            objs[11].Kind = LevelObjectKind.GltfModel;
            objs[11].AssetName = FixedString256.From("vis_mech");
            objs[11].Visible = 0;

            LevelAssetData level = new LevelAssetData
            {
                SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
                Name = FixedString64.From("hier_vis_level"),
                Objects = objs,
                ObjectCount = ObjCount,
            };

            for (int i = 0; i <= 7; i++)
            {
                Assert.True(!LevelDataSystem.IsObjectEffectivelyVisible(in level, i), $"Hidden subtree obj[{i}] must be effectively hidden");
            }

            Assert.True(LevelDataSystem.IsObjectEffectivelyVisible(in level, 8), "VisibleRoot effectively visible");
            Assert.True(LevelDataSystem.IsObjectEffectivelyVisible(in level, 9), "VisibleMesh effectively visible");
            Assert.True(LevelDataSystem.IsObjectEffectivelyVisible(in level, 10), "VisibleLight effectively visible");
            Assert.True(!LevelDataSystem.IsObjectEffectivelyVisible(in level, 11), "LocalHiddenMesh effectively hidden");
            Assert.True(!LevelDataSystem.IsObjectEffectivelyVisible(in level, -1), "Out-of-range -1 returns false");
            Assert.True(!LevelDataSystem.IsObjectEffectivelyVisible(in level, ObjCount), "Out-of-range count returns false");

            SceneId levelScene = SceneId.Create(12, 1);
            SceneLighting lighting = SceneLighting.Default;
            EntityId* spawned = stackalloc EntityId[ObjCount];
            LevelInstanceSummary summary = LevelDataSystem.InstantiateVisuals(
                ref world,
                in level,
                levelScene,
                ref lighting,
                ref alloc.Scratch,
                spawned,
                ObjCount,
                baseDir: tempDir);

            Assert.Equal(1, summary.AppliedPointLights, "Only visible VisibleLight[10] applied (HiddenChildLight[5] excluded)");
            AssertVec4Near(new Vec4(8f, 4f, -2f, 12f), lighting.PointLightPos0, 1e-3f, "Applied PointLight0 is VisibleLight[10]");
            Assert.Near(0f, lighting.PointLightColor1.W, 1e-4f, "PointLight1 remains unused");

            int visibleMeshCount = 0;
            int hiddenMeshCount = 0;
            for (int m = 0; m < world.RenderComponents.MeshRendererCount; m++)
            {
                ref readonly MeshRendererData mr = ref world.RenderComponents.MeshRenderers[m];
                if (mr.OwnerScene != levelScene)
                {
                    continue;
                }

                if (mr.Visible != 0)
                {
                    visibleMeshCount++;
                }
                else
                {
                    hiddenMeshCount++;
                }
            }

            Assert.True(visibleMeshCount > 0 && hiddenMeshCount > 0, "VisibleMesh rendered visible while HiddenChildMesh & LocalHiddenMesh stayed hidden");
            Assert.Equal(1, world.RenderComponents.SpriteCount, "1 sprite spawned");
            Assert.Equal((byte)0, world.RenderComponents.Sprites[0].Visible, "HiddenChildSprite has Visible == 0");
            Assert.Equal(1, world.RenderComponents.TextCount, "1 world text spawned");
            Assert.Equal((byte)0, world.RenderComponents.Texts[0].Visible, "HiddenChildText has Visible == 0");

            bool checkedHiddenEmitter = false;
            for (int e = 0; e < world.Particles.EmitterCapacity; e++)
            {
                if (world.Particles.EmitterAlive[e] != 0 && world.Particles.Emitters[e].OwnerScene == levelScene)
                {
                    checkedHiddenEmitter = true;
                    Assert.Equal((byte)0, world.Particles.Emitters[e].Enabled, "HiddenChildVfx emitter Enabled == 0");
                    Assert.Equal(0, world.Particles.Emitters[e].PendingBurst, "HiddenChildVfx emitter suppresses InitialBurst (PendingBurst == 0)");
                }
            }

            Assert.True(checkedHiddenEmitter, "Checked HiddenChildVfx emitter state");

            bool checkedHiddenCam = false;
            for (int c = 0; c < world.Cameras.Capacity; c++)
            {
                if (world.Cameras.Alive[c] != 0 && world.Cameras.Slots[c].OwnerScene == levelScene)
                {
                    checkedHiddenCam = true;
                    Assert.Equal((byte)0, world.Cameras.Slots[c].Enabled, "HiddenChildCam Enabled == 0");
                }
            }

            Assert.True(checkedHiddenCam, "Checked HiddenChildCam state");

            EngineWorldSystem.DestroySceneObjects(ref world, levelScene, ref alloc.Scratch);

            // Cycle safety for LevelDataSystem.IsObjectEffectivelyVisible
            LevelObjectData* cycObjs = levelArena.Alloc<LevelObjectData>(2, 64);
            cycObjs[0] = LevelObjectData.Default;
            cycObjs[0].ParentIndex = 1;
            cycObjs[0].Visible = 1;
            cycObjs[1] = LevelObjectData.Default;
            cycObjs[1].ParentIndex = 0;
            cycObjs[1].Visible = 0;
            LevelAssetData cycLevel = new LevelAssetData { Objects = cycObjs, ObjectCount = 2 };
            Assert.True(!LevelDataSystem.IsObjectEffectivelyVisible(in cycLevel, 0), "Cyclic LevelAssetData terminates cleanly and detects hidden node");

            // =========================================================================
            // 2. UiLayoutSystem hierarchical visibility (3 levels + Render skip + cycle safety + 0 GC)
            // =========================================================================
            UiContext ui = UiContext.Create(ref alloc.Persistent, whiteTex, font);
            UiLayoutNodeData* uiNodes = layoutArena.Alloc<UiLayoutNodeData>(5, 64);
            UiStyle panelStyle = UiStyle.DefaultPanel();
            panelStyle.Width = UiSize.Fixed(300f);
            panelStyle.Height = UiSize.Fixed(200f);
            UiStyle lblStyle = UiStyle.DefaultLabel(FontHandle.Invalid);
            lblStyle.Width = UiSize.Fixed(200f);
            lblStyle.Height = UiSize.Fixed(30f);

            uiNodes[0] = new UiLayoutNodeData { Id = StringId.Hash("u_root"), IdText = FixedString64.From("u_root"), Name = FixedString64.From("Root"), ParentIndex = -1, Kind = UiNodeKind.Container, Style = panelStyle, Visible = 1 };
            uiNodes[1] = new UiLayoutNodeData { Id = StringId.Hash("u_hidden_mid"), IdText = FixedString64.From("u_hidden_mid"), Name = FixedString64.From("HiddenMid"), ParentIndex = 0, Kind = UiNodeKind.Container, Style = panelStyle, Visible = 0 };
            uiNodes[2] = new UiLayoutNodeData { Id = StringId.Hash("u_hidden_leaf"), IdText = FixedString64.From("u_hidden_leaf"), Name = FixedString64.From("HiddenLeaf"), ParentIndex = 1, Kind = UiNodeKind.Label, Text = FixedString256.From("Hidden"), Style = lblStyle, Visible = 1 };
            uiNodes[3] = new UiLayoutNodeData { Id = StringId.Hash("u_vis_leaf"), IdText = FixedString64.From("u_vis_leaf"), Name = FixedString64.From("VisLeaf"), ParentIndex = 0, Kind = UiNodeKind.Label, Text = FixedString256.From("Visible"), Style = lblStyle, Visible = 1 };
            uiNodes[4] = new UiLayoutNodeData { Id = StringId.Hash("u_cyc"), IdText = FixedString64.From("u_cyc"), Name = FixedString64.From("Cyc"), ParentIndex = 4, Kind = UiNodeKind.Label, Style = lblStyle, Visible = 1 };

            UiLayoutAsset uiAsset = new UiLayoutAsset
            {
                SchemaVersion = UiLayoutAsset.CurrentSchemaVersion,
                Name = FixedString64.From("hier_vis_ui"),
                ReferenceWidth = 1280f,
                ReferenceHeight = 720f,
                ScaleMode = UiScaleMode.Expand,
                ScaleMatch = 1f,
                Nodes = uiNodes,
                NodeCount = 5,
            };

            Assert.True(UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 0), "UI root effectively visible");
            Assert.True(!UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 1), "UI HiddenMid effectively hidden");
            Assert.True(!UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 2), "UI HiddenLeaf effectively hidden by parent");
            Assert.True(UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 3), "UI VisLeaf effectively visible");
            Assert.True(UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 4), "Self-parent visible node terminates cleanly");
            Assert.True(!UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, -1), "UI out-of-range -1 returns false");
            Assert.True(!UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 5), "UI out-of-range count returns false");

            UiLayoutState uiState = UiLayoutSystem.CreateState(ref layoutArena, in uiAsset);
            InputState uiInput = default;
            UiSystem.BeginFrame(ref ui, in uiInput, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in uiAsset, ref uiState, in uiInput, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in uiInput);

            bool foundHiddenLeaf = false;
            bool foundVisLeaf = false;
            StringId idHiddenLeaf = StringId.Hash("u_hidden_leaf");
            StringId idVisLeaf = StringId.Hash("u_vis_leaf");
            for (int n = 1; n < ui.NodeCount; n++)
            {
                if (ui.Nodes[n].Id == idHiddenLeaf)
                {
                    foundHiddenLeaf = true;
                }
                else if (ui.Nodes[n].Id == idVisLeaf)
                {
                    foundVisLeaf = true;
                }
            }

            Assert.True(!foundHiddenLeaf, "UiLayoutSystem.Render skipped HiddenLeaf under HiddenMid");
            Assert.True(foundVisLeaf, "UiLayoutSystem.Render rendered visible sibling VisLeaf");

            // 3. 0-GC steady-state verification for both public effective-visibility queries
            _ = LevelDataSystem.IsObjectEffectivelyVisible(in level, 2);
            _ = UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 2);
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 64; iter++)
            {
                bool lvVis = LevelDataSystem.IsObjectEffectivelyVisible(in level, 2);
                bool lvVis2 = LevelDataSystem.IsObjectEffectivelyVisible(in level, 9);
                bool uiVis = UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 2);
                bool uiVis2 = UiLayoutSystem.IsNodeEffectivelyVisible(in uiAsset, 3);
                Assert.True(!lvVis && lvVis2 && !uiVis && uiVis2, "Steady-state hierarchical visibility queries exact");
            }

            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Assert.Equal(0L, gcDelta, "IsObjectEffectivelyVisible & IsNodeEffectivelyVisible allocate 0 GC bytes");

            UiSystem.ClearWorldPool(ref ui, ref world);
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            layoutArena.Dispose();
            levelArena.Dispose();
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Hierarchical visibility test zero native leaks");
    }

    // =========================================================================
    // 4. LDtk (.ldtk) & Tiled (.tmj) Tilemap Importers + MoveAndSlide2D
    // =========================================================================

    private static void TestLdtkAndTiledImporters()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(2 * 1024 * 1024);

        try
        {
            TilemapImportOptions opts = TilemapImportOptions.Default;

            // --- Part A: Realistic synthetic LDtk JSON (8x5 grid, 16px tiles => TileSize = 1.0) ---
            // Top-down rows (row 0 = top -> cellY=4, row 4 = bottom -> cellY=0):
            // row 0 (cellY=4): [1, 0, 0, 0, 0, 0, 0, 0]
            // row 1 (cellY=3): [0, 0, 0, 0, 0, 0, 0, 0]
            // row 2 (cellY=2): [0, 2, 2, 0, 0, 0, 0, 0]  (OneWayPlatform at (1,2) & (2,2), top at y=3)
            // row 3 (cellY=1): [0, 0, 0, 0, 3, 1, 4, 0]  (SlopeUpRight at (4,1), Solid at (5,1), SlopeUpLeft at (6,1))
            // row 4 (cellY=0): [1, 1, 1, 1, 1, 1, 1, 1]  (Solid floor along cellY=0, top at y=1)
            ReadOnlySpan<byte> ldtkJson = """
            {
              "defaultGridSize": 16,
              "levels": [
                {
                  "identifier": "Cavern_01",
                  "pxWid": 128,
                  "pxHei": 80,
                  "layerInstances": [
                    {
                      "__identifier": "Collisions",
                      "__type": "IntGrid",
                      "__cWid": 8,
                      "__cHei": 5,
                      "__gridSize": 16,
                      "intGridCsv": [
                        1, 0, 0, 0, 0, 0, 0, 0,
                        0, 0, 0, 0, 0, 0, 0, 0,
                        0, 2, 2, 0, 0, 0, 0, 0,
                        0, 0, 0, 0, 3, 1, 4, 0,
                        1, 1, 1, 1, 1, 1, 1, 1
                      ]
                    },
                    {
                      "__identifier": "Terrain",
                      "__type": "Tiles",
                      "__cWid": 8,
                      "__cHei": 5,
                      "__gridSize": 16,
                      "gridTiles": [
                        { "px": [16, 64], "t": 12, "f": 1 },
                        { "px": [32, 0], "t": 25, "f": 3 }
                      ]
                    },
                    {
                      "__identifier": "Entities",
                      "__type": "Entities",
                      "__cWid": 8,
                      "__cHei": 5,
                      "__gridSize": 16,
                      "entityInstances": [
                        {
                          "__identifier": "PlayerSpawn",
                          "iid": "spawn_hero_01",
                          "px": [24, 64],
                          "width": 16,
                          "height": 32,
                          "fieldInstances": [
                            { "__identifier": "hp", "__type": "Int", "__value": 100 },
                            { "__identifier": "speed", "__type": "Float", "__value": 5.5 },
                            { "__identifier": "bossRoom", "__type": "Bool", "__value": true },
                            { "__identifier": "zone", "__type": "String", "__value": "entry" }
                          ]
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """u8;

            Assert.True(LdtkImporter.TryLoadFromBytes(ldtkJson, ref arena, in opts, out ImportedTilemapData ldtkMap, out string ldtkErr), $"LDtk import ok ({ldtkErr})");
            Assert.Equal("Cavern_01", ldtkMap.Name.ToString(), "LDtk level name");
            Assert.Equal((byte)1, ldtkMap.HasCollision, "LDtk HasCollision == 1");
            Assert.Equal(8, ldtkMap.GridWidth, "LDtk GridWidth == 8");
            Assert.Equal(5, ldtkMap.GridHeight, "LDtk GridHeight == 5");
            Assert.Equal(16, ldtkMap.TilePixelSize, "LDtk TilePixelSize == 16");

            // Verify Y-flipped cells in TileCollisionGrid
            for (int x = 0; x < 8; x++)
            {
                Assert.Equal((byte)TileCellKind.Solid, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, x, 0), $"LDtk floor cell ({x},0) is Solid");
            }

            Assert.Equal((byte)TileCellKind.Solid, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, 0, 4), "LDtk top-left flipped to (0,4) Solid");
            Assert.Equal((byte)TileCellKind.OneWayPlatform, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, 1, 2), "LDtk (1,2) is OneWayPlatform");
            Assert.Equal((byte)TileCellKind.OneWayPlatform, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, 2, 2), "LDtk (2,2) is OneWayPlatform");
            Assert.Equal((byte)TileCellKind.Slope45UpRight, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, 4, 1), "LDtk (4,1) is Slope45UpRight");
            Assert.Equal((byte)TileCellKind.Solid, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, 5, 1), "LDtk (5,1) is Solid");
            Assert.Equal((byte)TileCellKind.Slope45UpLeft, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, 6, 1), "LDtk (6,1) is Slope45UpLeft");
            Assert.Equal((byte)TileCellKind.Empty, (byte)TileCollisionSystem.GetCell(in ldtkMap.Collision, 3, 3), "LDtk (3,3) is Empty");

            // Run real deterministic MoveAndSlide2D against imported floor, one-way platform, and slope!
            FixVec2 bodyHalf = FixVec2.FromFloat(0.35f, 0.45f);

            MoveSlideResult2D floorHit = TileCollisionSystem.MoveAndSlide2D(
                in ldtkMap.Collision,
                FixVec2.FromFloat(3.5f, 2.0f),
                bodyHalf,
                FixVec2.FromFloat(0f, -1.5f));
            Assert.True((floorHit.Flags & MoveSlideFlags.Grounded) != 0, "LDtk floor grounds falling character");
            Assert.Near(1.45f, floorHit.NewCenter.Y.ToFloat(), 0.02f, "LDtk floor stops character flush at y=1.45");

            MoveSlideResult2D oneWayUp = TileCollisionSystem.MoveAndSlide2D(
                in ldtkMap.Collision,
                FixVec2.FromFloat(1.5f, 2.0f),
                bodyHalf,
                FixVec2.FromFloat(0f, 1.5f));
            Assert.True((oneWayUp.Flags & MoveSlideFlags.Ceiling) == 0, "LDtk one-way platform passable from below");
            Assert.Near(3.5f, oneWayUp.NewCenter.Y.ToFloat(), 0.02f, "Jumping through one-way reaches y=3.5");

            MoveSlideResult2D oneWayDown = TileCollisionSystem.MoveAndSlide2D(
                in ldtkMap.Collision,
                FixVec2.FromFloat(1.5f, 4.0f),
                bodyHalf,
                FixVec2.FromFloat(0f, -1.5f));
            Assert.True((oneWayDown.Flags & MoveSlideFlags.Grounded) != 0 && (oneWayDown.Flags & MoveSlideFlags.OnOneWay) != 0, "LDtk one-way platform catches falling character");
            Assert.Near(3.45f, oneWayDown.NewCenter.Y.ToFloat(), 0.02f, "LDtk one-way rests at y=3.45");

            FixVec2 slopePos = FixVec2.FromFloat(4.1f, 1.55f);
            bool sawSlopeFlag = false;
            for (int tick = 0; tick < 6; tick++)
            {
                MoveSlideResult2D step = TileCollisionSystem.MoveAndSlide2D(
                    in ldtkMap.Collision,
                    slopePos,
                    bodyHalf,
                    FixVec2.FromFloat(0.25f, -0.08f));
                Assert.True((step.Flags & MoveSlideFlags.Grounded) != 0, $"LDtk slope climb tick {tick} stays grounded");
                if ((step.Flags & MoveSlideFlags.OnSlope) != 0)
                {
                    sawSlopeFlag = true;
                }

                slopePos = step.NewCenter;
            }

            Assert.True(sawSlopeFlag, "LDtk slope climb triggered OnSlope flag");
            Assert.True(slopePos.X.ToFloat() > 5.3f, "LDtk slope climb reached solid plateau at x=5");
            Assert.Near(2.45f, slopePos.Y.ToFloat(), 0.03f, "LDtk slope climb stands flush on plateau top y=2.45");

            // Verify LDtk visual tiles
            Assert.Equal(2, ldtkMap.VisualTileCount, "LDtk imported 2 visual tiles");
            Assert.Equal(1, ldtkMap.VisualTiles[0].CellX, "LDtk tile[0] CellX");
            Assert.Equal(0, ldtkMap.VisualTiles[0].CellY, "LDtk tile[0] Y-flipped CellY == 0");
            Assert.Equal(12, ldtkMap.VisualTiles[0].TileId, "LDtk tile[0] TileId");
            Assert.Equal(TileVisualCellData.FlipHorizontal, ldtkMap.VisualTiles[0].FlipFlags, "LDtk tile[0] FlipH");
            Assert.Equal(2, ldtkMap.VisualTiles[1].CellX, "LDtk tile[1] CellX");
            Assert.Equal(4, ldtkMap.VisualTiles[1].CellY, "LDtk tile[1] Y-flipped CellY == 4");
            Assert.Equal(25, ldtkMap.VisualTiles[1].TileId, "LDtk tile[1] TileId");
            Assert.Equal(TileVisualCellData.FlipHorizontal | TileVisualCellData.FlipVertical, ldtkMap.VisualTiles[1].FlipFlags, "LDtk tile[1] FlipH|FlipV");

            // Verify LDtk entity marker & typed properties
            Assert.Equal(1, ldtkMap.MarkerCount, "LDtk imported 1 entity marker");
            Assert.Equal(4, ldtkMap.PropertyCount, "LDtk imported 4 typed entity properties");
            ref readonly LevelMarkerData ldtkMk = ref ldtkMap.Markers[0];
            Assert.Equal(StringId.Hash("spawn_hero_01"), ldtkMk.Id, "LDtk marker Id from iid");
            Assert.Equal(StringId.Hash("PlayerSpawn"), ldtkMk.Kind, "LDtk marker Kind from __identifier");
            AssertVec3Near(new Vec3(1.5f, 1.0f, 0f), ldtkMk.Position, 1e-3f, "LDtk marker Y-flipped world position");
            AssertVec3Near(new Vec3(1.0f, 2.0f, 1.0f), ldtkMk.Scale, 1e-3f, "LDtk marker world scale");
            Assert.Equal(4, ldtkMk.PropertyCount, "LDtk marker PropertyCount == 4");

            Assert.Equal((byte)LevelPropertyKind.Int, (byte)ldtkMap.Properties[0].Kind, "LDtk Int property");
            Assert.Equal(100, ldtkMap.Properties[0].IntValue, "LDtk hp == 100");
            Assert.Equal((byte)LevelPropertyKind.Float, (byte)ldtkMap.Properties[1].Kind, "LDtk Float property");
            Assert.Near(5.5f, ldtkMap.Properties[1].FloatValue, 1e-4f, "LDtk speed == 5.5");
            Assert.Equal((byte)LevelPropertyKind.Bool, (byte)ldtkMap.Properties[2].Kind, "LDtk Bool property");
            Assert.Equal(1, ldtkMap.Properties[2].IntValue, "LDtk bossRoom == true");
            Assert.Equal((byte)LevelPropertyKind.String, (byte)ldtkMap.Properties[3].Kind, "LDtk String property");
            Assert.Equal("entry", ldtkMap.Properties[3].StringValue.ToString(), "LDtk zone == entry");

            // --- Part B: Realistic synthetic Tiled JSON (.tmj) ---
            // Flip-flagged GIDs:
            // 0x80000005 = 2147483653 (tileId=5, FlipH)
            // 0xE0000007 = 3758096391 (tileId=7, FlipH|FlipV|FlipD)
            // 0x80000001 = 2147483649 (tileId=1, FlipH -> Solid in collision layer)
            ReadOnlySpan<byte> tiledJson = """
            {
              "width": 4,
              "height": 3,
              "tilewidth": 16,
              "tileheight": 16,
              "layers": [
                {
                  "type": "tilelayer",
                  "name": "ground",
                  "visible": true,
                  "width": 4,
                  "height": 3,
                  "data": [
                    2147483653, 0, 0, 0,
                    0, 0, 0, 0,
                    0, 0, 0, 3758096391
                  ]
                },
                {
                  "type": "tilelayer",
                  "name": "collision",
                  "visible": false,
                  "width": 4,
                  "height": 3,
                  "data": [
                    0, 0, 0, 0,
                    0, 2, 0, 0,
                    2147483649, 1, 3, 4
                  ]
                },
                {
                  "type": "objectgroup",
                  "name": "objects",
                  "objects": [
                    {
                      "id": 1,
                      "name": "spawn_p1",
                      "type": "PlayerSpawn",
                      "x": 16,
                      "y": 32,
                      "point": true,
                      "properties": [
                        { "name": "team", "type": "int", "value": 2 },
                        { "name": "greeting", "type": "string", "value": "ready" }
                      ]
                    },
                    {
                      "id": 2,
                      "name": "hazard_box",
                      "class": "Hazard",
                      "x": 32,
                      "y": 16,
                      "width": 32,
                      "height": 16,
                      "properties": [
                        { "name": "damage", "type": "float", "value": 12.5 },
                        { "name": "isTrigger", "type": "bool", "value": true },
                        { "name": "layerMask", "type": "int", "value": 4 }
                      ]
                    },
                    {
                      "id": 3,
                      "name": "orb_zone",
                      "type": "Zone",
                      "x": 0,
                      "y": 0,
                      "width": 16,
                      "height": 16,
                      "ellipse": true
                    }
                  ]
                }
              ]
            }
            """u8;

            Assert.True(TiledImporter.TryLoadFromBytes(tiledJson, ref arena, in opts, out ImportedTilemapData tmjMap, out string tmjErr), $"Tiled import ok ({tmjErr})");
            Assert.Equal((byte)1, tmjMap.HasCollision, "Tiled HasCollision == 1");
            Assert.Equal(4, tmjMap.GridWidth, "Tiled GridWidth == 4");
            Assert.Equal(3, tmjMap.GridHeight, "Tiled GridHeight == 3");

            // Verify GID flip-flag decoding on visual tiles (2 tiles from visible "ground" layer)
            Assert.Equal(2, tmjMap.VisualTileCount, "Tiled imported 2 visual tiles");
            Assert.Equal(0, tmjMap.VisualTiles[0].CellX, "Tiled tile[0] CellX == 0");
            Assert.Equal(2, tmjMap.VisualTiles[0].CellY, "Tiled tile[0] Y-flipped CellY == 2");
            Assert.Equal(5, tmjMap.VisualTiles[0].TileId, "Tiled tile[0] GID stripped to TileId 5");
            Assert.Equal(TileVisualCellData.FlipHorizontal, tmjMap.VisualTiles[0].FlipFlags, "Tiled tile[0] FlipH decoded");

            Assert.Equal(3, tmjMap.VisualTiles[1].CellX, "Tiled tile[1] CellX == 3");
            Assert.Equal(0, tmjMap.VisualTiles[1].CellY, "Tiled tile[1] Y-flipped CellY == 0");
            Assert.Equal(7, tmjMap.VisualTiles[1].TileId, "Tiled tile[1] GID stripped to TileId 7");
            Assert.Equal(
                TileVisualCellData.FlipHorizontal | TileVisualCellData.FlipVertical | TileVisualCellData.FlipDiagonal,
                tmjMap.VisualTiles[1].FlipFlags,
                "Tiled tile[1] FlipH|FlipV|FlipD decoded");

            // Verify collision cells decoded from "collision" layer (incl. flip-flagged GID -> Solid)
            Assert.Equal((byte)TileCellKind.Solid, (byte)TileCollisionSystem.GetCell(in tmjMap.Collision, 0, 0), "Tiled flip-flagged GID at (0,0) decoded as Solid");
            Assert.Equal((byte)TileCellKind.Solid, (byte)TileCollisionSystem.GetCell(in tmjMap.Collision, 1, 0), "Tiled (1,0) Solid");
            Assert.Equal((byte)TileCellKind.Slope45UpRight, (byte)TileCollisionSystem.GetCell(in tmjMap.Collision, 2, 0), "Tiled (2,0) Slope45UpRight");
            Assert.Equal((byte)TileCellKind.Slope45UpLeft, (byte)TileCollisionSystem.GetCell(in tmjMap.Collision, 3, 0), "Tiled (3,0) Slope45UpLeft");
            Assert.Equal((byte)TileCellKind.OneWayPlatform, (byte)TileCollisionSystem.GetCell(in tmjMap.Collision, 1, 1), "Tiled (1,1) OneWayPlatform");

            // Verify Tiled objectgroup markers, colliders, and properties
            Assert.Equal(3, tmjMap.MarkerCount, "Tiled imported 3 markers");
            Assert.Equal(2, tmjMap.ColliderCount, "Tiled imported 2 colliders (box + ellipse, excluding point)");
            Assert.Equal(5, tmjMap.PropertyCount, "Tiled imported 5 properties");

            Assert.Equal(StringId.Hash("spawn_p1"), tmjMap.Markers[0].Id, "Tiled spawn_p1 marker Id");
            Assert.Equal(StringId.Hash("PlayerSpawn"), tmjMap.Markers[0].Kind, "Tiled spawn_p1 marker Kind");
            AssertVec3Near(new Vec3(1.0f, 1.0f, 0f), tmjMap.Markers[0].Position, 1e-3f, "Tiled spawn_p1 Y-up position");
            Assert.Equal(2, tmjMap.Markers[0].PropertyCount, "Tiled spawn_p1 has 2 properties");
            Assert.Equal(2, tmjMap.Properties[0].IntValue, "Tiled team property == 2");
            Assert.Equal("ready", tmjMap.Properties[1].StringValue.ToString(), "Tiled greeting property == ready");

            ref readonly LevelColliderData boxCol = ref tmjMap.Colliders[0];
            Assert.Equal((byte)LevelColliderKind.Box2D, (byte)boxCol.Kind, "Tiled box collider kind");
            AssertVec3Near(new Vec3(3.0f, 1.5f, 0f), boxCol.Center, 1e-3f, "Tiled box collider Y-up center");
            AssertVec3Near(new Vec3(1.0f, 0.5f, 0f), boxCol.HalfExtents, 1e-3f, "Tiled box collider HalfExtents");
            Assert.Equal((byte)1, boxCol.IsTrigger, "Tiled box isTrigger property applied");
            Assert.Equal(4u, boxCol.LayerMask, "Tiled box layerMask property applied");
            Assert.Near(12.5f, tmjMap.Properties[2].FloatValue, 1e-4f, "Tiled damage property == 12.5");

            ref readonly LevelColliderData circleCol = ref tmjMap.Colliders[1];
            Assert.Equal((byte)LevelColliderKind.Circle2D, (byte)circleCol.Kind, "Tiled ellipse imported as Circle2D");
            AssertVec3Near(new Vec3(0.5f, 2.5f, 0f), circleCol.Center, 1e-3f, "Tiled circle Y-up center");
            Assert.Near(0.5f, circleCol.Radius, 1e-3f, "Tiled circle radius");
            Assert.Equal((byte)0, circleCol.IsTrigger, "Tiled circle IsTrigger == 0");

            // --- Part C: Unsupported & malformed tilemaps fail cleanly and roll back dstArena.Offset ---
            nuint markBeforeBadLdtk = arena.Offset;
            Assert.True(
                !LdtkImporter.TryLoadFromBytes("{\"levels\":[{\"identifier\":\"Bad\""u8, ref arena, in opts, out _, out string badLdtkErr) && !string.IsNullOrEmpty(badLdtkErr),
                "Malformed LDtk rejected");
            Assert.Equal(markBeforeBadLdtk, arena.Offset, "Malformed LDtk rolled back dstArena.Offset");

            TilemapImportOptions badIdxOpts = opts;
            badIdxOpts.LevelIndex = 5;
            Assert.True(
                !LdtkImporter.TryLoadFromBytes(ldtkJson, ref arena, in badIdxOpts, out _, out string badIdxErr) && !string.IsNullOrEmpty(badIdxErr),
                "Out-of-range LDtk LevelIndex rejected");
            Assert.Equal(markBeforeBadLdtk, arena.Offset, "Out-of-range LDtk rolled back dstArena.Offset");

            ReadOnlySpan<byte> base64Tmj =
                "{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"name\":\"ground\",\"encoding\":\"base64\",\"data\":\"AAAA\"}]}"u8;
            nuint markBeforeBadTmj = arena.Offset;
            Assert.True(
                !TiledImporter.TryLoadFromBytes(base64Tmj, ref arena, in opts, out _, out string b64Err) && !string.IsNullOrEmpty(b64Err),
                "Unsupported Tiled base64 encoding rejected");
            Assert.Equal(markBeforeBadTmj, arena.Offset, "Unsupported Tiled encoding rolled back dstArena.Offset");

            ReadOnlySpan<byte> badLenTmj =
                "{\"width\":4,\"height\":4,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"name\":\"ground\",\"data\":[1,2,3]}]}"u8;
            Assert.True(
                !TiledImporter.TryLoadFromBytes(badLenTmj, ref arena, in opts, out _, out string lenErr) && !string.IsNullOrEmpty(lenErr),
                "Tiled mismatched data length rejected");
            Assert.Equal(markBeforeBadTmj, arena.Offset, "Mismatched Tiled length rolled back dstArena.Offset");
        }
        finally
        {
            arena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "LDtk & Tiled importer test zero native leaks");
    }

    // =========================================================================
    // 5. AssetWatchSystem Hot-Reload, Zero-GC Polling & Clean Shutdown
    // =========================================================================

    private static void TestAssetWatchSystemHotReloadZeroGcAndShutdown()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("watch");
        string logDir = Path.Combine(tempDir, "logs");
        string singleDir = Path.Combine(tempDir, "single");
        string levelsDir = Path.Combine(tempDir, "levels");
        Directory.CreateDirectory(logDir);
        Directory.CreateDirectory(singleDir);
        Directory.CreateDirectory(levelsDir);

        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        AssetWatchState* watcher = alloc.Persistent.Alloc<AssetWatchState>(1, 64);

        try
        {
            LogSystem.Start(log, ref alloc.Persistent, appName: "AssetWatchTest", minLevel: LogLevel.Info, directoryOverride: logDir, hookExceptions: false);
            AssetWatchSystem.Start(watcher, ref alloc.Persistent, maxWatches: 16, eventCapacity: 64, pollIntervalMs: 25, debounceMs: 25, log: log);

            // Seed watched single file before calling WatchFile so baseline metadata is captured synchronously
            string vfxPath = Path.GetFullPath(Path.Combine(singleDir, "spark.vfx.json"));
            byte[] initialVfx = "{\"schemaVersion\":1,\"emitRate\":10}"u8.ToArray();
            File.WriteAllBytes(vfxPath, initialVfx);

            const ulong VfxTag = 1001UL;
            const ulong DirTag = 2002UL;
            AssetWatchHandle vfxWatch = AssetWatchSystem.WatchFile(watcher, vfxPath, userTag: VfxTag);
            AssetWatchHandle dirWatch = AssetWatchSystem.WatchDirectory(watcher, levelsDir, extensionFilter: ".json", recursive: true, userTag: DirTag);
            Assert.True(vfxWatch.IsValid && dirWatch.IsValid, "Both file and directory watch handles valid");

            // Perform atomic saves on watched .vfx.json AND new .blevel.json in watched directory (plus an ignored .txt file)
            byte[] updatedVfx = "{\"schemaVersion\":1,\"name\":\"spark_v2\",\"emitRate\":45.5}"u8.ToArray();
            AtomicReplaceFile(vfxPath, updatedVfx);

            string newLevelPath = Path.GetFullPath(Path.Combine(levelsDir, "stage1.blevel.json"));
            byte[] levelBytes = "{\"schemaVersion\":1,\"name\":\"stage1\",\"objects\":[]}"u8.ToArray();
            AtomicReplaceFile(newLevelPath, levelBytes);

            string ignoredTxtPath = Path.Combine(levelsDir, "readme.txt");
            AtomicReplaceFile(ignoredTxtPath, "ignored non-json"u8.ToArray());

            bool sawVfx = false;
            bool sawLevel = false;
            bool sawIgnoredTxt = false;
            StringId expectedVfxHash = StringId.Hash(vfxPath.AsSpan());
            StringId expectedLevelHash = StringId.Hash(newLevelPath.AsSpan());

            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 5000L) / 1000L;
            while (Stopwatch.GetTimestamp() < deadline && (!sawVfx || !sawLevel))
            {
                while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent ev))
                {
                    if (ev.Watch == vfxWatch)
                    {
                        sawVfx = true;
                        Assert.Equal(VfxTag, ev.UserTag, "VFX watch UserTag matched");
                        Assert.Equal(expectedVfxHash, ev.PathHash, "VFX watch PathHash matched");
                        Assert.Equal(vfxPath, ev.FullPath.ToString(), "VFX watch FullPath matched");
                        Assert.Equal("spark.vfx.json", ev.RelativePath.ToString(), "VFX watch RelativePath matched");
                        Assert.Equal((long)updatedVfx.Length, ev.FileLength, "VFX watch FileLength matched");
                    }
                    else if (ev.Watch == dirWatch)
                    {
                        string rel = ev.RelativePath.ToString();
                        if (rel == "stage1.blevel.json")
                        {
                            sawLevel = true;
                            Assert.Equal(DirTag, ev.UserTag, "Dir watch UserTag matched");
                            Assert.Equal(expectedLevelHash, ev.PathHash, "Dir watch PathHash matched");
                            Assert.Equal(newLevelPath, ev.FullPath.ToString(), "Dir watch FullPath matched");
                            Assert.Equal((long)levelBytes.Length, ev.FileLength, "Dir watch FileLength matched");
                        }
                        else if (rel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                        {
                            sawIgnoredTxt = true;
                        }
                    }
                }

                if (!sawVfx || !sawLevel)
                {
                    Thread.Sleep(5);
                }
            }

            Assert.True(sawVfx, "Atomic save on watched .vfx.json emitted AssetWatchEvent within 5000ms");
            Assert.True(sawLevel, "Atomic save on new .blevel.json in watched dir emitted AssetWatchEvent within 5000ms");
            Assert.True(!sawIgnoredTxt, "Extension filter '.json' ignored .txt file");

            // Measure 0 GC bytes on repeated empty PollChanged calls
            long gcEmptyBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 64; i++)
            {
                _ = AssetWatchSystem.PollChanged(watcher, out _);
            }

            long gcEmptyDelta = GC.GetAllocatedBytesForCurrentThread() - gcEmptyBefore;
            Assert.Equal(0L, gcEmptyDelta, "Empty AssetWatchSystem.PollChanged loop allocates 0 GC bytes");

            // Trigger one more settled event, wait until queued, then verify popping it allocates 0 GC bytes
            byte[] vfxV3 = "{\"schemaVersion\":1,\"name\":\"spark_v3_zero_gc_check\",\"emitRate\":99.0}"u8.ToArray();
            AtomicReplaceFile(vfxPath, vfxV3);

            long eventWaitDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 5000L) / 1000L;
            while (Volatile.Read(ref watcher->EventCount) == 0 && Stopwatch.GetTimestamp() < eventWaitDeadline)
            {
                Thread.Sleep(5);
            }

            Assert.True(Volatile.Read(ref watcher->EventCount) > 0, "Third atomic save queued event before 0-GC poll");

            long gcPopBefore = GC.GetAllocatedBytesForCurrentThread();
            bool poppedEvent = AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent evZeroGc);
            long gcPopDelta = GC.GetAllocatedBytesForCurrentThread() - gcPopBefore;
            Assert.True(poppedEvent, "PollChanged popped queued event");
            Assert.Equal(0L, gcPopDelta, "AssetWatchSystem.PollChanged with live event allocates 0 GC bytes");
            Assert.Equal(vfxWatch, evZeroGc.Watch, "Popped event watch handle matched");
            Assert.Equal((long)vfxV3.Length, evZeroGc.FileLength, "Popped event file length matched");

            // Verify Unwatch invalidates handle and suppresses further events
            Assert.True(AssetWatchSystem.Unwatch(watcher, vfxWatch), "Unwatch returns true for active watch");
            Assert.True(!AssetWatchSystem.Unwatch(watcher, vfxWatch), "Second Unwatch on stale handle returns false");

            byte[] vfxV4 = "{\"schemaVersion\":1,\"name\":\"spark_v4_after_unwatch_should_be_ignored\",\"emitRate\":123.0}"u8.ToArray();
            AtomicReplaceFile(vfxPath, vfxV4);
            Thread.Sleep(140);

            bool sawAfterUnwatch = false;
            while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent staleEv))
            {
                if (staleEv.Watch == vfxWatch)
                {
                    sawAfterUnwatch = true;
                }
            }

            Assert.True(!sawAfterUnwatch, "Unwatched handle emits no further events");

            // Stop idempotency BEFORE LogSystem.Stop and arena disposal
            AssetWatchSystem.Stop(watcher);
            AssetWatchSystem.Stop(watcher);
            Assert.Equal(0, Volatile.Read(ref watcher->Running), "AssetWatchSystem stopped cleanly");
        }
        finally
        {
            AssetWatchSystem.Stop(watcher);
            LogSystem.Stop(log);
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "AssetWatchSystem test zero native leaks");
    }

    // =========================================================================
    // 6. Offscreen SceneColor Viewport Hook (GPU, non-headless)
    // =========================================================================

    private static void OnRawEventCounter(in SDL.Event ev, void* userData)
    {
        _ = ev.Type;
        if (userData != null)
        {
            (*(int*)userData)++;
        }
    }

    private static void TestOffscreenSceneColorViewportHook()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 512 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        EngineWorld* world = alloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        BundleId bundleId = BundleId.Create(9, 1);

        var window = PlatformSystem.InitWindow("Offscreen SceneColor Viewport Test", 480, 270, hidden: true, mode: WindowMode.Windowed);
        GpuContext* gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
        GpuSystem.Init(gpu, window.Window, ref alloc.Persistent, ref world->Assets, debugMode: false);

        try
        {
            // Verify Phase 2 SdlPlatform hooks: SetWindowTitle & raw event callback PollEvents
            PlatformSystem.SetWindowTitle(ref window, "Offscreen SceneColor Viewport Test - Active");
            InputState input = default;
            int rawEventsSeen = 0;
            PlatformSystem.PollEvents(ref window, ref input, &OnRawEventCounter, &rawEventsSeen);
            Assert.True(rawEventsSeen >= 0, "Raw SDL event callback executed cleanly");

            ShaderSystem.CompileBuiltinShaders(ref *gpu);

            // Populate a simple camera + sprite + 3D mesh
            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world->Assets, bundleId, StringId.Hash("vp_white"));
            var heroSpec = GlbBuilder.CreateHeroMechSpec(ColorF.Blue, ColorF.Cyan);
            byte[] heroGlb = GlbBuilder.BuildGlb(in heroSpec, includeDemoAnimation: false);
            GltfHandle heroGltf = GltfLoader.LoadFromMemory(
                heroGlb,
                null,
                ref bundleArena,
                ref alloc.Scratch,
                ref world->Assets,
                ref world->Animations,
                bundleId,
                StringId.Hash("vp_hero"));

            GltfLoader.Instantiate(ref *world, ref alloc.Scratch, heroGltf, Vec3.Zero, Quat.Identity, Vec3.One);

            EntityId spriteEnt = EntitySystem.Spawn(ref world->Entities);
            TransformSystem.Add(ref world->Transforms, spriteEnt, new Vec3(0f, 1.5f, 0f));
            RenderComponentSystem.AddSprite(ref world->RenderComponents, new SpriteData
            {
                Entity = spriteEnt,
                Texture = whiteTex,
                Size = new Vec2(1.0f, 1.0f),
                Pivot = new Vec2(0.5f, 0.5f),
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = ColorF.Gold,
                LayerMask = 1u,
                Billboard = SpriteBillboardMode.Spherical,
                BlendMode = SpriteBlendMode.AlphaBlend,
                DepthTest = 1,
                Visible = 1,
            });

            CameraSystem.CreatePerspective(ref world->Cameras, new Vec3(0f, 2f, 6f), new Vec3(0f, 1f, 0f));
            BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);
            RenderShaderDefaults shaders = GpuSystem.GetBuiltinShaders(in *gpu);

            // Render to offscreen SceneColorTexture at 320x240 without swapchain present or CPU capture buffer
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref *world, ref alloc, 1f / 60f, 320f, 240f);
            BatchRenderer.ExtractRenderPacket(in shaders, in *world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet320);
            BatchRenderer.SubmitRenderPacket(
                ref *gpu,
                in packet320,
                captureToOffscreen: false,
                measureGpuWithFence: false,
                presentToSwapchain: false,
                overrideTargetWidth: 320u,
                overrideTargetHeight: 240u);

            Assert.True(gpu->SceneColorTexture != nint.Zero, "SceneColorTexture allocated for 320x240 offscreen viewport");
            Assert.Equal(320u, gpu->SceneColorWidth, "SceneColorWidth == 320");
            Assert.Equal(240u, gpu->SceneColorHeight, "SceneColorHeight == 240");
            Assert.Equal(nint.Zero, gpu->CaptureColorTexture, "No CPU capture texture allocated");
            Assert.Equal(nint.Zero, gpu->CaptureTransferBuffer, "No CPU download transfer buffer allocated");

            // Resize offscreen viewport cleanly to 640x360
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref *world, ref alloc, 1f / 60f, 640f, 360f);
            BatchRenderer.ExtractRenderPacket(in shaders, in *world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet640);
            BatchRenderer.SubmitRenderPacket(
                ref *gpu,
                in packet640,
                captureToOffscreen: false,
                measureGpuWithFence: false,
                presentToSwapchain: false,
                overrideTargetWidth: 640u,
                overrideTargetHeight: 360u);

            Assert.True(gpu->SceneColorTexture != nint.Zero, "SceneColorTexture valid after resize to 640x360");
            Assert.Equal(640u, gpu->SceneColorWidth, "SceneColorWidth updated to 640");
            Assert.Equal(360u, gpu->SceneColorHeight, "SceneColorHeight updated to 360");
            Assert.Equal(nint.Zero, gpu->CaptureColorTexture, "Still no CPU capture texture after resize");
            Assert.Equal(nint.Zero, gpu->CaptureTransferBuffer, "Still no CPU download transfer buffer after resize");

            // Render with PostFxSettings.Default into offscreen SceneColorTexture at 400x300 without swapchain present
            alloc.BeginFrame();
            EngineWorldSystem.StepCoreSystems(ref *world, ref alloc, 1f / 60f, 400f, 300f);
            PostFxSettings defaultPostFx = PostFxSettings.Default;
            BatchRenderer.ExtractRenderPacket(
                in shaders,
                in *world,
                SceneLighting.Default,
                in defaultPostFx,
                ref alloc.Frame,
                ref alloc.Scratch,
                out RenderPacket packetPostFx);
            BatchRenderer.SubmitRenderPacket(
                ref *gpu,
                in packetPostFx,
                captureToOffscreen: false,
                measureGpuWithFence: false,
                presentToSwapchain: false,
                overrideTargetWidth: 400u,
                overrideTargetHeight: 300u);

            Assert.True(gpu->SceneColorTexture != nint.Zero, "SceneColorTexture valid with PostFxSettings.Default");
            Assert.Equal(400u, gpu->SceneColorWidth, "PostFx offscreen SceneColorWidth == 400");
            Assert.Equal(300u, gpu->SceneColorHeight, "PostFx offscreen SceneColorHeight == 300");

            // Verify PresentSceneColorToSwapchain safely clamps oversized srcW/srcH without crashing
            BatchRenderer.PresentSceneColorToSwapchain(in *gpu, 99999u, 99999u);

            // Verify captureToOffscreen honors explicit overrideTargetWidth/Height
            BatchRenderer.SubmitRenderPacket(
                ref *gpu,
                in packetPostFx,
                captureToOffscreen: true,
                measureGpuWithFence: false,
                presentToSwapchain: false,
                overrideTargetWidth: 256u,
                overrideTargetHeight: 144u);

            Assert.True(gpu->CaptureColorTexture != nint.Zero, "CaptureColorTexture allocated with override dimensions");
            Assert.Equal(256u, gpu->CaptureWidth, "CaptureWidth honors overrideTargetWidth == 256");
            Assert.Equal(144u, gpu->CaptureHeight, "CaptureHeight honors overrideTargetHeight == 144");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world->Assets, bundleId);
            GpuSystem.Dispose(ref *gpu, ref world->Assets);
            PlatformSystem.Shutdown(ref window);
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Offscreen SceneColor viewport test zero native leaks");
    }

    // =========================================================================
    // 7. Regression Tests (P1-1 through P1-21)
    // =========================================================================

    private static void TestVfxAndLookRegressions()
    {
        // P1-11: NormalizeMinMax clamps implicit min down when only max is explicitly supplied,
        // raises implicit max when only min is explicitly supplied, and swaps inverted explicit pairs.
        Assert.True(
            VfxDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"lifetimeMax\":0.2,\"speedMax\":0.5}"u8, out VfxPresetData maxOnly, out string err1),
            $"VFX max-only loaded ({err1})");
        Assert.Near(0.2f, maxOnly.LifetimeMin, 1e-5f, "VFX lifetimeMax-only clamps LifetimeMin down to 0.2");
        Assert.Near(0.2f, maxOnly.LifetimeMax, 1e-5f, "VFX LifetimeMax == 0.2");
        Assert.Near(0.5f, maxOnly.SpeedMin, 1e-5f, "VFX speedMax-only clamps SpeedMin down to 0.5");
        Assert.Near(0.5f, maxOnly.SpeedMax, 1e-5f, "VFX SpeedMax == 0.5");

        Assert.True(
            VfxDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"lifetimeMin\":2.5}"u8, out VfxPresetData minOnly, out string err2),
            $"VFX min-only loaded ({err2})");
        Assert.Near(2.5f, minOnly.LifetimeMin, 1e-5f, "VFX LifetimeMin == 2.5");
        Assert.Near(2.5f, minOnly.LifetimeMax, 1e-5f, "VFX lifetimeMin-only raises LifetimeMax to 2.5");

        Assert.True(
            VfxDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"lifetimeMin\":3.0,\"lifetimeMax\":1.0}"u8, out VfxPresetData bothInv, out string err3),
            $"VFX inverted min/max loaded ({err3})");
        Assert.Near(1.0f, bothInv.LifetimeMin, 1e-5f, "VFX inverted explicit range swaps Min to 1.0");
        Assert.Near(3.0f, bothInv.LifetimeMax, 1e-5f, "VFX inverted explicit range swaps Max to 3.0");

        // P1-13: Reject zero sunDirection, >4 pointLights with explicit index, and duplicate slot indices
        Assert.True(
            !LookDataSystem.TryLoadFromBytes("{\"lighting\":{\"sunDirection\":[0,0,0]}}"u8, out _, out string zeroSunErr) &&
            !string.IsNullOrEmpty(zeroSunErr),
            "LookDataSystem rejects zero sunDirection");

        Assert.True(
            !LookDataSystem.TryLoadFromBytes(
                "{\"lighting\":{\"pointLights\":[{\"index\":0},{\"index\":1},{\"index\":2},{\"index\":3},{\"index\":0}]}}"u8,
                out _,
                out string fiveLightsErr) &&
            !string.IsNullOrEmpty(fiveLightsErr),
            "LookDataSystem rejects 5-entry pointLights even with explicit index");

        Assert.True(
            !LookDataSystem.TryLoadFromBytes(
                "{\"lighting\":{\"pointLights\":[{\"index\":1},{\"index\":1}]}}"u8,
                out _,
                out string dupSlotErr) &&
            !string.IsNullOrEmpty(dupSlotErr),
            "LookDataSystem rejects duplicate explicit pointLight slot index");
    }

    private static void TestLevelDataRegressions()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("levelreg");
        string levelDir = Path.Combine(tempDir, "level");
        string outsideDir = Path.Combine(tempDir, "outside");
        Directory.CreateDirectory(levelDir);
        Directory.CreateDirectory(outsideDir);

        var alloc = EngineAllocators.Create(6 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var levelArena = LinearArena.Create(1 * 1024 * 1024);
        var bundleArena = LinearArena.Create(1 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        BundleId bundleId = BundleId.Create(10, 1);

        try
        {
            // P1-5: Path traversal & rooted paths rejected even with baseDir == null or non-null
            string outsideVfxPath = Path.Combine(outsideDir, "secret.vfx.json");
            VfxPresetData outsidePreset = VfxPresetData.Default;
            outsidePreset.EmitRate = 999f;
            outsidePreset.Shape = ParticleShape.Sphere;
            VfxDataSystem.SaveToFile(outsideVfxPath, in outsidePreset);

            LevelObjectData* travObjs = levelArena.Alloc<LevelObjectData>(2, 64);
            travObjs[0] = LevelObjectData.Default;
            travObjs[0].Name = FixedString64.From("trav_rel");
            travObjs[0].Kind = LevelObjectKind.ParticleEmitter;
            travObjs[0].AssetName = FixedString256.From("../outside/secret.vfx.json");

            travObjs[1] = LevelObjectData.Default;
            travObjs[1].Name = FixedString64.From("trav_abs");
            travObjs[1].Kind = LevelObjectKind.ParticleEmitter;
            travObjs[1].AssetName = FixedString256.From(outsideVfxPath);

            LevelAssetData travLevel = new LevelAssetData
            {
                SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
                Name = FixedString64.From("traversal_test"),
                Objects = travObjs,
                ObjectCount = 2,
            };

            SceneId sWithBase = SceneId.Create(11, 1);
            SceneId sNullBase = SceneId.Create(12, 1);
            SceneLighting travLighting = SceneLighting.Default;

            LevelDataSystem.InstantiateVisuals(ref world, in travLevel, sWithBase, ref travLighting, ref alloc.Scratch, baseDir: levelDir);
            LevelDataSystem.InstantiateVisuals(ref world, in travLevel, sNullBase, ref travLighting, ref alloc.Scratch, baseDir: null);

            Assert.Equal(4, world.Particles.ActiveEmitters, "Traversal emitters fell back cleanly to 4 default emitters");
            for (int i = 0; i < world.Particles.EmitterCapacity; i++)
            {
                if (world.Particles.EmitterAlive[i] != 0)
                {
                    Assert.True(world.Particles.Emitters[i].EmitRate < 500f, "Path traversal / null baseDir never loaded external .vfx.json");
                }
            }

            EngineWorldSystem.DestroySceneObjects(ref world, sWithBase, ref alloc.Scratch);
            EngineWorldSystem.DestroySceneObjects(ref world, sNullBase, ref alloc.Scratch);

            // P1-6: Duplicate root array keys and duplicate marker properties fail with error + arena rollback
            nuint markBeforeDup = levelArena.Offset;
            Assert.True(
                !LevelDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"objects\":[],\"objects\":[]}"u8, ref levelArena, out _, out string dupObjErr) &&
                !string.IsNullOrEmpty(dupObjErr),
                "Duplicate 'objects' array rejected");
            Assert.Equal(markBeforeDup, levelArena.Offset, "Duplicate 'objects' rolled back dstArena");

            Assert.True(
                !LevelDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"markers\":[],\"markers\":[]}"u8, ref levelArena, out _, out string dupMkErr) &&
                !string.IsNullOrEmpty(dupMkErr),
                "Duplicate 'markers' array rejected");
            Assert.Equal(markBeforeDup, levelArena.Offset, "Duplicate 'markers' rolled back dstArena");

            Assert.True(
                !LevelDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"markers\":[{\"name\":\"m\",\"properties\":[],\"properties\":[]}]}"u8, ref levelArena, out _, out string dupMkPropErr) &&
                !string.IsNullOrEmpty(dupMkPropErr),
                "Duplicate marker 'properties' array rejected");
            Assert.Equal(markBeforeDup, levelArena.Offset, "Duplicate marker 'properties' rolled back dstArena");

            // P1-15: 1e25 float property keeps IntValue == 0; Int property clamps deterministically
            ReadOnlySpan<byte> hugePropJson =
                "{\"schemaVersion\":1,\"properties\":[{\"key\":\"hugeF\",\"kind\":\"float\",\"value\":1e25},{\"key\":\"hugeI\",\"kind\":\"int\",\"value\":1e25}]}"u8;
            Assert.True(LevelDataSystem.TryLoadFromBytes(hugePropJson, ref levelArena, out LevelAssetData hugePropLevel, out string hugeErr), $"Huge float prop loaded ({hugeErr})");
            Assert.Equal(2, hugePropLevel.PropertyCount, "Loaded 2 huge properties");
            Assert.Equal((byte)LevelPropertyKind.Float, (byte)hugePropLevel.Properties[0].Kind, "Huge float kind preserved");
            Assert.True(hugePropLevel.Properties[0].FloatValue > 1e24f, "Huge float value preserved");
            Assert.Equal(0, hugePropLevel.Properties[0].IntValue, "Huge float property IntValue == 0");
            Assert.Equal((byte)LevelPropertyKind.Int, (byte)hugePropLevel.Properties[1].Kind, "Huge int kind preserved");
            Assert.True(hugePropLevel.Properties[1].IntValue >= 2147483520, "Huge int clamped deterministically to upper int bound");

            // P1-14 + P1-21: Rolled & top-down Perspective cameras, degenerate Ortho camera, (2, 0) sprite size, and Rig2D instantiation
            const string MinimalRigJson = """
            {
              "name": "level_rig",
              "pixelsPerUnit": 100,
              "bones": [
                { "name": "root", "x": 0, "y": 0, "rotation": 0 }
              ],
              "slots": [],
              "skins": { "default": {} }
            }
            """;
            byte[] rigBrig = Rig2DCompiler.CompileFromJsonBytes(Encoding.UTF8.GetBytes(MinimalRigJson));
            Rig2DAssetHandle rigH = Rig2DLoader.LoadFromMemory(rigBrig, ref bundleArena, ref world.Rigs, bundleId, StringId.Hash("level_rig"));
            Assert.True(rigH.IsValid, "Loaded minimal Rig2D asset for level test");

            LevelObjectData* visObjs = levelArena.Alloc<LevelObjectData>(5, 64);
            visObjs[0] = LevelObjectData.Default;
            visObjs[0].Name = FixedString64.From("rolled_cam");
            visObjs[0].Kind = LevelObjectKind.Camera;
            visObjs[0].RotationEulerDeg = new Vec3(0f, 0f, 90f);
            visObjs[0].CameraProjection = CameraProjection.Perspective;

            visObjs[1] = LevelObjectData.Default;
            visObjs[1].Name = FixedString64.From("topdown_cam");
            visObjs[1].Kind = LevelObjectKind.Camera;
            visObjs[1].RotationEulerDeg = new Vec3(-90f, 0f, 0f);
            visObjs[1].CameraProjection = CameraProjection.Perspective;

            visObjs[2] = LevelObjectData.Default;
            visObjs[2].Name = FixedString64.From("degen_ortho_cam");
            visObjs[2].Kind = LevelObjectKind.Camera;
            visObjs[2].CameraProjection = CameraProjection.Orthographic;
            visObjs[2].CameraNear = 10f;
            visObjs[2].CameraFar = 10f;

            visObjs[3] = LevelObjectData.Default;
            visObjs[3].Name = FixedString64.From("partial_sprite");
            visObjs[3].Kind = LevelObjectKind.Sprite;
            visObjs[3].SpriteSize = new Vec2(2f, 0f);

            visObjs[4] = LevelObjectData.Default;
            visObjs[4].Name = FixedString64.From("hero_rig");
            visObjs[4].Kind = LevelObjectKind.Rig2D;
            visObjs[4].AssetName = FixedString256.From("level_rig");

            LevelAssetData visLevel = new LevelAssetData
            {
                SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
                Name = FixedString64.From("vis_regressions"),
                Objects = visObjs,
                ObjectCount = 5,
            };

            SceneId visScene = SceneId.Create(13, 1);
            SceneLighting visLighting = SceneLighting.Default;
            EntityId* visEntities = stackalloc EntityId[5];
            LevelInstanceSummary visSum = LevelDataSystem.InstantiateVisuals(
                ref world,
                in visLevel,
                visScene,
                ref visLighting,
                ref alloc.Scratch,
                visEntities,
                5);

            Assert.Equal(3, visSum.SpawnedCameras, "3 cameras instantiated");
            Assert.Equal(1, visSum.SpawnedSprites, "1 sprite instantiated");
            Assert.Equal(1, visSum.SpawnedRigs, "1 Rig2D instantiated");

            Vec3 expectedRollUp = TransformSystem.GetWorldUp(in world.Transforms, visEntities[0]).Normalized();
            Vec3 expectedTopUp = TransformSystem.GetWorldUp(in world.Transforms, visEntities[1]).Normalized();
            bool checkedRollCam = false;
            bool checkedTopCam = false;
            bool checkedOrthoCam = false;

            for (int c = 0; c < world.Cameras.Capacity; c++)
            {
                if (world.Cameras.Alive[c] == 0)
                {
                    continue;
                }

                ref readonly CameraData cam = ref world.Cameras.Slots[c];
                if (cam.Entity == visEntities[0])
                {
                    checkedRollCam = true;
                    AssertVec3Near(expectedRollUp, cam.Up, 1e-3f, "Rolled camera Up matches TransformSystem.GetWorldUp");
                    Assert.True(DetMath.Abs(cam.Up.X) > 0.9f, "Rolled camera Up rotated onto X axis");
                }
                else if (cam.Entity == visEntities[1])
                {
                    checkedTopCam = true;
                    AssertVec3Near(expectedTopUp, cam.Up, 1e-3f, "Top-down camera Up matches TransformSystem.GetWorldUp");
                    Assert.True(DetMath.Abs(cam.Up.Z) > 0.9f, "Top-down camera Up rotated onto Z axis");
                }
                else if (cam.Entity == visEntities[2])
                {
                    checkedOrthoCam = true;
                    Assert.True(cam.FarPlane > cam.NearPlane + 1e-3f, "Degenerate Ortho camera FarPlane > NearPlane + 1e-3f");
                }
            }

            Assert.True(checkedRollCam && checkedTopCam && checkedOrthoCam, "Verified all 3 cameras");
            AssertVec2Near(new Vec2(2f, 1f), world.RenderComponents.Sprites[0].Size, 1e-4f, "SpriteSize (2,0) sanitized per-axis to (2,1)");
            EngineWorldSystem.DestroySceneObjects(ref world, visScene, ref alloc.Scratch);

            // P1-21: Undersized dstArena OOM rollback
            byte[] serialized = LevelDataSystem.SerializeToUtf8(in visLevel, indented: false);
            var tinyArena = LinearArena.Create(64);
            try
            {
                nuint tinyOffset = tinyArena.Offset;
                Assert.True(
                    !LevelDataSystem.TryLoadFromBytes(serialized, ref tinyArena, out _, out string oomErr) &&
                    !string.IsNullOrEmpty(oomErr),
                    "Undersized dstArena failed cleanly with OOM error");
                Assert.Equal(tinyOffset, tinyArena.Offset, "Undersized dstArena rolled back Offset completely");
            }
            finally
            {
                tinyArena.Dispose();
            }

            // Multi-Tilemap LevelObjectKind.Tilemap objects, 0-GC object kind queries, clean header omission & validation
            LevelObjectData* tmObjs = levelArena.Alloc<LevelObjectData>(2, 64);
            tmObjs[0] = LevelObjectData.Default;
            tmObjs[0].Id = StringId.Hash("bg_tilemap");
            tmObjs[0].Name = FixedString64.From("BackgroundMap");
            tmObjs[0].Kind = LevelObjectKind.Tilemap;
            tmObjs[0].AssetName = FixedString256.From("assets/tilemaps/bg.ldtk");
            tmObjs[0].SecondaryAssetName = FixedString256.From("tiles/bg_atlas");
            tmObjs[0].Position = new Vec3(-4f, 0f, -2f);
            tmObjs[0].TilemapPixelsPerUnit = 32f;
            tmObjs[0].TilemapLevelIndex = 2;

            tmObjs[1] = LevelObjectData.Default;
            tmObjs[1].Id = StringId.Hash("main_tilemap");
            tmObjs[1].Name = FixedString64.From("MainStage");
            tmObjs[1].Kind = LevelObjectKind.Tilemap;
            tmObjs[1].AssetName = FixedString256.From("assets/tilemaps/stage.tmj");
            tmObjs[1].Position = new Vec3(12f, 2f, 0f);
            tmObjs[1].TilemapPixelsPerUnit = 16f;
            tmObjs[1].TilemapLevelIndex = 0;

            LevelAssetData multiTmLevel = new LevelAssetData
            {
                SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
                Name = FixedString64.From("multi_tilemap_stage"),
                LookPresetPath = FixedString256.From("assets/looks/day.look.json"),
                Objects = tmObjs,
                ObjectCount = 2,
            };

            byte[] multiTmBytes = LevelDataSystem.SerializeToUtf8(in multiTmLevel, indented: false);
            string multiTmJson = Encoding.UTF8.GetString(multiTmBytes);
            Assert.True(!multiTmJson.Contains("\"tilemapPath\"", StringComparison.Ordinal), "Empty legacy tilemapPath omitted from serialized level JSON");
            Assert.True(LevelDataSystem.TryLoadFromBytes(multiTmBytes, ref levelArena, out LevelAssetData loadedMultiTm, out string multiTmErr), $"Multi-tilemap level loaded ({multiTmErr})");
            AssertLevelsEqual(in multiTmLevel, in loadedMultiTm, "Multi-tilemap round-trip");

            SceneId tmScene = SceneId.Create(14, 1);
            SceneLighting tmLighting = SceneLighting.Default;
            EntityId* tmEntities = stackalloc EntityId[2];
            LevelInstanceSummary tmSummary = LevelDataSystem.InstantiateVisuals(
                ref world,
                in loadedMultiTm,
                tmScene,
                ref tmLighting,
                ref alloc.Scratch,
                tmEntities,
                2);
            Assert.Equal(2, tmSummary.SpawnedTilemaps, "InstantiateVisuals reported 2 SpawnedTilemaps");
            AssertVec3Near(new Vec3(-4f, 0f, -2f), TransformSystem.GetWorldPosition(in world.Transforms, tmEntities[0]), 1e-3f, "Tilemap 0 world pos");
            AssertVec3Near(new Vec3(12f, 2f, 0f), TransformSystem.GetWorldPosition(in world.Transforms, tmEntities[1]), 1e-3f, "Tilemap 1 world pos");
            EngineWorldSystem.DestroySceneObjects(ref world, tmScene, ref alloc.Scratch);

            Span<LevelObjectData> tmBuf = stackalloc LevelObjectData[4];
            long tmGcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 16; iter++)
            {
                int tmCount = LevelDataSystem.CountObjectsByKind(in loadedMultiTm, LevelObjectKind.Tilemap);
                int tmCopied = LevelDataSystem.CopyObjectsByKind(in loadedMultiTm, LevelObjectKind.Tilemap, tmBuf);
                Assert.True(tmCount == 2 && tmCopied == 2, "0-GC CountObjectsByKind/CopyObjectsByKind found 2 Tilemaps");
            }

            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - tmGcBefore, "LevelDataSystem object-kind queries allocate 0 GC bytes");

            nuint markBeforeBadTm = levelArena.Offset;
            Assert.True(
                !LevelDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"objects\":[{\"name\":\"tm\",\"kind\":\"Tilemap\",\"tilemapPixelsPerUnit\":0}]}"u8, ref levelArena, out _, out string badPpuErr) &&
                !string.IsNullOrEmpty(badPpuErr),
                "Non-positive tilemapPixelsPerUnit rejected");
            Assert.Equal(markBeforeBadTm, levelArena.Offset, "Bad tilemapPixelsPerUnit rolled back dstArena");

            Assert.True(
                !LevelDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"objects\":[{\"name\":\"tm\",\"kind\":\"Tilemap\",\"tilemapPixelsPerUnit\":-4}]}"u8, ref levelArena, out _, out string negPpuErr) &&
                !string.IsNullOrEmpty(negPpuErr),
                "Negative tilemapPixelsPerUnit rejected");
            Assert.Equal(markBeforeBadTm, levelArena.Offset, "Negative tilemapPixelsPerUnit rolled back dstArena");

            Assert.True(
                !LevelDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"objects\":[{\"name\":\"tm\",\"kind\":\"Tilemap\",\"tilemapLevelIndex\":-1}]}"u8, ref levelArena, out _, out string badLvlErr) &&
                !string.IsNullOrEmpty(badLvlErr),
                "Negative tilemapLevelIndex rejected");
            Assert.Equal(markBeforeBadTm, levelArena.Offset, "Bad tilemapLevelIndex rolled back dstArena");

            Assert.True(
                LevelDataSystem.TryLoadFromBytes("{\"schemaVersion\":1,\"objects\":[{\"name\":\"tm_num\",\"kind\":8,\"assetName\":\"assets/tilemaps/num.ldtk\"}]}"u8, ref levelArena, out LevelAssetData numTmLevel, out string numTmErr),
                $"Numeric kind=8 parsed as LevelObjectKind.Tilemap: {numTmErr}");
            Assert.Equal(1, numTmLevel.ObjectCount, "Numeric kind=8 object count");
            Assert.True(numTmLevel.Objects[0].Kind == LevelObjectKind.Tilemap, "Numeric kind=8 maps to LevelObjectKind.Tilemap");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            Rig2DSystem.UnregisterByBundle(ref world.Rigs, bundleId);
            bundleArena.Dispose();
            levelArena.Dispose();
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "LevelData regression test zero native leaks");
    }

    private static void TestUiLayoutRegressions()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(12 * 1024 * 1024, 512 * 1024, 512 * 1024, 256 * 1024);
        var layoutArena = LinearArena.Create(4 * 1024 * 1024);
        var bundleArena = LinearArena.Create(1 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 2048, 64);
        BundleId bundleId = BundleId.Create(11, 1);

        try
        {
            // P1-4: NaN / Infinity floats serialize cleanly and round-trip
            UiLayoutNodeData* nanNodes = layoutArena.Alloc<UiLayoutNodeData>(1, 64);
            nanNodes[0] = new UiLayoutNodeData
            {
                Id = StringId.Hash("nan_node"),
                IdText = FixedString64.From("nan_node"),
                Name = FixedString64.From("NanNode"),
                ParentIndex = -1,
                Kind = UiNodeKind.Slider,
                Visible = 1,
                MinValue = float.NegativeInfinity,
                MaxValue = float.NaN,
                DefaultFloat = float.PositiveInfinity,
                Style = new UiStyle
                {
                    Direction = UiLayoutDirection.Column,
                    Width = UiSize.Fixed(float.PositiveInfinity),
                    Height = UiSize.Fixed(float.NaN),
                    Padding = UiEdges.All(float.NaN),
                    Gap = float.NaN,
                    CrossGap = float.NegativeInfinity,
                    AnchorOffset = new Vec2(float.NaN, float.PositiveInfinity),
                    BackgroundColor = new ColorF(float.NaN, 0.5f, float.PositiveInfinity, float.NaN),
                    FontScale = float.NaN,
                    LineSpacing = float.PositiveInfinity,
                },
            };

            UiLayoutAsset nanAsset = new UiLayoutAsset
            {
                SchemaVersion = 1,
                Name = FixedString64.From("nan_layout"),
                ReferenceWidth = float.NaN,
                ReferenceHeight = float.PositiveInfinity,
                Nodes = nanNodes,
                NodeCount = 1,
            };

            byte[] sanitizedBytes = UiLayoutSystem.SerializeToUtf8(in nanAsset, indented: false);
            Assert.True(UiLayoutSystem.TryLoadFromBytes(sanitizedBytes, ref layoutArena, out UiLayoutAsset loadedSanitized, out string sanErr), $"Sanitized NaN layout loaded ({sanErr})");
            Assert.Near(1280f, loadedSanitized.ReferenceWidth, 1e-4f, "NaN ReferenceWidth sanitized to 1280");
            Assert.Near(720f, loadedSanitized.ReferenceHeight, 1e-4f, "Infinity ReferenceHeight sanitized to 720");

            // P1-20: Long >60-byte node ID hashes the full string (unique beyond byte 60)
            string prefix62 = new string('p', 62);
            string longIdA = prefix62 + "_alpha";
            string longIdB = prefix62 + "_omega";
            byte[] longIdJson = Encoding.UTF8.GetBytes(
                $"{{\"schemaVersion\":1,\"nodes\":[{{\"id\":\"{longIdA}\",\"kind\":\"Container\"}},{{\"id\":\"{longIdB}\",\"kind\":\"Container\"}}]}}");
            Assert.True(UiLayoutSystem.TryLoadFromBytes(longIdJson, ref layoutArena, out UiLayoutAsset longIdAsset, out string longIdErr), $"Long ID layout loaded ({longIdErr})");
            Assert.Equal(StringId.Hash(longIdA), longIdAsset.Nodes[0].Id, "Long ID A hashed full string");
            Assert.Equal(StringId.Hash(longIdB), longIdAsset.Nodes[1].Id, "Long ID B hashed full string");
            Assert.True(longIdAsset.Nodes[0].Id != longIdAsset.Nodes[1].Id, "Long IDs differing past 60 bytes have distinct StringIds");

            // P1-21: Image widget, interactive TextInput, and hidden container balance
            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("reg_ui_white"));
            FontHandle uiFont = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("reg_ui_font"), 32f, 512, 6);
            AssetSystem.RegisterSpriteRegion(ref world.Assets, new SpriteRegionData
            {
                Name = StringId.Hash("icon_badge"),
                OwnerBundle = bundleId,
                AtlasTexture = whiteTex,
                UvRect = new Vec4(0f, 0f, 0.5f, 0.5f),
                PixelSize = new Vec2(32f, 32f),
            });

            UiContext ui = UiContext.Create(ref alloc.Persistent, whiteTex, uiFont, maxNodes: 2048, maxWidgets: 2048);
            SceneId uiScene = SceneId.Create(14, 1);

            ReadOnlySpan<byte> widgetJson = """
            {
              "schemaVersion": 1,
              "name": "widget_regressions",
              "root": {
                "id": "w_root",
                "kind": "Container",
                "style": { "direction": "Column", "width": "400px", "height": "400px", "gap": 8 },
                "children": [
                  {
                    "id": "hidden_group",
                    "kind": "Container",
                    "visible": false,
                    "children": [
                      { "id": "hidden_child_lbl", "kind": "Label", "text": "Should Not Render" }
                    ]
                  },
                  {
                    "id": "badge_img",
                    "kind": "Image",
                    "atlasRegion": "icon_badge"
                  },
                  {
                    "id": "txt_box",
                    "kind": "TextInput",
                    "text": "Hi",
                    "font": "reg_ui_font",
                    "style": { "width": "220px", "height": "36px" }
                  }
                ]
              }
            }
            """u8;

            Assert.True(UiLayoutSystem.TryLoadFromBytes(widgetJson, ref layoutArena, out UiLayoutAsset widgetAsset, out string widgetErr), $"Widget regression layout loaded ({widgetErr})");
            UiLayoutState widgetState = UiLayoutSystem.CreateState(ref alloc.Persistent, in widgetAsset);

            InputState input = default;
            input.BeginFrame();
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in widgetAsset, ref widgetState, in input, in world.Assets);
            Assert.Equal(1, ui.ParentStackDepth, "Hidden container balanced ParentStackDepth back to 1 (root)");
            Assert.Equal(0, ui.ParentOverflowDepth, "Hidden container ParentOverflowDepth == 0");
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            Assert.True(!UiSystem.TryGetNodeRect(in ui, StringId.Hash("hidden_child_lbl"), out _), "Hidden container child skipped");
            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("badge_img"), out Vec4 imgRect), "Image widget resolved rect");
            Assert.Near(32f, imgRect.Z, 0.5f, "Image widget intrinsic width == 32");
            Assert.Near(32f, imgRect.W, 0.5f, "Image widget intrinsic height == 32");
            Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("txt_box"), out Vec4 txtRect), "TextInput rect resolved");

            bool foundBadgeUv = false;
            for (int s = 0; s < world.RenderComponents.SpriteCount; s++)
            {
                if (DetMath.Abs(world.RenderComponents.Sprites[s].UvRect.Z - 0.5f) < 1e-4f &&
                    DetMath.Abs(world.RenderComponents.Sprites[s].UvRect.W - 0.5f) < 1e-4f)
                {
                    foundBadgeUv = true;
                    break;
                }
            }

            Assert.True(foundBadgeUv, "Image widget synced SpriteRegion UvRect to EngineWorld");

            // Interactive TextInput click focus -> UTF-8 input -> Backspace
            StringId idTxtBox = StringId.Hash("txt_box");
            input.BeginFrame();
            input.MouseX = txtRect.X + txtRect.Z * 0.5f;
            input.MouseY = 720f - (txtRect.Y + txtRect.W * 0.5f);
            input.MouseButtonsDown = 1u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in widgetAsset, ref widgetState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in widgetAsset, ref widgetState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.Equal(idTxtBox, ui.FocusedId, "Clicking TextInput focused it");

            input.BeginFrame();
            input.AppendTextInputUtf8("!"u8);
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in widgetAsset, ref widgetState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.True(UiLayoutSystem.WasChanged(in widgetState, idTxtBox), "TextInput WasChanged == true after UTF-8 input");
            Assert.True(UiLayoutSystem.TryGetTextInput(in widgetState, idTxtBox, out FixedString256 txtVal) && txtVal.ToString() == "Hi!", "TextInput appended '!'");

            // WS7-02: Tail widget Clicked/Changed flags cleared when layout shrinks or becomes empty
            ReadOnlySpan<byte> twoBtnJson = """
            {
              "schemaVersion": 1,
              "name": "shrink_test",
              "root": {
                "id": "root",
                "kind": "Container",
                "style": { "layout": "Column", "width": "400px", "height": "200px" },
                "children": [
                  { "id": "btn_first", "kind": "Button", "text": "First", "font": "reg_ui_font", "style": { "width": "180px", "height": "48px" } },
                  { "id": "btn_tail", "kind": "Button", "text": "Tail", "font": "reg_ui_font", "style": { "width": "180px", "height": "48px" } }
                ]
              }
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(twoBtnJson, ref layoutArena, out UiLayoutAsset twoBtnAsset, out string tbErr), $"Two-button layout loaded ({tbErr})");
            UiLayoutState shrinkState = UiLayoutSystem.CreateState(ref alloc.Persistent, in twoBtnAsset);
            StringId idTailBtn = StringId.Hash("btn_tail");

            // Initial layout pass to establish rects
            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in twoBtnAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.True(UiSystem.TryGetNodeRect(in ui, idTailBtn, out Vec4 tailBtnRect), "Tail button rect resolved");

            // Press & release on tail button -> WasClicked == true
            input.BeginFrame();
            input.MouseX = tailBtnRect.X + tailBtnRect.Z * 0.5f;
            input.MouseY = 720f - (tailBtnRect.Y + tailBtnRect.W * 0.5f);
            input.MouseButtonsDown = 1u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in twoBtnAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in twoBtnAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.True(UiLayoutSystem.WasClicked(in shrinkState, idTailBtn), "WS7-02: Tail button Clicked == true on release");

            // Render shrunk layout (NodeCount < shrinkState.WidgetCount) -> tail Clicked cleared
            UiLayoutAsset shrunkAsset = twoBtnAsset;
            shrunkAsset.NodeCount = 2; // root + btn_first only (excludes btn_tail at index 2)
            input.BeginFrame();
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in shrunkAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.True(!UiLayoutSystem.WasClicked(in shrinkState, idTailBtn), "WS7-02: Tail button WasClicked cleared after layout shrink");

            // Click tail button again, then render empty layout (NodeCount == 0) -> tail Clicked cleared
            // Warm-up layout frame so btn_tail is present in previous-frame hit-test state after shrunk render
            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in twoBtnAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);

            input.BeginFrame();
            input.MouseX = tailBtnRect.X + tailBtnRect.Z * 0.5f;
            input.MouseY = 720f - (tailBtnRect.Y + tailBtnRect.W * 0.5f);
            input.MouseButtonsDown = 1u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in twoBtnAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);

            input.BeginFrame();
            input.MouseButtonsDown = 0u;
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in twoBtnAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.True(UiLayoutSystem.WasClicked(in shrinkState, idTailBtn), "WS7-02: Tail button Clicked == true before empty render");

            UiLayoutAsset emptyAsset = default;
            input.BeginFrame();
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in emptyAsset, ref shrinkState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.True(!UiLayoutSystem.WasClicked(in shrinkState, idTailBtn), "WS7-02: Tail button WasClicked cleared after empty layout render");

            // >1024-node native-buffer fallback path (0 GC & 0 native leaks)
            const int LargeNodeCount = 1100;
            UiLayoutNodeData* largeNodes = layoutArena.Alloc<UiLayoutNodeData>(LargeNodeCount, 64);
            UiStyle panelStyle = UiStyle.DefaultPanel();
            panelStyle.Width = UiSize.Fixed(1280f);
            panelStyle.Height = UiSize.Fixed(720f);
            largeNodes[0] = new UiLayoutNodeData
            {
                Id = StringId.Hash("large_root"),
                IdText = FixedString64.From("large_root"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                Style = panelStyle,
                Visible = 1,
            };

            UiStyle cellStyle = UiStyle.DefaultContainer();
            cellStyle.Width = UiSize.Fixed(16f);
            cellStyle.Height = UiSize.Fixed(16f);
            cellStyle.BackgroundColor = ColorF.Blue;
            for (int i = 1; i < LargeNodeCount; i++)
            {
                largeNodes[i] = new UiLayoutNodeData
                {
                    Id = new StringId((ulong)(i + 100)),
                    ParentIndex = 0,
                    Kind = UiNodeKind.Image,
                    Style = cellStyle,
                    Visible = 1,
                };
            }

            UiLayoutAsset largeAsset = new UiLayoutAsset
            {
                SchemaVersion = 1,
                Name = FixedString64.From("large_1100"),
                ReferenceWidth = 1280f,
                ReferenceHeight = 720f,
                Nodes = largeNodes,
                NodeCount = LargeNodeCount,
            };
            UiLayoutState largeState = UiLayoutSystem.CreateState(ref alloc.Persistent, in largeAsset);

            UiSystem.ClearWorldPool(ref ui, ref world);
            input.BeginFrame();
            for (int w = 0; w < 2; w++)
            {
                UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
                UiLayoutSystem.Render(ref ui, in largeAsset, ref largeState, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            }

            long gcBeforeLarge = GC.GetAllocatedBytesForCurrentThread();
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in largeAsset, ref largeState, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            long gcDeltaLarge = GC.GetAllocatedBytesForCurrentThread() - gcBeforeLarge;

            Assert.Equal(0L, gcDeltaLarge, ">1024-node UiLayoutSystem.Render native-buffer fallback allocates 0 GC bytes");
            Assert.Equal(LargeNodeCount + 1, ui.NodeCount, "All 1100 nodes + root node rendered");

            UiSystem.ClearWorldPool(ref ui, ref world);
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            layoutArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UI Layout regression test zero native leaks");
    }

    private static void TestTilemapImporterRegressions()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(1 * 1024 * 1024);

        try
        {
            TilemapImportOptions opts = TilemapImportOptions.Default;

            // P1-21: .ldtkl standalone single-level format
            ReadOnlySpan<byte> ldtklJson = """
            {
              "identifier": "Standalone_Ldtkl",
              "pxWid": 64,
              "pxHei": 48,
              "layerInstances": [
                {
                  "__identifier": "Collisions",
                  "__type": "IntGrid",
                  "__cWid": 4,
                  "__cHei": 3,
                  "__gridSize": 16,
                  "intGridCsv": [
                    0, 0, 0, 0,
                    0, 2, 0, 0,
                    1, 1, 1, 1
                  ]
                },
                {
                  "__identifier": "Visuals",
                  "__type": "Tiles",
                  "__cWid": 4,
                  "__cHei": 3,
                  "__gridSize": 16,
                  "gridTiles": [
                    { "px": [0, 32], "t": 4, "f": 0 }
                  ]
                }
              ]
            }
            """u8;
            Assert.True(LdtkImporter.TryLoadFromBytes(ldtklJson, ref arena, in opts, out ImportedTilemapData ldtklMap, out string ldtklErr), $".ldtkl standalone imported ({ldtklErr})");
            Assert.Equal("Standalone_Ldtkl", ldtklMap.Name.ToString(), ".ldtkl level name");
            Assert.Equal((byte)TileCellKind.Solid, (byte)TileCollisionSystem.GetCell(in ldtklMap.Collision, 0, 0), ".ldtkl floor Solid");
            Assert.Equal((byte)TileCellKind.OneWayPlatform, (byte)TileCollisionSystem.GetCell(in ldtklMap.Collision, 1, 1), ".ldtkl OneWayPlatform");
            Assert.Equal(1, ldtklMap.VisualTileCount, ".ldtkl 1 visual tile");

            // P1-7: Duplicate "levels" and duplicate "layerInstances" rejection + arena rollback
            nuint markLdtkDup = arena.Offset;
            Assert.True(
                !LdtkImporter.TryLoadFromBytes("{\"levels\":[],\"levels\":[]}"u8, ref arena, in opts, out _, out string dupLevelsErr) &&
                !string.IsNullOrEmpty(dupLevelsErr),
                "Duplicate LDtk 'levels' rejected");
            Assert.Equal(markLdtkDup, arena.Offset, "Duplicate LDtk 'levels' rolled back dstArena");

            Assert.True(
                !LdtkImporter.TryLoadFromBytes("{\"layerInstances\":[],\"layerInstances\":[]}"u8, ref arena, in opts, out _, out string dupLayerErr) &&
                !string.IsNullOrEmpty(dupLayerErr),
                "Duplicate LDtk 'layerInstances' rejected");
            Assert.Equal(markLdtkDup, arena.Offset, "Duplicate LDtk 'layerInstances' rolled back dstArena");

            // P1-16: Secondary IntGrid with mismatched __gridSize / dimensions does not corrupt primary TileCollisionGrid
            ReadOnlySpan<byte> multiIntGridJson = """
            {
              "levels": [
                {
                  "identifier": "MultiIntGrid",
                  "pxWid": 64,
                  "pxHei": 48,
                  "layerInstances": [
                    {
                      "__identifier": "PrimaryCollision",
                      "__type": "IntGrid",
                      "__cWid": 4,
                      "__cHei": 3,
                      "__gridSize": 16,
                      "intGridCsv": [
                        0, 0, 0, 0,
                        0, 0, 0, 0,
                        1, 1, 1, 1
                      ]
                    },
                    {
                      "__identifier": "HalfResHazards",
                      "__type": "IntGrid",
                      "__cWid": 2,
                      "__cHei": 1,
                      "__gridSize": 32,
                      "intGridCsv": [1, 1]
                    }
                  ]
                }
              ]
            }
            """u8;
            Assert.True(LdtkImporter.TryLoadFromBytes(multiIntGridJson, ref arena, in opts, out ImportedTilemapData multiGridMap, out string multiGridErr), $"Multi IntGrid imported ({multiGridErr})");
            Assert.Equal((byte)TileCellKind.Empty, (byte)TileCollisionSystem.GetCell(in multiGridMap.Collision, 0, 2), "Mismatched secondary IntGrid did not overwrite top cell (0,2)");
            Assert.Equal((byte)TileCellKind.Empty, (byte)TileCollisionSystem.GetCell(in multiGridMap.Collision, 1, 2), "Mismatched secondary IntGrid did not overwrite top cell (1,2)");

            // P1-15: Float properties leave IntValue == 0 (incl. huge float 1e25)
            ReadOnlySpan<byte> floatPropLdtk = """
            {
              "pxWid": 16,
              "pxHei": 16,
              "layerInstances": [
                {
                  "__type": "IntGrid",
                  "__cWid": 1,
                  "__cHei": 1,
                  "__gridSize": 16,
                  "intGridCsv": [0]
                },
                {
                  "__type": "Entities",
                  "__cWid": 1,
                  "__cHei": 1,
                  "__gridSize": 16,
                  "entityInstances": [
                    {
                      "__identifier": "Marker",
                      "px": [8, 8],
                      "fieldInstances": [
                        { "__identifier": "bigFloat", "__type": "Float", "__value": 1e25 }
                      ]
                    }
                  ]
                }
              ]
            }
            """u8;
            Assert.True(LdtkImporter.TryLoadFromBytes(floatPropLdtk, ref arena, in opts, out ImportedTilemapData floatLdtkMap, out string fLdtkErr), $"LDtk huge float prop loaded ({fLdtkErr})");
            Assert.Equal(1, floatLdtkMap.PropertyCount, "LDtk huge float property imported");
            Assert.Equal(0, floatLdtkMap.Properties[0].IntValue, "LDtk Float property leaves IntValue == 0");

            // P1-8: Tiled non-string/escaped encoding and compression rejection + arena rollback
            nuint markTmjBad = arena.Offset;
            Assert.True(
                !TiledImporter.TryLoadFromBytes("{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"encoding\":{},\"data\":[0,0,0,0]}]}"u8, ref arena, in opts, out _, out string encObjErr) &&
                !string.IsNullOrEmpty(encObjErr),
                "Tiled object 'encoding' rejected");
            Assert.Equal(markTmjBad, arena.Offset, "Tiled object 'encoding' rolled back arena");

            Assert.True(
                !TiledImporter.TryLoadFromBytes("{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"encoding\":123,\"data\":[0,0,0,0]}]}"u8, ref arena, in opts, out _, out string encNumErr) &&
                !string.IsNullOrEmpty(encNumErr),
                "Tiled numeric 'encoding' rejected");
            Assert.Equal(markTmjBad, arena.Offset, "Tiled numeric 'encoding' rolled back arena");

            Assert.True(
                !TiledImporter.TryLoadFromBytes("{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"encoding\":\"\\u0062ase64\",\"data\":\"AAAA\"}]}"u8, ref arena, in opts, out _, out string encEscErr) &&
                !string.IsNullOrEmpty(encEscErr),
                "Tiled escaped base64 'encoding' rejected");
            Assert.Equal(markTmjBad, arena.Offset, "Tiled escaped base64 'encoding' rolled back arena");

            Assert.True(
                !TiledImporter.TryLoadFromBytes("{\"width\":2,\"height\":2,\"tilewidth\":16,\"tileheight\":16,\"layers\":[{\"type\":\"tilelayer\",\"compression\":\"zlib\",\"data\":[0,0,0,0]}]}"u8, ref arena, in opts, out _, out string compErr) &&
                !string.IsNullOrEmpty(compErr),
                "Tiled 'compression': 'zlib' rejected");
            Assert.Equal(markTmjBad, arena.Offset, "Tiled 'compression': 'zlib' rolled back arena");

            // WS7-01: Tiled infinite maps ("infinite": true and chunked tilelayers "chunks") rejected cleanly with arena rollback
            ReadOnlySpan<byte> tiledInfiniteRoot = """
            {
              "width": 4,
              "height": 4,
              "tilewidth": 16,
              "tileheight": 16,
              "infinite": true,
              "layers": [
                {
                  "type": "tilelayer",
                  "name": "Ground",
                  "chunks": [
                    { "x": 0, "y": 0, "width": 2, "height": 2, "data": [1, 1, 1, 1] }
                  ]
                }
              ]
            }
            """u8;
            Assert.True(
                !TiledImporter.TryLoadFromBytes(tiledInfiniteRoot, ref arena, in opts, out _, out string infErr) &&
                infErr.Contains("infinite", StringComparison.OrdinalIgnoreCase),
                $"WS7-01: Tiled 'infinite': true rejected cleanly (err='{infErr}')");
            Assert.Equal(markTmjBad, arena.Offset, "WS7-01: Tiled 'infinite': true rolled back arena");

            ReadOnlySpan<byte> tiledChunkedLayer = """
            {
              "width": 4,
              "height": 4,
              "tilewidth": 16,
              "tileheight": 16,
              "infinite": false,
              "layers": [
                {
                  "type": "tilelayer",
                  "name": "ChunkedGround",
                  "chunks": [
                    { "x": 0, "y": 0, "width": 2, "height": 2, "data": [1, 0, 0, 1] }
                  ]
                }
              ]
            }
            """u8;
            Assert.True(
                !TiledImporter.TryLoadFromBytes(tiledChunkedLayer, ref arena, in opts, out _, out string chunkErr) &&
                chunkErr.Contains("chunks", StringComparison.OrdinalIgnoreCase),
                $"WS7-01: Tiled chunked tilelayer rejected cleanly (err='{chunkErr}')");
            Assert.Equal(markTmjBad, arena.Offset, "WS7-01: Tiled chunked tilelayer rolled back arena");
            Assert.Equal(markTmjBad, arena.Offset, "Tiled 'compression' rolled back arena");

            // P1-10 & P1-15 & P1-21: Tiled tile object ("gid"), 90-degree rotated rectangle, nested "group" layer, and Float IntValue == 0
            ReadOnlySpan<byte> tiledComplexJson = """
            {
              "width": 4,
              "height": 4,
              "tilewidth": 16,
              "tileheight": 16,
              "layers": [
                {
                  "type": "group",
                  "name": "env_group",
                  "layers": [
                    {
                      "type": "tilelayer",
                      "name": "sub_tiles",
                      "visible": true,
                      "width": 4,
                      "height": 4,
                      "data": [
                        9, 0, 0, 0,
                        0, 0, 0, 0,
                        0, 0, 0, 0,
                        0, 0, 0, 0
                      ]
                    },
                    {
                      "type": "objectgroup",
                      "name": "sub_objects",
                      "objects": [
                        {
                          "id": 10,
                          "name": "tile_prop",
                          "gid": 5,
                          "x": 16,
                          "y": 48,
                          "width": 16,
                          "height": 32,
                          "rotation": 0,
                          "properties": [
                            { "name": "hugeF", "type": "float", "value": 1e25 }
                          ]
                        },
                        {
                          "id": 11,
                          "name": "rot_rect",
                          "x": 32,
                          "y": 16,
                          "width": 32,
                          "height": 16,
                          "rotation": 90
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """u8;

            Assert.True(TiledImporter.TryLoadFromBytes(tiledComplexJson, ref arena, in opts, out ImportedTilemapData tmjComplex, out string tmjComplexErr), $"Tiled complex map imported ({tmjComplexErr})");
            Assert.Equal(1, tmjComplex.VisualTileCount, "Nested Tiled group tilelayer imported 1 visual tile");
            Assert.Equal(9, tmjComplex.VisualTiles[0].TileId, "Nested Tiled group tileId == 9");
            Assert.Equal(2, tmjComplex.MarkerCount, "Nested Tiled group objectgroup imported 2 markers");
            Assert.Equal(2, tmjComplex.ColliderCount, "Nested Tiled group objectgroup imported 2 colliders");
            Assert.Equal(1, tmjComplex.PropertyCount, "Nested Tiled object imported 1 property");
            Assert.Equal(0, tmjComplex.Properties[0].IntValue, "Tiled Float property leaves IntValue == 0");

            // Tile object (gid=5): bottom-left (16, 48), size (16, 32) -> center (24, 32) -> Y-up (1.5, 2.0)
            AssertVec3Near(new Vec3(1.5f, 2.0f, 0f), tmjComplex.Markers[0].Position, 1e-3f, "Tiled gid tile object Y-up center");
            AssertVec3Near(new Vec3(1.5f, 2.0f, 0f), tmjComplex.Colliders[0].Center, 1e-3f, "Tiled gid tile collider Y-up center");

            // Rotated 90 deg rect: top-left (32, 16), size (32, 16), rot=90 CW -> center (24, 32) -> Y-up (1.5, 2.0)
            AssertVec3Near(new Vec3(1.5f, 2.0f, 0f), tmjComplex.Markers[1].Position, 1e-3f, "Tiled 90-deg rotated rect Y-up center");
            AssertVec3Near(new Vec3(1.5f, 2.0f, 0f), tmjComplex.Colliders[1].Center, 1e-3f, "Tiled 90-deg rotated rect collider center");
            Assert.Near(-90f, tmjComplex.Markers[1].RotationEulerDeg.Z, 1e-3f, "Tiled 90-deg clockwise converts to -90 deg CCW Z rotation");
        }
        finally
        {
            arena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Tilemap importer regression test zero native leaks");
    }

    private static void TestAssetWatchRegressions()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("watchreg");
        string logDir = Path.Combine(tempDir, "logs");
        string watchDir = Path.Combine(tempDir, "files");
        string overflowDir = Path.Combine(tempDir, "overflow");
        Directory.CreateDirectory(logDir);
        Directory.CreateDirectory(watchDir);
        Directory.CreateDirectory(overflowDir);

        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        AssetWatchState* watcher = alloc.Persistent.Alloc<AssetWatchState>(1, 64);

        try
        {
            LogSystem.Start(log, ref alloc.Persistent, appName: "WatchRegTest", minLevel: LogLevel.Info, directoryOverride: logDir, hookExceptions: false);
            AssetWatchSystem.Start(watcher, ref alloc.Persistent, maxWatches: 2, eventCapacity: 4, pollIntervalMs: 20, debounceMs: 0, log: log);

            // P1-1: Double-Start rejects with InvalidOperationException without corrupting live watcher
            bool threwDoubleStart = false;
            try
            {
                AssetWatchSystem.Start(watcher, ref alloc.Persistent, maxWatches: 2, eventCapacity: 4, pollIntervalMs: 20, debounceMs: 0, log: log);
            }
            catch (InvalidOperationException)
            {
                threwDoubleStart = true;
            }

            Assert.True(threwDoubleStart, "Double-Start on running AssetWatchState throws InvalidOperationException");
            Assert.Equal(1, Volatile.Read(ref watcher->Running), "Live watcher remains Running == 1 after rejected double-Start");

            string fileA = Path.GetFullPath(Path.Combine(watchDir, "a.json"));
            string fileB = Path.GetFullPath(Path.Combine(watchDir, "b.json"));
            string fileC = Path.GetFullPath(Path.Combine(watchDir, "c.json"));
            File.WriteAllBytes(fileA, "{\"v\":1}"u8.ToArray());
            File.WriteAllBytes(fileB, "{\"v\":1}"u8.ToArray());
            File.WriteAllBytes(fileC, "{\"v\":1}"u8.ToArray());

            AssetWatchHandle wA = AssetWatchSystem.WatchFile(watcher, fileA, userTag: 10UL);
            AssetWatchHandle wB = AssetWatchSystem.WatchFile(watcher, fileB, userTag: 20UL);
            Assert.True(wA.IsValid && wB.IsValid, "First 2 watches succeeded");

            // P1-19: MaxWatches exhaustion returns Invalid
            AssetWatchHandle wExhaust = AssetWatchSystem.WatchFile(watcher, fileC, userTag: 30UL);
            Assert.True(!wExhaust.IsValid, "3rd watch returns Invalid when MaxWatches == 2");

            // P1-2: Queue event for wA, Unwatch wA, reuse slot 0 for wC, verify queued event for stale wA is discarded
            AtomicReplaceFile(fileA, "{\"v\":2_changed}"u8.ToArray());
            long queueDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 5000L) / 1000L;
            while (Volatile.Read(ref watcher->EventCount) == 0 && Stopwatch.GetTimestamp() < queueDeadline)
            {
                Thread.Sleep(5);
            }

            Assert.True(Volatile.Read(ref watcher->EventCount) > 0, "Event for wA queued before Unwatch");
            Assert.True(AssetWatchSystem.Unwatch(watcher, wA), "Unwatch wA succeeded");

            AssetWatchHandle wC = AssetWatchSystem.WatchFile(watcher, fileC, userTag: 40UL);
            Assert.True(wC.IsValid, "Reused slot 0 for wC succeeded");
            Assert.Equal(wA.Index, wC.Index, "wC reused slot index 0");
            Assert.True(wA.Generation != wC.Generation, "wC bumped generation on slot 0");

            bool sawStaleA = false;
            while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent ev))
            {
                if (ev.Watch == wA)
                {
                    sawStaleA = true;
                }
            }

            Assert.True(!sawStaleA, "Stale event for unwatched wA discarded even after slot 0 reuse");

            // Helper: ping fileB twice to guarantee at least one full worker scan pass completes
            int pingCounter = 2;
            bool sawUnexpectedC = false;
            void WaitPingB(string reason)
            {
                pingCounter++;
                AtomicReplaceFile(fileB, Encoding.UTF8.GetBytes($"{{\"v\":{pingCounter},\"pad\":\"{new string('x', pingCounter)}\"}}"));
                long pingDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 5000L) / 1000L;
                bool sawB = false;
                while (!sawB && Stopwatch.GetTimestamp() < pingDeadline)
                {
                    while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent pingEv))
                    {
                        if (pingEv.Watch == wB)
                        {
                            sawB = true;
                        }
                        else if (pingEv.Watch == wC)
                        {
                            sawUnexpectedC = true;
                        }
                    }

                    if (!sawB)
                    {
                        Thread.Sleep(5);
                    }
                }

                Assert.True(sawB, $"Ping fileB completed ({reason})");
            }

            // Delete fileC, run two full scan passes via fileB ping, then recreate fileC -> emits change event
            File.Delete(fileC);
            WaitPingB("after delete 1");
            WaitPingB("after delete 2");
            while (AssetWatchSystem.PollChanged(watcher, out _))
            {
            }

            AtomicReplaceFile(fileC, "{\"v\":recreated_file_c}"u8.ToArray());
            bool sawRecreatedC = false;
            long recreateDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 5000L) / 1000L;
            while (!sawRecreatedC && Stopwatch.GetTimestamp() < recreateDeadline)
            {
                while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent ev))
                {
                    if (ev.Watch == wC)
                    {
                        sawRecreatedC = true;
                    }
                }

                if (!sawRecreatedC)
                {
                    Thread.Sleep(5);
                }
            }

            Assert.True(sawRecreatedC, "Deleting and recreating watched fileC emits AssetWatchEvent");

            // Drain any residual events before starting the locked-file regression check
            while (AssetWatchSystem.PollChanged(watcher, out _))
            {
            }

            // P1-3: Locked file transient sharing violation produces NO spurious change event
            sawUnexpectedC = false;
            using (var lockStream = new FileStream(fileC, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                WaitPingB("while fileC locked 1");
                WaitPingB("while fileC locked 2");
            }

            WaitPingB("after fileC unlocked");
            bool sawLockedSpuriousC = false;
            while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent ev))
            {
                if (ev.Watch == wC)
                {
                    sawLockedSpuriousC = true;
                }
            }

            Assert.True(!sawUnexpectedC && !sawLockedSpuriousC, "Transient lock on fileC emits no spurious change event");

            // P1-19: Trigger mailbox overflow (eventCapacity == 4)
            Assert.True(AssetWatchSystem.Unwatch(watcher, wC), "Unwatch wC succeeded");
            AssetWatchHandle wDir = AssetWatchSystem.WatchDirectory(watcher, overflowDir, ".json", recursive: false, userTag: 50UL);
            Assert.True(wDir.IsValid, "WatchDirectory for overflow check succeeded");

            for (int f = 0; f < 8; f++)
            {
                File.WriteAllBytes(Path.Combine(overflowDir, $"over_{f}.json"), Encoding.UTF8.GetBytes($"{{\"i\":{f}}}"));
            }

            long overflowDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 5000L) / 1000L;
            while (Volatile.Read(ref watcher->DroppedEventCount) == 0 && Stopwatch.GetTimestamp() < overflowDeadline)
            {
                Thread.Sleep(5);
            }

            Assert.True(Volatile.Read(ref watcher->DroppedEventCount) > 0, "Mailbox overflow incremented DroppedEventCount");

            // P1-1: Concurrent multi-thread Stop() waits until worker exits before any thread returns
            using var gate = new ManualResetEventSlim(false);
            var stopThreads = new Thread[4];
            Exception?[] threadErrors = new Exception?[4];
            int[] runningAfterStop = new int[4];
            int[] completedAfterStop = new int[4];

            for (int t = 0; t < 4; t++)
            {
                int tid = t;
                stopThreads[t] = new Thread(() =>
                {
                    try
                    {
                        gate.Wait();
                        AssetWatchSystem.Stop(watcher);
                        runningAfterStop[tid] = Volatile.Read(ref watcher->Running);
                        completedAfterStop[tid] = Volatile.Read(ref watcher->StopCompleted);
                    }
                    catch (Exception ex)
                    {
                        threadErrors[tid] = ex;
                    }
                });
                stopThreads[t].Start();
            }

            gate.Set();
            for (int t = 0; t < 4; t++)
            {
                stopThreads[t].Join();
                Assert.True(threadErrors[t] == null, $"Concurrent Stop thread {t} threw no exception");
                Assert.Equal(0, runningAfterStop[t], $"Concurrent Stop thread {t} saw Running == 0");
                Assert.Equal(1, completedAfterStop[t], $"Concurrent Stop thread {t} saw StopCompleted == 1 on return");
            }
        }
        finally
        {
            AssetWatchSystem.Stop(watcher);
            LogSystem.Stop(log);
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "AssetWatch regression test zero native leaks");
    }

    private static void TestAssetWatchSkipDirectoriesNoOverflow()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bring_watch_skip_{Guid.NewGuid():N}");
        string assetsDir = Path.Combine(tempDir, "assets");
        string nestedBundlesDir = Path.Combine(assetsDir, "bundles");
        string nestedBuildDir = Path.Combine(assetsDir, "build");
        string binDir = Path.Combine(tempDir, "bin", "Release");
        string objDir = Path.Combine(tempDir, "obj", "Debug");
        string distDir = Path.Combine(tempDir, "dist");
        string nodeModulesDir = Path.Combine(tempDir, "node_modules", "pkg");
        string dotGitDir = Path.Combine(tempDir, ".git", "objects");
        string topBundlesDir = Path.Combine(tempDir, "bundles");
        string topBuildDir = Path.Combine(tempDir, "build");
        string logDir = Path.Combine(tempDir, ".logs");

        Directory.CreateDirectory(nestedBundlesDir);
        Directory.CreateDirectory(nestedBuildDir);
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(objDir);
        Directory.CreateDirectory(distDir);
        Directory.CreateDirectory(nodeModulesDir);
        Directory.CreateDirectory(dotGitDir);
        Directory.CreateDirectory(topBundlesDir);
        Directory.CreateDirectory(topBuildDir);

        EngineAllocators alloc = EngineAllocators.Create(1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        AssetWatchState* watcher = alloc.Persistent.Alloc<AssetWatchState>(1, 64);

        try
        {
            LogSystem.Start(log, ref alloc.Persistent, appName: "AssetWatchSkipTest", minLevel: LogLevel.Warn, directoryOverride: logDir, hookExceptions: false);
            AssetWatchSystem.Start(watcher, ref alloc.Persistent, maxWatches: 8, eventCapacity: 8, pollIntervalMs: 20, debounceMs: 0, log: log);

            const AssetWatchFlags ExpectedFlags = AssetWatchFlags.SkipBuildAndHiddenDirs | AssetWatchFlags.SkipTopLevelBundlesAndBuild;
            AssetWatchHandle dirWatch = AssetWatchSystem.WatchDirectory(
                watcher,
                tempDir,
                extensionFilter: "*",
                recursive: true,
                userTag: 99UL,
                flags: ExpectedFlags);
            Assert.True(dirWatch.IsValid, "WatchDirectory with skip flags returned valid handle");

            // Verify 0-GC TryGetWatchFlags query
            _ = AssetWatchSystem.TryGetWatchFlags(watcher, dirWatch, out _);
            long gcBeforeFlags = GC.GetAllocatedBytesForCurrentThread();
            bool hasFlags = AssetWatchSystem.TryGetWatchFlags(watcher, dirWatch, out AssetWatchFlags queriedFlags);
            long gcFlagsDelta = GC.GetAllocatedBytesForCurrentThread() - gcBeforeFlags;
            Assert.True(hasFlags && queriedFlags == ExpectedFlags, "TryGetWatchFlags returned registered skip flags");
            Assert.Equal(0L, gcFlagsDelta, "TryGetWatchFlags allocates 0 GC bytes");

            // Write 28 files (> 3x eventCapacity=8) into skipped directories; none may enqueue or overflow
            string[] skippedDirs =
            {
                binDir,
                objDir,
                distDir,
                nodeModulesDir,
                dotGitDir,
                topBundlesDir,
                topBuildDir,
            };

            for (int d = 0; d < skippedDirs.Length; d++)
            {
                for (int f = 0; f < 4; f++)
                {
                    File.WriteAllBytes(Path.Combine(skippedDirs[d], $"noise_{d}_{f}.dat"), Encoding.UTF8.GetBytes($"noise-{d}-{f}"));
                }
            }

            // Write 3 valid files including nested assets/bundles/ and assets/build/
            File.WriteAllBytes(Path.Combine(assetsDir, "real.json"), "{\"ok\":true}"u8.ToArray());
            File.WriteAllBytes(Path.Combine(nestedBundlesDir, "nested_bundle.png"), "png1"u8.ToArray());
            File.WriteAllBytes(Path.Combine(nestedBuildDir, "nested_build.png"), "png2"u8.ToArray());

            bool sawReal = false;
            bool sawNestedBundle = false;
            bool sawNestedBuild = false;
            bool sawSkippedEvent = false;
            string skippedEventRel = string.Empty;

            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 5000L) / 1000L;
            while ((!sawReal || !sawNestedBundle || !sawNestedBuild) && Stopwatch.GetTimestamp() < deadline)
            {
                while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent ev))
                {
                    string rel = ev.RelativePath.ToString().Replace('\\', '/');
                    if (rel.Equals("assets/real.json", StringComparison.OrdinalIgnoreCase))
                    {
                        sawReal = true;
                    }
                    else if (rel.Equals("assets/bundles/nested_bundle.png", StringComparison.OrdinalIgnoreCase))
                    {
                        sawNestedBundle = true;
                    }
                    else if (rel.Equals("assets/build/nested_build.png", StringComparison.OrdinalIgnoreCase))
                    {
                        sawNestedBuild = true;
                    }
                    else
                    {
                        sawSkippedEvent = true;
                        skippedEventRel = rel;
                    }
                }

                if (!sawReal || !sawNestedBundle || !sawNestedBuild)
                {
                    Thread.Sleep(10);
                }
            }

            Assert.True(sawReal, "Watched assets/real.json emitted AssetWatchEvent");
            Assert.True(sawNestedBundle, "Nested assets/bundles/nested_bundle.png emitted AssetWatchEvent");
            Assert.True(sawNestedBuild, "Nested assets/build/nested_build.png emitted AssetWatchEvent");
            Assert.True(!sawSkippedEvent, $"No skipped directory emitted an event (unexpected='{skippedEventRel}')");
            Assert.Equal(0L, Volatile.Read(ref watcher->DroppedEventCount), "Skipped directories did not overflow ring buffer (DroppedEventCount == 0)");

            // Verify 0-GC PollChanged
            _ = AssetWatchSystem.PollChanged(watcher, out _);
            long gcBeforePoll = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 64; i++)
            {
                _ = AssetWatchSystem.PollChanged(watcher, out _);
            }

            long gcPollDelta = GC.GetAllocatedBytesForCurrentThread() - gcBeforePoll;
            Assert.Equal(0L, gcPollDelta, "PollChanged after skip-dir scan allocates 0 GC bytes");
        }
        finally
        {
            AssetWatchSystem.Stop(watcher);
            LogSystem.Stop(log);
            alloc.Dispose();
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "AssetWatch skip-dir test zero native leaks");
    }

    // =========================================================================
    // 7. Bring Project Manifest (.bproj) Round-Trip, Discovery & Regressions
    // =========================================================================

    private static void CreateDummyRunnableFile(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(path, "#!/bin/sh\nexit 0\n"u8.ToArray());
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static void AssertProjectsEqual(in BringProjectData expected, in BringProjectData actual, string context)
    {
        Assert.Equal(expected.SchemaVersion, actual.SchemaVersion, $"{context}: SchemaVersion");
        Assert.Equal(expected.Name.ToString(), actual.Name.ToString(), $"{context}: Name");
        Assert.Equal(expected.EngineVersion.ToString(), actual.EngineVersion.ToString(), $"{context}: EngineVersion");
        Assert.Equal(expected.ProjectFile.ToString(), actual.ProjectFile.ToString(), $"{context}: ProjectFile");
        Assert.Equal(expected.GameExe.ToString(), actual.GameExe.ToString(), $"{context}: GameExe");
        Assert.Equal(expected.AssetsDir.ToString(), actual.AssetsDir.ToString(), $"{context}: AssetsDir");
        Assert.Equal(expected.RawAssetsDir.ToString(), actual.RawAssetsDir.ToString(), $"{context}: RawAssetsDir");
        Assert.Equal(expected.StartupScene.ToString(), actual.StartupScene.ToString(), $"{context}: StartupScene");
        Assert.Equal((byte)expected.DefaultWorkspace, (byte)actual.DefaultWorkspace, $"{context}: DefaultWorkspace");
    }

    private static void TestBringProjectFile()
    {
        NativeMemoryTracker.ResetStatsForTest();
        string tempDir = CreateTempDir("bproj");

        try
        {
            // 1. Default struct values & version normalization / tag formatting
            BringProjectData defaults = BringProjectData.Default;
            Assert.Equal(BringProjectData.CurrentSchemaVersion, defaults.SchemaVersion, "Default SchemaVersion == 1");
            Assert.Equal("Untitled", defaults.Name.ToString(), "Default Name == Untitled");
            Assert.Equal(BringProjectSystem.NormalizeEngineVersion(EngineInfo.Version.AsSpan()), defaults.EngineVersion.ToString(), "Default EngineVersion matches EngineInfo.Version");
            Assert.Equal("assets", defaults.AssetsDir.ToString(), "Default AssetsDir == assets");
            Assert.Equal("raw_assets", defaults.RawAssetsDir.ToString(), "Default RawAssetsDir == raw_assets");
            Assert.Equal(string.Empty, defaults.ProjectFile.ToString(), "Default ProjectFile is empty");
            Assert.Equal(string.Empty, defaults.GameExe.ToString(), "Default GameExe is empty");
            Assert.Equal(string.Empty, defaults.StartupScene.ToString(), "Default StartupScene is empty");
            Assert.Equal((byte)BringProjectWorkspace.Level, (byte)defaults.DefaultWorkspace, "Default Workspace == Level");

            Assert.Equal("0.18.0", BringProjectSystem.NormalizeEngineVersion("v0.18.0".AsSpan()), "NormalizeEngineVersion strips lowercase v");
            Assert.Equal("0.18.0", BringProjectSystem.NormalizeEngineVersion("0.18.0".AsSpan()), "NormalizeEngineVersion keeps bare semver");
            Assert.Equal("1.2.3", BringProjectSystem.NormalizeEngineVersion(" V1.2.3 ".AsSpan()), "NormalizeEngineVersion trims & strips uppercase V");
            Assert.Equal(string.Empty, BringProjectSystem.NormalizeEngineVersion("   ".AsSpan()), "NormalizeEngineVersion whitespace -> empty");
            Assert.Equal(string.Empty, BringProjectSystem.NormalizeEngineVersion("v".AsSpan()), "NormalizeEngineVersion lone v -> empty");

            Assert.Equal("v0.18.0", BringProjectSystem.FormatReleaseTag("v0.18.0".AsSpan()), "FormatReleaseTag normalizes v0.18.0");
            Assert.Equal("v0.18.0", BringProjectSystem.FormatReleaseTag("0.18.0".AsSpan()), "FormatReleaseTag adds v to 0.18.0");
            Assert.Equal("v1.2.3", BringProjectSystem.FormatReleaseTag(" V1.2.3 ".AsSpan()), "FormatReleaseTag normalizes ' V1.2.3 '");
            Assert.Equal("v0.18.0-rc.1+build.4", BringProjectSystem.FormatReleaseTag("0.18.0-rc.1+build.4".AsSpan()), "FormatReleaseTag allows prerelease/build metadata");
            Assert.Equal(string.Empty, BringProjectSystem.FormatReleaseTag("  ".AsSpan()), "FormatReleaseTag blank -> empty");

            Assert.True(BringProjectSystem.IsValidEngineVersion("0.18.0".AsSpan()), "IsValidEngineVersion accepts 0.18.0");
            Assert.True(BringProjectSystem.IsValidEngineVersion("0.18.0-rc.1+build_4".AsSpan()), "IsValidEngineVersion accepts [0-9A-Za-z._+-]");
            string[] unsafeVersions = { "../0.18.0", "0.18.0/evil", "0.18 0", "..", ".hidden", "0.18..0", "0.18\\evil" };
            for (int v = 0; v < unsafeVersions.Length; v++)
            {
                string badVer = unsafeVersions[v];
                Assert.True(!BringProjectSystem.IsValidEngineVersion(badVer.AsSpan()), $"IsValidEngineVersion rejects '{badVer}'");
                Assert.Equal(string.Empty, BringProjectSystem.FormatReleaseTag(badVer.AsSpan()), $"FormatReleaseTag returns empty for unsafe '{badVer}'");
                string badJson = $"{{\"schema_version\":1,\"name\":\"BadVer\",\"engine_version\":\"{badVer.Replace("\\", "\\\\")}\"}}";
                Assert.True(
                    !BringProjectSystem.TryLoadFromBytes(Encoding.UTF8.GetBytes(badJson), out _, out string badVerErr) && !string.IsNullOrEmpty(badVerErr),
                    $"TryLoadFromBytes rejects unsafe engine_version '{badVer}'");
            }

            // 2. JSON round-trip (serialize -> load -> compare every active field; deprecated dir keys omitted)
            BringProjectData expected = new BringProjectData
            {
                SchemaVersion = 1,
                Name = FixedString64.From("Skyline Tactics"),
                EngineVersion = FixedString64.From("0.18.0"),
                ProjectFile = FixedString256.From("src/SkylineTactics.csproj"),
                GameExe = FixedString256.From("dist/SkylineTactics.exe"),
                AssetsDir = FixedString256.From("assets"),
                RawAssetsDir = FixedString256.From("raw_assets"),
                StartupScene = FixedString256.From("assets/scenes/mission_01.blevel.json"),
                DefaultWorkspace = BringProjectWorkspace.Ui,
            };

            byte[] serialized = BringProjectSystem.SerializeToUtf8(in expected);
            Assert.True(serialized.Length > 0, "SerializeToUtf8 produced non-empty bytes");
            Assert.True(!(serialized.Length >= 3 && serialized[0] == 0xEF && serialized[1] == 0xBB && serialized[2] == 0xBF), "SerializeToUtf8 writes UTF-8 without BOM");
            string serializedText = Encoding.UTF8.GetString(serialized);
            Assert.True(!serializedText.Contains("\"assets_dir\"", StringComparison.Ordinal), "SerializeToUtf8 omits deprecated assets_dir");
            Assert.True(!serializedText.Contains("\"raw_assets_dir\"", StringComparison.Ordinal), "SerializeToUtf8 omits deprecated raw_assets_dir");
            Assert.True(BringProjectSystem.TryLoadFromBytes(serialized, out BringProjectData roundTripped, out string rtErr), $"TryLoadFromBytes round-trip succeeded ({rtErr})");
            AssertProjectsEqual(in expected, in roundTripped, "Bytes round-trip");

            // Deprecated AssetsDir/RawAssetsDir populated in memory are still omitted on serialize and reload to canonical defaults
            BringProjectData customDirProj = expected;
            customDirProj.AssetsDir = FixedString256.From("content/assets");
            customDirProj.RawAssetsDir = FixedString256.From("content/raw_assets");
            byte[] customDirBytes = BringProjectSystem.SerializeToUtf8(in customDirProj);
            string customDirText = Encoding.UTF8.GetString(customDirBytes);
            Assert.True(!customDirText.Contains("\"assets_dir\"", StringComparison.Ordinal), "SerializeToUtf8 omits custom AssetsDir");
            Assert.True(!customDirText.Contains("\"raw_assets_dir\"", StringComparison.Ordinal), "SerializeToUtf8 omits custom RawAssetsDir");
            Assert.True(BringProjectSystem.TryLoadFromBytes(customDirBytes, out BringProjectData customDirReloaded, out string customDirErr), $"Custom-dir omitted reload succeeded ({customDirErr})");
            Assert.Equal("assets", customDirReloaded.AssetsDir.ToString(), "Reloaded omitted assets_dir defaults to assets");
            Assert.Equal("raw_assets", customDirReloaded.RawAssetsDir.ToString(), "Reloaded omitted raw_assets_dir defaults to raw_assets");

            // Legacy v1 manifests containing assets_dir/raw_assets_dir still load cleanly for backwards compatibility,
            // and re-serializing them omits both deprecated keys.
            string legacyV1Json =
                "{\n" +
                "  \"schema_version\": 1,\n" +
                "  \"name\": \"Legacy V1 Game\",\n" +
                "  \"engine_version\": \"0.18.0\",\n" +
                "  \"project_file\": \"Legacy.csproj\",\n" +
                "  \"assets_dir\": \"Assets\",\n" +
                "  \"raw_assets_dir\": \"source_art\",\n" +
                "  \"startup_scene\": \"assets/scenes/arena.blevel.json\",\n" +
                "  \"default_workspace\": \"level\"\n" +
                "}\n";
            string legacyV1Path = Path.Combine(tempDir, "LegacyV1.bproj");
            File.WriteAllText(legacyV1Path, legacyV1Json, new UTF8Encoding(false));
            Assert.True(BringProjectSystem.TryLoadFromFile(legacyV1Path, out BringProjectData legacyLoaded, out string legacyErr), $"Legacy v1 .bproj loads cleanly ({legacyErr})");
            Assert.Equal("Legacy V1 Game", legacyLoaded.Name.ToString(), "Legacy v1 Name preserved");
            Assert.Equal("Assets", legacyLoaded.AssetsDir.ToString(), "Legacy v1 AssetsDir tolerated on read");
            Assert.Equal("source_art", legacyLoaded.RawAssetsDir.ToString(), "Legacy v1 RawAssetsDir tolerated on read");
            Assert.Equal("assets/scenes/arena.blevel.json", legacyLoaded.StartupScene.ToString(), "Legacy v1 StartupScene preserved");
            string reserializedLegacy = Encoding.UTF8.GetString(BringProjectSystem.SerializeToUtf8(in legacyLoaded));
            Assert.True(!reserializedLegacy.Contains("\"assets_dir\"", StringComparison.Ordinal), "Re-serialized legacy v1 omits assets_dir");
            Assert.True(!reserializedLegacy.Contains("\"raw_assets_dir\"", StringComparison.Ordinal), "Re-serialized legacy v1 omits raw_assets_dir");

            // Also verify Vfx workspace round-trip & v-prefix normalization on serialize
            BringProjectData vfxProj = expected;
            vfxProj.EngineVersion = FixedString64.From("V2.4.1");
            vfxProj.DefaultWorkspace = BringProjectWorkspace.Vfx;
            byte[] vfxBytes = BringProjectSystem.SerializeToUtf8(in vfxProj);
            Assert.True(BringProjectSystem.TryLoadFromBytes(vfxBytes, out BringProjectData vfxLoaded, out string vfxErr), $"VFX workspace round-trip succeeded ({vfxErr})");
            Assert.Equal("2.4.1", vfxLoaded.EngineVersion.ToString(), "EngineVersion normalized on serialize/load");
            Assert.Equal((byte)BringProjectWorkspace.Vfx, (byte)vfxLoaded.DefaultWorkspace, "Vfx workspace preserved");

            // 3. UTF-8 BOM tolerance + comments + trailing commas + unknown future fields ignored
            string richJson =
                "{\n" +
                "  // leading comment\n" +
                "  \"schema_version\": 1,\n" +
                "  \"name\": \"  Future Game  \",\n" +
                "  /* block comment */\n" +
                "  \"engine_version\": \" v0.18.5 \",\n" +
                "  \"default_workspace\": \"VFX\",\n" +
                "  \"future_nested\": { \"enabled\": true, \"weights\": [1, 2, 3] },\n" +
                "  \"future_flag\": 42,\n" +
                "}\n";
            byte[] richBody = Encoding.UTF8.GetBytes(richJson);
            byte[] richWithBom = new byte[3 + richBody.Length];
            richWithBom[0] = 0xEF;
            richWithBom[1] = 0xBB;
            richWithBom[2] = 0xBF;
            Buffer.BlockCopy(richBody, 0, richWithBom, 3, richBody.Length);

            Assert.True(BringProjectSystem.TryLoadFromBytes(richWithBom, out BringProjectData richLoaded, out string richErr), $"BOM + comments + trailing comma + unknown fields parsed ({richErr})");
            Assert.Equal("Future Game", richLoaded.Name.ToString(), "BOM JSON trimmed name");
            Assert.Equal("0.18.5", richLoaded.EngineVersion.ToString(), "BOM JSON normalized engine_version");
            Assert.Equal((byte)BringProjectWorkspace.Vfx, (byte)richLoaded.DefaultWorkspace, "BOM JSON case-insensitive workspace");
            Assert.Equal("assets", richLoaded.AssetsDir.ToString(), "Omitted assets_dir falls back to default");
            Assert.Equal("raw_assets", richLoaded.RawAssetsDir.ToString(), "Omitted raw_assets_dir falls back to default");

            // 4. Error handling
            Assert.True(!BringProjectSystem.TryLoadFromBytes(ReadOnlySpan<byte>.Empty, out _, out string errEmpty) && !string.IsNullOrEmpty(errEmpty), "Empty bytes rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{bad json"u8, out _, out string errBad) && !string.IsNullOrEmpty(errBad), "Malformed JSON rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("[1, 2, 3]"u8, out _, out string errArray) && !string.IsNullOrEmpty(errArray), "Non-object array JSON rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("\"hello\""u8, out _, out string errScalar) && !string.IsNullOrEmpty(errScalar), "Non-object string JSON rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"name\":\"Ok\"}{}"u8, out _, out string errTrail) && !string.IsNullOrEmpty(errTrail), "Trailing token rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"schema_version\":0,\"name\":\"ZeroVer\"}"u8, out _, out string errZeroVer) && !string.IsNullOrEmpty(errZeroVer), "schema_version == 0 rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"schema_version\":-3,\"name\":\"NegVer\"}"u8, out _, out string errNegVer) && !string.IsNullOrEmpty(errNegVer), "schema_version < 0 rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1}"u8, out _, out string errMissingName) && !string.IsNullOrEmpty(errMissingName), "Missing name rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1,\"name\":\"\"}"u8, out _, out string errEmptyName) && !string.IsNullOrEmpty(errEmptyName), "Empty name rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1,\"name\":\"   \"}"u8, out _, out string errWsName) && !string.IsNullOrEmpty(errWsName), "Whitespace name rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1,\"name\":null}"u8, out _, out string errNullName) && !string.IsNullOrEmpty(errNullName), "Null name rejected");
            Assert.True(!BringProjectSystem.TryLoadFromBytes("{\"schema_version\":1,\"name\":\"Ok\",\"default_workspace\":\"bogus\"}"u8, out _, out string errBadWs) && !string.IsNullOrEmpty(errBadWs), "Invalid default_workspace rejected");
            Assert.True(!BringProjectSystem.TryLoadFromFile(Path.Combine(tempDir, "does_not_exist.bproj"), out _, out string errMissingFile) && !string.IsNullOrEmpty(errMissingFile), "Nonexistent file rejected");
            Assert.True(!BringProjectSystem.TryLoadFromFile(string.Empty, out _, out string errEmptyPath) && !string.IsNullOrEmpty(errEmptyPath), "Empty file path rejected");

            // 5. TryFindInDirectory (none, single, multiple deterministic alphabetical pick)
            string emptyDir = Path.Combine(tempDir, "empty_proj");
            Directory.CreateDirectory(emptyDir);
            Assert.True(!BringProjectSystem.TryFindInDirectory(emptyDir, out string nonePath, out _, out string noneErr), "TryFindInDirectory returns false when no .bproj exists");
            Assert.Equal(string.Empty, nonePath, "TryFindInDirectory sets empty bprojPath when none found");
            Assert.True(!string.IsNullOrEmpty(noneErr), "TryFindInDirectory sets clear error when none found");

            string singleDir = Path.Combine(tempDir, "single_proj");
            Directory.CreateDirectory(singleDir);
            string singleFile = Path.Combine(singleDir, "Solo.bproj");
            BringProjectData soloData = BringProjectData.Default;
            soloData.Name = FixedString64.From("Solo Game");
            BringProjectSystem.SaveToFile(singleFile, in soloData);
            Assert.True(BringProjectSystem.TryFindInDirectory(singleDir, out string foundSoloPath, out BringProjectData foundSoloData, out string soloErr), $"TryFindInDirectory finds single .bproj ({soloErr})");
            Assert.Equal(Path.GetFullPath(singleFile), foundSoloPath, "TryFindInDirectory returned exact single .bproj path");
            Assert.Equal("Solo Game", foundSoloData.Name.ToString(), "TryFindInDirectory loaded single .bproj data");

            string multiDir = Path.Combine(tempDir, "multi_proj");
            Directory.CreateDirectory(multiDir);
            BringProjectData zetaData = BringProjectData.Default;
            zetaData.Name = FixedString64.From("Zeta");
            BringProjectData alphaData = BringProjectData.Default;
            alphaData.Name = FixedString64.From("Alpha");
            BringProjectData betaData = BringProjectData.Default;
            betaData.Name = FixedString64.From("Beta");
            BringProjectSystem.SaveToFile(Path.Combine(multiDir, "zeta.bproj"), in zetaData);
            BringProjectSystem.SaveToFile(Path.Combine(multiDir, "Alpha.bproj"), in alphaData);
            BringProjectSystem.SaveToFile(Path.Combine(multiDir, "beta.bproj"), in betaData);
            Assert.True(BringProjectSystem.TryFindInDirectory(multiDir, out string multiPath, out BringProjectData multiData, out string multiErr), $"TryFindInDirectory deterministic pick ({multiErr})");
            Assert.Equal(Path.GetFullPath(Path.Combine(multiDir, "Alpha.bproj")), multiPath, "TryFindInDirectory picks Alpha.bproj deterministically");
            Assert.Equal("Alpha", multiData.Name.ToString(), "TryFindInDirectory loaded Alpha.bproj");

            string corruptDir = Path.Combine(tempDir, "corrupt_proj");
            Directory.CreateDirectory(corruptDir);
            string corruptFile = Path.Combine(corruptDir, "Broken.bproj");
            File.WriteAllText(corruptFile, "{not valid json");
            Assert.True(!BringProjectSystem.TryFindInDirectory(corruptDir, out string corruptPath, out _, out string corruptErr), "TryFindInDirectory returns false on corrupt .bproj");
            Assert.Equal(Path.GetFullPath(corruptFile), corruptPath, "TryFindInDirectory reports discovered corrupt .bproj path");
            Assert.True(!string.IsNullOrEmpty(corruptErr), "TryFindInDirectory reports non-empty error on corrupt .bproj");

            // 6. TryResolveProjectPath, TryDetectGameExecutable & TryDetectGameCsproj
            string detectDir = Path.Combine(tempDir, "detect_proj");
            Directory.CreateDirectory(detectDir);
            Assert.True(BringProjectSystem.TryResolveProjectPath(detectDir, "assets\\levels/a.blevel.json".AsSpan(), out string resolvedCross), "TryResolveProjectPath resolves cross-OS relative path");
            Assert.Equal(Path.GetFullPath(Path.Combine(detectDir, "assets", "levels", "a.blevel.json")), resolvedCross, "TryResolveProjectPath normalized path matches");
            Assert.True(!BringProjectSystem.TryResolveProjectPath(detectDir, ReadOnlySpan<char>.Empty, out _), "TryResolveProjectPath rejects empty path");
            Assert.True(!BringProjectSystem.TryResolveProjectPath(detectDir, "bad\0path".AsSpan(), out _), "TryResolveProjectPath rejects NUL char");

            string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
            string explicitExeRel = $"custom_bin/ExplicitGame{exeExt}";
            string explicitExeFull = Path.Combine(detectDir, "custom_bin", $"ExplicitGame{exeExt}");
            CreateDummyRunnableFile(explicitExeFull);

            BringProjectData detectData = BringProjectData.Default;
            detectData.Name = FixedString64.From("Star Runner");
            detectData.ProjectFile = FixedString256.From("src/StarRunner.csproj");
            detectData.GameExe = FixedString256.From(explicitExeRel);

            Assert.True(BringProjectSystem.TryDetectGameExecutable(detectDir, in detectData, out string foundExplicitExe), "TryDetectGameExecutable returns explicit game_exe when present");
            Assert.Equal(Path.GetFullPath(explicitExeFull), foundExplicitExe, "Explicit game_exe matched");
            Assert.True(BringProjectSystem.IsPlatformRunnableFile(explicitExeFull), "IsPlatformRunnableFile accepts current-OS executable");

            // Foreign-OS binary in explicit game_exe must be rejected by IsPlatformRunnableFile and skipped by TryDetectGameExecutable
            string foreignExeExt = OperatingSystem.IsWindows() ? string.Empty : ".exe";
            string foreignExplicitRel = $"custom_bin/ForeignGame{foreignExeExt}";
            string foreignExplicitFull = Path.Combine(detectDir, "custom_bin", $"ForeignGame{foreignExeExt}");
            CreateDummyRunnableFile(foreignExplicitFull);
            Assert.True(!BringProjectSystem.IsPlatformRunnableFile(foreignExplicitFull), "IsPlatformRunnableFile rejects foreign-OS executable");
            detectData.GameExe = FixedString256.From(foreignExplicitRel);
            Assert.True(!BringProjectSystem.TryDetectGameExecutable(detectDir, in detectData, out _), "TryDetectGameExecutable skips foreign-OS explicit game_exe when dist/ is absent");

            // Clear explicit game_exe -> dist/ auto-detection skipping Bring tools and non-runnables
            detectData.GameExe = default;
            string distDir = Path.Combine(detectDir, "dist");
            Directory.CreateDirectory(distDir);
            CreateDummyRunnableFile(Path.Combine(distDir, $"BringEditor{exeExt}"));
            CreateDummyRunnableFile(Path.Combine(distDir, $"BringPacker{exeExt}"));
            CreateDummyRunnableFile(Path.Combine(distDir, $"BringRig2D{exeExt}"));
            CreateDummyRunnableFile(Path.Combine(distDir, $"SimTests{exeExt}"));
            CreateDummyRunnableFile(Path.Combine(distDir, $"createdump{exeExt}"));
            File.WriteAllBytes(Path.Combine(distDir, "engine.dll"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(distDir, "notes.txt"), "hello"u8.ToArray());
            if (!OperatingSystem.IsWindows())
            {
                // Non-executable file on Unix must be skipped
                File.WriteAllBytes(Path.Combine(distDir, "NotExecutable"), new byte[] { 1, 2, 3 });
            }

            // Foreign-OS RID subdirectory must NOT be scanned by TryDetectGameExecutable
            string foreignRidSubdir = OperatingSystem.IsWindows() ? "linux-x64" : (OperatingSystem.IsMacOS() ? "linux-x64" : "osx-arm64");
            CreateDummyRunnableFile(Path.Combine(distDir, foreignRidSubdir, $"StarRunner{exeExt}"));

            Assert.True(!BringProjectSystem.TryDetectGameExecutable(detectDir, in detectData, out _), "Tool binaries, non-runnable files, and foreign-OS RID subdirs in dist/ are skipped");

            // Foreign-OS explicit game_exe falls through cleanly to current-OS dist/ binary
            string unrelatedBin = Path.Combine(distDir, $"AlphaOther{exeExt}");
            CreateDummyRunnableFile(unrelatedBin);
            detectData.GameExe = FixedString256.From(foreignExplicitRel);
            Assert.True(BringProjectSystem.TryDetectGameExecutable(detectDir, in detectData, out string fellThroughExe), "Foreign-OS explicit game_exe falls through to dist/");
            Assert.Equal(Path.GetFullPath(unrelatedBin), fellThroughExe, "Fallthrough selected runnable dist/ binary");
            detectData.GameExe = default;

            // Place expected binary in current-OS dist/<rid>/ -> expected stem wins over unrelated binary in dist/
            string ridSubdir = OperatingSystem.IsWindows() ? "win-x64" : (OperatingSystem.IsMacOS() ? "osx-arm64" : "linux-x64");
            string expectedBin = Path.Combine(distDir, ridSubdir, $"StarRunner{exeExt}");
            CreateDummyRunnableFile(expectedBin);

            Assert.True(BringProjectSystem.TryDetectGameExecutable(detectDir, in detectData, out string detectedMatchedExe), "TryDetectGameExecutable prefers expected stem in dist/<rid>");
            Assert.Equal(Path.GetFullPath(expectedBin), detectedMatchedExe, "Expected StarRunner binary chosen over unrelated binary");

            // Remove expected binary -> falls back to first runnable binary in dist/
            File.Delete(expectedBin);
            Assert.True(BringProjectSystem.TryDetectGameExecutable(detectDir, in detectData, out string detectedFallbackExe), "TryDetectGameExecutable falls back to first runnable binary in dist/");
            Assert.Equal(Path.GetFullPath(unrelatedBin), detectedFallbackExe, "Fallback runnable binary matched");

            // WS9-04: Fallback scan under bin/Release/net10.0/<current-os-rid>/publish (and skipping .exe on non-Windows)
            string pubOnlyDir = Path.Combine(tempDir, "publish_fallback_proj");
            Directory.CreateDirectory(pubOnlyDir);
            string pubRidDir = Path.Combine(pubOnlyDir, "bin", "Release", "net10.0", ridSubdir, "publish");
            string pubExpectedBin = Path.Combine(pubRidDir, $"StarRunner{exeExt}");
            CreateDummyRunnableFile(pubExpectedBin);
            if (!OperatingSystem.IsWindows())
            {
                // Foreign Windows .exe inside publish dir must be ignored on Linux/macOS
                CreateDummyRunnableFile(Path.Combine(pubRidDir, "StarRunner.exe"));
            }

            Assert.True(BringProjectSystem.TryDetectGameExecutable(pubOnlyDir, in detectData, out string detectedPublishExe), "WS9-04: TryDetectGameExecutable finds bin/Release/net10.0/<rid>/publish fallback");
            Assert.Equal(Path.GetFullPath(pubExpectedBin), detectedPublishExe, "WS9-04: Exact OS-runnable publish binary selected");

            // dist/ retains precedence over bin/Release/net10.0/<rid>/publish when both exist
            string distPreferredBin = Path.Combine(pubOnlyDir, "dist", $"StarRunner{exeExt}");
            CreateDummyRunnableFile(distPreferredBin);
            Assert.True(BringProjectSystem.TryDetectGameExecutable(pubOnlyDir, in detectData, out string detectedDistWin), "WS9-04: dist/ takes precedence over bin/Release/.../publish");
            Assert.Equal(Path.GetFullPath(distPreferredBin), detectedDistWin, "WS9-04: dist/ binary won precedence");

            // TryDetectGameCsproj: explicit project_file first, then src/*.csproj & src/*/*.csproj skipping engine/tool projects
            string srcDir = Path.Combine(detectDir, "src");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "BringEngine.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(srcDir, "SimTests.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(srcDir, "BringEditor.csproj"), "<Project />");
            string explicitCsproj = Path.Combine(srcDir, "StarRunner.csproj");
            File.WriteAllText(explicitCsproj, "<Project />");

            Assert.True(BringProjectSystem.TryDetectGameCsproj(detectDir, in detectData, out string foundExplicitProj), "TryDetectGameCsproj returns explicit project_file");
            Assert.Equal(Path.GetFullPath(explicitCsproj), foundExplicitProj, "Explicit project_file matched");

            detectData.ProjectFile = default;
            Assert.True(BringProjectSystem.TryDetectGameCsproj(detectDir, in detectData, out string foundScannedProj), "TryDetectGameCsproj scans src/*.csproj skipping BringEngine/SimTests/BringEditor");
            Assert.Equal(Path.GetFullPath(explicitCsproj), foundScannedProj, "Scanned src/*.csproj matched");

            File.Delete(explicitCsproj);
            string nestedCsproj = Path.Combine(srcDir, "MyNestedGame", "MyNestedGame.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(nestedCsproj)!);
            File.WriteAllText(nestedCsproj, "<Project />");
            Assert.True(BringProjectSystem.TryDetectGameCsproj(detectDir, in detectData, out string foundNestedProj), "TryDetectGameCsproj scans src/*/*.csproj");
            Assert.Equal(Path.GetFullPath(nestedCsproj), foundNestedProj, "Scanned src/*/*.csproj matched");

            // 7. Atomic SaveToFile overwrite leaves zero leftover .tmp files
            string atomicDir = Path.Combine(tempDir, "atomic_save");
            Directory.CreateDirectory(atomicDir);
            string atomicPath = Path.Combine(atomicDir, "OverwriteTest.bproj");
            BringProjectSystem.SaveToFile(atomicPath, in expected);

            BringProjectData updated = expected;
            updated.Name = FixedString64.From("Skyline Tactics v2");
            updated.EngineVersion = FixedString64.From("0.19.0");
            updated.DefaultWorkspace = BringProjectWorkspace.Level;
            BringProjectSystem.SaveToFile(atomicPath, in updated);

            Assert.True(BringProjectSystem.TryLoadFromFile(atomicPath, out BringProjectData reloadedUpdated, out string updErr), $"Atomic overwrite reload succeeded ({updErr})");
            AssertProjectsEqual(in updated, in reloadedUpdated, "Atomic overwrite round-trip");

            string[] leftoverTmps = Directory.GetFiles(atomicDir, "*.tmp", SearchOption.AllDirectories);
            Assert.Equal(0, leftoverTmps.Length, "Atomic SaveToFile left 0 .tmp files behind");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "BringProjectFile test zero native leaks");
    }

    private static void TestLevelDataLegacySortingCompatibility()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var levelArena = LinearArena.Create(512 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 32);
        var bundleId = BundleId.Create(77, 1);

        try
        {
            TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("legacy_sprite_tex"));
            SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("legacy_font"));

            // Compile and register a minimal "hero_rig" asset so Rig2D instantiation is fully exercised
            const string MinimalRigJson = """
            {
              "name": "hero_rig",
              "pixelsPerUnit": 100,
              "bones": [
                { "name": "root", "x": 0, "y": 0 }
              ],
              "slots": [],
              "skins": { "default": {} }
            }
            """;
            byte[] heroBrig = Rig2DCompiler.CompileFromJsonBytes(Encoding.UTF8.GetBytes(MinimalRigJson));
            Rig2DAssetHandle heroRigH = Rig2DLoader.LoadFromMemory(heroBrig, ref bundleArena, ref world.Rigs, bundleId, StringId.Hash("hero_rig"));
            Assert.True(heroRigH.IsValid, "Minimal hero_rig compiled and registered for legacy level test");

            // Legacy .blevel.json containing removed "sortingLayer" and "orderInLayer" keys (numbers, null, strings,
            // nested objects, arrays, booleans) across world (layer 0) and HUD/overlay (layer 31) objects
            const string LegacyLevelJson = """
            {
              "schemaVersion": 1,
              "name": "legacy_arena",
              "lookPresetPath": "assets/looks/default.look.json",
              "objects": [
                {
                  "name": "legacy_sprite",
                  "parentIndex": -1,
                  "kind": "Sprite",
                  "position": [1.5, 2.0, -0.25],
                  "rotationEulerDeg": [0, 0, 0],
                  "scale": [1, 1, 1],
                  "assetName": "legacy_sprite_tex",
                  "color": [1, 0.5, 0.25, 1],
                  "layerMask": 1,
                  "sortingLayer": 4,
                  "orderInLayer": 12,
                  "visible": true,
                  "spriteSize": [2.5, 3.0],
                  "spritePivot": [0.5, 0.0],
                  "spriteBlend": "AlphaBlend"
                },
                {
                  "name": "legacy_rig",
                  "parentIndex": -1,
                  "kind": "Rig2D",
                  "position": [-2.0, 0.0, 0.5],
                  "assetName": "hero_rig",
                  "secondaryAssetName": "idle",
                  "layerMask": 1,
                  "sortingLayer": -3,
                  "orderInLayer": 9,
                  "visible": true
                },
                {
                  "name": "legacy_text",
                  "parentIndex": -1,
                  "kind": "Text",
                  "position": [0.0, 3.5, 1.0],
                  "assetName": "legacy_font",
                  "textContent": "Legacy World Label",
                  "layerMask": 1,
                  "sortingLayer": 1,
                  "orderInLayer": 7,
                  "visible": true,
                  "textScale": 0.035
                },
                {
                  "name": "legacy_tilemap",
                  "parentIndex": -1,
                  "kind": "Tilemap",
                  "position": [0.0, 0.0, -2.0],
                  "assetName": "assets/tilemaps/stage.ldtk",
                  "layerMask": 1,
                  "sortingLayer": -10,
                  "orderInLayer": -1,
                  "visible": true,
                  "tilemapPixelsPerUnit": 32.0,
                  "tilemapLevelIndex": 1
                },
                {
                  "name": "legacy_hud_sprite",
                  "parentIndex": -1,
                  "kind": "Sprite",
                  "position": [32.0, 48.0, 0.0],
                  "assetName": "legacy_sprite_tex",
                  "layerMask": 2147483648,
                  "sortingLayer": null,
                  "orderInLayer": { "legacy": [1, 2] },
                  "visible": true,
                  "spriteSize": [64.0, 32.0]
                },
                {
                  "name": "legacy_hud_rig",
                  "parentIndex": -1,
                  "kind": "Rig2D",
                  "position": [128.0, 64.0, 0.0],
                  "assetName": "hero_rig",
                  "layerMask": 2147483648,
                  "sortingLayer": "bg",
                  "orderInLayer": [3, 4],
                  "visible": true
                },
                {
                  "name": "legacy_hud_text",
                  "parentIndex": -1,
                  "kind": "Text",
                  "position": [16.0, 16.0, 0.0],
                  "assetName": "legacy_font",
                  "textContent": "Legacy HUD Label",
                  "layerMask": 2147483648,
                  "sortingLayer": true,
                  "orderInLayer": null,
                  "visible": true,
                  "textScale": 0.5
                }
              ],
              "colliders": [],
              "markers": []
            }
            """;

            byte[] legacyBytes = Encoding.UTF8.GetBytes(LegacyLevelJson);
            Assert.True(
                LevelDataSystem.TryLoadFromBytes(legacyBytes, ref levelArena, out LevelAssetData loaded, out string loadErr),
                $"Legacy .blevel.json with sortingLayer/orderInLayer loaded cleanly ({loadErr})");
            Assert.Equal(7, loaded.ObjectCount, "All 7 legacy level objects loaded");

            // Verify trailing fields after sortingLayer/orderInLayer (including non-numeric tokens) parsed intact
            Assert.Equal("legacy_sprite", loaded.Objects[0].Name.ToString(), "Sprite name preserved");
            AssertVec3Near(new Vec3(1.5f, 2.0f, -0.25f), loaded.Objects[0].Position, 1e-4f, "Sprite position preserved");
            Assert.Equal((byte)1, loaded.Objects[0].Visible, "Sprite visible flag after legacy keys preserved");
            AssertVec2Near(new Vec2(2.5f, 3.0f), loaded.Objects[0].SpriteSize, 1e-4f, "SpriteSize after legacy keys preserved");
            AssertVec2Near(new Vec2(0.5f, 0.0f), loaded.Objects[0].SpritePivot, 1e-4f, "SpritePivot after legacy keys preserved");

            Assert.Equal("legacy_rig", loaded.Objects[1].Name.ToString(), "Rig2D name preserved");
            Assert.Equal("idle", loaded.Objects[1].SecondaryAssetName.ToString(), "Rig2D secondary asset preserved");
            Assert.Equal((byte)1, loaded.Objects[1].Visible, "Rig2D visible flag preserved");

            Assert.Equal("Legacy World Label", loaded.Objects[2].TextContent.ToString(), "Text content preserved");
            Assert.Near(0.035f, loaded.Objects[2].TextScale, 1e-4f, "TextScale after legacy keys preserved");

            Assert.Near(32.0f, loaded.Objects[3].TilemapPixelsPerUnit, 1e-4f, "TilemapPixelsPerUnit after legacy keys preserved");
            Assert.Equal(1, loaded.Objects[3].TilemapLevelIndex, "TilemapLevelIndex after legacy keys preserved");

            Assert.Equal(1u << 31, loaded.Objects[4].LayerMask, "HUD sprite layer-31 mask preserved");
            Assert.Equal((byte)1, loaded.Objects[4].Visible, "HUD sprite visible flag after null/object legacy keys preserved");
            AssertVec2Near(new Vec2(64.0f, 32.0f), loaded.Objects[4].SpriteSize, 1e-4f, "HUD sprite size after null/object legacy keys preserved");

            Assert.Equal(1u << 31, loaded.Objects[5].LayerMask, "HUD rig layer-31 mask preserved");
            Assert.Equal((byte)1, loaded.Objects[5].Visible, "HUD rig visible flag after string/array legacy keys preserved");

            Assert.Equal(1u << 31, loaded.Objects[6].LayerMask, "HUD text layer-31 mask preserved");
            Assert.Equal("Legacy HUD Label", loaded.Objects[6].TextContent.ToString(), "HUD text content preserved");
            Assert.Near(0.5f, loaded.Objects[6].TextScale, 1e-4f, "HUD text scale after bool/null legacy keys preserved");

            // Re-serialize and verify "sortingLayer" and "orderInLayer" are omitted completely
            byte[] cleanIndented = LevelDataSystem.SerializeToUtf8(in loaded, indented: true);
            string cleanIndentedJson = Encoding.UTF8.GetString(cleanIndented);
            Assert.True(!cleanIndentedJson.Contains("\"sortingLayer\"", StringComparison.Ordinal), "Re-serialized indented JSON omits sortingLayer");
            Assert.True(!cleanIndentedJson.Contains("\"orderInLayer\"", StringComparison.Ordinal), "Re-serialized indented JSON omits orderInLayer");

            byte[] cleanCompact = LevelDataSystem.SerializeToUtf8(in loaded, indented: false);
            string cleanCompactJson = Encoding.UTF8.GetString(cleanCompact);
            Assert.True(!cleanCompactJson.Contains("\"sortingLayer\"", StringComparison.Ordinal), "Re-serialized compact JSON omits sortingLayer");
            Assert.True(!cleanCompactJson.Contains("\"orderInLayer\"", StringComparison.Ordinal), "Re-serialized compact JSON omits orderInLayer");

            Assert.True(
                LevelDataSystem.TryLoadFromBytes(cleanIndented, ref levelArena, out LevelAssetData reloaded, out string reloadErr),
                $"Clean re-serialized level loaded ({reloadErr})");
            AssertLevelsEqual(in loaded, in reloaded, "Legacy-to-clean round-trip");

            // Instantiate visuals and confirm world (DepthTest=1) vs layer-31 HUD (DepthTest=0) across Sprite, Rig2D, and Text
            SceneId sc = SceneId.Create(77, 1);
            SceneLighting lighting = SceneLighting.Default;
            LevelInstanceSummary summary = LevelDataSystem.InstantiateVisuals(ref world, in reloaded, sc, ref lighting, ref alloc.Scratch);
            Assert.Equal(2, summary.SpawnedSprites, "Both world and layer-31 sprites instantiated");
            Assert.Equal(2, summary.SpawnedRigs, "Both world and layer-31 Rig2D instances instantiated");
            Assert.Equal(2, summary.SpawnedTexts, "Both world and layer-31 texts instantiated");

            Assert.Equal(2, world.RenderComponents.SpriteCount, "2 live sprites spawned");
            Assert.Equal((byte)1, world.RenderComponents.Sprites[0].DepthTest, "World level sprite has DepthTest=1");
            Assert.Equal((short)0, world.RenderComponents.Sprites[0].OverlayOrder, "World level sprite has default OverlayOrder=0");
            Assert.Equal((byte)0, world.RenderComponents.Sprites[1].DepthTest, "Layer-31 HUD level sprite has DepthTest=0");
            Assert.Equal((short)0, world.RenderComponents.Sprites[1].OverlayOrder, "Layer-31 HUD level sprite has default OverlayOrder=0");

            Assert.Equal(2, world.Rigs.InstanceCount, "2 live Rig2D instances spawned");
            Assert.Equal((byte)1, world.Rigs.Instances[0].DepthTest, "World level Rig2D has DepthTest=1");
            Assert.Equal((short)0, world.Rigs.Instances[0].OverlayOrder, "World level Rig2D has default OverlayOrder=0");
            Assert.Equal((byte)0, world.Rigs.Instances[1].DepthTest, "Layer-31 HUD level Rig2D has DepthTest=0");
            Assert.Equal((short)0, world.Rigs.Instances[1].OverlayOrder, "Layer-31 HUD level Rig2D has default OverlayOrder=0");

            Assert.Equal(2, world.RenderComponents.TextCount, "2 live texts spawned");
            Assert.Equal((byte)1, world.RenderComponents.Texts[0].DepthTest, "World level text has DepthTest=1");
            Assert.Equal((short)0, world.RenderComponents.Texts[0].OverlayOrder, "World level text has default OverlayOrder=0");
            Assert.Equal((byte)0, world.RenderComponents.Texts[1].DepthTest, "Layer-31 HUD level text has DepthTest=0");
            Assert.Equal((short)0, world.RenderComponents.Texts[1].OverlayOrder, "Layer-31 HUD level text has default OverlayOrder=0");

            EngineWorldSystem.DestroySceneObjects(ref world, sc, ref alloc.Scratch);
        }
        finally
        {
            Rig2DSystem.UnregisterByBundle(ref world.Rigs, bundleId);
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            levelArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Legacy level sorting compatibility test zero native leaks");
    }

    private static string FindShowcaseArenaLevelPath(out string showcaseDir)
    {
        string rel = Path.Combine("src", "ShowcaseGame", "assets", "scenes", "arena.blevel.json");
        string[] seeds = { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        for (int s = 0; s < seeds.Length; s++)
        {
            string? dir = seeds[s];
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, rel);
                if (File.Exists(candidate))
                {
                    showcaseDir = Path.GetFullPath(Path.Combine(dir, "src", "ShowcaseGame"));
                    return Path.GetFullPath(candidate);
                }

                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        throw new FileNotFoundException($"Could not locate '{rel}' walking up from '{AppContext.BaseDirectory}' or '{Directory.GetCurrentDirectory()}'.");
    }

    private static void TestShowcaseArenaEmptyParentGrouping()
    {
        const int ExpectedObjectCount = 19;

        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(6 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var levelArena = LinearArena.Create(1 * 1024 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 128);
        BundleId bundleId = BundleId.Create(78, 1);

        try
        {
            string arenaPath = FindShowcaseArenaLevelPath(out string showcaseDir);
            Assert.True(
                LevelDataSystem.TryLoadFromFile(arenaPath, ref levelArena, out LevelAssetData level, out string loadErr),
                $"ShowcaseGame arena.blevel.json loaded cleanly ({loadErr})");

            Assert.Equal(LevelDataSystem.CurrentSchemaVersion, level.SchemaVersion, "arena.blevel.json SchemaVersion");
            Assert.Equal("Bring Arena", level.Name.ToString(), "arena.blevel.json Name");
            Assert.Equal("assets/looks/arena.look.json", level.LookPresetPath.ToString(), "arena.blevel.json LookPresetPath");
            Assert.Equal(ExpectedObjectCount, level.ObjectCount, "arena.blevel.json has 5 Empty group parents + 14 scene objects");
            Assert.Equal(1, level.ColliderCount, "arena.blevel.json preserves top-level collider count");
            Assert.Equal(10, level.MarkerCount, "arena.blevel.json preserves top-level marker count");

            Assert.Equal(5, LevelDataSystem.CountObjectsByKind(in level, LevelObjectKind.Empty), "5 Empty parent containers");
            Assert.Equal(9, LevelDataSystem.CountObjectsByKind(in level, LevelObjectKind.GltfModel), "9 GltfModel objects (8 pillars + energy_core)");
            Assert.Equal(1, LevelDataSystem.CountObjectsByKind(in level, LevelObjectKind.ParticleEmitter), "1 ParticleEmitter object");
            Assert.Equal(3, LevelDataSystem.CountObjectsByKind(in level, LevelObjectKind.PointLight), "3 PointLight objects");
            Assert.Equal(1, LevelDataSystem.CountObjectsByKind(in level, LevelObjectKind.Camera), "1 Camera object");

            // Verify every root object is an identity-transform Empty parent, every non-Empty object is
            // parented under an earlier root Empty container, and there are zero cycles or invalid indices.
            int envIdx = -1;
            int propsIdx = -1;
            int vfxIdx = -1;
            int lightingIdx = -1;
            int camerasIdx = -1;

            int pillar0Idx = -1;
            int pillar7Idx = -1;
            int coreIdx = -1;
            int sparksIdx = -1;
            int cameraIdx = -1;

            int envChildren = 0;
            int propsChildren = 0;
            int vfxChildren = 0;
            int lightingChildren = 0;
            int camerasChildren = 0;

            for (int i = 0; i < level.ObjectCount; i++)
            {
                ref readonly LevelObjectData obj = ref level.Objects[i];
                Assert.True(
                    obj.ParentIndex >= -1 && obj.ParentIndex < level.ObjectCount && obj.ParentIndex != i,
                    $"Object[{i}] '{obj.Name}' has valid non-self ParentIndex ({obj.ParentIndex})");

                // Walk parent chain to prove acyclicity and depth <= 1
                int cur = obj.ParentIndex;
                int depth = 0;
                while (cur >= 0)
                {
                    Assert.True(cur < level.ObjectCount, $"Object[{i}] ancestor index {cur} in range");
                    Assert.True(cur != i, $"Object[{i}] has no parent cycle");
                    depth++;
                    Assert.True(depth <= level.ObjectCount, $"Object[{i}] parent chain terminates");
                    cur = level.Objects[cur].ParentIndex;
                }

                if (obj.ParentIndex == -1)
                {
                    Assert.Equal((byte)LevelObjectKind.Empty, (byte)obj.Kind, $"Root object[{i}] '{obj.Name}' is an Empty group container");
                    AssertVec3Near(Vec3.Zero, obj.Position, 1e-6f, $"Root Empty '{obj.Name}' has identity Position");
                    AssertVec3Near(Vec3.Zero, obj.RotationEulerDeg, 1e-6f, $"Root Empty '{obj.Name}' has identity RotationEulerDeg");
                    AssertVec3Near(Vec3.One, obj.Scale, 1e-6f, $"Root Empty '{obj.Name}' has identity Scale");

                    string rootName = obj.Name.ToString();
                    if (rootName == "Environment")
                    {
                        envIdx = i;
                    }
                    else if (rootName == "Props")
                    {
                        propsIdx = i;
                    }
                    else if (rootName == "VFX")
                    {
                        vfxIdx = i;
                    }
                    else if (rootName == "Lighting")
                    {
                        lightingIdx = i;
                    }
                    else if (rootName == "Cameras")
                    {
                        camerasIdx = i;
                    }
                }
                else
                {
                    Assert.True(obj.Kind != LevelObjectKind.Empty, $"Child object[{i}] '{obj.Name}' is a concrete scene object");
                    Assert.True(obj.ParentIndex < i, $"Parent of '{obj.Name}' appears before child in objects array");
                    Assert.Equal(1, depth, $"Child object[{i}] '{obj.Name}' is at shallow depth 1");
                    ref readonly LevelObjectData parentObj = ref level.Objects[obj.ParentIndex];
                    Assert.Equal((byte)LevelObjectKind.Empty, (byte)parentObj.Kind, $"Parent of '{obj.Name}' is Empty");
                    Assert.Equal(-1, parentObj.ParentIndex, $"Parent of '{obj.Name}' is a root container");

                    if (obj.ParentIndex == envIdx)
                    {
                        Assert.Equal((byte)LevelObjectKind.GltfModel, (byte)obj.Kind, $"Environment child '{obj.Name}' is GltfModel");
                        Assert.Equal("models/arena_pillar", obj.AssetName.ToString(), $"Environment child '{obj.Name}' uses models/arena_pillar");
                        string envChildName = obj.Name.ToString();
                        if (envChildName == "pillar_0")
                        {
                            pillar0Idx = i;
                        }
                        else if (envChildName == "pillar_7")
                        {
                            pillar7Idx = i;
                        }

                        envChildren++;
                    }
                    else if (obj.ParentIndex == propsIdx)
                    {
                        Assert.Equal((byte)LevelObjectKind.GltfModel, (byte)obj.Kind, $"Props child '{obj.Name}' is GltfModel");
                        Assert.Equal("energy_core", obj.Name.ToString(), "Props contains energy_core");
                        coreIdx = i;
                        propsChildren++;
                    }
                    else if (obj.ParentIndex == vfxIdx)
                    {
                        Assert.Equal((byte)LevelObjectKind.ParticleEmitter, (byte)obj.Kind, $"VFX child '{obj.Name}' is ParticleEmitter");
                        Assert.Equal("core_sparks", obj.Name.ToString(), "VFX contains core_sparks");
                        sparksIdx = i;
                        vfxChildren++;
                    }
                    else if (obj.ParentIndex == lightingIdx)
                    {
                        Assert.Equal((byte)LevelObjectKind.PointLight, (byte)obj.Kind, $"Lighting child '{obj.Name}' is PointLight");
                        lightingChildren++;
                    }
                    else if (obj.ParentIndex == camerasIdx)
                    {
                        Assert.Equal((byte)LevelObjectKind.Camera, (byte)obj.Kind, $"Cameras child '{obj.Name}' is Camera");
                        Assert.Equal("arena_camera", obj.Name.ToString(), "Cameras contains arena_camera");
                        cameraIdx = i;
                        camerasChildren++;
                    }
                }
            }

            Assert.True(envIdx >= 0 && propsIdx >= 0 && vfxIdx >= 0 && lightingIdx >= 0 && camerasIdx >= 0, "All 5 canonical Empty groups exist");
            Assert.True(
                pillar0Idx >= 0 && pillar7Idx >= 0 && coreIdx >= 0 && sparksIdx >= 0 && cameraIdx >= 0,
                "All key spot-check object indices discovered dynamically");
            Assert.Equal(8, envChildren, "Environment groups all 8 pillars");
            Assert.Equal(1, propsChildren, "Props groups energy_core");
            Assert.Equal(1, vfxChildren, "VFX groups core_sparks");
            Assert.Equal(3, lightingChildren, "Lighting groups all 3 point lights");
            Assert.Equal(1, camerasChildren, "Cameras groups arena_camera");

            // Round-trip serialization preserves grouped hierarchy identically
            byte[] serialized = LevelDataSystem.SerializeToUtf8(in level, indented: true);
            Assert.True(
                LevelDataSystem.TryLoadFromBytes(serialized, ref levelArena, out LevelAssetData roundTripped, out string rtErr),
                $"Round-tripped arena.blevel.json loaded cleanly ({rtErr})");
            AssertLevelsEqual(in level, in roundTripped, "arena.blevel.json round-trip");

            // Register lightweight procedural GLBs matching ShowcaseGame's asset keys so InstantiateVisuals exercises full GltfModel parenting
            var pillarSpec = GlbBuilder.CreateBoxSpec(new Vec3(1.5f, 4.2f, 1.5f), new ColorF(0.24f, 0.29f, 0.40f, 1f), new Vec3(0.03f, 0.08f, 0.14f), metallic: 0.45f, roughness: 0.38f);
            byte[] pillarGlb = GlbBuilder.BuildGlb(in pillarSpec, includeDemoAnimation: false);
            GltfHandle pillarGltf = GltfLoader.LoadFromMemory(
                pillarGlb,
                null,
                ref bundleArena,
                ref alloc.Scratch,
                ref world.Assets,
                ref world.Animations,
                bundleId,
                StringId.Hash("models/arena_pillar"));
            Assert.True(pillarGltf.IsValid, "Registered procedural models/arena_pillar");

            var coreSpec = GlbBuilder.CreateCrystalSpec(1.35f, 3.2f, new ColorF(0.15f, 0.85f, 1.0f, 0.85f), new Vec3(0.1f, 0.5f, 0.8f), skinned: false);
            byte[] coreGlb = GlbBuilder.BuildGlb(in coreSpec, includeDemoAnimation: false);
            GltfHandle coreGltf = GltfLoader.LoadFromMemory(
                coreGlb,
                null,
                ref bundleArena,
                ref alloc.Scratch,
                ref world.Assets,
                ref world.Animations,
                bundleId,
                StringId.Hash("models/energy_core"));
            Assert.True(coreGltf.IsValid, "Registered procedural models/energy_core");

            // Instantiate into EngineWorld and verify every child preserves its exact world transform
            SceneId sc = SceneId.Create(78, 1);
            SceneLighting lighting = SceneLighting.Default;
            EntityId* objEntities = stackalloc EntityId[ExpectedObjectCount];

            LevelInstanceSummary summary = LevelDataSystem.InstantiateVisuals(
                ref world,
                in roundTripped,
                sc,
                ref lighting,
                ref alloc.Scratch,
                objEntities,
                ExpectedObjectCount,
                baseDir: showcaseDir);

            Assert.True(summary.SpawnedEntities >= ExpectedObjectCount, $"Expected >= {ExpectedObjectCount} entities spawned (got {summary.SpawnedEntities})");
            Assert.True(summary.SpawnedMeshes >= 9, $"Expected >= 9 meshes spawned across pillars + core (got {summary.SpawnedMeshes})");
            Assert.Equal(1, summary.SpawnedEmitters, "1 particle emitter instantiated (core_sparks)");
            Assert.Equal(3, summary.AppliedPointLights, "3 point lights applied to SceneLighting");
            Assert.Equal(1, summary.SpawnedCameras, "1 camera instantiated (arena_camera)");

            TransformSystem.PropagateHierarchy(ref world.Transforms);
            for (int i = 0; i < roundTripped.ObjectCount; i++)
            {
                Assert.True(objEntities[i].IsValid, $"Spawned entity[{i}] is valid");
                ref readonly LevelObjectData obj = ref roundTripped.Objects[i];
                int denseIdx = TransformSystem.GetDenseIndex(in world.Transforms, objEntities[i]);
                Assert.True(denseIdx >= 0, $"Obj[{i}] '{obj.Name}' has valid TransformTable dense index");
                EntityId expectedParent = obj.ParentIndex >= 0 ? objEntities[obj.ParentIndex] : EntityId.Invalid;
                byte expectedDepth = (byte)(obj.ParentIndex >= 0 ? 1 : 0);
                Assert.Equal(expectedParent, world.Transforms.Parent[denseIdx], $"Obj[{i}] '{obj.Name}' TransformTable.Parent wired");
                Assert.Equal(expectedDepth, world.Transforms.Depth[denseIdx], $"Obj[{i}] '{obj.Name}' TransformTable.Depth == {expectedDepth}");

                Mat4 expectedWorld = Mat4.CreateTRS(obj.Position, LevelDataSystem.EulerDegToQuat(obj.RotationEulerDeg), obj.Scale);
                Mat4 actualWorld = TransformSystem.GetWorldMatrix(in world.Transforms, objEntities[i]);
                Vec3 actualPos = TransformSystem.GetWorldPosition(in world.Transforms, objEntities[i]);

                AssertVec3Near(obj.Position, actualPos, 1e-4f, $"Obj[{i}] '{obj.Name}' world position preserved under identity Empty parent");
                AssertVec4Near(expectedWorld.C0, actualWorld.C0, 1e-4f, $"Obj[{i}] '{obj.Name}' WorldMatrix.C0");
                AssertVec4Near(expectedWorld.C1, actualWorld.C1, 1e-4f, $"Obj[{i}] '{obj.Name}' WorldMatrix.C1");
                AssertVec4Near(expectedWorld.C2, actualWorld.C2, 1e-4f, $"Obj[{i}] '{obj.Name}' WorldMatrix.C2");
                AssertVec4Near(expectedWorld.C3, actualWorld.C3, 1e-4f, $"Obj[{i}] '{obj.Name}' WorldMatrix.C3");
            }

            // Verify spawned glTF MeshRenderers have propagated transforms (depth >= 2) and that
            // translating an Empty parent shifts child pillars and their glTF mesh entities together.
            int meshCount = world.RenderComponents.MeshRendererCount;
            Assert.True(meshCount >= 9, $"Expected >= 9 spawned MeshRenderers (got {meshCount})");
            ArenaMarker meshScratchMark = alloc.Scratch.SaveMarker();
            try
            {
                Vec3* meshPosBefore = alloc.Scratch.Alloc<Vec3>(meshCount, 16);
                byte* meshUnderEnv = alloc.Scratch.Alloc<byte>(meshCount, 16);
                int envMeshCount = 0;
                int propsMeshCount = 0;

                for (int m = 0; m < meshCount; m++)
                {
                    EntityId meshEnt = world.RenderComponents.MeshRenderers[m].Entity;
                    int md = TransformSystem.GetDenseIndex(in world.Transforms, meshEnt);
                    Assert.True(md >= 0, $"MeshRenderer[{m}] has valid TransformTable dense index");
                    Assert.True(
                        world.Transforms.Depth[md] >= 2,
                        $"MeshRenderer[{m}] has propagated transform depth >= 2 (got {world.Transforms.Depth[md]})");
                    Vec3 mPos = world.Transforms.WorldPosition[md];
                    Assert.True(
                        float.IsFinite(mPos.X) && float.IsFinite(mPos.Y) && float.IsFinite(mPos.Z),
                        $"MeshRenderer[{m}] has finite propagated WorldPosition");
                    meshPosBefore[m] = mPos;

                    EntityId rootAnc = meshEnt;
                    int walkSteps = 0;
                    while (walkSteps < 16)
                    {
                        int ad = TransformSystem.GetDenseIndex(in world.Transforms, rootAnc);
                        Assert.True(ad >= 0, $"MeshRenderer[{m}] ancestor chain has valid dense index");
                        EntityId nextParent = world.Transforms.Parent[ad];
                        if (!nextParent.IsValid)
                        {
                            break;
                        }

                        rootAnc = nextParent;
                        walkSteps++;
                    }

                    if (rootAnc == objEntities[envIdx])
                    {
                        meshUnderEnv[m] = 1;
                        envMeshCount++;
                    }
                    else if (rootAnc == objEntities[propsIdx])
                    {
                        meshUnderEnv[m] = 0;
                        propsMeshCount++;
                    }
                    else
                    {
                        Assert.True(false, $"MeshRenderer[{m}] root ancestor is neither Environment nor Props");
                    }
                }

                Assert.True(envMeshCount >= 8, $"Expected >= 8 glTF meshes under Environment (got {envMeshCount})");
                Assert.True(propsMeshCount >= 1, $"Expected >= 1 glTF mesh under Props (got {propsMeshCount})");

                Vec3 envShift = new Vec3(12.5f, -3.25f, 7.75f);
                TransformSystem.SetLocalPosition(ref world.Transforms, objEntities[envIdx], envShift);
                TransformSystem.PropagateHierarchy(ref world.Transforms);

                AssertVec3Near(
                    roundTripped.Objects[pillar0Idx].Position + envShift,
                    TransformSystem.GetWorldPosition(in world.Transforms, objEntities[pillar0Idx]),
                    1e-4f,
                    "Translating Environment shifts child pillar_0");
                AssertVec3Near(
                    roundTripped.Objects[pillar7Idx].Position + envShift,
                    TransformSystem.GetWorldPosition(in world.Transforms, objEntities[pillar7Idx]),
                    1e-4f,
                    "Translating Environment shifts child pillar_7");
                AssertVec3Near(
                    roundTripped.Objects[coreIdx].Position,
                    TransformSystem.GetWorldPosition(in world.Transforms, objEntities[coreIdx]),
                    1e-4f,
                    "Translating Environment does not shift Props/energy_core");

                for (int m = 0; m < meshCount; m++)
                {
                    EntityId meshEnt = world.RenderComponents.MeshRenderers[m].Entity;
                    Vec3 expectedMeshPos = meshUnderEnv[m] != 0 ? meshPosBefore[m] + envShift : meshPosBefore[m];
                    AssertVec3Near(
                        expectedMeshPos,
                        TransformSystem.GetWorldPosition(in world.Transforms, meshEnt),
                        1e-4f,
                        $"MeshRenderer[{m}] propagated transform after Environment shift");
                }

                TransformSystem.SetLocalPosition(ref world.Transforms, objEntities[envIdx], Vec3.Zero);
                TransformSystem.PropagateHierarchy(ref world.Transforms);
                AssertVec3Near(
                    roundTripped.Objects[pillar0Idx].Position,
                    TransformSystem.GetWorldPosition(in world.Transforms, objEntities[pillar0Idx]),
                    1e-4f,
                    "Restoring Environment restores child pillar_0");
                AssertVec3Near(
                    meshPosBefore[0],
                    TransformSystem.GetWorldPosition(in world.Transforms, world.RenderComponents.MeshRenderers[0].Entity),
                    1e-4f,
                    "Restoring Environment restores MeshRenderer[0]");
            }
            finally
            {
                alloc.Scratch.Rollback(meshScratchMark);
            }

            // Spot-check key object world positions, point lights, emitter preset, and camera against canonical arena.blevel.json layout
            AssertVec3Near(new Vec3(10.543965f, 2.1f, 4.3341475f), TransformSystem.GetWorldPosition(in world.Transforms, objEntities[pillar0Idx]), 1e-4f, "pillar_0 world position");
            AssertVec3Near(new Vec3(10.520415f, 2.1f, -4.3910007f), TransformSystem.GetWorldPosition(in world.Transforms, objEntities[pillar7Idx]), 1e-4f, "pillar_7 world position");
            AssertVec3Near(new Vec3(0f, 0.25f, -5f), TransformSystem.GetWorldPosition(in world.Transforms, objEntities[coreIdx]), 1e-4f, "energy_core world position");
            AssertVec3Near(new Vec3(0f, 0.5f, -5f), TransformSystem.GetWorldPosition(in world.Transforms, objEntities[sparksIdx]), 1e-4f, "core_sparks world position");

            bool foundCoreSparks = false;
            for (int i = 0; i < world.Particles.EmitterCapacity; i++)
            {
                if (world.Particles.EmitterAlive[i] != 0 && world.Particles.Emitters[i].OwnerScene == sc)
                {
                    ref readonly ParticleEmitterData em = ref world.Particles.Emitters[i];
                    foundCoreSparks = true;
                    Assert.Equal(objEntities[sparksIdx], em.FollowEntity, "core_sparks FollowEntity linked to expected entity");
                    AssertVec3Near(new Vec3(0f, 0.5f, -5f), em.Position, 1e-4f, "core_sparks emitter world position");
                    Assert.Near(0f, em.EmitRate, 1e-5f, "core_sparks loaded hit_spark.vfx.json EmitRate == 0");
                    Assert.Equal(16, em.PendingBurst, "core_sparks loaded hit_spark.vfx.json InitialBurst == 16");
                    break;
                }
            }

            Assert.True(foundCoreSparks, "Found instantiated core_sparks emitter in ParticleTable");

            AssertVec4Near(new Vec4(0f, 2.5f, -5f, 14f), lighting.PointLightPos0, 1e-4f, "light_core world pos + radius");
            AssertVec4Near(new Vec4(0.15f, 0.95f, 1f, 3f), lighting.PointLightColor0, 1e-4f, "light_core color + intensity");
            AssertVec4Near(new Vec4(-7f, 2.5f, 4f, 10f), lighting.PointLightPos1, 1e-4f, "light_west world pos + radius");
            AssertVec4Near(new Vec4(1f, 0.2f, 0.85f, 1.5f), lighting.PointLightColor1, 1e-4f, "light_west color + intensity");
            AssertVec4Near(new Vec4(7f, 2.5f, 4f, 10f), lighting.PointLightPos2, 1e-4f, "light_east world pos + radius");
            AssertVec4Near(new Vec4(1f, 0.82f, 0.2f, 1.5f), lighting.PointLightColor2, 1e-4f, "light_east color + intensity");

            bool foundArenaCam = false;
            for (int i = 0; i < world.Cameras.Capacity; i++)
            {
                if (world.Cameras.Alive[i] != 0 && world.Cameras.Slots[i].OwnerScene == sc)
                {
                    ref readonly CameraData cam = ref world.Cameras.Slots[i];
                    foundArenaCam = true;
                    Assert.Equal(objEntities[cameraIdx], cam.Entity, "arena_camera linked to expected entity");
                    AssertVec3Near(new Vec3(0f, 11.5f, 13.5f), cam.Position, 1e-4f, "arena_camera world position");
                    Vec3 expectedLookTarget = cam.Position + LevelDataSystem.EulerDegToQuat(new Vec3(-40f, 0f, 0f)).Rotate(Vec3.Forward);
                    AssertVec3Near(expectedLookTarget, cam.LookTarget, 1e-4f, "arena_camera LookTarget preserves -40 deg pitch");
                    AssertColorNear(new ColorF(0.04f, 0.06f, 0.11f, 1f), cam.ClearColor, 1e-4f, "arena_camera ClearColor");
                    Assert.Equal(0x3FFF_FFFFu, cam.LayerMask, "arena_camera LayerMask");
                    Assert.Near(52f, cam.FovYDeg, 1e-4f, "arena_camera FOV");
                    Assert.Near(0.1f, cam.NearPlane, 1e-4f, "arena_camera NearPlane");
                    Assert.Near(150f, cam.FarPlane, 1e-4f, "arena_camera FarPlane");
                    break;
                }
            }

            Assert.True(foundArenaCam, "Found instantiated arena_camera in CameraTable");

            // Verify 0-GC query loop on loaded arena.blevel.json (warm up methods once before measuring)
            StringId coreAnchorId = StringId.Hash("core_anchor");
            StringId enemySpawnKind = StringId.Hash("EnemySpawn");
            Span<LevelObjectData> lightBuf = stackalloc LevelObjectData[4];
            Assert.Equal(5, LevelDataSystem.CountObjectsByKind(in roundTripped, LevelObjectKind.Empty), "Warmup CountObjectsByKind");
            Assert.Equal(3, LevelDataSystem.CopyObjectsByKind(in roundTripped, LevelObjectKind.PointLight, lightBuf), "Warmup CopyObjectsByKind");
            Assert.True(LevelDataSystem.TryFindMarker(in roundTripped, coreAnchorId, out LevelMarkerData warmCoreMk), "Warmup TryFindMarker core_anchor");
            AssertVec3Near(new Vec3(0f, 0.25f, -5f), warmCoreMk.Position, 1e-4f, "core_anchor marker position untouched");
            Assert.Equal(5, LevelDataSystem.CountMarkersByKind(in roundTripped, enemySpawnKind), "Warmup CountMarkersByKind EnemySpawn");

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 16; iter++)
            {
                int emptyCnt = LevelDataSystem.CountObjectsByKind(in roundTripped, LevelObjectKind.Empty);
                int copiedLights = LevelDataSystem.CopyObjectsByKind(in roundTripped, LevelObjectKind.PointLight, lightBuf);
                bool hasCore = LevelDataSystem.TryFindMarker(in roundTripped, coreAnchorId, out LevelMarkerData coreMk);
                int enemySpawns = LevelDataSystem.CountMarkersByKind(in roundTripped, enemySpawnKind);
                Assert.True(
                    emptyCnt == 5 && copiedLights == 3 && hasCore && enemySpawns == 5 && coreMk.Position.Z < 0f,
                    "0-GC arena.blevel.json query iteration valid");
            }

            long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            Assert.Equal(0L, gcDelta, "arena.blevel.json queries allocate 0 GC bytes");

            EngineWorldSystem.DestroySceneObjects(ref world, sc, ref alloc.Scratch);
            Assert.Equal(0, world.Entities.AliveCount, "DestroySceneObjects destroyed all arena entities");
            Assert.Equal(0, world.RenderComponents.MeshRendererCount, "DestroySceneObjects destroyed all arena meshes");
            Assert.Equal(0, world.Particles.ActiveEmitters, "DestroySceneObjects destroyed arena emitter");
            Assert.Equal(0, world.Cameras.ActiveCount, "DestroySceneObjects destroyed arena camera");
        }
        finally
        {
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
            bundleArena.Dispose();
            levelArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "ShowcaseGame arena.blevel.json grouping test zero native leaks");
    }
}
