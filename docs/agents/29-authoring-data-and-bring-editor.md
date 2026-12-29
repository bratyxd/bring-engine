# Agent Guide 29 — Authoring Data Formats, External Tilemap Importers, Hot-Reload & `BringEditor`

> **Scope**: Pure data-driven visual authoring formats (`.bproj`, `.vfx.json`, `.look.json`, `.blevel.json`, `.ui.json`), 2D external map importers (**LDtk** `.ldtk` & **Tiled** `.tmj`), dev-only hot-reload (`AssetWatchSystem`), standalone cross-platform CoreCLR visual studio (`tools/BringEditor/`), and prebuilt `BringEditor` GitHub Release archives.

---

## 1. Architecture: Strict Data Boundary (Zero Runtime Overhead)

Bring Engine separates **visual authoring** from **runtime gameplay simulation**:

- **`src/BringEngine/` stays 100% Zero-OOP, Zero-GC, and ImGui-free**: All authoring formats are unmanaged `[StructLayout(LayoutKind.Sequential)]` structs allocated inside caller `LinearArena`s and parsed via zero-reflection `Utf8JsonReader` / `Utf8JsonWriter`.
- **`tools/BringEditor/` is a standalone CoreCLR `.NET 10` desktop tool** (Windows `win-x64`, Linux `linux-x64`, macOS `osx-arm64`). It embeds Bring Engine's own `SDL3_gpu` renderer via `BatchRenderer.SubmitRenderPacket(..., presentToSwapchain: false, overrideTargetWidth, overrideTargetHeight)` (1:1 PBR, shadows, HDR bloom, particles, Rig2D, SDF text, and `UiSystem` parity) and draws studio chrome with `Hexa.NET.ImGui` on a pure-C# `SDL3-CS` + `SDL_shadercross` backend.
- **No Play-In-Editor assembly reload**: Gameplay logic remains 100% in deterministic C# `Simulation` systems. Levels export placed visuals, colliders, and **named gameplay markers**; saving files in `BringEditor` triggers live hot-reload in running games via `AssetWatchSystem`.
- **Release shipping**: In the standard 3-folder layout (Section 10), ship authored `assets/` (`.vfx.json`, `.look.json`, `.blevel.json`, `.ui.json`, `.ldtk`, `.tmj`, shaders, audio, tuning) alongside compiled `bundles/*.bpack` in `dist/` (never `raw_assets/`). Optionally, you can also pack authoring JSONs into `.bpack` via `BringPacker` (`PackEntryKind.RawBlob`) and load them from memory via `AssetPackLoader.TryReadRawBlob` + `TryLoadFromBytes`.

---

## 2. VFX & Look-Dev Presets (`.vfx.json`, `.look.json`)

Namespace: `BringEngine.Assets.Data` ([`VfxLookData.cs`](../../src/BringEngine/Assets/Data/VfxLookData.cs)).

- **`VfxPresetData`, `VfxCompoundData` & `VfxDataSystem`** (`CurrentSchemaVersion = 2`; full details in [`09-particles-and-shaders.md`](09-particles-and-shaders.md)):
  - Maps 1:1 to Particle System v2 `ParticleEmitterData` fields (HDR `ColorGradient8`, `FloatCurve8` size/speed curves, up to 8 scheduled `ParticleBurstEvent`s, `Duration`/`Looping`/`StartDelay`/`Prewarm`/`RateOverDistance`/`PerEmitterMaxParticles`, `VelocityStretchScale`, `CustomParams`) plus stable asset keys (`TextureName`, `SpriteRegionName`, `CustomShaderName`).
  - Supports both v1/v2 single-emitter `.vfx.json` and compound multi-emitter `.vfx.json` (`VfxCompoundData` with up to 8 `VfxLayerData` layers under `"layers"` or `"emitters"`, each with `LocalOffset` and `Enabled`).
  - `TryLoadFromFile` / `TryLoadFromBytes` / `TryLoadCompoundFromFile` / `TryLoadCompoundFromBytes` / `SerializeToUtf8` / `SerializeCompoundToUtf8` / `SaveToFile` / `SaveCompoundToFile` (atomic `.tmp` + move).
  - Zero-GC runtime APIs: `SpawnEmitter`, `ApplyToEmitter` (in-place hot-update preserving `Position`, `FollowEntity`, `OwnerScene`, and `Rng`), `SpawnCompound`, `SyncCompound`, `DestroyCompound`, and `ReseedAndFastForwardCompound` (deterministic timeline scrubbing).
- **`LookPresetData` & `LookDataSystem`**:
  - Serializes complete `SceneLighting` (sun direction/color/intensity, sky/ground ambient, fog, directional shadow map parameters, 4 point lights) + `PostFxSettings` (HDR, Bloom, tone-mapping, color grading, vignette, custom post-FX shader key).
  - `LookDataSystem.ApplyTo(in preset, out lighting, out postFx)` (or overload taking `GpuContext*` to resolve `CustomPostFxShaderName`).

---

## 3. Declarative Level / Scene Placement (`.blevel.json`)

Namespace: `BringEngine.Assets.Data` ([`LevelData.cs`](../../src/BringEngine/Assets/Data/LevelData.cs)).

`LevelAssetData` is allocated inside a caller-owned `LinearArena` (automatic `ArenaMarker` rollback on malformed JSON or parent cycles) and contains:
- **`Objects` (`LevelObjectData`)**: Parent-child hierarchy (`ParentIndex`) of `Empty`, `GltfModel`, `Sprite`, `Rig2D`, `ParticleEmitter`, `PointLight`, `Camera`, `Text`, and `Tilemap` (zero, one, or multiple `.ldtk`/`.tmj` tilemaps per level, each with its own 3D transform, `TilemapPixelsPerUnit`, and `TilemapLevelIndex`) with transforms (`Position`, `RotationEulerDeg`, `Scale`), stable asset keys, tints, and per-kind parameters. World level objects sort purely by 3D/camera view-space depth (no `SortingLayer`/`OrderInLayer` fields — `.blevel.json` omits `"sortingLayer"`/`"orderInLayer"` on write and gracefully skips legacy `"sortingLayer"`/`"orderInLayer"` keys on read).
- **`Colliders` (`LevelColliderData`)**: `Box3D`, `Sphere3D`, `Box2D`, `Circle2D` shapes with `LayerMask` and `IsTrigger`.
- **`Markers` (`LevelMarkerData`) & `Properties` (`LevelPropertyData`)**: Named gameplay anchors (e.g., `PlayerSpawn`, `EnemySpawner`, `TriggerZone`) with typed properties (`Float`, `Int`, `Bool`, `String`).

```csharp
if (LevelDataSystem.TryLoadFromFile("assets/scenes/arena.blevel.json", ref levelArena, out LevelAssetData level, out string err))
{
    LevelInstanceSummary summary = LevelDataSystem.InstantiateVisuals(
        ref world, in level, arenaScene, ref lighting, ref alloc.Scratch, baseDir: ".");

    if (LevelDataSystem.TryFindMarker(in level, StringId.Hash("player_spawn"), out LevelMarkerData spawn))
    {
        SpawnPlayerAt(FixVec3.FromVec3(spawn.Position));
    }
}
```

All object, marker, and property queries (`CountObjectsByKind`, `CopyObjectsByKind`, `TryFindMarker`, `CountMarkersByKind`, `CopyMarkersByKind`, `TryGetProperty`) allocate **0 GC bytes**. (`LevelAssetData.TilemapPath` is kept only as a legacy single-tilemap header for backward compatibility; prefer `LevelObjectKind.Tilemap` objects.)

### Organizing `objects` with Shared `Empty` Parents

When authoring a game scene's `.blevel.json`, **collect same/similar types of scene objects under shared `"kind": "Empty"` parent containers** in `"objects"` rather than placing everything flat at the root (`"parentIndex": -1`). Grouping makes scenes much easier to navigate in `BringEditor`'s `Objects` hierarchy and easier to reason about.

