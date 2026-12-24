using System;
using System.Collections.Generic;
using BringEngine.Core.Memory;

namespace BringEditor.UI;

/// <summary>
/// Stable value-type identity snapshot for a collapsed parent row across Undo/Redo array shifts (0 GC steady-state).
/// </summary>
public readonly struct HierarchyCollapsedIdentity
{
    public readonly StringId Id;
    public readonly FixedString64 Name;
    public readonly int OccurrenceRank;

    public HierarchyCollapsedIdentity(StringId id, FixedString64 name, int occurrenceRank)
    {
        Id = id;
        Name = name;
        OccurrenceRank = occurrenceRank;
    }
}

/// <summary>
/// Reusable zero-OOP O(N) tree index for flat <c>ParentIndex</c>-based hierarchies
/// (Level Objects and UI Widgets). Severs any corrupt parent cycles into a reachable acyclic forest,
/// computes true root-relative depths and depth-capped descendant counts, and grows backing arrays
/// only when capacity increases (0 GC per frame).
/// </summary>
public sealed class HierarchyTreeIndex
{
    public const int MaxDepth = 32;

    private int[] _parent = Array.Empty<int>();
    private int[] _firstChild = Array.Empty<int>();
    private int[] _nextSibling = Array.Empty<int>();
    private int[] _directChildCount = Array.Empty<int>();
    private int[] _descendantCount = Array.Empty<int>();
    private int[] _depth = Array.Empty<int>();
    private byte[] _visitState = Array.Empty<byte>();
    private int _count;

    public int Count => _count;

    public void BeginBuild(int nodeCount)
    {
        _count = Math.Max(0, nodeCount);
        EnsureCapacity(_count);
        for (int i = 0; i < _count; i++)
        {
            _parent[i] = -1;
            _firstChild[i] = -1;
            _nextSibling[i] = -1;
            _directChildCount[i] = 0;
            _descendantCount[i] = 0;
            _depth[i] = 0;
            _visitState[i] = 0;
        }
    }

    public void SetParent(int index, int parentIndex)
    {
        if ((uint)index >= (uint)_count)
        {
            return;
        }

        _parent[index] = (parentIndex >= 0 && parentIndex < _count && parentIndex != index)
            ? parentIndex
            : -1;
    }

    public void FinishBuild()
    {
        // 1. O(N) parent-chain cycle-breaking pass: sever any corrupt back-edge by promoting the node
        //    to root so every component remains an acyclic tree reachable from roots.
        for (int i = 0; i < _count; i++)
        {
            if (_visitState[i] != 0)
            {
                continue;
            }

            int cur = i;
            while (cur >= 0 && _visitState[cur] == 0)
            {
                _visitState[cur] = 1;
                int next = _parent[cur];
                if (next >= 0 && _visitState[next] == 1)
                {
                    _parent[cur] = -1;
                    break;
                }

                cur = next;
            }

            cur = i;
            while (cur >= 0 && _visitState[cur] == 1)
            {
                _visitState[cur] = 2;
                cur = _parent[cur];
            }
        }

        for (int i = 0; i < _count; i++)
        {
            _visitState[i] = 0;
        }

        // 2. Insert children in descending index order so linked lists iterate in exact ascending index order (0..N-1).
        for (int i = _count - 1; i >= 0; i--)
        {
            int p = _parent[i];
            if (p >= 0)
            {
                _nextSibling[i] = _firstChild[p];
                _firstChild[p] = i;
                _directChildCount[p]++;
            }
        }

        // 3. Compute exact root-relative depth and depth-capped descendant counts from roots only.
        for (int i = 0; i < _count; i++)
        {
            if (_parent[i] < 0)
            {
                ComputeDepthAndDescendants(i, 0);
            }
        }
    }

    public int GetParent(int index)
    {
        return (uint)index < (uint)_count ? _parent[index] : -1;
    }

    public int GetFirstChild(int index)
    {
        return (uint)index < (uint)_count ? _firstChild[index] : -1;
    }

    public int GetNextSibling(int index)
    {
        return (uint)index < (uint)_count ? _nextSibling[index] : -1;
    }

    public int GetDepth(int index)
    {
        return (uint)index < (uint)_count ? _depth[index] : 0;
    }

    public bool HasChildren(int index)
    {
        return (uint)index < (uint)_count && _directChildCount[index] > 0 && _depth[index] < MaxDepth;
    }

    public int GetDirectChildCount(int index)
    {
        return (uint)index < (uint)_count ? _directChildCount[index] : 0;
    }

    public int GetDescendantCount(int index)
    {
        return (uint)index < (uint)_count ? _descendantCount[index] : 0;
    }

    public bool IsRoot(int index)
    {
        return (uint)index < (uint)_count && _parent[index] < 0;
    }

    public bool HasAnyParentWithChildren()
    {
        for (int i = 0; i < _count; i++)
        {
            if (HasChildren(i))
            {
                return true;
            }
        }

        return false;
    }

