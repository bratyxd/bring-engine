// Bring Engine — Built-in Post-FX Soft-Knee Bloom Extract Shader (SDL3_gpu / SDL_shadercross)
// Vertex: Fullscreen triangle via SV_VertexID (0 vertex buffers)
// Fragment space2: s0/t0 = SceneHdrTexture
// Fragment space3: b0 = BloomExtractUniforms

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

cbuffer BloomExtractUniforms : register(b0, space3)
{
    float4 ThresholdKneeTexel; // x = threshold, y = softKnee, z = invSrcW, w = invSrcH
};

float4 PSMain(PSInput input) : SV_Target0
{
    float2 d = ThresholdKneeTexel.zw * 0.5;
    float3 c0 = clamp(SceneTex.Sample(SceneSamp, input.Uv + float2(-d.x, -d.y)).rgb, 0.0, 65000.0);
    float3 c1 = clamp(SceneTex.Sample(SceneSamp, input.Uv + float2( d.x, -d.y)).rgb, 0.0, 65000.0);
    float3 c2 = clamp(SceneTex.Sample(SceneSamp, input.Uv + float2(-d.x,  d.y)).rgb, 0.0, 65000.0);
    float3 c3 = clamp(SceneTex.Sample(SceneSamp, input.Uv + float2( d.x,  d.y)).rgb, 0.0, 65000.0);
    float3 color = (c0 + c1 + c2 + c3) * 0.25;

    float br = max(color.r, max(color.g, color.b));
    float threshold = max(ThresholdKneeTexel.x, 0.0);
    float knee = max(threshold * saturate(ThresholdKneeTexel.y), 1e-4);

    float soft = clamp(br - threshold + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 1e-5);
    float contrib = max(soft, br - threshold) / max(br, 1e-5);
    return float4(color * max(contrib, 0.0), 1.0);
}
