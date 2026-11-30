# Agent Guide 22 — Deterministic Ticks, Prediction/Rollback & Big-World World Sync

> **Scope**: Game-side multiplayer architecture selection, concrete server/client wiring playbooks, edge-case hardening, and API reference for Bring Engine's Zero-OOP, Zero-GC deterministic simulation & world-sync primitives (`Fix64`, `WorldChunkCoord`/`WorldPosition`, `FloatingOriginTracker`/`FloatingOriginSystem`, `EngineWorldSystem.ShiftRenderOrigin`, `SimClock`, `TickInputLatch`, `SimStateSlab` + LZ4 snapshots, `SimSnapshotRing`, `SimSyncTestSystem`, `SimPredictionBuffer`, `SpatialChunkGrid`, `NetChunkStreamTracker`, `NetInputWireSystem`/`NetInputQueue`, and `NetReplicationSystem`).
> **Zero SDL3 / GPU / extra NuGet dependencies** — 100% headless-testable across `win-x64`, `linux-x64`, and `osx-arm64`.

---

## 1. Multiplayer Architecture Selection Guide (Decision Matrix)

Before writing any netcode or adding a transport NuGet, pick the multiplayer model that matches your game's world size, player count, latency budget, and security requirements:

| Architecture | Best For | Player Count / World Size | Latency Feel | Mid-Game Join & AoI | Anti-Cheat / Fog-of-War | Core Bring Engine Primitives + Game Transport |
|---|---|---|---|---|---|---|
| **1. Big-World Server-Authoritative Delta State-Sync + Local Prediction** | Open-world survival, co-op RPGs, MMOs, extraction shooters, crafting/building worlds | 2–200+ players; streaming multi-km worlds, thousands of entities | Instant local player via prediction + reconciliation; smooth interpolated remotes | **First-class**: stream only nearby chunks & AoI entities | **Strong**: server only replicates visible AoI entities | `WorldChunkCoord`/`WorldPosition`, `SimClockSystem`, `TickInputLatchSystem`, `SimPredictionBuffer`, `SpatialChunkGridSystem`, `NetChunkStreamSystem`, `NetInputWireSystem`/`NetInputQueue`, `NetReplicationSystem` + `LiteNetLib` / Steam SDR |
| **2. Server-Managed Input-Only Rollback / Re-Simulation** | Arena brawlers, sports, small-map shooters, deterministic physics arenas needing dedicated-server authority | 2–16 players; single arena fitting in a compact `SimStateSlab` (≤ few MB) | Instant local input; brief micro-rollbacks on late remote inputs | Snap-join via LZ4 `SimStateSlab` (`CompressSnapshot` / `RestoreCompressedSnapshot`) | Moderate (server validates inputs & hashes; all clients simulate whole arena) | `SimClockSystem`, `TickInputLatchSystem`, `SimStateSlabSystem`, `SimSnapshotRingSystem`, `SimSyncTestSystem`, `NetInputWireSystem` + `LiteNetLib` |
| **3. Input-Delay Lockstep** | RTS, grand strategy, factory/automation sims (10,000+ deterministic entities where state is too large to stream per tick) | 2–16 players; huge entity counts, low command rate | Fixed 50–120 ms command delay (ideal for mouse/order games) | Catch-up via LZ4 `SimStateSlab` transfer or fast-forward replay | Low (all clients simulate full map; verify parity with `ComputeCrc32`) | `SimClockSystem`, `SimStateSlabSystem`, `SimSyncTestSystem`, `NetWriter`/`NetReader` + `LiteNetLib` / `WebSocketSystem` |
| **4. P2P Rollback (`Backdash` / Steam SDR)** | Competitive 1v1 / 2v2 fighters, arcade action, twin-stick, local-feel online co-op with zero server bills | 2–4 players; compact `SimStateSlab` | Lowest possible latency (direct peer-to-peer / Steam relay) | Spectator/reconnect via LZ4 `SimStateSlab` | Peer hash check (`ComputeCrc32`) | `SimClockSystem`, `TickInputLatchSystem`, `SimStateSlabSystem`, `SimSnapshotRingSystem`, `SimSyncTestSystem` + `Backdash` / `Facepunch.Steamworks` |
| **5. Hybrid** | Open-world games with deterministic instanced arenas/dungeons, or lockstep games with periodic authoritative state resync | Hub: many players; Instance: 2–8 players | Best of both worlds per mode | AoI state-sync in hub; LZ4 slab snapshot in instances | Server-authoritative hub + verified instance hashes | Combine Pattern 1 (hub/overworld) and Pattern 2/4 (instanced combat) |

### Why Pure Input-Only Fails on Big Streaming Worlds
Never choose pure input-only lockstep/rollback for an open world or large streaming map:
1. **No Area-of-Interest (AoI) culling**: Every client must simulate every chunk and every entity in the entire world simultaneously just to stay in sync.
2. **Rollback memory & CPU blowup**: Keeping a ring of full-world snapshots and re-simulating hundreds of chunks on every late packet exhausts RAM and blows past frame budgets.
3. **Late-join / mid-game join stalls**: Replaying hours of input history or shipping a multi-hundred-MB full-world snapshot stalls joining players, whereas AoI state-sync only streams chunks inside `LoadRadiusChunks` and entities inside the local AoI.
4. **Anti-cheat & map-hack exposure**: Broadcasting every player's raw inputs lets a modified client reconstruct hidden inventories, fog-of-war, and distant players across the entire map. AoI delta state-sync never sends data outside a client's visibility radius.

