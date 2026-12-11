using System;
using System.Runtime.CompilerServices;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Platform;
using BringEngine.Simulation.Input;

namespace BringEngine.Tests;

public static unsafe class TouchAndDisplayTests
{
    public static void RunAll(bool headlessOnly = false)
    {
        Console.WriteLine("=== Touch Input & Multi-Display Platform Tests ===");
        Assert.Run("TouchInput_LifecycleBeganMovedStationaryEndedCancelled", &TestTouchLifecycle);
        Assert.Run("TouchInput_Capacity32OverflowMultiDeviceAndCompaction", &TestTouchCapacityAndMultiDevice);
        Assert.Run("TouchInput_ClearBySourceAndApplyFocusLost", &TestTouchClearBySourceAndFocusLost);
        Assert.Run("TouchInput_NanInfSanitizationAndScaleNormalizedToPixel", &TestTouchSanitizationAndScaling);
        Assert.Run("TouchInput_UnmanagedBlittableValueCopyAndZeroGcHotLoop", &TestTouchUnmanagedAndZeroGc);
        Assert.Run("DisplayTargeting_PureSelectionPositioningAndNullWindowGuards", &TestDisplaySelectionAndPositioning);
        if (!headlessOnly)
        {
            Assert.Run("DisplayTargeting_SdlDisplaysZeroGcAndMoveToDisplay", &TestSdlDisplayEnumerationAndMove);
        }
    }

