# Agent Guide 30 — Multi-Touch Input, TUIO 1.1 UDP Bridge & Multi-Display Projector Targeting

> **Scope**: Native SDL3 multi-touch input (`InputState` / `InputSystem` / `PlatformSystem`), zero-GC Zone-1 TUIO 1.1 / OSC 1.0 UDP tracking (`TuioSystem` + `TuioReceiverHandle`), and multi-display monitor/projector targeting (`PlatformSystem` + `DisplayInfo`) for touchscreens, interactive walls/floors, LiDAR trackers, tangible tables, and dual-monitor kiosks.

---

## 1. Native SDL3 Multi-Touch (`InputState`, `InputSystem`, `PlatformSystem`)

Namespaces:
- `BringEngine.Simulation.Input` ([`InputState.cs`](../../src/BringEngine/Simulation/Input/InputState.cs)) — 100% unmanaged, zero-SDL, headless-safe.
- `BringEngine.Rendering.Platform` ([`SdlPlatform.cs`](../../src/BringEngine/Rendering/Platform/SdlPlatform.cs)) — Main-Thread SDL3 event pump.

### Data Types & Capacity
- **`InputState.MaxTouchPoints = 32`**: Stored inline inside `InputState.Touches` (`[InlineArray(32)] TouchPointBuffer`) alongside `InputState.TouchCount` (`int`) and `InputState.ActiveTouchCount` (`readonly int`, counts held-down contacts with `IsDown == true` only). Zero pointers and 0 GC so `InputState` copies atomically by value across the 2-thread pipeline.
- **`TouchPhase : byte`**: `None = 0`, `Began = 1`, `Moved = 2`, `Stationary = 3`, `Ended = 4`, `Cancelled = 5`.
- **`TouchSource : byte`**: `Unknown = 0`, `SdlTouch = 1`, `Tuio = 2`, `Synthetic = 3`.
- **`TouchPoint`** (`[StructLayout(LayoutKind.Sequential)]`):
  - Identity: `long TouchDeviceId`, `long FingerId`
  - Backing-pixel coordinates (top-left origin, matching `InputState.MouseX`/`MouseY` and `CameraSystem.ScreenToWorldRay`): `float X`, `float Y`, `float PrevX`, `float PrevY`, `float DeltaX`, `float DeltaY`
  - Contact metadata: `float Pressure` (sanitized to finite `[0..1]`), `TouchPhase Phase`, `TouchSource Source`, `byte Active`
  - Convenience properties: `IsActive` (`Active != 0`), `IsDown` (`Began | Moved | Stationary`), `IsEndedOrCancelled` (`Ended | Cancelled`).

### Query & Mutation API (`InputState` & `InputSystem`)
Every mutation method on `InputState` also has a stateless static wrapper on `InputSystem` (`UpsertTouch`, `EndTouch`, `ClearTouches`, `ClearTouchesBySource`, `TryGetTouch`, `ApplyFocusLost`):

| Method | Behavior (All 0 GC) |
|---|---|
| `GetTouch(int index)` | Dense lookup `0..TouchCount - 1`; returns `default` (`Active == 0`) if out of range. |
| `TryGetTouch(long touchDeviceId, long fingerId, out TouchPoint touch)` | Finds a contact across all readable slots this frame, including 1-frame `Ended`/`Cancelled` edges. |
| `UpsertTouch(long touchDeviceId, long fingerId, float x, float y, float pressure = 1f, TouchSource source = TouchSource.Synthetic)` | Sanitizes non-finite `x`/`y` to `0f` and `pressure` to `[0..1]`. Inserts a new `TouchPhase.Began` contact (`PrevX = X`, `PrevY = Y`, `Delta = 0`), or updates an active contact (`DeltaX = X - PrevX`, `DeltaY = Y - PrevY`, keeps `Began` if started this frame else `Moved`). If a same-frame `Ended`/`Cancelled` slot matches `(touchDeviceId, fingerId)`, starts a fresh `Began` contact in place. Returns `false` if all `32` slots are full. |
| `EndTouch(long touchDeviceId, long fingerId, float x, float y, bool cancelled = false)` | Marks an active contact `TouchPhase.Ended` (or `Cancelled` when `cancelled: true`), zeroes `Pressure`, updates final `X`/`Y`/`DeltaX`/`DeltaY`, and keeps it readable for the rest of the frame. Returns `false` if not found or already ended/cancelled. |
| `ClearTouches()` | Immediately zeroes all touch slots and resets `TouchCount = 0`. |
| `ClearTouchesBySource(TouchSource source)` | Immediately removes and compacts contacts matching `source` while preserving order and state of all other sources (e.g., clearing `TouchSource.Tuio` without disturbing `TouchSource.SdlTouch`). |

