using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Simulation.Input;

namespace BringEngine.Simulation.Deterministic;

/// <summary>
/// Zero-GC unmanaged input edge, delta, UTF-8 text, and window-focus latch for fixed-timestep loops.
/// Preserves transient button presses/releases, mouse deltas/wheel, gamepad edges, UTF-8 text runes,
/// and window focus transitions across 0-tick render frames and prevents double-consumption on multi-tick frames.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TickInputLatch
{
    public fixed ulong KeysPressed[8];
    public fixed ulong KeysReleased[8];
    public fixed ulong PrevTickKeysDown[8];

    public uint MousePressed;
    public uint MouseReleased;
    public uint PrevTickMouseDown;

    public fixed uint PadPressed[InputState.MaxGamepads];
    public fixed uint PadReleased[InputState.MaxGamepads];
    public fixed uint PrevTickPadDown[InputState.MaxGamepads];

    public float MouseDeltaX;
    public float MouseDeltaY;
    public float MouseWheelY;

    public fixed byte TextInputUtf8[InputState.MaxTextInputBytes];
    public byte TextInputLength;

    public byte FocusLost;
    public byte FocusGained;
    public byte PrevTickWindowUnfocused;
    public byte ImeSuppressEditingKeys;
}

/// <summary>
/// Zero-OOP, zero-GC fixed-tick input latching system.
/// Usage: call LatchFrame once per render/logic frame with the platform InputState,
/// then call ConsumeTick inside each fixed-timestep iteration (0..N times that frame).
/// </summary>
public static unsafe class TickInputLatchSystem
{
    /// <summary>
    /// Resets all latched edges, deltas, text, and previous-tick tracking to default.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Reset(ref TickInputLatch latch) => latch = default;

    /// <summary>
    /// Resets latched edges and synchronizes baseline held/focus states from an initial InputState snapshot.
    /// </summary>
    public static void ResetFrom(ref TickInputLatch latch, in InputState initial)
    {
        latch = default;
        for (int w = 0; w < 8; w++)
        {
            latch.PrevTickKeysDown[w] = initial.KeysDown[w];
        }

        latch.PrevTickMouseDown = initial.MouseButtonsDown;
        latch.PrevTickPadDown[0] = initial.Gamepad0.ButtonsDown;
        latch.PrevTickPadDown[1] = initial.Gamepad1.ButtonsDown;
        latch.PrevTickPadDown[2] = initial.Gamepad2.ButtonsDown;
        latch.PrevTickPadDown[3] = initial.Gamepad3.ButtonsDown;
        latch.PrevTickWindowUnfocused = initial.WindowUnfocused;
    }

