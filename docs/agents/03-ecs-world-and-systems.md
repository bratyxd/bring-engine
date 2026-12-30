# Agent Guide 03 — Data-Driven ECS World, Transforms & Input (Keyboard, Mouse, Multi-Touch & SDL3 Gamepads)

## Entity Lifecycle (`EntityTable` + `EntitySystem`)
Entities are lightweight 32-bit generational handles (`EntityId`), tagged with their owning `SceneId`.
```csharp
EntityId player = EntitySystem.Spawn(ref world.Entities, sceneId);
bool alive = EntitySystem.IsAlive(in world.Entities, player);
EntitySystem.Destroy(ref world.Entities, player);
```
- Dense iteration over all alive entities: `for (int i = 0; i < entities.AliveCount; i++) { EntityId e = entities.DenseAlive[i]; ... }`
- Scene cleanup: `EntitySystem.CollectByScene(in entities, sceneId, ref frameArena)` returns all entities owned by a scene with zero GC allocations.

## SoA Transform Hierarchy (`TransformTable` + `TransformSystem`)
Transforms are stored as 64-byte aligned Structure-of-Arrays (`LocalPosition`, `LocalRotation`, `LocalScale`, `Parent`, `WorldMatrix`, `WorldPosition`).
```csharp
TransformSystem.Add(ref world.Transforms, parent, new Vec3(0, 1, 0), Quat.Identity, Vec3.One);
TransformSystem.Add(ref world.Transforms, child, new Vec3(2, 0, 0), Quat.Identity, Vec3.One, parent);

// Once per fixed step / frame before rendering:
TransformSystem.PropagateHierarchy(ref world.Transforms);
Vec3 childWorldPos = TransformSystem.GetWorldPosition(in world.Transforms, child);
```
`PropagateHierarchy` runs linearly by hierarchy depth (0, 1, 2, ...) with zero recursion and zero allocations.

## Floating-Origin Render Switching (`EngineWorldSystem.ShiftRenderOrigin`)
For large open worlds paired with `FloatingOriginTracker` / `FloatingOriginSystem` (`BigWorldCoords.cs`), shift every world-space render/view subsystem atomically when the focus chunk crosses `ShiftThresholdChunks`:
```csharp
if (FloatingOriginSystem.TryUpdateOrigin(ref originTracker, playerWorldPos.Chunk, out Vec3 shift, log))
    EngineWorldSystem.ShiftRenderOrigin(ref world, ref lighting, shift, ref alloc.Scratch);
```
- **Default layer exclusion (`EngineWorldSystem.DefaultWorldLayerMask = 0x3FFF_FFFFu`)**: Shifts world layers `0..29` and pure gameplay container roots while strictly preserving `ProfilerOverlay` (bit 30) and UI HUD (bit 31).
- **Atomic coverage across all engine tables (0 GC, `ArenaMarker` rollback on `tempArena`)**:
  - `Transforms`: Shifts world roots (`LocalPosition`, `WorldPosition`, `WorldMatrix.C3`) and children's cached `WorldPosition`/`WorldMatrix.C3` without touching parent-relative child `LocalPosition`. Recomputes dirty depths automatically.
  - `Cameras`: Shifts `Position`, `LookTarget`, `ShakenPosition` (plus cached `ViewMatrix`/`ViewProjMatrix`/`InvViewProjMatrix`/`Frustum` if already updated; syncs `ShakenPosition = Position` before the first `UpdateAll`) on world cameras and classifies `TargetEntity` for `FollowTarget`/`OrbitTarget`/`LookAtTarget` controllers — zero damping whip on `FollowTarget` cameras; UI/Profiler cameras stay untouched.
  - `Particles`: Shifts world emitters (`Position` + `PrevPosition`) and live particles for both `WorldSpace == 1` and `WorldSpace == 0` (including disabled emitters with live fading particles; zero double-shift on next `ParticleSystem.Step`).
  - `Rigs`: Shifts world `Rig2D` `PrevEntityPos` (zero spring impulse) and `WorldPositionTarget` IK overrides.
  - `Tweens`: Shifts active, delayed, and sequence-chained `TransformPosition` tweens on shifted roots only (never child local tweens or UI tweens) and `CameraPosition` tweens on world cameras only.
  - `SceneLighting` (overload): Shifts `ShadowCenter` and active point lights (`PointLightPosK.W > 0f`), leaving inactive point lights and `SunDirection` untouched.
