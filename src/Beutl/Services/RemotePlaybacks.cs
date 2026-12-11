using System.Text.Json;
using Beutl.PreviewStreaming;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;

namespace Beutl.Services;

// Finds the scenes phones play. The app's implementation looks in the projects loaded in any window.
internal interface IRemoteSceneSource
{
    // The scene of a loaded project: the one at scenePath, or the one the project opens with when it is null. Null when
    // the project is not loaded. Throws RemoteRpcException when the project has no such scene.
    Task<RemotePlaybackScene?> FindSceneAsync(string projectFile, string? scenePath, CancellationToken cancellationToken);

    // Raised when a window unloads a project, before the project is disposed.
    event Action<Project>? ProjectUnloaded;
}

// The playback methods (#5544): each session's own playhead over each project it plays, and the stream that shows it.
// A playback ends when its session ends, when the phone closes the project or its stream (preview/close ends only the
// stream), and when the project is no longer loaded.
internal sealed class RemotePlaybacks : IAsyncDisposable
{
    private readonly IRemoteSceneSource _scenes;
    private readonly RemoteProjectCatalog _catalog;
    private readonly Action<IRemoteTransport>? _acceptDataChannel;
    private readonly object _gate = new();
    private readonly Dictionary<(RemoteSession Session, string ProjectId), RemotePlayback> _playbacks = [];
    private readonly HashSet<RemoteSession> _tracked = [];
    // Counts each session's closes of a project, so a request that was still looking up the scene when the phone left
    // starts nothing.
    private readonly Dictionary<(RemoteSession Session, string ProjectId), long> _closes = [];
    private bool _disposed;

    public RemotePlaybacks(IRemoteSceneSource scenes, RemoteProjectCatalog catalog, Action<IRemoteTransport>? acceptDataChannel)
    {
        _scenes = scenes;
        _catalog = catalog;
        _acceptDataChannel = acceptDataChannel;
        _scenes.ProjectUnloaded += OnProjectUnloaded;
    }

    // The playbacks now, for tests.
    internal IReadOnlyList<RemotePlayback> Active
    {
        get { lock (_gate) return [.. _playbacks.Values]; }
    }

    public void Register(RemoteMethods methods)
    {
        const string capability = RemotePlaybackMethods.Capability;
        methods.Add<RemotePlaybackParams, RemotePlaybackState>(capability, RemotePlaybackMethods.State,
            async (session, parameters, cancellationToken) =>
                (await GetAsync(session, parameters.ProjectId, parameters.Scene, cancellationToken).ConfigureAwait(false)).State());
        methods.Add<RemotePlaybackParams, RemotePlaybackState>(capability, RemotePlaybackMethods.Play,
            async (session, parameters, cancellationToken) =>
                (await GetAsync(session, parameters.ProjectId, parameters.Scene, cancellationToken).ConfigureAwait(false)).Play());
        methods.Add<RemotePlaybackParams, RemotePlaybackState>(capability, RemotePlaybackMethods.Pause,
            async (session, parameters, cancellationToken) =>
                (await GetAsync(session, parameters.ProjectId, parameters.Scene, cancellationToken).ConfigureAwait(false)).Pause());
        methods.Add<RemotePlaybackSeekParams, RemotePlaybackState>(capability, RemotePlaybackMethods.Seek,
            async (session, parameters, cancellationToken) =>
                (await GetAsync(session, parameters.ProjectId, null, cancellationToken).ConfigureAwait(false)).Seek(parameters.Time));
        methods.Add<RemotePlaybackStepParams, RemotePlaybackState>(capability, RemotePlaybackMethods.Step,
            async (session, parameters, cancellationToken) =>
                (await GetAsync(session, parameters.ProjectId, null, cancellationToken).ConfigureAwait(false)).Step(parameters.Frames));
        methods.Add<RemotePlaybackResolutionParams, RemotePlaybackState>(capability, RemotePlaybackMethods.SetResolution,
            async (session, parameters, cancellationToken) =>
                (await GetAsync(session, parameters.ProjectId, null, cancellationToken).ConfigureAwait(false))
                    .SetResolution(parameters.Resolution));
        methods.Add<RemotePreviewOfferParams, object?>(capability, RemotePlaybackMethods.Offer,
            async (session, parameters, cancellationToken) =>
            {
                var playback = await GetAsync(session, parameters.ProjectId, null, cancellationToken).ConfigureAwait(false);
                await playback.OfferAsync(parameters, cancellationToken).ConfigureAwait(false);
                return null;
            });
        methods.Add<RemotePreviewCandidateParams, object?>(capability, RemotePlaybackMethods.Candidate,
            async (session, parameters, cancellationToken) =>
            {
                var playback = await GetAsync(session, parameters.ProjectId, null, cancellationToken).ConfigureAwait(false);
                await playback.CandidateAsync(parameters, cancellationToken).ConfigureAwait(false);
                return null;
            });
        methods.Add<RemotePreviewQualityParams, object?>(capability, RemotePlaybackMethods.SetQuality,
            async (session, parameters, cancellationToken) =>
            {
                (await GetAsync(session, parameters.ProjectId, null, cancellationToken).ConfigureAwait(false)).SetQuality(parameters.Mode);
                return null;
            });
        methods.Add<RemotePlaybackParams, object?>(capability, RemotePlaybackMethods.Close,
            async (session, parameters, _) =>
            {
                RemotePlayback? playback;
                lock (_gate) _playbacks.TryGetValue((session, parameters.ProjectId), out playback);
                if (playback is not null) await playback.CloseStreamAsync().ConfigureAwait(false);
                return null;
            });
    }

