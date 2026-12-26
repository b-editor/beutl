using Avalonia.Input;
using Avalonia.Xaml.Interactivity;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

public class GraphEditorDragDropBehavior : Behavior<GraphEditorView>
{
    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject == null)
            return;
        DragDrop.SetAllowDrop(AssociatedObject.graphPanel, true);
        AssociatedObject.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AssociatedObject.AddHandler(DragDrop.DropEvent, OnDrop);
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        if (AssociatedObject == null)
            return;
        DragDrop.SetAllowDrop(AssociatedObject.graphPanel, false);
        AssociatedObject.RemoveHandler(DragDrop.DragOverEvent, OnDragOver);
        AssociatedObject.RemoveHandler(DragDrop.DropEvent, OnDrop);
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (AssociatedObject?.DataContext is not GraphEditorViewModel { Options.Value.Scale: var scale } viewModel)
            return;

        if (
            !KeyFrameClipboardCommands.TryCreateDroppedEasing(
                e.DataTransfer,
                viewModel.EditorContext.GetService<LibraryService>(),
                out Easing? easing
            )
        )
            return;

        MediaTime time = e.GetPosition(AssociatedObject.graphPanel).X.PixelToTime(scale);
        viewModel.DropEasing(easing, time);
        e.Handled = true;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(BeutlDataFormats.Easing))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }
}