- **Game-side operational rules**:
  - **Frame order**: Call `TryUpdateOrigin` + `ShiftRenderOrigin` **before** writing dynamically sim-driven entities from `FloatingOriginSystem.ToRenderPosition` for that frame (prevents double-shifts and 1-frame pops).
  - **Teleports / fast-travel / scene reloads**: Use `FloatingOriginSystem.SnapOrigin` + clear transient particle/ribbon trails and rebuild transforms rather than applying a multi-km `ShiftRenderOrigin`.
  - **Strict `View/`-only boundary**: Never feed `OriginChunk` or `renderShift` back into deterministic `Simulation/` or network wire packets — always simulate and send canonical `WorldPosition`.
  - **External view caches & fixed-origin 3D studio layers**: Shift or recompute game-owned world-space caches outside `EngineWorld` (world-space `PtrVec3` tweens, custom trails, cached ray-picks, 3D audio positions) when a shift triggers, and exclude any fixed-origin 3D diorama/preview layer bit via a custom `worldLayerMask` (e.g., `EngineWorldSystem.DefaultWorldLayerMask & ~(1u << 28)`).
- See [`22-deterministic-ticks-and-world-sync.md`](22-deterministic-ticks-and-world-sync.md) for the complete big-world integration playbook.

## Adding Custom Game Component Tables
Follow the exact same pattern in your game project:
1. Create a `NativeSparseSet<MyComponent>` (or SoA struct) allocated from `GameAllocators.Persistent` or `GameSceneArena`.
2. Iterate `0..set.Count` densely in `public static unsafe class MyGameSystem`.
3. Remove components cleanly when destroying an entity or unloading a scene.

