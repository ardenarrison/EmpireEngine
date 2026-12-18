using System.Buffers.Binary;

namespace Engine.Core.Assets;

// A game's own icon: a PNG named icon.png in the project folder (next to project.empire). Building copies it into the game
// with the rest of the project, and the game puts it on its window (the Dock on macOS, the title bar and taskbar on Windows
// and Linux). Games built from the engine's source on Windows also get it as their .exe's icon (see Ico). Games without one
// use Empire Engine's crown (AppIcon).
public static class GameIcon
{
    public const string FileName = "icon.png";

    // The project's icon.png, or null when it has none.
    public static string? Find(string projectFolder)
    {
        string path = Path.Combine(projectFolder, FileName);
        return File.Exists(path) ? path : null;
    }

    // The image made square by centering it on a transparent square as wide as its longest side, so a wide or tall icon
    // isn't stretched. Null when png isn't an image that can be read.
    public static (byte[] Pixels, int Size)? Square(byte[] png)
    {
        ImageData image;
        try
        {
            image = ImageData.Decode(png, FileName);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException or IndexOutOfRangeException)
        {
            return null;
        }
        if (image.Pixels is not { } pixels || image.Width <= 0 || image.Height <= 0) return null;

        int size = Math.Max(image.Width, image.Height);
        if (size == image.Width && size == image.Height) return (pixels, size);
        var square = new byte[size * size * 4];
        int left = (size - image.Width) / 2, top = (size - image.Height) / 2;
        for (int y = 0; y < image.Height; y++)
            Buffer.BlockCopy(pixels, y * image.Width * 4, square, ((top + y) * size + left) * 4, image.Width * 4);
        return (square, size);
    }

    // A square RGBA image scaled to target pixels across. Shrinking averages the pixels each new one covers, weighted by their
    // alpha so a transparent background doesn't darken the edges; growing repeats pixels, so pixel art stays sharp.
    public static byte[] Resize(byte[] rgba, int size, int target)
    {
        if (size == target) return rgba;
        var result = new byte[target * target * 4];
        if (target > size)
        {
            for (int y = 0; y < target; y++)
                for (int x = 0; x < target; x++)
                    Buffer.BlockCopy(rgba, ((y * size / target) * size + x * size / target) * 4, result, (y * target + x) * 4, 4);
            return result;
        }

        double scale = (double)size / target;
        for (int y = 0; y < target; y++)
        {
            double y0 = y * scale, y1 = y0 + scale;
            for (int x = 0; x < target; x++)
            {
                double x0 = x * scale, x1 = x0 + scale;
                double r = 0, g = 0, b = 0, a = 0, area = 0;
                for (int sy = (int)y0; sy < Math.Min(size, (int)Math.Ceiling(y1)); sy++)
                {
                    double wy = Math.Min(y1, sy + 1) - Math.Max(y0, sy);
                    for (int sx = (int)x0; sx < Math.Min(size, (int)Math.Ceiling(x1)); sx++)
                    {
                        double w = wy * (Math.Min(x1, sx + 1) - Math.Max(x0, sx));
                        int i = (sy * size + sx) * 4;
                        double alpha = rgba[i + 3] * w;
                        r += rgba[i] * alpha;
                        g += rgba[i + 1] * alpha;
                        b += rgba[i + 2] * alpha;
                        a += alpha;
                        area += w;
                    }
                }
                int o = (y * target + x) * 4;
                if (a > 0)
                {
                    result[o] = (byte)Math.Round(r / a);
                    result[o + 1] = (byte)Math.Round(g / a);
                    result[o + 2] = (byte)Math.Round(b / a);
                }
                result[o + 3] = (byte)Math.Round(a / Math.Max(area, 1e-9));
            }
        }
        return result;
    }

    // A Windows .ico file of the icon at 16 to 256 pixels, each stored as a PNG (which Windows has read since Vista). Null
    // when png isn't an image that can be read.
    public static byte[]? Ico(byte[] png)
    {
        if (Square(png) is not { } square) return null;
        int[] sizes = [256, 128, 64, 48, 32, 24, 16];
        var images = sizes.Select(s => ImageEncoder.Png(s, s, Resize(square.Pixels, square.Size, s))).ToArray();

        using var stream = new MemoryStream();
        var header = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), 1);   // 1: an icon (2 would be a cursor)
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), (ushort)sizes.Length);
        stream.Write(header);

        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            var entry = new byte[16];
            entry[0] = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);   // 0 means 256
            entry[1] = entry[0];
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(4), 1);    // colour planes
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(6), 32);   // bits per pixel
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(8), (uint)images[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(12), (uint)offset);
            stream.Write(entry);
            offset += images[i].Length;
        }
        foreach (var image in images) stream.Write(image);
        return stream.ToArray();
    }
}
