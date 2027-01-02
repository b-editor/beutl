using Avalonia.Controls;

using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;

using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public partial class NodeGraphTabView : UserControl, ICommandTargetView
{
    public NodeGraphTabView()
    {
        InitializeComponent();
    }

    object ICommandTargetView.CommandTarget => GraphView;

    private void BreadcrumbBarItemClicked(FABreadcrumbBar sender, FABreadcrumbBarItemClickedEventArgs args)
    {
        if (DataContext is NodeGraphTabViewModel viewModel)
        {
            viewModel.NavigateTo(args.Index);
        }
    }
}
