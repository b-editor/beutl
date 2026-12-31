using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.LibraryTab.Views.LibraryViews;

// The sections of a tab of the library, or the results of a search, one below the other.
internal sealed class LibraryPage : UserControl
{
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _sectionsPanel = new() { Margin = new Thickness(8, 0, 8, 2) };
    private readonly CoreList<LibrarySection> _sections;
    private readonly bool _canJump;
    private readonly LibraryTabViewModel _library;
    private readonly Func<bool> _showsPreview;
    private IDisposable? _preview;
    private IDisposable? _tiles;
    private bool _isSyncQueued;

    // showsPreview says whether the entries are shown on the preview's frame, which it then keeps drawing.
    public LibraryPage(LibraryTabViewModel library, CoreList<LibrarySection> sections, bool canJump, Func<bool> showsPreview)
    {
        _library = library;
        _sections = sections;
        _canJump = canJump;
        _showsPreview = showsPreview;
        Content = _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _sectionsPanel,
        };
        _scroll.ScrollChanged += (_, _) => StickHeadings();
        // Tab goes to the entries as a whole, and the arrows go from one to the next.
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        _sectionsPanel.LayoutUpdated += (_, _) => StickHeadings();
        SyncSections();
    }

    private IEnumerable<LibrarySectionView> Views => _sectionsPanel.Children.OfType<LibrarySectionView>();

    public void ScrollToStart() => _scroll.ScrollToHome();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncSections();
        _sections.CollectionChanged += OnSectionsChanged;
        _tiles = _library.ShowTiles.Subscribe(showTiles =>
        {
            foreach (LibrarySectionView view in Views)
                view.ShowTiles = showTiles;
        });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _sections.CollectionChanged -= OnSectionsChanged;
        _tiles?.Dispose();
        _tiles = null;
        HoldPreview(false);
    }

    private void HoldPreview(bool hold)
    {
        if (hold)
        {
            _preview ??= _library.AcquirePreview();
        }
        else
        {
            _preview?.Dispose();
            _preview = null;
        }
    }

    // The carousel around the page would take these keys for its pages.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.KeyModifiers != KeyModifiers.None) return;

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
            => TopLevel.GetTopLevel(this)?.FocusManager?.TryMoveFocus(direction, new FindNextElementOptions { SearchRoot = this });
    }

    private void OnSectionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Several changes follow one another when the library or the pins change.
        if (_isSyncQueued) return;

        _isSyncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isSyncQueued = false;
            if (VisualRoot != null)
                SyncSections();
        }, DispatcherPriority.Loaded);
    }

    // The views of the sections that stay are kept, and what is in view stays where it is when a section comes or goes above
    // it, as the pinned one does.
    private void SyncSections()
    {
        LibrarySectionView? anchor = Views.FirstOrDefault(view => _sections.Contains(view.Section!) && view.Bounds.Bottom > _scroll.Offset.Y);
        double before = anchor?.Bounds.Y ?? 0;
        (LibrarySection Section, LibraryEntryViewModel Entry)? focused = FindFocused();

        for (int i = _sectionsPanel.Children.Count - 1; i >= 0; i--)
        {
            if (!_sections.Contains(((LibrarySectionView)_sectionsPanel.Children[i]).Section!))
                _sectionsPanel.Children.RemoveAt(i);
        }

        for (int i = 0; i < _sections.Count; i++)
        {
            LibrarySection section = _sections[i];
            if (i < _sectionsPanel.Children.Count && ReferenceEquals(_sectionsPanel.Children[i].DataContext, section))
                continue;

            LibrarySectionView? existing = Views.FirstOrDefault(view => ReferenceEquals(view.Section, section));
            if (existing != null)
                _sectionsPanel.Children.Move(_sectionsPanel.Children.IndexOf(existing), i);
            else
                _sectionsPanel.Children.Insert(i, CreateView(section));
        }

        if (VisualRoot != null)
            HoldPreview(_showsPreview());

        if (anchor != null && _scroll.Offset.Y > 0)
        {
            _scroll.UpdateLayout();
            _scroll.Offset = _scroll.Offset.WithY(Math.Max(0, _scroll.Offset.Y + anchor.Bounds.Y - before));
        }

        if (focused is { } lost && !_sections.Contains(lost.Section))
            FocusNearest(lost.Section, lost.Entry);
    }

    // The entry that the keyboard is on. One that was clicked has the focus too, but going after it would scroll away from what
    // is under the pointer.
    private (LibrarySection Section, LibraryEntryViewModel Entry)? FindFocused()
        => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is LibraryEntryControl { DataContext: LibraryEntryViewModel entry } control
           && control.Classes.Contains(":focus-visible")
           && Views.FirstOrDefault(view => view.IsVisualAncestorOf(control))?.Section is { } section
            ? (section, entry)
            : null;

    // The pinned section is built again with each pin. The keyboard stays with the entry it was on there, goes to the next
    // one when that is unpinned, and to its category when it was the last.
    private void FocusNearest(LibrarySection section, LibraryEntryViewModel entry)
    {
        LibrarySectionView? view = Views.FirstOrDefault(view => view.Section!.IsPinned == section.IsPinned && view.Section.Key == section.Key);
        if (view is { Section.Items: { } items } && !items.Contains(entry))
            entry = section.Items.SkipWhile(item => item != entry).FirstOrDefault(items.Contains) ?? items[^1];
        view ??= Views.FirstOrDefault(view => view.Section!.Items.Contains(entry));

        _scroll.UpdateLayout();
        view?.GetVisualDescendants().OfType<LibraryEntryControl>().FirstOrDefault(next => ReferenceEquals(next.DataContext, entry))
            ?.Focus(NavigationMethod.Directional);
    }

    private LibrarySectionView CreateView(LibrarySection section)
    {
        var view = new LibrarySectionView { CanJump = _canJump, ShowTiles = _library.ShowTiles.Value };
        view.JumpRequested += OnJumpRequested;
        view.DataContext = section;
        return view;
    }

    private void StickHeadings()
    {
        foreach (LibrarySectionView view in Views)
            view.Stick(_scroll.Offset.Y - view.Bounds.Y);
    }

    private void OnJumpRequested(LibrarySectionView current, Control heading)
    {
        var menu = new FAMenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            ItemsSource = Views.Select(view =>
            {
                var item = new FARadioMenuFlyoutItem
                {
                    GroupName = "LibrarySections",
                    Text = view.Section?.Title,
                    IsChecked = ReferenceEquals(view, current),
                };
                item.Click += (_, _) => ScrollTo(view);
                return item;
            }).ToArray(),
        };
        menu.ShowAt(heading);
    }

    private void ScrollTo(LibrarySectionView view)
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
