using Beutl.Media.Mattes;
using SkiaSharp;

namespace Beutl.Matting;

// The matte of the picked subjects of one frame. The tracker says who each one is, and the matte model, on a crop around it, where its
// edge is: the model sees the subject larger there, and the tracker's mask keeps what else is in the crop out.
internal static class SubjectMatte
{
    private const int Side = IMatteModel.Side;
    // Around the mask of the tracker, as a share of its longer side.
    private const float Margin = 0.12f;
    // The tracker's mask is a quarter of the size that it looks at, so its edge is some pixels off. It is widened by this much of the
    // matte, and then softened, so that the edge of the matte model is the one that shows.
    private const int Widening = 4;
    private const int Softening = 2;

    // Each mask is the logits of the tracker over the whole picture.
    public static BackgroundMatte Compose(SKBitmap picture, IReadOnlyList<float[]> masks, IMatteModel model)
    {
        var values = new byte[Side * Side];
        foreach (float[] logits in masks)
        {
            if (FindArea(logits, picture.Width, picture.Height) is not { } area)
                continue;

            byte[] kept = Keep(logits);
            using var crop = new SKBitmap(new SKImageInfo(area.Width, area.Height, picture.ColorType, picture.AlphaType, picture.ColorSpace));
            if (!picture.ExtractSubset(crop, area))
                continue;
            using SKBitmap copy = crop.Copy();
            BackgroundMatte edge = model.Find(copy);
            Place(edge, area, picture.Width, picture.Height, kept, values);
        }

        return new BackgroundMatte(Side, Side, values);
    }

    // A square of the picture around the mask, as far as the picture is large enough, or null where the mask is empty. The matte models
    // look at a square, and a narrow crop stretched into one gives a blurred edge.
    internal static SKRectI? FindArea(float[] logits, int width, int height)
    {
        const int Size = ITrackerModel.MaskSide;
        int left = Size, top = Size, right = -1, bottom = -1;
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                if (logits[(y * Size) + x] <= 0)
                    continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }
        }

        if (right < 0)
            return null;

        float scaleX = width / (float)Size;
        float scaleY = height / (float)Size;
        float longer = Math.Max((right + 1 - left) * scaleX, (bottom + 1 - top) * scaleY);
        int side = (int)MathF.Ceiling(longer * (1 + (2 * Margin)));
        (int x0, int x1) = Span((left + right + 1) * scaleX / 2, side, width);
        (int y0, int y1) = Span((top + bottom + 1) * scaleY / 2, side, height);
        return new SKRectI(x0, y0, x1, y1);

        // Around the middle, moved inside the picture where it reaches past an edge of it.
        static (int Start, int End) Span(float middle, int side, int length)
        {
            if (side >= length)
                return (0, length);
            int start = Math.Clamp((int)(middle - (side / 2f)), 0, length - side);
            return (start, start + side);
        }
    }

    // How much of each pixel of the matte the mask lets through: inside it all, and a little further out than the mask goes.
    internal static byte[] Keep(float[] logits)
    {
        const int Size = ITrackerModel.MaskSide;
        var inside = new byte[Side * Side];
        for (int y = 0; y < Side; y++)
        {
            float v = Math.Clamp(((y + 0.5f) * Size / Side) - 0.5f, 0, Size - 1);
            int v0 = (int)v;
            int v1 = Math.Min(v0 + 1, Size - 1);
            float fy = v - v0;
            for (int x = 0; x < Side; x++)
            {
                float u = Math.Clamp(((x + 0.5f) * Size / Side) - 0.5f, 0, Size - 1);
                int u0 = (int)u;
                int u1 = Math.Min(u0 + 1, Size - 1);
                float fx = u - u0;
                float upper = logits[(v0 * Size) + u0] + ((logits[(v0 * Size) + u1] - logits[(v0 * Size) + u0]) * fx);
                float lower = logits[(v1 * Size) + u0] + ((logits[(v1 * Size) + u1] - logits[(v1 * Size) + u0]) * fx);
                inside[(y * Side) + x] = upper + ((lower - upper) * fy) > 0 ? byte.MaxValue : (byte)0;
            }
        }

        return Filter(Filter(inside, Widening, widens: true), Softening, widens: false);
    }

    // A square filter over the matte, along the rows and then along the columns, whose window goes on by one at a time. Widening takes
    // any value that is within the radius of one of the mask, which has only two values, and softening their mean.
    private static byte[] Filter(byte[] values, int radius, bool widens)
    {
        var rows = new byte[values.Length];
        var result = new byte[values.Length];
        Pass(values, rows, 1, Side);
        Pass(rows, result, Side, 1);
        return result;

        void Pass(byte[] from, byte[] to, int step, int stride)
        {
            for (int line = 0; line < Side; line++)
            {
                int start = line * stride;
                int sum = 0;
                for (int k = -radius; k <= radius; k++)
                    sum += from[start + (Math.Clamp(k, 0, Side - 1) * step)];
                for (int i = 0; i < Side; i++)
                {
                    to[start + (i * step)] = widens ? (sum > 0 ? byte.MaxValue : (byte)0) : (byte)(sum / ((2 * radius) + 1));
                    sum += from[start + (Math.Min(i + radius + 1, Side - 1) * step)];
                    sum -= from[start + (Math.Max(i - radius, 0) * step)];
                }
            }
        }
    }

    // Puts the matte of a crop back where the crop was, keeps what the mask lets through, and adds it to what is there.
    private static void Place(BackgroundMatte edge, SKRectI area, int width, int height, byte[] kept, byte[] values)
    {
        ReadOnlySpan<byte> from = edge.Values;
        float left = area.Left / (float)width;
        float top = area.Top / (float)height;
        float spanX = area.Width / (float)width;
        float spanY = area.Height / (float)height;
        for (int y = 0; y < Side; y++)
        {
            float v = ((y + 0.5f) / Side - top) / spanY;
            if (v is < 0 or > 1)
                continue;
            float row = Math.Clamp((v * edge.Height) - 0.5f, 0, edge.Height - 1);
            int row0 = (int)row;
            int row1 = Math.Min(row0 + 1, edge.Height - 1);
            float fy = row - row0;
            for (int x = 0; x < Side; x++)
            {
                int index = (y * Side) + x;
                if (kept[index] == 0)
                    continue;
                float u = ((x + 0.5f) / Side - left) / spanX;
                if (u is < 0 or > 1)
                    continue;
                float column = Math.Clamp((u * edge.Width) - 0.5f, 0, edge.Width - 1);
                int column0 = (int)column;
                int column1 = Math.Min(column0 + 1, edge.Width - 1);
                float fx = column - column0;
                float upper = from[(row0 * edge.Width) + column0]
                    + ((from[(row0 * edge.Width) + column1] - from[(row0 * edge.Width) + column0]) * fx);
                float lower = from[(row1 * edge.Width) + column0]
                    + ((from[(row1 * edge.Width) + column1] - from[(row1 * edge.Width) + column0]) * fx);
                float alpha = (upper + ((lower - upper) * fy)) * kept[index] / 255f;
                values[index] = Math.Max(values[index], (byte)(alpha + 0.5f));
            }
        }
    }
}