### Frame Compaction, Focus Loss & SDL3 Mapping
- **`InputState.BeginFrame()`**: Compacts out `Active == 0`, `None`, `Ended`, and `Cancelled` entries, zeroes trailing slots, updates `TouchCount`, and transitions every surviving held contact to `TouchPhase.Stationary` with `PrevX = X`, `PrevY = Y`, `DeltaX = 0`, `DeltaY = 0`.
- **`InputState.ApplyFocusLost()` / `InputSystem.ApplyFocusLost(ref input)`**: Called automatically by `PlatformSystem.PollEvents` on `SDL.EventType.WindowFocusLost`. Transitions every active (`Began`/`Moved`/`Stationary`) contact to `TouchPhase.Cancelled` with `Pressure = 0f` for **one frame** so gameplay/UI can release grabs cleanly before the next `BeginFrame()` compacts them away.
- **SDL3 platform mapping (`PlatformSystem.PollEvents`)**:
  - `FingerDown` / `FingerMotion` → `PlatformSystem.ScaleNormalizedToPixel(ev.TFinger.X, ev.TFinger.Y, win.PixelWidth, win.PixelHeight, out float tx, out float ty)` → `input.UpsertTouch(touchId, fingerId, tx, ty, ev.TFinger.Pressure, TouchSource.SdlTouch)`.
  - `FingerUp` / `FingerCanceled` → `ScaleNormalizedToPixel(...)` → `input.EndTouch(touchId, fingerId, tx, ty, cancelled: type == SDL.EventType.FingerCanceled)`.
  - `PlatformSystem.ScaleNormalizedToPixel(nx, ny, pixelW, pixelH, out px, out py)` sanitizes NaN/Inf to `0f`, clamps normalized coordinates to `[0..1]`, and multiplies by `pixelW`/`pixelH` (`0f` if dimension `<= 0`).

### Deterministic Headless Synthetic Touch Testing
Because `InputState` has zero SDL3 dependencies, test multi-finger gestures and focus-loss cancellation deterministically in `--headless` runs:

```csharp
using BringEngine.Simulation.Input;

InputState input = default;

// Frame 1: two fingers touch down
input.BeginFrame();
InputSystem.UpsertTouch(ref input, touchDeviceId: 1, fingerId: 10, x: 320f, y: 240f, pressure: 0.8f);
InputSystem.UpsertTouch(ref input, touchDeviceId: 1, fingerId: 11, x: 960f, y: 240f, pressure: 0.6f);
// Both contacts have Phase == TouchPhase.Began, Source == TouchSource.Synthetic, ActiveTouchCount == 2

// Frame 2: finger 10 drags right; finger 11 stays still (Stationary)
input.BeginFrame();
InputSystem.UpsertTouch(ref input, touchDeviceId: 1, fingerId: 10, x: 360f, y: 255f, pressure: 0.9f);
// finger 10: Phase == Moved, DeltaX == 40f, DeltaY == 15f
// finger 11: Phase == Stationary, DeltaX == 0f, DeltaY == 0f

// Frame 3: finger 10 lifts (readable as Ended for 1 frame); window focus loss cancels finger 11
input.BeginFrame();
InputSystem.EndTouch(ref input, touchDeviceId: 1, fingerId: 10, x: 360f, y: 255f, cancelled: false);
InputSystem.ApplyFocusLost(ref input);
// finger 10: Phase == Ended; finger 11: Phase == Cancelled; ActiveTouchCount == 0, TouchCount == 2

// Frame 4: BeginFrame compacts Ended/Cancelled contacts automatically
input.BeginFrame();
// TouchCount == 0, ActiveTouchCount == 0
```

