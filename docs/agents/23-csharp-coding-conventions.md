# Agent Guide 23 — Microsoft C# Coding Conventions & Formatting Standard

> **Scope**: Mandatory C# typing, naming, capitalization, bracing, and layout conventions for all code across **Bring Engine** (`src/BringEngine/`, `src/ShowcaseGame/`, `tools/`, `tests/`, and games built with Bring Engine). Enforced mechanically via root [`.editorconfig`](../../.editorconfig) and `dotnet format`.

---

## 1. Core Principles

Bring Engine follows **Microsoft's official C# Coding Conventions** and **.NET Framework Capitalization Guidelines**, adapted cleanly for our Zero-OOP, Data + Systems (`unmanaged struct` + `public static unsafe class <Feature>System`) architecture:

1. **Clarity over cleverness**: Code must read uniformly across every file, whether written by a human developer or an AI coding agent.
2. **Enforced in `.editorconfig`**: Always run `dotnet format` / respect `.editorconfig` rules when adding or modifying C# files.
3. **Zero behavior surprises**: Mandatory braces and one-statement-per-line layout prevent dangling-`else` bugs, copy/paste defects, and noisy diffs.

---

## 2. Braces & Control Flow (Mandatory `{}`)

- **ALWAYS use braces `{}`** on every `if`, `else`, `else if`, `for`, `foreach`, `while`, `do`, `using`, and `lock` block — even for a single-line body (`IDE0011`, enforced as a compiler warning via `csharp_prefer_braces = true:warning`).
- **Use Allman brace style**: Place opening `{` and closing `}` on their own new lines, aligned vertically with the owning declaration or control statement.
- **Place `else`, `catch`, and `finally` on a new line** following the closing `}` of the preceding block.

```csharp
// GOOD — Mandatory braces, Allman layout, one statement per line
if (entity.IsValid)
{
    TransformSystem.Remove(ref world.Transforms, entity);
    EntitySystem.Destroy(ref world.Entities, entity);
}
else
{
    return false;
}

// BAD — Braceless control flow or same-line braces
if (!entity.IsValid) return false;
if (count > 0) { DoWork(); return; }
```

---

## 3. Layout, Line Breaks & Indentation

- **One statement per line**: Never chain multiple statements (`a = 1; b = 2;`) on a single line.
- **One declaration per line**: Prefer one variable/field declaration per line (`int x = 0;` then `int y = 0;`) rather than comma-packed declarations with mixed initializers.
- **4-space indentation** (spaces, never hard tabs); **UTF-8** encoding; **LF** line endings; no trailing whitespace; single trailing newline at end of file.
- **Blank lines**:
  - At least one blank line between method definitions, property blocks, and type definitions.
  - Keep related fields grouped logically, separated by single blank lines between groups.
- **Spacing**:
  - One space after control-flow keywords: `if (x)`, `for (int i = 0; i < n; i++)`, `while (running)`, `switch (kind)`.
  - Spaces around binary operators: `a + b`, `x == y`, `flags |= bit`.
  - Space after commas and `for`-loop semicolons; no space before commas or before `(` in method calls/declarations.
  - No space after cast parentheses: `(float)value`, `(byte*)ptr`.
- **Namespaces & `using` directives**:
  - Use **file-scoped namespaces** (`namespace BringEngine.Simulation.Ui;`).
  - Place `using` directives outside the namespace at the top of the file, with **`System.*` directives first**, sorted alphabetically.
- **Expression-bodied members (`=>`)**: Allowed for concise single-expression properties or 1-line forwarding helpers where readability improves; use full braced method bodies for multi-step logic or control flow.

---

## 4. Naming & Capitalization Conventions

Follow Microsoft's exact capitalization rules:

