using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.World;

namespace BringEngine.Rendering;

/// <summary>
/// GPU-ready 144-byte SDF glyph instance matching sdf_text.hlsl exactly.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GlyphGpuInstance
{
    public Vec4 OriginAndPad;   // xyz = bottom-left world corner
    public Vec4 RightVec;       // xyz = scaled right axis, w = shinePhase
    public Vec4 UpVec;          // xyz = scaled up axis, w = charNormT
    public Vec4 UvRect;         // (u0, v0, uW, vH)
    public ColorF FillColor;
    public ColorF OutlineColor;
    public ColorF GlowColor;
    public Vec4 StyleParams;    // x = onEdge (0.502), y = outlineWidth, z = softness, w = glowIntensity
    public Vec4 CustomParams;   // tweenable custom shader parameters forwarded from TextData.CustomParams
}

/// <summary>
/// Result of zero-GC text layout measurement (in scaled world or virtual UI pixel units).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TextMeasureResult
{
    public Vec2 Size;
    public int LineCount;
    public int CharCount;
}

/// <summary>
/// Result of zero-GC caret / IME underline layout measurement relative to a text anchor origin.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TextCaretLayoutResult
{
    public float CaretX;
    public float CaretY;
    public float LineTopY;
    public float LineBottomY;
    public float LineHeight;
    public int LineIndex;
    public int LineCount;
}

/// <summary>
/// Pure CPU, zero-GC Unicode/UTF-8 SDF text layout, rich-text markup parser, and per-character animation engine.
/// Works headlessly (for tests and UI measurement) and writes directly into a FrameArena NativeList&lt;GlyphGpuInstance&gt;.
/// </summary>
public static unsafe class TextLayoutSystem
{
    private const int RichStackCap = 16;
    private const float WrapEpsilon = 1e-3f;

    private struct LaidChar
    {
        public GlyphMetrics Glyph;
        public int Codepoint;
        public float X;
        public float Y;
        public int CharIndex;
        public float RichScale;
        public float RichGlow;
        public ColorF RichColor;
        public ColorF RichOutline;
        public TextAnimFlags RichAnimFlags;
        public byte HasRichColor;
        public byte HasRichOutline;
        public byte HasRichGlow;
    }

    private struct RichParseState
    {
        public int ColorTop;
        public int ColorOverflow;
        public int OutlineTop;
        public int OutlineOverflow;
        public int ScaleTop;
        public int ScaleOverflow;
        public int GlowTop;
        public int GlowOverflow;
        public int WaveDepth;
        public int BounceDepth;
        public int ShakeDepth;
        public int RainbowDepth;
    }

    /// <summary>
    /// Backwards-compatible read-only layout entry point using TextData.Content (FixedString256) and cached glyphs.
    /// </summary>
    public static int LayoutTextIntoGlyphs(
        in TextData td,
        in FontAssetData font,
        in TransformTable transforms,
        in CameraData cam,
        ref LinearArena scratchArena,
        ref NativeList<GlyphGpuInstance> outGlyphs)
    {
        ReadOnlySpan<byte> utf8 = td.Content.AsUtf8Span();
        return LayoutTextCore(
            in td,
            utf8,
            in font,
            mutableFont: null,
            assets: null,
            log: null,
            in transforms,
            in cam,
            ref scratchArena,
            ref outGlyphs);
    }

    /// <summary>
    /// Full UTF-8 / Long-Text / Rich-Text layout entry point with optional on-demand dynamic Unicode SDF glyph baking.
    /// </summary>
    public static int LayoutTextIntoGlyphs(
        in TextData td,
        ReadOnlySpan<byte> utf8,
        FontAssetData* font,
        AssetRegistry* assets,
        in TransformTable transforms,
        in CameraData cam,
        ref LinearArena scratchArena,
        ref NativeList<GlyphGpuInstance> outGlyphs,
        LogState* log = null)
    {
        if (font == null)
        {
            return 0;
        }

        return LayoutTextCore(
            in td,
            utf8,
            in *font,
            mutableFont: font,
            assets: assets,
            log: log,
            in transforms,
            in cam,
            ref scratchArena,
            ref outGlyphs);
    }

