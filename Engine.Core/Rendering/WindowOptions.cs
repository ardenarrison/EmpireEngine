using System.Globalization;

namespace Engine.Core.Rendering;

// How a game's window opens, asked for on the command line, as in Unity:
//
//     ./StarFighter -screen-width 1280 -screen-height 720 -screen-fullscreen 0
//
// -target-framerate N (also here, since it is how the game is run) holds the game to at most N frames per second.
// -show-fps 1 shows the frame rate in the window's top right corner (as a console's performance overlay does).
//
// -screen-width and -screen-height are the size in pixels the game renders at; one alone gets the other at 16:9, the shape of
// the game view. -screen-fullscreen is 1 or 0 (true and false work too); fullscreen at a size asks the display for that size.
// Anything left out keeps the game's usual behavior. A double dash (--screen-width) and an equals sign (-screen-width=1280)
// work as well.
public sealed record WindowOptions(int? Width = null, int? Height = null, bool? Fullscreen = null, int? TargetFrameRate = null,
                                    bool? ShowFps = null)
{
    public const int DefaultWidth = 1280, DefaultHeight = 720;
    public const int MinSize = 160, MaxSize = 16384, MaxFrameRate = 1000;

    // True when the command line chose a size.
    public bool HasSize => Width is not null || Height is not null;

    // The window's size in pixels: the one asked for, or 1280 x 720.
    public (int Width, int Height) Size
    {
        get
        {
            int width = Width ?? (Height is { } h ? Math.Max(MinSize, (int)Math.Round(h * 16.0 / 9.0)) : DefaultWidth);
            int height = Height ?? (Width is { } w ? Math.Max(MinSize, (int)Math.Round(w * 9.0 / 16.0)) : DefaultHeight);
            return (width, height);
        }
    }

    // Reads the options from a program's arguments, ignoring everything else. Anything that can't be used (a missing or
    // non-numeric value, a size outside 160 to 16384) is left out and described in problems, one line each.
    public static WindowOptions Parse(IReadOnlyList<string> args, out string problems)
    {
        int? width = null, height = null, frameRate = null;
        bool? fullscreen = null, showFps = null;
        var found = new List<string>();

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith('-')) continue;
            string flag = arg.TrimStart('-');
            string? value = null;
            int equals = flag.IndexOf('=');
            if (equals >= 0)
            {
                value = flag[(equals + 1)..];
                flag = flag[..equals];
            }
            if (!flag.Equals("screen-width", StringComparison.OrdinalIgnoreCase) &&
                !flag.Equals("screen-height", StringComparison.OrdinalIgnoreCase) &&
                !flag.Equals("screen-fullscreen", StringComparison.OrdinalIgnoreCase) &&
                !flag.Equals("target-framerate", StringComparison.OrdinalIgnoreCase) &&
                !flag.Equals("show-fps", StringComparison.OrdinalIgnoreCase))
                continue;

            string name = "-" + flag.ToLowerInvariant();
            if (value is null)
            {
                if (i + 1 >= args.Count || (args[i + 1].StartsWith('-') && !int.TryParse(args[i + 1], out _)))
                {
                    found.Add($"{name} needs a value.");
                    continue;
                }
                value = args[++i];
            }

            if (flag.Equals("screen-fullscreen", StringComparison.OrdinalIgnoreCase) || flag.Equals("show-fps", StringComparison.OrdinalIgnoreCase))
            {
                bool? on = value is "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true
                         : value is "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false : null;
                if (on is null) found.Add($"{name} {value}: use 1 or 0.");
                else if (flag.Equals("show-fps", StringComparison.OrdinalIgnoreCase)) showFps = on;
                else fullscreen = on;
                continue;
            }

            if (flag.Equals("target-framerate", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int rate) && rate <= MaxFrameRate) frameRate = rate;
                else found.Add($"{name} {value}: use a whole number of frames per second, from 0 (no limit) to {MaxFrameRate}.");
                continue;
            }

            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int pixels) || pixels < MinSize || pixels > MaxSize)
            {
                found.Add($"{name} {value}: use a whole number of pixels from {MinSize} to {MaxSize}.");
                continue;
            }
            if (flag.Equals("screen-width", StringComparison.OrdinalIgnoreCase)) width = pixels;
            else height = pixels;
        }

        problems = string.Join('\n', found);
        return new WindowOptions(width, height, fullscreen, frameRate, showFps);
    }
}
