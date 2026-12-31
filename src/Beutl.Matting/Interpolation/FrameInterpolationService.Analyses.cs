using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting.Interpolation;

// What the analysis of a video is like now. Missing has the wanted moments whose motion is not known yet, by their keys, and Remaining how
// long they take, where that can be told. The bytes are those of the download, while it goes on.
internal sealed record FrameInterpolationStatus(
    MediaAnalysisState State, int Wanted, MatteFrameSet Missing, TimeSpan? Remaining = null, long DownloadedBytes = 0,
    long? DownloadSize = null, MediaAnalysisFailure? Failure = null)
{
    public int Made => Wanted - Missing.Count;
}

// How much a render would have to analyze first. Time is null before it can be told.
internal readonly record struct FrameInterpolationEstimate(int Missing, TimeSpan? Time);

// One owner's view of the analysis of a video. Owners of the same video share the analysis. Disposing it takes back what the owner wants:
// an analysis without an owner stops, and what it found stays.
internal interface IFrameInterpolationAnalysis : IDisposable
{
    FrameInterpolationStatus Status { get; }

    // Takes the place of the moments that this owner wants.
    void Want(MatteFrameSet moments);

    // Says which moment the preview shows, so that the analysis goes on from there.
    void SetPlayhead(int? moment);

    // Stops the analysis, for every owner, until Resume.
    void Stop();

    // Goes on after Stop, or tries again after a failure.
    void Resume();
}

// The analyses: the moments that the owners want, looked at one after the other.
public sealed partial class FrameInterpolationService
{
    // How much of the newest moment goes into the time that one takes.
    private const double TimeWeight = 0.2;
    // How many moments it takes to tell how long the rest will.
    private const int TimedMoments = 3;
    private static readonly TimeSpan s_notifyInterval = TimeSpan.FromMilliseconds(100);

    private readonly List<Analysis> _analyses = [];
    private readonly Lock _notifyLock = new();
    private Timer? _notifyTimer;
    private bool _notifyPending;
    private long _lastNotified = long.MinValue / 2;
    // The one that runs, and the first of those that wait for the download.
    private Analysis? _current;
    private Analysis? _installing;
    // The download that the user stopped has not ended yet.
    private bool _isCancelingDownload;
    // The seconds that a moment takes, and how many that was measured on.
    private (double Seconds, int Count) _momentTime;

    // Raised on any thread when something about an analysis changed, at most about ten times a second.
    internal event EventHandler? AnalysesChanged;

    private sealed class Analysis(InterpolatedVideo video)
    {
        public InterpolatedVideo Video => video;

        public List<Handle> Handles { get; } = [];

        // What the owners want, and as much of it as has been looked up in the file.
        public MatteFrameSet Wanted { get; set; } = MatteFrameSet.Empty;

        public MatteFrameSet Known { get; set; } = MatteFrameSet.Empty;

        public SortedSet<int> Missing { get; } = [];

        // The missing moments as the status gives them, until they change.
        public MatteFrameSet? MissingSet { get; set; }

        // The moments whose frames could not be read. The analysis goes on without them until the user or an export asks again.
        public HashSet<int> Unreadable { get; } = [];

        // The content of the video and where its motion is kept, once it has been looked up.
        public string? Source { get; set; }

        public MotionFile? File { get; set; }

        public bool IsStopped { get; set; }

        public bool AskedForModel { get; set; }

        // The user, or an export, has asked to go on, which also tries a download again that failed or was canceled.
        public bool AsksAgain { get; set; }

        public MediaAnalysisFailure? Failure { get; set; }

        public bool IsPrepared => File != null && Known.Equals(Wanted);

        // A render that writes its output waits for some of the missing moments, whether the user stopped the analysis or not.
        public bool IsUrgent => Handles.Any(handle => handle.IsUrgent && (!IsPrepared || Missing.Any(handle.Moments.Contains)));
    }

    private sealed class Handle(FrameInterpolationService owner, Analysis analysis, bool isUrgent) : IFrameInterpolationAnalysis
    {
        public Analysis Analysis => analysis;

