using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Language;
using Beutl.Reactive;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Controls.PropertyEditors;

// What some items of a picker are listed under, from the lowest order to the highest.
public sealed record PickerSection(int Order, string Title, string? Description = null);

public class PinnableLibraryItem(string displayName, bool isPinned, object userData, string? description = null) : IEquatable<PinnableLibraryItem?>
{
    public string DisplayName { get; } = displayName;

    public bool IsPinned { get; } = isPinned;

    public object UserData { get; } = userData;

    public string? Description { get; } = description;

    // Null while the items are listed without sections, such as what a search finds.
    public PickerSection? Section { get; init; }

    // The moving picture of the item, or null for one without.
    public IAnimatedThumbnailSource? Thumbnail { get; init; }

    // Stands for an item that has no picture among others that have.
    public Icon? Icon { get; init; }

    public bool Equals(PinnableLibraryItem? other)
    {
        if (ReferenceEquals(null, other)) return false;
        if (ReferenceEquals(this, other)) return true;
        return DisplayName == other.DisplayName && IsPinned == other.IsPinned && Equals(UserData, other.UserData);
    }

    public override bool Equals(object? obj)
    {
        return ReferenceEquals(this, obj) || obj is PinnableLibraryItem other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(IsPinned, UserData);
    }
}

// Picks one of the items of the library, or of another list, by a click or by the arrow keys and Enter. It looks like the
// library tab: a search field, tabs if objects can be referred to as well, and the items under the headings of their sections.
public partial class LibraryItemPickerFlyoutPresenter : DraggablePickerFlyoutPresenter
{
    // How many tiles a row of the tile view holds, which the arrow keys move by.
    public const int TileColumns = 3;

    private const string IsBusyPseudoClass = ":busy";
    private const string ShowReferencesPseudoClass = ":show-references";
    private const string NoResultsPseudoClass = ":no-results";
    private const string CanShowTilesPseudoClass = ":can-show-tiles";
    private const string TilesPseudoClass = ":tiles";
    private const string HasSectionsPseudoClass = ":has-sections";
    private const string GroupedPseudoClass = ":grouped";

    internal static readonly DirectProperty<LibraryItemPickerFlyoutPresenter, IReadOnlyList<PinnableLibraryItem>?> ListedItemsProperty =
        AvaloniaProperty.RegisterDirect<LibraryItemPickerFlyoutPresenter, IReadOnlyList<PinnableLibraryItem>?>(
            nameof(ListedItems), o => o.ListedItems);

    internal static readonly DirectProperty<LibraryItemPickerFlyoutPresenter, IReadOnlyList<PickerItemGroup>?> GroupsProperty =
        AvaloniaProperty.RegisterDirect<LibraryItemPickerFlyoutPresenter, IReadOnlyList<PickerItemGroup>?>(
            nameof(Groups), o => o.Groups);

    private readonly CompositeDisposable _templateDisposables = [];
    private TextBox? _searchTextBox;
    private TabStrip? _tabs;
    private Button? _tilesButton;
    private ListBox? _listBox;
    private ListBox? _tileListBox;
    private ListBox? _referenceListBox;

    public LibraryItemPickerFlyoutPresenter()
    {
        // The pin buttons belong to the item template, so the presenter handles their clicks.
        AddHandler(Button.ClickEvent, OnButtonClick, handledEventsToo: true);
    }

    public event Action<PinnableLibraryItem>? Pinned;

    public event Action<PinnableLibraryItem>? Unpinned;

    public event Action? AddFolderClicked;

    // Raised after the item that was clicked has been selected.
    public event Action? ItemClicked;

    [GeneratedStyledProperty]
    public partial PinnableLibraryItem? SelectedItem { get; set; }

    [GeneratedStyledProperty]
    public partial ReactiveCollection<PinnableLibraryItem>? Items { get; set; }