- **Exact hierarchy schema**: `"objects"` is a flat JSON array where each entry links to its parent via 0-based **`"parentIndex"`** (`-1` = root, default when omitted). There is **no** `"parent"` string field and **no** nested `"children"` array (unknown keys are skipped on read). Omitted fields fall back to `LevelObjectData.Default`, and `"id"` auto-hashes from `"name"` when omitted.
- **Recommended `Empty` groups**: Group entries that belong in `"objects"` by role/type — e.g., `Environment` / `Geometry` / `Tilemaps`, `Props` (or `Pillars` / `Decor`), `Characters` / `Rigs`, `VFX` / `Emitters`, `Lighting` (or `Lights`), `Cameras`, and `WorldText`. Keep static colliders and gameplay spawn/trigger anchors in their separate top-level `"colliders"` and `"markers"` arrays (those arrays are not part of `"objects"` and do not use `"parentIndex"`).
- **Transform semantics (critical)**: Child `"position"`, `"rotationEulerDeg"` (YXZ degrees), and `"scale"` are **local to the parent** (`WorldMatrix = ParentWorld * LocalTRS` via `TransformSystem.PropagateHierarchy`, applied to all object kinds including `GltfModel`, `Sprite`, `Rig2D`, `ParticleEmitter`, `PointLight`, `Camera`, `Text`, and `Tilemap`; note that `PointLight` and `ParticleEmitter` consume `WorldPosition` — parent rotation/scale transform their offset, not `lightRadius` or particle emission direction/extents — while `Camera` consumes `WorldPosition` + `GetWorldForward`/`GetWorldUp`, not scale). Organizational `Empty` parent containers **MUST use an identity transform** (`"position": [0, 0, 0]`, `"rotationEulerDeg": [0, 0, 0]`, `"scale": [1, 1, 1]`) unless you intentionally want to translate, rotate, or scale the entire group together as a local sub-assembly.
- **Visibility**: `"visible"` is **hierarchical (effective visibility)** — setting `"visible": false` on any parent object (including an `Empty` group) hides all of its descendants recursively across runtime instantiation (`LevelDataSystem.InstantiateVisuals`, `LevelDataSystem.IsObjectEffectivelyVisible`) and `BringEditor` (viewport rendering, point lights, particle emitters, picking, unselected wireframes, and dimmed descendant rows/eye icons in Hierarchy) while preserving each child's own local `"visible"` flag when the parent is shown again.
- **Validation, ordering & limits**:
  - `LevelDataSystem.TryLoadFromBytes` rejects out-of-range `"parentIndex"` (`< -1` or `>= objectCount`), self-parents, and parent cycles.
  - Place each `Empty` parent before its children and double-check 0-based `"parentIndex"` indices whenever inserting or reordering entries in `"objects"`.
  - Keep nesting shallow (1–2 levels; `BringEditor` caps hierarchy tree display at depth `<= 16`), and keep `"name"` within 60 UTF-8 bytes (`FixedString64`).

```json
{
  "schemaVersion": 1,
  "name": "Arena",
  "lookPresetPath": "assets/looks/arena.look.json",
  "objects": [
    { "name": "Environment", "parentIndex": -1, "kind": "Empty", "position": [0, 0, 0], "rotationEulerDeg": [0, 0, 0], "scale": [1, 1, 1] },
    { "name": "pillar_0", "parentIndex": 0, "kind": "GltfModel", "position": [10.5, 2.1, 4.3], "assetName": "models/arena_pillar" },
    { "name": "pillar_1", "parentIndex": 0, "kind": "GltfModel", "position": [4.4, 2.1, 10.5], "assetName": "models/arena_pillar" },
    { "name": "Lighting", "parentIndex": -1, "kind": "Empty", "position": [0, 0, 0], "rotationEulerDeg": [0, 0, 0], "scale": [1, 1, 1] },
    { "name": "light_core", "parentIndex": 3, "kind": "PointLight", "position": [0, 2.5, -5.0], "color": [0.15, 0.95, 1.0, 1.0], "lightRadius": 14, "lightIntensity": 3.0 },
    { "name": "Cameras", "parentIndex": -1, "kind": "Empty", "position": [0, 0, 0], "rotationEulerDeg": [0, 0, 0], "scale": [1, 1, 1] },
    { "name": "main_camera", "parentIndex": 5, "kind": "Camera", "position": [0, 11.5, 13.5], "rotationEulerDeg": [-40, 0, 0], "cameraProjection": "Perspective", "cameraFovOrOrtho": 52 }
  ],
  "colliders": [],
  "markers": []
}
```

---

## 4. Declarative UI Layouts (`.ui.json`)

Namespace: `BringEngine.Simulation.Ui` ([`UiLayoutAsset.cs`](../../src/BringEngine/Simulation/Ui/UiLayoutAsset.cs)).

- Supports both flat `nodes` + `parentIndex` and nested `root`/`children` JSON trees mapping directly to `UiNodeKind` and `UiStyle`.
- Includes optional root-level Canvas Scaler metadata: `"referenceWidth"` / `"referenceHeight"`, `"scaleMode"` (`ConstantPixelSize`, `Expand` *(default)*, `MatchWidthOrHeight`, `Shrink`), and `"scaleMatch"` (`[0..1]`, default `1.0` = height, `0.0` = width, `0.5` = log2-balanced). Existing `.ui.json` files omitting `"scaleMode"` / `"scaleMatch"` load cleanly with `Expand` + `1.0`. Drive at runtime with `UiSystem.ComputeScaledViewport(in asset, windowW, windowH, out float virtualW, out float virtualH)` + `CameraSystem.SyncOrthographicUI(ref world.Cameras, uiCam, virtualW, virtualH)`.
- Includes optional per-node UI shader metadata (100% backward compatible when omitted): node-level `"shader"` / `"textShader"` (`UiLayoutNodeData.ShaderName` / `TextShaderName`, resolving `"builtin/ui_rounded_panel"`, `"builtin/ui_sheen"`, `"builtin/ui_radial_fill"`, `"builtin/ui_gradient"`, or registered custom `.hlsl` keys at **0 GC** via `AssetSystem.TryFindShader`) and style-level `"shaderParams"` (4-element finite float array `[x, y, z, w]`) and `"blendMode"` (`"AlphaBlend"` | `"AlphaCutout"` | `"Additive"`). Register built-in UI shaders once at startup via `ShaderSystem.RegisterBuiltInUiShaders(in gpu, ref world.Assets)`. For HTML/CSS Flexbox importing into `.ui.json` + 9-slice `pack.json`, see [`31-html-ui-import-and-shaders.md`](31-html-ui-import-and-shaders.md).
- `UiLayoutSystem.CreateState(ref arena, in asset)` allocates persistent unmanaged runtime state (`UiLayoutState`) keyed by `StringId`.
- `UiLayoutSystem.Render(ref ui, in asset, ref state, in input, in world.Assets)` traverses the tree iteratively (**0 GC allocations per frame**) and drives immediate-mode `UiSystem`.
- Poll/mutate widgets cleanly with **0 GC**: `WasClicked`, `WasChanged`, `GetToggle`/`SetToggle`, `GetSlider`/`SetSlider`, `GetProgress`/`SetProgress`, `SetText`/`ClearTextOverride`, `TryGetTextInput`/`SetTextInput`.

---

## 5. External 2D Tilemap Importers: LDtk (`.ldtk`) & Tiled (`.tmj`)

Namespace: `BringEngine.Assets.Data` ([`TilemapImporters.cs`](../../src/BringEngine/Assets/Data/TilemapImporters.cs)).

- **`LdtkImporter.TryLoadFromFile` / `TryLoadFromBytes`**:
  - Parses multi-level `.ldtk` projects (`options.LevelIndex`) and standalone `.ldtkl` files.
  - Converts `IntGrid` layers (`intGridCsv`) into Bring Engine's Y-up `TileCollisionGrid` (`Solid`, `OneWayPlatform`, `Slope45UpRight`, `Slope45UpLeft`), ready for deterministic `TileCollisionSystem.MoveAndSlide2D`.
  - Extracts `Tiles`/`AutoLayer` visual placements (`TileVisualCellData`) and `Entities` + `fieldInstances` into `LevelMarkerData` + `LevelPropertyData`.
- **`TiledImporter.TryLoadFromFile` / `TryLoadFromBytes`**:
  - Parses Tiled JSON (`.tmj`, including nested `group` layers).
  - Decodes GID flip flags (`GidFlipHorizontal`, `GidFlipVertical`, `GidFlipDiagonal`), maps dedicated collision tile layers (`collision`/`colliders`/`solid` or `collision=true` property, falling back to the first tile layer) into Y-up `TileCollisionGrid`, and converts `objectgroup` entries into `LevelMarkerData`, `LevelColliderData` (`Box2D`/`Circle2D`), and `LevelPropertyData`.

---

## 6. Dev-Only Hot-Reload (`AssetWatchSystem`)

Namespace: `BringEngine.Core.Storage` ([`AssetWatchSystem.cs`](../../src/BringEngine/Core/Storage/AssetWatchSystem.cs)), handle: `AssetWatchHandle` (`Handles.cs`).

Follows Bring Engine's **Zone 1 Async Contract** (32-bit generational handle, quarantined `BringEngine.AssetWatcher` background thread, native ring-buffer mailbox, **0-GC `PollChanged`**, debounced atomic-save tolerance across Windows/Linux/macOS):

```csharp
AssetWatchState* watcher = alloc.Persistent.Alloc<AssetWatchState>(1, 64);
AssetWatchSystem.Start(watcher, ref alloc.Persistent, log: log);
AssetWatchHandle dirWatch = AssetWatchSystem.WatchDirectory(watcher, "assets", ".json", recursive: true);

// Each Logic frame (0 GC allocations):
while (AssetWatchSystem.PollChanged(watcher, out AssetWatchEvent ev))
{
    string path = ev.FullPath.ToString(); // Cold reload path only when a file actually changed
    ReloadChangedDataFile(path);
}

// Shutdown: ALWAYS stop watcher BEFORE LogSystem.Stop(log) and arena disposal!
AssetWatchSystem.Stop(watcher);
```

