using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;

namespace BringEngine.Simulation.Collision;

public enum TileCellKind : byte
{
    Empty = 0,
    Solid = 1,
    OneWayPlatform = 2,   // Solid from above only (passable from below or when dropThrough == true)
    Slope45UpRight = 3,   // Bottom-left to top-right 45-degree ramp
    Slope45UpLeft = 4,    // Top-left to bottom-right 45-degree ramp
}

[Flags]
public enum MoveSlideFlags : byte
{
    None = 0,
    Grounded = 1 << 0,
    Ceiling = 1 << 1,
    WallLeft = 1 << 2,
    WallRight = 1 << 3,
    OnSlope = 1 << 4,
    OnOneWay = 1 << 5,
}

[StructLayout(LayoutKind.Sequential)]
public struct TileRayHit2D
{
    public FixVec2 Point;
    public FixVec2 Normal;
    public Fix32 Distance;
    public int CellX;
    public int CellY;
    public TileCellKind CellKind;
    public byte Hit;
}

[StructLayout(LayoutKind.Sequential)]
public struct MoveSlideResult2D
{
    public FixVec2 NewCenter;
    public FixVec2 RemainingVelocity;
    public MoveSlideFlags Flags;
}

/// <summary>
/// Unmanaged deterministic 2D tilemap collision grid allocated inside a LinearArena (0 GC, 0 leaks).
/// Supports solid walls, one-way platforms, 45-degree slopes, layer masks, fast DDA raycasts, and MoveAndSlide2D.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TileCollisionGrid
{
    public TileCellKind* Cells;
    public uint* LayerMasks;
    public int Width;
    public int Height;
    public Fix32 TileSize;
    public FixVec2 Origin; // Bottom-left world coordinate of cell (0, 0)

    public static TileCollisionGrid Create(
        ref LinearArena arena,
        int width,
        int height,
        Fix32 tileSize,
        FixVec2 origin = default)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        if (tileSize.Raw <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tileSize));
        }

        int count = checked(width * height);
        TileCellKind* cells = arena.Alloc<TileCellKind>(count, 64);
        uint* masks = arena.AllocUninitialized<uint>(count, 64);
        for (int i = 0; i < count; i++)
        {
            masks[i] = 1u;
        }

        return new TileCollisionGrid
        {
            Cells = cells,
            LayerMasks = masks,
            Width = width,
            Height = height,
            TileSize = tileSize,
            Origin = origin,
        };
    }
}

