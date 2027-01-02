using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Media.Decoding.APNG;
using Beutl.Media.Decoding.APNG.Chunks;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Media.Decoding;

public class AnimatedPngReader : MediaReader
{
    private APNG.APNG _apng;
    private readonly int _frameCount;
    private readonly Rational _cycleDuration;
    private FrameCache? _lastFrame;

    public AnimatedPngReader(string file)
    {
        _apng = new APNG.APNG(file);
        // Without acTL before its image data the file is a still PNG, which the image decoders open.
        if (_apng.IsSimplePNG)
            throw new NotSupportedException("The file is not an animated PNG.");

        var duration = new Rational(0, 1);
        foreach (var frame in _apng.Frames)
        {
            if (frame.fcTLChunk == null)
                continue;

            duration += FrameDelay(frame.fcTLChunk);
        }

        VideoInfo = new VideoStreamInfo(
            "APNG",
            duration,
            new PixelSize(_apng.IHDRChunk.Width, _apng.IHDRChunk.Height),
            new Rational(_apng.Frames.Length * duration.Denominator, duration.Numerator)
        );
        _frameCount = _apng.Frames.Length;
        _cycleDuration = duration;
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

    // Returns the frame shown at the given time, or -1 when there is none.
    private int FindFrameIndex(Rational seconds)
    {
        if (_cycleDuration <= new Rational(0, 1))
        {
            return -1;
        }

        uint numPlays = _apng.acTLChunk!.NumPlays;
        Rational effective = seconds;

        if (numPlays != 0)
        {
            Rational fullDuration = _cycleDuration * (long)numPlays;
            if (effective >= fullDuration)
            {
                return -1;
            }
        }

        // Wrap into one cycle so that NumPlays == 0, which loops forever, still finds a frame.
        while (effective >= _cycleDuration)
        {
            effective -= _cycleDuration;
        }

        Rational accumulated = new Rational(0, 1);
        for (int i = 0; i < _frameCount; i++)
        {
            var f = _apng.Frames[i];
            if (f.fcTLChunk == null) continue;

            if (effective <= accumulated)
            {
                return i;
            }

            accumulated += FrameDelay(f.fcTLChunk);
        }

        // wrap 後でもヒットしない（端数などで最終フレーム超えと判定された）場合は
        // 1 巡の最終 fcTL フレームを返す。
        for (int i = _frameCount - 1; i >= 0; i--)
        {
            if (_apng.Frames[i].fcTLChunk != null)
            {
                return i;
            }
        }

        return -1;
    }

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        image = null;

        var seconds = new Rational(frame * VideoInfo.FrameRate.Denominator, VideoInfo.FrameRate.Numerator);

        int detectedFrame = FindFrameIndex(seconds);
        if (detectedFrame == -1)
            return false;

        if (_lastFrame?.Index == detectedFrame)
        {
            image = Ref<Bitmap>.Create(Bitmap.FromFixedLayout(_lastFrame.Bitmap.Copy()));
            return true;
        }

        FrameCache rendered = RenderFrame(detectedFrame);
        _lastFrame?.Dispose();
        _lastFrame = rendered;

        image = Ref<Bitmap>.Create(Bitmap.FromFixedLayout(rendered.Bitmap.Copy()));
        return true;
    }

    // Composes the frames in order on a canvas that starts transparent, going on from the cached frame when it lies
    // before this one.
    private FrameCache RenderFrame(int index)
    {
        if (index < 0 || index >= _frameCount)
            throw new ArgumentOutOfRangeException(nameof(index));

        int first = 0;
        SKBitmap? canvasBitmap = null;
        if (_lastFrame is { } cached && cached.Index < index)
        {
            canvasBitmap = (cached.Previous ?? cached.Bitmap).Copy();
            first = cached.Index + 1;
        }
        else
        {
            // A frame that replaces the whole canvas hides everything before it.
            for (int i = index; i > 0; i--)
            {
                if (ReplacesCanvas(_apng.Frames[i].fcTLChunk!, i, index))
                {
                    first = i;
                    break;
                }
            }

            canvasBitmap = new SKBitmap(new SKImageInfo(VideoInfo.FrameSize.Width, VideoInfo.FrameSize.Height, SKColorType.Bgra8888));
            canvasBitmap.Erase(SKColors.Transparent);
        }

        SKBitmap? previous = null;
        try
        {
            using var canvas = new SKCanvas(canvasBitmap);
            using var paint = new SKPaint();
            if (first > 0 && _lastFrame is { } resumed && resumed.Index == first - 1
                && DisposalOf(resumed.Index) == DisposeOps.APNGDisposeOpBackground)
            {
                ClearArea(canvas, _apng.Frames[resumed.Index].fcTLChunk!);
            }

            for (int i = first; i <= index; i++)
            {
                Frame info = _apng.Frames[i];
                fcTLChunk fcTL = info.fcTLChunk!;
                DisposeOps disposal = DisposalOf(i);
                if (disposal == DisposeOps.APNGDisposeOpPrevious)
                {
                    // The next frame starts from this canvas as it is.
                    if (i < index)
                        continue;

                    canvas.Flush();
                    previous = canvasBitmap.Copy();
                }

                using MemoryStream stream = info.GetStream();
                using SKBitmap decoded = SKBitmap.Decode(stream)
                    ?? throw new InvalidDataException($"Failed to decode frame {i}.");
                paint.BlendMode = fcTL.BlendOp == BlendOps.APNGBlendOpOver ? SKBlendMode.SrcOver : SKBlendMode.Src;
                canvas.DrawBitmap(decoded, fcTL.XOffset, fcTL.YOffset, SKSamplingOptions.Default, paint);

                if (i < index && disposal == DisposeOps.APNGDisposeOpBackground)
                    ClearArea(canvas, fcTL);
            }

            return new FrameCache(canvasBitmap, previous, index);
        }
        catch
        {
            canvasBitmap.Dispose();
            previous?.Dispose();
            throw;
        }
    }

    // There is nothing before the first frame to go back to, so the specification has it cleared.
    private DisposeOps DisposalOf(int index)
    {
        DisposeOps disposal = _apng.Frames[index].fcTLChunk!.DisposeOp;
        return index == 0 && disposal == DisposeOps.APNGDisposeOpPrevious ? DisposeOps.APNGDisposeOpBackground : disposal;
    }

    private bool ReplacesCanvas(fcTLChunk fcTL, int i, int index)
    {
        if (fcTL.XOffset != 0 || fcTL.YOffset != 0
            || fcTL.Width < VideoInfo.FrameSize.Width || fcTL.Height < VideoInfo.FrameSize.Height)
        {
            return false;
        }

        DisposeOps disposal = DisposalOf(i);
        if (disposal == DisposeOps.APNGDisposeOpPrevious)
            return false;

        return fcTL.BlendOp == BlendOps.APNGBlendOpSource
            || (i < index && disposal == DisposeOps.APNGDisposeOpBackground);
    }

    private static void ClearArea(SKCanvas canvas, fcTLChunk fcTL)
    {
        canvas.Save();
        canvas.ClipRect(SKRect.Create(fcTL.XOffset, fcTL.YOffset, fcTL.Width, fcTL.Height));
        canvas.Clear(SKColors.Transparent);
        canvas.Restore();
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

    // Previous is the canvas that a frame disposed of by going back leaves behind.
    private record FrameCache(SKBitmap Bitmap, SKBitmap? Previous, int Index) : IDisposable
    {
        public void Dispose()
        {
            Bitmap.Dispose();
            Previous?.Dispose();
        }
    }
}
