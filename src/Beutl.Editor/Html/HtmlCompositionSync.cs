using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

/// <summary>
/// Keeps the elements of the compositions in a scene and the files of those compositions in step: what is done to an element is
/// written to the file, and what is done to the file is read into the elements.
/// </summary>
/// <remarks>
/// <para>
/// The file is the one place the clips are kept. A move, a trim, a change of layer or of a media clip's offset or speed, and
/// the value of a variable, are written to the attributes of the clip in the file after a moment, or when the host says that a step of
/// the history is made (<see cref="FlushBetweenSteps"/>), and nothing else of the file is changed
/// (<see cref="HtmlCompositionWriter"/>). A change of the file, by an agent or by hand, is read after a moment: clips that
/// are new get elements, clips that are gone lose theirs, and the others take the times of the file. What else is in the scene makes
/// room for them (<see cref="HtmlLayerRoom"/>). What Beutl has added to an element that is removed, such as an effect, is reported. An
/// element that an agent adds with such a file for its page does not wait for that moment: <see cref="SplitAddedPage"/> makes the
/// elements of its clips at once.
/// </para>
/// <para>
/// A clip that is cut and pasted is written to the file as if it had been moved to where it was pasted.
/// </para>
/// <para>
/// The sync does not know a thread: it asks its <see cref="IHtmlCompositionHost"/> to run what changes the scene, and what runs
/// there is what the editor gets from the person.
/// </para>
/// </remarks>
internal sealed partial class HtmlCompositionSync : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<HtmlCompositionSync>();

    // The sync that follows a scene, for whoever has the scene and wants to ask it something: there is one for a scene at a time.
    private static readonly ConditionalWeakTable<Scene, HtmlCompositionSync> s_bySceneTable = [];

    // How many changes are kept for whoever asks what happened, which is more than a person or an agent can have missed.
    private const int MaxKeptChanges = 32;

    // The name of the step of history that a change of a file is.
    private const string ReloadName = "Reload HTML composition";

    // Two seconds that differ by less than this are the same: the file holds six places.
    private const double Tolerance = HtmlCompositionWriter.Tolerance;

    private readonly Scene _scene;
    private readonly IHtmlCompositionHost _host;
    private readonly object _gate = new();
    private readonly Dictionary<string, Placement> _placements = new(PathComparer);
    private readonly Dictionary<Element, List<IDisposable>> _watched = new(ReferenceEqualityComparer.Instance);
    // The file that each element of the scene is tied to, and how many are tied to each file, so that a file that has none left is let go.
    private readonly Dictionary<Element, string> _tiedPaths = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _tieCounts = new(PathComparer);
    private readonly Timer _flushTimer;
    private readonly Timer _reloadTimer;
    private readonly HashSet<string> _reloadPaths = new(PathComparer);
    private readonly List<HtmlCompositionChanges> _keptChanges = [];
    private readonly Dictionary<string, (long Ticks, long Length, double? Seconds)> _mediaLengths = new(PathComparer);
    // The compositions that have no element left, the latest at the end, for paste, undo and redo.
    private readonly List<RetiredComposition> _retired = [];
    private int _suppressed;
    private bool _isReading;
    private bool _started;
    private bool _following;
    private volatile bool _disposed;

    public HtmlCompositionSync(Scene scene, IHtmlCompositionHost host)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(host);
        _scene = scene;
        _host = host;
        _flushTimer = new Timer(_ => RunFlush(), null, Timeout.Infinite, Timeout.Infinite);
        _reloadTimer = new Timer(_ => RunReload(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>How long after the last edit of an element the file is written, where nothing asks for it before.</summary>
    public TimeSpan WriteDelay { get; init; } = TimeSpan.FromMilliseconds(400);

    /// <summary>How long after the last sign of a change in a folder the file in it is read.</summary>
    public TimeSpan ReadDelay { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Whether to watch the folders of the files. A host that reads when it is asked to turns this off.</summary>
    public bool Watches { get; init; } = true;

    private static StringComparer PathComparer => HtmlCompositionElements.PathComparer;

    /// <summary>The sync that follows <paramref name="scene"/>, or null when none does.</summary>
    public static HtmlCompositionSync? For(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return s_bySceneTable.TryGetValue(scene, out HtmlCompositionSync? sync) ? sync : null;
    }

    /// <summary>Raised each time the text of a file of the scene has been brought to the elements, where the scene may be changed.</summary>
    internal event EventHandler? Reconciled;

    /// <summary>
    /// What reading the files changed in the scene since this was last asked, oldest first, for the compositions whose elements changed
    /// or whose clips left with something of Beutl's own on them. What is returned is forgotten.
    /// </summary>
    public IReadOnlyList<HtmlCompositionChanges> TakeChanges()
    {
        lock (_gate)
        {
            HtmlCompositionChanges[] taken = [.. _keptChanges];
            _keptChanges.Clear();
            return taken;
        }
    }

    /// <summary>Gives back changes that were taken, for whoever asks for them next.</summary>
    public void Keep(IEnumerable<HtmlCompositionChanges> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        lock (_gate)
        {
            _keptChanges.AddRange(changes);
            if (_keptChanges.Count > MaxKeptChanges)
            {
                _keptChanges.RemoveRange(0, _keptChanges.Count - MaxKeptChanges);
            }
        }
    }

    /// <summary>
    /// Makes what is done to the elements while the result is held not a change to write to the files: for what is put back from the
    /// files of the scene itself, which are older than a composition that an agent has written to since. What was waiting to be written
    /// is forgotten with it, as the elements it was about are replaced.
    /// </summary>
    public IDisposable PauseWriting()
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            foreach (Placement placement in _placements.Values)
            {
                placement.Dirty.Clear();
                placement.DirtyVariables.Clear();
                placement.HasChangedElements = false;
                placement.Undone.Clear();
                placement.PutAway.Clear();
            }
        }

        return Suppress();
    }

    // What is done to the elements while the result is held is not an edit to write to the files.
    private IDisposable Suppress()
    {
        Interlocked.Increment(ref _suppressed);
        return new Unsubscribe(() => Interlocked.Decrement(ref _suppressed));
    }

    /// <summary>The text of each composition as it was last read or written, by the path of its file.</summary>
    public IReadOnlyDictionary<string, string> Texts
    {
        get
        {
            lock (_gate)
            {
                // Of a composition that has only copies of clips here, nothing but what they show is known.
                return _placements.Values.Select(placement => (placement.Path, Text: placement.LastText ?? placement.ShownText))
                    .Where(item => item.Text is not null).ToDictionary(item => item.Path, item => item.Text!, PathComparer);
            }
        }
    }

    /// <summary>The files whose compositions have elements in the scene.</summary>
    public IReadOnlyList<string> Paths
    {
        get
        {
            lock (_gate)
            {
                return [.. _placements.Keys];
            }
        }
    }

    /// <summary>
    /// Starts to follow the scene: reads each composition in it again, so that the elements are those of the files, and follows
    /// the elements and the files from then on.
    /// </summary>
    public void Start()
    {
        ThrowIfDisposed();
        _host.Invoke(() =>
        {
            if (_started)
            {
                return;
            }

            _started = true;
            s_bySceneTable.AddOrUpdate(_scene, this);
            _scene.Children.CollectionChanged += OnChildrenChanged;
            foreach (Element element in _scene.Children.ToArray())
            {
                Track(element);
            }

            foreach (string path in Paths)
            {
                try
                {
                    ReconcileCore(path, force: true, historyName: null);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A composition that cannot be followed is left as it is, and does not keep the scene from opening.
                    s_logger.LogError(ex, "The composition {Path} could not be read when the scene was opened.", path);
                }
            }

            _following = true;
        });
    }

    public void Dispose()
    {
        FileSystemWatcher?[] watchers;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            watchers = [.. _placements.Values.Select(static placement => placement.Watcher)];
            _placements.Clear();
            _reloadPaths.Clear();
            _flushTimer.Dispose();
            _reloadTimer.Dispose();
        }

        foreach (FileSystemWatcher? watcher in watchers)
        {
            watcher?.Dispose();
        }

        if (_started)
        {
            if (s_bySceneTable.TryGetValue(_scene, out HtmlCompositionSync? registered) && ReferenceEquals(registered, this))
            {
                s_bySceneTable.Remove(_scene);
            }

            _scene.Children.CollectionChanged -= OnChildrenChanged;
            foreach (List<IDisposable> subscriptions in _watched.Values)
            {
                foreach (IDisposable subscription in subscriptions)
                {
                    subscription.Dispose();
                }
            }

            _watched.Clear();
            _tiedPaths.Clear();
            _tieCounts.Clear();
        }
    }

    // Callers must hold _gate.
    private void ScheduleFlushUnderGate()
    {
        if (!_disposed)
        {
            _flushTimer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
        }
    }

    // Callers must hold _gate.
    private void ScheduleReloadUnderGate(string path)
    {
        if (!_disposed)
        {
            _reloadPaths.Add(path);
            _reloadTimer.Change(ReadDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
