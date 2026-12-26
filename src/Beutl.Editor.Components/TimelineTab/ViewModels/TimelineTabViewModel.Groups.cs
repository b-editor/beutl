using Avalonia.Threading;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media;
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
        if (released.Count > 0)
            SelectAndSettle(released);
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
            if (GroupLayout.IsAffectedBy(sender))
                InvalidateGroups();
        }

        Scene.GroupElementsChanged += OnGroupsChanged;
        Scene.Edited += OnEdited;
        Disposable
            .Create(() =>
            {
                Scene.GroupElementsChanged -= OnGroupsChanged;
                Scene.Edited -= OnEdited;
            })
            .AddTo(_disposables);
        GroupChange.AddTo(_disposables);
        UpdateGroups();
    }

    // One update after all the changes of an edit.
    private void InvalidateGroups()
    {
        if (_groupUpdateQueued || (Scene.GroupElements.Count == 0 && _groupLayout.Boxes.Count == 0))
            return;

        _groupUpdateQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _groupUpdateQueued = false;
                if (!_isDisposed)
                    UpdateGroups();
            },
            DispatcherPriority.Render
        );
    }

    private void UpdateGroups()
    {
        GroupLayout previous = _groupLayout;
        GroupFolding previousFolding = _folding;
        _groupLayout = GroupLayout.Create(Scene, _groupDrag);
        // The rows stay where they are under a drag.
        if (_groupDrag is null)
            UpdateFolding();
        foreach (
            Element element in new[] { previous, _groupLayout }
                .SelectMany(layout => layout.Boxes.Keys.Concat(layout.TimeOutside.Keys))
                .Concat(previousFolding.Hidden)
                .Concat(_folding.Hidden)
                .Distinct()
        )
        {
            FindViewModelFor(element)?.ShowGroups(_groupLayout, _folding);
        }

        foreach (LayerHeaderViewModel header in LayerHeaders)
            header.IsInGroup.Value = IsLayerInGroup(header.Number);
    }

    private bool IsLayerInGroup(int layer)
    {
        foreach ((Element group, GroupBoxLayout box) in _groupLayout.Boxes)
        {
            if (
                layer > box.Layer
                && layer <= (long)box.Layer + box.Rows
                && !_folding.Groups.ContainsKey(group)
                && !_folding.Hides(group)
            )
                return true;
        }

        return false;
    }

    // After an edit whose result is about to be shown, instead of with the next frame.
    internal void FlushGroups()
    {
        if (_groupUpdateQueued)
            UpdateGroups();
    }

    // The group that makes room for what is dropped there: a folded one whose bar is there, which takes it in below its
    // content, or one with something else on the row at that time, which puts in a row.
    internal (Element Group, int? Row)? FindGroupWithRoom(
        IReadOnlyCollection<Element> elements,
        Element anchor,
        MediaTime start,
        int layer
    )
    {
        if (FindFoldedTarget(layer, new TimeRange(start, anchor.Length.Value), elements) is { } folded)
            return (folded, null);

        return
            GroupService.FindTakenRows(Scene, elements, anchor, start - anchor.Start.Value, layer - anchor.ZIndex.Value)
                is { } taken
            ? (taken.Group, taken.Row)
            : null;
    }

    // While elements are dragged, the boxes show what the drag would leave.
    internal void DragGroups(
        IReadOnlyCollection<Element> dragged,
        Element anchor,
        MediaTime deltaStart,
        int deltaLayer,
        Element? target = null,
        MediaTime? shownDelta = null
    )
    {
        if (Scene.GroupElements.Count == 0)
            return;

        _groupDrag ??= new GroupDrag(Scene, dragged);
        _groupDrag.MoveTo(deltaStart, deltaLayer, target, shownDelta);
        UpdateGroups();
        ShowGroupChange(_groupDrag.GetChange(anchor));
    }

    // Whether that place is in the box of a group, or on the row that an empty group has to drop on.
    internal bool IsInGroupBox(int layer, MediaTime time) =>
        _groupLayout.Boxes.Any(box =>
            layer > box.Value.Layer && layer <= (long)box.Value.Layer + box.Value.Rows && box.Key.Range.Contains(time)
        );

    internal void EndGroupDrag()
    {
        if (_groupDrag is null)
            return;

        _groupDrag = null;
        ShowGroupChange(null);
        UpdateGroups();
    }

    private void ShowGroupChange((Element Group, bool Joins)? change)
    {
        if (
            GroupChange.Value?.Group is { } previous
            && previous != change?.Group
            && FindViewModelFor(previous) is { } last
        )
            last.IsGroupHighlighted.Value = false;

        if (change is not { } next)
        {
            GroupChange.Value = null;
            return;
        }

        if (GetViewModelFor(next.Group) is { } model)
            model.IsGroupHighlighted.Value = true;
        string text = next.Joins ? Strings.Group_PutInto : Strings.Group_TakeOutOf;
        GroupChange.Value = new GroupChangeHint(
            next.Group,
            string.Format(CultureInfo.CurrentCulture, text, ElementKind.GetLabel(next.Group))
        );
    }

    internal void FitGroupToContent(Element group) => GroupService.FitToContent(Scene, group);
}

internal sealed record GroupChangeHint(Element Group, string Text);
