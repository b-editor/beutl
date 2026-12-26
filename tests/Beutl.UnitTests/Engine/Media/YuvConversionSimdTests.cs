using Beutl.Media;

namespace Beutl.UnitTests.Engine.Media;

[TestFixture]
public class YuvConversionSimdTests
{
    [TestCase(1, 1, false)]
    [TestCase(7, 5, false)]
    [TestCase(8, 2, false)]
    [TestCase(15, 9, false)]
    [TestCase(17, 13, false)]
    [TestCase(64, 36, false)]
    [TestCase(160, 90, false)]
    [TestCase(17, 13, true)]
    [TestCase(160, 90, true)]
    public unsafe void BgraToI420_MatchesScalarReferenceBitExact(int width, int height, bool bt709)
    {
        int srcStride = width * 4 + 12; // non-tight stride to exercise row stepping
        byte[] src = new byte[srcStride * height];
        var rng = new Random(width * 397 ^ height * 31 ^ (bt709 ? 1 : 0));
        rng.NextBytes(src);

        int yuvSize = YuvConversion.GetI420BufferSize(width, height);
        byte[] actual = new byte[yuvSize];
        byte[] expected = new byte[yuvSize];

        fixed (byte* srcPtr = src)
        fixed (byte* actualPtr = actual)
        fixed (byte* expectedPtr = expected)
        {
            YuvConversion.BgraToI420(srcPtr, srcStride, actualPtr, width, height, bt709);
            ScalarBgraToI420(srcPtr, srcStride, expectedPtr, width, height, bt709);
        }

        Assert.That(
            actual,
            Is.EqualTo(expected),
            $"SIMD BgraToI420 diverged from scalar reference at {width}x{height} (bt709={bt709})."
        );
    }

    [TestCase(1, 1)]
    [TestCase(7, 5)]
    [TestCase(8, 2)]
    [TestCase(15, 9)]
    [TestCase(17, 13)]
    [TestCase(64, 36)]
    [TestCase(160, 90)]
    public unsafe void I420ToBgra_MatchesScalarReferenceBitExact(int width, int height)
    {
        int yuvSize = YuvConversion.GetI420BufferSize(width, height);
        byte[] yuv = new byte[yuvSize];
        var rng = new Random(width * 991 ^ height * 17);
        rng.NextBytes(yuv);

        int dstStride = width * 4 + 16; // non-tight stride
        byte[] actual = new byte[dstStride * height];
        byte[] expected = new byte[dstStride * height];

        fixed (byte* yuvPtr = yuv)
        fixed (byte* actualPtr = actual)
        fixed (byte* expectedPtr = expected)
        {
            YuvConversion.I420ToBgra(yuvPtr, actualPtr, dstStride, width, height);
            ScalarI420ToBgra(yuvPtr, expectedPtr, dstStride, width, height);
        }

        Assert.That(
            actual,
            Is.EqualTo(expected),
            $"SIMD I420ToBgra diverged from scalar reference at {width}x{height}."
        );
    }

    private static unsafe void ScalarBgraToI420(byte* src, int srcStride, byte* dst, int width, int height, bool bt709)
    {
        (int yr, int yg, int yb, int ur, int ug, int vr, int vg, int vb) = bt709
            ? (47, 157, 16, -26, -86, 112, -102, -10)
            : (66, 129, 25, -38, -74, 112, -94, -18);
        int yPlaneSize = width * height;
        int uvWidth = (width + 1) / 2;
        int uvHeight = (height + 1) / 2;
        int uPlaneOffset = yPlaneSize;
        int vPlaneOffset = yPlaneSize + uvWidth * uvHeight;

        for (int y = 0; y < height; y++)
        {
            byte* srcRow = src + (long)y * srcStride;
            byte* yRow = dst + y * width;
            for (int x = 0; x < width; x++)
            {
                int b = srcRow[x * 4];
                int g = srcRow[x * 4 + 1];
                int r = srcRow[x * 4 + 2];
                yRow[x] = (byte)(((yr * r + yg * g + yb * b + 128) >> 8) + 16);
            }
        }

        for (int uvY = 0; uvY < uvHeight; uvY++)
        {
            int srcY = uvY * 2;
            int srcY1 = Math.Min(srcY + 1, height - 1);
            byte* srcRow0 = src + (long)srcY * srcStride;
            byte* srcRow1 = src + (long)srcY1 * srcStride;
            byte* uRow = dst + uPlaneOffset + uvY * uvWidth;
            byte* vRow = dst + vPlaneOffset + uvY * uvWidth;

            for (int uvX = 0; uvX < uvWidth; uvX++)
            {
                int srcX = uvX * 2;
                int srcX1 = Math.Min(srcX + 1, width - 1);
                int off00 = srcX * 4;
                int off10 = srcX1 * 4;

                int b = (srcRow0[off00] + srcRow0[off10] + srcRow1[off00] + srcRow1[off10] + 2) >> 2;
                int g = (srcRow0[off00 + 1] + srcRow0[off10 + 1] + srcRow1[off00 + 1] + srcRow1[off10 + 1] + 2) >> 2;
                int r = (srcRow0[off00 + 2] + srcRow0[off10 + 2] + srcRow1[off00 + 2] + srcRow1[off10 + 2] + 2) >> 2;

                uRow[uvX] = (byte)(((ur * r + ug * g + 112 * b + 128) >> 8) + 128);
                vRow[uvX] = (byte)(((vr * r + vg * g + vb * b + 128) >> 8) + 128);
            }
        }
    }

    private static unsafe void ScalarI420ToBgra(byte* src, byte* dst, int dstStride, int width, int height)
    {
        int yPlaneSize = width * height;
        int uvWidth = (width + 1) / 2;
        int uPlaneOffset = yPlaneSize;
        int vPlaneOffset = yPlaneSize + uvWidth * ((height + 1) / 2);

        for (int y = 0; y < height; y++)
        {
            byte* yRow = src + y * width;
            byte* uRow = src + uPlaneOffset + (y / 2) * uvWidth;
            byte* vRow = src + vPlaneOffset + (y / 2) * uvWidth;
            byte* dstRow = dst + (long)y * dstStride;

            for (int x = 0; x < width; x++)
            {
                int c = yRow[x] - 16;
                int d = uRow[x / 2] - 128;
                int e = vRow[x / 2] - 128;

                dstRow[x * 4] = (byte)Math.Clamp((298 * c + 516 * d + 128) >> 8, 0, 255);
                dstRow[x * 4 + 1] = (byte)Math.Clamp((298 * c - 100 * d - 208 * e + 128) >> 8, 0, 255);
                dstRow[x * 4 + 2] = (byte)Math.Clamp((298 * c + 409 * e + 128) >> 8, 0, 255);
                dstRow[x * 4 + 3] = 255;
            }
        }
    }
}