---

## 2. Zero-GC Zone-1 TUIO 1.1 / OSC 1.0 UDP Receiver (`TuioSystem`)

Namespaces:
- `BringEngine.Networking` ([`TuioSystem.cs`](../../src/BringEngine/Networking/TuioSystem.cs))
- `BringEngine.Core.Handles` ([`Handles.cs`](../../src/BringEngine/Core/Handles/Handles.cs)) — `TuioReceiverHandle`

`TuioSystem` bridges external interactive-wall/floor LiDAR trackers, optical IR cameras, and tangible tabletops over UDP using Bring Engine's **Zone-1 Async Contract** (pure `.NET 10` `Socket` UDP, zero third-party NuGet dependencies, zero SDL3 dependency, 0 GC bytes/packet, 0 GC bytes/frame):
- **32-bit Generational Handles (`TuioReceiverHandle`)**: Multiple concurrent receivers per `TuioState` (`TuioState.DefaultMaxReceivers = 8`, clamped to `[1..32]`). Stale/stopped handles fail safely (`false` / `0`).
- **Quarantined Background UDP Thread**: Each active receiver owns a dedicated `BringEngine.TuioReceiver` thread reading datagrams into a 64-byte aligned native buffer (`MaxPacketBytes = 65536`, tracked via `NativeMemoryTracker`) and publishing committed TUIO frames into a 4-slot native ring-buffer snapshot mailbox.
- **Supported TUIO 1.1 / OSC 1.0 Profiles**:
  - Big-endian OSC 1.0 single messages and nested `#bundle` packets (`MaxBundleDepth = 8`). Every packet passes a strict read-only bounds/type-tag validation pass before any state mutation; malformed packets increment `TuioStats.MalformedPackets` without corrupting staged or committed state.
  - **`/tuio/2Dcur`** (`TuioCursor`, up to `MaxCursors = 64`): `SessionId`, `X`, `Y`, `VelocityX`, `VelocityY`, `Acceleration`.
  - **`/tuio/2Dobj`** (`TuioObject`, up to `MaxObjects = 64`): `SessionId`, `ClassId`, `X`, `Y`, `Angle`, `VelocityX`, `VelocityY`, `RotationVelocity`, `Acceleration`, `RotationAcceleration`.
  - Sub-commands: `source` (stored in `TuioStats.Source` as `FixedString64`), `alive`, `set` (supports both `'f'` float32 and `'d'` float64), and `fseq` (per-profile signed wraparound-safe ordering; stale out-of-order frames increment `DroppedStaleFseq` and discard staged data; `fseq == -1` commits immediately per TUIO 1.1 spec; stationary `alive` points without a fresh `set` retain their previous sample).

### Zone-1 Lifecycle & Mandatory Shutdown Order
> [!IMPORTANT]
> Always call `TuioSystem.Shutdown(ref tuioState)` **BEFORE** `LogSystem.Stop(log)` and **BEFORE** disposing the `LinearArena` passed to `TuioSystem.Init`. `Shutdown` closes all UDP sockets, joins all `BringEngine.TuioReceiver` threads, frees all tracked native receiver runtimes (`NativeMemoryTracker.LiveBytes == 0`), and writes final receiver stats to `LogSystem`.

