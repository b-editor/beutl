using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Services.PrimitiveImpls;

namespace Beutl.Editor.Components.TimelineTab.Views;

// Floats over the bottom of the timeline while several elements are selected, with what can be done with all of them.
internal sealed partial class TimelineSelectionBar : UserControl
{
    public TimelineSelectionBar()
    {
        InitializeComponent();
    }

    private TimelineTabViewModel? ViewModel => DataContext as TimelineTabViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SetTip(groupButton, Strings.Group_Make, "timeline.group");
        SetTip(alignButton, Strings.AlignTime, null);
        SetTip(duplicateButton, Strings.Duplicate, "timeline.duplicate");
        SetTip(deleteButton, Strings.Delete, "timeline.delete");
        Fit();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (e.WidthChanged) Fit();
    }

    private static string? GetGesture(string commandId)
        => GetCommandGestureExtension.GetKeyGesture(typeof(TimelineTabExtension), commandId)?.ToString("p", null);

    private static void SetTip(Control button, string text, string? commandId)
        => ToolTip.SetTip(button, commandId is not null && GetGesture(commandId) is { } gesture ? $"{text} ({gesture})" : text);

    // Leaves the texts out when the timeline is too narrow for them.
    private void Fit()
    {
        double width = Bounds.Width;
        if (width <= 0) return;

        Control content = card.Child!;
        card.Classes.Set("compact", false);
        // A control whose content has changed tells its parents of it only in the next layout.
        foreach (Layoutable control in content.GetSelfAndVisualDescendants().OfType<Layoutable>())
            control.InvalidateMeasure();
        content.Measure(Size.Infinity);
        card.Classes.Set("compact", content.DesiredSize.Width + card.Padding.Left + card.Padding.Right > width);
    }

    private void GroupClick(object? sender, RoutedEventArgs e) => ViewModel?.GroupSelection();

    private void DuplicateClick(object? sender, RoutedEventArgs e) => ViewModel?.Duplicate.Execute();

    private void DeleteClick(object? sender, RoutedEventArgs e) => ViewModel?.SelectedElements.FirstOrDefault()?.Delete.Execute();

    private void AlignMenuOpening(object? sender, EventArgs e)
        => syncSound.IsVisible = syncSoundSeparator.IsVisible = ViewModel?.CanSyncSound() == true;

    private void SyncSoundClick(object? sender, RoutedEventArgs e) => ViewModel?.SyncSound();

    private void AlignClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ElementAlignment alignment }) ViewModel?.AlignSelection(alignment);
    }
}
