#pragma pack_matrix(column_major)

// Bring Engine — Built-in UI Animated Diagonal Sheen / Foil Sweep Shader
// Uses CameraPosTime.w and LocalUv across the entire sprite or 9-slice widget, preserving SpriteTex * Color alpha.
// CustomParams:
//   x = sweep speed in cycles/sec (default 0.6 when <= 0)
//   y = band width in normalized UV (default 0.18 when <= 0)
//   z = sheen intensity (default 0.45 when <= 0)
//   w = diagonal slope/tilt (default 0.45 when ~0)

struct SpriteGpuInstance
{
    float4x4 Model;           // World-space or HUD-space oriented/billboarded quad matrix
    float4 UvRect;            // (u0, v0, uWidth, vHeight)
    float4 Color;             // rgba tint
    float4 CustomParams;      // x = speed, y = bandWidth, z = intensity, w = tilt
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

cbuffer CameraUniformsPS : register(b0, space3)
{
    float4x4 PsViewProj;
    float4 PsCameraPosTime;
};

float4 PSMain(PSInput input) : SV_Target0
{
    float4 tex = SpriteTex.Sample(SpriteSamp, input.Uv);
    float4 baseCol = tex * input.Color;

    if (baseCol.a <= 0.002)
    {
        discard;
    }

    float speed = input.CustomParams.x > 0.0001 ? input.CustomParams.x : 0.6;
    float bandWidth = input.CustomParams.y > 0.0001 ? input.CustomParams.y : 0.18;
    float intensity = input.CustomParams.z > 0.0001 ? input.CustomParams.z : 0.45;
    float tilt = abs(input.CustomParams.w) > 0.0001 ? input.CustomParams.w : 0.45;

    float diag = input.LocalUv.x + (input.LocalUv.y - 0.5) * tilt;
    float halfTilt = abs(tilt) * 0.5;
    float travelMin = -halfTilt - bandWidth - 0.35;
    float travelMax = 1.0 + halfTilt + bandWidth + 0.35;
    float sweepPos = lerp(travelMin, travelMax, frac(PsCameraPosTime.w * speed));

    float d = abs(diag - sweepPos);
    float core = 1.0 - smoothstep(0.0, bandWidth * 0.55, d);
    float glow = 1.0 - smoothstep(0.0, bandWidth * 1.4, d);
    float sheen = (core * 0.75 + glow * 0.25) * intensity;

    float3 finalRgb = baseCol.rgb + float3(1.0, 1.0, 1.0) * sheen;
    return float4(max(finalRgb, float3(0.0, 0.0, 0.0)), baseCol.a);
}
