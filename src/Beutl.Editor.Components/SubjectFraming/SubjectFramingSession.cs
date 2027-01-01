using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.SubjectFraming;

internal enum FramingState
{
    Downloading,
    Analyzing,
    // The rest are told for a while.
    NotFound,
    DownloadFailed,
    Failed,
}

// What the preview says of it. The progress goes from 0 to 1.
internal sealed record FramingStatus(FramingState State, double Progress = 0)
{
    public bool IsRunning => State is FramingState.Downloading or FramingState.Analyzing;
}

// Somebody in the picture of an element that the window does not follow. The placement is from fractions of the picture to the frame.
internal sealed record PickablePerson(Element Element, MediaTime Time, PersonBox Box, Matrix Placement);

// Has the videos and images of a scene show the people in them where the frame does not show all of a picture. It works on the UI thread, and
// has the files looked at elsewhere. What it writes are keyframes like any others.
internal sealed class SubjectFramingSession(IEditorContext editor, PeopleFinder? people) : IDisposable
{
    private static readonly TimeSpan s_shownFor = TimeSpan.FromSeconds(6);
    // Of the time that a video takes, for finding its cuts.
    private const double CutShare = 0.2;
    // Somebody is mostly still there that long after a picture that was looked at.
    private const double NearSeconds = 0.3;
    private static readonly ILogger s_logger = Log.CreateLogger<SubjectFramingSession>();
    private readonly Dictionary<Element, Framed> _framed = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PixelSize> _sizes = new(StringComparer.Ordinal);
    // By the version of the decoders, as one that is installed later may open a file that none could.
    private readonly HashSet<(string Path, long Version)> _measured = [];
    private readonly CancellationTokenSource _disposed = new();
    private readonly ReactivePropertySlim<FramingStatus?> _status = new();
    private readonly ReactivePropertySlim<Element?> _picking = new();
    private CancellationTokenSource? _running;
    private DispatcherTimer? _hide;

    // What was seen of an element, whom the user has picked in it, and what was written last.
    private sealed class Framed(MediaAnalysis analysis, FramingWay way)
    {
        public MediaAnalysis Analysis { get; } = analysis;

        public FramingWay Way { get; } = way;

        public List<SubjectPick> Picks { get; init; } = [];

        public IExpressionProperty<float>? Property { get; private set; }

        private (MediaTime?, float)[] _written = [];

        // The people that the window follows in the shot that was asked for last.
        public (int Shot, IReadOnlyList<FramingSample> Samples, PersonBox?[] Boxes)? Shown { get; set; }

        // Whether the position is still what was written, and not moved by hand since.
        public bool IsUnchanged => Property is { } property && ReadValues(property).SequenceEqual(_written);

        public void Remember(IExpressionProperty<float> property) => (Property, _written) = (property, [.. ReadValues(property)]);
    }

    public IReadOnlyReactiveProperty<FramingStatus?> Status => _status;

    // The element in whose picture somebody is being picked, or null.
    public IReadOnlyReactiveProperty<Element?> Picking => _picking;

    // Raised once it is known whether a picture can be moved.
    public event Action? SizesChanged;

    // Completes when what was started last is done, for tests. It does not fail.
    internal Task Running { get; private set; } = Task.CompletedTask;

    private Scene Scene => editor.GetRequiredService<Scene>();

    private DecoderRegistry Decoders => ExtensionGuard.RequireService<DecoderRegistry>(editor);

    // Whether the frame leaves out a part of the picture, or would if the picture filled it. False until its file was looked at.
    public bool CanFit(Element element)
    {
        if (people is not { IsAvailable: true } || FramedMedia.Find(Scene, element) is not { } media) return false;

        if (_sizes.TryGetValue(media.Part.Path, out PixelSize size))
            return PictureFraming.Create(element, media.Drawable, media.Fit, size, Scene.FrameSize.Value) != null;

        if (_measured.Add((media.Part.Path, Decoders.Version))) _ = MeasureAsync(media);
        return false;
    }

    // Those that cannot be moved stay as they are. What goes on is stopped.
    public void Start(IReadOnlyList<Element> elements, FramingWay way)
    {
        if (people is { IsAvailable: true }) Running = RunAsync(people, [.. elements], way);
    }

    public void Cancel()
    {
        _running?.Cancel();
        _running = null;
        _status.Value = null;
    }

