using System.Collections.Immutable;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal static class DuplicateHelper
{
    /// <summary>
    /// Expands the seed set to include every member of any group that overlaps it,
    /// so partial group selections still duplicate the whole group.
    /// </summary>
    public static HashSet<Guid> ExpandWithGroupSiblings(
        IEnumerable<Guid> seedIds,
        IEnumerable<ImmutableHashSet<Guid>> groups)
    {
        var ids = new HashSet<Guid>(seedIds);
        foreach (ImmutableHashSet<Guid> group in groups)
        {
            // Walk the group, not ids: Overlaps walks its argument, which costs groups × ids.
            if (group.Any(ids.Contains))
            {
                ids.UnionWith(group);
            }
        }

        return ids;
    }

    // The scene's elements among the seed and the rest of their groups, in scene order. A trim gesture
    // can also include the pressed element's group when that element is outside the selection.
    internal static Element[] FindWithGroupSiblings(Scene scene, IEnumerable<Guid> seedIds, Guid? anchorId = null)
    {
        HashSet<Guid> ids = ExpandWithGroupSiblings(seedIds, scene.Groups);
        if (anchorId is { } id && scene.FindGroup(id) is { } group)
        {
            ids.UnionWith(group);
        }

        return ids.Count == 0 ? [] : [.. scene.Children.Where(element => ids.Contains(element.Id.Value))];
    }

    // What an edit of the seed acts on, in scene order: the elements, those linked with them, and everything in the
    // groups among them.
    internal static Element[] FindTargets(Scene scene, IEnumerable<Guid> seedIds, Guid? anchorId = null)
    {
        Element[] targets = FindWithGroupSiblings(scene, seedIds, anchorId);
        while (true)
        {
            HashSet<Element> withContents = scene.IncludeGroupContents(targets);
            if (withContents.Count == targets.Length) return targets;

            // Something in a group can be linked with an element outside it.
            targets = FindWithGroupSiblings(scene, withContents.Select(element => element.Id.Value));
        }
    }

    // Adds a copy of obj, one of element's objects, as an element of its own that is drawn right over element: for the same time,
    // with the same transitions and matte, and in the same groups. What is drawn over element is drawn over the copy too. The
    // caller owns the history transaction.
    internal static (Element Element, EngineObject Object) AddCopyOf(Scene scene, Element element, EngineObject obj)
    {
        // The other objects go before the Ids are renewed, so that a reference to one of them still finds the original.
        Element alone = ObjectRegeneration.CopyForMove(element);
        EngineObject kept = alone.Objects[element.Objects.IndexOf(obj)];
        alone.Objects.Clear();
        alone.AddObject(kept);
        foreach (ElementMarker marker in alone.Markers.Where(marker => marker.TargetsProperty && marker.FindTarget(alone) is null).ToArray())
            alone.Markers.Remove(marker);
        ObjectRegenerator.Regenerate(alone, out Element copy);

        // A group is copied behind what it holds, or the copy would be a part of it.
        int row = (int)Math.Min(GroupElement.Of(element)?.LastLayer ?? element.ZIndex.Value, int.MaxValue - 1) + 1;
        copy.ZIndex.Value = row;
        GroupElement[] holders = [.. scene.GroupElements.Where(group => group.Holds(element))];
        // A matte on the nearest row keeps the one it has, though the copy can be nearer.
        int? matteRow = copy.HasTrackMatte && copy.MatteSourceKind.Value == MatteSourceKind.Layer ? copy.MatteSourceZIndex.Value : null;
        (Element Matte, (MediaTime Time, MediaTime Length, int? Row)[] Sources)[] mattes =
        [
            .. from other in scene.Children
               where other.HasTrackMatte && other.MatteSourceKind.Value != MatteSourceKind.Layer
                   && other.Range.Intersects(element.Range) && !scene.IsElementLocked(other)
               from matte in other == element ? new[] { other, copy } : [other]
               select (matte, FindMatteSources(other))
        ];

        SceneRowInsertion? insertion = null;
        if (scene.IsLayerLocked(row) || scene.ElementIndex.Overlaps(row, copy.Range)
            || scene.GroupElements.Any(group => group.Span.Holds(copy, row, copy.Range) != group.Holds(element)))
        {
            insertion = new SceneRowInsertion(scene, row, 1, new HashSet<Element>());
            if (insertion.CanApply)
            {
                insertion.Apply();
                foreach (GroupElement holder in holders.Where(holder => holder.CanResize && holder.LastLayer < row))
                    holder.Portal.Count.Value = row - holder.Layer;
            }
            else
            {
                insertion = null;
                copy.ZIndex.Value = ElementPlacementHelper.FindFreeLayer(scene, [copy], row)
                    ?? throw new InvalidOperationException("No free layer was found for the copy.");
            }
        }

        if (matteRow is { } source) SetMatteRow(copy, insertion?.GetRow(source) ?? source);

        if (scene.Uri is { } uri) copy.Uri = ElementFileNaming.GetUri(uri, copy.Id.Value);
        copy.KeepStartOnJoining();
        scene.AddChild(copy, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        foreach ((Element matte, (MediaTime Time, MediaTime Length, int? Row)[] sources) in mattes) KeepMatteSources(matte, sources);
        return (copy, copy.Objects[^1]);

        // The nearest row can change wherever an element starts or ends.
        (MediaTime Time, MediaTime Length, int? Row)[] FindMatteSources(Element matte)
        {
            TimeRange range = matte.Range;
            MediaTime[] times =
            [
                .. scene.Children.Where(other => other.Range.Intersects(range))
                    .SelectMany(other => new[] { other.Range.Start, other.Range.End })
                    .Where(range.Contains)
                    .Append(range.Start).Append(range.End)
                    .Distinct().Order()
            ];
            return [.. times.Zip(times.Skip(1), (time, next) => (time, next - time, matte.GetMatteSourceZIndex(scene, time)))];
        }

        // One fixed row cannot follow a source that moves between rows, so the choice that keeps the most time wins.
        void KeepMatteSources(Element matte, (MediaTime Time, MediaTime Length, int? Row)[] sources)
        {
            (MediaTime Time, MediaTime Length, int? Row)[] wanted =
                [.. sources.Select(span => (span.Time, span.Length, span.Row is { } old ? insertion?.GetRow(old) ?? old : (int?)null))];
            MediaTime kept = wanted.Where(span => matte.GetMatteSourceZIndex(scene, span.Time) == span.Row)
                .Aggregate(MediaTime.Zero, (sum, span) => sum + span.Length);
            if (matte != copy && kept == matte.Length.Value) return;

            int? best = null;
            foreach (int candidate in wanted.Select(span => span.Row).OfType<int>().Distinct())
            {
                // While the fixed row is empty, the matte has no source, as before.
                MediaTime length = wanted
                    .Where(span => span.Row == candidate
                        || (span.Row is null && !scene.Children.Any(other => other.ZIndex.Value == candidate && other.Range.Contains(span.Time))))
                    .Aggregate(MediaTime.Zero, (sum, span) => sum + span.Length);
                if (length > kept || (matte == copy && best is null && length == kept)) (best, kept) = (candidate, length);
            }

            if (best is { } chosen) SetMatteRow(matte, chosen);
        }

        static void SetMatteRow(Element matte, int row)
        {
            matte.MatteSourceKind.Value = MatteSourceKind.Layer;
            matte.MatteSourceZIndex.Value = row;
        }
    }

    // The groups as far as the copies reach, naming the copies. copies[i] is the copy of sources[i].
    internal static List<ImmutableHashSet<Guid>> MapGroups(
        IEnumerable<ImmutableHashSet<Guid>> groups,
        IReadOnlyList<Element> sources,
        IReadOnlyList<Element> copies)
    {
        var idMapping = new Dictionary<Guid, Guid>(sources.Count);
        for (int i = 0; i < sources.Count; i++)
        {
            idMapping[sources[i].Id.Value] = copies[i].Id.Value;
        }

        return groups
            .Select(g => g.Where(id => idMapping.ContainsKey(id))
                .Select(id => idMapping[id])
                .ToImmutableHashSet())
            .Where(g => g.Count >= 2)
            .ToList();
    }

    /// <summary>
    /// Returns true when placing duplicates of <paramref name="sourceElements"/> at the
    /// given anchor would land on a source clip (same ZIndex, intersecting TimeRange).
    /// Used by Alt+drag to skip the duplicate when the user has not moved far enough
    /// for the copy to clear the originals.
    /// </summary>
    public static bool WouldOverlapSources(
        IReadOnlyList<Element> sourceElements,
        MediaTime anchorStart,
        int anchorZIndex)
    {
        ArgumentNullException.ThrowIfNull(sourceElements);
        if (sourceElements.Count == 0) return false;

        (MediaTime minStart, int minZIndex) = ComputeMinOrigin(sourceElements);

        foreach (Element src in sourceElements)
        {
            MediaTime newStart = src.Start.Value - minStart + anchorStart;
            int newZIndex = src.ZIndex.Value - minZIndex + anchorZIndex;
            var newRange = new TimeRange(newStart, src.Length.Value);

            foreach (Element other in sourceElements)
            {
                if (other.ZIndex.Value == newZIndex && other.Range.Intersects(newRange))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the seed range for placement search. Uses the latest Range.End (not the
    /// latest Start) so a short trailing element does not shrink the range and let the
    /// spiral search land on top of a longer leading element.
    /// </summary>
    public static (TimeRange Range, int MinZIndex, int MaxZIndex) ComputePlacementRange(
        IReadOnlyList<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (elements.Count == 0)
        {
            throw new ArgumentException("Elements must not be empty.", nameof(elements));
        }

        MediaTime minStart = MediaTime.MaxValue;
        MediaTime maxEnd = MediaTime.MinValue;
        int minZIndex = int.MaxValue;
        int maxZIndex = int.MinValue;
        foreach (Element e in elements)
        {
            if (e.Start.Value < minStart) minStart = e.Start.Value;
            MediaTime end = e.Range.End;
            if (end > maxEnd) maxEnd = end;
            if (e.ZIndex.Value < minZIndex) minZIndex = e.ZIndex.Value;
            if (e.ZIndex.Value > maxZIndex) maxZIndex = e.ZIndex.Value;
        }

        return (new TimeRange(minStart, maxEnd - minStart), minZIndex, maxZIndex);
    }

    private static (MediaTime MinStart, int MinZIndex) ComputeMinOrigin(IReadOnlyList<Element> elements)
    {
        MediaTime minStart = MediaTime.MaxValue;
        int minZIndex = int.MaxValue;
        foreach (Element e in elements)
        {
            if (e.Start.Value < minStart) minStart = e.Start.Value;
            if (e.ZIndex.Value < minZIndex) minZIndex = e.ZIndex.Value;
        }

        return (minStart, minZIndex);
    }

    /// <summary>
    /// Places duplicated elements onto the scene. <paramref name="sourceElements"/> and
    /// <paramref name="newElements"/> use a positional zip mapping
    /// (<c>sourceElements[i] -&gt; newElements[i]</c>); <paramref name="scene"/>.<see cref="Scene.Uri"/>
    /// must be non-null.
    /// </summary>
    /// <remarks>
    /// Writes no file: each element gets its file when the scene is next saved. Not atomic: a failure can leave
    /// partial children behind. Each duplicate is fitted around what it overlaps as it is added.
    /// </remarks>
    public static void PlaceDuplicates(
        Scene scene,
        Element[] newElements,
        Element[] sourceElements,
        MediaTime anchorStart,
        int anchorZIndex, bool autoAdjustDuration = true)
        => PlaceDuplicates(scene, newElements, sourceElements, anchorStart, anchorZIndex, ElementOverlapHandling.Auto, autoAdjustDuration: autoAdjustDuration);

    /// <inheritdoc cref="PlaceDuplicates(Scene, Element[], Element[], MediaTime, int, bool)"/>
    /// <remarks>
    /// Writes no file, and is not atomic. <paramref name="overlapHandling"/> applies to each duplicate as it is
    /// added: a caller that found the anchor free for the whole set passes <see cref="ElementOverlapHandling.Allow"/>,
    /// so duplicates that overlap each other on one layer keep that overlap.
    /// </remarks>
    internal static void PlaceDuplicates(
        Scene scene,
        Element[] newElements,
        Element[] sourceElements,
        MediaTime anchorStart,
        int anchorZIndex,
        ElementOverlapHandling overlapHandling,
        IEnumerable<ImmutableHashSet<Guid>>? sourceGroups = null, bool autoAdjustDuration = true)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(newElements);
        ArgumentNullException.ThrowIfNull(sourceElements);

        if (newElements.Length == 0) return;
        if (newElements.Length != sourceElements.Length)
        {
            throw new ArgumentException(
                "newElements and sourceElements must have the same length (positional id mapping).",
                nameof(sourceElements));
        }

        if (scene.Uri is null)
        {
            throw new InvalidOperationException(
                "Cannot place duplicates: scene has no Uri. Save the project before duplicating.");
        }

        (MediaTime minStart, int minZIndex) = ComputeMinOrigin(newElements);
        List<(Element Matte, Element Source)> copiedMattes = Scene.FindMatteSourcesAmong(newElements);

        foreach (Element newElement in newElements)
        {
            newElement.Start.Value = newElement.Start.Value - minStart + anchorStart;
            newElement.KeepStartOnJoining();
            newElement.ZIndex.Value = newElement.ZIndex.Value - minZIndex + anchorZIndex;
            newElement.Uri = ElementFileNaming.GetUri(scene.Uri, newElement.Id.Value);
        }

        List<ImmutableHashSet<Guid>> newGroups = MapGroups(sourceGroups ?? scene.Groups, sourceElements, newElements);
        if (newGroups.Count > 0)
        {
            scene.Groups.AddRange(newGroups);
        }

        foreach (Element newElement in newElements)
        {
            scene.AddChild(newElement, overlapHandling, autoAdjustDuration);
        }

        // A matte follows a source copied with it, to the layer that copy ended up on: fitting it around what it
        // overlaps can move it off its layer. Any other layer the matte names still holds its source.
        foreach ((Element matte, Element source) in copiedMattes)
        {
            matte.MatteSourceZIndex.Value = source.ZIndex.Value;
        }
    }
}
