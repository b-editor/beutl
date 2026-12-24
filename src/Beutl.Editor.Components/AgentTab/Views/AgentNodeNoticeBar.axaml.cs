using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentNodeNoticeBar : UserControl
{
    public AgentNodeNoticeBar() => InitializeComponent();

    private AgentTabViewModel? ViewModel => this.FindAncestorOfType<AgentTabView>()?.DataContext as AgentTabViewModel;

    private void OnClose(object? sender, RoutedEventArgs e) => ViewModel?.CloseNodeNotice();

    private async void OnRetry(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await viewModel.RetryNodeAsync();
    }
}
