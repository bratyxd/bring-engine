# Bring Engine — Master AI Agent Guide (Hub)

> **Audience**: AI coding agents building games on **Bring Engine** or maintaining engine subsystems.
> **How to navigate these docs**: This file is the **master guide and index**. Read the 6 core rules below, then open only the specific topic guide you need under [`docs/agents/`](docs/agents/) or [`src/ShowcaseGame/AGENT_README.md`](src/ShowcaseGame/AGENT_README.md) so you don't load unrelated details into context.

---

## 1. Non-Negotiable Architecture & Workflow Rules

1. **NO OOP — Pure Data + Static Systems**
   - NEVER use class inheritance, `virtual`, `override`, `abstract`, or interface dispatch in engine or game code.
   - Store all state in `[StructLayout(LayoutKind.Sequential)]` `unmanaged struct` tables (SoA / dense sparse sets) referenced by 32-bit generational handles (`EntityId`, `SceneId`, `BundleId`, `MeshHandle`, `TextureHandle`, `MaterialHandle`, `ShaderHandle`, `FontHandle`, `GltfHandle`, `AnimClipHandle`, `SkeletonHandle`, `AnimPlayerHandle`, `SpriteAnimPlayerHandle`, `SpriteAnimClipHandle`, `Rig2DAssetHandle`, `Rig2DInstanceHandle`, `TweenHandle`, `EmitterHandle`, `CameraHandle`, `SpriteHandle`, `TextHandle`, `JobHandle`, `HttpRequestHandle`, `WebSocketHandle`, `LogFileHandle`, `SaveOpHandle`, `AssetWatchHandle`, `AudioClipHandle`, `AudioVoiceHandle`, `AudioStreamHandle` — 30 total).
   - Put behavior in `public static unsafe class <Feature>System` methods and use unmanaged function pointers (`delegate*<...>`) for callbacks.
   - **Avoid raw pointers in game HUD/View & cold content**: Never store raw `T*` pointers across frames/mutations or cast untyped `void*` `SceneContext.UserData` in game code — build HUDs/menus with immediate-mode `UiSystem`, mutate components/assets/cameras/particles/tweens through generational handle APIs, use typed `SceneSystem.RegisterScene<T>` + `ctx.GetUserData<T>()`, and store cold localized strings/item definitions in immutable `ContentTable<T>` / `StringTable` (0 GC reads). See [`docs/agents/28-safe-handles-and-cold-content.md`](docs/agents/28-safe-handles-and-cold-content.md).
   - Follow official Microsoft C# coding conventions enforced by `.editorconfig` (Allman braces, **mandatory `{}` braces on all control flow**, one statement per line, `PascalCase` constants, `s_` private static fields, `_` private instance fields, `camelCase` locals/params). See [`docs/agents/23-csharp-coding-conventions.md`](docs/agents/23-csharp-coding-conventions.md).

2. **Desktop CoreCLR (.NET 10) + Self-Contained ReadyToRun — Windows, Linux (Steam Deck), macOS**
   - **Desktop only**: targets `win-x64`, `linux-x64` (incl. Steam Deck / SteamOS), and `osx-arm64` / `osx-x64` on **CoreCLR JIT (.NET 10)** with Dynamic PGO and **Self-Contained Single-File ReadyToRun** (`PublishReadyToRun=true`, `PublishSingleFile=true`, `SelfContained=true`) on publish — no NativeAOT constraints and no C++ toolchain required.
   - Cross-OS publishing from Windows/Linux (including macOS without owning a Mac), packaging, signing, and build sizes are documented in [`docs/agents/14-publishing-and-distribution.md`](docs/agents/14-publishing-and-distribution.md).

3. **Explicit Native Memory Allocators & Zero-GC Hot Paths**
   - Use 64-byte aligned `EngineAllocators` (`Persistent`, double-buffered `Frame`/`FrameBack`, `Scratch`, `Dynamic`), `GameAllocators` (`Persistent`, `Level`, `Frame`), per-bundle `LinearArena`s, and per-scene `LinearArena`s.
   - Hot simulation and render loops MUST allocate **0 bytes** on the managed GC heap (`GC.GetAllocatedBytesForCurrentThread() == 0`) and exit with **0 native leaks** (`NativeMemoryTracker.LiveBytes == 0`). See [`docs/agents/01-memory-and-allocators.md`](docs/agents/01-memory-and-allocators.md).

