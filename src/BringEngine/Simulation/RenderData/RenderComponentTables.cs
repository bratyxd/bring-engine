using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;

namespace BringEngine.Simulation.RenderData;

/// <summary>
/// 3D Mesh renderer component stored in flat dense SoA/sparse arrays.
/// Populated by Simulation/View or GltfSystem.Instantiate; read by SDL3_gpu batch renderer.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct MeshRendererData
{
    public EntityId Entity;
    public SceneId OwnerScene;
    public MeshHandle Mesh;
    public MaterialHandle Material;
    public ColorF Tint;
    public uint LayerMask;
    public AnimPlayerHandle AnimPlayer;
    public byte Visible;
    public byte CastShadow;

    public readonly bool HasAnimPlayer => AnimPlayer.IsValid;
}

public enum SpriteBillboardMode : byte
{
    None = 0,         // Oriented freely in 3D space (Unity SpriteRenderer style)
    Spherical = 1,    // Faces camera on all axes
    CylindricalY = 2, // Faces camera around Y axis (HD-2D / Octopath style)
}

public enum SpriteBlendMode : byte
{
    AlphaBlend = 0,
    AlphaCutout = 1,
    Additive = 2,
}

public enum SpriteDrawMode : byte
{
    Simple = 0,          // Standard 1-quad sprite (default)
    Sliced = 1,          // 9-slice UI/sprite: crisp unstretched corners, stretched edges & center (batches in 1 draw call!)
    SlicedNoCenter = 2,  // 9-slice hollow frame: crisp corners & edges, no center quad (8 quads in 1 draw call)
}

/// <summary>
/// Unity-style 2D Sprite living in 3D World Space (or 2D Screen Space via UI camera LayerMask).
/// Supports sprite atlases (UvRect) and Unity-style 9-slicing (DrawMode = Sliced, SliceBorders).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SpriteData
{
    public SpriteHandle Handle;
    public EntityId Entity;
    public SceneId OwnerScene;
    public TextureHandle Texture;
    public ShaderHandle CustomShader;

    public Vec2 Size;            // World-space width/height (or virtual pixels in UI ortho camera)
    public Vec2 Pivot;           // (0.5, 0.5) = center
    public Vec4 UvRect;          // (u0, v0, uWidth, vHeight)
    public ColorF Color;
    public Vec4 CustomParams;    // Tweenable custom shader parameters

    // 9-Slice UI / Panel parameters (used when DrawMode != SpriteDrawMode.Simple)
    public Vec4 SliceBorders;    // Insets in source sprite pixels: (Left, Bottom, Right, Top)
    public Vec2 SourcePixelSize; // Unpadded source sprite size in pixels (auto-set by SpriteFromRegion)
    public float SliceScale;     // Border thickness scale multiplier (0 = treated as 1.0)

    public uint LayerMask;
    public short OverlayOrder;   // ONLY used when DepthTest == 0 (UI/HUD); ignored for world sprites (DepthTest != 0)
    public SpriteBillboardMode Billboard;
    public SpriteBlendMode BlendMode;
    public SpriteDrawMode DrawMode;
    public byte FlipX;
    public byte FlipY;
    public byte Visible;
    public byte DepthTest;       // 1 = depth test with 3D world, 0 = always on top (HUD)
    public Vec4 ClipRect;        // Optional camera-space scissor rect (x, y, width, height) in UI Y-up pixels
    public byte HasClipRect;     // 1 = clip sprite to ClipRect
}

public enum TextAlignmentH : byte
{
    Left = 0, Center = 1, Right = 2
}
public enum TextAlignmentV : byte
{
    Top = 0, Middle = 1, Bottom = 2
}

/// <summary>
/// Opt-in localization text auto-resize / auto-fit mode (None = fixed FontScale, backwards compatible default).
/// </summary>
public enum TextAutoSizeMode : byte
{
    None = 0,         // Fixed FontScale (default)
    ShrinkToFit = 1,  // Shrink FontScale (never larger than FontScale) until text fits MaxWidth / MaxHeight / MaxLines
    BestFit = 2,      // Shrink or grow FontScale within [MinFontScale..MaxFontScale] to best fill MaxWidth / MaxHeight / MaxLines
}

/// <summary>
/// Opt-in text overflow behavior when content exceeds MaxLines / MaxHeight / MaxWidth bounds.
/// </summary>
public enum TextOverflowMode : byte
{
    Overflow = 0,     // Allow overflow / rely on clip rect (default)
    Ellipsis = 1,     // Truncate excess lines/characters cleanly with "..." at UTF-8 codepoint boundaries
}

[Flags]
public enum TextAnimFlags : uint
{
    None = 0,
    Wave = 1 << 0,
    Bounce = 1 << 1,
    Shake = 1 << 2,
    Rainbow = 1 << 3,
    ScalePop = 1 << 4,
    Typewriter = 1 << 5,
    GlowPulse = 1 << 6,
    ShineSweep = 1 << 7,
}