---

## 7. Minimal Engine Hooks for Embedding Bring Renderer in Tools

- **`PlatformSystem.PollEvents(ref win, ref input, &OnRawSdlEvent, userData)`** & **`PlatformSystem.SetWindowTitle(ref win, title)`** ([`SdlPlatform.cs`](../../src/BringEngine/Rendering/Platform/SdlPlatform.cs)): Zero-overhead unmanaged raw `SDL.Event` hook for forwarding OS events to tool UIs.
- **`BatchRenderer.SubmitRenderPacket(..., captureToOffscreen: false, measureGpuWithFence: false, presentToSwapchain: false, overrideTargetWidth: vpW, overrideTargetHeight: vpH)`** ([`BatchRenderer.cs`](../../src/BringEngine/Rendering/BatchRenderer.cs)): Renders directly into `gpu.SceneColorTexture` (`ColorTarget | Sampler`, zero CPU readback transfer buffer) at exact viewport panel dimensions without touching the swapchain.

---

## 8. Project Manifests (`.bproj`) & `BringProjectSystem`

Namespace: `BringEngine.Assets.Data` ([`ProjectFileData.cs`](../../src/BringEngine/Assets/Data/ProjectFileData.cs)).

Every Bring Engine game project can declare an Unreal-style root `<ProjectName>.bproj` UTF-8 JSON manifest (see [`src/ShowcaseGame/ShowcaseGame.bproj`](../../src/ShowcaseGame/ShowcaseGame.bproj), which dogfoods the canonical 3-folder layout end-to-end with `raw_assets/common/`, `assets/{scenes,looks,vfx,ui,shaders}/`, and `bundles/common.bpack`):

```json
{
  "schema_version": 1,
  "name": "Bring Arena",
  "engine_version": "0.19.1",
  "project_file": "ShowcaseGame.csproj",
  "game_exe": "",
  "startup_scene": "assets/scenes/arena.blevel.json",
  "default_workspace": "level",
  "editor_plugins": [
    "editor/MyGame.Editor/MyGame.Editor.csproj"
  ]
}
```

