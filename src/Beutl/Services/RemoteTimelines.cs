using System.Text.Json;
using Avalonia.Threading;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The timeline overview of the phone's preview screen (#5550): each session's view of one scene of each project it
// subscribed to, sent again when it changes. A subscription ends when the phone unsubscribes or closes the project,
// when its session ends, and when the project is no longer loaded.
internal sealed class RemoteTimelines : IAsyncDisposable
{
    private readonly IRemoteSceneSource _scenes;
    private readonly RemoteProjectCatalog _catalog;
    // The scene a session plays in a project, which the timeline shows unless the phone names another.
    private readonly Func<RemoteSession, string, string?> _playedScene;
    private readonly TimeSpan _settle;
    private readonly object _gate = new();
    private readonly Dictionary<(RemoteSession Session, string ProjectId), RemoteTimelineWatch> _watches = [];
    private readonly HashSet<RemoteSession> _tracked = [];
    // Counts each session's closes of a project, so a subscription that was still looking up the scene when the phone
    // left starts nothing.
    private readonly Dictionary<(RemoteSession Session, string ProjectId), long> _closes = [];
    private bool _disposed;

    public RemoteTimelines(IRemoteSceneSource scenes, RemoteProjectCatalog catalog, Func<RemoteSession, string, string?> playedScene,
        TimeSpan? settle = null)
    {
        _scenes = scenes;
        _catalog = catalog;
        _playedScene = playedScene;
        _settle = settle ?? TimeSpan.FromMilliseconds(250);
        _scenes.ProjectUnloaded += OnProjectUnloaded;
    }

