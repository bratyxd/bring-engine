#pragma pack_matrix(column_major)

// Bring Engine — Built-in 3D PBR Instanced & Skinned Shader (SDL3_gpu / SDL_shadercross)
// Vertex space0: StorageBuffers (Instances t0, JointPalette t1)
// Vertex space1: UniformBuffer (FrameUniforms b0, BatchUniforms b1)
// Fragment space2:
//   s0/t0 = Albedo (sRGB/linear BaseColor)
//   s1/t1 = ShadowMap (Directional Sun Depth)
//   s2/t2 = NormalMap (linear tangent-space RGB, default flat 128,128,255)
//   s3/t3 = MetallicRoughnessMap (linear G = roughness, B = metallic, default white)
//   s4/t4 = OcclusionMap (linear R = AO, default white)
//   s5/t5 = EmissiveMap (RGB multiplied by EmissiveFactor, default white)
// Fragment space3: UniformBuffer (FrameUniforms b0)

struct Instance3D
{
    float4x4 Model;
    float4 BaseColor;       // rgba (material * entity tint)
    float4 EmissiveMeta;    // xyz = emissive, w = roughness
    float4 Extra;           // x = metallic, y = alphaCutoff, z = jointOffset (<0 = static), w = packed (normalScale, occlusionStrength)
    float4 CustomParams;    // tweenable custom params
};

StructuredBuffer<Instance3D> Instances : register(t0, space0);
StructuredBuffer<float4x4> JointPalette : register(t1, space0);

cbuffer FrameUniformsVS : register(b0, space1)
{
    float4x4 ViewProj;
    float4 CameraPosTime;      // xyz = camPos, w = time
    float4 SunDirIntensity;    // xyz = normalized dir TOWARDS sun, w = intensity
    float4 SunColor;
    float4 AmbientSky;
    float4 AmbientGround;
    float4 FogColorDensity;    // xyz = color, w = density
    float4 PointLightPos[4];   // xyz = pos, w = radius
    float4 PointLightColor[4]; // xyz = color, w = intensity
    float4x4 LightViewProj;
    float4 ShadowParams;       // x = bias, y = strength (0 = disabled), z = invMapSize, w = normalBias
    float4 PostFxFlags;        // x = hdrOutputEnabled (>0.5 skips in-shader ACES tone-mapping), yzw = pad
};

cbuffer BatchUniformsVS : register(b1, space1)
{
    uint BaseInstance;
    uint3 _BatchPad;
};

struct VSInput
{
    float3 Position     : TEXCOORD0;
    float3 Normal       : TEXCOORD1;
    float2 Uv0          : TEXCOORD2;
    float4 Color        : TEXCOORD3;
    uint   JointIndices : TEXCOORD4;
    float4 JointWeights : TEXCOORD5;
    float2 TangentHint  : TEXCOORD6;
    uint   InstanceId   : SV_InstanceID;
};

struct PSInput
{
    float4 ClipPos      : SV_Position;
    float3 WorldPos     : TEXCOORD0;
    float3 WorldNormal  : TEXCOORD1;
    float2 Uv0          : TEXCOORD2;
    float4 VertexColor  : TEXCOORD3;
    float4 BaseColor    : TEXCOORD4;
    float4 EmissiveMeta : TEXCOORD5;
    float4 Extra        : TEXCOORD6; // x = metallic, y = alphaCutoff, z = normalScale, w = occlusionStrength
    float4 CustomParams : TEXCOORD7;
};

float3 SafeNormalize(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-8 ? v * rsqrt(lenSq) : fallback;
}

