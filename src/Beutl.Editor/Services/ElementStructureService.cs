using System.Collections.Immutable;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class ElementStructureService : IElementStructureService
{
    private readonly HistoryManager _historyManager;
    private readonly DecoderRegistry _decoders;
    private readonly EditorConfig _configuration;

    public ElementStructureService(HistoryManager historyManager, EditorConfig configuration, DecoderRegistry decoders)
    {
        _configuration = configuration;
        _decoders = decoders;
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    // The next save deletes the element files, and saves them again after an undo.
    public void Delete(Scene scene, IReadOnlyList<Element> elements, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        Element[] editable = RemovableElements(scene, elements);
        if (editable.Length == 0) return;

        _historyManager.CommitPendingUnlessJoined();
        GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, editable);
        RippleHelper.RemoveAndShiftAfter(scene, editable, ripple, scene.RemoveChild);
        boxes?.Apply();

        scene.RemoveElementsFromGroups(editable.Select(e => e.Id.Value).ToArray());

        _historyManager.CommitUnlessJoined(CommandNames.DeleteElement);
    }

    public void Split(Scene scene, IReadOnlyList<Element> targets, MediaTime at)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0 || scene.Uri is null) return;

        if (!targets.Any(target => !scene.IsElementLocked(target) && LeavesAFrameOnEachSide(scene, target, at)))
            return;
        _historyManager.ExecuteInTransaction(() =>
        {
            GroupElement[] fitting =
                [.. scene.GroupElements.Where(group => group.CanResize && group.Fits(group.GetMembers(scene)))];
            IReadOnlyList<Element> added = SplitCore(
                scene, targets, at, _decoders, autoAdjustDuration: _configuration.AutoAdjustSceneDuration.Value);
            FitSplitGroups(scene, fitting, added);
        }, CommandNames.SplitElement);
    }

    // A group that ended with its content still does, and so do both halves of one that is split.
    private static void FitSplitGroups(Scene scene, GroupElement[] fitting, IReadOnlyList<Element> added)
    {
        foreach (GroupElement group in scene.GroupElements.OrderByDescending(group => group.Layer))
        {
            bool isHalf = fitting.Contains(group)
                          || (added.Contains(group.Element)
                              && fitting.Any(front => front.Layer == group.Layer && front.Element.Range.End == group.Element.Start.Value));
            if (isHalf && group.GetMembers(scene) is var members && !group.Fits(members))
                group.FitTo(members);
        }
    }

    // Shared by single-cut Razor and batch edits; the caller owns the history transaction.
    internal static IReadOnlyList<Element> SplitCore(Scene scene, IReadOnlyList<Element> targets, MediaTime at,
        DecoderRegistry decoders, SplitBatch? batch = null, bool autoAdjustDuration = true)
    {
        var groupUpdates = new Dictionary<ImmutableHashSet<Guid>, List<Guid>>(ReferenceEqualityComparer.Instance);
        var added = new List<Element>();
        List<(Element Back, MediaTime Elapsed)>? portals = null;
        foreach (Element target in targets)
        {
            if (scene.IsElementLocked(target) || !LeavesAFrameOnEachSide(scene, target, at)) continue;

            Element backward = SplitElement(scene, target, at, decoders, batch, autoAdjustDuration);
            added.Add(backward);
            if (backward.Objects.Any(static obj => obj is PortalObject))
                (portals ??= []).Add((backward, at - target.Start.Value));

            if (scene.FindGroup(target.Id.Value) is { } group)
            {
                if (!groupUpdates.TryGetValue(group, out List<Guid>? newIds))
                {
                    newIds = [];
                    groupUpdates.Add(group, newIds);
                }

                newIds.Add(backward.Id.Value);
            }
        }

        if (portals != null)
            foreach (var (back, elapsed) in portals)
                ContinuePortalControllers(back, elapsed, added);

        if (batch == null) InsertSplitGroups(scene, groupUpdates);
        else
            foreach (List<Guid> ids in groupUpdates.Values)
                if (ids.Count >= 2) batch.PendingGroups.Add([.. ids]);
        return added;
    }

    private static Element SplitElement(Scene scene, Element target, MediaTime at, DecoderRegistry decoders, SplitBatch? batch, bool autoAdjustDuration)
    {
        MediaTime forwardDuration = at - target.Start.Value;
        MediaTime backwardDuration = target.Length.Value - forwardDuration;

        List<SplitSource> sources = CaptureSplitSources(target, forwardDuration, batch, decoders);

        ObjectRegenerator.Regenerate(target, out Element backward);

        backward.Start.Value = at;
        backward.Length.Value = backwardDuration;
        backward.EnterTransition.Value = null;
        // Detached copies do not subscribe to inherited timing until publication.
        // Anchored children keep their own range and layer.
        WalkOwned(backward, static (obj, parent) =>
        {
            if (parent == null || obj.IsTimeAnchor.Value) return;
            obj.TimeRange.Value = parent.TimeRange.Value;
            obj.ZIndex.Value = parent.ZIndex.Value;
        });

        ShiftLocalKeyFrames(backward, -forwardDuration);
        SplitMarkers(target, backward, forwardDuration);

        backward.Uri = ElementFileNaming.GetUri(scene.Uri!, backward.Id.Value);
        target.ExitTransition.Value = null;
        if (batch != null)
        {
            // A partition stays inside its original clip; no placement search or scene notification is needed.
            target.Length.Value = forwardDuration;
        }
        else
        {
            scene.MoveChild(target.ZIndex.Value, target.Start.Value, forwardDuration, target, autoAdjustDuration);
            scene.AddChild(backward, ElementOverlapHandling.Auto, autoAdjustDuration);
        }
        ApplySplitSourceDeltas(backward, sources, forwardDuration, batch, decoders);
        foreach (SplitSource source in sources)
            source.Source.NotifySplitted(false, MediaTime.Zero, -backwardDuration);
        return backward;
    }

    // Portal inputs have no owned source whose offset the split can advance. Keep the
    // elapsed controller time instead. A group taking the flow owns its clock and
    // already gets its grid from ContinueControllerFrames.
    private static void ContinuePortalControllers(Element back, MediaTime elapsed, List<Element> added)
    {
        PortalObject? first = null;
        bool hasDrawable = false;
        foreach (EngineObject obj in back.Objects)
        {
            if (!obj.IsEnabled.Value) continue;
            if (obj is PortalObject portal)
            {
                if (portal.Clear.Value)
                {
                    hasDrawable = false;
                    first = null;
                }
                if (!hasDrawable && (portal.Count.HasExpression || portal.Count.Value > 0))
                    first ??= portal;
            }
            else if (obj is Drawable drawable)
            {
                if (first != null && drawable is DrawableTimeController controller)
                {
                    var (from, to) = FlowInputDiagnostics.InputLayers(first);
                    bool shared = added.Any(e => e.ZIndex.Value >= from && e.ZIndex.Value <= to);
                    // A shared cut advances the target grid. Otherwise retain the controller's
                    // earlier origin, even for a layer that happens to begin exactly at the cut.
                    MediaTime previous = controller.GridOffset.Value;
                    MediaTime total = elapsed + (previous < MediaTime.Zero ? -previous : previous);
                    controller.GridOffset.Value = shared ? total : -total;
                }
                if (drawable is IFlowInputOperator input && (input.ConsumedInputs & FlowInputKind.Drawable) != 0)
                    first = null;
                hasDrawable = true;
            }
        }
    }

    // Whether a cut at the frame `at` leaves a frame on each side; a clip end within a tick of a frame counts as that frame.
    internal static bool LeavesAFrameOnEachSide(Scene scene, Element target, MediaTime at)
    {
        MediaTime frame = SceneTimeRangeService.GetFrameDuration(scene);
        return at - SceneTimeRangeService.SnapToFrame(scene, target.Start.Value) >= frame
               && SceneTimeRangeService.SnapToFrame(scene, target.Range.End) - at >= frame;
    }

    // Each group of new pieces goes right after the group its clips came from. One pass finds where those groups
    // are; inserting from the highest index down keeps the indices of the groups still to be processed valid.
    private static void InsertSplitGroups(Scene scene, Dictionary<ImmutableHashSet<Guid>, List<Guid>> groupUpdates)
    {
        var inserts = new List<(int Index, ImmutableHashSet<Guid> Group)>(groupUpdates.Count);
        for (int i = 0; i < scene.Groups.Count && groupUpdates.Count > 0; i++)
        {
            if (groupUpdates.Remove(scene.Groups[i], out List<Guid>? value))
            {
                ImmutableHashSet<Guid> newGroup = [.. value];
                if (newGroup.Count >= 2)
                {
                    inserts.Add((i, newGroup));
                }
            }
        }

        for (int i = inserts.Count - 1; i >= 0; i--)
        {
            scene.Groups.Insert(inserts[i].Index + 1, inserts[i].Group);
        }
    }

    public void Group(Scene scene, IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(ids);
        ids = FilterStrandingIds(scene, FilterUnlockedIds(scene, ids));
        if (ids.Count == 0 || (ids.Count < 2 && !IsAnyGrouped(scene, ids))) return;

        _historyManager.CommitPendingUnlessJoined();
        // Remove ids from existing groups first — with a single id this acts as
        // "ungroup this element".
        scene.RemoveElementsFromGroups(ids);

        if (ids.Count >= 2)
        {
            // The ids were just taken out of every group, so no group can already equal the new one.
            ImmutableHashSet<Guid> newGroup = [.. ids];
            scene.Groups.Add(newGroup);
        }

        _historyManager.CommitUnlessJoined(CommandNames.LinkElements);
    }

    public void Ungroup(Scene scene, IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(ids);
        ids = FilterStrandingIds(scene, FilterUnlockedIds(scene, ids));
        // A call with nothing to do leaves what is pending alone.
        if (!IsAnyGrouped(scene, ids)) return;

        _historyManager.CommitPendingUnlessJoined();
        scene.RemoveElementsFromGroups(ids);
        _historyManager.CommitUnlessJoined(CommandNames.UnlinkElements);
    }

    private static bool IsAnyGrouped(Scene scene, IReadOnlyCollection<Guid> ids)
        => ids.Any(id => scene.FindGroup(id) is not null);

    // Refuses to pull an editable member out of a group when that would leave the group with only a
    // locked survivor: disbanding it would silently change the locked member's grouping. Such ids are
    // dropped from the request so the group is left intact. Only structural regroups (Ungroup/Group)
    // use this — removal ops (Delete/Cut) must always prune a removed element's id.
    private static IReadOnlyCollection<Guid> FilterStrandingIds(Scene scene, IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return ids;

        HashSet<Guid>? lockedIds = CollectLockedIds(scene);
        if (lockedIds is null) return ids;

        var idSet = new HashSet<Guid>(ids);
        HashSet<Guid>? refused = null;
        foreach (ImmutableHashSet<Guid> group in scene.Groups)
        {
            int survivors = 0;
            bool lockedSurvivor = false;
            foreach (Guid member in group)
            {
                if (idSet.Contains(member)) continue;
                survivors++;
                lockedSurvivor |= lockedIds.Contains(member);
            }

            if (survivors < 2 && lockedSurvivor)
            {
                foreach (Guid member in group)
                {
                    if (idSet.Contains(member)) (refused ??= []).Add(member);
                }
            }
        }

        if (refused is null) return ids;
        return ids.Where(id => !refused.Contains(id)).ToArray();
    }

    // Only the user's locks stop a removal. Recovery protection does not: removing a protected element
    // leaves its retained file alone, so deleting it is how the user gets rid of content they cannot repair.
    private static Element[] RemovableElements(Scene scene, IReadOnlyList<Element> elements)
        => elements.Where(e => !scene.IsElementLockedByUser(e)).ToArray();

    // Ids with no matching element cannot be locked and pass through unchanged.
    private static IReadOnlyCollection<Guid> FilterUnlockedIds(Scene scene, IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return ids;

        HashSet<Guid>? locked = CollectLockedIds(scene);
        if (locked is null) return ids;
        return ids.Where(id => !locked.Contains(id)).ToArray();
    }

    // Null when nothing is locked, so callers can skip filtering without allocating a set.
    private static HashSet<Guid>? CollectLockedIds(Scene scene)
    {
        HashSet<Guid>? lockedIds = null;
        foreach (Element child in scene.Children)
        {
            if (scene.IsElementLocked(child)) (lockedIds ??= []).Add(child.Id.Value);
        }

        return lockedIds;
    }

    // Each marker stays with the piece it lies in, so a note is not repeated in both. One at the cut goes to the back
    // piece, which starts with the cut's frame; the back piece's markers count from the cut, as its keyframes do.
    // The back piece is a copy of the front, so it holds the same markers in the same order.
    private static void SplitMarkers(Element front, Element back, MediaTime cut)
    {
        for (int i = back.Markers.Count - 1; i >= 0; i--)
        {
            ElementMarker marker = back.Markers[i];
            if (marker.Time.Value < cut)
                back.Markers.RemoveAt(i);
            else
                marker.Time.Value -= cut;
        }

        for (int i = front.Markers.Count - 1; i >= 0; i--)
        {
            if (front.Markers[i].Time.Value >= cut)
                front.Markers.RemoveAt(i);
        }
    }

    internal static bool ShiftLocalKeyFrames(object root, MediaTime delta,
        Dictionary<IKeyFrameAnimation, MediaTime>? applied = null)
    {
        bool shifted = false;
        foreach (IKeyFrameAnimation anim in ChildObjects.Walk(root, static obj => obj is ProjectItem)
                     .OfType<IKeyFrameAnimation>()
                     .Where(anim => !anim.UseGlobalClock.Value))
        {
            MediaTime change = delta;
            if (applied != null)
            {
                applied.TryGetValue(anim, out MediaTime previous);
                change = delta - previous;
                applied[anim] = delta;
            }
            if (change == MediaTime.Zero) continue;
            foreach (IKeyFrame keyframe in anim.KeyFrames.ToArray())
            {
                keyframe.KeyTime.Value += change;
                shifted = true;
            }
        }

        return shifted;
    }

    // A split continues the sound a visualizer draws, unless Source refers to it or it keeps a time range of its own.
    internal static Sound? OwnedSound(AudioVisualizerDrawable visualizer)
        => !visualizer.Source.HasExpression && visualizer.Source.Value is { IsTimeAnchor.Value: false } sound
            ? sound : null;

    internal static IEnumerable<Drawable> DrawableChildren(Drawable drawable) => drawable switch
    {
        DrawableGroup group => group.Children,
        DrawableDecorator decorator => decorator.Children,
        _ => [],
    };

    // Group children share their clip's clock, but each source needs its own speed-aware
    // offset. Stop at scene references: their contents belong to the referenced scene.
    internal static List<ISplittable> OwnedSplittables(Element element)
    {
        var result = new List<ISplittable>();
        WalkOwned(element, (obj, _) =>
        {
            if (obj is ISplittable splittable) result.Add(splittable);
        });
        return result;
    }

    private static void WalkOwned(Element element, Action<EngineObject, EngineObject?> visit)
    {
        var visited = new HashSet<EngineObject>(ReferenceEqualityComparer.Instance);
        foreach (var root in element.Objects) Walk(root, null, keepAnchored: false, blockPaint: false);

        void Walk(EngineObject obj, EngineObject? parent, bool keepAnchored, bool blockPaint)
        {
            // Sound group children and effects keep their pre-change ownership even
            // when anchored; anchored brush and pen paint stays isolated.
            if (parent != null && obj.IsTimeAnchor.Value && !keepAnchored || !visited.Add(obj)) return;
            visit(obj, parent);
            if (obj is FilterEffect)
            {
                bool blocked = blockPaint || obj.IsTimeAnchor.Value;
                foreach (var child in PaintInputs.Children(obj))
                {
                    if (child is FilterEffect)
                        Walk(child, obj, keepAnchored: true, blockPaint: blocked);
                    else if (!blocked)
                        Walk(child, obj, keepAnchored: false, blockPaint: false);
                }
            }
            else
            {
                foreach (var child in PaintInputs.Children(obj))
                    Walk(child, obj, keepAnchored: child is FilterEffect, blockPaint: false);
            }
            if (obj is INestedInputs container)
                foreach (EngineObject child in container.NestedInputs)
                    Walk(child, obj, keepAnchored: obj is SoundGroup, blockPaint: false);
            if (obj is AudioVisualizerDrawable visualizer && OwnedSound(visualizer) is { } sound)
                Walk(sound, obj, keepAnchored: false, blockPaint: false);
        }
    }

    private readonly record struct SplitSource(
        ISplittable Source, MediaTime PositionAtCut, MediaTime ContextAtCut, bool Supported, SlippableMedia.Target? AtCut = null);

    private static List<SplitSource> CaptureSplitSources(Element element, MediaTime forwardDuration, SplitBatch? batch, DecoderRegistry decoders)
    {
        List<ISplittable> splittables = OwnedSplittables(element);
        var sources = new List<SplitSource>(splittables.Count);
        if (splittables.Count == 0) return sources;

        Dictionary<ISplittable, SlippableMedia.Target> targets = CollectSplitTargets(element, splittables, batch, decoders);
        foreach (ISplittable splittable in splittables)
        {
            if (!targets.TryGetValue(splittable, out SlippableMedia.Target? target) || !target.IsMappingSupported
                || target.AtMoment(forwardDuration) is not { } atCut)
            {
                sources.Add(new(splittable, MediaTime.Zero, MediaTime.Zero, false));
                continue;
            }

            sources.Add(new(
                splittable,
                atCut.SourcePosition(forwardDuration),
                atCut.ContextTime(forwardDuration),
                true,
                atCut));
        }

        return sources;
    }

    internal static Dictionary<ISplittable, SlippableMedia.Target> CollectSplitTargets(
        Element element, IReadOnlyList<ISplittable> splittables, SplitBatch? batch, DecoderRegistry decoders)
    {
        var targets = new Dictionary<ISplittable, SlippableMedia.Target>(ReferenceEqualityComparer.Instance);
        if (splittables.Count == 0) return targets;

        var owned = new HashSet<ISplittable>(splittables, ReferenceEqualityComparer.Instance);
        var conflicts = new HashSet<ISplittable>(ReferenceEqualityComparer.Instance);
        foreach (SlippableMedia.Target target in SlippableMedia.Collect(element, decoders, batch: batch, forSplit: true))
        {
            if (target.Offset.GetOwnerObject() is not ISplittable owner || !owned.Contains(owner)) continue;
            if (!targets.TryGetValue(owner, out SlippableMedia.Target? existing))
                targets.Add(owner, target);
            else if (!existing.Mapping.HasSameClockPath(target.Mapping))
                conflicts.Add(owner);
        }

        foreach (ISplittable owner in conflicts)
            targets.Remove(owner);
        return targets;
    }

    private static void ApplySplitSourceDeltas(
        Element backward, IReadOnlyList<SplitSource> sources, MediaTime forwardDuration, SplitBatch? batch, DecoderRegistry decoders)
    {
        List<ISplittable> copies = OwnedSplittables(backward);
        if (copies.Count != sources.Count
            || !copies.Zip(sources).All(pair => pair.First.GetType() == pair.Second.Source.GetType()))
        {
            foreach (ISplittable copy in copies)
                copy.NotifySplitted(true, forwardDuration, -forwardDuration);
            return;
        }

        // A copy plays the same timeline as its original, so a batch reads each file's length once.
        if (batch != null)
        {
            for (int i = 0; i < copies.Count; i++)
            {
                if (copies[i] is ITimeMappedSource copy && sources[i].Source is ITimeMappedSource original
                    && batch.SourceDurations.TryGetValue(original, out MediaTime? duration))
                    batch.SourceDurations.TryAdd(copy, duration);
            }
        }

        Dictionary<ISplittable, SlippableMedia.Target> backTargets = CollectSplitTargets(backward, copies, batch, decoders);
        if (ContinueControllerFrames(copies, sources, backTargets, forwardDuration))
            backTargets = CollectSplitTargets(backward, copies, batch, decoders);
        var durations = new Dictionary<IContinuedInput, MediaTime>(ReferenceEqualityComparer.Instance);
        var applied = new Dictionary<IKeyFrameAnimation, MediaTime>(ReferenceEqualityComparer.Instance);
        var supported = new bool[copies.Count];
        bool shifted = false;
        for (int i = 0; i < copies.Count; i++)
        {
            SplitSource source = sources[i];
            if (!source.Supported || !backTargets.TryGetValue(copies[i], out SlippableMedia.Target? backTarget)
                || backTarget.AtMoment(MediaTime.Zero) is not { } atStart)
                continue;

            MediaTime additional = atStart.ContextTime(MediaTime.Zero) - source.ContextAtCut + forwardDuration;
            // An outer copy already shifted the key frames under it; apply only the
            // difference so a nested copy ends at its own net shift.
            shifted |= ShiftLocalKeyFrames(copies[i], additional, applied);
            if (copies[i] is Drawable drawable)
                RecordDuration(drawable.FilterEffect.Value, forwardDuration - additional);
            supported[i] = true;
        }

        if (shifted)
            backTargets = CollectSplitTargets(backward, copies, batch, decoders);

        for (int i = 0; i < copies.Count; i++)
        {
            if (copies[i] is IContinuedInput effect && durations.TryGetValue(effect, out MediaTime duration))
            {
                effect.NotifySplitted(true, duration, -forwardDuration);
                continue;
            }
            if (!supported[i] || !backTargets.TryGetValue(copies[i], out SlippableMedia.Target? backTarget)
                || backTarget.AtMoment(MediaTime.Zero) is not { } atStart)
            {
                copies[i].NotifySplitted(true, forwardDuration, -forwardDuration);
                continue;
            }

            MediaTime delta = sources[i].PositionAtCut - atStart.SourcePosition(MediaTime.Zero);
            copies[i].NotifySplitted(true, delta, -forwardDuration);
        }

        // Only effects sampling earlier pictures use the measured shift of their drawable's clock.
        void RecordDuration(FilterEffect? effect, MediaTime duration)
        {
            if (effect is IContinuedInput input) durations.TryAdd(input, duration);
            if (effect != null)
                foreach (FilterEffect child in effect.GetNestedEffects()) RecordDuration(child, duration);
        }
    }

    // The back piece's controller keeps the uncut clip's place: frame-counting controllers keep counting its frames,
    // and one whose back piece begins before its target keeps whether the uncut clip had begun (#3894, #6296).
    private static bool ContinueControllerFrames(IReadOnlyList<ISplittable> copies, IReadOnlyList<SplitSource> sources,
        Dictionary<ISplittable, SlippableMedia.Target> backTargets, MediaTime forwardDuration)
    {
        var written = new HashSet<DrawableTimeController>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < copies.Count; i++)
        {
            if (sources[i] is not { Supported: true, AtCut: { } atCut }
                || !backTargets.TryGetValue(copies[i], out SlippableMedia.Target? backTarget)
                || backTarget.AtMoment(MediaTime.Zero) is not { } atStart
                || atCut.Mapping.ContinuedGridOffsets(forwardDuration, atStart.Mapping) is not { } offsets)
                continue;

            foreach ((DrawableTimeController controller, MediaTime offset) in offsets)
            {
                if (written.Add(controller))
                    controller.GridOffset.Value = offset;
            }
        }

        return written.Count > 0;
    }
}