    private static void TestTouchLifecycle()
    {
        InputState input = default;
        Assert.Equal(0, input.TouchCount, "Initially 0 touches");
        Assert.Equal(0, input.ActiveTouchCount, "Initially 0 active touches");

        // Frame 1: touch down -> Began
        input.BeginFrame();
        Assert.True(input.UpsertTouch(10L, 100L, 200f, 300f, pressure: 0.75f, source: TouchSource.SdlTouch), "Insert touch 1");
        Assert.Equal(1, input.TouchCount, "TouchCount == 1");
        Assert.Equal(1, input.ActiveTouchCount, "ActiveTouchCount == 1");

        Assert.True(input.TryGetTouch(10L, 100L, out TouchPoint t), "TryGetTouch finds touch 1");
        Assert.Equal((byte)1, t.Active, "Touch Active == 1");
        Assert.True(t.IsActive && t.IsDown && !t.IsEndedOrCancelled, "Touch IsDown flags");
        Assert.Equal((byte)TouchPhase.Began, (byte)t.Phase, "Initial phase is Began");
        Assert.Equal((byte)TouchSource.SdlTouch, (byte)t.Source, "Source is SdlTouch");
        Assert.Near(200f, t.X, 1e-4f, "Began X");
        Assert.Near(300f, t.Y, 1e-4f, "Began Y");
        Assert.Near(200f, t.PrevX, 1e-4f, "Began PrevX");
        Assert.Near(300f, t.PrevY, 1e-4f, "Began PrevY");
        Assert.Near(0f, t.DeltaX, 1e-4f, "Began DeltaX");
        Assert.Near(0f, t.DeltaY, 1e-4f, "Began DeltaY");
        Assert.Near(0.75f, t.Pressure, 1e-4f, "Began Pressure");

        // Same-frame update keeps Phase == Began while updating position & delta from start-of-frame PrevX/PrevY
        Assert.True(input.UpsertTouch(10L, 100L, 212f, 308f, pressure: 0.9f, source: TouchSource.SdlTouch), "Same-frame move");
        Assert.True(input.TryGetTouch(10L, 100L, out t), "TryGetTouch after same-frame move");
        Assert.Equal((byte)TouchPhase.Began, (byte)t.Phase, "Phase stays Began within same frame");
        Assert.Near(200f, t.PrevX, 1e-4f, "PrevX stays frame-start");
        Assert.Near(300f, t.PrevY, 1e-4f, "PrevY stays frame-start");
        Assert.Near(12f, t.DeltaX, 1e-4f, "Same-frame DeltaX");
        Assert.Near(8f, t.DeltaY, 1e-4f, "Same-frame DeltaY");
        Assert.Near(0.9f, t.Pressure, 1e-4f, "Updated pressure");

        // Frame 2: BeginFrame -> Stationary, Prev = Pos, Delta = 0
        input.BeginFrame();
        Assert.Equal(1, input.TouchCount, "Touch survives BeginFrame");
        t = input.GetTouch(0);
        Assert.Equal((byte)TouchPhase.Stationary, (byte)t.Phase, "Began transitions to Stationary");
        Assert.Near(212f, t.PrevX, 1e-4f, "Stationary PrevX synced");
        Assert.Near(308f, t.PrevY, 1e-4f, "Stationary PrevY synced");
        Assert.Near(0f, t.DeltaX, 1e-4f, "Stationary DeltaX zeroed");
        Assert.Near(0f, t.DeltaY, 1e-4f, "Stationary DeltaY zeroed");

        // Frame 2: two motions accumulate cleanly into DeltaX/DeltaY and phase becomes Moved
        Assert.True(input.UpsertTouch(10L, 100L, 232f, 318f, pressure: 0.8f, source: TouchSource.SdlTouch), "Move 1");
        Assert.True(input.UpsertTouch(10L, 100L, 252f, 338f, pressure: 0.6f, source: TouchSource.SdlTouch), "Move 2");
        Assert.True(input.TryGetTouch(10L, 100L, out t), "TryGetTouch after moves");
        Assert.Equal((byte)TouchPhase.Moved, (byte)t.Phase, "Phase is Moved");
        Assert.Near(212f, t.PrevX, 1e-4f, "Moved PrevX is frame-start");
        Assert.Near(308f, t.PrevY, 1e-4f, "Moved PrevY is frame-start");
        Assert.Near(40f, t.DeltaX, 1e-4f, "Accumulated DeltaX == 40");
        Assert.Near(30f, t.DeltaY, 1e-4f, "Accumulated DeltaY == 30");
        Assert.Near(0.6f, t.Pressure, 1e-4f, "Moved Pressure");

        // Frame 3: BeginFrame transitions Moved -> Stationary
        input.BeginFrame();
        t = input.GetTouch(0);
        Assert.Equal((byte)TouchPhase.Stationary, (byte)t.Phase, "Moved transitions to Stationary");
        Assert.Near(252f, t.PrevX, 1e-4f, "PrevX synced after move");
        Assert.Near(0f, t.DeltaX, 1e-4f, "DeltaX zeroed after move");

        // Frame 3: EndTouch preserves readable Ended edge for one frame
        Assert.True(input.EndTouch(10L, 100L, 260f, 342f, cancelled: false), "EndTouch succeeds");
        Assert.True(!input.EndTouch(10L, 100L, 260f, 342f, cancelled: false), "Duplicate EndTouch returns false");
        Assert.True(!input.EndTouch(10L, 999L, 0f, 0f, cancelled: false), "Unknown EndTouch returns false");
        Assert.Equal(1, input.TouchCount, "Ended touch stays readable for 1 frame");
        Assert.Equal(0, input.ActiveTouchCount, "ActiveTouchCount excludes Ended touch");
        Assert.True(input.TryGetTouch(10L, 100L, out t), "TryGetTouch finds Ended touch");
        Assert.Equal((byte)TouchPhase.Ended, (byte)t.Phase, "Phase is Ended");
        Assert.True(t.IsEndedOrCancelled && !t.IsDown, "Ended flags");
        Assert.Near(8f, t.DeltaX, 1e-4f, "Ended DeltaX");
        Assert.Near(4f, t.DeltaY, 1e-4f, "Ended DeltaY");
        Assert.Near(0f, t.Pressure, 1e-4f, "Ended pressure zeroed");

        // Same-frame re-touch with same ID reuses slot cleanly as fresh Began (no duplicate!)
        Assert.True(input.UpsertTouch(10L, 100L, 50f, 60f, pressure: 1f, source: TouchSource.SdlTouch), "Same-frame re-touch");
        Assert.Equal(1, input.TouchCount, "No duplicate slot on same-frame re-touch");
        t = input.GetTouch(0);
        Assert.Equal((byte)TouchPhase.Began, (byte)t.Phase, "Re-touch starts fresh Began");
        Assert.Near(50f, t.PrevX, 1e-4f, "Re-touch resets PrevX");
        Assert.Near(0f, t.DeltaX, 1e-4f, "Re-touch resets DeltaX");

        // End with cancelled: true -> Cancelled for 1 frame -> removed on next BeginFrame
        Assert.True(input.EndTouch(10L, 100L, 52f, 64f, cancelled: true), "Cancel touch");
        Assert.True(input.TryGetTouch(10L, 100L, out t), "Cancelled touch readable for 1 frame");
        Assert.Equal((byte)TouchPhase.Cancelled, (byte)t.Phase, "Phase is Cancelled");

        input.BeginFrame();
        Assert.Equal(0, input.TouchCount, "Cancelled touch compacted on next BeginFrame");
        Assert.Equal(0, input.ActiveTouchCount, "ActiveTouchCount == 0 after compaction");
        Assert.True(!input.TryGetTouch(10L, 100L, out _), "TryGetTouch returns false after compaction");
        Assert.Equal((byte)0, input.GetTouch(0).Active, "Vacated slot 0 is cleared");
    }

