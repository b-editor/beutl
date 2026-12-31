using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using Beutl.Editor.Services;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.LibraryTab.Views;

public sealed partial class LibraryTabView : UserControl
{
    private CompositeDisposable? _subscriptions;

    public LibraryTabView()
    {
        InitializeComponent();

        tabStrip.SelectionChanged += OnTabSelected;
        TabScroll.AddHandler(PointerWheelChangedEvent, OnTabsWheelChanged, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnLibraryKeyDown, RoutingStrategies.Tunnel);
        SearchBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        Tabs.SizeChanged += (_, _) => FitTabs();
    }

    private LibraryTabViewModel? ViewModel => DataContext as LibraryTabViewModel;

    // Shows the easings, which a tutorial asks to drag.
    internal void ShowEasings()
    {
        if (ViewModel is not { } viewModel) return;

        viewModel.SearchText.Value = string.Empty;
        viewModel.SelectedKind.Value = LibraryKind.Easings;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions?.Dispose();
        _subscriptions = null;
        if (ViewModel is not { } viewModel)
        {
            carousel.ItemsSource = null;
            tabStrip.ItemsSource = null;
            SearchPage.Content = null;
            return;
        }

        _subscriptions = [];
        tabStrip.ItemsSource = viewModel.Kinds.Select(CreateTab).ToArray();
        carousel.ItemsSource = viewModel.Kinds.Select(kind => CreatePage(viewModel, kind)).ToArray();
        var searchPage = new LibraryPage(viewModel, viewModel.SearchResults, canJump: false,
            () => viewModel.SearchResults.Any(section => section.Items.Any(IsOnPreview)));
        Tabs.ContextFlyout = CreateTabsMenu(viewModel);

        viewModel.SelectedKind.Subscribe(kind => tabStrip.SelectedIndex = (int)kind).DisposeWith(_subscriptions);
        viewModel.LibraryTabDisplayModes.CollectionChangedAsObservable()
            .Select(_ => 0)
            .StartWith(0)
            .Subscribe(_ => ShowTabs(viewModel))
            .DisposeWith(_subscriptions);
        // Away while nothing is searched for, when it would keep the preview drawing for its pictures.
        viewModel.IsSearching.Subscribe(isSearching => SearchPage.Content = isSearching ? searchPage : null)
            .DisposeWith(_subscriptions);
        viewModel.SearchText.Subscribe(_ => searchPage.ScrollToStart()).DisposeWith(_subscriptions);
        viewModel.SearchResults.CollectionChangedAsObservable()
            .Select(_ => 0)
            .Merge(viewModel.IsSearching.Select(_ => 0))
            .Merge(viewModel.SearchText.Select(_ => 0))
            .Subscribe(_ => UpdateNoResults(viewModel))
            .DisposeWith(_subscriptions);
        viewModel.ShowTiles.Subscribe(showTiles =>
            {
                string name = showTiles ? Strings.Library_ThumbnailView : Strings.ListView;
                ToolTip.SetTip(ViewModeButton, name);
                AutomationProperties.SetName(ViewModeButton, name);
            })
            .DisposeWith(_subscriptions);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ViewModel?.RefreshPins();
    }

    private static bool IsOnPreview(LibraryEntryViewModel entry)
        => entry.Kind is LibraryKind.Effects or LibraryKind.Transitions;

    private static Control CreatePage(LibraryTabViewModel viewModel, LibraryKindViewModel kind)
        => kind.Kind == LibraryKind.Nodes
            ? new NodesView()
            : new LibraryPage(viewModel, kind.Sections, canJump: true,
                () => kind.Kind is LibraryKind.Effects or LibraryKind.Transitions);

    private static TabStripItem CreateTab(LibraryKindViewModel kind) => new() { Content = kind.Title, Tag = kind };

    // The tabs to show, with the ones that are shown checked.
    private static FAMenuFlyout CreateTabsMenu(LibraryTabViewModel viewModel)
    {
        var menu = new FAMenuFlyout();
        menu.Opening += (_, _) => menu.ItemsSource = viewModel.Kinds.Select(kind =>
        {
            var item = new FAToggleMenuFlyoutItem { Text = kind.Title, IsChecked = viewModel.IsShown(kind) };
            item.Click += (_, _) => viewModel.LibraryTabDisplayModes[kind.Id] = viewModel.IsShown(kind)
                ? LibraryTabDisplayMode.Hide
                : LibraryTabDisplayMode.Show;
            return item;
        }).ToArray();
        return menu;
    }

    // The names of the tabs are small where they would not all be in view otherwise, as in a narrow pane or in a language
    // with long words.
    private void FitTabs()
    {
        tabStrip.Classes.Set("compact", false);
        tabStrip.Measure(Size.Infinity);
        tabStrip.Classes.Set("compact", tabStrip.DesiredSize.Width > TabScroll.Bounds.Width);
    }

    private void ShowTabs(LibraryTabViewModel viewModel)
    {
        foreach (TabStripItem tab in tabStrip.Items.OfType<TabStripItem>())
            tab.IsVisible = viewModel.IsShown((LibraryKindViewModel)tab.Tag!);

        if (TabScroll.Bounds.Width > 0)
            FitTabs();

        if (!viewModel.IsShown(viewModel.Kinds[(int)viewModel.SelectedKind.Value])
            && viewModel.Kinds.FirstOrDefault(viewModel.IsShown) is { } first)
        {
            viewModel.SelectedKind.Value = first.Kind;
        }
    }

    private void OnTabSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is not { } viewModel || tabStrip.SelectedItem is not TabStripItem { Tag: LibraryKindViewModel kind } tab) return;

        viewModel.SelectedKind.Value = kind.Kind;
        tab.BringIntoView();
        if (tabStrip.IsPointerOver || tabStrip.IsKeyboardFocusWithin)
            UsageTelemetry.Current?.Record("tool.setting", "Library", "Section." + kind.Id);
    }

    private void OnTabsWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
        TabScroll.Offset = TabScroll.Offset.WithX(TabScroll.Offset.X - (delta * 16));
        e.Handled = true;
    }

    private void OnLibraryKeyDown(object? sender, KeyEventArgs e)
    {
        if (!PickerListNavigation.IsSearchShortcut(e)) return;

        SearchBox.Focus();
        SearchBox.SelectAll();
        e.Handled = true;
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || string.IsNullOrEmpty(SearchBox.Text)) return;

        ViewModel?.SearchText.Value = string.Empty;
        e.Handled = true;
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SearchText.Value = string.Empty;
        SearchBox.Focus();
    }

    private void OnViewModeClick(object? sender, RoutedEventArgs e) => ViewModel?.ToggleShowTiles();

    private void UpdateNoResults(LibraryTabViewModel viewModel)
    {
        NoResults.IsVisible = viewModel.IsSearching.Value && viewModel.SearchResults.Count == 0;
        if (NoResults.IsVisible)
            NoResults.Title = string.Format(CultureInfo.CurrentCulture, Strings.Library_NoResults, viewModel.SearchText.Value?.Trim());

        FindExtensionsButton.IsVisible = viewModel.CanFindExtensions;
    }

    private void OnFindExtensionsClick(object? sender, RoutedEventArgs e) => ViewModel?.FindExtensions();
}