        public bool IsUrgent => isUrgent;

        public MatteFrameSet Moments { get; set; } = MatteFrameSet.Empty;

        public int? Playhead { get; set; }

        public FrameInterpolationStatus Status => owner.GetStatus(analysis);

        public void Want(MatteFrameSet moments) => owner.Want(this, moments);

        public void SetPlayhead(int? moment) => owner.SetPlayhead(this, moment);

        public void Stop() => owner.Stop(analysis);

        public void Resume() => owner.GoOn(analysis, keepsStop: false);

        public void Dispose() => owner.Close(this);
    }

    // Gets the analysis of a video for a new owner, who then says which of its moments are wanted.
    internal IFrameInterpolationAnalysis Open(InterpolatedVideo video) => Open(video, isUrgent: false);

    internal Task<FrameInterpolationEstimate> EstimateAsync(InterpolatedMoments wanted, CancellationToken cancellationToken)
        => Task.Run(
            () =>
            {
                if (!NeedsAnalysis || !TryGetSource(wanted.Video, out string? source))
                    return default;

                MotionFile file = GetFile(wanted.Video.Folder, source, _models.Name!);
                HashSet<int> unreadable;
                lock (_lock)
                    unreadable = [.. _analyses.FirstOrDefault(item => item.Video == wanted.Video)?.Unreadable ?? []];
                int missing = wanted.Moments.Enumerate().Count(key => !file.Contains(key) && !unreadable.Contains(key));
                return new FrameInterpolationEstimate(
                    missing, missing == 0 ? TimeSpan.Zero : GetMomentTime() is { } each ? TimeSpan.FromSeconds(each * missing) : null);
            },
            cancellationToken);

