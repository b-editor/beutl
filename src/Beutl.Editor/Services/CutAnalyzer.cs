using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;

namespace Beutl.Editor.Services;

internal sealed record VideoCapture(
    string Path,
    TimeRange ClipRange,
    MediaTime Offset,
    double Speed,
    bool Loop,
    VideoDeinterlaceOptions Deinterlace,
    Rational SceneFrameRate);

internal sealed class CutAnalyzer(DecoderRegistry decoders)
{
    // Upper bound on scored samples. A stride keeps long clips bounded, and the minimum interval
    // still separates neighbouring cuts at the resulting sample spacing.
    private const int MaxSamples = 9000;
    // The lowest threshold the panel accepts. Strided pairs at or above it are decoded frame by
    // frame, so every selectable threshold gets cuts on the exact frame.
    private const double RefineFloor = 0.01;
    private const int HistogramBins = 32;
    private const int MaxSampleWidth = 160;
    private const int MaxSampleHeight = 90;
    private const int RequestedThumbnailHeight = 90;

    internal Task<CutDetectionResult> AnalyzeClipAsync(VideoCapture capture, CancellationToken cancellationToken,
        IProgress<int>? progress = null)
        => Task.Run(() => AnalyzeClip(capture, cancellationToken, progress), cancellationToken);

    // Times in the result are seconds of the file.
    internal Task<CutDetectionResult> AnalyzeFileAsync(string path, MediaTime start, MediaTime? duration,
        CancellationToken cancellationToken)
        => Task.Run(() => AnalyzeFile(path, start, duration, cancellationToken), cancellationToken);

    private CutDetectionResult AnalyzeClip(VideoCapture capture, CancellationToken cancellationToken,
        IProgress<int>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using MediaReader reader = Open(capture.Path, capture.Deinterlace);
        (Rational rate, long frameCount) = ReadInfo(reader);
        // Rendering wraps a loop at the declared duration, so a loop keeps the declared frame count.
        if (!capture.Loop) frameCount = CountReadableFrames(reader, frameCount, cancellationToken);
        return Analyze(reader, rate, frameCount, capture, cancellationToken, progress);
    }

    private CutDetectionResult AnalyzeFile(string path, MediaTime start, MediaTime? duration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VideoDeinterlaceOptions deinterlace = VideoDeinterlaceOptions.Default;
        using MediaReader reader = Open(path, deinterlace);
        (Rational rate, long frameCount) = ReadInfo(reader);
        frameCount = CountReadableFrames(reader, frameCount, cancellationToken);
        MediaTime fileDuration = MediaTime.FromFrames(frameCount, rate);
        if (start >= fileDuration)
            throw new ArgumentOutOfRangeException(nameof(start), start, "The window starts at or after the end of the file.");

        long firstFrame = start.ToFrame(rate, MidpointRounding.ToNegativeInfinity);
        MediaTime windowStart = MediaTime.FromFrames(firstFrame, rate);
        MediaTime end = fileDuration;
        if (duration is { } length)
        {
            Int128 candidate = (Int128)start.Flicks + length.Flicks;
            if (candidate < fileDuration.Flicks) end = new MediaTime((long)candidate);
        }
        long lastFrame = end.ToFrame(rate, MidpointRounding.ToPositiveInfinity);
        MediaTime windowEnd = MediaTime.FromFrames(lastFrame, rate);
        var capture = new VideoCapture(
            path,
            new TimeRange(windowStart, windowEnd - windowStart),
            windowStart,
            1,
            false,
            deinterlace,
            rate);
        return Analyze(reader, rate, frameCount, capture, cancellationToken, progress: null);
    }

    private MediaReader Open(string path, VideoDeinterlaceOptions deinterlace)
        => MediaReader.Open(path, new MediaOptions(MediaMode.Video)
        {
            IsBackground = true,
            PreferProxy = false,
            Deinterlace = deinterlace,
            // Decoders that can scale return a smaller frame; others are reduced while sampling.
            VideoThumbnailHeight = RequestedThumbnailHeight,
        }, decoders);

