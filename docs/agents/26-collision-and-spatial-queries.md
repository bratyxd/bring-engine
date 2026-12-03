# Agent Guide 26 — Deterministic 2D & 3D Collision, Tilemaps & Dynamic BVH (`BringEngine.Simulation.Collision`)

Bring Engine includes a **zero-OOP, zero-GC, bit-identical deterministic (`Fix32`/`Fix64`)** 2D and 3D collision & spatial query toolkit under `BringEngine.Simulation.Collision`. It runs completely headlessly inside `Simulation/` (0 SDL3/GPU dependencies, 100% replay- & rollback-safe) and includes a float `CollisionFloat` ray-picking bridge (`Ray3F` / `RayHit3F`) for `View/` cameras.

> **Need full rigid-body physics (ragdolls, stacked crates, joints, vehicles)?** Keep core lean — add `BepuPhysics` (3D) or `Box2D` bindings directly to `<YourGame>.csproj`. Use `BringEngine.Simulation.Collision` for platformers, top-down action/RPGs, bullet hells, isometric games, shooters, triggers, line-of-sight, tilemap character controllers, and broadphase queries.

---

## 1. Deterministic Shapes & Contact Results (`CollisionShapes.cs`)

All shapes and results are `[StructLayout(LayoutKind.Sequential)]` unmanaged structs using `Fix32` / `FixVec2` / `FixVec3` (plus `Ray3F` / `RayHit3F` using `Vec3` / `float` for View-layer picking):

- **2D Shapes & Results**:
  - `Circle2D` (`Center`, `Radius`; `ToAabb()`)
  - `Aabb2D` (`Min`, `Max`; `FromCenterHalfExtents`, `Center`, `HalfExtents`, `Size`, `Contains`, `Overlaps`, `Union`, `Expanded`, `Perimeter64`)
  - `Capsule2D` (`A`, `B`, `Radius`; `ToAabb()`)
  - `Obb2D` (`Center`, `HalfExtents`, `AxisX`, `AxisY`; `FromAngle`, `ToAabb()`)
  - `Ray2D` (`Origin`, `Direction` — constructor normalizes `Direction`)
  - `Contact2D` (`Normal`, `Point`, `Penetration`, `Hit`)
  - `RayHit2D` (`Point`, `Normal`, `Distance`, `ProxyId`, `UserId`, `Hit`)
  - `SweepHit2D` (`Time` in `[0..1]`, `Normal`, `Point`, `Hit`)
- **3D Shapes & Results**:
  - `Sphere3D` (`Center`, `Radius`; `ToAabb()`)
  - `Aabb3D` (`Min`, `Max`; `FromCenterHalfExtents`, `Center`, `HalfExtents`, `Size`, `Contains`, `Overlaps`, `Union`, `Expanded`, `SurfaceArea64`)
  - `Capsule3D` (`A`, `B`, `Radius`; `ToAabb()`)
  - `Obb3D` (`Center`, `HalfExtents`, `AxisX`, `AxisY`, `AxisZ`; `FromYaw`, `ToAabb()`)
  - `Plane3D` (`Normal`, `Distance` where `Dot(Normal, P) = Distance`; `FromPointNormal`)
  - `Triangle3D` (`A`, `B`, `C`)
  - `Ray3D` (`Origin`, `Direction` — constructor normalizes `Direction`)
  - `Contact3D` (`Normal`, `Point`, `Penetration`, `Hit`)
  - `RayHit3D` (`Point`, `Normal`, `Distance`, `ProxyId`, `UserId`, `Hit`)
  - `SweepHit3D` (`Time` in `[0..1]`, `Normal`, `Point`, `Hit`)
- **Broadphase & View Float Bridge**:
  - `BroadphasePair` (`ProxyA`, `ProxyB`, `UserIdA`, `UserIdB`)
  - `Ray3F` (`Origin`, `Direction` — constructor normalizes `Direction`; wraps `CameraSystem.ScreenToWorldRay` output)
  - `RayHit3F` (`Point`, `Normal`, `Distance`, `ProxyId`, `UserId`, `Hit`)
- **Conventions**:
  - `Contact2D.Normal` / `Contact3D.Normal` point from **B toward A**, so pushing A by `contact.Normal * contact.Penetration` separates A out of B cleanly.
  - Negative radii, negative or `NaN` `maxDistance`, and zero or non-finite ray directions return `false` (`0` for query counts) safely.

---

