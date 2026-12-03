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
/// Pure CPU, zero-GC Unicode/UTF-8 SDF text layout, rich-text markup parser, and per-character animation engine.
/// Works headlessly (for tests and UI measurement) and writes directly into a FrameArena NativeList&lt;GlyphGpuInstance&gt;.
/// </summary>
public static unsafe class TextLayoutSystem
{
    private const int RichStackCap = 16;

    private struct LaidChar
    {
        public GlyphMetrics Glyph;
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
    /// Measures UTF-8 text bounding size, line count, and logical character count with 0 GC allocations.
    /// Supports word wrapping, kerning, rich-text tag stripping, inline &lt;scale=...&gt;, and Unicode glyphs.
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
        if (utf8.IsEmpty || fontScale <= 1e-6f || font.LineHeight <= 0f)
        {
            return default;
        }

        float* scaleStack = stackalloc float[RichStackCap];
        ColorF* colorStack = stackalloc ColorF[RichStackCap];
        ColorF* outlineStack = stackalloc ColorF[RichStackCap];
        float* glowStack = stackalloc float[RichStackCap];
        RichParseState rich = default;

        float lineHeight = font.LineHeight * lineSpacing;
        float maxLocalWidth = maxWidth > 0f ? (maxWidth / fontScale) : float.MaxValue;

        float penX = 0f;
        float maxLineW = 0f;
        float lastSpacePenX = 0f;
        float wordWidthAfterSpace = 0f;
        bool hasSpaceOnLine = false;
        bool hasWordAfterSpace = false;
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
                hasSpaceOnLine = false;
                hasWordAfterSpace = false;
                wordWidthAfterSpace = 0f;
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
                hasSpaceOnLine = false;
                hasWordAfterSpace = false;
                wordWidthAfterSpace = 0f;
            }

            float curScale = rich.ScaleTop > 0 ? scaleStack[rich.ScaleTop - 1] : 1f;
            GlyphMetrics gm = ResolveGlyph(in font, mutableFont, assets, cp, log);
            float kern = prevCodepoint >= 0 ? SdfFontLoader.GetKerning(in font, prevCodepoint, cp) * curScale : 0f;
            float adv = gm.Advance * curScale;

            if (penX + kern + adv > maxLocalWidth && penX > 0f)
            {
                if (cp == ' ')
                {
                    pendingSoftWrap = true;
                    prevCodepoint = -1;
                    hasSpaceOnLine = false;
                    hasWordAfterSpace = false;
                    wordWidthAfterSpace = 0f;
                    continue;
                }

                if (hasSpaceOnLine)
                {
                    if (lastSpacePenX > maxLineW)
                    {
                        maxLineW = lastSpacePenX;
                    }

                    lineCount++;
                    if (hasWordAfterSpace)
                    {
                        penX = wordWidthAfterSpace;
                    }
                    else
                    {
                        penX = 0f;
                        prevCodepoint = -1;
                        kern = 0f;
                    }

                    hasSpaceOnLine = false;
                    hasWordAfterSpace = false;
                    wordWidthAfterSpace = 0f;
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
                    hasSpaceOnLine = false;
                    hasWordAfterSpace = false;
                    wordWidthAfterSpace = 0f;
                    kern = 0f;
                }
            }

