using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.LibraryTab.Views.LibraryViews;

// A category of the library with its heading, which stays in view while its entries scroll by. Easings are a table.
internal sealed class LibrarySectionView : Panel
{
    private const double HeadingHeight = 28;
    private const double RowWidth = 168;
    // The names of the easings are long and differ at their ends, so they are not cut off for a second column.
    private const double EasingRowWidth = 256;

    // What is above the heading, such as the easings that have no place in the table.
    private Control? _lead;
    private Control? _heading;
    private Control? _body;
    private (double Offset, Size Size) _stuck;

    public LibrarySectionView()
    {
        // The rows of the easings, whose heading is apart from them.
        Grid.SetIsSharedSizeScope(this, true);
    }

    // Asked for by the heading, to go to another section.
    public event Action<LibrarySectionView, Control>? JumpRequested;

    public LibrarySection? Section => DataContext as LibrarySection;

    // Whether the headings open a menu of the sections.
    public bool CanJump { get; init; }

    public bool ShowTiles
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Build();
        }
    }

    // Moves the heading down by what has scrolled out of the section above it. The entries are cut off below the heading, so
    // that it needs no ground of its own.
    public void Stick(double scrolled)
    {
        if (_heading == null || _body == null) return;

        double top = _heading.Bounds.Y;
        double stuck = Math.Clamp(scrolled - top, 0, Math.Max(0, Bounds.Height - top - HeadingHeight));
        if ((stuck, Bounds.Size) == _stuck) return;

        _stuck = (stuck, Bounds.Size);
        _heading.RenderTransform = stuck > 0 ? new TranslateTransform(0, stuck) : null;
        _body.Clip = stuck > 0 ? new RectangleGeometry(new Rect(-8, stuck, Bounds.Width + 16, _body.Bounds.Height)) : null;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Build();
    }

    private void Build()
    {
        Children.Clear();
        (_lead, _heading, _body, _stuck) = (null, null, null, default);
        if (Section is not { } section) return;

        if (section.Title != null)
            _heading = CreateHeading(section, section.Title);

        if (section.IsEasings && ShowTiles)
        {
            var table = new LibraryEasingTable(section.Items, CreateEntries);
            // Under the heading of a search the names of the columns scroll with the table.
            if (_heading == null)
            {
                _lead = table.Lead;
                _heading = table.ColumnNames;
                _body = table.Rows;
            }
            else
            {
                _body = Stack(table.Lead, table.ColumnNames, table.Rows);
            }
        }
        else
        {
            _body = CreateEntries(section.Items);
        }

        if (_heading == null)
            _body.Margin = new Thickness(0, 8, 0, 0);

        foreach (Control? child in (ReadOnlySpan<Control?>)[_lead, _body, _heading])
        {
            if (child != null)
                Children.Add(child);
        }
    }

    private static StackPanel Stack(params ReadOnlySpan<Control?> children)
    {
        var stack = new StackPanel();
        foreach (Control? child in children)
        {
            if (child != null)
                stack.Children.Add(child);
        }

        return stack;
    }

    private Control CreateEntries(IReadOnlyList<LibraryEntryViewModel> entries)
        => new ItemsRepeater
        {
            Margin = new Thickness(0, 0, 0, 6),
            ItemsSource = entries,
            Layout = ShowTiles
                ? new HorizontalGridLayout { MinItemWidth = 100, ColumnSpacing = 8, RowSpacing = 10 }
                : new HorizontalGridLayout { MinItemWidth = Section!.IsEasings ? EasingRowWidth : RowWidth, ColumnSpacing = 8 },
            ItemTemplate = new FuncDataTemplate<LibraryEntryViewModel>(
                (_, _) => new LibraryEntryControl { Classes = { ShowTiles ? "tile" : "row" } }, supportsRecycling: true),
        };

    private Control CreateHeading(LibrarySection section, string title)
    {
        var text = new TextBlock
        {
            Text = title,
            FontSize = 12,
            LineHeight = 16,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (!CanJump)
        {
            var plain = new Border { Height = HeadingHeight, Child = text, Classes = { "librarySectionTitle" } };
            ToolTip.SetTip(plain, section.Description);
            return plain;
        }

        var button = new Button
        {
            // Its text starts where the entries do.
            Margin = new Thickness(-5, 0, 0, 0),
            Padding = new Thickness(5, 0),
            Height = 22,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "librarySectionTitle" },
            Content = new DockPanel
            {
                HorizontalSpacing = 4,
                Children =
                {
                    new FluentIcon { Icon = Icon.ChevronDown, FontSize = 12, [DockPanel.DockProperty] = Dock.Right },
                    text,
                },
            },
        };
        ToolTip.SetTip(button, section.Description);
        button.Click += (_, _) => JumpRequested?.Invoke(this, button);
        return new Panel { Height = HeadingHeight, Children = { button } };
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = 0, width = 0;
        foreach (Control child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            height += child.DesiredSize.Height;
            width = Math.Max(width, child.DesiredSize.Width);
        }

        return new Size(double.IsInfinity(availableSize.Width) ? width : availableSize.Width, height);
    }

    // The heading is drawn over the entries, so it comes after them among the children.
    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (Control? child in (ReadOnlySpan<Control?>)[_lead, _heading, _body])
        {
            if (child == null) continue;
            child.Arrange(new Rect(0, y, finalSize.Width, child.DesiredSize.Height));
            y += child.DesiredSize.Height;
        }

        return finalSize;
    }
}
