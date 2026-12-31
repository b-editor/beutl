using System.Collections.Immutable;
using Beutl.Graphics;

namespace Beutl.Media.Mattes;

// What strokes that were painted on one frame leave of a matte. Keeping raises a value and removing lowers it, so any number of strokes, one
// after the other, comes to a lowest and a highest value for each pixel. The rows go from top to bottom, over the whole picture.
internal sealed class StrokeRaster
{
    private readonly byte[] _lowest;
    private readonly byte[] _highest;

    public StrokeRaster(int width, int height)
    {
        Width = width;
        Height = height;
        _lowest = new byte[width * height];
        _highest = new byte[width * height];
        _highest.AsSpan().Fill(byte.MaxValue);
    }

    public int Width { get; }

    public int Height { get; }

    public static StrokeRaster Of(IEnumerable<BackgroundRemovalStroke> strokes, int width, int height)
    {
        var raster = new StrokeRaster(width, height);
        foreach (BackgroundRemovalStroke stroke in strokes)
            raster.Paint(stroke.Points.AsSpan(), stroke.RadiusX, stroke.RadiusY, stroke.Keeps);
        return raster;
    }

    // Goes over what is there with one stroke, or with a piece of one, and gives the pixels that may have changed. Null takes back what
    // the strokes before it did there.
    public PixelRect Paint(ReadOnlySpan<Point> points, float radiusX, float radiusY, bool? keeps)
    {
        if (points.IsEmpty)
            return default;

        PixelRect area = FindArea(points, radiusX, radiusY, Width, Height);
        if (area.Width <= 0 || area.Height <= 0)
            return default;

        byte[] coverage = Cover(points, radiusX, radiusY, area);
        for (int y = 0; y < area.Height; y++)
        {
            int to = ((area.Y + y) * Width) + area.X;
            int from = y * area.Width;
            for (int x = 0; x < area.Width; x++, to++, from++)
            {
                byte value = coverage[from];
                if (value == 0)
                    continue;
                byte left = (byte)(byte.MaxValue - value);
                _lowest[to] = keeps == true ? Math.Max(_lowest[to], value) : Math.Min(_lowest[to], left);
                _highest[to] = keeps == false ? Math.Min(_highest[to], left) : Math.Max(_highest[to], value);
            }
        }

        return area;
    }

    public byte Apply(byte value, int index) => Math.Clamp(value, _lowest[index], _highest[index]);

    // Values are those of a matte of the same size.
    public void Apply(Span<byte> values)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(values.Length, _lowest.Length);
        for (int i = 0; i < values.Length; i++)
            values[i] = Math.Clamp(values[i], _lowest[i], _highest[i]);
    }

    // How many parts of what was kept do not touch each other.
    public int CountParts()
    {
        var isLeft = new bool[_lowest.Length];
        for (int i = 0; i < isLeft.Length; i++)
            isLeft[i] = _lowest[i] > byte.MaxValue / 2;

        int count = 0;
        var open = new Stack<int>();
        for (int start = 0; start < isLeft.Length; start++)
        {
            if (!isLeft[start])
                continue;

            count++;
            isLeft[start] = false;
            open.Push(start);
            while (open.TryPop(out int pixel))
            {
                (int y, int x) = Math.DivRem(pixel, Width);
                for (int row = Math.Max(0, y - 1); row <= Math.Min(Height - 1, y + 1); row++)
                {
                    for (int column = Math.Max(0, x - 1); column <= Math.Min(Width - 1, x + 1); column++)
                    {
                        int next = (row * Width) + column;
                        if (!isLeft[next])
                            continue;
                        isLeft[next] = false;
                        open.Push(next);
                    }
                }
            }
        }

        return count;
    }

    // How much of each pixel in the area the brush covers.
    private byte[] Cover(ReadOnlySpan<Point> points, float radiusX, float radiusY, PixelRect area)
    {
        var coverage = new byte[area.Width * area.Height];
        // The edge of the brush is one pixel wide, measured where the pixels are finer.
        float sharpness = Math.Max(radiusX * Width, radiusY * Height);
        for (int i = 0; i < points.Length; i++)
        {
            // A stroke of one point is a dot.
            Point start = points[Math.Max(0, i - 1)];
            Point end = points[i];
            if (i == 0 && points.Length > 1)
                continue;

            PixelRect piece = FindArea([start, end], radiusX, radiusY, Width, Height);
            // The brush is a circle of the radius 1 here, whatever the shape of the picture.
            float startX = start.X / radiusX, startY = start.Y / radiusY;
            float alongX = (end.X / radiusX) - startX, alongY = (end.Y / radiusY) - startY;
            float length = (alongX * alongX) + (alongY * alongY);
            for (int y = piece.Y; y < piece.Bottom; y++)
            {
                float offsetY = ((y + 0.5f) / Height / radiusY) - startY;
                int row = ((y - area.Y) * area.Width) - area.X;
                for (int x = piece.X; x < piece.Right; x++)
                {
                    float offsetX = ((x + 0.5f) / Width / radiusX) - startX;
                    float at = length > 0 ? Math.Clamp(((offsetX * alongX) + (offsetY * alongY)) / length, 0, 1) : 0;
                    float awayX = offsetX - (at * alongX), awayY = offsetY - (at * alongY);
                    float inside = ((1 - MathF.Sqrt((awayX * awayX) + (awayY * awayY))) * sharpness) + 0.5f;
                    if (inside <= 0)
                        continue;

                    byte value = (byte)(Math.Min(inside, 1) * byte.MaxValue);
                    if (value > coverage[row + x])
                        coverage[row + x] = value;
                }
            }
        }

        return coverage;
    }

    private static PixelRect FindArea(ReadOnlySpan<Point> points, float radiusX, float radiusY, int width, int height)
    {
        float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;
        foreach (Point point in points)
        {
            left = Math.Min(left, point.X);
            top = Math.Min(top, point.Y);
            right = Math.Max(right, point.X);
            bottom = Math.Max(bottom, point.Y);
        }

        int x0 = Math.Clamp((int)MathF.Floor((left - radiusX) * width) - 1, 0, width);
        int y0 = Math.Clamp((int)MathF.Floor((top - radiusY) * height) - 1, 0, height);
        int x1 = Math.Clamp((int)MathF.Ceiling((right + radiusX) * width) + 1, 0, width);
        int y1 = Math.Clamp((int)MathF.Ceiling((bottom + radiusY) * height) + 1, 0, height);
        return new PixelRect(x0, y0, x1 - x0, y1 - y0);
    }
}
