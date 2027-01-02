using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Media.Decoding.APNG;
using Beutl.Media.Decoding.APNG.Chunks;
using Beutl.Media.Source;
using Beutl.Utilities;
using SkiaSharp;

namespace Beutl.Media.Decoding;

public class AnimatedPngReader : MediaReader
{
    // Delays given as unrelated fractions can share only a grid far finer than any display.
    private const long FinestFrameRate = 1000;

    private APNG.APNG _apng;
    private readonly int _frameCount;
    // Where each frame ends within one cycle, and how long one sampled frame lasts, in the same ticks.
    private readonly long[] _frameEnds;
    private readonly long _interval;
    private readonly long _cycleDuration;
    private FrameCache? _lastFrame;

    public AnimatedPngReader(string file)
    {
        _apng = new APNG.APNG(file);
        // Without acTL before its image data the file is a still PNG, which the image decoders open.
        if (_apng.IsSimplePNG)
            throw new NotSupportedException("The file is not an animated PNG.");

        _frameCount = _apng.Frames.Length;
        _frameEnds = new long[_frameCount];
        var size = new PixelSize(_apng.IHDRChunk.Width, _apng.IHDRChunk.Height);
        if (_frameCount == 0)
        {
            VideoInfo = new VideoStreamInfo("APNG", Rational.Zero, size, Rational.Zero);
            return;
        }

        Rational[] delays = [.. _apng.Frames.Select(frame => FrameDelay(frame.fcTLChunk!).Simplify())];
        if (TryFindGrid(delays, out long ticksPerSecond, out _interval))
        {
            for (int i = 0; i < _frameCount; i++)
            {
                _cycleDuration += delays[i].Numerator * (ticksPerSecond / delays[i].Denominator);
                _frameEnds[i] = _cycleDuration;
            }

            VideoInfo = new VideoStreamInfo("APNG", _cycleDuration / _interval, size,
                new Rational(ticksPerSecond, _interval).Simplify());
        }
        else
        {
            // Boundaries are kept to the microsecond and sampled every millisecond.
            const long TicksPerMillisecond = 1000;
            ticksPerSecond = FinestFrameRate * TicksPerMillisecond;
            _interval = TicksPerMillisecond;
            double end = 0;
            for (int i = 0; i < _frameCount; i++)
            {
                end += delays[i].ToDouble();
                _frameEnds[i] = (long)Math.Round(end * ticksPerSecond);
            }

            _cycleDuration = Math.Max(_frameEnds[^1], 1);
            _frameEnds[^1] = _cycleDuration;
            VideoInfo = new VideoStreamInfo("APNG", (_cycleDuration + _interval - 1) / _interval, size,
                new Rational(FinestFrameRate));
        }
    }

    public override VideoStreamInfo VideoInfo { get; }

    public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

    public override bool HasVideo => true;

    public override bool HasAudio => false;

    // A zero numerator plays the frame as fast as possible, timed here as 1 ms; a zero denominator means
    // hundredths of a second, as the APNG specification defines.
    private static Rational FrameDelay(fcTLChunk chunk)
    {
        long delayDen = chunk.DelayDen == 0 ? 100 : chunk.DelayDen;
        return chunk.DelayNum == 0
            ? new Rational(1, 1000)
            : new Rational(chunk.DelayNum, delayDen);
    }

    // Finds the coarsest grid that includes every frame boundary, even after a long hold. False when unrelated
    // delays make that grid finer than FinestFrameRate.
    private static bool TryFindGrid(Rational[] delays, out long ticksPerSecond, out long interval)
    {
        ticksPerSecond = 1;
        interval = 0;
        bool uniform = true;
        foreach (Rational delay in delays)
        {
            uniform &= delay == delays[0];
            ticksPerSecond = MathUtilities.LeastCommonDenominator(ticksPerSecond, delay.Denominator);
            if (ticksPerSecond > 1_000_000_000)
                return false;
        }

        foreach (Rational delay in delays)
        {
            interval = MathUtilities.GreatestCommonDivisor(
                interval, delay.Numerator * (ticksPerSecond / delay.Denominator));
        }

        return uniform || interval * FinestFrameRate >= ticksPerSecond;
    }

