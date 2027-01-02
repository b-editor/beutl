using System.Collections.Immutable;
using System.Collections.Specialized;
using System.ComponentModel.DataAnnotations;
using Beutl.Collections;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Transitions;
using Beutl.JsonConverters;
using Beutl.Language;
using Beutl.Media;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

// A Beutl 1.x element kept its operators and its node tree under these keys. The migration reads them, and a 2.x
// element drops them rather than keeping them as unknown members.
[DroppedMembers("Operation", "UseNode", "NodeTree")]
public partial class Element : Hierarchical, INotifyEdited, ICutClip
{
    public Element()
    {
        ScanProperties<Element>();
        Start.ValueChanged += (_, e) =>
        {
            if (HierarchicalParent is Scene scene)
                scene.UpdateElementFollowOffset(this);
            else if (!HistoryReplay.IsReplaying)
                _movedOutsideScene = true;
            OnRangeChanged(new TimeRange(e.OldValue, Length.Value));
        };
        Length.ValueChanged += (_, e) => OnRangeChanged(new TimeRange(Start.Value, e.OldValue));
        FollowMarker.ValueChanged += (_, e) =>
        {
            if (e.NewValue is not null && !HistoryReplay.IsReplaying)
                FollowBeat.Value = null;
            (HierarchicalParent as Scene)?.UpdateElementFollowTarget(this);
        };
        FollowBeat.ValueChanged += (_, e) =>
        {
            if (e.NewValue is not null && !HistoryReplay.IsReplaying)
                FollowMarker.Value = null;
            (HierarchicalParent as Scene)?.UpdateElementFollowTarget(this);
        };
        FollowOffset.ValueChanged += (_, _) => (HierarchicalParent as Scene)?.UpdateElementFollowStart(this);
        ZIndex.ValueChanged += (_, _) =>
        {
            (HierarchicalParent as Scene)?.UpdateElementIndex(this);
            foreach (EngineObject obj in Objects)
            {
                obj.ZIndex.Value = ZIndex.Value;
            }

            Edited?.Invoke(this, EventArgs.Empty);
        };
        IsEnabled.ValueChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        IsLocked.ValueChanged += (_, _) => (HierarchicalParent as Scene)?.NotifyGroupElementChanged(this);
        MatteSourceKind.ValueChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        MatteSourceZIndex.ValueChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        MatteMode.ValueChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        IsVisibleInOutput.ValueChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        UncutOffset.ValueChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        UncutLength.ValueChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        EnterTransition.ValueChanged += (_, e) => OnTransitionChanged(e);
        ExitTransition.ValueChanged += (_, e) => OnTransitionChanged(e);
        Objects.Attached += OnObjectAttached;
        Objects.Detached += OnObjectDetached;
        Objects.CollectionChanged += OnObjectsCollectionChanged;
    }

    public event EventHandler? Edited;

    [Display(Name = nameof(Strings.StartTime), ResourceType = typeof(Strings))]
    public IProperty<MediaTime> Start { get; } = Property.CreateValue(MediaTime.Zero);

    // Set when Start is written while the Element is in no scene: a file or document read into it, the second half of a
    // split, a pasted copy. The scene it joins keeps that start and measures the follow offset from it, so a start saved by
    // a version that does not know following survives, and so does a copy's place in another scene.
    private bool _movedOutsideScene;

    public IProperty<string?> FollowMarker { get; } = Property.CreateValue<string?>(null);

    public IProperty<double?> FollowBeat { get; } = Property.CreateValue<double?>(null);

    public IProperty<MediaTime> FollowOffset { get; } = Property.CreateValue(MediaTime.Zero);

    [Display(Name = nameof(Strings.DurationTime), ResourceType = typeof(Strings))]
    public IProperty<MediaTime> Length { get; } = Property.CreateValue(MediaTime.Zero);

    public IProperty<int> ZIndex { get; } = Property.CreateValue(0);

    [Display(Name = nameof(Strings.ElementAccentColor), ResourceType = typeof(Strings))]
    public IProperty<Color> AccentColor { get; } = Property.CreateValue(Colors.Teal);

    [Display(Name = nameof(Strings.EnableElement), ResourceType = typeof(Strings))]
    public IProperty<bool> IsEnabled { get; } = Property.CreateValue(true);

    [Display(Name = nameof(Strings.MatteSource), ResourceType = typeof(Strings))]
    public IProperty<MatteSourceKind> MatteSourceKind { get; } = Property.CreateValue(ProjectSystem.MatteSourceKind.Above);

    /// <summary>The explicit source layer, used when MatteSourceKind is Layer.</summary>
    public IProperty<int?> MatteSourceZIndex { get; } = Property.CreateValue<int?>(null);

