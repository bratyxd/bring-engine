using System;
using System.Numerics;
using System.Runtime.InteropServices;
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
    public static void ConfigureContext()
    {
        ImGuiIOPtr io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable | ImGuiConfigFlags.NavEnableKeyboard;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasVtxOffset | ImGuiBackendFlags.RendererHasTextures;
        io.IniFilename = null;
        io.Fonts.TexDesiredFormat = ImTextureFormat.Rgba32;
        ApplyBringStudioTheme();
    }

    public static void ApplyBringStudioTheme()
    {
        ImGui.StyleColorsDark();
        ImGuiStylePtr style = ImGui.GetStyle();

        style.WindowPadding = new Vector2(8f, 8f);
        style.FramePadding = new Vector2(6f, 4f);
        style.ItemSpacing = new Vector2(8f, 5f);
        style.ItemInnerSpacing = new Vector2(5f, 4f);
        style.IndentSpacing = 16f;
        style.ScrollbarSize = 12f;
        style.GrabMinSize = 10f;

        style.WindowBorderSize = 1f;
        style.ChildBorderSize = 1f;
        style.PopupBorderSize = 1f;
        style.FrameBorderSize = 1f;
        style.TabBorderSize = 0f;

        style.WindowRounding = 4f;
        style.ChildRounding = 3f;
        style.FrameRounding = 3f;
        style.PopupRounding = 4f;
        style.ScrollbarRounding = 6f;
        style.GrabRounding = 3f;
        style.TabRounding = 4f;

        Span<Vector4> c = style.Colors;
        c[(int)ImGuiCol.Text] = new Vector4(0.91f, 0.93f, 0.96f, 1.00f);
        c[(int)ImGuiCol.TextDisabled] = new Vector4(0.50f, 0.54f, 0.62f, 1.00f);
        c[(int)ImGuiCol.WindowBg] = new Vector4(0.09f, 0.10f, 0.13f, 1.00f);
        c[(int)ImGuiCol.ChildBg] = new Vector4(0.08f, 0.09f, 0.12f, 1.00f);
        c[(int)ImGuiCol.PopupBg] = new Vector4(0.11f, 0.12f, 0.16f, 0.98f);
        c[(int)ImGuiCol.Border] = new Vector4(0.20f, 0.23f, 0.30f, 1.00f);
        c[(int)ImGuiCol.BorderShadow] = new Vector4(0.00f, 0.00f, 0.00f, 0.00f);
        c[(int)ImGuiCol.FrameBg] = new Vector4(0.14f, 0.16f, 0.21f, 1.00f);
        c[(int)ImGuiCol.FrameBgHovered] = new Vector4(0.19f, 0.23f, 0.30f, 1.00f);
        c[(int)ImGuiCol.FrameBgActive] = new Vector4(0.22f, 0.28f, 0.38f, 1.00f);
        c[(int)ImGuiCol.TitleBg] = new Vector4(0.07f, 0.08f, 0.11f, 1.00f);
        c[(int)ImGuiCol.TitleBgActive] = new Vector4(0.10f, 0.12f, 0.16f, 1.00f);
        c[(int)ImGuiCol.TitleBgCollapsed] = new Vector4(0.06f, 0.07f, 0.09f, 0.80f);
        c[(int)ImGuiCol.MenuBarBg] = new Vector4(0.08f, 0.09f, 0.12f, 1.00f);
        c[(int)ImGuiCol.ScrollbarBg] = new Vector4(0.07f, 0.08f, 0.10f, 1.00f);
        c[(int)ImGuiCol.ScrollbarGrab] = new Vector4(0.23f, 0.27f, 0.35f, 1.00f);
        c[(int)ImGuiCol.ScrollbarGrabHovered] = new Vector4(0.30f, 0.36f, 0.46f, 1.00f);
        c[(int)ImGuiCol.ScrollbarGrabActive] = new Vector4(0.20f, 0.62f, 0.85f, 1.00f);
        c[(int)ImGuiCol.CheckMark] = new Vector4(0.26f, 0.78f, 0.98f, 1.00f);
        c[(int)ImGuiCol.SliderGrab] = new Vector4(0.24f, 0.68f, 0.90f, 1.00f);
        c[(int)ImGuiCol.SliderGrabActive] = new Vector4(0.32f, 0.80f, 1.00f, 1.00f);
        c[(int)ImGuiCol.Button] = new Vector4(0.16f, 0.20f, 0.27f, 1.00f);
        c[(int)ImGuiCol.ButtonHovered] = new Vector4(0.22f, 0.28f, 0.38f, 1.00f);
        c[(int)ImGuiCol.ButtonActive] = new Vector4(0.18f, 0.56f, 0.78f, 1.00f);
        c[(int)ImGuiCol.Header] = new Vector4(0.16f, 0.22f, 0.31f, 0.85f);
        c[(int)ImGuiCol.HeaderHovered] = new Vector4(0.21f, 0.31f, 0.44f, 0.95f);
        c[(int)ImGuiCol.HeaderActive] = new Vector4(0.20f, 0.55f, 0.78f, 1.00f);
        c[(int)ImGuiCol.Separator] = new Vector4(0.20f, 0.23f, 0.30f, 1.00f);
        c[(int)ImGuiCol.SeparatorHovered] = new Vector4(0.26f, 0.68f, 0.90f, 0.78f);
        c[(int)ImGuiCol.SeparatorActive] = new Vector4(0.26f, 0.78f, 0.98f, 1.00f);
        c[(int)ImGuiCol.ResizeGrip] = new Vector4(0.22f, 0.26f, 0.34f, 0.50f);
        c[(int)ImGuiCol.ResizeGripHovered] = new Vector4(0.24f, 0.68f, 0.90f, 0.75f);
        c[(int)ImGuiCol.ResizeGripActive] = new Vector4(0.32f, 0.80f, 1.00f, 0.95f);
        c[(int)ImGuiCol.Tab] = new Vector4(0.11f, 0.13f, 0.18f, 1.00f);
        c[(int)ImGuiCol.TabHovered] = new Vector4(0.20f, 0.34f, 0.48f, 1.00f);
        c[(int)ImGuiCol.TabSelected] = new Vector4(0.16f, 0.26f, 0.38f, 1.00f);
        c[(int)ImGuiCol.TabDimmed] = new Vector4(0.08f, 0.10f, 0.13f, 1.00f);
        c[(int)ImGuiCol.TabDimmedSelected] = new Vector4(0.12f, 0.16f, 0.22f, 1.00f);
        c[(int)ImGuiCol.DockingPreview] = new Vector4(0.24f, 0.72f, 0.96f, 0.55f);
        c[(int)ImGuiCol.DockingEmptyBg] = new Vector4(0.06f, 0.07f, 0.09f, 1.00f);
        c[(int)ImGuiCol.TableHeaderBg] = new Vector4(0.12f, 0.14f, 0.19f, 1.00f);
        c[(int)ImGuiCol.TableBorderStrong] = new Vector4(0.22f, 0.25f, 0.32f, 1.00f);
        c[(int)ImGuiCol.TableBorderLight] = new Vector4(0.16f, 0.18f, 0.24f, 1.00f);
        c[(int)ImGuiCol.TableRowBg] = new Vector4(0.00f, 0.00f, 0.00f, 0.00f);
        c[(int)ImGuiCol.TableRowBgAlt] = new Vector4(1.00f, 1.00f, 1.00f, 0.03f);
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

        if (allowTextInputSync && win.Window != nint.Zero)
        {
            bool wantText = io.WantTextInput || extraWantTextInput;
            bool active = win.TextInputActive != 0;
            if (wantText && !active)
            {
                PlatformSystem.StartTextInput(ref win);
            }
            else if (!wantText && active)
            {
                PlatformSystem.StopTextInput(ref win);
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
                ImGuiKey key = MapScancode(ev.Key.Scancode);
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

    private static ImGuiKey MapScancode(SDL.Scancode scancode) => scancode switch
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
        (SDL.Scancode)83 => ImGuiKey.NumLock,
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
        SDL.Scancode.KpDivide => ImGuiKey.KeypadDivide,
        SDL.Scancode.KpMultiply => ImGuiKey.KeypadMultiply,
        SDL.Scancode.KpMinus => ImGuiKey.KeypadSubtract,
        SDL.Scancode.KpPlus => ImGuiKey.KeypadAdd,
        SDL.Scancode.KpEnter => ImGuiKey.KeypadEnter,
        SDL.Scancode.KpEquals => ImGuiKey.KeypadEqual,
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