## 2. Narrowphase 2D (`Collision2D`) & 3D (`Collision3D` / `CollisionFloat`)

### 2D Narrowphase (`Collision2D`)
- **Closest points**: `ClosestPointOnAabb`, `ClosestPointOnSegment`, `ClosestPointsSegmentSegment` (`Int128` overflow-safe for long segments).
- **Overlap + MTV contacts**: `TestCircleCircle`, `TestAabbAabb`, `TestCircleAabb`, `TestCircleCapsule`, `TestCapsuleCapsule`, `TestCapsuleAabb` (exact segment-vs-box slab + 4-edge check), `TestCircleObb`, `TestObbObb` (4-axis SAT with support-point contact on B).
- **Raycasts**: `RaycastAabb`, `RaycastCircle`, `RaycastObb`.
- **Sweeps (anti-tunneling, returning surface contact `Point` on target)**: `SweepAabbAabb`, `SweepCircleAabb` (flat edges + corner circle Voronoi refinement).

### 3D Narrowphase (`Collision3D`) & Float Picking (`CollisionFloat`)
- **Closest points**: `ClosestPointOnAabb`, `ClosestPointOnSegment`, `ClosestPointsSegmentSegment` (`Int128` overflow-safe for long segments).
- **Overlap + MTV contacts**: `TestSphereSphere`, `TestAabbAabb`, `TestSphereAabb`, `TestSphereCapsule`, `TestCapsuleCapsule`, `TestCapsuleAabb` (exact segment-vs-box slab + endpoint/face + 12-edge check), `TestSpherePlane`, `TestAabbPlane`, `TestObbObb` (15-axis SAT with support-point contact on B).
- **Raycasts**: `RaycastAabb`, `RaycastSphere`, `RaycastPlane`, `RaycastObb`, `RaycastTriangle` (overflow-safe Q32.32 `Fix64` Möller–Trumbore + `Fix64` normalized normal, optional `doubleSided = true`).
- **Sweeps (returning surface contact `Point` on target)**: `SweepAabbAabb`, `SweepSphereAabb` (face, edge-capsule, and corner-sphere + 3-incident-edge Voronoi refinement).
- **View-side mouse picking bridge (`CollisionFloat`)**: `RaycastAabb`, `RaycastSphere`, `RaycastPlane` (never call inside `Simulation/`).

```csharp
// Example 1: Deterministic 2D bullet sweep against an enemy AABB
var bullet = new Circle2D(bulletPos, Fix32.FromFloat(0.25f));
if (Collision2D.SweepCircleAabb(in bullet, bulletDelta, in enemyBox, out SweepHit2D hit))
{
    ApplyDamage(enemyIdx, hit.Point, hit.Normal);
}

// Example 2: View-layer mouse picking from CameraSystem.ScreenToWorldRay
Ray camRay = CameraSystem.ScreenToWorldRay(in cam, mouseX, mouseY, screenW, screenH);
var pickRay = new Ray3F(camRay.Origin, camRay.Direction);
if (CollisionFloat.RaycastPlane(in pickRay, Vec3.Zero, Vec3.UnitY, 250f, out RayHit3F groundHit))
{
    cursorWorldPos = groundHit.Point;
}
```

---

## 3. 2D Tilemap Collision & Character Controller (`TileCollisionGrid` + `TileCollisionSystem`)

`TileCollisionGrid` is an arena-backed unmanaged grid of `TileCellKind` cells (`Empty`, `Solid`, `OneWayPlatform`, `Slope45UpRight`, `Slope45UpLeft`) with per-cell `uint LayerMasks`, `TileSize`, and bottom-left world `Origin`.

