using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineBackground : TemplatedControl
{
    private IDisposable? _rows;

    static TimelineBackground()
    {
        AffectsRender<TimelineBackground>(ItemHeightProperty, BorderBrushProperty);
    }

    [GeneratedStyledProperty(DefaultValue = 25)]
    public partial double ItemHeight { get; set; }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _rows?.Dispose();
        _rows = (DataContext as TimelineTabViewModel)?.LayerHeightChanged.Subscribe(_ => InvalidateVisual());
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double width = Bounds.Width;
        double height = Bounds.Height;
        var pen = new Pen()
        {
            Brush = BorderBrush,
            Thickness = 0.2,
        };
        double next = 0;
        foreach (double y in (DataContext as TimelineTabViewModel)?.GetRowLines() ?? [])
        {
            if (y >= height) return;
            context.DrawLine(pen, new Point(0, y), new Point(width, y));
            next = y + ItemHeight;
        }

        // Below the last row, where rows are added once they are used.
        for (double y = next; y < height; y += ItemHeight)
        {
            context.DrawLine(pen, new Point(0, y), new Point(width, y));
        }
    }
}
