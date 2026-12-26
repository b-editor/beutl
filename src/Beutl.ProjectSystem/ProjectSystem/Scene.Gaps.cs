using Beutl.JsonConverters;
using Beutl.Media;

namespace Beutl.ProjectSystem;

public partial class Scene
{
    /// <summary>
    /// Enumerates the gaps between adjacent elements on each ZIndex, ordered by
    /// ZIndex (ascending) then by gap start (ascending). A gap is the empty
    /// interval between one element's <see cref="Element.Range.End"/> and the
    /// next element's <see cref="Element.Start"/> on the same ZIndex when the
    /// next element starts strictly after the previous one ends. Overlapping
    /// or touching elements produce no gap, and the space before the first
    /// element on a ZIndex is not a gap.
    /// </summary>
    public IEnumerable<SceneGap> EnumerateGaps()
    {
        foreach (IGrouping<int, Element> zGroup in Children.GroupBy(e => e.ZIndex.Value).OrderBy(g => g.Key))
        {
            List<Element> sorted = zGroup.OrderBy(e => e.Start.Value).ThenBy(e => e.Range.End).ToList();

            // The anchor is the run's furthest-ending element, so it ends exactly at the gap start.
            Element coveredEndElement = sorted[0];
            MediaTime coveredEnd = coveredEndElement.Range.End;
            for (int i = 1; i < sorted.Count; i++)
            {
                Element next = sorted[i];
                if (next.Start.Value > coveredEnd)
                {
                    yield return new SceneGap(
                        zGroup.Key,
                        new TimeRange(coveredEnd, next.Start.Value - coveredEnd),
                        coveredEndElement
                    );
                }

                if (next.Range.End > coveredEnd)
                {
                    coveredEnd = next.Range.End;
                    coveredEndElement = next;
                }
            }
        }
    }

    /// <summary>
    /// Closes the first gap after the continuous-coverage run containing
    /// <paramref name="anchor"/> on <paramref name="anchor"/>'s ZIndex by
    /// shifting the subsequent unlocked elements on that ZIndex left by the gap
    /// size. An overlapping peer that extends the run past the anchor moves the
    /// target gap to the run's covered end. Returns <see langword="false"/> when
    /// there is no gap after the run (no next element, or the next element
    /// touches or overlaps the run), when the layer is locked, when a locked
    /// element blocks every shiftable follower, or when a follower would still
    /// overlap what stays after moving by the gap size, in which case nothing
    /// moves. Locked layers and locked elements are never moved; a locked element
    /// acts as an immovable barrier that halts the shift. Does not commit history;
    /// the caller owns the single <c>HistoryManager.Commit</c> boundary.
    /// </summary>
    public bool CloseGapAfter(Element anchor, bool autoAdjustDuration)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (anchor.HierarchicalParent is not Scene scene || !ReferenceEquals(scene, this))
            return false;

        int z = anchor.ZIndex.Value;
        // The gap to close is the first one after the coverage run that contains the anchor: every gap before the
        // run ends by the time the anchor starts, and every gap after it starts at or after the anchor's end.
        if (
            EnumerateGaps()
                .Where(g => g.ZIndex == z && g.Range.Start >= anchor.Range.End)
                .Select(g => (SceneGap?)g)
                .FirstOrDefault()
            is not { } gap
        )
        {
            return false;
        }

