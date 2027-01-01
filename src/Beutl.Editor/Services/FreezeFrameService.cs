using System.Collections.Immutable;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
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
            MediaTime?[][] positions = [.. stopping.Select(item => GetPositions(item, at))];
            Element[] after = SplitAt(scene, stopping, at);
            stills = [.. after.Select(item => CopyForStill(scene, item))];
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

            foreach ((Element still, MediaTime?[] shown) in stills.Zip(positions))
            {
                still.ExitTransition.Value = null;
                scene.AddChild(still, ElementOverlapHandling.Allow, autoAdjustDuration: false);
                Stop(still, still.Objects, shown);
                still.Length.Value = length;
                foreach (Sound sound in still.Objects.OfType<Sound>())
                    SetConstant(sound.Gain, 0);
            }

            if (stills.Length > 1)
                scene.Groups.Add([.. stills.Select(static still => still.Id.Value)]);
            scene.ExtendDurationToCover(scene.Children.Max(static item => item.Range.End), configuration.AutoAdjustSceneDuration.Value);
        }, CommandNames.InsertFreezeFrame);
        return stills;
    }

    // Stops the picture up to the end of the element, and those of the videos linked with it. The sound goes on, and nothing gets longer.
    // Gives what stands still, that of the element first.
    public IReadOnlyList<Element> FreezeToEnd(Scene scene, Element element, MediaTime at)
    {
        Element[] stopping =
        [
            element, .. SceneRangeCutService.GetLinked(scene, element).Where(item => item != element && CanFreeze(scene, item, at)),
        ];
        ImmutableHashSet<Guid>? group = scene.FindGroup(element.Id.Value);
        Element[] stills = [];
        history.ExecuteInTransaction(() =>
        {
            MediaTime?[][] positions = [.. stopping.Select(item => GetPositions(item, at))];
            stills = SplitAt(scene, stopping, at);
            foreach ((Element still, MediaTime?[] shown) in stills.Zip(positions))
                Stop(still, still.Objects.Where(static obj => obj is not Sound), shown);

            // They stay with the sound that ends with them.
            Guid[] added = [.. stills.Select(static still => still.Id.Value).Where(id => group?.Contains(id) == false)];
            if (group is null || added.Length == 0) return;
            scene.RemoveElementsFromGroups(added);
            int index = scene.Groups.IndexOf(group);
            scene.Groups.RemoveAt(index);
            scene.Groups.Insert(index, group.Union(added));
        }, CommandNames.FreezeToEnd);
        return stills;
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

    // Where in its media each source is at that time, or null for one whose place cannot be told.
    private MediaTime?[] GetPositions(Element element, MediaTime at)
    {
        MediaTime time = at > element.Start.Value ? at - element.Start.Value : MediaTime.Zero;
        return
        [
            .. GetMoments(element, GetSources(element), time).Select(MediaTime? (item) =>
                item is { Moment: { } moment, Source: ITimeMappedSource source }
                    ? (MediaTime)SceneInputOperations.Evaluate(source.OffsetPosition, element.Start.Value + moment.ContextTime(time))!
                      + moment.SourcePosition(time)
                    : null),
        ];
    }

    // Effects and visualizers that draw what was before a cut play nothing of their own.
    private static List<ISplittable> GetSources(Element element)
        => [.. ElementStructureService.OwnedSplittables(element).Where(static item => item is not IContinuedInput)];

    private IEnumerable<(ISplittable Source, SlippableMedia.Target? Moment)> GetMoments(
        Element element, List<ISplittable> sources, MediaTime time)
    {
        Dictionary<ISplittable, SlippableMedia.Target> targets = ElementStructureService.CollectSplitTargets(element, sources, null, decoders);
        return sources.Select(source => (source, targets.GetValueOrDefault(source)?.AtMoment(time)));
    }

    // The keyframes give way to the values that they have as the element begins.
    private void Stop(Element still, IEnumerable<EngineObject> objects, MediaTime?[] positions)
    {
        List<ISplittable> sources = GetSources(still);
        // A time controller shows a source, with its effects and the group it is in, at another time than that of the element.
        Dictionary<ISplittable, MediaTime> times = GetMoments(still, sources, MediaTime.Zero)
            .ToDictionary(static item => item.Source, static item => item.Moment?.ContextTime(MediaTime.Zero) ?? MediaTime.Zero);
        foreach (EngineObject root in objects.ToArray())
        {
            EngineObject[] all = GetAll(root);
            MediaTime own = root is INestedInputs && sources.Find(source => all.Contains((EngineObject)source)) is { } first
                ? times[first] : MediaTime.Zero;
            var owners = new Dictionary<EngineObject, MediaTime>(ReferenceEqualityComparer.Instance);
            foreach (ISplittable source in sources.Where(source => all.Contains((EngineObject)source)))
            {
                foreach (EngineObject obj in GetAll((EngineObject)source))
                    owners[obj] = times[source];
            }

            foreach (EngineObject obj in all)
            {
                foreach (IProperty property in obj.Properties)
                {
                    // Below an expression they show nothing.
                    if (property is IExpressionProperty { HasExpression: true } || property.GetPropertyAnimation() is null) continue;
                    object? value = SceneInputOperations.Evaluate(property, still.Start.Value + owners.GetValueOrDefault(obj, own));
                    property.SetPropertyAnimation(null);
                    property.Value = ObjectRegeneration.CopyOwnedValue(value);
                }
            }

            for (int i = 0; i < sources.Count; i++)
            {
                if (sources[i] is not ITimeMappedSource { Speed: { } speed } source || !all.Contains((EngineObject)sources[i])) continue;
                SetConstant(speed, 0);
                if (positions[i] is not { } position) continue;
                source.OffsetPosition.Expression = null;
                source.OffsetPosition.Value = position;
            }
        }

        static EngineObject[] GetAll(EngineObject root) => [.. ChildObjects.Walk(root, static obj => obj is ProjectItem).OfType<EngineObject>()];
    }

    private static void SetConstant(IExpressionProperty<float> property, float value)
    {
        property.Expression = null;
        // It would come back from below the expression.
        property.SetPropertyAnimation(null);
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
