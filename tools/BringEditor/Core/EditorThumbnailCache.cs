using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using BringEditor.ImGuiBackend;
using Hexa.NET.ImGui;
using StbImageSharp;

namespace BringEditor.Core;

public readonly struct EditorThumbnailInfo
{
    public readonly ulong TextureId;
    public readonly int SourceWidth;
    public readonly int SourceHeight;
    public readonly int PreviewWidth;
    public readonly int PreviewHeight;
    public readonly bool Failed;

    public bool IsReady => TextureId != 0UL && !Failed && PreviewWidth > 0 && PreviewHeight > 0;

    public EditorThumbnailInfo(ulong textureId, int sourceWidth, int sourceHeight, int previewWidth, int previewHeight, bool failed)
    {
        TextureId = textureId;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        PreviewWidth = previewWidth;
        PreviewHeight = previewHeight;
        Failed = failed;
    }
}

/// <summary>
/// Lazy, frame-budgeted LRU GPU thumbnail and full-sprite preview cache for 2D assets (<c>.png</c>/<c>.jpg</c>).
/// Keeps VRAM bounded (~4 MB max for 128 thumbnails) and avoids frame hitches by decoding at most a few visible images per frame.
/// </summary>
public sealed class EditorThumbnailCache
{
    public const int DefaultMaxThumbnails = 128;
    public const int DefaultThumbMaxDim = 96;
    public const int DefaultPreviewMaxDim = 1024;
    public const int DefaultUploadsPerFrame = 3;
    private const long MaxImageFileBytes = 64L * 1024L * 1024L;
    private const int MaxImageDimension = 16384;
    private const long MaxImagePixels = 64_000_000L;

    private struct CacheEntry
    {
        public EditorThumbnailInfo Info;
        public long LastUsedFrame;
        public long FileLength;
        public long LastWriteUtcTicks;
    }

    private readonly Dictionary<string, CacheEntry> _thumbnails = new(
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private readonly List<ulong> _pendingReleaseIds = new(16);
    private readonly List<string> _staleKeysScratch = new(16);

    private long _frameCounter;
    private int _uploadsThisFrame;
    private int _maxUploadsPerFrame = DefaultUploadsPerFrame;

    // Dedicated full-resolution preview slot for the 9-Slice & Pivot Editor
    private string? _fullPreviewPath;
    private long _fullPreviewFileLength = -1L;
    private long _fullPreviewLastWriteTicks = -1L;
    private EditorThumbnailInfo _fullPreviewInfo;

    public int CachedCount => _thumbnails.Count;

    public int MaxThumbnails { get; set; } = DefaultMaxThumbnails;

    public int MaxUploadsPerFrame
    {
        get => _maxUploadsPerFrame;
        set => _maxUploadsPerFrame = Math.Clamp(value, 1, 64);
    }

    /// <summary>
    /// Must be called once per frame before any UI panel draws thumbnails so deferred releases never touch the active command buffer.
    /// </summary>
    public void BeginFrame(ImGuiSdl3GpuRenderer renderer)
    {
        _frameCounter++;
        _uploadsThisFrame = 0;

        if (_pendingReleaseIds.Count > 0)
        {
            for (int i = 0; i < _pendingReleaseIds.Count; i++)
            {
                renderer.ReleaseOwnedTexture(_pendingReleaseIds[i]);
            }

            _pendingReleaseIds.Clear();
        }
    }

    public bool TryGetThumbnail(string fullPath, ImGuiSdl3GpuRenderer renderer, out EditorThumbnailInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(fullPath) || !renderer.IsInitialized)
        {
            return false;
        }

        string key = NormalizeCacheKey(fullPath);
        if (_thumbnails.TryGetValue(key, out CacheEntry existing))
        {
            existing.LastUsedFrame = _frameCounter;
            _thumbnails[key] = existing;
            info = existing.Info;
            return info.IsReady;
        }

        if (_uploadsThisFrame >= _maxUploadsPerFrame)
        {
            return false;
        }

        _uploadsThisFrame++;
        TryGetFileStamp(key, out long fileLen, out long writeTicks);
        EditorThumbnailInfo loaded = DecodeAndUpload(key, renderer, DefaultThumbMaxDim);
        EvictIfNeeded();
        _thumbnails[key] = new CacheEntry
        {
            Info = loaded,
            LastUsedFrame = _frameCounter,
            FileLength = fileLen,
            LastWriteUtcTicks = writeTicks,
        };

        info = loaded;
        return info.IsReady;
    }

