# Agent Guide 25 — Data-Oriented UI Layout, Focus, Scissor-Clipping & Widgets (`UiSystem`)

Bring Engine includes a **Zero-OOP, Zero-GC, immediate-mode Flexbox-lite UI layout & widget system** (`BringEngine.Simulation.Ui`) paired with **hardware GPU scissor clipping** (`SDL_SetGPUScissor`) on sprites and SDF text. It supports Mouse, Keyboard, and SDL3 Gamepad / Steam Deck spatial focus navigation out of the box and runs 100% headlessly for deterministic unit testing.

---

## 1. Architecture & Memory Model

- **Arena-Backed Immediate-Mode Context (`UiContext`)**: Allocated once in `EngineAllocators.Persistent` via `UiContext.Create(...)`. Every frame starts with `UiSystem.BeginFrame`, builds a flat unmanaged node tree (`UiNodeData* Nodes`) and per-frame UTF-8 text staging buffer (`byte* FrameTextBytes`), solves layout in `UiSystem.EndFrameAndLayout`, and syncs to `EngineWorld` via `UiSystem.SyncToWorld`.
- **Persistent Cross-Frame State (`NativeHashMap<UiWidgetState> WidgetStates`)**: Keyed by 64-bit `StringId` to preserve previous-frame rects, clip rects, z-order, scroll owner, focusable flag, scroll offset (`ScrollY`), `ContentHeight`, and UTF-8 `TextInput` caret byte position across frames. Stale entries unseen for more than 2 frames are automatically evicted when load exceeds 75% capacity (while protecting `FocusedId` and `ActiveDragId`).
- **2-Pass Flexbox-Lite Layout Solver (`EndFrameAndLayout`)**:
  - **Pass 1 (bottom-up intrinsic measurement)**: Computes `IntrinsicSize` for `Fit`, `Fixed`, `Grow`, and `Percent` nodes, auto-measuring UTF-8 & rich text via `TextLayoutSystem.MeasureTextUtf8`. On `ScrollArea`, full scrollable `ContentHeight` is stored separately from `IntrinsicSize` so enclosing `Fit` containers size to the viewport height while scroll clamping uses full content height.
  - **Pass 2 (top-down placement)**: Resolves `Column`, `Row`, `Overlay`, and `Grid` containers, `UiAnchor` presets (`TopLeft`..`BottomRight`), `UiEdges` padding, `Gap`/`CrossGap`, `UiAlign` (`Start`, `Center`, `End`, `Stretch`), `UiJustify` (`Start`, `Center`, `End`, `SpaceBetween`), `ScrollY` offsets, z-order, and nested scissor clip rect intersection.
- **Coordinate System, Canvas Scaling & `ClipRect`**:
  - Virtual UI coordinates are **Y-up** (`(0, 0)` = bottom-left, `(ViewportWidth, ViewportHeight)` = top-right). `BeginFrame` automatically maps SDL top-left window mouse coordinates (`windowWidth`/`windowHeight`) into virtual UI Y-up coordinates matching `CameraSystem.CreateOrthographicUI` + `CameraSystem.UpdateAll` (`visibleW = ViewportHeight * (WindowWidth / WindowHeight)`, `xOrigin = (ViewportWidth - visibleW) * 0.5f`), so pointer hit-testing stays pixel-accurate even when `ViewportWidth / ViewportHeight != WindowWidth / WindowHeight`.
  - **Minimal Zero-GC Canvas Scaler (`UiScaleMode`, `UiSystem.ComputeScaledViewport`, `CameraSystem.SyncOrthographicUI`)**: Use `UiSystem.ComputeScaledViewport(in layoutAsset, windowWidth, windowHeight, out float virtualW, out float virtualH)` (or the explicit 8-parameter overload) to scale `UiLayoutAsset.ReferenceWidth`/`ReferenceHeight` cleanly across arbitrary aspect ratios (`ConstantPixelSize`, `Expand` *(default)*, `MatchWidthOrHeight` with log2-space `ScaleMatch` in `[0..1]`, or `Shrink`), then call `CameraSystem.SyncOrthographicUI(ref world.Cameras, uiCam, virtualW, virtualH)` and `UiSystem.BeginFrame(..., virtualW, virtualH, dt, windowWidth, windowHeight)`.
  - All rects — `UiNodeData.ResolvedRect`, `UiNodeData.ResolvedClip`, `UiWidgetState.PrevRect`, `UiWidgetState.PrevClipRect`, `SpriteData.ClipRect`, and `TextData.ClipRect` — use **`Vec4(x, y, width, height)`** in virtual UI Y-up pixels.
