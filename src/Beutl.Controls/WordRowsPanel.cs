using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls;

// The words of a switch beside each other, which share the rest of the width, or in two rows where a language has no room for
// that. The words of a column are as wide as the longest of them.
internal sealed class WordRowsPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        Control[] words = Shown();
        foreach (Control word in words)
            word.Measure(Size.Infinity);

        double[] columns = FindColumns(words, availableSize.Width);
        double width = columns.Sum();
        if (width > availableSize.Width)
        {
            width = availableSize.Width;
            foreach (Control word in words)
                word.Measure(new Size(width / columns.Length, double.PositiveInfinity));
        }

        double height = words.Select(word => word.DesiredSize.Height).DefaultIfEmpty().Max();
        return new Size(width, height * CountRows(words, columns));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Control[] words = Shown();
        if (words.Length == 0) return finalSize;

        double[] columns = FindColumns(words, finalSize.Width);
        double rest = (finalSize.Width - columns.Sum()) / columns.Length;
        columns = [.. columns.Select(width => rest >= 0 ? width + rest : finalSize.Width / columns.Length)];
        double height = finalSize.Height / CountRows(words, columns);
        for (int i = 0; i < words.Length; i++)
        {
            int column = i % columns.Length;
            words[i].Arrange(new Rect(columns[..column].Sum(), i / columns.Length * height, columns[column], height));
        }

        return finalSize;
    }

    private static double[] FindColumns(Control[] words, double available)
    {
        double[] widths = [.. words.Select(word => word.DesiredSize.Width)];
        if (widths.Length <= 2 || widths.Sum() <= available) return widths;

        int count = (widths.Length + 1) / 2;
        return [.. Enumerable.Range(0, count).Select(column => Math.Max(widths[column], widths.ElementAtOrDefault(column + count)))];
    }

    private static int CountRows(Control[] words, double[] columns) => words.Length > columns.Length ? 2 : 1;

    private Control[] Shown() => [.. Children.Where(child => child.IsVisible)];
}
