# Agent Guide 09 — SoA Particle System v2, Compound `.vfx.json` & Custom HLSL Shaders

## 1. High-Performance SoA Particles (`ParticleTable` + `ParticleSystem`)
Namespaces: `BringEngine.Simulation.Particles` ([`ParticleTable.cs`](../../src/BringEngine/Simulation/Particles/ParticleTable.cs), [`ParticleCurves.cs`](../../src/BringEngine/Simulation/Particles/ParticleCurves.cs)).

Particles live in 64-byte aligned Structure-of-Arrays (`PosX/Y/Z`, `VelX/Y/Z`, `Size`, `Age`, `Lifetime`, `Color`, `Rotation`, `FrameIndex`, `NextFrameIndex`, `FrameBlend`, etc.) for optimal L1/L2 cache utilization. Above `ParticleSystem.ParallelThreshold` (`2048`), `ParticleSystem.Step` can fan out particle integration across `JobSystem` workers with bit-exact identical output and **0 GC allocations**.

```csharp
var cfg = ParticleSystem.DefaultEmitter(new Vec3(0, 1, 0), seed: 42);
cfg.Shape = ParticleShape.Sphere;
cfg.BlendMode = ParticleBlendMode.Additive;
cfg.EmitRate = 20f;
cfg.Duration = 1.5f;
cfg.Looping = 0;                     // One-shot emitter (1 = looping)
cfg.StartDelay = 0.05f;
cfg.Prewarm = 0;                     // 1 = deterministically fast-forward one cycle at spawn
cfg.RateOverDistance = 4.0f;         // Extra particles per world unit of emitter travel
cfg.PerEmitterMaxParticles = 128;    // O(1) per-emitter cap (0 = unlimited within table)
cfg.StartRotationMin = 0f;
cfg.StartRotationMax = DetMath.TwoPi;
cfg.FollowEntity = playerEntity;     // Optional entity tracking (+ cfg.FollowOffset local offset)
cfg.VelocityStretchScale = 2.5f;     // True velocity-aligned screen-space streak stretch (0 = off)
cfg.CustomParams = new Vec4(1.5f, 0.25f, 0f, 1f); // Forwarded to particle.hlsl TEXCOORD4

// Unmanaged 8-stop HDR Color Gradient (RGB > 1.0 drives HDR Bloom, 0 GC):
cfg.UseColorGradient = 1;
cfg.ColorGradient = default;
cfg.ColorGradient.SetStop(0, 0.0f, new Vec4(2.8f, 1.9f, 0.6f, 1.0f));
cfg.ColorGradient.SetStop(1, 0.4f, new Vec4(1.4f, 0.4f, 0.1f, 0.85f));
cfg.ColorGradient.SetStop(2, 1.0f, new Vec4(0.2f, 0.05f, 0.02f, 0.0f));

// Unmanaged 8-key Size & Speed Curves over normalized age [0..1] (0 GC):
cfg.UseSizeCurve = 1;
cfg.SizeCurve = FloatCurve8.DefaultSmooth(0.2f, 1.0f);
cfg.SizeCurve.TryAddKey(0.8f, 0.0f);

cfg.UseSpeedCurve = 1;
cfg.SpeedCurve = FloatCurve8.DefaultLinear(1.0f, 0.25f);

// Scheduled deterministic bursts (up to 8 per emitter):
cfg.BurstCount = 1;
cfg.Bursts[0] = ParticleBurstEvent.Create(time: 0.1f, count: 16, cycles: 2, interval: 0.35f, probability: 1f);

EmitterHandle emitter = ParticleSystem.CreateEmitter(ref particles, in cfg, sceneId);

// Trigger immediate impact/burst effects deterministically:
ParticleSystem.Burst(ref particles, emitter, 16);

// Atlas-aware flipbook emitter with GPU cross-frame blending (particle.hlsl):
SpriteRegionData smokeReg = AssetSystem.FindSpriteRegion(in world.Assets, StringId.Hash("fx/smoke_4x4"));
var smokeCfg = ParticleSystem.DefaultEmitter(new Vec3(0, 0.5f, 0), seed: 99);
ParticleSystem.SetFlipbookRegion(
    ref smokeCfg, in smokeReg,
    columns: 4, rows: 4, frameCount: 14,
    mode: ParticleFlipbookMode.OverLifetime, // OverLifetime | Loop | Hold | PingPong | RandomStatic
    fps: 0f,                                 // Used by Loop/Hold/PingPong (<= 0 falls back to frameCount/lifetime)
    blendFrames: true,                       // Smooth GPU lerp(frame0, frame1, FrameBlend) in particle.hlsl
    randomStart: false);                     // Deterministic per-particle random start frame via em.Rng

// Simulation step (headless-compatible, uses per-emitter DetRng):
ParticleSystem.Step(ref particles, in transforms, dt);
```

