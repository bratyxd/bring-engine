using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using StbTrueTypeSharp;

namespace BringEngine.Assets.Fonts;

/// <summary>
/// Inclusive Unicode codepoint range [StartCodepoint .. EndCodepoint] for optional upfront SDF prebaking.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct UnicodeRange
{
    public readonly int StartCodepoint;
    public readonly int EndCodepoint;

    public UnicodeRange(int startCodepoint, int endCodepoint)
    {
        StartCodepoint = startCodepoint;
        EndCodepoint = endCodepoint;
    }

    public static UnicodeRange Latin1Supplement => new UnicodeRange(0x00A0, 0x00FF);
    public static UnicodeRange LatinExtendedA => new UnicodeRange(0x0100, 0x017F);
    public static UnicodeRange Greek => new UnicodeRange(0x0370, 0x03FF);
    public static UnicodeRange Cyrillic => new UnicodeRange(0x0400, 0x04FF);
    public static UnicodeRange GeneralPunctuation => new UnicodeRange(0x2000, 0x206F);
    public static UnicodeRange CjkSymbolsAndPunctuation => new UnicodeRange(0x3000, 0x303F);
    public static UnicodeRange Hiragana => new UnicodeRange(0x3040, 0x309F);
    public static UnicodeRange Katakana => new UnicodeRange(0x30A0, 0x30FF);
    public static UnicodeRange HalfwidthAndFullwidthForms => new UnicodeRange(0xFF00, 0xFFEF);
    public static UnicodeRange CjkUnifiedIdeographs => new UnicodeRange(0x4E00, 0x9FFF);
}

/// <summary>
/// TrueType (.ttf/.ttc) Signed Distance Field (SDF) font atlas baker with on-demand dynamic Unicode glyph baking.
/// Bakes crisp zoom-independent R8 SDF glyph atlases + kerning directly into a BundleArena with 0-GC hot lookups.
/// </summary>
public static unsafe class SdfFontLoader
{
    public const int FirstAscii = 32;
    public const int AsciiCount = 96; // [32..127]
    public const int DefaultMaxUnicodeGlyphs = 512;
    public const int RecommendedCjkAtlasSize = 2048;
    public const int RecommendedCjkMaxUnicodeGlyphs = 4096;

    private const int MaxRuntimeFontSlots = 256;

    private struct ManagedFontRuntimeSlot
    {
        public byte[]? TtfBytes;
        public StbTrueType.stbtt_fontinfo? FontInfo;
        public int FontOffset;
        public uint Generation;
        public bool InUse;
    }

    private static readonly ManagedFontRuntimeSlot[] s_fontSlots = new ManagedFontRuntimeSlot[MaxRuntimeFontSlots];
    private static readonly object s_fontSlotLock = new();

    private static int AllocFontRuntimeSlot(byte[] ownedTtfBytes, StbTrueType.stbtt_fontinfo fontInfo, int fontOffset, out uint generation)
    {
        lock (s_fontSlotLock)
        {
            for (int i = 0; i < MaxRuntimeFontSlots; i++)
            {
                if (!s_fontSlots[i].InUse)
                {
                    uint gen = s_fontSlots[i].Generation == 0u ? 1u : s_fontSlots[i].Generation;
                    s_fontSlots[i].InUse = true;
                    s_fontSlots[i].TtfBytes = ownedTtfBytes;
                    s_fontSlots[i].FontInfo = fontInfo;
                    s_fontSlots[i].FontOffset = fontOffset;
                    s_fontSlots[i].Generation = gen;
                    generation = gen;
                    return i;
                }
            }
        }

        generation = 0u;
        return -1;
    }

    private static bool BindFontInfoPointers(StbTrueType.stbtt_fontinfo fontInfo, byte* ttfPtr, int fontOffset)
    {
        fontInfo.data = ttfPtr;
        if (fontInfo.cff.size > 0)
        {
            return StbTrueType.stbtt_InitFont(fontInfo, ttfPtr, fontOffset) != 0;
        }

        return true;
    }

    private static void ClearFontInfoPointers(StbTrueType.stbtt_fontinfo fontInfo)
    {
        fontInfo.data = null;
        if (fontInfo.cff.size > 0)
        {
            fontInfo.cff.data = null;
            fontInfo.charstrings.data = null;
            fontInfo.gsubrs.data = null;
            fontInfo.subrs.data = null;
            fontInfo.fontdicts.data = null;
            fontInfo.fdselect.data = null;
        }
    }

    private static nuint CalcUnicodeCacheBytes(int unicodeCap)
    {
        if (unicodeCap <= 0)
        {
            return 0u;
        }

        long target = (long)unicodeCap * 2L;
        if (target > 0x4000_0000L)
        {
            return nuint.MaxValue;
        }

        long mapCap = 16L;
        while (mapCap < target)
        {
            mapCap <<= 1;
        }

        ulong glyphsBytes = (ulong)unicodeCap * (ulong)sizeof(GlyphMetrics);
        ulong mapBytes = (ulong)mapCap * 13UL + 256UL;
        ulong total = glyphsBytes + mapBytes;
        return total > (ulong)nuint.MaxValue ? nuint.MaxValue : (nuint)total;
    }

    internal static void ReleaseFontRuntime(ref FontAssetData font)
    {
        int slot = font.FontInfoSlot;
        uint gen = font.FontInfoGen;
        font.FontInfoSlot = -1;
        font.FontInfoGen = 0u;

        if ((uint)slot >= (uint)MaxRuntimeFontSlots || gen == 0u)
        {
            return;
        }

        lock (s_fontSlotLock)
        {
            if (s_fontSlots[slot].InUse && s_fontSlots[slot].Generation == gen)
            {
                s_fontSlots[slot].InUse = false;
                s_fontSlots[slot].TtfBytes = null;
                s_fontSlots[slot].FontInfo = null;
                s_fontSlots[slot].FontOffset = 0;
                uint nextGen = s_fontSlots[slot].Generation + 1u;
                s_fontSlots[slot].Generation = nextGen == 0u ? 1u : nextGen;
            }
        }
    }

