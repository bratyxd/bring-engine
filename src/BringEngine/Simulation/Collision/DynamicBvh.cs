using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;

namespace BringEngine.Simulation.Collision;

[StructLayout(LayoutKind.Sequential)]
public struct BvhNode2D
{
    public Aabb2D Bounds;
    public Aabb2D TightBounds;
    public int ParentOrNextFree;
    public int Child1;
    public int Child2;
    public int Height;     // 0 = leaf, -1 = free node
    public uint UserId;
    public uint LayerMask;
}

/// <summary>
/// Deterministic, arena-backed Dynamic 2D Bounding Volume Hierarchy (BVH) with fat AABBs and AVL tree rotations.
/// Zero OOP, zero GC allocations in queries/updates, bit-exact across platforms.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DynamicBvh2D
{
    public BvhNode2D* Nodes;
    public int MaxProxies;
    public int NodeCapacity;
    public int NodeCount;
    public int Root;
    public int FreeList;
    public int LeafCount;
    public Fix32 FatMargin;

    public static DynamicBvh2D Create(ref LinearArena arena, int maxProxies, Fix32? fatMargin = null)
    {
        if (maxProxies < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxProxies));
        }

        int nodeCap = checked(maxProxies * 2 + 2);
        BvhNode2D* nodes = arena.Alloc<BvhNode2D>(nodeCap, 64);
        for (int i = 0; i < nodeCap - 1; i++)
        {
            nodes[i].ParentOrNextFree = i + 1;
            nodes[i].Height = -1;
        }

        nodes[nodeCap - 1].ParentOrNextFree = -1;
        nodes[nodeCap - 1].Height = -1;

        return new DynamicBvh2D
        {
            Nodes = nodes,
            MaxProxies = maxProxies,
            NodeCapacity = nodeCap,
            NodeCount = 0,
            Root = -1,
            FreeList = 0,
            LeafCount = 0,
            FatMargin = fatMargin ?? Fix32.FromFloat(0.15f),
        };
    }
}

public static unsafe class Bvh2DSystem
{
    public static int Insert(ref DynamicBvh2D bvh, in Aabb2D tightBounds, uint userId, uint layerMask = 1u)
    {
        int needed = bvh.Root < 0 ? 1 : 2;
        if ((bvh.MaxProxies > 0 && bvh.LeafCount >= bvh.MaxProxies) || bvh.NodeCount + needed > bvh.NodeCapacity)
        {
            return -1;
        }

        int leaf = AllocateNode(ref bvh);
        if (leaf < 0)
        {
            return -1;
        }

        bvh.Nodes[leaf].TightBounds = tightBounds;
        bvh.Nodes[leaf].Bounds = tightBounds.Expanded(bvh.FatMargin);
        bvh.Nodes[leaf].UserId = userId;
        bvh.Nodes[leaf].LayerMask = layerMask;
        bvh.Nodes[leaf].Height = 0;
        bvh.Nodes[leaf].Child1 = -1;
        bvh.Nodes[leaf].Child2 = -1;
        bvh.LeafCount++;

        InsertLeaf(ref bvh, leaf);
        return leaf;
    }

    public static bool Remove(ref DynamicBvh2D bvh, int proxyId)
    {
        if ((uint)proxyId >= (uint)bvh.NodeCapacity || bvh.Nodes[proxyId].Height != 0)
        {
            return false;
        }

        RemoveLeaf(ref bvh, proxyId);
        FreeNode(ref bvh, proxyId);
        bvh.LeafCount--;
        return true;
    }

    public static bool Update(ref DynamicBvh2D bvh, int proxyId, in Aabb2D tightBounds, FixVec2 displacement = default)
    {
        if ((uint)proxyId >= (uint)bvh.NodeCapacity || bvh.Nodes[proxyId].Height != 0)
        {
            return false;
        }

        bvh.Nodes[proxyId].TightBounds = tightBounds;
        if (bvh.Nodes[proxyId].Bounds.Contains(in tightBounds))
        {
            return false; // Still fits inside fat AABB -> O(1) tree no-op (TightBounds updated)
        }

        RemoveLeaf(ref bvh, proxyId);
        Aabb2D fat = tightBounds.Expanded(bvh.FatMargin);
        FixVec2 d = displacement * Fix32.FromInt(2);
        if (d.X < Fix32.Zero)
        {
            fat.Min.X += d.X;
        }
        else
        {
            fat.Max.X += d.X;
        }

        if (d.Y < Fix32.Zero)
        {
            fat.Min.Y += d.Y;
        }
        else
        {
            fat.Max.Y += d.Y;
        }

        bvh.Nodes[proxyId].Bounds = fat;
        InsertLeaf(ref bvh, proxyId);
        return true;
    }

    public static int QueryAabb(in DynamicBvh2D bvh, in Aabb2D queryBox, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        if (bvh.Root < 0 || outProxies.IsEmpty)
        {
            return 0;
        }

        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];
        int sp = 0;
        stack[sp++] = bvh.Root;
        int found = 0;

