using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting;

// The analyses: the frames that the owners want, made one after the other on the thread that also serves the preview, between whose
// requests they are.
public sealed partial class BackgroundMatteService
{
    // How much of the newest frame goes into the time that a frame takes.
    private const double TimeWeight = 0.2;
    // The mattes that are looked into for whether anything is in them, between two other jobs.
    private const int ExaminedAtOnce = 8;
    // A matte that keeps nothing more than this belongs to a picture without a subject.
    private const byte Nothing = 127;
    private static readonly TimeSpan s_notifyInterval = TimeSpan.FromMilliseconds(100);

    private readonly List<Analysis> _analyses = [];
    private readonly Dictionary<BackgroundMatteSubject, Analysis> _bySubject = [];
    // The seconds that a frame takes with each model, and how many frames that was measured on.
    private readonly Dictionary<string, (double Seconds, int Count)> _frameTimes = new(StringComparer.Ordinal);
    private readonly Lock _notifyLock = new();
    private Timer? _notifyTimer;
    private bool _notifyPending;
    private long _lastNotified = long.MinValue / 2;
    // The one that runs, and the first of those that wait for a download.
    private Analysis? _current;
    private Analysis? _installing;
    // The download that the user stopped has not ended yet.
    private bool _isCancelingDownload;

    public event EventHandler? AnalysesChanged;

    private sealed class Analysis(BackgroundMatteSubject subject)
    {
        public BackgroundMatteSubject Subject => subject;

        public List<Handle> Handles { get; } = [];

        // What the owners want, and as much of it as has been looked up in the files.
        public MatteFrameSet Wanted { get; set; } = MatteFrameSet.Empty;

        public MatteFrameSet Known { get; set; } = MatteFrameSet.Empty;

        public SortedSet<int> Missing { get; } = [];

        // The missing frames whose mattes are there, but not all that was painted for them.
        public SortedSet<int> Uncorrected { get; } = [];

        // The mattes that are there and have not been looked into for whether anything is in them.
        public Queue<int> Unexamined { get; } = new();

        // Where the mattes of the file are, chosen as the frames that are drawn choose them.
        public MatteSources? Sources { get; set; }

        // The frames that could not be read. The analysis goes on without them until the user or an output asks again: the last frames that a
        // file tells of are not there in every file.
        public HashSet<int> Unreadable { get; } = [];

        // The frames whose mattes another computer's model made. They count while this computer has made none for the file.
        public HashSet<int> ForeignFrames { get; } = [];

        // The frames on which a picked subject is not, as far as they have been followed.
        public SortedSet<int> Hidden { get; } = [];

        public MatteFrameSet? HiddenSet { get; set; }

        // What following has taken since the last matte, which the time that a frame takes is measured by.
        public double Seconds { get; set; }

        public int Made { get; set; }

        public string? Model => Sources?.Model;

        // What has to be downloaded for the model, the tracker among it for picked subjects.
        public string? Needed => Model is not { } model ? null : NeedsTracker ? MatteModelNames.WithTracker(model) : model;

        // Picked subjects are followed by it, and what was painted.
        public bool NeedsTracker => Sources?.Anchors != null || Uncorrected.Count > 0;

        // What the time that a frame takes is measured by: following takes as long again for each subject.
        public string? TimeKey => Sources is not { } sources
            ? null
            : sources.Anchors is { } anchors
                ? $"{MatteModelNames.WithTracker(sources.Model)}x{anchors.Subjects.Length}"
                : sources.Model;

        public bool HasSubject { get; set; }

        public bool HasMatte { get; set; }

        public bool FoundNoSubject { get; set; }

        public bool IsStopped { get; set; }

        public bool AskedForModel { get; set; }

        // The user, or an export, has asked to go on, which also tries a download again that failed or was canceled. Only where a matte is
        // missing is there anything to download for.
        public bool AsksAgain { get; set; }

        // The content of the file as whoever draws it or exports it has seen it last.
        public string? SeenSource { get; set; }

        public MediaAnalysisFailure? Failure { get; set; }

        // The missing frames as the status gives them, until they change.
        public MatteFrameSet? MissingSet { get; set; }

        public bool IsPrepared => Sources != null && Known.Equals(Wanted);

        // A render that writes its output waits for some of the missing frames, whether the user stopped the analysis or not.
        public bool IsUrgent => Handles.Any(handle => handle.IsUrgent && Missing.Any(handle.Frames.Contains));
    }

    // The files that Choose takes the mattes of one video from: those that the model makes, what a twin of it made, and what another
    // computer's model made.
    private readonly record struct MatteFiles(MatteFile Own, MatteFile? Twin, MatteFile? Foreign);

    // The files of one video, and the model that makes what is missing in the own ones. Source names the content of the video. For picked
    // subjects, the frames that other anchors rule are in other files.
    private sealed class MatteSources(string source, string model, SubjectAnchors? anchors, Func<string, MatteFiles> open)
    {
        private readonly Dictionary<string, MatteFiles> _files = anchors == null
            ? new(StringComparer.Ordinal) { [""] = open("") }
            : anchors.SetNames.ToDictionary(set => set, set => open(GetSuffix(set)), StringComparer.Ordinal);

        public string Source => source;

