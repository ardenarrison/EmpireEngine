using System.Diagnostics;

namespace Engine.Brutal.Gfx;

// Holds a game to a number of frames per second: each call waits until the frame's turn comes. It sleeps for most of the wait,
// which costs no power, and spins for the last moment, which sleeping alone is too coarse to hit.
public sealed class FrameLimiter
{
    private const double SpinSeconds = 0.0015;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _next;

    // Waits for the next frame's time, for a game drawing at most framesPerSecond; 0 or less doesn't wait.
    public void Wait(int framesPerSecond)
    {
        if (framesPerSecond <= 0)
        {
            _next = 0;
            return;
        }
        double interval = 1.0 / framesPerSecond;
        double now = _clock.Elapsed.TotalSeconds;
        if (_next == 0 || now - _next > interval)   // the first frame, or a hitch: don't rush to catch up
            _next = now;
        _next += interval;

        double wait = _next - now;
        if (wait > SpinSeconds)
            Thread.Sleep(TimeSpan.FromSeconds(wait - SpinSeconds));
        while (_clock.Elapsed.TotalSeconds < _next)
            Thread.SpinWait(20);
    }
}
