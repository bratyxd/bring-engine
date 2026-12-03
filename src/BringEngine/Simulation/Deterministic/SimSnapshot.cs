using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Assets.Compression;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Networking;

namespace BringEngine.Simulation.Deterministic;

// =============================================================================
// 1. CONTIGUOUS FIXED-ADDRESS SIMULATION STATE SLAB + LZ4 SNAPSHOT CODEC
// =============================================================================

/// <summary>
/// Dedicated fixed-address LinearArena holding all deterministic rollback-able simulation state.
/// Because BasePtr never moves during the slab's lifetime, internal T* pointers stored inside
/// slab allocations remain valid across in-place Buffer.MemoryCopy restores with zero pointer fixup.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SimStateSlab
{
    public LinearArena Arena;
    public ulong NameHash;

    public readonly bool IsValid => Arena.IsValid;
    public readonly byte* BasePtr => Arena.BasePtr;
    public readonly nuint CapacityBytes => Arena.Capacity;
    public readonly nuint UsedBytes => Arena.Offset;
}

/// <summary>
/// Zero-OOP, zero-GC operations on SimStateSlab including deterministic CRC32 checksums
/// and bounded LZ4 snapshot wire compression/restoration.
/// </summary>
public static unsafe class SimStateSlabSystem
{
    public const uint SnapshotMagic = 0x504E5342u; // "BSNP"
    public const byte SnapshotVersion = 1;
    public const byte FlagRaw = 0;
    public const byte FlagLz4 = 1;
    public const int CompressedHeaderBytes = 16;

    /// <summary>
    /// Creates a fixed-address 64-byte aligned native slab for deterministic simulation state.
    /// </summary>
    public static SimStateSlab Create(nuint capacityBytes, ulong nameHash = 0)
    {
        return new SimStateSlab
        {
            Arena = LinearArena.Create(capacityBytes, nameHash),
            NameHash = nameHash,
        };
    }

    public static void Dispose(ref SimStateSlab slab)
    {
        slab.Arena.Dispose();
        slab.NameHash = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Reset(ref SimStateSlab slab) => slab.Arena.Reset();

    /// <summary>
    /// Computes deterministic IEEE 802.3 CRC32 over slab.BasePtr[0 .. slab.UsedBytes).
    /// </summary>
    public static uint ComputeCrc32(in SimStateSlab slab)
    {
        if (!slab.IsValid || slab.UsedBytes == 0)
        {
            return 0u;
        }

        nuint remaining = slab.UsedBytes;
        byte* ptr = slab.BasePtr;
        uint crc = 0u;
        const int MaxChunk = 1 << 30;
        while (remaining > 0)
        {
            int chunk = remaining > (nuint)MaxChunk ? MaxChunk : (int)remaining;
            crc = NetHash.Crc32(new ReadOnlySpan<byte>(ptr, chunk), crc);
            ptr += chunk;
            remaining -= (nuint)chunk;
        }
        return crc;
    }

    /// <summary>
    /// Returns the worst-case output buffer size needed by CompressSnapshot for a slab of uncompressedBytes.
    /// </summary>
    public static int GetMaxCompressedSize(nuint uncompressedBytes)
    {
        if (uncompressedBytes > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(uncompressedBytes), "Slab exceeds maximum compressible size.");
        }

        ulong raw = uncompressedBytes;
        ulong total = (ulong)CompressedHeaderBytes + raw + (raw / 255UL) + 32UL;
        if (total > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(uncompressedBytes), "Compressed buffer bound exceeds int.MaxValue.");
        }