        public string Model => model;

        public SubjectAnchors? Anchors => anchors;

        public MatteFiles At(int frame) => _files[anchors == null ? "" : anchors.GetSetName(frame)];

        public MatteFile Own(int frame) => At(frame).Own;

        public bool IsMadeHere(int frame)
        {
            MatteFiles files = At(frame);
            return files.Own.Contains((UInt128)frame) || files.Twin?.Contains((UInt128)frame) == true;
        }

        public MatteFile? Find(int frame)
        {
            MatteFiles files = At(frame);
            UInt128 key = (UInt128)frame;
            return files.Own.Contains(key) ? files.Own
                : files.Twin?.Contains(key) == true ? files.Twin
                : files.Foreign?.Contains(key) == true ? files.Foreign
                : null;
        }

        // The frames that have to be made here. Another computer's mattes count only while they serve every frame that this one has not
        // made, and this one has made none: otherwise the video would be cut out by two models, and all of it is made here.
        public List<int> FindMissing(IEnumerable<int> frames, List<int> foreign)
        {
            bool usesForeign = _files.Values.All(files => files.Own.IsEmpty && files.Twin?.IsEmpty != false);
            var missing = new List<int>();
            foreach (int frame in frames)
            {
                if (IsMadeHere(frame))
                    continue;
                if (usesForeign && At(frame).Foreign?.Contains((UInt128)frame) == true)
                    foreign.Add(frame);
                else
                    missing.Add(frame);
            }

            if (missing.Count > 0)
            {
                missing.AddRange(foreign);
                foreign.Clear();
            }

            return missing;
        }
    }

    private sealed class Handle(BackgroundMatteService owner, Analysis analysis, bool isUrgent) : IBackgroundMatteAnalysis
    {
        public Analysis Analysis => analysis;

        public bool IsUrgent => isUrgent;

        public MatteFrameSet Frames { get; set; } = MatteFrameSet.Empty;

        public int? Playhead { get; set; }

        public BackgroundMatteSubject Subject => analysis.Subject;

        public BackgroundMatteAnalysisStatus Status => owner.GetStatus(analysis);

        public void Want(MatteFrameSet frames) => owner.Want(this, frames);

        public void SetPlayhead(int? frame) => owner.SetPlayhead(this, frame);

        public void Stop() => owner.Stop(analysis);

        public void Resume() => owner.GoOn(analysis, keepsStop: false);

        public void Retry() => owner.GoOn(analysis, keepsStop: false);

        public void Dispose() => owner.Close(this);
    }

    public bool HasAccuracyChoice
        => _models.GetName(BackgroundRemovalAccuracy.Standard) == MatteModelNames.Vision
           && _models.GetName(BackgroundRemovalAccuracy.High) != MatteModelNames.Vision;

    public IBackgroundMatteAnalysis Open(BackgroundMatteSubject subject) => Open(subject, isUrgent: false);

    public Task<BackgroundMatteEstimate> EstimateAsync(
        IReadOnlyList<BackgroundMatteWanted> wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        return Task.Run(
            () =>
            {
                int missing = 0;
                double seconds = 0;
                bool isKnown = true;
                foreach (BackgroundMatteWanted item in wanted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (FindSources(item.Subject) is not { } sources)
                        continue;

                    List<int> frames = sources.FindMissing(item.Frames.Enumerate(), []);
                    List<int> uncorrected = FindUncorrected(item.Subject, sources, item.Frames, frames);
                    lock (_lock)
                    {
                        if (_bySubject.TryGetValue(item.Subject, out Analysis? analysis))
                        {
                            frames.RemoveAll(analysis.Unreadable.Contains);
                            uncorrected.RemoveAll(analysis.Unreadable.Contains);
                        }
                    }

                    missing += uncorrected.Count;
                    if (uncorrected.Count > 0 && GetFrameTime(StrokeTime) is { } step)
                        seconds += step * uncorrected.Count;
                    else if (uncorrected.Count > 0)
                        isKnown = false;

                    int count = frames.Count;
                    missing += count;
                    string key = sources.Anchors is { } anchors
                        ? $"{MatteModelNames.WithTracker(sources.Model)}x{anchors.Subjects.Length}"
                        : sources.Model;
                    if (count > 0 && GetFrameTime(key) is { } each)
                        seconds += each * count;
                    else if (count > 0)
                        isKnown = false;
                }

                return new BackgroundMatteEstimate(missing, isKnown ? TimeSpan.FromSeconds(seconds) : null);
            },
            cancellationToken);
    }

