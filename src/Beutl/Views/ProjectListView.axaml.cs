using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Views;

// The collapsible project list beside the editor.
public partial class ProjectListView : UserControl
{
    public ProjectListView()
    {
        InitializeComponent();
    }

    private INotificationService Notifications
        => (TopLevel.GetTopLevel(this)?.DataContext as MainViewModel)?.AppServices.GetService<INotificationService>()
           ?? Beutl.Controls.ControlNotifications.GetOrDefault(this);

    private void Collapse_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProjectListViewModel viewModel)
            viewModel.IsExpanded.Value = false;
    }

    private void Expand_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProjectListViewModel viewModel)
            viewModel.IsExpanded.Value = true;
    }

    private async void CreateNewProject_Click(object? sender, RoutedEventArgs e)
    {
        await RunAsync(viewModel => viewModel.CreateNewProjectAsync());
    }

    private async void OpenProject_Click(object? sender, RoutedEventArgs e)
    {
        await RunAsync(viewModel => viewModel.OpenProjectAsync());
    }

    private async void RemoveItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem item })
            await RunAsync(viewModel => viewModel.RemoveAsync(item));
    }

    private async Task RunAsync(Func<ProjectListViewModel, Task> action)
    {
        if (DataContext is not ProjectListViewModel viewModel)
            return;

        try
        {
            await action(viewModel);
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }
}
