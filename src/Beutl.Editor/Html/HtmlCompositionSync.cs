using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

/// <summary>What the host of an <see cref="HtmlCompositionSync"/> gives it: a place to change the scene, and a way to say what happened.</summary>
internal interface IHtmlCompositionHost
{
    /// <summary>Runs <paramref name="action"/> where the scene may be read and changed, and returns when it has run.</summary>
    void Invoke(Action action);

    /// <summary>
    /// As <see cref="Invoke"/> for a change that is not the person's own, which waits until the edit they are making is over, and
    /// need not be done by the time this returns.
    /// </summary>
    void InvokeEdit(Action action);

    /// <summary>
    /// Runs <paramref name="action"/>, which is called from inside <see cref="Invoke"/> or <see cref="InvokeEdit"/>, as one step of
    /// the scene's history with the name, where there is a history.
    /// </summary>
    void Edit(Action action, string name);

    /// <summary>The file that an element is saved to, or null when the scene has none to put it beside yet.</summary>
    Uri? GetElementUri(Element element);

    /// <summary>Whether a scene that is too short for what is added to it grows.</summary>
    bool AutoAdjustDuration { get; }

    /// <summary>The length of a media file in seconds, or null when it cannot be told.</summary>
    double? GetMediaLength(string path);

    /// <summary>Says that something happened that the person or the agent at the other end should know.</summary>
    void Report(HtmlCompositionReport report);
}

internal enum HtmlCompositionReportKind
{
    /// <summary>Clips left the file, and so did their elements; some of them had something of Beutl's own on them.</summary>
    ClipsRemoved,

    /// <summary>What the person did could not be written to the file.</summary>
    WriteFailed,

    /// <summary>The file is gone, so its clips are left as they are.</summary>
    FileMissing,

    /// <summary>The file could not be read.</summary>
    FileUnreadable,
}

/// <summary>A clip that left its file, and what of Beutl's own was on its element.</summary>
internal sealed record HtmlRemovedClip(string ClipId, string Name, IReadOnlyList<string> Additions);

internal sealed record HtmlCompositionReport(
    string Path, HtmlCompositionReportKind Kind, IReadOnlyList<HtmlRemovedClip> Clips, string? Message = null);

/// <summary>What reading a composition again changed in a scene.</summary>
internal sealed record HtmlCompositionChanges(
    string Path,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Updated,
    IReadOnlyList<HtmlRemovedClip> LostAdditions,
    IReadOnlyList<string> Notes)
{
    public static HtmlCompositionChanges None(string path) => new(path, [], [], [], [], []);

    public bool IsEmpty => Added.Count == 0 && Removed.Count == 0 && Updated.Count == 0;
}

