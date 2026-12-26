using System.Diagnostics.CodeAnalysis;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;

namespace Beutl.Editor.Services;

// Reads single frames of a video file that is not on the timeline.
internal sealed class VideoFileReader : IDisposable
{
    private readonly MediaReader _reader;

    private VideoFileReader(MediaReader reader, Rational frameRate, long frameCount, PixelSize frameSize)
    {
        _reader = reader;
        FrameRate = frameRate;
        FrameCount = frameCount;
        Duration = MediaTime.FromFrames(frameCount, frameRate);
        FrameSize = frameSize;
    }

    public Rational FrameRate { get; }
    public long FrameCount { get; }
    public MediaTime Duration { get; }
    public PixelSize FrameSize { get; }

    public static VideoFileReader Open(string path, DecoderRegistry decoders, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MediaReader reader = MediaReader.Open(
            path,
            new MediaOptions(MediaMode.Video)
            {
                IsBackground = true,
                PreferProxy = false,
                Deinterlace = VideoDeinterlaceOptions.Default,
            },
            decoders
        );
        try
        {
            (Rational rate, long frameCount) = ReadInfo(reader);
            frameCount = CountReadableFrames(reader, frameCount, cancellationToken);
            if (!reader.ReadVideo(0, out Ref<Bitmap>? firstFrame))
                throw new InvalidDataException(Strings.CutDetection_NoFrames);
            firstFrame.Dispose();
            return new VideoFileReader(reader, rate, frameCount, reader.VideoInfo.FrameSize);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    public long GetFrameIndex(MediaTime time)
    {
        long frame = time.ToFrame(FrameRate, MidpointRounding.AwayFromZero);
        return Math.Clamp(frame, 0, FrameCount - 1);
    }

    public bool TryReadFrame(long frame, [NotNullWhen(true)] out Ref<Bitmap>? bitmap)
    {
        if (frame < 0 || frame >= FrameCount)
        {
            bitmap = null;
            return false;
        }

        return _reader.ReadVideo((int)frame, out bitmap);
    }

    public void Dispose() => _reader.Dispose();

    internal static (Rational Rate, long FrameCount) ReadInfo(MediaReader reader)
    {
        if (!reader.HasVideo)
            throw new InvalidDataException(Strings.CutDetection_NoFrames);
        VideoStreamInfo info = reader.VideoInfo;
        Rational rate = info.FrameRate;
        if (rate.Numerator <= 0 || rate.Denominator <= 0)
            throw new InvalidDataException(Strings.CutDetection_NoFrames);

        double durationSeconds = info.Duration.ToDouble();
        long frameCount =
            info.NumFrames > 0 ? info.NumFrames
            : durationSeconds > 0 ? MediaTime.FromSeconds(durationSeconds).ToFrame(rate, MidpointRounding.AwayFromZero)
            : 0;
        if (frameCount <= 0)
            throw new InvalidDataException(Strings.CutDetection_NoFrames);
        return (rate, frameCount);
    }

    // Some containers declare only a duration that also covers their audio, so the frame count derived from it can run
    // past the last video frame. Only the tail is tested here; an unreadable frame before it still fails the analysis.
    internal static long CountReadableFrames(MediaReader reader, long frameCount, CancellationToken cancellationToken)
    {
        if (CanRead(frameCount - 1))
            return frameCount;

        long readable = 0;
        long unreadable = frameCount - 1;
        while (readable < unreadable)
        {
            long middle = readable + (unreadable - readable) / 2;
            if (CanRead(middle))
                readable = middle + 1;
            else
                unreadable = middle;
        }

        return readable > 0 ? readable : throw new InvalidDataException(Strings.CutDetection_NoFrames);

        bool CanRead(long frame)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.ReadVideo((int)frame, out Ref<Bitmap>? bitmap))
                return false;
            bitmap.Dispose();
            return true;
        }
    }
}