/// <summary>
/// Advanced SDF Text component supporting both 3D World Space (oriented/billboarded) and 2D Screen Space,
/// word wrapping, kerning, per-character animation/tweening, and rich SDF shader styling.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TextData
{
    public TextHandle Handle;
    public EntityId Entity;
    public SceneId OwnerScene;
    public FontHandle Font;
    public ShaderHandle CustomShader;

    public FixedString256 Content;
    public float FontScale;        // World units per em or pixel scale
    public float MaxWidth;         // > 0 enables word wrapping
    public float LetterSpacing;
    public float LineSpacing;
    public TextAlignmentH AlignH;
    public TextAlignmentV AlignV;
    public SpriteBillboardMode Billboard;
    public byte DepthTest;
    public byte Visible;

    // Tweenable visual & SDF shader properties
    public ColorF Color;
    public ColorF SecondaryColor;  // Bottom gradient or rainbow tint
    public ColorF OutlineColor;
    public ColorF ShadowColor;
    public ColorF GlowColor;

    public float OutlineWidth;     // SDF edge outline thickness (0..0.35)
    public float Softness;         // Anti-alias edge softness
    public float GlowIntensity;    // Outer halo glow (0..2)
    public Vec2 ShadowOffset;      // Drop shadow UV/local offset
    public float TypewriterProgress; // 0..1 visible character fraction

    // Per-character procedural animation parameters
    public TextAnimFlags AnimFlags;
    public float AnimTime;
    public float AnimSpeed;
    public float AnimAmplitude;
    public float AnimFrequency;
    public Vec4 CustomParams;

    public uint LayerMask;
    public short OverlayOrder;   // ONLY used when DepthTest == 0 (UI/HUD); ignored for world text (DepthTest != 0)

    // Optional long-text UTF-8 buffer range (> 252 bytes) inside RenderComponentTables.LongTextBuffer
    public int LongTextOffset;   // -1 when using inline FixedString256 Content
    public int LongTextLength;
    public int LongTextCapacity;
    public byte RichTextEnabled; // 1 = parse inline rich-text tags (<color=...>, <scale=...>, <glow=...>, etc.)

    // Optional camera-space scissor clip rect (x, y, width, height) in UI Y-up pixels
    public Vec4 ClipRect;
    public byte HasClipRect;

    // Optional opt-in localization auto-fit / auto-resize & overflow truncation (0 = disabled by default)
    public float MaxHeight;         // > 0 constrains vertical size for AutoSizeMode & Ellipsis truncation
    public float MinFontScale;      // Minimum scale for AutoSizeMode (<= 0 defaults to 10% of FontScale)
    public float MaxFontScale;      // Maximum scale for BestFit (<= 0 auto-derives upper bound from box or FontScale)
    public int MaxLines;            // > 0 limits maximum rendered lines and constrains AutoSizeMode
    public TextAutoSizeMode AutoSizeMode;
    public TextOverflowMode OverflowMode;
}

