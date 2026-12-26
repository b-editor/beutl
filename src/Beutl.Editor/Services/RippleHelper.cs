using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// Each call must run inside the caller's open history transaction so the
// shift records into the same undo entry as the triggering operation.
// A group that shifts takes its content along (Scene.IncludeContentsWithRoom).
internal static class RippleHelper
{
    public static void ShiftAfter(
        Scene scene,
        int zIndex,
        MediaTime anchorEnd,
        MediaTime delta,
        IReadOnlyCollection<Element> except
    ) => ShiftAfter(scene, [zIndex], anchorEnd, delta, except);

    // Shifts the layers in one step: an element moves once, on its own layer or with its group.
    public static void ShiftAfter(
        Scene scene,
        IEnumerable<int> layers,
        MediaTime anchorEnd,
        MediaTime delta,
        IReadOnlyCollection<Element> except
    ) =>
        ShiftUntilBlocked(scene, layers, delta, closes: delta < MediaTime.Zero, layer =>
            scene
                .Children.Where(e =>
                    e.ZIndex.Value == layer
                    && !except.Contains(e)
                    && !scene.IsElementLocked(e)
                    && e.Start.Value >= anchorEnd
                )
                .OrderBy(e => e.Start.Value)
        );

    public static void ShiftBefore(
        Scene scene,
        int zIndex,
        MediaTime anchorStart,
        MediaTime delta,
        IReadOnlyCollection<Element> except
    ) => ShiftBefore(scene, [zIndex], anchorStart, delta, except);

    public static void ShiftBefore(
        Scene scene,
        IEnumerable<int> layers,
        MediaTime anchorStart,
        MediaTime delta,
        IReadOnlyCollection<Element> except
    ) => ShiftUntilBlocked(scene, layers, delta, closes: delta > MediaTime.Zero, layer =>
        {
            IEnumerable<Element> toShift = scene.Children.Where(e =>
                e.ZIndex.Value == layer
                && !except.Contains(e)
                && e.Range.End <= anchorStart
                && !scene.IsElementLocked(e)
            );

            // A locked element is an immovable anchor in both directions, so the ripple stops before any
            // element lands on it. Process in travel order — rightmost first for a right pull (delta > 0),
            // leftmost first for a left push (delta < 0) — so a block also halts the elements behind it.
            // The timeline floor for a left push is enforced by the caller's ClampRippleStart.
            return delta > MediaTime.Zero
                ? toShift.OrderByDescending(e => e.Start.Value)
                : toShift.OrderBy(e => e.Start.Value);
        });

    // Includes elements whose file recovery keeps: shifting one would not be saved.
    private static Element[] LockedOnLayer(Scene scene, int zIndex) =>
        scene.Children.Where(e => e.ZIndex.Value == zIndex && scene.IsElementLocked(e)).ToArray();

    private static void ShiftUntilBlocked(
        Scene scene,
        IEnumerable<int> layers,
        MediaTime delta,
        bool closes,
        Func<int, IEnumerable<Element>> getCandidates
    )
    {
        if (delta == MediaTime.Zero)
            return;

        var toShift = new List<Element>();
        foreach (int layer in layers)
        {
            // A locked neighbor stays anchored — shifting it would bypass the lock.
            if (scene.IsLayerLocked(layer))
                continue;

            Element[] lockedOnLayer = LockedOnLayer(scene, layer);
            toShift.AddRange(
                getCandidates(layer)
                    .TakeWhile(e =>
                    {
                        // A locked element blocks an element that would pass over it, not only one that would land on it.
                        TimeRange destination = e.Range.WithStart(e.Start.Value + delta);
                        TimeRange swept = e.Range.Union(destination);
                        if (Array.Exists(lockedOnLayer, l => swept.Intersects(l.Range)))
                            return false;

                        // A gap stays open rather than putting an element into a locked group. What makes room for a longer element
                        // has to go on, or the two would overlap.
                        return !closes || !scene.IsPlaceLocked(e, layer, destination);
                    })
            );
        }

        foreach (Element e in scene.IncludeContentsWithRoom(toShift, delta))
        {
            e.Start.Value += delta;
        }
    }

    // The layers that change with the length of an element: its own, and for a group those that it holds.
    internal static IEnumerable<int> GetLayers(Scene scene, Element element)
    {
        int first = element.ZIndex.Value;
        yield return first;
        if (GroupElement.Of(element) is not { } group)
            yield break;

        long last = Math.Min(group.LastLayer, scene.GetFirstFreeLayer() - 1);
        for (int layer = first + 1; layer <= last; layer++)
            yield return layer;
    }

    // removed carries each removed element's (ZIndex, End, Length), taken before the removal.
    // OrderByDescending(End) is load-bearing: processing right-to-left keeps
    // non-contiguous multi-element ripple correct. Equal gaps on several layers close in one step.
    public static void ShiftAfterRemoved(
        Scene scene,
        IReadOnlyList<(int ZIndex, MediaTime End, MediaTime Length)> removed
    )
    {
        foreach (var gap in removed.GroupBy(r => (r.End, r.Length), r => r.ZIndex).OrderByDescending(g => g.Key.End))
        {
            ShiftAfter(scene, gap.Distinct(), gap.Key.End, -gap.Key.Length, Array.Empty<Element>());
        }
    }

    public static void RemoveAndShiftAfter(
        Scene scene,
        IReadOnlyList<Element> elements,
        bool ripple,
        Action<Element> removeElement
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        ArgumentNullException.ThrowIfNull(removeElement);

        // A group leaves a gap of its length on all of its layers, and what is in it none of its own.
        GroupElement[] groups = [.. scene.GroupElements.Where(group => elements.Contains(group.Element))];
        (int ZIndex, TimeRange Range, bool IsOwnLayer)[] removed = ripple
            ? elements
                .Where(e => !Array.Exists(groups, group => group.Holds(e)))
                .SelectMany(e => GetLayers(scene, e).Select(layer => (layer, e.Range, layer == e.ZIndex.Value)))
                .ToArray()
            : [];

        foreach (Element element in elements.ToArray())
        {
            removeElement(element);
        }

        if (ripple)
        {
            // What stays behind of a group's content leaves no gap on its layer.
            ShiftAfterRemoved(
                scene,
                [
                    .. removed
                        .Where(gap => gap.IsOwnLayer || !scene.ElementIndex.Intersects(gap.ZIndex, gap.Range))
                        .Select(gap => (gap.ZIndex, gap.Range.End, gap.Range.Duration)),
                ]
            );
        }
    }
}
