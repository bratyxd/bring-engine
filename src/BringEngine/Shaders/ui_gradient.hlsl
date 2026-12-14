#pragma pack_matrix(column_major)

// Bring Engine — Built-in UI Angled 2-Stop Gradient Panel Shader with Optional Rounded Corners
// CustomParams:
//   x = gradient angle in radians (0 = top-to-bottom, PI/2 = left-to-right)
//   y = corner radius in UI px (0 = square, clamped to min(w, h) * 0.5)
//   z = end-stop brightness/darken factor (e.g. 0.65 dims end to 65%, 1.3 brightens; <=0 defaults to 0.65)
//   w = subtle radial center highlight (>0) or edge vignette (<0) strength

struct SpriteGpuInstance
{
    float4x4 Model;           // World-space or HUD-space oriented/billboarded quad matrix
    float4 UvRect;            // (u0, v0, uWidth, vHeight)
    float4 Color;             // rgba tint
    float4 CustomParams;      // x = angleRad, y = cornerRadius, z = endFactor, w = radialStrength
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

    float angle = input.CustomParams.x;
    float radius = clamp(input.CustomParams.y, 0.0, minHalf);
    float endFactor = input.CustomParams.z > 0.0001 ? input.CustomParams.z : 0.65;
    float radialStrength = input.CustomParams.w;

    float2 p = (input.LocalUv - 0.5) * size;
    float2 q = abs(p) - (halfSize - float2(radius, radius));
    float dist = length(max(q, float2(0.0, 0.0))) + min(max(q.x, q.y), 0.0) - radius;
    float aa = max(fwidth(dist) * 0.5, 0.0001);
    float cornerMask = (radius > 0.001) ? (1.0 - smoothstep(-aa, aa, dist)) : 1.0;

    float2 dir = float2(sin(angle), cos(angle));
    float proj = dot(input.LocalUv - 0.5, dir);
    float maxExtent = max(abs(dir.x) + abs(dir.y), 1.0) * 0.5;
    float gradT = saturate(0.5 + proj / (2.0 * maxExtent));
    float3 rgb = baseCol.rgb * lerp(1.0, endFactor, gradT);

    if (abs(radialStrength) > 0.0001)
    {
        float2 centered = (input.LocalUv - 0.5) * 2.0;
        float r2 = saturate(dot(centered, centered) * 0.5);
        if (radialStrength > 0.0)
        {
            float highlight = (1.0 - r2) * radialStrength;
            rgb = rgb * (1.0 + highlight * 0.35) + float3(1.0, 1.0, 1.0) * (highlight * 0.08);
        }
        else
        {
            float vig = saturate(1.0 + radialStrength * r2);
            rgb *= vig;
        }
    }

    float finalAlpha = baseCol.a * cornerMask;
    if (finalAlpha <= 0.002)
    {
        discard;
    }

    return float4(max(rgb, float3(0.0, 0.0, 0.0)), finalAlpha);
}
