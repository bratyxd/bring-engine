using System.Runtime.InteropServices;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;

namespace BringEngine.Rendering;

public enum ToneMapMode : byte
{
    Aces = 0,
    Reinhard = 1,
    None = 2,
}

/// <summary>
/// Unmanaged Post-FX pipeline configuration passed into <see cref="BatchRenderer.ExtractRenderPacket"/> or
/// <see cref="BatchRenderer.RenderFrame"/>.
/// When <see cref="Enabled"/> == 0 (the default), the renderer runs the legacy zero-overhead SDR path.
/// When <see cref="Enabled"/> == 1, scene cameras (<c>DepthOrder &lt; UiCameraDepthCutoff</c>) render into
/// an HDR floating-point target (<c>R16G16B16A16Float</c> when supported), run optional half-res soft-knee
/// Bloom extract + separable Gaussian blur, and composite via ACES/Reinhard tone-mapping (or an optional
/// custom <c>ShaderVertexLayout.FullscreenPostFx</c> shader) before UI/HUD cameras render crisp on top.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PostFxSettings
{
    public byte Enabled;
    public byte BloomEnabled;
    public ToneMapMode ToneMap;
    public byte BloomBlurPasses; // 1..6 separable H+V Gaussian blur iterations (default 2)

    public float Exposure;           // Scene exposure multiplier before tone-mapping (default 1.0)
    public float Gamma;              // Output gamma exponent (default 1.0 for direct Unorm swapchain parity)
    public float BloomThreshold;     // Luminance threshold for HDR bloom extraction (default 1.0)
    public float BloomSoftKnee;      // Soft-knee transition width [0..1] (default 0.5)
    public float BloomIntensity;     // Additive bloom contribution weight (default 0.35)

    public float VignetteIntensity;  // Edge darkening [0..1] (default 0.0)
    public float VignetteSmoothness; // Vignette falloff [0.05..1] (default 0.5)
    public float Saturation;         // Color saturation multiplier (1.0 = neutral)
    public float Contrast;           // Contrast multiplier around mid-gray (1.0 = neutral)

    public int UiCameraDepthCutoff;  // Cameras with DepthOrder >= cutoff bypass Post-FX and render crisp over SceneColorTexture

    public ShaderHandle CustomShader; // Optional custom ShaderVertexLayout.FullscreenPostFx composite shader
    public Vec4 CustomParams0;
    public Vec4 CustomParams1;

    public static PostFxSettings Disabled => default;

    public static PostFxSettings Default => new PostFxSettings
    {
        Enabled = 1,
        BloomEnabled = 1,
        ToneMap = ToneMapMode.Aces,
        BloomBlurPasses = 2,
        Exposure = 1.0f,
        Gamma = 1.0f,
        BloomThreshold = 1.0f,
        BloomSoftKnee = 0.5f,
        BloomIntensity = 0.35f,
        VignetteIntensity = 0.0f,
        VignetteSmoothness = 0.5f,
        Saturation = 1.0f,
        Contrast = 1.0f,
        UiCameraDepthCutoff = 50,
        CustomShader = ShaderHandle.Invalid,
        CustomParams0 = Vec4.Zero,
        CustomParams1 = Vec4.Zero,
    };

    public static PostFxSettings BloomOnly(float threshold = 1.0f, float intensity = 0.35f, float exposure = 1.0f) => new PostFxSettings
    {
        Enabled = 1,
        BloomEnabled = 1,
        ToneMap = ToneMapMode.Aces,
        BloomBlurPasses = 2,
        Exposure = exposure,
        Gamma = 1.0f,
        BloomThreshold = threshold,
        BloomSoftKnee = 0.5f,
        BloomIntensity = intensity,
        VignetteIntensity = 0.0f,
        VignetteSmoothness = 0.5f,
        Saturation = 1.0f,
        Contrast = 1.0f,
        UiCameraDepthCutoff = 50,
        CustomShader = ShaderHandle.Invalid,
        CustomParams0 = Vec4.Zero,
        CustomParams1 = Vec4.Zero,
    };
}