- **Zero-Churn Pooled World Sync (`UiSystem.SyncToWorld`)**: Reuses persistent pooled `EntityId` / `SpriteHandle` / `TextHandle` slots in `EngineWorld` — zero entity spawn/despawn churn and 0 GC allocations in the steady-state frame loop. Every emitted UI sprite and text uses `DepthTest = 0` with ascending `OverlayOrder` anchored at `UiContext.BaseOverlayOrder`. If the owning UI scene is unloaded via `EngineWorldSystem.DestroySceneObjects` without calling `ClearWorldPool`, dead pool slots are detected and cleanly respawned on the next `SyncToWorld`.
- **Hardware GPU Scissor Clipping**: `BatchRenderer` splits sprite and SDF text batches on `HasClipRect`/`ClipRect` boundaries, projects `ClipRect (x, y, width, height)` through the camera `ViewProjMatrix`, intersects with the camera viewport, and issues `SDL_SetGPUScissor`.

---

## 2. Core Types & Style Descriptors (`UiTypes.cs`)

### Enums
| Enum | Values |
|---|---|
| `UiLayoutDirection` | `Column = 0`, `Row = 1`, `Overlay = 2`, `Grid = 3` |
| `UiSizingMode` | `Fit = 0`, `Fixed = 1`, `Grow = 2`, `Percent = 3` |
| `UiAlign` | `Start = 0`, `Center = 1`, `End = 2`, `Stretch = 3` |
| `UiJustify` | `Start = 0`, `Center = 1`, `End = 2`, `SpaceBetween = 3` |
| `UiAnchor` | `None = 0`, `TopLeft = 1`, `TopCenter = 2`, `TopRight = 3`, `MiddleLeft = 4`, `Center = 5`, `MiddleRight = 6`, `BottomLeft = 7`, `BottomCenter = 8`, `BottomRight = 9` |
| `UiNodeKind` | `Container = 0`, `ScrollArea = 1`, `Label = 2`, `Image = 3`, `Button = 4`, `Toggle = 5`, `Slider = 6`, `ProgressBar = 7`, `TextInput = 8` |
| `UiScaleMode` | `ConstantPixelSize = 0`, `Expand = 1` *(default)*, `MatchWidthOrHeight = 2`, `Shrink = 3` |

### `UiSize` & `UiEdges`
- `UiSize.Fit(float minPixels = 0f)` — Shrink-wrap to children/text intrinsic size (at least `minPixels`).
- `UiSize.Fixed(float pixels)` — Exact pixel size.
- `UiSize.Grow(float weight = 1f)` — Share remaining parent main-axis space proportionally by `weight` (on cross axes, `Overlay`, `Grid`, or anchored children, resolves cleanly to parent inner size regardless of `weight`).
- `UiSize.Percent(float fraction01)` — Fraction `[0..1]` of parent inner size (clamped to `[0..1]`).
- `UiEdges` (`Left`, `Bottom`, `Right`, `Top`): `UiEdges.All(float v)`, `UiEdges.Symmetric(float horizontal, float vertical)`, `UiEdges.Create(float left, float bottom, float right, float top)`.

### `UiStyle` Presets & Key Fields
- **Presets**:
  - `UiStyle.DefaultContainer()` — Transparent `Column`, `Fit`×`Fit`, padding `8`, gap `6`, `BlockPointer = 0`.
  - `UiStyle.DefaultPanel(ColorF? bg = null)` — Dark panel background, padding `12`, gap `8`, `BlockPointer = 1`.
  - `UiStyle.DefaultButton(FontHandle font)` — `180×40`, hover/pressed colors, centered label, `BlockPointer = 1`.
  - `UiStyle.DefaultLabel(FontHandle font, float fontScale = 0.42f, ColorF? color = null)` — Transparent, zero padding, left/top-aligned text (defaults to scale `0.42f` and white).
  - `UiStyle.DefaultProgressBar(float width = 200f, float height = 16f)` — Fixed-size bar with `2px` padding, dark track `BackgroundColor`, and cyan fill `AccentColor`.
