using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using Reactive.Bindings.Extensions;

namespace Beutl.Pages;

// The search box above the pages of the pane. While something is typed in it, the pane lists what the search finds in
// their place: each page, with the settings found on it below. A setting opens its page and is shown there.
public sealed partial class SettingsDialog
{
    // How much of the page shows above and below a setting that the search scrolls to.
    private const double RevealMargin = 96;

    private SettingsSearch? _search;
    private IDisposable? _extensionsSubscription;
    // What was last opened from the results, whose item stays selected while the results change.
    private SearchItem? _openedSearchItem;
    private bool _isOpeningSearchResult;

    // What an item of the results stands for: a page, or a setting on it.
    private sealed record SearchItem(SettingsSearchResult Page, SettingsSearchRow? Row)
    {
        public bool IsSameAs(SearchItem? other)
            => other is not null && Equals(Page.Key, other.Page.Key) && Row?.Title == other.Row?.Title;
    }

    private void InitializeSearch()
    {
        SearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == AutoCompleteBox.TextProperty)
                UpdateSearch();
        };
        SearchBox.AddHandler(KeyDownEvent, OnSearchBoxKeyDown, RoutingStrategies.Tunnel);
        nav.PropertyChanged += (_, e) =>
        {
            // Settings have no icon to show in a closed pane, so the pages come back. After the click that closed it.
            if (e.Property == FANavigationView.IsPaneOpenProperty && !nav.IsPaneOpen)
                Dispatcher.UIThread.Post(ClearSearch);
        };
    }

    private void ResetSearch()
    {
        _search = _viewModel is { } settings
            ? new SettingsSearch(settings, [.. s_pages.OfType<SettingsPaneEntry>()
                .Select(page => new SettingsSearchTarget(page.ContextType, page.GetTitle, () => page.GetContext(settings)))])
            : null;
        _extensionsSubscription?.Dispose();
        _extensionsSubscription = _viewModel?.LoadedExtensions.CollectionChangedAsObservable()
            .Subscribe(_ => Dispatcher.UIThread.Post(OnExtensionsChanged));
        ClearSearch();
    }

    private void StopSearch()
    {
        _extensionsSubscription?.Dispose();
        _extensionsSubscription = null;
        _search = null;
    }

    // The results of an extension go with it, such as those of a development build that is built again: they would keep it
    // in memory, and open settings that nothing reads any more.
    private void OnExtensionsChanged()
    {
        if (ReferenceEquals(nav.MenuItemsSource, _pageItems))
            return;

        if (_openedSearchItem?.Page.Key is Extension)
            _openedSearchItem = null;
        UpdateSearch();
    }

    private void ClearSearch() => SearchBox.Text = string.Empty;

    private void UpdateSearch()
    {
        bool isSearching = _search is not null && !string.IsNullOrWhiteSpace(SearchBox.Text);
        SettingsSearchResult[] results = isSearching ? _search!.Find(SearchBox.Text) : [];
        var previous = (List<FANavigationViewItem>)nav.MenuItemsSource;
        nav.MenuItemsSource = isSearching ? CreateSearchItems(results) : _pageItems;
        // The navigation view holds on to items that it no longer shows, and they would hold an extension that is unloaded.
        if (!ReferenceEquals(previous, _pageItems))
            previous.ForEach(item => item.Tag = null);
        NoSearchResults.IsVisible = isSearching && results.Length == 0;
        if (!isSearching)
            _openedSearchItem = null;
        SelectShownItem();
    }

    private static List<FANavigationViewItem> CreateSearchItems(SettingsSearchResult[] results)
    {
        var items = new List<FANavigationViewItem>();
        foreach (SettingsSearchResult result in results)
        {
            items.Add(new FANavigationViewItem
            {
                Content = result.Title,
                IconSource = FindPaneEntry(result)?.CreateIcon(),
                Tag = new SearchItem(result, null),
            });
            items.AddRange(result.Rows.Select(row =>
            {
                var item = new FANavigationViewItem
                {
                    Content = row,
                    Tag = new SearchItem(result, row),
                };
                AutomationProperties.SetName(item, row.Title);
                return item;
            }));
        }

        return items;
    }

    private static SettingsPaneEntry? FindPaneEntry(SettingsSearchResult result)
    {
        Type context = result.Key as Type ?? typeof(AnExtensionSettingsPageViewModel);
        return FindPaneEntry(s_pages.First(page => page.ContextType == context).PageType);
    }

    // Selects the item of the page that is shown, or of the setting that was opened from the results.
    private void SelectShownItem()
    {
        var items = (List<FANavigationViewItem>)nav.MenuItemsSource;
        object? context = (frame.Content as Control)?.DataContext;
        Type? shown = FindPaneEntry(frame.Content?.GetType())?.PageType;
        nav.SelectedItem = ReferenceEquals(items, _pageItems)
            ? items.Find(item => Equals(item.Tag, shown)) ?? nav.SelectedItem
            : items.Find(item => ((SearchItem)item.Tag!).IsSameAs(_openedSearchItem))
              ?? items.Find(item => item.Tag is SearchItem { Row: null } found && found.Page.IsPageOf(context));
    }

    private void OpenSearchItem(SearchItem item)
    {
        object? shown = (frame.Content as Control)?.DataContext;
        if (_viewModel is not { } settings || (item.Row?.Opens?.Invoke(settings) ?? item.Page.GetContext(shown)) is not { } context)
            return;

        item.Page.Prepare?.Invoke();
        _isOpeningSearchResult = true;
        try
        {
            ShowPage(settings, context);
        }
        finally
        {
            _isOpeningSearchResult = false;
        }

        _openedSearchItem = item;
        SelectShownItem();
        if (item.Row is { Opens: null } row)
        {
            // Once the page has its rows, and they their places.
            Dispatcher.UIThread.Post(() => Reveal(row.Title), DispatcherPriority.Loaded);
        }
    }

    private void ShowPage(SettingsDialogViewModel settings, object context)
    {
        if (ReferenceEquals((frame.Content as Control)?.DataContext, context))
            return;

        Type pageType = _pageResolver.GetPageType(context.GetType());
        // A sub page leads back to the page it belongs to, which is behind it as if it had been opened from there.
        if (FindPaneEntry(pageType) is { } parent && parent.PageType != pageType && FindPaneEntry(frame.Content?.GetType()) != parent)
            frame.Navigate(parent.PageType, parent.GetContext(settings), new FASuppressNavigationTransitionInfo());

        frame.Navigate(pageType, context, SharedNavigationTransitionInfo.Instance);
    }

    // Scrolls the page to the row with the title and lights the row up. One that opens is opened.
    private void Reveal(string title)
    {
        OptionsDisplayItem? row = (frame.Content as Control)?.GetVisualDescendants().OfType<OptionsDisplayItem>()
            .FirstOrDefault(row => row.IsEffectivelyVisible && FindTitle(row) == title);
        if (row is null)
            return;

        if (row is { Expands: true, Clickable: true })
            row.IsExpanded = true;
        row.BringIntoView(new Rect(row.Bounds.Size).Inflate(new Thickness(0, RevealMargin)));
        row.Highlight();
    }

    // The title of a row: its header, or the first line of one with more lines.
    internal static string? FindTitle(OptionsDisplayItem row)
        => row.Header as string ?? (row.Header as Panel)?.Children.OfType<TextBlock>().FirstOrDefault()?.Text;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !PickerListNavigation.IsSearchShortcut(e))
            return;

        e.Handled = true;
        nav.IsPaneOpen = true;
        // A pane that was closed gets its box with the next layout.
        Dispatcher.UIThread.Post(() => SearchBox.Focus(NavigationMethod.Tab), DispatcherPriority.Loaded);
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        var items = (List<FANavigationViewItem>)nav.MenuItemsSource;
        switch (e.Key)
        {
            case Key.Escape when !string.IsNullOrEmpty(SearchBox.Text):
                ClearSearch();
                e.Handled = true;
                break;
            case Key.Enter when items.FirstOrDefault()?.Tag is SearchItem first:
                OpenSearchItem(first with { Row = first.Page.BestRow });
                e.Handled = true;
                break;
            case Key.Down:
                items.FirstOrDefault()?.Focus(NavigationMethod.Directional);
                e.Handled = true;
                break;
        }
    }

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        ClearSearch();
        SearchBox.Focus();
    }
}