    // The path of the scene the session plays in the project, or null when it plays none.
    internal string? ScenePathOf(RemoteSession session, string projectId)
    {
        RemotePlayback? playback;
        lock (_gate) _playbacks.TryGetValue((session, projectId), out playback);
        return playback?.ScenePath;
    }

    // The phone left the project (projects/close).
    public Task CloseProjectAsync(RemoteSession session, string projectId)
    {
        RemotePlayback? playback;
        lock (_gate)
        {
            _playbacks.Remove((session, projectId), out playback);
            if (!session.IsClosed)
                _closes[(session, projectId)] = _closes.GetValueOrDefault((session, projectId)) + 1;
        }
        Track(session);
        return playback?.DisposeAsync().AsTask() ?? Task.CompletedTask;
    }

    private async Task<RemotePlayback> GetAsync(RemoteSession session, string projectId, string? scenePath,
        CancellationToken cancellationToken)
    {
        long closes;
        lock (_gate) closes = _closes.GetValueOrDefault((session, projectId));
        string file = await _catalog.FindAsync(projectId, cancellationToken).ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "The project is not in the list.");
        RemotePlayback? existing;
        lock (_gate) _playbacks.TryGetValue((session, projectId), out existing);
        // Looked up on every call, so a playback never renders a project that was unloaded meanwhile.
        RemotePlaybackScene? scene = await _scenes.FindSceneAsync(file, scenePath ?? existing?.ScenePath, cancellationToken)
            .ConfigureAwait(false);
        if (scene is null)
        {
            if (existing is not null)
            {
                lock (_gate)
                {
                    if (_playbacks.TryGetValue((session, projectId), out var current) && current == existing)
                        _playbacks.Remove((session, projectId));
                }
                await existing.DisposeAsync().ConfigureAwait(false);
            }
            throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The project is not loaded. Open it with projects/open first.");
        }
        if (existing is not null)
        {
            // The phone may have left the project, or the desktop closed it, while the scene was looked up.
            bool current;
            lock (_gate) current = _playbacks.TryGetValue((session, projectId), out var now) && now == existing;
            if (!current)
                throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The playback ended meanwhile.");
            if (existing.ScenePath != scene.Path || scenePath is not null) existing.SetScene(scene);
            return existing;
        }

        var created = new RemotePlayback(projectId, scene,
            state => Notify(session, RemotePlaybackMethods.Changed, state),
            signal => Notify(session, RemotePlaybackMethods.Signal, signal),
            _acceptDataChannel);
        RemotePlayback? kept;
        bool left = false;
        lock (_gate)
        {
            if (_disposed || session.IsClosed)
                kept = null;
            else if (_closes.GetValueOrDefault((session, projectId)) != closes)
                (kept, left) = (null, true);
            else if (!_playbacks.TryAdd((session, projectId), created))
                kept = _playbacks[(session, projectId)];
            else
                kept = created;
        }
        if (kept != created)
        {
            await created.DisposeAsync().ConfigureAwait(false);
            if (left)
                throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The phone closed the project meanwhile.");
            if (kept is null) throw new RemoteSessionClosedException("The session ended.");
            return kept;
        }
        Track(session);
        return created;
    }

    private static void Notify<T>(RemoteSession session, string method, T parameters)
    {
        if (!session.IsClosed)
            session.Notify(method, JsonSerializer.SerializeToElement(parameters, RemoteJson.Options));
    }

    private void Track(RemoteSession session)
    {
        lock (_gate)
        {
            if (!_tracked.Add(session)) return;
        }
        session.Closed += (_, _) => _ = EndSessionAsync(session);
        if (session.IsClosed) _ = EndSessionAsync(session);
    }

    private async Task EndSessionAsync(RemoteSession session)
    {
        RemotePlayback[] ended;
        lock (_gate)
        {
            ended = [.. _playbacks.Where(entry => entry.Key.Session == session).Select(entry => entry.Value)];
            foreach (var playback in ended) _playbacks.Remove((session, playback.ProjectId));
            foreach (var key in _closes.Keys.Where(key => key.Session == session).ToArray()) _closes.Remove(key);
            _tracked.Remove(session);
        }
        foreach (var playback in ended) await playback.DisposeAsync().ConfigureAwait(false);
    }

    // The desktop closed the project, so the scene its playbacks render is going away.
    private void OnProjectUnloaded(Project project)
    {
        var scenes = project.Items.OfType<Scene>().ToHashSet();
        RemotePlayback[] ended;
        lock (_gate)
        {
            var keys = _playbacks.Where(entry => scenes.Contains(entry.Value.Scene)).Select(entry => entry.Key).ToArray();
            ended = [.. keys.Select(key => _playbacks[key])];
            foreach (var key in keys) _playbacks.Remove(key);
        }
        foreach (var playback in ended) _ = playback.EndAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _scenes.ProjectUnloaded -= OnProjectUnloaded;
        RemotePlayback[] all;
        lock (_gate)
        {
            _disposed = true;
            all = [.. _playbacks.Values];
            _playbacks.Clear();
        }
        foreach (var playback in all) await playback.DisposeAsync().ConfigureAwait(false);
    }
}
