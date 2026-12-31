using Avalonia.Threading;
using Beutl.Editor.Operations;
using Beutl.Graphics;
using Beutl.Matting;
using Beutl.Matting.Interpolation;
using Beutl.Media;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.MediaAnalysis;

// Keeps the analyses of the slow videos of an open scene in step with its edits, where the computer has to look at them ahead. It runs on
// the UI thread, and has the elements looked at on the render thread.
internal sealed class FrameInterpolationSession : IMediaAnalysisSession, IDisposable
{
    // What stays the same while an element plays. The clip is the one whose panel shows the analysis.
    private sealed record Shown(InterpolatedVideo Video, SourceVideo Clip);

    private readonly FrameInterpolationService _service;
    private readonly IReadOnlyReactiveProperty<MediaTime> _currentTime;
    private readonly Dictionary<InterpolatedVideo, IFrameInterpolationAnalysis> _analyses = [];
    // Null where nothing is analyzed.
    private readonly ElementShotTracker<FrameInterpolationShot, Shown>? _tracker;
    private readonly IDisposable? _playhead;
    private bool _isDisposed;
    private int _postedChange;

    public FrameInterpolationSession(
        Scene scene,
        FrameInterpolationService service,
        SceneRenderServices services,
        IObservable<ChangeOperation> operations,
        IReadOnlyReactiveProperty<MediaTime> currentTime)
    {
        _service = service;
        _currentTime = currentTime;
        service.AnalysesChanged += OnAnalysesChanged;
        if (!service.NeedsAnalysis)
            return;

        _tracker = new ElementShotTracker<FrameInterpolationShot, Shown>(
            scene, new FrameInterpolationFinder(scene, services), FrameInterpolationFinder.MayShow,
            static shot => (new Shown(shot.Video, shot.Clip), shot.Moment), operations);
        _tracker.Updated += UpdateAnalyses;
        _playhead = currentTime.Subscribe(_ => SetPlayheads());
    }

    public event EventHandler? Changed;

    // Whether this computer can follow the motion in a video at all.
    public bool IsAvailable => _service.IsAvailable;

    // Whether that is worked out while the video plays, so that there is nothing to wait for but the start.
    public bool IsLive => !_service.NeedsAnalysis;

    // For tests.
    internal bool IsSettled => _tracker?.IsSettled != false;

    // How the interpolation of clip is doing, or null where there is nothing to do for it.
    public FrameInterpolationStatus? GetStatus(SourceVideo clip)
    {
        if (IsLive)
            return new FrameInterpolationStatus(_service.LiveState, 0, MatteFrameSet.Empty);

        FrameInterpolationStatus[] statuses = [.. AnalysesOf(clip).Select(analysis => analysis.Status)];
        if (statuses.Length <= 1)
            return statuses.FirstOrDefault();

        // A clip whose file changes over time.
        FrameInterpolationStatus first = statuses.MinBy(status => status.State.GetUrgency())!;
        return first with
        {
            Wanted = statuses.Sum(status => status.Wanted),
            // Only how many there are is told of them.
            Missing = MatteFrameSet.Range(0, statuses.Sum(status => status.Missing.Count)),
            Remaining = statuses.All(status => status.Remaining != null)
                ? TimeSpan.FromSeconds(statuses.Sum(status => status.Remaining!.Value.TotalSeconds))
                : null,
        };
    }

    public void Stop(SourceVideo clip)
    {
        foreach (IFrameInterpolationAnalysis analysis in AnalysesOf(clip))
            analysis.Stop();
    }

    // Goes on after Stop, or tries again after a failure.
    public void Resume(SourceVideo clip)
    {
        if (IsLive)
            _service.RetryLive();
        foreach (IFrameInterpolationAnalysis analysis in AnalysesOf(clip))
            analysis.Resume();
    }

    public void Stop(object subject)
    {
        if (subject is InterpolatedVideo video && _analyses.TryGetValue(video, out IFrameInterpolationAnalysis? analysis))
            analysis.Stop();
    }

