using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Reactive;
using Reactive.Bindings;

namespace Beutl.Controls.PropertyEditors;

public partial class OutputPickerFlyoutPresenter : DraggablePickerFlyoutPresenter
{
    private const string SearchBoxPseudoClass = ":search-box";
    private const string ShowPresetsPseudoClass = ":show-presets";

    private readonly CompositeDisposable _keyboardDisposables = [];
    private TextBox? _searchTextBox;
    private ListBox? _profileListBox;
    private ListBox? _presetListBox;
    private ToggleButton? _profilesTabButton;
    private ToggleButton? _presetsTabButton;

    public OutputPickerFlyoutPresenter()
    {
        // The pin and more buttons belong to the item template, so the presenter handles their clicks.
        AddHandler(Button.ClickEvent, OnItemButtonClick, handledEventsToo: true);
    }

    public event Action<PinnableLibraryItem>? Pinned;

    public event Action<PinnableLibraryItem>? Unpinned;

    public event Action<PinnableLibraryItem, Control>? MoreMenuRequested;

    [GeneratedStyledProperty]
    public partial ReactiveCollection<PinnableLibraryItem>? ProfileItems { get; set; }

    [GeneratedStyledProperty]
    public partial ReactiveCollection<PinnableLibraryItem>? PresetItems { get; set; }

    [GeneratedStyledProperty]
    public partial PinnableLibraryItem? SelectedProfile { get; set; }

    [GeneratedStyledProperty]
    public partial PinnableLibraryItem? SelectedPreset { get; set; }

    [GeneratedStyledProperty]
    public partial bool ShowPresets { get; set; }

    [GeneratedStyledProperty]
    public partial bool ShowSearchBox { get; set; }

    [GeneratedStyledProperty]
    public partial string? SearchText { get; set; }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _keyboardDisposables.Clear();
        base.OnApplyTemplate(e);

        _searchTextBox = e.NameScope.Find<TextBox>("SearchTextBox");
        _profileListBox = e.NameScope.Find<ListBox>("PART_ProfileListBox");
        _presetListBox = e.NameScope.Find<ListBox>("PART_PresetListBox");
        _profilesTabButton = e.NameScope.Find<ToggleButton>("ProfilesTabButton");
        _presetsTabButton = e.NameScope.Find<ToggleButton>("PresetsTabButton");

        if (_profileListBox != null)
            _profileListBox.Focusable = true;
        if (_presetListBox != null)
            _presetListBox.Focusable = true;

        _profilesTabButton
            ?.AddDisposableHandler(Button.ClickEvent, OnProfilesTabClick)
            .DisposeWith(_keyboardDisposables);
        _presetsTabButton?.AddDisposableHandler(Button.ClickEvent, OnPresetsTabClick).DisposeWith(_keyboardDisposables);

        this.AddDisposableHandler(KeyDownEvent, OnPresenterKeyDown, RoutingStrategies.Tunnel)
            .DisposeWith(_keyboardDisposables);

        _searchTextBox?.AddDisposableHandler(KeyDownEvent, OnSearchBoxKeyDown).DisposeWith(_keyboardDisposables);

        _profileListBox
            ?.AddDisposableHandler(KeyDownEvent, OnListBoxKeyDown, RoutingStrategies.Tunnel)
            .DisposeWith(_keyboardDisposables);

        _presetListBox
            ?.AddDisposableHandler(KeyDownEvent, OnListBoxKeyDown, RoutingStrategies.Tunnel)
            .DisposeWith(_keyboardDisposables);

        SyncTabButtons();
    }

    private void OnPresenterKeyDown(object? sender, KeyEventArgs e)
    {
        if (PickerListNavigation.IsSearchShortcut(e))
        {
            ShowSearchBox = true;
            e.Handled = true;
            _searchTextBox?.Focus();
            return;
        }

        if (PickerListNavigation.IsTabSwitch(e))
        {
            ShowPresets = !ShowPresets;
            e.Handled = true;
            FocusListBox();
        }
    }

    private void OnListBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not ListBox listBox)
            return;

        // Space checks the selected row when it can be checked, as a click on its check box does: the selection
        // stays and the picker stays open.
        if (
            e is { Key: Key.Space, KeyModifiers: KeyModifiers.None }
            && listBox.SelectedItem is PinnableLibraryItem { IsChecked: { } check }
        )
        {
            check.Value = !check.Value;
            e.Handled = true;
            return;
        }

        PickerListNavigation.MoveSelection(listBox, e);

        FocusListBox();
    }

    private void OnProfilesTabClick(object? sender, RoutedEventArgs e)
    {
        ShowPresets = false;
        SyncTabButtons();
        FocusListBox();
    }

    private void OnPresetsTabClick(object? sender, RoutedEventArgs e)
    {
        ShowPresets = true;
        SyncTabButtons();
        FocusListBox();
    }

    private void SyncTabButtons()
    {
        if (_profilesTabButton != null)
            _profilesTabButton.IsChecked = !ShowPresets;
        if (_presetsTabButton != null)
            _presetsTabButton.IsChecked = ShowPresets;
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                FocusListBox();
                e.Handled = true;
                break;
            case Key.Escape:
                ShowSearchBox = false;
                FocusListBox();
                e.Handled = true;
                break;
        }
    }

    public override void FocusInitialElement()
    {
        Dispatcher.UIThread.Post(FocusListBox, DispatcherPriority.Input);
    }

    private void FocusListBox()
    {
        PickerListNavigation.FocusList(GetCurrentListBox());
    }

    // Unlike FocusListBox, this does not select the first row when no row is selected. The list itself takes the focus,
    // not the selected row: a focused row handles Enter itself, so Enter would no longer confirm the picker.
    private void FocusListBoxWithoutSelecting()
    {
        GetCurrentListBox()?.Focus();
    }

    private ListBox? GetCurrentListBox() => ShowPresets ? _presetListBox : _profileListBox;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowSearchBoxProperty)
        {
            PseudoClasses.Set(SearchBoxPseudoClass, ShowSearchBox);
            if (ShowSearchBox)
            {
                _searchTextBox?.Focus();
            }
        }
        else if (change.Property == ShowPresetsProperty)
        {
            PseudoClasses.Set(ShowPresetsPseudoClass, ShowPresets);
            SyncTabButtons();
        }
    }

    private void OnItemButtonClick(object? sender, RoutedEventArgs e)
    {
        switch (e.Source)
        {
            case ToggleButton { Name: "PinButton", DataContext: PinnableLibraryItem item } pinButton:
                UpdatePinState(item, pinButton.IsChecked == true);
                FocusListBoxWithoutSelecting();
                break;
            case Button { Name: "MoreItemButton", DataContext: PinnableLibraryItem item } moreButton:
                MoreMenuRequested?.Invoke(item, moreButton);
                break;
        }
    }

    private void UpdatePinState(PinnableLibraryItem item, bool isPinned)
    {
        if (isPinned)
        {
            Pinned?.Invoke(item);
        }
        else
        {
            Unpinned?.Invoke(item);
        }
    }
}
