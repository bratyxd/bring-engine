using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;

namespace BringEngine.Rendering;

/// <summary>
/// Built-in shader handles copied once after ShaderSystem.CompileBuiltinShaders so the Logic Thread
/// can extract RenderPackets without touching GpuContext.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RenderShaderDefaults
{
    public ShaderHandle Pbr;
    public ShaderHandle Sprite;
    public ShaderHandle Rig2D;
    public ShaderHandle SdfText;
    public ShaderHandle Particle;
}

[StructLayout(LayoutKind.Sequential)]
public struct Instance3DGpu
{
    public Mat4 Model;
    public ColorF BaseColor;
    public Vec4 EmissiveRough; // xyz = emissive, w = roughness
    public Vec4 Extra;         // x = metallic, y = alphaCutoff, z = jointOffset (<0 static), w = packed (normalScale, occlusionStrength)
    public Vec4 CustomParams;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FrameUniformsGpu
{
    public Mat4 ViewProj;
    public Vec4 CameraPosTime;
    public Vec4 SunDirIntensity;
    public ColorF SunColor;
    public ColorF AmbientSky;
    public ColorF AmbientGround;
    public Vec4 FogColorDensity;
    public Vec4 PointLightPos0, PointLightPos1, PointLightPos2, PointLightPos3;
    public Vec4 PointLightColor0, PointLightColor1, PointLightColor2, PointLightColor3;
    public Mat4 LightViewProj;
    public Vec4 ShadowParams; // x = bias, y = strength (0 = disabled), z = invMapSize, w = normalBias
    public Vec4 PostFxFlags;  // x = hdrOutputEnabled (>0.5 skips in-shader ACES tone-mapping), yzw = pad
}

[StructLayout(LayoutKind.Sequential)]
internal struct PostFxBloomExtractUniformsGpu
{
    public Vec4 ThresholdKneeTexel; // x = threshold, y = softKnee, z = invSrcW, w = invSrcH
}

[StructLayout(LayoutKind.Sequential)]
internal struct PostFxBlurUniformsGpu
{
    public Vec4 StepDir; // xy = blur step in UV space, zw = pad
}

[StructLayout(LayoutKind.Sequential)]
internal struct PostFxCompositeUniformsGpu
{
    public Vec4 ExposureGammaBloom; // x = exposure, y = gamma, z = bloomIntensity, w = toneMapMode
    public Vec4 ColorGradeVignette; // x = saturation, y = contrast, z = vignetteIntensity, w = vignetteSmoothness
    public Vec4 ScreenTime;         // x = width, y = height, z = time, w = pad
    public Vec4 CustomParams0;
    public Vec4 CustomParams1;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ShadowFrameUniformsGpu
{
    public Mat4 LightViewProj;
}

[StructLayout(LayoutKind.Sequential)]
public struct SpriteGpuInstance
{
    public Mat4 Model;             // offset 0   (64 bytes)
    public Vec4 UvRect;            // offset 64  (16 bytes)
    public ColorF Color;           // offset 80  (16 bytes)
    public Vec4 CustomParams;      // offset 96  (16 bytes): x = alphaCutoff (or shader param), y = hitFlash, z = time, w = param
    public Vec4 LocalUvRect;       // offset 112 (16 bytes): (u0, v0, uWidth, vHeight) spanning [0..1] across full sprite / 9-slice widget
    public Vec4 LocalSizeAndFlags; // offset 128 (16 bytes): (fullWidth, fullHeight, sliceScale, reserved) -> total 144 bytes
}

/// <summary>
/// 32-byte posed 2D skeletal mesh vertex matching rig_2d.hlsl (ShaderVertexLayout.Rig2DMesh).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct Rig2DVertexGpu
{
    public Vec3 Position;       // offset 0  (12B)
    public Vec2 Uv;             // offset 12 (8B)
    public Color32 LightColor;  // offset 20 (4B) -> Ubyte4Norm
    public Color32 DarkColor;   // offset 24 (4B) -> Ubyte4Norm (A = HitFlash)
    public float AlphaCutoff;   // offset 28 (4B) (< -0.5 signals alpha-safe Multiply blend)
}

[StructLayout(LayoutKind.Sequential)]
public struct ParticleGpuInstance
{
    public Vec4 PosSize;       // offset 0  (16B): xyz = world position, w = quad size
    public ColorF Color;       // offset 16 (16B): rgba (HDR rgb > 1.0 supported)
    public Vec4 UvRect;        // offset 32 (16B): (u0, v0, uW, vH) current flipbook frame
    public Vec4 RotExtra;      // offset 48 (16B): x = rotation rad, y = velocityStretchScale (0 = off), z = frameBlend [0..1], w = unused
    public Vec4 UvRectNext;    // offset 64 (16B): (u0, v0, uW, vH) next flipbook frame for cross-frame blend
    public Vec4 Velocity;      // offset 80 (16B): xyz = world velocity (m/s), w = normalizedAge [0..1]
    public Vec4 CustomParams;  // offset 96 (16B): per-emitter custom shader params (total 112 bytes)
}

[StructLayout(LayoutKind.Sequential)]
internal struct SimpleCameraUniformsGpu
{
    public Mat4 ViewProj;
    public Vec4 CameraPosTime;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ParticleCameraUniformsGpu
{
    public Mat4 ViewProj;
    public Vec4 CameraRightTime;
    public Vec4 CameraUpPad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BatchUniformsGpu
{
    public uint BaseInstance;
    public uint P1, P2, P3;
}

[StructLayout(LayoutKind.Sequential)]
public struct Batch3DCmd
{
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
    public uint BaseInstance;
    public uint InstanceCount;
}

[StructLayout(LayoutKind.Sequential)]
public struct SpriteBatchCmd
{
    public int TextureGpuSlot;
    public uint TextureGpuGen;
    public ShaderHandle Shader;
    public SpriteBlendMode BlendMode;
    public byte DepthTest;
    public byte HasClipRect;
    public Vec4 ClipRect;
    public uint BaseInstance;
    public uint InstanceCount;
}

[StructLayout(LayoutKind.Sequential)]
public struct Rig2DBatchCmd
{
    public int TextureGpuSlot;
    public uint TextureGpuGen;
    public ShaderHandle Shader;
    public Rig2DBlendMode BlendMode;
    public byte DepthTest;
    public uint IndexOffset;
    public uint IndexCount;
}

[StructLayout(LayoutKind.Sequential)]
public struct TextBatchCmd
{
    public int AtlasTexGpuSlot;
    public uint AtlasTexGpuGen;
    public ShaderHandle Shader;
    public byte DepthTest;
    public byte HasClipRect;
    public Vec4 ClipRect;
    public uint BaseInstance;
    public uint InstanceCount;
}

[StructLayout(LayoutKind.Sequential)]
public struct ParticleBatchCmd
{
    public int TextureGpuSlot;
    public uint TextureGpuGen;
    public ShaderHandle Shader;
    public ParticleBlendMode BlendMode;
    public uint BaseInstance;
    public uint InstanceCount;
}

/// <summary>
/// Immutable per-camera render snapshot copied into the FrameArena during ExtractRenderPacket
/// so the Render Thread never reads EngineWorld.Cameras during concurrent frame execution.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RenderCameraSnapshot
{
    public int DepthOrder;
    public Vec4 ViewportRect;
    public ColorF ClearColor;
    public CameraClearFlags ClearFlags;
    public Vec3 ShakenPosition;
    public Vec3 Right;
    public Vec3 CameraUp;
    public Mat4 ViewProjMatrix;

    public int Batch3DStart, Batch3DCount;
    public int SpriteBatchStart, SpriteBatchCount;
    public int Rig2DBatchStart, Rig2DBatchCount;
    public int TextBatchStart, TextBatchCount;
    public int ParticleBatchStart, ParticleBatchCount;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct TextureSubUploadCmd
{
    public int TextureGpuSlot;
    public uint TextureGpuGen;
    public uint TargetAtlasVersion;
    public byte* Pixels;
    public int ByteCount;
    public int DestX;
    public int DestY;
    public int Width;
    public int Height;
}

/// <summary>
/// Thread-safe, self-contained immutable render command packet for a single frame.
/// Produced on the Logic Thread into FrameArena[writeSlot] and consumed on the Render Thread
/// from FrameArena[readSlot] one frame later with zero shared mutable state and zero GC allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RenderPacket
{
    public float WorldTotalTime;
    public SceneLighting Lighting;
    public PostFxSettings PostFx;

    public NativeSlice<RenderCameraSnapshot> Cameras;
    public NativeList<Instance3DGpu> Instances3D;
    public NativeList<Batch3DCmd> Batches3D;
    public NativeList<Batch3DCmd> ShadowBatches3D; // Shadow caster batches referencing Instances3D
    public Mat4 ShadowLightViewProj;
    public uint ShadowMapSize;
    public byte ShadowsActive;
    public NativeSlice<Mat4> JointPalette;
    public NativeList<SpriteGpuInstance> Sprites;
    public NativeList<SpriteBatchCmd> SpriteBatches;
    public NativeList<Rig2DVertexGpu> Rig2DVertices;
    public NativeList<uint> Rig2DIndices;
    public NativeList<Rig2DBatchCmd> Rig2DBatches;
    public NativeList<GlyphGpuInstance> Glyphs;
    public NativeList<TextBatchCmd> TextBatches;
    public NativeList<ParticleGpuInstance> Particles;
    public NativeList<ParticleBatchCmd> ParticleBatches;
    public NativeList<TextureSubUploadCmd> TextureUploads;

    public RenderStats ExtractedStats;
    public nuint PacketArenaUsedBytes;
    public byte Valid;
}

/// <summary>
/// CPU & GPU timing breakdown returned by BatchRenderer.SubmitRenderPacket on the Render Thread
/// (merged safely into FrameProfiler at the frame barrier without any locks).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RenderSubmitTimings
{
    public double UploadMs;
    public double EncodeMs;
    public double TotalRenderCpuMs;
    public double GpuMs;
    public long GpuWaitTicks;
}
