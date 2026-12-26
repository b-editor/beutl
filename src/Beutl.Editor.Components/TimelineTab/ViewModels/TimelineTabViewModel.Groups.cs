using System.Globalization;
using Avalonia.Threading;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel
{
    private GroupLayout _groupLayout = GroupLayout.None;
    private GroupDrag? _groupDrag;
    private bool _groupUpdateQueued;

    private IElementGroupService GroupService => EditorContext.GetRequiredService<IElementGroupService>();

    // What a drag is about to do with the dragged element, beside the bar of the group.
    internal ReactivePropertySlim<GroupChangeHint?> GroupChange { get; } = new();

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

    private void TrackGroups()
    {
        void OnGroupsChanged(object? sender, EventArgs e) => InvalidateGroups();

        void OnEdited(object? sender, EventArgs e)
        {
            // An element that moves, or comes or goes, or a portal that lets something through or not. Edits of what an
            // element shows leave the groups as they are.
            if (sender is Element or ProjectSystem.Scene || (sender as IProperty)?.GetOwnerObject() is PortalObject) InvalidateGroups();
        }

        Scene.GroupElementsChanged += OnGroupsChanged;
        Scene.Edited += OnEdited;
        Disposable.Create(() =>
        {
            Scene.GroupElementsChanged -= OnGroupsChanged;
            Scene.Edited -= OnEdited;
        }).AddTo(_disposables);
        GroupChange.AddTo(_disposables);
        UpdateGroups();
    }

    // One update after all the changes of an edit.
    private void InvalidateGroups()
    {
        if (_groupUpdateQueued || (Scene.GroupElements.Count == 0 && _groupLayout.Boxes.Count == 0)) return;

        _groupUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _groupUpdateQueued = false;
            if (!_isDisposed) UpdateGroups();
        }, DispatcherPriority.Render);
    }

    private void UpdateGroups()
    {
        GroupLayout previous = _groupLayout;
        _groupLayout = GroupLayout.Create(Scene, _groupDrag);
        foreach (Element element in new[] { previous, _groupLayout }
                     .SelectMany(layout => layout.Boxes.Keys.Concat(layout.TimeOutside.Keys)).Distinct())
        {
            FindViewModelFor(element)?.ShowGroups(_groupLayout);
        }

        foreach (LayerHeaderViewModel header in LayerHeaders)
            header.IsInGroup.Value = IsLayerInGroup(header.Number);
    }

    private bool IsLayerInGroup(int layer)
    {
        foreach (GroupBoxLayout box in _groupLayout.Boxes.Values)
        {
            if (layer > box.Layer && layer <= (long)box.Layer + box.Rows) return true;
        }

        return false;
    }

    // While elements are dragged, the boxes show what the drag would leave.
    internal void DragGroups(IReadOnlyCollection<Element> dragged, Element anchor, MediaTime deltaStart, int deltaLayer)
    {
        if (Scene.GroupElements.Count == 0) return;

        _groupDrag ??= new GroupDrag(Scene, dragged);
        _groupDrag.MoveTo(deltaStart, deltaLayer);
        UpdateGroups();
        ShowGroupChange(_groupDrag.GetChange(anchor));
    }

    // Whether that place is in the box of a group, or on the row that an empty group has to drop on.
    internal bool IsInGroupBox(int layer, MediaTime time)
        => _groupLayout.Boxes.Any(box => layer > box.Value.Layer && layer <= (long)box.Value.Layer + box.Value.Rows
                                         && box.Key.Range.Contains(time));

    internal void EndGroupDrag()
    {
        if (_groupDrag is null) return;

        _groupDrag = null;
        ShowGroupChange(null);
        UpdateGroups();
    }

    private void ShowGroupChange((Element Group, bool Joins)? change)
    {
        if (GroupChange.Value?.Group is { } previous && previous != change?.Group && FindViewModelFor(previous) is { } last)
            last.IsGroupHighlighted.Value = false;

        if (change is not { } next)
        {
            GroupChange.Value = null;
            return;
        }

        if (GetViewModelFor(next.Group) is { } model) model.IsGroupHighlighted.Value = true;
        string text = next.Joins ? Strings.Group_PutInto : Strings.Group_TakeOutOf;
        GroupChange.Value = new GroupChangeHint(
            next.Group, string.Format(CultureInfo.CurrentCulture, text, GetDisplayName(next.Group)));
    }

    internal void FitGroupToContent(Element group) => GroupService.FitToContent(Scene, group);

    // An element without a name goes by what it is.
    private static string GetDisplayName(Element element)
        => !string.IsNullOrWhiteSpace(element.Name.Value)
            ? element.Name.Value
            : ElementPropertyTab.ViewModels.ElementKind.GetName(ElementPropertyTab.ViewModels.ElementKind.FindMainObject(element));
}

internal sealed record GroupChangeHint(Element Group, string Text);
