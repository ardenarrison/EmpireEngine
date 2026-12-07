using Brutal.Numerics;
using Engine.Brutal.Ui;

namespace Engine.Brutal;

// The frame rate shown in the window's top right corner when a game runs with -show-fps 1. It counts the frames drawn
// over each half second, so the number is steady enough to read and still follows a drop within half a second.
internal sealed class FpsCounter
{
    private const double Window = 0.5;
    private static readonly float4 Background = new(0.02f, 0.02f, 0.04f, 0.72f);
    private static readonly float4 Good = new(0.55f, 0.95f, 0.60f, 1f);   // at or near the target
    private static readonly float4 Low = new(1f, 0.78f, 0.30f, 1f);      // below 90% of it
    private static readonly float4 Bad = new(1f, 0.40f, 0.36f, 1f);      // below 60% of it

    private double _windowStart = -1;
    private int _frames;
    private string _text = "-- FPS";
    private float _rate;

    public void Frame(double now)
    {
        if (_windowStart < 0) _windowStart = now;
        _frames++;
        double elapsed = now - _windowStart;
        if (elapsed < Window) return;
        _rate = (float)(_frames / elapsed);
        _text = $"{MathF.Round(_rate):0} FPS";
        _frames = 0;
        _windowStart = now;
    }

    // width is the window's width in the canvas's points.
    public void Draw(Canvas2D c, float width)
    {
        int layer = c.Layer;
        var clip = c.Clip;
        c.Layer = Canvas2D.TopLayer;
        c.Clip = null;

        const float padX = 7f, padY = 3f, margin = 4f;
        float w = c.MeasureText(_text) + padX * 2f, h = c.FontSize + padY * 2f;
        float x = width - w - margin, y = margin;
        c.Rect(x, y, w, h, Background);
        int target = Engine.Core.Scripting.Time.targetFrameRate;
        float4 color = target <= 0 || _rate >= target * 0.9f ? Good : _rate >= target * 0.6f ? Low : Bad;
        c.Text(_text, x + padX, y + padY - 1f, color);

        c.Layer = layer;
        c.Clip = clip;
    }
}
