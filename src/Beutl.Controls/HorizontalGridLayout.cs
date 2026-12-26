// Adapted from PanelExtension (MIT).
// https://github.com/yuto-trd/PanelExtension/blob/cb809602b4cbae93c00b0527dd6ede2d21a4c514/PanelExtension.Avalonia/HorizontalGridLayout.cs
// Copyright (c) 2022 Yuto Terada. See the PanelExtension entry in THIRD_PARTY_NOTICES.md.

using Avalonia;
using Avalonia.Layout;

namespace Beutl.Controls;

/// <summary>Wraps items into rows and stretches their widths to fill the available space.</summary>
/// <remarks>
/// Needs a finite width to fill: disable horizontal scrolling on a containing ScrollViewer.
/// With an infinite width it falls back to one column of <see cref="MinItemWidth"/>.
/// </remarks>
public partial class HorizontalGridLayout : NonVirtualizingLayout
{
    [GeneratedStyledProperty]
    public partial double ColumnSpacing { get; set; }

    [GeneratedStyledProperty]
    public partial double RowSpacing { get; set; }

    [GeneratedStyledProperty]
    public partial double MinItemWidth { get; set; }

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        // A Carousel measures its first page with an infinite width before its ScrollViewer switches to logical scrolling,
        // and measures again with a finite one. Lay the items out in one column of MinItemWidth until then.
        var infinite = double.IsInfinity(availableSize.Width);

        var columns = infinite ? 1 : (int)Math.Floor(availableSize.Width / MinItemWidth);
        columns = Math.Max(columns, 1);

        var spacingWidth = (columns - 1) * ColumnSpacing;

        var itemWidth = infinite ? MinItemWidth : (availableSize.Width - spacingWidth) / columns;

        foreach (var item in context.Children)
        {
            item.Measure(new Size(itemWidth, double.PositiveInfinity));
        }

        var curColumn = 0;
        var curMaxBottom = 0d;
        var prevMaxBottom = 0d;

        foreach (var item in context.Children)
        {
            var last = curColumn == columns - 1;

            var margin = item.Margin;
            var left = curColumn * itemWidth + curColumn * ColumnSpacing;
            var top = prevMaxBottom + margin.Top;

            var rect = new Rect(left, top, itemWidth, item.DesiredSize.Height + margin.Bottom);
            item.Arrange(rect);

            curMaxBottom = Math.Max(item.Bounds.Bottom, curMaxBottom);

            curColumn++;
            if (last)
            {
                curColumn = 0;

                prevMaxBottom = curMaxBottom + RowSpacing;
            }
        }

        return new Size(infinite ? itemWidth : availableSize.Width, curMaxBottom);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (
            change.Property == MinItemWidthProperty
            || change.Property == ColumnSpacingProperty
            || change.Property == RowSpacingProperty
        )
        {
            InvalidateMeasure();
        }
    }
}