    // The subscriptions now, for tests.
    internal IReadOnlyList<RemoteTimelineWatch> Active
    {
        get { lock (_gate) return [.. _watches.Values]; }
    }

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteTimelineMethods.Capability;
        methods.Add<RemoteTimelineParams, RemoteTimelineOverview>(capability, RemoteTimelineMethods.Subscribe, SubscribeAsync);
        methods.Add<RemoteTimelineParams, object?>(capability, RemoteTimelineMethods.Unsubscribe,
            async (session, parameters, _) =>
            {
                await EndAsync(session, parameters.ProjectId, closed: false).ConfigureAwait(false);
                return null;
            });
    }

    // The phone left the project (projects/close).
    public Task CloseProjectAsync(RemoteSession session, string projectId) => EndAsync(session, projectId, closed: true);

    private async Task EndAsync(RemoteSession session, string projectId, bool closed)
    {
        RemoteTimelineWatch? watch;
        lock (_gate)
        {
            _watches.Remove((session, projectId), out watch);
            if (!session.IsClosed)
                _closes[(session, projectId)] = _closes.GetValueOrDefault((session, projectId)) + 1;
        }
        Track(session);
        if (watch is not null) await watch.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<RemoteTimelineOverview> SubscribeAsync(RemoteSession session, RemoteTimelineParams parameters,
        CancellationToken cancellationToken)
    {
        string projectId = parameters.ProjectId;
        long closes;
        lock (_gate) closes = _closes.GetValueOrDefault((session, projectId));
        string file = await _catalog.FindAsync(projectId, cancellationToken).ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "The project is not in the list.");
        RemoteTimelineWatch? existing;
        lock (_gate) _watches.TryGetValue((session, projectId), out existing);
        string? scenePath = parameters.Scene ?? _playedScene(session, projectId);
        var found = await _scenes.FindSceneAsync(file, scenePath, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            await EndAsync(session, projectId, closed: false).ConfigureAwait(false);
            throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The project is not loaded. Open it with projects/open first.");
        }

        if (existing is null || !ReferenceEquals(existing.Scene, found.Scene))
        {
            var created = new RemoteTimelineWatch(projectId, found.Scene, found.Path, _settle,
                overview => Notify(session, overview));
            await created.StartAsync().ConfigureAwait(false);
            RemoteTimelineWatch? replaced = null;
            bool kept;
            lock (_gate)
            {
                kept = !_disposed && !session.IsClosed && _closes.GetValueOrDefault((session, projectId)) == closes;
                if (kept)
                {
                    _watches.Remove((session, projectId), out replaced);
                    _watches[(session, projectId)] = created;
                }
            }
            if (replaced is not null) await replaced.DisposeAsync().ConfigureAwait(false);
            if (!kept)
            {
                await created.DisposeAsync().ConfigureAwait(false);
                if (session.IsClosed || _disposed) throw new RemoteSessionClosedException("The session ended.");
                throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The phone closed the project meanwhile.");
            }
            Track(session);
            try
            {
                return await created.CurrentAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The first overview failed (the phone cancelled, say): drop this watch unless another request has
                // already replaced it, so no watch stays attached that never sends.
                bool removed;
                lock (_gate)
                {
                    removed = _watches.TryGetValue((session, projectId), out var current) && ReferenceEquals(current, created);
                    if (removed) _watches.Remove((session, projectId));
                }
                if (removed) await created.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        return await existing.CurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Notify(RemoteSession session, RemoteTimelineOverview overview)
    {
        if (!session.IsClosed)
            session.Notify(RemoteTimelineMethods.Changed, JsonSerializer.SerializeToElement(overview, RemoteJson.Options));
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
        RemoteTimelineWatch[] ended;
        lock (_gate)
        {
            var keys = _watches.Keys.Where(key => key.Session == session).ToArray();
            ended = [.. keys.Select(key => _watches[key])];
            foreach (var key in keys) _watches.Remove(key);
            foreach (var key in _closes.Keys.Where(key => key.Session == session).ToArray()) _closes.Remove(key);
            _tracked.Remove(session);
        }
        foreach (var watch in ended) await watch.DisposeAsync().ConfigureAwait(false);
    }

    // The desktop closed the project, so the scenes the phones watch are going away.
    private void OnProjectUnloaded(Project project)
    {
        var scenes = project.Items.OfType<Scene>().ToHashSet();
        RemoteTimelineWatch[] ended;
        lock (_gate)
        {
            var keys = _watches.Where(entry => scenes.Contains(entry.Value.Scene)).Select(entry => entry.Key).ToArray();
            ended = [.. keys.Select(key => _watches[key])];
            foreach (var key in keys) _watches.Remove(key);
        }
        foreach (var watch in ended) _ = watch.DisposeAsync().AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        _scenes.ProjectUnloaded -= OnProjectUnloaded;
        RemoteTimelineWatch[] all;
        lock (_gate)
        {
            _disposed = true;
            all = [.. _watches.Values];
            _watches.Clear();
        }
        foreach (var watch in all) await watch.DisposeAsync().ConfigureAwait(false);
    }
}

// One phone's view of a scene's timeline. An edit only marks it out of date: the overview is read again at most once
// per settle time while edits go on, and sent only when it differs from what the phone has. Reading it takes the
// scene's elements once, on the UI thread; sorting and sizing them happens off it.
internal sealed class RemoteTimelineWatch : IAsyncDisposable
{
    // The longest element name sent.
    internal const int MaxNameLength = 200;

    // The largest overview, with room for the JSON-RPC message around it.
    internal const int MaxOverviewBytes = RemoteProtocol.MaxMessageBytes - 4 * 1024;

    private static readonly ILogger s_logger = Log.CreateLogger<RemoteTimelineWatch>();
    private readonly TimeSpan _settle;
    private readonly Action<RemoteTimelineOverview> _changed;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _build = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private bool _attached;
    private bool _started;
    private bool _queued;
    private bool _disposed;
    // Counts the edits, so one made while the first overview was read is not lost.
    private long _changes;
    private byte[] _sent = [];
    private int _builds;

    internal RemoteTimelineWatch(string projectId, Scene scene, string scenePath, TimeSpan settle,
        Action<RemoteTimelineOverview> changed)
    {
        ProjectId = projectId;
        Scene = scene;
        ScenePath = scenePath;
        _settle = settle;
        _changed = changed;
    }

    internal string ProjectId { get; }

    internal Scene Scene { get; }

    internal string ScenePath { get; }

    // How many times the overview was read, for tests.
    internal int Builds => Volatile.Read(ref _builds);

    internal Task StartAsync() => OnUIThreadAsync(Attach);

    // The overview now, which later notifications are compared with.
    internal async Task<RemoteTimelineOverview> CurrentAsync(CancellationToken cancellationToken)
    {
        await _build.WaitAsync(cancellationToken).ConfigureAwait(false);
        RemoteTimelineOverview overview;
        bool refresh;
        try
        {
            long changes;
            lock (_gate) changes = _changes;
            (overview, byte[] bytes) = await BuildAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _sent = bytes;
                _started = true;
                refresh = _changes != changes && !_queued && !_disposed;
                _queued |= refresh;
            }
        }
        finally { _build.Release(); }
        if (refresh) _ = FlushAsync();
        return overview;
    }

    private void Attach()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _attached = true;
        }
        Scene.Edited += OnSceneEdited;
        Scene.Start.ValueChanged += OnSceneTimeChanged;
        Scene.Duration.ValueChanged += OnSceneTimeChanged;
        Scene.FrameRate.ValueChanged += OnFrameRateChanged;
        // Names and colors are the editor's alone, so changing them raises no Edited.
        Scene.Children.Attached += OnElementAttached;
        Scene.Children.Detached += OnElementDetached;
        foreach (Element element in Scene.Children) Watch(element);
        Scene.Layers.Attached += OnLayerAttached;
        Scene.Layers.Detached += OnLayerDetached;
        foreach (TimelineLayer layer in Scene.Layers) layer.Name.ValueChanged += OnNameChanged;
    }

    private void Detach()
    {
        lock (_gate)
        {
            if (!_attached) return;
            _attached = false;
        }
        Scene.Edited -= OnSceneEdited;
        Scene.Start.ValueChanged -= OnSceneTimeChanged;
        Scene.Duration.ValueChanged -= OnSceneTimeChanged;
        Scene.FrameRate.ValueChanged -= OnFrameRateChanged;
        Scene.Children.Attached -= OnElementAttached;
        Scene.Children.Detached -= OnElementDetached;
        foreach (Element element in Scene.Children) Unwatch(element);
        Scene.Layers.Attached -= OnLayerAttached;
        Scene.Layers.Detached -= OnLayerDetached;
        foreach (TimelineLayer layer in Scene.Layers) layer.Name.ValueChanged -= OnNameChanged;
    }

    private void Watch(Element element)
    {
        element.Name.ValueChanged += OnNameChanged;
        element.AccentColor.ValueChanged += OnColorChanged;
    }

    private void Unwatch(Element element)
    {
        element.Name.ValueChanged -= OnNameChanged;
        element.AccentColor.ValueChanged -= OnColorChanged;
    }

    private void OnElementAttached(Element element)
    {
        Watch(element);
        Signal();
    }

    private void OnElementDetached(Element element)
    {
        Unwatch(element);
        Signal();
    }

    private void OnLayerAttached(TimelineLayer layer)
    {
        layer.Name.ValueChanged += OnNameChanged;
        Signal();
    }

    private void OnLayerDetached(TimelineLayer layer)
    {
        layer.Name.ValueChanged -= OnNameChanged;
        Signal();
    }

    private void OnSceneEdited(object? sender, EventArgs e) => Signal();

    private void OnSceneTimeChanged(object? sender, PropertyValueChangedEventArgs<MediaTime> e) => Signal();

    private void OnFrameRateChanged(object? sender, PropertyValueChangedEventArgs<Rational> e) => Signal();

    private void OnNameChanged(object? sender, PropertyValueChangedEventArgs<string> e) => Signal();

    private void OnColorChanged(object? sender, PropertyValueChangedEventArgs<Color> e) => Signal();

    // Marks the overview out of date. The first edit after a quiet spell starts the settle time; the ones after it
    // ride along, so a steady stream of edits, such as a drag or an agent's turn, still sends once per settle time.
    private void Signal()
    {
        lock (_gate)
        {
            _changes++;
            if (_disposed || !_started || _queued) return;
            _queued = true;
        }
        _ = FlushAsync();
    }

    private async Task FlushAsync()
    {
        CancellationToken token = _stop.Token;
        try
        {
            await Task.Delay(_settle, token).ConfigureAwait(false);
            await _build.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_gate) _queued = false;
                var (overview, bytes) = await BuildAsync(token).ConfigureAwait(false);
                bool changed;
                lock (_gate)
                {
                    changed = !_disposed && !bytes.AsSpan().SequenceEqual(_sent);
                    if (changed) _sent = bytes;
                }
                if (changed) _changed(overview);
            }
            finally { _build.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not send a phone the timeline of a scene.");
        }
    }

    private async Task<(RemoteTimelineOverview Overview, byte[] Bytes)> BuildAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _builds);
        RemoteTimelineSnapshot snapshot = await OnUIThreadAsync(() => RemoteTimelineSnapshot.Take(Scene, ScenePath)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() => Compose(ProjectId, snapshot, MaxOverviewBytes), cancellationToken).ConfigureAwait(false);
    }

    // The overview of a scene, its elements by start time until the next would not fit in budget bytes.
    internal static (RemoteTimelineOverview Overview, byte[] Bytes) Compose(string projectId, RemoteTimelineSnapshot scene, int budget)
    {
        RemoteTimelineElementSnapshot[] order = [.. scene.Elements];
        Array.Sort(order, static (a, b) =>
        {
            int start = a.Start.CompareTo(b.Start);
            return start != 0 ? start : a.Track.CompareTo(b.Track);
        });

        Rational rate = scene.FrameRate;
        var header = new RemoteTimelineOverview(projectId, scene.Path, scene.Duration.ToSeconds(),
            $"{rate.Numerator}/{rate.Denominator}", [], order.Length, IsTruncated: true);
        int used = Size(header);
        var tracks = new SortedDictionary<int, List<RemoteTimelineElement>>();
        bool truncated = false;
        foreach (RemoteTimelineElementSnapshot element in order)
        {
            var item = new RemoteTimelineElement(element.Id.ToString(), element.Name, (element.Start - scene.Start).ToSeconds(),
                element.Length.ToSeconds(), element.Kind, $"#{element.Color.R:X2}{element.Color.G:X2}{element.Color.B:X2}", element.IsEnabled);
            // Each member is followed by a comma, at most.
            int size = Size(item) + 1;
            bool newTrack = !tracks.TryGetValue(element.Track, out var elements);
            if (newTrack)
                size += Size(new RemoteTimelineTrack(element.Track, scene.LayerName(element.Track), [])) + 1;
            if (used + size > budget)
            {
                truncated = true;
                break;
            }
            used += size;
            if (newTrack) tracks[element.Track] = elements = [];
            elements!.Add(item);
        }

        var overview = header with
        {
            Tracks = [.. tracks.Select(pair => new RemoteTimelineTrack(pair.Key, scene.LayerName(pair.Key), pair.Value))],
            IsTruncated = truncated,
        };
        return (overview, JsonSerializer.SerializeToUtf8Bytes(overview, RemoteJson.Options));
    }

    private static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, RemoteJson.Options).Length;

    internal static RemoteTimelineElementKind KindOf(Element element)
    {
        // The first object that draws or plays something says what the element is.
        foreach (Beutl.Engine.EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceVideo: return RemoteTimelineElementKind.Video;
                case SourceImage: return RemoteTimelineElementKind.Image;
                case TextBlock: return RemoteTimelineElementKind.Text;
                case Shape: return RemoteTimelineElementKind.Shape;
                case DrawableGroup: return RemoteTimelineElementKind.Group;
                case SceneDrawable: return RemoteTimelineElementKind.Scene;
                case Sound: return RemoteTimelineElementKind.Audio;
                case Drawable: return RemoteTimelineElementKind.Other;
            }
        }
        return RemoteTimelineElementKind.Other;
    }

    private static Task OnUIThreadAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private static Task<T> OnUIThreadAsync<T>(Func<T> read)
        => Dispatcher.UIThread.CheckAccess() ? Task.FromResult(read()) : Dispatcher.UIThread.InvokeAsync(read).GetTask();

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        await OnUIThreadAsync(Detach).ConfigureAwait(false);
    }
}