    [Display(Name = nameof(Strings.TrackMatte), ResourceType = typeof(Strings))]
    public IProperty<MatteMode> MatteMode { get; } = Property.CreateValue(Graphics.MatteMode.None);

    internal bool HasTrackMatte => MatteMode.Value != Graphics.MatteMode.None
        && (MatteSourceKind.Value != ProjectSystem.MatteSourceKind.Layer || MatteSourceZIndex.Value.HasValue);

    /// <summary>Whether to draw this element in the scene. Hidden elements can still supply a matte.</summary>
    [Display(Name = nameof(Strings.IsVisibleInOutput), ResourceType = typeof(Strings))]
    public IProperty<bool> IsVisibleInOutput { get; } = Property.CreateValue(true);

    // Editor-only; does not affect composition. Timeline and property editors refuse
    // edits when this is true or its TimelineLayer.IsLocked is.
    [Display(Name = nameof(Strings.Lock), ResourceType = typeof(Strings))]
    public IProperty<bool> IsLocked { get; } = Property.CreateValue(false);

    // Serialize and Deserialize write and read the objects and transitions themselves.
    [NotAutoSerialized]
    public IListProperty<EngineObject> Objects { get; } = new ListProperty<EngineObject> { AffectsRender = false };

    /// <summary>
    /// Gets or sets this element's side of the transition at its start: how it blends in from the adjacent
    /// element before it on the same layer, or from nothing when there is none.
    /// </summary>
    [NotAutoSerialized]
    [Display(Name = nameof(Strings.EnterTransition), ResourceType = typeof(Strings))]
    public IProperty<ClipTransition?> EnterTransition { get; } = Property.CreateValue<ClipTransition?>(null);

    /// <summary>
    /// Gets or sets this element's side of the transition at its end: how it blends out into the adjacent
    /// element after it on the same layer, or into nothing when there is none.
    /// </summary>
    [NotAutoSerialized]
    [Display(Name = nameof(Strings.ExitTransition), ResourceType = typeof(Strings))]
    public IProperty<ClipTransition?> ExitTransition { get; } = Property.CreateValue<ClipTransition?>(null);

    // The markers on the element and on its objects' properties. They are notes for the editor and draw nothing, so
    // changing them raises no Edited. Serialize writes them only when there are any, so other elements' files stay as
    // they were.
    [NotAutoSerialized]
    public IListProperty<ElementMarker> Markers { get; } = new ListProperty<ElementMarker> { AffectsRender = false };

    public TimeRange Range => new(Start.Value, Length.Value);

    /// <summary>
    /// How far cuts moved the start of this element. Like <see cref="UncutLength"/>, it is set by a cut under a time controller of another
    /// element, which then plays both pieces as the uncut element.
    /// </summary>
    public IProperty<MediaTime> UncutOffset { get; } = Property.CreateValue(MediaTime.Zero);

    /// <summary>How long this element was before it was cut, or zero.</summary>
    public IProperty<MediaTime> UncutLength { get; } = Property.CreateValue(MediaTime.Zero);

    MediaTime ICutClip.UncutOffset => UncutOffset.Value;

    MediaTime ICutClip.UncutLength => UncutLength.Value;

    // An element that was not cut that way is saved as before.
    internal override bool SavesProperty(IProperty property)
        => ((!ReferenceEquals(property, UncutOffset) && !ReferenceEquals(property, UncutLength)) || UncutLength.Value > MediaTime.Zero)
            && base.SavesProperty(property);

    /// <summary>Resolves relative sources to the nearest clip layer at the frame's time.</summary>
    public int? GetMatteSourceZIndex(Scene scene, MediaTime time)
    {
        if (MatteSourceKind.Value == ProjectSystem.MatteSourceKind.Layer) return MatteSourceZIndex.Value;

        int? nearest = null;
        using var candidates = new PooledList<Element>();
        MediaTime tolerance = ElementTransitions.AdjacencyTolerance;
        scene.ElementIndex.Query(time - tolerance, time + tolerance, candidates);
        foreach (Element candidate in candidates)
        {
            int z = candidate.ZIndex.Value;
            bool closer = MatteSourceKind.Value switch
            {
                ProjectSystem.MatteSourceKind.Above => z < ZIndex.Value && (nearest == null || z > nearest),
                ProjectSystem.MatteSourceKind.Below => z > ZIndex.Value && (nearest == null || z < nearest),
                _ => false,
            };
            if (!closer || !candidate.CoversGraphicsTime(time)) continue;
            nearest = z;
        }

        return nearest;
    }

