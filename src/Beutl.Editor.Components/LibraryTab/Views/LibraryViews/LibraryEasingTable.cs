using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.LibraryTab.ViewModels;

namespace Beutl.Editor.Components.LibraryTab.Views.LibraryViews;

// The easings by what they are called: a row for each family, such as Sine, and a column for each way it is used. The ones
// without a family come first and those of extensions last. A search leaves out the rows in which it finds nothing.
internal sealed class LibraryEasingTable
{
    private const double CompactWidth = 300;

    public LibraryEasingTable(IReadOnlyList<LibraryEntryViewModel> entries, Func<IReadOnlyList<LibraryEntryViewModel>, Control> createEntries)
    {
        LibraryEntryViewModel? Find(Type type)
            => entries.FirstOrDefault(entry => entry.Type == type && entry.Item.LibraryItemId == null);

        LibraryEntryViewModel[] basic = [.. EasingFamilies.Basic.Select(Find).OfType<LibraryEntryViewModel>()];
        var families = EasingFamilies.Families.Select(family => (LibraryEntryViewModel?[])[Find(family.In), Find(family.Out), Find(family.InOut)])
            .Where(row => row.Any(entry => entry != null))
            .ToArray();
        LibraryEntryViewModel[] others = [.. entries.Except(basic).Except(families.SelectMany(row => row).OfType<LibraryEntryViewModel>())];

        if (basic.Length > 0)
            Lead = CreateBasic(basic);

        var rows = new StackPanel { Spacing = 6 };
        foreach (LibraryEntryViewModel?[] row in families)
            rows.Children.Add(CreateRow(row));

        if (others.Length > 0)
            rows.Children.Add(createEntries(others));

        if (families.Length > 0)
            ColumnNames = CreateColumnNames();

        rows.Margin = new Thickness(0, 0, 0, 6);
        Rows = rows;
    }

    public Control? Lead { get; }

    public Control? ColumnNames { get; }

    public Control Rows { get; }

    // Four in a row at any width.
    private static Control CreateBasic(LibraryEntryViewModel[] entries)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 8, Margin = new Thickness(0, 8, 0, 6) };
        for (int i = 0; i < entries.Length; i++)
            grid.Children.Add(CreateEntry(entries[i], "tile", i));
        return grid;
    }

    private static Control CreateRow(LibraryEntryViewModel?[] entries)
    {
        TextBlock family = CreateText(EasingFamilies.GetFamily(entries.OfType<LibraryEntryViewModel>().First().DisplayName), 0);
        family.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid grid = CreateColumns(family);
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i] is { } entry)
                grid.Children.Add(CreateEntry(entry, "cell", i + 1));
        }

        return grid;
    }

    // One line in most languages, or two.
    private static Control CreateColumnNames()
    {
        Grid grid = CreateColumns(null);
        grid.Height = 28;
        foreach ((int column, string text) in (ReadOnlySpan<(int, string)>)
                 [(1, Strings.Library_EaseIn), (2, Strings.Library_EaseOut), (3, Strings.Library_EaseInOut)])
        {
            TextBlock name = CreateText(text, column);
            name.Classes.Add("librarySectionTitle");
            name.LineHeight = 14;
            name.MaxLines = 2;
            name.TextAlignment = TextAlignment.Center;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.TextWrapping = TextWrapping.Wrap;
            grid.Children.Add(name);
        }

        return grid;
    }

    // The first column is as wide as the longest name of a family, which has a limit in a narrow pane. The section is the
    // scope in which the rows share that width.
    private static Grid CreateColumns(TextBlock? family)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,*,*"), ColumnSpacing = 8 };
        grid.ColumnDefinitions[0].SharedSizeGroup = "Family";
        if (family != null)
            grid.Children.Add(family);
        grid.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < CompactWidth;
            grid.ColumnSpacing = compact ? 6 : 8;
            family?.MinWidth = compact ? 38 : 46;
            family?.MaxWidth = Math.Max(46, e.NewSize.Width * 0.28);
        };
        return grid;
    }

    private static TextBlock CreateText(string text, int column)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 12,
            LineHeight = 16,
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = column,
        };
        ToolTip.SetTip(block, text);
        return block;
    }

    private static LibraryEntryControl CreateEntry(LibraryEntryViewModel entry, string style, int column)
        => new() { DataContext = entry, Classes = { style }, [Grid.ColumnProperty] = column };
}
