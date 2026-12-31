using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Editor.Operations;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.MediaAnalysis;

// What an element shows of one kind at each frame of the scene, by its number in the file; -1 where it shows none.
internal sealed record ElementTrack<TKey>(TKey Key, int[] Frames);

// The tracks of an element, from the frame First of the scene on.
internal sealed record ElementTracks<TKey>(long First, int Count, Rational Rate, IReadOnlyList<ElementTrack<TKey>> Tracks)
{
    public MediaTime TimeOf(int index) => MediaTime.FromFrames(First + index, Rate);

    // The parts of element where nothing is missing, as fractions of its length, or null where nothing is missing at all.
    public IReadOnlyList<(double Start, double End)>? GetDoneParts(Element element, Func<ElementTrack<TKey>, int, bool> isMissing)
    {
        if (element.Length.Value <= MediaTime.Zero)
            return null;

        double length = element.Length.Value.ToSeconds();
        double start = element.Start.Value.ToSeconds();
        var done = new List<(double Start, double End)>();
        bool hasMissing = false;
        for (int i = 0; i < Count; i++)
        {
            bool isDone = !Tracks.Any(track => track.Frames[i] is >= 0 and var frame && isMissing(track, frame));
            double from = Math.Clamp((TimeOf(i).ToSeconds() - start) / length, 0, 1);
            double to = Math.Clamp((TimeOf(i + 1).ToSeconds() - start) / length, 0, 1);
            if (!isDone)
                hasMissing |= to > from;
            else if (to > from && done.Count > 0 && done[^1].End >= from - 1e-9)
                done[^1] = (done[^1].Start, to);
            else if (to > from)
                done.Add((from, to));
        }

        // What a transition shows past the ends of the element is not on it.
        return hasMissing ? done : null;
    }
}