/// <summary>
/// Unmanaged coalescing byte-range pool backed by a LinearArena for long UTF-8 text buffers (0 GC, 0 native leaks).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TextByteRangePool
{
    public int* FreeStarts;
    public int* FreeCounts;
    public int FreeRangeCount;
    public int FreeRangeCap;
    public int TotalCapacity;
    public int UsedCount;

    public static TextByteRangePool Create(ref LinearArena arena, int totalCapacity, int maxFreeRanges)
    {
        if (totalCapacity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalCapacity));
        }

        if (maxFreeRanges < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFreeRanges));
        }

        int* starts = arena.AllocUninitialized<int>(maxFreeRanges, 16);
        int* counts = arena.AllocUninitialized<int>(maxFreeRanges, 16);
        int initCount = 0;
        if (totalCapacity > 0)
        {
            starts[0] = 0;
            counts[0] = totalCapacity;
            initCount = 1;
        }

        return new TextByteRangePool
        {
            FreeStarts = starts,
            FreeCounts = counts,
            FreeRangeCount = initCount,
            FreeRangeCap = maxFreeRanges,
            TotalCapacity = totalCapacity,
            UsedCount = 0,
        };
    }

    public int Allocate(int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        for (int i = 0; i < FreeRangeCount; i++)
        {
            int c = FreeCounts[i];
            if (c < count)
            {
                continue;
            }

            int start = FreeStarts[i];
            if (c == count)
            {
                int tail = FreeRangeCount - 1 - i;
                for (int k = 0; k < tail; k++)
                {
                    FreeStarts[i + k] = FreeStarts[i + k + 1];
                    FreeCounts[i + k] = FreeCounts[i + k + 1];
                }

                FreeRangeCount--;
            }
            else
            {
                FreeStarts[i] = start + count;
                FreeCounts[i] = c - count;
            }

            UsedCount += count;
            return start;
        }

        return -1;
    }

    /// <summary>
    /// Checks without mutating the pool whether neededCount bytes can be allocated either from an existing free
    /// range or after reclaiming and coalescing (oldStart, oldCount) with immediately adjacent free ranges.
    /// </summary>
    public readonly bool CanAllocateWithReclaim(int oldStart, int oldCount, int neededCount)
    {
        if (neededCount <= 0)
        {
            return true;
        }

        if (neededCount > TotalCapacity)
        {
            return false;
        }

        for (int i = 0; i < FreeRangeCount; i++)
        {
            if (FreeCounts[i] >= neededCount)
            {
                return true;
            }
        }

        if (oldCount <= 0 || oldStart < 0 || oldStart > TotalCapacity - oldCount)
        {
            return false;
        }

        int pos = 0;
        while (pos < FreeRangeCount && FreeStarts[pos] < oldStart)
        {
            pos++;
        }

        if (pos > 0 && FreeStarts[pos - 1] + FreeCounts[pos - 1] > oldStart)
        {
            return false;
        }

        if (pos < FreeRangeCount && oldStart + oldCount > FreeStarts[pos])
        {
            return false;
        }

        bool mergeLeft = pos > 0 && (FreeStarts[pos - 1] + FreeCounts[pos - 1] == oldStart);
        bool mergeRight = pos < FreeRangeCount && (oldStart + oldCount == FreeStarts[pos]);
        if (!mergeLeft && !mergeRight && FreeRangeCount >= FreeRangeCap)
        {
            return false;
        }

        long mergedCount = oldCount;
        if (mergeLeft)
        {
            mergedCount += FreeCounts[pos - 1];
        }

        if (mergeRight)
        {
            mergedCount += FreeCounts[pos];
        }

        return mergedCount >= neededCount;
    }

    public void Free(int start, int count)
    {
        if (count <= 0 || start < 0 || start > TotalCapacity - count)
        {
            return;
        }

        int pos = 0;
        while (pos < FreeRangeCount && FreeStarts[pos] < start)
        {
            pos++;
        }

        if (pos > 0 && FreeStarts[pos - 1] + FreeCounts[pos - 1] > start)
        {
            return;
        }

        if (pos < FreeRangeCount && start + count > FreeStarts[pos])
        {
            return;
        }

        bool mergeLeft = pos > 0 && (FreeStarts[pos - 1] + FreeCounts[pos - 1] == start);
        bool mergeRight = pos < FreeRangeCount && (start + count == FreeStarts[pos]);
        bool freed = false;

        if (mergeLeft && mergeRight)
        {
            FreeCounts[pos - 1] += count + FreeCounts[pos];
            int tail = FreeRangeCount - 1 - pos;
            for (int k = 0; k < tail; k++)
            {
                FreeStarts[pos + k] = FreeStarts[pos + k + 1];
                FreeCounts[pos + k] = FreeCounts[pos + k + 1];
            }

            FreeRangeCount--;
            freed = true;
        }
        else if (mergeLeft)
        {
            FreeCounts[pos - 1] += count;
            freed = true;
        }
        else if (mergeRight)
        {
            FreeStarts[pos] = start;
            FreeCounts[pos] += count;
            freed = true;
        }
        else if (FreeRangeCount < FreeRangeCap)
        {
            for (int k = FreeRangeCount; k > pos; k--)
            {
                FreeStarts[k] = FreeStarts[k - 1];
                FreeCounts[k] = FreeCounts[k - 1];
            }

            FreeStarts[pos] = start;
            FreeCounts[pos] = count;
            FreeRangeCount++;
            freed = true;
        }

        if (freed)
        {
            UsedCount -= count;
            if (UsedCount < 0)
            {
                UsedCount = 0;
            }
        }
    }
}

/// <summary>
/// Central tables for 3D MeshRenderers, 2D-in-3D Sprites, and Advanced SDF Text components.
/// Pure CPU data — 100% headless-safe.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct RenderComponentTables
{
    // 3D Mesh Renderers (dense array)
    public MeshRendererData* MeshRenderers;
    public int MeshRendererCount;
    public int MaxMeshRenderers;

    // 2D Sprites (generational handles + dense array)
    public SpriteData* Sprites;
    public int* SpriteSlotToDense;
    public uint* SpriteGens;
    public uint* SpriteFreeSlots;
    public int SpriteCapacity;
    public int SpriteFreeCount;
    public int SpriteNextSlot;
    public int SpriteCount;

    // Advanced SDF Text (generational handles + dense array)
    public TextData* Texts;
    public int* TextSlotToDense;
    public uint* TextGens;
    public uint* TextFreeSlots;
    public int TextCapacity;
    public int TextFreeCount;
    public int TextNextSlot;
    public int TextCount;

    // Pooled long UTF-8 text backing storage (arena-backed, coalescing reuse, 0 GC, 0 leaks)
    public byte* LongTextBuffer;
    public TextByteRangePool LongTextPool;

    public static RenderComponentTables Create(
        ref LinearArena arena,
        int maxMeshRenderers = 8192,
        int maxSprites = 4096,
        int maxTexts = 1024,
        int maxLongTextBytes = 65536)
    {
        const int MaxCap = (int)(HandlePacking.IndexMask + 1u);
        if (maxMeshRenderers < 1 || maxMeshRenderers > MaxCap)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMeshRenderers), maxMeshRenderers, $"Capacity must be in [1, {MaxCap}].");
        }

        if (maxSprites < 1 || maxSprites > MaxCap)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSprites), maxSprites, $"Capacity must be in [1, {MaxCap}].");
        }

        if (maxTexts < 1 || maxTexts > MaxCap)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTexts), maxTexts, $"Capacity must be in [1, {MaxCap}].");
        }

        if (maxLongTextBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLongTextBytes), maxLongTextBytes, "maxLongTextBytes must be >= 0.");
        }

        int* s2d = arena.AllocUninitialized<int>(maxSprites, 64);
        uint* sGens = arena.AllocUninitialized<uint>(maxSprites, 64);
        for (int i = 0; i < maxSprites; i++)
        {
            s2d[i] = -1;
            sGens[i] = 1;
        }

        int* t2d = arena.AllocUninitialized<int>(maxTexts, 64);
        uint* tGens = arena.AllocUninitialized<uint>(maxTexts, 64);
        for (int i = 0; i < maxTexts; i++)
        {
            t2d[i] = -1;
            tGens[i] = 1;
        }

        byte* longTextBuf = maxLongTextBytes > 0 ? arena.Alloc<byte>(maxLongTextBytes, 64) : null;
        int rangeCap = maxTexts > 64 ? maxTexts + 1 : 64;
        TextByteRangePool longTextPool = TextByteRangePool.Create(ref arena, maxLongTextBytes, rangeCap);

        return new RenderComponentTables
        {
            MeshRenderers = arena.Alloc<MeshRendererData>(maxMeshRenderers, 64),
            MeshRendererCount = 0,
            MaxMeshRenderers = maxMeshRenderers,

            Sprites = arena.Alloc<SpriteData>(maxSprites, 64),
            SpriteSlotToDense = s2d,
            SpriteGens = sGens,
            SpriteFreeSlots = arena.AllocUninitialized<uint>(maxSprites, 64),
            SpriteCapacity = maxSprites,

            Texts = arena.Alloc<TextData>(maxTexts, 64),
            TextSlotToDense = t2d,
            TextGens = tGens,
            TextFreeSlots = arena.AllocUninitialized<uint>(maxTexts, 64),
            TextCapacity = maxTexts,

            LongTextBuffer = longTextBuf,
            LongTextPool = longTextPool,
        };
    }
}