// What the overview needs of an element, read on the UI thread.
internal readonly record struct RemoteTimelineElementSnapshot(
    Guid Id, string Name, MediaTime Start, MediaTime Length, int Track, RemoteTimelineElementKind Kind, Color Color, bool IsEnabled);

// What the overview needs of a scene, read on the UI thread in one pass over its elements.
internal sealed record RemoteTimelineSnapshot(
    string Path, MediaTime Start, MediaTime Duration, Rational FrameRate, IReadOnlyList<RemoteTimelineElementSnapshot> Elements,
    IReadOnlyDictionary<int, string> LayerNames)
{
    public string LayerName(int track) => LayerNames.GetValueOrDefault(track, "");

    public static RemoteTimelineSnapshot Take(Scene scene, string path)
    {
        var elements = new RemoteTimelineElementSnapshot[scene.Children.Count];
        int index = 0;
        foreach (Element element in scene.Children)
        {
            elements[index++] = new RemoteTimelineElementSnapshot(element.Id.Value, Shorten(element.Name.Value ?? ""), element.Start.Value,
                element.Length.Value, element.ZIndex.Value, RemoteTimelineWatch.KindOf(element), element.AccentColor.Value,
                element.IsEnabled.Value);
        }
        var names = new Dictionary<int, string>();
        foreach (TimelineLayer layer in scene.Layers)
        {
            if (!string.IsNullOrEmpty(layer.Name.Value))
                names[layer.ZIndex.Value] = Shorten(layer.Name.Value);
        }
        return new RemoteTimelineSnapshot(path, scene.Start.Value, scene.Duration.Value, scene.FrameRate.Value, elements, names);
    }

    private static string Shorten(string name)
    {
        if (name.Length <= RemoteTimelineWatch.MaxNameLength) return name;
        int length = RemoteTimelineWatch.MaxNameLength;
        // Never split a surrogate pair.
        if (char.IsHighSurrogate(name[length - 1])) length--;
        return name[..length];
    }
}
