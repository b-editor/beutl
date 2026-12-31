using System.Text.Json;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ComputerExports;

// What an export on another computer comes to, as far as that can be told before it starts. HasFiles tells whether the scene uses
// any files, which that computer may all have, and Speed is in bytes a second.
internal sealed record SentExportForecast(
    IReadOnlyList<RemoteComputerExportProblem> Problems, bool HasFiles, long ToSend, long FreeSpace, double? Speed)
{
    // An earlier version of Beutl leaves the sound as it is mixed.
    public bool SetsLoudness { get; init; }
}

// The exports that other computers make for this one, and what those computers say before one. An export goes on until it has come
// back or the user stops it, also when Beutl is started again meanwhile.
internal sealed class SentExports : IAsyncDisposable
{
    internal const string RecordFile = "export.json";
    // How long the other computer keeps what it has made.
    internal static readonly TimeSpan Retention = ComputerExportHost.Retention;
    // How long a result waits for the queue that asked for it to be opened.
    private static readonly TimeSpan s_resultRetention = TimeSpan.FromDays(30);
    // Smaller ones say little about the speed.
    private const long LeastBytes = 5_000_000;
    // What comes through of the speed that a network names.
    private const double NetworkShare = 0.6;

    private readonly ILogger _logger = Log.CreateLogger<SentExports>();
    private readonly RemoteDesktopHost _host;
    private readonly RemoteDeviceStore _store;
    private readonly INotificationService _notifications;
    private readonly string _directory;
    private readonly object _gate = new();
    // By the outputs that they are for: the last one of each, whether it goes on or has ended.
    private readonly Dictionary<Guid, SentExport> _exports = [];
    private readonly Dictionary<RemotePublicKey, double> _speeds = [];
    private readonly HashSet<Task> _running = [];
    private readonly CancellationTokenSource _closing = new();

    public SentExports(
        RemoteDesktopHost host, RemoteDeviceStore store, string directory, ContentHashes hashes, ComputerExportServices services,
        INotificationService notifications)
    {
        _host = host;
        _store = store;
        _directory = directory;
        _notifications = notifications;
        Hashes = hashes;
        Services = services;
        Connections = new ComputerConnections(
            host, [RemoteContentMethods.Capability, RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.SceneCapability], Hear);
        ReadFolders();
    }

    public ComputerExportServices Services { get; }

    public ContentHashes Hashes { get; }

    public ComputerConnections Connections { get; }

    private void Hear(RemotePublicKey computer, string method, JsonElement? parameters)
    {
        if (method != RemoteComputerExportMethods.Changed || RemoteJson.FromElement<RemoteComputerExport>(parameters) is not { } news) return;

        SentExport? export;
        lock (_gate) export = _exports.Values.FirstOrDefault(export => export.Info.Id == news.Id && export.Key.Equals(computer));
        export?.Hear(news);
    }

    // Canceled when Beutl closes.
    public CancellationToken Closing => _closing.Token;

    // The export for an output that goes on, or that has ended and whose queue does not know it yet. Null when there is none.
    public SentExport? Find(Guid output)
    {
        lock (_gate) return FindCore(output);
    }

    private SentExport? FindCore(Guid output)
        => _exports.GetValueOrDefault(output) is { IsTold: false, WasStopped: false } export ? export : null;

    // Whether there is such an export for any output of the scene.
    public bool HasExportOf(Guid scene)
    {
        lock (_gate) return _exports.Values.Any(export => export is { IsTold: false, WasStopped: false } && export.Info.Scene == scene);
    }

    // What came of the export of an output, for its queue, which keeps it from now on. Null while it goes on, and once it was told.
    public OutputResult? TakeResult(Guid output)
    {
        SentExport export;
        lock (_gate)
        {
            if (FindCore(output) is not { Info.Result: not null } ended) return null;

            export = ended;
            export.IsTold = true;
        }

        export.DeleteFolder();
        return OutputResult.FromJson(export.Info.Result);
    }

