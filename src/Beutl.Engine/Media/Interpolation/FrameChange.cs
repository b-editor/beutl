using System.Numerics;
using Beutl.Media.Pixel;

namespace Beutl.Media.Interpolation;

internal enum FrameChange
{
    // The two frames are the same picture, as in a video that was converted to more frames a second.
    None,

    // Something moves.
    Motion,

    // Another scene begins, between which and the one before nothing moves.
    Cut,
}

internal static class FrameComparer
{
    // The pictures are compared at this size.
    private const int Side = 32;
    private const int Window = 8;
    private const int WindowStep = 4;
    // Two frames of one scene have more in common than this also while much moves (0.57 in footage of a fast crossing), and those of two
    // scenes less (0.14).
    private const double Similar = 0.3;
    // By how much of 255 a repeated frame may differ, as it was compressed once more.
    private const int SameWithin = 2;

    // Both have the size and the pixels of the other.
    public static FrameChange Compare(Bitmap before, Bitmap after)
        => IsSame(before, after) ? FrameChange.None
            : GetSimilarity(Shrink(before), Shrink(after)) < Similar ? FrameChange.Cut
            : FrameChange.Motion;

    // Every pixel is looked at, as something small can move by little.
    private static bool IsSame(Bitmap before, Bitmap after)
    {
        int width = before.Width * 4;
        for (int y = 0; y < before.Height; y++)
        {
            bool isSame = before.BytesPerPixel == 4
                ? IsSame<byte>(before.GetRow(y)[..width], after.GetRow(y)[..width], SameWithin)
                : IsSame<ushort>(before.GetRow<ushort>(y)[..width], after.GetRow<ushort>(y)[..width], SameWithin * 257);
            if (!isSame)
                return false;
        }

        return true;
    }

    private static bool IsSame<T>(ReadOnlySpan<T> first, ReadOnlySpan<T> second, T within)
        where T : struct, IBinaryInteger<T>
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var limit = new Vector<T>(within);
            for (; i <= first.Length - Vector<T>.Count; i += Vector<T>.Count)
            {
                Vector<T> a = new(first[i..]), b = new(second[i..]);
                if (Vector.GreaterThanAny(Vector.Max(a, b) - Vector.Min(a, b), limit))
                    return false;
            }
        }

        for (; i < first.Length; i++)
        {
            if (T.Max(first[i], second[i]) - T.Min(first[i], second[i]) > within)
                return false;
        }

        return true;
    }

    // The green, which comes next to the brightness.
    private static float[] Shrink(Bitmap picture)
    {
        var small = new float[Side * Side];
        bool isDeep = picture.ColorType == BitmapColorType.Rgba16161616;
        for (int row = 0; row < Side; row++)
        {
            int top = row * picture.Height / Side;
            int bottom = Math.Max(top + 1, (row + 1) * picture.Height / Side);
            int rowStep = Math.Max(1, (bottom - top) / 8);
            for (int column = 0; column < Side; column++)
            {
                int left = column * picture.Width / Side;
                int right = Math.Max(left + 1, (column + 1) * picture.Width / Side);
                int columnStep = Math.Max(1, (right - left) / 8);
                double sum = 0;
                int count = 0;
                for (int y = top; y < bottom; y += rowStep)
                {
                    if (isDeep)
                    {
                        ReadOnlySpan<ushort> pixels = picture.GetRow<ushort>(y);
                        for (int x = left; x < right; x += columnStep, count++)
                            sum += pixels[(x * 4) + 1] / 257.0;
                    }
                    else
                    {
                        ReadOnlySpan<Bgra8888> pixels = picture.GetRow<Bgra8888>(y);
                        for (int x = left; x < right; x += columnStep, count++)
                            sum += pixels[x].G;
                    }
                }

                small[(row * Side) + column] = (float)(sum / count);
            }
        }

        return small;
    }

    // The structural similarity of two small pictures: 1 for the same, and about 0 for two that have nothing to do with each other.
    private static double GetSimilarity(float[] first, float[] second)
    {
        const double C1 = 6.5025, C2 = 58.5225;
        double sum = 0;
        int count = 0;
        for (int top = 0; top <= Side - Window; top += WindowStep)
        {
            for (int left = 0; left <= Side - Window; left += WindowStep, count++)
            {
                double a = 0, b = 0, aa = 0, bb = 0, ab = 0;
                for (int y = top; y < top + Window; y++)
                {
                    for (int x = left; x < left + Window; x++)
                    {
                        double p = first[(y * Side) + x], q = second[(y * Side) + x];
                        a += p;
                        b += q;
                        aa += p * p;
                        bb += q * q;
                        ab += p * q;
                    }
                }

                const double N = Window * Window;
                (a, b) = (a / N, b / N);
                sum += ((2 * a * b) + C1) * ((2 * ((ab / N) - (a * b))) + C2)
                    / (((a * a) + (b * b) + C1) * ((aa / N) - (a * a) + (bb / N) - (b * b) + C2));
            }
        }

        return sum / count;
    }
}