```csharp
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Networking;
using BringEngine.Simulation.Input;

// 1. Startup (slot metadata lives in Persistent LinearArena; automatic rollback on OOM)
TuioState tuio = default;
TuioSystem.Init(ref tuio, ref engAlloc.Persistent, log: log, maxReceivers: TuioState.DefaultMaxReceivers);

// 2. Start one or more UDP receivers (port = 3333 default, or 0 for OS ephemeral port)
TuioConfig cfg = TuioConfig.Default; // or TuioConfig.Loopback for 127.0.0.1-only local bridges
TuioReceiverHandle wallRx = TuioSystem.StartReceiver(ref tuio, port: TuioSystem.DefaultPort, in cfg);
bool active = TuioSystem.IsActive(in tuio, wallRx);
ushort boundPort = TuioSystem.GetBoundPort(in tuio, wallRx);

// 3. Per-frame TUIO poll & bridge (0 GC):
// - In 2-thread pipelined games (EnginePipelineSystem): call Poll + ApplyToInput on the persistent
//   Main-Thread `mainInput` right after `PlatformSystem.PollEvents(ref window, ref mainInput)` at the
//   quiescent frame barrier (BEFORE snapshotting `PipelineFrameInput.Input = mainInput`), so Logic Thread
//   reads unified `world.Input.Touches` without overwriting prior TUIO contact history each frame.
// - In single-threaded or headless loops: call Poll + ApplyToInput right after `input.BeginFrame()`.
bool hasNewTuioFrame = TuioSystem.Poll(ref tuio, wallRx);

// Project /tuio/2Dcur cursors directly into persistent InputState.Touches as TouchSource.Tuio (0 GC)
int activeTuioTouches = TuioSystem.ApplyToInput(
    in tuio,
    wallRx,
    ref mainInput,
    window.PixelWidth,
    window.PixelHeight);

// Optional: inspect raw /tuio/2Dcur cursors, /tuio/2Dobj fiducials, or receiver diagnostics (0 GC)
Span<TuioCursor> cursors = stackalloc TuioCursor[TuioSystem.MaxCursors];
int curCount = TuioSystem.GetCursors(in tuio, wallRx, cursors);
Span<TuioObject> objects = stackalloc TuioObject[TuioSystem.MaxObjects];
int objCount = TuioSystem.GetObjects(in tuio, wallRx, objects);
TuioStats stats = TuioSystem.GetStats(in tuio, wallRx);

// 4. Stopping an individual receiver (StopReceiver and Release are aliases; idempotent)
// TuioSystem.StopReceiver(ref tuio, wallRx); // or TuioSystem.Release(ref tuio, wallRx);

// 5. Shutdown (MUST run before LogSystem.Stop(log) and engAlloc.Dispose())
TuioSystem.Shutdown(ref tuio);
```

### Coordinate Calibration (`TuioConfig`)
`TuioConfig` calibrates sensor space directly on incoming `/tuio/2Dcur` and `/tuio/2Dobj` samples before committing snapshots:

| Field | Default | Purpose |
|---|---|---|
| `BindLoopbackOnly` | `0` (`1` on `TuioConfig.Loopback`) | `0` binds `0.0.0.0` (LAN sensors/LiDAR); `1` binds `127.0.0.1` only. |
| `MinX`, `MinY`, `MaxX`, `MaxY` | `0f`, `0f`, `1f`, `1f` | Region-of-Interest (ROI) crop remapping `[Min..Max] → [0..1]` (scales velocities by `1/span`; degenerate `Max - Min <= 1e-6f` safely falls back to `[0..1]`). |
| `SwapXY` | `0` | Swaps `X`↔`Y` and `VelocityX`↔`VelocityY` (rotated portrait/vertical sensors); transforms `TuioObject.Angle` and angular rates consistently. |
| `FlipX`, `FlipY` | `0`, `0` | Mirrors horizontal (`1 - x`, `-vx`) or vertical (`1 - y`, `-vy`) axes (ceiling/rear projectors or Y-up sensors); transforms `TuioObject.Angle` and angular rates consistently. |
| `ClampToUnitRect` | `1` | Clamps calibrated `X`/`Y` to `[0..1]` after crop/swap/flip. |