public static unsafe class RenderComponentSystem
{
    /// <summary>
    /// Appends a 3D mesh renderer component. Note: the returned dense index is valid only until
    /// RemoveByEntity or RemoveByScene performs swap-back compaction.
    /// </summary>
    public static int AddMeshRenderer(
        ref RenderComponentTables t,
        EntityId entity,
        MeshHandle mesh,
        MaterialHandle material,
        SceneId scene = default,
        ColorF? tint = null,
        uint layerMask = 1u,
        AnimPlayerHandle animPlayer = default)
    {
        if (t.MeshRendererCount >= t.MaxMeshRenderers)
        {
            throw new OutOfMemoryException("MeshRenderers capacity exceeded.");
        }

        int idx = t.MeshRendererCount++;
        t.MeshRenderers[idx] = new MeshRendererData
        {
            Entity = entity,
            OwnerScene = scene,
            Mesh = mesh,
            Material = material,
            Tint = tint ?? ColorF.White,
            LayerMask = layerMask,
            AnimPlayer = animPlayer,
            Visible = 1,
            CastShadow = 1,
        };
        return idx;
    }

    public static SpriteHandle AddSprite(ref RenderComponentTables t, in SpriteData template)
    {
        uint slot;
        if (t.SpriteFreeCount > 0)
        {
            slot = t.SpriteFreeSlots[--t.SpriteFreeCount];
        }
        else
        {
            if (t.SpriteNextSlot >= t.SpriteCapacity)
            {
                throw new OutOfMemoryException("SpriteTable capacity exceeded.");
            }

            slot = (uint)t.SpriteNextSlot++;
        }

        var h = SpriteHandle.Create(slot, t.SpriteGens[slot]);
        int d = t.SpriteCount++;
        t.SpriteSlotToDense[slot] = d;
        t.Sprites[d] = template;
        t.Sprites[d].Handle = h;
        if (t.Sprites[d].UvRect.Z == 0f && t.Sprites[d].UvRect.W == 0f)
        {
            t.Sprites[d].UvRect = new Vec4(0f, 0f, 1f, 1f);
        }

        if (t.Sprites[d].Size.X == 0f && t.Sprites[d].Size.Y == 0f)
        {
            t.Sprites[d].Size = Vec2.One;
        }

        return h;
    }

    /// <summary>
    /// Builds a SpriteData directly from a packed atlas SpriteRegionData.
    /// Automatically wires the compressed atlas TextureHandle, UV sub-rect, source pixel size,
    /// and enables 9-slicing (SpriteDrawMode.Sliced) whenever the region carries SliceBorders!
    /// </summary>
    public static SpriteData SpriteFromRegion(
        EntityId entity,
        in SpriteRegionData region,
        Vec2 size,
        SceneId scene = default,
        uint layerMask = 1u << 31,
        short overlayOrder = 0,
        byte depthTest = 0)
    {
        bool hasSlice = (float.IsFinite(region.SliceBorders.X) && region.SliceBorders.X > 0f) ||
                        (float.IsFinite(region.SliceBorders.Y) && region.SliceBorders.Y > 0f) ||
                        (float.IsFinite(region.SliceBorders.Z) && region.SliceBorders.Z > 0f) ||
                        (float.IsFinite(region.SliceBorders.W) && region.SliceBorders.W > 0f);
        return new SpriteData
        {
            Entity = entity,
            OwnerScene = scene,
            Texture = region.AtlasTexture,
            Size = size,
            Pivot = region.Pivot,
            UvRect = region.UvRect,
            Color = ColorF.White,
            SliceBorders = region.SliceBorders,
            SourcePixelSize = region.PixelSize,
            SliceScale = 1f,
            LayerMask = layerMask,
            OverlayOrder = overlayOrder,
            Billboard = SpriteBillboardMode.None,
            BlendMode = SpriteBlendMode.AlphaBlend,
            DrawMode = hasSlice ? SpriteDrawMode.Sliced : SpriteDrawMode.Simple,
            Visible = 1,
            DepthTest = depthTest,
        };
    }

