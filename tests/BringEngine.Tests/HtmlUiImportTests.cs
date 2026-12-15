using System;
using System.IO;
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;

namespace BringEngine.Tests;

public static unsafe class HtmlUiImportTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n=== HTML UI Import (main_menu.ui.json) End-to-End Tests ===");
        Assert.Run("HtmlUiImport_MainMenuExampleLoadAndSchema", &TestMainMenuExampleLoadAndSchema);
        Assert.Run("HtmlUiImport_MainMenuRenderMultiResZeroGcZeroLeak", &TestMainMenuRenderMultiResZeroGcZeroLeak);
    }

    private static string FindMainMenuExamplePath()
    {
        string rel = Path.Combine("tools", "BringUiImport", "examples", "main_menu.ui.json");
        string[] seeds = { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        for (int s = 0; s < seeds.Length; s++)
        {
            string? dir = seeds[s];
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, rel);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }

                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        throw new FileNotFoundException($"Could not locate '{rel}' walking up from '{AppContext.BaseDirectory}' or '{Directory.GetCurrentDirectory()}'.");
    }

    private static void TestMainMenuExampleLoadAndSchema()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LinearArena layoutArena = LinearArena.Create(512 * 1024);

        try
        {
            string mainMenuPath = FindMainMenuExamplePath();
            Assert.True(
                UiLayoutSystem.TryLoadFromFile(mainMenuPath, ref layoutArena, out UiLayoutAsset asset, out string err),
                $"UiLayoutSystem.TryLoadFromFile loaded main_menu.ui.json ({err})");

            Assert.Equal(1, asset.SchemaVersion, "SchemaVersion == 1");
            Assert.Equal("Aetherfall Main Menu", asset.Name.ToString(), "Layout name preserved");
            Assert.Near(1920f, asset.ReferenceWidth, 1e-3f, "ReferenceWidth == 1920");
            Assert.Near(1080f, asset.ReferenceHeight, 1e-3f, "ReferenceHeight == 1080");
            Assert.Equal((byte)UiScaleMode.Expand, (byte)asset.ScaleMode, "ScaleMode == Expand");
            Assert.Near(1f, asset.ScaleMatch, 1e-4f, "ScaleMatch == 1");
            Assert.Equal(30, asset.NodeCount, "main_menu.ui.json has 30 nodes");

            bool[] seenKinds = new bool[(int)UiNodeKind.TextInput + 1];
            bool sawTopRight = false;
            bool sawMiddleLeft = false;
            bool sawMiddleRight = false;
            bool sawBottomCenter = false;
            bool sawRounded = false;
            bool sawSheen = false;
            bool sawRadial = false;
            bool sawGradient = false;
            int halfSliceCount = 0;
            int dedupButtonRegionCount = 0;

            for (int i = 0; i < asset.NodeCount; i++)
            {
                UiLayoutNodeData* n = asset.Nodes + i;
                seenKinds[(int)n->Kind] = true;

                if (n->Style.Anchor == UiAnchor.TopRight)
                {
                    sawTopRight = true;
                }
                else if (n->Style.Anchor == UiAnchor.MiddleLeft)
                {
                    sawMiddleLeft = true;
                }
                else if (n->Style.Anchor == UiAnchor.MiddleRight)
                {
                    sawMiddleRight = true;
                }
                else if (n->Style.Anchor == UiAnchor.BottomCenter)
                {
                    sawBottomCenter = true;
                }

                if (DetMath.Abs(n->Style.SliceScale - 0.5f) < 1e-4f)
                {
                    halfSliceCount++;
                }

                string region = n->AtlasRegionName.ToString();
                if (region == "ui/btn_loadout_a3929d2e")
                {
                    dedupButtonRegionCount++;
                }

                string shader = n->ShaderName.ToString();
                if (shader == BuiltInUiShaders.RoundedPanel)
                {
                    sawRounded = true;
                }
                else if (shader == BuiltInUiShaders.Sheen)
                {
                    sawSheen = true;
                    Assert.Equal("btn_play", n->IdText.ToString(), "ui_sheen is attached to btn_play");
                    Assert.Equal("ui/btn_play_12995ebb", region, "btn_play combines baked 9-slice region + ui_sheen");
                    Assert.Near(0.5f, n->Style.SliceScale, 1e-4f, "btn_play SliceScale == 0.5");
                    Assert.Near(0.6f, n->Style.ShaderParams.X, 1e-4f, "btn_play sheen speed");
                    Assert.Near(0.18f, n->Style.ShaderParams.Y, 1e-4f, "btn_play sheen width");
                    Assert.Near(0.45f, n->Style.ShaderParams.Z, 1e-4f, "btn_play sheen intensity");
                    Assert.Near(0.35f, n->Style.ShaderParams.W, 1e-4f, "btn_play sheen slope");
                }
                else if (shader == BuiltInUiShaders.RadialFill)
                {
                    sawRadial = true;
                    Assert.Equal("ult_cooldown", n->IdText.ToString(), "ui_radial_fill is attached to ult_cooldown");
                    Assert.Equal((byte)SpriteBlendMode.Additive, (byte)n->Style.BlendMode, "ult_cooldown uses Additive blend");
                    Assert.Near(0.72f, n->Style.ShaderParams.X, 1e-4f, "ult_cooldown fill == 0.72");
                    Assert.Near(0.3f, n->Style.ShaderParams.Z, 1e-4f, "ult_cooldown inner ring == 0.3");
                }
                else if (shader == BuiltInUiShaders.Gradient)
                {
                    sawGradient = true;
                    Assert.Equal("settings_card", n->IdText.ToString(), "ui_gradient is attached to settings_card");
                    Assert.Near(16f, n->Style.ShaderParams.Y, 1e-4f, "settings_card corner radius == 16");
                }
            }

            for (int k = 0; k < seenKinds.Length; k++)
            {
                Assert.True(seenKinds[k], $"main_menu.ui.json covers UiNodeKind.{(UiNodeKind)k}");
            }

            Assert.True(sawTopRight, "TopRight anchor present");
            Assert.True(sawMiddleLeft, "MiddleLeft anchor present");
            Assert.True(sawMiddleRight, "MiddleRight anchor present");
            Assert.True(sawBottomCenter, "BottomCenter anchor present");
            Assert.True(sawRounded, "builtin/ui_rounded_panel referenced");
            Assert.True(sawSheen, "builtin/ui_sheen referenced");
            Assert.True(sawRadial, "builtin/ui_radial_fill referenced");
            Assert.True(sawGradient, "builtin/ui_gradient referenced");
            Assert.Equal(7, halfSliceCount, "7 baked 2x nodes have SliceScale == 0.5");
            Assert.Equal(3, dedupButtonRegionCount, "3 menu buttons share deduplicated atlas region ui/btn_loadout_a3929d2e");
        }
        finally
        {
            layoutArena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "HtmlUiImport schema test zero native leaks");
    }

    private static void TestMainMenuRenderMultiResZeroGcZeroLeak()
    {
        NativeMemoryTracker.ResetStatsForTest();
        EngineAllocators alloc = EngineAllocators.Create(8 * 1024 * 1024, 1 * 1024 * 1024, 1 * 1024 * 1024, 256 * 1024);
        LinearArena bundleArena = LinearArena.Create(2 * 1024 * 1024);
        LinearArena layoutArena = LinearArena.Create(512 * 1024);
        BundleId bundleId = BundleId.Create(92u, 1u);

        try
        {
            string mainMenuPath = FindMainMenuExamplePath();
            Assert.True(
                UiLayoutSystem.TryLoadFromFile(mainMenuPath, ref layoutArena, out UiLayoutAsset asset, out string err),
                $"Loaded main_menu.ui.json ({err})");

            EngineWorld world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 512, maxParticles: 64);
            SceneId uiScene = SceneId.Create(22u, 1u);
            CameraHandle uiCam = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1920f, 1080f, uiScene, depthOrder: 100, layerMask: 1u << 31);

            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("mm_white"));
            FontHandle uiFont = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("mm_font"), 48f, 512, 6);

            // Register mock valid ShaderHandles for all 4 BuiltInUiShaders
            ShaderHandle hRounded = ShaderHandle.Create(20u, 1u);
            ShaderHandle hSheen = ShaderHandle.Create(21u, 1u);
            ShaderHandle hRadial = ShaderHandle.Create(22u, 1u);
            ShaderHandle hGradient = ShaderHandle.Create(23u, 1u);
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.RoundedPanelId, hRounded), "Register BuiltInUiShaders.RoundedPanel");
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.SheenId, hSheen), "Register BuiltInUiShaders.Sheen");
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.RadialFillId, hRadial), "Register BuiltInUiShaders.RadialFill");
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.GradientId, hGradient), "Register BuiltInUiShaders.Gradient");

            // Register all 5 baked atlas regions matching main_menu.ui.json / snapshot manifest
            RegisterTestRegion(ref world.Assets, bundleId, whiteTex, "ui/nav_card_768e57e5", new Vec2(920f, 824f), new Vec4(40f, 40f, 40f, 40f));
            RegisterTestRegion(ref world.Assets, bundleId, whiteTex, "ui/emblem_icon_ff5baf98", new Vec2(144f, 144f), Vec4.Zero);
            RegisterTestRegion(ref world.Assets, bundleId, whiteTex, "ui/btn_play_12995ebb", new Vec2(784f, 112f), new Vec4(28f, 28f, 28f, 28f));
            RegisterTestRegion(ref world.Assets, bundleId, whiteTex, "ui/btn_loadout_a3929d2e", new Vec2(784f, 100f), new Vec4(24f, 24f, 24f, 24f));
            RegisterTestRegion(ref world.Assets, bundleId, whiteTex, "ui/bar_xp_ee8e6159", new Vec2(848f, 36f), new Vec4(12f, 12f, 12f, 12f));

            UiContext ui = UiContext.Create(ref alloc.Persistent, whiteTex, uiFont, maxNodes: 256, maxWidgets: 256);
            UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in asset);
            InputState input = default;
            input.BeginFrame();

            (float WinW, float WinH, float ExpVirtW, float ExpVirtH)[] viewports =
            {
                (1920f, 1080f, 1920f, 1080f),
                (2100f, 1080f, 2100f, 1080f),
                (1280f, 800f, 1920f, 1200f),
            };

            StringId idStatusBadge = StringId.Hash("status_badge");
            StringId idNavCard = StringId.Hash("nav_card");
            StringId idEmblem = StringId.Hash("emblem_icon");
            StringId idSettingsCard = StringId.Hash("settings_card");
            StringId idUltCooldown = StringId.Hash("ult_cooldown");
            StringId idFooterHint = StringId.Hash("footer_hint");

            for (int v = 0; v < viewports.Length; v++)
            {
                (float winW, float winH, float expVirtW, float expVirtH) = viewports[v];
                UiSystem.ComputeScaledViewport(in asset, winW, winH, out float virtW, out float virtH);
                Assert.Near(expVirtW, virtW, 1e-2f, $"Viewport {winW}x{winH} virtualW == {expVirtW}");
                Assert.Near(expVirtH, virtH, 1e-2f, $"Viewport {winW}x{winH} virtualH == {expVirtH}");

                CameraSystem.SyncOrthographicUI(ref world.Cameras, uiCam, virtW, virtH);
                UiSystem.BeginFrame(ref ui, in input, virtW, virtH, 1f / 60f, winW, winH);
                UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);

                Assert.Equal(31, ui.NodeCount, $"Viewport {winW}x{winH}: 30 layout nodes + implicit root");

                // Validate anchored widget placement across all 3 aspect ratios
                Assert.True(UiSystem.TryGetNodeRect(in ui, idStatusBadge, out Vec4 badgeR), "status_badge rect resolved");
                Assert.Near(virtW - 260f - 40f, badgeR.X, 1e-1f, $"status_badge TopRight X at {winW}x{winH}");
                Assert.Near(virtH - 44f - 32f, badgeR.Y, 1e-1f, $"status_badge TopRight Y at {winW}x{winH}");

                Assert.True(UiSystem.TryGetNodeRect(in ui, idNavCard, out Vec4 navR), "nav_card rect resolved");
                Assert.Near(96f, navR.X, 1e-1f, $"nav_card MiddleLeft X at {winW}x{winH}");
                Assert.Near((virtH - 412f) * 0.5f, navR.Y, 1e-1f, $"nav_card MiddleLeft Y at {winW}x{winH}");

                Assert.True(UiSystem.TryGetNodeRect(in ui, idSettingsCard, out Vec4 setR), "settings_card rect resolved");
                Assert.Near(virtW - 480f - 96f, setR.X, 1e-1f, $"settings_card MiddleRight X at {winW}x{winH}");
                Assert.Near((virtH - 540f) * 0.5f, setR.Y, 1e-1f, $"settings_card MiddleRight Y at {winW}x{winH}");

                Assert.True(UiSystem.TryGetNodeRect(in ui, idEmblem, out Vec4 embR), "emblem_icon rect resolved");
                Assert.Near(72f, embR.Z, 1e-1f, "emblem_icon fixed width == 72 (not 2x baked 144)");
                Assert.Near(72f, embR.W, 1e-1f, "emblem_icon fixed height == 72");

                Assert.True(UiSystem.TryGetNodeRect(in ui, idUltCooldown, out Vec4 ultR), "ult_cooldown rect resolved");
                Assert.Near(56f, ultR.Z, 1e-1f, "ult_cooldown width == 56");
                Assert.Near(56f, ultR.W, 1e-1f, "ult_cooldown height == 56");

                Assert.True(UiSystem.TryGetNodeRect(in ui, idFooterHint, out Vec4 footR), "footer_hint rect resolved");
                Assert.True(footR.Z > 10f && footR.W > 5f, "footer_hint measured non-zero text bounds");
                Assert.Near(28f, footR.Y, 1e-1f, $"footer_hint BottomCenter Y at {winW}x{winH}");

                // Validate shader attachment, blend modes, and 9-slice SliceScale on emitted world sprites
                int countRounded = 0;
                int countSheenSliced = 0;
                int countRadialAdditive = 0;
                int countGradient = 0;
                int countSlicedHalf = 0;

                for (int s = 0; s < world.RenderComponents.SpriteCount; s++)
                {
                    SpriteData sp = world.RenderComponents.Sprites[s];
                    if (sp.Visible == 0)
                    {
                        continue;
                    }

                    if (sp.DrawMode == SpriteDrawMode.Sliced && DetMath.Abs(sp.SliceScale - 0.5f) < 1e-4f)
                    {
                        countSlicedHalf++;
                    }

                    if (sp.CustomShader == hRounded)
                    {
                        countRounded++;
                    }
                    else if (sp.CustomShader == hSheen &&
                             sp.DrawMode == SpriteDrawMode.Sliced &&
                             DetMath.Abs(sp.SliceScale - 0.5f) < 1e-4f &&
                             DetMath.Abs(sp.CustomParams.X - 0.6f) < 1e-4f)
                    {
                        countSheenSliced++;
                    }
                    else if (sp.CustomShader == hRadial &&
                             sp.BlendMode == SpriteBlendMode.Additive &&
                             DetMath.Abs(sp.CustomParams.X - 0.72f) < 1e-4f &&
                             DetMath.Abs(sp.CustomParams.Z - 0.3f) < 1e-4f)
                    {
                        countRadialAdditive++;
                    }
                    else if (sp.CustomShader == hGradient &&
                             DetMath.Abs(sp.CustomParams.Y - 16f) < 1e-4f)
                    {
                        countGradient++;
                    }
                }

                Assert.Equal(6, countRounded, $"Viewport {winW}x{winH}: 6 sprites use builtin/ui_rounded_panel");
                Assert.Equal(1, countSheenSliced, $"Viewport {winW}x{winH}: btn_play combines Sliced (0.5) + builtin/ui_sheen");
                Assert.Equal(1, countRadialAdditive, $"Viewport {winW}x{winH}: ult_cooldown uses builtin/ui_radial_fill + Additive");
                Assert.Equal(1, countGradient, $"Viewport {winW}x{winH}: settings_card uses builtin/ui_gradient");
                Assert.Equal(6, countSlicedHalf, $"Viewport {winW}x{winH}: 6 sliced 2x sprites (nav_card + 4 buttons + bar_xp)");
            }

            // Steady-state 0-GC check across all 3 resolutions (30 frames total)
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 30; f++)
            {
                (float winW, float winH, _, _) = viewports[f % viewports.Length];
                UiSystem.ComputeScaledViewport(in asset, winW, winH, out float virtW, out float virtH);
                CameraSystem.SyncOrthographicUI(ref world.Cameras, uiCam, virtW, virtH);
                UiSystem.BeginFrame(ref ui, in input, virtW, virtH, 1f / 60f, winW, winH);
                UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "main_menu.ui.json steady-state multi-res frame loop allocates 0 GC bytes");

            UiSystem.ClearWorldPool(ref ui, ref world);
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
        }
        finally
        {
            layoutArena.Dispose();
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "HtmlUiImport render test zero native leaks");
    }

    private static void RegisterTestRegion(
        ref AssetRegistry assets,
        BundleId bundleId,
        TextureHandle atlasTexture,
        string name,
        Vec2 pixelSize,
        Vec4 sliceBorders)
    {
        SpriteRegionData region = new SpriteRegionData
        {
            Name = StringId.Hash(name),
            OwnerBundle = bundleId,
            AtlasTexture = atlasTexture,
            UvRect = new Vec4(0f, 0f, 1f, 1f),
            PixelSize = pixelSize,
            SliceBorders = sliceBorders,
            Pivot = new Vec2(0.5f, 0.5f),
            Valid = 1,
        };
        AssetSystem.RegisterSpriteRegion(ref assets, in region);
    }
}