public static unsafe class TileCollisionSystem
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetCell(ref TileCollisionGrid grid, int x, int y, TileCellKind kind, uint layerMask = 1u)
    {
        if ((uint)x >= (uint)grid.Width || (uint)y >= (uint)grid.Height)
        {
            return;
        }

        int idx = y * grid.Width + x;
        grid.Cells[idx] = kind;
        grid.LayerMasks[idx] = layerMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TileCellKind GetCell(in TileCollisionGrid grid, int x, int y, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        if ((uint)x >= (uint)grid.Width || (uint)y >= (uint)grid.Height)
        {
            return TileCellKind.Empty;
        }

        int idx = y * grid.Width + x;
        if ((grid.LayerMasks[idx] & queryLayerMask) == 0u)
        {
            return TileCellKind.Empty;
        }

        return grid.Cells[idx];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WorldToCell(in TileCollisionGrid grid, FixVec2 worldPos, out int cx, out int cy)
    {
        Fix32 rx = (worldPos.X - grid.Origin.X) / grid.TileSize;
        Fix32 ry = (worldPos.Y - grid.Origin.Y) / grid.TileSize;
        cx = rx.ToIntFloor();
        cy = ry.ToIntFloor();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Aabb2D GetCellAabb(in TileCollisionGrid grid, int cx, int cy)
    {
        Fix32 x0 = grid.Origin.X + grid.TileSize * cx;
        Fix32 y0 = grid.Origin.Y + grid.TileSize * cy;
        return new Aabb2D(new FixVec2(x0, y0), new FixVec2(x0 + grid.TileSize, y0 + grid.TileSize));
    }

    /// <summary>
    /// Returns true if an AABB overlaps any solid tile matching queryLayerMask.
    /// </summary>
    public static bool OverlapsSolid(in TileCollisionGrid grid, in Aabb2D box, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        Fix32 eps = new Fix32(4); // Tiny inward epsilon so flush edge contact does not spuriously overlap adjacent cell
        Fix32 minXPos = box.Min.X + eps;
        Fix32 maxXPos = box.Max.X - eps;
        if (minXPos > maxXPos)
        {
            Fix32 midX = (box.Min.X + box.Max.X) * Fix32.Half;
            minXPos = midX;
            maxXPos = midX;
        }

        Fix32 minYPos = box.Min.Y + eps;
        Fix32 maxYPos = box.Max.Y - eps;
        if (minYPos > maxYPos)
        {
            Fix32 midY = (box.Min.Y + box.Max.Y) * Fix32.Half;
            minYPos = midY;
            maxYPos = midY;
        }

        WorldToCell(in grid, new FixVec2(minXPos, minYPos), out int minX, out int minY);
        WorldToCell(in grid, new FixVec2(maxXPos, maxYPos), out int maxX, out int maxY);

        int x0 = Math.Max(0, minX);
        int y0 = Math.Max(0, minY);
        int x1 = Math.Min(grid.Width - 1, maxX);
        int y1 = Math.Min(grid.Height - 1, maxY);

        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                TileCellKind kind = GetCell(in grid, x, y, queryLayerMask);
                if (kind == TileCellKind.Solid)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Deterministic 2D Amanatides-Woo DDA grid raycast against solid and 45-degree slope tiles (0 GC, pure integer Fix64 stepping).
    /// Clips rays originating outside the grid to the grid outer bounds before stepping.
    /// </summary>
    public static bool Raycast(
        in TileCollisionGrid grid,
        in Ray2D ray,
        Fix32 maxDistance,
        out TileRayHit2D hit,
        uint queryLayerMask = 0xFFFF_FFFFu)
    {
        hit = default;
        if (maxDistance.Raw <= 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0))
        {
            return false;
        }

        Aabb2D gridBox = new Aabb2D(
            grid.Origin,
            new FixVec2(grid.Origin.X + grid.TileSize * grid.Width, grid.Origin.Y + grid.TileSize * grid.Height));

        Fix64 tStart = Fix64.Zero;
        FixVec2 normal = new FixVec2(-ray.Direction.X, -ray.Direction.Y);
        if (!gridBox.Contains(ray.Origin))
        {
            if (!Collision2D.RaycastAabb(in ray, in gridBox, maxDistance, out RayHit2D entryHit))
            {
                return false;
            }

            tStart = Fix64.FromFix32(entryHit.Distance);
            normal = entryHit.Normal;
        }

        Fix64 ts = Fix64.FromFix32(grid.TileSize);
        Fix64 ox0 = Fix64.FromFix32(ray.Origin.X - grid.Origin.X);
        Fix64 oy0 = Fix64.FromFix32(ray.Origin.Y - grid.Origin.Y);
        Fix64 dx = Fix64.FromFix32(ray.Direction.X);
        Fix64 dy = Fix64.FromFix32(ray.Direction.Y);
        Fix64 maxD = Fix64.FromFix32(maxDistance);

        Fix64 oxStart = ox0 + dx * tStart;
        Fix64 oyStart = oy0 + dy * tStart;

        int stepX = dx.Raw > 0 ? 1 : (dx.Raw < 0 ? -1 : 0);
        int stepY = dy.Raw > 0 ? 1 : (dy.Raw < 0 ? -1 : 0);

        int cx = (oxStart / ts).ToIntFloor();
        int cy = (oyStart / ts).ToIntFloor();

        if (cx < 0 && stepX > 0)
        {
            cx = 0;
        }
        else if (cx >= grid.Width && stepX < 0)
        {
            cx = grid.Width - 1;
        }

        if (cy < 0 && stepY > 0)
        {
            cy = 0;
        }
        else if (cy >= grid.Height && stepY < 0)
        {
            cy = grid.Height - 1;
        }

        if ((uint)cx >= (uint)grid.Width || (uint)cy >= (uint)grid.Height)
        {
            return false;
        }

        Fix64 tDeltaX = stepX != 0 ? Fix64.Abs(ts / dx) : Fix64.MaxValue;
        Fix64 tDeltaY = stepY != 0 ? Fix64.Abs(ts / dy) : Fix64.MaxValue;

        Fix64 nextGridX = Fix64.FromInt(stepX > 0 ? cx + 1 : cx) * ts;
        Fix64 nextGridY = Fix64.FromInt(stepY > 0 ? cy + 1 : cy) * ts;
        Fix64 tMaxX = stepX != 0 ? AddSaturating(tStart, (nextGridX - oxStart) / dx) : Fix64.MaxValue;
        Fix64 tMaxY = stepY != 0 ? AddSaturating(tStart, (nextGridY - oyStart) / dy) : Fix64.MaxValue;

        if (tMaxX < tStart)
        {
            tMaxX = tStart;
        }

        if (tMaxY < tStart)
        {
            tMaxY = tStart;
        }

        Fix64 tCur = tStart;
        int maxSteps = grid.Width + grid.Height + 8;

        for (int iter = 0; iter < maxSteps; iter++)
        {
            if ((uint)cx >= (uint)grid.Width || (uint)cy >= (uint)grid.Height || tCur > maxD)
            {
                return false;
            }

            TileCellKind kind = GetCell(in grid, cx, cy, queryLayerMask);
            if (kind == TileCellKind.Solid)
            {
                Fix32 dist = tCur.ToFix32();
                hit.Hit = 1;
                hit.Distance = dist;
                hit.Point = ray.Origin + ray.Direction * dist;
                hit.Normal = normal;
                hit.CellX = cx;
                hit.CellY = cy;
                hit.CellKind = kind;
                return true;
            }
            else if (kind == TileCellKind.Slope45UpRight || kind == TileCellKind.Slope45UpLeft)
            {
                Fix64 tExit = Fix64.Min(Fix64.Min(tMaxX, tMaxY), maxD);
                Fix64 lxEnter = ox0 + dx * tCur - Fix64.FromInt(cx) * ts;
                Fix64 lyEnter = oy0 + dy * tCur - Fix64.FromInt(cy) * ts;

                Fix64 hEnter;
                Fix64 dh;
                FixVec2 slopeNormal;
                if (kind == TileCellKind.Slope45UpRight)
                {
                    hEnter = lyEnter - lxEnter;
                    dh = dy - dx;
                    slopeNormal = new FixVec2(new Fix32(-46341), new Fix32(46341));
                }
                else
                {
                    hEnter = lxEnter + lyEnter - ts;
                    dh = dx + dy;
                    slopeNormal = new FixVec2(new Fix32(46341), new Fix32(46341));
                }

                if (hEnter.Raw <= 0)
                {
                    Fix32 dist = tCur.ToFix32();
                    hit.Hit = 1;
                    hit.Distance = dist;
                    hit.Point = ray.Origin + ray.Direction * dist;
                    hit.Normal = normal;
                    hit.CellX = cx;
                    hit.CellY = cy;
                    hit.CellKind = kind;
                    return true;
                }

                if (dh.Raw < 0)
                {
                    Fix64 dt = hEnter / (-dh);
                    Fix64 tHit = AddSaturating(tCur, dt);
                    if (tHit <= tExit)
                    {
                        Fix32 dist = tHit.ToFix32();
                        hit.Hit = 1;
                        hit.Distance = dist;
                        hit.Point = ray.Origin + ray.Direction * dist;
                        hit.Normal = slopeNormal;
                        hit.CellX = cx;
                        hit.CellY = cy;
                        hit.CellKind = kind;
                        return true;
                    }
                }
            }

            if (tMaxX < tMaxY)
            {
                tCur = tMaxX;
                tMaxX = AddSaturating(tMaxX, tDeltaX);
                cx += stepX;
                normal = new FixVec2(stepX > 0 ? Fix32.NegOne : Fix32.One, Fix32.Zero);
            }
            else
            {
                tCur = tMaxY;
                tMaxY = AddSaturating(tMaxY, tDeltaY);
                cy += stepY;
                normal = new FixVec2(Fix32.Zero, stepY > 0 ? Fix32.NegOne : Fix32.One);
            }
        }

        return false;
    }

    /// <summary>
    /// Deterministic 2D character Move-and-Slide against TileCollisionGrid.
    /// Automatically substeps large deltas, scans swept cell ranges, resolves initial overlaps cleanly,
    /// handles solid walls, ceilings (including slope undersides), floors, one-way platforms (with optional dropThrough),
    /// seamless slope-to-ledge climbs, and downhill slope snapping with zero GC allocations.
    /// </summary>
    public static MoveSlideResult2D MoveAndSlide2D(
        in TileCollisionGrid grid,
        FixVec2 center,
        FixVec2 halfExtents,
        FixVec2 delta,
        bool dropThroughOneWay = false,
        uint queryLayerMask = 0xFFFF_FFFFu)
    {
        Fix32 skin = new Fix32(8); // ~0.00012 units skin inset to prevent edge snagging
        FixVec2 pos = center;
        FixVec2 vel = delta;

        Fix32 quarterTile = grid.TileSize * Fix32.FromFloat(0.25f);
        Fix32 halfTile = grid.TileSize * Fix32.Half;
        Fix32 maxStep = Fix32.Min(Fix32.Max(halfExtents.X, quarterTile), halfTile);
        if (maxStep.Raw <= 0)
        {
            maxStep = new Fix32(1024);
        }

        Fix32 maxDelta = Fix32.Max(Fix32.Abs(delta.X), Fix32.Abs(delta.Y));
        int steps = 1;
        if (maxDelta > maxStep)
        {
            long rawSteps = ((long)maxDelta.Raw + maxStep.Raw - 1) / maxStep.Raw;
            steps = rawSteps > 64 ? 64 : (int)rawSteps;
        }

        Fix32 remX = delta.X;
        Fix32 remY = delta.Y;
        bool blockedX = false;
        bool blockedY = false;
        MoveSlideFlags wallCeilFlags = MoveSlideFlags.None;
        MoveSlideFlags groundFlags = MoveSlideFlags.None;
        bool wasGrounded = IsGroundedAt(in grid, pos, halfExtents, skin, dropThroughOneWay, queryLayerMask, out bool wasOnSlope);

        for (int step = 0; step < steps; step++)
        {
            int remainingSteps = steps - step;
            Fix32 stepDx = blockedX
                ? Fix32.Zero
                : (remainingSteps == 1 ? remX : new Fix32(remX.Raw / remainingSteps));
            Fix32 stepDy = blockedY
                ? Fix32.Zero
                : (remainingSteps == 1 ? remY : new Fix32(remY.Raw / remainingSteps));

            remX -= stepDx;
            remY -= stepDy;

            // 1. Horizontal axis swept pass
            if (stepDx.Raw != 0)
            {
                Fix32 targetX = pos.X + stepDx;
                Fix32 prevLeft = pos.X - halfExtents.X;
                Fix32 prevRight = pos.X + halfExtents.X;
                Fix32 minY = pos.Y - halfExtents.Y + skin;
                Fix32 maxY = pos.Y + halfExtents.Y - skin;
                if (minY > maxY)
                {
                    minY = pos.Y;
                    maxY = pos.Y;
                }

                Fix32 sweepMinX = stepDx.Raw > 0 ? prevLeft + skin : targetX - halfExtents.X;
                Fix32 sweepMaxX = stepDx.Raw > 0 ? targetX + halfExtents.X : prevRight - skin;
                if (sweepMinX > sweepMaxX)
                {
                    Fix32 midX = (sweepMinX + sweepMaxX) * Fix32.Half;
                    sweepMinX = midX;
                    sweepMaxX = midX;
                }

                WorldToCell(in grid, new FixVec2(sweepMinX, minY), out int minCx, out int minCy);
                WorldToCell(in grid, new FixVec2(sweepMaxX, maxY), out int maxCx, out int maxCy);

                int y0 = Math.Max(0, minCy);
                int y1 = Math.Min(grid.Height - 1, maxCy);
                int x0 = Math.Max(0, minCx);
                int x1 = Math.Min(grid.Width - 1, maxCx);
                Fix32 footYBeforeX = pos.Y - halfExtents.Y;

                if (stepDx.Raw > 0)
                {
                    Fix32 clampedX = targetX;
                    bool hitWall = false;
                    for (int cy = y0; cy <= y1; cy++)
                    {
                        Fix32 cellTop = grid.Origin.Y + grid.TileSize * (cy + 1);
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            TileCellKind kind = GetCell(in grid, cx, cy, queryLayerMask);
                            Fix32 cellLeft = grid.Origin.X + grid.TileSize * cx;
                            bool blocksRight = (kind == TileCellKind.Solid &&
                                                !IsSlopeAdjacentLedge(in grid, cx, cy, pos, halfExtents, skin, queryLayerMask)) ||
                                               (kind == TileCellKind.Slope45UpLeft && pos.X < cellLeft && footYBeforeX < cellTop - skin);
                            if (blocksRight)
                            {
                                Fix32 candidate = cellLeft - halfExtents.X;
                                if (prevLeft < cellLeft && targetX + halfExtents.X > cellLeft && candidate < clampedX)
                                {
                                    clampedX = candidate;
                                    hitWall = true;
                                }
                            }
                        }
                    }

                    pos.X = clampedX;
                    if (hitWall)
                    {
                        wallCeilFlags |= MoveSlideFlags.WallRight;
                        vel.X = Fix32.Zero;
                        blockedX = true;
                        remX = Fix32.Zero;
                    }
                }
                else
                {
                    Fix32 clampedX = targetX;
                    bool hitWall = false;
                    for (int cy = y0; cy <= y1; cy++)
                    {
                        Fix32 cellTop = grid.Origin.Y + grid.TileSize * (cy + 1);
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            TileCellKind kind = GetCell(in grid, cx, cy, queryLayerMask);
                            Fix32 cellRight = grid.Origin.X + grid.TileSize * (cx + 1);
                            bool blocksLeft = (kind == TileCellKind.Solid &&
                                               !IsSlopeAdjacentLedge(in grid, cx, cy, pos, halfExtents, skin, queryLayerMask)) ||
                                              (kind == TileCellKind.Slope45UpRight && pos.X > cellRight && footYBeforeX < cellTop - skin);
                            if (blocksLeft)
                            {
                                Fix32 candidate = cellRight + halfExtents.X;
                                if (prevRight > cellRight && targetX - halfExtents.X < cellRight && candidate > clampedX)
                                {
                                    clampedX = candidate;
                                    hitWall = true;
                                }
                            }
                        }
                    }

                    pos.X = clampedX;
                    if (hitWall)
                    {
                        wallCeilFlags |= MoveSlideFlags.WallLeft;
                        vel.X = Fix32.Zero;
                        blockedX = true;
                        remX = Fix32.Zero;
                    }
                }
            }

            // 2. Vertical axis swept pass (solids, one-way platforms, and slope undersides)
            Fix32 prevBottom = pos.Y - halfExtents.Y;
            Fix32 prevTop = pos.Y + halfExtents.Y;
            Fix32 targetY = pos.Y + stepDy;
            Fix32 minX = pos.X - halfExtents.X + skin;
            Fix32 maxX = pos.X + halfExtents.X - skin;
            if (minX > maxX)
            {
                minX = pos.X;
                maxX = pos.X;
            }

            Fix32 sweepMinY = stepDy.Raw <= 0 ? targetY - halfExtents.Y : prevBottom + skin;
            Fix32 sweepMaxY = stepDy.Raw <= 0 ? prevTop - skin : targetY + halfExtents.Y;
            if (sweepMinY > sweepMaxY)
            {
                Fix32 midY = (sweepMinY + sweepMaxY) * Fix32.Half;
                sweepMinY = midY;
                sweepMaxY = midY;
            }

            WorldToCell(in grid, new FixVec2(minX, sweepMinY), out int vMinCx, out int vMinCy);
            WorldToCell(in grid, new FixVec2(maxX, sweepMaxY), out int vMaxCx, out int vMaxCy);

            int vx0 = Math.Max(0, vMinCx);
            int vx1 = Math.Min(grid.Width - 1, vMaxCx);
            int vy0 = Math.Max(0, vMinCy);
            int vy1 = Math.Min(grid.Height - 1, vMaxCy);

            MoveSlideFlags stepGroundFlags = MoveSlideFlags.None;

            if (stepDy.Raw <= 0)
            {
                Fix32 clampedY = targetY;
                bool hitFloor = false;
                bool hitOneWay = false;

                for (int cy = vy0; cy <= vy1; cy++)
                {
                    Fix32 cellTop = grid.Origin.Y + grid.TileSize * (cy + 1);
                    for (int cx = vx0; cx <= vx1; cx++)
                    {
                        TileCellKind kind = GetCell(in grid, cx, cy, queryLayerMask);
                        if (kind == TileCellKind.Solid)
                        {
                            if (IsSlopeAdjacentLedge(in grid, cx, cy, pos, halfExtents, skin, queryLayerMask))
                            {
                                continue;
                            }

                            if (prevTop > cellTop && targetY - halfExtents.Y <= cellTop)
                            {
                                Fix32 candidate = cellTop + halfExtents.Y;
                                if (!hitFloor || candidate > clampedY || (candidate == clampedY && hitOneWay))
                                {
                                    clampedY = candidate;
                                    hitFloor = true;
                                    hitOneWay = false;
                                }
                            }
                        }
                        else if (kind == TileCellKind.OneWayPlatform && !dropThroughOneWay)
                        {
                            if (prevBottom >= cellTop - skin && targetY - halfExtents.Y <= cellTop)
                            {
                                Fix32 candidate = cellTop + halfExtents.Y;
                                if (!hitFloor || candidate > clampedY)
                                {
                                    clampedY = candidate;
                                    hitFloor = true;
                                    hitOneWay = true;
                                }
                            }
                        }
                    }
                }

                pos.Y = clampedY;
                if (hitFloor)
                {
                    stepGroundFlags |= MoveSlideFlags.Grounded;
                    if (hitOneWay)
                    {
                        stepGroundFlags |= MoveSlideFlags.OnOneWay;
                    }

                    vel.Y = Fix32.Zero;
                    blockedY = true;
                    remY = Fix32.Zero;
                }
            }
            else
            {
                Fix32 clampedY = targetY;
                bool hitCeil = false;

                for (int cy = vy0; cy <= vy1; cy++)
                {
                    Fix32 cellBottom = grid.Origin.Y + grid.TileSize * cy;
                    for (int cx = vx0; cx <= vx1; cx++)
                    {
                        TileCellKind kind = GetCell(in grid, cx, cy, queryLayerMask);
                        if (kind == TileCellKind.Solid ||
                            kind == TileCellKind.Slope45UpRight ||
                            kind == TileCellKind.Slope45UpLeft)
                        {
                            Fix32 candidate = cellBottom - halfExtents.Y;
                            if (prevBottom < cellBottom && targetY + halfExtents.Y > cellBottom && candidate < clampedY)
                            {
                                clampedY = candidate;
                                hitCeil = true;
                            }
                        }
                    }
                }

                pos.Y = clampedY;
                if (hitCeil)
                {
                    wallCeilFlags |= MoveSlideFlags.Ceiling;
                    vel.Y = Fix32.Zero;
                    blockedY = true;
                    remY = Fix32.Zero;
                }
            }

            // 3. 45-degree slope resolution and downhill slope snapping
            if (stepDy.Raw <= 0)
            {
                Fix32 footY = pos.Y - halfExtents.Y;
                WorldToCell(in grid, new FixVec2(pos.X, footY + skin), out int footCx, out int footCy);
                int slopeCx = footCx;
                int slopeCy = footCy;
                TileCellKind slopeKind = GetCell(in grid, slopeCx, slopeCy, queryLayerMask);
                if (slopeKind != TileCellKind.Slope45UpRight && slopeKind != TileCellKind.Slope45UpLeft)
                {
                    TileCellKind belowKind = GetCell(in grid, footCx, footCy - 1, queryLayerMask);
                    if (belowKind == TileCellKind.Slope45UpRight || belowKind == TileCellKind.Slope45UpLeft)
                    {
                        slopeCy = footCy - 1;
                        slopeKind = belowKind;
                    }
                }

                Fix32 snapDist = Fix32.Abs(stepDx) + quarterTile;
                if (slopeKind == TileCellKind.Slope45UpRight || slopeKind == TileCellKind.Slope45UpLeft)
                {
                    Fix32 cellLeft = grid.Origin.X + grid.TileSize * slopeCx;
                    Fix32 cellBottom = grid.Origin.Y + grid.TileSize * slopeCy;
                    Fix32 localX = Fix32.Clamp(pos.X - cellLeft, Fix32.Zero, grid.TileSize);
                    Fix32 surfaceY = slopeKind == TileCellKind.Slope45UpRight
                        ? cellBottom + localX
                        : cellBottom + (grid.TileSize - localX);

                    bool hitSlope = footY <= surfaceY && footY >= cellBottom - skin;
                    bool snapDownSlope = wasGrounded && footY > surfaceY && footY <= surfaceY + snapDist;
                    if (hitSlope || snapDownSlope)
                    {
                        pos.Y = surfaceY + halfExtents.Y;
                        vel.Y = Fix32.Zero;
                        blockedY = true;
                        remY = Fix32.Zero;
                        stepGroundFlags = (stepGroundFlags & ~MoveSlideFlags.OnOneWay) | MoveSlideFlags.Grounded | MoveSlideFlags.OnSlope;
                    }
                }
                else if ((stepGroundFlags & MoveSlideFlags.Grounded) == 0 && wasOnSlope)
                {
                    // Smooth downhill transition from bottom of a slope onto an adjacent flat floor
                    WorldToCell(in grid, new FixVec2(minX, footY - snapDist), out int sMinCx, out int sMinCy);
                    WorldToCell(in grid, new FixVec2(maxX, footY), out int sMaxCx, out int sMaxCy);
                    int sx0 = Math.Max(0, sMinCx);
                    int sx1 = Math.Min(grid.Width - 1, sMaxCx);
                    int sy0 = Math.Max(0, sMinCy);
                    int sy1 = Math.Min(grid.Height - 1, sMaxCy);

                    Fix32 bestTop = Fix32.MinValue;
                    bool snappedFloor = false;
                    bool snappedOneWay = false;
                    for (int cy = sy0; cy <= sy1; cy++)
                    {
                        Fix32 cellTop = grid.Origin.Y + grid.TileSize * (cy + 1);
                        if (cellTop > footY + skin || cellTop < footY - snapDist)
                        {
                            continue;
                        }

                        for (int cx = sx0; cx <= sx1; cx++)
                        {
                            TileCellKind kind = GetCell(in grid, cx, cy, queryLayerMask);
                            if (kind == TileCellKind.Solid)
                            {
                                if (!snappedFloor || cellTop > bestTop || (cellTop == bestTop && snappedOneWay))
                                {
                                    bestTop = cellTop;
                                    snappedFloor = true;
                                    snappedOneWay = false;
                                }
                            }
                            else if (kind == TileCellKind.OneWayPlatform && !dropThroughOneWay)
                            {
                                if (!snappedFloor || cellTop > bestTop)
                                {
                                    bestTop = cellTop;
                                    snappedFloor = true;
                                    snappedOneWay = true;
                                }
                            }
                        }
                    }

                    if (snappedFloor)
                    {
                        pos.Y = bestTop + halfExtents.Y;
                        vel.Y = Fix32.Zero;
                        blockedY = true;
                        remY = Fix32.Zero;
                        stepGroundFlags |= MoveSlideFlags.Grounded;
                        if (snappedOneWay)
                        {
                            stepGroundFlags |= MoveSlideFlags.OnOneWay;
                        }
                    }
                }
            }

            groundFlags = stepGroundFlags;
            wasGrounded = (stepGroundFlags & MoveSlideFlags.Grounded) != 0;
            wasOnSlope = (stepGroundFlags & MoveSlideFlags.OnSlope) != 0;

            if (remX.Raw == 0 && remY.Raw == 0)
            {
                break;
            }
        }

        return new MoveSlideResult2D
        {
            NewCenter = pos,
            RemainingVelocity = vel,
            Flags = wallCeilFlags | groundFlags,
        };
    }

    private static bool IsGroundedAt(
        in TileCollisionGrid grid,
        FixVec2 pos,
        FixVec2 halfExtents,
        Fix32 skin,
        bool dropThroughOneWay,
        uint queryLayerMask,
        out bool onSlope)
    {
        onSlope = false;
        Fix32 footY = pos.Y - halfExtents.Y;
        Fix32 probe = new Fix32(1024);

        WorldToCell(in grid, new FixVec2(pos.X, footY + skin), out int fcx, out int fcy);
        for (int dy = 0; dy >= -1; dy--)
        {
            int sy = fcy + dy;
            TileCellKind sk = GetCell(in grid, fcx, sy, queryLayerMask);
            if (sk == TileCellKind.Slope45UpRight || sk == TileCellKind.Slope45UpLeft)
            {
                Fix32 cellLeft = grid.Origin.X + grid.TileSize * fcx;
                Fix32 cellBottom = grid.Origin.Y + grid.TileSize * sy;
                Fix32 localX = Fix32.Clamp(pos.X - cellLeft, Fix32.Zero, grid.TileSize);
                Fix32 surfaceY = sk == TileCellKind.Slope45UpRight
                    ? cellBottom + localX
                    : cellBottom + (grid.TileSize - localX);

                if (footY >= cellBottom - skin && footY <= surfaceY + probe)
                {
                    onSlope = true;
                    return true;
                }
            }
        }

        Fix32 minX = pos.X - halfExtents.X + skin;
        Fix32 maxX = pos.X + halfExtents.X - skin;
        if (minX > maxX)
        {
            minX = pos.X;
            maxX = pos.X;
        }

        WorldToCell(in grid, new FixVec2(minX, footY - probe), out int minCx, out int cy);
        WorldToCell(in grid, new FixVec2(maxX, footY - probe), out int maxCx, out _);
        int x0 = Math.Max(0, minCx);
        int x1 = Math.Min(grid.Width - 1, maxCx);
        if (cy >= 0 && cy < grid.Height)
        {
            Fix32 cellTop = grid.Origin.Y + grid.TileSize * (cy + 1);
            if (footY >= cellTop - probe && footY <= cellTop + probe)
            {
                for (int cx = x0; cx <= x1; cx++)
                {
                    TileCellKind kind = GetCell(in grid, cx, cy, queryLayerMask);
                    if (kind == TileCellKind.Solid)
                    {
                        if (!IsSlopeAdjacentLedge(in grid, cx, cy, pos, halfExtents, skin, queryLayerMask))
                        {
                            return true;
                        }
                    }
                    else if (kind == TileCellKind.OneWayPlatform && !dropThroughOneWay)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsSlopeAdjacentLedge(
        in TileCollisionGrid grid,
        int cx,
        int cy,
        FixVec2 pos,
        FixVec2 halfExtents,
        Fix32 skin,
        uint queryLayerMask)
    {
        Fix32 cellLeft = grid.Origin.X + grid.TileSize * cx;
        Fix32 cellRight = cellLeft + grid.TileSize;
        Fix32 cellBottom = grid.Origin.Y + grid.TileSize * cy;
        Fix32 cellTop = cellBottom + grid.TileSize;
        Fix32 footY = pos.Y - halfExtents.Y;

        if (footY < cellBottom - skin)
        {
            return false;
        }

        // Verify clearance directly above this ledge cell so a tall vertical wall at the top of a slope still blocks
        Fix32 standMinY = cellTop + skin;
        Fix32 standMaxY = cellTop + halfExtents.Y * 2 - skin;
        if (standMaxY < standMinY)
        {
            standMaxY = standMinY;
        }

        WorldToCell(in grid, new FixVec2(cellLeft + grid.TileSize * Fix32.Half, standMinY), out _, out int clearY0);
        WorldToCell(in grid, new FixVec2(cellLeft + grid.TileSize * Fix32.Half, standMaxY), out _, out int clearY1);
        int cy0 = Math.Max(0, clearY0);
        int cy1 = Math.Min(grid.Height - 1, clearY1);
        for (int ty = cy0; ty <= cy1; ty++)
        {
            if (GetCell(in grid, cx, ty, queryLayerMask) == TileCellKind.Solid)
            {
                return false;
            }
        }

        if (GetCell(in grid, cx - 1, cy, queryLayerMask) == TileCellKind.Slope45UpRight)
        {
            Fix32 slopeLeft = cellLeft - grid.TileSize;
            if (pos.X >= slopeLeft - skin && pos.X <= cellLeft + skin)
            {
                return true;
            }
        }

        if (GetCell(in grid, cx + 1, cy, queryLayerMask) == TileCellKind.Slope45UpLeft)
        {
            Fix32 slopeRight = cellRight + grid.TileSize;
            if (pos.X >= cellRight - skin && pos.X <= slopeRight + skin)
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fix64 AddSaturating(Fix64 a, Fix64 b)
    {
        Int128 sum = (Int128)a.Raw + (Int128)b.Raw;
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
