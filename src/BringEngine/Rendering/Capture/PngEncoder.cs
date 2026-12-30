using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using BringEngine.Core.Memory;
using BringEngine.Networking;

namespace BringEngine.Rendering.Capture;

/// <summary>
/// Unmanaged descriptor for a single RGBA8 frame placed into a timestamped contact sheet PNG.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ContactSheetFrame
{
    public byte* Pixels;
    public int Width;
    public int Height;
    public int FrameIndex;
    public double TimestampSeconds;
    public FixedString64 Label;
}

/// <summary>
/// Zero-dependency pure-C# PNG encoder (RFC 2083) using .NET BCL <see cref="ZLibStream"/> and
/// <see cref="NetHash.Crc32"/> with per-scanline adaptive None/Sub filtering and atomic disk writes.
/// Zero OOP, zero external NuGet dependencies.
/// </summary>
public static unsafe class PngEncoder
{
    public const int MaxImageExtent = 16384;

    private static readonly byte[] s_pngSignature =
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
    };

    private static readonly byte[] s_typeIhdr = { (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
    private static readonly byte[] s_typeIdat = { (byte)'I', (byte)'D', (byte)'A', (byte)'T' };
    private static readonly byte[] s_typeIend = { (byte)'I', (byte)'E', (byte)'N', (byte)'D' };

    private static long s_tempWriteSeq;

    /// <summary>
    /// Encodes an RGBA8 image into a valid PNG byte array.
    /// Returns an empty array if dimensions or buffer bounds are invalid.
    /// </summary>
    public static byte[] EncodeRgba(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int strideBytes = 0,
        bool flipVertical = false,
        CompressionLevel compression = CompressionLevel.Fastest)
    {
        if (!ValidateDimensions(width, height, strideBytes, out int actualStride, out long minBytes) || rgba.Length < minBytes)
        {
            return Array.Empty<byte>();
        }

        int initialCap = (int)Math.Clamp((long)width * height, 256L, 4L * 1024 * 1024);
        using var ms = new MemoryStream(initialCap);
        if (!WriteRgbaToStream(rgba, width, height, ms, actualStride, flipVertical, compression))
        {
            return Array.Empty<byte>();
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Encodes a native RGBA8 pixel buffer into a PNG stream.
    /// </summary>
    public static bool WriteRgbaToStream(
        byte* rgbaPtr,
        int width,
        int height,
        Stream output,
        int strideBytes = 0,
        bool flipVertical = false,
        CompressionLevel compression = CompressionLevel.Fastest)
    {
        if (rgbaPtr == null || output == null || !ValidateDimensions(width, height, strideBytes, out int actualStride, out long minBytes))
        {
            return false;
        }

        if (minBytes > int.MaxValue)
        {
            return false;
        }

        return WriteRgbaToStream(new ReadOnlySpan<byte>(rgbaPtr, (int)minBytes), width, height, output, actualStride, flipVertical, compression);
    }

    /// <summary>
    /// Encodes an RGBA8 pixel span into a PNG stream using adaptive None/Sub row filtering and zlib deflate.
    /// </summary>
    public static bool WriteRgbaToStream(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        Stream output,
        int strideBytes = 0,
        bool flipVertical = false,
        CompressionLevel compression = CompressionLevel.Fastest)
    {
        if (output == null || !ValidateDimensions(width, height, strideBytes, out int actualStride, out long minBytes))
        {
            return false;
        }

        if (rgba.Length < minBytes)
        {
            return false;
        }

        int rowBytes = width * 4;
        int filteredRowBytes = rowBytes + 1;
        nuint scratchBytes = (nuint)(filteredRowBytes * 2);
        byte* scratch = (byte*)NativeMemoryTracker.AlignedAlloc(scratchBytes, 64);

        try
        {
            byte* noneRow = scratch;
            byte* subRow = scratch + filteredRowBytes;

            // 1. PNG file signature
            output.Write(s_pngSignature, 0, s_pngSignature.Length);

            // 2. IHDR chunk (13 bytes: W, H, bitDepth=8, colorType=6 RGBA, comp=0, filter=0, interlace=0)
            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(0, 4), (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
            ihdr[8] = 8;
            ihdr[9] = 6;
            ihdr[10] = 0;
            ihdr[11] = 0;
            ihdr[12] = 0;
            WriteChunk(output, s_typeIhdr, ihdr);

            // 3. Compress filtered scanlines into RFC 1950 zlib stream for IDAT
            int initialIdatCap = Math.Clamp((rowBytes * height) / 3, 256, 4 * 1024 * 1024);
            using var idatBuffer = new MemoryStream(initialIdatCap);
            using (var zlib = new ZLibStream(idatBuffer, compression, leaveOpen: true))
            {
                noneRow[0] = 0;
                subRow[0] = 1;

                for (int y = 0; y < height; y++)
                {
                    int srcY = flipVertical ? (height - 1 - y) : y;
                    ReadOnlySpan<byte> srcRow = rgba.Slice(srcY * actualStride, rowBytes);

                    long scoreNone = 0;
                    long scoreSub = 0;

                    for (int x = 0; x < rowBytes; x++)
                    {
                        byte cur = srcRow[x];
                        noneRow[1 + x] = cur;
                        int signedNone = (sbyte)cur;
                        scoreNone += signedNone < 0 ? -signedNone : signedNone;

                        byte left = x >= 4 ? srcRow[x - 4] : (byte)0;
                        byte sub = unchecked((byte)(cur - left));
                        subRow[1 + x] = sub;
                        int signedSub = (sbyte)sub;
                        scoreSub += signedSub < 0 ? -signedSub : signedSub;
                    }

                    byte* chosen = scoreSub < scoreNone ? subRow : noneRow;
                    zlib.Write(new ReadOnlySpan<byte>(chosen, filteredRowBytes));
                }
            }

            // 4. IDAT chunk
            ReadOnlySpan<byte> idatSpan = idatBuffer.TryGetBuffer(out ArraySegment<byte> seg)
                ? seg.AsSpan()
                : idatBuffer.ToArray();
            WriteChunk(output, s_typeIdat, idatSpan);

            // 5. IEND chunk
            WriteChunk(output, s_typeIend, ReadOnlySpan<byte>.Empty);
            output.Flush();
            return true;
        }
        finally
        {
            NativeMemoryTracker.AlignedFree(scratch, scratchBytes);
        }
    }

    /// <summary>
    /// Encodes a native RGBA8 pixel buffer to a PNG file atomically (creates parent directories,
    /// writes a temporary sibling file, and moves it into place).
    /// </summary>
    public static bool WriteRgbaToFile(
        byte* rgbaPtr,
        int width,
        int height,
        string filePath,
        int strideBytes = 0,
        bool flipVertical = false,
        CompressionLevel compression = CompressionLevel.Fastest)
    {
        if (rgbaPtr == null || string.IsNullOrWhiteSpace(filePath) ||
            !ValidateDimensions(width, height, strideBytes, out int actualStride, out long minBytes) ||
            minBytes > int.MaxValue)
        {
            return false;
        }

        return WriteRgbaToFile(new ReadOnlySpan<byte>(rgbaPtr, (int)minBytes), width, height, filePath, actualStride, flipVertical, compression);
    }

    /// <summary>
    /// Encodes an RGBA8 span to a PNG file atomically (creates parent directories, writes to temp file, then moves).
    /// </summary>
    public static bool WriteRgbaToFile(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        string filePath,
        int strideBytes = 0,
        bool flipVertical = false,
        CompressionLevel compression = CompressionLevel.Fastest)
    {
        if (string.IsNullOrWhiteSpace(filePath) ||
            !ValidateDimensions(width, height, strideBytes, out int actualStride, out long minBytes) ||
            rgba.Length < minBytes)
        {
            return false;
        }

        string fullPath = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        long seq = Interlocked.Increment(ref s_tempWriteSeq);
        string tmpPath = $"{fullPath}.tmp.{Environment.ProcessId}.{seq}";
        try
        {
            bool encoded;
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                encoded = WriteRgbaToStream(rgba, width, height, fs, actualStride, flipVertical, compression);
            }

            if (!encoded)
            {
                TryDeleteQuietly(tmpPath);
                return false;
            }

            File.Move(tmpPath, fullPath, overwrite: true);
            return true;
        }
        catch
        {
            TryDeleteQuietly(tmpPath);
            return false;
        }
    }

    /// <summary>
    /// Validates PNG signature, IHDR chunk structure, and IHDR CRC32, returning image dimensions and pixel format metadata.
    /// </summary>
    public static bool TryReadPngHeader(
        ReadOnlySpan<byte> pngBytes,
        out int width,
        out int height,
        out byte bitDepth,
        out byte colorType)
    {
        width = 0;
        height = 0;
        bitDepth = 0;
        colorType = 0;

        // Minimum valid PNG: 8B sig + 25B IHDR + 12B IEND = 45 bytes
        if (pngBytes.Length < 45)
        {
            return false;
        }

        for (int i = 0; i < s_pngSignature.Length; i++)
        {
            if (pngBytes[i] != s_pngSignature[i])
            {
                return false;
            }
        }

        uint ihdrLen = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(8, 4));
        if (ihdrLen != 13u)
        {
            return false;
        }

        if (pngBytes[12] != (byte)'I' || pngBytes[13] != (byte)'H' || pngBytes[14] != (byte)'D' || pngBytes[15] != (byte)'R')
        {
            return false;
        }

        uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(29, 4));
        uint actualCrc = NetHash.Crc32(pngBytes.Slice(12, 17));
        if (expectedCrc != actualCrc)
        {
            return false;
        }

        uint w = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(16, 4));
        uint h = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.Slice(20, 4));
        if (w == 0u || h == 0u || w > (uint)MaxImageExtent || h > (uint)MaxImageExtent)
        {
            return false;
        }

        width = (int)w;
        height = (int)h;
        bitDepth = pngBytes[24];
        colorType = pngBytes[25];
        return true;
    }

    private static bool ValidateDimensions(int width, int height, int strideBytes, out int actualStride, out long minBytes)
    {
        actualStride = 0;
        minBytes = 0;

        if (width <= 0 || height <= 0 || width > MaxImageExtent || height > MaxImageExtent)
        {
            return false;
        }

        long rowBytes = (long)width * 4L;
        long stride = strideBytes == 0 ? rowBytes : strideBytes;
        if (stride < rowBytes || stride > int.MaxValue)
        {
            return false;
        }

        long total = stride * (long)(height - 1) + rowBytes;
        if (total <= 0L)
        {
            return false;
        }

        actualStride = (int)stride;
        minBytes = total;
        return true;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(0, 4), (uint)data.Length);
        chunkType.CopyTo(header.Slice(4, 4));
        output.Write(header);

        if (!data.IsEmpty)
        {
            output.Write(data);
        }

        uint typeCrc = NetHash.Crc32(chunkType);
        uint crc = data.IsEmpty ? typeCrc : NetHash.Crc32(data, typeCrc);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors on temp files
        }
    }
}