            penX += kern;
            if (cp == ' ')
            {
                hasSpaceOnLine = true;
                hasWordAfterSpace = false;
                lastSpacePenX = penX;
                wordWidthAfterSpace = 0f;
                penX += adv + letterSpacing * curScale;
            }
            else
            {
                float step = adv + letterSpacing * curScale;
                penX += step;
                if (hasSpaceOnLine)
                {
                    if (hasWordAfterSpace)
                    {
                        wordWidthAfterSpace += kern + step;
                    }
                    else
                    {
                        wordWidthAfterSpace = step;
                        hasWordAfterSpace = true;
                    }
                }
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
        if (td.Visible == 0 || utf8.IsEmpty || td.TypewriterProgress <= 0f)
        {
            return 0;
        }

        int totalBytes = utf8.Length;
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

            int maxChars = totalBytes;
            int maxLines;
            if (td.MaxWidth <= 0f)
            {
                int newlineLines = utf8.Count((byte)'\n') + 1;
                maxLines = newlineLines;
                if ((ulong)maxChars * perCharBytes + (ulong)maxLines * perLineBytes > usable)
                {
                    if ((ulong)maxLines * perLineBytes >= usable)
                    {
                        ulong worstPerChar = perCharBytes + perLineBytes;
                        ulong fitChars = usable > perLineBytes ? (usable - perLineBytes) / worstPerChar : 0UL;
                        if (fitChars < (ulong)maxChars)
                        {
                            maxChars = (int)fitChars;
                        }

                        maxLines = maxChars + 1;
                    }
                    else
                    {
                        ulong remForChars = usable - (ulong)maxLines * perLineBytes;
                        ulong fitChars = remForChars / perCharBytes;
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
                if ((ulong)maxChars * worstPerChar + perLineBytes > usable)
                {
                    ulong fitChars = usable > perLineBytes ? (usable - perLineBytes) / worstPerChar : 0UL;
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

            LaidChar* laid = scratchArena.AllocUninitialized<LaidChar>(maxChars, 16);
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
            float lineHeight = font.LineHeight * td.LineSpacing;
            float maxLocalWidth = td.MaxWidth > 0f && td.FontScale > 1e-5f ? (td.MaxWidth / td.FontScale) : float.MaxValue;

            lineStarts[0] = 0;
            int prevCodepoint = -1;
            int lastSpaceLaidIdx = -1;
            float lastSpacePenX = 0f;
            bool pendingSoftWrap = false;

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
                    lastSpaceLaidIdx = -1;
                    continue;
                }

                if (pendingSoftWrap)
                {
                    if (cp == ' ')
                    {
                        continue;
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
                    lastSpaceLaidIdx = -1;
                }

                float curScale = rich.ScaleTop > 0 ? scaleStack[rich.ScaleTop - 1] : 1f;
                GlyphMetrics gm = ResolveGlyph(in font, mutableFont, assets, cp, log);
                float kern = prevCodepoint >= 0 ? SdfFontLoader.GetKerning(in font, prevCodepoint, cp) * curScale : 0f;
                float adv = gm.Advance * curScale;

                if (penX + kern + adv > maxLocalWidth && penX > 0f && lineCount + 1 < maxLines)
                {
                    if (cp == ' ')
                    {
                        pendingSoftWrap = true;
                        prevCodepoint = -1;
                        lastSpaceLaidIdx = -1;
                        continue;
                    }

                    if (lastSpaceLaidIdx >= lineStarts[lineCount] && lastSpaceLaidIdx < laidCount)
                    {
                        lineEnds[lineCount] = lastSpaceLaidIdx;
                        lineWidths[lineCount] = lastSpacePenX;
                        lineCount++;

                        int nextStart = lastSpaceLaidIdx + 1;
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

                        lastSpaceLaidIdx = -1;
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
                        lastSpaceLaidIdx = -1;
                        kern = 0f;
                    }
                }

                penX += kern;
                if (cp == ' ')
                {
                    lastSpaceLaidIdx = laidCount;
                    lastSpacePenX = penX;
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

                penX += adv + td.LetterSpacing * curScale;
                prevCodepoint = cp;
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

            if (lineCount < maxLines)
            {
                lineEnds[lineCount] = laidCount;
                lineWidths[lineCount] = penX;
                lineCount++;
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

                float baseScale = td.FontScale * lc.RichScale;
                float gx = (lc.X + gm.BearingX * lc.RichScale) * td.FontScale + dx;
                float gy = (lc.Y + (gm.BearingY - gm.Height) * lc.RichScale) * td.FontScale + dy;
                float gw = gm.Width * td.FontScale * scaleMul;
                float gh = gm.Height * td.FontScale * scaleMul;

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
