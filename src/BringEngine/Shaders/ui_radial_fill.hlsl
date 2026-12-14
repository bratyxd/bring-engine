#pragma pack_matrix(column_major)

// Bring Engine — Built-in UI 360-Degree Radial Cooldown / Circular & Donut Progress Mask Shader
// CustomParams:
//   x = fill fraction [0..1]
//   y = start angle offset in turns (0 = 12 o'clock, 0.25 = 3 o'clock)
//   z = inner ring radius [0..0.5] (0 = filled pie, >0 = donut ring)
//   w = direction mode (>=0 clockwise, <0 counter-clockwise)

struct SpriteGpuInstance
{
    float4x4 Model;           // World-space or HUD-space oriented/billboarded quad matrix
    float4 UvRect;            // (u0, v0, uWidth, vHeight)
    float4 Color;             // rgba tint
    float4 CustomParams;      // x = fill01, y = startTurns, z = innerRadius, w = direction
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
    const float TwoPi = 6.28318530718;

    float4 tex = SpriteTex.Sample(SpriteSamp, input.Uv);
    float4 baseCol = tex * input.Color;

    float2 size = max(input.LocalSize, float2(0.0001, 0.0001));
    float minDim = min(size.x, size.y);
    float2 pNorm = (input.LocalUv - 0.5) * (size / minDim);

    float r = length(pNorm);
    float rAa = max(fwidth(r) * 0.6, 0.0001);

    float fill = saturate(input.CustomParams.x);
    float startOffset = input.CustomParams.y;
    float innerRadius = clamp(input.CustomParams.z, 0.0, 0.499);

    float outerMask = 1.0 - smoothstep(0.5 - rAa, 0.5 + rAa, r);
    float innerMask = (innerRadius > 0.0005) ? smoothstep(innerRadius - rAa, innerRadius + rAa, r) : 1.0;
    float ringMask = outerMask * innerMask;

    float thetaStart = startOffset * TwoPi;
    float cs = cos(thetaStart);
    float sn = sin(thetaStart);
    float2 lp = float2(pNorm.x * cs + pNorm.y * sn, -pNorm.x * sn + pNorm.y * cs);
    if (input.CustomParams.w < 0.0)
    {
        lp.x = -lp.x;
    }

    float2 safeLp = (dot(lp, lp) > 1e-10) ? lp : float2(0.0, -1.0);
    float angle = atan2(safeLp.x, -safeLp.y);
    if (angle < 0.0)
    {
        angle += TwoPi;
    }

    float endAngle = fill * TwoPi;
    float2 startDir = float2(0.0, -1.0);
    float2 endDir = float2(sin(endAngle), -cos(endAngle));
    float distStartRay = length(lp - startDir * max(dot(lp, startDir), 0.0));
    float distEndRay = length(lp - endDir * max(dot(lp, endDir), 0.0));
    float distBoundary = min(distStartRay, distEndRay);
    float signedDist = (angle <= endAngle) ? distBoundary : -distBoundary;

    float sectorMask = smoothstep(-rAa, rAa, signedDist);
    if (fill <= 0.0001)
    {
        sectorMask = 0.0;
    }
    else if (fill >= 0.9999)
    {
        sectorMask = 1.0;
    }

    float finalAlpha = baseCol.a * ringMask * sectorMask;
    if (finalAlpha <= 0.002)
    {
        discard;
    }

    return float4(max(baseCol.rgb, float3(0.0, 0.0, 0.0)), finalAlpha);
}