        return (int)total;
    }

    /// <summary>
    /// Zero-GC LZ4 snapshot compressor writing a 16-byte validated header (magic, version, flags,
    /// uncompressed byte count, IEEE CRC32) followed by LZ4 block data (or raw bytes if incompressible).
    /// Returns false without throwing if dst is too small or slab is invalid.
    /// </summary>
    public static bool CompressSnapshot(in SimStateSlab slab, Span<byte> dst, out int compressedBytes)
    {
        compressedBytes = 0;
        if (!slab.IsValid || slab.UsedBytes > int.MaxValue || dst.Length < CompressedHeaderBytes)
        {
            return false;
        }

        int rawLen = (int)slab.UsedBytes;
        uint crc = ComputeCrc32(in slab);

        if (rawLen == 0)
        {
            WriteHeader(dst, FlagRaw, 0u, 0u);
            compressedBytes = CompressedHeaderBytes;
            return true;
        }

        ReadOnlySpan<byte> src = new ReadOnlySpan<byte>(slab.BasePtr, rawLen);
        Span<byte> payloadDst = dst.Slice(CompressedHeaderBytes);
        long lz4BoundLong = (long)rawLen + (rawLen / 255) + 32;

        if (lz4BoundLong <= payloadDst.Length)
        {
            int lz4Written = PackCompressionSystem.CompressLz4Block(src, payloadDst);
            if (lz4Written < rawLen)
            {
                WriteHeader(dst, FlagLz4, (uint)rawLen, crc);
                compressedBytes = CompressedHeaderBytes + lz4Written;
                return true;
            }
            src.CopyTo(payloadDst);
            WriteHeader(dst, FlagRaw, (uint)rawLen, crc);
            compressedBytes = CompressedHeaderBytes + rawLen;
            return true;
        }

        if (payloadDst.Length >= rawLen)
        {
            src.CopyTo(payloadDst);
            WriteHeader(dst, FlagRaw, (uint)rawLen, crc);
            compressedBytes = CompressedHeaderBytes + rawLen;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Zero-GC snapshot decoder with strict header, length, LZ4 structural dry-run, and CRC32 validation.
    /// Rejects corrupted/truncated packets cleanly without throwing exceptions.
    /// If expectedUncompressedBytes &gt; 0, verifies the snapshot's uncompressed size matches exactly.
    /// Note: LZ4 payloads are decompressed directly in-place into slab.BasePtr before verifying CRC32;
    /// if a structurally valid LZ4 payload fails CRC32, slab bytes will have been modified. For strictly
    /// atomic untrusted network restores that leave slab untouched on failure, use the scratchBuffer overload.
    /// </summary>
    public static bool RestoreCompressedSnapshot(
        ref SimStateSlab slab,
        ReadOnlySpan<byte> src,
        uint expectedUncompressedBytes = 0)
    {
        if (!TryParseHeader(in slab, src, expectedUncompressedBytes, out byte flags, out uint uncompressedBytes, out uint expectedCrc))
        {
            return false;
        }

        ReadOnlySpan<byte> payload = src.Slice(CompressedHeaderBytes);
        if (uncompressedBytes == 0)
        {
            if (flags != FlagRaw || !payload.IsEmpty || expectedCrc != 0u)
            {
                return false;
            }

            slab.Arena.Offset = 0;
            return true;
        }

        int rawLen = (int)uncompressedBytes;
        Span<byte> dst = new Span<byte>(slab.BasePtr, rawLen);

        if (flags == FlagRaw)
        {
            if (payload.Length != rawLen)
            {
                return false;
            }

            if (NetHash.Crc32(payload) != expectedCrc)
            {
                return false;
            }

            payload.CopyTo(dst);
            slab.Arena.Offset = uncompressedBytes;
            if (slab.Arena.Offset > slab.Arena.PeakOffset)
            {
                slab.Arena.PeakOffset = slab.Arena.Offset;
            }

            return true;
        }

        // Validate LZ4 stream structurally before writing any bytes into slab (0 exceptions, 0 GC)
        if (!ValidateLz4Block(payload, rawLen))
        {
            return false;
        }

        int written = PackCompressionSystem.DecompressLz4Block(payload, dst);
        if (written != rawLen)
        {
            return false;
        }

        if (NetHash.Crc32(dst) != expectedCrc)
        {
            return false;
        }

        slab.Arena.Offset = uncompressedBytes;
        if (slab.Arena.Offset > slab.Arena.PeakOffset)
        {
            slab.Arena.PeakOffset = slab.Arena.Offset;
        }

        return true;
    }

    /// <summary>
    /// Strictly atomic zero-GC snapshot decoder: decompresses into caller's scratchBuffer and validates CRC32
    /// before touching a single byte of slab.BasePtr.
    /// </summary>
    public static bool RestoreCompressedSnapshot(
        ref SimStateSlab slab,
        ReadOnlySpan<byte> src,
        Span<byte> scratchBuffer,
        uint expectedUncompressedBytes = 0)
    {
        if (!TryParseHeader(in slab, src, expectedUncompressedBytes, out byte flags, out uint uncompressedBytes, out uint expectedCrc))
        {
            return false;
        }

        ReadOnlySpan<byte> payload = src.Slice(CompressedHeaderBytes);
        if (uncompressedBytes == 0)
        {
            if (flags != FlagRaw || !payload.IsEmpty || expectedCrc != 0u)
            {
                return false;
            }

            slab.Arena.Offset = 0;
            return true;
        }

        int rawLen = (int)uncompressedBytes;
        if (scratchBuffer.Length < rawLen)
        {
            return false;
        }

        Span<byte> tmp = scratchBuffer.Slice(0, rawLen);
        if (flags == FlagRaw)
        {
            if (payload.Length != rawLen || NetHash.Crc32(payload) != expectedCrc)
            {
                return false;
            }

            payload.CopyTo(new Span<byte>(slab.BasePtr, rawLen));
        }
        else
        {
            if (!ValidateLz4Block(payload, rawLen))
            {
                return false;
            }

            int written = PackCompressionSystem.DecompressLz4Block(payload, tmp);
            if (written != rawLen || NetHash.Crc32(tmp) != expectedCrc)
            {
                return false;
            }

            tmp.CopyTo(new Span<byte>(slab.BasePtr, rawLen));
        }

        slab.Arena.Offset = uncompressedBytes;
        if (slab.Arena.Offset > slab.Arena.PeakOffset)
        {
            slab.Arena.PeakOffset = slab.Arena.Offset;
        }

        return true;
    }

    private static void WriteHeader(Span<byte> dst, byte flags, uint uncompressedBytes, uint crc32)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), SnapshotMagic);
        dst[4] = SnapshotVersion;
        dst[5] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), uncompressedBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(12, 4), crc32);
    }

    private static bool TryParseHeader(
        in SimStateSlab slab,
        ReadOnlySpan<byte> src,
        uint expectedUncompressedBytes,
        out byte flags,
        out uint uncompressedBytes,
        out uint expectedCrc)
    {
        flags = 0;
        uncompressedBytes = 0;
        expectedCrc = 0;

        if (!slab.IsValid || src.Length < CompressedHeaderBytes)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0, 4));
        byte version = src[4];
        flags = src[5];
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(6, 2));
        uncompressedBytes = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(8, 4));
        expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(12, 4));

        if (magic != SnapshotMagic || version != SnapshotVersion || reserved != 0)
        {
            return false;
        }

        if (flags != FlagRaw && flags != FlagLz4)
        {
            return false;
        }

        if (uncompressedBytes == 0 && flags != FlagRaw)
        {
            return false;
        }

        if (uncompressedBytes > slab.CapacityBytes || uncompressedBytes > int.MaxValue)
        {
            return false;
        }

        if (expectedUncompressedBytes > 0 && uncompressedBytes != expectedUncompressedBytes)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Zero-GC, zero-exception dry-run verifier matching PackCompressionSystem.DecompressLz4Block bounds rules.
    /// </summary>
    private static bool ValidateLz4Block(ReadOnlySpan<byte> src, int expectedDstLen)
    {
        int srcLen = src.Length;
        if (srcLen == 0)
        {
            return expectedDstLen == 0;
        }

        int ip = 0;
        int op = 0;
        while (ip < srcLen)
        {
            byte token = src[ip++];
            int litLen = token >> 4;
            if (litLen == 15)
            {
                while (true)
                {
                    if (ip >= srcLen)
                    {
                        return false;
                    }

                    byte b = src[ip++];
                    if (litLen > expectedDstLen - op - b)
                    {
                        return false;
                    }

                    litLen += b;
                    if (b != 255)
                    {
                        break;
                    }
                }
            }

            if (litLen > srcLen - ip || litLen > expectedDstLen - op)
            {
                return false;
            }

            ip += litLen;
            op += litLen;
            if (ip >= srcLen)
            {
                break;
            }

            if (2 > srcLen - ip)
            {
                return false;
            }

            int offset = src[ip] | (src[ip + 1] << 8);
            ip += 2;
            if (offset <= 0 || offset > op)
            {
                return false;
            }

            int matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                while (true)
                {
                    if (ip >= srcLen)
                    {
                        return false;
                    }

                    byte b = src[ip++];
                    if (matchLen > expectedDstLen - op - b)
                    {
                        return false;
                    }

                    matchLen += b;
                    if (b != 255)
                    {
                        break;
                    }
                }
            }

            if (matchLen > expectedDstLen - op)
            {
                return false;
            }

            op += matchLen;
        }

        return op == expectedDstLen;
    }
}