    // What earlier runs of Beutl have left. Without a record, an export had not been sent.
    private void ReadFolders()
    {
        if (!Directory.Exists(_directory)) return;
        foreach (string folder in Directory.GetDirectories(_directory))
        {
            try
            {
                string file = Path.Combine(folder, RecordFile);
                SentExport.Record? record = File.Exists(file)
                    ? JsonSerializer.Deserialize<SentExport.Record>(File.ReadAllBytes(file), RemoteJson.Options)
                    : null;
                if (record is null || !RemotePublicKey.TryParse(record.Computer, out RemotePublicKey? computer)
                    || (OutputResult.FromJson(record.Result) is { } result && result.At + s_resultRetention < DateTimeOffset.Now))
                {
                    Directory.Delete(folder, recursive: true);
                    continue;
                }

                var export = new SentExport(this, folder, record, computer, request: null);
                if (record.IsStopped)
                {
                    Track(export.RemoveAsync());
                    continue;
                }

                _exports[record.Output] = export;
                if (record.Result is null) Track(RunAsync(export));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(ex, "Could not read an export on another computer.");
            }
        }
    }

    public SentExport Start(SentExportRequest request)
    {
        SentExport export;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing.IsCancellationRequested, this);
            if (FindCore(request.Output) is { } running) return running;

