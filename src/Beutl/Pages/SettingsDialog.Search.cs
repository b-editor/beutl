using Avalonia;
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

// A row of the results: a page, or a setting on it.
internal sealed record SettingsSearchItem(SettingsSearchResult Page, SettingsSearchRow? Row, FAIconSource? Icon)
{
    public string Title => Row?.Title ?? Page.Title;

    public string? Description => Row?.Description;

    public string? Section => Row?.Section;

    public bool IsPage => Row is null;

    public bool IsSameAs(SettingsSearchItem? other)
        => other is not null && Equals(Page.Key, other.Page.Key) && Row?.Title == other.Row?.Title && Section == other.Section;
}

// The search box above the pages of the pane. While something is typed in it, the results take the place of the pages:
// each page, with the settings found on it below. A setting opens its page and is shown there. The results are a list of
// their own, as FANavigationView does not take other items well: a selection made in code closes its pane in a narrow
// window, and new items make it throw after the selected one was clicked again.
public sealed partial class SettingsDialog
{
    // How much of the page shows above and below a setting that the search scrolls to.
    private const double RevealMargin = 96;

    private SettingsSearch? _search;
    private IDisposable? _extensionsSubscription;
    // What was last opened from the results, which stays selected while the results change.
    private SettingsSearchItem? _openedSearchItem;
    private bool _isOpeningSearchResult;
    // Whether the arrow keys chose the selected result, which Enter opens then.
    private bool _isResultPicked;

    private bool IsSearching => nav.Classes.Contains("searching");

    private void InitializeSearch()
    {
        SearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == AutoCompleteBox.TextProperty)
                UpdateSearch();
        };
        SearchBox.AddHandler(KeyDownEvent, OnSearchBoxKeyDown, RoutingStrategies.Tunnel);
        PickerListNavigation.ConfirmOnClickOrEnter(ResultList, item => OpenSearchItem((SettingsSearchItem)item));
        nav.PropertyChanged += (_, e) =>
        {
            // A closed pane has room for the icons of the pages alone.
            if (e.Property == FANavigationView.IsPaneOpenProperty && !nav.IsPaneOpen)
                ClearSearch();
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
        if (!IsSearching)
            return;

        if (_openedSearchItem?.Page.Key is Extension)
            _openedSearchItem = null;
        UpdateSearch();
    }

    private void ClearSearch() => SearchBox.Text = string.Empty;

    private void UpdateSearch()
    {
        bool isSearching = _search is not null && !string.IsNullOrWhiteSpace(SearchBox.Text);
        SettingsSearchItem[] items = isSearching ? CreateSearchItems(_search!.Find(SearchBox.Text)) : [];
        nav.Classes.Set("searching", isSearching);
        ResultList.ItemsSource = items;
        SearchResults.IsVisible = isSearching;
        NoSearchResults.IsVisible = items.Length == 0;
        if (!isSearching)
            _openedSearchItem = null;
        _isResultPicked = false;
        SelectShownResult();
    }

    private static SettingsSearchItem[] CreateSearchItems(SettingsSearchResult[] results)
        =>
        [
            .. results.SelectMany(result => result.Rows
                .Select(row => new SettingsSearchItem(result, row, null))
                .Prepend(new SettingsSearchItem(result, null, FindPaneEntry(result)?.CreateIcon()))),
        ];

    private static SettingsPaneEntry? FindPaneEntry(SettingsSearchResult result)
    {
        Type context = result.Key as Type ?? typeof(AnExtensionSettingsPageViewModel);
        return FindPaneEntry(s_pages.First(page => page.ContextType == context).PageType);
    }

    // Selects the setting that was opened from the results, or else the page that is shown.
    private void SelectShownResult()
    {
        object? context = (frame.Content as Control)?.DataContext;
        SettingsSearchItem[] items = [.. ResultList.Items.OfType<SettingsSearchItem>()];
        ResultList.SelectedItem = Array.Find(items, item => item.IsSameAs(_openedSearchItem))
            ?? Array.Find(items, item => item.IsPage && item.Page.IsPageOf(context));
    }

    private void OpenSearchItem(SettingsSearchItem item)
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
        SelectShownResult();
        // Over the page, the pane closes as it does after a click on a page.
        if (nav.DisplayMode != FANavigationViewDisplayMode.Expanded)
            nav.IsPaneOpen = false;
        if (item.Row is { Opens: null } row)
        {
            // Once the page has its rows, and they their places.
            Dispatcher.UIThread.Post(() => Reveal(row.Title, row.Section), DispatcherPriority.Loaded);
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

    // Scrolls the page to the row with the title in the section and lights the row up. One that opens is opened.
    private void Reveal(string title, string? section)
    {
        OptionsDisplayItem? row = (frame.Content as Control)?.GetVisualDescendants().OfType<OptionsDisplayItem>()
            .Where(row => row.IsEffectivelyVisible && FindTitle(row) == title)
            .OrderByDescending(row => FindSection(row) == section)
            .FirstOrDefault();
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

    // The title above the group that a row is in, or null for a group without one.
    private static string? FindSection(OptionsDisplayItem row)
        => row.GetVisualAncestors().OfType<Border>().LastOrDefault(border => border.Classes.Contains("options-group")) is { Parent: Panel panel } group
           && panel.Children.IndexOf(group) is > 0 and var index
           && panel.Children[index - 1] is TextBlock title
            ? title.Text
            : null;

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
        switch (e.Key)
        {
            case Key.Escape when !string.IsNullOrEmpty(SearchBox.Text):
                ClearSearch();
                e.Handled = true;
                break;
            case Key.Enter when ResultList.Items.OfType<SettingsSearchItem>().FirstOrDefault() is { } first:
                OpenSearchItem(_isResultPicked && ResultList.SelectedItem is SettingsSearchItem picked
                    ? picked
                    : first with { Row = first.Page.BestRow });
                e.Handled = true;
                break;
            case Key.Down or Key.Up when IsSearching:
                // The first press starts at the best match, wherever the page that is shown is among the results.
                if (!_isResultPicked)
                    ResultList.SelectedIndex = -1;
                PickerListNavigation.MoveSelection(ResultList, e);
                _isResultPicked = true;
                e.Handled = true;
                break;
            case Key.Down:
                // Otherwise the box would open its list, which is empty.
                (nav.SelectedItem as Control)?.Focus(NavigationMethod.Directional);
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
