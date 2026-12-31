using Beutl.Editor;
using Beutl.Logging;
using Beutl.Media.Source;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ComputerExports;

// Makes exports for the linked computers. The other computer has sent everything as contents before it asks for one, or names a scene
// of this one, so an export goes on whether that computer stays or not. One runs at a time, in the order they were asked for. What came
// of it is kept for a day, also when Beutl is started again, for the computer that asked for it and no other.
internal sealed class ComputerExportHost : IAsyncDisposable
{
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private readonly ILogger _logger = Log.CreateLogger<ComputerExportHost>();
    private readonly RemoteDesktopHost _host;
    private readonly RemoteDeviceStore _store;
    private readonly RemoteContentStore _contents;
    private readonly ComputerExportServices _services;
    private readonly IHostedScenes? _scenes;
    private readonly string _directory;
    private readonly Func<RemotePublicKey, string> _nameOf;
    private readonly Action<RemotePublicKey, RemoteComputerExport> _tell;
    private readonly object _gate = new();
    // A request that is repeated, as its answer was lost, waits for the first one.
    private readonly SemaphoreSlim _starting = new(1);
    private readonly Dictionary<(string Computer, Guid Id), HostedExport> _exports = [];
    private readonly CancellationTokenSource _stop = new();
    private Task _queue = Task.CompletedTask;

    // tell brings news of an export to the computer that it is for, when that one is there. Without scenes, this computer exports only
    // what others send.
    public ComputerExportHost(
        RemoteDesktopHost host, RemoteDeviceStore store, RemoteContentStore contents, string directory, ComputerExportServices services,
        Func<RemotePublicKey, string> nameOf, Action<RemotePublicKey, RemoteComputerExport> tell, IHostedScenes? scenes = null)
    {
        _host = host;
        _store = store;
        _contents = contents;
        _directory = directory;
        _services = services;
        _scenes = scenes;
        _nameOf = nameOf;
        _tell = tell;
        ReadFolders();
        _store.Changed += OnLinksChanged;
    }

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteComputerExportMethods.Capability;
        methods.AddForComputers<RemoteComputerExportNeeds, RemoteComputerExportProblems>(capability, RemoteComputerExportMethods.Check,
            async (_, needs, cancellationToken) => new RemoteComputerExportProblems(await FindProblemsAsync(needs, cancellationToken).ConfigureAwait(false), SetsLoudness: true));
        methods.AddForComputers<RemoteComputerExportInstallParams, RemoteComputerExportInstallResult>(capability, RemoteComputerExportMethods.Install,
            (_, parameters, cancellationToken) => InstallAsync(parameters).WaitAsync(cancellationToken));
        methods.AddForComputers<RemoteComputerExportStartParams, RemoteComputerExport>(capability, RemoteComputerExportMethods.Start,
            (session, parameters, cancellationToken) => StartAsync(session.Peer, parameters.Id, parameters.Job, export => export.Prepare(_contents))
                .WaitAsync(cancellationToken));
        if (_scenes is { } scenes)
        {
            methods.AddForComputers<RemoteComputerExportSceneParams, RemoteComputerExport>(
                RemoteComputerExportMethods.SceneCapability, RemoteComputerExportMethods.StartScene,
                (session, parameters, cancellationToken) => StartAsync(session.Peer, parameters, scenes).WaitAsync(cancellationToken));
        }

