# Agent Guide 02 — Deterministic Math, Handles & Data Conventions

## Coordinate System & Matrix Convention
- **Right-Handed, Y-Up**: `+X` Right, `+Y` Up, `-Z` Forward.
- **`Mat4`**: Column-major (`C0`, `C1`, `C2`, `C3` = 64 bytes), matching HLSL/Vulkan/D3D12/SDL3_gpu conventions.
- **Depth Range**: `[0, 1]` clip-space Z (required by `SDL3_gpu` across D3D12, Vulkan, and Metal).

## Deterministic Fixed-Point Math (`BringEngine.Core.Math`)
Use `Fix32` (Q16.16) / `Fix64` (Q32.32) / `FixVec2` / `FixVec3` / `FixQuat` for gameplay simulation logic that must be bit-identical across OSes and CPU architectures:
- Pure integer arithmetic (`+`, `-`, `*`, `/`, `Lerp`, `Sqrt`, `Sin`, `Cos`, `Atan2`) on both `Fix32` and `Fix64` (using `.NET 10` `Int128`/`UInt128` for overflow-safe Q32.32 precision and IEEE-754 integer `Fix64.FromFloat`/`FromDouble`).
- Zero platform `libm` calls.
- For distances beyond ~181 units where Q16.16 `LengthSq()` overflows, use **`FixVec2.LengthSq64()` / `DistanceSq64(a, b)`** and **`FixVec3.LengthSq64()` / `DistanceSq64(a, b)`** returning `Fix64`.
- Convert cheaply to float render types at the Simulation -> View boundary via `.ToFloat()`, `.ToVec3()`, `.ToQuat()`.

```csharp
Fix32 speed = Fix32.FromFloat(5.5f);
Fix32 dt = Fix32.FromRatio(1, 64); // exact in double, float, Fix32 (Raw=1024), Fix64
FixVec3 pos = FixVec3.Zero + FixVec3.UnitX * (speed * dt);
Vec3 renderPos = pos.ToVec3();
```

## Big-World Chunk Coordinates (`BigWorldCoords.cs`)
For large open worlds spanning kilometers without float jitter or Q16.16 overflow:
- **`WorldChunkCoord (int X, int Z)`**: Bijective `PackKey()` / `UnpackKey(ulong)` for `NativeHashMap<T>`, plus overflow-safe `ChebyshevDistance` and `ManhattanDistance`.
- **`WorldPosition (WorldChunkCoord Chunk, FixVec3 LocalPos)`**:
  - `Normalize(Fix32 chunkSize)` / `AddOffset(FixVec3 delta, Fix32 chunkSize)` fold `LocalPos.X`/`Z` into `[0, chunkSize)` via exact Euclidean floor division.
  - `DeltaTo(in other, chunkSize)` / `DeltaTo64(...)` compute deterministic displacements across chunk borders.
  - `ToRenderRelative(in cameraOrigin, chunkSize) -> Vec3` rebases positions relative to the camera in integer chunk math first so rendering kilometers from `(0, 0, 0)` has zero float jitter.
  - **`FloatingOriginTracker` & `FloatingOriginSystem`**: `Create(chunkSize, shiftThresholdChunks = 4)` (auto-anchors on first `TryUpdateOrigin`), `CreateAt(chunkSize, initialOrigin, shiftThresholdChunks = 4)` (pre-anchored), `TryUpdateOrigin(ref tracker, focusChunk, out Vec3 renderShift, log)`, `SnapOrigin(ref tracker, newOrigin)`, `ToRenderPosition(in tracker, in worldPos)`, and overflow-/NaN-/Inf-safe inverse `ToWorldPosition(in tracker, renderPos)`. Pair with `EngineWorldSystem.ShiftRenderOrigin` for atomic floating-origin render switching.
  - Supported directly by `NetWriter`/`NetReader` and zero-GC `LogSystem` interpolated handlers. See [`22-deterministic-ticks-and-world-sync.md`](22-deterministic-ticks-and-world-sync.md).

## Deterministic Float Math & PRNG
- `DetMath.Sin/Cos/Tan/Atan2` use deterministic minimax polynomials rather than OS-varying `MathF` trig.
- `DetRng` (Xoshiro128++) stores its 128-bit state explicitly inside your simulation/emitter data struct. **NEVER use `System.Random.Shared` in simulation code.**

## Generational Handles (`BringEngine.Core.Handles`)
All engine objects are referenced by 32-bit packed value handles (20-bit index + 12-bit generation):
- `EntityId`, `SceneId`, `BundleId`
- `MeshHandle`, `TextureHandle`, `MaterialHandle`, `ShaderHandle`, `FontHandle`, `GltfHandle`
- `AnimClipHandle`, `SkeletonHandle`, `TweenHandle`, `EmitterHandle`, `CameraHandle`, `SpriteHandle`, `TextHandle`
- Check `.IsValid` before dereferencing; `default` (`Raw == 0`) is always `Invalid`.