- **Unmanaged data struct (`BringProjectData`)**: `[StructLayout(LayoutKind.Sequential)]` struct (`SchemaVersion`, `Name`, normalized `EngineVersion` without leading `'v'`, `ProjectFile`, `GameExe`, `StartupScene`, `DefaultWorkspace` = `Level` | `Vfx` | `Ui`, plus optional `EditorPlugins` / `EditorPluginCount` holding up to `MaxEditorPlugins = 16` `.csproj` or `.dll` paths for Tier 2 C# editor plugins — managed via `TryAddEditorPlugin`, `GetEditorPlugin`, `ClearEditorPlugins`, and `BringProjectSystem.GetEditorPluginPaths`). Legacy v1 `AssetsDir` (`"assets_dir"`) and `RawAssetsDir` (`"raw_assets_dir"`) fields are **deprecated and ignored at runtime**: `TryLoadFromBytes` / `TryLoadFromFile` continue to tolerate them on read for v1 backwards compatibility, while `SerializeToUtf8` omits them (and omits `"editor_plugins"` when empty) so the canonical 3-folder layout (`raw_assets/`, `assets/`, `bundles/`) is the single source of truth.
- **Zero-reflection API (`BringProjectSystem`)**:
  - `NormalizeEngineVersion(raw)` / `IsValidEngineVersion(normalized)` / `FormatReleaseTag(version)` — normalizes `"v0.18.0"` / `" V1.2.3 "` to bare semver (`"0.18.0"`) or release tag (`"v0.18.0"`), validating path-safe characters (`[0-9A-Za-z._+-]`, no leading `.` or `..`) so `engine_version` can never perform path traversal when mapped to SDK/editor cache folders.
  - `TryLoadFromBytes` / `TryLoadFromFile` / `TryFindInDirectory` — parses UTF-8 JSON (tolerating optional BOM, comments, trailing commas, legacy v1 `assets_dir`/`raw_assets_dir`, and unknown future fields; deterministic `StringComparer.OrdinalIgnoreCase` scan for root `*.bproj`; when a corrupt `.bproj` is found, `TryFindInDirectory` returns `false` with `bprojPath` populated for diagnostics).
  - `SerializeToUtf8` / `SaveToFile` — writes indented UTF-8 JSON without BOM atomically via same-directory `.tmp` + move (omitting deprecated `assets_dir`/`raw_assets_dir`).
  - `TryResolveProjectPath` — cross-OS project-relative/absolute path resolution.
  - `IsPlatformRunnableFile` / `TryDetectGameExecutable` / `TryDetectGameCsproj` — verifies files are runnable on the current OS (`.exe` on Windows; non-library/non-data files with Unix `+x` on Linux/macOS/FreeBSD), resolves configured `game_exe` / `project_file` first (gracefully skipping foreign-OS binaries), then auto-scans `dist/` and current-OS RID subdirectories (`win-x64`/`win-arm64`, `linux-x64`/`linux-arm64`, or `osx-arm64`/`osx-x64`, skipping Bring tool binaries) or `src/*.csproj` / `src/*/*.csproj` (skipping engine/tool/test projects).
- **`BringHub` Integration**: Standalone desktop launcher (`BringHub`) uses `.bproj` manifests to list local game projects, pin each project's `engine_version`, download/cache matching prebuilt `BringEditor` release archives, and open projects directly by passing `<path>.bproj` to `BringEditor`.

---

## 9. `BringEditor` — Cross-Platform CoreCLR Visual Studio (`tools/BringEditor/`)

Launch directly from a `.bproj` file, project directory, or extracted SDK:

```bash
# Open a game directly by its .bproj manifest (positional argument)
BringEditor src/ShowcaseGame/ShowcaseGame.bproj

# Open BringEditor against a game project directory (auto-detects root *.bproj; launching with no args inside a project folder also auto-detects cwd *.bproj)
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- src/ShowcaseGame
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- --project src/ShowcaseGame

# Explicit CLI flags (--workspace, --open, --game-exe) always override .bproj defaults regardless of argument order
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- src/ShowcaseGame/ShowcaseGame.bproj --workspace vfx --open assets/vfx/hit_spark.vfx.json

# Open a primary level alongside one or more additive sub-scenes (Unity-style multi-scene editing)
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- --open assets/scenes/arena.blevel.json --add-scene assets/scenes/arena_props.blevel.json --add-scene assets/scenes/arena_lights.blevel.json

# Self-contained ReadyToRun publish for Windows (CLI or GUI WinExe), Linux, or macOS
dotnet publish tools/BringEditor/BringEditor.csproj -c Release -r win-x64   -o dist/editor-win-x64
dotnet publish tools/BringEditor/BringEditor.csproj -c Release -r win-x64 -p:BringEditorGui=true -o dist/editor-win-x64-gui
dotnet publish tools/BringEditor/BringEditor.csproj -c Release -r linux-x64 -o dist/editor-linux-x64
dotnet publish tools/BringEditor/BringEditor.csproj -c Release -r osx-arm64 -o dist/editor-osx-arm64

# Headless deterministic self-test & offscreen GPU verification (used by CI & visual QA)
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- --headless
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- src/ShowcaseGame/ShowcaseGame.bproj --headless
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- --verify-render --workspace level --out build/verify-editor

# Visual QA & style/layout CLI overrides (strictly in-memory during --headless / --verify-render)
dotnet run --project tools/BringEditor/BringEditor.csproj -c Release -- src/ShowcaseGame/ShowcaseGame.bproj --verify-render --verify-width 1600 --verify-height 900 --verify-out-name level_light.png --theme light --layout 2by3 --ui-scale 1.10 --density compact --verify-shot inspector
```
Supported override & QA flags:
- `--theme <graphite|obsidian|midnight|light|high-contrast>` — override theme preset
- `--layout <default|2by3|wide|tall|focused>` — override docking layout preset
- `--ui-scale <0.85..1.50>` — override live UI scale factor
- `--density <compact|default|comfortable>` — override spacing density preset
- `--verify-width <640..3840>` / `--verify-height <480..2160>` — offscreen capture resolution (default `1280×720`)
- `--verify-out-name <filename>` — sanitized output PNG basename inside `--out` (default `editor_verify.png`)
- `--verify-shot <default|inspector|preferences|palette|overlays-menu|hierarchy-collapsed|hierarchy-hidden>` — automated capture scenario for visual QA

### Prebuilt GitHub Release Archives (`bring-editor-<tag>-<rid>.zip`)
Every tagged code release in `.github/workflows/release.yml` publishes prebuilt, self-contained ReadyToRun `BringEditor` archives alongside `bring-sdk-<tag>.zip`, each bundling a matching sibling `BringPacker` single-file executable for instant zero-MSBuild asset packing:
- **`bring-editor-<tag>-win-x64.zip`**: Published with `-p:BringEditorGui=true` (`OutputType=WinExe` — no background console window on double-click), flat root containing `BringEditor.exe`, sibling `BringPacker.exe`, native DLLs (`SDL3.dll`, `SDL3_shadercross.dll`, `cimgui.dll`, etc.), `Shaders/`, `Fonts/THIRD_PARTY_LICENSES.txt`, and `editor-version.txt`.
- **`bring-editor-<tag>-linux-x64.zip`**: Flat root containing executable `BringEditor` (`+x`), sibling executable `BringPacker` (`+x`), native `.so` libraries, `Shaders/`, `Fonts/THIRD_PARTY_LICENSES.txt`, and `editor-version.txt`.
- **`bring-editor-<tag>-osx-arm64.zip`**: Flat root containing executable `BringEditor` (`+x`), sibling executable `BringPacker` (`+x`), native `.dylib` libraries, `Shaders/`, `Fonts/THIRD_PARTY_LICENSES.txt`, and `editor-version.txt`.

### Studio UI Architecture (`tools/BringEditor/UI/` & `Fonts/`)
- **Single-Pass SDL3 + Dear ImGui 1.92**: All chrome, panels, icons, 2D thumbnails, 9-slice guides, and overlays render inside `ImGuiSdl3GpuRenderer`'s existing single batched draw pass with zero extra GPU passes or runtime engine dependencies.
- **Embedded Open-Source Typography**: `Inter-Regular.ttf`, `Inter-SemiBold.ttf`, `JetBrainsMonoNL-Regular.ttf` (SIL OFL 1.1), and `lucide.ttf` (ISC/MIT) are embedded directly into `BringEditor` as `<EmbeddedResource>` streams (single-file ReadyToRun safe across all 3 OSes), and `Fonts/THIRD_PARTY_LICENSES.txt` (containing complete verbatim SIL OFL 1.1, ISC, and MIT license texts) is copied to build output and shipped alongside `BringEditor` release archives. Private-use glyph exclusion (`0xE000..0xF8FF`) on base text fonts ensures Lucide icons merge cleanly into all 3 fonts on ImGui 1.92's on-demand dynamic font atlas.
- **Unity 7-Inspired Studio Shell, Customization & Persistence (`EditorTheme`, `EditorPreferences`, `EditorShellChrome`, `EditorLayoutManager`, `EditorCommandPalette`, `EditorPreferencesWindow`, `EditorViewportOverlays`, `EditorIcons`, `EditorUi`)**:
  - **Themes, Live Scale, Density & Rounding**: Default **`Unity 7 Graphite`** palette (`#191919` chrome, `#383838` panel surface, `#3C3C3C` active tabs with 2px accent overline) plus **`Bring Obsidian`**, **`Midnight Slate`**, **`Light Studio`**, and **`High Contrast`** presets, custom accent swatches/RGB picker, configurable Playmode chrome tint, live non-compounding UI Scale (`85%–150%` + OS DPI sync via `SDL.GetWindowDisplayScale` and ImGui 1.92 dynamic font scaling), spacing density (`Compact` / `Default` / `Comfortable`), and corner rounding (`Sharp` / `Standard` / `Soft`).
  - **Customizable 3-Zone Main Toolbar & Interactive Status Bar (`EditorShellChrome`)**: Compact 34px top toolbar (`Workspace` switcher + `Save/Undo/Redo`, centered segmented `Play/Pause/Step` + `Pack`, right-side `Selection History`, `Ctrl+K` Quick Search pill, `Layout ▾` dropdown, `Preferences` gear, and `⋮` Customize Toolbar popover) and 22px bottom status bar (clickable latest Console log & severity chips, maximized-panel restore chip, optional shortcut helper bar, async Pack/Build progress bar, clickable Hot-Reload and Theme/Scale pills, viewport/FPS readout).
  - **Docking Layout Presets, Saved User Layouts & Panel Maximize (`EditorLayoutManager`)**: 5 built-in docking presets (`Default`, `2 by 3`, `Wide`, `Tall`, `Focused Viewport`), closable/reopenable panels under `Window`, non-destructive `Shift+Space` panel maximization, and named custom layouts saved/loaded via `ImGui.SaveIniSettingsToMemoryS()` / `LoadIniSettingsFromMemory()` while keeping `io.IniFilename = null`.
  - **Command Palette (`Ctrl+K` / `Ctrl+P`) & 2-Pane Preferences (`Ctrl+,`)**: Centered fuzzy-searching Command Palette across `All | Actions | Panels & Layouts | Objects | Assets | Themes`, plus searchable 2-pane `Preferences` window (`Appearance`, `Layout & Toolbar`, `Viewport & Overlays`, `General`, `Shortcuts`).
  - **Translucent Floating Viewport Overlays (`EditorViewportOverlays`)**: Reclaims the full vertical viewport canvas with collapsible floating overlays (Left Tools Rail, Top Tool Settings / Grid & Snap / View Options strip, Top-Right clickable Orientation Gizmo + `Persp`/`2D` toggle, Bottom-Left stats chip, and backtick `` ` `` Overlays Menu with `Default`/`Minimal`/`Clean Canvas` presets and opacity slider) with exact hit-rect guards so clicking overlays never leaks into scene picking.
  - **Per-User Persistence**: Interactive preferences and custom layouts persist atomically under `PlatformPaths.ResolveAppDataDirectory("BringEditor")` (`preferences.json` and `layouts/<name>.ini`). During `--headless` and `--verify-render`, `EditorPreferencesSystem` runs strictly in-memory (`persistToDisk: false`) and never reads or writes user AppData.
- **Two-Pane Asset Browser Scoped to Canonical Content Roots (`AssetBrowserPanel`, `EditorThumbnailCache`)**: Following an Unreal `Content/`-directory model, the Asset Browser mounts **strictly `assets/`** (authored `.blevel.json`, `.ui.json`, `.look.json`, `.vfx.json`, `.hlsl` shaders, tilemaps) and **`raw_assets/`** (source `.png`/`.jpg`, `.glb`/`.gltf`, `.rig2d.json`, `.ttf` fonts, `.hlsl` shaders) — excluding top-level compiled `bundles/` outputs and non-content folders (`build/`, `dist/`, scratch workspaces), while defensively ignoring any stray `.bpack` files via `TryClassify`. Inside `Refresh()` (zero per-frame disk I/O), it caches sorted, deduplicated typed asset lists and pre-built `EditorUi.AssetPickerCombo` option arrays (`Models`, atlased `SpriteRegions`, `StandaloneTextures`, `Rig2D`, `Vfx`, `Look`, `Tilemaps`, `Fonts`, and `Shaders` using engine shader keys). Features a single-row compact top bar (category selector, search, Refresh, `Two Column / One Column` toggle), resizable folder tree with zebra rows and recursive counts, clickable breadcrumbs, bottom selected-path footer with live **Thumbnail Size Slider** (`48–140px`, auto-switching cleanly to dense 1-column list view at `<= 52px`), and direct workspace actions (`+Level`, `9-Slice`, `VFX`, `UI` / `AssignToUi` for atlased sprites and `.ttf` fonts, `Set Look`). For `.png`/`.jpg`/`.jpeg` 2D assets, `EditorThumbnailCache` decodes at most 3 visible images per frame into aspect-preserving 96×96 RGBA8 LRU GPU thumbnails (128-entry VRAM cap) rendered over a dark alpha checkerboard, with 128×128 hover previews and exact pixel dimensions.
- **Severity-Filtered Console with Duplicate Collapse (`EditorConsoleLog`)**: Features severity counters/filters (`Info`/`Warn`/`Error`), duplicate-message collapse mode with repeat-count pills, zebra rows, context-menu copy, selected-entry detail footer, and direct jump-to-Console from the bottom Status Bar.
- **Hardcoded Multi-Bundle Async Pack & Smart Stale Detection (`EditorPackController`)**: Clicking **`Pack`** on the toolbar (or `Tools → Pack Assets`) requires the canonical `raw_assets/` folder, discovers every bundle subfolder `raw_assets/<bundle>/` (or single root `raw_assets/pack.json`), runs `BringPacker` asynchronously in the background (preferring a prebuilt sibling `BringPacker[.exe]` beside `BringEditor`, falling back to building `BringPacker.csproj` once when running from source across multiple bundles) to compile top-level **`bundles/<bundle>.bpack`** (ignored by hot-reload watching alongside `build/`, `dist/`, `bin/`, `obj/`), streams stdout/stderr into the **Console**, and refreshes the Asset Browser upon completion. An event-driven stale check (triggered on project open, window focus regain, Asset Browser refresh, 9-Slice `pack.json` save, hot-reload events, and pack completion — zero per-frame disk I/O) flips the toolbar button to amber **`Pack *`** with a stale-bundle tooltip whenever any bundle `.bpack` is missing, empty, or older than its `raw_assets/<bundle>/` files or directories. Clicking the active amber **`Packing...`** button cancels packing cleanly.
- **Visual Sprite 9-Slice & Pivot Editor (`SpriteSliceEditor`)**: Open via right-click (`Edit 9-Slice & Pivot (pack.json)...`) on any `.png`/`.jpg` asset or `Tools → Open Sprite Slice Editor...`. Displays the full-res sprite over an alpha checkerboard with draggable emerald 9-slice border lines (`Left`/`Bottom`/`Right`/`Top` in source pixels), draggable sky-blue pivot crosshair + 3×3 quick presets, `Auto 25%` / `Sym` / `0-Slice` reset controls, a live stretched 9-quad UV preview matching `BatchRenderer.EmitNineSliceSubQuads`, and atomic `.tmp` write directly into the bundle's `pack.json` (preserving all unrelated manifest keys).

### Three Focused Visual Workspaces
All three workspaces share **`EditorUi.AssetPickerCombo`** — an event-driven, narrow-inspector-safe dropdown with zero per-frame disk I/O, a `(None / Default)` clear entry, preserved custom/missing values (amber warning + tooltip without wiping), and optional adaptive right-side action buttons (`ImGui.CalcTextSize`).
1. **Zero-Build VFX & Look-Dev Live View (`--workspace vfx`, `VfxLookWorkspace`)**:
   - **Zero-Build Live HLSL Compilation & Hot-Reload (`PreviewStageAssets`)**: Selecting or editing a custom particle `.hlsl` (`ShaderVertexLayout.InstancedQuad`) or Post-FX `.hlsl` (`ShaderVertexLayout.FullscreenPostFx`) compiles on demand via `PreviewStageAssets.TryEnsureProjectShaderLoaded` and automatically recompiles live on disk save (`InvalidateProjectShaders` / `InvalidateProjectShaderIfAffected`) without rebuilding the game. Compile errors display an inline badge (`TryGetParticleShaderCompileError` / `TryGetPostFxShaderCompileError`) while safely falling back to the built-in shader.
   - **Compound Multi-Emitter Layers & Reusable `EditorVfxWidgets`**: Author single-emitter or compound `.vfx.json` v2 effects with up to **8 layers** (`VfxLayerData` with per-layer `Enabled` toggle and `LocalOffset`), editing HDR `ColorGradient8` (`DrawColorGradientEditor` with `0.0..8.0x` HDR Bloom intensity slider), 8-key `FloatCurve8` size/speed curves (`DrawFloatCurveEditor`), interactive flipbook atlas preview (`DrawFlipbookAtlasPreview`), and the playback/burst timeline (`DrawPlaybackTimeline`) — all shared via `BringEditor.Sdk.EditorVfxWidgets`.
   - **Playback, Scrubbing, Motion Paths & Scene Context**: Live **Time Scale** (`0.05x..2.0x`), **Auto-Replay** (with configurable cooldown interval for finite one-shot effects), **Deterministic Timeline Scrubbing** (`VfxLookWorkspace.ScrubToTime` → `VfxDataSystem.ReseedAndFastForwardCompound`), **Emitter Motion Paths** (`VfxMotionPathMode`: `Stationary`, `Orbit`, `Figure8`, `LinearSweep` with speed/radius controls to preview `RateOverDistance` trails), **`Scene Context` toggle** (`SceneContextEnabled`, rendering a project `.blevel.json` backdrop behind the live emitter), **`LayerMask` parity** (`VfxPresetData.LayerMask` editable as 32-bit hex without being overwritten by preview-stage `StageLayerMask` isolation), and live `SceneLighting` + `PostFxSettings` editing, saving `.vfx.json` and `.look.json`.
2. **Level / Scene Placement (`--workspace level`, `LevelWorkspace`)**: **`2D | 3D` Viewport Mode Toggle** (Level toolbar & `View` menu — `3D` perspective with `RMB+WASD/QE` fly, `Alt+LMB` orbit, `MMB` pan, wheel zoom, XZ ground grid, and full XYZ gizmo; `2D` orthographic facing `-Z` with 1:1 `RMB`/`MMB` XY drag pan, `RMB+WASD` / Arrow pan, clamped smooth wheel ortho-zoom, adaptive XY grid at `Z = 0`, 2D X/Y + XY-plane translate, Z-ring rotate, and X/Y scale gizmo, and `F` XY bounds framing), **Multi-Scene (Additive Sub-Scene) Hierarchy** (collapsible Objects/Colliders/Markers sections per loaded `.blevel.json` with shared disclosure chevrons and count pills; under `Objects`, every parent object with `>= 1` child at any nesting depth up to depth 32 has its own clickable disclosure chevron, double-click/context-menu collapse/expand, collapsed hidden-descendant count badge, aligned leaf slots, visible-row zebra striping, Expand/Collapse All toggle, `Up`/`Down`/`Left`/`Right` tree keyboard navigation, temporary search reveal of matching descendants without clobbering collapsed states, a cycle-guarded Inspector `Parent` dropdown, subtree-preserving `Move to Scene`, and child-promoting parent deletion), interactive gizmos (`W` Translate, `E` Rotate, `R` Scale + grid snap), **Size-Accurate Cross-Scene Picking & Wireframes** (parallel ortho & perspective ray picking selecting strictly by closest hit depth, and oriented selection wireframes matching `SpriteSize`/`SpritePivot`, loaded `Rig2DAssetData` `BoundsSize`/`OriginOffset`/`PixelsPerUnit`, and `Tilemap` bounds, plus 16:9 `Perspective` frustum and `Orthographic` frame wireframes for `LevelObjectKind.Camera` objects), **Inline Live VFX Playback** for selected `LevelObjectKind.ParticleEmitter` objects (`Play`/`Pause`, `1/60s` single-frame step, `Restart`, `Burst`, `Time Scale` `0.05x..2.0x` + `1x` reset, live layer/particle counts, and inline particle shader compile-error badges), **Asset Browser Drag-and-Drop (`BRING_ASSET_PATH`)** onto the Level Viewport (raycast placement onto ground / `Z = 0` plane with grid snap) and Inspector asset rows, custom typed marker properties + Tier 1 `.bschema.json` / Tier 2 plugin marker inspectors & scene gizmos (Section 11), `.ldtk`/`.tmj` tilemap preview import, **Kind-Filtered Object Asset Pickers** (hiding `AssetName`/`SecondaryAssetName` on `Empty`/`PointLight`/`Camera` and hiding `SecondaryAssetName` on non-`Rig2D` kinds; kind-filtered pickers for `GltfModel`, `Sprite` atlased+standalone with automatic `Simple` clamp on standalone, `Rig2D` + handle-cached `Clip / Skin` picker populated from loaded `Rig2DAssetData`, `ParticleEmitter` `.vfx.json` picker + guarded **`Open in VFX`** button with dirty-VFX guard, same-file focus, and corrupt-file rejection, `Text` `.ttf` fonts, and `Tilemap` `.ldtk`/`.tmj`), **Look Preset `.look.json` Picker & Open in Look-Dev** (with `CustomPostFxShaderName` parity and Asset Browser `Set Look`), and live lighting/Post-FX/VFX/tilemap sync, saving `.blevel.json`.
3. **UI Layout Designer (`--workspace ui`)**: Live `UiSystem` viewport with resolution presets (`1280×720`, `1920×1080`, `1280×800` Steam Deck, `2560×1080`, Custom), live **Canvas Scaler** (`Ref Width` / `Ref Height`, `Scale Mode`, and `Scale Match` in the Document Inspector driving `UiSystem.ComputeScaledViewport` + `CameraSystem.SyncOrthographicUI`, design picking, overlays, and HUD virtual-resolution readout), **Collapsible Multi-Level UI Tree** (per-parent disclosure chevrons at every nesting depth, collapsed hidden-descendant count pills, Expand/Collapse All toolbar button, visible-row zebra striping, `Up`/`Down`/`Left`/`Right` keyboard navigation, and temporary search reveal of matching descendants), kind-filtered pickers for atlased `AtlasRegionName` and `.ttf` `FontName` (shown on text widgets `Label`/`Button`/`Toggle`/`TextInput`, plus Asset Browser `UI` / `AssignToUi` action for atlased sprites, `.ttf` fonts, and `.hlsl` shaders), **Shaders & Blending** inspector (`Shader` picker listing the 4 `BuiltInUiShaders` + project `assets/shaders/*.hlsl` shaders compiled live on demand with `ShaderVertexLayout.InstancedQuad`, `Text Shader` picker for text widgets, `Blend Mode` combo, and `Shader Params` `X/Y/Z/W` with built-in parameter tooltips), **3×3 Visual Anchor Preset Picker** (`TopLeft..BottomRight` + `Flow` toggle) in the Inspector, **Viewport Anchor Pin & dashed offset overlay**, selection/clip/anchor bounds, `Interactive Preview` mode to test clicking widgets live, saving `.ui.json` (including layouts imported by `tools/BringUiImport/` — see [`31-html-ui-import-and-shaders.md`](31-html-ui-import-and-shaders.md)).

---

## 10. Authoring-First 3-Folder Game Structure & Hybrid Scene Convention (Mandatory for AI Game Agents)

Every new Bring Engine game MUST structure its folders using the clean **3-folder canonical layout** (`raw_assets/`, `assets/`, `bundles/`) and author its scenes in Bring Engine's serialized editor formats so the project can always be opened, inspected, and tweaked visually in `BringEditor`:

```text
<GameRoot>/
├── <GameName>.bproj          # startup_scene -> primary assets/scenes/*.blevel.json
├── raw_assets/               # REQUIRED canonical source media root (shown in Asset Browser; NEVER shipped)
│   └── <bundle>/             # e.g. common/, level1/ — each subfolder packs to bundles/<bundle>.bpack
│       └── pack.json         # 9-slice borders ("slice": [L,B,R,T]), pivots, atlas & font settings
├── assets/                   # REQUIRED canonical authored runtime content root (100% editable, shown in Asset Browser; shipped in dist/)
│   ├── scenes/               # *.blevel.json — every inspectable base game scene / stage / diorama
│   ├── ui/                   # *.ui.json — title, HUD shell, pause, settings, shop, victory/defeat layouts
│   ├── looks/                # *.look.json — directional lighting, shadows, fog, HDR bloom & tone-mapping presets
│   ├── vfx/                  # *.vfx.json — reusable particle emitter presets
│   ├── shaders/              # custom *.hlsl shaders
│   ├── audio/                # *.ogg / *.wav music & SFX
│   └── tuning.json           # gameplay balance parameters
├── bundles/                  # Compiled compressed *.bpack bundles emitted by Pack / BringPacker (generated; NOT mounted in Asset Browser; easy to .gitignore; shipped alongside assets/ in dist/)
│   └── <bundle>.bpack        # e.g. common.bpack, level1.bpack
└── src/                      # Simulation/ (deterministic rules) + View/ (loads authoring files + bundles + dynamic spawns)
```

### Canonical Asset Key Contract (Editor ↔ Runtime `.bpack` Parity)
- **Packed runtime keys** (`<bundle-rel-no-ext>` with `/` separators, honoring `pack.json` `name` overrides — matching `AssetPackBuilder.BuildPackFromDirectory` verbatim):
  - `LevelObjectKind.GltfModel`: `raw_assets/common/props/crate.glb` → `"props/crate"`.
  - **Strict Atlased vs. Standalone Split** (enforced identically by `AssetPackBuilder` and `BringEditor`):
    - **Atlased sprites (default, `"atlas": true` or omitted in `pack.json`)**: Packed into compressed atlas pages and registered **only** as `SpriteRegionData` (never in `TextureByName`), carrying 9-slice `slice` borders and `pivot` with atlas page sampler defaults (`ClampEdge=true`, linear filter). Referenced by `LevelObjectKind.Sprite`, `UiLayoutNodeData.AtlasRegionName`, `VfxPresetData.SpriteRegionName`, and `Rig2D` attachment part regions — e.g. `raw_assets/common/ui/panel.png` → `"ui/panel"` (or `pack.json` `"name"` override).
    - **Standalone textures (`"atlas": false` in `pack.json`)**: Packed as individual textures and registered **only** in `TextureByName` (never as `SpriteRegionData`; per-texture `wrap` and `nearest` sampler flags apply, while `slice`/`pivot` fields are ignored). Referenced by `VfxPresetData.TextureName` (e.g. `"textures/noise"`) or standalone `LevelObjectKind.Sprite` objects (inserted as `SpriteDrawMode.Simple`, never `Sliced`; cannot be bound as `UiLayoutNodeData.AtlasRegionName` or `Rig2D` attachment parts).
  - `LevelObjectKind.Rig2D`: compiled strictly from `*.rig2d.json` (`raw_assets/common/rigs/hero.rig2d.json` → `"rigs/hero"` with `.rig2d.json` stripped; raw `.brig` files pack as `RawBlob`, not `Rig2D`). Attachment part images resolve via atlased `SpriteRegionData` keys.
  - `LevelObjectKind.Text` / `UiLayoutNodeData.FontName`: `raw_assets/common/fonts/main.ttf` → `"fonts/main"` (or `pack.json` `fonts[].name` override matching exact bundle-relative `path` with `.ttf` extension).
- **Project-root-relative file paths** (`assets/...` with `/` separators):
  - `.look.json` (`LookPresetPath`), `.vfx.json` (`LevelObjectKind.ParticleEmitter` — pass `baseDir: "."` / project root to `LevelDataSystem.InstantiateVisuals`), `.ldtk`/`.tmj` tilemaps (`LevelObjectKind.Tilemap`), `.blevel.json`, and `.ui.json`.
- **3-Workspace Editor Parity & Legacy Fallback**: `BringEditor`'s `PreviewStageAssets` indexes `raw_assets/<bundle>/` + `pack.json` (plus raw-absent compiled `bundles/*.bpack` fallback, legacy `raw_assets/...` path fallback, and cross-bundle duplicate-key collision warnings) event-driven with zero per-frame disk I/O so 9-slice sprites/panels, `.ttf` SDF fonts, glTF models, `Rig2D` part regions, and VFX `SpriteRegionName`/`TextureName` preview identically across Level, VFX & Look-Dev, and UI workspaces. Inserting or assigning assets from the Asset Browser emits canonical packed keys automatically.

### Hybrid Authoring vs. Runtime Boundary
- **MUST live in serialized editor files (NEVER hardcoded as static entities in C#)**:
  - Base levels, arenas, rooms, tabletop stages, and title dioramas (`assets/scenes/*.blevel.json`: props, sprites, rigs, cameras, point lights, static colliders, and `LevelMarkerData` spawn/slot/trigger points, referencing `lookPresetPath`).
  - **Group scene `objects` by type under shared `Empty` parents**: In every `.blevel.json` `"objects"` array, collect same/similar object types under shared `"kind": "Empty"` parent containers with identity transforms via 0-based `"parentIndex"` (e.g., `Environment`, `Props`, `Characters`/`Rigs`, `VFX`, `Lighting`, `Cameras`, `WorldText`; see Section 3) rather than flat root lists, so scenes stay easy to navigate in `BringEditor`'s `Objects` hierarchy and easy to reason about. Keep static colliders and gameplay markers in their separate top-level `"colliders"` and `"markers"` arrays.
  - Lighting & Post-FX presets (`assets/looks/*.look.json`) and reusable particle presets (`assets/vfx/*.vfx.json`).
  - Static and shell UI screens (`assets/ui/*.ui.json` rendered at 0 GC via `UiLayoutSystem`).
  - `<GameName>.bproj` MUST point `startup_scene` to the real primary `.blevel.json` so double-clicking `<GameName>.bproj` opens the game's actual scene in `BringEditor`.
- **Keep in runtime code (`Simulation/` + `View/`)**:
  - Dynamic, per-tick, or procedural gameplay objects (projectiles, spawned enemy waves, roguelite hand cards, dynamic inventory rows, pooled damage numbers) — anchored to the serialized `LevelMarkerData` markers, `UiLayoutAsset` containers, and `.vfx.json` emitter presets.

### Unity-Style Multi-Scene (Additive Sub-Scene) Editing
- **Opening & Creating Sub-Scenes**: Pass repeatable `--add-scene <file>` flags on the CLI, use `File → Open Scene Additive...`, click `+Additive` beside any `.blevel.json` row in the **Asset Browser**, or create an empty sub-scene via `File → New Additive Scene` / `+ Scene` in the Hierarchy toolbar. Opening a file that is already loaded focuses the existing scene without duplicating it.
- **Active Scene & Isolated Runtime Scenes**: Every loaded scene owns its own isolated `SceneId` in `EngineWorld` and its own Undo/Redo stack and dirty flag. Newly added objects, Asset Browser inserts, tilemap imports, and viewport `LookPresetPath` lighting target the **Active Scene** (accented in the Hierarchy; switch via `Set Active` or the scene header right-click menu). Visible `PointLight` objects aggregate up to 4 active lights across all visible scenes (Active Scene prioritized first).
- **Per-Scene Visibility, Saving, Reloading & Unloading**: Each scene header in the Hierarchy provides `Set Active`, `Hide`/`Show` (hiding removes the scene's entities from `EngineWorld` and viewport overlays), `Save` / `Save Scene As...`, `Reload Scene` (via the scene header right-click menu), and `Unload` / `Clear` (immediately destroys its `SceneId` objects in `EngineWorld`). Use `File → Save All Scenes` (`Ctrl+Shift+S`) to save every dirty pathed scene immediately and prompt `Save As` sequentially for any unsaved dirty scenes.
- **Cross-Scene Picking & Reparenting**: Viewport ray picking selects items across all visible scenes and edits dirty only the owning scene. When multiple scenes are open, selecting an Object reveals a **`Move to Scene`** dropdown in the Inspector that moves the selected object and its entire descendant subtree (preserving internal `ParentIndex` links and committing Undo on both source and destination scenes).
- **Hot-Reload, Live Look/VFX/Tilemap Sync & Cache Invalidation**: `BringEditor` watches `assets/` and `raw_assets/` with `"*"` using `AssetWatchFlags.SkipBuildAndHiddenDirs` (and `SkipTopLevelBundlesAndBuild` on the fallback root watch, filtering out atomic temp/backup/swap/partial/IDE/OS noise such as `.tmp`, `.bak`, `~`, `.swp`, `.part`, `___jb_tmp___`, `___jb_old___`, `.DS_Store`, `Thumbs.db`, dotfiles/dotdirs, `bundles/`, `build/`, `dist/`, `bin/`, `obj/`, `node_modules/`) and automatically attaches watches via event-driven checks on focus regain, manual Asset Browser refresh, and Pack completion when `assets/` or `raw_assets/` is created after startup (zero per-frame disk I/O). External edits auto-reload any open clean `.blevel.json`, `.look.json`, `.vfx.json`, or `.ui.json` (logging a Console warning and preserving edits when dirty). Saving or externally editing a `.look.json` refreshes the **Active Scene**'s viewport lighting/Post-FX when it references that Look preset, while saving a `.vfx.json` across any save path (Save, Save As, Auto-Save, Save-before-action, Save & Quit) — or editing a `.vfx.json` or `.ldtk`/`.ldtkl`/`.tmj` tilemap externally — refreshes **all visible referencing scenes** in `LevelWorkspace` live without losing unsaved scene edits. External media edits (`.png`/`.jpg`/`.jpeg`/`.glb`/`.gltf`/`.ttf`/`.rig2d.json`/`pack.json`) immediately update `Pack *` stale status, invalidate changed `EditorThumbnailCache` entries (and stale-stamp thumbnails on focus regain with zero GPU leaks), sync slice/pivot-only `pack.json` changes in-place, and cleanly reload modified `PreviewStageAssets` across Level, VFX, and UI workspaces.

### Out-of-Process Play / Stop (`F5` / `Shift+F5`) & Live Console Streaming
- **Strictly Out-of-Process (`EditorPlayController`)**: `BringEditor` never loads game C# assemblies in-process. Clicking **`Play`** on the top menu bar (or pressing **`F5`**) runs the target game as a managed child process with redirected UTF-8 stdout/stderr streamed live into the **Console** panel (`[Build]` / `[Game]` prefixes, automatic error/warning highlighting, bounded queue drained on the UI thread).
- **Two Launch Modes (`Tools` menu)**:
  - **`Build & Play (Source .csproj)`** *(default)*: Runs `dotnet build <game.csproj> -c Release` asynchronously (UI stays responsive; amber **`Stop (Building...)`** button cancels anytime), then automatically runs `dotnet run --no-build --project <game.csproj> -c Release` on success — preventing stale `dist/` binaries during active C# iteration. Falls back to a runnable executable if no `.csproj` is found.
  - **`Launch Published Exe (dist/)`** *(auto-selected when `--game-exe <path>` is passed on CLI)*: Launches the configured/detected current-OS executable directly (checking `BringProjectSystem.IsPlatformRunnableFile`), falling back to `Build & Play` if no published executable exists.
- **Side-by-Side Defaults, Auto-Save & Auto-Pack Stale Bundles**:
  - **`Launch Windowed (--windowed)`** *(default ON)*: Appends `--windowed` (`-- --windowed` for `dotnet run`) so the game opens beside `BringEditor` instead of covering it in borderless fullscreen.
  - **`Auto-Save Pathed Docs on Play`** *(default ON)*: Saves all dirty authoring documents that already have a `FilePath` before launching without interrupting Play with Save-As modals.
  - **`Auto-Pack Stale Bundles on Play`** *(default ON, `Tools` menu)*: Before launching, checks `raw_assets/` for stale bundles (0 ms no-op when all `.bpack` files are up to date or when the project has no `raw_assets/`). When stale bundles exist, packs ONLY the stale bundle(s) asynchronously (showing an amber **`Stop (Packing...)`** button cancellable via click or `Shift+F5`), launches Play automatically on success, and aborts Play on pack error or cancel.
- **Clean Shutdown**: Clicking **`Stop`** / **`Restart`** or pressing **`Shift+F5`** (and closing `BringEditor`) terminates the entire child process tree cleanly so no orphaned build or game processes remain.

### Common Shortcuts & Workflows
- `Ctrl+K` / `Ctrl+P` — Open or toggle the Unity 7 Command Palette / Quick Search (`Actions`, `Panels & Layouts`, `Objects`, `Assets`, `Themes`).
- `Ctrl+,` — Open or toggle the searchable 2-pane `Preferences` window (`Appearance`, `Layout & Toolbar`, `Viewport & Overlays`, `General`, `Shortcuts`).
- `Shift+Space` — Maximize or restore the hovered/focused panel non-destructively inside the dock host.
- `` ` `` (Backtick) — Open the floating Viewport Overlays visibility & preset menu (`Default`, `Minimal`, `Clean Canvas`, opacity slider).
- `Ctrl+Shift+G` — Group the selected Level object under a shared identity-transform `Empty` parent container.
- `Ctrl+Shift+[` / `Ctrl+Shift+]` — Navigate Selection History Back / Forward (50-entry circular ring buffer across workspaces).
- `F5` — Play / Restart game (`EditorPlayController` — async `Build & Play` or `Published Exe`, with optional auto-save of pathed dirty documents and `--windowed` side-by-side launch).
- `Shift+F5` — Stop running game or cancel active `dotnet build`.
- `Ctrl+S` — Atomic save active document (in Level workspace, saves the selected item's owning scene or the Active Scene; triggers live hot-reload in any running game watching the directory via `AssetWatchSystem`).
- `Ctrl+Shift+S` — Save all dirty open level scenes (`File → Save All Scenes`), saving pathed scenes immediately and queuing `Save As` for unsaved dirty scenes.
- `Ctrl+Z` / `Ctrl+Y` — Snapshot Undo / Redo (up to 64 steps; targets the selected item's owning scene in Level workspace).
- `Q` / `W` / `E` / `R` — View-Orbit / Translate / Rotate / Scale viewport tool in Level workspace (`F` focuses selected).
- `File → Save Project (.bproj)` — Creates or updates `<ProjectName>.bproj` atomically (preserves existing manifest fields, updates `default_workspace`, updates `startup_scene` if a primary level is open inside `projectRoot`, fills `engine_version` only when blank, and auto-populates `project_file`/`game_exe` on initial creation).
- **Unsaved Changes Quit Guard**: Closing the window (`X` / `Alt+F4` / `Cmd+Q`) or choosing `File → Exit` quits immediately when all documents are clean, or prompts a Unity-style **Unsaved Changes** dialog listing all dirty Levels, VFX/Look presets, UI layouts, and open 9-Slice edits with **`Save & Quit`**, **`Don't Save`**, and **`Cancel`** (sequentially prompting `Save As` for new unpathed files before exiting).

---

## 11. Unity-Style Custom Editor Tooling (Schemas, C# Plugins & Drag-and-Drop)

`BringEditor` supports two tiers of game-specific studio extensions without compromising Bring Engine's zero-OOP/zero-ImGui runtime boundary:

### Tier 1 — Declarative Schemas (`assets/editor/*.bschema.json`, `EditorSchemaRegistry`)
Source: [`EditorSchemaRegistry.cs`](../../tools/BringEditor/Core/EditorSchemaRegistry.cs).

Drop `.bschema.json` files anywhere under `assets/editor/` (automatically hot-reloaded on save) to define custom inspectors and viewport gizmos with **zero C# compilation**:
- **`"target": "marker"`**: Binds to a `LevelMarkerData.Kind` (`"markerKind"`) to render a structured typed Inspector section (`float`, `int`, `bool`, `string`, `vec3`, `color`, `enum` with `"choices"`, `asset` with `"assetFilter"`, `"min"`/`"max"`/`"step"`, `"default"`, `"tooltip"`, plus one-click Reset to Defaults) and an optional 3D viewport `"gizmo"` (`WireSphere`, `WireBox`, `WireCone`, `WireCircle`, `Arrow`, or `Axis`) whose size/angle/length dynamically tracks marker properties (`radiusProperty`, `extentsProperty`, `angleProperty`, `lengthProperty`) and `"color"`.
- **`"target": "asset"`**: Binds to custom `assets/*.json` data files via `"extensions"` (longest suffix wins, e.g. `".wave.json"`) or exact `"fileNames"` (e.g. `"tuning.json"`), adding nested `"object"` and `"array"` (`"itemType"` / `"itemFields"`) support. Matched files surface under the Asset Browser's **`Custom`** category and open in a structured `CustomJsonAssetDocument` inspector with snapshot Undo/Redo, Fill Defaults, and atomic save.

```json
{
  "schemaVersion": 1,
  "id": "enemy_spawner",
  "title": "Enemy Spawner",
  "target": "marker",
  "markerKind": "EnemySpawner",
  "gizmo": {
    "shape": "WireSphere",
    "color": [1.0, 0.35, 0.2, 0.9],
    "radiusProperty": "spawnRadius",
    "radius": 2.5
  },
  "fields": [
    { "key": "enemyType", "label": "Enemy", "type": "enum", "choices": ["Slime", "Archer", "Boss"], "default": "Slime" },
    { "key": "spawnRadius", "label": "Spawn Radius", "type": "float", "min": 0.5, "max": 20.0, "default": 2.5 },
    { "key": "vfxPreset", "label": "Spawn VFX", "type": "asset", "assetFilter": ".vfx.json" }
  ]
}
```

### Tier 2 — C# Editor Plugins (`tools/BringEditor.Sdk/`, `EditorPluginHost`)
Sources: [`tools/BringEditor.Sdk/`](../../tools/BringEditor.Sdk/) & [`EditorPluginHost.cs`](../../tools/BringEditor/Core/EditorPluginHost.cs).

For rich custom studio windows, procedural validators, custom asset editors, or custom gizmos, reference **`tools/BringEditor.Sdk/BringEditor.Sdk.csproj`** (included in `bring-sdk-*.zip`) from a `.NET 10` class library (ships `BringEngine` + `Hexa.NET.ImGui` types) and annotate the assembly with `[assembly: BringEditorPlugin(typeof(MyPlugin))]`:

```csharp
using BringEditor.Sdk;
using BringEngine.Core.Math;
using Hexa.NET.ImGui;

[assembly: BringEditorPlugin(typeof(MyGameEditorPlugin), DisplayName = "My Game Tools", Version = "1.0.0")]

public static class MyGameEditorPlugin
{
    public static void Register(EditorPluginRegistry registry)
    {
        registry.RegisterWindow("my_tool", "Wave Designer", "Window/Wave Designer", ctx =>
        {
            ImGui.TextUnformatted($"Project: {ctx.ProjectRoot}");
            if (ImGui.Button("Refresh Scene"))
            {
                ctx.RequestSceneRefresh();
            }
        });

        registry.RegisterMarkerInspector("EnemySpawner", ctx =>
        {
            float radius = ctx.GetFloat("spawnRadius", 2.5f);
            if (ImGui.DragFloat("Radius", ref radius, 0.1f, 0.5f, 20f))
            {
                return ctx.SetFloat("spawnRadius", radius);
            }

            return false;
        });

        registry.RegisterSceneGizmo("spawner_rings", vp =>
        {
            foreach (EditorSceneMarkerInfo mk in vp.Markers)
            {
                if (mk.Kind == "EnemySpawner")
                {
                    vp.DrawWireCircleXZ(mk.Marker.Position, mk.GetFloat("spawnRadius", 2.5f), new ColorF(1f, 0.4f, 0.2f, 0.9f));
                }
            }
        });

        registry.RegisterCommand("my.validate", "My Game", "Validate All Spawners", "", ctx => ctx.LogInfo("Validation OK."));
        registry.RegisterAssetContextAction("my.inspect", "Inspect Custom JSON", p => p.EndsWith(".wave.json"), (ctx, p) => ctx.OpenAsset(p));
    }

    public static void Unregister()
    {
    }
}
```

- **`EditorPluginRegistry` Extension Points**:
  - `RegisterWindow(id, title, menuPath, onDraw, defaultOpen)` — dockable ImGui panels toggled via **`Window → Plugin Windows`** or `Ctrl+K`. Receives `EditorPluginContext` (`ProjectRoot`, `AssetsRoot`, `RawAssetsRoot`, `LogInfo`/`LogWarn`/`LogError`, `RequestSceneRefresh`, `RequestAssetBrowserRefresh`, `OpenAsset`, `PushUndoSnapshot`, `TryResolveProjectPath`).
  - `RegisterMarkerInspector(markerKind, onDraw)` — custom marker Inspector UI via `EditorMarkerInspectorContext` (`GetFloat`/`SetFloat`, `GetInt`/`SetInt`, `GetBool`/`SetBool`, `GetString`/`SetString`, `RemoveProperty`, `MarkModified`).
  - `RegisterAssetEditor(extension, EditorAssetEditorCallbacks)` — full custom asset editor (`OnLoad`, `OnSave`, `IsDirty`, `OnDraw`, `CaptureUndoSnapshot`, `RestoreUndoSnapshot`, `OnClose`, `EditorAssetEditorContext`).
  - `RegisterSceneGizmo(id, onDraw)` — custom Level viewport overlays via `EditorViewportContext` (`WorldToScreen`, `TryProjectClippedSegment`, `DrawLine`, `DrawWireCircle`/`DrawWireCircleXZ`, `DrawWireSphere`, `DrawWireBox`, `DrawWireCone`, `DrawArrow`, `DrawAxisTriad`, `DrawLabel`, plus `Markers` & active selection).
  - `RegisterCommand(id, category, label, shortcutHint, onExecute)` — surfaced directly in the `Ctrl+K` Command Palette.
  - `RegisterAssetContextAction(id, label, canApply, onExecute)` — custom right-click actions in the Asset Browser.
  - Shared ImGui VFX authoring widgets are also available to plugins via `BringEditor.Sdk.EditorVfxWidgets` (`DrawFloatCurveEditor`, `DrawColorGradientEditor`, `DrawPlaybackTimeline`, `DrawFlipbookAtlasPreview`).
- **Declaration, Strict Project-Root Containment, Collectible Hot-Reload & Fault Isolation**:
  - Declare relative `.csproj` or `.dll` paths in `.bproj` `"editor_plugins"` (up to `16`), or place built `*.Editor.dll` files under `<projectRoot>/editor/` (auto-discovered by default).
  - **Strict project-root containment**: Every `.bproj` `"editor_plugins"` entry MUST resolve strictly inside the open project root. Rooted/absolute/UNC paths, `../` traversals escaping the project root, and symlinks resolving outside the project root are rejected with `EditorPluginStatus.LoadFailed` without running `dotnet build` or loading the assembly.
  - `EditorPluginHost` shadow-copies plugin assemblies to temporary folders (keeping source `.dll` files unlocked on Windows) and loads them inside a collectible `AssemblyLoadContext` (`isCollectible: true`) for clean unload/reclaim on reload or shutdown.
  - Rebuilt `.dll` assemblies hot-reload automatically; `.cs`/`.csproj` edits flag pending source changes — click **`Reload Schemas & Plugins`** in `Preferences → General → Editor Extensions & Plugins` or run **`Reload Editor Schemas & Plugins`** from `Ctrl+K` (or set `AutoRebuildCsprojOnSourceChange`).
  - Every plugin callback is wrapped in per-plugin exception isolation: a throwing plugin transitions to `EditorPluginStatus.Faulted` with its error logged to Console and Preferences without crashing `BringEditor` or affecting other plugins.

### Asset Browser → Level Viewport & Inspector Drag-and-Drop (`BRING_ASSET_PATH`)
- Dragging any item from `AssetBrowserPanel` publishes the ImGui drag-drop payload **`AssetBrowserPanel.DragDropPayloadType`** (`"BRING_ASSET_PATH"`, UTF-8 project-relative path).
- **Level Viewport drop**: Raycasts into the active 3D ground plane (`Y = 0`) or 2D plane (`Z = 0`) with grid-snap support and live drop-preview position, instantiating the dropped asset (`GltfModel`, `Sprite`, `Rig2D`, `ParticleEmitter`, `Tilemap`, etc.) into the Active Scene.
- **Inspector field drop**: Dropping onto compatible Inspector asset rows validates `AssetCategory` (e.g., models, sprites, rigs, `.vfx.json`, `.look.json`, `.ttf`, `.ldtk`/`.tmj`) and assigns the canonical packed key or project-relative path automatically.

---

## 12. Multi-Monitor Tear-Off (`EnableMultiViewport`)

Sources: [`EditorPreferences.cs`](../../tools/BringEditor/Core/EditorPreferences.cs), [`ImGuiSdl3Input.cs`](../../tools/BringEditor/ImGui/ImGuiSdl3Input.cs), [`ImGuiSdl3GpuRenderer.cs`](../../tools/BringEditor/ImGui/ImGuiSdl3GpuRenderer.cs).

- **Opt-In Preference**: Enable **`Multi-Monitor Tear-Off (Viewports)`** under **`Preferences → General`** (`EditorPreferencesData.EnableMultiViewport`, persisted as `"enableMultiViewport"` in `preferences.json`; defaults to **`false`**). Restart `BringEditor` after toggling to activate or deactivate tear-off OS windows.
- **Shared `SDL_GPUDevice` Architecture**: When active, `ImGuiSdl3Input.Initialize(win.Window, enableMultiViewport: true)` enables `ImGuiConfigFlags.ViewportsEnable` and registers SDL3 platform viewport callbacks + live connected-display bounds (`UpdateMonitors()`), while `ImGuiSdl3GpuRenderer.RegisterMultiViewportCallbacks()` / `RenderPlatformWindows()` claims each torn-off secondary OS window onto the **same `SDL_GPUDevice`** (`SDL.ClaimWindowForGPUDevice`), caches swapchain-format pipelines, and syncs present modes.
- **Automatic Safety Gates**: Multi-viewport is strictly gated off in `--headless`, `--verify-render` (offscreen capture), null-window initialization, and video drivers that lack global window positioning (`wayland`, `dummy`, `offscreen`, `emscripten`, `android`, `uikit`, `kmsdrm`). Supported desktop drivers: **Windows**, **macOS (Cocoa)**, and **Linux X11** (live capability status is displayed in `Preferences → General`).
