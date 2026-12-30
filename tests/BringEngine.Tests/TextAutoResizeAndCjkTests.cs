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
using BringEngine.Simulation.Deterministic;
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
        Assert.Run("Regression_ExactFitFloatRoundTripParity", &TestExactFitFloatRoundTripParity);
        Assert.Run("Regression_FinitenessInvalidEnumAndTagOnlyGuards", &TestFinitenessInvalidEnumAndTagOnlyGuards);
        Assert.Run("Regression_EmptyTextEditingTickInputLatchAndClearComposition", &TestEmptyTextEditingTickInputLatchAndClearComposition);
        Assert.Run("Regression_TextInputClippingAndSameFrameFocusSwitch", &TestTextInputClippingAndSameFrameFocusSwitch);
        Assert.Run("Regression_CjkFontValidationAndErrorRollback", &TestCjkFontValidationAndErrorRollback);
        Assert.Run("Regression_UiSystemImeMultilineEdges", &TestUiSystemImeMultilineEdges);
        Assert.Run("Regression_PathologicalKinsokuRichEllipsisAndHugeWord", &TestPathologicalKinsokuRichEllipsisAndHugeWord);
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

    private static void TestExactFitFloatRoundTripParity()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("roundtrip_f"), ReadOnlySpan<char>.Empty);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);
        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 256, 16);

        // Case 1: 6 ASCII chars (pen = 96f) at FontScale = 0.45f -> mw = 96f * 0.45f = 43.2f (43.2f / 0.45f loses 1 ULP)
        string s6 = "ABCDEF";
        byte[] u6 = Encoding.UTF8.GetBytes(s6);
        TextMeasureResult m6Unwrapped = TextLayoutSystem.MeasureTextUtf8(u6, in *font, 0.45f);
        TextMeasureResult m6Exact = TextLayoutSystem.MeasureTextUtf8(u6, in *font, 0.45f, maxWidth: m6Unwrapped.Size.X);
        Assert.Equal(1, m6Exact.LineCount, "Exact-fit 6-char text at 0.45f stays on 1 line in MeasureTextUtf8");

        float shrink6 = TextLayoutSystem.ComputeAutoFitScale(
            u6,
            in *font,
            baseFontScale: 0.45f,
            TextAutoSizeMode.ShrinkToFit,
            maxWidth: m6Unwrapped.Size.X,
            maxHeight: 0f,
            minFontScale: 0.1f,
            maxLines: 1,
            allowWrap: false);
        Assert.Near(0.45f, shrink6, 1e-5f, "ShrinkToFit preserves exact baseFontScale 0.45f on exact-fit text");

        TextCaretLayoutResult caret6 = TextLayoutSystem.MeasureCaretPositionUtf8(u6, u6.Length, in *font, 0.45f, maxWidth: m6Unwrapped.Size.X);
        Assert.Equal(1, caret6.LineCount, "MeasureCaretPositionUtf8 keeps exact-fit 6-char text at 0.45f on 1 line");

        TextData td6 = RenderComponentSystem.DefaultHudText(e, fh, s6);
        td6.FontScale = 0.45f;
        td6.MaxWidth = m6Unwrapped.Size.X;
        td6.MaxLines = 1;
        td6.OverflowMode = TextOverflowMode.Ellipsis;
        td6.ShadowColor = ColorF.Transparent;
        TextLayoutSystem.LayoutTextIntoGlyphs(in td6, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> lines6 = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.Equal(1, lines6.Count, "LayoutTextIntoGlyphs keeps exact-fit 6-char text on 1 line");
        Assert.Equal(s6, lines6[0], "Exact-fit 6-char text at 0.45f does NOT spuriously ellipsize");

        // Case 2: 27 ASCII chars at FontScale = 0.42f
        string s27 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0";
        byte[] u27 = Encoding.UTF8.GetBytes(s27);
        TextMeasureResult m27Unwrapped = TextLayoutSystem.MeasureTextUtf8(u27, in *font, 0.42f);
        TextMeasureResult m27Exact = TextLayoutSystem.MeasureTextUtf8(u27, in *font, 0.42f, maxWidth: m27Unwrapped.Size.X);
        Assert.Equal(1, m27Exact.LineCount, "Exact-fit 27-char text at 0.42f stays on 1 line");

        float shrink27 = TextLayoutSystem.ComputeAutoFitScale(
            u27,
            in *font,
            baseFontScale: 0.42f,
            TextAutoSizeMode.ShrinkToFit,
            maxWidth: m27Unwrapped.Size.X,
            maxHeight: 0f,
            minFontScale: 0.1f,
            maxLines: 1,
            allowWrap: false);
        Assert.Near(0.42f, shrink27, 1e-5f, "ShrinkToFit preserves exact baseFontScale 0.42f on 27-char exact-fit text");

        td6.Content = FixedString256.From(s27);
        td6.FontScale = 0.42f;
        td6.MaxWidth = m27Unwrapped.Size.X;
        glyphs.Clear();
        TextLayoutSystem.LayoutTextIntoGlyphs(in td6, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> lines27 = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.Equal(1, lines27.Count, "27-char text at 0.42f stays on 1 line");
        Assert.Equal(s27, lines27[0], "27-char exact-fit text at 0.42f has no spurious ellipsis");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Exact-fit float round-trip test has zero native leaks");
    }

    private static void TestFinitenessInvalidEnumAndTagOnlyGuards()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("guard_w"));
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("guard_f"), ReadOnlySpan<char>.Empty);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        byte[] hello = Encoding.UTF8.GetBytes("Hello World");
        byte[] tagOnly = Encoding.UTF8.GetBytes("<color=#FF0000></color>");

        // MeasureTextUtf8 rejects NaN/Inf fontScale and sanitizes NaN/Inf/<=0 lineSpacing, letterSpacing, maxWidth
        TextMeasureResult mNaN = TextLayoutSystem.MeasureTextUtf8(hello, in *font, float.NaN);
        TextMeasureResult mInf = TextLayoutSystem.MeasureTextUtf8(hello, in *font, float.PositiveInfinity);
        TextMeasureResult mNeg = TextLayoutSystem.MeasureTextUtf8(hello, in *font, -1f);
        Assert.Equal(0, mNaN.CharCount, "NaN fontScale returns default");
        Assert.Equal(0, mInf.CharCount, "+Inf fontScale returns default");
        Assert.Equal(0, mNeg.CharCount, "Negative fontScale returns default");

        TextMeasureResult mSan = TextLayoutSystem.MeasureTextUtf8(hello, in *font, 0.5f, maxWidth: float.NaN, letterSpacing: float.NaN, lineSpacing: float.NaN);
        Assert.True(float.IsFinite(mSan.Size.X) && float.IsFinite(mSan.Size.Y) && mSan.Size.X > 0f && mSan.Size.Y > 0f, "NaN spacing/maxWidth sanitized cleanly");

        // ComputeAutoFitScale guards: invalid enum, empty string, tag-only rich text, NaN/Inf, Min > Max
        float sBadEnum = TextLayoutSystem.ComputeAutoFitScale(hello, in *font, 0.5f, (TextAutoSizeMode)99, maxWidth: 100f, maxHeight: 40f);
        Assert.Near(0.5f, sBadEnum, 1e-6f, "Invalid TextAutoSizeMode enum returns baseFontScale");

        float sEmpty = TextLayoutSystem.ComputeAutoFitScale(ReadOnlySpan<byte>.Empty, in *font, 0.5f, TextAutoSizeMode.BestFit, maxWidth: 100f, maxHeight: 40f);
        Assert.Near(0.5f, sEmpty, 1e-6f, "Empty text returns baseFontScale");

        float sTagOnlyBest = TextLayoutSystem.ComputeAutoFitScale(tagOnly, in *font, 0.5f, TextAutoSizeMode.BestFit, maxWidth: 300f, maxHeight: 100f, richTextEnabled: true);
        Assert.Near(0.5f, sTagOnlyBest, 1e-6f, "Tag-only rich text under BestFit returns baseFontScale (never inflates to 16x)");

        float sTagOnlyShrink = TextLayoutSystem.ComputeAutoFitScale(tagOnly, in *font, 0.5f, TextAutoSizeMode.ShrinkToFit, maxWidth: 50f, maxHeight: 20f, richTextEnabled: true);
        Assert.Near(0.5f, sTagOnlyShrink, 1e-6f, "Tag-only rich text under ShrinkToFit returns baseFontScale");

        float sNanLetter = TextLayoutSystem.ComputeAutoFitScale(hello, in *font, 1.0f, TextAutoSizeMode.ShrinkToFit, maxWidth: 80f, maxHeight: 40f, letterSpacing: float.NaN, lineSpacing: float.PositiveInfinity);
        Assert.True(float.IsFinite(sNanLetter) && sNanLetter < 1.0f, "NaN letterSpacing/Inf lineSpacing still shrinks cleanly instead of poisoning penX");

        float sMinGtMax = TextLayoutSystem.ComputeAutoFitScale(hello, in *font, 0.5f, TextAutoSizeMode.BestFit, maxWidth: 200f, maxHeight: 60f, minFontScale: 1.5f, maxFontScale: 0.8f);
        Assert.True(float.IsFinite(sMinGtMax) && sMinGtMax <= 0.801f, "MinFontScale > MaxFontScale clamps safely without crashing");

        // UiSystem.SyncToWorld sanitizes non-finite FontScale/LineSpacing/MinFontScale/MaxFontScale on emitted TextData
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, fh);
        InputState input = default;
        UiStyle badStyle = UiStyle.DefaultLabel(fh);
        badStyle.FontScale = float.PositiveInfinity;
        badStyle.LineSpacing = float.PositiveInfinity;
        badStyle.MinFontScale = float.PositiveInfinity;
        badStyle.MaxFontScale = float.NaN;
        badStyle.TextAutoSize = TextAutoSizeMode.ShrinkToFit;
        badStyle.Width = UiSize.Fixed(120f);
        badStyle.Height = UiSize.Fixed(40f);

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.Label(ref ui, StringId.Hash("inf_lbl"), "Sanitized", in badStyle, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        UiSystem.SyncToWorld(ref ui, ref world, SceneId.Create(1, 1));

        Assert.True(world.RenderComponents.TextCount > 0, "Sanitized label emitted TextData");
        ref readonly TextData emittedTd = ref world.RenderComponents.Texts[0];
        Assert.True(float.IsFinite(emittedTd.FontScale) && emittedTd.FontScale > 0f, "Inf FontScale sanitized");
        Assert.True(float.IsFinite(emittedTd.LineSpacing) && emittedTd.LineSpacing > 0f, "Inf LineSpacing sanitized");
        Assert.Near(0f, emittedTd.MinFontScale, 1e-6f, "Inf MinFontScale sanitized to 0");
        Assert.Near(0f, emittedTd.MaxFontScale, 1e-6f, "NaN MaxFontScale sanitized to 0");

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Finiteness/enum/tag-only guard test has zero native leaks");
    }

    private static void TestEmptyTextEditingTickInputLatchAndClearComposition()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 32);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);

        // 1. Empty TextEditing("") when NO prior composition was active must NOT set SuppressEditingKeysForIme
        InputState input = default;
        PlatformWindow win = default;
        byte[] emptyZ = { 0 };
        fixed (byte* emptyPtr = emptyZ)
        {
            SDL.Event emptyEv = default;
            emptyEv.Type = (uint)SDL.EventType.TextEditing;
            emptyEv.Edit.Text = (nint)emptyPtr;

            input.BeginFrame();
            PlatformSystem.ProcessPolledEvent(ref win, ref input, in emptyEv, 0u, null);
        }

        Assert.True(!input.IsImeComposing, "Empty TextEditing when idle leaves IsImeComposing false");
        Assert.True(!input.SuppressEditingKeysForIme, "Empty TextEditing when idle does NOT spuriously suppress editing keys");

        // Verify empty SetImeComposition("") & SetImeCompositionUtf8(empty) also keep SuppressEditingKeysForIme false
        input.SetImeComposition(ReadOnlySpan<char>.Empty);
        input.SetImeCompositionUtf8(ReadOnlySpan<byte>.Empty);
        Assert.True(!input.SuppressEditingKeysForIme, "Empty SetImeComposition overloads do not spuriously latch when idle");

        // Backspace & Escape work normally on UiSystem.TextInput when idle empty TextEditing arrived
        UiStyle boxStyle = UiStyle.DefaultButton(FontHandle.Invalid);
        StringId boxId = StringId.Hash("idle_te_box");
        FixedString256 buf = FixedString256.From("AB");
        ui.FocusedId = boxId;
        input.SetKey(KeyCode.Backspace, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool bsOk = UiSystem.TextInput(ref ui, boxId, ref buf, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(bsOk && buf.ToString() == "A", "Backspace works normally after idle empty TextEditing");

        input.BeginFrame();
        input.SetKey(KeyCode.Backspace, false);
        input.SetKey(KeyCode.Escape, true);
        input.SetImeComposition(ReadOnlySpan<char>.Empty);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.TextInput(ref ui, boxId, ref buf, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal(StringId.Empty, ui.FocusedId, "Escape blurs normally after idle empty TextEditing");

        // 2. Empty TextEditing("") ending an ACTIVE composition STILL suppresses editing keys for that frame
        input.BeginFrame();
        input.SetKey(KeyCode.Escape, false);
        input.SetImeComposition("にほん");
        Assert.True(input.IsImeComposing && input.SuppressEditingKeysForIme, "Active composition latches");

        input.BeginFrame();
        fixed (byte* emptyPtr = emptyZ)
        {
            SDL.Event endEv = default;
            endEv.Type = (uint)SDL.EventType.TextEditing;
            endEv.Edit.Text = (nint)emptyPtr;
            PlatformSystem.ProcessPolledEvent(ref win, ref input, in endEv, 0u, null);
        }

        Assert.True(!input.IsImeComposing, "Active composition cleared by empty TextEditing");
        Assert.True(input.SuppressEditingKeysForIme, "Same-frame empty TextEditing ending active composition retains SuppressEditingKeysForIme");

        // 3. TickInputLatch preserves SuppressEditingKeysForIme across a 0-tick render frame and clears on next tick
        TickInputLatch latch = default;
        InputState raw = default;
        raw.BeginFrame();
        raw.SetImeComposition("にほん");
        TickInputLatchSystem.ResetFrom(ref latch, in raw);

        // Render frame 1 (0 sim ticks): composition ends on Backspace
        raw.BeginFrame();
        raw.SetKey(KeyCode.Backspace, true);
        raw.ClearImeComposition();
        Assert.True(!raw.IsImeComposing && raw.SuppressEditingKeysForIme, "Raw frame 1 has SuppressEditingKeysForIme == true");
        TickInputLatchSystem.LatchFrame(ref latch, in raw);

        // Render frame 2 (1 sim tick): raw no longer has SuppressEditingKeysForIme, but latched tick MUST preserve it!
        raw.BeginFrame();
        raw.SetKey(KeyCode.Backspace, false);
        Assert.True(!raw.SuppressEditingKeysForIme, "Raw frame 2 cleared SuppressEditingKeysForIme");
        TickInputLatchSystem.LatchFrame(ref latch, in raw);

        InputState tick1 = TickInputLatchSystem.ConsumeTick(ref latch, in raw);
        Assert.True(tick1.IsKeyPressed(KeyCode.Backspace), "Tick 1 receives latched Backspace");
        Assert.True(tick1.SuppressEditingKeysForIme, "Tick 1 preserves SuppressEditingKeysForIme across 0-tick frame");

        InputState tick2 = TickInputLatchSystem.ConsumeTick(ref latch, in raw);
        Assert.True(!tick2.SuppressEditingKeysForIme, "Tick 2 clears SuppressEditingKeysForIme after latch drain");

        // 4. PlatformSystem.ClearComposition null-window safety
        PlatformWindow nullWin = default;
        Assert.True(!PlatformSystem.ClearComposition(ref nullWin), "ClearComposition returns false safely on null window");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Empty TextEditing / TickInputLatch / ClearComposition test has zero native leaks");
    }

    private static void TestTextInputClippingAndSameFrameFocusSwitch()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("sw_w"));
        FontHandle font = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("sw_f"), "日本語");
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, font);
        SceneId scene = SceneId.Create(1, 1);

        UiStyle mlStyle = UiStyle.DefaultButton(font);
        mlStyle.Width = UiSize.Fixed(200f);
        mlStyle.Height = UiSize.Fixed(80f);
        mlStyle.Anchor = UiAnchor.BottomLeft;
        mlStyle.AnchorOffset = new Vec2(20f, 120f);
        mlStyle.Multiline = 1;
        mlStyle.ClipChildren = 0;

        UiStyle singleStyle = UiStyle.DefaultButton(font);
        singleStyle.Width = UiSize.Fixed(200f);
        singleStyle.Height = UiSize.Fixed(40f);
        singleStyle.Anchor = UiAnchor.BottomLeft;
        singleStyle.AnchorOffset = new Vec2(20f, 20f);
        singleStyle.Multiline = 0;
        singleStyle.ClipChildren = 0;

        StringId idA = StringId.Hash("ti_multiline_a");
        StringId idB = StringId.Hash("ti_single_b");
        FixedString256 bufA = FixedString256.From("MultilineA");
        FixedString256 bufB = FixedString256.From("SingleB");
        InputState input = default;
        ui.FocusedId = idA;

        // Frame 1: lay out A (focused multiline) and B (single-line) and verify TextInput text HasClipRect == 1
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.TextInput(ref ui, idA, ref bufA, in mlStyle, in input, in world.Assets);
        UiSystem.TextInput(ref ui, idB, ref bufB, in singleStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        UiSystem.SyncToWorld(ref ui, ref world, scene);

        Assert.Equal((byte)1, ui.WantsMultilineTextInput, "Multiline A sets WantsMultilineTextInput == 1");
        Assert.True(world.RenderComponents.TextCount >= 2, "Both TextInputs emitted TextData");
        for (int i = 0; i < world.RenderComponents.TextCount; i++)
        {
            ref readonly TextData td = ref world.RenderComponents.Texts[i];
            if (td.Visible != 0)
            {
                Assert.Equal((byte)1, td.HasClipRect, $"TextInput[{i}] clips text to widget box even when ClipChildren == 0");
                Assert.Near(200f, td.ClipRect.Z, 0.1f, $"TextInput[{i}] ClipRect width matches widget box");
            }
        }

        // Frame 2: click directly on B (center x=120, y=40 -> mouseY = 720 - 40 = 680) while A executes BEFORE B, with typed 'X'
        input.BeginFrame();
        input.MouseX = 120f;
        input.MouseY = 720f - 40f;
        input.MouseButtonsDown = 1u;
        input.AppendTextInput("X");

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool chA = UiSystem.TextInput(ref ui, idA, ref bufA, in mlStyle, in input, in world.Assets);
        bool chB = UiSystem.TextInput(ref ui, idB, ref bufB, in singleStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        Assert.True(!chA && bufA.ToString() == "MultilineA", "A does NOT consume typed text when clicking directly onto B");
        Assert.True(chB && bufB.ToString() == "SingleBX", "B receives typed text on same-frame focus switch");
        Assert.Equal(idB, ui.FocusedId, "FocusedId switches cleanly to B");
        Assert.Equal((byte)0, ui.WantsMultilineTextInput, "WantsMultilineTextInput resets to 0 for single-line B");
        Assert.Equal((byte)0, ui.Nodes[1].IsFocused, "Node A is no longer marked focused");
        Assert.Equal((byte)1, ui.Nodes[2].IsFocused, "Node B is marked focused");

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "TextInput clipping & focus-switch test has zero native leaks");
    }

    private static void TestCjkFontValidationAndErrorRollback()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 32);
        BundleId bundle = BundleId.Create(1, 1);

        string tempCorrupt = Path.Combine(Path.GetTempPath(), $"bring_corrupt_cjk_{Guid.NewGuid():N}.ttf");
        try
        {
            // 1. Negative maxUnicodeGlyphs throws ArgumentOutOfRangeException upfront
            bool threwArg = false;
            try
            {
                SdfFontLoader.BakeCjkSdfFromSystemOrFile(
                    null,
                    ref bundleArena,
                    ref world.Assets,
                    bundle,
                    StringId.Hash("neg_cap"),
                    pixelSize: 28f,
                    atlasSize: 512,
                    sdfPadding: 4,
                    maxUnicodeGlyphs: -1);
            }
            catch (ArgumentOutOfRangeException)
            {
                threwArg = true;
            }

            Assert.True(threwArg, "Negative maxUnicodeGlyphs throws ArgumentOutOfRangeException");
            Assert.Equal((nuint)0u, bundleArena.Offset, "Failed validation leaves bundleArena untouched");

            // 2. Corrupt preferredTtfPath throws InvalidOperationException with bundleArena rolled back
            File.WriteAllBytes(tempCorrupt, new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0xFF, 0xFE });
            nuint offsetBefore = bundleArena.Offset;
            bool threwCorrupt = false;
            try
            {
                SdfFontLoader.BakeCjkSdfFromSystemOrFile(
                    tempCorrupt,
                    ref bundleArena,
                    ref world.Assets,
                    bundle,
                    StringId.Hash("corrupt_cjk"),
                    pixelSize: 28f,
                    atlasSize: 512,
                    sdfPadding: 4,
                    maxUnicodeGlyphs: 64);
            }
            catch (InvalidOperationException)
            {
                threwCorrupt = true;
            }

            Assert.True(threwCorrupt, "Corrupt preferred CJK font throws InvalidOperationException");
            Assert.Equal(offsetBefore, bundleArena.Offset, "Corrupt preferred CJK font rolls back bundleArena");

            // 3. Missing preferredTtfPath falls back cleanly with valid font & 0 leaks
            FontHandle fbFont = SdfFontLoader.BakeCjkSdfFromSystemOrFile(
                Path.Combine(Path.GetTempPath(), $"definitely_missing_{Guid.NewGuid():N}.ttf"),
                ref bundleArena,
                ref world.Assets,
                bundle,
                StringId.Hash("missing_cjk_fb"),
                pixelSize: 28f,
                atlasSize: 512,
                sdfPadding: 4,
                maxUnicodeGlyphs: 256,
                prebakeKanaAndPunctuation: false);
            Assert.True(AssetSystem.TryGetFont(in world.Assets, fbFont) != null, "Missing preferredTtfPath falls back cleanly");
            AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        }
        finally
        {
            if (File.Exists(tempCorrupt))
            {
                File.Delete(tempCorrupt);
            }

            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "CJK font validation & rollback test has zero native leaks");
    }

    private static void TestUiSystemImeMultilineEdges()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bundle, StringId.Hash("edg_w"));
        string cjkPool = "あいうえおかきくけこさしすせそ日本語";
        FontHandle font = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("edg_f"), cjkPool);
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, font);
        SceneId scene = SceneId.Create(1, 1);

        // 1. 3-line wrapped IME composition + 2-line wrapped conversion clause selection emits middle-line & multi-line underlines
        UiStyle mlBox = UiStyle.DefaultButton(font);
        mlBox.Width = UiSize.Fixed(120f); // innerW = 120 - 28 = 92 (fits 2 CJK chars at 32*1.0 -> 3+ lines for 7 chars!)
        mlBox.Height = UiSize.Fixed(180f);
        mlBox.FontScale = 1.0f;
        mlBox.TextAlignH = TextAlignmentH.Left;
        mlBox.TextAlignV = TextAlignmentV.Top;
        mlBox.Multiline = 1;
        mlBox.WrapText = 1;

        StringId imeWrapId = StringId.Hash("ime_3line");
        FixedString256 bufWrap = default;
        InputState input = default;
        ui.FocusedId = imeWrapId;
        input.BeginFrame();
        // 7 CJK chars at 2 chars/line => 4 visual lines (lines 0, 1, 2, 3); selection spans 4 chars across lines 0..2!
        input.SetImeComposition("あいうえおかき", cursorChars: 1, selectionLengthChars: 4);

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.TextInput(ref ui, imeWrapId, ref bufWrap, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        UiSystem.SyncToWorld(ref ui, ref world, scene);

        // Expected sprites: bg (1) + focus bar (1) + 4 IME underline segments (lines 0,1,2,3) + 3 selection highlight segments (lines 0,1,2) + caret (1) = 10
        int visibleSprites = 0;
        int underlineSprites = 0;
        int selectionSprites = 0;
        for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
        {
            ref readonly SpriteData sp = ref world.RenderComponents.Sprites[i];
            if (sp.Visible != 0)
            {
                visibleSprites++;
                if (DetMath.Abs(sp.Size.Y - 2f) < 0.05f)
                {
                    underlineSprites++;
                }
                else if (DetMath.Abs(sp.Size.Y - 3.5f) < 0.05f)
                {
                    selectionSprites++;
                }
            }
        }

        Assert.True(underlineSprites >= 3, $"3+-line wrapped IME composition emits middle-line underlines (got {underlineSprites})");
        Assert.True(selectionSprites >= 2, $"Multi-line IME clause selection emits multi-line highlight spans (got {selectionSprites})");
        Assert.True(visibleSprites >= 7, $"Total sprites emitted for 3+-line IME box (got {visibleSprites})");

        // 2. WrapText == 0 && MaxLines == 2 aligns allowWrap cleanly between MeasureNodeTextIntrinsic and SyncToWorld
        UiStyle max2Style = UiStyle.DefaultLabel(font, fontScale: 1.0f);
        max2Style.Width = UiSize.Fixed(128f);
        max2Style.Height = UiSize.Fit();
        max2Style.WrapText = 0;
        max2Style.MaxLines = 2;
        max2Style.TextAutoSize = TextAutoSizeMode.ShrinkToFit;

        input = default;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.Label(ref ui, StringId.Hash("lbl_max2"), "あいうえおかきく", in max2Style, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        UiSystem.SyncToWorld(ref ui, ref world, scene);

        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("lbl_max2"), out Vec4 rMax2), "lbl_max2 resolved");
        Assert.True(rMax2.W > 44f * 1.5f, $"WrapText=0 + MaxLines=2 measures as 2 wrapped lines (height={rMax2.W:F1})");

        // 3. Multiline Return + same-frame TextInput("\n") deduplicates to ONE newline; Return + "\nA" produces "\nA"
        StringId dedupId = StringId.Hash("ml_dedup");
        FixedString256 dedupBuf = FixedString256.From("Line1");
        ui.FocusedId = dedupId;
        input.BeginFrame();
        input.SetKey(KeyCode.Return, true);
        input.AppendTextInput("\n");

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, dedupId, ref dedupBuf, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal("Line1\n", dedupBuf.ToString(), "Return + same-frame TextInput('\\n') inserts only one newline");

        input.BeginFrame();
        input.SetKey(KeyCode.Return, false);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, dedupId, ref dedupBuf, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        input.BeginFrame();
        input.SetKey(KeyCode.Return, true);
        input.AppendTextInput("\nA");
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, dedupId, ref dedupBuf, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal("Line1\n\nA", dedupBuf.ToString(), "Return + same-frame TextInput('\\nA') deduplicates leading newline and keeps 'A'");

        // 4. CRLF ("\r\n") End / Up / Down navigation never lands between '\r' and '\n'
        StringId crlfId = StringId.Hash("ml_crlf");
        FixedString256 crlfBuf = FixedString256.From("AB\r\nCD\r\nEF");
        ui.FocusedId = crlfId;

        // First frame places caret at end (10, after "EF"); press Up twice -> should land right after "AB" (index 2, BEFORE '\r')!
        input = default;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, crlfId, ref crlfBuf, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        for (int step = 0; step < 2; step++)
        {
            input.BeginFrame();
            input.SetKey(KeyCode.Up, true);
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.MultilineTextInput(ref ui, crlfId, ref crlfBuf, in mlBox, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);

            input.BeginFrame();
            input.SetKey(KeyCode.Up, false);
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.MultilineTextInput(ref ui, crlfId, ref crlfBuf, in mlBox, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
        }

        // Insert '!' at line 0 end -> must land BEFORE "\r\n", yielding "AB!\r\nCD\r\nEF"
        input.BeginFrame();
        input.AppendTextInput("!");
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, crlfId, ref crlfBuf, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal("AB!\r\nCD\r\nEF", crlfBuf.ToString(), "Up navigation over \\r\\n lands cleanly before \\r");

        // Press Down -> moves to line 1 end (before "\r\n"), then insert '?' -> "AB!\r\nCD?\r\nEF"
        input.BeginFrame();
        input.SetKey(KeyCode.Down, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, crlfId, ref crlfBuf, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        input.BeginFrame();
        input.SetKey(KeyCode.Down, false);
        input.AppendTextInput("?");
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.MultilineTextInput(ref ui, crlfId, ref crlfBuf, in mlBox, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal("AB!\r\nCD?\r\nEF", crlfBuf.ToString(), "Down navigation over \\r\\n lands cleanly before \\r");

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UiSystem IME multiline edge test has zero native leaks");
    }

    private static void TestPathologicalKinsokuRichEllipsisAndHugeWord()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        string kinsokuRuns = "。。。。。。「「「「「「（（（（勇者は伝説の剣を手に入れた";
        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = CreateDeterministicCjkMockFont(ref bundleArena, ref world.Assets, bundle, StringId.Hash("patho_f"), kinsokuRuns);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);
        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 256, 16);

        // 1. Consecutive Kinsoku runs at narrow widths (10f < 1 glyph, and 32f = 1 glyph) terminate cleanly with exact parity
        string[] runs = { "。。。。。。", "「「「「「「", "（（（（" };
        float[] narrowWidths = { 10f, 32f };
        for (int r = 0; r < runs.Length; r++)
        {
            byte[] runUtf8 = Encoding.UTF8.GetBytes(runs[r]);
            for (int w = 0; w < narrowWidths.Length; w++)
            {
                float mw = narrowWidths[w];
                TextMeasureResult m = TextLayoutSystem.MeasureTextUtf8(runUtf8, in *font, 1.0f, maxWidth: mw);
                TextData td = RenderComponentSystem.DefaultHudText(e, fh, runs[r]);
                td.FontScale = 1.0f;
                td.MaxWidth = mw;
                td.ShadowColor = ColorF.Transparent;

                glyphs.Clear();
                int emitted = TextLayoutSystem.LayoutTextIntoGlyphs(in td, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
                List<string> visual = ExtractVisualLinesFromGlyphs(in glyphs);
                Assert.Equal(runs[r].Length, emitted, $"Kinsoku run '{runs[r]}' at mw={mw} emits all chars without hang/drop");
                Assert.Equal(visual.Count, m.LineCount, $"Kinsoku run '{runs[r]}' at mw={mw} MeasureTextUtf8 LineCount matches layout");
            }
        }

        // 2. Rich-text <color=...> CJK truncation with MaxLines=1 + Ellipsis keeps rich color on "..."
        string richCjk = "<color=#FF0000>勇者は伝説の剣を手に入れた</color>";
        TextData tdRichEllip = RenderComponentSystem.DefaultHudText(e, fh, richCjk);
        tdRichEllip.FontScale = 1.0f;
        tdRichEllip.MaxWidth = 160f;
        tdRichEllip.MaxLines = 1;
        tdRichEllip.RichTextEnabled = 1;
        tdRichEllip.OverflowMode = TextOverflowMode.Ellipsis;
        tdRichEllip.ShadowColor = ColorF.Transparent;

        glyphs.Clear();
        int richEmitted = TextLayoutSystem.LayoutTextIntoGlyphs(in tdRichEllip, in *font, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        List<string> richLines = ExtractVisualLinesFromGlyphs(in glyphs);
        Assert.Equal(1, richLines.Count, "Rich CJK ellipsis stays on 1 line");
        Assert.True(richLines[0].EndsWith("...", StringComparison.Ordinal), $"Rich CJK truncated line ends with '...' (got '{richLines[0]}')");
        Assert.True(richEmitted >= 4, "Rich CJK ellipsis emits prefix + 3 dots");
        for (int i = 0; i < richEmitted; i++)
        {
            Assert.Near(1f, glyphs[i].FillColor.R, 0.02f, $"Rich CJK ellipsis glyph[{i}] inherits red fill color");
            Assert.Near(0f, glyphs[i].FillColor.B, 0.02f, $"Rich CJK ellipsis glyph[{i}] has B=0");
        }

        // 3. Single huge unbreakable ASCII word under ShrinkToFit and BestFit fits cleanly inside box
        byte[] hugeWord = Encoding.UTF8.GetBytes("SUPERCALIFRAGILISTICEXPIALIDOCIOUS");
        float hugeShrink = TextLayoutSystem.ComputeAutoFitScale(
            hugeWord,
            in *font,
            baseFontScale: 1.0f,
            TextAutoSizeMode.ShrinkToFit,
            maxWidth: 160f,
            maxHeight: 48f,
            minFontScale: 0.05f,
            maxLines: 1,
            allowWrap: false);
        TextMeasureResult hugeShrinkM = TextLayoutSystem.MeasureTextUtf8(hugeWord, in *font, hugeShrink);
        Assert.True(hugeShrink < 1.0f && hugeShrinkM.Size.X <= 160.05f && hugeShrinkM.Size.Y <= 48.05f, $"Huge word ShrinkToFit fits 160x48 (scale={hugeShrink:F4}, w={hugeShrinkM.Size.X:F2})");

        float hugeBest = TextLayoutSystem.ComputeAutoFitScale(
            hugeWord,
            in *font,
            baseFontScale: 0.1f,
            TextAutoSizeMode.BestFit,
            maxWidth: 160f,
            maxHeight: 48f,
            minFontScale: 0.05f,
            maxFontScale: 2.0f,
            maxLines: 1,
            allowWrap: false);
        TextMeasureResult hugeBestM = TextLayoutSystem.MeasureTextUtf8(hugeWord, in *font, hugeBest);
        Assert.True(hugeBest > 0.1f && hugeBestM.Size.X <= 160.05f && hugeBestM.Size.Y <= 48.05f, $"Huge word BestFit grows from 0.1f to fit 160x48 (scale={hugeBest:F4}, w={hugeBestM.Size.X:F2})");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Pathological Kinsoku, rich ellipsis & huge word test has zero native leaks");
    }
}
