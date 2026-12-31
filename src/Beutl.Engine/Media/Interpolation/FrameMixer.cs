using System.Numerics;
using Beutl.Media.Mattes;

namespace Beutl.Media.Interpolation;

// Lays one frame over the other.
internal static class FrameMixer
{
    // Both have the size and the pixels of the other: 8 or 16 bits a channel. Phase is how much of the second one is seen, in 64ths.
    public static Bitmap Mix(Bitmap before, Bitmap after, int phase)
    {
        var mixed = Bitmap.CreateUninitialized(before.Width, before.Height, before.ColorType, before.AlphaType, before.ColorSpace);
        int width = before.Width * 4;
        Parallel.For(0, before.Height, y =>
        {
            if (before.BytesPerPixel == 4)
                Mix(before.GetRow(y)[..width], after.GetRow(y)[..width], mixed.GetRow(y)[..width], phase);
            else
                Mix(before.GetRow<ushort>(y)[..width], after.GetRow<ushort>(y)[..width], mixed.GetRow<ushort>(y)[..width], phase);
        });
        return mixed;
    }

    public static BackgroundMatte Mix(BackgroundMatte before, BackgroundMatte after, int phase)
    {
        if (before.Width != after.Width || before.Height != after.Height)
            return phase < FrameMoment.Phases / 2 ? before : after;

        var values = new byte[before.Values.Length];
        Mix(before.Values, after.Values, values, phase);
        return new BackgroundMatte(before.Width, before.Height, values);
    }

    private static void Mix(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, Span<byte> mixed, int phase)
    {
        int first = FrameMoment.Phases - phase;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var firstPart = new Vector<ushort>((ushort)first);
            var secondPart = new Vector<ushort>((ushort)phase);
            var half = new Vector<ushort>(FrameMoment.Phases / 2);
            for (; i <= mixed.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                Vector.Widen(new Vector<byte>(before[i..]), out Vector<ushort> a0, out Vector<ushort> a1);
                Vector.Widen(new Vector<byte>(after[i..]), out Vector<ushort> b0, out Vector<ushort> b1);
                Vector.Narrow(
                    ((a0 * firstPart) + (b0 * secondPart) + half) >> 6,
                    ((a1 * firstPart) + (b1 * secondPart) + half) >> 6).CopyTo(mixed[i..]);
            }
        }

        for (; i < mixed.Length; i++)
            mixed[i] = (byte)(((before[i] * first) + (after[i] * phase) + (FrameMoment.Phases / 2)) >> 6);
    }

    private static void Mix(ReadOnlySpan<ushort> before, ReadOnlySpan<ushort> after, Span<ushort> mixed, int phase)
    {
        int first = FrameMoment.Phases - phase;
        for (int i = 0; i < mixed.Length; i++)
            mixed[i] = (ushort)(((before[i] * first) + (after[i] * phase) + (FrameMoment.Phases / 2)) >> 6);
    }
}
