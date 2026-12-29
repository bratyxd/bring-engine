using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using BringEngine.Assets.Compression;
using BringEngine.Assets.Gltf;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.World;

namespace BringEngine.Assets.Data;

public enum LevelObjectKind : byte
{
    Empty = 0,
    GltfModel = 1,
    Sprite = 2,
    Rig2D = 3,
    ParticleEmitter = 4,
    PointLight = 5,
    Camera = 6,
    Text = 7,
    Tilemap = 8,
}

public enum LevelColliderKind : byte
{
    Box3D = 0,
    Sphere3D = 1,
    Box2D = 2,
    Circle2D = 3,
}

public enum LevelPropertyKind : byte
{
    Float = 0,
    Int = 1,
    Bool = 2,
    String = 3,
}

[StructLayout(LayoutKind.Sequential)]
public struct LevelObjectData
{
    public StringId Id;
    public FixedString64 Name;
    public int ParentIndex;
    public LevelObjectKind Kind;

    public Vec3 Position;
    public Vec3 RotationEulerDeg;
    public Vec3 Scale;

    public FixedString256 AssetName;
    public FixedString256 SecondaryAssetName;
    public FixedString256 TextContent;

    public ColorF Color;
    public uint LayerMask;
    public byte Visible;
    public byte CastShadow;

    public Vec2 SpriteSize;
    public Vec2 SpritePivot;
    public SpriteBillboardMode SpriteBillboard;
    public SpriteBlendMode SpriteBlend;
    public SpriteDrawMode SpriteDrawMode;

    public float LightRadius;
    public float LightIntensity;

    public CameraProjection CameraProjection;
    public float CameraFovOrOrtho;
    public float CameraNear;
    public float CameraFar;
    public int CameraDepthOrder;

    public float TextScale;
    public TextAlignmentH TextAlignH;
    public TextAlignmentV TextAlignV;

    public float TilemapPixelsPerUnit;
    public int TilemapLevelIndex;

    public static LevelObjectData Default => new LevelObjectData
    {
        Id = StringId.Empty,
        Name = default,
        ParentIndex = -1,
        Kind = LevelObjectKind.Empty,
        Position = Vec3.Zero,
        RotationEulerDeg = Vec3.Zero,
        Scale = Vec3.One,
        AssetName = default,
        SecondaryAssetName = default,
        TextContent = default,
        Color = ColorF.White,
        LayerMask = 1u,
        Visible = 1,
        CastShadow = 1,
        SpriteSize = Vec2.One,
        SpritePivot = new Vec2(0.5f, 0.5f),
        SpriteBillboard = SpriteBillboardMode.None,
        SpriteBlend = SpriteBlendMode.AlphaBlend,
        SpriteDrawMode = SpriteDrawMode.Simple,
        LightRadius = 8f,
        LightIntensity = 1.5f,
        CameraProjection = CameraProjection.Perspective,
        CameraFovOrOrtho = 60f,
        CameraNear = 0.1f,
        CameraFar = 500f,
        CameraDepthOrder = 0,
        TextScale = 0.02f,
        TextAlignH = TextAlignmentH.Center,
        TextAlignV = TextAlignmentV.Middle,
        TilemapPixelsPerUnit = 16f,
        TilemapLevelIndex = 0,
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct LevelColliderData
{
    public StringId Id;
    public FixedString64 Name;
    public LevelColliderKind Kind;
    public Vec3 Center;
    public Vec3 HalfExtents;
    public float Radius;
    public uint LayerMask;
    public byte IsTrigger;
}

[StructLayout(LayoutKind.Sequential)]
public struct LevelPropertyData
{
    public StringId Key;
    public FixedString64 KeyText;
    public LevelPropertyKind Kind;
    public float FloatValue;
    public int IntValue;
    public FixedString256 StringValue;
}

[StructLayout(LayoutKind.Sequential)]
public struct LevelMarkerData
{
    public StringId Id;
    public FixedString64 Name;
    public StringId Kind;
    public FixedString64 KindText;
    public Vec3 Position;
    public Vec3 RotationEulerDeg;
    public Vec3 Scale;
    public int PropertyStart;
    public int PropertyCount;
}

/// <summary>
/// Unmanaged level authoring document (.level.json) backed entirely by a caller-owned <see cref="LinearArena"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LevelAssetData
{
    public int SchemaVersion;
    public FixedString64 Name;
    public FixedString256 LookPresetPath;

    /// <summary>
    /// Legacy single-tilemap header path kept for backward compatibility.
    /// Prefer placing zero, one, or multiple <see cref="LevelObjectKind.Tilemap"/> objects inside <see cref="Objects"/>.
    /// </summary>
    public FixedString256 TilemapPath;

    public LevelObjectData* Objects;
    public int ObjectCount;
    public LevelColliderData* Colliders;
    public int ColliderCount;
    public LevelMarkerData* Markers;
    public int MarkerCount;
    public LevelPropertyData* Properties;
    public int PropertyCount;
}

[StructLayout(LayoutKind.Sequential)]
public struct LevelInstanceSummary
{
    public int SpawnedEntities;
    public int SpawnedMeshes;
    public int SpawnedSprites;
    public int SpawnedRigs;
    public int SpawnedEmitters;
    public int SpawnedTexts;
    public int SpawnedCameras;
    public int AppliedPointLights;
    public int SpawnedTilemaps;
}

/// <summary>
/// Zero-reflection JSON loader, writer, visual instantiator, and zero-GC query helpers for <see cref="LevelAssetData"/>.
/// </summary>
public static unsafe class LevelDataSystem
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Converts Euler angles in degrees (pitch X, yaw Y, roll Z) into a unit quaternion using Bring Engine's YXZ order.
    /// Deterministic via <see cref="DetMath"/>.
    /// </summary>
    public static Quat EulerDegToQuat(Vec3 eulerDeg)
    {
        if (!float.IsFinite(eulerDeg.X) || !float.IsFinite(eulerDeg.Y) || !float.IsFinite(eulerDeg.Z))
        {
            return Quat.Identity;
        }

        return Quat.FromEulerYXZ(
            eulerDeg.X * DetMath.Deg2Rad,
            eulerDeg.Y * DetMath.Deg2Rad,
            eulerDeg.Z * DetMath.Deg2Rad);
    }

    /// <summary>
    /// Converts a quaternion into Euler angles in degrees (pitch X, yaw Y, roll Z) matching <see cref="EulerDegToQuat"/>.
    /// Handles gimbal lock cleanly using deterministic <see cref="DetMath"/>.
    /// </summary>
    public static Vec3 QuatToEulerDeg(Quat q)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
        {
            return Vec3.Zero;
        }

        Quat n = q.Normalized();
        float x = n.X;
        float y = n.Y;
        float z = n.Z;
        float w = n.W;

        // R = Ry(yaw) * Rx(pitch) * Rz(roll) => R12 = -sin(pitch) = 2*(y*z - w*x)
        float sinX = DetMath.Clamp(2f * (w * x - y * z), -1f, 1f);
        float pitchX;
        float yawY;
        float rollZ;

        if (DetMath.Abs(sinX) < 0.99999f)
        {
            float cosX = DetMath.Sqrt(DetMath.Max(0f, 1f - sinX * sinX));
            pitchX = DetMath.Atan2(sinX, cosX);
            yawY = DetMath.Atan2(2f * (x * z + w * y), 1f - 2f * (x * x + y * y));
            rollZ = DetMath.Atan2(2f * (x * y + w * z), 1f - 2f * (x * x + z * z));
        }
        else
        {
            pitchX = sinX >= 0f ? DetMath.HalfPi : -DetMath.HalfPi;
            yawY = DetMath.Atan2(2f * (w * y - x * z), 1f - 2f * (y * y + z * z));
            rollZ = 0f;
        }

        return new Vec3(
            pitchX * DetMath.Rad2Deg,
            yawY * DetMath.Rad2Deg,
            rollZ * DetMath.Rad2Deg);
    }

