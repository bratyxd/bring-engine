using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
        if (dx < 0) dx = -dx;
        long dz = (long)a.Z - b.Z;
        if (dz < 0) dz = -dz;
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
        if (dx < 0) dx = -dx;
        long dz = (long)a.Z - b.Z;
        if (dz < 0) dz = -dz;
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
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");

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
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");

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
        if (ry > int.MaxValue) ry = int.MaxValue;
        else if (ry < int.MinValue) ry = int.MinValue;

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
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");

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
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");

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
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize must be positive.");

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
        if (sum > int.MaxValue) return int.MaxValue;
        if (sum < int.MinValue) return int.MinValue;
        return (int)sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix32 ClampFix32(Int128 raw)
    {
        if (raw > int.MaxValue) return Fix32.MaxValue;
        if (raw < int.MinValue) return Fix32.MinValue;
        return new Fix32((int)raw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix64 ClampFix64(Int128 raw)
    {
        if (raw > long.MaxValue) return Fix64.MaxValue;
        if (raw < long.MinValue) return Fix64.MinValue;
        return new Fix64((long)raw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(in WorldPosition a, in WorldPosition b)
        => a.Chunk == b.Chunk && a.LocalPos.Equals(b.LocalPos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(in WorldPosition a, in WorldPosition b)
        => !(a == b);

    public readonly bool Equals(WorldPosition other) => Chunk == other.Chunk && LocalPos.Equals(other.LocalPos);
    public readonly override bool Equals(object? obj) => obj is WorldPosition other && Equals(other);
    public readonly override int GetHashCode() => HashCode.Combine(Chunk, LocalPos.X.Raw, LocalPos.Y.Raw, LocalPos.Z.Raw);
}
