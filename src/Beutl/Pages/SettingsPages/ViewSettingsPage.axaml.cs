using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

public sealed partial class ViewSettingsPage : UserControl
{
    private ViewSettingsPageViewModel? _viewModel;

    public ViewSettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        DetachViewModel();
        AttachViewModel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachViewModel();
    }

    private void AttachViewModel()
    {
        if (DataContext is not ViewSettingsPageViewModel viewModel || ReferenceEquals(_viewModel, viewModel))
            return;

        _viewModel = viewModel;
        _viewModel.BeforeRestart ??= CloseHostWindow;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
            return;

        if (_viewModel.BeforeRestart == CloseHostWindow)
            _viewModel.BeforeRestart = null;
        _viewModel = null;
    }

    private async void OnRestartForLanguageClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ViewSettingsPageViewModel viewModel)
        {
            await viewModel.RestartForLanguageAsync();
        }
    }

    private void CloseHostWindow()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            window.Close();
        }
    }
}