    public static bool TryLoadFromBytes(
        ReadOnlySpan<byte> jsonUtf8,
        ref LinearArena dstArena,
        out LevelAssetData level,
        out string error)
    {
        level = default;
        error = string.Empty;

        ReadOnlySpan<byte> span = AuthoringJsonHelper.StripUtf8Bom(jsonUtf8);
        if (span.IsEmpty)
        {
            error = "Level JSON is empty.";
            return false;
        }

        ArenaMarker mark = dstArena.SaveMarker();
        try
        {
            // Pass 1: Count objects, colliders, markers, and properties without allocating
            if (!CountLevelElements(span, out int objectCount, out int colliderCount, out int markerCount, out int topPropCount, out int nestedPropCount, out error))
            {
                return false;
            }

            long totalPropCountLong = (long)topPropCount + nestedPropCount;
            if (totalPropCountLong > int.MaxValue)
            {
                error = "Level property count overflow.";
                return false;
            }

            int totalPropCount = (int)totalPropCountLong;

            // Allocate exact tables in dstArena
            LevelObjectData* objects = objectCount > 0 ? dstArena.Alloc<LevelObjectData>(objectCount, 64) : null;
            LevelColliderData* colliders = colliderCount > 0 ? dstArena.Alloc<LevelColliderData>(colliderCount, 64) : null;
            LevelMarkerData* markers = markerCount > 0 ? dstArena.Alloc<LevelMarkerData>(markerCount, 64) : null;
            LevelPropertyData* props = totalPropCount > 0 ? dstArena.Alloc<LevelPropertyData>(totalPropCount, 64) : null;

            LevelAssetData result = new LevelAssetData
            {
                SchemaVersion = CurrentSchemaVersion,
                Objects = objects,
                ObjectCount = objectCount,
                Colliders = colliders,
                ColliderCount = colliderCount,
                Markers = markers,
                MarkerCount = markerCount,
                Properties = props,
                PropertyCount = totalPropCount,
            };

            // Pass 2: Parse & validate all fields directly into dstArena tables
            if (!ParseLevelData(span, ref result, topPropCount, out error))
            {
                dstArena.Rollback(mark);
                level = default;
                return false;
            }

            // Validate object ParentIndex bounds and reject any parent hierarchy cycles
            for (int i = 0; i < result.ObjectCount; i++)
            {
                int p = result.Objects[i].ParentIndex;
                if (p < -1 || p >= result.ObjectCount)
                {
                    dstArena.Rollback(mark);
                    level = default;
                    error = $"Level object {i} has out-of-range parentIndex {p} (objectCount={result.ObjectCount}).";
                    return false;
                }

                if (p >= 0 && HasParentCycle(result.Objects, result.ObjectCount, i))
                {
                    dstArena.Rollback(mark);
                    level = default;
                    error = $"Level object {i} has a cyclic parentIndex chain.";
                    return false;
                }
            }

            // Validate marker property ranges
            for (int i = 0; i < result.MarkerCount; i++)
            {
                ref readonly LevelMarkerData mk = ref result.Markers[i];
                if (mk.PropertyCount < 0 || mk.PropertyStart < 0 || (long)mk.PropertyStart + mk.PropertyCount > result.PropertyCount)
                {
                    dstArena.Rollback(mark);
                    level = default;
                    error = $"Level marker {i} has out-of-range property slice ({mk.PropertyStart}, {mk.PropertyCount}) for propertyCount={result.PropertyCount}.";
                    return false;
                }
            }

            level = result;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidDataException or OutOfMemoryException or InvalidOperationException)
        {
            dstArena.Rollback(mark);
            level = default;
            error = $"Failed to load level JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryLoadFromFile(
        string path,
        ref LinearArena dstArena,
        out LevelAssetData level,
        out string error)
    {
        level = default;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Level file path is null or empty.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"Level file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryLoadFromBytes(bytes, ref dstArena, out level, out error);
        }
        catch (Exception ex)
        {
            error = $"Failed to read level file '{path}': {ex.Message}";
            return false;
        }
    }

