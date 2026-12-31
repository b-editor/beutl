using System.Text.Json;
using Beutl.AgentToolkit.Rendering;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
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

// An export that this computer makes for another one, in a folder of its own: the files that were sent for it, and what came of it. The
// folder outlives this process once the export has ended.
internal sealed class HostedExport : IRunningOutput
{
    private const string FilesFolder = "files";
    private const string ResultsFolder = "results";
    private const string ResultsFile = "results.json";
    private const string RecordFile = "export.json";
    // Keeps a problem below the size that a message can have.
    private const int MaxNames = 100;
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
    private HostedExportSource? _source;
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

    // The last one that asked for it, of those that have an ID.
    public Guid? Request { get; set; }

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

    // For a project that was sent. ContentsChanged when some of its files are not here.
    public void Prepare(RemoteContentStore contents)
    {
        var project = SentProject.Read(contents, Job, Path.Combine(_folder, FilesFolder));
        Prepare(project);
        try
        {
            project.Place(contents);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The files of an export for another computer could not be put in place.");
            End(RemoteComputerExportState.Failed, problem: Describe(ex));
        }
    }

    public void Prepare(HostedExportSource source)
    {
        _source = source;
        _name = RemoteFilePaths.RemoveInvalidCharacters(source.Settings.FileName, "export");
        DeleteFolder();
    }

    // Ends in any case, and does not fail.
    public async Task RunAsync()
    {
        HostedExportSource source = _source!;
        // The export stays for a day, and what it is made from can be large.
        _source = null;
        // It was stopped while it waited.
        if (Ended.IsCompleted) return;

        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            Show(new RemoteComputerExport(State.Id, RemoteComputerExportState.Running), isNews: true);
            _progress.Start();
            End(RemoteComputerExportState.Completed, results: await ExportAsync(source, _stop.Token).ConfigureAwait(false));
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

    private async Task<RemoteContentFile[]> ExportAsync(HostedExportSource source, CancellationToken cancellationToken)
    {
        HostedExportSettings settings = source.Settings;
        (Scene scene, FontManager fonts) = source.Open(_services.Fonts);
        ChosenEncoder encoder = await _services.ChooseEncoderAsync(settings.Format, settings.Video, settings.Audio, cancellationToken).ConfigureAwait(false);
        CheckMedia(source, scene, cancellationToken);
        FrameFitMode fit = Enum.TryParse(settings.FrameFit, out FrameFitMode mode) ? mode : FrameFitMode.Letterbox;
        if (settings.Format.Video is { } video)
        {
            CheckSize(scene, settings.Supersampling);
            // Without it, the export would succeed with the 3D objects missing.
            await StillRenderer.ThrowIfGpuContextUnavailableAsync(scene, null, cancellationToken).ConfigureAwait(false);
            await DrawPictureAsync(scene, fonts, new PixelSize(video.Width, video.Height), fit).ConfigureAwait(false);
        }

        string folder = Path.Combine(_folder, ResultsFolder);
        Directory.CreateDirectory(folder);
        var export = new SceneExport(scene, encoder.Encoder, Path.Combine(folder, Name))
        {
            FrameRate = GetRate(settings.Format) ?? scene.GetFrameRate(),
            SampleRate = settings.Format.Audio?.SampleRate ?? scene.GetSampleRate(),
            RenderScale = Math.Max(1, settings.Supersampling),
            FrameFit = fit,
            Video = encoder.Video,
            Audio = encoder.Audio,
            SizeLimit = settings.SizeLimit,
            Loudness = settings.Loudness,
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
            list, JsonSerializer.SerializeToUtf8Bytes(new RemoteComputerExportResults(results, export.WrittenLoudness), RemoteJson.Options), cancellationToken).ConfigureAwait(false);
        return LocateResults(await ContentHashes.ComputeAsync(list, cancellationToken).ConfigureAwait(false), results);
    }

    private static Rational? GetRate(RemoteComputerExportFormat format)
        => Rational.TryParse(format.Video?.FrameRate, CultureInfo.InvariantCulture, out Rational rate) ? rate : null;

    // What an export of a part of a scene reads from files. On the thread that owns the scene.
    public static IEnumerable<IFileSource> FindSources(Scene scene, TimeRange range, RemoteComputerExportFormat format)
        => ExportSourceValidator.EnumerateFileSources(
            scene, ExportRange.From(scene, range), format.Video is not null, format.Audio is not null, GetRate(format));

    public static RemoteComputerExportProblem DescribeUnreadable(IEnumerable<string> names)
        => new(RemoteComputerExportProblemKind.Media, [.. names.Distinct().Take(MaxNames)]);

    private void CheckMedia(HostedExportSource source, Scene scene, CancellationToken cancellationToken)
    {
        HostedExportFile[] files =
        [
            .. FindSources(scene, new TimeRange(scene.Start.Value, scene.Duration.Value), source.Settings.Format)
                .Select(file => new HostedExportFile(file.Uri.LocalPath, file switch
                {
                    VideoSource => MediaMode.Video,
                    SoundSource => MediaMode.Audio,
                    _ => null,
                })).Distinct(),
        ];
        string[] unreadable = [.. source.FindUnreadable(files, _services.Decoders, cancellationToken)];
        if (unreadable.Length > 0) throw new ComputerExportException(DescribeUnreadable(unreadable));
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
                using (picture) _picture.Value = picture.ToAvaBitmap();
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
            var record = new Record(Owner.Value, _computerName, Job, Name, State, EndedAt!.Value, Request);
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
                Request = record.Request,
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
        string Computer, string ComputerName, RemoteContent Job, string FileName, RemoteComputerExport State, DateTimeOffset EndedAt, Guid? Request = null);
}
