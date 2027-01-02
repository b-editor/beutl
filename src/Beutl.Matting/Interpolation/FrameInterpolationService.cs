using System.Diagnostics.CodeAnalysis;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.Media.Source;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting.Interpolation;

/// <summary>
/// Makes the frames between those of a slow video. Where the system can do it while the video plays, it does. Elsewhere a model looks at
/// the video ahead, on a thread of its own, and the motion that it finds is kept with the project.
/// </summary>
public sealed partial class FrameInterpolationService : IFrameInterpolationProvider, IFrameInterpolationPreparer, IDisposable
{
    // The folder of a project in which the motion of its videos is.
    internal const string FolderName = "motion";
    private const string Extension = ".motion";
    // How long the worker thread has nothing to do before it lets go of the video and of the model.
    internal static readonly TimeSpan s_idleDelay = TimeSpan.FromSeconds(5);
    private static readonly ILogger s_logger = Log.CreateLogger<FrameInterpolationService>();

    private readonly Lock _lock = new();
    private readonly IFrameMotionModelSource _models;
    // Null where the system cannot do it.
    private readonly LiveInterpolation? _live;
    private readonly Func<DecoderRegistry> _decoders;
    private readonly string _cacheFolder;
    private readonly TimeProvider _time;
    private readonly MediaKeys _keys = new();
    private readonly Dictionary<string, MotionFile> _files = new(StringComparer.Ordinal);
    // The moments that renders wait for.
    private readonly Queue<Job> _jobs = [];
    // What a preview drew without its motion.
    private readonly HashSet<(MotionFile File, int Key)> _missed = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _disposed = new();
    private Thread? _thread;
    private IFrameMotionModel? _model;
    private MediaReader? _reader;
    private VideoFramePair? _pair;
    private string? _readerOf;
    private ITimer? _idle;
    private volatile bool _isIdle;

    // cacheFolder has the motion of what is in no project.
    internal FrameInterpolationService(
        IFrameMotionModelSource models, Func<PixelSize, ILiveInterpolator>? createLive, Func<DecoderRegistry> decoders, string cacheFolder,
        TimeProvider? time = null)
    {
        _models = models;
        _decoders = decoders;
        _cacheFolder = cacheFolder;
        _time = time ?? TimeProvider.System;
        _models.StatusChanged += OnModelStatusChanged;
        if (createLive == null)
            return;

        _live = new LiveInterpolation(createLive, _time);
        _live.Changed += OnLiveChanged;
        _live.AsksToDrawAgain += () => FrameAdded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised on any thread when a frame that was drawn without interpolation can be drawn with it.</summary>
    public event EventHandler? FrameAdded;

    /// <summary>Whether this computer can follow the motion in a video at all.</summary>
    public bool IsAvailable => _live != null || _models.Name != null;

    /// <summary>Whether a model has to look at a video before its frames can be interpolated.</summary>
    public bool NeedsAnalysis => _live == null && _models.Name != null;

    // How the system is doing where nothing has to be analyzed: Running while it gets ready for the frames of a video.
    internal MediaAnalysisState LiveState => _live?.State ?? MediaAnalysisState.Done;

    // Tries again after the system could not get ready.
    internal void RetryLive() => _live?.Retry();

    /// <summary>Creates the service for a <see cref="DecoderRegistry"/>. Its model is listed among the components from the start.</summary>
    /// <param name="components">Has ONNX Runtime already, which the removal of backgrounds registers.</param>
    /// <param name="decoders">Reads the videos.</param>
    public static FrameInterpolationService Create(RuntimeComponentManager components, Func<DecoderRegistry> decoders)
    {
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(decoders);
        string cacheFolder = HomeLayout.GetPath(HomeLayout.Motion);
        // For trying what the other systems do.
        bool isLive = AppleFrameInterpolator.IsSupported && Environment.GetEnvironmentVariable("BEUTL_INTERPOLATION_MODEL") != "1";
        ModelInstallation? installation = null;
        if (!isLive)
        {
            var model = new RifeComponent(BeutlEnvironment.GetHomeDirectoryPath());
            installation = ModelInstallation.Create(components, model, RifeComponent.DownloadSize, () => model.InstalledDirectory);
        }

        return new FrameInterpolationService(
            new RifeSource(installation, cacheFolder), isLive ? static size => new AppleFrameInterpolator(size) : null, decoders, cacheFolder);
    }

    /// <summary>Makes it the one that <paramref name="decoders"/> gives to the videos.</summary>
    public void RegisterTo(DecoderRegistry decoders)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        decoders.FrameInterpolation = this;
    }

