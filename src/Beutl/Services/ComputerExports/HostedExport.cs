using System.Text.Json;
using Beutl.AgentToolkit.Rendering;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Dispatcher = Avalonia.Threading.Dispatcher;
using IImage = Avalonia.Media.IImage;

namespace Beutl.Services.ComputerExports;

// Something that keeps an export of another computer from being made, which that computer tells its user.
internal sealed class ComputerExportException(RemoteComputerExportProblem problem) : Exception(problem.Message ?? problem.Kind.ToString())
{
    public RemoteComputerExportProblem Problem { get; } = problem;
}

// An export that this computer makes for another one, in a folder of its own: the files of the project under their names, and what
// came of it. The folder outlives this process once the export has ended.
internal sealed class HostedExport : IRunningOutput
{
    private const string FilesFolder = "files";
    private const string ResultsFolder = "results";
    private const string ResultsFile = "results.json";
    private const string RecordFile = "export.json";
    // Keeps a problem below the size that a message can have.
    private const int MaxNames = 100;
    private const int MaxMessages = 10;
    // Decoders can be short of memory, or of the graphics card.
    private const int MaxDecoders = 4;
    // How often the other computer is told how far the export is.
    private static readonly TimeSpan s_tellInterval = TimeSpan.FromMilliseconds(500);

    private readonly ILogger _logger = Log.CreateLogger<HostedExport>();
    private readonly ComputerExportServices _services;
    private readonly Func<RemotePublicKey, IReadOnlyList<RemoteContentFile>, IDisposable> _offer;
    private readonly string _folder;
    private readonly OutputProgressTracker _progress = new();
    private readonly ReactivePropertySlim<IImage?> _picture = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly string _computerName;
    private RemoteComputerExportJob? _job;
    private string _name = "";
    private RemoteComputerExport _state;
    private IDisposable? _offered;
    private long _toldAt;
    private bool _tellsLater;

    // offer lets a computer get files until the result is disposed.
    public HostedExport(
        ComputerExportServices services, Func<RemotePublicKey, IReadOnlyList<RemoteContentFile>, IDisposable> offer,
        string folder, RemotePublicKey computer, string computerName, Guid id, RemoteContent job)
    {
        _services = services;
        _offer = offer;
        _folder = folder;
        _computerName = computerName;
        Owner = computer;
        Job = job;
        _state = new RemoteComputerExport(id, RemoteComputerExportState.Waiting);
        // Here, as nobody else may subscribe at the same time.
        _progress.Progress.Subscribe(OnProgress);
    }

    // The computer that asked for it.
    public RemotePublicKey Owner { get; }

    public RemoteContent Job { get; }

    public DateTimeOffset? EndedAt { get; private set; }

    public RemoteComputerExport State { get { lock (_gate) return _state; } }

    // Completes when the export will not change any more.
    public Task Ended => _ended.Task;

    // Raised on any thread when State has changed.
    public event Action<HostedExport>? Changed;

    // Of the file.
    public string Name => _name;

    public string Title => Name;

    // Nobody here chose where it goes.
    public string? DestinationFile => null;

    public bool IsByAgent => false;

    public Guid? AgentThreadId => null;

    public string Computer => string.Format(ExportStrings.FromComputer, _computerName);

    public bool IsOfApp => true;

    public IReadOnlyReactiveProperty<IImage?> Picture => _picture;

    public IReadOnlyReactiveProperty<OutputProgress> Progress => _progress.Progress;

    // The list of the results, and the results.
    private RemoteContentFile[] LocateResults(RemoteContent list, IEnumerable<RemoteComputerExportFile> files) =>
    [
        new RemoteContentFile(list, Path.Combine(_folder, ResultsFile)),
        .. files.Select(file => new RemoteContentFile(file.Content, Path.Combine(_folder, ResultsFolder, file.Path))),
    ];

