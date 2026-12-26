using Avalonia;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Beutl.Editor.Components.ColorScopesTab.ViewModels;
using Beutl.Media;
using Beutl.Media.Pixel;
using BtlBitmap = Beutl.Media.Bitmap;

namespace Beutl.Editor.Components.ColorScopesTab.Views.Scopes;

public partial class HistogramControl : HdrScopeControlBase
{
    // Cached histogram bin arrays (reused across frames to avoid per-frame allocation)
    // Thread safety: _renderLock in ScopeControlBase serializes RenderScope calls
    private readonly int[] _rHist = new int[256];
    private readonly int[] _gHist = new int[256];
    private readonly int[] _bHist = new int[256];
    private readonly object _histLock = new();

    private static readonly string[] s_horizontalLabelsSdr = ["0", "0.3", "0.5", "0.8", "1.0"];

    static HistogramControl()
    {
        AffectsRender<HistogramControl>(ModeProperty);
        ModeProperty.Changed.AddClassHandler<HistogramControl>((o, _) => o.Refresh());
    }

    protected override Orientation DragAxis => Orientation.Horizontal;

    [GeneratedDirectProperty(UnsetValue = HistogramMode.Overlay)]
    public partial HistogramMode Mode { get; set; } = HistogramMode.Overlay;

    protected override string[]? VerticalAxisLabels => null;

    protected override string[]? HorizontalAxisLabels =>
        HdrRange is > 0.99f and < 1.01f
            ? s_horizontalLabelsSdr
            : ["0", $"{HdrRange * 0.25f:F1}", $"{HdrRange * 0.5f:F1}", $"{HdrRange * 0.75f:F1}", $"{HdrRange:F1}"];

    protected override unsafe WriteableBitmap RenderScope(
        BtlBitmap sourceBitmap,
        int targetWidth,
        int targetHeight,
        WriteableBitmap? existingBitmap
    )
    {
        int[] rHist = _rHist;
        int[] gHist = _gHist;
        int[] bHist = _bHist;
        Array.Clear(rHist);
        Array.Clear(gHist);
        Array.Clear(bHist);

        BuildHistogram(sourceBitmap, rHist, gHist, bHist);
        var mode = Mode;

        WriteableBitmap bitmap = ScopeBitmaps.ReuseOrCreate(existingBitmap, targetWidth, targetHeight);

        using ILockedFramebuffer fb = bitmap.Lock();
        var dest = new Span<uint>((void*)fb.Address, (fb.RowBytes * fb.Size.Height) / sizeof(uint));
        dest.Fill(PackColor(0, 0, 0, 0));
        int stridePixels = fb.RowBytes / sizeof(uint);

        if (mode == HistogramMode.Overlay)
        {
            RenderOverlayMode(rHist, gHist, bHist, dest, stridePixels, targetWidth, targetHeight);
        }
        else
        {
            RenderParadeMode(rHist, gHist, bHist, dest, stridePixels, targetWidth, targetHeight);
        }

        return bitmap;
    }

