using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel
{
    private IElementGroupService GroupService => EditorContext.GetRequiredService<IElementGroupService>();

    // Like a deletion, a new group takes the elements linked with the selected ones along.
    internal bool CanGroupSelection() => GroupService.CanGroup(Scene, _selection.GetTargetElements(Scene));

    internal void GroupSelection()
    {
        if (GroupService.Group(Scene, _selection.GetTargetElements(Scene)) is { } group)
            SelectAndSettle([group]);
    }

    internal bool CanUngroupSelection() => GroupService.CanUngroup(Scene, [.. _selection.SelectedElements]);

    internal void UngroupSelection()
    {
        IReadOnlyList<Element> released = GroupService.Ungroup(Scene, [.. _selection.SelectedElements]);
        if (released.Count > 0) SelectAndSettle(released);
    }

    private void SelectAndSettle(IEnumerable<Element> elements)
    {
        SelectOnly(elements);
        SettleSelection();
    }
}