    // Whether the items have sections while nothing is searched for.
    [GeneratedStyledProperty]
    public partial bool HasSections { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsBusy { get; set; }

    [GeneratedStyledProperty]
    public partial bool ShowAll { get; set; }

    // Whether the picker has more items than it lists, which the ShowAll button expands to. Pickers with a fixed
    // set of items hide it instead of offering a button that would do nothing.
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool CanShowAll { get; set; }

    // Whether the picker adds folders of its own, which puts the folder button in the toolbar.
    [GeneratedStyledProperty]
    public partial bool CanAddFolder { get; set; }

    [GeneratedStyledProperty]
    public partial string? SearchText { get; set; }

    [GeneratedStyledProperty]
    public partial bool ShowReferencesTab { get; set; }

    [GeneratedStyledProperty]
    public partial bool ShowReferences { get; set; }

    [GeneratedStyledProperty]
    public partial ReactiveCollection<PinnableLibraryItem>? ReferenceItems { get; set; }

    // 検索に一致する項目がないとき、リストの代わりに表示する文言 (null なら何も表示しない)
    [GeneratedStyledProperty]
    public partial string? NoResultsText { get; set; }

    // The template of the listed items. A theme sets it here: the list sets its own from the control template,
    // which a style on the list cannot override.
    [GeneratedStyledProperty]
    public partial IDataTemplate? ItemTemplate { get; set; }

    // Whether the rows of the list start with the picture or the icon of the item.
    [GeneratedStyledProperty]
    public partial bool HasPictures { get; set; }

    // Whether the items have moving thumbnails, so the picker offers to show them as tiles and opens big enough
    // for tiles in either view: a picker keeps the size it opened with.
    [GeneratedStyledProperty]
    public partial bool CanShowTiles { get; set; }

    // Whether the items show as tiles with their thumbnails rather than as a list, when they have thumbnails.
    [GeneratedStyledProperty]
    public partial bool ShowTiles { get; set; }

    // The items in the order of the lists, which have a pinned item in its section and among the pinned ones.
    internal IReadOnlyList<PinnableLibraryItem>? ListedItems
    {
        get;
        private set => SetAndRaise(ListedItemsProperty, ref field, value);
    }

    internal IReadOnlyList<PickerItemGroup>? Groups
    {
        get;
        private set => SetAndRaise(GroupsProperty, ref field, value);
    }

    private bool IsShowingTiles => CanShowTiles && ShowTiles && !ShowReferences;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _templateDisposables.Clear();
        base.OnApplyTemplate(e);

        _searchTextBox = e.NameScope.Find<TextBox>("SearchTextBox");
        _tabs = e.NameScope.Find<TabStrip>("Tabs");
        _tilesButton = e.NameScope.Find<Button>("ShowTilesButton");
        _listBox = e.NameScope.Find<ListBox>("PART_ListBox");
        _tileListBox = e.NameScope.Find<ListBox>("PART_TileListBox");
        _referenceListBox = e.NameScope.Find<ListBox>("PART_ReferenceListBox");
        e.NameScope.Find<Button>("AddFolderButton")?.AddDisposableHandler(Button.ClickEvent, (_, _) => AddFolderClicked?.Invoke())
            .DisposeWith(_templateDisposables);
        e.NameScope.Find<Button>("ClearSearchButton")?.AddDisposableHandler(Button.ClickEvent, (_, _) => ClearSearch())
            .DisposeWith(_templateDisposables);
        _tilesButton?.AddDisposableHandler(Button.ClickEvent, (_, _) => ShowTiles = !ShowTiles)
            .DisposeWith(_templateDisposables);
        UpdateTilesButton();

        if (_tabs != null)
        {
            _tabs.SelectedIndex = ShowReferences ? 1 : 0;
            _tabs.GetObservable(SelectingItemsControl.SelectedIndexProperty)
                .Skip(1)
                .Subscribe(index => ShowReferences = index == 1)
                .DisposeWith(_templateDisposables);
            _tabs.AddDisposableHandler(GotFocusEvent, OnPartGotFocus)
                .DisposeWith(_templateDisposables);
        }

        this.AddDisposableHandler(KeyDownEvent, OnPresenterKeyDown, RoutingStrategies.Tunnel)
            .DisposeWith(_templateDisposables);

        this.AddDisposableHandler(TextInputEvent, OnPresenterTextInput)
            .DisposeWith(_templateDisposables);

        _searchTextBox?.AddDisposableHandler(KeyDownEvent, OnSearchBoxKeyDown, RoutingStrategies.Tunnel)
            .DisposeWith(_templateDisposables);

        foreach (ListBox? listBox in new[] { _listBox, _tileListBox, _referenceListBox })
        {
            if (listBox is null) continue;

            listBox.Focusable = true;
            listBox.AddDisposableHandler(KeyDownEvent, OnListBoxKeyDown, RoutingStrategies.Tunnel)
                .DisposeWith(_templateDisposables);
            listBox.AddDisposableHandler(TappedEvent, OnListBoxTapped)
                .DisposeWith(_templateDisposables);
            listBox.AddDisposableHandler(GotFocusEvent, OnPartGotFocus)
                .DisposeWith(_templateDisposables);
            listBox.GetObservable(ItemsControl.ItemCountProperty)
                .Subscribe(_ => UpdateNoResults())
                .DisposeWith(_templateDisposables);
            // Not a binding, which would go from the item in its section to the same one among the pinned items.
            listBox.GetObservable(SelectingItemsControl.SelectedItemProperty)
                .Skip(1)
                .Where(_ => ReferenceEquals(listBox, GetCurrentListBox()))
                .Subscribe(item => SelectedItem = item as PinnableLibraryItem)
                .DisposeWith(_templateDisposables);
        }

        HighlightSelectedItem();
    }

