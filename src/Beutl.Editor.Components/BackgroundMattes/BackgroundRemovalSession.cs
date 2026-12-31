using Avalonia.Threading;
using Beutl.Editor.Components.MediaAnalysis;
using Beutl.Editor.Operations;
using Beutl.Graphics.Effects;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.BackgroundMattes;

// What an effect shows above its fields: the analyses of the files that it is on, together.
internal sealed record BackgroundRemovalEffectStatus(
    MediaAnalysisState State,
    bool IsStill,
    int MadeFrames,
    int WantedFrames,
    TimeSpan? Remaining,
    long DownloadedBytes,
    long? DownloadSize,
    MediaAnalysisFailure? Failure,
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
internal sealed class BackgroundRemovalSession : IMediaAnalysisSession, IDisposable
{
    // What stays the same while an element plays: the effect, and how it needs the mattes of one file.
    private sealed record Shown(BackgroundMatteSubject Subject, BackgroundRemoval Effect, bool ReducesFlicker, bool IsBetween);

    private readonly IBackgroundMatteAnalyzer _analyzer;
    private readonly BackgroundRemovalFinder _finder;
    private readonly ElementShotTracker<BackgroundRemovalShot, Shown> _tracker;
    private readonly IReadOnlyReactiveProperty<MediaTime> _currentTime;
    private readonly IDisposable _playhead;
    private readonly Dictionary<BackgroundMatteSubject, IBackgroundMatteAnalysis> _analyses = [];
    private bool _isDisposed;
    private int _postedChange;

    public BackgroundRemovalSession(
        Scene scene,
        IBackgroundMatteAnalyzer analyzer,
        SceneRenderServices services,
        IObservable<ChangeOperation> operations,
        IReadOnlyReactiveProperty<MediaTime> currentTime)
    {
        _analyzer = analyzer;
        _finder = new BackgroundRemovalFinder(scene, services);
        _tracker = new ElementShotTracker<BackgroundRemovalShot, Shown>(
            scene, _finder, BackgroundRemovalFinder.MayShow,
            static shot => (new Shown(shot.Subject, shot.Effect, shot.ReducesFlicker, shot.IsBetween), shot.Frame), operations);
        _tracker.Updated += UpdateAnalyses;
        _currentTime = currentTime;
        _playhead = currentTime.Subscribe(_ => SetPlayheads());
        analyzer.AnalysesChanged += OnAnalysesChanged;
    }

    // Raised on the UI thread when an analysis, or what the scene wants, changed.
    public event EventHandler? Changed;

    // Completes when the elements have been looked at, for tests.
    internal Task Refreshing => _tracker.Refreshing;

    internal bool IsSettled => _tracker.IsSettled;

    // Whether the computer has two models, between which the accuracy chooses.
    public bool HasAccuracyChoice => _analyzer.HasAccuracyChoice;

    // Whether this computer can follow picked subjects.
    public bool CanPickSubjects => _analyzer.CanPickSubjects;

    // The download that picking needs, while it is on its way or after it failed. Changed tells of it.
    public BackgroundMattePickerDownload? PickerDownload => _analyzer.PickerDownload;

    public void CancelPickerDownload() => _analyzer.CancelPickerDownload();

    public ISubjectPicker OpenPicker(Bitmap picture) => _analyzer.OpenPicker(picture);

    // The frame of the file that effect has at time, or null where element draws none with it then. See BackgroundRemovalFinder.
    public Task<BackgroundRemovalPicture?> FindPictureAsync(
        Element element, MediaTime time, BackgroundRemoval effect, (BackgroundMatteSubject Subject, int Frame)? known,
        CancellationToken cancellationToken)
        => _tracker.LookAsync(() => _finder.FindPicture(element, time, effect, known, cancellationToken), cancellationToken);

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
        foreach (ElementTrack<Shown> track in TracksOf(effect))
        {
            if (track.Key.Subject.Strokes is not { } strokes
                || _analyses.GetValueOrDefault(track.Key.Subject)?.Status.Missing is not { } missing)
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
        foreach (ElementTracks<Shown> frames in _tracker.Elements.Values)
        {
            foreach (ElementTrack<Shown> track in frames.Tracks)
            {
                if (!ReferenceEquals(track.Key.Effect, effect)
                    || _analyses.GetValueOrDefault(track.Key.Subject)?.Status.HiddenFrames is not { IsEmpty: false } hidden)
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
        if (!_tracker.Elements.TryGetValue(element, out ElementTracks<Shown>? frames) || element.Length.Value <= MediaTime.Zero)
            return null;

        double length = element.Length.Value.ToSeconds();
        double start = element.Start.Value.ToSeconds();
        double At(int index) => Math.Clamp((frames.TimeOf(index).ToSeconds() - start) / length, 0, 1);
        var marks = new SortedSet<double>();
        var parts = new List<(double Start, double End)>();
        foreach (ElementTrack<Shown> track in frames.Tracks)
        {
            BackgroundRemoval effect = track.Key.Effect;
            BackgroundRemovalStrokes strokes = effect.Strokes.Value;
            var touched = strokes.Select(stroke => stroke.Frame).ToHashSet();
            if (effect.Subjects.Value == BackgroundRemovalSubjects.Picked)
                touched.UnionWith(effect.Picks.Value.Select(pick => pick.Frame));
            if (touched.Count == 0)
                continue;

            MatteFrameSet? missing = _analyses.GetValueOrDefault(track.Key.Subject)?.Status.Missing;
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
        if (_isDisposed)
            return;

        _isDisposed = true;
        _playhead.Dispose();
        _analyzer.AnalysesChanged -= OnAnalysesChanged;
        _tracker.Updated -= UpdateAnalyses;
        _tracker.Dispose();
        foreach (IBackgroundMatteAnalysis analysis in _analyses.Values)
            analysis.Dispose();
        _analyses.Clear();
    }

    // What the effect shows above its fields, or null where it has nothing to show, as behind another effect.
    public BackgroundRemovalEffectStatus? GetStatus(BackgroundRemoval effect)
    {
        BackgroundMatteSubject[] subjects = [.. TracksOf(effect).Select(track => track.Key.Subject).Distinct()];
        if (subjects.Length == 0)
            return null;

        BackgroundMatteAnalysisStatus[] statuses =
        [
            .. subjects.Select(subject => _analyses.GetValueOrDefault(subject)?.Status).OfType<BackgroundMatteAnalysisStatus>(),
        ];
        if (statuses.Length == 0)
            return null;

        BackgroundMatteAnalysisStatus first = statuses.MinBy(status => status.State.GetUrgency())!;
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

    public void Stop(object subject)
    {
        if (subject is BackgroundMatteSubject known && _analyses.TryGetValue(known, out IBackgroundMatteAnalysis? analysis))
            analysis.Stop();
    }

    // The analyses that run or wait, each with the name of the first element that wants it.
    public IReadOnlyList<MediaAnalysisActivity> GetActivities()
    {
        var activities = new List<MediaAnalysisActivity>();
        var listed = new HashSet<BackgroundMatteSubject>();
        foreach ((Element element, ElementTracks<Shown> frames) in _tracker.Elements
                     .OrderBy(item => item.Key.Start.Value).ThenBy(item => item.Key.ZIndex.Value))
        {
            foreach (BackgroundMatteSubject subject in frames.Tracks.Select(track => track.Key.Subject))
            {
                if (!listed.Add(subject) || !_analyses.TryGetValue(subject, out IBackgroundMatteAnalysis? analysis))
                    continue;

                BackgroundMatteAnalysisStatus status = analysis.Status;
                if (!status.State.IsActive())
                    continue;

                string name = element.Name.Value is { Length: > 0 } given ? given : Path.GetFileNameWithoutExtension(subject.Path);
                activities.Add(new MediaAnalysisActivity(
                    subject, string.Format(CultureInfo.CurrentCulture, StatusStrings.BackgroundRemovalRow, name), status.State,
                    status.MadeFrames, status.WantedFrames, status.Remaining, subject.IsStill));
            }
        }

        return activities;
    }

    // The parts of element whose frames have their mattes, as fractions of its length, or null while nothing is missing.
    public IReadOnlyList<(double Start, double End)>? GetElementProgress(Element element)
    {
        if (!_tracker.Elements.TryGetValue(element, out ElementTracks<Shown>? frames))
            return null;

        Dictionary<BackgroundMatteSubject, BackgroundMatteAnalysisStatus> statuses = frames.Tracks
            .Select(track => track.Key.Subject)
            .Where(_analyses.ContainsKey)
            .Distinct()
            .ToDictionary(subject => subject, subject => _analyses[subject].Status);
        // What was painted has a line of its own, among the marks.
        return statuses.Values.All(status => status.Missing.Count == status.Uncorrected.Count)
            ? null
            : frames.GetDoneParts(element, (track, frame) => statuses.TryGetValue(track.Key.Subject, out BackgroundMatteAnalysisStatus? status)
                && status.Missing.Contains(frame) && !status.Uncorrected.Contains(frame));
    }

    private IEnumerable<ElementTrack<Shown>> TracksOf(BackgroundRemoval effect)
        => _tracker.Elements.Values.SelectMany(frames => frames.Tracks).Where(track => ReferenceEquals(track.Key.Effect, effect));

    private void ForEach(BackgroundRemoval effect, Action<IBackgroundMatteAnalysis> action)
    {
        foreach (BackgroundMatteSubject subject in TracksOf(effect).Select(track => track.Key.Subject).Distinct())
        {
            if (_analyses.TryGetValue(subject, out IBackgroundMatteAnalysis? analysis))
                action(analysis);
        }
    }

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
        var wanted = new Dictionary<BackgroundMatteSubject, List<int>>();
        foreach ((Shown shown, int[] frames) in _tracker.Elements.Values.SelectMany(frames => frames.Tracks))
        {
            if (!wanted.TryGetValue(shown.Subject, out List<int>? list))
                wanted[shown.Subject] = list = [];
            foreach (int frame in frames.Where(static frame => frame >= 0))
                new BackgroundRemovalShot(shown.Subject, shown.Effect, shown.ReducesFlicker, shown.IsBetween, frame).AddWanted(list);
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
        if (_isDisposed || _analyses.Count == 0)
            return;

        var frames = new Dictionary<BackgroundMatteSubject, int>();
        foreach ((Shown shown, int frame) in _tracker.FindAt(_currentTime.Value))
            frames.TryAdd(shown.Subject, frame);
        foreach ((BackgroundMatteSubject subject, IBackgroundMatteAnalysis analysis) in _analyses)
            analysis.SetPlayhead(frames.TryGetValue(subject, out int frame) ? frame : null);
    }
}