### Engine vs. Game Responsibility Split
- **Core `BringEngine` owns (0 extra NuGet deps, 0 SDL/GPU deps)**: Deterministic math (`Fix32`, `Fix64`, `WorldChunkCoord`, `WorldPosition`), 64 Hz `SimClock`, `TickInputLatch`, `SimStateSlab` + LZ4 codec, `SimSnapshotRing`, `SimPredictionBuffer`, `SimSyncTestSystem`, `SpatialChunkGrid`, `NetChunkStreamTracker`, `NetInputWireSystem`/`NetInputQueue`, `NetReplicationSystem`, `NetWriter`/`NetReader`, `NetTransportVTable`, `LoopbackTransportSystem`, `HttpSystem`, and `WebSocketSystem`.
- **Your Game Project (`src/<YourGame>/`) owns**: Transport NuGet package (`LiteNetLib`, `Backdash`, or `Facepunch.Steamworks`) wrapped behind `NetTransportVTable`, game-specific packet opcodes & entity/input binary schemas, lobby/matchmaking/auth/anti-cheat rules, and the `--dedicated-server` headless entrypoint.

---

## 2. Step-by-Step Game Wiring Playbooks

### Playbook A — Input-Only Deterministic Multiplayer (Server-Managed / Rollback / Lockstep)

Use when the entire match state lives inside one fixed-address `SimStateSlab` (typically 64 KB – 8 MB):

1. **Allocate simulation state strictly inside `SimStateSlab`**:
   - Create `SimStateSlab slab = SimStateSlabSystem.Create(slabCapacityBytes)` and allocate every gameplay array (`GameSimState*`, positions, velocities, `DetRng`, timers) from `slab.Arena`. Because `slab.BasePtr` never moves, internal `T*` pointers remain valid across snapshot restores with zero pointer fixup.
   - Create `SimSnapshotRing ring = SimSnapshotRingSystem.Create(ref auxArena, minCapacity: 32, slotBytes: slab.UsedBytes)` (or `CreateStandalone` + `Dispose`).
2. **Server / Host Tick Loop**:
   - Poll `NetTransportVTable` for client input packets → decode with `NetInputWireSystem.ReadRedundantInputs` → store per-player in `NetInputQueue<MyInput>` via `Ingest` (compute live clock feedback via `GetLiveLeadErrorTicks`).
   - On each fixed 64 Hz tick `serverTick`: pop each player's input via `NetInputWireSystem.ConsumeForTick` (automatic `LastConsumedInput` fallback prevents slow peers from stalling the match in server-managed mode; in strict RTS lockstep, wait until all peers submit `turnTick`).
   - Step `GameSimSystems.StepFixed(world, in frameInputs, clock.FixedDtFix32, serverTick)`, save `SimSnapshotRingSystem.Save(ref ring, serverTick, in slab)`, and broadcast confirmed tick inputs + `serverTick` + periodic `SimStateSlabSystem.ComputeCrc32(in slab)` checksum.
   - For late-joiners / reconnects / desync recovery: call `SimStateSlabSystem.CompressSnapshot(in slab, dst, out int compBytes)` and send over `ReliableOrdered`.
3. **Client Frame Loop**:
   - Poll incoming confirmed inputs / server clock feedback (`SimClockSystem.OnServerClockFeedback`) / full snapshots (restore atomically via `SimStateSlabSystem.RestoreCompressedSnapshot(ref slab, pkt, scratchSpan, expectedBytes)`).
   - If a confirmed remote input differs from what was locally predicted at `t < currentTick`: call `SimSnapshotRingSystem.TryRestore(in ring, t - 1, ref slab)` and re-simulate ticks `t .. currentTick` with `suppressVisualEvents = true`, re-saving snapshots into `ring`.
   - Latch raw OS input with `TickInputLatchSystem.LatchFrame`, consume ticks with `SimClockSystem.ConsumeTicks`, predict locally, save snapshot, pack last 4–8 ticks via `WriteRedundantInputs`, and transmit over `Unreliable`.

### Playbook B — Big-World Server-Authoritative Delta State-Sync + Local Prediction

Use for open worlds, survival/crafting, co-op RPGs, and large maps with mid-game join (proven end-to-end in `DeterministicNetTests.TestEndToEndBigWorldClientServer`):

