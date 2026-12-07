using System;
using BringEngine.Assets;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Textures;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;

namespace BringEngine.Tests;

public static unsafe class UiSystemTests
{
    public static void RunAll(bool headlessOnly)
    {
        Console.WriteLine("\n=== Data-Oriented UI Layout, Focus & Scissor Clipping Tests ===");
        Assert.Run("FlexLayoutAnchorAndGrid", &TestFlexLayoutAnchorAndGrid);
        Assert.Run("PointerHitTestingAndScrollClipping", &TestPointerHitTestingAndScrollClipping);
        Assert.Run("KeyboardGamepadSpatialFocusAndSlider", &TestKeyboardGamepadSpatialFocusAndSlider);
        Assert.Run("Utf8TextInputEditing", &TestUtf8TextInputEditing);
        Assert.Run("ZeroGcSyncToWorldPoolReuse", &TestZeroGcSyncToWorldPoolReuse);
        Assert.Run("ScrollAreaFitParentAndClamp", &TestScrollAreaFitParentAndClamp);
        Assert.Run("CrossAxisGrowAndClampedPercent", &TestCrossAxisGrowAndClampedPercent);
        Assert.Run("WidgetStateEvictionBounded", &TestWidgetStateEvictionBounded);
        Assert.Run("ModalBlocksObscuredScrollArea", &TestModalBlocksObscuredScrollArea);
        Assert.Run("PoolRecoveryAfterSceneDestroy", &TestPoolRecoveryAfterSceneDestroy);
        Assert.Run("FocusBlurToggleKeyboardAndSafety", &TestFocusBlurToggleKeyboardAndSafety);

        if (!headlessOnly)
        {
            Assert.Run("GpuScissorClipBatchRendering", &TestGpuScissorClipBatchRendering);
        }
    }

