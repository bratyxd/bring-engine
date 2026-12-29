using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BringEditor.UI;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Platform;
using Hexa.NET.ImGui;
using SDL3;

namespace BringEditor.ImGuiBackend;

/// <summary>
/// Unmanaged callback payload passed to <see cref="PlatformSystem.PollEvents"/> so raw SDL3 events
/// are forwarded into Dear ImGui with zero native SDL3 backend ABI conflict.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ImGuiSdl3InputBridgeData
{
    public nint Window;
    public int LogicalWidth;
    public int LogicalHeight;
    public int PixelWidth;
    public int PixelHeight;
    public byte Enabled;
}

/// <summary>
/// Pure-C# SDL3 -&gt; Hexa.NET.ImGui input, cursor, clipboard, and multi-viewport platform backend.
/// </summary>
public static unsafe class ImGuiSdl3Input
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ViewportPlatformData
    {
        public nint Window;
        public uint WindowId;
        public ImGuiViewportFlags LastFlags;
        public int IgnoreWindowPosEventFrame;
        public int IgnoreWindowSizeEventFrame;
        public byte WindowOwned;
    }

    private static byte* s_clipboardUtf8Buffer;
    private static nuint s_clipboardUtf8ByteCount;
    private static readonly nint[] s_systemCursors = new nint[(int)ImGuiMouseCursor.Count];
    private static bool s_cursorsInitialized;
    private static ImGuiMouseCursor s_lastAppliedCursor = (ImGuiMouseCursor)(-2);
    private static bool s_cursorHiddenByImGui;

    // Multi-viewport platform state (enabled only when explicitly requested on supported desktop drivers)
    private static bool s_multiViewportEnabled;
    private static nint s_mainWindow;
    private static uint s_mainWindowId;
    private static ViewportPlatformData* s_mainViewportData;
    private static readonly Dictionary<uint, nint> s_secondaryWindows = new();
    private static readonly HashSet<nint> s_allocatedPlatformData = new();
    private static uint s_mouseWindowId;
    private static int s_mousePendingLeaveFrame;
    private static uint s_mouseButtonsDownMask;
    private static bool s_mouseCaptured;
    private static bool s_wantUpdateMonitors;
    private static bool s_anyWindowMovedThisFrame;
    private static nint s_activeTextInputWindow;
    private static bool s_mainWindowCloseRequested;
    private static bool s_secondaryWindowCloseRequested;

    /// <summary>
    /// Returns <c>true</c> when Dear ImGui multi-monitor tear-off viewports are currently active.
    /// </summary>
    public static bool IsMultiViewportEnabled => s_multiViewportEnabled;

    /// <summary>
    /// Returns the SDL3 window ID of the primary editor host window, or <c>0</c> if unknown/headless.
    /// </summary>
    public static uint MainWindowId => s_mainWindowId;

    /// <summary>
    /// Returns the number of live secondary OS viewport windows owned by this backend.
    /// </summary>
    public static int SecondaryViewportCount => s_secondaryWindows.Count;

    /// <summary>
    /// Returns <c>true</c> if the main editor window or OS quit requested shutdown during the latest event poll.
    /// </summary>
    public static bool MainWindowCloseRequested => s_mainWindowCloseRequested;

    /// <summary>
    /// Returns <c>true</c> if a secondary torn-off viewport window received a close request during the latest event poll.
    /// </summary>
    public static bool SecondaryWindowCloseRequested => s_secondaryWindowCloseRequested;

    /// <summary>
    /// Resets per-poll main/secondary close flags. Automatically called by <see cref="BeginFrame"/>.
    /// </summary>
    public static void ResetFrameCloseFlags()
    {
        s_mainWindowCloseRequested = false;
        s_secondaryWindowCloseRequested = false;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="windowId"/> belongs to a live secondary torn-off viewport window.
    /// </summary>
    public static bool IsSecondaryViewportWindowId(uint windowId)
    {
        return windowId != 0u && s_secondaryWindows.ContainsKey(windowId);
    }

    /// <summary>
    /// Returns <c>true</c> if the active SDL3 video driver supports global desktop coordinates and window positioning
    /// required by Dear ImGui multi-viewport tear-off windows (Windows, macOS Cocoa, Linux X11).
    /// Returns <c>false</c> for headless (<c>dummy</c>/<c>offscreen</c>), Wayland, or uninitialized video drivers.
    /// </summary>
    public static bool IsMultiViewportSupportedByCurrentDriver()
    {
        try
        {
            string? driver = SDL.GetCurrentVideoDriver();
            return IsVideoDriverMultiViewportCapable(driver);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsVideoDriverMultiViewportCapable(string? videoDriver)
    {
        if (string.IsNullOrWhiteSpace(videoDriver))
        {
            return false;
        }

        if (string.Equals(videoDriver, "dummy", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(videoDriver, "offscreen", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(videoDriver, "wayland", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(videoDriver, "emscripten", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(videoDriver, "android", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(videoDriver, "uikit", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(videoDriver, "kmsdrm", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Configures the current Dear ImGui context with single-viewport defaults (backward-compatible entry point).
    /// </summary>
    public static void ConfigureContext()
    {
        Initialize(nint.Zero, enableMultiViewport: false);
    }

    /// <summary>
    /// Configures the current Dear ImGui context and optionally enables multi-monitor tear-off viewports
    /// when <paramref name="enableMultiViewport"/> is <c>true</c> and <paramref name="mainWindow"/> is valid.
    /// </summary>
    public static void ConfigureContext(nint mainWindow, bool enableMultiViewport = false)
    {
        Initialize(mainWindow, enableMultiViewport);
    }

    /// <summary>
    /// Initializes the SDL3 input/platform bridge for the current Dear ImGui context.
    /// Multi-viewport tear-off is gated strictly behind <paramref name="enableMultiViewport"/>,
    /// a valid non-null <paramref name="mainWindow"/>, and a supported desktop video driver.
    /// </summary>
    public static void Initialize(nint mainWindow = default, bool enableMultiViewport = false)
    {
        if (ImGui.GetCurrentContext().Handle == null)
        {
            return;
        }

        if (s_multiViewportEnabled)
        {
            try
            {
                ImGui.DestroyPlatformWindows();
            }
            catch
            {
            }
        }

        ImGuiViewportPtr existingMainViewport = ImGui.GetMainViewport();
        if (existingMainViewport.Handle != null)
        {
            existingMainViewport.PlatformUserData = null;
            existingMainViewport.PlatformHandle = null;
            existingMainViewport.PlatformHandleRaw = null;
        }

        CleanupTrackedViewportResources(destroyRemainingSecondaryWindows: true);
        ResetMultiViewportRuntimeFlags();

        s_mainWindow = mainWindow;
        s_mainWindowId = TryGetWindowId(mainWindow);

        ImGuiIOPtr io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable | ImGuiConfigFlags.NavEnableKeyboard;
        io.ConfigDragClickToInputText = true;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasVtxOffset |
                           ImGuiBackendFlags.RendererHasTextures |
                           ImGuiBackendFlags.HasMouseCursors;
        io.IniFilename = null;
        io.Fonts.TexDesiredFormat = ImTextureFormat.Rgba32;

        ImGuiPlatformIOPtr platformIo = ImGui.GetPlatformIO();
        platformIo.PlatformGetClipboardTextFn = (void*)(delegate* unmanaged[Cdecl]<ImGuiContext*, byte*>)&GetClipboardTextCallback;
        platformIo.PlatformSetClipboardTextFn = (void*)(delegate* unmanaged[Cdecl]<ImGuiContext*, byte*, void>)&SetClipboardTextCallback;

        bool canEnableMultiViewport = enableMultiViewport &&
                                      mainWindow != nint.Zero &&
                                      IsMultiViewportSupportedByCurrentDriver();
        if (canEnableMultiViewport)
        {
            EnableMultiViewportPlatformBackend(io, platformIo, mainWindow);
        }
        else
        {
            io.ConfigFlags &= ~ImGuiConfigFlags.ViewportsEnable;
            io.BackendFlags &= ~ImGuiBackendFlags.PlatformHasViewports;
            ClearPlatformViewportCallbacks(platformIo);
        }

        EditorTheme.InitializeFontsAndTheme();
    }

    private static void EnableMultiViewportPlatformBackend(
        ImGuiIOPtr io,
        ImGuiPlatformIOPtr platformIo,
        nint mainWindow)
    {
        io.ConfigFlags |= ImGuiConfigFlags.ViewportsEnable;
        io.BackendFlags |= ImGuiBackendFlags.PlatformHasViewports;

        platformIo.PlatformCreateWindow = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void>)&PlatformCreateWindowCallback;
        platformIo.PlatformDestroyWindow = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void>)&PlatformDestroyWindowCallback;
        platformIo.PlatformShowWindow = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void>)&PlatformShowWindowCallback;
        platformIo.PlatformSetWindowPos = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, Vector2, void>)&PlatformSetWindowPosCallback;
        platformIo.PlatformSetWindowSize = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, Vector2, void>)&PlatformSetWindowSizeCallback;
        platformIo.PlatformSetWindowFocus = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void>)&PlatformSetWindowFocusCallback;
        platformIo.PlatformGetWindowFocus = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, byte>)&PlatformGetWindowFocusCallback;
        platformIo.PlatformGetWindowMinimized = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, byte>)&PlatformGetWindowMinimizedCallback;
        platformIo.PlatformSetWindowTitle = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, byte*, void>)&PlatformSetWindowTitleCallback;
        platformIo.PlatformSetWindowAlpha = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, float, void>)&PlatformSetWindowAlphaCallback;
        platformIo.PlatformGetWindowDpiScale = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, float>)&PlatformGetWindowDpiScaleCallback;
        platformIo.PlatformUpdateWindow = (void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, void>)&PlatformUpdateWindowCallback;

        // cimgui provides ABI-safe trampolines for Platform_GetWindowPos/Size across Win64 MSVC sret and Unix SysV/AAPCS64.
        // Hexa.NET.ImGui 2.2.9 generates a nested fnptr parameter type, so cast through void* to pass our cdecl callback.
        ImGui.PlatformIOSetPlatformGetWindowPos(
            platformIo,
            (delegate*<ImGuiPlatformIO*, delegate*<ImGuiViewport*, Vector2*, void>, void>)(void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, Vector2*, void>)&PlatformGetWindowPosCallback);
        ImGui.PlatformIOSetPlatformGetWindowSize(
            platformIo,
            (delegate*<ImGuiPlatformIO*, delegate*<ImGuiViewport*, Vector2*, void>, void>)(void*)(delegate* unmanaged[Cdecl]<ImGuiViewport*, Vector2*, void>)&PlatformGetWindowSizeCallback);

        ImGuiViewportPtr mainViewport = ImGui.GetMainViewport();
        ViewportPlatformData* mainData = AllocViewportData(mainWindow, s_mainWindowId, mainViewport.Flags, windowOwned: false);
        s_mainViewportData = mainData;
        mainViewport.PlatformUserData = mainData;
        mainViewport.PlatformHandle = (void*)mainWindow;
        mainViewport.PlatformHandleRaw = (void*)GetNativeWindowHandle(mainWindow);

        s_multiViewportEnabled = true;
        UpdateMonitors();
    }

    private static void ClearPlatformViewportCallbacks(ImGuiPlatformIOPtr platformIo)
    {
        if (platformIo.Handle == null)
        {
            return;
        }

        platformIo.PlatformCreateWindow = null;
        platformIo.PlatformDestroyWindow = null;
        platformIo.PlatformShowWindow = null;
        platformIo.PlatformSetWindowPos = null;
        platformIo.PlatformGetWindowPos = null;
        platformIo.PlatformSetWindowSize = null;
        platformIo.PlatformGetWindowSize = null;
        platformIo.PlatformSetWindowFocus = null;
        platformIo.PlatformGetWindowFocus = null;
        platformIo.PlatformGetWindowMinimized = null;
        platformIo.PlatformSetWindowTitle = null;
        platformIo.PlatformSetWindowAlpha = null;
        platformIo.PlatformGetWindowDpiScale = null;
        platformIo.PlatformUpdateWindow = null;
        platformIo.PlatformRenderWindow = null;
        platformIo.PlatformSwapBuffers = null;
    }

    /// <summary>
    /// Refreshes <see cref="ImGuiPlatformIO.Monitors"/> from connected SDL3 displays (bounds, usable work area, and content scale).
    /// Safe to call at startup and automatically triggered on display hotplug/mode-change events.
    /// </summary>
    public static void UpdateMonitors()
    {
        if (ImGui.GetCurrentContext().Handle == null)
        {
            return;
        }

        try
        {
            uint[]? displays = SDL.GetDisplays(out int displayCount);
            if (displays == null || displayCount <= 0)
            {
                return;
            }

            int count = Math.Min(displayCount, displays.Length);
            ImGuiPlatformIOPtr platformIo = ImGui.GetPlatformIO();
            platformIo.Monitors.Resize(0);

            for (int i = 0; i < count; i++)
            {
                uint displayId = displays[i];
                if (!SDL.GetDisplayBounds(displayId, out SDL.Rect bounds))
                {
                    continue;
                }

                if (!SDL.GetDisplayUsableBounds(displayId, out SDL.Rect usable))
                {
                    usable = bounds;
                }

                float dpiScale = SDL.GetDisplayContentScale(displayId);
                if (!float.IsFinite(dpiScale) || dpiScale <= 0.0f)
                {
                    dpiScale = 1.0f;
                }

                var monitor = new ImGuiPlatformMonitor
                {
                    MainPos = new Vector2(bounds.X, bounds.Y),
                    MainSize = new Vector2(bounds.W, bounds.H),
                    WorkPos = new Vector2(usable.X, usable.Y),
                    WorkSize = new Vector2(usable.W, usable.H),
                    DpiScale = dpiScale,
                    PlatformHandle = (void*)(nuint)displayId,
                };
                platformIo.Monitors.PushBack(monitor);
            }

            s_wantUpdateMonitors = false;
        }
        catch
        {
            // Keep existing monitor entries in headless or restricted display environments.
        }
    }

    public static void Shutdown()
    {
        if (s_mouseCaptured)
        {
            try
            {
                SDL.CaptureMouse(false);
            }
            catch
            {
            }

            s_mouseCaptured = false;
        }

        if (ImGui.GetCurrentContext().Handle != null)
        {
            if (s_multiViewportEnabled)
            {
                try
                {
                    ImGui.DestroyPlatformWindows();
                }
                catch
                {
                }
            }

            ImGuiViewportPtr mainViewport = ImGui.GetMainViewport();
            if (mainViewport.Handle != null)
            {
                mainViewport.PlatformUserData = null;
                mainViewport.PlatformHandle = null;
                mainViewport.PlatformHandleRaw = null;
            }

            ImGuiIOPtr io = ImGui.GetIO();
            io.ConfigFlags &= ~ImGuiConfigFlags.ViewportsEnable;
            io.BackendFlags &= ~ImGuiBackendFlags.PlatformHasViewports;

            ImGuiPlatformIOPtr platformIo = ImGui.GetPlatformIO();
            ClearPlatformViewportCallbacks(platformIo);
            platformIo.PlatformGetClipboardTextFn = null;
            platformIo.PlatformSetClipboardTextFn = null;
        }

        CleanupTrackedViewportResources(destroyRemainingSecondaryWindows: true);
        ResetMultiViewportRuntimeFlags();
        s_mainWindow = nint.Zero;
        s_mainWindowId = 0u;

        DestroySystemCursors();
        FreeClipboardBuffer();
    }

    private static void ResetMultiViewportRuntimeFlags()
    {
        s_multiViewportEnabled = false;
        s_mouseWindowId = 0u;
        s_mousePendingLeaveFrame = 0;
        s_mouseButtonsDownMask = 0u;
        s_mouseCaptured = false;
        s_wantUpdateMonitors = false;
        s_anyWindowMovedThisFrame = false;
        s_activeTextInputWindow = nint.Zero;
        s_mainWindowCloseRequested = false;
        s_secondaryWindowCloseRequested = false;
    }

    private static void CleanupTrackedViewportResources(bool destroyRemainingSecondaryWindows)
    {
        if (destroyRemainingSecondaryWindows && s_secondaryWindows.Count > 0)
        {
            foreach (KeyValuePair<uint, nint> kvp in s_secondaryWindows)
            {
                nint win = kvp.Value;
                if (win != nint.Zero && win != s_mainWindow)
                {
                    try
                    {
                        SDL.DestroyWindow(win);
                    }
                    catch
                    {
                    }
                }
            }
        }

        s_secondaryWindows.Clear();

        if (s_allocatedPlatformData.Count > 0)
        {
            foreach (nint rawPtr in s_allocatedPlatformData)
            {
                if (rawPtr != nint.Zero)
                {
                    NativeMemoryTracker.AlignedFree((void*)rawPtr, (nuint)sizeof(ViewportPlatformData));
                }
            }

            s_allocatedPlatformData.Clear();
        }

        s_mainViewportData = null;
    }

    private static ViewportPlatformData* AllocViewportData(
        nint window,
        uint windowId,
        ImGuiViewportFlags initialFlags,
        bool windowOwned)
    {
        ViewportPlatformData* data = (ViewportPlatformData*)NativeMemoryTracker.AlignedAlloc((nuint)sizeof(ViewportPlatformData), 64);
        data->Window = window;
        data->WindowId = windowId;
        data->LastFlags = initialFlags;
        data->IgnoreWindowPosEventFrame = -1;
        data->IgnoreWindowSizeEventFrame = -1;
        data->WindowOwned = (byte)(windowOwned ? 1 : 0);
        s_allocatedPlatformData.Add((nint)data);
        if (windowOwned && window != nint.Zero && windowId != 0u)
        {
            s_secondaryWindows[windowId] = window;
        }

        return data;
    }

    private static void FreeViewportData(ViewportPlatformData* data)
    {
        if (data == null)
        {
            return;
        }

        if (data == s_mainViewportData)
        {
            s_mainViewportData = null;
        }

        nint key = (nint)data;
        if (s_allocatedPlatformData.Remove(key))
        {
            NativeMemoryTracker.AlignedFree(data, (nuint)sizeof(ViewportPlatformData));
        }
    }

    private static nint GetViewportWindowHandle(ImGuiViewport* viewport)
    {
        if (viewport == null)
        {
            return nint.Zero;
        }

        if (viewport->PlatformUserData != null)
        {
            ViewportPlatformData* vd = (ViewportPlatformData*)viewport->PlatformUserData;
            if (vd->Window != nint.Zero)
            {
                return vd->Window;
            }
        }

        return (nint)viewport->PlatformHandle;
    }

    private static uint TryGetWindowId(nint window)
    {
        if (window == nint.Zero)
        {
            return 0u;
        }

        try
        {
            return SDL.GetWindowID(window);
        }
        catch
        {
            return 0u;
        }
    }

    private static nint GetNativeWindowHandle(nint sdlWindow)
    {
        if (sdlWindow == nint.Zero)
        {
            return nint.Zero;
        }

        try
        {
            uint props = SDL.GetWindowProperties(sdlWindow);
            if (props == 0u)
            {
                return nint.Zero;
            }

            if (OperatingSystem.IsWindows())
            {
                return SDL.GetPointerProperty(props, SDL.Props.WindowWin32HWNDPointer, nint.Zero);
            }

            if (OperatingSystem.IsMacOS())
            {
                return SDL.GetPointerProperty(props, SDL.Props.WindowCocoaWindowPointer, nint.Zero);
            }

            if (OperatingSystem.IsLinux())
            {
                long x11Window = SDL.GetNumberProperty(props, SDL.Props.WindowX11WindowNumber, 0L);
                return (nint)x11Window;
            }

            return nint.Zero;
        }
        catch
        {
            return nint.Zero;
        }
    }

    private static bool IsTrackedViewportWindow(nint window)
    {
        if (window == nint.Zero)
        {
            return false;
        }

        if (window == s_mainWindow)
        {
            return true;
        }

        uint id = TryGetWindowId(window);
        if (id != 0u && s_secondaryWindows.ContainsKey(id))
        {
            return true;
        }

        if (ImGui.GetCurrentContext().Handle != null)
        {
            ImGuiViewportPtr vp = ImGui.FindViewportByPlatformHandle((void*)window);
            if (vp.Handle != null)
            {
                return true;
            }
        }

        return false;
    }

    private static ImGuiViewportPtr FindViewportByWindowId(uint windowId)
    {
        if (windowId == 0u || ImGui.GetCurrentContext().Handle == null)
        {
            return default;
        }

        nint win = nint.Zero;
        if (windowId == s_mainWindowId && s_mainWindow != nint.Zero)
        {
            win = s_mainWindow;
        }
        else if (!s_secondaryWindows.TryGetValue(windowId, out win))
        {
            try
            {
                win = SDL.GetWindowFromID(windowId);
            }
            catch
            {
                win = nint.Zero;
            }
        }

        if (win == nint.Zero)
        {
            return default;
        }

        return ImGui.FindViewportByPlatformHandle((void*)win);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformCreateWindowCallback(ImGuiViewport* viewport)
    {
        if (viewport == null)
        {
            return;
        }

        try
        {
            ImGuiViewportFlags flags = viewport->Flags;
            int posX = (int)MathF.Round(viewport->Pos.X);
            int posY = (int)MathF.Round(viewport->Pos.Y);
            int width = Math.Max(1, (int)MathF.Round(viewport->Size.X));
            int height = Math.Max(1, (int)MathF.Round(viewport->Size.Y));

            bool noDecoration = (flags & ImGuiViewportFlags.NoDecoration) != 0;
            bool noTaskBarIcon = (flags & ImGuiViewportFlags.NoTaskBarIcon) != 0;
            bool topMost = (flags & ImGuiViewportFlags.TopMost) != 0;
            bool noFocusOnAppearing = (flags & ImGuiViewportFlags.NoFocusOnAppearing) != 0;
            bool noInputs = (flags & ImGuiViewportFlags.NoInputs) != 0;

            nint parentWindow = nint.Zero;
            if (viewport->ParentViewportId != 0u)
            {
                ImGuiViewportPtr parentVp = ImGui.FindViewportByID(viewport->ParentViewportId);
                if (parentVp.Handle != null && parentVp.PlatformHandle != null)
                {
                    parentWindow = (nint)parentVp.PlatformHandle;
                }
            }

            nint window = nint.Zero;
            uint props = SDL.CreateProperties();
            if (props != 0u)
            {
                try
                {
                    SDL.SetStringProperty(props, SDL.Props.WindowCreateTitleString, "Bring Editor");
                    SDL.SetNumberProperty(props, SDL.Props.WindowCreateXNumber, posX);
                    SDL.SetNumberProperty(props, SDL.Props.WindowCreateYNumber, posY);
                    SDL.SetNumberProperty(props, SDL.Props.WindowCreateWidthNumber, width);
                    SDL.SetNumberProperty(props, SDL.Props.WindowCreateHeightNumber, height);
                    SDL.SetBooleanProperty(props, SDL.Props.WindowCreateHiddenBoolean, true);
                    SDL.SetBooleanProperty(props, SDL.Props.WindowCreateHighPixelDensityBoolean, true);
                    SDL.SetBooleanProperty(props, SDL.Props.WindowCreateBorderlessBoolean, noDecoration);
                    SDL.SetBooleanProperty(props, SDL.Props.WindowCreateResizableBoolean, !noDecoration);
                    SDL.SetBooleanProperty(props, SDL.Props.WindowCreateAlwaysOnTopBoolean, topMost);
                    SDL.SetBooleanProperty(props, SDL.Props.WindowCreateUtilityBoolean, noTaskBarIcon);
                    SDL.SetBooleanProperty(props, SDL.Props.WindowCreateFocusableBoolean, !noFocusOnAppearing && !noInputs);
                    if (parentWindow != nint.Zero)
                    {
                        SDL.SetPointerProperty(props, SDL.Props.WindowCreateParentPointer, parentWindow);
                    }

                    window = SDL.CreateWindowWithProperties(props);
                }
                finally
                {
                    SDL.DestroyProperties(props);
                }
            }
            else
            {
                SDL.WindowFlags sdlFlags = SDL.WindowFlags.Hidden | SDL.WindowFlags.HighPixelDensity;
                if (noDecoration)
                {
                    sdlFlags |= SDL.WindowFlags.Borderless;
                }
                else
                {
                    sdlFlags |= SDL.WindowFlags.Resizable;
                }

                if (noTaskBarIcon)
                {
                    sdlFlags |= SDL.WindowFlags.Utility;
                }

                if (topMost)
                {
                    sdlFlags |= SDL.WindowFlags.AlwaysOnTop;
                }

                if (noFocusOnAppearing || noInputs)
                {
                    sdlFlags |= SDL.WindowFlags.NotFocusable;
                }

                window = SDL.CreateWindow("Bring Editor", width, height, sdlFlags);
                if (window != nint.Zero)
                {
                    SDL.SetWindowPosition(window, posX, posY);
                    if (parentWindow != nint.Zero)
                    {
                        SDL.SetWindowParent(window, parentWindow);
                    }
                }
            }

            if (window == nint.Zero)
            {
                Console.Error.WriteLine($"[BringEditor] SDL_CreateWindow failed for secondary viewport 0x{viewport->ID:X}: {SDL.GetError()}");
                return;
            }

            uint windowId = TryGetWindowId(window);
            ViewportPlatformData* vd = AllocViewportData(window, windowId, flags, windowOwned: true);
            viewport->PlatformUserData = vd;
            viewport->PlatformHandle = (void*)window;
            viewport->PlatformHandleRaw = (void*)GetNativeWindowHandle(window);
        }
        catch
        {
            viewport->PlatformUserData = null;
            viewport->PlatformHandle = null;
            viewport->PlatformHandleRaw = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformDestroyWindowCallback(ImGuiViewport* viewport)
    {
        if (viewport == null)
        {
            return;
        }

        try
        {
            ViewportPlatformData* vd = (ViewportPlatformData*)viewport->PlatformUserData;
            if (vd != null)
            {
                nint win = vd->Window;
                uint winId = vd->WindowId;
                bool owned = vd->WindowOwned != 0;

                if (owned && win != nint.Zero && win != s_mainWindow)
                {
                    if (s_activeTextInputWindow == win)
                    {
                        try
                        {
                            SDL.StopTextInput(win);
                        }
                        catch
                        {
                        }

                        s_activeTextInputWindow = nint.Zero;
                    }

                    if (winId != 0u)
                    {
                        s_secondaryWindows.Remove(winId);
                        if (s_mouseWindowId == winId)
                        {
                            s_mouseWindowId = 0u;
                        }
                    }

                    SDL.DestroyWindow(win);
                }

                FreeViewportData(vd);
            }
        }
        catch
        {
        }
        finally
        {
            viewport->PlatformUserData = null;
            viewport->PlatformHandle = null;
            viewport->PlatformHandleRaw = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformShowWindowCallback(ImGuiViewport* viewport)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return;
            }

            SDL.ShowWindow(win);

            // Re-enable focusability after showing non-focus-stealing windows so user clicks can focus them later.
            if ((viewport->Flags & ImGuiViewportFlags.NoFocusOnAppearing) != 0 &&
                (viewport->Flags & ImGuiViewportFlags.NoInputs) == 0)
            {
                SDL.SetWindowFocusable(win, true);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformSetWindowPosCallback(ImGuiViewport* viewport, Vector2 pos)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return;
            }

            SDL.SetWindowPosition(win, (int)MathF.Round(pos.X), (int)MathF.Round(pos.Y));
            if (viewport != null && viewport->PlatformUserData != null)
            {
                ViewportPlatformData* vd = (ViewportPlatformData*)viewport->PlatformUserData;
                vd->IgnoreWindowPosEventFrame = ImGui.GetFrameCount();
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformGetWindowPosCallback(ImGuiViewport* viewport, Vector2* outPos)
    {
        if (outPos == null)
        {
            return;
        }

        *outPos = Vector2.Zero;
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win != nint.Zero && SDL.GetWindowPosition(win, out int x, out int y))
            {
                *outPos = new Vector2(x, y);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformSetWindowSizeCallback(ImGuiViewport* viewport, Vector2 size)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return;
            }

            int w = Math.Max(1, (int)MathF.Round(size.X));
            int h = Math.Max(1, (int)MathF.Round(size.Y));
            SDL.SetWindowSize(win, w, h);
            if (viewport != null && viewport->PlatformUserData != null)
            {
                ViewportPlatformData* vd = (ViewportPlatformData*)viewport->PlatformUserData;
                vd->IgnoreWindowSizeEventFrame = ImGui.GetFrameCount();
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformGetWindowSizeCallback(ImGuiViewport* viewport, Vector2* outSize)
    {
        if (outSize == null)
        {
            return;
        }

        *outSize = Vector2.Zero;
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win != nint.Zero && SDL.GetWindowSize(win, out int w, out int h))
            {
                *outSize = new Vector2(w, h);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformSetWindowFocusCallback(ImGuiViewport* viewport)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win != nint.Zero)
            {
                SDL.RaiseWindow(win);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PlatformGetWindowFocusCallback(ImGuiViewport* viewport)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return 0;
            }

            return (byte)((SDL.GetWindowFlags(win) & SDL.WindowFlags.InputFocus) != 0 ? 1 : 0);
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PlatformGetWindowMinimizedCallback(ImGuiViewport* viewport)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return 0;
            }

            return (byte)((SDL.GetWindowFlags(win) & SDL.WindowFlags.Minimized) != 0 ? 1 : 0);
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformSetWindowTitleCallback(ImGuiViewport* viewport, byte* title)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return;
            }

            string managed = title != null ? (Marshal.PtrToStringUTF8((nint)title) ?? string.Empty) : string.Empty;
            SDL.SetWindowTitle(win, managed);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformSetWindowAlphaCallback(ImGuiViewport* viewport, float alpha)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return;
            }

            SDL.SetWindowOpacity(win, Math.Clamp(alpha, 0.0f, 1.0f));
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float PlatformGetWindowDpiScaleCallback(ImGuiViewport* viewport)
    {
        try
        {
            nint win = GetViewportWindowHandle(viewport);
            return GetDisplayScale(win);
        }
        catch
        {
            return 1.0f;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PlatformUpdateWindowCallback(ImGuiViewport* viewport)
    {
        if (viewport == null)
        {
            return;
        }

        try
        {
            nint win = GetViewportWindowHandle(viewport);
            if (win == nint.Zero)
            {
                return;
            }

            if (viewport->PlatformUserData != null)
            {
                ViewportPlatformData* vd = (ViewportPlatformData*)viewport->PlatformUserData;
                if (vd->WindowOwned != 0 && win != s_mainWindow && vd->LastFlags != viewport->Flags)
                {
                    ImGuiViewportFlags diff = vd->LastFlags ^ viewport->Flags;
                    if ((diff & ImGuiViewportFlags.NoDecoration) != 0)
                    {
                        bool decorated = (viewport->Flags & ImGuiViewportFlags.NoDecoration) == 0;
                        SDL.SetWindowBordered(win, decorated);
                        SDL.SetWindowResizable(win, decorated);
                    }

                    if ((diff & ImGuiViewportFlags.TopMost) != 0)
                    {
                        SDL.SetWindowAlwaysOnTop(win, (viewport->Flags & ImGuiViewportFlags.TopMost) != 0);
                    }

                    if ((diff & ImGuiViewportFlags.NoInputs) != 0)
                    {
                        SDL.SetWindowFocusable(win, (viewport->Flags & ImGuiViewportFlags.NoInputs) == 0);
                    }

                    vd->LastFlags = viewport->Flags;
                }
            }

            if (SDL.GetWindowSize(win, out int lw, out int lh) &&
                SDL.GetWindowSizeInPixels(win, out int pw, out int ph) &&
                lw > 0 && lh > 0 && pw > 0 && ph > 0)
            {
                viewport->FramebufferScale = new Vector2((float)pw / lw, (float)ph / lh);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Queries SDL3's display content scale for <paramref name="window"/>, safely clamped to <c>1.0..3.0</c>
    /// (falling back to <c>1.0</c> in headless mode or when <paramref name="window"/> is null).
    /// </summary>
    public static float GetDisplayScale(nint window)
    {
        if (window == nint.Zero)
        {
            return 1.0f;
        }

        try
        {
            float scale = SDL.GetWindowDisplayScale(window);
            if (!float.IsFinite(scale) || scale <= 0.0f)
            {
                return 1.0f;
            }

            return Math.Clamp(scale, 1.0f, 3.0f);
        }
        catch
        {
            return 1.0f;
        }
    }

    /// <summary>
    /// Syncs the OS mouse cursor with Dear ImGui's requested <see cref="ImGui.GetMouseCursor"/> shape
    /// using cached SDL3 system cursors. Safely no-ops in headless mode or when <paramref name="window"/> is null.
    /// </summary>
    public static void UpdateMouseCursor(nint window)
    {
        if (window == nint.Zero || ImGui.GetCurrentContext().Handle == null)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        if ((io.ConfigFlags & ImGuiConfigFlags.NoMouseCursorChange) != 0)
        {
            return;
        }

        ImGuiMouseCursor requested = ImGui.GetMouseCursor();
        if (requested == ImGuiMouseCursor.None || io.MouseDrawCursor)
        {
            if (!s_cursorHiddenByImGui)
            {
                SDL.HideCursor();
                s_cursorHiddenByImGui = true;
                s_lastAppliedCursor = ImGuiMouseCursor.None;
            }

            return;
        }

        EnsureSystemCursorsCreated();

        if (s_cursorHiddenByImGui)
        {
            SDL.ShowCursor();
            s_cursorHiddenByImGui = false;
        }

        if (requested == s_lastAppliedCursor)
        {
            return;
        }

        int idx = (int)requested;
        nint handle = (uint)idx < (uint)s_systemCursors.Length ? s_systemCursors[idx] : nint.Zero;
        if (handle == nint.Zero && (uint)ImGuiMouseCursor.Arrow < (uint)s_systemCursors.Length)
        {
            handle = s_systemCursors[(int)ImGuiMouseCursor.Arrow];
        }

        if (handle != nint.Zero)
        {
            SDL.SetCursor(handle);
        }

        s_lastAppliedCursor = requested;
    }

    private static void EnsureSystemCursorsCreated()
    {
        if (s_cursorsInitialized)
        {
            return;
        }

        s_cursorsInitialized = true;
        TryCreateCursor(ImGuiMouseCursor.Arrow, SDL.SystemCursor.Default);
        TryCreateCursor(ImGuiMouseCursor.TextInput, SDL.SystemCursor.Text);
        TryCreateCursor(ImGuiMouseCursor.ResizeAll, SDL.SystemCursor.Move);
        TryCreateCursor(ImGuiMouseCursor.ResizeNs, SDL.SystemCursor.NSResize);
        TryCreateCursor(ImGuiMouseCursor.ResizeEw, SDL.SystemCursor.EWResize);
        TryCreateCursor(ImGuiMouseCursor.ResizeNesw, SDL.SystemCursor.NESWResize);
        TryCreateCursor(ImGuiMouseCursor.ResizeNwse, SDL.SystemCursor.NWSEResize);
        TryCreateCursor(ImGuiMouseCursor.Hand, SDL.SystemCursor.Pointer);
        TryCreateCursor(ImGuiMouseCursor.Wait, SDL.SystemCursor.Wait);
        TryCreateCursor(ImGuiMouseCursor.Progress, SDL.SystemCursor.Progress);
        TryCreateCursor(ImGuiMouseCursor.NotAllowed, SDL.SystemCursor.NotAllowed);
    }

    private static void TryCreateCursor(ImGuiMouseCursor cursor, SDL.SystemCursor sdlCursor)
    {
        int idx = (int)cursor;
        if ((uint)idx >= (uint)s_systemCursors.Length)
        {
            return;
        }

        try
        {
            s_systemCursors[idx] = SDL.CreateSystemCursor(sdlCursor);
        }
        catch
        {
            s_systemCursors[idx] = nint.Zero;
        }
    }

    private static void DestroySystemCursors()
    {
        if (s_cursorsInitialized)
        {
            for (int i = 0; i < s_systemCursors.Length; i++)
            {
                if (s_systemCursors[i] != nint.Zero)
                {
                    try
                    {
                        SDL.DestroyCursor(s_systemCursors[i]);
                    }
                    catch
                    {
                    }

                    s_systemCursors[i] = nint.Zero;
                }
            }

            s_cursorsInitialized = false;
        }

        s_lastAppliedCursor = (ImGuiMouseCursor)(-2);
        s_cursorHiddenByImGui = false;
    }

    internal static byte* StoreClipboardUtf8(string? text)
    {
        FreeClipboardBuffer();
        if (string.IsNullOrEmpty(text))
        {
            s_clipboardUtf8ByteCount = 1;
            s_clipboardUtf8Buffer = (byte*)NativeMemoryTracker.AlignedAlloc(s_clipboardUtf8ByteCount, 64);
            s_clipboardUtf8Buffer[0] = 0;
            return s_clipboardUtf8Buffer;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        nuint allocBytes = (nuint)(maxBytes + 1);
        byte* buf = (byte*)NativeMemoryTracker.AlignedAlloc(allocBytes, 64);
        int written = Encoding.UTF8.GetBytes(text, new Span<byte>(buf, maxBytes));
        buf[written] = 0;
        s_clipboardUtf8Buffer = buf;
        s_clipboardUtf8ByteCount = allocBytes;
        return s_clipboardUtf8Buffer;
    }

    public static void FreeClipboardBuffer()
    {
        if (s_clipboardUtf8Buffer != null)
        {
            NativeMemoryTracker.AlignedFree(s_clipboardUtf8Buffer, s_clipboardUtf8ByteCount);
            s_clipboardUtf8Buffer = null;
            s_clipboardUtf8ByteCount = 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte* GetClipboardTextCallback(ImGuiContext* ctx)
    {
        try
        {
            string text = SDL.GetClipboardText();
            return StoreClipboardUtf8(text);
        }
        catch
        {
            return StoreClipboardUtf8(string.Empty);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetClipboardTextCallback(ImGuiContext* ctx, byte* text)
    {
        try
        {
            string managed = text != null ? (Marshal.PtrToStringUTF8((nint)text) ?? string.Empty) : string.Empty;
            SDL.SetClipboardText(managed);
        }
        catch
        {
        }
    }

    public static void BeginFrame(
        ref PlatformWindow win,
        float dt,
        bool allowTextInputSync = true,
        bool forceOffscreenDimensions = false,
        int offscreenWidth = 1280,
        int offscreenHeight = 720,
        bool extraWantTextInput = false)
    {
        ResetFrameCloseFlags();

        ImGuiIOPtr io = ImGui.GetIO();
        if (forceOffscreenDimensions)
        {
            int ow = offscreenWidth > 0 ? offscreenWidth : 1280;
            int oh = offscreenHeight > 0 ? offscreenHeight : 720;
            io.DisplaySize = new Vector2(ow, oh);
            io.DisplayFramebufferScale = Vector2.One;
        }
        else
        {
            int lw = win.LogicalWidth > 0 ? win.LogicalWidth : (win.Width > 0 ? win.Width : 1280);
            int lh = win.LogicalHeight > 0 ? win.LogicalHeight : (win.Height > 0 ? win.Height : 720);
            int pw = win.PixelWidth > 0 ? win.PixelWidth : lw;
            int ph = win.PixelHeight > 0 ? win.PixelHeight : lh;

            io.DisplaySize = new Vector2(lw, lh);
            io.DisplayFramebufferScale = new Vector2((float)pw / lw, (float)ph / lh);

            if (win.Window != nint.Zero && s_mainWindow != win.Window)
            {
                s_mainWindow = win.Window;
                s_mainWindowId = TryGetWindowId(win.Window);
                if (s_multiViewportEnabled)
                {
                    ImGuiViewportPtr mainViewport = ImGui.GetMainViewport();
                    if (mainViewport.Handle != null)
                    {
                        mainViewport.PlatformHandle = (void*)win.Window;
                        mainViewport.PlatformHandleRaw = (void*)GetNativeWindowHandle(win.Window);
                    }

                    if (s_mainViewportData != null)
                    {
                        s_mainViewportData->Window = win.Window;
                        s_mainViewportData->WindowId = s_mainWindowId;
                    }
                }
            }

            if (s_multiViewportEnabled && (io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0)
            {
                if (s_wantUpdateMonitors)
                {
                    UpdateMonitors();
                }

                UpdateMultiViewportMouseData(io);
            }
        }

        s_anyWindowMovedThisFrame = false;
        io.DeltaTime = dt > 1e-5f ? dt : (1f / 60f);

        SyncTextInputState(ref win, allowTextInputSync, extraWantTextInput);
    }

    private static void UpdateMultiViewportMouseData(ImGuiIOPtr io)
    {
        try
        {
            SDL.MouseButtonFlags globalButtons = SDL.GetGlobalMouseState(out float globalX, out float globalY);
            if (globalButtons == 0 && s_mouseCaptured)
            {
                SDL.CaptureMouse(false);
                s_mouseCaptured = false;
                s_mouseButtonsDownMask = 0u;
            }

            nint focusedWindow = SDL.GetKeyboardFocus();
            bool isAppFocused = focusedWindow != nint.Zero && IsTrackedViewportWindow(focusedWindow);

            if (s_mousePendingLeaveFrame > 0)
            {
                s_mousePendingLeaveFrame--;
                if (s_mousePendingLeaveFrame == 0)
                {
                    s_mouseWindowId = 0u;
                    if (!isAppFocused && globalButtons == 0)
                    {
                        io.AddMousePosEvent(-float.MaxValue, -float.MaxValue);
                    }
                }
            }

            if (isAppFocused && io.WantSetMousePos)
            {
                SDL.WarpMouseGlobal(io.MousePos.X, io.MousePos.Y);
            }

            if ((isAppFocused && s_mouseWindowId == 0u) ||
                (isAppFocused && globalButtons != 0 && !s_mouseCaptured) ||
                (isAppFocused && s_anyWindowMovedThisFrame))
            {
                io.AddMousePosEvent(globalX, globalY);
            }
        }
        catch
        {
        }
    }

    public static void EndFrame(
        ref PlatformWindow win,
        bool allowTextInputSync = true,
        bool extraWantTextInput = false)
    {
        SyncTextInputState(ref win, allowTextInputSync, extraWantTextInput);
        if (allowTextInputSync && win.Window != nint.Zero)
        {
            UpdateMouseCursor(win.Window);
        }
    }

    internal static bool ComputeDesiredTextInputActive(bool imguiWantTextInput, bool extraWantTextInput)
    {
        return imguiWantTextInput || extraWantTextInput;
    }

    public static void SyncTextInputState(
        ref PlatformWindow win,
        bool allowTextInputSync = true,
        bool extraWantTextInput = false)
    {
        if (!allowTextInputSync || win.Window == nint.Zero)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        bool wantText = ComputeDesiredTextInputActive(io.WantTextInput, extraWantTextInput);

        nint targetWin = win.Window;
        if (s_multiViewportEnabled)
        {
            try
            {
                nint focused = SDL.GetKeyboardFocus();
                if (focused != nint.Zero && IsTrackedViewportWindow(focused))
                {
                    targetWin = focused;
                }
            }
            catch
            {
                targetWin = win.Window;
            }
        }

        if (s_activeTextInputWindow != nint.Zero && s_activeTextInputWindow != targetWin)
        {
            if (s_activeTextInputWindow == win.Window)
            {
                if (SDL.TextInputActive(win.Window))
                {
                    PlatformSystem.StopTextInput(ref win);
                }
            }
            else if (IsTrackedViewportWindow(s_activeTextInputWindow))
            {
                try
                {
                    if (SDL.TextInputActive(s_activeTextInputWindow))
                    {
                        SDL.StopTextInput(s_activeTextInputWindow);
                    }
                }
                catch
                {
                }
            }

            s_activeTextInputWindow = nint.Zero;
        }

        if (targetWin == win.Window)
        {
            bool active = SDL.TextInputActive(win.Window);
            win.TextInputActive = (byte)(active ? 1 : 0);
            if (wantText && !active)
            {
                PlatformSystem.StartTextInput(ref win);
                s_activeTextInputWindow = win.Window;
            }
            else if (!wantText && active)
            {
                PlatformSystem.StopTextInput(ref win);
                s_activeTextInputWindow = nint.Zero;
            }
            else if (wantText && active)
            {
                s_activeTextInputWindow = win.Window;
            }
        }
        else
        {
            bool active = SDL.TextInputActive(targetWin);
            if (wantText && !active)
            {
                if (SDL.StartTextInput(targetWin))
                {
                    s_activeTextInputWindow = targetWin;
                }
            }
            else if (!wantText && active)
            {
                SDL.StopTextInput(targetWin);
                s_activeTextInputWindow = nint.Zero;
            }
            else if (wantText && active)
            {
                s_activeTextInputWindow = targetWin;
            }
        }
    }

    public static void OnRawSdlEvent(in SDL.Event ev, void* userData)
    {
        if (userData != null)
        {
            ImGuiSdl3InputBridgeData* data = (ImGuiSdl3InputBridgeData*)userData;
            if (data->Enabled == 0)
            {
                return;
            }

            if (s_mainWindow == nint.Zero && data->Window != nint.Zero)
            {
                s_mainWindow = data->Window;
                s_mainWindowId = TryGetWindowId(data->Window);
            }
        }

        if (ImGui.GetCurrentContext().Handle == null)
        {
            return;
        }

        ImGuiIOPtr io = ImGui.GetIO();
        bool viewportsActive = s_multiViewportEnabled && (io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0;
        SDL.EventType type = (SDL.EventType)ev.Type;
        switch (type)
        {
            case SDL.EventType.MouseMotion:
            {
                float mx = ev.Motion.X;
                float my = ev.Motion.Y;
                if (viewportsActive)
                {
                    s_mouseWindowId = ev.Motion.WindowID;
                    s_mousePendingLeaveFrame = 0;

                    nint motionWin = SDL.GetWindowFromID(ev.Motion.WindowID);
                    if (motionWin != nint.Zero && SDL.GetWindowPosition(motionWin, out int wx, out int wy))
                    {
                        mx += wx;
                        my += wy;
                    }
                }

                io.AddMousePosEvent(mx, my);
                break;
            }

            case SDL.EventType.WindowMouseEnter:
                s_mouseWindowId = ev.Window.WindowID;
                s_mousePendingLeaveFrame = 0;
                break;

            case SDL.EventType.WindowMouseLeave:
                if (viewportsActive)
                {
                    if (s_mouseWindowId == ev.Window.WindowID)
                    {
                        s_mousePendingLeaveFrame = 2;
                    }
                }
                else if (s_mouseWindowId == 0u || s_mouseWindowId == ev.Window.WindowID)
                {
                    s_mouseWindowId = 0u;
                    io.AddMousePosEvent(-float.MaxValue, -float.MaxValue);
                }

                break;

            case SDL.EventType.MouseButtonDown:
            case SDL.EventType.MouseButtonUp:
            {
                int btn = MapMouseButton(ev.Button.Button);
                if (btn >= 0)
                {
                    bool isDown = type == SDL.EventType.MouseButtonDown;
                    io.AddMouseButtonEvent(btn, isDown);
                    if (isDown)
                    {
                        s_mouseButtonsDownMask |= 1u << btn;
                        if (viewportsActive && !s_mouseCaptured)
                        {
                            s_mouseCaptured = SDL.CaptureMouse(true);
                        }
                    }
                    else
                    {
                        s_mouseButtonsDownMask &= ~(1u << btn);
                        if (viewportsActive && s_mouseCaptured && s_mouseButtonsDownMask == 0u)
                        {
                            SDL.CaptureMouse(false);
                            s_mouseCaptured = false;
                        }
                    }
                }

                break;
            }

            case SDL.EventType.MouseWheel:
            {
                float wx = ev.Wheel.X;
                float wy = ev.Wheel.Y;
                if (ev.Wheel.Direction == SDL.MouseWheelDirection.Flipped)
                {
                    wx = -wx;
                    wy = -wy;
                }

                io.AddMouseWheelEvent(wx, wy);
                break;
            }

            case SDL.EventType.KeyDown:
            case SDL.EventType.KeyUp:
            {
                UpdateKeyModifiers(io, ev.Key.Mod);
                ImGuiKey key = MapKeyEvent(ev.Key.Key, ev.Key.Scancode);
                if (key != ImGuiKey.None)
                {
                    io.AddKeyEvent(key, type == SDL.EventType.KeyDown);
                }

                break;
            }

            case SDL.EventType.TextInput:
                if (ev.Text.Text != nint.Zero)
                {
                    io.AddInputCharactersUTF8((byte*)ev.Text.Text);
                }

                break;

            case SDL.EventType.WindowFocusGained:
                if (!viewportsActive ||
                    ev.Window.WindowID == s_mainWindowId ||
                    FindViewportByWindowId(ev.Window.WindowID).Handle != null)
                {
                    io.AddFocusEvent(true);
                }

                break;

            case SDL.EventType.WindowFocusLost:
                if (!viewportsActive ||
                    ev.Window.WindowID == s_mainWindowId ||
                    FindViewportByWindowId(ev.Window.WindowID).Handle != null)
                {
                    io.AddFocusEvent(false);
                }

                break;

            case SDL.EventType.WindowCloseRequested:
            {
                if (viewportsActive && ev.Window.WindowID != s_mainWindowId)
                {
                    ImGuiViewportPtr vp = FindViewportByWindowId(ev.Window.WindowID);
                    if (vp.Handle != null)
                    {
                        vp.PlatformRequestClose = true;
                        s_secondaryWindowCloseRequested = true;
                        break;
                    }
                }

                if (s_mainWindowId == 0u || ev.Window.WindowID == s_mainWindowId)
                {
                    s_mainWindowCloseRequested = true;
                }

                break;
            }

            case SDL.EventType.WindowMoved:
                if (viewportsActive)
                {
                    ImGuiViewportPtr vp = FindViewportByWindowId(ev.Window.WindowID);
                    if (vp.Handle != null)
                    {
                        ViewportPlatformData* vd = (ViewportPlatformData*)vp.PlatformUserData;
                        bool ignore = vd != null &&
                                      vd->IgnoreWindowPosEventFrame >= 0 &&
                                      ImGui.GetFrameCount() <= vd->IgnoreWindowPosEventFrame + 1;
                        if (!ignore)
                        {
                            vp.PlatformRequestMove = true;
                        }
                    }

                    s_anyWindowMovedThisFrame = true;
                }

                break;

            case SDL.EventType.WindowResized:
            case SDL.EventType.WindowPixelSizeChanged:
                if (viewportsActive)
                {
                    ImGuiViewportPtr vp = FindViewportByWindowId(ev.Window.WindowID);
                    if (vp.Handle != null)
                    {
                        ViewportPlatformData* vd = (ViewportPlatformData*)vp.PlatformUserData;
                        bool ignore = vd != null &&
                                      vd->IgnoreWindowSizeEventFrame >= 0 &&
                                      ImGui.GetFrameCount() <= vd->IgnoreWindowSizeEventFrame + 1;
                        if (!ignore)
                        {
                            vp.PlatformRequestResize = true;
                        }
                    }
                }

                break;

            case SDL.EventType.DisplayAdded:
            case SDL.EventType.DisplayRemoved:
            case SDL.EventType.DisplayMoved:
            case SDL.EventType.DisplayDesktopModeChanged:
            case SDL.EventType.DisplayCurrentModeChanged:
            case SDL.EventType.DisplayContentScaleChanged:
            case SDL.EventType.UsableBoundsChanged:
                if (viewportsActive)
                {
                    s_wantUpdateMonitors = true;
                }

                break;

            case SDL.EventType.Quit:
                s_mainWindowCloseRequested = true;
                break;
        }
    }

    private static int MapMouseButton(byte sdlButton) => sdlButton switch
    {
        1 => 0, // Left
        3 => 1, // Right
        2 => 2, // Middle
        4 => 3, // X1
        5 => 4, // X2
        _ => -1,
    };

    private static void UpdateKeyModifiers(ImGuiIOPtr io, SDL.Keymod mod)
    {
        io.AddKeyEvent(ImGuiKey.ModCtrl, (mod & SDL.Keymod.Ctrl) != 0);
        io.AddKeyEvent(ImGuiKey.ModShift, (mod & SDL.Keymod.Shift) != 0);
        io.AddKeyEvent(ImGuiKey.ModAlt, (mod & SDL.Keymod.Alt) != 0);
        io.AddKeyEvent(ImGuiKey.ModSuper, (mod & SDL.Keymod.GUI) != 0);
    }

    /// <summary>
    /// Maps an SDL3 keyboard event to <see cref="ImGuiKey"/> following Dear ImGui's SDL3 backend order:
    /// keypad physical scancodes first (independent of NumLock translation), then layout-aware keycode
    /// (for international Ctrl+A/C/V/X/Z/Y and punctuation), falling back to physical scancode.
    /// </summary>
    internal static ImGuiKey MapKeyEvent(SDL.Keycode keycode, SDL.Scancode scancode)
    {
        ImGuiKey keypadKey = scancode switch
        {
            SDL.Scancode.Kp0 => ImGuiKey.Keypad0,
            SDL.Scancode.Kp1 => ImGuiKey.Keypad1,
            SDL.Scancode.Kp2 => ImGuiKey.Keypad2,
            SDL.Scancode.Kp3 => ImGuiKey.Keypad3,
            SDL.Scancode.Kp4 => ImGuiKey.Keypad4,
            SDL.Scancode.Kp5 => ImGuiKey.Keypad5,
            SDL.Scancode.Kp6 => ImGuiKey.Keypad6,
            SDL.Scancode.Kp7 => ImGuiKey.Keypad7,
            SDL.Scancode.Kp8 => ImGuiKey.Keypad8,
            SDL.Scancode.Kp9 => ImGuiKey.Keypad9,
            SDL.Scancode.KpPeriod => ImGuiKey.KeypadDecimal,
            SDL.Scancode.KpComma => ImGuiKey.KeypadDecimal,
            SDL.Scancode.DecimalSeparator => ImGuiKey.KeypadDecimal,
            SDL.Scancode.KpDivide => ImGuiKey.KeypadDivide,
            SDL.Scancode.KpMultiply => ImGuiKey.KeypadMultiply,
            SDL.Scancode.KpMinus => ImGuiKey.KeypadSubtract,
            SDL.Scancode.KpPlus => ImGuiKey.KeypadAdd,
            SDL.Scancode.KpEnter => ImGuiKey.KeypadEnter,
            SDL.Scancode.KpEquals => ImGuiKey.KeypadEqual,
            SDL.Scancode.KpEqualsAs400 => ImGuiKey.KeypadEqual,
            SDL.Scancode.Return2 => ImGuiKey.Enter,
            SDL.Scancode.NumLockClear => ImGuiKey.NumLock,
            _ => ImGuiKey.None,
        };
        if (keypadKey != ImGuiKey.None)
        {
            return keypadKey;
        }

        ImGuiKey mappedKeycode = MapKeycode(keycode);
        if (mappedKeycode != ImGuiKey.None)
        {
            return mappedKeycode;
        }

        return MapScancode(scancode);
    }

    internal static ImGuiKey MapKeycode(SDL.Keycode keycode) => keycode switch
    {
        SDL.Keycode.Tab => ImGuiKey.Tab,
        SDL.Keycode.Left => ImGuiKey.LeftArrow,
        SDL.Keycode.Right => ImGuiKey.RightArrow,
        SDL.Keycode.Up => ImGuiKey.UpArrow,
        SDL.Keycode.Down => ImGuiKey.DownArrow,
        SDL.Keycode.Pageup => ImGuiKey.PageUp,
        SDL.Keycode.Pagedown => ImGuiKey.PageDown,
        SDL.Keycode.Home => ImGuiKey.Home,
        SDL.Keycode.End => ImGuiKey.End,
        SDL.Keycode.Insert => ImGuiKey.Insert,
        SDL.Keycode.Delete => ImGuiKey.Delete,
        SDL.Keycode.Backspace => ImGuiKey.Backspace,
        SDL.Keycode.Space => ImGuiKey.Space,
        SDL.Keycode.Return => ImGuiKey.Enter,
        SDL.Keycode.Return2 => ImGuiKey.Enter,
        SDL.Keycode.Escape => ImGuiKey.Escape,
        SDL.Keycode.Apostrophe => ImGuiKey.Apostrophe,
        SDL.Keycode.Comma => ImGuiKey.Comma,
        SDL.Keycode.Minus => ImGuiKey.Minus,
        SDL.Keycode.Period => ImGuiKey.Period,
        SDL.Keycode.Slash => ImGuiKey.Slash,
        SDL.Keycode.Semicolon => ImGuiKey.Semicolon,
        SDL.Keycode.Equals => ImGuiKey.Equal,
        SDL.Keycode.LeftBracket => ImGuiKey.LeftBracket,
        SDL.Keycode.Backslash => ImGuiKey.Backslash,
        SDL.Keycode.RightBracket => ImGuiKey.RightBracket,
        SDL.Keycode.Grave => ImGuiKey.GraveAccent,
        SDL.Keycode.Capslock => ImGuiKey.CapsLock,
        SDL.Keycode.ScrollLock => ImGuiKey.ScrollLock,
        SDL.Keycode.NumLockClear => ImGuiKey.NumLock,
        SDL.Keycode.PrintScreen => ImGuiKey.PrintScreen,
        SDL.Keycode.Pause => ImGuiKey.Pause,
        SDL.Keycode.Kp0 => ImGuiKey.Keypad0,
        SDL.Keycode.Kp1 => ImGuiKey.Keypad1,
        SDL.Keycode.Kp2 => ImGuiKey.Keypad2,
        SDL.Keycode.Kp3 => ImGuiKey.Keypad3,
        SDL.Keycode.Kp4 => ImGuiKey.Keypad4,
        SDL.Keycode.Kp5 => ImGuiKey.Keypad5,
        SDL.Keycode.Kp6 => ImGuiKey.Keypad6,
        SDL.Keycode.Kp7 => ImGuiKey.Keypad7,
        SDL.Keycode.Kp8 => ImGuiKey.Keypad8,
        SDL.Keycode.Kp9 => ImGuiKey.Keypad9,
        SDL.Keycode.KpPeriod => ImGuiKey.KeypadDecimal,
        SDL.Keycode.KpComma => ImGuiKey.KeypadDecimal,
        SDL.Keycode.KpDivide => ImGuiKey.KeypadDivide,
        SDL.Keycode.KpMultiply => ImGuiKey.KeypadMultiply,
        SDL.Keycode.KpMinus => ImGuiKey.KeypadSubtract,
        SDL.Keycode.KpPlus => ImGuiKey.KeypadAdd,
        SDL.Keycode.KpEnter => ImGuiKey.KeypadEnter,
        SDL.Keycode.KpEquals => ImGuiKey.KeypadEqual,
        SDL.Keycode.LCtrl => ImGuiKey.LeftCtrl,
        SDL.Keycode.LShift => ImGuiKey.LeftShift,
        SDL.Keycode.LAlt => ImGuiKey.LeftAlt,
        SDL.Keycode.LGUI => ImGuiKey.LeftSuper,
        SDL.Keycode.RCtrl => ImGuiKey.RightCtrl,
        SDL.Keycode.RShift => ImGuiKey.RightShift,
        SDL.Keycode.RAlt => ImGuiKey.RightAlt,
        SDL.Keycode.RGUI => ImGuiKey.RightSuper,
        SDL.Keycode.Application => ImGuiKey.Menu,
        SDL.Keycode.Alpha0 => ImGuiKey.Key0,
        SDL.Keycode.Alpha1 => ImGuiKey.Key1,
        SDL.Keycode.Alpha2 => ImGuiKey.Key2,
        SDL.Keycode.Alpha3 => ImGuiKey.Key3,
        SDL.Keycode.Alpha4 => ImGuiKey.Key4,
        SDL.Keycode.Alpha5 => ImGuiKey.Key5,
        SDL.Keycode.Alpha6 => ImGuiKey.Key6,
        SDL.Keycode.Alpha7 => ImGuiKey.Key7,
        SDL.Keycode.Alpha8 => ImGuiKey.Key8,
        SDL.Keycode.Alpha9 => ImGuiKey.Key9,
        SDL.Keycode.A => ImGuiKey.A,
        SDL.Keycode.B => ImGuiKey.B,
        SDL.Keycode.C => ImGuiKey.C,
        SDL.Keycode.D => ImGuiKey.D,
        SDL.Keycode.E => ImGuiKey.E,
        SDL.Keycode.F => ImGuiKey.F,
        SDL.Keycode.G => ImGuiKey.G,
        SDL.Keycode.H => ImGuiKey.H,
        SDL.Keycode.I => ImGuiKey.I,
        SDL.Keycode.J => ImGuiKey.J,
        SDL.Keycode.K => ImGuiKey.K,
        SDL.Keycode.L => ImGuiKey.L,
        SDL.Keycode.M => ImGuiKey.M,
        SDL.Keycode.N => ImGuiKey.N,
        SDL.Keycode.O => ImGuiKey.O,
        SDL.Keycode.P => ImGuiKey.P,
        SDL.Keycode.Q => ImGuiKey.Q,
        SDL.Keycode.R => ImGuiKey.R,
        SDL.Keycode.S => ImGuiKey.S,
        SDL.Keycode.T => ImGuiKey.T,
        SDL.Keycode.U => ImGuiKey.U,
        SDL.Keycode.V => ImGuiKey.V,
        SDL.Keycode.W => ImGuiKey.W,
        SDL.Keycode.X => ImGuiKey.X,
        SDL.Keycode.Y => ImGuiKey.Y,
        SDL.Keycode.Z => ImGuiKey.Z,
        SDL.Keycode.F1 => ImGuiKey.F1,
        SDL.Keycode.F2 => ImGuiKey.F2,
        SDL.Keycode.F3 => ImGuiKey.F3,
        SDL.Keycode.F4 => ImGuiKey.F4,
        SDL.Keycode.F5 => ImGuiKey.F5,
        SDL.Keycode.F6 => ImGuiKey.F6,
        SDL.Keycode.F7 => ImGuiKey.F7,
        SDL.Keycode.F8 => ImGuiKey.F8,
        SDL.Keycode.F9 => ImGuiKey.F9,
        SDL.Keycode.F10 => ImGuiKey.F10,
        SDL.Keycode.F11 => ImGuiKey.F11,
        SDL.Keycode.F12 => ImGuiKey.F12,
        _ => ImGuiKey.None,
    };

    internal static ImGuiKey MapScancode(SDL.Scancode scancode) => scancode switch
    {
        SDL.Scancode.Tab => ImGuiKey.Tab,
        SDL.Scancode.Left => ImGuiKey.LeftArrow,
        SDL.Scancode.Right => ImGuiKey.RightArrow,
        SDL.Scancode.Up => ImGuiKey.UpArrow,
        SDL.Scancode.Down => ImGuiKey.DownArrow,
        SDL.Scancode.Pageup => ImGuiKey.PageUp,
        SDL.Scancode.Pagedown => ImGuiKey.PageDown,
        SDL.Scancode.Home => ImGuiKey.Home,
        SDL.Scancode.End => ImGuiKey.End,
        SDL.Scancode.Insert => ImGuiKey.Insert,
        SDL.Scancode.Delete => ImGuiKey.Delete,
        SDL.Scancode.Backspace => ImGuiKey.Backspace,
        SDL.Scancode.Space => ImGuiKey.Space,
        SDL.Scancode.Return => ImGuiKey.Enter,
        SDL.Scancode.Return2 => ImGuiKey.Enter,
        SDL.Scancode.Escape => ImGuiKey.Escape,
        SDL.Scancode.Apostrophe => ImGuiKey.Apostrophe,
        SDL.Scancode.Comma => ImGuiKey.Comma,
        SDL.Scancode.Minus => ImGuiKey.Minus,
        SDL.Scancode.Period => ImGuiKey.Period,
        SDL.Scancode.Slash => ImGuiKey.Slash,
        SDL.Scancode.Semicolon => ImGuiKey.Semicolon,
        SDL.Scancode.Equals => ImGuiKey.Equal,
        SDL.Scancode.Leftbracket => ImGuiKey.LeftBracket,
        SDL.Scancode.Backslash => ImGuiKey.Backslash,
        SDL.Scancode.Rightbracket => ImGuiKey.RightBracket,
        SDL.Scancode.Grave => ImGuiKey.GraveAccent,
        SDL.Scancode.Capslock => ImGuiKey.CapsLock,
        SDL.Scancode.Scrolllock => ImGuiKey.ScrollLock,
        SDL.Scancode.NumLockClear => ImGuiKey.NumLock,
        SDL.Scancode.Printscreen => ImGuiKey.PrintScreen,
        SDL.Scancode.Pause => ImGuiKey.Pause,
        SDL.Scancode.Kp0 => ImGuiKey.Keypad0,
        SDL.Scancode.Kp1 => ImGuiKey.Keypad1,
        SDL.Scancode.Kp2 => ImGuiKey.Keypad2,
        SDL.Scancode.Kp3 => ImGuiKey.Keypad3,
        SDL.Scancode.Kp4 => ImGuiKey.Keypad4,
        SDL.Scancode.Kp5 => ImGuiKey.Keypad5,
        SDL.Scancode.Kp6 => ImGuiKey.Keypad6,
        SDL.Scancode.Kp7 => ImGuiKey.Keypad7,
        SDL.Scancode.Kp8 => ImGuiKey.Keypad8,
        SDL.Scancode.Kp9 => ImGuiKey.Keypad9,
        SDL.Scancode.KpPeriod => ImGuiKey.KeypadDecimal,
        SDL.Scancode.KpComma => ImGuiKey.KeypadDecimal,
        SDL.Scancode.DecimalSeparator => ImGuiKey.KeypadDecimal,
        SDL.Scancode.KpDivide => ImGuiKey.KeypadDivide,
        SDL.Scancode.KpMultiply => ImGuiKey.KeypadMultiply,
        SDL.Scancode.KpMinus => ImGuiKey.KeypadSubtract,
        SDL.Scancode.KpPlus => ImGuiKey.KeypadAdd,
        SDL.Scancode.KpEnter => ImGuiKey.KeypadEnter,
        SDL.Scancode.KpEquals => ImGuiKey.KeypadEqual,
        SDL.Scancode.KpEqualsAs400 => ImGuiKey.KeypadEqual,
        SDL.Scancode.LCtrl => ImGuiKey.LeftCtrl,
        SDL.Scancode.LShift => ImGuiKey.LeftShift,
        SDL.Scancode.LAlt => ImGuiKey.LeftAlt,
        SDL.Scancode.LGUI => ImGuiKey.LeftSuper,
        SDL.Scancode.RCtrl => ImGuiKey.RightCtrl,
        SDL.Scancode.RShift => ImGuiKey.RightShift,
        SDL.Scancode.RAlt => ImGuiKey.RightAlt,
        SDL.Scancode.RGUI => ImGuiKey.RightSuper,
        SDL.Scancode.Application => ImGuiKey.Menu,
        SDL.Scancode.Alpha0 => ImGuiKey.Key0,
        SDL.Scancode.Alpha1 => ImGuiKey.Key1,
        SDL.Scancode.Alpha2 => ImGuiKey.Key2,
        SDL.Scancode.Alpha3 => ImGuiKey.Key3,
        SDL.Scancode.Alpha4 => ImGuiKey.Key4,
        SDL.Scancode.Alpha5 => ImGuiKey.Key5,
        SDL.Scancode.Alpha6 => ImGuiKey.Key6,
        SDL.Scancode.Alpha7 => ImGuiKey.Key7,
        SDL.Scancode.Alpha8 => ImGuiKey.Key8,
        SDL.Scancode.Alpha9 => ImGuiKey.Key9,
        SDL.Scancode.A => ImGuiKey.A,
        SDL.Scancode.B => ImGuiKey.B,
        SDL.Scancode.C => ImGuiKey.C,
        SDL.Scancode.D => ImGuiKey.D,
        SDL.Scancode.E => ImGuiKey.E,
        SDL.Scancode.F => ImGuiKey.F,
        SDL.Scancode.G => ImGuiKey.G,
        SDL.Scancode.H => ImGuiKey.H,
        SDL.Scancode.I => ImGuiKey.I,
        SDL.Scancode.J => ImGuiKey.J,
        SDL.Scancode.K => ImGuiKey.K,
        SDL.Scancode.L => ImGuiKey.L,
        SDL.Scancode.M => ImGuiKey.M,
        SDL.Scancode.N => ImGuiKey.N,
        SDL.Scancode.O => ImGuiKey.O,
        SDL.Scancode.P => ImGuiKey.P,
        SDL.Scancode.Q => ImGuiKey.Q,
        SDL.Scancode.R => ImGuiKey.R,
        SDL.Scancode.S => ImGuiKey.S,
        SDL.Scancode.T => ImGuiKey.T,
        SDL.Scancode.U => ImGuiKey.U,
        SDL.Scancode.V => ImGuiKey.V,
        SDL.Scancode.W => ImGuiKey.W,
        SDL.Scancode.X => ImGuiKey.X,
        SDL.Scancode.Y => ImGuiKey.Y,
        SDL.Scancode.Z => ImGuiKey.Z,
        SDL.Scancode.F1 => ImGuiKey.F1,
        SDL.Scancode.F2 => ImGuiKey.F2,
        SDL.Scancode.F3 => ImGuiKey.F3,
        SDL.Scancode.F4 => ImGuiKey.F4,
        SDL.Scancode.F5 => ImGuiKey.F5,
        SDL.Scancode.F6 => ImGuiKey.F6,
        SDL.Scancode.F7 => ImGuiKey.F7,
        SDL.Scancode.F8 => ImGuiKey.F8,
        SDL.Scancode.F9 => ImGuiKey.F9,
        SDL.Scancode.F10 => ImGuiKey.F10,
        SDL.Scancode.F11 => ImGuiKey.F11,
        SDL.Scancode.F12 => ImGuiKey.F12,
        _ => ImGuiKey.None,
    };
}
