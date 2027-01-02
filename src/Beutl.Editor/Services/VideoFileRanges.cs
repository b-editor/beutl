using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Editor.Services;

// The part of a video file that goes onto the timeline, in frames of the file. End is the frame after the last one in it.
internal readonly record struct VideoFileRange(int Start, int End, int FrameCount, Rational FrameRate)
{
    public static VideoFileRange Whole(int frameCount, Rational frameRate) => new(0, frameCount, frameCount, frameRate);

    public int Last => End - 1;

    public bool IsWhole => Start == 0 && End == FrameCount;

    public MediaTime Length => MediaTime.FromFrames(End - Start, FrameRate);

    public TimeRange Time => new(MediaTime.FromFrames(Start, FrameRate), Length);

    public static long CountFrames(VideoSource.Resource video)
        => video.MediaReader is { VideoInfo.NumFrames: > 0 } reader
            ? reader.VideoInfo.NumFrames
            : video.FrameRate is { Numerator: > 0, Denominator: > 0 } rate ? video.Duration.ToFrame(rate, MidpointRounding.AwayFromZero) : 0;

    // Whether the file is still the one this was chosen in, as far as its frames tell.
    public bool Fits(long frameCount, Rational frameRate) => frameCount == FrameCount && frameRate == FrameRate;

    public bool Contains(int frame) => Start <= frame && frame < End;

    // A start after the end takes the rest of the file.
    public VideoFileRange WithStart(int frame)
    {
        frame = Math.Clamp(frame, 0, FrameCount - 1);
        return this with { Start = frame, End = frame > Last ? FrameCount : End };
    }

    // An end before the start takes the file from its beginning. frame is the last one in it.
    public VideoFileRange WithLast(int frame)
    {
        frame = Math.Clamp(frame, 0, FrameCount - 1);
        return this with { Start = frame < Start ? 0 : Start, End = frame + 1 };
    }

    // For a handle that is dragged, which stops at the other one.
    public VideoFileRange DragStart(int frame) => this with { Start = Math.Clamp(frame, 0, Last) };

    public VideoFileRange DragLast(int frame) => this with { End = Math.Clamp(frame, Start, FrameCount - 1) + 1 };
}

// The ranges that were chosen for video files while a project is open. Nothing of them is saved. Used on the UI thread.
internal sealed class VideoFileRanges
{
    private readonly Dictionary<string, VideoFileRange> _ranges = new(StringComparer.FromComparison(PathBoundary.Comparison));

    public event Action? Changed;

    public VideoFileRange? Find(string path) => _ranges.TryGetValue(path, out VideoFileRange range) ? range : null;

    // The whole file is no range.
    public void Set(string path, VideoFileRange range)
    {
        if (range.IsWhole)
        {
            if (_ranges.Remove(path)) Changed?.Invoke();
        }
        else if (Find(path) != range)
        {
            _ranges[path] = range;
            Changed?.Invoke();
        }
    }

    public void Clear()
    {
        if (_ranges.Count == 0) return;

        _ranges.Clear();
        Changed?.Invoke();
    }
}