#### Server Tick Loop (64 Hz Fixed Tick, Headless Dedicated or Listen Server)
```csharp
// Per-client server state (allocated in Persistent arena):
//   NetInputQueue<PlayerInput> inputQueue
//   NetChunkStreamTracker      chunkTracker (e.g., loadRadius: 3, unloadRadius: 4)
//   NetClientBaseline          baseline
// Shared server state:
//   SpatialChunkGrid           spatialGrid
//   NetEntityReplicationTable  replTable

// 1. Poll incoming client packets (zero GC)
while (transport.TryPoll(out NetTransportEvent ev))
{
    if (ev.Kind != NetTransportEventKind.PacketReceived) continue;
    var r = NetReader.Create(ev.PayloadPtr, ev.PayloadLength);
    byte tag = r.ReadByte();
    if (tag == MsgClientInput)
    {
        uint ackTick = r.ReadUInt32();
        if (ackTick != 0u) NetReplicationSystem.AcknowledgeTick(ref client.Baseline, ackTick);
        if (NetInputWireSystem.ReadRedundantInputs<PlayerInput>(ref r, decSpan, &ReadInput, out uint ft, out int cnt))
            NetInputWireSystem.Ingest(ref client.InputQueue, ft, decSpan.Slice(0, cnt), serverTick, client.TargetLead, out _);
    }
    else if (tag == MsgReliableCommand) { /* validate & queue Buy/Craft/Interact/Chat */ }
}

// 2. Step authoritative simulation for serverTick
foreach (client)
{
    NetInputWireSystem.ConsumeForTick(ref client.InputQueue, serverTick, out PlayerInput inp, out _);
    StepAuthoritativePlayer(sim, client.PlayerEntity, in inp, clock.FixedDtFix32, serverTick);
}
StepAuthoritativeWorld(sim, clock.FixedDtFix32, serverTick);
// Whenever an entity moves or mutates fields:
//   SpatialChunkGridSystem.Upsert(ref spatialGrid, eid, pos.Chunk);
//   NetReplicationSystem.UpdateEntityChunk(ref replTable, eid, pos.Chunk);
//   NetReplicationSystem.MarkDirty(ref replTable, eid, dirtyFieldBits, serverTick);

// 3. Stream chunks & replicate AoI entity deltas per client
foreach (client)
{
    // 3a. Chunk streaming with hysteresis (ReliableOrdered + optional LZ4 chunk edit deltas)
    NetChunkStreamSystem.UpdateCenter(
        ref client.ChunkTracker, playerPos.Chunk,
        enterBuf, out int enterCount, leaveBuf, out int leaveCount, out _);
    if (enterCount > 0 || leaveCount > 0)
        SendChunkEnterLeaveReliable(transport, client.PeerId, enterBuf.Slice(0, enterCount), leaveBuf.Slice(0, leaveCount));

    // 3b. AoI query + delta planning (reliableSpawns: true when Spawns/Despawns go over ReliableOrdered!)
    SpatialChunkGridSystem.QueryRadius(in spatialGrid, playerPos.Chunk, aoiRadiusChunks, aoiBuf, out int aoiCount);
    NetReplicationSystem.PlanDeltaBatch(
        in replTable, ref client.Baseline, aoiBuf.Slice(0, aoiCount), serverTick,
        spBuf, out int spN, upBuf, out int upN, dsBuf, out int dsN,
        resendUnacked: true, reliableSpawns: true);

    float liveLeadErr = NetInputWireSystem.GetLiveLeadErrorTicks(in client.InputQueue, serverTick, client.TargetLead);

    // 3c. Write wire packet (strictly Despawns -> Spawns -> Updates!) and send on appropriate channel
    var w = NetWriter.Create(txBuf, txCapacity);
    w.WriteByte(MsgServerDelta);
    w.WriteFloat(liveLeadErr);
    NetReplicationSystem.WriteDeltaPacket(
        ref w, serverTick, client.LastAckedInputTick, in replTable,
        spBuf.Slice(0, spN), upBuf.Slice(0, upN), dsBuf.Slice(0, dsN),
        sim, &WriteEntitySpawn, &WriteEntityUpdate);

    NetDeliveryMode mode = (spN > 0 || dsN > 0) ? NetDeliveryMode.ReliableOrdered : NetDeliveryMode.UnreliableSequenced;
    transport.TrySend(client.PeerId, w.WrittenSpan(), mode);
}
```

#### Client Frame Loop (Prediction, Clock Dilation, Reconciliation & View Rebasing)
```csharp
// 1. Poll server packets (Despawns -> Spawns -> Updates)
while (transport.TryPoll(out NetTransportEvent ev))
{
    if (ev.Kind != NetTransportEventKind.PacketReceived) continue;
    var r = NetReader.Create(ev.PayloadPtr, ev.PayloadLength);
    byte tag = r.ReadByte();
    if (tag == MsgChunkStream) { /* generate procedural terrain from (WorldSeed, coord) + apply LZ4 edit deltas */ }
    else if (tag == MsgServerDelta)
    {
        float leadErr = r.ReadFloat();
        if (NetReplicationSystem.ReadDeltaPacket(
                ref r, out uint srvTick, out _, out _, out _, out _,
                cli, &OnClientSpawn, &OnClientUpdate, &OnClientDespawn))
        {
            if (cli->LastServerTick == 0u || SimClockSystem.IsTickAfter(srvTick, cli->LastServerTick))
            {
                cli->LastServerTick = srvTick;
                SimClockSystem.OnServerClockFeedback(ref clock, leadErr, srvTick, targetLead, out bool hardSnapped, log);
                if (hardSnapped)
                {
                    // Mandatory recovery: drop stale prediction history & snap to server truth
                    SimPredictionSystem.Clear(ref predBuf);
                    cli->PredictedState = cli->LastAuthState;
                    cli->VisualErrorOffset = Vec3.Zero;
                }
            }
        }
    }
}

// 2. Reconcile local player if a newer authoritative state arrived (fast path = 0 resims!)
if (cli->HasNewAuthState)
{
    WorldPosition prevVisualPos = cli->PredictedState.Pos;
    if (SimPredictionSystem.Reconcile(
            ref predBuf, cli->LastAuthTick, in cli->LastAuthState, clock.CurrentTick,
            simCtx, &PlayerStateEquals, &StepLocalPlayer,
            out PlayerState reconciled, out _, out bool hadMismatch))
    {
        cli->PredictedState = reconciled;
        if (hadMismatch)
            AccumulateVisualErrorSmoothing(ref cli->VisualErrorOffset, prevVisualPos, reconciled.Pos, chunkSize);
        SimPredictionSystem.DiscardOlderThan(ref predBuf, cli->LastAuthTick);
    }
    else
    {
        cli->PredictedState = cli->LastAuthState; // first spawn or out-of-window snap
        cli->VisualErrorOffset = Vec3.Zero;
    }
}

// 3. Latch OS input, step time-dilated 64 Hz ticks, record prediction & send redundant UDP inputs
TickInputLatchSystem.LatchFrame(ref inputLatch, in rawFrameInput);
int ticks = SimClockSystem.ConsumeTicks(ref clock, frameDtSec);
for (int i = 0; i < ticks; i++)
{
    uint tick = SimClockSystem.GetSubstepTick(clock.CurrentTick, ticks, i);
    InputState tickInput = TickInputLatchSystem.ConsumeTick(ref inputLatch, in rawFrameInput);
    PlayerInput netIn = PackLevelTriggeredInput(in tickInput); // ButtonsDown bitmask + quantized axes

    cli->PrevPredictedState = cli->PredictedState;
    StepLocalPlayer(simCtx, ref cli->PredictedState, in netIn, tick);
    SimPredictionSystem.Record(ref predBuf, tick, in netIn, in cli->PredictedState);
    SendRedundantInputsUnreliable(transport, tick, cli->LastServerTick, in netIn, redunRing);
}

// 4. View Sync: floating-origin render switching + interpolate at clock.InterpAlpha + decay visual error!
DecayVisualError(ref cli->VisualErrorOffset, frameDtSec);
WorldPosition focusPos = InterpolateWorldPos(in cli->PrevPredictedState.Pos, in cli->PredictedState.Pos, clock.InterpAlpha);
if (FloatingOriginSystem.TryUpdateOrigin(ref cli->OriginTracker, focusPos.Chunk, out Vec3 renderShift, log))
    EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, renderShift, ref alloc.Scratch);
Vec3 renderPos = FloatingOriginSystem.ToRenderPosition(in cli->OriginTracker, in entityPos); // zero float jitter at 10,000+ km!
// Inverse (e.g., mouse ray-pick hit back to canonical chunk coordinates):
WorldPosition pickedWorld = FloatingOriginSystem.ToWorldPosition(in cli->OriginTracker, hitRenderPos);
```