    // A transition can bridge the small gap tolerated between adjacent clips. Outside the gap only the clip that is
    // playing covers the time, so a clip that ends on a frame does not cover it with the clip that starts there.
    internal bool CoversGraphicsTime(MediaTime time)
    {
        if (Range.Contains(time)) return true;
        MediaTime tolerance = ElementTransitions.AdjacencyTolerance;
        if (time < Start.Value - tolerance || time >= Range.End + tolerance
            || !ElementTransitions.TryGetActive(this, time, out TransitionBoundary boundary)) return false;

        Element? neighbour = ReferenceEquals(boundary.Outgoing, this) ? boundary.Incoming : boundary.Outgoing;
        return neighbour?.Range.Contains(time) != true;
    }

    // True while recovery keeps this element's original file because saving would lose part of
    // what it was read with, for example a keyframe easing from a plugin that is not installed (an
    // object whose type is missing does not count: its fallback saves what it was read with).
    // Saving leaves that file as it is, so the editor treats the element as read-only, except for
    // removing the element or the content that could not be loaded. A completed repair clears it;
    // undoing the repair sets it again.
    internal bool IsRecoveryProtected => SuppressedStorageSource is not null;

    // Raised after IsRecoveryProtected changes.
    internal event EventHandler? RecoveryProtectionChanged;