    // The analyses that run or wait, each with the name of the first element that wants it.
    public IReadOnlyList<MediaAnalysisActivity> GetActivities()
    {
        var activities = new List<MediaAnalysisActivity>();
        var listed = new HashSet<InterpolatedVideo>();
        foreach ((Element element, ElementTracks<Shown> tracks) in _tracker?.Elements
                     .OrderBy(item => item.Key.Start.Value).ThenBy(item => item.Key.ZIndex.Value) ?? Enumerable.Empty<KeyValuePair<Element, ElementTracks<Shown>>>())
        {
            foreach (InterpolatedVideo video in tracks.Tracks.Select(track => track.Key.Video))
            {
                if (!listed.Add(video) || !_analyses.TryGetValue(video, out IFrameInterpolationAnalysis? analysis)
                    || analysis.Status is not { } status || !status.State.IsActive())
                {
                    continue;
                }

                string name = element.Name.Value is { Length: > 0 } given ? given : Path.GetFileNameWithoutExtension(video.Path);
                activities.Add(new MediaAnalysisActivity(
                    video, string.Format(CultureInfo.CurrentCulture, StatusStrings.FrameInterpolationRow, name), status.State, status.Made,
                    status.Wanted, status.Remaining));
            }
        }

        return activities;
    }

    public IReadOnlyList<(double Start, double End)>? GetElementProgress(Element element)
    {
        if (_tracker == null || !_tracker.Elements.TryGetValue(element, out ElementTracks<Shown>? tracks))
            return null;

        Dictionary<InterpolatedVideo, MatteFrameSet> missing = tracks.Tracks
            .Select(track => track.Key.Video)
            .Where(_analyses.ContainsKey)
            .Distinct()
            .ToDictionary(video => video, video => _analyses[video].Status.Missing);
        return missing.Values.All(static set => set.IsEmpty)
            ? null
            : tracks.GetDoneParts(element, (track, moment) => missing.TryGetValue(track.Key.Video, out MatteFrameSet? set) && set.Contains(moment));
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _playhead?.Dispose();
        _service.AnalysesChanged -= OnAnalysesChanged;
        _tracker?.Dispose();
        foreach (IFrameInterpolationAnalysis analysis in _analyses.Values)
            analysis.Dispose();
        _analyses.Clear();
    }

    private IEnumerable<IFrameInterpolationAnalysis> AnalysesOf(SourceVideo clip)
        => _tracker?.Elements.Values
            .SelectMany(tracks => tracks.Tracks)
            .Where(track => ReferenceEquals(track.Key.Clip, clip))
            .Select(track => track.Key.Video)
            .Distinct()
            .Select(video => _analyses.GetValueOrDefault(video))
            .OfType<IFrameInterpolationAnalysis>()
            .ToArray() ?? [];

    private void OnAnalysesChanged(object? sender, EventArgs e)
    {
        // Several changes before the UI thread gets to it are one.
        if (Interlocked.Exchange(ref _postedChange, 1) == 1)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _postedChange, 0);
            if (!_isDisposed)
                Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    private void UpdateAnalyses()
    {
        var wanted = new Dictionary<InterpolatedVideo, List<int>>();
        foreach ((Shown shown, int[] moments) in _tracker!.Elements.Values.SelectMany(tracks => tracks.Tracks))
        {
            if (!wanted.TryGetValue(shown.Video, out List<int>? list))
                wanted[shown.Video] = list = [];
            list.AddRange(moments.Where(static moment => moment >= 0));
        }

        foreach (InterpolatedVideo video in _analyses.Keys.Where(video => !wanted.ContainsKey(video)).ToArray())
        {
            _analyses.Remove(video, out IFrameInterpolationAnalysis? gone);
            gone!.Dispose();
        }

        foreach (InterpolatedVideo video in wanted.Keys.Where(video => !_analyses.ContainsKey(video)))
            _analyses[video] = _service.Open(video);

        // The playhead first, so that the analysis starts from it.
        SetPlayheads();
        foreach ((InterpolatedVideo video, List<int> moments) in wanted)
            _analyses[video].Want(MatteFrameSet.Of(moments));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SetPlayheads()
    {
        if (_isDisposed || _analyses.Count == 0)
            return;

        // A video that shows one of its frames at the playhead goes on from the last moment that was told.
        var told = new HashSet<InterpolatedVideo>();
        foreach ((Shown shown, int moment) in _tracker!.FindAt(_currentTime.Value))
        {
            if (told.Add(shown.Video) && _analyses.TryGetValue(shown.Video, out IFrameInterpolationAnalysis? analysis))
                analysis.SetPlayhead(moment);
        }
    }
}