---

## 3. Production Edge-Case Handling Checklist

Every real-world multiplayer game built on Bring Engine should verify these 7 edge cases:

1. **Level-Triggered Per-Tick Inputs + Separate Reliable Discrete Commands**:
   - Keep per-tick `TInput` structs tiny and **level-triggered** (`ButtonsDown` bitmask, quantized move/aim integers). Derive rising/falling edges (`JustPressed`, `JustReleased`) *inside* deterministic `StepFixed` by comparing against `PrevButtonsDown` stored in simulation state — never send transient edge flags over unreliable UDP, because a dropped tick would drop the press or double-fire on repeat fallback.
   - Send rare discrete actions (`BuyItem`, `CraftRecipe`, `Equip`, `Chat`, `Interact`) with a monotonic sequence ID over `ReliableOrdered` rather than bloating every 64 Hz input packet.
2. **Hybrid Channel Split (`reliableSpawns: true`) vs. Pure Unreliable UDP (`reliableSpawns: false`)**:
   - **Recommended Hybrid (`reliableSpawns: true`)**: Send packets containing `Despawns` or `Spawns` (plus chunk streams and discrete commands) over `ReliableOrdered`, and send redundant client inputs + pure entity `Updates` over `Unreliable` / `UnreliableSequenced`. `PlanDeltaBatch(..., reliableSpawns: true)` immediately marks newly spawned entities `SpawnAcked = 1` so unchanged entities generate **zero** redundant update spam while waiting for RTT acks.
   - **Pure Unreliable UDP (`reliableSpawns: false`, default)**: Safe when every entity packet travels on an unreliable channel. While `k.SpawnAcked == 0`, `PlanDeltaBatch` retries the entity in `outSpawns` and **never** emits `outUpdates` before a tick carrying a Spawn is acknowledged. If the entity mutates between spawn tick 1 and retry tick 2 and tick 1's ack arrives late, `AcknowledgeTick` conservatively sets `LastAckedStateTick` to the earliest unacked spawn's state tick so tick 3 automatically emits a catch-up `Update`!
3. **Wire Packet Order (`Despawns -> Spawns -> Updates`) & Generational Safety**:
   - `WriteDeltaPacket` and `ReadDeltaPacket` strictly encode and dispatch **`Despawns -> Spawns -> Updates`**. Same-tick generational slot reuse (`EntityId(5:g1)` destroyed and `EntityId(5:g2)` created in the same server tick) therefore always calls `onDespawn(5:g1)` **before** `onSpawn(5:g2)` and frees client entity slots before spawning replacements.
   - Client entity tables should still store the full `EntityId` (index + generation) and verify `storedId == eid` on `onDespawn` and `onUpdate` to ignore stale out-of-order unreliable updates.
