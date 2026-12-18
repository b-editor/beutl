using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    private const int FlashRenderLongSide = 256;
    private const int FlashBlockSize = 8;
    private const int FlashTransitionLimit = 6;

    // WCAG 2.2 general and red flash thresholds, including the exception for fine, balanced patterns.
    // https://www.w3.org/TR/WCAG22/#dfn-general-flash-and-red-flash-thresholds
    // https://www.w3.org/WAI/WCAG22/Understanding/three-flashes-or-below-threshold.html
    private async ValueTask AddFlashFindingsAsync(
        Scene scene,
        double windowStart,
        double windowEnd,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        List<SceneCheckFinding> findings,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        Rational rate = scene.GetFrameRate();
        long first = FirstFlashFrameAtOrAfter(MediaTime.FromSeconds(windowStart), rate);
        long end = FirstFlashFrameAtOrAfter(MediaTime.FromSeconds(windowEnd), rate);
        if (end <= first) return;

        int count = (int)Math.Min(end - first, Math.Max(1, options.MaxFlashFrames));
        var times = new MediaTime[count];
        for (int index = 0; index < times.Length; index++)
        {
            times[index] = MediaTime.FromFrames(first + index, rate);
        }

        double measuredEnd = windowEnd;
        if (count < end - first)
        {
            measuredEnd = MediaTime.FromFrames(first + count, rate).ToSeconds();
            warnings.Add(
                $"flashes measured the first {count} frames. Pass startSeconds and durationSeconds to check the unmeasured range from {N(measuredEnd)} to {N(windowEnd)} s.");
        }

        double areaShare = options.FlashAreaShare is > 0 and <= 1
            ? options.FlashAreaShare
            : SceneCheckOptions.DefaultFlashAreaShare;
        PixelSize size = scene.FrameSize.Value;
        float renderScale = FlashRenderLongSide / (float)Math.Max(size.Width, size.Height);
        var frames = new FlashFrameAnalyzer(count, areaShare);
        SweepResult sweep = await SweepAsync(
            scene, times, options with { RenderScale = renderScale }, fonts, ignoreIds,
            false, false, false, false, cancellationToken, frames.Measure).ConfigureAwait(false);
        warnings.AddRange(sweep.Warnings);

        // A trailing one-second window (t - 1, t] contains ceil(fps) frame instants, including at NTSC rates.
        int windowFrames = (int)Math.Min(count, Math.Ceiling(rate.ToDouble()));
        string reference = FormattableString.Invariant(
            $"WCAG 2.3.1: at most three general and three red flashes in any one second, flashing over at least {areaShare:P0} of the frame");
        AddFlashRanges(findings, times, frames.GeneralShares, windowFrames, measuredEnd, "general", reference);
        AddFlashRanges(findings, times, frames.RedShares, windowFrames, measuredEnd, "red", reference);
    }

    private static long FirstFlashFrameAtOrAfter(MediaTime time, Rational rate)
    {
        // Compare with the actual frame timestamp because FromFrames rounds to a whole flick.
        long frame = time.ToFrame(rate, MidpointRounding.ToNegativeInfinity);
        return MediaTime.FromFrames(frame, rate) < time ? frame + 1 : frame;
    }

    private static void AddFlashRanges(
        List<SceneCheckFinding> findings,
        MediaTime[] times,
        double[] shares,
        int windowFrames,
        double measuredEnd,
        string kind,
        string reference)
    {
        int transitions = 0;
        int rangeStart = -1;
        int peakTransitions = 0;
        for (int index = 0; index < shares.Length; index++)
        {
            if (shares[index] > 0) transitions++;
            if (index >= windowFrames && shares[index - windowFrames] > 0) transitions--;

            if (transitions > FlashTransitionLimit)
            {
                if (rangeStart < 0) rangeStart = Math.Max(0, index - windowFrames + 1);
                peakTransitions = Math.Max(peakTransitions, transitions);
            }
            else if (rangeStart >= 0)
            {
                AddFinding(index);
                rangeStart = -1;
                peakTransitions = 0;
            }
        }

        if (rangeStart >= 0) AddFinding(shares.Length);

        void AddFinding(int endIndex)
        {
            double peakShare = 0;
            for (int index = rangeStart; index < endIndex; index++)
            {
                peakShare = Math.Max(peakShare, shares[index]);
            }

            double endSeconds = endIndex < times.Length ? times[endIndex].ToSeconds() : measuredEnd;
            findings.Add(new SceneCheckFinding(
                SceneCheckCodes.FlashRate,
                null,
                null,
                null,
                null,
                new SceneCheckTimeRange(Round(times[rangeStart].ToSeconds()), Round(endSeconds)),
                $"{N(peakTransitions / 2d)} {kind} flashes per second",
                reference,
                Detail: FormattableString.Invariant($"Peak flashing share was {peakShare:P2} of the frame.")));
        }
    }

    private sealed class FlashFrameAnalyzer(int frameCount, double areaShare)
    {
        private FlashBlock[]? _blocks;
        private int _frameIndex;

        public double[] GeneralShares { get; } = new double[frameCount];

        public double[] RedShares { get; } = new double[frameCount];

        public void Measure(Bitmap bitmap)
        {
            int columns = (bitmap.Width + FlashBlockSize - 1) / FlashBlockSize;
            int rows = (bitmap.Height + FlashBlockSize - 1) / FlashBlockSize;
            _blocks ??= new FlashBlock[columns * rows];
            int rising = 0;
            int falling = 0;
            int toRed = 0;
            int fromRed = 0;

            for (int row = 0; row < rows; row++)
            {
                int y = row * FlashBlockSize;
                int height = Math.Min(FlashBlockSize, bitmap.Height - y);
                for (int column = 0; column < columns; column++)
                {
                    int x = column * FlashBlockSize;
                    int width = Math.Min(FlashBlockSize, bitmap.Width - x);
                    int pixels = width * height;
                    (double r, double g, double b) = AverageFlashBlock(bitmap, x, y, width, height);
                    double luminance = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                    FlashRedState red = FlashRedState.FromLinearRgb(r, g, b);
                    ref FlashBlock block = ref _blocks[(row * columns) + column];
                    if (_frameIndex == 0)
                    {
                        block = new FlashBlock(luminance, red);
                        continue;
                    }

                    FlashDirection general = block.TrackLuminance(luminance);
                    if (general == FlashDirection.Rising) rising += pixels;
                    if (general == FlashDirection.Falling) falling += pixels;

                    FlashDirection redTransition = block.TrackRed(red);
                    if (redTransition == FlashDirection.Rising) toRed += pixels;
                    if (redTransition == FlashDirection.Falling) fromRed += pixels;
                }
            }

            // The larger direction contributes one scene transition when its area meets the threshold.
            double pixelCount = bitmap.Width * bitmap.Height;
            double generalShare = Math.Max(rising, falling) / pixelCount;
            double redShare = Math.Max(toRed, fromRed) / pixelCount;
            GeneralShares[_frameIndex] = generalShare >= areaShare ? generalShare : 0;
            RedShares[_frameIndex] = redShare >= areaShare ? redShare : 0;
            _frameIndex++;
        }
    }

    private static (double R, double G, double B) AverageFlashBlock(
        Bitmap bitmap, int x, int y, int width, int height)
    {
        // Snapshots already contain decoded linear-sRGB, premultiplied by alpha. These RGB values
        // are the result of compositing over opaque black, whose contribution is zero.
        double red = 0;
        double green = 0;
        double blue = 0;
        for (int row = y; row < y + height; row++)
        {
            foreach (RgbaF16 pixel in bitmap.GetRow<RgbaF16>(row).Slice(x, width))
            {
                red += ToSdrChannel(pixel.R);
                green += ToSdrChannel(pixel.G);
                blue += ToSdrChannel(pixel.B);
            }
        }

        double area = width * height;
        return (red / area, green / area, blue / area);

        static double ToSdrChannel(Half channel)
        {
            float value = (float)channel;
            return float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        }
    }

    private enum FlashDirection
    {
        None,
        Rising,
        Falling
    }

    private struct FlashBlock(double luminance, FlashRedState red)
    {
        private double _luminanceExtreme = luminance;
        private FlashDirection _lastLuminanceDirection;
        // The state at the last red transition, so that a slow change counts once it has gone far enough.
        private FlashRedState _redAnchor = red;
        private FlashDirection _lastRedDirection;

        public FlashDirection TrackLuminance(double current)
        {
            double delta = current - _luminanceExtreme;
            FlashDirection direction = delta > 0 ? FlashDirection.Rising : FlashDirection.Falling;
            if (direction == _lastLuminanceDirection)
            {
                _luminanceExtreme = current;
                return FlashDirection.None;
            }

            if (Math.Abs(delta) < 0.1 || Math.Min(current, _luminanceExtreme) >= 0.8)
                return FlashDirection.None;

            _luminanceExtreme = current;
            _lastLuminanceDirection = direction;
            return direction;
        }

        // WCAG 2.2: a red transition goes to or from a saturated red, and the two states lie more than 0.2 apart in the
        // CIE 1976 u'v' chromaticity diagram. Rising means to red, falling from red.
        public FlashDirection TrackRed(FlashRedState current)
        {
            if (!(_redAnchor.Saturated || current.Saturated) || FlashRedState.Distance(_redAnchor, current) <= 0.2)
                return FlashDirection.None;

            FlashDirection direction = current.Saturated == _redAnchor.Saturated
                // Between two saturated reds far apart, which is rare, alternate so that a pair still counts once.
                ? _lastRedDirection == FlashDirection.Rising ? FlashDirection.Falling : FlashDirection.Rising
                : current.Saturated ? FlashDirection.Rising : FlashDirection.Falling;
            _redAnchor = current;
            _lastRedDirection = direction;
            return direction;
        }
    }

    private readonly record struct FlashRedState(bool Saturated, double U, double V)
    {
        // The D65 white point's u'v', which every gray shares. Black takes it as well, having no chromaticity of its own.
        private const double WhiteU = 0.19784;
        private const double WhiteV = 0.46832;

        public static FlashRedState FromLinearRgb(double r, double g, double b)
        {
            bool saturated = r > 0 && r >= 0.8 * (r + g + b);
            double x = (0.4124564 * r) + (0.3575761 * g) + (0.1804375 * b);
            double y = (0.2126729 * r) + (0.7151522 * g) + (0.0721750 * b);
            double z = (0.0193339 * r) + (0.1191920 * g) + (0.9503041 * b);
            double sum = x + (15 * y) + (3 * z);
            return sum > 1e-9
                ? new FlashRedState(saturated, 4 * x / sum, 9 * y / sum)
                : new FlashRedState(saturated, WhiteU, WhiteV);
        }

        public static double Distance(FlashRedState a, FlashRedState b)
        {
            double du = a.U - b.U;
            double dv = a.V - b.V;
            return Math.Sqrt((du * du) + (dv * dv));
        }
    }
}
