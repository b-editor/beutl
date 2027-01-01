using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.NodeGraph.Nodes.Group;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public partial class GraphNodeView
{
    private void EditInFrameClick(object? sender, RoutedEventArgs e)
        => (DataContext as GraphNodeViewModel)?.EditInFrame();

    private void OpenNodeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GraphNodeViewModel { GraphNode: GroupNode groupNode }
            && this.FindAncestorOfType<NodeGraphTabView>()?.DataContext is NodeGraphTabViewModel tabViewModel)
        {
            tabViewModel.NavigateTo(groupNode.Group.Value);
        }
    }

    private void NodeMenuOpening(object? sender, EventArgs e)
    {
        CutItem.InputGesture = GetGesture(NodeGraphTabExtension.CutCommandId);
        CopyItem.InputGesture = GetGesture(NodeGraphTabExtension.CopyCommandId);
        DuplicateItem.InputGesture = GetGesture(NodeGraphTabExtension.DuplicateCommandId);
        DeleteItem.InputGesture = GetGesture(NodeGraphTabExtension.DeleteCommandId);
        RenameItem.InputGesture = GetGesture(NodeGraphTabExtension.RenameCommandId);
        CutItem.IsEnabled = DeleteItem.IsEnabled = MenuNodes.Any(node => node.Delete.CanExecute());
        DuplicateItem.IsEnabled = Graph?.CanEditNodes == true;
        Graph?.PreparePasteItem(PasteItem);

        static KeyGesture? GetGesture(string id) => GetCommandGestureExtension.GetKeyGesture(typeof(NodeGraphTabExtension), id);
    }

    private NodeGraphView? Graph => this.FindAncestorOfType<NodeGraphView>();

    // What the menu acts on: all selected nodes when this is one of them.
    private GraphNodeViewModel[] MenuNodes => DataContext is GraphNodeViewModel viewModel
        ? viewModel.IsSelected.Value ? viewModel.NodeGraphViewModel.SelectedNodes : [viewModel]
        : [];

    private async void CutClick(object? sender, RoutedEventArgs e)
    {
        if (Graph is { } graph) await graph.CutNodesAsync(MenuNodes);
    }

    private async void CopyClick(object? sender, RoutedEventArgs e)
    {
        if (Graph is { } graph) await graph.CopyNodesAsync(MenuNodes);
    }

    private async void PasteClick(object? sender, RoutedEventArgs e)
    {
        if (Graph is { } graph) await graph.PasteNodesAsync(atPointer: true);
    }

    private void DuplicateClick(object? sender, RoutedEventArgs e) => Graph?.DuplicateNodes(MenuNodes);

    private void DeleteClick(object? sender, RoutedEventArgs e) => (DataContext as GraphNodeViewModel)?.NodeGraphViewModel.DeleteNodes(MenuNodes);

    private void SaveTemplateClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GraphNodeViewModel viewModel)
            return;

        var flyout = new RenameFlyout { Text = viewModel.NodeName.Value };
        flyout.Confirmed += (_, name) =>
        {
            if (!string.IsNullOrWhiteSpace(name))
                viewModel.SaveAsTemplate(name);
        };
        flyout.ShowAt(handle);
    }

    private void RenameClick(object? sender, RoutedEventArgs e) => StartRename();

    internal void StartRename()
    {
        if (DataContext is GraphNodeViewModel viewModel)
        {
            var flyout = new RenameFlyout(selectsName: true)
            {
                Text = viewModel.GraphNode.Name.Value
            };

            flyout.Confirmed += OnNameConfirmed;

            flyout.ShowAt(handle);
        }
    }

    private void OnNameConfirmed(object? sender, string? e)
    {
        if (sender is RenameFlyout flyout
            && DataContext is GraphNodeViewModel viewModel)
        {
            flyout.Confirmed -= OnNameConfirmed;
            viewModel.UpdateName(e);
        }
    }
}
