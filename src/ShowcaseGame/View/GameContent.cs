using BringEngine.Core.Data;
using BringEngine.Core.Memory;

namespace ShowcaseGame.View;

/// <summary>
/// Immutable, zero-OOP cold content strings for ShowcaseGame loaded once at startup.
/// Reading via <see cref="StringTable.Get(StringId, System.ReadOnlySpan{char})"/> allocates 0 bytes
/// on the managed GC heap during gameplay and HUD rendering without raw pointers or fixed byte buffers.
/// </summary>
public static class GameContent
{
    public static readonly StringId TitleHeadingKey = StringId.Hash("title.heading");
    public static readonly StringId TitlePromptKey = StringId.Hash("title.prompt");
    public static readonly StringId HudControlsKey = StringId.Hash("hud.controls");

    public static readonly StringTable Strings = StringTable.FromJson(
        """
        {
          "title.heading": "BRING ARENA",
          "title.prompt": "PRESS ENTER OR SPACE TO PLAY",
          "hud.controls": "WASD Move | SPACE Dash | F1 Profiler | F2 VSync | F3 Cap | F11 Fullscreen | 1 Title | ESC Quit"
        }
        """u8);
}
