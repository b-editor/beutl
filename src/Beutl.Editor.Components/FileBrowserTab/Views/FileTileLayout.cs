using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// Lays files out as tiles that fill the width, or as rows, and makes controls only for those in view: a folder can hold
// thousands. All of them have the same size, so it is known where each is.
internal sealed class FileTileLayout(bool isRows) : VirtualizingLayout
{
    private const double RowHeight = 30;
    private const double ColumnSpacing = 8;
    private const double RowSpacing = 10;
    // The name below the picture, with its margin.
    private const double NameHeight = 20;

    // The controls of the last measure, which the repeater leaves to the layout when it gets other items.
    private readonly HashSet<Control> _realized = [];

    // The least width of a tile, as in the library.
    public double MinTileWidth
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateMeasure();
        }
    } = 100;

    // The least width of a row where there are as many beside each other as fit, or null for one below the other.
    public double? MinRowWidth { get; init; }

    // The items of a file browser are not changed but replaced, so none of the controls shows what it did.
    protected override void OnItemsChangedCore(VirtualizingLayoutContext context, object? source, NotifyCollectionChangedEventArgs args)
    {
        foreach (Control element in _realized)
            context.RecycleElement(element);
        _realized.Clear();
        base.OnItemsChangedCore(context, source, args);
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        (int columns, Size item) = GetSizes(availableSize.Width);
        _realized.Clear();
        foreach (int index in FindVisible(context, columns, item.Height))
        {
            var element = (Control)context.GetOrCreateElementAt(index);
            element.Measure(item);
            _realized.Add(element);
        }

        int rows = (context.ItemCount + columns - 1) / columns;
        double height = rows == 0 ? 0 : (rows * GetStep(item.Height)) - (isRows ? 0 : RowSpacing);
        return new Size(double.IsInfinity(availableSize.Width) ? item.Width : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        (int columns, Size item) = GetSizes(finalSize.Width);
        foreach (int index in FindVisible(context, columns, item.Height))
        {
            context.GetOrCreateElementAt(index).Arrange(new Rect(
                new Point(index % columns * (item.Width + ColumnSpacing), index / columns * GetStep(item.Height)), item));
        }

        return finalSize;
    }

    private (int Columns, Size Item) GetSizes(double width)
    {
        if (double.IsInfinity(width))
            return (1, new Size(MinTileWidth, isRows ? RowHeight : GetTileHeight(MinTileWidth)));
        if (isRows && MinRowWidth == null)
            return (1, new Size(width, RowHeight));

        int columns = Math.Max(1, (int)(width / (MinRowWidth ?? MinTileWidth)));
        double itemWidth = Math.Max(0, (width - ((columns - 1) * ColumnSpacing)) / columns);
        return (columns, new Size(itemWidth, isRows ? RowHeight : GetTileHeight(itemWidth)));
    }

    private static double GetTileHeight(double width) => Math.Round(width * 9 / 16) + NameHeight;

    private double GetStep(double height) => height + (isRows ? 0 : RowSpacing);

    private IEnumerable<int> FindVisible(VirtualizingLayoutContext context, int columns, double height)
    {
        Rect view = context.RealizationRect;
        double step = GetStep(height);
        int first = (int)Math.Max(0, Math.Floor(view.Top / step)) * columns;
        int end = double.IsInfinity(view.Bottom)
            ? context.ItemCount
            : (int)Math.Clamp(Math.Ceiling(view.Bottom / step) * columns, 0, context.ItemCount);
        for (int index = first; index < end; index++)
            yield return index;
    }
}
