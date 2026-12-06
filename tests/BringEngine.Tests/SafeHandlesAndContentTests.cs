using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BringEngine.Assets;
using BringEngine.Assets.Bundles;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Gltf;
using BringEngine.Core.Data;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Animation;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Scenes;
using BringEngine.Simulation.Tween;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;

namespace BringEngine.Tests;

public static unsafe class SafeHandlesAndContentTests
{
    private readonly struct TestItemDef
    {
        public readonly string Title;
        public readonly string Tooltip;
        public readonly int GoldCost;

        public TestItemDef(string title, string tooltip, int goldCost)
        {
            Title = title;
            Tooltip = tooltip;
            GoldCost = goldCost;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SceneStateA
    {
        public int Magic;
        public int FixedCount;
        public int SyncCount;
        public int UnloadCount;
        public byte WrongTypeCaught;
        public byte TryGetWrongReturnedFalse;
        public byte FixedWrongTypeCaught;
        public byte UnloadWrongTypeCaught;
        public byte RefsValid;
        public FontHandle Font;
        public UiContext Ui;
        public byte UiReady;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SceneStateB
    {
        public long OtherField;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NullSceneReport
    {
        public byte NullGetThrew;
        public byte NullTryReturnedFalse;
    }

    private static NullSceneReport s_nullReport;
    private static int s_cancelledTweenCompleteCount;

    private static void OnCancelledTweenComplete(uint userData)
    {
        s_cancelledTweenCompleteCount++;
    }

    public static void RunAll()
    {
        Console.WriteLine("\n=== Safe Handles, Typed SceneContext & Cold Content Tests ===");
        Assert.Run("ContentTableAndStringTable_CreateJsonLookupMissingAndZeroGc", &TestContentTableAndStringTable);
        Assert.Run("HandleSafeMutations_SpritesTextMaterialsCamerasParticlesAnim_StaleAndZeroGc", &TestHandleSafeMutations);
        Assert.Run("HandleSafeTweens_SpriteTextMaterial_AnimateAndAutoKillOnDestroyOrUnload", &TestHandleSafeTweensAndAutoKill);
        Assert.Run("TypedSceneContext_ValidTypeMismatchNullAndLegacyUntyped", &TestTypedSceneContext);
    }

    private static void TestContentTableAndStringTable()
    {
        // 1. ContentTable<T> with managed string fields (0-OOP, 0-unsafe cold content!)
        var entries = new ContentEntry<TestItemDef>[]
        {
            new("item.sword", new TestItemDef("Iron Blade", "Deals 12 damage.", 50)),
            new("item.potion", new TestItemDef("Red Vial", "Restores 35 HP.", 20)),
            new("item.sword", new TestItemDef("Steel Blade", "Deals 18 damage.", 85)), // duplicate overwrites
            new(StringId.Empty, new TestItemDef("Ignored", "Empty key ignored", 0)),
        };

        ContentTable<TestItemDef> emptyItems = ContentTable<TestItemDef>.Empty;
        Assert.True(emptyItems.IsEmpty && emptyItems.Count == 0 && emptyItems.Values.IsEmpty, "Empty ContentTable invariants hold");

        ContentTable<TestItemDef> items = ContentTable<TestItemDef>.Create(entries);
        Assert.Equal(2, items.Count, "Duplicate key overwritten and empty key ignored");
        Assert.Equal(2, items.Values.Length, "Values span exposes exact deduplicated count");
        Assert.True(!items.IsEmpty, "Table is non-empty");

        StringId swordId = StringId.Hash("item.sword");
        StringId potionId = StringId.Hash("item.potion");
        StringId missingId = StringId.Hash("item.missing");

        Assert.True(items.ContainsKey(swordId), "ContainsKey returns true for existing key");
        Assert.True(!items.ContainsKey(missingId), "ContainsKey returns false for missing key");
        Assert.True(items.TryGet(swordId, out TestItemDef sword), "TryGet finds overwritten sword");
        Assert.Equal("Steel Blade", sword.Title, "Last write wins for duplicate key");
        Assert.Equal(85, sword.GoldCost, "Overwritten value stored");
        Assert.True(items.TryGet("item.potion", out TestItemDef potion) && potion.GoldCost == 20, "TryGet by ReadOnlySpan<char> works");
        Assert.True(!items.TryGet(missingId, out _), "Missing key returns false");

        int swordIdx = items.FindIndex(swordId);
        Assert.True(swordIdx >= 0 && items.GetByIndex(swordIdx).GoldCost == 85, "FindIndex + GetByIndex matches");
        Assert.Equal(-1, items.FindIndex(missingId), "FindIndex returns -1 for missing key");

        bool oobNegThrew = false;
        try
        {
            _ = items.GetByIndex(-1);
        }
        catch (ArgumentOutOfRangeException)
        {
            oobNegThrew = true;
        }

        Assert.True(oobNegThrew, "GetByIndex(-1) throws ArgumentOutOfRangeException");

        bool oobThrew = false;
        try
        {
            _ = items.GetByIndex(99);
        }
        catch (ArgumentOutOfRangeException)
        {
            oobThrew = true;
        }

        Assert.True(oobThrew, "GetByIndex throws ArgumentOutOfRangeException out of range");

        // 2. StringTable.Create & StringTable.FromJson edge cases (BOM, comments, trailing commas, duplicates, truncation, trailing garbage)
        StringTable directStrings = StringTable.Create(new ContentEntry<string>[]
        {
            new("direct.a", "Alpha"),
            new("direct.b", "Beta"),
        });
        Assert.Equal(2, directStrings.Count, "StringTable.Create stores direct entries");
        Assert.True(directStrings.Get("direct.a").SequenceEqual("Alpha"), "StringTable.Create lookup works");

        Assert.True(StringTable.FromJson(ReadOnlySpan<byte>.Empty).IsEmpty, "Empty JSON span returns StringTable.Empty");
        Assert.True(StringTable.FromJson(new byte[] { 0xEF, 0xBB, 0xBF }).IsEmpty, "BOM-only JSON returns StringTable.Empty");
        Assert.True(StringTable.FromJson("{}"u8).IsEmpty, "Empty JSON object returns StringTable.Empty");

        StringTable trailingCommentTable = StringTable.FromJson("""{ "a": "first", "a": "second", "": "ignored", "empty_val": "" } // trailing comment"""u8);
        Assert.Equal(2, trailingCommentTable.Count, "Duplicate key overwrote, empty key ignored, empty value kept");
        Assert.True(trailingCommentTable.Get("a").SequenceEqual("second"), "Duplicate JSON key uses last value");
        Assert.True(trailingCommentTable.TryGet("empty_val", out ReadOnlySpan<char> emptyVal) && emptyVal.IsEmpty, "Empty string value preserved");

        byte[] bom = new byte[] { 0xEF, 0xBB, 0xBF };
        byte[] jsonBody = Encoding.UTF8.GetBytes("""
        {
          // Localized HUD strings
          "hud.title": "BRING ARENA",
          "hud.turkish": "Merhaba dünya! Şampiyon",
          "ignored_obj": { "nested": 123 },
          "ignored_arr": [1, 2, 3],
          "ignored_num": 42,
        }
        """);
        byte[] jsonWithBom = new byte[bom.Length + jsonBody.Length];
        bom.CopyTo(jsonWithBom, 0);
        jsonBody.CopyTo(jsonWithBom, bom.Length);

        StringTable strings = StringTable.FromJson(jsonWithBom);
        Assert.Equal(2, strings.Count, "StringTable parsed 2 string keys and ignored non-string fields");

        StringId titleId = StringId.Hash("hud.title");
        StringId turkishId = StringId.Hash("hud.turkish");
        Assert.True(strings.Get(titleId).SequenceEqual("BRING ARENA"), "StringTable.Get returns exact title span");
        Assert.True(strings.Get(turkishId).SequenceEqual("Merhaba dünya! Şampiyon"), "StringTable preserves UTF-8 Unicode");
        Assert.True(strings.Get(missingId, "FALLBACK").SequenceEqual("FALLBACK"), "StringTable.Get returns fallback for missing key");
        Assert.True(!strings.TryGet(missingId, out ReadOnlySpan<char> emptySpan) && emptySpan.IsEmpty, "TryGet returns false and empty span for missing key");

        byte[][] malformedJsonCases = new byte[][]
        {
            "[1, 2, 3]"u8.ToArray(),
            "   "u8.ToArray(),
            "{ \"a\": \"b\""u8.ToArray(),
            "{ \"a\": \"b\", \"c\""u8.ToArray(),
            "{ \"a\": \"b\" } garbage"u8.ToArray(),
            "{ \"a\": \"b\" } {}"u8.ToArray(),
        };
        for (int c = 0; c < malformedJsonCases.Length; c++)
        {
            bool threw = false;
            try
            {
                _ = StringTable.FromJson(malformedJsonCases[c]);
            }
            catch (JsonException)
            {
                threw = true;
            }

            Assert.True(threw, $"StringTable.FromJson rejects malformed case #{c}");
        }

        // 3. Zero-GC hot-path read verification
        int accum = 0;
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            if (items.TryGet(swordId, out TestItemDef it))
            {
                accum += it.GoldCost;
            }

            ReadOnlySpan<char> label = strings.Get(turkishId);
            accum += label.Length;
        }

        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(accum > 0, "Accumulated lookup results");
        Assert.Equal(0L, gcAfter - gcBefore, "ContentTable and StringTable hot lookups allocate 0 bytes on GC heap");
    }

    private static void TestHandleSafeMutations()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        try
        {
            BundleId bId = BundleId.Create(1, 1);
            SceneId sc = SceneId.Create(1, 1);

            // Spawn sprite + text + camera + emitter + sprite anim + glTF material
            EntityId ent = EntitySystem.Spawn(ref world.Entities, sc);
            TransformSystem.Add(ref world.Transforms, ent, Vec3.Zero);

            SpriteHandle spH = RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = ent,
                OwnerScene = sc,
                Size = Vec2.One,
                Color = ColorF.White,
                Visible = 1,
            });

            FontHandle fontH = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bId, StringId.Hash("safe_font"), 32f, 512, 4);
            TextData td = RenderComponentSystem.DefaultHudText(ent, fontH, "Hello", sc);
            TextHandle txtH = RenderComponentSystem.AddText(ref world.RenderComponents, in td);

            var boxSpec = GlbBuilder.CreateBoxSpec(Vec3.One, ColorF.White);
            byte[] boxGlb = GlbBuilder.BuildGlb(in boxSpec, includeDemoAnimation: false);
            GltfHandle gltfH = GltfLoader.LoadFromMemory(boxGlb, null, ref bundleArena, ref alloc.Scratch, ref world.Assets, ref world.Animations, bId, StringId.Hash("safe_box"));
            Assert.True(AssetSystem.TryGetGltfPrimaryMaterial(in world.Assets, gltfH, out MaterialHandle matH), "TryGetGltfPrimaryMaterial returned valid material handle");

            CameraHandle camH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(0, 2, 5), Vec3.Zero, 60f, 0.1f, 100f, sc);
            var emCfg = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 42);
            EmitterHandle emH = ParticleSystem.CreateEmitter(ref world.Particles, in emCfg, sc);

            SpriteAnimClipHandle clipH = AnimationSystem.RegisterSpriteClip(ref world.Animations, new SpriteAnimClipData
            {
                Name = StringId.Hash("safe_anim"),
                StartFrame = 0,
                FrameCount = 4,
                Columns = 4,
                Rows = 1,
                Fps = 10f,
                Loop = 1,
            });
            SpriteAnimPlayerHandle animH = AnimationSystem.AddSpritePlayer(ref world.Animations, ent, clipH, sc);

            // Mutate via handle-safe setters
            Assert.True(RenderComponentSystem.SetSpriteColor(ref world.RenderComponents, spH, ColorF.Cyan), "SetSpriteColor succeeded");
            Assert.True(RenderComponentSystem.SetSpriteSize(ref world.RenderComponents, spH, new Vec2(3f, 4f)), "SetSpriteSize succeeded");
            Assert.True(RenderComponentSystem.SetSpriteUvRect(ref world.RenderComponents, spH, new Vec4(0.25f, 0f, 0.25f, 0.5f)), "SetSpriteUvRect succeeded");
            Assert.True(RenderComponentSystem.SetSpriteVisible(ref world.RenderComponents, spH, false), "SetSpriteVisible succeeded");
            Assert.True(RenderComponentSystem.SetSpriteClipRect(ref world.RenderComponents, spH, new Vec4(10f, 20f, 300f, 200f), true), "SetSpriteClipRect succeeded");
            Assert.True(RenderComponentSystem.SetSpriteCustomParams(ref world.RenderComponents, spH, new Vec4(1f, 2f, 3f, 4f)), "SetSpriteCustomParams succeeded");
            Assert.True(RenderComponentSystem.TryReadSprite(in world.RenderComponents, spH, out SpriteData spCopy), "TryReadSprite succeeded");
            Assert.Near(ColorF.Cyan.G, spCopy.Color.G, 1e-5f, "Sprite Color updated");
            Assert.Near(3f, spCopy.Size.X, 1e-5f, "Sprite Size.X updated");
            Assert.Near(0.25f, spCopy.UvRect.X, 1e-5f, "Sprite UvRect.X updated");
            Assert.Equal((byte)0, spCopy.Visible, "Sprite Visible updated");
            Assert.Equal((byte)1, spCopy.HasClipRect, "Sprite HasClipRect updated");
            Assert.Near(2f, spCopy.CustomParams.Y, 1e-5f, "Sprite CustomParams.Y updated");
            Assert.True(RenderComponentSystem.SetSpriteClipRect(ref world.RenderComponents, spH, default, enabled: false), "SetSpriteClipRect disable succeeded");
            Assert.True(RenderComponentSystem.TryReadSprite(in world.RenderComponents, spH, out spCopy) && spCopy.HasClipRect == 0, "Sprite HasClipRect cleared on disable");

            Assert.True(RenderComponentSystem.SetTextColor(ref world.RenderComponents, txtH, ColorF.Gold), "SetTextColor solid succeeded");
            Assert.True(RenderComponentSystem.SetTextScale(ref world.RenderComponents, txtH, 0.75f), "SetTextScale succeeded");
            Assert.True(RenderComponentSystem.SetTextVisible(ref world.RenderComponents, txtH, false), "SetTextVisible succeeded");
            Assert.True(RenderComponentSystem.SetTextClipRect(ref world.RenderComponents, txtH, new Vec4(0f, 0f, 640f, 360f), true), "SetTextClipRect succeeded");
            Assert.True(RenderComponentSystem.TryReadText(in world.RenderComponents, txtH, out TextData txtCopy), "TryReadText succeeded");
            Assert.Near(ColorF.Gold.R, txtCopy.Color.R, 1e-5f, "Text Color updated");
            Assert.Near(ColorF.Gold.G, txtCopy.SecondaryColor.G, 1e-5f, "SetTextColor solid updated SecondaryColor to match Color");
            Assert.Near(0.75f, txtCopy.FontScale, 1e-5f, "Text FontScale updated");
            Assert.Equal((byte)0, txtCopy.Visible, "Text Visible updated");
            Assert.Equal((byte)1, txtCopy.HasClipRect, "Text HasClipRect updated");
            Assert.True(RenderComponentSystem.SetTextColor(ref world.RenderComponents, txtH, ColorF.Red, ColorF.Blue), "SetTextColor gradient succeeded");
            Assert.True(RenderComponentSystem.SetTextClipRect(ref world.RenderComponents, txtH, default, enabled: false), "SetTextClipRect disable succeeded");
            Assert.True(RenderComponentSystem.TryReadText(in world.RenderComponents, txtH, out txtCopy), "TryReadText after gradient/disable");
            Assert.Near(1f, txtCopy.Color.R, 1e-5f, "Gradient primary Color set");
            Assert.Near(1f, txtCopy.SecondaryColor.B, 1e-5f, "Gradient SecondaryColor set");
            Assert.Equal((byte)0, txtCopy.HasClipRect, "Text HasClipRect cleared on disable");

            ShaderHandle fakeSh = ShaderHandle.Create(2, 1);
            Assert.True(AssetSystem.SetMaterialBaseColor(ref world.Assets, matH, ColorF.Magenta), "SetMaterialBaseColor succeeded");
            Assert.True(AssetSystem.SetMaterialEmissive(ref world.Assets, matH, new Vec3(1f, 2f, 3f)), "SetMaterialEmissive succeeded");
            Assert.True(AssetSystem.SetMaterialCustomShader(ref world.Assets, matH, fakeSh), "SetMaterialCustomShader succeeded");
            Assert.True(AssetSystem.SetMaterialAlphaMode(ref world.Assets, matH, MaterialAlphaMode.Mask, 0.35f), "SetMaterialAlphaMode succeeded");
            Assert.True(AssetSystem.SetMaterialCustomParams(ref world.Assets, matH, new Vec4(5f, 6f, 7f, 8f)), "SetMaterialCustomParams succeeded");
            Assert.True(AssetSystem.TryReadMaterial(in world.Assets, matH, out MaterialAssetData matCopy), "TryReadMaterial succeeded");
            Assert.Near(ColorF.Magenta.R, matCopy.BaseColorFactor.R, 1e-5f, "Material BaseColorFactor updated");
            Assert.Equal(fakeSh, matCopy.CustomShader, "Material CustomShader updated");
            Assert.Near(2f, matCopy.EmissiveFactor.Y, 1e-5f, "Material EmissiveFactor updated");
            Assert.True(matCopy.AlphaMode == MaterialAlphaMode.Mask, "Material AlphaMode updated");
            Assert.Near(0.35f, matCopy.AlphaCutoff, 1e-5f, "Material AlphaCutoff updated");
            Assert.Near(7f, matCopy.CustomParams.Z, 1e-5f, "Material CustomParams.Z updated");

            Assert.True(CameraSystem.SetPositionAndTarget(ref world.Cameras, camH, new Vec3(1f, 2f, 3f), new Vec3(4f, 5f, 6f)), "SetPositionAndTarget succeeded");
            Assert.True(CameraSystem.SetClearColor(ref world.Cameras, camH, ColorF.Red), "SetClearColor succeeded");
            Assert.True(CameraSystem.SetFollowTarget(ref world.Cameras, camH, ent, new Vec3(0f, 8f, 10f), new Vec3(0f, 1f, 0f), 5f), "SetFollowTarget succeeded");
            Assert.True(CameraSystem.SetEnabled(ref world.Cameras, camH, false), "SetEnabled succeeded");
            Assert.True(CameraSystem.TryReadCamera(in world.Cameras, camH, out CameraData camCopy), "TryReadCamera succeeded");
            Assert.Near(1f, camCopy.Position.X, 1e-5f, "Camera Position updated");
            Assert.Near(6f, camCopy.LookTarget.Z, 1e-5f, "Camera LookTarget updated");
            Assert.Near(ColorF.Red.R, camCopy.ClearColor.R, 1e-5f, "Camera ClearColor updated");
            Assert.True(camCopy.Mode == CameraMode.FollowTarget, "Camera Mode updated");
            Assert.Equal(ent, camCopy.TargetEntity, "Camera TargetEntity updated");
            Assert.Equal((byte)0, camCopy.Enabled, "Camera Enabled updated");

            Assert.True(ParticleSystem.SetEmitterPosition(ref world.Particles, emH, new Vec3(3f, 4f, 5f)), "SetEmitterPosition succeeded");
            Assert.True(ParticleSystem.SetEmitterEnabled(ref world.Particles, emH, false), "SetEmitterEnabled succeeded");
            Assert.True(ParticleSystem.BurstAt(ref world.Particles, emH, new Vec3(9f, 8f, 7f), 12), "BurstAt succeeded");
            ParticleEmitterData* emCheck = ParticleSystem.TryGetEmitter(in world.Particles, emH);
            Assert.True(emCheck != null && emCheck->Enabled == 0 && emCheck->PendingBurst == 12, "Emitter Enabled and PendingBurst updated");
            Assert.Near(9f, emCheck->Position.X, 1e-5f, "BurstAt updated emitter position");
            Assert.True(AnimationSystem.TryGetSpriteCurrentUvRect(in world.Animations, animH, out Vec4 uvRect) && uvRect.Z > 0f, "TryGetSpriteCurrentUvRect succeeded");

            // Zero-GC hot mutation loop
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                RenderComponentSystem.SetSpriteSize(ref world.RenderComponents, spH, new Vec2(1f + i * 0.01f, 1f));
                AssetSystem.SetMaterialCustomParams(ref world.Assets, matH, new Vec4(i, 0f, 0f, 0f));
                CameraSystem.SetPositionAndTarget(ref world.Cameras, camH, new Vec3(i, 2f, 5f), Vec3.Zero);
                ParticleSystem.BurstAt(ref world.Particles, emH, Vec3.Zero, 1);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "Handle-safe mutation hot loop allocates 0 bytes on GC heap");

            // Stale handles rejected cleanly after destroy/unload
            RenderComponentSystem.RemoveSprite(ref world.RenderComponents, spH);
            RenderComponentSystem.RemoveText(ref world.RenderComponents, txtH);
            CameraSystem.Destroy(ref world.Cameras, camH);
            ParticleSystem.DestroyEmitter(ref world.Particles, emH);
            AnimationSystem.RemoveSpritePlayer(ref world.Animations, animH);
            AssetSystem.UnloadByBundle(ref world.Assets, bId);

            Assert.True(!RenderComponentSystem.SetSpriteColor(ref world.RenderComponents, spH, ColorF.White), "Stale SpriteHandle rejected");
            Assert.True(!RenderComponentSystem.TryReadSprite(in world.RenderComponents, spH, out _), "Stale TryReadSprite rejected");
            Assert.True(!RenderComponentSystem.SetTextColor(ref world.RenderComponents, txtH, ColorF.White), "Stale TextHandle rejected");
            Assert.True(!AssetSystem.SetMaterialBaseColor(ref world.Assets, matH, ColorF.White), "Unloaded MaterialHandle rejected");
            Assert.True(!AssetSystem.TryGetGltfPrimaryMaterial(in world.Assets, gltfH, out _), "Unloaded GltfHandle rejected");
            Assert.True(!CameraSystem.SetClearColor(ref world.Cameras, camH, ColorF.Black), "Destroyed CameraHandle rejected");
            Assert.True(!ParticleSystem.BurstAt(ref world.Particles, emH, Vec3.Zero, 5), "Destroyed EmitterHandle rejected");
            Assert.True(!AnimationSystem.TryGetSpriteCurrentUvRect(in world.Animations, animH, out _), "Removed SpriteAnimPlayerHandle rejected");
        }
        finally
        {
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after handle-safe mutations test");
    }

    private static void TestHandleSafeTweensAndAutoKill()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        try
        {
            BundleId bId = BundleId.Create(1, 1);
            SceneId sc = SceneId.Create(1, 1);

            EntityId ent = EntitySystem.Spawn(ref world.Entities, sc);
            TransformSystem.Add(ref world.Transforms, ent, Vec3.Zero);

            SpriteHandle spH = RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = ent,
                OwnerScene = sc,
                Size = new Vec2(1f, 1f),
                Color = new ColorF(0.2f, 0.6f, 0.9f, 1f),
                Visible = 1,
            });

            FontHandle fontH = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bId, StringId.Hash("tw_font"), 32f, 512, 4);
            TextData td = RenderComponentSystem.DefaultHudText(ent, fontH, "TweenTest", sc);
            td.Color = new ColorF(0.8f, 0.3f, 0.1f, 1f);
            td.SecondaryColor = new ColorF(0.1f, 0.7f, 0.9f, 1f);
            td.FontScale = 1f;
            TextHandle txtH = RenderComponentSystem.AddText(ref world.RenderComponents, in td);

            MaterialHandle matH = AssetSystem.RegisterMaterial(ref world.Assets, new MaterialAssetData
            {
                OwnerBundle = bId,
                Name = StringId.Hash("tw_mat"),
                BaseColorFactor = ColorF.Black,
                EmissiveFactor = Vec3.Zero,
                CustomParams = Vec4.Zero,
            });
            MaterialHandle matFullH = AssetSystem.RegisterMaterial(ref world.Assets, new MaterialAssetData
            {
                OwnerBundle = bId,
                Name = StringId.Hash("tw_mat_full"),
                BaseColorFactor = ColorF.White,
                CustomParams = Vec4.Zero,
            });

            // Spawn all new handle-safe tween types
            TweenHandle tSpSize = TweenSystem.SpriteSize(ref world.Tweens, spH, new Vec2(1f, 2f), new Vec2(5f, 6f), 1f, EaseType.Linear, scene: sc);
            TweenHandle tSpAlpha = TweenSystem.SpriteAlpha(ref world.Tweens, spH, 0f, 1f, 1f, EaseType.Linear, scene: sc);
            TweenHandle tTxtAlpha = TweenSystem.TextAlpha(ref world.Tweens, txtH, 0f, 1f, 1f, EaseType.Linear, scene: sc);
            TweenHandle tTxtScale = TweenSystem.TextFontScale(ref world.Tweens, txtH, 1f, 3f, 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatCol = TweenSystem.MaterialBaseColor(ref world.Tweens, matH, ColorF.Black, ColorF.White, 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatEm = TweenSystem.MaterialEmissive(ref world.Tweens, matH, Vec3.Zero, new Vec3(2f, 4f, 6f), 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatPx = TweenSystem.MaterialCustomParam(ref world.Tweens, matH, 0, 0f, 10f, 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatPy = TweenSystem.MaterialCustomParam(ref world.Tweens, matH, 1, 0f, 20f, 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatPz = TweenSystem.MaterialCustomParam(ref world.Tweens, matH, 2, 0f, 30f, 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatPw = TweenSystem.MaterialCustomParam(ref world.Tweens, matH, 3, 0f, 40f, 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatAll = TweenSystem.MaterialCustomParams(ref world.Tweens, matFullH, Vec4.Zero, new Vec4(1f, 2f, 3f, 4f), 1f, EaseType.Linear, scene: sc);
            TweenHandle tMatChained = TweenSystem.MaterialBaseColor(ref world.Tweens, matH, ColorF.White, ColorF.Red, 1f, EaseType.Linear, scene: sc);
            TweenSystem.Chain(ref world.Tweens, tMatCol, tMatChained);

            bool badCompHighThrew = false;
            try
            {
                TweenSystem.MaterialCustomParam(ref world.Tweens, matH, 4, 0f, 1f, 1f);
            }
            catch (ArgumentOutOfRangeException)
            {
                badCompHighThrew = true;
            }

            bool badCompNegThrew = false;
            try
            {
                TweenSystem.MaterialCustomParam(ref world.Tweens, matH, -1, 0f, 1f, 1f);
            }
            catch (ArgumentOutOfRangeException)
            {
                badCompNegThrew = true;
            }

            Assert.True(badCompHighThrew && badCompNegThrew, "MaterialCustomParam rejects componentIndex outside [0, 3]");

            // Legacy 5-arg StepAll (without AssetRegistry) tolerates active Material* tweens cleanly without killing them
            TweenSystem.StepAll(ref world.Tweens, ref world.Transforms, ref world.Cameras, ref world.RenderComponents, 0f);
            Assert.True(TweenSystem.IsActive(in world.Tweens, tMatCol), "Legacy 5-arg StepAll tolerates active Material tween");

            // Advance halfway (dt = 0.5s) via EngineWorldSystem.StepCoreSystems and check 0 GC
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 0.5f);
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "Handle-safe tween stepping allocates 0 bytes");

            Assert.True(RenderComponentSystem.TryReadSprite(in world.RenderComponents, spH, out SpriteData spMid), "Read mid-tween sprite");
            Assert.Near(3f, spMid.Size.X, 1e-3f, "SpriteSize X interpolated");
            Assert.Near(4f, spMid.Size.Y, 1e-3f, "SpriteSize Y interpolated");
            Assert.Near(0.5f, spMid.Color.A, 1e-3f, "SpriteAlpha interpolated");
            Assert.Near(0.2f, spMid.Color.R, 1e-3f, "SpriteAlpha preserved R channel");

            Assert.True(RenderComponentSystem.TryReadText(in world.RenderComponents, txtH, out TextData txtMid), "Read mid-tween text");
            Assert.Near(0.5f, txtMid.Color.A, 1e-3f, "TextAlpha interpolated primary Color.A");
            Assert.Near(0.5f, txtMid.SecondaryColor.A, 1e-3f, "TextAlpha interpolated SecondaryColor.A uniformly");
            Assert.Near(0.8f, txtMid.Color.R, 1e-3f, "TextAlpha preserved primary RGB");
            Assert.Near(0.9f, txtMid.SecondaryColor.B, 1e-3f, "TextAlpha preserved secondary RGB");
            Assert.Near(2f, txtMid.FontScale, 1e-3f, "TextFontScale interpolated");

            Assert.True(AssetSystem.TryReadMaterial(in world.Assets, matH, out MaterialAssetData matMid), "Read mid-tween material");
            Assert.Near(0.5f, matMid.BaseColorFactor.R, 1e-3f, "MaterialBaseColor interpolated");
            Assert.Near(1f, matMid.EmissiveFactor.X, 1e-3f, "MaterialEmissive X interpolated");
            Assert.Near(2f, matMid.EmissiveFactor.Y, 1e-3f, "MaterialEmissive Y interpolated");
            Assert.Near(3f, matMid.EmissiveFactor.Z, 1e-3f, "MaterialEmissive Z interpolated");
            Assert.Near(5f, matMid.CustomParams.X, 1e-3f, "MaterialCustomParam X interpolated");
            Assert.Near(10f, matMid.CustomParams.Y, 1e-3f, "MaterialCustomParam Y interpolated");
            Assert.Near(15f, matMid.CustomParams.Z, 1e-3f, "MaterialCustomParam Z interpolated");
            Assert.Near(20f, matMid.CustomParams.W, 1e-3f, "MaterialCustomParam W interpolated");

            Assert.True(AssetSystem.TryReadMaterial(in world.Assets, matFullH, out MaterialAssetData matFullMid), "Read mid-tween full CustomParams material");
            Assert.Near(0.5f, matFullMid.CustomParams.X, 1e-3f, "MaterialCustomParams X interpolated");
            Assert.Near(2f, matFullMid.CustomParams.W, 1e-3f, "MaterialCustomParams W interpolated");

            // Destroy sprite/text and unload material bundle MID-TWEEN -> all tweens must auto-kill cleanly without UAF!
            RenderComponentSystem.RemoveSprite(ref world.RenderComponents, spH);
            RenderComponentSystem.RemoveText(ref world.RenderComponents, txtH);
            AssetSystem.UnloadByBundle(ref world.Assets, bId);

            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 0.1f);
            Assert.Equal(0, world.Tweens.ActiveCount, "All orphaned Sprite/Text/Material tweens auto-killed cleanly after target destroy/unload");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tSpSize), "SpriteSize tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tSpAlpha), "SpriteAlpha tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tTxtAlpha), "TextAlpha tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tTxtScale), "TextFontScale tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatCol), "MaterialBaseColor tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatEm), "MaterialEmissive tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatPx), "MaterialCustomParamX tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatPy), "MaterialCustomParamY tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatPz), "MaterialCustomParamZ tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatPw), "MaterialCustomParamW tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatAll), "MaterialCustomParams tween inactive");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tMatChained), "Chained follower tween auto-killed with orphaned head");

            // WS8-04: Destroyed Transform & Camera targets auto-cancel looping & chained tweens without firing OnComplete
            s_cancelledTweenCompleteCount = 0;
            EntityId trEnt = EntitySystem.Spawn(ref world.Entities, sc);
            TransformSystem.Add(ref world.Transforms, trEnt, Vec3.Zero);
            CameraHandle camH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(0f, 5f, 10f), Vec3.Zero, 60f, 0.1f, 500f, sc);

            TweenHandle tTrPos = TweenSystem.TweenTransformPos(ref world.Tweens, trEnt, Vec3.Zero, new Vec3(10f, 0f, 0f), 0.2f, EaseType.Linear, loopMode: TweenLoopMode.Loop, loops: -1, scene: sc);
            TweenHandle tTrScl = TweenSystem.TweenTransformScale(ref world.Tweens, trEnt, Vec3.One, new Vec3(2f, 2f, 2f), 0.2f, EaseType.Linear, scene: sc);
            TweenHandle tTrRot = TweenSystem.TweenTransformRot(ref world.Tweens, trEnt, Quat.Identity, Quat.FromAxisAngle(Vec3.UnitY, 1f), 0.2f, EaseType.Linear, scene: sc);
            TweenHandle tTrChain = TweenSystem.TweenTransformPos(ref world.Tweens, trEnt, new Vec3(10f, 0f, 0f), new Vec3(20f, 0f, 0f), 0.2f, EaseType.Linear, scene: sc);
            TweenSystem.TryGetPtr(in world.Tweens, tTrScl)->OnComplete = &OnCancelledTweenComplete;
            TweenSystem.Chain(ref world.Tweens, tTrScl, tTrChain);

            TweenHandle tCamPos = TweenSystem.CameraPosition(ref world.Tweens, camH, new Vec3(0f, 5f, 10f), new Vec3(5f, 5f, 10f), 0.2f, EaseType.Linear, loopMode: TweenLoopMode.Loop, loops: -1, scene: sc);
            TweenHandle tCamFov = TweenSystem.TweenCameraFov(ref world.Tweens, camH, 60f, 90f, 0.2f, EaseType.Linear, scene: sc);
            TweenHandle tCamOrtho = TweenSystem.CameraOrthoHeight(ref world.Tweens, camH, 10f, 20f, 0.2f, EaseType.Linear, scene: sc);
            TweenHandle tCamYaw = TweenSystem.CameraOrbitYaw(ref world.Tweens, camH, 0f, 1.5f, 0.2f, EaseType.Linear, scene: sc);
            TweenHandle tCamDist = TweenSystem.CameraOrbitDistance(ref world.Tweens, camH, 10f, 25f, 0.2f, EaseType.Linear, scene: sc);
            TweenHandle tCamChain = TweenSystem.TweenCameraFov(ref world.Tweens, camH, 90f, 45f, 0.2f, EaseType.Linear, scene: sc);
            TweenSystem.TryGetPtr(in world.Tweens, tCamFov)->OnComplete = &OnCancelledTweenComplete;
            TweenSystem.Chain(ref world.Tweens, tCamFov, tCamChain);

            // Step once while targets are alive
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 0.05f);
            Assert.True(TweenSystem.IsActive(in world.Tweens, tTrPos), "WS8-04: TransformPos tween active while transform alive");
            Assert.True(TweenSystem.IsActive(in world.Tweens, tCamPos), "WS8-04: CameraPosition tween active while camera alive");

            // Remove Transform & destroy Camera mid-tween (before completion)
            TransformSystem.Remove(ref world.Transforms, trEnt);
            CameraSystem.Destroy(ref world.Cameras, camH);

            // Step past full duration (dt=0.5s > 0.2s) -> must auto-cancel without firing OnComplete or next sequence step!
            EngineWorldSystem.StepCoreSystems(ref world, ref alloc, 0.5f);
            Assert.Equal(0, world.Tweens.ActiveCount, "WS8-04: All Transform* & Camera* tweens (incl. looping & chained) auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tTrPos), "WS8-04: Looping TransformPosition auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tTrScl), "WS8-04: TransformScale auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tTrRot), "WS8-04: TransformRotation auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tTrChain), "WS8-04: Chained Transform follower auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tCamPos), "WS8-04: Looping CameraPosition auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tCamFov), "WS8-04: CameraFov auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tCamOrtho), "WS8-04: CameraOrthoHeight auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tCamYaw), "WS8-04: CameraOrbitYaw auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tCamDist), "WS8-04: CameraOrbitDistance auto-cancelled");
            Assert.True(!TweenSystem.IsActive(in world.Tweens, tCamChain), "WS8-04: Chained Camera follower auto-cancelled");
            Assert.Equal(0, s_cancelledTweenCompleteCount, "WS8-04: OnComplete did NOT fire for auto-cancelled tweens");
        }
        finally
        {
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after handle-safe tweens test");
    }

    private static void OnTypedSceneLoad(ref SceneContext ctx)
    {
        ref SceneStateA st = ref ctx.GetUserData<SceneStateA>();
        st.Magic = 777;
        st.RefsValid = (byte)(ctx.WorldRef.Entities.Capacity > 0 && ctx.SceneArenaRef.Capacity > 0 && ctx.AllocatorsRef.Frame.Capacity > 0 && ctx.BundlesRef.Capacity > 0 ? 1 : 0);

        bool mismatched = false;
        try
        {
            _ = ref ctx.GetUserData<SceneStateB>();
        }
        catch (InvalidOperationException)
        {
            mismatched = true;
        }

        st.WrongTypeCaught = (byte)(mismatched ? 1 : 0);
        st.TryGetWrongReturnedFalse = (byte)(!ctx.TryGetUserData<SceneStateB>(out _) ? 1 : 0);

        // Allocate immediate-mode UiContext directly inside SceneArenaRef (pointer-free HUD pattern)
        st.Ui = UiContext.Create(ref ctx.SceneArenaRef, TextureHandle.Invalid, defaultFont: st.Font, maxNodes: 32, maxWidgets: 32, frameTextBytes: 2048);
        st.UiReady = 1;
    }

    private static void OnTypedSceneFixed(ref SceneContext ctx)
    {
        ref SceneStateA st = ref ctx.GetUserData<SceneStateA>();
        st.FixedCount++;

        bool mismatched = false;
        try
        {
            _ = ref ctx.GetUserData<SceneStateB>();
        }
        catch (InvalidOperationException)
        {
            mismatched = true;
        }

        st.FixedWrongTypeCaught = (byte)(mismatched ? 1 : 0);
    }

    private static void OnTypedSceneSync(ref SceneContext ctx)
    {
        ref SceneStateA st = ref ctx.GetUserData<SceneStateA>();
        st.SyncCount++;

        if (st.UiReady != 0)
        {
            ref EngineWorld w = ref ctx.WorldRef;
            UiSystem.BeginFrame(ref st.Ui, in w.Input, 1280f, 720f, ctx.DeltaTime);
            UiStyle lblStyle = UiStyle.DefaultLabel(st.Font, 0.50f, ColorF.Gold);
            UiSystem.Label(ref st.Ui, StringId.Hash("scene_lbl"), "HUD", in lblStyle, in w.Assets);
            UiStyle barStyle = UiStyle.DefaultProgressBar(220f, 16f);
            UiSystem.ProgressBar(ref st.Ui, StringId.Hash("scene_bar"), 0.6f, in barStyle);
            UiSystem.EndFrameAndLayout(ref st.Ui, in w.Input);
            UiSystem.SyncToWorld(ref st.Ui, ref w, ctx.Scene);
        }
    }

    private static void OnTypedSceneUnload(ref SceneContext ctx)
    {
        ref SceneStateA st = ref ctx.GetUserData<SceneStateA>();
        st.UnloadCount++;

        bool mismatched = false;
        try
        {
            _ = ref ctx.GetUserData<SceneStateB>();
        }
        catch (InvalidOperationException)
        {
            mismatched = true;
        }

        st.UnloadWrongTypeCaught = (byte)(mismatched ? 1 : 0);
        st.Ui = default;
        st.UiReady = 0;
    }

    private static void OnNullSceneLoad(ref SceneContext ctx)
    {
        bool threw = false;
        try
        {
            _ = ref ctx.GetUserData<SceneStateA>();
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        s_nullReport.NullGetThrew = (byte)(threw ? 1 : 0);
        s_nullReport.NullTryReturnedFalse = (byte)(!ctx.TryGetUserData<SceneStateA>(out _) ? 1 : 0);
    }

    private static void OnLegacyUntypedSceneLoad(ref SceneContext ctx)
    {
        ref SceneStateA st = ref ctx.GetUserData<SceneStateA>();
        st.Magic = 999;
    }

    private static void TestTypedSceneContext()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 32);
        var bundles = BundleManager.Create(ref alloc.Persistent, 8);
        var scenes = SceneManager.Create(ref alloc.Persistent, 8, 4);

        var bundleArena = LinearArena.Create(2 * 1024 * 1024);

        try
        {
            SceneStateA* stA = alloc.Persistent.Alloc<SceneStateA>(1, 64);
            stA->Font = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, BundleId.Create(1, 1), StringId.Hash("sc_ui_font"), 32f, 512, 4);

            // 1. Typed scene registration validates type tag across ALL 4 callbacks + UiContext-in-SceneArena roundtrip
            SceneSystem.RegisterScene<SceneStateA>(
                ref scenes, ref alloc.Persistent, "TypedA", ReadOnlySpan<BundleId>.Empty, 256 * 1024,
                onLoad: &OnTypedSceneLoad, onUnload: &OnTypedSceneUnload, onFixedUpdate: &OnTypedSceneFixed, onViewSync: &OnTypedSceneSync, userData: stA);

            SceneSystem.LoadScene(ref scenes, ref world, ref alloc, ref bundles, StringId.Hash("TypedA"), SceneLoadMode.Single);
            Assert.Equal(777, stA->Magic, "GetUserData<SceneStateA> returned live typed reference");
            Assert.Equal((byte)1, stA->RefsValid, "WorldRef/SceneArenaRef/AllocatorsRef/BundlesRef all valid");
            Assert.Equal((byte)1, stA->WrongTypeCaught, "OnLoad GetUserData<SceneStateB> threw InvalidOperationException");
            Assert.Equal((byte)1, stA->TryGetWrongReturnedFalse, "OnLoad TryGetUserData<SceneStateB> returned false");

            SceneSystem.FixedUpdateActiveScenes(ref scenes, ref world, ref alloc, ref bundles, 1f / 60f);
            Assert.Equal(1, stA->FixedCount, "OnFixedUpdate executed via typed GetUserData");
            Assert.Equal((byte)1, stA->FixedWrongTypeCaught, "OnFixedUpdate GetUserData<SceneStateB> threw InvalidOperationException");

            // Warmup frame populates UiSystem pool, then verify 0 GC on steady-state ViewSyncActiveScenes
            SceneSystem.ViewSyncActiveScenes(ref scenes, ref world, ref alloc, ref bundles, 1f / 60f);
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 60; i++)
            {
                SceneSystem.ViewSyncActiveScenes(ref scenes, ref world, ref alloc, ref bundles, 1f / 60f);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(61, stA->SyncCount, "ViewSync executed 61 times with UiContext-in-SceneArena");
            Assert.Equal(0L, gcAfter - gcBefore, "Typed SceneContext + UiSystem HUD SyncToWorld allocates 0 bytes per frame");

            // Unload -> reload roundtrip exercises OnUnload type check, pool teardown, and fresh SceneArena recreation
            SceneSystem.UnloadAllScenes(ref scenes, ref world, ref alloc, ref bundles);
            Assert.Equal(1, stA->UnloadCount, "OnUnload executed via typed GetUserData");
            Assert.Equal((byte)1, stA->UnloadWrongTypeCaught, "OnUnload GetUserData<SceneStateB> threw InvalidOperationException");
            Assert.Equal((byte)0, stA->UiReady, "OnUnload cleared HudUi state");
            Assert.Equal(0, world.Entities.AliveCount, "Scene unload destroyed all pooled UI entities");

            SceneSystem.LoadScene(ref scenes, ref world, ref alloc, ref bundles, StringId.Hash("TypedA"), SceneLoadMode.Single);
            SceneSystem.ViewSyncActiveScenes(ref scenes, ref world, ref alloc, ref bundles, 1f / 60f);
            Assert.True(world.Entities.AliveCount > 0, "Reloaded scene cleanly recreated UiContext entities");

            // 2. Null userData rejected cleanly
            s_nullReport = default;
            SceneSystem.RegisterScene<SceneStateA>(
                ref scenes, ref alloc.Persistent, "NullScene", ReadOnlySpan<BundleId>.Empty, 64 * 1024,
                onLoad: &OnNullSceneLoad, userData: null);
            SceneSystem.LoadScene(ref scenes, ref world, ref alloc, ref bundles, StringId.Hash("NullScene"), SceneLoadMode.Single);
            Assert.Equal((byte)1, s_nullReport.NullGetThrew, "Null UserData threw InvalidOperationException");
            Assert.Equal((byte)1, s_nullReport.NullTryReturnedFalse, "Null TryGetUserData returned false");

            // 3. Legacy untyped void* registration remains compatible with GetUserData<T>()
            SceneSystem.RegisterScene(
                ref scenes, ref alloc.Persistent, "LegacyUntyped", ReadOnlySpan<BundleId>.Empty, 64 * 1024,
                onLoad: &OnLegacyUntypedSceneLoad, userData: (void*)stA);
            SceneSystem.LoadScene(ref scenes, ref world, ref alloc, ref bundles, StringId.Hash("LegacyUntyped"), SceneLoadMode.Single);
            Assert.Equal(999, stA->Magic, "Legacy untyped void* registration stays compatible");

            SceneSystem.UnloadAllScenes(ref scenes, ref world, ref alloc, ref bundles);
        }
        finally
        {
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after typed SceneContext tests");
    }
}
