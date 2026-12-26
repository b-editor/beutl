using Beutl.Collections.Pooled;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class ElementGroupService : IElementGroupService
{
    private readonly HistoryManager _historyManager;
    private readonly EditorConfig _configuration;

    public ElementGroupService(HistoryManager historyManager, EditorConfig configuration)
    {
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
        _configuration = configuration;
    }

    public bool CanGroup(Scene scene, IReadOnlyCollection<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        return NewGroupPlan.Create(scene, elements) is not null;
    }

    public Element? Group(Scene scene, IReadOnlyCollection<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        if (NewGroupPlan.Create(scene, elements) is not { } plan)
            return null;

        Element? group = null;
        _historyManager.ExecuteInTransaction(
            () => group = plan.Apply(_configuration.AutoAdjustSceneDuration.Value),
            CommandNames.GroupElements
        );
        return group;
    }

    public bool CanUngroup(Scene scene, IReadOnlyCollection<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        return GetSeparableGroups(scene, elements).Length > 0;
    }

    public IReadOnlyList<Element> Ungroup(Scene scene, IReadOnlyCollection<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        GroupElement[] groups = GetSeparableGroups(scene, elements);
        if (groups.Length == 0)
            return [];

        HashSet<Element> released = scene.IncludeGroupContents(groups.Select(group => group.Element));
        _historyManager.ExecuteInTransaction(
            () =>
            {
                GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, groups.Select(group => group.Element));
                foreach (GroupElement group in groups)
                {
                    Element element = group.Element;
                    // An effect on the group has a portal of its own, which goes with it.
                    EngineObject[] own =
                    [
                        .. element.Objects.Where(obj =>
                            obj != group.Portal
                            && obj is not IFlowOperator
                            && !(obj is PortalObject portal && group.Covers(portal))
                        ),
                    ];
                    if (own.Length > 0)
                    {
                        foreach (EngineObject obj in element.Objects.Except(own).ToArray())
                            element.RemoveObject(obj);
                    }
                    else
                    {
                        scene.RemoveChild(element);
                        scene.RemoveElementsFromGroups([element.Id.Value]);
                        released.Remove(element);
                    }
                }

                boxes?.Apply();
            },
            CommandNames.UngroupElements
        );

        return [.. scene.Children.Where(released.Contains)];
    }

    // The outermost of the groups among the elements. Taking one apart that holds content of its own, inside its object,
    // would lose that content.
    private static GroupElement[] GetSeparableGroups(Scene scene, IReadOnlyCollection<Element> elements)
    {
        GroupElement[] groups = [.. scene.GroupElements.Where(group => elements.Contains(group.Element))];
        return
        [
            .. groups.Where(group =>
                !scene.IsElementLocked(group.Element)
                && !groups.Any(outer => outer.Holds(group.Element))
                && !group.HoldsOwnInput
            ),
        ];
    }

    public bool PutInto(
        Scene scene,
        Element group,
        IReadOnlyCollection<Element> elements,
        MediaTime deltaStart,
        int? row = null
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(elements);
        HashSet<Element> moving = [.. elements.Where(element => element != group && !scene.IsElementLocked(element))];
        if (moving.Count == 0 || GroupElement.Of(group) is not { } target)
            return false;

        int[] rows = GroupRoom.GetRows(scene, moving);
        MediaTime start = moving.Min(element => element.Start.Value);
        if (start + deltaStart < MediaTime.Zero)
            deltaStart = -start;
        (int Row, TimeRange Range)[] times =
        [
            .. moving.Select(element =>
                (Array.BinarySearch(rows, element.ZIndex.Value), element.Range.AddStart(deltaStart))
            ),
        ];
        if (
            row is { } taken
                ? !GroupRoom.CanInsert(scene, target, taken, rows.Length, moving)
                : !GroupRoom.CanMake(scene, target, rows.Length, moving, times)
        )
        {
            return false;
        }

        _historyManager.ExecuteInTransaction(
            () =>
            {
                // The groups that they leave close up.
                GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, moving);
                List<(Element Matte, Element Source)> mattes = Scene.FindMatteSourcesAmong(moving);
                if (row is not null)
                    new SceneRowInsertion(scene, row.Value, rows.Length, moving).Apply();
                int first = row
                    ?? GroupRoom.Make(scene, target, rows.Length, moving, times)
                    ?? throw new InvalidOperationException("The group cannot hold the elements.");
                foreach (Element element in moving)
                {
                    element.ZIndex.Value = first + Array.BinarySearch(rows, element.ZIndex.Value);
                    element.Start.Value += deltaStart;
                }

                foreach ((Element matte, Element source) in mattes)
                    matte.MatteSourceZIndex.Value = source.ZIndex.Value;
                GroupRoom.CutSpareRows(moving, first + rows.Length - 1);
                scene.ExtendDurationToCover(
                    moving.Max(element => element.Range.End),
                    _configuration.AutoAdjustSceneDuration.Value
                );
                boxes?.Apply();
            },
            CommandNames.MoveElement
        );
        return true;
    }

    public (Element Group, int Row)? FindTakenRows(
        Scene scene,
        IReadOnlyCollection<Element> elements,
        Element anchor,
        MediaTime deltaStart,
        int deltaLayer
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        ArgumentNullException.ThrowIfNull(anchor);
        // Along its own row an element stops beside what is in the way, as anywhere on the timeline.
        if (deltaLayer == 0 || scene.GroupElements.Count == 0)
            return null;

        HashSet<Element> moving = [.. elements];
        int layer = anchor.ZIndex.Value + deltaLayer;
        TimeRange range = anchor.Range.AddStart(deltaStart);
        if (
            scene.IsPlaceLocked(anchor, layer, range)
            || !moving.Any(element =>
                element.ZIndex.Value + deltaLayer is >= 0 and var row
                && scene.ElementIndex.Intersects(row, element.Range.AddStart(deltaStart), moving)
            )
        )
        {
            return null;
        }

        GroupElement? target = null;
        foreach (GroupElement group in scene.GroupElements)
        {
            if (
                !moving.Contains(group.Element)
                && !scene.IsElementLocked(group.Element)
                && layer > group.Layer
                && group.Layer > (target?.Layer ?? -1)
                && group.Span.TakesIn(anchor, range)
                && (
                    layer <= group.LastLayer
                    || (
                        group.CanResize
                        && layer
                            == group.GetContentEnd(group.GetMembers(scene).Where(member => !moving.Contains(member)))
                                + 1
                    )
                )
            )
            {
                target = group;
            }
        }

        if (target is not { } found)
            return null;

        // The rows close up, and the anchor goes on the one where it is dropped.
        int[] rows = GroupRoom.GetRows(scene, moving);
        int first = Math.Max(found.Layer + 1, layer - Array.BinarySearch(rows, anchor.ZIndex.Value));
        return GroupRoom.CanInsert(scene, found, first, rows.Length, moving) ? (found.Element, first) : null;
    }

    public bool FitToContent(Scene scene, Element element)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(element);
        if (GroupElement.Of(element) is not { CanResize: true } group || scene.IsElementLocked(element))
            return false;

        List<Element> members = group.GetMembers(scene);
        if (group.Fits(members))
            return false;

        _historyManager.ExecuteInTransaction(
            () =>
            {
                GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, []);
                group.Portal.Count.Value = (int)(group.GetContentEnd(members) - group.Layer);
                boxes?.Apply();
            },
            CommandNames.FitGroupToContent
        );
        return true;
    }
}