// =============================================================================
// 2. POWER-OF-2 ROLLBACK SNAPSHOT RING BUFFER
// =============================================================================

[StructLayout(LayoutKind.Sequential)]
public struct SimSnapshotSlotMeta
{
    public uint Tick;
    public uint UsedBytes;
    public uint Crc32;
    public byte Valid;
}

/// <summary>
/// Power-of-2 native ring buffer storing raw SimStateSlab snapshots for O(1) rollback/restore.
/// Can be backed by a LinearArena or standalone aligned native memory.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SimSnapshotRing
{
    public byte* Buffer;
    public SimSnapshotSlotMeta* Meta;
    public int Capacity;
    public int Mask;
    public nuint SlotBytes;
    private nuint _bufferAllocBytes;
    private nuint _metaAllocBytes;
    private byte _ownsMemory;

    public readonly bool IsValid => Buffer != null && Meta != null && Capacity > 0;

    internal static SimSnapshotRing CreateInternal(
        byte* buffer,
        SimSnapshotSlotMeta* meta,
        int capacity,
        nuint slotBytes,
        nuint bufferAllocBytes,
        nuint metaAllocBytes,
        byte ownsMemory)
        => new SimSnapshotRing
        {
            Buffer = buffer,
            Meta = meta,
            Capacity = capacity,
            Mask = capacity - 1,
            SlotBytes = slotBytes,
            _bufferAllocBytes = bufferAllocBytes,
            _metaAllocBytes = metaAllocBytes,
            _ownsMemory = ownsMemory,
        };

    internal void FreeStandalone()
    {
        if (_ownsMemory != 0)
        {
            if (Buffer != null)
            {
                NativeMemoryTracker.AlignedFree(Buffer, _bufferAllocBytes);
            }

            if (Meta != null)
            {
                NativeMemoryTracker.AlignedFree(Meta, _metaAllocBytes);
            }
        }
        Buffer = null;
        Meta = null;
        Capacity = 0;
        Mask = 0;
        SlotBytes = 0;
        _bufferAllocBytes = 0;
        _metaAllocBytes = 0;
        _ownsMemory = 0;
    }
}

