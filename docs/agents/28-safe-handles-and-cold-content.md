# Agent Guide 28 — Pointer-Free Game View/HUD Patterns, Handle-Safe APIs & Cold Content Tables

> **Scope**: How to write **100% Zero-OOP, 0-GC-per-frame** game code (HUDs, menus, View sync, materials, cameras, particles, tweens, and cold content like localization/item tables) **without** raw `T*` pointer hazards, untyped `void*` casts, or fixed-buffer friction.
> Canonical working example: [`src/ShowcaseGame/View/GameContent.cs`](../../src/ShowcaseGame/View/GameContent.cs) and [`src/ShowcaseGame/View/GameViewSystems.cs`](../../src/ShowcaseGame/View/GameViewSystems.cs).

---

## 1. The Rule: Zero-OOP Does NOT Mean Raw Pointers Everywhere

Separate two distinct engineering decisions:

| Layer | Architecture | Memory / Pointer Rule |
|---|---|---|
| **Hot Simulation & Engine Internals** (`GameSimState`, `EngineWorld`, `BatchRenderer`, `AudioMixer`) | Pure Data + Static Systems | Unmanaged SoA tables in `LinearArena`s, **0 GC bytes/frame**, raw pointers stay *inside* engine systems. |
| **Game View, HUD, Menus & Tweens** (`GameViewSystems`, HUD scenes, modals, cameras, materials) | Pure Data + Static Systems | **No raw `T*` component/asset pointers and no `(T*)ctx.UserData` casts.** Use `UiSystem`, generational handle setters, handle-safe tweens, and typed `ctx.GetUserData<T>()`. |
| **Cold Content & Localization** (strings, item/skill/quest definitions, dialogue tables) | Pure Data + Static Systems | Load **once** at startup or level/language load into immutable `ContentTable<T>` / `StringTable`. Reading returns `ReadOnlySpan<char>` / `ref readonly T` with **0 GC bytes/frame** and zero `unsafe`. |

> [!IMPORTANT]
> **Why avoid raw `T*` pointers in game View/HUD code?**
> 1. **Swap-back relocation**: Calling `AddSprite`/`RemoveSprite`/`DestroyEntity` compacts dense component arrays, silently invalidating any held `SpriteData*` or `TextData*`.
> 2. **Use-after-free on unload**: Passing `&mat->CustomParams.X` to `TweenFloatPtr` keeps writing floats after a scene/bundle unloads unless manually cancelled.
> 3. **Silent `void*` mismatch**: `(GameViewState*)ctx.UserData` has zero compile-time or runtime type checks.

---

## 2. Pillar 1 — Pointer-Free HUDs & Menus with Immediate-Mode `UiSystem`

Never manually spawn HUD sprites/texts and mutate `SpriteData*` / `TextData*` every frame. Create a `UiContext` in your additive HUD scene's `SceneArena` and let `UiSystem` manage its own pooled world entities internally (0 entity churn, 0 raw pointers, 0 GC):

```csharp
public static void OnHudLoad(ref SceneContext ctx)
{
    ref GameViewState v = ref ctx.GetUserData<GameViewState>();
    ref EngineWorld w = ref ctx.WorldRef;

    v.HudCamera = CameraSystem.CreateOrthographicUI(ref w.Cameras, 1280f, 720f, ctx.Scene, depthOrder: 100, layerMask: 1u << 31);
    v.HudFont = AssetSystem.FindFont(in w.Assets, StringId.Hash("main_font"));
    TextureHandle white = AssetSystem.FindTexture(in w.Assets, StringId.Hash("white"));

    v.HudUi = UiContext.Create(
        ref ctx.SceneArenaRef, white, defaultFont: v.HudFont,
        maxNodes: 64, maxWidgets: 64, frameTextBytes: 4096,
        uiLayerMask: 1u << 31, baseOrderInLayer: 10);
    v.HudUiInitialized = 1;
}

public static void OnHudUnload(ref SceneContext ctx)
{
    ref GameViewState v = ref ctx.GetUserData<GameViewState>();
    v.HudUi = default;
    v.HudUiInitialized = 0;
}

public static void OnHudViewSync(ref SceneContext ctx)
{
    ref GameViewState v = ref ctx.GetUserData<GameViewState>();
    if (v.HudUiInitialized == 0)
    {
        return;
    }

    ref EngineWorld w = ref ctx.WorldRef;
    UiSystem.BeginFrame(ref v.HudUi, in w.Input, 1280f, 720f, ctx.DeltaTime);

    // Safe stackalloc Span<char> — zero unsafe, zero GC!
    Span<char> scoreBuf = stackalloc char[128];
    ReadOnlySpan<char> scoreText = scoreBuf.TryWrite($"SCORE: {v.Sim->Score}", out int len)
        ? scoreBuf.Slice(0, len)
        : ReadOnlySpan<char>.Empty;

    UiStyle labelStyle = UiStyle.DefaultLabel(v.HudFont, 0.50f, ColorF.Gold);
    UiSystem.Label(ref v.HudUi, StringId.Hash("hud_score"), scoreText, in labelStyle, in w.Assets);

    UiStyle hpStyle = UiStyle.DefaultProgressBar();
    hpStyle.AccentColor = ColorF.Cyan;
    UiSystem.ProgressBar(ref v.HudUi, StringId.Hash("hud_hp"), 0.75f, in hpStyle);

    UiSystem.EndFrameAndLayout(ref v.HudUi, in w.Input);
    UiSystem.SyncToWorld(ref v.HudUi, ref w, ctx.Scene);
}
```

