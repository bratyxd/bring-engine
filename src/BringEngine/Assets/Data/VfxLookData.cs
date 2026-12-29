using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.World;

namespace BringEngine.Assets.Data;

/// <summary>
/// Authorable, unmanaged particle emitter preset (.vfx.json).
/// Stores all ParticleEmitterData authoring fields plus asset/shader names for zero-GC runtime spawning and live hot-updates.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VfxPresetData
{
    public FixedString64 Name;
    public FixedString256 TextureName;
    public FixedString256 SpriteRegionName;
    public FixedString256 CustomShaderName;

    public ParticleShape Shape;
    public ParticleBlendMode BlendMode;
    public byte Enabled;
    public byte WorldSpace;
    public byte StretchedBillboard;
    public byte AtlasColumns;
    public byte AtlasRows;

    public Vec3 ShapeExtents;
    public Vec3 BaseDirection;
    public float SpreadAngleRad;
    public float EmitRate;
    public int InitialBurst;

    public float LifetimeMin;
    public float LifetimeMax;
    public float SpeedMin;
    public float SpeedMax;
    public float StartSizeMin;
    public float StartSizeMax;
    public float EndSizeMin;
    public float EndSizeMax;
    public float AngularVelMin;
    public float AngularVelMax;

    public Vec3 Gravity;
    public float Drag;
    public float Turbulence;

    public ColorF StartColor;
    public ColorF EndColor;
    public uint LayerMask;
    public uint Seed;

    public Vec4 BaseUvRect;
    public ParticleFlipbookMode FlipbookMode;
    public byte FlipbookRandomStart;
    public byte FlipbookBlend;
    public ushort FlipbookFrameCount;
    public float FlipbookFps;

    // v2 Lifecycle, Emission, Stretch, Curves, Gradient & Burst Schedule
    public float Duration;
    public byte Looping;
    public float StartDelay;
    public byte Prewarm;
    public float RateOverDistance;
    public int PerEmitterMaxParticles;
    public float StartRotationMin;
    public float StartRotationMax;
    public float VelocityStretchScale;
    public Vec4 CustomParams;

    public byte UseColorGradient;
    public ColorGradient8 ColorGradient;
    public byte UseSizeCurve;
    public FloatCurve8 SizeCurve;
    public byte UseSpeedCurve;
    public FloatCurve8 SpeedCurve;

    public int BurstCount;
    public ParticleBurstBuffer8 Bursts;

    public static VfxPresetData Default
    {
        get
        {
            ColorF startColor = ColorF.Gold;
            ColorF endColor = new ColorF(1f, 0.2f, 0.05f, 0f);
            return new VfxPresetData
            {
                Name = FixedString64.From("default_vfx"),
                TextureName = default,
                SpriteRegionName = default,
                CustomShaderName = default,
                Shape = ParticleShape.Cone,
                BlendMode = ParticleBlendMode.Additive,
                Enabled = 1,
                WorldSpace = 1,
                StretchedBillboard = 0,
                AtlasColumns = 1,
                AtlasRows = 1,
                ShapeExtents = new Vec3(0.3f, 0.3f, 0.3f),
                BaseDirection = Vec3.Up,
                SpreadAngleRad = 0.5f,
                EmitRate = 30f,
                InitialBurst = 0,
                LifetimeMin = 0.4f,
                LifetimeMax = 1.0f,
                SpeedMin = 1.5f,
                SpeedMax = 4.0f,
                StartSizeMin = 0.18f,
                StartSizeMax = 0.35f,
                EndSizeMin = 0.02f,
                EndSizeMax = 0.06f,
                AngularVelMin = -2f,
                AngularVelMax = 2f,
                Gravity = new Vec3(0f, -3.5f, 0f),
                Drag = 0.4f,
                Turbulence = 0.25f,
                StartColor = startColor,
                EndColor = endColor,
                LayerMask = 1u,
                Seed = 1337u,
                BaseUvRect = default,
                FlipbookMode = ParticleFlipbookMode.OverLifetime,
                FlipbookRandomStart = 0,
                FlipbookBlend = 0,
                FlipbookFrameCount = 0,
                FlipbookFps = 0f,
                Duration = 0f,
                Looping = 1,
                StartDelay = 0f,
                Prewarm = 0,
                RateOverDistance = 0f,
                PerEmitterMaxParticles = 0,
                StartRotationMin = 0f,
                StartRotationMax = DetMath.TwoPi,
                VelocityStretchScale = 0f,
                CustomParams = Vec4.Zero,
                UseColorGradient = 0,
                ColorGradient = ColorGradient8.DefaultTwoStop(startColor, endColor),
                UseSizeCurve = 0,
                SizeCurve = FloatCurve8.DefaultLinear(1f, 0.1f),
                UseSpeedCurve = 0,
                SpeedCurve = FloatCurve8.DefaultConstant(1f),
                BurstCount = 0,
                Bursts = default,
            };
        }
    }
}

/// <summary>
/// Single emitter layer inside a compound multi-emitter VFX document (<see cref="VfxCompoundData"/>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VfxLayerData
{
    public VfxPresetData Preset;
    public Vec3 LocalOffset;
    public byte Enabled;

    public static VfxLayerData FromPreset(in VfxPresetData preset, Vec3 localOffset = default, bool enabled = true)
    {
        return new VfxLayerData
        {
            Preset = preset,
            LocalOffset = localOffset,
            Enabled = (byte)(enabled ? 1 : 0),
        };
    }
}

/// <summary>
/// Fixed-capacity unmanaged inline storage for up to 8 <see cref="VfxLayerData"/> emitter layers.
/// </summary>
[InlineArray(VfxCompoundData.MaxLayers)]
public struct VfxLayerBuffer8
{
    private VfxLayerData _element0;
}