        while (sp > 0)
        {
            int nodeId = stack[--sp];
            ref readonly BvhNode2D node = ref bvh.Nodes[nodeId];
            if (node.Height == 0)
            {
                if ((node.LayerMask & queryLayerMask) != 0u && node.TightBounds.Overlaps(in queryBox))
                {
                    if (found < outProxies.Length)
                    {
                        outProxies[found++] = nodeId;
                    }
                    else
                    {
                        return found;
                    }
                }
            }
            else if (node.Bounds.Overlaps(in queryBox))
            {
                if (sp + 2 <= StackCap)
                {
                    stack[sp++] = node.Child2;
                    stack[sp++] = node.Child1;
                }
            }
        }

        return found;
    }

    public static int QueryCircle(in DynamicBvh2D bvh, in Circle2D circle, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        if (bvh.Root < 0 || outProxies.IsEmpty || circle.Radius.Raw < 0)
        {
            return 0;
        }

        Aabb2D qBox = circle.ToAabb();
        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];
        int sp = 0;
        stack[sp++] = bvh.Root;
        int found = 0;

        while (sp > 0)
        {
            int nodeId = stack[--sp];
            ref readonly BvhNode2D node = ref bvh.Nodes[nodeId];
            if (node.Height == 0)
            {
                if ((node.LayerMask & queryLayerMask) != 0u &&
                    node.TightBounds.Overlaps(in qBox) &&
                    Collision2D.TestCircleAabb(in circle, in node.TightBounds, out _))
                {
                    if (found < outProxies.Length)
                    {
                        outProxies[found++] = nodeId;
                    }
                    else
                    {
                        return found;
                    }
                }
            }
            else if (node.Bounds.Overlaps(in qBox) && sp + 2 <= StackCap)
            {
                stack[sp++] = node.Child2;
                stack[sp++] = node.Child1;
            }
        }

        return found;
    }

    /// <summary>
    /// Deterministic closest-hit 2D raycast against BVH leaf tight AABBs (tie-breaks deterministically by UserId).
    /// </summary>
    public static bool Raycast(
        in DynamicBvh2D bvh,
        in Ray2D ray,
        Fix32 maxDistance,
        out RayHit2D closestHit,
        uint queryLayerMask = 0xFFFF_FFFFu)
    {
        closestHit = default;
        if (bvh.Root < 0 || maxDistance.Raw <= 0 || (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0))
        {
            return false;
        }

        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];
        int sp = 0;
        stack[sp++] = bvh.Root;

        Fix32 bestDist = maxDistance;
        bool hasHit = false;

        while (sp > 0)
        {
            int nodeId = stack[--sp];
            ref readonly BvhNode2D node = ref bvh.Nodes[nodeId];
            if (node.Height == 0)
            {
                if ((node.LayerMask & queryLayerMask) == 0u)
                {
                    continue;
                }

                if (!Collision2D.RaycastAabb(in ray, in node.TightBounds, bestDist, out RayHit2D nodeHit))
                {
                    continue;
                }

                if (!hasHit ||
                    nodeHit.Distance < bestDist ||
                    (nodeHit.Distance == bestDist && node.UserId < closestHit.UserId))
                {
                    hasHit = true;
                    bestDist = nodeHit.Distance;
                    closestHit = nodeHit;
                    closestHit.ProxyId = nodeId;
                    closestHit.UserId = node.UserId;
                }
            }
            else if (Collision2D.RaycastAabb(in ray, in node.Bounds, bestDist, out _) && sp + 2 <= StackCap)
            {
                stack[sp++] = node.Child2;
                stack[sp++] = node.Child1;
            }
        }

        return hasHit;
    }

    /// <summary>
    /// Broadphase overlapping-pair query returning each overlapping leaf pair once (ProxyA &lt; ProxyB, 0 GC).
    /// </summary>
    public static int QueryOverlappingPairs(in DynamicBvh2D bvh, Span<BroadphasePair> outPairs, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        if (bvh.Root < 0 || outPairs.IsEmpty)
        {
            return 0;
        }

        int pairCount = 0;
        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];

        for (int i = 0; i < bvh.NodeCapacity; i++)
        {
            ref readonly BvhNode2D leaf = ref bvh.Nodes[i];
            if (leaf.Height != 0 || (leaf.LayerMask & queryLayerMask) == 0u)
            {
                continue;
            }

            int sp = 0;
            stack[sp++] = bvh.Root;
            while (sp > 0)
            {
                int nodeId = stack[--sp];
                ref readonly BvhNode2D cur = ref bvh.Nodes[nodeId];
                if (cur.Height == 0)
                {
                    if (nodeId > i &&
                        (cur.LayerMask & queryLayerMask) != 0u &&
                        cur.TightBounds.Overlaps(in leaf.TightBounds))
                    {
                        if (pairCount >= outPairs.Length)
                        {
                            return pairCount;
                        }

                        outPairs[pairCount++] = new BroadphasePair
                        {
                            ProxyA = i,
                            ProxyB = nodeId,
                            UserIdA = leaf.UserId,
                            UserIdB = cur.UserId,
                        };
                    }
                }
                else if (cur.Bounds.Overlaps(in leaf.TightBounds) && sp + 2 <= StackCap)
                {
                    stack[sp++] = cur.Child2;
                    stack[sp++] = cur.Child1;
                }
            }
        }

        return pairCount;
    }

    private static int AllocateNode(ref DynamicBvh2D bvh)
    {
        if (bvh.FreeList < 0)
        {
            return -1;
        }

        int id = bvh.FreeList;
        bvh.FreeList = bvh.Nodes[id].ParentOrNextFree;
        bvh.Nodes[id].ParentOrNextFree = -1;
        bvh.Nodes[id].Child1 = -1;
        bvh.Nodes[id].Child2 = -1;
        bvh.Nodes[id].Height = 0;
        bvh.NodeCount++;
        return id;
    }

    private static void FreeNode(ref DynamicBvh2D bvh, int id)
    {
        bvh.Nodes[id].ParentOrNextFree = bvh.FreeList;
        bvh.Nodes[id].Height = -1;
        bvh.FreeList = id;
        bvh.NodeCount--;
    }

    private static void InsertLeaf(ref DynamicBvh2D bvh, int leaf)
    {
        if (bvh.Root < 0)
        {
            bvh.Root = leaf;
            bvh.Nodes[leaf].ParentOrNextFree = -1;
            return;
        }

        Aabb2D leafBounds = bvh.Nodes[leaf].Bounds;
        int index = bvh.Root;
        while (bvh.Nodes[index].Height > 0)
        {
            int c1 = bvh.Nodes[index].Child1;
            int c2 = bvh.Nodes[index].Child2;

            Fix64 area = bvh.Nodes[index].Bounds.Perimeter64();
            Aabb2D combined = Aabb2D.Union(in bvh.Nodes[index].Bounds, in leafBounds);
            Fix64 combinedArea = combined.Perimeter64();

            Fix64 cost = combinedArea * 2;
            Fix64 inheritanceCost = (combinedArea - area) * 2;

            Fix64 cost1 = ComputeDescendCost2D(in bvh, c1, in leafBounds, inheritanceCost);
            Fix64 cost2 = ComputeDescendCost2D(in bvh, c2, in leafBounds, inheritanceCost);

            if (cost < cost1 && cost < cost2)
            {
                break;
            }

            index = cost1 <= cost2 ? c1 : c2;
        }

        int sibling = index;
        int oldParent = bvh.Nodes[sibling].ParentOrNextFree;
        int newParent = AllocateNode(ref bvh);
        if (newParent < 0)
        {
            throw new OutOfMemoryException("DynamicBvh2D internal node pool exhausted.");
        }

        bvh.Nodes[newParent].ParentOrNextFree = oldParent;
        bvh.Nodes[newParent].Bounds = Aabb2D.Union(in leafBounds, in bvh.Nodes[sibling].Bounds);
        bvh.Nodes[newParent].Height = bvh.Nodes[sibling].Height + 1;
        bvh.Nodes[newParent].Child1 = sibling;
        bvh.Nodes[newParent].Child2 = leaf;
        bvh.Nodes[sibling].ParentOrNextFree = newParent;
        bvh.Nodes[leaf].ParentOrNextFree = newParent;

        if (oldParent >= 0)
        {
            if (bvh.Nodes[oldParent].Child1 == sibling)
            {
                bvh.Nodes[oldParent].Child1 = newParent;
            }
            else
            {
                bvh.Nodes[oldParent].Child2 = newParent;
            }
        }
        else
        {
            bvh.Root = newParent;
        }

        RefitAncestors(ref bvh, newParent);
    }

    private static Fix64 ComputeDescendCost2D(in DynamicBvh2D bvh, int child, in Aabb2D leafBounds, Fix64 inheritanceCost)
    {
        Aabb2D merged = Aabb2D.Union(in leafBounds, in bvh.Nodes[child].Bounds);
        if (bvh.Nodes[child].Height == 0)
        {
            return merged.Perimeter64() + inheritanceCost;
        }

        return (merged.Perimeter64() - bvh.Nodes[child].Bounds.Perimeter64()) + inheritanceCost;
    }

    private static void RemoveLeaf(ref DynamicBvh2D bvh, int leaf)
    {
        if (leaf == bvh.Root)
        {
            bvh.Root = -1;
            return;
        }

        int parent = bvh.Nodes[leaf].ParentOrNextFree;
        int grandParent = bvh.Nodes[parent].ParentOrNextFree;
        int sibling = bvh.Nodes[parent].Child1 == leaf ? bvh.Nodes[parent].Child2 : bvh.Nodes[parent].Child1;

        if (grandParent >= 0)
        {
            if (bvh.Nodes[grandParent].Child1 == parent)
            {
                bvh.Nodes[grandParent].Child1 = sibling;
            }
            else
            {
                bvh.Nodes[grandParent].Child2 = sibling;
            }

            bvh.Nodes[sibling].ParentOrNextFree = grandParent;
            FreeNode(ref bvh, parent);
            RefitAncestors(ref bvh, grandParent);
        }
        else
        {
            bvh.Root = sibling;
            bvh.Nodes[sibling].ParentOrNextFree = -1;
            FreeNode(ref bvh, parent);
        }
    }

    private static void RefitAncestors(ref DynamicBvh2D bvh, int index)
    {
        while (index >= 0)
        {
            index = Balance(ref bvh, index);
            int c1 = bvh.Nodes[index].Child1;
            int c2 = bvh.Nodes[index].Child2;
            bvh.Nodes[index].Height = 1 + Math.Max(bvh.Nodes[c1].Height, bvh.Nodes[c2].Height);
            bvh.Nodes[index].Bounds = Aabb2D.Union(in bvh.Nodes[c1].Bounds, in bvh.Nodes[c2].Bounds);
            index = bvh.Nodes[index].ParentOrNextFree;
        }
    }

    private static int Balance(ref DynamicBvh2D bvh, int iA)
    {
        BvhNode2D* a = bvh.Nodes + iA;
        if (a->Height < 2)
        {
            return iA;
        }

        int iB = a->Child1;
        int iC = a->Child2;
        BvhNode2D* b = bvh.Nodes + iB;
        BvhNode2D* c = bvh.Nodes + iC;
        int balance = c->Height - b->Height;

        if (balance > 1)
        {
            int iF = c->Child1;
            int iG = c->Child2;
            BvhNode2D* f = bvh.Nodes + iF;
            BvhNode2D* g = bvh.Nodes + iG;

            c->Child1 = iA;
            c->ParentOrNextFree = a->ParentOrNextFree;
            a->ParentOrNextFree = iC;
            if (c->ParentOrNextFree >= 0)
            {
                if (bvh.Nodes[c->ParentOrNextFree].Child1 == iA)
                {
                    bvh.Nodes[c->ParentOrNextFree].Child1 = iC;
                }
                else
                {
                    bvh.Nodes[c->ParentOrNextFree].Child2 = iC;
                }
            }
            else
            {
                bvh.Root = iC;
            }

            if (f->Height > g->Height)
            {
                c->Child2 = iF;
                a->Child2 = iG;
                g->ParentOrNextFree = iA;
                a->Bounds = Aabb2D.Union(in b->Bounds, in g->Bounds);
                c->Bounds = Aabb2D.Union(in a->Bounds, in f->Bounds);
                a->Height = 1 + Math.Max(b->Height, g->Height);
                c->Height = 1 + Math.Max(a->Height, f->Height);
            }
            else
            {
                c->Child2 = iG;
                a->Child2 = iF;
                f->ParentOrNextFree = iA;
                a->Bounds = Aabb2D.Union(in b->Bounds, in f->Bounds);
                c->Bounds = Aabb2D.Union(in a->Bounds, in g->Bounds);
                a->Height = 1 + Math.Max(b->Height, f->Height);
                c->Height = 1 + Math.Max(a->Height, g->Height);
            }

            return iC;
        }

        if (balance < -1)
        {
            int iD = b->Child1;
            int iE = b->Child2;
            BvhNode2D* d = bvh.Nodes + iD;
            BvhNode2D* e = bvh.Nodes + iE;

            b->Child1 = iA;
            b->ParentOrNextFree = a->ParentOrNextFree;
            a->ParentOrNextFree = iB;
            if (b->ParentOrNextFree >= 0)
            {
                if (bvh.Nodes[b->ParentOrNextFree].Child1 == iA)
                {
                    bvh.Nodes[b->ParentOrNextFree].Child1 = iB;
                }
                else
                {
                    bvh.Nodes[b->ParentOrNextFree].Child2 = iB;
                }
            }
            else
            {
                bvh.Root = iB;
            }

            if (d->Height > e->Height)
            {
                b->Child2 = iD;
                a->Child1 = iE;
                e->ParentOrNextFree = iA;
                a->Bounds = Aabb2D.Union(in c->Bounds, in e->Bounds);
                b->Bounds = Aabb2D.Union(in a->Bounds, in d->Bounds);
                a->Height = 1 + Math.Max(c->Height, e->Height);
                b->Height = 1 + Math.Max(a->Height, d->Height);
            }
            else
            {
                b->Child2 = iE;
                a->Child1 = iD;
                d->ParentOrNextFree = iA;
                a->Bounds = Aabb2D.Union(in c->Bounds, in d->Bounds);
                b->Bounds = Aabb2D.Union(in a->Bounds, in e->Bounds);
                a->Height = 1 + Math.Max(c->Height, d->Height);
                b->Height = 1 + Math.Max(a->Height, e->Height);
            }

            return iB;
        }

        return iA;
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct BvhNode3D
{
    public Aabb3D Bounds;
    public Aabb3D TightBounds;
    public int ParentOrNextFree;
    public int Child1;
    public int Child2;
    public int Height;     // 0 = leaf, -1 = free node
    public uint UserId;
    public uint LayerMask;
}

/// <summary>
/// Deterministic, arena-backed Dynamic 3D Bounding Volume Hierarchy (BVH) with fat AABBs and AVL tree rotations.
/// Supports deterministic Simulation/ Fix32 queries AND View-layer float mouse ray-picking (RaycastFloat).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DynamicBvh3D
{
    public BvhNode3D* Nodes;
    public int MaxProxies;
    public int NodeCapacity;
    public int NodeCount;
    public int Root;
    public int FreeList;
    public int LeafCount;
    public Fix32 FatMargin;

    public static DynamicBvh3D Create(ref LinearArena arena, int maxProxies, Fix32? fatMargin = null)
    {
        if (maxProxies < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxProxies));
        }

        int nodeCap = checked(maxProxies * 2 + 2);
        BvhNode3D* nodes = arena.Alloc<BvhNode3D>(nodeCap, 64);
        for (int i = 0; i < nodeCap - 1; i++)
        {
            nodes[i].ParentOrNextFree = i + 1;
            nodes[i].Height = -1;
        }

        nodes[nodeCap - 1].ParentOrNextFree = -1;
        nodes[nodeCap - 1].Height = -1;

        return new DynamicBvh3D
        {
            Nodes = nodes,
            MaxProxies = maxProxies,
            NodeCapacity = nodeCap,
            NodeCount = 0,
            Root = -1,
            FreeList = 0,
            LeafCount = 0,
            FatMargin = fatMargin ?? Fix32.FromFloat(0.20f),
        };
    }
}