PSInput VSMain(VSInput input)
{
    Instance3D inst = Instances[BaseInstance + input.InstanceId];

    float4 localPos = float4(input.Position, 1.0);
    float3 localNorm = input.Normal;

    int jointOff = (int)inst.Extra.z;
    if (jointOff >= 0)
    {
        float weightSum = input.JointWeights.x + input.JointWeights.y + input.JointWeights.z + input.JointWeights.w;
        if (weightSum > 1e-5)
        {
            uint j0 = (input.JointIndices) & 0xFFu;
            uint j1 = (input.JointIndices >> 8) & 0xFFu;
            uint j2 = (input.JointIndices >> 16) & 0xFFu;
            uint j3 = (input.JointIndices >> 24) & 0xFFu;

            float4x4 skinMat =
                JointPalette[jointOff + j0] * input.JointWeights.x +
                JointPalette[jointOff + j1] * input.JointWeights.y +
                JointPalette[jointOff + j2] * input.JointWeights.z +
                JointPalette[jointOff + j3] * input.JointWeights.w;

            localPos = mul(skinMat, localPos);
            localNorm = SafeNormalize(mul((float3x3)skinMat, localNorm), input.Normal);
        }
    }

    float4 worldPos = mul(inst.Model, localPos);
    float3x3 model3 = (float3x3)inst.Model;
    float3x3 adjugate = float3x3(
        cross(model3[1], model3[2]),
        cross(model3[2], model3[0]),
        cross(model3[0], model3[1])
    );
    float det = dot(model3[0], adjugate[0]);
    float3 rawWorldNorm = mul(adjugate, localNorm) * (det < 0.0 ? -1.0 : 1.0);
    float3 worldNorm = SafeNormalize(rawWorldNorm, float3(0.0, 1.0, 0.0));

    uint pbrPacked = asuint(inst.Extra.w);
    float normalScale = 1.0;
    float occStrength = 1.0;
    if ((pbrPacked >> 29) == 1u)
    {
        normalScale = ((float)(pbrPacked & 0x3FFFu)) * (4.0 / 16383.0);
        occStrength = ((float)((pbrPacked >> 14) & 0x3FFFu)) * (1.0 / 16383.0);
    }

    PSInput o;
    o.ClipPos = mul(ViewProj, worldPos);
    o.WorldPos = worldPos.xyz;
    o.WorldNormal = worldNorm;
    o.Uv0 = input.Uv0 + input.TangentHint * 0.0;
    o.VertexColor = input.Color;
    o.BaseColor = inst.BaseColor;
    o.EmissiveMeta = inst.EmissiveMeta;
    o.Extra = float4(inst.Extra.x, inst.Extra.y, normalScale, occStrength);
    o.CustomParams = inst.CustomParams;
    return o;
}

SamplerState AlbedoSamp : register(s0, space2);
Texture2D AlbedoTex : register(t0, space2);
SamplerState ShadowSamp : register(s1, space2);
Texture2D ShadowMap : register(t1, space2);
SamplerState NormalSamp : register(s2, space2);
Texture2D NormalTex : register(t2, space2);
SamplerState MrSamp : register(s3, space2);
Texture2D MrTex : register(t3, space2);
SamplerState OcclusionSamp : register(s4, space2);
Texture2D OcclusionTex : register(t4, space2);
SamplerState EmissiveSamp : register(s5, space2);
Texture2D EmissiveTex : register(t5, space2);

cbuffer FrameUniformsPS : register(b0, space3)
{
    float4x4 PS_ViewProj;
    float4 PS_CameraPosTime;
    float4 PS_SunDirIntensity;
    float4 PS_SunColor;
    float4 PS_AmbientSky;
    float4 PS_AmbientGround;
    float4 PS_FogColorDensity;
    float4 PS_PointLightPos[4];
    float4 PS_PointLightColor[4];
    float4x4 PS_LightViewProj;
    float4 PS_ShadowParams;    // x = bias, y = strength (0 = disabled), z = invMapSize, w = normalBias
    float4 PS_PostFxFlags;     // x = hdrOutputEnabled (>0.5 outputs linear HDR), yzw = pad
};

