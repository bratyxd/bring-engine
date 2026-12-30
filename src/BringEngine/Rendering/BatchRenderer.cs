using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Profiling;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Animation;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.World;
using SDL3;

namespace BringEngine.Rendering;

/// <summary>
/// Resolved 9-slice destination border thicknesses (in target units), monotonic normalized quad cut
/// positions [0, c1, c2, 1], and clamped source UV border fractions (uLeft, vBottom, uRight, vTop).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NineSliceLayout
{
    public Vec4 Borders;
    public Vec4 XCut;
    public Vec4 YCut;
    public Vec4 UvBorders;
}

/// <summary>
/// High-performance, cache-friendly SDL3_gpu Multi-Camera Instanced Batch Renderer.
/// Split cleanly into two pipelined phases for 2-thread execution:
/// 1. ExtractRenderPacket (Logic Thread / pure CPU, ZERO SDL/GPU calls):
///    Frustum-culls 3D meshes, deterministically sorts & batches 3D meshes, 2D sprites in 3D/HUD,
///    SDF text glyphs, SoA particles, and skeletal joint palettes into an immutable RenderPacket in FrameArena.
/// 2. SubmitRenderPacket (Main / Render Thread ONLY):
///    Uploads all dynamic buffers in ONE SDL_GPUCopyPass (cycle: true), cycles depth target cleanly
///    on first clear pass, binds pipelines BEFORE storage buffers/resources, deduplicates GPU state binds,
///    and optionally measures real GPU execution time via SDL3_gpu fence.
/// </summary>
public static unsafe class BatchRenderer
{
    private static readonly double s_ticksToMs = 1000.0 / Stopwatch.Frequency;
    private const int MaxInstancesPerCategoryCap = 65536;

    // GPU warning latch bits stored in GpuContext.WarnedCapsMask
    private const uint GpuWarnGrowInst3D = 1u << 0;
    private const uint GpuWarnGrowJoints = 1u << 1;
    private const uint GpuWarnGrowSprites = 1u << 2;
    private const uint GpuWarnGrowGlyphs = 1u << 3;
    private const uint GpuWarnGrowParticles = 1u << 4;
    private const uint GpuWarnGrowTransfer = 1u << 5;
    private const uint GpuWarnMapTransfer = 1u << 6;
    private const uint GpuWarnGrowRig2DVerts = 1u << 7;
    private const uint GpuWarnGrowRig2DIndices = 1u << 8;

    // Extract warning latch bits (auto-resets whenever LogState* changes; resettable for tests)
    private const uint ExtractWarnCap3D = 1u << 0;
    private const uint ExtractWarnCapSprites = 1u << 1;
    private const uint ExtractWarnCapText = 1u << 2;
    private const uint ExtractWarnCapParticles = 1u << 3;
    private const uint ExtractWarnCapParticleBatches = 1u << 4;
    private const uint ExtractWarnCapShadows = 1u << 5;
    private const uint ExtractWarnCapRig2D = 1u << 6;

    private static long s_warnedExtractLogPtr;
    private static uint s_warnedExtractCapsMask;

    public static void ResetWarningLatchesForTest()
    {
        Volatile.Write(ref s_warnedExtractLogPtr, 0);
        Volatile.Write(ref s_warnedExtractCapsMask, 0u);
    }

