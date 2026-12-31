using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Editor.Operations;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.BackgroundMattes;

// An analysis that the open scene wants and that is not done, for what lists it.
internal sealed record BackgroundRemovalActivity(
    BackgroundMatteSubject Subject, string Name, BackgroundMatteAnalysisStatus Status);

// What an effect shows above its fields: the analyses of the files that it is on, together.
internal sealed record BackgroundRemovalEffectStatus(
    BackgroundMatteAnalysisState State,
    bool IsStill,
    int MadeFrames,
    int WantedFrames,
    TimeSpan? Remaining,
    long DownloadedBytes,
    long? DownloadSize,
    BackgroundMatteFailure? Failure,
    bool FoundNoSubject);

// What was picked and painted on an element, as fractions of its length.
internal sealed record ElementMatteMarks(IReadOnlyList<double> Frames, IReadOnlyList<(double Start, double End)> Parts)
{
    public bool Equals(ElementMatteMarks? other)
        => other is not null && Frames.SequenceEqual(other.Frames) && Parts.SequenceEqual(other.Parts);

    public override int GetHashCode() => HashCode.Combine(Frames.Count, Parts.Count);
}

// Keeps the analyses of an open scene in step with its edits: it finds the frames of the videos and images that the effects are on, asks
// for their analyses, and tells them where the playhead is. It runs on the UI thread, and has the elements looked at on the render thread.
internal sealed class BackgroundRemovalSession : IDisposable
{
    // The frames that are looked at in one go on the render thread, so that the preview is drawn in between.
    private const int BatchSize = 120;
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(300);
    private static readonly ILogger s_logger = Log.CreateLogger<BackgroundRemovalSession>();

    private readonly Scene _scene;
    private readonly IBackgroundMatteAnalyzer _analyzer;
    private readonly BackgroundRemovalFinder _finder;
    private readonly IReadOnlyReactiveProperty<MediaTime> _currentTime;
    private readonly CompositeDisposable _disposables = [];
    private readonly Dictionary<Element, ElementFrames> _elements = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<BackgroundMatteSubject, IBackgroundMatteAnalysis> _analyses = [];
    private readonly EditedElements _stale;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _disposed = new();
    private bool _isRefreshing;
    private bool _refreshAgain;
    private int _postedChange;
    // Elements raise Edited for what their operations do not tell, such as an edit in a scene that they show.
    private readonly HashSet<Element> _observed = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Element> _editedElements = new(ReferenceEqualityComparer.Instance);
    // The scenes that elements show. What is edited in them is none of the scene's own operations.
    private readonly Dictionary<Element, HashSet<Scene>> _shownScenes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Scene, IDisposable> _observedScenes = new(ReferenceEqualityComparer.Instance);

    public BackgroundRemovalSession(
        Scene scene,
        IBackgroundMatteAnalyzer analyzer,
        SceneRenderServices services,
        IObservable<ChangeOperation> operations,
        IReadOnlyReactiveProperty<MediaTime> currentTime)
    {
        _scene = scene;
        _analyzer = analyzer;
        _finder = new BackgroundRemovalFinder(scene, services);
        _stale = new EditedElements(scene);
        _currentTime = currentTime;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = s_debounce };
        _timer.Tick += (_, _) => StartRefresh();