    /// <summary>
    /// Convenience constructor for a 2D HUD 9-sliced panel/button anchored at bottom-left (Pivot = 0,0) on Layer 31.
    /// </summary>
    public static SpriteData DefaultUiSlicedPanel(
        EntityId entity,
        in SpriteRegionData region,
        Vec2 size,
        SceneId scene = default,
        short overlayOrder = 0,
        Vec4? overrideBorders = null,
        float sliceScale = 1f)
    {
        SpriteData sp = SpriteFromRegion(entity, in region, size, scene, layerMask: 1u << 31, overlayOrder: overlayOrder, depthTest: 0);
        sp.Pivot = Vec2.Zero;
        if (overrideBorders.HasValue)
        {
            sp.SliceBorders = overrideBorders.Value;
        }

        sp.SliceScale = float.IsFinite(sliceScale) && sliceScale > 0f ? sliceScale : 1f;
        sp.DrawMode = SpriteDrawMode.Sliced;
        return sp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SpriteData* TryGetSprite(in RenderComponentTables t, SpriteHandle h)
    {
        if (!h.IsValid || h.Index >= (uint)t.SpriteCapacity)
        {
            return null;
        }

        if (t.SpriteGens[h.Index] != h.Generation)
        {
            return null;
        }

        int d = t.SpriteSlotToDense[h.Index];
        return (d >= 0 && d < t.SpriteCount) ? t.Sprites + d : null;
    }

    // --- Handle-Safe Sprite Mutations (zero raw pointers in caller code, 0 GC) ---

    public static bool TryReadSprite(in RenderComponentTables t, SpriteHandle h, out SpriteData copy)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            copy = default;
            return false;
        }