4. **Strict Simulation vs. View Split, Gamepads, 2-Thread Pipeline & Borderless Full Window**
   - **Simulation** (`*.Simulation.*`): Deterministic fixed-timestep (`Fix32`/`FixVec3`, `DetRng`), ZERO SDL3 or GPU calls, headless-testable.
   - **Input (`InputState`) & Platform (`PlatformSystem`)**: Full keyboard scancodes, mouse (`IsMousePressed`/`Down`/`Released`, relative mouse lock `SetMouseLock`, `SetCursorVisible`), zero-GC UTF-8 text input (`StartTextInput`/`StopTextInput`), window focus/minimize state (`IsWindowFocused`, `WasWindowFocusLost`, `IsWindowMinimized`), and up to **4 SDL3 gamepads** (Xbox / PlayStation / Nintendo / Steam Deck back paddles & touchpad, radial deadzone, `GetMoveAxis()`, Main-Thread `PlatformSystem.RumbleGamepad`).
   - **Audio (`BringEngine.Audio.AudioSystem`)**: SDL3 `SDL_AudioStream` software mixer on its own dedicated `BringEngine.AudioMixer` thread (0 GC playback, WAV + `.bpack` RawBlob loading, OGG Vorbis via pure-C# `NVorbis` + chunked WAV streaming on a quarantined `BringEngine.AudioStreamDecoder` thread with SPSC native ring buffers, `ComputeSpatialMix` 3D audio helper, `Master`/`Music`/`Sfx`/`Ui` volume & mute buses, pitch/pan/loop/voice-stealing, headless CI fallback). See [`docs/agents/19-audio.md`](docs/agents/19-audio.md) and [`docs/agents/27-pbr-maps-postfx-and-audio-streaming.md`](docs/agents/27-pbr-maps-postfx-and-audio-streaming.md).
   - **View (`*.View.*` / `BringEngine.Rendering.*`)**: Reads simulation state & `SimEvent`s; never mutates gameplay truth. Keep visual feel **smooth and restrained** (prefer `OutCubic`/`InOutSine` easing, damped camera motion, modest particles, and light infrequent trauma `0.15–0.25` over heavy juice), and keep **text static (`TextAnimFlags.None`, no text animations) unless explicitly requested**.
   - **2-Thread Pipeline (`EnginePipelineSystem`)**: Logic Thread (Frame `N`) runs concurrently with Main/Render Thread (Frame `N-1`). All SDL3 window/event/swapchain/rumble calls stay on the Main Thread.
   - **Two-Zone Async Architecture (Mandatory for Engine & Games)**:
     - **Zone 1 — Core Engine APIs, `Simulation/`, `View/`, and simple async work**: MUST use **32-bit Generational Handles + Native Ring-Buffer Mailbox + Zero-GC Frame Polling + `Cancel`/`Release`/`Stop`** (`JobSystem`, `HttpSystem`, `WebSocketSystem`, `SaveSystem`, future async I/O/streaming). NEVER expose `Task<T>`, `async`/`await`, or managed callback closures in core engine APIs or frame loops.
     - **Zone 2 — Game-level heavy cold-path orchestration** (multi-step live-ops, auth/JWT refresh, retries, IAP, CDN patching, backend SDKs like PlayFab/Nakama/EOS): Quarantine standard C# `async`/`await` + `Task` (`.NET 10` `HttpClient` or NuGet SDKs) inside an isolated background `Services/` layer with a shutdown `CancellationToken`. Background `async` code MUST NEVER touch `GameSimState`, `EngineWorld`, `EngineAllocators`, or SDL3/GPU directly — publish plain unmanaged results/snapshots into a thread-safe mailbox polled synchronously once per frame on the Logic Thread (0 GC). See [`docs/agents/16-networking-and-multiplayer.md`](docs/agents/16-networking-and-multiplayer.md).
   - **Multithreading (`JobSystem`)**: Use only when profiling justifies it (heavy SoA loops or multi-frame background jobs — never tiny loops). See [`docs/agents/12-multithreading-and-jobs.md`](docs/agents/12-multithreading-and-jobs.md).
   - **Defaults**: Launch in **Borderless Full Window** (`WindowMode.BorderlessFullscreen`), **VSync ON**, **60 FPS cap**, and wire `ProfilerOverlay` (`F1` overlay, `F2` VSync, `F3` FPS cap, `F11` borderless/windowed). See [`docs/agents/11-vsync-fps-cap-and-profiling.md`](docs/agents/11-vsync-fps-cap-and-profiling.md).
   - **Selective, High-Signal Logging (`LogSystem`)**: Runs on its own dedicated background thread (`BringEngine.LogWriter`) and **automatically logs any thrown/unhandled/unobserved exception as `[ERROR]`** (`hookExceptions: true` default) without manual user calls. Both core engine and game code MUST log selectively — **never spam** per-frame/per-entity hot loops at `Info`+, and **never stay silent** on key milestones. Log important lifecycle/state transitions and failures with detailed context (IDs, counts, timings, codes, paths) so logs clearly explain what happened. Always stop all other subsystems (pipeline, GPU, platform, audio, networking, saves, jobs) **before** calling `LogSystem.Stop(log)` and before disposing arenas. See [`docs/agents/17-logging.md`](docs/agents/17-logging.md).

5. **GPU Batching, Default Compressed Atlases, `.bpack` Bundles & 9-Slice UI**
   - Pack all raw `.png`/`.jpg`/`.glb`/`.ttf` source assets into **BC1/BC3 GPU-compressed atlased `.bpack` bundles** (Brotli/LZ4) via `BringPacker`, and ship **ZERO loose PNG/JPG textures** in `dist/` (`BringPacker --verify-no-loose-textures dist`).
   - Use 9-slice `SpriteDrawMode.Sliced` / `SlicedNoCenter` for scalable UI panels in a single instanced draw call. See [`docs/agents/13-asset-compression-atlases-and-9slice.md`](docs/agents/13-asset-compression-atlases-and-9slice.md).

6. **Mandatory PR Review & Fix Phase for Engine Code Updates (Every Agent)**
   - Whenever **engine code** is updated (any change under `src/BringEngine/`, `tools/BringPacker/`, `tools/BringRig2D/`, `tools/BringEditor/`, `src/ShowcaseGame/`, shaders, project files, or `tests/BringEngine.Tests/`), work is **NOT** done when the implementor agent finishes.
   - **PR Review Plan (`Neon xhigh`)**: After the implementor agent is done, use **`Neon xhigh`** to perform a fresh PR code review directly against the actual diff and affected files and **create a review plan from scratch**.
   - **Fix Phase (`Neon high`)**: Hand that review plan to **`Neon high`** to **apply the review plan and run a fix phase** (fixes, regression tests, doc sync, clean build — with `Neon xhigh` re-verifying blocking fixes) before pushing to GitHub Actions CI or tagging a release.
   - Pure docs/README-only updates (`*.md`, `docs/**`) are exempt. See [`docs/agents/15-engine-ci-and-releasing.md`](docs/agents/15-engine-ci-and-releasing.md).

---

## 2. Solution Layout

- `BringEngine.sln` & `Directory.Build.props` — Solution and Desktop CoreCLR (`.NET 10`) build settings.
- `src/BringEngine/` — Core Engine Library (`net10.0`):
  - `Core/` — `Memory/` (`LinearArena`, `PoolAllocator<T>`, `FreeListAllocator`, `EngineAllocators`, native containers, `FixedString*`, `StringId`), `Data/` (`ContentTable<T>`, `StringTable` immutable 0-GC cold content tables), `Logging/` (`LogSystem`, zero-GC UTF-8 `[InterpolatedStringHandler]`, rolling files), `Storage/` (`PlatformPaths`, `SaveSystem`, atomic `.tmp`/`.bak` `BSAV` + Raw JSON + `SaveChunkWriter`/`SaveChunkReader`, `AssetWatchSystem` dev hot-reload watcher), `Profiling/` (`FrameProfiler`, `ProfilerSystem`), `Threading/` (`EnginePipelineSystem`, `JobSystem`), `Handles/`, `Math/` (`Fix32/64`, `FixVec2/3`, `WorldChunkCoord`/`WorldPosition`/`FloatingOriginTracker`, `DetMath`, `DetRng`, `Vec/Quat/Mat4`).
  - `Audio/` — `WavDecoder` (8/16/24/32-bit PCM & IEEE Float WAV + procedural wave helpers), `AudioStreaming` (`BringEngine.AudioStreamDecoder` quarantined OGG Vorbis via `NVorbis` & chunked WAV SPSC ring-buffer decoder), `AudioSystem` (dedicated `BringEngine.AudioMixer` thread, SDL3 `SDL_AudioStream`, 4 volume/mute buses, pitch/pan/loop/stealing, 3D `ComputeSpatialMix`, headless fallback).
  - `Networking/` — Zero-dependency `.NET 10` BCL networking (`HttpSystem`, `WebSocketSystem`), zero-GC binary `NetWriter`/`NetReader`/`NetHash.Crc32`, pluggable `NetTransportVTable`, deterministic `LoopbackTransportSystem`, and big-world AoI/streaming/replication primitives (`SpatialChunkGrid`, `NetChunkStreamTracker`, `NetInputQueue`/`NetInputWireSystem`, `NetReplicationSystem`).
  - `Simulation/` — `Deterministic/` (`SimClock`, `TickInputLatch`, `SimStateSlab`, `SimSnapshotRing`, `SimPredictionBuffer`, `SimSyncTestSystem`), `Collision/` (`CollisionShapes`, `Collision2D`, `Collision3D`, `CollisionFloat`, `TileCollisionGrid`, `DynamicBvh2D`/`DynamicBvh3D`), `Ui/` (`UiTypes`, `UiSystem` Flexbox-lite layout, mouse/keyboard/gamepad focus, scroll clipping, widgets, `UiLayoutAsset` declarative `.ui.json` loader/0-GC renderer), `EntityTable`, `TransformTable`, `EngineWorld`, `CameraTable`, `InputState`, `TweenTable`, `AnimationTable`, `Rig2D` (`Rig2DData`, `Rig2DTable`, `Rig2DSolver`, `Rig2DCompiler`, `Rig2DLoader`), `ParticleTable`, `RenderComponentTables`, `SceneManager`.
  - `Assets/` — `AssetRegistry`, `BundleManager`, `Data/` (`ProjectFileData` `.bproj`, `VfxLookData` `.vfx.json`/`.look.json`, `LevelData` `.blevel.json`, `TilemapImporters` LDtk `.ldtk` & Tiled `.tmj`), `Compression/` (BC1/BC3 `BRTX`, LZ4/Brotli, `BGLB`), `Atlases/` (`AtlasPacker`), `Packing/` (`AssetPackBuilder` / `AssetPackLoader`), `TextureLoader`, `SdfFontLoader` (dynamic Unicode shelf-packed SDF baking), `GltfLoader` (full PBR multi-map support), `GlbBuilder`.
  - `Rendering/` — `SdlPlatform`, `FramePacer`, `GpuContext`, `ShaderSystem` (`SDL_shadercross` + HDR & `FullscreenPostFx` pipelines), `SceneLighting` (incl. directional shadow mapping), `PostFxSettings` (HDR + Bloom + Tone-Mapping + custom Post-FX hook), `TextLayoutSystem` (UTF-8, long text, rich text, `MeasureText`), `RenderPacket`, `BatchRenderer` (incl. GPU scissor clipping), `ProfilerOverlay`.
  - `Shaders/` — Built-in HLSL shaders (`pbr_mesh.hlsl`, `shadow_depth.hlsl`, `shadow_depth_mask.hlsl`, `sprite_3d.hlsl`, `rig_2d.hlsl`, `sdf_text.hlsl`, `particle.hlsl`, `postfx_bloom_extract.hlsl`, `postfx_blur.hlsl`, `postfx_composite.hlsl`).
- `tools/BringPacker/` — CoreCLR CLI bundler for `.bpack` bundles and `--verify-no-loose-textures`.
- `tools/BringRig2D/` — CoreCLR zero-editor 2D skeletal rigging & AI authoring CLI (`prep`, `mesh`, `validate`, `render`, `template`, `pack`).
- `tools/BringEditor/` — Standalone cross-platform CoreCLR visual studio (VFX & Look-Dev, Level Placement, and UI Layout workspaces on Bring Engine's `SDL3_gpu` renderer + Dear ImGui; zero runtime dependency in `BringEngine`).
- `src/ShowcaseGame/` — Canonical reference game (**"Bring Arena"**).
- `tests/BringEngine.Tests/` — CoreCLR engine test suite (run on GitHub Actions CI only).

---

## 3. Documentation Map (Jump to the Guide You Need)

### Building Games & Shipping Releases
| Topic | Guide |
|---|---|
| **New Game Blueprint & Golden Rules** | [`src/ShowcaseGame/AGENT_README.md`](src/ShowcaseGame/AGENT_README.md) |
| **Cross-OS Building, Publishing, Signing (incl. macOS without a Mac) & Sizes** | [`docs/agents/14-publishing-and-distribution.md`](docs/agents/14-publishing-and-distribution.md) |
| **Working on Bring Engine: Mandatory PR Review, CI-Only Tests & Releases** | [`docs/agents/15-engine-ci-and-releasing.md`](docs/agents/15-engine-ci-and-releasing.md) |

### Engine Subsystems (`docs/agents/`)
| # | Guide | Covers |
|---|---|---|
| 01 | [`01-memory-and-allocators.md`](docs/agents/01-memory-and-allocators.md) | `EngineAllocators`, `LinearArena`, `PoolAllocator<T>`, `NativeSparseSet`, `NativeHashMap`, leak tracking |
| 02 | [`02-deterministic-math-and-data.md`](docs/agents/02-deterministic-math-and-data.md) | `Fix32`/`Fix64`/`FixVec2/3` (`LengthSq64`/`DistanceSq64`), `WorldChunkCoord`/`WorldPosition`/`FloatingOriginTracker`, `DetMath`, `DetRng`, generational handles, coordinate conventions |
| 03 | [`03-ecs-world-and-systems.md`](docs/agents/03-ecs-world-and-systems.md) | `EntityTable`, `TransformTable`, `EngineWorldSystem.ShiftRenderOrigin`, full keyboard/mouse/lock/focus/text input & **SDL3 Gamepad / Steam Deck input & rumble** |
| 04 | [`04-scenes-and-asset-bundles.md`](docs/agents/04-scenes-and-asset-bundles.md) | Ref-counted `BundleManager` and Unity-like `SceneManager` (`Single` vs. `Additive`) |
| 05 | [`05-gltf-and-3d-rendering.md`](docs/agents/05-gltf-and-3d-rendering.md) | `GltfLoader` (`.glb`/`.gltf`), `GlbBuilder`, instanced PBR batching, skeletal skinning, **directional sun shadow mapping (3×3 PCF)** |
| 06 | [`06-2d-sprites-in-3d-and-batching.md`](docs/agents/06-2d-sprites-in-3d-and-batching.md) | 2D sprites in 3D/HUD, GPU batching rules, custom HLSL conventions |
| 07 | [`07-text-fonts-and-text-effects.md`](docs/agents/07-text-fonts-and-text-effects.md) | `SdfFontLoader`, world & HUD SDF `TextData` (**static `TextAnimFlags.None` by default**; optional effects only when requested) |
| 08 | [`08-tweening-and-animation.md`](docs/agents/08-tweening-and-animation.md) | `TweenSystem` (31 curves — smooth `OutCubic`/`InOutSine` defaults, pointer binding, chaining), 4-track 3D skeletal blending (masks/additive/fade-out/`BlendTwoClips`) & atlas-aware 2D sprite flipbooks (`PingPong`, `TargetSprite`) |
| 09 | [`09-particles-and-shaders.md`](docs/agents/09-particles-and-shaders.md) | SoA `ParticleSystem`, bursts, atlas-aware flipbooks (`OverLifetime`/`Loop`/`Hold`/`PingPong`/`RandomStatic` + GPU cross-frame blending), custom HLSL shaders via `SDL_shadercross` |
| 10 | [`10-camera-and-headless-testing.md`](docs/agents/10-camera-and-headless-testing.md) | Multi-camera, `AddTrauma`, picking, deterministic headless verification |
| 11 | [`11-vsync-fps-cap-and-profiling.md`](docs/agents/11-vsync-fps-cap-and-profiling.md) | Borderless fullscreen default, 2-thread loop, VSync/FPS cap, `FrameProfiler`, `ProfilerOverlay` |
| 12 | [`12-multithreading-and-jobs.md`](docs/agents/12-multithreading-and-jobs.md) | Data-oriented `JobSystem` (`ParallelFor`, async DAGs, cancel, worker scratch, when NOT to parallelize) |
| 13 | [`13-asset-compression-atlases-and-9slice.md`](docs/agents/13-asset-compression-atlases-and-9slice.md) | BC1/BC3 texture compression, LZ4/Brotli `.bpack` & GLB compression, default atlasing, `BringPacker`, 9-slice UI |
| 16 | [`16-networking-and-multiplayer.md`](docs/agents/16-networking-and-multiplayer.md) | Lean core `HttpSystem`, `WebSocketSystem`, zero-GC `NetWriter`/`NetReader`, `NetTransportVTable`, `LoopbackTransport`, and game-level multiplayer (`LiteNetLib`, `Backdash`, `Facepunch.Steamworks`) |
| 17 | [`17-logging.md`](docs/agents/17-logging.md) | Zero-GC core `LogSystem`, unified OS paths (`PlatformPaths`), `LogFileHandle`, 10k-line FIFO trimming, and selective logging discipline |
| 18 | [`18-save-system.md`](docs/agents/18-save-system.md) | Crash-safe atomic `SaveSystem` (`.tmp`/`.bak`, CRC32 recovery, LZ4/Brotli), Raw JSON vs. `BSAV`+JSON vs. versioned binary `SaveChunks` |
| 19 | [`19-audio.md`](docs/agents/19-audio.md) | Zero-GC core `AudioSystem` (SDL3 `SDL_AudioStream`, dedicated mixer thread, WAV/`.bpack`, `Master`/`Music`/`Sfx`/`Ui` buses, pitch/pan/loop, headless fallback) |
| 20 | [`20-2d-skeletal-rigging.md`](docs/agents/20-2d-skeletal-rigging.md) | Zero-OOP/0-GC `Rig2D` skeletal & deformable mesh runtime (IK, springs, skins, FFD, 8-track mixer, single-draw-call `rig_2d.hlsl`), **complete zero-editor AI asset-creation workflow**, full `.rig2d.json` schema, `.bpack` `BRIG` packing & `BringRig2D` CLI |
| 21 | [`21-2d-hd-art-pipeline.md`](docs/agents/21-2d-hd-art-pipeline.md) | **Style-locked HD hand-drawn 2D game art pipeline** (8 interchangeable presets + custom `art_bible.json`, Visual Style Anchors, seamless tiles, 9-slice UI, Consistency QA Board, optional Recraft/Fal/Scenario adapter, `Rig2D` handoff, `BringPacker` `pack.json`) + bundled Python scripts under `docs/agents/scripts/bring-2d-art/` |
| 22 | [`22-deterministic-ticks-and-world-sync.md`](docs/agents/22-deterministic-ticks-and-world-sync.md) | **Deterministic 64 Hz ticks, prediction/rollback, floating-origin switching & big-world sync**: `SimClock` (time dilation + hard snap), `TickInputLatch`, `SimStateSlab` + LZ4 snapshots + `SimSnapshotRing` + `SimSyncTestSystem`, `SimPredictionBuffer`, `WorldChunkCoord`/`WorldPosition`, `FloatingOriginTracker`/`EngineWorldSystem.ShiftRenderOrigin`, `SpatialChunkGrid`, `NetChunkStreamTracker`, `NetInputQueue`/`NetInputWireSystem`, and length-framed AoI `NetReplicationSystem` |
| 23 | [`23-csharp-coding-conventions.md`](docs/agents/23-csharp-coding-conventions.md) | **Microsoft C# Coding Conventions & `.editorconfig` Style Rules**: naming (`PascalCase`, `camelCase`, `s_`, `_`, `PascalCase` constants), Allman braces, mandatory `{}` braces on all control flow (`IDE0011`), one statement per line, and `dotnet format` verification |
| 24 | [`24-unicode-and-rich-text.md`](docs/agents/24-unicode-and-rich-text.md) | **Unicode Dynamic SDF Fonts, Long Text, Rich Text & `MeasureText`**: on-demand UTF-8 glyph shelf packing, `UnicodeRange` pre-warm, race-free 2-thread dirty-row GPU sub-uploads, native `TextByteRangePool` (>252 bytes), zero-GC inline rich-text tags (`<color>`, `<outline>`, `<scale>`, `<glow>`), and `TextLayoutSystem.MeasureText` |
| 25 | [`25-ui-layout-and-widgets.md`](docs/agents/25-ui-layout-and-widgets.md) | **Data-Oriented UI Layout, Focus, Scissor-Clipping & Widgets (`UiSystem`)**: 2-pass Flexbox-lite `Row`/`Column`/`Overlay`/`Grid` + anchors, `ScrollArea` + GPU `SDL_SetGPUScissor` clipping, Mouse/Keyboard/Gamepad spatial focus, Button/Toggle/Slider/ProgressBar/Label/Image/Panel/UTF-8 `TextInput`, and zero-churn pooled `SyncToWorld` |
| 26 | [`26-collision-and-spatial-queries.md`](docs/agents/26-collision-and-spatial-queries.md) | **Deterministic 2D/3D Collision, Tilemaps & Dynamic BVH (`BringEngine.Simulation.Collision`)**: `Fix32`/`Fix64` shapes, MTV/SAT contacts, raycasts, sweeps, 2D tilemap collision + `MoveAndSlide2D` (slopes & one-way platforms), dynamic 2D/3D BVH with layer masks, and `CollisionFloat` View picking bridge |
| 27 | [`27-pbr-maps-postfx-and-audio-streaming.md`](docs/agents/27-pbr-maps-postfx-and-audio-streaming.md) | **3D PBR Texture Maps, Post-FX Pipeline & Streaming Audio**: Normal/Metallic-Roughness/Occlusion/Emissive maps + Cook-Torrance GGX, HDR + half-res Bloom + ACES/Reinhard tone-mapping + custom `FullscreenPostFx` shader hook (crisp UI bypass), OGG Vorbis (`NVorbis`) & WAV SPSC streaming (`AudioStreamHandle`), and 3D `ComputeSpatialMix` |
| 28 | [`28-safe-handles-and-cold-content.md`](docs/agents/28-safe-handles-and-cold-content.md) | **Pointer-Free HUD/View Patterns, Handle-Safe APIs & Cold Content Tables**: Immediate-mode `UiSystem` HUDs, handle-safe Sprite/Text/Material/Camera/Particle setters & tweens (auto-cancel on destroy/unload), type-checked `SceneSystem.RegisterScene<T>` + `ctx.GetUserData<T>()`, and immutable 0-GC-read `ContentTable<T>` / `StringTable` |
| 29 | [`29-authoring-data-and-bring-editor.md`](docs/agents/29-authoring-data-and-bring-editor.md) | **Authoring Data Formats, `.bproj` Manifests, LDtk/Tiled Importers, Hot-Reload & `BringEditor`**: Zero-OOP `.bproj` (`BringProjectSystem`), `.vfx.json`/`.look.json`/`.blevel.json`/`.ui.json` schemas & 0-GC loaders, LDtk/Tiled `TileCollisionGrid` importers, Zone 1 `AssetWatchSystem` (`AssetWatchHandle`) dev hot-reload, and cross-platform CoreCLR `tools/BringEditor/` (VFX, Level, UI workspaces + prebuilt `bring-editor-<tag>-<rid>.zip` releases) |

---

## 4. Quick Command Reference

> **CI-Only Engine Testing**: Do **NOT** run `BringEngine.Tests` or heavy multi-project publishes locally. Push to GitHub and let CI run them. See [`docs/agents/15-engine-ci-and-releasing.md`](docs/agents/15-engine-ci-and-releasing.md).

```bash
# Instant CoreCLR build / interactive ShowcaseGame run
dotnet build BringEngine.sln -c Release
dotnet run --project src/ShowcaseGame/ShowcaseGame.csproj -c Release

# Cross-OS self-contained single-file ReadyToRun game publish (all targets work from Windows x64!)
dotnet publish src/<Game>.csproj -c Release -r win-x64   -o dist/win-x64
dotnet publish src/<Game>.csproj -c Release -r linux-x64 -o dist/linux-x64
dotnet publish src/<Game>.csproj -c Release -r osx-arm64 -o dist/osx-arm64
```

- **Full cross-OS publishing, Linux `+x`/symlink notes, macOS signing/notarization without a Mac, and shipped size baselines**: [`docs/agents/14-publishing-and-distribution.md`](docs/agents/14-publishing-and-distribution.md).
- **Git identity & GitHub account**: When committing or pushing to `bratyxd/bring-engine`, always use the **`bratyxd`** git identity (`git config user.name` = `bratyxd`) and GitHub CLI account (`gh auth switch --user bratyxd`).
- **Engine PR review, testing & releasing**: Every engine code update MUST run a post-implementation PR review (**`Neon xhigh`** creates a review plan from scratch → **`Neon high`** applies it in a fix phase), include tests in `tests/BringEngine.Tests/`, and ship via a tagged release (`vX.Y.Z` matching `EngineInfo.Version`). **Docs / README-only pushes to `main`** (zero code changes since the latest tag) skip the code review & test cycle, bump the patch tag (`vX.Y.Z` → `vX.Y.(Z+1)`), and publish a new SDK release. See [`docs/agents/15-engine-ci-and-releasing.md`](docs/agents/15-engine-ci-and-releasing.md).