// Knows what the elements of an open scene show of the files that an analysis looks at, and looks again at those that are edited. It runs
// on the UI thread, and has the elements looked at on the render thread.
internal sealed class ElementShotTracker<TShot, TKey> : IDisposable
    where TKey : notnull
{
    // The frames that are looked at in one go on the render thread, so that the preview is drawn in between.
    private const int BatchSize = 120;
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(300);
    private static readonly ILogger s_logger = Log.CreateLogger("ElementShotTracker");

    private readonly Scene _scene;
    private readonly ElementShotFinder<TShot> _finder;
    private readonly Func<Element, ISet<Scene>?, bool> _mayShow;
    private readonly Func<TShot, (TKey Key, int Frame)> _split;
    private readonly CompositeDisposable _disposables = [];
    private readonly Dictionary<Element, ElementTracks<TKey>> _elements = new(ReferenceEqualityComparer.Instance);
    private readonly EditedElements _stale;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _disposed = new();
    private bool _isRefreshing;
    private bool _refreshAgain;
    // Elements raise Edited for what their operations do not tell, such as an edit in a scene that they show.
    private readonly HashSet<Element> _observed = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Element> _editedElements = new(ReferenceEqualityComparer.Instance);
    // The scenes that elements show. What is edited in them is none of the scene's own operations.
    private readonly Dictionary<Element, HashSet<Scene>> _shownScenes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Scene, IDisposable> _observedScenes = new(ReferenceEqualityComparer.Instance);

    // finder becomes this object's. mayShow tells whether an element has to be looked at, and gives the scenes that it shows. split parts a
    // shot into what stays the same while the element plays, and the number that changes.
    public ElementShotTracker(
        Scene scene,
        ElementShotFinder<TShot> finder,
        Func<Element, ISet<Scene>?, bool> mayShow,
        Func<TShot, (TKey Key, int Frame)> split,
        IObservable<ChangeOperation> operations)
    {
        _scene = scene;
        _finder = finder;
        _mayShow = mayShow;
        _split = split;
        _stale = new EditedElements(scene);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = s_debounce };
        _timer.Tick += (_, _) => StartRefresh();

        operations.Subscribe(operation =>
        {
            _stale.Add(operation);
            Schedule();
        }).DisposeWith(_disposables);
        // The frames that an element shows are counted at the scene's rate.
        scene.FrameRate.GetObservable().Skip(1).Subscribe(_ =>
        {
            _stale.AddAll();
            Schedule();
        }).DisposeWith(_disposables);
        scene.Children.CollectionChanged += OnChildrenChanged;
        ObserveElements();
        Schedule();
    }

    // Raised on the UI thread when the elements have been looked at.
    public event Action? Updated;

    public IReadOnlyDictionary<Element, ElementTracks<TKey>> Elements => _elements;

    // Completes when the elements have been looked at, for tests.
    public Task Refreshing { get; private set; } = Task.CompletedTask;

    public bool IsSettled => !_timer.IsEnabled && !_isRefreshing;

    // What the elements show in the frame at time.
    public IEnumerable<(TKey Key, int Frame)> FindAt(MediaTime time)
    {
        foreach (ElementTracks<TKey> element in _elements.Values)
        {
            long index = time.ToFrame(element.Rate, MidpointRounding.AwayFromZero) - element.First;
            if (index < 0 || index >= element.Count)
                continue;

            foreach (ElementTrack<TKey> track in element.Tracks)
            {
                if (track.Frames[index] is >= 0 and var frame)
                    yield return (track.Key, frame);
            }
        }
    }

    // Runs look with the finder on the render thread, unless this object is disposed of by then.
    public async Task<T?> LookAsync<T>(Func<T?> look, CancellationToken cancellationToken)
        where T : class
        => _disposed.IsCancellationRequested
            ? null
            : await RenderThread.Dispatcher.InvokeAsync(() => _disposed.IsCancellationRequested ? null : look(), ct: cancellationToken);

    public void Dispose()
    {
        if (_disposed.IsCancellationRequested)
            return;

        _disposed.Cancel();
        _timer.Stop();
        _disposables.Dispose();
        _scene.Children.CollectionChanged -= OnChildrenChanged;
        foreach (Element element in _observed)
            element.Edited -= OnElementEdited;
        _observed.Clear();
        foreach (IDisposable subscription in _observedScenes.Values)
            subscription.Dispose();
        _observedScenes.Clear();
        _shownScenes.Clear();
        _elements.Clear();
        RenderThread.Dispatcher.Dispatch(_finder.Dispose);
    }

    private void OnChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ObserveElements();
        Schedule();
    }

    private void ObserveElements()
    {
        foreach (Element element in _observed.Where(element => !_scene.Children.Contains(element)).ToArray())
        {
            element.Edited -= OnElementEdited;
            _observed.Remove(element);
        }

        foreach (Element element in _scene.Children)
        {
            if (_observed.Add(element))
                element.Edited += OnElementEdited;
        }
    }

    private void OnElementEdited(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnElementEdited(sender, e));
            return;
        }

        // Only what may show something, or did, is looked at again.
        if (sender is Element element && !_disposed.IsCancellationRequested
            && (_elements.ContainsKey(element) || _mayShow(element, null)))
        {
            _editedElements.Add(element);
            Schedule();
        }
    }

    private void ObserveScenes()
    {
        var shown = _shownScenes.Values.SelectMany(scenes => scenes).ToHashSet<Scene>(ReferenceEqualityComparer.Instance);
        foreach (Scene gone in _observedScenes.Keys.Where(scene => !shown.Contains(scene)).ToArray())
        {
            _observedScenes.Remove(gone, out IDisposable? subscription);
            subscription!.Dispose();
        }

        foreach (Scene scene in shown)
        {
            if (_observedScenes.ContainsKey(scene))
                continue;

            EventHandler edited = (_, _) => OnShownSceneEdited(scene);
            NotifyCollectionChangedEventHandler changed = (_, _) => OnShownSceneEdited(scene);
            scene.Edited += edited;
            scene.Children.CollectionChanged += changed;
            _observedScenes[scene] = Disposable.Create(() =>
            {
                scene.Edited -= edited;
                scene.Children.CollectionChanged -= changed;
            });
        }
    }

    private void OnShownSceneEdited(Scene scene)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnShownSceneEdited(scene));
            return;
        }

        if (_disposed.IsCancellationRequested)
            return;

        foreach ((Element element, HashSet<Scene> scenes) in _shownScenes)
        {
            if (scenes.Contains(scene))
                _editedElements.Add(element);
        }

        Schedule();
    }

    private void Schedule()
    {
        if (_disposed.IsCancellationRequested)
            return;

        _timer.Stop();
        _timer.Start();
    }

    private void StartRefresh()
    {
        _timer.Stop();
        if (_isRefreshing)
        {
            _refreshAgain = true;
            return;
        }

        Refreshing = RefreshAsync();
    }

    // Looks at the elements that changed, and no others, and brings the analyses in line with all of them.
    private async Task RefreshAsync()
    {
        _isRefreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                Element[] elements = [.. _scene.Children];
                var present = new HashSet<Element>(elements, ReferenceEqualityComparer.Instance);
                foreach (Element gone in _elements.Keys.Concat(_shownScenes.Keys).Where(element => !present.Contains(element)).ToArray())
                {
                    _elements.Remove(gone);
                    _shownScenes.Remove(gone);
                }

                Element[] changed = [.. elements.Where(element => _stale.Contains(element) || _editedElements.Contains(element))];
                // A transition shows its two elements past their ranges, so a neighbour changes with them.
                if (_scene.HasTransitions && changed.Length > 0)
                {
                    var layers = changed.Select(element => element.ZIndex.Value).ToHashSet();
                    changed = [.. elements.Where(element => layers.Contains(element.ZIndex.Value))];
                }

                _stale.Clear();
                _editedElements.Clear();
                var mayShow = new HashSet<Element>(ReferenceEqualityComparer.Instance);
                foreach (Element element in changed)
                {
                    var scenes = new HashSet<Scene>(ReferenceEqualityComparer.Instance);
                    if (_mayShow(element, scenes))
                        mayShow.Add(element);
                    if (scenes.Count > 0)
                        _shownScenes[element] = scenes;
                    else
                        _shownScenes.Remove(element);
                }

                // Before anything is waited for, so that no edit is missed.
                ObserveScenes();
                foreach (Element element in changed)
                {
                    if (!element.IsEnabled.Value || !mayShow.Contains(element))
                    {
                        _elements.Remove(element);
                        continue;
                    }

                    if (await FindAsync(element) is { } found)
                        _elements[element] = found;
                    else
                        _elements.Remove(element);
                    if (_disposed.IsCancellationRequested)
                        return;
                }

                Updated?.Invoke();
            }
            while (_refreshAgain);
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not find what the elements show of their files");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    // The frames that element shows at the frames of the scene, or null where it shows none.
    private async Task<ElementTracks<TKey>?> FindAsync(Element element)
    {
        Rational rate = _scene.GetFrameRate();
        CancellationToken token = _disposed.Token;
        (long first, long end) = await RenderThread.Dispatcher.InvokeAsync(
            () =>
            {
                TimeRange range = _finder.GetDrawnRange(element);
                long first = range.Start.ToFrame(rate, MidpointRounding.AwayFromZero);
                if (MediaTime.FromFrames(first, rate) < range.Start)
                    first++;
                long end = range.End.ToFrame(rate, MidpointRounding.AwayFromZero);
                if (MediaTime.FromFrames(end, rate) < range.End)
                    end++;
                return (first, end);
            },
            ct: token);
        if (end <= first)
            return null;

        int count = (int)Math.Min(end - first, int.MaxValue / 2);
        // The last part tells apart what is shown several times at once, as of a scene that an element shows twice.
        var tracks = new Dictionary<(TKey Key, int Occurrence), int[]>();
        var shots = new List<TShot>();
        for (int batch = 0; batch < count; batch += BatchSize)
        {
            int from = batch;
            int to = Math.Min(count, batch + BatchSize);
            await RenderThread.Dispatcher.InvokeAsync(
                () =>
                {
                    for (int i = from; i < to; i++)
                    {
                        shots.Clear();
                        _finder.Find(element, MediaTime.FromFrames(first + i, rate), shots, token);
                        foreach (TShot shot in shots)
                        {
                            (TKey key, int frame) = _split(shot);
                            int[]? frames;
                            for (int occurrence = 0; ; occurrence++)
                            {
                                if (!tracks.TryGetValue((key, occurrence), out frames))
                                {
                                    tracks[(key, occurrence)] = frames = new int[count];
                                    Array.Fill(frames, -1);
                                }

                                if (frames[i] < 0)
                                    break;
                            }

                            frames[i] = frame;
                        }
                    }
                },
                ct: token);
        }

        return tracks.Count == 0
            ? null
            : new ElementTracks<TKey>(
                first, count, rate, [.. tracks.Select(item => new ElementTrack<TKey>(item.Key.Key, item.Value))]);
    }
}
