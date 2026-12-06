using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.World;

namespace BringEngine.Simulation.Tween;

public enum TweenLoopMode : byte
{
    Once = 0,
    Loop = 1,
    PingPong = 2,
}

public enum TweenTargetKind : byte
{
    None = 0,

    // Direct unmanaged memory pointers — animate ANY field in ANY game or engine struct!
    PtrFloat = 1,
    PtrVec2 = 2,
    PtrVec3 = 3,
    PtrVec4 = 4,
    PtrColorF = 5,
    PtrQuat = 6,
    PtrFix32 = 7,
    PtrFixVec3 = 8,

    // Handle-safe engine component targets
    TransformPosition = 20,
    TransformScale = 21,
    TransformRotation = 22,
    CameraPosition = 30,
    CameraFov = 31,
    CameraOrthoHeight = 32,
    CameraOrbitYaw = 33,
    CameraOrbitDistance = 34,
    TextTypewriter = 40,
    TextGlowIntensity = 41,
    TextColor = 42,
    SpriteColor = 43,
    SpriteSize = 44,
    SpriteAlpha = 45,
    TextAlpha = 46,
    TextFontScale = 47,
    MaterialBaseColor = 50,
    MaterialEmissive = 51,
    MaterialCustomParamX = 52,
    MaterialCustomParamY = 53,
    MaterialCustomParamZ = 54,
    MaterialCustomParamW = 55,
    MaterialCustomParams = 56,

    // Custom callback target (fires delegate*<uint, Vec4, void> every step with interpolated value)
    CustomCallback = 60,
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct TweenData
{
    public TweenHandle Handle;
    public SceneId OwnerScene;
    public EntityId OwnerEntity;
    public uint GroupId;

    public TweenTargetKind TargetKind;
    public EaseType Ease;
    public TweenLoopMode LoopMode;
    public byte Flags; // bit 0: Active, bit 1: Paused, bit 2: Reversed, bit 3: UseCustomCurve, bit 4: WaitingInSequence

    public float Elapsed;
    public float Delay;
    public float Duration;
    public float TimeScale;
    public int RemainingLoops; // -1 = infinite, 0 = finish after current pass

    public Vec4 StartValue;
    public Vec4 EndValue;
    public CubicCurve Curve;

    // Target payload (handle or direct native pointer)
    public uint TargetHandleRaw;
    public void* TargetPtr;

    // Sequence chaining & unmanaged callbacks
    public TweenHandle NextInSequence;
    public delegate*<uint, Vec4, void> OnStep;
    public delegate*<uint, void> OnComplete;
    public uint UserData;

    public readonly bool IsPaused => (Flags & 2) != 0;
    public readonly bool IsReversed => (Flags & 4) != 0;
    public readonly bool UseCustomCurve => (Flags & 8) != 0;
    public readonly bool IsWaitingInSequence => (Flags & 16) != 0;
}

/// <summary>
/// Dense contiguous pool of active tweens with O(1) handle lookup and swap-back completion removal.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TweenTable
{
    public TweenData* Dense;
    public int* SlotToDense;
    public uint* Generations;
    public uint* FreeSlots;
    public int Capacity;
    public int FreeCount;
    public int NextSlot;
    public int ActiveCount;
    public byte Stepping;
    public byte StepMutated;

    public static TweenTable Create(ref LinearArena arena, int maxTweens = 4096)
    {
        const int MaxCap = (int)(HandlePacking.IndexMask + 1u);
        if (maxTweens < 1 || maxTweens > MaxCap)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTweens), maxTweens, $"Capacity must be in [1, {MaxCap}].");
        }

        TweenData* dense = arena.Alloc<TweenData>(maxTweens, 64);
        int* slotToDense = arena.AllocUninitialized<int>(maxTweens, 64);
        uint* gens = arena.AllocUninitialized<uint>(maxTweens, 64);
        uint* freeSlots = arena.AllocUninitialized<uint>(maxTweens, 64);
        for (int i = 0; i < maxTweens; i++)
        {
            slotToDense[i] = -1;
            gens[i] = 1;
        }

        return new TweenTable
        {
            Dense = dense,
            SlotToDense = slotToDense,
            Generations = gens,
            FreeSlots = freeSlots,
            Capacity = maxTweens,
            FreeCount = 0,
            NextSlot = 0,
            ActiveCount = 0,
        };
    }
}