/// <summary>
/// Zero-OOP, zero-GC snapshot ring buffer system for deterministic rollback.
/// </summary>
public static unsafe class SimSnapshotRingSystem
{
    private static int NextPowerOfTwo(int minCapacity, string paramName)
    {
        if (minCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "minCapacity must be positive.");
        }

        if (minCapacity > 0x4000_0000)
        {
            throw new OutOfMemoryException($"Requested ring capacity {minCapacity} exceeds power-of-2 limit.");
        }

        int cap = 1;
        while (cap < minCapacity)
        {
            cap <<= 1;
        }

        return cap;
    }

    /// <summary>
    /// Allocates a power-of-2 SimSnapshotRing in a LinearArena with atomic ArenaMarker rollback on OOM.
    /// </summary>
    public static SimSnapshotRing Create(ref LinearArena arena, int minCapacity, nuint slotBytes)
    {
        if (slotBytes == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slotBytes), "slotBytes must be positive.");
        }

        if (slotBytes > nuint.MaxValue - 63)
        {
            throw new OutOfMemoryException("SimSnapshotRing slotBytes overflow.");
        }

        int cap = NextPowerOfTwo(minCapacity, nameof(minCapacity));
        nuint stride = LinearArena.AlignUp(slotBytes, 64);
        UInt128 totalBuf = (UInt128)cap * stride;
        if (totalBuf > nuint.MaxValue)
        {
            throw new OutOfMemoryException("SimSnapshotRing buffer size overflow.");
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            byte* buf = (byte*)arena.AllocBytes((nuint)totalBuf, 64, zeroed: false);
            SimSnapshotSlotMeta* meta = arena.Alloc<SimSnapshotSlotMeta>(cap, 64);
            return SimSnapshotRing.CreateInternal(buf, meta, cap, stride, (nuint)totalBuf, (nuint)sizeof(SimSnapshotSlotMeta) * (nuint)cap, ownsMemory: 0);
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    /// <summary>
    /// Allocates a standalone SimSnapshotRing via NativeMemoryTracker (must call Dispose to avoid leaks).
    /// </summary>
    public static SimSnapshotRing CreateStandalone(int minCapacity, nuint slotBytes)
    {
        if (slotBytes == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slotBytes), "slotBytes must be positive.");
        }

        if (slotBytes > nuint.MaxValue - 63)
        {
            throw new OutOfMemoryException("SimSnapshotRing slotBytes overflow.");
        }

        int cap = NextPowerOfTwo(minCapacity, nameof(minCapacity));
        nuint stride = LinearArena.AlignUp(slotBytes, 64);
        UInt128 totalBuf = (UInt128)cap * stride;
        UInt128 totalMeta = (UInt128)cap * (nuint)sizeof(SimSnapshotSlotMeta);
        if (totalBuf > nuint.MaxValue || totalMeta > nuint.MaxValue)
        {
            throw new OutOfMemoryException("SimSnapshotRing standalone allocation size overflow.");
        }

        byte* buf = null;
        SimSnapshotSlotMeta* meta = null;
        try
        {
            buf = (byte*)NativeMemoryTracker.AlignedAlloc((nuint)totalBuf, 64);
            meta = (SimSnapshotSlotMeta*)NativeMemoryTracker.AlignedAllocZeroed((nuint)totalMeta, 64);
            return SimSnapshotRing.CreateInternal(buf, meta, cap, stride, (nuint)totalBuf, (nuint)totalMeta, ownsMemory: 1);
        }
        catch
        {
            if (meta != null)
            {
                NativeMemoryTracker.AlignedFree(meta, (nuint)totalMeta);
            }

            if (buf != null)
            {
                NativeMemoryTracker.AlignedFree(buf, (nuint)totalBuf);
            }

            throw;
        }
    }

    public static void Dispose(ref SimSnapshotRing ring) => ring.FreeStandalone();

    /// <summary>
    /// Saves the active prefix [0 .. slab.UsedBytes) of slab into the ring slot for tick (single Buffer.MemoryCopy).
    /// </summary>
    public static bool Save(ref SimSnapshotRing ring, uint tick, in SimStateSlab slab, bool computeCrc32 = true)
    {
        if (!ring.IsValid || !slab.IsValid || slab.UsedBytes > ring.SlotBytes || slab.UsedBytes > uint.MaxValue)
        {
            return false;
        }

        int slot = (int)(tick & (uint)ring.Mask);
        byte* dst = ring.Buffer + ((nuint)slot * ring.SlotBytes);
        if (slab.UsedBytes > 0)
        {
            Buffer.MemoryCopy(slab.BasePtr, dst, ring.SlotBytes, slab.UsedBytes);
        }

        uint crc = computeCrc32 ? SimStateSlabSystem.ComputeCrc32(in slab) : 0u;
        ring.Meta[slot] = new SimSnapshotSlotMeta
        {
            Tick = tick,
            UsedBytes = (uint)slab.UsedBytes,
            Crc32 = crc,
            Valid = 1,
        };
        return true;
    }

    /// <summary>
    /// Restores slab in-place from the saved snapshot for tick if still present in the ring.
    /// </summary>
    public static bool TryRestore(in SimSnapshotRing ring, uint tick, ref SimStateSlab slab)
    {
        if (!ring.IsValid || !slab.IsValid)
        {
            return false;
        }

        int slot = (int)(tick & (uint)ring.Mask);
        SimSnapshotSlotMeta meta = ring.Meta[slot];
        if (meta.Valid == 0 || meta.Tick != tick || meta.UsedBytes > slab.CapacityBytes || meta.UsedBytes > ring.SlotBytes)
        {
            return false;
        }

        byte* src = ring.Buffer + ((nuint)slot * ring.SlotBytes);
        if (meta.UsedBytes > 0)
        {
            Buffer.MemoryCopy(src, slab.BasePtr, slab.CapacityBytes, meta.UsedBytes);
        }

        slab.Arena.Offset = meta.UsedBytes;
        if (slab.Arena.Offset > slab.Arena.PeakOffset)
        {
            slab.Arena.PeakOffset = slab.Arena.Offset;
        }

        return true;
    }

    /// <summary>
    /// Queries metadata (UsedBytes and CRC32) for tick if still present in the ring.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetMeta(in SimSnapshotRing ring, uint tick, out uint usedBytes, out uint crc32)
    {
        if (ring.IsValid)
        {
            int slot = (int)(tick & (uint)ring.Mask);
            SimSnapshotSlotMeta meta = ring.Meta[slot];
            if (meta.Valid != 0 && meta.Tick == tick)
            {
                usedBytes = meta.UsedBytes;
                crc32 = meta.Crc32;
                return true;
            }
        }
        usedBytes = 0u;
        crc32 = 0u;
        return false;
    }

    public static void Clear(ref SimSnapshotRing ring)
    {
        if (!ring.IsValid)
        {
            return;
        }

        NativeMemory.Clear(ring.Meta, (nuint)sizeof(SimSnapshotSlotMeta) * (nuint)ring.Capacity);
    }
}

