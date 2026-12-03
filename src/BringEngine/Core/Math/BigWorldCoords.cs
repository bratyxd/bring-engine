using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Logging;

namespace BringEngine.Core.Math;

/// <summary>
/// Deterministic 2D integer chunk index (X, Z) for large open worlds.
/// PackKey() is strictly bijective over all 2^64 (int, int) pairs for zero-collision NativeHashMap lookup.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct WorldChunkCoord : IEquatable<WorldChunkCoord>
{
    public readonly int X;
    public readonly int Z;

    public static readonly WorldChunkCoord Zero = new WorldChunkCoord(0, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public WorldChunkCoord(int x, int z)
    {
        X = x;
        Z = z;
    }

    /// <summary>
    /// Bijective 64-bit key packing for NativeHashMap&lt;T&gt; without hash collisions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong PackKey() => ((ulong)(uint)X << 32) | (uint)Z;

    /// <summary>
    /// Exact inverse of PackKey().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static WorldChunkCoord UnpackKey(ulong key)
        => new WorldChunkCoord((int)(key >> 32), (int)(key & 0xFFFF_FFFFUL));

    /// <summary>
    /// Overflow-safe Chebyshev (chessboard / square radius) distance between two chunk coordinates.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ChebyshevDistance(WorldChunkCoord a, WorldChunkCoord b)
    {
        long dx = (long)a.X - b.X;
        if (dx < 0)
        {
            dx = -dx;
        }

        long dz = (long)a.Z - b.Z;
        if (dz < 0)
        {
            dz = -dz;
        }

        long max = dx > dz ? dx : dz;
        return max > int.MaxValue ? int.MaxValue : (int)max;
    }

    /// <summary>
    /// Overflow-safe Manhattan (L1) distance between two chunk coordinates.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ManhattanDistance(WorldChunkCoord a, WorldChunkCoord b)
    {
        long dx = (long)a.X - b.X;
        if (dx < 0)
        {
            dx = -dx;
        }

        long dz = (long)a.Z - b.Z;
        if (dz < 0)
        {
            dz = -dz;
        }

        long sum = dx + dz;
        return sum > int.MaxValue ? int.MaxValue : (int)sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static WorldChunkCoord operator +(WorldChunkCoord a, WorldChunkCoord b)
        => new WorldChunkCoord(a.X + b.X, a.Z + b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static WorldChunkCoord operator -(WorldChunkCoord a, WorldChunkCoord b)
        => new WorldChunkCoord(a.X - b.X, a.Z - b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(WorldChunkCoord a, WorldChunkCoord b) => a.X == b.X && a.Z == b.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(WorldChunkCoord a, WorldChunkCoord b) => a.X != b.X || a.Z != b.Z;

    public bool Equals(WorldChunkCoord other) => X == other.X && Z == other.Z;
    public override bool Equals(object? obj) => obj is WorldChunkCoord other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(X, Z);
    public override string ToString() => $"Chunk({X}, {Z})";
}

/// <summary>
/// Chunk-relative deterministic world coordinate for large open worlds.
/// Keeps LocalPos.X and LocalPos.Z inside [0, chunkSize) via exact Euclidean normalization
/// and supports zero-jitter camera-relative float rebasing for rendering kilometers from origin.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct WorldPosition : IEquatable<WorldPosition>
{
    public WorldChunkCoord Chunk;
    public FixVec3 LocalPos;

    public static readonly WorldPosition Zero = new WorldPosition(WorldChunkCoord.Zero, FixVec3.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public WorldPosition(WorldChunkCoord chunk, FixVec3 localPos)
    {
        Chunk = chunk;
        LocalPos = localPos;
    }

    /// <summary>
    /// Folds LocalPos.X and LocalPos.Z into [0, chunkSize) using exact Euclidean floor division
    /// and adjusts Chunk.X / Chunk.Z accordingly. LocalPos.Y (vertical elevation) is preserved.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Normalize(Fix32 chunkSize)
    {
        if (chunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");
        }

        long cs = chunkSize.Raw;

        long rx = LocalPos.X.Raw;
        long qx = rx / cs;
        long remX = rx % cs;
        if (remX < 0)
        {
            remX += cs;
            qx--;
        }

        long rz = LocalPos.Z.Raw;
        long qz = rz / cs;
        long remZ = rz % cs;
        if (remZ < 0)
        {
            remZ += cs;
            qz--;
        }

        Chunk = new WorldChunkCoord(SaturateAddChunk(Chunk.X, qx), SaturateAddChunk(Chunk.Z, qz));
        LocalPos.X = new Fix32((int)remX);
        LocalPos.Z = new Fix32((int)remZ);
    }

    /// <summary>
    /// Non-mutating version of Normalize(chunkSize).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly WorldPosition Normalized(Fix32 chunkSize)
    {
        WorldPosition copy = this;
        copy.Normalize(chunkSize);
        return copy;
    }

    /// <summary>
    /// Adds a FixVec3 offset using 64-bit intermediates (immune to Fix32 pre-normalization overflow)
    /// and returns a normalized WorldPosition with LocalPos.X and LocalPos.Z in [0, chunkSize).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly WorldPosition AddOffset(FixVec3 delta, Fix32 chunkSize)
    {
        if (chunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");
        }

        long cs = chunkSize.Raw;

        long rx = (long)LocalPos.X.Raw + delta.X.Raw;
        long qx = rx / cs;
        long remX = rx % cs;
        if (remX < 0)
        {
            remX += cs;
            qx--;
        }

        long rz = (long)LocalPos.Z.Raw + delta.Z.Raw;
        long qz = rz / cs;
        long remZ = rz % cs;
        if (remZ < 0)
        {
            remZ += cs;
            qz--;
        }

        long ry = (long)LocalPos.Y.Raw + delta.Y.Raw;
        if (ry > int.MaxValue)
        {
            ry = int.MaxValue;
        }
        else if (ry < int.MinValue)
        {
            ry = int.MinValue;
        }

        return new WorldPosition(
            new WorldChunkCoord(SaturateAddChunk(Chunk.X, qx), SaturateAddChunk(Chunk.Z, qz)),
            new FixVec3(new Fix32((int)remX), new Fix32((int)ry), new Fix32((int)remZ)));
    }

    /// <summary>
    /// Computes the deterministic displacement vector (other - this) as FixVec3,
    /// saturating per component to [Fix32.MinValue, Fix32.MaxValue] if outside Q16.16 range.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly FixVec3 DeltaTo(in WorldPosition other, Fix32 chunkSize)
    {
        if (chunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");
        }

        Int128 cs = chunkSize.Raw;
        Int128 dx = (Int128)((long)other.Chunk.X - Chunk.X) * cs + ((long)other.LocalPos.X.Raw - LocalPos.X.Raw);
        Int128 dy = (long)other.LocalPos.Y.Raw - LocalPos.Y.Raw;
        Int128 dz = (Int128)((long)other.Chunk.Z - Chunk.Z) * cs + ((long)other.LocalPos.Z.Raw - LocalPos.Z.Raw);

        return new FixVec3(ClampFix32(dx), ClampFix32(dy), ClampFix32(dz));
    }

    /// <summary>
    /// Computes high-range Q32.32 displacement components (other - this) across up to ±2 billion units
    /// without floating-point precision loss.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void DeltaTo64(in WorldPosition other, Fix32 chunkSize, out Fix64 dx, out Fix64 dy, out Fix64 dz)
    {
        if (chunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");
        }

        Int128 cs = chunkSize.Raw;
        Int128 rx = (Int128)((long)other.Chunk.X - Chunk.X) * cs + ((long)other.LocalPos.X.Raw - LocalPos.X.Raw);
        Int128 ry = (long)other.LocalPos.Y.Raw - LocalPos.Y.Raw;
        Int128 rz = (Int128)((long)other.Chunk.Z - Chunk.Z) * cs + ((long)other.LocalPos.Z.Raw - LocalPos.Z.Raw);

        dx = ClampFix64(rx << 16);
        dy = ClampFix64(ry << 16);
        dz = ClampFix64(rz << 16);
    }

    /// <summary>
    /// Rebases this world position relative to cameraOrigin in float render coordinates (Vec3).
    /// Chunk differences are subtracted in exact integer math first so rendering kilometers from (0,0,0)
    /// retains full 24-bit float precision with zero jitter.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Vec3 ToRenderRelative(in WorldPosition cameraOrigin, Fix32 chunkSize)
    {
        if (chunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");
        }

        double cs = chunkSize.ToDouble();
        double dx = ((long)Chunk.X - cameraOrigin.Chunk.X) * cs + (LocalPos.X.ToDouble() - cameraOrigin.LocalPos.X.ToDouble());
        double dy = LocalPos.Y.ToDouble() - cameraOrigin.LocalPos.Y.ToDouble();
        double dz = ((long)Chunk.Z - cameraOrigin.Chunk.Z) * cs + (LocalPos.Z.ToDouble() - cameraOrigin.LocalPos.Z.ToDouble());
        return new Vec3((float)dx, (float)dy, (float)dz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SaturateAddChunk(int chunkCoord, long deltaChunks)
    {
        long sum = (long)chunkCoord + deltaChunks;
        if (sum > int.MaxValue)
        {
            return int.MaxValue;
        }

        if (sum < int.MinValue)
        {
            return int.MinValue;
        }

        return (int)sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix32 ClampFix32(Int128 raw)
    {
        if (raw > int.MaxValue)
        {
            return Fix32.MaxValue;
        }

        if (raw < int.MinValue)
        {
            return Fix32.MinValue;
        }

        return new Fix32((int)raw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix64 ClampFix64(Int128 raw)
    {
        if (raw > long.MaxValue)
        {
            return Fix64.MaxValue;
        }

        if (raw < long.MinValue)
        {
            return Fix64.MinValue;
        }

        return new Fix64((long)raw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(in WorldPosition a, in WorldPosition b)
        => a.Chunk == b.Chunk && a.LocalPos.Equals(b.LocalPos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(in WorldPosition a, in WorldPosition b)
        => !(a == b);

    public readonly bool Equals(WorldPosition other) => Chunk == other.Chunk && LocalPos.Equals(other.LocalPos);
    public override readonly bool Equals(object? obj) => obj is WorldPosition other && Equals(other);
    public override readonly int GetHashCode() => HashCode.Combine(Chunk, LocalPos.X.Raw, LocalPos.Y.Raw, LocalPos.Z.Raw);
}

/// <summary>
/// Unmanaged floating-origin chunk tracker for large open worlds.
/// Keeps 32-bit GPU render floats centered near (0, 0, 0) by shifting the render origin
/// whenever the focus chunk (e.g., player or camera) drifts by at least ShiftThresholdChunks.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FloatingOriginTracker
{
    public WorldChunkCoord OriginChunk;
    public Fix32 ChunkSize;
    public int ShiftThresholdChunks;
    public uint ShiftCount;
    public byte Initialized;
}

/// <summary>
/// Zero-OOP, zero-GC floating-origin coordinate tracker and converter.
/// Pair with EngineWorldSystem.ShiftRenderOrigin to atomically rebase all world-space render subsystems
/// without disturbing UI HUD or ProfilerOverlay layers.
/// </summary>
public static unsafe class FloatingOriginSystem
{
    /// <summary>
    /// Creates an uninitialized FloatingOriginTracker (Initialized = 0).
    /// The first TryUpdateOrigin call silently adopts focusChunk as OriginChunk with renderShift = Vec3.Zero
    /// and returns false, preventing a spurious shift on initial spawn.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FloatingOriginTracker Create(Fix32 chunkSize, int shiftThresholdChunks = 4)
    {
        if (chunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");
        }

        if (shiftThresholdChunks < 1)
        {
            shiftThresholdChunks = 1;
        }

        return new FloatingOriginTracker
        {
            OriginChunk = WorldChunkCoord.Zero,
            ChunkSize = chunkSize,
            ShiftThresholdChunks = shiftThresholdChunks,
            ShiftCount = 0u,
            Initialized = 0,
        };
    }

    /// <summary>
    /// Creates a FloatingOriginTracker pre-anchored at an explicit initialOrigin (Initialized = 1).
    /// Use this when world render objects have already been placed relative to initialOrigin (including Chunk(0, 0)),
    /// so the very first TryUpdateOrigin shifts immediately if focusChunk is at or beyond ShiftThresholdChunks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FloatingOriginTracker CreateAt(
        Fix32 chunkSize,
        WorldChunkCoord initialOrigin,
        int shiftThresholdChunks = 4)
    {
        if (chunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");
        }

        if (shiftThresholdChunks < 1)
        {
            shiftThresholdChunks = 1;
        }

        return new FloatingOriginTracker
        {
            OriginChunk = initialOrigin,
            ChunkSize = chunkSize,
            ShiftThresholdChunks = shiftThresholdChunks,
            ShiftCount = 0u,
            Initialized = 1,
        };
    }

    /// <summary>
    /// Evaluates whether focusChunk has drifted at least ShiftThresholdChunks (Chebyshev distance)
    /// from tracker.OriginChunk.
    /// - If uninitialized (Initialized == 0): adopts focusChunk, sets Initialized = 1, renderShift = Vec3.Zero, returns false.
    /// - If within threshold: sets renderShift = Vec3.Zero, returns false.
    /// - If threshold reached: computes exact renderShift = (oldOrigin - focusChunk) * ChunkSize in double precision,
    ///   updates OriginChunk = focusChunk, increments ShiftCount, logs [INFO] if log != null, and returns true.
    /// Zero GC allocations.
    /// </summary>
    public static bool TryUpdateOrigin(
        ref FloatingOriginTracker tracker,
        WorldChunkCoord focusChunk,
        out Vec3 renderShift,
        LogState* log = null)
    {
        if (tracker.ChunkSize.Raw <= 0)
        {
            renderShift = Vec3.Zero;
            return false;
        }

        if (tracker.Initialized == 0)
        {
            tracker.OriginChunk = focusChunk;
            tracker.Initialized = 1;
            renderShift = Vec3.Zero;
            return false;
        }

        int threshold = tracker.ShiftThresholdChunks < 1 ? 1 : tracker.ShiftThresholdChunks;
        if (WorldChunkCoord.ChebyshevDistance(focusChunk, tracker.OriginChunk) < threshold)
        {
            renderShift = Vec3.Zero;
            return false;
        }

        WorldChunkCoord oldOrigin = tracker.OriginChunk;
        double cs = tracker.ChunkSize.ToDouble();
        double dx = ((long)oldOrigin.X - focusChunk.X) * cs;
        double dz = ((long)oldOrigin.Z - focusChunk.Z) * cs;
        renderShift = new Vec3((float)dx, 0f, (float)dz);

        tracker.OriginChunk = focusChunk;
        tracker.ShiftCount = unchecked(tracker.ShiftCount + 1u);

        if (log != null)
        {
            LogSystem.Info(log, $"[FloatingOrigin] Shift #{tracker.ShiftCount}: {oldOrigin} -> {focusChunk} (renderShift={renderShift})");
        }

        return true;
    }

    /// <summary>
    /// Immediately snaps OriginChunk to newOrigin and marks Initialized = 1 (without incrementing ShiftCount).
    /// Intended for full teleports, scene reloads, or respawn resets where view transforms are rebuilt from scratch.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SnapOrigin(ref FloatingOriginTracker tracker, WorldChunkCoord newOrigin)
    {
        tracker.OriginChunk = newOrigin;
        tracker.Initialized = 1;
    }

    /// <summary>
    /// Converts a canonical chunk-relative WorldPosition into float render-space coordinates
    /// relative to tracker.OriginChunk (exact integer chunk subtraction first -> zero float jitter).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3 ToRenderPosition(in FloatingOriginTracker tracker, in WorldPosition worldPos)
        => worldPos.ToRenderRelative(new WorldPosition(tracker.OriginChunk, FixVec3.Zero), tracker.ChunkSize);

    /// <summary>
    /// Inverse of ToRenderPosition: converts a float render-space coordinate (e.g., mouse ray-pick hit)
    /// back into a normalized canonical WorldPosition with LocalPos.X and LocalPos.Z strictly inside [0, ChunkSize).
    /// Overflow-safe and NaN/Inf-safe via double Euclidean floor division and chunk saturation.
    /// </summary>
    public static WorldPosition ToWorldPosition(in FloatingOriginTracker tracker, Vec3 renderPos)
    {
        if (tracker.ChunkSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tracker), "FloatingOriginTracker.ChunkSize must be positive.");
        }

        double cs = tracker.ChunkSize.ToDouble();
        ConvertRenderAxisToWorld(tracker.OriginChunk.X, renderPos.X, tracker.ChunkSize, cs, out int chunkX, out Fix32 localX);
        ConvertRenderAxisToWorld(tracker.OriginChunk.Z, renderPos.Z, tracker.ChunkSize, cs, out int chunkZ, out Fix32 localZ);
        Fix32 localY = Fix32.FromFloat(renderPos.Y);

        return new WorldPosition(new WorldChunkCoord(chunkX, chunkZ), new FixVec3(localX, localY, localZ));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConvertRenderAxisToWorld(
        int originChunk,
        float renderVal,
        Fix32 chunkSize,
        double chunkSizeDouble,
        out int outChunk,
        out Fix32 outLocal)
    {
        if (float.IsNaN(renderVal))
        {
            outChunk = originChunk;
            outLocal = Fix32.Zero;
            return;
        }
        if (float.IsPositiveInfinity(renderVal))
        {
            outChunk = int.MaxValue;
            outLocal = new Fix32(chunkSize.Raw - 1);
            return;
        }
        if (float.IsNegativeInfinity(renderVal))
        {
            outChunk = int.MinValue;
            outLocal = Fix32.Zero;
            return;
        }

        double vd = renderVal;
        double qd = System.Math.Floor(vd / chunkSizeDouble);
        if (qd >= 4294967296.0)
        {
            outChunk = int.MaxValue;
            outLocal = new Fix32(chunkSize.Raw - 1);
            return;
        }
        if (qd <= -4294967296.0)
        {
            outChunk = int.MinValue;
            outLocal = Fix32.Zero;
            return;
        }

        long q = (long)qd;
        double rem = vd - qd * chunkSizeDouble;
        long remRaw = (long)System.Math.Round(rem * Fix32.OneRaw);
        long csRaw = chunkSize.Raw;

        if (remRaw < 0)
        {
            long adj = (-remRaw + csRaw - 1) / csRaw;
            q -= adj;
            remRaw += adj * csRaw;
        }
        else if (remRaw >= csRaw)
        {
            long adj = remRaw / csRaw;
            q += adj;
            remRaw -= adj * csRaw;
        }

        long sum = (long)originChunk + q;
        if (sum > int.MaxValue)
        {
            outChunk = int.MaxValue;
            outLocal = new Fix32(chunkSize.Raw - 1);
        }
        else if (sum < int.MinValue)
        {
            outChunk = int.MinValue;
            outLocal = Fix32.Zero;
        }
        else
        {
            outChunk = (int)sum;
            outLocal = new Fix32((int)remRaw);
        }
    }
}