| Symbol Kind | Convention | Examples |
|---|---|---|
| **Namespaces, Types (`struct`, `static class`, `enum`, `delegate`)** | `PascalCase` | `EngineWorld`, `TransformSystem`, `UiLayoutDirection`, `DynamicBvh3D` |
| **Methods, Properties, Events, Enum Members** | `PascalCase` | `StepCoreSystems`, `IsValid`, `AlphaBlend`, `PlayOneShot` |
| **Constants (`public`, `internal`, `private`, and local `const`)** | `PascalCase` *(NEVER `ALL_CAPS_SNAKE_CASE`)* | `public const int MaxLights = 4;`, `private const uint FlagLz4 = 1u;`, `const int StackCap = 256;` |
| **Public & Internal Struct Data Fields** *(Data-Oriented SoA/POD tables)* | `PascalCase` | `public Vec3 Position;`, `public int AliveCount;`, `internal int StopClaimed;` |
| **Private Non-Const Static Fields** | `s_camelCase` | `private static readonly object s_slotLock = new();`, `private static uint s_warnedMask;` |
| **Private Non-Const Thread-Static Fields** | `t_camelCase` | `[ThreadStatic] private static int t_workerId;` |
| **Private Non-Const Instance Fields** | `_camelCase` | `private byte _ownsMemory;`, `private int _cursor;` |
| **Parameters & Local Variables** | `camelCase` | `int maxEntities`, `float deltaTime`, `EntityId playerEntity` |
| **Generic Type Parameters** | `T` or `TPascalCase` | `T`, `TInput`, `TState`, `TValue` |
| **Interfaces** *(only standard BCL structs like `IEquatable<T>`)* | `IPascalCase` | `IEquatable<EntityId>` |

### Acronyms & Abbreviations (Microsoft Guidelines)
- **2-letter acronyms**: Capitalize both letters in `PascalCase` (`IO`, `2D`, `3D`), or both lowercase at the start of `camelCase` (`ioStream`).
  - *Bring Engine Compatibility Note*: Existing public identifiers established prior to this guide (such as `UvRect`, `Ui`, `Id`) remain unchanged to guarantee zero breaking changes for games and SDK consumers. New APIs follow Microsoft rules cleanly (`Ui` / `Uv` or `2D` / `3D` consistently with surrounding engine terminology).
- **3+ letter acronyms**: Capitalize only the first letter in `PascalCase` — `Gpu`, `Sdf`, `Gltf`, `Glb`, `Bvh`, `Ogg`, `Pbr`, `Http`, `Json`, `Crc32`, `Utf8`, `Aabb`, `Obb`, `Mtv` (not `GPURenderer`, `SDFFont`, `AABB3D`).
- **No Hungarian notation and no `ALL_CAPS` constants**: Never prefix types like `m_pos`, `pWorld`, `bAlive`, or write `const int MAX_COUNT = 64;`.
- **Single-letter names**: Acceptable only for standard loop indices (`i`, `j`, `k`) and compact math vectors/axes (`x`, `y`, `z`, `w`, `u`, `v`, `a`, `b`, `t`, `n`). Use descriptive names everywhere else.

---

## 5. Type Keywords, Modifiers & Bring Engine Idioms

- **Built-in C# type aliases**: Always use `int`, `uint`, `long`, `ulong`, `byte`, `float`, `double`, `bool`, `string`, `nint`, `nuint` instead of `Int32`, `Single`, `Boolean`, `String`, `IntPtr`.
- **Explicit accessibility modifiers**: Always declare `public`, `internal`, or `private` explicitly on types and members.
- **Modifier order**: Follow Microsoft's canonical order: `public`/`private`/`internal` → `static` → `readonly` → `unsafe` → `volatile`.
- **`var` usage**: Use explicit types when the type is not immediately obvious from the right-hand side (especially for numeric types like `int`, `uint`, `float`, `double`, `nuint`, and `Fix32`); `var` is fine when the right-hand side is `new TypeName(...)` or a clear factory returning an obvious type.
- **Zero-OOP Data Tables**: `[StructLayout(LayoutKind.Sequential)]` unmanaged data structs expose `PascalCase` public fields directly for data-oriented access; behavior lives in `public static unsafe class <Feature>System` classes. Never introduce inheritance, `virtual`, `override`, `abstract`, or interface dispatch in engine or game code.

---

## 6. Automated Verification Commands

```bash
# Check formatting & style rules against .editorconfig without modifying files
dotnet format BringEngine.sln --verify-no-changes

# Auto-apply whitespace & code-style fixes (including IDE0011 mandatory braces)
dotnet format BringEngine.sln

# Confirm zero warnings & zero errors in Release build
dotnet build BringEngine.sln -c Release
```
