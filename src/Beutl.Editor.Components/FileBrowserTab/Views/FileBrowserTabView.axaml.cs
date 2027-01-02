using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using Reactive.Bindings.Extensions;
using Icon = FluentIcons.Common.Icon;
using IconVariant = FluentIcons.Common.IconVariant;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

public partial class FileBrowserTabView : UserControl
{
    // From here on the places and the kinds have a column beside the files, as the history has in the version control tab.
    private const double WideLayoutMinimumWidth = 600;

    private readonly CaptionTemplateChooser _captionChooser = new();
    private readonly List<(Button Button, Func<FileBrowserTabViewModel, bool> IsShown)> _navigation = [];
    private CompositeDisposable? _subscriptions;
    private bool _selectingTab;
    // Whether the pointer went down on the tab that is shown already, which its selection does not tell.
    private bool _pressedShownTab;

    public FileBrowserTabView()
    {
        InitializeComponent();
        StorageContent.ContentTemplate = new FuncDataTemplate<IFileBrowserStorageBrowser>(
            (browser, _) => browser?.CreateView());
        PageTabs.SelectionChanged += OnTabSelected;
        PageTabs.AddHandler(PointerPressedEvent, (_, e) => _pressedShownTab = IsShownTab(e.Source), RoutingStrategies.Tunnel);
        PageTabs.AddHandler(TappedEvent, OnTabTapped);
        // The second of two quick clicks is one too: the first goes back to the folder, and the second leaves it.
        PageTabs.AddHandler(DoubleTappedEvent, OnTabTapped);
        PageTabs.AddHandler(KeyDownEvent, OnTabKeyDown, RoutingStrategies.Tunnel);
        TabScroll.AddHandler(PointerWheelChangedEvent, OnTabsWheelChanged, RoutingStrategies.Tunnel);
        Tabs.SizeChanged += (_, _) => FitTabs();
        InitializeInput();
        InitializeDragDrop();
    }

    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    private FileBrowserTabViewModel? ViewModel => DataContext as FileBrowserTabViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow();
        ViewModel?.RefreshPlaces();
        _ = FindUserFoldersAsync();
    }

    // The view model outlives a view that the dock makes again.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unfollow();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty && Bounds.Width > 0)
            ViewModel?.IsWide.Value = Bounds.Width >= WideLayoutMinimumWidth;
    }

    private void Unfollow()
    {
        _subscriptions?.Dispose();
        _subscriptions = null;
    }

    private void Follow()
    {
        Unfollow();
        if (!this.IsAttachedToVisualTree() || ViewModel is not { } viewModel) return;

        _subscriptions = [];
        if (Bounds.Width > 0)
            viewModel.IsWide.Value = Bounds.Width >= WideLayoutMinimumWidth;

        viewModel.AvailableStorages.Subscribe(_ => ListPages(viewModel)).DisposeWith(_subscriptions);
        viewModel.ChooseConflictAsync = ChooseConflictAsync;
        Disposable.Create(() => viewModel.ChooseConflictAsync = null).DisposeWith(_subscriptions);

        viewModel.Page.CombineLatest(viewModel.IsWide, viewModel.ViewMode, viewModel.SearchText, (_, _, _, _) => 0)
            .Merge(viewModel.RootPath.Select(_ => 0))
            .Merge(viewModel.SelectedKind.Select(_ => 0))
            .Merge(viewModel.ActiveStorageProvider.Select(_ => 0))
            .Subscribe(_ => ShowPage(viewModel))
            .DisposeWith(_subscriptions);
        viewModel.Groups.CombineLatest(viewModel.IsListing, viewModel.ListedLimit, (_, _, _) => 0)
            .Subscribe(_ => UpdateEmptyState(viewModel))
            .DisposeWith(_subscriptions);
        viewModel.UsedFilesChanged += ShowUse;
        Disposable.Create(() => viewModel.UsedFilesChanged -= ShowUse).DisposeWith(_subscriptions);
        viewModel.VideoRangesChanged += ShowUse;
        Disposable.Create(() => viewModel.VideoRangesChanged -= ShowUse).DisposeWith(_subscriptions);
        viewModel.ListeningChanged += ShowPlayback;
        Disposable.Create(() =>
        {
            viewModel.ListeningChanged -= ShowPlayback;
            // The button that stops it is gone.
            viewModel.StopListening();
        }).DisposeWith(_subscriptions);
        viewModel.ShowsUnusedOnly.Subscribe(_ => UpdateEmptyState(viewModel)).DisposeWith(_subscriptions);
        viewModel.TreeRootItems.CollectionChangedAsObservable()
            .Subscribe(_ => UpdateEmptyState(viewModel))
            .DisposeWith(_subscriptions);
        viewModel.FavoriteItems.CollectionChangedAsObservable()
            .Subscribe(_ =>
            {
                UpdateFavoriteButton(viewModel);
                // Once the place has its control.
                Dispatcher.UIThread.Post(() => MarkCurrentPlace(viewModel), DispatcherPriority.Loaded);
            })
            .DisposeWith(_subscriptions);
    }

    private void ShowUse()
    {
        foreach (FileEntryControl entry in this.GetVisualDescendants().OfType<FileEntryControl>())
            entry.ShowUse();
    }

    private void ShowPlayback()
    {
        foreach (FileEntryControl entry in this.GetVisualDescendants().OfType<FileEntryControl>())
            entry.ShowPlayback();
    }

    private void ListPages(FileBrowserTabViewModel viewModel)
    {
        // The tabs select their first one when they come, which is not a choice of the user.
        _selectingTab = true;
        PageTabs.ItemsSource = (string[])[Strings.Project, Strings.LocalFiles, .. viewModel.AvailableStorages.Value.Select(provider => provider.DisplayName)];
        _selectingTab = false;
        FitTabs();
        CreateNavigation(viewModel);
        ShowPage(viewModel);
    }

    // The folders have another place for some users, which only the system knows.
    private async Task FindUserFoldersAsync()
    {
        if (ViewModel is not { } viewModel || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;

        (WellKnownFolder Folder, string Name, Icon Icon)[] known =
        [
            (WellKnownFolder.Desktop, Strings.FileBrowser_Desktop, Icon.Desktop),
            (WellKnownFolder.Downloads, Strings.FileBrowser_Downloads, Icon.ArrowDownload),
            (WellKnownFolder.Videos, Strings.FileBrowser_Videos, Icon.Video),
            (WellKnownFolder.Pictures, Strings.FileBrowser_Pictures, Icon.Image),
            (WellKnownFolder.Music, Strings.FileBrowser_Music, Icon.MusicNote1),
        ];
        var folders = new List<(string Path, string Name, Icon Icon)>();
        foreach ((WellKnownFolder folder, string name, Icon icon) in known)
        {
            try
            {
                string? path = (await storage.TryGetWellKnownFolderAsync(folder))?.TryGetLocalPath();
                // Avalonia 12.2 looks for a folder named "~" on macOS and Linux.
                if (path == null && folder == WellKnownFolder.Downloads
                    && Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") is var downloads
                    && Directory.Exists(downloads))
                    path = downloads;
                if (path != null)
                    folders.Add((path, name, icon));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // A system without such a folder has the others.
            }
        }

        viewModel.SetUserFolders(folders);
    }

    private void CreateNavigation(FileBrowserTabViewModel viewModel)
    {
        _navigation.Clear();
        NavigationRows.Children.Clear();
        AddRow(Strings.Project, Icon.VideoClip, v => v.Page.Value == FileBrowserPage.Project && v.SelectedKind.Value == null, v => v.ShowProject(null));
        foreach (FileKind kind in FileKinds.All)
        {
            AddRow(
                FileKinds.GetDisplayName(kind), null,
                v => v.Page.Value == FileBrowserPage.Project && v.SelectedKind.Value == kind, v => v.ShowProject(kind));
        }

        AddRow(Strings.LocalFiles, Icon.Desktop, v => v.Page.Value == FileBrowserPage.Places, v => v.ShowPlaces()).Margin = new Thickness(0, 6, 0, 0);
        NavigationRows.Children.Add(new FilePlacesView { IsCompact = true });
        foreach (IFileBrowserStorageProvider provider in viewModel.AvailableStorages.Value)
        {
            AddRow(
                provider.DisplayName, Icon.Cloud,
                v => v.Page.Value == FileBrowserPage.Storage && ReferenceEquals(v.ActiveStorageProvider.Value, provider),
                v => v.OpenStorage(provider)).Margin = new Thickness(0, 6, 0, 0);
        }

        Button AddRow(string text, Icon? icon, Func<FileBrowserTabViewModel, bool> isShown, Action<FileBrowserTabViewModel> show)
        {
            var label = new TrimmedTextBlock
            {
                Text = text,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new Thickness(icon == null ? 28 : 8, 0, 0, 0),
            };
            var content = new DockPanel { Children = { label } };
            if (icon is { } symbol)
                content.Children.Insert(0, new FluentIcon { Icon = symbol, FontSize = 16, Width = 20 });

            var row = new Button { Classes = { "navigation" }, Content = content };
            AutomationProperties.SetName(row, text);
            row.Click += (_, _) =>
            {
                if (ViewModel is { } current)
                    show(current);
            };
            NavigationRows.Children.Add(row);
            _navigation.Add((row, isShown));
            return row;
        }
    }

    private void ShowPage(FileBrowserTabViewModel viewModel)
    {
        FileBrowserPage page = viewModel.Page.Value;
        bool isWide = viewModel.IsWide.Value && page != FileBrowserPage.ProjectAssets;
        Navigation.IsVisible = isWide;
        Tabs.IsVisible = !viewModel.IsWide.Value && page != FileBrowserPage.ProjectAssets;
        FolderBar.IsVisible = page == FileBrowserPage.Folder;
        HomeButton.IsVisible = !isWide;
        bool showsTree = page == FileBrowserPage.Folder && viewModel.ViewMode.Value == FileBrowserViewMode.Tree
            && string.IsNullOrWhiteSpace(viewModel.SearchText.Value);
        FolderTree.IsVisible = showsTree;
        Files.IsVisible = page is FileBrowserPage.Project or FileBrowserPage.Folder && !showsTree;

        foreach ((Button button, Func<FileBrowserTabViewModel, bool> isShown) in _navigation)
            button.Classes.Set("selected", isShown(viewModel));
        MarkCurrentPlace(viewModel);

        _selectingTab = true;
        PageTabs.SelectedIndex = page switch
        {
            FileBrowserPage.Project => 0,
            FileBrowserPage.Storage => 2 + viewModel.AvailableStorages.Value.ToList().IndexOf(viewModel.ActiveStorageProvider.Value!),
            FileBrowserPage.ProjectAssets => PageTabs.SelectedIndex,
            _ => 1,
        };
        _selectingTab = false;

        string mode = viewModel.ViewMode.Value switch
        {
            FileBrowserViewMode.Icon => Strings.IconView,
            FileBrowserViewMode.Tree => Strings.TreeView,
            _ => Strings.ListView,
        };
        AutomationProperties.SetHelpText(ViewModeButton, mode);
        UpdateFavoriteButton(viewModel);
        UpdateEmptyState(viewModel);
    }

    // The place that the open folder is, in the column beside the files.
    private void MarkCurrentPlace(FileBrowserTabViewModel viewModel)
    {
        string current = viewModel.Page.Value == FileBrowserPage.Folder ? viewModel.RootPath.Value : string.Empty;
        foreach (FileEntryControl place in NavigationRows.GetVisualDescendants().OfType<FileEntryControl>())
            place.Classes.Set("current", current.Length > 0 && place.Item?.FullPath == current);
    }

    private void UpdateFavoriteButton(FileBrowserTabViewModel viewModel)
    {
        bool isFavorite = viewModel.Favorites.Contains(viewModel.RootPath.Value);
        string text = isFavorite ? Strings.RemoveFromFavorites : Strings.AddToFavorites;
        ToolTip.SetTip(FavoriteButton, text);
        AutomationProperties.SetName(FavoriteButton, text);
        FavoriteIcon.IconVariant = isFavorite ? IconVariant.Filled : IconVariant.Regular;
    }

    private void UpdateEmptyState(FileBrowserTabViewModel viewModel)
    {
        FileBrowserPage page = viewModel.Page.Value;
        bool isSearching = !string.IsNullOrWhiteSpace(viewModel.SearchText.Value);
        bool isEmpty = !viewModel.IsListing.Value && page switch
        {
            FileBrowserPage.Project => viewModel.Groups.Value.Count == 0,
            FileBrowserPage.Folder when FolderTree.IsVisible => viewModel.TreeRootItems.Count == 0,
            FileBrowserPage.Folder => viewModel.Groups.Value.Count == 0,
            _ => false,
        };
        EmptyPage.IsVisible = isEmpty;
        LimitText.IsVisible = viewModel.ListedLimit.Value != null;
        LimitText.Text = string.Format(CultureInfo.CurrentCulture, Strings.FileBrowser_Limited, viewModel.ListedLimit.Value);
        if (!isEmpty) return;

        if (isSearching)
        {
            Show(Icon.Search, string.Format(CultureInfo.CurrentCulture, Strings.Library_NoResults, viewModel.SearchText.Value?.Trim()), null, null);
        }
        else if (page == FileBrowserPage.Project && viewModel.ShowsUnusedOnly.Value && viewModel.HasMedia)
        {
            var all = new Button { Name = "ShowAllButton", Content = Strings.ShowAllAnimations };
            all.Click += (_, _) => viewModel.ShowsUnusedOnly.Value = false;
            Show(Icon.CheckmarkCircle, Strings.FileBrowser_NoUnusedMedia, null, all);
        }
        else if (page == FileBrowserPage.Folder)
        {
            Show(Icon.FolderOpen, Strings.FileBrowser_EmptyFolder, Strings.FileBrowser_DropToAdd, null);
        }
        else
        {
            Icon icon = viewModel.SelectedKind.Value switch
            {
                FileKind.Image when viewModel.IsWide.Value => Icon.Image,
                FileKind.Audio when viewModel.IsWide.Value => Icon.MusicNote1,
                FileKind.Scene when viewModel.IsWide.Value => Icon.Filmstrip,
                FileKind.Other when viewModel.IsWide.Value => Icon.Document,
                _ => Icon.VideoClip,
            };
            Show(icon, Strings.FileBrowser_NoMedia, Strings.FileBrowser_DropToAdd, CreateImportButton());
        }

        void Show(Icon icon, string title, string? description, Control? action)
        {
            EmptyIcon.Icon = icon;
            Empty.Title = title;
            Empty.Description = description;
            // The button stays while the state does, so that it keeps the focus.
            if (action?.Name != (Empty.Content as Control)?.Name)
                Empty.Content = action;
        }
    }

    private Button CreateImportButton()
    {
        var button = new Button
        {
            Name = "ImportButton",
            Content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FluentIcon { Icon = Icon.ArrowImport, FontSize = 16, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
                    new TextBlock { Text = Strings.PropertyPanel_ImportMedia, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
                },
            },
        };
        UsageTracking.SetFeature(button, "FileBrowser.ImportMedia");
        AutomationProperties.SetName(button, Strings.PropertyPanel_ImportMedia);
        button.Click += async (_, _) =>
        {
            if (ViewModel is { } viewModel)
                await viewModel.ImportMediaAsync(this, _captionChooser);
        };
        return button;
    }

    // The names of the tabs are small where they would not all be in view otherwise.
    private void FitTabs()
    {
        PageTabs.Classes.Set("compact", false);
        PageTabs.Measure(Size.Infinity);
        PageTabs.Classes.Set("compact", TabScroll.Bounds.Width > 0 && PageTabs.DesiredSize.Width > TabScroll.Bounds.Width);
    }

    private void OnTabSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_selectingTab || ViewModel is not { } viewModel) return;

        switch (PageTabs.SelectedIndex)
        {
            case 0:
                viewModel.NavigateToHome();
                break;
            case 1:
                // The folder that was open is still there when the user comes back from a storage.
                viewModel.ShowDevice();
                break;
            case int index when index - 2 < viewModel.AvailableStorages.Value.Count && index >= 2:
                viewModel.OpenStorage(viewModel.AvailableStorages.Value[index - 2]);
                break;
        }

        PageTabs.ContainerFromIndex(PageTabs.SelectedIndex)?.BringIntoView();
    }

    private static bool IsShownTab(object? source)
        => (source as Visual)?.FindAncestorOfType<TabStripItem>(includeSelf: true) is { IsSelected: true };

    private void OnTabTapped(object? sender, TappedEventArgs e)
    {
        if (_pressedShownTab && LeaveFolder())
            e.Handled = true;
        _pressedShownTab = false;
    }

    private void OnTabKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && e.KeyModifiers == KeyModifiers.None && IsShownTab(e.Source) && LeaveFolder())
            e.Handled = true;
    }

    // The tab of this device leads from an open folder back to the places.
    private bool LeaveFolder()
    {
        if (ViewModel is not { Page.Value: FileBrowserPage.Folder } viewModel) return false;

        viewModel.ShowPlaces();
        return true;
    }

    private void OnTabsWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
        TabScroll.Offset = TabScroll.Offset.WithX(TabScroll.Offset.X - (delta * 16));
        e.Handled = true;
    }

    private void OnPlacesClick(object? sender, RoutedEventArgs e) => ViewModel?.ShowPlaces();

    private void OnFavoriteClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.ToggleFavorite(viewModel.RootPath.Value);
            UpdateFavoriteButton(viewModel);
        }
    }

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SearchText.Value = string.Empty;
        SearchBox.Focus();
    }

    private void BreadcrumbBarItemClicked(FABreadcrumbBar sender, FABreadcrumbBarItemClickedEventArgs args)
        => ViewModel?.NavigateToBreadcrumb(args.Index);

    private async void OnStorageBreadcrumbClicked(FABreadcrumbBar sender, FABreadcrumbBarItemClickedEventArgs e)
    {
        if (e.Item is FileBrowserStorageBreadcrumb breadcrumb && ViewModel?.StorageNavigation.Value is { } navigation)
            await navigation.NavigateToAsync(breadcrumb);
    }

    private void OnCloseProjectAssets(object? sender, RoutedEventArgs e) => ViewModel?.CloseProjectAssets();

    private async void OnRefreshProjectAssets(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.ActiveProjectAssets.Value is { } assets) await assets.RefreshAsync();
    }
}
