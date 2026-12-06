using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;

namespace BringEngine.Simulation.Collision;

[StructLayout(LayoutKind.Sequential)]
public struct Circle2D
{
    public FixVec2 Center;
    public Fix32 Radius;

    public Circle2D(FixVec2 center, Fix32 radius)
    {
        Center = center;
        Radius = radius;
    }

    public readonly Aabb2D ToAabb()
    {
        FixVec2 r = new FixVec2(Radius, Radius);
        return new Aabb2D(Center - r, Center + r);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Aabb2D
{
    public FixVec2 Min;
    public FixVec2 Max;

    public Aabb2D(FixVec2 min, FixVec2 max)
    {
        Min = min;
        Max = max;
    }

    public static Aabb2D FromCenterHalfExtents(FixVec2 center, FixVec2 halfExtents)
        => new Aabb2D(center - halfExtents, center + halfExtents);

    public readonly FixVec2 Center => new FixVec2(
        new Fix32((int)(((long)Min.X.Raw + Max.X.Raw) >> 1)),
        new Fix32((int)(((long)Min.Y.Raw + Max.Y.Raw) >> 1)));

    public readonly FixVec2 HalfExtents => new FixVec2(
        new Fix32((int)Math.Clamp(((long)Max.X.Raw - Min.X.Raw) >> 1, int.MinValue, int.MaxValue)),
        new Fix32((int)Math.Clamp(((long)Max.Y.Raw - Min.Y.Raw) >> 1, int.MinValue, int.MaxValue)));
    public readonly FixVec2 Size => Max - Min;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(FixVec2 pt)
        => pt.X >= Min.X && pt.X <= Max.X && pt.Y >= Min.Y && pt.Y <= Max.Y;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(in Aabb2D inner)
        => inner.Min.X >= Min.X && inner.Max.X <= Max.X && inner.Min.Y >= Min.Y && inner.Max.Y <= Max.Y;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Overlaps(in Aabb2D other)
        => Min.X <= other.Max.X && Max.X >= other.Min.X && Min.Y <= other.Max.Y && Max.Y >= other.Min.Y;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Aabb2D Union(in Aabb2D a, in Aabb2D b) => new Aabb2D(
        new FixVec2(Fix32.Min(a.Min.X, b.Min.X), Fix32.Min(a.Min.Y, b.Min.Y)),
        new FixVec2(Fix32.Max(a.Max.X, b.Max.X), Fix32.Max(a.Max.Y, b.Max.Y)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Aabb2D Expanded(Fix32 margin)
    {
        FixVec2 m = new FixVec2(margin, margin);
        return new Aabb2D(Min - m, Max + m);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Fix64 Perimeter64()
    {
        long w = (long)Max.X.Raw - (long)Min.X.Raw;
        long h = (long)Max.Y.Raw - (long)Min.Y.Raw;
        if (w < 0)
        {
            w = 0;
        }

        if (h < 0)
        {
            h = 0;
        }

        return new Fix64((w + h) << 17);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Capsule2D
{
    public FixVec2 A;
    public FixVec2 B;
    public Fix32 Radius;

    public Capsule2D(FixVec2 a, FixVec2 b, Fix32 radius)
    {
        A = a;
        B = b;
        Radius = radius;
    }

    public readonly Aabb2D ToAabb()
    {
        FixVec2 min = new FixVec2(Fix32.Min(A.X, B.X) - Radius, Fix32.Min(A.Y, B.Y) - Radius);
        FixVec2 max = new FixVec2(Fix32.Max(A.X, B.X) + Radius, Fix32.Max(A.Y, B.Y) + Radius);
        return new Aabb2D(min, max);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Obb2D
{
    public FixVec2 Center;
    public FixVec2 HalfExtents;
    public FixVec2 AxisX; // Unit right axis
    public FixVec2 AxisY; // Unit up axis

    public static Obb2D FromAngle(FixVec2 center, FixVec2 halfExtents, Fix32 angleRad)
    {
        Fix32 c = Fix32.Cos(angleRad);
        Fix32 s = Fix32.Sin(angleRad);
        return new Obb2D
        {
            Center = center,
            HalfExtents = halfExtents,
            AxisX = new FixVec2(c, s),
            AxisY = new FixVec2(-s, c),
        };
    }

    public readonly Aabb2D ToAabb()
    {
        Fix32 ex = Fix32.Abs(AxisX.X) * HalfExtents.X + Fix32.Abs(AxisY.X) * HalfExtents.Y;
        Fix32 ey = Fix32.Abs(AxisX.Y) * HalfExtents.X + Fix32.Abs(AxisY.Y) * HalfExtents.Y;
        FixVec2 ext = new FixVec2(ex, ey);
        return new Aabb2D(Center - ext, Center + ext);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Ray2D
{
    public FixVec2 Origin;
    public FixVec2 Direction; // Normalized direction

    public Ray2D(FixVec2 origin, FixVec2 direction)
    {
        Origin = origin;
        Direction = direction.Normalized();
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Contact2D
{
    public FixVec2 Normal;      // Separation normal pointing from B -> A (push A along +Normal * Penetration)
    public FixVec2 Point;
    public Fix32 Penetration;
    public byte Hit;
}

[StructLayout(LayoutKind.Sequential)]
public struct RayHit2D
{
    public FixVec2 Point;
    public FixVec2 Normal;
    public Fix32 Distance;
    public int ProxyId;
    public uint UserId;
    public byte Hit;
}

[StructLayout(LayoutKind.Sequential)]
public struct SweepHit2D
{
    public Fix32 Time;          // Normalized impact time in [0..1]
    public FixVec2 Normal;
    public FixVec2 Point;
    public byte Hit;
}

[StructLayout(LayoutKind.Sequential)]
public struct Sphere3D
{
    public FixVec3 Center;
    public Fix32 Radius;

    public Sphere3D(FixVec3 center, Fix32 radius)
    {
        Center = center;
        Radius = radius;
    }

    public readonly Aabb3D ToAabb()
    {
        FixVec3 r = new FixVec3(Radius, Radius, Radius);
        return new Aabb3D(Center - r, Center + r);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Aabb3D
{
    public FixVec3 Min;
    public FixVec3 Max;

    public Aabb3D(FixVec3 min, FixVec3 max)
    {
        Min = min;
        Max = max;
    }

    public static Aabb3D FromCenterHalfExtents(FixVec3 center, FixVec3 halfExtents)
        => new Aabb3D(center - halfExtents, center + halfExtents);

    public readonly FixVec3 Center => new FixVec3(
        new Fix32((int)(((long)Min.X.Raw + Max.X.Raw) >> 1)),
        new Fix32((int)(((long)Min.Y.Raw + Max.Y.Raw) >> 1)),
        new Fix32((int)(((long)Min.Z.Raw + Max.Z.Raw) >> 1)));

    public readonly FixVec3 HalfExtents => new FixVec3(
        new Fix32((int)Math.Clamp(((long)Max.X.Raw - Min.X.Raw) >> 1, int.MinValue, int.MaxValue)),
        new Fix32((int)Math.Clamp(((long)Max.Y.Raw - Min.Y.Raw) >> 1, int.MinValue, int.MaxValue)),
        new Fix32((int)Math.Clamp(((long)Max.Z.Raw - Min.Z.Raw) >> 1, int.MinValue, int.MaxValue)));
    public readonly FixVec3 Size => Max - Min;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(FixVec3 pt)
        => pt.X >= Min.X && pt.X <= Max.X &&
           pt.Y >= Min.Y && pt.Y <= Max.Y &&
           pt.Z >= Min.Z && pt.Z <= Max.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Contains(in Aabb3D inner)
        => inner.Min.X >= Min.X && inner.Max.X <= Max.X &&
           inner.Min.Y >= Min.Y && inner.Max.Y <= Max.Y &&
           inner.Min.Z >= Min.Z && inner.Max.Z <= Max.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Overlaps(in Aabb3D other)
        => Min.X <= other.Max.X && Max.X >= other.Min.X &&
           Min.Y <= other.Max.Y && Max.Y >= other.Min.Y &&
           Min.Z <= other.Max.Z && Max.Z >= other.Min.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Aabb3D Union(in Aabb3D a, in Aabb3D b) => new Aabb3D(
        new FixVec3(Fix32.Min(a.Min.X, b.Min.X), Fix32.Min(a.Min.Y, b.Min.Y), Fix32.Min(a.Min.Z, b.Min.Z)),
        new FixVec3(Fix32.Max(a.Max.X, b.Max.X), Fix32.Max(a.Max.Y, b.Max.Y), Fix32.Max(a.Max.Z, b.Max.Z)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Aabb3D Expanded(Fix32 margin)
    {
        FixVec3 m = new FixVec3(margin, margin, margin);
        return new Aabb3D(Min - m, Max + m);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Fix64 SurfaceArea64()
    {
        Int128 dx = (long)Max.X.Raw - (long)Min.X.Raw;
        Int128 dy = (long)Max.Y.Raw - (long)Min.Y.Raw;
        Int128 dz = (long)Max.Z.Raw - (long)Min.Z.Raw;
        if (dx < 0)
        {
            dx = 0;
        }

        if (dy < 0)
        {
            dy = 0;
        }

        if (dz < 0)
        {
            dz = 0;
        }

        Int128 area = (dx * dy + dy * dz + dz * dx) << 1; // Q32.32 already since Q16 * Q16 = Q32
        return new Fix64(area > long.MaxValue ? long.MaxValue : (long)area);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Capsule3D
{
    public FixVec3 A;
    public FixVec3 B;
    public Fix32 Radius;

    public Capsule3D(FixVec3 a, FixVec3 b, Fix32 radius)
    {
        A = a;
        B = b;
        Radius = radius;
    }

    public readonly Aabb3D ToAabb()
    {
        FixVec3 min = new FixVec3(
            Fix32.Min(A.X, B.X) - Radius,
            Fix32.Min(A.Y, B.Y) - Radius,
            Fix32.Min(A.Z, B.Z) - Radius);
        FixVec3 max = new FixVec3(
            Fix32.Max(A.X, B.X) + Radius,
            Fix32.Max(A.Y, B.Y) + Radius,
            Fix32.Max(A.Z, B.Z) + Radius);
        return new Aabb3D(min, max);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Obb3D
{
    public FixVec3 Center;
    public FixVec3 HalfExtents;
    public FixVec3 AxisX;
    public FixVec3 AxisY;
    public FixVec3 AxisZ;

    public static Obb3D FromYaw(FixVec3 center, FixVec3 halfExtents, Fix32 yawRad)
    {
        Fix32 c = Fix32.Cos(yawRad);
        Fix32 s = Fix32.Sin(yawRad);
        return new Obb3D
        {
            Center = center,
            HalfExtents = halfExtents,
            AxisX = new FixVec3(c, Fix32.Zero, -s),
            AxisY = FixVec3.UnitY,
            AxisZ = new FixVec3(s, Fix32.Zero, c),
        };
    }

    public readonly Aabb3D ToAabb()
    {
        Fix32 ex = Fix32.Abs(AxisX.X) * HalfExtents.X + Fix32.Abs(AxisY.X) * HalfExtents.Y + Fix32.Abs(AxisZ.X) * HalfExtents.Z;
        Fix32 ey = Fix32.Abs(AxisX.Y) * HalfExtents.X + Fix32.Abs(AxisY.Y) * HalfExtents.Y + Fix32.Abs(AxisZ.Y) * HalfExtents.Z;
        Fix32 ez = Fix32.Abs(AxisX.Z) * HalfExtents.X + Fix32.Abs(AxisY.Z) * HalfExtents.Y + Fix32.Abs(AxisZ.Z) * HalfExtents.Z;
        FixVec3 ext = new FixVec3(ex, ey, ez);
        return new Aabb3D(Center - ext, Center + ext);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Plane3D
{
    public FixVec3 Normal;
    public Fix32 Distance; // Dot(Normal, P) = Distance

    public Plane3D(FixVec3 normal, Fix32 distance)
    {
        Normal = normal.Normalized();
        Distance = distance;
    }

    public static Plane3D FromPointNormal(FixVec3 point, FixVec3 normal)
    {
        FixVec3 n = normal.Normalized();
        return new Plane3D { Normal = n, Distance = FixVec3.Dot(n, point) };
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Triangle3D
{
    public FixVec3 A;
    public FixVec3 B;
    public FixVec3 C;

    public Triangle3D(FixVec3 a, FixVec3 b, FixVec3 c)
    {
        A = a;
        B = b;
        C = c;
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Ray3D
{
    public FixVec3 Origin;
    public FixVec3 Direction;

    public Ray3D(FixVec3 origin, FixVec3 direction)
    {
        Origin = origin;
        Direction = direction.Normalized();
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct Contact3D
{
    public FixVec3 Normal;      // Separation normal pointing from B -> A
    public FixVec3 Point;
    public Fix32 Penetration;
    public byte Hit;
}

[StructLayout(LayoutKind.Sequential)]
public struct RayHit3D
{
    public FixVec3 Point;
    public FixVec3 Normal;
    public Fix32 Distance;
    public int ProxyId;
    public uint UserId;
    public byte Hit;
}

[StructLayout(LayoutKind.Sequential)]
public struct SweepHit3D
{
    public Fix32 Time;
    public FixVec3 Normal;
    public FixVec3 Point;
    public byte Hit;
}

[StructLayout(LayoutKind.Sequential)]
public struct BroadphasePair
{
    public int ProxyA;
    public int ProxyB;
    public uint UserIdA;
    public uint UserIdB;
}

/// <summary>
/// Float raycast bridge for View-layer mouse ray-picking (pairs directly with CameraSystem.ScreenToWorldRay).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct Ray3F
{
    public Vec3 Origin;
    public Vec3 Direction;

    public Ray3F(Vec3 origin, Vec3 direction)
    {
        Origin = origin;
        Direction = direction.Normalized();
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct RayHit3F
{
    public Vec3 Point;
    public Vec3 Normal;
    public float Distance;
    public int ProxyId;
    public uint UserId;
    public byte Hit;
}
