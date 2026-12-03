using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Deterministic;

namespace BringEngine.Networking;

// =============================================================================
// 1. BIG-WORLD AREA-OF-INTEREST (AoI) SPATIAL CHUNK GRID
// =============================================================================

[StructLayout(LayoutKind.Sequential)]
internal struct SpatialGridNode
{
    public EntityId Entity;
    public WorldChunkCoord Chunk;
    public int Prev;
    public int Next;
    public byte Active;
}

/// <summary>
/// Arena-backed, zero-GC spatial hash grid mapping WorldChunkCoord -&gt; intrusive linked list of EntityIds,
/// with an O(1) sparse EntityId.Index -&gt; node table for instant upsert, move, and remove.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SpatialChunkGrid
{
    public NativeHashMap<int> ChunkHeads;
    internal SpatialGridNode* Nodes;
    internal int* FreeStack;
    internal int* EntityToNode;
    public int FreeTop;
    public int MaxEntityIndex;
    public int MaxEntities;
    public int ActiveEntityCount;

    public readonly int ActiveChunkCount => ChunkHeads.Count;
    public readonly bool IsValid => Nodes != null && FreeStack != null && EntityToNode != null && ChunkHeads.Keys != null;
}

/// <summary>
/// Zero-OOP, zero-GC spatial chunk grid operations for big-world Area-of-Interest queries.
/// </summary>
public static unsafe class SpatialChunkGridSystem
{
    /// <summary>
    /// Allocates a SpatialChunkGrid inside a LinearArena with atomic ArenaMarker rollback on OOM.
    /// </summary>
    public static SpatialChunkGrid Create(ref LinearArena arena, int maxEntityIndex, int maxEntities, int maxChunks)
    {
        if (maxEntityIndex <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntityIndex), "maxEntityIndex must be positive.");
        }

        if (maxEntities <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntities), "maxEntities must be positive.");
        }

        if (maxChunks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunks), "maxChunks must be positive.");
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            NativeHashMap<int> chunkHeads = NativeHashMap<int>.Create(ref arena, maxChunks);
            SpatialGridNode* nodes = arena.Alloc<SpatialGridNode>(maxEntities, 64);
            int* freeStack = arena.AllocUninitialized<int>(maxEntities, 64);
            int* entityToNode = arena.AllocUninitialized<int>(maxEntityIndex, 64);

            for (int i = 0; i < maxEntities; i++)
            {
                freeStack[i] = maxEntities - 1 - i;
            }

            for (int i = 0; i < maxEntityIndex; i++)
            {
                entityToNode[i] = -1;
            }

            return new SpatialChunkGrid
            {
                ChunkHeads = chunkHeads,
                Nodes = nodes,
                FreeStack = freeStack,
                EntityToNode = entityToNode,
                FreeTop = maxEntities,
                MaxEntityIndex = maxEntityIndex,
                MaxEntities = maxEntities,
                ActiveEntityCount = 0,
            };
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    /// <summary>
    /// O(1) insert or move of entity into chunk. Generational handles are stored and checked on Remove/Lookup.
    /// Returns false without mutating state if entity is invalid, out of range, or grid/chunk capacity is full.
    /// </summary>
    public static bool Upsert(ref SpatialChunkGrid grid, EntityId entity, WorldChunkCoord chunk)
    {
        if (!grid.IsValid || !entity.IsValid)
        {
            return false;
        }

        uint eIdx = entity.Index;
        if (eIdx >= (uint)grid.MaxEntityIndex)
        {
            return false;
        }

        int nodeIdx = grid.EntityToNode[eIdx];
        if (nodeIdx >= 0)
        {
            ref SpatialGridNode existing = ref grid.Nodes[nodeIdx];
            if (existing.Entity == entity && existing.Chunk == chunk)
            {
                return true;
            }

            // Check chunk map capacity before unlinking so failure never leaves state broken
            ulong newKey = chunk.PackKey();
            bool chunkExists = grid.ChunkHeads.TryGetPtr(newKey) != null;
            bool oldBecomesEmpty = existing.Prev < 0 && existing.Next < 0;
            if (!chunkExists && !oldBecomesEmpty && grid.ChunkHeads.Count >= grid.ChunkHeads.Capacity - 1)
            {
                return false;
            }

            UnlinkNode(ref grid, nodeIdx);
            existing.Entity = entity;
            existing.Chunk = chunk;
            LinkNode(ref grid, nodeIdx, chunk);
            return true;
        }

        if (grid.FreeTop <= 0)
        {
            return false;
        }

        ulong key = chunk.PackKey();
        if (grid.ChunkHeads.TryGetPtr(key) == null && grid.ChunkHeads.Count >= grid.ChunkHeads.Capacity - 1)
        {
            return false;
        }

        int newNode = grid.FreeStack[--grid.FreeTop];
        grid.EntityToNode[eIdx] = newNode;
        grid.Nodes[newNode] = new SpatialGridNode
        {
            Entity = entity,
            Chunk = chunk,
            Prev = -1,
            Next = -1,
            Active = 1,
        };
        LinkNode(ref grid, newNode, chunk);
        grid.ActiveEntityCount++;
        return true;
    }

    /// <summary>
    /// O(1) generational-safe removal of entity from the spatial grid.
    /// </summary>
    public static bool Remove(ref SpatialChunkGrid grid, EntityId entity)
    {
        if (!grid.IsValid || !entity.IsValid)
        {
            return false;
        }

        uint eIdx = entity.Index;
        if (eIdx >= (uint)grid.MaxEntityIndex)
        {
            return false;
        }

        int nodeIdx = grid.EntityToNode[eIdx];
        if (nodeIdx < 0)
        {
            return false;
        }

        if (grid.Nodes[nodeIdx].Entity != entity)
        {
            return false;
        }

        UnlinkNode(ref grid, nodeIdx);
        grid.Nodes[nodeIdx].Active = 0;
        grid.EntityToNode[eIdx] = -1;
        grid.FreeStack[grid.FreeTop++] = nodeIdx;
        grid.ActiveEntityCount--;
        return true;
    }

    /// <summary>
    /// O(1) generational-safe lookup of an entity's current chunk.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetEntityChunk(in SpatialChunkGrid grid, EntityId entity, out WorldChunkCoord chunk)
    {
        if (grid.IsValid && entity.IsValid)
        {
            uint eIdx = entity.Index;
            if (eIdx < (uint)grid.MaxEntityIndex)
            {
                int nodeIdx = grid.EntityToNode[eIdx];
                if (nodeIdx >= 0 && grid.Nodes[nodeIdx].Entity == entity)
                {
                    chunk = grid.Nodes[nodeIdx].Chunk;
                    return true;
                }
            }
        }
        chunk = default;
        return false;
    }

    /// <summary>
    /// Zero-GC query collecting all entities in a single chunk into results.
    /// Returns true if all entities fit in results; false if results was truncated.
    /// </summary>
    public static bool QueryChunk(in SpatialChunkGrid grid, WorldChunkCoord chunk, Span<EntityId> results, out int count)
    {
        count = 0;
        if (!grid.IsValid)
        {
            return true;
        }

        int* headPtr = grid.ChunkHeads.TryGetPtr(chunk.PackKey());
        if (headPtr == null)
        {
            return true;
        }

        return AppendChunkList(in grid, *headPtr, results, ref count);
    }

    /// <summary>
    /// Zero-GC query collecting all entities within a Chebyshev square radius (center ± radiusChunks).
    /// Returns true if all matching entities fit in results; false if truncated.
    /// </summary>
    public static bool QueryRadius(
        in SpatialChunkGrid grid,
        WorldChunkCoord center,
        int radiusChunks,
        Span<EntityId> results,
        out int count)
    {
        count = 0;
        if (!grid.IsValid || radiusChunks < 0)
        {
            return true;
        }

        long side = (long)radiusChunks * 2L + 1L;
        if (side <= 4096L && side * side <= grid.ChunkHeads.Capacity)
        {
            for (int dz = -radiusChunks; dz <= radiusChunks; dz++)
            {
                long cz = (long)center.Z + dz;
                if (cz < int.MinValue || cz > int.MaxValue)
                {
                    continue;
                }

                for (int dx = -radiusChunks; dx <= radiusChunks; dx++)
                {
                    long cx = (long)center.X + dx;
                    if (cx < int.MinValue || cx > int.MaxValue)
                    {
                        continue;
                    }

                    int* headPtr = grid.ChunkHeads.TryGetPtr(new WorldChunkCoord((int)cx, (int)cz).PackKey());
                    if (headPtr != null)
                    {
                        if (!AppendChunkList(in grid, *headPtr, results, ref count))
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        // Large radius fallback: iterate active chunk table buckets directly in O(ChunkHeads.Capacity)
        for (int s = 0; s < grid.ChunkHeads.Capacity; s++)
        {
            if (grid.ChunkHeads.States[s] != 1)
            {
                continue;
            }

            WorldChunkCoord c = WorldChunkCoord.UnpackKey(grid.ChunkHeads.Keys[s]);
            if (WorldChunkCoord.ChebyshevDistance(c, center) > radiusChunks)
            {
                continue;
            }

            if (!AppendChunkList(in grid, grid.ChunkHeads.Values[s], results, ref count))
            {
                return false;
            }
        }
        return true;
    }

    public static void Clear(ref SpatialChunkGrid grid)
    {
        if (!grid.IsValid)
        {
            return;
        }

        grid.ChunkHeads.Clear();
        for (int i = 0; i < grid.MaxEntityIndex; i++)
        {
            grid.EntityToNode[i] = -1;
        }

        for (int i = 0; i < grid.MaxEntities; i++)
        {
            grid.Nodes[i].Active = 0;
            grid.FreeStack[i] = grid.MaxEntities - 1 - i;
        }
        grid.FreeTop = grid.MaxEntities;
        grid.ActiveEntityCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AppendChunkList(in SpatialChunkGrid grid, int head, Span<EntityId> results, ref int count)
    {
        int cur = head;
        while (cur >= 0)
        {
            if (count >= results.Length)
            {
                return false;
            }

            results[count++] = grid.Nodes[cur].Entity;
            cur = grid.Nodes[cur].Next;
        }
        return true;
    }

    private static void LinkNode(ref SpatialChunkGrid grid, int nodeIdx, WorldChunkCoord chunk)
    {
        ulong key = chunk.PackKey();
        int* headPtr = grid.ChunkHeads.TryGetPtr(key);
        int oldHead = headPtr != null ? *headPtr : -1;
        grid.Nodes[nodeIdx].Prev = -1;
        grid.Nodes[nodeIdx].Next = oldHead;
        if (oldHead >= 0)
        {
            grid.Nodes[oldHead].Prev = nodeIdx;
        }

        if (headPtr != null)
        {
            *headPtr = nodeIdx;
        }
        else
        {
            grid.ChunkHeads.Set(key, nodeIdx);
        }
    }

    private static void UnlinkNode(ref SpatialChunkGrid grid, int nodeIdx)
    {
        ref SpatialGridNode node = ref grid.Nodes[nodeIdx];
        int prev = node.Prev;
        int next = node.Next;

        if (prev >= 0)
        {
            grid.Nodes[prev].Next = next;
        }
        else
        {
            ulong key = node.Chunk.PackKey();
            if (next >= 0)
            {
                grid.ChunkHeads.Set(key, next);
            }
            else
            {
                grid.ChunkHeads.Remove(key);
            }
        }

        if (next >= 0)
        {
            grid.Nodes[next].Prev = prev;
        }

        node.Prev = -1;
        node.Next = -1;
    }
}

// =============================================================================
// 2. PER-CLIENT CHUNK STREAMING TRACKER WITH HYSTERESIS
// =============================================================================

/// <summary>
/// Per-client big-world chunk subscription tracker with load/unload radius hysteresis
/// preventing chunk thrashing as players walk back and forth across chunk boundaries.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NetChunkStreamTracker
{
    public NativeHashMap<int> ActiveIndexMap;
    public WorldChunkCoord* ActiveChunks;
    public int ActiveCount;
    public int MaxActiveChunks;
    public int LoadRadiusChunks;
    public int UnloadRadiusChunks;
    public WorldChunkCoord LastCenter;
    public byte HasCenter;
    public byte NeedsSync;

    public readonly bool IsValid => ActiveChunks != null && ActiveIndexMap.Keys != null && MaxActiveChunks > 0;
}

/// <summary>
/// Zero-OOP, zero-GC chunk streaming subscription system.
/// </summary>
public static unsafe class NetChunkStreamSystem
{
    /// <summary>
    /// Creates a NetChunkStreamTracker inside a LinearArena with atomic ArenaMarker rollback on OOM.
    /// </summary>
    public static NetChunkStreamTracker Create(
        ref LinearArena arena,
        int loadRadiusChunks,
        int unloadRadiusChunks,
        int maxActiveChunks = 0)
    {
        if (loadRadiusChunks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(loadRadiusChunks), "loadRadiusChunks must be non-negative.");
        }

        if (unloadRadiusChunks < loadRadiusChunks)
        {
            throw new ArgumentOutOfRangeException(nameof(unloadRadiusChunks), "unloadRadiusChunks must be >= loadRadiusChunks.");
        }

        if (maxActiveChunks <= 0)
        {
            long side = (long)unloadRadiusChunks * 2L + 1L;
            if (side > 20000L)
            {
                throw new OutOfMemoryException("Default maxActiveChunks overflow for huge unloadRadiusChunks.");
            }

            long area = side * side * 2L;
            if (area < 16L)
            {
                area = 16L;
            }

            if (area > 0x1000_0000L)
            {
                throw new OutOfMemoryException("Default maxActiveChunks exceeds limit.");
            }

            maxActiveChunks = (int)area;
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            NativeHashMap<int> map = NativeHashMap<int>.Create(ref arena, maxActiveChunks);
            WorldChunkCoord* chunks = arena.AllocUninitialized<WorldChunkCoord>(maxActiveChunks, 64);
            return new NetChunkStreamTracker
            {
                ActiveIndexMap = map,
                ActiveChunks = chunks,
                ActiveCount = 0,
                MaxActiveChunks = maxActiveChunks,
                LoadRadiusChunks = loadRadiusChunks,
                UnloadRadiusChunks = unloadRadiusChunks,
                LastCenter = default,
                HasCenter = 0,
                NeedsSync = 0,
            };
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    /// <summary>
    /// Updates the client's center chunk, emitting chunks to unload (outside UnloadRadiusChunks) and
    /// chunks to load (within LoadRadiusChunks). Processes leaves before enters so teleports reuse
    /// capacity cleanly. If caller output spans or capacity cap out, sets overflowed = 1 and resumes
    /// streaming pending chunks on subsequent calls even if center does not change.
    /// </summary>
    public static void UpdateCenter(
        ref NetChunkStreamTracker tracker,
        WorldChunkCoord center,
        Span<WorldChunkCoord> outEnter,
        out int enterCount,
        Span<WorldChunkCoord> outLeave,
        out int leaveCount,
        out byte overflowed)
    {
        enterCount = 0;
        leaveCount = 0;
        overflowed = 0;

        if (!tracker.IsValid)
        {
            overflowed = 1;
            return;
        }

        if (tracker.HasCenter != 0 && tracker.LastCenter == center && tracker.NeedsSync == 0)
        {
            return;
        }

        // Phase 1: Leave chunks strictly beyond UnloadRadiusChunks (swap-back safe reverse scan)
        for (int i = tracker.ActiveCount - 1; i >= 0; i--)
        {
            WorldChunkCoord c = tracker.ActiveChunks[i];
            if (WorldChunkCoord.ChebyshevDistance(c, center) > tracker.UnloadRadiusChunks)
            {
                if (leaveCount >= outLeave.Length)
                {
                    overflowed = 1;
                    break;
                }

                outLeave[leaveCount++] = c;
                tracker.ActiveIndexMap.Remove(c.PackKey());
                int last = --tracker.ActiveCount;
                if (i != last)
                {
                    WorldChunkCoord moved = tracker.ActiveChunks[last];
                    tracker.ActiveChunks[i] = moved;
                    tracker.ActiveIndexMap.Set(moved.PackKey(), i);
                }
            }
        }

        // Phase 2: Enter chunks inside LoadRadiusChunks not yet subscribed
        int loadR = tracker.LoadRadiusChunks;
        bool enterStopped = false;
        for (int dz = -loadR; dz <= loadR && !enterStopped; dz++)
        {
            long cz = (long)center.Z + dz;
            if (cz < int.MinValue || cz > int.MaxValue)
            {
                continue;
            }

            for (int dx = -loadR; dx <= loadR; dx++)
            {
                long cx = (long)center.X + dx;
                if (cx < int.MinValue || cx > int.MaxValue)
                {
                    continue;
                }

                var c = new WorldChunkCoord((int)cx, (int)cz);
                ulong key = c.PackKey();
                if (tracker.ActiveIndexMap.TryGetPtr(key) != null)
                {
                    continue;
                }

                if (enterCount >= outEnter.Length ||
                    tracker.ActiveCount >= tracker.MaxActiveChunks ||
                    tracker.ActiveIndexMap.Count >= tracker.ActiveIndexMap.Capacity - 1)
                {
                    overflowed = 1;
                    enterStopped = true;
                    break;
                }

                int idx = tracker.ActiveCount++;
                tracker.ActiveChunks[idx] = c;
                tracker.ActiveIndexMap.Set(key, idx);
                outEnter[enterCount++] = c;
            }
        }

        tracker.LastCenter = center;
        tracker.HasCenter = 1;
        tracker.NeedsSync = overflowed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSubscribed(in NetChunkStreamTracker tracker, WorldChunkCoord chunk)
        => tracker.IsValid && tracker.ActiveIndexMap.TryGetPtr(chunk.PackKey()) != null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<WorldChunkCoord> GetActiveChunks(in NetChunkStreamTracker tracker)
        => !tracker.IsValid || tracker.ActiveCount <= 0
            ? ReadOnlySpan<WorldChunkCoord>.Empty
            : new ReadOnlySpan<WorldChunkCoord>(tracker.ActiveChunks, tracker.ActiveCount);

    public static void Clear(ref NetChunkStreamTracker tracker)
    {
        if (!tracker.IsValid)
        {
            return;
        }

        tracker.ActiveIndexMap.Clear();
        tracker.ActiveCount = 0;
        tracker.HasCenter = 0;
        tracker.NeedsSync = 0;
    }
}

// =============================================================================
// 3. REDUNDANT UDP INPUT WIRE CODEC & SERVER INPUT QUEUE
// =============================================================================

[StructLayout(LayoutKind.Sequential)]
public struct NetInputQueueSlot<TInput> where TInput : unmanaged
{
    public uint Tick;
    public TInput Input;
    public byte Valid;
}

/// <summary>
/// Server-side per-client power-of-2 input ring buffer supporting redundant UDP input packets,
/// LeadErrorTicks clock-sync feedback calculation, and automatic last-known-input repeat fallback.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NetInputQueue<TInput> where TInput : unmanaged
{
    public NetInputQueueSlot<TInput>* Slots;
    public int Capacity;
    public int Mask;
    public TInput LastConsumedInput;
    public uint HighestReceivedTick;
    public uint LastConsumedTick;
    public float LastLeadErrorTicks;
    public uint MissingInputCount;
    public uint DroppedOldCount;
    public byte HasReceivedAny;
    public byte HasConsumedAny;

    public readonly bool IsValid => Slots != null && Capacity > 0;
}

/// <summary>
/// Zero-OOP, zero-GC redundant input wire codec (repeat bitmask compression) and server input queue system.
/// </summary>
public static unsafe class NetInputWireSystem
{
    public const int MaxInputsPerPacket = 32;
    public const int BackSnapReanchorThresholdTicks = 16;

    /// <summary>
    /// Allocates a power-of-2 server input queue in a LinearArena with atomic ArenaMarker rollback on OOM.
    /// </summary>
    public static NetInputQueue<TInput> CreateQueue<TInput>(ref LinearArena arena, int minCapacity = 64)
        where TInput : unmanaged
    {
        if (minCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minCapacity), "minCapacity must be positive.");
        }

        if (minCapacity > 0x4000_0000)
        {
            throw new OutOfMemoryException($"NetInputQueue capacity {minCapacity} exceeds power-of-2 limit.");
        }

        int cap = 1;
        while (cap < minCapacity)
        {
            cap <<= 1;
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            var slots = arena.Alloc<NetInputQueueSlot<TInput>>(cap, 64);
            return new NetInputQueue<TInput>
            {
                Slots = slots,
                Capacity = cap,
                Mask = cap - 1,
            };
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    /// <summary>
    /// Encodes 1..32 consecutive inputs [firstTick .. firstTick + count - 1] with a compact repeat bitmask:
    /// identical consecutive inputs cost 0 payload bytes (only 1 bit in repeatMask).
    /// </summary>
    public static bool WriteRedundantInputs<TInput>(
        ref NetWriter writer,
        uint firstTick,
        ReadOnlySpan<TInput> inputs,
        delegate*<in TInput, in TInput, bool> equalsFn,
        delegate*<ref NetWriter, in TInput, void> writeFn)
        where TInput : unmanaged
    {
        if (equalsFn == null || writeFn == null || inputs.IsEmpty || inputs.Length > MaxInputsPerPacket)
        {
            return false;
        }

        int count = inputs.Length;
        uint repeatMask = 0u;
        for (int i = 1; i < count; i++)
        {
            if (equalsFn(in inputs[i], in inputs[i - 1]))
            {
                repeatMask |= 1u << i;
            }
        }

        writer.WriteUInt32(firstTick);
        writer.WriteByte((byte)count);
        writer.WriteVarUInt32(repeatMask);
        if (writer.HasOverflow)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (i == 0 || (repeatMask & (1u << i)) == 0)
            {
                writeFn(ref writer, in inputs[i]);
                if (writer.HasOverflow)
                {
                    return false;
                }
            }
        }

        return !writer.HasOverflow;
    }

    /// <summary>
    /// Decodes a redundant input packet written by WriteRedundantInputs, expanding repeated ticks into outInputs.
    /// Safe against truncated/corrupted packets (sets reader.Overflow = 1 and returns false).
    /// </summary>
    public static bool ReadRedundantInputs<TInput>(
        ref NetReader reader,
        Span<TInput> outInputs,
        delegate*<ref NetReader, out TInput, void> readFn,
        out uint firstTick,
        out int count)
        where TInput : unmanaged
    {
        firstTick = 0u;
        count = 0;
        if (readFn == null)
        {
            return false;
        }

        uint ft = reader.ReadUInt32();
        byte cnt = reader.ReadByte();
        uint repeatMask = reader.ReadVarUInt32();

        if (reader.HasOverflow || cnt == 0 || cnt > MaxInputsPerPacket || cnt > outInputs.Length || (repeatMask & 1u) != 0)
        {
            reader.Overflow = 1;
            return false;
        }

        // Reject stray repeat bits above cnt - 1
        if (cnt < 32 && (repeatMask >> cnt) != 0)
        {
            reader.Overflow = 1;
            return false;
        }

        for (int i = 0; i < cnt; i++)
        {
            if ((repeatMask & (1u << i)) != 0)
            {
                outInputs[i] = outInputs[i - 1];
            }
            else
            {
                readFn(ref reader, out outInputs[i]);
                if (reader.HasOverflow)
                {
                    return false;
                }
            }
        }

        firstTick = ft;
        count = cnt;
        return true;
    }

    /// <summary>
    /// Ingests decoded redundant client inputs [firstTick .. firstTick + inputs.Length - 1] into the server queue,
    /// discarding inputs older than currentServerTick or beyond queue capacity, and computes LeadErrorTicks
    /// (actualLead - targetLeadTicks) for SimClockSystem.OnServerClockFeedback.
    /// Guards HighestReceivedTick against far-future poisoning, re-anchors on client backwards hard-snaps,
    /// and only counts genuinely new late ticks in DroppedOldCount (never already-seen redundant history).
    /// Returns the number of newly stored future inputs.
    /// </summary>
    public static int Ingest<TInput>(
        ref NetInputQueue<TInput> queue,
        uint firstTick,
        ReadOnlySpan<TInput> inputs,
        uint currentServerTick,
        float targetLeadTicks,
        out float leadErrorTicks)
        where TInput : unmanaged
    {
        leadErrorTicks = queue.LastLeadErrorTicks;
        if (!queue.IsValid || inputs.IsEmpty)
        {
            return 0;
        }

        bool hadPrev = queue.HasReceivedAny != 0;
        uint prevHighest = queue.HighestReceivedTick;
        float target = float.IsFinite(targetLeadTicks) ? targetLeadTicks : 0f;

        uint newestTick = unchecked(firstTick + (uint)(inputs.Length - 1));
        int newestDiff = SimClockSystem.TickDiff(newestTick, currentServerTick);
        bool reanchored = false;

        if (newestDiff >= queue.Capacity)
        {
            // Far-future packet: report clamped positive lead error without poisoning HighestReceivedTick
            leadErrorTicks = System.Math.Clamp(newestDiff, -10000, 10000) - target;
            queue.LastLeadErrorTicks = leadErrorTicks;
        }
        else
        {
            if (!hadPrev || SimClockSystem.IsTickAfter(newestTick, queue.HighestReceivedTick))
            {
                queue.HighestReceivedTick = newestTick;
                queue.HasReceivedAny = 1;
            }
            else if (newestDiff >= 0 && SimClockSystem.TickDiff(queue.HighestReceivedTick, newestTick) > BackSnapReanchorThresholdTicks)
            {
                // Jump backwards is larger than normal future-packet UDP reordering -> client hard-snapped backwards
                queue.HighestReceivedTick = newestTick;
                reanchored = true;
                for (int s = 0; s < queue.Capacity; s++)
                {
                    if (queue.Slots[s].Valid != 0 && SimClockSystem.IsTickAfter(queue.Slots[s].Tick, newestTick))
                    {
                        queue.Slots[s].Valid = 0;
                    }
                }
            }

            int actualLead = SimClockSystem.TickDiff(queue.HighestReceivedTick, currentServerTick);
            leadErrorTicks = actualLead - target;
            queue.LastLeadErrorTicks = leadErrorTicks;
        }

        int stored = 0;
        for (int i = 0; i < inputs.Length; i++)
        {
            uint tick = unchecked(firstTick + (uint)i);
            int diff = SimClockSystem.TickDiff(tick, currentServerTick);
            if (diff < 0)
            {
                if (!hadPrev || SimClockSystem.IsTickAfter(tick, prevHighest))
                {
                    queue.DroppedOldCount = unchecked(queue.DroppedOldCount + 1u);
                }

                continue;
            }
            if (diff >= queue.Capacity)
            {
                continue;
            }

            int slot = (int)(tick & (uint)queue.Mask);
            ref NetInputQueueSlot<TInput> entry = ref queue.Slots[slot];
            if (reanchored || entry.Valid == 0 || entry.Tick != tick)
            {
                entry = new NetInputQueueSlot<TInput>
                {
                    Tick = tick,
                    Input = inputs[i],
                    Valid = 1,
                };
                stored++;
            }
        }

        return stored;
    }

    /// <summary>
    /// Computes the live clock-sync lead error (actualLead - targetLeadTicks) at currentServerTick
    /// for ticks where no new input packet arrived from the client.
    /// Returns 0 if the queue is invalid or no input has been received yet.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float GetLiveLeadErrorTicks<TInput>(
        in NetInputQueue<TInput> queue,
        uint currentServerTick,
        float targetLeadTicks)
        where TInput : unmanaged
    {
        if (!queue.IsValid || queue.HasReceivedAny == 0)
        {
            return 0f;
        }

        float target = float.IsFinite(targetLeadTicks) ? targetLeadTicks : 0f;
        int actualLead = SimClockSystem.TickDiff(queue.HighestReceivedTick, currentServerTick);
        return actualLead - target;
    }

    /// <summary>
    /// Pops the client's input for serverTick. If the packet arrived late or was lost, repeats
    /// LastConsumedInput (or default if none ever arrived) with wasRepeatedFallback = true so
    /// laggy clients never stall the authoritative server tick.
    /// Returns true if an authentic client input was consumed, false if repeated fallback was used.
    /// </summary>
    public static bool ConsumeForTick<TInput>(
        ref NetInputQueue<TInput> queue,
        uint serverTick,
        out TInput input,
        out bool wasRepeatedFallback)
        where TInput : unmanaged
    {
        if (!queue.IsValid)
        {
            input = default;
            wasRepeatedFallback = true;
            return false;
        }

        int slot = (int)(serverTick & (uint)queue.Mask);
        ref NetInputQueueSlot<TInput> entry = ref queue.Slots[slot];
        if (entry.Valid != 0 && entry.Tick == serverTick)
        {
            input = entry.Input;
            entry.Valid = 0;
            queue.LastConsumedInput = input;
            queue.LastConsumedTick = serverTick;
            queue.HasConsumedAny = 1;
            wasRepeatedFallback = false;
            return true;
        }

        input = queue.HasConsumedAny != 0 ? queue.LastConsumedInput : default;
        queue.LastConsumedTick = serverTick;
        queue.MissingInputCount = unchecked(queue.MissingInputCount + 1u);
        wasRepeatedFallback = true;
        return false;
    }

    public static void ClearQueue<TInput>(ref NetInputQueue<TInput> queue)
        where TInput : unmanaged
    {
        if (!queue.IsValid)
        {
            return;
        }

        NativeMemory.Clear(queue.Slots, (nuint)sizeof(NetInputQueueSlot<TInput>) * (nuint)queue.Capacity);
        queue.LastConsumedInput = default;
        queue.HighestReceivedTick = 0u;
        queue.LastConsumedTick = 0u;
        queue.LastLeadErrorTicks = 0f;
        queue.MissingInputCount = 0u;
        queue.DroppedOldCount = 0u;
        queue.HasReceivedAny = 0;
        queue.HasConsumedAny = 0;
    }
}

// =============================================================================
// 4. DELTA ENTITY REPLICATION TABLE, PER-CLIENT BASELINE & WIRE CODEC
// =============================================================================

[StructLayout(LayoutKind.Sequential)]
public struct NetReplicatedEntityRecord
{
    public EntityId Entity;
    public uint SpawnTick;
    public uint LastChangedTick;
    public uint PrevChangedTick;
    public uint DirtyFieldMask;
    public uint CumulativeMask;
    public WorldChunkCoord Chunk;
    public ushort TypeId;
    public byte HasPrevChanged;
    public byte Active;
}

/// <summary>
/// Server-side dense/sparse table tracking replicated entities, dirty field masks, and change ticks.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NetEntityReplicationTable
{
    public NetReplicatedEntityRecord* Records;
    public int* EntityToDense;
    public int MaxEntityIndex;
    public int DenseCapacity;
    public int ActiveCount;

    public readonly bool IsValid => Records != null && EntityToDense != null && DenseCapacity > 0;
}

[StructLayout(LayoutKind.Sequential)]
public struct NetClientKnownEntity
{
    public EntityId Entity;
    public uint LastAckedStateTick;
    public uint PendingStateTick;
    public uint LatestSpawnStateTick;
    public uint LastSentServerTick;
    public uint SentHistoryMask; // bit k == 1 => spawn or PendingStateTick was sent in packet (LastSentServerTick - k)
    public uint PendingMask;
    public byte SpawnAcked;
    public byte HasAcked;
    public byte HasSent;
    public byte InAoiScratch;
    public byte Active;
}

/// <summary>
/// Per-client replication baseline tracking entities currently known in the client's AoI
/// and their per-entity ack / send history for bandwidth-efficient delta replication.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NetClientBaseline
{
    public NetClientKnownEntity* Known;
    public int* EntityToKnown;
    public int MaxEntityIndex;
    public int MaxKnown;
    public int KnownCount;
    public uint LastAckedTick;
    public uint LastSentTick;
    public byte HasAckedAny;
    public byte HasSentAny;

    public readonly bool IsValid => Known != null && EntityToKnown != null && MaxKnown > 0;
}

[StructLayout(LayoutKind.Sequential)]
public struct NetPlannedUpdate
{
    public EntityId Entity;
    public uint DirtyMask;
    public ushort TypeId;
}

/// <summary>
/// Zero-OOP, zero-GC server-authoritative AoI delta entity replication and length-framed wire codec.
/// </summary>
public static unsafe class NetReplicationSystem
{
    public static NetEntityReplicationTable CreateTable(ref LinearArena arena, int maxEntityIndex, int denseCapacity)
    {
        if (maxEntityIndex <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntityIndex), "maxEntityIndex must be positive.");
        }

        if (denseCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(denseCapacity), "denseCapacity must be positive.");
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            NetReplicatedEntityRecord* records = arena.Alloc<NetReplicatedEntityRecord>(denseCapacity, 64);
            int* entityToDense = arena.AllocUninitialized<int>(maxEntityIndex, 64);
            for (int i = 0; i < maxEntityIndex; i++)
            {
                entityToDense[i] = -1;
            }

            return new NetEntityReplicationTable
            {
                Records = records,
                EntityToDense = entityToDense,
                MaxEntityIndex = maxEntityIndex,
                DenseCapacity = denseCapacity,
                ActiveCount = 0,
            };
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    public static NetClientBaseline CreateBaseline(ref LinearArena arena, int maxEntityIndex, int maxKnown)
    {
        if (maxEntityIndex <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntityIndex), "maxEntityIndex must be positive.");
        }

        if (maxKnown <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKnown), "maxKnown must be positive.");
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            NetClientKnownEntity* known = arena.Alloc<NetClientKnownEntity>(maxKnown, 64);
            int* entityToKnown = arena.AllocUninitialized<int>(maxEntityIndex, 64);
            for (int i = 0; i < maxEntityIndex; i++)
            {
                entityToKnown[i] = -1;
            }

            return new NetClientBaseline
            {
                Known = known,
                EntityToKnown = entityToKnown,
                MaxEntityIndex = maxEntityIndex,
                MaxKnown = maxKnown,
                KnownCount = 0,
            };
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    public static bool RegisterEntity(
        ref NetEntityReplicationTable table,
        EntityId entity,
        WorldChunkCoord chunk,
        uint tick,
        ushort typeId = 0,
        uint initialDirtyMask = 0xFFFF_FFFFu)
    {
        if (!table.IsValid || !entity.IsValid)
        {
            return false;
        }

        uint idx = entity.Index;
        if (idx >= (uint)table.MaxEntityIndex)
        {
            return false;
        }

        int dense = table.EntityToDense[idx];
        if (dense >= 0)
        {
            table.Records[dense] = new NetReplicatedEntityRecord
            {
                Entity = entity,
                SpawnTick = tick,
                LastChangedTick = tick,
                PrevChangedTick = 0u,
                DirtyFieldMask = initialDirtyMask,
                CumulativeMask = 0u,
                Chunk = chunk,
                TypeId = typeId,
                HasPrevChanged = 0,
                Active = 1,
            };
            return true;
        }

        if (table.ActiveCount >= table.DenseCapacity)
        {
            return false;
        }

        int newDense = table.ActiveCount++;
        table.EntityToDense[idx] = newDense;
        table.Records[newDense] = new NetReplicatedEntityRecord
        {
            Entity = entity,
            SpawnTick = tick,
            LastChangedTick = tick,
            PrevChangedTick = 0u,
            DirtyFieldMask = initialDirtyMask,
            CumulativeMask = 0u,
            Chunk = chunk,
            TypeId = typeId,
            HasPrevChanged = 0,
            Active = 1,
        };
        return true;
    }

    public static bool UnregisterEntity(ref NetEntityReplicationTable table, EntityId entity)
    {
        if (!table.IsValid || !entity.IsValid)
        {
            return false;
        }

        uint idx = entity.Index;
        if (idx >= (uint)table.MaxEntityIndex)
        {
            return false;
        }

        int dense = table.EntityToDense[idx];
        if (dense < 0 || table.Records[dense].Entity != entity)
        {
            return false;
        }

        int last = --table.ActiveCount;
        if (dense != last)
        {
            NetReplicatedEntityRecord moved = table.Records[last];
            table.Records[dense] = moved;
            table.EntityToDense[moved.Entity.Index] = dense;
        }
        table.Records[last].Active = 0;
        table.EntityToDense[idx] = -1;
        return true;
    }

    public static bool MarkDirty(ref NetEntityReplicationTable table, EntityId entity, uint dirtyMask, uint tick)
    {
        if (!table.IsValid || !entity.IsValid || dirtyMask == 0u)
        {
            return false;
        }

        uint idx = entity.Index;
        if (idx >= (uint)table.MaxEntityIndex)
        {
            return false;
        }

        int dense = table.EntityToDense[idx];
        if (dense < 0 || table.Records[dense].Entity != entity)
        {
            return false;
        }

        ref NetReplicatedEntityRecord rec = ref table.Records[dense];
        if (rec.LastChangedTick == tick)
        {
            rec.DirtyFieldMask |= dirtyMask;
        }
        else if (SimClockSystem.IsTickAfter(tick, rec.LastChangedTick))
        {
            rec.PrevChangedTick = rec.LastChangedTick;
            rec.HasPrevChanged = 1;
            rec.LastChangedTick = tick;
            rec.DirtyFieldMask = dirtyMask;
        }
        rec.CumulativeMask |= dirtyMask;
        return true;
    }

    public static bool UpdateEntityChunk(ref NetEntityReplicationTable table, EntityId entity, WorldChunkCoord chunk)
    {
        if (!table.IsValid || !entity.IsValid)
        {
            return false;
        }

        uint idx = entity.Index;
        if (idx >= (uint)table.MaxEntityIndex)
        {
            return false;
        }

        int dense = table.EntityToDense[idx];
        if (dense < 0 || table.Records[dense].Entity != entity)
        {
            return false;
        }

        table.Records[dense].Chunk = chunk;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetRecord(in NetEntityReplicationTable table, EntityId entity, out NetReplicatedEntityRecord record)
    {
        if (table.IsValid && entity.IsValid)
        {
            uint idx = entity.Index;
            if (idx < (uint)table.MaxEntityIndex)
            {
                int dense = table.EntityToDense[idx];
                if (dense >= 0 && table.Records[dense].Entity == entity)
                {
                    record = table.Records[dense];
                    return true;
                }
            }
        }
        record = default;
        return false;
    }

    public static void ClearTable(ref NetEntityReplicationTable table)
    {
        if (!table.IsValid)
        {
            return;
        }

        for (int i = 0; i < table.ActiveCount; i++)
        {
            table.EntityToDense[table.Records[i].Entity.Index] = -1;
        }

        table.ActiveCount = 0;
    }

    public static void ClearBaseline(ref NetClientBaseline baseline)
    {
        if (!baseline.IsValid)
        {
            return;
        }

        for (int i = 0; i < baseline.KnownCount; i++)
        {
            baseline.EntityToKnown[baseline.Known[i].Entity.Index] = -1;
        }

        baseline.KnownCount = 0;
        baseline.LastAckedTick = 0u;
        baseline.LastSentTick = 0u;
        baseline.HasAckedAny = 0;
        baseline.HasSentAny = 0;
    }

    /// <summary>
    /// Records a client acknowledgment of server tick ackTick.
    /// When cumulative == false (default, unreliable UDP safe), only entities whose Spawn or PendingStateTick
    /// was actually included in packet ackTick (verified via SentHistoryMask) advance their acked baseline.
    /// When cumulative == true (reliable ordered stream), all entities sent at &lt;= ackTick advance.
    /// </summary>
    public static void AcknowledgeTick(ref NetClientBaseline baseline, uint ackTick, bool cumulative = false)
    {
        if (!baseline.IsValid)
        {
            return;
        }

        if (baseline.HasAckedAny == 0 || SimClockSystem.IsTickAfter(ackTick, baseline.LastAckedTick))
        {
            baseline.LastAckedTick = ackTick;
            baseline.HasAckedAny = 1;
        }

        for (int i = 0; i < baseline.KnownCount; i++)
        {
            ref NetClientKnownEntity k = ref baseline.Known[i];
            if (k.HasSent == 0)
            {
                continue;
            }

            int delta = SimClockSystem.TickDiff(k.LastSentServerTick, ackTick);
            bool matched;
            bool matchedLatest;
            if (cumulative)
            {
                matchedLatest = delta <= 0;
                if (matchedLatest)
                {
                    matched = true;
                }
                else if (k.SpawnAcked == 0 && delta < 32)
                {
                    matched = (k.SentHistoryMask >> delta) != 0u;
                }
                else
                {
                    matched = false;
                }
            }
            else
            {
                matched = delta >= 0 && delta < 32 && (k.SentHistoryMask & (1u << delta)) != 0u;
                matchedLatest = matched && delta == 0;
            }

            if (matched)
            {
                if (k.SpawnAcked == 0)
                {
                    // If the ack is for an earlier spawn retry (not the latest), conservatively anchor
                    // LastAckedStateTick to PendingStateTick (earliest unacked spawn's state tick) so any
                    // intervening mutations automatically emit an Update on the next tick.
                    uint ackedStateTick = matchedLatest ? k.LatestSpawnStateTick : k.PendingStateTick;
                    k.SpawnAcked = 1;
                    k.LastAckedStateTick = ackedStateTick;
                    k.HasAcked = 1;
                }
                else if (k.HasAcked == 0 || SimClockSystem.IsTickAfterOrEqual(k.PendingStateTick, k.LastAckedStateTick))
                {
                    k.LastAckedStateTick = k.PendingStateTick;
                    k.HasAcked = 1;
                }
                k.PendingMask = 0u;
                k.SentHistoryMask = 0u;
                k.HasSent = 0;
            }
        }
    }

    /// <summary>
    /// Plans a zero-GC per-client replication batch from the client's current AoI entity span:
    /// - Spawns: entities newly entering AoI (plus unacked spawn retries when reliableSpawns == false), capped to outSpawns.Length.
    /// - Updates: spawn-acked entities in AoI whose state changed since the client's acked baseline
    ///   (or since last send when resendUnacked == false), capped to outUpdates.Length.
    /// - Despawns: entities previously known by the client that left AoI, were unregistered, or changed generation.
    /// Set reliableSpawns = true when Spawns/Despawns are delivered over ReliableOrdered (zero redundant update traffic
    /// while waiting for RTT acks); leave false for unreliable UDP so lost Spawns retry as Spawns, never Updates.
    /// </summary>
    public static void PlanDeltaBatch(
        in NetEntityReplicationTable table,
        ref NetClientBaseline baseline,
        ReadOnlySpan<EntityId> aoiEntities,
        uint serverTick,
        Span<EntityId> outSpawns,
        out int spawnCount,
        Span<NetPlannedUpdate> outUpdates,
        out int updateCount,
        Span<EntityId> outDespawns,
        out int despawnCount,
        bool resendUnacked = true,
        bool reliableSpawns = false)
    {
        spawnCount = 0;
        updateCount = 0;
        despawnCount = 0;

        if (!table.IsValid || !baseline.IsValid)
        {
            return;
        }

        for (int i = 0; i < baseline.KnownCount; i++)
        {
            baseline.Known[i].InAoiScratch = 0;
        }

        // Pass 1: Match AoI entities against known baseline (Updates & Spawns)
        for (int i = 0; i < aoiEntities.Length; i++)
        {
            EntityId eid = aoiEntities[i];
            if (!eid.IsValid)
            {
                continue;
            }

            uint idx = eid.Index;
            if (idx >= (uint)table.MaxEntityIndex || idx >= (uint)baseline.MaxEntityIndex)
            {
                continue;
            }

            int dense = table.EntityToDense[idx];
            if (dense < 0)
            {
                continue;
            }

            ref NetReplicatedEntityRecord rec = ref table.Records[dense];
            if (rec.Active == 0 || rec.Entity != eid)
            {
                continue;
            }

            int knownIdx = baseline.EntityToKnown[idx];
            if (knownIdx >= 0)
            {
                ref NetClientKnownEntity k = ref baseline.Known[knownIdx];
                if (k.Entity == eid)
                {
                    if (k.InAoiScratch != 0)
                    {
                        continue; // Deduplicate repeated EntityIds in aoiEntities
                    }

                    k.InAoiScratch = 1;

                    if (k.SpawnAcked == 0)
                    {
                        // Never emit outUpdates before the client has acknowledged the Spawn!
                        if ((k.HasSent == 0 || resendUnacked) && spawnCount < outSpawns.Length)
                        {
                            outSpawns[spawnCount++] = eid;
                            RecordSpawnSent(ref k, rec.LastChangedTick, serverTick);
                        }
                        continue;
                    }

                    bool needsUpdate;
                    if (resendUnacked)
                    {
                        needsUpdate = k.HasAcked == 0 || SimClockSystem.IsTickAfter(rec.LastChangedTick, k.LastAckedStateTick);
                    }
                    else
                    {
                        uint latestKnown = k.HasSent != 0 ? k.PendingStateTick : k.LastAckedStateTick;
                        needsUpdate = (k.HasAcked == 0 && k.HasSent == 0) || SimClockSystem.IsTickAfter(rec.LastChangedTick, latestKnown);
                    }

                    if (needsUpdate && updateCount < outUpdates.Length)
                    {
                        bool missedMultiple = rec.HasPrevChanged != 0 &&
                            (k.HasAcked == 0 || SimClockSystem.IsTickAfter(rec.PrevChangedTick, k.LastAckedStateTick));
                        uint mask = (missedMultiple ? rec.CumulativeMask : rec.DirtyFieldMask) | k.PendingMask;
                        if (mask == 0u)
                        {
                            mask = rec.CumulativeMask != 0u ? rec.CumulativeMask : 0xFFFF_FFFFu;
                        }

                        outUpdates[updateCount++] = new NetPlannedUpdate
                        {
                            Entity = eid,
                            DirtyMask = mask,
                            TypeId = rec.TypeId,
                        };

                        RecordSent(ref k, rec.LastChangedTick, serverTick, mask);
                    }
                    continue;
                }

                // Slot recycled with new generation: despawn old generation first if capacity permits
                if (despawnCount < outDespawns.Length)
                {
                    outDespawns[despawnCount++] = k.Entity;
                    RemoveKnownAt(ref baseline, knownIdx);
                }
                else
                {
                    // Leave old generation unmarked so next tick despawns it before spawning the new one
                    continue;
                }
            }

            // New entity entering AoI -> Spawn
            if (spawnCount < outSpawns.Length && baseline.KnownCount < baseline.MaxKnown)
            {
                int slot = baseline.KnownCount++;
                baseline.EntityToKnown[idx] = slot;
                if (reliableSpawns)
                {
                    baseline.Known[slot] = new NetClientKnownEntity
                    {
                        Entity = eid,
                        LastAckedStateTick = rec.LastChangedTick,
                        PendingStateTick = rec.LastChangedTick,
                        LatestSpawnStateTick = rec.LastChangedTick,
                        LastSentServerTick = serverTick,
                        SentHistoryMask = 0u,
                        PendingMask = 0u,
                        SpawnAcked = 1,
                        HasAcked = 1,
                        HasSent = 0,
                        InAoiScratch = 1,
                        Active = 1,
                    };
                }
                else
                {
                    baseline.Known[slot] = new NetClientKnownEntity
                    {
                        Entity = eid,
                        LastAckedStateTick = rec.LastChangedTick,
                        PendingStateTick = rec.LastChangedTick,
                        LatestSpawnStateTick = rec.LastChangedTick,
                        LastSentServerTick = serverTick,
                        SentHistoryMask = 1u,
                        PendingMask = 0u,
                        SpawnAcked = 0,
                        HasAcked = 0,
                        HasSent = 1,
                        InAoiScratch = 1,
                        Active = 1,
                    };
                }
                outSpawns[spawnCount++] = eid;
            }
        }

        // Pass 2: Any known entity not seen in AoI (or unregistered from table) -> Despawn
        for (int i = baseline.KnownCount - 1; i >= 0; i--)
        {
            if (baseline.Known[i].InAoiScratch == 0)
            {
                if (despawnCount >= outDespawns.Length)
                {
                    break;
                }

                outDespawns[despawnCount++] = baseline.Known[i].Entity;
                RemoveKnownAt(ref baseline, i);
            }
        }

        baseline.LastSentTick = serverTick;
        baseline.HasSentAny = 1;
    }

    /// <summary>
    /// Writes a length-framed delta replication packet in Despawns -&gt; Spawns -&gt; Updates wire order
    /// using delegate* callbacks, ensuring same-tick generational slot reuse always despawns the old
    /// entity before spawning its replacement. Each spawn and update payload is prefixed with a 16-bit LE
    /// byte length so corrupt/partial packets cannot desynchronize subsequent entity parsing.
    /// </summary>
    public static bool WriteDeltaPacket(
        ref NetWriter writer,
        uint serverTick,
        uint ackedClientTick,
        in NetEntityReplicationTable table,
        ReadOnlySpan<EntityId> spawns,
        ReadOnlySpan<NetPlannedUpdate> updates,
        ReadOnlySpan<EntityId> despawns,
        void* userContext,
        delegate*<void*, ref NetWriter, EntityId, void> writeSpawnPayload,
        delegate*<void*, ref NetWriter, EntityId, uint, void> writeUpdatePayload)
    {
        if (!spawns.IsEmpty && writeSpawnPayload == null)
        {
            return false;
        }

        if (!updates.IsEmpty && writeUpdatePayload == null)
        {
            return false;
        }

        writer.WriteUInt32(serverTick);
        writer.WriteUInt32(ackedClientTick);

        // Section 1: Despawns (always first so same-tick generational slot reuse frees client slots before Spawns)
        writer.WriteVarUInt32((uint)despawns.Length);
        if (writer.HasOverflow)
        {
            return false;
        }

        for (int i = 0; i < despawns.Length; i++)
        {
            writer.WriteEntityId(despawns[i]);
            if (writer.HasOverflow)
            {
                return false;
            }
        }

        // Section 2: Spawns
        writer.WriteVarUInt32((uint)spawns.Length);
        if (writer.HasOverflow)
        {
            return false;
        }

        for (int i = 0; i < spawns.Length; i++)
        {
            EntityId eid = spawns[i];
            ushort typeId = TryGetRecord(in table, eid, out NetReplicatedEntityRecord rec) ? rec.TypeId : (ushort)0;
            writer.WriteEntityId(eid);
            writer.WriteUInt16(typeId);

            int lenPos = writer.Position;
            writer.WriteUInt16(0); // placeholder for payload length
            if (writer.HasOverflow)
            {
                return false;
            }

            int payloadStart = writer.Position;
            writeSpawnPayload(userContext, ref writer, eid);
            if (writer.HasOverflow)
            {
                return false;
            }

            int payloadLen = writer.Position - payloadStart;
            if (payloadLen < 0 || payloadLen > ushort.MaxValue)
            {
                writer.Overflow = 1;
                return false;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(writer.Data + lenPos, 2), (ushort)payloadLen);
        }

        // Section 3: Updates
        writer.WriteVarUInt32((uint)updates.Length);
        if (writer.HasOverflow)
        {
            return false;
        }

        for (int i = 0; i < updates.Length; i++)
        {
            NetPlannedUpdate upd = updates[i];
            writer.WriteEntityId(upd.Entity);
            writer.WriteVarUInt32(upd.DirtyMask);

            int lenPos = writer.Position;
            writer.WriteUInt16(0); // placeholder for payload length
            if (writer.HasOverflow)
            {
                return false;
            }

            int payloadStart = writer.Position;
            writeUpdatePayload(userContext, ref writer, upd.Entity, upd.DirtyMask);
            if (writer.HasOverflow)
            {
                return false;
            }

            int payloadLen = writer.Position - payloadStart;
            if (payloadLen < 0 || payloadLen > ushort.MaxValue)
            {
                writer.Overflow = 1;
                return false;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(writer.Data + lenPos, 2), (ushort)payloadLen);
        }

        return !writer.HasOverflow;
    }

    /// <summary>
    /// Reads a length-framed delta replication packet written by WriteDeltaPacket and dispatches callbacks
    /// strictly in Despawns -&gt; Spawns -&gt; Updates order so same-tick generational slot reuse frees old slots
    /// before spawning new entities. Every entity payload is decoded through a strictly bounded sub-NetReader
    /// so truncated or malformed packets set reader.Overflow = 1 and abort safely with 0 exceptions and 0 GC.
    /// </summary>
    public static bool ReadDeltaPacket(
        ref NetReader reader,
        out uint serverTick,
        out uint ackedClientTick,
        out int spawnCount,
        out int updateCount,
        out int despawnCount,
        void* userContext,
        delegate*<void*, ref NetReader, EntityId, ushort, void> onSpawn,
        delegate*<void*, ref NetReader, EntityId, uint, void> onUpdate,
        delegate*<void*, EntityId, void> onDespawn,
        int maxSpawns = 4096,
        int maxUpdates = 4096,
        int maxDespawns = 4096)
    {
        serverTick = 0u;
        ackedClientTick = 0u;
        spawnCount = 0;
        updateCount = 0;
        despawnCount = 0;

        serverTick = reader.ReadUInt32();
        ackedClientTick = reader.ReadUInt32();

        // Section 1: Despawns
        uint dsCount = reader.ReadVarUInt32();
        if (reader.HasOverflow || dsCount > (uint)System.Math.Max(0, maxDespawns))
        {
            reader.Overflow = 1;
            return false;
        }

        for (uint i = 0; i < dsCount; i++)
        {
            EntityId eid = reader.ReadEntityId();
            if (reader.HasOverflow)
            {
                return false;
            }

            if (onDespawn != null)
            {
                onDespawn(userContext, eid);
            }

            despawnCount++;
        }

        // Section 2: Spawns
        uint spCount = reader.ReadVarUInt32();
        if (reader.HasOverflow || spCount > (uint)System.Math.Max(0, maxSpawns))
        {
            reader.Overflow = 1;
            return false;
        }

        for (uint i = 0; i < spCount; i++)
        {
            EntityId eid = reader.ReadEntityId();
            ushort typeId = reader.ReadUInt16();
            ushort payloadLen = reader.ReadUInt16();
            if (reader.HasOverflow || payloadLen > reader.Remaining)
            {
                reader.Overflow = 1;
                return false;
            }

            NetReader sub = NetReader.Create(payloadLen > 0 ? reader.Data + reader.Position : null, payloadLen);
            reader.Position += payloadLen;
            if (onSpawn != null)
            {
                onSpawn(userContext, ref sub, eid, typeId);
                if (sub.HasOverflow)
                {
                    reader.Overflow = 1;
                    return false;
                }
            }
            spawnCount++;
        }

        // Section 3: Updates
        uint upCount = reader.ReadVarUInt32();
        if (reader.HasOverflow || upCount > (uint)System.Math.Max(0, maxUpdates))
        {
            reader.Overflow = 1;
            return false;
        }

        for (uint i = 0; i < upCount; i++)
        {
            EntityId eid = reader.ReadEntityId();
            uint dirtyMask = reader.ReadVarUInt32();
            ushort payloadLen = reader.ReadUInt16();
            if (reader.HasOverflow || payloadLen > reader.Remaining)
            {
                reader.Overflow = 1;
                return false;
            }

            NetReader sub = NetReader.Create(payloadLen > 0 ? reader.Data + reader.Position : null, payloadLen);
            reader.Position += payloadLen;
            if (onUpdate != null)
            {
                onUpdate(userContext, ref sub, eid, dirtyMask);
                if (sub.HasOverflow)
                {
                    reader.Overflow = 1;
                    return false;
                }
            }
            updateCount++;
        }

        return !reader.HasOverflow;
    }

    private static void RecordSpawnSent(ref NetClientKnownEntity k, uint stateTick, uint serverTick)
    {
        if (k.HasSent == 0)
        {
            k.PendingStateTick = stateTick;
            k.LatestSpawnStateTick = stateTick;
            k.LastSentServerTick = serverTick;
            k.SentHistoryMask = 1u;
            k.HasSent = 1;
            return;
        }

        int shift = SimClockSystem.TickDiff(serverTick, k.LastSentServerTick);
        if (shift >= 32)
        {
            // All previous unacked spawn sends shifted out of the 32-tick history window
            k.PendingStateTick = stateTick;
            k.LatestSpawnStateTick = stateTick;
            k.LastSentServerTick = serverTick;
            k.SentHistoryMask = 1u;
        }
        else if (shift > 0)
        {
            k.SentHistoryMask = (k.SentHistoryMask << shift) | 1u;
            k.LastSentServerTick = serverTick;
            k.LatestSpawnStateTick = stateTick;
            // Preserve k.PendingStateTick as the conservative earliest state tick among unacked spawns
        }
        else if (shift == 0)
        {
            k.SentHistoryMask |= 1u;
            if (SimClockSystem.IsTickAfter(k.LatestSpawnStateTick, stateTick))
            {
                k.LatestSpawnStateTick = stateTick;
            }

            if (SimClockSystem.IsTickAfter(k.PendingStateTick, stateTick))
            {
                k.PendingStateTick = stateTick;
            }
        }
    }

    private static void RecordSent(ref NetClientKnownEntity k, uint stateTick, uint serverTick, uint mask)
    {
        if (k.HasSent == 0 || k.PendingStateTick != stateTick)
        {
            k.PendingStateTick = stateTick;
            k.LastSentServerTick = serverTick;
            k.SentHistoryMask = 1u;
            k.PendingMask |= mask;
            k.HasSent = 1;
            return;
        }

        int shift = SimClockSystem.TickDiff(serverTick, k.LastSentServerTick);
        if (shift > 0)
        {
            k.SentHistoryMask = shift >= 32 ? 1u : ((k.SentHistoryMask << shift) | 1u);
            k.LastSentServerTick = serverTick;
        }
        else if (shift == 0)
        {
            k.SentHistoryMask |= 1u;
        }
        k.PendingMask |= mask;
    }

    private static void RemoveKnownAt(ref NetClientBaseline baseline, int index)
    {
        EntityId removed = baseline.Known[index].Entity;
        int last = --baseline.KnownCount;
        if (index != last)
        {
            NetClientKnownEntity moved = baseline.Known[last];
            baseline.Known[index] = moved;
            baseline.EntityToKnown[moved.Entity.Index] = index;
        }
        baseline.Known[last].Active = 0;
        baseline.EntityToKnown[removed.Index] = -1;
    }
}