- **9-Slice Atlas Backgrounds & `SliceScale`**: Assign an atlas `SpriteRegionData` (with `SliceBorders`) to `UiStyle.BackgroundRegion` (or `UiSystem.Image`) — `SyncToWorld` automatically emits a single-draw-call `SpriteDrawMode.Sliced` sprite tinted by `BackgroundColor` / `HoverColor` / `PressedColor`. Set `UiStyle.SliceScale` (default `1f`, serialized as `"sliceScale"` in `.ui.json`) to scale 9-slice border thickness (e.g., `0.5f` for 2× HD sprites, or `widgetHeight / sourceHeight`).
- **Custom UI Shaders, Parameters & Blend Modes**: `UiStyle` includes `CustomShader` (`ShaderHandle`), `TextCustomShader` (`ShaderHandle`), `ShaderParams` (`Vec4`), and `BlendMode` (`SpriteBlendMode`: `AlphaBlend` *(default)*, `AlphaCutout`, `Additive`). In declarative `.ui.json` layouts, author node-level `"shader"` / `"textShader"` (`UiLayoutNodeData.ShaderName` / `TextShaderName`) and style-level `"shaderParams": [x, y, z, w]` / `"blendMode"`. Register Bring Engine's 4 reusable built-in UI shaders (`BuiltInUiShaders`: `"builtin/ui_rounded_panel"`, `"builtin/ui_sheen"`, `"builtin/ui_radial_fill"`, `"builtin/ui_gradient"`) once at startup via `ShaderSystem.RegisterBuiltInUiShaders(in gpu, ref world.Assets)` (and any custom `InstancedQuad` shaders via `AssetSystem.RegisterShader`). `UiLayoutSystem.Render` resolves shader keys with **0 GC** via `AssetSystem.TryFindShader`, and `UiSystem.SyncToWorld` forwards them to `SpriteData`/`TextData` while explicitly resetting `CustomShader = ShaderHandle.Invalid`, `CustomParams = default`, and `BlendMode = SpriteBlendMode.AlphaBlend` on auxiliary widgets (focus bar, progress/slider fill/knob, toggle box) and recycled/unused pool slots so shaders never leak across frames. See [`31-html-ui-import-and-shaders.md`](31-html-ui-import-and-shaders.md) for shader parameter tables, custom HLSL templates, and HTML/CSS Flexbox UI importing.
- **Localization Auto-Fit, Ellipsis & Multiline Input**: `UiStyle` exposes `TextAutoSize` (`TextAutoSizeMode`: `None` *(default)*, `ShrinkToFit`, `BestFit`), `TextOverflow` (`TextOverflowMode`: `Overflow` *(default)*, `Ellipsis`), `MinFontScale`, `MaxFontScale`, `MaxLines`, and `Multiline` (`byte`, `1` for multiline `TextInput`). In declarative `.ui.json` files (`UiLayoutAsset`), author these inside `"style"` as `"autoSize"`, `"overflow"`, `"minFontScale"`, `"maxFontScale"`, `"maxLines"`, and `"multiline"` (omitted fields default to disabled for full backwards compatibility). When `TextAutoSize != None` or `TextOverflow == Ellipsis` on a non-wrapping button/label (`WrapText == 0`, `MaxLines == 0`), `UiSystem.SyncToWorld` automatically keeps text on 1 line (`MaxLines = 1`) and fits/truncates cleanly inside the widget's padded inner box.
- **Zero-GC `@loc:<key>` Localization Binding (`UiSystem.SetLocalization`)**: Bind a persistent `LocalizationTable*` to `UiContext.ActiveLocalization` once via `UiSystem.SetLocalization(ref *ui, locPtr)` (persists across `BeginFrame` calls until cleared via `UiSystem.ClearLocalization(ref *ui)`). When bound and valid (`locPtr != null && locPtr->IsValid`), `UiSystem.Label`, `UiSystem.Button`, `UiSystem.Toggle`, and all declarative `.ui.json` labels/buttons/toggles rendered through `UiLayoutSystem.Render` automatically resolve `"@loc:<key>"` via `LocalizationSystem.ResolveTextUtf8` before measurement and emission (**0 GC**, including localized strings > 252 UTF-8 bytes spilling into `LongTextPool`). Literal strings without the `"@loc:"` prefix pass through unchanged, editable `TextInput` user buffers are **never** mutated or localized, and a `null` or disposed (`IsValid == false`) table gracefully degrades to literal pass-through. See [`33-localization.md`](33-localization.md).
- **Flags (`byte`)**: `RichTextEnabled`, `WrapText`, `ClipChildren`, `BlockPointer`, `Disabled`, `Multiline`.

