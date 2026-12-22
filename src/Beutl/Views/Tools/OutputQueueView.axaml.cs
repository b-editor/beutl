using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.ViewModels;

namespace Beutl.Views.Tools;

public partial class OutputQueueView : UserControl
{
    public OutputQueueView()
    {
        InitializeComponent();
    }

    private void OnStartClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is OutputQueueViewModel viewModel)
            viewModel.StartAllChecked();
    }

    private void OnStopClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is OutputQueueViewModel viewModel)
            viewModel.StopNow();
    }

    private void OnStopAfterCurrentClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is OutputQueueViewModel viewModel)
            viewModel.StopAfterCurrent();
    }
}