        // Moving by anything but the gap's width would not close this gap, so a clip that would still land on what
        // stays keeps it open rather than fitting around it.
        Element[] toShift = ShiftableAfter(z, gap.Range.End);
        MediaTime delta = -gap.Range.Duration;
        return toShift.Length != 0
            && MoveChildrenCore(
                [.. IncludeContentsWithRoom(toShift, delta)],
                0,
                delta,
                fitAroundConflicts: false,
                autoAdjustDuration
            );
    }

    /// <summary>
    /// Closes every gap between elements on the ZIndexes in <paramref name="layers"/>, or on every ZIndex when it is
    /// <see langword="null"/> (the space before the first element on a ZIndex is not closed). Returns the number of
    /// gaps closed. Each element moves once, by the gaps closed before it. Locked layers
    /// are skipped and locked elements are never moved; a locked element acts as
    /// an immovable barrier that halts the shift. The content of a group moves with
    /// it and keeps its place in it. Does not commit history; the caller owns the
    /// single commit boundary.
    /// </summary>
    public int CloseAllGaps(IReadOnlySet<int>? layers, bool autoAdjustDuration)
    {
        int closed = 0;
        MediaTime? movedEnd = null;
        // From the first layer down, so that a group takes its content along before the layers of the content are closed up.
        foreach (IGrouping<int, Element> layer in Children.GroupBy(e => e.ZIndex.Value).OrderBy(g => g.Key))
        {
            if ((layers == null || layers.Contains(layer.Key)) && !IsLayerLocked(layer.Key))
            {
                closed += CloseLayerGaps(layer, ref movedEnd);
            }
        }

        if (movedEnd is { } end)
            ExtendDurationToCover(end, autoAdjustDuration);

        return closed;
    }

    private int CloseLayerGaps(IEnumerable<Element> layer, ref MediaTime? movedEnd)
    {
        // Grouping by Start keeps same-start elements atomic, independent of Children enumeration order.
        IGrouping<MediaTime, Element>[] cohorts = [.. layer.GroupBy(e => e.Start.Value).OrderBy(g => g.Key)];
        var gaps = new MediaTime[cohorts.Length];
        var locked = new bool[cohorts.Length];

        MediaTime coveredEnd = cohorts[0].Key;
        var groupsSoFar = new HashSet<GroupElement>();
        for (int i = 0; i < cohorts.Length; i++)
        {
            if (cohorts[i].Key > coveredEnd)
                gaps[i] = cohorts[i].Key - coveredEnd;
            locked[i] = cohorts[i].Any(IsElementLocked) || StartsContentOfAGroup(cohorts[i], groupsSoFar);
            foreach (Element element in cohorts[i])
            {
                if (element.Range.End > coveredEnd)
                    coveredEnd = element.Range.End;
            }
        }

        // Which gaps close, from the right. A gap moves everything up to the next locked cohort, and stays open
        // when that would leave a clip on what stays, which depends on the gaps closed to its right. Empty elements
        // collide with nothing, so an empty locked cohort stops the shift but does not count as what stays.
        int closed = 0;
        MediaTime? wall = null;
        MediaTime? earliest = null;
        MediaTime? reach = null;
        for (int i = cohorts.Length - 1; i >= 0; i--)
        {
            if (locked[i])
            {
                wall = cohorts[i].Any(e => !e.Range.IsEmpty) ? cohorts[i].Key : earliest ?? wall;
                earliest = null;
                reach = null;
                continue;
            }

            foreach (Element element in cohorts[i])
            {
                if (element.Range.IsEmpty)
                    continue;

                earliest = cohorts[i].Key;
                if (reach is null || element.Range.End > reach)
                    reach = element.Range.End;
            }

            if (gaps[i] == MediaTime.Zero)
                continue;

            if (reach - gaps[i] > wall)
            {
                gaps[i] = MediaTime.Zero;
                continue;
            }

            earliest -= gaps[i];
            reach -= gaps[i];
            closed++;
        }

        MediaTime shift = MediaTime.Zero;
        for (int i = 0; i < cohorts.Length; i++)
        {
            shift = locked[i] ? MediaTime.Zero : shift + gaps[i];
            if (shift == MediaTime.Zero)
                continue;

            foreach (Element element in IncludeContentsWithRoom([.. cohorts[i]], -shift))
            {
                element.Start.Value -= shift;
                if (movedEnd is null || element.Range.End > movedEnd)
                    movedEnd = element.Range.End;
            }
        }

        return closed;
    }

    // Whether the elements are the first of a group on their layer, and in it for all of their time. Their place belongs to
    // the group, so they do not close up to what is before it.
    private bool StartsContentOfAGroup(IEnumerable<Element> elements, HashSet<GroupElement> groupsSoFar)
    {
        bool starts = false;
        foreach (GroupElement group in _groupElements)
        {
            TimeRange range = group.Element.Range;
            Element[] held = [.. elements.Where(group.Holds)];
            starts |=
                held.Length > 0
                && groupsSoFar.Add(group)
                && Array.Exists(held, element => element.Start.Value >= range.Start && element.Range.End <= range.End);
        }

        return starts;
    }

    // The elements at or after fromStart that a gap close may slide left, in timeline order. A locked
    // element (IsElementLocked, which includes recovery protection) is a hard wall: iteration stops at
    // the first locked start-group, so nothing at or beyond it shifts across the lock (elements before
    // it only move further left, never onto a lock).
    // Grouping by Start keeps same-start elements atomic, independent of Children enumeration order.
    private Element[] ShiftableAfter(int zIndex, MediaTime fromStart)
    {
        if (IsLayerLocked(zIndex))
            return [];

        var result = new List<Element>();
        foreach (
            IGrouping<MediaTime, Element> startGroup in Children
                .Where(e => e.ZIndex.Value == zIndex && e.Start.Value >= fromStart)
                .GroupBy(e => e.Start.Value)
                .OrderBy(g => g.Key)
        )
        {
            if (startGroup.Any(IsElementLocked))
                break;

            result.AddRange(startGroup);
        }

        return [.. result];
    }

    /// <summary>
    /// Returns the first gap (across all ZIndexes) that starts at or after
    /// <paramref name="currentTime"/>, or <see langword="null"/> when no such
    /// gap exists. A playhead sitting inside a gap starts past that gap, so it is
    /// skipped, but one resting exactly on a gap's start still finds it.
    /// </summary>
    /// <param name="searchRange">
    /// A gap that does not intersect this range is dropped, and the filter/ordering use the
    /// gap's intersection with the range, so a gap that merely straddles the range (its ends lie beyond
    /// a shortened or offset scene) is still reachable through its visible portion. The returned gap is
    /// the raw gap, unclamped — the caller decides how to clamp it for display.
    /// </param>
    public SceneGap? FindNextGap(MediaTime currentTime, TimeRange searchRange)
    {
        // A gap start within a tick of a frame, as after a clip from a template, counts as that frame.
        Rational rate = this.GetFrameRate();
        return EnumerateGaps()
            .Select(g => (Raw: g, Visible: ClampGap(g, searchRange)))
            .Where(x => x.Visible is { } v && MediaTimeJsonConverter.SnapToFrame(v.Range.Start, rate) >= currentTime)
            .OrderBy(x => x.Visible!.Value.Range.Start)
            .ThenBy(x => x.Visible!.Value.Range.End)
            .Select(x => (SceneGap?)x.Raw)
            .FirstOrDefault();
    }

    /// <summary>
    /// Returns the last gap (across all ZIndexes) that ends at or before
    /// <paramref name="currentTime"/>, or <see langword="null"/> when no such
    /// gap exists. A playhead sitting inside a gap ends before that gap, so it is
    /// skipped, but one resting exactly on a gap's end still finds it.
    /// </summary>
    /// <param name="searchRange">
    /// A gap that does not intersect this range is dropped, and the filter/ordering use the
    /// gap's intersection with the range, so a gap straddling the range stays reachable through its
    /// visible portion. The returned gap is the raw gap, unclamped.
    /// </param>
    public SceneGap? FindPreviousGap(MediaTime currentTime, TimeRange searchRange)
    {
        return EnumerateGaps()
            .Select(g => (Raw: g, Visible: ClampGap(g, searchRange)))
            .Where(x => x.Visible is { } v && v.Range.End <= currentTime)
            .OrderByDescending(x => x.Visible!.Value.Range.End)
            .ThenByDescending(x => x.Visible!.Value.Range.Start)
            .Select(x => (SceneGap?)x.Raw)
            .FirstOrDefault();
    }

    /// <summary>
    /// Returns the gap on <paramref name="zIndex"/> that contains <paramref name="time"/> (half-open,
    /// like <see cref="TimeRange.Contains(MediaTime)"/>), or <see langword="null"/> when the point is
    /// not inside a gap on that layer. Used to close the gap under a right-click position.
    /// </summary>
    public SceneGap? FindGapAt(MediaTime time, int zIndex)
    {
        return EnumerateGaps()
            .Where(g => g.ZIndex == zIndex && g.Range.Contains(time))
            .Select(g => (SceneGap?)g)
            .FirstOrDefault();
    }

    // The gap clamped to its intersection with range (ZIndex and Anchor preserved), or null when they
    // do not overlap with positive width — half-open, matching TimeRange, so a point-only touch at an
    // edge yields no gap. A straddling gap contributes its in-range slice instead of being dropped.
    private static SceneGap? ClampGap(SceneGap gap, TimeRange range)
    {
        MediaTime start = gap.Range.Start > range.Start ? gap.Range.Start : range.Start;
        MediaTime end = gap.Range.End < range.End ? gap.Range.End : range.End;
        return end > start ? gap with { Range = new TimeRange(start, end - start) } : null;
    }
}