    public async Task<IDisposable> PrepareAsync(
        IReadOnlyList<BackgroundMatteWanted> wanted,
        IProgress<BackgroundMattePreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var handles = new List<Handle>();
        var changed = new SemaphoreSlim(0);
        EventHandler onChanged = (_, _) => changed.Release();
        AnalysesChanged += onChanged;
        try
        {
            foreach (BackgroundMatteWanted item in wanted)
            {
                if (item.Frames.IsEmpty)
                    continue;

                Handle handle = Open(item.Subject, isUrgent: true);
                handles.Add(handle);
                Want(handle, item.Frames);
                ResetIfReplaced(handle.Analysis);
                // An export is the user's asking, which also tries again what failed, but does not take back that the user stopped the
                // analysis.
                GoOn(handle.Analysis, keepsStop: true);
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
                while (changed.Wait(0, CancellationToken.None))
                {
                }

                if (Report(handles, progress))
                    return new Releaser(handles);

                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            foreach (Handle handle in handles)
                handle.Dispose();
            throw;
        }
        finally
        {
            AnalysesChanged -= onChanged;
        }
    }

    private bool Report(List<Handle> handles, IProgress<BackgroundMattePreparationProgress>? progress)
    {
        int made = 0;
        int total = 0;
        double seconds = 0;
        bool isTimed = true;
        bool isDone = true;
        BackgroundMattePreparationProgress download = default;
        foreach (Handle handle in handles)
        {
            BackgroundMatteAnalysisStatus status = handle.Status;
            if (status.Failure is { } failure)
                throw new BackgroundMatteException(failure.Message);

            int missing = handle.Frames.Enumerate().Count(status.Missing.Contains);
            made += handle.Frames.Count - missing;
            total += handle.Frames.Count;
            if (status.Remaining is { } remaining && status.Missing.Count > 0)
                seconds += remaining.TotalSeconds * missing / status.Missing.Count;
            else if (missing > 0)
                isTimed = false;
            if (status.DownloadSize is { } size)
                download = new BackgroundMattePreparationProgress(0, 0, null, status.DownloadedBytes, size);

            lock (_lock)
            {
                Analysis analysis = handle.Analysis;
                // What is in the mattes decides how the pictures are drawn, so it is known before the render draws.
                isDone &= missing == 0 && analysis.IsPrepared && (analysis.Missing.Count > 0 || analysis.Unexamined.Count == 0);
            }
        }

        progress?.Report(download with
        {
            MadeFrames = made,
            WantedFrames = total,
            Remaining = isTimed ? TimeSpan.FromSeconds(seconds) : null,
        });
        return isDone;
    }

    private sealed class Releaser(List<Handle> handles) : IDisposable
    {
        public void Dispose()
        {
            foreach (Handle handle in handles)
                handle.Dispose();
        }
    }

    private Handle Open(BackgroundMatteSubject subject, bool isUrgent)
    {
        Handle handle;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            if (!_bySubject.TryGetValue(subject, out Analysis? analysis))
            {
                _bySubject[subject] = analysis = new Analysis(subject);
                _analyses.Add(analysis);
            }

            handle = new Handle(this, analysis, isUrgent);
            analysis.Handles.Add(handle);
        }

        Changed();
        return handle;
    }

    private void Want(Handle handle, MatteFrameSet frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        lock (_lock)
        {
            if (handle.Frames.Equals(frames) || !handle.Analysis.Handles.Contains(handle))
                return;
            handle.Frames = frames;
            UpdateWanted(handle.Analysis);
        }

        Wake();
        Changed();
    }

    private void SetPlayhead(Handle handle, int? frame)
    {
        lock (_lock)
        {
            if (handle.Playhead == frame)
                return;
            handle.Playhead = frame;
        }

        Wake();
    }

    private void Close(Handle handle)
    {
        lock (_lock)
        {
            Analysis analysis = handle.Analysis;
            if (!analysis.Handles.Remove(handle))
                return;

            if (analysis.Handles.Count > 0)
            {
                UpdateWanted(analysis);
            }
            else
            {
                _analyses.Remove(analysis);
                _bySubject.Remove(analysis.Subject);
                if (_current == analysis)
                    _current = null;
                if (_installing == analysis)
                    _installing = null;
            }
        }

        if (!_disposed.IsCancellationRequested)
            Wake();
        Changed();
    }

    // Under _lock.
    private static void UpdateWanted(Analysis analysis)
        => analysis.Wanted = analysis.Handles.Aggregate(MatteFrameSet.Empty, (frames, handle) => frames.Union(handle.Frames));

    private void Stop(Analysis analysis)
    {
        string? unneeded = null;
        lock (_lock)
        {
            analysis.IsStopped = true;
            analysis.AsksAgain = false;
            if (_current == analysis)
                _current = null;
            if (_installing == analysis)
                _installing = null;
            // An export that waits for it keeps the download going, and another one that goes on, for either accuracy.
            if (!analysis.Handles.Any(handle => handle.IsUrgent)
                && GetNeeded(analysis) is { } model
                && !_analyses.Any(other => other != analysis && (!other.IsStopped || other.IsUrgent)
                    // One that has not been looked at yet may need it.
                    && (other.IsPrepared ? other.Missing.Count > 0 : !other.Wanted.IsEmpty)
                    && GetNeeded(other) is { } needed
                    && MatteModelNames.ShareDownload(needed, model)))
            {
                unneeded = model;
            }
        }

        if (unneeded != null && _models.GetDownload(unneeded).State == MatteModelDownloadState.Downloading)
        {
            lock (_lock)
                _isCancelingDownload = true;
            _models.CancelDownload(unneeded);
        }

        Wake();
        Changed();
    }

