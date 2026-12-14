# BringUiImport — HTML/CSS Flexbox → Bring Engine UI Importer

Design rich game UIs in standard **HTML/CSS Flexbox**, preview them live in any browser, and export them directly into Bring Engine's declarative **`.ui.json`** + **2× HiDPI 9-slice `pack.json`** + **UI Shader** format with 1:1 visual parity and **0 GC** runtime rendering.

## Highlights

- **Live Flexbox & Responsive Anchors**: Maps CSS `flex`, `grid`, `position: absolute`, `padding`, `gap`, `align-items`, `justify-content`, `overflow-y: auto` (`ScrollArea`), and Y-down CSS coordinates into Bring Engine's Y-up `UiSystem` (`Row`, `Column`, `Overlay`, `Grid`, 9 `UiAnchor` presets, `UiScaleMode`).
- **Live Crisp SDF Text**: Automatically hides text during chrome PNG capture so labels, buttons, toggles, and text inputs render as razor-sharp Bring Engine SDF text (`fontScale = cssFontSizePx / fontBasePx`).
- **2× HiDPI Chrome Baking + SHA-256 Deduplication**: Captures styled panels, rounded cards, borders, drop shadows, gradients, and inline `<svg>` icons into clean transparent PNGs (`deviceScaleFactor: 2`), deduplicates identical buttons/cards into one shared atlas PNG, computes 9-slice borders `[L, B, R, T]` automatically, and sets `sliceScale = 1 / bakeScale` (`0.5` for 2×).
- **Zero-Texture Built-In & Custom UI Shaders**: Supports `builtin/ui_rounded_panel`, `builtin/ui_gradient`, `builtin/ui_sheen`, `builtin/ui_radial_fill`, and custom `assets/shaders/*.hlsl` shaders via `data-ui-render="shader"` or `data-ui-shader="..."`.
- **Non-Destructive `pack.json` Merge**: Preserves all existing bundle settings, fonts, and hand-authored sprites inside `raw_assets/<bundle>/pack.json`.

---

## Requirements

- **Node.js ≥ 18** (ESM, zero required runtime dependencies for offline `--dom-json` compilation and unit tests).
- **For live `--html` Chromium capture**: Install Playwright (optional):
  ```bash
  npm install --prefix tools/BringUiImport playwright
  # Optional if neither system Edge nor Chrome is installed:
  npx --prefix tools/BringUiImport playwright install chromium
  ```
  `bring-ui-import.mjs` tries Playwright's bundled Chromium first and automatically falls back to system `msedge`, `chrome`, or `chromium` if Playwright browser binaries are not downloaded.

---

## Quick Usage

### 1. Live HTML Capture into a Bring Engine Game Project
```bash
node tools/BringUiImport/bring-ui-import.mjs \
  --html ui_designs/main_menu.html \
  --project path/to/MyGame \
  --bundle ui \
  --width 1920 --height 1080 \
  --bake-scale 2 \
  --preview-out build/main_menu_ref.png \
  --pack
```
Writes:
- `MyGame/assets/ui/main_menu.ui.json`
- `MyGame/raw_assets/ui/ui/<slug>_<hash8>.png` (deduplicated 2× HiDPI transparent PNGs)
- `MyGame/raw_assets/ui/pack.json` (merged non-destructively with auto 9-slice borders)
- `MyGame/bundles/ui.bpack` (when `--pack` is passed)

### 2. Offline / Playwright MCP Mode (`--dom-json`)
1. Open the HTML file in a browser or Playwright MCP session (`1920×1080`).
2. Run `extractDomSnapshot` from `extract-dom.js` (or `getMcpEvaluateScript()`) in `browser_evaluate` and save the returned JSON as `main_menu.snapshot.json`.
3. Compile offline without launching a browser:
   ```bash
   node tools/BringUiImport/bring-ui-import.mjs \
     --dom-json tools/BringUiImport/examples/main_menu.snapshot.json \
     --out tools/BringUiImport/examples/main_menu.ui.json
   ```

