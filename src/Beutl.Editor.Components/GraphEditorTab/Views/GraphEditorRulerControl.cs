using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

// What stands at the round values of the graph editor, drawn with a theme brush: the scale has their ticks and texts,
// and the background has the lines across the graph.
public abstract partial class GraphEditorRulerControl : Control
{
    public static readonly DirectProperty<GraphEditorRulerControl, double> ScaleProperty
        = AvaloniaProperty.RegisterDirect<GraphEditorRulerControl, double>(
            nameof(Scale),
            o => o.Scale, (o, v) => o.Scale = v,
            1d);

    public static readonly DirectProperty<GraphEditorRulerControl, double> BaselineProperty
        = AvaloniaProperty.RegisterDirect<GraphEditorRulerControl, double>(
            nameof(Baseline),
            o => o.Baseline, (o, v) => o.Baseline = v);

    private readonly string _brushResourceKey;
    private double _scale = 1;
    private double _baseline;
    private IDisposable? _disposable;

    static GraphEditorRulerControl()
    {
        AffectsRender<GraphEditorRulerControl>(ScaleProperty, BaselineProperty, OffsetProperty);
    }

    protected GraphEditorRulerControl(string brushResourceKey)
    {
        _brushResourceKey = brushResourceKey;
        Pen = new Pen()
        {
            Brush = Brush
        };
    }

    public double Scale
    {
        get => _scale;
        set => SetAndRaise(ScaleProperty, ref _scale, value);
    }

    public double Baseline
    {
        get => _baseline;
        set => SetAndRaise(BaselineProperty, ref _baseline, value);
    }

    [GeneratedDirectProperty]
    public partial Vector Offset { get; set; }

    protected IBrush Brush { get; private set; } = Brushes.White;

    protected Pen Pen { get; }

    // The ticks at the present zoom, which the scale and the grid share.
    private protected ValueRulerTicks Ticks => ValueRulerTicks.Create(_scale);

    // On whole pixels of the view that begins at top, so that all ticks and lines look alike.
    private protected static double SnapToPixel(double y, double top) => Math.Floor(y - top) + top + 0.5;

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        _disposable = this.GetResourceObservable(_brushResourceKey).Subscribe(b =>
        {
            if (b is IBrush brush)
            {
                Brush = brush;
                Pen.Brush = brush;
                InvalidateVisual();
            }
        });
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        _disposable?.Dispose();
    }
}