        methods.AddForComputers<RemoteComputerExportParams, RemoteComputerExport>(capability, RemoteComputerExportMethods.Status,
            (session, parameters, _) => Task.FromResult(GetState(session.Peer, parameters.Id)));
        methods.AddForComputers<RemoteComputerExportParams, object?>(capability, RemoteComputerExportMethods.Remove,
            async (session, parameters, cancellationToken) =>
            {
                if (Find(session.Peer, parameters.Id) is { } export)
                    await RemoveAsync(export).WaitAsync(cancellationToken).ConfigureAwait(false);
                return null;
            });
    }

    private async Task<IReadOnlyList<RemoteComputerExportProblem>> FindProblemsAsync(RemoteComputerExportNeeds needs, CancellationToken cancellationToken)
    {
        if (needs.Scene is not { } scene || _scenes is null) return await _services.FindProblemsAsync(needs, cancellationToken).ConfigureAwait(false);

        (string Path, bool IsMedia)[] files = await _scenes.ReadAsync(
            scene, found => HostedExport.FindSources(found, OwnScene.GetRange(found, scene.Range), needs.Format)
                .Select(source => (source.Uri.LocalPath, MediaCheck.StreamsOf(source) is not null)).Distinct().ToArray(), cancellationToken).ConfigureAwait(false);
        needs = needs with { MediaTypes = [.. files.Where(file => file.IsMedia).Select(file => Path.GetExtension(file.Path)).Distinct()] };
        IReadOnlyList<RemoteComputerExportProblem> problems = await _services.FindProblemsAsync(needs, cancellationToken).ConfigureAwait(false);
        string[] missing = [.. files.Select(file => file.Path).Where(path => !File.Exists(path)).Select(path => Path.GetFileName(path))];
        return missing.Length == 0 ? problems : [.. problems, HostedExport.DescribeUnreadable(missing)];
    }

    private Task<RemoteComputerExportInstallResult> InstallAsync(RemoteComputerExportInstallParams parameters)
    {
        switch (parameters)
        {
            case { Component: { } component, Extension: null }:
                return _services.InstallComponentAsync(component);
            case { Component: null, Extension: { } package }:
                if (!package.IsValid || !_contents.Contains(package)) throw SentProject.Missing([package]);
                return _services.InstallExtensionAsync(_contents.GetPath(package));
            default:
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "Name either a component or the package of an extension.");
        }
    }

    private IDisposable Offer(RemotePublicKey computer, IReadOnlyList<RemoteContentFile> files) => _host.OfferContents(computer, files);

    private HostedExport? Find(RemotePublicKey computer, Guid id)
    {
        lock (_gate) return _exports.GetValueOrDefault((computer.Value, id));
    }

    // The exports of a computer go with its link, and a session of it can still ask for a moment. Its link ends before they
    // stop, so a state that is read before the link is looked at never says that one stopped with it.
    private RemoteComputerExport GetState(RemotePublicKey computer, Guid id)
    {
        RemoteComputerExport? state = Find(computer, id)?.State;
        if (!_store.IsLinked(computer)) throw NotLinked();
        return state ?? throw new RemoteRpcException(RemoteErrorCodes.ExportNotFound, "There is no such export.");
    }

    private static RemoteRpcException NotLinked()
        => new(RemoteErrorCodes.CapabilityNotNegotiated, "This computer is not linked any more.");

    // What earlier runs of Beutl have left: exports that had ended are still offered, and one that had not is lost.
    private void ReadFolders()
    {
        if (!Directory.Exists(_directory)) return;
        foreach (string folder in Directory.GetDirectories(_directory))
        {
            try
            {
                // One whose day is over goes at once.
                if (HostedExport.Read(_services, Offer, folder) is { } export) Add(export);
                else Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not delete an earlier export for another computer.");
            }
        }
    }

    private void Add(HostedExport export)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            _exports[(export.Owner.Value, export.State.Id)] = export;
            if (export.EndedAt is null) _queue = RunAfterAsync(_queue, export);
            else _ = ForgetAsync(export);
        }
    }

    // The scene is copied here, so edits made from now on do not reach the export, however long it waits for its turn.
    private async Task<RemoteComputerExport> StartAsync(RemotePublicKey computer, RemoteComputerExportSceneParams parameters, IHostedScenes scenes)
    {
        if (!_store.IsLinked(computer)) throw NotLinked();
        // Only the answer was lost, and the scene can be gone by now.
        if (Find(computer, parameters.Id) is { } known && known.Request == parameters.Request) return known.State;

        (SceneSnapshot.SceneCapture capture, string[] files) = await scenes.ReadAsync(parameters.Scene, scene => (
            SceneSnapshot.Capture(scene),
            HostedExport.FindSources(scene, OwnScene.GetRange(scene, parameters.Scene.Range), parameters.Format)
                .Select(source => source.Uri.LocalPath).Distinct().ToArray()), _stop.Token).ConfigureAwait(false);
        RemoteContent job = await Task.Run(() => OwnScene.Identify(parameters, capture, files)).ConfigureAwait(false);
        var settings = new HostedExportSettings(
            parameters.FileName, parameters.Format, parameters.VideoSettings, parameters.AudioSettings, parameters.FrameFit, parameters.Supersampling,
            parameters.SizeLimit, HostedExportSettings.ReadLoudness(parameters.Loudness, parameters.PeakLimit));
        return await StartAsync(computer, parameters.Id, job, export => export.Prepare(new OwnScene(settings, capture, parameters.Scene.Range)), parameters.Request)
            .ConfigureAwait(false);
    }

    // job stands for what is exported and how. request is there when the same one can come again with another job.
    private async Task<RemoteComputerExport> StartAsync(
        RemotePublicKey computer, Guid id, RemoteContent job, Action<HostedExport> prepare, Guid? request = null)
    {
        await _starting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_store.IsLinked(computer)) throw NotLinked();

            if (Find(computer, id) is { } known)
            {
                // The same one can come again before the first has begun it.
                if (request is not null && known.Request == request) return known.State;

                // Asked for again, unless the one before came to nothing or was of something else.
                if (known.Job == job
                    && known.State is { State: not (RemoteComputerExportState.Failed or RemoteComputerExportState.Stopped) } state)
                {
                    known.Request = request;
                    return state;
                }

                await RemoveAsync(known).ConfigureAwait(false);
            }

            // Of its own: what is left of an earlier export with the ID can still be on its way out.
            string folder = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
            var export = new HostedExport(_services, Offer, folder, computer, _nameOf(computer), id, job)
            {
                Request = request,
                StoppedWithItsQueue = StopAll,
            };
            // That it stops with the link is no news: the end of the link is what the other computer has to show. In this
            // order as in GetState.
            export.Changed += changed =>
            {
                RemoteComputerExport state = changed.State;
                if (_store.IsLinked(computer)) _tell(computer, state);
            };
            // Reads the drive.
            await Task.Run(() => prepare(export)).ConfigureAwait(false);
            Add(export);
            RemoteComputerExport started = export.State;
            if (_store.IsLinked(computer)) return started;

            // The link has ended meanwhile.
            _ = RemoveAsync(export);
            throw NotLinked();
        }
        finally { _starting.Release(); }
    }

    private async Task RunAfterAsync(Task previous, HostedExport export)
    {
        await Task.Yield();
        _ = ShowAsync(export);
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await export.RunAsync().ConfigureAwait(false);
        _ = ForgetAsync(export);
    }

    // One that is stopped while it waits ends before its turn.
    private async Task ShowAsync(HostedExport export)
    {
        using (_services.ShowOutput(export)) await export.Ended.ConfigureAwait(false);
        export.ReleasePicture();
    }

    // An export that has ended goes once its day is over.
    private async Task ForgetAsync(HostedExport export)
    {
        TimeSpan rest = export.EndedAt!.Value + Retention - DateTimeOffset.UtcNow;
        await Task.Delay(rest > TimeSpan.Zero ? rest : TimeSpan.Zero, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!_stop.IsCancellationRequested) await RemoveAsync(export).ConfigureAwait(false);
    }

    private async Task RemoveAsync(HostedExport export)
    {
        lock (_gate)
        {
            (string, Guid) key = (export.Owner.Value, export.State.Id);
            // Another one can have its place by now.
            if (_exports.GetValueOrDefault(key) != export) return;
            _exports.Remove(key);
        }

        await export.RemoveAsync().ConfigureAwait(false);
    }

    private HostedExport[] GetExports()
    {
        lock (_gate) return [.. _exports.Values];
    }

    private void StopAll()
    {
        foreach (HostedExport export in GetExports()) export.Stop();
    }

    // A computer that may not use this one any more gets nothing either.
    private void OnLinksChanged(object? sender, EventArgs e)
    {
        foreach (HostedExport export in GetExports())
        {
            if (!_store.IsLinked(export.Owner)) _ = RemoveAsync(export);
        }
    }

    // What has ended stays for the next start.
    public async ValueTask DisposeAsync()
    {
        Task queue;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            queue = _queue;
        }

        _store.Changed -= OnLinksChanged;
        StopAll();
        await queue.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (HostedExport export in GetExports()) export.Withdraw();
    }
}
