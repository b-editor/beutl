using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Xaml.Interactivity;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// The files below one heading. The heading stays in view while they scroll by, as in the library.
internal sealed class FileGroupView : Panel
{
    private const double HeadingHeight = 28;
    private const double WideTileWidth = 125;
    private const double TileWidth = 100;
    private const double RowWidth = 220;

    private readonly FileTileLayout _layout;
    private readonly TextBlock _title = new()
    {
        FontSize = 12,
        LineHeight = 16,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly Panel _heading;
    private (double Offset, Size Size) _stuck;

    // The controls of tiles and of rows are different ones, so a view has only one kind of them.
    public FileGroupView(bool isRows, bool hasColumns)
    {
        IsRows = isRows;
        HasColumns = hasColumns;
        _layout = new FileTileLayout(isRows) { MinRowWidth = hasColumns ? RowWidth : null };
        // Its text starts where the entries do.
        var button = new Button
        {
            Margin = new Thickness(-5, 0, 0, 0),
            Padding = new Thickness(5, 0),
            Height = 22,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "fileGroupTitle" },
            Content = new DockPanel
            {
                HorizontalSpacing = 4,
                Children =
                {
                    new FluentIcon { Icon = Icon.ChevronDown, FontSize = 12, [DockPanel.DockProperty] = Dock.Right },
                    _title,
                },
            },
        };
        button.Click += (_, _) => JumpRequested?.Invoke(this, button);
        _heading = new Panel { Height = HeadingHeight, Children = { button } };
        Entries = new ItemsRepeater
        {
            Layout = _layout,
            ItemTemplate = new FuncDataTemplate<FileSystemItemViewModel>(
                (_, _) => CreateEntry(isRows, hasColumns), supportsRecycling: true),
        };
        // The heading is drawn over the entries, so it comes after them.
        Children.Add(Entries);
        Children.Add(_heading);
    }

    // Asked for by the heading, to go to another group.
    public event Action<FileGroupView, Control>? JumpRequested;

    public bool IsRows { get; }

    public bool HasColumns { get; }

    public ItemsRepeater Entries { get; }

    public FileGroup? Group { get; private set; }

    public void Show(FileGroup group, bool isWide)
    {
        _layout.MinTileWidth = isWide ? WideTileWidth : TileWidth;
        if (Group is { } shown && shown.HasSameItems(group)) return;

        Group = group;
        _title.Text = group.Title;
        _heading.IsVisible = group.Title != null;
        Entries.Margin = new Thickness(0, group.Title != null ? 0 : 4, 0, IsRows ? 4 : 6);
        Entries.ItemsSource = group.Items;
        _stuck = default;
        _heading.RenderTransform = null;
        Entries.Clip = null;
        InvalidateMeasure();
    }

    private static FileEntryControl CreateEntry(bool isRow, bool isInColumns)
    {
        var entry = new FileEntryControl { Classes = { isRow ? "row" : "tile" } };
        entry.Classes.Set("column", isInColumns);
        Interaction.GetBehaviors(entry).Add(new FileItemDragBehavior());
        return entry;
    }

    // Moves the heading down by what has scrolled out of the group above it. The entries are cut off below the heading, so
    // that it needs no ground of its own.
    public void Stick(double scrolled)
    {
        if (!_heading.IsVisible) return;

        double stuck = Math.Clamp(scrolled, 0, Math.Max(0, Bounds.Height - HeadingHeight));
        if ((stuck, Bounds.Size) == _stuck) return;

        _stuck = (stuck, Bounds.Size);
        _heading.RenderTransform = stuck > 0 ? new TranslateTransform(0, stuck) : null;
        Entries.Clip = stuck > 0 ? new RectangleGeometry(new Rect(-8, stuck, Bounds.Width + 16, Entries.Bounds.Height)) : null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _heading.Measure(availableSize);
        Entries.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return new Size(
            double.IsInfinity(availableSize.Width) ? Entries.DesiredSize.Width : availableSize.Width,
            _heading.DesiredSize.Height + Entries.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double heading = _heading.DesiredSize.Height;
        _heading.Arrange(new Rect(0, 0, finalSize.Width, heading));
        Entries.Arrange(new Rect(0, heading, finalSize.Width, Entries.DesiredSize.Height));
        return finalSize;
    }
}
