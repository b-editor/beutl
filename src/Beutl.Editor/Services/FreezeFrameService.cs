using System.Collections.Immutable;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// Lets the picture of a video stand still from a moment on. What stands still is the same video at a speed of 0%, so that it keeps its place
// and its effects, and can be made as long as one likes.
internal sealed class FreezeFrameService(HistoryManager history, EditorConfig configuration, DecoderRegistry decoders)
{
    // Whether the element shows a video that goes on at that time.
    public static bool CanFreeze(Scene scene, Element element, MediaTime at)
        => !scene.IsElementLocked(element) && IsThere(scene, element, at) && IsRunningVideo(element);

    // Whether all that the element plays stands still.
    public static bool StandsStill(Element element)
    {
        bool isAny = false;
        foreach (IExpressionProperty<float> speed in GetSpeeds(element))
        {
            if (speed.Value != 0 || speed.Expression is not null) return false;
            isAny = true;
        }

        return isAny;
    }

    // Puts a still between what is before that time and what comes after it, on every layer, and gives what has been put in, the picture
    // first. The sounds linked with the video are silent for as long. Null when something locked is in the way, and nothing has changed.
    public IReadOnlyList<Element>? Insert(Scene scene, Element element, MediaTime at, MediaTime length)
    {
        // A linked picture or title goes on, as the others do.
        Element[] stopping =
        [
            element,
            .. SceneRangeCutService.GetLinked(scene, element).Where(item => item != element && IsThere(scene, item, at) && Plays(item)),
        ];
        // The groups grow with what is put into them, also where they start with it.
        HashSet<Element> holding =
            [.. scene.GroupElements.Where(group => group.GetMembers(scene).Contains(element)).Select(static group => group.Element)];
        HashSet<Element> stays = SceneRangeCutService.FindFixed(scene);
        if (stopping.Concat(holding).Any(stays.Contains) || stays.Any(item => StartsFrom(scene, item, at)))
            return null;

        Element[] stills = [];
        history.ExecuteInTransaction(() =>
        {
            Element[] after = SplitAt(scene, stopping, at);
            (Element Still, MediaTime?[] Positions)[] copies = [.. after.Select(item => (CopyForStill(scene, item), GetPositions(item)))];
            foreach (Element item in after)
                item.EnterTransition.Value = null;
            foreach (Element item in scene.Children.ToArray())
            {
                if (holding.Contains(item))
                    Extend(item, at, length);
                else if (StartsFrom(scene, item, at))
                    item.Start.Value += length;
                else if (IsThere(scene, item, at) && !stays.Contains(item) && !Plays(item))
                    Extend(item, at, length);
            }

            foreach ((Element still, MediaTime?[] positions) in copies)
            {
                still.ExitTransition.Value = null;
                scene.AddChild(still, ElementOverlapHandling.Allow, autoAdjustDuration: false);
                still.Length.Value = length;
                Stop(scene, still, still.Objects, positions);
                foreach (Sound sound in still.Objects.OfType<Sound>())
                    SetConstant(sound.Gain, 0);
            }

            stills = [.. copies.Select(static copy => copy.Still)];
            if (stills.Length > 1)
                scene.Groups.Add([.. stills.Select(static still => still.Id.Value)]);
            scene.ExtendDurationToCover(scene.Children.Max(static item => item.Range.End), configuration.AutoAdjustSceneDuration.Value);
        }, CommandNames.InsertFreezeFrame);
        return stills;
    }

    // Stops the picture up to the end of the element. The sound goes on, and nothing gets longer. Gives what stands still.
    public Element FreezeToEnd(Scene scene, Element element, MediaTime at)
    {
        Element[] stopping =
        [
            element, .. SceneRangeCutService.GetLinked(scene, element).Where(item => item != element && CanFreeze(scene, item, at)),
        ];
        ImmutableHashSet<Guid>? group = scene.FindGroup(element.Id.Value);
        Element[] stills = [];
        history.ExecuteInTransaction(() =>
        {
            stills = SplitAt(scene, stopping, at);
            foreach (Element still in stills)
                Stop(scene, still, still.Objects.Where(static obj => obj is not Sound), GetPositions(still));

            // They stay with the sound that ends with them.
            Guid[] added = [.. stills.Select(static still => still.Id.Value).Where(id => group?.Contains(id) == false)];
            if (group is null || added.Length == 0) return;
            scene.RemoveElementsFromGroups(added);
            int index = scene.Groups.IndexOf(group);
            scene.Groups.RemoveAt(index);
            scene.Groups.Insert(index, group.Union(added));
        }, CommandNames.FreezeToEnd);
        return stills[0];
    }