    internal override void OnStorageSuppressionChanged()
    {
        base.OnStorageSuppressionChanged();
        RecoveryProtectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddObject(EngineObject obj)
    {
        if (CreatePairedPortal(obj) is { } portal)
        {
            Objects.Add(portal);
        }
        Objects.Add(obj);
    }

    public void InsertObject(int index, EngineObject obj)
    {
        if (CreatePairedPortal(obj) is { } portal)
        {
            Objects.Insert(index, portal);
            Objects.Insert(index + 1, obj);
        }
        else
        {
            Objects.Insert(index, obj);
        }
    }

    internal static PortalObject? CreatePairedPortal(EngineObject obj) => obj is IFlowOperator ? new PortalObject() : null;

    public void RemoveObject(EngineObject obj)
    {
        Objects.Remove(obj);
    }

    // For a copy put where it was asked to go, also when that is the start it already had, such as zero.
    internal void KeepStartOnJoining()
    {
        if (HierarchicalParent is not Scene) _movedOutsideScene = true;
    }

    // Whether Start moved since the Element was last in a scene. Reading it clears it.
    internal bool TakeMoveOutsideScene()
    {
        bool moved = _movedOutsideScene;
        _movedOutsideScene = false;
        return moved;
    }

    public void NotifySplitted(bool backward, MediaTime startDelta, MediaTime durationDelta)
    {
        foreach (EngineObject item in Objects)
        {
            if (item is ISplittable splittable)
                splittable.NotifySplitted(backward, startDelta, durationDelta);
        }
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        context.SetValue(nameof(Length), MediaTimeJsonConverter.LengthToWrite(Start.Value, Length.Value));
        context.SetValue(nameof(Objects), Objects);
        if (EnterTransition.Value != null)
        {
            context.SetValue(nameof(EnterTransition), EnterTransition.Value);
        }

        if (ExitTransition.Value != null)
        {
            context.SetValue(nameof(ExitTransition), ExitTransition.Value);
        }

        if (Markers.Count > 0)
        {
            context.SetValue(nameof(Markers), Markers);
        }
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        // Earlier track mattes only had an explicit layer, including null for no source.
        if (!context.Contains(nameof(MatteSourceKind)) && context.Contains(nameof(MatteSourceZIndex)))
            MatteSourceKind.Value = ProjectSystem.MatteSourceKind.Layer;
        Length.Value = MediaTimeJsonConverter.LengthRead(context, nameof(Start), nameof(Length), Start.Value, Length.Value);
        if (context.GetValue<EngineObject[]>(nameof(Objects)) is { } objects)
        {
            Objects.Replace(objects);
        }
        else if (context is IJsonSerializationContext jsonContext)
        {
            bool isLegacy = ElementMigration.TryMigrateFromOperation(jsonContext, out EngineObject[] migrated);
            if (ElementMigration.TryCreateUnmigratedNodeTree(jsonContext, out FallbackEngineObject? nodeTree))
            {
                migrated = [nodeTree, .. migrated];
                isLegacy = true;
            }

            if (isLegacy)
            {
                Objects.Replace(migrated);
            }
        }

        EnterTransition.Value = context.GetValue<ClipTransition>(nameof(EnterTransition));
        ExitTransition.Value = context.GetValue<ClipTransition>(nameof(ExitTransition));

        // A missing key leaves the markers as they are, as it leaves Objects: a file without markers is read into a new
        // element, and an agent's edit of an existing one applies its markers by Id itself.
        if (context.GetValue<ElementMarker[]>(nameof(Markers)) is { } markers)
        {
            Markers.Replace(markers);
        }
    }

    public void CollectObjects(CompositionTarget target, IList<EngineObject> objects)
    {
        foreach (EngineObject obj in Objects)
        {
            if (!obj.IsEnabled.Value) continue;
            CompositionTarget t = obj.GetCompositionTarget();
            if (t != CompositionTarget.Unknown && t != target) continue;
            objects.Add(obj);
        }
    }

    private void OnRangeChanged(TimeRange oldRange)
    {
        // Transition invalidation below queries the new range before Edited is raised.
        (HierarchicalParent as Scene)?.UpdateElementIndex(this);
        TimeRange newRange = Range;
        foreach (EngineObject obj in Objects)
        {
            obj.TimeRange.Value = newRange;
        }

        if (EnterTransition.Value != null) EnterTransition.Value.TimeRange.Value = newRange;
        if (ExitTransition.Value != null) ExitTransition.Value.TimeRange.Value = newRange;

        Edited?.Invoke(this, new ElementEditedEventArgs
        {
            AffectedRange = GetAffectedRanges(newRange, oldRange)
        });
    }

    private void OnTransitionChanged(PropertyValueChangedEventArgs<ClipTransition?> change)
    {
        (HierarchicalParent as Scene)?.UpdateTransitionElement(this);
        if (change.OldValue != null)
        {
            change.OldValue.Edited -= OnObjectEdited;
        }

        if (change.NewValue != null)
        {
            // Animations evaluate against the owner's range, as they do for the element's objects.
            // The transition is not made a time anchor, so its range is not saved under the key its
            // own Duration property uses.
            change.NewValue.TimeRange.Value = Range;
            change.NewValue.Edited += OnObjectEdited;
        }

        Edited?.Invoke(this, EventArgs.Empty);
    }

    // A transition draws this element past its own range and the adjacent element past theirs, so moving
    // it changes the frames of every transition it took part in before and takes part in after.
    private ImmutableArray<TimeRange> GetAffectedRanges(TimeRange newRange, TimeRange oldRange)
    {
        ImmutableArray<TimeRange>.Builder ranges = ImmutableArray.CreateBuilder<TimeRange>(4);
        ranges.Add(newRange);
        ranges.Add(oldRange);
        if (HierarchicalParent is Scene scene)
        {
            ranges.AddRange(ElementTransitions.GetRegionsNear(scene, newRange, ZIndex.Value));
            ranges.AddRange(ElementTransitions.GetRegionsNear(scene, oldRange, ZIndex.Value));
        }

        return ranges.DrainToImmutable();
    }

    private void UpdateObjectFromElement(EngineObject obj)
    {
        obj.IsTimeAnchor.Value = true;
        obj.ZIndex.Value = ZIndex.Value;
        obj.TimeRange.Value = new TimeRange(Start.Value, Length.Value);
    }

    private void OnObjectAttached(EngineObject obj)
    {
        obj.Edited += OnObjectEdited;
        if (obj is PortalObject portal) portal.Count.Edited += OnPortalCountEdited;
        UpdateObjectFromElement(obj);
    }

    private void OnObjectDetached(EngineObject obj)
    {
        obj.Edited -= OnObjectEdited;
        if (obj is PortalObject portal) portal.Count.Edited -= OnPortalCountEdited;
    }

    // An expression in place of the value counts too.
    private void OnPortalCountEdited(object? sender, EventArgs e)
    {
        if (HierarchicalParent is not Scene scene) return;

        // Of several portals, the one that takes rows makes the element a group.
        scene.UpdateGroupElement(this);
        scene.NotifyGroupElementChanged(this);
    }

    private void OnObjectsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        (HierarchicalParent as Scene)?.UpdateGroupElement(this);
        Edited?.Invoke(this, EventArgs.Empty);
    }

    private void OnObjectEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(sender, e);
    }

    internal Element? GetBefore(int zindex, MediaTime start)
    {
        if (HierarchicalParent is Scene scene)
        {
            Element? tmp = null;
            foreach (Element? item in scene.Children.AsSpan())
            {
                if (item != this && item.ZIndex.Value == zindex && item.Start.Value < start)
                {
                    if (tmp == null || tmp.Start.Value <= item.Start.Value)
                    {
                        tmp = item;
                    }
                }
            }
            return tmp;
        }

        return null;
    }

    internal Element? GetAfter(int zindex, MediaTime end)
    {
        if (HierarchicalParent is Scene scene)
        {
            Element? tmp = null;
            foreach (Element? item in scene.Children.AsSpan())
            {
                if (item != this && item.ZIndex.Value == zindex && item.Range.End > end)
                {
                    if (tmp == null || tmp.Range.End >= item.Range.End)
                    {
                        tmp = item;
                    }
                }
            }
            return tmp;
        }

        return null;
    }
}
