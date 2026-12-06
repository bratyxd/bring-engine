using System;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Collision;

namespace BringEngine.Tests;

public static unsafe class CollisionTests
{
    public static void RunAll()
    {
        Console.WriteLine("\n=== Deterministic 2D/3D Collision, Tilemap & Dynamic BVH Tests ===");
        Assert.Run("Primitives2DContactsRaycastsAndSweeps", &TestPrimitives2DContactsRaycastsAndSweeps);
        Assert.Run("Primitives3DContactsSatTriangleAndFloatPick", &TestPrimitives3DContactsSatTriangleAndFloatPick);
        Assert.Run("TileCollisionGridDdaSlopesAndMoveAndSlide", &TestTileCollisionGridDdaSlopesAndMoveAndSlide);
        Assert.Run("DynamicBvh2DAnd3DChurnBroadphaseAndZeroGc", &TestDynamicBvh2DAnd3DChurnBroadphaseAndZeroGc);
        Assert.Run("RegressionCapsuleAabbLargeSegmentsAndEdgeCases", &TestRegressionCapsuleAabbLargeSegmentsAndEdgeCases);
        Assert.Run("RegressionSweep3DVoronoiAndTileMoveAndSlide", &TestRegressionSweep3DVoronoiAndTileMoveAndSlide);
        Assert.Run("RegressionBvhCapacityTightBoundsAndDirectQueries", &TestRegressionBvhCapacityTightBoundsAndDirectQueries);
        Assert.Run("RegressionLargeCoordsOverflowAndDegenerateObb", &TestRegressionLargeCoordsOverflowAndDegenerateObb);
    }

