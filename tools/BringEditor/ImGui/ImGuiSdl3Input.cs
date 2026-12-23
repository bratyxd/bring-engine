using System;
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
/// Pure-C# SDL3 -&gt; Hexa.NET.ImGui input bridge and studio theme setup.
/// </summary>
public static unsafe class ImGuiSdl3Input
{
    private static byte* s_clipboardUtf8Buffer;
    private static nuint s_clipboardUtf8ByteCount;
    private static readonly nint[] s_systemCursors = new nint[(int)ImGuiMouseCursor.Count];
    private static bool s_cursorsInitialized;
    private static ImGuiMouseCursor s_lastAppliedCursor = (ImGuiMouseCursor)(-2);
    private static bool s_cursorHiddenByImGui;

    public static void ConfigureContext()
    {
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

        EditorTheme.InitializeFontsAndTheme();
    }

    public static void Shutdown()
    {
        DestroySystemCursors();
        FreeClipboardBuffer();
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
        }

        io.DeltaTime = dt > 1e-5f ? dt : (1f / 60f);

        SyncTextInputState(ref win, allowTextInputSync, extraWantTextInput);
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
        bool active = SDL.TextInputActive(win.Window);
        win.TextInputActive = (byte)(active ? 1 : 0);
        if (wantText && !active)
        {
            PlatformSystem.StartTextInput(ref win);
        }
        else if (!wantText && active)
        {
            PlatformSystem.StopTextInput(ref win);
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
        }

        ImGuiIOPtr io = ImGui.GetIO();
        SDL.EventType type = (SDL.EventType)ev.Type;
        switch (type)
        {
            case SDL.EventType.MouseMotion:
                io.AddMousePosEvent(ev.Motion.X, ev.Motion.Y);
                break;

            case SDL.EventType.WindowMouseLeave:
                io.AddMousePosEvent(-float.MaxValue, -float.MaxValue);
                break;

            case SDL.EventType.MouseButtonDown:
            case SDL.EventType.MouseButtonUp:
            {
                int btn = MapMouseButton(ev.Button.Button);
                if (btn >= 0)
                {
                    io.AddMouseButtonEvent(btn, type == SDL.EventType.MouseButtonDown);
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
                io.AddFocusEvent(true);
                break;

            case SDL.EventType.WindowFocusLost:
                io.AddFocusEvent(false);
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
