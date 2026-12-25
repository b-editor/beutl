using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentUsageNoticeBar : UserControl
{
    public AgentUsageNoticeBar() => InitializeComponent();

    private AgentComposerHost? Host => this.FindAncestorOfType<AgentComposerHost>();

    private void OnClose(object? sender, RoutedEventArgs e) => Host?.ViewModel?.CloseUsageNotice();

    private void OnChooseModel(object? sender, RoutedEventArgs e) => Host?.OpenModelPicker();

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        if (Host?.ViewModel is { } viewModel)
            await viewModel.SendLimitedAsync();
    }
}
