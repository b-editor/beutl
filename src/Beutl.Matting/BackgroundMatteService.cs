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
public sealed class BackgroundMatteService : IBackgroundMatteProvider, IDisposable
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
    }

    public BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request)
    {
        if (!TryGetSource(frame, request, out string? source))
            return null;

        int index = frame.Index ?? 0;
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
            else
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
            Ask(file, key, [new Job(file, key, name, null, copy, null)]);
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

    // What another computer made counts as well, so that the picture is the same there and here.
    private (string Name, MatteFile File)? FindMade(in BackgroundMatteRequest request, string source, UInt128 key)
    {
        ReadOnlySpan<string> names = request.Accuracy == BackgroundRemovalAccuracy.High
            ? [MatteModelNames.BiRefNet]
            : [MatteModelNames.Vision, MatteModelNames.BiRefNet];
        foreach (string name in names)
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
            while (Take() is { } job)
                Do(job);
            if (_disposed.IsCancellationRequested)
                return;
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

    private void Do(Job job)
    {
        try
        {
            if (!job.File.Contains(job.Key))
            {
                IMatteModel? model = job.Done != null ? _models.Get(job.Model, _disposed.Token) : _models.TryGet(job.Model);
                // It is being installed. The frame is asked for again when that is done, as the preview draws again then.
                if (model == null)
                    return;

                job.File.Add(job.Key, Find(job, model));
            }

            job.Done?.TrySetResult();
            if (job.Done == null)
                NotifyAdded(job);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not look for the subjects of a picture");
            if (job.Done == null)
            {
                lock (_lock)
                    _failed.Add((job.File, job.Key));
            }

            job.Done?.TrySetException(
                ex as BackgroundMatteException ?? new BackgroundMatteException("The background could not be removed.", ex));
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