4. **Clock Drift, Silent Stalls, `hardSnapped` Recovery & Slow CPUs**:
   - Smooth time dilation (`ClockScale` in `[0.97, 1.03]`) absorbs ±2% crystal clock drift invisibly while `StepFixed` ALWAYS steps constant `FixedDtFix32` / `FixedDtFix64`.
   - Use `NetInputWireSystem.GetLiveLeadErrorTicks(in queue, serverTick, targetLead)` when transmitting clock feedback so silent/stalled clients still receive live negative lead error even on ticks with no incoming input packet.
   - `NetInputWireSystem.Ingest` protects `HighestReceivedTick` against far-future packet poisoning, only counts genuinely unseen late ticks in `DroppedOldCount` (zero inflation from normal redundant history), and automatically re-anchors `HighestReceivedTick` (and clears stale pre-snap future slots) if a client hard-snaps backwards (`> BackSnapReanchorThresholdTicks`).
   - Whenever `SimClockSystem.OnServerClockFeedback` sets `hardSnapped == true` (e.g., after an OS sleep / Alt-Tab hitch), immediately call `SimPredictionSystem.Clear(ref predBuf)`, snap local predicted state to authoritative server state, and zero any visual error offset.
   - **Slow CPUs never stall peers** in server-managed modes: `SimClockSystem.ConsumeTicks` caps work to `MaxTicksPerFrame` (default 4) to prevent spiral-of-death, and the server's `NetInputQueue` repeats `LastConsumedInput` instead of blocking the authoritative tick.
5. **Mid-Game Join & Procedural Chunk Streaming**:
   - Generate deterministic base terrain/foliage on both server and client from `(WorldSeed, WorldChunkCoord)` using `DetRng` → **0 bytes on the wire** for unmodified terrain.
   - Transmit only LZ4-compressed **chunk edit deltas** (placed structures, mined voxels, container states) whenever `NetChunkStreamSystem.UpdateCenter` emits a chunk in `outEnter`. Keep `UnloadRadiusChunks > LoadRadiusChunks` (hysteresis) to eliminate border thrashing, and size `outEnter`/`outLeave` spans to throttle streaming bandwidth cleanly (`overflowed != 0` automatically resumes remaining chunks on subsequent ticks).
6. **Rollback-Safe `SimEvent`s, View Interpolation, Error Decay & Camera-Relative Rebasing**:
   - **Audio / VFX during reconciliation or rollback**: Never blindly fire `AudioSystem.PlayOneShot` or `ParticleSystem.Burst` inside re-simulated ticks! Either emit combat confirmations (hit markers, kills, loot) only from verified/authoritative ticks, or deduplicate local predicted events (footsteps, muzzle flash) by `(tick, eventKind, entityId)` so re-simulating tick `T` never double-plays sounds.
   - **Remote entity smoothing**: Render remote entities with a small interpolation delay (e.g., 2 server ticks / `100 ms` buffer) and interpolate `PrevState -> CurState` using `clock.InterpAlpha`.
   - **Visual reconciliation smoothing**: When `SimPredictionSystem.Reconcile` reports `hadMismatch == true` with a small position correction (e.g., `< 3 m`), add the delta to `VisualErrorOffset` and decay it exponentially (`offset *= exp(-12 * dt)`) in `View/` so the simulation snaps immediately to truth while the rendered mesh/camera glides smoothly. Snap immediately on large teleports or `hardSnapped`.
   - **Floating-origin render switching & rebasing**: Pair `FloatingOriginTracker`/`FloatingOriginSystem` with `EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, renderShift, ref alloc.Scratch)` so all 32-bit GPU floats (transforms, world cameras, particles, `Rig2D` inertia/IK, active root/camera tweens, and `SceneLighting` shadow center + active point lights) stay near `(0, 0, 0)` with full 24-bit precision and zero vertex/shadow jitter kilometers from origin, while HUD UI (bit 31) and `ProfilerOverlay` (bit 30) stay untouched. Use `FloatingOriginSystem.ToRenderPosition` / `ToWorldPosition` (or `WorldPosition.ToRenderRelative`) when converting between canonical simulation coordinates and render coordinates.
7. **Mandatory Headless CI Verification**:
   - Wire a `--synctest` / headless CI test calling `SimSyncTestSystem.Run` across `uint.MaxValue` tick wraparound to prove 0 cross-tick state leaks and 0 GC bytes.
   - Wire an end-to-end client-server test over `LoopbackTransportSystem` with latency, jitter, 5–10% packet loss, ±2% clock drift, and mid-game join asserting `GC.GetAllocatedBytesForCurrentThread() == 0` and `NativeMemoryTracker.LiveBytes == 0`.

---

## 4. High-Range Deterministic Math & Big-World Coordinates (`BringEngine.Core.Math`)

- **Full Pure-Integer `Fix64` (Q32.32 `long`)**:
  - `FromFloat`, `FromDouble` (pure IEEE-754 integer bit decoding — zero `libm` calls, NaN → `Zero`, ±Inf/overflow saturates), `FromRatio`, `ToFloat`, `ToDouble`, `ToIntFloor`, `ToIntRound`, `ToFix32`.
  - Saturating `Int128`/`UInt128` operators: `*`, `/`, `Lerp`, exact `Sqrt`, Q60 `Sin`, `Cos`, `Atan2` (error `< 1e-7`, safe on `0`, `MinValue`, `MaxValue`, and divide-by-zero).
- **Overflow-Safe Squared Distances**:
  - `FixVec2.LengthSq64()`, `FixVec2.DistanceSq64(a, b)`, `FixVec3.LengthSq64()`, `FixVec3.DistanceSq64(a, b)` return `Fix64` using `Int128` intermediates — never overflow at `> 181` units like Q16.16 `LengthSq()` does.
