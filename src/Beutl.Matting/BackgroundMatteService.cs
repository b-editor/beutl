using System.Diagnostics.CodeAnalysis;
using Beutl.Composition;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Matting;

/// <summary>
/// Gives the effect that removes backgrounds its mattes: those of the project, and the ones that are missing, which it has a model make on a
/// thread of its own. What was asked for last comes first, as that is what the user looks at.
/// </summary>
public sealed partial class BackgroundMatteService : IBackgroundMatteProvider, IBackgroundMattePreparer, IBackgroundMatteAnalyzer, IDisposable
{
    // The folder of a project in which its mattes are. Git leaves .beutl out, and so do the versions of the project.
    internal const string FolderName = "mattes";
    private const string DrawnPictures = "drawn";
    private const string Extension = ".mattes";
    // The preview asks for more than it can get while it is played or scrubbed. What is no longer looked at is dropped.
    private const int MaxPending = 24;
    private const int MaxRecent = 16;
    internal static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(30);
    // How long the worker thread has nothing to do before it lets go of the video and the pictures that it kept for the next frame.
    internal static readonly TimeSpan s_idleDelay = TimeSpan.FromSeconds(5);
    // The frame itself, and the two on each side of it, from the inside out.
    private static readonly int[] s_around = [0, 1, -1, 2, -2];
    private static readonly ILogger s_logger = Log.CreateLogger<BackgroundMatteService>();
    private static readonly BackgroundMatte s_nothing = new(IMatteModel.Side, IMatteModel.Side, new byte[IMatteModel.Side * IMatteModel.Side]);
    private static readonly BackgroundMatte s_everything = CreateFull();

    private readonly Lock _lock = new();
    private readonly IMatteModelSource _models;
    private readonly Func<DecoderRegistry> _decoders;
    private readonly string _cacheFolder;
    private readonly TimeProvider _time;
    private readonly MediaKeys _keys = new();
    private readonly Dictionary<string, MatteFile> _files = new(StringComparer.Ordinal);
    private readonly LinkedList<Job> _jobs = [];
    // What a preview drew without its matte, or with one that the frames around it had no say in yet.
    private readonly HashSet<(MatteFile File, UInt128 Key)> _missed = [];
    // When it failed. It is tried again after a while, as another program may have needed the memory for example.
    private readonly Dictionary<(MatteFile File, UInt128 Key), long> _failed = [];
    private readonly LinkedList<((MatteFile File, int Index) Key, BackgroundMatte Matte)> _recent = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _disposed = new();
    private Thread? _thread;
    private MediaReader? _reader;
    private string? _readerOf;
    private ITimer? _idle;
    private volatile bool _isIdle;

    // cacheFolder has the mattes of what is in no project.
    internal BackgroundMatteService(
        IMatteModelSource models, Func<DecoderRegistry> decoders, string cacheFolder, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _models = models;
        _decoders = decoders;
        _cacheFolder = cacheFolder;
        _models.DownloadChanged += OnDownloadChanged;
    }

    public event EventHandler? MatteAdded;

    // The thread that waits for a matte learns from it that it is there, or why not.
    private sealed class Job(
        MatteFile file, UInt128 key, string model, MediaFrame? frame, string? source, SKBitmap? picture, TaskCompletionSource? done)
    {
        public MatteFile File => file;
        public UInt128 Key => key;
        public string Model => model;
        public MediaFrame? Frame => frame;
        // Names the content of the frame's file.
        public string? Source => source;
        public SKBitmap? Picture => picture;
        public TaskCompletionSource? Done => done;
        // The analysis that the frame is made for, where it is not the preview or a render that asked.
        public Analysis? Analysis { get; init; }
        // What the picked subjects are followed by, where the matte is of them.
        public TrackPlan? Plan { get; init; }
        // What was painted is followed by this one, where the matte is there and a render waits for that.
        public TrackPlan? StrokePlan { get; init; }
        // Cancels a render's wait, which following subjects to a far frame can make long.
        public CancellationToken CancellationToken { get; init; }
    }