## Platform-Agnostic `InputState` (Keyboard, Mouse, Multi-Touch & Up to 4 SDL3 Gamepads)
`InputState` is a single flat unmanaged struct (zero pointers, zero GC) that copies atomically across the 2-thread pipeline. In windowed mode, `PlatformSystem.PollEvents` populates keyboard, mouse, up to **32 multi-touch contacts** (`InputState.Touches`), and all connected SDL3 gamepads (Xbox, PlayStation, Nintendo, and **Steam Deck** / Steam Input, including hot-plug and Steam Deck's 4 back grip paddles `LeftPaddle1`, `LeftPaddle2`, `RightPaddle1`, `RightPaddle2` and `Touchpad` click).

### Unified Keyboard + Controller Movement (Desktop & Steam Deck Ready!)
```csharp
// Combines WASD / Arrow keys + Gamepad Left Stick (scaled radial deadzone) + D-Pad, clamped to length <= 1.0
Vec2 move = input.GetMoveAxis(gamepadSlot: 0, deadzone: 0.15f);

// Direct gamepad queries (zero SDL references — 100% Simulation-safe & headless-testable!)
bool jump    = input.IsKeyPressed(KeyCode.Space) || input.IsGamepadButtonPressed(GamepadButton.South);
bool dash    = input.IsKeyPressed(KeyCode.LeftShift) || input.IsGamepadButtonPressed(GamepadButton.East)
               || input.IsGamepadButtonPressed(GamepadButton.LeftPaddle1);
bool pause   = input.IsKeyPressed(KeyCode.Escape) || input.IsAnyGamepadButtonPressed(GamepadButton.Start);
Vec2 aim     = input.GetGamepadRightStick(slot: 0, deadzone: 0.15f);
float fire   = input.GetGamepadRightTrigger(slot: 0); // [0, 1]
```

### Complete Keyboard, Mouse Release, Focus/Minimize, Cursor Lock & Text Input
- **Full `KeyCode` coverage**: Includes `A`–`Z`, `Num0`–`Num9`, `F1`–`F12`, arrows, `LeftShift`/`RightShift`, `LeftCtrl`/`RightCtrl`, `LeftAlt`/`RightAlt`, `LeftSuper`/`RightSuper`, `Delete`/`Insert`/`Home`/`End`/`PageUp`/`PageDown`, punctuation (`Minus`, `Equals`, `LeftBracket`, `RightBracket`, `Backslash`, `Semicolon`, `Apostrophe`, `Grave`, `Comma`, `Period`, `Slash`), and `Kp0`–`Kp9`/`KpEnter`.
- **Mouse buttons**: `input.IsMousePressed(btn)`, `input.IsMouseDown(btn)`, and `input.IsMouseReleased(btn)` (`0` = left, `1` = middle, `2` = right).
- **Window Focus & Minimize** (safe defaults in headless tests: `IsWindowFocused == true`, `IsWindowMinimized == false`):
```csharp
// Auto-pause, release cursor lock, and mute audio on Alt-Tab / Steam Deck overlay
if (input.WasWindowFocusLost)
{
    PlatformSystem.SetMouseLock(ref window, false); // Main Thread only
    AudioSystem.SetPaused(audio, true);
}
else if (input.WasWindowFocusGained)
{
    AudioSystem.SetPaused(audio, false);
}
bool pausedByOs = !input.IsWindowFocused || input.IsWindowMinimized;
```
- **Cursor Lock (Relative Mouse Mode) & Visibility** (Main Thread ONLY):
```csharp
// Lock mouse for 3D FPS / orbit camera (hides cursor & delivers raw MouseDeltaX/Y)
PlatformSystem.SetMouseLock(ref window, locked: true);
// Or show/hide OS cursor without locking (custom software cursor)
PlatformSystem.SetCursorVisible(ref window, visible: false);
```
- **Zero-GC Unicode & CJK IME Text Input** (for player names, chat, Japanese/Chinese IME composition, lobby codes, IP addresses):
```csharp
// Main Thread: turn on OS/IME text input when a text field gains focus (optional multiline flag)
PlatformSystem.StartTextInput(ref window, multiline: ui->WantsMultilineTextInput != 0);
// Anchor OS IME candidate window (kanji/hanzi picker) to the active text box & caret:
PlatformSystem.SetTextInputAreaFromUiRect(
    ref window,
    in ui->FocusedTextInputRect,
    ui->FocusedTextInputCaretPos.X,
    virtualW,
    virtualH);
// ... when switching directly between two text inputs, dismiss any active IME composition:
PlatformSystem.ClearComposition(ref window);
// ... later when leaving text input altogether:
PlatformSystem.ClearTextInputArea(ref window);
PlatformSystem.StopTextInput(ref window);

// Logic / View Thread (0 GC): read committed UTF-8/UTF-16 text (up to 128 UTF-8 bytes/frame)
if (input.HasTextInput)
{
    Span<char> chars = stackalloc char[InputState.MaxTextInputBytes];
    int count = input.CopyTextInputChars(chars); // or input.CopyTextInputUtf8(byteSpan)
    // Append chars[..count] to your FixedString / text input buffer
}

// Live IME pre-edit composition (SDL_EVENT_TEXT_EDITING — persists across frames until committed/cancelled):
if (input.IsImeComposing)
{
    Span<byte> comp = stackalloc byte[InputState.MaxImeCompositionBytes];
    int compBytes = input.CopyImeCompositionUtf8(comp); // cursor in codepoints: input.ImeCursorChars, selection: input.ImeSelectionLengthChars
}

// Guard raw editing keys (Backspace/Delete/Enter/Escape/Arrows) while IME is composing OR ending on this frame:
bool suppressRawEditingKeys = input.SuppressEditingKeysForIme;
```
  - For headless IME tests, drive composition synthetically via `input.SetImeComposition("にほん", cursorChars: 3, selectionLengthChars: 0)`, `input.SetImeCompositionUtf8(...)`, and `input.ClearImeComposition()`. `ApplyFocusLost()` automatically clears live IME composition.

### Controller Haptics / Rumble (Main Thread / View Only)
Trigger rumble on the Main Thread (never in `Simulation/` or the Logic Thread) when draining `SimEvent` feedback:
```csharp
// Dual-motor rumble (low/heavy left motor, high/sharp right motor, duration in ms)
PlatformSystem.RumbleGamepad(ref window, slot: 0, lowFreq01: 0.6f, highFreq01: 0.8f, durationMs: 140);

// Optional impulse triggers (Xbox controllers)
PlatformSystem.RumbleGamepadTriggers(ref window, slot: 0, left01: 0.3f, right01: 0.7f, durationMs: 100);
```

### Multi-Touch Input & Multi-Display Projector Targeting
- **Multi-Touch (`InputState.Touches`, `InputState.MaxTouchPoints = 32`)**: Zero-GC inline `TouchPoint` buffer in backing-pixel coordinates (matching `MouseX`/`MouseY`), populated automatically from SDL3 `FingerDown`/`FingerMotion`/`FingerUp`/`FingerCanceled` events (`TouchSource.SdlTouch`), external TUIO 1.1 UDP trackers (`TuioSystem.ApplyToInput`, `TouchSource.Tuio`), or synthetic headless tests (`InputSystem.UpsertTouch`/`EndTouch`, `TouchSource.Synthetic`). `BeginFrame()` compacts 1-frame `Ended`/`Cancelled` edges and transitions held contacts to `TouchPhase.Stationary`; `ApplyFocusLost()` cancels active touches for 1 frame cleanly.
- **Multi-Display Projector Targeting (`PlatformSystem` + `DisplayInfo`)**: Query connected monitors/projectors with 0 GC via `PlatformSystem.GetDisplayCount()` and `PlatformSystem.GetDisplays(Span<DisplayInfo>)`, launch directly onto a specific display via `PlatformSystem.InitWindow(..., displayIndex)` (auto-falling back to primary with a `LogSystem.Warn` if out of range), and move running windows between displays at runtime via `PlatformSystem.MoveToDisplay(ref window, displayIndex, log)` (with `PlatformWindow.DisplayIndex` synced automatically on `WindowDisplayChanged`).
- See [`30-multitouch-tuio-and-displays.md`](30-multitouch-tuio-and-displays.md) for the complete multi-touch, TUIO 1.1 UDP bridge, and dual-monitor/projector kiosk guide.

### Deterministic Headless Testing & Synthetic Replay
```csharp
InputState input = default;
input.SetGamepadConnected(0, true, instanceId: 1);
input.BeginFrame();
input.SetKey(KeyCode.W, true);
input.SetGamepadButton(0, GamepadButton.South, true);
input.SetGamepadAxis(0, GamepadAxis.LeftX, 0.75f); // +X = Right, +Y = Up
```
