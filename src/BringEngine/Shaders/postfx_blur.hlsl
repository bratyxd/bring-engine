// Bring Engine — Built-in Post-FX Separable 9-Tap Gaussian Blur Shader (SDL3_gpu / SDL_shadercross)
// Vertex: Fullscreen triangle via SV_VertexID (0 vertex buffers)
// Fragment space2: s0/t0 = SourceTexture
// Fragment space3: b0 = BlurUniforms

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

SamplerState SrcSamp : register(s0, space2);
Texture2D SrcTex : register(t0, space2);

cbuffer BlurUniforms : register(b0, space3)
{
    float4 StepDir; // xy = blur step in UV space (horizontal or vertical), zw = pad
};

float4 PSMain(PSInput input) : SV_Target0
{
    float2 stepUv = StepDir.xy;
    float3 acc = SrcTex.Sample(SrcSamp, input.Uv).rgb * 0.22702703;
    acc += SrcTex.Sample(SrcSamp, input.Uv + stepUv * 1.38461538).rgb * 0.31621622;
    acc += SrcTex.Sample(SrcSamp, input.Uv - stepUv * 1.38461538).rgb * 0.31621622;
    acc += SrcTex.Sample(SrcSamp, input.Uv + stepUv * 3.23076923).rgb * 0.07027027;
    acc += SrcTex.Sample(SrcSamp, input.Uv - stepUv * 3.23076923).rgb * 0.07027027;
    return float4(max(acc, float3(0.0, 0.0, 0.0)), 1.0);
}