    public static byte[] SerializeToUtf8(in LevelAssetData level, bool indented = true)
    {
        var buffer = new ArrayBufferWriter<byte>(2048);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion"u8, level.SchemaVersion > 0 ? level.SchemaVersion : CurrentSchemaVersion);
            AuthoringJsonHelper.WriteFixedString64(writer, "name"u8, in level.Name);
            AuthoringJsonHelper.WriteFixedString256(writer, "lookPresetPath"u8, in level.LookPresetPath);
            if (level.TilemapPath.Length > 0)
            {
                AuthoringJsonHelper.WriteFixedString256(writer, "tilemapPath"u8, in level.TilemapPath);
            }

            // Objects
            writer.WriteStartArray("objects"u8);
            if (level.Objects != null && level.ObjectCount > 0)
            {
                for (int i = 0; i < level.ObjectCount; i++)
                {
                    WriteObject(writer, in level.Objects[i]);
                }
            }

            writer.WriteEndArray();

            // Colliders
            writer.WriteStartArray("colliders"u8);
            if (level.Colliders != null && level.ColliderCount > 0)
            {
                for (int i = 0; i < level.ColliderCount; i++)
                {
                    WriteCollider(writer, in level.Colliders[i]);
                }
            }

            writer.WriteEndArray();

            // Markers (with nested properties)
            writer.WriteStartArray("markers"u8);
            if (level.Markers != null && level.MarkerCount > 0)
            {
                for (int i = 0; i < level.MarkerCount; i++)
                {
                    WriteMarker(writer, in level.Markers[i], level.Properties, level.PropertyCount);
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static void SaveToFile(string path, in LevelAssetData level, bool indented = true)
    {
        byte[] bytes = SerializeToUtf8(in level, indented);
        AuthoringJsonHelper.AtomicWriteAllBytes(path, bytes);
    }

    /// <summary>
    /// Instantiates all visual objects in <paramref name="level"/> into <paramref name="world"/> and applies
    /// level point lights into <paramref name="lighting"/>. Uses <paramref name="tempArena"/> with guaranteed rollback.
    /// </summary>
    public static LevelInstanceSummary InstantiateVisuals(
        ref EngineWorld world,
        in LevelAssetData level,
        SceneId ownerScene,
        ref SceneLighting lighting,
        ref LinearArena tempArena,
        EntityId* outObjectEntities = null,
        int outObjectEntitiesCap = 0,
        string? baseDir = null,
        GpuContext* gpu = null)
    {
        LevelInstanceSummary summary = default;
        if (level.Objects == null || level.ObjectCount <= 0)
        {
            return summary;
        }

        int objCount = level.ObjectCount;
        int aliveBefore = world.Entities.AliveCount;
        ArenaMarker mark = tempArena.SaveMarker();

        try
        {
            EntityId* objEntities = tempArena.Alloc<EntityId>(objCount, 16);

            // Pass 1: Spawn an entity for every level object
            for (int i = 0; i < objCount; i++)
            {
                EntityId e = EntitySystem.Spawn(ref world.Entities, ownerScene);
                objEntities[i] = e;
                if (outObjectEntities != null && i < outObjectEntitiesCap)
                {
                    outObjectEntities[i] = e;
                }
            }

            // Pass 2: Attach transforms & wire parent links safely (rejecting out-of-range & cyclic parents)
            for (int i = 0; i < objCount; i++)
            {
                ref readonly LevelObjectData obj = ref level.Objects[i];
                EntityId parent = EntityId.Invalid;
                int p = obj.ParentIndex;
                if (p >= 0 && p < objCount && p != i && !HasParentCycle(level.Objects, objCount, i))
                {
                    parent = objEntities[p];
                }

                Quat rot = EulerDegToQuat(obj.RotationEulerDeg);
                TransformSystem.Add(ref world.Transforms, objEntities[i], obj.Position, rot, obj.Scale, parent);
            }

            TransformSystem.PropagateHierarchy(ref world.Transforms);

            // Pass 3: Attach kind-specific components (using hierarchical effective visibility)
            int lightIdx = 0;
            for (int i = 0; i < objCount; i++)
            {
                ref readonly LevelObjectData obj = ref level.Objects[i];
                EntityId entity = objEntities[i];
                uint layerMask = obj.LayerMask != 0u ? obj.LayerMask : 1u;
                byte effectiveVisible = IsObjectEffectivelyVisible(level.Objects, objCount, i) ? (byte)1 : (byte)0;

                switch (obj.Kind)
                {
                    case LevelObjectKind.Empty:
                        break;

                    case LevelObjectKind.GltfModel:
                    {
                        if (obj.AssetName.Length > 0)
                        {
                            GltfHandle gltf = AssetSystem.FindGltf(in world.Assets, obj.AssetName.ToStringId());
                            if (gltf.IsValid && AssetSystem.TryGetGltf(in world.Assets, gltf) != null)
                            {
                                int meshBefore = world.RenderComponents.MeshRendererCount;
                                EntityId gltfRoot = GltfLoader.Instantiate(
                                    ref world,
                                    ref tempArena,
                                    gltf,
                                    Vec3.Zero,
                                    Quat.Identity,
                                    Vec3.One,
                                    ownerScene,
                                    obj.Color,
                                    layerMask);
                                if (gltfRoot.IsValid)
                                {
                                    TransformSystem.SetParent(ref world.Transforms, gltfRoot, entity);
                                    for (int m = meshBefore; m < world.RenderComponents.MeshRendererCount; m++)
                                    {
                                        world.RenderComponents.MeshRenderers[m].Visible = effectiveVisible;
                                        world.RenderComponents.MeshRenderers[m].CastShadow = obj.CastShadow;
                                    }

                                    summary.SpawnedMeshes += world.RenderComponents.MeshRendererCount - meshBefore;
                                }
                            }
                        }

                        break;
                    }

                    case LevelObjectKind.Sprite:
                    {
                        Vec2 size = new Vec2(
                            obj.SpriteSize.X > 0f ? obj.SpriteSize.X : 1f,
                            obj.SpriteSize.Y > 0f ? obj.SpriteSize.Y : 1f);
                        byte depthTest = (byte)((layerMask & (1u << 31)) != 0u ? 0 : 1);
                        SpriteData sp;

                        if (obj.AssetName.Length > 0 && AssetSystem.TryFindSpriteRegion(in world.Assets, obj.AssetName.ToStringId(), out SpriteRegionData region))
                        {
                            sp = RenderComponentSystem.SpriteFromRegion(entity, in region, size, ownerScene, layerMask, overlayOrder: 0, depthTest: depthTest);
                            sp.Color = obj.Color;
                            sp.Pivot = obj.SpritePivot;
                            sp.Billboard = obj.SpriteBillboard;
                            sp.BlendMode = obj.SpriteBlend;
                            if (obj.SpriteDrawMode != SpriteDrawMode.Simple)
                            {
                                sp.DrawMode = obj.SpriteDrawMode;
                            }

                            sp.Visible = effectiveVisible;
                        }
                        else
                        {
                            TextureHandle tex = obj.AssetName.Length > 0
                                ? AssetSystem.FindTexture(in world.Assets, obj.AssetName.ToStringId())
                                : TextureHandle.Invalid;
                            sp = new SpriteData
                            {
                                Entity = entity,
                                OwnerScene = ownerScene,
                                Texture = tex,
                                Size = size,
                                Pivot = obj.SpritePivot,
                                UvRect = new Vec4(0f, 0f, 1f, 1f),
                                Color = obj.Color,
                                SliceScale = 1f,
                                LayerMask = layerMask,
                                Billboard = obj.SpriteBillboard,
                                BlendMode = obj.SpriteBlend,
                                DrawMode = obj.SpriteDrawMode,
                                Visible = effectiveVisible,
                                DepthTest = depthTest,
                            };
                        }

                        RenderComponentSystem.AddSprite(ref world.RenderComponents, in sp);
                        summary.SpawnedSprites++;
                        break;
                    }

                    case LevelObjectKind.Rig2D:
                    {
                        if (obj.AssetName.Length > 0)
                        {
                            Rig2DAssetHandle rigAsset = Rig2DSystem.FindAsset(in world.Rigs, obj.AssetName.ToStringId());
                            if (rigAsset.IsValid)
                            {
                                bool depthTest = (layerMask & (1u << 31)) == 0u;
                                Rig2DInstanceHandle instH = Rig2DSystem.AddInstance(
                                    ref world.Rigs,
                                    entity,
                                    rigAsset,
                                    ownerScene,
                                    layerMask,
                                    obj.SpriteBillboard,
                                    depthTest);
                                Rig2DInstanceData* inst = Rig2DSystem.TryGetInstance(in world.Rigs, instH);
                                if (inst != null)
                                {
                                    inst->Tint = obj.Color;
                                    inst->Visible = effectiveVisible;
                                }

                                if (obj.SecondaryAssetName.Length > 0)
                                {
                                    Rig2DAssetData* assetPtr = Rig2DSystem.TryGetAsset(in world.Rigs, rigAsset);
                                    if (assetPtr != null)
                                    {
                                        StringId secId = obj.SecondaryAssetName.ToStringId();
                                        int clipIdx = Rig2DSystem.FindClipIndex(assetPtr, secId);
                                        if (clipIdx >= 0)
                                        {
                                            Rig2DSystem.SetAnimation(ref world.Rigs, instH, clipIdx, track: 0, loop: true, mixDuration: 0f);
                                        }
                                        else
                                        {
                                            int skinIdx = Rig2DSystem.FindSkinIndex(assetPtr, secId);
                                            if (skinIdx >= 0)
                                            {
                                                Rig2DSystem.SetSkin(ref world.Rigs, instH, skinIdx);
                                            }
                                        }
                                    }
                                }

                                summary.SpawnedRigs++;
                            }
                        }

                        break;
                    }

                    case LevelObjectKind.ParticleEmitter:
                    {
                        Vec3 worldPos = TransformSystem.GetWorldPosition(in world.Transforms, entity);
                        bool spawnedFromPreset = false;

                        if (obj.AssetName.Length > 0 && !string.IsNullOrEmpty(baseDir))
                        {
                            ReadOnlySpan<byte> assetUtf8 = obj.AssetName.AsUtf8Span();
                            if (AuthoringJsonHelper.EndsWithAsciiIgnoreCase(assetUtf8, ".vfx.json"u8))
                            {
                                string relStr = obj.AssetName.ToString();
                                if (PackCompressionSystem.TryResolveSafeRelativePath(baseDir, relStr, out string safePath) &&
                                    File.Exists(safePath) &&
                                    VfxDataSystem.TryLoadCompoundFromFile(safePath, out VfxCompoundData compound, out _))
                                {
                                    VfxCompoundInstance spawned = VfxDataSystem.SpawnCompound(
                                        ref world,
                                        in compound,
                                        worldPos,
                                        ownerScene,
                                        followEntity: entity,
                                        gpu: gpu,
                                        overrideLayerMask: obj.LayerMask,
                                        forceDisabled: effectiveVisible == 0);
                                    summary.SpawnedEmitters += spawned.Count;
                                    spawnedFromPreset = true;
                                }
                            }
                        }

                        if (!spawnedFromPreset)
                        {
                            ParticleEmitterData em = ParticleSystem.DefaultEmitter(worldPos);
                            em.FollowEntity = entity;
                            em.LayerMask = layerMask;
                            em.Enabled = effectiveVisible;
                            em.StartColor = obj.Color;

                            if (obj.AssetName.Length > 0)
                            {
                                StringId assetId = obj.AssetName.ToStringId();
                                if (AssetSystem.TryFindSpriteRegion(in world.Assets, assetId, out SpriteRegionData region))
                                {
                                    em.Texture = region.AtlasTexture;
                                    em.BaseUvRect = region.UvRect;
                                }
                                else
                                {
                                    em.Texture = AssetSystem.FindTexture(in world.Assets, assetId);
                                }
                            }

                            ParticleSystem.CreateEmitter(ref world.Particles, in em, ownerScene);
                            summary.SpawnedEmitters++;
                        }

                        break;
                    }

                    case LevelObjectKind.PointLight:
                    {
                        if (effectiveVisible != 0 && lightIdx < 4)
                        {
                            Vec3 worldPos = TransformSystem.GetWorldPosition(in world.Transforms, entity);
                            float radius = obj.LightRadius > 0f ? obj.LightRadius : 8f;
                            float intensity = obj.LightIntensity >= 0f ? obj.LightIntensity : 1f;
                            lighting.SetPointLight(lightIdx++, worldPos, radius, obj.Color, intensity);
                            summary.AppliedPointLights++;
                        }

                        break;
                    }

                    case LevelObjectKind.Camera:
                    {
                        Vec3 worldPos = TransformSystem.GetWorldPosition(in world.Transforms, entity);
                        Vec3 worldFwd = TransformSystem.GetWorldForward(in world.Transforms, entity);
                        if (!float.IsFinite(worldFwd.X) || !float.IsFinite(worldFwd.Y) || !float.IsFinite(worldFwd.Z) || worldFwd.LengthSq() <= 1e-8f)
                        {
                            worldFwd = Vec3.Forward;
                        }
                        else
                        {
                            worldFwd = worldFwd.Normalized();
                        }

                        Vec3 worldUp = TransformSystem.GetWorldUp(in world.Transforms, entity);
                        if (!float.IsFinite(worldUp.X) || !float.IsFinite(worldUp.Y) || !float.IsFinite(worldUp.Z) || worldUp.LengthSq() <= 1e-8f)
                        {
                            worldUp = Vec3.Up;
                        }
                        else
                        {
                            worldUp = worldUp.Normalized();
                        }

                        CameraHandle camH;

                        if (obj.CameraProjection == CameraProjection.Orthographic)
                        {
                            float orthoH = obj.CameraFovOrOrtho > 0f ? obj.CameraFovOrOrtho : 10f;
                            float near = float.IsFinite(obj.CameraNear) ? obj.CameraNear : -100f;
                            float far = (float.IsFinite(obj.CameraFar) && obj.CameraFar > near + 1e-3f) ? obj.CameraFar : near + 500f;
                            camH = CameraSystem.CreateOrthographicUI(ref world.Cameras, orthoH, orthoH, ownerScene, obj.CameraDepthOrder, layerMask);
                            CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);
                            if (cam != null)
                            {
                                cam->Entity = entity;
                                cam->Position = worldPos;
                                cam->LookTarget = worldPos + worldFwd;
                                cam->Up = worldUp;
                                cam->OrthoHeight = orthoH;
                                cam->NearPlane = near;
                                cam->FarPlane = far;
                                cam->Enabled = effectiveVisible;
                                cam->ClearColor = obj.Color;
                                cam->ClearFlags = (layerMask & (1u << 31)) != 0u
                                    ? CameraClearFlags.None
                                    : CameraClearFlags.SolidColor;
                            }
                        }
                        else
                        {
                            float fov = obj.CameraFovOrOrtho > 0f ? obj.CameraFovOrOrtho : 60f;
                            float near = (float.IsFinite(obj.CameraNear) && obj.CameraNear > 0f) ? obj.CameraNear : 0.1f;
                            float far = (float.IsFinite(obj.CameraFar) && obj.CameraFar > near + 1e-3f) ? obj.CameraFar : near + 500f;
                            camH = CameraSystem.CreatePerspective(ref world.Cameras, worldPos, worldPos + worldFwd, fov, near, far, ownerScene, obj.CameraDepthOrder, layerMask);
                            CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);
                            if (cam != null)
                            {
                                cam->Entity = entity;
                                cam->Up = worldUp;
                                cam->Enabled = effectiveVisible;
                                cam->ClearColor = obj.Color;
                            }
                        }

                        summary.SpawnedCameras++;
                        break;
                    }

                    case LevelObjectKind.Text:
                    {
                        FontHandle font = obj.AssetName.Length > 0
                            ? AssetSystem.FindFont(in world.Assets, obj.AssetName.ToStringId())
                            : FontHandle.Invalid;
                        TextData td = RenderComponentSystem.DefaultWorldText(entity, font, ReadOnlySpan<char>.Empty, ownerScene);
                        td.Content = obj.TextContent;
                        td.FontScale = obj.TextScale > 0f ? obj.TextScale : 0.02f;
                        td.AlignH = obj.TextAlignH;
                        td.AlignV = obj.TextAlignV;
                        td.Color = obj.Color;
                        td.SecondaryColor = obj.Color;
                        td.LayerMask = layerMask;
                        td.Billboard = obj.SpriteBillboard;
                        td.Visible = effectiveVisible;
                        td.DepthTest = (byte)((layerMask & (1u << 31)) != 0u ? 0 : 1);
                        td.AnimFlags = TextAnimFlags.None;
                        RenderComponentSystem.AddText(ref world.RenderComponents, in td);
                        summary.SpawnedTexts++;
                        break;
                    }

                    case LevelObjectKind.Tilemap:
                    {
                        summary.SpawnedTilemaps++;
                        break;
                    }
                }
            }

            TransformSystem.PropagateHierarchy(ref world.Transforms);
            summary.SpawnedEntities = world.Entities.AliveCount - aliveBefore;
            return summary;
        }
        finally
        {
            tempArena.Rollback(mark);
        }
    }

    /// <summary>
    /// Returns true when <paramref name="objectIndex"/> and every ancestor along its <c>ParentIndex</c> chain
    /// has <c>Visible != 0</c>. Handles out-of-range parents and malformed cycles safely with 0 allocations.
    /// </summary>
    public static bool IsObjectEffectivelyVisible(in LevelAssetData level, int objectIndex)
    {
        return IsObjectEffectivelyVisible(level.Objects, level.ObjectCount, objectIndex);
    }

    internal static bool IsObjectEffectivelyVisible(LevelObjectData* objects, int count, int objectIndex)
    {
        if (objects == null || (uint)objectIndex >= (uint)count)
        {
            return false;
        }

        int cur = objectIndex;
        int guard = count;
        while ((uint)cur < (uint)count && guard-- > 0)
        {
            if (objects[cur].Visible == 0)
            {
                return false;
            }

            int p = objects[cur].ParentIndex;
            if (p < 0 || p == cur)
            {
                break;
            }

            cur = p;
        }

        return true;
    }

    // =========================================================================
    // Zero-GC Object, Marker & Property Query Helpers
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountObjectsByKind(in LevelAssetData level, LevelObjectKind kind)
    {
        if (level.Objects == null || level.ObjectCount <= 0)
        {
            return 0;
        }

        int count = 0;
        for (int i = 0; i < level.ObjectCount; i++)
        {
            if (level.Objects[i].Kind == kind)
            {
                count++;
            }
        }

        return count;
    }

    public static int CopyObjectsByKind(in LevelAssetData level, LevelObjectKind kind, Span<LevelObjectData> dst)
    {
        if (level.Objects == null || level.ObjectCount <= 0 || dst.IsEmpty)
        {
            return 0;
        }

        int written = 0;
        for (int i = 0; i < level.ObjectCount && written < dst.Length; i++)
        {
            if (level.Objects[i].Kind == kind)
            {
                dst[written++] = level.Objects[i];
            }
        }

        return written;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryFindMarker(in LevelAssetData level, StringId id, out LevelMarkerData marker)
    {
        if (level.Markers != null && level.MarkerCount > 0 && id.IsValid)
        {
            for (int i = 0; i < level.MarkerCount; i++)
            {
                if (level.Markers[i].Id == id)
                {
                    marker = level.Markers[i];
                    return true;
                }
            }
        }

        marker = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountMarkersByKind(in LevelAssetData level, StringId kind)
    {
        if (level.Markers == null || level.MarkerCount <= 0 || !kind.IsValid)
        {
            return 0;
        }

        int count = 0;
        for (int i = 0; i < level.MarkerCount; i++)
        {
            if (level.Markers[i].Kind == kind)
            {
                count++;
            }
        }

        return count;
    }

    public static int CopyMarkersByKind(in LevelAssetData level, StringId kind, Span<LevelMarkerData> dst)
    {
        if (level.Markers == null || level.MarkerCount <= 0 || !kind.IsValid || dst.IsEmpty)
        {
            return 0;
        }

        int written = 0;
        for (int i = 0; i < level.MarkerCount && written < dst.Length; i++)
        {
            if (level.Markers[i].Kind == kind)
            {
                dst[written++] = level.Markers[i];
            }
        }

        return written;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetProperty(in LevelAssetData level, in LevelMarkerData marker, StringId key, out LevelPropertyData prop)
    {
        if (level.Properties != null &&
            level.PropertyCount > 0 &&
            key.IsValid &&
            marker.PropertyStart >= 0 &&
            marker.PropertyCount > 0 &&
            (long)marker.PropertyStart + marker.PropertyCount <= level.PropertyCount)
        {
            int end = marker.PropertyStart + marker.PropertyCount;
            for (int i = marker.PropertyStart; i < end; i++)
            {
                if (level.Properties[i].Key == key)
                {
                    prop = level.Properties[i];
                    return true;
                }
            }
        }

        prop = default;
        return false;
    }

    // =========================================================================
    // Pass 1 (Counting) & Pass 2 (Populating) Streaming JSON Parsers
    // =========================================================================

    private static bool HasParentCycle(LevelObjectData* objects, int count, int startIdx)
    {
        int cur = objects[startIdx].ParentIndex;
        int steps = 0;
        while (cur >= 0 && cur < count && steps < count)
        {
            if (cur == startIdx)
            {
                return true;
            }

            cur = objects[cur].ParentIndex;
            steps++;
        }

        return cur >= 0 && cur < count;
    }

    private static bool CountLevelElements(
        ReadOnlySpan<byte> span,
        out int objectCount,
        out int colliderCount,
        out int markerCount,
        out int topPropCount,
        out int nestedPropCount,
        out string error)
    {
        objectCount = 0;
        colliderCount = 0;
        markerCount = 0;
        topPropCount = 0;
        nestedPropCount = 0;
        error = string.Empty;

        var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Level JSON root must be an object.";
            return false;
        }

        bool seenObjects = false;
        bool seenColliders = false;
        bool seenProperties = false;
        bool seenMarkers = false;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Level JSON root object.";
                return false;
            }

            if (reader.ValueTextEquals("objects"u8))
            {
                if (seenObjects)
                {
                    error = "Duplicate 'objects' array in Level JSON.";
                    return false;
                }

                seenObjects = true;
                if (!reader.Read() || !CountArrayObjects(ref reader, "objects", out objectCount, out error))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("colliders"u8))
            {
                if (seenColliders)
                {
                    error = "Duplicate 'colliders' array in Level JSON.";
                    return false;
                }

                seenColliders = true;
                if (!reader.Read() || !CountArrayObjects(ref reader, "colliders", out colliderCount, out error))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("properties"u8))
            {
                if (seenProperties)
                {
                    error = "Duplicate 'properties' array in Level JSON.";
                    return false;
                }

                seenProperties = true;
                if (!reader.Read() || !CountArrayObjects(ref reader, "properties", out topPropCount, out error))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("markers"u8))
            {
                if (seenMarkers)
                {
                    error = "Duplicate 'markers' array in Level JSON.";
                    return false;
                }

                seenMarkers = true;
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "'markers' must be a JSON array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "Each entry in 'markers' must be a JSON object.";
                        return false;
                    }

                    markerCount++;
                    bool seenMarkerProperties = false;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            error = "Unexpected token in marker object.";
                            return false;
                        }

                        if (reader.ValueTextEquals("properties"u8))
                        {
                            if (seenMarkerProperties)
                            {
                                error = "Duplicate 'properties' array in level marker.";
                                return false;
                            }

                            seenMarkerProperties = true;
                            if (!reader.Read() || !CountArrayObjects(ref reader, "marker.properties", out int mkProps, out error))
                            {
                                return false;
                            }

                            nestedPropCount = checked(nestedPropCount + mkProps);
                        }
                        else
                        {
                            if (!reader.Read())
                            {
                                error = "Unexpected end of marker object.";
                                return false;
                            }

                            reader.Skip();
                        }
                    }
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Level JSON.";
                    return false;
                }