- **Chunk-Relative World Coordinates (`BigWorldCoords.cs`)**:
  - `WorldChunkCoord (int X, int Z)`: bijective `PackKey()` / `UnpackKey(ulong)` for collision-free `NativeHashMap<T>` keying, overflow-safe `ChebyshevDistance` & `ManhattanDistance`.
  - `WorldPosition (WorldChunkCoord Chunk, FixVec3 LocalPos)`:
    - `Normalize(Fix32 chunkSize)` / `Normalized(chunkSize)`: exact Euclidean floor division folding `LocalPos.X` and `LocalPos.Z` into `[0, chunkSize)` while preserving `LocalPos.Y` and saturating `Chunk.X`/`Chunk.Z` in `long` to `[int.MinValue, int.MaxValue]`.
    - `AddOffset(FixVec3 delta, Fix32 chunkSize)`: 64-bit pre-normalization sum with chunk saturation (immune to Q16.16 and `int` chunk-index overflow).
    - `DeltaTo(in WorldPosition other, Fix32 chunkSize)` → `FixVec3`, and `DeltaTo64(..., out Fix64 dx, out Fix64 dy, out Fix64 dz)`.
    - `ToRenderRelative(in WorldPosition cameraOrigin, Fix32 chunkSize) -> Vec3`: subtracts integer chunk deltas before converting to float, eliminating float jitter kilometers from `(0, 0, 0)`.
  - First-class `NetWriter`/`NetReader` helpers (`WriteWorldChunkCoord`, `ReadWorldChunkCoord`, `WriteWorldPosition`, `ReadWorldPosition`) and zero-GC `LogSystem` interpolated formatting (`$"Chunk={chunk} Pos={pos}"`).
- **Floating-Origin Render Switching (`FloatingOriginTracker` / `FloatingOriginSystem` + `EngineWorldSystem.ShiftRenderOrigin`)**:
  - `FloatingOriginSystem.Create(chunkSize, shiftThresholdChunks = 4)` starts uninitialized (`Initialized == 0`) so the first `TryUpdateOrigin` silently anchors to the player's initial spawn chunk without a spurious shift; `CreateAt(chunkSize, initialOrigin, shiftThresholdChunks = 4)` starts pre-anchored (`Initialized == 1`) when render objects are already placed relative to `initialOrigin` (including `Chunk(0, 0)`).
  - `TryUpdateOrigin(ref tracker, focusChunk, out Vec3 renderShift, LogState* log = null)`: triggers when `ChebyshevDistance(focusChunk, OriginChunk) >= ShiftThresholdChunks`, computing `renderShift = (oldOrigin - focusChunk) * ChunkSize` in exact `double`, incrementing `ShiftCount`, and logging `[INFO]` when `log != null` (0 GC).
  - `SnapOrigin(ref tracker, newOrigin)`: re-anchors immediately for teleports or scene reloads without incrementing `ShiftCount`.
  - `ToRenderPosition(in tracker, in worldPos) -> Vec3` and overflow-/NaN-/Inf-safe inverse `ToWorldPosition(in tracker, Vec3 renderPos) -> WorldPosition` (ideal for ray-picking).
  - `EngineWorldSystem.ShiftRenderOrigin(ref world, [ref lighting,] renderShift, ref tempArena, worldLayerMask = DefaultWorldLayerMask)`: atomically shifts world-space `Transforms` (roots + cached child `WorldPosition`/`WorldMatrix.C3`, preserving parent-relative child `LocalPosition`), world `Cameras` (`Position`, `LookTarget`, `ShakenPosition` + cached matrices/frustum; also classifies `TargetEntity` for `FollowTarget`/`OrbitTarget`/`LookAtTarget`), `Particles` (emitters `Position`/`PrevPosition` + live particles for both `WorldSpace == 1` and `WorldSpace == 0` with zero double-shift, including disabled emitters with fading particles), `Rig2D` (`PrevEntityPos` + `WorldPositionTarget` overrides for zero spring impulse), active/delayed/chained root `TransformPosition` & world `CameraPosition` `Tweens`, and `SceneLighting` (`ShadowCenter` + active point lights where `W > 0f`). Strictly excludes UI HUD (bit 31) and `ProfilerOverlay` (bit 30) via `DefaultWorldLayerMask = 0x3FFF_FFFFu`, with 0 GC and atomic `ArenaMarker` rollback on `tempArena`.
- **Floating-Origin Game-Usage Operational Rules**:
  1. **Per-frame call order (zero double-shift / zero 1-frame pop)**: Always run `FloatingOriginSystem.TryUpdateOrigin` + `EngineWorldSystem.ShiftRenderOrigin` **before** overwriting dynamically sim-driven entities from `FloatingOriginSystem.ToRenderPosition(in tracker, in simPos)` for that frame. Static props, cameras, particles, rigs, and active tweens shift atomically first; dynamically driven entities are then written relative to the new `OriginChunk`.
  2. **Large teleports, fast-travel & scene reloads**: Call `FloatingOriginSystem.SnapOrigin(ref tracker, destChunk)`, clear transient particle/ribbon trails, and rebuild render transforms from `ToRenderPosition` instead of passing a huge multi-km `renderShift` into `ShiftRenderOrigin` (32-bit `float` loses sub-meter precision past ~16 km, and stale trails should not drag across the map).
  3. **Strict `View/`-only boundary (zero determinism risk)**: Keep `FloatingOriginTracker` strictly in `View/`. Never feed `OriginChunk` or `renderShift` back into deterministic `Simulation/` state or network wire packets — always simulate and transmit canonical `WorldPosition`.
  4. **Game-owned view caches & fixed-origin 3D studio/preview layers**: Whenever `TryUpdateOrigin` returns `true`, shift or recompute custom world-space caches held outside `EngineWorld` (world-space `PtrVec3` tweens, custom trails, cached ray-pick hits, 3D audio positions). If the game renders a fixed-origin 3D diorama, character studio, or 3D UI layer (e.g., bit `28`), exclude that bit via a custom `worldLayerMask` (`EngineWorldSystem.DefaultWorldLayerMask & ~(1u << 28)`).