    private static bool TryLatchExtractWarn(LogState* log, uint bit)
    {
        if (log == null)
        {
            return false;
        }

        long ptr = (long)(nint)log;
        if (Volatile.Read(ref s_warnedExtractLogPtr) != ptr)
        {
            if (Interlocked.Exchange(ref s_warnedExtractLogPtr, ptr) != ptr)
            {
                Volatile.Write(ref s_warnedExtractCapsMask, 0u);
            }
        }
        uint prev = Interlocked.Or(ref s_warnedExtractCapsMask, bit);
        return (prev & bit) == 0u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryLatchGpuWarn(ref GpuContext gpu, uint bit)
    {
        if ((gpu.WarnedCapsMask & bit) != 0u)
        {
            return false;
        }

        gpu.WarnedCapsMask |= bit;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UploadedFrameCounts
    {
        public uint Inst3D;
        public uint Joints;
        public uint Sprites;
        public uint Glyphs;
        public uint Particles;
        public uint Rig2DVerts;
        public uint Rig2DIndices;

        public uint Bytes3D;
        public uint BytesJoints;
        public uint BytesSprites;
        public uint BytesGlyphs;
        public uint BytesParticles;
        public uint BytesRig2DVerts;
        public uint BytesRig2DIndices;

        public uint Off3D;
        public uint OffJoints;
        public uint OffSprites;
        public uint OffGlyphs;
        public uint OffParticles;
        public uint OffRig2DVerts;
        public uint OffRig2DIndices;

        public uint TotalBytes;
    }

    private struct Rig2DSortItem
    {
        public float ViewDepth;
        public int OriginalIndex;
        public int InstanceIndex;
        public short OverlayOrder;
        public byte Bucket; // 0 = World (DepthTest != 0), 1 = Overlay (DepthTest == 0)
    }

    private struct Draw3DKey
    {
        public ulong SortKey;
        public uint ShaderRaw;
        public float ViewDepth;
        public int OriginalIndex;
        public MaterialAlphaMode AlphaMode;
    }

    private struct Draw3DSortItem
    {
        public ulong SortKey;
        public float ViewDepth;
        public int OriginalIndex;
        public int MeshGpuSlot;
        public uint MeshGpuGen;
        public int TextureGpuSlot;
        public uint TextureGpuGen;
        public int NormalTexGpuSlot;
        public uint NormalTexGpuGen;
        public int MrTexGpuSlot;
        public uint MrTexGpuGen;
        public int OcclusionTexGpuSlot;
        public uint OcclusionTexGpuGen;
        public int EmissiveTexGpuSlot;
        public uint EmissiveTexGpuGen;
        public ShaderHandle Shader;
        public MaterialAlphaMode AlphaMode;
        public byte DoubleSided;
        public Instance3DGpu Instance;
    }

    private struct TextSortItem
    {
        public int TextIndex;
        public int AtlasTexGpuSlot;
        public uint AtlasTexGpuGen;
        public ShaderHandle Shader;
        public float ViewDepth;
        public short OverlayOrder;
        public byte Bucket; // 0 = World (DepthTest != 0), 1 = Overlay (DepthTest == 0)
        public byte DepthTest;
        public byte HasClipRect;
        public Vec4 ClipRect;
    }

    private struct SpriteSortKey
    {
        public float ViewDepth;
        public uint ShaderRaw;
        public int TextureGpuSlot;
        public uint TextureGpuGen;
        public int OriginalIndex;
        public short OverlayOrder;
        public SpriteBlendMode BlendMode;
        public byte Bucket; // 0 = World AlphaCutout, 1 = World Transparent, 2 = Overlay/HUD (DepthTest == 0)
    }

    private struct SpriteSortItem
    {
        public SpriteSortKey Key;
        public ShaderHandle Shader;
        public byte DepthTest;
        public byte HasClipRect;
        public Vec4 ClipRect;
        public SpriteGpuInstance Instance;
    }

    /// <summary>
    /// Uploads any newly loaded meshes & textures to GPU VRAM.
    /// Must be called on the Main / Render Thread (at startup, after SceneSystem.LoadScene, or in single-threaded RenderFrame).
    /// </summary>
    public static void UploadPendingAssets(ref GpuContext gpu, ref EngineWorld world)
    {
        if (gpu.Initialized == 0)
        {
            return;
        }

        for (int i = 0; i < world.Assets.MaxMeshes; i++)
        {
            if (world.Assets.MeshAlive[i] != 0 && world.Assets.Meshes[i].GpuSlot < 0)
            {
                GpuSystem.EnsureMeshUploaded(ref gpu, ref world.Assets.Meshes[i]);
            }
        }
        // Re-sync any dynamic font atlas whose GPU UploadedAtlasVersion fell behind CPU AtlasVersion (e.g. skipped/flushed packet)
        for (int i = 0; i < world.Assets.MaxFonts; i++)
        {
            if (world.Assets.FontAlive[i] != 0)
            {
                ref FontAssetData f = ref world.Assets.Fonts[i];
                TextureAssetData* atlas = AssetSystem.TryGetTexture(in world.Assets, f.AtlasTexture);
                if (atlas != null && atlas->GpuSlot >= 0 &&
                    IsTextureSlotValid(in gpu, atlas->GpuSlot, atlas->GpuSlotGen) &&
                    f.AtlasVersion != 0u &&
                    gpu.Textures[atlas->GpuSlot].UploadedAtlasVersion != f.AtlasVersion)
                {
                    atlas->NeedsGpuReupload = 1;
                }
            }
        }

        for (int i = 0; i < world.Assets.MaxTextures; i++)
        {
            if (world.Assets.TextureAlive[i] != 0 && (world.Assets.Textures[i].GpuSlot < 0 || world.Assets.Textures[i].NeedsGpuReupload != 0))
            {
                GpuSystem.EnsureTextureUploaded(ref gpu, ref world.Assets.Textures[i]);
            }
        }

        for (int i = 0; i < world.Assets.MaxFonts; i++)
        {
            if (world.Assets.FontAlive[i] != 0)
            {
                ref FontAssetData f = ref world.Assets.Fonts[i];
                TextureAssetData* atlas = AssetSystem.TryGetTexture(in world.Assets, f.AtlasTexture);
                if (atlas != null && atlas->GpuSlot >= 0 && atlas->NeedsGpuReupload == 0 &&
                    IsTextureSlotValid(in gpu, atlas->GpuSlot, atlas->GpuSlotGen))
                {
                    if (f.AtlasVersion != 0u)
                    {
                        gpu.Textures[atlas->GpuSlot].UploadedAtlasVersion = f.AtlasVersion;
                    }

                    if (f.AtlasDirty != 0)
                    {
                        f.AtlasDirty = 0;
                        f.DirtyMinY = 0;
                        f.DirtyMaxY = 0;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Phase 1 (Logic Thread — pure CPU, ZERO SDL/GPU calls, ZERO GC allocations):
    /// Frustum-culls, deterministically sorts, lays out SDF text, and packs all cameras into a
    /// self-contained immutable RenderPacket backed by packetArena (EngineAllocators.Frame).
    /// </summary>
    public static void ExtractRenderPacket(
        in RenderShaderDefaults shaders,
        in EngineWorld world,
        in SceneLighting lighting,
        ref LinearArena packetArena,
        ref LinearArena scratchArena,
        out RenderPacket packet,
        FrameProfiler* profiler = null,
        LogState* log = null)
    {
        PostFxSettings disabled = PostFxSettings.Disabled;
        ExtractRenderPacket(in shaders, in world, in lighting, in disabled, ref packetArena, ref scratchArena, out packet, profiler, log);
    }

    /// <summary>
    /// Phase 1 overload with Post-FX configuration (HDR scene target, Bloom, Tone-Mapping, and optional custom fullscreen Post-FX shader).
    /// </summary>
    public static void ExtractRenderPacket(
        in RenderShaderDefaults shaders,
        in EngineWorld world,
        in SceneLighting lighting,
        in PostFxSettings postFx,
        ref LinearArena packetArena,
        ref LinearArena scratchArena,
        out RenderPacket packet,
        FrameProfiler* profiler = null,
        LogState* log = null)
    {
        int extractScope = profiler != null ? ProfilerSystem.BeginScope(ref *profiler, "Extract") : -1;

        packet = new RenderPacket
        {
            WorldTotalTime = world.TotalTime,
            Lighting = lighting,
            PostFx = postFx,
            Valid = 1,
        };

        RenderStats stats = default;
        var sortedCameras = CameraSystem.GetSortedActiveCameras(in world.Cameras, ref packetArena);
        int camCount = sortedCameras.Length;

        if (camCount == 0)
        {
            packet.PacketArenaUsedBytes = packetArena.Offset;
            packet.ExtractedStats = stats;
            if (extractScope >= 0)
            {
                ProfilerSystem.EndScope(ref *profiler, extractScope);
            }

            return;
        }

        int spriteSlotsPerCam = 0;
        for (int si = 0; si < world.RenderComponents.SpriteCount; si++)
        {
            spriteSlotsPerCam += world.RenderComponents.Sprites[si].DrawMode == SpriteDrawMode.Simple ? 1 : 9;
        }

        int glyphSlotsPerCam = 0;
        for (int ti = 0; ti < world.RenderComponents.TextCount; ti++)
        {
            ref TextData td = ref world.RenderComponents.Texts[ti];
            int textBytes = RenderComponentSystem.GetTextUtf8Length(in world.RenderComponents, in td);
            if (td.Visible == 0 || textBytes <= 0 || td.TypewriterProgress <= 0f)
            {
                continue;
            }

            bool hasShadow = td.ShadowColor.A > 0.01f && (DetMath.Abs(td.ShadowOffset.X) > 1e-4f || DetMath.Abs(td.ShadowOffset.Y) > 1e-4f);
            glyphSlotsPerCam += textBytes * (hasShadow ? 2 : 1);
        }

        var camSnapshots = packetArena.AllocSlice<RenderCameraSnapshot>(camCount);

        // Snapshot skeletal joint palette into packetArena only when it belongs to this exact arena generation
        NativeSlice<Mat4> jointCopy = default;
        int jointLen = world.Animations.FrameJointPalette.Length;
        bool jointPaletteFresh = jointLen > 0 &&
                                 world.Animations.FrameJointPalette.Ptr != null &&
                                 world.Animations.FrameJointPaletteArenaBase == packetArena.BasePtr &&
                                 world.Animations.FrameJointPaletteArenaReset == packetArena.ResetCount;
        if (jointPaletteFresh)
        {
            ulong jBytes64 = (ulong)jointLen * (ulong)sizeof(Mat4);
            if (jBytes64 + 64UL <= packetArena.Remaining)
            {
                jointCopy = packetArena.AllocSlice<Mat4>(jointLen, 64, zeroed: false);
                Buffer.MemoryCopy(world.Animations.FrameJointPalette.Ptr, jointCopy.Ptr, jBytes64, jBytes64);
            }
        }

        bool wantShadows = lighting.ShadowsEnabled != 0 && lighting.SunIntensity > 0.001f && world.RenderComponents.MeshRendererCount > 0;
        int shadowDesired = wantShadows ? Math.Clamp(world.RenderComponents.MeshRendererCount, 0, MaxInstancesPerCategoryCap) : 0;
        int main3DDesired = (int)Math.Clamp((long)world.RenderComponents.MeshRendererCount * camCount, 0L, MaxInstancesPerCategoryCap);
        int cap3D = Math.Clamp(main3DDesired + shadowDesired, 64, MaxInstancesPerCategoryCap);
        int capSprites = (int)Math.Clamp((long)spriteSlotsPerCam * camCount, 64L, MaxInstancesPerCategoryCap);
        int minGlyphCap = world.RenderComponents.TextCount > 0 ? 512 : 128;
        int capGlyphs = (int)Math.Clamp((long)Math.Max(glyphSlotsPerCam, minGlyphCap) * camCount, 128L, MaxInstancesPerCategoryCap);
        int capParticles = (int)Math.Clamp((long)world.Particles.ParticleCount * camCount, 64L, MaxInstancesPerCategoryCap);

        int bat3D = Math.Min(cap3D, 4096);
        int batShadow = wantShadows ? Math.Clamp(world.RenderComponents.MeshRendererCount, 16, 2048) : 0;
        int batSprites = Math.Min(capSprites, 2048);
        int batText = Math.Clamp(Math.Max(64, world.RenderComponents.TextCount * camCount), 64, 4096);
        int batParticles = Math.Clamp(Math.Max(64, world.Particles.ActiveEmitters * camCount), 64, 4096);

        int capRig2DVerts = 0;
        int capRig2DIndices = 0;
        int batRig2D = 0;
        if (world.Rigs.InstanceCount > 0)
        {
            long estVerts = 0;
            long estIndices = 0;
            long estBatches = 0;
            for (int ri = 0; ri < world.Rigs.InstanceCount; ri++)
            {
                ref readonly Rig2DInstanceData inst = ref world.Rigs.Instances[ri];
                if (inst.Visible == 0)
                {
                    continue;
                }

                Rig2DAssetData* asset = Rig2DSystem.TryGetAsset(in world.Rigs, inst.Asset);
                if (asset == null)
                {
                    continue;
                }

                estBatches += Math.Max(1, asset->SlotCount);
                for (int s = 0; s < inst.SlotSliceCount; s++)
                {
                    int attIdx = world.Rigs.SlotStates[inst.SlotSliceStart + s].ActiveAttachmentIndex;
                    if ((uint)attIdx >= (uint)asset->AttachmentCount)
                    {
                        continue;
                    }

                    ref readonly Rig2DAttachmentData att = ref asset->Attachments[attIdx];
                    if (att.Kind == Rig2DAttachmentKind.WeightedMesh)
                    {
                        estVerts += att.VertexCount;
                        estIndices += att.IndexCount;
                    }
                    else if (att.Kind == Rig2DAttachmentKind.Region || att.Kind == Rig2DAttachmentKind.Sequence)
                    {
                        estVerts += 4;
                        estIndices += 6;
                    }
                }
            }
            if (estVerts > 0 && estIndices > 0)
            {
                capRig2DVerts = (int)Math.Clamp(estVerts * camCount, 64L, 131072L);
                capRig2DIndices = (int)Math.Clamp(estIndices * camCount, 96L, 393216L);
                batRig2D = (int)Math.Clamp(estBatches * camCount, 16L, 4096L);
            }
        }

        // Bound packet list allocations cleanly to remaining packetArena space so large scenes never throw LinearArena overflow
        FitPacketCapsToArenaBudget(
            packetArena.Remaining,
            wantShadows,
            ref cap3D, ref bat3D, ref batShadow,
            ref capSprites, ref batSprites,
            ref capRig2DVerts, ref capRig2DIndices, ref batRig2D,
            ref capGlyphs, ref batText,
            ref capParticles, ref batParticles);

        var allInstances3D = cap3D > 0 ? NativeList<Instance3DGpu>.CreateInArena(ref packetArena, cap3D, 64) : default;
        var allBatches3D = bat3D > 0 ? NativeList<Batch3DCmd>.CreateInArena(ref packetArena, bat3D, 16) : default;
        var shadowBatches3D = (wantShadows && batShadow > 0)
            ? NativeList<Batch3DCmd>.CreateInArena(ref packetArena, batShadow, 16)
            : default;
        var allSprites = capSprites > 0 ? NativeList<SpriteGpuInstance>.CreateInArena(ref packetArena, capSprites, 64) : default;
        var allSpriteBatches = batSprites > 0 ? NativeList<SpriteBatchCmd>.CreateInArena(ref packetArena, batSprites, 16) : default;
        var allRig2DVerts = capRig2DVerts > 0 ? NativeList<Rig2DVertexGpu>.CreateInArena(ref packetArena, capRig2DVerts, 64) : default;
        var allRig2DIndices = capRig2DIndices > 0 ? NativeList<uint>.CreateInArena(ref packetArena, capRig2DIndices, 64) : default;
        var allRig2DBatches = batRig2D > 0 ? NativeList<Rig2DBatchCmd>.CreateInArena(ref packetArena, batRig2D, 16) : default;
        var allGlyphs = capGlyphs > 0 ? NativeList<GlyphGpuInstance>.CreateInArena(ref packetArena, capGlyphs, 64) : default;
        var allTextBatches = batText > 0 ? NativeList<TextBatchCmd>.CreateInArena(ref packetArena, batText, 16) : default;
        var allParticles = capParticles > 0 ? NativeList<ParticleGpuInstance>.CreateInArena(ref packetArena, capParticles, 64) : default;
        var allParticleBatches = batParticles > 0 ? NativeList<ParticleBatchCmd>.CreateInArena(ref packetArena, batParticles, 16) : default;

        bool rig2DDeformFresh = world.Rigs.FrameDeformDeltas.Length > 0 &&
                                world.Rigs.FrameDeformDeltas.Ptr != null &&
                                world.Rigs.FrameDeformArenaBase == packetArena.BasePtr &&
                                world.Rigs.FrameDeformArenaReset == packetArena.ResetCount;

        int availableJointCount = jointCopy.Length;

        // Gather directional shadow casters FIRST with a dedicated reserved share so multi-camera gathering never starves shadows
        if (wantShadows && allInstances3D.Capacity > 0 && shadowBatches3D.Capacity > 0)
        {
            uint sSize = lighting.ShadowMapSize >= 256u ? Math.Min(lighting.ShadowMapSize, 4096u) : 2048u;
            packet.ShadowMapSize = sSize;
            packet.ShadowLightViewProj = ComputeDirectionalLightViewProj(in lighting, sSize);
            int fairShare = Math.Max(64, allInstances3D.Capacity / (camCount + 1));
            int shadowInstanceLimit = main3DDesired > 0
                ? Math.Min(allInstances3D.Capacity, Math.Min(shadowDesired, fairShare))
                : allInstances3D.Capacity;
            GatherShadowCasters3D(in world, in lighting, availableJointCount, shadowInstanceLimit, ref scratchArena, ref allInstances3D, ref shadowBatches3D, log);
            packet.ShadowsActive = (byte)(shadowBatches3D.Count > 0 ? 1 : 0);
        }

        for (int ci = 0; ci < camCount; ci++)
        {
            CameraData* camPtr = CameraSystem.TryGetPtr(in world.Cameras, sortedCameras[ci]);
            if (camPtr == null)
            {
                continue;
            }

            ref CameraData cam = ref *camPtr;

            ref RenderCameraSnapshot snap = ref camSnapshots[ci];
            snap.DepthOrder = cam.DepthOrder;
            snap.ViewportRect = cam.ViewportRect;
            snap.ClearColor = cam.ClearColor;
            snap.ClearFlags = cam.ClearFlags;
            snap.ShakenPosition = cam.ShakenPosition;
            snap.Right = cam.Right;
            snap.CameraUp = cam.CameraUp;
            snap.ViewProjMatrix = cam.ViewProjMatrix;

            // 1A. Gather & Batch 3D Meshes
            snap.Batch3DStart = allBatches3D.Count;
            GatherAndBatch3D(in shaders, in world, in cam, availableJointCount, ref scratchArena, ref allInstances3D, ref allBatches3D, ref stats, log);
            snap.Batch3DCount = allBatches3D.Count - snap.Batch3DStart;

            // 1B. Gather & Batch 2D Sprites in 3D/HUD
            snap.SpriteBatchStart = allSpriteBatches.Count;
            GatherAndBatchSprites(in shaders, in world, in cam, ref scratchArena, ref allSprites, ref allSpriteBatches, ref stats, log);
            snap.SpriteBatchCount = allSpriteBatches.Count - snap.SpriteBatchStart;

            // 1B2. Gather & Batch Rig2D Skeletal Meshes
            snap.Rig2DBatchStart = allRig2DBatches.Count;
            if (world.Rigs.InstanceCount > 0 && allRig2DVerts.Capacity > 0 && allRig2DIndices.Capacity > 0 && allRig2DBatches.Capacity > 0)
            {
                GatherAndBatchRig2D(in shaders, in world, in cam, rig2DDeformFresh, ref scratchArena, ref allRig2DVerts, ref allRig2DIndices, ref allRig2DBatches, ref stats, log);
            }

            snap.Rig2DBatchCount = allRig2DBatches.Count - snap.Rig2DBatchStart;

            // 1C. Gather, Layout & Batch Advanced SDF Text
            snap.TextBatchStart = allTextBatches.Count;
            GatherAndBatchText(in shaders, in world, in cam, ref scratchArena, ref allGlyphs, ref allTextBatches, ref stats, log);
            snap.TextBatchCount = allTextBatches.Count - snap.TextBatchStart;

            // 1D. Gather & Batch SoA Particles
            snap.ParticleBatchStart = allParticleBatches.Count;
            GatherAndBatchParticles(in shaders, in world, in cam, ref scratchArena, ref allParticles, ref allParticleBatches, ref stats, log);
            snap.ParticleBatchCount = allParticleBatches.Count - snap.ParticleBatchStart;
        }

        // Snapshot any dynamically baked Unicode SDF font atlas dirty row bands into packetArena (race-free 2-thread upload!)
        NativeList<TextureSubUploadCmd> texUploads = default;
        int dirtyFontCount = 0;
        for (int fi = 0; fi < world.Assets.MaxFonts; fi++)
        {
            if (world.Assets.FontAlive[fi] != 0 && world.Assets.Fonts[fi].AtlasDirty != 0)
            {
                dirtyFontCount++;
            }
        }

        if (dirtyFontCount > 0 && packetArena.Remaining >= (nuint)(dirtyFontCount * sizeof(TextureSubUploadCmd) + 64))
        {
            texUploads = NativeList<TextureSubUploadCmd>.CreateInArena(ref packetArena, dirtyFontCount, 16);
            for (int fi = 0; fi < world.Assets.MaxFonts; fi++)
            {
                if (world.Assets.FontAlive[fi] == 0)
                {
                    continue;
                }

                FontAssetData* f = world.Assets.Fonts + fi;
                if (f->AtlasDirty == 0)
                {
                    continue;
                }

                TextureAssetData* atlas = AssetSystem.TryGetTexture(in world.Assets, f->AtlasTexture);
                if (atlas == null || atlas->GpuSlot < 0 || atlas->Pixels == null || f->AtlasWidth <= 0 || f->AtlasHeight <= 0)
                {
                    continue;
                }

                int minY = Math.Clamp(f->DirtyMinY, 0, f->AtlasHeight);
                int maxY = Math.Clamp(f->DirtyMaxY, minY, f->AtlasHeight);
                int rows = maxY - minY;
                if (rows <= 0)
                {
                    f->AtlasDirty = 0;
                    atlas->NeedsGpuReupload = 0;
                    continue;
                }

                long byteLen64 = (long)rows * f->AtlasWidth;
                if (byteLen64 > 0 && byteLen64 <= int.MaxValue && (ulong)byteLen64 + 64UL <= packetArena.Remaining)
                {
                    byte* copyPixels = packetArena.AllocUninitialized<byte>((int)byteLen64, 16);
                    Buffer.MemoryCopy(atlas->Pixels + (nint)minY * f->AtlasWidth, copyPixels, byteLen64, byteLen64);
                    texUploads.Add(new TextureSubUploadCmd
                    {
                        TextureGpuSlot = atlas->GpuSlot,
                        TextureGpuGen = atlas->GpuSlotGen,
                        TargetAtlasVersion = f->AtlasVersion,
                        Pixels = copyPixels,
                        ByteCount = (int)byteLen64,
                        DestX = 0,
                        DestY = minY,
                        Width = f->AtlasWidth,
                        Height = rows,
                    });
                    f->AtlasDirty = 0;
                    f->DirtyMinY = 0;
                    f->DirtyMaxY = 0;
                    atlas->NeedsGpuReupload = 0;
                }
            }
        }

        packet.Cameras = camSnapshots;
        packet.Instances3D = allInstances3D;
        packet.Batches3D = allBatches3D;
        packet.ShadowBatches3D = shadowBatches3D;
        packet.JointPalette = jointCopy;
        packet.Sprites = allSprites;
        packet.SpriteBatches = allSpriteBatches;
        packet.Rig2DVertices = allRig2DVerts;
        packet.Rig2DIndices = allRig2DIndices;
        packet.Rig2DBatches = allRig2DBatches;
        packet.Glyphs = allGlyphs;
        packet.TextBatches = allTextBatches;
        packet.Particles = allParticles;
        packet.ParticleBatches = allParticleBatches;
        packet.TextureUploads = texUploads;
        packet.ExtractedStats = stats;
        packet.PacketArenaUsedBytes = packetArena.Offset;

        if (extractScope >= 0)
        {
            ProfilerSystem.EndScope(ref *profiler, extractScope);
        }
    }

    /// <summary>
    /// Phase 2 (Main / Render Thread ONLY):
    /// Consumes an immutable RenderPacket (zero reads from EngineWorld!), uploads dynamic buffers in ONE CopyPass,
    /// records state-deduplicated multi-camera RenderPasses with proper depth target cycling &amp; pipeline-first binds,
    /// submits to SDL3_gpu, and returns exact Render Thread CPU &amp; GPU timings.
    /// </summary>
    public static RenderSubmitTimings SubmitRenderPacket(
        ref GpuContext gpu,
        in RenderPacket packet,
        bool captureToOffscreen = false,
        bool measureGpuWithFence = true)
    {
        return SubmitRenderPacket(
            ref gpu,
            in packet,
            captureToOffscreen,
            measureGpuWithFence,
            presentToSwapchain: !captureToOffscreen,
            overrideTargetWidth: 0u,
            overrideTargetHeight: 0u);
    }

    /// <summary>
    /// Phase 2 (Main / Render Thread ONLY) overload with explicit swapchain-present control and target dimension overrides.
    /// Passing <paramref name="captureToOffscreen"/> = <c>false</c> and <paramref name="presentToSwapchain"/> = <c>false</c>
    /// renders the full scene directly into <see cref="GpuContext.SceneColorTexture"/> (with <c>ColorTarget | Sampler</c> usage
    /// and zero CPU readback transfer buffers) without acquiring or presenting the window swapchain.
    /// </summary>
    public static RenderSubmitTimings SubmitRenderPacket(
        ref GpuContext gpu,
        in RenderPacket packet,
        bool captureToOffscreen,
        bool measureGpuWithFence,
        bool presentToSwapchain,
        uint overrideTargetWidth = 0,
        uint overrideTargetHeight = 0)
    {
        const uint MaxOverrideTargetExtent = 8192u;

        RenderSubmitTimings timings = default;
        if (gpu.Initialized == 0 || gpu.Device == nint.Zero || packet.Valid == 0)
        {
            return timings;
        }

        // 1. Determine render target dimensions & offscreen color target.
        //    Rendering to an offscreen SceneColorTexture on cmdRender and blitting to the swapchain on a separate
        //    cmdPresent completely decouples pure GPU execution time from swapchain VSync Present wait (~16ms)!
        bool shouldPresent = presentToSwapchain && !captureToOffscreen;
        uint targetW;
        uint targetH;
        nint colorTarget;

        if (captureToOffscreen)
        {
            if (overrideTargetWidth > 0u && overrideTargetHeight > 0u)
            {
                targetW = Math.Clamp(overrideTargetWidth, 1u, MaxOverrideTargetExtent);
                targetH = Math.Clamp(overrideTargetHeight, 1u, MaxOverrideTargetExtent);
            }
            else
            {
                targetW = gpu.CaptureWidth > 0 ? gpu.CaptureWidth : 1280u;
                targetH = gpu.CaptureHeight > 0 ? gpu.CaptureHeight : 720u;
            }

            GpuSystem.EnsureCaptureTarget(ref gpu, targetW, targetH);
            colorTarget = gpu.CaptureColorTexture;
        }
        else if (overrideTargetWidth > 0u && overrideTargetHeight > 0u)
        {
            targetW = Math.Clamp(overrideTargetWidth, 1u, MaxOverrideTargetExtent);
            targetH = Math.Clamp(overrideTargetHeight, 1u, MaxOverrideTargetExtent);
            GpuSystem.EnsureSceneColorTarget(ref gpu, targetW, targetH);
            colorTarget = gpu.SceneColorTexture;
        }
        else
        {
            if (gpu.Window == nint.Zero || (SDL.GetWindowFlags(gpu.Window) & SDL.WindowFlags.Minimized) != 0)
            {
                if (packet.TextureUploads.Count > 0)
                {
                    FlushTextureSubUploadsStandalone(ref gpu, in packet.TextureUploads);
                }

                return timings;
            }

            SDL.GetWindowSizeInPixels(gpu.Window, out int pw, out int ph);
            if (pw <= 0 || ph <= 0)
            {
                if (packet.TextureUploads.Count > 0)
                {
                    FlushTextureSubUploadsStandalone(ref gpu, in packet.TextureUploads);
                }

                return timings; // Minimized window
            }

            targetW = (uint)pw;
            targetH = (uint)ph;
            GpuSystem.EnsureSceneColorTarget(ref gpu, targetW, targetH);
            colorTarget = gpu.SceneColorTexture;
        }

        if (colorTarget == nint.Zero)
        {
            if (packet.TextureUploads.Count > 0)
            {
                FlushTextureSubUploadsStandalone(ref gpu, in packet.TextureUploads);
            }

            return timings;
        }

        long renderCpuStart = Stopwatch.GetTimestamp();
        GpuSystem.EnsureDepthTexture(ref gpu, targetW, targetH);
        if (gpu.DepthTexture == nint.Zero)
        {
            if (packet.TextureUploads.Count > 0)
            {
                FlushTextureSubUploadsStandalone(ref gpu, in packet.TextureUploads);
            }

            return timings;
        }

        nint cmd = SDL.AcquireGPUCommandBuffer(gpu.Device);
        if (cmd == nint.Zero)
        {
            return timings;
        }

        RenderStats stats = packet.ExtractedStats;
        stats.FrameArenaUsedBytes = packet.PacketArenaUsedBytes;

        if (packet.Cameras.Length == 0)
        {
            if (packet.TextureUploads.Count > 0)
            {
                FlushTextureSubUploadsRange(ref gpu, cmd, in packet.TextureUploads, 0);
            }

            var ct = new SDL.GPUColorTargetInfo
            {
                Texture = colorTarget,
                ClearColor = new SDL.FColor { R = 0.05f, G = 0.07f, B = 0.12f, A = 1f },
                LoadOp = SDL.GPULoadOp.Clear,
                StoreOp = SDL.GPUStoreOp.Store,
                Cycle = true,
            };
            nint rp = SDL.BeginGPURenderPass(cmd, (nint)(&ct), 1, nint.Zero);
            SDL.EndGPURenderPass(rp);
            stats.RenderPasses = 1;
            timings.TotalRenderCpuMs = (Stopwatch.GetTimestamp() - renderCpuStart) * s_ticksToMs;
            SDL.SubmitGPUCommandBuffer(cmd);
            gpu.LastRenderedColorTexture = colorTarget;
            gpu.LastRenderedWidth = targetW;
            gpu.LastRenderedHeight = targetH;
            if (shouldPresent)
            {
                long presentStart = Stopwatch.GetTimestamp();
                PresentSceneColorToSwapchain(in gpu, targetW, targetH);
                timings.GpuWaitTicks += Stopwatch.GetTimestamp() - presentStart;
            }
            GpuSystem.FlushDeferredReleases(ref gpu);
            gpu.LastFrameStats = stats;
            return timings;
        }

        // 2. SINGLE SDL_GPUCopyPass uploading ALL dynamic buffers for the whole frame (cycle: true)!
        long uploadStart = Stopwatch.GetTimestamp();
        if (UploadFrameBuffersInSingleCopyPass(
            ref gpu, cmd,
            in packet.Instances3D,
            in packet.JointPalette,
            in packet.Sprites,
            in packet.Glyphs,
            in packet.Particles,
            in packet.Rig2DVertices,
            in packet.Rig2DIndices,
            in packet.TextureUploads,
            out UploadedFrameCounts uploaded))
        {
            stats.CopyPasses++;
        }
        long uploadEnd = Stopwatch.GetTimestamp();
        timings.UploadMs = (uploadEnd - uploadStart) * s_ticksToMs;

        uint maxInst3D = uploaded.Inst3D;
        uint maxSprites = uploaded.Sprites;
        uint maxGlyphs = uploaded.Glyphs;
        uint maxParticles = uploaded.Particles;
        uint maxRig2DVerts = uploaded.Rig2DVerts;
        uint maxRig2DIndices = uploaded.Rig2DIndices;

        // 3. Execute Directional Sun Shadow Depth Pass (before main scene passes)
        long encodeStart = uploadEnd;
        nint* vStorage3D = stackalloc nint[2] { gpu.Instance3DBuffer, gpu.JointPaletteBuffer };
        nint quadIndexBuf = gpu.QuadIndexBuffer;

        bool shadowsRendered = false;
        if (packet.ShadowsActive != 0 &&
            packet.ShadowBatches3D.Count > 0 &&
            gpu.ShadowMapSupported != 0 &&
            gpu.ShadowPipeline != nint.Zero)
        {
            uint sSize = packet.ShadowMapSize >= 256u ? packet.ShadowMapSize : 2048u;
            if (GpuSystem.EnsureShadowMapTexture(ref gpu, sSize))
            {
                var shadowDepthInfo = new SDL.GPUDepthStencilTargetInfo
                {
                    Texture = gpu.ShadowDepthTexture,
                    ClearDepth = 1.0f,
                    LoadOp = SDL.GPULoadOp.Clear,
                    StoreOp = SDL.GPUStoreOp.Store,
                    StencilLoadOp = SDL.GPULoadOp.DontCare,
                    StencilStoreOp = SDL.GPUStoreOp.DontCare,
                    Cycle = 1,
                };

                nint spass = SDL.BeginGPURenderPass(cmd, nint.Zero, 0, in shadowDepthInfo);
                stats.RenderPasses++;

                var svp = new SDL.GPUViewport
                {
                    X = 0f,
                    Y = 0f,
                    W = sSize,
                    H = sSize,
                    MinDepth = 0f,
                    MaxDepth = 1f,
                };
                SDL.SetGPUViewport(spass, in svp);
                var sScissor = new SDL.Rect { X = 0, Y = 0, W = (int)sSize, H = (int)sSize };
                SDL.SetGPUScissor(spass, in sScissor);

                var sfu = new ShadowFrameUniformsGpu { LightViewProj = packet.ShadowLightViewProj };
                SDL.PushGPUVertexUniformData(cmd, 0, (nint)(&sfu), (uint)sizeof(ShadowFrameUniformsGpu));

                nint sBoundPipe = nint.Zero;
                int sBoundMesh = -1;
                int sBoundTex = int.MinValue;
                uint sBoundTexGen = 0u;
                for (int bi = 0; bi < packet.ShadowBatches3D.Count; bi++)
                {
                    Batch3DCmd b = packet.ShadowBatches3D[bi];
                    if (!IsMeshSlotValid(in gpu, b.MeshGpuSlot, b.MeshGpuGen))
                    {
                        continue;
                    }

                    if (b.BaseInstance >= maxInst3D)
                    {
                        continue;
                    }

                    uint drawInst = Math.Min(b.InstanceCount, maxInst3D - b.BaseInstance);
                    if (drawInst == 0)
                    {
                        continue;
                    }

                    bool isMasked = b.AlphaMode == MaterialAlphaMode.Mask && gpu.ShadowMaskPipeline != nint.Zero;
                    if (isMasked && b.TextureGpuSlot >= 0 && !IsTextureSlotValid(in gpu, b.TextureGpuSlot, b.TextureGpuGen))
                    {
                        continue;
                    }

                    nint sPipe = isMasked
                        ? ((b.DoubleSided != 0 && gpu.ShadowMaskPipelineCullNone != nint.Zero) ? gpu.ShadowMaskPipelineCullNone : gpu.ShadowMaskPipeline)
                        : ((b.DoubleSided != 0 && gpu.ShadowPipelineCullNone != nint.Zero) ? gpu.ShadowPipelineCullNone : gpu.ShadowPipeline);
                    if (sPipe == nint.Zero)
                    {
                        continue;
                    }

                    bool pipeChanged = sPipe != sBoundPipe;
                    bool shadowStateChanged = pipeChanged;
                    if (pipeChanged)
                    {
                        SDL.BindGPUGraphicsPipeline(spass, sPipe);
                        SDL.BindGPUVertexStorageBuffers(spass, 0, new ReadOnlySpan<nint>(vStorage3D, 2), 2);
                        sBoundPipe = sPipe;
                        stats.PipelineBinds++;
                        sBoundTex = int.MinValue;
                        sBoundTexGen = 0u;
                    }

                    if (isMasked && (b.TextureGpuSlot != sBoundTex || b.TextureGpuGen != sBoundTexGen || pipeChanged))
                    {
                        BindFragmentTexture(spass, in gpu, b.TextureGpuSlot, b.TextureGpuGen);
                        sBoundTex = b.TextureGpuSlot;
                        sBoundTexGen = b.TextureGpuGen;
                        shadowStateChanged = true;
                    }

                    if (shadowStateChanged)
                    {
                        stats.SetPassCalls++;
                    }

                    if (b.MeshGpuSlot != sBoundMesh)
                    {
                        ref GpuMeshSlot gm = ref gpu.Meshes[b.MeshGpuSlot];
                        var vbBind = new SDL.GPUBufferBinding { Buffer = gm.VertexBuffer, Offset = 0 };
                        var ibBind = new SDL.GPUBufferBinding { Buffer = gm.IndexBuffer, Offset = 0 };
                        SDL.BindGPUVertexBuffers(spass, 0, (nint)(&vbBind), 1);
                        SDL.BindGPUIndexBuffer(spass, in ibBind, SDL.GPUIndexElementSize.IndexElementSize32Bit);
                        sBoundMesh = b.MeshGpuSlot;
                    }

                    var bu = new BatchUniformsGpu { BaseInstance = b.BaseInstance };
                    SDL.PushGPUVertexUniformData(cmd, 1, (nint)(&bu), (uint)sizeof(BatchUniformsGpu));

                    uint idxCount = gpu.Meshes[b.MeshGpuSlot].IndexCount;
                    SDL.DrawGPUIndexedPrimitives(spass, idxCount, drawInst, 0, 0, 0);
                    stats.ShadowDrawCalls++;
                }

                SDL.EndGPURenderPass(spass);
                shadowsRendered = true;
            }
        }

        // 4. Execute RenderPass per camera in DepthOrder (with optional HDR + Bloom + Post-FX composite before UI cameras)
        bool wantPostFx = packet.PostFx.Enabled != 0 && gpu.BuiltinPostFxCompositeShader.IsValid;
        int uiCutoff = packet.PostFx.UiCameraDepthCutoff > 0 ? packet.PostFx.UiCameraDepthCutoff : 50;
        int sceneCamCount = 0;
        if (wantPostFx)
        {
            for (int ci = 0; ci < packet.Cameras.Length; ci++)
            {
                if (packet.Cameras[ci].DepthOrder < uiCutoff)
                {
                    sceneCamCount++;
                }
            }
        }

        bool needBloom = wantPostFx && packet.PostFx.BloomEnabled != 0 && packet.PostFx.BloomIntensity > 1e-4f;
        bool postFxActive = wantPostFx &&
                            sceneCamCount > 0 &&
                            GpuSystem.EnsurePostFxTargets(ref gpu, targetW, targetH, needBloom);

        if (postFxActive)
        {
            bool useHdrPipes = gpu.HdrSupported != 0 && gpu.HdrFormat != gpu.SwapchainFormat;
            int scenePassIdx = 0;
            for (int ci = 0; ci < packet.Cameras.Length; ci++)
            {
                ref readonly RenderCameraSnapshot cam = ref packet.Cameras[ci];
                if (cam.DepthOrder >= uiCutoff)
                {
                    continue;
                }

                RecordCameraPass(
                    ref gpu, cmd, in packet, in cam,
                    scenePassIdx, forceFirstLoadColor: false,
                    gpu.SceneHdrTexture, targetW, targetH,
                    useHdrPipes, hdrOutput: true, shadowsRendered,
                    vStorage3D, quadIndexBuf,
                    maxInst3D, maxSprites, maxGlyphs, maxParticles, maxRig2DVerts, maxRig2DIndices,
                    ref stats);
                scenePassIdx++;
            }

            RecordPostFxPasses(ref gpu, cmd, in packet, colorTarget, targetW, targetH, useHdrPipes, needBloom, ref stats);

            int uiPassIdx = 0;
            for (int ci = 0; ci < packet.Cameras.Length; ci++)
            {
                ref readonly RenderCameraSnapshot cam = ref packet.Cameras[ci];
                if (cam.DepthOrder < uiCutoff)
                {
                    continue;
                }

                RecordCameraPass(
                    ref gpu, cmd, in packet, in cam,
                    uiPassIdx, forceFirstLoadColor: true,
                    colorTarget, targetW, targetH,
                    useHdrPipelines: false, hdrOutput: false, shadowsRendered,
                    vStorage3D, quadIndexBuf,
                    maxInst3D, maxSprites, maxGlyphs, maxParticles, maxRig2DVerts, maxRig2DIndices,
                    ref stats);
                uiPassIdx++;
            }
        }
        else
        {
            for (int ci = 0; ci < packet.Cameras.Length; ci++)
            {
                ref readonly RenderCameraSnapshot cam = ref packet.Cameras[ci];
                RecordCameraPass(
                    ref gpu, cmd, in packet, in cam,
                    ci, forceFirstLoadColor: false,
                    colorTarget, targetW, targetH,
                    useHdrPipelines: false, hdrOutput: false, shadowsRendered,
                    vStorage3D, quadIndexBuf,
                    maxInst3D, maxSprites, maxGlyphs, maxParticles, maxRig2DVerts, maxRig2DIndices,
                    ref stats);
            }
        }

        long encodeEnd = Stopwatch.GetTimestamp();
        timings.EncodeMs = (encodeEnd - encodeStart) * s_ticksToMs;
        timings.TotalRenderCpuMs = (encodeEnd - renderCpuStart) * s_ticksToMs;

        // 4. Submit render command buffer (NO swapchain attached -> measures PURE GPU execution time, zero VSync wait!).
        //    Wait on a leading queue barrier fence BEFORE starting the GPU timer so any prior frame's VSync Present
        //    on the command queue finishes outside the bracket, leaving (gpuEnd - gpuStart) = pure Copy + Shader GPU ms!
        if (measureGpuWithFence)
        {
            long waitBegin = Stopwatch.GetTimestamp();
            if (shouldPresent)
            {
                nint barrierCmd = SDL.AcquireGPUCommandBuffer(gpu.Device);
                if (barrierCmd != nint.Zero)
                {
                    nint barrierFence = SDL.SubmitGPUCommandBufferAndAcquireFence(barrierCmd);
                    if (barrierFence != nint.Zero)
                    {
                        nint* bf = stackalloc nint[1] { barrierFence };
                        SDL.WaitForGPUFences(gpu.Device, true, (nint)bf, 1);
                        SDL.ReleaseGPUFence(gpu.Device, barrierFence);
                    }
                }
            }

            long gpuStart = Stopwatch.GetTimestamp();
            nint fence = SDL.SubmitGPUCommandBufferAndAcquireFence(cmd);
            if (fence != nint.Zero)
            {
                nint* fArr = stackalloc nint[1] { fence };
                SDL.WaitForGPUFences(gpu.Device, true, (nint)fArr, 1);
                SDL.ReleaseGPUFence(gpu.Device, fence);
            }
            long gpuEnd = Stopwatch.GetTimestamp();
            timings.GpuWaitTicks = gpuEnd - waitBegin;
            timings.GpuMs = (gpuEnd - gpuStart) * s_ticksToMs;
        }
        else
        {
            SDL.SubmitGPUCommandBuffer(cmd);
        }

        gpu.LastRenderedColorTexture = colorTarget;
        gpu.LastRenderedWidth = targetW;
        gpu.LastRenderedHeight = targetH;

        // 5. Blit offscreen SceneColorTexture -> swapchain & Present on a separate command buffer
        //    so VSync / monitor refresh wait NEVER pollutes GPU or Render Thread work measurements!
        if (shouldPresent)
        {
            long presentStart = Stopwatch.GetTimestamp();
            PresentSceneColorToSwapchain(in gpu, targetW, targetH);
            timings.GpuWaitTicks += Stopwatch.GetTimestamp() - presentStart;
        }

        // 6. Safely drain any deferred GPU releases queued during Logic Thread bundle unloads
        GpuSystem.FlushDeferredReleases(ref gpu);

        gpu.LastFrameStats = stats;
        return timings;
    }

    private static void RecordCameraPass(
        ref GpuContext gpu,
        nint cmd,
        in RenderPacket packet,
        in RenderCameraSnapshot cam,
        int passIndexInTarget,
        bool forceFirstLoadColor,
        nint colorTarget,
        uint targetW,
        uint targetH,
        bool useHdrPipelines,
        bool hdrOutput,
        bool shadowsRendered,
        nint* vStorage3D,
        nint quadIndexBuf,
        uint maxInst3D,
        uint maxSprites,
        uint maxGlyphs,
        uint maxParticles,
        uint maxRig2DVerts,
        uint maxRig2DIndices,
        ref RenderStats stats)
    {
        bool validViewport = TryComputeClampedViewport(cam.ViewportRect, targetW, targetH, out SDL.GPUViewport vp, out SDL.Rect scissor);
        bool isFullViewport = validViewport && scissor.X == 0 && scissor.Y == 0 && scissor.W == (int)targetW && scissor.H == (int)targetH;

        bool isFirstClear = passIndexInTarget == 0 && !forceFirstLoadColor;
        SDL.GPULoadOp colorLoad = (isFirstClear || (cam.ClearFlags == CameraClearFlags.SolidColor && isFullViewport))
            ? SDL.GPULoadOp.Clear : SDL.GPULoadOp.Load;
        SDL.GPULoadOp depthLoad = (isFirstClear || cam.ClearFlags == CameraClearFlags.SolidColor || cam.ClearFlags == CameraClearFlags.DepthOnly)
            ? SDL.GPULoadOp.Clear : SDL.GPULoadOp.Load;

        if (!validViewport && colorLoad == SDL.GPULoadOp.Load && depthLoad == SDL.GPULoadOp.Load)
        {
            return;
        }

        var colorInfo = new SDL.GPUColorTargetInfo
        {
            Texture = colorTarget,
            ClearColor = new SDL.FColor { R = cam.ClearColor.R, G = cam.ClearColor.G, B = cam.ClearColor.B, A = cam.ClearColor.A },
            LoadOp = colorLoad,
            StoreOp = SDL.GPUStoreOp.Store,
            Cycle = isFirstClear && (colorLoad == SDL.GPULoadOp.Clear),
        };
        var depthInfo = new SDL.GPUDepthStencilTargetInfo
        {
            Texture = gpu.DepthTexture,
            ClearDepth = 1.0f,
            LoadOp = depthLoad,
            StoreOp = SDL.GPUStoreOp.Store,
            StencilLoadOp = SDL.GPULoadOp.DontCare,
            StencilStoreOp = SDL.GPUStoreOp.DontCare,
            Cycle = (byte)((isFirstClear && (depthLoad == SDL.GPULoadOp.Clear)) ? 1 : 0),
        };

        nint pass = SDL.BeginGPURenderPass(cmd, (nint)(&colorInfo), 1, in depthInfo);
        stats.RenderPasses++;

        if (!validViewport)
        {
            SDL.EndGPURenderPass(pass);
            return;
        }

        SDL.SetGPUViewport(pass, in vp);
        SDL.SetGPUScissor(pass, in scissor);
        SDL.Rect activeScissor = scissor;
        Mat4 camViewProj = cam.ViewProjMatrix;

        bool ApplyBatchScissor(byte hasClip, in Vec4 clipRect)
        {
            SDL.Rect desired;
            if (hasClip == 0)
            {
                desired = scissor;
            }
            else
            {
                if (!TryComputeClipScissor(in camViewProj, in vp, in scissor, in clipRect, out desired))
                {
                    return false;
                }
            }

            if (desired.X != activeScissor.X ||
                desired.Y != activeScissor.Y ||
                desired.W != activeScissor.W ||
                desired.H != activeScissor.H)
            {
                SDL.SetGPUScissor(pass, in desired);
                activeScissor = desired;
            }

            return true;
        }

        nint boundPipeline = nint.Zero;
        nint boundStorage0 = nint.Zero;
        int boundMeshSlot = -1;
        int boundTexSlot = int.MinValue;
        uint boundTexGen = 0u;
        int boundNormalSlot = int.MinValue;
        uint boundNormalGen = 0u;
        int boundMrSlot = int.MinValue;
        uint boundMrGen = 0u;
        int boundOccSlot = int.MinValue;
        uint boundOccGen = 0u;
        int boundEmissiveSlot = int.MinValue;
        uint boundEmissiveGen = 0u;
        int boundSamplerCount = -1;
        bool quadIndexBound = false;

        void EnsureQuadIndexBound()
        {
            if (quadIndexBound)
            {
                return;
            }

            var qib = new SDL.GPUBufferBinding { Buffer = quadIndexBuf, Offset = 0 };
            SDL.BindGPUIndexBuffer(pass, in qib, SDL.GPUIndexElementSize.IndexElementSize32Bit);
            quadIndexBound = true;
            boundMeshSlot = -1;
        }

        // --- Draw 3D Instanced Batches ---
        if (cam.Batch3DCount > 0)
        {
            var fu = BuildFrameUniforms(in cam, in packet, shadowsRendered ? gpu.ShadowMapSize : 0u, hdrOutput);
            SDL.PushGPUVertexUniformData(cmd, 0, (nint)(&fu), (uint)sizeof(FrameUniformsGpu));
            SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&fu), (uint)sizeof(FrameUniformsGpu));

            boundSamplerCount = -1;
            for (int bi = 0; bi < cam.Batch3DCount; bi++)
            {
                Batch3DCmd b = packet.Batches3D[cam.Batch3DStart + bi];
                if (!IsMeshSlotValid(in gpu, b.MeshGpuSlot, b.MeshGpuGen))
                {
                    continue;
                }

                if (b.TextureGpuSlot >= 0 && !IsTextureSlotValid(in gpu, b.TextureGpuSlot, b.TextureGpuGen))
                {
                    continue;
                }

                if (b.BaseInstance >= maxInst3D)
                {
                    continue;
                }

                uint drawInst = Math.Min(b.InstanceCount, maxInst3D - b.BaseInstance);
                if (drawInst == 0)
                {
                    continue;
                }

                ShaderHandle sh = b.Shader.IsValid ? b.Shader : gpu.BuiltinPbrShader;
                GpuShaderSlot* sSlot = ResolveShaderSlot(ref gpu, sh, ShaderVertexLayout.Mesh3D, gpu.BuiltinPbrShader);
                if (sSlot == null)
                {
                    continue;
                }

                if (sSlot->FragmentSamplerCount > 6)
                {
                    if (sSlot->WarnedLayoutMismatch == 0)
                    {
                        sSlot->WarnedLayoutMismatch = 1;
                        if (gpu.Log != null)
                        {
                            LogSystem.Warn(gpu.Log, $"3D Shader {sh} requires {sSlot->FragmentSamplerCount} fragment samplers (> max 6); falling back to builtin PBR shader");
                        }
                    }

                    sSlot = ShaderSystem.TryGetShader(in gpu, gpu.BuiltinPbrShader);
                    if (sSlot == null)
                    {
                        continue;
                    }
                }

                bool passChanged = false;
                nint pipe = Select3DPipeline(sSlot, b.AlphaMode, b.DoubleSided, useHdrPipelines);
                if (pipe == nint.Zero)
                {
                    continue;
                }

                if (pipe != boundPipeline)
                {
                    SDL.BindGPUGraphicsPipeline(pass, pipe);
                    boundPipeline = pipe;
                    stats.PipelineBinds++;
                    passChanged = true;
                }

                if (boundStorage0 != gpu.Instance3DBuffer || passChanged)
                {
                    SDL.BindGPUVertexStorageBuffers(pass, 0, new ReadOnlySpan<nint>(vStorage3D, 2), 2);
                    boundStorage0 = gpu.Instance3DBuffer;
                }

                if (b.MeshGpuSlot != boundMeshSlot)
                {
                    ref GpuMeshSlot gm = ref gpu.Meshes[b.MeshGpuSlot];
                    var vbBind = new SDL.GPUBufferBinding { Buffer = gm.VertexBuffer, Offset = 0 };
                    var ibBind = new SDL.GPUBufferBinding { Buffer = gm.IndexBuffer, Offset = 0 };
                    SDL.BindGPUVertexBuffers(pass, 0, (nint)(&vbBind), 1);
                    SDL.BindGPUIndexBuffer(pass, in ibBind, SDL.GPUIndexElementSize.IndexElementSize32Bit);
                    boundMeshSlot = b.MeshGpuSlot;
                    quadIndexBound = false;
                }

                int neededSamplers = sSlot->FragmentSamplerCount;
                if (neededSamplers >= 1)
                {
                    bool pbrMapsChanged = neededSamplers >= 3 &&
                        (b.NormalTexGpuSlot != boundNormalSlot || b.NormalTexGpuGen != boundNormalGen ||
                         (neededSamplers >= 4 && (b.MrTexGpuSlot != boundMrSlot || b.MrTexGpuGen != boundMrGen)) ||
                         (neededSamplers >= 5 && (b.OcclusionTexGpuSlot != boundOccSlot || b.OcclusionTexGpuGen != boundOccGen)) ||
                         (neededSamplers >= 6 && (b.EmissiveTexGpuSlot != boundEmissiveSlot || b.EmissiveTexGpuGen != boundEmissiveGen)));

                    if (b.TextureGpuSlot != boundTexSlot || b.TextureGpuGen != boundTexGen || pbrMapsChanged || NeededSamplerChanged(boundSamplerCount, neededSamplers) || passChanged)
                    {
                        if (neededSamplers >= 3)
                        {
                            BindFragmentPbrTextures(pass, in gpu, in b, shadowsRendered, neededSamplers);
                            boundNormalSlot = b.NormalTexGpuSlot;
                            boundNormalGen = b.NormalTexGpuGen;
                            boundMrSlot = b.MrTexGpuSlot;
                            boundMrGen = b.MrTexGpuGen;
                            boundOccSlot = b.OcclusionTexGpuSlot;
                            boundOccGen = b.OcclusionTexGpuGen;
                            boundEmissiveSlot = b.EmissiveTexGpuSlot;
                            boundEmissiveGen = b.EmissiveTexGpuGen;
                        }
                        else if (neededSamplers == 2)
                        {
                            BindFragmentTextureAndShadow(pass, in gpu, b.TextureGpuSlot, b.TextureGpuGen, shadowsRendered);
                        }
                        else
                        {
                            BindFragmentTexture(pass, in gpu, b.TextureGpuSlot, b.TextureGpuGen);
                        }

                        boundTexSlot = b.TextureGpuSlot;
                        boundTexGen = b.TextureGpuGen;
                        boundSamplerCount = neededSamplers;
                        passChanged = true;
                    }
                }
                else if (boundSamplerCount != 0)
                {
                    boundTexSlot = int.MinValue;
                    boundTexGen = 0u;
                    boundSamplerCount = 0;
                    passChanged = true;
                }

                if (passChanged)
                {
                    stats.SetPassCalls++;
                }

                var bu = new BatchUniformsGpu { BaseInstance = b.BaseInstance };
                SDL.PushGPUVertexUniformData(cmd, 1, (nint)(&bu), (uint)sizeof(BatchUniformsGpu));

                uint idxCount = gpu.Meshes[b.MeshGpuSlot].IndexCount;
                SDL.DrawGPUIndexedPrimitives(pass, idxCount, drawInst, 0, 0, 0);
                stats.DrawCalls++;
                stats.Triangles += (int)(idxCount / 3 * drawInst);
            }
        }

        // --- Draw 2D Sprites (in 3D World or Screen HUD) ---
        if (cam.SpriteBatchCount > 0)
        {
            EnsureQuadIndexBound();
            var cu = new SimpleCameraUniformsGpu { ViewProj = cam.ViewProjMatrix, CameraPosTime = new Vec4(cam.ShakenPosition, packet.WorldTotalTime) };
            SDL.PushGPUVertexUniformData(cmd, 0, (nint)(&cu), (uint)sizeof(SimpleCameraUniformsGpu));
            SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&cu), (uint)sizeof(SimpleCameraUniformsGpu));
            nint sb = gpu.SpriteInstanceBuffer;
            boundSamplerCount = -1;

            for (int bi = 0; bi < cam.SpriteBatchCount; bi++)
            {
                SpriteBatchCmd b = packet.SpriteBatches[cam.SpriteBatchStart + bi];
                if (b.TextureGpuSlot >= 0 && !IsTextureSlotValid(in gpu, b.TextureGpuSlot, b.TextureGpuGen))
                {
                    continue;
                }

                if (b.BaseInstance >= maxSprites)
                {
                    continue;
                }

                uint drawInst = Math.Min(b.InstanceCount, maxSprites - b.BaseInstance);
                if (drawInst == 0)
                {
                    continue;
                }

                if (!ApplyBatchScissor(b.HasClipRect, in b.ClipRect))
                {
                    continue;
                }

                ShaderHandle sh = b.Shader.IsValid ? b.Shader : gpu.BuiltinSpriteShader;
                GpuShaderSlot* sSlot = ResolveShaderSlot(ref gpu, sh, ShaderVertexLayout.InstancedQuad, gpu.BuiltinSpriteShader, maxFragmentSamplers: 1);
                if (sSlot == null)
                {
                    continue;
                }

                bool passChanged = false;
                nint pipe = SelectQuadPipeline(sSlot, b.BlendMode == SpriteBlendMode.Additive ? 2 : (b.BlendMode == SpriteBlendMode.AlphaCutout ? 0 : 1), b.DepthTest != 0, useHdrPipelines);
                if (pipe == nint.Zero)
                {
                    continue;
                }

                if (pipe != boundPipeline)
                {
                    SDL.BindGPUGraphicsPipeline(pass, pipe);
                    boundPipeline = pipe;
                    stats.PipelineBinds++;
                    passChanged = true;
                }

                if (boundStorage0 != sb || passChanged)
                {
                    SDL.BindGPUVertexStorageBuffers(pass, 0, new ReadOnlySpan<nint>(&sb, 1), 1);
                    boundStorage0 = sb;
                }

                int neededSamplers = sSlot->FragmentSamplerCount;
                if (neededSamplers >= 1)
                {
                    if (b.TextureGpuSlot != boundTexSlot || b.TextureGpuGen != boundTexGen || boundSamplerCount != neededSamplers || passChanged)
                    {
                        BindFragmentTexture(pass, in gpu, b.TextureGpuSlot, b.TextureGpuGen);
                        boundTexSlot = b.TextureGpuSlot;
                        boundTexGen = b.TextureGpuGen;
                        boundSamplerCount = neededSamplers;
                        passChanged = true;
                    }
                }
                else if (boundSamplerCount != 0)
                {
                    boundTexSlot = int.MinValue;
                    boundTexGen = 0u;
                    boundSamplerCount = 0;
                    passChanged = true;
                }

                if (passChanged)
                {
                    stats.SetPassCalls++;
                }

                var bu = new BatchUniformsGpu { BaseInstance = b.BaseInstance };
                SDL.PushGPUVertexUniformData(cmd, 1, (nint)(&bu), (uint)sizeof(BatchUniformsGpu));

                SDL.DrawGPUIndexedPrimitives(pass, 6, drawInst, 0, 0, 0);
                stats.DrawCalls++;
                stats.Triangles += (int)(2 * drawInst);
            }

            ApplyBatchScissor(0, default);
        }

        // --- Draw Batched Rig2D Skeletal Meshes ---
        if (cam.Rig2DBatchCount > 0 &&
            maxRig2DVerts > 0u &&
            maxRig2DVerts == (uint)packet.Rig2DVertices.Count &&
            maxRig2DIndices > 0u &&
            gpu.Rig2DVertexBuffer != nint.Zero &&
            gpu.Rig2DIndexBuffer != nint.Zero)
        {
            var cu = new SimpleCameraUniformsGpu { ViewProj = cam.ViewProjMatrix, CameraPosTime = new Vec4(cam.ShakenPosition, packet.WorldTotalTime) };
            SDL.PushGPUVertexUniformData(cmd, 0, (nint)(&cu), (uint)sizeof(SimpleCameraUniformsGpu));

            bool rig2DBuffersBound = false;
            boundSamplerCount = -1;

            for (int bi = 0; bi < cam.Rig2DBatchCount; bi++)
            {
                Rig2DBatchCmd b = packet.Rig2DBatches[cam.Rig2DBatchStart + bi];
                if (b.TextureGpuSlot >= 0 && !IsTextureSlotValid(in gpu, b.TextureGpuSlot, b.TextureGpuGen))
                {
                    continue;
                }

                if (b.IndexOffset >= maxRig2DIndices)
                {
                    continue;
                }

                uint drawIndices = Math.Min(b.IndexCount, maxRig2DIndices - b.IndexOffset);
                drawIndices -= drawIndices % 3u;
                if (drawIndices == 0u)
                {
                    continue;
                }

                ShaderHandle sh = b.Shader.IsValid ? b.Shader : gpu.BuiltinRig2DShader;
                GpuShaderSlot* sSlot = ResolveShaderSlot(ref gpu, sh, ShaderVertexLayout.Rig2DMesh, gpu.BuiltinRig2DShader);
                if (sSlot == null)
                {
                    continue;
                }

                bool passChanged = false;
                nint pipe = SelectRig2DPipeline(sSlot, b.BlendMode, b.DepthTest != 0, useHdrPipelines);
                if (pipe == nint.Zero)
                {
                    continue;
                }

                if (pipe != boundPipeline)
                {
                    SDL.BindGPUGraphicsPipeline(pass, pipe);
                    boundPipeline = pipe;
                    stats.PipelineBinds++;
                    passChanged = true;
                }

                if (!rig2DBuffersBound || passChanged)
                {
                    var rvb = new SDL.GPUBufferBinding { Buffer = gpu.Rig2DVertexBuffer, Offset = 0 };
                    var rib = new SDL.GPUBufferBinding { Buffer = gpu.Rig2DIndexBuffer, Offset = 0 };
                    SDL.BindGPUVertexBuffers(pass, 0, (nint)(&rvb), 1);
                    SDL.BindGPUIndexBuffer(pass, in rib, SDL.GPUIndexElementSize.IndexElementSize32Bit);
                    rig2DBuffersBound = true;
                    boundMeshSlot = -1;
                    quadIndexBound = false;
                }

                int neededSamplers = sSlot->FragmentSamplerCount;
                if (neededSamplers >= 1)
                {
                    if (b.TextureGpuSlot != boundTexSlot || b.TextureGpuGen != boundTexGen || boundSamplerCount != neededSamplers || passChanged)
                    {
                        BindFragmentTexture(pass, in gpu, b.TextureGpuSlot, b.TextureGpuGen);
                        boundTexSlot = b.TextureGpuSlot;
                        boundTexGen = b.TextureGpuGen;
                        boundSamplerCount = neededSamplers;
                        passChanged = true;
                    }
                }
                else if (boundSamplerCount != 0)
                {
                    boundTexSlot = int.MinValue;
                    boundTexGen = 0u;
                    boundSamplerCount = 0;
                    passChanged = true;
                }

                if (passChanged)
                {
                    stats.SetPassCalls++;
                }

                SDL.DrawGPUIndexedPrimitives(pass, drawIndices, 1, b.IndexOffset, 0, 0);
                stats.DrawCalls++;
                stats.Triangles += (int)(drawIndices / 3u);
            }
        }

        // --- Draw Batched Particles ---
        if (cam.ParticleBatchCount > 0)
        {
            EnsureQuadIndexBound();
            var pu = new ParticleCameraUniformsGpu
            {
                ViewProj = cam.ViewProjMatrix,
                CameraRightTime = new Vec4(cam.Right, packet.WorldTotalTime),
                CameraUpPad = new Vec4(cam.CameraUp, 0f),
            };
            SDL.PushGPUVertexUniformData(cmd, 0, (nint)(&pu), (uint)sizeof(ParticleCameraUniformsGpu));
            SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&pu), (uint)sizeof(ParticleCameraUniformsGpu));
            nint pb = gpu.ParticleInstanceBuffer;
            boundSamplerCount = -1;

            for (int bi = 0; bi < cam.ParticleBatchCount; bi++)
            {
                ParticleBatchCmd b = packet.ParticleBatches[cam.ParticleBatchStart + bi];
                if (b.TextureGpuSlot >= 0 && !IsTextureSlotValid(in gpu, b.TextureGpuSlot, b.TextureGpuGen))
                {
                    continue;
                }

                if (b.BaseInstance >= maxParticles)
                {
                    continue;
                }

                uint drawInst = Math.Min(b.InstanceCount, maxParticles - b.BaseInstance);
                if (drawInst == 0)
                {
                    continue;
                }

                ShaderHandle sh = b.Shader.IsValid ? b.Shader : gpu.BuiltinParticleShader;
                GpuShaderSlot* sSlot = ResolveShaderSlot(ref gpu, sh, ShaderVertexLayout.InstancedQuad, gpu.BuiltinParticleShader, maxFragmentSamplers: 1);
                if (sSlot == null)
                {
                    continue;
                }

                bool passChanged = false;
                nint pipe = SelectQuadPipeline(sSlot, b.BlendMode == ParticleBlendMode.Additive ? 2 : 1, depthTest: true, useHdrPipelines);
                if (pipe == nint.Zero)
                {
                    continue;
                }

                if (pipe != boundPipeline)
                {
                    SDL.BindGPUGraphicsPipeline(pass, pipe);
                    boundPipeline = pipe;
                    stats.PipelineBinds++;
                    passChanged = true;
                }

                if (boundStorage0 != pb || passChanged)
                {
                    SDL.BindGPUVertexStorageBuffers(pass, 0, new ReadOnlySpan<nint>(&pb, 1), 1);
                    boundStorage0 = pb;
                }

                int neededSamplers = sSlot->FragmentSamplerCount;
                if (neededSamplers >= 1)
                {
                    if (b.TextureGpuSlot != boundTexSlot || b.TextureGpuGen != boundTexGen || boundSamplerCount != neededSamplers || passChanged)
                    {
                        BindFragmentTexture(pass, in gpu, b.TextureGpuSlot, b.TextureGpuGen);
                        boundTexSlot = b.TextureGpuSlot;
                        boundTexGen = b.TextureGpuGen;
                        boundSamplerCount = neededSamplers;
                        passChanged = true;
                    }
                }
                else if (boundSamplerCount != 0)
                {
                    boundTexSlot = int.MinValue;
                    boundTexGen = 0u;
                    boundSamplerCount = 0;
                    passChanged = true;
                }

                if (passChanged)
                {
                    stats.SetPassCalls++;
                }

                var bu = new BatchUniformsGpu { BaseInstance = b.BaseInstance };
                SDL.PushGPUVertexUniformData(cmd, 1, (nint)(&bu), (uint)sizeof(BatchUniformsGpu));

                SDL.DrawGPUIndexedPrimitives(pass, 6, drawInst, 0, 0, 0);
                stats.DrawCalls++;
                stats.Triangles += (int)(2 * drawInst);
            }
        }

        // --- Draw Advanced Animated/Shadered SDF Text ---
        if (cam.TextBatchCount > 0)
        {
            EnsureQuadIndexBound();
            var cu = new SimpleCameraUniformsGpu { ViewProj = cam.ViewProjMatrix, CameraPosTime = new Vec4(cam.ShakenPosition, packet.WorldTotalTime) };
            SDL.PushGPUVertexUniformData(cmd, 0, (nint)(&cu), (uint)sizeof(SimpleCameraUniformsGpu));
            SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&cu), (uint)sizeof(SimpleCameraUniformsGpu));
            nint tb = gpu.TextGlyphBuffer;
            boundSamplerCount = -1;

            for (int bi = 0; bi < cam.TextBatchCount; bi++)
            {
                TextBatchCmd b = packet.TextBatches[cam.TextBatchStart + bi];
                if (!IsTextureSlotValid(in gpu, b.AtlasTexGpuSlot, b.AtlasTexGpuGen))
                {
                    continue;
                }

                if (b.BaseInstance >= maxGlyphs)
                {
                    continue;
                }

                uint drawInst = Math.Min(b.InstanceCount, maxGlyphs - b.BaseInstance);
                if (drawInst == 0)
                {
                    continue;
                }

                if (!ApplyBatchScissor(b.HasClipRect, in b.ClipRect))
                {
                    continue;
                }

                ShaderHandle sh = b.Shader.IsValid ? b.Shader : gpu.BuiltinSdfTextShader;
                GpuShaderSlot* sSlot = ResolveShaderSlot(ref gpu, sh, ShaderVertexLayout.InstancedQuad, gpu.BuiltinSdfTextShader, maxFragmentSamplers: 1);
                if (sSlot == null)
                {
                    continue;
                }

                bool passChanged = false;
                nint pipe = SelectQuadPipeline(sSlot, 1, b.DepthTest != 0, useHdrPipelines);
                if (pipe == nint.Zero)
                {
                    continue;
                }

                if (pipe != boundPipeline)
                {
                    SDL.BindGPUGraphicsPipeline(pass, pipe);
                    boundPipeline = pipe;
                    stats.PipelineBinds++;
                    passChanged = true;
                }

                if (boundStorage0 != tb || passChanged)
                {
                    SDL.BindGPUVertexStorageBuffers(pass, 0, new ReadOnlySpan<nint>(&tb, 1), 1);
                    boundStorage0 = tb;
                }

                int neededSamplers = sSlot->FragmentSamplerCount;
                if (neededSamplers >= 1)
                {
                    if (b.AtlasTexGpuSlot != boundTexSlot || b.AtlasTexGpuGen != boundTexGen || boundSamplerCount != neededSamplers || passChanged)
                    {
                        BindFragmentTexture(pass, in gpu, b.AtlasTexGpuSlot, b.AtlasTexGpuGen);
                        boundTexSlot = b.AtlasTexGpuSlot;
                        boundTexGen = b.AtlasTexGpuGen;
                        boundSamplerCount = neededSamplers;
                        passChanged = true;
                    }
                }
                else if (boundSamplerCount != 0)
                {
                    boundTexSlot = int.MinValue;
                    boundTexGen = 0u;
                    boundSamplerCount = 0;
                    passChanged = true;
                }

                if (passChanged)
                {
                    stats.SetPassCalls++;
                }

                var bu = new BatchUniformsGpu { BaseInstance = b.BaseInstance };
                SDL.PushGPUVertexUniformData(cmd, 1, (nint)(&bu), (uint)sizeof(BatchUniformsGpu));

                SDL.DrawGPUIndexedPrimitives(pass, 6, drawInst, 0, 0, 0);
                stats.DrawCalls++;
                stats.Triangles += (int)(2 * drawInst);
            }
        }