        copy = *sp;
        return true;
    }

    public static bool SetSpriteColor(ref RenderComponentTables t, SpriteHandle h, ColorF color)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->Color = color;
        return true;
    }

    public static bool SetSpriteSize(ref RenderComponentTables t, SpriteHandle h, Vec2 size)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->Size = size;
        return true;
    }

    public static bool SetSpriteSliceScale(ref RenderComponentTables t, SpriteHandle h, float sliceScale)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->SliceScale = float.IsFinite(sliceScale) && sliceScale > 0f ? sliceScale : 1f;
        return true;
    }

    public static bool SetSpriteUvRect(ref RenderComponentTables t, SpriteHandle h, Vec4 uvRect)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->UvRect = uvRect;
        return true;
    }

    public static bool SetSpriteVisible(ref RenderComponentTables t, SpriteHandle h, bool visible)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->Visible = (byte)(visible ? 1 : 0);
        return true;
    }

    public static bool SetSpriteClipRect(ref RenderComponentTables t, SpriteHandle h, Vec4 clipRect, bool enabled = true)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->HasClipRect = (byte)(enabled ? 1 : 0);
        sp->ClipRect = enabled ? clipRect : default;
        return true;
    }

    public static bool SetSpriteCustomParams(ref RenderComponentTables t, SpriteHandle h, Vec4 customParams)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->CustomParams = customParams;
        return true;
    }

    public static bool SetSpriteCustomShader(ref RenderComponentTables t, SpriteHandle h, ShaderHandle shader)
    {
        SpriteData* sp = TryGetSprite(in t, h);
        if (sp == null)
        {
            return false;
        }

        sp->CustomShader = shader;
        return true;
    }

    public static bool RemoveSprite(ref RenderComponentTables t, SpriteHandle h)
    {
        SpriteData* ptr = TryGetSprite(in t, h);
        if (ptr == null)
        {
            return false;
        }

        int d = (int)(ptr - t.Sprites);
        uint slot = h.Index;
        uint g = (t.SpriteGens[slot] + 1) & HandlePacking.GenerationMask;
        t.SpriteGens[slot] = g == 0 ? 1u : g;
        t.SpriteSlotToDense[slot] = -1;
        t.SpriteFreeSlots[t.SpriteFreeCount++] = slot;

        int last = --t.SpriteCount;
        if (d != last)
        {
            t.Sprites[d] = t.Sprites[last];
            t.SpriteSlotToDense[t.Sprites[d].Handle.Index] = d;
        }
        return true;
    }

    public static TextHandle AddText(ref RenderComponentTables t, in TextData template)
    {
        uint slot;
        if (t.TextFreeCount > 0)
        {
            slot = t.TextFreeSlots[--t.TextFreeCount];
        }
        else
        {
            if (t.TextNextSlot >= t.TextCapacity)
            {
                throw new OutOfMemoryException("TextTable capacity exceeded.");
            }

            slot = (uint)t.TextNextSlot++;
        }

        var h = TextHandle.Create(slot, t.TextGens[slot]);
        int d = t.TextCount++;
        t.TextSlotToDense[slot] = d;
        t.Texts[d] = template;
        t.Texts[d].Handle = h;
        t.Texts[d].LongTextOffset = -1;
        t.Texts[d].LongTextLength = 0;
        t.Texts[d].LongTextCapacity = 0;
        return h;
    }

    /// <summary>
    /// Sets text content of any length (UTF-16 -> UTF-8, 0 GC). Uses inline FixedString256 when <= 252 UTF-8 bytes
    /// and automatically upgrades to the coalescing LongTextBuffer pool when > 252 UTF-8 bytes.
    /// Returns false only if the handle is invalid or LongTextPool is exhausted.
    /// </summary>
    public static bool SetText(ref RenderComponentTables t, TextHandle h, ReadOnlySpan<char> text)
    {
        TextData* ptr = TryGetText(in t, h);
        if (ptr == null)
        {
            return false;
        }

        if (text.IsEmpty)
        {
            FreeLongTextSlot(ref t, ptr);
            ptr->Content = default;
            return true;
        }

        int byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount <= FixedString256.MaxBytes)
        {
            FreeLongTextSlot(ref t, ptr);
            ptr->Content = FixedString256.From(text);
            return true;
        }

        if (t.LongTextBuffer == null || byteCount > t.LongTextPool.TotalCapacity)
        {
            return false;
        }

        if (ptr->LongTextOffset >= 0 && ptr->LongTextCapacity >= byteCount)
        {
            Span<byte> dst = new Span<byte>(t.LongTextBuffer + ptr->LongTextOffset, ptr->LongTextCapacity);
            int written = Encoding.UTF8.GetBytes(text, dst);
            ptr->LongTextLength = written;
            ptr->Content = default;
            return true;
        }

        int allocSize = (byteCount + 15) & ~15;
        if (allocSize > t.LongTextPool.TotalCapacity)
        {
            allocSize = byteCount;
        }

        int oldOff = ptr->LongTextOffset;
        int oldCap = ptr->LongTextCapacity;
        int newOff = t.LongTextPool.Allocate(allocSize);
        if (newOff < 0 && oldOff >= 0)
        {
            if (!t.LongTextPool.CanAllocateWithReclaim(oldOff, oldCap, allocSize))
            {
                return false;
            }

            // Free old range first and retry allocation since coalescing provides contiguous space
            t.LongTextPool.Free(oldOff, oldCap);
            oldOff = -1;
            oldCap = 0;
            ptr->LongTextOffset = -1;
            ptr->LongTextLength = 0;
            ptr->LongTextCapacity = 0;
            newOff = t.LongTextPool.Allocate(allocSize);
        }

        if (newOff < 0)
        {
            return false;
        }

        if (oldOff >= 0)
        {
            t.LongTextPool.Free(oldOff, oldCap);
        }

        Span<byte> outSpan = new Span<byte>(t.LongTextBuffer + newOff, allocSize);
        int bytesWritten = Encoding.UTF8.GetBytes(text, outSpan);
        ptr->LongTextOffset = newOff;
        ptr->LongTextLength = bytesWritten;
        ptr->LongTextCapacity = allocSize;
        ptr->Content = default;
        return true;
    }

    /// <summary>
    /// Sets raw UTF-8 text content of any length (0 GC). Uses FixedString256 when <= 252 bytes,
    /// or the coalescing LongTextBuffer pool when > 252 bytes.
    /// </summary>
    public static bool SetTextUtf8(ref RenderComponentTables t, TextHandle h, ReadOnlySpan<byte> utf8)
    {
        TextData* ptr = TryGetText(in t, h);
        if (ptr == null)
        {
            return false;
        }

        if (utf8.IsEmpty)
        {
            FreeLongTextSlot(ref t, ptr);
            ptr->Content = default;
            return true;
        }

        if (utf8.Length <= FixedString256.MaxBytes)
        {
            FreeLongTextSlot(ref t, ptr);
            ptr->Content = FixedString256.FromUtf8(utf8);
            return true;
        }

        if (t.LongTextBuffer == null || utf8.Length > t.LongTextPool.TotalCapacity)
        {
            return false;
        }

        if (ptr->LongTextOffset >= 0 && ptr->LongTextCapacity >= utf8.Length)
        {
            utf8.CopyTo(new Span<byte>(t.LongTextBuffer + ptr->LongTextOffset, ptr->LongTextCapacity));
            ptr->LongTextLength = utf8.Length;
            ptr->Content = default;
            return true;
        }

        int allocSize = (utf8.Length + 15) & ~15;
        if (allocSize > t.LongTextPool.TotalCapacity)
        {
            allocSize = utf8.Length;
        }

        int oldOff = ptr->LongTextOffset;
        int oldCap = ptr->LongTextCapacity;
        int newOff = t.LongTextPool.Allocate(allocSize);
        if (newOff < 0 && oldOff >= 0)
        {
            if (!t.LongTextPool.CanAllocateWithReclaim(oldOff, oldCap, allocSize))
            {
                return false;
            }

            t.LongTextPool.Free(oldOff, oldCap);
            oldOff = -1;
            oldCap = 0;
            ptr->LongTextOffset = -1;
            ptr->LongTextLength = 0;
            ptr->LongTextCapacity = 0;
            newOff = t.LongTextPool.Allocate(allocSize);
        }

        if (newOff < 0)
        {
            return false;
        }

        if (oldOff >= 0)
        {
            t.LongTextPool.Free(oldOff, oldCap);
        }

        utf8.CopyTo(new Span<byte>(t.LongTextBuffer + newOff, allocSize));
        ptr->LongTextOffset = newOff;
        ptr->LongTextLength = utf8.Length;
        ptr->LongTextCapacity = allocSize;
        ptr->Content = default;
        return true;
    }

    public static void ClearLongText(ref RenderComponentTables t, TextHandle h)
    {
        TextData* ptr = TryGetText(in t, h);
        if (ptr != null)
        {
            FreeLongTextSlot(ref t, ptr);
        }
    }

    // --- Handle-Safe Text Mutations (zero raw pointers in caller code, 0 GC) ---

    public static bool TryReadText(in RenderComponentTables t, TextHandle h, out TextData copy)
    {
        TextData* txt = TryGetText(in t, h);
        if (txt == null)
        {
            copy = default;
            return false;
        }

        copy = *txt;
        return true;
    }

    public static bool SetTextColor(ref RenderComponentTables t, TextHandle h, ColorF color, ColorF? secondaryColor = null)
    {
        TextData* txt = TryGetText(in t, h);
        if (txt == null)
        {
            return false;
        }

        txt->Color = color;
        txt->SecondaryColor = secondaryColor ?? color;
        return true;
    }

    public static bool SetTextScale(ref RenderComponentTables t, TextHandle h, float fontScale)
    {
        TextData* txt = TryGetText(in t, h);
        if (txt == null)
        {
            return false;
        }

        txt->FontScale = fontScale;
        return true;
    }

    public static bool SetTextVisible(ref RenderComponentTables t, TextHandle h, bool visible)
    {
        TextData* txt = TryGetText(in t, h);
        if (txt == null)
        {
            return false;
        }

        txt->Visible = (byte)(visible ? 1 : 0);
        return true;
    }

    public static bool SetTextClipRect(ref RenderComponentTables t, TextHandle h, Vec4 clipRect, bool enabled = true)
    {
        TextData* txt = TryGetText(in t, h);
        if (txt == null)
        {
            return false;
        }

        txt->HasClipRect = (byte)(enabled ? 1 : 0);
        txt->ClipRect = enabled ? clipRect : default;
        return true;
    }

    public static bool SetTextAutoSize(
        ref RenderComponentTables t,
        TextHandle h,
        TextAutoSizeMode autoSizeMode,
        float maxWidth = 0f,
        float maxHeight = 0f,
        float minFontScale = 0f,
        float maxFontScale = 0f,
        int maxLines = 0,
        TextOverflowMode overflowMode = TextOverflowMode.Overflow)
    {
        TextData* txt = TryGetText(in t, h);
        if (txt == null)
        {
            return false;
        }

        txt->AutoSizeMode = (byte)autoSizeMode <= (byte)TextAutoSizeMode.BestFit
            ? autoSizeMode
            : TextAutoSizeMode.None;
        txt->OverflowMode = (byte)overflowMode <= (byte)TextOverflowMode.Ellipsis
            ? overflowMode
            : TextOverflowMode.Overflow;
        txt->MaxWidth = float.IsFinite(maxWidth) && maxWidth > 0f ? maxWidth : 0f;
        txt->MaxHeight = float.IsFinite(maxHeight) && maxHeight > 0f ? maxHeight : 0f;
        txt->MinFontScale = float.IsFinite(minFontScale) && minFontScale > 0f ? minFontScale : 0f;
        txt->MaxFontScale = float.IsFinite(maxFontScale) && maxFontScale > 0f ? maxFontScale : 0f;
        txt->MaxLines = maxLines > 0 ? maxLines : 0;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetTextUtf8Length(in RenderComponentTables t, in TextData td)
    {
        if (td.LongTextOffset >= 0 && td.LongTextLength > 0 && t.LongTextBuffer != null)
        {
            return td.LongTextLength;
        }

        return td.Content.Length > 0 ? td.Content.Length : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> GetTextUtf8Span(in RenderComponentTables t, in TextData td)
    {
        if (td.LongTextOffset >= 0 && td.LongTextLength > 0 && t.LongTextBuffer != null &&
            td.LongTextOffset + td.LongTextLength <= t.LongTextPool.TotalCapacity)
        {
            return new ReadOnlySpan<byte>(t.LongTextBuffer + td.LongTextOffset, td.LongTextLength);
        }

        return td.Content.AsUtf8Span();
    }

    private static void FreeLongTextSlot(ref RenderComponentTables t, TextData* ptr)
    {
        if (ptr->LongTextOffset >= 0 && ptr->LongTextCapacity > 0)
        {
            t.LongTextPool.Free(ptr->LongTextOffset, ptr->LongTextCapacity);
        }

        ptr->LongTextOffset = -1;
        ptr->LongTextLength = 0;
        ptr->LongTextCapacity = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TextData* TryGetText(in RenderComponentTables t, TextHandle h)
    {
        if (!h.IsValid || h.Index >= (uint)t.TextCapacity)
        {
            return null;
        }

        if (t.TextGens[h.Index] != h.Generation)
        {
            return null;
        }

        int d = t.TextSlotToDense[h.Index];
        return (d >= 0 && d < t.TextCount) ? t.Texts + d : null;
    }

    public static bool RemoveText(ref RenderComponentTables t, TextHandle h)
    {
        TextData* ptr = TryGetText(in t, h);
        if (ptr == null)
        {
            return false;
        }

        int d = (int)(ptr - t.Texts);
        FreeLongTextSlot(ref t, ptr);
        uint slot = h.Index;
        uint g = (t.TextGens[slot] + 1) & HandlePacking.GenerationMask;
        t.TextGens[slot] = g == 0 ? 1u : g;
        t.TextSlotToDense[slot] = -1;
        t.TextFreeSlots[t.TextFreeCount++] = slot;

        int last = --t.TextCount;
        if (d != last)
        {
            t.Texts[d] = t.Texts[last];
            t.TextSlotToDense[t.Texts[d].Handle.Index] = d;
        }
        return true;
    }

    public static TextData DefaultWorldText(EntityId entity, FontHandle font, ReadOnlySpan<char> text, SceneId scene = default) => new TextData
    {
        Entity = entity,
        OwnerScene = scene,
        Font = font,
        Content = FixedString256.From(text),
        FontScale = 0.02f,
        LineSpacing = 1.15f,
        AlignH = TextAlignmentH.Center,
        AlignV = TextAlignmentV.Middle,
        Billboard = SpriteBillboardMode.Spherical,
        DepthTest = 1,
        Visible = 1,
        Color = ColorF.White,
        SecondaryColor = ColorF.White,
        OutlineColor = new ColorF(0.05f, 0.05f, 0.1f, 1f),
        ShadowColor = new ColorF(0f, 0f, 0f, 0.65f),
        GlowColor = ColorF.Cyan,
        OutlineWidth = 0.12f,
        Softness = 0.04f,
        ShadowOffset = new Vec2(0.06f, -0.06f),
        TypewriterProgress = 1f,
        AnimSpeed = 3.5f,
        AnimAmplitude = 0.12f,
        AnimFrequency = 0.65f,
        LayerMask = 1u,
        LongTextOffset = -1,
    };

    public static TextData DefaultHudText(EntityId entity, FontHandle font, ReadOnlySpan<char> text, SceneId scene = default)
    {
        var td = DefaultWorldText(entity, font, text, scene);
        td.FontScale = 0.65f;
        td.AlignH = TextAlignmentH.Left;
        td.AlignV = TextAlignmentV.Top;
        td.Billboard = SpriteBillboardMode.None;
        td.DepthTest = 0;
        td.LayerMask = 1u << 31; // UI camera layer
        td.AnimAmplitude = 5f;
        td.ShadowOffset = new Vec2(2f, -2f);
        return td;
    }

    public static void StepTextAnimClocks(ref RenderComponentTables t, float dt)
    {
        for (int i = 0; i < t.TextCount; i++)
        {
            t.Texts[i].AnimTime += dt;
        }
    }

    public static void RemoveByEntity(ref RenderComponentTables t, EntityId entity)
    {
        for (int i = t.MeshRendererCount - 1; i >= 0; i--)
        {
            if (t.MeshRenderers[i].Entity == entity)
            {
                t.MeshRenderers[i] = t.MeshRenderers[--t.MeshRendererCount];
            }
        }
        for (int i = t.SpriteCount - 1; i >= 0; i--)
        {
            if (t.Sprites[i].Entity == entity)
            {
                RemoveSprite(ref t, t.Sprites[i].Handle);
            }
        }
        for (int i = t.TextCount - 1; i >= 0; i--)
        {
            if (t.Texts[i].Entity == entity)
            {
                RemoveText(ref t, t.Texts[i].Handle);
            }
        }
    }

    public static void RemoveByScene(ref RenderComponentTables t, SceneId scene)
    {
        for (int i = t.MeshRendererCount - 1; i >= 0; i--)
        {
            if (t.MeshRenderers[i].OwnerScene == scene)
            {
                t.MeshRenderers[i] = t.MeshRenderers[--t.MeshRendererCount];
            }
        }
        for (int i = t.SpriteCount - 1; i >= 0; i--)
        {
            if (t.Sprites[i].OwnerScene == scene)
            {
                RemoveSprite(ref t, t.Sprites[i].Handle);
            }
        }
        for (int i = t.TextCount - 1; i >= 0; i--)
        {
            if (t.Texts[i].OwnerScene == scene)
            {
                RemoveText(ref t, t.Texts[i].Handle);
            }
        }
    }
}