    /// <summary>
    /// Accumulates per-frame keyboard, mouse, 4-gamepad button edges, mouse deltas/wheel,
    /// UTF-8 text input (rune-boundary safe on truncation), and window focus transitions.
    /// Must be called once per frame before stepping SimClockSystem.ConsumeTicks.
    /// </summary>
    public static void LatchFrame(ref TickInputLatch latch, in InputState src)
    {
        for (int w = 0; w < 8; w++)
        {
            ulong down = src.KeysDown[w];
            ulong prev = src.KeysPrev[w];
            latch.KeysPressed[w] |= down & ~prev;
            latch.KeysReleased[w] |= ~down & prev;
        }

        latch.MousePressed |= src.MouseButtonsDown & ~src.MouseButtonsPrev;
        latch.MouseReleased |= ~src.MouseButtonsDown & src.MouseButtonsPrev;

        for (int g = 0; g < InputState.MaxGamepads; g++)
        {
            GamepadState gp = src.GetGamepad(g);
            latch.PadPressed[g] |= gp.ButtonsDown & ~gp.ButtonsPrev;
            latch.PadReleased[g] |= ~gp.ButtonsDown & gp.ButtonsPrev;
        }

        if (float.IsFinite(src.MouseDeltaX))
        {
            latch.MouseDeltaX += src.MouseDeltaX;
        }

        if (float.IsFinite(src.MouseDeltaY))
        {
            latch.MouseDeltaY += src.MouseDeltaY;
        }

        if (float.IsFinite(src.MouseWheelY))
        {
            latch.MouseWheelY += src.MouseWheelY;
        }

        int srcLen = src.TextInputLength;
        if (srcLen > InputState.MaxTextInputBytes)
        {
            srcLen = InputState.MaxTextInputBytes;
        }

        if (srcLen > 0)
        {
            int startLen = latch.TextInputLength;
            if (startLen > InputState.MaxTextInputBytes)
            {
                startLen = InputState.MaxTextInputBytes;
            }

            int avail = InputState.MaxTextInputBytes - startLen;
            if (avail > 0)
            {
                bool truncated = srcLen > avail;
                int copy = truncated ? avail : srcLen;
                for (int i = 0; i < copy; i++)
                {
                    latch.TextInputUtf8[startLen + i] = src.TextInputUtf8[i];
                }

                int newLen = startLen + copy;
                if (truncated)
                {
                    fixed (byte* buf = latch.TextInputUtf8)
                    {
                        newLen = TrimToUtf8RuneBoundary(buf, startLen, newLen);
                    }
                }
                latch.TextInputLength = (byte)newLen;
            }
        }

        if (src.WasWindowFocusLost)
        {
            latch.FocusLost = 1;
        }

        if (src.WasWindowFocusGained)
        {
            latch.FocusGained = 1;
        }

        if (src.SuppressEditingKeysForIme)
        {
            latch.ImeSuppressEditingKeys = 1;
        }
    }

