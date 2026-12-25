using System.Globalization;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // What the timeline shows of the groups on this element. It sets these after every change of the groups, and during a drag
    // as the drag would leave them.
    internal ReactivePropertySlim<GroupBoxLayout?> Group { get; } = new();

    internal ReactivePropertySlim<(double Start, double End)[]> TimeOutsideGroup { get; } = new([]);

    // Set while a drag would put something into this group or take it out.
    internal ReactivePropertySlim<bool> IsGroupHighlighted { get; } = new();

    internal ReactivePropertySlim<Icon?> GroupIcon { get; } = new();

    internal ReadOnlyReactivePropertySlim<bool> IsGroup { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<string?> GroupCountText { get; private set; } = null!;

    // The row that an empty group has to drop on says what to do in place of the mark. The tooltip has the details.
    internal ReadOnlyReactivePropertySlim<bool> ShowsFlowInputWarning { get; private set; } = null!;

    // The name stands on a plate of the element's color where the hatching of the part before the group would run through it.
    internal ReadOnlyReactivePropertySlim<bool> IsNameOnHatching { get; private set; } = null!;

    private void InitializeGroupDisplay()
    {
        IsGroup = Group.Select(group => group is not null).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        GroupCountText = Group.Select(FormatGroupCount).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        ShowsFlowInputWarning = _flowInputWarning.CombineLatest(Group,
                (warning, group) => !string.IsNullOrEmpty(warning) && group is not { ShowsDropRow: true })
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        IsNameOnHatching = TimeOutsideGroup.Select(parts => parts is [{ Start: 0 }, ..])
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        Group.DisposeWith(_disposables);
        TimeOutsideGroup.DisposeWith(_disposables);
        IsGroupHighlighted.DisposeWith(_disposables);
        GroupIcon.DisposeWith(_disposables);
    }

    private static string? FormatGroupCount(GroupBoxLayout? group) => group switch
    {
        { IsEmpty: true } => Strings.Group_Empty,
        { Count: > 0 } => string.Format(CultureInfo.CurrentCulture, Strings.Group_Count, group.Value.Count),
        _ => null,
    };

    internal void ShowGroups(GroupLayout layout)
    {
        GroupBoxLayout? box = layout.Boxes.TryGetValue(Model, out GroupBoxLayout found) ? found : null;
        Group.Value = box;
        GroupIcon.Value = box is null ? null : ElementKind.GetGroupIcon(Model.Objects.LastOrDefault(obj => obj is IFlowOperator));
        Scope.ShowRows(box?.Rows);

        (double Start, double End)[] parts = layout.TimeOutside.GetValueOrDefault(Model) ?? [];
        if (!parts.AsSpan().SequenceEqual(TimeOutsideGroup.Value)) TimeOutsideGroup.Value = parts;
    }
}