- **Grid & Query API (`TileCollisionSystem`)**:
  - `TileCollisionGrid.Create(ref LinearArena arena, int width, int height, Fix32 tileSize, FixVec2 origin = default)`
  - `TileCollisionSystem.SetCell(ref TileCollisionGrid grid, int x, int y, TileCellKind kind, uint layerMask = 1u)`
  - `TileCollisionSystem.GetCell(in TileCollisionGrid grid, int x, int y, uint queryLayerMask = 0xFFFF_FFFFu)`
  - `TileCollisionSystem.WorldToCell(in TileCollisionGrid grid, FixVec2 worldPos, out int cx, out int cy)`
  - `TileCollisionSystem.GetCellAabb(in TileCollisionGrid grid, int cx, int cy)`
  - `TileCollisionSystem.OverlapsSolid(in TileCollisionGrid grid, in Aabb2D box, uint queryLayerMask = 0xFFFF_FFFFu)`
  - `TileCollisionSystem.Raycast(in TileCollisionGrid grid, in Ray2D ray, Fix32 maxDistance, out TileRayHit2D hit, uint queryLayerMask = 0xFFFF_FFFFu)` — clips rays originating outside the grid to grid bounds and intersects 45-degree slopes with exact 45-degree normals.
  - `TileCollisionSystem.MoveAndSlide2D(in TileCollisionGrid grid, FixVec2 center, FixVec2 halfExtents, FixVec2 delta, bool dropThroughOneWay = false, uint queryLayerMask = 0xFFFF_FFFFu)` — returns `MoveSlideResult2D` (`NewCenter`, `RemainingVelocity`, `Flags` of type `MoveSlideFlags`: `None`, `Grounded`, `Ceiling`, `WallLeft`, `WallRight`, `OnSlope`, `OnOneWay`). Automatically substeps large deltas, scans swept cell ranges, resolves solid overlaps, prevents slope-to-solid-ledge snagging, blocks slope undersides as ceilings, and snaps smoothly downhill onto slopes.

```csharp
// Startup (Level or Persistent arena):
TileCollisionGrid grid = TileCollisionGrid.Create(ref levelArena, width: 128, height: 64, tileSize: Fix32.One);
TileCollisionSystem.SetCell(ref grid, 10, 4, TileCellKind.Solid);
TileCollisionSystem.SetCell(ref grid, 11, 4, TileCellKind.Slope45UpRight);
TileCollisionSystem.SetCell(ref grid, 14, 6, TileCellKind.OneWayPlatform);

// Deterministic Fixed-Tick Platformer / Top-Down Character Movement:
MoveSlideResult2D move = TileCollisionSystem.MoveAndSlide2D(
    in grid,
    playerCenter,
    playerHalfExtents,
    velocity * fixedDt,
    dropThroughOneWay: inputDownAndJump);

playerCenter = move.NewCenter;
if ((move.Flags & MoveSlideFlags.Grounded) != 0)
{
    velocity.Y = Fix32.Zero;
    canJump = true;
}

if ((move.Flags & MoveSlideFlags.Ceiling) != 0 && velocity.Y > Fix32.Zero)
{
    velocity.Y = Fix32.Zero;
}

if ((move.Flags & (MoveSlideFlags.WallLeft | MoveSlideFlags.WallRight)) != 0)
{
    velocity.X = Fix32.Zero;
}

// Fast grid DDA line-of-sight raycast (0 GC):
var losRay = new Ray2D(enemyEye, dir);
if (TileCollisionSystem.Raycast(in grid, in losRay, maxRange, out TileRayHit2D wallHit))
{
    int hitTileX = wallHit.CellX;
    int hitTileY = wallHit.CellY;
}
```

---

## 4. Dynamic 2D & 3D BVH (`DynamicBvh2D` / `DynamicBvh3D`)

For broadphase queries across hundreds or thousands of moving entities, allocate a `DynamicBvh2D` (`Bvh2DSystem`) or `DynamicBvh3D` (`Bvh3DSystem`) in a `Persistent` or `Level` `LinearArena`. Internal nodes use fat AABBs (`Bounds` with `FatMargin` + displacement prediction) and AVL height-balanced rotations so moving entities rarely re-insert, while leaves also store exact `TightBounds` (always refreshed on `Insert` and `Update`) used for exact leaf filtering in `QueryAabb`, `QueryCircle`/`QuerySphere`, `Raycast`, `RaycastFloat`, and `QueryOverlappingPairs`.

- **Capacity**: `Insert` checks required node capacity before allocating and returns `-1` cleanly when full (`LeafCount >= MaxProxies` or node pool exhausted), without leaking orphan leaves.
- **2D (`DynamicBvh2D` + `Bvh2DSystem`)**:
  - `DynamicBvh2D.Create(ref LinearArena arena, int maxProxies, Fix32? fatMargin = null)`
  - `Bvh2DSystem.Insert(ref bvh, in tightBounds, uint userId, uint layerMask = 1u)` -> `int proxyId` (`-1` if full)
  - `Bvh2DSystem.Remove(ref bvh, int proxyId)` -> `bool`
  - `Bvh2DSystem.Update(ref bvh, int proxyId, in tightBounds, FixVec2 displacement = default)` -> `bool` (`true` if reinserted; `false` for O(1) in-fat update where `TightBounds` is still refreshed)
  - `Bvh2DSystem.QueryAabb(in bvh, in queryBox, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)` -> `int`
  - `Bvh2DSystem.QueryCircle(in bvh, in circle, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)` -> `int`
  - `Bvh2DSystem.Raycast(in bvh, in ray, Fix32 maxDistance, out RayHit2D closestHit, uint queryLayerMask = 0xFFFF_FFFFu)` -> `bool`
  - `Bvh2DSystem.QueryOverlappingPairs(in bvh, Span<BroadphasePair> outPairs, uint queryLayerMask = 0xFFFF_FFFFu)` -> `int`
