using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Logging;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Input;
using SDL3;

namespace BringEngine.Rendering.Platform;

public enum WindowMode : byte
{
    /// <summary>Default for all Bring Engine games: borderless fullscreen window at native desktop resolution.</summary>
    BorderlessFullscreen = 0,
    Windowed = 1,
}

/// <summary>
/// Unmanaged snapshot of a connected OS display / monitor / projector (0 GC, zero pointers).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DisplayInfo
{
    public uint DisplayId;
    public int BoundsX;
    public int BoundsY;
    public int BoundsWidth;
    public int BoundsHeight;
    public int UsableX;
    public int UsableY;
    public int UsableWidth;
    public int UsableHeight;
    public float ContentScale;
    public byte IsPrimary;
    public FixedString64 Name;
}

/// <summary>
/// Unmanaged SDL3 window, gamepad handles & timing state. Only initialized in non-headless mode.
/// MUST be owned and polled on the Main Thread (SDL3 platform requirement).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct PlatformWindow
{
    public nint Window;
    public int Width;
    public int Height;
    public int LogicalWidth;
    public int LogicalHeight;
    public int PixelWidth;
    public int PixelHeight;
    public int WindowedWidth;
    public int WindowedHeight;
    public int DisplayIndex;
    public ulong LastTicksNs;
    public fixed long GamepadHandles[InputState.MaxGamepads];
    public fixed uint GamepadIds[InputState.MaxGamepads];
    public WindowMode Mode;
    public byte Initialized;
    public byte GamepadSubsystemActive;
    public byte Closed;
    public byte Resized;
    public byte Focused;
    public byte Minimized;
    public byte MouseLocked;
    public byte CursorHidden;
    public byte TextInputActive;
}