                reader.Skip();
            }
        }

        return AuthoringJsonHelper.EnsureNoTrailingTokens(ref reader, out error);
    }

    private static bool CountArrayObjects(ref Utf8JsonReader reader, string fieldName, out int count, out string error)
    {
        count = 0;
        error = string.Empty;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = $"'{fieldName}' must be a JSON array.";
            return false;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = $"Each entry in '{fieldName}' must be a JSON object.";
                return false;
            }

            count++;
            reader.Skip();
        }

        return true;
    }

    private static bool ParseLevelData(ReadOnlySpan<byte> span, ref LevelAssetData level, int topPropCount, out string error)
    {
        error = string.Empty;
        var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Level JSON root must be an object.";
            return false;
        }

        int objWrite = 0;
        int colWrite = 0;
        int mkWrite = 0;
        int topPropWrite = 0;
        int nestedPropWrite = topPropCount;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Level JSON root object.";
                return false;
            }

            if (reader.ValueTextEquals("schemaVersion"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int version) || version <= 0 || version > CurrentSchemaVersion)
                {
                    error = $"Unsupported level schemaVersion (expected 1..{CurrentSchemaVersion}).";
                    return false;
                }

                level.SchemaVersion = version;
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out level.Name, out _))
                {
                    error = "Invalid 'name' in Level JSON.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("lookPresetPath"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out level.LookPresetPath, out _))
                {
                    error = "Invalid 'lookPresetPath' in Level JSON.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("tilemapPath"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out level.TilemapPath, out _))
                {
                    error = "Invalid 'tilemapPath' in Level JSON.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("objects"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "'objects' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (objWrite >= level.ObjectCount)
                    {
                        error = "Level 'objects' count mismatch during parse.";
                        return false;
                    }

                    if (!TryReadObject(ref reader, out level.Objects[objWrite], out error))
                    {
                        return false;
                    }

                    objWrite++;
                }
            }
            else if (reader.ValueTextEquals("colliders"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "'colliders' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (colWrite >= level.ColliderCount)
                    {
                        error = "Level 'colliders' count mismatch during parse.";
                        return false;
                    }

                    if (!TryReadCollider(ref reader, out level.Colliders[colWrite], out error))
                    {
                        return false;
                    }

                    colWrite++;
                }
            }
            else if (reader.ValueTextEquals("properties"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "'properties' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (topPropWrite >= topPropCount)
                    {
                        error = "Level 'properties' count mismatch during parse.";
                        return false;
                    }

                    if (!TryReadProperty(ref reader, out level.Properties[topPropWrite], out error))
                    {
                        return false;
                    }

                    topPropWrite++;
                }
            }
            else if (reader.ValueTextEquals("markers"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "'markers' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (mkWrite >= level.MarkerCount)
                    {
                        error = "Level 'markers' count mismatch during parse.";
                        return false;
                    }

                    if (!TryReadMarker(ref reader, level.Properties, level.PropertyCount, ref nestedPropWrite, out level.Markers[mkWrite], out error))
                    {
                        return false;
                    }

                    mkWrite++;
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Level JSON.";
                    return false;
                }

                reader.Skip();
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject)
        {
            error = "Unterminated Level JSON root object.";
            return false;
        }

        return true;
    }

    private static bool TryReadObject(ref Utf8JsonReader r, out LevelObjectData obj, out string error)
    {
        obj = LevelObjectData.Default;
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartObject)
        {
            error = "Level object entry must be a JSON object.";
            return false;
        }

        bool hasExplicitId = false;
        StringId nameHash = StringId.Empty;

        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject)
            {
                if (!hasExplicitId && nameHash.IsValid)
                {
                    obj.Id = nameHash;
                }

                return true;
            }

            if (r.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in level object.";
                return false;
            }

            if (r.ValueTextEquals("id"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out _, out StringId idHash))
                {
                    error = "Invalid 'id' in level object.";
                    return false;
                }

                obj.Id = idHash;
                hasExplicitId = true;
            }
            else if (r.ValueTextEquals("idHash"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt64(ref r, out ulong rawHash))
                {
                    error = "Invalid 'idHash' in level object.";
                    return false;
                }

                obj.Id = new StringId(rawHash);
                hasExplicitId = true;
            }
            else if (r.ValueTextEquals("name"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out obj.Name, out nameHash))
                {
                    error = "Invalid 'name' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("parentIndex"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out obj.ParentIndex))
                {
                    error = "Invalid 'parentIndex' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("kind"u8))
            {
                if (!r.Read() || !TryReadObjectKind(ref r, out obj.Kind))
                {
                    error = "Invalid 'kind' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("position"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out obj.Position))
                {
                    error = "Invalid 'position' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("rotationEulerDeg"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out obj.RotationEulerDeg))
                {
                    error = "Invalid 'rotationEulerDeg' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("scale"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out obj.Scale))
                {
                    error = "Invalid 'scale' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("assetName"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref r, out obj.AssetName, out _))
                {
                    error = "Invalid 'assetName' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("secondaryAssetName"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref r, out obj.SecondaryAssetName, out _))
                {
                    error = "Invalid 'secondaryAssetName' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("textContent"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref r, out obj.TextContent, out _))
                {
                    error = "Invalid 'textContent' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("color"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadColorF(ref r, out obj.Color))
                {
                    error = "Invalid 'color' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("layerMask"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt32(ref r, out obj.LayerMask))
                {
                    error = "Invalid 'layerMask' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("sortingLayer"u8) || r.ValueTextEquals("orderInLayer"u8))
            {
                // Legacy fields removed (world objects sort purely by 3D view depth); ignore gracefully.
                if (!r.Read())
                {
                    error = "Unexpected end of level object.";
                    return false;
                }

                r.Skip();
            }
            else if (r.ValueTextEquals("visible"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref r, out obj.Visible))
                {
                    error = "Invalid 'visible' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("castShadow"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref r, out obj.CastShadow))
                {
                    error = "Invalid 'castShadow' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("spriteSize"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec2(ref r, out obj.SpriteSize))
                {
                    error = "Invalid 'spriteSize' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("spritePivot"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec2(ref r, out obj.SpritePivot))
                {
                    error = "Invalid 'spritePivot' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("spriteBillboard"u8))
            {
                if (!r.Read() || !TryReadSpriteBillboard(ref r, out obj.SpriteBillboard))
                {
                    error = "Invalid 'spriteBillboard' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("spriteBlend"u8))
            {
                if (!r.Read() || !TryReadSpriteBlend(ref r, out obj.SpriteBlend))
                {
                    error = "Invalid 'spriteBlend' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("spriteDrawMode"u8))
            {
                if (!r.Read() || !TryReadSpriteDrawMode(ref r, out obj.SpriteDrawMode))
                {
                    error = "Invalid 'spriteDrawMode' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("lightRadius"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out obj.LightRadius) || obj.LightRadius < 0f)
                {
                    error = "Invalid 'lightRadius' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("lightIntensity"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out obj.LightIntensity) || obj.LightIntensity < 0f)
                {
                    error = "Invalid 'lightIntensity' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("cameraProjection"u8))
            {
                if (!r.Read() || !TryReadCameraProjection(ref r, out obj.CameraProjection))
                {
                    error = "Invalid 'cameraProjection' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("cameraFovOrOrtho"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out obj.CameraFovOrOrtho) || obj.CameraFovOrOrtho < 0f)
                {
                    error = "Invalid 'cameraFovOrOrtho' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("cameraNear"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out obj.CameraNear))
                {
                    error = "Invalid 'cameraNear' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("cameraFar"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out obj.CameraFar))
                {
                    error = "Invalid 'cameraFar' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("cameraDepthOrder"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out obj.CameraDepthOrder))
                {
                    error = "Invalid 'cameraDepthOrder' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("textScale"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out obj.TextScale) || obj.TextScale < 0f)
                {
                    error = "Invalid 'textScale' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("textAlignH"u8))
            {
                if (!r.Read() || !TryReadTextAlignH(ref r, out obj.TextAlignH))
                {
                    error = "Invalid 'textAlignH' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("textAlignV"u8))
            {
                if (!r.Read() || !TryReadTextAlignV(ref r, out obj.TextAlignV))
                {
                    error = "Invalid 'textAlignV' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("tilemapPixelsPerUnit"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out obj.TilemapPixelsPerUnit) || obj.TilemapPixelsPerUnit <= 0f)
                {
                    error = "Invalid 'tilemapPixelsPerUnit' in level object.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("tilemapLevelIndex"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out obj.TilemapLevelIndex) || obj.TilemapLevelIndex < 0)
                {
                    error = "Invalid 'tilemapLevelIndex' in level object.";
                    return false;
                }
            }
            else
            {
                if (!r.Read())
                {
                    error = "Unexpected end of level object.";
                    return false;
                }

                r.Skip();
            }
        }

        error = "Unterminated level object.";
        return false;
    }

    private static bool TryReadCollider(ref Utf8JsonReader r, out LevelColliderData col, out string error)
    {
        col = new LevelColliderData
        {
            Kind = LevelColliderKind.Box3D,
            HalfExtents = new Vec3(0.5f, 0.5f, 0.5f),
            Radius = 0.5f,
            LayerMask = 1u,
        };
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartObject)
        {
            error = "Level collider entry must be a JSON object.";
            return false;
        }

        bool hasExplicitId = false;
        StringId nameHash = StringId.Empty;

        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject)
            {
                if (!hasExplicitId && nameHash.IsValid)
                {
                    col.Id = nameHash;
                }

                return true;
            }

            if (r.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in level collider.";
                return false;
            }

            if (r.ValueTextEquals("id"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out _, out StringId idHash))
                {
                    error = "Invalid 'id' in level collider.";
                    return false;
                }

                col.Id = idHash;
                hasExplicitId = true;
            }
            else if (r.ValueTextEquals("idHash"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt64(ref r, out ulong rawHash))
                {
                    error = "Invalid 'idHash' in level collider.";
                    return false;
                }

                col.Id = new StringId(rawHash);
                hasExplicitId = true;
            }
            else if (r.ValueTextEquals("name"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out col.Name, out nameHash))
                {
                    error = "Invalid 'name' in level collider.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("kind"u8))
            {
                if (!r.Read() || !TryReadColliderKind(ref r, out col.Kind))
                {
                    error = "Invalid 'kind' in level collider.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("center"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out col.Center))
                {
                    error = "Invalid 'center' in level collider.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("halfExtents"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out col.HalfExtents))
                {
                    error = "Invalid 'halfExtents' in level collider.";
                    return false;
                }

                if (col.HalfExtents.X < 0f || col.HalfExtents.Y < 0f || col.HalfExtents.Z < 0f)
                {
                    error = "Collider 'halfExtents' components must be >= 0.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("radius"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out col.Radius) || col.Radius < 0f)
                {
                    error = "Invalid 'radius' in level collider.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("layerMask"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt32(ref r, out col.LayerMask))
                {
                    error = "Invalid 'layerMask' in level collider.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("isTrigger"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref r, out col.IsTrigger))
                {
                    error = "Invalid 'isTrigger' in level collider.";
                    return false;
                }
            }
            else
            {
                if (!r.Read())
                {
                    error = "Unexpected end of level collider.";
                    return false;
                }

                r.Skip();
            }
        }

        error = "Unterminated level collider.";
        return false;
    }

    private static bool TryReadMarker(
        ref Utf8JsonReader r,
        LevelPropertyData* propPool,
        int propPoolCount,
        ref int nestedPropWrite,
        out LevelMarkerData marker,
        out string error)
    {
        marker = new LevelMarkerData
        {
            Scale = Vec3.One,
            PropertyStart = 0,
            PropertyCount = 0,
        };
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartObject)
        {
            error = "Level marker entry must be a JSON object.";
            return false;
        }

        bool hasExplicitId = false;
        bool hasExplicitKindHash = false;
        bool hasNestedProperties = false;
        StringId nameHash = StringId.Empty;
        StringId kindHash = StringId.Empty;

        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject)
            {
                if (!hasExplicitId && nameHash.IsValid)
                {
                    marker.Id = nameHash;
                }

                if (!hasExplicitKindHash && kindHash.IsValid)
                {
                    marker.Kind = kindHash;
                }

                return true;
            }

            if (r.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in level marker.";
                return false;
            }

            if (r.ValueTextEquals("id"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out _, out StringId idHash))
                {
                    error = "Invalid 'id' in level marker.";
                    return false;
                }

                marker.Id = idHash;
                hasExplicitId = true;
            }
            else if (r.ValueTextEquals("idHash"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt64(ref r, out ulong rawHash))
                {
                    error = "Invalid 'idHash' in level marker.";
                    return false;
                }

                marker.Id = new StringId(rawHash);
                hasExplicitId = true;
            }
            else if (r.ValueTextEquals("name"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out marker.Name, out nameHash))
                {
                    error = "Invalid 'name' in level marker.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("kind"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out marker.KindText, out kindHash))
                {
                    error = "Invalid 'kind' in level marker.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("kindHash"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt64(ref r, out ulong rawKind))
                {
                    error = "Invalid 'kindHash' in level marker.";
                    return false;
                }

                marker.Kind = new StringId(rawKind);
                hasExplicitKindHash = true;
            }
            else if (r.ValueTextEquals("position"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out marker.Position))
                {
                    error = "Invalid 'position' in level marker.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("rotationEulerDeg"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out marker.RotationEulerDeg))
                {
                    error = "Invalid 'rotationEulerDeg' in level marker.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("scale"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out marker.Scale))
                {
                    error = "Invalid 'scale' in level marker.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("propertyStart"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out int start) || start < 0)
                {
                    error = "Invalid 'propertyStart' in level marker.";
                    return false;
                }

                if (!hasNestedProperties)
                {
                    marker.PropertyStart = start;
                }
            }
            else if (r.ValueTextEquals("propertyCount"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out int count) || count < 0)
                {
                    error = "Invalid 'propertyCount' in level marker.";
                    return false;
                }

                if (!hasNestedProperties)
                {
                    marker.PropertyCount = count;
                }
            }
            else if (r.ValueTextEquals("properties"u8))
            {
                if (!r.Read() || r.TokenType != JsonTokenType.StartArray)
                {
                    error = "'marker.properties' must be an array.";
                    return false;
                }

                int start = nestedPropWrite;
                int count = 0;
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    if (nestedPropWrite >= propPoolCount)
                    {
                        error = "Marker 'properties' count mismatch during parse.";
                        return false;
                    }

                    if (!TryReadProperty(ref r, out propPool[nestedPropWrite], out error))
                    {
                        return false;
                    }

                    nestedPropWrite++;
                    count++;
                }

                marker.PropertyStart = count > 0 ? start : 0;
                marker.PropertyCount = count;
                hasNestedProperties = true;
            }
            else
            {
                if (!r.Read())
                {
                    error = "Unexpected end of level marker.";
                    return false;
                }

                r.Skip();
            }
        }

        error = "Unterminated level marker.";
        return false;
    }

    private static bool TryReadProperty(ref Utf8JsonReader r, out LevelPropertyData prop, out string error)
    {
        prop = default;
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartObject)
        {
            error = "Level property entry must be a JSON object.";
            return false;
        }

        bool hasExplicitKeyHash = false;
        StringId keyHash = StringId.Empty;

        bool hasKind = false;
        LevelPropertyKind explicitKind = LevelPropertyKind.Float;

        bool hasFloat = false;
        float floatVal = 0f;
        bool hasInt = false;
        int intVal = 0;
        bool hasBool = false;
        byte boolVal = 0;
        bool hasString = false;
        FixedString256 strVal = default;

        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject)
            {
                if (!hasExplicitKeyHash && keyHash.IsValid)
                {
                    prop.Key = keyHash;
                }

                LevelPropertyKind finalKind;
                if (hasKind)
                {
                    finalKind = explicitKind;
                }
                else if (hasString)
                {
                    finalKind = LevelPropertyKind.String;
                }
                else if (hasBool)
                {
                    finalKind = LevelPropertyKind.Bool;
                }
                else if (hasInt)
                {
                    finalKind = LevelPropertyKind.Int;
                }
                else
                {
                    finalKind = LevelPropertyKind.Float;
                }

                prop.Kind = finalKind;
                switch (finalKind)
                {
                    case LevelPropertyKind.Float:
                        prop.FloatValue = hasFloat ? floatVal : (hasInt ? (float)intVal : (hasBool ? (float)boolVal : 0f));
                        break;
                    case LevelPropertyKind.Int:
                        int clampedFromFloat = hasFloat
                            ? (int)DetMath.Clamp(floatVal, (float)int.MinValue, 2147483520f)
                            : 0;
                        prop.IntValue = hasInt ? intVal : (hasBool ? (int)boolVal : clampedFromFloat);
                        prop.FloatValue = prop.IntValue;
                        break;
                    case LevelPropertyKind.Bool:
                        int b = hasBool ? boolVal : (hasInt ? (intVal != 0 ? 1 : 0) : 0);
                        prop.IntValue = b;
                        prop.FloatValue = b;
                        break;
                    case LevelPropertyKind.String:
                        prop.StringValue = hasString ? strVal : default;
                        break;
                }

                return true;
            }

            if (r.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in level property.";
                return false;
            }

            if (r.ValueTextEquals("key"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref r, out prop.KeyText, out keyHash))
                {
                    error = "Invalid 'key' in level property.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("keyHash"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt64(ref r, out ulong rawKey))
                {
                    error = "Invalid 'keyHash' in level property.";
                    return false;
                }

                prop.Key = new StringId(rawKey);
                hasExplicitKeyHash = true;
            }
            else if (r.ValueTextEquals("kind"u8))
            {
                if (!r.Read() || !TryReadPropertyKind(ref r, out explicitKind))
                {
                    error = "Invalid 'kind' in level property.";
                    return false;
                }

                hasKind = true;
            }
            else if (r.ValueTextEquals("value"u8))
            {
                if (!r.Read())
                {
                    error = "Missing 'value' in level property.";
                    return false;
                }

                if (r.TokenType == JsonTokenType.True)
                {
                    boolVal = 1;
                    hasBool = true;
                }
                else if (r.TokenType == JsonTokenType.False)
                {
                    boolVal = 0;
                    hasBool = true;
                }
                else if (r.TokenType == JsonTokenType.String || r.TokenType == JsonTokenType.Null)
                {
                    if (!AuthoringJsonHelper.TryReadFixedString256(ref r, out strVal, out _))
                    {
                        error = "Invalid string 'value' in level property.";
                        return false;
                    }

                    hasString = true;
                }
                else if (r.TokenType == JsonTokenType.Number)
                {
                    if (r.TryGetInt32(out int iv))
                    {
                        intVal = iv;
                        hasInt = true;
                        floatVal = iv;
                        hasFloat = true;
                    }
                    else if (AuthoringJsonHelper.TryReadFloat(ref r, out float fv))
                    {
                        floatVal = fv;
                        hasFloat = true;
                    }
                    else
                    {
                        error = "Non-finite or out-of-range numeric 'value' in level property.";
                        return false;
                    }
                }
                else
                {
                    error = "Unsupported 'value' token type in level property.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("floatValue"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out floatVal))
                {
                    error = "Invalid 'floatValue' in level property.";
                    return false;
                }

                hasFloat = true;
            }
            else if (r.ValueTextEquals("intValue"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out intVal))
                {
                    error = "Invalid 'intValue' in level property.";
                    return false;
                }

                hasInt = true;
            }
            else if (r.ValueTextEquals("stringValue"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref r, out strVal, out _))
                {
                    error = "Invalid 'stringValue' in level property.";
                    return false;
                }

                hasString = true;
            }
            else
            {
                if (!r.Read())
                {
                    error = "Unexpected end of level property.";
                    return false;
                }

                r.Skip();
            }
        }

        error = "Unterminated level property.";
        return false;
    }

    // =========================================================================
    // Serialization Writers
    // =========================================================================

    private static void WriteObject(Utf8JsonWriter w, in LevelObjectData obj)
    {
        w.WriteStartObject();
        AuthoringJsonHelper.WriteFixedString64(w, "name"u8, in obj.Name);
        if (obj.Id.IsValid && obj.Id != obj.Name.ToStringId())
        {
            w.WriteNumber("idHash"u8, obj.Id.Value);
        }

        w.WriteNumber("parentIndex"u8, obj.ParentIndex);
        w.WriteString("kind"u8, ObjectKindToUtf8(obj.Kind));
        AuthoringJsonHelper.WriteVec3(w, "position"u8, obj.Position);
        AuthoringJsonHelper.WriteVec3(w, "rotationEulerDeg"u8, obj.RotationEulerDeg);
        AuthoringJsonHelper.WriteVec3(w, "scale"u8, obj.Scale);

        AuthoringJsonHelper.WriteFixedString256(w, "assetName"u8, in obj.AssetName);
        AuthoringJsonHelper.WriteFixedString256(w, "secondaryAssetName"u8, in obj.SecondaryAssetName);
        AuthoringJsonHelper.WriteFixedString256(w, "textContent"u8, in obj.TextContent);

        AuthoringJsonHelper.WriteColorF(w, "color"u8, obj.Color);
        w.WriteNumber("layerMask"u8, obj.LayerMask);
        w.WriteBoolean("visible"u8, obj.Visible != 0);
        w.WriteBoolean("castShadow"u8, obj.CastShadow != 0);

        AuthoringJsonHelper.WriteVec2(w, "spriteSize"u8, obj.SpriteSize);
        AuthoringJsonHelper.WriteVec2(w, "spritePivot"u8, obj.SpritePivot);
        w.WriteString("spriteBillboard"u8, SpriteBillboardToUtf8(obj.SpriteBillboard));
        w.WriteString("spriteBlend"u8, SpriteBlendToUtf8(obj.SpriteBlend));
        w.WriteString("spriteDrawMode"u8, SpriteDrawModeToUtf8(obj.SpriteDrawMode));

        w.WriteNumber("lightRadius"u8, AuthoringJsonHelper.SafeFloat(obj.LightRadius));
        w.WriteNumber("lightIntensity"u8, AuthoringJsonHelper.SafeFloat(obj.LightIntensity));

        w.WriteString("cameraProjection"u8, CameraProjectionToUtf8(obj.CameraProjection));
        w.WriteNumber("cameraFovOrOrtho"u8, AuthoringJsonHelper.SafeFloat(obj.CameraFovOrOrtho, 60f));
        w.WriteNumber("cameraNear"u8, AuthoringJsonHelper.SafeFloat(obj.CameraNear, 0.1f));
        w.WriteNumber("cameraFar"u8, AuthoringJsonHelper.SafeFloat(obj.CameraFar, 500f));
        w.WriteNumber("cameraDepthOrder"u8, obj.CameraDepthOrder);

        w.WriteNumber("textScale"u8, AuthoringJsonHelper.SafeFloat(obj.TextScale, 0.02f));
        w.WriteString("textAlignH"u8, TextAlignHToUtf8(obj.TextAlignH));
        w.WriteString("textAlignV"u8, TextAlignVToUtf8(obj.TextAlignV));

        float ppu = obj.TilemapPixelsPerUnit > 0f && float.IsFinite(obj.TilemapPixelsPerUnit)
            ? obj.TilemapPixelsPerUnit
            : 16f;
        int tilemapLevelIdx = obj.TilemapLevelIndex >= 0 ? obj.TilemapLevelIndex : 0;
        if (obj.Kind == LevelObjectKind.Tilemap || MathF.Abs(ppu - 16f) > 1e-4f || tilemapLevelIdx != 0)
        {
            w.WriteNumber("tilemapPixelsPerUnit"u8, ppu);
            w.WriteNumber("tilemapLevelIndex"u8, tilemapLevelIdx);
        }

        w.WriteEndObject();
    }

    private static void WriteCollider(Utf8JsonWriter w, in LevelColliderData col)
    {
        w.WriteStartObject();
        AuthoringJsonHelper.WriteFixedString64(w, "name"u8, in col.Name);
        if (col.Id.IsValid && col.Id != col.Name.ToStringId())
        {
            w.WriteNumber("idHash"u8, col.Id.Value);
        }

        w.WriteString("kind"u8, ColliderKindToUtf8(col.Kind));
        AuthoringJsonHelper.WriteVec3(w, "center"u8, col.Center);
        AuthoringJsonHelper.WriteVec3(w, "halfExtents"u8, col.HalfExtents);
        w.WriteNumber("radius"u8, AuthoringJsonHelper.SafeFloat(col.Radius));
        w.WriteNumber("layerMask"u8, col.LayerMask);
        w.WriteBoolean("isTrigger"u8, col.IsTrigger != 0);
        w.WriteEndObject();
    }

    private static void WriteMarker(Utf8JsonWriter w, in LevelMarkerData marker, LevelPropertyData* props, int propCount)
    {
        w.WriteStartObject();
        AuthoringJsonHelper.WriteFixedString64(w, "name"u8, in marker.Name);
        if (marker.Id.IsValid && marker.Id != marker.Name.ToStringId())
        {
            w.WriteNumber("idHash"u8, marker.Id.Value);
        }

        AuthoringJsonHelper.WriteFixedString64(w, "kind"u8, in marker.KindText);
        if (marker.Kind.IsValid && marker.Kind != marker.KindText.ToStringId())
        {
            w.WriteNumber("kindHash"u8, marker.Kind.Value);
        }

        AuthoringJsonHelper.WriteVec3(w, "position"u8, marker.Position);
        AuthoringJsonHelper.WriteVec3(w, "rotationEulerDeg"u8, marker.RotationEulerDeg);
        AuthoringJsonHelper.WriteVec3(w, "scale"u8, marker.Scale);

        w.WriteStartArray("properties"u8);
        if (props != null &&
            marker.PropertyStart >= 0 &&
            marker.PropertyCount > 0 &&
            (long)marker.PropertyStart + marker.PropertyCount <= propCount)
        {
            int end = marker.PropertyStart + marker.PropertyCount;
            for (int i = marker.PropertyStart; i < end; i++)
            {
                WriteProperty(w, in props[i]);
            }
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteProperty(Utf8JsonWriter w, in LevelPropertyData prop)
    {
        w.WriteStartObject();
        AuthoringJsonHelper.WriteFixedString64(w, "key"u8, in prop.KeyText);
        if (prop.Key.IsValid && prop.Key != prop.KeyText.ToStringId())
        {
            w.WriteNumber("keyHash"u8, prop.Key.Value);
        }

        w.WriteString("kind"u8, PropertyKindToUtf8(prop.Kind));
        switch (prop.Kind)
        {
            case LevelPropertyKind.Float:
                w.WriteNumber("value"u8, AuthoringJsonHelper.SafeFloat(prop.FloatValue));
                break;
            case LevelPropertyKind.Int:
                w.WriteNumber("value"u8, prop.IntValue);
                break;
            case LevelPropertyKind.Bool:
                w.WriteBoolean("value"u8, prop.IntValue != 0);
                break;
            case LevelPropertyKind.String:
                AuthoringJsonHelper.WriteFixedString256(w, "value"u8, in prop.StringValue);
                break;
        }

        w.WriteEndObject();
    }

    // =========================================================================
    // Zero-Reflection Enum Converters
    // =========================================================================

    private static bool TryReadObjectKind(ref Utf8JsonReader r, out LevelObjectKind value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)LevelObjectKind.Empty && num <= (int)LevelObjectKind.Tilemap)
            {
                value = (LevelObjectKind)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Empty"u8))
            {
                value = LevelObjectKind.Empty;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "GltfModel"u8))
            {
                value = LevelObjectKind.GltfModel;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Sprite"u8))
            {
                value = LevelObjectKind.Sprite;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Rig2D"u8))
            {
                value = LevelObjectKind.Rig2D;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "ParticleEmitter"u8))
            {
                value = LevelObjectKind.ParticleEmitter;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "PointLight"u8))
            {
                value = LevelObjectKind.PointLight;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Camera"u8))
            {
                value = LevelObjectKind.Camera;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Text"u8))
            {
                value = LevelObjectKind.Text;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Tilemap"u8))
            {
                value = LevelObjectKind.Tilemap;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> ObjectKindToUtf8(LevelObjectKind kind) => kind switch
    {
        LevelObjectKind.Empty => "Empty"u8,
        LevelObjectKind.GltfModel => "GltfModel"u8,
        LevelObjectKind.Sprite => "Sprite"u8,
        LevelObjectKind.Rig2D => "Rig2D"u8,
        LevelObjectKind.ParticleEmitter => "ParticleEmitter"u8,
        LevelObjectKind.PointLight => "PointLight"u8,
        LevelObjectKind.Camera => "Camera"u8,
        LevelObjectKind.Text => "Text"u8,
        LevelObjectKind.Tilemap => "Tilemap"u8,
        _ => "Empty"u8,
    };

    private static bool TryReadColliderKind(ref Utf8JsonReader r, out LevelColliderKind value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)LevelColliderKind.Box3D && num <= (int)LevelColliderKind.Circle2D)
            {
                value = (LevelColliderKind)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Box3D"u8))
            {
                value = LevelColliderKind.Box3D;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Sphere3D"u8))
            {
                value = LevelColliderKind.Sphere3D;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Box2D"u8))
            {
                value = LevelColliderKind.Box2D;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Circle2D"u8))
            {
                value = LevelColliderKind.Circle2D;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> ColliderKindToUtf8(LevelColliderKind kind) => kind switch
    {
        LevelColliderKind.Box3D => "Box3D"u8,
        LevelColliderKind.Sphere3D => "Sphere3D"u8,
        LevelColliderKind.Box2D => "Box2D"u8,
        LevelColliderKind.Circle2D => "Circle2D"u8,
        _ => "Box3D"u8,
    };

    private static bool TryReadPropertyKind(ref Utf8JsonReader r, out LevelPropertyKind value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)LevelPropertyKind.Float && num <= (int)LevelPropertyKind.String)
            {
                value = (LevelPropertyKind)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Float"u8))
            {
                value = LevelPropertyKind.Float;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Int"u8))
            {
                value = LevelPropertyKind.Int;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Bool"u8))
            {
                value = LevelPropertyKind.Bool;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "String"u8))
            {
                value = LevelPropertyKind.String;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> PropertyKindToUtf8(LevelPropertyKind kind) => kind switch
    {
        LevelPropertyKind.Float => "Float"u8,
        LevelPropertyKind.Int => "Int"u8,
        LevelPropertyKind.Bool => "Bool"u8,
        LevelPropertyKind.String => "String"u8,
        _ => "Float"u8,
    };

    private static bool TryReadSpriteBillboard(ref Utf8JsonReader r, out SpriteBillboardMode value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)SpriteBillboardMode.None && num <= (int)SpriteBillboardMode.CylindricalY)
            {
                value = (SpriteBillboardMode)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "None"u8))
            {
                value = SpriteBillboardMode.None;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Spherical"u8))
            {
                value = SpriteBillboardMode.Spherical;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "CylindricalY"u8))
            {
                value = SpriteBillboardMode.CylindricalY;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> SpriteBillboardToUtf8(SpriteBillboardMode mode) => mode switch
    {
        SpriteBillboardMode.None => "None"u8,
        SpriteBillboardMode.Spherical => "Spherical"u8,
        SpriteBillboardMode.CylindricalY => "CylindricalY"u8,
        _ => "None"u8,
    };

    private static bool TryReadSpriteBlend(ref Utf8JsonReader r, out SpriteBlendMode value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)SpriteBlendMode.AlphaBlend && num <= (int)SpriteBlendMode.Additive)
            {
                value = (SpriteBlendMode)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "AlphaBlend"u8))
            {
                value = SpriteBlendMode.AlphaBlend;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "AlphaCutout"u8))
            {
                value = SpriteBlendMode.AlphaCutout;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Additive"u8))
            {
                value = SpriteBlendMode.Additive;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> SpriteBlendToUtf8(SpriteBlendMode mode) => mode switch
    {
        SpriteBlendMode.AlphaBlend => "AlphaBlend"u8,
        SpriteBlendMode.AlphaCutout => "AlphaCutout"u8,
        SpriteBlendMode.Additive => "Additive"u8,
        _ => "AlphaBlend"u8,
    };

    private static bool TryReadSpriteDrawMode(ref Utf8JsonReader r, out SpriteDrawMode value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)SpriteDrawMode.Simple && num <= (int)SpriteDrawMode.SlicedNoCenter)
            {
                value = (SpriteDrawMode)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Simple"u8))
            {
                value = SpriteDrawMode.Simple;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Sliced"u8))
            {
                value = SpriteDrawMode.Sliced;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "SlicedNoCenter"u8))
            {
                value = SpriteDrawMode.SlicedNoCenter;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> SpriteDrawModeToUtf8(SpriteDrawMode mode) => mode switch
    {
        SpriteDrawMode.Simple => "Simple"u8,
        SpriteDrawMode.Sliced => "Sliced"u8,
        SpriteDrawMode.SlicedNoCenter => "SlicedNoCenter"u8,
        _ => "Simple"u8,
    };

    private static bool TryReadCameraProjection(ref Utf8JsonReader r, out CameraProjection value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)CameraProjection.Perspective && num <= (int)CameraProjection.Orthographic)
            {
                value = (CameraProjection)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Perspective"u8))
            {
                value = CameraProjection.Perspective;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Orthographic"u8))
            {
                value = CameraProjection.Orthographic;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> CameraProjectionToUtf8(CameraProjection proj) => proj switch
    {
        CameraProjection.Perspective => "Perspective"u8,
        CameraProjection.Orthographic => "Orthographic"u8,
        _ => "Perspective"u8,
    };

    private static bool TryReadTextAlignH(ref Utf8JsonReader r, out TextAlignmentH value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)TextAlignmentH.Left && num <= (int)TextAlignmentH.Right)
            {
                value = (TextAlignmentH)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Left"u8))
            {
                value = TextAlignmentH.Left;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Center"u8))
            {
                value = TextAlignmentH.Center;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Right"u8))
            {
                value = TextAlignmentH.Right;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> TextAlignHToUtf8(TextAlignmentH align) => align switch
    {
        TextAlignmentH.Left => "Left"u8,
        TextAlignmentH.Center => "Center"u8,
        TextAlignmentH.Right => "Right"u8,
        _ => "Center"u8,
    };

    private static bool TryReadTextAlignV(ref Utf8JsonReader r, out TextAlignmentV value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)TextAlignmentV.Top && num <= (int)TextAlignmentV.Bottom)
            {
                value = (TextAlignmentV)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Top"u8))
            {
                value = TextAlignmentV.Top;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Middle"u8))
            {
                value = TextAlignmentV.Middle;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Bottom"u8))
            {
                value = TextAlignmentV.Bottom;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> TextAlignVToUtf8(TextAlignmentV align) => align switch
    {
        TextAlignmentV.Top => "Top"u8,
        TextAlignmentV.Middle => "Middle"u8,
        TextAlignmentV.Bottom => "Bottom"u8,
        _ => "Middle"u8,
    };
}