    public static FontHandle BakeSdfFromSystemOrFile(
        string? preferredTtfPath,
        ref LinearArena bundleArena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name,
        float pixelSize = 48f,
        int atlasSize = 512,
        int sdfPadding = 8,
        LogState* log = null)
    {
        return BakeSdfFromSystemOrFile(
            preferredTtfPath,
            ref bundleArena,
            ref assets,
            bundle,
            name,
            pixelSize,
            atlasSize,
            sdfPadding,
            maxUnicodeGlyphs: DefaultMaxUnicodeGlyphs,
            prebakeRanges: default,
            log: log);
    }

    public static FontHandle BakeSdfFromSystemOrFile(
        string? preferredTtfPath,
        ref LinearArena bundleArena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name,
        float pixelSize,
        int atlasSize,
        int sdfPadding,
        int maxUnicodeGlyphs,
        ReadOnlySpan<UnicodeRange> prebakeRanges,
        LogState* log = null)
    {
        ValidateBakeArgs(pixelSize, atlasSize, sdfPadding);

        if (!string.IsNullOrEmpty(preferredTtfPath) && !File.Exists(preferredTtfPath) && log != null)
        {
            LogSystem.Warn(log, $"Preferred TTF font '{preferredTtfPath}' not found; falling back to system/procedural font.");
        }

        bool usedPreferred = !string.IsNullOrEmpty(preferredTtfPath) && File.Exists(preferredTtfPath);
        string? resolved = usedPreferred ? preferredTtfPath : ResolveTtfPath(null);
        if (resolved != null && File.Exists(resolved))
        {
            if (usedPreferred)
            {
                byte[] ttfBytes = File.ReadAllBytes(resolved);
                return BakeSdfFromMemory(ttfBytes, ref bundleArena, ref assets, bundle, name, pixelSize, atlasSize, sdfPadding, maxUnicodeGlyphs, prebakeRanges, log);
            }

            try
            {
                byte[] ttfBytes = File.ReadAllBytes(resolved);
                return BakeSdfFromMemory(ttfBytes, ref bundleArena, ref assets, bundle, name, pixelSize, atlasSize, sdfPadding, maxUnicodeGlyphs, prebakeRanges, log);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                if (log != null)
                {
                    LogSystem.Warn(log, $"System fallback TTF font '{resolved}' failed to load ({ex.Message}); falling back to procedural SDF font.");
                }
            }
        }

        return BakeProceduralFallbackSdf(ref bundleArena, ref assets, bundle, name, pixelSize, atlasSize, sdfPadding);
    }