    public void Stop()
    {
        try
        {
            _stop.Cancel();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
        {
            _logger.LogWarning(ex, "A cancellation callback of an export for another computer failed.");
        }

        // One that waits for its turn ends at once.
        if (State.State == RemoteComputerExportState.Waiting) End(RemoteComputerExportState.Stopped);
    }

    void IRunningOutput.StopWithItsQueue() => StoppedWithItsQueue?.Invoke();

    internal Action? StoppedWithItsQueue { get; init; }

    // Puts the files where the project expects them. ContentsChanged when some of them have not been sent.
    public void Prepare(RemoteContentStore contents)
    {
        if (!Job.IsValid || !contents.Contains(Job)) throw Missing([Job]);
        try
        {
            using FileStream stream = File.OpenRead(contents.GetPath(Job));
            _job = JsonSerializer.Deserialize<RemoteComputerExportJob>(stream, RemoteJson.Options);
        }
        catch (JsonException ex)
        {
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, ex.Message);
        }

        if (_job is not { } job || job.Files.Any(file => !file.Content.IsValid))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The job of the export is not valid.");
        RemoteContent[] missing = [.. job.Files.Select(file => file.Content).Where(content => !contents.Contains(content)).Distinct()];
        if (missing.Length > 0) throw Missing(missing);

        _name = RemoteFilePaths.RemoveInvalidCharacters(job.FileName, "export");
        DeleteFolder();
        try
        {
            foreach (RemoteComputerExportFile file in job.Files)
            {
                string path = FindFile(file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Link(path, contents.GetPath(file.Content));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The files of an export for another computer could not be put in place.");
            End(RemoteComputerExportState.Failed, problem: Describe(ex));
        }
    }

    internal static RemoteRpcException Missing(IReadOnlyList<RemoteContent> contents) => new(
        RemoteErrorCodes.ContentsChanged, "The host does not have all the files of the export.",
        RemoteJson.ToElement(new RemoteContentsChanged([.. contents.Take(RemoteContentList.MaxCount).Select(content => content.Sha256)])));

    // The project knows its files by name, and the store by their contents. A link takes no room, and the file stays while the
    // export needs it, whatever becomes of the store.
    private static void Link(string path, string stored)
    {
        try
        {
            File.CreateHardLink(path, stored);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Not over another file, which can be a link to other contents of the store.
            File.Copy(stored, path);
        }
    }

    // The path comes from the other computer, whose system may allow names that this one does not.
    private string FindFile(string path)
    {
        string root = Path.Combine(_folder, FilesFolder);
        string[] parts = path.Split('/');
        if (Array.Exists(parts, part => part is "" or "." or ".." || part.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ComputerExportException(new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Media, [path]));
        return Path.Combine([root, .. parts]);
    }

    // Ends in any case, and does not fail.
    public async Task RunAsync()
    {
        // It was stopped while it waited.
        if (Ended.IsCompleted) return;

        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            Show(new RemoteComputerExport(State.Id, RemoteComputerExportState.Running), isNews: true);
            _progress.Start();
            End(RemoteComputerExportState.Completed, results: await ExportAsync(_job!, _stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            End(RemoteComputerExportState.Stopped);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An export for another computer failed.");
            End(RemoteComputerExportState.Failed, problem: Describe(ex));
        }
    }

    private async Task<RemoteContentFile[]> ExportAsync(RemoteComputerExportJob job, CancellationToken cancellationToken)
    {
        (Project project, Scene scene) = OpenScene(job);
        // The fonts that came with the project go before those of this computer.
        FontManager fonts = _services.Fonts.Fork();
        fonts.LoadExportFonts(project, job.Fonts is { } known ? ReadFonts(known) : null);
        ChosenEncoder encoder = await _services.ChooseEncoderAsync(job.Format, job.VideoSettings, job.AudioSettings, cancellationToken).ConfigureAwait(false);
        CheckMedia(job, scene, cancellationToken);
        FrameFitMode fit = Enum.TryParse(job.FrameFit, out FrameFitMode mode) ? mode : FrameFitMode.Letterbox;
        if (job.Format.Video is { } video)
        {
            CheckSize(scene, job.Supersampling);
            // Without it, the export would succeed with the 3D objects missing.
            await StillRenderer.ThrowIfGpuContextUnavailableAsync(scene, null, cancellationToken).ConfigureAwait(false);
            await DrawPictureAsync(scene, fonts, new PixelSize(video.Width, video.Height), fit).ConfigureAwait(false);
        }

        string folder = Path.Combine(_folder, ResultsFolder);
        Directory.CreateDirectory(folder);
        var export = new SceneExport(scene, encoder.Encoder, Path.Combine(folder, Name))
        {
            FrameRate = Rational.TryParse(job.Format.Video?.FrameRate, CultureInfo.InvariantCulture, out Rational rate) ? rate : scene.GetFrameRate(),
            SampleRate = job.Format.Audio?.SampleRate ?? scene.GetSampleRate(),
            RenderScale = Math.Max(1, job.Supersampling),
            FrameFit = fit,
            Video = encoder.Video,
            Audio = encoder.Audio,
            SizeLimit = job.SizeLimit,
            Publishing = _progress.Publish,
        };
        (IReadOnlyList<string> files, _) = await export.RunAsync(fonts, _services.Decoders, _progress, cancellationToken).ConfigureAwait(false);

        var results = new List<RemoteComputerExportFile>();
        foreach (string file in files)
        {
            RemoteContent content = await ContentHashes.ComputeAsync(file, cancellationToken).ConfigureAwait(false);
            results.Add(new RemoteComputerExportFile(Path.GetFileName(file), content));
        }

        string list = Path.Combine(_folder, ResultsFile);
        await File.WriteAllBytesAsync(
            list, JsonSerializer.SerializeToUtf8Bytes(new RemoteComputerExportResults(results), RemoteJson.Options), cancellationToken).ConfigureAwait(false);
        return LocateResults(await ContentHashes.ComputeAsync(list, cancellationToken).ConfigureAwait(false), results);
    }

    // Without what the project cannot be read with, such as an extension, the video would come out different and nobody would be told.
    private (Project, Scene) OpenScene(RemoteComputerExportJob job)
    {
        var folders = new SharedMediaFolders(
            [new(RemoteComputerExportJob.FolderName, Path.Combine(_folder, FilesFolder))], Path.Combine(_folder, "elsewhere"));
        using (SharedMediaFolders.Use(folders))
        using (DeserializationIncidents.Capture capture = DeserializationIncidents.BeginCapture())
        {
            Project project = CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(FindFile(job.Project)));
            HashSet<Guid?> unreadable = [.. job.Unreadable ?? []];
            DeserializationIncidents.DeserializationIncident[] incidents =
                [.. capture.Incidents.Where(incident => !unreadable.Contains(incident.ObjectId))];
            if (incidents.Length > 0) throw new ComputerExportException(Describe(incidents));

            // An application of its own keeps the expressions of the project from reaching the projects that are open here.
            _ = new BeutlApplication { Projects = { project } };
            return (project, project.Items.OfType<Scene>().FirstOrDefault(scene => scene.Id.Value == job.Scene)
                ?? throw new InvalidDataException("The project of the export does not have its scene."));
        }
    }

    private static RemoteComputerExportProblem Describe(DeserializationIncidents.DeserializationIncident[] incidents)
    {
        (string? Type, string? Message)[] objects =
        [
            .. incidents.Select(incident => (
                incident.TypeName ?? (incident.Fallback?.TryGetTypeName(out string? name) == true ? name : null),
                incident.Message ?? incident.Fallback?.ErrorMessage)),
        ];
        string[] unknown = [.. objects.Select(obj => obj.Type).OfType<string>().Where(type => TypeFormat.ToType(type) is null).Distinct()];
        return unknown.Length > 0
            ? new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Types, unknown)
            : new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Other,
                Message: string.Join('\n', objects.Select(obj => $"{obj.Type}: {obj.Message}").Distinct().Take(MaxMessages)));
    }

    private static ExportFonts ReadFonts(RemoteComputerExportFonts fonts) => new(
        fonts.Faces.DistinctBy(face => face.Name).ToDictionary(face => face.Name, face => new Typeface(
            new FontFamily(face.Family), Enum.TryParse(face.Style, out FontStyle style) ? style : FontStyle.Normal, (FontWeight)face.Weight)),
        new FontFamily(fonts.Default), [.. fonts.Fallback.Select(name => new FontFamily(name))], fonts.Emoji is { } emoji ? new FontFamily(emoji) : null);

    // What the other computer reads has to open here too, where the system can have other codecs.
    private void CheckMedia(RemoteComputerExportJob job, Scene scene, CancellationToken cancellationToken)
    {
        IReadOnlySet<string> sources = ExportSourceValidator.CollectRenderableSources(
            scene, ExportRange.From(scene), job.Format.Video is not null, job.Format.Audio is not null,
            Rational.TryParse(job.Format.Video?.FrameRate, CultureInfo.InvariantCulture, out Rational rate) ? rate : null);
        string root = Path.Combine(_folder, FilesFolder);
        string[] unreadable =
        [
            // A file of this computer that happens to be where the project looks is not the one that was meant.
            .. sources.Where(path => RemoteFilePaths.IsOutside(root, path)).Select(path => Path.GetFileName(path)),
            .. ExportSourceValidator.GetMissingPaths(sources).Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')),
            .. job.Files.Where(file => file.Streams is not null)
                .AsParallel().WithDegreeOfParallelism(MaxDecoders).WithCancellation(cancellationToken)
                .Where(file => Enum.TryParse(file.Streams, out MediaMode streams) && !MediaCheck.CanOpen(_services.Decoders, FindFile(file.Path), streams))
                .Select(file => file.Path),
        ];
        if (unreadable.Length > 0)
        {
            throw new ComputerExportException(new RemoteComputerExportProblem(
                RemoteComputerExportProblemKind.Media, [.. unreadable.Distinct().Take(MaxNames)]));
        }
    }

    // For the lists of exports. Nothing else draws the scene yet.
    private async Task DrawPictureAsync(Scene scene, FontManager fonts, PixelSize output, FrameFitMode fit)
    {
        try
        {
            Bitmap picture = await RenderThread.Dispatcher.InvokeAsync(() =>
            {
                using SceneRenderer renderer = ExportRendererFactory.Create(
                    scene, fonts, _services.Decoders, ExportPicture.GetScale(scene.FrameSize.Value));
                return ExportPicture.Draw(renderer, ExportPicture.GetTime(new TimeRange(scene.Start.Value, scene.Duration.Value), isPart: false), output, fit);
            }).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                using (picture) _picture.Value = picture.ToAvaWriteableBitmap();
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A picture of an export for another computer could not be drawn.");
        }
    }

    // Nothing shows it any more once the export has ended, while the rest stays for a day.
    public void ReleasePicture() => Dispatcher.UIThread.Post(() => _picture.Value = null);

    private static void CheckSize(Scene scene, int factor)
    {
        BufferDimensionBudget budget = BufferDimensionBudget.Resolve(BufferBudgetScope.Prediction);
        PixelSize size = scene.FrameSize.Value;
        if (ExportSupersampling.FitsBufferLimit(size, factor, budget)) return;

        (long width, long height) = ExportSupersampling.GetRenderSize(size, factor);
        throw new InvalidOperationException(string.Format(
            MessageStrings.SupersamplingExceedsMaxRenderSize, Math.Max(1, factor), width, height, budget.MaxDimension));
    }

    private static RemoteComputerExportProblem Describe(Exception failure) => failure switch
    {
        ComputerExportException { Problem: var problem } => problem,
        UnsupportedFileVersionException => new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Outdated),
        FFmpegLibrariesNotFoundException => new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Component, [ComputerExportServices.FFmpegId]),
        _ when OutputFailureText.IsDiskFull(failure) => new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Storage),
        _ => new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Other, Message: ExportFailures.Describe(failure) ?? failure.Message),
    };

    private void OnProgress(OutputProgress progress)
    {
        RemoteComputerExport state = State;
        if (state.State == RemoteComputerExportState.Running)
            Show(state with { Ratio = progress.Ratio, RemainingSeconds = progress.Remaining?.TotalSeconds }, isNews: false);
    }

    private void Show(RemoteComputerExport state, bool isNews)
    {
        lock (_gate)
        {
            if (EndedAt is not null) return;
            _state = state;
            if (!isNews && s_tellInterval - Stopwatch.GetElapsedTime(_toldAt) is { Ticks: > 0 } rest)
            {
                // The last figure before a pause is told as well.
                if (!_tellsLater)
                {
                    _tellsLater = true;
                    _ = TellLaterAsync(rest);
                }

                return;
            }

            _toldAt = Stopwatch.GetTimestamp();
        }

        Changed?.Invoke(this);
    }

    private async Task TellLaterAsync(TimeSpan delay)
    {
        // The caller is still in the lock, and less than a millisecond is no delay at all.
        await Task.Delay(delay).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        lock (_gate)
        {
            _tellsLater = false;
            if (EndedAt is not null) return;
            _toldAt = Stopwatch.GetTimestamp();
        }

        Changed?.Invoke(this);
    }

    private void End(RemoteComputerExportState state, RemoteContentFile[]? results = null, RemoteComputerExportProblem? problem = null)
    {
        lock (_gate)
        {
            if (EndedAt is not null) return;
            // The other computer asks for them as soon as it sees that they are there.
            if (results is not null) _offered = _offer(Owner, results);
            _state = new RemoteComputerExport(_state.Id, state, Results: results?[0].Content, Problem: problem);
            EndedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            Directory.CreateDirectory(_folder);
            var record = new Record(Owner.Value, _computerName, Job, Name, State, EndedAt!.Value);
            File.WriteAllBytes(Path.Combine(_folder, RecordFile), JsonSerializer.SerializeToUtf8Bytes(record, RemoteJson.Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not keep the export of another computer for the next start.");
        }

        // The media is of no use any more, and can take a lot of room once the store has let go of it.
        Delete(Path.Combine(_folder, FilesFolder));
        if (results is null) Delete(Path.Combine(_folder, ResultsFolder));
        _ended.TrySetResult();
        Changed?.Invoke(this);
    }

    // One that ended before Beutl was started, or null when the folder has none.
    public static HostedExport? Read(
        ComputerExportServices services, Func<RemotePublicKey, IReadOnlyList<RemoteContentFile>, IDisposable> offer, string folder)
    {
        try
        {
            string file = Path.Combine(folder, RecordFile);
            if (!File.Exists(file)
                || JsonSerializer.Deserialize<Record>(File.ReadAllBytes(file), RemoteJson.Options) is not { } record
                || !RemotePublicKey.TryParse(record.Computer, out RemotePublicKey? computer))
                return null;

            var export = new HostedExport(services, offer, folder, computer, record.ComputerName, record.State.Id, record.Job)
            {
                _name = record.FileName,
                _state = record.State,
                EndedAt = record.EndedAt,
            };
            export._ended.SetResult();
            if (record.State.Results is { } list)
            {
                var results = JsonSerializer.Deserialize<RemoteComputerExportResults>(File.ReadAllBytes(Path.Combine(folder, ResultsFile)), RemoteJson.Options);
                RemoteContentFile[] files = export.LocateResults(list, results!.Files);
                if (!files.All(result => File.Exists(result.Path))) return null;
                export._offered = offer(computer, files);
            }

            return export;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Stops it, and deletes everything of it.
    public async Task RemoveAsync()
    {
        Stop();
        await Ended.ConfigureAwait(false);
        Withdraw();
        DeleteFolder();
    }

    // The other computer cannot get the files any more. They stay for the next start.
    public void Withdraw() => _offered?.Dispose();

    public void DeleteFolder()
    {
        try
        {
            // First, so that the next start does not offer what is left of it.
            if (Directory.Exists(_folder)) File.Delete(Path.Combine(_folder, RecordFile));
            Delete(_folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the export of another computer.");
        }
    }

    private void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Someone has a file of it open. It goes with the export, or with the next start.
            _logger.LogWarning(ex, "Could not delete the files of an export for another computer.");
        }
    }

    private sealed record Record(
        string Computer, string ComputerName, RemoteContent Job, string FileName, RemoteComputerExport State, DateTimeOffset EndedAt);
}