- **3D (`DynamicBvh3D` + `Bvh3DSystem`)**:
  - `DynamicBvh3D.Create(ref LinearArena arena, int maxProxies, Fix32? fatMargin = null)`
  - `Bvh3DSystem.Insert(ref bvh, in tightBounds, uint userId, uint layerMask = 1u)` -> `int proxyId` (`-1` if full)
  - `Bvh3DSystem.Remove(ref bvh, int proxyId)` -> `bool`
  - `Bvh3DSystem.Update(ref bvh, int proxyId, in tightBounds, FixVec3 displacement = default)` -> `bool`
  - `Bvh3DSystem.QueryAabb(in bvh, in queryBox, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)` -> `int`
  - `Bvh3DSystem.QuerySphere(in bvh, in sphere, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)` -> `int`
  - `Bvh3DSystem.Raycast(in bvh, in ray, Fix32 maxDistance, out RayHit3D closestHit, uint queryLayerMask = 0xFFFF_FFFFu)` -> `bool`
  - `Bvh3DSystem.RaycastFloat(in bvh, in ray3F, float maxDistance, out RayHit3F closestHit, uint queryLayerMask = 0xFFFF_FFFFu)` -> `bool`
  - `Bvh3DSystem.QueryOverlappingPairs(in bvh, Span<BroadphasePair> outPairs, uint queryLayerMask = 0xFFFF_FFFFu)` -> `int`

```csharp
// Startup:
DynamicBvh3D bvh = DynamicBvh3D.Create(ref levelArena, maxProxies: 4096, fatMargin: Fix32.FromFloat(0.25f));

// Insert entity with layer bitmask:
int proxyId = Bvh3DSystem.Insert(ref bvh, in entityBounds, userId: entityId.Raw, layerMask: LayerEnemy);

// Update when entity moves (O(1) no-op if still inside fat AABB, TightBounds always refreshed):
Bvh3DSystem.Update(ref bvh, proxyId, in newBounds, displacement);

// Zero-GC stack-based area overlap queries (return proxy IDs; look up UserId via bvh.Nodes[proxyId].UserId):
Span<int> hits = stackalloc int[64];
int hitCount = Bvh3DSystem.QueryAabb(in bvh, in explosionBounds, hits, queryLayerMask: LayerEnemy);
for (int i = 0; i < hitCount; i++)
{
    uint enemyRaw = bvh.Nodes[hits[i]].UserId;
    ApplyExplosion(new EntityId(enemyRaw));
}

int sphereCount = Bvh3DSystem.QuerySphere(in bvh, in auraSphere, hits, queryLayerMask: LayerEnemy);

// Deterministic Fix32 raycast or View-side float ray picking:
if (Bvh3DSystem.Raycast(in bvh, in fixRay, maxDist, out RayHit3D rayHit, queryLayerMask: LayerEnemy | LayerWorld))
{
    uint hitEntityRaw = rayHit.UserId;
}

Ray camRay = CameraSystem.ScreenToWorldRay(in cam, mouseX, mouseY, screenW, screenH);
var pickRay = new Ray3F(camRay.Origin, camRay.Direction);
if (Bvh3DSystem.RaycastFloat(in bvh, in pickRay, 200f, out RayHit3F pickHit, queryLayerMask: LayerSelectable))
{
    SelectEntity(new EntityId(pickHit.UserId));
}

// Broadphase overlapping pairs (zero-GC caller Span):
Span<BroadphasePair> pairs = stackalloc BroadphasePair[1024];
int pairCount = Bvh3DSystem.QueryOverlappingPairs(in bvh, pairs);

// Remove on despawn:
Bvh3DSystem.Remove(ref bvh, proxyId);
```

- All BVH queries use bounded fixed stack traversal (zero recursion, zero heap/GC allocations, zero native leaks when the backing `LinearArena` is reset or disposed).
