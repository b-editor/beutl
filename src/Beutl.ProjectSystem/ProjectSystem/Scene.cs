using System.Collections;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.ProjectSystem;

// 要素を配置するとき、重なる部分の処理を定義します。
// 複数のフラグがある場合、
// 最初に長さを調整しようとします。
// 長さが0以下になる場合、開始位置を調整します。
// それでも、長さが0以下になる場合、もともとの長さでZIndexを変更します。
[Flags]
public enum ElementOverlapHandling
{
    ThrowException = 0,

    Length = 1,

    Start = 1 << 1,

    // 空いている、ZIndexに配置します
    ZIndex = 1 << 2,

    Auto = Length | Start | ZIndex,

    Allow = 1 << 3
}

public partial class Scene : ProjectItem, INotifyEdited, IFrameRateSource, IMarkerSource, IBeatGridSource
{
    private readonly List<string> _includeElements = ["**/*.belm"];
    private readonly ElementPatternSet _excludeElements = new();
    private readonly SceneRecovery _recovery;
    private SceneElementIndex? _elementIndex;
    private readonly object _elementIndexLock = new();
    private readonly HashSet<Element> _transitionElements = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Element> _markerFollowers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Element> _beatFollowers = new(ReferenceEqualityComparer.Instance);
    private Element? _updatingFollowStart;
    // Element id to its first group, built on the first lookup. Only the document's thread reads the groups,
    // so unlike the element index it needs no lock.
    private Dictionary<Guid, ImmutableHashSet<Guid>>? _groupByElement;
    // The markers' names and times for expressions, which read them while rendering. The document's thread replaces the
    // whole lookup after every change to a marker.
    private Dictionary<string, MediaTime> _markerTimes = new(StringComparer.Ordinal);
    // The beat grid's length of a beat and offset for expressions, replaced whole when Bpm or BeatOffset changes.
    private BeatGridSnapshot _beatGrid = new(60d / DefaultBpm, MediaTime.Zero);
    // Set once an expression has read a marker or the beat grid. From then on a change of either changes what the scene
    // draws.
    private int _timingRead;

    public Scene()
        : this(1920, 1080, string.Empty)
    {
    }

