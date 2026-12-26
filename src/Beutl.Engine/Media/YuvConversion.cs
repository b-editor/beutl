using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Beutl.Media;

public static class YuvConversion
{
    // Deinterleave 4 BGRA pixels into 4 uint16 lanes placed in low (0..3) or high (4..7) halves of Vector128<ushort>.
    // Indices >= 16 (0x80) zero the destination byte on both x86 (PSHUFB) and ARM64 (TBL).
    // csharpier-ignore-start
    private static readonly Vector128<byte> s_bLoMask = Vector128.Create(
        (byte)0, 0x80, 4, 0x80, 8, 0x80, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> s_bHiMask = Vector128.Create(
        (byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 0x80, 4, 0x80, 8, 0x80, 12, 0x80);
    private static readonly Vector128<byte> s_gLoMask = Vector128.Create(
        (byte)1, 0x80, 5, 0x80, 9, 0x80, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> s_gHiMask = Vector128.Create(
        (byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 0x80, 5, 0x80, 9, 0x80, 13, 0x80);
    private static readonly Vector128<byte> s_rLoMask = Vector128.Create(
        (byte)2, 0x80, 6, 0x80, 10, 0x80, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> s_rHiMask = Vector128.Create(
        (byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 2, 0x80, 6, 0x80, 10, 0x80, 14, 0x80);
    private static readonly Vector128<byte> s_packUInt16LowBytes = Vector128.Create(
        (byte)0, 2, 4, 6, 8, 10, 12, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> s_packInt32LowBytes = Vector128.Create(
        (byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> s_widen4BytesToInt32 = Vector128.Create(
        (byte)0, 0x80, 0x80, 0x80, 1, 0x80, 0x80, 0x80, 2, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> s_widen2ChromaPairsLo = Vector128.Create(
        (byte)0, 0x80, 0x80, 0x80, 0, 0x80, 0x80, 0x80, 1, 0x80, 0x80, 0x80, 1, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> s_widen2ChromaPairsHi = Vector128.Create(
        (byte)2, 0x80, 0x80, 0x80, 2, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80);
    // csharpier-ignore-end

    // Existing callers default to BT.601 coefficients (same as OpenCV).

    public static unsafe void BgraToI420(byte* src, int srcStride, byte* dst, int width, int height) =>
        BgraToI420(src, srcStride, dst, width, height, bt709: false);

    public static unsafe void BgraToI420(byte* src, int srcStride, byte* dst, int width, int height, bool bt709)
    {
        if (width <= 0 || height <= 0)
            return;

        // Full-range R'G'B' to limited-range YUV; transfer/gamut conversion belongs to the caller.
        (int yr, int yg, int yb, int ur, int ug, int vr, int vg, int vb) = bt709
            ? (47, 157, 16, -26, -86, 112, -102, -10)
            : (66, 129, 25, -38, -74, 112, -94, -18);
        int yPlaneSize = width * height;
        int uvWidth = (width + 1) / 2;
        int uvHeight = (height + 1) / 2;
        int uPlaneOffset = yPlaneSize;
        int vPlaneOffset = yPlaneSize + uvWidth * uvHeight;

        nint srcAddr = (nint)src;
        nint dstAddr = (nint)dst;

        // Single-pass 2-row strip loop: reads BGRA once and computes Y0, Y1, U, and V together.
        Parallel.For(0, uvHeight, uvY =>
        {
            int y0 = uvY * 2;
            int y1 = y0 + 1;
            bool hasRow1 = y1 < height;

            byte* srcRow0 = (byte*)srcAddr + (long)y0 * srcStride;
            byte* srcRow1 = hasRow1 ? (byte*)srcAddr + (long)y1 * srcStride : srcRow0;
            byte* yRow0 = (byte*)dstAddr + (long)y0 * width;
            byte* yRow1 = hasRow1 ? (byte*)dstAddr + (long)y1 * width : null;
            byte* uRow = (byte*)dstAddr + uPlaneOffset + (long)uvY * uvWidth;
            byte* vRow = (byte*)dstAddr + vPlaneOffset + (long)uvY * uvWidth;

            int x = 0;
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 8)
            {
                Vector128<ushort> vYr = Vector128.Create((ushort)yr);
                Vector128<ushort> vYg = Vector128.Create((ushort)yg);
                Vector128<ushort> vYb = Vector128.Create((ushort)yb);
                Vector128<ushort> v128u = Vector128.Create((ushort)128);
                Vector128<ushort> v16u = Vector128.Create((ushort)16);
                Vector128<uint> vMaskLow16 = Vector128.Create(0x0000FFFFu);
                Vector128<uint> v2u = Vector128.Create(2u);
                Vector128<int> vUr = Vector128.Create(ur);
                Vector128<int> vUg = Vector128.Create(ug);
                Vector128<int> vUb = Vector128.Create(112);
                Vector128<int> vVr = Vector128.Create(vr);
                Vector128<int> vVg = Vector128.Create(vg);
                Vector128<int> vVb = Vector128.Create(vb);
                Vector128<int> v128i = Vector128.Create(128);

                Vector128<byte> bLoMask = s_bLoMask;
                Vector128<byte> bHiMask = s_bHiMask;
                Vector128<byte> gLoMask = s_gLoMask;
                Vector128<byte> gHiMask = s_gHiMask;
                Vector128<byte> rLoMask = s_rLoMask;
                Vector128<byte> rHiMask = s_rHiMask;
                Vector128<byte> packU16 = s_packUInt16LowBytes;
                Vector128<byte> packI32 = s_packInt32LowBytes;

                int simdLimit = width & ~7;
                for (; x < simdLimit; x += 8)
                {
                    int byteOff = x * 4;
                    Vector128<byte> p0a = Vector128.Load(srcRow0 + byteOff);
                    Vector128<byte> p0b = Vector128.Load(srcRow0 + byteOff + 16);
                    Vector128<ushort> b0 = Vector128
                        .BitwiseOr(Vector128.Shuffle(p0a, bLoMask), Vector128.Shuffle(p0b, bHiMask))
                        .AsUInt16();
                    Vector128<ushort> g0 = Vector128
                        .BitwiseOr(Vector128.Shuffle(p0a, gLoMask), Vector128.Shuffle(p0b, gHiMask))
                        .AsUInt16();
                    Vector128<ushort> r0 = Vector128
                        .BitwiseOr(Vector128.Shuffle(p0a, rLoMask), Vector128.Shuffle(p0b, rHiMask))
                        .AsUInt16();

                    // Max yr*255 + yg*255 + yb*255 + 128 = 56,228 <= 65,535: exact in uint16.
                    Vector128<ushort> yVal0 = (((r0 * vYr) + (g0 * vYg) + (b0 * vYb) + v128u) >>> 8) + v16u;
                    *(ulong*)(yRow0 + x) = Vector128.Shuffle(yVal0.AsByte(), packU16).AsUInt64().GetElement(0);

                    Vector128<ushort> b1,
                        g1,
                        r1;
                    if (hasRow1)
                    {
                        Vector128<byte> p1a = Vector128.Load(srcRow1 + byteOff);
                        Vector128<byte> p1b = Vector128.Load(srcRow1 + byteOff + 16);
                        b1 = Vector128
                            .BitwiseOr(Vector128.Shuffle(p1a, bLoMask), Vector128.Shuffle(p1b, bHiMask))
                            .AsUInt16();
                        g1 = Vector128
                            .BitwiseOr(Vector128.Shuffle(p1a, gLoMask), Vector128.Shuffle(p1b, gHiMask))
                            .AsUInt16();
                        r1 = Vector128
                            .BitwiseOr(Vector128.Shuffle(p1a, rLoMask), Vector128.Shuffle(p1b, rHiMask))
                            .AsUInt16();

                        Vector128<ushort> yVal1 = (((r1 * vYr) + (g1 * vYg) + (b1 * vYb) + v128u) >>> 8) + v16u;
                        *(ulong*)(yRow1 + x) = Vector128.Shuffle(yVal1.AsByte(), packU16).AsUInt64().GetElement(0);
                    }
                    else
                    {
                        b1 = b0;
                        g1 = g0;
                        r1 = r0;
                    }

                    Vector128<uint> bs = (b0 + b1).AsUInt32();
                    Vector128<uint> gs = (g0 + g1).AsUInt32();
                    Vector128<uint> rs = (r0 + r1).AsUInt32();

                    Vector128<int> bAvg = (((bs & vMaskLow16) + (bs >>> 16) + v2u) >>> 2).AsInt32();
                    Vector128<int> gAvg = (((gs & vMaskLow16) + (gs >>> 16) + v2u) >>> 2).AsInt32();
                    Vector128<int> rAvg = (((rs & vMaskLow16) + (rs >>> 16) + v2u) >>> 2).AsInt32();

                    Vector128<int> uVal = ((vUr * rAvg + vUg * gAvg + vUb * bAvg + v128i) >> 8) + v128i;
                    Vector128<int> vVal = ((vVr * rAvg + vVg * gAvg + vVb * bAvg + v128i) >> 8) + v128i;

                    int uvX = x >> 1;
                    *(uint*)(uRow + uvX) = Vector128.Shuffle(uVal.AsByte(), packI32).AsUInt32().GetElement(0);
                    *(uint*)(vRow + uvX) = Vector128.Shuffle(vVal.AsByte(), packI32).AsUInt32().GetElement(0);
                }
            }

            // Scalar tail for remaining columns (including odd widths).
            for (int uvX = x >> 1; uvX < uvWidth; uvX++)
            {
                int srcX = uvX * 2;
                int srcX1 = Math.Min(srcX + 1, width - 1);
                int off00 = srcX * 4;
                int off10 = srcX1 * 4;

                int b00 = srcRow0[off00];
                int g00 = srcRow0[off00 + 1];
                int r00 = srcRow0[off00 + 2];
                yRow0[srcX] = (byte)(((yr * r00 + yg * g00 + yb * b00 + 128) >> 8) + 16);

                int b10 = srcRow0[off10];
                int g10 = srcRow0[off10 + 1];
                int r10 = srcRow0[off10 + 2];
                if (srcX + 1 < width)
                    yRow0[srcX + 1] = (byte)(((yr * r10 + yg * g10 + yb * b10 + 128) >> 8) + 16);

                int b01 = srcRow1[off00];
                int g01 = srcRow1[off00 + 1];
                int r01 = srcRow1[off00 + 2];
                int b11 = srcRow1[off10];
                int g11 = srcRow1[off10 + 1];
                int r11 = srcRow1[off10 + 2];
                if (hasRow1)
                {
                    yRow1[srcX] = (byte)(((yr * r01 + yg * g01 + yb * b01 + 128) >> 8) + 16);
                    if (srcX + 1 < width)
                        yRow1[srcX + 1] = (byte)(((yr * r11 + yg * g11 + yb * b11 + 128) >> 8) + 16);
                }

                int b = (b00 + b10 + b01 + b11 + 2) >> 2;
                int g = (g00 + g10 + g01 + g11 + 2) >> 2;
                int r = (r00 + r10 + r01 + r11 + 2) >> 2;

                uRow[uvX] = (byte)(((ur * r + ug * g + 112 * b + 128) >> 8) + 128);
                vRow[uvX] = (byte)(((vr * r + vg * g + vb * b + 128) >> 8) + 128);
            }
        });
    }

    public static unsafe void I420ToBgra(byte* src, byte* dst, int dstStride, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return;

        int yPlaneSize = width * height;
        int uvWidth = (width + 1) / 2;
        int uvHeight = (height + 1) / 2;
        int uPlaneOffset = yPlaneSize;
        int vPlaneOffset = yPlaneSize + uvWidth * uvHeight;

        nint srcAddr = (nint)src;
        nint dstAddr = (nint)dst;

        // 2-row strip loop shares each chroma row load and chroma-term calculation across both rows.
        Parallel.For(0, uvHeight, uvY =>
        {
            int y0 = uvY * 2;
            int y1 = y0 + 1;
            bool hasRow1 = y1 < height;

            byte* yRow0 = (byte*)srcAddr + (long)y0 * width;
            byte* yRow1 = hasRow1 ? (byte*)srcAddr + (long)y1 * width : null;
            byte* uRow = (byte*)srcAddr + uPlaneOffset + (long)uvY * uvWidth;
            byte* vRow = (byte*)srcAddr + vPlaneOffset + (long)uvY * uvWidth;
            byte* dstRow0 = (byte*)dstAddr + (long)y0 * dstStride;
            byte* dstRow1 = hasRow1 ? (byte*)dstAddr + (long)y1 * dstStride : null;

            int x = 0;
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 8)
            {
                Vector128<int> v16 = Vector128.Create(16);
                Vector128<int> v128 = Vector128.Create(128);
                Vector128<int> v298 = Vector128.Create(298);
                Vector128<int> v516 = Vector128.Create(516);
                Vector128<int> vNeg100 = Vector128.Create(-100);
                Vector128<int> vNeg208 = Vector128.Create(-208);
                Vector128<int> v409 = Vector128.Create(409);
                Vector128<int> vZero = Vector128<int>.Zero;
                Vector128<int> v255 = Vector128.Create(255);
                Vector128<uint> vAlpha = Vector128.Create(0xFF000000u);

                Vector128<byte> widenY = s_widen4BytesToInt32;
                Vector128<byte> widenUvLo = s_widen2ChromaPairsLo;
                Vector128<byte> widenUvHi = s_widen2ChromaPairsHi;

                int simdLimit = width & ~7;
                for (; x < simdLimit; x += 8)
                {
                    int uvX = x >> 1;
                    // Load 4 chroma bytes (covers 8 horizontal pixels).
                    Vector128<byte> uRaw = Vector128.CreateScalarUnsafe(*(uint*)(uRow + uvX)).AsByte();
                    Vector128<byte> vRaw = Vector128.CreateScalarUnsafe(*(uint*)(vRow + uvX)).AsByte();

                    Vector128<int> dLo = Vector128.Shuffle(uRaw, widenUvLo).AsInt32() - v128;
                    Vector128<int> eLo = Vector128.Shuffle(vRaw, widenUvLo).AsInt32() - v128;
                    Vector128<int> cbLo = v516 * dLo + v128;
                    Vector128<int> cgLo = vNeg100 * dLo + vNeg208 * eLo + v128;
                    Vector128<int> crLo = v409 * eLo + v128;

                    Vector128<int> dHi = Vector128.Shuffle(uRaw, widenUvHi).AsInt32() - v128;
                    Vector128<int> eHi = Vector128.Shuffle(vRaw, widenUvHi).AsInt32() - v128;
                    Vector128<int> cbHi = v516 * dHi + v128;
                    Vector128<int> cgHi = vNeg100 * dHi + vNeg208 * eHi + v128;
                    Vector128<int> crHi = v409 * eHi + v128;

                    int dstOff = x * 4;
                    Convert8YToBgra(
                        yRow0 + x,
                        dstRow0 + dstOff,
                        cbLo,
                        cgLo,
                        crLo,
                        cbHi,
                        cgHi,
                        crHi,
                        v16,
                        v298,
                        vZero,
                        v255,
                        vAlpha,
                        widenY
                    );

                    if (hasRow1)
                    {
                        Convert8YToBgra(
                            yRow1 + x,
                            dstRow1 + dstOff,
                            cbLo,
                            cgLo,
                            crLo,
                            cbHi,
                            cgHi,
                            crHi,
                            v16,
                            v298,
                            vZero,
                            v255,
                            vAlpha,
                            widenY
                        );
                    }
                }
            }

            for (; x < width; x++)
            {
                int uvX = x >> 1;
                int d = uRow[uvX] - 128;
                int e = vRow[uvX] - 128;
                int cb = 516 * d + 128;
                int cg = -100 * d - 208 * e + 128;
                int cr = 409 * e + 128;

                int c0 = 298 * (yRow0[x] - 16);
                int dstOff = x * 4;
                dstRow0[dstOff] = Clamp((c0 + cb) >> 8);
                dstRow0[dstOff + 1] = Clamp((c0 + cg) >> 8);
                dstRow0[dstOff + 2] = Clamp((c0 + cr) >> 8);
                dstRow0[dstOff + 3] = 255;

                if (hasRow1)
                {
                    int c1 = 298 * (yRow1[x] - 16);
                    dstRow1[dstOff] = Clamp((c1 + cb) >> 8);
                    dstRow1[dstOff + 1] = Clamp((c1 + cg) >> 8);
                    dstRow1[dstOff + 2] = Clamp((c1 + cr) >> 8);
                    dstRow1[dstOff + 3] = 255;
                }
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Convert8YToBgra(
        byte* yPtr,
        byte* dstPtr,
        Vector128<int> cbLo,
        Vector128<int> cgLo,
        Vector128<int> crLo,
        Vector128<int> cbHi,
        Vector128<int> cgHi,
        Vector128<int> crHi,
        Vector128<int> v16,
        Vector128<int> v298,
        Vector128<int> vZero,
        Vector128<int> v255,
        Vector128<uint> vAlpha,
        Vector128<byte> widenY
    )
    {
        Vector128<byte> yLoRaw = Vector128.CreateScalarUnsafe(*(uint*)yPtr).AsByte();
        Vector128<int> cLo = v298 * (Vector128.Shuffle(yLoRaw, widenY).AsInt32() - v16);
        Vector128<uint> bLo = Vector128.Min(Vector128.Max((cLo + cbLo) >> 8, vZero), v255).AsUInt32();
        Vector128<uint> gLo = Vector128.Min(Vector128.Max((cLo + cgLo) >> 8, vZero), v255).AsUInt32();
        Vector128<uint> rLo = Vector128.Min(Vector128.Max((cLo + crLo) >> 8, vZero), v255).AsUInt32();
        (bLo | (gLo << 8) | (rLo << 16) | vAlpha).AsByte().Store(dstPtr);

        Vector128<byte> yHiRaw = Vector128.CreateScalarUnsafe(*(uint*)(yPtr + 4)).AsByte();
        Vector128<int> cHi = v298 * (Vector128.Shuffle(yHiRaw, widenY).AsInt32() - v16);
        Vector128<uint> bHi = Vector128.Min(Vector128.Max((cHi + cbHi) >> 8, vZero), v255).AsUInt32();
        Vector128<uint> gHi = Vector128.Min(Vector128.Max((cHi + cgHi) >> 8, vZero), v255).AsUInt32();
        Vector128<uint> rHi = Vector128.Min(Vector128.Max((cHi + crHi) >> 8, vZero), v255).AsUInt32();
        (bHi | (gHi << 8) | (rHi << 16) | vAlpha).AsByte().Store(dstPtr + 16);
    }

    public static unsafe void Yuy2ToBgra(byte* src, byte* dst, int dstStride, int width, int height) =>
        Yuy2ToBgra(src, dst, dstStride, width, height, bt709: false, fullRange: false);

    public static unsafe void Yuy2ToBgra(
        byte* src,
        byte* dst,
        int dstStride,
        int width,
        int height,
        bool bt709,
        bool fullRange
    )
    {
        // YUV to full-range R'G'B' in 8.8 fixed point; the transfer function stays with the caller's color space.
        (int ym, int yo, int rv, int gu, int gv, int bu) = (bt709, fullRange) switch
        {
            (false, false) => (298, 16, 409, 100, 208, 516),
            (true, false) => (298, 16, 459, 55, 136, 541),
            (false, true) => (256, 0, 359, 88, 183, 454),
            (true, true) => (256, 0, 403, 48, 120, 475),
        };
        nint srcAddr = (nint)src;
        nint dstAddr = (nint)dst;

        Parallel.For(0, height, y =>
        {
            byte* srcRow = (byte*)srcAddr + y * width * 2;
            byte* dstRow = (byte*)dstAddr + (long)y * dstStride;
            int pairs = width / 2;

            for (int i = 0; i < pairs; i++)
            {
                int y0 = srcRow[i * 4];
                int u = srcRow[i * 4 + 1];
                int y1 = srcRow[i * 4 + 2];
                int v = srcRow[i * 4 + 3];

                int d = u - 128;
                int e = v - 128;

                // Pixel 0
                int c0 = ym * (y0 - yo);
                dstRow[i * 8] = Clamp((c0 + bu * d + 128) >> 8); // B
                dstRow[i * 8 + 1] = Clamp((c0 - gu * d - gv * e + 128) >> 8); // G
                dstRow[i * 8 + 2] = Clamp((c0 + rv * e + 128) >> 8); // R
                dstRow[i * 8 + 3] = 255; // A

                // Pixel 1
                int c1 = ym * (y1 - yo);
                dstRow[i * 8 + 4] = Clamp((c1 + bu * d + 128) >> 8); // B
                dstRow[i * 8 + 5] = Clamp((c1 - gu * d - gv * e + 128) >> 8); // G
                dstRow[i * 8 + 6] = Clamp((c1 + rv * e + 128) >> 8); // R
                dstRow[i * 8 + 7] = 255; // A
            }

            // Handle last pixel for odd width
            if (width % 2 != 0)
            {
                int off = pairs * 4;
                int y0 = srcRow[off];
                int u = srcRow[off + 1];

                int c0 = ym * (y0 - yo);
                int d = u - 128;
                int dstOff = pairs * 8;
                dstRow[dstOff] = Clamp((c0 + bu * d + 128) >> 8); // B
                dstRow[dstOff + 1] = Clamp((c0 - gu * d + 128) >> 8); // G
                dstRow[dstOff + 2] = Clamp((c0 + 128) >> 8); // R
                dstRow[dstOff + 3] = 255; // A
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp(int value)
    {
        return (byte)Math.Clamp(value, 0, 255);
    }

    public static int GetI420BufferSize(int width, int height)
    {
        return width * height + ((width + 1) / 2) * ((height + 1) / 2) * 2;
    }
}
