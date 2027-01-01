using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.Services;
using Beutl.Editor.Services;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public partial class NodeGraphView
{
    internal bool CanEditNodes => DataContext is NodeGraphViewModel { CanEdit.Value: true };

    private IClipboardGateway? Clipboard => DataContext is NodeGraphViewModel model
        ? AvaloniaClipboardGateway.Resolve(model.EditorContext, TopLevel.GetTopLevel(this)?.Clipboard)
        : null;

    // The part of the graph that shows.
    private Rect VisibleArea => zoomBorder.Matrix.TryInvert(out Matrix inverse)
        ? new Rect(zoomBorder.Bounds.Size).TransformToAABB(inverse)
        : default;

    // The nodes that a key acts on: the selected ones, or the one whose header has the focus.
    internal GraphNodeViewModel[] FindNodes(object? source)
    {
        if (DataContext is not NodeGraphViewModel model) return [];
        if (model.SelectedNodes is { Length: > 0 } selected) return selected;

        return (source as Visual)?.FindAncestorOfType<GraphNodeView>(includeSelf: true) is
        { IsHeaderFocused: true, DataContext: GraphNodeViewModel focused }
            ? [focused]
            : [];
    }

    internal Task CutNodesAsync(GraphNodeViewModel[] nodes)
        => DataContext is NodeGraphViewModel model ? model.CutNodesAsync(nodes, Clipboard) : Task.CompletedTask;

    internal Task CopyNodesAsync(GraphNodeViewModel[] nodes)
        => DataContext is NodeGraphViewModel model ? model.CopyNodesAsync(nodes, Clipboard) : Task.CompletedTask;

    // atPointer is for a menu, which pastes where it was opened.
    internal Task PasteNodesAsync(bool atPointer)
        => DataContext is NodeGraphViewModel model
            ? model.PasteNodesAsync(Clipboard, atPointer ? _rightClickedPosition : null, VisibleArea)
            : Task.CompletedTask;

    internal void DuplicateNodes(GraphNodeViewModel[] nodes) => (DataContext as NodeGraphViewModel)?.DuplicateNodes(nodes, VisibleArea);

    private async void PasteClick(object? sender, RoutedEventArgs e) => await PasteNodesAsync(atPointer: true);

    // Called as a menu opens. Whether the clipboard has nodes takes a moment to find out.
    internal async void PreparePasteItem(FAMenuFlyoutItem item)
    {
        item.InputGesture = GetCommandGestureExtension.GetKeyGesture(typeof(NodeGraphTabExtension), NodeGraphTabExtension.PasteCommandId);
        item.IsEnabled = false;
        try
        {
            item.IsEnabled = CanEditNodes && Clipboard is { } clipboard
                && (await clipboard.GetFormatsAsync()).Contains(BeutlClipboardFormats.GraphNodes);
        }
        catch (Exception)
        {
            // Another program can hold the clipboard. The key still works once it is free.
        }
    }
}