/// <summary>
/// Zero-GC native RGBA8 image manipulation utilities for readback swizzling, video resolution scaling,
/// contact-sheet assembly, and crisp embedded 5x7 bitmap labels.
/// </summary>
public static unsafe class RgbaImageOps
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SwizzleBgraToRgba(byte* src, byte* dst, int pixelCount, bool forceOpaqueAlpha)
    {
        if (src == null || dst == null || pixelCount <= 0)
        {
            return;
        }

        if (forceOpaqueAlpha)
        {
            for (int i = 0; i < pixelCount; i++)
            {
                nint o = (nint)i * 4;
                byte b = src[o + 0];
                byte g = src[o + 1];
                byte r = src[o + 2];
                dst[o + 0] = r;
                dst[o + 1] = g;
                dst[o + 2] = b;
                dst[o + 3] = 255;
            }
        }
        else
        {
            for (int i = 0; i < pixelCount; i++)
            {
                nint o = (nint)i * 4;
                byte b = src[o + 0];
                byte g = src[o + 1];
                byte r = src[o + 2];
                byte a = src[o + 3];
                dst[o + 0] = r;
                dst[o + 1] = g;
                dst[o + 2] = b;
                dst[o + 3] = a;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CopyRgba(byte* src, byte* dst, int pixelCount, bool forceOpaqueAlpha)
    {
        if (src == null || dst == null || pixelCount <= 0)
        {
            return;
        }

        if (!forceOpaqueAlpha)
        {
            ulong bytes = (ulong)pixelCount * 4UL;
            Buffer.MemoryCopy(src, dst, bytes, bytes);
            return;
        }

        for (int i = 0; i < pixelCount; i++)
        {
            nint o = (nint)i * 4;
            dst[o + 0] = src[o + 0];
            dst[o + 1] = src[o + 1];
            dst[o + 2] = src[o + 2];
            dst[o + 3] = 255;
        }
    }

    /// <summary>
    /// Resamples an RGBA8 image into a destination buffer using box-averaging for downscales (&gt;= 2x)
    /// and bilinear filtering otherwise. Zero GC allocations.
    /// </summary>
    public static void ResizeRgba(byte* src, int srcW, int srcH, byte* dst, int dstW, int dstH)
    {
        if (src == null || dst == null || srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
        {
            return;
        }

        if (srcW == dstW && srcH == dstH)
        {
            ulong bytes = (ulong)srcW * (ulong)srcH * 4UL;
            Buffer.MemoryCopy(src, dst, bytes, bytes);
            return;
        }

        if (srcW >= dstW * 2 && srcH >= dstH * 2)
        {
            ResizeRgbaBox(src, srcW, srcH, dst, dstW, dstH);
            return;
        }

        ResizeRgbaBilinear(src, srcW, srcH, dst, dstW, dstH);
    }

    private static void ResizeRgbaBox(byte* src, int srcW, int srcH, byte* dst, int dstW, int dstH)
    {
        for (int dy = 0; dy < dstH; dy++)
        {
            int sy0 = (int)((long)dy * srcH / dstH);
            int sy1 = (int)((long)(dy + 1) * srcH / dstH);
            if (sy1 <= sy0)
            {
                sy1 = Math.Min(srcH, sy0 + 1);
            }

            byte* dstRow = dst + ((nint)dy * dstW * 4);
            for (int dx = 0; dx < dstW; dx++)
            {
                int sx0 = (int)((long)dx * srcW / dstW);
                int sx1 = (int)((long)(dx + 1) * srcW / dstW);
                if (sx1 <= sx0)
                {
                    sx1 = Math.Min(srcW, sx0 + 1);
                }

                ulong sumR = 0UL;
                ulong sumG = 0UL;
                ulong sumB = 0UL;
                ulong sumA = 0UL;
                ulong count = 0UL;

                for (int sy = sy0; sy < sy1; sy++)
                {
                    byte* srcRow = src + ((nint)sy * srcW * 4);
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        nint so = (nint)sx * 4;
                        sumR += srcRow[so + 0];
                        sumG += srcRow[so + 1];
                        sumB += srcRow[so + 2];
                        sumA += srcRow[so + 3];
                        count++;
                    }
                }

                nint doff = (nint)dx * 4;
                ulong half = count >> 1;
                dstRow[doff + 0] = (byte)((sumR + half) / count);
                dstRow[doff + 1] = (byte)((sumG + half) / count);
                dstRow[doff + 2] = (byte)((sumB + half) / count);
                dstRow[doff + 3] = (byte)((sumA + half) / count);
            }
        }
    }

    private static void ResizeRgbaBilinear(byte* src, int srcW, int srcH, byte* dst, int dstW, int dstH)
    {
        float scaleX = (float)srcW / dstW;
        float scaleY = (float)srcH / dstH;

        for (int dy = 0; dy < dstH; dy++)
        {
            float fy = (dy + 0.5f) * scaleY - 0.5f;
            int y0 = (int)MathF.Floor(fy);
            float wy = fy - y0;
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            y0 = Math.Clamp(y0, 0, srcH - 1);
            float iwy = 1f - wy;

            byte* row0 = src + ((nint)y0 * srcW * 4);
            byte* row1 = src + ((nint)y1 * srcW * 4);
            byte* dstRow = dst + ((nint)dy * dstW * 4);

            for (int dx = 0; dx < dstW; dx++)
            {
                float fx = (dx + 0.5f) * scaleX - 0.5f;
                int x0 = (int)MathF.Floor(fx);
                float wx = fx - x0;
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                x0 = Math.Clamp(x0, 0, srcW - 1);
                float iwx = 1f - wx;

                float w00 = iwx * iwy;
                float w10 = wx * iwy;
                float w01 = iwx * wy;
                float w11 = wx * wy;

                int o0 = x0 * 4;
                int o1 = x1 * 4;
                int doff = dx * 4;

                for (int c = 0; c < 4; c++)
                {
                    float val = row0[o0 + c] * w00 + row0[o1 + c] * w10 + row1[o0 + c] * w01 + row1[o1 + c] * w11;
                    dstRow[doff + c] = (byte)Math.Clamp((int)(val + 0.5f), 0, 255);
                }
            }
        }
    }

    /// <summary>
    /// Copies an RGBA8 source rectangle into a destination canvas at (<paramref name="dstX"/>, <paramref name="dstY"/>),
    /// resizing cleanly into (<paramref name="dstRectW"/>, <paramref name="dstRectH"/>).
    /// </summary>
    public static void BlitResizedIntoCanvas(
        byte* src,
        int srcW,
        int srcH,
        byte* canvas,
        int canvasW,
        int canvasH,
        int dstX,
        int dstY,
        int dstRectW,
        int dstRectH)
    {
        if (src == null || canvas == null || srcW <= 0 || srcH <= 0 || dstRectW <= 0 || dstRectH <= 0)
        {
            return;
        }

        if (dstX < 0 || dstY < 0 || dstX + dstRectW > canvasW || dstY + dstRectH > canvasH)
        {
            return;
        }

        if (srcW == dstRectW && srcH == dstRectH)
        {
            ulong rowBytes = (ulong)dstRectW * 4UL;
            for (int y = 0; y < dstRectH; y++)
            {
                byte* sRow = src + ((nint)y * srcW * 4);
                byte* dRow = canvas + (((nint)(dstY + y) * canvasW + dstX) * 4);
                Buffer.MemoryCopy(sRow, dRow, rowBytes, rowBytes);
            }

            return;
        }

        nuint tmpBytes = (nuint)((ulong)dstRectW * (ulong)dstRectH * 4UL);
        byte* tmp = (byte*)NativeMemoryTracker.AlignedAlloc(tmpBytes, 64);
        try
        {
            ResizeRgba(src, srcW, srcH, tmp, dstRectW, dstRectH);
            ulong rowBytes = (ulong)dstRectW * 4UL;
            for (int y = 0; y < dstRectH; y++)
            {
                byte* sRow = tmp + ((nint)y * dstRectW * 4);
                byte* dRow = canvas + (((nint)(dstY + y) * canvasW + dstX) * 4);
                Buffer.MemoryCopy(sRow, dRow, rowBytes, rowBytes);
            }
        }
        finally
        {
            NativeMemoryTracker.AlignedFree(tmp, tmpBytes);
        }
    }

    public static void FillRect(byte* canvas, int canvasW, int canvasH, int x, int y, int w, int h, byte r, byte g, byte b, byte a = 255)
    {
        if (canvas == null || canvasW <= 0 || canvasH <= 0 || w <= 0 || h <= 0)
        {
            return;
        }

        int x0 = Math.Clamp(x, 0, canvasW);
        int y0 = Math.Clamp(y, 0, canvasH);
        int x1 = Math.Clamp(x + w, 0, canvasW);
        int y1 = Math.Clamp(y + h, 0, canvasH);

        for (int py = y0; py < y1; py++)
        {
            byte* row = canvas + ((nint)py * canvasW * 4);
            for (int px = x0; px < x1; px++)
            {
                int o = px * 4;
                row[o + 0] = r;
                row[o + 1] = g;
                row[o + 2] = b;
                row[o + 3] = a;
            }
        }
    }

    public static void DrawRectBorder(byte* canvas, int canvasW, int canvasH, int x, int y, int w, int h, int thickness, byte r, byte g, byte b, byte a = 255)
    {
        if (thickness <= 0 || w <= 0 || h <= 0)
        {
            return;
        }

        FillRect(canvas, canvasW, canvasH, x, y, w, thickness, r, g, b, a);
        FillRect(canvas, canvasW, canvasH, x, y + h - thickness, w, thickness, r, g, b, a);
        FillRect(canvas, canvasW, canvasH, x, y, thickness, h, r, g, b, a);
        FillRect(canvas, canvasW, canvasH, x + w - thickness, y, thickness, h, r, g, b, a);
    }

    /// <summary>
    /// Renders crisp 5x7 ASCII pixel text directly onto an RGBA8 canvas (used for contact-sheet timestamps/labels).
    /// Clips cleanly to canvas bounds.
    /// </summary>
    public static void DrawText5x7(
        byte* canvas,
        int canvasW,
        int canvasH,
        int x,
        int y,
        ReadOnlySpan<char> text,
        byte r,
        byte g,
        byte b,
        byte a = 255,
        int scale = 1)
    {
        if (canvas == null || canvasW <= 0 || canvasH <= 0 || text.IsEmpty)
        {
            return;
        }

        int s = Math.Clamp(scale, 1, 8);
        int cursorX = x;
        int advance = 6 * s;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= 'a' && c <= 'z')
            {
                c = (char)(c - 32);
            }

            if (cursorX >= canvasW)
            {
                break;
            }

            if (cursorX + 5 * s > 0 && GetGlyph5x7(c, out ulong rowsPacked))
            {
                for (int gy = 0; gy < 7; gy++)
                {
                    byte rowBits = (byte)((rowsPacked >> (gy * 5)) & 0x1Fu);
                    for (int gx = 0; gx < 5; gx++)
                    {
                        if ((rowBits & (1 << (4 - gx))) == 0)
                        {
                            continue;
                        }

                        FillRect(canvas, canvasW, canvasH, cursorX + gx * s, y + gy * s, s, s, r, g, b, a);
                    }
                }
            }

            cursorX += advance;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pack5x7(byte r0, byte r1, byte r2, byte r3, byte r4, byte r5, byte r6)
        => ((ulong)r0)
         | ((ulong)r1 << 5)
         | ((ulong)r2 << 10)
         | ((ulong)r3 << 15)
         | ((ulong)r4 << 20)
         | ((ulong)r5 << 25)
         | ((ulong)r6 << 30);

    private static bool GetGlyph5x7(char c, out ulong packed)
    {
        switch (c)
        {
            case ' ':
                packed = 0;
                return false;
            case '0':
                packed = Pack5x7(0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E);
                return true;
            case '1':
                packed = Pack5x7(0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E);
                return true;
            case '2':
                packed = Pack5x7(0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F);
                return true;
            case '3':
                packed = Pack5x7(0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E);
                return true;
            case '4':
                packed = Pack5x7(0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02);
                return true;
            case '5':
                packed = Pack5x7(0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E);
                return true;
            case '6':
                packed = Pack5x7(0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E);
                return true;
            case '7':
                packed = Pack5x7(0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08);
                return true;
            case '8':
                packed = Pack5x7(0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E);
                return true;
            case '9':
                packed = Pack5x7(0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C);
                return true;
            case 'A':
                packed = Pack5x7(0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11);
                return true;
            case 'B':
                packed = Pack5x7(0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E);
                return true;
            case 'C':
                packed = Pack5x7(0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E);
                return true;
            case 'D':
                packed = Pack5x7(0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C);
                return true;
            case 'E':
                packed = Pack5x7(0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F);
                return true;
            case 'F':
                packed = Pack5x7(0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10);
                return true;
            case 'G':
                packed = Pack5x7(0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F);
                return true;
            case 'H':
                packed = Pack5x7(0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11);
                return true;
            case 'I':
                packed = Pack5x7(0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E);
                return true;
            case 'J':
                packed = Pack5x7(0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C);
                return true;
            case 'K':
                packed = Pack5x7(0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11);
                return true;
            case 'L':
                packed = Pack5x7(0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F);
                return true;
            case 'M':
                packed = Pack5x7(0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11);
                return true;
            case 'N':
                packed = Pack5x7(0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11);
                return true;
            case 'O':
                packed = Pack5x7(0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E);
                return true;
            case 'P':
                packed = Pack5x7(0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10);
                return true;
            case 'Q':
                packed = Pack5x7(0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D);
                return true;
            case 'R':
                packed = Pack5x7(0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11);
                return true;
            case 'S':
                packed = Pack5x7(0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E);
                return true;
            case 'T':
                packed = Pack5x7(0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04);
                return true;
            case 'U':
                packed = Pack5x7(0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E);
                return true;
            case 'V':
                packed = Pack5x7(0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04);
                return true;
            case 'W':
                packed = Pack5x7(0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11);
                return true;
            case 'X':
                packed = Pack5x7(0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11);
                return true;
            case 'Y':
                packed = Pack5x7(0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04);
                return true;
            case 'Z':
                packed = Pack5x7(0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F);
                return true;
            case '#':
                packed = Pack5x7(0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A);
                return true;
            case '.':
                packed = Pack5x7(0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C);
                return true;
            case ':':
                packed = Pack5x7(0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00);
                return true;
            case '-':
                packed = Pack5x7(0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00);
                return true;
            case '_':
                packed = Pack5x7(0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F);
                return true;
            case '/':
                packed = Pack5x7(0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10);
                return true;
            case '(':
                packed = Pack5x7(0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02);
                return true;
            case ')':
                packed = Pack5x7(0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08);
                return true;
            case '|':
                packed = Pack5x7(0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04);
                return true;
            case '+':
                packed = Pack5x7(0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00);
                return true;
            case '=':
                packed = Pack5x7(0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00);
                return true;
            default:
                packed = Pack5x7(0x0E, 0x11, 0x02, 0x04, 0x04, 0x00, 0x04);
                return true;
        }
    }
}

/// <summary>
/// Builds a clean multi-frame timestamped contact-sheet PNG from captured RGBA8 frames.
/// Used as the built-in zero-dependency visual clip summary when <c>ffmpeg</c> is absent or when explicitly requested.
/// </summary>
public static unsafe class ContactSheetSystem
{
    public const int DefaultColumns = 4;
    public const int DefaultTileWidth = 320;
    public const int DefaultTileHeight = 180;

    /// <summary>
    /// Assembles <paramref name="frames"/> into a bordered, timestamped grid PNG at <paramref name="outputPath"/>.
    /// Zero native leaks, zero external NuGet dependencies.
    /// </summary>
    public static bool WriteContactSheetPng(
        ContactSheetFrame* frames,
        int frameCount,
        string outputPath,
        int columns = DefaultColumns,
        int tileWidth = DefaultTileWidth,
        int tileHeight = DefaultTileHeight,
        ReadOnlySpan<char> headerTitle = default)
    {
        if (frames == null || frameCount <= 0 || string.IsNullOrWhiteSpace(outputPath))
        {
            return false;
        }

        int cols = Math.Clamp(columns, 1, Math.Min(16, frameCount));
        int rows = (frameCount + cols - 1) / cols;
        int tw = Math.Clamp(tileWidth, 32, 1920);
        int th = Math.Clamp(tileHeight, 32, 1080);

        const int OuterPad = 12;
        const int CellGap = 8;
        const int TileHeaderH = 18;
        const int BorderPx = 1;
        int bannerH = headerTitle.IsEmpty ? 0 : 24;

        int cellW = tw + BorderPx * 2;
        int cellH = th + TileHeaderH + BorderPx * 2;
        long canvasW64 = (long)OuterPad * 2 + (long)cols * cellW + (long)(cols - 1) * CellGap;
        long canvasH64 = (long)OuterPad * 2 + bannerH + (long)rows * cellH + (long)(rows - 1) * CellGap;

        if (canvasW64 <= 0 || canvasH64 <= 0 || canvasW64 > PngEncoder.MaxImageExtent || canvasH64 > PngEncoder.MaxImageExtent)
        {
            return false;
        }

        int canvasW = (int)canvasW64;
        int canvasH = (int)canvasH64;
        ulong totalBytes64 = (ulong)canvasW * (ulong)canvasH * 4UL;
        if (totalBytes64 > int.MaxValue)
        {
            return false;
        }

        nuint totalBytes = (nuint)totalBytes64;
        byte* canvas = (byte*)NativeMemoryTracker.AlignedAlloc(totalBytes, 64);
        try
        {
            // Dark slate background (#10141C)
            RgbaImageOps.FillRect(canvas, canvasW, canvasH, 0, 0, canvasW, canvasH, 16, 20, 28, 255);

            if (!headerTitle.IsEmpty)
            {
                RgbaImageOps.FillRect(canvas, canvasW, canvasH, OuterPad, OuterPad, canvasW - OuterPad * 2, 18, 24, 32, 46, 255);
                RgbaImageOps.DrawText5x7(canvas, canvasW, canvasH, OuterPad + 6, OuterPad + 5, headerTitle, 140, 225, 255, 255, 1);
            }

            for (int i = 0; i < frameCount; i++)
            {
                ref readonly ContactSheetFrame f = ref frames[i];
                int col = i % cols;
                int row = i / cols;
                int x = OuterPad + col * (cellW + CellGap);
                int y = OuterPad + bannerH + row * (cellH + CellGap);

                // Tile background & border
                RgbaImageOps.FillRect(canvas, canvasW, canvasH, x, y, cellW, cellH, 26, 33, 46, 255);
                RgbaImageOps.DrawRectBorder(canvas, canvasW, canvasH, x, y, cellW, cellH, BorderPx, 68, 86, 114, 255);

                // Tile header strip
                RgbaImageOps.FillRect(canvas, canvasW, canvasH, x + BorderPx, y + BorderPx, tw, TileHeaderH, 20, 26, 38, 255);

                string labelText = f.Label.Length > 0
                    ? f.Label.ToString()
                    : string.Create(CultureInfo.InvariantCulture, $"#{f.FrameIndex:D4}  {f.TimestampSeconds:F2}S");

                RgbaImageOps.DrawText5x7(canvas, canvasW, canvasH, x + BorderPx + 5, y + BorderPx + 5, labelText.AsSpan(), 225, 236, 248, 255, 1);

                // Blit resampled frame image
                if (f.Pixels != null && f.Width > 0 && f.Height > 0)
                {
                    RgbaImageOps.BlitResizedIntoCanvas(
                        f.Pixels,
                        f.Width,
                        f.Height,
                        canvas,
                        canvasW,
                        canvasH,
                        x + BorderPx,
                        y + BorderPx + TileHeaderH,
                        tw,
                        th);
                }
            }

            return PngEncoder.WriteRgbaToFile(canvas, canvasW, canvasH, outputPath);
        }
        finally
        {
            NativeMemoryTracker.AlignedFree(canvas, totalBytes);
        }
    }
}