    private static void TestTouchCapacityAndMultiDevice()
    {
        InputState input = default;
        input.BeginFrame();

        // Fill all 32 slots across two distinct devices sharing overlapping FingerIds
        for (int i = 0; i < InputState.MaxTouchPoints; i++)
        {
            long devId = i < 16 ? 1L : 2L;
            long fingerId = i % 16;
            bool ok = input.UpsertTouch(devId, fingerId, i * 10f, i * 20f, 1f, TouchSource.Synthetic);
            Assert.True(ok, $"Insert touch {i} within capacity");
        }

        Assert.Equal(InputState.MaxTouchPoints, input.TouchCount, "TouchCount == 32");
        Assert.Equal(InputState.MaxTouchPoints, input.ActiveTouchCount, "ActiveTouchCount == 32");

        // 33rd new touch must fail gracefully without crashing or corrupting existing entries
        Assert.True(!input.UpsertTouch(3L, 999L, 1f, 2f, 1f, TouchSource.Synthetic), "33rd touch gracefully rejected");
        Assert.Equal(InputState.MaxTouchPoints, input.TouchCount, "TouchCount stays 32 on overflow");

        // Updating an existing touch at full capacity must still succeed
        Assert.True(input.UpsertTouch(2L, 0L, 555f, 666f, 0.5f, TouchSource.Synthetic), "Update existing touch at full capacity");
        Assert.True(input.TryGetTouch(1L, 0L, out TouchPoint dev1Finger0), "Device 1 finger 0 distinct");
        Assert.True(input.TryGetTouch(2L, 0L, out TouchPoint dev2Finger0), "Device 2 finger 0 distinct");
        Assert.Near(0f, dev1Finger0.X, 1e-4f, "Device 1 finger 0 untouched");
        Assert.Near(555f, dev2Finger0.X, 1e-4f, "Device 2 finger 0 updated");

        // Out-of-range GetTouch guards
        Assert.Equal((byte)0, input.GetTouch(-1).Active, "GetTouch(-1) returns default");
        Assert.Equal((byte)0, input.GetTouch(InputState.MaxTouchPoints).Active, "GetTouch(32) returns default");

        // End slot #10, compact on BeginFrame, verify order preserved and freed slot reusable
        Assert.True(input.EndTouch(1L, 10L, 100f, 200f), "End touch (1,10)");
        input.BeginFrame();
        Assert.Equal(31, input.TouchCount, "Compacted to 31 touches");
        Assert.True(!input.TryGetTouch(1L, 10L, out _), "Ended touch removed");
        Assert.Equal(11L, input.GetTouch(10).FingerId, "Order preserved after compaction");
        Assert.Equal((byte)0, input.Touches[31].Active, "Trailing slot 31 zeroed after compaction");

        Assert.True(input.UpsertTouch(3L, 999L, 77f, 88f, 1f, TouchSource.Tuio), "Insert into freed slot succeeds");
        Assert.Equal(32, input.TouchCount, "TouchCount back to 32");
    }

    private static void TestTouchClearBySourceAndFocusLost()
    {
        InputState input = default;
        input.BeginFrame();

        input.UpsertTouch(1L, 1L, 10f, 20f, 1f, TouchSource.SdlTouch);
        input.UpsertTouch(2L, 2L, 30f, 40f, 1f, TouchSource.Tuio);
        input.UpsertTouch(2L, 3L, 50f, 60f, 1f, TouchSource.Tuio);
        input.UpsertTouch(3L, 4L, 70f, 80f, 1f, TouchSource.Synthetic);
        Assert.Equal(4, input.TouchCount, "4 mixed-source touches");

        // ClearTouchesBySource removes ONLY TUIO touches
        InputSystem.ClearTouchesBySource(ref input, TouchSource.Tuio);
        Assert.Equal(2, input.TouchCount, "2 touches remain after clearing Tuio");
        Assert.True(input.TryGetTouch(1L, 1L, out _), "SdlTouch survived");
        Assert.True(input.TryGetTouch(3L, 4L, out _), "Synthetic survived");
        Assert.True(!input.TryGetTouch(2L, 2L, out _), "Tuio finger 2 cleared");
        Assert.True(!input.TryGetTouch(2L, 3L, out _), "Tuio finger 3 cleared");
        Assert.Equal((byte)0, input.Touches[2].Active, "Vacated slot 2 zeroed");
        Assert.Equal((byte)0, input.Touches[3].Active, "Vacated slot 3 zeroed");

        // End one touch, keep one active, then trigger ApplyFocusLost
        input.BeginFrame();
        input.UpsertTouch(3L, 4L, 75f, 85f, 0.9f, TouchSource.Synthetic); // Moved
        input.EndTouch(1L, 1L, 12f, 22f, cancelled: false);               // Already Ended

        InputSystem.ApplyFocusLost(ref input);
        Assert.True(!input.IsWindowFocused && input.WasWindowFocusLost, "Focus lost flag set");
        Assert.Equal(2, input.TouchCount, "Both Ended and Cancelled touches stay readable for 1 frame");
        Assert.Equal(0, input.ActiveTouchCount, "Zero active down touches after focus lost");

        Assert.True(input.TryGetTouch(1L, 1L, out TouchPoint endedTp), "Already-ended touch readable");
        Assert.Equal((byte)TouchPhase.Ended, (byte)endedTp.Phase, "Already-ended touch preserves Ended phase");

        Assert.True(input.TryGetTouch(3L, 4L, out TouchPoint cancelledTp), "Active touch readable as Cancelled");
        Assert.Equal((byte)TouchPhase.Cancelled, (byte)cancelledTp.Phase, "Active touch transitioned to Cancelled");
        Assert.Near(0f, cancelledTp.Pressure, 1e-4f, "Cancelled touch pressure zeroed");

        // Next frame removes both
        input.BeginFrame();
        Assert.Equal(0, input.TouchCount, "All Ended/Cancelled touches compacted on next BeginFrame");

        // ClearTouches clears everything immediately
        input.UpsertTouch(1L, 1L, 10f, 20f, 1f, TouchSource.SdlTouch);
        input.UpsertTouch(2L, 2L, 30f, 40f, 1f, TouchSource.Tuio);
        InputSystem.ClearTouches(ref input);
        Assert.Equal(0, input.TouchCount, "ClearTouches zeroes TouchCount");
        Assert.Equal((byte)0, input.Touches[0].Active, "ClearTouches zeroes slot 0");
        Assert.Equal((byte)0, input.Touches[1].Active, "ClearTouches zeroes slot 1");
    }

