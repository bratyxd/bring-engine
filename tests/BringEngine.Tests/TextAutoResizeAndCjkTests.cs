using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Platform;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using SDL3;

namespace BringEngine.Tests;

public static unsafe class TextAutoResizeAndCjkTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n=== Text Auto-Resize, CJK Kinsoku Wrapping & IME Input Tests ===");
        Assert.Run("AutoFit_ShrinkToFitAndBestFitConvergence", &TestAutoFitShrinkAndBestFit);
        Assert.Run("AutoFit_MaxLinesAndUtf8SafeEllipsis", &TestMaxLinesAndUtf8SafeEllipsis);
        Assert.Run("AutoFit_UiSystemAndUiLayoutJsonRoundTrip", &TestUiSystemAndUiLayoutAutoFit);
        Assert.Run("Cjk_JapaneseAndChineseMultilineKinsokuAndMixedAscii", &TestCjkMultilineKinsokuAndMixedAscii);
        Assert.Run("Cjk_RichTextAndNewlinesAcrossWraps", &TestCjkRichTextAndNewlinesAcrossWraps);
        Assert.Run("Cjk_UnicodeRangePresetsAndBakeHelper", &TestCjkUnicodeRangePresetsAndBakeHelper);
        Assert.Run("Ime_InputStateAndSdlEventLifecycle", &TestImeInputStateAndSdlEventLifecycle);
        Assert.Run("Ime_UiTextInputUtf8SafetyAndCompositionFlow", &TestUiTextInputUtf8SafetyAndCompositionFlow);
        Assert.Run("Ime_MultilineTextInputAndCaretMeasurement", &TestMultilineTextInputAndCaretMeasurement);
        Assert.Run("Ime_LogicalAreaCoordinateConversion", &TestLogicalImeAreaCoordinateConversion);
        Assert.Run("TextAutoFitCjkAndIme_ZeroGcHotPathsAndZeroLeaks", &TestZeroGcHotPathsAndZeroLeaks);
    }

    /// <summary>
    /// Creates a deterministic OS-independent mock CJK + ASCII FontAssetData in <paramref name="arena"/>
    /// where every glyph encodes its exact Unicode codepoint in UvRect.X (codepoint / 65536f) so layout tests
    /// can assert exact per-line codepoint placement regardless of installed OS fonts on Windows/Linux CI.
    /// </summary>
    private static FontHandle CreateDeterministicCjkMockFont(
        ref LinearArena arena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name,
        ReadOnlySpan<char> extraChars)
    {
        const float PixelSize = 40f;
        const float AsciiAdv = 16f;
        const float CjkAdv = 32f;

        GlyphMetrics* ascii = arena.Alloc<GlyphMetrics>(SdfFontLoader.AsciiCount, 64);
        float* kern = arena.Alloc<float>(SdfFontLoader.AsciiCount * SdfFontLoader.AsciiCount, 64);

        for (int i = 0; i < SdfFontLoader.AsciiCount; i++)
        {
            int cp = SdfFontLoader.FirstAscii + i;
            ascii[i] = new GlyphMetrics
            {
                Codepoint = cp,
                Advance = cp == ' ' ? 10f : AsciiAdv,
                BearingX = 1f,
                BearingY = 30f,
                Width = cp == ' ' ? 0f : 14f,
                Height = cp == ' ' ? 0f : 28f,
                UvRect = new Vec4(cp / 65536f, 0f, 0.01f, 0.01f),
                HasBitmap = (byte)(cp == ' ' ? 0 : 1),
            };
        }

        const int UnicodeCap = 512;
        GlyphMetrics* unicodeGlyphs = arena.Alloc<GlyphMetrics>(UnicodeCap, 64);
        NativeHashMap<int> cpMap = NativeHashMap<int>.Create(ref arena, UnicodeCap);
        int unicodeCount = 0;

        int idx = 0;
        while (idx < extraChars.Length)
        {
            Rune.DecodeFromUtf16(extraChars.Slice(idx), out Rune rune, out int consumed);
            idx += consumed > 0 ? consumed : 1;
            int cp = rune.Value;
            if (cp >= SdfFontLoader.FirstAscii && cp < SdfFontLoader.FirstAscii + SdfFontLoader.AsciiCount)
            {
                continue;
            }

            ulong key = (ulong)(uint)cp;
            if (cpMap.TryGet(key, out _))
            {
                continue;
            }

            if (unicodeCount >= UnicodeCap)
            {
                break;
            }

            bool isSpace = cp == 0x3000;
            unicodeGlyphs[unicodeCount] = new GlyphMetrics
            {
                Codepoint = cp,
                Advance = CjkAdv,
                BearingX = 1f,
                BearingY = 32f,
                Width = isSpace ? 0f : 30f,
                Height = isSpace ? 0f : 30f,
                UvRect = new Vec4(cp / 65536f, 0f, 0.01f, 0.01f),
                HasBitmap = (byte)(isSpace ? 0 : 1),
            };
            cpMap.Set(key, unicodeCount);
            unicodeCount++;
        }

        TextureHandle tex = TextureLoader.CreateSolidColor(Color32.White, ref arena, ref assets, bundle, StringId.Hash($"{name.Value}_tex"));
        return AssetSystem.RegisterFont(ref assets, new FontAssetData
        {
            OwnerBundle = bundle,
            Name = name,
            AtlasTexture = tex,
            PixelSize = PixelSize,
            Ascent = 32f,
            Descent = -8f,
            LineGap = 4f,
            LineHeight = 44f,
            SdfPadding = 4,
            SdfOnEdgeValue = 128,
            SdfPixelDistScale = 32f,
            AsciiGlyphs = ascii,
            AsciiKerning = kern,
            AtlasWidth = 512,
            AtlasHeight = 512,
            FontScale = 1f,
            FontInfoSlot = -1,
            FontInfoGen = 0u,
            UnicodeGlyphs = unicodeGlyphs,
            UnicodeGlyphCount = unicodeCount,
            UnicodeGlyphCapacity = UnicodeCap,
            CodepointToGlyph = cpMap,
            AtlasVersion = 1u,
        });
    }

    private static List<string> ExtractVisualLinesFromGlyphs(in NativeList<GlyphGpuInstance> glyphs)
    {
        var lines = new List<string>();
        if (glyphs.Count <= 0)
        {
            return lines;
        }

        var lineYs = new List<float>();
        var builders = new List<StringBuilder>();

        for (int i = 0; i < glyphs.Count; i++)
        {
            GlyphGpuInstance g = glyphs[i];
            float y = g.OriginAndPad.Y;
            int cp = (int)MathF.Round(g.UvRect.X * 65536f);

            int matchedLine = -1;
            for (int l = 0; l < lineYs.Count; l++)
            {
                if (MathF.Abs(lineYs[l] - y) < 8f)
                {
                    matchedLine = l;
                    break;
                }
            }

            if (matchedLine < 0)
            {
                matchedLine = lineYs.Count;
                lineYs.Add(y);
                builders.Add(new StringBuilder());
            }

            if (Rune.TryCreate(cp, out Rune r))
            {
                builders[matchedLine].Append(r.ToString());
            }
        }

        for (int l = 0; l < builders.Count; l++)
        {
            lines.Add(builders[l].ToString());
        }

        return lines;
    }

    private static void TestAutoFitShrinkAndBestFit()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("autofit_font"), "日本語の長いボタンラベル設定を確認する");
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);
        Assert.True(font != null, "Mock font valid");

        // 1. ShrinkToFit shrinks overflowing single-line string into MaxWidth = 160 without exceeding MaxWidth
        byte[] longBtnUtf8 = Encoding.UTF8.GetBytes("CONFIRM LOCALIZED PURCHASE");
        float baseScale = 1.0f;
        TextMeasureResult baseMeasure = TextLayoutSystem.MeasureTextUtf8(longBtnUtf8, in *font, baseScale);
        Assert.True(baseMeasure.Size.X > 160f, "Base string exceeds 160px box");

        float shrunk = TextLayoutSystem.ComputeAutoFitScale(
            longBtnUtf8,
            in *font,
            baseScale,
            TextAutoSizeMode.ShrinkToFit,
            maxWidth: 160f,
            maxHeight: 50f,
            minFontScale: 0.1f,
            maxFontScale: 2.0f,
            maxLines: 1,
            allowWrap: false);
        Assert.True(shrunk < baseScale && shrunk >= 0.1f, $"ShrinkToFit reduces scale cleanly (got {shrunk:F4})");

        TextMeasureResult shrunkMeasure = TextLayoutSystem.MeasureTextUtf8(longBtnUtf8, in *font, shrunk);
        Assert.True(shrunkMeasure.Size.X <= 160.01f, $"Shrunk text fits width <= 160 (got {shrunkMeasure.Size.X:F2})");
        Assert.True(shrunkMeasure.Size.X >= 160f * 0.985f, $"ShrinkToFit converges tightly within <1.5% of box (got {shrunkMeasure.Size.X:F2})");

        // 2. ShrinkToFit NEVER grows short text above baseFontScale
        byte[] shortUtf8 = Encoding.UTF8.GetBytes("OK");
        float shrinkShort = TextLayoutSystem.ComputeAutoFitScale(
            shortUtf8,
            in *font,
            baseFontScale: 0.5f,
            TextAutoSizeMode.ShrinkToFit,
            maxWidth: 300f,
            maxHeight: 100f,
            minFontScale: 0.1f,
            maxFontScale: 2.0f,
            maxLines: 1,
            allowWrap: false);
        Assert.Near(0.5f, shrinkShort, 1e-4f, "ShrinkToFit preserves baseFontScale when text already fits");

        // 3. BestFit grows short text up to box or MaxFontScale
        float bestShort = TextLayoutSystem.ComputeAutoFitScale(
            shortUtf8,
            in *font,
            baseFontScale: 0.5f,
            TextAutoSizeMode.BestFit,
            maxWidth: 300f,
            maxHeight: 100f,
            minFontScale: 0.1f,
            maxFontScale: 1.5f,
            maxLines: 1,
            allowWrap: false);
        Assert.True(bestShort > 0.5f && bestShort <= 1.501f, $"BestFit grows short text up toward MaxFontScale (got {bestShort:F4})");
        TextMeasureResult bestShortM = TextLayoutSystem.MeasureTextUtf8(shortUtf8, in *font, bestShort);
        Assert.True(bestShortM.Size.X <= 300.01f && bestShortM.Size.Y <= 100.01f, "BestFit stays within both MaxWidth and MaxHeight");

        // 4. Multiline box ShrinkToFit (MaxWidth + MaxHeight) for Japanese localization
        byte[] jpDesc = Encoding.UTF8.GetBytes("日本語の長いボタンラベル設定を確認する");
        float jpScale = TextLayoutSystem.ComputeAutoFitScale(
            jpDesc,
            in *font,
            baseFontScale: 1.0f,
            TextAutoSizeMode.ShrinkToFit,
            maxWidth: 160f,
            maxHeight: 90f,
            minFontScale: 0.2f,
            maxLines: 0,
            allowWrap: true);
        Assert.True(jpScale < 1.0f && jpScale >= 0.2f, $"Multiline Japanese ShrinkToFit scales down (got {jpScale:F4})");
        TextMeasureResult jpM = TextLayoutSystem.MeasureTextUtf8(jpDesc, in *font, jpScale, maxWidth: 160f);
        Assert.True(jpM.Size.X <= 160.01f && jpM.Size.Y <= 90.01f, $"Multiline Japanese fits 160x90 (got {jpM.Size.X:F1}x{jpM.Size.Y:F1})");

        // 5. LayoutTextIntoGlyphs applies AutoSizeMode automatically and produces smaller glyph quads
        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        TextData tdFixed = RenderComponentSystem.DefaultHudText(e, fh, "CONFIRM LOCALIZED PURCHASE");
        tdFixed.FontScale = 1.0f;
        tdFixed.ShadowColor = ColorF.Transparent;

        TextData tdAuto = tdFixed;
        tdAuto.AutoSizeMode = TextAutoSizeMode.ShrinkToFit;
        tdAuto.MaxWidth = 160f;
        tdAuto.MaxHeight = 50f;
        tdAuto.MinFontScale = 0.1f;
        tdAuto.MaxLines = 1;

        var gFixed = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 256, 16);
        var gAuto = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 256, 16);
        TextLayoutSystem.LayoutTextIntoGlyphs(in tdFixed, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref gFixed);
        TextLayoutSystem.LayoutTextIntoGlyphs(in tdAuto, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref gAuto);
        Assert.Equal(gFixed.Count, gAuto.Count, "ShrinkToFit renders all characters without dropping glyphs");
        Assert.True(gAuto[0].RightVec.X < gFixed[0].RightVec.X * 0.6f, "ShrinkToFit visibly shrinks emitted glyph widths");

        float maxAutoRight = 0f;
        for (int i = 0; i < gAuto.Count; i++)
        {
            float r = gAuto[i].OriginAndPad.X + gAuto[i].RightVec.X;
            if (r > maxAutoRight)
            {
                maxAutoRight = r;
            }
        }

        Assert.True(maxAutoRight <= 160.5f, $"Laid-out auto-fitted glyphs stay inside MaxWidth=160 (maxX={maxAutoRight:F2})");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "AutoFit ShrinkToFit & BestFit test has zero native leaks");
    }

    private static void TestMaxLinesAndUtf8SafeEllipsis()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        string jpSample = "勇者は伝説の剣を手に入れて暗黒の城へ進んだ";
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("ellipsis_font"), jpSample);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        // Single-line CJK ellipsis at MaxWidth = 160 (CjkAdv = 32, AsciiAdv = 16 -> "..." = 48 -> fits ~3 CJK chars + "...")
        TextData td = RenderComponentSystem.DefaultHudText(e, fh, jpSample);
        td.FontScale = 1.0f;
        td.MaxWidth = 160f;
        td.MaxLines = 1;
        td.OverflowMode = TextOverflowMode.Ellipsis;
        td.ShadowColor = ColorF.Transparent;

        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 256, 16);
        int emitted = TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        Assert.True(emitted >= 4, $"Single-line CJK ellipsis emits kept CJK chars + 3 dots (emitted={emitted})");

        List<string> lines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.Equal(1, lines.Count, "MaxLines = 1 produces exactly 1 visual line");
        Assert.True(lines[0].EndsWith("...", StringComparison.Ordinal), $"Truncated CJK line ends with '...' (got '{lines[0]}')");
        Assert.True(lines[0].StartsWith("勇者は", StringComparison.Ordinal), $"Kept CJK prefix preserved at UTF-8 codepoint boundary (got '{lines[0]}')");

        // 2-line CJK ellipsis
        td.MaxLines = 2;
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> twoLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.Equal(2, twoLines.Count, "MaxLines = 2 produces exactly 2 visual lines");
        Assert.True(twoLines[1].EndsWith("...", StringComparison.Ordinal), $"Line 2 ends with '...' (got '{twoLines[1]}')");

        // Non-overflowing text does NOT receive spurious "..."
        TextData tdShort = RenderComponentSystem.DefaultHudText(e, fh, "勇者");
        tdShort.FontScale = 1.0f;
        tdShort.MaxWidth = 200f;
        tdShort.MaxLines = 1;
        tdShort.OverflowMode = TextOverflowMode.Ellipsis;
        tdShort.ShadowColor = ColorF.Transparent;
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in tdShort, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> shortLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.Equal(1, shortLines.Count, "Fitting text is 1 line");
        Assert.Equal("勇者", shortLines[0], "Fitting text has no spurious ellipsis");

        // Handle-safe RenderComponentSystem.SetTextAutoSize helper updates fields cleanly
        TextHandle th = RenderComponentSystem.AddText(ref world.RenderComponents, in tdShort);
        Assert.True(
            RenderComponentSystem.SetTextAutoSize(
                ref world.RenderComponents,
                th,
                TextAutoSizeMode.ShrinkToFit,
                maxWidth: 180f,
                maxHeight: 64f,
                minFontScale: 0.25f,
                maxFontScale: 1.2f,
                maxLines: 2,
                overflowMode: TextOverflowMode.Ellipsis),
            "SetTextAutoSize returns true for valid handle");
        TextData* ptr = RenderComponentSystem.TryGetText(in world.RenderComponents, th);
        Assert.True(ptr != null, "TextData pointer valid");
        Assert.Equal((byte)TextAutoSizeMode.ShrinkToFit, (byte)ptr->AutoSizeMode, "AutoSizeMode stored");
        Assert.Equal((byte)TextOverflowMode.Ellipsis, (byte)ptr->OverflowMode, "OverflowMode stored");
        Assert.Near(180f, ptr->MaxWidth, 1e-4f, "MaxWidth stored");
        Assert.Near(64f, ptr->MaxHeight, 1e-4f, "MaxHeight stored");
        Assert.Equal(2, ptr->MaxLines, "MaxLines stored");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "MaxLines & Ellipsis test has zero native leaks");
    }

    private static void TestUiSystemAndUiLayoutAutoFit()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var layoutArena = LinearArena.Create(512 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 64);

        BundleId bundle = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("af_white"));
        FontHandle font = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("af_font"), "確認する");

        ReadOnlySpan<byte> json = """
        {
          "schemaVersion": 1,
          "name": "loc_autofit_ui",
          "referenceWidth": 1280,
          "referenceHeight": 720,
          "nodes": [
            {
              "id": "btn_confirm",
              "name": "ConfirmButton",
              "parentIndex": -1,
              "kind": "Button",
              "text": "CONFIRM VERY LONG LOCALIZED LABEL",
              "font": "af_font",
              "style": {
                "width": { "mode": "Fixed", "value": 180 },
                "height": { "mode": "Fixed", "value": 44 },
                "padding": [12, 6],
                "fontScale": 0.9,
                "autoSize": "ShrinkToFit",
                "overflow": "Ellipsis",
                "minFontScale": 0.3,
                "maxFontScale": 1.1,
                "maxLines": 1
              }
            },
            {
              "id": "txt_notes",
              "name": "MultilineNotes",
              "parentIndex": -1,
              "kind": "TextInput",
              "text": "Line1",
              "font": "af_font",
              "style": {
                "width": 260,
                "height": 120,
                "multiline": true,
                "wrapText": true
              }
            }
          ]
        }
        """u8;

        Assert.True(UiLayoutSystem.TryLoadFromBytes(json, ref layoutArena, out UiLayoutAsset asset, out string err), $"Load autoSize .ui.json ({err})");
        Assert.Equal(2, asset.NodeCount, "Parsed 2 nodes");
        Assert.Equal((byte)TextAutoSizeMode.ShrinkToFit, (byte)asset.Nodes[0].Style.TextAutoSize, "Parsed autoSize=ShrinkToFit");
        Assert.Equal((byte)TextOverflowMode.Ellipsis, (byte)asset.Nodes[0].Style.TextOverflow, "Parsed overflow=Ellipsis");
        Assert.Near(0.3f, asset.Nodes[0].Style.MinFontScale, 1e-4f, "Parsed minFontScale");
        Assert.Near(1.1f, asset.Nodes[0].Style.MaxFontScale, 1e-4f, "Parsed maxFontScale");
        Assert.Equal(1, asset.Nodes[0].Style.MaxLines, "Parsed maxLines=1");
        Assert.Equal((byte)1, asset.Nodes[1].Style.Multiline, "Parsed multiline=true");

        // Round-trip via SerializeToUtf8 -> TryLoadFromBytes
        byte[] serialized = UiLayoutSystem.SerializeToUtf8(in asset, indented: true);
        Assert.True(UiLayoutSystem.TryLoadFromBytes(serialized, ref layoutArena, out UiLayoutAsset roundTrip, out string rtErr), $"Round-trip autoSize .ui.json ({rtErr})");
        Assert.Equal((byte)TextAutoSizeMode.ShrinkToFit, (byte)roundTrip.Nodes[0].Style.TextAutoSize, "Round-trip autoSize preserved");
        Assert.Equal((byte)TextOverflowMode.Ellipsis, (byte)roundTrip.Nodes[0].Style.TextOverflow, "Round-trip overflow preserved");
        Assert.Equal(1, roundTrip.Nodes[0].Style.MaxLines, "Round-trip maxLines preserved");
        Assert.Equal((byte)1, roundTrip.Nodes[1].Style.Multiline, "Round-trip multiline preserved");

        // Invalid values roll back LinearArena cleanly
        string[] invalidPayloads =
        {
            "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"x\",\"kind\":\"Label\",\"style\":{\"autoSize\":\"Bogus\"}}]}",
            "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"x\",\"kind\":\"Label\",\"style\":{\"overflow\":\"Clip99\"}}]}",
            "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"x\",\"kind\":\"Label\",\"style\":{\"minFontScale\":-1}}]}",
            "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"x\",\"kind\":\"Label\",\"style\":{\"maxLines\":-2}}]}",
            "{\"schemaVersion\":1,\"nodes\":[{\"id\":\"x\",\"kind\":\"TextInput\",\"style\":{\"multiline\":\"yes\"}}]}",
        };
        for (int i = 0; i < invalidPayloads.Length; i++)
        {
            nuint before = layoutArena.Offset;
            bool ok = UiLayoutSystem.TryLoadFromBytes(Encoding.UTF8.GetBytes(invalidPayloads[i]), ref layoutArena, out _, out string badErr);
            Assert.True(!ok && !string.IsNullOrEmpty(badErr), $"Invalid autoSize/multiline JSON #{i} rejected");
            Assert.Equal((ulong)before, (ulong)layoutArena.Offset, $"Invalid autoSize/multiline JSON #{i} rolled back arena");
        }

        // Render via UiLayoutSystem -> SyncToWorld propagates auto-fit fields to TextData
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, font);
        UiLayoutState state = UiLayoutSystem.CreateState(ref alloc.Persistent, in roundTrip);
        InputState input = default;
        SceneId scene = SceneId.Create(1, 1);

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiLayoutSystem.Render(ref ui, in roundTrip, ref state, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        UiSystem.SyncToWorld(ref ui, ref world, scene);

        bool foundAutoFitText = false;
        for (int i = 0; i < world.RenderComponents.TextCount; i++)
        {
            ref readonly TextData td = ref world.RenderComponents.Texts[i];
            if (td.Visible != 0 && td.AutoSizeMode == TextAutoSizeMode.ShrinkToFit)
            {
                foundAutoFitText = true;
                Assert.Equal((byte)TextOverflowMode.Ellipsis, (byte)td.OverflowMode, "Synced TextData has Ellipsis");
                Assert.Equal(1, td.MaxLines, "Synced TextData has MaxLines=1");
                Assert.Near(156f, td.MaxWidth, 0.1f, "Synced TextData MaxWidth equals innerW (180 - 24)");
                Assert.Near(32f, td.MaxHeight, 0.1f, "Synced TextData MaxHeight equals innerH (44 - 12)");
            }
        }

        Assert.True(foundAutoFitText, "UiSystem.SyncToWorld propagated AutoSizeMode onto pooled TextData");

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        layoutArena.Dispose();
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UI AutoFit & JSON round-trip test has zero native leaks");
    }

    private static void TestCjkMultilineKinsokuAndMixedAscii()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        string jpKinsoku = "勇者は剣を構えて、暗黒のドラゴンに立ち向かった。";
        string jpBrackets = "勇者は「伝説の剣」を装備した！";
        string jpSmallKana = "あっという間に敵を倒した。";
        string zhSample = "勇士拔出传说之剑，向黑暗巨龙发起最后的冲锋！";
        string mixedSample = "HPを 120 回復する！敵に250ダメージを与えた。";
        string allChars = jpKinsoku + jpBrackets + jpSmallKana + zhSample + mixedSample;

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("cjk_wrap_font"), allChars);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 512, 16);

        // 1. Japanese Kinsoku line-start prohibition: width = 8*32 = 256 so '、' (9th char) would normally start line 2!
        // Kinsoku MUST pull 'て' down with '、' so line 2 starts with "て、" and NOT "、"
        TextData td = RenderComponentSystem.DefaultHudText(e, fh, jpKinsoku);
        td.FontScale = 1.0f;
        td.MaxWidth = 256f;
        td.ShadowColor = ColorF.Transparent;

        TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> jpLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.True(jpLines.Count >= 3, $"Japanese sentence wraps across multiple lines without ASCII spaces (lines={jpLines.Count})");
        for (int l = 1; l < jpLines.Count; l++)
        {
            Rune firstRune = Rune.GetRuneAt(jpLines[l], 0);
            Assert.True(
                !TextLayoutSystem.IsKinsokuLineStartProhibited(firstRune.Value),
                $"Japanese line {l} ('{jpLines[l]}') must NOT begin with prohibited Kinsoku char U+{firstRune.Value:X4}");
        }

        // MeasureTextUtf8 vs LayoutTextIntoGlyphs parity on Japanese multiline
        byte[] jpUtf8 = Encoding.UTF8.GetBytes(jpKinsoku);
        TextMeasureResult jpMeasured = TextLayoutSystem.MeasureTextUtf8(jpUtf8, in *font, 1.0f, maxWidth: 256f);
        Assert.Equal(jpLines.Count, jpMeasured.LineCount, "MeasureTextUtf8 Japanese LineCount matches LayoutTextIntoGlyphs");

        // 2. Japanese Kinsoku line-end prohibition: width = 4*32 = 128 so "勇者は「" fills 4 chars and '伝' overflows!
        // Kinsoku MUST move '「' to line 2 ("「伝説の") so line 1 NEVER ends with '「'
        td.Content = FixedString256.From(jpBrackets);
        td.MaxWidth = 128f;
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> brLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.True(brLines.Count >= 3, $"Bracket sentence wraps cleanly (lines={brLines.Count})");
        for (int l = 0; l < brLines.Count - 1; l++)
        {
            int lastCp = brLines[l][brLines[l].Length - 1];
            Assert.True(
                !TextLayoutSystem.IsKinsokuLineEndProhibited(lastCp),
                $"Japanese line {l} ('{brLines[l]}') must NOT end with opening bracket U+{lastCp:X4}");
        }

        for (int l = 1; l < brLines.Count; l++)
        {
            int firstCp = brLines[l][0];
            Assert.True(
                !TextLayoutSystem.IsKinsokuLineStartProhibited(firstCp),
                $"Japanese line {l} ('{brLines[l]}') must NOT start with closing bracket/punct U+{firstCp:X4}");
        }

        // 3. Japanese small kana 'っ' prohibited at line start (width = 32 -> 1 char? Use width = 32? Wait: "あっ..." -> 1st char 'あ', 2nd 'っ'; test with prefix "さあっと" width = 64!)
        td.Content = FixedString256.From("さあっと敵を倒した。");
        td.MaxWidth = 64f; // 2 CJK chars = 64; 3rd char is 'っ' -> must pull 'あ' down so line 2 starts with "あっ"
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> kanaLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.True(kanaLines.Count >= 2, "Small kana text wraps");
        Assert.True(kanaLines[1][0] != 'っ', $"Small kana 'っ' must NOT start line 2 (got '{kanaLines[1]}')");

        // 4. Simplified Chinese multiline wrapping & Kinsoku punctuation ('，', '！')
        td.Content = FixedString256.From(zhSample);
        td.MaxWidth = 256f; // 8 CJK chars = 256; 9th char is '，' -> must NOT start line 2
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> zhLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.True(zhLines.Count >= 3, $"Simplified Chinese wraps cleanly without ASCII spaces (lines={zhLines.Count})");
        for (int l = 1; l < zhLines.Count; l++)
        {
            Assert.True(
                !TextLayoutSystem.IsKinsokuLineStartProhibited(zhLines[l][0]),
                $"Simplified Chinese line {l} ('{zhLines[l]}') must NOT start with Kinsoku char");
        }

        TextMeasureResult zhMeasured = TextLayoutSystem.MeasureTextUtf8(Encoding.UTF8.GetBytes(zhSample), in *font, 1.0f, maxWidth: 256f);
        Assert.Equal(zhLines.Count, zhMeasured.LineCount, "MeasureTextUtf8 Simplified Chinese LineCount matches layout");

        // 5. Mixed CJK + ASCII preserves intact Latin words ("HP") and numbers ("120", "250")
        td.Content = FixedString256.From(mixedSample);
        // Width chosen so "HPを 120" (32+32+10+48=122) fits on line 1, "敵に250" crosses boundary at width = 100
        td.MaxWidth = 100f;
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> mixedLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.True(mixedLines.Count >= 3, $"Mixed CJK+ASCII wraps into multiple lines (lines={mixedLines.Count})");
        bool foundHp = false;
        bool found120 = false;
        bool found250 = false;
        for (int l = 0; l < mixedLines.Count; l++)
        {
            if (mixedLines[l].Contains("HP", StringComparison.Ordinal))
            {
                foundHp = true;
            }

            if (mixedLines[l].Contains("120", StringComparison.Ordinal))
            {
                found120 = true;
            }

            if (mixedLines[l].Contains("250", StringComparison.Ordinal))
            {
                found250 = true;
            }
        }

        Assert.True(foundHp, "Mixed CJK+ASCII keeps 'HP' intact on one line");
        Assert.True(found120, "Mixed CJK+ASCII keeps '120' intact on one line");
        Assert.True(found250, "Mixed CJK+ASCII keeps '250' intact on one line (without splitting digits)");

        // 6. Explicit CJK->ASCII boundary rollback: "敵に250ダメージ" at MaxWidth=100 ("敵に"=64, "250"=48 -> 64+48=112 > 100)
        // Must roll back cleanly before '2' so Line 0 == "敵に" and Line 1 starts with intact "250"
        td.Content = FixedString256.From("敵に250ダメージ");
        td.MaxWidth = 100f;
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> numBoundaryLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.True(numBoundaryLines.Count >= 2, "Boundary-straddling CJK+number wraps");
        Assert.Equal("敵に", numBoundaryLines[0], "Line 0 breaks cleanly at CJK->ASCII boundary before '250'");
        Assert.True(numBoundaryLines[1].StartsWith("250", StringComparison.Ordinal), $"Line 1 starts with intact '250' (got '{numBoundaryLines[1]}')");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "CJK Kinsoku wrapping test has zero native leaks");
    }

    private static void TestCjkRichTextAndNewlinesAcrossWraps()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        string rawChars = "赤い炎が燃える。\r\n青い氷の世界！";
        string richText = "<color=#FF0000>赤い炎が燃える。</color>\r\n<color=#0088FF>青い氷の世界！</color>";

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("cjk_rich_font"), rawChars);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        TextData td = RenderComponentSystem.DefaultHudText(e, fh, richText);
        td.FontScale = 1.0f;
        td.MaxWidth = 128f; // 4 CJK chars per line -> wraps both paragraphs AND handles \r\n
        td.RichTextEnabled = 1;
        td.ShadowColor = ColorF.Transparent;

        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 256, 16);
        int emitted = TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        Assert.Equal(15, emitted, "Rich CJK text emits exact 15 visible glyphs across \\r\\n and wraps");

        // First 8 glyphs ("赤い炎が燃える。") must be red even across Kinsoku wrap!
        for (int i = 0; i < 8; i++)
        {
            Assert.Near(1f, glyphs[i].FillColor.R, 0.02f, $"Red glyph[{i}] keeps R=1 across CJK wrap");
            Assert.Near(0f, glyphs[i].FillColor.B, 0.02f, $"Red glyph[{i}] keeps B=0 across CJK wrap");
        }

        // Next 7 glyphs ("青い氷の世界！") must be blue!
        for (int i = 8; i < 15; i++)
        {
            Assert.Near(0f, glyphs[i].FillColor.R, 0.02f, $"Blue glyph[{i}] keeps R=0 after \\r\\n");
            Assert.Near(1f, glyphs[i].FillColor.B, 0.02f, $"Blue glyph[{i}] keeps B=1 after \\r\\n");
        }

        List<string> lines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.True(lines.Count >= 4, $"Rich CJK with \\r\\n produces >= 4 visual lines (got {lines.Count})");
        TextMeasureResult measured = TextLayoutSystem.MeasureTextUtf8(Encoding.UTF8.GetBytes(richText), in *font, 1.0f, maxWidth: 128f, richTextEnabled: true);
        Assert.Equal(lines.Count, measured.LineCount, "MeasureTextUtf8 rich CJK + \\r\\n LineCount matches layout");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "CJK rich text & newlines test has zero native leaks");
    }

    private static void TestCjkUnicodeRangePresetsAndBakeHelper()
    {
        NativeMemoryTracker.ResetStatsForTest();
        Assert.Equal(0x3000, UnicodeRange.CjkSymbolsAndPunctuation.StartCodepoint, "CjkSymbolsAndPunctuation start");
        Assert.Equal(0x303F, UnicodeRange.CjkSymbolsAndPunctuation.EndCodepoint, "CjkSymbolsAndPunctuation end");
        Assert.Equal(0x3040, UnicodeRange.Hiragana.StartCodepoint, "Hiragana start");
        Assert.Equal(0x309F, UnicodeRange.Hiragana.EndCodepoint, "Hiragana end");
        Assert.Equal(0x30A0, UnicodeRange.Katakana.StartCodepoint, "Katakana start");
        Assert.Equal(0x30FF, UnicodeRange.Katakana.EndCodepoint, "Katakana end");
        Assert.Equal(0xFF00, UnicodeRange.HalfwidthAndFullwidthForms.StartCodepoint, "HalfwidthAndFullwidthForms start");
        Assert.Equal(0xFFEF, UnicodeRange.HalfwidthAndFullwidthForms.EndCodepoint, "HalfwidthAndFullwidthForms end");
        Assert.Equal(0x4E00, UnicodeRange.CjkUnifiedIdeographs.StartCodepoint, "CjkUnifiedIdeographs start");
        Assert.Equal(0x9FFF, UnicodeRange.CjkUnifiedIdeographs.EndCodepoint, "CjkUnifiedIdeographs end");
        Assert.Equal(2048, SdfFontLoader.RecommendedCjkAtlasSize, "Recommended CJK atlas size is 2048");

        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(8 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 32);

        BundleId bundle = BundleId.Create(1, 1);
        // Use modest 1024 atlas in CI test for speed while verifying full BakeCjkSdfFromSystemOrFile path & fallback
        FontHandle cjkFont = SdfFontLoader.BakeCjkSdfFromSystemOrFile(
            null,
            ref bundleArena,
            ref world.Assets,
            bundle,
            StringId.Hash("cjk_baked_test"),
            pixelSize: 28f,
            atlasSize: 1024,
            sdfPadding: 4,
            maxUnicodeGlyphs: 1024,
            prebakeKanaAndPunctuation: true);
        FontAssetData* fontPtr = AssetSystem.TryGetFont(in world.Assets, cjkFont);
        Assert.True(fontPtr != null, "BakeCjkSdfFromSystemOrFile produces valid font on every OS");
        Assert.True(fontPtr->LineHeight > 0f, "Baked CJK/fallback font has positive LineHeight");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "CJK UnicodeRange & bake helper test has zero native leaks");
    }

    private static void TestImeInputStateAndSdlEventLifecycle()
    {
        InputState input = default;
        PlatformWindow win = default;

        // 1. Feed SDL_EVENT_TEXT_EDITING ("にほん", start=1, length=2) through PlatformSystem.ProcessPolledEvent
        byte[] compBytes = Encoding.UTF8.GetBytes("にほん\0");
        fixed (byte* compPtr = compBytes)
        {
            SDL.Event editEv = default;
            editEv.Type = (uint)SDL.EventType.TextEditing;
            editEv.Edit.WindowID = 0u;
            editEv.Edit.Text = (nint)compPtr;
            editEv.Edit.Start = 1;
            editEv.Edit.Length = 2;

            input.BeginFrame();
            PlatformSystem.ProcessPolledEvent(ref win, ref input, in editEv, 0u, null);
        }

        Assert.True(input.IsImeComposing, "TextEditing activates IsImeComposing");
        Assert.True(input.SuppressEditingKeysForIme, "SuppressEditingKeysForIme is true while composing");
        Assert.Equal((short)1, input.ImeCursorChars, "ImeCursorChars populated from SDL.TextEditingEvent.Start");
        Assert.Equal((short)2, input.ImeSelectionLengthChars, "ImeSelectionLengthChars populated from SDL.TextEditingEvent.Length");

        Span<char> compChars = stackalloc char[64];
        int compCharCount = input.CopyImeCompositionChars(compChars);
        Assert.Equal("にほん", new string(compChars.Slice(0, compCharCount)), "Composition UTF-8 decoded cleanly");

        // 2. Composition persists across BeginFrame() while user is still choosing candidates
        input.BeginFrame();
        Assert.True(input.IsImeComposing, "IME composition persists across BeginFrame()");
        Assert.True(input.SuppressEditingKeysForIme, "SuppressEditingKeysForIme persists across BeginFrame()");

        // 3. Same-frame Backspace + TextEditing("") suppresses editing key for THIS frame, then releases next frame
        byte[] emptyZ = { 0 };
        fixed (byte* emptyPtr = emptyZ)
        {
            SDL.Event clearEv = default;
            clearEv.Type = (uint)SDL.EventType.TextEditing;
            clearEv.Edit.Text = (nint)emptyPtr;
            clearEv.Edit.Start = 0;
            clearEv.Edit.Length = 0;

            input.BeginFrame();
            input.SetKey(KeyCode.Backspace, true);
            PlatformSystem.ProcessPolledEvent(ref win, ref input, in clearEv, 0u, null);
        }

        Assert.True(!input.IsImeComposing, "Empty TextEditing ends active composition");
        Assert.True(input.SuppressEditingKeysForIme, "Same-frame Backspace still suppressed when composition clears on that frame");

        input.BeginFrame();
        Assert.True(!input.SuppressEditingKeysForIme, "Next frame after composition cleared restores normal editing keys");

        // 4. TextInput commit automatically clears stale IME composition while delivering committed UTF-8
        input.SetImeComposition("ちゅうごく", cursorChars: 5, selectionLengthChars: 0);
        byte[] commitBytes = Encoding.UTF8.GetBytes("中国\0");
        fixed (byte* commitPtr = commitBytes)
        {
            SDL.Event commitEv = default;
            commitEv.Type = (uint)SDL.EventType.TextInput;
            commitEv.Text.Text = (nint)commitPtr;
            input.BeginFrame();
            PlatformSystem.ProcessPolledEvent(ref win, ref input, in commitEv, 0u, null);
        }

        Assert.True(!input.IsImeComposing, "TextInput commit clears active IME composition");
        Assert.True(input.HasTextInput, "Committed text recorded in HasTextInput");
        Span<char> committedChars = stackalloc char[64];
        int committedCount = input.CopyTextInputChars(committedChars);
        Assert.Equal("中国", new string(committedChars.Slice(0, committedCount)), "Committed CJK text matches '中国'");

        // 5. ApplyFocusLost clears composition cleanly
        input.SetImeComposition("テスト");
        Assert.True(input.IsImeComposing, "Composition active before focus loss");
        input.ApplyFocusLost();
        Assert.True(!input.IsImeComposing && !input.SuppressEditingKeysForIme, "ApplyFocusLost clears IME composition and latch");

        // 6. Over-capacity IME composition truncates safely at 3-byte UTF-8 rune boundary (never corrupts UTF-8!)
        string hugeCjk = new string('漢', 60); // 180 bytes > MaxImeCompositionBytes (128)
        byte[] hugeUtf8 = Encoding.UTF8.GetBytes(hugeCjk);
        input.SetImeCompositionUtf8(hugeUtf8);
        Assert.True(input.ImeCompositionLength <= InputState.MaxImeCompositionBytes, "Truncated within MaxImeCompositionBytes");
        Assert.Equal(0, input.ImeCompositionLength % 3, "Truncated 3-byte CJK composition stays on exact 3-byte rune boundary");
    }

    private static void TestUiTextInputUtf8SafetyAndCompositionFlow()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("ime_w"));
        FontHandle font = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("ime_f"), "日本語中国語にほん挨拶");
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, font);
        SceneId scene = SceneId.Create(1, 1);

        UiStyle boxStyle = UiStyle.DefaultButton(font);
        boxStyle.Width = UiSize.Fixed(300f);
        boxStyle.Height = UiSize.Fixed(44f);
        boxStyle.TextAlignH = TextAlignmentH.Left;

        StringId boxId = StringId.Hash("cjk_input");
        FixedString256 buf = FixedString256.From("日本語"); // 9 UTF-8 bytes (3x3)
        InputState input = default;
        ui.FocusedId = boxId;

        // 1. Live IME composition displays inline WITHOUT mutating committed buffer, and Backspace/Escape/Tab do NOT corrupt or steal focus
        input.BeginFrame();
        input.SetImeComposition("にほん", cursorChars: 2, selectionLengthChars: 1);
        input.SetKey(KeyCode.Backspace, true);
        input.SetKey(KeyCode.Escape, true);
        input.SetKey(KeyCode.Tab, true);

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool changedWhileIme = UiSystem.TextInput(ref ui, boxId, ref buf, in boxStyle, in input, in world.Assets);
        UiSystem.Button(ref ui, StringId.Hash("other_focusable"), "Next", in boxStyle, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        UiSystem.SyncToWorld(ref ui, ref world, scene);

        Assert.True(!changedWhileIme, "IME pre-edit composition does not report committed buffer mutation");
        Assert.Equal("日本語", buf.ToString(), "Committed buffer untouched by Backspace while IME composing");
        Assert.Equal(boxId, ui.FocusedId, "Escape and Tab during IME composition do not blur or steal TextInput focus");
        Assert.Equal((byte)1, ui.WantsOsTextInput, "Focused TextInput requests OS text input");
        Assert.True(ui.FocusedTextInputRect.Z > 299f, "FocusedTextInputRect populated for SetTextInputAreaFromUiRect");

        // Verify pooled TextData renders committed + live IME text ("日本語にほん") and underline sprites were emitted
        bool sawCombinedImeText = false;
        for (int i = 0; i < world.RenderComponents.TextCount; i++)
        {
            ref readonly TextData td = ref world.RenderComponents.Texts[i];
            if (td.Visible != 0)
            {
                string rendered = Encoding.UTF8.GetString(RenderComponentSystem.GetTextUtf8Span(in world.RenderComponents, in td));
                if (rendered == "日本語にほん")
                {
                    sawCombinedImeText = true;
                }
            }
        }

        Assert.True(sawCombinedImeText, "SyncToWorld renders live IME composition inline with committed CJK text");
        Assert.True(world.RenderComponents.SpriteCount >= 4, "SyncToWorld emits background, focus bar, IME underline, selection underline, and caret sprites");

        // 2. Commit frame: Enter + empty composition + TextInput("中国") -> commits "中国" cleanly without newline or blur
        input.BeginFrame();
        input.SetKey(KeyCode.Backspace, false);
        input.SetKey(KeyCode.Escape, false);
        input.SetKey(KeyCode.Tab, false);
        input.SetKey(KeyCode.Return, true);
        input.ClearImeComposition();
        input.AppendTextInput("中国");

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool changedOnCommit = UiSystem.TextInput(ref ui, boxId, ref buf, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(changedOnCommit, "IME commit mutates buffer");
        Assert.Equal("日本語中国", buf.ToString(), "Committed CJK appended cleanly after existing Japanese text");

        // 3. Normal editing after IME ends: Left moves by 3-byte rune, Backspace deletes full 3-byte CJK character!
        input.BeginFrame();
        input.SetKey(KeyCode.Return, false);
        input.SetKey(KeyCode.Left, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.TextInput(ref ui, boxId, ref buf, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        input.BeginFrame();
        input.SetKey(KeyCode.Left, false);
        input.SetKey(KeyCode.Backspace, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool bsChanged = UiSystem.TextInput(ref ui, boxId, ref buf, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(bsChanged, "Backspace removes CJK rune before caret");
        Assert.Equal("日本語国", buf.ToString(), "Deleted '中' cleanly at 3-byte UTF-8 boundary, preserving '国'");

        // Delete removes full 3-byte rune '国' at caret
        input.BeginFrame();
        input.SetKey(KeyCode.Backspace, false);
        input.SetKey(KeyCode.Delete, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool delChanged = UiSystem.TextInput(ref ui, boxId, ref buf, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(delChanged, "Delete removes CJK rune at caret");
        Assert.Equal("日本語", buf.ToString(), "Deleted '国' cleanly at 3-byte UTF-8 boundary");

        // 4. Truncation near FixedString256.MaxBytes (252 bytes) NEVER writes partial 3-byte CJK bytes!
        // Fill 250 bytes (83x3 = 249 + 1 ASCII 'A' = 250 bytes, leaving 2 bytes free!)
        FixedString256 nearFull = FixedString256.From(new string('漢', 83) + "A");
        Assert.Equal(250, nearFull.Length, "Buffer prepared with 250/252 UTF-8 bytes (2 bytes remaining)");

        StringId nearFullId = StringId.Hash("near_full_box");
        ui.FocusedId = nearFullId;
        input.BeginFrame();
        input.SetKey(KeyCode.Delete, false);
        input.AppendTextInput("日"); // 3 bytes into 2 remaining bytes -> must insert 0 bytes!
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool truncChanged = UiSystem.TextInput(ref ui, nearFullId, ref nearFull, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(!truncChanged, "3-byte CJK char refuses partial write into 2 remaining bytes");
        Assert.Equal(250, nearFull.Length, "Buffer length remains intact without partial UTF-8 bytes");
        Assert.True(Rune.TryGetRuneAt(nearFull.ToString(), nearFull.ToString().Length - 1, out _), "Buffer remains valid UTF-8");

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UI TextInput UTF-8 & IME test has zero native leaks");
    }

    private static void TestMultilineTextInputAndCaretMeasurement()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("ml_w"));
        FontHandle font = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("ml_f"), "日本語テスト二行目");
        FontAssetData* fontPtr = AssetSystem.TryGetFont(in world.Assets, font);
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, font);
        SceneId scene = SceneId.Create(1, 1);

        UiStyle mlStyle = UiStyle.DefaultButton(font);
        mlStyle.Width = UiSize.Fixed(220f);
        mlStyle.Height = UiSize.Fixed(120f);
        mlStyle.TextAlignH = TextAlignmentH.Left;
        mlStyle.TextAlignV = TextAlignmentV.Top;

        StringId mlId = StringId.Hash("ml_box");
        FixedString256 buf = FixedString256.From("日本語");
        InputState input = default;
        ui.FocusedId = mlId;

        // 1. Enter inserts '\n' in MultilineTextInput and sets WantsMultilineTextInput = 1
        input.BeginFrame();
        input.SetKey(KeyCode.Return, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool entered = UiSystem.MultilineTextInput(ref ui, mlId, ref buf, in mlStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(entered, "Enter mutates MultilineTextInput");
        Assert.Equal("日本語\n", buf.ToString(), "Enter inserts newline cleanly");
        Assert.Equal((byte)1, ui.WantsMultilineTextInput, "WantsMultilineTextInput set for multiline TextInput");

        // 2. Append second Japanese line
        input.BeginFrame();
        input.SetKey(KeyCode.Return, false);
        input.AppendTextInput("二行目");
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool appended = UiSystem.MultilineTextInput(ref ui, mlId, ref buf, in mlStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        UiSystem.SyncToWorld(ref ui, ref world, scene);
        Assert.True(appended, "Second line appended");
        Assert.Equal("日本語\n二行目", buf.ToString(), "Multiline CJK buffer holds two lines");

        // Verify MeasureCaretPositionUtf8 places end-of-line-2 strictly below line 1
        byte[] mlUtf8 = Encoding.UTF8.GetBytes("日本語\n二行目");
        TextCaretLayoutResult cLine1 = TextLayoutSystem.MeasureCaretPositionUtf8(mlUtf8, 3, in *fontPtr, 1.0f, maxWidth: 192f, TextAlignmentH.Left, TextAlignmentV.Top);
        TextCaretLayoutResult cLine2 = TextLayoutSystem.MeasureCaretPositionUtf8(mlUtf8, mlUtf8.Length, in *fontPtr, 1.0f, maxWidth: 192f, TextAlignmentH.Left, TextAlignmentV.Top);
        Assert.Equal(0, cLine1.LineIndex, "Byte 3 ('本') is on visual line 0");
        Assert.Equal(1, cLine2.LineIndex, "End of line 2 is on visual line 1");
        Assert.True(cLine2.CaretY < cLine1.CaretY - 20f, "Line 2 caret Y is strictly below line 1 in Y-up UI space");

        // 3. Up arrow moves caret from line 2 col 3 ("二行目|") to line 1 col 3 ("日本語|"), then typing inserts on line 1!
        input.BeginFrame();
        input.SetKey(KeyCode.Up, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, mlId, ref buf, in mlStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        input.BeginFrame();
        input.SetKey(KeyCode.Up, false);
        input.AppendTextInput("!");
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, mlId, ref buf, in mlStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal("日本語!\n二行目", buf.ToString(), "Up arrow moved caret to line 1 end on exact UTF-8 rune boundary");

        // 4. Verify CJK soft-wrapped caret positioning without explicit '\n'
        byte[] wrapCjk = Encoding.UTF8.GetBytes("日本語テスト"); // 6 chars * 32 = 192px; at maxWidth = 96 -> 3 chars per line (2 lines)
        TextCaretLayoutResult cWrapStart = TextLayoutSystem.MeasureCaretPositionUtf8(wrapCjk, 0, in *fontPtr, 1.0f, maxWidth: 96f, TextAlignmentH.Left, TextAlignmentV.Top);
        TextCaretLayoutResult cWrapLine2 = TextLayoutSystem.MeasureCaretPositionUtf8(wrapCjk, 12, in *fontPtr, 1.0f, maxWidth: 96f, TextAlignmentH.Left, TextAlignmentV.Top);
        Assert.Equal(2, cWrapLine2.LineCount, "6 CJK chars wrap into 2 lines at maxWidth=96");
        Assert.Equal(0, cWrapStart.LineIndex, "Start caret is on line 0");
        Assert.Equal(1, cWrapLine2.LineIndex, "Byte 12 (5th CJK char) wraps onto line 1");
        Assert.True(cWrapLine2.CaretY < cWrapStart.CaretY - 20f, "Soft-wrapped CJK caret moves down to line 1");

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Multiline TextInput & caret test has zero native leaks");
    }

    private static void TestLogicalImeAreaCoordinateConversion()
    {
        // Standard 16:9 1:1 mapping
        Vec4 uiRect = new Vec4(100f, 200f, 300f, 40f);
        PlatformSystem.ComputeLogicalImeAreaFromUiRect(
            in uiRect,
            uiCaretX: 160f,
            viewportWidth: 1280f,
            viewportHeight: 720f,
            logicalWindowWidth: 1280,
            logicalWindowHeight: 720,
            out int lx,
            out int ly,
            out int lw,
            out int lh,
            out int cursorOff);

        Assert.Equal(100, lx, "1:1 logical X == 100");
        Assert.Equal(480, ly, "1:1 logical Y == 720 - (200 + 40) == 480");
        Assert.Equal(300, lw, "1:1 logical W == 300");
        Assert.Equal(40, lh, "1:1 logical H == 40");
        Assert.Equal(60, cursorOff, "1:1 cursorOffsetX == 160 - 100 == 60");

        // Ultrawide 21:9 (2560x1080) with 1280x720 virtual UI -> centered horizontal pillarbox offset = +320 logical px
        Vec4 originRect = new Vec4(0f, 0f, 200f, 40f);
        PlatformSystem.ComputeLogicalImeAreaFromUiRect(
            in originRect,
            uiCaretX: 50f,
            viewportWidth: 1280f,
            viewportHeight: 720f,
            logicalWindowWidth: 2560,
            logicalWindowHeight: 1080,
            out int ux,
            out int uy,
            out int uw,
            out int uh,
            out int uCur);

        Assert.Equal(320, ux, "Ultrawide X=0 maps to centered +320px");
        Assert.Equal(1020, uy, "Ultrawide bottom-anchored 40px box maps to Y=1080-60=1020");
        Assert.Equal(300, uw, "Ultrawide width scales 1.5x (200 -> 300)");
        Assert.Equal(60, uh, "Ultrawide height scales 1.5x (40 -> 60)");
        Assert.Equal(75, uCur, "Ultrawide caret offset scales 1.5x (50 -> 75)");
    }

    private static void TestZeroGcHotPathsAndZeroLeaks()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 64);

        string sample = "HPを 120 回復する！勇者は「伝説の剣」を装備した。勇士拔出传说之剑！";
        BundleId bundle = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("gc_cjk_w"));
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("gc_cjk_f"), sample + "にほん");
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        byte[] sampleUtf8 = Encoding.UTF8.GetBytes(sample);
        TextData td = RenderComponentSystem.DefaultHudText(e, fh, sample);
        td.FontScale = 1.0f;
        td.MaxWidth = 180f;
        td.MaxHeight = 96f;
        td.MinFontScale = 0.2f;
        td.MaxLines = 3;
        td.AutoSizeMode = TextAutoSizeMode.ShrinkToFit;
        td.OverflowMode = TextOverflowMode.Ellipsis;
        td.ShadowColor = ColorF.Transparent;

        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 512, 16);
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, fh);
        SceneId uiScene = SceneId.Create(2, 1);
        UiStyle mlStyle = UiStyle.DefaultButton(fh);
        mlStyle.Width = UiSize.Fixed(220f);
        mlStyle.Height = UiSize.Fixed(90f);
        mlStyle.Multiline = 1;
        mlStyle.WrapText = 1;
        mlStyle.TextAutoSize = TextAutoSizeMode.ShrinkToFit;
        mlStyle.TextOverflow = TextOverflowMode.Ellipsis;
        mlStyle.MinFontScale = 0.25f;

        StringId mlId = StringId.Hash("gc_ml_box");
        FixedString256 buf = FixedString256.From("日本語テスト");
        InputState input = default;
        input.SetImeCompositionUtf8("にほん"u8, cursorChars: 2, selectionLengthChars: 1);
        ui.FocusedId = mlId;

        // Warmup JIT & pools
        for (int w = 0; w < 2; w++)
        {
            glyphs.Clear();
            TextLayoutSystem.ComputeAutoFitScale(in td, sampleUtf8, in *font);
            TextLayoutSystem.MeasureTextUtf8(sampleUtf8, in *font, 1.0f, maxWidth: 180f);
            TextLayoutSystem.MeasureCaretPositionUtf8(sampleUtf8, 12, in *font, 1.0f, maxWidth: 180f);
            TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);

            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.MultilineTextInput(ref ui, mlId, ref buf, in mlStyle, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
        }

        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 50; iter++)
        {
            glyphs.Clear();
            float s = TextLayoutSystem.ComputeAutoFitScale(in td, sampleUtf8, in *font);
            TextMeasureResult m = TextLayoutSystem.MeasureTextUtf8(sampleUtf8, in *font, s, maxWidth: 180f);
            TextCaretLayoutResult c = TextLayoutSystem.MeasureCaretPositionUtf8(sampleUtf8, 12, in *font, s, maxWidth: 180f);
            int emitted = TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
            if (m.LineCount < 0 || c.LineCount < 0 || emitted < 0)
            {
                throw new InvalidOperationException("Unreachable");
            }

            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.MultilineTextInput(ref ui, mlId, ref buf, in mlStyle, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
        }

        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        Assert.Equal(0L, gcDelta, "50 iterations of AutoFit + CJK Kinsoku + Ellipsis + IME Multiline TextInput + SyncToWorld allocate 0 GC bytes");

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero-GC AutoFit/CJK/IME test has zero native leaks");
    }
}