public static unsafe class TweenSystem
{
    public static TweenHandle Spawn(ref TweenTable table, in TweenData template)
    {
        uint slot;
        if (table.FreeCount > 0)
        {
            slot = table.FreeSlots[--table.FreeCount];
        }
        else
        {
            if (table.NextSlot >= table.Capacity)
            {
                throw new OutOfMemoryException($"TweenTable capacity ({table.Capacity}) exceeded.");
            }

            slot = (uint)table.NextSlot++;
        }

        TweenHandle handle = TweenHandle.Create(slot, table.Generations[slot]);
        int denseIdx = table.ActiveCount++;
        table.SlotToDense[slot] = denseIdx;

        TweenData data = template;
        data.Handle = handle;
        data.Flags |= 1; // Active
        if (table.Stepping != 0)
        {
            data.Flags |= 32; // Defer stepping newly-spawned callback tweens to next tick
        }

        if (!float.IsFinite(data.TimeScale) || data.TimeScale <= 0f)
        {
            data.TimeScale = 1f;
        }

        if (!float.IsFinite(data.Duration) || data.Duration <= 0f)
        {
            data.Duration = 0.0001f;
        }

        if (!float.IsFinite(data.Delay) || data.Delay < 0f)
        {
            data.Delay = 0f;
        }

        if (!float.IsFinite(data.Elapsed) || data.Elapsed < 0f)
        {
            data.Elapsed = 0f;
        }

        table.Dense[denseIdx] = data;
        return handle;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TweenData* TryGetPtr(in TweenTable table, TweenHandle handle)
    {
        if (!handle.IsValid)
        {
            return null;
        }

        uint slot = handle.Index;
        if (slot >= (uint)table.Capacity)
        {
            return null;
        }

        if (table.Generations[slot] != handle.Generation)
        {
            return null;
        }

        int d = table.SlotToDense[slot];
        return (d >= 0 && d < table.ActiveCount) ? table.Dense + d : null;
    }

    public static bool IsActive(in TweenTable table, TweenHandle handle) => TryGetPtr(in table, handle) != null;

    // --- Ergonomic Data Builders ---

    /// <summary>
    /// Animates a raw native <c>float*</c> target.
    /// <para><b>Safety:</b> Prefer handle-safe tween builders (<see cref="TweenTransformPos"/>, <see cref="SpriteColor"/>,
    /// <see cref="SpriteSize"/>, <see cref="SpriteAlpha"/>, <see cref="TextAlpha"/>, <see cref="MaterialCustomParam"/>, etc.).
    /// Only use pointer tweens for pinned persistent addresses that strictly outlive the tween — never pass
    /// pointers into components, materials, or scene arenas that can swap-remove or unload.</para>
    /// </summary>
    public static TweenHandle TweenFloatPtr(
        ref TweenTable table, float* target, float from, float to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrFloat,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0, 0, 0),
            EndValue = new Vec4(to, 0, 0, 0),
            TargetPtr = target,
        });
    }

    public static TweenHandle PtrVec2(
        ref TweenTable table, Vec2* target, Vec2 from, Vec2 to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrVec2,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from.X, from.Y, 0, 0),
            EndValue = new Vec4(to.X, to.Y, 0, 0),
            TargetPtr = target,
        });
    }

    public static TweenHandle TweenVec3Ptr(
        ref TweenTable table, Vec3* target, Vec3 from, Vec3 to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrVec3,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from.X, from.Y, from.Z, 0),
            EndValue = new Vec4(to.X, to.Y, to.Z, 0),
            TargetPtr = target,
        });
    }

    public static TweenHandle PtrVec4(
        ref TweenTable table, Vec4* target, Vec4 from, Vec4 to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrVec4,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = from,
            EndValue = to,
            TargetPtr = target,
        });
    }

    public static TweenHandle TweenColorPtr(
        ref TweenTable table, ColorF* target, ColorF from, ColorF to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrColorF,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = from.ToVec4(),
            EndValue = to.ToVec4(),
            TargetPtr = target,
        });
    }

    public static TweenHandle PtrQuat(
        ref TweenTable table, Quat* target, Quat from, Quat to, float duration,
        EaseType ease = EaseType.InOutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrQuat,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from.X, from.Y, from.Z, from.W),
            EndValue = new Vec4(to.X, to.Y, to.Z, to.W),
            TargetPtr = target,
        });
    }

    public static TweenHandle TweenFix32Ptr(
        ref TweenTable table, Fix32* target, Fix32 from, Fix32 to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrFix32,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from.ToFloat(), 0, 0, 0),
            EndValue = new Vec4(to.ToFloat(), 0, 0, 0),
            TargetPtr = target,
        });
    }

    public static TweenHandle PtrFixVec3(
        ref TweenTable table, FixVec3* target, FixVec3 from, FixVec3 to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.PtrFixVec3,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from.X.ToFloat(), from.Y.ToFloat(), from.Z.ToFloat(), 0),
            EndValue = new Vec4(to.X.ToFloat(), to.Y.ToFloat(), to.Z.ToFloat(), 0),
            TargetPtr = target,
        });
    }

    public static TweenHandle TweenTransformPos(
        ref TweenTable table, EntityId entity, Vec3 from, Vec3 to, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = entity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TransformPosition,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0),
            EndValue = new Vec4(to, 0),
            TargetHandleRaw = entity.Raw,
        });
    }

    public static TweenHandle TweenTransformScale(
        ref TweenTable table, EntityId entity, Vec3 from, Vec3 to, float duration,
        EaseType ease = EaseType.OutBack, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = entity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TransformScale,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0),
            EndValue = new Vec4(to, 0),
            TargetHandleRaw = entity.Raw,
        });
    }

    public static TweenHandle TweenTransformRot(
        ref TweenTable table, EntityId entity, Quat from, Quat to, float duration,
        EaseType ease = EaseType.InOutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = entity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TransformRotation,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from.X, from.Y, from.Z, from.W),
            EndValue = new Vec4(to.X, to.Y, to.Z, to.W),
            TargetHandleRaw = entity.Raw,
        });
    }

    public static TweenHandle CameraPosition(
        ref TweenTable table, CameraHandle camera, Vec3 from, Vec3 to, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            GroupId = groupId,
            TargetKind = TweenTargetKind.CameraPosition,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0),
            EndValue = new Vec4(to, 0),
            TargetHandleRaw = camera.Raw,
        });
    }

    public static TweenHandle TweenCameraFov(
        ref TweenTable table, CameraHandle camera, float fromFov, float toFov, float duration,
        EaseType ease = EaseType.OutCubic, SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            GroupId = groupId,
            TargetKind = TweenTargetKind.CameraFov,
            Ease = ease,
            Duration = duration,
            StartValue = new Vec4(fromFov, 0, 0, 0),
            EndValue = new Vec4(toFov, 0, 0, 0),
            TargetHandleRaw = camera.Raw,
        });
    }

    public static TweenHandle CameraOrthoHeight(
        ref TweenTable table, CameraHandle camera, float fromHeight, float toHeight, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            GroupId = groupId,
            TargetKind = TweenTargetKind.CameraOrthoHeight,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(fromHeight, 0, 0, 0),
            EndValue = new Vec4(toHeight, 0, 0, 0),
            TargetHandleRaw = camera.Raw,
        });
    }

    public static TweenHandle CameraOrbitYaw(
        ref TweenTable table, CameraHandle camera, float fromYaw, float toYaw, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            GroupId = groupId,
            TargetKind = TweenTargetKind.CameraOrbitYaw,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(fromYaw, 0, 0, 0),
            EndValue = new Vec4(toYaw, 0, 0, 0),
            TargetHandleRaw = camera.Raw,
        });
    }

    public static TweenHandle CameraOrbitDistance(
        ref TweenTable table, CameraHandle camera, float fromDist, float toDist, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            GroupId = groupId,
            TargetKind = TweenTargetKind.CameraOrbitDistance,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(fromDist, 0, 0, 0),
            EndValue = new Vec4(toDist, 0, 0, 0),
            TargetHandleRaw = camera.Raw,
        });
    }

    public static TweenHandle TextTypewriter(
        ref TweenTable table, TextHandle text, float from, float to, float duration,
        EaseType ease = EaseType.Linear, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TextTypewriter,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0, 0, 0),
            EndValue = new Vec4(to, 0, 0, 0),
            TargetHandleRaw = text.Raw,
        });
    }

    public static TweenHandle TextGlowIntensity(
        ref TweenTable table, TextHandle text, float from, float to, float duration,
        EaseType ease = EaseType.InOutSine, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TextGlowIntensity,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0, 0, 0),
            EndValue = new Vec4(to, 0, 0, 0),
            TargetHandleRaw = text.Raw,
        });
    }

    public static TweenHandle TextColor(
        ref TweenTable table, TextHandle text, ColorF from, ColorF to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TextColor,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = from.ToVec4(),
            EndValue = to.ToVec4(),
            TargetHandleRaw = text.Raw,
        });
    }

    public static TweenHandle SpriteColor(
        ref TweenTable table, SpriteHandle sprite, ColorF from, ColorF to, float duration,
        EaseType ease = EaseType.OutQuad, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.SpriteColor,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = from.ToVec4(),
            EndValue = to.ToVec4(),
            TargetHandleRaw = sprite.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for <see cref="SpriteData.Size"/>. Auto-cancels safely if the sprite is removed.
    /// </summary>
    public static TweenHandle SpriteSize(
        ref TweenTable table, SpriteHandle sprite, Vec2 from, Vec2 to, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.SpriteSize,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from.X, from.Y, 0f, 0f),
            EndValue = new Vec4(to.X, to.Y, 0f, 0f),
            TargetHandleRaw = sprite.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for <see cref="SpriteData.Color"/> alpha channel without touching RGB.
    /// Auto-cancels safely if the sprite is removed.
    /// </summary>
    public static TweenHandle SpriteAlpha(
        ref TweenTable table, SpriteHandle sprite, float fromAlpha, float toAlpha, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.SpriteAlpha,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(fromAlpha, 0f, 0f, 0f),
            EndValue = new Vec4(toAlpha, 0f, 0f, 0f),
            TargetHandleRaw = sprite.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for <see cref="TextData.Color"/> and <see cref="TextData.SecondaryColor"/> alpha channels
    /// without touching RGB (ensuring multi-character gradients fade out uniformly).
    /// Auto-cancels safely if the text component is removed.
    /// </summary>
    public static TweenHandle TextAlpha(
        ref TweenTable table, TextHandle text, float fromAlpha, float toAlpha, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TextAlpha,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(fromAlpha, 0f, 0f, 0f),
            EndValue = new Vec4(toAlpha, 0f, 0f, 0f),
            TargetHandleRaw = text.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for <see cref="TextData.FontScale"/>. Auto-cancels safely if the text component is removed.
    /// </summary>
    public static TweenHandle TextFontScale(
        ref TweenTable table, TextHandle text, float fromScale, float toScale, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.TextFontScale,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(fromScale, 0f, 0f, 0f),
            EndValue = new Vec4(toScale, 0f, 0f, 0f),
            TargetHandleRaw = text.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for <see cref="MaterialAssetData.BaseColorFactor"/>. Auto-cancels safely if the material's bundle unloads.
    /// </summary>
    public static TweenHandle MaterialBaseColor(
        ref TweenTable table, MaterialHandle material, ColorF from, ColorF to, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.MaterialBaseColor,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = from.ToVec4(),
            EndValue = to.ToVec4(),
            TargetHandleRaw = material.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for <see cref="MaterialAssetData.EmissiveFactor"/>. Auto-cancels safely if the material's bundle unloads.
    /// </summary>
    public static TweenHandle MaterialEmissive(
        ref TweenTable table, MaterialHandle material, Vec3 from, Vec3 to, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.MaterialEmissive,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0f),
            EndValue = new Vec4(to, 0f),
            TargetHandleRaw = material.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for a single scalar channel (<paramref name="componentIndex"/> in 0..3 for X/Y/Z/W)
    /// of <see cref="MaterialAssetData.CustomParams"/>. Replaces raw <c>TweenFloatPtr(&amp;mat-&gt;CustomParams.X)</c>
    /// and auto-cancels cleanly if the material's bundle unloads.
    /// </summary>
    public static TweenHandle MaterialCustomParam(
        ref TweenTable table, MaterialHandle material, int componentIndex, float from, float to, float duration,
        EaseType ease = EaseType.InOutSine, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        if ((uint)componentIndex > 3u)
        {
            throw new ArgumentOutOfRangeException(nameof(componentIndex), componentIndex, "componentIndex must be in [0, 3] (X=0, Y=1, Z=2, W=3).");
        }

        TweenTargetKind kind = componentIndex switch
        {
            0 => TweenTargetKind.MaterialCustomParamX,
            1 => TweenTargetKind.MaterialCustomParamY,
            2 => TweenTargetKind.MaterialCustomParamZ,
            _ => TweenTargetKind.MaterialCustomParamW,
        };

        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = kind,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = new Vec4(from, 0f, 0f, 0f),
            EndValue = new Vec4(to, 0f, 0f, 0f),
            TargetHandleRaw = material.Raw,
        });
    }

    /// <summary>
    /// Handle-safe tween for all 4 channels of <see cref="MaterialAssetData.CustomParams"/>.
    /// Auto-cancels safely if the material's bundle unloads.
    /// </summary>
    public static TweenHandle MaterialCustomParams(
        ref TweenTable table, MaterialHandle material, Vec4 from, Vec4 to, float duration,
        EaseType ease = EaseType.OutCubic, float delay = 0f,
        TweenLoopMode loopMode = TweenLoopMode.Once, int loops = 0,
        SceneId scene = default, uint groupId = 0, EntityId ownerEntity = default)
    {
        return Spawn(ref table, new TweenData
        {
            OwnerScene = scene,
            OwnerEntity = ownerEntity,
            GroupId = groupId,
            TargetKind = TweenTargetKind.MaterialCustomParams,
            Ease = ease,
            LoopMode = loopMode,
            Delay = delay,
            Duration = duration,
            RemainingLoops = loops,
            StartValue = from,
            EndValue = to,
            TargetHandleRaw = material.Raw,
        });
    }

    public static bool Pause(ref TweenTable table, TweenHandle handle)
    {
        TweenData* ptr = TryGetPtr(in table, handle);
        if (ptr == null)
        {
            return false;
        }

        ptr->Flags |= 2;
        return true;
    }

    public static bool Resume(ref TweenTable table, TweenHandle handle)
    {
        TweenData* ptr = TryGetPtr(in table, handle);
        if (ptr == null)
        {
            return false;
        }

        ptr->Flags = (byte)(ptr->Flags & ~2);
        return true;
    }

    /// <summary>
    /// Chains 'next' to start automatically when 'first' completes (Tween Sequence!).
    /// Rejects cycles and already-chained targets, and releases any overwritten previous successor.
    /// </summary>
    public static void Chain(ref TweenTable table, TweenHandle first, TweenHandle next)
    {
        if (first == next)
        {
            return;
        }

        TweenData* f = TryGetPtr(in table, first);
        TweenData* n = TryGetPtr(in table, next);
        if (f == null || n == null)
        {
            return;
        }

        if (n->IsWaitingInSequence)
        {
            return;
        }

        // Walk next's existing chain (bounded by ActiveCount) and reject cycles back to first
        TweenHandle cur = n->NextInSequence;
        int guard = 0;
        while (cur.IsValid && guard < table.ActiveCount)
        {
            if (cur == first)
            {
                return;
            }

            TweenData* cp = TryGetPtr(in table, cur);
            if (cp == null)
            {
                break;
            }

            cur = cp->NextInSequence;
            guard++;
        }

        // Release any previous successor so overwriting Chain(first, old) does not orphan old
        if (f->NextInSequence.IsValid && f->NextInSequence != next)
        {
            TweenData* oldNext = TryGetPtr(in table, f->NextInSequence);
            if (oldNext != null)
            {
                oldNext->Flags = (byte)(oldNext->Flags & ~16);
            }
        }

        f->NextInSequence = next;
        n->Flags |= 16; // WaitingInSequence
    }

    public static bool Kill(ref TweenTable table, TweenHandle handle)
    {
        TweenData* ptr = TryGetPtr(in table, handle);
        if (ptr == null)
        {
            return false;
        }

        KillChainFromDense(ref table, (int)(ptr - table.Dense));
        return true;
    }

    public static void KillByScene(ref TweenTable table, SceneId scene)
    {
        for (int i = table.ActiveCount - 1; i >= 0; i--)
        {
            if (i < table.ActiveCount && table.Dense[i].OwnerScene == scene)
            {
                KillChainFromDense(ref table, i);
            }
        }
    }

    public static void KillGroup(ref TweenTable table, uint groupId)
    {
        for (int i = table.ActiveCount - 1; i >= 0; i--)
        {
            if (i < table.ActiveCount && table.Dense[i].GroupId == groupId)
            {
                KillChainFromDense(ref table, i);
            }
        }
    }

    public static void KillByEntity(ref TweenTable table, EntityId entity)
    {
        if (!entity.IsValid)
        {
            return;
        }

        for (int i = table.ActiveCount - 1; i >= 0; i--)
        {
            if (i >= table.ActiveCount)
            {
                continue;
            }

            ref readonly TweenData tw = ref table.Dense[i];
            bool matchesOwner = tw.OwnerEntity == entity;
            bool matchesTransformTarget = (tw.TargetKind == TweenTargetKind.TransformPosition
                || tw.TargetKind == TweenTargetKind.TransformScale
                || tw.TargetKind == TweenTargetKind.TransformRotation)
                && tw.TargetHandleRaw == entity.Raw;
            if (matchesOwner || matchesTransformTarget)
            {
                KillChainFromDense(ref table, i);
            }
        }
    }

    public static void SetGroupPaused(ref TweenTable table, uint groupId, bool paused)
    {
        for (int i = 0; i < table.ActiveCount; i++)
        {
            if (table.Dense[i].GroupId == groupId)
            {
                if (paused)
                {
                    table.Dense[i].Flags |= 2;
                }
                else
                {
                    table.Dense[i].Flags = (byte)(table.Dense[i].Flags & ~2);
                }
            }
        }
    }

    private static void KillChainFromDense(ref TweenTable table, int denseIdx)
    {
        if (table.Stepping != 0)
        {
            table.StepMutated = 1;
        }

        TweenHandle next = table.Dense[denseIdx].NextInSequence;
        table.Dense[denseIdx].NextInSequence = TweenHandle.Invalid;
        RemoveDenseAt(ref table, denseIdx);

        int guard = 0;
        while (next.IsValid && guard < table.Capacity)
        {
            TweenData* np = TryGetPtr(in table, next);
            if (np == null)
            {
                break;
            }

            TweenHandle nextNext = np->NextInSequence;
            np->NextInSequence = TweenHandle.Invalid;
            RemoveDenseAt(ref table, (int)(np - table.Dense));
            next = nextNext;
            guard++;
        }
    }

    private static void RemoveDenseAt(ref TweenTable table, int denseIdx)
    {
        TweenHandle h = table.Dense[denseIdx].Handle;
        uint slot = h.Index;
        uint nextGen = (table.Generations[slot] + 1) & HandlePacking.GenerationMask;
        table.Generations[slot] = nextGen == 0 ? 1u : nextGen;
        table.SlotToDense[slot] = -1;
        table.FreeSlots[table.FreeCount++] = slot;

        int last = --table.ActiveCount;
        if (denseIdx != last)
        {
            table.Dense[denseIdx] = table.Dense[last];
            table.SlotToDense[table.Dense[denseIdx].Handle.Index] = denseIdx;
        }
    }

    /// <summary>
    /// Advances all active tweens linearly in cache-friendly order and writes interpolated values.
    /// Re-entrancy safe against OnStep/OnComplete mutations and slot-order-independent for sequences. Zero heap allocations.
    /// </summary>
    public static void StepAll(
        ref TweenTable table,
        ref TransformTable transforms,
        ref CameraTable cameras,
        float dt)
    {
        StepAllInternal(ref table, ref transforms, ref cameras, null, null, dt);
    }

    /// <summary>
    /// Advances all active tweens including handle-safe TextHandle and SpriteHandle render component targets.
    /// Destroyed Text/Sprite targets auto-kill their tweens cleanly without swap-back pointer hazards. Zero heap allocations.
    /// </summary>
    public static void StepAll(
        ref TweenTable table,
        ref TransformTable transforms,
        ref CameraTable cameras,
        ref RenderComponentTables renderComponents,
        float dt)
    {
        fixed (RenderComponentTables* rcPtr = &renderComponents)
        {
            StepAllInternal(ref table, ref transforms, ref cameras, rcPtr, null, dt);
        }
    }

    /// <summary>
    /// Advances all active tweens including handle-safe TextHandle, SpriteHandle, and MaterialHandle targets.
    /// Destroyed components or unloaded bundle materials auto-kill their tweens cleanly with zero use-after-free risk.
    /// Zero heap allocations.
    /// </summary>
    public static void StepAll(
        ref TweenTable table,
        ref TransformTable transforms,
        ref CameraTable cameras,
        ref RenderComponentTables renderComponents,
        ref AssetRegistry assets,
        float dt)
    {
        fixed (RenderComponentTables* rcPtr = &renderComponents)
        fixed (AssetRegistry* assetsPtr = &assets)
        {
            StepAllInternal(ref table, ref transforms, ref cameras, rcPtr, assetsPtr, dt);
        }
    }

    private static void StepAllInternal(
        ref TweenTable table,
        ref TransformTable transforms,
        ref CameraTable cameras,
        RenderComponentTables* renderComponents,
        AssetRegistry* assets,
        float dt)
    {
        if (table.ActiveCount == 0 || table.Stepping != 0 || !float.IsFinite(dt) || dt < 0f)
        {
            return;
        }

        for (int k = 0; k < table.ActiveCount; k++)
        {
            table.Dense[k].Flags = (byte)(table.Dense[k].Flags & ~32);
        }

        table.Stepping = 1;
        table.StepMutated = 0;
        try
        {
            int i = 0;
            while (i < table.ActiveCount)
            {
                ref TweenData tw = ref table.Dense[i];
                if ((tw.Flags & 32) != 0 || tw.IsPaused || tw.IsWaitingInSequence)
                {
                    i++;
                    continue;
                }

                tw.Flags |= 32; // Mark SteppedThisPass before any callback
                TweenHandle handle = tw.Handle;

                float step = dt * tw.TimeScale;
                if (!float.IsFinite(step) || step < 0f)
                {
                    step = 0f;
                }

                if (tw.Delay > 0f)
                {
                    tw.Delay -= step;
                    if (tw.Delay > 0f)
                    {
                        i++;
                        continue;
                    }
                    step = -tw.Delay;
                    tw.Delay = 0f;
                }

                tw.Elapsed += step;
                bool finished = false;
                if (tw.Elapsed >= tw.Duration || !float.IsFinite(tw.Elapsed))
                {
                    if (tw.LoopMode != TweenLoopMode.Once && tw.RemainingLoops != 0)
                    {
                        double ratio = (double)tw.Elapsed / (double)tw.Duration;
                        if (tw.RemainingLoops > 0 && (!double.IsFinite(ratio) || ratio >= (double)tw.RemainingLoops + 1.0))
                        {
                            if (tw.LoopMode == TweenLoopMode.PingPong && (tw.RemainingLoops & 1) != 0)
                            {
                                tw.Flags ^= 4;
                            }

                            tw.RemainingLoops = 0;
                            finished = true;
                        }
                        else
                        {
                            long passes = (double.IsFinite(ratio) && ratio >= 1.0 && ratio < 9.0e15)
                                ? (long)Math.Floor(ratio)
                                : 1L;
                            if (tw.RemainingLoops > 0)
                            {
                                tw.RemainingLoops -= (int)passes;
                            }

                            if (tw.LoopMode == TweenLoopMode.PingPong && (passes & 1L) != 0)
                            {
                                tw.Flags ^= 4;
                            }

                            double rem = (double)tw.Elapsed % (double)tw.Duration;
                            tw.Elapsed = (double.IsFinite(rem) && rem >= 0.0) ? (float)rem : 0f;
                        }
                    }
                    else
                    {
                        finished = true;
                    }
                }

                float clampedT = finished ? 1f : DetMath.Clamp01(tw.Elapsed / tw.Duration);
                float evalT = tw.IsReversed ? (1f - clampedT) : clampedT;
                float eased = tw.UseCustomCurve ? tw.Curve.Evaluate(evalT) : Easing.Evaluate(tw.Ease, evalT);

                bool targetAlive = ApplyValue(in tw, eased, ref transforms, ref cameras, renderComponents, assets);

                // Re-validate handle after ApplyValue because CustomCallback OnStep may kill/mutate tweens
                TweenData* postPtr = TryGetPtr(in table, handle);
                if (postPtr == null)
                {
                    if (table.StepMutated != 0)
                    {
                        table.StepMutated = 0;
                        i = 0;
                    }
                    continue;
                }

                int curIdx = (int)(postPtr - table.Dense);
                if (!targetAlive)
                {
                    KillChainFromDense(ref table, curIdx);
                    table.StepMutated = 0;
                    i = 0;
                    continue;
                }

                if (finished)
                {
                    TweenHandle next = postPtr->NextInSequence;
                    var onComplete = postPtr->OnComplete;
                    uint userData = postPtr->UserData;
                    postPtr->NextInSequence = TweenHandle.Invalid;

                    RemoveDenseAt(ref table, curIdx);

                    if (next.IsValid)
                    {
                        TweenData* nextPtr = TryGetPtr(in table, next);
                        if (nextPtr != null)
                        {
                            // Release sequence wait and mark SteppedThisPass so wakeup happens uniformly next tick regardless of slot order
                            nextPtr->Flags = (byte)((nextPtr->Flags & ~16) | 32);
                        }
                    }

                    if (onComplete != null)
                    {
                        onComplete(userData);
                    }

                    if (table.StepMutated != 0)
                    {
                        table.StepMutated = 0;
                        i = 0;
                    }
                    else if (curIdx != i)
                    {
                        // A callback shifted our tween before removal; restart safely
                        i = 0;
                    }
                }
                else
                {
                    if (table.StepMutated != 0)
                    {
                        table.StepMutated = 0;
                        i = 0;
                    }
                    else
                    {
                        i++;
                    }
                }
            }
        }
        finally
        {
            table.Stepping = 0;
            table.StepMutated = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ApplyValue(
        in TweenData tw,
        float t,
        ref TransformTable transforms,
        ref CameraTable cameras,
        RenderComponentTables* renderComponents,
        AssetRegistry* assets)
    {
        Vec4 v = Vec4.Lerp(tw.StartValue, tw.EndValue, t);

        switch (tw.TargetKind)
        {
            case TweenTargetKind.PtrFloat:
                if (tw.TargetPtr != null)
                {
                    *(float*)tw.TargetPtr = v.X;
                }

                break;
            case TweenTargetKind.PtrVec2:
                if (tw.TargetPtr != null)
                {
                    *(Vec2*)tw.TargetPtr = new Vec2(v.X, v.Y);
                }

                break;
            case TweenTargetKind.PtrVec3:
                if (tw.TargetPtr != null)
                {
                    *(Vec3*)tw.TargetPtr = new Vec3(v.X, v.Y, v.Z);
                }

                break;
            case TweenTargetKind.PtrVec4:
                if (tw.TargetPtr != null)
                {
                    *(Vec4*)tw.TargetPtr = v;
                }

                break;
            case TweenTargetKind.PtrColorF:
                if (tw.TargetPtr != null)
                {
                    *(ColorF*)tw.TargetPtr = new ColorF(v.X, v.Y, v.Z, v.W);
                }

                break;
            case TweenTargetKind.PtrQuat:
                if (tw.TargetPtr != null)
                {
                    Quat qa = new Quat(tw.StartValue.X, tw.StartValue.Y, tw.StartValue.Z, tw.StartValue.W);
                    Quat qb = new Quat(tw.EndValue.X, tw.EndValue.Y, tw.EndValue.Z, tw.EndValue.W);
                    *(Quat*)tw.TargetPtr = Quat.Slerp(qa, qb, t);
                }
                break;
            case TweenTargetKind.PtrFix32:
                if (tw.TargetPtr != null)
                {
                    *(Fix32*)tw.TargetPtr = Fix32.FromFloat(v.X);
                }

                break;
            case TweenTargetKind.PtrFixVec3:
                if (tw.TargetPtr != null)
                {
                    *(FixVec3*)tw.TargetPtr = FixVec3.FromFloat(v.X, v.Y, v.Z);
                }

                break;

            case TweenTargetKind.TransformPosition:
            {
                var ent = new EntityId(tw.TargetHandleRaw);
                if (TransformSystem.GetDenseIndex(in transforms, ent) < 0)
                {
                    return false;
                }

                TransformSystem.SetLocalPosition(ref transforms, ent, new Vec3(v.X, v.Y, v.Z));
            }
            break;
            case TweenTargetKind.TransformScale:
            {
                var ent = new EntityId(tw.TargetHandleRaw);
                if (TransformSystem.GetDenseIndex(in transforms, ent) < 0)
                {
                    return false;
                }

                TransformSystem.SetLocalScale(ref transforms, ent, new Vec3(v.X, v.Y, v.Z));
            }
            break;
            case TweenTargetKind.TransformRotation:
            {
                var ent = new EntityId(tw.TargetHandleRaw);
                if (TransformSystem.GetDenseIndex(in transforms, ent) < 0)
                {
                    return false;
                }

                Quat qa = new Quat(tw.StartValue.X, tw.StartValue.Y, tw.StartValue.Z, tw.StartValue.W);
                Quat qb = new Quat(tw.EndValue.X, tw.EndValue.Y, tw.EndValue.Z, tw.EndValue.W);
                TransformSystem.SetLocalRotation(ref transforms, ent, Quat.Slerp(qa, qb, t));
            }
            break;

            case TweenTargetKind.CameraPosition:
            {
                CameraData* cam = CameraSystem.TryGetPtr(in cameras, new CameraHandle(tw.TargetHandleRaw));
                if (cam == null)
                {
                    return false;
                }

                cam->Position = new Vec3(v.X, v.Y, v.Z);
            }
            break;
            case TweenTargetKind.CameraFov:
            {
                CameraData* cam = CameraSystem.TryGetPtr(in cameras, new CameraHandle(tw.TargetHandleRaw));
                if (cam == null)
                {
                    return false;
                }

                cam->FovYDeg = v.X;
            }
            break;
            case TweenTargetKind.CameraOrthoHeight:
            {
                CameraData* cam = CameraSystem.TryGetPtr(in cameras, new CameraHandle(tw.TargetHandleRaw));
                if (cam == null)
                {
                    return false;
                }

                cam->OrthoHeight = v.X;
            }
            break;
            case TweenTargetKind.CameraOrbitYaw:
            {
                CameraData* cam = CameraSystem.TryGetPtr(in cameras, new CameraHandle(tw.TargetHandleRaw));
                if (cam == null)
                {
                    return false;
                }

                cam->OrbitYaw = v.X;
            }
            break;
            case TweenTargetKind.CameraOrbitDistance:
            {
                CameraData* cam = CameraSystem.TryGetPtr(in cameras, new CameraHandle(tw.TargetHandleRaw));
                if (cam == null)
                {
                    return false;
                }

                cam->OrbitDistance = v.X;
            }
            break;

            case TweenTargetKind.TextTypewriter:
                if (renderComponents != null)
                {
                    TextData* txt = RenderComponentSystem.TryGetText(in *renderComponents, new TextHandle(tw.TargetHandleRaw));
                    if (txt == null)
                    {
                        return false;
                    }

                    txt->TypewriterProgress = v.X;
                }
                break;
            case TweenTargetKind.TextGlowIntensity:
                if (renderComponents != null)
                {
                    TextData* txt = RenderComponentSystem.TryGetText(in *renderComponents, new TextHandle(tw.TargetHandleRaw));
                    if (txt == null)
                    {
                        return false;
                    }

                    txt->GlowIntensity = v.X;
                }
                break;
            case TweenTargetKind.TextColor:
                if (renderComponents != null)
                {
                    TextData* txt = RenderComponentSystem.TryGetText(in *renderComponents, new TextHandle(tw.TargetHandleRaw));
                    if (txt == null)
                    {
                        return false;
                    }

                    txt->Color = new ColorF(v.X, v.Y, v.Z, v.W);
                }
                break;
            case TweenTargetKind.SpriteColor:
                if (renderComponents != null)
                {
                    SpriteData* sp = RenderComponentSystem.TryGetSprite(in *renderComponents, new SpriteHandle(tw.TargetHandleRaw));
                    if (sp == null)
                    {
                        return false;
                    }

                    sp->Color = new ColorF(v.X, v.Y, v.Z, v.W);
                }
                break;
            case TweenTargetKind.SpriteSize:
                if (renderComponents != null)
                {
                    SpriteData* sp = RenderComponentSystem.TryGetSprite(in *renderComponents, new SpriteHandle(tw.TargetHandleRaw));
                    if (sp == null)
                    {
                        return false;
                    }

                    sp->Size = new Vec2(v.X, v.Y);
                }
                break;
            case TweenTargetKind.SpriteAlpha:
                if (renderComponents != null)
                {
                    SpriteData* sp = RenderComponentSystem.TryGetSprite(in *renderComponents, new SpriteHandle(tw.TargetHandleRaw));
                    if (sp == null)
                    {
                        return false;
                    }

                    sp->Color.A = v.X;
                }
                break;
            case TweenTargetKind.TextAlpha:
                if (renderComponents != null)
                {
                    TextData* txt = RenderComponentSystem.TryGetText(in *renderComponents, new TextHandle(tw.TargetHandleRaw));
                    if (txt == null)
                    {
                        return false;
                    }

                    txt->Color.A = v.X;
                    txt->SecondaryColor.A = v.X;
                }
                break;
            case TweenTargetKind.TextFontScale:
                if (renderComponents != null)
                {
                    TextData* txt = RenderComponentSystem.TryGetText(in *renderComponents, new TextHandle(tw.TargetHandleRaw));
                    if (txt == null)
                    {
                        return false;
                    }

                    txt->FontScale = v.X;
                }
                break;
            case TweenTargetKind.MaterialBaseColor:
                if (assets != null)
                {
                    MaterialAssetData* mat = AssetSystem.TryGetMaterial(in *assets, new MaterialHandle(tw.TargetHandleRaw));
                    if (mat == null)
                    {
                        return false;
                    }

                    mat->BaseColorFactor = new ColorF(v.X, v.Y, v.Z, v.W);
                }
                break;
            case TweenTargetKind.MaterialEmissive:
                if (assets != null)
                {
                    MaterialAssetData* mat = AssetSystem.TryGetMaterial(in *assets, new MaterialHandle(tw.TargetHandleRaw));
                    if (mat == null)
                    {
                        return false;
                    }

                    mat->EmissiveFactor = new Vec3(v.X, v.Y, v.Z);
                }
                break;
            case TweenTargetKind.MaterialCustomParamX:
                if (assets != null)
                {
                    MaterialAssetData* mat = AssetSystem.TryGetMaterial(in *assets, new MaterialHandle(tw.TargetHandleRaw));
                    if (mat == null)
                    {
                        return false;
                    }

                    mat->CustomParams.X = v.X;
                }
                break;
            case TweenTargetKind.MaterialCustomParamY:
                if (assets != null)
                {
                    MaterialAssetData* mat = AssetSystem.TryGetMaterial(in *assets, new MaterialHandle(tw.TargetHandleRaw));
                    if (mat == null)
                    {
                        return false;
                    }

                    mat->CustomParams.Y = v.X;
                }
                break;
            case TweenTargetKind.MaterialCustomParamZ:
                if (assets != null)
                {
                    MaterialAssetData* mat = AssetSystem.TryGetMaterial(in *assets, new MaterialHandle(tw.TargetHandleRaw));
                    if (mat == null)
                    {
                        return false;
                    }

                    mat->CustomParams.Z = v.X;
                }
                break;
            case TweenTargetKind.MaterialCustomParamW:
                if (assets != null)
                {
                    MaterialAssetData* mat = AssetSystem.TryGetMaterial(in *assets, new MaterialHandle(tw.TargetHandleRaw));
                    if (mat == null)
                    {
                        return false;
                    }

                    mat->CustomParams.W = v.X;
                }
                break;
            case TweenTargetKind.MaterialCustomParams:
                if (assets != null)
                {
                    MaterialAssetData* mat = AssetSystem.TryGetMaterial(in *assets, new MaterialHandle(tw.TargetHandleRaw));
                    if (mat == null)
                    {
                        return false;
                    }

                    mat->CustomParams = v;
                }
                break;

            case TweenTargetKind.CustomCallback:
                if (tw.OnStep != null)
                {
                    tw.OnStep(tw.UserData, v);
                }

                break;
        }
        return true;
    }
}