    private static void ValidateBakeArgs(float pixelSize, int atlasSize, int sdfPadding)
    {
        if (!float.IsFinite(pixelSize) || pixelSize <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelSize), pixelSize, "Font pixelSize must be finite and > 0.");
        }

        if (atlasSize < 16 || atlasSize > 16384)
        {
            throw new ArgumentOutOfRangeException(nameof(atlasSize), atlasSize, "Font atlasSize must be in [16, 16384].");
        }

        if (sdfPadding <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sdfPadding), sdfPadding, "Font sdfPadding must be > 0.");
        }
    }

    public static string? ResolveTtfPath(string? preferredPath)
    {
        if (!string.IsNullOrEmpty(preferredPath) && File.Exists(preferredPath))
        {
            return preferredPath;
        }

        // Cross-platform system font candidates
        ReadOnlySpan<string> candidates = new[]
        {
            @"C:\Windows\Fonts\segoeuib.ttf",
            @"C:\Windows\Fonts\segoeui.ttf",
            @"C:\Windows\Fonts\arialbd.ttf",
            @"C:\Windows\Fonts\arial.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
            "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
            "/System/Library/Fonts/Helvetica.ttc",
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        return null;
    }

    private static readonly string[] s_cjkSystemFontCandidates =
    {
        // Windows (Japanese & Simplified Chinese system fonts)
        @"C:\Windows\Fonts\YuGothM.ttc",
        @"C:\Windows\Fonts\YuGothR.ttc",
        @"C:\Windows\Fonts\meiryo.ttc",
        @"C:\Windows\Fonts\msgothic.ttc",
        @"C:\Windows\Fonts\msyh.ttc",
        @"C:\Windows\Fonts\simhei.ttf",
        @"C:\Windows\Fonts\simsun.ttc",
        @"C:\Windows\Fonts\malgun.ttf",
        // Linux / SteamOS (Noto CJK, IPA Gothic, WenQuanYi, Droid fallback)
        "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/truetype/noto/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/opentype/ipafont-gothic/ipag.ttf",
        "/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc",
        "/usr/share/fonts/truetype/wqy/wqy-microhei.ttc",
        "/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf",
        // macOS (Hiragino / PingFang / STHeiti)
        "/System/Library/Fonts/Hiragino Sans GB.ttc",
        "/System/Library/Fonts/PingFang.ttc",
        "/System/Library/Fonts/STHeiti Light.ttc",
        "/Library/Fonts/Arial Unicode.ttf",
    };

    /// <summary>
    /// Resolves a cross-platform CJK-capable TrueType/OpenType (.ttf/.ttc) system font when
    /// <paramref name="preferredPath"/> is null or not found (Japanese &amp; Simplified Chinese coverage).
    /// Returns null if no system CJK font is installed.
    /// </summary>
    public static string? ResolveCjkTtfPath(string? preferredPath = null)
    {
        if (!string.IsNullOrEmpty(preferredPath) && File.Exists(preferredPath))
        {
            return preferredPath;
        }

        for (int i = 0; i < s_cjkSystemFontCandidates.Length; i++)
        {
            if (File.Exists(s_cjkSystemFontCandidates[i]))
            {
                return s_cjkSystemFontCandidates[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Ergonomic CJK SDF font baker targeting Japanese &amp; Simplified Chinese games.
    /// Defaults to a 2048x2048 dynamic SDF atlas (recommended for CJK), pre-bakes compact CJK punctuation +
    /// Hiragana + Katakana ranges (~256 glyphs), and bakes Kanji / Hanzi dynamically on demand (or via
    /// <see cref="EnsureUtf8Glyphs"/> / <see cref="EnsureTextGlyphs"/>). Iterates all cross-platform system CJK
    /// candidates before falling back gracefully to standard system/procedural fonts.
    /// </summary>
    public static FontHandle BakeCjkSdfFromSystemOrFile(
        string? preferredTtfPath,
        ref LinearArena bundleArena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name,
        float pixelSize = 36f,
        int atlasSize = RecommendedCjkAtlasSize,
        int sdfPadding = 4,
        int maxUnicodeGlyphs = RecommendedCjkMaxUnicodeGlyphs,
        bool prebakeKanaAndPunctuation = true,
        LogState* log = null)
    {
        ValidateBakeArgs(pixelSize, atlasSize, sdfPadding);
        if (maxUnicodeGlyphs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUnicodeGlyphs), maxUnicodeGlyphs, "maxUnicodeGlyphs must be >= 0.");
        }

        Span<UnicodeRange> cjkCompact = stackalloc UnicodeRange[]
        {
            UnicodeRange.CjkSymbolsAndPunctuation,
            UnicodeRange.Hiragana,
            UnicodeRange.Katakana,
        };
        ReadOnlySpan<UnicodeRange> ranges = prebakeKanaAndPunctuation
            ? (ReadOnlySpan<UnicodeRange>)cjkCompact
            : ReadOnlySpan<UnicodeRange>.Empty;

        bool usedPreferred = !string.IsNullOrEmpty(preferredTtfPath) && File.Exists(preferredTtfPath);
        if (usedPreferred)
        {
            byte[] ttfBytes = File.ReadAllBytes(preferredTtfPath!);
            FontHandle fh = BakeSdfFromMemory(ttfBytes, ref bundleArena, ref assets, bundle, name, pixelSize, atlasSize, sdfPadding, maxUnicodeGlyphs, ranges, log);
            if (log != null)
            {
                LogSystem.Info(log, $"Baked CJK SDF font from preferred file '{preferredTtfPath}' ({atlasSize}x{atlasSize}, pixelSize={pixelSize:F1}, prebakeKana={prebakeKanaAndPunctuation}).");
            }

            return fh;
        }

        if (!string.IsNullOrEmpty(preferredTtfPath) && log != null)
        {
            LogSystem.Warn(log, $"Preferred CJK TTF font '{preferredTtfPath}' not found; searching cross-platform system CJK fonts.");
        }

        for (int i = 0; i < s_cjkSystemFontCandidates.Length; i++)
        {
            string candidate = s_cjkSystemFontCandidates[i];
            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                byte[] ttfBytes = File.ReadAllBytes(candidate);
                FontHandle fh = BakeSdfFromMemory(ttfBytes, ref bundleArena, ref assets, bundle, name, pixelSize, atlasSize, sdfPadding, maxUnicodeGlyphs, ranges, log);
                if (log != null)
                {
                    LogSystem.Info(log, $"Baked CJK SDF font from system font '{candidate}' ({atlasSize}x{atlasSize}, pixelSize={pixelSize:F1}, prebakeKana={prebakeKanaAndPunctuation}).");
                }

                return fh;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                if (log != null)
                {
                    LogSystem.Warn(log, $"System CJK font '{candidate}' failed to load ({ex.Message}); trying next CJK candidate.");
                }
            }
        }

        if (log != null)
        {
            LogSystem.Warn(log, "No usable system CJK TrueType font found; falling back to standard system/procedural SDF font (CJK glyphs may render as fallback '?').");
        }

        return BakeSdfFromSystemOrFile(null, ref bundleArena, ref assets, bundle, name, pixelSize, atlasSize, sdfPadding, maxUnicodeGlyphs, ranges, log);
    }

    public static FontHandle BakeSdfFromMemory(
        byte[] ttfData,
        ref LinearArena bundleArena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name,
        float pixelSize = 48f,
        int atlasSize = 512,
        int sdfPadding = 8,
        LogState* log = null)
    {
        return BakeSdfFromMemory(
            ttfData,
            ref bundleArena,
            ref assets,
            bundle,
            name,
            pixelSize,
            atlasSize,
            sdfPadding,
            maxUnicodeGlyphs: DefaultMaxUnicodeGlyphs,
            prebakeRanges: default,
            log: log);
    }

    public static FontHandle BakeSdfFromMemory(
        byte[] ttfData,
        ref LinearArena bundleArena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name,
        float pixelSize,
        int atlasSize,
        int sdfPadding,
        int maxUnicodeGlyphs,
        ReadOnlySpan<UnicodeRange> prebakeRanges,
        LogState* log = null)
    {
        if (ttfData == null || ttfData.Length == 0)
        {
            throw new ArgumentException("TTF font buffer cannot be empty.", nameof(ttfData));
        }

        ValidateBakeArgs(pixelSize, atlasSize, sdfPadding);

        if (maxUnicodeGlyphs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUnicodeGlyphs), maxUnicodeGlyphs, "maxUnicodeGlyphs must be >= 0.");
        }

        ValidateTrueTypeBuffer(ttfData);

        // Symmetric SDF edge (128 = 0.502) gives full [128..255] interior range so small UI glyphs stay 100% opaque
        const byte OnEdgeValue = 128;
        float pixelDistScale = OnEdgeValue / (float)sdfPadding;

        // Own an immutable copy of caller's font bytes when dynamic Unicode caching may retain them
        // so FontInfo is initialized directly from the owned slot buffer (never the caller's mutable array).
        byte[] fontBytes = ttfData;
        if (maxUnicodeGlyphs > 0)
        {
            fontBytes = new byte[ttfData.Length];
            Buffer.BlockCopy(ttfData, 0, fontBytes, 0, ttfData.Length);
        }

        var fontInfo = new StbTrueType.stbtt_fontinfo();
        int runtimeSlot = -1;
        uint runtimeGen = 0u;

        fixed (byte* ttfPtr = fontBytes)
        {
            int fontOffset = StbTrueType.stbtt_GetFontOffsetForIndex(ttfPtr, 0);
            if (fontOffset < 0 || StbTrueType.stbtt_InitFont(fontInfo, ttfPtr, fontOffset) == 0)
            {
                ClearFontInfoPointers(fontInfo);
                throw new InvalidOperationException("Failed to initialize TrueType font.");
            }

            ArenaMarker bundleMark = bundleArena.SaveMarker();
            TextureHandle atlasTex = TextureHandle.Invalid;
            try
            {
                byte* atlasPixels = bundleArena.Alloc<byte>(checked(atlasSize * atlasSize), 64);
                GlyphMetrics* glyphs = bundleArena.Alloc<GlyphMetrics>(AsciiCount, 64);
                float* kernTable = bundleArena.Alloc<float>(AsciiCount * AsciiCount, 64);

                // Size dynamic Unicode glyph cache cleanly using exact power-of-2 NativeHashMap<int> bytes
                int effectiveUnicodeCap = maxUnicodeGlyphs;
                if (effectiveUnicodeCap > 0)
                {
                    const int MaxMapSafeGlyphs = 0x2000_0000;
                    if (effectiveUnicodeCap > MaxMapSafeGlyphs)
                    {
                        effectiveUnicodeCap = MaxMapSafeGlyphs;
                    }

                    nuint avail = bundleArena.Remaining;
                    if (CalcUnicodeCacheBytes(effectiveUnicodeCap) > avail)
                    {
                        int lo = 0;
                        int hi = effectiveUnicodeCap;
                        while (lo < hi)
                        {
                            int mid = lo + ((hi - lo + 1) >> 1);
                            if (CalcUnicodeCacheBytes(mid) <= avail)
                            {
                                lo = mid;
                            }
                            else
                            {
                                hi = mid - 1;
                            }
                        }

                        effectiveUnicodeCap = lo;
                    }
                }

                GlyphMetrics* unicodeGlyphs = null;
                NativeHashMap<int> codepointMap = default;
                if (effectiveUnicodeCap > 0)
                {
                    unicodeGlyphs = bundleArena.Alloc<GlyphMetrics>(effectiveUnicodeCap, 64);
                    codepointMap = NativeHashMap<int>.Create(ref bundleArena, effectiveUnicodeCap);
                }

                float scale = StbTrueType.stbtt_ScaleForPixelHeight(fontInfo, pixelSize);
                int ascentI = 0;
                int descentI = 0;
                int lineGapI = 0;
                StbTrueType.stbtt_GetFontVMetrics(fontInfo, &ascentI, &descentI, &lineGapI);

                int penX = 2;
                int penY = 2;
                int shelfHeight = 0;
                int overflowedGlyphs = 0;
                float invAtlas = 1f / atlasSize;

                for (int idx = 0; idx < AsciiCount; idx++)
                {
                    int cp = FirstAscii + idx;
                    if (!RasterizeCodepointIntoAtlas(
                        fontInfo,
                        cp,
                        scale,
                        sdfPadding,
                        OnEdgeValue,
                        pixelDistScale,
                        atlasPixels,
                        atlasSize,
                        invAtlas,
                        ref penX,
                        ref penY,
                        ref shelfHeight,
                        out glyphs[idx],
                        out _,
                        out _))
                    {
                        overflowedGlyphs++;
                    }
                }

                // Precompute O(1) ASCII kerning table
                for (int a = 0; a < AsciiCount; a++)
                {
                    for (int b = 0; b < AsciiCount; b++)
                    {
                        int k = StbTrueType.stbtt_GetCodepointKernAdvance(fontInfo, FirstAscii + a, FirstAscii + b);
                        kernTable[a * AsciiCount + b] = k * scale;
                    }
                }

                int unicodeCount = 0;
                if (effectiveUnicodeCap > 0 && !prebakeRanges.IsEmpty)
                {
                    for (int r = 0; r < prebakeRanges.Length; r++)
                    {
                        int startCp = prebakeRanges[r].StartCodepoint;
                        int endCp = prebakeRanges[r].EndCodepoint;
                        if (endCp < startCp)
                        {
                            continue;
                        }

                        for (int cp = startCp; cp <= endCp; cp++)
                        {
                            if (cp < 0 || (cp >= FirstAscii && cp < FirstAscii + AsciiCount))
                            {
                                continue;
                            }

                            if (unicodeCount >= effectiveUnicodeCap)
                            {
                                break;
                            }

                            ulong key = (ulong)(uint)cp;
                            if (codepointMap.TryGet(key, out _))
                            {
                                continue;
                            }

                            if (StbTrueType.stbtt_FindGlyphIndex(fontInfo, cp) == 0)
                            {
                                continue;
                            }

                            if (RasterizeCodepointIntoAtlas(
                                fontInfo,
                                cp,
                                scale,
                                sdfPadding,
                                OnEdgeValue,
                                pixelDistScale,
                                atlasPixels,
                                atlasSize,
                                invAtlas,
                                ref penX,
                                ref penY,
                                ref shelfHeight,
                                out unicodeGlyphs[unicodeCount],
                                out _,
                                out _))
                            {
                                codepointMap.Set(key, unicodeCount);
                                unicodeCount++;
                            }
                            else
                            {
                                overflowedGlyphs++;
                            }
                        }
                    }
                }

                if (overflowedGlyphs > 0 && log != null)
                {
                    LogSystem.Warn(log, $"SDF font atlas ({atlasSize}x{atlasSize}) omitted {overflowedGlyphs} glyph(s) due to atlas overflow.");
                }

                // Clear all pinned pointers (including CFF stbtt__buf.data) before storing in runtime slot
                ClearFontInfoPointers(fontInfo);
                if (effectiveUnicodeCap > 0)
                {
                    runtimeSlot = AllocFontRuntimeSlot(fontBytes, fontInfo, fontOffset, out runtimeGen);
                }

                atlasTex = AssetSystem.RegisterTexture(ref assets, new TextureAssetData
                {
                    OwnerBundle = bundle,
                    Name = StringId.Hash($"{name.Value}_sdf_atlas"),
                    Pixels = atlasPixels,
                    Width = atlasSize,
                    Height = atlasSize,
                    Channels = 1, // R8_UNORM SDF
                    Srgb = 0,
                    ClampEdge = 1,
                });

                float ascent = ascentI * scale;
                float descent = descentI * scale;
                float lineGap = lineGapI * scale;

                return AssetSystem.RegisterFont(ref assets, new FontAssetData
                {
                    OwnerBundle = bundle,
                    Name = name,
                    AtlasTexture = atlasTex,
                    PixelSize = pixelSize,
                    Ascent = ascent,
                    Descent = descent,
                    LineGap = lineGap,
                    LineHeight = ascent - descent + lineGap,
                    SdfPadding = sdfPadding,
                    SdfOnEdgeValue = OnEdgeValue,
                    SdfPixelDistScale = pixelDistScale,
                    AsciiGlyphs = glyphs,
                    AsciiKerning = kernTable,
                    AtlasWidth = atlasSize,
                    AtlasHeight = atlasSize,
                    FontScale = scale,
                    FontInfoSlot = runtimeSlot,
                    FontInfoGen = runtimeGen,
                    UnicodeGlyphs = unicodeGlyphs,
                    UnicodeGlyphCount = unicodeCount,
                    UnicodeGlyphCapacity = effectiveUnicodeCap,
                    CodepointToGlyph = codepointMap,
                    AtlasPenX = penX,
                    AtlasPenY = penY,
                    AtlasShelfHeight = shelfHeight,
                    DirtyMinY = 0,
                    DirtyMaxY = 0,
                    AtlasVersion = 1u,
                    AtlasDirty = 0,
                    AtlasOverflowWarned = (byte)(overflowedGlyphs > 0 ? 1 : 0),
                });
            }
            catch
            {
                ClearFontInfoPointers(fontInfo);
                if (runtimeSlot >= 0)
                {
                    FontAssetData tmp = new FontAssetData
                    {
                        FontInfoSlot = runtimeSlot,
                        FontInfoGen = runtimeGen,
                    };
                    ReleaseFontRuntime(ref tmp);
                }

                if (atlasTex.IsValid)
                {
                    AssetSystem.UnregisterTexture(ref assets, atlasTex);
                }

                bundleArena.Rollback(bundleMark);
                throw;
            }
        }
    }

    /// <summary>
    /// Looks up a Unicode codepoint in the font's ASCII/Unicode glyph tables, dynamically baking its SDF into the
    /// remaining atlas space on first sight (0 GC on cached hits; marks atlas dirty for GPU sub-upload on misses).
    /// Returns true if a valid glyph (or cached missing-glyph fallback) was resolved.
    /// </summary>
    public static bool TryGetOrBakeGlyph(
        ref FontAssetData font,
        ref AssetRegistry assets,
        int codepoint,
        out GlyphMetrics glyph,
        LogState* log = null)
    {
        int asciiIdx = codepoint - FirstAscii;
        if ((uint)asciiIdx < (uint)AsciiCount && font.AsciiGlyphs != null)
        {
            glyph = font.AsciiGlyphs[asciiIdx];
            return true;
        }

        if (codepoint < 0)
        {
            glyph = GetFallbackGlyph(in font);
            return false;
        }

        ulong key = (ulong)(uint)codepoint;
        if (font.UnicodeGlyphs != null && font.CodepointToGlyph.Capacity > 0)
        {
            if (font.CodepointToGlyph.TryGet(key, out int existingIdx))
            {
                if ((uint)existingIdx < (uint)font.UnicodeGlyphCount)
                {
                    glyph = font.UnicodeGlyphs[existingIdx];
                    return true;
                }

                // Cached negative entry (-1) -> return '?' fallback immediately in O(1)
                glyph = GetFallbackGlyph(in font);
                return false;
            }
        }

        // Dynamic bake from retained TTF runtime slot
        if (font.UnicodeGlyphs == null ||
            font.CodepointToGlyph.Capacity <= 0 ||
            font.UnicodeGlyphCount >= font.UnicodeGlyphCapacity ||
            font.CodepointToGlyph.Count + 1 >= font.CodepointToGlyph.Capacity ||
            (uint)font.FontInfoSlot >= (uint)MaxRuntimeFontSlots ||
            font.FontInfoGen == 0u ||
            font.AtlasWidth <= 0 ||
            font.AtlasHeight <= 0)
        {
            glyph = GetFallbackGlyph(in font);
            return false;
        }

        TextureAssetData* atlasTex = AssetSystem.TryGetTexture(in assets, font.AtlasTexture);
        if (atlasTex == null || atlasTex->Pixels == null)
        {
            glyph = GetFallbackGlyph(in font);
            return false;
        }

        bool bakedOk = false;
        bool missingInFont = false;
        GlyphMetrics bakedMetrics = default;
        int dirtyTop = 0;
        int dirtyBottom = 0;

        lock (s_fontSlotLock)
        {
            ref ManagedFontRuntimeSlot slot = ref s_fontSlots[font.FontInfoSlot];
            if (slot.InUse && slot.Generation == font.FontInfoGen && slot.TtfBytes != null && slot.FontInfo != null)
            {
                fixed (byte* ttfPtr = slot.TtfBytes)
                {
                    try
                    {
                        if (BindFontInfoPointers(slot.FontInfo, ttfPtr, slot.FontOffset))
                        {
                            if (StbTrueType.stbtt_FindGlyphIndex(slot.FontInfo, codepoint) == 0)
                            {
                                missingInFont = true;
                            }
                            else
                            {
                                float invAtlas = 1f / font.AtlasWidth;
                                int penX = font.AtlasPenX;
                                int penY = font.AtlasPenY;
                                int shelfH = font.AtlasShelfHeight;

                                bakedOk = RasterizeCodepointIntoAtlas(
                                    slot.FontInfo,
                                    codepoint,
                                    font.FontScale,
                                    font.SdfPadding,
                                    font.SdfOnEdgeValue,
                                    font.SdfPixelDistScale,
                                    atlasTex->Pixels,
                                    font.AtlasWidth,
                                    invAtlas,
                                    ref penX,
                                    ref penY,
                                    ref shelfH,
                                    out bakedMetrics,
                                    out dirtyTop,
                                    out dirtyBottom);

                                if (bakedOk)
                                {
                                    font.AtlasPenX = penX;
                                    font.AtlasPenY = penY;
                                    font.AtlasShelfHeight = shelfH;
                                }
                            }
                        }
                    }
                    finally
                    {
                        ClearFontInfoPointers(slot.FontInfo);
                    }
                }
            }
        }

        if (missingInFont)
        {
            // Cache negative lookup only while reserving capacity for remaining valid Unicode glyphs + slack
            int remainingValid = Math.Max(0, font.UnicodeGlyphCapacity - font.UnicodeGlyphCount);
            if (font.CodepointToGlyph.Count + remainingValid + 4 < font.CodepointToGlyph.Capacity)
            {
                font.CodepointToGlyph.Set(key, -1);
            }

            glyph = GetFallbackGlyph(in font);
            return false;
        }

        if (!bakedOk)
        {
            if (font.AtlasOverflowWarned == 0 && log != null)
            {
                font.AtlasOverflowWarned = 1;
                LogSystem.Warn(log, $"Dynamic SDF font atlas ({font.AtlasWidth}x{font.AtlasHeight}) ran out of space baking U+{codepoint:X4}; consider increasing atlasSize.");
            }

            glyph = GetFallbackGlyph(in font);
            return false;
        }

        if (font.CodepointToGlyph.Count + 1 >= font.CodepointToGlyph.Capacity)
        {
            glyph = GetFallbackGlyph(in font);
            return false;
        }

        int newIdx = font.UnicodeGlyphCount++;
        font.UnicodeGlyphs[newIdx] = bakedMetrics;
        font.CodepointToGlyph.Set(key, newIdx);

        if (bakedMetrics.HasBitmap != 0 && dirtyBottom > dirtyTop)
        {
            if (font.AtlasDirty == 0)
            {
                font.DirtyMinY = dirtyTop;
                font.DirtyMaxY = dirtyBottom;
                font.AtlasDirty = 1;
            }
            else
            {
                if (dirtyTop < font.DirtyMinY)
                {
                    font.DirtyMinY = dirtyTop;
                }

                if (dirtyBottom > font.DirtyMaxY)
                {
                    font.DirtyMaxY = dirtyBottom;
                }
            }

            uint nextVersion = font.AtlasVersion + 1u;
            font.AtlasVersion = nextVersion == 0u ? 1u : nextVersion;
            atlasTex->NeedsGpuReupload = 1;
        }

        glyph = bakedMetrics;
        return true;
    }

    /// <summary>
    /// Read-only cached glyph lookup (0 GC, no dynamic baking). Used by read-only measurement or headless passes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetCachedGlyph(in FontAssetData font, int codepoint, out GlyphMetrics glyph)
    {
        int asciiIdx = codepoint - FirstAscii;
        if ((uint)asciiIdx < (uint)AsciiCount && font.AsciiGlyphs != null)
        {
            glyph = font.AsciiGlyphs[asciiIdx];
            return true;
        }

        if (codepoint >= 0 && font.UnicodeGlyphs != null && font.CodepointToGlyph.Capacity > 0)
        {
            if (font.CodepointToGlyph.TryGet((ulong)(uint)codepoint, out int idx) && (uint)idx < (uint)font.UnicodeGlyphCount)
            {
                glyph = font.UnicodeGlyphs[idx];
                return true;
            }
        }

        glyph = GetFallbackGlyph(in font);
        return false;
    }

    /// <summary>
    /// Prewarms (bakes) all Unicode glyphs present in a UTF-8 byte span into the font atlas ahead of hot loops.
    /// Returns the number of distinct codepoints resolved or newly baked.
    /// </summary>
    public static int EnsureUtf8Glyphs(
        ref FontAssetData font,
        ref AssetRegistry assets,
        ReadOnlySpan<byte> utf8,
        LogState* log = null)
    {
        int resolved = 0;
        int pos = 0;
        while (pos < utf8.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf8(utf8.Slice(pos), out Rune rune, out int bytesConsumed);
            if (bytesConsumed <= 0)
            {
                pos++;
                continue;
            }

            pos += bytesConsumed;
            if (status != OperationStatus.Done)
            {
                continue;
            }

            int cp = rune.Value;
            if (cp == '\n' || cp == '\r' || cp == '\t')
            {
                continue;
            }

            if (TryGetOrBakeGlyph(ref font, ref assets, cp, out _, log))
            {
                resolved++;
            }
        }

        return resolved;
    }

    /// <summary>
    /// Prewarms (bakes) all Unicode glyphs present in a UTF-16 character span into the font atlas ahead of hot loops.
    /// </summary>
    public static int EnsureTextGlyphs(
        ref FontAssetData font,
        ref AssetRegistry assets,
        ReadOnlySpan<char> text,
        LogState* log = null)
    {
        int resolved = 0;
        int pos = 0;
        while (pos < text.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(text.Slice(pos), out Rune rune, out int charsConsumed);
            if (charsConsumed <= 0)
            {
                pos++;
                continue;
            }

            pos += charsConsumed;
            if (status != OperationStatus.Done)
            {
                continue;
            }

            int cp = rune.Value;
            if (cp == '\n' || cp == '\r' || cp == '\t')
            {
                continue;
            }

            if (TryGetOrBakeGlyph(ref font, ref assets, cp, out _, log))
            {
                resolved++;
            }
        }

        return resolved;
    }

    /// <summary>
    /// Returns kerning advance between two Unicode codepoints (O(1) table for ASCII; dynamic stbtt lookup for Unicode).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float GetKerning(in FontAssetData font, int prevCodepoint, int nextCodepoint)
    {
        if (prevCodepoint < 0 || nextCodepoint < 0)
        {
            return 0f;
        }

        int a = prevCodepoint - FirstAscii;
        int b = nextCodepoint - FirstAscii;
        if ((uint)a < (uint)AsciiCount && (uint)b < (uint)AsciiCount && font.AsciiKerning != null)
        {
            return font.AsciiKerning[a * AsciiCount + b];
        }

        if ((uint)font.FontInfoSlot >= (uint)MaxRuntimeFontSlots || font.FontInfoGen == 0u)
        {
            return 0f;
        }

        lock (s_fontSlotLock)
        {
            ref ManagedFontRuntimeSlot slot = ref s_fontSlots[font.FontInfoSlot];
            if (slot.InUse && slot.Generation == font.FontInfoGen && slot.TtfBytes != null && slot.FontInfo != null)
            {
                fixed (byte* ttfPtr = slot.TtfBytes)
                {
                    try
                    {
                        if (BindFontInfoPointers(slot.FontInfo, ttfPtr, slot.FontOffset))
                        {
                            int k = StbTrueType.stbtt_GetCodepointKernAdvance(slot.FontInfo, prevCodepoint, nextCodepoint);
                            return k * font.FontScale;
                        }
                    }
                    finally
                    {
                        ClearFontInfoPointers(slot.FontInfo);
                    }
                }
            }
        }

        return 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static GlyphMetrics GetFallbackGlyph(in FontAssetData font)
    {
        if (font.AsciiGlyphs == null)
        {
            return default;
        }

        int qIdx = '?' - FirstAscii;
        return font.AsciiGlyphs[qIdx];
    }

    private static bool RasterizeCodepointIntoAtlas(
        StbTrueType.stbtt_fontinfo fontInfo,
        int cp,
        float scale,
        int sdfPadding,
        byte onEdgeValue,
        float pixelDistScale,
        byte* atlasPixels,
        int atlasSize,
        float invAtlas,
        ref int penX,
        ref int penY,
        ref int shelfHeight,
        out GlyphMetrics gm,
        out int dirtyTop,
        out int dirtyBottom)
    {
        gm = default;
        dirtyTop = 0;
        dirtyBottom = 0;

        int advI = 0;
        int lsbI = 0;
        StbTrueType.stbtt_GetCodepointHMetrics(fontInfo, cp, &advI, &lsbI);

        gm.Codepoint = cp;
        gm.Advance = advI * scale;

        int gw = 0;
        int gh = 0;
        int xoff = 0;
        int yoff = 0;
        byte* sdf = StbTrueType.stbtt_GetCodepointSDF(
            fontInfo,
            scale,
            cp,
            sdfPadding,
            onEdgeValue,
            pixelDistScale,
            &gw,
            &gh,
            &xoff,
            &yoff);

        try
        {
            if (sdf == null || gw <= 0 || gh <= 0)
            {
                return true; // Whitespace / zero-bitmap glyph succeeded
            }

            int nextPenX = penX;
            int nextPenY = penY;
            int nextShelf = shelfHeight;

            if (nextPenX + gw + 2 >= atlasSize)
            {
                nextPenX = 2;
                nextPenY += nextShelf + 2;
                nextShelf = 0;
            }

            if (nextPenY + gh + 2 < atlasSize && nextPenX + gw + 2 < atlasSize)
            {
                for (int row = 0; row < gh; row++)
                {
                    byte* srcRow = sdf + (nint)row * gw;
                    byte* dstRow = atlasPixels + (nint)(nextPenY + row) * atlasSize + nextPenX;
                    Buffer.MemoryCopy(srcRow, dstRow, gw, gw);
                }

                gm.BearingX = xoff;
                gm.BearingY = -yoff; // Y-up offset from baseline to top of glyph quad
                gm.Width = gw;
                gm.Height = gh;
                gm.UvRect = new Vec4(nextPenX * invAtlas, nextPenY * invAtlas, gw * invAtlas, gh * invAtlas);
                gm.HasBitmap = 1;

                dirtyTop = nextPenY;
                dirtyBottom = nextPenY + gh;

                penX = nextPenX + gw + 2;
                penY = nextPenY;
                shelfHeight = gh > nextShelf ? gh : nextShelf;
                return true;
            }

            return false;
        }
        finally
        {
            if (sdf != null)
            {
                StbTrueType.stbtt_FreeSDF(sdf, null);
            }
        }
    }

    /// <summary>
    /// Minimal procedural SDF fallback atlas so tests/headless containers always succeed even without OS fonts.
    /// </summary>
    private static FontHandle BakeProceduralFallbackSdf(
        ref LinearArena bundleArena,
        ref AssetRegistry assets,
        BundleId bundle,
        StringId name,
        float pixelSize,
        int atlasSize,
        int sdfPadding)
    {
        ArenaMarker bundleMark = bundleArena.SaveMarker();
        TextureHandle atlasTex = TextureHandle.Invalid;
        try
        {
            byte* atlasPixels = bundleArena.Alloc<byte>(checked(atlasSize * atlasSize), 64);
            GlyphMetrics* glyphs = bundleArena.Alloc<GlyphMetrics>(AsciiCount, 64);
            float* kernTable = bundleArena.Alloc<float>(AsciiCount * AsciiCount, 64);

            int cell = atlasSize / 16;
            float invAtlas = 1f / atlasSize;

            for (int idx = 0; idx < AsciiCount; idx++)
            {
                int cx = (idx % 16) * cell;
                int cy = (idx / 16) * cell;
                ref GlyphMetrics gm = ref glyphs[idx];
                gm.Codepoint = FirstAscii + idx;
                gm.Advance = pixelSize * 0.6f;

                if (idx > 0)
                {
                    gm.Width = pixelSize * 0.55f;
                    gm.Height = pixelSize * 0.75f;
                    gm.BearingX = pixelSize * 0.02f;
                    gm.BearingY = pixelSize * 0.75f;
                    gm.UvRect = new Vec4(cx * invAtlas, cy * invAtlas, cell * invAtlas, cell * invAtlas);
                    gm.HasBitmap = 1;

                    for (int y = 0; y < cell; y++)
                    {
                        float ny = ((y + 0.5f) / cell) * 2f - 1f;
                        for (int x = 0; x < cell; x++)
                        {
                            float nx = ((x + 0.5f) / cell) * 2f - 1f;
                            float box = DetMath.Max(DetMath.Abs(nx) - 0.55f, DetMath.Abs(ny) - 0.7f);
                            float val = DetMath.Clamp01(0.502f - box * 1.5f);
                            atlasPixels[(nint)(cy + y) * atlasSize + (cx + x)] = (byte)(val * 255f);
                        }
                    }
                }
            }

            atlasTex = AssetSystem.RegisterTexture(ref assets, new TextureAssetData
            {
                OwnerBundle = bundle,
                Name = StringId.Hash($"{name.Value}_fallback_sdf"),
                Pixels = atlasPixels,
                Width = atlasSize,
                Height = atlasSize,
                Channels = 1,
                Srgb = 0,
                ClampEdge = 1,
            });

            return AssetSystem.RegisterFont(ref assets, new FontAssetData
            {
                OwnerBundle = bundle,
                Name = name,
                AtlasTexture = atlasTex,
                PixelSize = pixelSize,
                Ascent = pixelSize * 0.8f,
                Descent = -pixelSize * 0.2f,
                LineGap = pixelSize * 0.1f,
                LineHeight = pixelSize * 1.1f,
                SdfPadding = sdfPadding,
                SdfOnEdgeValue = 128,
                SdfPixelDistScale = 128f / sdfPadding,
                AsciiGlyphs = glyphs,
                AsciiKerning = kernTable,
                AtlasWidth = atlasSize,
                AtlasHeight = atlasSize,
                FontScale = 1f,
                FontInfoSlot = -1,
                FontInfoGen = 0u,
                AtlasVersion = 1u,
            });
        }
        catch
        {
            if (atlasTex.IsValid)
            {
                AssetSystem.UnregisterTexture(ref assets, atlasTex);
            }

            bundleArena.Rollback(bundleMark);
            throw;
        }
    }

    private static void ValidateTrueTypeBuffer(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
        {
            throw new InvalidOperationException($"Invalid TrueType font: buffer too short ({data.Length} bytes).");
        }

        uint tag = BinaryPrimitives.ReadUInt32BigEndian(data);
        int fontOffset = 0;

        if (tag == 0x74746366u) // "ttcf"
        {
            if (data.Length < 16)
            {
                throw new InvalidOperationException($"Invalid TrueType collection: buffer too short ({data.Length} bytes).");
            }

            uint ttcVersion = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
            if (ttcVersion != 0x00010000u && ttcVersion != 0x00020000u)
            {
                throw new InvalidOperationException($"Unsupported TrueType collection version 0x{ttcVersion:X8}.");
            }

            uint numFonts = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            if (numFonts == 0u || 12UL + (ulong)numFonts * 4UL > (ulong)data.Length)
            {
                throw new InvalidOperationException($"Invalid TrueType collection font count ({numFonts}).");
            }

            uint firstOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
            if (firstOffset < 12u || firstOffset > (uint)(data.Length - 12))
            {
                throw new InvalidOperationException($"Invalid TrueType collection font offset ({firstOffset}).");
            }

            fontOffset = (int)firstOffset;
        }

        uint sfntTag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(fontOffset, 4));
        bool validSfntTag =
            sfntTag == 0x00010000u ||
            sfntTag == 0x74727565u || // "true"
            sfntTag == 0x74797031u || // "typ1"
            sfntTag == 0x4F54544Fu;   // "OTTO"
        if (!validSfntTag)
        {
            throw new InvalidOperationException($"Invalid TrueType SFNT scaler tag 0x{sfntTag:X8}.");
        }

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(fontOffset + 4, 2));
        if (numTables == 0)
        {
            throw new InvalidOperationException("Invalid TrueType font: zero SFNT tables.");
        }

        ulong tableDirEnd = (ulong)fontOffset + 12UL + (ulong)numTables * 16UL;
        if (tableDirEnd > (ulong)data.Length)
        {
            throw new InvalidOperationException($"Invalid TrueType font: truncated table directory ({numTables} tables exceed {data.Length} bytes).");
        }

        for (int i = 0; i < numTables; i++)
        {
            int entryOff = fontOffset + 12 + i * 16;
            uint tblOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryOff + 8, 4));
            uint tblLength = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryOff + 12, 4));
            if ((ulong)tblOffset + (ulong)tblLength > (ulong)data.Length)
            {
                throw new InvalidOperationException($"Invalid TrueType font: table {i} range [{tblOffset}..{(ulong)tblOffset + tblLength}] exceeds buffer length {data.Length}.");
            }
        }
    }
}