See [`25-ui-layout-and-widgets.md`](25-ui-layout-and-widgets.md) for Flexbox-lite containers, `ScrollArea`, gamepad focus, and modal camera layering.

---

## 3. Pillar 2 — Handle-Safe Mutations, Handle-Safe Tweens & Typed `SceneContext`

Always store **32-bit generational handles** (`EntityId`, `SpriteHandle`, `TextHandle`, `MaterialHandle`, `CameraHandle`, `EmitterHandle`, `SpriteAnimPlayerHandle`) — never store `T*` pointers across frames or across table mutations.

### A. Type-Checked `SceneContext` (Eliminates `(MyState*)ctx.UserData`)
Register scenes with the generic overload `SceneSystem.RegisterScene<TUserData>(...)`, which stamps a non-zero runtime type tag onto `SceneDefinition`:

```csharp
// Registration (Program.cs):
SceneSystem.RegisterScene<GameViewState>(
    ref *scenes, ref engAlloc.Persistent, "Arena", arenaDeps, 1024 * 1024,
    onLoad: &GameViewSystems.OnArenaLoad,
    onViewSync: &GameViewSystems.OnArenaViewSync,
    userData: view);

// Inside any scene callback (0 GC, runtime type-checked!):
ref GameViewState v = ref ctx.GetUserData<GameViewState>();   // throws InvalidOperationException on type mismatch or null
ref EngineWorld w = ref ctx.WorldRef;                          // safe non-null ref
ref LinearArena arena = ref ctx.SceneArenaRef;                 // safe non-null ref
ref EngineAllocators alloc = ref ctx.AllocatorsRef;            // safe non-null ref
ref BundleManager bundles = ref ctx.BundlesRef;                // safe non-null ref
```

- Non-throwing variant: `ctx.TryGetUserData<TUserData>(out TUserData* ptr)` returns `false` if null or registered with a different type.
- Legacy untyped `SceneSystem.RegisterScene(..., void* userData)` sets `UserDataTypeTag = 0` and stays backwards-compatible.

### B. Handle-Safe Component, Asset, Camera & Particle Setters (All 0 GC)
All setters validate the generational handle and return `bool` (`false` if stale/destroyed — zero crashes):

| Subsystem | Handle-Safe APIs (Prefer These Over `TryGet*` Pointers) |
|---|---|
| **Sprites** (`RenderComponentSystem`) | `SetSpriteColor`, `SetSpriteSize`, `SetSpriteUvRect`, `SetSpriteVisible`, `SetSpriteClipRect`, `SetSpriteCustomParams`, `TryReadSprite` |
| **Text** (`RenderComponentSystem`) | `SetText`, `SetTextUtf8`, `SetTextColor`, `SetTextScale`, `SetTextVisible`, `SetTextClipRect`, `TryReadText` |
| **Materials & glTF** (`AssetSystem`) | `TryGetGltfPrimaryMaterial`, `SetMaterialBaseColor`, `SetMaterialEmissive`, `SetMaterialCustomShader`, `SetMaterialAlphaMode`, `SetMaterialCustomParams`, `TryReadMaterial` |
| **Cameras** (`CameraSystem`) | `SetPositionAndTarget`, `SetClearColor`, `SetFollowTarget`, `SetEnabled`, `AddTrauma`, `TryReadCamera` |
| **Particles** (`ParticleSystem`) | `Burst`, `BurstAt`, `SetEmitterPosition`, `SetEmitterEnabled` |
| **Sprite Animations** (`AnimationSystem`) | `BindSpritePlayer` (auto-updates bound `SpriteHandle` UV inside `StepCoreSystems` — zero per-frame copy!), `TryGetSpriteCurrentUvRect` |

### C. Handle-Safe Tweens (Eliminates `TweenFloatPtr(&mat->CustomParams.X)` UAF Risk)
`EngineWorldSystem.StepCoreSystems` automatically passes `ref world.Assets` to `TweenSystem.StepAll`. If a target sprite, text, or material bundle is destroyed/unloaded mid-tween, its tween **auto-cancels cleanly with zero use-after-free**:

