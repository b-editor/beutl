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
        DeleteItem.InputGesture = GetCommandGestureExtension.GetKeyGesture(typeof(NodeGraphTabExtension), NodeGraphTabExtension.DeleteCommandId);
        RenameItem.InputGesture = GetCommandGestureExtension.GetKeyGesture(typeof(NodeGraphTabExtension), NodeGraphTabExtension.RenameCommandId);
    }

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