    private void GoOn(Analysis analysis, bool keepsStop)
    {
        lock (_lock)
        {
            if (!keepsStop)
                analysis.IsStopped = false;
            analysis.Failure = null;
            int[] again = [.. analysis.Unreadable.Where(analysis.Known.Contains)];
            analysis.Missing.UnionWith(again);
            analysis.Uncorrected.UnionWith(again.Where(frame => analysis.Sources?.Find(frame) != null));
            analysis.Unreadable.Clear();
            analysis.MissingSet = null;
            // What a preview gave up on is tried again as well.
            if (analysis.Sources is { } sources)
            {
                foreach ((MatteFile File, UInt128 Key) entry in _failed.Keys
                    .Where(entry => entry.Key <= int.MaxValue && entry.File == sources.Own((int)entry.Key)).ToArray())
                {
                    _failed.Remove(entry);
                }
            }

            analysis.AsksAgain = true;
        }

        Wake();
        Changed();
    }

    // What an analysis has to have downloaded, also before it has been looked at. Under _lock.
    private string? GetNeeded(Analysis analysis)
        => analysis.Needed
            ?? (_models.GetName(analysis.Subject.Accuracy) is not { } model ? null
                : GetAnchors(analysis.Subject) == null ? model : MatteModelNames.WithTracker(model));

    // Under _lock.
    private static void Fail(Analysis analysis, in MatteModelDownload download)
        => analysis.Failure = new MediaAnalysisFailure(
            download.Failure, download.Failure?.Message ?? "The model that finds the subjects could not be installed.");

    private void OnDownloadChanged()
    {
        if (_disposed.IsCancellationRequested)
            return;

        lock (_lock)
        {
            // What the user installs or retries elsewhere, as in the settings, lets the analyses that failed for want of it go on.
            foreach (Analysis analysis in _analyses)
            {
                if (analysis is { Failure.Download: not null, Needed: { } model }
                    && _models.GetDownload(model).State is MatteModelDownloadState.Ready or MatteModelDownloadState.Downloading)
                {
                    analysis.Failure = null;
                }
            }
        }

        Wake();
        Changed();
    }

    private BackgroundMatteAnalysisStatus GetStatus(Analysis analysis)
    {
        lock (_lock)
        {
            MatteFrameSet missing = analysis.IsPrepared
                ? analysis.MissingSet ??= MatteFrameSet.Of(analysis.Missing)
                : analysis.Wanted;
            int count = missing.Count;
            int uncorrected = analysis.IsPrepared ? analysis.Uncorrected.Count : 0;
            double? each = analysis.TimeKey is { } key ? GetFrameTime(key) : null;
            double? step = uncorrected > 0 ? GetFrameTime(StrokeTime) : 0;
            // The time of a frame matters only while there are frames to make.
            TimeSpan? remaining = step is { } following && (each ?? (uncorrected == count ? 0 : null)) is { } making
                ? TimeSpan.FromSeconds((making * (count - uncorrected)) + (following * uncorrected))
                : null;
            MediaAnalysisState state = analysis switch
            {
                { Failure: not null } => MediaAnalysisState.Failed,
                { IsPrepared: true } when count == 0 && analysis.Unexamined.Count == 0 => MediaAnalysisState.Done,
                { IsStopped: true } when !analysis.IsUrgent => MediaAnalysisState.Stopped,
                _ when analysis == _current => MediaAnalysisState.Running,
                _ when analysis == _installing => MediaAnalysisState.Installing,
                // The preview's requests come first, so the one that is next may not have been looked at yet.
                _ when _current == null && _installing == null && analysis == FindNext() => MediaAnalysisState.Running,
                _ => MediaAnalysisState.Waiting,
            };
            MatteModelDownload download = state == MediaAnalysisState.Installing && analysis.Needed is { } installing
                ? _models.GetDownload(installing)
                : MatteModelDownload.Ready;
            return new BackgroundMatteAnalysisStatus(
                state,
                analysis.Wanted.Count,
                missing,
                remaining,
                download.BytesDone,
                download.BytesTotal > 0 ? download.BytesTotal : null,
                analysis.Failure,
                analysis.FoundNoSubject)
            {
                Uncorrected = uncorrected > 0 ? MatteFrameSet.Of(analysis.Uncorrected) : MatteFrameSet.Empty,
                HiddenFrames = analysis.HiddenSet ??= MatteFrameSet.Of(analysis.Hidden.Where(analysis.Wanted.Contains)),
            };
        }
    }

    // The analysis that runs when the thread is free. Under _lock.
    private Analysis? FindNext()
        => _analyses
            .Where(item => item.Failure == null && !item.Wanted.IsEmpty && (!item.IsStopped || item.IsUrgent)
                && (!item.IsPrepared || item.Missing.Count > 0))
            .OrderByDescending(item => item.IsUrgent)
            .ThenByDescending(item => item.Handles.Any(handle => handle.Playhead is { } at && item.Missing.Contains(at)))
            .FirstOrDefault();

    private double? GetFrameTime(string model)
    {
        lock (_lock)
            return _frameTimes.TryGetValue(model, out (double Seconds, int Count) time) ? time.Seconds : null;
    }