---

## 3. Startup & Immediate-Mode Frame API (`UiSystem.cs`)

### Context Creation (`UiContext.Create`)
```csharp
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Ui;

// Startup (Persistent arena):
CameraSystem.CreateOrthographicUI(ref world.Cameras, 1280f, 720f, ownerScene: uiScene, depthOrder: 100, layerMask: 1u << 31);

UiContext* ui = alloc.Persistent.Alloc<UiContext>(1, 64);
*ui = UiContext.Create(
    ref alloc.Persistent,
    whiteTexture: whiteTex,
    defaultFont: uiFont,
    maxNodes: UiContext.DefaultMaxNodes,             // 1024
    maxWidgets: UiContext.DefaultMaxWidgets,         // 1024
    frameTextBytes: UiContext.DefaultFrameTextBytes, // 65536
    uiLayerMask: 1u << 31,
    baseOverlayOrder: 100);
```

### Complete Per-Frame Example (Logic Thread / `OnViewSync`)
```csharp
// Persistent UI state held in your game/view struct (0 GC):
bool muteAudio = false;
float masterVolume = 0.75f;
float playerHp01 = 0.65f;
FixedString256 playerName = FixedString256.From("Player1");

// 1. Scale virtual UI canvas from reference resolution (0 GC) & sync orthographic UI camera:
UiSystem.ComputeScaledViewport(
    in hudLayout, // or (1920f, 1080f, windowWidth, windowHeight, UiScaleMode.Expand, 1f, ...)
    windowWidth,
    windowHeight,
    out float virtualW,
    out float virtualH);
CameraSystem.SyncOrthographicUI(ref world.Cameras, uiCamera, virtualW, virtualH);

// 2. Begin UI frame (maps window mouse coords -> virtual UI Y-up coords, hit-tests previous frame):
UiSystem.BeginFrame(
    ref *ui,
    in input,
    viewportWidth: virtualW,
    viewportHeight: virtualH,
    deltaTime: dt,
    windowWidth: windowWidth,
    windowHeight: windowHeight);

// 3. Build containers & interactive widgets immediately:
UiStyle rootStyle = UiStyle.DefaultPanel();
rootStyle.Direction = UiLayoutDirection.Column;
rootStyle.Anchor = UiAnchor.Center;
rootStyle.Width = UiSize.Fixed(420f);
rootStyle.Height = UiSize.Fit();
rootStyle.Padding = UiEdges.All(16f);
rootStyle.Gap = 10f;
rootStyle.BackgroundRegion = uiPanel9SliceRegion; // Optional 9-slice atlas region

UiStyle btnStyle = UiStyle.DefaultButton(uiFont);
btnStyle.Width = UiSize.Grow(1f);

UiStyle labelStyle = UiStyle.DefaultLabel(uiFont);

UiStyle sliderStyle = UiStyle.DefaultContainer();
sliderStyle.Width = UiSize.Grow(1f);
sliderStyle.Height = UiSize.Fixed(28f);
sliderStyle.BackgroundColor = new ColorF(0.18f, 0.21f, 0.28f, 1f);

UiStyle barStyle = UiStyle.DefaultContainer();
barStyle.Width = UiSize.Grow(1f);
barStyle.Height = UiSize.Fixed(20f);
barStyle.BackgroundColor = new ColorF(0.14f, 0.16f, 0.22f, 1f);
barStyle.AccentColor = new ColorF(0.20f, 0.80f, 0.42f, 1f);

UiSystem.BeginContainer(ref *ui, StringId.Hash("main_menu"), in rootStyle);

UiSystem.Label(ref *ui, StringId.Hash("title"), "SETTINGS", in labelStyle, in world.Assets);

if (UiSystem.Button(ref *ui, StringId.Hash("btn_play"), "PLAY", in btnStyle, in world.Assets))
{
    StartMatch();
}

if (UiSystem.Toggle(ref *ui, StringId.Hash("chk_mute"), "Mute Audio", ref muteAudio, in btnStyle, in world.Assets))
{
    AudioSystem.SetBusMuted(audio, AudioBus.Master, muteAudio);
}

if (UiSystem.Slider(ref *ui, StringId.Hash("sld_vol"), ref masterVolume, 0f, 1f, in sliderStyle, in input, keyboardStep: 0.05f))
{
    AudioSystem.SetBusVolume(audio, AudioBus.Master, masterVolume);
}

if (UiSystem.TextInput(ref *ui, StringId.Hash("txt_name"), ref playerName, in btnStyle, in input, in world.Assets))
{
    // playerName updated in-place (UTF-8, 0 GC)
}

UiSystem.ProgressBar(ref *ui, StringId.Hash("bar_hp"), playerHp01, in barStyle);

// Scrollable clipped list (GPU scissor clips children to padded inner rect):
UiStyle scrollStyle = UiStyle.DefaultPanel(new ColorF(0.06f, 0.08f, 0.12f, 0.95f));
scrollStyle.Width = UiSize.Grow(1f);
scrollStyle.Height = UiSize.Fixed(140f);
scrollStyle.Padding = UiEdges.All(8f);
scrollStyle.Gap = 6f;

UiSystem.BeginScrollArea(ref *ui, StringId.Hash("item_list"), in scrollStyle);
for (int i = 0; i < 8; i++)
{
    // Pre-hash IDs at startup in hot loops to keep 0 GC!
    if (UiSystem.Button(ref *ui, s_itemIds[i], s_itemLabels[i], in btnStyle, in world.Assets))
    {
        SelectItem(i);
    }
}

UiSystem.EndScrollArea(ref *ui);
UiSystem.EndContainer(ref *ui);

// 4. Solve 2-pass layout, update WidgetStates, and process spatial keyboard/gamepad focus:
UiSystem.EndFrameAndLayout(ref *ui, in input);

// 5. Synchronize resolved sprites & SDF text into EngineWorld's reusable pool (0 GC, 0 churn):
UiSystem.SyncToWorld(ref *ui, ref world, uiScene);

// 6. Input consumption guards (prevent UI clicks/keys from triggering gameplay):
bool blockGameplayMouse = ui->ConsumedMouse != 0;
bool blockGameplayKeys = ui->ConsumedKeyboard != 0;
```

