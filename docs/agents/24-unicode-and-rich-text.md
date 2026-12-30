# Agent Guide 24 — Unicode & CJK SDF Fonts, Auto-Resize, Kinsoku Wrapping, Long Text, Rich Text & `MeasureText`

Bring Engine's SDF text system supports **full UTF-8 / Unicode & CJK dynamic glyph baking**, **Japanese & Simplified Chinese multiline wrapping with Kinsoku Shori**, **opt-in localization text auto-resize / auto-fit (`ShrinkToFit` / `BestFit`) and UTF-8-safe ellipsis truncation**, **arbitrary-length text (> 252 bytes)**, **zero-GC inline rich-text markup**, and **exact bounding-box & caret measurement (`MeasureText` / `MeasureTextUtf8` / `MeasureCaretPositionUtf8`)** — all while preserving 0 GC allocations in hot render loops and race-free 2-thread execution.

> See also [`07-text-fonts-and-text-effects.md`](07-text-fonts-and-text-effects.md) for base SDF font baking and static-by-default readability rules.

---

## 1. Dynamic Unicode SDF Atlas (`SdfFontLoader`)

`SdfFontLoader.BakeSdfFromSystemOrFile` and `SdfFontLoader.BakeSdfFromMemory` pre-bake ASCII `[32..127]` (`FirstAscii = 32`, `AsciiCount = 96`) plus optional upfront `ReadOnlySpan<UnicodeRange> prebakeRanges`, and retain an owned copy of the TrueType/OpenType font bytes inside a quarantined runtime slot (`FontInfoSlot` / `FontInfoGen`) for **on-demand shelf packing** of any Unicode codepoint encountered at runtime (`DefaultMaxUnicodeGlyphs = 512`).

### Built-in `UnicodeRange` Presets
`UnicodeRange` is a `readonly struct` defining an inclusive range `[StartCodepoint .. EndCodepoint]` (you can also construct custom ranges with `new UnicodeRange(startCodepoint, endCodepoint)`):

| Preset | Range |
|---|---|
| `UnicodeRange.Latin1Supplement` | `0x00A0..0x00FF` |
| `UnicodeRange.LatinExtendedA` | `0x0100..0x017F` |
| `UnicodeRange.Greek` | `0x0370..0x03FF` |
| `UnicodeRange.Cyrillic` | `0x0400..0x04FF` |
| `UnicodeRange.GeneralPunctuation` | `0x2000..0x206F` |
| `UnicodeRange.CjkSymbolsAndPunctuation` | `0x3000..0x303F` |
| `UnicodeRange.Hiragana` | `0x3040..0x309F` |
| `UnicodeRange.Katakana` | `0x30A0..0x30FF` |
| `UnicodeRange.HalfwidthAndFullwidthForms` | `0xFF00..0xFFEF` |
| `UnicodeRange.CjkUnifiedIdeographs` | `0x4E00..0x9FFF` |

### CJK Font Baking Ergonomics (Japanese & Simplified Chinese)
- **Recommended CJK atlas configuration**: Use `atlasSize: 2048` (`SdfFontLoader.RecommendedCjkAtlasSize`), `pixelSize: 32..40f`, `sdfPadding: 4..6`, and `maxUnicodeGlyphs: 2048..4096` (`SdfFontLoader.RecommendedCjkMaxUnicodeGlyphs`). A `2048×2048` R8 SDF atlas holds ~2,000 CJK glyphs at `36px` while using only 4 MB of VRAM.
- **Avoid pre-baking all 20,992 codepoints of `CjkUnifiedIdeographs` upfront** unless using a very large atlas: instead, pre-bake compact `CjkSymbolsAndPunctuation`, `Hiragana`, and `Katakana` (~256 glyphs total) and let Kanji/Hanzi bake **dynamically on demand** (or pre-warm your active locale strings via `SdfFontLoader.EnsureTextGlyphs` / `EnsureUtf8Glyphs`).
- **CJK helper & system fallback**: Use `SdfFontLoader.BakeCjkSdfFromSystemOrFile(...)` (which resolves a bundled CJK `.ttf`/`.ttc` or cross-platform system CJK font via `SdfFontLoader.ResolveCjkTtfPath`, pre-bakes Kana + CJK punctuation, and falls back gracefully if no CJK system font is installed):