        operations.Subscribe(operation =>
        {
            _stale.Add(operation);
            Schedule();
        }).DisposeWith(_disposables);
        // The frames that an element shows are counted at the scene's rate.
        scene.FrameRate.GetObservable().Skip(1).Subscribe(_ =>
        {
            _stale.AddAll();
            Schedule();
        }).DisposeWith(_disposables);
        scene.Children.CollectionChanged += OnChildrenChanged;
        ObserveElements();
        currentTime.Subscribe(_ => SetPlayheads()).DisposeWith(_disposables);
        analyzer.AnalysesChanged += OnAnalysesChanged;
        Schedule();
    }

    // Raised on the UI thread when an analysis, or what the scene wants, changed.
    public event EventHandler? Changed;

    // Completes when the elements have been looked at, for tests.
    internal Task Refreshing { get; private set; } = Task.CompletedTask;

    internal bool IsSettled => !_timer.IsEnabled && !_isRefreshing;

    // Whether the computer has two models, between which the accuracy chooses.
    public bool HasAccuracyChoice => _analyzer.HasAccuracyChoice;

    // Whether this computer can follow picked subjects.
    public bool CanPickSubjects => _analyzer.CanPickSubjects;

    // The download that picking needs, while it is on its way or after it failed. Changed tells of it.
    public BackgroundMattePickerDownload? PickerDownload => _analyzer.PickerDownload;

    public void CancelPickerDownload() => _analyzer.CancelPickerDownload();

    public ISubjectPicker OpenPicker(Bitmap picture) => _analyzer.OpenPicker(picture);

    // The frame of the file that effect has at time, or null where element draws none with it then. See BackgroundRemovalFinder.
    public async Task<BackgroundRemovalPicture?> FindPictureAsync(
        Element element, MediaTime time, BackgroundRemoval effect, (BackgroundMatteSubject Subject, int Frame)? known,
        CancellationToken cancellationToken)
    {
        if (_disposed.IsCancellationRequested)
            return null;

        return await RenderThread.Dispatcher.InvokeAsync(
            () => _disposed.IsCancellationRequested ? null : _finder.FindPicture(element, time, effect, known, cancellationToken),
            ct: cancellationToken);
    }

    // The picked subjects of a frame as far as they have been followed to it.
    public Task<IReadOnlyList<BackgroundMattePickedSubject>> FindPickedSubjectsAsync(BackgroundMatteSubject subject, int frame)
        => Task.Run(() => _analyzer.FindPickedSubjects(subject, frame));

    // The matte of a frame as the preview would draw it now, or null while there is none.
    public Task<BackgroundMatte?> FindMatteAsync(BackgroundRemovalShot shot)
        => Task.Run(() => _analyzer.FindMatte(shot.Subject, shot.Frame, shot.ReducesFlicker));

    // How much of what was painted over the mattes of effect has been followed, from 0 to 1, or null where nothing is left to follow.
    public double? GetStrokeProgress(BackgroundRemoval effect)
    {
        int made = 0, wanted = 0;
        foreach (Track track in _elements.Values.SelectMany(frames => frames.Tracks).Where(track => ReferenceEquals(track.Effect, effect)))
        {
            if (track.Subject.Strokes is not { } strokes || _analyses.GetValueOrDefault(track.Subject)?.Status.Missing is not { } missing)
                continue;

            foreach (int frame in track.Frames.Where(static frame => frame >= 0).Distinct())
            {
                if (!strokes.Any(stroke => stroke.Reach > 0 && stroke.Covers(frame)))
                    continue;
                wanted++;
                made += missing.Contains(frame) ? 0 : 1;
            }
        }

        return made < wanted ? (double)made / wanted : null;
    }

    // The first time of the scene at which effect shows a frame without one of its picked subjects, or null where none is known.
    public MediaTime? FindFirstHidden(BackgroundRemoval effect)
    {
        MediaTime? first = null;
        foreach (ElementFrames frames in _elements.Values)
        {
            foreach (Track track in frames.Tracks)
            {
                if (!ReferenceEquals(track.Effect, effect)
                    || _analyses.GetValueOrDefault(track.Subject)?.Status.HiddenFrames is not { IsEmpty: false } hidden)
                {
                    continue;
                }

                int index = Array.FindIndex(track.Frames, frame => frame >= 0 && hidden.Contains(frame));
                if (index >= 0 && (first == null || frames.TimeOf(index) < first))
                    first = frames.TimeOf(index);
            }
        }

        return first;
    }

    // What was picked and painted on element: the frames with clicks or strokes, and the parts to which the strokes have been followed, all as
    // fractions of its length. Null where there is none.
    public ElementMatteMarks? GetElementMarks(Element element)
    {
        if (!_elements.TryGetValue(element, out ElementFrames? frames) || element.Length.Value <= MediaTime.Zero)
            return null;

        double length = element.Length.Value.ToSeconds();
        double start = element.Start.Value.ToSeconds();
        double At(int index) => Math.Clamp((frames.TimeOf(index).ToSeconds() - start) / length, 0, 1);
        var marks = new SortedSet<double>();
        var parts = new List<(double Start, double End)>();
        foreach (Track track in frames.Tracks)
        {
            BackgroundRemovalStrokes strokes = track.Effect.Strokes.Value;
            var touched = strokes.Select(stroke => stroke.Frame).ToHashSet();
            if (track.Effect.Subjects.Value == BackgroundRemovalSubjects.Picked)
                touched.UnionWith(track.Effect.Picks.Value.Select(pick => pick.Frame));
            if (touched.Count == 0)
                continue;

            MatteFrameSet? missing = _analyses.GetValueOrDefault(track.Subject)?.Status.Missing;
            for (int i = 0; i < frames.Count; i++)
            {
                int frame = track.Frames[i];
                if (frame < 0)
                    continue;

                // A frame that stays for a while, as with a freeze frame, has one mark, where it begins.
                if (touched.Contains(frame) && (i == 0 || track.Frames[i - 1] != frame))
                    marks.Add(At(i));
                // Without the tracker nothing is followed here, and nothing is missing either.
                if (!CanPickSubjects || missing?.Contains(frame) == true || !strokes.Any(stroke => stroke.Reach > 0 && stroke.Covers(frame)))
                    continue;

                double from = At(i), to = At(i + 1);
                if (parts.Count > 0 && parts[^1].End >= from - 1e-9 && parts[^1].Start <= from)
                    parts[^1] = (parts[^1].Start, Math.Max(parts[^1].End, to));
                else
                    parts.Add((from, to));
            }
        }

        return marks.Count == 0 && parts.Count == 0 ? null : new ElementMatteMarks([.. marks], parts);
    }

    public void Dispose()
    {
        if (_disposed.IsCancellationRequested)
            return;

        _disposed.Cancel();
        _timer.Stop();
        _disposables.Dispose();
        _analyzer.AnalysesChanged -= OnAnalysesChanged;
        _scene.Children.CollectionChanged -= OnChildrenChanged;
        foreach (Element element in _observed)
            element.Edited -= OnElementEdited;
        _observed.Clear();
        foreach (IDisposable subscription in _observedScenes.Values)
            subscription.Dispose();
        _observedScenes.Clear();
        _shownScenes.Clear();
        foreach (IBackgroundMatteAnalysis analysis in _analyses.Values)
            analysis.Dispose();
        _analyses.Clear();
        _elements.Clear();
        RenderThread.Dispatcher.Dispatch(_finder.Dispose);
    }

    // What the effect shows above its fields, or null where it has nothing to show, as behind another effect.
    public BackgroundRemovalEffectStatus? GetStatus(BackgroundRemoval effect)
    {
        BackgroundMatteSubject[] subjects =
        [
            .. _elements.Values.SelectMany(frames => frames.Tracks)
                .Where(track => ReferenceEquals(track.Effect, effect))
                .Select(track => track.Subject)
                .Distinct(),
        ];
        if (subjects.Length == 0)
            return null;

        BackgroundMatteAnalysisStatus[] statuses =
        [
            .. subjects.Select(subject => _analyses.GetValueOrDefault(subject)?.Status).OfType<BackgroundMatteAnalysisStatus>(),
        ];
        if (statuses.Length == 0)
            return null;

        BackgroundMatteAnalysisStatus first = statuses.MinBy(status => Urgency(status.State))!;
        return new BackgroundRemovalEffectStatus(
            first.State,
            subjects.All(subject => subject.IsStill),
            statuses.Sum(status => status.MadeFrames),
            statuses.Sum(status => status.WantedFrames),
            statuses.All(status => status.Remaining != null)
                ? TimeSpan.FromSeconds(statuses.Sum(status => status.Remaining!.Value.TotalSeconds))
                : null,
            first.DownloadedBytes,
            first.DownloadSize,
            first.Failure,
            statuses.All(status => status.FoundNoSubject));
    }

    public void Stop(BackgroundRemoval effect) => ForEach(effect, analysis => analysis.Stop());

    public void Resume(BackgroundRemoval effect) => ForEach(effect, analysis => analysis.Resume());

    public void Retry(BackgroundRemoval effect) => ForEach(effect, analysis => analysis.Retry());

    public void Stop(BackgroundMatteSubject subject)
    {
        if (_analyses.TryGetValue(subject, out IBackgroundMatteAnalysis? analysis))
            analysis.Stop();
    }

    // The analyses that run or wait, each with the name of the first element that wants it.
    public IReadOnlyList<BackgroundRemovalActivity> GetActivities()
    {
        var activities = new List<BackgroundRemovalActivity>();
        var listed = new HashSet<BackgroundMatteSubject>();
        foreach ((Element element, ElementFrames frames) in _elements.OrderBy(item => item.Key.Start.Value).ThenBy(item => item.Key.ZIndex.Value))
        {
            foreach (Track track in frames.Tracks)
            {
                if (!listed.Add(track.Subject) || !_analyses.TryGetValue(track.Subject, out IBackgroundMatteAnalysis? analysis))
                    continue;

                BackgroundMatteAnalysisStatus status = analysis.Status;
                if (status.State is BackgroundMatteAnalysisState.Running or BackgroundMatteAnalysisState.Waiting
                    or BackgroundMatteAnalysisState.Installing)
                {
                    string name = element.Name.Value is { Length: > 0 } given ? given : Path.GetFileNameWithoutExtension(track.Subject.Path);
                    activities.Add(new BackgroundRemovalActivity(track.Subject, name, status));
                }
            }
        }

        return activities;
    }

    // The parts of element whose frames have their mattes, as fractions of its length, or null while nothing is missing.
    public IReadOnlyList<(double Start, double End)>? GetElementProgress(Element element)
    {
        if (!_elements.TryGetValue(element, out ElementFrames? frames) || frames.Tracks.Count == 0 || element.Length.Value <= MediaTime.Zero)
            return null;

        BackgroundMatteAnalysisStatus?[] statuses = [.. frames.Tracks.Select(track => _analyses.GetValueOrDefault(track.Subject)?.Status)];
        // What was painted has a line of its own, among the marks.
        if (statuses.All(status => status == null || status.Missing.Count == status.Uncorrected.Count))
            return null;

        double length = element.Length.Value.ToSeconds();
        double start = element.Start.Value.ToSeconds();
        var done = new List<(double Start, double End)>();
        bool hasMissing = false;
        for (int i = 0; i < frames.Count; i++)
        {
            bool isDone = true;
            for (int track = 0; track < frames.Tracks.Count; track++)
            {
                int frame = frames.Tracks[track].Frames[i];
                if (frame >= 0 && statuses[track] is { } status && status.Missing.Contains(frame) && !status.Uncorrected.Contains(frame))
                {
                    isDone = false;
                    break;
                }
            }

            double from = Math.Clamp((frames.TimeOf(i).ToSeconds() - start) / length, 0, 1);
            double to = Math.Clamp((frames.TimeOf(i + 1).ToSeconds() - start) / length, 0, 1);
            if (!isDone)
                hasMissing |= to > from;
            else if (to > from && done.Count > 0 && done[^1].End >= from - 1e-9)
                done[^1] = (done[^1].Start, to);
            else if (to > from)
                done.Add((from, to));
        }

        // What a transition shows past the ends of the element is not on it.
        return hasMissing ? done : null;
    }

    private void ForEach(BackgroundRemoval effect, Action<IBackgroundMatteAnalysis> action)
    {
        foreach (BackgroundMatteSubject subject in _elements.Values.SelectMany(frames => frames.Tracks)
                     .Where(track => ReferenceEquals(track.Effect, effect))
                     .Select(track => track.Subject)
                     .Distinct())
        {
            if (_analyses.TryGetValue(subject, out IBackgroundMatteAnalysis? analysis))
                action(analysis);
        }
    }

    // What the row above the fields tells first, where an effect is on several files.
    private static int Urgency(BackgroundMatteAnalysisState state) => state switch
    {
        BackgroundMatteAnalysisState.Failed => 0,
        BackgroundMatteAnalysisState.Installing => 1,
        BackgroundMatteAnalysisState.Running => 2,
        BackgroundMatteAnalysisState.Waiting => 3,
        BackgroundMatteAnalysisState.Stopped => 4,
        _ => 5,
    };

    private void OnAnalysesChanged(object? sender, EventArgs e)
    {
        // Several changes before the UI thread gets to it are one.
        if (Interlocked.Exchange(ref _postedChange, 1) == 1)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _postedChange, 0);
            if (!_disposed.IsCancellationRequested)
                Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnChildrenChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        ObserveElements();
        Schedule();
    }

    private void ObserveElements()
    {
        foreach (Element element in _observed.Where(element => !_scene.Children.Contains(element)).ToArray())
        {
            element.Edited -= OnElementEdited;
            _observed.Remove(element);
        }

        foreach (Element element in _scene.Children)
        {
            if (_observed.Add(element))
                element.Edited += OnElementEdited;
        }
    }

    private void OnElementEdited(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnElementEdited(sender, e));
            return;
        }

        // Only what may remove a background, or did, is looked at again.
        if (sender is Element element && !_disposed.IsCancellationRequested
            && (_elements.ContainsKey(element) || BackgroundRemovalFinder.MayShow(element)))
        {
            _editedElements.Add(element);
            Schedule();
        }
    }

    private void ObserveScenes()
    {
        var shown = _shownScenes.Values.SelectMany(scenes => scenes).ToHashSet<Scene>(ReferenceEqualityComparer.Instance);
        foreach (Scene gone in _observedScenes.Keys.Where(scene => !shown.Contains(scene)).ToArray())
        {
            _observedScenes.Remove(gone, out IDisposable? subscription);
            subscription!.Dispose();
        }

        foreach (Scene scene in shown)
        {
            if (_observedScenes.ContainsKey(scene))
                continue;

            EventHandler edited = (_, _) => OnShownSceneEdited(scene);
            System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) => OnShownSceneEdited(scene);
            scene.Edited += edited;
            scene.Children.CollectionChanged += changed;
            _observedScenes[scene] = Disposable.Create(() =>
            {
                scene.Edited -= edited;
                scene.Children.CollectionChanged -= changed;
            });
        }
    }

    private void OnShownSceneEdited(Scene scene)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnShownSceneEdited(scene));
            return;
        }

        if (_disposed.IsCancellationRequested)
            return;

        foreach ((Element element, HashSet<Scene> scenes) in _shownScenes)
        {
            if (scenes.Contains(scene))
                _editedElements.Add(element);
        }

        Schedule();
    }

    private void Schedule()
    {
        if (_disposed.IsCancellationRequested)
            return;

        _timer.Stop();
        _timer.Start();
    }

    private void StartRefresh()
    {
        _timer.Stop();
        if (_isRefreshing)
        {
            _refreshAgain = true;
            return;
        }

        Refreshing = RefreshAsync();
    }

    // Looks at the elements that changed, and no others, and brings the analyses in line with all of them.
    private async Task RefreshAsync()
    {
        _isRefreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                Element[] elements = [.. _scene.Children];
                var present = new HashSet<Element>(elements, ReferenceEqualityComparer.Instance);
                foreach (Element gone in _elements.Keys.Concat(_shownScenes.Keys).Where(element => !present.Contains(element)).ToArray())
                {
                    _elements.Remove(gone);
                    _shownScenes.Remove(gone);
                }

                Element[] changed = [.. elements.Where(element => _stale.Contains(element) || _editedElements.Contains(element))];
                // A transition shows its two elements past their ranges, so a neighbour changes with them.
                if (_scene.HasTransitions && changed.Length > 0)
                {
                    var layers = changed.Select(element => element.ZIndex.Value).ToHashSet();
                    changed = [.. elements.Where(element => layers.Contains(element.ZIndex.Value))];
                }

                _stale.Clear();
                _editedElements.Clear();
                var mayShow = new HashSet<Element>(ReferenceEqualityComparer.Instance);
                foreach (Element element in changed)
                {
                    var scenes = new HashSet<Scene>(ReferenceEqualityComparer.Instance);
                    if (BackgroundRemovalFinder.MayShow(element, scenes))
                        mayShow.Add(element);
                    if (scenes.Count > 0)
                        _shownScenes[element] = scenes;
                    else
                        _shownScenes.Remove(element);
                }

                // Before anything is waited for, so that no edit is missed.
                ObserveScenes();
                foreach (Element element in changed)
                {
                    if (!element.IsEnabled.Value || !mayShow.Contains(element))
                    {
                        _elements.Remove(element);
                        continue;
                    }

                    if (await FindAsync(element) is { } found)
                        _elements[element] = found;
                    else
                        _elements.Remove(element);
                    if (_disposed.IsCancellationRequested)
                        return;
                }

                UpdateAnalyses();
            }
            while (_refreshAgain);
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not find the frames whose backgrounds are removed");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    // The frames that element shows at the frames of the scene, or null where it shows none.
    private async Task<ElementFrames?> FindAsync(Element element)
    {
        Rational rate = _scene.GetFrameRate();
        CancellationToken token = _disposed.Token;
        (long first, long end) = await RenderThread.Dispatcher.InvokeAsync(
            () =>
            {
                TimeRange range = _finder.GetDrawnRange(element);
                long first = range.Start.ToFrame(rate, MidpointRounding.AwayFromZero);
                if (MediaTime.FromFrames(first, rate) < range.Start)
                    first++;
                long end = range.End.ToFrame(rate, MidpointRounding.AwayFromZero);
                if (MediaTime.FromFrames(end, rate) < range.End)
                    end++;
                return (first, end);
            },
            ct: token);
        if (end <= first)
            return null;

        int count = (int)Math.Min(end - first, int.MaxValue / 2);
        // The last part tells apart what is shown several times at once, as of a scene that an element shows twice.
        var tracks = new Dictionary<(BackgroundMatteSubject, BackgroundRemoval, bool, int), int[]>();
        var shots = new List<BackgroundRemovalShot>();
        for (int batch = 0; batch < count; batch += BatchSize)
        {
            int from = batch;
            int to = Math.Min(count, batch + BatchSize);
            await RenderThread.Dispatcher.InvokeAsync(
                () =>
                {
                    for (int i = from; i < to; i++)
                    {
                        shots.Clear();
                        _finder.Find(element, MediaTime.FromFrames(first + i, rate), shots, token);
                        foreach (BackgroundRemovalShot shot in shots)
                        {
                            int[]? frames;
                            for (int occurrence = 0; ; occurrence++)
                            {
                                var key = (shot.Subject, shot.Effect, shot.ReducesFlicker, occurrence);
                                if (!tracks.TryGetValue(key, out frames))
                                {
                                    tracks[key] = frames = new int[count];
                                    Array.Fill(frames, -1);
                                }

                                if (frames[i] < 0)
                                    break;
                            }

                            frames[i] = shot.Frame;
                        }
                    }
                },
                ct: token);
        }

        return tracks.Count == 0
            ? null
            : new ElementFrames(
                first, count, rate,
                [.. tracks.Select(item => new Track(item.Key.Item1, item.Key.Item2, item.Key.Item3, item.Value))]);
    }

    private void UpdateAnalyses()
    {
        var wanted = new Dictionary<BackgroundMatteSubject, List<int>>();
        foreach (ElementFrames frames in _elements.Values)
        {
            foreach (Track track in frames.Tracks)
            {
                if (!wanted.TryGetValue(track.Subject, out List<int>? list))
                    wanted[track.Subject] = list = [];
                foreach (int frame in track.Frames)
                {
                    if (frame >= 0)
                        new BackgroundRemovalShot(track.Subject, track.Effect, track.ReducesFlicker, frame).AddWanted(list);
                }
            }
        }

        foreach (BackgroundMatteSubject subject in _analyses.Keys.Where(subject => !wanted.ContainsKey(subject)).ToArray())
        {
            _analyses.Remove(subject, out IBackgroundMatteAnalysis? gone);
            gone!.Dispose();
        }

        var added = new List<(IBackgroundMatteAnalysis, MatteFrameSet)>();
        foreach ((BackgroundMatteSubject subject, List<int> frames) in wanted)
        {
            if (!_analyses.TryGetValue(subject, out IBackgroundMatteAnalysis? analysis))
                _analyses[subject] = analysis = _analyzer.Open(subject);
            added.Add((analysis, MatteFrameSet.Of(frames)));
        }

        // The playhead first, so that the analysis starts from it.
        SetPlayheads();
        foreach ((IBackgroundMatteAnalysis analysis, MatteFrameSet frames) in added)
            analysis.Want(frames);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SetPlayheads()
    {
        if (_disposed.IsCancellationRequested || _analyses.Count == 0)
            return;

        MediaTime time = _currentTime.Value;
        var frames = new Dictionary<BackgroundMatteSubject, int>();
        foreach (ElementFrames element in _elements.Values)
        {
            long index = time.ToFrame(element.Rate, MidpointRounding.AwayFromZero) - element.First;
            if (index < 0 || index >= element.Count)
                continue;

            foreach (Track track in element.Tracks)
            {
                if (track.Frames[index] is >= 0 and var frame)
                    frames.TryAdd(track.Subject, frame);
            }
        }

        foreach ((BackgroundMatteSubject subject, IBackgroundMatteAnalysis analysis) in _analyses)
            analysis.SetPlayhead(frames.TryGetValue(subject, out int frame) ? frame : null);
    }

    // The frames of one file that one effect of an element shows, at each frame of the scene from First on; -1 where it shows none.
    private sealed record Track(BackgroundMatteSubject Subject, BackgroundRemoval Effect, bool ReducesFlicker, int[] Frames);

    private sealed record ElementFrames(long First, int Count, Rational Rate, IReadOnlyList<Track> Tracks)
    {
        public MediaTime TimeOf(int index) => MediaTime.FromFrames(First + index, Rate);
    }
}
