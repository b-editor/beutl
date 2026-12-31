using System.Numerics;
using Beutl.Media.Mattes;

namespace Beutl.Matting;

// Whole people drop out of the matte of a single frame now and then, and the edge trembles. The value in the middle of those of the frames
// around it leaves such a frame out, and does not lag behind a movement as a mean would.
internal static class MatteMedian
{
    // The mattes from the frame itself outwards. A pair too few at the start or the end of a video leaves the farthest one out.
    public static BackgroundMatte Of(IReadOnlyList<BackgroundMatte> mattes)
    {
        BackgroundMatte first = mattes[0];
        if (mattes.Count < 3 || mattes.Any(matte => matte.Width != first.Width || matte.Height != first.Height))
            return first;

        var values = new byte[first.Values.Length];
        if (mattes.Count < 5)
            Of3(mattes[0].Values, mattes[1].Values, mattes[2].Values, values);
        else
            Of5(mattes[0].Values, mattes[1].Values, mattes[2].Values, mattes[3].Values, mattes[4].Values, values);
        return new BackgroundMatte(first.Width, first.Height, values);
    }

    private static void Of3(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, Span<byte> result)
    {
        int i = 0;
        for (; i <= result.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            Middle(new Vector<byte>(a[i..]), new Vector<byte>(b[i..]), new Vector<byte>(c[i..])).CopyTo(result[i..]);
        for (; i < result.Length; i++)
            result[i] = Middle(a[i], b[i], c[i]);
    }

    private static void Of5(
        ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d, ReadOnlySpan<byte> e, Span<byte> result)
    {
        int i = 0;
        for (; i <= result.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            var (va, vb, vc, vd) = (new Vector<byte>(a[i..]), new Vector<byte>(b[i..]), new Vector<byte>(c[i..]), new Vector<byte>(d[i..]));
            // The smallest and the largest of the four cannot be in the middle of the five.
            Middle(
                new Vector<byte>(e[i..]),
                Vector.Max(Vector.Min(va, vb), Vector.Min(vc, vd)),
                Vector.Min(Vector.Max(va, vb), Vector.Max(vc, vd))).CopyTo(result[i..]);
        }

        for (; i < result.Length; i++)
        {
            result[i] = Middle(
                e[i],
                Math.Max(Math.Min(a[i], b[i]), Math.Min(c[i], d[i])),
                Math.Min(Math.Max(a[i], b[i]), Math.Max(c[i], d[i])));
        }
    }

    private static Vector<byte> Middle(Vector<byte> a, Vector<byte> b, Vector<byte> c)
        => Vector.Max(Vector.Min(a, b), Vector.Min(Vector.Max(a, b), c));

    private static byte Middle(byte a, byte b, byte c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
}
