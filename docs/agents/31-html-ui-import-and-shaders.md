# Agent Guide 31 — HTML/CSS Flexbox UI Importer & UI Shaders

> **Audience**: AI coding agents and UI designers creating polished, high-parity game UIs for Bring Engine from HTML/CSS Flexbox, paired with 2× HiDPI 9-slice baking and built-in or custom HLSL UI shaders.
> **Related Guides**: [`25-ui-layout-and-widgets.md`](25-ui-layout-and-widgets.md) (`UiSystem` & Canvas Scaler), [`13-asset-compression-atlases-and-9slice.md`](13-asset-compression-atlases-and-9slice.md) (BC1/BC3 Atlasing & 9-Slice), [`06-2d-sprites-in-3d-and-batching.md`](06-2d-sprites-in-3d-and-batching.md) (`SpriteGpuInstance` & HLSL conventions), [`29-authoring-data-and-bring-editor.md`](29-authoring-data-and-bring-editor.md) (Canonical 3-Folder Layout & `BringEditor`).

---

## 1. End-to-End Architecture & Workflow

Bring Engine lets you design rich game screens (title menus, HUDs, inventory grids, dialogue windows, pause/settings overlays) in standard **HTML/CSS Flexbox**, verify them in a browser, and export them directly into Bring Engine's zero-GC runtime formats via **`tools/BringUiImport/`**:

1. **Author in HTML/CSS** at your target reference canvas (`1920×1080` or `1280×720`) using Flexbox + semantic `data-ui-*` hints.
2. **Import with `bring-ui-import.mjs`** (or extract via Playwright MCP + `--dom-json`):
   - **Layout stays live Bring Engine Flexbox & Anchors** (`Row`, `Column`, `Overlay`, `Grid`, `ScrollArea`, 9 `UiAnchor` presets, `Fit`/`Fixed`/`Grow`/`Percent`, `UiScaleMode`).
   - **Text stays live crisp SDF Text** (hidden during chrome capture so text is never rasterized into PNGs; `fontScale` is calibrated from CSS `font-size` against `--font-base-px`).
   - **Visual chrome** (rounded cards, borders, gradients, drop shadows, glossy buttons, SVG emblems) is compiled via ONE of three paths:
     1. **Auto-Baked 2× HiDPI Transparent PNGs** (`deviceScaleFactor: 2`) under `raw_assets/<bundle>/ui/`, **deduplicated by SHA-256** (identical buttons share 1 atlas region), with **auto-computed 9-slice borders `[L, B, R, T]`** merged non-destructively into `raw_assets/<bundle>/pack.json` and `sliceScale = 1 / bakeScale` (`0.5`).
     2. **Built-In / Custom UI Shaders** (`data-ui-render="shader"` or `data-ui-shader="builtin/..."` / `"assets/shaders/..."`) with `shaderParams: [x, y, z, w]` and `blendMode` (`AlphaBlend` / `AlphaCutout` / `Additive`).
     3. **Zero-Texture Solid Quads** for plain flat rectangular backgrounds.
