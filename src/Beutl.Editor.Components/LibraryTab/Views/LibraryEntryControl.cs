using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.LibraryTab.Views;

// An entry of the library: a tile, a row, or a cell of the easings' table, as its theme says. It plays its picture under
// the pointer, is dragged to where it goes, and is added by its button, a double click or Enter. Its other button pins it. A menu
// does both, for the keyboard too.
[TemplatePart("PART_AddButton", typeof(Button))]
[TemplatePart("PART_PinButton", typeof(Button))]
[PseudoClasses(":pinned")]
internal sealed partial class LibraryEntryControl : TemplatedControl
{
    private const double DragThreshold = 5;

    private Button? _addButton;
    private Button? _pinButton;
    private PointerPressedEventArgs? _pressed;
    private IDisposable? _pinSubscription;
    private LibraryTabViewModel? _offeredIn;

    static LibraryEntryControl()
    {
        FocusableProperty.OverrideDefaultValue<LibraryEntryControl>(true);
    }

    public LibraryEntryControl()
    {
        ContextRequested += OnContextRequested;
    }

    // Set by the theme, under the pointer and while the keyboard is on the entry.
    [GeneratedStyledProperty]
    public partial bool IsPlaying { get; set; }

    private LibraryEntryViewModel? Entry => DataContext as LibraryEntryViewModel;

    private LibraryTabViewModel? Library => this.FindAncestorOfType<LibraryTabView>()?.DataContext as LibraryTabViewModel;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _addButton?.Click -= OnAddClick;
        _pinButton?.Click -= OnPinClick;
        _addButton = e.NameScope.Find<Button>("PART_AddButton");
        _pinButton = e.NameScope.Find<Button>("PART_PinButton");
        _addButton?.Click += OnAddClick;
        _pinButton?.Click += OnPinClick;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AutomationProperties.SetName(this, Entry?.DisplayName);
        if (VisualRoot != null)
            FollowPin();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FollowPin();
    }

    // The entry stays while the tab is open, and would keep a control that is gone.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _pinSubscription?.Dispose();
        _pinSubscription = null;
        Offer(null);
    }

    private void FollowPin()
    {
        _pinSubscription?.Dispose();
        _pinSubscription = Entry?.IsPinned.Subscribe(isPinned => PseudoClasses.Set(":pinned", isPinned));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsPlayingProperty) return;

        if (IsPlaying) UpdateButtons();
        Offer(IsPlaying ? Library : null);
    }

    // An easing shows in the graph editor where it would go, until the pointer and the focus are gone.
    private void Offer(LibraryTabViewModel? library)
    {
        if (Entry is not { Kind: LibraryKind.Easings } entry) return;

        (library ?? _offeredIn)?.OfferEasing(entry, library is not null);
        _offeredIn = library;
    }

    // The selection decides what the button does, so it is asked for when the button shows.
    private void UpdateButtons()
    {
        if (Entry is not { } entry || Library is not { } library) return;

        if (_addButton is { } add)
        {
            LibraryAddTarget target = library.FindAddTarget(entry);
            add.IsEnabled = target.CanAdd;
            ToolTip.SetTip(add, target.Text);
            AutomationProperties.SetName(add, target.Text);
        }

        if (_pinButton is { } pin)
        {
            string text = entry.IsPinned.Value ? Strings.NewToolTab_Unpin : Strings.NewToolTab_Pin;
            ToolTip.SetTip(pin, text);
            AutomationProperties.SetName(pin, text);
        }
    }

    // The menu key asks without a pointer, so its menu opens at the entry.
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Entry is not { } entry || Library is not { } library) return;

        e.Handled = true;
        var menu = new FAMenuFlyout();
        if (library.FindAddTarget(entry) is { CanAdd: true } target)
        {
            var add = new FAMenuFlyoutItem { Text = target.Text, IconSource = new FluentIconSource { Icon = Icon.Add } };
            // Once the menu has closed, the buttons show again, and the one that adds can say why it could not.
            add.Click += (_, _) => Dispatcher.UIThread.Post(async () => await AddAsync());
            menu.Items.Add(add);
        }

        // A picker can change the pin while the menu is open, which then does what it shows.
        bool wasPinned = entry.IsPinned.Value;
        var pinned = new FAToggleMenuFlyoutItem { Text = Strings.NewToolTab_Pinned, IsChecked = wasPinned };
        pinned.Click += (_, _) =>
        {
            library.SetPinned(entry, !wasPinned);
            UpdateButtons();
        };
        menu.Items.Add(pinned);

        // A menu that closes gives the focus back without the ring of the keyboard.
        if (Classes.Contains(":focus-visible"))
            menu.Closed += (_, _) => PseudoClasses.Set(":focus-visible", IsFocused);
        menu.ShowAt(this, showAtPointer: e.TryGetPosition(this, out _));
    }

    private async void OnAddClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await AddAsync();
    }

    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Entry is not { } entry) return;

        Library?.SetPinned(entry, !entry.IsPinned.Value);
        UpdateButtons();
    }

    private async Task AddAsync()
    {
        if (Entry is not { } entry || Library is not { } library) return;

        // A double click where nothing can be added says why, as the button does.
        if (!await library.AddAsync(entry) && _addButton is { IsEffectivelyVisible: true } add)
        {
            UpdateButtons();
            ToolTip.SetIsOpen(add, true);
        }
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || !ReferenceEquals(e.Source, this)) return;

        e.Handled = true;
        await AddAsync();
    }

    // Avalonia opens a menu with Shift+F10 on Windows only, and a Mac keyboard has no menu key.
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Handled || e.Key != Key.F10 || e.KeyModifiers != KeyModifiers.Shift || !ReferenceEquals(e.Source, this)) return;

        e.Handled = true;
        RaiseEvent(new ContextRequestedEventArgs());
    }

    protected override async void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || IsOnButton(e.Source)) return;

        if (e.ClickCount == 2)
        {
            _pressed = null;
            e.Handled = true;
            await AddAsync();
            return;
        }

        _pressed = e;
    }

    protected override async void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pressed is not { } pressed) return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _pressed = null;
            return;
        }

        Point moved = e.GetPosition(this) - pressed.GetPosition(this);
        if (Math.Abs(moved.X) <= DragThreshold && Math.Abs(moved.Y) <= DragThreshold) return;

        _pressed = null;
        if (Entry?.CreateDragData() is { } data)
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Copy | DragDropEffects.Link);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _pressed = null;
    }

    private bool IsOnButton(object? source)
        => source is Visual visual && visual.FindAncestorOfType<Button>(includeSelf: true) is { } button && this.IsVisualAncestorOf(button);
}