    private static void TestFlexLayoutAnchorAndGrid()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);

        UiStyle rowStyle = UiStyle.DefaultPanel();
        rowStyle.Direction = UiLayoutDirection.Row;
        rowStyle.Width = UiSize.Fixed(600f);
        rowStyle.Height = UiSize.Fixed(100f);
        rowStyle.Padding = UiEdges.All(10f);
        rowStyle.Gap = 10f;
        rowStyle.Anchor = UiAnchor.Center;
        UiSystem.BeginContainer(ref ui, StringId.Hash("root_row"), in rowStyle);

        UiStyle left = UiStyle.DefaultContainer();
        left.Width = UiSize.Fixed(100f);
        left.Height = UiSize.Fixed(60f);
        UiSystem.Panel(ref ui, StringId.Hash("item_left"), in left);

        UiStyle grow1 = UiStyle.DefaultContainer();
        grow1.Width = UiSize.Grow(1f);
        grow1.Height = UiSize.Fixed(60f);
        UiSystem.Panel(ref ui, StringId.Hash("item_grow1"), in grow1);

        UiStyle grow2 = UiStyle.DefaultContainer();
        grow2.Width = UiSize.Grow(2f);
        grow2.Height = UiSize.Fixed(60f);
        UiSystem.Panel(ref ui, StringId.Hash("item_grow2"), in grow2);

        UiSystem.EndContainer(ref ui);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("root_row"), out Vec4 rRow), "root_row resolved");
        Assert.Near(340f, rRow.X, 0.01f, "Center anchor X = (1280-600)/2");
        Assert.Near(310f, rRow.Y, 0.01f, "Center anchor Y = (720-100)/2");

        // Inner width = 600 - 20 = 580; fixed = 100, gaps = 20 -> remaining = 460 -> grow1 = 153.33, grow2 = 306.67
        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("item_grow1"), out Vec4 rG1), "grow1 resolved");
        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("item_grow2"), out Vec4 rG2), "grow2 resolved");
        Assert.Near(460f / 3f, rG1.Z, 0.05f, "Grow(1) gets 1/3 remaining width");
        Assert.Near(460f * 2f / 3f, rG2.Z, 0.05f, "Grow(2) gets 2/3 remaining width");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "FlexLayout zero native leaks");
    }

    private static void TestPointerHitTestingAndScrollClipping()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;

        UiStyle scrollStyle = UiStyle.DefaultPanel();
        scrollStyle.Direction = UiLayoutDirection.Column;
        scrollStyle.Width = UiSize.Fixed(200f);
        scrollStyle.Height = UiSize.Fixed(100f);
        scrollStyle.Padding = UiEdges.All(0f);
        scrollStyle.Gap = 0f;
        scrollStyle.Anchor = UiAnchor.BottomLeft;

        UiStyle btnStyle = UiStyle.DefaultButton(FontHandle.Invalid);
        btnStyle.Width = UiSize.Fixed(200f);
        btnStyle.Height = UiSize.Fixed(60f);

        // Frame 1: lay out 3 stacked 60px buttons inside a 100px tall ScrollArea (3rd button is clipped outside!)
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.BeginScrollArea(ref ui, StringId.Hash("scroll"), in scrollStyle);
        UiSystem.Button(ref ui, StringId.Hash("b0"), "B0", in btnStyle, in world.Assets);
        UiSystem.Button(ref ui, StringId.Hash("b1"), "B1", in btnStyle, in world.Assets);
        UiSystem.Button(ref ui, StringId.Hash("b2"), "B2", in btnStyle, in world.Assets);
        UiSystem.EndScrollArea(ref ui);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        // Frame 2: point mouse at b0 (y in UI = 70 -> mouseY = 720 - 70 = 650) and click
        input.BeginFrame();
        input.MouseX = 100f;
        input.MouseY = 720f - 70f;
        input.MouseButtonsDown = 1u;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.BeginScrollArea(ref ui, StringId.Hash("scroll"), in scrollStyle);
        UiSystem.Button(ref ui, StringId.Hash("b0"), "B0", in btnStyle, in world.Assets);
        UiSystem.Button(ref ui, StringId.Hash("b1"), "B1", in btnStyle, in world.Assets);
        UiSystem.Button(ref ui, StringId.Hash("b2"), "B2", in btnStyle, in world.Assets);
        UiSystem.EndScrollArea(ref ui);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal(StringId.Hash("b0"), ui.HoveredId, "Mouse inside clip hits visible button b0");

        // Release mouse -> b0 fires click
        input.BeginFrame();
        input.MouseButtonsDown = 0u;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.BeginScrollArea(ref ui, StringId.Hash("scroll"), in scrollStyle);
        bool clicked0 = UiSystem.Button(ref ui, StringId.Hash("b0"), "B0", in btnStyle, in world.Assets);
        UiSystem.Button(ref ui, StringId.Hash("b1"), "B1", in btnStyle, in world.Assets);
        UiSystem.Button(ref ui, StringId.Hash("b2"), "B2", in btnStyle, in world.Assets);
        UiSystem.EndScrollArea(ref ui);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(clicked0, "Releasing pointer over pressed button triggers click");

        // Move mouse onto b2's unclipped position (below y=0 -> y = -40 -> mouseY = 760, outside clip [0..100]): must NOT hit b2
        input.BeginFrame();
        input.MouseX = 100f;
        input.MouseY = 720f + 40f;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        Assert.True(ui.HoveredId != StringId.Hash("b2"), "Clipped button outside ScrollArea cannot be hit");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Scroll clipping test zero native leaks");
    }

    private static void TestKeyboardGamepadSpatialFocusAndSlider()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;
        input.SetGamepadConnected(0, true, 1);

        UiStyle col = UiStyle.DefaultPanel();
        col.Direction = UiLayoutDirection.Column;
        col.Width = UiSize.Fixed(260f);
        col.Height = UiSize.Fit();
        col.Anchor = UiAnchor.Center;
        UiStyle btn = UiStyle.DefaultButton(FontHandle.Invalid);
        UiStyle sld = UiStyle.DefaultContainer();
        sld.Width = UiSize.Fixed(200f);
        sld.Height = UiSize.Fixed(24f);
        sld.BackgroundColor = new ColorF(0.2f, 0.2f, 0.25f, 1f);

        bool toggleVal = false;
        float sliderVal = 0.5f;

        void RunUiFrame(ref InputState inp, out bool btnClicked, out bool toggleChanged, out bool sliderChanged)
        {
            UiSystem.BeginFrame(ref ui, in inp, 1280f, 720f, 1f / 60f);
            UiSystem.BeginContainer(ref ui, StringId.Hash("menu"), in col);
            btnClicked = UiSystem.Button(ref ui, StringId.Hash("btn_play"), "Play", in btn, in world.Assets);
            toggleChanged = UiSystem.Toggle(ref ui, StringId.Hash("chk_mute"), "Mute", ref toggleVal, in btn, in world.Assets);
            sliderChanged = UiSystem.Slider(ref ui, StringId.Hash("sld_vol"), ref sliderVal, 0f, 1f, in sld, in inp, keyboardStep: 0.1f);
            UiSystem.EndContainer(ref ui);
            UiSystem.EndFrameAndLayout(ref ui, in inp);
        }

        // Initial layout frame
        RunUiFrame(ref input, out _, out _, out _);

        // Press DpadDown -> focuses first widget ("btn_play")
        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, true);
        RunUiFrame(ref input, out _, out _, out _);
        Assert.Equal(StringId.Hash("btn_play"), ui.FocusedId, "First DpadDown focuses btn_play");

        // Press Gamepad South -> activates btn_play
        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, false);
        input.SetGamepadButton(0, GamepadButton.South, true);
        RunUiFrame(ref input, out bool clicked, out _, out _);
        Assert.True(clicked, "Gamepad South activates focused button");

        // DpadDown twice -> moves spatially to chk_mute, then sld_vol
        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.South, false);
        input.SetGamepadButton(0, GamepadButton.DPadDown, true);
        RunUiFrame(ref input, out _, out _, out _);
        Assert.Equal(StringId.Hash("chk_mute"), ui.FocusedId, "Spatial nav moves down to chk_mute");

        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, false);
        input.SetGamepadButton(0, GamepadButton.South, true);
        RunUiFrame(ref input, out _, out bool tChanged, out _);
        Assert.True(tChanged && toggleVal, "Gamepad South toggles checkbox");

        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.South, false);
        input.SetGamepadButton(0, GamepadButton.DPadDown, true);
        RunUiFrame(ref input, out _, out _, out _);
        Assert.Equal(StringId.Hash("sld_vol"), ui.FocusedId, "Spatial nav moves down to sld_vol");

        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, false);
        input.SetGamepadButton(0, GamepadButton.DPadRight, true);
        RunUiFrame(ref input, out _, out _, out bool sChanged);
        Assert.True(sChanged, "DpadRight adjusts focused slider");
        Assert.Near(0.6f, sliderVal, 0.01f, "Slider incremented by keyboardStep");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Spatial focus test zero native leaks");
    }

    private static void TestUtf8TextInputEditing()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;
        FixedString256 text = FixedString256.From("Ab");
        UiStyle boxStyle = UiStyle.DefaultButton(FontHandle.Invalid);

        // Focus text input explicitly and feed UTF-8 multi-byte rune + Backspace
        ui.FocusedId = StringId.Hash("name_box");
        input.BeginFrame();
        input.AppendTextInputUtf8("ş"u8);

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool changed1 = UiSystem.TextInput(ref ui, StringId.Hash("name_box"), ref text, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(changed1, "TextInput appends UTF-8 rune");
        Assert.Equal("Abş", text.ToString(), "UTF-8 rune appended accurately");
        Assert.Equal((byte)1, ui.WantsOsTextInput, "Focused TextInput requests OS text input");

        // Backspace removes full multi-byte UTF-8 rune 'ş' cleanly
        input.BeginFrame();
        input.SetKey(KeyCode.Backspace, true);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool changed2 = UiSystem.TextInput(ref ui, StringId.Hash("name_box"), ref text, in boxStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(changed2, "Backspace mutates TextInput");
        Assert.Equal("Ab", text.ToString(), "Backspace deletes full multi-byte UTF-8 rune");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "TextInput zero native leaks");
    }

    private static void TestZeroGcSyncToWorldPoolReuse()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 64);

        BundleId b = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, b, StringId.Hash("white"));
        FontHandle font = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, b, StringId.Hash("ui_font"), 36f, 512, 6);
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, font, baseOverlayOrder: 250);
        Assert.Equal((short)250, ui.BaseOverlayOrder, "UiContext.Create stores BaseOverlayOrder");

        SceneId uiScene = SceneId.Create(1, 1);
        InputState input = default;
        UiStyle panelStyle = UiStyle.DefaultPanel();
        panelStyle.Anchor = UiAnchor.TopLeft;
        UiStyle btnStyle = UiStyle.DefaultButton(font);

        void RunOnce()
        {
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.BeginContainer(ref ui, StringId.Hash("p"), in panelStyle);
            UiSystem.Button(ref ui, StringId.Hash("b1"), "Start", in btnStyle, in world.Assets);
            UiSystem.Button(ref ui, StringId.Hash("b2"), "Quit", in btnStyle, in world.Assets);
            UiSystem.ProgressBar(ref ui, StringId.Hash("hp"), 0.75f, in btnStyle);
            UiSystem.EndContainer(ref ui);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
        }

        // Warmup pool allocation & JIT
        RunOnce();
        int entitiesAfterFrame1 = world.Entities.AliveCount;
        Assert.True(entitiesAfterFrame1 > 0, "Pool spawned UI entities");
        Assert.True(world.RenderComponents.SpriteCount > 0 && world.RenderComponents.TextCount > 0, "UiSystem.SyncToWorld populated sprites and texts");
        for (int si = 0; si < world.RenderComponents.SpriteCount; si++)
        {
            ref readonly SpriteData sp = ref world.RenderComponents.Sprites[si];
            Assert.Equal((byte)0, sp.DepthTest, $"UI sprite[{si}] uses DepthTest=0 overlay mode");
            Assert.True(sp.OverlayOrder >= 250, $"UI sprite[{si}] OverlayOrder >= BaseOverlayOrder ({sp.OverlayOrder})");
        }

        for (int ti = 0; ti < world.RenderComponents.TextCount; ti++)
        {
            ref readonly TextData td = ref world.RenderComponents.Texts[ti];
            Assert.Equal((byte)0, td.DepthTest, $"UI text[{ti}] uses DepthTest=0 overlay mode");
            Assert.True(td.OverlayOrder >= 250, $"UI text[{ti}] OverlayOrder >= BaseOverlayOrder ({td.OverlayOrder})");
        }

        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int f = 0; f < 60; f++)
        {
            RunOnce();
        }
        long gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
        Assert.Equal(0L, gcDelta, "60 frames of UiSystem layout + SyncToWorld allocate 0 GC bytes");
        Assert.Equal(entitiesAfterFrame1, world.Entities.AliveCount, "Zero entity churn across 60 UI frames");

        UiSystem.ClearWorldPool(ref ui, ref world);
        Assert.Equal(0, world.Entities.AliveCount, "ClearWorldPool destroys all pooled UI entities");

        AssetSystem.UnloadByBundle(ref world.Assets, b);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "UiSystem pool reuse zero native leaks");
    }

    private static void TestScrollAreaFitParentAndClamp()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;

        UiStyle colStyle = UiStyle.DefaultPanel();
        colStyle.Direction = UiLayoutDirection.Column;
        colStyle.Width = UiSize.Fixed(300f);
        colStyle.Height = UiSize.Fit();
        colStyle.Padding = UiEdges.All(10f);
        colStyle.Gap = 0f;
        colStyle.Anchor = UiAnchor.BottomLeft;

        UiStyle scrollStyle = UiStyle.DefaultContainer();
        scrollStyle.Direction = UiLayoutDirection.Column;
        scrollStyle.Width = UiSize.Fixed(280f);
        scrollStyle.Height = UiSize.Fixed(200f);
        scrollStyle.Padding = default;
        scrollStyle.Gap = 0f;

        UiStyle btnStyle = UiStyle.DefaultButton(FontHandle.Invalid);
        btnStyle.Width = UiSize.Fixed(280f);
        btnStyle.Height = UiSize.Fixed(100f);

        void RunLayout(in InputState inp)
        {
            UiSystem.BeginFrame(ref ui, in inp, 1280f, 720f, 1f / 60f);
            UiSystem.BeginContainer(ref ui, StringId.Hash("fit_col"), in colStyle);
            UiSystem.BeginScrollArea(ref ui, StringId.Hash("scroll"), in scrollStyle);
            for (int i = 0; i < 5; i++)
            {
                UiSystem.Button(ref ui, StringId.Hash($"sb_{i}"), "Item", in btnStyle, in world.Assets);
            }

            UiSystem.EndScrollArea(ref ui);
            UiSystem.EndContainer(ref ui);
            UiSystem.EndFrameAndLayout(ref ui, in inp);
        }

        // Frame 1: measure & resolve parent Fit Column containing Fixed(200) ScrollArea with 5x100px buttons
        RunLayout(in input);

        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("fit_col"), out Vec4 colRect), "fit_col resolved");
        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("scroll"), out Vec4 scrollRect), "scroll resolved");
        Assert.Near(220f, colRect.W, 0.01f, "Fit parent Column height equals ScrollArea Fixed(200) + vertical padding (20), not 500 + 20");
        Assert.Near(200f, scrollRect.W, 0.01f, "ScrollArea height stays Fixed(200)");
        Assert.True(ui.WidgetStates.TryGet(StringId.Hash("scroll").Value, out UiWidgetState st1), "ScrollArea state persisted");
        Assert.Near(500f, st1.ContentHeight, 0.01f, "ScrollArea preserves full 500px ContentHeight");

        // Frame 2: scroll down far beyond end -> ScrollY clamps to 500 - 200 = 300
        input.BeginFrame();
        input.MouseX = 150f;
        input.MouseY = 720f - 100f;
        input.MouseWheelY = -20f;
        RunLayout(in input);

        Assert.True(ui.WidgetStates.TryGet(StringId.Hash("scroll").Value, out UiWidgetState st2), "ScrollArea state after scroll");
        Assert.Near(300f, st2.ScrollY, 0.01f, "ScrollY clamps to ContentHeight (500) - viewport height (200) = 300");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "ScrollArea Fit parent test zero native leaks");
    }

    private static void TestCrossAxisGrowAndClampedPercent()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;

        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);

        // Column with inner width = 400 (420 - 20 padding), child with cross-axis Width = Grow(2f)
        UiStyle colStyle = UiStyle.DefaultContainer();
        colStyle.Direction = UiLayoutDirection.Column;
        colStyle.Width = UiSize.Fixed(420f);
        colStyle.Height = UiSize.Fixed(200f);
        colStyle.Padding = UiEdges.All(10f);
        colStyle.Gap = 0f;
        colStyle.Anchor = UiAnchor.TopLeft;
        UiSystem.BeginContainer(ref ui, StringId.Hash("col_box"), in colStyle);

        UiStyle crossGrow = UiStyle.DefaultContainer();
        crossGrow.Width = UiSize.Grow(2f);
        crossGrow.Height = UiSize.Fixed(40f);
        UiSystem.Panel(ref ui, StringId.Hash("col_grow_child"), in crossGrow);
        UiSystem.EndContainer(ref ui);

        // Overlay with inner size 280 x 130, child with Grow(3f) x Grow(2f)
        UiStyle ovStyle = UiStyle.DefaultContainer();
        ovStyle.Direction = UiLayoutDirection.Overlay;
        ovStyle.Width = UiSize.Fixed(300f);
        ovStyle.Height = UiSize.Fixed(150f);
        ovStyle.Padding = UiEdges.All(10f);
        ovStyle.Anchor = UiAnchor.TopRight;
        UiSystem.BeginContainer(ref ui, StringId.Hash("ov_box"), in ovStyle);

        UiStyle ovChild = UiStyle.DefaultContainer();
        ovChild.Width = UiSize.Grow(3f);
        ovChild.Height = UiSize.Grow(2f);
        UiSystem.Panel(ref ui, StringId.Hash("ov_grow_child"), in ovChild);
        UiSystem.EndContainer(ref ui);

        // Row with Percent(1.5f) + Grow(1f) -> clamps Percent to 1.0, Grow gets 0
        UiStyle rowOverStyle = UiStyle.DefaultContainer();
        rowOverStyle.Direction = UiLayoutDirection.Row;
        rowOverStyle.Width = UiSize.Fixed(400f);
        rowOverStyle.Height = UiSize.Fixed(80f);
        rowOverStyle.Padding = default;
        rowOverStyle.Gap = 0f;
        rowOverStyle.Anchor = UiAnchor.BottomLeft;
        UiSystem.BeginContainer(ref ui, StringId.Hash("row_over"), in rowOverStyle);

        UiStyle pctOver = UiStyle.DefaultContainer();
        pctOver.Width = UiSize.Percent(1.5f);
        pctOver.Height = UiSize.Fixed(40f);
        UiSystem.Panel(ref ui, StringId.Hash("row_pct_over"), in pctOver);

        UiStyle growOne = UiStyle.DefaultContainer();
        growOne.Width = UiSize.Grow(1f);
        growOne.Height = UiSize.Fixed(40f);
        UiSystem.Panel(ref ui, StringId.Hash("row_grow_after_over"), in growOne);
        UiSystem.EndContainer(ref ui);

        // Row with negative Percent(-0.5f) + Grow(1f) -> clamps Percent to 0.0, Grow gets 400 (not 600!)
        UiStyle rowNegStyle = rowOverStyle;
        rowNegStyle.Anchor = UiAnchor.BottomRight;
        UiSystem.BeginContainer(ref ui, StringId.Hash("row_neg"), in rowNegStyle);

        UiStyle pctNeg = UiStyle.DefaultContainer();
        pctNeg.Width = UiSize.Percent(-0.5f);
        pctNeg.Height = UiSize.Fixed(40f);
        UiSystem.Panel(ref ui, StringId.Hash("row_pct_neg"), in pctNeg);
        UiSystem.Panel(ref ui, StringId.Hash("row_grow_after_neg"), in growOne);
        UiSystem.EndContainer(ref ui);

        UiSystem.EndFrameAndLayout(ref ui, in input);

        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("col_grow_child"), out Vec4 rColChild), "col_grow_child resolved");
        Assert.Near(400f, rColChild.Z, 0.01f, "Column child with cross-axis Grow(2) resolves to innerRect.Z (400), not 800");

        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("ov_grow_child"), out Vec4 rOvChild), "ov_grow_child resolved");
        Assert.Near(280f, rOvChild.Z, 0.01f, "Overlay child with Grow(3) resolves to innerRect.Z (280)");
        Assert.Near(130f, rOvChild.W, 0.01f, "Overlay child with Grow(2) resolves to innerRect.W (130)");

        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("row_pct_over"), out Vec4 rPctOver), "row_pct_over resolved");
        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("row_grow_after_over"), out Vec4 rGrowOver), "row_grow_after_over resolved");
        Assert.Near(400f, rPctOver.Z, 0.01f, "Percent(1.5) clamps to parent inner width (400)");
        Assert.Near(0f, rGrowOver.Z, 0.01f, "Grow(1) gets 0 remaining width after clamped Percent(1.5)");

        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("row_pct_neg"), out Vec4 rPctNeg), "row_pct_neg resolved");
        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("row_grow_after_neg"), out Vec4 rGrowNeg), "row_grow_after_neg resolved");
        Assert.Near(0f, rPctNeg.Z, 0.01f, "Percent(-0.5) clamps to 0");
        Assert.Near(400f, rGrowNeg.Z, 0.01f, "Grow(1) gets exact inner width (400), not inflated by negative percent");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Cross-axis Grow and clamped Percent test zero native leaks");
    }

    private static void TestWidgetStateEvictionBounded()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid, maxNodes: 64, maxWidgets: 16);
        InputState input = default;
        UiStyle btnStyle = UiStyle.DefaultButton(FontHandle.Invalid);

        // 100 frames with fresh unique button StringIds every frame (400 distinct IDs on a maxWidgets=16 map)
        for (int f = 0; f < 100; f++)
        {
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            for (int k = 0; k < 4; k++)
            {
                UiSystem.Button(ref ui, StringId.Hash($"dyn_btn_{f}_{k}"), "B", in btnStyle, in world.Assets);
            }

            UiSystem.EndFrameAndLayout(ref ui, in input);
            Assert.True(ui.WidgetStates.Count < ui.WidgetStates.Capacity, "WidgetStates stays strictly below capacity during dynamic UI churn");
        }

        // Single-frame surge exceeding total map capacity must not throw OutOfMemoryException
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        for (int k = 0; k < 40; k++)
        {
            UiSystem.Button(ref ui, StringId.Hash($"surge_btn_{k}"), "S", in btnStyle, in world.Assets);
        }

        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(ui.WidgetStates.Count < ui.WidgetStates.Capacity, "WidgetStates stays bounded even on single-frame surge");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "WidgetState eviction test zero native leaks");
    }

    private static void TestModalBlocksObscuredScrollArea()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;

        UiStyle scrollStyle = UiStyle.DefaultPanel();
        scrollStyle.Direction = UiLayoutDirection.Column;
        scrollStyle.Width = UiSize.Fixed(200f);
        scrollStyle.Height = UiSize.Fixed(100f);
        scrollStyle.Padding = default;
        scrollStyle.Gap = 0f;
        scrollStyle.Anchor = UiAnchor.BottomLeft;

        UiStyle btnStyle = UiStyle.DefaultButton(FontHandle.Invalid);
        btnStyle.Width = UiSize.Fixed(200f);
        btnStyle.Height = UiSize.Fixed(60f);

        UiStyle modalStyle = UiStyle.DefaultPanel();
        modalStyle.Width = UiSize.Fixed(120f);
        modalStyle.Height = UiSize.Fixed(100f);
        modalStyle.Anchor = UiAnchor.BottomLeft;
        modalStyle.BlockPointer = 1;

        void RunUi(in InputState inp)
        {
            UiSystem.BeginFrame(ref ui, in inp, 1280f, 720f, 1f / 60f);
            UiSystem.BeginScrollArea(ref ui, StringId.Hash("bg_scroll"), in scrollStyle);
            for (int i = 0; i < 4; i++)
            {
                UiSystem.Button(ref ui, StringId.Hash($"mb_{i}"), "Row", in btnStyle, in world.Assets);
            }

            UiSystem.EndScrollArea(ref ui);
            UiSystem.Panel(ref ui, StringId.Hash("modal_cover"), in modalStyle);
            UiSystem.EndFrameAndLayout(ref ui, in inp);
        }

        // Frame 1: establish layout rects and z-order
        RunUi(in input);

        // Frame 2: wheel over the overlap region [0..120, 0..100] covered by modal_cover -> must NOT scroll bg_scroll
        input.BeginFrame();
        input.MouseX = 60f;
        input.MouseY = 720f - 50f;
        input.MouseWheelY = -2f;
        RunUi(in input);

        Assert.Equal(StringId.Hash("modal_cover"), ui.HoveredId, "Topmost BlockPointer modal wins pointer hit");
        Assert.Equal(StringId.Empty, ui.HoveredScrollId, "Modal with no scroll owner clears HoveredScrollId");
        Assert.True(ui.WidgetStates.TryGet(StringId.Hash("bg_scroll").Value, out UiWidgetState stBlocked), "bg_scroll state present");
        Assert.Near(0f, stBlocked.ScrollY, 0.001f, "Obscured ScrollArea does not scroll behind covering BlockPointer modal");

        // Frame 3: wheel over unobstructed region [120..200, 0..100] -> scrolls bg_scroll normally
        input.BeginFrame();
        input.MouseX = 160f;
        input.MouseY = 720f - 50f;
        input.MouseWheelY = -2f;
        RunUi(in input);

        Assert.Equal(StringId.Hash("bg_scroll"), ui.HoveredScrollId, "Unobstructed child inside bg_scroll resolves bg_scroll as scroll owner");
        Assert.True(ui.WidgetStates.TryGet(StringId.Hash("bg_scroll").Value, out UiWidgetState stScrolled), "bg_scroll state present after unobstructed scroll");
        Assert.True(stScrolled.ScrollY > 10f, "Unobstructed ScrollArea scrolls normally");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Modal scroll blocking test zero native leaks");
    }

    private static void TestPoolRecoveryAfterSceneDestroy()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 512, 64);

        BundleId b = BundleId.Create(1, 1);
        TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, b, StringId.Hash("white"));
        FontHandle font = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, b, StringId.Hash("ui_font"), 36f, 512, 6);
        UiContext ui = UiContext.Create(ref alloc.Persistent, white, font);

        SceneId uiScene = SceneId.Create(1, 1);
        InputState input = default;
        UiStyle panelStyle = UiStyle.DefaultPanel();
        panelStyle.Anchor = UiAnchor.TopLeft;
        UiStyle btnStyle = UiStyle.DefaultButton(font);

        void RunOnce()
        {
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.BeginContainer(ref ui, StringId.Hash("p"), in panelStyle);
            UiSystem.Button(ref ui, StringId.Hash("b1"), "Play", in btnStyle, in world.Assets);
            UiSystem.Button(ref ui, StringId.Hash("b2"), "Exit", in btnStyle, in world.Assets);
            UiSystem.EndContainer(ref ui);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref world, uiScene);
        }

        RunOnce();
        int initialSprites = world.RenderComponents.SpriteCount;
        int initialTexts = world.RenderComponents.TextCount;
        Assert.True(initialSprites > 0 && initialTexts > 0, "Initial SyncToWorld creates sprites and texts");

        // Unload scene objects WITHOUT calling UiSystem.ClearWorldPool
        EngineWorldSystem.DestroySceneObjects(ref world, uiScene, ref alloc.Scratch);
        Assert.Equal(0, world.Entities.AliveCount, "DestroySceneObjects destroyed all UI entities");
        Assert.Equal(0, world.RenderComponents.SpriteCount, "DestroySceneObjects removed all UI sprites");
        Assert.Equal(0, world.RenderComponents.TextCount, "DestroySceneObjects removed all UI texts");

        // Next SyncToWorld must detect dead pool slots and respawn sprites & texts cleanly
        RunOnce();
        Assert.Equal(initialSprites, world.RenderComponents.SpriteCount, "SyncToWorld respawns all pooled sprites after scene destroy");
        Assert.Equal(initialTexts, world.RenderComponents.TextCount, "SyncToWorld respawns all pooled texts after scene destroy");

        for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
        {
            ref readonly SpriteData sp = ref world.RenderComponents.Sprites[i];
            Assert.True(EntitySystem.IsAlive(in world.Entities, sp.Entity), "Respawned sprite entity is alive");
            Assert.Equal((byte)1, sp.Visible, "Respawned sprite is visible");
        }

        for (int i = 0; i < world.RenderComponents.TextCount; i++)
        {
            ref readonly TextData td = ref world.RenderComponents.Texts[i];
            Assert.True(EntitySystem.IsAlive(in world.Entities, td.Entity), "Respawned text entity is alive");
            Assert.Equal((byte)1, td.Visible, "Respawned text is visible");
        }

        UiSystem.ClearWorldPool(ref ui, ref world);
        AssetSystem.UnloadByBundle(ref world.Assets, b);
        bundleArena.Dispose();
        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Pool recovery test zero native leaks");
    }

    private static void TestFocusBlurToggleKeyboardAndSafety()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 512 * 1024, 128 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 256, 64);
        UiContext ui = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid);
        InputState input = default;
        input.SetGamepadConnected(0, true, 1);

        // 1. Outside click blurs focused TextInput (empty space AND non-focusable panel)
        UiStyle panelStyle = UiStyle.DefaultPanel();
        panelStyle.Direction = UiLayoutDirection.Column;
        panelStyle.Width = UiSize.Fixed(300f);
        panelStyle.Height = UiSize.Fixed(120f);
        panelStyle.Padding = UiEdges.All(12f);
        panelStyle.Anchor = UiAnchor.BottomLeft;

        UiStyle inputStyle = UiStyle.DefaultButton(FontHandle.Invalid);
        inputStyle.Width = UiSize.Fixed(200f);
        inputStyle.Height = UiSize.Fixed(40f);

        FixedString256 nameBuf = FixedString256.From("Hero");
        StringId txtId = StringId.Hash("txt_name");

        void RunBlurFrame(in InputState inp)
        {
            UiSystem.BeginFrame(ref ui, in inp, 1280f, 720f, 1f / 60f);
            UiSystem.BeginContainer(ref ui, StringId.Hash("bg_panel"), in panelStyle);
            UiSystem.TextInput(ref ui, txtId, ref nameBuf, in inputStyle, in inp, in world.Assets);
            UiSystem.EndContainer(ref ui);
            UiSystem.EndFrameAndLayout(ref ui, in inp);
        }

        ui.FocusedId = txtId;
        RunBlurFrame(in input);
        Assert.Equal(txtId, ui.FocusedId, "TextInput initially focused");
        Assert.Equal((byte)1, ui.WantsOsTextInput, "Focused TextInput wants OS text input");

        // Click empty space outside panel -> clears focus & WantsOsTextInput
        input.BeginFrame();
        input.MouseX = 900f;
        input.MouseY = 100f;
        input.MouseButtonsDown = 1u;
        RunBlurFrame(in input);
        Assert.Equal(StringId.Empty, ui.FocusedId, "Clicking empty space blurs focused TextInput");
        Assert.Equal((byte)0, ui.WantsOsTextInput, "Blurred TextInput stops requesting OS text input");

        // Re-focus TextInput, release mouse, then click on non-focusable bg_panel outside txt_name
        input.BeginFrame();
        input.MouseButtonsDown = 0u;
        ui.FocusedId = txtId;
        RunBlurFrame(in input);
        Assert.Equal((byte)1, ui.WantsOsTextInput, "Re-focused TextInput requests OS text input");

        input.BeginFrame();
        input.MouseX = 260f;
        input.MouseY = 720f - 20f;
        input.MouseButtonsDown = 1u;
        RunBlurFrame(in input);
        Assert.Equal(StringId.Hash("bg_panel"), ui.HoveredId, "Pointer hits non-focusable panel");
        Assert.Equal(StringId.Empty, ui.FocusedId, "Clicking non-focusable panel blurs focused TextInput");
        Assert.Equal((byte)0, ui.WantsOsTextInput, "WantsOsTextInput clears after panel click");

        // 2. Toggle hovered + focused + Enter sets ConsumedKeyboard = 1
        UiStyle toggleStyle = UiStyle.DefaultButton(FontHandle.Invalid);
        toggleStyle.Width = UiSize.Fixed(180f);
        toggleStyle.Height = UiSize.Fixed(40f);
        toggleStyle.Anchor = UiAnchor.BottomLeft;
        StringId toggleId = StringId.Hash("chk_hover");
        bool checkedVal = false;

        input = default;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.Toggle(ref ui, toggleId, "Sound", ref checkedVal, in toggleStyle, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        input.BeginFrame();
        input.MouseX = 90f;
        input.MouseY = 720f - 20f;
        input.SetKey(KeyCode.Return, true);
        ui.FocusedId = toggleId;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool toggled = UiSystem.Toggle(ref ui, toggleId, "Sound", ref checkedVal, in toggleStyle, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.Equal(toggleId, ui.HoveredId, "Mouse is hovering toggle while Enter is pressed");
        Assert.True(toggled && checkedVal, "Enter activates focused toggle even while hovered");
        Assert.Equal((byte)1, ui.ConsumedKeyboard, "Toggle keyboard confirm sets ConsumedKeyboard even when mouse hovers");

        // 3. ParentOverflowDepth preserves enclosing parent stack when MaxNodes is exceeded
        UiContext tinyUi = UiContext.Create(ref alloc.Persistent, TextureHandle.Invalid, maxNodes: 16, maxWidgets: 16);
        UiStyle boxStyle = UiStyle.DefaultContainer();
        input = default;
        UiSystem.BeginFrame(ref tinyUi, in input, 1280f, 720f, 1f / 60f);
        UiSystem.BeginContainer(ref tinyUi, StringId.Hash("outer"), in boxStyle);
        Assert.Equal(2, tinyUi.ParentStackDepth, "Outer container pushed onto ParentStack");
        for (int i = 0; i < 14; i++)
        {
            UiSystem.Panel(ref tinyUi, StringId.Hash($"fill_{i}"), in boxStyle);
        }

        int ov1 = UiSystem.BeginContainer(ref tinyUi, StringId.Hash("ov1"), in boxStyle);
        int ov2 = UiSystem.BeginContainer(ref tinyUi, StringId.Hash("ov2"), in boxStyle);
        Assert.Equal(-1, ov1, "Overflowing BeginContainer returns -1");
        Assert.Equal(-1, ov2, "Nested overflowing BeginContainer returns -1");
        Assert.Equal(2, tinyUi.ParentOverflowDepth, "ParentOverflowDepth tracks nested overflows");
        Assert.Equal(2, tinyUi.ParentStackDepth, "ParentStackDepth stays intact during overflow");

        UiSystem.EndContainer(ref tinyUi);
        UiSystem.EndContainer(ref tinyUi);
        Assert.Equal(0, tinyUi.ParentOverflowDepth, "Matching EndContainers clear ParentOverflowDepth");
        Assert.Equal(2, tinyUi.ParentStackDepth, "Enclosing outer container is NOT prematurely popped");
        UiSystem.EndContainer(ref tinyUi);
        Assert.Equal(1, tinyUi.ParentStackDepth, "Final EndContainer pops outer container back to root");

        // 4. UTF-8 CaretBytePos snaps cleanly to leading byte after external buffer mutation
        FixedString256 utf8Buf = FixedString256.From("abcd");
        StringId utf8Id = StringId.Hash("utf8_snap");
        input = default;
        ui.FocusedId = utf8Id;
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        UiSystem.TextInput(ref ui, utf8Id, ref utf8Buf, in inputStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);

        // Move caret left twice (4 -> 3 -> 2)
        for (int step = 0; step < 2; step++)
        {
            input.BeginFrame();
            input.SetKey(KeyCode.Left, true);
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.TextInput(ref ui, utf8Id, ref utf8Buf, in inputStyle, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);

            input.BeginFrame();
            input.SetKey(KeyCode.Left, false);
            UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
            UiSystem.TextInput(ref ui, utf8Id, ref utf8Buf, in inputStyle, in input, in world.Assets);
            UiSystem.EndFrameAndLayout(ref ui, in input);
        }

        // Externally mutate buffer to multi-byte UTF-8 "aşı" so byte index 2 is a continuation byte (0x9F) of 'ş'
        utf8Buf = FixedString256.From("aşı");
        input.BeginFrame();
        input.AppendTextInputUtf8("X"u8);
        UiSystem.BeginFrame(ref ui, in input, 1280f, 720f, 1f / 60f);
        bool snapChanged = UiSystem.TextInput(ref ui, utf8Id, ref utf8Buf, in inputStyle, in input, in world.Assets);
        UiSystem.EndFrameAndLayout(ref ui, in input);
        Assert.True(snapChanged, "Inserting after UTF-8 caret snap succeeds");
        Assert.Equal("aXşı", utf8Buf.ToString(), "Caret snapped back to UTF-8 leading byte boundary before inserting");

        // 5. ApplyFocusAndScrollIntoView aligns against padded innerRect of ScrollArea
        UiStyle padScrollStyle = UiStyle.DefaultPanel();
        padScrollStyle.Direction = UiLayoutDirection.Column;
        padScrollStyle.Width = UiSize.Fixed(200f);
        padScrollStyle.Height = UiSize.Fixed(100f);
        padScrollStyle.Padding = UiEdges.All(16f);
        padScrollStyle.Gap = 0f;
        padScrollStyle.Anchor = UiAnchor.BottomLeft;

        UiStyle padBtnStyle = UiStyle.DefaultButton(FontHandle.Invalid);
        padBtnStyle.Width = UiSize.Fixed(168f);
        padBtnStyle.Height = UiSize.Fixed(50f);

        void RunPadScroll(in InputState inp)
        {
            UiSystem.BeginFrame(ref ui, in inp, 1280f, 720f, 1f / 60f);
            UiSystem.BeginScrollArea(ref ui, StringId.Hash("pad_scroll"), in padScrollStyle);
            UiSystem.Button(ref ui, StringId.Hash("pb0"), "P0", in padBtnStyle, in world.Assets);
            UiSystem.Button(ref ui, StringId.Hash("pb1"), "P1", in padBtnStyle, in world.Assets);
            UiSystem.Button(ref ui, StringId.Hash("pb2"), "P2", in padBtnStyle, in world.Assets);
            UiSystem.EndScrollArea(ref ui);
            UiSystem.EndFrameAndLayout(ref ui, in inp);
        }

        ui.FocusedId = StringId.Empty;
        input = default;
        input.SetGamepadConnected(0, true, 1);
        RunPadScroll(in input);

        // First DPadDown focuses pb0
        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, true);
        RunPadScroll(in input);
        Assert.Equal(StringId.Hash("pb0"), ui.FocusedId, "First DPadDown focuses pb0");

        // Release then press DPadDown -> focuses pb1 and scrolls it inside padded innerRect (y >= 16)
        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, false);
        RunPadScroll(in input);

        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, true);
        RunPadScroll(in input);
        Assert.Equal(StringId.Hash("pb1"), ui.FocusedId, "Second DPadDown focuses pb1");

        // Next layout frame applies updated scroll offset
        input.BeginFrame();
        input.SetGamepadButton(0, GamepadButton.DPadDown, false);
        RunPadScroll(in input);
        Assert.True(UiSystem.TryGetNodeRect(in ui, StringId.Hash("pb1"), out Vec4 pb1Rect), "pb1 resolved after scroll-into-view");
        Assert.Near(16f, pb1Rect.Y, 0.05f, "Scroll-into-view aligns focused item to padded ScrollArea innerRect.Y (16)");

        alloc.Dispose();
        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Focus/toggle/safety tests zero native leaks");
    }

    private static void TestGpuScissorClipBatchRendering()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 512 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        EngineWorld* world = alloc.Persistent.Alloc<EngineWorld>(1, 64);
        *world = EngineWorld.Create(ref alloc.Persistent, 256, 64);

        var window = PlatformSystem.InitWindow("UI Scissor Test", 320, 180, hidden: true, mode: WindowMode.Windowed);
        GpuContext* gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
        GpuSystem.Init(gpu, window.Window, ref alloc.Persistent, ref world->Assets, debugMode: false);

        try
        {
            ShaderSystem.CompileBuiltinShaders(ref *gpu);
            GpuSystem.EnsureCaptureTarget(ref *gpu, 320, 180);

            BundleId b = BundleId.Create(1, 1);
            TextureHandle white = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world->Assets, b, StringId.Hash("w"));
            FontHandle font = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world->Assets, b, StringId.Hash("f"), 32f, 512, 6);
            BatchRenderer.UploadPendingAssets(ref *gpu, ref *world);

            CameraSystem.CreateOrthographicUI(ref world->Cameras, 320f, 180f);
            UiContext ui = UiContext.Create(ref alloc.Persistent, white, font);
            InputState input = default;

            // Clip a bright green 300x160 panel inside a 100x100 ScrollArea at bottom-left
            UiStyle scrollSt = UiStyle.DefaultPanel(new ColorF(0.05f, 0.05f, 0.1f, 1f));
            scrollSt.Width = UiSize.Fixed(100f);
            scrollSt.Height = UiSize.Fixed(100f);
            scrollSt.Padding = default;
            scrollSt.Anchor = UiAnchor.BottomLeft;

            UiStyle childSt = UiStyle.DefaultPanel(new ColorF(0f, 1f, 0f, 1f));
            childSt.Width = UiSize.Fixed(300f);
            childSt.Height = UiSize.Fixed(160f);

            UiSystem.BeginFrame(ref ui, in input, 320f, 180f, 1f / 60f);
            UiSystem.BeginScrollArea(ref ui, StringId.Hash("clip_box"), in scrollSt);
            UiSystem.Panel(ref ui, StringId.Hash("big_green"), in childSt);
            UiSystem.EndScrollArea(ref ui);
            UiSystem.EndFrameAndLayout(ref ui, in input);
            UiSystem.SyncToWorld(ref ui, ref *world, SceneId.Create(1, 1));

            EngineWorldSystem.StepCoreSystems(ref *world, ref alloc, 1f / 60f, 320f, 180f);
            BatchRenderer.RenderFrame(ref *gpu, ref *world, ref alloc, SceneLighting.Default, captureToOffscreen: true);

            byte[] rgba = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgba), "Read GPU capture buffer");

            // Inside bottom-left clip [0..100] -> screenY ~ 130 (since Y=0 is bottom in UI, top=0 in PNG): green pixel
            int inIdx = (130 * 320 + 50) * 4;
            Assert.True(rgba[inIdx + 1] > 180 && rgba[inIdx + 0] < 40, "Pixel inside scissor clip is bright green");

            // Outside scissor clip (x = 220, y = 130): must NOT be green!
            int outIdx = (130 * 320 + 220) * 4;
            Assert.True(rgba[outIdx + 1] < 80, "Pixel outside scissor clip is cleanly clipped");

            UiSystem.ClearWorldPool(ref ui, ref *world);
            AssetSystem.UnloadByBundle(ref world->Assets, b);
        }
        finally
        {
            GpuSystem.Dispose(ref *gpu, ref world->Assets);
            PlatformSystem.Shutdown(ref window);
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "GPU scissor clip test zero native leaks");
    }
}