    IReadOnlyList<InterpolatedFrame>? IFrameInterpolationProvider.FindFrames(in FrameInterpolationRequest request, VideoFramePair pair)
    {
        if (_live != null)
            return _live.FindFrames(request, pair);
        if (FindMotion(request) is not { } motion || pair is not { Before: { } before, After: { } after }
            || before.Width != after.Width || before.Height != after.Height || before.ColorType != after.ColorType)
        {
            return null;
        }

        return [new InterpolatedFrame(request.Phase, Ref<Bitmap>.Create(FrameWarp.Apply(before, after, motion)))];
    }

    void IFrameInterpolationProvider.Reused(PixelSize size) => _live?.Reused(size);

    BackgroundMatte? IFrameInterpolationProvider.FindMatte(
        in FrameInterpolationRequest request, VideoFramePair pair, BackgroundMatte before, BackgroundMatte after)
        => _live != null ? _live.FindMatte(request, pair, before, after)
            : FindMotion(request) is { } motion ? FrameWarp.Apply(before, after, motion)
            : null;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed.IsCancellationRequested)
                return;
            _disposed.Cancel();
            foreach (Job job in _jobs)
                job.Done.TrySetCanceled();
            _jobs.Clear();
        }

        _signal.Release();
        _thread?.Join();
        _idle?.Dispose();
        _models.StatusChanged -= OnModelStatusChanged;
        // What waits for an analysis learns that there is none any more.
        AnalysesChanged?.Invoke(this, EventArgs.Empty);
        _notifyTimer?.Dispose();
        _live?.Dispose();
        ReleaseIdle();
        _models.Dispose();
        foreach (MotionFile file in _files.Values)
            file.Dispose();
    }

    // The thread that waits learns from Done that the motion is there, or why not.
    private sealed record Job(InterpolatedVideo Video, string Source, MotionFile File, int Key, CancellationToken CancellationToken)
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // The motion towards the moment of request, or null where it is not there yet, or where nothing moves.
    private FrameMotion? FindMotion(in FrameInterpolationRequest request)
    {
        // Without a model the video goes on as it did, which the panel tells.
        if (_models.Name is not { } name)
            return null;

        var video = new InterpolatedVideo(request.Frame.Path, request.Frame.Deinterlace, request.Folder);
        int key = request.Moment.Key;
        if (!TryGetSource(video, out string? source))
            return request.Waits ? throw new FrameInterpolationException($"{video.Path} could not be read.") : null;

        ResetIfReplaced(video, source);
        MotionFile file = GetFile(video.Folder, source, name);
        if (file.TryGet(key, out FrameMotion? motion))
            return motion;

        if (request.Waits)
        {
            var job = new Job(video, source, file, key, request.CancellationToken);
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
                _jobs.Enqueue(job);
            }

            Wake();
            job.Done.Task.WaitAsync(request.CancellationToken).GetAwaiter().GetResult();
        }
        else
        {
            // A preview asks for nothing: it draws again when the analysis has got to the moment. It may have got there meanwhile, when
            // nobody waited to be told.
            lock (_lock)
                _missed.Add((file, key));
        }

        return file.TryGet(key, out motion) ? motion : null;
    }

    private bool TryGetSource(InterpolatedVideo video, [NotNullWhen(true)] out string? source)
    {
        try
        {
            source = _keys.Get(video.Path, video.Deinterlace);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            source = null;
            return false;
        }
    }

    private MotionFile GetFile(string? folder, string source, string model)
    {
        string name = $"{source}-{model}{Extension}";
        string cached = Path.Combine(_cacheFolder, name);
        string path = ProjectCache.GetFolder(folder, FolderName) is { } own ? Path.Combine(own, name) : cached;
        lock (_lock)
        {
            if (!_files.TryGetValue(path, out MotionFile? file))
                _files[path] = file = new MotionFile(path, path == cached ? null : cached);
            return file;
        }
    }

    private void OnLiveChanged()
    {
        Changed();
        if (_live!.State == MediaAnalysisState.Done)
            FrameAdded?.Invoke(this, EventArgs.Empty);
    }

    private void Wake()
    {
        lock (_lock)
        {
            if (_thread == null && !_disposed.IsCancellationRequested)
            {
                _thread = new Thread(Work) { IsBackground = true, Name = "Frame interpolation", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
        }

        _signal.Release();
    }

    private void Work()
    {
        while (true)
        {
            _signal.Wait();
            bool hasWorked = false;
            while (!_disposed.IsCancellationRequested)
            {
                // A render that waits holds the thread that draws.
                if (TryTake(out Job? job))
                    Do(job);
                else if (!TryStep())
                    break;
                hasWorked = true;
            }

            if (_disposed.IsCancellationRequested)
                return;
            if (hasWorked)
                WaitForIdle();
            else if (_isIdle)
                ReleaseIdle();
        }
    }

    private bool TryTake([NotNullWhen(true)] out Job? job)
    {
        lock (_lock)
            return _jobs.TryDequeue(out job);
    }

    private bool TryStep()
    {
        try
        {
            return Prepare() || Analyze();
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "The analysis of motion could not go on");
            return false;
        }
    }

    // On the worker thread, each time it has run out of work.
    private void WaitForIdle()
    {
        _isIdle = false;
        _idle ??= _time.CreateTimer(
            _ =>
            {
                _isIdle = true;
                _signal.Release();
            },
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _idle.Change(s_idleDelay, Timeout.InfiniteTimeSpan);
    }

    // The video is closed, so that it can be moved or replaced, and the memory of the model is freed.
    private void ReleaseIdle()
    {
        _isIdle = false;
        CloseVideo();
        _model?.Dispose();
        _model = null;
    }

    private void CloseVideo()
    {
        _pair?.Dispose();
        _pair = null;
        _reader?.Dispose();
        _reader = null;
        _readerOf = null;
    }

    private void Do(Job job)
    {
        try
        {
            job.CancellationToken.ThrowIfCancellationRequested();
            if (!job.File.Contains(job.Key))
            {
                // Closing Beutl does not wait for the download.
                using var either = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, _disposed.Token);
                if (_models.GetStatus().State != ModelState.Ready && !_models.InstallAsync(either.Token).GetAwaiter().GetResult())
                {
                    throw new FrameInterpolationException(
                        $"The model that follows the motion could not be installed. {_models.GetStatus().Failure?.Message}");
                }

                // The render draws the nearest frame where the two cannot be read.
                if (TryMake(job.Video, job.Source, job.File, job.Key))
                    OnAdded(job.File, job.Key);
            }

            job.Done.TrySetResult();
        }
        catch (OperationCanceledException)
        {
            job.Done.TrySetCanceled(job.CancellationToken);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not follow the motion between two frames");
            job.Done.TrySetException(ex as FrameInterpolationException ?? new FrameInterpolationException("The motion could not be followed.", ex));
        }
    }

    // Follows the motion towards the moment of key and keeps it. False where the frames around it cannot be read.
    private bool TryMake(InterpolatedVideo video, string source, MotionFile file, int key)
    {
        FrameMoment moment = FrameMoment.FromKey(key);
        // By its content, since another video can take the place of one that is open.
        VideoFramePair pair = _pair != null && _readerOf == source ? _pair : OpenVideo(video, source);
        pair.MoveTo(moment.Frame);
        if (pair.Change is not { } change)
        {
            // There is nothing between the last frame and what is not there.
            if (_reader!.VideoInfo.NumFrames is > 0 and long count && moment.Frame + 1 >= count)
            {
                file.Add(key, null);
                return true;
            }

            // The reader may have failed for good.
            pair = OpenVideo(video, source);
            pair.MoveTo(moment.Frame);
            if (pair.Change is not { } again)
                return false;
            change = again;
        }

        file.Add(key, change == FrameChange.Motion ? (_model ??= _models.Open()).Find(pair, moment.Time) : null);
        return true;
    }

    private VideoFramePair OpenVideo(InterpolatedVideo video, string source)
    {
        CloseVideo();
        MediaReader reader = MediaReader.Open(
            video.Path, new MediaOptions(MediaMode.Video) { IsBackground = true, Deinterlace = video.Deinterlace }, _decoders());
        _reader = reader;
        _readerOf = source;
        return _pair = new VideoFramePair(frame => reader.ReadVideo(frame, out Ref<Bitmap>? read) ? read : null);
    }

    // What was found is no longer missing anywhere.
    private void OnAdded(MotionFile file, int key)
    {
        bool wasMissed;
        bool hasChanged = false;
        lock (_lock)
        {
            wasMissed = _missed.Remove((file, key));
            foreach (Analysis analysis in _analyses)
            {
                if (analysis.File != file || !analysis.Missing.Remove(key))
                    continue;
                analysis.MissingSet = null;
                hasChanged = true;
            }
        }

        if (wasMissed)
            FrameAdded?.Invoke(this, EventArgs.Empty);
        if (hasChanged)
            Changed();
    }
}