**Exact calibration pipeline order**: `NaN/Inf → 0f` sanitize → ROI crop (`[Min..Max] → [0..1]`) → `SwapXY` → `FlipX`/`FlipY` → optional `ClampToUnitRect`. Passing an all-zero `default(TuioConfig)` is normalized automatically to `TuioConfig.Default` (`ClampToUnitRect = 1`, `[0..1]`). Always initialize partial `TuioConfig` overrides from `TuioConfig.Default`, `TuioConfig.Loopback`, or `new TuioConfig { ... }` (never `default(TuioConfig)` followed by mutating a single field, which leaves `ClampToUnitRect == 0`).

### Multi-Receiver & SDL Touch Coexistence (`DefaultTouchDeviceId`)
- `TuioSystem.DefaultTouchDeviceId = 0x5455_494F_0000_0000L` (`"TUIO" << 32`).
- `TuioSystem.GetDefaultTouchDeviceId(TuioReceiverHandle handle)` returns `DefaultTouchDeviceId | handle.Raw`.
- When calling `TuioSystem.ApplyToInput(in tuio, handle, ref input, pixelW, pixelH, touchDeviceId: 0)`, `touchDeviceId == 0` automatically resolves to `GetDefaultTouchDeviceId(handle)`:
  - Multiple concurrent TUIO receivers (e.g., dual stitched LiDAR sensors on ports `3333` and `3334`) receive distinct device IDs and never overwrite each other's session IDs.
  - Native touchscreen contacts (`TouchSource.SdlTouch`) and synthetic contacts (`TouchSource.Synthetic`) remain completely untouched.
  - Calling `ApplyToInput` every frame after `input.BeginFrame()` / `Poll()` preserves `TouchPhase.Stationary` when pixel coordinates are unchanged, emits `TouchPhase.Moved` when coordinates change, and transitions vanished `alive` cursors to a 1-frame `TouchPhase.Ended` release edge.
  - Note: `TuioSystem` holds up to `MaxCursors = 64` per receiver while `InputState` caps total unified contacts across all sources at `InputState.MaxTouchPoints = 32`. If you need more than 32 simultaneous blobs, read `TuioSystem.GetCursors(...)` directly in addition to or instead of `ApplyToInput`.

### Pure Deterministic Headless Parsing (`ProcessPacket`)
Drive the exact same binary OSC/TUIO decoder without opening UDP sockets or spawning threads in `--headless` tests and deterministic replays:

```csharp
TuioParserState parser = default;
TuioConfig cfg = new TuioConfig
{
    MinX = 0.1f, MaxX = 0.9f,
    MinY = 0.0f, MaxY = 1.0f,
    FlipX = 1,
    ClampToUnitRect = 1,
};

// Feed recorded or synthesized OSC 1.0 / TUIO 1.1 UDP datagram bytes (0 GC)
bool committed = TuioSystem.ProcessPacket(ref parser, datagramBytes, in cfg);
if (committed)
{
    // Project directly into InputState (or call GetCursors / GetObjects / GetStats)
    TuioSystem.ApplyToInput(in parser, ref input, pixelWidth: 1920, pixelHeight: 1080);
}

// Clear parser state between test runs
TuioSystem.ResetParser(ref parser);
```

`TuioSystem.ApplyCursorsToInput(ReadOnlySpan<TuioCursor> cursors, ref InputState input, int pixelWidth, int pixelHeight, long touchDeviceId = 0)` is also available when you want to project custom-filtered or merged cursor spans into `InputState` with 0 GC.

### Interactive 3D Wall Example (`InputState.Touches` + `CameraSystem.ScreenToWorldRay`)
Because both native SDL3 touchscreens (`TouchSource.SdlTouch`) and TUIO trackers (`TouchSource.Tuio`) write backing-pixel coordinates into `InputState.Touches`, a single View/Logic loop handles both identically with 0 GC.