    private void BuildHistogram(BtlBitmap sourceBitmap, int[] rHist, int[] gHist, int[] bHist)
    {
        const int binCount = 256;
        int sourceWidth = sourceBitmap.Width;
        int sourceHeight = sourceBitmap.Height;
        int xStep = Math.Max(1, sourceWidth / 256);
        int yStep = Math.Max(1, sourceHeight / 256);
        float hdrRange = HdrRange;
        float binScale = (binCount - 1) / hdrRange;

        BitmapColorSpace targetColorSpace = ScopeBitmaps.ToBitmapColorSpace(ColorSpace);
        BtlBitmap rgbaF16 = ScopeBitmaps.ToRgbaF16(
            sourceBitmap,
            targetColorSpace,
            BitmapAlphaType.Unpremul,
            out bool requireDispose
        );

        try
        {
            bool premul = rgbaF16.AlphaType == BitmapAlphaType.Premul;
            int yCount = (sourceHeight + yStep - 1) / yStep;

            // Parallelize binning with per-task local histograms, merged at the end
            Parallel.For(
                0,
                yCount,
                () => (new int[binCount], new int[binCount], new int[binCount]),
                (yi, _, local) =>
                {
                    int y = yi * yStep;
                    var (lR, lG, lB) = local;
                    // ReSharper disable once AccessToDisposedClosure
                    var row = rgbaF16.GetRow<RgbaF16>(y);
                    for (int x = 0; x < sourceWidth; x += xStep)
                    {
                        ScopeBitmaps.ReadUnpremultiplied(in row[x], premul, out float r, out float g, out float b);

                        lR[Math.Clamp((int)(r * binScale + 0.5f), 0, binCount - 1)]++;
                        lG[Math.Clamp((int)(g * binScale + 0.5f), 0, binCount - 1)]++;
                        lB[Math.Clamp((int)(b * binScale + 0.5f), 0, binCount - 1)]++;
                    }
                    return local;
                },
                local =>
                {
                    var (lR, lG, lB) = local;
                    lock (_histLock)
                    {
                        for (int i = 0; i < binCount; i++)
                        {
                            rHist[i] += lR[i];
                            gHist[i] += lG[i];
                            bHist[i] += lB[i];
                        }
                    }
                }
            );
        }
        finally
        {
            if (requireDispose)
                rgbaF16.Dispose();
        }
    }

    private static (int rMax, int gMax, int bMax) ComputeMax(int[] rHist, int[] gHist, int[] bHist)
    {
        int rMax = 0,
            gMax = 0,
            bMax = 0;
        for (int i = 0; i < 256; i++)
        {
            if (rHist[i] > rMax)
                rMax = rHist[i];
            if (gHist[i] > gMax)
                gMax = gHist[i];
            if (bHist[i] > bMax)
                bMax = bHist[i];
        }
        return (rMax, gMax, bMax);
    }

    private void RenderOverlayMode(
        int[] rHist,
        int[] gHist,
        int[] bHist,
        Span<uint> dest,
        int stridePixels,
        int targetWidth,
        int targetHeight
    )
    {
        var (rMax, gMax, bMax) = ComputeMax(rHist, gHist, bHist);
        int max = Math.Max(1, Math.Max(rMax, Math.Max(gMax, bMax)));

        // Pre-compute colors (DaVinci Resolve style)
        uint redColor = ScaledColor(ScopeBitmaps.ChannelRed, 200, 180);
        uint greenColor = ScaledColor(ScopeBitmaps.ChannelGreen, 200, 180);
        uint blueColor = ScaledColor(ScopeBitmaps.ChannelBlue, 200, 180);

        // Render histogram bars with per-bin pre-computed zone colors (no per-pixel branching/blending)
        for (int i = 0; i < 256; i++)
        {
            int x = i * targetWidth / 256;
            int nextX = (i + 1) * targetWidth / 256;
            int barWidth = Math.Max(1, nextX - x);
            int barEnd = Math.Min(x + barWidth, stridePixels);

            // Sort (height, color) triples ascending by height
            (int H, uint C) a = (rHist[i] * targetHeight / max, redColor);
            (int H, uint C) b = (gHist[i] * targetHeight / max, greenColor);
            (int H, uint C) c = (bHist[i] * targetHeight / max, blueColor);
            if (a.H > b.H)
                (a, b) = (b, a);
            if (b.H > c.H)
                (b, c) = (c, b);
            if (a.H > b.H)
                (a, b) = (b, a);
            // Now a.H <= b.H <= c.H

            // Zones: [0, a.H) = a+b+c, [a.H, b.H) = b+c, [b.H, c.H) = c
            uint zone0 = BlendAdd(BlendAdd(BlendAdd(0u, a.C), b.C), c.C);
            uint zone1 = BlendAdd(BlendAdd(0u, b.C), c.C);
            uint zone2 = BlendAdd(0u, c.C);

            // Clamp to target bounds
            int h0 = Math.Min(a.H, targetHeight);
            int h1 = Math.Min(b.H, targetHeight);
            int h2 = Math.Min(c.H, targetHeight);

            for (int bx = x; bx < barEnd; bx++)
            {
                // Zone 0 (all 3 channels): rows [targetHeight - h0, targetHeight)
                for (int y = 0; y < h0; y++)
                    dest[(targetHeight - 1 - y) * stridePixels + bx] = zone0;
                // Zone 1 (2 channels): rows [targetHeight - h1, targetHeight - h0)
                for (int y = h0; y < h1; y++)
                    dest[(targetHeight - 1 - y) * stridePixels + bx] = zone1;
                // Zone 2 (1 channel): rows [targetHeight - h2, targetHeight - h1)
                for (int y = h1; y < h2; y++)
                    dest[(targetHeight - 1 - y) * stridePixels + bx] = zone2;
            }
        }
    }