    public Scene(int width, int height, string name)
    {
        _recovery = new SceneRecovery(this);
        Duration.Value = MediaTime.FromSeconds(300);
        ScanProperties<Scene>();
        FrameSize.Value = new PixelSize(width, height);
        Children.CollectionChanged += (_, e) => ApplyToElementIndex(e);
        Children.CollectionChanged += Children_CollectionChanged;
        Children.Attached += item =>
        {
            item.Edited += OnElementEdited;
            UpdateTransitionElement(item);
            UpdateGroupElement(item);
            IndexElementFollower(item);
            // An Element whose start was written before it was added, such as one read from a file, the second half of a
            // split or a pasted clip, stays there and follows from there; one whose start was never set goes to its anchor.
            // A scene reads its beat grid and markers before its Elements, so a saved start is measured from them.
            if (item.TakeMoveOutsideScene())
            {
                if (_readFollowers is not null && (item.FollowMarker.Value is not null || item.FollowBeat.Value is not null))
                    _readFollowers.Add(item);
                else
                    UpdateElementFollowOffset(item);
            }
            else
                UpdateElementFollowStart(item);
        };
        Children.Detached += item =>
        {
            item.Edited -= OnElementEdited;
            lock (_elementIndexLock) _transitionElements.Remove(item);
            UpdateGroupElement(item, isInScene: false);
            _markerFollowers.Remove(item);
            _beatFollowers.Remove(item);
        };
        Inputs.Attached += input => input.Edited += OnInputEdited;
        Inputs.Detached += input => input.Edited -= OnInputEdited;
        Inputs.CollectionChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        Edited += (_, _) => { lock (_elementIndexLock) _elementIndex?.InvalidateTransitions(); };
        // An added group is applied to the lookup as it arrives, so the groups a split adds after every cut do
        // not rebuild it. Any other change drops it until the next lookup.
        Markers.Attached += OnMarkerAttached;
        Markers.Detached += OnMarkerDetached;
        Markers.CollectionChanged += (_, _) => OnMarkersChanged();
        Bpm.ValueChanged += (_, _) => OnBeatGridChanged();
        BeatOffset.ValueChanged += (_, _) => OnBeatGridChanged();
        Groups.Attached += OnGroupAttached;
        Groups.CollectionChanged += (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Add) _groupByElement = null;
        };
        Layers.CollectionChanged += Layers_CollectionChanged;
        Layers.Attached += OnLayerAttached;
        Layers.Detached += OnLayerDetached;
        Name.Value = name;
    }

    internal SceneRecovery Recovery => _recovery;

    internal SceneElementIndex ElementIndex
    {
        get
        {
            lock (_elementIndexLock)
            {
                return _elementIndex ??= new SceneElementIndex(Children);
            }
        }
    }

    internal bool HasTransitions
    {
        get { lock (_elementIndexLock) return _transitionElements.Count > 0; }
    }

    internal void UpdateElementIndex(Element element)
    {
        lock (_elementIndexLock) _elementIndex?.Update(element);
        NotifyGroupElementChanged(element);
    }

    // Appending keeps the scene order of the other elements, so adding clips one by one with a placement check for
    // each does not rebuild the index every time. Anything else gets a new one on demand: a renderer between a query
    // and a sort still needs the elements it found in the instance it holds, even after they are removed.
    private void ApplyToElementIndex(NotifyCollectionChangedEventArgs e)
    {
        lock (_elementIndexLock)
        {
            if (_elementIndex is not { } index) return;

            if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex + e.NewItems!.Count == Children.Count)
            {
                foreach (Element element in e.NewItems) index.Append(element);
            }
            else
            {
                _elementIndex = null;
            }
        }
    }

    internal void UpdateTransitionElement(Element element)
    {
        lock (_elementIndexLock)
        {
            if (element.EnterTransition.Value is not null || element.ExitTransition.Value is not null)
                _transitionElements.Add(element);
            else
                _transitionElements.Remove(element);
            _elementIndex?.InvalidateTransitions();
        }
    }

    public event EventHandler? Edited;

    public IProperty<PixelSize> FrameSize { get; } = Property.CreateValue<PixelSize>(default);

    // A whole number such as 30 or a fraction such as 30000/1001.
    [Display(Name = nameof(Strings.FrameRate), ResourceType = typeof(Strings))]
    public IProperty<Rational> FrameRate { get; } = Property.CreateValue(IFrameRateSource.DefaultFrameRate);

    [Display(Name = nameof(Strings.SampleRate), ResourceType = typeof(Strings))]
    public IProperty<int> SampleRate { get; } = Property.CreateValue(44100);

    [Display(Name = nameof(Strings.AudioChannels), ResourceType = typeof(Strings))]
    public IProperty<SpeakerLayout> ChannelLayout { get; } = Property.CreateValue(SpeakerLayout.Stereo);

    // The beat grid's tempo in beats per minute. The timeline draws the grid from it, drags snap to it, and expressions
    // read it with Beat(n).
    [Display(Name = nameof(Strings.BpmValue), ResourceType = typeof(Strings))]
    public IProperty<double> Bpm { get; } = new ValueOnlyProperty<double>(DefaultBpm)
    {
        Coerce = static (_, value) => double.IsFinite(value) ? Math.Clamp(value, MinBpm, MaxBpm) : DefaultBpm
    };

    // How many parts the grid divides each beat into.
    [Display(Name = nameof(Strings.BeatSubdivisions), ResourceType = typeof(Strings))]
    public IProperty<int> BeatSubdivisions { get; } = new ValueOnlyProperty<int>(DefaultBeatSubdivisions)
    {
        Coerce = static (_, value) => Math.Clamp(value, 1, MaxBeatSubdivisions)
    };

    // Where beat 0 of the grid lies on the timeline.
    [Display(Name = nameof(Strings.BpmOffset), ResourceType = typeof(Strings))]
    public IProperty<MediaTime> BeatOffset { get; } = new ValueOnlyProperty<MediaTime>(MediaTime.Zero) { Coerce = static (_, value) => NotNegative(value) };

    internal const double DefaultBpm = 120;
    internal const int DefaultBeatSubdivisions = 4;
    internal const double MinBpm = 1;
    internal const double MaxBpm = 999;
    internal const int MaxBeatSubdivisions = 8;

    // Whether the scene's file had a beat grid other than the defaults. Before scenes saved one, the editor kept it in its
    // view state.
    internal bool HasSavedBeatGrid { get; private set; }

    // The rate GetFrameRate gives: the scene's when it is positive, or 30.
    internal static Rational ReadFrameRate(Scene? scene)
        => scene is not null ? IFrameRateSource.Normalize(scene.FrameRate.Value) : IFrameRateSource.DefaultFrameRate;

    Rational IFrameRateSource.GetFrameRate() => ReadFrameRate(this);

    // Whether an expression has read a marker or the beat grid, so that moving, renaming, adding or removing a marker, or a
    // new tempo or offset, changes frames.
    internal bool TimingAffectsRender => Volatile.Read(ref _timingRead) != 0;

    bool IMarkerSource.TryGetMarkerTime(string name, out MediaTime time)
    {
        // Each side writes one field and then reads the other, so both writes are full fences: either this read sees the
        // new markers or OnMarkersChanged sees the latch and raises Edited.
        Interlocked.Exchange(ref _timingRead, 1);
        return TryGetMarkerTime(name, out time);
    }

    internal bool TryGetMarkerTime(string name, out MediaTime time)
        => Volatile.Read(ref _markerTimes).TryGetValue(name, out time);

    internal string[] GetMarkerNamesInTimeOrder()
        => [.. Volatile.Read(ref _markerTimes).OrderBy(pair => pair.Value).Select(pair => pair.Key)];

    private void OnMarkerAttached(SceneMarker marker)
    {
        marker.Time.ValueChanged += OnMarkerTimeChanged;
        marker.Name.ValueChanged += OnMarkerNameChanged;
    }

    private void OnMarkerDetached(SceneMarker marker)
    {
        marker.Time.ValueChanged -= OnMarkerTimeChanged;
        marker.Name.ValueChanged -= OnMarkerNameChanged;
    }

    private void OnMarkerTimeChanged(object? sender, PropertyValueChangedEventArgs<MediaTime> e) => OnMarkersChanged();

    private void OnMarkerNameChanged(object? sender, PropertyValueChangedEventArgs<string> e) => OnMarkersChanged();

    // A follower moving raises its own Edited. Invalidate other frames only if an expression reads scene timing.
    private void OnMarkersChanged()
    {
        var markerTimes = new Dictionary<string, MediaTime>(StringComparer.Ordinal);
        foreach (SceneMarker marker in Markers)
        {
            if (marker.Name.Value is { } name && (!markerTimes.TryGetValue(name, out MediaTime time) || marker.Time.Value < time))
                markerTimes[name] = marker.Time.Value;
        }

        Interlocked.Exchange(ref _markerTimes, markerTimes);
        foreach (Element element in _markerFollowers)
            UpdateElementFollowStart(element);
        if (TimingAffectsRender)
        {
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    bool IBeatGridSource.TryGetBeatTime(double beat, out MediaTime time)
    {
        // A full fence on each side, as for the markers.
        Interlocked.Exchange(ref _timingRead, 1);
        return TryGetBeatTime(beat, out time);
    }

    internal bool TryGetBeatTime(double beat, out MediaTime time)
    {
        BeatGridSnapshot grid = Volatile.Read(ref _beatGrid);
        double seconds = grid.Offset.ToSeconds() + beat * grid.SecondsPerBeat;
        time = default;
        if (!double.IsFinite(seconds)) return false;

        try
        {
            time = MediaTime.FromSeconds(seconds);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private void OnBeatGridChanged()
    {
        Interlocked.Exchange(ref _beatGrid, new BeatGridSnapshot(60d / Bpm.Value, BeatOffset.Value));
        foreach (Element element in _beatFollowers)
            UpdateElementFollowStart(element);
        if (TimingAffectsRender)
        {
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed record BeatGridSnapshot(double SecondsPerBeat, MediaTime Offset);

    internal double GetNearestBeat(MediaTime time)
    {
        BeatGridSnapshot grid = Volatile.Read(ref _beatGrid);
        int subdivisions = BeatSubdivisions.Value;
        double beat = (time.ToSeconds() - grid.Offset.ToSeconds()) / grid.SecondsPerBeat;
        return Math.Round(beat * subdivisions, MidpointRounding.AwayFromZero) / subdivisions;
    }

    internal Dictionary<Element, MediaTime> CaptureFollowerStarts()
        => _markerFollowers.Concat(_beatFollowers).ToDictionary<Element, Element, MediaTime>(
            element => element, element => element.Start.Value, ReferenceEqualityComparer.Instance);

    internal void UpdateElementFollowTarget(Element element)
    {
        IndexElementFollower(element);
        UpdateElementFollowStart(element);
    }

    private void IndexElementFollower(Element element)
    {
        if (element.FollowMarker.Value is not null)
            _markerFollowers.Add(element);
        else
            _markerFollowers.Remove(element);

        if (element.FollowBeat.Value is not null)
            _beatFollowers.Add(element);
        else
            _beatFollowers.Remove(element);
    }

    internal void UpdateElementFollowStart(Element element)
    {
        // History restores the recorded Start and FollowOffset, even if the anchor is restored later in the transaction.
        if (HistoryReplay.IsReplaying || !TryGetFollowTime(element, out MediaTime time)) return;

        var start = new MediaTime((long)Int128.Clamp((Int128)time.Flicks + element.FollowOffset.Value.Flicks, 0, long.MaxValue));
        MediaTime delta = start - element.Start.Value;
        if (delta == MediaTime.Zero) return;

        HashSet<Element> contents = FindContentsFollowing(element);
        // The group stops where the first of it would start before zero.
        foreach (Element item in contents)
        {
            if (delta < -item.Start.Value) delta = -item.Start.Value;
        }

        Element? previous = _updatingFollowStart;
        _updatingFollowStart = element;
        try
        {
            element.Start.Value += delta;
        }
        finally
        {
            _updatingFollowStart = previous;
        }

        foreach (Element item in contents)
            item.Start.Value += delta;
    }

    // What is in a group goes along, but for what follows a marker or a beat itself, with all that is in that.
    private HashSet<Element> FindContentsFollowing(Element element)
    {
        HashSet<Element> contents = IncludeGroupContents([element]);
        contents.Remove(element);
        contents.ExceptWith(IncludeGroupContents(
            [.. contents.Where(item => item.FollowMarker.Value is not null || item.FollowBeat.Value is not null)]));
        return contents;
    }

    // The followers read with the scene, measured once all of its elements are there.
    private List<Element>? _readFollowers;

    private void ReadElements(Action read)
    {
        List<Element> followers = _readFollowers = [];
        try
        {
            read();
        }
        finally
        {
            _readFollowers = null;
            foreach (Element element in followers)
            {
                if (ReferenceEquals(element.HierarchicalParent, this) && !IsStoppedByContents(element))
                    UpdateElementFollowOffset(element);
            }
        }
    }

    // Whether a group was saved where its content stopped it from moving before zero. Its offset then still leads further back.
    private bool IsStoppedByContents(Element element)
    {
        if (GroupElement.Of(element) is null || !TryGetFollowTime(element, out MediaTime time)) return false;

        Int128 target = Int128.Clamp((Int128)time.Flicks + element.FollowOffset.Value.Flicks, 0, long.MaxValue);
        return target < element.Start.Value.Flicks
            && FindContentsFollowing(element).Any(static item => item.Start.Value == MediaTime.Zero);
    }

    internal void UpdateElementFollowOffset(Element element)
    {
        if (!ReferenceEquals(_updatingFollowStart, element) && !HistoryReplay.IsReplaying && TryGetFollowTime(element, out MediaTime time))
        {
            Int128 offset = (Int128)element.Start.Value.Flicks - time.Flicks;
            element.FollowOffset.Value = new MediaTime((long)Int128.Clamp(offset, long.MinValue, long.MaxValue));
        }
    }

    private bool TryGetFollowTime(Element element, out MediaTime time)
    {
        if (element.FollowMarker.Value is { } marker) return TryGetMarkerTime(marker, out time);
        if (element.FollowBeat.Value is { } beat) return TryGetBeatTime(beat, out time);
        time = default;
        return false;
    }

    // The values the scene's properties can link to. Serialize writes them only when there are any, so other scenes' files
    // stay as they were.
    [NotAutoSerialized]
    public IListProperty<SceneInput> Inputs { get; } = new ListProperty<SceneInput> { AffectsRender = false };

    // Serialize and Deserialize write and read the elements, groups and markers themselves.
    [NotAutoSerialized]
    public IListProperty<Element> Children { get; } = new ListProperty<Element> { AffectsRender = false };

    [Display(Name = nameof(Strings.StartTime), ResourceType = typeof(Strings))]
    public IProperty<MediaTime> Start { get; } = new ValueOnlyProperty<MediaTime>(MediaTime.Zero) { Coerce = static (_, value) => NotNegative(value) };

    [Display(Name = nameof(Strings.DurationTime), ResourceType = typeof(Strings))]
    public IProperty<MediaTime> Duration { get; } = new ValueOnlyProperty<MediaTime>(MediaTime.Zero) { Coerce = static (_, value) => NotNegative(value) };

    // The volume of everything in the scene together.
    [Display(Name = nameof(Strings.MasterVolume), ResourceType = typeof(Strings))]
    [Unit(PropertyUnit.Percent)]
    public IProperty<float> MasterVolume { get; } = new ValueOnlyProperty<float>(100f) { Coerce = static (_, value) => value > 0 ? value : 0 };

    // What the mix is multiplied by.
    internal float MasterGain => MasterVolume.Value / 100f;

    // The elements linked with each other, which are selected, moved and deleted together. GroupElements are the groups
    // that hold others.
    [NotAutoSerialized]
    public IListProperty<ImmutableHashSet<Guid>> Groups { get; } = new ListProperty<ImmutableHashSet<Guid>> { AffectsRender = false };

    public IListProperty<TimelineLayer> Layers { get; } = new ListProperty<TimelineLayer> { AffectsRender = false };

    [NotAutoSerialized]
    public IListProperty<SceneMarker> Markers { get; } = new ListProperty<SceneMarker> { AffectsRender = false };

    // Layers is saved before Id and Name, where its CoreProperty form was, and Deserialize reads it.
    internal override bool IsBaseField(IProperty property) => ReferenceEquals(property, Layers) || base.IsBaseField(property);

    private static MediaTime NotNegative(MediaTime value) => value < MediaTime.Zero ? MediaTime.Zero : value;

    public MediaTime ToWindowTime(MediaTime sceneTime) => sceneTime - Start.Value;

    public MediaTime FromWindowTime(MediaTime windowTime) => windowTime + Start.Value;

    private static readonly HashSet<int> s_emptyLockedLayers = [];
    private HashSet<int>? _lockedLayers;

    public bool IsLayerLocked(int zIndex)
    {
        HashSet<int>? locked = _lockedLayers;
        if (locked is null)
        {
            HashSet<int>? built = null;
            foreach (TimelineLayer layer in Layers)
            {
                if (layer.IsLocked.Value)
                {
                    built ??= [];
                    built.Add(layer.ZIndex.Value);
                }
            }

            locked = built ?? s_emptyLockedLayers;
            _lockedLayers = locked;
        }

        return locked.Count > 0 && locked.Contains(zIndex);
    }

    // Editor-only lock: an element cannot be edited when it, its layer or a group that holds it is
    // locked, or while recovery keeps its original file because part of it could not be loaded.
    // Saving would not write such edits.
    public bool IsElementLocked(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return IsElementLockedByUser(element) || element.IsRecoveryProtected;
    }

    // The element's own lock, its layer's or a group's, without recovery protection. Removing an element
    // checks only these, so an element whose file recovery keeps can still be deleted.
    internal bool IsElementLockedByUser(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.IsLocked.Value || IsLayerLocked(element.ZIndex.Value)
               || IsInLockedGroup(element);
    }

    // Prunes ids from every group and disbands any group left with fewer than two
    // members. Returns true if any group changed.
    public bool RemoveElementsFromGroups(IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return ElementGroups.RemoveIds(Groups, ids);
    }

    // The first group holding the element, as a scan from the start would find it, without scanning the groups
    // for every element looked up.
    internal ImmutableHashSet<Guid>? FindGroup(Guid elementId)
    {
        if (_groupByElement is null)
        {
            var index = new Dictionary<Guid, ImmutableHashSet<Guid>>();
            foreach (ImmutableHashSet<Guid> group in Groups)
            {
                foreach (Guid id in group) index.TryAdd(id, group);
            }

            _groupByElement = index;
        }

        return _groupByElement.GetValueOrDefault(elementId);
    }

    private void OnGroupAttached(ImmutableHashSet<Guid> group)
    {
        if (_groupByElement is not { } index) return;

        foreach (Guid id in group)
        {
            // Already in another group: rebuild, so that the first of its groups stays the one found.
            if (!index.TryAdd(id, group))
            {
                _groupByElement = null;
                return;
            }
        }
    }

    // Expects element.Uri to be set.
    public void AddChild(Element element, ElementOverlapHandling overlapHandling, bool autoAdjustDuration)
    {
        ArgumentNullException.ThrowIfNull(element);

        AddChildCore(element, overlapHandling, autoAdjustDuration);
    }

    public void RemoveChild(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);

        // The element keeps its ZIndex. The history does not see a write made after the element leaves
        // Children, so undoing the removal would bring the element back on the written layer.
        Children.Remove(element);
    }

    public void MoveChild(int zIndex, MediaTime start, MediaTime length, Element element, bool autoAdjustDuration)
    {
        ArgumentNullException.ThrowIfNull(element);

        if (start < MediaTime.Zero)
            throw new ArgumentOutOfRangeException(nameof(start));

        if (length <= MediaTime.Zero)
            throw new ArgumentOutOfRangeException(nameof(length));

        MoveChildCore(zIndex, start, length, element, autoAdjustDuration);
    }

    public void MoveChildren(int deltaIndex, MediaTime deltaStart, Element[] elements, bool autoAdjustDuration)
    {
        if (elements.Length < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(elements));
        }

        MoveChildrenCore(elements, deltaIndex, deltaStart, fitAroundConflicts: true, autoAdjustDuration);
    }

    private void Children_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ImmutableArray<TimeRange>.Builder affectedRange
            = ImmutableArray.CreateBuilder<TimeRange>(Math.Max(e.OldItems?.Count ?? 0, e.NewItems?.Count ?? 0));

        // Exclude patterns are relative to the scene's directory like Deserialize's, or a removed element comes back.
        string? dirPath = Uri is { IsFile: true } sceneUri
            ? Path.GetDirectoryName(sceneUri.LocalPath)
            : null;
        if (e.Action == NotifyCollectionChangedAction.Remove
            && e.OldItems != null)
        {
            foreach (Element item in e.OldItems.OfType<Element>())
            {
                if (TryGetStoredElementPattern(dirPath, item, out string? rel))
                {
                    // A previous save may still be creating the file. Record the removal now;
                    // saving prunes the exclusion once the file has actually been deleted.
                    _excludeElements.Add(rel);
                }

                affectedRange.Add(item.Range);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Add
                 && e.NewItems != null)
        {
            foreach (Element item in e.NewItems.OfType<Element>())
            {
                if (TryGetStoredElementPattern(dirPath, item, out string? rel))
                {
                    // Undo/Redo can reattach an element before auto-save recreates its file.
                    RemoveExclusions(dirPath!, rel);
                }

                affectedRange.Add(item.Range);
            }
        }

        // A transition draws the elements at a boundary past their own ranges, so a clip that arrives at or leaves a
        // boundary changes the frames of the transition there too, as moving it does.
        IList? changed = e.Action switch
        {
            NotifyCollectionChangedAction.Add => e.NewItems,
            NotifyCollectionChangedAction.Remove => e.OldItems,
            _ => null,
        };
        if (changed != null && HasTransitions)
        {
            var regions = new HashSet<TimeRange>(affectedRange);
            foreach (Element item in changed.OfType<Element>())
            {
                foreach (TimeRange region in ElementTransitions.GetRegionsNear(this, item.Range, item.ZIndex.Value))
                {
                    if (regions.Add(region)) affectedRange.Add(region);
                }
            }
        }

        Edited?.Invoke(this, new ElementEditedEventArgs { AffectedRange = affectedRange.DrainToImmutable() });
    }

    // The file-backed element's path relative to the scene directory, even before it is written.
    private static bool TryGetStoredElementPattern(
        string? dirPath,
        Element item,
        [NotNullWhen(true)] out string? pattern)
    {
        if (dirPath is not null && item.Uri is { IsFile: true } itemUri)
        {
            pattern = NormalizeElementPattern(
                Path.GetRelativePath(dirPath, itemUri.LocalPath));
            return true;
        }

        pattern = null;
        return false;
    }

    // Drops the exclusions that name the element file at path, in any spelling.
    private void RemoveExclusions(string dirPath, string path)
        => _excludeElements.RemoveAll(Path.GetFileName(path), pattern => AreSameElementPaths(dirPath, pattern, path));

    private void Layers_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _lockedLayers = null;
        // Only a layer that carries a compositional flag changes the rendered
        // output when added/removed; a default or lock-only model (materialized
        // or pruned by a lock toggle) is editor-only, mirroring OnLayerPropertyChanged.
        if (AnyCompositionalLayer(e.NewItems) || AnyCompositionalLayer(e.OldItems))
        {
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool AnyCompositionalLayer(System.Collections.IList? items)
    {
        if (items is null) return false;
        foreach (object? item in items)
        {
            if (item is TimelineLayer { IsVideoMuted.Value: true } or TimelineLayer { IsAudioMuted.Value: true }
                or TimelineLayer { IsSolo.Value: true })
            {
                return true;
            }
        }

        return false;
    }

    private void OnLayerAttached(TimelineLayer layer)
    {
        _lockedLayers = null;
        layer.IsVideoMuted.ValueChanged += OnLayerFlagChanged;
        layer.IsAudioMuted.ValueChanged += OnLayerFlagChanged;
        layer.IsSolo.ValueChanged += OnLayerFlagChanged;
        layer.IsLocked.ValueChanged += OnLayerLockChanged;
        layer.ZIndex.ValueChanged += OnLayerZIndexChanged;
    }

    private void OnLayerDetached(TimelineLayer layer)
    {
        _lockedLayers = null;
        layer.IsVideoMuted.ValueChanged -= OnLayerFlagChanged;
        layer.IsAudioMuted.ValueChanged -= OnLayerFlagChanged;
        layer.IsSolo.ValueChanged -= OnLayerFlagChanged;
        layer.IsLocked.ValueChanged -= OnLayerLockChanged;
        layer.ZIndex.ValueChanged -= OnLayerZIndexChanged;
    }

    // Edited triggers a preview re-render; Name/Color/IsLocked are editor-only
    // and must not. ZIndex retargets existing mute/solo flags, so it counts.
    private void OnLayerFlagChanged(object? sender, PropertyValueChangedEventArgs<bool> e)
        => Edited?.Invoke(e.Property.GetOwnerObject(), EventArgs.Empty);

    private void OnLayerLockChanged(object? sender, PropertyValueChangedEventArgs<bool> e)
        => _lockedLayers = null;

    private void OnLayerZIndexChanged(object? sender, PropertyValueChangedEventArgs<int> e)
    {
        _lockedLayers = null;
        Edited?.Invoke(e.Property.GetOwnerObject(), EventArgs.Empty);
    }

    private void OnElementEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(sender, e);
    }

    private void OnInputEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(sender, e);
    }
}