### 3. Shader-First Mode (Minimal / Zero Textures)
```bash
node tools/BringUiImport/bring-ui-import.mjs \
  --html ui_designs/hud.html \
  --project path/to/MyGame \
  --render-mode shader
```
Automatically maps rounded/bordered panels to `builtin/ui_rounded_panel` and 2-stop linear gradients to `builtin/ui_gradient` with zero baked PNGs (falling back to 2× baking only for complex `box-shadow`, radial gradients, or `<svg>`/`<img>`).

---

## CLI Options

| Flag | Default | Description |
|---|---|---|
| `--html <path-or-url>` | — | Live Chromium capture from local `.html` file or `http(s)://` URL |
| `--dom-json <path>` | — | Offline compilation from an `extract-dom.js` JSON snapshot |
| `--project <gameRoot>` | — | Canonical Bring Engine game root (`assets/ui/`, `raw_assets/<bundle>/`, `bundles/`) |
| `--out <uiJsonPath>` | `<stem>.ui.json` | Explicit output path for `.ui.json` |
| `--raw-assets <bundleDir>` | `<project>/raw_assets/<bundle>` | Explicit raw bundle folder for baked `ui/*.png` and `pack.json` |
| `--bundle <name>` | `ui` | Bundle subfolder under `raw_assets/` |
| `--name <layoutName>` | `<title>` / `data-ui-name` | Override layout display name and default filename stem |
| `--width <px>` | `1920` | Reference canvas width in CSS px |
| `--height <px>` | `1080` | Reference canvas height in CSS px |
| `--bake-scale <num>` | `2` | HiDPI capture scale (`sliceScale = 1 / bakeScale`) |
| `--render-mode <mode>` | `auto` | `auto` \| `bake` \| `shader` |
| `--font-base-px <px>` | `48` | Bring Engine SDF font base pixel size (`fontScale = cssFontSize / fontBasePx`) |
| `--scale-mode <mode>` | `Expand` | `Expand` \| `MatchWidthOrHeight` \| `Shrink` \| `ConstantPixelSize` |
| `--scale-match <0..1>` | `1` | Blend factor for `MatchWidthOrHeight` |
| `--preview-out <pngPath>` | — | Save full-viewport reference screenshot for visual parity QA |
| `--snapshot-out <jsonPath>` | — | Save raw extracted DOM snapshot JSON |
| `--pack` | `false` | Invoke `BringPacker` to build `bundles/<bundle>.bpack` |
| `--pack-out <bpackPath>` | `<project>/bundles/<bundle>.bpack` | Override `.bpack` output path |
| `--dry-run` | `false` | Compile and validate without writing files |

---

## Files

- `extract-dom.js` — Self-contained browser-side DOM & computed style extractor (ESM + Playwright MCP compatible).
- `dom-to-bring.mjs` — Pure deterministic compiler (`compileDomToBring`, `computeAnchorAndOffset`, `computeNineSliceBorders`, `mergePackManifest`, `validateUiJson`).
- `bring-ui-import.mjs` — Cross-platform CLI with Playwright baking, SHA-256 deduplication, atomic writes, and optional `BringPacker` invocation.
- `examples/main_menu.html` — Full 1920×1080 game main menu blueprint demonstrating Flexbox, 9-slice baking, deduplication, SVG icon, all Bring widgets, and built-in UI shaders.
- `examples/main_menu.snapshot.json` & `examples/main_menu.ui.json` — Deterministic snapshot and compiled `.ui.json` fixture.
- `test/dom-to-bring.test.mjs` — Zero-dependency Node unit test suite.

---

## Running Tests

```bash
node --test tools/BringUiImport/test/dom-to-bring.test.mjs
```

For full HTML/CSS authoring rules, `data-ui-*` attributes, built-in/custom UI HLSL shader contracts, and visual parity QA checklists, see [`docs/agents/31-html-ui-import-and-shaders.md`](../../docs/agents/31-html-ui-import-and-shaders.md).