    /// <summary>
    /// Produces the deterministic InputState for one fixed simulation tick, draining latched deltas/text
    /// once and preserving simultaneous press+release or focus-lost+gained pairs across consecutive ticks.
    /// </summary>
    public static InputState ConsumeTick(ref TickInputLatch latch, in InputState src)
    {
        InputState tick = src;

        for (int w = 0; w < 8; w++)
        {
            ulong pressed = latch.KeysPressed[w];
            ulong released = latch.KeysReleased[w] & ~pressed;
            ulong down = (tick.KeysDown[w] | pressed) & ~released;
            ulong prev = (latch.PrevTickKeysDown[w] & ~pressed) | released;
            tick.KeysDown[w] = down;
            tick.KeysPrev[w] = prev;
            latch.PrevTickKeysDown[w] = down;
            latch.KeysPressed[w] = 0;
            // If both pressed and released happened before this tick and key is now up, defer release to next tick
            latch.KeysReleased[w] = (latch.KeysReleased[w] & pressed) & ~src.KeysDown[w];
        }

        uint mPressed = latch.MousePressed;
        uint mReleased = latch.MouseReleased & ~mPressed;
        uint mDown = (tick.MouseButtonsDown | mPressed) & ~mReleased;
        uint mPrev = (latch.PrevTickMouseDown & ~mPressed) | mReleased;
        tick.MouseButtonsDown = mDown;
        tick.MouseButtonsPrev = mPrev;
        latch.PrevTickMouseDown = mDown;
        latch.MousePressed = 0;
        latch.MouseReleased = (latch.MouseReleased & mPressed) & ~src.MouseButtonsDown;

        ConsumePadLatch(ref tick.Gamepad0, src.Gamepad0.ButtonsDown, ref latch.PadPressed[0], ref latch.PadReleased[0], ref latch.PrevTickPadDown[0]);
        ConsumePadLatch(ref tick.Gamepad1, src.Gamepad1.ButtonsDown, ref latch.PadPressed[1], ref latch.PadReleased[1], ref latch.PrevTickPadDown[1]);
        ConsumePadLatch(ref tick.Gamepad2, src.Gamepad2.ButtonsDown, ref latch.PadPressed[2], ref latch.PadReleased[2], ref latch.PrevTickPadDown[2]);
        ConsumePadLatch(ref tick.Gamepad3, src.Gamepad3.ButtonsDown, ref latch.PadPressed[3], ref latch.PadReleased[3], ref latch.PrevTickPadDown[3]);

        tick.MouseDeltaX = latch.MouseDeltaX;
        tick.MouseDeltaY = latch.MouseDeltaY;
        tick.MouseWheelY = latch.MouseWheelY;
        latch.MouseDeltaX = 0f;
        latch.MouseDeltaY = 0f;
        latch.MouseWheelY = 0f;

        byte textLen = latch.TextInputLength;
        if (textLen > InputState.MaxTextInputBytes)
        {
            textLen = InputState.MaxTextInputBytes;
        }

        tick.TextInputLength = textLen;
        for (int i = 0; i < textLen; i++)
        {
            tick.TextInputUtf8[i] = latch.TextInputUtf8[i];
        }

        latch.TextInputLength = 0;

        if (latch.PrevTickWindowUnfocused == 0 && latch.FocusLost != 0)
        {
            tick.WindowUnfocused = 1;
            tick.WindowUnfocusedPrev = 0;
            latch.FocusLost = 0;
        }
        else if (latch.PrevTickWindowUnfocused != 0 && latch.FocusGained != 0)
        {
            tick.WindowUnfocused = 0;
            tick.WindowUnfocusedPrev = 1;
            latch.FocusGained = 0;
        }
        else if (latch.FocusLost != 0)
        {
            tick.WindowUnfocused = 1;
            tick.WindowUnfocusedPrev = 0;
            latch.FocusLost = 0;
        }
        else if (latch.FocusGained != 0)
        {
            tick.WindowUnfocused = 0;
            tick.WindowUnfocusedPrev = 1;
            latch.FocusGained = 0;
        }
        else
        {
            tick.WindowUnfocused = src.WindowUnfocused;
            tick.WindowUnfocusedPrev = latch.PrevTickWindowUnfocused;
        }
        latch.PrevTickWindowUnfocused = tick.WindowUnfocused;

        if (latch.ImeSuppressEditingKeys != 0)
        {
            tick.ImeComposingPrev = 1;
            latch.ImeSuppressEditingKeys = 0;
        }

        return tick;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConsumePadLatch(
        ref GamepadState pad,
        uint srcDown,
        ref uint pressedLatch,
        ref uint releasedLatch,
        ref uint prevDown)
    {
        uint pressed = pressedLatch;
        uint released = releasedLatch & ~pressed;
        uint down = (pad.ButtonsDown | pressed) & ~released;
        uint prev = (prevDown & ~pressed) | released;
        pad.ButtonsDown = down;
        pad.ButtonsPrev = prev;
        prevDown = down;
        pressedLatch = 0;
        releasedLatch = (releasedLatch & pressed) & ~srcDown;
    }

    private static int TrimToUtf8RuneBoundary(byte* buf, int start, int end)
    {
        if (end <= start)
        {
            return start;
        }

        int minSearch = end - 4;
        if (minSearch < start)
        {
            minSearch = start;
        }

        int idx = end - 1;
        while (idx >= minSearch && (buf[idx] & 0xC0) == 0x80)
        {
            idx--;
        }

        if (idx < minSearch)
        {
            return minSearch;
        }

        byte lead = buf[idx];
        int expected;
        if ((lead & 0x80) == 0)
        {
            expected = 1;
        }
        else if ((lead & 0xE0) == 0xC0)
        {
            expected = 2;
        }
        else if ((lead & 0xF0) == 0xE0)
        {
            expected = 3;
        }
        else if ((lead & 0xF8) == 0xF0)
        {
            expected = 4;
        }
        else
        {
            return idx;
        }

        int actual = end - idx;
        if (actual < expected)
        {
            return idx;
        }

        if (actual > expected)
        {
            return idx + expected;
        }

        return end;
    }
}
