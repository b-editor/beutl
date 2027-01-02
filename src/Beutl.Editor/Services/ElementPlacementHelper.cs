using Beutl.Collections.Pooled;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

/// <summary>
/// The free place found for elements kept together, with the range, lowest layer and layer offsets they had when
/// it was found.
/// </summary>
internal readonly record struct GroupPlacement(
    TimeRange Range, int MinZIndex, IReadOnlySet<int> RowOffsets, MediaTime Start, int ZIndex)
{
    public MediaTime StartDelta => Start - Range.Start;

    public int LayerDelta => ZIndex - MinZIndex;
}

/// <summary>
/// Finds the anchor slot for clips inserted at a clicked position. Duplicate and paste share this
/// search so an occupied slot sends the clips to a free one instead of silently shortening them.
/// </summary>
internal static class ElementPlacementHelper
{
    private const int MaxSearchSteps = 100_000;

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ElementPlacementHelper));

    /// <summary>
    /// Spiral search around the clicked position for a non-overlapping slot,
    /// bounded by <see cref="MaxSearchSteps"/> so a packed timeline can't hang.
    /// Returns <see langword="null"/> when no free slot was found within the limit.
    /// </summary>
    /// <param name="rowOffsets">
    /// Layer offsets, from the anchor layer, that the inserted clips occupy. A sparse selection
    /// (layers 0 and 2) is not blocked by content or a lock on a layer it never lands on.
    /// </param>
    internal static (MediaTime Start, int ZIndex)? FindFreeAnchor(
        Scene scene,
        TimeRange range,
        IReadOnlySet<int> rowOffsets,
        IReadOnlySet<int> lockedRows,
        MediaTime clickedFrame,
        int clickedLayer)
    {
        MediaTime step = SceneTimeRangeService.GetFrameDuration(scene);
        MediaTime length = range.Duration;

        MediaTime newStart = clickedFrame;
        int newZIndex = clickedLayer;

        if (IsPlacementFree(scene, new TimeRange(newStart, length), newZIndex, rowOffsets, lockedRows))
        {
            return (newStart, newZIndex);
        }

        // 時計回り: 右→下→左→上
        int[] dx = [1, 0, -1, 0];
        int[] dz = [0, 1, 0, -1];

        int dir = 0;
        int stepLen = 1;
        int stepped = 0;
        int turnCount = 0;
        int searchSteps = 0;

        while (true)
        {
            newStart += new MediaTime(step.Flicks * dx[dir]);
            newZIndex += dz[dir];

            if (newStart < MediaTime.Zero) newStart = MediaTime.Zero;
            if (newZIndex < 0) newZIndex = 0;

            if (IsPlacementFree(scene, new TimeRange(newStart, length), newZIndex, rowOffsets, lockedRows))
            {
                return (newStart, newZIndex);
            }

            if (++searchSteps >= MaxSearchSteps)
            {
                s_logger.LogWarning(
                    "FindFreeAnchor gave up after {Steps} steps without finding a free slot.",
                    searchSteps);
                return null;
            }

            stepped++;
            if (stepped == stepLen)
            {
                stepped = 0;
                dir = (dir + 1) & 3;
                turnCount++;
                if ((turnCount & 1) == 0)
                    stepLen++;
            }
        }
    }

    /// <summary>
    /// Searches for a free place for <paramref name="elements"/> kept together, around <paramref name="start"/> and
    /// <paramref name="layer"/>, or around where they are when those are left out.
    /// Returns <see langword="null"/> when no free slot was found within the limit.
    /// </summary>
    internal static GroupPlacement? FindFreePlacement(
        Scene scene, IReadOnlyList<Element> elements, MediaTime? start = null, int? layer = null)
    {
        (TimeRange range, int minZIndex, _) = DuplicateHelper.ComputePlacementRange(elements);
        // Only rows an element actually lands on matter: a sparse selection (layers 0 and 2) must not be blocked by
        // content or a lock on layer 1.
        HashSet<int> rowOffsets = elements.Select(element => element.ZIndex.Value - minZIndex).ToHashSet();
        // Snapshot once: the bounded spiral search probes these per candidate.
        HashSet<int> lockedRows = GetLockedRows(scene);
        if (FindFreeAnchor(scene, range, rowOffsets, lockedRows, start ?? range.Start, layer ?? minZIndex)
            is not { } anchor)
        {
            return null;
        }

        return new GroupPlacement(range, minZIndex, rowOffsets, anchor.Start, anchor.ZIndex);
    }

    /// <summary>
    /// The first layer from <paramref name="layer"/> on where <paramref name="elements"/> have room, kept together, at the time they
    /// are at, or <see langword="null"/> when none was found within the limit.
    /// </summary>
    internal static int? FindFreeLayer(Scene scene, IReadOnlyList<Element> elements, int layer)
    {
        (TimeRange range, int minZIndex, _) = DuplicateHelper.ComputePlacementRange(elements);
        HashSet<int> rowOffsets = elements.Select(element => element.ZIndex.Value - minZIndex).ToHashSet();
        HashSet<int> lockedRows = GetLockedRows(scene);
        // A locked group can have any number of rows.
        for (int i = 0; i < MaxSearchSteps; i++)
        {
            if (IsPlacementFree(scene, range, layer + i, rowOffsets, lockedRows)) return layer + i;
        }

        return null;
    }

    /// <summary>
    /// The first layer after <paramref name="sources"/> where copies of them have room, kept together, at the time they are at,
    /// or <see langword="null"/> when none was found. The rows that groups hold count, empty ones too: the copies start after
    /// those of the sources, and a copied group takes in nothing that is there already and shares no rows with a group that
    /// does not hold its source.
    /// </summary>
    internal static int? FindLayerBesideSources(Scene scene, IReadOnlyList<Element> sources)
    {
        (TimeRange range, int minZIndex, int maxZIndex) = DuplicateHelper.ComputePlacementRange(sources);
        GroupElement[] groups = [.. sources.Select(GroupElement.Of).OfType<GroupElement>()];
        long last = groups.Aggregate((long)maxZIndex, (end, group) => Math.Max(end, group.LastLayer));
        if (last >= int.MaxValue) return null;
        if (groups.Length == 0) return FindFreeLayer(scene, sources, maxZIndex + 1);

        long extent = last - minZIndex;
        HashSet<int> rowOffsets = sources.Select(element => element.ZIndex.Value - minZIndex).ToHashSet();
        HashSet<int> lockedRows = GetLockedRows(scene);
        // A group can have any number of rows, so only what is there at its time is looked at.
        (GroupElement Group, long Offset, Element[] Beside, GroupElement[] Others)[] copies =
        [
            .. groups.Select(group =>
            {
                using var candidates = new PooledList<Element>();
                scene.ElementIndex.Query(group.Element.Range.Start, group.Element.Range.End, candidates);
                Element[] beside = [.. candidates.Where(other => other.ZIndex.Value > last && group.Span.TakesIn(other, other.Range))];
                GroupElement[] others =
                [
                    .. scene.GroupElements.Where(other => other.LastLayer > last
                                                          && other.Element.Range.Intersects(group.Element.Range)
                                                          && !other.Holds(group.Element))
                ];
                return (group, (long)group.Layer - minZIndex, beside, others);
            })
        ];

        long layer = last + 1;
        for (int i = 0; i < MaxSearchSteps && layer + extent < int.MaxValue; i++)
        {
            if (!IsPlacementFree(scene, range, (int)layer, rowOffsets, lockedRows))
            {
                layer++;
                continue;
            }

            long next = layer;
            foreach ((GroupElement group, long offset, Element[] beside, GroupElement[] others) in copies)
            {
                long first = layer + offset;
                long end = first + group.Rows;
                foreach (Element other in beside)
                {
                    int row = other.ZIndex.Value;
                    if (row > first && row <= end) next = Math.Max(next, row - offset);
                }

                foreach (GroupElement other in others)
                {
                    if (other.Layer <= end && other.LastLayer >= first) next = Math.Max(next, other.LastLayer + 1 - offset);
                }
            }

            if (next == layer) return (int)layer;
            layer = next;
        }

        return null;
    }

    /// <summary>The place for <paramref name="elements"/> kept together at exactly the given start and layer.</summary>
    internal static GroupPlacement PlaceAt(IReadOnlyList<Element> elements, MediaTime start, int layer)
    {
        (TimeRange range, int minZIndex, _) = DuplicateHelper.ComputePlacementRange(elements);
        return new GroupPlacement(
            range,
            minZIndex,
            elements.Select(element => element.ZIndex.Value - minZIndex).ToHashSet(),
            start,
            layer);
    }

    internal static void StackAboveScene(Scene scene, int firstFreeLayer, IReadOnlyList<Element> elements, bool keepsArrangement)
    {
        foreach (Element element in elements)
        {
            element.ZIndex.Value = scene.CountUnlockedLayers(firstFreeLayer, element.ZIndex.Value);
            // A matte in a set names a layer of the set, which has just moved.
            if (keepsArrangement
                && element.MatteSourceKind.Value == MatteSourceKind.Layer
                && element.MatteSourceZIndex.Value is { } source)
            {
                element.MatteSourceZIndex.Value = scene.CountUnlockedLayers(firstFreeLayer, source);
            }
        }
    }

    // Earlier items of the same batch also count when looking for a free place.
    internal static void PlaceTogether(Scene scene, IReadOnlyList<Element> elements)
    {
        GroupPlacement placement = FindFreePlacement(scene, elements)
            ?? throw new InvalidOperationException("No free place was found for elements that keep their arrangement.");
        MoveTogether(elements, placement.StartDelta, placement.LayerDelta);
    }

    // As PlaceTogether, but the elements stay at their time and only the layers from theirs on are searched.
    internal static void PlaceOnFreeLayers(Scene scene, IReadOnlyList<Element> elements)
    {
        int first = elements.Min(element => element.ZIndex.Value);
        int layer = FindFreeLayer(scene, elements, first)
            ?? throw new InvalidOperationException("No free layer was found for elements that keep their start.");
        MoveTogether(elements, MediaTime.Zero, layer - first);
    }

    // Nobody chose the layer, so a lock there is no reason to refuse. Null when no unlocked layer is left.
    internal static int? SkipLockedLayers(Scene scene, int layer, TimeRange range)
    {
        while (true)
        {
            if (scene.IsLayerLocked(layer))
            {
                if (layer == int.MaxValue) return null;
                layer++;
            }
            else if (scene.IsInLockedGroup(layer, range))
            {
                // A locked group can have any number of rows. Groups without a lock leave their rows usable.
                long last = scene.GroupElements
                    .Where(group => layer > group.Layer && layer <= group.LastLayer && group.Element.Range.Intersects(range)
                                    && (group.Element.IsLocked.Value || scene.IsInLockedGroup(group.Element)))
                    .Max(group => group.LastLayer);
                if (last >= int.MaxValue) return null;
                layer = (int)last + 1;
            }
            else
            {
                return layer;
            }
        }
    }

    // How far up elements that nobody chose a layer for have to move together, past locks. With keepsArrangement they need
    // free layers anyway. Others leave an overlap where they are to the scene, unless that would put them into a locked group,
    // and are not moved onto one. Null when no such layers are left.
    internal static int? FindUnlockedLayerDelta(Scene scene, IReadOnlyList<Element> elements, bool keepsArrangement)
    {
        bool needsRoom = keepsArrangement || elements.Any(scene.WouldFitIntoLockedGroup);
        (TimeRange range, int first, _) = DuplicateHelper.ComputePlacementRange(elements);
        int[] offsets = [.. elements.Select(element => element.ZIndex.Value - first).Distinct()];
        return FindUnlockedLayer(scene, first, offsets, range, needsRoom) - first;
    }

    // The first layer from first on where none of the rows at offsets is locked at range. They have to be free too, unless
    // needsRoom is false and they stay at first. Null when no such layer is left.
    internal static int? FindUnlockedLayer(Scene scene, int first, IReadOnlyCollection<int> offsets, TimeRange range, bool needsRoom)
    {
        long layer = first;
        while (true)
        {
            long shift = 0;
            foreach (int offset in offsets)
            {
                long row = layer + offset;
                if (row > int.MaxValue || SkipLockedLayers(scene, (int)row, range) is not { } unlocked) return null;
                shift = unlocked - row;
                if (shift > 0) break;
            }

            if (shift > 0)
            {
                layer += shift;
            }
            else if ((needsRoom || layer != first) && offsets.Any(offset => scene.ElementIndex.Overlaps((int)(layer + offset), range)))
            {
                layer++;
            }
            else
            {
                return (int)layer;
            }
        }
    }

    internal static HashSet<int> GetLockedRows(Scene scene)
        => scene.Layers.Where(layer => layer.IsLocked.Value).Select(layer => layer.ZIndex.Value).ToHashSet();

    /// <summary>
    /// Moves every element by the deltas. A matte that names its source layer moves with the elements, so it keeps
    /// the source it had among them, or its distance from them when they do not hold that layer.
    /// </summary>
    internal static void MoveTogether(IEnumerable<Element> elements, MediaTime startDelta, int layerDelta)
    {
        foreach (Element element in elements)
        {
            element.Start.Value += startDelta;
            element.ZIndex.Value += layerDelta;
            if (element.MatteSourceKind.Value == MatteSourceKind.Layer
                && element.MatteSourceZIndex.Value is { } source)
            {
                element.MatteSourceZIndex.Value = source + layerDelta;
            }
        }
    }

    internal static bool AnyDestinationRowLocked(
        int anchorZIndex, IReadOnlySet<int> rowOffsets, IReadOnlySet<int> lockedRows)
    {
        foreach (int offset in rowOffsets)
        {
            if (lockedRows.Contains(anchorZIndex + offset)) return true;
        }

        return false;
    }

    private static bool IsPlacementFree(
        Scene scene, TimeRange range, int anchorZIndex, IReadOnlySet<int> rowOffsets, IReadOnlySet<int> lockedRows)
        => !IsOverlapping(scene, range, anchorZIndex, rowOffsets)
           && !AnyDestinationRowLocked(anchorZIndex, rowOffsets, lockedRows)
           && !rowOffsets.Any(offset => scene.IsInLockedGroup(anchorZIndex + offset, range));

    private static bool IsOverlapping(
        Scene scene, TimeRange range, int anchorZIndex, IReadOnlySet<int> rowOffsets)
    {
        SceneElementIndex index = scene.ElementIndex;
        foreach (int offset in rowOffsets)
        {
            if (index.Overlaps(anchorZIndex + offset, range)) return true;
        }

        return false;
    }
}