/// <summary>
/// Unmanaged fixed-capacity document representing either a classic single-emitter <c>.vfx.json</c>
/// or a compound multi-emitter <c>.vfx.json</c> (up to 8 layers) with zero managed allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VfxCompoundData
{
    public const int MaxLayers = 8;

    public FixedString64 Name;
    public VfxLayerBuffer8 Layers;
    public int LayerCount;
    public byte IsCompound; // 0 = single-emitter .vfx.json (LayerCount == 1), 1 = compound "layers"/"emitters" .vfx.json

    public static VfxCompoundData Default => FromSinglePreset(VfxPresetData.Default);

    public static VfxCompoundData FromSinglePreset(in VfxPresetData preset)
    {
        VfxCompoundData doc = default;
        doc.Name = preset.Name;
        doc.LayerCount = 1;
        doc.IsCompound = 0;
        doc.Layers[0] = VfxLayerData.FromPreset(in preset, Vec3.Zero, preset.Enabled != 0);
        return doc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly VfxLayerData GetLayer(int index)
    {
        int clamped = index < 0 ? 0 : (index >= MaxLayers ? MaxLayers - 1 : index);
        return Unsafe.Add(ref Unsafe.AsRef(in Layers[0]), clamped);
    }

    public void SetLayer(int index, in VfxLayerData layer)
    {
        if ((uint)index >= (uint)MaxLayers)
        {
            return;
        }

        Layers[index] = layer;
        if (index >= LayerCount)
        {
            LayerCount = index + 1;
        }

        if (LayerCount > 1)
        {
            IsCompound = 1;
        }
    }

    public bool TryAddLayer(in VfxLayerData layer)
    {
        int count = LayerCount < 0 ? 0 : (LayerCount > MaxLayers ? MaxLayers : LayerCount);
        if (count >= MaxLayers)
        {
            return false;
        }

        Layers[count] = layer;
        LayerCount = count + 1;
        if (LayerCount > 1)
        {
            IsCompound = 1;
        }

        return true;
    }

    public bool RemoveLayer(int index)
    {
        int count = LayerCount < 0 ? 0 : (LayerCount > MaxLayers ? MaxLayers : LayerCount);
        if (index < 0 || index >= count)
        {
            return false;
        }

        for (int i = index; i < count - 1; i++)
        {
            Layers[i] = Layers[i + 1];
        }

        Layers[count - 1] = default;
        LayerCount = count - 1;
        return true;
    }
}

/// <summary>
/// Fixed-capacity unmanaged inline storage for up to 8 spawned <see cref="EmitterHandle"/> values.
/// </summary>
[InlineArray(VfxCompoundData.MaxLayers)]
public struct EmitterHandleBuffer8
{
    private EmitterHandle _element0;
}

/// <summary>
/// Unmanaged live handle set for a spawned <see cref="VfxCompoundData"/> instance.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VfxCompoundInstance
{
    public EmitterHandleBuffer8 Emitters;
    public int Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly EmitterHandle GetEmitter(int index)
    {
        if (index < 0 || index >= Count || index >= VfxCompoundData.MaxLayers)
        {
            return EmitterHandle.Invalid;
        }

        return Unsafe.Add(ref Unsafe.AsRef(in Emitters[0]), index);
    }
}

/// <summary>
/// Authorable, unmanaged scene lighting &amp; Post-FX preset (.look.json).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LookPresetData
{
    public FixedString64 Name;
    public FixedString256 CustomPostFxShaderName;
    public SceneLighting Lighting;
    public PostFxSettings PostFx;

    public static LookPresetData Default => new LookPresetData
    {
        Name = FixedString64.From("default_look"),
        CustomPostFxShaderName = default,
        Lighting = SceneLighting.Default,
        PostFx = PostFxSettings.Default,
    };
}

/// <summary>
/// Zero-reflection JSON loader, writer, and zero-GC emitter spawn/update system for <see cref="VfxPresetData"/>
/// and compound multi-emitter <see cref="VfxCompoundData"/> documents.
/// </summary>
public static unsafe class VfxDataSystem
{
    public const int CurrentSchemaVersion = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PresetParseFlags
    {
        public byte HasLifetimeMin;
        public byte HasLifetimeMax;
        public byte HasSpeedMin;
        public byte HasSpeedMax;
        public byte HasStartSizeMin;
        public byte HasStartSizeMax;
        public byte HasEndSizeMin;
        public byte HasEndSizeMax;
        public byte HasAngularVelMin;
        public byte HasAngularVelMax;
        public byte HasStartRotationMin;
        public byte HasStartRotationMax;
        public byte HasStretchedBillboard;
        public byte HasVelocityStretchScale;
        public byte HasColorGradient;
    }

    public static bool TryLoadFromBytes(ReadOnlySpan<byte> jsonUtf8, out VfxPresetData preset, out string error)
    {
        if (!TryLoadCompoundFromBytes(jsonUtf8, out VfxCompoundData compound, out error))
        {
            preset = default;
            return false;
        }

        preset = compound.LayerCount > 0 ? compound.Layers[0].Preset : VfxPresetData.Default;
        return true;
    }

    public static bool TryLoadFromFile(string path, out VfxPresetData preset, out string error)
    {
        if (!TryLoadCompoundFromFile(path, out VfxCompoundData compound, out error))
        {
            preset = default;
            return false;
        }

        preset = compound.LayerCount > 0 ? compound.Layers[0].Preset : VfxPresetData.Default;
        return true;
    }

    public static bool TryLoadCompoundFromBytes(ReadOnlySpan<byte> jsonUtf8, out VfxCompoundData compound, out string error)
    {
        compound = default;
        error = string.Empty;

        ReadOnlySpan<byte> span = AuthoringJsonHelper.StripUtf8Bom(jsonUtf8);
        if (span.IsEmpty)
        {
            error = "VFX preset JSON is empty.";
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "VFX preset JSON root must be an object.";
                return false;
            }

            VfxPresetData singlePreset = VfxPresetData.Default;
            PresetParseFlags flags = default;
            VfxCompoundData compoundResult = default;
            bool hasRootName = false;
            FixedString64 rootName = default;
            bool hasLayersArray = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in VFX preset JSON object.";
                    return false;
                }

                if (reader.ValueTextEquals("schemaVersion"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int version) || version <= 0 || version > CurrentSchemaVersion)
                    {
                        error = $"Unsupported VFX preset schemaVersion (expected 1..{CurrentSchemaVersion}).";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("layers"u8) || reader.ValueTextEquals("emitters"u8))
                {
                    if (hasLayersArray)
                    {
                        error = "Duplicate 'layers'/'emitters' array in compound VFX JSON.";
                        return false;
                    }

                    hasLayersArray = true;
                    if (!reader.Read() || !TryReadCompoundLayers(ref reader, ref compoundResult, out error))
                    {
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("name"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out rootName, out _))
                    {
                        error = "Invalid 'name' in VFX preset JSON.";
                        return false;
                    }

                    hasRootName = true;
                    singlePreset.Name = rootName;
                }
                else
                {
                    if (!TryReadPresetProperty(ref reader, ref singlePreset, ref flags, out bool handled, out error))
                    {
                        return false;
                    }

                    if (!handled)
                    {
                        if (!reader.Read())
                        {
                            error = "Unexpected end of VFX preset JSON.";
                            return false;
                        }

                        reader.Skip();
                    }
                }
            }

            if (!AuthoringJsonHelper.EnsureNoTrailingTokens(ref reader, out error))
            {
                return false;
            }

            if (hasLayersArray)
            {
                compoundResult.IsCompound = 1;
                if (hasRootName)
                {
                    compoundResult.Name = rootName;
                }
                else if (compoundResult.LayerCount > 0)
                {
                    compoundResult.Name = compoundResult.Layers[0].Preset.Name;
                }

                compound = compoundResult;
                return true;
            }

            FinalizeParsedPreset(ref singlePreset, in flags);
            compound = VfxCompoundData.FromSinglePreset(in singlePreset);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidDataException)
        {
            compound = default;
            error = $"Failed to parse VFX preset JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryLoadCompoundFromFile(string path, out VfxCompoundData compound, out string error)
    {
        compound = default;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "VFX preset file path is null or empty.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"VFX preset file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryLoadCompoundFromBytes(bytes, out compound, out error);
        }
        catch (Exception ex)
        {
            error = $"Failed to read VFX preset file '{path}': {ex.Message}";
            return false;
        }
    }

    public static byte[] SerializeToUtf8(in VfxPresetData preset, bool indented = true)
    {
        var buffer = new ArrayBufferWriter<byte>(2048);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            WritePresetObject(writer, in preset, writeSchemaVersion: true);
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static void SaveToFile(string path, in VfxPresetData preset, bool indented = true)
    {
        byte[] bytes = SerializeToUtf8(in preset, indented);
        AuthoringJsonHelper.AtomicWriteAllBytes(path, bytes);
    }

    public static byte[] SerializeCompoundToUtf8(in VfxCompoundData compound, bool indented = true)
    {
        int count = compound.LayerCount < 0 ? 0 : (compound.LayerCount > VfxCompoundData.MaxLayers ? VfxCompoundData.MaxLayers : compound.LayerCount);
        if (compound.IsCompound == 0 && count == 1)
        {
            VfxLayerData only = compound.GetLayer(0);
            if (only.LocalOffset.Equals(Vec3.Zero))
            {
                only.Preset.Enabled = (byte)((only.Enabled != 0 && only.Preset.Enabled != 0) ? 1 : 0);
                return SerializeToUtf8(in only.Preset, indented);
            }
        }

        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion"u8, CurrentSchemaVersion);
            AuthoringJsonHelper.WriteFixedString64(writer, "name"u8, in compound.Name);
            writer.WriteStartArray("layers"u8);
            for (int i = 0; i < count; i++)
            {
                VfxLayerData layer = compound.GetLayer(i);
                writer.WriteStartObject();
                writer.WriteBoolean("enabled"u8, layer.Enabled != 0);
                AuthoringJsonHelper.WriteVec3(writer, "localOffset"u8, layer.LocalOffset);
                writer.WritePropertyName("preset"u8);
                WritePresetObject(writer, in layer.Preset, writeSchemaVersion: false);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static void SaveCompoundToFile(string path, in VfxCompoundData compound, bool indented = true)
    {
        byte[] bytes = SerializeCompoundToUtf8(in compound, indented);
        AuthoringJsonHelper.AtomicWriteAllBytes(path, bytes);
    }

    /// <summary>
    /// Spawns a particle emitter configured from <paramref name="preset"/> with 0 GC allocations.
    /// Resolves SpriteRegionName (or TextureName) and optional CustomShaderName, and queues InitialBurst if &gt; 0.
    /// </summary>
    public static EmitterHandle SpawnEmitter(
        ref EngineWorld world,
        in VfxPresetData preset,
        Vec3 position,
        SceneId ownerScene = default,
        EntityId followEntity = default,
        GpuContext* gpu = null)
    {
        return SpawnEmitterInternal(ref world, in preset, position, Vec3.Zero, ownerScene, followEntity, gpu);
    }

    /// <summary>
    /// Spawns all layers of a single or compound <see cref="VfxCompoundData"/> into <paramref name="world"/> with 0 GC allocations.
    /// Resolves each layer's custom shader against <paramref name="gpu"/> when non-null and applies layer local offsets.
    /// </summary>
    public static VfxCompoundInstance SpawnCompound(
        ref EngineWorld world,
        in VfxCompoundData compound,
        Vec3 position,
        SceneId ownerScene = default,
        EntityId followEntity = default,
        GpuContext* gpu = null,
        uint overrideLayerMask = 0u,
        bool forceDisabled = false)
    {
        VfxCompoundInstance instance = default;
        int count = compound.LayerCount < 0 ? 0 : (compound.LayerCount > VfxCompoundData.MaxLayers ? VfxCompoundData.MaxLayers : compound.LayerCount);
        int followTd = followEntity.IsValid ? TransformSystem.GetDenseIndex(in world.Transforms, followEntity) : -1;

        for (int i = 0; i < count; i++)
        {
            VfxLayerData layer = compound.GetLayer(i);
            VfxPresetData layerPreset = layer.Preset;
            if (overrideLayerMask != 0u)
            {
                layerPreset.LayerMask = overrideLayerMask;
            }

            bool layerActive = !forceDisabled && layer.Enabled != 0 && layerPreset.Enabled != 0;
            if (!layerActive)
            {
                layerPreset.Enabled = 0;
                layerPreset.InitialBurst = 0;
                layerPreset.Prewarm = 0;
                layerPreset.BurstCount = 0;
            }

            Vec3 layerPos = ResolveLayerWorldPosition(in world.Transforms, followTd, position, layer.LocalOffset);
            EmitterHandle h = SpawnEmitterInternal(ref world, in layerPreset, layerPos, layer.LocalOffset, ownerScene, followEntity, gpu);
            instance.Emitters[i] = h;
            instance.Count = i + 1;
        }

        return instance;
    }

    /// <summary>
    /// Synchronizes an existing <see cref="VfxCompoundInstance"/> in-place against <paramref name="compound"/> with 0 GC allocations.
    /// Updates existing layer emitters, spawns newly added layers, and destroys removed layers.
    /// </summary>
    public static int SyncCompound(
        ref EngineWorld world,
        ref VfxCompoundInstance instance,
        in VfxCompoundData compound,
        Vec3 position,
        SceneId ownerScene = default,
        EntityId followEntity = default,
        GpuContext* gpu = null,
        uint overrideLayerMask = 0u,
        bool forceDisabled = false)
    {
        int desired = compound.LayerCount < 0 ? 0 : (compound.LayerCount > VfxCompoundData.MaxLayers ? VfxCompoundData.MaxLayers : compound.LayerCount);
        int prevCount = instance.Count < 0 ? 0 : (instance.Count > VfxCompoundData.MaxLayers ? VfxCompoundData.MaxLayers : instance.Count);
        int followTd = followEntity.IsValid ? TransformSystem.GetDenseIndex(in world.Transforms, followEntity) : -1;

        for (int i = desired; i < prevCount; i++)
        {
            EmitterHandle excess = instance.Emitters[i];
            if (excess.IsValid)
            {
                ParticleSystem.DestroyEmitter(ref world.Particles, excess);
            }

            instance.Emitters[i] = EmitterHandle.Invalid;
        }

        for (int i = 0; i < desired; i++)
        {
            VfxLayerData layer = compound.GetLayer(i);
            VfxPresetData layerPreset = layer.Preset;
            if (overrideLayerMask != 0u)
            {
                layerPreset.LayerMask = overrideLayerMask;
            }

            bool layerActive = !forceDisabled && layer.Enabled != 0 && layerPreset.Enabled != 0;
            if (!layerActive)
            {
                layerPreset.Enabled = 0;
                layerPreset.InitialBurst = 0;
                layerPreset.Prewarm = 0;
                layerPreset.BurstCount = 0;
            }

            Vec3 layerPos = ResolveLayerWorldPosition(in world.Transforms, followTd, position, layer.LocalOffset);
            EmitterHandle existing = i < prevCount ? instance.Emitters[i] : EmitterHandle.Invalid;
            ParticleEmitterData* em = existing.IsValid ? ParticleSystem.TryGetEmitter(in world.Particles, existing) : null;
            if (em != null)
            {
                PopulateEmitterFields(ref *em, in world.Assets, in layerPreset, gpu);
                em->FollowEntity = followEntity;
                em->FollowOffset = layer.LocalOffset;
                em->Position = layerPos;
                if ((em->Rng.S0 | em->Rng.S1 | em->Rng.S2 | em->Rng.S3) == 0u)
                {
                    uint seed = layerPreset.Seed != 0u ? layerPreset.Seed : 1337u;
                    em->Seed = seed;
                    em->Rng = DetRng.Create(seed);
                }

                instance.Emitters[i] = existing;
            }
            else
            {
                instance.Emitters[i] = SpawnEmitterInternal(ref world, in layerPreset, layerPos, layer.LocalOffset, ownerScene, followEntity, gpu);
            }
        }

        instance.Count = desired;
        return desired;
    }

    /// <summary>
    /// Destroys every emitter belonging to <paramref name="instance"/> (0 GC).
    /// </summary>
    public static void DestroyCompound(ref EngineWorld world, ref VfxCompoundInstance instance)
    {
        int count = instance.Count < 0 ? 0 : (instance.Count > VfxCompoundData.MaxLayers ? VfxCompoundData.MaxLayers : instance.Count);
        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = instance.Emitters[i];
            if (h.IsValid)
            {
                ParticleSystem.DestroyEmitter(ref world.Particles, h);
            }

            instance.Emitters[i] = EmitterHandle.Invalid;
        }

        instance.Count = 0;
    }

    /// <summary>
    /// Deterministically resets and fast-forwards all layers in <paramref name="instance"/> to <paramref name="targetTimeSeconds"/> (0 GC).
    /// </summary>
    public static void ReseedAndFastForwardCompound(
        ref ParticleTable table,
        in VfxCompoundInstance instance,
        in VfxCompoundData compound,
        float targetTimeSeconds,
        float fixedStep = 1f / 60f)
    {
        int count = instance.Count < compound.LayerCount ? instance.Count : compound.LayerCount;
        if (count > VfxCompoundData.MaxLayers)
        {
            count = VfxCompoundData.MaxLayers;
        }

        for (int i = 0; i < count; i++)
        {
            EmitterHandle h = instance.GetEmitter(i);
            if (!h.IsValid)
            {
                continue;
            }

            VfxLayerData layer = compound.GetLayer(i);
            uint seed = layer.Preset.Seed != 0u ? layer.Preset.Seed : 1337u;
            int burst = (layer.Enabled != 0 && layer.Preset.Enabled != 0 && layer.Preset.InitialBurst > 0)
                ? layer.Preset.InitialBurst
                : 0;
            ParticleSystem.ReseedAndFastForward(ref table, h, seed, targetTimeSeconds, fixedStep, burst);
        }
    }

    /// <summary>
    /// Updates an existing live emitter in-place from <paramref name="preset"/> with 0 GC allocations,
    /// preserving FollowEntity, Position, PrevPosition, OwnerScene, EmitAccumulator, PendingBurst, and Rng.
    /// </summary>
    public static bool ApplyToEmitter(
        ref EngineWorld world,
        EmitterHandle handle,
        in VfxPresetData preset,
        GpuContext* gpu = null)
    {
        ParticleEmitterData* em = ParticleSystem.TryGetEmitter(in world.Particles, handle);
        if (em == null)
        {
            return false;
        }

        PopulateEmitterFields(ref *em, in world.Assets, in preset, gpu);
        if ((em->Rng.S0 | em->Rng.S1 | em->Rng.S2 | em->Rng.S3) == 0u)
        {
            uint seed = preset.Seed != 0u ? preset.Seed : 1337u;
            em->Seed = seed;
            em->Rng = DetRng.Create(seed);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vec3 ResolveLayerWorldPosition(in TransformTable transforms, int followTd, Vec3 basePos, Vec3 localOffset)
    {
        if (followTd >= 0)
        {
            if (localOffset.X != 0f || localOffset.Y != 0f || localOffset.Z != 0f)
            {
                return Mat4.TransformPoint(in transforms.WorldMatrix[followTd], localOffset);
            }

            return transforms.WorldPosition[followTd];
        }

        return basePos + localOffset;
    }

    private static EmitterHandle SpawnEmitterInternal(
        ref EngineWorld world,
        in VfxPresetData preset,
        Vec3 position,
        Vec3 followOffset,
        SceneId ownerScene,
        EntityId followEntity,
        GpuContext* gpu)
    {
        ParticleEmitterData cfg = default;
        PopulateEmitterFields(ref cfg, in world.Assets, in preset, gpu);
        cfg.Position = position;
        cfg.PrevPosition = position;
        cfg.FollowEntity = followEntity;
        cfg.FollowOffset = followOffset;
        cfg.OwnerScene = ownerScene;
        uint seed = preset.Seed != 0u ? preset.Seed : 1337u;
        cfg.Seed = seed;
        cfg.Rng = DetRng.Create(seed);

        bool prewarmAtCreate = preset.Prewarm != 0 && preset.Enabled != 0;
        if (prewarmAtCreate && preset.InitialBurst > 0)
        {
            cfg.PendingBurst = preset.InitialBurst;
        }

        EmitterHandle handle = ParticleSystem.CreateEmitter(ref world.Particles, in cfg, ownerScene);
        if (!prewarmAtCreate && preset.InitialBurst > 0)
        {
            ParticleSystem.Burst(ref world.Particles, handle, preset.InitialBurst);
        }

        return handle;
    }

    private static void PopulateEmitterFields(ref ParticleEmitterData cfg, in AssetRegistry assets, in VfxPresetData preset, GpuContext* gpu)
    {
        TextureHandle tex = TextureHandle.Invalid;
        Vec4 uvRect = preset.BaseUvRect;

        if (preset.SpriteRegionName.Length > 0)
        {
            StringId regionId = preset.SpriteRegionName.ToStringId();
            if (AssetSystem.TryFindSpriteRegion(in assets, regionId, out SpriteRegionData region))
            {
                tex = region.AtlasTexture;
                if (uvRect.Z <= 0f || uvRect.W <= 0f)
                {
                    uvRect = region.UvRect;
                }
            }
        }

        if (!tex.IsValid && preset.TextureName.Length > 0)
        {
            StringId texId = preset.TextureName.ToStringId();
            tex = AssetSystem.FindTexture(in assets, texId);
        }

        ShaderHandle shader = ShaderHandle.Invalid;
        if (gpu != null && preset.CustomShaderName.Length > 0)
        {
            shader = AuthoringJsonHelper.ResolveShaderByName(gpu, in preset.CustomShaderName, ShaderVertexLayout.InstancedQuad);
        }

        float stretchScale = (float.IsFinite(preset.VelocityStretchScale) && preset.VelocityStretchScale > 0f)
            ? preset.VelocityStretchScale
            : (preset.StretchedBillboard != 0 ? ParticleSystem.DefaultVelocityStretchScale : 0f);

        cfg.Texture = tex;
        cfg.CustomShader = shader;
        cfg.Shape = preset.Shape;
        cfg.BlendMode = preset.BlendMode;
        cfg.Enabled = preset.Enabled;
        cfg.WorldSpace = preset.WorldSpace;
        cfg.StretchedBillboard = (byte)(stretchScale > 0f ? 1 : 0);
        cfg.VelocityStretchScale = stretchScale;
        cfg.AtlasColumns = preset.AtlasColumns > 0 ? preset.AtlasColumns : (byte)1;
        cfg.AtlasRows = preset.AtlasRows > 0 ? preset.AtlasRows : (byte)1;
        cfg.ShapeExtents = preset.ShapeExtents;
        cfg.BaseDirection = preset.BaseDirection;
        cfg.SpreadAngleRad = preset.SpreadAngleRad;
        cfg.EmitRate = preset.EmitRate;
        cfg.LifetimeMin = preset.LifetimeMin;
        cfg.LifetimeMax = preset.LifetimeMax;
        cfg.SpeedMin = preset.SpeedMin;
        cfg.SpeedMax = preset.SpeedMax;
        cfg.StartSizeMin = preset.StartSizeMin;
        cfg.StartSizeMax = preset.StartSizeMax;
        cfg.EndSizeMin = preset.EndSizeMin;
        cfg.EndSizeMax = preset.EndSizeMax;
        cfg.AngularVelMin = preset.AngularVelMin;
        cfg.AngularVelMax = preset.AngularVelMax;
        cfg.Gravity = preset.Gravity;
        cfg.Drag = preset.Drag;
        cfg.Turbulence = preset.Turbulence;
        cfg.StartColor = preset.StartColor;
        cfg.EndColor = preset.EndColor;
        cfg.LayerMask = preset.LayerMask != 0u ? preset.LayerMask : 1u;
        cfg.BaseUvRect = uvRect;
        cfg.FlipbookMode = preset.FlipbookMode;
        cfg.FlipbookRandomStart = preset.FlipbookRandomStart;
        cfg.FlipbookBlend = preset.FlipbookBlend;
        cfg.FlipbookFrameCount = preset.FlipbookFrameCount;
        cfg.FlipbookFps = preset.FlipbookFps;

        cfg.Duration = (float.IsFinite(preset.Duration) && preset.Duration > 0f) ? preset.Duration : 0f;
        cfg.Looping = preset.Looping;
        cfg.StartDelay = (float.IsFinite(preset.StartDelay) && preset.StartDelay > 0f) ? preset.StartDelay : 0f;
        cfg.Prewarm = preset.Prewarm;
        cfg.RateOverDistance = (float.IsFinite(preset.RateOverDistance) && preset.RateOverDistance > 0f) ? preset.RateOverDistance : 0f;
        cfg.PerEmitterMaxParticles = preset.PerEmitterMaxParticles > 0 ? preset.PerEmitterMaxParticles : 0;
        cfg.StartRotationMin = float.IsFinite(preset.StartRotationMin) ? preset.StartRotationMin : 0f;
        cfg.StartRotationMax = float.IsFinite(preset.StartRotationMax) ? preset.StartRotationMax : DetMath.TwoPi;
        cfg.CustomParams = preset.CustomParams;
        cfg.UseColorGradient = preset.UseColorGradient;
        cfg.ColorGradient = preset.ColorGradient;
        cfg.ColorGradient.SortByTime();
        cfg.UseSizeCurve = preset.UseSizeCurve;
        cfg.SizeCurve = preset.SizeCurve;
        cfg.SizeCurve.SortByTime();
        cfg.UseSpeedCurve = preset.UseSpeedCurve;
        cfg.SpeedCurve = preset.SpeedCurve;
        cfg.SpeedCurve.SortByTime();
        cfg.BurstCount = preset.BurstCount < 0
            ? 0
            : (preset.BurstCount > ParticleBurstEvent.MaxBursts ? ParticleBurstEvent.MaxBursts : preset.BurstCount);
        cfg.Bursts = preset.Bursts;
        cfg.Seed = preset.Seed != 0u ? preset.Seed : 1337u;
    }

    private static bool TryReadCompoundLayers(ref Utf8JsonReader reader, ref VfxCompoundData compound, out string error)
    {
        error = string.Empty;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "'layers'/'emitters' in compound VFX JSON must be an array.";
            return false;
        }

        int count = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (count <= 0)
                {
                    error = "Compound VFX 'layers'/'emitters' array must contain at least 1 layer.";
                    return false;
                }

                compound.LayerCount = count;
                return true;
            }

            if (count >= VfxCompoundData.MaxLayers)
            {
                error = $"Compound VFX layer count exceeds maximum supported ({VfxCompoundData.MaxLayers}).";
                return false;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Each entry in compound VFX 'layers'/'emitters' must be an object.";
                return false;
            }

            if (!TryReadCompoundLayerObject(ref reader, out VfxLayerData layer, out error))
            {
                return false;
            }

            compound.Layers[count] = layer;
            count++;
        }

        error = "Unterminated 'layers'/'emitters' array in compound VFX JSON.";
        return false;
    }

    private static bool TryReadCompoundLayerObject(ref Utf8JsonReader reader, out VfxLayerData layer, out string error)
    {
        layer = default;
        error = string.Empty;

        VfxPresetData preset = VfxPresetData.Default;
        PresetParseFlags flags = default;
        Vec3 localOffset = Vec3.Zero;
        byte layerEnabled = 1;
        bool hasExplicitLayerEnabled = false;
        bool hasTopEnabled = false;
        byte topEnabled = 1;
        bool hasNestedPreset = false;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (!hasNestedPreset)
                {
                    if (hasTopEnabled)
                    {
                        preset.Enabled = topEnabled;
                        if (!hasExplicitLayerEnabled)
                        {
                            layerEnabled = topEnabled;
                        }
                    }

                    FinalizeParsedPreset(ref preset, in flags);
                }
                else if (!hasExplicitLayerEnabled && hasTopEnabled)
                {
                    layerEnabled = topEnabled;
                }

                layer = new VfxLayerData
                {
                    Preset = preset,
                    LocalOffset = localOffset,
                    Enabled = layerEnabled,
                };
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in compound VFX layer object.";
                return false;
            }

            if (reader.ValueTextEquals("localOffset"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadVec3(ref reader, out localOffset))
                {
                    error = "Invalid 'localOffset' in compound VFX layer.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("layerEnabled"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out layerEnabled))
                {
                    error = "Invalid 'layerEnabled' in compound VFX layer.";
                    return false;
                }

                hasExplicitLayerEnabled = true;
            }
            else if (reader.ValueTextEquals("enabled"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out topEnabled))
                {
                    error = "Invalid 'enabled' in compound VFX layer.";
                    return false;
                }

                hasTopEnabled = true;
            }
            else if (reader.ValueTextEquals("preset"u8))
            {
                if (!reader.Read() || !TryReadNestedPresetObject(ref reader, out preset, out error))
                {
                    return false;
                }

                hasNestedPreset = true;
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out FixedString64 layerName, out _))
                {
                    error = "Invalid 'name' in compound VFX layer.";
                    return false;
                }

                if (!hasNestedPreset)
                {
                    preset.Name = layerName;
                }
            }
            else
            {
                if (!TryReadPresetProperty(ref reader, ref preset, ref flags, out bool handled, out error))
                {
                    return false;
                }

                if (!handled)
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of compound VFX layer object.";
                        return false;
                    }

                    reader.Skip();
                }
            }
        }

        error = "Unterminated compound VFX layer object.";
        return false;
    }

    private static bool TryReadNestedPresetObject(ref Utf8JsonReader reader, out VfxPresetData preset, out string error)
    {
        preset = VfxPresetData.Default;
        error = string.Empty;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "'preset' in compound VFX layer must be a JSON object.";
            return false;
        }

        PresetParseFlags flags = default;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                FinalizeParsedPreset(ref preset, in flags);
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in VFX preset object.";
                return false;
            }

            if (reader.ValueTextEquals("schemaVersion"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int version) || version <= 0 || version > CurrentSchemaVersion)
                {
                    error = $"Unsupported VFX preset schemaVersion (expected 1..{CurrentSchemaVersion}).";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out preset.Name, out _))
                {
                    error = "Invalid 'name' in VFX preset JSON.";
                    return false;
                }
            }
            else
            {
                if (!TryReadPresetProperty(ref reader, ref preset, ref flags, out bool handled, out error))
                {
                    return false;
                }

                if (!handled)
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of VFX preset JSON.";
                        return false;
                    }

                    reader.Skip();
                }
            }
        }

        error = "Unterminated VFX preset object.";
        return false;
    }

    private static bool TryReadPresetProperty(
        ref Utf8JsonReader reader,
        ref VfxPresetData result,
        ref PresetParseFlags flags,
        out bool handled,
        out string error)
    {
        handled = true;
        error = string.Empty;

        if (reader.ValueTextEquals("textureName"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.TextureName, out _))
            {
                error = "Invalid 'textureName' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("spriteRegionName"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.SpriteRegionName, out _))
            {
                error = "Invalid 'spriteRegionName' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("customShaderName"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.CustomShaderName, out _))
            {
                error = "Invalid 'customShaderName' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("shape"u8))
        {
            if (!reader.Read() || !TryReadParticleShape(ref reader, out result.Shape))
            {
                error = "Invalid 'shape' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("blendMode"u8))
        {
            if (!reader.Read() || !TryReadParticleBlendMode(ref reader, out result.BlendMode))
            {
                error = "Invalid 'blendMode' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("enabled"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.Enabled))
            {
                error = "Invalid 'enabled' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("worldSpace"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.WorldSpace))
            {
                error = "Invalid 'worldSpace' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("stretchedBillboard"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.StretchedBillboard))
            {
                error = "Invalid 'stretchedBillboard' in VFX preset JSON.";
                return false;
            }

            flags.HasStretchedBillboard = 1;
        }
        else if (reader.ValueTextEquals("velocityStretchScale"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.VelocityStretchScale) || result.VelocityStretchScale < 0f)
            {
                error = "Invalid 'velocityStretchScale' in VFX preset JSON (must be >= 0).";
                return false;
            }

            flags.HasVelocityStretchScale = 1;
        }
        else if (reader.ValueTextEquals("atlasColumns"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int cols) || cols < 1 || cols > 255)
            {
                error = "Invalid 'atlasColumns' in VFX preset JSON (expected 1..255).";
                return false;
            }

            result.AtlasColumns = (byte)cols;
        }
        else if (reader.ValueTextEquals("atlasRows"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int rows) || rows < 1 || rows > 255)
            {
                error = "Invalid 'atlasRows' in VFX preset JSON (expected 1..255).";
                return false;
            }

            result.AtlasRows = (byte)rows;
        }
        else if (reader.ValueTextEquals("shapeExtents"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadVec3(ref reader, out result.ShapeExtents))
            {
                error = "Invalid 'shapeExtents' in VFX preset JSON.";
                return false;
            }

            if (result.ShapeExtents.X < 0f || result.ShapeExtents.Y < 0f || result.ShapeExtents.Z < 0f)
            {
                error = "'shapeExtents' components must be >= 0.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("baseDirection"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadVec3(ref reader, out result.BaseDirection))
            {
                error = "Invalid 'baseDirection' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("spreadAngleRad"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.SpreadAngleRad) || result.SpreadAngleRad < 0f)
            {
                error = "Invalid 'spreadAngleRad' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("emitRate"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.EmitRate) || result.EmitRate < 0f)
            {
                error = "Invalid 'emitRate' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("initialBurst"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out result.InitialBurst) || result.InitialBurst < 0)
            {
                error = "Invalid 'initialBurst' in VFX preset JSON (must be >= 0).";
                return false;
            }
        }
        else if (reader.ValueTextEquals("lifetimeMin"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.LifetimeMin) || result.LifetimeMin < 0f)
            {
                error = "Invalid 'lifetimeMin' in VFX preset JSON.";
                return false;
            }

            flags.HasLifetimeMin = 1;
        }
        else if (reader.ValueTextEquals("lifetimeMax"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.LifetimeMax) || result.LifetimeMax < 0f)
            {
                error = "Invalid 'lifetimeMax' in VFX preset JSON.";
                return false;
            }

            flags.HasLifetimeMax = 1;
        }
        else if (reader.ValueTextEquals("speedMin"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.SpeedMin))
            {
                error = "Invalid 'speedMin' in VFX preset JSON.";
                return false;
            }

            flags.HasSpeedMin = 1;
        }
        else if (reader.ValueTextEquals("speedMax"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.SpeedMax))
            {
                error = "Invalid 'speedMax' in VFX preset JSON.";
                return false;
            }

            flags.HasSpeedMax = 1;
        }
        else if (reader.ValueTextEquals("startSizeMin"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.StartSizeMin) || result.StartSizeMin < 0f)
            {
                error = "Invalid 'startSizeMin' in VFX preset JSON.";
                return false;
            }

            flags.HasStartSizeMin = 1;
        }
        else if (reader.ValueTextEquals("startSizeMax"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.StartSizeMax) || result.StartSizeMax < 0f)
            {
                error = "Invalid 'startSizeMax' in VFX preset JSON.";
                return false;
            }

            flags.HasStartSizeMax = 1;
        }
        else if (reader.ValueTextEquals("endSizeMin"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.EndSizeMin) || result.EndSizeMin < 0f)
            {
                error = "Invalid 'endSizeMin' in VFX preset JSON.";
                return false;
            }

            flags.HasEndSizeMin = 1;
        }
        else if (reader.ValueTextEquals("endSizeMax"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.EndSizeMax) || result.EndSizeMax < 0f)
            {
                error = "Invalid 'endSizeMax' in VFX preset JSON.";
                return false;
            }

            flags.HasEndSizeMax = 1;
        }
        else if (reader.ValueTextEquals("angularVelMin"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.AngularVelMin))
            {
                error = "Invalid 'angularVelMin' in VFX preset JSON.";
                return false;
            }

            flags.HasAngularVelMin = 1;
        }
        else if (reader.ValueTextEquals("angularVelMax"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.AngularVelMax))
            {
                error = "Invalid 'angularVelMax' in VFX preset JSON.";
                return false;
            }

            flags.HasAngularVelMax = 1;
        }
        else if (reader.ValueTextEquals("startRotationMin"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.StartRotationMin))
            {
                error = "Invalid 'startRotationMin' in VFX preset JSON.";
                return false;
            }

            flags.HasStartRotationMin = 1;
        }
        else if (reader.ValueTextEquals("startRotationMax"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.StartRotationMax))
            {
                error = "Invalid 'startRotationMax' in VFX preset JSON.";
                return false;
            }

            flags.HasStartRotationMax = 1;
        }
        else if (reader.ValueTextEquals("gravity"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadVec3(ref reader, out result.Gravity))
            {
                error = "Invalid 'gravity' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("drag"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.Drag) || result.Drag < 0f)
            {
                error = "Invalid 'drag' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("turbulence"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.Turbulence) || result.Turbulence < 0f)
            {
                error = "Invalid 'turbulence' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("startColor"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadColorF(ref reader, out result.StartColor))
            {
                error = "Invalid 'startColor' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("endColor"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadColorF(ref reader, out result.EndColor))
            {
                error = "Invalid 'endColor' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("layerMask"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadUInt32(ref reader, out result.LayerMask))
            {
                error = "Invalid 'layerMask' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("seed"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadUInt32(ref reader, out result.Seed))
            {
                error = "Invalid 'seed' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("baseUvRect"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadVec4(ref reader, out result.BaseUvRect))
            {
                error = "Invalid 'baseUvRect' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("flipbookMode"u8))
        {
            if (!reader.Read() || !TryReadFlipbookMode(ref reader, out result.FlipbookMode))
            {
                error = "Invalid 'flipbookMode' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("flipbookRandomStart"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.FlipbookRandomStart))
            {
                error = "Invalid 'flipbookRandomStart' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("flipbookBlend"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.FlipbookBlend))
            {
                error = "Invalid 'flipbookBlend' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("flipbookFrameCount"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int fc) || fc < 0 || fc > ushort.MaxValue)
            {
                error = "Invalid 'flipbookFrameCount' in VFX preset JSON (expected 0..65535).";
                return false;
            }

            result.FlipbookFrameCount = (ushort)fc;
        }
        else if (reader.ValueTextEquals("flipbookFps"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.FlipbookFps) || result.FlipbookFps < 0f)
            {
                error = "Invalid 'flipbookFps' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("duration"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.Duration) || result.Duration < 0f)
            {
                error = "Invalid 'duration' in VFX preset JSON (must be >= 0).";
                return false;
            }
        }
        else if (reader.ValueTextEquals("looping"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.Looping))
            {
                error = "Invalid 'looping' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("startDelay"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.StartDelay) || result.StartDelay < 0f)
            {
                error = "Invalid 'startDelay' in VFX preset JSON (must be >= 0).";
                return false;
            }
        }
        else if (reader.ValueTextEquals("prewarm"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.Prewarm))
            {
                error = "Invalid 'prewarm' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("rateOverDistance"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out result.RateOverDistance) || result.RateOverDistance < 0f)
            {
                error = "Invalid 'rateOverDistance' in VFX preset JSON (must be >= 0).";
                return false;
            }
        }
        else if (reader.ValueTextEquals("perEmitterMaxParticles"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out result.PerEmitterMaxParticles) || result.PerEmitterMaxParticles < 0)
            {
                error = "Invalid 'perEmitterMaxParticles' in VFX preset JSON (must be >= 0).";
                return false;
            }
        }
        else if (reader.ValueTextEquals("customParams"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadVec4(ref reader, out result.CustomParams))
            {
                error = "Invalid 'customParams' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("useColorGradient"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.UseColorGradient))
            {
                error = "Invalid 'useColorGradient' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("colorGradient"u8))
        {
            if (!reader.Read() || !TryReadColorGradient(ref reader, out result.ColorGradient, out error))
            {
                return false;
            }

            flags.HasColorGradient = 1;
        }
        else if (reader.ValueTextEquals("useSizeCurve"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.UseSizeCurve))
            {
                error = "Invalid 'useSizeCurve' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("sizeCurve"u8))
        {
            if (!reader.Read() || !TryReadFloatCurve(ref reader, out result.SizeCurve, out error))
            {
                return false;
            }
        }
        else if (reader.ValueTextEquals("useSpeedCurve"u8))
        {
            if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out result.UseSpeedCurve))
            {
                error = "Invalid 'useSpeedCurve' in VFX preset JSON.";
                return false;
            }
        }
        else if (reader.ValueTextEquals("speedCurve"u8))
        {
            if (!reader.Read() || !TryReadFloatCurve(ref reader, out result.SpeedCurve, out error))
            {
                return false;
            }
        }
        else if (reader.ValueTextEquals("bursts"u8))
        {
            if (!reader.Read() || !TryReadBursts(ref reader, out result.Bursts, out result.BurstCount, out error))
            {
                return false;
            }
        }
        else
        {
            handled = false;
        }

        return true;
    }

    private static void FinalizeParsedPreset(ref VfxPresetData result, in PresetParseFlags flags)
    {
        NormalizeMinMax(ref result.LifetimeMin, ref result.LifetimeMax, flags.HasLifetimeMin != 0, flags.HasLifetimeMax != 0);
        NormalizeMinMax(ref result.SpeedMin, ref result.SpeedMax, flags.HasSpeedMin != 0, flags.HasSpeedMax != 0);
        NormalizeMinMax(ref result.StartSizeMin, ref result.StartSizeMax, flags.HasStartSizeMin != 0, flags.HasStartSizeMax != 0);
        NormalizeMinMax(ref result.EndSizeMin, ref result.EndSizeMax, flags.HasEndSizeMin != 0, flags.HasEndSizeMax != 0);
        NormalizeMinMax(ref result.AngularVelMin, ref result.AngularVelMax, flags.HasAngularVelMin != 0, flags.HasAngularVelMax != 0);
        NormalizeMinMax(ref result.StartRotationMin, ref result.StartRotationMax, flags.HasStartRotationMin != 0, flags.HasStartRotationMax != 0);

        if (flags.HasVelocityStretchScale != 0)
        {
            result.StretchedBillboard = (byte)(result.VelocityStretchScale > 0f ? 1 : 0);
        }
        else if (flags.HasStretchedBillboard != 0)
        {
            result.VelocityStretchScale = result.StretchedBillboard != 0 ? ParticleSystem.DefaultVelocityStretchScale : 0f;
        }

        if (flags.HasColorGradient == 0)
        {
            result.ColorGradient = ColorGradient8.DefaultTwoStop(result.StartColor, result.EndColor);
        }
    }

    private static void WritePresetObject(Utf8JsonWriter writer, in VfxPresetData preset, bool writeSchemaVersion)
    {
        float effectiveStretch = (float.IsFinite(preset.VelocityStretchScale) && preset.VelocityStretchScale > 0f)
            ? preset.VelocityStretchScale
            : (preset.StretchedBillboard != 0 ? ParticleSystem.DefaultVelocityStretchScale : 0f);

        writer.WriteStartObject();
        if (writeSchemaVersion)
        {
            writer.WriteNumber("schemaVersion"u8, CurrentSchemaVersion);
        }

        AuthoringJsonHelper.WriteFixedString64(writer, "name"u8, in preset.Name);
        AuthoringJsonHelper.WriteFixedString256(writer, "textureName"u8, in preset.TextureName);
        AuthoringJsonHelper.WriteFixedString256(writer, "spriteRegionName"u8, in preset.SpriteRegionName);
        AuthoringJsonHelper.WriteFixedString256(writer, "customShaderName"u8, in preset.CustomShaderName);

        writer.WriteString("shape"u8, ParticleShapeToUtf8(preset.Shape));
        writer.WriteString("blendMode"u8, ParticleBlendModeToUtf8(preset.BlendMode));
        writer.WriteBoolean("enabled"u8, preset.Enabled != 0);
        writer.WriteBoolean("worldSpace"u8, preset.WorldSpace != 0);
        writer.WriteBoolean("stretchedBillboard"u8, effectiveStretch > 0f);
        writer.WriteNumber("velocityStretchScale"u8, AuthoringJsonHelper.SafeFloat(effectiveStretch));
        writer.WriteNumber("atlasColumns"u8, preset.AtlasColumns > 0 ? preset.AtlasColumns : 1);
        writer.WriteNumber("atlasRows"u8, preset.AtlasRows > 0 ? preset.AtlasRows : 1);

        AuthoringJsonHelper.WriteVec3(writer, "shapeExtents"u8, preset.ShapeExtents);
        AuthoringJsonHelper.WriteVec3(writer, "baseDirection"u8, preset.BaseDirection);
        writer.WriteNumber("spreadAngleRad"u8, AuthoringJsonHelper.SafeFloat(preset.SpreadAngleRad));
        writer.WriteNumber("emitRate"u8, AuthoringJsonHelper.SafeFloat(preset.EmitRate));
        writer.WriteNumber("initialBurst"u8, preset.InitialBurst < 0 ? 0 : preset.InitialBurst);

        writer.WriteNumber("lifetimeMin"u8, AuthoringJsonHelper.SafeFloat(preset.LifetimeMin));
        writer.WriteNumber("lifetimeMax"u8, AuthoringJsonHelper.SafeFloat(preset.LifetimeMax));
        writer.WriteNumber("speedMin"u8, AuthoringJsonHelper.SafeFloat(preset.SpeedMin));
        writer.WriteNumber("speedMax"u8, AuthoringJsonHelper.SafeFloat(preset.SpeedMax));
        writer.WriteNumber("startSizeMin"u8, AuthoringJsonHelper.SafeFloat(preset.StartSizeMin));
        writer.WriteNumber("startSizeMax"u8, AuthoringJsonHelper.SafeFloat(preset.StartSizeMax));
        writer.WriteNumber("endSizeMin"u8, AuthoringJsonHelper.SafeFloat(preset.EndSizeMin));
        writer.WriteNumber("endSizeMax"u8, AuthoringJsonHelper.SafeFloat(preset.EndSizeMax));
        writer.WriteNumber("angularVelMin"u8, AuthoringJsonHelper.SafeFloat(preset.AngularVelMin));
        writer.WriteNumber("angularVelMax"u8, AuthoringJsonHelper.SafeFloat(preset.AngularVelMax));
        writer.WriteNumber("startRotationMin"u8, AuthoringJsonHelper.SafeFloat(preset.StartRotationMin));
        writer.WriteNumber("startRotationMax"u8, AuthoringJsonHelper.SafeFloat(preset.StartRotationMax));

        AuthoringJsonHelper.WriteVec3(writer, "gravity"u8, preset.Gravity);
        writer.WriteNumber("drag"u8, AuthoringJsonHelper.SafeFloat(preset.Drag));
        writer.WriteNumber("turbulence"u8, AuthoringJsonHelper.SafeFloat(preset.Turbulence));

        AuthoringJsonHelper.WriteColorF(writer, "startColor"u8, preset.StartColor);
        AuthoringJsonHelper.WriteColorF(writer, "endColor"u8, preset.EndColor);
        writer.WriteNumber("layerMask"u8, preset.LayerMask);
        writer.WriteNumber("seed"u8, preset.Seed);

        AuthoringJsonHelper.WriteVec4(writer, "baseUvRect"u8, preset.BaseUvRect);
        writer.WriteString("flipbookMode"u8, FlipbookModeToUtf8(preset.FlipbookMode));
        writer.WriteBoolean("flipbookRandomStart"u8, preset.FlipbookRandomStart != 0);
        writer.WriteBoolean("flipbookBlend"u8, preset.FlipbookBlend != 0);
        writer.WriteNumber("flipbookFrameCount"u8, preset.FlipbookFrameCount);
        writer.WriteNumber("flipbookFps"u8, AuthoringJsonHelper.SafeFloat(preset.FlipbookFps));

        writer.WriteNumber("duration"u8, AuthoringJsonHelper.SafeFloat(preset.Duration < 0f ? 0f : preset.Duration));
        writer.WriteBoolean("looping"u8, preset.Looping != 0);
        writer.WriteNumber("startDelay"u8, AuthoringJsonHelper.SafeFloat(preset.StartDelay < 0f ? 0f : preset.StartDelay));
        writer.WriteBoolean("prewarm"u8, preset.Prewarm != 0);
        writer.WriteNumber("rateOverDistance"u8, AuthoringJsonHelper.SafeFloat(preset.RateOverDistance < 0f ? 0f : preset.RateOverDistance));
        writer.WriteNumber("perEmitterMaxParticles"u8, preset.PerEmitterMaxParticles < 0 ? 0 : preset.PerEmitterMaxParticles);
        AuthoringJsonHelper.WriteVec4(writer, "customParams"u8, preset.CustomParams);

        writer.WriteBoolean("useColorGradient"u8, preset.UseColorGradient != 0);
        if (preset.ColorGradient.Count > 0)
        {
            writer.WritePropertyName("colorGradient"u8);
            WriteColorGradient(writer, in preset.ColorGradient);
        }

        writer.WriteBoolean("useSizeCurve"u8, preset.UseSizeCurve != 0);
        if (preset.SizeCurve.Count > 0)
        {
            writer.WritePropertyName("sizeCurve"u8);
            WriteFloatCurve(writer, in preset.SizeCurve);
        }

        writer.WriteBoolean("useSpeedCurve"u8, preset.UseSpeedCurve != 0);
        if (preset.SpeedCurve.Count > 0)
        {
            writer.WritePropertyName("speedCurve"u8);
            WriteFloatCurve(writer, in preset.SpeedCurve);
        }

        if (preset.BurstCount > 0)
        {
            int burstCount = preset.BurstCount > ParticleBurstEvent.MaxBursts ? ParticleBurstEvent.MaxBursts : preset.BurstCount;
            writer.WriteStartArray("bursts"u8);
            for (int b = 0; b < burstCount; b++)
            {
                ParticleBurstEvent ev = Unsafe.Add(ref Unsafe.AsRef(in preset.Bursts[0]), b);
                writer.WriteStartObject();
                writer.WriteNumber("time"u8, AuthoringJsonHelper.SafeFloat(ev.Time < 0f ? 0f : ev.Time));
                writer.WriteNumber("count"u8, ev.Count < 0 ? 0 : ev.Count);
                writer.WriteNumber("cycles"u8, ev.Cycles < 0 ? 0 : ev.Cycles);
                writer.WriteNumber("interval"u8, AuthoringJsonHelper.SafeFloat(ev.Interval < 0f ? 0f : ev.Interval));
                writer.WriteNumber("probability"u8, AuthoringJsonHelper.SafeFloat(DetMath.Clamp01(ev.Probability), 1f));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static bool TryReadColorGradient(ref Utf8JsonReader r, out ColorGradient8 gradient, out string error)
    {
        gradient = default;
        error = string.Empty;

        if (r.TokenType == JsonTokenType.StartObject)
        {
            bool readStops = false;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    if (readStops)
                    {
                        gradient.SortByTime();
                    }

                    return true;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in 'colorGradient' object.";
                    return false;
                }

                if (r.ValueTextEquals("stops"u8))
                {
                    if (!r.Read() || !TryReadColorGradientStopsArray(ref r, ref gradient, out error))
                    {
                        return false;
                    }

                    readStops = true;
                }
                else
                {
                    if (!r.Read())
                    {
                        error = "Unexpected end of 'colorGradient' object.";
                        return false;
                    }

                    r.Skip();
                }
            }

            error = "Unterminated 'colorGradient' object.";
            return false;
        }

        if (r.TokenType == JsonTokenType.StartArray)
        {
            if (!TryReadColorGradientStopsArray(ref r, ref gradient, out error))
            {
                return false;
            }

            gradient.SortByTime();
            return true;
        }

        error = "'colorGradient' must be a JSON array or object.";
        return false;
    }

    private static bool TryReadColorGradientStopsArray(ref Utf8JsonReader r, ref ColorGradient8 gradient, out string error)
    {
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartArray)
        {
            error = "'colorGradient' stops must be a JSON array.";
            return false;
        }

        int count = 0;
        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndArray)
            {
                gradient.Count = count;
                return true;
            }

            if (count >= ColorGradient8.MaxStops)
            {
                error = $"Color gradient stop count exceeds maximum supported ({ColorGradient8.MaxStops}).";
                return false;
            }

            if (r.TokenType != JsonTokenType.StartObject)
            {
                error = "Each color gradient stop must be a JSON object.";
                return false;
            }

            float time = 0f;
            ColorF color = ColorF.White;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in color gradient stop object.";
                    return false;
                }

                if (r.ValueTextEquals("time"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out time) || time < 0f || time > 1f)
                    {
                        error = "Invalid 'time' in color gradient stop (expected 0..1).";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("color"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadColorF(ref r, out color))
                    {
                        error = "Invalid 'color' in color gradient stop.";
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        error = "Unexpected end of color gradient stop.";
                        return false;
                    }

                    r.Skip();
                }
            }

            gradient.Stops[count] = new ColorGradientStop
            {
                Time = time,
                Color = color.ToVec4(),
            };
            count++;
        }

        error = "Unterminated 'colorGradient' array.";
        return false;
    }

    private static void WriteColorGradient(Utf8JsonWriter w, in ColorGradient8 gradient)
    {
        ColorGradient8 sorted = gradient;
        sorted.SortByTime();
        int count = sorted.Count;
        w.WriteStartArray();
        for (int i = 0; i < count; i++)
        {
            ColorGradientStop stop = sorted.GetStop(i);
            w.WriteStartObject();
            w.WriteNumber("time"u8, AuthoringJsonHelper.SafeFloat(DetMath.Clamp01(stop.Time)));
            AuthoringJsonHelper.WriteVec4(w, "color"u8, stop.Color);
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    private static bool TryReadFloatCurve(ref Utf8JsonReader r, out FloatCurve8 curve, out string error)
    {
        curve = default;
        error = string.Empty;

        if (r.TokenType == JsonTokenType.StartArray)
        {
            if (!TryReadFloatCurveKeysArray(ref r, ref curve, out error))
            {
                return false;
            }

            curve.SortByTime();
            return true;
        }

        if (r.TokenType == JsonTokenType.StartObject)
        {
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    curve.SortByTime();
                    return true;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in float curve object.";
                    return false;
                }

                if (r.ValueTextEquals("interpMode"u8))
                {
                    if (!r.Read() || !TryReadFloatCurveInterpMode(ref r, out curve.InterpMode))
                    {
                        error = "Invalid 'interpMode' in float curve.";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("keys"u8))
                {
                    if (!r.Read() || !TryReadFloatCurveKeysArray(ref r, ref curve, out error))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        error = "Unexpected end of float curve object.";
                        return false;
                    }

                    r.Skip();
                }
            }

            error = "Unterminated float curve object.";
            return false;
        }

        error = "Float curve must be a JSON object or array.";
        return false;
    }

    private static bool TryReadFloatCurveKeysArray(ref Utf8JsonReader r, ref FloatCurve8 curve, out string error)
    {
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartArray)
        {
            error = "Float curve 'keys' must be a JSON array.";
            return false;
        }

        int count = 0;
        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndArray)
            {
                curve.Count = count;
                return true;
            }

            if (count >= FloatCurve8.MaxKeys)
            {
                error = $"Float curve key count exceeds maximum supported ({FloatCurve8.MaxKeys}).";
                return false;
            }

            if (r.TokenType != JsonTokenType.StartObject)
            {
                error = "Each float curve key must be a JSON object.";
                return false;
            }

            float time = 0f;
            float value = 1f;
            float inTan = 0f;
            float outTan = 0f;

            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in float curve key object.";
                    return false;
                }

                if (r.ValueTextEquals("time"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out time) || time < 0f || time > 1f)
                    {
                        error = "Invalid 'time' in float curve key (expected 0..1).";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("value"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out value))
                    {
                        error = "Invalid 'value' in float curve key.";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("inTangent"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out inTan))
                    {
                        error = "Invalid 'inTangent' in float curve key.";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("outTangent"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out outTan))
                    {
                        error = "Invalid 'outTangent' in float curve key.";
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        error = "Unexpected end of float curve key.";
                        return false;
                    }

                    r.Skip();
                }
            }

            curve.Keys[count] = new FloatCurveKey
            {
                Time = time,
                Value = value,
                InTangent = inTan,
                OutTangent = outTan,
            };
            count++;
        }

        error = "Unterminated float curve 'keys' array.";
        return false;
    }

    private static void WriteFloatCurve(Utf8JsonWriter w, in FloatCurve8 curve)
    {
        FloatCurve8 sorted = curve;
        sorted.SortByTime();
        int count = sorted.Count;
        w.WriteStartObject();
        w.WriteString("interpMode"u8, FloatCurveInterpModeToUtf8(sorted.InterpMode));
        w.WriteStartArray("keys"u8);
        for (int i = 0; i < count; i++)
        {
            FloatCurveKey key = sorted.GetKey(i);
            w.WriteStartObject();
            w.WriteNumber("time"u8, AuthoringJsonHelper.SafeFloat(DetMath.Clamp01(key.Time)));
            w.WriteNumber("value"u8, AuthoringJsonHelper.SafeFloat(key.Value));
            w.WriteNumber("inTangent"u8, AuthoringJsonHelper.SafeFloat(key.InTangent));
            w.WriteNumber("outTangent"u8, AuthoringJsonHelper.SafeFloat(key.OutTangent));
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static bool TryReadFloatCurveInterpMode(ref Utf8JsonReader r, out FloatCurveInterpMode value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)FloatCurveInterpMode.Linear && num <= (int)FloatCurveInterpMode.Step)
            {
                value = (FloatCurveInterpMode)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Linear"u8))
            {
                value = FloatCurveInterpMode.Linear;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Smooth"u8))
            {
                value = FloatCurveInterpMode.Smooth;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Step"u8))
            {
                value = FloatCurveInterpMode.Step;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> FloatCurveInterpModeToUtf8(FloatCurveInterpMode mode) => mode switch
    {
        FloatCurveInterpMode.Linear => "Linear"u8,
        FloatCurveInterpMode.Smooth => "Smooth"u8,
        FloatCurveInterpMode.Step => "Step"u8,
        _ => "Linear"u8,
    };

    private static bool TryReadBursts(ref Utf8JsonReader r, out ParticleBurstBuffer8 bursts, out int burstCount, out string error)
    {
        bursts = default;
        burstCount = 0;
        error = string.Empty;

        if (r.TokenType != JsonTokenType.StartArray)
        {
            error = "'bursts' in VFX preset JSON must be an array.";
            return false;
        }

        int count = 0;
        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndArray)
            {
                burstCount = count;
                return true;
            }

            if (count >= ParticleBurstEvent.MaxBursts)
            {
                error = $"VFX burst count exceeds maximum supported ({ParticleBurstEvent.MaxBursts}).";
                return false;
            }

            if (r.TokenType != JsonTokenType.StartObject)
            {
                error = "Each entry in 'bursts' must be a JSON object.";
                return false;
            }

            ParticleBurstEvent ev = new ParticleBurstEvent
            {
                Time = 0f,
                Count = 0,
                Cycles = 1,
                Interval = 0f,
                Probability = 1f,
            };

            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in VFX burst object.";
                    return false;
                }

                if (r.ValueTextEquals("time"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out ev.Time) || ev.Time < 0f)
                    {
                        error = "Invalid 'time' in VFX burst (must be >= 0).";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("count"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out ev.Count) || ev.Count < 0)
                    {
                        error = "Invalid 'count' in VFX burst (must be >= 0).";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("cycles"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out ev.Cycles) || ev.Cycles < 0)
                    {
                        error = "Invalid 'cycles' in VFX burst (must be >= 0).";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("interval"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out ev.Interval) || ev.Interval < 0f)
                    {
                        error = "Invalid 'interval' in VFX burst (must be >= 0).";
                        return false;
                    }
                }
                else if (r.ValueTextEquals("probability"u8))
                {
                    if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out ev.Probability) || ev.Probability < 0f || ev.Probability > 1f)
                    {
                        error = "Invalid 'probability' in VFX burst (expected 0..1).";
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        error = "Unexpected end of VFX burst object.";
                        return false;
                    }

                    r.Skip();
                }
            }

            bursts[count] = ev;
            count++;
        }

        error = "Unterminated 'bursts' array in VFX preset JSON.";
        return false;
    }

    private static void NormalizeMinMax(ref float minVal, ref float maxVal, bool minExplicit, bool maxExplicit)
    {
        if (maxVal < minVal)
        {
            if (maxExplicit && !minExplicit)
            {
                minVal = maxVal;
            }
            else if (minExplicit && !maxExplicit)
            {
                maxVal = minVal;
            }
            else
            {
                float tmp = minVal;
                minVal = maxVal;
                maxVal = tmp;
            }
        }
    }

    private static bool TryReadParticleShape(ref Utf8JsonReader r, out ParticleShape value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)ParticleShape.Point && num <= (int)ParticleShape.CircleXZ)
            {
                value = (ParticleShape)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Point"u8))
            {
                value = ParticleShape.Point;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Sphere"u8))
            {
                value = ParticleShape.Sphere;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Box"u8))
            {
                value = ParticleShape.Box;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Cone"u8))
            {
                value = ParticleShape.Cone;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "CircleXZ"u8))
            {
                value = ParticleShape.CircleXZ;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> ParticleShapeToUtf8(ParticleShape shape) => shape switch
    {
        ParticleShape.Point => "Point"u8,
        ParticleShape.Sphere => "Sphere"u8,
        ParticleShape.Box => "Box"u8,
        ParticleShape.Cone => "Cone"u8,
        ParticleShape.CircleXZ => "CircleXZ"u8,
        _ => "Cone"u8,
    };

    private static bool TryReadParticleBlendMode(ref Utf8JsonReader r, out ParticleBlendMode value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)ParticleBlendMode.Alpha && num <= (int)ParticleBlendMode.Additive)
            {
                value = (ParticleBlendMode)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Alpha"u8))
            {
                value = ParticleBlendMode.Alpha;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Additive"u8))
            {
                value = ParticleBlendMode.Additive;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> ParticleBlendModeToUtf8(ParticleBlendMode mode) => mode switch
    {
        ParticleBlendMode.Alpha => "Alpha"u8,
        ParticleBlendMode.Additive => "Additive"u8,
        _ => "Additive"u8,
    };

    private static bool TryReadFlipbookMode(ref Utf8JsonReader r, out ParticleFlipbookMode value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)ParticleFlipbookMode.OverLifetime && num <= (int)ParticleFlipbookMode.RandomStatic)
            {
                value = (ParticleFlipbookMode)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "OverLifetime"u8))
            {
                value = ParticleFlipbookMode.OverLifetime;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Loop"u8))
            {
                value = ParticleFlipbookMode.Loop;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Hold"u8))
            {
                value = ParticleFlipbookMode.Hold;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "PingPong"u8))
            {
                value = ParticleFlipbookMode.PingPong;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "RandomStatic"u8))
            {
                value = ParticleFlipbookMode.RandomStatic;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> FlipbookModeToUtf8(ParticleFlipbookMode mode) => mode switch
    {
        ParticleFlipbookMode.OverLifetime => "OverLifetime"u8,
        ParticleFlipbookMode.Loop => "Loop"u8,
        ParticleFlipbookMode.Hold => "Hold"u8,
        ParticleFlipbookMode.PingPong => "PingPong"u8,
        ParticleFlipbookMode.RandomStatic => "RandomStatic"u8,
        _ => "OverLifetime"u8,
    };
}

/// <summary>
/// Zero-reflection JSON loader, writer, and applier for <see cref="LookPresetData"/>.
/// </summary>
public static unsafe class LookDataSystem
{
    public const int CurrentSchemaVersion = 1;

    public static bool TryLoadFromBytes(ReadOnlySpan<byte> jsonUtf8, out LookPresetData preset, out string error)
    {
        preset = default;
        error = string.Empty;

        ReadOnlySpan<byte> span = AuthoringJsonHelper.StripUtf8Bom(jsonUtf8);
        if (span.IsEmpty)
        {
            error = "Look preset JSON is empty.";
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Look preset JSON root must be an object.";
                return false;
            }

            LookPresetData result = LookPresetData.Default;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in Look preset JSON object.";
                    return false;
                }

                if (reader.ValueTextEquals("schemaVersion"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int version) || version <= 0 || version > CurrentSchemaVersion)
                    {
                        error = $"Unsupported Look preset schemaVersion (expected 1..{CurrentSchemaVersion}).";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("name"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out result.Name, out _))
                    {
                        error = "Invalid 'name' in Look preset JSON.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("customPostFxShaderName"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.CustomPostFxShaderName, out _))
                    {
                        error = "Invalid 'customPostFxShaderName' in Look preset JSON.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("lighting"u8))
                {
                    if (!reader.Read() || !TryReadSceneLighting(ref reader, ref result.Lighting, out error))
                    {
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("postFx"u8))
                {
                    if (!reader.Read() || !TryReadPostFxSettings(ref reader, ref result.PostFx, out error))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of Look preset JSON.";
                        return false;
                    }

                    reader.Skip();
                }
            }

            if (!AuthoringJsonHelper.EnsureNoTrailingTokens(ref reader, out error))
            {
                return false;
            }

            result.PostFx.CustomShader = ShaderHandle.Invalid;
            preset = result;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidDataException)
        {
            preset = default;
            error = $"Failed to parse Look preset JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryLoadFromFile(string path, out LookPresetData preset, out string error)
    {
        preset = default;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Look preset file path is null or empty.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"Look preset file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryLoadFromBytes(bytes, out preset, out error);
        }
        catch (Exception ex)
        {
            error = $"Failed to read Look preset file '{path}': {ex.Message}";
            return false;
        }
    }

    public static byte[] SerializeToUtf8(in LookPresetData preset, bool indented = true)
    {
        var buffer = new ArrayBufferWriter<byte>(1536);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion"u8, CurrentSchemaVersion);
            AuthoringJsonHelper.WriteFixedString64(writer, "name"u8, in preset.Name);
            AuthoringJsonHelper.WriteFixedString256(writer, "customPostFxShaderName"u8, in preset.CustomPostFxShaderName);

            writer.WritePropertyName("lighting"u8);
            WriteSceneLighting(writer, in preset.Lighting);

            writer.WritePropertyName("postFx"u8);
            WritePostFxSettings(writer, in preset.PostFx);

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static void SaveToFile(string path, in LookPresetData preset, bool indented = true)
    {
        byte[] bytes = SerializeToUtf8(in preset, indented);
        AuthoringJsonHelper.AtomicWriteAllBytes(path, bytes);
    }

    /// <summary>
    /// Applies a loaded <see cref="LookPresetData"/> onto <see cref="SceneLighting"/> and <see cref="PostFxSettings"/> (0 GC).
    /// </summary>
    public static void ApplyTo(in LookPresetData preset, out SceneLighting lighting, out PostFxSettings postFx)
    {
        lighting = preset.Lighting;
        postFx = preset.PostFx;
        postFx.CustomShader = ShaderHandle.Invalid;
    }

    /// <summary>
    /// Applies a loaded <see cref="LookPresetData"/> onto <see cref="SceneLighting"/> and <see cref="PostFxSettings"/>,
    /// resolving <see cref="LookPresetData.CustomPostFxShaderName"/> against <paramref name="gpu"/> when non-null (0 GC).
    /// </summary>
    public static void ApplyTo(in LookPresetData preset, GpuContext* gpu, out SceneLighting lighting, out PostFxSettings postFx)
    {
        lighting = preset.Lighting;
        postFx = preset.PostFx;
        postFx.CustomShader = AuthoringJsonHelper.ResolveShaderByName(gpu, in preset.CustomPostFxShaderName, ShaderVertexLayout.FullscreenPostFx);
    }

    private static bool TryReadSceneLighting(ref Utf8JsonReader r, ref SceneLighting lighting, out string error)
    {
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartObject)
        {
            error = "'lighting' must be a JSON object.";
            return false;
        }

        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (r.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in 'lighting' object.";
                return false;
            }

            if (r.ValueTextEquals("sunDirection"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out Vec3 dir))
                {
                    error = "Invalid 'lighting.sunDirection'.";
                    return false;
                }

                float lenSq = dir.LengthSq();
                if (lenSq <= 1e-8f)
                {
                    error = "'lighting.sunDirection' cannot be a zero vector.";
                    return false;
                }

                if (DetMath.Abs(lenSq - 1f) > 1e-4f)
                {
                    dir = dir.Normalized();
                }

                lighting.SunDirection = dir;
            }
            else if (r.ValueTextEquals("sunIntensity"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out lighting.SunIntensity) || lighting.SunIntensity < 0f)
                {
                    error = "Invalid 'lighting.sunIntensity'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("sunColor"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadColorF(ref r, out lighting.SunColor))
                {
                    error = "Invalid 'lighting.sunColor'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("ambientSky"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadColorF(ref r, out lighting.AmbientSky))
                {
                    error = "Invalid 'lighting.ambientSky'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("ambientGround"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadColorF(ref r, out lighting.AmbientGround))
                {
                    error = "Invalid 'lighting.ambientGround'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("fogColor"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadColorF(ref r, out lighting.FogColor))
                {
                    error = "Invalid 'lighting.fogColor'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("fogDensity"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out lighting.FogDensity) || lighting.FogDensity < 0f)
                {
                    error = "Invalid 'lighting.fogDensity'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("pointLights"u8))
            {
                if (!r.Read() || r.TokenType != JsonTokenType.StartArray)
                {
                    error = "'lighting.pointLights' must be an array.";
                    return false;
                }

                lighting.PointLightPos0 = default;
                lighting.PointLightPos1 = default;
                lighting.PointLightPos2 = default;
                lighting.PointLightPos3 = default;
                lighting.PointLightColor0 = default;
                lighting.PointLightColor1 = default;
                lighting.PointLightColor2 = default;
                lighting.PointLightColor3 = default;

                int seqIdx = 0;
                uint usedSlotMask = 0u;
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    if (r.TokenType != JsonTokenType.StartObject)
                    {
                        error = "Each entry in 'lighting.pointLights' must be an object.";
                        return false;
                    }

                    int explicitIdx = -1;
                    Vec3 pos = Vec3.Zero;
                    float radius = 0f;
                    ColorF color = ColorF.White;
                    float intensity = 0f;

                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                    {
                        if (r.TokenType != JsonTokenType.PropertyName)
                        {
                            error = "Unexpected token in point light object.";
                            return false;
                        }

                        if (r.ValueTextEquals("index"u8))
                        {
                            if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out explicitIdx) || explicitIdx < 0 || explicitIdx >= 4)
                            {
                                error = "Invalid point light 'index' (expected 0..3).";
                                return false;
                            }
                        }
                        else if (r.ValueTextEquals("position"u8))
                        {
                            if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out pos))
                            {
                                error = "Invalid point light 'position'.";
                                return false;
                            }
                        }
                        else if (r.ValueTextEquals("radius"u8))
                        {
                            if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out radius) || radius < 0f)
                            {
                                error = "Invalid point light 'radius'.";
                                return false;
                            }
                        }
                        else if (r.ValueTextEquals("color"u8))
                        {
                            if (!r.Read() || !AuthoringJsonHelper.TryReadColorF(ref r, out color))
                            {
                                error = "Invalid point light 'color'.";
                                return false;
                            }
                        }
                        else if (r.ValueTextEquals("intensity"u8))
                        {
                            if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out intensity) || intensity < 0f)
                            {
                                error = "Invalid point light 'intensity'.";
                                return false;
                            }
                        }
                        else
                        {
                            if (!r.Read())
                            {
                                error = "Unexpected end of point light object.";
                                return false;
                            }

                            r.Skip();
                        }
                    }

                    int slot = explicitIdx >= 0 ? explicitIdx : seqIdx;
                    if (seqIdx >= 4 || slot < 0 || slot >= 4)
                    {
                        error = "Point light count exceeds maximum supported (4).";
                        return false;
                    }

                    uint slotBit = 1u << slot;
                    if ((usedSlotMask & slotBit) != 0u)
                    {
                        error = $"Duplicate point light slot index {slot} in 'lighting.pointLights'.";
                        return false;
                    }

                    usedSlotMask |= slotBit;
                    lighting.SetPointLight(slot, pos, radius, color, intensity);
                    seqIdx++;
                }
            }
            else if (r.ValueTextEquals("shadowCenter"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec3(ref r, out lighting.ShadowCenter))
                {
                    error = "Invalid 'lighting.shadowCenter'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("shadowDistance"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out lighting.ShadowDistance) || lighting.ShadowDistance < 0f)
                {
                    error = "Invalid 'lighting.shadowDistance'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("shadowBias"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out lighting.ShadowBias) || lighting.ShadowBias < 0f)
                {
                    error = "Invalid 'lighting.shadowBias'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("shadowNormalBias"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out lighting.ShadowNormalBias) || lighting.ShadowNormalBias < 0f)
                {
                    error = "Invalid 'lighting.shadowNormalBias'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("shadowStrength"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out lighting.ShadowStrength) || lighting.ShadowStrength < 0f)
                {
                    error = "Invalid 'lighting.shadowStrength'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("shadowMapSize"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadUInt32(ref r, out uint mapSize) || mapSize == 0u || mapSize > 16384u)
                {
                    error = "Invalid 'lighting.shadowMapSize' (expected 1..16384).";
                    return false;
                }

                lighting.ShadowMapSize = mapSize;
            }
            else if (r.ValueTextEquals("shadowsEnabled"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref r, out lighting.ShadowsEnabled))
                {
                    error = "Invalid 'lighting.shadowsEnabled'.";
                    return false;
                }
            }
            else
            {
                if (!r.Read())
                {
                    error = "Unexpected end of 'lighting' object.";
                    return false;
                }

                r.Skip();
            }
        }

        error = "Unterminated 'lighting' object.";
        return false;
    }

    private static bool TryReadPostFxSettings(ref Utf8JsonReader r, ref PostFxSettings postFx, out string error)
    {
        error = string.Empty;
        if (r.TokenType != JsonTokenType.StartObject)
        {
            error = "'postFx' must be a JSON object.";
            return false;
        }

        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (r.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in 'postFx' object.";
                return false;
            }

            if (r.ValueTextEquals("enabled"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref r, out postFx.Enabled))
                {
                    error = "Invalid 'postFx.enabled'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("bloomEnabled"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref r, out postFx.BloomEnabled))
                {
                    error = "Invalid 'postFx.bloomEnabled'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("toneMap"u8))
            {
                if (!r.Read() || !TryReadToneMapMode(ref r, out postFx.ToneMap))
                {
                    error = "Invalid 'postFx.toneMap'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("bloomBlurPasses"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out int passes) || passes < 0 || passes > 255)
                {
                    error = "Invalid 'postFx.bloomBlurPasses' (expected 0..255).";
                    return false;
                }

                postFx.BloomBlurPasses = (byte)passes;
            }
            else if (r.ValueTextEquals("exposure"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.Exposure) || postFx.Exposure < 0f)
                {
                    error = "Invalid 'postFx.exposure'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("gamma"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.Gamma) || postFx.Gamma < 0f)
                {
                    error = "Invalid 'postFx.gamma' (must be >= 0).";
                    return false;
                }
            }
            else if (r.ValueTextEquals("bloomThreshold"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.BloomThreshold) || postFx.BloomThreshold < 0f)
                {
                    error = "Invalid 'postFx.bloomThreshold'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("bloomSoftKnee"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.BloomSoftKnee) || postFx.BloomSoftKnee < 0f)
                {
                    error = "Invalid 'postFx.bloomSoftKnee'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("bloomIntensity"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.BloomIntensity) || postFx.BloomIntensity < 0f)
                {
                    error = "Invalid 'postFx.bloomIntensity'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("vignetteIntensity"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.VignetteIntensity) || postFx.VignetteIntensity < 0f)
                {
                    error = "Invalid 'postFx.vignetteIntensity'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("vignetteSmoothness"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.VignetteSmoothness) || postFx.VignetteSmoothness < 0f)
                {
                    error = "Invalid 'postFx.vignetteSmoothness'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("saturation"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.Saturation) || postFx.Saturation < 0f)
                {
                    error = "Invalid 'postFx.saturation'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("contrast"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out postFx.Contrast) || postFx.Contrast < 0f)
                {
                    error = "Invalid 'postFx.contrast'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("uiCameraDepthCutoff"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out postFx.UiCameraDepthCutoff))
                {
                    error = "Invalid 'postFx.uiCameraDepthCutoff'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("customParams0"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec4(ref r, out postFx.CustomParams0))
                {
                    error = "Invalid 'postFx.customParams0'.";
                    return false;
                }
            }
            else if (r.ValueTextEquals("customParams1"u8))
            {
                if (!r.Read() || !AuthoringJsonHelper.TryReadVec4(ref r, out postFx.CustomParams1))
                {
                    error = "Invalid 'postFx.customParams1'.";
                    return false;
                }
            }
            else
            {
                if (!r.Read())
                {
                    error = "Unexpected end of 'postFx' object.";
                    return false;
                }

                r.Skip();
            }
        }

        error = "Unterminated 'postFx' object.";
        return false;
    }

    private static void WriteSceneLighting(Utf8JsonWriter w, in SceneLighting lighting)
    {
        w.WriteStartObject();
        AuthoringJsonHelper.WriteVec3(w, "sunDirection"u8, lighting.SunDirection);
        w.WriteNumber("sunIntensity"u8, AuthoringJsonHelper.SafeFloat(lighting.SunIntensity));
        AuthoringJsonHelper.WriteColorF(w, "sunColor"u8, lighting.SunColor);
        AuthoringJsonHelper.WriteColorF(w, "ambientSky"u8, lighting.AmbientSky);
        AuthoringJsonHelper.WriteColorF(w, "ambientGround"u8, lighting.AmbientGround);
        AuthoringJsonHelper.WriteColorF(w, "fogColor"u8, lighting.FogColor);
        w.WriteNumber("fogDensity"u8, AuthoringJsonHelper.SafeFloat(lighting.FogDensity));

        w.WriteStartArray("pointLights"u8);
        WritePointLightIfActive(w, 0, lighting.PointLightPos0, lighting.PointLightColor0);
        WritePointLightIfActive(w, 1, lighting.PointLightPos1, lighting.PointLightColor1);
        WritePointLightIfActive(w, 2, lighting.PointLightPos2, lighting.PointLightColor2);
        WritePointLightIfActive(w, 3, lighting.PointLightPos3, lighting.PointLightColor3);
        w.WriteEndArray();

        AuthoringJsonHelper.WriteVec3(w, "shadowCenter"u8, lighting.ShadowCenter);
        w.WriteNumber("shadowDistance"u8, AuthoringJsonHelper.SafeFloat(lighting.ShadowDistance));
        w.WriteNumber("shadowBias"u8, AuthoringJsonHelper.SafeFloat(lighting.ShadowBias));
        w.WriteNumber("shadowNormalBias"u8, AuthoringJsonHelper.SafeFloat(lighting.ShadowNormalBias));
        w.WriteNumber("shadowStrength"u8, AuthoringJsonHelper.SafeFloat(lighting.ShadowStrength));
        w.WriteNumber("shadowMapSize"u8, lighting.ShadowMapSize > 0u ? lighting.ShadowMapSize : 2048u);
        w.WriteBoolean("shadowsEnabled"u8, lighting.ShadowsEnabled != 0);
        w.WriteEndObject();
    }

    private static void WritePointLightIfActive(Utf8JsonWriter w, int index, Vec4 posRad, Vec4 colInt)
    {
        bool active = posRad.X != 0f || posRad.Y != 0f || posRad.Z != 0f || posRad.W != 0f ||
                      colInt.X != 0f || colInt.Y != 0f || colInt.Z != 0f || colInt.W != 0f;
        if (!active)
        {
            return;
        }

        w.WriteStartObject();
        w.WriteNumber("index"u8, index);
        AuthoringJsonHelper.WriteVec3(w, "position"u8, new Vec3(posRad.X, posRad.Y, posRad.Z));
        w.WriteNumber("radius"u8, AuthoringJsonHelper.SafeFloat(posRad.W));
        AuthoringJsonHelper.WriteColorF(w, "color"u8, new ColorF(colInt.X, colInt.Y, colInt.Z, 1f));
        w.WriteNumber("intensity"u8, AuthoringJsonHelper.SafeFloat(colInt.W));
        w.WriteEndObject();
    }

    private static void WritePostFxSettings(Utf8JsonWriter w, in PostFxSettings postFx)
    {
        w.WriteStartObject();
        w.WriteBoolean("enabled"u8, postFx.Enabled != 0);
        w.WriteBoolean("bloomEnabled"u8, postFx.BloomEnabled != 0);
        w.WriteString("toneMap"u8, ToneMapModeToUtf8(postFx.ToneMap));
        w.WriteNumber("bloomBlurPasses"u8, postFx.BloomBlurPasses);
        w.WriteNumber("exposure"u8, AuthoringJsonHelper.SafeFloat(postFx.Exposure, 1f));
        w.WriteNumber("gamma"u8, AuthoringJsonHelper.SafeFloat(postFx.Gamma, 1f));
        w.WriteNumber("bloomThreshold"u8, AuthoringJsonHelper.SafeFloat(postFx.BloomThreshold, 1f));
        w.WriteNumber("bloomSoftKnee"u8, AuthoringJsonHelper.SafeFloat(postFx.BloomSoftKnee, 0.5f));
        w.WriteNumber("bloomIntensity"u8, AuthoringJsonHelper.SafeFloat(postFx.BloomIntensity, 0.35f));
        w.WriteNumber("vignetteIntensity"u8, AuthoringJsonHelper.SafeFloat(postFx.VignetteIntensity));
        w.WriteNumber("vignetteSmoothness"u8, AuthoringJsonHelper.SafeFloat(postFx.VignetteSmoothness, 0.5f));
        w.WriteNumber("saturation"u8, AuthoringJsonHelper.SafeFloat(postFx.Saturation, 1f));
        w.WriteNumber("contrast"u8, AuthoringJsonHelper.SafeFloat(postFx.Contrast, 1f));
        w.WriteNumber("uiCameraDepthCutoff"u8, postFx.UiCameraDepthCutoff);
        AuthoringJsonHelper.WriteVec4(w, "customParams0"u8, postFx.CustomParams0);
        AuthoringJsonHelper.WriteVec4(w, "customParams1"u8, postFx.CustomParams1);
        w.WriteEndObject();
    }

    private static bool TryReadToneMapMode(ref Utf8JsonReader r, out ToneMapMode value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num))
        {
            if (num >= (int)ToneMapMode.Aces && num <= (int)ToneMapMode.None)
            {
                value = (ToneMapMode)num;
                return true;
            }

            value = default;
            return false;
        }

        if (r.TokenType == JsonTokenType.String && !r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> s = r.ValueSpan;
            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Aces"u8))
            {
                value = ToneMapMode.Aces;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Reinhard"u8))
            {
                value = ToneMapMode.Reinhard;
                return true;
            }

            if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "None"u8))
            {
                value = ToneMapMode.None;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> ToneMapModeToUtf8(ToneMapMode mode) => mode switch
    {
        ToneMapMode.Aces => "Aces"u8,
        ToneMapMode.Reinhard => "Reinhard"u8,
        ToneMapMode.None => "None"u8,
        _ => "Aces"u8,
    };
}

/// <summary>
/// Shared internal zero-reflection UTF-8 JSON &amp; atomic file I/O helpers used across authoring data loaders.
/// </summary>
internal static unsafe class AuthoringJsonHelper
{
    public static readonly JsonReaderOptions ReaderOptions = new JsonReaderOptions
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
        {
            return data.Slice(3);
        }

        return data;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SafeFloat(float v, float fallback = 0f) => float.IsFinite(v) ? v : fallback;

    public static bool EnsureNoTrailingTokens(ref Utf8JsonReader r, out string error)
    {
        if (r.Read())
        {
            error = "Unexpected trailing token after JSON root object.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static ShaderHandle ResolveShaderByName(GpuContext* gpu, in FixedString256 shaderName)
    {
        if (gpu == null || gpu->Initialized == 0 || gpu->Shaders == null || gpu->MaxShaders <= 0 || shaderName.Length <= 0)
        {
            return ShaderHandle.Invalid;
        }

        StringId id = shaderName.ToStringId();
        if (!id.IsValid)
        {
            return ShaderHandle.Invalid;
        }

        for (int i = 0; i < gpu->MaxShaders; i++)
        {
            if (gpu->Shaders[i].Alive != 0 && gpu->Shaders[i].Name == id)
            {
                return gpu->Shaders[i].Handle;
            }
        }

        return ShaderHandle.Invalid;
    }

    public static ShaderHandle ResolveShaderByName(GpuContext* gpu, in FixedString256 shaderName, ShaderVertexLayout preferredLayout)
    {
        if (gpu == null || gpu->Initialized == 0 || gpu->Shaders == null || gpu->MaxShaders <= 0 || shaderName.Length <= 0)
        {
            return ShaderHandle.Invalid;
        }

        StringId id = shaderName.ToStringId();
        if (!id.IsValid)
        {
            return ShaderHandle.Invalid;
        }

        ShaderHandle fallback = ShaderHandle.Invalid;
        for (int i = 0; i < gpu->MaxShaders; i++)
        {
            if (gpu->Shaders[i].Alive != 0 && gpu->Shaders[i].Name == id)
            {
                if (gpu->Shaders[i].Layout == preferredLayout)
                {
                    return gpu->Shaders[i].Handle;
                }

                if (!fallback.IsValid)
                {
                    fallback = gpu->Shaders[i].Handle;
                }
            }
        }

        return fallback;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadFloat(ref Utf8JsonReader r, out float value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetSingle(out float v) && float.IsFinite(v))
        {
            value = v;
            return true;
        }

        value = 0f;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadInt32(ref Utf8JsonReader r, out int value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int v))
        {
            value = v;
            return true;
        }

        value = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadUInt32(ref Utf8JsonReader r, out uint value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetUInt32(out uint v))
        {
            value = v;
            return true;
        }

        value = 0u;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadUInt64(ref Utf8JsonReader r, out ulong value)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetUInt64(out ulong v))
        {
            value = v;
            return true;
        }

        value = 0UL;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadByteFlag(ref Utf8JsonReader r, out byte value)
    {
        if (r.TokenType == JsonTokenType.True)
        {
            value = 1;
            return true;
        }

        if (r.TokenType == JsonTokenType.False)
        {
            value = 0;
            return true;
        }

        if (r.TokenType == JsonTokenType.Number && r.TryGetInt32(out int num) && (num == 0 || num == 1))
        {
            value = (byte)num;
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryReadFixedString64(ref Utf8JsonReader r, out FixedString64 value, out StringId fullHash)
    {
        if (r.TokenType == JsonTokenType.Null)
        {
            value = default;
            fullHash = StringId.Empty;
            return true;
        }

        if (r.TokenType != JsonTokenType.String)
        {
            value = default;
            fullHash = StringId.Empty;
            return false;
        }

        if (!r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> utf8 = r.ValueSpan;
            value = FixedString64.FromUtf8(utf8);
            fullHash = StringId.HashUtf8(utf8);
            return true;
        }

        string s = r.GetString() ?? string.Empty;
        value = FixedString64.From(s);
        fullHash = StringId.Hash(s);
        return true;
    }

    public static bool TryReadFixedString256(ref Utf8JsonReader r, out FixedString256 value, out StringId fullHash)
    {
        if (r.TokenType == JsonTokenType.Null)
        {
            value = default;
            fullHash = StringId.Empty;
            return true;
        }

        if (r.TokenType != JsonTokenType.String)
        {
            value = default;
            fullHash = StringId.Empty;
            return false;
        }

        if (!r.ValueIsEscaped && !r.HasValueSequence)
        {
            ReadOnlySpan<byte> utf8 = r.ValueSpan;
            value = FixedString256.FromUtf8(utf8);
            fullHash = StringId.HashUtf8(utf8);
            return true;
        }

        string s = r.GetString() ?? string.Empty;
        value = FixedString256.From(s);
        fullHash = StringId.Hash(s);
        return true;
    }

    public static bool TryReadVec2(ref Utf8JsonReader r, out Vec2 value)
    {
        if (r.TokenType == JsonTokenType.StartArray)
        {
            if (!r.Read() || !TryReadFloat(ref r, out float x) ||
                !r.Read() || !TryReadFloat(ref r, out float y) ||
                !r.Read() || r.TokenType != JsonTokenType.EndArray)
            {
                value = default;
                return false;
            }

            value = new Vec2(x, y);
            return true;
        }

        if (r.TokenType == JsonTokenType.StartObject)
        {
            float x = 0f;
            float y = 0f;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    value = new Vec2(x, y);
                    return true;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    value = default;
                    return false;
                }

                if (r.ValueTextEquals("x"u8) || r.ValueTextEquals("X"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out x))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("y"u8) || r.ValueTextEquals("Y"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out y))
                    {
                        value = default;
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        value = default;
                        return false;
                    }

                    r.Skip();
                }
            }
        }

        value = default;
        return false;
    }

    public static bool TryReadVec3(ref Utf8JsonReader r, out Vec3 value)
    {
        if (r.TokenType == JsonTokenType.StartArray)
        {
            if (!r.Read() || !TryReadFloat(ref r, out float x) ||
                !r.Read() || !TryReadFloat(ref r, out float y) ||
                !r.Read() || !TryReadFloat(ref r, out float z) ||
                !r.Read() || r.TokenType != JsonTokenType.EndArray)
            {
                value = default;
                return false;
            }

            value = new Vec3(x, y, z);
            return true;
        }

        if (r.TokenType == JsonTokenType.StartObject)
        {
            float x = 0f;
            float y = 0f;
            float z = 0f;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    value = new Vec3(x, y, z);
                    return true;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    value = default;
                    return false;
                }

                if (r.ValueTextEquals("x"u8) || r.ValueTextEquals("X"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out x))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("y"u8) || r.ValueTextEquals("Y"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out y))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("z"u8) || r.ValueTextEquals("Z"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out z))
                    {
                        value = default;
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        value = default;
                        return false;
                    }

                    r.Skip();
                }
            }
        }

        value = default;
        return false;
    }

    public static bool TryReadVec4(ref Utf8JsonReader r, out Vec4 value)
    {
        if (r.TokenType == JsonTokenType.StartArray)
        {
            if (!r.Read() || !TryReadFloat(ref r, out float x) ||
                !r.Read() || !TryReadFloat(ref r, out float y) ||
                !r.Read() || !TryReadFloat(ref r, out float z) ||
                !r.Read() || !TryReadFloat(ref r, out float w) ||
                !r.Read() || r.TokenType != JsonTokenType.EndArray)
            {
                value = default;
                return false;
            }

            value = new Vec4(x, y, z, w);
            return true;
        }

        if (r.TokenType == JsonTokenType.StartObject)
        {
            float x = 0f;
            float y = 0f;
            float z = 0f;
            float w = 0f;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    value = new Vec4(x, y, z, w);
                    return true;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    value = default;
                    return false;
                }

                if (r.ValueTextEquals("x"u8) || r.ValueTextEquals("X"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out x))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("y"u8) || r.ValueTextEquals("Y"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out y))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("z"u8) || r.ValueTextEquals("Z"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out z))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("w"u8) || r.ValueTextEquals("W"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out w))
                    {
                        value = default;
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        value = default;
                        return false;
                    }

                    r.Skip();
                }
            }
        }

        value = default;
        return false;
    }

    public static bool TryReadColorF(ref Utf8JsonReader r, out ColorF value)
    {
        if (r.TokenType == JsonTokenType.StartArray)
        {
            if (!r.Read() || !TryReadFloat(ref r, out float cr) ||
                !r.Read() || !TryReadFloat(ref r, out float cg) ||
                !r.Read() || !TryReadFloat(ref r, out float cb) ||
                !r.Read())
            {
                value = default;
                return false;
            }

            float ca = 1f;
            if (r.TokenType != JsonTokenType.EndArray)
            {
                if (!TryReadFloat(ref r, out ca) || !r.Read() || r.TokenType != JsonTokenType.EndArray)
                {
                    value = default;
                    return false;
                }
            }

            value = new ColorF(cr, cg, cb, ca);
            return true;
        }

        if (r.TokenType == JsonTokenType.StartObject)
        {
            float cr = 1f;
            float cg = 1f;
            float cb = 1f;
            float ca = 1f;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject)
                {
                    value = new ColorF(cr, cg, cb, ca);
                    return true;
                }

                if (r.TokenType != JsonTokenType.PropertyName)
                {
                    value = default;
                    return false;
                }

                if (r.ValueTextEquals("r"u8) || r.ValueTextEquals("R"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out cr))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("g"u8) || r.ValueTextEquals("G"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out cg))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("b"u8) || r.ValueTextEquals("B"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out cb))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (r.ValueTextEquals("a"u8) || r.ValueTextEquals("A"u8))
                {
                    if (!r.Read() || !TryReadFloat(ref r, out ca))
                    {
                        value = default;
                        return false;
                    }
                }
                else
                {
                    if (!r.Read())
                    {
                        value = default;
                        return false;
                    }

                    r.Skip();
                }
            }
        }

        value = default;
        return false;
    }

    public static void WriteFixedString64(Utf8JsonWriter w, ReadOnlySpan<byte> propertyName, in FixedString64 s)
    {
        int len = s.Length;
        if (len <= 0)
        {
            w.WriteString(propertyName, ReadOnlySpan<byte>.Empty);
            return;
        }

        if (len > FixedString64.MaxBytes)
        {
            len = FixedString64.MaxBytes;
        }

        fixed (byte* ptr = s.Data)
        {
            w.WriteString(propertyName, new ReadOnlySpan<byte>(ptr, len));
        }
    }

    public static void WriteFixedString256(Utf8JsonWriter w, ReadOnlySpan<byte> propertyName, in FixedString256 s)
    {
        int len = s.Length;
        if (len <= 0)
        {
            w.WriteString(propertyName, ReadOnlySpan<byte>.Empty);
            return;
        }

        if (len > FixedString256.MaxBytes)
        {
            len = FixedString256.MaxBytes;
        }

        fixed (byte* ptr = s.Data)
        {
            w.WriteString(propertyName, new ReadOnlySpan<byte>(ptr, len));
        }
    }

    public static void WriteVec2(Utf8JsonWriter w, ReadOnlySpan<byte> propertyName, Vec2 v)
    {
        w.WriteStartArray(propertyName);
        w.WriteNumberValue(SafeFloat(v.X));
        w.WriteNumberValue(SafeFloat(v.Y));
        w.WriteEndArray();
    }

    public static void WriteVec3(Utf8JsonWriter w, ReadOnlySpan<byte> propertyName, Vec3 v)
    {
        w.WriteStartArray(propertyName);
        w.WriteNumberValue(SafeFloat(v.X));
        w.WriteNumberValue(SafeFloat(v.Y));
        w.WriteNumberValue(SafeFloat(v.Z));
        w.WriteEndArray();
    }

    public static void WriteVec4(Utf8JsonWriter w, ReadOnlySpan<byte> propertyName, Vec4 v)
    {
        w.WriteStartArray(propertyName);
        w.WriteNumberValue(SafeFloat(v.X));
        w.WriteNumberValue(SafeFloat(v.Y));
        w.WriteNumberValue(SafeFloat(v.Z));
        w.WriteNumberValue(SafeFloat(v.W));
        w.WriteEndArray();
    }

    public static void WriteColorF(Utf8JsonWriter w, ReadOnlySpan<byte> propertyName, ColorF c)
    {
        w.WriteStartArray(propertyName);
        w.WriteNumberValue(SafeFloat(c.R));
        w.WriteNumberValue(SafeFloat(c.G));
        w.WriteNumberValue(SafeFloat(c.B));
        w.WriteNumberValue(SafeFloat(c.A, 1f));
        w.WriteEndArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if (ca >= (byte)'A' && ca <= (byte)'Z')
            {
                ca = (byte)(ca + 32);
            }

            if (cb >= (byte)'A' && cb <= (byte)'Z')
            {
                cb = (byte)(cb + 32);
            }

            if (ca != cb)
            {
                return false;
            }
        }

        return true;
    }

    public static bool EndsWithAsciiIgnoreCase(ReadOnlySpan<byte> text, ReadOnlySpan<byte> suffix)
    {
        if (text.Length < suffix.Length)
        {
            return false;
        }

        return EqualsAsciiIgnoreCase(text.Slice(text.Length - suffix.Length), suffix);
    }

    public static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> text, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty)
        {
            return true;
        }

        if (text.Length < needle.Length)
        {
            return false;
        }

        int last = text.Length - needle.Length;
        for (int i = 0; i <= last; i++)
        {
            if (EqualsAsciiIgnoreCase(text.Slice(i, needle.Length), needle))
            {
                return true;
            }
        }

        return false;
    }

    public static void AtomicWriteAllBytes(string path, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("File path must not be null or empty.", nameof(path));
        }

        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }
}