```csharp
// Material shader uniform pulse (replaces raw TweenFloatPtr(&mat->CustomParams.X)!)
TweenSystem.MaterialCustomParam(
    ref w.Tweens, matHandle, componentIndex: 0, 0.7f, 1.55f, 1.1f,
    EaseType.InOutSine, loopMode: TweenLoopMode.PingPong, loops: -1, scene: sc);

// Additional handle-safe builders:
TweenSystem.MaterialCustomParams(ref w.Tweens, matHandle, fromVec4, toVec4, 0.5f, scene: sc);
TweenSystem.MaterialBaseColor(ref w.Tweens, matHandle, fromColor, toColor, 0.4f, scene: sc);
TweenSystem.MaterialEmissive(ref w.Tweens, matHandle, fromEmissive, toEmissive, 0.4f, scene: sc);
TweenSystem.SpriteSize(ref w.Tweens, spHandle, fromSize, toSize, 0.25f, EaseType.OutCubic, scene: sc);
TweenSystem.SpriteAlpha(ref w.Tweens, spHandle, 0f, 1f, 0.25f, EaseType.OutCubic, scene: sc);
TweenSystem.TextAlpha(ref w.Tweens, txtHandle, 1f, 0f, 0.3f, EaseType.OutCubic, scene: sc);
TweenSystem.TextFontScale(ref w.Tweens, txtHandle, 0.4f, 0.5f, 0.2f, EaseType.OutCubic, scene: sc);
```

> Reserve raw `TweenFloatPtr` / `PtrVec*` strictly for pinned persistent structs that strictly outlive the tween.

---

## 4. Pillar 3 — Immutable Cold Content Tables (`ContentTable<T>` & `StringTable`)

Namespace: `BringEngine.Core.Data` ([`src/BringEngine/Core/Data/ContentTable.cs`](../../src/BringEngine/Core/Data/ContentTable.cs)).

For cold game data with variable-length strings (localization, item/weapon descriptions, dialogue scripts, quest objectives, tooltips), **do NOT force `unsafe` pointers or `FixedString256` buffers**. Build an immutable, zero-OOP table **once** at startup or language/level load, and read it during gameplay/HUD rendering with **0 GC allocations per frame**:

### Localized UI Copy (`StringTable`)
```csharp
public static class GameContent
{
    public static readonly StringId HudControlsKey = StringId.Hash("hud.controls");

    // Built once at startup (or loaded from a JSON file / .bpack RawBlob on language switch):
    public static readonly StringTable Strings = StringTable.FromJson(
        """
        {
          "hud.controls": "WASD Move | SPACE Dash | ESC Quit",
          "quest.intro": "Defend the central core across three waves."
        }
        """u8);
}

// Per-frame HUD render — 0 GC bytes allocated, 0 unsafe pointers:
ReadOnlySpan<char> controls = GameContent.Strings.Get(GameContent.HudControlsKey);
UiSystem.Label(ref ui, StringId.Hash("controls"), controls, in labelStyle, in world.Assets);
```

- `StringTable.FromJson(ReadOnlySpan<byte> utf8Json)`: strips optional UTF-8 BOM, allows JSON comments and trailing commas, ignores non-string values safely, throws `JsonException` on malformed/non-object JSON.
- `StringTable.Create(ReadOnlySpan<ContentEntry<string>> entries)`: construct directly from code/assets without JSON.
- `TryGet(StringId, out ReadOnlySpan<char>)` / `Get(StringId, ReadOnlySpan<char> fallback = default)`: returns a `ReadOnlySpan<char>` directly into the pre-allocated immutable string (0 GC!).

### Typed Cold Game Definitions (`ContentTable<T>`)
`T` can be any plain `readonly struct` containing managed `string` fields (still zero inheritance, zero virtual dispatch, zero closures):

```csharp
public readonly struct ItemDef
{
    public readonly string Name;
    public readonly string Description;
    public readonly int GoldCost;

    public ItemDef(string name, string description, int goldCost)
    {
        Name = name;
        Description = description;
        GoldCost = goldCost;
    }
}

// Built once at startup from ContentEntry<ItemDef>[]:
ContentTable<ItemDef> items = ContentTable<ItemDef>.Create(entries);

// Hot-path / HUD lookup — O(1), bounds-checked, 0 GC bytes allocated:
if (items.TryGet(swordId, out ItemDef def))
{
    UiSystem.Label(ref ui, StringId.Hash("item_name"), def.Name, in titleStyle, in world.Assets);
    UiSystem.Label(ref ui, StringId.Hash("item_desc"), def.Description, in bodyStyle, in world.Assets);
}
```

- `FindIndex(StringId)` + `ref readonly T GetByIndex(int index)` and `ReadOnlySpan<T> Values` also allocate 0 bytes and are bounds-checked.
- Duplicate `StringId` keys overwrite earlier entries (last write wins); `StringId.Empty` entries are ignored.
