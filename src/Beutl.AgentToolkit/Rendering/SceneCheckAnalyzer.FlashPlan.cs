using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    // How many frames either side of a change count as part of it, for the rounding of times to frames and the
    // tolerance with which a cut meets a transition.
    private const int FlashPlanMarginFrames = 2;

    // The longest keyframe segment that still counts as a fast change.
    private static readonly MediaTime s_flashFastChange = MediaTime.FromSeconds(0.5);

    // Plans which of the frames a flash sweep measures it has to render. A frame is left out only when it must equal
    // the frame before it, and an equal frame adds no transition, so leaving it out cannot change a finding. That
    // holds when nothing can differ between the two frames:
    // - the same Elements are on screen, so no Element starts, ends or takes part in a transition there;
    // - everything an Element draws is a still drawable, effect and brush whose properties hold a value or follow
    //   keyframes (see HasOnlyStillContent), and no keyframe segment that changes a value overlaps them.
    // Anything else counts as changing, so that an Element with a video, an expression, a script, a portal, a track
    // matte or any other drawable whose look can depend on the time is rendered on every frame it is on screen.
    // With fastChangesOnly, the frames that can differ only through smooth motion are left out as well: what stays is
    // the frames around cuts, around the jump of a hold and around keyframe segments of up to half a second, and nothing
    // that changes continuously. Seven transitions in a second take at least four such events, so a flicker built from
    // them is still found, and one built from a video or an expression is not.
    // times are window times, in increasing order; the first frame is always measured. Each element of the result says
    // whether to render that frame.
    internal static bool[] PlanFlashRenders(
        Scene scene,
        IReadOnlyList<MediaTime> times,
        Rational rate,
        bool fastChangesOnly = false
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(times);

        var plan = new bool[times.Count];
        if (times.Count == 0)
            return plan;

        MediaTime margin = MediaTime.FromFrames(FlashPlanMarginFrames, rate);
        // Differences of how many changes cover each frame, so that a long change costs no more than a short one.
        var covers = new int[times.Count + 1];
        TimeRange sweepRange = TimeRange.FromRange(
            scene.FromWindowTime(times[0]) - margin,
            scene.FromWindowTime(times[^1]) + margin
        );

        foreach (Element element in scene.Children)
        {
            // A disabled Element is never on screen.
            if (!element.IsEnabled.Value)
                continue;

            TimeRange range = element.Range;
            if (range.End < sweepRange.Start || range.Start > sweepRange.End)
                continue;

            Mark(range.Start, range.Start);
            Mark(range.End, range.End);

            List<object> objects = [.. ChildObjects.Walk(element, static child => SkipMotionChild(child, null))];
            // An object with a time range of its own is still drawn outside it, while its keyframes are measured within
            // that range alone, so its Element is rendered on every frame it is on screen.
            if (
                (!fastChangesOnly && (element.HasTrackMatte || !HasOnlyStillContent(element, objects, out _)))
                || objects.Any(item => item is EngineObject obj && HasRangeOfItsOwn(obj, range))
            )
            {
                Mark(range.Start, range.End);
                continue;
            }

            foreach (
                MotionSegment segment in CollectMotionSegments(
                    scene,
                    element,
                    EnumerateMotionAnimations(element, objects),
                    sweepRange,
                    CancellationToken.None
                )
            )
            {
                if (segment.Category != EasingCategory.Hold)
                {
                    if (!fastChangesOnly || segment.Range.Duration <= s_flashFastChange)
                    {
                        Mark(segment.Range.Start, segment.Range.End);
                    }
                }
                else if (segment.MovesInRange)
                {
                    // A hold keeps its value until the key that ends it, so only that instant changes a frame.
                    Mark(segment.Range.End, segment.Range.End);
                }
            }
        }

        // A transition draws its Elements past their own ranges, and its picture follows its progress throughout.
        foreach (Element element in ElementTransitions.GetParticipants(scene))
        {
            if (ElementTransitions.GetBoundaryAtStart(element) is { } start)
                Mark(start.Region.Start, start.Region.End);
            if (ElementTransitions.GetBoundaryAtEnd(element) is { } end)
                Mark(end.Region.Start, end.Region.End);
        }

        int active = 0;
        for (int index = 0; index < plan.Length; index++)
        {
            active += covers[index];
            plan[index] = active > 0;
        }

        plan[0] = true;
        return plan;

        // from and to are on the scene's own timeline, and the frames within margin of them are marked.
        void Mark(MediaTime from, MediaTime to)
        {
            MediaTime low = scene.ToWindowTime(from - margin);
            MediaTime high = scene.ToWindowTime(to + margin);
            int first = FirstIndexAtOrAfter(times, low);
            int last = FirstIndexAtOrAfter(times, high + new MediaTime(1)) - 1;
            if (first > last)
                return;

            covers[first]++;
            covers[last + 1]--;
        }
    }

    // Whether the keyframes of obj are measured within a range other than its Element's, as ResolveOwnerRange picks it.
    private static bool HasRangeOfItsOwn(EngineObject obj, TimeRange elementRange) =>
        obj.TimeRange.Value.Duration > MediaTime.Zero && obj.TimeRange.Value != elementRange;

    // The index of the first time that is not before time, or times.Count.
    private static int FirstIndexAtOrAfter(IReadOnlyList<MediaTime> times, MediaTime time)
    {
        int low = 0;
        int high = times.Count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (times[middle] < time)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }
}