> [!IMPORTANT]
> **2-Thread Pipeline & Fixed-Timestep Rules**:
> - In 2-thread pipelined games (`EnginePipelineSystem`), `world.Input = frameIn.Input` overwrites `world.Input` every frame from the Main Thread's `mainInput`. Always call `TuioSystem.Poll` + `TuioSystem.ApplyToInput(..., ref mainInput, window.PixelWidth, window.PixelHeight)` on the persistent `mainInput` right after `PlatformSystem.PollEvents(ref window, ref mainInput)` at the quiescent frame barrier (before snapshotting `PipelineFrameInput.Input = mainInput`). Calling `ApplyToInput` on `world.Input` inside the Logic Thread would wipe prior TUIO contacts each frame and break `Began`/`Moved`/`Stationary`/`Ended` transitions and deltas.
> - In single-threaded or headless loops, call `TuioSystem.Poll` + `TuioSystem.ApplyToInput` right after `input.BeginFrame()`.
> - Note on `TickInputLatch`: `TickInputLatchSystem.ConsumeTick` passes `InputState.Touches` through unchanged across multi-tick frames; process 1-frame `TouchPhase.Began`/`Ended`/`Cancelled` edges once per frame (or guard them on fixed tick `0`) so multi-tick catch-up frames do not double-fire touch edges.

```csharp
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Networking;
using BringEngine.Rendering.Platform;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.World;

// Main Thread frame barrier (before snapshotting PipelineFrameInput.Input = mainInput):
// PlatformSystem.PollEvents(ref window, ref mainInput);
// TuioSystem.Poll(ref tuio, wallRx);
// TuioSystem.ApplyToInput(in tuio, wallRx, ref mainInput, window.PixelWidth, window.PixelHeight);

public static unsafe class InteractiveWallSystem
{
    // Logic Thread (reads unified SDL3 + TUIO contacts from world.Input.Touches; 0 GC)
    public static void UpdateWallTouches(
        ref EngineWorld world,
        CameraHandle wallCam,
        int pixelWidth,
        int pixelHeight)
    {
        if (!CameraSystem.TryReadCamera(in world.Cameras, wallCam, out CameraData cam))
        {
            return;
        }

        // Interactive wall surface at Z = 0 facing +Z toward the camera
        Plane wallPlane = Plane.FromEquation(0f, 0f, 1f, 0f);

        // Iterate all active & 1-frame Ended/Cancelled contacts (SDL touch + TUIO unified)
        for (int i = 0; i < world.Input.TouchCount; i++)
        {
            TouchPoint tp = world.Input.GetTouch(i);
            if (!tp.IsActive)
            {
                continue;
            }

            Ray ray = CameraSystem.ScreenToWorldRay(in cam, tp.X, tp.Y, pixelWidth, pixelHeight);
            if (!ray.IntersectsPlane(in wallPlane, out _, out Vec3 hitPoint))
            {
                continue;
            }

            switch (tp.Phase)
            {
                case TouchPhase.Began:
                    // Spawn ripple / trigger hit at hitPoint (using FixVec3.FromVec3(hitPoint) for Simulation)
                    break;
                case TouchPhase.Moved:
                    // Drag / paint trail using tp.TouchDeviceId + tp.FingerId as stable contact key
                    break;
                case TouchPhase.Ended:
                case TouchPhase.Cancelled:
                    // Release any contact-bound grab cleanly
                    break;
            }
        }
    }
}
```

---

## 3. Multi-Display Projector Targeting (`PlatformSystem` + `DisplayInfo`)

Namespace: `BringEngine.Rendering.Platform` ([`SdlPlatform.cs`](../../src/BringEngine/Rendering/Platform/SdlPlatform.cs)).