public static unsafe partial class PlatformSystem
{
    [LibraryImport("SDL3", EntryPoint = "SDL_GetDisplays")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial uint* SdlGetDisplaysRaw(out int count);

    [LibraryImport("SDL3", EntryPoint = "SDL_GetDisplayName")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial byte* SdlGetDisplayNameRaw(uint displayId);

    /// <summary>
    /// Creates an SDL3 window (with Gamepad subsystem initialized for Xbox / PlayStation / Steam Deck / Steam Input).
    /// All Bring Engine games default to BorderlessFullscreen (desktop borderless full window).
    /// Hidden windows (used by --verify-render and GPU unit tests) stay at exact (width, height) in Windowed mode.
    /// Pass <paramref name="displayIndex"/> >= 0 to target a specific connected display/projector (falls back to
    /// primary display with a warning if out of range).
    /// </summary>
    public static PlatformWindow InitWindow(
        string title,
        int width = 1280,
        int height = 720,
        bool hidden = false,
        WindowMode mode = WindowMode.BorderlessFullscreen,
        LogState* log = null,
        int displayIndex = -1)
    {
        byte gamepadReady = 1;
        SDL.InitFlags initFlags = SDL.InitFlags.Video | SDL.InitFlags.Events | SDL.InitFlags.Gamepad;
        if (!SDL.InitSubSystem(initFlags))
        {
            // Graceful fallback for restricted headless containers without gamepad support
            gamepadReady = 0;
            initFlags = SDL.InitFlags.Video | SDL.InitFlags.Events;
            if (log != null)
            {
                LogSystem.Warn(log, $"SDL_InitSubSystem with Gamepad failed ({SDL.GetError()}); retrying without Gamepad subsystem");
            }

            if (!SDL.InitSubSystem(initFlags))
            {
                string err = SDL.GetError();
                if (log != null)
                {
                    LogSystem.Error(log, $"SDL_InitSubSystem failed: {err}");
                }

                throw new InvalidOperationException($"SDL_InitSubSystem failed: {err}");
            }
        }

        WindowMode effectiveMode = hidden ? WindowMode.Windowed : mode;

        SDL.WindowFlags flags = SDL.WindowFlags.HighPixelDensity;
        if (hidden)
        {
            flags |= SDL.WindowFlags.Hidden;
        }
        else if (effectiveMode == WindowMode.BorderlessFullscreen)
        {
            // SDL3 native borderless desktop fullscreen: Fullscreen with NULL fullscreen mode + Borderless
            flags |= SDL.WindowFlags.Fullscreen | SDL.WindowFlags.Borderless;
        }
        else
        {
            flags |= SDL.WindowFlags.Resizable;
        }

        bool hasTargetDisplay = false;
        DisplayInfo targetDisplay = default;
        int targetX = 0;
        int targetY = 0;

        if (!hidden && displayIndex >= 0)
        {
            if (TryGetDisplayByIndex(displayIndex, out targetDisplay, out int totalDisplays))
            {
                hasTargetDisplay = true;
                ComputeWindowPositionForDisplay(in targetDisplay, width, height, effectiveMode, out targetX, out targetY);
                if (targetDisplay.BoundsWidth <= 0 || targetDisplay.BoundsHeight <= 0)
                {
                    int centeredPos = unchecked((int)SDL.WindowPosCenteredDisplay(unchecked((int)targetDisplay.DisplayId)));
                    targetX = centeredPos;
                    targetY = centeredPos;
                }
            }
            else if (log != null)
            {
                LogSystem.Warn(log, $"Requested displayIndex={displayIndex} is out of range (connected displays={totalDisplays}); falling back to primary display");
            }
        }

        nint win = nint.Zero;
        if (hasTargetDisplay)
        {
            uint props = SDL.CreateProperties();
            if (props != 0)
            {
                try
                {
                    SDL.SetStringProperty(props, SDL.Props.WindowCreateTitleString, title);
                    SDL.SetNumberProperty(props, SDL.Props.WindowCreateXNumber, targetX);
                    SDL.SetNumberProperty(props, SDL.Props.WindowCreateYNumber, targetY);
                    if (effectiveMode == WindowMode.BorderlessFullscreen
                        && targetDisplay.BoundsWidth > 0
                        && targetDisplay.BoundsHeight > 0)
                    {
                        SDL.SetNumberProperty(props, SDL.Props.WindowCreateWidthNumber, targetDisplay.BoundsWidth);
                        SDL.SetNumberProperty(props, SDL.Props.WindowCreateHeightNumber, targetDisplay.BoundsHeight);
                    }
                    else
                    {
                        SDL.SetNumberProperty(props, SDL.Props.WindowCreateWidthNumber, width);
                        SDL.SetNumberProperty(props, SDL.Props.WindowCreateHeightNumber, height);
                    }

                    SDL.SetNumberProperty(props, SDL.Props.WindowCreateFlagsNumber, unchecked((long)(ulong)flags));
                    win = SDL.CreateWindowWithProperties(props);
                }
                finally
                {
                    SDL.DestroyProperties(props);
                }
            }
            else
            {
                win = SDL.CreateWindow(title, width, height, flags);
                if (win != nint.Zero)
                {
                    SDL.SetWindowPosition(win, targetX, targetY);
                }
            }
        }
        else
        {
            win = SDL.CreateWindow(title, width, height, flags);
        }

        if (win == nint.Zero)
        {
            string err = SDL.GetError();
            if (log != null)
            {
                LogSystem.Error(log, $"SDL_CreateWindow('{title}', {width}x{height}) failed: {err}");
            }

            SDL.QuitSubSystem(initFlags);
            throw new InvalidOperationException($"SDL_CreateWindow failed: {err}");
        }

        if (!hidden && effectiveMode == WindowMode.BorderlessFullscreen)
        {
            if (hasTargetDisplay && SDL.GetDisplayForWindow(win) != targetDisplay.DisplayId)
            {
                SDL.SetWindowFullscreen(win, false);
                SDL.SyncWindow(win);

                int stageX = targetX;
                int stageY = targetY;
                if (targetDisplay.BoundsWidth > 0 && targetDisplay.BoundsHeight > 0)
                {
                    SDL.GetWindowSize(win, out int curW, out int curH);
                    ComputeFullscreenStagingRectForDisplay(
                        in targetDisplay,
                        curW > 0 ? curW : width,
                        curH > 0 ? curH : height,
                        out stageX,
                        out stageY,
                        out int stageW,
                        out int stageH);
                    SDL.SetWindowSize(win, stageW, stageH);
                    SDL.SyncWindow(win);
                }

                SDL.SetWindowPosition(win, stageX, stageY);
                SDL.SyncWindow(win);
            }

            SDL.SetWindowFullscreenMode(win, nint.Zero); // NULL = borderless desktop fullscreen
            SDL.SetWindowFullscreen(win, true);
            if (hasTargetDisplay)
            {
                SDL.SyncWindow(win);
            }
        }

        SDL.GetWindowSize(win, out int lw, out int lh);
        if (lw <= 0)
        {
            lw = width;
        }

        if (lh <= 0)
        {
            lh = height;
        }

        SDL.GetWindowSizeInPixels(win, out int pw, out int ph);
        if (pw <= 0)
        {
            pw = lw;
        }

        if (ph <= 0)
        {
            ph = lh;
        }

        int actualDisplayIndex = GetDisplayIndexForWindowHandle(win);
        if (actualDisplayIndex < 0)
        {
            actualDisplayIndex = hasTargetDisplay ? displayIndex : 0;
        }

        if (log != null)
        {
            string modeLabel = hidden
                ? "HiddenWindowed"
                : (effectiveMode == WindowMode.BorderlessFullscreen ? "BorderlessFullscreen" : "Windowed");
            LogSystem.Info(log, $"Platform window initialized: '{title}' mode={modeLabel} display={actualDisplayIndex} pixels={pw}x{ph} logical={lw}x{lh} windowed={width}x{height} gamepad={(gamepadReady != 0 ? "ON" : "OFF")}");
        }

        return new PlatformWindow
        {
            Window = win,
            Width = pw,
            Height = ph,
            LogicalWidth = lw,
            LogicalHeight = lh,
            PixelWidth = pw,
            PixelHeight = ph,
            WindowedWidth = width,
            WindowedHeight = height,
            DisplayIndex = actualDisplayIndex,
            LastTicksNs = SDL.GetTicksNS(),
            Mode = effectiveMode,
            Initialized = 1,
            GamepadSubsystemActive = gamepadReady,
            Focused = 1,
            Minimized = 0,
            MouseLocked = 0,
            CursorHidden = 0,
            TextInputActive = 0,
        };
    }

    /// <summary>
    /// Returns the number of currently connected OS displays/monitors/projectors (0 GC, Main Thread ONLY).
    /// Returns 0 if the SDL video subsystem is not initialized or no displays are reported.
    /// </summary>
    public static int GetDisplayCount()
    {
        uint* ids = SdlGetDisplaysRaw(out int count);
        if (ids == null)
        {
            return 0;
        }

        SDL.Free((nint)ids);
        return count > 0 ? count : 0;
    }

    /// <summary>
    /// Populates <paramref name="destination"/> with connected OS display metadata (0 GC, 0 native leaks, Main Thread ONLY).
    /// Returns the number of entries written (<c>min(connectedCount, destination.Length)</c>).
    /// </summary>
    public static int GetDisplays(Span<DisplayInfo> destination)
    {
        uint* ids = SdlGetDisplaysRaw(out int count);
        if (ids == null)
        {
            return 0;
        }

        try
        {
            if (count <= 0 || destination.IsEmpty)
            {
                return 0;
            }

            uint primaryId = SDL.GetPrimaryDisplay();
            int toCopy = count < destination.Length ? count : destination.Length;
            for (int i = 0; i < toCopy; i++)
            {
                destination[i] = QueryDisplayInfo(ids[i], primaryId);
            }

            return toCopy;
        }
        finally
        {
            SDL.Free((nint)ids);
        }
    }

    /// <summary>
    /// Returns the 0-based index of the display currently containing <paramref name="win"/>,
    /// or -1 if the window handle is null or the display cannot be resolved (0 GC, Main Thread ONLY).
    /// </summary>
    public static int GetCurrentDisplayIndex(in PlatformWindow win)
        => GetDisplayIndexForWindowHandle(win.Window);

    /// <summary>
    /// Moves a running window (both <see cref="WindowMode.Windowed"/> and <see cref="WindowMode.BorderlessFullscreen"/>)
    /// onto the specified 0-based <paramref name="displayIndex"/> at runtime, syncing pixel/logical sizes
    /// and logging diagnostics via <see cref="LogSystem"/>. Main Thread ONLY.
    /// </summary>
    public static bool MoveToDisplay(ref PlatformWindow win, int displayIndex, LogState* log = null)
    {
        if (win.Window == nint.Zero)
        {
            if (log != null)
            {
                LogSystem.Warn(log, $"MoveToDisplay({displayIndex}) ignored: window handle is null");
            }

            return false;
        }

        if (!TryGetDisplayByIndex(displayIndex, out DisplayInfo targetDisplay, out int displayCount))
        {
            if (log != null)
            {
                LogSystem.Warn(log, $"MoveToDisplay({displayIndex}) failed: out of range (connected displays={displayCount})");
            }

            return false;
        }

        int targetW = win.Mode == WindowMode.Windowed && win.WindowedWidth > 0 ? win.WindowedWidth : win.LogicalWidth;
        int targetH = win.Mode == WindowMode.Windowed && win.WindowedHeight > 0 ? win.WindowedHeight : win.LogicalHeight;
        ComputeWindowPositionForDisplay(in targetDisplay, targetW, targetH, win.Mode, out int targetX, out int targetY);
        if (targetDisplay.BoundsWidth <= 0 || targetDisplay.BoundsHeight <= 0)
        {
            int centeredPos = unchecked((int)SDL.WindowPosCenteredDisplay(unchecked((int)targetDisplay.DisplayId)));
            targetX = centeredPos;
            targetY = centeredPos;
        }

        uint currentDisplayId = SDL.GetDisplayForWindow(win.Window);
        bool moved = true;

        if (win.Mode == WindowMode.BorderlessFullscreen)
        {
            if (currentDisplayId != targetDisplay.DisplayId)
            {
                SDL.SetWindowFullscreen(win.Window, false);
                SDL.SyncWindow(win.Window);

                int stageX = targetX;
                int stageY = targetY;
                if (targetDisplay.BoundsWidth > 0 && targetDisplay.BoundsHeight > 0)
                {
                    SDL.GetWindowSize(win.Window, out int curW, out int curH);
                    ComputeFullscreenStagingRectForDisplay(
                        in targetDisplay,
                        curW > 0 ? curW : win.LogicalWidth,
                        curH > 0 ? curH : win.LogicalHeight,
                        out stageX,
                        out stageY,
                        out int stageW,
                        out int stageH);
                    SDL.SetWindowSize(win.Window, stageW, stageH);
                    SDL.SyncWindow(win.Window);
                }

                bool posOk = SDL.SetWindowPosition(win.Window, stageX, stageY);
                SDL.SyncWindow(win.Window);
                SDL.SetWindowFullscreenMode(win.Window, nint.Zero);
                bool fsOk = SDL.SetWindowFullscreen(win.Window, true);
                SDL.SyncWindow(win.Window);
                moved = posOk && fsOk;
                if (!moved && log != null)
                {
                    LogSystem.Warn(log, $"MoveToDisplay({displayIndex}) encountered SDL error while repositioning fullscreen window: {SDL.GetError()}");
                }
            }
        }
        else
        {
            moved = SDL.SetWindowPosition(win.Window, targetX, targetY);
            SDL.SyncWindow(win.Window);
            if (!moved && log != null)
            {
                LogSystem.Warn(log, $"MoveToDisplay({displayIndex}) failed to reposition windowed display: {SDL.GetError()}");
            }
        }

        SyncPixelSize(ref win);

        uint actualDisplayId = SDL.GetDisplayForWindow(win.Window);
        int actualIdx = GetDisplayIndexForWindowHandle(win.Window);
        if (actualIdx >= 0)
        {
            win.DisplayIndex = actualIdx;
        }

        if (actualDisplayId != 0 && actualDisplayId != targetDisplay.DisplayId)
        {
            if (actualDisplayId != currentDisplayId)
            {
                win.Resized = 1;
            }

            if (log != null)
            {
                LogSystem.Warn(
                    log,
                    $"MoveToDisplay({displayIndex}) mismatch: requested display={displayIndex} id={targetDisplay.DisplayId} name='{targetDisplay.Name}', actual display={win.DisplayIndex} id={actualDisplayId}");
            }

            return false;
        }

        if (actualIdx < 0)
        {
            win.DisplayIndex = displayIndex;
        }

        if (currentDisplayId != targetDisplay.DisplayId)
        {
            win.Resized = 1;
        }

        if (moved && log != null)
        {
            string modeLabel = win.Mode == WindowMode.BorderlessFullscreen ? "BorderlessFullscreen" : "Windowed";
            LogSystem.Info(log, $"Moved window to display={win.DisplayIndex} id={targetDisplay.DisplayId} name='{targetDisplay.Name}' mode={modeLabel} bounds=({targetDisplay.BoundsX},{targetDisplay.BoundsY},{targetDisplay.BoundsWidth}x{targetDisplay.BoundsHeight}) pixels={win.PixelWidth}x{win.PixelHeight} logical={win.LogicalWidth}x{win.LogicalHeight}");
        }

        return moved;
    }

    /// <summary>
    /// Resolves a requested 0-based display index against <paramref name="displays"/> (headless-safe pure helper).
    /// Returns <c>true</c> if <paramref name="requestedDisplayIndex"/> is valid (or negative for default primary);
    /// returns <c>false</c> and outputs the primary/fallback index when <paramref name="requestedDisplayIndex"/>
    /// is out of range (or <c>-1</c> if <paramref name="displays"/> is empty).
    /// </summary>
    public static bool TryResolveDisplayIndex(
        ReadOnlySpan<DisplayInfo> displays,
        int requestedDisplayIndex,
        out int resolvedIndex)
    {
        if (displays.IsEmpty)
        {
            resolvedIndex = -1;
            return false;
        }

        int primaryIndex = 0;
        for (int i = 0; i < displays.Length; i++)
        {
            if (displays[i].IsPrimary != 0)
            {
                primaryIndex = i;
                break;
            }
        }

        if (requestedDisplayIndex < 0)
        {
            resolvedIndex = primaryIndex;
            return true;
        }

        if (requestedDisplayIndex < displays.Length)
        {
            resolvedIndex = requestedDisplayIndex;
            return true;
        }

        resolvedIndex = primaryIndex;
        return false;
    }

    /// <summary>
    /// Finds the 0-based index of <paramref name="displayId"/> inside <paramref name="displays"/>, or -1 if not found.
    /// </summary>
    public static int FindDisplayIndexById(ReadOnlySpan<DisplayInfo> displays, uint displayId)
    {
        if (displayId == 0)
        {
            return -1;
        }

        for (int i = 0; i < displays.Length; i++)
        {
            if (displays[i].DisplayId == displayId)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Computes target top-left desktop coordinates for placing a window of size (<paramref name="windowWidth"/>,
    /// <paramref name="windowHeight"/>) on <paramref name="display"/> (headless-safe pure helper).
    /// </summary>
    public static void ComputeWindowPositionForDisplay(
        in DisplayInfo display,
        int windowWidth,
        int windowHeight,
        WindowMode mode,
        out int x,
        out int y)
    {
        if (mode == WindowMode.BorderlessFullscreen)
        {
            x = display.BoundsX;
            y = display.BoundsY;
            return;
        }

        bool hasUsable = display.UsableWidth > 0 && display.UsableHeight > 0;
        int areaX = hasUsable ? display.UsableX : display.BoundsX;
        int areaY = hasUsable ? display.UsableY : display.BoundsY;
        int areaW = hasUsable ? display.UsableWidth : display.BoundsWidth;
        int areaH = hasUsable ? display.UsableHeight : display.BoundsHeight;

        int w = windowWidth > 0 ? windowWidth : areaW;
        int h = windowHeight > 0 ? windowHeight : areaH;
        int offsetX = areaW > w ? (areaW - w) / 2 : 0;
        int offsetY = areaH > h ? (areaH - h) / 2 : 0;
        x = areaX + offsetX;
        y = areaY + offsetY;
    }

    /// <summary>
    /// Computes an un-fullscreened staging size and top-left position whose center lies strictly inside
    /// <paramref name="display"/> so SDL3 enters fullscreen on the intended monitor even when moving from
    /// a larger display onto a smaller negative-origin (left/top) display (headless-safe pure helper).
    /// </summary>
    public static void ComputeFullscreenStagingRectForDisplay(
        in DisplayInfo display,
        int currentWidth,
        int currentHeight,
        out int x,
        out int y,
        out int width,
        out int height)
    {
        int boundsW = display.BoundsWidth > 0 ? display.BoundsWidth : (currentWidth > 0 ? currentWidth : 640);
        int boundsH = display.BoundsHeight > 0 ? display.BoundsHeight : (currentHeight > 0 ? currentHeight : 480);

        int desiredW = currentWidth > 0 ? currentWidth : boundsW;
        int desiredH = currentHeight > 0 ? currentHeight : boundsH;

        width = desiredW <= boundsW ? desiredW : boundsW;
        height = desiredH <= boundsH ? desiredH : boundsH;

        x = display.BoundsX + ((boundsW - width) / 2);
        y = display.BoundsY + ((boundsH - height) / 2);
    }

    private static int GetDisplayIndexForWindowHandle(nint windowHandle)
    {
        if (windowHandle == nint.Zero)
        {
            return -1;
        }

        uint currentId = SDL.GetDisplayForWindow(windowHandle);
        if (currentId == 0)
        {
            return -1;
        }

        uint* ids = SdlGetDisplaysRaw(out int count);
        if (ids == null)
        {
            return -1;
        }

        try
        {
            for (int i = 0; i < count; i++)
            {
                if (ids[i] == currentId)
                {
                    return i;
                }
            }

            return -1;
        }
        finally
        {
            SDL.Free((nint)ids);
        }
    }

    private static bool TryGetDisplayByIndex(int displayIndex, out DisplayInfo info, out int totalDisplays)
    {
        info = default;
        totalDisplays = 0;

        uint* ids = SdlGetDisplaysRaw(out int count);
        if (ids == null)
        {
            return false;
        }

        try
        {
            totalDisplays = count > 0 ? count : 0;
            if (displayIndex < 0 || displayIndex >= totalDisplays)
            {
                return false;
            }

            uint primaryId = SDL.GetPrimaryDisplay();
            info = QueryDisplayInfo(ids[displayIndex], primaryId);
            return true;
        }
        finally
        {
            SDL.Free((nint)ids);
        }
    }

    private static DisplayInfo QueryDisplayInfo(uint displayId, uint primaryId)
    {
        SDL.Rect bounds = default;
        bool hasBounds = SDL.GetDisplayBounds(displayId, out bounds);

        SDL.Rect usable = default;
        if (!SDL.GetDisplayUsableBounds(displayId, out usable) && hasBounds)
        {
            usable = bounds;
        }

        float scale = SDL.GetDisplayContentScale(displayId);
        if (!float.IsFinite(scale) || scale <= 0f)
        {
            scale = 1f;
        }

        return new DisplayInfo
        {
            DisplayId = displayId,
            BoundsX = bounds.X,
            BoundsY = bounds.Y,
            BoundsWidth = bounds.W,
            BoundsHeight = bounds.H,
            UsableX = usable.X,
            UsableY = usable.Y,
            UsableWidth = usable.W,
            UsableHeight = usable.H,
            ContentScale = scale,
            IsPrimary = (byte)(primaryId != 0 && displayId == primaryId ? 1 : 0),
            Name = ReadDisplayNameUtf8(displayId),
        };
    }

    private static FixedString64 ReadDisplayNameUtf8(uint displayId)
    {
        byte* namePtr = SdlGetDisplayNameRaw(displayId);
        if (namePtr == null)
        {
            return default;
        }

        int len = 0;
        int scanLimit = FixedString64.MaxBytes + 4;
        while (len < scanLimit && namePtr[len] != 0)
        {
            len++;
        }

        return FixedString64.FromUtf8(new ReadOnlySpan<byte>(namePtr, len));
    }

    /// <summary>
    /// Locks or unlocks the mouse cursor to the window in relative-motion mode (FPS / 3D orbit cameras).
    /// While locked, cursor is hidden and MouseDeltaX / MouseDeltaY report raw relative deltas.
    /// Main Thread ONLY.
    /// </summary>
    public static bool SetMouseLock(ref PlatformWindow win, bool locked)
    {
        if (win.Window == nint.Zero)
        {
            return false;
        }

        bool ok = SDL.SetWindowRelativeMouseMode(win.Window, locked);
        if (ok)
        {
            win.MouseLocked = (byte)(locked ? 1 : 0);
        }

        return ok;
    }

    /// <summary>
    /// Shows or hides the OS mouse cursor (for custom software cursors or clean fullscreen gameplay).
    /// Main Thread ONLY.
    /// </summary>
    public static bool SetCursorVisible(ref PlatformWindow win, bool visible)
    {
        bool ok = visible ? SDL.ShowCursor() : SDL.HideCursor();
        if (ok)
        {
            win.CursorHidden = (byte)(visible ? 0 : 1);
        }

        return ok;
    }

    /// <summary>
    /// Shows or hides the OS mouse cursor directly (Main Thread ONLY).
    /// </summary>
    public static bool SetCursorVisible(bool visible) => visible ? SDL.ShowCursor() : SDL.HideCursor();

    /// <summary>
    /// Enables OS/IME Unicode text input events for the window (populates InputState.TextInputUtf8 and
    /// InputState.ImeCompositionUtf8 each frame). Call when a text field / chat box / lobby code input gains focus.
    /// Main Thread ONLY.
    /// </summary>
    public static bool StartTextInput(ref PlatformWindow win)
    {
        if (win.Window == nint.Zero)
        {
            return false;
        }

        bool ok = SDL.StartTextInput(win.Window);
        if (ok)
        {
            win.TextInputActive = 1;
        }

        return ok;
    }

    /// <summary>
    /// Enables OS/IME Unicode text input with explicit multiline hint via SDL3 properties
    /// (<c>SDL_PROP_TEXTINPUT_MULTILINE_BOOLEAN</c>). Main Thread ONLY.
    /// </summary>
    public static bool StartTextInput(ref PlatformWindow win, bool multiline)
    {
        if (win.Window == nint.Zero)
        {
            return false;
        }

        uint props = SDL.CreateProperties();
        if (props == 0u)
        {
            return StartTextInput(ref win);
        }

        try
        {
            SDL.SetBooleanProperty(props, SDL.Props.TextInputMultilineBoolean, multiline);
            bool ok = SDL.StartTextInputWithProperties(win.Window, props);
            if (ok)
            {
                win.TextInputActive = 1;
            }

            return ok;
        }
        finally
        {
            SDL.DestroyProperties(props);
        }
    }

    /// <summary>
    /// Positions the OS IME candidate / suggestion popup near the active text input box and caret
    /// (in SDL logical top-left window coordinates). Main Thread ONLY.
    /// </summary>
    public static bool SetTextInputArea(
        ref PlatformWindow win,
        int logicalX,
        int logicalY,
        int logicalWidth,
        int logicalHeight,
        int cursorOffsetX = 0)
    {
        if (win.Window == nint.Zero)
        {
            return false;
        }

        var rect = new SDL.Rect
        {
            X = logicalX,
            Y = logicalY,
            W = logicalWidth > 0 ? logicalWidth : 1,
            H = logicalHeight > 0 ? logicalHeight : 1,
        };
        return SDL.SetTextInputArea(win.Window, in rect, cursorOffsetX);
    }

    /// <summary>
    /// Clears any active OS IME text input area override. Main Thread ONLY.
    /// </summary>
    public static bool ClearTextInputArea(ref PlatformWindow win)
    {
        if (win.Window == nint.Zero)
        {
            return false;
        }

        return SDL.SetTextInputArea(win.Window, nint.Zero, 0);
    }

    /// <summary>
    /// Dismisses any active OS IME composition window without disabling text input (useful when switching
    /// focus directly between two text input boxes). Main Thread ONLY.
    /// </summary>
    public static bool ClearComposition(ref PlatformWindow win)
    {
        if (win.Window == nint.Zero)
        {
            return false;
        }

        return SDL.ClearComposition(win.Window);
    }

    /// <summary>
    /// Converts a virtual UI Y-up rectangle (<c>x, y, width, height</c>) and caret X coordinate into
    /// SDL3 logical top-left window coordinates suitable for <see cref="SetTextInputArea"/> (0 GC, headless-safe).
    /// Matches <c>UiSystem.BeginFrame</c>'s orthographic aspect projection inversely.
    /// </summary>
    public static void ComputeLogicalImeAreaFromUiRect(
        in Vec4 uiRect,
        float uiCaretX,
        float viewportWidth,
        float viewportHeight,
        int logicalWindowWidth,
        int logicalWindowHeight,
        out int logicalX,
        out int logicalY,
        out int logicalWidth,
        out int logicalHeight,
        out int cursorOffsetX)
    {
        float safeVpW = float.IsFinite(viewportWidth) && viewportWidth > 1f ? viewportWidth : 1280f;
        float safeVpH = float.IsFinite(viewportHeight) && viewportHeight > 1f ? viewportHeight : 720f;
        float safeLogW = logicalWindowWidth > 0 ? logicalWindowWidth : safeVpW;
        float safeLogH = logicalWindowHeight > 0 ? logicalWindowHeight : safeVpH;

        float visibleW = safeVpH * (safeLogW / safeLogH);
        float xOrigin = (safeVpW - visibleW) * 0.5f;
        float scaleX = safeLogW / visibleW;
        float scaleY = safeLogH / safeVpH;

        float rx = float.IsFinite(uiRect.X) ? uiRect.X : 0f;
        float ry = float.IsFinite(uiRect.Y) ? uiRect.Y : 0f;
        float rw = float.IsFinite(uiRect.Z) && uiRect.Z > 0f ? uiRect.Z : 1f;
        float rh = float.IsFinite(uiRect.W) && uiRect.W > 0f ? uiRect.W : 1f;
        float cx = float.IsFinite(uiCaretX) ? uiCaretX : rx;

        logicalX = (int)MathF.Round((rx - xOrigin) * scaleX);
        logicalY = (int)MathF.Round((safeVpH - (ry + rh)) * scaleY);
        logicalWidth = Math.Max(1, (int)MathF.Round(rw * scaleX));
        logicalHeight = Math.Max(1, (int)MathF.Round(rh * scaleY));
        cursorOffsetX = Math.Clamp((int)MathF.Round((cx - rx) * scaleX), 0, logicalWidth);
    }

    /// <summary>
    /// Convenience Main-Thread helper converting a focused <c>UiContext.FocusedTextInputRect</c> and
    /// <c>UiContext.FocusedTextInputCaretPos.X</c> into SDL logical coordinates and calling <see cref="SetTextInputArea"/>.
    /// </summary>
    public static bool SetTextInputAreaFromUiRect(
        ref PlatformWindow win,
        in Vec4 uiRect,
        float uiCaretX,
        float viewportWidth,
        float viewportHeight)
    {
        if (win.Window == nint.Zero || uiRect.Z <= 0f || uiRect.W <= 0f)
        {
            return false;
        }

        int logW = win.LogicalWidth > 0 ? win.LogicalWidth : win.Width;
        int logH = win.LogicalHeight > 0 ? win.LogicalHeight : win.Height;
        ComputeLogicalImeAreaFromUiRect(
            in uiRect,
            uiCaretX,
            viewportWidth,
            viewportHeight,
            logW,
            logH,
            out int lx,
            out int ly,
            out int lw,
            out int lh,
            out int cursorOff);
        return SetTextInputArea(ref win, lx, ly, lw, lh, cursorOff);
    }

    /// <summary>
    /// Disables OS/IME Unicode text input events for the window when leaving a text field.
    /// Main Thread ONLY.
    /// </summary>
    public static bool StopTextInput(ref PlatformWindow win)
    {
        if (win.Window == nint.Zero)
        {
            return false;
        }

        bool ok = SDL.StopTextInput(win.Window);
        win.TextInputActive = 0;
        return ok;
    }

    /// <summary>
    /// Switches between Borderless Full Window (default) and Resizable Windowed mode at runtime (e.g., F11).
    /// </summary>
    public static void SetWindowMode(ref PlatformWindow win, WindowMode mode)
    {
        if (win.Window == nint.Zero)
        {
            return;
        }

        if (mode == WindowMode.BorderlessFullscreen)
        {
            SDL.SetWindowFullscreenMode(win.Window, nint.Zero);
            SDL.SetWindowFullscreen(win.Window, true);
        }
        else
        {
            SDL.SetWindowFullscreen(win.Window, false);
            SDL.SetWindowBordered(win.Window, true);
            SDL.SetWindowResizable(win.Window, true);
            if (win.WindowedWidth > 0 && win.WindowedHeight > 0)
            {
                SDL.SetWindowSize(win.Window, win.WindowedWidth, win.WindowedHeight);
            }
        }

        win.Mode = mode;
        SyncPixelSize(ref win);
        win.Resized = 1;
    }

    public static void ToggleBorderlessFullscreen(ref PlatformWindow win)
        => SetWindowMode(ref win, win.Mode == WindowMode.BorderlessFullscreen ? WindowMode.Windowed : WindowMode.BorderlessFullscreen);

    /// <summary>
    /// Updates the OS window title at runtime. Main Thread ONLY.
    /// </summary>
    public static void SetWindowTitle(ref PlatformWindow win, string title)
    {
        if (win.Window == nint.Zero || string.IsNullOrEmpty(title))
        {
            return;
        }

        SDL.SetWindowTitle(win.Window, title);
    }

    /// <summary>
    /// Converts SDL3 logical window coordinates into backing-pixel coordinates matching PixelWidth/PixelHeight
    /// (1x on standard displays, 1.5x/2x on Windows HiDPI and macOS Retina).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ScaleLogicalToPixel(
        float lx, float ly,
        int logicalW, int logicalH,
        int pixelW, int pixelH,
        out float px, out float py)
    {
        float sx = (logicalW > 0 && pixelW > 0) ? ((float)pixelW / logicalW) : 1f;
        float sy = (logicalH > 0 && pixelH > 0) ? ((float)pixelH / logicalH) : 1f;
        px = lx * sx;
        py = ly * sy;
    }

    /// <summary>
    /// Converts normalized [0..1] touch coordinates into backing-pixel coordinates matching
    /// <see cref="InputState.MouseX"/>/<see cref="InputState.MouseY"/> (sanitizes NaN/Inf and clamps to [0..1]).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ScaleNormalizedToPixel(
        float nx,
        float ny,
        int pixelW,
        int pixelH,
        out float px,
        out float py)
    {
        float sx = float.IsFinite(nx) ? DetMath.Clamp01(nx) : 0f;
        float sy = float.IsFinite(ny) ? DetMath.Clamp01(ny) : 0f;
        px = pixelW > 0 ? sx * pixelW : 0f;
        py = pixelH > 0 ? sy * pixelH : 0f;
    }

    public static void SyncPixelSize(ref PlatformWindow win)
    {
        if (win.Window == nint.Zero)
        {
            return;
        }

        SDL.GetWindowSize(win.Window, out int lw, out int lh);
        if (lw > 0 && lh > 0)
        {
            win.LogicalWidth = lw;
            win.LogicalHeight = lh;
        }
        SDL.GetWindowSizeInPixels(win.Window, out int pw, out int ph);
        if (pw > 0 && ph > 0 && (pw != win.PixelWidth || ph != win.PixelHeight))
        {
            win.PixelWidth = pw;
            win.PixelHeight = ph;
            win.Width = pw;
            win.Height = ph;
            win.Resized = 1;
        }
    }

    public static float PollDeltaSeconds(ref PlatformWindow win)
    {
        ulong now = SDL.GetTicksNS();
        ulong deltaNs = now >= win.LastTicksNs ? (now - win.LastTicksNs) : 0;
        win.LastTicksNs = now;
        float dt = (float)(deltaNs * 1e-9);
        return dt > 0.1f ? 0.1f : (dt < 0f ? 0f : dt);
    }

    public static void PollEvents(ref PlatformWindow win, ref InputState input)
    {
        PollEvents(ref win, ref input, null, null);
    }

    /// <summary>
    /// Polls all pending SDL3 events into <paramref name="input"/> and optionally forwards each raw
    /// <see cref="SDL.Event"/> to a zero-GC unmanaged callback before engine input processing.
    /// Main Thread ONLY.
    /// </summary>
    public static void PollEvents(
        ref PlatformWindow win,
        ref InputState input,
        delegate*<in SDL.Event, void*, void> onRawEvent,
        void* rawEventUserData = null)
    {
        input.BeginFrame();
        win.Resized = 0;
        input.SetWindowFocused(win.Focused != 0);
        input.SetWindowMinimized(win.Minimized != 0);
        input.SetMouseLocked(win.MouseLocked != 0);
        if (win.Window != nint.Zero && win.TextInputActive == 0 && input.IsImeComposing)
        {
            input.ClearImeComposition(clearPrevLatch: true);
        }

        uint mainWinId = win.Window != nint.Zero ? SDL.GetWindowID(win.Window) : 0u;

        while (SDL.PollEvent(out SDL.Event ev))
        {
            ProcessPolledEvent(ref win, ref input, in ev, mainWinId, onRawEvent, rawEventUserData);
        }

        SyncPixelSize(ref win);
    }

    internal static void ProcessPolledEvent(
        ref PlatformWindow win,
        ref InputState input,
        in SDL.Event ev,
        uint mainWinId,
        delegate*<in SDL.Event, void*, void> onRawEvent,
        void* rawEventUserData = null)
    {
        if (onRawEvent != null)
        {
            onRawEvent(in ev, rawEventUserData);
        }

        SDL.EventType type = (SDL.EventType)ev.Type;
        switch (type)
        {
            case SDL.EventType.Quit:
                win.Closed = 1;
                input.QuitRequested = 1;
                break;

            case SDL.EventType.WindowCloseRequested:
                if (mainWinId == 0u || ev.Window.WindowID == mainWinId)
                {
                    win.Closed = 1;
                    input.QuitRequested = 1;
                }

                break;

            case SDL.EventType.WindowFocusGained:
                if (mainWinId == 0u || ev.Window.WindowID == mainWinId)
                {
                    win.Focused = 1;
                    input.SetWindowFocused(true);
                    if (win.Window != nint.Zero)
                    {
                        if (win.MouseLocked != 0)
                        {
                            if (!SDL.SetWindowRelativeMouseMode(win.Window, true))
                            {
                                win.MouseLocked = (byte)(SDL.GetWindowRelativeMouseMode(win.Window) ? 1 : 0);
                            }
                        }
                        else
                        {
                            win.MouseLocked = (byte)(SDL.GetWindowRelativeMouseMode(win.Window) ? 1 : 0);
                        }

                        input.SetMouseLocked(win.MouseLocked != 0);
                    }
                }

                break;

            case SDL.EventType.WindowFocusLost:
                if (mainWinId == 0u || ev.Window.WindowID == mainWinId)
                {
                    win.Focused = 0;
                    InputSystem.ApplyFocusLost(ref input);
                }

                break;

            case SDL.EventType.WindowMinimized:
                if (mainWinId == 0u || ev.Window.WindowID == mainWinId)
                {
                    win.Minimized = 1;
                    input.SetWindowMinimized(true);
                }

                break;

            case SDL.EventType.WindowRestored:
            case SDL.EventType.WindowMaximized:
                if (mainWinId == 0u || ev.Window.WindowID == mainWinId)
                {
                    win.Minimized = 0;
                    input.SetWindowMinimized(false);
                }

                break;

            case SDL.EventType.WindowResized:
            case SDL.EventType.WindowPixelSizeChanged:
                if (mainWinId == 0u || ev.Window.WindowID == mainWinId)
                {
                    SDL.GetWindowSizeInPixels(win.Window, out int pw, out int ph);
                    if (pw > 0 && ph > 0)
                    {
                        win.PixelWidth = pw;
                        win.PixelHeight = ph;
                        win.Width = pw;
                        win.Height = ph;
                        win.Resized = 1;
                    }

                    SDL.GetWindowSize(win.Window, out int ww, out int wh);
                    if (ww > 0 && wh > 0)
                    {
                        win.LogicalWidth = ww;
                        win.LogicalHeight = wh;
                        if (win.Mode == WindowMode.Windowed)
                        {
                            win.WindowedWidth = ww;
                            win.WindowedHeight = wh;
                        }
                    }
                }

                break;

            case SDL.EventType.WindowDisplayChanged:
            {
                if (mainWinId == 0u || ev.Window.WindowID == mainWinId)
                {
                    int displayIdx = GetDisplayIndexForWindowHandle(win.Window);
                    if (displayIdx >= 0)
                    {
                        win.DisplayIndex = displayIdx;
                    }
                }

                break;
            }

            case SDL.EventType.KeyDown:
                if (mainWinId == 0u || ev.Key.WindowID == 0u || ev.Key.WindowID == mainWinId)
                {
                    input.SetKey((int)ev.Key.Scancode, true);
                }

                break;

            case SDL.EventType.KeyUp:
                if (mainWinId == 0u || ev.Key.WindowID == 0u || ev.Key.WindowID == mainWinId)
                {
                    input.SetKey((int)ev.Key.Scancode, false);
                }

                break;

            case SDL.EventType.TextEditing:
                if (mainWinId == 0u || ev.Edit.WindowID == 0u || ev.Edit.WindowID == mainWinId)
                {
                    if (ev.Edit.Text != nint.Zero)
                    {
                        input.SetImeCompositionUtf8((byte*)ev.Edit.Text, ev.Edit.Start, ev.Edit.Length);
                    }
                    else
                    {
                        input.ClearImeComposition();
                    }
                }

                break;

            case SDL.EventType.TextInput:
                if ((mainWinId == 0u || ev.Text.WindowID == 0u || ev.Text.WindowID == mainWinId) && ev.Text.Text != nint.Zero)
                {
                    if (input.ImeCompositionLength > 0)
                    {
                        input.ClearImeComposition();
                    }

                    input.AppendTextInputUtf8((byte*)ev.Text.Text);
                }

                break;

            case SDL.EventType.MouseMotion:
                if (mainWinId == 0u || ev.Motion.WindowID == 0u || ev.Motion.WindowID == mainWinId)
                {
                    ScaleLogicalToPixel(ev.Motion.X, ev.Motion.Y, win.LogicalWidth, win.LogicalHeight, win.PixelWidth, win.PixelHeight, out float mx, out float my);
                    input.MouseX = mx;
                    input.MouseY = my;
                    input.MouseDeltaX += ev.Motion.XRel;
                    input.MouseDeltaY += ev.Motion.YRel;
                }

                break;

            case SDL.EventType.MouseButtonDown:
                if ((mainWinId == 0u || ev.Button.WindowID == 0u || ev.Button.WindowID == mainWinId) && ev.Button.Button >= 1 && ev.Button.Button <= 8)
                {
                    input.MouseButtonsDown |= 1u << (ev.Button.Button - 1);
                }

                break;

            case SDL.EventType.MouseButtonUp:
                if ((mainWinId == 0u || ev.Button.WindowID == 0u || ev.Button.WindowID == mainWinId) && ev.Button.Button >= 1 && ev.Button.Button <= 8)
                {
                    input.MouseButtonsDown &= ~(1u << (ev.Button.Button - 1));
                }

                break;

            case SDL.EventType.MouseWheel:
                if (mainWinId == 0u || ev.Wheel.WindowID == 0u || ev.Wheel.WindowID == mainWinId)
                {
                    input.MouseWheelY += ev.Wheel.Y;
                }

                break;

            case SDL.EventType.FingerDown:
            case SDL.EventType.FingerMotion:
            {
                ScaleNormalizedToPixel(ev.TFinger.X, ev.TFinger.Y, win.PixelWidth, win.PixelHeight, out float tx, out float ty);
                input.UpsertTouch(
                    unchecked((long)ev.TFinger.TouchID),
                    unchecked((long)ev.TFinger.FingerID),
                    tx,
                    ty,
                    ev.TFinger.Pressure,
                    TouchSource.SdlTouch);
                break;
            }

            case SDL.EventType.FingerUp:
            case SDL.EventType.FingerCanceled:
            {
                ScaleNormalizedToPixel(ev.TFinger.X, ev.TFinger.Y, win.PixelWidth, win.PixelHeight, out float tx, out float ty);
                input.EndTouch(
                    unchecked((long)ev.TFinger.TouchID),
                    unchecked((long)ev.TFinger.FingerID),
                    tx,
                    ty,
                    cancelled: type == SDL.EventType.FingerCanceled);
                break;
            }

            case SDL.EventType.GamepadAdded:
                HandleGamepadAdded(ref win, ref input, ev.GDevice.Which);
                break;

            case SDL.EventType.GamepadRemoved:
                HandleGamepadRemoved(ref win, ref input, ev.GDevice.Which);
                break;

            case SDL.EventType.GamepadButtonDown:
            case SDL.EventType.GamepadButtonUp:
            {
                int slot = FindGamepadSlot(in win, ev.GButton.Which);
                if (slot >= 0 && TryMapGamepadButton((SDL.GamepadButton)ev.GButton.Button, out GamepadButton mapped))
                {
                    input.SetGamepadButton(slot, mapped, type == SDL.EventType.GamepadButtonDown);
                }

                break;
            }

            case SDL.EventType.GamepadAxisMotion:
            {
                int slot = FindGamepadSlot(in win, ev.GAxis.Which);
                if (slot >= 0 && TryMapGamepadAxis((SDL.GamepadAxis)ev.GAxis.Axis, ev.GAxis.Value, out GamepadAxis axis, out float norm))
                {
                    input.SetGamepadAxis(slot, axis, norm);
                }

                break;
            }
        }
    }

    /// <summary>
    /// Triggers dual-motor controller rumble (Main Thread / View only).
    /// lowFreq01 and highFreq01 are in [0, 1]; durationMs = 0 stops active rumble.
    /// </summary>
    public static bool RumbleGamepad(ref PlatformWindow win, int slot, float lowFreq01, float highFreq01, uint durationMs)
    {
        if ((uint)slot >= InputState.MaxGamepads)
        {
            return false;
        }

        nint handle = (nint)win.GamepadHandles[slot];
        if (handle == nint.Zero)
        {
            return false;
        }

        ushort low = (ushort)(DetMath.Clamp01(lowFreq01) * 65535f);
        ushort high = (ushort)(DetMath.Clamp01(highFreq01) * 65535f);
        return SDL.RumbleGamepad(handle, low, high, durationMs);
    }

    /// <summary>
    /// Triggers impulse trigger rumble on supported controllers (Main Thread / View only).
    /// </summary>
    public static bool RumbleGamepadTriggers(ref PlatformWindow win, int slot, float left01, float right01, uint durationMs)
    {
        if ((uint)slot >= InputState.MaxGamepads)
        {
            return false;
        }

        nint handle = (nint)win.GamepadHandles[slot];
        if (handle == nint.Zero)
        {
            return false;
        }

        ushort left = (ushort)(DetMath.Clamp01(left01) * 65535f);
        ushort right = (ushort)(DetMath.Clamp01(right01) * 65535f);
        return SDL.RumbleGamepadTriggers(handle, left, right, durationMs);
    }

    public static string? GetGamepadName(in PlatformWindow win, int slot)
    {
        if ((uint)slot >= InputState.MaxGamepads)
        {
            return null;
        }

        nint handle = (nint)win.GamepadHandles[slot];
        return handle != nint.Zero ? SDL.GetGamepadName(handle) : null;
    }

    private static void HandleGamepadAdded(ref PlatformWindow win, ref InputState input, uint instanceId)
    {
        if (instanceId == 0 || FindGamepadSlot(in win, instanceId) >= 0)
        {
            return;
        }

        int freeSlot = -1;
        for (int i = 0; i < InputState.MaxGamepads; i++)
        {
            if (win.GamepadHandles[i] == 0)
            {
                freeSlot = i;
                break;
            }
        }
        if (freeSlot < 0)
        {
            return;
        }

        nint pad = SDL.OpenGamepad(instanceId);
        if (pad == nint.Zero)
        {
            return;
        }

        win.GamepadHandles[freeSlot] = pad;
        win.GamepadIds[freeSlot] = instanceId;
        input.SetGamepadConnected(freeSlot, true, instanceId);
    }

    private static void HandleGamepadRemoved(ref PlatformWindow win, ref InputState input, uint instanceId)
    {
        int slot = FindGamepadSlot(in win, instanceId);
        if (slot < 0)
        {
            return;
        }

        nint pad = (nint)win.GamepadHandles[slot];
        if (pad != nint.Zero)
        {
            SDL.CloseGamepad(pad);
        }

        win.GamepadHandles[slot] = 0;
        win.GamepadIds[slot] = 0;
        input.SetGamepadConnected(slot, false, 0);
    }

    private static int FindGamepadSlot(in PlatformWindow win, uint instanceId)
    {
        for (int i = 0; i < InputState.MaxGamepads; i++)
        {
            if (win.GamepadHandles[i] != 0 && win.GamepadIds[i] == instanceId)
            {
                return i;
            }
        }
        return -1;
    }

    private static bool TryMapGamepadButton(SDL.GamepadButton sdlBtn, out GamepadButton mapped)
    {
        switch (sdlBtn)
        {
            case SDL.GamepadButton.South:
                mapped = GamepadButton.South;
                return true;
            case SDL.GamepadButton.East:
                mapped = GamepadButton.East;
                return true;
            case SDL.GamepadButton.West:
                mapped = GamepadButton.West;
                return true;
            case SDL.GamepadButton.North:
                mapped = GamepadButton.North;
                return true;
            case SDL.GamepadButton.Back:
                mapped = GamepadButton.Back;
                return true;
            case SDL.GamepadButton.Guide:
                mapped = GamepadButton.Guide;
                return true;
            case SDL.GamepadButton.Start:
                mapped = GamepadButton.Start;
                return true;
            case SDL.GamepadButton.LeftStick:
                mapped = GamepadButton.LeftStick;
                return true;
            case SDL.GamepadButton.RightStick:
                mapped = GamepadButton.RightStick;
                return true;
            case SDL.GamepadButton.LeftShoulder:
                mapped = GamepadButton.LeftShoulder;
                return true;
            case SDL.GamepadButton.RightShoulder:
                mapped = GamepadButton.RightShoulder;
                return true;
            case SDL.GamepadButton.DPadUp:
                mapped = GamepadButton.DPadUp;
                return true;
            case SDL.GamepadButton.DPadDown:
                mapped = GamepadButton.DPadDown;
                return true;
            case SDL.GamepadButton.DPadLeft:
                mapped = GamepadButton.DPadLeft;
                return true;
            case SDL.GamepadButton.DPadRight:
                mapped = GamepadButton.DPadRight;
                return true;
            case SDL.GamepadButton.Misc1:
                mapped = GamepadButton.Misc1;
                return true;
            case SDL.GamepadButton.RightPaddle1:
                mapped = GamepadButton.RightPaddle1;
                return true;
            case SDL.GamepadButton.LeftPaddle1:
                mapped = GamepadButton.LeftPaddle1;
                return true;
            case SDL.GamepadButton.RightPaddle2:
                mapped = GamepadButton.RightPaddle2;
                return true;
            case SDL.GamepadButton.LeftPaddle2:
                mapped = GamepadButton.LeftPaddle2;
                return true;
            case SDL.GamepadButton.Touchpad:
                mapped = GamepadButton.Touchpad;
                return true;
            default:
                mapped = default;
                return false;
        }
    }

    private static bool TryMapGamepadAxis(SDL.GamepadAxis sdlAxis, short rawValue, out GamepadAxis axis, out float normalized)
    {
        float signed = rawValue < 0 ? (rawValue / 32768f) : (rawValue / 32767f);
        switch (sdlAxis)
        {
            case SDL.GamepadAxis.LeftX:
                axis = GamepadAxis.LeftX;
                normalized = signed;
                return true;
            case SDL.GamepadAxis.LeftY:
                axis = GamepadAxis.LeftY;
                normalized = -signed; // Flip SDL negative-up to Bring Engine +Y = Up
                return true;
            case SDL.GamepadAxis.RightX:
                axis = GamepadAxis.RightX;
                normalized = signed;
                return true;
            case SDL.GamepadAxis.RightY:
                axis = GamepadAxis.RightY;
                normalized = -signed; // Flip SDL negative-up to Bring Engine +Y = Up
                return true;
            case SDL.GamepadAxis.LeftTrigger:
                axis = GamepadAxis.LeftTrigger;
                normalized = DetMath.Clamp01(rawValue / 32767f);
                return true;
            case SDL.GamepadAxis.RightTrigger:
                axis = GamepadAxis.RightTrigger;
                normalized = DetMath.Clamp01(rawValue / 32767f);
                return true;
            default:
                axis = default;
                normalized = 0f;
                return false;
        }
    }

    public static void Shutdown(ref PlatformWindow win)
    {
        for (int i = 0; i < InputState.MaxGamepads; i++)
        {
            nint pad = (nint)win.GamepadHandles[i];
            if (pad != nint.Zero)
            {
                SDL.CloseGamepad(pad);
                win.GamepadHandles[i] = 0;
                win.GamepadIds[i] = 0;
            }
        }
        if (win.Window != nint.Zero)
        {
            SDL.DestroyWindow(win.Window);
            win.Window = nint.Zero;
        }
        if (win.Initialized != 0)
        {
            SDL.InitFlags quitFlags = SDL.InitFlags.Video | SDL.InitFlags.Events;
            if (win.GamepadSubsystemActive != 0)
            {
                quitFlags |= SDL.InitFlags.Gamepad;
            }

            SDL.QuitSubSystem(quitFlags);
            win.Initialized = 0;
            win.GamepadSubsystemActive = 0;
        }
    }
}