float SampleDirectionalShadow(float3 worldPos, float3 N, float NdotL)
{
    float strength = PS_ShadowParams.y;
    float texel = PS_ShadowParams.z;
    if (strength <= 0.001 || texel <= 0.0 || NdotL <= 0.001)
        return 1.0;

    float3 offsetPos = worldPos + N * PS_ShadowParams.w;
    float4 lightClip = mul(PS_LightViewProj, float4(offsetPos, 1.0));
    float2 shadowUv = lightClip.xy * float2(0.5, -0.5) + float2(0.5, 0.5);
    float currentDepth = lightClip.z;

    if (shadowUv.x <= 0.001 || shadowUv.x >= 0.999 ||
        shadowUv.y <= 0.001 || shadowUv.y >= 0.999 ||
        currentDepth <= 0.0 || currentDepth >= 1.0)
        return 1.0;

    float bias = PS_ShadowParams.x * (1.0 + (1.0 - NdotL) * 2.0);
    float lit = 0.0;
    [unroll]
    for (int sy = -1; sy <= 1; sy++)
    {
        [unroll]
        for (int sx = -1; sx <= 1; sx++)
        {
            float mapDepth = ShadowMap.SampleLevel(ShadowSamp, shadowUv + float2(sx, sy) * texel, 0.0).r;
            lit += (currentDepth - bias <= mapDepth) ? 1.0 : 0.0;
        }
    }
    lit *= (1.0 / 9.0);

    float2 edgeDist = min(shadowUv, 1.0 - shadowUv);
    float edgeFade = saturate(min(edgeDist.x, edgeDist.y) * 16.0);
    return lerp(1.0, lerp(1.0 - strength, 1.0, lit), edgeFade);
}

float3 PerturbNormalCotangent(float3 N, float3 worldPos, float2 uv, float3 mapSample, float normalScale)
{
    float3 mapN = mapSample * 2.0 - 1.0;
    if (dot(mapN.xy, mapN.xy) <= 1e-4 || normalScale <= 1e-4)
        return N;

    float3 dp1 = ddx(worldPos);
    float3 dp2 = ddy(worldPos);
    float2 duv1 = ddx(uv);
    float2 duv2 = ddy(uv);

    float3 dp2perp = cross(N, dp2);
    float3 dp1perp = cross(dp1, N);
    float3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    float3 B = dp2perp * duv1.y + dp1perp * duv2.y;

    float maxLenSq = max(dot(T, T), dot(B, B));
    if (maxLenSq <= 1e-10)
        return N;

    float invMax = rsqrt(maxLenSq);
    float3 tN = SafeNormalize(float3(mapN.x * normalScale, mapN.y * normalScale, max(mapN.z, 1e-3)), float3(0.0, 0.0, 1.0));
    return SafeNormalize(T * (invMax * tN.x) - B * (invMax * tN.y) + N * tN.z, N);
}

float DistributionGGX(float NdotH, float roughness)
{
    // PI-normalized GGX matching our PI-normalized diffuse term (kD * albedo) so specular & diffuse stay energy-balanced
    float a = roughness * roughness;
    float a2 = a * a;
    float denom = (NdotH * NdotH) * (a2 - 1.0) + 1.0;
    return a2 / max(denom * denom, 1e-4);
}

float GeometrySmithGGX(float NdotV, float NdotL, float roughness)
{
    float r = roughness + 1.0;
    float k = (r * r) * 0.125;
    float gv = NdotV / max(NdotV * (1.0 - k) + k, 1e-5);
    float gl = NdotL / max(NdotL * (1.0 - k) + k, 1e-5);
    return gv * gl;
}

float3 FresnelSchlick(float cosTheta, float3 F0)
{
    float x = saturate(1.0 - cosTheta);
    float x2 = x * x;
    return F0 + (1.0 - F0) * (x2 * x2 * x);
}

float3 EvaluateDirectLight(float3 N, float3 V, float3 L, float3 radiance, float3 albedo, float roughness, float metallic, float3 F0)
{
    float NdotL = max(dot(N, L), 0.0);
    if (NdotL <= 0.0)
        return float3(0.0, 0.0, 0.0);

    float NdotV = max(dot(N, V), 1e-4);
    float3 H = SafeNormalize(L + V, N);
    float NdotH = max(dot(N, H), 0.0);
    float HdotV = max(dot(H, V), 0.0);

    float D = DistributionGGX(NdotH, roughness);
    float G = GeometrySmithGGX(NdotV, NdotL, roughness);
    float3 F = FresnelSchlick(HdotV, F0);

    float3 specular = (D * G * F) / max(4.0 * NdotV * NdotL, 1e-4);
    float3 kD = (1.0 - F) * (1.0 - metallic);
    float3 diffuse = kD * albedo;
    return (diffuse + specular) * radiance * NdotL;
}