public static unsafe class Bvh3DSystem
{
    public static int Insert(ref DynamicBvh3D bvh, in Aabb3D tightBounds, uint userId, uint layerMask = 1u)
    {
        int needed = bvh.Root < 0 ? 1 : 2;
        if ((bvh.MaxProxies > 0 && bvh.LeafCount >= bvh.MaxProxies) || bvh.NodeCount + needed > bvh.NodeCapacity)
        {
            return -1;
        }

        int leaf = AllocateNode(ref bvh);
        if (leaf < 0)
        {
            return -1;
        }

        bvh.Nodes[leaf].TightBounds = tightBounds;
        bvh.Nodes[leaf].Bounds = tightBounds.Expanded(bvh.FatMargin);
        bvh.Nodes[leaf].UserId = userId;
        bvh.Nodes[leaf].LayerMask = layerMask;
        bvh.Nodes[leaf].Height = 0;
        bvh.Nodes[leaf].Child1 = -1;
        bvh.Nodes[leaf].Child2 = -1;
        bvh.LeafCount++;

        InsertLeaf(ref bvh, leaf);
        return leaf;
    }

    public static bool Remove(ref DynamicBvh3D bvh, int proxyId)
    {
        if ((uint)proxyId >= (uint)bvh.NodeCapacity || bvh.Nodes[proxyId].Height != 0)
        {
            return false;
        }

        RemoveLeaf(ref bvh, proxyId);
        FreeNode(ref bvh, proxyId);
        bvh.LeafCount--;
        return true;
    }

