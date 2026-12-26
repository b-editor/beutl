using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentUsageNoticeBar : UserControl
{
    public AgentUsageNoticeBar() => InitializeComponent();

    private AgentTabView? Tab => this.FindAncestorOfType<AgentTabView>();

    private void OnClose(object? sender, RoutedEventArgs e) =>
        (Tab?.DataContext as AgentTabViewModel)?.CloseUsageNotice();

    private void OnChooseModel(object? sender, RoutedEventArgs e) => Tab?.OpenModelPicker();

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        if (Tab?.DataContext is AgentTabViewModel viewModel)
            await viewModel.SendLimitedAsync();
    }
}
