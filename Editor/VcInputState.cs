using Brutal.GlfwApi;
using Brutal.Numerics;

namespace Editor;

// Pointer and keyboard state for the visual scripting view, read once per frame.
public sealed class VcInputState
{
    private bool _wasDown;
    private bool _prevBackspace;
    private bool _prevEnter;
    private bool _prevEscape;
    private bool _prevDuplicate;

    public float2 Mouse { get; private set; }
    public bool Down { get; private set; }
    public bool Pressed { get; private set; }
    public bool Released { get; private set; }
    public string Typed { get; private set; } = "";
    public bool Backspace { get; private set; }
    public bool Enter { get; private set; }
    public bool Escape { get; private set; }
    public bool Duplicate { get; private set; }   // Cmd+D on macOS, Ctrl+D elsewhere

    public void Update(IAppWindow window)
    {
        var cursor = window.CursorPos;
        Mouse = new float2((float)cursor.X, (float)cursor.Y);

        bool down = window.GetMouseButton(GlfwMouseButton.Left) == GlfwButtonAction.Press;
        Pressed = down && !_wasDown;
        Released = !down && _wasDown;
        Down = down;
        _wasDown = down;

        // The characters the keyboard layout produced, not key positions, so other layouts and Caps Lock type what they show.
        Typed = ShortcutHeld(window) ? "" : VcTyping.Filter(UiInput.Current.InputQueueCharacters);

        Backspace = Edge(window, GlfwKey.Backspace, ref _prevBackspace);
        Enter = Edge(window, GlfwKey.Enter, ref _prevEnter);
        Escape = Edge(window, GlfwKey.Escape, ref _prevEscape);

        bool duplicate = ShortcutHeld(window) && window.GetKey(GlfwKey.D) == GlfwKeyAction.Press;
        Duplicate = duplicate && !_prevDuplicate;
        _prevDuplicate = duplicate;
    }

    private static bool ShortcutHeld(IAppWindow window)
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
            return window.GetKey(GlfwKey.LeftSuper) == GlfwKeyAction.Press ||
                   window.GetKey(GlfwKey.RightSuper) == GlfwKeyAction.Press;

        return window.GetKey(GlfwKey.LeftControl) == GlfwKeyAction.Press ||
               window.GetKey(GlfwKey.RightControl) == GlfwKeyAction.Press;
    }

    private static bool Edge(IAppWindow window, GlfwKey key, ref bool previous)
    {
        bool now = window.GetKey(key) == GlfwKeyAction.Press;
        bool pressed = now && !previous;
        previous = now;
        return pressed;
    }
}