// =============================================================================
// 3. CLIENT-SIDE PREDICTION & RECONCILIATION RING BUFFER (BIG-WORLD STATE-SYNC)
// =============================================================================

[StructLayout(LayoutKind.Sequential)]
public struct SimPredictionEntry<TInput, TState>
    where TInput : unmanaged
    where TState : unmanaged
{
    public uint Tick;
    public TInput Input;
    public TState State;
    public byte Valid;
}

/// <summary>
/// Power-of-2 native ring buffer for deterministic client-side prediction &amp; server reconciliation
/// of local player/vehicle state without snapshotting the entire world.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SimPredictionBuffer<TInput, TState>
    where TInput : unmanaged
    where TState : unmanaged
{
    public SimPredictionEntry<TInput, TState>* Entries;
    public int Capacity;
    public int Mask;
    public uint LatestTick;
    public byte HasLatest;

    public readonly bool IsValid => Entries != null && Capacity > 0;
}

/// <summary>
/// Zero-OOP, zero-GC prediction recording and server reconciliation system using delegate* callbacks.
/// </summary>
public static unsafe class SimPredictionSystem
{
    public static SimPredictionBuffer<TInput, TState> Create<TInput, TState>(ref LinearArena arena, int minCapacity = 64)
        where TInput : unmanaged
        where TState : unmanaged
    {
        if (minCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minCapacity), "minCapacity must be positive.");
        }

        if (minCapacity > 0x4000_0000)
        {
            throw new OutOfMemoryException($"Prediction buffer capacity {minCapacity} exceeds power-of-2 limit.");
        }

        int cap = 1;
        while (cap < minCapacity)
        {
            cap <<= 1;
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            var entries = arena.Alloc<SimPredictionEntry<TInput, TState>>(cap, 64);
            return new SimPredictionBuffer<TInput, TState>
            {
                Entries = entries,
                Capacity = cap,
                Mask = cap - 1,
                LatestTick = 0u,
                HasLatest = 0,
            };
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Record<TInput, TState>(
        ref SimPredictionBuffer<TInput, TState> buf,
        uint tick,
        in TInput input,
        in TState stateAfterStep)
        where TInput : unmanaged
        where TState : unmanaged
    {
        if (!buf.IsValid)
        {
            return;
        }

        int slot = (int)(tick & (uint)buf.Mask);
        buf.Entries[slot] = new SimPredictionEntry<TInput, TState>
        {
            Tick = tick,
            Input = input,
            State = stateAfterStep,
            Valid = 1,
        };
        if (buf.HasLatest == 0 || SimClockSystem.IsTickAfter(tick, buf.LatestTick))
        {
            buf.LatestTick = tick;
            buf.HasLatest = 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGet<TInput, TState>(
        in SimPredictionBuffer<TInput, TState> buf,
        uint tick,
        out TInput input,
        out TState state)
        where TInput : unmanaged
        where TState : unmanaged
    {
        if (buf.IsValid)
        {
            int slot = (int)(tick & (uint)buf.Mask);
            ref SimPredictionEntry<TInput, TState> entry = ref buf.Entries[slot];
            if (entry.Valid != 0 && entry.Tick == tick)
            {
                input = entry.Input;
                state = entry.State;
                return true;
            }
        }
        input = default;
        state = default;
        return false;
    }

    /// <summary>
    /// Invalidates all buffered entries strictly older than minTick (wraparound-safe).
    /// </summary>
    public static void DiscardOlderThan<TInput, TState>(ref SimPredictionBuffer<TInput, TState> buf, uint minTick)
        where TInput : unmanaged
        where TState : unmanaged
    {
        if (!buf.IsValid)
        {
            return;
        }

        for (int i = 0; i < buf.Capacity; i++)
        {
            if (buf.Entries[i].Valid != 0 && SimClockSystem.TickDiff(buf.Entries[i].Tick, minTick) < 0)
            {
                buf.Entries[i].Valid = 0;
            }
        }
    }

    public static void Clear<TInput, TState>(ref SimPredictionBuffer<TInput, TState> buf)
        where TInput : unmanaged
        where TState : unmanaged
    {
        if (!buf.IsValid)
        {
            return;
        }

        NativeMemory.Clear(buf.Entries, (nuint)sizeof(SimPredictionEntry<TInput, TState>) * (nuint)buf.Capacity);
        buf.LatestTick = 0u;
        buf.HasLatest = 0;
    }

    /// <summary>
    /// Reconciles local predicted state against an authoritative server state at serverTick.
    /// - Fast path: if statesEqual(predictedAtServerTick, authoritativeState) is true, returns true with 0 re-simulations.
    /// - Mismatch path: rewinds to authoritativeState at serverTick and replays buffered inputs (serverTick + 1 .. currentClientTick).
    /// - Out-of-window / missing history: returns false and sets reconciledState = authoritativeState so caller can snap cleanly.
    /// </summary>
    public static bool Reconcile<TInput, TState>(
        ref SimPredictionBuffer<TInput, TState> buf,
        uint serverTick,
        in TState authoritativeState,
        uint currentClientTick,
        void* stepContext,
        delegate*<in TState, in TState, bool> statesEqual,
        delegate*<void*, ref TState, in TInput, uint, void> stepFn,
        out TState reconciledState,
        out int resimulatedTicks)
        where TInput : unmanaged
        where TState : unmanaged
    {
        return Reconcile(
            ref buf,
            serverTick,
            in authoritativeState,
            currentClientTick,
            stepContext,
            statesEqual,
            stepFn,
            out reconciledState,
            out resimulatedTicks,
            out _);
    }

    /// <summary>
    /// Reconciles local predicted state against an authoritative server state, also reporting whether a mismatch occurred.
    /// </summary>
    public static bool Reconcile<TInput, TState>(
        ref SimPredictionBuffer<TInput, TState> buf,
        uint serverTick,
        in TState authoritativeState,
        uint currentClientTick,
        void* stepContext,
        delegate*<in TState, in TState, bool> statesEqual,
        delegate*<void*, ref TState, in TInput, uint, void> stepFn,
        out TState reconciledState,
        out int resimulatedTicks,
        out bool hadMismatch)
        where TInput : unmanaged
        where TState : unmanaged
    {
        resimulatedTicks = 0;
        hadMismatch = false;
        reconciledState = authoritativeState;

        if (!buf.IsValid || statesEqual == null || stepFn == null)
        {
            return false;
        }

        int ahead = SimClockSystem.TickDiff(currentClientTick, serverTick);
        if (ahead < 0 || ahead >= buf.Capacity)
        {
            return false;
        }

        int srvSlot = (int)(serverTick & (uint)buf.Mask);
        ref SimPredictionEntry<TInput, TState> srvEntry = ref buf.Entries[srvSlot];
        if (srvEntry.Valid == 0 || srvEntry.Tick != serverTick)
        {
            return false;
        }

        // Fast path: predicted state matches server truth -> zero re-simulation!
        if (statesEqual(in srvEntry.State, in authoritativeState))
        {
            if (ahead == 0)
            {
                reconciledState = srvEntry.State;
                return true;
            }
            int curSlot = (int)(currentClientTick & (uint)buf.Mask);
            ref SimPredictionEntry<TInput, TState> curEntry = ref buf.Entries[curSlot];
            if (curEntry.Valid != 0 && curEntry.Tick == currentClientTick)
            {
                reconciledState = curEntry.State;
                return true;
            }
            return false;
        }

        // Validate full replay window (serverTick + 1 .. currentClientTick) BEFORE mutating any ring entry
        for (int i = 1; i <= ahead; i++)
        {
            uint t = unchecked(serverTick + (uint)i);
            int slot = (int)(t & (uint)buf.Mask);
            ref SimPredictionEntry<TInput, TState> entry = ref buf.Entries[slot];
            if (entry.Valid == 0 || entry.Tick != t)
            {
                reconciledState = authoritativeState;
                resimulatedTicks = 0;
                hadMismatch = false;
                return false;
            }
        }

        // Mismatch path: adopt authoritativeState at serverTick and replay (serverTick + 1 .. currentClientTick)
        hadMismatch = true;
        srvEntry.State = authoritativeState;
        TState state = authoritativeState;

        for (int i = 1; i <= ahead; i++)
        {
            uint t = unchecked(serverTick + (uint)i);
            int slot = (int)(t & (uint)buf.Mask);
            ref SimPredictionEntry<TInput, TState> entry = ref buf.Entries[slot];
            stepFn(stepContext, ref state, in entry.Input, t);
            entry.State = state;
            resimulatedTicks++;
        }

        reconciledState = state;
        return true;
    }
}

// =============================================================================
// 4. GGPO-STYLE HEADLESS DETERMINISM VERIFIER (SYNCTEST)
// =============================================================================

[StructLayout(LayoutKind.Sequential)]
public struct SimSyncTestResult
{
    public byte Passed;
    public int TicksExecuted;
    public int RollbacksExecuted;
    public uint FailingTick;
    public uint ExpectedCrc32;
    public uint ActualCrc32;

    public readonly bool IsPassed => Passed != 0;
}

/// <summary>
/// GGPO-style local determinism verifier: steps a simulation forward while saving snapshots into a
/// SimSnapshotRing, periodically rolls back rollbackDepth ticks, re-simulates with identical inputs,
/// and verifies bit-exact CRC32 parity on every re-simulated tick.
/// </summary>
public static unsafe class SimSyncTestSystem
{
    public static SimSyncTestResult Run<TInput>(
        ref SimStateSlab slab,
        ref SimSnapshotRing ring,
        void* simContext,
        delegate*<void*, uint, TInput> getInputFn,
        delegate*<void*, in TInput, uint, void> stepFn,
        int totalTicks,
        int rollbackDepth,
        int rollbackInterval = 1,
        uint startTick = 0u,
        LogState* log = null)
        where TInput : unmanaged
    {
        var result = new SimSyncTestResult();
        if (!slab.IsValid || !ring.IsValid || getInputFn == null || stepFn == null ||
            totalTicks <= 0 || rollbackDepth < 1 || rollbackInterval < 1 || ring.Capacity <= rollbackDepth)
        {
            if (log != null)
            {
                LogSystem.Error(log, $"[SimSyncTest] Invalid configuration (totalTicks={totalTicks}, rollbackDepth={rollbackDepth}, ringCap={ring.Capacity}).");
            }

            return result;
        }

        if (!SimSnapshotRingSystem.Save(ref ring, startTick, in slab, computeCrc32: true))
        {
            if (log != null)
            {
                LogSystem.Error(log, $"[SimSyncTest] Failed to save initial snapshot at tick {startTick} (slabUsed={slab.UsedBytes}, slotBytes={ring.SlotBytes}).");
            }

            return result;
        }

        for (int step = 1; step <= totalTicks; step++)
        {
            uint tick = unchecked(startTick + (uint)step);
            TInput input = getInputFn(simContext, tick);
            stepFn(simContext, in input, tick);

            if (!SimSnapshotRingSystem.Save(ref ring, tick, in slab, computeCrc32: true))
            {
                result.FailingTick = tick;
                if (log != null)
                {
                    LogSystem.Error(log, $"[SimSyncTest] Snapshot save failed at tick {tick} (slabUsed={slab.UsedBytes}, slotBytes={ring.SlotBytes}).");
                }

                return result;
            }

            result.TicksExecuted = step;

            if (step >= rollbackDepth && ((step - rollbackDepth) % rollbackInterval == 0))
            {
                uint rollbackTarget = unchecked(tick - (uint)rollbackDepth);
                if (!SimSnapshotRingSystem.TryRestore(in ring, rollbackTarget, ref slab))
                {
                    result.FailingTick = rollbackTarget;
                    if (log != null)
                    {
                        LogSystem.Error(log, $"[SimSyncTest] Failed to restore snapshot for rollback target tick {rollbackTarget}.");
                    }

                    return result;
                }

                for (int r = 1; r <= rollbackDepth; r++)
                {
                    uint rt = unchecked(rollbackTarget + (uint)r);
                    TInput rInput = getInputFn(simContext, rt);
                    stepFn(simContext, in rInput, rt);

                    if (!SimSnapshotRingSystem.TryGetMeta(in ring, rt, out _, out uint expectedCrc))
                    {
                        result.FailingTick = rt;
                        if (log != null)
                        {
                            LogSystem.Error(log, $"[SimSyncTest] Missing baseline metadata at re-simulated tick {rt}.");
                        }

                        return result;
                    }

                    uint actualCrc = SimStateSlabSystem.ComputeCrc32(in slab);
                    if (actualCrc != expectedCrc)
                    {
                        result.Passed = 0;
                        result.FailingTick = rt;
                        result.ExpectedCrc32 = expectedCrc;
                        result.ActualCrc32 = actualCrc;
                        if (log != null)
                        {
                            LogSystem.Error(log, $"[SimSyncTest] Determinism mismatch at tick {rt} (rollback {tick} -> {rollbackTarget}): expected CRC=0x{expectedCrc:X8}, actual CRC=0x{actualCrc:X8}");
                        }

                        return result;
                    }
                }

                result.RollbacksExecuted++;
            }
        }

        result.Passed = 1;
        return result;
    }
}
