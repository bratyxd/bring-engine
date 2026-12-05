#pragma pack_matrix(column_major)

// Bring Editor — Dear ImGui 2D UI Shader (SDL3_gpu / SDL_shadercross)
// Vertex space1: ImGuiUniforms (b0)
// Fragment space2: FontSampler (s0) + FontTex (t0)

cbuffer ImGuiUniforms : register(b0, space1)
{
  float4x4 ProjMatrix;
};

struct VSInput
{
  float2 Pos   : TEXCOORD0;
  float2 Uv    : TEXCOORD1;
  float4 Color : TEXCOORD2;
};

struct PSInput
{
  float4 ClipPos : SV_Position;
  float2 Uv      : TEXCOORD0;
  float4 Color   : TEXCOORD1;
};

PSInput VSMain(VSInput input)
{
  PSInput o;
  o.ClipPos = mul(ProjMatrix, float4(input.Pos, 0.0, 1.0));
  o.Uv = input.Uv;
  o.Color = input.Color;
  return o;
}

SamplerState FontSampler : register(s0, space2);
Texture2D FontTex : register(t0, space2);

float4 PSMain(PSInput input) : SV_Target0
{
  return input.Color * FontTex.Sample(FontSampler, input.Uv);
}
