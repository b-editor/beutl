using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.SubjectFraming;

// The video or the image of an element, and which part of the file the element shows.
internal sealed record FramedMedia(Element Element, Drawable Drawable, IExpressionProperty<FrameFit> Fit, MediaSource Source, MediaPart Part)
{
    // Null where the element shows neither, or in a way that is not known without playing it, such as with a speed that changes.
    public static FramedMedia? Find(Scene scene, Element element)
    {
        if (element.Length.Value <= MediaTime.Zero) return null;

        if (CutDetectionService.FindVideo(element) is { Source.Value: { } source } video)
        {
            return CutDetectionService.Capture(scene, element) is { } capture
                // From the start of the element, so that it stays the same while the element is moved.
                ? new FramedMedia(element, video, video.FrameFit, source, new MediaPart(capture.Path, capture with { ClipRange = new(MediaTime.Zero, capture.ClipRange.Duration) }))
                : null;
        }

        return element.Objects.OfType<SourceImage>().FirstOrDefault(static image => image.IsEnabled.Value && !image.Source.HasExpression
                && image.Source.Value is { HasUri: true, Uri.IsFile: true }) is { Source.Value: { } still } picture
            ? new FramedMedia(element, picture, picture.FrameFit, still, new MediaPart(still.Uri.LocalPath, Video: null))
            : null;
    }

    // Opens the file, so it is for another thread than that of the UI.
    public PixelSize ReadSize(DecoderRegistry decoders)
    {
        if (Source is ImageSource image) return image.ReadSize() ?? default;
        if (Source is not VideoSource video) return default;

        using VideoSource.Resource resource = video.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = decoders }, Part.Video?.Deinterlace ?? VideoDeinterlaceOptions.Default);
        return resource.LogicalFrameSize;
    }
}

// Video is null for an image.
internal sealed record MediaPart(string Path, VideoCapture? Video);

// What was seen of a part of a file. Times are seconds from its start.
internal sealed record MediaAnalysis(MediaPart Part, IReadOnlyList<double> Starts, IReadOnlyList<FramingSample> Samples)
{
    // So many pictures of a second are looked at. With 2 the window loses people who move fast, and 10 gain little.
    private const double PicturesPerSecond = 5;
    // How much the picture has to change for a cut. It is less than what the splitting at cuts starts with, which misses half of the cuts in
    // dark footage.
    private const double CutChange = 0.2;
    // Two shots of the same place can differ less. That is a cut where the frames around it change far less still, which those of a picture
    // with much movement do not. In five minutes of film and news it finds the 7 cuts of 55 that are missing without it.
    private const double LeastCutChange = 0.1;
    private const double CutRatio = 6;
    private const int FramesAroundCut = 12;
    private static readonly MediaTime s_shortestShot = MediaTime.FromSeconds(0.5);

    public double End => Part.Video?.ClipRange.Duration.ToSeconds() ?? 0;

    public bool ShowsAnyone => Samples.Any(static sample => sample.People.People.Count > 0);

    // The shot that is shown at a time.
    public int FindShot(double time)
    {
        int shot = Starts.Count - 1;
        while (shot > 0 && Starts[shot] > time) shot--;
        return shot;
    }

    public IReadOnlyList<FramingSample> GetSamples(int shot)
        => [.. Samples.Where(sample => FindShot(sample.Time) == shot)];

    private static IReadOnlyList<CutFrameScore> FindCuts(CutDetectionResult cuts)
    {
        IReadOnlyList<CutFrameScore> frames = cuts.Frames;
        return CutDetector.DetectScored(
            [.. frames.Where((frame, i) => frame.Score >= CutChange || (frame.Score >= LeastCutChange && frame.Score >= CutRatio * FindChangeAround(i)))],
            cuts.ClipRange, cuts.SceneFrameRate, LeastCutChange, s_shortestShot);

        // The median, as another cut can be near.
        double FindChangeAround(int at)
        {
            double[] around =
            [
                .. Enumerable.Range(Math.Max(0, at - FramesAroundCut), (2 * FramesAroundCut) + 1)
                    .Where(i => i != at && i < frames.Count).Select(i => frames[i].Score).Order(),
            ];
            return around.Length == 0 ? 0 : around[around.Length / 2];
        }
    }

    // The pictures of the file to look at, each with the time at which it is shown.
    public static (IReadOnlyList<double> Starts, IReadOnlyList<(int Frame, double Time)> Pictures) Plan(VideoCapture video, CutDetectionResult cuts)
    {
        double rate = cuts.SourceFrameRate.ToDouble();
        long count = cuts.SourceDuration.ToFrame(cuts.SourceFrameRate, MidpointRounding.AwayFromZero);
        double offset = video.Offset.ToSeconds();
        double length = video.ClipRange.Duration.ToSeconds();
        if (rate <= 0 || count <= 0) return ([0], []);

        // Counted on past the end of a file that is played again and again.
        var shots = new List<(double Start, long Frame)> { (0, FindFrame(0)) };
        foreach (CutFrameScore cut in FindCuts(cuts))
        {
            double start = cut.Time.ToSeconds();
            long frame = FindFrame(start);
            // The time is that of a frame of the scene, and the picture before the cut would lead the window astray.
            long difference = cut.SourceFrame - Wrap(frame);
            if (video.Loop && Math.Abs(difference) > count / 2) difference -= Math.Sign(difference) * count;
            frame += difference;
            if (frame > shots[^1].Frame && start > shots[^1].Start) shots.Add((start, frame));
        }

        // The same pictures wherever the element starts, as what was found in them is known then.
        long step = Math.Max(1, (long)Math.Round(rate * video.Speed / PicturesPerSecond));
        var pictures = new List<(int, double)>();
        for (int shot = 0; shot < shots.Count; shot++)
        {
            (double start, long first) = shots[shot];
            bool isLast = shot + 1 == shots.Count;
            double end = isLast ? length : shots[shot + 1].Start;
            long last = isLast ? FindFrame(length) : shots[shot + 1].Frame - 1;
            Add(first, start);
            for (long frame = ((first / step) + 1) * step; frame <= last; frame += step)
            {
                double time = ((frame / rate) - offset) / video.Speed;
                if (frame - first > step / 2 && time > start && time < end) Add(frame, time);
            }
        }

        return ([.. shots.Select(static shot => shot.Start)], pictures);

        long FindFrame(double time)
        {
            long frame = (long)Math.Round((offset + (time * video.Speed)) * rate);
            return video.Loop ? frame : Math.Clamp(frame, 0, count - 1);
        }

        long Wrap(long frame) => ((frame % count) + count) % count;

        void Add(long frame, double time) => pictures.Add(((int)Wrap(frame), time));
    }
}