---

## 5. Fixed-Tick Clock, Network Time Dilation & Input Edge Latch (`BringEngine.Simulation.Deterministic`)

### A. `SimClock` & `SimClockSystem`
- Default `TickRate = 64` Hz (`1/64 = 0.015625` is **exact** in `double`, `float`, `Fix32` `Raw = 1024`, and `Fix64` `Raw = 67108864`). Supports `1..1000` Hz.
- `ConsumeTicks(ref SimClock clock, double frameDtSec) -> int`:
  - Clamps OS hitches to `MaxFrameDtSec` (default `0.1s`), advances `Accumulator += clampedDt * ClockScale`, steps `0..MaxTicksPerFrame` (default `4`), drops excess whole ticks to prevent spiral-of-death (`DroppedTicksCount`), and sets `InterpAlpha` in `[0, 1)`.
  - **Simulation rule**: `StepFixed` ALWAYS uses constant `clock.FixedDtFix32` / `clock.FixedDtFix64`. `ClockScale` only dilates how fast real time feeds the accumulator.
- **Smooth Time Dilation & Hard Snap**:
  - Sign convention: `leadErrorTicks = actualClientLeadTicks - targetLeadTicks`.
    - `leadErrorTicks > 0` (client too far ahead) → slows down (`ClockScale < 1.0`).
    - `leadErrorTicks < 0` (client behind target lead) → speeds up (`ClockScale > 1.0`).
  - `OnServerClockFeedback(ref clock, leadErrorTicks, serverTick, targetLeadTicks, out bool hardSnapped, LogState* log = null)`:
    - Safely no-ops on uninitialized (`FixedDtSec <= 0`) clocks or non-finite inputs.
    - EMA smoothing (`EmaAlpha = 0.15`), deadband (`±0.5` ticks → `ClockScale = 1.0`), proportional smooth scale clamped to `[0.97, 1.03]`.
    - When `|leadErrorTicks| > HardSnapThresholdTicks` (default `20` ticks, e.g. Alt-Tab stall): hard-snaps `CurrentTick`, resets `Accumulator = 0`, `ClockScale = 1.0`, increments `HardSnapCount`, and logs `[WARN]` via `LogSystem` when `log != null`.
  - `ComputeTargetLeadTicks(rttMs, jitterMs, tickRate, minMarginTicks = 1.5f) -> float`.
  - Wraparound-safe 32-bit tick math: `TickDiff(a, b)`, `IsTickAfter(a, b)`, `IsTickAfterOrEqual(a, b)`, `GetSubstepTick(endTick, ticksThisFrame, stepIndex)`.

### B. `TickInputLatch` & `TickInputLatchSystem`
```csharp
// Once per render/logic frame before stepping ticks:
TickInputLatchSystem.LatchFrame(ref latch, in frameInput);

int ticks = SimClockSystem.ConsumeTicks(ref clock, frameDtSec);
for (int i = 0; i < ticks; i++)
{
    uint tick = SimClockSystem.GetSubstepTick(clock.CurrentTick, ticks, i);
    InputState tickInput = TickInputLatchSystem.ConsumeTick(ref latch, in frameInput);
    GameSimSystems.StepFixed(sim, in tickInput, clock.FixedDtFix32, tick);
}
```
Preserves transient keyboard, mouse button, 4-gamepad button press+release pairs, mouse deltas/wheel, UTF-8 text input (rune-boundary safe on truncation), and window focus-lost/gained edges across 0-tick and multi-tick frames with **0 GC**.

---

## 6. Snapshot Slab, Rollback Ring, Prediction Buffer & SyncTest (`BringEngine.Simulation.Deterministic`)

### A. `SimStateSlab` & `SimSnapshotRing`
- `SimStateSlabSystem.Create(capacityBytes)` allocates a fixed-address `LinearArena`. Because `BasePtr` never moves, internal `T*` pointers stored inside the slab remain valid across `Buffer.MemoryCopy` restores with zero pointer fixup.
- `ComputeCrc32(in slab)` computes deterministic IEEE 802.3 CRC32 over `[0 .. UsedBytes)`.
- **Zero-GC LZ4 Snapshot Codec**:
  - `CompressSnapshot(in slab, dst, out compressedBytes)` writes a 16-byte validated `BSNP` header (magic, version, Raw/LZ4 flag, uncompressed length, CRC32) + LZ4 block (with automatic raw fallback for incompressible slabs). Use `GetMaxCompressedSize(slab.UsedBytes)` to size `dst`.
  - `RestoreCompressedSnapshot(ref slab, src, scratchBuffer, expectedUncompressedBytes)` is **strictly atomic** (validates header, rejects zero-length `FlagLz4`, dry-run validates LZ4 bounds, decompresses into `scratchBuffer`, and verifies CRC32 before touching `slab.BasePtr` — always use this overload for untrusted network snapshots). The 3-arg overload without `scratchBuffer` decompresses LZ4 payloads directly in-place into `slab.BasePtr`.
- `SimSnapshotRingSystem.Create(ref arena, minCapacity, slotBytes)` (or `CreateStandalone` + `Dispose`) provides an O(1) power-of-2 rollback ring (`Save`, `TryRestore`, `TryGetMeta`, `Clear`) with atomic `ArenaMarker` rollback on OOM.

