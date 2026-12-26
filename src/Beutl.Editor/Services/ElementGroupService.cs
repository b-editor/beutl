using Beutl.Collections.Pooled;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Language;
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
        if (NewGroupPlan.Create(scene, elements) is not { } plan) return null;

        Element? group = null;
        _historyManager.ExecuteInTransaction(
            () => group = plan.Apply(_configuration.AutoAdjustSceneDuration.Value), CommandNames.GroupElements);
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
        if (groups.Length == 0) return [];

        HashSet<Element> released = scene.IncludeGroupContents(groups.Select(group => group.Element));
        _historyManager.ExecuteInTransaction(() =>
        {
            GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, groups.Select(group => group.Element));
            foreach (GroupElement group in groups)
            {
                Element element = group.Element;
                // An effect on the group has a portal of its own, which goes with it.
                EngineObject[] own =
                [
                    .. element.Objects.Where(obj => obj != group.Portal && obj is not IFlowOperator
                                                    && !(obj is PortalObject portal && group.Covers(portal)))
                ];
                if (own.Length > 0)
                {
                    foreach (EngineObject obj in element.Objects.Except(own).ToArray()) element.RemoveObject(obj);
                }
                else
                {
                    scene.RemoveChild(element);
                    scene.RemoveElementsFromGroups([element.Id.Value]);
                    released.Remove(element);
                }
            }

            boxes?.Apply();
        }, CommandNames.UngroupElements);

        return [.. scene.Children.Where(released.Contains)];
    }

    // The outermost of the groups among the elements. Taking one apart that holds content of its own, inside its object,
    // would lose that content.
    private static GroupElement[] GetSeparableGroups(Scene scene, IReadOnlyCollection<Element> elements)
    {
        GroupElement[] groups = [.. scene.GroupElements.Where(group => elements.Contains(group.Element))];
        return
        [
            .. groups.Where(group => !scene.IsElementLocked(group.Element)
                                     && !groups.Any(outer => outer.Holds(group.Element))
                                     && !group.HoldsOwnInput)
        ];
    }

    public bool FitToContent(Scene scene, Element element)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(element);
        if (GroupElement.Of(element) is not { CanResize: true } group || scene.IsElementLocked(element)) return false;

        List<Element> members = group.GetMembers(scene);
        if (group.Fits(members)) return false;

        _historyManager.ExecuteInTransaction(() =>
        {
            GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, []);
            group.Portal.Count.Value = (int)(group.GetContentEnd(members) - group.Layer);
            boxes?.Apply();
        }, CommandNames.FitGroupToContent);
        return true;
    }
}
