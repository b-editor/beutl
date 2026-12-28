using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;

namespace Beutl.Controls.PropertyEditors;

// The items of a picker from Start on that are listed under one heading. The pinned items have no section of their own.
internal sealed record PickerItemGroup(PickerSection? Section, string Title, int Start, int Count)
{
    public int End => Start + Count;
}

// Lays out the items of a picker in columns, each group under its heading, which stays in view while its items scroll by
// and opens a menu of the others, as in the library tab.
internal sealed partial class PickerItemsPanel : Panel
{
    private const double HeadingHeight = 28;
    // Below the items of a group.
    private const double GroupSpacing = 6;

    private readonly List<Button> _headings = [];
    // Where the headings are while nothing has scrolled out above them.
    private double[] _tops = [];
    private ScrollViewer? _scroll;

    static PickerItemsPanel()
    {
        AffectsMeasure<PickerItemsPanel>(ColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
    }

    public PickerItemsPanel()
    {
        AddHandler(RequestBringIntoViewEvent, OnRequestBringIntoView);
    }

    [GeneratedStyledProperty(DefaultValue = 1)]
    public partial int Columns { get; set; }

    [GeneratedStyledProperty]
    public partial double ColumnSpacing { get; set; }

    [GeneratedStyledProperty]
    public partial double RowSpacing { get; set; }

    // Null for a list without headings.
    [GeneratedStyledProperty]
    public partial IReadOnlyList<PickerItemGroup>? Groups { get; set; }

    // Runs change, which rebuilds the items, and keeps the groups in view where they are: a pin adds a row above them.
    public void KeepInPlace(Action change)
    {
        double scrolled = _scroll?.Offset.Y ?? 0;
        PickerSection? anchor = null;
        double before = 0;
        for (int i = 0; scrolled > 0 && anchor == null && i < _tops.Length; i++)
        {
            if (GetBottom(i, Bounds.Height) > scrolled)
                (anchor, before) = (Groups![i].Section, _tops[i]);
        }

        change();
        if (anchor == null || _scroll == null) return;

        _scroll.UpdateLayout();
        for (int i = 0; i < _tops.Length; i++)
        {
            if (Groups![i].Section == anchor)
                _scroll.Offset = _scroll.Offset.WithY(Math.Max(0, scrolled + _tops[i] - before));
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scroll = this.FindAncestorOfType<ScrollViewer>();
        _scroll?.ScrollChanged += OnScrollChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _scroll?.ScrollChanged -= OnScrollChanged;
        _scroll = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GroupsProperty)
            UpdateHeadings();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double itemWidth = GetItemWidth(availableSize.Width);
        double width = 0;
        foreach (Control child in Children)
        {
            child.Measure(new Size(itemWidth, double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
        }

        foreach (Button heading in _headings)
            heading.Measure(new Size(availableSize.Width, HeadingHeight));

        return new Size(
            double.IsInfinity(availableSize.Width) ? (width * Columns) + (ColumnSpacing * (Columns - 1)) : availableSize.Width,
            Place(itemWidth, null, null));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _tops = new double[_headings.Count];
        Place(
            GetItemWidth(finalSize.Width),
            (index, bounds) => Children[index].Arrange(bounds),
            (index, y) =>
            {
                _tops[index] = y;
                _headings[index].Arrange(new Rect(0, y, finalSize.Width, HeadingHeight));
            });
        StickHeadings(finalSize.Height);
        return finalSize;
    }

    private double GetItemWidth(double width) => Math.Max(0, (width - (ColumnSpacing * (Columns - 1))) / Columns);

    // Goes through the items and the headings from top to bottom, and returns the height that they take.
    private double Place(double itemWidth, Action<int, Rect>? placeItem, Action<int, double>? placeHeading)
    {
        if (_headings.Count == 0)
            return PlaceItems(0, Children.Count, 0);

        double y = 0;
        for (int i = 0; i < _headings.Count; i++)
        {
            placeHeading?.Invoke(i, y);
            PickerItemGroup group = Groups![i];
            y = PlaceItems(group.Start, Math.Min(group.End, Children.Count), y + HeadingHeight) + GroupSpacing;
        }

        return y;

        double PlaceItems(int start, int end, double top)
        {
            for (int row = start; row < end; row += Columns)
            {
                int rowEnd = Math.Min(row + Columns, end);
                double height = 0;
                for (int i = row; i < rowEnd; i++)
                    height = Math.Max(height, Children[i].DesiredSize.Height);

                for (int i = row; i < rowEnd; i++)
                    placeItem?.Invoke(i, new Rect((i - row) * (itemWidth + ColumnSpacing), top, itemWidth, height));

                top += height + (rowEnd < end ? RowSpacing : 0);
            }

            return top;
        }
    }

    // The headings come after the items among the visual children, which the items control counts from the start, and so are
    // drawn over them.
    private void UpdateHeadings()
    {
        IReadOnlyList<PickerItemGroup> groups = Groups ?? [];
        _tops = [];
        while (_headings.Count > groups.Count)
        {
            Button heading = _headings[^1];
            _headings.RemoveAt(_headings.Count - 1);
            VisualChildren.Remove(heading);
            LogicalChildren.Remove(heading);
        }

        while (_headings.Count < groups.Count)
        {
            var heading = new Button
            {
                // The search box keeps the focus.
                Focusable = false,
                [!ThemeProperty] = new DynamicResourceExtension("LibrarySectionButtonTheme"),
            };
            heading.Click += (_, _) => OpenMenu(_headings.IndexOf(heading));
            _headings.Add(heading);
            LogicalChildren.Add(heading);
            VisualChildren.Add(heading);
        }

        for (int i = 0; i < groups.Count; i++)
        {
            _headings[i].Content = groups[i].Title;
            ToolTip.SetTip(_headings[i], groups[i].Section?.Description);
        }

        InvalidateMeasure();
    }

    private double GetBottom(int group, double height) => group + 1 < _tops.Length ? _tops[group + 1] : height;

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => StickHeadings(Bounds.Height);

    // Moves the heading of the group at the top down by what has scrolled out of it. The items are cut off below the heading,
    // so that it needs no ground of its own.
    private void StickHeadings(double height)
    {
        // The list has no padding above the first heading.
        double scrolled = _scroll?.Offset.Y ?? 0;
        for (int i = 0; i < _tops.Length; i++)
        {
            double stuck = Math.Clamp(scrolled - _tops[i], 0, Math.Max(0, GetBottom(i, height) - _tops[i] - HeadingHeight));
            SetOffset(_headings[i], stuck);
            for (int item = Groups![i].Start; item < Math.Min(Groups[i].End, Children.Count); item++)
                CutOff(Children[item], stuck > 0 ? _tops[i] + stuck + HeadingHeight : 0);
        }

        if (_tops.Length == 0)
        {
            foreach (Control child in Children)
                CutOff(child, 0);
        }

        static void SetOffset(Button heading, double offset)
        {
            if ((heading.RenderTransform as TranslateTransform)?.Y == offset) return;
            heading.RenderTransform = offset > 0 ? new TranslateTransform(0, offset) : null;
        }

        static void CutOff(Control item, double y)
        {
            if (item.Bounds.Y < y)
                item.Clip = new RectangleGeometry(new Rect(0, y - item.Bounds.Y, item.Bounds.Width, item.Bounds.Height));
            else if (item.Clip != null)
                item.Clip = null;
        }
    }

    private void OpenMenu(int current)
    {
        IInputElement? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var menu = new FAMenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            ItemsSource = Groups!.Select((group, index) =>
            {
                var item = new FARadioMenuFlyoutItem { GroupName = "PickerGroups", Text = group.Title, IsChecked = index == current };
                item.Click += (_, _) => ScrollTo(index);
                return item;
            }).ToArray(),
        };
        menu.Closed += (_, _) => focused?.Focus();
        menu.ShowAt(_headings[current]);
    }

    private void ScrollTo(int index)
    {
        if (_scroll == null || index >= _tops.Length) return;

        double from = _scroll.Offset.Y;
        double to = Math.Min(_tops[index], Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
        UiMotion.Run(
            _scroll,
            UiMotion.CanMove(_scroll) ? UiMotion.Slow : TimeSpan.Zero,
            progress => _scroll?.Offset = _scroll.Offset.WithY(from + ((to - from) * progress)),
            () => _scroll?.Offset = _scroll.Offset.WithY(to));
    }

    // An item that the arrow keys go up to stops below the heading, not behind it.
    private void OnRequestBringIntoView(object? sender, RequestBringIntoViewEventArgs e)
    {
        if (_headings.Count > 0 && e.TargetObject is Control target && Children.Contains(target))
            e.TargetRect = new Rect(e.TargetRect.X, e.TargetRect.Y - HeadingHeight, e.TargetRect.Width, e.TargetRect.Height + HeadingHeight);
    }
}