3. **Pack into `.bpack`** (`--pack`, `BringPacker`, or `BringEditor`'s **Pack** button) so all baked UI PNGs ship inside a single BC3-compressed texture atlas (**zero loose PNGs in `dist/`**) and render in 1 instanced GPU draw call.
4. **Render at 0 GC** in C# via `UiLayoutSystem.TryLoadFromFile` + `UiSystem.ComputeScaledViewport` + `UiLayoutSystem.Render` (and refine anytime in `BringEditor --workspace ui`).

---

## 2. HTML/CSS Authoring Rules for 1:1 Visual Parity

Follow these golden rules when authoring HTML UI blueprints so the browser preview and Bring Engine viewport match pixel-for-pixel:

1. **Fixed Reference Canvas + `border-box`**:
   ```css
   * { box-sizing: border-box; margin: 0; padding: 0; }
   html, body { width: 1920px; height: 1080px; overflow: hidden; }
   ```
   Mark the outer screen wrapper with `data-ui-root`, `data-ui-name="..."`, and optional `data-ui-scale-mode="Expand"` / `data-ui-scale-match="1"`.
2. **Use Standard Flexbox & Anchored Overlays**:
   - Prefer `display: flex` (`flex-direction: row | column`, `flex-wrap: wrap` for `Grid`), `gap` / `row-gap` / `column-gap`, `padding`, `align-items`, `justify-content`, and `flex-grow`.
   - Use `position: absolute` with `top`/`right`/`bottom`/`left` (and `transform: translate(-50%, -50%)` for centering) for HUD panels pinned to screen edges — `dom-to-bring.mjs` converts CSS Y-down coordinates into Bring Engine Y-up `UiAnchor` + `anchorOffset` algebraically.
3. **Remember Bring Engine's Leaf-Widget Rule**:
   - Only `Container` and `ScrollArea` can have child UI nodes in `UiLayoutAsset`.
   - `Label`, `Image`, `Button`, `Toggle`, `Slider`, `ProgressBar`, and `TextInput` are **leaf nodes**. Keep `<button>` content text-only (if you want a compound button with an icon + label, place an icon `Image` beside a `Button` inside a `Row` container, or bake the icon into the button chrome).
   - For `<div data-ui-kind="ProgressBar">`, you may include a visual preview child `<div class="fill" data-ui-fill>` in HTML so the browser preview looks great — the importer extracts its color into `style.accentColor` and hides it during track chrome baking!
4. **Keep Text Static & Readable**:
   - Match your HTML `font-family` proportions to your packed Bring `.ttf` font and set `--font-base-px` to match your `pack.json` `fonts[].pixel_size` (default `48`; use `--font-base-px 64` if your `.ttf` is baked at `pixel_size: 64`).
   - Use `white-space: nowrap` for single-line HUD labels and buttons; omit `nowrap` (or add `data-ui-wrap="true"`) on fixed-width paragraphs.
5. **Avoid Unsupported CSS Constructs** (the importer emits warnings when encountered):
   - `backdrop-filter: blur(...)` — Bring UI does not sample the scene backbuffer behind individual widgets; use translucent dark cards (`rgba(15, 23, 42, 0.92)`) instead.
   - `transform: rotate(...)` / `skew(...)` / `scale(...)` on layout containers — pure `translate(...)` for centering IS supported, but non-axis-aligned layout rects are not.
   - `clip-path` — use `overflow: hidden` / `ScrollArea` (hardware `SDL_SetGPUScissor`) or a shader mask (`builtin/ui_rounded_panel` / `builtin/ui_radial_fill`).
   - `flex-direction: row-reverse | column-reverse` and `justify-content: space-around | space-evenly` (approximated as non-reversed / `SpaceBetween`).
   - Outset `box-shadow` extending far outside an element's border-box: Chromium element screenshots clip to the element's border-box, so prefer subtle inset highlights/borders, or place a decorative glow panel behind a card if you need wide outer bloom.

---

## 3. Complete `data-ui-*` Attribute Reference

| Attribute | Values / Example | Effect in `.ui.json` / Importer |
|---|---|---|
| `data-ui-root` | boolean attribute | Selects the root UI canvas element (defaults to `body > :first-child` or `body`). |
| `data-ui-id` | `"btn_play"` | Stable `StringId` key (max 60 UTF-8 bytes, unique across layout) polled via `UiLayoutSystem.WasClicked(in state, StringId.Hash("btn_play"))`. |
| `data-ui-name` | `"Play Button"` | Human-readable display name shown in `BringEditor`'s UI Tree (on root, sets layout `name`). |
| `data-ui-kind` | `Container` \| `ScrollArea` \| `Label` \| `Image` \| `Button` \| `Toggle` \| `Slider` \| `ProgressBar` \| `TextInput` | Overrides automatic tag/role inference. |
| `data-ui-direction` | `Column` \| `Row` \| `Overlay` \| `Grid` | Overrides CSS `display` / `flex-direction` / `flex-wrap` inference. |
| `data-ui-anchor` | `TopLeft` \| `TopCenter` \| `TopRight` \| `MiddleLeft` \| `Center` \| `MiddleRight` \| `BottomLeft` \| `BottomCenter` \| `BottomRight` \| `None` | Pins node to parent inner anchor and computes exact Y-up `anchorOffset`. |
| `data-ui-width` / `data-ui-height` | `"fit"`, `"fit:120"`, `"grow"`, `"grow:2"`, `"50%"`, `"320px"` | Explicit `UiSize` override. |
| `data-ui-scale-mode` | `Expand` \| `MatchWidthOrHeight` \| `Shrink` \| `ConstantPixelSize` | Root-level `UiScaleMode` (default `Expand`). |
| `data-ui-scale-match` | `0..1` (e.g. `"0.5"`, `"1"`) | Root-level `scaleMatch` blend factor (default `1`). |
| `data-ui-render` | `auto` \| `bake` \| `shader` \| `solid` | Per-node override: force 2× PNG chrome bake, analytical built-in shader, or flat solid quad. |
| `data-ui-slice` | `"16,16,16,16"` (`L,B,R,T` CSS px), `"16"`, or `"none"` | Explicit 9-slice border insets in CSS px (multiplied by `bakeScale` into `pack.json`, clamped strictly to `< pixelW`/`< pixelH`). |
| `data-ui-atlas-region` | `"ui/custom_panel"` | Bind an existing hand-authored atlas region instead of baking a new PNG. |
| `data-ui-shader` | `"builtin/ui_rounded_panel"`, `"builtin/ui_gradient"`, `"builtin/ui_sheen"`, `"builtin/ui_radial_fill"`, or `"assets/shaders/foo.hlsl"` | Sets node-level `"shader"`. Procedural shaders skip baking; overlay/mask shaders (`ui_sheen`, `ui_radial_fill`, custom) can run on top of baked 9-slice sprites! |
| `data-ui-text-shader` | `"assets/shaders/gold_text.hlsl"` | Sets optional node-level `"textShader"` for SDF text widgets. |
| `data-ui-shader-params` | `"0.6,0.18,0.45,0.35"` | Sets `style.shaderParams` (`[x, y, z, w]` 4 floats). |
| `data-ui-blend` | `AlphaBlend` \| `AlphaCutout` \| `Additive` | Sets `style.blendMode` (matches `SpriteBlendMode`). |
| `data-ui-font` | `"fonts/inter"` or `"main_font"` | Sets node-level `"font"` key resolved from `AssetRegistry` (blank uses `UiContext.DefaultFont`). |
| `data-ui-min` / `data-ui-max` / `data-ui-value` | numeric (e.g. `"0"`, `"100"`, `"68"`) | Sets `min`, `max`, `defaultFloat` for `Slider` / `ProgressBar`. |
| `data-ui-checked` | `"true"` \| `"false"` | Sets `defaultBool` for `Toggle`. |
| `data-ui-hover-color` / `data-ui-pressed-color` | CSS color (`#RRGGBB[AA]`, `rgba(...)`) | Explicit `style.hoverColor` / `style.pressedColor` (all channels `[0..1]`). |
| `data-ui-accent-color` / `data-ui-focus-color` | CSS color | Explicit `style.accentColor` (bar fill / toggle box) / `style.focusedBorderColor`. |
| `data-ui-wrap` / `data-ui-rich-text` | `"true"` \| `"false"` | Sets `style.wrapText` / `style.richTextEnabled` (enables inline `<color>`, `<scale>`, `<outline>`, `<glow>` tags). |
| `data-ui-block-pointer` / `data-ui-visible` / `data-ui-disabled` | `"true"` \| `"false"` | Overrides `style.blockPointer`, `node.visible`, and `style.disabled`. |
| `data-ui-fill` | boolean attribute on inner fill child | Marks a preview fill child inside a `ProgressBar`/`Slider` for automatic `accentColor` & value extraction. |

---

## 4. CSS → Bring Engine `UiStyle` Mapping Table

| HTML / CSS Construct | Bring Engine `.ui.json` Field | Exact Conversion Formula / Notes |
|---|---|---|
| `display: flex; flex-direction: row` | `style.direction: "Row"` | `style.gap = columnGap` |
| `display: flex; flex-direction: column` | `style.direction: "Column"` | `style.gap = rowGap` |
| `display: grid` or `flex-wrap: wrap` | `style.direction: "Grid"` | `style.gap = columnGap`, `style.crossGap = rowGap` |
| `position: relative` with absolute children | `style.direction: "Overlay"` | Children placed via `anchor` + `anchorOffset` |
| `overflow-y: auto \| scroll` | `kind: "ScrollArea"` | `clipChildren: true`, `blockPointer: true` (GPU `SDL_SetGPUScissor`) |
| `flex-grow: W` (on parent main axis) | `{ "mode": "Grow", "value": W }` | Proportional share of remaining main-axis space |
| `width: 50%` | `{ "mode": "Percent", "value": 0.5 }` | **Fraction in `[0..1]`** (NOT `50`!) |
| `width: 320px` | `{ "mode": "Fixed", "value": 320 }` | Exact virtual UI pixels (`Image` always uses `Fixed` CSS px so 2× baked PNGs never render 2× too large) |
| `width: auto` / `fit-content` (Labels) | `{ "mode": "Fit", "value": 0 }` | Shrink-wraps to text/children intrinsic bounds |
| `padding` + `border-width` | `style.padding: { left, bottom, right, top }` | `padEdge = cssPaddingEdge + cssBorderWidthEdge` so content matches `box-sizing: border-box` |
| `align-items` | `style.alignItems` | `flex-start`→`Start`, `center`→`Center`, `flex-end`→`End`, `stretch`/`normal`→`Stretch` |
| `justify-content` | `style.justifyContent` | `flex-start`→`Start`, `center`→`Center`, `flex-end`→`End`, `space-between`→`SpaceBetween` |
| `position: absolute` (CSS Y-down) | `style.anchor` + `style.anchorOffset: [dx, dy]` | Y-up conversion: `yBring = parentInnerH - relTop - h`; e.g. `TopLeft` `top: 16px, left: 16px` → `[16, -16]`, `BottomRight` `bottom: 24px, right: 24px` → `[-24, 24]` |
| `font-size: S px` | `style.fontScale` | `S / fontBasePx` (default `fontBasePx = 48`; e.g. `24px` → `0.5`) |
| `line-height: L px` | `style.lineSpacing` | `L / S` (defaults to `1.15` when `"normal"`) |
| `color` / `background-color` | `[r, g, b, a]` floats in `[0..1]` | Multiplied by CSS `opacity`; baked sprite nodes emit `[1, 1, 1, 1]` tint so colors are never double-multiplied |
| `border-radius` + `border-width` + `box-shadow` | `pack.json` `slice: [L, B, R, T]` + `style.sliceScale` | `sliceEdge = ceil((rad + bw + shadow) * bakeScale)`, clamped strictly `< pixelW` / `< pixelH`; `sliceScale = 1 / bakeScale` (`0.5` at 2×) |

---

## 5. Baking vs. Built-In UI Shaders vs. Custom HLSL Shaders

### Choosing the Right Strategy
| Visual Look | Recommended Mode | Draw Calls & VRAM |
|---|---|---|
| Flat rectangular backdrop / divider | Automatic (`solid`) | **0 texture bytes**, 1 instanced draw call |
| Rounded panel with optional rim/border | `data-ui-render="shader"` or `builtin/ui_rounded_panel` | **0 texture bytes**, resolution-independent SDF anti-aliasing at 4K |
| Angled 2-stop gradient panel with rounded corners | `data-ui-render="shader"` or `builtin/ui_gradient` | **0 texture bytes**, smooth analytical gradient |
| Rich card with layered shadows, bevels, multi-stop gradients, asymmetric radii, or `<svg>` icon | Default (`auto` / `bake` at `--bake-scale 2`) | Shared BC3 atlas page, SHA-256 deduplicated, crisp 9-slice (`sliceScale: 0.5`) |
| Animated foil/sheen CTA button | Baked 9-slice button + `data-ui-shader="builtin/ui_sheen"` | Continuous diagonal sheen across all 9 sub-quads via widget-wide `LocalUv` |
| Circular/donut cooldown or radial gauge | `data-ui-shader="builtin/ui_radial_fill"` (+ optional `data-ui-blend="Additive"`) | Smooth 360° analytical radial mask, live-tweenable `shaderParams.x` |
| Bespoke holographic / glitch / dissolve UI panel | `data-ui-shader="assets/shaders/my_ui.hlsl"` | Custom `SDL_shadercross` HLSL with full `LocalUv`, `LocalSize`, and `CameraPosTime.w` |

### Built-In UI Shaders (`BuiltInUiShaders`)
Register all 4 built-in UI shaders once at startup with `ShaderSystem.RegisterBuiltInUiShaders(in gpu, ref world.Assets)` (zero-GC `AssetRegistry.ShaderByName` lookup):

| Shader Key (`node.shader`) | `style.shaderParams = [x, y, z, w]` | Notes |
|---|---|---|
| `"builtin/ui_rounded_panel"` | `x`: corner radius (UI px, clamped to `min(w,h)*0.5`)<br>`y`: border width (UI px, `0` = none)<br>`z`: border rim boost (`>0` brightens rim, `<0` darkens)<br>`w`: vertical top-to-bottom gradient strength (`0` = flat) | Analytical `fwidth`-antialiased SDF rounded rectangle masking `SpriteTex * Color`. Works with or without a texture. |
| `"builtin/ui_gradient"` | `x`: angle in radians (`0` = top-to-bottom / CSS `180deg`, `+PI/2` = left-to-right / CSS `90deg`, `+PI/4` = top-left to bottom-right / CSS `135deg`)<br>`y`: corner radius (UI px)<br>`z`: end-stop brightness factor (e.g. `0.65` dims end to 65%, `1.3` brightens; `<=0` defaults to `0.65`)<br>`w`: radial highlight / vignette strength | Angled 2-stop gradient starting from `style.backgroundColor`. |
| `"builtin/ui_sheen"` | `x`: sweep speed (default `~0.6` when `<=0`)<br>`y`: band width (default `~0.18` when `<=0`)<br>`z`: intensity (default `~0.45` when `<=0`)<br>`w`: diagonal slope / tilt | Animated glossy foil sweep driven by `CameraPosTime.w` across `LocalUv`, preserving `SpriteTex * Color` alpha. Works seamlessly on 9-sliced baked buttons! |
| `"builtin/ui_radial_fill"` | `x`: fill fraction `[0..1]`<br>`y`: start angle offset in turns (`0` = 12 o'clock)<br>`z`: inner ring radius `[0..0.5]` (`0` = pie, `>0` = donut ring)<br>`w`: direction (`>=0` clockwise, `<0` counter-clockwise) | Smooth 360° radial cooldown / ultimate charge ring. Pair with `blendMode: "Additive"` for glowing HUD gauges. |

### Writing a Custom UI HLSL Shader (`assets/shaders/my_ui_panel.hlsl`)
Custom UI/Sprite shaders use `ShaderVertexLayout.InstancedQuad`, `SDL_shadercross` register spaces (`space0`..`space3`), `#pragma pack_matrix(column_major)`, and the upgraded 144-byte `SpriteGpuInstance` (including `LocalUvRect` and `LocalSizeAndFlags`, which seamlessly interpolate `LocalUv` from `(0, 0)` top-left to `(1, 1)` bottom-right across **all 9 sub-quads** of a 9-slice widget!):

```hlsl
#pragma pack_matrix(column_major)

struct SpriteGpuInstance
{
    float4x4 Model;
    float4 UvRect;            // Atlas UV rect (u0, v0, uW, vH)
    float4 Color;             // RGBA tint
    float4 CustomParams;      // Forwarded from UiStyle.ShaderParams / SpriteData.CustomParams
    float4 LocalUvRect;       // Whole-widget [0..1] UV sub-range (continuous across 9-slice!)
    float4 LocalSizeAndFlags; // (fullWidth, fullHeight, sliceScale, reserved)
};

StructuredBuffer<SpriteGpuInstance> Sprites : register(t0, space0);

cbuffer CameraUniformsVS : register(b0, space1)
{
    float4x4 ViewProj;
    float4 CameraPosTime; // xyz = camera pos, w = elapsed seconds
};

cbuffer BatchUniformsVS : register(b1, space1)
{
    uint BaseInstance;
    uint3 _BatchPad;
};

struct PSInput
{
    float4 ClipPos      : SV_Position;
    float2 Uv           : TEXCOORD0;
    float4 Color        : TEXCOORD1;
    float4 CustomParams : TEXCOORD2;
    float2 LocalUv      : TEXCOORD3; // [0..1] across entire widget (even when 9-sliced!)
    float2 LocalSize    : TEXCOORD4; // Full widget width & height in virtual UI px
};

static const float2 QuadPositions[4] = {
    float2(0.0, 0.0), float2(1.0, 0.0), float2(1.0, 1.0), float2(0.0, 1.0)
};
static const float2 QuadUvs[4] = {
    float2(0.0, 1.0), float2(1.0, 1.0), float2(1.0, 0.0), float2(0.0, 0.0)
};

PSInput VSMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    SpriteGpuInstance sp = Sprites[BaseInstance + instanceId];
    float2 q = QuadPositions[vertexId & 3u];
    float2 qUv = QuadUvs[vertexId & 3u];

    PSInput o;
    o.ClipPos = mul(ViewProj, mul(sp.Model, float4(q.x, q.y, 0.0, 1.0)));
    o.Uv = sp.UvRect.xy + qUv * sp.UvRect.zw;
    o.Color = sp.Color;
    o.CustomParams = sp.CustomParams;
    o.LocalUv = sp.LocalUvRect.xy + qUv * sp.LocalUvRect.zw;
    o.LocalSize = sp.LocalSizeAndFlags.xy;
    return o;
}

SamplerState SpriteSamp : register(s0, space2);
Texture2D SpriteTex : register(t0, space2);

cbuffer CameraUniformsPS : register(b0, space3)
{
    float4x4 ViewProjPS;
    float4 CameraPosTimePS;
};

float4 PSMain(PSInput input) : SV_Target0
{
    float4 col = SpriteTex.Sample(SpriteSamp, input.Uv) * input.Color;
    // Example: subtle horizontal scanline shimmer using whole-widget LocalUv & LocalSize
    float scan = 0.92 + 0.08 * sin(input.LocalUv.y * input.LocalSize.y * 0.8 + CameraPosTimePS.w * 4.0);
    col.rgb *= lerp(1.0, scan, saturate(input.CustomParams.x));
    if (col.a <= 0.002)
        discard;
    return col;
}
```

Compile and register the custom shader at startup (cold path) so `.ui.json` references it with **0 GC** per frame:
```csharp
ShaderSystem.RegisterBuiltInUiShaders(in gpu, ref world.Assets);

ShaderHandle holoUi = ShaderSystem.CompileFromFile(
    ref gpu,
    "assets/shaders/my_ui_panel.hlsl",
    "my_ui_panel",
    ShaderVertexLayout.InstancedQuad);
AssetSystem.RegisterShader(ref world.Assets, StringId.Hash("assets/shaders/my_ui_panel.hlsl"), holoUi);
```

---

## 6. CLI & Playwright MCP Workflows

### Workflow A — Direct CLI with Live Chromium Baking (Recommended)
```bash
# 1. One-time optional Playwright install (auto-falls back to system Edge/Chrome if Chromium binary isn't downloaded)
npm install --prefix tools/BringUiImport playwright

# 2. Import HTML directly into a Bring Engine game's canonical 3-folder structure + pack .bpack
node tools/BringUiImport/bring-ui-import.mjs \
  --html design/main_menu.html \
  --project D:/games/Aetherfall \
  --bundle ui \
  --width 1920 --height 1080 \
  --bake-scale 2 \
  --font-base-px 48 \
  --preview-out build/qa/main_menu_html.png \
  --pack
```

### Workflow B — AI Agent with Playwright MCP (Zero Local Playwright Install)
When an AI agent already has Playwright MCP open while iterating on an HTML/CSS design:
1. Resize the Playwright MCP page to `1920×1080` and take a screenshot for visual inspection.
2. Run `extractDomSnapshot` from `tools/BringUiImport/extract-dom.js` inside `browser_evaluate` (pass the output of `getMcpEvaluateScript({ width: 1920, height: 1080 })`) and write the JSON result to `scratch/main_menu.snapshot.json`.
3. Compile offline with zero browser dependencies:
   ```bash
   node tools/BringUiImport/bring-ui-import.mjs \
     --dom-json scratch/main_menu.snapshot.json \
     --project D:/games/Aetherfall \
     --bundle ui \
     --render-mode shader
   ```
   *(Tip: Using `--render-mode shader` in offline MCP mode produces a 100% ready-to-render `.ui.json` with zero PNG capture needed! For complex drop shadows/SVGs, run Workflow A once design iteration settles.)*

### Loading & Driving the Imported `.ui.json` in C# (0 GC)
```csharp
// Startup / OnLoad (once):
ShaderSystem.RegisterBuiltInUiShaders(in gpu, ref world.Assets);
UiLayoutSystem.TryLoadFromFile("assets/ui/main_menu.ui.json", ref sceneArena, out UiLayoutAsset menuAsset, out string err);
UiLayoutState menuState = UiLayoutSystem.CreateState(ref sceneArena, in menuAsset);

// Per-frame ViewSync (0 GC allocations):
UiSystem.ComputeScaledViewport(in menuAsset, windowW, windowH, out float virtualW, out float virtualH);
CameraSystem.SyncOrthographicUI(ref world.Cameras, uiCam, virtualW, virtualH);
UiSystem.BeginFrame(ref *ui, in input, virtualW, virtualH, dt, windowW, windowH);
UiLayoutSystem.Render(ref *ui, in menuAsset, ref menuState, in input, in world.Assets);
UiSystem.EndFrameAndLayout(ref *ui, in input);
UiSystem.SyncToWorld(ref *ui, ref world, uiScene);

// Poll interactions (pre-hash StringIds at startup for 0 GC):
if (UiLayoutSystem.WasClicked(in menuState, s_btnPlayId))
{
    StartCampaign();
}
```

---

## 7. Visual Parity QA Checklist

Before shipping an imported UI screen, verify every item below:

- [ ] **Reference Screenshot Side-by-Side**: Compare `--preview-out <ref.png>` against `BringEditor --workspace ui --open assets/ui/<screen>.ui.json` (or live game window) at `1920×1080`.
- [ ] **Aspect Ratio Stress Test**: Switch `BringEditor`'s UI viewport presets across `1920×1080` (16:9), `1280×800` (Steam Deck 16:10), and `2560×1080` (21:9 ultrawide) and verify every `TopLeft`..`BottomRight` anchored panel stays pinned cleanly without clipping or overlapping.
- [ ] **9-Slice Crispness & `sliceScale`**: Verify rounded corners and borders stay unstretched and match exact CSS thickness (`sliceScale = 0.5` for 2× PNGs). Fine-tune any border visually in `BringEditor`'s Sprite 9-Slice Editor if needed.
- [ ] **Deduplication & Atlas Hygiene**: Confirm identical buttons/cards share one `atlasRegion` in `.ui.json` and one entry in `raw_assets/<bundle>/pack.json`, and run `BringPacker --verify-no-loose-textures dist` before release.
- [ ] **Live SDF Text Calibration**: Confirm text sizes and wrapping match the HTML reference (adjust `--font-base-px` to match `pack.json` `fonts[].pixel_size` if text looks uniformly scaled up/down).
- [ ] **Interactive States & Focus Navigation**: Test mouse hover/press tints, keyboard `Tab`/Arrow + gamepad D-Pad focus navigation, `ScrollArea` wheel scrolling, and `TextInput` typing (`ui->WantsOsTextInput` wired to `PlatformSystem.StartTextInput`/`StopTextInput`).
- [ ] **Shader Visuals & 0 GC**: Confirm `builtin/ui_*` and custom `.hlsl` shaders render identically on D3D12, Vulkan, and Metal, and verify steady-state UI frames allocate `0` managed bytes (`F1` `ProfilerOverlay`).