### Main-Thread OS Text Input & CJK IME Positioning Sync
When a `TextInput` or `MultilineTextInput` widget is focused, `ui->WantsOsTextInput` is set to `1` (plus `ui->WantsMultilineTextInput` when `Multiline != 0`), and `ui->FocusedTextInputRect` / `ui->FocusedTextInputCaretPos` hold the active widget's virtual UI rect and live caret position (clicking outside or pressing `Escape` / `GamepadButton.East` while not IME-composing blurs it and resets `WantsOsTextInput` to `0`). Toggle SDL text input and anchor the OS IME candidate popup on the **Main Thread**:
```csharp
if (ui->WantsOsTextInput != 0)
{
    bool multiline = ui->WantsMultilineTextInput != 0;
    if (ui->FocusedId != lastFocusedTextInputId)
    {
        if (osTextInputActive)
        {
            PlatformSystem.ClearComposition(ref window);
        }

        lastFocusedTextInputId = ui->FocusedId;
    }

    if (!osTextInputActive || osTextInputMultiline != multiline)
    {
        PlatformSystem.StartTextInput(ref window, multiline);
        osTextInputActive = true;
        osTextInputMultiline = multiline;
    }

    PlatformSystem.SetTextInputAreaFromUiRect(
        ref window,
        in ui->FocusedTextInputRect,
        ui->FocusedTextInputCaretPos.X,
        virtualW,
        virtualH);
}
else if (osTextInputActive)
{
    PlatformSystem.ClearComposition(ref window);
    PlatformSystem.ClearTextInputArea(ref window);
    PlatformSystem.StopTextInput(ref window);
    osTextInputActive = false;
    osTextInputMultiline = false;
    lastFocusedTextInputId = StringId.Empty;
}
```

---

## 4. Complete `UiSystem` Method Reference

