using Brutal.GlfwApi;
using Brutal.Numerics;

namespace Engine.Brutal.Gfx;

// F11 switches between a window and fullscreen. Fullscreen uses the monitor's largest 16:9 video mode, so the
// 16:9 scene fills the screen. The display letterboxes anything else. A game can also start in fullscreen, at a size
// asked for on the command line.
public sealed class FullscreenToggle
{
    private bool _wasDown;
    private int2 _windowedPosition = new(100, 100);
    private int2 _windowedSize;

    // windowedSize is what F11 returns to from a game that started in fullscreen.
    public FullscreenToggle(int2 windowedSize) => _windowedSize = windowedSize;

    public FullscreenToggle() : this(new int2(1280, 720)) { }

    // Goes fullscreen, at a size if one is given, and otherwise at the monitor's largest 16:9 mode.
    public void Enter(GlfwWindow window, int2? size = null)
    {
        _windowedPosition = window.Position;
        _windowedSize = window.Size;
        var monitor = Glfw.PrimaryMonitor;
        if (size is { } asked)
            window.SetFullscreen(monitor, asked, -1);
        else
        {
            var mode = Largest16x9Mode(monitor) ?? monitor.VideoMode;
            window.SetFullscreen(monitor, new int2(mode.Width, mode.Height), -1);
        }
    }

    public void Update(GlfwWindow window)
    {
        bool down = window.GetKey(GlfwKey.F11) == GlfwKeyAction.Press;
        if (down && !_wasDown)
        {
            if (window.IsFullscreen)
            {
                window.SetWindowed(_windowedPosition, _windowedSize);
            }
            else
                Enter(window);
        }
        _wasDown = down;
    }

    private static GlfwVidMode? Largest16x9Mode(GlfwMonitor monitor)
    {
        GlfwVidMode? best = null;
        foreach (var mode in monitor.VideoModes)
            if (mode.Width * 9 == mode.Height * 16 && (best is null || mode.Width > best.Value.Width))
                best = mode;
        return best;
    }
}