/// <summary>
/// Keeps the elements of the compositions in a scene and the files of those compositions in step: what is done to an element is
/// written to the file, and what is done to the file is read into the elements.
/// </summary>
/// <remarks>
/// <para>
/// The file is the one place the clips are kept. A move, a trim, a change of layer or of a media clip's offset or speed, and
/// the value of a variable, are written to the attributes of the clip in the file after a moment, and nothing else of the file is
/// changed (<see cref="HtmlCompositionWriter"/>). A change of the file, by an agent or by hand, is read after a moment: clips that
/// are new get elements, clips that are gone lose theirs, and the others take the times of the file. What Beutl has added to an
/// element that is removed, such as an effect, is reported.
/// </para>
/// <para>
/// The sync does not know a thread: it asks its <see cref="IHtmlCompositionHost"/> to run what changes the scene, and what runs
/// there is what the editor gets from the person.
/// </para>
/// </remarks>
internal sealed class HtmlCompositionSync : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<HtmlCompositionSync>();

    // The sync that follows a scene, for whoever has the scene and wants to ask it something: there is one for a scene at a time.
    private static readonly ConditionalWeakTable<Scene, HtmlCompositionSync> s_bySceneTable = [];

    // How many changes are kept for whoever asks what happened, which is more than a person or an agent can have missed.
    private const int MaxKeptChanges = 32;

    // Two seconds that differ by less than this are the same: the file holds six places.
    private const double Tolerance = HtmlCompositionWriter.Tolerance;

    private readonly Scene _scene;
    private readonly IHtmlCompositionHost _host;
    private readonly object _gate = new();
    private readonly Dictionary<string, Placement> _placements = new(PathComparer);
    private readonly Dictionary<Element, List<IDisposable>> _watched = new(ReferenceEqualityComparer.Instance);
    private readonly Timer _flushTimer;
    private readonly Timer _reloadTimer;
    private readonly HashSet<string> _reloadPaths = new(PathComparer);
    private readonly List<HtmlCompositionChanges> _keptChanges = [];
    private readonly Dictionary<string, (long Ticks, long Length, double? Seconds)> _mediaLengths = new(PathComparer);
    private int _suppressed;
    private bool _started;
    private bool _following;
    private bool _disposed;

    public HtmlCompositionSync(Scene scene, IHtmlCompositionHost host)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(host);
        _scene = scene;
        _host = host;
        _flushTimer = new Timer(_ => RunFlush(), null, Timeout.Infinite, Timeout.Infinite);
        _reloadTimer = new Timer(_ => RunReload(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>How long after the last edit of an element the file is written.</summary>
    public TimeSpan WriteDelay { get; init; } = TimeSpan.FromMilliseconds(400);

    /// <summary>How long after the last sign of a change in a folder the file in it is read.</summary>
    public TimeSpan ReadDelay { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Whether to watch the folders of the files. A host that reads when it is asked to turns this off.</summary>
    public bool Watches { get; init; } = true;

    private static StringComparer PathComparer
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The sync that follows <paramref name="scene"/>, or null when none does.</summary>
    public static HtmlCompositionSync? For(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return s_bySceneTable.TryGetValue(scene, out HtmlCompositionSync? sync) ? sync : null;
    }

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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _flushTimer.Dispose();
        _reloadTimer.Dispose();
        lock (_gate)
        {
            foreach (Placement placement in _placements.Values)
            {
                placement.Watcher?.Dispose();
            }

            _placements.Clear();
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
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    // ---------------------------------------------------------------- following the elements

    private void OnChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            FollowChildren(e);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // What an element holds can be anything a file says; it must never break an edit of the scene.
            s_logger.LogError(ex, "Following the elements of scene {Scene} failed.", _scene.Id.Value);
        }
    }

    private void FollowChildren(NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (Element element in _watched.Keys.ToArray())
            {
                Untrack(element);
            }

            foreach (Element element in _scene.Children.ToArray())
            {
                Track(element);
            }

            return;
        }

        if (e.OldItems is not null)
        {
            foreach (Element element in e.OldItems.OfType<Element>())
            {
                Untrack(element);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (Element element in e.NewItems.OfType<Element>())
            {
                Track(element);
            }
        }
    }

    private void Track(Element element)
    {
        if (_watched.ContainsKey(element))
        {
            return;
        }

        var subscriptions = new List<IDisposable>();
        _watched[element] = subscriptions;

        // What an element holds can change after it is in the scene, and it may come to hold the clip that ties it to a file.
        void OnObjects(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (!_disposed)
            {
                Untrack(element);
                Track(element);
            }
        }

        element.Objects.CollectionChanged += OnObjects;
        subscriptions.Add(new Unsubscribe(() => element.Objects.CollectionChanged -= OnObjects));

        if (HtmlCompositionElements.FindTie(element) is not { } tie || HtmlCompositionElements.GetPath(tie) is not { } path)
        {
            return;
        }

        Placement placement = EnsurePlacement(path);
        void Timing(object? sender, EventArgs e) => Mark(element, DirtyKinds.Timing);
        void Layer(object? sender, EventArgs e) => Mark(element, DirtyKinds.Layer);
        void Media(object? sender, EventArgs e) => Mark(element, DirtyKinds.Media);
        Subscribe(subscriptions, element.Start, Timing);
        Subscribe(subscriptions, element.Length, Timing);
        Subscribe(subscriptions, element.ZIndex, Layer);
        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceVideo video:
                    Subscribe(subscriptions, video.OffsetPosition, Media);
                    Subscribe(subscriptions, video.Speed, Media);
                    break;
                case Sound sound:
                    Subscribe(subscriptions, sound.OffsetPosition, Media);
                    Subscribe(subscriptions, sound.Speed, Media);
                    Subscribe(subscriptions, sound.Gain, Media);
                    break;
                case HtmlClip clip when clip.IsEnabled.Value:
                    TrackVariables(element, clip, placement, subscriptions);
                    break;
            }
        }
    }

    private static void Subscribe<T>(List<IDisposable> subscriptions, IProperty<T> property, EventHandler handler)
    {
        void OnChanged(object? sender, PropertyValueChangedEventArgs<T> e) => handler(sender, EventArgs.Empty);
        property.ValueChanged += OnChanged;
        subscriptions.Add(new Unsubscribe(() => property.ValueChanged -= OnChanged));
    }

    private void TrackVariables(Element element, HtmlClip clip, Placement placement, List<IDisposable> subscriptions)
    {
        void Watch(HtmlVariable variable)
        {
            void Changed(object? sender, EventArgs e) => MarkVariable(placement, variable);
            switch (variable)
            {
                case HtmlTextVariable text:
                    Subscribe(subscriptions, text.Value, Changed);
                    break;
                case HtmlNumberVariable number:
                    Subscribe(subscriptions, number.Value, Changed);
                    break;
                case HtmlColorVariable color:
                    Subscribe(subscriptions, color.Value, Changed);
                    break;
                case HtmlBooleanVariable boolean:
                    Subscribe(subscriptions, boolean.Value, Changed);
                    break;
            }
        }

        foreach (HtmlVariable variable in clip.Variables)
        {
            Watch(variable);
        }

        void OnVariables(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems is not null)
            {
                foreach (HtmlVariable variable in e.NewItems.OfType<HtmlVariable>())
                {
                    Watch(variable);
                }
            }
        }

        clip.Variables.CollectionChanged += OnVariables;
        subscriptions.Add(new Unsubscribe(() => clip.Variables.CollectionChanged -= OnVariables));
    }

    private void Untrack(Element element)
    {
        if (_watched.Remove(element, out List<IDisposable>? subscriptions))
        {
            foreach (IDisposable subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        private Action? _action = action;

        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }

    // ---------------------------------------------------------------- placements

    [Flags]
    private enum DirtyKinds
    {
        None = 0,
        Timing = 1,
        Layer = 2,
        Media = 4,
    }

    private sealed class Placement(string path)
    {
        public string Path { get; } = path;

        /// <summary>What the file held when it was last read or written.</summary>
        public string? LastText { get; set; }

        public Encoding Encoding { get; set; } = new UTF8Encoding(false);

        public FileSystemWatcher? Watcher { get; set; }

        /// <summary>The clips whose elements were changed since the file was written, and how.</summary>
        public Dictionary<string, DirtyKinds> Dirty { get; } = new(StringComparer.Ordinal);

        /// <summary>The variables whose values were changed since the file was written, with the clip they were changed on.</summary>
        public Dictionary<string, HtmlVariable> DirtyVariables { get; } = new(StringComparer.Ordinal);

        /// <summary>The attributes of each clip that give its layer and its media, as the file had them when it was last read.</summary>
        public Dictionary<string, ClipRaw> Raw { get; } = new(StringComparer.Ordinal);

        /// <summary>What each variable's default was when the file was last read, as JSON.</summary>
        public Dictionary<string, JsonElement> Defaults { get; } = new(StringComparer.Ordinal);

        /// <summary>How long the page element was made to last when the file was last read; null before it was.</summary>
        public MediaTime? PageLength { get; set; }

        /// <summary>Whether the watcher said it lost its folder or its events, which is a reason to start another.</summary>
        public volatile bool WatcherFailed;

        public bool ReportedUnreadable { get; set; }
    }

    private readonly record struct ClipRaw(
        int? TrackIndex, int? ZIndex, string? Source, double? MediaStart, double? PlaybackRate, double? Volume);

    private Placement EnsurePlacement(string path)
    {
        lock (_gate)
        {
            if (_placements.TryGetValue(path, out Placement? existing))
            {
                return existing;
            }

            var placement = new Placement(path);
            _placements[path] = placement;
            if (Watches)
            {
                placement.Watcher = TryWatch(path);
            }

            if (_following)
            {
                // A composition that is added to the scene is read once, so that its elements and the file know each other.
                ScheduleReload(path);
            }

            return placement;
        }
    }

    // A watcher that failed, or that could not be made while its folder was away, is made again.
    private void Rewatch(Placement placement)
    {
        if (!Watches || _disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (placement.Watcher is not null && !placement.WatcherFailed)
            {
                return;
            }

            placement.Watcher?.Dispose();
            placement.WatcherFailed = false;
            placement.Watcher = TryWatch(placement.Path);
        }
    }

    private FileSystemWatcher? TryWatch(string path)
    {
        try
        {
            string? folder = Path.GetDirectoryName(path);
            if (folder is null || !Directory.Exists(folder))
            {
                return null;
            }

            string name = Path.GetFileName(path);
            var watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
            };
            void Changed(string? changed)
            {
                if (changed is not null && string.Equals(changed, name, PathComparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                {
                    ScheduleReload(path);
                }
            }

            watcher.Changed += (_, e) => Changed(e.Name);
            watcher.Created += (_, e) => Changed(e.Name);
            watcher.Deleted += (_, e) => Changed(e.Name);
            watcher.Renamed += (_, e) =>
            {
                Changed(e.Name);
                Changed(e.OldName);
            };
            // Events that were lost, or a folder that went: the file is read again, which tells what is the case, and a new
            // watcher is started for a folder that is back.
            watcher.Error += (_, _) =>
            {
                lock (_gate)
                {
                    if (_placements.TryGetValue(path, out Placement? placement))
                    {
                        placement.WatcherFailed = true;
                    }
                }

                ScheduleReload(path);
            };
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "The folder of the composition {Path} could not be watched.", path);
            return null;
        }
    }

    // ---------------------------------------------------------------- writing what was done to the elements

    private void Mark(Element element, DirtyKinds kind)
    {
        if (_disposed || Volatile.Read(ref _suppressed) > 0)
        {
            return;
        }

        try
        {
            if (HtmlCompositionElements.FindTie(element) is not { } tie
                || HtmlCompositionElements.GetPath(tie) is not { } path
                || tie.ClipId.Value is not { Length: > 0 } clipId)
            {
                return;
            }

            Placement placement = EnsurePlacement(path);
            lock (_gate)
            {
                placement.Dirty[clipId] = placement.Dirty.GetValueOrDefault(clipId) | kind;
            }

            _flushTimer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Noting an edit of element {Element} failed.", element.Id.Value);
        }
    }

    private void MarkVariable(Placement placement, HtmlVariable variable)
    {
        if (_disposed || Volatile.Read(ref _suppressed) > 0 || string.IsNullOrEmpty(variable.Name.Value))
        {
            return;
        }

        lock (_gate)
        {
            placement.DirtyVariables[variable.Name.Value] = variable;
        }

        _flushTimer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
    }

    private void RunFlush()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _host.Invoke(Flush);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Writing the compositions of scene {Scene} failed.", _scene.Id.Value);
        }
    }

    /// <summary>Writes what has been done to the elements since the last write, at once and without waiting for the delay.</summary>
    /// <remarks>Run it where the scene may be read, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public void Flush()
    {
        ThrowIfDisposed();
        Placement[] placements;
        lock (_gate)
        {
            placements = [.. _placements.Values.Where(p => p.Dirty.Count > 0 || p.DirtyVariables.Count > 0)];
        }

        foreach (Placement placement in placements)
        {
            FlushPlacement(placement);
        }
    }

    private void FlushPlacement(Placement placement)
    {
        if (!TryReadText(placement, out string text))
        {
            return;
        }

        Dictionary<string, DirtyKinds> dirty;
        Dictionary<string, HtmlVariable> variables;
        lock (_gate)
        {
            dirty = new Dictionary<string, DirtyKinds>(placement.Dirty, StringComparer.Ordinal);
            variables = new Dictionary<string, HtmlVariable>(placement.DirtyVariables, StringComparer.Ordinal);
        }

        List<HtmlCompositionElements.TiedElement> tied = HtmlCompositionElements.Find(_scene, placement.Path);
        Func<string, double?> mediaLength = src
            => HtmlCompositionPlanner.ResolveLocalPath(Path.GetDirectoryName(placement.Path)!, src) is { } local ? GetMediaLength(local) : null;
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(placement.Path, text, GetMediaLength);

        List<HtmlClipEdit> edits = BuildEdits(plan, tied, dirty);
        HtmlWriteResult written = HtmlCompositionWriter.Apply(text, edits, mediaLength);
        string result = written.Text;
        var problems = new List<string>(written.Problems);

        if (variables.Count > 0)
        {
            var defaults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach ((string name, HtmlVariable variable) in variables)
            {
                if (TryGetJson(variable, out JsonElement value))
                {
                    defaults[name] = value;
                }
            }

            if (defaults.Count > 0)
            {
                HtmlWriteResult withDefaults = HtmlCompositionWriter.SetVariableDefaults(result, defaults);
                result = withDefaults.Text;
                problems.AddRange(withDefaults.Problems);
                CopyVariables(tied, variables.Values);
            }
        }

        if (!string.Equals(result, text, StringComparison.Ordinal))
        {
            try
            {
                WriteText(placement, result);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                s_logger.LogWarning(ex, "The composition {Path} could not be written.", placement.Path);
                _host.Report(new HtmlCompositionReport(placement.Path, HtmlCompositionReportKind.WriteFailed, [], ex.Message));
                return;
            }
        }

        lock (_gate)
        {
            foreach (string id in dirty.Keys)
            {
                placement.Dirty.Remove(id);
            }

            foreach (string name in variables.Keys)
            {
                placement.DirtyVariables.Remove(name);
            }
        }

        // What the clips that were written have in the file now, so that reading it back leaves their elements where the person put them.
        UpdateRaw(placement, HtmlCompositionReader.Read(result, mediaLength), dirty.Keys);
        if (!string.Equals(result, text, StringComparison.Ordinal))
        {
            // The clips that follow a clip that was trimmed or moved follow it in the file, so they move in the scene as well.
            ReconcileText(placement, result, historyName: null);
        }

        if (problems.Count > 0)
        {
            s_logger.LogInformation("Writing the composition {Path}: {Problems}", placement.Path, string.Join(" ", problems));
        }
    }

    private List<HtmlClipEdit> BuildEdits(
        HtmlCompositionPlan plan,
        List<HtmlCompositionElements.TiedElement> tied,
        Dictionary<string, DirtyKinds> dirty)
    {
        HtmlComposition composition = plan.Composition;
        int? pageLayer = tied.FirstOrDefault(t => t.Content == HtmlElementContent.Page)?.Element.ZIndex.Value;
        Dictionary<string, HtmlCompositionElements.TiedElement> primaries = FindPrimaries(composition, tied);
        pageLayer ??= primaries.Count == 0 ? 0 : primaries.Values.Min(t => t.Element.ZIndex.Value) - 1;

        var edits = new Dictionary<string, HtmlClipEdit>(StringComparer.Ordinal);
        HtmlClipEdit Edit(string id) => edits.TryGetValue(id, out HtmlClipEdit? e) ? e : edits[id] = new HtmlClipEdit(id);

        foreach ((string id, DirtyKinds kinds) in dirty)
        {
            if (!primaries.TryGetValue(id, out HtmlCompositionElements.TiedElement? primary))
            {
                continue;
            }

            Element element = primary.Element;
            if (kinds.HasFlag(DirtyKinds.Timing))
            {
                // Only what the file does not say already: a clip that says nothing of its length keeps saying nothing of it when
                // it is only moved.
                HtmlPlannedElement? planned = plan.Elements.FirstOrDefault(p => p.ClipId == id && p.Role == HtmlElementRole.Clip);
                HtmlClipEdit edit = Edit(id);
                if (planned is null || !SameTime(element.Start.Value, planned.Start))
                {
                    edit = edit with { Start = element.Start.Value.ToSeconds() };
                }

                if (planned is null || !SameTime(element.Length.Value, planned.Length))
                {
                    edit = edit with { Duration = element.Length.Value.ToSeconds() };
                }

                edits[id] = edit;
            }

            if (kinds.HasFlag(DirtyKinds.Media) && composition.Clips.FirstOrDefault(c => c.Id == id) is { Kind: HtmlClipKind.Video or HtmlClipKind.Audio })
            {
                HtmlClipEdit edit = Edit(id);
                foreach (EngineObject obj in element.Objects)
                {
                    switch (obj)
                    {
                        case SourceVideo video:
                            edit = edit with { MediaStart = video.OffsetPosition.Value.ToSeconds(), PlaybackRate = video.Speed.Value / 100d };
                            break;
                        case Sound sound:
                            edit = edit with
                            {
                                MediaStart = sound.OffsetPosition.Value.ToSeconds(),
                                PlaybackRate = sound.Speed.Value / 100d,
                                Volume = sound.Gain.Value / 100d,
                            };
                            break;
                    }
                }

                edits[id] = edit;
            }
        }

        AddLayerEdits(composition, primaries, pageLayer.Value, dirty, edits);
        return [.. edits.Values];
    }

    // The elements that stand for the clips: the one that draws the clip, or the sound of an audio clip.
    private static Dictionary<string, HtmlCompositionElements.TiedElement> FindPrimaries(
        HtmlComposition composition, List<HtmlCompositionElements.TiedElement> tied)
    {
        var primaries = new Dictionary<string, HtmlCompositionElements.TiedElement>(StringComparer.Ordinal);
        foreach (HtmlClipInfo clip in composition.Clips)
        {
            HtmlCompositionElements.TiedElement? match = tied
                .Where(t => t.ClipId == clip.Id && t.Content != HtmlElementContent.Page)
                .OrderBy(t => t.Content == HtmlElementContent.Sound && clip.Kind != HtmlClipKind.Audio ? 1 : 0)
                .FirstOrDefault();
            if (match is not null && !(match.Content == HtmlElementContent.Sound && clip.Kind != HtmlClipKind.Audio))
            {
                primaries[clip.Id] = match;
            }
        }

        return primaries;
    }

    // A change of layer is the lane (data-track-index), and the z-index where the paint order of the clips that play together
    // is no longer the order of their layers.
    private static void AddLayerEdits(
        HtmlComposition composition,
        Dictionary<string, HtmlCompositionElements.TiedElement> primaries,
        int pageLayer,
        Dictionary<string, DirtyKinds> dirty,
        Dictionary<string, HtmlClipEdit> edits)
    {
        var z = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (HtmlClipInfo clip in composition.Clips)
        {
            z[clip.Id] = clip.ZIndex ?? 0;
        }

        foreach ((string id, DirtyKinds kinds) in dirty.OrderBy(d => primaries.TryGetValue(d.Key, out var p) ? p.Element.ZIndex.Value : 0))
        {
            if (!kinds.HasFlag(DirtyKinds.Layer) || !primaries.TryGetValue(id, out HtmlCompositionElements.TiedElement? primary))
            {
                continue;
            }

            HtmlClipInfo info = composition.Clips.First(c => c.Id == id);
            Element element = primary.Element;
            int layer = element.ZIndex.Value;
            HtmlClipEdit edit = edits.TryGetValue(id, out HtmlClipEdit? existing) ? existing : new HtmlClipEdit(id);
            edit = edit with { TrackIndex = Math.Max(0, layer - pageLayer - 1) };

            // The clips that play together with this one and are above or below it on the timeline.
            var below = new List<HtmlClipInfo>();
            var above = new List<HtmlClipInfo>();
            foreach (HtmlClipInfo other in composition.Clips)
            {
                if (other.Id == id || !primaries.TryGetValue(other.Id, out HtmlCompositionElements.TiedElement? otherPrimary)
                    || otherPrimary.Element.Range.Intersects(element.Range) is false)
                {
                    continue;
                }

                int otherLayer = otherPrimary.Element.ZIndex.Value;
                if (otherLayer < layer)
                {
                    below.Add(other);
                }
                else if (otherLayer > layer)
                {
                    above.Add(other);
                }
            }

            int current = z[id];
            int low = int.MinValue;
            int high = int.MaxValue;
            foreach (HtmlClipInfo other in below)
            {
                // The clip paints above 'other' when its z-index is higher, or equal and it comes later in the document.
                low = Math.Max(low, z[other.Id] + (info.Order > other.Order ? 0 : 1));
            }

            foreach (HtmlClipInfo other in above)
            {
                high = Math.Min(high, z[other.Id] - (info.Order < other.Order ? 0 : 1));
            }

            if (current < low || current > high)
            {
                int chosen;
                if (low <= high)
                {
                    chosen = current < low ? low : high;
                }
                else
                {
                    // There is no room between them: the clip goes above the ones below it, and the ones above it are raised over it.
                    chosen = low;
                    int previousZ = chosen;
                    int previousOrder = info.Order;
                    foreach (HtmlClipInfo other in above.OrderBy(o => primaries[o.Id].Element.ZIndex.Value))
                    {
                        int needed = previousZ + (other.Order > previousOrder ? 0 : 1);
                        if (z[other.Id] < needed)
                        {
                            z[other.Id] = needed;
                            edits[other.Id] = (edits.TryGetValue(other.Id, out HtmlClipEdit? otherEdit) ? otherEdit : new HtmlClipEdit(other.Id)) with { ZIndex = needed };
                        }

                        previousZ = z[other.Id];
                        previousOrder = other.Order;
                    }
                }

                z[id] = chosen;
                edit = edit with { ZIndex = chosen };
            }

            edits[id] = edit;
        }
    }

    // The length of a media file is asked of the host once for as long as the file is as it was: a decoder is opened for it.
    private double? GetMediaLength(string path)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        long ticks = info.LastWriteTimeUtc.Ticks;
        long length = info.Length;
        lock (_gate)
        {
            if (_mediaLengths.TryGetValue(path, out (long Ticks, long Length, double? Seconds) known) && known.Ticks == ticks && known.Length == length)
            {
                return known.Seconds;
            }
        }

        double? seconds = _host.GetMediaLength(path);
        lock (_gate)
        {
            _mediaLengths[path] = (ticks, length, seconds);
        }

        return seconds;
    }

    private bool TryReadText(Placement placement, out string text)
    {
        try
        {
            // A composition is text of a few kilobytes; a file this large is not one, and is not read into memory.
            if (new FileInfo(placement.Path) is { Exists: true, Length: > HtmlCompositionPlanner.MaxFileBytes })
            {
                throw new IOException($"The file is larger than {HtmlCompositionPlanner.MaxFileBytes / (1024 * 1024)} MiB.");
            }

            byte[] bytes = File.ReadAllBytes(placement.Path);
            (text, Encoding encoding) = Decode(bytes);
            placement.Encoding = encoding;
            placement.ReportedUnreadable = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            text = string.Empty;
            bool missing = ex is FileNotFoundException or DirectoryNotFoundException;
            if (!placement.ReportedUnreadable)
            {
                placement.ReportedUnreadable = true;
                _host.Report(new HtmlCompositionReport(
                    placement.Path, missing ? HtmlCompositionReportKind.FileMissing : HtmlCompositionReportKind.FileUnreadable, [], ex.Message));
            }

            return false;
        }
    }

    private static (string Text, Encoding Encoding) Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(true));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(false, true));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(true, true));
        }

        return (new UTF8Encoding(false).GetString(bytes), new UTF8Encoding(false));
    }

    // The new text goes in as a file that replaces the old one at once, so that a reader never sees half of it; a file that is a link is
    // written in place, which keeps it a link.
    private static void WriteText(Placement placement, string text)
    {
        byte[] body = placement.Encoding.GetBytes(text);
        byte[] bytes = [.. placement.Encoding.GetPreamble(), .. body];
        if (new FileInfo(placement.Path).LinkTarget is not null)
        {
            File.WriteAllBytes(placement.Path, bytes);
            return;
        }

        string temp = Path.Combine(
            Path.GetDirectoryName(placement.Path)!, "." + Path.GetFileName(placement.Path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, placement.Path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    // ---------------------------------------------------------------- variables

    private static bool TryGetJson(HtmlVariable variable, out JsonElement value)
    {
        value = default;
        switch (variable)
        {
            case HtmlNumberVariable { Value: var number } when IsPlain(number):
                value = JsonSerializer.SerializeToElement(number.Value);
                return true;
            case HtmlBooleanVariable { Value: var boolean } when IsPlain(boolean):
                value = JsonSerializer.SerializeToElement(boolean.Value);
                return true;
            case HtmlTextVariable { Value: var text } when IsPlain(text):
                value = JsonSerializer.SerializeToElement(text.Value);
                return true;
            case HtmlColorVariable { Value: var color } when IsPlain(color):
                value = JsonSerializer.SerializeToElement(ToCssHex(color.Value));
                return true;
            default:
                // A value that is animated or taken from an expression has no one value to give the default.
                return false;
        }
    }

    private static bool IsPlain<T>(IExpressionProperty<T> property)
        => !property.HasExpression && property.GetKeyFrameAnimation() is null;

    private static string ToCssHex(Color color)
        => color.A == 255
            ? $"#{color.R:x2}{color.G:x2}{color.B:x2}"
            : $"#{color.R:x2}{color.G:x2}{color.B:x2}{color.A:x2}";

    // What is set on one clip of the placement is set on the others, which show the same page.
    private void CopyVariables(List<HtmlCompositionElements.TiedElement> tied, IEnumerable<HtmlVariable> changed)
    {
        Interlocked.Increment(ref _suppressed);
        using IDisposable unrecorded = HistoryReplay.Enter();
        try
        {
            foreach (HtmlVariable source in changed)
            {
                foreach (HtmlCompositionElements.TiedElement element in tied)
                {
                    foreach (HtmlClip clip in element.Element.Objects.OfType<HtmlClip>().Where(c => c.IsEnabled.Value))
                    {
                        if (clip.Variables.FirstOrDefault(v => v.Name.Value == source.Name.Value && v.GetType() == source.GetType()) is { } target
                            && !ReferenceEquals(target, source))
                        {
                            CopyValue(source, target);
                        }
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _suppressed);
        }
    }

    private static void CopyValue(HtmlVariable source, HtmlVariable target)
    {
        switch (source, target)
        {
            case (HtmlNumberVariable a, HtmlNumberVariable b):
                b.Value.Value = a.Value.Value;
                break;
            case (HtmlBooleanVariable a, HtmlBooleanVariable b):
                b.Value.Value = a.Value.Value;
                break;
            case (HtmlTextVariable a, HtmlTextVariable b):
                b.Value.Value = a.Value.Value;
                break;
            case (HtmlColorVariable a, HtmlColorVariable b):
                b.Value.Value = a.Value.Value;
                break;
        }
    }

    // ---------------------------------------------------------------- reading what was done to the file

    private void ScheduleReload(string path)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _reloadPaths.Add(path);
        }

        _reloadTimer.Change(ReadDelay, Timeout.InfiniteTimeSpan);
    }

    private void RunReload()
    {
        if (_disposed)
        {
            return;
        }

        string[] paths;
        lock (_gate)
        {
            paths = [.. _reloadPaths];
            _reloadPaths.Clear();
        }

        try
        {
            // What an agent or a person did to the file is a change of the scene, which waits for the edit that is going on.
            _host.InvokeEdit(() =>
            {
                foreach (string path in paths)
                {
                    if (!_disposed)
                    {
                        Reconcile(path);
                    }
                }
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Reading the compositions of scene {Scene} again failed.", _scene.Id.Value);
        }
    }

    /// <summary>
    /// Reads the file of a composition again and brings the elements of the scene to it, when the file differs from what was last read or
    /// written.
    /// </summary>
    /// <remarks>Run it where the scene may be changed, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public HtmlCompositionChanges Reconcile(string path)
    {
        ThrowIfDisposed();
        string full = HtmlCompositionElements.Normalize(path);
        return ReconcileCore(full, force: false, historyName: "Reload HTML composition");
    }

    /// <summary>Reads every composition of the scene again, as <see cref="Reconcile"/> does one.</summary>
    public IReadOnlyList<HtmlCompositionChanges> ReconcileAll(bool force = false)
    {
        ThrowIfDisposed();
        var all = new List<HtmlCompositionChanges>();
        foreach (string path in Paths)
        {
            all.Add(ReconcileCore(path, force, historyName: "Reload HTML composition"));
        }

        return all;
    }

    private HtmlCompositionChanges ReconcileCore(string path, bool force, string? historyName)
    {
        Placement placement = EnsurePlacement(path);
        Rewatch(placement);
        if (!TryReadText(placement, out string text))
        {
            return HtmlCompositionChanges.None(path);
        }

        if (!force && string.Equals(placement.LastText, text, StringComparison.Ordinal))
        {
            return HtmlCompositionChanges.None(path);
        }

        return ReconcileText(placement, text, historyName);
    }

    private HtmlCompositionChanges ReconcileText(Placement placement, string text, string? historyName)
    {
        // The first time a file is read is not a change of it: the elements are what the person has just added or opened, and are
        // brought to the file as they stand, with no step of history.
        if (placement.LastText is null)
        {
            historyName = null;
        }

        HtmlCompositionChanges changes = HtmlCompositionChanges.None(placement.Path);
        void Apply() => changes = ApplyText(placement, text);
        if (historyName is null)
        {
            // What follows from the file, and from what the person did to it, is not a step of its own: undoing what they did
            // brings it back.
            using (HistoryReplay.Enter())
            {
                Apply();
            }
        }
        else
        {
            _host.Edit(Apply, historyName);
        }

        placement.LastText = text;
        if (!changes.IsEmpty || changes.LostAdditions.Count > 0)
        {
            lock (_gate)
            {
                _keptChanges.Add(changes);
                if (_keptChanges.Count > MaxKeptChanges)
                {
                    _keptChanges.RemoveAt(0);
                }
            }
        }

        if (changes.LostAdditions.Count > 0)
        {
            _host.Report(new HtmlCompositionReport(placement.Path, HtmlCompositionReportKind.ClipsRemoved, changes.LostAdditions));
        }

        return changes;
    }

    private HtmlCompositionChanges ApplyText(Placement placement, string text)
    {
        string path = placement.Path;
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
        List<HtmlCompositionElements.TiedElement> tied = HtmlCompositionElements.Find(_scene, path);
        var added = new List<string>();
        var removed = new List<string>();
        var updated = new List<string>();
        var lost = new List<HtmlRemovedClip>();

        Interlocked.Increment(ref _suppressed);
        try
        {
            var matched = new HashSet<Element>(ReferenceEqualityComparer.Instance);
            int pageLayer = tied.FirstOrDefault(t => t.Content == HtmlElementContent.Page)?.Element.ZIndex.Value ?? 0;
            Dictionary<string, DirtyKinds> dirty;
            lock (_gate)
            {
                dirty = new Dictionary<string, DirtyKinds>(placement.Dirty, StringComparer.Ordinal);
            }

            // The picture of each video, so that the sound that comes with it is put in a group with it, as the importer does.
            var pictures = new Dictionary<string, Element>(StringComparer.Ordinal);
            foreach (HtmlPlannedElement item in plan.Elements)
            {
                HtmlCompositionElements.TiedElement? existing = FindMatch(tied, item, matched);
                if (existing is null)
                {
                    Element created = HtmlCompositionElements.Create(plan, item);
                    created.ZIndex.Value += pageLayer;
                    if (_host.GetElementUri(created) is { } uri)
                    {
                        created.Uri = uri;
                    }

                    _scene.AddChild(created, ElementOverlapHandling.Allow, _host.AutoAdjustDuration);
                    added.Add(item.Role == HtmlElementRole.Page ? Path.GetFileNameWithoutExtension(path) : item.ClipId);
                    if (item.Clip is { Kind: HtmlClipKind.Video })
                    {
                        if (item.Role == HtmlElementRole.Clip)
                        {
                            pictures[item.ClipId] = created;
                        }
                        else if (item.Role == HtmlElementRole.Audio && pictures.TryGetValue(item.ClipId, out Element? picture))
                        {
                            _scene.Groups.Add(ImmutableHashSet.Create(picture.Id.Value, created.Id.Value));
                        }
                    }

                    continue;
                }

                matched.Add(existing.Element);
                if (item.Clip is { Kind: HtmlClipKind.Video } && item.Role == HtmlElementRole.Clip)
                {
                    pictures[item.ClipId] = existing.Element;
                }

                if (UpdateElement(placement, existing, item, plan, pageLayer, dirty.GetValueOrDefault(item.ClipId)))
                {
                    updated.Add(item.Role == HtmlElementRole.Page ? Path.GetFileNameWithoutExtension(path) : item.ClipId);
                }
            }

            placement.PageLength = plan.Elements[0].Length;

            foreach (HtmlCompositionElements.TiedElement gone in tied.Where(t => !matched.Contains(t.Element)))
            {
                string[] additions = DescribeAdditions(gone.Element);
                if (additions.Length > 0)
                {
                    lost.Add(new HtmlRemovedClip(gone.ClipId, gone.Element.Name.Value, additions));
                }

                _scene.RemoveElementsFromGroups([gone.Element.Id.Value]);
                _scene.RemoveChild(gone.Element);
                removed.Add(gone.ClipId.Length == 0 ? Path.GetFileNameWithoutExtension(path) : gone.ClipId);
            }

            SyncVariables(placement, plan.Variables, HtmlCompositionElements.Find(_scene, path));
            RememberRaw(placement, plan);
        }
        finally
        {
            Interlocked.Decrement(ref _suppressed);
        }

        return new HtmlCompositionChanges(path, added, removed, updated, lost, plan.Notes);
    }

    // The element that stands for what the plan asks for, or null: it holds the same clip, and holds what a clip of that kind holds.
    private static HtmlCompositionElements.TiedElement? FindMatch(
        List<HtmlCompositionElements.TiedElement> tied, HtmlPlannedElement item, HashSet<Element> matched)
    {
        foreach (HtmlCompositionElements.TiedElement candidate in tied)
        {
            if (matched.Contains(candidate.Element) || candidate.ClipId != item.ClipId)
            {
                continue;
            }

            bool fits = item.Role switch
            {
                HtmlElementRole.Page => candidate.Content == HtmlElementContent.Page,
                HtmlElementRole.Audio => candidate.Content == HtmlElementContent.Sound,
                _ => item.Clip!.Kind switch
                {
                    HtmlClipKind.Audio => candidate.Content == HtmlElementContent.Sound,
                    HtmlClipKind.Video => candidate.Content is HtmlElementContent.Video or HtmlElementContent.Drawn,
                    HtmlClipKind.Image => candidate.Content is HtmlElementContent.Image or HtmlElementContent.Drawn,
                    _ => candidate.Content == HtmlElementContent.Drawn,
                },
            };
            if (fits)
            {
                return candidate;
            }
        }

        return null;
    }

    private bool UpdateElement(
        Placement placement,
        HtmlCompositionElements.TiedElement existing,
        HtmlPlannedElement item,
        HtmlCompositionPlan plan,
        int pageLayer,
        DirtyKinds dirty)
    {
        Element element = existing.Element;
        bool changed = false;
        if (item.Role == HtmlElementRole.Page)
        {
            // The page element is the person's once it is made: it keeps the time they gave it, and goes on following the length
            // of the composition for as long as it has the length the composition last gave it.
            if (placement.PageLength is { } last && SameTime(element.Length.Value, last) && !SameTime(element.Length.Value, item.Length))
            {
                element.Length.Value = item.Length;
                changed = true;
            }

            return changed;
        }

        if (!dirty.HasFlag(DirtyKinds.Timing))
        {
            if (!SameTime(element.Start.Value, item.Start))
            {
                element.Start.Value = item.Start;
                changed = true;
            }

            if (!SameTime(element.Length.Value, item.Length))
            {
                element.Length.Value = item.Length;
                changed = true;
            }
        }

        // A layer is read from the file when what the file says of it has changed, and not because of what the other clips have made of it.
        if (!dirty.HasFlag(DirtyKinds.Layer) && item.Clip is { } clip && RawChanged(placement, clip, layerOnly: true))
        {
            int layer = pageLayer + item.Layer;
            if (element.ZIndex.Value != layer)
            {
                element.ZIndex.Value = layer;
                changed = true;
            }
        }

        if (!dirty.HasFlag(DirtyKinds.Media) && item.Clip is { } media && RawChanged(placement, media, layerOnly: false))
        {
            changed |= UpdateMedia(element, item, media, plan);
        }

        return changed;
    }

    private static bool UpdateMedia(Element element, HtmlPlannedElement item, HtmlClipInfo clip, HtmlCompositionPlan plan)
    {
        bool changed = false;
        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceVideo video when item.Role == HtmlElementRole.Clip:
                    changed |= SetIfDifferent(video.OffsetPosition, MediaTime.FromSeconds(clip.MediaStart ?? 0));
                    changed |= SetIfDifferent(video.Speed, (float)((clip.PlaybackRate is > 0 ? clip.PlaybackRate.Value : 1) * 100));
                    break;
                case Sound sound:
                    changed |= SetIfDifferent(sound.OffsetPosition, MediaTime.FromSeconds(clip.MediaStart ?? 0));
                    changed |= SetIfDifferent(sound.Speed, (float)((clip.PlaybackRate is > 0 ? clip.PlaybackRate.Value : 1) * 100));
                    if (item.Clip!.Kind == HtmlClipKind.Audio || clip.Volume is not null)
                    {
                        changed |= SetIfDifferent(sound.Gain, (float)((clip.Volume ?? 1) * 100));
                    }

                    break;
            }
        }

        return changed;
    }

    private static bool SetIfDifferent<T>(IProperty<T> property, T value)
    {
        if (EqualityComparer<T>.Default.Equals(property.Value, value))
        {
            return false;
        }

        property.Value = value;
        return true;
    }

    private static bool SameTime(MediaTime a, MediaTime b)
        => Math.Abs(a.Flicks - b.Flicks) <= (long)(Tolerance * MediaTime.FlicksPerSecond);

    private bool RawChanged(Placement placement, HtmlClipInfo clip, bool layerOnly)
    {
        if (!placement.Raw.TryGetValue(clip.Id, out ClipRaw previous))
        {
            return true;
        }

        ClipRaw now = ToRaw(clip);
        return layerOnly
            ? previous.TrackIndex != now.TrackIndex || previous.ZIndex != now.ZIndex
            : previous.Source != now.Source || previous.MediaStart != now.MediaStart
              || previous.PlaybackRate != now.PlaybackRate || previous.Volume != now.Volume;
    }

    private static ClipRaw ToRaw(HtmlClipInfo clip)
        => new(clip.TrackIndex, clip.ZIndex, clip.Source, clip.MediaStart, clip.PlaybackRate, clip.Volume);

    private static void RememberRaw(Placement placement, HtmlCompositionPlan plan)
    {
        placement.Raw.Clear();
        foreach (HtmlClipInfo clip in plan.Composition.Clips)
        {
            placement.Raw[clip.Id] = ToRaw(clip);
        }
    }

    private static void UpdateRaw(Placement placement, HtmlComposition composition, IEnumerable<string> ids)
    {
        foreach (string id in ids)
        {
            if (composition.Clips.FirstOrDefault(c => c.Id == id) is { } clip)
            {
                placement.Raw[id] = ToRaw(clip);
            }
        }
    }

    private void SyncVariables(
        Placement placement, IReadOnlyList<HtmlVariableDeclaration> declarations, List<HtmlCompositionElements.TiedElement> tied)
    {
        var newDefaults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration declaration in declarations)
        {
            if (declaration.Default is { } value)
            {
                newDefaults[declaration.Id] = value;
            }
        }

        foreach (HtmlClip clip in tied
                     .Where(t => t.Content is HtmlElementContent.Page or HtmlElementContent.Drawn)
                     .SelectMany(t => t.Element.Objects.OfType<HtmlClip>())
                     .Where(c => c.IsEnabled.Value))
        {
            // A variable whose value is still the default that the file had adopts the default it has now.
            foreach (HtmlVariable variable in clip.Variables.ToArray())
            {
                if (placement.Defaults.TryGetValue(variable.Name.Value, out JsonElement previous)
                    && newDefaults.TryGetValue(variable.Name.Value, out JsonElement now)
                    && !JsonEquals(previous, now)
                    && Matches(variable, previous))
                {
                    clip.Variables.Remove(variable);
                }
            }

            clip.SyncVariables(declarations, removeUndeclared: true);
        }

        placement.Defaults.Clear();
        foreach ((string id, JsonElement value) in newDefaults)
        {
            placement.Defaults[id] = value;
        }
    }

    private static bool JsonEquals(JsonElement a, JsonElement b) => a.GetRawText() == b.GetRawText();

    private static bool Matches(HtmlVariable variable, JsonElement declared)
    {
        if (!TryGetJson(variable, out JsonElement value))
        {
            return false;
        }

        return variable switch
        {
            HtmlNumberVariable => declared.ValueKind == JsonValueKind.Number && declared.TryGetDouble(out double d) && Math.Abs(d - value.GetDouble()) < 1e-6,
            HtmlBooleanVariable => declared.ValueKind is JsonValueKind.True or JsonValueKind.False && declared.GetBoolean() == value.GetBoolean(),
            HtmlColorVariable => declared.ValueKind == JsonValueKind.String && string.Equals(declared.GetString(), value.GetString(), StringComparison.OrdinalIgnoreCase),
            _ => declared.ValueKind == JsonValueKind.String ? declared.GetString() == value.GetString() : declared.GetRawText() == value.GetString(),
        };
    }

    // ---------------------------------------------------------------- what Beutl has added

    /// <summary>
    /// What an element has that its clip does not give it: more objects than the clip's own, a transition, markers, a track matte, or
    /// an effect, a transform, a blend, a transparency or an animation on what it draws. Empty for an element as it was made.
    /// </summary>
    internal static string[] DescribeAdditions(Element element)
    {
        var additions = new List<string>();
        int contentCount = 0;
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is HtmlClip { ClipId.Value: not null, IsEnabled.Value: false })
            {
                // The clip beside media that ties the element to its file.
                continue;
            }

            if (contentCount++ > 0)
            {
                additions.Add(obj.GetType().Name);
                continue;
            }

            additions.AddRange(DescribeProperties(obj));
        }

        if (element.EnterTransition.Value is not null || element.ExitTransition.Value is not null)
        {
            additions.Add("Transition");
        }

        if (element.Markers.Count > 0)
        {
            additions.Add("Markers");
        }

        if (element.MatteMode.Value != Beutl.Graphics.MatteMode.None)
        {
            additions.Add("TrackMatte");
        }

        return [.. additions];
    }

    private static List<string> DescribeProperties(EngineObject obj)
    {
        // What a clip is made with, and what the element gives the objects it holds (its time and layer): not additions.
        HashSet<string> own =
        [
            "Source", "ClipId", "Width", "Height", "Variables", "IsEnabled", "OffsetPosition", "Speed", "Gain", "Id", "Name",
            "Start", "Duration", "ZIndex",
        ];
        var found = new List<string>();
        JsonObject json;
        JsonObject baseline;
        try
        {
            json = CoreSerializer.SerializeToJsonObject(obj);
            baseline = CoreSerializer.SerializeToJsonObject((ICoreSerializable)Activator.CreateInstance(obj.GetType())!);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or JsonException or MissingMethodException
                                       or System.Reflection.TargetInvocationException or InvalidCastException)
        {
            // An object that cannot be compared with a new one says nothing of what was added to it.
            return found;
        }

        foreach ((string key, JsonNode? value) in json)
        {
            if (own.Contains(key))
            {
                continue;
            }

            // The ids of what an object holds are new for every object that is made, and are no change.
            if (!JsonNode.DeepEquals(WithoutIds(value), WithoutIds(baseline[key])))
            {
                found.Add($"{obj.GetType().Name}.{key}");
            }
        }

        return found;
    }

    private static JsonNode? WithoutIds(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach ((string key, JsonNode? value) in obj)
                {
                    if (key != "Id")
                    {
                        copy[key] = WithoutIds(value);
                    }
                }

                return copy;
            case JsonArray array:
                var items = new JsonArray();
                foreach (JsonNode? item in array)
                {
                    items.Add(WithoutIds(item));
                }

                return items;
            default:
                return node?.DeepClone();
        }
    }
}
