using System;
using System.IO;
using System.Text;
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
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

namespace BringEngine.Tests;

public static unsafe class UnicodeRichTextTests
{
    public static void RunAll(bool headlessOnly)
    {
        Console.WriteLine("\n=== Unicode SDF Fonts, Long Text & Rich Text Tests ===");
        Assert.Run("UnicodeDynamicBakingAndCaching", &TestUnicodeDynamicBakingAndCaching);
        Assert.Run("MissingCodepointsDoNotSaturateHashMap", &TestMissingCodepointsDoNotSaturateHashMap);
        Assert.Run("OwnedTtfBytesSurviveCallerClearAndGc", &TestOwnedTtfBytesSurviveCallerClearAndGc);
        Assert.Run("LongTextPoolCoalescingAndCleanup", &TestLongTextPoolCoalescingAndCleanup);
        Assert.Run("LongTextOomPreservesExistingText", &TestLongTextOomPreservesExistingText);
        Assert.Run("RichTextMarkupAndMalformedFallback", &TestRichTextMarkupAndMalformedFallback);
        Assert.Run("MeasureTextWordWrapAndRichTags", &TestMeasureTextWordWrapAndRichTags);
        Assert.Run("MeasureVsLayoutWrapParityRichOverflowAndTightScratch", &TestMeasureVsLayoutWrapParityRichOverflowAndTightScratch);
        Assert.Run("ZeroGcUnicodeAndRichLayout", &TestZeroGcUnicodeAndRichLayout);

        if (!headlessOnly)
        {
            Assert.Run("GpuDynamicUnicodeAtlasSubUpload", &TestGpuDynamicUnicodeAtlasSubUpload);
        }
    }

