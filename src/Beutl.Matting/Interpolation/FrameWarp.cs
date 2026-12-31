using System.Numerics;
using Beutl.Media;
using Beutl.Media.Mattes;

namespace Beutl.Matting.Interpolation;

// Moves the pixels of two frames to the moment between them.
internal static class FrameWarp
{
    // Both frames have the size and the pixels of the other: 8 or 16 bits a channel, as VideoFramePair gives them.
    public static Bitmap Apply(Bitmap before, Bitmap after, FrameMotion motion)
    {
        var result = Bitmap.CreateUninitialized(before.Width, before.Height, before.ColorType, before.AlphaType, before.ColorSpace);
        if (before.BytesPerPixel == 4)
            Apply(new Pixels8(before), new Pixels8(after), new Pixels8(result), motion);
        else
            Apply(new Pixels16(before), new Pixels16(after), new Pixels16(result), motion);
        return result;
    }

    public static BackgroundMatte Apply(BackgroundMatte before, BackgroundMatte after, FrameMotion motion)
    {
        if (before.Width != after.Width || before.Height != after.Height)
            return after;

        var values = new byte[before.Values.Length];
        Apply(
            new Values8(before.Values.ToArray(), before.Width, before.Height), new Values8(after.Values.ToArray(), after.Width, after.Height),
            new Values8(values, before.Width, before.Height), motion);
        return new BackgroundMatte(before.Width, before.Height, values);
    }

    private static void Apply<T>(T before, T after, T result, FrameMotion motion)
        where T : struct, IPixels
    {
        (int width, int height) = (result.Width, result.Height);
        float scaleX = (float)motion.Width / width, scaleY = (float)motion.Height / height;
        // From the unit of the motion to pixels of the frame.
        var unit = new Vector4(1 / scaleX, 1 / scaleY, 1 / scaleX, 1 / scaleY) / FrameMotion.Precision;
        int columns = motion.Columns, maskColumns = motion.MaskColumns;
        Parallel.For(
            0, height,
            () => (Flow: new Vector4[columns], Mask: new float[maskColumns]),
            (y, _, row) =>
            {
                ReadFlow(motion, ((y + 0.5f) * scaleY / FrameMotion.FlowStep) - 0.5f, unit, row.Flow);
                ReadMask(motion, ((y + 0.5f) * scaleY / FrameMotion.MaskStep) - 0.5f, row.Mask);
                for (int x = 0; x < width; x++)
                {
                    float at = (x + 0.5f) * scaleX;
                    (int left, int right, float part) = Between((at / FrameMotion.FlowStep) - 0.5f, columns);
                    Vector4 flow = Vector4.Lerp(row.Flow[left], row.Flow[right], part);
                    (left, right, part) = Between((at / FrameMotion.MaskStep) - 0.5f, maskColumns);
                    float seen = row.Mask[left] + ((row.Mask[right] - row.Mask[left]) * part);
                    Vector4 first = Sample(before, x + flow.X, y + flow.Y);
                    Vector4 second = Sample(after, x + flow.Z, y + flow.W);
                    result.Write(x, y, Vector4.Lerp(second, first, seen));
                }

                return row;
            },
            static _ => { });
    }

    // One row of the coarse values, between two of theirs.
    private static void ReadFlow(FrameMotion motion, float at, Vector4 unit, Vector4[] row)
    {
        (int above, int below, float part) = Between(at, motion.Rows);
        int columns = motion.Columns, plane = columns * motion.Rows;
        short[] flow = motion.Flow;
        above *= columns;
        below *= columns;
        for (int x = 0; x < columns; x++, above++, below++)
        {
            var first = new Vector4(flow[above], flow[plane + above], flow[(2 * plane) + above], flow[(3 * plane) + above]);
            var second = new Vector4(flow[below], flow[plane + below], flow[(2 * plane) + below], flow[(3 * plane) + below]);
            row[x] = Vector4.Lerp(first, second, part) * unit;
        }
    }

    private static void ReadMask(FrameMotion motion, float at, float[] row)
    {
        (int above, int below, float part) = Between(at, motion.MaskRows);
        int columns = motion.MaskColumns;
        for (int x = 0; x < columns; x++)
        {
            float first = motion.Mask[(above * columns) + x], second = motion.Mask[(below * columns) + x];
            row[x] = (first + ((second - first) * part)) / 255;
        }
    }

    private static (int First, int Second, float Part) Between(float at, int count)
    {
        at = Math.Clamp(at, 0, count - 1);
        int first = (int)at;
        return (first, Math.Min(first + 1, count - 1), at - first);
    }

    private static Vector4 Sample<T>(T pixels, float x, float y)
        where T : struct, IPixels
    {
        // Beyond the edges the picture goes on as it is there.
        (int left, int right, float partX) = Between(x, pixels.Width);
        (int top, int bottom, float partY) = Between(y, pixels.Height);
        return Vector4.Lerp(
            Vector4.Lerp(pixels.Read(left, top), pixels.Read(right, top), partX),
            Vector4.Lerp(pixels.Read(left, bottom), pixels.Read(right, bottom), partX),
            partY);
    }

    private interface IPixels
    {
        int Width { get; }

        int Height { get; }

        Vector4 Read(int x, int y);

        void Write(int x, int y, Vector4 value);
    }

    private readonly unsafe struct Pixels8(Bitmap bitmap) : IPixels
    {
        private readonly byte* _data = (byte*)bitmap.Data;
        private readonly int _rowBytes = bitmap.RowBytes;

        public int Width { get; } = bitmap.Width;

        public int Height { get; } = bitmap.Height;

        public Vector4 Read(int x, int y)
        {
            byte* pixel = _data + ((long)y * _rowBytes) + (x * 4);
            return new Vector4(pixel[0], pixel[1], pixel[2], pixel[3]);
        }

        public void Write(int x, int y, Vector4 value)
        {
            byte* pixel = _data + ((long)y * _rowBytes) + (x * 4);
            value += new Vector4(0.5f);
            pixel[0] = (byte)value.X;
            pixel[1] = (byte)value.Y;
            pixel[2] = (byte)value.Z;
            pixel[3] = (byte)value.W;
        }
    }

    private readonly unsafe struct Pixels16(Bitmap bitmap) : IPixels
    {
        private readonly byte* _data = (byte*)bitmap.Data;
        private readonly int _rowBytes = bitmap.RowBytes;

        public int Width { get; } = bitmap.Width;

        public int Height { get; } = bitmap.Height;

        public Vector4 Read(int x, int y)
        {
            var pixel = (ushort*)(_data + ((long)y * _rowBytes) + (x * 8));
            return new Vector4(pixel[0], pixel[1], pixel[2], pixel[3]);
        }

        public void Write(int x, int y, Vector4 value)
        {
            var pixel = (ushort*)(_data + ((long)y * _rowBytes) + (x * 8));
            value += new Vector4(0.5f);
            pixel[0] = (ushort)value.X;
            pixel[1] = (ushort)value.Y;
            pixel[2] = (ushort)value.Z;
            pixel[3] = (ushort)value.W;
        }
    }

    private readonly struct Values8(byte[] values, int width, int height) : IPixels
    {
        public int Width => width;

        public int Height => height;

        public Vector4 Read(int x, int y) => new(values[(y * width) + x], 0, 0, 0);

        public void Write(int x, int y, Vector4 value) => values[(y * width) + x] = (byte)(value.X + 0.5f);
    }
}
