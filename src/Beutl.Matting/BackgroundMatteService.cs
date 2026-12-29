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
    // The frame itself, and the two on each side of it, from the inside out.
    private static readonly int[] s_around = [0, 1, -1, 2, -2];
    private static readonly ILogger s_logger = Log.CreateLogger<BackgroundMatteService>();

    private readonly Lock _lock = new();
    private readonly IMatteModelSource _models;
    private readonly Func<DecoderRegistry> _decoders;
    private readonly string _cacheFolder;
    private readonly MediaKeys _keys = new();
    private readonly Dictionary<string, MatteFile> _files = new(StringComparer.Ordinal);
    private readonly LinkedList<Job> _jobs = [];
    // What a preview drew without its matte, or with one that the frames around it had no say in yet.
    private readonly HashSet<(MatteFile File, UInt128 Key)> _missed = [];
    private readonly HashSet<(MatteFile File, UInt128 Key)> _failed = [];
    private readonly LinkedList<((MatteFile File, int Index) Key, BackgroundMatte Matte)> _recent = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _disposed = new();
    private Thread? _thread;
    private MediaReader? _reader;
    private MediaFrame _readerOf;

    // cacheFolder has the mattes of what is in no project.
    internal BackgroundMatteService(IMatteModelSource models, Func<DecoderRegistry> decoders, string cacheFolder)
    {
        _models = models;
        _decoders = decoders;
        _cacheFolder = cacheFolder;
        _models.DownloadChanged += OnDownloadChanged;
    }

    public event EventHandler? MatteAdded;

    // The thread that waits for a matte learns from it that it is there, or why not.
    private sealed class Job(MatteFile file, UInt128 key, string model, MediaFrame? frame, SKBitmap? picture, TaskCompletionSource? done)
    {
        public MatteFile File => file;
        public UInt128 Key => key;
        public string Model => model;
        public MediaFrame? Frame => frame;
        public SKBitmap? Picture => picture;
        public TaskCompletionSource? Done => done;
        // The analysis that the frame is made for, where it is not the preview or a render that asked.
        public Analysis? Analysis { get; init; }
    }

    public BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request)
    {
        if (!TryGetSource(frame, request, out string? source))
            return null;

        int index = frame.Index ?? 0;
        (bool isHeldBack, bool foundNoSubject) = LookUp(
            new BackgroundMatteSubject(frame.Path, frame.Deinterlace, frame.Index == null, request.Folder, request.Accuracy));
        // Where no subject is found anywhere, the picture stays as it is rather than leave nothing of it.
        if (foundNoSubject)
            return null;

        (string Name, MatteFile File)? made = FindMade(request, source, (UInt128)index);
        string? name = made?.Name ?? _models.GetName(request.Accuracy);
        if (name == null)
            return request.Waits ? throw new BackgroundMatteException("No model finds subjects on this computer.") : null;

        MatteFile file = made?.File ?? GetFile(request.Folder, source, name);
        bool usesNeighbors = request.ReducesFlicker && frame.Index != null;
        List<BackgroundMatte> mattes = Collect(file, index, usesNeighbors, out List<int> missing);
        if (missing.Count > 0 && _models.CanRun(name))
        {
            if (request.Waits)
            {
                foreach (int number in missing)
                    Wait(new Job(file, (UInt128)number, name, frame with { Index = frame.Index is null ? null : number }, null, new()), request);
                mattes = Collect(file, index, usesNeighbors, out _);
            }
            else if (!isHeldBack && MayAsk(name))
            {
                Ask(file, (UInt128)index, missing.Select(number =>
                    new Job(file, (UInt128)number, name, frame with { Index = frame.Index is null ? null : number }, null, null)));
            }
        }

        // The frame itself comes first, and has none where the video has no such frame.
        if (!file.TryGet((UInt128)index, out BackgroundMatte? own) || own == null)
            return null;
        if (!usesNeighbors || mattes.Count < 3)
            return own;

        return missing.Count == 0 || request.Waits ? GetSteadied(file, index, mattes) : MatteMedian.Of(mattes);
    }

    public BackgroundMatte? FindForPicture(Bitmap picture, in BackgroundMatteRequest request)
    {
        ArgumentNullException.ThrowIfNull(picture);
        SKBitmap copy = MattePictures.Create(picture);
        UInt128 key = MattePictures.GetKey(copy);
        if (FindMade(request, DrawnPictures, key) is { } made && made.File.TryGet(key, out BackgroundMatte? matte))
        {
            copy.Dispose();
            return matte;
        }

        if (_models.GetName(request.Accuracy) is not { } name)
        {
            copy.Dispose();
            return request.Waits ? throw new BackgroundMatteException("No model finds subjects on this computer.") : null;
        }

        MatteFile file = GetFile(request.Folder, DrawnPictures, name);
        if (!request.Waits)
        {
            if (MayAsk(name))
                Ask(file, key, [new Job(file, key, name, null, copy, null)]);
            else
                copy.Dispose();
            return null;
        }

        Wait(new Job(file, key, name, null, copy, new()), request);
        return file.TryGet(key, out matte) ? matte : null;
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
        _models.DownloadChanged -= OnDownloadChanged;
        // What waits for an analysis learns that there is none any more.
        AnalysesChanged?.Invoke(this, EventArgs.Empty);
        _notifyTimer?.Dispose();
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

    private static string[] NamesFor(BackgroundRemovalAccuracy accuracy)
        => accuracy == BackgroundRemovalAccuracy.High ? [MatteModelNames.BiRefNet] : [MatteModelNames.Vision, MatteModelNames.BiRefNet];

    // A download that failed is not started again by a preview that draws.
    private bool MayAsk(string name) => _models.GetDownload(name).State != MatteModelDownloadState.Failed;

    // What another computer made counts as well, so that the picture is the same there and here.
    private (string Name, MatteFile File)? FindMade(in BackgroundMatteRequest request, string source, UInt128 key)
    {
        foreach (string name in NamesFor(request.Accuracy))
        {
            MatteFile file = GetFile(request.Folder, source, name);
            if (file.Contains(key))
                return (name, file);
        }

        return null;
    }

    private MatteFile GetFile(string? folder, string source, string model)
    {
        string path = Path.Combine(GetMatteFolder(folder) ?? _cacheFolder, $"{source}-{model}{Extension}");
        lock (_lock)
        {
            if (!_files.TryGetValue(path, out MatteFile? file))
                _files[path] = file = new MatteFile(path);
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

    private static List<BackgroundMatte> Collect(MatteFile file, int index, bool usesNeighbors, out List<int> missing)
    {
        var mattes = new List<BackgroundMatte>(s_around.Length);
        missing = [];
        foreach (int distance in usesNeighbors ? s_around : [0])
        {
            int number = index + distance;
            if (number < 0)
                continue;
            if (!file.TryGet((UInt128)number, out BackgroundMatte? matte))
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
                if (_disposed.IsCancellationRequested || _failed.Contains((job.File, job.Key)))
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
            while (!_disposed.IsCancellationRequested)
            {
                // What the preview and the renders ask for goes before the analyses, one frame of which is made at a time.
                if (Take() is { } job)
                    Do(job);
                else if (!TryStep())
                    break;
            }

            if (_disposed.IsCancellationRequested)
                return;
        }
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
            if (!job.File.Contains(job.Key))
            {
                IMatteModel? model = job.Done != null ? _models.Get(job.Model, _disposed.Token) : _models.TryGet(job.Model);
                // It is being installed. The frame is asked for again when that is done, as the preview draws again then.
                if (model == null)
                    return false;

                BackgroundMatte? matte = Find(job, model);
                job.File.Add(job.Key, matte);
                OnAdded(job.File, job.Key, matte);
            }
            else if (job.Analysis != null && job.File.TryGet(job.Key, out BackgroundMatte? known))
            {
                OnAdded(job.File, job.Key, known);
            }

            job.Done?.TrySetResult();
            if (job.Done == null)
                NotifyAdded(job);
            return true;
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not look for the subjects of a picture");
            if (job.Done == null)
            {
                lock (_lock)
                    _failed.Add((job.File, job.Key));
            }

            if (job.Analysis is { } analysis)
                FailAnalysis(analysis, ex.Message);
            job.Done?.TrySetException(
                ex as BackgroundMatteException ?? new BackgroundMatteException("The background could not be removed.", ex));
            return false;
        }
        finally
        {
            job.Picture?.Dispose();
        }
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

    private BackgroundMatte? Find(Job job, IMatteModel model)
    {
        if (job.Picture is { } picture)
            return model.Find(picture);

        MediaFrame frame = job.Frame!.Value;
        if (frame.Index is not { } index)
        {
            var source = new ImageSource();
            source.ReadFrom(new Uri(frame.Path));
            using ImageSource.Resource image = source.ToResource(new CompositionContext(MediaTime.Zero) { DisableResourceShare = true });
            if (image.IsOffline || image.Bitmap is not { } bitmap)
                throw new BackgroundMatteException($"{frame.Path} could not be read.");
            using SKBitmap still = MattePictures.Create(bitmap);
            return model.Find(still);
        }

        MediaFrame of = frame with { Index = null };
        if (_reader == null || _readerOf != of)
        {
            _reader?.Dispose();
            _reader = null;
            _reader = MediaReader.Open(
                frame.Path, new MediaOptions(MediaMode.Video) { IsBackground = true, Deinterlace = frame.Deinterlace }, _decoders());
            _readerOf = of;
        }

        // After its last frame a video has no picture, which is remembered as well.
        if (!_reader.ReadVideo(index, out Ref<Bitmap>? read))
            return null;

        using (read)
        using (SKBitmap shown = MattePictures.Create(read.Value))
            return model.Find(shown);
    }
}