    // Everybody that a picture shows at a time but the one that the window follows. Nobody where it was not looked at, or was moved since by hand.
    public IReadOnlyList<PickablePerson> FindPeople(Element element, MediaTime sceneTime)
    {
        if (!element.Range.Contains(sceneTime) || !_framed.TryGetValue(element, out Framed? framed) || !framed.IsUnchanged || IsLocked(element)
            || FramedMedia.Find(Scene, element) is not { } media || media.Part != framed.Analysis.Part
            || FindFraming(media) is not { } framing)
        {
            return [];
        }

        MediaTime time = sceneTime - element.Start.Value;
        double seconds = time.ToSeconds();
        int shot = framed.Analysis.FindShot(seconds);
        if (framed.Shown is not { } shown || shown.Shot != shot)
        {
            IReadOnlyList<FramingSample> samples = framed.Analysis.GetSamples(shot);
            framed.Shown = shown = (shot, samples, ShotFraming.FindBoxes(samples, FindPick(framed, shot)));
        }

        if (shown.Samples.Count == 0) return [];

        int nearest = Enumerable.Range(0, shown.Samples.Count).MinBy(i => Math.Abs(shown.Samples[i].Time - seconds));
        if (framed.Analysis.Part.Video != null && Math.Abs(shown.Samples[nearest].Time - seconds) > NearSeconds) return [];

        Matrix placement = framing.GetPlacement(time);
        return
        [
            .. shown.Samples[nearest].People.People
                .Where(box => shown.Boxes[nearest] is not { } followed || followed.OverlapWith(box) <= 0.5)
                .Select(box => new PickablePerson(element, time, box, placement)),
        ];
    }

    // The one of them that a point of the frame is on.
    public static PickablePerson? FindAt(IReadOnlyList<PickablePerson> people, Point point)
    {
        if (people.Count == 0 || !people[0].Placement.TryInvert(out Matrix toPicture)) return null;

        Point place = point * toPicture;
        return people.Where(person => person.Box.Contains(place.X, place.Y))
            .MinBy(person => Math.Abs(person.Box.CenterX - place.X) + Math.Abs(person.Box.CenterY - place.Y));
    }

    // Has the preview show all of the picture until somebody in it is picked.
    public void StartPicking(Element element) => _picking.Value = element;

    public void EndPicking() => _picking.Value = null;

    // Follows somebody else in the shot in which they were picked.
    public void Pick(PickablePerson person)
    {
        EndPicking();
        if (!_framed.TryGetValue(person.Element, out Framed? framed)
            || FramedMedia.Find(Scene, person.Element) is not { } media || media.Part != framed.Analysis.Part)
        {
            return;
        }

        double seconds = person.Time.ToSeconds();
        int shot = framed.Analysis.FindShot(seconds);
        var picks = framed.Picks.Where(pick => framed.Analysis.FindShot(pick.Time) != shot)
            .Append(new SubjectPick(seconds, person.Box.CenterX, person.Box.CenterY)).ToList();
        Apply([(media, new Framed(framed.Analysis, framed.Way) { Picks = picks })]);
    }

    public void Dispose()
    {
        _disposed.Cancel();
        _running?.Cancel();
        _hide?.Stop();
        _status.Dispose();
        _picking.Dispose();
    }

    private static (MediaTime?, float)[] ReadPosition(FramedMedia media)
        => CanonicalTransformLayout.FindCanonicalTransforms(media.Drawable.Transform.Value).Translate is { } translate
            ? [.. ReadValues(translate.X), .. ReadValues(translate.Y)]
            : [];

    // The value of a property, and those of its keyframes.
    private static IEnumerable<(MediaTime?, float)> ReadValues(IExpressionProperty<float> property)
        => property.GetKeyFrameAnimation()?.KeyFrames.OfType<KeyFrame<float>>().Select(static key => ((MediaTime?)key.KeyTime.Value, key.Value.Value))
            .Prepend((null, property.Value)) ?? [(null, property.Value)];

    private bool IsLocked(Element element) => !ElementEditability.IsEditable(element, Scene);

    private static SubjectPick? FindPick(Framed framed, int shot)
        => framed.Picks.Where(pick => framed.Analysis.FindShot(pick.Time) == shot).Select(static pick => (SubjectPick?)pick).LastOrDefault();

