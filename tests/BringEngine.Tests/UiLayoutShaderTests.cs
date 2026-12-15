using System;
using System.IO;
using System.Text;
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

public static unsafe class UiLayoutShaderTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n=== UI Layout Shader Wiring & Pool Isolation Tests ===");
        Assert.Run("UiLayoutShader_JsonRoundTripLegacyAndInvalidRollback", &TestJsonRoundTripLegacyAndInvalidRollback);
        Assert.Run("UiLayoutShader_RenderResolutionPoolIsolationAndZeroGc", &TestRenderResolutionPoolIsolationAndZeroGc);
        Assert.Run("UiLayoutShader_WhitespaceTrimmedShaderLookup_ZeroGc", &TestWhitespaceTrimmedShaderLookupZeroGc);
    }

    private static void TestJsonRoundTripLegacyAndInvalidRollback()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LinearArena arena = LinearArena.Create(512 * 1024);
        string tempDir = Path.Combine(Path.GetTempPath(), $"bring_ui_shader_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Round-trip shader, textShader, shaderParams, and all 3 blendModes via SerializeToUtf8 & SaveToFile
            UiLayoutNodeData* srcNodes = arena.Alloc<UiLayoutNodeData>(3, 64);

            UiStyle s0 = UiStyle.DefaultPanel();
            s0.ShaderParams = new Vec4(12f, 2f, 0.35f, 0.1f);
            s0.BlendMode = SpriteBlendMode.AlphaBlend;
            srcNodes[0] = new UiLayoutNodeData
            {
                Id = StringId.Hash("root_panel"),
                IdText = FixedString64.From("root_panel"),
                Name = FixedString64.From("RootPanel"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                Style = s0,
                ShaderName = FixedString256.From(BuiltInUiShaders.RoundedPanel),
                Visible = 1,
            };

            UiStyle s1 = UiStyle.DefaultButton(default);
            s1.ShaderParams = new Vec4(0.6f, 0.18f, 0.45f, 0.35f);
            s1.BlendMode = SpriteBlendMode.AlphaCutout;
            srcNodes[1] = new UiLayoutNodeData
            {
                Id = StringId.Hash("cta_btn"),
                IdText = FixedString64.From("cta_btn"),
                Name = FixedString64.From("CtaButton"),
                ParentIndex = 0,
                Kind = UiNodeKind.Button,
                Text = FixedString256.From("PLAY"),
                Style = s1,
                ShaderName = FixedString256.From(BuiltInUiShaders.Sheen),
                TextShaderName = FixedString256.From("assets/shaders/gold_text.hlsl"),
                Visible = 1,
            };

            UiStyle s2 = UiStyle.DefaultPanel();
            s2.ShaderParams = new Vec4(0.75f, 0f, 0.3f, -1f);
            s2.BlendMode = SpriteBlendMode.Additive;
            srcNodes[2] = new UiLayoutNodeData
            {
                Id = StringId.Hash("radial_gauge"),
                IdText = FixedString64.From("radial_gauge"),
                Name = FixedString64.From("RadialGauge"),
                ParentIndex = 0,
                Kind = UiNodeKind.Container,
                Style = s2,
                ShaderName = FixedString256.From(BuiltInUiShaders.RadialFill),
                Visible = 1,
            };

            UiLayoutAsset srcAsset = new UiLayoutAsset
            {
                SchemaVersion = UiLayoutAsset.CurrentSchemaVersion,
                Name = FixedString64.From("shader_roundtrip"),
                ReferenceWidth = 1920f,
                ReferenceHeight = 1080f,
                ScaleMode = UiScaleMode.Expand,
                ScaleMatch = 1f,
                Nodes = srcNodes,
                NodeCount = 3,
            };

            byte[] bytes = UiLayoutSystem.SerializeToUtf8(in srcAsset, indented: true);
            Assert.True(UiLayoutSystem.TryLoadFromBytes(bytes, ref arena, out UiLayoutAsset loadedMem, out string memErr), $"TryLoadFromBytes succeeded ({memErr})");
            Assert.Equal(3, loadedMem.NodeCount, "Round-trip node count == 3");

            Assert.Equal(BuiltInUiShaders.RoundedPanel, loadedMem.Nodes[0].ShaderName.ToString(), "Node[0] ShaderName preserved");
            Assert.Equal(0, loadedMem.Nodes[0].TextShaderName.Length, "Node[0] TextShaderName empty");
            Assert.Near(12f, loadedMem.Nodes[0].Style.ShaderParams.X, 1e-4f, "Node[0] ShaderParams.X");
            Assert.Near(2f, loadedMem.Nodes[0].Style.ShaderParams.Y, 1e-4f, "Node[0] ShaderParams.Y");
            Assert.Near(0.35f, loadedMem.Nodes[0].Style.ShaderParams.Z, 1e-4f, "Node[0] ShaderParams.Z");
            Assert.Near(0.1f, loadedMem.Nodes[0].Style.ShaderParams.W, 1e-4f, "Node[0] ShaderParams.W");
            Assert.Equal((byte)SpriteBlendMode.AlphaBlend, (byte)loadedMem.Nodes[0].Style.BlendMode, "Node[0] BlendMode == AlphaBlend");

            Assert.Equal(BuiltInUiShaders.Sheen, loadedMem.Nodes[1].ShaderName.ToString(), "Node[1] ShaderName preserved");
            Assert.Equal("assets/shaders/gold_text.hlsl", loadedMem.Nodes[1].TextShaderName.ToString(), "Node[1] TextShaderName preserved");
            Assert.Near(0.6f, loadedMem.Nodes[1].Style.ShaderParams.X, 1e-4f, "Node[1] ShaderParams.X");
            Assert.Near(0.35f, loadedMem.Nodes[1].Style.ShaderParams.W, 1e-4f, "Node[1] ShaderParams.W");
            Assert.Equal((byte)SpriteBlendMode.AlphaCutout, (byte)loadedMem.Nodes[1].Style.BlendMode, "Node[1] BlendMode == AlphaCutout");

            Assert.Equal(BuiltInUiShaders.RadialFill, loadedMem.Nodes[2].ShaderName.ToString(), "Node[2] ShaderName preserved");
            Assert.Near(0.75f, loadedMem.Nodes[2].Style.ShaderParams.X, 1e-4f, "Node[2] ShaderParams.X");
            Assert.Near(-1f, loadedMem.Nodes[2].Style.ShaderParams.W, 1e-4f, "Node[2] ShaderParams.W");
            Assert.Equal((byte)SpriteBlendMode.Additive, (byte)loadedMem.Nodes[2].Style.BlendMode, "Node[2] BlendMode == Additive");

            string uiPath = Path.Combine(tempDir, "shader_roundtrip.ui.json");
            UiLayoutSystem.SaveToFile(uiPath, in srcAsset, indented: true);
            Assert.True(UiLayoutSystem.TryLoadFromFile(uiPath, ref arena, out UiLayoutAsset loadedFile, out string fileErr), $"TryLoadFromFile succeeded ({fileErr})");
            Assert.Equal(3, loadedFile.NodeCount, "File round-trip node count == 3");
            Assert.Equal("assets/shaders/gold_text.hlsl", loadedFile.Nodes[1].TextShaderName.ToString(), "File round-trip TextShaderName preserved");
            Assert.Equal((byte)SpriteBlendMode.Additive, (byte)loadedFile.Nodes[2].Style.BlendMode, "File round-trip BlendMode == Additive");

            // 2. Legacy omission fallback (100% backward compatible)
            ReadOnlySpan<byte> legacyJson = """
            {
              "schemaVersion": 1,
              "name": "legacy_no_shaders",
              "referenceWidth": 1280,
              "referenceHeight": 720,
              "nodes": [
                {
                  "id": "legacy_panel",
                  "name": "LegacyPanel",
                  "parentIndex": -1,
                  "kind": "Container",
                  "style": {
                    "direction": "Column",
                    "width": { "mode": "Fixed", "value": 320 },
                    "height": { "mode": "Fixed", "value": 180 }
                  }
                }
              ]
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(legacyJson, ref arena, out UiLayoutAsset legacy, out string legacyErr), $"Legacy .ui.json loads ({legacyErr})");
            Assert.Equal(0, legacy.Nodes[0].ShaderName.Length, "Legacy ShaderName defaults to empty");
            Assert.Equal(0, legacy.Nodes[0].TextShaderName.Length, "Legacy TextShaderName defaults to empty");
            Assert.True(!legacy.Nodes[0].Style.CustomShader.IsValid, "Legacy CustomShader defaults to Invalid");
            Assert.True(!legacy.Nodes[0].Style.TextCustomShader.IsValid, "Legacy TextCustomShader defaults to Invalid");
            Assert.Near(0f, legacy.Nodes[0].Style.ShaderParams.X, 1e-6f, "Legacy ShaderParams.X == 0");
            Assert.Near(0f, legacy.Nodes[0].Style.ShaderParams.Y, 1e-6f, "Legacy ShaderParams.Y == 0");
            Assert.Near(0f, legacy.Nodes[0].Style.ShaderParams.Z, 1e-6f, "Legacy ShaderParams.Z == 0");
            Assert.Near(0f, legacy.Nodes[0].Style.ShaderParams.W, 1e-6f, "Legacy ShaderParams.W == 0");
            Assert.Equal((byte)SpriteBlendMode.AlphaBlend, (byte)legacy.Nodes[0].Style.BlendMode, "Legacy BlendMode defaults to AlphaBlend");

            // 3. Case-insensitive blendMode strings
            ReadOnlySpan<byte> caseJson = """
            {
              "schemaVersion": 1,
              "nodes": [
                { "id": "b0", "kind": "Container", "style": { "blendMode": "alphablend" } },
                { "id": "b1", "kind": "Container", "style": { "blendMode": "ALPHACUTOUT" } },
                { "id": "b2", "kind": "Container", "style": { "blendMode": "aDdItIvE" } }
              ]
            }
            """u8;
            Assert.True(UiLayoutSystem.TryLoadFromBytes(caseJson, ref arena, out UiLayoutAsset caseAsset, out string caseErr), $"Case-insensitive blendMode loads ({caseErr})");
            Assert.Equal((byte)SpriteBlendMode.AlphaBlend, (byte)caseAsset.Nodes[0].Style.BlendMode, "alphablend parsed");
            Assert.Equal((byte)SpriteBlendMode.AlphaCutout, (byte)caseAsset.Nodes[1].Style.BlendMode, "ALPHACUTOUT parsed");
            Assert.Equal((byte)SpriteBlendMode.Additive, (byte)caseAsset.Nodes[2].Style.BlendMode, "aDdItIvE parsed");

            // 4. Invalid shader/shaderParams/blendMode fail cleanly with exact LinearArena rollback
            string[] invalidPayloads =
            {
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"shader\":123}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Label\",\"textShader\":true}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"shaderParams\":[1,2,3]}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"shaderParams\":[1,2,3,4,5]}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"shaderParams\":[1,2,\"bad\",4]}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"shaderParams\":[1e40,0,0,0]}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"shaderParams\":\"bad\"}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"blendMode\":\"Multiply\"}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"blendMode\":99}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"blendMode\":true}}]}",
                "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"n\",\"kind\":\"Container\",\"style\":{\"blendMode\":null}}]}",
            };

            for (int i = 0; i < invalidPayloads.Length; i++)
            {
                nuint offsetBefore = arena.Offset;
                byte[] utf8 = Encoding.UTF8.GetBytes(invalidPayloads[i]);
                bool ok = UiLayoutSystem.TryLoadFromBytes(utf8, ref arena, out _, out string err);
                Assert.True(!ok, $"Invalid shader payload #{i} rejected");
                Assert.True(!string.IsNullOrEmpty(err), $"Invalid shader payload #{i} returned diagnostic error");
                Assert.Equal((ulong)offsetBefore, (ulong)arena.Offset, $"Invalid shader payload #{i} rolled back LinearArena");
            }

            // 5. Non-finite ShaderParams & invalid BlendMode enum sanitize cleanly during SerializeToUtf8
            UiLayoutNodeData* dirtyNode = arena.Alloc<UiLayoutNodeData>(1, 64);
            dirtyNode[0] = new UiLayoutNodeData
            {
                Id = StringId.Hash("dirty"),
                IdText = FixedString64.From("dirty"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                Style = UiStyle.DefaultPanel(),
                Visible = 1,
            };
            dirtyNode[0].Style.ShaderParams = new Vec4(float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2.5f);
            dirtyNode[0].Style.BlendMode = (SpriteBlendMode)200;

            UiLayoutAsset dirtyAsset = new UiLayoutAsset
            {
                SchemaVersion = 1,
                Name = FixedString64.From("dirty_shaders"),
                ReferenceWidth = 1280f,
                ReferenceHeight = 720f,
                ScaleMode = UiScaleMode.Expand,
                ScaleMatch = 1f,
                Nodes = dirtyNode,
                NodeCount = 1,
            };

            byte[] dirtyBytes = UiLayoutSystem.SerializeToUtf8(in dirtyAsset, indented: false);
            Assert.True(UiLayoutSystem.TryLoadFromBytes(dirtyBytes, ref arena, out UiLayoutAsset sanitized, out string sanErr), $"Sanitized shader layout reloads ({sanErr})");
            Assert.Near(0f, sanitized.Nodes[0].Style.ShaderParams.X, 1e-6f, "NaN ShaderParams.X sanitized to 0");
            Assert.Near(0f, sanitized.Nodes[0].Style.ShaderParams.Y, 1e-6f, "Inf ShaderParams.Y sanitized to 0");
            Assert.Near(0f, sanitized.Nodes[0].Style.ShaderParams.Z, 1e-6f, "-Inf ShaderParams.Z sanitized to 0");
            Assert.Near(2.5f, sanitized.Nodes[0].Style.ShaderParams.W, 1e-4f, "Finite ShaderParams.W preserved");
            Assert.Equal((byte)SpriteBlendMode.AlphaBlend, (byte)sanitized.Nodes[0].Style.BlendMode, "Invalid BlendMode sanitized to AlphaBlend");
        }
        finally
        {
            arena.Dispose();
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                }
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UiLayoutShader JSON round-trip test zero native leaks");
    }

    private static void TestRenderResolutionPoolIsolationAndZeroGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        EngineAllocators alloc = EngineAllocators.Create(8 * 1024 * 1024, 1 * 1024 * 1024, 1 * 1024 * 1024, 256 * 1024);
        LinearArena bundleArena = LinearArena.Create(2 * 1024 * 1024);
        LinearArena layoutArena = LinearArena.Create(512 * 1024);
        BundleId bundleId = BundleId.Create(91u, 1u);

        try
        {
            EngineWorld world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 512, maxParticles: 64);
            SceneId uiScene = SceneId.Create(21u, 1u);
            CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f, uiScene, depthOrder: 100, layerMask: 1u << 31);

            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("sh_ui_white"));
            FontHandle uiFont = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("sh_ui_font"), 32f, 512, 6);

            SpriteRegionData iconRegion = new SpriteRegionData
            {
                Name = StringId.Hash("ui/star_icon"),
                OwnerBundle = bundleId,
                AtlasTexture = whiteTex,
                UvRect = new Vec4(0f, 0f, 0.5f, 0.5f),
                PixelSize = new Vec2(64f, 64f),
                SliceBorders = default,
                Valid = 1,
            };
            AssetSystem.RegisterSpriteRegion(ref world.Assets, in iconRegion);

            // Register mock valid ShaderHandles in AssetRegistry
            ShaderHandle hRounded = ShaderHandle.Create(5u, 1u);
            ShaderHandle hSheen = ShaderHandle.Create(6u, 1u);
            ShaderHandle hTextGold = ShaderHandle.Create(7u, 1u);
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.RoundedPanelId, hRounded), "Register rounded panel shader");
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.SheenId, hSheen), "Register sheen shader");
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, StringId.Hash("custom/gold_text"), hTextGold), "Register custom text shader");

            UiContext ui = UiContext.Create(ref alloc.Persistent, whiteTex, uiFont, maxNodes: 256, maxWidgets: 256);

            // Build layout exercising: Container (bg shader), Image (sprite shader + Additive),
            // Button (bg shader + textShader + AlphaCutout + Focus bar), ProgressBar, Slider, Toggle, Label (no textShader)
            const int NodeCount = 7;
            UiLayoutNodeData* nodes = layoutArena.Alloc<UiLayoutNodeData>(NodeCount, 64);

            UiStyle rootStyle = UiStyle.DefaultPanel(new ColorF(0.1f, 0.14f, 0.22f, 0.95f));
            rootStyle.Width = UiSize.Fixed(600f);
            rootStyle.Height = UiSize.Fixed(500f);
            rootStyle.ShaderParams = new Vec4(14f, 2f, 0.4f, 0.15f);
            rootStyle.BlendMode = SpriteBlendMode.AlphaBlend;
            nodes[0] = new UiLayoutNodeData
            {
                Id = StringId.Hash("panel_root"),
                IdText = FixedString64.From("panel_root"),
                ParentIndex = -1,
                Kind = UiNodeKind.Container,
                Style = rootStyle,
                ShaderName = FixedString256.From(BuiltInUiShaders.RoundedPanel),
                Visible = 1,
            };

            UiStyle imgStyle = UiStyle.DefaultContainer();
            imgStyle.Width = UiSize.Fixed(64f);
            imgStyle.Height = UiSize.Fixed(64f);
            imgStyle.BackgroundColor = ColorF.White;
            imgStyle.ShaderParams = new Vec4(0.8f, 0.2f, 0.6f, 0.4f);
            imgStyle.BlendMode = SpriteBlendMode.Additive;
            nodes[1] = new UiLayoutNodeData
            {
                Id = StringId.Hash("img_badge"),
                IdText = FixedString64.From("img_badge"),
                ParentIndex = 0,
                Kind = UiNodeKind.Image,
                AtlasRegionName = FixedString256.From("ui/star_icon"),
                ShaderName = FixedString256.From(BuiltInUiShaders.Sheen),
                Style = imgStyle,
                Visible = 1,
            };

            UiStyle btnStyle = UiStyle.DefaultButton(default);
            btnStyle.Width = UiSize.Fixed(220f);
            btnStyle.Height = UiSize.Fixed(48f);
            btnStyle.ShaderParams = new Vec4(0.55f, 0.16f, 0.48f, 0.3f);
            btnStyle.BlendMode = SpriteBlendMode.AlphaCutout;
            nodes[2] = new UiLayoutNodeData
            {
                Id = StringId.Hash("btn_hero"),
                IdText = FixedString64.From("btn_hero"),
                ParentIndex = 0,
                Kind = UiNodeKind.Button,
                Text = FixedString256.From("PLAY"),
                ShaderName = FixedString256.From(BuiltInUiShaders.Sheen),
                TextShaderName = FixedString256.From("custom/gold_text"),
                Style = btnStyle,
                Visible = 1,
            };

            UiStyle barStyle = UiStyle.DefaultProgressBar(240f, 20f);
            barStyle.ShaderParams = new Vec4(8f, 1f, 0.2f, 0f);
            nodes[3] = new UiLayoutNodeData
            {
                Id = StringId.Hash("bar_charge"),
                IdText = FixedString64.From("bar_charge"),
                ParentIndex = 0,
                Kind = UiNodeKind.ProgressBar,
                ShaderName = FixedString256.From(BuiltInUiShaders.RoundedPanel),
                Style = barStyle,
                MinValue = 0f,
                MaxValue = 1f,
                DefaultFloat = 0.6f,
                Visible = 1,
            };

            UiStyle sliderStyle = UiStyle.DefaultProgressBar(240f, 20f);
            sliderStyle.ShaderParams = new Vec4(6f, 0f, 0f, 0f);
            nodes[4] = new UiLayoutNodeData
            {
                Id = StringId.Hash("sld_vol"),
                IdText = FixedString64.From("sld_vol"),
                ParentIndex = 0,
                Kind = UiNodeKind.Slider,
                ShaderName = FixedString256.From(BuiltInUiShaders.RoundedPanel),
                Style = sliderStyle,
                MinValue = 0f,
                MaxValue = 1f,
                DefaultFloat = 0.5f,
                Visible = 1,
            };

            UiStyle toggleStyle = UiStyle.DefaultButton(default);
            toggleStyle.Width = UiSize.Fixed(220f);
            toggleStyle.Height = UiSize.Fixed(36f);
            toggleStyle.ShaderParams = new Vec4(8f, 1f, 0.25f, 0f);
            nodes[5] = new UiLayoutNodeData
            {
                Id = StringId.Hash("tgl_fx"),
                IdText = FixedString64.From("tgl_fx"),
                ParentIndex = 0,
                Kind = UiNodeKind.Toggle,
                Text = FixedString256.From("Bloom"),
                ShaderName = FixedString256.From(BuiltInUiShaders.RoundedPanel),
                Style = toggleStyle,
                DefaultBool = 1,
                Visible = 1,
            };

            UiStyle lblStyle = UiStyle.DefaultLabel(default);
            lblStyle.ShaderParams = new Vec4(9f, 9f, 9f, 9f); // Must NOT leak into TextData when TextCustomShader is Invalid!
            nodes[6] = new UiLayoutNodeData
            {
                Id = StringId.Hash("lbl_plain"),
                IdText = FixedString64.From("lbl_plain"),
                ParentIndex = 0,
                Kind = UiNodeKind.Label,
                Text = FixedString256.From("Plain"),
                Style = lblStyle,
                Visible = 1,
            };

            UiLayoutAsset asset = new UiLayoutAsset
            {
                SchemaVersion = 1,
                Name = FixedString64.From("shader_pool_test"),
                ReferenceWidth = 1280f,
                ReferenceHeight = 720f,
                ScaleMode = UiScaleMode.Expand,
                ScaleMatch = 1f,
                Nodes = nodes,
                NodeCount = NodeCount,
            };

            UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in asset);

            // Force focus onto btn_hero so the focus highlight bar sprite is emitted too
            ui.FocusedId = StringId.Hash("btn_hero");
            InputState input = default;
            input.BeginFrame();

            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            // Expected sprite emission order:
            // [0] panel_root bg (hRounded, AlphaBlend, (14,2,0.4,0.15))
            // [1] img_badge Image (hSheen, Additive, (0.8,0.2,0.6,0.4))
            // [2] btn_hero bg (hSheen, AlphaCutout, (0.55,0.16,0.48,0.3))
            // [3] btn_hero focus bar (Invalid, AlphaBlend, default)
            // [4] bar_charge bg (hRounded)
            // [5] bar_charge fill (Invalid, AlphaBlend, default)
            // [6] sld_vol bg (hRounded)
            // [7] sld_vol fill (Invalid, AlphaBlend, default)
            // [8] sld_vol knob (Invalid, AlphaBlend, default)
            // [9] tgl_fx bg (hRounded)
            // [10] tgl_fx checkbox (Invalid, AlphaBlend, default)
            Assert.Equal(11, ui.PoolSpriteAllocated, "Allocated 11 pooled sprites");

            SpriteData* sp0 = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[0]);
            SpriteData* sp1 = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[1]);
            SpriteData* sp2 = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[2]);
            SpriteData* spFocus = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[3]);
            SpriteData* spBarFill = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[5]);
            SpriteData* spSliderFill = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[7]);
            SpriteData* spSliderKnob = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[8]);
            SpriteData* spToggleBox = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[10]);

            Assert.True(sp0 != null && sp0->CustomShader == hRounded && sp0->BlendMode == SpriteBlendMode.AlphaBlend, "Panel bg got hRounded + AlphaBlend");
            Assert.Near(14f, sp0->CustomParams.X, 1e-4f, "Panel bg got ShaderParams.X");

            Assert.True(sp1 != null && sp1->CustomShader == hSheen && sp1->BlendMode == SpriteBlendMode.Additive, "Image got hSheen + Additive");
            Assert.Near(0.8f, sp1->CustomParams.X, 1e-4f, "Image got ShaderParams.X");

            Assert.True(sp2 != null && sp2->CustomShader == hSheen && sp2->BlendMode == SpriteBlendMode.AlphaCutout, "Button bg got hSheen + AlphaCutout");
            Assert.Near(0.55f, sp2->CustomParams.X, 1e-4f, "Button bg got ShaderParams.X");

            // Auxiliary sprites MUST NOT inherit widget custom shader / params / blend mode
            SpriteData*[] auxSprites = { spFocus, spBarFill, spSliderFill, spSliderKnob, spToggleBox };
            for (int a = 0; a < auxSprites.Length; a++)
            {
                Assert.True(auxSprites[a] != null, $"Auxiliary sprite #{a} exists");
                Assert.True(!auxSprites[a]->CustomShader.IsValid, $"Auxiliary sprite #{a} CustomShader == Invalid");
                Assert.Equal((byte)SpriteBlendMode.AlphaBlend, (byte)auxSprites[a]->BlendMode, $"Auxiliary sprite #{a} BlendMode == AlphaBlend");
                Assert.Near(0f, auxSprites[a]->CustomParams.X, 1e-6f, $"Auxiliary sprite #{a} CustomParams.X == 0");
                Assert.Near(0f, auxSprites[a]->CustomParams.Y, 1e-6f, $"Auxiliary sprite #{a} CustomParams.Y == 0");
                Assert.Near(0f, auxSprites[a]->CustomParams.Z, 1e-6f, $"Auxiliary sprite #{a} CustomParams.Z == 0");
                Assert.Near(0f, auxSprites[a]->CustomParams.W, 1e-6f, $"Auxiliary sprite #{a} CustomParams.W == 0");
            }

            // Text slots: [0] btn_hero (hTextGold + params), [1] tgl_fx (Invalid + default), [2] lbl_plain (Invalid + default)
            Assert.Equal(3, ui.PoolTextAllocated, "Allocated 3 pooled text slots");
            TextData* tdBtn = RenderComponentSystem.TryGetText(in world.RenderComponents, ui.PoolTextHandles[0]);
            TextData* tdTgl = RenderComponentSystem.TryGetText(in world.RenderComponents, ui.PoolTextHandles[1]);
            TextData* tdLbl = RenderComponentSystem.TryGetText(in world.RenderComponents, ui.PoolTextHandles[2]);

            Assert.True(tdBtn != null && tdBtn->CustomShader == hTextGold, "Button text got hTextGold");
            Assert.Near(0.55f, tdBtn->CustomParams.X, 1e-4f, "Button text got ShaderParams.X");
            Assert.True(tdTgl != null && !tdTgl->CustomShader.IsValid, "Toggle text CustomShader == Invalid");
            Assert.Near(0f, tdTgl->CustomParams.X, 1e-6f, "Toggle text did not leak sprite ShaderParams");
            Assert.True(tdLbl != null && !tdLbl->CustomShader.IsValid, "Plain label text CustomShader == Invalid");
            Assert.Near(0f, tdLbl->CustomParams.X, 1e-6f, "Plain label did not leak ShaderParams when TextCustomShader is Invalid");

            // Frame 2: Zero-GC steady-state loop verification (30 frames)
            for (int w = 0; w < 2; w++)
            {
                UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
                UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            }

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 30; f++)
            {
                UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
                UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "30-frame UiLayoutSystem shader resolution + SyncToWorld allocates 0 GC bytes");

            // Frame 3: Pool recycling isolation — switch ALL nodes off custom shaders & revert blendMode to AlphaBlend
            // (even keeping non-zero ShaderParams on styles!) and verify EVERY recycled sprite/text slot resets cleanly.
            for (int i = 0; i < NodeCount; i++)
            {
                nodes[i].ShaderName = default;
                nodes[i].TextShaderName = default;
                nodes[i].Style.BlendMode = SpriteBlendMode.AlphaBlend;
            }

            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            for (int s = 0; s < ui.PoolSpriteAllocated; s++)
            {
                SpriteData* sp = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[s]);
                Assert.True(sp != null, $"Recycled sprite slot {s} valid");
                Assert.True(!sp->CustomShader.IsValid, $"Recycled sprite slot {s} reset CustomShader to Invalid");
                Assert.Equal((byte)SpriteBlendMode.AlphaBlend, (byte)sp->BlendMode, $"Recycled sprite slot {s} reset BlendMode to AlphaBlend");
                Assert.Near(0f, sp->CustomParams.X, 1e-6f, $"Recycled sprite slot {s} reset CustomParams.X");
                Assert.Near(0f, sp->CustomParams.Y, 1e-6f, $"Recycled sprite slot {s} reset CustomParams.Y");
                Assert.Near(0f, sp->CustomParams.Z, 1e-6f, $"Recycled sprite slot {s} reset CustomParams.Z");
                Assert.Near(0f, sp->CustomParams.W, 1e-6f, $"Recycled sprite slot {s} reset CustomParams.W");
            }

            for (int t = 0; t < ui.PoolTextAllocated; t++)
            {
                TextData* td = RenderComponentSystem.TryGetText(in world.RenderComponents, ui.PoolTextHandles[t]);
                Assert.True(td != null, $"Recycled text slot {t} valid");
                Assert.True(!td->CustomShader.IsValid, $"Recycled text slot {t} reset CustomShader to Invalid");
                Assert.Near(0f, td->CustomParams.X, 1e-6f, $"Recycled text slot {t} reset CustomParams.X");
                Assert.Near(0f, td->CustomParams.Y, 1e-6f, $"Recycled text slot {t} reset CustomParams.Y");
                Assert.Near(0f, td->CustomParams.Z, 1e-6f, $"Recycled text slot {t} reset CustomParams.Z");
                Assert.Near(0f, td->CustomParams.W, 1e-6f, $"Recycled text slot {t} reset CustomParams.W");
            }

            // Frame 4: Built-in AlphaCutout without custom shader preserves ShaderParams.X as alpha cutoff threshold
            nodes[0].Style.BlendMode = SpriteBlendMode.AlphaCutout;
            nodes[0].Style.ShaderParams = new Vec4(0.35f, 0f, 0f, 0f);
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            SpriteData* spCutout = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[0]);
            Assert.True(spCutout != null && !spCutout->CustomShader.IsValid && spCutout->BlendMode == SpriteBlendMode.AlphaCutout, "AlphaCutout without custom shader preserves BlendMode");
            Assert.Near(0.35f, spCutout->CustomParams.X, 1e-4f, "AlphaCutout without custom shader preserves ShaderParams.X threshold");

            UiSystem.ClearWorldPool(ref ui, ref world);
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
        }
        finally
        {
            layoutArena.Dispose();
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UiLayoutShader render/pool isolation test zero native leaks");
    }

    private static void TestWhitespaceTrimmedShaderLookupZeroGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        EngineAllocators alloc = EngineAllocators.Create(8 * 1024 * 1024, 1 * 1024 * 1024, 1 * 1024 * 1024, 256 * 1024);
        LinearArena bundleArena = LinearArena.Create(2 * 1024 * 1024);
        LinearArena layoutArena = LinearArena.Create(256 * 1024);
        BundleId bundleId = BundleId.Create(92u, 1u);

        try
        {
            EngineWorld world = EngineWorld.Create(ref alloc.Persistent, maxEntities: 256, maxParticles: 32);
            SceneId uiScene = SceneId.Create(22u, 1u);
            CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f, uiScene, depthOrder: 100, layerMask: 1u << 31);

            TextureHandle whiteTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("trim_ui_white"));
            FontHandle uiFont = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundleId, StringId.Hash("trim_ui_font"), 32f, 512, 6);

            ShaderHandle hRounded = ShaderHandle.Create(15u, 1u);
            ShaderHandle hTextGold = ShaderHandle.Create(16u, 1u);
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, BuiltInUiShaders.RoundedPanelId, hRounded), "Register rounded panel shader");
            Assert.True(AssetSystem.RegisterShader(ref world.Assets, StringId.Hash("custom/gold_text"), hTextGold), "Register custom/gold_text shader");

            UiContext ui = UiContext.Create(ref alloc.Persistent, whiteTex, uiFont, maxNodes: 64, maxWidgets: 64);

            ReadOnlySpan<byte> paddedJson = """
            {
              "schemaVersion": 1,
              "name": "trimmed_shaders",
              "referenceWidth": 1280,
              "referenceHeight": 720,
              "nodes": [
                {
                  "id": "padded_root",
                  "kind": "Container",
                  "shader": "  builtin/ui_rounded_panel\t ",
                  "style": {
                    "width": { "mode": "Fixed", "value": 400 },
                    "height": { "mode": "Fixed", "value": 240 },
                    "backgroundColor": [0.2, 0.3, 0.4, 1.0],
                    "shaderParams": [12, 0, 0, 0]
                  },
                  "children": [
                    {
                      "id": "padded_btn",
                      "kind": "Button",
                      "text": "GO",
                      "shader": "\r\n builtin/ui_rounded_panel  ",
                      "textShader": "\t custom/gold_text \n",
                      "style": {
                        "width": { "mode": "Fixed", "value": 180 },
                        "height": { "mode": "Fixed", "value": 48 },
                        "backgroundColor": [0.2, 0.3, 0.4, 1.0],
                        "shaderParams": [8, 1, 0.2, 0]
                      }
                    },
                    {
                      "id": "whitespace_only",
                      "kind": "Container",
                      "shader": "   \t\r\n  ",
                      "style": {
                        "width": { "mode": "Fixed", "value": 100 },
                        "height": { "mode": "Fixed", "value": 40 },
                        "backgroundColor": [0.5, 0.5, 0.5, 1.0]
                      }
                    }
                  ]
                }
              ]
            }
            """u8;

            Assert.True(UiLayoutSystem.TryLoadFromBytes(paddedJson, ref layoutArena, out UiLayoutAsset asset, out string err), $"Padded shader .ui.json loads ({err})");
            UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in asset);

            InputState input = default;
            input.BeginFrame();

            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);

            Assert.Equal(3, ui.PoolSpriteAllocated, "3 sprites emitted (padded_root, padded_btn, whitespace_only)");
            Assert.Equal(1, ui.PoolTextAllocated, "1 text slot emitted (padded_btn)");

            SpriteData* spRoot = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[0]);
            SpriteData* spBtn = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[1]);
            SpriteData* spWs = RenderComponentSystem.TryGetSprite(in world.RenderComponents, ui.PoolSpriteHandles[2]);
            TextData* tdBtn = RenderComponentSystem.TryGetText(in world.RenderComponents, ui.PoolTextHandles[0]);

            Assert.True(spRoot != null && spRoot->CustomShader == hRounded, "Padded '  builtin/ui_rounded_panel\\t ' resolved to hRounded");
            Assert.True(spBtn != null && spBtn->CustomShader == hRounded, "Padded button shader resolved to hRounded");
            Assert.True(spWs != null && !spWs->CustomShader.IsValid, "Whitespace-only shader resolves to Invalid");
            Assert.True(tdBtn != null && tdBtn->CustomShader == hTextGold, "Padded '\\t custom/gold_text \\n' resolved to hTextGold");

            // Warm-up + 0-GC steady-state verification
            for (int w = 0; w < 2; w++)
            {
                UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
                UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            }

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 30; f++)
            {
                UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
                UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets);
                UiSystem.EndFrameAndLayout(ref ui, in input);
                UiSystem.SyncToWorld(ref ui, ref world, uiScene);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "Trimmed shader lookup allocates 0 GC bytes over 30 frames");

            UiSystem.ClearWorldPool(ref ui, ref world);
            AssetSystem.UnloadByBundle(ref world.Assets, bundleId);
        }
        finally
        {
            layoutArena.Dispose();
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UiLayoutShader trimmed lookup test zero native leaks");
    }
}
