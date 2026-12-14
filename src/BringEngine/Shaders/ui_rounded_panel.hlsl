#pragma pack_matrix(column_major)

// Bring Engine — Built-in UI Rounded Panel Shader (Analytical SDF + fwidth AA + Rim Border + Subtle Gradient)
// CustomParams:
//   x = corner radius in UI px (clamped to min(w, h) * 0.5)
//   y = border width in UI px (0 = no border)
//   z = border highlight/rim boost (>0 brightens border rim, <0 darkens)
//   w = subtle vertical top-to-bottom gradient strength (0 = flat)

struct SpriteGpuInstance
{
    float4x4 Model;           // World-space or HUD-space oriented/billboarded quad matrix
    float4 UvRect;            // (u0, v0, uWidth, vHeight)
    float4 Color;             // rgba tint
    float4 CustomParams;      // x = cornerRadius, y = borderWidth, z = rimBoost, w = gradStrength
    float4 LocalUvRect;       // (u0, v0, uWidth, vHeight) spanning [0..1] across entire sprite / 9-slice widget
    float4 LocalSizeAndFlags; // (fullWidth, fullHeight, sliceScale, reserved)
};

StructuredBuffer<SpriteGpuInstance> Sprites : register(t0, space0);

cbuffer CameraUniformsVS : register(b0, space1)
{
    float4x4 ViewProj;
    float4 CameraPosTime;
};

cbuffer BatchUniformsVS : register(b1, space1)
{
    uint BaseInstance;
    uint3 _BatchPad;
};

struct PSInput
{
    float4 ClipPos      : SV_Position;
    float2 Uv           : TEXCOORD0;
    float4 Color        : TEXCOORD1;
    float4 CustomParams : TEXCOORD2;
    float2 LocalUv      : TEXCOORD3;
    float2 LocalSize    : TEXCOORD4;
};

static const float2 QuadPositions[4] = {
    float2(0.0, 0.0),
    float2(1.0, 0.0),
    float2(1.0, 1.0),
    float2(0.0, 1.0)
};

static const float2 QuadUvs[4] = {
    float2(0.0, 1.0),
    float2(1.0, 1.0),
    float2(1.0, 0.0),
    float2(0.0, 0.0)
};

PSInput VSMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    SpriteGpuInstance sp = Sprites[BaseInstance + instanceId];
    float2 q = QuadPositions[vertexId & 3u];
    float2 qUv = QuadUvs[vertexId & 3u];

    float4 worldPos = mul(sp.Model, float4(q.x, q.y, 0.0, 1.0));

    PSInput o;
    o.ClipPos = mul(ViewProj, worldPos);
    o.Uv = sp.UvRect.xy + qUv * sp.UvRect.zw;
    o.Color = sp.Color;
    o.CustomParams = sp.CustomParams;
    o.LocalUv = sp.LocalUvRect.xy + qUv * sp.LocalUvRect.zw;
    o.LocalSize = sp.LocalSizeAndFlags.xy;
    return o;
}

SamplerState SpriteSamp : register(s0, space2);
Texture2D SpriteTex : register(t0, space2);

float4 PSMain(PSInput input) : SV_Target0
{
    float4 tex = SpriteTex.Sample(SpriteSamp, input.Uv);
    float4 baseCol = tex * input.Color;

    float2 size = max(input.LocalSize, float2(0.0001, 0.0001));
    float2 halfSize = size * 0.5;
    float minHalf = min(halfSize.x, halfSize.y);

    float radius = clamp(input.CustomParams.x, 0.0, minHalf);
    float borderW = clamp(input.CustomParams.y, 0.0, minHalf);
    float rimBoost = input.CustomParams.z;
    float gradStrength = input.CustomParams.w;

    float2 p = (input.LocalUv - 0.5) * size;
    float2 q = abs(p) - (halfSize - float2(radius, radius));
    float dist = length(max(q, float2(0.0, 0.0))) + min(max(q.x, q.y), 0.0) - radius;

    float aa = max(fwidth(dist) * 0.5, 0.0001);
    float outerMask = 1.0 - smoothstep(-aa, aa, dist);

    float gradT = saturate(input.LocalUv.y);
    float gradFactor = max(1.0 + gradStrength * (0.5 - gradT), 0.0);
    float3 rgb = baseCol.rgb * gradFactor;

    float innerMask = 1.0 - smoothstep(-aa, aa, dist + borderW);
    float borderBand = (borderW > 0.001) ? saturate(outerMask - innerMask) : 0.0;
    float3 rimColor = (rimBoost >= 0.0)
        ? (rgb + (float3(1.0, 1.0, 1.0) - rgb) * saturate(rimBoost) + float3(1.0, 1.0, 1.0) * max(rimBoost - 1.0, 0.0))
        : (rgb * saturate(1.0 + rimBoost));
    rgb = lerp(rgb, rimColor, borderBand);

    float finalAlpha = baseCol.a * outerMask;
    if (finalAlpha <= 0.002)
    {
        discard;
    }

    return float4(max(rgb, float3(0.0, 0.0, 0.0)), finalAlpha);
}
