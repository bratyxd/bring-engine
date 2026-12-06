using System;
using System.Runtime.CompilerServices;
using BringEngine.Core.Math;

namespace BringEngine.Simulation.Collision;

/// <summary>
/// Deterministic fixed-point (Fix32 / Fix64) 2D collision tests, MTV contact generation, raycasts, and sweeps.
/// 100% pure integer math, zero OOP, zero GC allocations, bit-exact across OSes.
/// </summary>
public static class Collision2D
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FixVec2 ClosestPointOnAabb(in Aabb2D box, FixVec2 pt)
    {
        return new FixVec2(
            Fix32.Clamp(pt.X, box.Min.X, box.Max.X),
            Fix32.Clamp(pt.Y, box.Min.Y, box.Max.Y));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FixVec2 ClosestPointOnSegment(FixVec2 a, FixVec2 b, FixVec2 pt)
    {
        FixVec2 ab = b - a;
        Fix64 abLenSq = ab.LengthSq64();
        if (abLenSq.Raw <= 0)
        {
            return a;
        }

        FixVec2 ap = pt - a;
        Fix64 dot = Dot64(ap, ab);
        Fix64 t = Fix64.Clamp(dot / abLenSq, Fix64.Zero, Fix64.One);
        return a + ab * t.ToFix32();
    }

    public static void ClosestPointsSegmentSegment(
        FixVec2 p1, FixVec2 q1,
        FixVec2 p2, FixVec2 q2,
        out FixVec2 c1, out FixVec2 c2)
    {
        FixVec2 d1 = q1 - p1;
        FixVec2 d2 = q2 - p2;
        FixVec2 r = p1 - p2;
        Int128 a = (Int128)d1.X.Raw * d1.X.Raw + (Int128)d1.Y.Raw * d1.Y.Raw;
        Int128 e = (Int128)d2.X.Raw * d2.X.Raw + (Int128)d2.Y.Raw * d2.Y.Raw;
        Int128 f = (Int128)d2.X.Raw * r.X.Raw + (Int128)d2.Y.Raw * r.Y.Raw;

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
            Int128 c = (Int128)d1.X.Raw * r.X.Raw + (Int128)d1.Y.Raw * r.Y.Raw;
            if (e <= 0)
            {
                t = Fix64.Zero;
                s = ClampDiv01(-c, a);
            }
            else
            {
                Int128 b = (Int128)d1.X.Raw * d2.X.Raw + (Int128)d1.Y.Raw * d2.Y.Raw;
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

        c1 = new FixVec2(
            new Fix32(p1.X.Raw + (int)(((Int128)d1.X.Raw * s.Raw) >> 32)),
            new Fix32(p1.Y.Raw + (int)(((Int128)d1.Y.Raw * s.Raw) >> 32)));
        c2 = new FixVec2(
            new Fix32(p2.X.Raw + (int)(((Int128)d2.X.Raw * t.Raw) >> 32)),
            new Fix32(p2.Y.Raw + (int)(((Int128)d2.Y.Raw * t.Raw) >> 32)));
    }

    public static bool TestCircleCircle(in Circle2D a, in Circle2D b, out Contact2D contact)
    {
        contact = default;
        if (a.Radius.Raw < 0 || b.Radius.Raw < 0)
        {
            return false;
        }

        Fix64 rSum = Fix64.FromFix32(a.Radius) + Fix64.FromFix32(b.Radius);
        Fix64 distSq = FixVec2.DistanceSq64(a.Center, b.Center);
        Fix64 rSumSq = rSum * rSum;
        if (distSq > rSumSq)
        {
            return false;
        }

        FixVec2 delta = a.Center - b.Center;
        Fix64 dist = Fix64.Sqrt(distSq);
        FixVec2 normal = dist.Raw > 0
            ? new FixVec2((Fix64.FromFix32(delta.X) / dist).ToFix32(), (Fix64.FromFix32(delta.Y) / dist).ToFix32())
            : new FixVec2(Fix32.One, Fix32.Zero);

        contact.Hit = 1;
        contact.Normal = normal;
        contact.Penetration = (rSum - dist).ToFix32();
        contact.Point = b.Center + normal * b.Radius;
        return true;
    }

    public static bool TestAabbAabb(in Aabb2D a, in Aabb2D b, out Contact2D contact)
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

        FixVec2 ca = a.Center;
        long dx2 = ((long)a.Min.X.Raw + a.Max.X.Raw) - ((long)b.Min.X.Raw + b.Max.X.Raw);
        long dy2 = ((long)a.Min.Y.Raw + a.Max.Y.Raw) - ((long)b.Min.Y.Raw + b.Max.Y.Raw);

        contact.Hit = 1;
        if (ox <= oy)
        {
            Fix32 sx = dx2 < 0 ? Fix32.NegOne : Fix32.One;
            contact.Normal = new FixVec2(sx, Fix32.Zero);
            contact.Penetration = new Fix32((int)Math.Clamp(ox, 0L, int.MaxValue));
            contact.Point = new FixVec2(dx2 < 0 ? b.Min.X : b.Max.X, Fix32.Clamp(ca.Y, b.Min.Y, b.Max.Y));
        }
        else
        {
            Fix32 sy = dy2 < 0 ? Fix32.NegOne : Fix32.One;
            contact.Normal = new FixVec2(Fix32.Zero, sy);
            contact.Penetration = new Fix32((int)Math.Clamp(oy, 0L, int.MaxValue));
            contact.Point = new FixVec2(Fix32.Clamp(ca.X, b.Min.X, b.Max.X), dy2 < 0 ? b.Min.Y : b.Max.Y);
        }

        return true;
    }

    public static bool TestCircleAabb(in Circle2D circle, in Aabb2D box, out Contact2D contact)
    {
        contact = default;
        if (circle.Radius.Raw < 0)
        {
            return false;
        }

        FixVec2 closest = ClosestPointOnAabb(in box, circle.Center);
        FixVec2 diff = circle.Center - closest;
        Fix64 distSq = diff.LengthSq64();
        Fix64 rad64 = Fix64.FromFix32(circle.Radius);
        if (distSq > rad64 * rad64)
        {
            return false;
        }

        contact.Hit = 1;
        if (distSq.Raw > 0)
        {
            Fix64 dist = Fix64.Sqrt(distSq);
            contact.Normal = new FixVec2((Fix64.FromFix32(diff.X) / dist).ToFix32(), (Fix64.FromFix32(diff.Y) / dist).ToFix32());
            contact.Penetration = (rad64 - dist).ToFix32();
            contact.Point = closest;
        }
        else
        {
            // Circle center is inside AABB -> push out along nearest face
            Fix32 left = circle.Center.X - box.Min.X;
            Fix32 right = box.Max.X - circle.Center.X;
            Fix32 bottom = circle.Center.Y - box.Min.Y;
            Fix32 top = box.Max.Y - circle.Center.Y;

            Fix32 minEdge = left;
            FixVec2 normal = new FixVec2(Fix32.NegOne, Fix32.Zero);
            if (right < minEdge)
            {
                minEdge = right;
                normal = new FixVec2(Fix32.One, Fix32.Zero);
            }

            if (bottom < minEdge)
            {
                minEdge = bottom;
                normal = new FixVec2(Fix32.Zero, Fix32.NegOne);
            }

            if (top < minEdge)
            {
                minEdge = top;
                normal = new FixVec2(Fix32.Zero, Fix32.One);
            }

            contact.Normal = normal;
            contact.Penetration = circle.Radius + minEdge;
            contact.Point = circle.Center;
        }

        return true;
    }

    public static bool TestCircleCapsule(in Circle2D circle, in Capsule2D cap, out Contact2D contact)
    {
        if (circle.Radius.Raw < 0 || cap.Radius.Raw < 0)
        {
            contact = default;
            return false;
        }

        FixVec2 closest = ClosestPointOnSegment(cap.A, cap.B, circle.Center);
        return TestCircleCircle(in circle, new Circle2D(closest, cap.Radius), out contact);
    }

    public static bool TestCapsuleCapsule(in Capsule2D a, in Capsule2D b, out Contact2D contact)
    {
        if (a.Radius.Raw < 0 || b.Radius.Raw < 0)
        {
            contact = default;
            return false;
        }

        ClosestPointsSegmentSegment(a.A, a.B, b.A, b.B, out FixVec2 ca, out FixVec2 cb);
        return TestCircleCircle(new Circle2D(ca, a.Radius), new Circle2D(cb, b.Radius), out contact);
    }

    public static bool TestCapsuleAabb(in Capsule2D cap, in Aabb2D box, out Contact2D contact)
    {
        contact = default;
        if (cap.Radius.Raw < 0)
        {
            return false;
        }

        FixVec2 ab = cap.B - cap.A;
        if (ab.X.Raw == 0 && ab.Y.Raw == 0)
        {
            return TestCircleAabb(new Circle2D(cap.A, cap.Radius), in box, out contact);
        }

        // First test if segment (cap.A, cap.B) intersects box via exact Fix64 parametric slabs
        Fix64 tMin = Fix64.Zero;
        Fix64 tMax = Fix64.One;
        bool segHitsBox = true;
        for (int axis = 0; axis < 2; axis++)
        {
            Fix32 o = axis == 0 ? cap.A.X : cap.A.Y;
            Fix32 d = axis == 0 ? ab.X : ab.Y;
            Fix32 bMin = axis == 0 ? box.Min.X : box.Min.Y;
            Fix32 bMax = axis == 0 ? box.Max.X : box.Max.Y;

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
            FixVec2 pEnter = ClosestPointOnAabb(in box, new FixVec2(
                new Fix32(cap.A.X.Raw + (int)(((Int128)ab.X.Raw * tMin.Raw) >> 32)),
                new Fix32(cap.A.Y.Raw + (int)(((Int128)ab.Y.Raw * tMin.Raw) >> 32))));
            FixVec2 pExit = ClosestPointOnAabb(in box, new FixVec2(
                new Fix32(cap.A.X.Raw + (int)(((Int128)ab.X.Raw * tMax.Raw) >> 32)),
                new Fix32(cap.A.Y.Raw + (int)(((Int128)ab.Y.Raw * tMax.Raw) >> 32))));
            FixVec2 pMid = new FixVec2((pEnter.X + pExit.X) * Fix32.Half, (pEnter.Y + pExit.Y) * Fix32.Half);

            Fix32 left = Fix32.Max(pEnter.X, pExit.X) - box.Min.X;
            Fix32 right = box.Max.X - Fix32.Min(pEnter.X, pExit.X);
            Fix32 bottom = Fix32.Max(pEnter.Y, pExit.Y) - box.Min.Y;
            Fix32 top = box.Max.Y - Fix32.Min(pEnter.Y, pExit.Y);

            Fix32 minEdge = left;
            FixVec2 normal = new FixVec2(Fix32.NegOne, Fix32.Zero);
            if (right < minEdge)
            {
                minEdge = right;
                normal = new FixVec2(Fix32.One, Fix32.Zero);
            }

            if (bottom < minEdge)
            {
                minEdge = bottom;
                normal = new FixVec2(Fix32.Zero, Fix32.NegOne);
            }

            if (top < minEdge)
            {
                minEdge = top;
                normal = new FixVec2(Fix32.Zero, Fix32.One);
            }

            if (minEdge < Fix32.Zero)
            {
                minEdge = Fix32.Zero;
            }

            contact.Hit = 1;
            contact.Normal = normal;
            contact.Penetration = cap.Radius + minEdge;
            contact.Point = pMid;
            return true;
        }

        // Segment is outside box -> evaluate exact minimum distance against endpoints and all 4 box edges
        FixVec2 bestSegPt = cap.A;
        Fix64 bestDistSq = FixVec2.DistanceSq64(cap.A, ClosestPointOnAabb(in box, cap.A));

        Fix64 distSqB = FixVec2.DistanceSq64(cap.B, ClosestPointOnAabb(in box, cap.B));
        if (distSqB < bestDistSq)
        {
            bestDistSq = distSqB;
            bestSegPt = cap.B;
        }

        FixVec2 v00 = new FixVec2(box.Min.X, box.Min.Y);
        FixVec2 v10 = new FixVec2(box.Max.X, box.Min.Y);
        FixVec2 v11 = new FixVec2(box.Max.X, box.Max.Y);
        FixVec2 v01 = new FixVec2(box.Min.X, box.Max.Y);

        CheckCapsuleEdge2D(cap.A, cap.B, v00, v10, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge2D(cap.A, cap.B, v10, v11, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge2D(cap.A, cap.B, v11, v01, in box, ref bestDistSq, ref bestSegPt);
        CheckCapsuleEdge2D(cap.A, cap.B, v01, v00, in box, ref bestDistSq, ref bestSegPt);

        return TestCircleAabb(new Circle2D(bestSegPt, cap.Radius), in box, out contact);
    }

    public static bool TestCircleObb(in Circle2D circle, in Obb2D obb, out Contact2D contact)
    {
        if (circle.Radius.Raw < 0)
        {
            contact = default;
            return false;
        }

        FixVec2 rel = circle.Center - obb.Center;
        FixVec2 localCenter = new FixVec2(Dot64(rel, obb.AxisX).ToFix32(), Dot64(rel, obb.AxisY).ToFix32());
        Aabb2D localBox = Aabb2D.FromCenterHalfExtents(FixVec2.Zero, obb.HalfExtents);

        if (!TestCircleAabb(new Circle2D(localCenter, circle.Radius), in localBox, out Contact2D localContact))
        {
            contact = default;
            return false;
        }

        contact = new Contact2D
        {
            Hit = 1,
            Penetration = localContact.Penetration,
            Normal = obb.AxisX * localContact.Normal.X + obb.AxisY * localContact.Normal.Y,
            Point = obb.Center + obb.AxisX * localContact.Point.X + obb.AxisY * localContact.Point.Y,
        };
        return true;
    }

    /// <summary>
    /// Exact deterministic 2D SAT intersection test between two oriented boxes with minimum translation vector (MTV).
    /// </summary>
    public static bool TestObbObb(in Obb2D a, in Obb2D b, out Contact2D contact)
    {
        contact = default;
        if (a.HalfExtents.X.Raw < 0 || a.HalfExtents.Y.Raw < 0 ||
            b.HalfExtents.X.Raw < 0 || b.HalfExtents.Y.Raw < 0 ||
            a.AxisX.LengthSq64().Raw == 0 || a.AxisY.LengthSq64().Raw == 0 ||
            b.AxisX.LengthSq64().Raw == 0 || b.AxisY.LengthSq64().Raw == 0)
        {
            return false;
        }

        long dx = (long)a.Center.X.Raw - b.Center.X.Raw;
        long dy = (long)a.Center.Y.Raw - b.Center.Y.Raw;

        Fix64 minOverlap = Fix64.MaxValue;
        FixVec2 bestAxis = new FixVec2(Fix32.One, Fix32.Zero);
        Fix64 aExtX = Fix64.FromFix32(a.HalfExtents.X);
        Fix64 aExtY = Fix64.FromFix32(a.HalfExtents.Y);
        Fix64 bExtX = Fix64.FromFix32(b.HalfExtents.X);
        Fix64 bExtY = Fix64.FromFix32(b.HalfExtents.Y);

        for (int axisIdx = 0; axisIdx < 4; axisIdx++)
        {
            FixVec2 axis = axisIdx switch
            {
                0 => a.AxisX,
                1 => a.AxisY,
                2 => b.AxisX,
                _ => b.AxisY,
            };

            Fix64 ra = Fix64.Abs(Dot64(a.AxisX, axis)) * aExtX +
                       Fix64.Abs(Dot64(a.AxisY, axis)) * aExtY;
            Fix64 rb = Fix64.Abs(Dot64(b.AxisX, axis)) * bExtX +
                       Fix64.Abs(Dot64(b.AxisY, axis)) * bExtY;
            Fix64 dist = Dot64Delta(dx, dy, axis);
            Fix64 overlap = (ra + rb) - Fix64.Abs(dist);
            if (overlap < Fix64.Zero)
            {
                return false;
            }

            if (overlap < minOverlap)
            {
                minOverlap = overlap;
                bestAxis = dist < Fix64.Zero ? new FixVec2(-axis.X, -axis.Y) : axis;
            }
        }

        Fix64 bxDot = Dot64(bestAxis, b.AxisX);
        Fix64 byDot = Dot64(bestAxis, b.AxisY);
        Fix32 sx = bxDot.Raw > 0 ? b.HalfExtents.X : (bxDot.Raw < 0 ? -b.HalfExtents.X : Fix32.Zero);
        Fix32 sy = byDot.Raw > 0 ? b.HalfExtents.Y : (byDot.Raw < 0 ? -b.HalfExtents.Y : Fix32.Zero);

        contact.Hit = 1;
        contact.Normal = bestAxis;
        contact.Penetration = minOverlap.ToFix32();
        contact.Point = b.Center + b.AxisX * sx + b.AxisY * sy;
        return true;
    }

    public static bool RaycastAabb(in Ray2D ray, in Aabb2D box, Fix32 maxDistance, out RayHit2D hit)
    {
        hit = default;
        if (maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0))
        {
            return false;
        }

        Fix64 tMin = Fix64.Zero;
        Fix64 tMax = Fix64.FromFix32(maxDistance);
        FixVec2 hitNormal = FixVec2.Zero;

        for (int axis = 0; axis < 2; axis++)
        {
            Fix32 o = axis == 0 ? ray.Origin.X : ray.Origin.Y;
            Fix32 d = axis == 0 ? ray.Direction.X : ray.Direction.Y;
            Fix32 bMin = axis == 0 ? box.Min.X : box.Min.Y;
            Fix32 bMax = axis == 0 ? box.Max.X : box.Max.Y;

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
                FixVec2 n = axis == 0 ? new FixVec2(Fix32.NegOne, Fix32.Zero) : new FixVec2(Fix32.Zero, Fix32.NegOne);

                if (t1 > t2)
                {
                    Fix64 tmp = t1;
                    t1 = t2;
                    t2 = tmp;
                    n = new FixVec2(-n.X, -n.Y);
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

        if (hitNormal.X.Raw == 0 && hitNormal.Y.Raw == 0)
        {
            hitNormal = new FixVec2(-ray.Direction.X, -ray.Direction.Y);
        }

        hit.Hit = 1;
        hit.Distance = dist;
        hit.Point = ray.Origin + ray.Direction * dist;
        hit.Normal = hitNormal;
        return true;
    }

    public static bool RaycastCircle(in Ray2D ray, in Circle2D circle, Fix32 maxDistance, out RayHit2D hit)
    {
        hit = default;
        if (circle.Radius.Raw < 0 || maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0))
        {
            return false;
        }

        FixVec2 m = ray.Origin - circle.Center;
        Fix64 b = Dot64(m, ray.Direction);
        Fix64 rad = Fix64.FromFix32(circle.Radius);
        Fix64 c = m.LengthSq64() - rad * rad;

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

        FixVec2 pt = ray.Origin + ray.Direction * dist;
        FixVec2 normal = (pt - circle.Center).Normalized();
        if (normal.X.Raw == 0 && normal.Y.Raw == 0)
        {
            normal = new FixVec2(-ray.Direction.X, -ray.Direction.Y);
        }

        hit.Hit = 1;
        hit.Distance = dist;
        hit.Point = pt;
        hit.Normal = normal;
        return true;
    }

    public static bool RaycastObb(in Ray2D ray, in Obb2D obb, Fix32 maxDistance, out RayHit2D hit)
    {
        if (maxDistance.Raw < 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0))
        {
            hit = default;
            return false;
        }

        FixVec2 rel = ray.Origin - obb.Center;
        Ray2D localRay = new Ray2D
        {
            Origin = new FixVec2(Dot64(rel, obb.AxisX).ToFix32(), Dot64(rel, obb.AxisY).ToFix32()),
            Direction = new FixVec2(Dot64(ray.Direction, obb.AxisX).ToFix32(), Dot64(ray.Direction, obb.AxisY).ToFix32()),
        };
        Aabb2D localBox = Aabb2D.FromCenterHalfExtents(FixVec2.Zero, obb.HalfExtents);
        if (!RaycastAabb(in localRay, in localBox, maxDistance, out RayHit2D localHit))
        {
            hit = default;
            return false;
        }

        hit = new RayHit2D
        {
            Hit = 1,
            Distance = localHit.Distance,
            Point = obb.Center + obb.AxisX * localHit.Point.X + obb.AxisY * localHit.Point.Y,
            Normal = obb.AxisX * localHit.Normal.X + obb.AxisY * localHit.Normal.Y,
        };
        return true;
    }

    /// <summary>
    /// Swept AABB-vs-AABB test using Minkowski sum expansion (zero tunneling for fast 2D movers).
    /// </summary>
    public static bool SweepAabbAabb(in Aabb2D mover, FixVec2 delta, in Aabb2D target, out SweepHit2D hit)
    {
        hit = default;
        FixVec2 moverExt = mover.HalfExtents;
        Aabb2D expanded = new Aabb2D(target.Min - moverExt, target.Max + moverExt);

        if (expanded.Contains(mover.Center))
        {
            if (TestAabbAabb(in mover, in target, out Contact2D overlap))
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

        Ray2D ray = new Ray2D { Origin = mover.Center, Direction = delta.Normalized() };
        if (!RaycastAabb(in ray, in expanded, len, out RayHit2D rHit))
        {
            return false;
        }

        Fix64 time64 = Fix64.FromFix32(rHit.Distance) / Fix64.FromFix32(len);
        hit.Hit = 1;
        hit.Time = Fix64.Clamp(time64, Fix64.Zero, Fix64.One).ToFix32();
        hit.Normal = rHit.Normal;
        hit.Point = ClosestPointOnAabb(in target, rHit.Point);
        return true;
    }

    /// <summary>
    /// Swept Circle-vs-AABB cast (rounded Minkowski approximation checking flat edges + corner circles).
    /// </summary>
    public static bool SweepCircleAabb(in Circle2D mover, FixVec2 delta, in Aabb2D target, out SweepHit2D hit)
    {
        hit = default;
        if (mover.Radius.Raw < 0)
        {
            return false;
        }

        if (TestCircleAabb(in mover, in target, out Contact2D init))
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

        FixVec2 dir = delta.Normalized();
        Ray2D ray = new Ray2D { Origin = mover.Center, Direction = dir };
        Aabb2D expanded = target.Expanded(mover.Radius);
        if (!RaycastAabb(in ray, in expanded, len, out RayHit2D broadHit))
        {
            return false;
        }

        // Check if impact point lies in a corner Voronoi region -> refine against corner circle
        FixVec2 p = broadHit.Point;
        bool outX = p.X < target.Min.X || p.X > target.Max.X;
        bool outY = p.Y < target.Min.Y || p.Y > target.Max.Y;
        if (outX && outY)
        {
            FixVec2 corner = new FixVec2(
                p.X < target.Min.X ? target.Min.X : target.Max.X,
                p.Y < target.Min.Y ? target.Min.Y : target.Max.Y);
            if (!RaycastCircle(in ray, new Circle2D(corner, mover.Radius), len, out RayHit2D cornerHit))
            {
                return false;
            }

            broadHit = cornerHit;
        }

        Fix64 t64 = Fix64.FromFix32(broadHit.Distance) / Fix64.FromFix32(len);
        hit.Hit = 1;
        hit.Time = Fix64.Clamp(t64, Fix64.Zero, Fix64.One).ToFix32();
        hit.Normal = broadHit.Normal;
        hit.Point = broadHit.Point - broadHit.Normal * mover.Radius;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckCapsuleEdge2D(
        FixVec2 segA,
        FixVec2 segB,
        FixVec2 edgeA,
        FixVec2 edgeB,
        in Aabb2D box,
        ref Fix64 bestDistSq,
        ref FixVec2 bestSegPt)
    {
        ClosestPointsSegmentSegment(segA, segB, edgeA, edgeB, out FixVec2 c1, out _);
        Fix64 distSq = FixVec2.DistanceSq64(c1, ClosestPointOnAabb(in box, c1));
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
    private static Fix64 Dot64(FixVec2 a, FixVec2 b)
    {
        Int128 sum = (Int128)a.X.Raw * b.X.Raw + (Int128)a.Y.Raw * b.Y.Raw;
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
    private static Fix64 Dot64Delta(long dxRaw, long dyRaw, FixVec2 axis)
    {
        Int128 sum = (Int128)dxRaw * axis.X.Raw + (Int128)dyRaw * axis.Y.Raw;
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