            // The other computer still has what it made for an export that failed on the way back, and gives it at once when the
            // same is asked for under the same ID.
            Guid id = _exports.GetValueOrDefault(request.Output) is { WasStopped: false } last ? last.Info.Id : Guid.NewGuid();
            var record = new SentExport.Record(
                id, request.Output, request.SceneId, request.Computer.Key.Value, request.Computer.Name, request.Destination, DateTimeOffset.Now,
                IsSceneThere: request.Source is SceneThere, IsByAgent: request.IsByAgent,
                KeepsExistingFiles: request.KeepsExistingFiles, Chapters: request.Chapters);
            export = new SentExport(this, Path.Combine(_directory, id.ToString("N")), record, request.Computer.Key, request);
            _exports[request.Output] = export;
        }

        Track(RunAsync(export));
        return export;
    }

    private async Task RunAsync(SentExport export)
    {
        // Whoever asked for it goes on at once.
        await Task.Yield();
        using (Services.ShowOutput(export)) await export.RunAsync().ConfigureAwait(false);
        if (_closing.IsCancellationRequested) return;

        if (export.Info.IsStopped)
        {
            lock (_gate)
            {
                if (_exports.GetValueOrDefault(export.Info.Output) == export) _exports.Remove(export.Info.Output);
            }

            await export.RemoveAsync().ConfigureAwait(false);
        }
        else if (OutputResult.FromJson(export.Info.Result) is { } result)
        {
            if (export.LacksChapters) _notifications.ShowWarning(ExportStrings.Title, ExportStrings.Chapters_NotAdded);
            if (result.File is { } file) ExportNotices.ShowCompleted(_notifications, file);
            else _notifications.ShowError(ExportStrings.FailedTitle, result.Error ?? ExportStrings.Failed);
            if (!export.IsByAgent)
            {
                if (!export.HasQueue) Services.TellEnded?.Invoke(result, Path.GetFileName(result.File ?? export.Info.Destination));
                return;
            }

            // An agent has it from the export itself, or is gone. Nobody asks for this output again.
            TakeResult(export.Info.Output);
            lock (_gate) _exports.Remove(export.Info.Output);
        }
    }

    private void Track(Task task)
    {
        lock (_running) _running.Add(task);
        _ = task.ContinueWith(ended =>
        {
            lock (_running) _running.Remove(ended);
            if (ended.Exception is { } exception) _logger.LogError(exception, "An export on another computer ended unexpectedly.");
        }, TaskScheduler.Default);
    }

    // ---- before an export

    // Asks the other computer. Throws a RemoteComputerException when that is not possible.
    public async Task<SentExportForecast> ForecastAsync(
        RemotePublicKey computer, ComputerExportPackage package, RemoteComputerExportFormat format, CancellationToken cancellationToken)
    {
        (RemoteContent[] known, long unknown) = await Task.Run(() => FindContents(package.Files), cancellationToken).ConfigureAwait(false);
        string[] media = [.. package.Files.Where(file => file.Streams is not null).Select(file => Path.GetExtension(file.Path)).Distinct()];
        SentExportForecast forecast = await ForecastAsync(
            computer, RemoteComputerExportMethods.Capability, new RemoteComputerExportNeeds(package.MinAppVersion, package.Types, media, format), known, cancellationToken)
            .ConfigureAwait(false);
        return forecast with { HasFiles = package.Files.Count > 0, ToSend = unknown + forecast.ToSend };
    }

    // The same for a scene that the other computer has itself.
    public Task<SentExportForecast> ForecastAsync(
        RemotePublicKey computer, RemoteComputerExportScene scene, RemoteComputerExportFormat format, CancellationToken cancellationToken)
        => ForecastAsync(computer, RemoteComputerExportMethods.SceneCapability, new RemoteComputerExportNeeds(FileFormat.Floor, [], [], format, scene), [], cancellationToken);

    private async Task<SentExportForecast> ForecastAsync(
        RemotePublicKey computer, string capability, RemoteComputerExportNeeds needs, IReadOnlyList<RemoteContent> known, CancellationToken cancellationToken)
    {
        using ComputerConnections.Lease lease = await Connections.OpenAsync(computer, cancellationToken).ConfigureAwait(false);
        RemoteComputerConnection connection = lease.Connection;
        RemoteComputerExportProblems problems = await connection.RequestAsync<RemoteComputerExportNeeds, RemoteComputerExportProblems>(
            capability, RemoteComputerExportMethods.Check, needs, cancellationToken).ConfigureAwait(false);
        RemoteContentNeeds missing = await connection.CheckAsync(known, cancellationToken).ConfigureAwait(false);
        long? network = await connection.ReachAsync(cancellationToken).ConfigureAwait(false);
        double? speed;
        lock (_speeds) speed = _speeds.TryGetValue(computer, out double measured) ? measured : network / 8d * NetworkShare;
        return new SentExportForecast(problems.Problems, HasFiles: false, missing.Missing.Sum(content => content ?? 0), missing.FreeSpace, speed) { SetsLoudness = problems.SetsLoudness };
    }

    // Has the other computer install the extension of a package, which it gets from here, or FFmpeg when there is none. Throws a
    // RemoteComputerException when it cannot be asked.
    public async Task<RemoteComputerExportInstallResult> InstallAsync(RemotePublicKey computer, string? package, CancellationToken cancellationToken)
    {
        using ComputerConnections.Lease lease = await Connections.OpenAsync(computer, cancellationToken).ConfigureAwait(false);
        RemoteContent? content = null;
        if (package is not null)
        {
            content = await Hashes.GetAsync(package, cancellationToken).ConfigureAwait(false);
            await lease.Connection.SendAsync([new RemoteContentFile(content, package)], cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return await lease.Connection.RequestAsync<RemoteComputerExportInstallParams, RemoteComputerExportInstallResult>(
            RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Install,
            new RemoteComputerExportInstallParams(package is null ? ComputerExportServices.FFmpegId : null, content), cancellationToken).ConfigureAwait(false);
    }

    // The contents that have been read before, and the size of the other files. Reading those takes as long as sending them.
    private (RemoteContent[] Known, long Unknown) FindContents(IEnumerable<PackedFile> files)
    {
        var known = new HashSet<RemoteContent>();
        long unknown = 0;
        foreach (string file in files.Select(file => file.Source).Distinct(StringComparer.Ordinal))
        {
            if (Hashes.Find(file) is { } content) known.Add(content);
            else if (new FileInfo(file) is { Exists: true } info) unknown += info.Length;
        }

        return ([.. known], unknown);
    }

    // From the threads that send and receive.
    public void LearnSpeed(RemotePublicKey computer, long bytes, TimeSpan time)
    {
        if (bytes < LeastBytes || time <= TimeSpan.Zero) return;
        lock (_speeds) _speeds[computer] = bytes / time.TotalSeconds;
    }

    // Completes when the other computer is there, or when there is no link with it any more.
    public async Task WaitUntilOnlineAsync(RemotePublicKey computer, CancellationToken cancellationToken)
    {
        var known = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler check = (_, _) =>
        {
            if (!_store.IsLinked(computer) || _host.OnlinePeers.Any(peer => peer.Key == computer.Value)) known.TrySetResult();
        };
        _host.PeersChanged += check;
        _store.Changed += check;
        try
        {
            check(this, EventArgs.Empty);
            await known.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _host.PeersChanged -= check;
            _store.Changed -= check;
        }
    }

    // The other computers go on, and so does the next start.
    public async ValueTask DisposeAsync()
    {
        if (_closing.IsCancellationRequested) return;

        await _closing.CancelAsync().ConfigureAwait(false);
        Task[] running;
        lock (_running) running = [.. _running];
        await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Connections.DisposeAsync().ConfigureAwait(false);
    }
}