    private static (Rational Rate, long FrameCount) ReadInfo(MediaReader reader)
    {
        if (!reader.HasVideo) throw new InvalidDataException(Strings.CutDetection_NoFrames);
        VideoStreamInfo info = reader.VideoInfo;
        Rational rate = info.FrameRate;
        if (rate.Numerator <= 0 || rate.Denominator <= 0)
            throw new InvalidDataException(Strings.CutDetection_NoFrames);

        double durationSeconds = info.Duration.ToDouble();
        long frameCount = info.NumFrames > 0 ? info.NumFrames
            : durationSeconds > 0 ? MediaTime.FromSeconds(durationSeconds).ToFrame(rate, MidpointRounding.AwayFromZero)
            : 0;
        if (frameCount <= 0) throw new InvalidDataException(Strings.CutDetection_NoFrames);
        return (rate, frameCount);
    }

    // Some containers declare only a duration that also covers their audio, so the frame count derived from it can run
    // past the last video frame. Only the tail is tested here; an unreadable frame before it still fails the analysis.
    private static long CountReadableFrames(MediaReader reader, long frameCount, CancellationToken cancellationToken)
    {
        if (CanRead(frameCount - 1)) return frameCount;

        long readable = 0;
        long unreadable = frameCount - 1;
        while (readable < unreadable)
        {
            long middle = readable + (unreadable - readable) / 2;
            if (CanRead(middle)) readable = middle + 1;
            else unreadable = middle;
        }

        return readable > 0 ? readable : throw new InvalidDataException(Strings.CutDetection_NoFrames);

        bool CanRead(long frame)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.ReadVideo((int)frame, out Ref<Bitmap>? bitmap)) return false;
            bitmap.Dispose();
            return true;
        }
    }

    private static CutDetectionResult Analyze(MediaReader reader, Rational rate, long frameCount,
        VideoCapture capture, CancellationToken cancellationToken, IProgress<int>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MediaTime sourceDuration = MediaTime.FromFrames(frameCount, rate);
        double speed = Math.Max(capture.Speed, 0.0001);
        MediaTime sourceSpan = new((long)Math.Round(capture.ClipRange.Duration.Flicks * speed, MidpointRounding.AwayFromZero));
        long startFrame = capture.Offset.ToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime endSource = capture.Offset + sourceSpan;
        long endFrame;
        if (capture.Loop)
        {
            endFrame = startFrame + sourceSpan.ToFrame(rate, MidpointRounding.AwayFromZero);
        }
        else
        {
            long firstFrame = Math.Max(0, startFrame);
            long lastFrame = Math.Min(frameCount - 1, endSource.ToFrame(rate, MidpointRounding.AwayFromZero));
            startFrame = firstFrame;
            endFrame = lastFrame;
        }

        long sampleSpan = endFrame - startFrame;
        if (sampleSpan <= 0)
        {
            return new CutDetectionResult([], capture.ClipRange, capture.SceneFrameRate)
            {
                SourceFrameRate = rate,
                SourceDuration = sourceDuration,
                SampleStride = 1,
            };
        }
        int stride = (int)Math.Max(1, (sampleSpan + MaxSamples - 2) / (MaxSamples - 1));
        int count = (int)((sampleSpan + stride - 1) / stride) + 1;
        progress?.Report(0);

        var frames = new List<CutFrameScore>(count);
        double[]? previous = null;
        int reported = 0;
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long offset = (long)i * stride;
            double[] histogram = ReadHistogram(offset);
            double score = previous == null ? 0 : HistogramDistance(previous, histogram);
            long cutOffset = offset;
            // A strided pair only says a change happened somewhere in between; decode the skipped
            // frames and keep the sharpest consecutive change, so the cut lands on its real frame
            // and a gradual change over the stride does not score as a hard cut.
            if (stride > 1 && previous != null && score >= RefineFloor)
                (cutOffset, score) = Refine(offset - stride, previous, histogram);
            frames.Add(new CutFrameScore(SceneTimeAt(cutOffset), score) { SourceFrame = FrameAt(cutOffset) });
            previous = histogram;

            int percent = (int)((long)(i + 1) * 100 / count);
            if (percent > reported)
            {
                reported = percent;
                progress?.Report(percent);
            }
        }

        return new CutDetectionResult(frames, capture.ClipRange, capture.SceneFrameRate)
        {
            SourceFrameRate = rate,
            SourceDuration = sourceDuration,
            SampleStride = stride,
        };

        // Returns the offset of the later frame of the most different consecutive pair, and their distance.
        (long Offset, double Score) Refine(long fromOffset, double[] fromHistogram, double[] toHistogram)
        {
            long best = fromOffset + stride;
            double bestScore = -1;
            double[] before = fromHistogram;
            for (long offset = fromOffset + 1; offset <= fromOffset + stride; offset++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double[] current = offset == fromOffset + stride ? toHistogram : ReadHistogram(offset);
                double distance = HistogramDistance(before, current);
                if (distance > bestScore)
                {
                    bestScore = distance;
                    best = offset;
                }

                before = current;
            }

            return (best, bestScore);
        }

        long FrameAt(long offset)
        {
            long frame = startFrame + offset;
            if (capture.Loop) return Wrap(frame, frameCount);
            return Math.Min(frame, frameCount - 1);
        }

        double[] ReadHistogram(long offset)
        {
            if (!reader.ReadVideo((int)FrameAt(offset), out Ref<Bitmap>? bitmap))
            {
                // A dropped frame makes the remaining scores discontinuous; a partial list
                // would look complete and offer cuts that were never verified.
                throw new InvalidDataException(Strings.CutDetection_NoFrames);
            }

            using (bitmap) return ComputeHistogram(bitmap.Value);
        }

        // Scene time advances with source time; for a loop it keeps moving forward even though
        // the decoded frame index wraps.
        MediaTime SceneTimeAt(long offset)
        {
            long frame = capture.Loop ? startFrame + offset : FrameAt(offset);
            MediaTime elapsed = MediaTime.FromFrames(frame, rate) - capture.Offset;
            return capture.ClipRange.Start + new MediaTime((long)Math.Round(elapsed.Flicks / speed,
                MidpointRounding.AwayFromZero));
        }
    }

    private static long Wrap(long frame, long count)
    {
        long remainder = frame % count;
        return remainder < 0 ? remainder + count : remainder;
    }

    // A 32-bin luma histogram ignores small motion and chroma noise while still separating
    // solid shots, and its normalized L1 distance is cheap for thousands of frames.
    private static double[] ComputeHistogram(Bitmap bitmap)
    {
        Bitmap? converted = null;
        try
        {
            Bitmap source = bitmap;
            if (bitmap.ColorType != BitmapColorType.Bgra8888)
            {
                converted = bitmap.Convert(BitmapColorType.Bgra8888, colorSpace: BitmapColorSpace.Srgb);
                source = converted;
            }

            int stepX = Math.Max(1, (source.Width + MaxSampleWidth - 1) / MaxSampleWidth);
            int stepY = Math.Max(1, (source.Height + MaxSampleHeight - 1) / MaxSampleHeight);
            var histogram = new double[HistogramBins];
            long samples = 0;
            for (int y = 0; y < source.Height; y += stepY)
            {
                Span<Bgra8888> row = source.GetRow<Bgra8888>(y);
                for (int x = 0; x < row.Length; x += stepX)
                {
                    Bgra8888 pixel = row[x];
                    double luma = (0.0722 * pixel.B + 0.7152 * pixel.G + 0.2126 * pixel.R) / 255d;
                    int bin = Math.Clamp((int)(luma * HistogramBins), 0, HistogramBins - 1);
                    histogram[bin]++;
                    samples++;
                }
            }

            if (samples > 0)
            {
                for (int i = 0; i < histogram.Length; i++) histogram[i] /= samples;
            }

            return histogram;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    // Half the L1 distance maps identical distributions to 0 and disjoint ones to 1.
    private static double HistogramDistance(double[] left, double[] right)
    {
        double distance = 0;
        for (int i = 0; i < left.Length; i++) distance += Math.Abs(left[i] - right[i]);
        return distance * 0.5;
    }
}