    private static void TestTouchSanitizationAndScaling()
    {
        InputState input = default;
        input.BeginFrame();

        // NaN / Inf / out-of-range pressure sanitization on UpsertTouch
        input.UpsertTouch(1L, 1L, float.NaN, float.PositiveInfinity, float.NaN, TouchSource.SdlTouch);
        Assert.True(input.TryGetTouch(1L, 1L, out TouchPoint t), "Sanitized touch exists");
        Assert.Equal(0f, t.X, "NaN X sanitized to 0");
        Assert.Equal(0f, t.Y, "+Inf Y sanitized to 0");
        Assert.Equal(0f, t.Pressure, "NaN pressure sanitized to 0");
        Assert.True(float.IsFinite(t.DeltaX) && float.IsFinite(t.DeltaY), "Deltas are finite");

        input.BeginFrame();
        input.UpsertTouch(1L, 1L, 100f, 200f, 2.5f, TouchSource.SdlTouch);
        Assert.True(input.TryGetTouch(1L, 1L, out t), "Clamped pressure touch exists");
        Assert.Near(1f, t.Pressure, 1e-4f, "Pressure > 1 clamped to 1");

        input.UpsertTouch(1L, 1L, float.NegativeInfinity, 250f, -0.5f, TouchSource.SdlTouch);
        Assert.True(input.TryGetTouch(1L, 1L, out t), "Negative pressure and -Inf X touch exists");
        Assert.Equal(0f, t.X, "-Inf X sanitized to 0");
        Assert.Near(0f, t.Pressure, 1e-4f, "Negative pressure clamped to 0");
        Assert.True(float.IsFinite(t.DeltaX) && float.IsFinite(t.DeltaY), "Deltas remain finite");

        input.EndTouch(1L, 1L, float.NaN, float.PositiveInfinity, cancelled: false);
        Assert.True(input.TryGetTouch(1L, 1L, out t), "EndTouch sanitized");
        Assert.Equal(0f, t.X, "EndTouch NaN X sanitized to 0");
        Assert.Equal(0f, t.Y, "EndTouch +Inf Y sanitized to 0");
        Assert.True(float.IsFinite(t.DeltaX) && float.IsFinite(t.DeltaY), "EndTouch deltas finite");

        // Extreme-finite coordinate subtraction overflow guard (R10): MaxValue - (-MaxValue) must not produce +/-Infinity
        input.BeginFrame();
        Assert.True(input.UpsertTouch(2L, 2L, -float.MaxValue, float.MaxValue, 1f, TouchSource.Synthetic), "Insert extreme-finite touch");
        input.BeginFrame();
        Assert.True(input.UpsertTouch(2L, 2L, float.MaxValue, -float.MaxValue, 1f, TouchSource.Synthetic), "Move extreme-finite touch");
        Assert.True(input.TryGetTouch(2L, 2L, out t), "Extreme-finite moved touch exists");
        Assert.True(float.IsFinite(t.DeltaX) && t.DeltaX == 0f, "UpsertTouch overflowed DeltaX sanitized to 0");
        Assert.True(float.IsFinite(t.DeltaY) && t.DeltaY == 0f, "UpsertTouch overflowed DeltaY sanitized to 0");

        input.BeginFrame();
        Assert.True(input.EndTouch(2L, 2L, -float.MaxValue, float.MaxValue, cancelled: false), "EndTouch extreme-finite touch");
        Assert.True(input.TryGetTouch(2L, 2L, out t), "Extreme-finite ended touch exists");
        Assert.True(float.IsFinite(t.DeltaX) && t.DeltaX == 0f, "EndTouch overflowed DeltaX sanitized to 0");
        Assert.True(float.IsFinite(t.DeltaY) && t.DeltaY == 0f, "EndTouch overflowed DeltaY sanitized to 0");

        // ScaleNormalizedToPixel tests
        PlatformSystem.ScaleNormalizedToPixel(0f, 0f, 1920, 1080, out float px, out float py);
        Assert.Near(0f, px, 1e-4f, "Origin X");
        Assert.Near(0f, py, 1e-4f, "Origin Y");

        PlatformSystem.ScaleNormalizedToPixel(0.5f, 0.25f, 3840, 2160, out px, out py);
        Assert.Near(1920f, px, 1e-3f, "HiDPI center X");
        Assert.Near(540f, py, 1e-3f, "HiDPI quarter Y");

        PlatformSystem.ScaleNormalizedToPixel(1f, 1f, 1920, 1080, out px, out py);
        Assert.Near(1920f, px, 1e-3f, "Max X");
        Assert.Near(1080f, py, 1e-3f, "Max Y");

        PlatformSystem.ScaleNormalizedToPixel(-0.25f, 1.75f, 1920, 1080, out px, out py);
        Assert.Near(0f, px, 1e-4f, "Negative normalized clamped to 0");
        Assert.Near(1080f, py, 1e-3f, "Normalized > 1 clamped to pixelH");

        PlatformSystem.ScaleNormalizedToPixel(float.NaN, float.PositiveInfinity, 1920, 1080, out px, out py);
        Assert.Equal(0f, px, "NaN nx -> 0");
        Assert.Equal(0f, py, "+Inf ny -> 0");

        PlatformSystem.ScaleNormalizedToPixel(float.NegativeInfinity, float.NaN, 1920, 1080, out px, out py);
        Assert.Equal(0f, px, "-Inf nx -> 0");
        Assert.Equal(0f, py, "NaN ny -> 0");

        PlatformSystem.ScaleNormalizedToPixel(0.5f, 0.5f, 0, -1080, out px, out py);
        Assert.Equal(0f, px, "Zero pixelW -> 0");
        Assert.Equal(0f, py, "Negative pixelH -> 0");
    }