### `DisplayInfo` & `PlatformWindow.DisplayIndex`
`DisplayInfo` (`[StructLayout(LayoutKind.Sequential)]`, 0 GC, zero pointers) describes a connected OS monitor or projector:
- `uint DisplayId` — OS/SDL3 display ID
- `int BoundsX`, `BoundsY`, `BoundsWidth`, `BoundsHeight` — full virtual desktop rectangle
- `int UsableX`, `UsableY`, `UsableWidth`, `UsableHeight` — usable desktop rectangle (excluding taskbar/dock/menu bar)
- `float ContentScale` — DPI scale factor (sanitized to `1f` if non-finite or `<= 0`)
- `byte IsPrimary` — `1` for the OS primary display, `0` otherwise
- `FixedString64 Name` — UTF-8 display name (e.g., projector EDID name)

`PlatformWindow.DisplayIndex` (`int`) tracks the window's current 0-based display index: initialized by `InitWindow`, updated by `MoveToDisplay`, and automatically kept in sync by `PlatformSystem.PollEvents` whenever `SDL.EventType.WindowDisplayChanged` fires.

### Display Enumeration, Startup Targeting & Runtime Switching (Main Thread ONLY)
| API | Purpose |
|---|---|
| `PlatformSystem.GetDisplayCount()` | Returns connected display count (`0` if video not initialized). **0 GC, Main Thread only.** |
| `PlatformSystem.GetDisplays(Span<DisplayInfo> destination)` | Fills `destination` with up to `min(connected, destination.Length)` entries (`0` GC, `0` native leaks via `SDL_GetDisplays` + `SDL.Free`). **Main Thread only.** |
| `PlatformSystem.InitWindow(title, width, height, hidden, mode, log, int displayIndex = -1)` | Pass `displayIndex >= 0` (when `hidden == false`) to open directly on that monitor/projector via `SDL_CreateWindowWithProperties`. In `BorderlessFullscreen`, sizes to `BoundsWidth x BoundsHeight` at `(BoundsX, BoundsY)` and enters borderless desktop fullscreen; in `Windowed`, centers inside usable bounds. If `displayIndex` is out of range, logs a `[WARN]` via `LogSystem` and falls back cleanly to the primary display. |
| `PlatformSystem.MoveToDisplay(ref PlatformWindow win, int displayIndex, LogState* log = null)` | Moves a running `BorderlessFullscreen` or `Windowed` window onto `displayIndex` at runtime (staging size+position inside target bounds before re-entering fullscreen with `SDL.SyncWindow`), syncs pixel/logical sizes, verifies actual display ID (returning `false` with `[WARN]` if the window manager refuses/overrides the move), sets `win.Resized = 1` when the display changes, updates `win.DisplayIndex`, and logs `[INFO]` (or `[WARN]` on invalid handle / out-of-range index / SDL error). **Main Thread only.** |
| `PlatformSystem.GetCurrentDisplayIndex(in PlatformWindow win)` | Returns current 0-based display index for `win`, or `-1` if null/unresolved. **0 GC, Main Thread only.** |

### Headless-Safe Pure Display Helpers
For CLI validation and deterministic tests without initializing SDL video:
- `PlatformSystem.TryResolveDisplayIndex(ReadOnlySpan<DisplayInfo> displays, int requestedDisplayIndex, out int resolvedIndex)` — returns `true` for negative (default → primary) or in-range indices; returns `false` with primary fallback index (or `-1` if empty) when out of range.
- `PlatformSystem.FindDisplayIndexById(ReadOnlySpan<DisplayInfo> displays, uint displayId)` — returns 0-based index or `-1`.
- `PlatformSystem.ComputeWindowPositionForDisplay(in DisplayInfo display, int windowWidth, int windowHeight, WindowMode mode, out int x, out int y)` — returns `(BoundsX, BoundsY)` for `BorderlessFullscreen`, or centered coordinates within `Usable*` (falling back to `Bounds*`) for `Windowed`.
- `PlatformSystem.ComputeFullscreenStagingRectForDisplay(in DisplayInfo display, int currentWidth, int currentHeight, out int x, out int y, out int width, out int height)` — clamps and centers an un-fullscreened staging rect strictly inside `display` bounds so transitioning from a larger monitor onto a smaller negative-origin display never snaps back.