```csharp
FontHandle cjkFont = SdfFontLoader.BakeCjkSdfFromSystemOrFile(
    "Assets/NotoSansCJK-Regular.ttc", // or null to auto-resolve OS CJK font with safe fallback
    ref *ctx.BundleArena,
    ref ctx.World->Assets,
    ctx.Bundle,
    StringId.Hash("cjk_ui_font"),
    pixelSize: 36f,
    atlasSize: SdfFontLoader.RecommendedCjkAtlasSize, // 2048
    sdfPadding: 4,
    maxUnicodeGlyphs: SdfFontLoader.RecommendedCjkMaxUnicodeGlyphs); // 4096
```

```csharp
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
using BringEngine.Core.Handles;
using BringEngine.Core.Memory;

// Pre-bake ASCII + Latin-1 Supplement + Latin Extended-A into a 1024x1024 dynamic SDF atlas:
ReadOnlySpan<UnicodeRange> prebakeRanges = stackalloc UnicodeRange[]
{
    UnicodeRange.Latin1Supplement,
    UnicodeRange.LatinExtendedA,
};

FontHandle font = SdfFontLoader.BakeSdfFromSystemOrFile(
    "Assets/NotoSans-Regular.ttf",
    ref *ctx.BundleArena,
    ref ctx.World->Assets,
    ctx.Bundle,
    StringId.Hash("ui_font"),
    pixelSize: 48f,
    atlasSize: 1024,
    sdfPadding: 6,
    maxUnicodeGlyphs: 2048,
    prebakeRanges: prebakeRanges);

// Or bake directly from an in-memory TTF/OTF byte[] (SdfFontLoader owns a copy when maxUnicodeGlyphs > 0):
FontHandle memFont = SdfFontLoader.BakeSdfFromMemory(
    ttfBytes,
    ref *ctx.BundleArena,
    ref ctx.World->Assets,
    ctx.Bundle,
    StringId.Hash("mem_font"),
    pixelSize: 48f,
    atlasSize: 1024,
    sdfPadding: 6,
    maxUnicodeGlyphs: SdfFontLoader.DefaultMaxUnicodeGlyphs,
    prebakeRanges: prebakeRanges);

// Optional: pre-warm all glyphs from a localization string table at bundle load time (note `ref FontAssetData`!)
FontAssetData* f = AssetSystem.TryGetFont(in ctx.World->Assets, font);
if (f != null)
{
    SdfFontLoader.EnsureTextGlyphs(ref *f, ref ctx.World->Assets, "Türkçe ğüşıöç ĞÜŞİÖÇ Ελληνικά Кириллица");
    // Or from UTF-8 bytes directly (0 GC):
    SdfFontLoader.EnsureUtf8Glyphs(ref *f, ref ctx.World->Assets, utf8Bytes);
}
```

### Glyph Lookup & Kerning APIs
- `SdfFontLoader.TryGetOrBakeGlyph(ref FontAssetData font, ref AssetRegistry assets, int codepoint, out GlyphMetrics glyph, LogState* log = null)` — 0 GC on cached hits; dynamically rasterizes missing Unicode glyphs into remaining atlas space, increments `font.AtlasVersion`, expands `DirtyMinY..DirtyMaxY`, and sets `AtlasDirty = 1`. Unsupported codepoints degrade safely to the `'?'` fallback glyph and reserve `CodepointToGlyph` capacity for remaining valid glyphs so missing codepoints never saturate the hash map.
- `SdfFontLoader.TryGetCachedGlyph(in FontAssetData font, int codepoint, out GlyphMetrics glyph)` — strictly read-only 0-GC lookup (no baking).
- `SdfFontLoader.GetKerning(in FontAssetData font, int prevCodepoint, int nextCodepoint)` — O(1) table lookup for ASCII pairs; dynamic `stbtt` lookup for Unicode pairs.

### Race-Free 2-Thread Atlas Sub-Upload
When `TextLayoutSystem` encounters a new Unicode codepoint during `BatchRenderer.ExtractRenderPacket` on the Logic Thread:
1. `SdfFontLoader.TryGetOrBakeGlyph` bakes the glyph into `AtlasTexture->Pixels`, expands `DirtyMinY..DirtyMaxY`, sets `AtlasDirty = 1`, and increments `FontAssetData.AtlasVersion` (initialized to `1u` on bake).
2. At the end of `BatchRenderer.ExtractRenderPacket`, dirty atlas row bands are **copied into `FrameArena`** as immutable `TextureSubUploadCmd` entries (carrying `TargetAtlasVersion`) on `RenderPacket.TextureUploads`.
3. `BatchRenderer.SubmitRenderPacket` uploads those row bands inside its **existing single `SDL_GPUCopyPass`** — zero data races, zero extra copy passes, and zero GPU stalls.
4. When a bundle unloads (`AssetSystem.UnloadByBundle` or `AssetSystem.UnregisterFont`), `SdfFontLoader.ReleaseFontRuntime` releases the quarantined font slot automatically with 0 native leaks.