### B. Local Client Prediction Reconciliation (`SimPredictionBuffer<TInput, TState>`)
For Big-World State-Sync, reconcile **only** the local player/vehicle state rather than snapshotting the entire world. `SimPredictionSystem.Reconcile` validates the entire replay window `(serverTick + 1 .. currentClientTick)` **atomically** before mutating any ring entry (leaving the ring untouched and returning `false` with `reconciledState = authoritativeState`, `resimulatedTicks = 0`, `hadMismatch = false` if any mid-window slot is missing):
```csharp
// On each client tick:
StepLocalPlayer(ctx, ref playerState, in input, tick);
SimPredictionSystem.Record(ref predBuf, tick, in input, in playerState);

// When authoritative server state arrives for serverTick:
if (SimPredictionSystem.Reconcile(
        ref predBuf, serverTick, in authState, clock.CurrentTick,
        ctx, &PlayerStateEquals, &StepLocalPlayer,
        out PlayerState reconciled, out int resimulatedTicks, out bool hadMismatch))
{
    playerState = reconciled; // fast path = 0 resims when prediction matched!
}
else
{
    playerState = authState; // first spawn or out-of-window / incomplete-history snap
}
```

### C. GGPO-Style Determinism Verifier (`SimSyncTestSystem`)
Run in headless CI tests to guarantee zero cross-tick state leaks or floating-point divergence:
```csharp
SimSyncTestResult res = SimSyncTestSystem.Run<MyInput>(
    ref slab, ref ring, simCtx, &GetInput, &StepSim,
    totalTicks: 300, rollbackDepth: 8, rollbackInterval: 2, log: log);
// Checks bit-exact CRC32 on every re-simulated tick and pinpoints exact FailingTick on divergence.
```

---

## 7. Big-World AoI Grid, Chunk Streaming, Input Wire & Delta Replication (`BringEngine.Networking`)

All containers in `NetWorldSync.cs` are arena-backed (`LinearArena`) with atomic `ArenaMarker` rollback on OOM, 0 GC in hot paths, and strict bounds/overflow validation on untrusted network bytes:

1. **`SpatialChunkGrid` & `SpatialChunkGridSystem`**:
   - O(1) `Upsert(EntityId, WorldChunkCoord)` / `Remove(EntityId)` (generational-handle safe) / `TryGetEntityChunk`.
   - Zero-GC `QueryChunk` and `QueryRadius(center, radiusChunks, results, out count)` (automatically switches from `O(R^2)` lookup to `O(ActiveBuckets)` scan on huge radii).
2. **`NetChunkStreamTracker` & `NetChunkStreamSystem`**:
   - Per-client chunk subscription table with `LoadRadiusChunks` / `UnloadRadiusChunks >= LoadRadiusChunks` hysteresis (zero boundary thrashing).
   - `UpdateCenter(ref tracker, center, outEnter, out enterCount, outLeave, out leaveCount, out overflowed)` processes leaves before enters (clean teleports) and supports bandwidth-throttled streaming (when `outEnter`/`outLeave` caps out, `NeedsSync` automatically resumes pending chunks on the next call).
3. **`NetInputQueue<TInput>` & `NetInputWireSystem`**:
   - `WriteRedundantInputs` / `ReadRedundantInputs`: encodes `1..32` consecutive ticks over `NetWriter`/`NetReader` using a compact repeat bitmask (identical held inputs cost **0 payload bytes**, only 1 bit).
   - `NetInputQueue<TInput>`: server-side power-of-2 ring buffer:
     - `Ingest` computes `leadErrorTicks`, guards `HighestReceivedTick` against far-future poisoning, re-anchors on backwards client hard-snaps (`> BackSnapReanchorThresholdTicks`) while clearing stale pre-snap future slots, and only increments `DroppedOldCount` on genuinely unseen late ticks.
     - `GetLiveLeadErrorTicks(in queue, currentServerTick, targetLeadTicks)` computes live clock error on ticks where no input packet arrived.
     - `ConsumeForTick` automatically repeats `LastConsumedInput` on late/dropped packets so laggy clients never stall the server.
4. **`NetEntityReplicationTable` + `NetClientBaseline` + `NetReplicationSystem`**:
   - Server tracks registered entities (`RegisterEntity`, `UnregisterEntity`, `MarkDirty`, `UpdateEntityChunk`) with single-tick `DirtyFieldMask` and post-spawn `CumulativeMask` (starts at `0u`, only ORing post-spawn `MarkDirty` bits; `PendingMask` OR-preserves unacked bits across ticks).
   - Per-client `NetClientBaseline` tracks `SpawnAcked`, earliest/latest spawn state ticks, and a 32-tick `SentHistoryMask` per entity so `AcknowledgeTick(ref baseline, ackTick)` never falsely acks dropped or bandwidth-capped spawns/updates over unreliable UDP (`cumulative: true` also supported for reliable ordered streams).
   - `PlanDeltaBatch(..., resendUnacked: true, reliableSpawns: false/true)` emits zero-GC **Despawns**, **Spawns** (retrying unacked unreliable spawns in `outSpawns`, never `outUpdates`), and **Updates** (zero pre-ack spam when `reliableSpawns: true`).
   - `WriteDeltaPacket` / `ReadDeltaPacket` serialize and dispatch strictly in **`Despawns -> Spawns -> Updates`** wire order, length-framing every spawn/update payload with a 16-bit LE byte count and decoding through strictly bounded sub-`NetReader`s (`delegate*` callbacks, zero exceptions, DoS-safe count caps).