    // A preview asks for nothing that the user stopped or that failed, and draws what has no subject anywhere as it is.
    // Source names the content of the file now.
    private (bool IsHeldBack, bool FoundNoSubject) LookUp(BackgroundMatteSubject subject, string source)
    {
        Analysis? analysis;
        lock (_lock)
        {
            if (!_bySubject.TryGetValue(subject, out analysis))
                return default;
        }

        ResetIfReplaced(analysis, source);
        lock (_lock)
            return (analysis.Failure != null || (analysis.IsStopped && !analysis.IsUrgent), analysis.FoundNoSubject);
    }

    private void ResetIfReplaced(Analysis analysis)
    {
        BackgroundMatteSubject subject = analysis.Subject;
        var request = new BackgroundMatteRequest(subject.Folder, subject.Accuracy, false, false, CancellationToken.None);
        if (TryGetSource(new MediaFrame(subject.Path, subject.IsStill ? null : 0, subject.Deinterlace), request, out string? source))
            ResetIfReplaced(analysis, source);
    }

    // Another file can take the place of one that was analysed. Nothing that is known of that one is true of it.
    private void ResetIfReplaced(Analysis analysis, string source)
    {
        lock (_lock)
        {
            analysis.SeenSource = source;
            if (analysis.Sources is not { } sources || sources.Source == source)
                return;

            analysis.Sources = null;
            analysis.Known = MatteFrameSet.Empty;
            analysis.Missing.Clear();
            analysis.Uncorrected.Clear();
            analysis.Unexamined.Clear();
            analysis.Unreadable.Clear();
            analysis.ForeignFrames.Clear();
            analysis.Hidden.Clear();
            analysis.HiddenSet = null;
            analysis.HasSubject = analysis.HasMatte = analysis.FoundNoSubject = false;
            analysis.MissingSet = null;
            if (analysis.Failure is { Download: null })
                analysis.Failure = null;
        }

        Wake();
        Changed();
    }

    // One step of the analyses, after which the requests of the preview are looked at again. False where nothing is left to do.
    private bool Step() => Prepare() || Examine() || Analyze();

    // Looks up in the files which of the wanted frames have their mattes.
    private bool Prepare()
    {
        Analysis? analysis;
        MatteFrameSet wanted;
        string? seen;
        lock (_lock)
        {
            analysis = _analyses.FirstOrDefault(item => item.Failure == null && !item.Wanted.IsEmpty && !item.IsPrepared);
            if (analysis == null)
                return false;
            wanted = analysis.Wanted;
            seen = analysis.SeenSource;
        }

        MatteSources? sources;
        try
        {
            sources = FindSources(analysis.Subject);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not look for the mattes of a file");
            sources = null;
        }

        if (sources == null)
        {
            lock (_lock)
                analysis.Failure = new MediaAnalysisFailure(null, "The subjects of a file cannot be looked for.");
            Changed();
            return true;
        }

        var foreign = new List<int>();
        List<int> missing = sources.FindMissing(wanted.Enumerate(), foreign);
        List<int> uncorrected = FindUncorrected(analysis.Subject, sources, wanted, missing);
        List<int> hidden = [];
        if (sources.Anchors != null)
        {
            var plan = new TrackPlan(analysis.Subject, sources);
            hidden.AddRange(wanted.Enumerate().Where(frame => IsHidden(plan, frame)));
        }

        lock (_lock)
        {
            // More is wanted, or another file took the place of this one, while it was looked through.
            if (!analysis.Wanted.Equals(wanted) || (analysis.SeenSource != seen && analysis.SeenSource != sources.Source))
                return true;

            MatteFrameSet known = analysis.Sources == null ? MatteFrameSet.Empty : analysis.Known;
            var wasMissing = new HashSet<int>(analysis.Missing);
            bool hasDropped = known.Enumerate().Any(frame => !wanted.Contains(frame))
                // Or another computer's mattes that counted are made again here.
                || analysis.ForeignFrames.Any(missing.Contains);
            analysis.Sources = sources;
            analysis.Missing.Clear();
            analysis.Missing.UnionWith(missing);
            analysis.Missing.UnionWith(uncorrected);
            analysis.Missing.ExceptWith(analysis.Unreadable);
            analysis.Uncorrected.Clear();
            analysis.Uncorrected.UnionWith(uncorrected);
            analysis.Uncorrected.ExceptWith(analysis.Unreadable);
            analysis.ForeignFrames.Clear();
            analysis.ForeignFrames.UnionWith(foreign);
            analysis.Known = wanted;
            analysis.MissingSet = null;
            analysis.Hidden.Clear();
            analysis.Hidden.UnionWith(hidden);
            analysis.HiddenSet = null;
            if (hasDropped)
            {
                // The frames with the subject may be among those that are gone.
                analysis.HasSubject = analysis.HasMatte = false;
                analysis.Unexamined.Clear();
                known = MatteFrameSet.Empty;
            }

            // The mattes that are there now and were not looked into. Picked subjects are there by their clicks.
            foreach (int frame in sources.Anchors == null ? wanted.Enumerate() : [])
            {
                if ((!analysis.Missing.Contains(frame) || analysis.Uncorrected.Contains(frame)) && !analysis.Unreadable.Contains(frame)
                    && (!known.Contains(frame) || wasMissing.Contains(frame)))
                {
                    analysis.Unexamined.Enqueue(frame);
                }
            }
        }

        Conclude(analysis);
        Changed();
        return true;
    }