    public BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request)
    {
        if (!TryGetSource(frame, request, out string? source))
            return null;

        int index = frame.Index ?? 0;
        var subject = new BackgroundMatteSubject(
            frame.Path, frame.Deinterlace, frame.Index == null, request.Folder, request.Accuracy, request.Picks, request.Strokes);
        BackgroundMatte? matte = FindUncorrected(frame, request, subject, source, index);
        if (matte == null || StrokeCorrections.Of(request.Strokes, subject.IsStill) is not { } strokes)
            return matte;

        BackgroundMatte corrected = Correct(matte, subject, source, strokes, index, out bool isComplete);
        if (isComplete || !_models.HasTracker)
            return corrected;

        if (request.Waits && _models.GetName(request.Accuracy) is { } model)
        {
            MatteSources sources = FindSources(subject, source, model, GetAnchors(subject));
            Wait(
                new Job(sources.Own(index), (UInt128)index, model, frame, source, null, new())
                {
                    StrokePlan = new TrackPlan(subject, sources),
                    CancellationToken = request.CancellationToken,
                },
                request);
            return Correct(matte, subject, source, strokes, index, out _);
        }

        // A preview follows nothing: it draws again when the analysis has got to the frame.
        lock (_lock)
            _uncorrected.Add((source, index));
        // It may have got there meanwhile, when nobody waited to be told.
        return IsCorrected(subject, source, index) ? Correct(matte, subject, source, strokes, index, out _) : corrected;
    }

    // The matte as the models make it, before what was painted.
    private BackgroundMatte? FindUncorrected(
        MediaFrame frame, in BackgroundMatteRequest request, BackgroundMatteSubject subject, string source, int index)
    {
        SubjectAnchors? anchors = GetAnchors(subject);
        (bool isHeldBack, bool foundNoSubject) = LookUp(subject, source);
        // Where no subject is found anywhere, the picture stays as it is rather than leave nothing of it. On the frames on which something
        // is painted to be kept, that is the subject.
        if (foundNoSubject)
        {
            return StrokeCorrections.Of(request.Strokes, subject.IsStill)?.KeepsOn(index) switch
            {
                true => s_nothing,
                false => s_everything,
                null => null,
            };
        }

        bool usesNeighbors = request.ReducesFlicker && frame.Index != null;
        if (Choose(request, source, (UInt128)index, usesNeighbors, anchors) is not { } chosen)
            return request.Waits ? throw new BackgroundMatteException("No model finds subjects on this computer.") : null;

        BackgroundMatteRequest asked = request;
        MatteFile file = chosen.File;
        // For picked subjects, the frames that other anchors rule are in other files.
        MatteFile FileOf(int number)
            => anchors == null ? file : GetFile(asked.Folder, source, chosen.Name + GetSuffix(anchors, number));

        List<BackgroundMatte> mattes = Collect(FileOf, index, usesNeighbors, out List<int> missing);
        if (missing.Count > 0 && chosen.Model is { } model)
        {
            TrackPlan? plan = anchors == null ? null : new TrackPlan(subject, FindSources(subject, source, model, anchors));
            Job CreateJob(int number, TaskCompletionSource? done)
                => new(
                    FileOf(number), (UInt128)number, model, frame with { Index = frame.Index is null ? null : number }, source, null, done)
                {
                    Plan = plan,
                    CancellationToken = asked.CancellationToken,
                };

            if (request.Waits)
            {
                foreach (int number in missing)
                    Wait(CreateJob(number, new()), request);
                mattes = Collect(FileOf, index, usesNeighbors, out missing);
            }
            else if (!isHeldBack && MayAsk(plan == null ? model : MatteModelNames.WithTracker(model)))
            {
                // A preview does not follow anyone: it waits for the analysis to reach the frame, and makes the matte where it has.
                Ask(file, (UInt128)index, missing
                    .Where(number => plan == null || IsFollowed(plan, number))
                    .Select(number => CreateJob(number, null)));
            }
        }

        // The frame itself comes first, and has none where the video has no such frame, or none that can be read.
        if (!file.TryGet((UInt128)index, out BackgroundMatte? own))
        {
            if (!request.Waits)
                return FindForeign(request, source, (UInt128)index, anchors);
            // Without the tracker, as on a Mac with an Intel processor, only what was followed elsewhere is there.
            return chosen.Model == null ? throw new BackgroundMatteException("This computer cannot follow picked subjects.") : null;
        }

        if (own == null || !usesNeighbors || mattes.Count < 3)
            return own;

        // It is kept only when it is final. A frame that is missing now can come later, also after a render that could not read it. One of
        // frames in two files is not kept, as a correction can change one of the two.
        bool isInOneFile = s_around.All(distance => index + distance < 0 || FileOf(index + distance) == file);
        return missing.Count == 0 && isInOneFile ? GetSteadied(file, index, mattes) : MatteMedian.Of(mattes);
    }

    public BackgroundMatte? FindForPicture(Bitmap picture, in BackgroundMatteRequest request)
    {
        ArgumentNullException.ThrowIfNull(picture);
        SKBitmap copy = MattePictures.Create(picture);
        UInt128 key = MattePictures.GetKey(copy);
        (MatteFile File, string? Model, string Name)? found = Choose(request, DrawnPictures, key, usesNeighbors: false, anchors: null);
        if (found is not { } chosen)
        {
            copy.Dispose();
            return request.Waits ? throw new BackgroundMatteException("No model finds subjects on this computer.") : null;
        }

        if (chosen.File.TryGet(key, out BackgroundMatte? matte))
        {
            copy.Dispose();
            return matte;
        }

        // Only what is there already comes from a model that is not of this computer.
        string model = chosen.Model!;
        if (!request.Waits)
        {
            if (MayAsk(model))
                Ask(chosen.File, key, [new Job(chosen.File, key, model, null, null, copy, null)]);
            else
                copy.Dispose();
            return null;
        }

        Wait(new Job(chosen.File, key, model, null, null, copy, new()), request);
        return chosen.File.TryGet(key, out matte) ? matte : null;
    }

    private static BackgroundMatte CreateFull()
    {
        var values = new byte[IMatteModel.Side * IMatteModel.Side];
        values.AsSpan().Fill(byte.MaxValue);
        return new BackgroundMatte(IMatteModel.Side, IMatteModel.Side, values);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed.IsCancellationRequested)
                return;
            _disposed.Cancel();
            foreach (Job job in _jobs)
            {
                job.Done?.TrySetCanceled();
                job.Picture?.Dispose();
            }

            _jobs.Clear();
        }

        _signal.Release();
        _thread?.Join();
        _idle?.Dispose();
        _models.DownloadChanged -= OnDownloadChanged;
        // What waits for an analysis learns that there is none any more.
        AnalysesChanged?.Invoke(this, EventArgs.Empty);
        _notifyTimer?.Dispose();
        DisposePickers();
        DisposeTracks();
        _reader?.Dispose();
        _models.Dispose();
        foreach (MatteFile file in _files.Values)
            file.Dispose();
    }

    private bool TryGetSource(MediaFrame frame, in BackgroundMatteRequest request, [NotNullWhen(true)] out string? source)
    {
        try
        {
            source = _keys.Get(frame.Path, frame.Deinterlace);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            source = null;
            return request.Waits ? throw new BackgroundMatteException($"{frame.Path} could not be read.", ex) : false;
        }
    }

    // A download that failed is not started again by a preview that draws.
    private bool MayAsk(string name) => _models.GetDownload(name).State != MatteModelDownloadState.Failed;

    // Where the matte is, or is to be made, the model that makes the missing ones there, which is null where this computer has none for
    // it, and the name of the model whose file it is.
    //
    // The models do not agree on every hair, so one video has the mattes of one of them. What another computer made with a model of its own
    // is used as long as nothing is missing in it that was asked for. Then all of the video is done here.
    //
    // The matte is read, not only looked up, since one that is damaged is missing as well. Anchors are those of picked subjects.
    private (MatteFile File, string? Model, string Name)? Choose(
        in BackgroundMatteRequest request, string source, UInt128 key, bool usesNeighbors, SubjectAnchors? anchors)
    {
        string? own = _models.GetName(request.Accuracy);
        // Without the tracker only what is there already can be used.
        string? maker = anchors != null && !_models.HasTracker ? null : own;
        string suffix = GetSuffix(anchors, key);
        MatteFile? ownFile = own == null ? null : GetFile(request.Folder, source, own + suffix);
        if (ownFile?.TryGet(key, out _) == true)
            return (ownFile, maker, own!);

        // The same model makes the same mattes for the other accuracy.
        MatteFile? twinFile = null;
        if (own != null && MatteModelNames.IsBiRefNet(own))
        {
            string twin = GetTwin(own);
            twinFile = GetFile(request.Folder, source, twin + suffix);
            if (twinFile.TryGet(key, out _))
                return (twinFile, anchors != null && !_models.HasTracker ? null : twin, twin);
        }

        if (GetForeignName(request.Accuracy, own) is { } foreignName
            && (own == null || !IsMadeHereAlready(request.Folder, source, own, anchors))
            && GetFile(request.Folder, source, foreignName + suffix) is { } foreign && foreign.TryGet(key, out _))
        {
            // The frames around it are missing where they were not asked for there.
            List<int> missing = [];
            if (usesNeighbors)
            {
                string? folder = request.Folder;
                Collect(
                    number => GetFile(folder, source, foreignName + GetSuffix(anchors, number)), (int)key, usesNeighbors, out missing);
            }

            if (maker == null || missing.Count == 0)
                return (foreign, null, foreignName);
        }

        return ownFile == null ? null : (ownFile, maker, own!);
    }

    private static string GetTwin(string name)
        => name == MatteModelNames.BiRefNet ? MatteModelNames.BiRefNetForStandard : MatteModelNames.BiRefNet;

    // What Standard means on a computer with the other choice of models.
    private static string? GetForeignName(BackgroundRemovalAccuracy accuracy, string? own)
        => accuracy == BackgroundRemovalAccuracy.High ? null
            : own == MatteModelNames.Vision ? MatteModelNames.BiRefNetForStandard : MatteModelNames.Vision;

    // Whether this computer has made a matte of the video with the model, or with the same one for the other accuracy, for any of the
    // anchors.
    private bool IsMadeHereAlready(string? folder, string source, string own, SubjectAnchors? anchors)
    {
        string[] names = MatteModelNames.IsBiRefNet(own) ? [own, GetTwin(own)] : [own];
        IEnumerable<string> suffixes = anchors?.SetNames.Select(GetSuffix) ?? [""];
        return suffixes.Any(suffix => names.Any(name => !GetFile(folder, source, name + suffix).IsEmpty));
    }

    // What the name of a matte file says besides the model: the anchors of picked subjects that rule the frame.
    private static string GetSuffix(SubjectAnchors? anchors, UInt128 frame)
        => anchors == null ? "" : GetSuffix(anchors.GetSetName((int)frame));

    private static string GetSuffix(SubjectAnchors? anchors, int frame)
        => anchors == null ? "" : GetSuffix(anchors.GetSetName(frame));

    private static string GetSuffix(string set) => $"-{MatteModelNames.Tracker}-{set}";

    private static SubjectAnchors? GetAnchors(BackgroundMatteSubject subject)
        => subject.Picks is { } picks && SubjectAnchors.Of(picks, subject.IsStill) is { IsEmpty: false } anchors ? anchors : null;

    // While the video is done again here, a preview goes on showing what the other computer made.
    private BackgroundMatte? FindForeign(in BackgroundMatteRequest request, string source, UInt128 key, SubjectAnchors? anchors)
        => GetForeignName(request.Accuracy, _models.GetName(request.Accuracy)) is { } name
            && GetFile(request.Folder, source, name + GetSuffix(anchors, key)).TryGet(key, out BackgroundMatte? matte) ? matte : null;

    private MatteFile GetFile(string? folder, string source, string model)
    {
        string name = $"{source}-{model}{Extension}";
        string cached = Path.Combine(_cacheFolder, name);
        string path = GetMatteFolder(folder) is { } own ? Path.Combine(own, name) : cached;
        lock (_lock)
        {
            if (!_files.TryGetValue(path, out MatteFile? file))
                _files[path] = file = new MatteFile(path, path == cached ? null : cached);
            return file;
        }
    }

    // A project can come from anyone. Links in it must not have files written outside of it.
    private static string? GetMatteFolder(string? project)
    {
        if (project == null)
            return null;

        string own = Path.Combine(project, ".beutl");
        string mattes = Path.Combine(own, FolderName);
        return new DirectoryInfo(own).LinkTarget == null && new DirectoryInfo(mattes).LinkTarget == null ? mattes : null;
    }

    private static List<BackgroundMatte> Collect(Func<int, MatteFile> fileOf, int index, bool usesNeighbors, out List<int> missing)
    {
        var mattes = new List<BackgroundMatte>(s_around.Length);
        missing = [];
        foreach (int distance in usesNeighbors ? s_around : [0])
        {
            int number = index + distance;
            if (number < 0)
                continue;
            if (!fileOf(number).TryGet((UInt128)number, out BackgroundMatte? matte))
                missing.Add(number);
            else if (matte != null)
                mattes.Add(matte);
        }

        return mattes;
    }

    // A frame is drawn many times while its element is edited.
    private BackgroundMatte GetSteadied(MatteFile file, int index, List<BackgroundMatte> mattes)
    {
        lock (_lock)
        {
            foreach (((MatteFile, int) key, BackgroundMatte matte) in _recent)
            {
                if (key == (file, index))
                    return matte;
            }
        }

        BackgroundMatte steadied = MatteMedian.Of(mattes);
        lock (_lock)
        {
            _recent.AddFirst(((file, index), steadied));
            if (_recent.Count > MaxRecent)
                _recent.RemoveLast();
        }

        return steadied;
    }

    private void Ask(MatteFile file, UInt128 key, IEnumerable<Job> jobs)
    {
        lock (_lock)
        {
            _missed.Add((file, key));
            // In front of everything asked for before, and the frame itself in front of those around it.
            LinkedListNode<Job>? last = null;
            foreach (Job job in jobs)
            {
                if (_disposed.IsCancellationRequested || HasJustFailed(job))
                {
                    job.Picture?.Dispose();
                    continue;
                }

                for (LinkedListNode<Job>? node = _jobs.First; node != null; node = node.Next)
                {
                    if (node.Value.Done == null && node.Value.File == job.File && node.Value.Key == job.Key)
                    {
                        node.Value.Picture?.Dispose();
                        _jobs.Remove(node);
                        break;
                    }
                }

                last = last?.List == null ? _jobs.AddFirst(job) : _jobs.AddAfter(last, job);
            }

            while (_jobs.Count > MaxPending && _jobs.Last is { Value.Done: null } dropped)
            {
                dropped.Value.Picture?.Dispose();
                _jobs.RemoveLast();
            }
        }

        Wake();
    }

    private bool HasJustFailed(Job job)
        => _failed.TryGetValue((job.File, job.Key), out long time) && _time.GetElapsedTime(time) < s_retryDelay;

    private void Wait(Job job, in BackgroundMatteRequest request)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            _jobs.AddFirst(job);
        }

        Wake();
        job.Done!.Task.WaitAsync(request.CancellationToken).GetAwaiter().GetResult();
    }

    private void Wake()
    {
        lock (_lock)
        {
            if (_thread == null && !_disposed.IsCancellationRequested)
            {
                _thread = new Thread(Work) { IsBackground = true, Name = "Background removal", Priority = ThreadPriority.BelowNormal };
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
                // What the user points at comes first, then what the preview and the renders ask for, then the analyses, one frame of which is
                // made at a time.
                if (!TryPick())
                {
                    if (Take() is { } job)
                        Do(job);
                    else if (!TryStep())
                        break;
                }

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

    // The video is closed, so that it can be moved or replaced, and some 100 MB of pictures are freed. What comes next reads them again.
    private void ReleaseIdle()
    {
        _isIdle = false;
        ReleaseTracks();
        _reader?.Dispose();
        _reader = null;
        _readerOf = null;
    }

    private bool TryStep()
    {
        try
        {
            return Step();
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "The analysis of backgrounds could not go on");
            return false;
        }
    }

    private Job? Take()
    {
        lock (_lock)
        {
            if (_jobs.First is not { } first)
                return null;
            // A render that waits holds the thread that draws.
            LinkedListNode<Job> next = first;
            for (LinkedListNode<Job>? node = first; node != null; node = node.Next)
            {
                if (node.Value.Done != null)
                {
                    next = node;
                    break;
                }
            }

            _jobs.Remove(next);
            return next.Value;
        }
    }

    // True where the matte is there afterwards.
    private bool Do(Job job)
    {
        try
        {
            if (job.StrokePlan is { } strokes)
            {
                FollowStrokes(job, strokes);
                job.Done?.TrySetResult();
                return true;
            }

            if (!job.File.Contains(job.Key))
            {
                IMatteModel? model = job.Done != null ? _models.Get(job.Model, _disposed.Token) : _models.TryGet(job.Model);
                // It is being installed. The frame is asked for again when that is done, as the preview draws again then.
                if (model == null)
                    return false;

                if (job.Plan is { } plan)
                {
                    if (!Follow(job, plan, model))
                        return false;
                }
                else if (!TryFind(job, model, out BackgroundMatte? matte))
                {
                    GiveUp(job);
                    return false;
                }
                else
                {
                    job.File.Add(job.Key, matte);
                    OnAdded(job.File, job.Key, matte);
                }
            }
            else if (job.Analysis != null && job.File.TryGet(job.Key, out BackgroundMatte? known))
            {
                OnAdded(job.File, job.Key, known);
            }

            job.Done?.TrySetResult();
            NotifyAdded(job);
            return true;
        }
        catch (OperationCanceledException) when (job.CancellationToken.IsCancellationRequested)
        {
            job.Done?.TrySetCanceled(job.CancellationToken);
            return false;
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not look for the subjects of a picture");
            MarkFailed(job);
            if (job.Analysis is { } analysis)
                FailAnalysis(analysis, job.File, (int)job.Key, ex.Message);
            job.Done?.TrySetException(
                ex as BackgroundMatteException ?? new BackgroundMatteException("The background could not be removed.", ex));
            return false;
        }
        finally
        {
            job.Picture?.Dispose();
        }
    }

    // A frame that cannot be read is not kept, so that it is tried again. The render that waits has no picture of it either.
    private void GiveUp(Job job)
    {
        s_logger.LogWarning("A frame could not be read to look for its subjects");
        MarkFailed(job);
        if (job.Analysis is { } skipped)
            Skip(skipped, job.File, (int)job.Key);
        job.Done?.TrySetResult();
    }

    // Follows the picked subjects towards the frame of a job: one step for an analysis, and all the way for a render that waits. False
    // where the matte is not there yet, or cannot be made.
    private bool Follow(Job job, TrackPlan plan, IMatteModel model)
    {
        ITrackerModel? tracker;
        if (job.Done == null)
        {
            tracker = _models.TryGetTracker();
        }
        else
        {
            // Closing Beutl does not wait for the download.
            using var either = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, _disposed.Token);
            tracker = _models.GetTracker(either.Token);
        }

        if (tracker == null)
            return false;

        int target = (int)job.Key;
        Func<int, bool> isWanted = job.Analysis is { } analysis ? frame => IsMissing(analysis, frame) : frame => frame == target;
        while (true)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            switch (Advance(plan, target, model, tracker, isWanted, job.CancellationToken))
            {
                case TrackStep.Made:
                    return true;
                case TrackStep.PastEnd:
                    // There is no picture after the last frame of a video, which is remembered as well.
                    job.File.Add(job.Key, null);
                    OnAdded(job.File, job.Key, null);
                    return true;
                case TrackStep.Unreachable:
                    GiveUp(job);
                    return false;
                case TrackStep.Stepped when job.Done == null:
                    return false;
            }
        }
    }

    private void MarkFailed(Job job)
    {
        lock (_lock)
            _failed[(job.File, job.Key)] = _time.GetTimestamp();
    }

    private void NotifyAdded(Job job)
    {
        bool wasMissed;
        lock (_lock)
        {
            wasMissed = _missed.Remove((job.File, job.Key));
            if (job.Frame is { Index: { } index })
            {
                // Those whose frames around them are complete now.
                foreach (int distance in s_around)
                {
                    int number = index + distance;
                    if (number >= 0 && _missed.Contains((job.File, (UInt128)number))
                        && s_around.All(other => number + other < 0 || job.File.Contains((UInt128)(number + other))))
                    {
                        wasMissed |= _missed.Remove((job.File, (UInt128)number));
                    }
                }

                // It comes back into the set, as it is drawn once more when the frames around it are there.
                if (wasMissed && s_around.Any(other => index + other >= 0 && !job.File.Contains((UInt128)(index + other))))
                    _missed.Add((job.File, job.Key));
            }
        }

        if (wasMissed)
            MatteAdded?.Invoke(this, EventArgs.Empty);
    }

    // False where the frame could not be read. There is no matte after the last one.
    private bool TryFind(Job job, IMatteModel model, out BackgroundMatte? matte)
    {
        matte = null;
        if (job.Picture is { } picture)
        {
            matte = model.Find(picture);
            return true;
        }

        if (!TryReadPicture(job.Frame!.Value, job.Source, out SKBitmap? shown))
            return false;

        using (shown)
            matte = shown == null ? null : model.Find(shown);
        return true;
    }

    // What the models look at of a frame of a file, or null after the last frame of a video. False where it cannot be read.
    private bool TryReadPicture(MediaFrame frame, string? source, out SKBitmap? picture)
    {
        picture = null;
        if (frame.Index is not { } index)
        {
            var still = new ImageSource();
            still.ReadFrom(new Uri(frame.Path));
            using ImageSource.Resource image = still.ToResource(new CompositionContext(MediaTime.Zero) { DisableResourceShare = true });
            if (image.IsOffline || image.Bitmap is not { } bitmap)
                throw new BackgroundMatteException($"{frame.Path} could not be read.");
            picture = MattePictures.Create(bitmap);
            return true;
        }

        // By its content, since another video can take the place of one that is open.
        MediaReader reader = _reader != null && _readerOf == source ? _reader : Open(frame, source);
        if (!reader.ReadVideo(index, out Ref<Bitmap>? read))
        {
            // The number of frames is an estimate for some files. There can be more, so it says nothing about one that was read, and fewer, so
            // that one before it that cannot be read is no reason for an output to fail.
            if (reader.VideoInfo.NumFrames is > 0 and long count && index >= count)
                return true;
            // The reader may have failed for good.
            if (!Open(frame, source).ReadVideo(index, out read))
                return false;
        }

        using (read)
            picture = MattePictures.Create(read.Value);
        return true;
    }

    private MediaReader Open(MediaFrame frame, string? source)
    {
        _reader?.Dispose();
        _reader = null;
        _reader = MediaReader.Open(
            frame.Path, new MediaOptions(MediaMode.Video) { IsBackground = true, Deinterlace = frame.Deinterlace }, _decoders());
        _readerOf = source;
        return _reader;
    }
}