    private static void TestUnicodeDynamicBakingAndCaching()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        Span<UnicodeRange> prebake = stackalloc UnicodeRange[] { UnicodeRange.Latin1Supplement };
        FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(
            null,
            ref bundleArena,
            ref world.Assets,
            bundle,
            StringId.Hash("unicode_font"),
            pixelSize: 40f,
            atlasSize: 1024,
            sdfPadding: 6,
            maxUnicodeGlyphs: 512,
            prebakeRanges: prebake);

        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);
        Assert.True(font != null, "FontHandle valid");
        Assert.Equal(1u, font->AtlasVersion, "Newly baked font initializes AtlasVersion to 1");

        // Dynamic bake Turkish / European / Greek / Cyrillic text (or graceful fallback if headless container lacks TTF)
        string sample = "Şampiyon ğüşiöç ÇÖĞÜŞİ — Ω≈π Привет";
        byte[] sampleUtf8 = Encoding.UTF8.GetBytes(sample);
        int resolvedCount = SdfFontLoader.EnsureUtf8Glyphs(ref *font, ref world.Assets, sampleUtf8);
        Assert.True(resolvedCount > 0 || font->FontInfoSlot < 0, "EnsureUtf8Glyphs resolves glyphs when TTF is present");

        if (font->FontInfoSlot >= 0)
        {
            Assert.True(font->UnicodeGlyphCount > 0, "Dynamic Unicode glyphs cached");
            Assert.True(font->AtlasDirty != 0, "Dynamic Unicode bake flags AtlasDirty");
            Assert.True(font->AtlasVersion > 1u, "Dynamic Unicode bake increments AtlasVersion");

            // Second lookup is cached and resolves identical metrics
            bool hit1 = SdfFontLoader.TryGetCachedGlyph(in *font, 'ş', out GlyphMetrics g1);
            bool hit2 = SdfFontLoader.TryGetOrBakeGlyph(ref *font, ref world.Assets, 'ş', out GlyphMetrics g2);
            if (hit1)
            {
                Assert.True(hit2, "Cached Unicode lookup succeeds");
                Assert.Near(g1.Advance, g2.Advance, 1e-4f, "Cached Unicode advance matches");
            }

            // Missing exotic private-use codepoint degrades cleanly to '?' fallback without crashing
            bool missing = SdfFontLoader.TryGetOrBakeGlyph(ref *font, ref world.Assets, 0xE123, out GlyphMetrics fallback);
            Assert.True(!missing, "Unsupported codepoint returns false");
            Assert.True(fallback.Advance > 0f, "Unsupported codepoint falls back to '?' advance");
        }

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        Assert.Equal(0, world.Assets.LiveFontCount, "Font unloaded cleanly");

        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Unicode dynamic font baking has zero native leaks");
    }

    private static void TestMissingCodepointsDoNotSaturateHashMap()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(
            null,
            ref bundleArena,
            ref world.Assets,
            bundle,
            StringId.Hash("small_unicode_cap_font"),
            pixelSize: 36f,
            atlasSize: 1024,
            sdfPadding: 6,
            maxUnicodeGlyphs: 8,
            prebakeRanges: default);

        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);
        Assert.True(font != null, "FontHandle valid");

        // Query 32 unsupported private-use codepoints first; must never saturate CodepointToGlyph or throw
        for (int cp = 0xE000; cp <= 0xE01F; cp++)
        {
            bool found = SdfFontLoader.TryGetOrBakeGlyph(ref *font, ref world.Assets, cp, out GlyphMetrics fallback);
            Assert.True(!found, $"Unsupported private-use codepoint U+{cp:X4} returns false");
            Assert.True(fallback.Advance > 0f, "Unsupported codepoint degrades to fallback glyph");
        }

        if (font->FontInfoSlot >= 0)
        {
            ReadOnlySpan<int> validCodepoints = stackalloc int[]
            {
                0x00C0, 0x00C1, 0x00C4, 0x00C9, 0x00D6, 0x00DC, 0x00E9, 0x00FC,
            };

            for (int i = 0; i < validCodepoints.Length; i++)
            {
                bool ok = SdfFontLoader.TryGetOrBakeGlyph(ref *font, ref world.Assets, validCodepoints[i], out GlyphMetrics g);
                Assert.True(ok, $"Valid Unicode codepoint U+{validCodepoints[i]:X4} bakes after 32 misses");
                Assert.True(g.Advance > 0f, "Baked Unicode glyph has positive advance");
            }

            Assert.Equal(8, font->UnicodeGlyphCount, "All 8 valid Unicode glyphs baked into cache");
            for (int i = 0; i < validCodepoints.Length; i++)
            {
                bool cached = SdfFontLoader.TryGetCachedGlyph(in *font, validCodepoints[i], out _);
                Assert.True(cached, $"Valid Unicode codepoint U+{validCodepoints[i]:X4} is cached");
            }

            // 9th valid glyph beyond UnicodeGlyphCapacity degrades gracefully without throwing or corrupting count
            bool ninth = SdfFontLoader.TryGetOrBakeGlyph(ref *font, ref world.Assets, 0x00DF, out _);
            Assert.True(!ninth, "Glyph beyond UnicodeGlyphCapacity degrades cleanly");
            Assert.Equal(8, font->UnicodeGlyphCount, "UnicodeGlyphCount remains bounded at capacity");
        }

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Missing codepoint hash map test has zero native leaks");
    }

    private static void TestOwnedTtfBytesSurviveCallerClearAndGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        var tightArena = LinearArena.Create(128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        string? ttfPath = SdfFontLoader.ResolveTtfPath(null);
        if (ttfPath != null && File.Exists(ttfPath))
        {
            byte[] callerBytes = File.ReadAllBytes(ttfPath);
            BundleId bundle = BundleId.Create(1, 1);
            FontHandle fh = SdfFontLoader.BakeSdfFromMemory(
                callerBytes,
                ref bundleArena,
                ref world.Assets,
                bundle,
                StringId.Hash("owned_ttf_font"),
                pixelSize: 40f,
                atlasSize: 1024,
                sdfPadding: 6,
                maxUnicodeGlyphs: 64,
                prebakeRanges: default);

            // Also verify tight BundleArena clamping with exact power-of-2 NativeHashMap sizing never throws OOM
            BundleId tightBundle = BundleId.Create(2, 1);
            FontHandle tightFh = SdfFontLoader.BakeSdfFromMemory(
                callerBytes,
                ref tightArena,
                ref world.Assets,
                tightBundle,
                StringId.Hash("tight_arena_font"),
                pixelSize: 20f,
                atlasSize: 256,
                sdfPadding: 4,
                maxUnicodeGlyphs: 10000,
                prebakeRanges: default);

            FontAssetData* tightFont = AssetSystem.TryGetFont(in world.Assets, tightFh);
            Assert.True(tightFont != null, "Tight-arena font bakes without throwing OutOfMemoryException");
            Assert.True(tightFont->UnicodeGlyphCapacity < 10000, "Tight-arena font clamps UnicodeGlyphCapacity to arena headroom");

            // Destroy caller's mutable buffer and force full GC before dynamic Unicode bake & kerning
            Array.Clear(callerBytes, 0, callerBytes.Length);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);
            Assert.True(font != null && font->FontInfoSlot >= 0, "Font retains owned runtime slot");

            uint versionBefore = font->AtlasVersion;
            bool baked = SdfFontLoader.TryGetOrBakeGlyph(ref *font, ref world.Assets, 0x00C9, out GlyphMetrics gm);
            Assert.True(baked, "Dynamic TryGetOrBakeGlyph succeeds after caller byte[] is cleared and GC'd");
            Assert.True(gm.Advance > 0f && gm.HasBitmap != 0, "Dynamically baked glyph after GC has valid metrics and bitmap");
            Assert.True(font->AtlasVersion > versionBefore, "Dynamic bake after GC advances AtlasVersion");

            float kern = SdfFontLoader.GetKerning(in *font, 0x00C9, 'V');
            Assert.True(float.IsFinite(kern), "Unicode GetKerning succeeds cleanly after caller byte[] is cleared and GC'd");

            AssetSystem.UnloadByBundle(ref world.Assets, tightBundle);
            AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        }

        tightArena.Dispose();
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Owned TTF bytes test has zero native leaks");
    }

    private static void TestLongTextPoolCoalescingAndCleanup()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        EntityId e1 = EntitySystem.Spawn(ref world.Entities);
        EntityId e2 = EntitySystem.Spawn(ref world.Entities);
        var td1 = RenderComponentSystem.DefaultHudText(e1, FontHandle.Invalid, "short");
        var td2 = RenderComponentSystem.DefaultHudText(e2, FontHandle.Invalid, "short2");
        TextHandle h1 = RenderComponentSystem.AddText(ref world.RenderComponents, in td1);
        TextHandle h2 = RenderComponentSystem.AddText(ref world.RenderComponents, in td2);

        // Build > 600 byte UTF-8 paragraph
        var sb = new StringBuilder();
        for (int i = 0; i < 20; i++)
        {
            sb.Append("Chapter ").Append(i).Append(": The quick brown fox jumps over the lazy dog. ");
        }
        string longParagraph = sb.ToString();
        Assert.True(Encoding.UTF8.GetByteCount(longParagraph) > 512, "Long paragraph exceeds FixedString256");

        Assert.True(RenderComponentSystem.SetText(ref world.RenderComponents, h1, longParagraph), "SetText allocates LongTextPool range");
        Assert.True(RenderComponentSystem.SetText(ref world.RenderComponents, h2, longParagraph), "Second long text allocates cleanly");
        Assert.True(world.RenderComponents.LongTextPool.UsedCount >= Encoding.UTF8.GetByteCount(longParagraph) * 2, "LongTextPool tracks used bytes");

        TextData* ptr1 = RenderComponentSystem.TryGetText(in world.RenderComponents, h1);
        Assert.True(ptr1 != null && ptr1->LongTextOffset >= 0, "LongTextOffset assigned");
        ReadOnlySpan<byte> roundTrip = RenderComponentSystem.GetTextUtf8Span(in world.RenderComponents, in *ptr1);
        Assert.Equal(longParagraph, Encoding.UTF8.GetString(roundTrip), "Long text UTF-8 round-trip exact");

        // Shrink h1 back to short text -> frees its pool range
        Assert.True(RenderComponentSystem.SetText(ref world.RenderComponents, h1, "Tiny"), "Shrink to inline FixedString256");
        ptr1 = RenderComponentSystem.TryGetText(in world.RenderComponents, h1);
        Assert.Equal(-1, ptr1->LongTextOffset, "Short text releases LongTextOffset");

        // Remove h2 -> coalesces entire pool back to 0 used and 1 free range
        Assert.True(RenderComponentSystem.RemoveText(ref world.RenderComponents, h2), "RemoveText frees long text");
        Assert.Equal(0, world.RenderComponents.LongTextPool.UsedCount, "LongTextPool fully reclaimed");
        Assert.Equal(1, world.RenderComponents.LongTextPool.FreeRangeCount, "LongTextPool coalesced into single free range");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "LongTextPool zero native leaks");
    }

    private static void TestLongTextOomPreservesExistingText()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 256 * 1024, 256 * 1024, 64 * 1024);
        var entities = EntityTable.Create(ref alloc.Persistent, 32);
        var rc = RenderComponentTables.Create(ref alloc.Persistent, maxMeshRenderers: 8, maxSprites: 8, maxTexts: 16, maxLongTextBytes: 1024);

        EntityId eA = EntitySystem.Spawn(ref entities);
        EntityId eB = EntitySystem.Spawn(ref entities);
        TextData tdA = RenderComponentSystem.DefaultHudText(eA, FontHandle.Invalid, "initA");
        TextData tdB = RenderComponentSystem.DefaultHudText(eB, FontHandle.Invalid, "initB");
        TextHandle hA = RenderComponentSystem.AddText(ref rc, in tdA);
        TextHandle hB = RenderComponentSystem.AddText(ref rc, in tdB);

        string textA = new string('A', 400);
        string textB = new string('B', 400);
        Assert.True(RenderComponentSystem.SetText(ref rc, hA, textA), "Allocate 400-byte long text A");
        Assert.True(RenderComponentSystem.SetText(ref rc, hB, textB), "Allocate 400-byte long text B");
        Assert.Equal(800, rc.LongTextPool.UsedCount, "Pool has 800/1024 bytes used (224 remaining)");

        // Request > remaining + A's capacity (700 > 224 + 400) -> must fail AND keep A completely intact
        string tooLargeForA = new string('X', 700);
        Assert.True(!RenderComponentSystem.SetText(ref rc, hA, tooLargeForA), "SetText returns false when pool cannot fit reallocation");
        TextData* ptrA = RenderComponentSystem.TryGetText(in rc, hA);
        Assert.True(ptrA != null && ptrA->LongTextOffset >= 0, "A retains valid LongTextOffset after OOM");
        Assert.Equal(textA, Encoding.UTF8.GetString(RenderComponentSystem.GetTextUtf8Span(in rc, in *ptrA)), "A's existing text bytes remain intact after SetText OOM");

        // Request > remaining + B's capacity on adjacent range B (700 > 400 + 224) -> must fail for both SetText and SetTextUtf8
        string tooLargeForB = new string('Y', 700);
        Assert.True(!RenderComponentSystem.SetText(ref rc, hB, tooLargeForB), "SetText returns false on adjacent-reclaim OOM");
        byte[] tooLargeUtf8 = Encoding.UTF8.GetBytes(new string('Z', 700));
        Assert.True(!RenderComponentSystem.SetTextUtf8(ref rc, hB, tooLargeUtf8), "SetTextUtf8 returns false on adjacent-reclaim OOM");
        TextData* ptrB = RenderComponentSystem.TryGetText(in rc, hB);
        Assert.True(ptrB != null && ptrB->LongTextOffset >= 0, "B retains valid LongTextOffset after OOM");
        Assert.Equal(textB, Encoding.UTF8.GetString(RenderComponentSystem.GetTextUtf8Span(in rc, in *ptrB)), "B's existing text bytes remain intact after SetTextUtf8 OOM");

        // Request that DOES fit after coalescing B (400) + adjacent free space (224) = 624 bytes -> succeeds
        string coalescedForB = new string('C', 600);
        Assert.True(RenderComponentSystem.SetText(ref rc, hB, coalescedForB), "SetText succeeds when coalescing with adjacent free space fits");
        ptrB = RenderComponentSystem.TryGetText(in rc, hB);
        ptrA = RenderComponentSystem.TryGetText(in rc, hA);
        Assert.Equal(coalescedForB, Encoding.UTF8.GetString(RenderComponentSystem.GetTextUtf8Span(in rc, in *ptrB)), "B updated cleanly after coalesced reclaim");
        Assert.Equal(textA, Encoding.UTF8.GetString(RenderComponentSystem.GetTextUtf8Span(in rc, in *ptrA)), "A untouched during B coalesced reclaim");

        Assert.True(RenderComponentSystem.RemoveText(ref rc, hA), "Remove A");
        Assert.True(RenderComponentSystem.RemoveText(ref rc, hB), "Remove B");
        Assert.Equal(0, rc.LongTextPool.UsedCount, "Pool fully reclaimed");
        Assert.Equal(1, rc.LongTextPool.FreeRangeCount, "Pool coalesced back to 1 free range");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "LongText OOM preservation test has zero native leaks");
    }

    private static void TestRichTextMarkupAndMalformedFallback()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundle, StringId.Hash("rich_font"), 48f, 1024, 6);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, new Vec3(100f, 200f, 0f));
        TransformSystem.PropagateHierarchy(ref world.Transforms);

        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        var td = RenderComponentSystem.DefaultHudText(e, fh, "A<color=#FF0000>B</color><scale=2.0>C</scale><glow=1.5>D</glow>");
        td.ShadowColor = ColorF.Transparent;
        td.RichTextEnabled = 1;
        TextHandle th = RenderComponentSystem.AddText(ref world.RenderComponents, in td);
        TextData* tdPtr = RenderComponentSystem.TryGetText(in world.RenderComponents, th);

        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 256, 16);
        ReadOnlySpan<byte> utf8 = RenderComponentSystem.GetTextUtf8Span(in world.RenderComponents, in *tdPtr);
        AssetRegistry* assetsPtr = &world.Assets;
        int emitted = TextLayoutSystem.LayoutTextIntoGlyphs(in *tdPtr, utf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        Assert.Equal(4, emitted, "Rich text emits exactly 4 visible glyphs (A, B, C, D)");

        Assert.Near(1f, glyphs[1].FillColor.R, 0.01f, "Red rich color applied to 'B'");
        Assert.Near(0f, glyphs[1].FillColor.G, 0.01f, "Red rich color G=0 on 'B'");
        Assert.True(glyphs[2].RightVec.X > glyphs[0].RightVec.X * 1.4f, "Scale=2.0 widens 'C' glyph");
        Assert.Near(1.5f, glyphs[3].StyleParams.W, 0.01f, "Glow=1.5 applied to 'D'");

        // Malformed / unclosed tags + escaped << must never throw or loop infinitely
        Assert.True(RenderComponentSystem.SetText(ref world.RenderComponents, th, "x << 5 <color=bad> <unclosed </color>"), "Set malformed rich text");
        tdPtr = RenderComponentSystem.TryGetText(in world.RenderComponents, th);
        glyphs.Clear();
        utf8 = RenderComponentSystem.GetTextUtf8Span(in world.RenderComponents, in *tdPtr);
        int emittedBad = TextLayoutSystem.LayoutTextIntoGlyphs(in *tdPtr, utf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        Assert.True(emittedBad > 5, "Malformed rich tags degrade safely to literal glyphs");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Rich text test zero native leaks");
    }

    private static void TestMeasureTextWordWrapAndRichTags()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundle, StringId.Hash("measure_font"), 48f, 1024, 6);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        TextMeasureResult plain = TextLayoutSystem.MeasureText("Hello World", in *font, 0.5f, ref alloc.Scratch, maxWidth: 0f, richTextEnabled: false);
        TextMeasureResult rich = TextLayoutSystem.MeasureText("<color=#00FF00>Hello</color> World", in *font, 0.5f, ref alloc.Scratch, maxWidth: 0f, richTextEnabled: true);
        Assert.Equal(1, plain.LineCount, "Unwrapped text is 1 line");
        Assert.Equal(plain.CharCount, rich.CharCount, "Rich tags do not inflate logical CharCount");
        Assert.Near(plain.Size.X, rich.Size.X, 0.01f, "Color tags do not alter measured width");

        TextMeasureResult wrapped = TextLayoutSystem.MeasureText("Hello World Wrap Test", in *font, 0.5f, ref alloc.Scratch, maxWidth: plain.Size.X * 0.65f, richTextEnabled: false);
        Assert.True(wrapped.LineCount >= 2, "MaxWidth forces multi-line wrap");
        Assert.True(wrapped.Size.Y > plain.Size.Y * 1.5f, "Multi-line height grows proportionally");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "MeasureText zero native leaks");
    }

    private static void TestMeasureVsLayoutWrapParityRichOverflowAndTightScratch()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 1 * 1024 * 1024, 1 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundle, StringId.Hash("parity_font"), 44f, 1024, 6);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);
        Assert.True(font != null, "Parity font valid");

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, Vec3.Zero);
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        // 1. MeasureText vs LayoutText wrapped width parity on kerning-heavy words
        string wrapSample = "AVATAR WAVE AWAY VAULT TAWNY WAVY";
        byte[] wrapUtf8 = Encoding.UTF8.GetBytes(wrapSample);
        float scale = 0.6f;
        float letterSpacing = 1.5f;
        TextMeasureResult singleLine = TextLayoutSystem.MeasureTextUtf8(wrapUtf8, in *font, scale, maxWidth: 0f, letterSpacing: letterSpacing);
        float wrapWidth = singleLine.Size.X * 0.42f;
        TextMeasureResult measured = TextLayoutSystem.MeasureTextUtf8(wrapUtf8, in *font, scale, maxWidth: wrapWidth, letterSpacing: letterSpacing);
        Assert.True(measured.LineCount >= 2, "Wrap sample splits into multiple lines");

        TextData tdLeft = RenderComponentSystem.DefaultHudText(e, fh, wrapSample);
        tdLeft.FontScale = scale;
        tdLeft.MaxWidth = wrapWidth;
        tdLeft.LetterSpacing = letterSpacing;
        tdLeft.AlignH = TextAlignmentH.Left;
        tdLeft.AlignV = TextAlignmentV.Top;
        tdLeft.ShadowColor = ColorF.Transparent;

        TextData tdRight = tdLeft;
        tdRight.AlignH = TextAlignmentH.Right;

        var leftGlyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 512, 16);
        var rightGlyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 512, 16);
        AssetRegistry* assetsPtr = &world.Assets;
        int leftCount = TextLayoutSystem.LayoutTextIntoGlyphs(in tdLeft, wrapUtf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref leftGlyphs);
        int rightCount = TextLayoutSystem.LayoutTextIntoGlyphs(in tdRight, wrapUtf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref rightGlyphs);
        Assert.Equal(leftCount, rightCount, "Left and Right aligned wrapped layouts emit identical glyph counts");
        Assert.True(leftCount > 0, "Wrapped layout emits glyphs");

        // AlignH.Left minus AlignH.Right for each glyph equals its line's exact laid width * FontScale
        float layoutMaxLineWidth = 0f;
        for (int i = 0; i < leftCount; i++)
        {
            float lineW = leftGlyphs[i].OriginAndPad.X - rightGlyphs[i].OriginAndPad.X;
            if (lineW > layoutMaxLineWidth)
            {
                layoutMaxLineWidth = lineW;
            }
        }

        Assert.Near(measured.Size.X, layoutMaxLineWidth, 0.02f, "MeasureText wrapped width matches LayoutText max line width");

        // 2. >16 nested rich-text tags must decrement overflow counters before popping the 16th active style
        var colorSb = new StringBuilder();
        for (int i = 0; i < 15; i++)
        {
            colorSb.Append("<color=#0000FF>");
        }

        colorSb.Append("<color=#00FF00>"); // 16th active color (green)
        colorSb.Append("<color=#FF0000>"); // 17th (overflow 1)
        colorSb.Append("<color=#FFFF00>"); // 18th (overflow 2)
        colorSb.Append("A</color>B</color>C</color>D");
        for (int i = 0; i < 15; i++)
        {
            colorSb.Append("</color>");
        }

        colorSb.Append('E');
        byte[] deepColorUtf8 = Encoding.UTF8.GetBytes(colorSb.ToString());

        TextData tdRich = RenderComponentSystem.DefaultHudText(e, fh, string.Empty);
        tdRich.ShadowColor = ColorF.Transparent;
        tdRich.Color = ColorF.White;
        tdRich.SecondaryColor = ColorF.White;
        tdRich.RichTextEnabled = 1;

        leftGlyphs.Clear();
        int richCount = TextLayoutSystem.LayoutTextIntoGlyphs(in tdRich, deepColorUtf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref leftGlyphs);
        Assert.Equal(5, richCount, "Deeply nested >16 color tags emit exactly 5 glyphs (A..E)");
        Assert.Near(1f, leftGlyphs[0].FillColor.G, 0.01f, "Glyph 'A' at depth 18 uses 16th active green color");
        Assert.Near(1f, leftGlyphs[1].FillColor.G, 0.01f, "Glyph 'B' after 1st </color> keeps 16th green color (overflow 2 -> 1)");
        Assert.Near(1f, leftGlyphs[2].FillColor.G, 0.01f, "Glyph 'C' after 2nd </color> keeps 16th green color (overflow 1 -> 0)");
        Assert.Near(1f, leftGlyphs[3].FillColor.B, 0.01f, "Glyph 'D' after 3rd </color> pops 16th and reveals 15th blue color");
        Assert.Near(0f, leftGlyphs[3].FillColor.G, 0.01f, "Glyph 'D' has G=0 (blue)");
        Assert.Near(1f, leftGlyphs[4].FillColor.R, 0.01f, "Glyph 'E' after closing all 18 tags reverts to white");

        var scaleSb = new StringBuilder();
        for (int i = 0; i < 15; i++)
        {
            scaleSb.Append("<scale=1.0>");
        }

        scaleSb.Append("<scale=2.0><scale=3.0>X</scale>Y</scale>Z");
        for (int i = 0; i < 15; i++)
        {
            scaleSb.Append("</scale>");
        }

        byte[] deepScaleUtf8 = Encoding.UTF8.GetBytes(scaleSb.ToString());
        leftGlyphs.Clear();
        int scaleCount = TextLayoutSystem.LayoutTextIntoGlyphs(in tdRich, deepScaleUtf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref leftGlyphs);
        Assert.Equal(3, scaleCount, "Deeply nested >16 scale tags emit exactly 3 glyphs (X, Y, Z)");
        Assert.Near(leftGlyphs[0].RightVec.X, leftGlyphs[1].RightVec.X, 0.01f, "Glyph 'Y' retains 16th active scale=2.0 after overflow close");
        Assert.True(leftGlyphs[1].RightVec.X > leftGlyphs[2].RightVec.X * 1.4f, "Glyph 'Z' reverts to scale=1.0 after closing 16th tag");

        // 3. Tight Scratch arena caps maxChars safely without throwing OutOfMemoryException
        var tinyScratch = LinearArena.Create(4096);
        byte[] longTextUtf8 = Encoding.UTF8.GetBytes(new string('M', 2000));
        TextData tdLong = tdLeft;
        tdLong.MaxWidth = 300f;
        leftGlyphs.Clear();
        int cappedCount = TextLayoutSystem.LayoutTextIntoGlyphs(in tdLong, longTextUtf8, font, assetsPtr, in world.Transforms, in *cam, ref tinyScratch, ref leftGlyphs);
        Assert.True(cappedCount > 0 && cappedCount < 2000, "Tight scratch arena caps layout cleanly without OOM");
        Assert.Equal((nuint)0u, tinyScratch.Offset, "Tight scratch arena rolls back cleanly");
        tinyScratch.Dispose();

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Measure vs Layout parity and rich overflow test has zero native leaks");
    }

    private static void TestZeroGcUnicodeAndRichLayout()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        BundleId bundle = BundleId.Create(1, 1);
        FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bundle, StringId.Hash("gc_font"), 40f, 1024, 6);
        FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, fh);

        EntityId e = EntitySystem.Spawn(ref world.Entities);
        TransformSystem.Add(ref world.Transforms, e, new Vec3(40f, 500f, 0f));
        TransformSystem.PropagateHierarchy(ref world.Transforms);
        CameraHandle camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280f, 720f);
        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);

        var td = RenderComponentSystem.DefaultHudText(e, fh, "<color=#FFD700>Merhaba dünya!</color> Şampiyon 123");
        td.RichTextEnabled = 1;
        TextHandle th = RenderComponentSystem.AddText(ref world.RenderComponents, in td);
        TextData* tdPtr = RenderComponentSystem.TryGetText(in world.RenderComponents, th);
        ReadOnlySpan<byte> utf8 = RenderComponentSystem.GetTextUtf8Span(in world.RenderComponents, in *tdPtr);
        SdfFontLoader.EnsureUtf8Glyphs(ref *font, ref world.Assets, utf8);

        var glyphs = NativeList<GlyphGpuInstance>.CreateInArena(ref alloc.Frame, 512, 16);
        AssetRegistry* assetsPtr = &world.Assets;
        // Warmup JIT
        TextLayoutSystem.LayoutTextIntoGlyphs(in *tdPtr, utf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
        TextLayoutSystem.MeasureTextUtf8(utf8, in *font, tdPtr->FontScale, richTextEnabled: true);

        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 50; iter++)
        {
            glyphs.Clear();
            TextLayoutSystem.LayoutTextIntoGlyphs(in *tdPtr, utf8, font, assetsPtr, in world.Transforms, in *cam, ref alloc.Scratch, ref glyphs);
            TextLayoutSystem.MeasureTextUtf8(utf8, in *font, tdPtr->FontScale, richTextEnabled: true);
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        Assert.Equal(0L, gcDelta, "Unicode + RichText layout & measurement allocates 0 GC bytes");

        AssetSystem.UnloadByBundle(ref world.Assets, bundle);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero-GC Unicode test zero native leaks");
    }

    private static void TestGpuDynamicUnicodeAtlasSubUpload()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 512 * 1024);
        var bundleArena = LinearArena.Create(4 * 1024 * 1024);
        EngineWorld* world = alloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        var window = PlatformSystem.InitWindow("Unicode GPU Test", 320, 180, hidden: true, mode: WindowMode.Windowed);
        GpuContext* gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
        GpuSystem.Init(gpu, window.Window, ref alloc.Persistent, ref world->Assets, debugMode: false);

        try
        {
            ShaderSystem.CompileBuiltinShaders(ref *gpu);
            GpuSystem.EnsureCaptureTarget(ref *gpu, 320, 180);

            BundleId bundle = BundleId.Create(1, 1);
            FontHandle fh = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world->Assets, bundle, StringId.Hash("gpu_u_font"), 36f, 1024, 6);
            BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);

            CameraSystem.CreateOrthographicUI(ref world->Cameras, 320f, 180f);
            EntityId e = EntitySystem.Spawn(ref world->Entities);
            TransformSystem.Add(ref world->Transforms, e, new Vec3(20f, 120f, 0f));

            var td = RenderComponentSystem.DefaultHudText(e, fh, "<color=#FFCC00>Güzel Dünya!</color>");
            td.FontScale = 0.8f;
            td.RichTextEnabled = 1;
            RenderComponentSystem.AddText(ref world->RenderComponents, in td);

            EngineWorldSystem.StepCoreSystems(ref *world, ref alloc, 1f / 60f, 320f, 180f);

            RenderShaderDefaults defaults = GpuSystem.GetBuiltinShaders(in *gpu);
            alloc.BeginFrame();
            BatchRenderer.ExtractRenderPacket(in defaults, in *world, SceneLighting.Default, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet);

            FontAssetData* font = AssetSystem.TryGetFont(in world->Assets, fh);
            if (font != null && font->FontInfoSlot >= 0)
            {
                Assert.True(packet.TextureUploads.Count >= 1, "Dynamic Unicode bake emits RenderPacket.TextureUploads sub-upload");
            }

            BatchRenderer.SubmitRenderPacket(ref *gpu, in packet, captureToOffscreen: true, measureGpuWithFence: true);
            Assert.True(gpu->LastFrameStats.GlyphInstances > 0, "GPU rendered dynamic Unicode rich-text glyphs");

            AssetSystem.UnloadByBundle(ref world->Assets, bundle);
        }
        finally
        {
            GpuSystem.Dispose(ref *gpu, ref world->Assets);
            PlatformSystem.Shutdown(ref window);
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "GPU Unicode atlas sub-upload zero native leaks");
    }
}
