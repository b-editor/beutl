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

    // To the nearest frames. A rest of less than a frame goes with the part.
    public static IReadOnlyList<TimeRange> Plan(Scene scene, Element element, IEnumerable<TimeRange> ranges)
    {
        MediaTime frame = SceneTimeRangeService.GetFrameDuration(scene);
        MediaTime first = element.Start.Value;
        MediaTime last = element.Range.End;
        var result = new List<TimeRange>();
        foreach (TimeRange range in ranges.OrderBy(static range => range.Start))
        {
            MediaTime start = SceneTimeRangeService.SnapToFrame(scene, range.Start);
            MediaTime end = SceneTimeRangeService.SnapToFrame(scene, range.End);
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

    // Brings back what was taken out between two pieces of one recording, but for the parts that stay out. These count from the end of the
    // first piece. The first piece, and what is linked with it, runs on into the missing part.
    public bool Restore(Scene scene, Element before, MediaTime missing, IReadOnlyList<TimeRange> stillOut, string name)
    {
        missing = SceneTimeRangeService.SnapToFrame(scene, missing);
        Element[] linked = GetLinked(scene, before);
        if (missing <= MediaTime.Zero || linked.Any(scene.IsElementLocked))
            return false;
        MediaTime end = before.Range.End;
        history.ExecuteInTransaction(() =>
        {
            MakeRoom(scene, end, missing);
            foreach (Element element in linked)
            {
                if (element.Range.End == end)
                    element.Length.Value += missing;
            }

            SilenceSplitRequest[] requests = PlanAll(
                scene, [new SceneRangeCut(before, [.. stillOut.Select(range => new TimeRange(range.Start + end, range.Duration))])]);
            if (requests.Length > 0)
                Cut(scene, requests);
        }, name);
        return true;
    }

    private static SilenceSplitRequest[] PlanAll(Scene scene, IReadOnlyList<SceneRangeCut> cuts)
        =>
        [
            .. cuts.GroupBy(cut => (object?)scene.FindGroup(cut.Element.Id.Value) ?? cut.Element)
                .Select(group => (group.First().Element, Ranges: Plan(scene, group.First().Element, group.SelectMany(static cut => cut.Ranges))))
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

    private static void CloseUp(Scene scene, List<TimeRange> gaps)
    {
        foreach (IGrouping<int, Element> layer in scene.Children.GroupBy(static element => element.ZIndex.Value).ToArray())
        {
            if (scene.IsLayerLocked(layer.Key))
                continue;
            // Nothing may land on what goes on over a gap, nor pass what is locked.
            MediaTime free = MediaTime.MinValue;
            foreach (Element element in layer.OrderBy(static element => element.Start.Value).ToArray())
            {
                if (!scene.IsElementLocked(element))
                {
                    MediaTime start = Map(element.Start.Value);
                    if (start < free)
                        start = free;
                    if (start < element.Start.Value)
                        element.Start.Value = start;
                }

                free = element.Range.End;
            }
        }

        MediaTime Map(MediaTime time)
        {
            MediaTime gone = MediaTime.Zero;
            foreach (TimeRange gap in gaps)
            {
                if (gap.Start >= time)
                    break;
                gone += (gap.End < time ? gap.End : time) - gap.Start;
            }

            return time - gone;
        }
    }

    private static void MakeRoom(Scene scene, MediaTime from, MediaTime length)
    {
        foreach (Element element in scene.Children.Where(element => element.Start.Value >= from).ToArray())
        {
            if (!scene.IsElementLocked(element))
                element.Start.Value += length;
        }
    }

    private static Element[] GetLinked(Scene scene, Element element)
        => scene.FindGroup(element.Id.Value) is { } group
            ? [.. scene.Children.Where(other => group.Contains(other.Id.Value))]
            : [element];
}