float4 PSMain(PSInput input, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    float4 texSample = AlbedoTex.Sample(AlbedoSamp, input.Uv0);
    float4 albedo = texSample * input.BaseColor * input.VertexColor;

    if (input.Extra.y > 0.001 && albedo.a < input.Extra.y)
        discard;

    float3 geoN = SafeNormalize(input.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!isFrontFace)
        geoN = -geoN;
    float3 normalSample = NormalTex.Sample(NormalSamp, input.Uv0).xyz;
    float3 N = PerturbNormalCotangent(geoN, input.WorldPos, input.Uv0, normalSample, input.Extra.z);
    float3 V = SafeNormalize(PS_CameraPosTime.xyz - input.WorldPos, float3(0.0, 0.0, 1.0));

    float4 mrSample = MrTex.Sample(MrSamp, input.Uv0);
    float roughness = clamp(input.EmissiveMeta.w * mrSample.g, 0.04, 1.0);
    float metallic = clamp(input.Extra.x * mrSample.b, 0.0, 1.0);
    float occSample = OcclusionTex.Sample(OcclusionSamp, input.Uv0).r;
    float ao = lerp(1.0, occSample, saturate(input.Extra.w));
    float3 emissiveSample = EmissiveTex.Sample(EmissiveSamp, input.Uv0).rgb;
    float3 emissive = input.EmissiveMeta.rgb * emissiveSample;

    float3 F0 = lerp(float3(0.04, 0.04, 0.04), albedo.rgb, metallic);

    // Hemisphere ambient modulated by AO
    float hemi = N.y * 0.5 + 0.5;
    float3 ambient = lerp(PS_AmbientGround.rgb, PS_AmbientSky.rgb, hemi) * albedo.rgb * (1.0 - metallic * 0.45) * ao;

    // Directional Sun (Cook-Torrance GGX + 3x3 PCF Directional Shadow Map)
    float3 L = SafeNormalize(PS_SunDirIntensity.xyz, float3(0.0, 1.0, 0.0));
    float geoNdotL = max(dot(geoN, L), 0.0);
    float shadowFactor = SampleDirectionalShadow(input.WorldPos, geoN, geoNdotL);
    float3 sunRadiance = PS_SunColor.rgb * (PS_SunDirIntensity.w * shadowFactor);
    float3 sunLight = EvaluateDirectLight(N, V, L, sunRadiance, albedo.rgb, roughness, metallic, F0);

    // Dynamic Point Lights (Cook-Torrance GGX)
    float3 pointAccum = float3(0.0, 0.0, 0.0);
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        float radius = PS_PointLightPos[i].w;
        if (radius > 0.01)
        {
            float3 toLight = PS_PointLightPos[i].xyz - input.WorldPos;
            float dist = length(toLight);
            float atten = saturate(1.0 - dist / radius);
            atten = atten * atten;
            if (atten > 0.001)
            {
                float3 pL = toLight / max(dist, 0.001);
                float3 pRad = PS_PointLightColor[i].rgb * (atten * PS_PointLightColor[i].w);
                pointAccum += EvaluateDirectLight(N, V, pL, pRad, albedo.rgb, roughness, metallic, F0);
            }
        }
    }

    // Subtle rim highlight for crisp silhouette readability
    float rim = pow(saturate(1.0 - max(dot(N, V), 0.0)), 3.2) * 0.20 * ao;
    float3 color = ambient + sunLight + pointAccum + emissive + PS_AmbientSky.rgb * rim;

    // Distance fog
    float fogDensity = PS_FogColorDensity.w;
    if (fogDensity > 0.0001)
    {
        float camDist = length(PS_CameraPosTime.xyz - input.WorldPos);
        float fogFactor = 1.0 - exp(-camDist * fogDensity);
        color = lerp(color, PS_FogColorDensity.rgb, saturate(fogFactor));
    }

    // When Post-FX HDR pipeline is active, keep linear HDR values unclamped for Bloom & Composite tone-mapping
    if (PS_PostFxFlags.x > 0.5)
        return float4(max(color, float3(0.0, 0.0, 0.0)), albedo.a);

    // Legacy SDR path: filmic ACES-lite tone mapping
    color = (color * (2.51 * color + 0.03)) / (color * (2.43 * color + 0.59) + 0.14);
    return float4(saturate(color), albedo.a);
}
