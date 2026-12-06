using System;
using System.Runtime.CompilerServices;
using BringEngine.Core.Math;

namespace BringEngine.Simulation.Collision;

/// <summary>
/// Deterministic fixed-point (Fix32 / Fix64) 3D collision tests, MTV contact generation, raycasts (incl. Triangle),
/// sweeps, plus float-space mouse ray-picking bridge (CollisionFloat).
/// </summary>
public static class Collision3D
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FixVec3 ClosestPointOnAabb(in Aabb3D box, FixVec3 pt)
    {
        return new FixVec3(
            Fix32.Clamp(pt.X, box.Min.X, box.Max.X),
            Fix32.Clamp(pt.Y, box.Min.Y, box.Max.Y),
            Fix32.Clamp(pt.Z, box.Min.Z, box.Max.Z));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FixVec3 ClosestPointOnSegment(FixVec3 a, FixVec3 b, FixVec3 pt)
    {
        FixVec3 ab = b - a;
        Fix64 abLenSq = ab.LengthSq64();
        if (abLenSq.Raw <= 0)
        {
            return a;
        }

        Fix64 t = Fix64.Clamp(Dot64(pt - a, ab) / abLenSq, Fix64.Zero, Fix64.One);
        return a + ab * t.ToFix32();
    }

    public static void ClosestPointsSegmentSegment(
        FixVec3 p1, FixVec3 q1,
        FixVec3 p2, FixVec3 q2,
        out FixVec3 c1, out FixVec3 c2)
    {
        FixVec3 d1 = q1 - p1;
        FixVec3 d2 = q2 - p2;
        FixVec3 r = p1 - p2;
        Int128 a = (Int128)d1.X.Raw * d1.X.Raw + (Int128)d1.Y.Raw * d1.Y.Raw + (Int128)d1.Z.Raw * d1.Z.Raw;
        Int128 e = (Int128)d2.X.Raw * d2.X.Raw + (Int128)d2.Y.Raw * d2.Y.Raw + (Int128)d2.Z.Raw * d2.Z.Raw;
        Int128 f = (Int128)d2.X.Raw * r.X.Raw + (Int128)d2.Y.Raw * r.Y.Raw + (Int128)d2.Z.Raw * r.Z.Raw;

        Fix64 s;
        Fix64 t;
        if (a <= 0 && e <= 0)
        {
            c1 = p1;
            c2 = p2;
            return;
        }

        if (a <= 0)
        {
            s = Fix64.Zero;
            t = ClampDiv01(f, e);
        }
        else
        {
            Int128 c = (Int128)d1.X.Raw * r.X.Raw + (Int128)d1.Y.Raw * r.Y.Raw + (Int128)d1.Z.Raw * r.Z.Raw;
            if (e <= 0)
            {
                t = Fix64.Zero;
                s = ClampDiv01(-c, a);
            }
            else
            {
                Int128 b = (Int128)d1.X.Raw * d2.X.Raw + (Int128)d1.Y.Raw * d2.Y.Raw + (Int128)d1.Z.Raw * d2.Z.Raw;
                Int128 maxVal = Int128.Max(a, Int128.Max(e, Int128.Max(Int128.Abs(b), Int128.Max(Int128.Abs(c), Int128.Abs(f)))));
                Int128 limit = (Int128)1 << 60;
                while (maxVal >= limit)
                {
                    a >>= 1;
                    b >>= 1;
                    c >>= 1;
                    e >>= 1;
                    f >>= 1;
                    maxVal >>= 1;
                }

                if (a <= 0 && e <= 0)
                {
                    s = Fix64.Zero;
                    t = Fix64.Zero;
                }
                else if (a <= 0)
                {
                    s = Fix64.Zero;
                    t = ClampDiv01(f, e);
                }
                else if (e <= 0)
                {
                    t = Fix64.Zero;
                    s = ClampDiv01(-c, a);
                }
                else
                {
                    Int128 denom = a * e - b * b;
                    if (denom > 0)
                    {
                        s = ClampDiv01(b * f - c * e, denom);
                    }
                    else
                    {
                        s = Fix64.Zero;
                    }

                    Int128 tNum = ((b * (Int128)s.Raw) >> 32) + f;
                    if (tNum < 0)
                    {
                        t = Fix64.Zero;
                        s = ClampDiv01(-c, a);
                    }
                    else if (tNum > e)
                    {
                        t = Fix64.One;
                        s = ClampDiv01(b - c, a);
                    }
                    else
                    {
                        t = ClampDiv01(tNum, e);
                    }
                }
            }
        }

        c1 = new FixVec3(
            new Fix32(p1.X.Raw + (int)(((Int128)d1.X.Raw * s.Raw) >> 32)),
            new Fix32(p1.Y.Raw + (int)(((Int128)d1.Y.Raw * s.Raw) >> 32)),
            new Fix32(p1.Z.Raw + (int)(((Int128)d1.Z.Raw * s.Raw) >> 32)));
        c2 = new FixVec3(
            new Fix32(p2.X.Raw + (int)(((Int128)d2.X.Raw * t.Raw) >> 32)),
            new Fix32(p2.Y.Raw + (int)(((Int128)d2.Y.Raw * t.Raw) >> 32)),
            new Fix32(p2.Z.Raw + (int)(((Int128)d2.Z.Raw * t.Raw) >> 32)));
    }

    public static bool TestSphereSphere(in Sphere3D a, in Sphere3D b, out Contact3D contact)
    {
        contact = default;
        if (a.Radius.Raw < 0 || b.Radius.Raw < 0)
        {
            return false;
        }

        Fix64 rSum = Fix64.FromFix32(a.Radius) + Fix64.FromFix32(b.Radius);
        Fix64 distSq = FixVec3.DistanceSq64(a.Center, b.Center);
        if (distSq > rSum * rSum)
        {
            return false;
        }

        FixVec3 delta = a.Center - b.Center;
        Fix64 dist = Fix64.Sqrt(distSq);
        FixVec3 normal = dist.Raw > 0
            ? new FixVec3(
                (Fix64.FromFix32(delta.X) / dist).ToFix32(),
                (Fix64.FromFix32(delta.Y) / dist).ToFix32(),
                (Fix64.FromFix32(delta.Z) / dist).ToFix32())
            : FixVec3.UnitY;

        contact.Hit = 1;
        contact.Normal = normal;
        contact.Penetration = (rSum - dist).ToFix32();
        contact.Point = b.Center + normal * b.Radius;
        return true;
    }

    public static bool TestAabbAabb(in Aabb3D a, in Aabb3D b, out Contact3D contact)
    {
        contact = default;
        if (!a.Overlaps(in b))
        {
            return false;
        }

        long ox = (long)Math.Min(a.Max.X.Raw, b.Max.X.Raw) - Math.Max(a.Min.X.Raw, b.Min.X.Raw);
        if (ox < 0)
        {
            return false;
        }

        long oy = (long)Math.Min(a.Max.Y.Raw, b.Max.Y.Raw) - Math.Max(a.Min.Y.Raw, b.Min.Y.Raw);
        if (oy < 0)
        {
            return false;
        }

        long oz = (long)Math.Min(a.Max.Z.Raw, b.Max.Z.Raw) - Math.Max(a.Min.Z.Raw, b.Min.Z.Raw);
        if (oz < 0)
        {
            return false;
        }

        FixVec3 ca = a.Center;
        long dx2 = ((long)a.Min.X.Raw + a.Max.X.Raw) - ((long)b.Min.X.Raw + b.Max.X.Raw);
        long dy2 = ((long)a.Min.Y.Raw + a.Max.Y.Raw) - ((long)b.Min.Y.Raw + b.Max.Y.Raw);
        long dz2 = ((long)a.Min.Z.Raw + a.Max.Z.Raw) - ((long)b.Min.Z.Raw + b.Max.Z.Raw);

        contact.Hit = 1;
        if (ox <= oy && ox <= oz)
        {
            Fix32 s = dx2 < 0 ? Fix32.NegOne : Fix32.One;
            contact.Normal = new FixVec3(s, Fix32.Zero, Fix32.Zero);
            contact.Penetration = new Fix32((int)Math.Clamp(ox, 0L, int.MaxValue));
            contact.Point = new FixVec3(dx2 < 0 ? b.Min.X : b.Max.X, Fix32.Clamp(ca.Y, b.Min.Y, b.Max.Y), Fix32.Clamp(ca.Z, b.Min.Z, b.Max.Z));
        }
        else if (oy <= oz)
        {
            Fix32 s = dy2 < 0 ? Fix32.NegOne : Fix32.One;
            contact.Normal = new FixVec3(Fix32.Zero, s, Fix32.Zero);
            contact.Penetration = new Fix32((int)Math.Clamp(oy, 0L, int.MaxValue));
            contact.Point = new FixVec3(Fix32.Clamp(ca.X, b.Min.X, b.Max.X), dy2 < 0 ? b.Min.Y : b.Max.Y, Fix32.Clamp(ca.Z, b.Min.Z, b.Max.Z));
        }
        else
        {
            Fix32 s = dz2 < 0 ? Fix32.NegOne : Fix32.One;
            contact.Normal = new FixVec3(Fix32.Zero, Fix32.Zero, s);
            contact.Penetration = new Fix32((int)Math.Clamp(oz, 0L, int.MaxValue));
            contact.Point = new FixVec3(Fix32.Clamp(ca.X, b.Min.X, b.Max.X), Fix32.Clamp(ca.Y, b.Min.Y, b.Max.Y), dz2 < 0 ? b.Min.Z : b.Max.Z);
        }

        return true;
    }

    public static bool TestSphereAabb(in Sphere3D sphere, in Aabb3D box, out Contact3D contact)
    {
        contact = default;
        if (sphere.Radius.Raw < 0)
        {
            return false;
        }

        FixVec3 closest = ClosestPointOnAabb(in box, sphere.Center);
        FixVec3 diff = sphere.Center - closest;
        Fix64 distSq = diff.LengthSq64();
        Fix64 rad64 = Fix64.FromFix32(sphere.Radius);
        if (distSq > rad64 * rad64)
        {
            return false;
        }

        contact.Hit = 1;
        if (distSq.Raw > 0)
        {
            Fix64 dist = Fix64.Sqrt(distSq);
            contact.Normal = new FixVec3(
                (Fix64.FromFix32(diff.X) / dist).ToFix32(),
                (Fix64.FromFix32(diff.Y) / dist).ToFix32(),
                (Fix64.FromFix32(diff.Z) / dist).ToFix32());
            contact.Penetration = (rad64 - dist).ToFix32();
            contact.Point = closest;
        }
        else
        {
            Fix32 minEdge = sphere.Center.X - box.Min.X;
            FixVec3 n = new FixVec3(Fix32.NegOne, Fix32.Zero, Fix32.Zero);
            Fix32 rx = box.Max.X - sphere.Center.X;
            if (rx < minEdge)
            {
                minEdge = rx;
                n = FixVec3.UnitX;
            }

            Fix32 ly = sphere.Center.Y - box.Min.Y;
            if (ly < minEdge)
            {
                minEdge = ly;
                n = new FixVec3(Fix32.Zero, Fix32.NegOne, Fix32.Zero);
            }

            Fix32 ry = box.Max.Y - sphere.Center.Y;
            if (ry < minEdge)
            {
                minEdge = ry;
                n = FixVec3.UnitY;
            }

            Fix32 lz = sphere.Center.Z - box.Min.Z;
            if (lz < minEdge)
            {
                minEdge = lz;
                n = new FixVec3(Fix32.Zero, Fix32.Zero, Fix32.NegOne);
            }

            Fix32 rz = box.Max.Z - sphere.Center.Z;
            if (rz < minEdge)
            {
                minEdge = rz;
                n = FixVec3.UnitZ;
            }

            contact.Normal = n;
            contact.Penetration = sphere.Radius + minEdge;
            contact.Point = sphere.Center;
        }

        return true;
    }

    public static bool TestSphereCapsule(in Sphere3D sphere, in Capsule3D cap, out Contact3D contact)
    {
        if (sphere.Radius.Raw < 0 || cap.Radius.Raw < 0)
        {
            contact = default;
            return false;
        }

        FixVec3 closest = ClosestPointOnSegment(cap.A, cap.B, sphere.Center);
        return TestSphereSphere(in sphere, new Sphere3D(closest, cap.Radius), out contact);
    }

    public static bool TestCapsuleCapsule(in Capsule3D a, in Capsule3D b, out Contact3D contact)
    {
        if (a.Radius.Raw < 0 || b.Radius.Raw < 0)
        {
            contact = default;
            return false;
        }

        ClosestPointsSegmentSegment(a.A, a.B, b.A, b.B, out FixVec3 ca, out FixVec3 cb);
        return TestSphereSphere(new Sphere3D(ca, a.Radius), new Sphere3D(cb, b.Radius), out contact);
    }

    public static bool TestCapsuleAabb(in Capsule3D cap, in Aabb3D box, out Contact3D contact)
    {
        contact = default;
        if (cap.Radius.Raw < 0)
        {
            return false;
        }

        FixVec3 ab = cap.B - cap.A;
        if (ab.X.Raw == 0 && ab.Y.Raw == 0 && ab.Z.Raw == 0)
        {
            return TestSphereAabb(new Sphere3D(cap.A, cap.Radius), in box, out contact);
        }

        // First test if segment (cap.A, cap.B) intersects box via exact Fix64 parametric slabs
        Fix64 tMin = Fix64.Zero;
        Fix64 tMax = Fix64.One;
        bool segHitsBox = true;
        for (int axis = 0; axis < 3; axis++)
        {
            Fix32 o = axis == 0 ? cap.A.X : (axis == 1 ? cap.A.Y : cap.A.Z);
            Fix32 d = axis == 0 ? ab.X : (axis == 1 ? ab.Y : ab.Z);
            Fix32 bMin = axis == 0 ? box.Min.X : (axis == 1 ? box.Min.Y : box.Min.Z);
            Fix32 bMax = axis == 0 ? box.Max.X : (axis == 1 ? box.Max.Y : box.Max.Z);

            if (d.Raw == 0)
            {
                if (o < bMin || o > bMax)
                {
                    segHitsBox = false;
                    break;
                }
            }
            else
            {
                Fix64 d64 = Fix64.FromFix32(d);
                Fix64 t1 = (Fix64.FromFix32(bMin) - Fix64.FromFix32(o)) / d64;
                Fix64 t2 = (Fix64.FromFix32(bMax) - Fix64.FromFix32(o)) / d64;
                if (t1 > t2)
                {
                    Fix64 tmp = t1;
                    t1 = t2;
                    t2 = tmp;
                }

                if (t1 > tMin)
                {
                    tMin = t1;
                }

                if (t2 < tMax)
                {
                    tMax = t2;
                }

                if (tMin > tMax)
                {
                    segHitsBox = false;
                    break;
                }
            }
        }

        if (segHitsBox)
        {
            FixVec3 pEnter = ClosestPointOnAabb(in box, new FixVec3(
                new Fix32(cap.A.X.Raw + (int)(((Int128)ab.X.Raw * tMin.Raw) >> 32)),
                new Fix32(cap.A.Y.Raw + (int)(((Int128)ab.Y.Raw * tMin.Raw) >> 32)),
                new Fix32(cap.A.Z.Raw + (int)(((Int128)ab.Z.Raw * tMin.Raw) >> 32))));
            FixVec3 pExit = ClosestPointOnAabb(in box, new FixVec3(
                new Fix32(cap.A.X.Raw + (int)(((Int128)ab.X.Raw * tMax.Raw) >> 32)),
                new Fix32(cap.A.Y.Raw + (int)(((Int128)ab.Y.Raw * tMax.Raw) >> 32)),
                new Fix32(cap.A.Z.Raw + (int)(((Int128)ab.Z.Raw * tMax.Raw) >> 32))));
            FixVec3 pMid = new FixVec3(
                (pEnter.X + pExit.X) * Fix32.Half,
                (pEnter.Y + pExit.Y) * Fix32.Half,
                (pEnter.Z + pExit.Z) * Fix32.Half);

            Fix32 minEdge = Fix32.Max(pEnter.X, pExit.X) - box.Min.X;
            FixVec3 n = new FixVec3(Fix32.NegOne, Fix32.Zero, Fix32.Zero);

            Fix32 rx = box.Max.X - Fix32.Min(pEnter.X, pExit.X);
            if (rx < minEdge)
            {
                minEdge = rx;
                n = FixVec3.UnitX;
            }

            Fix32 ly = Fix32.Max(pEnter.Y, pExit.Y) - box.Min.Y;
            if (ly < minEdge)
            {
                minEdge = ly;
                n = new FixVec3(Fix32.Zero, Fix32.NegOne, Fix32.Zero);
            }

            Fix32 ry = box.Max.Y - Fix32.Min(pEnter.Y, pExit.Y);
            if (ry < minEdge)
            {
                minEdge = ry;
                n = FixVec3.UnitY;
            }

            Fix32 lz = Fix32.Max(pEnter.Z, pExit.Z) - box.Min.Z;
            if (lz < minEdge)
            {
                minEdge = lz;
                n = new FixVec3(Fix32.Zero, Fix32.Zero, Fix32.NegOne);
            }

            Fix32 rz = box.Max.Z - Fix32.Min(pEnter.Z, pExit.Z);
            if (rz < minEdge)
            {
                minEdge = rz;
                n = FixVec3.UnitZ;
            }

            if (minEdge < Fix32.Zero)
            {
                minEdge = Fix32.Zero;
            }

            contact.Hit = 1;
            contact.Normal = n;
            contact.Penetration = cap.Radius + minEdge;
            contact.Point = pMid;
            return true;
        }

        // Segment is outside box -> evaluate exact minimum distance against endpoints (incl. face projections) and all 12 AABB edges
        FixVec3 bestSegPt = cap.A;
        Fix64 bestDistSq = FixVec3.DistanceSq64(cap.A, ClosestPointOnAabb(in box, cap.A));

        Fix64 distSqB = FixVec3.DistanceSq64(cap.B, ClosestPointOnAabb(in box, cap.B));
        if (distSqB < bestDistSq)
        {
            bestDistSq = distSqB;
            bestSegPt = cap.B;
        }

        FixVec3 v000 = new FixVec3(box.Min.X, box.Min.Y, box.Min.Z);
        FixVec3 v100 = new FixVec3(box.Max.X, box.Min.Y, box.Min.Z);
        FixVec3 v010 = new FixVec3(box.Min.X, box.Max.Y, box.Min.Z);
        FixVec3 v110 = new FixVec3(box.Max.X, box.Max.Y, box.Min.Z);
        FixVec3 v001 = new FixVec3(box.Min.X, box.Min.Y, box.Max.Z);
        FixVec3 v101 = new FixVec3(box.Max.X, box.Min.Y, box.Max.Z);
        FixVec3 v011 = new FixVec3(box.Min.X, box.Max.Y, box.Max.Z);
        FixVec3 v111 = new FixVec3(box.Max.X, box.Max.Y, box.Max.Z);

        // 4 X-aligned edges
        CheckCapsuleEdge3D(cap.A, cap.B, v000, v100, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v010, v110, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v001, v101, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v011, v111, in box, ref bestDistSq, ref bestSegPt);

        // 4 Y-aligned edges
        CheckCapsuleEdge3D(cap.A, cap.B, v000, v010, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v100, v110, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v001, v011, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v101, v111, in box, ref bestDistSq, ref bestSegPt);

        // 4 Z-aligned edges
        CheckCapsuleEdge3D(cap.A, cap.B, v000, v001, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v100, v101, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v010, v011, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge3D(cap.A, cap.B, v110, v111, in box, ref bestDistSq, ref bestSegPt);

        return TestSphereAabb(new Sphere3D(bestSegPt, cap.Radius), in box, out contact);
    }

    public static bool TestSpherePlane(in Sphere3D sphere, in Plane3D plane, out Contact3D contact)
    {
        contact = default;
        if (sphere.Radius.Raw < 0)
        {
            return false;
        }

        Fix64 signedDist = Dot64(plane.Normal, sphere.Center) - Fix64.FromFix32(plane.Distance);
        Fix64 radius64 = Fix64.FromFix32(sphere.Radius);
        if (signedDist > radius64)
        {
            return false;
        }

        contact.Hit = 1;
        contact.Normal = plane.Normal;
        contact.Penetration = (radius64 - signedDist).ToFix32();
        contact.Point = sphere.Center - plane.Normal * signedDist.ToFix32();
        return true;
    }

    public static bool TestAabbPlane(in Aabb3D box, in Plane3D plane, out Contact3D contact)
    {
        contact = default;
        FixVec3 c = box.Center;
        FixVec3 e = box.HalfExtents;
        Fix64 r = Dot64(e, new FixVec3(Fix32.Abs(plane.Normal.X), Fix32.Abs(plane.Normal.Y), Fix32.Abs(plane.Normal.Z)));
        Fix64 s = Dot64(plane.Normal, c) - Fix64.FromFix32(plane.Distance);
        if (s > r)
        {
            return false;
        }

        contact.Hit = 1;
        contact.Normal = plane.Normal;
        contact.Penetration = (r - s).ToFix32();
        contact.Point = c - plane.Normal * s.ToFix32();
        return true;
    }

    /// <summary>
    /// Full 15-axis deterministic 3D SAT test between two oriented bounding boxes (OBBs) returning MTV contact.
    /// </summary>
    public static bool TestObbObb(in Obb3D a, in Obb3D b, out Contact3D contact)
    {
        contact = default;
        FixVec3 a0 = a.AxisX;
        FixVec3 a1 = a.AxisY;
        FixVec3 a2 = a.AxisZ;
        FixVec3 b0 = b.AxisX;
        FixVec3 b1 = b.AxisY;
        FixVec3 b2 = b.AxisZ;
        FixVec3 aExt = a.HalfExtents;
        FixVec3 bExt = b.HalfExtents;

        if (aExt.X.Raw < 0 || aExt.Y.Raw < 0 || aExt.Z.Raw < 0 ||
            bExt.X.Raw < 0 || bExt.Y.Raw < 0 || bExt.Z.Raw < 0 ||
            a0.LengthSq64().Raw == 0 || a1.LengthSq64().Raw == 0 || a2.LengthSq64().Raw == 0 ||
            b0.LengthSq64().Raw == 0 || b1.LengthSq64().Raw == 0 || b2.LengthSq64().Raw == 0)
        {
            return false;
        }

        long dx = (long)a.Center.X.Raw - b.Center.X.Raw;
        long dy = (long)a.Center.Y.Raw - b.Center.Y.Raw;
        long dz = (long)a.Center.Z.Raw - b.Center.Z.Raw;

        Fix64 aExtX = Fix64.FromFix32(aExt.X);
        Fix64 aExtY = Fix64.FromFix32(aExt.Y);
        Fix64 aExtZ = Fix64.FromFix32(aExt.Z);
        Fix64 bExtX = Fix64.FromFix32(bExt.X);
        Fix64 bExtY = Fix64.FromFix32(bExt.Y);
        Fix64 bExtZ = Fix64.FromFix32(bExt.Z);

        Fix64 minOverlap = Fix64.MaxValue;
        FixVec3 bestAxis = FixVec3.UnitY;

        bool TestAxis(FixVec3 rawAxis)
        {
            Fix64 lenSq = rawAxis.LengthSq64();
            if (lenSq.Raw < (1L << 20)) // Near-parallel cross-product axis -> skip
            {
                return true;
            }

            FixVec3 axis = rawAxis.Normalized();
            Fix64 ra = Fix64.Abs(Dot64(a0, axis)) * aExtX +
                       Fix64.Abs(Dot64(a1, axis)) * aExtY +
                       Fix64.Abs(Dot64(a2, axis)) * aExtZ;
            Fix64 rb = Fix64.Abs(Dot64(b0, axis)) * bExtX +
                       Fix64.Abs(Dot64(b1, axis)) * bExtY +
                       Fix64.Abs(Dot64(b2, axis)) * bExtZ;
            Fix64 dist = Dot64Delta(dx, dy, dz, axis);
            Fix64 overlap = (ra + rb) - Fix64.Abs(dist);
            if (overlap < Fix64.Zero)
            {
                return false;
            }

            if (overlap < minOverlap)
            {
                minOverlap = overlap;
                bestAxis = dist < Fix64.Zero ? -axis : axis;
            }

            return true;
        }

        if (!TestAxis(a0) || !TestAxis(a1) || !TestAxis(a2) ||
            !TestAxis(b0) || !TestAxis(b1) || !TestAxis(b2) ||
            !TestAxis(FixVec3.Cross(a0, b0)) || !TestAxis(FixVec3.Cross(a0, b1)) || !TestAxis(FixVec3.Cross(a0, b2)) ||
            !TestAxis(FixVec3.Cross(a1, b0)) || !TestAxis(FixVec3.Cross(a1, b1)) || !TestAxis(FixVec3.Cross(a1, b2)) ||
            !TestAxis(FixVec3.Cross(a2, b0)) || !TestAxis(FixVec3.Cross(a2, b1)) || !TestAxis(FixVec3.Cross(a2, b2)))
        {
            return false;
        }

        Fix64 bxDot = Dot64(bestAxis, b0);
        Fix64 byDot = Dot64(bestAxis, b1);
        Fix64 bzDot = Dot64(bestAxis, b2);
        Fix32 sx = bxDot.Raw > 0 ? bExt.X : (bxDot.Raw < 0 ? -bExt.X : Fix32.Zero);
        Fix32 sy = byDot.Raw > 0 ? bExt.Y : (byDot.Raw < 0 ? -bExt.Y : Fix32.Zero);
        Fix32 sz = bzDot.Raw > 0 ? bExt.Z : (bzDot.Raw < 0 ? -bExt.Z : Fix32.Zero);

        contact.Hit = 1;
        contact.Normal = bestAxis;
        contact.Penetration = minOverlap.ToFix32();
        contact.Point = b.Center + b0 * sx + b1 * sy + b2 * sz;
        return true;
    }

    public static bool RaycastAabb(in Ray3D ray, in Aabb3D box, Fix32 maxDistance, out RayHit3D hit)
    {
        hit = default;
        if (maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0 && ray.Direction.Z.Raw == 0))
        {
            return false;
        }

        Fix64 tMin = Fix64.Zero;
        Fix64 tMax = Fix64.FromFix32(maxDistance);
        FixVec3 hitNormal = FixVec3.Zero;

        for (int axis = 0; axis < 3; axis++)
        {
            Fix32 o = axis == 0 ? ray.Origin.X : (axis == 1 ? ray.Origin.Y : ray.Origin.Z);
            Fix32 d = axis == 0 ? ray.Direction.X : (axis == 1 ? ray.Direction.Y : ray.Direction.Z);
            Fix32 bMin = axis == 0 ? box.Min.X : (axis == 1 ? box.Min.Y : box.Min.Z);
            Fix32 bMax = axis == 0 ? box.Max.X : (axis == 1 ? box.Max.Y : box.Max.Z);

            if (d.Raw == 0)
            {
                if (o < bMin || o > bMax)
                {
                    return false;
                }
            }
            else
            {
                Fix64 d64 = Fix64.FromFix32(d);
                Fix64 t1 = (Fix64.FromFix32(bMin) - Fix64.FromFix32(o)) / d64;
                Fix64 t2 = (Fix64.FromFix32(bMax) - Fix64.FromFix32(o)) / d64;
                FixVec3 n = axis == 0
                    ? new FixVec3(Fix32.NegOne, Fix32.Zero, Fix32.Zero)
                    : (axis == 1 ? new FixVec3(Fix32.Zero, Fix32.NegOne, Fix32.Zero) : new FixVec3(Fix32.Zero, Fix32.Zero, Fix32.NegOne));

                if (t1 > t2)
                {
                    Fix64 tmp = t1;
                    t1 = t2;
                    t2 = tmp;
                    n = -n;
                }

                if (t1 > tMin)
                {
                    tMin = t1;
                    hitNormal = n;
                }

                if (t2 < tMax)
                {
                    tMax = t2;
                }

                if (tMin > tMax)
                {
                    return false;
                }
            }
        }

        Fix32 dist = tMin.ToFix32();
        if (dist < Fix32.Zero || dist > maxDistance)
        {
            return false;
        }

        if (hitNormal.X.Raw == 0 && hitNormal.Y.Raw == 0 && hitNormal.Z.Raw == 0)
        {
            hitNormal = -ray.Direction;
        }

        hit.Hit = 1;
        hit.Distance = dist;
        hit.Point = ray.Origin + ray.Direction * dist;
        hit.Normal = hitNormal;
        return true;
    }

    public static bool RaycastSphere(in Ray3D ray, in Sphere3D sphere, Fix32 maxDistance, out RayHit3D hit)
    {
        hit = default;
        if (sphere.Radius.Raw < 0 || maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0 && ray.Direction.Z.Raw == 0))
        {
            return false;
        }

        FixVec3 m = ray.Origin - sphere.Center;
        Fix64 b = Dot64(m, ray.Direction);
        Fix64 r = Fix64.FromFix32(sphere.Radius);
        Fix64 c = m.LengthSq64() - r * r;

        if (c > Fix64.Zero && b > Fix64.Zero)
        {
            return false;
        }

        Fix64 discr = b * b - c;
        if (discr < Fix64.Zero)
        {
            return false;
        }

        Fix64 t = -b - Fix64.Sqrt(discr);
        if (t < Fix64.Zero)
        {
            t = Fix64.Zero;
        }

        Fix32 dist = t.ToFix32();
        if (dist > maxDistance)
        {
            return false;
        }

        FixVec3 pt = ray.Origin + ray.Direction * dist;
        FixVec3 normal = (pt - sphere.Center).Normalized();
        if (normal.X.Raw == 0 && normal.Y.Raw == 0 && normal.Z.Raw == 0)
        {
            normal = -ray.Direction;
        }

        hit.Hit = 1;
        hit.Distance = dist;
        hit.Point = pt;
        hit.Normal = normal;
        return true;
    }

    public static bool RaycastPlane(in Ray3D ray, in Plane3D plane, Fix32 maxDistance, out RayHit3D hit)
    {
        hit = default;
        if (maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0 && ray.Direction.Z.Raw == 0))
        {
            return false;
        }

        Fix64 denom = Dot64(plane.Normal, ray.Direction);
        if (denom.Raw == 0)
        {
            return false;
        }

        Fix64 num = Fix64.FromFix32(plane.Distance) - Dot64(plane.Normal, ray.Origin);
        Fix64 t = num / denom;
        if (t < Fix64.Zero || t > Fix64.FromFix32(maxDistance))
        {
            return false;
        }

        Fix32 dist = t.ToFix32();
        hit.Hit = 1;
        hit.Distance = dist;
        hit.Point = ray.Origin + ray.Direction * dist;
        hit.Normal = denom.Raw < 0 ? plane.Normal : -plane.Normal;
        return true;
    }

    public static bool RaycastObb(in Ray3D ray, in Obb3D obb, Fix32 maxDistance, out RayHit3D hit)
    {
        if (maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0 && ray.Direction.Z.Raw == 0))
        {
            hit = default;
            return false;
        }

        FixVec3 rel = ray.Origin - obb.Center;
        Ray3D localRay = new Ray3D
        {
            Origin = new FixVec3(Dot64(rel, obb.AxisX).ToFix32(), Dot64(rel, obb.AxisY).ToFix32(), Dot64(rel, obb.AxisZ).ToFix32()),
            Direction = new FixVec3(Dot64(ray.Direction, obb.AxisX).ToFix32(), Dot64(ray.Direction, obb.AxisY).ToFix32(), Dot64(ray.Direction, obb.AxisZ).ToFix32()),
        };
        Aabb3D localBox = Aabb3D.FromCenterHalfExtents(FixVec3.Zero, obb.HalfExtents);
        if (!RaycastAabb(in localRay, in localBox, maxDistance, out RayHit3D localHit))
        {
            hit = default;
            return false;
        }

        hit = new RayHit3D
        {
            Hit = 1,
            Distance = localHit.Distance,
            Point = obb.Center + obb.AxisX * localHit.Point.X + obb.AxisY * localHit.Point.Y + obb.AxisZ * localHit.Point.Z,
            Normal = obb.AxisX * localHit.Normal.X + obb.AxisY * localHit.Normal.Y + obb.AxisZ * localHit.Normal.Z,
        };
        return true;
    }

    /// <summary>
    /// Deterministic overflow-safe Möller–Trumbore ray-triangle intersection using Q32.32 Fix64 arithmetic.
    /// </summary>
    public static bool RaycastTriangle(in Ray3D ray, in Triangle3D tri, Fix32 maxDistance, out RayHit3D hit, bool doubleSided = true)
    {
        hit = default;
        if (maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0 && ray.Direction.Z.Raw == 0))
        {
            return false;
        }

        Fix64 e1x = Fix64.FromFix32(tri.B.X - tri.A.X);
        Fix64 e1y = Fix64.FromFix32(tri.B.Y - tri.A.Y);
        Fix64 e1z = Fix64.FromFix32(tri.B.Z - tri.A.Z);

        Fix64 e2x = Fix64.FromFix32(tri.C.X - tri.A.X);
        Fix64 e2y = Fix64.FromFix32(tri.C.Y - tri.A.Y);
        Fix64 e2z = Fix64.FromFix32(tri.C.Z - tri.A.Z);

        Fix64 dx = Fix64.FromFix32(ray.Direction.X);
        Fix64 dy = Fix64.FromFix32(ray.Direction.Y);
        Fix64 dz = Fix64.FromFix32(ray.Direction.Z);

        // h = cross(dir, e2)
        Fix64 hx = dy * e2z - dz * e2y;
        Fix64 hy = dz * e2x - dx * e2z;
        Fix64 hz = dx * e2y - dy * e2x;

        Fix64 det = e1x * hx + e1y * hy + e1z * hz;
        if (doubleSided)
        {
            if (Fix64.Abs(det).Raw < 64)
            {
                return false;
            }
        }
        else if (det.Raw < 64)
        {
            return false;
        }

        Fix64 sx = Fix64.FromFix32(ray.Origin.X - tri.A.X);
        Fix64 sy = Fix64.FromFix32(ray.Origin.Y - tri.A.Y);
        Fix64 sz = Fix64.FromFix32(ray.Origin.Z - tri.A.Z);

        Fix64 u = (sx * hx + sy * hy + sz * hz) / det;
        if (u < Fix64.Zero || u > Fix64.One)
        {
            return false;
        }

        // q = cross(s, e1)
        Fix64 qx = sy * e1z - sz * e1y;
        Fix64 qy = sz * e1x - sx * e1z;
        Fix64 qz = sx * e1y - sy * e1x;

        Fix64 v = (dx * qx + dy * qy + dz * qz) / det;
        if (v < Fix64.Zero || u + v > Fix64.One)
        {
            return false;
        }

        Fix64 t = (e2x * qx + e2y * qy + e2z * qz) / det;
        if (t < Fix64.Zero || t > Fix64.FromFix32(maxDistance))
        {
            return false;
        }

        Fix32 dist = t.ToFix32();
        Fix64 nx64 = e1y * e2z - e1z * e2y;
        Fix64 ny64 = e1z * e2x - e1x * e2z;
        Fix64 nz64 = e1x * e2y - e1y * e2x;
        Fix64 maxAbs = Fix64.Max(Fix64.Abs(nx64), Fix64.Max(Fix64.Abs(ny64), Fix64.Abs(nz64)));
        FixVec3 n;
        if (maxAbs.Raw > 0)
        {
            Fix64 snx = nx64 / maxAbs;
            Fix64 sny = ny64 / maxAbs;
            Fix64 snz = nz64 / maxAbs;
            Fix64 sLen = Fix64.Sqrt(snx * snx + sny * sny + snz * snz);
            n = sLen.Raw > 0
                ? new FixVec3((snx / sLen).ToFix32(), (sny / sLen).ToFix32(), (snz / sLen).ToFix32())
                : -ray.Direction;
        }
        else
        {
            n = -ray.Direction;
        }

        if (det.Raw < 0)
        {
            n = -n;
        }

        hit.Hit = 1;
        hit.Distance = dist;
        hit.Point = ray.Origin + ray.Direction * dist;
        hit.Normal = n;
        return true;
    }

    public static bool SweepAabbAabb(in Aabb3D mover, FixVec3 delta, in Aabb3D target, out SweepHit3D hit)
    {
        hit = default;
        FixVec3 moverExt = mover.HalfExtents;
        Aabb3D expanded = new Aabb3D(target.Min - moverExt, target.Max + moverExt);

        if (expanded.Contains(mover.Center))
        {
            if (TestAabbAabb(in mover, in target, out Contact3D overlap))
            {
                hit.Hit = 1;
                hit.Time = Fix32.Zero;
                hit.Normal = overlap.Normal;
                hit.Point = overlap.Point;
                return true;
            }
        }

        Fix32 len = delta.Length();
        if (len.Raw <= 0)
        {
            return false;
        }

        Ray3D ray = new Ray3D { Origin = mover.Center, Direction = delta.Normalized() };
        if (!RaycastAabb(in ray, in expanded, len, out RayHit3D rHit))
        {
            return false;
        }

        Fix64 t64 = Fix64.FromFix32(rHit.Distance) / Fix64.FromFix32(len);
        hit.Hit = 1;
        hit.Time = Fix64.Clamp(t64, Fix64.Zero, Fix64.One).ToFix32();
        hit.Normal = rHit.Normal;
        hit.Point = ClosestPointOnAabb(in target, rHit.Point);
        return true;
    }

    public static bool SweepSphereAabb(in Sphere3D mover, FixVec3 delta, in Aabb3D target, out SweepHit3D hit)
    {
        hit = default;
        if (mover.Radius.Raw < 0)
        {
            return false;
        }

        if (TestSphereAabb(in mover, in target, out Contact3D init))
        {
            hit.Hit = 1;
            hit.Time = Fix32.Zero;
            hit.Normal = init.Normal;
            hit.Point = init.Point;
            return true;
        }

        Fix32 len = delta.Length();
        if (len.Raw <= 0)
        {
            return false;
        }

        Ray3D ray = new Ray3D { Origin = mover.Center, Direction = delta.Normalized() };
        Aabb3D expanded = target.Expanded(mover.Radius);
        if (!RaycastAabb(in ray, in expanded, len, out RayHit3D broadHit))
        {
            return false;
        }

        // Classify broadphase hit point into face (<=1), edge (2), or corner (3) Voronoi region
        FixVec3 p = broadHit.Point;
        int outX = p.X < target.Min.X ? -1 : (p.X > target.Max.X ? 1 : 0);
        int outY = p.Y < target.Min.Y ? -1 : (p.Y > target.Max.Y ? 1 : 0);
        int outZ = p.Z < target.Min.Z ? -1 : (p.Z > target.Max.Z ? 1 : 0);
        int outCount = (outX != 0 ? 1 : 0) + (outY != 0 ? 1 : 0) + (outZ != 0 ? 1 : 0);

        RayHit3D finalHit = broadHit;
        if (outCount == 2)
        {
            FixVec3 eA;
            FixVec3 eB;
            if (outX == 0)
            {
                Fix32 ey = outY < 0 ? target.Min.Y : target.Max.Y;
                Fix32 ez = outZ < 0 ? target.Min.Z : target.Max.Z;
                eA = new FixVec3(target.Min.X, ey, ez);
                eB = new FixVec3(target.Max.X, ey, ez);
            }
            else if (outY == 0)
            {
                Fix32 ex = outX < 0 ? target.Min.X : target.Max.X;
                Fix32 ez = outZ < 0 ? target.Min.Z : target.Max.Z;
                eA = new FixVec3(ex, target.Min.Y, ez);
                eB = new FixVec3(ex, target.Max.Y, ez);
            }
            else
            {
                Fix32 ex = outX < 0 ? target.Min.X : target.Max.X;
                Fix32 ey = outY < 0 ? target.Min.Y : target.Max.Y;
                eA = new FixVec3(ex, ey, target.Min.Z);
                eB = new FixVec3(ex, ey, target.Max.Z);
            }

            if (!RaycastCapsuleSegment(in ray, eA, eB, mover.Radius, len, out finalHit))
            {
                return false;
            }
        }
        else if (outCount == 3)
        {
            Fix32 cx = outX < 0 ? target.Min.X : target.Max.X;
            Fix32 cy = outY < 0 ? target.Min.Y : target.Max.Y;
            Fix32 cz = outZ < 0 ? target.Min.Z : target.Max.Z;
            Fix32 ox = outX < 0 ? target.Max.X : target.Min.X;
            Fix32 oy = outY < 0 ? target.Max.Y : target.Min.Y;
            Fix32 oz = outZ < 0 ? target.Max.Z : target.Min.Z;

            FixVec3 corner = new FixVec3(cx, cy, cz);
            FixVec3 edgeXEnd = new FixVec3(ox, cy, cz);
            FixVec3 edgeYEnd = new FixVec3(cx, oy, cz);
            FixVec3 edgeZEnd = new FixVec3(cx, cy, oz);

            bool found = false;
            Fix32 bestDist = len;
            finalHit = default;

            if (RaycastSphere(in ray, new Sphere3D(corner, mover.Radius), bestDist, out RayHit3D cand))
            {
                found = true;
                bestDist = cand.Distance;
                finalHit = cand;
            }

            if (RaycastCapsuleSegment(in ray, corner, edgeXEnd, mover.Radius, bestDist, out cand) &&
                (!found || cand.Distance < bestDist))
            {
                found = true;
                bestDist = cand.Distance;
                finalHit = cand;
            }

            if (RaycastCapsuleSegment(in ray, corner, edgeYEnd, mover.Radius, bestDist, out cand) &&
                (!found || cand.Distance < bestDist))
            {
                found = true;
                bestDist = cand.Distance;
                finalHit = cand;
            }

            if (RaycastCapsuleSegment(in ray, corner, edgeZEnd, mover.Radius, bestDist, out cand) &&
                (!found || cand.Distance < bestDist))
            {
                found = true;
                bestDist = cand.Distance;
                finalHit = cand;
            }

            if (!found)
            {
                return false;
            }
        }

        Fix64 t64 = Fix64.FromFix32(finalHit.Distance) / Fix64.FromFix32(len);
        hit.Hit = 1;
        hit.Time = Fix64.Clamp(t64, Fix64.Zero, Fix64.One).ToFix32();
        hit.Normal = finalHit.Normal;
        hit.Point = ClosestPointOnAabb(in target, finalHit.Point);
        return true;
    }

    private static bool RaycastCapsuleSegment(
        in Ray3D ray,
        FixVec3 segA,
        FixVec3 segB,
        Fix32 radius,
        Fix32 maxDistance,
        out RayHit3D hit)
    {
        hit = default;
        bool hasHit = false;
        Fix32 bestDist = maxDistance;

        if (RaycastSphere(in ray, new Sphere3D(segA, radius), bestDist, out RayHit3D hitA))
        {
            hasHit = true;
            bestDist = hitA.Distance;
            hit = hitA;
        }

        if (RaycastSphere(in ray, new Sphere3D(segB, radius), bestDist, out RayHit3D hitB) &&
            (!hasHit || hitB.Distance < bestDist))
        {
            hasHit = true;
            bestDist = hitB.Distance;
            hit = hitB;
        }

        FixVec3 d = segB - segA;
        Fix32 segLen32 = d.Length();
        if (segLen32.Raw > 0)
        {
            FixVec3 axis = d.Normalized();
            Fix64 segLen = Fix64.FromFix32(segLen32);
            FixVec3 m = ray.Origin - segA;
            Fix64 nd = Dot64(ray.Direction, axis);
            Fix64 md = Dot64(m, axis);

            Fix64 ax = Fix64.FromFix32(axis.X);
            Fix64 ay = Fix64.FromFix32(axis.Y);
            Fix64 az = Fix64.FromFix32(axis.Z);

            Fix64 npx = Fix64.FromFix32(ray.Direction.X) - nd * ax;
            Fix64 npy = Fix64.FromFix32(ray.Direction.Y) - nd * ay;
            Fix64 npz = Fix64.FromFix32(ray.Direction.Z) - nd * az;

            Fix64 mpx = Fix64.FromFix32(m.X) - md * ax;
            Fix64 mpy = Fix64.FromFix32(m.Y) - md * ay;
            Fix64 mpz = Fix64.FromFix32(m.Z) - md * az;

            Fix64 qa = npx * npx + npy * npy + npz * npz;
            if (qa.Raw > 0)
            {
                Fix64 qb = mpx * npx + mpy * npy + mpz * npz;
                Fix64 rad64 = Fix64.FromFix32(radius);
                Fix64 qc = mpx * mpx + mpy * mpy + mpz * mpz - rad64 * rad64;
                Int128 discr128 = ((Int128)qb.Raw * qb.Raw - (Int128)qa.Raw * qc.Raw) >> 32;
                if (discr128 >= 0)
                {
                    Fix64 sqrtD = Fix64.Sqrt(new Fix64(discr128 > long.MaxValue ? long.MaxValue : (long)discr128));
                    Fix64 t = (-qb - sqrtD) / qa;
                    if (t >= Fix64.Zero && t <= Fix64.FromFix32(bestDist))
                    {
                        Fix64 proj = md + nd * t;
                        if (proj >= Fix64.Zero && proj <= segLen)
                        {
                            Fix32 dist = t.ToFix32();
                            if (!hasHit || dist < bestDist)
                            {
                                FixVec3 pt = ray.Origin + ray.Direction * dist;
                                FixVec3 axisPt = segA + axis * proj.ToFix32();
                                FixVec3 normal = (pt - axisPt).Normalized();
                                if (normal.X.Raw == 0 && normal.Y.Raw == 0 && normal.Z.Raw == 0)
                                {
                                    normal = -ray.Direction;
                                }

                                hasHit = true;
                                bestDist = dist;
                                hit.Hit = 1;
                                hit.Distance = dist;
                                hit.Point = pt;
                                hit.Normal = normal;
                            }
                        }
                    }
                }
            }
        }

        return hasHit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckCapsuleEdge3D(
        FixVec3 segA,
        FixVec3 segB,
        FixVec3 edgeA,
        FixVec3 edgeB,
        in Aabb3D box,
        ref Fix64 bestDistSq,
        ref FixVec3 bestSegPt)
    {
        ClosestPointsSegmentSegment(segA, segB, edgeA, edgeB, out FixVec3 c1, out _);
        Fix64 distSq = FixVec3.DistanceSq64(c1, ClosestPointOnAabb(in box, c1));
        if (distSq < bestDistSq)
        {
            bestDistSq = distSq;
            bestSegPt = c1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix64 ClampDiv01(Int128 num, Int128 den)
    {
        if (den <= 0 || num <= 0)
        {
            return Fix64.Zero;
        }

        if (num >= den)
        {
            return Fix64.One;
        }

        Int128 shiftLimit = (Int128)1 << 94;
        while (num > shiftLimit)
        {
            num >>= 1;
            den >>= 1;
        }

        if (den <= 0)
        {
            return Fix64.Zero;
        }

        return new Fix64((long)((num << 32) / den));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix64 Dot64(FixVec3 a, FixVec3 b)
    {
        Int128 sum = (Int128)a.X.Raw * b.X.Raw + (Int128)a.Y.Raw * b.Y.Raw + (Int128)a.Z.Raw * b.Z.Raw;
        if (sum > long.MaxValue)
        {
            return Fix64.MaxValue;
        }

        if (sum < long.MinValue)
        {
            return Fix64.MinValue;
        }

        return new Fix64((long)sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix64 Dot64Delta(long dxRaw, long dyRaw, long dzRaw, FixVec3 axis)
    {
        Int128 sum = (Int128)dxRaw * axis.X.Raw + (Int128)dyRaw * axis.Y.Raw + (Int128)dzRaw * axis.Z.Raw;
        if (sum > long.MaxValue)
        {
            return Fix64.MaxValue;
        }

        if (sum < long.MinValue)
        {
            return Fix64.MinValue;
        }

        return new Fix64((long)sum);
    }
}

/// <summary>
/// Fast float-space raycast helpers for View-layer mouse picking (pairs directly with CameraSystem.ScreenToWorldRay).
/// Never use inside deterministic Simulation/ — use Collision3D (Fix32/Fix64) there.
/// </summary>
public static class CollisionFloat
{
    public static bool RaycastAabb(in Ray3F ray, Vec3 boxMin, Vec3 boxMax, float maxDistance, out RayHit3F hit)
    {
        hit = default;
        if (!IsValidRay(in ray, maxDistance) || !IsFiniteVec3(boxMin) || !IsFiniteVec3(boxMax))
        {
            return false;
        }

        float tMin = 0f;
        float tMax = maxDistance;
        Vec3 hitNormal = Vec3.Zero;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? ray.Origin.X : (axis == 1 ? ray.Origin.Y : ray.Origin.Z);
            float d = axis == 0 ? ray.Direction.X : (axis == 1 ? ray.Direction.Y : ray.Direction.Z);
            float mn = axis == 0 ? boxMin.X : (axis == 1 ? boxMin.Y : boxMin.Z);
            float mx = axis == 0 ? boxMax.X : (axis == 1 ? boxMax.Y : boxMax.Z);

            if (DetMath.Abs(d) < 1e-8f)
            {
                if (o < mn || o > mx)
                {
                    return false;
                }
            }
            else
            {
                float inv = 1f / d;
                float t1 = (mn - o) * inv;
                float t2 = (mx - o) * inv;
                Vec3 n = axis == 0 ? new Vec3(-1f, 0f, 0f) : (axis == 1 ? new Vec3(0f, -1f, 0f) : new Vec3(0f, 0f, -1f));
                if (t1 > t2)
                {
                    float tmp = t1;
                    t1 = t2;
                    t2 = tmp;
                    n = -n;
                }

                if (t1 > tMin)
                {
                    tMin = t1;
                    hitNormal = n;
                }

                if (t2 < tMax)
                {
                    tMax = t2;
                }

                if (tMin > tMax)
                {
                    return false;
                }
            }
        }

        if (tMin < 0f || tMin > maxDistance)
        {
            return false;
        }

        if (hitNormal.LengthSq() < 1e-6f)
        {
            hitNormal = -ray.Direction;
        }

        hit.Hit = 1;
        hit.Distance = tMin;
        hit.Point = ray.Origin + ray.Direction * tMin;
        hit.Normal = hitNormal;
        return true;
    }

    public static bool RaycastSphere(in Ray3F ray, Vec3 center, float radius, float maxDistance, out RayHit3F hit)
    {
        hit = default;
        if (!IsValidRay(in ray, maxDistance) || !IsFiniteVec3(center) || float.IsNaN(radius) || radius < 0f)
        {
            return false;
        }

        Vec3 m = ray.Origin - center;
        float b = Vec3.Dot(m, ray.Direction);
        float c = Vec3.Dot(m, m) - radius * radius;
        if (c > 0f && b > 0f)
        {
            return false;
        }

        float discr = b * b - c;
        if (discr < 0f)
        {
            return false;
        }

        float t = -b - MathF.Sqrt(discr);
        if (t < 0f)
        {
            t = 0f;
        }

        if (t > maxDistance)
        {
            return false;
        }

        Vec3 pt = ray.Origin + ray.Direction * t;
        Vec3 n = (pt - center).Normalized();
        hit.Hit = 1;
        hit.Distance = t;
        hit.Point = pt;
        hit.Normal = n.LengthSq() > 1e-6f ? n : -ray.Direction;
        return true;
    }

    public static bool RaycastPlane(in Ray3F ray, Vec3 planePoint, Vec3 planeNormal, float maxDistance, out RayHit3F hit)
    {
        hit = default;
        if (!IsValidRay(in ray, maxDistance) || !IsFiniteVec3(planePoint) || !IsFiniteVec3(planeNormal))
        {
            return false;
        }

        Vec3 n = planeNormal.Normalized();
        if (n.LengthSq() < 1e-12f)
        {
            return false;
        }

        float denom = Vec3.Dot(n, ray.Direction);
        if (DetMath.Abs(denom) < 1e-7f)
        {
            return false;
        }

        float t = Vec3.Dot(planePoint - ray.Origin, n) / denom;
        if (t < 0f || t > maxDistance)
        {
            return false;
        }

        hit.Hit = 1;
        hit.Distance = t;
        hit.Point = ray.Origin + ray.Direction * t;
        hit.Normal = denom < 0f ? n : -n;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVec3(Vec3 v)
    {
        return float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidRay(in Ray3F ray, float maxDistance)
    {
        if (float.IsNaN(maxDistance) || maxDistance < 0f)
        {
            return false;
        }

        if (!IsFiniteVec3(ray.Origin) || !IsFiniteVec3(ray.Direction))
        {
            return false;
        }

        return ray.Direction.LengthSq() >= 1e-12f;
    }
}