    // The frames that have their mattes, but not all that was painted for them.
    private List<int> FindUncorrected(BackgroundMatteSubject subject, MatteSources sources, MatteFrameSet wanted, List<int> missing)
    {
        if (!_models.HasTracker || StrokeCorrections.Of(subject.Strokes, subject.IsStill) is not { Patches.IsEmpty: false } strokes)
            return [];

        var unmade = missing.ToHashSet();
        return
        [
            .. wanted.Enumerate().Where(frame => strokes.Patches.Any(patch => patch.Covers(frame))
                && !unmade.Contains(frame) && !IsCorrected(subject, sources.Source, frame)),
        ];
    }

    // Where the mattes of a subject are looked for, as Choose looks for them. Null where this computer has no model for them.
    private MatteSources? FindSources(BackgroundMatteSubject subject)
    {
        var frame = new MediaFrame(subject.Path, subject.IsStill ? null : 0, subject.Deinterlace);
        var request = new BackgroundMatteRequest(subject.Folder, subject.Accuracy, false, false, CancellationToken.None);
        if (!TryGetSource(frame, request, out string? source) || _models.GetName(subject.Accuracy) is not { } model)
            return null;

        return FindSources(subject, source, model, GetAnchors(subject));
    }

    // The files of a model, whether it is this computer's or the one of the other accuracy that serves a request.
    private MatteSources FindSources(BackgroundMatteSubject subject, string source, string model, SubjectAnchors? anchors)
    {
        string? twin = MatteModelNames.IsBiRefNet(model) ? GetTwin(model) : null;
        string? foreign = GetForeignName(subject.Accuracy, model);
        return new MatteSources(source, model, anchors, suffix => new MatteFiles(
            GetFile(subject.Folder, source, model + suffix),
            twin == null ? null : GetFile(subject.Folder, source, twin + suffix),
            foreign == null ? null : GetFile(subject.Folder, source, foreign + suffix)));
    }

    private bool IsMissing(Analysis analysis, int frame)
    {
        lock (_lock)
            return analysis.Missing.Contains(frame);
    }

    // Looks into a few mattes for whether anything is in them.
    private bool Examine()
    {
        Analysis? analysis;
        var frames = new List<int>(ExaminedAtOnce);
        MatteSources sources;
        lock (_lock)
        {
            analysis = _analyses.FirstOrDefault(item => item is { Unexamined.Count: > 0, Failure: null, Sources: not null });
            if (analysis == null)
                return false;
            // One that keeps something answers for all of them.
            if (analysis.HasSubject)
                analysis.Unexamined.Clear();
            while (frames.Count < ExaminedAtOnce && analysis.Unexamined.TryDequeue(out int frame))
            {
                if (analysis.Wanted.Contains(frame))
                    frames.Add(frame);
            }

            sources = analysis.Sources!;
        }

        bool hasMatte = false;
        bool hasSubject = false;
        foreach (int frame in frames)
        {
            MatteFile? file = sources.Find(frame);
            // A matte that is damaged is as if it were not there.
            if (file == null || !file.TryGet((UInt128)frame, out BackgroundMatte? matte))
            {
                lock (_lock)
                {
                    if (analysis.Sources?.Source == sources.Source)
                    {
                        analysis.Missing.Add(frame);
                        analysis.Uncorrected.Remove(frame);
                        analysis.MissingSet = null;
                    }
                }

                continue;
            }

            if (matte == null)
                continue;
            hasMatte = true;
            if (KeepsSomething(matte))
            {
                hasSubject = true;
                break;
            }
        }

        lock (_lock)
        {
            // Another file took the place of the one that was looked into meanwhile.
            if (analysis.Sources?.Source != sources.Source)
                return true;

            analysis.HasMatte |= hasMatte;
            analysis.HasSubject |= hasSubject;
            if (analysis.HasSubject)
                analysis.Unexamined.Clear();
        }

        if (Conclude(analysis) || frames.Count > 0)
            Changed();
        return true;
    }

    // Whether no subject was found anywhere changes how the pictures are drawn, so the preview draws again.
    private bool Conclude(Analysis analysis)
    {
        bool changed = false;
        lock (_lock)
        {
            bool isNone = analysis.FoundNoSubject;
            // Picked subjects are there by their clicks, and a frame on which none is left is transparent.
            if (analysis.HasSubject || analysis.Sources?.Anchors != null)
                isNone = false;
            else if (analysis.IsPrepared && analysis.Missing.Count == 0 && analysis.Unexamined.Count == 0)
                isNone = analysis.HasMatte;

            if (isNone != analysis.FoundNoSubject)
            {
                analysis.FoundNoSubject = isNone;
                changed = true;
            }
        }

        if (changed)
        {
            MatteAdded?.Invoke(this, EventArgs.Empty);
            Changed();
        }

        return changed;
    }

    private static bool KeepsSomething(BackgroundMatte matte) => matte.Values.IndexOfAnyExceptInRange((byte)0, Nothing) >= 0;