    private PictureFraming? FindFraming(FramedMedia media)
        => _sizes.TryGetValue(media.Part.Path, out PixelSize size)
            ? PictureFraming.Create(media.Element, media.Drawable, media.Fit, size, Scene.FrameSize.Value)
            : null;

    private async Task MeasureAsync(FramedMedia media)
    {
        DecoderRegistry decoders = Decoders;
        PixelSize size = await Task.Run(() => TryReadSize(media, decoders)).ConfigureAwait(false);
        // In a turn of its own: the file can be read before the wait for it begins, and who asked has to have its answer before it is told that
        // there is another one.
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed.IsCancellationRequested || size == default) return;

            _sizes[media.Part.Path] = size;
            SizesChanged?.Invoke();
        });
    }

    // Nothing for a file that cannot be read.
    private static PixelSize TryReadSize(FramedMedia media, DecoderRegistry decoders)
    {
        try
        {
            return media.ReadSize(decoders);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "The size of a picture could not be read.");
            return default;
        }
    }

    private async Task RunAsync(PeopleFinder people, Element[] elements, FramingWay way)
    {
        CancellationTokenSource? replaced = _running;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
        _running = cancellation;
        using IDisposable? activity = IToolActivityHost.Begin(editor);
        // The copy of a scene has those framed too that were locked in the scene.
        Element[] locked = [.. elements.Where(IsLocked)];
        try
        {
            // Before the download, which can take minutes: a picture that is moved by hand meanwhile stays there.
            Dictionary<Element, (MediaTime?, float)[]> positions = elements.Select(element => FramedMedia.Find(Scene, element)).OfType<FramedMedia>()
                .ToDictionary(static item => item.Element, ReadPosition);
            Task<bool> installing = InstallAsync(people, cancellation);
            // Only now, so that a download goes on that both need.
            replaced?.Cancel();
            if (!await installing)
            {
                Finish(cancellation, new FramingStatus(FramingState.DownloadFailed));
                return;
            }

            Show(cancellation, new FramingStatus(FramingState.Analyzing));
            FramedMedia[] media = [.. positions.Keys.Select(element => FramedMedia.Find(Scene, element)).OfType<FramedMedia>()];
            MediaAnalysis[] analyses = await AnalyzeAsync(people, media, cancellation);
            cancellation.Token.ThrowIfCancellationRequested();
            // What was edited meanwhile shows another part of the file, or has a place that the user gave it, or is gone, or locked.
            (FramedMedia, Framed)[] results =
            [
                .. media.Zip(analyses).Where(item => Scene.Children.Contains(item.First.Element) && (!IsLocked(item.First.Element) || locked.Contains(item.First.Element))
                        && FramedMedia.Find(Scene, item.First.Element)?.Part == item.First.Part && ReadPosition(item.First).SequenceEqual(positions[item.First.Element]))
                    .Select(item => (item.First, new Framed(item.Second, way))),
            ];
            bool isAnyoneThere = Apply(results);
            Finish(cancellation, isAnyoneThere || results.Length == 0 ? null : new FramingStatus(FramingState.NotFound));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "The people in a picture could not be found.");
            Finish(cancellation, new FramingStatus(FramingState.Failed));
        }
    }

    private async Task<bool> InstallAsync(PeopleFinder people, CancellationTokenSource cancellation)
    {
        if (people.GetModelStatus().State == ModelState.Ready) return true;

        ShowDownload();
        people.ModelStatusChanged += OnStatusChanged;
        try
        {
            return await people.InstallModelAsync(cancellation.Token);
        }
        finally
        {
            people.ModelStatusChanged -= OnStatusChanged;
        }

        void OnStatusChanged() => Dispatcher.UIThread.Post(ShowDownload);

        void ShowDownload()
        {
            ModelStatus status = people.GetModelStatus();
            if (status.State != ModelState.Ready)
                Show(cancellation, new FramingStatus(FramingState.Downloading, status.BytesTotal > 0 ? status.BytesDone / (double)status.BytesTotal : 0));
        }
    }

    private async Task<MediaAnalysis[]> AnalyzeAsync(PeopleFinder people, FramedMedia[] media, CancellationTokenSource cancellation)
    {
        DecoderRegistry decoders = Decoders;
        double total = Math.Max(0.001, media.Sum(static item => item.Part.Video?.ClipRange.Duration.ToSeconds() ?? 0));
        double done = 0;
        var plans = new (IReadOnlyList<double> Starts, IReadOnlyList<(int Frame, double Time)> Pictures)[media.Length];
        var analyzer = new CutAnalyzer(decoders);
        for (int i = 0; i < media.Length; i++)
        {
            FramedMedia item = media[i];
            if (!_sizes.ContainsKey(item.Part.Path)
                && await Task.Run(() => TryReadSize(item, decoders), cancellation.Token) is { Width: > 0, Height: > 0 } size)
            {
                _sizes[item.Part.Path] = size;
            }

            if (item.Part.Video is not { } video)
            {
                plans[i] = ([0], [(0, 0)]);
                continue;
            }

            if (_framed.TryGetValue(item.Element, out Framed? known) && known.Analysis.Part == item.Part) continue;
            double length = video.ClipRange.Duration.ToSeconds();
            var cutProgress = new Progress<int>(percent => Report((done + (length * percent / 100)) / total * CutShare));
            plans[i] = MediaAnalysis.Plan(video, await analyzer.AnalyzeClipAsync(video, cancellation.Token, cutProgress));
            done += length;
        }

        int[] wanted = [.. Enumerable.Range(0, media.Length).Where(i => plans[i].Pictures != null)];
        var progress = new Progress<double>(ratio => Report(CutShare + (ratio * (1 - CutShare))));
        IReadOnlyList<IReadOnlyDictionary<int, PeopleInPicture>> found = wanted.Length == 0 ? [] : await people.FindAsync(
            [
                .. wanted.Select(i => new PeopleRequest(
                    media[i].Part.Path, media[i].Part.Video == null ? null : [.. plans[i].Pictures.Select(static picture => picture.Frame)],
                    media[i].Part.Video?.Deinterlace ?? default)),
            ], progress, cancellation.Token);
        return
        [
            .. media.Select((item, i) => Array.IndexOf(wanted, i) is >= 0 and var at
                ? new MediaAnalysis(item.Part, plans[i].Starts,
                    [.. plans[i].Pictures.Where(picture => found[at].ContainsKey(picture.Frame)).Select(picture => new FramingSample(picture.Time, found[at][picture.Frame]))])
                : _framed[item.Element].Analysis),
        ];

        // Reports come later than what they are about.
        void Report(double ratio)
        {
            if (_status.Value is { State: FramingState.Analyzing } status && ratio > status.Progress)
                Show(cancellation, new FramingStatus(FramingState.Analyzing, ratio));
        }
    }

    // Returns whether anybody was found. All of it is one step of the history.
    private bool Apply(IReadOnlyList<(FramedMedia Media, Framed Framed)> results)
    {
        var paths = new List<(PictureFraming Framing, List<WindowKnot> Path, FramedMedia Media, Framed Framed)>();
        foreach ((FramedMedia media, Framed framed) in results)
        {
            if (FindFraming(media) is { } framing
                && ShotFraming.Create(
                    framed.Analysis.Samples, framed.Analysis.Starts, framed.Analysis.End, framed.Picks, framed.Way, framing.Window, framing.IsVertical) is { } path)
            {
                paths.Add((framing, path, media, framed));
            }
        }

        if (paths.Count == 0) return false;

        Rational rate = Scene.GetFrameRate();
        editor.GetRequiredService<HistoryManager>().ExecuteInTransaction(() =>
        {
            foreach ((PictureFraming framing, List<WindowKnot> path, _, Framed framed) in paths)
            {
                framed.Remember(framing.Write(path, framed.Way, rate));
            }
        }, CommandNames.FitSubject);
        foreach ((_, _, FramedMedia media, Framed framed) in paths)
            _framed[media.Element] = framed;
        return true;
    }

    private void Show(CancellationTokenSource cancellation, FramingStatus status)
    {
        if (_running != cancellation || cancellation.IsCancellationRequested) return;

        _hide?.Stop();
        _status.Value = status;
    }

    private void Finish(CancellationTokenSource cancellation, FramingStatus? status)
    {
        if (_running != cancellation || _disposed.IsCancellationRequested) return;

        _running = null;
        _hide?.Stop();
        _status.Value = status;
        if (status == null) return;

        _hide = new DispatcherTimer(s_shownFor, DispatcherPriority.Background, (sender, _) =>
        {
            ((DispatcherTimer)sender!).Stop();
            if (_status.Value == status) _status.Value = null;
        });
        _hide.Start();
    }
}