        SDL.EndGPURenderPass(pass);
    }

    private static void RecordPostFxPasses(
        ref GpuContext gpu,
        nint cmd,
        in RenderPacket packet,
        nint dstColorTarget,
        uint targetW,
        uint targetH,
        bool useHdrPipes,
        bool needBloom,
        ref RenderStats stats)
    {
        ref readonly PostFxSettings pfx = ref packet.PostFx;
        bool bloomRan = false;

        if (needBloom &&
            gpu.BloomTexA != nint.Zero &&
            gpu.BloomTexB != nint.Zero &&
            gpu.BuiltinPostFxBloomExtractShader.IsValid &&
            gpu.BuiltinPostFxBlurShader.IsValid)
        {
            GpuShaderSlot* extractSlot = ResolveShaderSlot(ref gpu, gpu.BuiltinPostFxBloomExtractShader, ShaderVertexLayout.FullscreenPostFx, gpu.BuiltinPostFxBloomExtractShader);
            GpuShaderSlot* blurSlot = ResolveShaderSlot(ref gpu, gpu.BuiltinPostFxBlurShader, ShaderVertexLayout.FullscreenPostFx, gpu.BuiltinPostFxBlurShader);
            nint extractPipe = extractSlot != null ? (useHdrPipes ? extractSlot->PipelineOpaqueHdr : extractSlot->PipelineOpaque) : nint.Zero;
            nint blurPipe = blurSlot != null ? (useHdrPipes ? blurSlot->PipelineOpaqueHdr : blurSlot->PipelineOpaque) : nint.Zero;

            if (extractPipe != nint.Zero && blurPipe != nint.Zero)
            {
                uint bw = gpu.BloomWidth;
                uint bh = gpu.BloomHeight;
                var bloomVp = new SDL.GPUViewport { X = 0f, Y = 0f, W = bw, H = bh, MinDepth = 0f, MaxDepth = 1f };
                var bloomScissor = new SDL.Rect { X = 0, Y = 0, W = (int)bw, H = (int)bh };

                // 1. Half-res soft-knee bright-pass extract: SceneHdrTexture -> BloomTexA
                var extractCt = new SDL.GPUColorTargetInfo
                {
                    Texture = gpu.BloomTexA,
                    LoadOp = SDL.GPULoadOp.DontCare,
                    StoreOp = SDL.GPUStoreOp.Store,
                    Cycle = true,
                };
                nint ePass = SDL.BeginGPURenderPass(cmd, (nint)(&extractCt), 1, nint.Zero);
                stats.RenderPasses++;
                SDL.SetGPUViewport(ePass, in bloomVp);
                SDL.SetGPUScissor(ePass, in bloomScissor);
                SDL.BindGPUGraphicsPipeline(ePass, extractPipe);
                stats.PipelineBinds++;
                stats.SetPassCalls++;
                var eBind = new SDL.GPUTextureSamplerBinding { Texture = gpu.SceneHdrTexture, Sampler = gpu.SamplerLinearClamp };
                SDL.BindGPUFragmentSamplers(ePass, 0, (nint)(&eBind), 1);
                var eUni = new PostFxBloomExtractUniformsGpu
                {
                    ThresholdKneeTexel = new Vec4(
                        float.IsFinite(pfx.BloomThreshold) ? Math.Max(0f, pfx.BloomThreshold) : 1f,
                        float.IsFinite(pfx.BloomSoftKnee) ? DetMath.Clamp01(pfx.BloomSoftKnee) : 0.5f,
                        1f / targetW,
                        1f / targetH),
                };
                SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&eUni), (uint)sizeof(PostFxBloomExtractUniformsGpu));
                SDL.DrawGPUPrimitives(ePass, 3, 1, 0, 0);
                SDL.EndGPURenderPass(ePass);
                stats.DrawCalls++;
                stats.Triangles++;

                // 2. Separable Gaussian H + V ping-pong blur passes
                int blurPasses = pfx.BloomBlurPasses > 0 ? Math.Min((int)pfx.BloomBlurPasses, 6) : 2;
                float invBw = 1f / Math.Max(1u, bw);
                float invBh = 1f / Math.Max(1u, bh);

                for (int iter = 0; iter < blurPasses; iter++)
                {
                    // Horizontal: BloomTexA -> BloomTexB
                    var hCt = new SDL.GPUColorTargetInfo
                    {
                        Texture = gpu.BloomTexB,
                        LoadOp = SDL.GPULoadOp.DontCare,
                        StoreOp = SDL.GPUStoreOp.Store,
                        Cycle = true,
                    };
                    nint hPass = SDL.BeginGPURenderPass(cmd, (nint)(&hCt), 1, nint.Zero);
                    stats.RenderPasses++;
                    SDL.SetGPUViewport(hPass, in bloomVp);
                    SDL.SetGPUScissor(hPass, in bloomScissor);
                    SDL.BindGPUGraphicsPipeline(hPass, blurPipe);
                    stats.PipelineBinds++;
                    stats.SetPassCalls++;
                    var hBind = new SDL.GPUTextureSamplerBinding { Texture = gpu.BloomTexA, Sampler = gpu.SamplerLinearClamp };
                    SDL.BindGPUFragmentSamplers(hPass, 0, (nint)(&hBind), 1);
                    var hUni = new PostFxBlurUniformsGpu { StepDir = new Vec4(invBw, 0f, 0f, 0f) };
                    SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&hUni), (uint)sizeof(PostFxBlurUniformsGpu));
                    SDL.DrawGPUPrimitives(hPass, 3, 1, 0, 0);
                    SDL.EndGPURenderPass(hPass);
                    stats.DrawCalls++;
                    stats.Triangles++;

                    // Vertical: BloomTexB -> BloomTexA
                    var vCt = new SDL.GPUColorTargetInfo
                    {
                        Texture = gpu.BloomTexA,
                        LoadOp = SDL.GPULoadOp.DontCare,
                        StoreOp = SDL.GPUStoreOp.Store,
                        Cycle = true,
                    };
                    nint vPass = SDL.BeginGPURenderPass(cmd, (nint)(&vCt), 1, nint.Zero);
                    stats.RenderPasses++;
                    SDL.SetGPUViewport(vPass, in bloomVp);
                    SDL.SetGPUScissor(vPass, in bloomScissor);
                    SDL.BindGPUGraphicsPipeline(vPass, blurPipe);
                    stats.PipelineBinds++;
                    stats.SetPassCalls++;
                    var vBind = new SDL.GPUTextureSamplerBinding { Texture = gpu.BloomTexB, Sampler = gpu.SamplerLinearClamp };
                    SDL.BindGPUFragmentSamplers(vPass, 0, (nint)(&vBind), 1);
                    var vUni = new PostFxBlurUniformsGpu { StepDir = new Vec4(0f, invBh, 0f, 0f) };
                    SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&vUni), (uint)sizeof(PostFxBlurUniformsGpu));
                    SDL.DrawGPUPrimitives(vPass, 3, 1, 0, 0);
                    SDL.EndGPURenderPass(vPass);
                    stats.DrawCalls++;
                    stats.Triangles++;
                }

                bloomRan = true;
            }
        }

        // 3. Final Composite (or Custom FullscreenPostFx shader): SceneHdrTexture + BloomTexA -> dstColorTarget (SwapchainFormat)
        ShaderHandle compHandle = pfx.CustomShader.IsValid ? pfx.CustomShader : gpu.BuiltinPostFxCompositeShader;
        GpuShaderSlot* compSlot = ResolveShaderSlot(ref gpu, compHandle, ShaderVertexLayout.FullscreenPostFx, gpu.BuiltinPostFxCompositeShader);
        if (compSlot != null && compSlot->FragmentSamplerCount > 2)
        {
            if (compSlot->WarnedLayoutMismatch == 0)
            {
                compSlot->WarnedLayoutMismatch = 1;
                if (gpu.Log != null)
                {
                    LogSystem.Warn(gpu.Log, $"Custom FullscreenPostFx shader {compHandle} requires {compSlot->FragmentSamplerCount} fragment samplers (> max 2); falling back to builtin Post-FX composite");
                }
            }

            compSlot = ShaderSystem.TryGetShader(in gpu, gpu.BuiltinPostFxCompositeShader);
        }

        if (compSlot == null || compSlot->PipelineOpaque == nint.Zero)
        {
            return;
        }

        var compCt = new SDL.GPUColorTargetInfo
        {
            Texture = dstColorTarget,
            LoadOp = SDL.GPULoadOp.DontCare,
            StoreOp = SDL.GPUStoreOp.Store,
            Cycle = true,
        };
        nint cPass = SDL.BeginGPURenderPass(cmd, (nint)(&compCt), 1, nint.Zero);
        stats.RenderPasses++;

        var fullVp = new SDL.GPUViewport { X = 0f, Y = 0f, W = targetW, H = targetH, MinDepth = 0f, MaxDepth = 1f };
        var fullScissor = new SDL.Rect { X = 0, Y = 0, W = (int)targetW, H = (int)targetH };
        SDL.SetGPUViewport(cPass, in fullVp);
        SDL.SetGPUScissor(cPass, in fullScissor);
        SDL.BindGPUGraphicsPipeline(cPass, compSlot->PipelineOpaque);
        stats.PipelineBinds++;
        stats.SetPassCalls++;

        if (compSlot->FragmentSamplerCount >= 2)
        {
            SDL.GPUTextureSamplerBinding* cBinds = stackalloc SDL.GPUTextureSamplerBinding[2];
            cBinds[0] = new SDL.GPUTextureSamplerBinding { Texture = gpu.SceneHdrTexture, Sampler = gpu.SamplerLinearClamp };
            cBinds[1] = new SDL.GPUTextureSamplerBinding
            {
                Texture = bloomRan ? gpu.BloomTexA : (gpu.DefaultBlackTexture != nint.Zero ? gpu.DefaultBlackTexture : gpu.DefaultWhiteTexture),
                Sampler = gpu.SamplerLinearClamp,
            };
            SDL.BindGPUFragmentSamplers(cPass, 0, (nint)cBinds, 2);
        }
        else if (compSlot->FragmentSamplerCount == 1)
        {
            var cBind = new SDL.GPUTextureSamplerBinding { Texture = gpu.SceneHdrTexture, Sampler = gpu.SamplerLinearClamp };
            SDL.BindGPUFragmentSamplers(cPass, 0, (nint)(&cBind), 1);
        }

        float exposure = float.IsFinite(pfx.Exposure) && pfx.Exposure > 0f ? pfx.Exposure : 1f;
        float gamma = float.IsFinite(pfx.Gamma) && pfx.Gamma > 0.05f ? pfx.Gamma : 1f;
        float bloomInt = bloomRan && float.IsFinite(pfx.BloomIntensity) ? Math.Max(0f, pfx.BloomIntensity) : 0f;
        float sat = float.IsFinite(pfx.Saturation) && pfx.Saturation >= 0f ? pfx.Saturation : 1f;
        float contrast = float.IsFinite(pfx.Contrast) && pfx.Contrast > 0f ? pfx.Contrast : 1f;
        float vigInt = float.IsFinite(pfx.VignetteIntensity) ? DetMath.Clamp01(pfx.VignetteIntensity) : 0f;
        float vigSmooth = float.IsFinite(pfx.VignetteSmoothness) && pfx.VignetteSmoothness > 0.05f ? pfx.VignetteSmoothness : 0.5f;

        var cUni = new PostFxCompositeUniformsGpu
        {
            ExposureGammaBloom = new Vec4(exposure, gamma, bloomInt, (float)(byte)pfx.ToneMap),
            ColorGradeVignette = new Vec4(sat, contrast, vigInt, vigSmooth),
            ScreenTime = new Vec4(targetW, targetH, packet.WorldTotalTime, 0f),
            CustomParams0 = pfx.CustomParams0,
            CustomParams1 = pfx.CustomParams1,
        };
        SDL.PushGPUFragmentUniformData(cmd, 0, (nint)(&cUni), (uint)sizeof(PostFxCompositeUniformsGpu));
        SDL.DrawGPUPrimitives(cPass, 3, 1, 0, 0);
        SDL.EndGPURenderPass(cPass);
        stats.DrawCalls++;
        stats.Triangles++;
    }

    private static GpuShaderSlot* ResolveShaderSlot(
        ref GpuContext gpu,
        ShaderHandle handle,
        ShaderVertexLayout expectedLayout,
        ShaderHandle fallbackHandle,
        byte maxFragmentSamplers = byte.MaxValue)
    {
        GpuShaderSlot* sSlot = ShaderSystem.TryGetShader(in gpu, handle);
        if (sSlot == null)
        {
            return ShaderSystem.TryGetShader(in gpu, fallbackHandle);
        }

        if (sSlot->Layout != expectedLayout)
        {
            if (sSlot->WarnedLayoutMismatch == 0)
            {
                sSlot->WarnedLayoutMismatch = 1;
                if (gpu.Log != null)
                {
                    LogSystem.Warn(gpu.Log, $"Shader {handle} layout mismatch ({sSlot->Layout} != {expectedLayout}); falling back to built-in shader");
                }
            }

            return ShaderSystem.TryGetShader(in gpu, fallbackHandle);
        }

        if (sSlot->FragmentSamplerCount > maxFragmentSamplers)
        {
            if (sSlot->WarnedLayoutMismatch == 0)
            {
                sSlot->WarnedLayoutMismatch = 1;
                if (gpu.Log != null)
                {
                    LogSystem.Warn(gpu.Log, $"Shader {handle} ({expectedLayout}) requires {sSlot->FragmentSamplerCount} fragment samplers (> max {maxFragmentSamplers}); falling back to built-in shader");
                }
            }

            return ShaderSystem.TryGetShader(in gpu, fallbackHandle);
        }

        return sSlot;
    }

    /// <summary>
    /// Blits <see cref="GpuContext.SceneColorTexture"/> to the window swapchain and submits on a dedicated command buffer.
    /// Main / Render Thread ONLY.
    /// </summary>
    public static void PresentSceneColorToSwapchain(in GpuContext gpu, uint srcW, uint srcH)
    {
        if (gpu.Initialized == 0 ||
            gpu.Device == nint.Zero ||
            gpu.Window == nint.Zero ||
            gpu.SceneColorTexture == nint.Zero ||
            gpu.SceneColorWidth == 0u ||
            gpu.SceneColorHeight == 0u ||
            srcW == 0u ||
            srcH == 0u)
        {
            return;
        }

        if ((SDL.GetWindowFlags(gpu.Window) & SDL.WindowFlags.Minimized) != 0)
        {
            return;
        }

        srcW = Math.Min(srcW, gpu.SceneColorWidth);
        srcH = Math.Min(srcH, gpu.SceneColorHeight);

        nint presentCmd = SDL.AcquireGPUCommandBuffer(gpu.Device);
        if (presentCmd == nint.Zero)
        {
            return;
        }

        if (SDL.WaitAndAcquireGPUSwapchainTexture(presentCmd, gpu.Window, out nint swapTex, out uint swapW, out uint swapH) &&
            swapTex != nint.Zero &&
            swapW > 0u &&
            swapH > 0u)
        {
            var blit = new SDL.GPUBlitInfo
            {
                Source = new SDL.GPUBlitRegion
                {
                    Texture = gpu.SceneColorTexture,
                    X = 0,
                    Y = 0,
                    W = srcW,
                    H = srcH,
                },
                Destination = new SDL.GPUBlitRegion
                {
                    Texture = swapTex,
                    X = 0,
                    Y = 0,
                    W = swapW,
                    H = swapH,
                },
                LoadOp = SDL.GPULoadOp.DontCare,
                FlipMode = SDL.FlipMode.None,
                Filter = (srcW == swapW && srcH == swapH) ? SDL.GPUFilter.Nearest : SDL.GPUFilter.Linear,
                Cycle = false,
            };
            SDL.BlitGPUTexture(presentCmd, in blit);
        }

        SDL.SubmitGPUCommandBuffer(presentCmd);
    }

    /// <summary>
    /// Single-threaded convenience entry point combining UploadPendingAssets + ExtractRenderPacket + SubmitRenderPacket.
    /// Useful for offscreen verification (--verify-render) and unit tests; interactive games should use EnginePipelineSystem.
    /// </summary>
    public static void RenderFrame(
        ref GpuContext gpu,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        in SceneLighting lighting,
        bool captureToOffscreen = false,
        FrameProfiler* profiler = null)
    {
        PostFxSettings disabled = PostFxSettings.Disabled;
        RenderFrame(ref gpu, ref world, ref alloc, in lighting, in disabled, captureToOffscreen, profiler);
    }

    /// <summary>
    /// Single-threaded convenience entry point with Post-FX configuration (HDR, Bloom, Tone-Mapping, or custom fullscreen Post-FX shader).
    /// </summary>
    public static void RenderFrame(
        ref GpuContext gpu,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        in SceneLighting lighting,
        in PostFxSettings postFx,
        bool captureToOffscreen = false,
        FrameProfiler* profiler = null)
    {
        RenderFrame(
            ref gpu,
            ref world,
            ref alloc,
            in lighting,
            in postFx,
            captureToOffscreen,
            presentToSwapchain: !captureToOffscreen,
            overrideTargetWidth: 0u,
            overrideTargetHeight: 0u,
            profiler);
    }

    /// <summary>
    /// Single-threaded convenience entry point with Post-FX and explicit swapchain-present / viewport-dimension overrides.
    /// Passing <paramref name="captureToOffscreen"/> = <c>false</c> and <paramref name="presentToSwapchain"/> = <c>false</c>
    /// renders the scene directly into <see cref="GpuContext.SceneColorTexture"/> at the requested dimensions without touching
    /// the swapchain or allocating CPU readback buffers.
    /// </summary>
    public static void RenderFrame(
        ref GpuContext gpu,
        ref EngineWorld world,
        ref EngineAllocators alloc,
        in SceneLighting lighting,
        in PostFxSettings postFx,
        bool captureToOffscreen,
        bool presentToSwapchain,
        uint overrideTargetWidth,
        uint overrideTargetHeight,
        FrameProfiler* profiler = null)
    {
        if (gpu.Initialized == 0)
        {
            return;
        }

        UploadPendingAssets(ref gpu, ref world);
        var shaders = GpuSystem.GetBuiltinShaders(in gpu);
        ExtractRenderPacket(in shaders, in world, in lighting, in postFx, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet, profiler, gpu.Log);

        bool measureGpu = profiler != null && profiler->Enabled != 0 && profiler->MeasureGpuWithFence != 0;
        RenderSubmitTimings t = SubmitRenderPacket(
            ref gpu,
            in packet,
            captureToOffscreen,
            measureGpu,
            presentToSwapchain,
            overrideTargetWidth,
            overrideTargetHeight);

        if (profiler != null && profiler->Enabled != 0)
        {
            ProfilerSystem.RecordRenderTime(ref *profiler, t.TotalRenderCpuMs);
            if (measureGpu)
            {
                ProfilerSystem.RecordGpuTime(ref *profiler, t.GpuMs, t.GpuWaitTicks);
            }
            else if (t.GpuWaitTicks > 0)
            {
                Interlocked.Add(ref profiler->GpuWaitTicks, t.GpuWaitTicks);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMeshSlotValid(in GpuContext gpu, int slot, uint expectedGen)
    {
        if ((uint)slot >= (uint)gpu.MaxMeshes || gpu.Meshes == null || gpu.Meshes[slot].Alive == 0)
        {
            return false;
        }

        return gpu.MeshSlotGens == null || gpu.MeshSlotGens[slot] == expectedGen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTextureSlotValid(in GpuContext gpu, int slot, uint expectedGen)
    {
        if ((uint)slot >= (uint)gpu.MaxTextures || gpu.Textures == null || gpu.Textures[slot].Alive == 0)
        {
            return false;
        }

        return gpu.TextureSlotGens == null || gpu.TextureSlotGens[slot] == expectedGen;
    }

    internal static bool TryComputeClampedViewport(
        Vec4 viewportRect,
        uint targetW,
        uint targetH,
        out SDL.GPUViewport vp,
        out SDL.Rect scissor)
    {
        vp = default;
        scissor = default;
        if (targetW == 0u || targetH == 0u)
        {
            return false;
        }

        if (!float.IsFinite(viewportRect.X) || !float.IsFinite(viewportRect.Y) ||
            !float.IsFinite(viewportRect.Z) || !float.IsFinite(viewportRect.W))
        {
            return false;
        }

        float x0 = Math.Clamp(viewportRect.X * targetW, 0f, (float)targetW);
        float y0 = Math.Clamp(viewportRect.Y * targetH, 0f, (float)targetH);
        float x1 = Math.Clamp((viewportRect.X + viewportRect.Z) * targetW, x0, (float)targetW);
        float y1 = Math.Clamp((viewportRect.Y + viewportRect.W) * targetH, y0, (float)targetH);

        float w = x1 - x0;
        float h = y1 - y0;
        if (w < 1f || h < 1f)
        {
            return false;
        }

        int sx = Math.Clamp((int)MathF.Floor(x0), 0, (int)targetW);
        int sy = Math.Clamp((int)MathF.Floor(y0), 0, (int)targetH);
        int sx1 = Math.Clamp((int)MathF.Ceiling(x1), sx, (int)targetW);
        int sy1 = Math.Clamp((int)MathF.Ceiling(y1), sy, (int)targetH);
        int sw = sx1 - sx;
        int sh = sy1 - sy;
        if (sw < 1 || sh < 1)
        {
            return false;
        }

        vp = new SDL.GPUViewport
        {
            X = x0,
            Y = y0,
            W = w,
            H = h,
            MinDepth = 0f,
            MaxDepth = 1f,
        };
        scissor = new SDL.Rect
        {
            X = sx,
            Y = sy,
            W = sw,
            H = sh,
        };
        return true;
    }

    private static void FitPacketCapsToArenaBudget(
        nuint availBytes,
        bool wantShadows,
        ref int cap3D, ref int bat3D, ref int batShadow,
        ref int capSprites, ref int batSprites,
        ref int capRig2DVerts, ref int capRig2DIndices, ref int batRig2D,
        ref int capGlyphs, ref int batText,
        ref int capParticles, ref int batParticles)
    {
        const ulong AlignSlack = 1536UL;
        static ulong CalcBytes(int c3D, int b3D, int bSh, int cSp, int bSp, int cR2V, int cR2I, int bR2, int cGl, int bTx, int cPt, int bPt)
        {
            return (ulong)c3D * (ulong)sizeof(Instance3DGpu)
                 + (ulong)b3D * (ulong)sizeof(Batch3DCmd)
                 + (ulong)bSh * (ulong)sizeof(Batch3DCmd)
                 + (ulong)cSp * (ulong)sizeof(SpriteGpuInstance)
                 + (ulong)bSp * (ulong)sizeof(SpriteBatchCmd)
                 + (ulong)cR2V * (ulong)sizeof(Rig2DVertexGpu)
                 + (ulong)cR2I * (ulong)sizeof(uint)
                 + (ulong)bR2 * (ulong)sizeof(Rig2DBatchCmd)
                 + (ulong)cGl * (ulong)sizeof(GlyphGpuInstance)
                 + (ulong)bTx * (ulong)sizeof(TextBatchCmd)
                 + (ulong)cPt * (ulong)sizeof(ParticleGpuInstance)
                 + (ulong)bPt * (ulong)sizeof(ParticleBatchCmd)
                 + AlignSlack;
        }

        ulong budget = availBytes;
        ulong needed = CalcBytes(cap3D, bat3D, batShadow, capSprites, batSprites, capRig2DVerts, capRig2DIndices, batRig2D, capGlyphs, batText, capParticles, batParticles);
        if (needed <= budget)
        {
            return;
        }

        if (budget <= AlignSlack)
        {
            cap3D = bat3D = batShadow = capSprites = batSprites = capRig2DVerts = capRig2DIndices = batRig2D = capGlyphs = batText = capParticles = batParticles = 0;
            return;
        }

        double ratio = (double)(budget - AlignSlack) / (double)(needed - AlignSlack);
        for (int iter = 0; iter < 4 && needed > budget; iter++)
        {
            cap3D = Math.Max(0, (int)(cap3D * ratio));
            bat3D = Math.Min(cap3D, Math.Max(0, (int)(bat3D * ratio)));
            batShadow = wantShadows ? Math.Min(cap3D, Math.Max(0, (int)(batShadow * ratio))) : 0;
            capSprites = Math.Max(0, (int)(capSprites * ratio));
            batSprites = Math.Min(capSprites, Math.Max(0, (int)(batSprites * ratio)));
            capRig2DVerts = Math.Max(0, (int)(capRig2DVerts * ratio));
            capRig2DIndices = Math.Max(0, (int)(capRig2DIndices * ratio));
            batRig2D = Math.Max(0, (int)(batRig2D * ratio));
            capGlyphs = Math.Max(0, (int)(capGlyphs * ratio));
            batText = Math.Max(0, (int)(batText * ratio));
            capParticles = Math.Max(0, (int)(capParticles * ratio));
            batParticles = Math.Max(0, (int)(batParticles * ratio));

            needed = CalcBytes(cap3D, bat3D, batShadow, capSprites, batSprites, capRig2DVerts, capRig2DIndices, batRig2D, capGlyphs, batText, capParticles, batParticles);
            if (needed <= budget)
            {
                break;
            }

            ratio = 0.85;
        }

        if (needed > budget)
        {
            cap3D = bat3D = batShadow = capSprites = batSprites = capRig2DVerts = capRig2DIndices = batRig2D = capGlyphs = batText = capParticles = batParticles = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong AlignUpU64(ulong value, ulong alignment)
    {
        ulong mask = alignment - 1UL;
        return (value + mask) & ~mask;
    }

    /// <summary>
    /// Pure element-aligned upload budget calculation bounding all per-frame GPU streams by both
    /// their individual buffer capacities and the shared UploadTransferBuffer capacity.
    /// </summary>
    public static UploadedFrameCounts ComputeUploadBudget(
        int reqInst3D,
        int reqJoints,
        int reqSprites,
        int reqGlyphs,
        int reqParticles,
        uint inst3DBufBytes,
        uint jointBufBytes,
        uint spriteBufBytes,
        uint glyphBufBytes,
        uint particleBufBytes,
        uint transferBufBytes,
        int reqRig2DVerts = 0,
        int reqRig2DIndices = 0,
        uint rig2DVertBufBytes = 0,
        uint rig2DIdxBufBytes = 0)
    {
        uint sz3D = (uint)sizeof(Instance3DGpu);
        uint szJ = (uint)sizeof(Mat4);
        uint szS = (uint)sizeof(SpriteGpuInstance);
        uint szG = (uint)sizeof(GlyphGpuInstance);
        uint szP = (uint)sizeof(ParticleGpuInstance);
        uint szRV = (uint)sizeof(Rig2DVertexGpu);
        uint szRI = (uint)sizeof(uint);

        uint c3D = reqInst3D > 0 ? Math.Min((uint)reqInst3D, inst3DBufBytes / sz3D) : 0u;
        uint cJ = reqJoints > 0 ? Math.Min((uint)reqJoints, jointBufBytes / szJ) : 0u;
        uint cS = reqSprites > 0 ? Math.Min((uint)reqSprites, spriteBufBytes / szS) : 0u;
        uint cG = reqGlyphs > 0 ? Math.Min((uint)reqGlyphs, glyphBufBytes / szG) : 0u;
        uint cP = reqParticles > 0 ? Math.Min((uint)reqParticles, particleBufBytes / szP) : 0u;
        uint cRV = reqRig2DVerts > 0 ? Math.Min((uint)reqRig2DVerts, rig2DVertBufBytes / szRV) : 0u;
        uint cRI = reqRig2DIndices > 0 ? Math.Min((uint)reqRig2DIndices, rig2DIdxBufBytes / szRI) : 0u;

        ulong tbCap = transferBufBytes;
        ulong off3D = 0UL;
        ulong b3D = (ulong)c3D * sz3D;
        if (b3D > tbCap)
        {
            c3D = (uint)(tbCap / sz3D);
            b3D = (ulong)c3D * sz3D;
        }

        ulong offJ = AlignUpU64(off3D + b3D, 64UL);
        ulong remJ = tbCap > offJ ? tbCap - offJ : 0UL;
        ulong bJ = (ulong)cJ * szJ;
        if (bJ > remJ)
        {
            cJ = (uint)(remJ / szJ);
            bJ = (ulong)cJ * szJ;
        }

        ulong offS = AlignUpU64(offJ + bJ, 64UL);
        ulong remS = tbCap > offS ? tbCap - offS : 0UL;
        ulong bS = (ulong)cS * szS;
        if (bS > remS)
        {
            cS = (uint)(remS / szS);
            bS = (ulong)cS * szS;
        }

        ulong offG = AlignUpU64(offS + bS, 64UL);
        ulong remG = tbCap > offG ? tbCap - offG : 0UL;
        ulong bG = (ulong)cG * szG;
        if (bG > remG)
        {
            cG = (uint)(remG / szG);
            bG = (ulong)cG * szG;
        }

        ulong offP = AlignUpU64(offG + bG, 64UL);
        ulong remP = tbCap > offP ? tbCap - offP : 0UL;
        ulong bP = (ulong)cP * szP;
        if (bP > remP)
        {
            cP = (uint)(remP / szP);
            bP = (ulong)cP * szP;
        }

        ulong offRV = AlignUpU64(offP + bP, 64UL);
        ulong remRV = tbCap > offRV ? tbCap - offRV : 0UL;
        ulong bRV = (ulong)cRV * szRV;
        if (bRV > remRV)
        {
            cRV = (uint)(remRV / szRV);
            bRV = (ulong)cRV * szRV;
        }

        ulong offRI = AlignUpU64(offRV + bRV, 64UL);
        ulong remRI = tbCap > offRI ? tbCap - offRI : 0UL;
        ulong bRI = (ulong)cRI * szRI;
        if (bRI > remRI)
        {
            cRI = (uint)(remRI / szRI);
            bRI = (ulong)cRI * szRI;
        }

        ulong end = 0UL;
        if (b3D > 0UL)
        {
            end = off3D + b3D;
        }

        if (bJ > 0UL)
        {
            end = offJ + bJ;
        }

        if (bS > 0UL)
        {
            end = offS + bS;
        }

        if (bG > 0UL)
        {
            end = offG + bG;
        }

        if (bP > 0UL)
        {
            end = offP + bP;
        }

        if (bRV > 0UL)
        {
            end = offRV + bRV;
        }

        if (bRI > 0UL)
        {
            end = offRI + bRI;
        }

        return new UploadedFrameCounts
        {
            Inst3D = c3D,
            Joints = cJ,
            Sprites = cS,
            Glyphs = cG,
            Particles = cP,
            Rig2DVerts = cRV,
            Rig2DIndices = cRI,
            Bytes3D = (uint)b3D,
            BytesJoints = (uint)bJ,
            BytesSprites = (uint)bS,
            BytesGlyphs = (uint)bG,
            BytesParticles = (uint)bP,
            BytesRig2DVerts = (uint)bRV,
            BytesRig2DIndices = (uint)bRI,
            Off3D = (uint)off3D,
            OffJoints = (uint)offJ,
            OffSprites = (uint)offS,
            OffGlyphs = (uint)offG,
            OffParticles = (uint)offP,
            OffRig2DVerts = (uint)offRV,
            OffRig2DIndices = (uint)offRI,
            TotalBytes = (uint)end,
        };
    }

    private static void GrowBufferIfNeeded(ref GpuContext gpu, ref nint buffer, ref uint currentBytes, uint neededBytes, SDL.GPUBufferUsageFlags usage, uint failWarnBit, string label)
    {
        if (neededBytes <= currentBytes)
        {
            return;
        }

        uint grown = currentBytes > (uint.MaxValue / 2u) ? neededBytes : currentBytes * 2u;
        uint newBytes = Math.Max(neededBytes, grown);
        var info = new SDL.GPUBufferCreateInfo
        {
            Usage = usage,
            Size = newBytes,
        };
        nint newBuf = SDL.CreateGPUBuffer(gpu.Device, in info);
        if (newBuf != nint.Zero)
        {
            if (buffer != nint.Zero)
            {
                SDL.ReleaseGPUBuffer(gpu.Device, buffer);
            }

            buffer = newBuf;
            currentBytes = newBytes;
            if (gpu.Log != null)
            {
                LogSystem.Warn(gpu.Log, $"GpuContext dynamically grew {label} buffer to {newBytes} bytes");
            }
        }
        else if (gpu.Log != null && TryLatchGpuWarn(ref gpu, failWarnBit))
        {
            LogSystem.Warn(gpu.Log, $"GpuContext failed growing {label} buffer to {newBytes} bytes ({SDL.GetError()}); clamping upload to {currentBytes}");
        }
    }

    private static bool UploadFrameBuffersInSingleCopyPass(
        ref GpuContext gpu,
        nint cmd,
        in NativeList<Instance3DGpu> instances3D,
        in NativeSlice<Mat4> jointPalette,
        in NativeList<SpriteGpuInstance> sprites,
        in NativeList<GlyphGpuInstance> glyphs,
        in NativeList<ParticleGpuInstance> particles,
        in NativeList<Rig2DVertexGpu> rig2DVerts,
        in NativeList<uint> rig2DIndices,
        in NativeList<TextureSubUploadCmd> texUploads,
        out UploadedFrameCounts uploaded)
    {
        uploaded = default;

        ulong req3D64 = (ulong)Math.Max(0, instances3D.Count) * (ulong)sizeof(Instance3DGpu);
        ulong reqJ64 = (ulong)Math.Max(0, jointPalette.Length) * (ulong)sizeof(Mat4);
        ulong reqS64 = (ulong)Math.Max(0, sprites.Count) * (ulong)sizeof(SpriteGpuInstance);
        ulong reqG64 = (ulong)Math.Max(0, glyphs.Count) * (ulong)sizeof(GlyphGpuInstance);
        ulong reqP64 = (ulong)Math.Max(0, particles.Count) * (ulong)sizeof(ParticleGpuInstance);
        ulong reqRV64 = (ulong)Math.Max(0, rig2DVerts.Count) * (ulong)sizeof(Rig2DVertexGpu);
        ulong reqRI64 = (ulong)Math.Max(0, rig2DIndices.Count) * (ulong)sizeof(uint);

        uint bytes3DReq = req3D64 > uint.MaxValue ? uint.MaxValue : (uint)req3D64;
        uint bytesJReq = reqJ64 > uint.MaxValue ? uint.MaxValue : (uint)reqJ64;
        uint bytesSReq = reqS64 > uint.MaxValue ? uint.MaxValue : (uint)reqS64;
        uint bytesGReq = reqG64 > uint.MaxValue ? uint.MaxValue : (uint)reqG64;
        uint bytesPReq = reqP64 > uint.MaxValue ? uint.MaxValue : (uint)reqP64;
        uint bytesRVReq = reqRV64 > uint.MaxValue ? uint.MaxValue : (uint)reqRV64;
        uint bytesRIReq = reqRI64 > uint.MaxValue ? uint.MaxValue : (uint)reqRI64;

        GrowBufferIfNeeded(ref gpu, ref gpu.Instance3DBuffer, ref gpu.Instance3DBufferBytes, bytes3DReq, SDL.GPUBufferUsageFlags.GraphicsStorageRead, GpuWarnGrowInst3D, "Instance3D");
        GrowBufferIfNeeded(ref gpu, ref gpu.JointPaletteBuffer, ref gpu.JointPaletteBufferBytes, bytesJReq, SDL.GPUBufferUsageFlags.GraphicsStorageRead, GpuWarnGrowJoints, "JointPalette");
        GrowBufferIfNeeded(ref gpu, ref gpu.SpriteInstanceBuffer, ref gpu.SpriteInstanceBufferBytes, bytesSReq, SDL.GPUBufferUsageFlags.GraphicsStorageRead, GpuWarnGrowSprites, "SpriteInstance");
        GrowBufferIfNeeded(ref gpu, ref gpu.TextGlyphBuffer, ref gpu.TextGlyphBufferBytes, bytesGReq, SDL.GPUBufferUsageFlags.GraphicsStorageRead, GpuWarnGrowGlyphs, "TextGlyph");
        GrowBufferIfNeeded(ref gpu, ref gpu.ParticleInstanceBuffer, ref gpu.ParticleInstanceBufferBytes, bytesPReq, SDL.GPUBufferUsageFlags.GraphicsStorageRead, GpuWarnGrowParticles, "ParticleInstance");
        GrowBufferIfNeeded(ref gpu, ref gpu.Rig2DVertexBuffer, ref gpu.Rig2DVertexBufferBytes, bytesRVReq, SDL.GPUBufferUsageFlags.Vertex, GpuWarnGrowRig2DVerts, "Rig2DVertex");
        GrowBufferIfNeeded(ref gpu, ref gpu.Rig2DIndexBuffer, ref gpu.Rig2DIndexBufferBytes, bytesRIReq, SDL.GPUBufferUsageFlags.Index, GpuWarnGrowRig2DIndices, "Rig2DIndex");

        UploadedFrameCounts desired = ComputeUploadBudget(
            instances3D.Count, jointPalette.Length, sprites.Count, glyphs.Count, particles.Count,
            gpu.Instance3DBufferBytes, gpu.JointPaletteBufferBytes, gpu.SpriteInstanceBufferBytes, gpu.TextGlyphBufferBytes, gpu.ParticleInstanceBufferBytes,
            uint.MaxValue,
            rig2DVerts.Count, rig2DIndices.Count, gpu.Rig2DVertexBufferBytes, gpu.Rig2DIndexBufferBytes);

        ulong texUploadBytes64 = 0UL;
        if (texUploads.Count > 0 && texUploads.Data != null)
        {
            for (int ti = 0; ti < texUploads.Count; ti++)
            {
                TextureSubUploadCmd tu = texUploads[ti];
                if (IsValidTextureSubUpload(in gpu, in tu))
                {
                    texUploadBytes64 = AlignUpU64(texUploadBytes64, 512UL) + (ulong)tu.ByteCount;
                }
            }
        }

        ulong totalDesired64 = AlignUpU64(desired.TotalBytes, 512UL) + texUploadBytes64;
        if (totalDesired64 == 0UL)
        {
            return false;
        }

        uint totalDesiredBytes = totalDesired64 > uint.MaxValue ? uint.MaxValue : (uint)totalDesired64;
        if (totalDesiredBytes > gpu.UploadTransferBufferBytes)
        {
            uint grownTb = gpu.UploadTransferBufferBytes > (uint.MaxValue / 2u) ? totalDesiredBytes : gpu.UploadTransferBufferBytes * 2u;
            uint newTbBytes = Math.Max(totalDesiredBytes, grownTb);
            var tbInfo = new SDL.GPUTransferBufferCreateInfo
            {
                Usage = SDL.GPUTransferBufferUsage.Upload,
                Size = newTbBytes,
            };
            nint newTb = SDL.CreateGPUTransferBuffer(gpu.Device, in tbInfo);
            if (newTb != nint.Zero)
            {
                if (gpu.UploadTransferBuffer != nint.Zero)
                {
                    SDL.ReleaseGPUTransferBuffer(gpu.Device, gpu.UploadTransferBuffer);
                }

                gpu.UploadTransferBuffer = newTb;
                gpu.UploadTransferBufferBytes = newTbBytes;
                if (gpu.Log != null)
                {
                    LogSystem.Warn(gpu.Log, $"GpuContext dynamically grew UploadTransferBuffer to {newTbBytes} bytes");
                }
            }
            else if (gpu.Log != null && TryLatchGpuWarn(ref gpu, GpuWarnGrowTransfer))
            {
                LogSystem.Warn(gpu.Log, $"GpuContext failed growing UploadTransferBuffer to {newTbBytes} bytes ({SDL.GetError()}); clamping frame upload");
            }
        }

        // Reserve space for font/texture sub-uploads BEFORE dynamic geometry so dynamic font glyphs are never starved!
        ulong reservedTexBytes = texUploadBytes64 > 0UL ? AlignUpU64(texUploadBytes64, 512UL) + 512UL : 0UL;
        uint geomTransferBudget = reservedTexBytes < gpu.UploadTransferBufferBytes
            ? (uint)(gpu.UploadTransferBufferBytes - reservedTexBytes)
            : 0u;

        UploadedFrameCounts finalBudget = ComputeUploadBudget(
            instances3D.Count, jointPalette.Length, sprites.Count, glyphs.Count, particles.Count,
            gpu.Instance3DBufferBytes, gpu.JointPaletteBufferBytes, gpu.SpriteInstanceBufferBytes, gpu.TextGlyphBufferBytes, gpu.ParticleInstanceBufferBytes,
            geomTransferBudget,
            rig2DVerts.Count, rig2DIndices.Count, gpu.Rig2DVertexBufferBytes, gpu.Rig2DIndexBufferBytes);

        if (finalBudget.TotalBytes == 0u && texUploadBytes64 == 0UL)
        {
            return false;
        }

        nint mapRaw = SDL.MapGPUTransferBuffer(gpu.Device, gpu.UploadTransferBuffer, cycle: true);
        if (mapRaw == nint.Zero)
        {
            if (gpu.Log != null && TryLatchGpuWarn(ref gpu, GpuWarnMapTransfer))
            {
                LogSystem.Error(gpu.Log, $"SDL_MapGPUTransferBuffer failed ({SDL.GetError()}); skipping frame buffer upload");
            }

            return false;
        }

        byte* mapped = (byte*)mapRaw;
        if (finalBudget.Bytes3D > 0u)
        {
            Buffer.MemoryCopy(instances3D.Data, mapped + finalBudget.Off3D, finalBudget.Bytes3D, finalBudget.Bytes3D);
            // If joint palette upload was truncated/clamped, fall back skinned instances to static (-1) without mutating RenderPacket
            if (finalBudget.Joints < (uint)jointPalette.Length)
            {
                Instance3DGpu* dstInst = (Instance3DGpu*)(mapped + finalBudget.Off3D);
                for (uint i = 0; i < finalBudget.Inst3D; i++)
                {
                    if (dstInst[i].Extra.Z >= 0f)
                    {
                        dstInst[i].Extra.Z = -1f;
                    }
                }
            }
        }
        if (finalBudget.BytesJoints > 0u)
        {
            Buffer.MemoryCopy(jointPalette.Ptr, mapped + finalBudget.OffJoints, finalBudget.BytesJoints, finalBudget.BytesJoints);
        }

        if (finalBudget.BytesSprites > 0u)
        {
            Buffer.MemoryCopy(sprites.Data, mapped + finalBudget.OffSprites, finalBudget.BytesSprites, finalBudget.BytesSprites);
        }

        if (finalBudget.BytesGlyphs > 0u)
        {
            Buffer.MemoryCopy(glyphs.Data, mapped + finalBudget.OffGlyphs, finalBudget.BytesGlyphs, finalBudget.BytesGlyphs);
        }

        if (finalBudget.BytesParticles > 0u)
        {
            Buffer.MemoryCopy(particles.Data, mapped + finalBudget.OffParticles, finalBudget.BytesParticles, finalBudget.BytesParticles);
        }

        if (finalBudget.BytesRig2DVerts > 0u)
        {
            Buffer.MemoryCopy(rig2DVerts.Data, mapped + finalBudget.OffRig2DVerts, finalBudget.BytesRig2DVerts, finalBudget.BytesRig2DVerts);
        }

        if (finalBudget.BytesRig2DIndices > 0u)
        {
            Buffer.MemoryCopy(rig2DIndices.Data, mapped + finalBudget.OffRig2DIndices, finalBudget.BytesRig2DIndices, finalBudget.BytesRig2DIndices);
        }

        const int InlineTexCap = 64;
        int texUploadCount = 0;
        int firstRemainingTexIdx = texUploads.Count;
        uint* texUploadOffsets = stackalloc uint[InlineTexCap];
        int* texUploadIndices = stackalloc int[InlineTexCap];
        ulong texCursor = AlignUpU64(finalBudget.TotalBytes, 512UL);
        if (texUploads.Count > 0 && texUploads.Data != null)
        {
            for (int ti = 0; ti < texUploads.Count; ti++)
            {
                TextureSubUploadCmd tu = texUploads[ti];
                if (!IsValidTextureSubUpload(in gpu, in tu))
                {
                    continue;
                }

                texCursor = AlignUpU64(texCursor, 512UL);
                if (texUploadCount >= InlineTexCap || texCursor + (ulong)tu.ByteCount > gpu.UploadTransferBufferBytes)
                {
                    firstRemainingTexIdx = ti;
                    break;
                }

                Buffer.MemoryCopy(tu.Pixels, mapped + texCursor, (ulong)tu.ByteCount, (ulong)tu.ByteCount);
                texUploadOffsets[texUploadCount] = (uint)texCursor;
                texUploadIndices[texUploadCount] = ti;
                texUploadCount++;
                texCursor += (ulong)tu.ByteCount;
            }
        }

        SDL.UnmapGPUTransferBuffer(gpu.Device, gpu.UploadTransferBuffer);

        nint uploadTb = gpu.UploadTransferBuffer;
        nint copy = SDL.BeginGPUCopyPass(cmd);
        if (copy == nint.Zero)
        {
            return false;
        }

        void CopySub(nint dstBuf, uint srcOff, uint size)
        {
            if (size == 0u)
            {
                return;
            }

            var src = new SDL.GPUTransferBufferLocation { TransferBuffer = uploadTb, Offset = srcOff };
            var dst = new SDL.GPUBufferRegion { Buffer = dstBuf, Offset = 0, Size = size };
            SDL.UploadToGPUBuffer(copy, in src, in dst, cycle: true);
        }
        CopySub(gpu.Instance3DBuffer, finalBudget.Off3D, finalBudget.Bytes3D);
        CopySub(gpu.JointPaletteBuffer, finalBudget.OffJoints, finalBudget.BytesJoints);
        CopySub(gpu.SpriteInstanceBuffer, finalBudget.OffSprites, finalBudget.BytesSprites);
        CopySub(gpu.TextGlyphBuffer, finalBudget.OffGlyphs, finalBudget.BytesGlyphs);
        CopySub(gpu.ParticleInstanceBuffer, finalBudget.OffParticles, finalBudget.BytesParticles);
        CopySub(gpu.Rig2DVertexBuffer, finalBudget.OffRig2DVerts, finalBudget.BytesRig2DVerts);
        CopySub(gpu.Rig2DIndexBuffer, finalBudget.OffRig2DIndices, finalBudget.BytesRig2DIndices);

        for (int ti = 0; ti < texUploadCount; ti++)
        {
            TextureSubUploadCmd tu = texUploads[texUploadIndices[ti]];
            nint gpuTex = gpu.Textures[tu.TextureGpuSlot].Texture;
            if (gpuTex == nint.Zero)
            {
                continue;
            }

            var tSrc = new SDL.GPUTextureTransferInfo
            {
                TransferBuffer = uploadTb,
                Offset = texUploadOffsets[ti],
                PixelsPerRow = (uint)tu.Width,
                RowsPerLayer = (uint)tu.Height,
            };
            var tDst = new SDL.GPUTextureRegion
            {
                Texture = gpuTex,
                X = (uint)tu.DestX,
                Y = (uint)tu.DestY,
                W = (uint)tu.Width,
                H = (uint)tu.Height,
                D = 1,
            };
            SDL.UploadToGPUTexture(copy, in tSrc, in tDst, cycle: false);
            if (tu.TargetAtlasVersion != 0u)
            {
                gpu.Textures[tu.TextureGpuSlot].UploadedAtlasVersion = tu.TargetAtlasVersion;
            }
        }

        SDL.EndGPUCopyPass(copy);

        // If >64 sub-uploads or a massive sub-upload overflowed the shared transfer buffer, flush the remainder cleanly
        if (firstRemainingTexIdx < texUploads.Count)
        {
            FlushTextureSubUploadsRange(ref gpu, cmd, in texUploads, firstRemainingTexIdx);
        }

        uploaded = finalBudget;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidTextureSubUpload(in GpuContext gpu, in TextureSubUploadCmd tu)
    {
        if (tu.Pixels == null || tu.ByteCount <= 0 || tu.Width <= 0 || tu.Height <= 0 || tu.DestX < 0 || tu.DestY < 0)
        {
            return false;
        }

        if (!IsTextureSlotValid(in gpu, tu.TextureGpuSlot, tu.TextureGpuGen))
        {
            return false;
        }

        ref readonly GpuTextureSlot gt = ref gpu.Textures[tu.TextureGpuSlot];
        if (gt.Texture == nint.Zero)
        {
            return false;
        }

        if ((long)tu.DestX + tu.Width > gt.Width || (long)tu.DestY + tu.Height > gt.Height)
        {
            return false;
        }

        long bytesPerPixel = gt.Channels > 0 ? gt.Channels : 1;
        long needed = (long)tu.Width * tu.Height * bytesPerPixel;
        return needed > 0 && needed <= tu.ByteCount;
    }

    /// <summary>
    /// Flushes queued dynamic font/texture sub-uploads immediately on a standalone command buffer
    /// (used when a frame is skipped due to window minimization or before EnginePipelineSystem.FlushBeforeSceneTransition).
    /// </summary>
    internal static void FlushTextureSubUploadsStandalone(ref GpuContext gpu, in NativeList<TextureSubUploadCmd> texUploads)
    {
        if (gpu.Initialized == 0 || gpu.Device == nint.Zero || texUploads.Count <= 0 || texUploads.Data == null)
        {
            return;
        }

        nint cmd = SDL.AcquireGPUCommandBuffer(gpu.Device);
        if (cmd == nint.Zero)
        {
            return;
        }

        FlushTextureSubUploadsRange(ref gpu, cmd, in texUploads, 0);
        SDL.SubmitGPUCommandBuffer(cmd);
    }

    private static void FlushTextureSubUploadsRange(ref GpuContext gpu, nint cmd, in NativeList<TextureSubUploadCmd> texUploads, int startIndex)
    {
        for (int ti = startIndex; ti < texUploads.Count; ti++)
        {
            TextureSubUploadCmd tu = texUploads[ti];
            if (!IsValidTextureSubUpload(in gpu, in tu))
            {
                continue;
            }

            var tbInfo = new SDL.GPUTransferBufferCreateInfo
            {
                Usage = SDL.GPUTransferBufferUsage.Upload,
                Size = (uint)tu.ByteCount,
            };
            nint tb = SDL.CreateGPUTransferBuffer(gpu.Device, in tbInfo);
            if (tb == nint.Zero)
            {
                continue;
            }

            nint mapRaw = SDL.MapGPUTransferBuffer(gpu.Device, tb, cycle: false);
            if (mapRaw == nint.Zero)
            {
                SDL.ReleaseGPUTransferBuffer(gpu.Device, tb);
                continue;
            }

            Buffer.MemoryCopy(tu.Pixels, (void*)mapRaw, (ulong)tu.ByteCount, (ulong)tu.ByteCount);
            SDL.UnmapGPUTransferBuffer(gpu.Device, tb);

            nint copy = SDL.BeginGPUCopyPass(cmd);
            if (copy != nint.Zero)
            {
                var tSrc = new SDL.GPUTextureTransferInfo
                {
                    TransferBuffer = tb,
                    Offset = 0,
                    PixelsPerRow = (uint)tu.Width,
                    RowsPerLayer = (uint)tu.Height,
                };
                var tDst = new SDL.GPUTextureRegion
                {
                    Texture = gpu.Textures[tu.TextureGpuSlot].Texture,
                    X = (uint)tu.DestX,
                    Y = (uint)tu.DestY,
                    W = (uint)tu.Width,
                    H = (uint)tu.Height,
                    D = 1,
                };
                SDL.UploadToGPUTexture(copy, in tSrc, in tDst, cycle: false);
                SDL.EndGPUCopyPass(copy);
                if (tu.TargetAtlasVersion != 0u)
                {
                    gpu.Textures[tu.TextureGpuSlot].UploadedAtlasVersion = tu.TargetAtlasVersion;
                }
            }

            SDL.ReleaseGPUTransferBuffer(gpu.Device, tb);
        }
    }

    /// <summary>
    /// Computes linear view-space depth along the camera's forward axis (larger = farther from camera).
    /// Works uniformly for both perspective and orthographic right-handed cameras.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeViewDepth(in CameraData cam, Vec3 worldPos)
    {
        // Right-handed ViewMatrix maps camera forward to -Z, so negating view-space Z yields
        // monotonic distance along the view axis (larger values mean farther from the camera).
        float depth = -(cam.ViewMatrix.C0.Z * worldPos.X
                      + cam.ViewMatrix.C1.Z * worldPos.Y
                      + cam.ViewMatrix.C2.Z * worldPos.Z
                      + cam.ViewMatrix.C3.Z);
        return float.IsFinite(depth) ? depth : 0f;
    }

    private static void GatherAndBatch3D(
        in RenderShaderDefaults shaders,
        in EngineWorld world,
        in CameraData cam,
        int availableJointCount,
        ref LinearArena scratchArena,
        ref NativeList<Instance3DGpu> outInstances,
        ref NativeList<Batch3DCmd> outBatches,
        ref RenderStats stats,
        LogState* log = null)
    {
        int count = world.RenderComponents.MeshRendererCount;
        if (count == 0)
        {
            return;
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            var items = NativeList<Draw3DSortItem>.CreateInArena(ref scratchArena, count, 64);

            for (int i = 0; i < count; i++)
            {
                ref MeshRendererData mr = ref world.RenderComponents.MeshRenderers[i];
                if (mr.Visible == 0 || (mr.LayerMask & cam.LayerMask) == 0)
                {
                    continue;
                }

                MeshAssetData* mesh = AssetSystem.TryGetMesh(in world.Assets, mr.Mesh);
                if (mesh == null || mesh->GpuSlot < 0)
                {
                    continue;
                }

                int td = TransformSystem.GetDenseIndex(in world.Transforms, mr.Entity);
                if (td < 0)
                {
                    continue;
                }

                Mat4 worldMat = world.Transforms.WorldMatrix[td];

                Bounds3 worldBounds = mesh->LocalBounds.Transform(in worldMat);
                if (!cam.Frustum.IntersectsBounds(in worldBounds))
                {
                    stats.CulledMeshes++;
                    continue;
                }

                MaterialAssetData* mat = AssetSystem.TryGetMaterial(in world.Assets, mr.Material);
                ColorF baseCol = mat != null
                    ? new ColorF(mat->BaseColorFactor.R * mr.Tint.R, mat->BaseColorFactor.G * mr.Tint.G, mat->BaseColorFactor.B * mr.Tint.B, mat->BaseColorFactor.A * mr.Tint.A)
                    : mr.Tint;

                int texSlot = -1;
                uint texGen = 0u;
                int normSlot = -1;
                uint normGen = 0u;
                int mrSlot = -1;
                uint mrGen = 0u;
                int occSlot = -1;
                uint occGen = 0u;
                int emisSlot = -1;
                uint emisGen = 0u;

                if (mat != null)
                {
                    if (mat->BaseColorTexture.IsValid)
                    {
                        TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, mat->BaseColorTexture);
                        if (tex != null)
                        {
                            texSlot = tex->GpuSlot;
                            texGen = tex->GpuSlotGen;
                        }
                    }

                    if (mat->NormalTexture.IsValid)
                    {
                        TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, mat->NormalTexture);
                        if (tex != null)
                        {
                            normSlot = tex->GpuSlot;
                            normGen = tex->GpuSlotGen;
                        }
                    }

                    if (mat->MetallicRoughnessTexture.IsValid)
                    {
                        TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, mat->MetallicRoughnessTexture);
                        if (tex != null)
                        {
                            mrSlot = tex->GpuSlot;
                            mrGen = tex->GpuSlotGen;
                        }
                    }

                    if (mat->OcclusionTexture.IsValid)
                    {
                        TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, mat->OcclusionTexture);
                        if (tex != null)
                        {
                            occSlot = tex->GpuSlot;
                            occGen = tex->GpuSlotGen;
                        }
                    }

                    if (mat->EmissiveTexture.IsValid)
                    {
                        TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, mat->EmissiveTexture);
                        if (tex != null)
                        {
                            emisSlot = tex->GpuSlot;
                            emisGen = tex->GpuSlotGen;
                        }
                    }
                }

                int jointOff = -1;
                if (mesh->HasSkinning != 0 && availableJointCount > 0)
                {
                    AnimPlayerData* ap = AnimationSystem.TryGetPlayer(in world.Animations, mr.AnimPlayer);
                    if (ap != null && ap->FrameJointCount > 0 &&
                        ap->FrameJointOffset >= 0 &&
                        ap->FrameJointOffset + ap->FrameJointCount <= availableJointCount)
                    {
                        jointOff = ap->FrameJointOffset;
                    }
                }

                MaterialAlphaMode alphaMode = mat != null ? mat->AlphaMode : MaterialAlphaMode.Opaque;
                byte doubleSided = mat != null && mat->DoubleSided != 0 ? (byte)1 : (byte)0;
                ShaderHandle shader = (mat != null && mat->CustomShader.IsValid) ? mat->CustomShader : shaders.Pbr;

                uint texMix = ((uint)(texSlot + 1) * 2654435761u)
                            ^ ((uint)(normSlot + 1) * 2246822519u)
                            ^ ((uint)(mrSlot + 1) * 3266489917u)
                            ^ ((uint)(occSlot + 1) * 668265263u)
                            ^ ((uint)(emisSlot + 1) * 374761393u);
                ulong key = ((ulong)alphaMode << 58)
                          | ((ulong)doubleSided << 57)
                          | ((ulong)(shader.Raw & 0xFFFFu) << 40)
                          | ((ulong)(texMix & 0xFFFFu) << 20)
                          | ((ulong)((uint)mesh->GpuSlot & 0xFFFFFu));

                float normScale = (mat != null && mat->NormalScale > 0f) ? mat->NormalScale : 1f;
                float occStrength = (mat != null && mat->OcclusionStrength > 0f) ? mat->OcclusionStrength : 1f;
                float packedPbrW = PackPbrExtraW(normScale, occStrength);
                Vec3 depthPos = !worldBounds.IsEmpty ? worldBounds.Center : world.Transforms.WorldPosition[td];
                float viewDepth = alphaMode == MaterialAlphaMode.Blend ? ComputeViewDepth(in cam, depthPos) : 0f;

                items.Add(new Draw3DSortItem
                {
                    SortKey = key,
                    ViewDepth = viewDepth,
                    OriginalIndex = i,
                    MeshGpuSlot = mesh->GpuSlot,
                    MeshGpuGen = mesh->GpuSlotGen,
                    TextureGpuSlot = texSlot,
                    TextureGpuGen = texGen,
                    NormalTexGpuSlot = normSlot,
                    NormalTexGpuGen = normGen,
                    MrTexGpuSlot = mrSlot,
                    MrTexGpuGen = mrGen,
                    OcclusionTexGpuSlot = occSlot,
                    OcclusionTexGpuGen = occGen,
                    EmissiveTexGpuSlot = emisSlot,
                    EmissiveTexGpuGen = emisGen,
                    Shader = shader,
                    AlphaMode = alphaMode,
                    DoubleSided = doubleSided,
                    Instance = new Instance3DGpu
                    {
                        Model = worldMat,
                        BaseColor = baseCol,
                        EmissiveRough = new Vec4(mat != null ? mat->EmissiveFactor : Vec3.Zero, mat != null ? mat->RoughnessFactor : 0.6f),
                        Extra = new Vec4(mat != null ? mat->MetallicFactor : 0.1f, alphaMode == MaterialAlphaMode.Mask && mat != null ? mat->AlphaCutoff : 0f, jointOff, packedPbrW),
                        CustomParams = mat != null ? mat->CustomParams : Vec4.Zero,
                    },
                });
            }

            if (items.Count == 0)
            {
                return;
            }

            Sort3DItems(items.Data, 0, items.Count - 1);

            int idx = 0;
            while (idx < items.Count)
            {
                if (outInstances.Count >= outInstances.Capacity || outBatches.Count >= outBatches.Capacity)
                {
                    if (TryLatchExtractWarn(log, ExtractWarnCap3D))
                    {
                        LogSystem.Warn(log, $"BatchRenderer.GatherAndBatch3D capacity cap reached (instances={outInstances.Count}/{outInstances.Capacity}, batches={outBatches.Count}/{outBatches.Capacity})");
                    }

                    break;
                }

                Draw3DSortItem first = items[idx];
                uint baseInst = (uint)outInstances.Count;
                uint instCount = 0;

                while (idx < items.Count &&
                       items[idx].AlphaMode == first.AlphaMode &&
                       items[idx].DoubleSided == first.DoubleSided &&
                       items[idx].Shader == first.Shader &&
                       items[idx].TextureGpuSlot == first.TextureGpuSlot &&
                       items[idx].TextureGpuGen == first.TextureGpuGen &&
                       items[idx].NormalTexGpuSlot == first.NormalTexGpuSlot &&
                       items[idx].NormalTexGpuGen == first.NormalTexGpuGen &&
                       items[idx].MrTexGpuSlot == first.MrTexGpuSlot &&
                       items[idx].MrTexGpuGen == first.MrTexGpuGen &&
                       items[idx].OcclusionTexGpuSlot == first.OcclusionTexGpuSlot &&
                       items[idx].OcclusionTexGpuGen == first.OcclusionTexGpuGen &&
                       items[idx].EmissiveTexGpuSlot == first.EmissiveTexGpuSlot &&
                       items[idx].EmissiveTexGpuGen == first.EmissiveTexGpuGen &&
                       items[idx].MeshGpuSlot == first.MeshGpuSlot &&
                       items[idx].MeshGpuGen == first.MeshGpuGen &&
                       outInstances.Count < outInstances.Capacity)
                {
                    outInstances.Add(items[idx].Instance);
                    instCount++;
                    idx++;
                }

                if (instCount > 0 && outBatches.Count < outBatches.Capacity)
                {
                    outBatches.Add(new Batch3DCmd
                    {
                        MeshGpuSlot = first.MeshGpuSlot,
                        MeshGpuGen = first.MeshGpuGen,
                        TextureGpuSlot = first.TextureGpuSlot,
                        TextureGpuGen = first.TextureGpuGen,
                        NormalTexGpuSlot = first.NormalTexGpuSlot,
                        NormalTexGpuGen = first.NormalTexGpuGen,
                        MrTexGpuSlot = first.MrTexGpuSlot,
                        MrTexGpuGen = first.MrTexGpuGen,
                        OcclusionTexGpuSlot = first.OcclusionTexGpuSlot,
                        OcclusionTexGpuGen = first.OcclusionTexGpuGen,
                        EmissiveTexGpuSlot = first.EmissiveTexGpuSlot,
                        EmissiveTexGpuGen = first.EmissiveTexGpuGen,
                        Shader = first.Shader,
                        AlphaMode = first.AlphaMode,
                        DoubleSided = first.DoubleSided,
                        BaseInstance = baseInst,
                        InstanceCount = instCount,
                    });
                    stats.MeshInstances += (int)instCount;
                }
            }
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    private static void GatherAndBatchSprites(
        in RenderShaderDefaults shaders,
        in EngineWorld world,
        in CameraData cam,
        ref LinearArena scratchArena,
        ref NativeList<SpriteGpuInstance> outSprites,
        ref NativeList<SpriteBatchCmd> outBatches,
        ref RenderStats stats,
        LogState* log = null)
    {
        int count = world.RenderComponents.SpriteCount;
        if (count == 0)
        {
            return;
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            // Count exact sort items needed (1 per simple sprite, up to 9 per 9-sliced sprite)
            int maxItems = 0;
            for (int i = 0; i < count; i++)
            {
                ref SpriteData sp = ref world.RenderComponents.Sprites[i];
                if (sp.Visible == 0 || (sp.LayerMask & cam.LayerMask) == 0)
                {
                    continue;
                }

                maxItems += sp.DrawMode == SpriteDrawMode.Simple ? 1 : 9;
            }
            if (maxItems == 0)
            {
                return;
            }

            var items = NativeList<SpriteSortItem>.CreateInArena(ref scratchArena, maxItems, 64);

            for (int i = 0; i < count; i++)
            {
                ref SpriteData sp = ref world.RenderComponents.Sprites[i];
                if (sp.Visible == 0 || (sp.LayerMask & cam.LayerMask) == 0)
                {
                    continue;
                }

                int td = TransformSystem.GetDenseIndex(in world.Transforms, sp.Entity);
                if (td < 0)
                {
                    continue;
                }

                Mat4 worldMat = world.Transforms.WorldMatrix[td];
                Vec3 pos = world.Transforms.WorldPosition[td];
                Vec3 right, up, fwd;

                if (sp.Billboard == SpriteBillboardMode.Spherical)
                {
                    Vec3 scl = world.Transforms.LocalScale[td];
                    right = cam.Right * (sp.Size.X * scl.X);
                    up = cam.CameraUp * (sp.Size.Y * scl.Y);
                    fwd = -cam.Forward;
                }
                else if (sp.Billboard == SpriteBillboardMode.CylindricalY)
                {
                    Vec3 scl = world.Transforms.LocalScale[td];
                    Vec3 toCam = cam.ShakenPosition - pos;
                    toCam.Y = 0f;
                    fwd = toCam.LengthSq() > 1e-6f ? toCam.Normalized() : Vec3.UnitZ;
                    right = Vec3.Cross(Vec3.Up, fwd).Normalized() * (sp.Size.X * scl.X);
                    up = Vec3.Up * (sp.Size.Y * scl.Y);
                }
                else
                {
                    right = new Vec3(worldMat.C0.X, worldMat.C0.Y, worldMat.C0.Z) * sp.Size.X;
                    up = new Vec3(worldMat.C1.X, worldMat.C1.Y, worldMat.C1.Z) * sp.Size.Y;
                    fwd = new Vec3(worldMat.C2.X, worldMat.C2.Y, worldMat.C2.Z);
                }

                Vec3 origin = pos - right * sp.Pivot.X - up * sp.Pivot.Y;

                Vec4 uv = sp.UvRect;
                Vec4 localUv = new Vec4(0f, 0f, 1f, 1f);
                if (sp.FlipX != 0)
                {
                    uv.X += uv.Z;
                    uv.Z = -uv.Z;
                    localUv.X += localUv.Z;
                    localUv.Z = -localUv.Z;
                }
                if (sp.FlipY != 0)
                {
                    uv.Y += uv.W;
                    uv.W = -uv.W;
                    localUv.Y += localUv.W;
                    localUv.W = -localUv.W;
                }

                float effectiveSliceScale = float.IsFinite(sp.SliceScale) && sp.SliceScale > 0f ? sp.SliceScale : 1f;
                Vec4 localSizeAndFlags = new Vec4(
                    float.IsFinite(sp.Size.X) ? DetMath.Abs(sp.Size.X) : 0f,
                    float.IsFinite(sp.Size.Y) ? DetMath.Abs(sp.Size.Y) : 0f,
                    effectiveSliceScale,
                    0f);

                int texSlot = -1;
                uint texGen = 0u;
                TextureAssetData* tex = null;
                if (sp.Texture.IsValid)
                {
                    tex = AssetSystem.TryGetTexture(in world.Assets, sp.Texture);
                    if (tex != null)
                    {
                        texSlot = tex->GpuSlot;
                        texGen = tex->GpuSlotGen;
                    }
                }

                ShaderHandle sh = sp.CustomShader.IsValid ? sp.CustomShader : shaders.Sprite;
                byte depthTest = sp.DepthTest != 0 ? (byte)1 : (byte)0;
                byte bucket;
                if (depthTest == 0)
                {
                    bucket = 2;
                }
                else if (sp.BlendMode == SpriteBlendMode.AlphaCutout)
                {
                    bucket = 0;
                }
                else
                {
                    bucket = 1;
                }

                float viewDepth = bucket == 1 ? ComputeViewDepth(in cam, pos) : 0f;
                SpriteSortKey baseKey = new SpriteSortKey
                {
                    ViewDepth = viewDepth,
                    ShaderRaw = sh.Raw,
                    TextureGpuSlot = texSlot,
                    TextureGpuGen = texGen,
                    OriginalIndex = i * 9,
                    OverlayOrder = bucket == 2 ? sp.OverlayOrder : (short)0,
                    BlendMode = sp.BlendMode,
                    Bucket = bucket,
                };

                Vec4 cp = sp.CustomParams;
                if (sp.BlendMode == SpriteBlendMode.AlphaCutout && sh == shaders.Sprite && cp.X <= 0f)
                {
                    cp.X = 0.5f;
                }

                bool isSliced = sp.DrawMode != SpriteDrawMode.Simple &&
                                ((float.IsFinite(sp.SliceBorders.X) && sp.SliceBorders.X > 0f) ||
                                 (float.IsFinite(sp.SliceBorders.Y) && sp.SliceBorders.Y > 0f) ||
                                 (float.IsFinite(sp.SliceBorders.Z) && sp.SliceBorders.Z > 0f) ||
                                 (float.IsFinite(sp.SliceBorders.W) && sp.SliceBorders.W > 0f)) &&
                                float.IsFinite(sp.Size.X) && sp.Size.X > 1e-4f &&
                                float.IsFinite(sp.Size.Y) && sp.Size.Y > 1e-4f;

                if (!isSliced)
                {
                    Mat4 quadMat = new Mat4
                    {
                        C0 = new Vec4(right, 0f),
                        C1 = new Vec4(up, 0f),
                        C2 = new Vec4(fwd, 0f),
                        C3 = new Vec4(origin, 1f),
                    };

                    items.Add(new SpriteSortItem
                    {
                        Key = baseKey,
                        Shader = sh,
                        DepthTest = depthTest,
                        HasClipRect = sp.HasClipRect,
                        ClipRect = sp.ClipRect,
                        Instance = new SpriteGpuInstance
                        {
                            Model = quadMat,
                            UvRect = uv,
                            Color = sp.Color,
                            CustomParams = cp,
                            LocalUvRect = localUv,
                            LocalSizeAndFlags = localSizeAndFlags,
                        },
                    });
                }
                else
                {
                    EmitNineSliceSubQuads(in sp, tex, origin, right, up, fwd, uv, localUv, localSizeAndFlags, cp, in baseKey, i * 9, depthTest, sh, ref items);
                }
            }

            if (items.Count == 0)
            {
                return;
            }

            SortSpriteItems(items.Data, 0, items.Count - 1);

            int idx = 0;
            while (idx < items.Count)
            {
                if (outSprites.Count >= outSprites.Capacity || outBatches.Count >= outBatches.Capacity)
                {
                    if (TryLatchExtractWarn(log, ExtractWarnCapSprites))
                    {
                        LogSystem.Warn(log, $"BatchRenderer.GatherAndBatchSprites capacity cap reached (sprites={outSprites.Count}/{outSprites.Capacity}, batches={outBatches.Count}/{outBatches.Capacity})");
                    }

                    break;
                }

                SpriteSortItem first = items[idx];
                uint baseInst = (uint)outSprites.Count;
                uint instCount = 0;

                while (idx < items.Count &&
                       items[idx].Key.TextureGpuSlot == first.Key.TextureGpuSlot &&
                       items[idx].Key.TextureGpuGen == first.Key.TextureGpuGen &&
                       items[idx].Shader == first.Shader &&
                       items[idx].Key.BlendMode == first.Key.BlendMode &&
                       items[idx].DepthTest == first.DepthTest &&
                       ClipRectsEqual(items[idx].HasClipRect, in items[idx].ClipRect, first.HasClipRect, in first.ClipRect) &&
                       outSprites.Count < outSprites.Capacity)
                {
                    outSprites.Add(items[idx].Instance);
                    instCount++;
                    idx++;
                }

                if (instCount > 0 && outBatches.Count < outBatches.Capacity)
                {
                    outBatches.Add(new SpriteBatchCmd
                    {
                        TextureGpuSlot = first.Key.TextureGpuSlot,
                        TextureGpuGen = first.Key.TextureGpuGen,
                        Shader = first.Shader,
                        BlendMode = first.Key.BlendMode,
                        DepthTest = first.DepthTest,
                        HasClipRect = first.HasClipRect,
                        ClipRect = first.ClipRect,
                        BaseInstance = baseInst,
                        InstanceCount = instCount,
                    });
                    stats.SpriteInstances += (int)instCount;
                }
            }
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    /// <summary>
    /// Computes aspect-preserving 9-slice destination border thicknesses, monotonic quad cuts, and clamped source UV
    /// border fractions (0 GC, pure math).
    /// - 1-axis (3-slice) sprites automatically scale border thickness with the un-sliced cross-axis ratio.
    /// - Zero-middle-span axes (L+R >= srcW or B+T >= srcH) fill 100% of their axis with no transparent center hole
    ///   and scale the orthogonal axis's borders proportionally when that axis has a stretchable middle.
    /// - When destination width or height is smaller than the combined borders, a single uniform shrink factor
    ///   min(sX, sY) is applied to all 4 borders so corner aspect ratio never distorts.
    /// </summary>
    public static NineSliceLayout ComputeNineSliceLayout(
        Vec2 targetSize,
        Vec2 sourcePixelSize,
        Vec4 sliceBorders,
        float sliceScale = 1f,
        bool flipX = false,
        bool flipY = false)
    {
        const float MinExtent = 1e-5f;
        const float UvEps = 1e-6f;

        float dstW = float.IsFinite(targetSize.X) && targetSize.X > 0f ? targetSize.X : 0f;
        float dstH = float.IsFinite(targetSize.Y) && targetSize.Y > 0f ? targetSize.Y : 0f;
        if (dstW <= MinExtent || dstH <= MinExtent)
        {
            return new NineSliceLayout
            {
                Borders = Vec4.Zero,
                XCut = new Vec4(0f, 0f, 1f, 1f),
                YCut = new Vec4(0f, 0f, 1f, 1f),
                UvBorders = Vec4.Zero,
            };
        }

        float srcW = float.IsFinite(sourcePixelSize.X) && sourcePixelSize.X > MinExtent ? sourcePixelSize.X : dstW;
        float srcH = float.IsFinite(sourcePixelSize.Y) && sourcePixelSize.Y > MinExtent ? sourcePixelSize.Y : dstH;
        float scale = float.IsFinite(sliceScale) && sliceScale > 0f ? sliceScale : 1f;

        float rawL = float.IsFinite(sliceBorders.X) && sliceBorders.X > 0f ? sliceBorders.X : 0f;
        float rawB = float.IsFinite(sliceBorders.Y) && sliceBorders.Y > 0f ? sliceBorders.Y : 0f;
        float rawR = float.IsFinite(sliceBorders.Z) && sliceBorders.Z > 0f ? sliceBorders.Z : 0f;
        float rawT = float.IsFinite(sliceBorders.W) && sliceBorders.W > 0f ? sliceBorders.W : 0f;

        if (flipX)
        {
            (rawL, rawR) = (rawR, rawL);
        }

        if (flipY)
        {
            (rawB, rawT) = (rawT, rawB);
        }

        float uL = DetMath.Clamp01(rawL / srcW);
        float uR = DetMath.Clamp01(rawR / srcW);
        if (uL + uR > 1f)
        {
            float inv = 1f / (uL + uR);
            uL *= inv;
            uR *= inv;
        }

        float vB = DetMath.Clamp01(rawB / srcH);
        float vT = DetMath.Clamp01(rawT / srcH);
        if (vB + vT > 1f)
        {
            float inv = 1f / (vB + vT);
            vB *= inv;
            vT *= inv;
        }

        if (uL <= UvEps)
        {
            uL = 0f;
        }

        if (uR <= UvEps)
        {
            uR = 0f;
        }

        if (vB <= UvEps)
        {
            vB = 0f;
        }

        if (vT <= UvEps)
        {
            vT = 0f;
        }

        float effSrcL = uL * srcW;
        float effSrcR = uR * srcW;
        float effSrcB = vB * srcH;
        float effSrcT = vT * srcH;

        bool hasHorizBorders = (uL + uR) > UvEps;
        bool hasVertBorders = (vB + vT) > UvEps;
        bool hasHorizMid = (1f - uL - uR) > UvEps;
        bool hasVertMid = (1f - vB - vT) > UvEps;

        double bL = (double)effSrcL * scale;
        double bR = (double)effSrcR * scale;
        double bB = (double)effSrcB * scale;
        double bT = (double)effSrcT * scale;

        if (hasHorizBorders && !hasVertBorders)
        {
            // Horizontal 3-slice: entire source height maps to dstH, so preserve end-cap aspect with dstH / srcH.
            double aspectScale = (double)dstH / srcH;
            bL *= aspectScale;
            bR *= aspectScale;
        }
        else if (hasVertBorders && !hasHorizBorders)
        {
            // Vertical 3-slice: entire source width maps to dstW, so preserve end-cap aspect with dstW / srcW.
            double aspectScale = (double)dstW / srcW;
            bB *= aspectScale;
            bT *= aspectScale;
        }
        else if (hasVertBorders && !hasVertMid && hasHorizBorders && hasHorizMid)
        {
            // No vertical middle texels (B+T >= srcH): bottom+top borders fill dstH and horizontal borders match ratio.
            double vertSrcSum = (double)effSrcB + effSrcT;
            if (vertSrcSum > MinExtent)
            {
                double vertRatio = dstH / vertSrcSum;
                bB = effSrcB * vertRatio;
                bT = effSrcT * vertRatio;
                bL *= vertRatio;
                bR *= vertRatio;
            }
        }
        else if (hasHorizBorders && !hasHorizMid && hasVertBorders && hasVertMid)
        {
            // No horizontal middle texels (L+R >= srcW): left+right borders fill dstW and vertical borders match ratio.
            double horizSrcSum = (double)effSrcL + effSrcR;
            if (horizSrcSum > MinExtent)
            {
                double horizRatio = dstW / horizSrcSum;
                bL = effSrcL * horizRatio;
                bR = effSrcR * horizRatio;
                bB *= horizRatio;
                bT *= horizRatio;
            }
        }

        // Uniform aspect-preserving shrink whenever destination is smaller than combined borders on either axis.
        double horizBorderSum = bL + bR;
        double vertBorderSum = bB + bT;
        double shrinkX = (horizBorderSum > dstW && horizBorderSum > MinExtent) ? (dstW / horizBorderSum) : 1.0;
        double shrinkY = (vertBorderSum > dstH && vertBorderSum > MinExtent) ? (dstH / vertBorderSum) : 1.0;
        double shrink = shrinkX < shrinkY ? shrinkX : shrinkY;
        if (shrink < 1.0)
        {
            bL *= shrink;
            bR *= shrink;
            bB *= shrink;
            bT *= shrink;
        }

        // Close any remaining gap on an axis whose source has zero middle span so coverage stays 100% with no hole.
        if (hasHorizBorders && !hasHorizMid)
        {
            double sum = bL + bR;
            if (sum > MinExtent)
            {
                double fill = dstW / sum;
                bL *= fill;
                bR *= fill;
            }
        }

        if (hasVertBorders && !hasVertMid)
        {
            double sum = bB + bT;
            if (sum > MinExtent)
            {
                double fill = dstH / sum;
                bB *= fill;
                bT *= fill;
            }
        }

        float fbL = (float)bL;
        float fbB = (float)bB;
        float fbR = (float)bR;
        float fbT = (float)bT;

        return new NineSliceLayout
        {
            Borders = new Vec4(fbL, fbB, fbR, fbT),
            XCut = ComputeMonotonicAxisCuts(fbL, fbR, dstW),
            YCut = ComputeMonotonicAxisCuts(fbB, fbT, dstH),
            UvBorders = new Vec4(uL, vB, uR, vT),
        };
    }

    private static Vec4 ComputeMonotonicAxisCuts(float borderStart, float borderEnd, float targetExtent)
    {
        const float CutEps = 1e-5f;

        float c1 = DetMath.Clamp01(borderStart / targetExtent);
        float c2 = DetMath.Clamp01(1f - (borderEnd / targetExtent));

        if (c1 <= CutEps)
        {
            c1 = 0f;
        }

        if (1f - c2 <= CutEps)
        {
            c2 = 1f;
        }

        if (c2 - c1 <= CutEps)
        {
            if (c1 <= CutEps)
            {
                c1 = 0f;
                c2 = 0f;
            }
            else if (1f - c2 <= CutEps)
            {
                c1 = 1f;
                c2 = 1f;
            }
            else
            {
                float mid = DetMath.Clamp01((c1 + c2) * 0.5f);
                c1 = mid;
                c2 = mid;
            }
        }

        return new Vec4(0f, c1, c2, 1f);
    }

    /// <summary>
    /// Expands a 9-sliced SpriteData into up to 9 sub-quads sharing the exact same SpriteSortKey (bucket/depth/overlay order/state)
    /// so all 9-slice panels stay contiguous and batch into ONE single instanced GPU draw call (0 GC allocations).
    /// </summary>
    private static void EmitNineSliceSubQuads(
        in SpriteData sp,
        TextureAssetData* tex,
        Vec3 origin,
        Vec3 right,
        Vec3 up,
        Vec3 fwd,
        Vec4 uv,
        Vec4 localUv,
        Vec4 localSizeAndFlags,
        Vec4 customParams,
        in SpriteSortKey baseKey,
        int baseOrigIdx,
        byte depthTest,
        ShaderHandle sh,
        ref NativeList<SpriteSortItem> items)
    {
        float srcW = float.IsFinite(sp.SourcePixelSize.X) && sp.SourcePixelSize.X > 0f ? sp.SourcePixelSize.X : 0f;
        float srcH = float.IsFinite(sp.SourcePixelSize.Y) && sp.SourcePixelSize.Y > 0f ? sp.SourcePixelSize.Y : 0f;
        if (srcW <= 0f || srcH <= 0f)
        {
            if (tex != null && tex->Width > 0 && tex->Height > 0)
            {
                if (srcW <= 0f)
                {
                    srcW = tex->Width * DetMath.Abs(uv.Z);
                }

                if (srcH <= 0f)
                {
                    srcH = tex->Height * DetMath.Abs(uv.W);
                }
            }

            if (srcW <= 0f)
            {
                srcW = sp.Size.X;
            }

            if (srcH <= 0f)
            {
                srcH = sp.Size.Y;
            }
        }

        NineSliceLayout layout = ComputeNineSliceLayout(
            sp.Size,
            new Vec2(srcW, srcH),
            sp.SliceBorders,
            sp.SliceScale,
            flipX: uv.Z < 0f,
            flipY: uv.W < 0f);

        float* xCut = stackalloc float[4];
        xCut[0] = layout.XCut.X;
        xCut[1] = layout.XCut.Y;
        xCut[2] = layout.XCut.Z;
        xCut[3] = layout.XCut.W;

        float* yCut = stackalloc float[4];
        yCut[0] = layout.YCut.X;
        yCut[1] = layout.YCut.Y;
        yCut[2] = layout.YCut.Z;
        yCut[3] = layout.YCut.W;

        // Source UV cuts (top-down PNG v=0 at top, v=1 at bottom; screen +Y goes bottom row=0 -> middle row=1 -> top row=2)
        float uL = layout.UvBorders.X;
        float vB = layout.UvBorders.Y;
        float uR = layout.UvBorders.Z;
        float vT = layout.UvBorders.W;

        float* uStart = stackalloc float[3];
        float* uLen = stackalloc float[3];
        uStart[0] = 0f;
        uLen[0] = uL;
        uStart[1] = uL;
        uLen[1] = 1f - uL - uR;
        uStart[2] = 1f - uR;
        uLen[2] = uR;

        // Row 0 = bottom (v in [1-vB, 1]), Row 1 = middle (v in [vT, 1-vB]), Row 2 = top (v in [0, vT])
        float* vStart = stackalloc float[3];
        float* vLen = stackalloc float[3];
        vStart[0] = 1f - vB;
        vLen[0] = vB;
        vStart[1] = vT;
        vLen[1] = 1f - vT - vB;
        vStart[2] = 0f;
        vLen[2] = vT;

        int subIdx = 0;
        for (int row = 0; row < 3; row++)
        {
            float dy = yCut[row + 1] - yCut[row];
            if (dy <= 1e-5f || vLen[row] <= 1e-6f)
            {
                continue;
            }

            for (int col = 0; col < 3; col++)
            {
                if (sp.DrawMode == SpriteDrawMode.SlicedNoCenter && row == 1 && col == 1)
                {
                    continue;
                }

                float dx = xCut[col + 1] - xCut[col];
                if (dx <= 1e-5f || uLen[col] <= 1e-6f)
                {
                    continue;
                }

                Vec3 subOrigin = origin + right * xCut[col] + up * yCut[row];
                Vec3 subRight = right * dx;
                Vec3 subUp = up * dy;

                Mat4 subMat = new Mat4
                {
                    C0 = new Vec4(subRight, 0f),
                    C1 = new Vec4(subUp, 0f),
                    C2 = new Vec4(fwd, 0f),
                    C3 = new Vec4(subOrigin, 1f),
                };

                Vec4 subUv = new Vec4(
                    uv.X + uStart[col] * uv.Z,
                    uv.Y + vStart[row] * uv.W,
                    uLen[col] * uv.Z,
                    vLen[row] * uv.W);

                float localV0 = 1f - yCut[row + 1];
                float localV1 = 1f - yCut[row];
                Vec4 subLocalUv = new Vec4(
                    localUv.X + xCut[col] * localUv.Z,
                    localUv.Y + localV0 * localUv.W,
                    dx * localUv.Z,
                    (localV1 - localV0) * localUv.W);

                SpriteSortKey subKey = baseKey;
                subKey.OriginalIndex = baseOrigIdx + subIdx++;
                items.Add(new SpriteSortItem
                {
                    Key = subKey,
                    Shader = sh,
                    DepthTest = depthTest,
                    HasClipRect = sp.HasClipRect,
                    ClipRect = sp.ClipRect,
                    Instance = new SpriteGpuInstance
                    {
                        Model = subMat,
                        UvRect = subUv,
                        Color = sp.Color,
                        CustomParams = customParams,
                        LocalUvRect = subLocalUv,
                        LocalSizeAndFlags = localSizeAndFlags,
                    },
                });
            }
        }
    }

    private static void GatherAndBatchRig2D(
        in RenderShaderDefaults shaders,
        in EngineWorld world,
        in CameraData cam,
        bool deformFresh,
        ref LinearArena scratchArena,
        ref NativeList<Rig2DVertexGpu> outVerts,
        ref NativeList<uint> outIndices,
        ref NativeList<Rig2DBatchCmd> outBatches,
        ref RenderStats stats,
        LogState* log = null)
    {
        int instCount = world.Rigs.InstanceCount;
        if (instCount == 0)
        {
            return;
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            var items = NativeList<Rig2DSortItem>.CreateInArena(ref scratchArena, instCount, 16);
            for (int i = 0; i < instCount; i++)
            {
                ref readonly Rig2DInstanceData inst = ref world.Rigs.Instances[i];
                if (inst.Visible == 0 || (inst.LayerMask & cam.LayerMask) == 0)
                {
                    continue;
                }

                Rig2DAssetData* asset = Rig2DSystem.TryGetAsset(in world.Rigs, inst.Asset);
                if (asset == null || asset->SlotCount <= 0 || asset->BoneCount <= 0)
                {
                    continue;
                }

                int td = TransformSystem.GetDenseIndex(in world.Transforms, inst.Entity);
                if (td < 0)
                {
                    continue;
                }

                byte bucket = inst.DepthTest != 0 ? (byte)0 : (byte)1;
                float viewDepth = bucket == 0 ? ComputeViewDepth(in cam, world.Transforms.WorldPosition[td]) : 0f;
                items.Add(new Rig2DSortItem
                {
                    ViewDepth = viewDepth,
                    OriginalIndex = i,
                    InstanceIndex = i,
                    OverlayOrder = bucket == 1 ? inst.OverlayOrder : (short)0,
                    Bucket = bucket,
                });
            }

            if (items.Count == 0)
            {
                return;
            }

            SortRig2DItems(items.Data, 0, items.Count - 1);

            int batchStart = outBatches.Count;
            bool warnedCap = false;

            for (int ii = 0; ii < items.Count; ii++)
            {
                ref readonly Rig2DInstanceData inst = ref world.Rigs.Instances[items[ii].InstanceIndex];
                Rig2DAssetData* asset = Rig2DSystem.TryGetAsset(in world.Rigs, inst.Asset);
                if (asset == null)
                {
                    continue;
                }

                int td = TransformSystem.GetDenseIndex(in world.Transforms, inst.Entity);
                if (td < 0)
                {
                    continue;
                }

                Mat4 worldMat = world.Transforms.WorldMatrix[td];
                Vec3 pos = world.Transforms.WorldPosition[td];
                Vec3 right, up;

                if (inst.Billboard == SpriteBillboardMode.Spherical)
                {
                    Vec3 scl = world.Transforms.LocalScale[td];
                    right = cam.Right * scl.X;
                    up = cam.CameraUp * scl.Y;
                }
                else if (inst.Billboard == SpriteBillboardMode.CylindricalY)
                {
                    Vec3 scl = world.Transforms.LocalScale[td];
                    Vec3 toCam = cam.ShakenPosition - pos;
                    toCam.Y = 0f;
                    Vec3 fwd = toCam.LengthSq() > 1e-6f ? toCam.Normalized() : Vec3.UnitZ;
                    right = Vec3.Cross(Vec3.Up, fwd).Normalized() * scl.X;
                    up = Vec3.Up * scl.Y;
                }
                else
                {
                    right = new Vec3(worldMat.C0.X, worldMat.C0.Y, worldMat.C0.Z);
                    up = new Vec3(worldMat.C1.X, worldMat.C1.Y, worldMat.C1.Z);
                }

                float invPpu = asset->PixelsPerUnit > 1e-5f ? (1f / asset->PixelsPerUnit) : 0.01f;
                float scaleX = invPpu * inst.Scale.X * (inst.FlipX != 0 ? -1f : 1f);
                float scaleY = invPpu * inst.Scale.Y * (inst.FlipY != 0 ? -1f : 1f);
                Vec2 originOff = asset->OriginOffset;

                Rig2DAffine2D* worldBones = world.Rigs.BoneWorld + inst.BoneSliceStart;
                Rig2DRuntimeSlotState* slotStates = world.Rigs.SlotStates + inst.SlotSliceStart;
                int* drawOrder = world.Rigs.DrawOrder + inst.SlotSliceStart;
                ShaderHandle sh = inst.CustomShader.IsValid ? inst.CustomShader : shaders.Rig2D;
                byte depthTest = inst.DepthTest != 0 ? (byte)1 : (byte)0;

                bool emittedAnyForRig = false;
                for (int di = 0; di < inst.SlotSliceCount; di++)
                {
                    int slotIdx = drawOrder[di];
                    if ((uint)slotIdx >= (uint)asset->SlotCount)
                    {
                        continue;
                    }

                    ref readonly Rig2DSlotSetupData slotSetup = ref asset->Slots[slotIdx];
                    ref readonly Rig2DRuntimeSlotState st = ref slotStates[slotIdx];
                    int attIdx = st.ActiveAttachmentIndex;
                    if ((uint)attIdx >= (uint)asset->AttachmentCount)
                    {
                        continue;
                    }

                    ref readonly Rig2DAttachmentData att = ref asset->Attachments[attIdx];
                    if (att.Kind == Rig2DAttachmentKind.None)
                    {
                        continue;
                    }

                    float combinedAlpha = st.LightColor.A * inst.Tint.A;
                    if (combinedAlpha <= 0.002f)
                    {
                        continue;
                    }

                    // Resolve sprite region (compressed BC3 atlas!) or fallback texture/UV
                    StringId regionKey = att.SpriteRegionName;
                    if (att.Kind == Rig2DAttachmentKind.Sequence && att.SeqFrameCount > 0 && asset->SequenceFrameNames != null)
                    {
                        int fi = Math.Clamp(st.SequenceFrame, 0, att.SeqFrameCount - 1);
                        regionKey = asset->SequenceFrameNames[att.SeqFrameStart + fi];
                    }

                    TextureHandle texH = att.FallbackTexture.IsValid ? att.FallbackTexture : asset->DefaultAtlasTexture;
                    Vec4 uvRect = (att.FallbackUvRect.Z != 0f || att.FallbackUvRect.W != 0f) ? att.FallbackUvRect : new Vec4(0f, 0f, 1f, 1f);
                    SpriteRegionData* reg = AssetSystem.TryGetSpriteRegion(in world.Assets, regionKey);
                    if (reg != null)
                    {
                        texH = reg->AtlasTexture;
                        uvRect = reg->UvRect;
                    }

                    int texSlot = -1;
                    uint texGen = 0u;
                    if (texH.IsValid)
                    {
                        TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, texH);
                        if (tex != null)
                        {
                            texSlot = tex->GpuSlot;
                            texGen = tex->GpuSlotGen;
                        }
                    }

                    Color32 lightCol = Color32.FromFloat(
                        st.LightColor.R * inst.Tint.R,
                        st.LightColor.G * inst.Tint.G,
                        st.LightColor.B * inst.Tint.B,
                        combinedAlpha);
                    Color32 darkCol = Color32.FromFloat(
                        st.DarkColor.R + inst.DarkTint.R,
                        st.DarkColor.G + inst.DarkTint.G,
                        st.DarkColor.B + inst.DarkTint.B,
                        inst.HitFlash);
                    float alphaCutoff = slotSetup.BlendMode == Rig2DBlendMode.Multiply ? -1f : 0f;

                    uint baseVert = (uint)outVerts.Count;
                    uint idxStart = (uint)outIndices.Count;
                    uint addedIndices = 0u;

                    if (att.Kind == Rig2DAttachmentKind.Region || att.Kind == Rig2DAttachmentKind.Sequence)
                    {
                        if (outVerts.Count + 4 > outVerts.Capacity || outIndices.Count + 6 > outIndices.Capacity)
                        {
                            warnedCap = true;
                            break;
                        }

                        Rig2DAffine2D bw = (uint)slotSetup.BoneIndex < (uint)inst.BoneSliceCount
                            ? worldBones[slotSetup.BoneIndex]
                            : Rig2DAffine2D.Identity;
                        Rig2DSystem.ComputeRegionQuadCorners(in att, in bw, out Vec2 bl, out Vec2 br, out Vec2 tr, out Vec2 tl);

                        Vec3 wBL = pos + right * ((bl.X - originOff.X) * scaleX) + up * ((bl.Y - originOff.Y) * scaleY);
                        Vec3 wBR = pos + right * ((br.X - originOff.X) * scaleX) + up * ((br.Y - originOff.Y) * scaleY);
                        Vec3 wTR = pos + right * ((tr.X - originOff.X) * scaleX) + up * ((tr.Y - originOff.Y) * scaleY);
                        Vec3 wTL = pos + right * ((tl.X - originOff.X) * scaleX) + up * ((tl.Y - originOff.Y) * scaleY);

                        outVerts.Add(new Rig2DVertexGpu { Position = wBL, Uv = new Vec2(uvRect.X, uvRect.Y + uvRect.W), LightColor = lightCol, DarkColor = darkCol, AlphaCutoff = alphaCutoff });
                        outVerts.Add(new Rig2DVertexGpu { Position = wBR, Uv = new Vec2(uvRect.X + uvRect.Z, uvRect.Y + uvRect.W), LightColor = lightCol, DarkColor = darkCol, AlphaCutoff = alphaCutoff });
                        outVerts.Add(new Rig2DVertexGpu { Position = wTR, Uv = new Vec2(uvRect.X + uvRect.Z, uvRect.Y), LightColor = lightCol, DarkColor = darkCol, AlphaCutoff = alphaCutoff });
                        outVerts.Add(new Rig2DVertexGpu { Position = wTL, Uv = new Vec2(uvRect.X, uvRect.Y), LightColor = lightCol, DarkColor = darkCol, AlphaCutoff = alphaCutoff });

                        outIndices.Add(baseVert + 0u);
                        outIndices.Add(baseVert + 1u);
                        outIndices.Add(baseVert + 2u);
                        outIndices.Add(baseVert + 0u);
                        outIndices.Add(baseVert + 2u);
                        outIndices.Add(baseVert + 3u);
                        addedIndices = 6u;
                    }
                    else if (att.Kind == Rig2DAttachmentKind.WeightedMesh)
                    {
                        int vc = att.VertexCount;
                        int ic = att.IndexCount;
                        if (vc <= 0 || ic <= 0)
                        {
                            continue;
                        }

                        if (outVerts.Count + vc > outVerts.Capacity || outIndices.Count + ic > outIndices.Capacity)
                        {
                            warnedCap = true;
                            break;
                        }

                        bool hasDeform = deformFresh && st.DeformVertexCount == vc &&
                                         st.DeformVertexOffset >= 0 &&
                                         st.DeformVertexOffset + vc <= world.Rigs.FrameDeformDeltas.Length;
                        Vec2* deformPtr = hasDeform ? (world.Rigs.FrameDeformDeltas.Ptr + st.DeformVertexOffset) : null;

                        for (int v = 0; v < vc; v++)
                        {
                            ref readonly Rig2DMeshVertex mv = ref asset->MeshVertices[att.VertexStart + v];
                            Vec2 delta = deformPtr != null ? deformPtr[v] : Vec2.Zero;
                            Vec2 skelP = Rig2DSystem.SkinMeshVertex(asset, worldBones, slotSetup.BoneIndex, in mv, delta);
                            Vec3 wp = pos + right * ((skelP.X - originOff.X) * scaleX) + up * ((skelP.Y - originOff.Y) * scaleY);
                            Vec2 remappedUv = new Vec2(uvRect.X + mv.Uv.X * uvRect.Z, uvRect.Y + mv.Uv.Y * uvRect.W);
                            outVerts.Add(new Rig2DVertexGpu
                            {
                                Position = wp,
                                Uv = remappedUv,
                                LightColor = lightCol,
                                DarkColor = darkCol,
                                AlphaCutoff = alphaCutoff,
                            });
                        }

                        for (int k = 0; k < ic; k++)
                        {
                            outIndices.Add(baseVert + asset->MeshIndices[att.IndexStart + k]);
                        }

                        addedIndices = (uint)ic;
                    }

                    if (addedIndices == 0u)
                    {
                        continue;
                    }

                    // Coalesce consecutive draws with identical GPU state into ONE batched draw call!
                    if (outBatches.Count > batchStart)
                    {
                        ref Rig2DBatchCmd prev = ref outBatches[outBatches.Count - 1];
                        if (prev.TextureGpuSlot == texSlot &&
                            prev.TextureGpuGen == texGen &&
                            prev.Shader == sh &&
                            prev.BlendMode == slotSetup.BlendMode &&
                            prev.DepthTest == depthTest &&
                            prev.IndexOffset + prev.IndexCount == idxStart)
                        {
                            prev.IndexCount += addedIndices;
                            emittedAnyForRig = true;
                            continue;
                        }
                    }

                    if (outBatches.Count >= outBatches.Capacity)
                    {
                        // Roll back vertices & indices emitted for this unbatchable slot so no orphans remain
                        outVerts.Count = (int)baseVert;
                        outIndices.Count = (int)idxStart;
                        warnedCap = true;
                        break;
                    }

                    emittedAnyForRig = true;
                    outBatches.Add(new Rig2DBatchCmd
                    {
                        TextureGpuSlot = texSlot,
                        TextureGpuGen = texGen,
                        Shader = sh,
                        BlendMode = slotSetup.BlendMode,
                        DepthTest = depthTest,
                        IndexOffset = idxStart,
                        IndexCount = addedIndices,
                    });
                }

                if (emittedAnyForRig)
                {
                    stats.Rig2DInstances++;
                }

                if (warnedCap)
                {
                    if (TryLatchExtractWarn(log, ExtractWarnCapRig2D))
                    {
                        LogSystem.Warn(log, $"BatchRenderer.GatherAndBatchRig2D capacity cap reached (verts={outVerts.Count}/{outVerts.Capacity}, indices={outIndices.Count}/{outIndices.Capacity}, batches={outBatches.Count}/{outBatches.Capacity})");
                    }

                    break;
                }
            }
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    private static void GatherAndBatchText(
        in RenderShaderDefaults shaders,
        in EngineWorld world,
        in CameraData cam,
        ref LinearArena scratchArena,
        ref NativeList<GlyphGpuInstance> outGlyphs,
        ref NativeList<TextBatchCmd> outBatches,
        ref RenderStats stats,
        LogState* log = null)
    {
        int count = world.RenderComponents.TextCount;
        if (count == 0)
        {
            return;
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            var items = NativeList<TextSortItem>.CreateInArena(ref scratchArena, count, 16);
            for (int i = 0; i < count; i++)
            {
                ref TextData td = ref world.RenderComponents.Texts[i];
                if (td.Visible == 0 || (td.LayerMask & cam.LayerMask) == 0)
                {
                    continue;
                }

                if (RenderComponentSystem.GetTextUtf8Length(in world.RenderComponents, in td) <= 0 || td.TypewriterProgress <= 0f)
                {
                    continue;
                }

                FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, td.Font);
                if (font == null)
                {
                    continue;
                }

                TextureAssetData* atlas = AssetSystem.TryGetTexture(in world.Assets, font->AtlasTexture);
                if (atlas == null || atlas->GpuSlot < 0)
                {
                    continue;
                }

                int tdIdx = TransformSystem.GetDenseIndex(in world.Transforms, td.Entity);
                Vec3 worldPos = tdIdx >= 0 ? world.Transforms.WorldPosition[tdIdx] : Vec3.Zero;
                byte depthTest = td.DepthTest != 0 ? (byte)1 : (byte)0;
                byte bucket = depthTest != 0 ? (byte)0 : (byte)1;
                float viewDepth = bucket == 0 ? ComputeViewDepth(in cam, worldPos) : 0f;
                ShaderHandle sh = td.CustomShader.IsValid ? td.CustomShader : shaders.SdfText;
                items.Add(new TextSortItem
                {
                    TextIndex = i,
                    AtlasTexGpuSlot = atlas->GpuSlot,
                    AtlasTexGpuGen = atlas->GpuSlotGen,
                    Shader = sh,
                    ViewDepth = viewDepth,
                    OverlayOrder = bucket == 1 ? td.OverlayOrder : (short)0,
                    Bucket = bucket,
                    DepthTest = depthTest,
                    HasClipRect = td.HasClipRect,
                    ClipRect = td.ClipRect,
                });
            }

            if (items.Count == 0)
            {
                return;
            }

            SortTextItems(items.Data, 0, items.Count - 1);

            int batchStart = outBatches.Count;
            for (int k = 0; k < items.Count; k++)
            {
                if (outGlyphs.Count >= outGlyphs.Capacity || outBatches.Count >= outBatches.Capacity)
                {
                    if (TryLatchExtractWarn(log, ExtractWarnCapText))
                    {
                        LogSystem.Warn(log, $"BatchRenderer.GatherAndBatchText capacity cap reached (glyphs={outGlyphs.Count}/{outGlyphs.Capacity}, batches={outBatches.Count}/{outBatches.Capacity})");
                    }

                    break;
                }

                TextSortItem item = items[k];
                ref TextData td = ref world.RenderComponents.Texts[item.TextIndex];
                FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, td.Font);
                if (font == null)
                {
                    continue;
                }

                uint baseGlyph = (uint)outGlyphs.Count;
                ReadOnlySpan<byte> textUtf8 = RenderComponentSystem.GetTextUtf8Span(in world.RenderComponents, in td);
                int emitted;
                fixed (AssetRegistry* assetsPtr = &world.Assets)
                {
                    emitted = TextLayoutSystem.LayoutTextIntoGlyphs(in td, textUtf8, font, assetsPtr, in world.Transforms, in cam, ref scratchArena, ref outGlyphs, log);
                }
                if (emitted <= 0)
                {
                    continue;
                }

                if (outBatches.Count > batchStart)
                {
                    ref TextBatchCmd prev = ref outBatches[outBatches.Count - 1];
                    if (prev.AtlasTexGpuSlot == item.AtlasTexGpuSlot &&
                        prev.AtlasTexGpuGen == item.AtlasTexGpuGen &&
                        prev.Shader == item.Shader &&
                        prev.DepthTest == item.DepthTest &&
                        ClipRectsEqual(prev.HasClipRect, in prev.ClipRect, item.HasClipRect, in item.ClipRect))
                    {
                        prev.InstanceCount += (uint)emitted;
                        stats.GlyphInstances += emitted;
                        continue;
                    }
                }

                if (outBatches.Count < outBatches.Capacity)
                {
                    outBatches.Add(new TextBatchCmd
                    {
                        AtlasTexGpuSlot = item.AtlasTexGpuSlot,
                        AtlasTexGpuGen = item.AtlasTexGpuGen,
                        Shader = item.Shader,
                        DepthTest = item.DepthTest,
                        HasClipRect = item.HasClipRect,
                        ClipRect = item.ClipRect,
                        BaseInstance = baseGlyph,
                        InstanceCount = (uint)emitted,
                    });
                    stats.GlyphInstances += emitted;
                }
            }
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    private static void GatherAndBatchParticles(
        in RenderShaderDefaults shaders,
        in EngineWorld world,
        in CameraData cam,
        ref LinearArena scratchArena,
        ref NativeList<ParticleGpuInstance> outParticles,
        ref NativeList<ParticleBatchCmd> outBatches,
        ref RenderStats stats,
        LogState* log = null)
    {
        ref readonly ParticleTable pt = ref world.Particles;
        int emCap = pt.EmitterCapacity;
        if (pt.ParticleCount <= 0 || emCap <= 0)
        {
            return;
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            byte* visibleEmitter = scratchArena.Alloc<byte>(emCap, 16);
            int* counts = scratchArena.Alloc<int>(emCap, 16);
            int* starts = scratchArena.AllocUninitialized<int>(emCap, 16);
            int* cursors = scratchArena.AllocUninitialized<int>(emCap, 16);
            int* emitCounts = scratchArena.Alloc<int>(emCap, 16);
            Vec4* emBaseCellUv = scratchArena.AllocUninitialized<Vec4>(emCap, 16);
            int* emCols = scratchArena.AllocUninitialized<int>(emCap, 16);
            int* emRows = scratchArena.AllocUninitialized<int>(emCap, 16);

            bool anyVisible = false;
            for (int es = 0; es < emCap; es++)
            {
                if (pt.EmitterAlive[es] != 0 && (pt.Emitters[es].LayerMask & cam.LayerMask) != 0)
                {
                    visibleEmitter[es] = 1;
                    anyVisible = true;

                    ref readonly ParticleEmitterData em = ref pt.Emitters[es];
                    int cols = em.AtlasColumns > 0 ? em.AtlasColumns : 1;
                    int rows = em.AtlasRows > 0 ? em.AtlasRows : 1;
                    Vec4 baseUv = (float.IsFinite(em.BaseUvRect.X) && float.IsFinite(em.BaseUvRect.Y) &&
                                   float.IsFinite(em.BaseUvRect.Z) && float.IsFinite(em.BaseUvRect.W) &&
                                   em.BaseUvRect.Z > 0f && em.BaseUvRect.W > 0f)
                        ? em.BaseUvRect
                        : new Vec4(0f, 0f, 1f, 1f);
                    emCols[es] = cols;
                    emRows[es] = rows;
                    emBaseCellUv[es] = new Vec4(baseUv.X, baseUv.Y, baseUv.Z / cols, baseUv.W / rows);
                }
            }
            if (!anyVisible)
            {
                return;
            }

            int totalVisible = 0;
            for (int p = 0; p < pt.ParticleCount; p++)
            {
                ushort es = pt.EmitterSlot[p];
                if (es < emCap && visibleEmitter[es] != 0)
                {
                    counts[es]++;
                    totalVisible++;
                }
            }
            if (totalVisible == 0)
            {
                return;
            }

            int avail = outParticles.Capacity - outParticles.Count;
            if (avail <= 0)
            {
                if (TryLatchExtractWarn(log, ExtractWarnCapParticles))
                {
                    LogSystem.Warn(log, $"BatchRenderer.GatherAndBatchParticles capacity cap reached ({outParticles.Count}/{outParticles.Capacity})");
                }

                return;
            }

            int baseOut = outParticles.Count;
            int running = 0;
            for (int es = 0; es < emCap; es++)
            {
                starts[es] = baseOut + running;
                cursors[es] = baseOut + running;
                int c = counts[es];
                if (c == 0)
                {
                    continue;
                }

                int take = (running + c <= avail) ? c : (avail - running);
                if (take < 0)
                {
                    take = 0;
                }

                emitCounts[es] = take;
                running += take;
            }

            if (running < totalVisible && TryLatchExtractWarn(log, ExtractWarnCapParticles))
            {
                LogSystem.Warn(log, $"BatchRenderer.GatherAndBatchParticles capacity cap reached ({baseOut + running}/{outParticles.Capacity})");
            }

            if (running == 0)
            {
                return;
            }

            outParticles.Count = baseOut + running;

            for (int p = 0; p < pt.ParticleCount; p++)
            {
                ushort es = pt.EmitterSlot[p];
                if (es >= emCap || visibleEmitter[es] == 0)
                {
                    continue;
                }

                int writeAt = cursors[es];
                if (writeAt >= starts[es] + emitCounts[es])
                {
                    continue;
                }

                cursors[es] = writeAt + 1;

                int cols = emCols[es];
                int rows = emRows[es];
                Vec4 bcUv = emBaseCellUv[es];

                int f0 = pt.FrameIndex[p];
                int col0 = f0 % cols;
                int row0 = f0 / cols;
                if (row0 >= rows)
                {
                    row0 = rows - 1;
                }

                Vec4 uv0 = new Vec4(bcUv.X + col0 * bcUv.Z, bcUv.Y + row0 * bcUv.W, bcUv.Z, bcUv.W);

                int f1 = pt.NextFrameIndex[p];
                int col1 = f1 % cols;
                int row1 = f1 / cols;
                if (row1 >= rows)
                {
                    row1 = rows - 1;
                }

                Vec4 uv1 = new Vec4(bcUv.X + col1 * bcUv.Z, bcUv.Y + row1 * bcUv.W, bcUv.Z, bcUv.W);

                float blend = DetMath.Clamp01(pt.FrameBlend[p]);
                ref readonly ParticleEmitterData emInst = ref pt.Emitters[es];
                float stretchScale = (float.IsFinite(emInst.VelocityStretchScale) && emInst.VelocityStretchScale > 0f)
                    ? emInst.VelocityStretchScale
                    : (emInst.StretchedBillboard != 0 ? ParticleSystem.DefaultVelocityStretchScale : 0f);

                float life = pt.Lifetime[p];
                float safeLife = (float.IsFinite(life) && life > 1e-6f) ? life : 1f;
                float normAge = DetMath.Clamp01(pt.Age[p] / safeLife);

                float speedMult = (emInst.UseSpeedCurve != 0 && emInst.SpeedCurve.Count > 0)
                    ? emInst.SpeedCurve.Evaluate(normAge)
                    : 1f;
                if (!float.IsFinite(speedMult))
                {
                    speedMult = 1f;
                }

                outParticles.Data[writeAt] = new ParticleGpuInstance
                {
                    PosSize = new Vec4(pt.PosX[p], pt.PosY[p], pt.PosZ[p], pt.Size[p]),
                    Color = pt.Color[p],
                    UvRect = uv0,
                    RotExtra = new Vec4(pt.Rotation[p], stretchScale, blend, 0f),
                    UvRectNext = uv1,
                    Velocity = new Vec4(pt.VelX[p] * speedMult, pt.VelY[p] * speedMult, pt.VelZ[p] * speedMult, normAge),
                    CustomParams = emInst.CustomParams,
                };
            }

            int batchStart = outBatches.Count;
            for (int es = 0; es < emCap; es++)
            {
                int count = emitCounts[es];
                if (count <= 0)
                {
                    continue;
                }

                if (outBatches.Count >= outBatches.Capacity)
                {
                    if (TryLatchExtractWarn(log, ExtractWarnCapParticleBatches))
                    {
                        LogSystem.Warn(log, $"BatchRenderer.GatherAndBatchParticles batch cap reached ({outBatches.Count}/{outBatches.Capacity})");
                    }

                    break;
                }

                ref readonly ParticleEmitterData em = ref pt.Emitters[es];
                int texSlot = -1;
                uint texGen = 0u;
                if (em.Texture.IsValid)
                {
                    TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, em.Texture);
                    if (tex != null)
                    {
                        texSlot = tex->GpuSlot;
                        texGen = tex->GpuSlotGen;
                    }
                }

                ShaderHandle sh = em.CustomShader.IsValid ? em.CustomShader : shaders.Particle;
                if (outBatches.Count > batchStart)
                {
                    ref ParticleBatchCmd prev = ref outBatches[outBatches.Count - 1];
                    if (prev.TextureGpuSlot == texSlot && prev.TextureGpuGen == texGen && prev.Shader == sh && prev.BlendMode == em.BlendMode)
                    {
                        prev.InstanceCount += (uint)count;
                        stats.ParticleInstances += count;
                        continue;
                    }
                }

                outBatches.Add(new ParticleBatchCmd
                {
                    TextureGpuSlot = texSlot,
                    TextureGpuGen = texGen,
                    Shader = sh,
                    BlendMode = em.BlendMode,
                    BaseInstance = (uint)starts[es],
                    InstanceCount = (uint)count,
                });
                stats.ParticleInstances += count;
            }
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeededSamplerChanged(int prevCount, int nextCount) => prevCount != nextCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClipRectsEqual(byte hasA, in Vec4 rectA, byte hasB, in Vec4 rectB)
    {
        if (hasA == 0 && hasB == 0)
        {
            return true;
        }

        if (hasA != hasB)
        {
            return false;
        }

        return rectA.X == rectB.X && rectA.Y == rectB.Y && rectA.Z == rectB.Z && rectA.W == rectB.W;
    }

    internal static bool TryComputeClipScissor(
        in Mat4 viewProj,
        in SDL.GPUViewport vp,
        in SDL.Rect camScissor,
        in Vec4 clipRect,
        out SDL.Rect outScissor)
    {
        outScissor = default;
        if (!float.IsFinite(clipRect.X) || !float.IsFinite(clipRect.Y) || !float.IsFinite(clipRect.Z) || !float.IsFinite(clipRect.W))
        {
            return false;
        }

        if (clipRect.Z <= 0f || clipRect.W <= 0f)
        {
            return false;
        }

        float x0 = clipRect.X;
        float y0 = clipRect.Y;
        float x1 = clipRect.X + clipRect.Z;
        float y1 = clipRect.Y + clipRect.W;
        Vec4 p0 = new Vec4(
            viewProj.C0.X * x0 + viewProj.C1.X * y0 + viewProj.C3.X,
            viewProj.C0.Y * x0 + viewProj.C1.Y * y0 + viewProj.C3.Y,
            viewProj.C0.Z * x0 + viewProj.C1.Z * y0 + viewProj.C3.Z,
            viewProj.C0.W * x0 + viewProj.C1.W * y0 + viewProj.C3.W);
        Vec4 p1 = new Vec4(
            viewProj.C0.X * x1 + viewProj.C1.X * y1 + viewProj.C3.X,
            viewProj.C0.Y * x1 + viewProj.C1.Y * y1 + viewProj.C3.Y,
            viewProj.C0.Z * x1 + viewProj.C1.Z * y1 + viewProj.C3.Z,
            viewProj.C0.W * x1 + viewProj.C1.W * y1 + viewProj.C3.W);
        if (p0.W <= 1e-6f || p1.W <= 1e-6f)
        {
            return false;
        }

        float ndcX0 = p0.X / p0.W;
        float ndcY0 = p0.Y / p0.W;
        float ndcX1 = p1.X / p1.W;
        float ndcY1 = p1.Y / p1.W;

        float sxMinF = vp.X + (MathF.Min(ndcX0, ndcX1) * 0.5f + 0.5f) * vp.W;
        float sxMaxF = vp.X + (MathF.Max(ndcX0, ndcX1) * 0.5f + 0.5f) * vp.W;
        float syMinF = vp.Y + (0.5f - MathF.Max(ndcY0, ndcY1) * 0.5f) * vp.H;
        float syMaxF = vp.Y + (0.5f - MathF.Min(ndcY0, ndcY1) * 0.5f) * vp.H;

        if (!float.IsFinite(sxMinF) || !float.IsFinite(sxMaxF) || !float.IsFinite(syMinF) || !float.IsFinite(syMaxF))
        {
            return false;
        }

        float camX0 = camScissor.X;
        float camY0 = camScissor.Y;
        float camX1 = camScissor.X + camScissor.W;
        float camY1 = camScissor.Y + camScissor.H;
        if (sxMaxF <= camX0 || sxMinF >= camX1 || syMaxF <= camY0 || syMinF >= camY1)
        {
            return false;
        }

        int minX = (int)MathF.Floor(Math.Clamp(sxMinF, camX0, camX1));
        int minY = (int)MathF.Floor(Math.Clamp(syMinF, camY0, camY1));
        int maxX = (int)MathF.Ceiling(Math.Clamp(sxMaxF, camX0, camX1));
        int maxY = (int)MathF.Ceiling(Math.Clamp(syMaxF, camY0, camY1));

        if (maxX <= minX || maxY <= minY)
        {
            return false;
        }

        outScissor = new SDL.Rect
        {
            X = minX,
            Y = minY,
            W = maxX - minX,
            H = maxY - minY,
        };
        return true;
    }

    /// <summary>
    /// Computes a texel-snapped right-handed orthographic LightViewProj matrix ([0, 1] clip Z)
    /// centered around lighting.ShadowCenter along lighting.SunDirection.
    /// </summary>
    public static Mat4 ComputeDirectionalLightViewProj(in SceneLighting lighting, uint shadowMapSize)
    {
        Vec3 sunDir = lighting.SunDirection.Normalized();
        if (!(sunDir.LengthSq() >= 1e-6f) || !float.IsFinite(sunDir.X) || !float.IsFinite(sunDir.Y) || !float.IsFinite(sunDir.Z))
        {
            sunDir = new Vec3(0.45f, 0.85f, 0.35f).Normalized();
        }

        float halfExtent = (float.IsFinite(lighting.ShadowDistance) && lighting.ShadowDistance > 0.001f)
            ? MathF.Max(lighting.ShadowDistance, 0.25f)
            : 28f;
        uint mapSize = shadowMapSize >= 256u ? shadowMapSize : 2048u;

        Vec3 refUp = DetMath.Abs(Vec3.Dot(sunDir, Vec3.UnitY)) > 0.98f ? Vec3.UnitZ : Vec3.UnitY;
        Vec3 forward = -sunDir;
        Vec3 right = Vec3.Cross(forward, refUp).Normalized();
        Vec3 lightUp = Vec3.Cross(right, forward);

        // Snap center along light right/up axes to exact shadow texel increments to prevent shimmer
        float texelWorld = (2f * halfExtent) / mapSize;
        Vec3 center = lighting.ShadowCenter;
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
        {
            center = Vec3.Zero;
        }

        float sx = MathF.Round(Vec3.Dot(center, right) / texelWorld) * texelWorld;
        float sy = MathF.Round(Vec3.Dot(center, lightUp) / texelWorld) * texelWorld;
        float sz = Vec3.Dot(center, forward);
        Vec3 snappedCenter = right * sx + lightUp * sy + forward * sz;

        float pullBack = halfExtent * 2.0f;
        float nearPlane = MathF.Min(0.5f, pullBack * 0.1f);
        Vec3 eye = snappedCenter + sunDir * pullBack;
        Mat4 lightView = Mat4.CreateLookAt(eye, snappedCenter, lightUp);
        Mat4 lightProj = Mat4.CreateOrtho(-halfExtent, halfExtent, -halfExtent, halfExtent, nearPlane, pullBack * 2.25f);
        return Mat4.Multiply(in lightProj, in lightView);
    }

    private static void GatherShadowCasters3D(
        in EngineWorld world,
        in SceneLighting lighting,
        int availableJointCount,
        int instanceLimit,
        ref LinearArena scratchArena,
        ref NativeList<Instance3DGpu> outInstances,
        ref NativeList<Batch3DCmd> outShadowBatches,
        LogState* log = null)
    {
        int count = world.RenderComponents.MeshRendererCount;
        if (count == 0 || instanceLimit <= 0)
        {
            return;
        }

        int maxOutCount = Math.Min(outInstances.Capacity, outInstances.Count + instanceLimit);
        float halfExtent = (float.IsFinite(lighting.ShadowDistance) && lighting.ShadowDistance > 0.001f)
            ? MathF.Max(lighting.ShadowDistance, 0.25f)
            : 28f;
        float maxRadius = halfExtent * 1.85f;
        Vec3 shadowCenter = lighting.ShadowCenter;
        if (!float.IsFinite(shadowCenter.X) || !float.IsFinite(shadowCenter.Y) || !float.IsFinite(shadowCenter.Z))
        {
            shadowCenter = Vec3.Zero;
        }

        ArenaMarker mark = scratchArena.SaveMarker();
        try
        {
            var items = NativeList<Draw3DSortItem>.CreateInArena(ref scratchArena, count, 64);

            for (int i = 0; i < count; i++)
            {
                ref MeshRendererData mr = ref world.RenderComponents.MeshRenderers[i];
                if (mr.Visible == 0 || mr.CastShadow == 0)
                {
                    continue;
                }

                MeshAssetData* mesh = AssetSystem.TryGetMesh(in world.Assets, mr.Mesh);
                if (mesh == null || mesh->GpuSlot < 0)
                {
                    continue;
                }

                MaterialAssetData* mat = AssetSystem.TryGetMaterial(in world.Assets, mr.Material);
                if (mat != null && mat->AlphaMode == MaterialAlphaMode.Blend)
                {
                    continue; // Transparent meshes do not cast opaque depth shadows
                }

                int td = TransformSystem.GetDenseIndex(in world.Transforms, mr.Entity);
                if (td < 0)
                {
                    continue;
                }

                Mat4 worldMat = world.Transforms.WorldMatrix[td];

                Bounds3 wb = mesh->LocalBounds.Transform(in worldMat);
                Vec3 objCenter = (wb.Min + wb.Max) * 0.5f;
                float objRadius = (wb.Max - wb.Min).Length() * 0.5f;
                float distSq = Vec3.DistanceSq(objCenter, shadowCenter);
                float cullR = maxRadius + objRadius;
                if (distSq > cullR * cullR)
                {
                    continue;
                }

                int jointOff = -1;
                if (mesh->HasSkinning != 0 && availableJointCount > 0)
                {
                    AnimPlayerData* ap = AnimationSystem.TryGetPlayer(in world.Animations, mr.AnimPlayer);
                    if (ap != null && ap->FrameJointCount > 0 &&
                        ap->FrameJointOffset >= 0 &&
                        ap->FrameJointOffset + ap->FrameJointCount <= availableJointCount)
                    {
                        jointOff = ap->FrameJointOffset;
                    }
                }

                MaterialAlphaMode shadowAlphaMode = (mat != null && mat->AlphaMode == MaterialAlphaMode.Mask)
                    ? MaterialAlphaMode.Mask : MaterialAlphaMode.Opaque;
                byte doubleSided = (mat != null && mat->DoubleSided != 0) ? (byte)1 : (byte)0;
                int texSlot = -1;
                uint texGen = 0u;
                if (shadowAlphaMode == MaterialAlphaMode.Mask && mat != null && mat->BaseColorTexture.IsValid)
                {
                    TextureAssetData* tex = AssetSystem.TryGetTexture(in world.Assets, mat->BaseColorTexture);
                    if (tex != null)
                    {
                        texSlot = tex->GpuSlot;
                        texGen = tex->GpuSlotGen;
                    }
                }
                float alphaCutoff = shadowAlphaMode == MaterialAlphaMode.Mask && mat != null ? mat->AlphaCutoff : 0f;
                float baseAlpha = mat != null ? mat->BaseColorFactor.A * mr.Tint.A : mr.Tint.A;

                ulong key = ((ulong)shadowAlphaMode << 58)
                          | ((ulong)doubleSided << 57)
                          | ((ulong)((uint)(texSlot + 1) & 0xFFFFu) << 20)
                          | ((ulong)((uint)mesh->GpuSlot & 0xFFFFFu));

                items.Add(new Draw3DSortItem
                {
                    SortKey = key,
                    OriginalIndex = i,
                    MeshGpuSlot = mesh->GpuSlot,
                    MeshGpuGen = mesh->GpuSlotGen,
                    TextureGpuSlot = texSlot,
                    TextureGpuGen = texGen,
                    AlphaMode = shadowAlphaMode,
                    DoubleSided = doubleSided,
                    Instance = new Instance3DGpu
                    {
                        Model = worldMat,
                        BaseColor = new ColorF(1f, 1f, 1f, baseAlpha),
                        Extra = new Vec4(0f, alphaCutoff, jointOff, 0f),
                    },
                });
            }

            if (items.Count == 0)
            {
                return;
            }

            Sort3DItems(items.Data, 0, items.Count - 1);

            int idx = 0;
            while (idx < items.Count)
            {
                if (outInstances.Count >= maxOutCount || outShadowBatches.Count >= outShadowBatches.Capacity)
                {
                    if (TryLatchExtractWarn(log, ExtractWarnCapShadows))
                    {
                        LogSystem.Warn(log, $"BatchRenderer.GatherShadowCasters3D capacity cap reached (instances={outInstances.Count}/{maxOutCount}, shadowBatches={outShadowBatches.Count}/{outShadowBatches.Capacity})");
                    }

                    break;
                }

                Draw3DSortItem first = items[idx];
                uint baseInst = (uint)outInstances.Count;
                uint instCount = 0;

                while (idx < items.Count &&
                       items[idx].AlphaMode == first.AlphaMode &&
                       items[idx].DoubleSided == first.DoubleSided &&
                       items[idx].TextureGpuSlot == first.TextureGpuSlot &&
                       items[idx].TextureGpuGen == first.TextureGpuGen &&
                       items[idx].MeshGpuSlot == first.MeshGpuSlot &&
                       items[idx].MeshGpuGen == first.MeshGpuGen &&
                       outInstances.Count < maxOutCount)
                {
                    outInstances.Add(items[idx].Instance);
                    instCount++;
                    idx++;
                }

                if (instCount > 0 && outShadowBatches.Count < outShadowBatches.Capacity)
                {
                    outShadowBatches.Add(new Batch3DCmd
                    {
                        MeshGpuSlot = first.MeshGpuSlot,
                        MeshGpuGen = first.MeshGpuGen,
                        TextureGpuSlot = first.TextureGpuSlot,
                        TextureGpuGen = first.TextureGpuGen,
                        NormalTexGpuSlot = -1,
                        MrTexGpuSlot = -1,
                        OcclusionTexGpuSlot = -1,
                        EmissiveTexGpuSlot = -1,
                        Shader = ShaderHandle.Invalid,
                        AlphaMode = first.AlphaMode,
                        DoubleSided = first.DoubleSided,
                        BaseInstance = baseInst,
                        InstanceCount = instCount,
                    });
                }
            }
        }
        finally
        {
            scratchArena.Rollback(mark);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float PackPbrExtraW(float normalScale, float occlusionStrength)
    {
        float ns = float.IsFinite(normalScale) ? DetMath.Clamp(normalScale, 0f, 4f) : 1f;
        float oc = float.IsFinite(occlusionStrength) ? DetMath.Clamp01(occlusionStrength) : 1f;
        uint nsQ = (uint)(ns * (16383f / 4f) + 0.5f) & 0x3FFFu;
        uint ocQ = (uint)(oc * 16383f + 0.5f) & 0x3FFFu;
        // Tag bits [29..31] = 0b001 -> exponent always in [64..127], strictly finite positive normal float!
        uint packed = 0x2000_0000u | nsQ | (ocQ << 14);
        return BitConverter.UInt32BitsToSingle(packed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SDL.GPUTextureSamplerBinding ResolveSamplerBinding(in GpuContext gpu, int texSlot, uint texGen, nint fallbackTex)
    {
        nint tex = fallbackTex;
        nint samp = gpu.SamplerLinearWrap;
        if (IsTextureSlotValid(in gpu, texSlot, texGen))
        {
            ref GpuTextureSlot gt = ref gpu.Textures[texSlot];
            tex = gt.Texture;
            if (gt.NearestFilter != 0)
            {
                samp = gpu.SamplerNearestClamp;
            }
            else if (gt.ClampEdge != 0)
            {
                samp = gpu.SamplerLinearClamp;
            }
        }

        return new SDL.GPUTextureSamplerBinding { Texture = tex, Sampler = samp };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindFragmentTexture(nint pass, in GpuContext gpu, int texSlot, uint texGen)
    {
        SDL.GPUTextureSamplerBinding binding = ResolveSamplerBinding(in gpu, texSlot, texGen, gpu.DefaultWhiteTexture);
        SDL.BindGPUFragmentSamplers(pass, 0, (nint)(&binding), 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindFragmentTextureAndShadow(nint pass, in GpuContext gpu, int texSlot, uint texGen, bool shadowsRendered)
    {
        SDL.GPUTextureSamplerBinding* bindings = stackalloc SDL.GPUTextureSamplerBinding[2];
        bindings[0] = ResolveSamplerBinding(in gpu, texSlot, texGen, gpu.DefaultWhiteTexture);
        bindings[1] = new SDL.GPUTextureSamplerBinding
        {
            Texture = (shadowsRendered && gpu.ShadowDepthTexture != nint.Zero) ? gpu.ShadowDepthTexture : gpu.DefaultWhiteTexture,
            Sampler = gpu.SamplerNearestClamp,
        };
        SDL.BindGPUFragmentSamplers(pass, 0, (nint)bindings, 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindFragmentPbrTextures(nint pass, in GpuContext gpu, in Batch3DCmd b, bool shadowsRendered, int samplerCount)
    {
        uint count = (uint)Math.Clamp(samplerCount, 1, 6);
        SDL.GPUTextureSamplerBinding* bindings = stackalloc SDL.GPUTextureSamplerBinding[6];
        bindings[0] = ResolveSamplerBinding(in gpu, b.TextureGpuSlot, b.TextureGpuGen, gpu.DefaultWhiteTexture);
        bindings[1] = new SDL.GPUTextureSamplerBinding
        {
            Texture = (shadowsRendered && gpu.ShadowDepthTexture != nint.Zero) ? gpu.ShadowDepthTexture : gpu.DefaultWhiteTexture,
            Sampler = gpu.SamplerNearestClamp,
        };
        nint flatNorm = gpu.DefaultFlatNormalTexture != nint.Zero ? gpu.DefaultFlatNormalTexture : gpu.DefaultWhiteTexture;
        bindings[2] = ResolveSamplerBinding(in gpu, b.NormalTexGpuSlot, b.NormalTexGpuGen, flatNorm);
        bindings[3] = ResolveSamplerBinding(in gpu, b.MrTexGpuSlot, b.MrTexGpuGen, gpu.DefaultWhiteTexture);
        bindings[4] = ResolveSamplerBinding(in gpu, b.OcclusionTexGpuSlot, b.OcclusionTexGpuGen, gpu.DefaultWhiteTexture);
        bindings[5] = ResolveSamplerBinding(in gpu, b.EmissiveTexGpuSlot, b.EmissiveTexGpuGen, gpu.DefaultWhiteTexture);
        SDL.BindGPUFragmentSamplers(pass, 0, (nint)bindings, count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint Select3DPipeline(GpuShaderSlot* s, MaterialAlphaMode alphaMode, byte doubleSided, bool useHdr)
    {
        if (useHdr)
        {
            if (alphaMode == MaterialAlphaMode.Blend)
            {
                return (doubleSided != 0 && s->PipelineAlphaBlendCullNoneHdr != nint.Zero)
                    ? s->PipelineAlphaBlendCullNoneHdr
                    : s->PipelineAlphaBlendHdr;
            }

            return (doubleSided != 0 && s->PipelineOpaqueCullNoneHdr != nint.Zero)
                ? s->PipelineOpaqueCullNoneHdr
                : s->PipelineOpaqueHdr;
        }

        if (alphaMode == MaterialAlphaMode.Blend)
        {
            return (doubleSided != 0 && s->PipelineAlphaBlendCullNone != nint.Zero) ? s->PipelineAlphaBlendCullNone : s->PipelineAlphaBlend;
        }

        return (doubleSided != 0 && s->PipelineOpaqueCullNone != nint.Zero) ? s->PipelineOpaqueCullNone : s->PipelineOpaque;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint SelectQuadPipeline(GpuShaderSlot* s, int blendMode, bool depthTest, bool useHdr)
    {
        if (useHdr)
        {
            if (!depthTest)
            {
                if (blendMode == 2 && s->PipelineAdditiveNoDepthHdr != nint.Zero)
                {
                    return s->PipelineAdditiveNoDepthHdr;
                }

                return s->PipelineOverlayNoDepthHdr;
            }

            return blendMode switch
            {
                0 => s->PipelineOpaqueHdr,
                2 => s->PipelineAdditiveHdr,
                _ => s->PipelineAlphaBlendHdr,
            };
        }

        if (!depthTest)
        {
            if (blendMode == 2 && s->PipelineAdditiveNoDepth != nint.Zero)
            {
                return s->PipelineAdditiveNoDepth;
            }

            return s->PipelineOverlayNoDepth;
        }
        return blendMode switch
        {
            0 => s->PipelineOpaque,
            2 => s->PipelineAdditive,
            _ => s->PipelineAlphaBlend,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint SelectRig2DPipeline(GpuShaderSlot* s, Rig2DBlendMode blendMode, bool depthTest, bool useHdr)
    {
        if (useHdr)
        {
            if (!depthTest)
            {
                return blendMode switch
                {
                    Rig2DBlendMode.Additive => s->PipelineAdditiveNoDepthHdr != nint.Zero ? s->PipelineAdditiveNoDepthHdr : s->PipelineOverlayNoDepthHdr,
                    Rig2DBlendMode.Multiply => s->PipelineMultiplyNoDepthHdr != nint.Zero ? s->PipelineMultiplyNoDepthHdr : s->PipelineOverlayNoDepthHdr,
                    _ => s->PipelineOverlayNoDepthHdr,
                };
            }

            return blendMode switch
            {
                Rig2DBlendMode.Additive => s->PipelineAdditiveHdr,
                Rig2DBlendMode.Multiply => s->PipelineMultiplyHdr != nint.Zero ? s->PipelineMultiplyHdr : s->PipelineAlphaBlendHdr,
                _ => s->PipelineAlphaBlendHdr,
            };
        }

        if (!depthTest)
        {
            return blendMode switch
            {
                Rig2DBlendMode.Additive => s->PipelineAdditiveNoDepth != nint.Zero ? s->PipelineAdditiveNoDepth : s->PipelineOverlayNoDepth,
                Rig2DBlendMode.Multiply => s->PipelineMultiplyNoDepth != nint.Zero ? s->PipelineMultiplyNoDepth : s->PipelineOverlayNoDepth,
                _ => s->PipelineOverlayNoDepth,
            };
        }
        return blendMode switch
        {
            Rig2DBlendMode.Additive => s->PipelineAdditive,
            Rig2DBlendMode.Multiply => s->PipelineMultiply != nint.Zero ? s->PipelineMultiply : s->PipelineAlphaBlend,
            _ => s->PipelineAlphaBlend,
        };
    }

    private static FrameUniformsGpu BuildFrameUniforms(in RenderCameraSnapshot cam, in RenderPacket packet, uint activeShadowMapSize, bool hdrOutput)
    {
        ref readonly SceneLighting l = ref packet.Lighting;
        bool hasShadow = activeShadowMapSize > 0u && l.ShadowsEnabled != 0;
        float bias = l.ShadowBias > 0f ? l.ShadowBias : 0.0018f;
        float strength = hasShadow ? DetMath.Clamp01(l.ShadowStrength > 0f ? l.ShadowStrength : 0.72f) : 0f;
        float invMap = hasShadow ? (1f / activeShadowMapSize) : 0f;
        float normalBias = l.ShadowNormalBias >= 0f ? l.ShadowNormalBias : 0.04f;

        return new FrameUniformsGpu
        {
            ViewProj = cam.ViewProjMatrix,
            CameraPosTime = new Vec4(cam.ShakenPosition, packet.WorldTotalTime),
            SunDirIntensity = new Vec4(l.SunDirection, l.SunIntensity),
            SunColor = l.SunColor,
            AmbientSky = l.AmbientSky,
            AmbientGround = l.AmbientGround,
            FogColorDensity = new Vec4(l.FogColor.R, l.FogColor.G, l.FogColor.B, l.FogDensity),
            PointLightPos0 = l.PointLightPos0,
            PointLightPos1 = l.PointLightPos1,
            PointLightPos2 = l.PointLightPos2,
            PointLightPos3 = l.PointLightPos3,
            PointLightColor0 = l.PointLightColor0,
            PointLightColor1 = l.PointLightColor1,
            PointLightColor2 = l.PointLightColor2,
            PointLightColor3 = l.PointLightColor3,
            LightViewProj = hasShadow ? packet.ShadowLightViewProj : Mat4.Identity,
            ShadowParams = new Vec4(bias, strength, invMap, normalBias),
            PostFxFlags = new Vec4(hdrOutput ? 1f : 0f, 0f, 0f, 0f),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Draw3DKey Extract3DKey(in Draw3DSortItem item) => new Draw3DKey
    {
        SortKey = item.SortKey,
        ShaderRaw = item.Shader.Raw,
        ViewDepth = item.ViewDepth,
        OriginalIndex = item.OriginalIndex,
        AlphaMode = item.AlphaMode,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Compare3DKey(in Draw3DKey a, in Draw3DKey b)
    {
        if (a.AlphaMode != b.AlphaMode)
        {
            return a.AlphaMode < b.AlphaMode ? -1 : 1;
        }

        if (a.AlphaMode == MaterialAlphaMode.Blend)
        {
            // Transparent 3D meshes sort back-to-front by view-space depth (larger = farther)
            if (a.ViewDepth > b.ViewDepth)
            {
                return -1;
            }

            if (a.ViewDepth < b.ViewDepth)
            {
                return 1;
            }
        }

        if (a.ShaderRaw != b.ShaderRaw)
        {
            return a.ShaderRaw < b.ShaderRaw ? -1 : 1;
        }

        if (a.SortKey != b.SortKey)
        {
            return a.SortKey < b.SortKey ? -1 : 1;
        }

        return a.OriginalIndex.CompareTo(b.OriginalIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Compare3DItem(in Draw3DSortItem a, in Draw3DKey b)
    {
        Draw3DKey ak = Extract3DKey(in a);
        return Compare3DKey(in ak, in b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MedianOfThree3D(Draw3DSortItem* arr, int a, int b, int c)
    {
        Draw3DKey ka = Extract3DKey(in arr[a]);
        Draw3DKey kb = Extract3DKey(in arr[b]);
        Draw3DKey kc = Extract3DKey(in arr[c]);

        if (Compare3DKey(in ka, in kb) < 0)
        {
            if (Compare3DKey(in kb, in kc) < 0)
            {
                return b;
            }

            return Compare3DKey(in ka, in kc) < 0 ? c : a;
        }

        if (Compare3DKey(in ka, in kc) < 0)
        {
            return a;
        }

        return Compare3DKey(in kb, in kc) < 0 ? c : b;
    }

    private static void Sort3DItems(Draw3DSortItem* arr, int lo, int hi)
    {
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int pPos = MedianOfThree3D(arr, lo, mid, hi);
            Draw3DKey pivot = Extract3DKey(in arr[pPos]);
            int i = lo;
            int j = hi;
            while (i <= j)
            {
                while (Compare3DItem(in arr[i], in pivot) < 0)
                {
                    i++;
                }

                while (Compare3DItem(in arr[j], in pivot) > 0)
                {
                    j--;
                }

                if (i <= j)
                {
                    Draw3DSortItem tmp = arr[i];
                    arr[i] = arr[j];
                    arr[j] = tmp;
                    i++;
                    j--;
                }
            }

            if (j - lo < hi - i)
            {
                if (lo < j)
                {
                    Sort3DItems(arr, lo, j);
                }

                lo = i;
            }
            else
            {
                if (i < hi)
                {
                    Sort3DItems(arr, i, hi);
                }

                hi = j;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareTextItem(in TextSortItem a, in TextSortItem b)
    {
        if (a.Bucket != b.Bucket)
        {
            return a.Bucket < b.Bucket ? -1 : 1;
        }

        if (a.Bucket == 0)
        {
            // World text (DepthTest != 0): back-to-front by view-space depth (larger = farther)
            if (a.ViewDepth > b.ViewDepth)
            {
                return -1;
            }

            if (a.ViewDepth < b.ViewDepth)
            {
                return 1;
            }
        }
        else
        {
            // Overlay/HUD text (DepthTest == 0): OverlayOrder ascending
            if (a.OverlayOrder != b.OverlayOrder)
            {
                return a.OverlayOrder < b.OverlayOrder ? -1 : 1;
            }
        }

        if (a.Shader.Raw != b.Shader.Raw)
        {
            return a.Shader.Raw < b.Shader.Raw ? -1 : 1;
        }

        if (a.AtlasTexGpuSlot != b.AtlasTexGpuSlot)
        {
            return a.AtlasTexGpuSlot < b.AtlasTexGpuSlot ? -1 : 1;
        }

        if (a.AtlasTexGpuGen != b.AtlasTexGpuGen)
        {
            return a.AtlasTexGpuGen < b.AtlasTexGpuGen ? -1 : 1;
        }

        return a.TextIndex.CompareTo(b.TextIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MedianOfThreeText(TextSortItem* arr, int a, int b, int c)
    {
        if (CompareTextItem(in arr[a], in arr[b]) < 0)
        {
            if (CompareTextItem(in arr[b], in arr[c]) < 0)
            {
                return b;
            }

            return CompareTextItem(in arr[a], in arr[c]) < 0 ? c : a;
        }

        if (CompareTextItem(in arr[a], in arr[c]) < 0)
        {
            return a;
        }

        return CompareTextItem(in arr[b], in arr[c]) < 0 ? c : b;
    }

    private static void SortTextItems(TextSortItem* arr, int lo, int hi)
    {
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int pPos = MedianOfThreeText(arr, lo, mid, hi);
            TextSortItem pivot = arr[pPos];
            int i = lo;
            int j = hi;
            while (i <= j)
            {
                while (CompareTextItem(in arr[i], in pivot) < 0)
                {
                    i++;
                }

                while (CompareTextItem(in arr[j], in pivot) > 0)
                {
                    j--;
                }

                if (i <= j)
                {
                    TextSortItem tmp = arr[i];
                    arr[i] = arr[j];
                    arr[j] = tmp;
                    i++;
                    j--;
                }
            }

            if (j - lo < hi - i)
            {
                if (lo < j)
                {
                    SortTextItems(arr, lo, j);
                }

                lo = i;
            }
            else
            {
                if (i < hi)
                {
                    SortTextItems(arr, i, hi);
                }

                hi = j;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareSpriteKey(in SpriteSortKey a, in SpriteSortKey b)
    {
        if (a.Bucket != b.Bucket)
        {
            return a.Bucket < b.Bucket ? -1 : 1;
        }

        if (a.Bucket == 1)
        {
            // World transparent sprites: back-to-front by view-space depth (larger = farther)
            if (a.ViewDepth > b.ViewDepth)
            {
                return -1;
            }

            if (a.ViewDepth < b.ViewDepth)
            {
                return 1;
            }

            if (a.BlendMode != b.BlendMode)
            {
                return a.BlendMode < b.BlendMode ? -1 : 1;
            }
        }
        else if (a.Bucket == 2)
        {
            // Overlay/HUD sprites (DepthTest == 0): OverlayOrder ascending
            if (a.OverlayOrder != b.OverlayOrder)
            {
                return a.OverlayOrder < b.OverlayOrder ? -1 : 1;
            }

            if (a.BlendMode != b.BlendMode)
            {
                return a.BlendMode < b.BlendMode ? -1 : 1;
            }
        }

        if (a.ShaderRaw != b.ShaderRaw)
        {
            return a.ShaderRaw < b.ShaderRaw ? -1 : 1;
        }

        if (a.TextureGpuSlot != b.TextureGpuSlot)
        {
            return a.TextureGpuSlot < b.TextureGpuSlot ? -1 : 1;
        }

        if (a.TextureGpuGen != b.TextureGpuGen)
        {
            return a.TextureGpuGen < b.TextureGpuGen ? -1 : 1;
        }

        return a.OriginalIndex.CompareTo(b.OriginalIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MedianOfThreeSprite(SpriteSortItem* arr, int a, int b, int c)
    {
        if (CompareSpriteKey(in arr[a].Key, in arr[b].Key) < 0)
        {
            if (CompareSpriteKey(in arr[b].Key, in arr[c].Key) < 0)
            {
                return b;
            }

            return CompareSpriteKey(in arr[a].Key, in arr[c].Key) < 0 ? c : a;
        }

        if (CompareSpriteKey(in arr[a].Key, in arr[c].Key) < 0)
        {
            return a;
        }

        return CompareSpriteKey(in arr[b].Key, in arr[c].Key) < 0 ? c : b;
    }

    private static void SortSpriteItems(SpriteSortItem* arr, int lo, int hi)
    {
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int pPos = MedianOfThreeSprite(arr, lo, mid, hi);
            SpriteSortKey pivot = arr[pPos].Key;
            int i = lo;
            int j = hi;
            while (i <= j)
            {
                while (CompareSpriteKey(in arr[i].Key, in pivot) < 0)
                {
                    i++;
                }

                while (CompareSpriteKey(in arr[j].Key, in pivot) > 0)
                {
                    j--;
                }

                if (i <= j)
                {
                    SpriteSortItem tmp = arr[i];
                    arr[i] = arr[j];
                    arr[j] = tmp;
                    i++;
                    j--;
                }
            }

            if (j - lo < hi - i)
            {
                if (lo < j)
                {
                    SortSpriteItems(arr, lo, j);
                }

                lo = i;
            }
            else
            {
                if (i < hi)
                {
                    SortSpriteItems(arr, i, hi);
                }

                hi = j;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareRig2DItem(in Rig2DSortItem a, in Rig2DSortItem b)
    {
        if (a.Bucket != b.Bucket)
        {
            return a.Bucket < b.Bucket ? -1 : 1;
        }

        if (a.Bucket == 0)
        {
            // World Rig2D (DepthTest != 0): back-to-front by view-space depth (larger = farther)
            if (a.ViewDepth > b.ViewDepth)
            {
                return -1;
            }

            if (a.ViewDepth < b.ViewDepth)
            {
                return 1;
            }
        }
        else
        {
            // Overlay/HUD Rig2D (DepthTest == 0): OverlayOrder ascending
            if (a.OverlayOrder != b.OverlayOrder)
            {
                return a.OverlayOrder < b.OverlayOrder ? -1 : 1;
            }
        }

        return a.OriginalIndex.CompareTo(b.OriginalIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MedianOfThreeRig2D(Rig2DSortItem* arr, int a, int b, int c)
    {
        if (CompareRig2DItem(in arr[a], in arr[b]) < 0)
        {
            if (CompareRig2DItem(in arr[b], in arr[c]) < 0)
            {
                return b;
            }

            return CompareRig2DItem(in arr[a], in arr[c]) < 0 ? c : a;
        }

        if (CompareRig2DItem(in arr[a], in arr[c]) < 0)
        {
            return a;
        }

        return CompareRig2DItem(in arr[b], in arr[c]) < 0 ? c : b;
    }

    private static void SortRig2DItems(Rig2DSortItem* arr, int lo, int hi)
    {
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int pPos = MedianOfThreeRig2D(arr, lo, mid, hi);
            Rig2DSortItem pivot = arr[pPos];
            int i = lo;
            int j = hi;
            while (i <= j)
            {
                while (CompareRig2DItem(in arr[i], in pivot) < 0)
                {
                    i++;
                }

                while (CompareRig2DItem(in arr[j], in pivot) > 0)
                {
                    j--;
                }

                if (i <= j)
                {
                    Rig2DSortItem tmp = arr[i];
                    arr[i] = arr[j];
                    arr[j] = tmp;
                    i++;
                    j--;
                }
            }

            if (j - lo < hi - i)
            {
                if (lo < j)
                {
                    SortRig2DItems(arr, lo, j);
                }

                lo = i;
            }
            else
            {
                if (i < hi)
                {
                    SortRig2DItems(arr, i, hi);
                }

                hi = j;
            }
        }
    }
}
