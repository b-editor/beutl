using Beutl.Configuration;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal readonly record struct SceneRangeCut(Element Element, IReadOnlyList<TimeRange> Ranges);

// Takes parts of the time out of a scene: the elements that were asked for lose them, with those that are linked with them, and all that
// starts later moves up, on every layer. What goes on over such a part, such as music, stays whole.
internal sealed class SceneRangeCutService(HistoryManager history, EditorConfig configuration, DecoderRegistry decoders)
{
    private readonly SilenceSplitService _split = new(history, configuration, decoders);
    private readonly ElementResizeService _resize = new(history, configuration, decoders);

    // What does not keep the others from moving up where it goes on over a cut, as the subtitles, which are shortened afterwards.
    public IReadOnlySet<Element> Yielding { get; set; } = new HashSet<Element>();

    // To the nearest frames. A rest of less than a frame goes with the part.
    public static IReadOnlyList<TimeRange> Plan(Scene scene, Element element, IEnumerable<TimeRange> ranges)
    {
        MediaTime frame = SceneTimeRangeService.GetFrameDuration(scene);
        MediaTime first = element.Start.Value;
        MediaTime last = element.Range.End;
        var result = new List<TimeRange>();
        foreach (TimeRange range in ranges.OrderBy(static range => range.Start))
        {
            MediaTime start = range.Start.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
            MediaTime end = range.End.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
            if (start - first < frame)
                start = first;
            if (last - end < frame)
                end = last;
            if (result.Count > 0 && start - result[^1].End < frame)
                start = result[^1].End;
            if (end - start < frame)
                continue;
            if (result.Count > 0 && start == result[^1].End)
                result[^1] = TimeRange.FromRange(result[^1].Start, end);
            else
                result.Add(TimeRange.FromRange(start, end));
        }

        return result;
    }

    // Whether anything changed. Elements of one group are asked for once.
    public bool Cut(Scene scene, IReadOnlyList<SceneRangeCut> cuts, string name)
    {
        SilenceSplitRequest[] requests = PlanAll(scene, cuts);
        if (requests.Length == 0)
            return false;
        history.ExecuteInTransaction(() => Cut(scene, requests), name);
        return true;
    }

    // Brings back what was taken out after an element, but for the parts that stay out. These count from the end of the element, which runs on
    // into the missing part with what is linked with it.
    public bool Restore(Scene scene, Element before, MediaTime missing, IReadOnlyList<TimeRange> stillOut, string name)
    {
        missing = SceneTimeRangeService.SnapToFrame(scene, missing);
        if (missing <= MediaTime.Zero)
            return false;
        MediaTime end = before.Range.End;
        Element[] linked = [.. GetLinked(scene, before).Where(element => element.Range.End == end)];
        ThrowIfLocked(scene, linked, end, missing);
        history.ExecuteInTransaction(() =>
        {
            MakeRoom(scene, end, missing);
            foreach (Element element in linked)
                element.Length.Value += missing;
            CutAgain(scene, before, end, stillOut);
        }, name);
        return true;
    }

    // The same for what was taken out before an element, whose start goes back into it. The parts count from where that is then.
    public bool RestoreBefore(Scene scene, Element after, MediaTime missing, IReadOnlyList<TimeRange> stillOut, string name)
    {
        if (missing <= MediaTime.Zero)
            return false;
        MediaTime start = after.Start.Value;
        Element[] linked = [.. GetLinked(scene, after).Where(element => element.Start.Value == start)];
        ThrowIfLocked(scene, linked, start, missing);
        history.ExecuteInTransaction(() =>
        {
            MakeRoom(scene, start, missing);
            // A speed can leave the start of the media a rounding error nearer than it was. All go back by the same time, or the parts below
            // would leave less than a frame of one of them.
            MediaTime possible = -linked.Max(element => _resize.ClampStartTrim(scene, element, -missing));
            if ((missing - possible).ToSeconds() > SceneTimeRangeService.GetFrameDuration(scene).ToSeconds() / 2)
                throw new InvalidOperationException(Strings.Transcript_CannotRestore);
            if (possible != missing)
                MakeRoom(scene, start + missing, possible - missing);
            if (linked.Any(element => _resize.ApplyStartTrim(scene, element, -possible) != -possible))
                throw new InvalidOperationException(Strings.Transcript_CannotRestore);
            // The cut moved them the other way, so that they stayed with the picture and the sound.
            foreach (Element element in linked)
            {
                ElementStructureService.ShiftLocalKeyFrames(element, possible);
                foreach (ElementMarker marker in element.Markers)
                    marker.Time.Value += possible;
            }

            CutAgain(scene, after, start, stillOut);
        }, name);
        return true;
    }

    private void CutAgain(Scene scene, Element element, MediaTime origin, IReadOnlyList<TimeRange> stillOut)
    {
        SilenceSplitRequest[] requests = PlanAll(
            scene, [new SceneRangeCut(element, [.. stillOut.Select(range => new TimeRange(range.Start + origin, range.Duration))])]);
        if (requests.Length > 0)
            Cut(scene, requests);
    }

