using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// The files of the project or of a folder, in groups one below the other, and the selection of them.
internal sealed class FilePage : UserControl
{
    // The pictures that are kept of files that have scrolled out of view.
    private const int KeptPictures = 300;

    private readonly ScrollViewer _scroll;
    private readonly StackPanel _groups = new() { Margin = new Thickness(8, 0, 8, 4) };
    private readonly HashSet<FileSystemItemViewModel> _realized = [];
    private readonly Queue<FileSystemItemViewModel> _left = new();
    private CompositeDisposable? _subscriptions;
    private FileBrowserTabViewModel? _browser;
    // Where a range that Shift selects begins.
    private FileSystemItemViewModel? _anchor;
    // Pressed while it was selected with others, which stay selected for a drag and not for a click.
    private FileSystemItemViewModel? _pressedInSelection;
    private bool _selectionQueued;

    public FilePage()
    {
        Content = _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _groups,
        };
        // So that a click beside the files clears the selection.
        Background = Avalonia.Media.Brushes.Transparent;
        _scroll.ScrollChanged += (_, _) => StickHeadings();
        _groups.LayoutUpdated += (_, _) => StickHeadings();
        // Tab goes to the files as a whole, and the arrows go from one to the next.
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
    }

    private IEnumerable<FileGroupView> Views => _groups.Children.OfType<FileGroupView>();

    private IReadOnlyList<FileSystemItemViewModel> Items => [.. Views.SelectMany(view => view.Group?.Items ?? [])];

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unfollow();
        // The next view of these files does not know which pictures this one has kept.
        while (_left.TryDequeue(out FileSystemItemViewModel? item))
        {
            if (!_realized.Contains(item))
                item.HideDetails();
        }
    }

    private void Follow()
    {
        Unfollow();
        if (!this.IsAttachedToVisualTree() || DataContext is not FileBrowserTabViewModel browser) return;

        _browser = browser;
        _subscriptions = [];
        browser.SelectedItems.CollectionChanged += OnSelectionChanged;
        browser.Groups.CombineLatest(browser.IsWide, (groups, _) => groups).Subscribe(ShowGroups).DisposeWith(_subscriptions);
        // Another folder starts at its top.
        browser.RootPath.Skip(1).Select(_ => 0)
            .Merge(browser.Page.Skip(1).Select(_ => 0))
            .Merge(browser.SelectedKind.Skip(1).Select(_ => 0))
            .Merge(browser.SearchText.Skip(1).Select(_ => 0))
            .Subscribe(_ => _scroll.ScrollToHome())
            .DisposeWith(_subscriptions);
        UpdateSelection();
    }

    private void Unfollow()
    {
        _browser?.SelectedItems.CollectionChanged -= OnSelectionChanged;
        _browser = null;
        _subscriptions?.Dispose();
        _subscriptions = null;
    }

    private void ShowGroups(IReadOnlyList<FileGroup> groups)
    {
        while (_groups.Children.Count > groups.Count)
            _groups.Children.RemoveAt(_groups.Children.Count - 1);
        for (int i = 0; i < groups.Count; i++)
        {
            if (i == _groups.Children.Count)
                _groups.Children.Add(CreateView(groups[i]));
            else if (_groups.Children[i] is FileGroupView shown && (shown.IsRows, shown.HasColumns) != (groups[i].IsRows, groups[i].HasColumns))
                _groups.Children[i] = CreateView(groups[i]);
            ((FileGroupView)_groups.Children[i]).Show(groups[i], _browser!.IsWide.Value);
        }
    }

    private FileGroupView CreateView(FileGroup group)
    {
        var view = new FileGroupView(group.IsRows, group.HasColumns);
        view.JumpRequested += OnJumpRequested;
        view.Entries.ElementPrepared += (_, e) => OnPrepared(e.Element);
        view.Entries.ElementClearing += (_, e) => OnClearing(e.Element);
        return view;
    }

    private void OnPrepared(Control element)
    {
        if (element.DataContext is FileSystemItemViewModel item)
            _realized.Add(item);
    }

    // Thousands of pictures would take up the memory of the frames, so only the last ones stay.
    private void OnClearing(Control element)
    {
        if (element.DataContext is not FileSystemItemViewModel item) return;

        _realized.Remove(item);
        _left.Enqueue(item);
        while (_left.Count > KeptPictures)
        {
            FileSystemItemViewModel oldest = _left.Dequeue();
            if (!_realized.Contains(oldest))
                oldest.HideDetails();
        }
    }

    // All that is selected or left out at a time is shown once, as a folder of single frames can have tens of thousands.
    private void OnSelectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_selectionQueued) return;

        _selectionQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _selectionQueued = false;
                UpdateSelection();
            },
            DispatcherPriority.Render);
    }

    private void UpdateSelection()
    {
        if (_browser is not { } browser) return;

        var selected = browser.SelectedItems.ToHashSet();
        foreach (FileEntryControl entry in _groups.GetVisualDescendants().OfType<FileEntryControl>())
            entry.IsSelected = entry.Item is { } item && selected.Contains(item);
    }

    internal static FileEntryControl? FindEntry(object? source)
        => (source as Visual)?.FindAncestorOfType<FileEntryControl>(includeSelf: true);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _pressedInSelection = null;
        PointerPointProperties button = e.GetCurrentPoint(this).Properties;
        if (e.Handled || _browser is not { } browser || !button.IsLeftButtonPressed && !button.IsRightButtonPressed) return;

        if (FindEntry(e.Source)?.Item is not { } item)
        {
            if (e.KeyModifiers == KeyModifiers.None)
                browser.SelectedItems.Clear();
            return;
        }

        if (button.IsRightButtonPressed)
        {
            // The menu is for what is selected when it opens on it, and for the file below the pointer otherwise.
            if (!browser.SelectedItems.Contains(item))
                Select(item);
        }
        else if (IsToggle(e.KeyModifiers))
        {
            Toggle(item);
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            SelectTo(item);
        }
        else if (browser.SelectedItems.Count > 1 && browser.SelectedItems.Contains(item))
        {
            _pressedInSelection = item;
        }
        else
        {
            Select(item);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        // A drag ends without a release here.
        if (_pressedInSelection is { } item && ReferenceEquals(FindEntry(e.Source)?.Item, item))
            Select(item);
        _pressedInSelection = null;
    }

    private static bool IsToggle(KeyModifiers modifiers)
        => modifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);

    private void Select(FileSystemItemViewModel item)
    {
        _anchor = item;
        SetSelection([item]);
    }

    private void Toggle(FileSystemItemViewModel item)
    {
        _anchor = item;
        if (!_browser!.SelectedItems.Remove(item))
            _browser.SelectedItems.Add(item);
    }

    private void SelectTo(FileSystemItemViewModel item)
    {
        List<FileSystemItemViewModel> items = [.. Items];
        int from = _anchor is { } anchor ? items.IndexOf(anchor) : -1;
        int to = items.IndexOf(item);
        if (from < 0)
            Select(item);
        else
            SetSelection(items.GetRange(Math.Min(from, to), Math.Abs(from - to) + 1));
    }

    internal void SelectAll() => SetSelection(Items);

    private void SetSelection(IReadOnlyList<FileSystemItemViewModel> items)
    {
        if (_browser is not { } browser || browser.SelectedItems.SequenceEqual(items)) return;

        browser.SelectedItems.Clear();
        foreach (FileSystemItemViewModel item in items)
            browser.SelectedItems.Add(item);
    }

    // The arrows select what they go to, as in the file managers of the systems.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool selects = e.KeyModifiers == KeyModifiers.Shift;
        if (e.Handled || e.KeyModifiers != KeyModifiers.None && !selects) return;

        switch (e.Key)
        {
            case Key.Left: Move(NavigationDirection.Left); break;
            case Key.Right: Move(NavigationDirection.Right); break;
            case Key.Up: Move(NavigationDirection.Up); break;
            case Key.Down: Move(NavigationDirection.Down); break;
            case Key.Home: _scroll.ScrollToHome(); break;
            case Key.End: _scroll.ScrollToEnd(); break;
            default: return;
        }

        e.Handled = true;

        void Move(NavigationDirection direction)
        {
            IFocusManager? focus = TopLevel.GetTopLevel(this)?.FocusManager;
            focus?.TryMoveFocus(direction, new FindNextElementOptions { SearchRoot = this });
            if (FindEntry(focus?.GetFocusedElement())?.Item is not { } item) return;

            if (selects)
                SelectTo(item);
            else
                Select(item);
        }
    }

    private void StickHeadings()
    {
        foreach (FileGroupView view in Views)
            view.Stick(_scroll.Offset.Y - view.Bounds.Y);
    }

    private void OnJumpRequested(FileGroupView current, Control heading)
    {
        var menu = new FAMenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            ItemsSource = Views.Select(view =>
            {
                var item = new FARadioMenuFlyoutItem
                {
                    GroupName = "FileGroups",
                    Text = view.Group?.Title,
                    IsChecked = ReferenceEquals(view, current),
                };
                item.Click += (_, _) => ScrollTo(view);
                return item;
            }).ToArray(),
        };
        menu.ShowAt(heading);
    }

    private void ScrollTo(FileGroupView view)
    {
        double from = _scroll.Offset.Y;
        double to = Math.Min(view.Bounds.Y, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
        UiMotion.Run(
            _scroll,
            UiMotion.CanMove(_scroll) ? UiMotion.Slow : TimeSpan.Zero,
            progress => _scroll.Offset = _scroll.Offset.WithY(from + ((to - from) * progress)),
            () => _scroll.Offset = _scroll.Offset.WithY(to));
    }
}
