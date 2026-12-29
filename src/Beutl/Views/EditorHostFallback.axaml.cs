using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api.Clients;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels;
using Beutl.Views.Tutorial;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Views;

public partial class EditorHostFallback : UserControl
{
    private INotificationService Notifications => (DataContext as MainViewModel)?.Services.GetService<INotificationService>()
        ?? Beutl.Controls.ControlNotifications.GetOrDefault(this);

    public static readonly StyledProperty<string?> OpeningFileProperty =
        AvaloniaProperty.Register<EditorHostFallback, string?>(nameof(OpeningFile));

    private const double MinGridCellWidth = 232;
    // The margin of the grid's panel, either side.
    private const double GridSideMargin = 16;

    // Fits as many cells of at least MinGridCellWidth as the list has room for and shares what is left between them.
    public static readonly IValueConverter ToGridCellWidth = new FuncValueConverter<double, double>(listWidth =>
    {
        double available = listWidth - (GridSideMargin * 2);
        return available > 0
            ? Math.Floor(available / Math.Max(1, Math.Floor(available / MinGridCellWidth)))
            : double.NaN;
    });

    // The width of a line of the grid.
    public static readonly IValueConverter ToGridWidth = new FuncValueConverter<double, double>(listWidth =>
        listWidth > GridSideMargin * 2 ? listWidth - (GridSideMargin * 2) : double.NaN);

    private static readonly ILogger s_logger = Log.CreateLogger<EditorHostFallback>();

    private readonly ObservableCollection<RecentProjectItem> _recentItems = [];
    // Holds nothing unless the page is on screen: the pictures would only sit in memory behind the editor, and the
    // next showing reads the ones the close just wrote.
    private readonly RecentProjectsFeed? _feed;
    private RecentProjectItem? _pressedItem;
    private ViewConfig? _configuration;
    private bool _bindingConfiguration;
    private bool _projectsAttached;

    // "Show in Finder", "Show in Explorer" or "Open in File Manager", as the platform calls it.
    public static string FileManagerMenuHeader => FileManagerLauncher.MenuHeader;

    // Tests stand in for the file manager here.
    internal Func<ProcessStartInfo, Task<bool>> LaunchFileManagerAsync { get; set; } = FileManagerLauncher.LaunchAsync;

    public string? OpeningFile
    {
        get => GetValue(OpeningFileProperty);
        private set => SetValue(OpeningFileProperty, value);
    }

    public EditorHostFallback()
    {
        _feed = new RecentProjectsFeed(_recentItems);
        InitializeComponent();
        recentList.ItemsSource = _feed.Rows;
        recentList.ContainerPrepared += (_, e) => ProjectListHeadingView.Prepare(e.Container, recentList.Items[e.Index]);
        recentList.AddHandler(PointerPressedEvent, OnRecentListPointerPressed, RoutingStrategies.Tunnel);
        recentList.AddHandler(PointerReleasedEvent, OnRecentListPointerReleased, RoutingStrategies.Tunnel);
        recentList.AddHandler(KeyDownEvent, OnRecentListKeyDown, RoutingStrategies.Tunnel);
        recentList.SizeChanged += OnRecentListSizeChanged;

        layoutTabs.GetObservable(SelectingItemsControl.SelectedIndexProperty).Subscribe(OnLayoutChanged);
        BindConfiguration();

        OnActualThemeVariantChanged(null, EventArgs.Empty);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _projectsAttached = true;
        BindConfiguration();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _projectsAttached = false;
        base.OnDetachedFromVisualTree(e);
        if (_configuration != null)
            _configuration.RecentProjects.CollectionChanged -= OnRecentProjectsChanged;
        BindFeed();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        BindConfiguration();
    }

    private void BindConfiguration()
    {
        if (layoutTabs == null) return;

        if (_configuration != null)
            _configuration.RecentProjects.CollectionChanged -= OnRecentProjectsChanged;
        _configuration = (DataContext as MainViewModel)?.Configuration.ViewConfig
            ?? ControlConfiguration.GetConfiguration(this)?.ViewConfig;
        _bindingConfiguration = true;
        try
        {
            layoutTabs.SelectedIndex = _configuration?.RecentProjectsLayout.Value == RecentProjectsLayout.List ? 1 : 0;
        }
        finally
        {
            _bindingConfiguration = false;
        }
        if (_configuration != null && _projectsAttached)
            _configuration.RecentProjects.CollectionChanged += OnRecentProjectsChanged;
        BindFeed();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ControlConfiguration.ConfigurationProperty)
        {
            BindConfiguration();
        }
        else if (change.Property == IsVisibleProperty)
        {
            BindFeed();
        }
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        ThemeVariant theme = ActualThemeVariant;