    public static bool Update(ref DynamicBvh3D bvh, int proxyId, in Aabb3D tightBounds, FixVec3 displacement = default)
    {
        if ((uint)proxyId >= (uint)bvh.NodeCapacity || bvh.Nodes[proxyId].Height != 0)
        {
            return false;
        }

        bvh.Nodes[proxyId].TightBounds = tightBounds;
        if (bvh.Nodes[proxyId].Bounds.Contains(in tightBounds))
        {
            return false; // Still fits inside fat AABB -> O(1) tree no-op (TightBounds updated)
        }

        RemoveLeaf(ref bvh, proxyId);
        Aabb3D fat = tightBounds.Expanded(bvh.FatMargin);
        FixVec3 d = displacement * 2;
        if (d.X < Fix32.Zero)
        {
            fat.Min.X += d.X;
        }
        else
        {
            fat.Max.X += d.X;
        }

        if (d.Y < Fix32.Zero)
        {
            fat.Min.Y += d.Y;
        }
        else
        {
            fat.Max.Y += d.Y;
        }

        if (d.Z < Fix32.Zero)
        {
            fat.Min.Z += d.Z;
        }
        else
        {
            fat.Max.Z += d.Z;
        }

        bvh.Nodes[proxyId].Bounds = fat;
        InsertLeaf(ref bvh, proxyId);
        return true;
    }