    public bool HasChildParent(int index)
    {
        if (!HasChildren(index))
        {
            return false;
        }

        int child = _firstChild[index];
        while (child >= 0)
        {
            if (HasChildren(child))
            {
                return true;
            }

            child = _nextSibling[child];
        }

        return false;
    }

    private int ComputeDepthAndDescendants(int index, int depth)
    {
        if ((uint)index >= (uint)_count)
        {
            return 0;
        }

        _depth[index] = depth;
        if (depth >= MaxDepth)
        {
            // Children beyond MaxDepth are not rendered in the hierarchy tree; keep count 0 and propagate depth.
            _descendantCount[index] = 0;
            _visitState[index] = 2;
            int cappedChild = _firstChild[index];
            while (cappedChild >= 0)
            {
                MarkOverflowDepth(cappedChild, depth + 1);
                cappedChild = _nextSibling[cappedChild];
            }

            return 0;
        }

        if (_visitState[index] == 2)
        {
            return _descendantCount[index];
        }

        _visitState[index] = 1;
        int total = 0;
        int child = _firstChild[index];
        while (child >= 0)
        {
            if (_visitState[child] != 1)
            {
                total += 1 + ComputeDepthAndDescendants(child, depth + 1);
            }

            child = _nextSibling[child];
        }

        _descendantCount[index] = total;
        _visitState[index] = 2;
        return total;
    }

    private void MarkOverflowDepth(int index, int depth)
    {
        int curDepth = depth;
        int cur = index;
        // Iterative/bounded marking so deep degenerate chains never blow the call stack.
        while ((uint)cur < (uint)_count && _visitState[cur] != 2)
        {
            _depth[cur] = curDepth;
            _descendantCount[cur] = 0;
            _visitState[cur] = 2;
            int firstChild = _firstChild[cur];
            if (firstChild >= 0)
            {
                int sibling = _nextSibling[firstChild];
                while (sibling >= 0)
                {
                    if (curDepth < MaxDepth + 64)
                    {
                        MarkOverflowDepth(sibling, curDepth + 1);
                    }

                    sibling = _nextSibling[sibling];
                }

                cur = firstChild;
                curDepth++;
            }
            else
            {
                break;
            }
        }
    }

    private void EnsureCapacity(int required)
    {
        if (_parent.Length >= required)
        {
            return;
        }

        int newCap = Math.Max(32, _parent.Length == 0 ? 32 : _parent.Length * 2);
        while (newCap < required)
        {
            newCap *= 2;
        }

        _parent = new int[newCap];
        _firstChild = new int[newCap];
        _nextSibling = new int[newCap];
        _directChildCount = new int[newCap];
        _descendantCount = new int[newCap];
        _depth = new int[newCap];
        _visitState = new byte[newCap];
    }
}

/// <summary>
/// Static zero-OOP helpers for maintaining per-parent collapse sets across hierarchy edits,
/// search reveal, Undo/Redo, reordering, reparenting, and QA verification presets.
/// </summary>
public static class HierarchyCollapseSystem
{
    public static void Prune(HashSet<int> collapsed, HierarchyTreeIndex tree, List<int> scratch)
    {
        if (collapsed.Count == 0)
        {
            return;
        }

        scratch.Clear();
        foreach (int idx in collapsed)
        {
            if (!tree.HasChildren(idx))
            {
                scratch.Add(idx);
            }
        }

        for (int i = 0; i < scratch.Count; i++)
        {
            collapsed.Remove(scratch[i]);
        }

        scratch.Clear();
    }

    public static void ExpandAncestors(
        HashSet<int> collapsed,
        HierarchyTreeIndex tree,
        int nodeIndex,
        bool includeSelf = false)
    {
        if (collapsed.Count == 0 || (uint)nodeIndex >= (uint)tree.Count)
        {
            return;
        }

        int cur = includeSelf ? nodeIndex : tree.GetParent(nodeIndex);
        int guard = HierarchyTreeIndex.MaxDepth + 1;
        while (cur >= 0 && cur < tree.Count && guard-- > 0)
        {
            collapsed.Remove(cur);
            cur = tree.GetParent(cur);
        }
    }

    public static int ResolveHighestCollapsedAncestor(
        HashSet<int> collapsed,
        HierarchyTreeIndex tree,
        int nodeIndex)
    {
        if (collapsed.Count == 0 || (uint)nodeIndex >= (uint)tree.Count)
        {
            return nodeIndex;
        }

        int visibleTarget = nodeIndex;
        int cur = tree.GetParent(nodeIndex);
        int guard = HierarchyTreeIndex.MaxDepth + 1;
        while (cur >= 0 && cur < tree.Count && guard-- > 0)
        {
            if (collapsed.Contains(cur))
            {
                visibleTarget = cur;
            }

            cur = tree.GetParent(cur);
        }

        return visibleTarget;
    }

    public static void CollapseAllParents(HashSet<int> collapsed, HierarchyTreeIndex tree)
    {
        collapsed.Clear();
        for (int i = 0; i < tree.Count; i++)
        {
            if (tree.HasChildren(i))
            {
                collapsed.Add(i);
            }
        }
    }

    public static void ExpandAll(HashSet<int> collapsed)
    {
        collapsed.Clear();
    }