    private static void TestPrimitives2DContactsRaycastsAndSweeps()
    {
        var cA = new Circle2D(FixVec2.FromFloat(0f, 0f), Fix32.FromInt(2));
        var cB = new Circle2D(FixVec2.FromFloat(3f, 0f), Fix32.FromInt(2));
        Assert.True(Collision2D.TestCircleCircle(in cA, in cB, out Contact2D cc), "Circle-Circle hit");
        Assert.Near(1f, cc.Penetration.ToFloat(), 0.02f, "Circle-Circle MTV penetration");
        Assert.Near(-1f, cc.Normal.X.ToFloat(), 0.02f, "Circle-Circle normal B->A");

        var boxA = Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(0f, 0f), FixVec2.FromFloat(2f, 2f));
        var boxB = Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(3.5f, 0.2f), FixVec2.FromFloat(2f, 2f));
        Assert.True(Collision2D.TestAabbAabb(in boxA, in boxB, out Contact2D ab), "AABB-AABB hit");
        Assert.Near(0.5f, ab.Penetration.ToFloat(), 0.02f, "AABB-AABB MTV depth");

        // OBB-OBB rotated 45 deg SAT
        var obbA = Obb2D.FromAngle(FixVec2.FromFloat(0f, 0f), FixVec2.FromFloat(2f, 1f), Fix32.FromFloat(0.785398f));
        var obbB = Obb2D.FromAngle(FixVec2.FromFloat(2.2f, 0f), FixVec2.FromFloat(1.5f, 1f), Fix32.FromFloat(-0.4f));
        Assert.True(Collision2D.TestObbObb(in obbA, in obbB, out Contact2D obbC), "Rotated OBB-OBB SAT hit");
        Assert.True(obbC.Penetration.Raw > 0, "OBB MTV positive");

        // Applying MTV separates shapes
        obbA.Center = obbA.Center + obbC.Normal * (obbC.Penetration + Fix32.FromFloat(0.05f));
        Assert.True(!Collision2D.TestObbObb(in obbA, in obbB, out _), "OBB MTV cleanly separates boxes");

        // Capsule-Capsule & Circle-Capsule
        var cap1 = new Capsule2D(FixVec2.FromFloat(0f, 0f), FixVec2.FromFloat(0f, 4f), Fix32.One);
        var cap2 = new Capsule2D(FixVec2.FromFloat(1.5f, 1f), FixVec2.FromFloat(1.5f, 3f), Fix32.One);
        Assert.True(Collision2D.TestCapsuleCapsule(in cap1, in cap2, out Contact2D capC), "Capsule2D overlap");
        Assert.Near(0.5f, capC.Penetration.ToFloat(), 0.02f, "Capsule2D depth");

        // Swept AABB catches high-speed mover without tunneling and reports surface contact point
        var mover = Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(-10f, 0f), FixVec2.FromFloat(0.5f, 0.5f));
        var wall = Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(0f, 0f), FixVec2.FromFloat(0.5f, 5f));
        Assert.True(Collision2D.SweepAabbAabb(in mover, FixVec2.FromFloat(20f, 0f), in wall, out SweepHit2D sw), "Swept AABB2D hits thin wall");
        Assert.Near(0.45f, sw.Time.ToFloat(), 0.02f, "Swept AABB2D exact impact time");
        Assert.Near(-1f, sw.Normal.X.ToFloat(), 0.02f, "Swept AABB2D hit normal");
        Assert.Near(-0.5f, sw.Point.X.ToFloat(), 0.02f, "Swept AABB2D contact point lies on target surface");

        // Swept Circle against AABB
        var ball = new Circle2D(FixVec2.FromFloat(-5f, 0f), Fix32.One);
        Assert.True(Collision2D.SweepCircleAabb(in ball, FixVec2.FromFloat(10f, 0f), in wall, out SweepHit2D swC), "Swept Circle2D hits wall");
        Assert.Near(0.35f, swC.Time.ToFloat(), 0.02f, "Swept Circle2D exact impact time");
    }

    private static void TestPrimitives3DContactsSatTriangleAndFloatPick()
    {
        var sA = new Sphere3D(FixVec3.FromFloat(0f, 0f, 0f), Fix32.FromInt(2));
        var sB = new Sphere3D(FixVec3.FromFloat(0f, 3f, 0f), Fix32.FromInt(2));
        Assert.True(Collision3D.TestSphereSphere(in sA, in sB, out Contact3D sc), "Sphere-Sphere hit");
        Assert.Near(1f, sc.Penetration.ToFloat(), 0.02f, "Sphere-Sphere depth");

        var obb1 = Obb3D.FromYaw(FixVec3.FromFloat(0f, 0f, 0f), FixVec3.FromFloat(2f, 1f, 2f), Fix32.FromFloat(0.6f));
        var obb2 = Obb3D.FromYaw(FixVec3.FromFloat(2.5f, 0f, 0f), FixVec3.FromFloat(1.5f, 1f, 1.5f), Fix32.FromFloat(-0.3f));
        Assert.True(Collision3D.TestObbObb(in obb1, in obb2, out Contact3D obbC), "3D OBB-OBB 15-axis SAT hit");
        obb1.Center = obb1.Center + obbC.Normal * (obbC.Penetration + Fix32.FromFloat(0.05f));
        Assert.True(!Collision3D.TestObbObb(in obb1, in obb2, out _), "3D OBB MTV separates cleanly");

        // Triangle Raycast (Fix64 Möller-Trumbore)
        var tri = new Triangle3D(
            FixVec3.FromFloat(-2f, 0f, -2f),
            FixVec3.FromFloat(2f, 0f, -2f),
            FixVec3.FromFloat(0f, 0f, 2f));
        var ray = new Ray3D(FixVec3.FromFloat(0f, 5f, 0f), FixVec3.FromFloat(0f, -1f, 0f));
        Assert.True(Collision3D.RaycastTriangle(in ray, in tri, Fix32.FromInt(20), out RayHit3D triHit), "RaycastTriangle hits");
        Assert.Near(5f, triHit.Distance.ToFloat(), 0.02f, "RaycastTriangle distance");
        Assert.Near(0f, triHit.Point.Y.ToFloat(), 0.02f, "RaycastTriangle Y=0");

        // Swept Sphere-AABB 3D & Swept AABB-AABB 3D surface contact point
        var sp = new Sphere3D(FixVec3.FromFloat(0f, 5f, 0f), Fix32.One);
        var floor = Aabb3D.FromCenterHalfExtents(FixVec3.FromFloat(0f, 0f, 0f), FixVec3.FromFloat(10f, 0.5f, 10f));
        Assert.True(Collision3D.SweepSphereAabb(in sp, FixVec3.FromFloat(0f, -10f, 0f), in floor, out SweepHit3D sw3), "SweepSphereAabb3D hits floor");
        Assert.Near(0.35f, sw3.Time.ToFloat(), 0.02f, "SweepSphereAabb3D impact time");
        Assert.Near(0.5f, sw3.Point.Y.ToFloat(), 0.02f, "SweepSphereAabb3D contact point on floor surface");

        var moverBox3 = Aabb3D.FromCenterHalfExtents(FixVec3.FromFloat(0f, 5f, 0f), FixVec3.FromFloat(0.5f, 0.5f, 0.5f));
        Assert.True(Collision3D.SweepAabbAabb(in moverBox3, FixVec3.FromFloat(0f, -10f, 0f), in floor, out SweepHit3D swBox3), "SweepAabbAabb3D hits floor");
        Assert.Near(0.4f, swBox3.Time.ToFloat(), 0.02f, "SweepAabbAabb3D impact time");
        Assert.Near(0.5f, swBox3.Point.Y.ToFloat(), 0.02f, "SweepAabbAabb3D contact point lies on target surface");

        // Float ray picking helper
        var rayF = new Ray3F(new Vec3(0f, 10f, 0f), new Vec3(0f, -1f, 0f));
        Assert.True(CollisionFloat.RaycastSphere(in rayF, new Vec3(0f, 2f, 0f), 1.5f, 50f, out RayHit3F fh), "CollisionFloat sphere hit");
        Assert.Near(6.5f, fh.Distance, 0.01f, "CollisionFloat distance");
    }

    private static void TestTileCollisionGridDdaSlopesAndMoveAndSlide()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(256 * 1024);

        var grid = TileCollisionGrid.Create(ref arena, 16, 12, Fix32.One);
        // Solid floor along y=0, solid right wall at x=10, one-way platform at y=3, 45-deg slope at (5,1)
        for (int x = 0; x < 16; x++)
        {
            TileCollisionSystem.SetCell(ref grid, x, 0, TileCellKind.Solid);
        }

        for (int y = 0; y < 8; y++)
        {
            TileCollisionSystem.SetCell(ref grid, 10, y, TileCellKind.Solid);
        }

        TileCollisionSystem.SetCell(ref grid, 3, 3, TileCellKind.OneWayPlatform);
        TileCollisionSystem.SetCell(ref grid, 4, 3, TileCellKind.OneWayPlatform);
        TileCollisionSystem.SetCell(ref grid, 5, 1, TileCellKind.Slope45UpRight);

        // DDA Raycast rightwards hits solid wall at x=10
        var ray = new Ray2D(FixVec2.FromFloat(2.5f, 2.5f), FixVec2.FromFloat(1f, 0f));
        Assert.True(TileCollisionSystem.Raycast(in grid, in ray, Fix32.FromInt(20), out TileRayHit2D tHit), "DDA Raycast hits wall");
        Assert.Equal(10, tHit.CellX, "DDA Raycast cell X=10");
        Assert.Near(7.5f, tHit.Distance.ToFloat(), 0.05f, "DDA Raycast distance");

        // MoveAndSlide2D landing on one-way platform from above
        FixVec2 halfExt = FixVec2.FromFloat(0.35f, 0.45f);
        MoveSlideResult2D land = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(3.5f, 4.6f),
            halfExt,
            FixVec2.FromFloat(0f, -0.5f),
            dropThroughOneWay: false);
        Assert.True((land.Flags & MoveSlideFlags.Grounded) != 0 && (land.Flags & MoveSlideFlags.OnOneWay) != 0, "Lands on one-way platform");
        Assert.Near(4.45f, land.NewCenter.Y.ToFloat(), 0.02f, "Rest Y flush on one-way top");

        // Drop through one-way passes cleanly
        MoveSlideResult2D drop = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(3.5f, 4.45f),
            halfExt,
            FixVec2.FromFloat(0f, -0.5f),
            dropThroughOneWay: true);
        Assert.True((drop.Flags & MoveSlideFlags.Grounded) == 0, "dropThroughOneWay passes through platform");

        // Climbing 45-degree slope at (5,1): at x=5.5, slope surface is y=1.5 -> center Y = 1.5 + 0.45 = 1.95
        MoveSlideResult2D slope = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(5.2f, 1.6f),
            halfExt,
            FixVec2.FromFloat(0.3f, -0.1f));
        Assert.True((slope.Flags & MoveSlideFlags.OnSlope) != 0, "MoveAndSlide climbs 45-degree slope");
        Assert.Near(1.95f, slope.NewCenter.Y.ToFloat(), 0.03f, "Slope surface height exact");

        arena.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "TileCollisionGrid zero native leaks");
    }

    private static void TestDynamicBvh2DAnd3DChurnBroadphaseAndZeroGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(2 * 1024 * 1024);
        var bvh2 = DynamicBvh2D.Create(ref arena, 256);
        var bvh3 = DynamicBvh3D.Create(ref arena, 256);
        var rng = DetRng.Create(987654321UL);

        int* p2 = stackalloc int[128];
        int* p3 = stackalloc int[128];
        Aabb3D* boxes3 = arena.Alloc<Aabb3D>(128, 64);

        for (int i = 0; i < 128; i++)
        {
            Fix32 x = rng.NextFix32Range(Fix32.FromInt(-40), Fix32.FromInt(40));
            Fix32 y = rng.NextFix32Range(Fix32.FromInt(-40), Fix32.FromInt(40));
            Fix32 z = rng.NextFix32Range(Fix32.FromInt(-40), Fix32.FromInt(40));
            Aabb2D b2 = Aabb2D.FromCenterHalfExtents(new FixVec2(x, y), FixVec2.FromFloat(1.2f, 1.2f));
            Aabb3D b3 = Aabb3D.FromCenterHalfExtents(new FixVec3(x, y, z), FixVec3.FromFloat(1.2f, 1.2f, 1.2f));
            boxes3[i] = b3;
            uint mask = (i & 1) == 0 ? 1u : 2u;
            p2[i] = Bvh2DSystem.Insert(ref bvh2, in b2, (uint)i, mask);
            p3[i] = Bvh3DSystem.Insert(ref bvh3, in b3, (uint)i, mask);
        }

        // Remove 20 proxies, update 40 proxies, reinsert 20 proxies (stress rotations + free list)
        for (int i = 0; i < 20; i++)
        {
            Assert.True(Bvh2DSystem.Remove(ref bvh2, p2[i]), "BVH2D remove");
            Assert.True(Bvh3DSystem.Remove(ref bvh3, p3[i]), "BVH3D remove");
        }

        for (int i = 20; i < 60; i++)
        {
            FixVec3 shift = FixVec3.FromFloat(3.5f, -2.5f, 1.5f);
            boxes3[i] = new Aabb3D(boxes3[i].Min + shift, boxes3[i].Max + shift);
            Bvh3DSystem.Update(ref bvh3, p3[i], in boxes3[i], shift);
            Aabb2D shifted2 = new Aabb2D(new FixVec2(boxes3[i].Min.X, boxes3[i].Min.Y), new FixVec2(boxes3[i].Max.X, boxes3[i].Max.Y));
            Bvh2DSystem.Update(ref bvh2, p2[i], in shifted2, new FixVec2(shift.X, shift.Y));
        }

        for (int i = 0; i < 20; i++)
        {
            uint mask = (i & 1) == 0 ? 1u : 2u;
            p3[i] = Bvh3DSystem.Insert(ref bvh3, in boxes3[i], (uint)i, mask);
            Aabb2D b2 = new Aabb2D(new FixVec2(boxes3[i].Min.X, boxes3[i].Min.Y), new FixVec2(boxes3[i].Max.X, boxes3[i].Max.Y));
            p2[i] = Bvh2DSystem.Insert(ref bvh2, in b2, (uint)i, mask);
        }

        Assert.Equal(128, bvh3.LeafCount, "BVH3D leaf count preserved after churn");

        // Compare BVH3D AABB query against brute force (every brute-force tight box overlap must be found!)
        var qBox3 = Aabb3D.FromCenterHalfExtents(FixVec3.Zero, FixVec3.FromFloat(15f, 15f, 15f));
        Span<int> hits = stackalloc int[128];
        int bvhHits = Bvh3DSystem.QueryAabb(in bvh3, in qBox3, hits, queryLayerMask: 1u);
        int bruteCount = 0;
        for (int i = 0; i < 128; i += 2)
        {
            if (boxes3[i].Overlaps(in qBox3))
            {
                bruteCount++;
                bool foundInBvh = false;
                for (int h = 0; h < bvhHits; h++)
                {
                    if (bvh3.Nodes[hits[h]].UserId == (uint)i)
                    {
                        foundInBvh = true;
                        break;
                    }
                }

                Assert.True(foundInBvh, $"BVH3D QueryAabb contains brute-force overlap entity {i}");
            }
        }

        Assert.True(bvhHits >= bruteCount, "BVH3D finds all tight overlaps (conservative with fat margin)");

        // Raycast + Broadphase + Float raycast bridge zero-GC audit
        Span<BroadphasePair> pairs = stackalloc BroadphasePair[512];
        var ray3 = new Ray3D(FixVec3.FromFloat(-50f, 0f, 0f), FixVec3.UnitX);
        var ray3F = new Ray3F(new Vec3(-50f, 0f, 0f), Vec3.UnitX);
        Bvh3DSystem.QueryOverlappingPairs(in bvh3, pairs);
        Bvh3DSystem.Raycast(in bvh3, in ray3, Fix32.FromInt(200), out _);
        Bvh3DSystem.RaycastFloat(in bvh3, in ray3F, 200f, out _);

        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 50; iter++)
        {
            Bvh3DSystem.QueryAabb(in bvh3, in qBox3, hits);
            Bvh3DSystem.QueryOverlappingPairs(in bvh3, pairs);
            Bvh3DSystem.Raycast(in bvh3, in ray3, Fix32.FromInt(200), out _);
            Bvh3DSystem.RaycastFloat(in bvh3, in ray3F, 200f, out _);
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        Assert.Equal(0L, gcDelta, "DynamicBvh queries & raycasts allocate 0 GC bytes");

        arena.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "DynamicBvh zero native leaks");
    }

    private static void TestRegressionCapsuleAabbLargeSegmentsAndEdgeCases()
    {
        // C1 (2D): diagonal capsule vs elongated AABB counterexample
        var box2 = new Aabb2D(FixVec2.FromFloat(-10f, 0f), FixVec2.FromFloat(10f, 2f));
        var cap2 = new Capsule2D(FixVec2.FromFloat(0f, 10f), FixVec2.FromFloat(10f, 2.2f), Fix32.FromFloat(0.5f));
        Assert.True(Collision2D.TestCapsuleAabb(in cap2, in box2, out Contact2D c2), "C1 2D diagonal capsule vs elongated AABB hits");
        Assert.Equal((byte)1, c2.Hit, "C1 2D Hit == 1");
        Assert.True(c2.Penetration.Raw > 0, "C1 2D positive penetration");
        FixVec2 push2 = c2.Normal * (c2.Penetration + Fix32.FromFloat(0.02f));
        var sepCap2 = new Capsule2D(cap2.A + push2, cap2.B + push2, cap2.Radius);
        Assert.True(!Collision2D.TestCapsuleAabb(in sepCap2, in box2, out _), "C1 2D capsule separates cleanly after MTV push");

        // C1 (2D): intersecting segment inside box also separates cleanly
        var cap2In = new Capsule2D(FixVec2.FromFloat(0f, 10f), FixVec2.FromFloat(0f, 1.5f), Fix32.FromFloat(0.5f));
        Assert.True(Collision2D.TestCapsuleAabb(in cap2In, in box2, out Contact2D c2In), "C1 2D intersecting capsule hits");
        Assert.Equal((byte)1, c2In.Hit, "C1 2D intersecting Hit == 1");
        Assert.True(c2In.Penetration.Raw > 0, "C1 2D intersecting penetration positive");
        FixVec2 push2In = c2In.Normal * (c2In.Penetration + Fix32.FromFloat(0.02f));
        var sepCap2In = new Capsule2D(cap2In.A + push2In, cap2In.B + push2In, cap2In.Radius);
        Assert.True(!Collision2D.TestCapsuleAabb(in sepCap2In, in box2, out _), "C1 2D intersecting capsule separates cleanly");

        // C1 (3D): diagonal capsule vs elongated AABB counterexample (edge, corner, and face-interior cases)
        var box3 = new Aabb3D(FixVec3.FromFloat(-10f, 0f, -10f), FixVec3.FromFloat(10f, 2f, 10f));
        var cap3Edge = new Capsule3D(FixVec3.FromFloat(0f, 10f, 0f), FixVec3.FromFloat(10f, 2.2f, 0f), Fix32.FromFloat(0.5f));
        Assert.True(Collision3D.TestCapsuleAabb(in cap3Edge, in box3, out Contact3D c3Edge), "C1 3D diagonal capsule vs elongated AABB edge hits");
        Assert.Equal((byte)1, c3Edge.Hit, "C1 3D Hit == 1");
        Assert.True(c3Edge.Penetration.Raw > 0, "C1 3D positive penetration");
        FixVec3 push3 = c3Edge.Normal * (c3Edge.Penetration + Fix32.FromFloat(0.02f));
        var sepCap3 = new Capsule3D(cap3Edge.A + push3, cap3Edge.B + push3, cap3Edge.Radius);
        Assert.True(!Collision3D.TestCapsuleAabb(in sepCap3, in box3, out _), "C1 3D capsule separates cleanly after MTV push");

        var cap3Face = new Capsule3D(FixVec3.FromFloat(0f, 10f, 0f), FixVec3.FromFloat(0f, 2.2f, 0f), Fix32.FromFloat(0.5f));
        Assert.True(Collision3D.TestCapsuleAabb(in cap3Face, in box3, out Contact3D c3Face), "C1 3D capsule vs face interior hits");
        Assert.Near(0.3f, c3Face.Penetration.ToFloat(), 0.02f, "C1 3D face interior penetration");

        var cap3In = new Capsule3D(FixVec3.FromFloat(0f, 10f, 0f), FixVec3.FromFloat(0f, 1.5f, 0f), Fix32.FromFloat(0.5f));
        Assert.True(Collision3D.TestCapsuleAabb(in cap3In, in box3, out Contact3D c3In), "C1 3D intersecting capsule hits");
        FixVec3 push3In = c3In.Normal * (c3In.Penetration + Fix32.FromFloat(0.02f));
        var sepCap3In = new Capsule3D(cap3In.A + push3In, cap3In.B + push3In, cap3In.Radius);
        Assert.True(!Collision3D.TestCapsuleAabb(in sepCap3In, in box3, out _), "C1 3D intersecting capsule separates cleanly");

        // C6: 500x500 terrain triangle raycast returns exact +Y normal without Fix32 cross overflow
        var bigTri = new Triangle3D(
            FixVec3.FromFloat(0f, 0f, 0f),
            FixVec3.FromFloat(0f, 0f, 500f),
            FixVec3.FromFloat(500f, 0f, 0f));
        var downRay = new Ray3D(FixVec3.FromFloat(100f, 10f, 100f), FixVec3.FromFloat(0f, -1f, 0f));
        Assert.True(Collision3D.RaycastTriangle(in downRay, in bigTri, Fix32.FromInt(50), out RayHit3D bigTriHit), "C6 500x500 triangle raycast hits");
        Assert.Near(10f, bigTriHit.Distance.ToFloat(), 0.02f, "C6 500x500 triangle distance");
        Assert.Near(0f, bigTriHit.Normal.X.ToFloat(), 0.01f, "C6 500x500 normal X");
        Assert.Near(1f, bigTriHit.Normal.Y.ToFloat(), 0.01f, "C6 500x500 normal Y == +1");
        Assert.Near(0f, bigTriHit.Normal.Z.ToFloat(), 0.01f, "C6 500x500 normal Z");

        // C6: 400-unit segments & capsules without Int128/Fix64 overflow
        Collision2D.ClosestPointsSegmentSegment(
            FixVec2.FromFloat(0f, 0f), FixVec2.FromFloat(400f, 0f),
            FixVec2.FromFloat(200f, 5f), FixVec2.FromFloat(200f, 405f),
            out FixVec2 seg2C1, out FixVec2 seg2C2);
        Assert.Near(200f, seg2C1.X.ToFloat(), 0.02f, "C6 400-unit 2D c1.X");
        Assert.Near(0f, seg2C1.Y.ToFloat(), 0.02f, "C6 400-unit 2D c1.Y");
        Assert.Near(200f, seg2C2.X.ToFloat(), 0.02f, "C6 400-unit 2D c2.X");
        Assert.Near(5f, seg2C2.Y.ToFloat(), 0.02f, "C6 400-unit 2D c2.Y");

        var longCap3A = new Capsule3D(FixVec3.FromFloat(0f, 0f, 0f), FixVec3.FromFloat(400f, 0f, 0f), Fix32.FromInt(2));
        var longCap3B = new Capsule3D(FixVec3.FromFloat(200f, 3f, -200f), FixVec3.FromFloat(200f, 3f, 200f), Fix32.FromInt(2));
        Assert.True(Collision3D.TestCapsuleCapsule(in longCap3A, in longCap3B, out Contact3D longCapC), "C6 400-unit 3D capsules intersect");
        Assert.Near(1f, longCapC.Penetration.ToFloat(), 0.03f, "C6 400-unit 3D capsule exact depth");
        Assert.Near(-1f, longCapC.Normal.Y.ToFloat(), 0.02f, "C6 400-unit 3D capsule exact normal");

        // C8: OBB contact point lies on B's surface (not hardcoded 0.5 offset on a large box)
        var bigObbA = Obb2D.FromAngle(FixVec2.FromFloat(11.5f, 0f), FixVec2.FromFloat(2f, 2f), Fix32.Zero);
        var bigObbB = Obb2D.FromAngle(FixVec2.FromFloat(0f, 0f), FixVec2.FromFloat(10f, 10f), Fix32.Zero);
        Assert.True(Collision2D.TestObbObb(in bigObbA, in bigObbB, out Contact2D bigObb2C), "C8 large 2D OBB hit");
        Assert.Near(10f, bigObb2C.Point.X.ToFloat(), 0.02f, "C8 2D OBB contact point on B surface");

        var bigObb3A = Obb3D.FromYaw(FixVec3.FromFloat(11.5f, 0f, 0f), FixVec3.FromFloat(2f, 2f, 2f), Fix32.Zero);
        var bigObb3B = Obb3D.FromYaw(FixVec3.FromFloat(0f, 0f, 0f), FixVec3.FromFloat(10f, 10f, 10f), Fix32.Zero);
        Assert.True(Collision3D.TestObbObb(in bigObb3A, in bigObb3B, out Contact3D bigObb3C), "C8 large 3D OBB hit");
        Assert.Near(10f, bigObb3C.Point.X.ToFloat(), 0.02f, "C8 3D OBB contact point on B surface");

        // C8: Negative radii and invalid/NaN rays rejected cleanly
        var negCircle = new Circle2D(FixVec2.Zero, Fix32.NegOne);
        var validCircle = new Circle2D(FixVec2.Zero, Fix32.One);
        Assert.True(!Collision2D.TestCircleCircle(in negCircle, in validCircle, out _), "C8 negative Circle2D radius rejected");
        Assert.True(!Collision2D.TestCircleAabb(in negCircle, in box2, out _), "C8 negative Circle2D vs AABB rejected");
        var negCap2 = new Capsule2D(FixVec2.Zero, FixVec2.One, Fix32.NegOne);
        Assert.True(!Collision2D.TestCapsuleAabb(in negCap2, in box2, out _), "C8 negative Capsule2D radius rejected");

        var negSphere = new Sphere3D(FixVec3.Zero, Fix32.NegOne);
        var validSphere = new Sphere3D(FixVec3.Zero, Fix32.One);
        Assert.True(!Collision3D.TestSphereSphere(in negSphere, in validSphere, out _), "C8 negative Sphere3D radius rejected");
        Assert.True(!Collision3D.TestSphereAabb(in negSphere, in box3, out _), "C8 negative Sphere3D vs AABB rejected");
        var negCap3 = new Capsule3D(FixVec3.Zero, FixVec3.One, Fix32.NegOne);
        Assert.True(!Collision3D.TestCapsuleAabb(in negCap3, in box3, out _), "C8 negative Capsule3D radius rejected");

        var zeroRay2 = new Ray2D { Origin = FixVec2.Zero, Direction = FixVec2.Zero };
        Assert.True(!Collision2D.RaycastAabb(in zeroRay2, in box2, Fix32.FromInt(10), out _), "C8 zero Ray2D direction rejected");
        Assert.True(!Collision2D.RaycastAabb(new Ray2D(FixVec2.Zero, FixVec2.One), in box2, Fix32.NegOne, out _), "C8 negative Ray2D maxDistance rejected");

        var zeroRay3 = new Ray3D { Origin = FixVec3.Zero, Direction = FixVec3.Zero };
        Assert.True(!Collision3D.RaycastAabb(in zeroRay3, in box3, Fix32.FromInt(10), out _), "C8 zero Ray3D direction rejected");
        Assert.True(!Collision3D.RaycastTriangle(in downRay, in bigTri, Fix32.NegOne, out _), "C8 negative Ray3D maxDistance rejected");

        var validRayF = new Ray3F(new Vec3(0f, 10f, 0f), new Vec3(0f, -1f, 0f));
        var nanRayF = new Ray3F { Origin = Vec3.Zero, Direction = new Vec3(float.NaN, 0f, 0f) };
        var zeroRayF = new Ray3F { Origin = Vec3.Zero, Direction = Vec3.Zero };
        Assert.True(!CollisionFloat.RaycastAabb(in validRayF, new Vec3(-1f, -1f, -1f), new Vec3(1f, 1f, 1f), float.NaN, out _), "C8 NaN maxDistance rejected");
        Assert.True(!CollisionFloat.RaycastAabb(in validRayF, new Vec3(-1f, -1f, -1f), new Vec3(1f, 1f, 1f), -5f, out _), "C8 negative float maxDistance rejected");
        Assert.True(!CollisionFloat.RaycastAabb(in nanRayF, new Vec3(-1f, -1f, -1f), new Vec3(1f, 1f, 1f), 50f, out _), "C8 NaN ray direction rejected");
        Assert.True(!CollisionFloat.RaycastSphere(in zeroRayF, Vec3.Zero, 1f, 50f, out _), "C8 zero float ray direction rejected");
        Assert.True(!CollisionFloat.RaycastSphere(in validRayF, Vec3.Zero, -1f, 50f, out _), "C8 negative float sphere radius rejected");
    }

    private static void TestRegressionSweep3DVoronoiAndTileMoveAndSlide()
    {
        // C4: SweepSphereAabb diagonal corner miss at clearance 0.2 -> returns false (no false positive)
        var cube = new Aabb3D(FixVec3.FromFloat(-1f, -1f, -1f), FixVec3.FromFloat(1f, 1f, 1f));
        // Closest point to corner (1,1,1) at distance 1.2 (clearance 0.2): (1,1,1) + (1.2 / sqrt(3))*(1,1,1) ~= (1.6928, 1.6928, 1.6928)
        FixVec3 missClosest = FixVec3.FromFloat(1.6928f, 1.6928f, 1.6928f);
        FixVec3 sweepDirVec = FixVec3.FromFloat(4f, -4f, 0f);
        FixVec3 missStart = missClosest - FixVec3.FromFloat(2f, -2f, 0f);
        var missSphere = new Sphere3D(missStart, Fix32.One);
        Assert.True(!Collision3D.SweepSphereAabb(in missSphere, sweepDirVec, in cube, out _), "C4 corner miss at clearance 0.2 returns false");

        // C4: Glancing corner hit in the (+,+,+) corner Voronoi octant -> hits corner (1,1,1) with exact radial normal
        // Closest point (1.55,1.55,1.55) has distance 0.9526 < 1 to (1,1,1), broadphase hit at y=2 is (1.10,2.0,1.55) (all > 1),
        // and impact center (~1.335, 1.765, 1.55) stays strictly inside the (+,+,+) corner Voronoi region without touching edges first.
        FixVec3 hitClosest = FixVec3.FromFloat(1.55f, 1.55f, 1.55f);
        FixVec3 hitStart = hitClosest - FixVec3.FromFloat(2f, -2f, 0f);
        var hitSphere = new Sphere3D(hitStart, Fix32.One);
        Assert.True(Collision3D.SweepSphereAabb(in hitSphere, sweepDirVec, in cube, out SweepHit3D cornerHit), "C4 glancing corner hit returns true");
        FixVec3 impactCenter = hitStart + sweepDirVec * cornerHit.Time;
        FixVec3 cornerPt = FixVec3.FromFloat(1f, 1f, 1f);
        FixVec3 expectedRadial = (impactCenter - cornerPt).Normalized();
        Assert.Near(expectedRadial.X.ToFloat(), cornerHit.Normal.X.ToFloat(), 0.03f, "C4 corner hit radial normal X");
        Assert.Near(expectedRadial.Y.ToFloat(), cornerHit.Normal.Y.ToFloat(), 0.03f, "C4 corner hit radial normal Y");
        Assert.Near(expectedRadial.Z.ToFloat(), cornerHit.Normal.Z.ToFloat(), 0.03f, "C4 corner hit radial normal Z");
        Assert.Near(1f, cornerHit.Point.X.ToFloat(), 0.03f, "C4 corner hit point X");
        Assert.Near(1f, cornerHit.Point.Y.ToFloat(), 0.03f, "C4 corner hit point Y");
        Assert.Near(1f, cornerHit.Point.Z.ToFloat(), 0.03f, "C4 corner hit point Z");

        // C2 + C7 + C8 TileCollisionGrid regression suite
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(256 * 1024);
        var grid = TileCollisionGrid.Create(ref arena, 16, 12, Fix32.One);

        // Floor along y=0
        for (int x = 0; x < 16; x++)
        {
            TileCollisionSystem.SetCell(ref grid, x, 0, TileCellKind.Solid);
        }

        // 1-tile wall at x=10, y=1..6
        for (int y = 1; y <= 6; y++)
        {
            TileCollisionSystem.SetCell(ref grid, 10, y, TileCellKind.Solid);
        }

        // One-way platform at (2,3) and (3,3) (top at y=4)
        TileCollisionSystem.SetCell(ref grid, 2, 3, TileCellKind.OneWayPlatform);
        TileCollisionSystem.SetCell(ref grid, 3, 3, TileCellKind.OneWayPlatform);

        // Slope45UpRight at (5,1) leading directly onto Solid ledge at (6,1) and (7,1)
        TileCollisionSystem.SetCell(ref grid, 5, 1, TileCellKind.Slope45UpRight);
        TileCollisionSystem.SetCell(ref grid, 6, 1, TileCellKind.Solid);
        TileCollisionSystem.SetCell(ref grid, 7, 1, TileCellKind.Solid);

        // Overhead slope at (8,4) for underside ceiling test
        TileCollisionSystem.SetCell(ref grid, 8, 4, TileCellKind.Slope45UpRight);

        // Slope45UpLeft at (12,1) for raycast slope normal test
        TileCollisionSystem.SetCell(ref grid, 12, 1, TileCellKind.Slope45UpLeft);

        FixVec2 halfExt = FixVec2.FromFloat(0.35f, 0.45f);

        // C2(a): Fast motion delta = 3 * tileSize stops cleanly at 1-tile wall, floor, and one-way without tunneling
        MoveSlideResult2D fastWall = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(8.5f, 2.5f),
            halfExt,
            FixVec2.FromFloat(3f, 0f));
        Assert.True((fastWall.Flags & MoveSlideFlags.WallRight) != 0, "C2(a) fast move hits 1-tile wall");
        Assert.Near(9.65f, fastWall.NewCenter.X.ToFloat(), 0.02f, "C2(a) fast move stops flush at wall X=9.65");
        Assert.Equal(0, fastWall.RemainingVelocity.X.Raw, "C2(a) wall zeroes X velocity");

        MoveSlideResult2D fastFloor = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(2.5f, 3.0f),
            halfExt,
            FixVec2.FromFloat(0f, -3f),
            dropThroughOneWay: true);
        Assert.True((fastFloor.Flags & MoveSlideFlags.Grounded) != 0, "C2(a) fast fall hits 1-tile floor");
        Assert.Near(1.45f, fastFloor.NewCenter.Y.ToFloat(), 0.02f, "C2(a) fast fall stops flush on floor Y=1.45");

        MoveSlideResult2D fastOneWay = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(2.5f, 5.5f),
            halfExt,
            FixVec2.FromFloat(0f, -3f),
            dropThroughOneWay: false);
        Assert.True((fastOneWay.Flags & MoveSlideFlags.Grounded) != 0 && (fastOneWay.Flags & MoveSlideFlags.OnOneWay) != 0, "C2(a) fast fall catches one-way platform");
        Assert.Near(4.45f, fastOneWay.NewCenter.Y.ToFloat(), 0.02f, "C2(a) fast fall rests flush on one-way top Y=4.45");

        // C2(a) initial moderate overlap into solid wall does not bypass wall
        MoveSlideResult2D overlapWall = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(9.75f, 2.5f),
            halfExt,
            FixVec2.FromFloat(0.2f, 0f));
        Assert.True((overlapWall.Flags & MoveSlideFlags.WallRight) != 0, "C2 overlap wall still blocks");
        Assert.Near(9.65f, overlapWall.NewCenter.X.ToFloat(), 0.02f, "C2 overlap wall resolves cleanly to X=9.65");

        // C2(b): Walking smoothly up Slope45UpRight at (5,1) onto Solid plateau at (6,1) without snagging
        FixVec2 climbPos = FixVec2.FromFloat(5.1f, 1.55f);
        for (int tick = 0; tick < 6; tick++)
        {
            MoveSlideResult2D step = TileCollisionSystem.MoveAndSlide2D(
                in grid,
                climbPos,
                halfExt,
                FixVec2.FromFloat(0.25f, -0.08f));
            Assert.True((step.Flags & MoveSlideFlags.WallRight) == 0, $"C2(b) tick {tick} does not snag on solid ledge");
            Assert.True((step.Flags & MoveSlideFlags.Grounded) != 0, $"C2(b) tick {tick} stays grounded while climbing");
            climbPos = step.NewCenter;
        }

        Assert.True(climbPos.X.ToFloat() > 6.4f, "C2(b) climbed fully onto solid plateau");
        Assert.Near(2.45f, climbPos.Y.ToFloat(), 0.02f, "C2(b) stands flush on top of Solid (6,1) ledge");

        // C2(c): Walking downhill from Solid (6,1) onto Slope45UpRight (5,1) stays Grounded | OnSlope without bouncing
        FixVec2 downPos = FixVec2.FromFloat(6.15f, 2.45f);
        for (int tick = 0; tick < 4; tick++)
        {
            MoveSlideResult2D step = TileCollisionSystem.MoveAndSlide2D(
                in grid,
                downPos,
                halfExt,
                FixVec2.FromFloat(-0.25f, -0.05f));
            Assert.True((step.Flags & MoveSlideFlags.Grounded) != 0 && (step.Flags & MoveSlideFlags.OnSlope) != 0,
                $"C2(c) downhill tick {tick} stays Grounded | OnSlope");
            downPos = step.NewCenter;
            float expectedY = 1f + (downPos.X.ToFloat() - 5f) + 0.45f;
            Assert.Near(expectedY, downPos.Y.ToFloat(), 0.03f, $"C2(c) downhill tick {tick} tracks 45-deg slope");
        }

        // C2(d): Jumping into a slope from below hits ceiling and stops at cellBottom
        MoveSlideResult2D slopeCeil = TileCollisionSystem.MoveAndSlide2D(
            in grid,
            FixVec2.FromFloat(8.5f, 3.2f),
            halfExt,
            FixVec2.FromFloat(0f, 1.5f));
        Assert.True((slopeCeil.Flags & MoveSlideFlags.Ceiling) != 0, "C2(d) jumping into slope underside hits Ceiling");
        Assert.Near(3.55f, slopeCeil.NewCenter.Y.ToFloat(), 0.02f, "C2(d) stops cleanly at slope cellBottom - halfExtents.Y");
        Assert.Equal(0, slopeCeil.RemainingVelocity.Y.Raw, "C2(d) zeroes upward velocity");

        // C7: TileCollisionSystem.Raycast clips rays originating far outside the grid
        var farRay = new Ray2D(FixVec2.FromFloat(-50f, 2.5f), FixVec2.FromFloat(1f, 0f));
        Assert.True(TileCollisionSystem.Raycast(in grid, in farRay, Fix32.FromInt(100), out TileRayHit2D farHit), "C7 far outside ray clips and hits grid");
        Assert.Equal(10, farHit.CellX, "C7 far outside ray hits wall at X=10");
        Assert.Near(60f, farHit.Distance.ToFloat(), 0.05f, "C7 far outside ray exact distance=60");
        Assert.Near(-1f, farHit.Normal.X.ToFloat(), 0.02f, "C7 far outside ray normal=(-1,0)");

        // C7: TileCollisionSystem.Raycast intersects 45-degree diagonal slopes with exact 45-degree normals
        var slopeDownRay = new Ray2D(FixVec2.FromFloat(5.5f, 4.0f), FixVec2.FromFloat(0f, -1f));
        Assert.True(TileCollisionSystem.Raycast(in grid, in slopeDownRay, Fix32.FromInt(10), out TileRayHit2D slopeHitR), "C7 ray hits Slope45UpRight diagonal");
        Assert.Equal(5, slopeHitR.CellX, "C7 Slope45UpRight cell X");
        Assert.Equal(1, slopeHitR.CellY, "C7 Slope45UpRight cell Y");
        Assert.Near(2.5f, slopeHitR.Distance.ToFloat(), 0.03f, "C7 Slope45UpRight exact diagonal distance");
        Assert.Near(-0.7071f, slopeHitR.Normal.X.ToFloat(), 0.01f, "C7 Slope45UpRight normal X");
        Assert.Near(0.7071f, slopeHitR.Normal.Y.ToFloat(), 0.01f, "C7 Slope45UpRight normal Y");

        var slopeLeftRay = new Ray2D(FixVec2.FromFloat(15.0f, 1.5f), FixVec2.FromFloat(-1f, 0f));
        Assert.True(TileCollisionSystem.Raycast(in grid, in slopeLeftRay, Fix32.FromInt(10), out TileRayHit2D slopeHitL), "C7 ray hits Slope45UpLeft diagonal");
        Assert.Equal(12, slopeHitL.CellX, "C7 Slope45UpLeft cell X");
        Assert.Near(2.5f, slopeHitL.Distance.ToFloat(), 0.03f, "C7 Slope45UpLeft exact diagonal distance");
        Assert.Near(0.7071f, slopeHitL.Normal.X.ToFloat(), 0.01f, "C7 Slope45UpLeft normal X");
        Assert.Near(0.7071f, slopeHitL.Normal.Y.ToFloat(), 0.01f, "C7 Slope45UpLeft normal Y");

        // Ray passing through the empty upper-left triangle of Slope45UpRight at (5,1) does NOT falsely hit it
        var airRay = new Ray2D(FixVec2.FromFloat(4.8f, 1.3f), FixVec2.FromFloat(0.7071f, 0.7071f));
        Assert.True(!TileCollisionSystem.Raycast(in grid, in airRay, Fix32.FromInt(2), out _), "C7 ray through empty half of slope cell misses");

        // C8: OverlapsSolid handles zero-width tiny boxes cleanly
        var pointInsideWall = new Aabb2D(FixVec2.FromFloat(10.5f, 2.5f), FixVec2.FromFloat(10.5f, 2.5f));
        Assert.True(TileCollisionSystem.OverlapsSolid(in grid, in pointInsideWall), "C8 OverlapsSolid handles zero-size box inside solid");

        arena.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "C2/C7 TileCollisionGrid zero native leaks");
    }

    private static void TestRegressionBvhCapacityTightBoundsAndDirectQueries()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var arena = LinearArena.Create(512 * 1024);

        // C3: Capacity overflow in DynamicBvh2D & DynamicBvh3D (maxProxies = 4) returns -1 cleanly with zero orphan leak
        var bvh2Cap = DynamicBvh2D.Create(ref arena, maxProxies: 4);
        var bvh3Cap = DynamicBvh3D.Create(ref arena, maxProxies: 4);
        Span<int> ids2 = stackalloc int[4];
        Span<int> ids3 = stackalloc int[4];

        for (int i = 0; i < 4; i++)
        {
            var box2 = Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(i * 0.5f, 0f), FixVec2.FromFloat(1f, 1f));
            var box3 = Aabb3D.FromCenterHalfExtents(FixVec3.FromFloat(i * 0.5f, 0f, 0f), FixVec3.FromFloat(1f, 1f, 1f));
            ids2[i] = Bvh2DSystem.Insert(ref bvh2Cap, in box2, (uint)(i + 1));
            ids3[i] = Bvh3DSystem.Insert(ref bvh3Cap, in box3, (uint)(i + 1));
            Assert.True(ids2[i] >= 0, $"C3 BVH2D insert {i} succeeds");
            Assert.True(ids3[i] >= 0, $"C3 BVH3D insert {i} succeeds");
        }

        var extraBox2 = Aabb2D.FromCenterHalfExtents(FixVec2.Zero, FixVec2.One);
        var extraBox3 = Aabb3D.FromCenterHalfExtents(FixVec3.Zero, FixVec3.One);
        Assert.Equal(-1, Bvh2DSystem.Insert(ref bvh2Cap, in extraBox2, 99u), "C3 BVH2D overflow insert returns -1");
        Assert.Equal(-1, Bvh3DSystem.Insert(ref bvh3Cap, in extraBox3, 99u), "C3 BVH3D overflow insert returns -1");
        Assert.Equal(4, bvh2Cap.LeafCount, "C3 BVH2D LeafCount exact");
        Assert.Equal(2 * bvh2Cap.LeafCount - 1, bvh2Cap.NodeCount, "C3 BVH2D NodeCount == 2*LeafCount-1");
        Assert.Equal(4, bvh3Cap.LeafCount, "C3 BVH3D LeafCount exact");
        Assert.Equal(2 * bvh3Cap.LeafCount - 1, bvh3Cap.NodeCount, "C3 BVH3D NodeCount == 2*LeafCount-1");

        // Subsequent Remove -> Insert -> QueryOverlappingPairs work cleanly
        Assert.True(Bvh2DSystem.Remove(ref bvh2Cap, ids2[1]), "C3 BVH2D remove after full");
        Assert.True(Bvh3DSystem.Remove(ref bvh3Cap, ids3[1]), "C3 BVH3D remove after full");
        Assert.Equal(3, bvh2Cap.LeafCount, "C3 BVH2D LeafCount after remove");
        Assert.Equal(5, bvh2Cap.NodeCount, "C3 BVH2D NodeCount after remove");

        int re2 = Bvh2DSystem.Insert(ref bvh2Cap, in extraBox2, 42u);
        int re3 = Bvh3DSystem.Insert(ref bvh3Cap, in extraBox3, 42u);
        Assert.True(re2 >= 0 && re3 >= 0, "C3 re-insert after remove succeeds");
        Assert.Equal(4, bvh2Cap.LeafCount, "C3 BVH2D LeafCount restored");
        Assert.Equal(7, bvh2Cap.NodeCount, "C3 BVH2D NodeCount restored");

        Span<BroadphasePair> pairBuf = stackalloc BroadphasePair[16];
        Assert.True(Bvh2DSystem.QueryOverlappingPairs(in bvh2Cap, pairBuf) > 0, "C3 BVH2D QueryOverlappingPairs works");
        Assert.True(Bvh3DSystem.QueryOverlappingPairs(in bvh3Cap, pairBuf) > 0, "C3 BVH3D QueryOverlappingPairs works");

        // C7: TightBounds used for leaf queries & raycasts even with large FatMargin and O(1) in-fat Update
        var bvh2Tight = DynamicBvh2D.Create(ref arena, maxProxies: 16, fatMargin: Fix32.FromInt(5));
        var bvh3Tight = DynamicBvh3D.Create(ref arena, maxProxies: 16, fatMargin: Fix32.FromInt(5));
        var tBox2 = new Aabb2D(FixVec2.FromFloat(0f, 0f), FixVec2.FromFloat(2f, 2f));
        var tBox3 = new Aabb3D(FixVec3.FromFloat(0f, 0f, 0f), FixVec3.FromFloat(2f, 2f, 2f));
        int tp2 = Bvh2DSystem.Insert(ref bvh2Tight, in tBox2, 7u);
        int tp3 = Bvh3DSystem.Insert(ref bvh3Tight, in tBox3, 7u);

        // Ray inside fat margin (y=3.5) misses tight box [0..2]
        var fatMiss2 = new Ray2D(FixVec2.FromFloat(-10f, 3.5f), FixVec2.FromFloat(1f, 0f));
        var fatMiss3 = new Ray3D(FixVec3.FromFloat(-10f, 3.5f, 1f), FixVec3.UnitX);
        var fatMiss3F = new Ray3F(new Vec3(-10f, 3.5f, 1f), Vec3.UnitX);
        Assert.True(!Bvh2DSystem.Raycast(in bvh2Tight, in fatMiss2, Fix32.FromInt(50), out _), "C7 BVH2D raycast misses fat margin");
        Assert.True(!Bvh3DSystem.Raycast(in bvh3Tight, in fatMiss3, Fix32.FromInt(50), out _), "C7 BVH3D raycast misses fat margin");
        Assert.True(!Bvh3DSystem.RaycastFloat(in bvh3Tight, in fatMiss3F, 50f, out _), "C7 BVH3D RaycastFloat misses fat margin");

        // Ray hitting tight box returns exact distance 10 (not 5 from fat margin)
        var tightHitRay2 = new Ray2D(FixVec2.FromFloat(-10f, 1f), FixVec2.FromFloat(1f, 0f));
        var tightHitRay3 = new Ray3D(FixVec3.FromFloat(-10f, 1f, 1f), FixVec3.UnitX);
        var tightHitRay3F = new Ray3F(new Vec3(-10f, 1f, 1f), Vec3.UnitX);
        Assert.True(Bvh2DSystem.Raycast(in bvh2Tight, in tightHitRay2, Fix32.FromInt(50), out RayHit2D th2), "C7 BVH2D raycast hits tight box");
        Assert.Near(10f, th2.Distance.ToFloat(), 0.02f, "C7 BVH2D raycast exact tight distance");
        Assert.True(Bvh3DSystem.Raycast(in bvh3Tight, in tightHitRay3, Fix32.FromInt(50), out RayHit3D th3), "C7 BVH3D raycast hits tight box");
        Assert.Near(10f, th3.Distance.ToFloat(), 0.02f, "C7 BVH3D raycast exact tight distance");
        Assert.True(Bvh3DSystem.RaycastFloat(in bvh3Tight, in tightHitRay3F, 50f, out RayHit3F th3f), "C7 BVH3D RaycastFloat hits tight box");
        Assert.Near(10f, th3f.Distance, 0.02f, "C7 BVH3D RaycastFloat exact tight distance");

        // Small Update still inside fat margin (returns false) MUST still update TightBounds!
        var movedBox2 = new Aabb2D(FixVec2.FromFloat(1f, 0f), FixVec2.FromFloat(3f, 2f));
        var movedBox3 = new Aabb3D(FixVec3.FromFloat(1f, 0f, 0f), FixVec3.FromFloat(3f, 2f, 2f));
        Assert.True(!Bvh2DSystem.Update(ref bvh2Tight, tp2, in movedBox2), "C7 BVH2D in-fat Update is tree no-op");
        Assert.True(!Bvh3DSystem.Update(ref bvh3Tight, tp3, in movedBox3), "C7 BVH3D in-fat Update is tree no-op");
        Assert.True(Bvh2DSystem.Raycast(in bvh2Tight, in tightHitRay2, Fix32.FromInt(50), out RayHit2D th2Moved), "C7 BVH2D raycast sees updated TightBounds");
        Assert.Near(11f, th2Moved.Distance.ToFloat(), 0.02f, "C7 BVH2D updated TightBounds distance=11");
        Assert.True(Bvh3DSystem.Raycast(in bvh3Tight, in tightHitRay3, Fix32.FromInt(50), out RayHit3D th3Moved), "C7 BVH3D raycast sees updated TightBounds");
        Assert.Near(11f, th3Moved.Distance.ToFloat(), 0.02f, "C7 BVH3D updated TightBounds distance=11");

        // C7: Direct QueryCircle & QuerySphere traversal avoids AABB-corner truncation false negatives
        var bvh2Circ = DynamicBvh2D.Create(ref arena, maxProxies: 16, fatMargin: Fix32.Zero);
        Bvh2DSystem.Insert(ref bvh2Circ, Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(9.5f, 9.5f), FixVec2.FromFloat(0.2f, 0.2f)), 1u);
        Bvh2DSystem.Insert(ref bvh2Circ, Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(-9.5f, 9.5f), FixVec2.FromFloat(0.2f, 0.2f)), 2u);
        Bvh2DSystem.Insert(ref bvh2Circ, Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(9.5f, -9.5f), FixVec2.FromFloat(0.2f, 0.2f)), 3u);
        Bvh2DSystem.Insert(ref bvh2Circ, Aabb2D.FromCenterHalfExtents(FixVec2.FromFloat(-9.5f, -9.5f), FixVec2.FromFloat(0.2f, 0.2f)), 4u);
        Bvh2DSystem.Insert(ref bvh2Circ, Aabb2D.FromCenterHalfExtents(FixVec2.Zero, FixVec2.FromFloat(0.5f, 0.5f)), 99u);

        Span<int> oneSlot = stackalloc int[1];
        var qCircle = new Circle2D(FixVec2.Zero, Fix32.FromInt(10));
        int circHits = Bvh2DSystem.QueryCircle(in bvh2Circ, in qCircle, oneSlot);
        Assert.Equal(1, circHits, "C7 QueryCircle finds center box despite 4 AABB-corner misses and 1-slot buffer");
        Assert.Equal(99u, bvh2Circ.Nodes[oneSlot[0]].UserId, "C7 QueryCircle returned exact center proxy");

        var bvh3Sph = DynamicBvh3D.Create(ref arena, maxProxies: 16, fatMargin: Fix32.Zero);
        for (int sx = -1; sx <= 1; sx += 2)
        {
            for (int sy = -1; sy <= 1; sy += 2)
            {
                for (int sz = -1; sz <= 1; sz += 2)
                {
                    Bvh3DSystem.Insert(
                        ref bvh3Sph,
                        Aabb3D.FromCenterHalfExtents(FixVec3.FromFloat(sx * 9.5f, sy * 9.5f, sz * 9.5f), FixVec3.FromFloat(0.2f, 0.2f, 0.2f)),
                        1u);
                }
            }
        }

        Bvh3DSystem.Insert(ref bvh3Sph, Aabb3D.FromCenterHalfExtents(FixVec3.Zero, FixVec3.FromFloat(0.5f, 0.5f, 0.5f)), 77u);
        var qSphere = new Sphere3D(FixVec3.Zero, Fix32.FromInt(10));
        int sphHits = Bvh3DSystem.QuerySphere(in bvh3Sph, in qSphere, oneSlot);
        Assert.Equal(1, sphHits, "C7 QuerySphere finds center box despite 8 AABB-corner misses and 1-slot buffer");
        Assert.Equal(77u, bvh3Sph.Nodes[oneSlot[0]].UserId, "C7 QuerySphere returned exact center proxy");

        arena.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "C3/C7 DynamicBvh regression zero native leaks");
    }

    private static void TestRegressionLargeCoordsOverflowAndDegenerateObb()
    {
        // WS8-02: Aabb2D & Aabb3D Center/HalfExtents and TestAabbAabb at >= 16384 and <= -16384
        var posBox2A = new Aabb2D(FixVec2.FromFloat(16380f, 16380f), FixVec2.FromFloat(16390f, 16390f));
        var posBox2B = new Aabb2D(FixVec2.FromFloat(16386f, 16380f), FixVec2.FromFloat(16396f, 16390f));
        Assert.Near(16385f, posBox2A.Center.X.ToFloat(), 0.01f, "WS8-02: Aabb2D Center.X near +16385");
        Assert.Near(5f, posBox2A.HalfExtents.X.ToFloat(), 0.01f, "WS8-02: Aabb2D HalfExtents.X == 5");
        Assert.True(Collision2D.TestAabbAabb(in posBox2A, in posBox2B, out Contact2D hitPos2), "WS8-02: Aabb2D overlap straddling +16384 hits");
        Assert.Near(4f, hitPos2.Penetration.ToFloat(), 0.02f, "WS8-02: Aabb2D +16384 overlap depth == 4");
        Assert.Near(-1f, hitPos2.Normal.X.ToFloat(), 0.01f, "WS8-02: Aabb2D +16384 normal points B->A (-X)");

        var negBox2A = new Aabb2D(FixVec2.FromFloat(-16396f, -16390f), FixVec2.FromFloat(-16386f, -16380f));
        var negBox2B = new Aabb2D(FixVec2.FromFloat(-16390f, -16390f), FixVec2.FromFloat(-16380f, -16380f));
        Assert.Near(-16391f, negBox2A.Center.X.ToFloat(), 0.01f, "WS8-02: Aabb2D Center.X near -16391");
        Assert.True(Collision2D.TestAabbAabb(in negBox2A, in negBox2B, out Contact2D hitNeg2), "WS8-02: Aabb2D overlap straddling -16384 hits");
        Assert.Near(4f, hitNeg2.Penetration.ToFloat(), 0.02f, "WS8-02: Aabb2D -16384 overlap depth == 4");

        // Large-span box crossing origin [-20000..+20000] vs edge box [19995..20005]
        var hugeBox2 = new Aabb2D(FixVec2.FromFloat(-20000f, -100f), FixVec2.FromFloat(20000f, 100f));
        var edgeBox2 = new Aabb2D(FixVec2.FromFloat(19995f, -50f), FixVec2.FromFloat(20005f, 50f));
        Assert.Near(20000f, hugeBox2.HalfExtents.X.ToFloat(), 0.05f, "WS8-02: Large-span Aabb2D HalfExtents.X == 20000");
        Assert.True(Collision2D.TestAabbAabb(in hugeBox2, in edgeBox2, out Contact2D hitHuge2), "WS8-02: Large-span Aabb2D hits edge box");
        Assert.Near(5f, hitHuge2.Penetration.ToFloat(), 0.02f, "WS8-02: Large-span Aabb2D overlap depth == 5");

        var posBox3A = new Aabb3D(FixVec3.FromFloat(16380f, 16380f, 16380f), FixVec3.FromFloat(16390f, 16390f, 16390f));
        var posBox3B = new Aabb3D(FixVec3.FromFloat(16386f, 16380f, 16380f), FixVec3.FromFloat(16396f, 16390f, 16390f));
        Assert.Near(16385f, posBox3A.Center.X.ToFloat(), 0.01f, "WS8-02: Aabb3D Center.X near +16385");
        Assert.True(Collision3D.TestAabbAabb(in posBox3A, in posBox3B, out Contact3D hitPos3), "WS8-02: Aabb3D overlap straddling +16384 hits");
        Assert.Near(4f, hitPos3.Penetration.ToFloat(), 0.02f, "WS8-02: Aabb3D +16384 overlap depth == 4");

        var negBox3A = new Aabb3D(FixVec3.FromFloat(-16396f, -16390f, -16390f), FixVec3.FromFloat(-16386f, -16380f, -16380f));
        var negBox3B = new Aabb3D(FixVec3.FromFloat(-16390f, -16390f, -16390f), FixVec3.FromFloat(-16380f, -16380f, -16380f));
        Assert.True(Collision3D.TestAabbAabb(in negBox3A, in negBox3B, out Contact3D hitNeg3), "WS8-02: Aabb3D overlap straddling -16384 hits");
        Assert.Near(4f, hitNeg3.Penetration.ToFloat(), 0.02f, "WS8-02: Aabb3D -16384 overlap depth == 4");

        var hugeBox3 = new Aabb3D(FixVec3.FromFloat(-20000f, -100f, -100f), FixVec3.FromFloat(20000f, 100f, 100f));
        var edgeBox3 = new Aabb3D(FixVec3.FromFloat(19995f, -50f, -50f), FixVec3.FromFloat(20005f, 50f, 50f));
        Assert.True(Collision3D.TestAabbAabb(in hugeBox3, in edgeBox3, out Contact3D hitHuge3), "WS8-02: Large-span Aabb3D hits edge box");
        Assert.Near(5f, hitHuge3.Penetration.ToFloat(), 0.02f, "WS8-02: Large-span Aabb3D overlap depth == 5");

        // WS8-03: 64-bit Dot in TestSpherePlane / TestAabbPlane prevents 32-bit wrap false hit on diagonal planes
        FixVec3 diagNormal = FixVec3.One.Normalized();
        var diagPlane = new Plane3D(diagNormal, Fix32.Zero);
        var farSphere = new Sphere3D(FixVec3.FromFloat(20000f, 20000f, 20000f), Fix32.One);
        Assert.True(!Collision3D.TestSpherePlane(in farSphere, in diagPlane, out _), "WS8-03: Sphere3D(20000,20000,20000) does NOT false-hit diagonal plane");

        var farAabb = Aabb3D.FromCenterHalfExtents(FixVec3.FromFloat(20000f, 20000f, 20000f), FixVec3.One);
        Assert.True(!Collision3D.TestAabbPlane(in farAabb, in diagPlane, out _), "WS8-03: Aabb3D(20000,20000,20000) does NOT false-hit diagonal plane");

        // WS8-03: Large-separation 2D & 3D OBBs do NOT overflow 32-bit center delta or dot products
        var farObb2A = Obb2D.FromAngle(FixVec2.FromFloat(-20000f, 0f), FixVec2.One, Fix32.Zero);
        var farObb2B = Obb2D.FromAngle(FixVec2.FromFloat(20000f, 0f), FixVec2.One, Fix32.Zero);
        Assert.True(!Collision2D.TestObbObb(in farObb2A, in farObb2B, out _), "WS8-03: Separated large-coord Obb2D returns false");

        var farObb3A = Obb3D.FromYaw(FixVec3.FromFloat(-20000f, 0f, 0f), FixVec3.One, Fix32.Zero);
        var farObb3B = Obb3D.FromYaw(FixVec3.FromFloat(20000f, 0f, 0f), FixVec3.One, Fix32.Zero);
        Assert.True(!Collision3D.TestObbObb(in farObb3A, in farObb3B, out _), "WS8-03: Separated large-coord Obb3D returns false");

        // WS8-03: Degenerate zero-axis default(Obb2D) / default(Obb3D) rejected instead of false hitting
        Obb2D defObb2A = default;
        Obb2D defObb2B = default;
        defObb2B.Center = FixVec2.FromFloat(100f, 0f);
        Assert.True(!Collision2D.TestObbObb(in defObb2A, in defObb2B, out _), "WS8-03: default(Obb2D) returns false");

        Obb3D defObb3A = default;
        Obb3D defObb3B = default;
        defObb3B.Center = FixVec3.FromFloat(100f, 0f, 0f);
        Assert.True(!Collision3D.TestObbObb(in defObb3A, in defObb3B, out _), "WS8-03: default(Obb3D) returns false");
    }
}