    private void OnPresenterKeyDown(object? sender, KeyEventArgs e)
    {
        // Ctrl+F (Windows/Linux) または Cmd+F (macOS): 検索ボックスにフォーカス
        if (PickerListNavigation.IsSearchShortcut(e))
        {
            _searchTextBox?.Focus();
            _searchTextBox?.SelectAll();
            e.Handled = true;
        }
        // Tab switches between types and references.
        else if (ShowReferencesTab && PickerListNavigation.IsTabSwitch(e))
        {
            ShowReferences = !ShowReferences;
            _searchTextBox?.Focus();
            e.Handled = true;
        }
    }

    private void OnListBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not ListBox listBox) return;

        MoveSelection(listBox, e);
        if (e.Handled)
            listBox.Focus();
    }

    // The tiles move by tile and by row, the lists by item.
    private void MoveSelection(ListBox listBox, KeyEventArgs e)
    {
        if (ReferenceEquals(listBox, _tileListBox))
            PickerListNavigation.MoveSelectionInGrid(listBox, e, TileColumns, Groups);
        else
            PickerListNavigation.MoveSelection(listBox, e);
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            // Without a text to move in, every arrow key goes through the tiles.
            case Key.Left or Key.Right when e.KeyModifiers != KeyModifiers.None || !IsShowingTiles || !string.IsNullOrEmpty(SearchText):
                break;
            case Key.Up or Key.Down or Key.Left or Key.Right:
                // 検索ボックスにフォーカスを残したまま、結果の選択を移動する（タイルは行ごと）
                if (GetCurrentListBox() is { } listBox)
                {
                    MoveSelection(listBox, e);
                }

                e.Handled = true;
                break;
            case Key.Escape when !string.IsNullOrEmpty(SearchText):
                ClearSearch();
                e.Handled = true;
                break;
        }
    }

    // A click leaves the focus in the search box, where an input method can be used.
    private void OnPartGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (e.NavigationMethod == NavigationMethod.Pointer)
            _searchTextBox?.Focus();
    }

    private void OnListBoxTapped(object? sender, TappedEventArgs e)
    {
        if (PickerListNavigation.FindTappedItem(e) is not PinnableLibraryItem item) return;

        SelectedItem = item;
        e.Handled = true;
        ItemClicked?.Invoke();
    }

    // リストにフォーカスがあるときに入力された文字は、検索ボックスに送って検索を始める
    // (空白は入力済みの語の区切りとしてだけ送り、それ以外はリスト側のキー操作として扱う)
    private void OnPresenterTextInput(object? sender, TextInputEventArgs e)
    {
        if (_searchTextBox is null || string.IsNullOrEmpty(e.Text)) return;
        if (string.IsNullOrWhiteSpace(e.Text) && string.IsNullOrEmpty(SearchText)) return;

        string text = SearchText + e.Text;
        SearchText = text;
        _searchTextBox.Focus();
        _searchTextBox.CaretIndex = text.Length;
        e.Handled = true;
    }

    public override void FocusInitialElement()
    {
        Dispatcher.UIThread.Post(() => _searchTextBox?.Focus(), DispatcherPriority.Input);
    }

    // Enter takes the best match of a search unless another item is highlighted. Returns whether there is one to take.
    internal bool HighlightMatch()
    {
        if (SelectedItem == null && !string.IsNullOrWhiteSpace(SearchText) && GetCurrentListBox() is { ItemCount: > 0 } listBox)
            listBox.SelectedIndex = 0;

        return SelectedItem != null;
    }

    private void ClearSearch()
    {
        SearchText = null;
        _searchTextBox?.Focus();
    }

    private ListBox? GetCurrentListBox()
    {
        if (ShowReferences)
            return _referenceListBox;

        return IsShowingTiles ? _tileListBox : _listBox;
    }

    private void HighlightSelectedItem()
    {
        if (GetCurrentListBox() is { } listBox && !Equals(listBox.SelectedItem, SelectedItem))
            listBox.SelectedItem = SelectedItem;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty)
        {
            (change.OldValue as INotifyCollectionChanged)?.CollectionChanged -= OnItemsChanged;
            (change.NewValue as INotifyCollectionChanged)?.CollectionChanged += OnItemsChanged;
            ListItems();
        }
        else if (change.Property == HasSectionsProperty)
        {
            PseudoClasses.Set(HasSectionsPseudoClass, HasSections);
            ListItems();
        }
        else if (change.Property == SelectedItemProperty)
        {
            HighlightSelectedItem();
        }
        else if (change.Property == IsBusyProperty)
        {
            PseudoClasses.Set(IsBusyPseudoClass, IsBusy);
        }
        else if (change.Property == ShowReferencesProperty)
        {
            PseudoClasses.Set(ShowReferencesPseudoClass, ShowReferences);
            PseudoClasses.Set(TilesPseudoClass, IsShowingTiles);
            _tabs?.SelectedIndex = ShowReferences ? 1 : 0;
            SelectedItem = null;
            // The list of this tab can still have the item that was selected before the other tab was opened.
            HighlightSelectedItem();
            UpdateNoResults();
        }
        else if (change.Property == CanShowTilesProperty || change.Property == ShowTilesProperty)
        {
            PseudoClasses.Set(CanShowTilesPseudoClass, CanShowTiles);
            bool listFocused = _listBox?.IsKeyboardFocusWithin == true || _tileListBox?.IsKeyboardFocusWithin == true;
            PseudoClasses.Set(TilesPseudoClass, IsShowingTiles);
            UpdateTilesButton();
            UpdateNoResults();
            // The other view shows the same selection; the keys move it there now.
            HighlightSelectedItem();
            if (GetCurrentListBox() is { } shown)
            {
                if (listFocused)
                    shown.Focus();

                if (shown.SelectedIndex >= 0)
                    shown.ScrollIntoView(shown.SelectedIndex);
            }
        }
        else if (change.Property == SearchTextProperty || change.Property == NoResultsTextProperty)
        {
            UpdateNoResults();
        }
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (HasSections)
            ListItems();
    }

    private void ListItems()
    {
        if (!HasSections)
        {
            ListedItems = Items;
            return;
        }

        PinnableLibraryItem[] items = [.. Items ?? []];
        if (!items.Any(item => item.Section != null))
        {
            Groups = null;
            PseudoClasses.Set(GroupedPseudoClass, false);
            ListedItems = items;
            return;
        }

        var listed = new List<PinnableLibraryItem>();
        var groups = new List<PickerItemGroup>();
        Add(null, Strings.NewToolTab_Pinned, items.Where(item => item.IsPinned));
        foreach (IGrouping<PickerSection, PinnableLibraryItem> section in items.Where(item => item.Section != null)
                     .GroupBy(item => item.Section!)
                     .OrderBy(section => section.Key.Order))
        {
            Add(section.Key, section.Key.Title, section);
        }

        Groups = groups;
        PseudoClasses.Set(GroupedPseudoClass, true);
        ListedItems = listed;

        void Add(PickerSection? section, string title, IEnumerable<PinnableLibraryItem> sectionItems)
        {
            int start = listed.Count;
            listed.AddRange(sectionItems);
            if (listed.Count > start)
                groups.Add(new PickerItemGroup(section, title, start, listed.Count - start));
        }
    }

    private void UpdateTilesButton()
    {
        if (_tilesButton == null) return;

        string name = ShowTiles ? Strings.Library_ThumbnailView : Strings.ListView;
        ToolTip.SetTip(_tilesButton, name);
        AutomationProperties.SetName(_tilesButton, name);
    }

    private void UpdateNoResults()
    {
        PseudoClasses.Set(NoResultsPseudoClass,
            !string.IsNullOrEmpty(NoResultsText)
            && !string.IsNullOrWhiteSpace(SearchText)
            && GetCurrentListBox() is { ItemCount: 0 });
    }

    private void OnButtonClick(object? sender, RoutedEventArgs e)
    {
        // Not when it gets the focus, since a button that loses it is no longer pressed.
        if (e.Source is Button { IsPointerOver: true })
            _searchTextBox?.Focus();

        if (e.Source is not Button { Name: "PART_PinButton", DataContext: PinnableLibraryItem item }) return;

        if (GetCurrentListBox()?.ItemsPanelRoot is PickerItemsPanel panel)
            panel.KeepInPlace(TogglePin);
        else
            TogglePin();

        void TogglePin() => (item.IsPinned ? Unpinned : Pinned)?.Invoke(item);
    }
}