    // Makes one frame of the analysis that comes first, once its model is there.
    private bool Analyze()
    {
        List<Analysis> candidates;
        lock (_lock)
        {
            candidates =
            [
                .. _analyses
                    .Where(item => item is { IsPrepared: true, Failure: null, Missing.Count: > 0 } && (!item.IsStopped || item.IsUrgent))
                    // A render that waits, then what the playhead is on, then the one that already runs, then by age.
                    .OrderByDescending(item => item.IsUrgent)
                    .ThenByDescending(item => item.Handles.Any(handle => handle.Playhead is { } at && item.Missing.Contains(at)))
                    .ThenByDescending(item => item == _current),
            ];
        }

        Analysis? chosen = null;
        Analysis? installing = null;
        bool changed = false;
        foreach (Analysis candidate in candidates)
        {
            if (IsReady(candidate, ref installing, ref changed))
            {
                chosen = candidate;
                break;
            }
        }

        Job? job = null;
        (MatteSources Sources, int Frame)? painted = null;
        string? timeKey = null;
        int before = 0;
        lock (_lock)
        {
            changed |= _current != chosen || _installing != installing;
            _current = chosen;
            _installing = installing;
            if (chosen != null)
            {
                before = chosen.Made;
                timeKey = chosen.TimeKey;
            }

            // What was just painted comes before the frames that have no matte yet, as the user looks at it.
            if (chosen is { Uncorrected.Count: > 0, Sources: { } paintedSources } && NextFrame(chosen, chosen.Uncorrected) is { } uncorrected)
            {
                painted = (paintedSources, uncorrected);
            }
            else if (chosen is { Missing.Count: > 0, Sources: { } sources } && NextFrame(chosen, chosen.Missing) is { } frame)
            {
                BackgroundMatteSubject subject = chosen.Subject;
                job = new Job(
                    sources.Own(frame), (UInt128)frame, sources.Model,
                    new MediaFrame(subject.Path, subject.IsStill ? null : frame, subject.Deinterlace), sources.Source, null, null)
                {
                    Analysis = chosen,
                    Plan = sources.Anchors == null ? null : new TrackPlan(subject, sources),
                };
            }
        }

        if (changed)
            Changed();
        long start = _time.GetTimestamp();
        if (painted is { } strokes)
        {
            StepStrokes(chosen!, strokes.Sources, strokes.Frame);
            MeasureShared(chosen!, StrokeTime, start, before);
            return true;
        }

        if (job == null)
            return false;

        bool isMade = !job.File.Contains(job.Key);
        if (job.Plan == null)
        {
            if (Do(job) && isMade && timeKey != null)
                Measure(timeKey, _time.GetElapsedTime(start).TotalSeconds);
            return true;
        }

        Do(job);
        if (timeKey != null)
            MeasureShared(chosen!, timeKey, start, before);
        return true;
    }

    // A step of following makes mattes on the way, also none for a while, so the time is shared among those that came.
    private void MeasureShared(Analysis analysis, string key, long start, int before)
    {
        double taken = _time.GetElapsedTime(start).TotalSeconds;
        double? each = null;
        lock (_lock)
        {
            analysis.Seconds += taken;
            if (analysis.Made > before)
            {
                each = analysis.Seconds / (analysis.Made - before);
                analysis.Seconds = 0;
            }
        }

        if (each is { } seconds)
            Measure(key, seconds);
    }

    private bool IsReady(Analysis analysis, ref Analysis? installing, ref bool changed)
    {
        string? model;
        bool hasAnchors;
        lock (_lock)
        {
            model = analysis.Needed;
            hasAnchors = analysis.Sources?.Anchors != null;
        }

        if (model is null)
            return false;

        // What is missing needs the tracker. What another computer followed already is there without it.
        if (hasAnchors && !_models.HasTracker)
        {
            lock (_lock)
                analysis.Failure = new MediaAnalysisFailure(null, "This computer cannot follow picked subjects.");
            changed = true;
            return false;
        }

        MatteModelDownload download = _models.GetDownload(model);
        bool asks;
        bool isUrgent;
        lock (_lock)
        {
            // Who asks while the download that was stopped is still ending wants the next one.
            bool isEnding = _isCancelingDownload && download.State == MatteModelDownloadState.Downloading;
            if (!isEnding)
            {
                _isCancelingDownload = false;
                if (download.State is MatteModelDownloadState.Ready or MatteModelDownloadState.Downloading)
                    analysis.AsksAgain = false;
            }

            asks = analysis.AsksAgain && !isEnding;
            isUrgent = analysis.IsUrgent;
        }

        if (asks || (download.State == MatteModelDownloadState.Missing && !analysis.AskedForModel))
        {
            // Claimed first, as the download can end before it returns.
            lock (_lock)
            {
                analysis.AsksAgain = false;
                analysis.AskedForModel = true;
            }

            download = _models.Download(model, isAskedFor: asks || isUrgent);
        }

        switch (download.State)
        {
            case MatteModelDownloadState.Ready:
                analysis.AskedForModel = false;
                return true;

            case MatteModelDownloadState.Downloading:
                installing ??= analysis;
                return false;

            case MatteModelDownloadState.Failed:
                lock (_lock)
                    Fail(analysis, download);
                changed = true;
                return false;

            default:
                // The user canceled the download. A render that waits for it fails, and an analysis waits to be resumed.
                lock (_lock)
                {
                    if (analysis.IsUrgent)
                        Fail(analysis, download);
                    else
                        analysis.IsStopped = true;
                }

                changed = true;
                return false;
        }
    }