| Method | Signature & Behavior |
|---|---|
| `SetLocalization` / `ClearLocalization` | `void SetLocalization(ref UiContext ui, LocalizationTable* loc)` / `void ClearLocalization(ref UiContext ui)` — Binds/unbinds `UiContext.ActiveLocalization` (persists across `BeginFrame`). When valid (`IsValid == true`), non-editable UI strings (`Label`, `Button`, `Toggle`, and `.ui.json` layouts) starting with `"@loc:"` resolve via `LocalizationSystem.ResolveTextUtf8` with 0 GC; editable `TextInput` buffers are never localized, and `null`/disposed tables degrade safely to literal pass-through. |
| `ComputeScaledViewport` | `ComputeScaledViewport(float refWidth, float refHeight, float windowWidth, float windowHeight, UiScaleMode mode, float matchWidthOrHeight, out float virtualWidth, out float virtualHeight)` (plus `in UiLayoutAsset` overload) — Deterministic 0-GC Canvas Scaler computing `(virtualWidth, virtualHeight)` for `ConstantPixelSize`, `Expand`, `MatchWidthOrHeight` (log2 blend), or `Shrink`. Pair with `CameraSystem.SyncOrthographicUI`. |
| `BeginFrame` | `BeginFrame(ref UiContext ui, in InputState input, float viewportWidth, float viewportHeight, float deltaTime, float windowWidth = 0f, float windowHeight = 0f)` — Resets frame tree, maps pointer coordinates matching `CreateOrthographicUI` aspect projection, hit-tests previous frame rects/clips, routes wheel/right-stick scroll to the topmost hit widget's `PrevScrollOwnerId`, and clears focus on outside/non-focusable click. |
| `BeginContainer` / `EndContainer` | `int BeginContainer(ref UiContext ui, StringId id, in UiStyle style)` / `void EndContainer(ref UiContext ui)` — Opens/closes a `Column`, `Row`, `Overlay`, or `Grid` container. Tracks `ParentOverflowDepth` safely if `MaxNodes` or `MaxParentStack` is exceeded. |
| `BeginScrollArea` / `EndScrollArea` | `int BeginScrollArea(ref UiContext ui, StringId id, in UiStyle style)` / `void EndScrollArea(ref UiContext ui)` — Vertically scrollable clipped container (`ClipChildren = 1`, `BlockPointer = 1`, mouse wheel + gamepad right stick + auto scroll-into-view). |
| `Panel` | `int Panel(ref UiContext ui, StringId id, in UiStyle style)` — Decorative box, 9-slice panel, spacer, or pointer-blocking modal backdrop (`BlockPointer = 1`). |
| `Label` | `int Label(ref UiContext ui, StringId id, ReadOnlySpan<char> text, in UiStyle style, in AssetRegistry assets)` — Static or inline rich-text (`RichTextEnabled = 1`) Unicode SDF label; auto-measures intrinsic size. |
| `Image` | `int Image(ref UiContext ui, StringId id, in SpriteRegionData region, in UiStyle style, ColorF? tint = null)` — Atlas sprite/icon widget; defaults `Fit` dimensions to `region.PixelSize`. |
| `Button` | `bool Button(ref UiContext ui, StringId id, ReadOnlySpan<char> label, in UiStyle style, in AssetRegistry assets)` — Focusable button; returns `true` on mouse click release or `Return`/`KpEnter`/`Space`/`GamepadButton.South` while focused. |
| `Toggle` | `bool Toggle(ref UiContext ui, StringId id, ReadOnlySpan<char> label, ref bool isChecked, in UiStyle style, in AssetRegistry assets)` — Focusable checkbox; toggles `isChecked` and returns `true` when changed. |
| `Slider` | `bool Slider(ref UiContext ui, StringId id, ref float value, float minValue, float maxValue, in UiStyle style, in InputState input, float keyboardStep = 0.05f)` — Horizontal slider supporting mouse drag and `Left`/`Right`/`DPadLeft`/`DPadRight` adjustment when focused; returns `true` when changed. |
| `ProgressBar` | `int ProgressBar(ref UiContext ui, StringId id, float progress01, in UiStyle style)` — Non-interactive progress bar clamped to `[0..1]` filled with `Style.AccentColor`. |
| `TextInput` | `bool TextInput(ref UiContext ui, StringId id, ref FixedString256 buffer, in UiStyle style, in InputState input, in AssetRegistry assets)` — Single-line or multiline (`style.Multiline = 1`) UTF-8 text editor (Left/Right/Home/End + Up/Down & Enter newline in multiline mode, Backspace/Delete by full UTF-8 rune, rune-boundary truncation safety, live inline CJK IME composition rendering with underline & clause highlight, blinking caret, `SuppressEditingKeysForIme` protection so Backspace/Enter/Escape never corrupt committed text during IME composition); returns `true` when committed text is modified. |
| `MultilineTextInput` | `bool MultilineTextInput(ref UiContext ui, StringId id, ref FixedString256 buffer, in UiStyle style, in InputState input, in AssetRegistry assets)` — Convenience wrapper enabling `Multiline = 1` and CJK-aware `WrapText = 1` on `TextInput`. |
| `EndFrameAndLayout` | `void EndFrameAndLayout(ref UiContext ui, in InputState input)` — Runs 2-pass layout, evicts stale `WidgetStates` when needed, persists hit-test state, and runs keyboard/gamepad focus navigation. |
| `SyncToWorld` | `void SyncToWorld(ref UiContext ui, ref EngineWorld world, SceneId uiScene)` — Updates pooled `SpriteData`/`TextData` entities on `EngineWorld` and hides unused pool slots (`Visible = 0`). |
| `ClearWorldPool` | `void ClearWorldPool(ref UiContext ui, ref EngineWorld world)` — Destroys all pooled UI entities on `EngineWorld` and resets pool counters. |
| `TryGetNodeRect` | `bool TryGetNodeRect(in UiContext ui, StringId id, out Vec4 rect)` — Reads the resolved `(x, y, width, height)` rect for a widget laid out on the current frame. |