---

## 2. Long Text (> 252 Bytes) via `TextByteRangePool`

`TextData.Content` is a `FixedString256` (inline up to `FixedString256.MaxBytes == 252` UTF-8 bytes) for zero-overhead short HUD labels. For dialogue boxes, lore journals, tooltips, and multi-paragraph UI copy, `RenderComponentTables` includes a **native coalescing `TextByteRangePool`** backed by `RenderComponentTables.LongTextBuffer`:

- `RenderComponentTables.Create(ref LinearArena arena, int maxMeshRenderers = 8192, int maxSprites = 4096, int maxTexts = 1024, int maxLongTextBytes = 65536)` — **default 64 KB (`65536` bytes)**.
- `EngineWorld.Create` automatically scales `maxLongTextBytes` (`16384` bytes when `maxEntities <= 256`, `32768` bytes when `maxEntities <= 1024`, and `65536` bytes otherwise). Construct `RenderComponentTables.Create` directly if you need a larger custom pool.

```csharp
// Automatically stores inline in TextData.Content if <= 252 UTF-8 bytes,
// or allocates from native LongTextPool if longer:
TextHandle dialogTxt = RenderComponentSystem.AddText(ref world.RenderComponents, in td);
bool ok = RenderComponentSystem.SetText(ref world.RenderComponents, dialogTxt, longParagraphString);

// Zero-GC UTF-8 span overload for hot paths:
bool okUtf8 = RenderComponentSystem.SetTextUtf8(ref world.RenderComponents, dialogTxt, utf8Bytes);

// Read active UTF-8 slice or byte length cleanly (inline TextData.Content or LongTextBuffer):
TextData* textPtr = RenderComponentSystem.TryGetText(in world.RenderComponents, dialogTxt);
ReadOnlySpan<byte> activeUtf8 = RenderComponentSystem.GetTextUtf8Span(in world.RenderComponents, in *textPtr);
int byteLen = RenderComponentSystem.GetTextUtf8Length(in world.RenderComponents, in *textPtr);
```

- **Non-destructive OOM safety**: If `LongTextPool` cannot fit a larger replacement string (even after checking `TextByteRangePool.CanAllocateWithReclaim(oldOff, oldCap, allocSize)` for adjacent coalescing), `SetText` and `SetTextUtf8` return `false` and leave the existing text bytes completely intact.
- Re-assigning a shorter string (`<= 252` UTF-8 bytes), calling `RenderComponentSystem.ClearLongText`, or removing the text via `RemoveText` / `RemoveByEntity` / `RemoveByScene` automatically frees and coalesces the pooled byte range.

---

## 3. Zero-GC Inline Rich Text Markup

Opt in per `TextData` by setting `td.RichTextEnabled = 1` (default `0` so literal `<` characters in gameplay strings are never accidentally parsed). Tags are case-insensitive ASCII.

### Supported Tags
| Tag | Closing Tag | Effect |
|---|---|---|
| `<color=#RRGGBB>` or `<color=#RRGGBBAA>` | `</color>` | Overrides fill color (stackable up to `RichStackCap = 16`) |
| `<outline=#RRGGBB>` or `<outline=#RRGGBBAA>` | `</outline>` | Overrides outline color (stackable up to `RichStackCap = 16`) |
| `<scale=1.25>` | `</scale>` | Scales glyph size, clamped to `[0.25..4.0]` (stackable up to `RichStackCap = 16`) |
| `<glow=0.5>` | `</glow>` | Overrides SDF glow intensity, clamped to `[0..3.0]` (stackable up to `RichStackCap = 16`) |
| `<wave>` | `</wave>` | Adds `TextAnimFlags.Wave` (only when explicitly requested) |
| `<bounce>` | `</bounce>` | Adds `TextAnimFlags.Bounce` (only when explicitly requested) |
| `<shake>` | `</shake>` | Adds `TextAnimFlags.Shake` (only when explicitly requested) |
| `<rainbow>` | `</rainbow>` | Adds `TextAnimFlags.Rainbow` (only when explicitly requested) |
| `<<` | — | Escapes a literal `<` character |