### Kiosk & Dual-Monitor Projector Example
```csharp
using BringEngine.Core.Logging;
using BringEngine.Rendering.Platform;
using BringEngine.Simulation.Input;

// Parse optional CLI flag: MyWallApp.exe --display 1
int requestedDisplay = ParseDisplayArg(args, defaultIndex: -1);

// Startup on Main Thread: opens borderless fullscreen on projector display 1 (auto-falls back to primary with [WARN] if disconnected)
PlatformWindow window = PlatformSystem.InitWindow(
    title: "Interactive Wall",
    width: 1920,
    height: 1080,
    hidden: false,
    mode: WindowMode.BorderlessFullscreen,
    log: log,
    displayIndex: requestedDisplay);

// Hide OS cursor on public projector walls (Main Thread only)
PlatformSystem.SetCursorVisible(ref window, visible: false);

// Log connected monitors/projectors at startup (0 GC stackalloc)
Span<DisplayInfo> displays = stackalloc DisplayInfo[8];
int displayCount = PlatformSystem.GetDisplays(displays);
for (int i = 0; i < displayCount; i++)
{
    LogSystem.Info(
        log,
        $"Display[{i}]: name='{displays[i].Name}' primary={displays[i].IsPrimary} bounds=({displays[i].BoundsX},{displays[i].BoundsY},{displays[i].BoundsWidth}x{displays[i].BoundsHeight}) scale={displays[i].ContentScale:F2}");
}

// Runtime operator hotkey at quiescent barrier (Main Thread only): cycle displays with F10
if (input.IsKeyPressed(KeyCode.F10))
{
    int count = PlatformSystem.GetDisplayCount();
    if (count > 1)
    {
        int nextDisplay = (window.DisplayIndex + 1) % count;
        PlatformSystem.MoveToDisplay(ref window, nextDisplay, log);
    }
}
```

### Kiosk & Dual-Monitor Operational Notes
- **Operator monitor + projector layout**: Keep display `0` (`IsPrimary == 1`) as the operator desktop/control screen and launch the fullscreen experience onto display `1` via `--display 1` + `WindowMode.BorderlessFullscreen`. If a projector cable is unplugged at boot, `InitWindow` logs a `[WARN]` and safely falls back to the primary monitor instead of throwing or spawning off-screen.
- **Mixed-DPI setups (e.g., 150% laptop + 100% 1080p projector)**: `PlatformSystem.MoveToDisplay` syncs `win.PixelWidth`/`win.PixelHeight` and sets `win.Resized = 1`. Always pass `win.PixelWidth` and `win.PixelHeight` to `TuioSystem.ApplyToInput`, `CameraSystem.UpdateAll`, and `CameraSystem.ScreenToWorldRay` so touch coordinates remain pixel-exact across DPI changes.
- **Ceiling / rear-projected walls**: Combine projector targeting with `TuioConfig` (`FlipX`, `FlipY`, `SwapXY`, and ROI `MinX..MaxY`) in your runtime config file so optical/LiDAR sensors align with inverted or cropped projection surfaces without rebuilding.
- **Main-Thread rule**: Call `GetDisplayCount`, `GetDisplays`, `InitWindow`, `MoveToDisplay`, `GetCurrentDisplayIndex`, and `SetCursorVisible` **strictly on the Main Thread** (at startup or at the 2-thread quiescent barrier) — never from `Simulation/` or the Logic Thread.
- **Focus loss on multi-monitor kiosks**: If an operator clicks onto the control monitor, Windows sends `WindowFocusLost`, which triggers `InputSystem.ApplyFocusLost` and cancels active touches for 1 frame (`TouchPhase.Cancelled`). Keep kiosk operator controls out-of-band (or re-focus the wall window after adjustments) during live sessions.