    async Task<IDisposable> IFrameInterpolationPreparer.PrepareAsync(
        IReadOnlyList<InterpolatedMoments> wanted, IProgress<BackgroundMattePreparationProgress>? progress, CancellationToken cancellationToken)
    {
        var handles = new List<Handle>();
        if (_live != null)
        {
            await PrepareLiveAsync(_live, wanted, cancellationToken).ConfigureAwait(false);
            return new Releaser(handles);
        }

        // Without a model the video goes on as it did, which the panel tells.
        if (!NeedsAnalysis)
            return new Releaser(handles);

        var changed = new SemaphoreSlim(0);
        EventHandler onChanged = (_, _) => changed.Release();
        AnalysesChanged += onChanged;
        try
        {
            foreach (InterpolatedMoments item in wanted)
            {
                if (item.Moments.IsEmpty)
                    continue;

                Handle handle = Open(item.Video, isUrgent: true);
                handles.Add(handle);
                Want(handle, item.Moments);
                if (TryGetSource(item.Video, out string? source))
                    ResetIfReplaced(item.Video, source);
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

    private async Task PrepareLiveAsync(LiveInterpolation live, IReadOnlyList<InterpolatedMoments> wanted, CancellationToken cancellationToken)
    {
        live.Retry();
        foreach (InterpolatedVideo video in wanted.Select(static item => item.Video).Distinct())
        {
            PixelSize size;
            try
            {
                using MediaReader reader = MediaReader.Open(
                    video.Path, new MediaOptions(MediaMode.Video) { IsBackground = true, Deinterlace = video.Deinterlace }, _decoders());
                size = reader.VideoInfo.FrameSize;
            }
            catch (Exception ex)
            {
                // The render tells what is wrong with the video.
                s_logger.LogWarning(ex, "Could not open a video that is to be interpolated");
                continue;
            }

            await live.PrepareAsync(size, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool Report(List<Handle> handles, IProgress<BackgroundMattePreparationProgress>? progress)
    {
        int made = 0;
        int total = 0;
        double seconds = 0;
        bool isTimed = true;
        BackgroundMattePreparationProgress download = default;
        foreach (Handle handle in handles)
        {
            FrameInterpolationStatus status = handle.Status;
            if (status.Failure is { } failure)
                throw new FrameInterpolationException(failure.Message);

            int missing = handle.Moments.Enumerate().Count(status.Missing.Contains);
            made += handle.Moments.Count - missing;
            total += handle.Moments.Count;
            if (status.Remaining is { } remaining && status.Missing.Count > 0)
                seconds += remaining.TotalSeconds * missing / status.Missing.Count;
            else if (missing > 0)
                isTimed = false;
            if (status.DownloadSize is { } size)
                download = new BackgroundMattePreparationProgress(0, 0, null, status.DownloadedBytes, size);
        }

        progress?.Report(download with
        {
            MadeFrames = made,
            WantedFrames = total,
            Remaining = isTimed ? TimeSpan.FromSeconds(seconds) : null,
            IsMotion = true,
        });
        return made == total;
    }

    private sealed class Releaser(List<Handle> handles) : IDisposable
    {
        public void Dispose()
        {
            foreach (Handle handle in handles)
                handle.Dispose();
        }
    }

    private Handle Open(InterpolatedVideo video, bool isUrgent)
    {
        Handle handle;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            Analysis? analysis = _analyses.FirstOrDefault(item => item.Video == video);
            if (analysis == null)
                _analyses.Add(analysis = new Analysis(video));
            handle = new Handle(this, analysis, isUrgent);
            analysis.Handles.Add(handle);
        }

        Changed();
        return handle;
    }

    private void Want(Handle handle, MatteFrameSet moments)
    {
        lock (_lock)
        {
            if (handle.Moments.Equals(moments) || !handle.Analysis.Handles.Contains(handle))
                return;
            handle.Moments = moments;
            UpdateWanted(handle.Analysis);
        }

        Wake();
        Changed();
    }

    private void SetPlayhead(Handle handle, int? moment)
    {
        lock (_lock)
            handle.Playhead = moment;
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
        => analysis.Wanted = analysis.Handles.Aggregate(MatteFrameSet.Empty, (moments, handle) => moments.Union(handle.Moments));

    private void Stop(Analysis analysis)
    {
        bool cancels;
        lock (_lock)
        {
            analysis.IsStopped = true;
            analysis.AsksAgain = false;
            if (_current == analysis)
                _current = null;
            if (_installing == analysis)
                _installing = null;
            // One that goes on, or an export, keeps the download going.
            cancels = !_analyses.Any(other => (!other.IsStopped || other.IsUrgent) && other.Failure == null
                && (other.IsPrepared ? other.Missing.Count > 0 : !other.Wanted.IsEmpty));
        }

        if (cancels && _models.GetStatus().State == ModelState.Downloading)
        {
            lock (_lock)
                _isCancelingDownload = true;
            _models.Cancel();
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
            analysis.Missing.UnionWith(analysis.Unreadable.Where(analysis.Known.Contains));
            analysis.Unreadable.Clear();
            analysis.MissingSet = null;
            analysis.AsksAgain = true;
        }

        Wake();
        Changed();
    }

    private void OnModelStatusChanged()
    {
        if (_disposed.IsCancellationRequested)
            return;

        // What the user installs or retries elsewhere, as in the settings, lets the analyses that failed for want of it go on.
        if (_models.GetStatus().State is ModelState.Ready or ModelState.Downloading)
        {
            lock (_lock)
            {
                foreach (Analysis analysis in _analyses.Where(static analysis => analysis.Failure is { Download: not null }))
                    analysis.Failure = null;
            }
        }

        Wake();
        Changed();
    }

    private FrameInterpolationStatus GetStatus(Analysis analysis)
    {
        ModelStatus model = _models.GetStatus();
        lock (_lock)
        {
            MatteFrameSet missing = analysis.IsPrepared ? analysis.MissingSet ??= MatteFrameSet.Of(analysis.Missing) : analysis.Wanted;
            MediaAnalysisState state = analysis switch
            {
                { Failure: not null } => MediaAnalysisState.Failed,
                { IsPrepared: true } when missing.IsEmpty => MediaAnalysisState.Done,
                { Wanted.IsEmpty: true } => MediaAnalysisState.Done,
                { IsStopped: true } when !analysis.IsUrgent => MediaAnalysisState.Stopped,
                _ when analysis == _current => MediaAnalysisState.Running,
                _ when analysis == _installing => MediaAnalysisState.Installing,
                // The renders that wait come first, so the one that is next may not have been looked at yet.
                _ when _current == null && _installing == null && analysis == FindNext() => MediaAnalysisState.Running,
                _ => MediaAnalysisState.Waiting,
            };
            bool isInstalling = state == MediaAnalysisState.Installing && model.BytesTotal > 0;
            return new FrameInterpolationStatus(
                state,
                analysis.Wanted.Count,
                missing,
                GetMomentTime() is { } each ? TimeSpan.FromSeconds(each * missing.Count) : null,
                isInstalling ? model.BytesDone : 0,
                isInstalling ? model.BytesTotal : null,
                analysis.Failure);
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

    // Another file can take the place of one that was analyzed. Nothing that is known of that one is true of it.
    private void ResetIfReplaced(InterpolatedVideo video, string source)
    {
        lock (_lock)
        {
            if (_analyses.FirstOrDefault(item => item.Video == video) is not { Source: { } known } analysis || known == source)
                return;

            analysis.Source = null;
            analysis.File = null;
            analysis.Known = MatteFrameSet.Empty;
            analysis.Missing.Clear();
            analysis.MissingSet = null;
            analysis.Unreadable.Clear();
            if (analysis.Failure is { Download: null })
                analysis.Failure = null;
        }

        Wake();
        Changed();
    }

    // Looks up in the file which of the wanted moments are known.
    private bool Prepare()
    {
        Analysis? analysis;
        MatteFrameSet wanted;
        lock (_lock)
        {
            analysis = _analyses.FirstOrDefault(item => item.Failure == null && !item.Wanted.IsEmpty && !item.IsPrepared);
            if (analysis == null)
                return false;
            wanted = analysis.Wanted;
        }

        if (_models.Name is not { } name || !TryGetSource(analysis.Video, out string? source))
        {
            lock (_lock)
                analysis.Failure = new MediaAnalysisFailure(null, $"{analysis.Video.Path} could not be read.");
            Changed();
            return true;
        }

        MotionFile file = GetFile(analysis.Video.Folder, source, name);
        int[] missing = [.. wanted.Enumerate().Where(key => !file.Contains(key))];
        lock (_lock)
        {
            // More is wanted since then.
            if (!analysis.Wanted.Equals(wanted))
                return true;

            analysis.Source = source;
            analysis.File = file;
            analysis.Known = wanted;
            analysis.Missing.Clear();
            analysis.Missing.UnionWith(missing);
            analysis.Missing.ExceptWith(analysis.Unreadable);
            analysis.MissingSet = null;
        }

        Changed();
        return true;
    }

    // Looks at one moment of the analysis whose turn it is. False where there is none that can go on.
    private bool Analyze()
    {
        Analysis? analysis;
        int? key;
        MotionFile file;
        string source;
        lock (_lock)
        {
            analysis = FindNext();
            if (analysis == null)
            {
                SetCurrent(null, null);
                return false;
            }
        }

        // All of them need the same model, so where one cannot go on, none can.
        if (!IsReady(analysis))
            return false;

        lock (_lock)
        {
            key = NextMoment(analysis);
            if (key == null || analysis is not { File: { } known, Source: { } content, IsPrepared: true })
                return true;
            (file, source) = (known, content);
            SetCurrent(analysis, null);
        }

        long start = _time.GetTimestamp();
        try
        {
            if (TryMake(analysis.Video, source, file, key.Value))
            {
                Measure(_time.GetElapsedTime(start).TotalSeconds);
                OnAdded(file, key.Value);
                return true;
            }

            s_logger.LogWarning("Two frames could not be read to follow the motion between them");
            lock (_lock)
            {
                if (analysis.File == file)
                {
                    analysis.Unreadable.Add(key.Value);
                    analysis.Missing.Remove(key.Value);
                    analysis.MissingSet = null;
                }
            }
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not follow the motion in a video");
            lock (_lock)
            {
                analysis.Failure = new MediaAnalysisFailure(null, ex.Message);
                SetCurrent(null, null);
            }
        }

        Changed();
        return true;
    }

    // Under _lock.
    private void SetCurrent(Analysis? current, Analysis? installing)
    {
        if (_current == current && _installing == installing)
            return;
        (_current, _installing) = (current, installing);
        Changed();
    }

    private bool IsReady(Analysis analysis)
    {
        ModelStatus status = _models.GetStatus();
        bool isAskedFor = false, starts = false;
        lock (_lock)
        {
            // Who asks while the download that was stopped is still ending wants the next one.
            bool isEnding = _isCancelingDownload && status.State == ModelState.Downloading;
            if (!isEnding)
            {
                _isCancelingDownload = false;
                if (status.State is ModelState.Ready or ModelState.Downloading)
                    analysis.AsksAgain = false;
                isAskedFor = analysis.AsksAgain || analysis.IsUrgent;
                starts = status.State != ModelState.Ready && status.State != ModelState.Downloading
                    && (analysis.AsksAgain || !analysis.AskedForModel);
                if (starts)
                {
                    // Claimed first, as the download can end before it returns.
                    analysis.AsksAgain = false;
                    analysis.AskedForModel = true;
                }
            }
        }

        if (starts)
        {
            if (isAskedFor)
                _ = _models.InstallAsync(CancellationToken.None);
            else
                _models.Start();
            status = _models.GetStatus();
        }

        lock (_lock)
        {
            switch (status.State)
            {
                case ModelState.Ready:
                    analysis.AskedForModel = false;
                    return true;

                case ModelState.Downloading:
                    SetCurrent(null, analysis);
                    return false;

                case ModelState.Failed:
                    Fail(analysis, status);
                    break;

                // The user canceled the download. A render that waits for it fails, and an analysis waits to be resumed.
                case ModelState.Missing when analysis.IsUrgent:
                    Fail(analysis, status);
                    break;

                default:
                    analysis.IsStopped = true;
                    break;
            }

            SetCurrent(null, null);
        }

        Changed();
        // Another one may be able to say more, as one that the user has asked for.
        Wake();
        return false;
    }

    // Under _lock.
    private static void Fail(Analysis analysis, ModelStatus status)
        => analysis.Failure = new MediaAnalysisFailure(
            status.Failure, status.Failure?.Message ?? "The model that follows the motion could not be installed.");

    // From the moment at the playhead to the end, and then from the start to it. Under _lock.
    private static int? NextMoment(Analysis analysis)
    {
        SortedSet<int> missing = analysis.Missing;
        if (analysis.IsUrgent)
        {
            Handle[] urgent = [.. analysis.Handles.Where(static handle => handle.IsUrgent)];
            missing = [.. missing.Where(key => urgent.Any(handle => handle.Moments.Contains(key)))];
        }

        foreach (Handle handle in analysis.Handles)
        {
            if (handle.Playhead is { } at && missing.GetViewBetween(at, int.MaxValue) is { Count: > 0 } after)
                return after.Min;
        }

        return missing.Count > 0 ? missing.Min : null;
    }

    private double? GetMomentTime()
    {
        lock (_lock)
            return _momentTime.Count >= TimedMoments ? _momentTime.Seconds : null;
    }

    private void Measure(double seconds)
    {
        lock (_lock)
        {
            (double average, int count) = _momentTime;
            // The first one also loads the model, which the others do not. The next ones count alike, so that none decides alone.
            double weight = count < 2 ? 1 : Math.Max(TimeWeight, 1.0 / count);
            _momentTime = (average + ((seconds - average) * weight), count + 1);
        }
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
