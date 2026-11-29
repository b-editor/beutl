using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Views;

// The collapsible project list beside the editor.
public partial class ProjectListView : UserControl
{
    private ProjectListViewModel? _viewModel;

    public ProjectListView()
    {
        InitializeComponent();
        projectList.AddHandler(PointerPressedEvent, OnProjectListPointerPressed, RoutingStrategies.Tunnel);
        projectList.AddHandler(KeyDownEvent, OnProjectListKeyDown, RoutingStrategies.Tunnel);
    }

    // Tests stand in for the file manager here.
    internal Func<ProcessStartInfo, Task<bool>> LaunchFileManagerAsync { get; set; } = FileManagerLauncher.LaunchAsync;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
            _viewModel.HostedRepositorySelected -= OnHostedRepositorySelected;
        _viewModel = DataContext as ProjectListViewModel;
        if (_viewModel is not null)
            _viewModel.HostedRepositorySelected += OnHostedRepositorySelected;
    }

    // Selecting a hosted repository opens it the way the start screen does: cloning it first.
    private async void OnHostedRepositorySelected(RecentProjectItem item)
    {
        await OpenHostedRepositoryAsync(item);
    }

    private async Task OpenHostedRepositoryAsync(RecentProjectItem item)
    {
        if (item.UnclonedRepositoryId is { } repositoryId && TopLevel.GetTopLevel(this) is Window owner)
            await RunAsync(viewModel => viewModel.OpenHostedRepositoryAsync(owner, repositoryId));
    }

    // Shows the items that depend on whether the project is loaded, looked up as the menu opens.
    private void ItemMenu_Opening(object? sender, EventArgs e)
    {
        if (sender is not FAMenuFlyout { Target.DataContext: RecentProjectItem item } menu
            || DataContext is not ProjectListViewModel viewModel)
        {
            return;
        }

        bool loaded = viewModel.IsLoaded(item);
        foreach (FAMenuFlyoutItem menuItem in menu.Items.OfType<FAMenuFlyoutItem>())
        {
            menuItem.IsVisible = menuItem.Tag switch
            {
                // Closing keeps the entry, so it is only for a project that is loaded.
                "close" => loaded,
                // A loaded project would have to be closed first; the menu offers Close project for that.
                "deleteFromDisk" => !item.IsRemoteOnly && !loaded,
                _ => menuItem.IsVisible,
            };
        }
    }

    private async void OpenItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: RecentProjectItem item } || DataContext is not ProjectListViewModel viewModel)
            return;

        if (item.IsRemoteOnly)
            await OpenHostedRepositoryAsync(item);
        else
            viewModel.Open(item);
    }

    private async void CloseItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem item })
            await RunAsync(viewModel => viewModel.CloseAsync(item));
    }

    private async void ShowInFileManager_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem { IsRemoteOnly: false } item })
            await EditorHostFallback.RevealInFileManagerAsync(Notifications, item.FullName, LaunchFileManagerAsync);
    }

    private async void CopyPath_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem { IsRemoteOnly: false } item }
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(item.FullName);
        }
    }

    private async void DeleteFromDisk_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem item })
            await RunAsync(viewModel => viewModel.DeleteFromDiskAsync(item));
    }

    private async void DeleteHostedRepository_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem item } && TopLevel.GetTopLevel(this) is { } owner)
            await RunAsync(viewModel => viewModel.Feed.DeleteHostedRepositoryAsync(owner, item, Notifications));
    }

    // A right click opens an entry's menu without selecting it, since selecting an entry switches projects.
    private static void OnProjectListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(null).Properties.IsRightButtonPressed)
            e.Handled = true;
    }

    // The arrow keys move the focus only, as selecting an entry switches projects: passing over one must not load it.
    // Enter or Space selects the focused entry, which switches to it as a click does.
    private void OnProjectListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key.ToNavigationDirection() is not { } direction
            || !direction.IsDirectional()
            || projectList.ItemsPanelRoot is not INavigableContainer panel)
        {
            return;
        }

        IInputElement? from = e.Source is ListBoxItem item && projectList.IndexFromContainer(item) >= 0 ? item : null;
        if (from is null && !ReferenceEquals(e.Source, projectList))
            return;

        // Into the list from outside it, as the list itself does.
        if (from is null)
        {
            direction = direction switch
            {
                NavigationDirection.Down or NavigationDirection.Right => NavigationDirection.First,
                NavigationDirection.Up or NavigationDirection.Left => NavigationDirection.Last,
                _ => direction,
            };
        }

        // No entry to go to leaves the key to the list, which then selects nothing either: Page Up and Page Down
        // scroll. At either end the list would select the focused entry, so the key is taken there too.
        if (panel.GetControl(direction, from, projectList.WrapSelection) is not Control next)
            return;

        e.Handled = true;
        if (!ReferenceEquals(next, from))
            next.Focus(NavigationMethod.Directional, e.KeyModifiers);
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