    public bool TryGetFullPreview(string fullPath, ImGuiSdl3GpuRenderer renderer, out EditorThumbnailInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(fullPath) || !renderer.IsInitialized)
        {
            return false;
        }

        string key = NormalizeCacheKey(fullPath);
        StringComparison cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (_fullPreviewPath != null && string.Equals(_fullPreviewPath, key, cmp))
        {
            info = _fullPreviewInfo;
            return info.IsReady;
        }

        if (_fullPreviewInfo.TextureId != 0UL)
        {
            _pendingReleaseIds.Add(_fullPreviewInfo.TextureId);
            _fullPreviewInfo = default;
        }

        TryGetFileStamp(key, out long fileLen, out long writeTicks);
        _fullPreviewPath = key;
        _fullPreviewFileLength = fileLen;
        _fullPreviewLastWriteTicks = writeTicks;
        _fullPreviewInfo = DecodeAndUpload(key, renderer, DefaultPreviewMaxDim);
        info = _fullPreviewInfo;
        return info.IsReady;
    }

    public void InvalidatePath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        string key = NormalizeCacheKey(fullPath);
        if (_thumbnails.Remove(key, out CacheEntry entry) && entry.Info.TextureId != 0UL)
        {
            _pendingReleaseIds.Add(entry.Info.TextureId);
        }

        StringComparison cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (_fullPreviewPath != null && string.Equals(_fullPreviewPath, key, cmp))
        {
            if (_fullPreviewInfo.TextureId != 0UL)
            {
                _pendingReleaseIds.Add(_fullPreviewInfo.TextureId);
            }

            _fullPreviewPath = null;
            _fullPreviewFileLength = -1L;
            _fullPreviewLastWriteTicks = -1L;
            _fullPreviewInfo = default;
        }
    }

    /// <summary>
    /// Event-driven stale check (called on window focus regain or pack completion — never per-frame).
    /// Invalidates cached thumbnails and the full preview only when their backing file length or timestamp changed
    /// (or the file disappeared / previously failed to decode), queuing freed GPU textures for deferred release.
    /// </summary>
    public int InvalidateStaleEntries()
    {
        int invalidated = 0;

        if (_thumbnails.Count > 0)
        {
            _staleKeysScratch.Clear();
            foreach (KeyValuePair<string, CacheEntry> kvp in _thumbnails)
            {
                bool exists = TryGetFileStamp(kvp.Key, out long curLen, out long curTicks);
                bool stale = !exists ||
                             curLen != kvp.Value.FileLength ||
                             curTicks != kvp.Value.LastWriteUtcTicks ||
                             (kvp.Value.Info.Failed && exists);
                if (stale)
                {
                    _staleKeysScratch.Add(kvp.Key);
                }
            }

            for (int i = 0; i < _staleKeysScratch.Count; i++)
            {
                string key = _staleKeysScratch[i];
                if (_thumbnails.Remove(key, out CacheEntry removed))
                {
                    if (removed.Info.TextureId != 0UL)
                    {
                        _pendingReleaseIds.Add(removed.Info.TextureId);
                    }

                    invalidated++;
                }
            }

            _staleKeysScratch.Clear();
        }

        if (_fullPreviewPath != null)
        {
            bool exists = TryGetFileStamp(_fullPreviewPath, out long curLen, out long curTicks);
            bool stale = !exists ||
                         curLen != _fullPreviewFileLength ||
                         curTicks != _fullPreviewLastWriteTicks ||
                         (_fullPreviewInfo.Failed && exists);
            if (stale)
            {
                if (_fullPreviewInfo.TextureId != 0UL)
                {
                    _pendingReleaseIds.Add(_fullPreviewInfo.TextureId);
                }

                _fullPreviewPath = null;
                _fullPreviewFileLength = -1L;
                _fullPreviewLastWriteTicks = -1L;
                _fullPreviewInfo = default;
                invalidated++;
            }
        }

        return invalidated;
    }

    internal int PendingReleaseCount => _pendingReleaseIds.Count;

    internal bool ContainsThumbnail(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        return _thumbnails.ContainsKey(NormalizeCacheKey(fullPath));
    }

    internal bool HasFullPreviewFor(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || _fullPreviewPath == null)
        {
            return false;
        }

        StringComparison cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(_fullPreviewPath, NormalizeCacheKey(fullPath), cmp);
    }

    internal void SeedThumbnailForTest(string fullPath, ulong textureId, int width, int height, bool failed = false)
    {
        string key = NormalizeCacheKey(fullPath);
        if (_thumbnails.TryGetValue(key, out CacheEntry prev) && prev.Info.TextureId != 0UL)
        {
            _pendingReleaseIds.Add(prev.Info.TextureId);
        }

        TryGetFileStamp(key, out long fileLen, out long writeTicks);
        _thumbnails[key] = new CacheEntry
        {
            Info = new EditorThumbnailInfo(textureId, width, height, width, height, failed: failed),
            LastUsedFrame = _frameCounter,
            FileLength = fileLen,
            LastWriteUtcTicks = writeTicks,
        };
    }

    internal void SeedFullPreviewForTest(string fullPath, ulong textureId, int width, int height, bool failed = false)
    {
        string key = NormalizeCacheKey(fullPath);
        if (_fullPreviewInfo.TextureId != 0UL)
        {
            _pendingReleaseIds.Add(_fullPreviewInfo.TextureId);
        }

        TryGetFileStamp(key, out long fileLen, out long writeTicks);
        _fullPreviewPath = key;
        _fullPreviewFileLength = fileLen;
        _fullPreviewLastWriteTicks = writeTicks;
        _fullPreviewInfo = new EditorThumbnailInfo(textureId, width, height, width, height, failed: failed);
    }

    public void InvalidateAll()
    {
        foreach (KeyValuePair<string, CacheEntry> kvp in _thumbnails)
        {
            if (kvp.Value.Info.TextureId != 0UL)
            {
                _pendingReleaseIds.Add(kvp.Value.Info.TextureId);
            }
        }

        _thumbnails.Clear();
        if (_fullPreviewInfo.TextureId != 0UL)
        {
            _pendingReleaseIds.Add(_fullPreviewInfo.TextureId);
        }

        _fullPreviewPath = null;
        _fullPreviewFileLength = -1L;
        _fullPreviewLastWriteTicks = -1L;
        _fullPreviewInfo = default;
    }

    public void Dispose(ImGuiSdl3GpuRenderer renderer)
    {
        InvalidateAll();
        for (int i = 0; i < _pendingReleaseIds.Count; i++)
        {
            renderer.ReleaseOwnedTexture(_pendingReleaseIds[i]);
        }

        _pendingReleaseIds.Clear();
    }

    public static bool IsSupportedImageFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pre-decode header validation guarding against malformed or OOM-inducing image dimensions.
    /// </summary>
    public static bool TryValidateImageHeader(byte[] fileBytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (fileBytes == null || fileBytes.Length == 0)
        {
            return false;
        }

        try
        {
            using var ms = new MemoryStream(fileBytes, writable: false);
            ImageInfo? info = ImageInfo.FromStream(ms);
            if (!info.HasValue)
            {
                return false;
            }

            int w = info.Value.Width;
            int h = info.Value.Height;
            if (w <= 0 || h <= 0 || w > MaxImageDimension || h > MaxImageDimension || (long)w * h > MaxImagePixels)
            {
                return false;
            }

            width = w;
            height = h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Aspect-preserving box-filter RGBA downscale used for crisp, non-aliased thumbnails and capped sprite previews.
    /// </summary>
    public static byte[] DownscaleRgbaBox(
        ReadOnlySpan<byte> src,
        int srcW,
        int srcH,
        int maxDim,
        out int dstW,
        out int dstH)
    {
        if (srcW <= 0 || srcH <= 0 || maxDim <= 0)
        {
            dstW = 0;
            dstH = 0;
            return Array.Empty<byte>();
        }

        long expectedSrcBytes = (long)srcW * srcH * 4L;
        if (expectedSrcBytes <= 0L || expectedSrcBytes > src.Length)
        {
            dstW = 0;
            dstH = 0;
            return Array.Empty<byte>();
        }

        if (srcW <= maxDim && srcH <= maxDim)
        {
            dstW = srcW;
            dstH = srcH;
            byte[] copy = new byte[(int)expectedSrcBytes];
            src.Slice(0, copy.Length).CopyTo(copy);
            return copy;
        }

        if (srcW >= srcH)
        {
            dstW = maxDim;
            dstH = Math.Max(1, (int)MathF.Round((float)srcH * maxDim / srcW));
        }
        else
        {
            dstH = maxDim;
            dstW = Math.Max(1, (int)MathF.Round((float)srcW * maxDim / srcH));
        }

        long expectedDstBytes = (long)dstW * dstH * 4L;
        if (expectedDstBytes <= 0L || expectedDstBytes > Array.MaxLength)
        {
            dstW = 0;
            dstH = 0;
            return Array.Empty<byte>();
        }

        byte[] dst = new byte[(int)expectedDstBytes];
        float scaleX = (float)srcW / dstW;
        float scaleY = (float)srcH / dstH;

        for (int y = 0; y < dstH; y++)
        {
            int sy0 = Math.Clamp((int)MathF.Floor(y * scaleY), 0, srcH - 1);
            int sy1 = Math.Clamp((int)MathF.Ceiling((y + 1) * scaleY), sy0 + 1, srcH);

            for (int x = 0; x < dstW; x++)
            {
                int sx0 = Math.Clamp((int)MathF.Floor(x * scaleX), 0, srcW - 1);
                int sx1 = Math.Clamp((int)MathF.Ceiling((x + 1) * scaleX), sx0 + 1, srcW);

                long sumR = 0;
                long sumG = 0;
                long sumB = 0;
                long sumA = 0;
                long count = 0;

                for (int sy = sy0; sy < sy1; sy++)
                {
                    long rowBase = (long)sy * srcW * 4L;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        int o = (int)(rowBase + (long)sx * 4L);
                        sumR += src[o + 0];
                        sumG += src[o + 1];
                        sumB += src[o + 2];
                        sumA += src[o + 3];
                        count++;
                    }
                }

                int dstOff = (int)(((long)y * dstW + x) * 4L);
                if (count > 0)
                {
                    dst[dstOff + 0] = (byte)(sumR / count);
                    dst[dstOff + 1] = (byte)(sumG / count);
                    dst[dstOff + 2] = (byte)(sumB / count);
                    dst[dstOff + 3] = (byte)(sumA / count);
                }
            }
        }

        return dst;
    }

    /// <summary>
    /// Draws a subtle dark studio alpha-transparency checkerboard inside <paramref name="min"/>..<paramref name="max"/>.
    /// </summary>
    public static void DrawCheckerboard(ImDrawListPtr draw, Vector2 min, Vector2 max, float cellSize = 8f)
    {
        uint colA = ImGuiFieldHelpers.PackRgba(26, 29, 36, 255);
        uint colB = ImGuiFieldHelpers.PackRgba(38, 42, 52, 255);
        draw.AddRectFilled(min, max, colA);

        float w = max.X - min.X;
        float h = max.Y - min.Y;
        if (w <= 1f || h <= 1f || cellSize < 2f)
        {
            return;
        }

        draw.PushClipRect(min, max, true);
        int cols = (int)MathF.Ceiling(w / cellSize);
        int rows = (int)MathF.Ceiling(h / cellSize);
        for (int r = 0; r < rows; r++)
        {
            float y0 = min.Y + r * cellSize;
            float y1 = MathF.Min(max.Y, y0 + cellSize);
            for (int c = (r & 1); c < cols; c += 2)
            {
                float x0 = min.X + c * cellSize;
                float x1 = MathF.Min(max.X, x0 + cellSize);
                draw.AddRectFilled(new Vector2(x0, y0), new Vector2(x1, y1), colB);
            }
        }

        draw.PopClipRect();
    }

    /// <summary>
    /// Computes an aspect-ratio-preserving centered fit rectangle inside <paramref name="boxMin"/>..<paramref name="boxMax"/>.
    /// </summary>
    public static void ComputeFitRect(Vector2 boxMin, Vector2 boxMax, int imgW, int imgH, out Vector2 fitMin, out Vector2 fitMax)
    {
        float availW = MathF.Max(1f, boxMax.X - boxMin.X);
        float availH = MathF.Max(1f, boxMax.Y - boxMin.Y);
        if (imgW <= 0 || imgH <= 0)
        {
            fitMin = boxMin;
            fitMax = boxMax;
            return;
        }

        float scale = MathF.Min(availW / imgW, availH / imgH);
        float drawW = MathF.Max(1f, imgW * scale);
        float drawH = MathF.Max(1f, imgH * scale);
        fitMin = new Vector2(boxMin.X + (availW - drawW) * 0.5f, boxMin.Y + (availH - drawH) * 0.5f);
        fitMax = new Vector2(fitMin.X + drawW, fitMin.Y + drawH);
    }

    private static string NormalizeCacheKey(string fullPath)
    {
        try
        {
            string osPath = !OperatingSystem.IsWindows() && fullPath.IndexOf('\\') >= 0
                ? fullPath.Replace('\\', '/')
                : fullPath;
            return Path.GetFullPath(osPath);
        }
        catch
        {
            return fullPath;
        }
    }

    private static bool TryGetFileStamp(string path, out long length, out long lastWriteUtcTicks)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                length = -1L;
                lastWriteUtcTicks = -1L;
                return false;
            }

            length = fi.Length;
            lastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch
        {
            length = -1L;
            lastWriteUtcTicks = -1L;
            return false;
        }
    }

    private static EditorThumbnailInfo DecodeAndUpload(string fullPath, ImGuiSdl3GpuRenderer renderer, int maxDim)
    {
        try
        {
            if (!File.Exists(fullPath))
            {
                return new EditorThumbnailInfo(0UL, 0, 0, 0, 0, failed: true);
            }

            long len = new FileInfo(fullPath).Length;
            if (len <= 0L || len > MaxImageFileBytes)
            {
                return new EditorThumbnailInfo(0UL, 0, 0, 0, 0, failed: true);
            }

            byte[] fileBytes = File.ReadAllBytes(fullPath);
            if (!TryValidateImageHeader(fileBytes, out _, out _))
            {
                return new EditorThumbnailInfo(0UL, 0, 0, 0, 0, failed: true);
            }

            ImageResult img = ImageResult.FromMemory(fileBytes, ColorComponents.RedGreenBlueAlpha);
            long expectedBytes = img != null && img.Width > 0 && img.Height > 0
                ? (long)img.Width * img.Height * 4L
                : -1L;
            if (img == null ||
                img.Width <= 0 ||
                img.Height <= 0 ||
                img.Width > MaxImageDimension ||
                img.Height > MaxImageDimension ||
                (long)img.Width * img.Height > MaxImagePixels ||
                img.Data == null ||
                expectedBytes <= 0L ||
                img.Data.Length < expectedBytes)
            {
                return new EditorThumbnailInfo(0UL, 0, 0, 0, 0, failed: true);
            }

            byte[] resized = DownscaleRgbaBox(img.Data, img.Width, img.Height, maxDim, out int pw, out int ph);
            if (resized.Length == 0 || pw <= 0 || ph <= 0)
            {
                return new EditorThumbnailInfo(0UL, img.Width, img.Height, 0, 0, failed: true);
            }

            ulong texId = renderer.UploadOwnedRgbaTexture(resized, pw, ph);
            if (texId == 0UL)
            {
                return new EditorThumbnailInfo(0UL, img.Width, img.Height, 0, 0, failed: true);
            }

            return new EditorThumbnailInfo(texId, img.Width, img.Height, pw, ph, failed: false);
        }
        catch
        {
            return new EditorThumbnailInfo(0UL, 0, 0, 0, 0, failed: true);
        }
    }

    private void EvictIfNeeded()
    {
        int cap = Math.Max(16, MaxThumbnails);
        while (_thumbnails.Count >= cap)
        {
            string? oldestKey = null;
            long oldestFrame = long.MaxValue;
            foreach (KeyValuePair<string, CacheEntry> kvp in _thumbnails)
            {
                if (kvp.Value.LastUsedFrame < oldestFrame)
                {
                    oldestFrame = kvp.Value.LastUsedFrame;
                    oldestKey = kvp.Key;
                }
            }

            if (oldestKey == null)
            {
                break;
            }

            if (_thumbnails.Remove(oldestKey, out CacheEntry evicted) && evicted.Info.TextureId != 0UL)
            {
                _pendingReleaseIds.Add(evicted.Info.TextureId);
            }
        }
    }
}
