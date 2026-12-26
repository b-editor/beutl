using System.Diagnostics;
using System.Threading.Channels;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    // The long side of the rendered frames, and the side of a block. Both keep the 32 x 18 grid of blocks.
    private const int FlashRenderLongSide = 128;
    private const int FlashBlockSize = 4;
    private const int FlashTransitionLimit = 6;

    // Frames read back from the GPU at once, so that it draws the next frames while earlier ones transfer.
    private const int FlashMaxReadsInFlight = 8;

    // Frames read back and waiting for the block analysis, which runs beside the rendering.
    private const int FlashMaxQueuedFrames = 16;

    // WCAG 2.2 general and red flash thresholds, including the exception for fine, balanced patterns.
    // https://www.w3.org/TR/WCAG22/#dfn-general-flash-and-red-flash-thresholds
    // https://www.w3.org/WAI/WCAG22/Understanding/three-flashes-or-below-threshold.html
    private async ValueTask AddFlashFindingsAsync(
        Scene scene,
        double windowStart,
        double windowEnd,
        SceneCheckOptions options,
        FontManager fonts,
        List<SceneCheckFinding> findings,
        List<string> warnings,
        CancellationToken cancellationToken
    )
    {
        Rational rate = scene.GetFrameRate();
        long first = FirstFlashFrameAtOrAfter(MediaTime.FromSeconds(windowStart), rate);
        long end = FirstFlashFrameAtOrAfter(MediaTime.FromSeconds(windowEnd), rate);
        if (end <= first)
            return;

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
                $"flashes measured the first {count} frames. Pass startSeconds and durationSeconds to check the unmeasured range from {N(measuredEnd)} to {N(windowEnd)} s."
            );
        }

        double areaShare = options.FlashAreaShare is > 0 and <= 1
            ? options.FlashAreaShare
            : SceneCheckOptions.DefaultFlashAreaShare;
        PixelSize size = scene.FrameSize.Value;
        float renderScale = FlashRenderLongSide / (float)Math.Max(size.Width, size.Height);
        // Without checks, the default run leaves flashes to the frames around cuts and fast keyframe changes.
        bool fastChangesOnly = options.Checks is not { Count: > 0 };
        bool[] plan = options.SkipStaticFlashFrames
            ? PlanFlashRenders(scene, times, rate, fastChangesOnly)
            : [.. Enumerable.Repeat(true, times.Length)];
        if (fastChangesOnly && options.SkipStaticFlashFrames)
        {
            int unmeasured =
                PlanFlashRenders(scene, times, rate).Count(static render => render)
                - plan.Count(static render => render);
            if (unmeasured > 0)
            {
                warnings.Add(
                    $"flashes measured only the frames around cuts and fast keyframe changes, since checks was omitted; {unmeasured} more frames can differ from the frame before them through smooth motion, expressions, video or other changing content. Name flashes in checks to measure them."
                );
            }
        }

        var frames = new FlashFrameAnalyzer(count, areaShare);
        warnings.AddRange(
            await SweepFlashFramesAsync(scene, times, plan, renderScale, fonts, frames, cancellationToken)
                .ConfigureAwait(false)
        );

        // A trailing one-second window (t - 1, t] contains ceil(fps) frame instants, including at NTSC rates.
        int windowFrames = (int)Math.Min(count, Math.Ceiling(rate.ToDouble()));
        string reference = FormattableString.Invariant(
            $"WCAG 2.3.1: at most three general and three red flashes in any one second, flashing over at least {areaShare * 100:0.##} % of the frame"
        );
        AddFlashRanges(findings, times, frames.GeneralShares, windowFrames, measuredEnd, "general", reference);
        AddFlashRanges(findings, times, frames.RedShares, windowFrames, measuredEnd, "red", reference);
    }

    // Renders the planned frames and hands each to the analysis in order. The GPU reads are not waited for one by
    // one: up to FlashMaxReadsInFlight frames are in flight, and the block analysis runs on its own thread beside the
    // rendering. Frames the plan leaves out equal the frame before them and add no transition.
    // The rendering runs in slices on the render thread, so that preview renders queued meanwhile run between them.
    private async ValueTask<List<string>> SweepFlashFramesAsync(
        Scene scene,
        MediaTime[] times,
        bool[] plan,
        float renderScale,
        FontManager fonts,
        FlashFrameAnalyzer analyzer,
        CancellationToken cancellationToken
    )
    {
        var warnings = new List<string>();
        int[] frames = [.. Enumerable.Range(0, times.Length).Where(index => plan[index])];
        // Read requests in the order they were made, and frames read back that the analysis has not taken yet.
        var reads = new Queue<(int Index, Task<Bitmap> Read)>();
        var finished = new Queue<(int Index, Bitmap Frame)>();
        Channel<(int Index, Bitmap Frame)> queue = Channel.CreateBounded<(int Index, Bitmap Frame)>(
            new BoundedChannelOptions(FlashMaxQueuedFrames) { SingleReader = true, SingleWriter = true }
        );
        Task measuring = Task.Run(
            async () =>
            {
                try
                {
                    await foreach ((int index, Bitmap frame) in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        using (frame)
                        {
                            analyzer.Measure(index, frame);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // The writer waits for room in the queue, so it is told why nothing will take more.
                    queue.Writer.TryComplete(ex);
                    throw;
                }
            },
            CancellationToken.None
        );

        SceneRenderer? renderer = null;
        IReadOnlyList<(EngineObject Owner, Beutl.NodeGraph.GraphModel Root)>? graphRoots = null;
        var seenFailures = new HashSet<string>(StringComparer.Ordinal);
        int next = 0;
        try
        {
            while (next < frames.Length || reads.Count > 0 || finished.Count > 0)
            {
                if (next < frames.Length && reads.Count < FlashMaxReadsInFlight)
                {
                    await RenderThread
                        .Dispatcher.InvokeAsync(
                            () =>
                            {
                                renderer ??= ExportRendererFactory.Create(scene, fonts, decoders, renderScale);
                                long sliceStart = Stopwatch.GetTimestamp();
                                do
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    int index = frames[next++];
                                    CompositionFrame frame = renderer.Compositor.EvaluateGraphics(
                                        scene.FromWindowTime(times[index])
                                    );
                                    renderer.Render(frame);

                                    graphRoots ??= NodeGraphDiagnostics.ListGraphRoots(scene);
                                    foreach (string failure in NodeGraphDiagnostics.CollectRenderFailures(graphRoots))
                                    {
                                        if (seenFailures.Add(failure))
                                            warnings.Add(failure);
                                    }

                                    reads.Enqueue((index, renderer.SnapshotAsync(drainReclaimOnCompletion: true)));
                                    // A read the GPU finished meanwhile makes room for the next frame.
                                    while (
                                        reads.TryPeek(out (int Index, Task<Bitmap> Read) head)
                                        && head.Read.IsCompletedSuccessfully
                                    )
                                    {
                                        reads.Dequeue();
                                        finished.Enqueue((head.Index, head.Read.Result));
                                    }
                                } while (
                                    next < frames.Length
                                    && reads.Count < FlashMaxReadsInFlight
                                    && finished.Count < FlashMaxQueuedFrames
                                    && Stopwatch.GetElapsedTime(sliceStart) < s_sweepSlice
                                );
                            },
                            ct: cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                while (finished.Count > 0)
                {
                    await queue.Writer.WriteAsync(finished.Peek(), cancellationToken).ConfigureAwait(false);
                    finished.Dequeue();
                }

                // Only when nothing more can be rendered meanwhile, wait for the oldest read; the dispatcher completes
                // it between its other work.
                if (reads.Count > 0 && (next >= frames.Length || reads.Count >= FlashMaxReadsInFlight))
                {
                    (int index, Task<Bitmap> read) = reads.Peek();
                    Bitmap frame = await read.WaitAsync(cancellationToken).ConfigureAwait(false);
                    reads.Dequeue();
                    finished.Enqueue((index, frame));
                }
            }

            queue.Writer.Complete();
            await measuring.ConfigureAwait(false);
        }
        finally
        {
            queue.Writer.TryComplete();
            while (finished.TryDequeue(out (int Index, Bitmap Frame) item))
            {
                item.Frame.Dispose();
            }

            // A read in flight owns its bitmap until it completes, and the renderer has to outlive the reads on it.
            while (reads.TryDequeue(out (int Index, Task<Bitmap> Read) item))
            {
                try
                {
                    (await item.Read.ConfigureAwait(false)).Dispose();
                }
                catch (Exception)
                {
                    // The failure that ended the sweep is the one to report.
                }
            }

            try
            {
                await measuring.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observed here only so that it is not left unobserved; a sweep that finished has seen it above.
            }

            if (renderer is not null)
            {
                // The renderer belongs to the render thread.
                await RenderThread.Dispatcher.InvokeAsync(() => renderer.Dispose()).ConfigureAwait(false);
            }
        }

        return warnings;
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
        string reference
    )
    {
        int transitions = 0;
        int rangeStart = -1;
        int peakTransitions = 0;
        for (int index = 0; index < shares.Length; index++)
        {
            if (shares[index] > 0)
                transitions++;
            if (index >= windowFrames && shares[index - windowFrames] > 0)
                transitions--;

            if (transitions > FlashTransitionLimit)
            {
                if (rangeStart < 0)
                    rangeStart = Math.Max(0, index - windowFrames + 1);
                peakTransitions = Math.Max(peakTransitions, transitions);
            }
            else if (rangeStart >= 0)
            {
                AddFinding(index);
                rangeStart = -1;
                peakTransitions = 0;
            }
        }

        if (rangeStart >= 0)
            AddFinding(shares.Length);

        void AddFinding(int endIndex)
        {
            double peakShare = 0;
            for (int index = rangeStart; index < endIndex; index++)
            {
                peakShare = Math.Max(peakShare, shares[index]);
            }

            double endSeconds = endIndex < times.Length ? times[endIndex].ToSeconds() : measuredEnd;
            findings.Add(
                new SceneCheckFinding(
                    SceneCheckCodes.FlashRate,
                    null,
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(Round(times[rangeStart].ToSeconds()), Round(endSeconds)),
                    $"{N(peakTransitions / 2d)} {kind} flashes per second",
                    reference,
                    Detail: FormattableString.Invariant($"Peak flashing share was {peakShare:P2} of the frame.")
                )
            );
        }
    }

    private sealed class FlashFrameAnalyzer(int frameCount, double areaShare)
    {
        private FlashBlock[]? _blocks;

        public double[] GeneralShares { get; } = new double[frameCount];

        public double[] RedShares { get; } = new double[frameCount];

        // Frames arrive in order, and the first sets each block's starting level.
        public void Measure(int frameIndex, Bitmap bitmap)
        {
            int columns = (bitmap.Width + FlashBlockSize - 1) / FlashBlockSize;
            int rows = (bitmap.Height + FlashBlockSize - 1) / FlashBlockSize;
            bool first = _blocks is null;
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
                    if (first)
                    {
                        block = new FlashBlock(luminance, red);
                        continue;
                    }

                    FlashDirection general = block.TrackLuminance(luminance);
                    if (general == FlashDirection.Rising)
                        rising += pixels;
                    if (general == FlashDirection.Falling)
                        falling += pixels;

                    FlashDirection redTransition = block.TrackRed(red);
                    if (redTransition == FlashDirection.Rising)
                        toRed += pixels;
                    if (redTransition == FlashDirection.Falling)
                        fromRed += pixels;
                }
            }

            // The larger direction contributes one scene transition when its area meets the threshold.
            double pixelCount = bitmap.Width * bitmap.Height;
            double generalShare = Math.Max(rising, falling) / pixelCount;
            double redShare = Math.Max(toRed, fromRed) / pixelCount;
            GeneralShares[frameIndex] = generalShare >= areaShare ? generalShare : 0;
            RedShares[frameIndex] = redShare >= areaShare ? redShare : 0;
        }
    }

    private static (double R, double G, double B) AverageFlashBlock(Bitmap bitmap, int x, int y, int width, int height)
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
        Falling,
    }

    private struct FlashBlock(double luminance, FlashRedState red)
    {
        // The lowest and highest luminance since the last transition. A rise is measured from the low and a fall from
        // the high, so that a slow change counts once it has gone far enough, and a reversal from its turning point.
        private double _luminanceLow = luminance;
        private double _luminanceHigh = luminance;
        private FlashDirection _lastLuminanceDirection;

        // Since the last red transition, the saturated red nearest to the red primary and the other color farthest
        // from it, for the same reasons.
        private FlashRedState? _red = red.Saturated ? red : null;
        private FlashRedState? _nonRed = red.Saturated ? null : red;
        private FlashDirection _lastRedDirection;

        public FlashDirection TrackLuminance(double current)
        {
            if (
                _lastLuminanceDirection != FlashDirection.Rising
                && current - _luminanceLow >= 0.1
                && _luminanceLow < 0.8
            )
                return CountLuminance(FlashDirection.Rising, current);

            if (_lastLuminanceDirection != FlashDirection.Falling && _luminanceHigh - current >= 0.1 && current < 0.8)
                return CountLuminance(FlashDirection.Falling, current);

            _luminanceLow = Math.Min(_luminanceLow, current);
            _luminanceHigh = Math.Max(_luminanceHigh, current);
            return FlashDirection.None;
        }

        // WCAG 2.2: a red transition goes to or from a saturated red, and the two states lie more than 0.2 apart in the
        // CIE 1976 u'v' chromaticity diagram. Two saturated reds lie at most 0.15 apart, so the other state is never a
        // saturated red. Rising means to red, falling from red.
        public FlashDirection TrackRed(FlashRedState current)
        {
            if (current.Saturated)
            {
                if (
                    _lastRedDirection != FlashDirection.Rising
                    && _nonRed is { } before
                    && FlashRedState.Distance(before, current) > 0.2
                )
                {
                    return CountRed(FlashDirection.Rising, current);
                }

                if (_red is not { } nearest || current.RedDistance < nearest.RedDistance)
                    _red = current;
            }
            else
            {
                if (
                    _lastRedDirection != FlashDirection.Falling
                    && _red is { } before
                    && FlashRedState.Distance(before, current) > 0.2
                )
                {
                    return CountRed(FlashDirection.Falling, current);
                }

                if (_nonRed is not { } farthest || current.RedDistance > farthest.RedDistance)
                    _nonRed = current;
            }

            return FlashDirection.None;
        }

        private FlashDirection CountLuminance(FlashDirection direction, double current)
        {
            _luminanceLow = current;
            _luminanceHigh = current;
            _lastLuminanceDirection = direction;
            return direction;
        }

        private FlashDirection CountRed(FlashDirection direction, FlashRedState current)
        {
            _red = current.Saturated ? current : null;
            _nonRed = current.Saturated ? null : current;
            _lastRedDirection = direction;
            return direction;
        }
    }

    private readonly record struct FlashRedState(bool Saturated, double U, double V)
    {
        // The D65 white point's u'v', which every gray shares. Black takes it as well, having no chromaticity of its own.
        private const double WhiteU = 0.19784;
        private const double WhiteV = 0.46832;

        // The sRGB red primary's u'v'.
        private const double RedU = 0.45070;
        private const double RedV = 0.52289;

        public double RedDistance => Math.Sqrt(((U - RedU) * (U - RedU)) + ((V - RedV) * (V - RedV)));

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
