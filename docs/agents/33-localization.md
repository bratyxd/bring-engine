# Agent Guide 33 — Localization System (CSV, Runtime Switching, Zero-GC Formatting & CJK Pre-Warming)

> **Scope**: Multi-locale UTF-8 string tables (`BringEngine.Core.Localization`) with RFC 4180 CSV loading, directory & `.bpack` `RawBlob` integration, BCP-47 regional fallback chains, `LocaleVersion` change tracking, `@loc:<key>` UI bindings, zero-GC positional/named formatting, CJK/Unicode SDF glyph pre-warming, and missing-key coverage auditing.

---

## 1. Architecture Overview

- **Zero-OOP & Tracked Native Memory**: `LocalizationTable` is a `[StructLayout(LayoutKind.Sequential)]` unmanaged struct backed by tracked native buffers (`NativeList<T>` + `LocNativeHashMap`). Behavior lives in `public static unsafe class LocalizationSystem`.
- **Zero GC Hot Paths**: `TryGetUtf8`, `GetUtf8`, `ResolveTextUtf8`, `FormatUtf8`, `FormatTemplateUtf8`, `SetLocale(in LocaleCode)`, and `AuditLocaleCoverage` all allocate **0 bytes** on the managed GC heap.
- **Zero Native Leaks**: Always call `table.Dispose()` (or `LocalizationSystem.Dispose(ref table)`) on shutdown so `NativeMemoryTracker.LiveBytes == 0`.

---

## 2. CSV Formats Supported (RFC 4180)

The parser handles **UTF-8 BOM (`EF BB BF`)**, **quoted fields**, **escaped quotes (`""`)**, **embedded multiline newlines (`\r\n` and `\n`)**, **blank lines**, **`#` comment rows**, and **optional `\n` / `\r` / `\t` / `\\` escape decoding** (`LocCsvOptions.DecodeEscapeSequences = 1`). Syntax errors (such as unterminated quotes) return `LocLoadResult.IsSuccess == false` with the exact 1-based `ErrorLine` without mutating the table.

### A. Multi-Column Sheet CSV (`assets/loc/strings.csv`)
Columns named `key`/`id`/`string_id` supply keys; metadata columns (`notes`, `note`, `context`, `comment`, `comments`, `description`, `category`, `group`, `tags`, `max_length`, `status`, `author`, `todo`, `ref`, `screenshot`, or any header starting with `#` or `_`) are automatically ignored; all remaining columns are normalized BCP-47 locale codes (`en`, `ja`, `zh-CN`, `tr`, `de`, etc.):

```csv
# Main UI & gameplay strings
key,notes,en,ja,zh-CN,tr,de
menu.play,Title screen CTA,Play,プレイ,开始游戏,Oyna,Spielen
menu.quote,Dialogue sample,"Say ""Hello, World!""","「""こんにちは、世界！""」","说“你好，世界！”","""Merhaba"" de","Sag ""Hallo, Welt!"""
menu.tip,Multiline tooltip,"Line 1
Line 2","一行目
二行目","第一行
第二行","Satır 1
Satır 2","Zeile 1
Zeile 2"
combat.hit,Reordered grammar,"{0} dealt {1:F1} dmg with {2}!","{0}は{2}で{1:F1}ダメージを与えた！","{0}用{2}造成了{1:F1}点伤害！","{0}, {2} ile {1:F1} hasar verdi!","{0} fügte mit {2} {1:F1} Schaden zu!"
```

Empty cells are treated as **untranslated** by default (`LocCsvOptions.AllowEmptyValues == 0`) so regional/fallback lookup and missing-key audits work accurately, and additive patch CSVs never wipe existing translations with blank cells.

### B. Per-Locale CSV (`assets/loc/ja.csv`, `assets/loc/ui.zh-CN.csv`)
Supports `key,value` (auto-detected header, or explicit `LocCsvHeaderMode.HasHeader` / `NoHeader`) with additive merging across multiple files (last write wins on duplicate keys, logged selectively via `LogSystem.Warn`):

```csv
key,value,notes
hud.hp,体力,Player health bar
hud.mp,魔力,Player mana bar
```

---

## 3. Loading from Files, `assets/loc/` Directory, or `.bpack` `RawBlob`

