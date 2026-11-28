using Avalonia.Controls;
using Avalonia.Input;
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
        projectList.AddHandler(PointerPressedEvent, OnProjectListPointerPressed, RoutingStrategies.Tunnel);
    }

    // A right click opens an entry's menu without selecting it, since selecting an entry switches projects.
    private static void OnProjectListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(null).Properties.IsRightButtonPressed)
            e.Handled = true;
    }

    private INotificationService Notifications
        => (TopLevel.GetTopLevel(this)?.DataContext as MainViewModel)?.AppServices.GetService<INotificationService>()
           ?? Beutl.Controls.ControlNotifications.GetOrDefault(this);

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