    // What of the elements goes on from that time, in the same order. One that starts there is left whole.
    private Element[] SplitAt(Scene scene, Element[] elements, MediaTime at)
    {
        Element[] split = [.. elements.Where(item => !StartsFrom(scene, item, at))];
        var backs = new Queue<Element>(ElementStructureService.SplitCore(scene, split, at, decoders, autoAdjustDuration: false));
        return [.. elements.Select(item => split.Contains(item) ? backs.Dequeue() : item)];
    }

    private static Element CopyForStill(Scene scene, Element item)
    {
        ObjectRegenerator.Regenerate(item, out Element still);
        still.Uri = ElementFileNaming.GetUri(scene.Uri!, still.Id.Value);
        still.Markers.Clear();
        return still;
    }

    // How far each source has got in its media as the element begins, from its offset, or null for one whose place cannot be told.
    private MediaTime?[] GetPositions(Element element)
    {
        List<ISplittable> sources = ElementStructureService.OwnedSplittables(element);
        Dictionary<ISplittable, SlippableMedia.Target> targets = ElementStructureService.CollectSplitTargets(element, sources, null, decoders);
        return
        [
            .. sources.Select(source => targets.TryGetValue(source, out SlippableMedia.Target? target) && target.IsMappingSupported
                ? target.AtMoment(MediaTime.Zero)?.SourcePosition(MediaTime.Zero)
                : null),
        ];
    }

    // The keyframes give way to the values that they have as the element begins.
    private static void Stop(Scene scene, Element still, IEnumerable<EngineObject> objects, MediaTime?[] positions)
    {
        List<ISplittable> sources = ElementStructureService.OwnedSplittables(still);
        foreach (object root in objects.ToArray())
        {
            EngineObject[] all = [.. ChildObjects.Walk(root, static obj => obj is ProjectItem).OfType<EngineObject>()];
            foreach (EngineObject obj in all)
            {
                foreach (IProperty property in obj.Properties)
                {
                    if (property.GetPropertyAnimation() is not { } animation) continue;
                    object? value = AnimationOperations.GetEditingValue(animation, still.Start.Value, scene, obj);
                    property.SetPropertyAnimation(null);
                    property.Value = ObjectRegeneration.CopyOwnedValue(value);
                }
            }

            for (int i = 0; i < sources.Count; i++)
            {
                if (sources[i] is not ITimeMappedSource { Speed: { } speed } source || !all.Contains((EngineObject)sources[i])) continue;
                SetConstant(speed, 0);
                if (positions[i] is { } position) source.OffsetPosition.Value += position;
            }
        }
    }

    private static void SetConstant(IExpressionProperty<float> property, float value)
    {
        property.Expression = null;
        property.Value = value;
    }

    // Lets an element go on for longer over that time.
    private static void Extend(Element element, MediaTime at, MediaTime length)
    {
        MediaTime from = at - element.Start.Value;
        element.Length.Value += length;
        if (from <= MediaTime.Zero) return;

        ElementStructureService.MoveLocalKeyFrames(element, time => time >= from ? time + length : time);
        foreach (ElementMarker marker in element.Markers)
        {
            if (marker.Time.Value >= from) marker.Time.Value += length;
        }
    }

    // An element that starts less than a frame earlier counts, as it cannot be split there.
    private static bool StartsFrom(Scene scene, Element element, MediaTime at)
        => at - SceneTimeRangeService.SnapToFrame(scene, element.Start.Value) < SceneTimeRangeService.GetFrameDuration(scene);

    private static bool IsThere(Scene scene, Element element, MediaTime at)
        => SceneTimeRangeService.SnapToFrame(scene, element.Start.Value) <= at
           && SceneTimeRangeService.SnapToFrame(scene, element.Range.End) - at >= SceneTimeRangeService.GetFrameDuration(scene);

    // Whether time goes on in what the element shows, or it can be heard.
    private static bool Plays(Element element)
        => element.Objects.Any(static obj => obj is Sound) || ElementStructureService.OwnedSplittables(element).Any(static item => item is ITimeMappedSource);

    private static bool IsRunningVideo(Element element)
        => ElementStructureService.OwnedSplittables(element).Any(static item => item is Drawable and ITimeMappedSource { Speed: not null })
           && !StandsStill(element);

    private static IEnumerable<IExpressionProperty<float>> GetSpeeds(Element element)
        => ElementStructureService.OwnedSplittables(element).OfType<ITimeMappedSource>().Select(static source => source.Speed).OfType<IExpressionProperty<float>>();
}