```csharp
using BringEngine.Assets.Bundles;
using BringEngine.Core.Handles;
using BringEngine.Core.Localization;
using BringEngine.Core.Memory;

LocalizationTable loc = LocalizationSystem.Create(
    activeLocale: "en",
    fallbackLocale: "en",
    missingKeyPolicy: LocMissingKeyPolicy.KeyName);

// 1. Load an entire directory (auto-detects multi-column sheets & per-locale *.csv files in sorted order):
LocLoadResult dirRes = LocalizationSystem.LoadDirectory(ref loc, "assets/loc", log: log);

// 2. Or load individual files / UTF-8 memory spans:
LocalizationSystem.LoadMultiColumnCsvFile(ref loc, "assets/loc/strings.csv", log: log);
LocalizationSystem.LoadPerLocaleCsvFile(ref loc, "ja", "assets/loc/dlc_ja.csv", log: log);

// 3. Or ship CSVs inside a compressed .bpack bundle (RawBlob entries keyed by relative path):
LocLoadResult packRes = LocalizationSystem.LoadMultiColumnCsvFromBundle(
    ref loc,
    in bundles,
    locBundleId,
    StringId.Hash("loc/strings.csv"),
    ref alloc.Scratch,
    log: log);

// Direct .bpack file or in-memory .bpack overloads are also available:
// LocalizationSystem.LoadMultiColumnCsvFromBpack(ref loc, "bundles/loc.bpack", StringId.Hash("loc/strings.csv"), ref alloc.Scratch, log: log);
// LocalizationSystem.LoadPerLocaleCsvFromBpack(ref loc, "ja", "bundles/loc.bpack", StringId.Hash("loc/ja.csv"), ref alloc.Scratch, log: log);

// Shutdown (before disposing EngineAllocators / stopping LogSystem):
loc.Dispose();
```

---

## 4. Runtime Locale Switching, Regional Fallback & `LocaleVersion`

Locale tags normalize automatically (`"zh_cn"` -> `"zh-CN"`, `"zh-hans-cn"` -> `"zh-Hans-CN"`). On every locale switch or load, `LocalizationTable` precomputes a deduplicated BCP-47 fallback chain:

- Example: active `"zh-Hans-CN"`, fallback `"en"` -> tries `"zh-Hans-CN"` -> `"zh-Hans"` -> `"zh"` -> `"en"`.
- Example: active `"zh-CN"`, fallback `"en"` -> tries `"zh-CN"` -> `"zh"` -> `"en"`.
- `loc.LocaleVersion` starts at `1u` and increments on every effective locale change, fallback change, CSV load, `SetEntry`, or `Clear` — allowing UI/View code to detect language switches in **O(1)** without callbacks or events:

```csharp
// Switch language at runtime (e.g. from Settings menu):
LocalizationSystem.SetLocale(ref loc, "zh-CN", log: log);

// In View/UI sync (0 GC O(1) dirty check):
if (view.LastLocaleVersion != loc.LocaleVersion)
{
    view.LastLocaleVersion = loc.LocaleVersion;
    RefreshLocalizedLabels(ref view, in loc);
}
```

---

## 5. Zero-GC Hot-Path Lookup, `@loc:` Bindings & `FormatUtf8`

```csharp
// Pre-hash keys once (0 GC):
StringId playKey = StringId.Hash("menu.play");
StringId hitKey = StringId.Hash("combat.hit");
StringId swordKey = StringId.Hash("item.sword");

// 1. Direct O(1) 0-GC UTF-8 lookup:
if (LocalizationSystem.TryGetUtf8(in loc, playKey, out ReadOnlySpan<byte> playUtf8))
{
    RenderComponentSystem.SetTextUtf8(ref world.RenderComponents, playTextHandle, playUtf8);
}

// 2. @loc:<key> resolution for UI layouts & labels (literal text passes through unchanged, 0 GC):
ReadOnlySpan<byte> rawUiText = node.Text.AsUtf8Span(); // e.g. "@loc:menu.play" or "v1.0"
LocalizationSystem.ResolveTextUtf8(in loc, rawUiText, out ReadOnlySpan<byte> displayUtf8);

// 3. Zero-GC positional & named formatting with UTF-8 codepoint-boundary truncation safety:
Span<byte> fmtBuf = stackalloc byte[256];
ReadOnlySpan<LocArg> args = stackalloc LocArg[]
{
    LocArg.FromChars("Akira"),          // inline UTF-8 (<= 60 bytes, zero unsafe)
    LocArg.FromFloat(42.5f),            // supports {1:F1}, {1:F2}, etc.
    LocArg.FromLocKey(swordKey),        // resolves nested localization key in active locale!
};

if (LocalizationSystem.FormatUtf8(in loc, hitKey, fmtBuf, args, out int len))
{
    RenderComponentSystem.SetTextUtf8(ref world.RenderComponents, combatLogHandle, fmtBuf.Slice(0, len));
}

// Named placeholders ({hero}, {hp:D4}, {crit}) + zero-copy native UTF-8 pointers:
ReadOnlySpan<LocArg> namedArgs = stackalloc LocArg[]
{
    LocArg.FromChars("hero", "Kaito"),
    LocArg.FromInt("hp", 75),
    LocArg.FromBool("crit", true),
    LocArg.FromUtf8Slice("guild", nativeUtf8Slice),
};
LocalizationSystem.FormatUtf8(in loc, StringId.Hash("hud.status"), fmtBuf, namedArgs, out int statusLen);
```

