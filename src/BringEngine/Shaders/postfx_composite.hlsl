// Bring Engine — Built-in Post-FX Composite Shader (Bloom + Exposure + Tone-Mapping + Grade + Vignette)
// Vertex: Fullscreen triangle via SV_VertexID (0 vertex buffers)
// Fragment space2: s0/t0 = SceneHdrTexture, s1/t1 = BloomTexture (or black fallback when bloom off)
// Fragment space3: b0 = PostFxUniforms (same layout passed to custom ShaderVertexLayout.FullscreenPostFx shaders!)

struct PSInput
{
    float4 ClipPos : SV_Position;
    float2 Uv      : TEXCOORD0;
};

PSInput VSMain(uint vertexId : SV_VertexID)
{
    float2 uv = float2((vertexId << 1) & 2u, vertexId & 2u);
    PSInput o;
    o.Uv = uv;
    o.ClipPos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

SamplerState SceneSamp : register(s0, space2);
Texture2D SceneTex : register(t0, space2);
SamplerState BloomSamp : register(s1, space2);
Texture2D BloomTex : register(t1, space2);

cbuffer PostFxUniforms : register(b0, space3)
{
    float4 ExposureGammaBloom; // x = exposure, y = gamma, z = bloomIntensity, w = toneMapMode (0=ACES, 1=Reinhard, 2=None)
    float4 ColorGradeVignette; // x = saturation, y = contrast, z = vignetteIntensity, w = vignetteSmoothness
    float4 ScreenTime;         // x = width, y = height, z = time, w = pad
    float4 CustomParams0;
    float4 CustomParams1;
};

float3 ToneMapAces(float3 x)
{
    return (x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14);
}

float3 ToneMapReinhard(float3 x)
{
    return x / (1.0 + x);
}

float4 PSMain(PSInput input) : SV_Target0
{
    float4 sceneSample = SceneTex.Sample(SceneSamp, input.Uv);
    float3 bloomSample = BloomTex.Sample(BloomSamp, input.Uv).rgb;

    float exposure = max(ExposureGammaBloom.x, 0.0);
    float gamma = max(ExposureGammaBloom.y, 0.1);
    float bloomIntensity = max(ExposureGammaBloom.z, 0.0);
    int toneMapMode = (int)(ExposureGammaBloom.w + 0.5);

    float3 color = clamp(sceneSample.rgb, 0.0, 65000.0) + clamp(bloomSample, 0.0, 65000.0) * bloomIntensity;
    color *= exposure;

    if (toneMapMode == 0)
    {
        color = ToneMapAces(color);
    }
    else if (toneMapMode == 1)
    {
        color = ToneMapReinhard(color);
    }

    color = saturate(color);

    // Saturation & Contrast grading
    float saturation = max(ColorGradeVignette.x, 0.0);
    float contrast = max(ColorGradeVignette.y, 0.0);
    float luma = dot(color, float3(0.2126, 0.7152, 0.0722));
    color = lerp(float3(luma, luma, luma), color, saturation);
    color = saturate((color - 0.5) * contrast + 0.5);

    // Optional radial vignette
    float vigIntensity = saturate(ColorGradeVignette.z);
    if (vigIntensity > 0.001)
    {
        float vigSmooth = max(ColorGradeVignette.w, 0.05);
        float2 centered = input.Uv * 2.0 - 1.0;
        float dist = length(centered);
        float vig = 1.0 - smoothstep(1.35 - vigSmooth, 1.35, dist);
        color *= lerp(1.0 - vigIntensity, 1.0, vig);
    }

    // Optional output gamma
    if (abs(gamma - 1.0) > 0.001)
    {
        color = pow(max(color, float3(0.0, 0.0, 0.0)), 1.0 / gamma);
    }

    return float4(saturate(color), sceneSample.a);
}