- **Deep nesting safety**: Each style stack has `RichStackCap = 16` plus a per-stack overflow counter (`ColorOverflow`, `OutlineOverflow`, `ScaleOverflow`, `GlowOverflow`), so closing tags nested deeper than 16 decrement the overflow counter first without prematurely popping the 16th active style.
- **Graceful fallback**: Malformed or unknown tags (e.g., `<not-a-tag>`, `<color=bad>`, or unclosed `<unclosed`) render as literal text without throwing or allocating.

```csharp
TextData td = RenderComponentSystem.DefaultHudText(entity, font, string.Empty, sceneId);
td.RichTextEnabled = 1;
td.MaxWidth = 420f;
td.AnimFlags = TextAnimFlags.None; // Keep static unless animation is explicitly requested
TextHandle h = RenderComponentSystem.AddText(ref world.RenderComponents, in td);
RenderComponentSystem.SetText(
    ref world.RenderComponents,
    h,
    "Found <color=#FFD700>Legendary Blade</color> (+<color=#44FF88>25</color> ATK)! <<Equip?>>");
```

---

## 4. Exact Text Measurement (`TextLayoutSystem.MeasureText` / `MeasureTextUtf8`) & Layout

Use `TextLayoutSystem.MeasureTextUtf8` (0 GC, no scratch needed) or `TextLayoutSystem.MeasureText` (0 GC UTF-16 overload using stack buffer for `<= 512` UTF-8 bytes or `scratchArena` for longer strings) for UI auto-sizing, tooltip frames, and dialogue pagination.

### `TextMeasureResult`
```csharp
public struct TextMeasureResult
{
    public Vec2 Size;     // Size.X = max wrapped line width, Size.Y = total height
    public int LineCount; // Number of visual lines
    public int CharCount; // Logical character count (rich tags excluded)
}
```

### Usage
```csharp
FontAssetData* fontPtr = AssetSystem.TryGetFont(in world.Assets, font);
if (fontPtr != null)
{
    // UTF-16 measurement (pass mutableFont + assets if you want uncached Unicode glyphs baked during measure):
    TextMeasureResult m = TextLayoutSystem.MeasureText(
        "Hello, Dünya!\nSecond line",
        in *fontPtr,
        fontScale: 0.5f,
        ref alloc.Scratch,
        maxWidth: 320f,
        letterSpacing: 0f,
        lineSpacing: 1.15f,
        richTextEnabled: true);

    float width = m.Size.X;
    float height = m.Size.Y;
    int lines = m.LineCount;
    int chars = m.CharCount;

    // Zero-GC UTF-8 measurement (e.g. directly from RenderComponentSystem.GetTextUtf8Span):
    TextMeasureResult mUtf8 = TextLayoutSystem.MeasureTextUtf8(
        activeUtf8,
        in *fontPtr,
        fontScale: 0.5f,
        maxWidth: 320f,
        letterSpacing: 0f,
        lineSpacing: 1.15f,
        richTextEnabled: true);
}
```

### Headless / Custom Layout Entry Points
- `TextLayoutSystem.LayoutTextIntoGlyphs(in TextData td, in FontAssetData font, in TransformTable transforms, in CameraData cam, ref LinearArena scratchArena, ref NativeList<GlyphGpuInstance> outGlyphs)` — read-only inline `TextData.Content` layout using cached glyphs.
- `TextLayoutSystem.LayoutTextIntoGlyphs(in TextData td, ReadOnlySpan<byte> utf8, FontAssetData* font, AssetRegistry* assets, in TransformTable transforms, in CameraData cam, ref LinearArena scratchArena, ref NativeList<GlyphGpuInstance> outGlyphs, LogState* log = null)` — full UTF-8, long-text, rich-text, auto-fit, ellipsis, and on-demand dynamic Unicode SDF baking entry point (automatically bounds scratch usage to `scratchArena.Remaining` so very long text never triggers `OutOfMemoryException`).
- `TextLayoutSystem.MeasureCaretPositionUtf8(ReadOnlySpan<byte> utf8, int caretByteOffset, in FontAssetData font, float fontScale, float maxWidth = 0f, TextAlignmentH alignH = TextAlignmentH.Left, TextAlignmentV alignV = TextAlignmentV.Middle, ...)` — zero-GC exact caret & IME underline layout position across single-line and CJK-wrapped multiline text.

---

## 5. Japanese & Simplified Chinese (CJK) Multiline Wrapping & Kinsoku Shori

