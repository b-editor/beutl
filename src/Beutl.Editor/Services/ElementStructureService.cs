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

internal sealed partial class ElementStructureService : IElementStructureService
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

    // Shared by single-cut Razor and batch edits; the caller owns the history transaction. With allowsShortParts it takes away a part that is
    // shorter than a frame.
    internal static IReadOnlyList<Element> SplitCore(Scene scene, IReadOnlyList<Element> targets, MediaTime at,
        DecoderRegistry decoders, SplitBatch? batch = null, bool autoAdjustDuration = true, bool allowsShortParts = false)
    {
        var groupUpdates = new Dictionary<ImmutableHashSet<Guid>, List<Guid>>(ReferenceEqualityComparer.Instance);
        var added = new List<Element>();
        targets = [.. targets.Distinct().Where(target => !scene.IsElementLocked(target)
            && (allowsShortParts || LeavesAFrameOnEachSide(scene, target, at)))];
        // Read before the first cut: a time controller can play another element that is cut as well.
        SlippableMedia.PortalInputs? portals = targets.Any(static target => target.Objects.OfType<DrawableTimeController>().Any()
            && target.Objects.OfType<PortalObject>().Any()) ? new(scene, at) : null;
        Dictionary<Element, SplitMedia> media = targets.ToDictionary(static target => target,
            target => CaptureSplitMedia(target, at, batch, decoders, portals));
        // Their time controllers go on playing both pieces of such an element as the uncut one.
        foreach (Element target in targets)
        {
            if (target.UncutLength.Value <= MediaTime.Zero && SlippableMedia.IsPlayedByOther(scene, target))
                target.UncutLength.Value = target.Length.Value;
        }

        foreach (Element target in targets)
        {
            Element backward = SplitElement(scene, target, at, decoders, batch, autoAdjustDuration, media[target], portals);
            added.Add(backward);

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

        if (batch == null) InsertSplitGroups(scene, groupUpdates);
        else
            foreach (List<Guid> ids in groupUpdates.Values)
                if (ids.Count >= 2) batch.PendingGroups.Add([.. ids]);
        return added;
    }

    private static Element SplitElement(Scene scene, Element target, MediaTime at, DecoderRegistry decoders, SplitBatch? batch, bool autoAdjustDuration,
        SplitMedia media, SlippableMedia.PortalInputs? portals)
    {
        MediaTime forwardDuration = at - target.Start.Value;
        MediaTime backwardDuration = target.Length.Value - forwardDuration;

        ObjectRegenerator.Regenerate(target, out Element backward);

        backward.Start.Value = at;
        backward.Length.Value = backwardDuration;
        if (target.UncutLength.Value > MediaTime.Zero) backward.UncutOffset.Value += forwardDuration;
        backward.EnterTransition.Value = null;
        // Detached copies do not subscribe to inherited timing until publication.
        // Anchored children keep their own range and layer.
        WalkOwned(backward, static (obj, parent) =>
        {
            if (parent == null || obj.IsTimeAnchor.Value) return;
            obj.TimeRange.Value = parent.TimeRange.Value;
            obj.ZIndex.Value = parent.ZIndex.Value;
        }, withSceneInputs: true);

        ShiftLocalKeyFrames(backward, -forwardDuration);
        ApplyControllerCuts(target, backward, media.Controllers);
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
        ApplySplitSourceDeltas(backward, media, forwardDuration, batch, decoders, portals?.For(target, backward));
        // Both pieces' effects keep showing the later pictures of the element as it was.
        foreach (SplitSource source in media.Sources)
        {
            source.Source.NotifySplitted(false, MediaTime.Zero, -backwardDuration);
            if (source.Source is IUncutEndInput front) front.KeepUncutEnd(forwardDuration + backwardDuration);
        }
        return backward;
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

    internal static void MoveLocalKeyFrames(object root, Func<MediaTime, MediaTime> move)
    {
        foreach (IKeyFrame keyframe in ChildObjects.Walk(root, static obj => obj is ProjectItem)
                     .OfType<IKeyFrameAnimation>()
                     .Where(anim => !anim.UseGlobalClock.Value)
                     .SelectMany(anim => anim.KeyFrames)
                     .ToArray())
        {
            keyframe.KeyTime.Value = move(keyframe.KeyTime.Value);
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
    // offset. Stop at scene references: their contents belong to the referenced scene. What a placement gives the inputs of
    // that scene is its own, and a cut continues it, but it does not make the placement itself something that plays media.
    internal static List<ISplittable> OwnedSplittables(Element element, bool withSceneInputs = false)
    {
        var result = new List<ISplittable>();
        WalkOwned(element, (obj, _) =>
        {
            if (obj is ISplittable splittable) result.Add(splittable);
        }, withSceneInputs);
        return result;
    }

    private static void WalkOwned(Element element, Action<EngineObject, EngineObject?> visit, bool withSceneInputs)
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
            if (withSceneInputs && obj is IScenePlacement placement)
                foreach (EngineObject child in placement.GetOwnedInputs())
                    Walk(child, obj, keepAnchored: child is FilterEffect, blockPaint: false);
        }
    }

    private readonly record struct SplitSource(
        ISplittable Source, MediaTime PositionAtCut, MediaTime ContextAtCut, bool Supported, MediaTime? ClockAtCut = null)
    {
        // When the key frames of a sound that is heard through a Time Stretch effect are read at the cut.
        public MediaTime[] KeyFrameTimes { get; init; } = [];
    }

    // What an element plays at a cut. Contents is what its time controllers play, null where that is not known. Durations keeps the
    // length of each file, so that it is read once.
    private sealed record SplitMedia(List<SplitSource> Sources, List<MediaTimeMapping?> Contents,
        List<MediaTimeMapping.ControllerCut> Controllers, Dictionary<ITimeMappedSource, MediaTime?> Durations);

    private static SplitMedia CaptureSplitMedia(
        Element element, MediaTime at, SplitBatch? batch, DecoderRegistry decoders, SlippableMedia.PortalInputs? portals)
    {
        MediaTime forwardDuration = at - element.Start.Value;
        List<ISplittable> splittables = OwnedSplittables(element, withSceneInputs: true);
        var sources = new List<SplitSource>(splittables.Count);
        Dictionary<ITimeMappedSource, MediaTime?> durations = batch?.SourceDurations ?? new(ReferenceEqualityComparer.Instance);
        if (splittables.Count == 0 && !ChildObjects.Walk(element).OfType<DrawableTimeController>().Any())
            return new(sources, [], [], durations);

        Dictionary<ISplittable, SlippableMedia.Target> targets = CollectSplitTargets(
            element, splittables, batch, decoders, durations, portals, at, out List<SlippableMedia.Content> contents);
        List<MediaTimeMapping?> contentsAtCut = [.. contents.Select(content => content.CreateMapping().AtMoment(forwardDuration))];
        MediaTimeMapping.ControllerCut[] controllers = [.. contentsAtCut.OfType<MediaTimeMapping>()
            .SelectMany(mapping => mapping.CutControllers(forwardDuration))
            .DistinctBy(static cut => (cut.Controller, cut.IsFront))];
        foreach (ISplittable splittable in splittables)
        {
            targets.TryGetValue(splittable, out SlippableMedia.Target? target);
            MediaTime[] keyFrameTimes = [.. KeyFrameTimesAt(target, forwardDuration).Select(static item => item.Time)];
            if (target is not { IsMappingSupported: true } || target.AtMoment(forwardDuration) is not { } atCut)
            {
                sources.Add(new(splittable, MediaTime.Zero, MediaTime.Zero, false, ClockAt(target, forwardDuration))
                {
                    KeyFrameTimes = keyFrameTimes,
                });
                continue;
            }

            sources.Add(new(
                splittable,
                atCut.SourcePosition(forwardDuration),
                atCut.ContextTime(forwardDuration),
                true)
            {
                KeyFrameTimes = keyFrameTimes,
            });
        }

        return new(sources, contentsAtCut, [.. controllers], durations);
    }

    // The time of the source's own clock, which its time controllers tell even where the source plays by an expression.
    private static MediaTime? ClockAt(SlippableMedia.Target? target, MediaTime localTime)
        => target is { HasClock: true } && target.AtMoment(localTime) is { } moment ? moment.ContextTime(localTime) : null;

    private static List<(IKeyFrameAnimation Animation, MediaTime Time)> KeyFrameTimesAt(SlippableMedia.Target? target, MediaTime localTime)
        => target is { HasClock: true } && target.AtMoment(localTime) is { } moment ? moment.Mapping.GetKeyFrameTimes(localTime) : [];

    internal static Dictionary<ISplittable, SlippableMedia.Target> CollectSplitTargets(
        Element element, IReadOnlyList<ISplittable> splittables, SplitBatch? batch, DecoderRegistry decoders)
        => CollectSplitTargets(element, splittables, batch, decoders, null, null, element.Start.Value, out _);

    private static Dictionary<ISplittable, SlippableMedia.Target> CollectSplitTargets(
        Element element, IReadOnlyList<ISplittable> splittables, SplitBatch? batch, DecoderRegistry decoders,
        Dictionary<ITimeMappedSource, MediaTime?>? durations, SlippableMedia.PortalInputs? portals, MediaTime time, out List<SlippableMedia.Content> contents)
    {
        var targets = new Dictionary<ISplittable, SlippableMedia.Target>(ReferenceEqualityComparer.Instance);
        var owned = new HashSet<ISplittable>(splittables, ReferenceEqualityComparer.Instance);
        var conflicts = new HashSet<ISplittable>(ReferenceEqualityComparer.Instance);
        foreach (SlippableMedia.Target target in SlippableMedia.CollectForSplit(element, decoders, batch, durations, portals, time, out contents))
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

    // The controllers of both pieces that play on with the uncut clip's time.
    private static void ApplyControllerCuts(Element forward, Element backward, IReadOnlyList<MediaTimeMapping.ControllerCut> cuts)
    {
        if (cuts.Count == 0) return;
        // The back piece is a copy of the front, so it holds the same controllers in the same order.
        Dictionary<DrawableTimeController, DrawableTimeController> copies = ChildObjects.Walk(forward).OfType<DrawableTimeController>()
            .Zip(ChildObjects.Walk(backward).OfType<DrawableTimeController>()).ToDictionary(static pair => pair.First, static pair => pair.Second);
        foreach (MediaTimeMapping.ControllerCut cut in cuts)
        {
            if (!copies.TryGetValue(cut.Controller, out DrawableTimeController? copy)) continue;
            ApplyControllerCut(cut.IsFront ? cut.Controller : copy, cut);
        }
    }

    private static void ApplyControllerCut(DrawableTimeController controller, MediaTimeMapping.ControllerCut cut)
    {
        controller.PlayedDuration.Value = cut.Played;
        controller.UncutDuration.Value = cut.UncutDuration;
        controller.GridOffset.Value = cut.GridOffset;
        // Its speed starts to change where the wait ends, as in the uncut clip.
        if (cut.Wait is { } wait) controller.OffsetPosition.Value += wait;
        if (controller.Speed.GetKeyFrameAnimation() is { } speed) ShiftLocalKeyFrames(speed, (cut.Wait ?? MediaTime.Zero) + cut.Keys);
    }

    private static void ApplySplitSourceDeltas(Element backward, SplitMedia media, MediaTime forwardDuration, SplitBatch? batch,
        DecoderRegistry decoders, SlippableMedia.PortalInputs? portals)
    {
        List<SplitSource> sources = media.Sources;
        List<ISplittable> copies = OwnedSplittables(backward, withSceneInputs: true);
        if (copies.Count != sources.Count
            || !copies.Zip(sources).All(pair => pair.First.GetType() == pair.Second.Source.GetType()))
        {
            foreach (ISplittable copy in copies) Notify(copy, forwardDuration);
            return;
        }

        // A copy plays the same timeline as its original, so each file's length is read once.
        for (int i = 0; i < copies.Count; i++)
        {
            if (copies[i] is ITimeMappedSource copy && sources[i].Source is ITimeMappedSource original
                && media.Durations.TryGetValue(original, out MediaTime? duration))
                media.Durations.TryAdd(copy, duration);
        }

        if (copies.Count == 0 && media.Contents.Count == 0) return;
        Dictionary<ISplittable, SlippableMedia.Target> backTargets = Collect(out List<SlippableMedia.Content> contents);
        if (ContinueControllerFrames(media.Contents, contents, forwardDuration))
            backTargets = Collect(out contents);
        var durations = new Dictionary<ISplittable, MediaTime>(ReferenceEqualityComparer.Instance);
        var applied = new Dictionary<IKeyFrameAnimation, MediaTime>(ReferenceEqualityComparer.Instance);
        var supported = new bool[copies.Count];
        bool shifted = false;
        var shifts = new List<(IReadOnlyList<EngineObject> Objects, MediaTime Shift)>();
        foreach ((MediaTimeMapping atCut, SlippableMedia.Content content) in PairContents(media.Contents, contents))
        {
            // Read here, as an outer controller's shift moves the speed keys of the ones inside.
            if (content.CreateMapping().AtMoment(MediaTime.Zero) is not { } atStart) continue;
            MediaTime shift = atCut.MapControllerTime(forwardDuration) - atStart.MapControllerTime(MediaTime.Zero);
            foreach (EngineObject obj in content.Objects)
                shifted |= ShiftLocalKeyFrames(obj, forwardDuration - shift, applied);
            shifts.Add((content.Objects, shift));
        }

        if (shifted)
        {
            backTargets = Collect(out _);
            shifted = false;
        }

        for (int i = 0; i < copies.Count; i++)
        {
            SplitSource source = sources[i];
            List<(IKeyFrameAnimation Animation, MediaTime Time)> keyFrameTimes = source.KeyFrameTimes.Length == 0 ? []
                : KeyFrameTimesAt(backTargets.GetValueOrDefault(copies[i]), MediaTime.Zero);
            bool isStretched = keyFrameTimes.Count > 0 && keyFrameTimes.Count == source.KeyFrameTimes.Length;
            if (isStretched)
            {
                foreach (((IKeyFrameAnimation animation, MediaTime start), MediaTime cut) in keyFrameTimes.Zip(source.KeyFrameTimes))
                    shifted |= ShiftLocalKeyFrames(animation, start - cut + forwardDuration, applied);
            }

            if (!source.Supported || !backTargets.TryGetValue(copies[i], out SlippableMedia.Target? backTarget)
                || backTarget.AtMoment(MediaTime.Zero) is not { } atStart)
                continue;

            MediaTime additional = atStart.ContextTime(MediaTime.Zero) - source.ContextAtCut + forwardDuration;
            // An outer copy already shifted the key frames under it; apply only the
            // difference so a nested copy ends at its own net shift.
            if (!isStretched) shifted |= ShiftLocalKeyFrames(copies[i], additional, applied);
            if (copies[i] is Drawable drawable)
                RecordDuration(drawable.FilterEffect.Value, forwardDuration - additional);
            supported[i] = true;
        }

        // The innermost controller tells how far its content moved.
        for (int i = shifts.Count - 1; i >= 0; i--)
        {
            foreach (Drawable drawable in shifts[i].Objects
                         .SelectMany(static root => ChildObjects.Walk(root, static obj => obj is ProjectItem)).OfType<Drawable>())
            {
                if (drawable is IContinuedInput continued) durations.TryAdd(continued, shifts[i].Shift);
                RecordDuration(drawable.FilterEffect.Value, shifts[i].Shift);
            }
        }

        if (shifted)
            backTargets = Collect(out _);

        for (int i = 0; i < copies.Count; i++)
        {
            if (durations.TryGetValue(copies[i], out MediaTime duration))
            {
                Notify(copies[i], duration);
                continue;
            }
            if (!supported[i] || !backTargets.TryGetValue(copies[i], out SlippableMedia.Target? backTarget)
                || backTarget.AtMoment(MediaTime.Zero) is not { } atStart)
            {
                // Its own clock, if known, moved by less where a time controller plays on.
                MediaTime moved = sources[i].ClockAtCut is { } clock
                    && ClockAt(backTargets.GetValueOrDefault(copies[i]), MediaTime.Zero) is { } start ? clock - start : forwardDuration;
                Notify(copies[i], moved);
                continue;
            }

            Notify(copies[i], sources[i].PositionAtCut - atStart.SourcePosition(MediaTime.Zero));
        }

        void Notify(ISplittable copy, MediaTime delta)
        {
            copy.NotifySplitted(true, delta, -forwardDuration);
            (copy as IUncutEndInput)?.CarryUncutEnd(delta, forwardDuration + backward.Length.Value, backward.Length.Value);
        }

        Dictionary<ISplittable, SlippableMedia.Target> Collect(out List<SlippableMedia.Content> contents)
            => CollectSplitTargets(backward, copies, batch, decoders, media.Durations, portals, backward.Start.Value, out contents);

        // Only what draws other times than its own, such as effects that sample other pictures of their drawable, uses the
        // measured shift of its clock.
        void RecordDuration(FilterEffect? effect, MediaTime duration)
        {
            if (effect is IContinuedInput or SteppedMotion) durations.TryAdd((ISplittable)effect, duration);
            if (effect != null)
                foreach (FilterEffect child in effect.GetNestedEffects()) RecordDuration(child, duration);
        }
    }

    // The back piece's controller keeps the uncut clip's place: frame-counting controllers keep counting its frames,
    // and one whose back piece begins before its target keeps whether the uncut clip had begun (#3894, #6296).
    private static bool ContinueControllerFrames(
        IReadOnlyList<MediaTimeMapping?> contentsAtCut, IReadOnlyList<SlippableMedia.Content> contents, MediaTime forwardDuration)
    {
        var written = new HashSet<DrawableTimeController>(ReferenceEqualityComparer.Instance);
        foreach ((MediaTimeMapping atCut, SlippableMedia.Content content) in PairContents(contentsAtCut, contents))
        {
            if (content.CreateMapping().AtMoment(MediaTime.Zero) is not { } atStart
                || atCut.ContinuedGridOffsets(forwardDuration, atStart) is not { } offsets)
                continue;

            foreach ((DrawableTimeController controller, MediaTime offset) in offsets)
            {
                if (written.Add(controller))
                    controller.GridOffset.Value = offset;
            }
        }

        return written.Count > 0;
    }

    // Both pieces hold the same controllers in the same order.
    private static IEnumerable<(MediaTimeMapping AtCut, SlippableMedia.Content Content)> PairContents(
        IReadOnlyList<MediaTimeMapping?> contentsAtCut, IReadOnlyList<SlippableMedia.Content> contents)
    {
        if (contentsAtCut.Count != contents.Count) yield break;
        for (int i = 0; i < contents.Count; i++)
            if (contentsAtCut[i] is { } atCut) yield return (atCut, contents[i]);
    }
}