    private static void TestTouchUnmanagedAndZeroGc()
    {
        // Unmanaged blittability verification (required for 2-thread Logic/Render pipeline copies)
        Assert.True(!RuntimeHelpers.IsReferenceOrContainsReferences<TouchPoint>(), "TouchPoint is unmanaged");
        Assert.True(!RuntimeHelpers.IsReferenceOrContainsReferences<TouchPointBuffer>(), "TouchPointBuffer is unmanaged");
        Assert.True(!RuntimeHelpers.IsReferenceOrContainsReferences<InputState>(), "InputState is unmanaged");
        Assert.True(!RuntimeHelpers.IsReferenceOrContainsReferences<DisplayInfo>(), "DisplayInfo is unmanaged");
        Assert.True(sizeof(TouchPoint) > 0, "sizeof(TouchPoint) valid");
        Assert.True(sizeof(InputState) > sizeof(TouchPoint) * InputState.MaxTouchPoints, "sizeof(InputState) embeds inline touch buffer");
        Assert.True(sizeof(DisplayInfo) > 0, "sizeof(DisplayInfo) valid");

        // Value-copy isolation (simulating PipelineFrameInput snapshot copy across threads)
        InputState mainInput = default;
        mainInput.BeginFrame();
        mainInput.UpsertTouch(1L, 7L, 320f, 180f, 0.85f, TouchSource.SdlTouch);
        InputState logicSnapshot = mainInput;

        mainInput.BeginFrame();
        mainInput.EndTouch(1L, 7L, 400f, 200f);

        Assert.True(logicSnapshot.TryGetTouch(1L, 7L, out TouchPoint snapTp), "Copied snapshot retains original touch");
        Assert.Equal((byte)TouchPhase.Began, (byte)snapTp.Phase, "Snapshot phase unaffected by main thread mutation");
        Assert.Near(320f, snapTp.X, 1e-4f, "Snapshot X unaffected by main thread mutation");

        // Zero-GC hot loop across 1000 frames
        InputState loopInput = default;
        // Warmup once
        loopInput.BeginFrame();
        loopInput.UpsertTouch(1L, 1L, 100f, 200f, 1f, TouchSource.SdlTouch);
        loopInput.EndTouch(1L, 1L, 110f, 210f);
        loopInput.BeginFrame();

        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        float checksum = 0f;
        for (int frame = 0; frame < 1000; frame++)
        {
            loopInput.BeginFrame();
            PlatformSystem.ScaleNormalizedToPixel((frame & 63) / 63f, 0.5f, 1920, 1080, out float tx, out float ty);
            loopInput.UpsertTouch(1L, 1L, tx, ty, 0.9f, TouchSource.SdlTouch);
            loopInput.UpsertTouch(2L, 2L, tx * 0.5f, ty, 1f, TouchSource.Tuio);

            if ((frame & 7) == 0)
            {
                loopInput.EndTouch(1L, 1L, tx, ty);
            }

            if ((frame & 15) == 0)
            {
                loopInput.ClearTouchesBySource(TouchSource.Tuio);
            }

            if ((frame & 31) == 0)
            {
                InputSystem.ApplyFocusLost(ref loopInput);
            }

            int count = loopInput.TouchCount;
            checksum += loopInput.ActiveTouchCount;
            for (int i = 0; i < count; i++)
            {
                TouchPoint p = loopInput.GetTouch(i);
                checksum += p.X + p.DeltaX;
            }

            if (loopInput.TryGetTouch(1L, 1L, out TouchPoint found))
            {
                checksum += found.Y;
            }
        }

        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, gcAfter - gcBefore, "Multi-touch hot loop allocates 0 GC bytes");
        Assert.True(checksum > 0f, "Hot loop accumulated non-zero touch values");
    }

    private static void TestDisplaySelectionAndPositioning()
    {
        Span<DisplayInfo> displays = stackalloc DisplayInfo[3];
        displays[0] = new DisplayInfo
        {
            DisplayId = 10u,
            BoundsX = 0,
            BoundsY = 0,
            BoundsWidth = 2560,
            BoundsHeight = 1440,
            UsableX = 0,
            UsableY = 0,
            UsableWidth = 2560,
            UsableHeight = 1400,
            ContentScale = 1.5f,
            IsPrimary = 1,
            Name = FixedString64.From("Primary Monitor"),
        };
        displays[1] = new DisplayInfo
        {
            DisplayId = 20u,
            BoundsX = 2560,
            BoundsY = 0,
            BoundsWidth = 1920,
            BoundsHeight = 1080,
            UsableX = 2560,
            UsableY = 0,
            UsableWidth = 1920,
            UsableHeight = 1080,
            ContentScale = 1f,
            IsPrimary = 0,
            Name = FixedString64.From("Wall Projector 1"),
        };
        displays[2] = new DisplayInfo
        {
            DisplayId = 30u,
            BoundsX = -1920,
            BoundsY = 100,
            BoundsWidth = 1920,
            BoundsHeight = 1080,
            UsableX = 0,
            UsableY = 0,
            UsableWidth = 0,
            UsableHeight = 0,
            ContentScale = 1f,
            IsPrimary = 0,
            Name = FixedString64.From("Left Floor Projector"),
        };

        // Empty display list
        Assert.True(!PlatformSystem.TryResolveDisplayIndex(ReadOnlySpan<DisplayInfo>.Empty, 0, out int resolved), "Empty display span returns false");
        Assert.Equal(-1, resolved, "Empty display span resolves to -1");

        // Default (< 0) resolves to primary display
        Assert.True(PlatformSystem.TryResolveDisplayIndex(displays, -1, out resolved), "Default display resolves");
        Assert.Equal(0, resolved, "Default display resolves to primary index 0");

        // Explicit projector targeting
        Assert.True(PlatformSystem.TryResolveDisplayIndex(displays, 1, out resolved), "Display 1 resolves");
        Assert.Equal(1, resolved, "Display 1 index");
        Assert.True(PlatformSystem.TryResolveDisplayIndex(displays, 2, out resolved), "Display 2 resolves");
        Assert.Equal(2, resolved, "Display 2 index");

        // Out-of-range falls back cleanly to primary display
        Assert.True(!PlatformSystem.TryResolveDisplayIndex(displays, 3, out resolved), "Out-of-range returns false");
        Assert.Equal(0, resolved, "Out-of-range falls back to primary index 0");

        // Non-zero primary index fallback check
        displays[0].IsPrimary = 0;
        displays[1].IsPrimary = 1;
        Assert.True(PlatformSystem.TryResolveDisplayIndex(displays, -1, out resolved), "Default picks non-zero primary");
        Assert.Equal(1, resolved, "Primary at index 1 selected");
        Assert.True(!PlatformSystem.TryResolveDisplayIndex(displays, 99, out resolved), "Out-of-range returns false with non-zero primary");
        Assert.Equal(1, resolved, "Out-of-range falls back to primary at index 1");

        // FindDisplayIndexById
        Assert.Equal(0, PlatformSystem.FindDisplayIndexById(displays, 10u), "Find ID 10");
        Assert.Equal(1, PlatformSystem.FindDisplayIndexById(displays, 20u), "Find ID 20");
        Assert.Equal(2, PlatformSystem.FindDisplayIndexById(displays, 30u), "Find ID 30");
        Assert.Equal(-1, PlatformSystem.FindDisplayIndexById(displays, 0u), "Find ID 0 -> -1");
        Assert.Equal(-1, PlatformSystem.FindDisplayIndexById(displays, 999u), "Find unknown ID -> -1");

        // Positioning: BorderlessFullscreen uses display bounds origin
        PlatformSystem.ComputeWindowPositionForDisplay(in displays[1], 1280, 720, WindowMode.BorderlessFullscreen, out int wx, out int wy);
        Assert.Equal(2560, wx, "Projector fullscreen X");
        Assert.Equal(0, wy, "Projector fullscreen Y");

        PlatformSystem.ComputeWindowPositionForDisplay(in displays[2], 1280, 720, WindowMode.BorderlessFullscreen, out wx, out wy);
        Assert.Equal(-1920, wx, "Left negative-coord fullscreen X");
        Assert.Equal(100, wy, "Left display fullscreen Y");

        // Positioning: Windowed centers inside usable bounds
        PlatformSystem.ComputeWindowPositionForDisplay(in displays[0], 1280, 720, WindowMode.Windowed, out wx, out wy);
        Assert.Equal(640, wx, "Primary windowed centered X");
        Assert.Equal(340, wy, "Primary windowed centered Y inside 1400 usable height");

        PlatformSystem.ComputeWindowPositionForDisplay(in displays[1], 1280, 720, WindowMode.Windowed, out wx, out wy);
        Assert.Equal(2560 + 320, wx, "Projector windowed centered X");
        Assert.Equal(180, wy, "Projector windowed centered Y");

        // Positioning: Windowed when UsableWidth/Height == 0 falls back to Bounds
        PlatformSystem.ComputeWindowPositionForDisplay(in displays[2], 1280, 720, WindowMode.Windowed, out wx, out wy);
        Assert.Equal(-1920 + 320, wx, "Fallback-to-bounds windowed X on negative display");
        Assert.Equal(100 + 180, wy, "Fallback-to-bounds windowed Y");

        // Positioning: Oversized window clamps to top-left without clipping above display top
        PlatformSystem.ComputeWindowPositionForDisplay(in displays[1], 3840, 2160, WindowMode.Windowed, out wx, out wy);
        Assert.Equal(2560, wx, "Oversized window X clamped to display origin");
        Assert.Equal(0, wy, "Oversized window Y clamped to display origin");

        // Fullscreen staging rect (R7): moving a 4K window (3840x2160) onto smaller negative-origin displays (left & top)
        // must clamp size and position so the window center lies strictly inside the target display bounds.
        DisplayInfo smallerLeft = new DisplayInfo
        {
            DisplayId = 40u,
            BoundsX = -1280,
            BoundsY = 0,
            BoundsWidth = 1280,
            BoundsHeight = 720,
            UsableX = -1280,
            UsableY = 0,
            UsableWidth = 1280,
            UsableHeight = 720,
            ContentScale = 1f,
            IsPrimary = 0,
        };
        PlatformSystem.ComputeFullscreenStagingRectForDisplay(in smallerLeft, 3840, 2160, out int sx, out int sy, out int sw, out int sh);
        Assert.True(sw <= smallerLeft.BoundsWidth && sh <= smallerLeft.BoundsHeight, "Left staging size fits within smaller display");
        int leftCenterX = sx + (sw / 2);
        int leftCenterY = sy + (sh / 2);
        Assert.True(
            leftCenterX > smallerLeft.BoundsX && leftCenterX < smallerLeft.BoundsX + smallerLeft.BoundsWidth &&
            leftCenterY > smallerLeft.BoundsY && leftCenterY < smallerLeft.BoundsY + smallerLeft.BoundsHeight,
            $"Left negative-origin staging center ({leftCenterX},{leftCenterY}) strictly inside target display");

        DisplayInfo smallerTop = new DisplayInfo
        {
            DisplayId = 41u,
            BoundsX = 0,
            BoundsY = -720,
            BoundsWidth = 1280,
            BoundsHeight = 720,
            UsableX = 0,
            UsableY = -720,
            UsableWidth = 1280,
            UsableHeight = 720,
            ContentScale = 1f,
            IsPrimary = 0,
        };
        PlatformSystem.ComputeFullscreenStagingRectForDisplay(in smallerTop, 3840, 2160, out sx, out sy, out sw, out sh);
        Assert.True(sw <= smallerTop.BoundsWidth && sh <= smallerTop.BoundsHeight, "Top staging size fits within smaller display");
        int topCenterX = sx + (sw / 2);
        int topCenterY = sy + (sh / 2);
        Assert.True(
            topCenterX > smallerTop.BoundsX && topCenterX < smallerTop.BoundsX + smallerTop.BoundsWidth &&
            topCenterY > smallerTop.BoundsY && topCenterY < smallerTop.BoundsY + smallerTop.BoundsHeight,
            $"Top negative-origin staging center ({topCenterX},{topCenterY}) strictly inside target display");

        // Smaller window moving onto larger display preserves size and centers strictly inside target
        PlatformSystem.ComputeFullscreenStagingRectForDisplay(in displays[0], 1280, 720, out sx, out sy, out sw, out sh);
        Assert.Equal(1280, sw, "Smaller window width preserved on larger display");
        Assert.Equal(720, sh, "Smaller window height preserved on larger display");
        Assert.Equal(640, sx, "Smaller window centered X on larger display");
        Assert.Equal(360, sy, "Smaller window centered Y on larger display");

        // Headless-safe null-window guards + 0 GC verification
        PlatformWindow emptyWin = default;
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        int idxAcc = 0;
        for (int i = 0; i < 200; i++)
        {
            PlatformSystem.TryResolveDisplayIndex(displays, i & 3, out int r);
            int byId = PlatformSystem.FindDisplayIndexById(displays, 20u);
            PlatformSystem.ComputeWindowPositionForDisplay(in displays[1], 1280, 720, WindowMode.Windowed, out int px, out int py);
            PlatformSystem.ComputeFullscreenStagingRectForDisplay(in smallerLeft, 3840, 2160, out int stx, out int sty, out int stw, out int sth);
            int curIdx = PlatformSystem.GetCurrentDisplayIndex(in emptyWin);
            bool moved = PlatformSystem.MoveToDisplay(ref emptyWin, 0, log: null);
            Assert.Equal(-1, curIdx, "Null window current display index is -1");
            Assert.True(!moved, "Null window MoveToDisplay returns false");
            idxAcc += r + byId + px + py + stx + sty + stw + sth;
        }

        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, gcAfter - gcBefore, "Display selection, positioning & null-window guards allocate 0 GC bytes");
        Assert.True(idxAcc != 0, "Display helper loop executed");
    }

    private static void TestSdlDisplayEnumerationAndMove()
    {
        NativeMemoryTracker.ResetStatsForTest();
        PlatformWindow win = PlatformSystem.InitWindow(
            title: "BringEngine Display Test",
            width: 640,
            height: 480,
            hidden: true,
            mode: WindowMode.Windowed,
            log: null,
            displayIndex: -1);

        try
        {
            int count = PlatformSystem.GetDisplayCount();
            Assert.True(count >= 0, $"GetDisplayCount returned non-negative ({count})");

            Span<DisplayInfo> displays = stackalloc DisplayInfo[8];
            int warmupCount = PlatformSystem.GetDisplays(displays);
            Assert.True(warmupCount >= 0 && warmupCount <= displays.Length, $"GetDisplays warmup count valid ({warmupCount})");
            _ = PlatformSystem.GetCurrentDisplayIndex(in win);

            // Warmed zero-GC loop exercising SdlGetDisplaysRaw, SdlGetDisplayNameRaw, GetDisplays, GetDisplayCount
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            int written = 0;
            int totalSeen = 0;
            for (int iter = 0; iter < 50; iter++)
            {
                int c = PlatformSystem.GetDisplayCount();
                written = PlatformSystem.GetDisplays(displays);
                int cur = PlatformSystem.GetCurrentDisplayIndex(in win);
                totalSeen += c + written + (cur + 2);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "SDL GetDisplayCount/GetDisplays/GetCurrentDisplayIndex allocates 0 GC bytes");
            Assert.True(totalSeen >= 0, "SDL display loop executed");

            for (int i = 0; i < written; i++)
            {
                Assert.True(displays[i].DisplayId != 0u, $"Display[{i}] has non-zero DisplayId");
                Assert.True(float.IsFinite(displays[i].ContentScale) && displays[i].ContentScale > 0f, $"Display[{i}] ContentScale sanitized positive finite");
                Assert.True(displays[i].BoundsWidth > 0 && displays[i].BoundsHeight > 0, $"Display[{i}] Bounds dimensions positive");
            }

            int currentIdx = PlatformSystem.GetCurrentDisplayIndex(in win);
            Assert.True(currentIdx >= -1 && (count == 0 || currentIdx < count), $"GetCurrentDisplayIndex in valid range ({currentIdx}, count={count})");

            // Out-of-range MoveToDisplay returns false cleanly
            Assert.True(!PlatformSystem.MoveToDisplay(ref win, -1, log: null), "MoveToDisplay(-1) returns false");
            Assert.True(!PlatformSystem.MoveToDisplay(ref win, count + 5, log: null), "MoveToDisplay(out-of-range) returns false");

            // In-range MoveToDisplay(0) succeeds when at least one display is reported
            if (count > 0)
            {
                bool moved = PlatformSystem.MoveToDisplay(ref win, 0, log: null);
                Assert.True(moved, "MoveToDisplay(0) succeeds on connected display 0");
                Assert.Equal(0, win.DisplayIndex, "Window DisplayIndex updated to 0");
            }
        }
        finally
        {
            PlatformSystem.Shutdown(ref win);
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after SDL display enumeration test");
    }
}