Both `TextLayoutSystem.MeasureTextUtf8`, `TextLayoutSystem.LayoutTextIntoGlyphs`, `TextLayoutSystem.MeasureCaretPositionUtf8`, and `UiSystem` share the same zero-GC CJK line-breaking engine:

- **Natural CJK breaking without ASCII spaces (`TextLayoutSystem.IsCjkBreakable`)**: Recognizes CJK Unified Ideographs (`U+4E00..U+9FFF`), Extension A (`U+3400..U+4DBF`), Extension B (`U+20000..U+2A6DF`), Compatibility Ideographs (`U+F900..U+FAFF`), Hiragana (`U+3040..U+309F`), Katakana (`U+30A0..U+30FF` & `U+31F0..U+31FF`), CJK Symbols & Punctuation (`U+3000..U+303F`), Halfwidth/Fullwidth Forms (`U+FF00..U+FFEF`), Bopomofo, and Hangul.
- **Kinsoku Shori (`IsKinsokuLineStartProhibited` / `IsKinsokuLineEndProhibited` / `CanBreakBetween`)**:
  - **Prohibited at line start (行頭禁則)**: `。`, `、`, `，`, `．`, `！`, `？`, `）`, `」`, `』`, `】`, `・`, `ー`, `〜`, `…`, small kana (`っ`, `ゃ`, `ゅ`, `ょ`, `ッ`, `ャ`, `ュ`, `ョ`, etc.), and closing ASCII punctuation attached to CJK — pulls the preceding character onto the next line with the punctuation instead of stranding punctuation at column 0.
  - **Prohibited at line end (行末禁則)**: `（`, `「`, `『`, `【`, `〈`, `《`, `“`, `‘`, `(`, `[`, `{` — moves the opening bracket onto the next line together with the character following it.
- **Mixed CJK + ASCII preservation**: Words and numbers like `"HPを 120 回復する！"` or `"敵に250ダメージを与えた。"` break cleanly at CJK↔ASCII boundaries while keeping Latin words (`HP`, `PlayStation`) and numbers (`120`, `250`) intact.
- **Newlines & Rich Text**: `\r\n`, `\n`, and inline `<color=...>` / `<scale=...>` tags carry cleanly across CJK wraps and Kinsoku rollbacks.

---

## 6. Text Auto-Resize / Auto-Fit for Localization & Ellipsis Overflow (0 GC)

Opt in on `TextData` (all fields default to `0` / disabled for 100% backwards compatibility) or via `UiStyle` / `.ui.json`:

| Field / Enum | Values & Meaning |
|---|---|
| `TextAutoSizeMode` | `None = 0` *(default)*, `ShrinkToFit = 1` *(shrinks down from `FontScale`, never grows)*, `BestFit = 2` *(shrinks or grows within `[MinFontScale..MaxFontScale]`)* |
| `TextOverflowMode` | `Overflow = 0` *(default)*, `Ellipsis = 1` *(truncates overflowing text with `"..."` strictly on decoded UTF-8 codepoint boundaries)* |
| `TextData.MaxWidth` / `MaxHeight` | Target box bounds in scaled world or virtual UI pixel units (`> 0` active) |
| `TextData.MinFontScale` / `MaxFontScale` | Scale clamp bounds (`MinFontScale <= 0` defaults to 10% of `FontScale`; `MaxFontScale <= 0` auto-derives an upper bound in `BestFit`) |
| `TextData.MaxLines` | Optional maximum line count (`> 0` limits rendered lines and constrains auto-fit) |

```csharp
// Handle-safe auto-fit setup on a HUD TextData (0 GC):
RenderComponentSystem.SetTextAutoSize(
    ref world.RenderComponents,
    labelHandle,
    autoSizeMode: TextAutoSizeMode.ShrinkToFit,
    maxWidth: 220f,
    maxHeight: 44f,
    minFontScale: 0.25f,
    maxFontScale: 0.65f,
    maxLines: 2,
    overflowMode: TextOverflowMode.Ellipsis);

// Direct zero-GC scale calculation (bounded binary search, < 0.5% convergence):
float fittedScale = TextLayoutSystem.ComputeAutoFitScale(
    localizedUtf8,
    in *fontPtr,
    baseFontScale: 0.55f,
    mode: TextAutoSizeMode.ShrinkToFit,
    maxWidth: 220f,
    maxHeight: 44f,
    minFontScale: 0.25f,
    maxLines: 2);
```