### Particle System v2 Unmanaged Types & Lifecycle APIs (0 GC)
- **`ColorGradient8`** ([`ParticleCurves.cs`](../../src/BringEngine/Simulation/Particles/ParticleCurves.cs)): Inline fixed-capacity 8-stop RGBA gradient (`MaxStops = 8`, `ColorGradientStop` `{ Time, Vec4 Color }`) over normalized particle lifetime `[0..1]`. RGB channels may exceed `1.0` to drive HDR Bloom. Helpers: `DefaultTwoStop`, `GetStop`, `SetStop`, `TryAddStop`, `RemoveStop`, `SortByTime`, `Evaluate`, `EvaluateColorF`. Activated when `ParticleEmitterData.UseColorGradient != 0`.
- **`FloatCurve8` & `FloatCurveInterpMode`**: Inline fixed-capacity 8-key curve (`MaxKeys = 8`, `FloatCurveKey` `{ Time, Value, InTangent, OutTangent }`) with `FloatCurveInterpMode` (`Linear`, `Smooth` cubic Hermite with optional tangents, `Step`). Helpers: `DefaultLinear`, `DefaultConstant`, `DefaultSmooth`, `GetKey`, `SetKey`, `TryAddKey`, `RemoveKey`, `SortByTime`, `Evaluate`. Drives `SizeCurve` (`UseSizeCurve != 0`: multiplies `StartSize * SizeCurve.Evaluate(t)`) and `SpeedCurve` (`UseSpeedCurve != 0`: multiplies per-step velocity integration).
- **`ParticleBurstEvent[8]` (`ParticleBurstBuffer8`)**: Up to `ParticleBurstEvent.MaxBursts` (`8`) scheduled bursts per emitter (`Time`, `Count`, `Cycles` where `0` = infinite while active and `1` = single burst, `Interval`, `Probability` in `[0..1]` rolled via `em.Rng`), tracked per slot in `BurstFiredCycles`.
- **Emitter Lifecycle, Emission & Forces (`ParticleEmitterData`)**:
  - `Duration` (`<= 0` = infinite/continuous), `Looping` (`1` = loop when `Duration > 0`, `0` = one-shot), `StartDelay` (seconds before emission/bursts begin), `Prewarm` (`1` = deterministically pre-simulate one full cycle at spawn), `RateOverDistance` (particles per world unit of emitter travel, interpolating spawn positions along `PrevPosition -> Position` for world-space emitters), `PerEmitterMaxParticles` (`0` = unlimited within global `ParticleTable` capacity; live count maintained O(1) in `ActiveParticleCount`), `StartRotationMin` / `StartRotationMax` (radians, default `0..TwoPi`), `FollowOffset` (local offset transformed by `FollowEntity`'s world matrix), and `Seed`.
  - **Deterministic Scrubbing, Prewarm & Queries (0 GC)**:
    - `ParticleSystem.ReseedAndFastForward(ref table, handle, seed, targetTimeSeconds, fixedStep: 1f / 60f, initialBurst: 0)` resets **only** `handle` to `seed` at `t = 0` and fast-forwards it to `targetTimeSeconds` without disturbing other emitters in `table`.
    - `ParticleSystem.PrewarmEmitter(ref table, handle, fixedStep: 1f / 60f, initialBurst: 0)` resets and prewarms one full `Duration` cycle (or `max(LifetimeMax, 1s)` when `Duration <= 0`).
    - `ParticleSystem.ResetEmitterState`, `ClearEmitterParticles`, `GetEmitterActiveParticleCount`, and `IsEmitterFinished`.
- **Flipbook Fields on `ParticleEmitterData`**: `BaseUvRect` (auto-defaults to `(0,0,1,1)` when `Z <= 0 || W <= 0`), `FlipbookMode`, `FlipbookRandomStart`, `FlipbookBlend`, `FlipbookFrameCount` (excludes empty trailing cells in partial sprite sheets), and `FlipbookFps`.

### True Velocity-Aligned Stretching & `ParticleGpuInstance` (`particle.hlsl`)
- **`VelocityStretchScale`**: When `> 0`, [`particle.hlsl`](../../src/BringEngine/Shaders/particle.hlsl) projects each particle's world `Velocity.xyz` onto camera right/up vectors to align and stretch the billboard quad smoothly along screen-space motion (falling back to standard quad rotation when speed approaches zero). Legacy `StretchedBillboard = 1` (or `"stretchedBillboard": true` in v1 `.vfx.json`) automatically resolves to `ParticleSystem.DefaultVelocityStretchScale` (`2.5f`).
- **Custom Particle Shader Layout (`112 bytes`)**: `ParticleGpuInstance` ([`RenderPacket.cs`](../../src/BringEngine/Rendering/RenderPacket.cs)) is **112 bytes** — match this exact layout in any custom `ParticleEmitterData.CustomShader`:
  - `float4 PosSize` (`xyz` = world position, `w` = quad size)
  - `float4 Color` (`rgba`, HDR `rgb > 1.0` supported)
  - `float4 UvRect` (`u0, v0, uW, vH` current flipbook frame)
  - `float4 RotExtra` (`x` = rotation rad, `y` = `velocityStretchScale`, `z` = `frameBlend [0..1]`, `w` = unused)
  - `float4 UvRectNext` (`u0, v0, uW, vH` next flipbook frame)
  - `float4 Velocity` (`xyz` = world velocity m/s, `w` = `normalizedAge [0..1]`)
  - `float4 CustomParams` (per-emitter `ParticleEmitterData.CustomParams`, forwarded to `PSInput.CustomParams : TEXCOORD4` in `particle.hlsl`)

> **Visual Restraint**: Keep particle counts, sizes, and lifetimes restrained (`EmitRate` ~`10–25`, routine hit/pickup bursts ~`8–16`, reserving larger bursts for major impacts or explosions) so effects stay crisp and readable without flooding the viewport or obscuring gameplay silhouettes.

---

## 2. Compound Multi-Emitter `.vfx.json` (Schema v2)
Namespace: `BringEngine.Assets.Data` ([`VfxLookData.cs`](../../src/BringEngine/Assets/Data/VfxLookData.cs)).

`VfxDataSystem` (`CurrentSchemaVersion = 2`) supports both classic **single-emitter** `.vfx.json` files (v1 & v2) and **compound multi-emitter** `.vfx.json` files containing up to **8 layers** (`VfxCompoundData.MaxLayers = 8`) in unmanaged inline structs with **0 GC** runtime spawning and live updates:

- **Unmanaged Data Types**:
  - `VfxPresetData`: All v1 + v2 emitter authoring fields (`duration`, `looping`, `startDelay`, `prewarm`, `rateOverDistance`, `perEmitterMaxParticles`, `startRotationMin`/`Max`, `velocityStretchScale`, `customParams`, `useColorGradient`/`colorGradient`, `useSizeCurve`/`sizeCurve`, `useSpeedCurve`/`speedCurve`, `bursts`) plus `textureName`, `spriteRegionName`, `customShaderName`.
  - `VfxLayerData`: `{ VfxPresetData Preset, Vec3 LocalOffset, byte Enabled }`.
  - `VfxCompoundData`: `{ FixedString64 Name, VfxLayerBuffer8 Layers, int LayerCount, byte IsCompound }` with `FromSinglePreset`, `GetLayer`, `SetLayer`, `TryAddLayer`, `RemoveLayer`.
  - `VfxCompoundInstance`: `{ EmitterHandleBuffer8 Emitters, int Count }` with `GetEmitter(index)`.
- **Backward Compatibility & Runtime API**:
  - `VfxDataSystem.TryLoadCompoundFromFile` / `TryLoadCompoundFromBytes` accepts both v1/v2 single-emitter JSON (wrapped into a 1-layer `VfxCompoundData` with `IsCompound = 0`) and compound JSON using either `"layers"` or `"emitters"` (each entry supports `"enabled"`/`"layerEnabled"`, `"localOffset"`, and a nested `"preset"` object or flat emitter properties). Legacy `"stretchedBillboard": true` without `"velocityStretchScale"` maps to `2.5f`.
  - `VfxDataSystem.SerializeCompoundToUtf8` / `SaveCompoundToFile` (writes single-emitter format when `IsCompound == 0 && LayerCount == 1` with zero offset, or compound `"layers"` format otherwise).
  - Zero-GC runtime lifecycle: `VfxDataSystem.SpawnCompound`, `SyncCompound` (in-place layer hot-update), `DestroyCompound`, and `ReseedAndFastForwardCompound` (deterministic timeline scrub across all layers).
  - `LevelDataSystem.InstantiateVisuals` automatically loads compound `.vfx.json` presets for `LevelObjectKind.ParticleEmitter` objects.

```json
{
  "schemaVersion": 2,
  "name": "impact_combo",
  "layers": [
    {
      "enabled": true,
      "localOffset": [0, 0, 0],
      "preset": {
        "name": "sparks",
        "blendMode": "Additive",
        "duration": 0.4,
        "looping": false,
        "velocityStretchScale": 2.5,
        "customParams": [1.5, 0.2, 0, 1],
        "useColorGradient": true,
        "colorGradient": [
          { "time": 0.0, "color": [3.0, 2.2, 0.8, 1.0] },
          { "time": 1.0, "color": [1.0, 0.2, 0.05, 0.0] }
        ],
        "useSizeCurve": true,
        "sizeCurve": { "interpMode": "Smooth", "keys": [{ "time": 0.0, "value": 1.0 }, { "time": 1.0, "value": 0.0 }] },
        "bursts": [{ "time": 0.0, "count": 14, "cycles": 1, "interval": 0.0, "probability": 1.0 }]
      }
    },
    {
      "enabled": true,
      "localOffset": [0, 0.1, 0],
      "preset": { "name": "smoke_puff", "blendMode": "Alpha", "duration": 0.8, "looping": false, "initialBurst": 6 }
    }
  ]
}
```

For live zero-build VFX authoring, curve/gradient/timeline/flipbook widgets, motion paths, and HLSL hot-reload in `BringEditor`, see [`29-authoring-data-and-bring-editor.md`](29-authoring-data-and-bring-editor.md).

---

## 3. Custom Shaders (`ShaderSystem`)
Bring Engine uses **HLSL** as its unified cross-platform shader language, compiled automatically via **`SDL_shadercross`** into DXIL (D3D12), SPIR-V (Vulkan), or MSL (Metal) matching the active GPU backend:
- Built-in shaders: `pbr_mesh.hlsl`, `shadow_depth.hlsl`, `shadow_depth_mask.hlsl`, `sprite_3d.hlsl`, `rig_2d.hlsl`, `sdf_text.hlsl`, `particle.hlsl`, `postfx_bloom_extract.hlsl`, `postfx_blur.hlsl`, `postfx_composite.hlsl`, plus the 4 built-in UI shaders: `ui_rounded_panel.hlsl`, `ui_sheen.hlsl`, `ui_radial_fill.hlsl`, and `ui_gradient.hlsl`.
- **Zero-GC Named Shader Registry (`AssetRegistry.ShaderByName`)**:
  - Call `ShaderSystem.RegisterBuiltInUiShaders(in *gpu, ref world.Assets)` once after `ShaderSystem.CompileBuiltinShaders(ref *gpu)` to register the 4 built-in UI shaders under `BuiltInUiShaders` (`"builtin/ui_rounded_panel"`, `"builtin/ui_sheen"`, `"builtin/ui_radial_fill"`, `"builtin/ui_gradient"`).
  - Register custom compiled shaders with `AssetSystem.RegisterShader(ref world.Assets, StringId.Hash("my_shader"), handle)`, resolve zero-GC via `AssetSystem.TryFindShader` / `AssetSystem.FindShader` (or `ShaderSystem.TryGetBuiltInUiShader`), and clean up with `AssetSystem.UnregisterShader` + `ShaderSystem.ReleaseShader`.
- **Custom Sprite/UI Shaders (`ShaderVertexLayout.InstancedQuad`)**: `SpriteGpuInstance` is **144 bytes** (`float4x4 Model`, `float4 UvRect`, `float4 Color`, `float4 CustomParams`, `float4 LocalUvRect`, `float4 LocalSizeAndFlags` where `xy = full widget size`, `z = sliceScale`). `LocalUv = sp.LocalUvRect.xy + qUv * sp.LocalUvRect.zw` interpolates seamlessly across `[0..1]` for both simple sprites and 9-slice sub-quads (see [`06-2d-sprites-in-3d-and-batching.md`](06-2d-sprites-in-3d-and-batching.md) for `BuiltInUiShaders` `CustomParams` layouts).
- Games can register custom HLSL shaders via `ShaderSystem.CompileFromFile(...)` / `ShaderSystem.CompileFromSource(...)` (and unload via `ShaderSystem.ReleaseShader(...)`) and attach them to:
  - 3D `MaterialAssetData.CustomShader` + `CustomParams` (`Vec4` animatable with `TweenSystem`!)
  - 2D `SpriteData.CustomShader` + `CustomParams` (handle-safe mutation via `RenderComponentSystem.SetSpriteCustomShader` / `SetSpriteCustomParams`)
  - SDF `TextData.CustomShader` + `CustomParams` (forwarded to `GlyphGpuInstance`)
  - `ParticleEmitterData.CustomShader` + `CustomParams` (`112`-byte `ParticleGpuInstance`, forwarded to `TEXCOORD4`)
