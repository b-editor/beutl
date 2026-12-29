using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Beutl.Controls;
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
    private IDisposable? _expandedSubscription;
    private IDisposable? _widthSubscription;
    // An entry the list has just moved to another place, until its row shows there.
    private RecentProjectItem? _movedItem;
    // A press on the grip, until the button is up: where in the window it began and how wide the list was then.
    private bool _resizing;
    private double _resizeStartX;
    private double _resizeStartWidth;
    // The width the drag has given the list so far; null before it moves, and again once it has closed the pane.
    private double? _resizeWidth;
    private bool _resizeClosed;

    public ProjectListView()
    {
        InitializeComponent();
        projectList.AddHandler(PointerPressedEvent, OnProjectListPointerPressed, RoutingStrategies.Tunnel);
        projectList.AddHandler(KeyDownEvent, OnProjectListKeyDown, RoutingStrategies.Tunnel);
        pane.PropertyChanged += OnPanePropertyChanged;
        projectList.ContainerPrepared += OnProjectListContainerPrepared;
        resizeGrip.PointerPressed += OnResizeGripPointerPressed;
        resizeGrip.PointerMoved += OnResizeGripPointerMoved;
        resizeGrip.PointerReleased += OnResizeGripPointerReleased;
        resizeGrip.PointerCaptureLost += (_, _) => EndResize();
    }

    // A project stays where it is, but a hosted repository goes before those updated earlier. An entry that moves is taken
    // out of the list and put back, so its row cannot move there: it fades in where it lands while the rows it passed move
    // from under it.
    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _movedItem = e.Action == NotifyCollectionChangedAction.Move && pane.IsEffectivelyVisible
            ? e.NewItems?[0] as RecentProjectItem
            : null;
        // Its row shows in the next layout, unless it lands out of view; scrolling to it later shows it at once.
        projectList.LayoutUpdated -= OnProjectListLayoutUpdated;
        if (_movedItem is not null)
            projectList.LayoutUpdated += OnProjectListLayoutUpdated;
    }

    private void OnProjectListLayoutUpdated(object? sender, EventArgs e)
    {
        projectList.LayoutUpdated -= OnProjectListLayoutUpdated;
        _movedItem = null;
    }

    private void OnProjectListContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        ProjectListHeadingView.Prepare(e.Container, projectList.Items[e.Index]);
        if (_movedItem is not null && ReferenceEquals(e.Container.DataContext, _movedItem))
        {
            _movedItem = null;
            UiMotion.FadeIn(e.Container, UiMotion.Normal);
        }
    }

    // The list keeps changing while the pane is hidden, as when a project created from the start screen comes in at the
    // top. Its rows go straight to where they are when the pane shows again, instead of moving there from where they were.
    private void OnPanePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && e.GetNewValue<bool>())
        {
            foreach (Control row in projectList.GetRealizedContainers())
                ImplicitMotion.SkipNextMove(row);
        }
    }

    // Tests stand in for the file manager here.
    internal Func<ProcessStartInfo, Task<bool>> LaunchFileManagerAsync { get; set; } = FileManagerLauncher.LaunchAsync;

    // How long a full open or close takes. Tests lengthen it to look at the pane part-way.
    internal TimeSpan ExpandDuration { get; set; } = UiMotion.Normal;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.RemoteItemSelected -= OnRemoteItemSelected;
            ((INotifyCollectionChanged)_viewModel.Rows).CollectionChanged -= OnItemsChanged;
        }
        _expandedSubscription?.Dispose();
        _expandedSubscription = null;
        _widthSubscription?.Dispose();
        _widthSubscription = null;
        EndResize();
        _viewModel = DataContext as ProjectListViewModel;
        if (_viewModel is not null)
        {
            _viewModel.RemoteItemSelected += OnRemoteItemSelected;
            ((INotifyCollectionChanged)_viewModel.Rows).CollectionChanged += OnItemsChanged;
            _widthSubscription = _viewModel.PaneWidth.Subscribe(_ => ApplyPaneWidth());
            // The state the pane comes with, read from the settings, shows at once; only a change afterwards moves.
            bool initial = true;
            _expandedSubscription = _viewModel.ShowsPane.Subscribe(expanded =>
            {
                SetExpanded(expanded, animate: !initial);
                initial = false;
                UpdateResizeGrip();
            });
        }
        else
        {
            SetExpanded(false, animate: false);
            UpdateResizeGrip();
        }
    }

    // Opens or closes the pane. Its width moves between none and the list's so the editor beside it follows, starting
    // from where it is, so a toggle part-way turns it back without a jump. Settled, the width is the list's own again,
    // and a closed pane is hidden: it takes no width, is not hit, and is out of the tab order.
    private void SetExpanded(bool expanded, bool animate)
    {
        double full = paneContent.Width + pane.BorderThickness.Right;
        bool moving = pane.IsSet(WidthProperty);
        // Before it is first laid out, as when the window opens narrow, it takes its state at once, and so where
        // motion is reduced.
        if (!animate || UiMotion.IsReduced(this) || TopLevel.GetTopLevel(this) is null || !IsLoaded
            || (!moving && pane.IsVisible == expanded))
        {
            UiMotion.Cancel(pane);
            Settle(expanded);
            return;
        }

        double from = !pane.IsVisible ? 0 : moving ? pane.Width : full;
        double to = expanded ? full : 0;
        pane.Width = from;
        pane.IsVisible = true;
        // Closing, it no longer takes the pointer; the editor gets it back as soon as the pane starts to leave.
        pane.IsHitTestVisible = expanded;
        UiMotion.Run(
            pane,
            ExpandDuration * (Math.Abs(to - from) / full),
            progress => pane.Width = from + ((to - from) * progress),
            () => Settle(expanded));
    }

    private void Settle(bool expanded)
    {
        pane.ClearValue(WidthProperty);
        pane.IsVisible = expanded;
        pane.IsHitTestVisible = true;
        ApplyPaneWidth();
    }

    // Gives the list the width the view model keeps for it. A drag of the grip sets the width itself meanwhile, and
    // a pane that is opening or closing keeps the list as it is, so the list does not reflow under the clip: it takes
    // the width once the pane has settled. A pane that a drag closed so comes back as wide as it was before the drag.
    private void ApplyPaneWidth()
    {
        if (_resizeWidth is null && !pane.IsSet(WidthProperty))
            paneContent.Width = _viewModel?.PaneWidth.Value ?? ProjectListViewModel.DefaultPaneWidth;
    }

    // The grip shows with the pane, and through a drag that has closed the pane, so it keeps the pointer.
    private void UpdateResizeGrip()
    {
        resizeGrip.IsVisible = _resizing || _viewModel is { ShowsPane.Value: true };
    }

    private void OnResizeGripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is null || !e.GetCurrentPoint(resizeGrip).Properties.IsLeftButtonPressed)
            return;

        _resizing = true;
        _resizeClosed = false;
        _resizeWidth = null;
        // In the window, which stays put; the grip itself moves with the edge it drags.
        _resizeStartX = e.GetPosition(null).X;
        _resizeStartWidth = paneContent.Width;
        resizeGrip.Classes.Add("dragging");
        e.Pointer.Capture(resizeGrip);
        e.Handled = true;
    }

    // The edge follows the pointer between the narrowest and the widest the list gets, the editor beside it following.
    // Dragged on well past the narrowest, the pane closes, and the rest of the drag does nothing: the title bar opens
    // it again. The width is kept once the button is up.
    private void OnResizeGripPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_resizing || _resizeClosed || _viewModel is not { } viewModel)
            return;

        double width = _resizeStartWidth + (e.GetPosition(null).X - _resizeStartX);
        if (width < ProjectListViewModel.CollapseWidth)
        {
            _resizeClosed = true;
            _resizeWidth = null;
            viewModel.Close();
            return;
        }

        double dragged = viewModel.CoercePaneWidth(Math.Round(width));
        // Until the edge moves there is nothing to keep: the pointer only went along the edge, or pulled it against
        // the limit the window sets.
        if (_resizeWidth is null && dragged == paneContent.Width)
            return;

        _resizeWidth = dragged;
        paneContent.Width = dragged;
    }

    private void OnResizeGripPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_resizing)
            return;

        EndResize();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    // Keeps the width the drag reached. A press that never moved the edge keeps nothing, so a width the window is
    // limiting stays as it was dragged, and neither does a drag that closed the pane.
    private void EndResize()
    {
        if (!_resizing)
            return;

        _resizing = false;
        double? width = _resizeWidth;
        _resizeWidth = null;
        resizeGrip.Classes.Remove("dragging");
        if (width is { } dragged)
            _viewModel?.SetPaneWidth(dragged);
        ApplyPaneWidth();
        UpdateResizeGrip();
    }

    // Selecting a hosted repository opens it the way the start screen does: cloning it first. A project of another computer opens when
    // there is a copy here. Making one can take a while and fill the drive, so that is an item of the menu, which opens then.
    private async void OnRemoteItemSelected(RecentProjectItem item)
    {
        if (item is not { Computer: { } computer, Project: { } project })
        {
            await OpenHostedRepositoryAsync(item);
            return;
        }

        if (_viewModel?.Sync is not { } sync) return;

        if (sync.Overview.FindCopy(computer, project.Id) is not null)
            await RunAsync(_ => sync.OpenAsync(computer, project));
        else if (projectList.ContainerFromItem(item) is { ContextFlyout: FAMenuFlyout menu } row)
            menu.ShowAt(row, showAtPointer: row.IsPointerOver);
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

        if (!ProjectSyncMenu.Update(menu, menu.Items.OfType<FAMenuFlyoutItem>().First(), item, viewModel.Sync))
        {
            (e as CancelEventArgs)?.Cancel = true;
            return;
        }

        bool loaded = viewModel.IsLoaded(item);
        foreach (FAMenuFlyoutItem menuItem in menu.Items.OfType<FAMenuFlyoutItem>())
        {
            menuItem.IsVisible = menuItem.Tag switch
            {
                // Closing keeps the entry, so it is only for a project that is loaded.
                "close" => loaded,
                // Not where no window can open, as in the previewer.
                "newWindow" => viewModel.CanOpenInNewWindow(item),
                // A loaded project is closed first, once the deletion is confirmed.
                "deleteFromDisk" => !item.IsRemoteOnly,
                _ => menuItem.IsVisible,
            };
        }
    }

    private async void OpenItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: RecentProjectItem item } || DataContext is not ProjectListViewModel viewModel)
            return;

        if (item is { Computer: { } computer, Project: { } project } && viewModel.Sync is { } sync)
            await RunAsync(_ => sync.OpenAsync(computer, project));
        else if (item.IsRemoteOnly)
            await OpenHostedRepositoryAsync(item);
        else
            viewModel.Open(item);
    }

    private async void OpenInNewWindow_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem item })
            await RunAsync(viewModel => viewModel.OpenInNewWindowAsync(item));
    }

    private async void CloseItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem item })
            await RunAsync(viewModel => viewModel.CloseAsync(item));
    }

    private async void RenameItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentProjectItem item })
            await RunAsync(viewModel => viewModel.RenameAsync(item));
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

        // Over the headings.
        direction = direction switch
        {
            NavigationDirection.First => NavigationDirection.Down,
            NavigationDirection.Last => NavigationDirection.Up,
            _ => direction,
        };
        while (!next.IsEnabled)
        {
            if (panel.GetControl(direction, next, projectList.WrapSelection) is not Control beyond || ReferenceEquals(beyond, next))
            {
                e.Handled = true;
                return;
            }

            next = beyond;
        }

        e.Handled = true;
        if (!ReferenceEquals(next, from))
            next.Focus(NavigationMethod.Directional, e.KeyModifiers);
    }

    private INotificationService Notifications
        => (TopLevel.GetTopLevel(this)?.DataContext as MainViewModel)?.Services.GetService<INotificationService>()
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
