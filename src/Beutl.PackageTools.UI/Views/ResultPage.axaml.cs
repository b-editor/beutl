using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.PackageTools.UI.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Navigation;

namespace Beutl.PackageTools.UI.Views;

public partial class ResultPage : PackageToolPage
{
    public ResultPage()
    {
        InitializeComponent();
        AddHandler(FAFrame.NavigatedToEvent, OnNavigatedTo, RoutingStrategies.Direct);
    }

    private void OnNavigatedTo(object? sender, FANavigationEventArgs e)
    {
        if (e.Parameter is ResultViewModel viewModel)
        {
            DataContext = viewModel;
        }
    }

    private void OnCloseButtonClick(object? sender, RoutedEventArgs e)
    {
        this.FindAncestorOfType<Window>()?.Close();
    }

    // Beutl starts once these tools have closed and released what they hold.
    private void OnStartBeutlButtonClick(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<FAFrame>() is { DataContext: MainViewModel main })
        {
            main.StartBeutlWhenClosed();
        }

        this.FindAncestorOfType<Window>()?.Close();
    }

    private void ShowDetailsClick(object? sender, RoutedEventArgs e)
    {
        FAFrame? frame = this.FindAncestorOfType<FAFrame>();
        if (frame == null)
            return;

        if (sender is StyledElement { DataContext: ActionViewModel or CleanViewModel } element)
        {
            frame.NavigateFromObject(element.DataContext);
        }
    }
}