    public static void RemapForInsert(HashSet<int> collapsed, int insertIndex, List<int> scratch)
    {
        if (collapsed.Count == 0)
        {
            return;
        }

        scratch.Clear();
        foreach (int idx in collapsed)
        {
            scratch.Add(idx >= insertIndex ? idx + 1 : idx);
        }

        collapsed.Clear();
        for (int i = 0; i < scratch.Count; i++)
        {
            collapsed.Add(scratch[i]);
        }

        scratch.Clear();
    }

    public static void RemapForSingleRemoval(HashSet<int> collapsed, int removedIndex, List<int> scratch)
    {
        if (collapsed.Count == 0)
        {
            return;
        }

        scratch.Clear();
        foreach (int idx in collapsed)
        {
            if (idx == removedIndex)
            {
                continue;
            }

            scratch.Add(idx > removedIndex ? idx - 1 : idx);
        }

        collapsed.Clear();
        for (int i = 0; i < scratch.Count; i++)
        {
            collapsed.Add(scratch[i]);
        }

        scratch.Clear();
    }

    public static void RemapFromTable(HashSet<int> collapsed, int[] remap, List<int> scratch)
    {
        if (collapsed.Count == 0)
        {
            return;
        }

        scratch.Clear();
        foreach (int idx in collapsed)
        {
            if ((uint)idx < (uint)remap.Length && remap[idx] >= 0)
            {
                scratch.Add(remap[idx]);
            }
        }

        collapsed.Clear();
        for (int i = 0; i < scratch.Count; i++)
        {
            collapsed.Add(scratch[i]);
        }

        scratch.Clear();
    }

    public static void SwapIndices(HashSet<int> collapsed, int idxA, int idxB)
    {
        if (collapsed.Count == 0 || idxA == idxB)
        {
            return;
        }

        bool hasA = collapsed.Contains(idxA);
        bool hasB = collapsed.Contains(idxB);
        if (hasA == hasB)
        {
            return;
        }

        if (hasA)
        {
            collapsed.Remove(idxA);
            collapsed.Add(idxB);
        }
        else
        {
            collapsed.Remove(idxB);
            collapsed.Add(idxA);
        }
    }

    /// <summary>
    /// General, scene-agnostic collapse pattern used by <c>--verify-shot hierarchy-collapsed</c>
    /// to showcase both expanded and collapsed parents (including nested child-parents) in one frame.
    /// </summary>
    public static void ApplyRepresentativeCollapsedPreset(HashSet<int> collapsed, HierarchyTreeIndex tree)
    {
        collapsed.Clear();
        if (tree.Count == 0)
        {
            return;
        }

        int rootParentsSeen = 0;
        int totalRootParents = 0;
        bool hasNestedParents = false;
        for (int i = 0; i < tree.Count; i++)
        {
            if (tree.IsRoot(i) && tree.HasChildren(i))
            {
                totalRootParents++;
                if (tree.HasChildParent(i))
                {
                    hasNestedParents = true;
                }
            }
        }

        if (totalRootParents == 0)
        {
            return;
        }

        if (!hasNestedParents)
        {
            for (int i = 0; i < tree.Count; i++)
            {
                if (!tree.IsRoot(i) || !tree.HasChildren(i))
                {
                    continue;
                }

                rootParentsSeen++;
                if (totalRootParents == 1)
                {
                    collapsed.Add(i);
                }
                else if (rootParentsSeen > 1 && !(totalRootParents >= 4 && rootParentsSeen == totalRootParents))
                {
                    collapsed.Add(i);
                }
            }

            return;
        }

        int expandedRootsWithNested = 0;
        int expandedDepth1WithGrandchildParents = 0;
        for (int i = 0; i < tree.Count; i++)
        {
            if (!tree.IsRoot(i) || !tree.HasChildren(i))
            {
                continue;
            }

            if (tree.HasChildParent(i) && expandedRootsWithNested < 2)
            {
                expandedRootsWithNested++;
                CollapseNestedDescendantsForPreset(collapsed, tree, i, depth: 1, ref expandedDepth1WithGrandchildParents);
            }
            else
            {
                collapsed.Add(i);
            }
        }
    }

    private static void CollapseNestedDescendantsForPreset(
        HashSet<int> collapsed,
        HierarchyTreeIndex tree,
        int parentIndex,
        int depth,
        ref int expandedDepth1WithGrandchildParents)
    {
        if (depth >= HierarchyTreeIndex.MaxDepth)
        {
            return;
        }

        int child = tree.GetFirstChild(parentIndex);
        while (child >= 0)
        {
            if (tree.HasChildren(child))
            {
                if (depth == 1 && tree.HasChildParent(child) && expandedDepth1WithGrandchildParents == 0)
                {
                    expandedDepth1WithGrandchildParents++;
                    CollapseNestedDescendantsForPreset(collapsed, tree, child, depth + 1, ref expandedDepth1WithGrandchildParents);
                }
                else
                {
                    collapsed.Add(child);
                }
            }

            child = tree.GetNextSibling(child);
        }
    }
}