    private static SilenceSplitRequest[] PlanAll(Scene scene, IReadOnlyList<SceneRangeCut> cuts)
        =>
        [
            .. cuts.GroupBy(cut => (object?)scene.FindGroup(cut.Element.Id.Value) ?? cut.Element)
                // Each in its own element, as linked ones need not be equally long.
                .Select(group => (group.First().Element, Ranges: Unite(group.SelectMany(cut => Plan(scene, cut.Element, cut.Ranges)))))
                .Where(static cut => cut.Ranges.Count > 0)
                .Select(static cut => new SilenceSplitRequest(cut.Element, cut.Ranges)),
        ];

    private void Cut(Scene scene, SilenceSplitRequest[] requests)
    {
        _split.ApplyBatch(scene, requests, SilenceSplitMode.DeleteSilence, includeLinked: true, CancellationToken.None);
        CloseUp(scene, Unite(requests.SelectMany(static request => request.Ranges)));
    }

    private static List<TimeRange> Unite(IEnumerable<TimeRange> ranges)
    {
        var united = new List<TimeRange>();
        foreach (TimeRange range in ranges.OrderBy(static range => range.Start))
        {
            if (united.Count > 0 && range.Start <= united[^1].End)
                united[^1] = united[^1].Union(range);
            else
                united.Add(range);
        }

        return united;
    }

    private void CloseUp(Scene scene, List<TimeRange> gaps)
    {
        Element[][] layers =
        [
            .. scene.Children.GroupBy(static element => element.ZIndex.Value)
                .Select(static layer => layer.OrderBy(static element => element.Start.Value).ToArray()),
        ];
        // What is linked and would move by the same time does so, or picture and sound would drift apart where one of them has less room.
        Dictionary<Guid, Element> byId = scene.Children.ToDictionary(static element => element.Id.Value);
        Element[][] linked =
        [
            .. scene.Groups.SelectMany(group => group.Select(id => byId.GetValueOrDefault(id)).OfType<Element>().GroupBy(GetWay))
                .Select(static together => together.ToArray()).Where(static together => together.Length > 1),
        ];
        Dictionary<Element, MediaTime> ways = scene.Children.ToDictionary(
            static element => element, element => scene.IsElementLocked(element) ? MediaTime.Zero : GetWay(element));
        bool changes = true;
        while (changes)
        {
            changes = false;
            // Nothing may land on what goes on over a gap, nor pass what is locked.
            foreach (Element[] layer in layers)
            {
                MediaTime? free = null;
                // Elements of one layer can lie over each other, and then move alike.
                var over = new List<Element>();
                foreach (Element element in layer)
                {
                    foreach (Element earlier in over.Where(earlier => earlier.Range.End <= element.Start.Value))
                    {
                        MediaTime end = earlier.Range.End - ways[earlier];
                        if (free == null || end > free)
                            free = end;
                    }

                    over.RemoveAll(earlier => earlier.Range.End <= element.Start.Value);
                    if (free is { } least)
                        Limit(element, element.Start.Value - least);
                    foreach (Element earlier in over)
                        Limit(element, ways[earlier]);
                    if (!Yielding.Contains(element))
                        over.Add(element);
                }
            }

            foreach (Element[] together in linked)
            {
                MediaTime shortest = together.Min(element => ways[element]);
                foreach (Element element in together)
                    Limit(element, shortest);
            }
        }

        foreach ((Element element, MediaTime way) in ways)
        {
            if (way > MediaTime.Zero)
                element.Start.Value -= way;
        }

        void Limit(Element element, MediaTime way)
        {
            if (ways[element] <= way)
                return;
            ways[element] = way;
            changes = true;
        }

        MediaTime GetWay(Element element)
        {
            MediaTime time = element.Start.Value;
            MediaTime way = MediaTime.Zero;
            foreach (TimeRange gap in gaps)
            {
                if (gap.Start >= time)
                    break;
                way += (gap.End < time ? gap.End : time) - gap.Start;
            }

            return way;
        }
    }

    private static void MakeRoom(Scene scene, MediaTime from, MediaTime length)
    {
        HashSet<Element> stays = FindFixed(scene);
        foreach (Element element in scene.Children.Where(element => element.Start.Value >= from && !stays.Contains(element)).ToArray())
            element.Start.Value += length;
    }

    // What is locked, and what is linked with it, which stays beside it.
    internal static HashSet<Element> FindFixed(Scene scene)
        => [.. scene.Children.Where(scene.IsElementLocked).ToArray().SelectMany(element => GetLinked(scene, element))];

    // Whether something would land on an element that stays where it is.
    private static void ThrowIfLocked(Scene scene, Element[] growing, MediaTime from, MediaTime length)
    {
        HashSet<Element> stays = FindFixed(scene);
        bool isLocked = growing.Any(stays.Contains);
        Element[] moving = [.. scene.Children.Where(element => (element.Start.Value >= from || growing.Contains(element)) && !stays.Contains(element))];
        foreach (Element element in stays)
        {
            isLocked |= moving.Any(other => other.ZIndex.Value == element.ZIndex.Value
                && element.Start.Value >= other.Range.End && element.Start.Value < other.Range.End + length);
        }

        if (isLocked)
            throw new InvalidOperationException(Strings.Transcript_Locked);
    }

    internal static Element[] GetLinked(Scene scene, Element element)
        => scene.FindGroup(element.Id.Value) is { } group
            ? [.. scene.Children.Where(other => group.Contains(other.Id.Value))]
            : [element];
}