        void SetImage(string darkTheme, string lightTheme, Image image)
        {
            using var stream = AssetLoader.Open(theme == ThemeVariant.Light || theme == FluentAvaloniaTheme.HighContrastTheme
                ? new Uri(lightTheme)
                : new Uri(darkTheme));
            image.Source = new Bitmap(stream);
        }

        SetImage(
            darkTheme: "avares://Beutl.Controls/Assets/social/GitHub-Mark-Light-120px-plus.png",
            lightTheme: "avares://Beutl.Controls/Assets/social/GitHub-Mark-120px-plus.png",
            image: githubLogo);

        SetImage(
            darkTheme: "avares://Beutl.Controls/Assets/social/x-logo-white.png",
            lightTheme: "avares://Beutl.Controls/Assets/social/x-logo-black.png",
            image: xLogo);
    }

    private void OnLayoutChanged(int index)
    {
        RecentProjectsLayout layout = index == 1 ? RecentProjectsLayout.List : RecentProjectsLayout.Grid;
        bool wasGrid = recentList.Classes.Contains("grid");
        bool isGrid = layout == RecentProjectsLayout.Grid;
        recentList.Classes.Set("grid", isGrid);
        if (_configuration != null)
            _configuration.RecentProjectsLayout.Value = layout;
        if (!_bindingConfiguration && wasGrid != isGrid && this.IsAttachedToVisualTree() && recentList.ItemCount > 0)
            UiMotion.Reveal(recentList, UiMotion.Normal);
    }

    private async void CreateNewProject_Click(object? sender, RoutedEventArgs e)
    {
        await ExecuteMainViewModelCommandAsync(
            vm => vm.MenuBar.CreateNewProject.ExecuteAsync(null!));
    }

    private async void OpenProject_Click(object? sender, RoutedEventArgs e)
    {
        await ExecuteMainViewModelCommandAsync(vm => vm.MenuBar.OpenProject.ExecuteAsync(null!));
    }

    private async void CloneRepository_Click(object? sender, RoutedEventArgs e)
    {
        await ExecuteMainViewModelCommandAsync(vm => vm.MenuBar.CloneRepository.ExecuteAsync(null!));
    }

    private async Task ExecuteMainViewModelCommandAsync(Func<MainViewModel, Task> action)
    {
        if (this.FindAncestorOfType<MainView>() is { DataContext: MainViewModel viewModel })
        {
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

    // A project loaded in the background closes first, as the sidebar's Remove and Delete from disk close it.
    private async void DeleteRecentItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { DataContext: RecentProjectItem { IsRemoteOnly: false } item })
        {
            if (_configuration is not { } viewConfig) return;

            await ExecuteMainViewModelCommandAsync(async vm =>
            {
                if (await vm.ProjectList.RemoveAsync(item))
                    viewConfig.RecentFiles.Remove(item.FullName);
            });
        }
    }

    private async void DeleteRecentProjectFromDisk_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { DataContext: RecentProjectItem { IsRemoteOnly: false } item })
        {
            await ExecuteMainViewModelCommandAsync(vm => vm.ProjectList.DeleteFromDiskAsync(item));
        }
    }

    private async void RenameRecentProject_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { DataContext: RecentProjectItem { IsRemoteOnly: false } item })
        {
            await ExecuteMainViewModelCommandAsync(vm => vm.ProjectList.RenameAsync(item));
        }
    }

    private async void OpenRecentItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { DataContext: RecentProjectItem item })
        {
            await OpenRecentProjectAsync(item, isAsked: true);
        }
    }

    private void RecentItemMenu_Opening(object? sender, EventArgs e)
    {
        if (sender is FAMenuFlyout { Target.DataContext: RecentProjectItem item } menu
            && !ProjectSyncMenu.Update(menu, menu.Items.OfType<FAMenuFlyoutItem>().First(), item, (DataContext as MainViewModel)?.ProjectSync))
        {
            (e as CancelEventArgs)?.Cancel = true;
        }
    }

    // Selects the project file in the platform's file manager, or opens its folder where it cannot select a file.
    private async void ShowRecentItemInFileManager_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { DataContext: RecentProjectItem { IsRemoteOnly: false } item })
            await RevealInFileManagerAsync(Notifications, item.FullName, LaunchFileManagerAsync);
    }

    internal static async Task RevealInFileManagerAsync(
        INotificationService notifications, string projectFile, Func<ProcessStartInfo, Task<bool>> launch)
    {
        // A project on a disconnected drive can take a while to answer.
        if (!await Task.Run(() => File.Exists(projectFile)))
        {
            notifications.ShowError(FileManagerMenuHeader, MessageStrings.FileDoesNotExist);
            return;
        }

        await FileManagerLauncher.RevealAsync(notifications, projectFile, isDirectory: false, launch, s_logger);
    }

    // A new width, as a window resize brings, lays the tiles out in new lines: they go straight there instead of moving
    // across, and the rows that only widen stay where they are.
    private void OnRecentListSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;

        foreach (Control item in recentList.GetRealizedContainers())
            ImplicitMotion.SkipNextMove(item);
    }

    // One click opens a project. The press and the release must land on the same entry, so moving off it before
    // letting go cancels the open.
    private void OnRecentListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressedItem = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? FindRecentItem(e.Source) : null;
    }

    private async void OnRecentListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        RecentProjectItem? pressed = _pressedItem;
        _pressedItem = null;
        if (pressed is not null
            && e.InitialPressMouseButton == MouseButton.Left
            && ReferenceEquals(FindRecentItem(recentList.InputHitTest(e.GetPosition(recentList))), pressed))
        {
            await OpenRecentProjectAsync(pressed);
        }
    }

    private static RecentProjectItem? FindRecentItem(object? source)
    {
        return (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as RecentProjectItem;
    }

    private async void OnRecentListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && recentList.SelectedItem is RecentProjectItem item)
        {
            e.Handled = true;
            await OpenRecentProjectAsync(item);
        }
    }

    // isAsked is set when the user has read what is going to happen.
    private async Task OpenRecentProjectAsync(RecentProjectItem item, bool isAsked = false)
    {
        if (OpeningFile != null)
        {
            return;
        }

        // Making a copy of a project of another computer can take a while and fill the drive, so that is an item of the menu.
        if (!isAsked && item is { Computer: { } elsewhere, Project: { } other }
            && (DataContext as MainViewModel)?.ProjectSync?.Overview.FindCopy(elsewhere, other.Id) is null)
        {
            if (recentList.ContainerFromItem(item) is { ContextFlyout: FAMenuFlyout menu } row)
                menu.ShowAt(row, showAtPointer: row.IsPointerOver);
            return;
        }

        // The row tells how it goes, and meanwhile the user can open another project.
        if (item is { Computer: { } computer, Project: { } project })
        {
            await ExecuteMainViewModelCommandAsync(viewModel => viewModel.ProjectSync?.OpenAsync(computer, project) ?? Task.CompletedTask);
            return;
        }

        await ExecuteMainViewModelCommandAsync(async viewModel =>
        {
            using Activity? activity = Telemetry.StartActivity("EditPageFallback.OpenRecentFile");
            OpeningFile = item.OpeningKey;
            try
            {
                // Let the row render its progress ring before project deserialization starts.
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (item.UnclonedRepositoryId is { } repositoryId)
                {
                    if (TopLevel.GetTopLevel(this) is Window owner)
                        await viewModel.RepositoryClone.OpenAsync(owner, new RepositoryOpenRequest(repositoryId, null));
                }
                else
                {
                    await viewModel.MenuBar.OpenRecentProject.ExecuteAsync(item.FullName);
                }
            }
            finally
            {
                OpeningFile = null;
            }
        });
    }

    private void SocialClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true, Verb = "open" });
        }
    }

    private async void StartTutorial_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel) return;
        var dialog = new TutorialListDialog(viewModel.AppServices.GetRequiredService<Beutl.Services.Tutorials.ITutorialService>());
        await dialog.ShowForViewAsync(this);
    }

    private void OnRecentProjectsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            SyncAfterRecentProjectsChanged();
        }
        else
        {
            Dispatcher.UIThread.Post(SyncAfterRecentProjectsChanged);
        }
    }

    private void SyncAfterRecentProjectsChanged()
    {
        _feed?.Refresh();
    }

    private bool IsShowingProjects => _projectsAttached && IsVisible;

    private async void DeleteHostedRepository_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { DataContext: RecentProjectItem item }
            && _feed is { } feed
            && TopLevel.GetTopLevel(this) is { } owner)
        {
            await feed.DeleteHostedRepositoryAsync(owner, item, Notifications);
        }
    }

    private void BindFeed()
    {
        bool showing = IsShowingProjects;
        _feed?.Bind(showing ? _configuration : null, showing ? DataContext as MainViewModel : null);
    }
}