    // Returns the frame shown at the given sample, or -1 when there is none.
    private int FindFrameIndex(int frame)
    {
        if (frame < 0 || _cycleDuration <= 0)
            return -1;

        long time = frame * _interval;
        // NumPlays == 0 loops forever.
        uint numPlays = _apng.acTLChunk!.NumPlays;
        if (numPlays != 0 && time / _cycleDuration >= numPlays)
            return -1;

        long effective = time % _cycleDuration;
        for (int i = 0; i < _frameCount; i++)
        {
            if (effective < _frameEnds[i])
                return i;
        }

        return -1;
    }

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        image = null;

        int detectedFrame = FindFrameIndex(frame);
        if (detectedFrame == -1)
            return false;

        if (_lastFrame?.Index == detectedFrame)
        {
            image = Ref<Bitmap>.Create(Bitmap.FromFixedLayout(_lastFrame.Bitmap.Copy()));
            return true;
        }

        var bitmap = RenderBitmap(detectedFrame);
        var disposeOp = _apng.Frames[detectedFrame].fcTLChunk!.DisposeOp;
        // 古いキャッシュは新しいフレームで上書きする前に必ず Dispose する。
        // 抜けていると進むたびに数 MB の SKBitmap がリークする。
        _lastFrame?.Dispose();
        if (disposeOp != DisposeOps.APNGDisposeOpBackground)
        {
            _lastFrame = new FrameCache(bitmap, detectedFrame);
        }
        else
        {
            _lastFrame = null;
        }

        image = Ref<Bitmap>.Create(Bitmap.FromFixedLayout(bitmap.Copy()));
        return true;
    }

    private SKBitmap RenderBitmap(int index)
    {
        if (index < 0 || index >= _frameCount)
            throw new ArgumentOutOfRangeException(nameof(index));

        var stack = new Stack<(Frame, int)>();
        for (int i = index; i >= 0; i--)
        {
            var info = _apng.Frames[i];
            if (i != index && info.fcTLChunk!.DisposeOp == DisposeOps.APNGDisposeOpBackground)
                break;

            stack.Push((info, i));

            if (_lastFrame is not null &&
                _lastFrame.Index == i)
            {
                break;
            }

            if (info.fcTLChunk!.BlendOp == BlendOps.APNGBlendOpSource)
            {
                break;
            }
        }

        var frameBitmap =
            new SKBitmap(new SKImageInfo(VideoInfo.FrameSize.Width, VideoInfo.FrameSize.Height, SKColorType.Bgra8888));
        using var canvas = new SKCanvas(frameBitmap);
        using var paint = new SKPaint();
        foreach ((Frame info, int i) in stack)
        {
            var fcTL = info.fcTLChunk!;
            paint.BlendMode = fcTL.BlendOp == BlendOps.APNGBlendOpOver
                ? SKBlendMode.SrcOver
                : SKBlendMode.Src;

            if (_lastFrame is not null &&
                _lastFrame.Index == i)
            {
                canvas.DrawBitmap(
                    _lastFrame.Bitmap,
                    SKRect.Create(fcTL.XOffset, fcTL.YOffset, fcTL.Width, fcTL.Height),
                    SKSamplingOptions.Default,
                    paint);
                continue;
            }

            using var tmp = SKBitmap.Decode(info.GetStream());

            canvas.DrawBitmap(
                tmp,
                SKRect.Create(fcTL.XOffset, fcTL.YOffset, fcTL.Width, fcTL.Height),
                SKSamplingOptions.Default,
                paint);
        }

        return frameBitmap;
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        sound = null;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _apng = null!;
        _lastFrame?.Dispose();
        _lastFrame = null;
    }

    private record FrameCache(SKBitmap Bitmap, int Index) : IDisposable
    {
        public void Dispose()
        {
            Bitmap.Dispose();
        }
    }
}