    /// <summary>
    /// Returns true if <paramref name="codepoint"/> belongs to a CJK / Kana / Hangul / Bopomofo / Fullwidth script
    /// range where line wrapping may break between characters without ASCII spaces.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsCjkBreakable(int codepoint)
    {
        if (codepoint < 0x1100)
        {
            return false;
        }

        // Fast-path covers CJK Symbols (3000..303F), Hiragana (3040..309F), Katakana (30A0..30FF),
        // Bopomofo (3100..312F), Hangul Compat Jamo (3130..318F), Bopomofo Ext (31A0..31BF),
        // Katakana Phonetic Ext (31F0..31FF), CJK Ext A (3400..4DBF), CJK Unified Ideographs (4E00..9FFF)
        if ((codepoint >= 0x3000 && codepoint <= 0x31FF) ||
            (codepoint >= 0x3400 && codepoint <= 0x4DBF) ||
            (codepoint >= 0x4E00 && codepoint <= 0x9FFF))
        {
            return true;
        }

        if ((codepoint >= 0xF900 && codepoint <= 0xFAFF) ||
            (codepoint >= 0xFF00 && codepoint <= 0xFFEF) ||
            (codepoint >= 0xAC00 && codepoint <= 0xD7AF) ||
            (codepoint >= 0x1100 && codepoint <= 0x11FF) ||
            (codepoint >= 0x20000 && codepoint <= 0x2A6DF))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Kinsoku Shori (行頭禁則文字): returns true if <paramref name="codepoint"/> MUST NOT start a wrapped line
    /// (closing CJK/fullwidth brackets, periods, commas, exclamation/question marks, prolonged marks, small kana).
    /// </summary>
    public static bool IsKinsokuLineStartProhibited(int codepoint)
    {
        if (codepoint < 0x0080)
        {
            return codepoint switch
            {
                '!' or '?' or '.' or ',' or ')' or ']' or '}' or ':' or ';' => true,
                _ => false,
            };
        }

        if (codepoint >= 0x31F0 && codepoint <= 0x31FF)
        {
            return true; // Katakana Phonetic Extensions (small katakana)
        }

        if (codepoint >= 0xFF67 && codepoint <= 0xFF70)
        {
            return true; // Halfwidth small katakana & prolonged sound mark
        }

        return codepoint switch
        {
            // CJK punctuation, closing brackets, iteration marks, wave dash
            0x3001 or 0x3002 or 0x3003 or 0x3005 or
            0x3009 or 0x300B or 0x300D or 0x300F or
            0x3011 or 0x3015 or 0x3017 or 0x3019 or
            0x301B or 0x301C or 0x301F or
            // Small Hiragana & Hiragana iteration marks
            0x3041 or 0x3043 or 0x3045 or 0x3047 or 0x3049 or
            0x3063 or 0x3083 or 0x3085 or 0x3087 or 0x308E or
            0x3095 or 0x3096 or 0x309D or 0x309E or
            // Small Katakana, middle dot, prolonged sound mark, Katakana iteration marks
            0x30A1 or 0x30A3 or 0x30A5 or 0x30A7 or 0x30A9 or
            0x30C3 or 0x30E3 or 0x30E5 or 0x30E7 or 0x30EE or
            0x30F5 or 0x30F6 or 0x30FB or 0x30FC or 0x30FD or 0x30FE or
            // Fullwidth & halfwidth closing punctuation
            0xFF01 or 0xFF05 or 0xFF09 or 0xFF0C or 0xFF0E or
            0xFF1A or 0xFF1B or 0xFF1F or 0xFF3D or 0xFF5D or
            0xFF5E or 0xFF60 or 0xFF61 or 0xFF63 or 0xFF64 or 0xFF65 or
            // General Unicode closing quotes, ellipsis, degree/Celsius
            0x2019 or 0x201D or 0x2025 or 0x2026 or 0x00B0 or 0x2103 => true,
            _ => false,
        };
    }

    /// <summary>
    /// Kinsoku Shori (行末禁則文字): returns true if <paramref name="codepoint"/> MUST NOT sit alone at the end
    /// of a wrapped line (opening brackets, quotes, and currency prefixes).
    /// </summary>
    public static bool IsKinsokuLineEndProhibited(int codepoint)
    {
        if (codepoint < 0x0080)
        {
            return codepoint switch
            {
                '(' or '[' or '{' => true,
                _ => false,
            };
        }

        return codepoint switch
        {
            // CJK opening brackets & quotation marks
            0x3008 or 0x300A or 0x300C or 0x300E or
            0x3010 or 0x3014 or 0x3016 or 0x3018 or
            0x301A or 0x301D or
            // Fullwidth & halfwidth opening brackets & currency symbols
            0xFF04 or 0xFF08 or 0xFF3B or 0xFF5B or
            0xFF5F or 0xFF62 or 0xFFE5 or
            // Unicode opening curly quotes & yen
            0x2018 or 0x201C or 0x00A5 => true,
            _ => false,
        };
    }

    /// <summary>
    /// Returns true if a non-space line break is allowed between <paramref name="prevCodepoint"/> and
    /// <paramref name="nextCodepoint"/> according to CJK line-breaking &amp; Kinsoku Shori rules.
    /// Keeps Latin/numeric words intact while allowing clean CJK/mixed-script wrapping.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CanBreakBetween(int prevCodepoint, int nextCodepoint)
    {
        if (prevCodepoint < 0 || nextCodepoint < 0)
        {
            return false;
        }

        if (prevCodepoint == ' ' || nextCodepoint == ' ' || prevCodepoint == '\t' || nextCodepoint == '\t')
        {
            return false;
        }

        if (IsKinsokuLineStartProhibited(nextCodepoint) || IsKinsokuLineEndProhibited(prevCodepoint))
        {
            return false;
        }

        return IsCjkBreakable(prevCodepoint) || IsCjkBreakable(nextCodepoint);
    }

    /// <summary>
    /// Computes the optimal auto-fit font scale for localized text using a fast bounded binary search over
    /// <see cref="MeasureTextUtf8"/> (exact convergence within &lt;0.5%, 0 GC allocations).
    /// </summary>
    public static float ComputeAutoFitScale(
        ReadOnlySpan<byte> utf8,
        in FontAssetData font,
        float baseFontScale,
        TextAutoSizeMode mode,
        float maxWidth,
        float maxHeight = 0f,
        float minFontScale = 0f,
        float maxFontScale = 0f,
        int maxLines = 0,
        float letterSpacing = 0f,
        float lineSpacing = 1.15f,
        bool richTextEnabled = false,
        bool allowWrap = true,
        FontAssetData* mutableFont = null,
        AssetRegistry* assets = null,
        LogState* log = null)
    {
        if ((mode != TextAutoSizeMode.ShrinkToFit && mode != TextAutoSizeMode.BestFit) ||
            utf8.IsEmpty ||
            !float.IsFinite(baseFontScale) ||
            baseFontScale <= 1e-6f ||
            !float.IsFinite(font.LineHeight) ||
            font.LineHeight <= 0f)
        {
            return baseFontScale;
        }

        float safeLineSpacing = float.IsFinite(lineSpacing) && lineSpacing > 0f ? lineSpacing : 1.15f;
        float safeLetterSpacing = float.IsFinite(letterSpacing) ? letterSpacing : 0f;
        bool hasMaxW = float.IsFinite(maxWidth) && maxWidth > 0f;
        bool hasMaxH = float.IsFinite(maxHeight) && maxHeight > 0f;
        bool hasMaxL = maxLines > 0;
        if (!hasMaxW && !hasMaxH)
        {
            return baseFontScale;
        }

        bool wrapInMeasure = allowWrap && hasMaxW && (hasMaxH || maxLines > 1);
        float measureMaxW = wrapInMeasure ? maxWidth : 0f;

        float safeMin = (float.IsFinite(minFontScale) && minFontScale > 1e-6f)
            ? minFontScale
            : DetMath.Max(baseFontScale * 0.1f, 1e-5f);

        float hi;
        if (mode == TextAutoSizeMode.ShrinkToFit)
        {
            hi = baseFontScale;
        }
        else
        {
            TextMeasureResult refM = MeasureTextUtf8(
                utf8,
                in font,
                baseFontScale,
                maxWidth: 0f,
                letterSpacing: safeLetterSpacing,
                lineSpacing: safeLineSpacing,
                richTextEnabled: richTextEnabled,
                mutableFont: mutableFont,
                assets: assets,
                log: log);
            if (refM.CharCount <= 0)
            {
                return baseFontScale;
            }

            if (float.IsFinite(maxFontScale) && maxFontScale > 1e-6f)
            {
                hi = maxFontScale;
            }
            else
            {
                float maxByH = hasMaxH ? (maxHeight / (font.LineHeight * safeLineSpacing)) : float.MaxValue;
                float maxByW = float.MaxValue;
                if (hasMaxW && !wrapInMeasure)
                {
                    if (refM.Size.X > 1e-5f)
                    {
                        maxByW = baseFontScale * (maxWidth / refM.Size.X);
                    }
                }
                else if (hasMaxW && !hasMaxH && hasMaxL)
                {
                    maxByW = baseFontScale * 8f;
                }

                float autoHi = DetMath.Min(maxByH, maxByW);
                float hardCap = baseFontScale * 16f;
                if (!float.IsFinite(autoHi) || autoHi > hardCap)
                {
                    autoHi = hardCap;
                }

                hi = DetMath.Max(baseFontScale, autoHi);
            }
        }

        float lo = safeMin <= hi ? safeMin : hi;

        if (AutoFitScaleFits(
            utf8,
            in font,
            hi,
            measureMaxW,
            hasMaxW,
            maxWidth,
            hasMaxH,
            maxHeight,
            hasMaxL,
            maxLines,
            safeLetterSpacing,
            safeLineSpacing,
            richTextEnabled,
            mutableFont,
            assets,
            log))
        {
            return hi;
        }

        if (hi <= lo * 1.0005f)
        {
            return lo;
        }

        if (!AutoFitScaleFits(
            utf8,
            in font,
            lo,
            measureMaxW,
            hasMaxW,
            maxWidth,
            hasMaxH,
            maxHeight,
            hasMaxL,
            maxLines,
            safeLetterSpacing,
            safeLineSpacing,
            richTextEnabled,
            mutableFont,
            assets,
            log))
        {
            return lo;
        }

        const int MaxBinarySearchIterations = 16;
        for (int iter = 0; iter < MaxBinarySearchIterations; iter++)
        {
            if ((hi - lo) <= hi * 0.002f)
            {
                break;
            }

            float mid = lo + (hi - lo) * 0.5f;
            if (AutoFitScaleFits(
                utf8,
                in font,
                mid,
                measureMaxW,
                hasMaxW,
                maxWidth,
                hasMaxH,
                maxHeight,
                hasMaxL,
                maxLines,
                safeLetterSpacing,
                safeLineSpacing,
                richTextEnabled,
                mutableFont,
                assets,
                log))
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>
    /// Computes the optimal auto-fit font scale directly from a <see cref="TextData"/> descriptor (0 GC).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeAutoFitScale(
        in TextData td,
        ReadOnlySpan<byte> utf8,
        in FontAssetData font,
        FontAssetData* mutableFont = null,
        AssetRegistry* assets = null,
        LogState* log = null)
    {
        return ComputeAutoFitScale(
            utf8,
            in font,
            td.FontScale,
            td.AutoSizeMode,
            td.MaxWidth,
            td.MaxHeight,
            td.MinFontScale,
            td.MaxFontScale,
            td.MaxLines,
            td.LetterSpacing,
            td.LineSpacing,
            td.RichTextEnabled != 0,
            allowWrap: td.MaxLines != 1,
            mutableFont: mutableFont,
            assets: assets,
            log: log);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AutoFitScaleFits(
        ReadOnlySpan<byte> utf8,
        in FontAssetData font,
        float scale,
        float measureMaxW,
        bool hasMaxW,
        float maxWidth,
        bool hasMaxH,
        float maxHeight,
        bool hasMaxL,
        int maxLines,
        float letterSpacing,
        float lineSpacing,
        bool richTextEnabled,
        FontAssetData* mutableFont,
        AssetRegistry* assets,
        LogState* log)
    {
        TextMeasureResult m = MeasureTextUtf8(
            utf8,
            in font,
            scale,
            maxWidth: measureMaxW,
            letterSpacing: letterSpacing,
            lineSpacing: lineSpacing,
            richTextEnabled: richTextEnabled,
            mutableFont: mutableFont,
            assets: assets,
            log: log);
        if (m.CharCount <= 0)
        {
            return true;
        }

        if (hasMaxW && m.Size.X > maxWidth + WrapEpsilon)
        {
            return false;
        }

        if (hasMaxH && m.Size.Y > maxHeight + WrapEpsilon)
        {
            return false;
        }

        if (hasMaxL && m.LineCount > maxLines)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Measures UTF-8 text bounding size, line count, and logical character count with 0 GC allocations.
    /// Supports Latin word wrapping, CJK + Kinsoku Shori line breaking, kerning, rich-text tag stripping,
    /// inline &lt;scale=...&gt;, and Unicode glyphs.
    /// </summary>
    public static TextMeasureResult MeasureTextUtf8(
        ReadOnlySpan<byte> utf8,
        in FontAssetData font,
        float fontScale,
        float maxWidth = 0f,
        float letterSpacing = 0f,
        float lineSpacing = 1.15f,
        bool richTextEnabled = false,
        FontAssetData* mutableFont = null,
        AssetRegistry* assets = null,
        LogState* log = null)
    {
        if (utf8.IsEmpty ||
            !float.IsFinite(fontScale) ||
            fontScale <= 1e-6f ||
            !float.IsFinite(font.LineHeight) ||
            font.LineHeight <= 0f)
        {
            return default;
        }

        float* scaleStack = stackalloc float[RichStackCap];
        ColorF* colorStack = stackalloc ColorF[RichStackCap];
        ColorF* outlineStack = stackalloc ColorF[RichStackCap];
        float* glowStack = stackalloc float[RichStackCap];
        RichParseState rich = default;

        float safeLineSpacing = float.IsFinite(lineSpacing) && lineSpacing > 0f ? lineSpacing : 1.15f;
        float safeLetterSpacing = float.IsFinite(letterSpacing) ? letterSpacing : 0f;
        float lineHeight = font.LineHeight * safeLineSpacing;
        float maxLocalWidth = float.IsFinite(maxWidth) && maxWidth > 0f ? (maxWidth / fontScale) : float.MaxValue;

        float penX = 0f;
        float maxLineW = 0f;
        float breakLineWidth = 0f;
        float widthAfterBreak = 0f;
        bool hasBreakOnLine = false;
        bool hasCharsAfterBreak = false;
        bool pendingSoftWrap = false;

        int lineCount = 0;
        int logicalChars = 0;
        int prevCodepoint = -1;
        int pos = 0;

        while (pos < utf8.Length)
        {
            if (richTextEnabled && utf8[pos] == (byte)'<')
            {
                if (pos + 1 < utf8.Length && utf8[pos + 1] == (byte)'<')
                {
                    pos++; // escaped literal '<'
                }
                else if (TryConsumeRichTag(utf8, ref pos, ref rich, colorStack, outlineStack, scaleStack, glowStack))
                {
                    continue;
                }
            }

            int cp = DecodeNextCodepoint(utf8, ref pos);
            if (cp == '\r')
            {
                continue;
            }

            logicalChars++;
            if (cp == '\n')
            {
                pendingSoftWrap = false;
                if (penX > maxLineW)
                {
                    maxLineW = penX;
                }

                lineCount++;
                penX = 0f;
                prevCodepoint = -1;
                hasBreakOnLine = false;
                hasCharsAfterBreak = false;
                widthAfterBreak = 0f;
                continue;
            }

            if (pendingSoftWrap)
            {
                if (cp == ' ')
                {
                    continue;
                }

                pendingSoftWrap = false;
                if (penX > maxLineW)
                {
                    maxLineW = penX;
                }

                lineCount++;
                penX = 0f;
                prevCodepoint = -1;
                hasBreakOnLine = false;
                hasCharsAfterBreak = false;
                widthAfterBreak = 0f;
            }

            float curScale = rich.ScaleTop > 0 ? scaleStack[rich.ScaleTop - 1] : 1f;
            GlyphMetrics gm = ResolveGlyph(in font, mutableFont, assets, cp, log);
            float kern = prevCodepoint >= 0 ? SdfFontLoader.GetKerning(in font, prevCodepoint, cp) * curScale : 0f;
            float adv = gm.Advance * curScale;
            bool canBreakHere = prevCodepoint >= 0 &&
                cp != ' ' &&
                prevCodepoint != ' ' &&
                CanBreakBetween(prevCodepoint, cp);

            if (penX + kern + adv > maxLocalWidth + WrapEpsilon && penX > 0f)
            {
                if (cp == ' ')
                {
                    pendingSoftWrap = true;
                    prevCodepoint = -1;
                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                    continue;
                }

                if (canBreakHere)
                {
                    if (penX > maxLineW)
                    {
                        maxLineW = penX;
                    }

                    lineCount++;
                    penX = 0f;
                    prevCodepoint = -1;
                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                    kern = 0f;
                }
                else if (hasBreakOnLine)
                {
                    if (breakLineWidth > maxLineW)
                    {
                        maxLineW = breakLineWidth;
                    }

                    lineCount++;
                    if (hasCharsAfterBreak)
                    {
                        penX = widthAfterBreak;
                    }
                    else
                    {
                        penX = 0f;
                        prevCodepoint = -1;
                        kern = 0f;
                    }

                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                }
                else
                {
                    if (penX > maxLineW)
                    {
                        maxLineW = penX;
                    }

                    lineCount++;
                    penX = 0f;
                    prevCodepoint = -1;
                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                    kern = 0f;
                }

                canBreakHere = false;
            }

            float step = adv + safeLetterSpacing * curScale;
            if (cp == ' ')
            {
                penX += kern;
                hasBreakOnLine = true;
                hasCharsAfterBreak = false;
                breakLineWidth = penX;
                widthAfterBreak = 0f;
                penX += step;
            }
            else
            {
                if (canBreakHere)
                {
                    hasBreakOnLine = true;
                    hasCharsAfterBreak = true;
                    breakLineWidth = penX;
                    widthAfterBreak = step;
                }
                else if (hasBreakOnLine)
                {
                    if (hasCharsAfterBreak)
                    {
                        widthAfterBreak += kern + step;
                    }
                    else
                    {
                        widthAfterBreak = step;
                        hasCharsAfterBreak = true;
                    }
                }

                penX += kern + step;
            }

            prevCodepoint = cp;
        }

        if (logicalChars <= 0)
        {
            return default;
        }

        if (penX > maxLineW)
        {
            maxLineW = penX;
        }

        lineCount++;

        return new TextMeasureResult
        {
            Size = new Vec2(maxLineW * fontScale, lineCount * lineHeight * fontScale),
            LineCount = lineCount,
            CharCount = logicalChars,
        };
    }

    /// <summary>
    /// Computes the exact visual caret / IME underline anchor position for <paramref name="caretByteOffset"/>
    /// inside a single-line or CJK-wrapped multiline UTF-8 string (0 GC, zero scratch allocations).
    /// </summary>
    public static TextCaretLayoutResult MeasureCaretPositionUtf8(
        ReadOnlySpan<byte> utf8,
        int caretByteOffset,
        in FontAssetData font,
        float fontScale,
        float maxWidth = 0f,
        TextAlignmentH alignH = TextAlignmentH.Left,
        TextAlignmentV alignV = TextAlignmentV.Middle,
        float letterSpacing = 0f,
        float lineSpacing = 1.15f,
        FontAssetData* mutableFont = null,
        AssetRegistry* assets = null,
        LogState* log = null)
    {
        float safeLineSpacing = float.IsFinite(lineSpacing) && lineSpacing > 0f ? lineSpacing : 1.15f;
        float safeLetterSpacing = float.IsFinite(letterSpacing) ? letterSpacing : 0f;
        float safeScale = float.IsFinite(fontScale) && fontScale > 1e-6f ? fontScale : 0.45f;
        float lineHeight = float.IsFinite(font.LineHeight) && font.LineHeight > 0f ? (font.LineHeight * safeLineSpacing) : 32f;
        float ascent = float.IsFinite(font.Ascent) && font.Ascent > 0f ? font.Ascent : (lineHeight * 0.8f);
        float descent = float.IsFinite(font.Descent) ? font.Descent : (-lineHeight * 0.2f);

        int targetByte = Math.Clamp(caretByteOffset, 0, utf8.Length);
        float maxLocalWidth = float.IsFinite(maxWidth) && maxWidth > 0f ? (maxWidth / safeScale) : float.MaxValue;

        float penX = 0f;
        float breakLineWidth = 0f;
        float widthAfterBreak = 0f;
        float breakShiftX = 0f;
        int breakStartByte = -1;
        bool hasBreakOnLine = false;
        bool hasCharsAfterBreak = false;
        bool pendingSoftWrap = false;

        int lineCount = 0;
        int prevCodepoint = -1;
        int pos = 0;

        bool caretRecorded = false;
        int caretLine = 0;
        float caretLocalX = 0f;
        bool caretLineWidthRecorded = false;
        float caretLineWidth = 0f;

        while (pos < utf8.Length)
        {
            int cpStartPos = pos;
            int cp = DecodeNextCodepoint(utf8, ref pos);
            if (cp == '\r')
            {
                if (!caretRecorded && targetByte <= cpStartPos)
                {
                    caretRecorded = true;
                    caretLine = lineCount;
                    caretLocalX = penX;
                }

                continue;
            }

            if (cp == '\n')
            {
                if (!caretRecorded && targetByte <= cpStartPos)
                {
                    caretRecorded = true;
                    caretLine = lineCount;
                    caretLocalX = penX;
                }

                if (caretRecorded && !caretLineWidthRecorded && caretLine == lineCount)
                {
                    caretLineWidth = penX;
                    caretLineWidthRecorded = true;
                }

                pendingSoftWrap = false;
                lineCount++;
                penX = 0f;
                prevCodepoint = -1;
                hasBreakOnLine = false;
                hasCharsAfterBreak = false;
                widthAfterBreak = 0f;
                breakStartByte = -1;
                breakShiftX = 0f;
                continue;
            }

            if (pendingSoftWrap)
            {
                if (cp == ' ')
                {
                    if (!caretRecorded && targetByte <= cpStartPos)
                    {
                        caretRecorded = true;
                        caretLine = lineCount;
                        caretLocalX = penX;
                    }

                    continue;
                }

                if (caretRecorded && !caretLineWidthRecorded && caretLine == lineCount)
                {
                    caretLineWidth = penX;
                    caretLineWidthRecorded = true;
                }

                pendingSoftWrap = false;
                lineCount++;
                penX = 0f;
                prevCodepoint = -1;
                hasBreakOnLine = false;
                hasCharsAfterBreak = false;
                widthAfterBreak = 0f;
                breakStartByte = -1;
                breakShiftX = 0f;
            }

            GlyphMetrics gm = ResolveGlyph(in font, mutableFont, assets, cp, log);
            float kern = prevCodepoint >= 0 ? SdfFontLoader.GetKerning(in font, prevCodepoint, cp) : 0f;
            float adv = gm.Advance;
            bool canBreakHere = prevCodepoint >= 0 &&
                cp != ' ' &&
                prevCodepoint != ' ' &&
                CanBreakBetween(prevCodepoint, cp);

            if (penX + kern + adv > maxLocalWidth + WrapEpsilon && penX > 0f)
            {
                if (cp == ' ')
                {
                    if (!caretRecorded && targetByte <= cpStartPos)
                    {
                        caretRecorded = true;
                        caretLine = lineCount;
                        caretLocalX = penX;
                    }

                    pendingSoftWrap = true;
                    prevCodepoint = -1;
                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                    breakStartByte = -1;
                    breakShiftX = 0f;
                    continue;
                }

                if (canBreakHere)
                {
                    if (caretRecorded && !caretLineWidthRecorded && caretLine == lineCount)
                    {
                        caretLineWidth = penX;
                        caretLineWidthRecorded = true;
                    }

                    lineCount++;
                    penX = 0f;
                    prevCodepoint = -1;
                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                    breakStartByte = -1;
                    breakShiftX = 0f;
                    kern = 0f;
                }
                else if (hasBreakOnLine)
                {
                    if (caretRecorded && caretLine == lineCount)
                    {
                        if (hasCharsAfterBreak && breakStartByte >= 0 && targetByte >= breakStartByte)
                        {
                            caretLine = lineCount + 1;
                            caretLocalX = DetMath.Max(0f, caretLocalX - breakShiftX);
                        }
                        else if (!caretLineWidthRecorded)
                        {
                            caretLineWidth = breakLineWidth;
                            caretLineWidthRecorded = true;
                        }
                    }

                    lineCount++;
                    if (hasCharsAfterBreak)
                    {
                        penX = widthAfterBreak;
                    }
                    else
                    {
                        penX = 0f;
                        prevCodepoint = -1;
                        kern = 0f;
                    }

                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                    breakStartByte = -1;
                    breakShiftX = 0f;
                }
                else
                {
                    if (caretRecorded && !caretLineWidthRecorded && caretLine == lineCount)
                    {
                        caretLineWidth = penX;
                        caretLineWidthRecorded = true;
                    }

                    lineCount++;
                    penX = 0f;
                    prevCodepoint = -1;
                    hasBreakOnLine = false;
                    hasCharsAfterBreak = false;
                    widthAfterBreak = 0f;
                    breakStartByte = -1;
                    breakShiftX = 0f;
                    kern = 0f;
                }

                canBreakHere = false;
            }

            if (!caretRecorded && targetByte <= cpStartPos)
            {
                caretRecorded = true;
                caretLine = lineCount;
                caretLocalX = penX;
            }

            float step = adv + safeLetterSpacing;
            if (cp == ' ')
            {
                penX += kern;
                hasBreakOnLine = true;
                hasCharsAfterBreak = false;
                breakLineWidth = penX;
                widthAfterBreak = 0f;
                breakStartByte = pos;
                breakShiftX = 0f;
                penX += step;
            }
            else
            {
                if (canBreakHere)
                {
                    hasBreakOnLine = true;
                    hasCharsAfterBreak = true;
                    breakLineWidth = penX;
                    widthAfterBreak = step;
                    breakStartByte = cpStartPos;
                    breakShiftX = penX + kern;
                }
                else if (hasBreakOnLine)
                {
                    if (hasCharsAfterBreak)
                    {
                        widthAfterBreak += kern + step;
                    }
                    else
                    {
                        widthAfterBreak = step;
                        hasCharsAfterBreak = true;
                        breakStartByte = cpStartPos;
                        breakShiftX = penX + kern;
                    }
                }

                penX += kern + step;
            }

            prevCodepoint = cp;
        }

        if (!caretRecorded)
        {
            caretRecorded = true;
            caretLine = lineCount;
            caretLocalX = penX;
        }

        if (!caretLineWidthRecorded && caretLine == lineCount)
        {
            caretLineWidth = penX;
            caretLineWidthRecorded = true;
        }

        int totalLines = lineCount + 1;
        float totalHeight = totalLines * lineHeight;
        float offsetY = alignV switch
        {
            TextAlignmentV.Top => -ascent,
            TextAlignmentV.Middle => totalHeight * 0.5f - ascent,
            TextAlignmentV.Bottom => totalHeight - ascent,
            _ => 0f,
        };
        float offsetX = alignH switch
        {
            TextAlignmentH.Center => -caretLineWidth * 0.5f,
            TextAlignmentH.Right => -caretLineWidth,
            _ => 0f,
        };

        float baselineY = -caretLine * lineHeight + offsetY;
        float topY = baselineY + ascent;
        float bottomY = baselineY + descent;

        return new TextCaretLayoutResult
        {
            CaretX = (caretLocalX + offsetX) * safeScale,
            CaretY = baselineY * safeScale,
            LineTopY = topY * safeScale,
            LineBottomY = bottomY * safeScale,
            LineHeight = lineHeight * safeScale,
            LineIndex = caretLine,
            LineCount = totalLines,
        };
    }

    /// <summary>
    /// Measures UTF-16 text using a temporary Scratch arena slice (0 GC allocations).
    /// </summary>
    public static TextMeasureResult MeasureText(
        ReadOnlySpan<char> text,
        in FontAssetData font,
        float fontScale,
        ref LinearArena scratchArena,
        float maxWidth = 0f,
        float letterSpacing = 0f,
        float lineSpacing = 1.15f,
        bool richTextEnabled = false,
        FontAssetData* mutableFont = null,
        AssetRegistry* assets = null,
        LogState* log = null)
    {
        if (text.IsEmpty)
        {
            return default;
        }

        int byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount <= 512)
        {
            byte* stackBuf = stackalloc byte[512];
            Span<byte> dst = new Span<byte>(stackBuf, byteCount);
            Encoding.UTF8.GetBytes(text, dst);
            return MeasureTextUtf8(dst, in font, fontScale, maxWidth, letterSpacing, lineSpacing, richTextEnabled, mutableFont, assets, log);
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            byte* buf = scratchArena.AllocUninitialized<byte>(byteCount, 16);
            Span<byte> dst = new Span<byte>(buf, byteCount);
            Encoding.UTF8.GetBytes(text, dst);
            return MeasureTextUtf8(dst, in font, fontScale, maxWidth, letterSpacing, lineSpacing, richTextEnabled, mutableFont, assets, log);
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    private static int LayoutTextCore(
        in TextData td,
        ReadOnlySpan<byte> utf8,
        in FontAssetData font,
        FontAssetData* mutableFont,
        AssetRegistry* assets,
        LogState* log,
        in TransformTable transforms,
        in CameraData cam,
        ref LinearArena scratchArena,
        ref NativeList<GlyphGpuInstance> outGlyphs)
    {
        if (td.Visible == 0 ||
            utf8.IsEmpty ||
            !float.IsFinite(td.TypewriterProgress) ||
            td.TypewriterProgress <= 0f ||
            !float.IsFinite(font.LineHeight) ||
            font.LineHeight <= 0f)
        {
            return 0;
        }

        float effectiveFontScale = (td.AutoSizeMode == TextAutoSizeMode.ShrinkToFit || td.AutoSizeMode == TextAutoSizeMode.BestFit)
            ? ComputeAutoFitScale(in td, utf8, in font, mutableFont, assets, log)
            : td.FontScale;
        if (!float.IsFinite(effectiveFontScale) || effectiveFontScale <= 1e-6f)
        {
            return 0;
        }

        int totalBytes = utf8.Length;
        bool ellipsisEnabled = td.OverflowMode == TextOverflowMode.Ellipsis;
        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            const ulong AlignOverhead = 128UL;
            ulong avail = (ulong)scratchArena.Remaining;
            if (avail <= AlignOverhead)
            {
                return 0;
            }

            ulong usable = avail - AlignOverhead;
            ulong perCharBytes = (ulong)sizeof(LaidChar);
            ulong perLineBytes = (ulong)(sizeof(int) + sizeof(int) + sizeof(float));
            int extraEllipsisChars = ellipsisEnabled ? 3 : 0;

            int maxChars = totalBytes;
            int maxLines;
            if (td.MaxWidth <= 0f)
            {
                int newlineLines = utf8.Count((byte)'\n') + 1;
                maxLines = newlineLines;
                if ((ulong)(maxChars + extraEllipsisChars) * perCharBytes + (ulong)maxLines * perLineBytes > usable)
                {
                    if ((ulong)maxLines * perLineBytes >= usable)
                    {
                        ulong worstPerChar = perCharBytes + perLineBytes;
                        ulong reserve = perLineBytes + (ulong)extraEllipsisChars * perCharBytes;
                        ulong fitChars = usable > reserve ? (usable - reserve) / worstPerChar : 0UL;
                        if (fitChars < (ulong)maxChars)
                        {
                            maxChars = (int)fitChars;
                        }

                        maxLines = maxChars + 1;
                    }
                    else
                    {
                        ulong remForChars = usable - (ulong)maxLines * perLineBytes;
                        ulong ellipsisBytes = (ulong)extraEllipsisChars * perCharBytes;
                        ulong fitChars = remForChars > ellipsisBytes ? (remForChars - ellipsisBytes) / perCharBytes : 0UL;
                        if (fitChars < (ulong)maxChars)
                        {
                            maxChars = (int)fitChars;
                        }

                        int cappedLines = maxChars + 1;
                        if (maxLines > cappedLines)
                        {
                            maxLines = cappedLines;
                        }
                    }
                }
            }
            else
            {
                maxLines = maxChars + 1;
                ulong worstPerChar = perCharBytes + perLineBytes;
                ulong reserve = perLineBytes + (ulong)extraEllipsisChars * perCharBytes;
                if ((ulong)maxChars * worstPerChar + reserve > usable)
                {
                    ulong fitChars = usable > reserve ? (usable - reserve) / worstPerChar : 0UL;
                    if (fitChars < (ulong)maxChars)
                    {
                        maxChars = (int)fitChars;
                    }

                    maxLines = maxChars + 1;
                }
            }

            if (maxChars <= 0 || maxLines <= 0)
            {
                return 0;
            }

            int laidCapacity = maxChars + extraEllipsisChars;
            LaidChar* laid = scratchArena.AllocUninitialized<LaidChar>(laidCapacity, 16);
            int* lineStarts = scratchArena.AllocUninitialized<int>(maxLines, 16);
            int* lineEnds = scratchArena.AllocUninitialized<int>(maxLines, 16);
            float* lineWidths = scratchArena.AllocUninitialized<float>(maxLines, 16);

            ColorF* colorStack = stackalloc ColorF[RichStackCap];
            ColorF* outlineStack = stackalloc ColorF[RichStackCap];
            float* scaleStack = stackalloc float[RichStackCap];
            float* glowStack = stackalloc float[RichStackCap];
            RichParseState rich = default;
            bool richEnabled = td.RichTextEnabled != 0;

            int laidCount = 0;
            int lineCount = 0;
            int logicalCharCount = 0;
            float penX = 0f;
            float penY = 0f;
            float safeLineSpacing = float.IsFinite(td.LineSpacing) && td.LineSpacing > 0f ? td.LineSpacing : 1.15f;
            float safeLetterSpacing = float.IsFinite(td.LetterSpacing) ? td.LetterSpacing : 0f;
            float lineHeight = font.LineHeight * safeLineSpacing;
            float maxLocalWidth = float.IsFinite(td.MaxWidth) && td.MaxWidth > 0f ? (td.MaxWidth / effectiveFontScale) : float.MaxValue;

            int lineCap = td.MaxLines > 0 ? td.MaxLines : int.MaxValue;
            if (ellipsisEnabled && float.IsFinite(td.MaxHeight) && td.MaxHeight > 0f)
            {
                float scaledLineH = lineHeight * effectiveFontScale;
                if (scaledLineH > 1e-5f)
                {
                    int hLines = (int)MathF.Floor((td.MaxHeight + 1e-3f) / scaledLineH);
                    if (hLines < 1)
                    {
                        hLines = 1;
                    }

                    if (hLines < lineCap)
                    {
                        lineCap = hLines;
                    }
                }
            }
            else if (ellipsisEnabled && td.MaxWidth > 0f && td.MaxHeight <= 0f && td.MaxLines <= 0)
            {
                lineCap = 1;
            }

            lineStarts[0] = 0;
            int prevCodepoint = -1;
            int lastBreakLaidIdx = -1;
            float lastBreakLineWidth = 0f;
            bool lastBreakIsSpace = false;
            bool pendingSoftWrap = false;
            bool truncated = false;

            int pos = 0;
            while (pos < totalBytes && laidCount < maxChars)
            {
                if (richEnabled && utf8[pos] == (byte)'<')
                {
                    if (pos + 1 < totalBytes && utf8[pos + 1] == (byte)'<')
                    {
                        pos++; // Escaped literal '<'
                    }
                    else if (TryConsumeRichTag(utf8, ref pos, ref rich, colorStack, outlineStack, scaleStack, glowStack))
                    {
                        continue;
                    }
                }

                int cp = DecodeNextCodepoint(utf8, ref pos);
                if (cp == '\r')
                {
                    continue;
                }

                int thisCharIdx = logicalCharCount++;

                if (cp == '\n')
                {
                    pendingSoftWrap = false;
                    if (lineCount + 1 >= lineCap)
                    {
                        if (HasRemainingVisibleChars(utf8, pos, richEnabled))
                        {
                            truncated = true;
                        }

                        break;
                    }

                    if (lineCount + 1 < maxLines)
                    {
                        lineEnds[lineCount] = laidCount;
                        lineWidths[lineCount] = penX;
                        lineCount++;
                        lineStarts[lineCount] = laidCount;
                    }

                    penX = 0f;
                    penY -= lineHeight;
                    prevCodepoint = -1;
                    lastBreakLaidIdx = -1;
                    lastBreakIsSpace = false;
                    continue;
                }

                if (pendingSoftWrap)
                {
                    if (cp == ' ')
                    {
                        continue;
                    }

                    if (lineCount + 1 >= lineCap)
                    {
                        truncated = true;
                        break;
                    }

                    pendingSoftWrap = false;
                    if (lineCount + 1 < maxLines)
                    {
                        lineEnds[lineCount] = laidCount;
                        lineWidths[lineCount] = penX;
                        lineCount++;
                        lineStarts[lineCount] = laidCount;
                    }

                    penX = 0f;
                    penY -= lineHeight;
                    prevCodepoint = -1;
                    lastBreakLaidIdx = -1;
                    lastBreakIsSpace = false;
                }

                float curScale = rich.ScaleTop > 0 ? scaleStack[rich.ScaleTop - 1] : 1f;
                GlyphMetrics gm = ResolveGlyph(in font, mutableFont, assets, cp, log);
                float kern = prevCodepoint >= 0 ? SdfFontLoader.GetKerning(in font, prevCodepoint, cp) * curScale : 0f;
                float adv = gm.Advance * curScale;
                bool canBreakHere = prevCodepoint >= 0 &&
                    cp != ' ' &&
                    prevCodepoint != ' ' &&
                    CanBreakBetween(prevCodepoint, cp);

                if (penX + kern + adv > maxLocalWidth + WrapEpsilon && penX > 0f && lineCount + 1 < maxLines)
                {
                    if (cp == ' ')
                    {
                        pendingSoftWrap = true;
                        prevCodepoint = -1;
                        lastBreakLaidIdx = -1;
                        lastBreakIsSpace = false;
                        continue;
                    }

                    if (lineCount + 1 >= lineCap)
                    {
                        truncated = true;
                        break;
                    }

                    if (canBreakHere)
                    {
                        lineEnds[lineCount] = laidCount;
                        lineWidths[lineCount] = penX;
                        lineCount++;
                        lineStarts[lineCount] = laidCount;
                        penX = 0f;
                        penY -= lineHeight;
                        prevCodepoint = -1;
                        lastBreakLaidIdx = -1;
                        lastBreakIsSpace = false;
                        kern = 0f;
                    }
                    else if (lastBreakLaidIdx >= lineStarts[lineCount] && lastBreakLaidIdx < laidCount)
                    {
                        lineEnds[lineCount] = lastBreakLaidIdx;
                        lineWidths[lineCount] = lastBreakLineWidth;
                        lineCount++;

                        int nextStart = lastBreakIsSpace ? (lastBreakLaidIdx + 1) : lastBreakLaidIdx;
                        lineStarts[lineCount] = nextStart;
                        penY -= lineHeight;
                        if (nextStart < laidCount)
                        {
                            float shiftX = laid[nextStart].X;
                            for (int k = nextStart; k < laidCount; k++)
                            {
                                laid[k].X -= shiftX;
                                laid[k].Y -= lineHeight;
                            }

                            penX -= shiftX;
                        }
                        else
                        {
                            penX = 0f;
                            prevCodepoint = -1;
                            kern = 0f;
                        }

                        lastBreakLaidIdx = -1;
                        lastBreakIsSpace = false;
                    }
                    else
                    {
                        lineEnds[lineCount] = laidCount;
                        lineWidths[lineCount] = penX;
                        lineCount++;
                        lineStarts[lineCount] = laidCount;
                        penX = 0f;
                        penY -= lineHeight;
                        prevCodepoint = -1;
                        lastBreakLaidIdx = -1;
                        lastBreakIsSpace = false;
                        kern = 0f;
                    }

                    canBreakHere = false;
                }

                if (cp == ' ')
                {
                    penX += kern;
                    lastBreakLaidIdx = laidCount;
                    lastBreakLineWidth = penX;
                    lastBreakIsSpace = true;
                }
                else
                {
                    if (canBreakHere)
                    {
                        lastBreakLaidIdx = laidCount;
                        lastBreakLineWidth = penX;
                        lastBreakIsSpace = false;
                    }

                    penX += kern;
                }

                TextAnimFlags richAnim = TextAnimFlags.None;
                if (rich.WaveDepth > 0)
                {
                    richAnim |= TextAnimFlags.Wave;
                }

                if (rich.BounceDepth > 0)
                {
                    richAnim |= TextAnimFlags.Bounce;
                }

                if (rich.ShakeDepth > 0)
                {
                    richAnim |= TextAnimFlags.Shake;
                }

                if (rich.RainbowDepth > 0)
                {
                    richAnim |= TextAnimFlags.Rainbow;
                }

                laid[laidCount++] = new LaidChar
                {
                    Glyph = gm,
                    Codepoint = cp,
                    X = penX,
                    Y = penY,
                    CharIndex = thisCharIdx,
                    RichScale = curScale,
                    RichGlow = rich.GlowTop > 0 ? glowStack[rich.GlowTop - 1] : 0f,
                    RichColor = rich.ColorTop > 0 ? colorStack[rich.ColorTop - 1] : default,
                    RichOutline = rich.OutlineTop > 0 ? outlineStack[rich.OutlineTop - 1] : default,
                    RichAnimFlags = richAnim,
                    HasRichColor = (byte)(rich.ColorTop > 0 ? 1 : 0),
                    HasRichOutline = (byte)(rich.OutlineTop > 0 ? 1 : 0),
                    HasRichGlow = (byte)(rich.GlowTop > 0 ? 1 : 0),
                };

                penX += adv + safeLetterSpacing * curScale;
                prevCodepoint = cp;
            }

            if (logicalCharCount <= 0)
            {
                return 0;
            }

            if (lineCount < maxLines)
            {
                lineEnds[lineCount] = laidCount;
                lineWidths[lineCount] = penX;
                lineCount++;
            }

            bool needsEllipsis = ellipsisEnabled &&
                lineCount > 0 &&
                (truncated || (maxLocalWidth < float.MaxValue && lineWidths[lineCount - 1] > maxLocalWidth + WrapEpsilon));

            if (needsEllipsis)
            {
                int lastLine = lineCount - 1;
                ApplyEllipsisToLine(
                    laid,
                    laidCapacity,
                    lineStarts[lastLine],
                    ref lineEnds[lastLine],
                    ref lineWidths[lastLine],
                    -lastLine * lineHeight,
                    maxLocalWidth,
                    safeLetterSpacing,
                    in font,
                    mutableFont,
                    assets,
                    log);
                laidCount = lineEnds[lastLine];
                logicalCharCount = laidCount > 0 ? (laid[laidCount - 1].CharIndex + 1) : 0;
            }
            else if (truncated)
            {
                logicalCharCount = laidCount > 0 ? (laid[laidCount - 1].CharIndex + 1) : 0;
            }

            if (logicalCharCount <= 0)
            {
                return 0;
            }

            float visibleCharsF = logicalCharCount * DetMath.Clamp01(td.TypewriterProgress);
            int visibleCount = (int)MathF.Ceiling(visibleCharsF);
            if (visibleCount <= 0)
            {
                return 0;
            }

            if (visibleCount > logicalCharCount)
            {
                visibleCount = logicalCharCount;
            }

            float totalHeight = lineCount * lineHeight;
            float offsetY = td.AlignV switch
            {
                TextAlignmentV.Top => -font.Ascent,
                TextAlignmentV.Middle => totalHeight * 0.5f - font.Ascent,
                TextAlignmentV.Bottom => totalHeight - font.Ascent,
                _ => 0f,
            };

            for (int l = 0; l < lineCount; l++)
            {
                float offX = td.AlignH switch
                {
                    TextAlignmentH.Center => -lineWidths[l] * 0.5f,
                    TextAlignmentH.Right => -lineWidths[l],
                    _ => 0f,
                };
                for (int k = lineStarts[l]; k < lineEnds[l]; k++)
                {
                    laid[k].X += offX;
                    laid[k].Y += offsetY;
                }
            }

            Vec3 origin = Vec3.Zero;
            Vec3 basisRight = Vec3.Right;
            Vec3 basisUp = Vec3.Up;
            Vec3 basisFwd = new Vec3(0, 0, 1);

            int tdIdx = TransformSystem.GetDenseIndex(in transforms, td.Entity);
            if (tdIdx >= 0)
            {
                Mat4 wm = transforms.WorldMatrix[tdIdx];
                origin = transforms.WorldPosition[tdIdx];
                if (td.Billboard == SpriteBillboardMode.Spherical)
                {
                    Vec3 scl = transforms.LocalScale[tdIdx];
                    basisRight = cam.Right * scl.X;
                    basisUp = cam.CameraUp * scl.Y;
                    basisFwd = -cam.Forward;
                }
                else if (td.Billboard == SpriteBillboardMode.CylindricalY)
                {
                    Vec3 scl = transforms.LocalScale[tdIdx];
                    Vec3 toCam = cam.ShakenPosition - origin;
                    toCam.Y = 0f;
                    Vec3 f = toCam.LengthSq() > 1e-6f ? toCam.Normalized() : Vec3.UnitZ;
                    Vec3 r = Vec3.Cross(Vec3.Up, f).Normalized();
                    basisRight = r * scl.X;
                    basisUp = Vec3.Up * scl.Y;
                    basisFwd = f;
                }
                else
                {
                    basisRight = new Vec3(wm.C0.X, wm.C0.Y, wm.C0.Z);
                    basisUp = new Vec3(wm.C1.X, wm.C1.Y, wm.C1.Z);
                    basisFwd = new Vec3(wm.C2.X, wm.C2.Y, wm.C2.Z).Normalized();
                }
            }

            float onEdge = font.SdfOnEdgeValue / 255f;
            bool hasShadow = td.ShadowColor.A > 0.01f && (DetMath.Abs(td.ShadowOffset.X) > 1e-4f || DetMath.Abs(td.ShadowOffset.Y) > 1e-4f);
            int emitted = 0;

            for (int k = 0; k < laidCount; k++)
            {
                LaidChar lc = laid[k];
                if (lc.CharIndex >= visibleCount)
                {
                    continue;
                }

                GlyphMetrics gm = lc.Glyph;
                if (gm.HasBitmap == 0)
                {
                    continue;
                }

                float charNorm = logicalCharCount > 1 ? (float)lc.CharIndex / (logicalCharCount - 1) : 0f;
                float charReveal = DetMath.Clamp01(visibleCharsF - lc.CharIndex);

                float dx = 0f;
                float dy = 0f;
                float scaleMul = lc.RichScale;
                ColorF fillCol = lc.HasRichColor != 0
                    ? lc.RichColor
                    : ColorF.Lerp(td.Color, td.SecondaryColor, charNorm);
                float glowInt = lc.HasRichGlow != 0 ? lc.RichGlow : td.GlowIntensity;
                float shinePhase = 0f;

                TextAnimFlags effAnim = td.AnimFlags | lc.RichAnimFlags;
                float phase = td.AnimTime * td.AnimSpeed + lc.CharIndex * td.AnimFrequency;

                if ((effAnim & TextAnimFlags.Wave) != 0)
                {
                    dy += DetMath.Sin(phase) * td.AnimAmplitude;
                }

                if ((effAnim & TextAnimFlags.Bounce) != 0)
                {
                    dy += DetMath.Abs(DetMath.Sin(phase)) * td.AnimAmplitude * 1.4f;
                }

                if ((effAnim & TextAnimFlags.Shake) != 0)
                {
                    dx += DetMath.Sin(td.AnimTime * 47f + lc.CharIndex * 3.1f) * td.AnimAmplitude * 0.45f;
                    dy += DetMath.Cos(td.AnimTime * 53f + lc.CharIndex * 5.7f) * td.AnimAmplitude * 0.45f;
                }

                if ((effAnim & TextAnimFlags.Rainbow) != 0)
                {
                    fillCol = HsvToColorF((charNorm + td.AnimTime * 0.35f) % 1f, 0.85f, 1.0f, fillCol.A);
                }

                if ((effAnim & TextAnimFlags.ScalePop) != 0)
                {
                    scaleMul *= 0.85f + 0.25f * DetMath.Abs(DetMath.Sin(phase * 0.8f));
                }

                if ((effAnim & TextAnimFlags.Typewriter) != 0)
                {
                    scaleMul *= 0.4f + 0.6f * charReveal;
                    fillCol.A *= charReveal;
                }

                if ((effAnim & TextAnimFlags.GlowPulse) != 0)
                {
                    glowInt *= 0.55f + 0.65f * (0.5f + 0.5f * DetMath.Sin(td.AnimTime * td.AnimSpeed));
                }

                if ((effAnim & TextAnimFlags.ShineSweep) != 0)
                {
                    shinePhase = ((td.AnimTime * 0.7f - charNorm * 0.6f) % 1.4f + 1.4f) % 1.4f;
                }

                float baseScale = effectiveFontScale * lc.RichScale;
                float gx = (lc.X + gm.BearingX * lc.RichScale) * effectiveFontScale + dx;
                float gy = (lc.Y + (gm.BearingY - gm.Height) * lc.RichScale) * effectiveFontScale + dy;
                float gw = gm.Width * effectiveFontScale * scaleMul;
                float gh = gm.Height * effectiveFontScale * scaleMul;

                // Center animation scale delta around glyph center
                gx -= (gw - gm.Width * baseScale) * 0.5f;
                gy -= (gh - gm.Height * baseScale) * 0.5f;

                Vec3 rightScaled = basisRight * gw;
                Vec3 upScaled = basisUp * gh;

                if (hasShadow && outGlyphs.Count < outGlyphs.Capacity)
                {
                    Vec3 shadowOrigin = origin
                        + basisRight * (gx + td.ShadowOffset.X)
                        + basisUp * (gy + td.ShadowOffset.Y)
                        - basisFwd * 0.002f;
                    ColorF shCol = td.ShadowColor;
                    shCol.A *= fillCol.A;

                    outGlyphs.Add(new GlyphGpuInstance
                    {
                        OriginAndPad = new Vec4(shadowOrigin, 0f),
                        RightVec = new Vec4(rightScaled, 0f),
                        UpVec = new Vec4(upScaled, charNorm),
                        UvRect = gm.UvRect,
                        FillColor = shCol,
                        OutlineColor = shCol,
                        GlowColor = ColorF.Transparent,
                        StyleParams = new Vec4(onEdge, td.OutlineWidth, td.Softness * 2.2f, 0f),
                        CustomParams = td.CustomParams,
                    });
                    emitted++;
                }

                if (outGlyphs.Count < outGlyphs.Capacity)
                {
                    Vec3 glyphOrigin = origin + basisRight * gx + basisUp * gy;
                    ColorF outCol = lc.HasRichOutline != 0 ? lc.RichOutline : td.OutlineColor;
                    outCol.A *= fillCol.A;

                    outGlyphs.Add(new GlyphGpuInstance
                    {
                        OriginAndPad = new Vec4(glyphOrigin, 0f),
                        RightVec = new Vec4(rightScaled, shinePhase),
                        UpVec = new Vec4(upScaled, charNorm),
                        UvRect = gm.UvRect,
                        FillColor = fillCol,
                        OutlineColor = outCol,
                        GlowColor = td.GlowColor,
                        StyleParams = new Vec4(onEdge, td.OutlineWidth, td.Softness, glowInt),
                        CustomParams = td.CustomParams,
                    });
                    emitted++;
                }
            }

            return emitted;
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DecodeNextCodepoint(ReadOnlySpan<byte> utf8, ref int pos)
    {
        byte b0 = utf8[pos];
        if ((b0 & 0x80) == 0)
        {
            pos++;
            return b0;
        }

        OperationStatus status = Rune.DecodeFromUtf8(utf8.Slice(pos), out Rune rune, out int consumed);
        if (consumed <= 0)
        {
            pos++;
            return '?';
        }

        pos += consumed;
        return status == OperationStatus.Done ? rune.Value : '?';
    }

    private static bool HasRemainingVisibleChars(ReadOnlySpan<byte> utf8, int startPos, bool richTextEnabled)
    {
        int pos = startPos;
        ColorF* dummyColor = stackalloc ColorF[RichStackCap];
        ColorF* dummyOutline = stackalloc ColorF[RichStackCap];
        float* dummyScale = stackalloc float[RichStackCap];
        float* dummyGlow = stackalloc float[RichStackCap];
        RichParseState dummyRich = default;

        while (pos < utf8.Length)
        {
            if (richTextEnabled && utf8[pos] == (byte)'<')
            {
                if (pos + 1 < utf8.Length && utf8[pos + 1] == (byte)'<')
                {
                    return true;
                }

                if (TryConsumeRichTag(utf8, ref pos, ref dummyRich, dummyColor, dummyOutline, dummyScale, dummyGlow))
                {
                    continue;
                }
            }

            int cp = DecodeNextCodepoint(utf8, ref pos);
            if (cp == '\r')
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static void ApplyEllipsisToLine(
        LaidChar* laid,
        int laidCapacity,
        int lineStart,
        ref int lineEnd,
        ref float lineWidth,
        float lineY,
        float maxLocalWidth,
        float letterSpacing,
        in FontAssetData font,
        FontAssetData* mutableFont,
        AssetRegistry* assets,
        LogState* log)
    {
        int end = lineEnd;
        GlyphMetrics dotGm = ResolveGlyph(in font, mutableFont, assets, '.', log);
        float dotKern = SdfFontLoader.GetKerning(in font, '.', '.');
        float dotStep = dotGm.Advance + letterSpacing;
        float threeDotWidth = dotStep * 3f + dotKern * 2f;

        // Trim trailing whitespace cleanly on codepoint (LaidChar) boundaries
        while (end > lineStart && (laid[end - 1].Codepoint == ' ' || laid[end - 1].Codepoint == 0x3000))
        {
            end--;
        }

        float keptW = ComputeLaidLineWidth(laid, lineStart, end, letterSpacing);
        if (maxLocalWidth < float.MaxValue)
        {
            while (end > lineStart)
            {
                float kernToDot = SdfFontLoader.GetKerning(in font, laid[end - 1].Codepoint, '.');
                if (keptW + kernToDot + threeDotWidth <= maxLocalWidth + 1e-3f)
                {
                    break;
                }

                end--;
                while (end > lineStart && (laid[end - 1].Codepoint == ' ' || laid[end - 1].Codepoint == 0x3000))
                {
                    end--;
                }

                keptW = ComputeLaidLineWidth(laid, lineStart, end, letterSpacing);
            }
        }

        int dotsToEmit = 3;
        if (maxLocalWidth < float.MaxValue && end == lineStart && threeDotWidth > maxLocalWidth + 1e-3f)
        {
            dotsToEmit = 0;
            float w = 0f;
            for (int d = 0; d < 3; d++)
            {
                float nextW = d == 0 ? dotStep : (w + dotKern + dotStep);
                if (nextW <= maxLocalWidth + 1e-3f)
                {
                    w = nextW;
                    dotsToEmit = d + 1;
                }
                else
                {
                    break;
                }
            }
        }

        LaidChar styleTemplate = end > lineStart ? laid[end - 1] : default;
        int nextCharIdx = end > 0 ? (laid[end - 1].CharIndex + 1) : 0;
        float penX = keptW;
        int prevCp = end > lineStart ? laid[end - 1].Codepoint : -1;

        for (int d = 0; d < dotsToEmit && end < laidCapacity; d++)
        {
            float kern = prevCp >= 0 ? SdfFontLoader.GetKerning(in font, prevCp, '.') : 0f;
            penX += kern;
            laid[end++] = new LaidChar
            {
                Glyph = dotGm,
                Codepoint = '.',
                X = penX,
                Y = lineY,
                CharIndex = nextCharIdx++,
                RichScale = 1f,
                RichGlow = styleTemplate.RichGlow,
                RichColor = styleTemplate.RichColor,
                RichOutline = styleTemplate.RichOutline,
                RichAnimFlags = styleTemplate.RichAnimFlags,
                HasRichColor = styleTemplate.HasRichColor,
                HasRichOutline = styleTemplate.HasRichOutline,
                HasRichGlow = styleTemplate.HasRichGlow,
            };
            penX += dotStep;
            prevCp = '.';
        }

        lineEnd = end;
        lineWidth = penX;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeLaidLineWidth(LaidChar* laid, int start, int end, float letterSpacing)
    {
        if (end <= start)
        {
            return 0f;
        }

        ref readonly LaidChar last = ref laid[end - 1];
        return last.X + (last.Glyph.Advance + letterSpacing) * last.RichScale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static GlyphMetrics ResolveGlyph(
        in FontAssetData roFont,
        FontAssetData* mutableFont,
        AssetRegistry* assets,
        int codepoint,
        LogState* log)
    {
        if (codepoint == '\t')
        {
            codepoint = ' ';
        }

        if (mutableFont != null && assets != null)
        {
            SdfFontLoader.TryGetOrBakeGlyph(ref *mutableFont, ref *assets, codepoint, out GlyphMetrics gm, log);
            return gm;
        }

        SdfFontLoader.TryGetCachedGlyph(in roFont, codepoint, out GlyphMetrics cached);
        return cached;
    }

    private static bool TryConsumeRichTag(
        ReadOnlySpan<byte> utf8,
        ref int pos,
        ref RichParseState state,
        ColorF* colorStack,
        ColorF* outlineStack,
        float* scaleStack,
        float* glowStack)
    {
        int start = pos + 1;
        int maxSearch = Math.Min(utf8.Length, start + 32);
        int close = -1;
        for (int i = start; i < maxSearch; i++)
        {
            byte ch = utf8[i];
            if (ch == (byte)'>')
            {
                close = i;
                break;
            }

            if (ch == (byte)'<' || ch == (byte)'\n' || ch == (byte)'\r')
            {
                return false;
            }
        }

        if (close <= start)
        {
            return false;
        }

        ReadOnlySpan<byte> tag = utf8.Slice(start, close - start);
        if (tag[0] == (byte)'/')
        {
            ReadOnlySpan<byte> closeName = tag.Slice(1);
            if (AsciiEqualsIgnoreCase(closeName, "color"u8))
            {
                if (state.ColorOverflow > 0)
                {
                    state.ColorOverflow--;
                }
                else if (state.ColorTop > 0)
                {
                    state.ColorTop--;
                }

                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(closeName, "outline"u8))
            {
                if (state.OutlineOverflow > 0)
                {
                    state.OutlineOverflow--;
                }
                else if (state.OutlineTop > 0)
                {
                    state.OutlineTop--;
                }

                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(closeName, "scale"u8))
            {
                if (state.ScaleOverflow > 0)
                {
                    state.ScaleOverflow--;
                }
                else if (state.ScaleTop > 0)
                {
                    state.ScaleTop--;
                }

                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(closeName, "glow"u8))
            {
                if (state.GlowOverflow > 0)
                {
                    state.GlowOverflow--;
                }
                else if (state.GlowTop > 0)
                {
                    state.GlowTop--;
                }

                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(closeName, "wave"u8))
            {
                if (state.WaveDepth > 0)
                {
                    state.WaveDepth--;
                }

                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(closeName, "bounce"u8))
            {
                if (state.BounceDepth > 0)
                {
                    state.BounceDepth--;
                }

                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(closeName, "shake"u8))
            {
                if (state.ShakeDepth > 0)
                {
                    state.ShakeDepth--;
                }

                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(closeName, "rainbow"u8))
            {
                if (state.RainbowDepth > 0)
                {
                    state.RainbowDepth--;
                }

                pos = close + 1;
                return true;
            }

            return false;
        }

        int eqIdx = -1;
        for (int i = 0; i < tag.Length; i++)
        {
            if (tag[i] == (byte)'=')
            {
                eqIdx = i;
                break;
            }
        }

        if (eqIdx < 0)
        {
            if (AsciiEqualsIgnoreCase(tag, "wave"u8))
            {
                state.WaveDepth++;
                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(tag, "bounce"u8))
            {
                state.BounceDepth++;
                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(tag, "shake"u8))
            {
                state.ShakeDepth++;
                pos = close + 1;
                return true;
            }

            if (AsciiEqualsIgnoreCase(tag, "rainbow"u8))
            {
                state.RainbowDepth++;
                pos = close + 1;
                return true;
            }

            return false;
        }

        ReadOnlySpan<byte> name = tag.Slice(0, eqIdx);
        ReadOnlySpan<byte> val = tag.Slice(eqIdx + 1);
        if (val.IsEmpty)
        {
            return false;
        }

        if (AsciiEqualsIgnoreCase(name, "color"u8))
        {
            if (!TryParseHexColor(val, out ColorF col))
            {
                return false;
            }

            if (state.ColorTop < RichStackCap)
            {
                colorStack[state.ColorTop++] = col;
            }
            else
            {
                state.ColorOverflow++;
            }

            pos = close + 1;
            return true;
        }

        if (AsciiEqualsIgnoreCase(name, "outline"u8))
        {
            if (!TryParseHexColor(val, out ColorF col))
            {
                return false;
            }

            if (state.OutlineTop < RichStackCap)
            {
                outlineStack[state.OutlineTop++] = col;
            }
            else
            {
                state.OutlineOverflow++;
            }

            pos = close + 1;
            return true;
        }

        if (AsciiEqualsIgnoreCase(name, "scale"u8))
        {
            if (!TryParseFloatUtf8(val, out float sc) || !float.IsFinite(sc))
            {
                return false;
            }

            sc = DetMath.Clamp(sc, 0.25f, 4.0f);
            if (state.ScaleTop < RichStackCap)
            {
                scaleStack[state.ScaleTop++] = sc;
            }
            else
            {
                state.ScaleOverflow++;
            }

            pos = close + 1;
            return true;
        }

        if (AsciiEqualsIgnoreCase(name, "glow"u8))
        {
            if (!TryParseFloatUtf8(val, out float gl) || !float.IsFinite(gl))
            {
                return false;
            }

            gl = DetMath.Clamp(gl, 0f, 3.0f);
            if (state.GlowTop < RichStackCap)
            {
                glowStack[state.GlowTop++] = gl;
            }
            else
            {
                state.GlowOverflow++;
            }

            pos = close + 1;
            return true;
        }

        return false;
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if (ca >= (byte)'A' && ca <= (byte)'Z')
            {
                ca = (byte)(ca + 32);
            }

            if (cb >= (byte)'A' && cb <= (byte)'Z')
            {
                cb = (byte)(cb + 32);
            }

            if (ca != cb)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseHexColor(ReadOnlySpan<byte> s, out ColorF color)
    {
        color = default;
        if (s.Length != 7 && s.Length != 9)
        {
            return false;
        }

        if (s[0] != (byte)'#')
        {
            return false;
        }

        if (!TryHexByte(s[1], s[2], out byte r) ||
            !TryHexByte(s[3], s[4], out byte g) ||
            !TryHexByte(s[5], s[6], out byte b))
        {
            return false;
        }

        byte a = 255;
        if (s.Length == 9 && !TryHexByte(s[7], s[8], out a))
        {
            return false;
        }

        const float Inv255 = 1f / 255f;
        color = new ColorF(r * Inv255, g * Inv255, b * Inv255, a * Inv255);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryHexByte(byte hi, byte lo, out byte value)
    {
        int h = HexNibble(hi);
        int l = HexNibble(lo);
        if (h < 0 || l < 0)
        {
            value = 0;
            return false;
        }

        value = (byte)((h << 4) | l);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HexNibble(byte ch)
    {
        if (ch >= (byte)'0' && ch <= (byte)'9')
        {
            return ch - '0';
        }

        if (ch >= (byte)'a' && ch <= (byte)'f')
        {
            return ch - 'a' + 10;
        }

        if (ch >= (byte)'A' && ch <= (byte)'F')
        {
            return ch - 'A' + 10;
        }

        return -1;
    }

    private static bool TryParseFloatUtf8(ReadOnlySpan<byte> s, out float value)
    {
        return System.Buffers.Text.Utf8Parser.TryParse(s, out value, out int consumed) && consumed == s.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ColorF HsvToColorF(float h, float s, float v, float a)
    {
        if (h < 0f)
        {
            h += 1f;
        }

        float h6 = h * 6f;
        int sector = (int)h6 % 6;
        float f = h6 - (int)h6;
        float p = v * (1f - s);
        float q = v * (1f - f * s);
        float t = v * (1f - (1f - f) * s);
        return sector switch
        {
            0 => new ColorF(v, t, p, a),
            1 => new ColorF(q, v, p, a),
            2 => new ColorF(p, v, t, a),
            3 => new ColorF(p, q, v, a),
            4 => new ColorF(t, p, v, a),
            _ => new ColorF(v, p, q, a),
        };
    }
}