    public static int QueryAabb(in DynamicBvh3D bvh, in Aabb3D queryBox, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        if (bvh.Root < 0 || outProxies.IsEmpty)
        {
            return 0;
        }

        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];
        int sp = 0;
        stack[sp++] = bvh.Root;
        int found = 0;

        while (sp > 0)
        {
            int nodeId = stack[--sp];
            ref readonly BvhNode3D node = ref bvh.Nodes[nodeId];
            if (node.Height == 0)
            {
                if ((node.LayerMask & queryLayerMask) != 0u && node.TightBounds.Overlaps(in queryBox))
                {
                    if (found < outProxies.Length)
                    {
                        outProxies[found++] = nodeId;
                    }
                    else
                    {
                        return found;
                    }
                }
            }
            else if (node.Bounds.Overlaps(in queryBox) && sp + 2 <= StackCap)
            {
                stack[sp++] = node.Child2;
                stack[sp++] = node.Child1;
            }
        }

        return found;
    }

    public static int QuerySphere(in DynamicBvh3D bvh, in Sphere3D sphere, Span<int> outProxies, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        if (bvh.Root < 0 || outProxies.IsEmpty || sphere.Radius.Raw < 0)
        {
            return 0;
        }

        Aabb3D qBox = sphere.ToAabb();
        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];
        int sp = 0;
        stack[sp++] = bvh.Root;
        int found = 0;

        while (sp > 0)
        {
            int nodeId = stack[--sp];
            ref readonly BvhNode3D node = ref bvh.Nodes[nodeId];
            if (node.Height == 0)
            {
                if ((node.LayerMask & queryLayerMask) != 0u &&
                    node.TightBounds.Overlaps(in qBox) &&
                    Collision3D.TestSphereAabb(in sphere, in node.TightBounds, out _))
                {
                    if (found < outProxies.Length)
                    {
                        outProxies[found++] = nodeId;
                    }
                    else
                    {
                        return found;
                    }
                }
            }
            else if (node.Bounds.Overlaps(in qBox) && sp + 2 <= StackCap)
            {
                stack[sp++] = node.Child2;
                stack[sp++] = node.Child1;
            }
        }

        return found;
    }

    public static bool Raycast(
        in DynamicBvh3D bvh,
        in Ray3D ray,
        Fix32 maxDistance,
        out RayHit3D closestHit,
        uint queryLayerMask = 0xFFFF_FFFFu)
    {
        closestHit = default;
        if (bvh.Root < 0 ||
            maxDistance.Raw <= 0 ||
            (ray.Direction.X.Raw == 0 && ray.Direction.Y.Raw == 0 && ray.Direction.Z.Raw == 0))
        {
            return false;
        }

        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];
        int sp = 0;
        stack[sp++] = bvh.Root;

        Fix32 bestDist = maxDistance;
        bool hasHit = false;

        while (sp > 0)
        {
            int nodeId = stack[--sp];
            ref readonly BvhNode3D node = ref bvh.Nodes[nodeId];
            if (node.Height == 0)
            {
                if ((node.LayerMask & queryLayerMask) == 0u)
                {
                    continue;
                }

                if (!Collision3D.RaycastAabb(in ray, in node.TightBounds, bestDist, out RayHit3D nodeHit))
                {
                    continue;
                }

                if (!hasHit ||
                    nodeHit.Distance < bestDist ||
                    (nodeHit.Distance == bestDist && node.UserId < closestHit.UserId))
                {
                    hasHit = true;
                    bestDist = nodeHit.Distance;
                    closestHit = nodeHit;
                    closestHit.ProxyId = nodeId;
                    closestHit.UserId = node.UserId;
                }
            }
            else if (Collision3D.RaycastAabb(in ray, in node.Bounds, bestDist, out _) && sp + 2 <= StackCap)
            {
                stack[sp++] = node.Child2;
                stack[sp++] = node.Child1;
            }
        }

        return hasHit;
    }

    /// <summary>
    /// View-layer float raycast bridge over DynamicBvh3D (pairs directly with CameraSystem.ScreenToWorldRay).
    /// </summary>
    public static bool RaycastFloat(
        in DynamicBvh3D bvh,
        in Ray3F ray,
        float maxDistance,
        out RayHit3F closestHit,
        uint queryLayerMask = 0xFFFF_FFFFu)
    {
        closestHit = default;
        if (bvh.Root < 0 ||
            !(maxDistance > 0f) ||
            !float.IsFinite(ray.Origin.X) || !float.IsFinite(ray.Origin.Y) || !float.IsFinite(ray.Origin.Z) ||
            !float.IsFinite(ray.Direction.X) || !float.IsFinite(ray.Direction.Y) || !float.IsFinite(ray.Direction.Z) ||
            ray.Direction.LengthSq() < 1e-12f)
        {
            return false;
        }

        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];
        int sp = 0;
        stack[sp++] = bvh.Root;

        float bestDist = maxDistance;
        bool hasHit = false;

        while (sp > 0)
        {
            int nodeId = stack[--sp];
            ref readonly BvhNode3D node = ref bvh.Nodes[nodeId];
            if (node.Height == 0)
            {
                if ((node.LayerMask & queryLayerMask) == 0u)
                {
                    continue;
                }

                if (!CollisionFloat.RaycastAabb(in ray, node.TightBounds.Min.ToVec3(), node.TightBounds.Max.ToVec3(), bestDist, out RayHit3F nodeHit))
                {
                    continue;
                }

                if (!hasHit ||
                    nodeHit.Distance < bestDist ||
                    (nodeHit.Distance == bestDist && node.UserId < closestHit.UserId))
                {
                    hasHit = true;
                    bestDist = nodeHit.Distance;
                    closestHit = nodeHit;
                    closestHit.ProxyId = nodeId;
                    closestHit.UserId = node.UserId;
                }
            }
            else if (CollisionFloat.RaycastAabb(in ray, node.Bounds.Min.ToVec3(), node.Bounds.Max.ToVec3(), bestDist, out _) &&
                     sp + 2 <= StackCap)
            {
                stack[sp++] = node.Child2;
                stack[sp++] = node.Child1;
            }
        }

        return hasHit;
    }

    public static int QueryOverlappingPairs(in DynamicBvh3D bvh, Span<BroadphasePair> outPairs, uint queryLayerMask = 0xFFFF_FFFFu)
    {
        if (bvh.Root < 0 || outPairs.IsEmpty)
        {
            return 0;
        }

        int pairCount = 0;
        const int StackCap = 256;
        int* stack = stackalloc int[StackCap];

        for (int i = 0; i < bvh.NodeCapacity; i++)
        {
            ref readonly BvhNode3D leaf = ref bvh.Nodes[i];
            if (leaf.Height != 0 || (leaf.LayerMask & queryLayerMask) == 0u)
            {
                continue;
            }

            int sp = 0;
            stack[sp++] = bvh.Root;
            while (sp > 0)
            {
                int nodeId = stack[--sp];
                ref readonly BvhNode3D cur = ref bvh.Nodes[nodeId];
                if (cur.Height == 0)
                {
                    if (nodeId > i &&
                        (cur.LayerMask & queryLayerMask) != 0u &&
                        cur.TightBounds.Overlaps(in leaf.TightBounds))
                    {
                        if (pairCount >= outPairs.Length)
                        {
                            return pairCount;
                        }

                        outPairs[pairCount++] = new BroadphasePair
                        {
                            ProxyA = i,
                            ProxyB = nodeId,
                            UserIdA = leaf.UserId,
                            UserIdB = cur.UserId,
                        };
                    }
                }
                else if (cur.Bounds.Overlaps(in leaf.TightBounds) && sp + 2 <= StackCap)
                {
                    stack[sp++] = cur.Child2;
                    stack[sp++] = cur.Child1;
                }
            }
        }

        return pairCount;
    }

    private static int AllocateNode(ref DynamicBvh3D bvh)
    {
        if (bvh.FreeList < 0)
        {
            return -1;
        }

        int id = bvh.FreeList;
        bvh.FreeList = bvh.Nodes[id].ParentOrNextFree;
        bvh.Nodes[id].ParentOrNextFree = -1;
        bvh.Nodes[id].Child1 = -1;
        bvh.Nodes[id].Child2 = -1;
        bvh.Nodes[id].Height = 0;
        bvh.NodeCount++;
        return id;
    }

    private static void FreeNode(ref DynamicBvh3D bvh, int id)
    {
        bvh.Nodes[id].ParentOrNextFree = bvh.FreeList;
        bvh.Nodes[id].Height = -1;
        bvh.FreeList = id;
        bvh.NodeCount--;
    }

    private static void InsertLeaf(ref DynamicBvh3D bvh, int leaf)
    {
        if (bvh.Root < 0)
        {
            bvh.Root = leaf;
            bvh.Nodes[leaf].ParentOrNextFree = -1;
            return;
        }

        Aabb3D leafBounds = bvh.Nodes[leaf].Bounds;
        int index = bvh.Root;
        while (bvh.Nodes[index].Height > 0)
        {
            int c1 = bvh.Nodes[index].Child1;
            int c2 = bvh.Nodes[index].Child2;

            Fix64 area = bvh.Nodes[index].Bounds.SurfaceArea64();
            Aabb3D combined = Aabb3D.Union(in bvh.Nodes[index].Bounds, in leafBounds);
            Fix64 combinedArea = combined.SurfaceArea64();

            Fix64 cost = combinedArea * 2;
            Fix64 inheritanceCost = (combinedArea - area) * 2;

            Fix64 cost1 = ComputeDescendCost3D(in bvh, c1, in leafBounds, inheritanceCost);
            Fix64 cost2 = ComputeDescendCost3D(in bvh, c2, in leafBounds, inheritanceCost);

            if (cost < cost1 && cost < cost2)
            {
                break;
            }

            index = cost1 <= cost2 ? c1 : c2;
        }

        int sibling = index;
        int oldParent = bvh.Nodes[sibling].ParentOrNextFree;
        int newParent = AllocateNode(ref bvh);
        if (newParent < 0)
        {
            throw new OutOfMemoryException("DynamicBvh3D internal node pool exhausted.");
        }

        bvh.Nodes[newParent].ParentOrNextFree = oldParent;
        bvh.Nodes[newParent].Bounds = Aabb3D.Union(in leafBounds, in bvh.Nodes[sibling].Bounds);
        bvh.Nodes[newParent].Height = bvh.Nodes[sibling].Height + 1;
        bvh.Nodes[newParent].Child1 = sibling;
        bvh.Nodes[newParent].Child2 = leaf;
        bvh.Nodes[sibling].ParentOrNextFree = newParent;
        bvh.Nodes[leaf].ParentOrNextFree = newParent;

        if (oldParent >= 0)
        {
            if (bvh.Nodes[oldParent].Child1 == sibling)
            {
                bvh.Nodes[oldParent].Child1 = newParent;
            }
            else
            {
                bvh.Nodes[oldParent].Child2 = newParent;
            }
        }
        else
        {
            bvh.Root = newParent;
        }

        RefitAncestors(ref bvh, newParent);
    }

    private static Fix64 ComputeDescendCost3D(in DynamicBvh3D bvh, int child, in Aabb3D leafBounds, Fix64 inheritanceCost)
    {
        Aabb3D merged = Aabb3D.Union(in leafBounds, in bvh.Nodes[child].Bounds);
        if (bvh.Nodes[child].Height == 0)
        {
            return merged.SurfaceArea64() + inheritanceCost;
        }

        return (merged.SurfaceArea64() - bvh.Nodes[child].Bounds.SurfaceArea64()) + inheritanceCost;
    }

    private static void RemoveLeaf(ref DynamicBvh3D bvh, int leaf)
    {
        if (leaf == bvh.Root)
        {
            bvh.Root = -1;
            return;
        }

        int parent = bvh.Nodes[leaf].ParentOrNextFree;
        int grandParent = bvh.Nodes[parent].ParentOrNextFree;
        int sibling = bvh.Nodes[parent].Child1 == leaf ? bvh.Nodes[parent].Child2 : bvh.Nodes[parent].Child1;

        if (grandParent >= 0)
        {
            if (bvh.Nodes[grandParent].Child1 == parent)
            {
                bvh.Nodes[grandParent].Child1 = sibling;
            }
            else
            {
                bvh.Nodes[grandParent].Child2 = sibling;
            }

            bvh.Nodes[sibling].ParentOrNextFree = grandParent;
            FreeNode(ref bvh, parent);
            RefitAncestors(ref bvh, grandParent);
        }
        else
        {
            bvh.Root = sibling;
            bvh.Nodes[sibling].ParentOrNextFree = -1;
            FreeNode(ref bvh, parent);
        }
    }

    private static void RefitAncestors(ref DynamicBvh3D bvh, int index)
    {
        while (index >= 0)
        {
            index = Balance(ref bvh, index);
            int c1 = bvh.Nodes[index].Child1;
            int c2 = bvh.Nodes[index].Child2;
            bvh.Nodes[index].Height = 1 + Math.Max(bvh.Nodes[c1].Height, bvh.Nodes[c2].Height);
            bvh.Nodes[index].Bounds = Aabb3D.Union(in bvh.Nodes[c1].Bounds, in bvh.Nodes[c2].Bounds);
            index = bvh.Nodes[index].ParentOrNextFree;
        }
    }

    private static int Balance(ref DynamicBvh3D bvh, int iA)
    {
        BvhNode3D* a = bvh.Nodes + iA;
        if (a->Height < 2)
        {
            return iA;
        }

        int iB = a->Child1;
        int iC = a->Child2;
        BvhNode3D* b = bvh.Nodes + iB;
        BvhNode3D* c = bvh.Nodes + iC;
        int balance = c->Height - b->Height;

        if (balance > 1)
        {
            int iF = c->Child1;
            int iG = c->Child2;
            BvhNode3D* f = bvh.Nodes + iF;
            BvhNode3D* g = bvh.Nodes + iG;

            c->Child1 = iA;
            c->ParentOrNextFree = a->ParentOrNextFree;
            a->ParentOrNextFree = iC;
            if (c->ParentOrNextFree >= 0)
            {
                if (bvh.Nodes[c->ParentOrNextFree].Child1 == iA)
                {
                    bvh.Nodes[c->ParentOrNextFree].Child1 = iC;
                }
                else
                {
                    bvh.Nodes[c->ParentOrNextFree].Child2 = iC;
                }
            }
            else
            {
                bvh.Root = iC;
            }

            if (f->Height > g->Height)
            {
                c->Child2 = iF;
                a->Child2 = iG;
                g->ParentOrNextFree = iA;
                a->Bounds = Aabb3D.Union(in b->Bounds, in g->Bounds);
                c->Bounds = Aabb3D.Union(in a->Bounds, in f->Bounds);
                a->Height = 1 + Math.Max(b->Height, g->Height);
                c->Height = 1 + Math.Max(a->Height, f->Height);
            }
            else
            {
                c->Child2 = iG;
                a->Child2 = iF;
                f->ParentOrNextFree = iA;
                a->Bounds = Aabb3D.Union(in b->Bounds, in f->Bounds);
                c->Bounds = Aabb3D.Union(in a->Bounds, in g->Bounds);
                a->Height = 1 + Math.Max(b->Height, f->Height);
                c->Height = 1 + Math.Max(a->Height, g->Height);
            }

            return iC;
        }

        if (balance < -1)
        {
            int iD = b->Child1;
            int iE = b->Child2;
            BvhNode3D* d = bvh.Nodes + iD;
            BvhNode3D* e = bvh.Nodes + iE;

            b->Child1 = iA;
            b->ParentOrNextFree = a->ParentOrNextFree;
            a->ParentOrNextFree = iB;
            if (b->ParentOrNextFree >= 0)
            {
                if (bvh.Nodes[b->ParentOrNextFree].Child1 == iA)
                {
                    bvh.Nodes[b->ParentOrNextFree].Child1 = iB;
                }
                else
                {
                    bvh.Nodes[b->ParentOrNextFree].Child2 = iB;
                }
            }
            else
            {
                bvh.Root = iB;
            }

            if (d->Height > e->Height)
            {
                b->Child2 = iD;
                a->Child1 = iE;
                e->ParentOrNextFree = iA;
                a->Bounds = Aabb3D.Union(in c->Bounds, in e->Bounds);
                b->Bounds = Aabb3D.Union(in a->Bounds, in d->Bounds);
                a->Height = 1 + Math.Max(c->Height, e->Height);
                b->Height = 1 + Math.Max(a->Height, d->Height);
            }
            else
            {
                b->Child2 = iE;
                a->Child1 = iD;
                d->ParentOrNextFree = iA;
                a->Bounds = Aabb3D.Union(in c->Bounds, in d->Bounds);
                b->Bounds = Aabb3D.Union(in a->Bounds, in e->Bounds);
                a->Height = 1 + Math.Max(c->Height, d->Height);
                b->Height = 1 + Math.Max(a->Height, e->Height);
            }

            return iB;
        }

        return iA;
    }
}