---

## 5. Keyboard, Gamepad Navigation & Modal Rendering Order

### Spatial Focus & Scrolling
- **Linear & Spatial Navigation**: `Tab`/`Shift+Tab` cycles focus linearly; Arrow keys, Gamepad D-Pad (`DPadUp`/`Down`/`Left`/`Right`), and Gamepad Left Stick (with `0.45f` deadzone and `0.22s` repeat) move focus to the nearest focusable widget in that direction.
- **Confirm / Cancel / Blur**: `Return`/`KpEnter`/`Space`/`GamepadButton.South` activates focused buttons and toggles (always setting `ui.ConsumedKeyboard = 1`); `Escape`/`GamepadButton.East` blurs a focused `TextInput`; clicking empty space or a non-focusable panel (`BlockPointer = 1`) also blurs `ui.FocusedId`.
- **Auto Scroll-Into-View**: Focusing a widget inside a `ScrollArea` adjusts `ScrollY` against the `ScrollArea`'s padded inner rect so the focused control stays fully visible inside the scissor clip.
- **Obscured Scroll Protection**: `BeginFrame` routes wheel / right-stick scroll only to the `PrevScrollOwnerId` of the topmost pointer hit — a covering `BlockPointer = 1` modal panel prevents scrolling an obscured `ScrollArea` behind it.

> [!IMPORTANT]
> **Overlapping Modal Dialogs & Sprite-Before-Text Render Order**:
> Within a single camera pass, `BatchRenderer` renders **all sprites before all SDF text**. If a modal dialog panel is drawn on the same UI camera as underlying UI containing text, the lower panel's SDF text will draw on top of the modal's background sprite.
> To render crisp overlapping modal dialogs cleanly, give the modal layer a **separate higher-`DepthOrder` orthographic UI camera** (for example, `DepthOrder = 110` on a dedicated layer mask such as `1u << 29`, excluded from your 3D world camera's `LayerMask`) and sync a dedicated modal `UiContext` created with the matching `uiLayerMask`.

### Teardown & Scene Unload
Call `UiSystem.ClearWorldPool(ref *ui, ref world)` when explicitly tearing down a UI screen or unloading its scene so pooled entities return immediately to `EngineWorld` (or zero the `UiContext` in `OnUnload` when `UiContext` lives inside the scene's own `SceneArena`, as `SceneSystem.UnloadScene` automatically destroys all entities owned by that scene and disposes the arena).

> **Pointer-Free HUD Blueprint**: For a complete zero-raw-pointer HUD + cold `StringTable` localization example integrated into a real additive HUD scene, see [`src/ShowcaseGame/View/GameViewSystems.cs`](../../src/ShowcaseGame/View/GameViewSystems.cs) (`OnHudLoad` / `OnHudViewSync`) and [`28-safe-handles-and-cold-content.md`](28-safe-handles-and-cold-content.md).