    // From the frame at the playhead to the end, and then from the start to it. Null where a render waits for none of them. Under _lock.
    private static int? NextFrame(Analysis analysis, SortedSet<int> missing)
    {
        if (analysis.IsUrgent)
        {
            Handle[] urgent = [.. analysis.Handles.Where(handle => handle.IsUrgent)];
            missing = [.. missing.Where(frame => urgent.Any(handle => handle.Frames.Contains(frame)))];
        }

        foreach (Handle handle in analysis.Handles)
        {
            if (handle.Playhead is { } at && missing.GetViewBetween(at, int.MaxValue) is { Count: > 0 } after)
                return after.Min;
        }

        return missing.Count > 0 ? missing.Min : null;
    }

    private void Measure(string model, double seconds)
    {
        lock (_lock)
        {
            (double average, int count) = _frameTimes.GetValueOrDefault(model);
            // The first frame also loads the model, which the others do not.
            average = count < 2 ? seconds : average + ((seconds - average) * TimeWeight);
            _frameTimes[model] = (average, count + 1);
        }
    }

    // A matte that was made, or found, is no longer missing anywhere.
    private void OnAdded(MatteFile file, UInt128 key, BackgroundMatte? matte)
    {
        List<Analysis> affected = [];
        lock (_lock)
        {
            foreach (Analysis analysis in _analyses)
            {
                if (analysis.Sources is not { } sources || key > int.MaxValue)
                    continue;
                MatteFiles files = sources.At((int)key);
                if (file != files.Own && file != files.Twin)
                    continue;

                bool changed = false;
                // This computer has made a matte of the video now, so what another computer's model made counts no more.
                if (analysis.ForeignFrames.Count > 0)
                {
                    int[] again = [.. analysis.ForeignFrames.Where(frame => !sources.IsMadeHere(frame))];
                    analysis.Missing.UnionWith(again);
                    analysis.Uncorrected.ExceptWith(again);
                    analysis.ForeignFrames.Clear();
                    analysis.HasSubject = analysis.HasMatte = false;
                    analysis.Unexamined.Clear();
                    // The one that was just made is among them where the other computer had it as well.
                    foreach (int frame in analysis.Known.Enumerate())
                    {
                        if (!analysis.Missing.Contains(frame) && !analysis.Unreadable.Contains(frame))
                            analysis.Unexamined.Enqueue(frame);
                    }

                    changed = true;
                }

                if (analysis.Missing.Contains((int)key) && !analysis.Uncorrected.Contains((int)key))
                {
                    changed = true;
                    // What was painted for the frame has yet to be followed to it, or was already.
                    if (IsCorrected(analysis.Subject, sources.Source, (int)key))
                    {
                        analysis.Missing.Remove((int)key);
                        analysis.Made++;
                    }
                    else
                    {
                        analysis.Uncorrected.Add((int)key);
                    }

                    if (sources.Anchors != null && IsHidden(new TrackPlan(analysis.Subject, sources), (int)key))
                    {
                        analysis.Hidden.Add((int)key);
                        analysis.HiddenSet = null;
                    }

                    if (matte != null)
                    {
                        analysis.HasMatte = true;
                        analysis.HasSubject |= KeepsSomething(matte);
                    }
                }

                if (changed)
                {
                    analysis.MissingSet = null;
                    affected.Add(analysis);
                }
            }
        }

        foreach (Analysis analysis in affected)
            Conclude(analysis);
        if (affected.Count > 0)
            Changed();
    }

    // File is where the matte would have gone, which is not that of the analysis any more after another file took the place of its own.
    private void Skip(Analysis analysis, MatteFile file, int frame)
    {
        lock (_lock)
        {
            if (analysis.Sources?.Own(frame) != file)
                return;

            analysis.Unreadable.Add(frame);
            analysis.Missing.Remove(frame);
            analysis.Uncorrected.Remove(frame);
            analysis.MissingSet = null;
        }

        Conclude(analysis);
        Changed();
    }

    private void FailAnalysis(Analysis analysis, MatteFile file, int frame, string message)
    {
        lock (_lock)
        {
            if (analysis.Sources?.Own(frame) != file)
                return;

            analysis.Failure = new MediaAnalysisFailure(null, message);
            if (_current == analysis)
                _current = null;
        }

        Changed();
    }

    // Raises AnalysesChanged at once, or a moment later where it was raised just now.
    private void Changed()
    {
        lock (_notifyLock)
        {
            if (_notifyPending)
                return;

            long wait = _lastNotified + (long)s_notifyInterval.TotalMilliseconds - Environment.TickCount64;
            if (wait > 0 && !_disposed.IsCancellationRequested)
            {
                _notifyPending = true;
                _notifyTimer ??= new Timer(_ => RaiseDeferred());
                _notifyTimer.Change(wait, Timeout.Infinite);
                return;
            }

            _lastNotified = Environment.TickCount64;
        }

        AnalysesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseDeferred()
    {
        lock (_notifyLock)
        {
            _notifyPending = false;
            _lastNotified = Environment.TickCount64;
        }

        AnalysesChanged?.Invoke(this, EventArgs.Empty);
    }
}