    private void RenderParadeMode(
        int[] rHist,
        int[] gHist,
        int[] bHist,
        Span<uint> dest,
        int stridePixels,
        int targetWidth,
        int targetHeight
    )
    {
        // In Parade mode, split the height into 3 equal sections: R (top), G (middle), B (bottom)
        int sectionHeight = targetHeight / 3;
        int rSectionStart = 0;
        int gSectionStart = sectionHeight;
        int bSectionStart = sectionHeight * 2;

        var (rMaxR, gMaxR, bMaxR) = ComputeMax(rHist, gHist, bHist);
        int rMax = Math.Max(1, rMaxR);
        int gMax = Math.Max(1, gMaxR);
        int bMax = Math.Max(1, bMaxR);

        uint redColor = ScaledColor(ScopeBitmaps.ChannelRed, 220, 200);
        uint greenColor = ScaledColor(ScopeBitmaps.ChannelGreen, 220, 200);
        uint blueColor = ScaledColor(ScopeBitmaps.ChannelBlue, 220, 200);

        // Pre-blend once (each bar writes to a unique pixel within its section)
        uint redBlended = BlendAdd(0u, redColor);
        uint greenBlended = BlendAdd(0u, greenColor);
        uint blueBlended = BlendAdd(0u, blueColor);

        for (int i = 0; i < 256; i++)
        {
            int x = i * targetWidth / 256;
            int nextX = (i + 1) * targetWidth / 256;
            int barWidth = Math.Max(1, nextX - x);
            int barEnd = Math.Min(x + barWidth, stridePixels);

            int rHeight = Math.Min(rHist[i] * sectionHeight / rMax, sectionHeight);
            int gHeight = Math.Min(gHist[i] * sectionHeight / gMax, sectionHeight);
            int bHeight = Math.Min(bHist[i] * sectionHeight / bMax, sectionHeight);

            for (int bx = x; bx < barEnd; bx++)
            {
                FillSection(dest, stridePixels, bx, rSectionStart, sectionHeight, rHeight, targetHeight, redBlended);
                FillSection(dest, stridePixels, bx, gSectionStart, sectionHeight, gHeight, targetHeight, greenBlended);
                FillSection(dest, stridePixels, bx, bSectionStart, sectionHeight, bHeight, targetHeight, blueBlended);
            }
        }
    }

    // Multiply in float before truncating to a byte.
    private static uint ScaledColor((float R, float G, float B) c, int scale, byte alpha)
    {
        return PackColor((byte)(c.R * scale), (byte)(c.G * scale), (byte)(c.B * scale), alpha);
    }

    // Fills one bar column of a parade section from the bottom of the section upward.
    private static void FillSection(
        Span<uint> dest,
        int stridePixels,
        int bx,
        int sectionStart,
        int sectionHeight,
        int height,
        int targetHeight,
        uint color
    )
    {
        for (int y = 0; y < height; y++)
        {
            int destY = sectionStart + sectionHeight - 1 - y;
            if ((uint)destY < (uint)targetHeight)
                dest[destY * stridePixels + bx] = color;
        }
    }
}