- **Supported `LocArg` constructors**: `FromInt`, `FromUInt`, `FromFloat`, `FromDouble`, `FromBool`, `FromUtf8` / `FromChars` (inline up to 60 UTF-8 bytes, no `unsafe`), `FromUtf8Ptr` / `FromUtf8Slice` (zero-copy arbitrary length), and `FromLocKey` (nested `StringId` key lookup).
- **Escaped braces**: `{{` and `}}` render literal `{` and `}`.
- **UTF-8-safe truncation**: If `dst` is too small, `FormatUtf8` returns `false` and strictly truncates on a complete UTF-8 codepoint boundary so 3-byte Japanese/Chinese characters are never corrupted.

### Automatic `UiSystem` & `.ui.json` `@loc:<key>` Integration (0 GC)

Bind a persistent `LocalizationTable*` to `UiContext` once via `UiSystem.SetLocalization(ref *ui, locPtr)` (persists across `UiSystem.BeginFrame` calls; call `UiSystem.ClearLocalization(ref *ui)` before disposing or moving the table). Both immediate-mode `UiSystem.Label`/`Button`/`Toggle` widgets and declarative `.ui.json` layouts rendered via `UiLayoutSystem.Render` resolve `"@loc:<key>"` automatically before auto-fit measurement and world sync:

```json
{
  "id": "btn_play",
  "kind": "Button",
  "text": "@loc:menu.play",
  "style": {
    "width": { "mode": "Fixed", "value": 184 },
    "height": { "mode": "Fixed", "value": 52 },
    "padding": [12, 6],
    "fontScale": 0.9,
    "autoSize": "shrink",
    "overflow": "ellipsis",
    "minFontScale": 0.25,
    "maxLines": 1
  }
}
```

```csharp
// Startup (allocate LocalizationTable in Persistent arena for a stable pointer):
LocalizationTable* loc = alloc.Persistent.Alloc<LocalizationTable>(1, 64);
*loc = LocalizationSystem.Create(activeLocale: "en", fallbackLocale: "en");
LocalizationSystem.LoadDirectory(ref *loc, "assets/loc", log: log);
UiSystem.SetLocalization(ref *ui, loc);

// Frame loop (zero extra code — switching locale immediately updates all @loc: widgets & auto-fit scales with 0 GC!):
UiSystem.BeginFrame(ref *ui, in input, virtualW, virtualH, dt, windowW, windowH);
UiLayoutSystem.Render(ref *ui, in menuLayout, ref menuState, in input, in world.Assets);
UiSystem.EndFrameAndLayout(ref *ui, in input);
UiSystem.SyncToWorld(ref *ui, ref world, uiScene);

// Shutdown (clear binding before disposing table):
UiSystem.ClearLocalization(ref *ui);
loc->Dispose();
```

- **Editable `TextInput` safety**: Live editable `TextInput` user buffers are **never** resolved or mutated even if the user types `"@loc:..."`.
- **Backwards-compatible & disposed-table safety**: When `ActiveLocalization == null` or points to a disposed table (`IsValid == false`), strings pass through literally without error.
- **Long localized strings**: Short `"@loc:<key>"` keys in `.ui.json` (`FixedString256`) resolve directly into `UiContext.FrameTextBytes` and `RenderComponentTables.LongTextPool`, supporting localized CJK/Unicode paragraphs larger than 252 UTF-8 bytes with 0 GC.

---

## 6. CJK & Unicode SDF Font Glyph Pre-Warming

Call `LocalizationSystem.PrewarmLocaleGlyphs` at bundle load or immediately after `SetLocale` so Japanese, Simplified Chinese, Korean, Turkish, and other non-ASCII glyphs are baked into the dynamic SDF atlas before rendering (use a `2048x2048` atlas with generous `maxUnicodeGlyphs` for CJK fonts):

```csharp
LocalizationSystem.SetLocale(ref loc, "ja", log: log);

FontAssetData* font = AssetSystem.TryGetFont(in world.Assets, uiFontHandle);
if (font != null)
{
    // Warms every string displayable in the active locale (including active fallback entries):
    LocalizationSystem.PrewarmLocaleGlyphs(in loc, ref *font, ref world.Assets, log: log);
}
```

---

## 7. Missing-Key & Coverage Audit (Dev / CI Verification)

Use `AuditLocaleCoverage` and `AuditAllLocales` (0 GC) during startup checks or CI validation to find untranslated strings and distinguish fallback-covered keys from completely uncovered keys:

```csharp
Span<LocMissingKeyEntry> missing = stackalloc LocMissingKeyEntry[64];
LocCoverageReport zhReport = LocalizationSystem.AuditLocaleCoverage(in loc, "zh-CN", missing, out int written);

for (int i = 0; i < written; i++)
{
    ReadOnlySpan<byte> keyName = LocalizationSystem.GetKeyNameUtf8(in loc, in missing[i]);
    bool safeFallback = missing[i].CoveredByFallback != 0;
}

// Or audit every loaded locale and log per-locale summaries:
Span<LocCoverageReport> allReports = stackalloc LocCoverageReport[16];
int totalMissing = LocalizationSystem.AuditAllLocales(in loc, allReports, out int count, log: log);
```
