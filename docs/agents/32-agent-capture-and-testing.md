# Agent Guide 32 — Agent Screenshots, Gameplay Recording/Replay & Video Capture

> **Scope**: Capturing crisp GPU screenshots (pure-C# PNG), recording gameplay video clips (`ffmpeg` MP4/WebM + automatic zero-dependency contact-sheet/frame-sequence/manifest fallback), recording & deterministically replaying `InputState` (`.brec`), and driving any Bring Engine game with scripted JSON playtests, CLI flags, or `BRING_CAPTURE_*` environment variables.

---

## 1. Architecture Overview (Zero-OOP, Zone-1 Async, 0-GC Hot Paths)

All capture and replay subsystems live under `BringEngine.Rendering.Capture` (`src/BringEngine/Rendering/Capture/`):

| Subsystem | Role | Hot-Path Guarantee |
|---|---|---|
| **`PngEncoder` + `RgbaImageOps` + `ContactSheetSystem`** | Zero-dependency pure-C# RFC 2083 PNG encoder (`ZLibStream` + `NetHash.Crc32` + adaptive None/Sub filtering), GPU/CPU RGBA swizzling & resizing, and timestamped multi-frame contact-sheet PNG assembly | Zero NuGet dependencies; atomic `.tmp` writes; 0 native leaks |
| **`GpuSystem.ReadRenderedFrameRgba`** | Cross-backend SDL3_gpu frame readback from `LastRenderedColorTexture` (`SceneColorTexture` or `CaptureColorTexture`) with optional GPU hardware linear resize & format conversion across D3D12, Vulkan, Metal, WARP, and lavapipe | **0 GC bytes** into native buffers; reusable transfer buffer |
| **`CaptureSystem`** (`CaptureSystemState`) | Zone-1 background worker (`BringEngine.CaptureWorker`) with 32-bit generational handles (`CaptureRequestHandle`, `VideoRecorderHandle`), native ring-buffer mailboxes, pooled native pixel buffers, `ffmpeg` auto-detection, and zero-dependency fallback | **0 GC bytes** on `CaptureScreenshotAsync`, `ProcessScheduledScreenshots`, `CaptureVideoFrame`, `PollCompleted`, `Cancel` |
| **`InputReplaySystem`** (`InputRecorder` / `InputReplayer`) | Records & replays full `InputState` (keyboard, mouse, deltas, wheel, UTF-8 text, focus flags, 4 gamepads, 32 multi-touch contacts) into LZ4-compressed, CRC32-verified `.brec` files without modifying `InputState.cs` | **0 GC bytes** on `RecordFrame` & `StepReplay`; bit-exact edge replay |
| **`AgentCaptureSystem`** (`AgentTestSession`) | Drop-in CLI + `BRING_CAPTURE_*` env parser + zero-reflection JSON test script runner (`--agent-test`) that drives inputs, captures screenshots/videos, records/replays `.brec`, and exits cleanly | **0 GC bytes** on `ApplyInputForFrame`; 1:1 aligned with 2-thread `EnginePipelineSystem` |

---

## 2. Quickstart for AI Agents (CLI Flags & `BRING_CAPTURE_*` Env Vars)

Any game that wires `AgentCaptureSystem` (including `ShowcaseGame`) automatically supports these CLI flags and `BRING_CAPTURE_*` environment variables (CLI flags take precedence over env vars):

| CLI Flag | Environment Variable | Description |
|---|---|---|
| `--agent-test <script.json>` | `BRING_CAPTURE_SCRIPT` | Run a timed JSON playtest script |
| `--screenshot <path.png>` | `BRING_CAPTURE_SCREENSHOT` | Capture a one-shot PNG screenshot |
| `--screenshot-frame <N>` | `BRING_CAPTURE_SCREENSHOT_FRAME` | Frame index to capture `--screenshot` (default `30`) |
| `--record-video <path>` | `BRING_CAPTURE_VIDEO` | Record gameplay clip (`.mp4`, `.webm`, or output dir) |
| `--record-seconds <S>` | `BRING_CAPTURE_SECONDS` | Duration in seconds for `--record-video` (default `3.0`) |
| `--record-fps <F>` | `BRING_CAPTURE_FPS` | Capture frame rate for video (default `30`) |
| `--capture-width <W>` | `BRING_CAPTURE_WIDTH` | Optional capture width override (`0` = framebuffer width) |
| `--capture-height <H>` | `BRING_CAPTURE_HEIGHT` | Optional capture height override (`0` = framebuffer height) |
| `--capture-offscreen` | `BRING_CAPTURE_OFFSCREEN` | Run hidden window + offscreen deterministic capture (no desktop focus theft) |
| `--capture-out <dir>` | `BRING_CAPTURE_OUT_DIR` | Base directory for relative script/CLI output paths |
| `--record-input <path.brec>` | `BRING_CAPTURE_RECORD_INPUT` | Record per-frame `InputState` to `.brec` |
| `--replay-input <path.brec>` | `BRING_CAPTURE_REPLAY_INPUT` | Deterministically replay a `.brec` recording |
| `--exit-after-frames <N>` | `BRING_CAPTURE_EXIT_AFTER_FRAMES` | Exit cleanly after `N` rendered frames |
| `--deterministic-capture` | `BRING_CAPTURE_DETERMINISTIC` | Lock fixed `1/60s` stepping so slow software GPUs never corrupt pacing (auto-enabled by capture flags) |

### Example `ShowcaseGame` Agent Commands

```bash
# 1. Grab a quick offscreen PNG at frame 20 and exit cleanly
dotnet run --project src/ShowcaseGame/ShowcaseGame.csproj -c Release -- \
  --capture-offscreen --screenshot out/title.png --screenshot-frame 20

# 2. Record a 3-second 30 FPS gameplay clip (auto-uses ffmpeg -> .mp4, or contact sheet + frames + capture_manifest.json)
dotnet run --project src/ShowcaseGame/ShowcaseGame.csproj -c Release -- \
  --capture-offscreen --record-video out/clip.mp4 --record-seconds 3 --record-fps 30

# 3. Run a full scripted playtest (Title -> press Enter -> Arena combat -> screenshots + video -> exit)
dotnet run --project src/ShowcaseGame/ShowcaseGame.csproj -c Release -- \
  --agent-test playtest.json --capture-out out/playtest

# 4. Record inputs during a run, then replay bit-identically while capturing video
dotnet run --project src/ShowcaseGame/ShowcaseGame.csproj -c Release -- \
  --windowed --record-input out/run.brec --exit-after-frames 300
dotnet run --project src/ShowcaseGame/ShowcaseGame.csproj -c Release -- \
  --capture-offscreen --replay-input out/run.brec --record-video out/replay.mp4 --record-seconds 5
```

---

## 3. JSON Agent Test Script Schema (`--agent-test`)

Write a plain JSON script with absolute frame/second timestamps (`at_frame` / `at_seconds`) or sequential steps (`wait`):

```json
{
  "name": "bring_arena_playtest",
  "seed": 20260417,
  "fixed_fps": 60,
  "width": 1280,
  "height": 720,
  "offscreen": true,
  "output_dir": "capture_out",
  "exit_after_frames": 240,
  "actions": [
    { "at_frame": 10, "type": "screenshot", "path": "01_title.png" },
    { "at_frame": 12, "type": "key_tap", "key": "Return" },
    { "at_frame": 20, "type": "start_video", "path": "combat.mp4", "fps": 30, "seconds": 3.0 },
    { "at_frame": 25, "type": "key_hold", "key": "D", "duration_frames": 45 },
    { "at_frame": 40, "type": "key_hold", "key": "Space", "duration_frames": 4 },
    { "at_frame": 70, "type": "mouse_move", "x": 400, "y": 300, "to_x": 760, "to_y": 360, "duration_frames": 20 },
    { "at_frame": 90, "type": "mouse_click", "button": "left", "x": 760, "y": 360, "duration_frames": 3 },
    { "at_frame": 100, "type": "gamepad_axis", "slot": 0, "axis": "LeftX", "value": 0.85, "duration_frames": 30 },
    { "at_frame": 105, "type": "gamepad_button", "slot": 0, "button": "South", "duration_frames": 4 },
    { "at_frame": 115, "type": "touch_drag", "finger": 1, "x": 300, "y": 300, "to_x": 620, "to_y": 340, "duration_frames": 18 },
    { "at_frame": 135, "type": "text_input", "text": "HERO" },
    { "at_frame": 140, "type": "screenshot", "path": "02_combat.png" },
    { "at_frame": 200, "type": "stop_video" },
    { "at_frame": 210, "type": "exit" }
  ]
}
```

### Supported Action Types
- **Timeline**: `wait` / `wait_frames` / `wait_seconds` (advances implicit cursor for actions omitting `at_frame`)
- **Keyboard**: `key_down`, `key_up`, `key_tap`, `key_hold` (`key`: any `KeyCode` name, `Enter`/`Esc`/`Ctrl`/`Shift`/`Alt` aliases, single char `A`-`Z`/`0`-`9`, or scancode int)
- **Mouse**: `mouse_move` (`x`, `y`, optional `to_x`, `to_y`, `duration_frames`), `mouse_down`, `mouse_up`, `mouse_click` (`button`: `left`/`middle`/`right` or `0..31`), `mouse_wheel` (`wheel_y`)
- **Gamepad**: `gamepad_down`, `gamepad_up`, `gamepad_tap`, `gamepad_button` (`slot` `0..3`, `button`: `South`/`A`/`Cross`, `East`/`B`/`Circle`, `West`/`X`/`Square`, `North`/`Y`/`Triangle`, `Start`, `DPadUp`, etc.), `gamepad_axis` (`axis`: `LeftX`/`LeftY`/`RightX`/`RightY`/`LeftTrigger`/`LT`/`RightTrigger`/`RT`, `value`)
- **Touch & Text**: `touch` / `touch_tap` / `touch_drag` (`device`, `finger`, `x`, `y`, optional `to_x`, `to_y`, `pressure`, `duration_frames`), `text_input` (`text`)
- **Capture & Exit**: `screenshot` (`path`, optional `width`, `height`), `start_video` (`path`, optional `fps`, `seconds`, `width`, `height`, `mode`: `auto`/`mp4`/`webm`/`contact_sheet`/`frames`), `stop_video`, `exit`

---

## 4. Video Capture: `ffmpeg` Auto-Detection & Zero-Dependency Fallback

`CaptureSystem` guarantees that AI agents **always** receive inspectable visual output on any machine:

1. **`ffmpeg` detected** (via `BRING_FFMPEG_PATH` env var, `PATH`, or standard Linux/macOS paths):
   - Streams raw RGBA frames on `BringEngine.CaptureWorker` directly to `ffmpeg` stdin:
     - `.mp4`: H.264 (`libx264`, `-preset veryfast`, `-pix_fmt yuv420p`, `-movflags +faststart`) with automatic even-dimension alignment.
     - `.webm`: VP8 (`libvpx`, `-deadline realtime`, `-pix_fmt yuv420p`).
   - Also writes `capture_manifest.json` alongside the video.
2. **`ffmpeg` absent (or `VideoOutputMode.ContactSheetAndFrames` / `ContactSheetOnly`)**:
   - Automatically writes:
     - A bordered, **timestamped multi-frame contact-sheet PNG** (`<stem>_contact_sheet.png`) using stride-doubling decimation so first, middle, and final frames are evenly represented with bounded native memory.
     - A **PNG frame sequence** (`<stem>_frames/frame_0000.png`, up to `MaxFallbackSequenceFrames`).
     - **`capture_manifest.json`** listing dimensions, FPS, captured/dropped counts, duration, `contact_sheet_path`, and per-frame timestamps.
3. **Deterministic Fixed-Step Mode (`VideoTimingMode.DeterministicFixedStep`)**:
   - Applies backpressure rather than dropping frames when software renderers (WARP / lavapipe) or slow disks run slower than real time, ensuring video pacing and frame timestamps stay exact.

---

## 5. Wiring Into Any Game Loop (Canonical Drop-In Pattern)

See [`src/ShowcaseGame/Program.cs`](../../src/ShowcaseGame/Program.cs) for the full reference implementation. In summary:

```csharp
using BringEngine.Rendering.Capture;

// 1. Parse CLI flags & BRING_CAPTURE_* env vars
if (!AgentCaptureSystem.ParseArgsAndEnv(args, out AgentCaptureConfig captureCfg, out string err))
{
    Console.Error.WriteLine(err);
    return 1;
}

// 2. Allocate & start Zone-1 CaptureSystem + optional AgentTestSession in EngineAllocators.Persistent
CaptureSystemState* capture = engAlloc.Persistent.Alloc<CaptureSystemState>(1, 64);
CaptureSystem.Start(capture, ref engAlloc.Persistent, log: log);

AgentTestSession* session = engAlloc.Persistent.Alloc<AgentTestSession>(1, 64);
bool hasAgentSession = captureCfg.IsAnyCaptureFeatureActive &&
                       AgentCaptureSystem.StartSession(session, capture, in captureCfg, log, out _);

// 3. Inside Main Thread frame loop (2-thread EnginePipelineSystem):
while (window.Closed == 0 && mainInput.QuitRequested == 0)
{
    if (hasAgentSession && session->ShouldExit != 0)
    {
        break;
    }

    PlatformSystem.PollEvents(ref window, ref mainInput);
    if (hasAgentSession)
    {
        AgentCaptureSystem.ApplyInputForFrame(session, ref mainInput); // 0 GC
    }

    ulong prevSubmitted = pipeline->RenderFramesSubmitted;
    EnginePipelineSystem.StepPipelinedFrame(pipeline, ref *gpu, ref engAlloc, in fin, captureToOffscreen: agentOffscreen, profiler: profiler);

    if (hasAgentSession)
    {
        bool frameRendered = pipeline->RenderFramesSubmitted > prevSubmitted;
        AgentCaptureSystem.PostRenderFrame(session, ref *gpu, frameDt, frameWasRendered: frameRendered);
    }
}

// 4. Mandatory Shutdown Order (BEFORE GpuSystem.Dispose, LogSystem.Stop, and engAlloc.Dispose!):
EnginePipelineSystem.Stop(pipeline);
if (hasAgentSession)
{
    AgentCaptureSystem.StopSession(session); // Finalizes videos/screenshots & writes .brec
}

CaptureSystem.Stop(capture);                 // Joins CaptureWorker & frees all native pixel buffers
// ... unload scenes/bundles -> GpuSystem.Dispose -> PlatformSystem.Shutdown -> LogSystem.Stop -> Dispose arenas
```

> **2-Thread Frame Alignment**: Passing `frameWasRendered: pipeline->RenderFramesSubmitted > prevSubmitted` to `AgentCaptureSystem.PostRenderFrame` ensures the initial pipeline priming step does not advance `RenderFrameIndex`, so script capture actions at `at_frame: N` always capture the exact rendered output of Logic Frame `N`.

---

## 6. Direct Engine APIs (Manual Screenshots, Video & Replay)

```csharp
// One-shot async PNG screenshot (0 GC on calling thread)
CaptureRequestHandle shot = CaptureSystem.CaptureScreenshotAsync(capture, ref *gpu, "shots/frame.png".AsSpan());

// Scheduled screenshot at exact frame 120 (cancellable via CaptureSystem.Cancel)
CaptureRequestHandle sched = CaptureSystem.ScheduleScreenshot(capture, targetFrame: 120UL, "shots/f120.png".AsSpan());
CaptureSystem.ProcessScheduledScreenshots(capture, ref *gpu, currentFrame);

// Background video recording with automatic ffmpeg + zero-dependency fallback
VideoRecordOptions opts = VideoRecordOptions.CreateDefault("clips/boss.mp4".AsSpan(), fps: 30, maxDurationSeconds: 5f);
VideoRecorderHandle rec = CaptureSystem.StartVideoRecording(capture, in opts);
CaptureSystem.CaptureVideoFrame(capture, rec, ref *gpu, frameDt);       // GPU live capture
// Or headless software capture with the same FPS/duration cadence & optional resize:
// CaptureSystem.CaptureVideoFrameRgba(capture, rec, rgbaPtr, width, height, frameDt);
CaptureSystem.StopVideoRecording(capture, rec);

// Zero-GC completion polling
while (CaptureSystem.PollCompleted(capture, out CaptureResult res))
{
    if (res.OpKind == CaptureOpKind.VideoFinalized && res.IsSuccess)
    {
        // Inspect res.OutputPath, res.ContactSheetPath, res.ManifestPath
    }
}

// Standalone deterministic input recording & replay (.brec)
var inputRec = InputRecorder.Create(initialFrameCapacity: 2048, fixedTickHz: 60u, seed: matchSeed);
InputReplaySystem.RecordFrame(ref inputRec, in input); // 0 GC
InputReplaySystem.SaveToFile(in inputRec, "replays/match.brec");
inputRec.Dispose();

if (InputReplaySystem.LoadFromFile("replays/match.brec", out InputReplayer inputRep, out _))
{
    while (InputReplaySystem.StepReplay(ref inputRep, ref input)) // 0 GC
    {
        // Step deterministic simulation
    }

    inputRep.Dispose();
}
```
