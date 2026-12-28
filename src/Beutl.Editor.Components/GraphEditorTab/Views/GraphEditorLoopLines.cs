using System.Reactive;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

// Draws in dashes how a loop goes on with each channel, from the element's start to its first keyframe and from the last one
// to the element's end.
internal sealed class GraphEditorLoopLines : Control
{
    public static readonly StyledProperty<Size> ViewportProperty =
        AvaloniaProperty.Register<GraphEditorLoopLines, Size>(nameof(Viewport));

    public static readonly StyledProperty<Vector> OffsetProperty =
        AvaloniaProperty.Register<GraphEditorLoopLines, Vector>(nameof(Offset));

    // Between two samples, in pixels.
    private const double Step = 2;

    private IDisposable? _subscription;

    static GraphEditorLoopLines()
    {
        AffectsRender<GraphEditorLoopLines>(ViewportProperty, OffsetProperty);
    }

    public GraphEditorLoopLines()
    {
        IsHitTestVisible = false;
    }

    public Size Viewport
    {
        get => GetValue(ViewportProperty);
        set => SetValue(ViewportProperty, value);
    }

    public Vector Offset
    {
        get => GetValue(OffsetProperty);
        set => SetValue(OffsetProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow();
    }

    // The property that is followed lives on with the project, and would keep this view.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _subscription?.Dispose();
        _subscription = null;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow();
    }

    private void Follow()
    {
        _subscription?.Dispose();
        _subscription = this.IsAttachedToVisualTree() && DataContext is GraphEditorViewModel { IsDisposed: false } model
            ? Observable.Merge(
                    model.ObserveLoop(),
                    model.Options.Select(_ => Unit.Default),
                    model.Baseline.Select(_ => Unit.Default),
                    model.ScaleY.Select(_ => Unit.Default),
                    model.SelectedView.Select(_ => Unit.Default),
                    model.ElementMargin.Select(_ => Unit.Default),
                    model.ElementWidth.Select(_ => Unit.Default))
                .Subscribe(_ => InvalidateVisual())
            : null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (DataContext is not GraphEditorViewModel { IsDisposed: false } model || model.FindLoopedTimes() is not { } times) return;

        float scale = model.Options.Value.Scale;
        double left = Offset.X;
        double right = left + Viewport.Width;
        if (model.Element is not null)
        {
            left = Math.Max(left, model.ElementMargin.Value.Left);
            right = Math.Min(right, model.ElementMargin.Value.Left + model.ElementWidth.Value);
        }

        double first = times[0].TimeToPixel(scale);
        double last = times[^1].TimeToPixel(scale);
        foreach (GraphEditorViewViewModel channel in model.Views)
        {
            var pen = new Pen(channel.Stroke.Value, 1.5, new DashStyle([3, 2.5], 0));
            using (context.PushOpacity(channel.IsSelected.Value ? 0.8 : 0.35))
            {
                Draw(channel, pen, left, Math.Min(first, right));
                Draw(channel, pen, Math.Max(last, left), right);
            }
        }

        void Draw(GraphEditorViewViewModel channel, Pen pen, double from, double to)
        {
            if (to <= from) return;

            var geometry = new StreamGeometry();
            using (StreamGeometryContext path = geometry.Open())
            {
                path.BeginFigure(PointAt(channel, from), isFilled: false);
                // On a grid that does not move with the view, so that the line stays as it is while it scrolls.
                for (double x = (Math.Floor(from / Step) + 1) * Step; x < to; x += Step)
                    path.LineTo(PointAt(channel, x));
                path.LineTo(PointAt(channel, to));
                path.EndFigure(isClosed: false);
            }

            context.DrawGeometry(null, pen, geometry);
        }

        Point PointAt(GraphEditorViewViewModel channel, double x)
            => new(x, model.Baseline.Value - (model.ReadLoop(channel, x.PixelToTime(scale)) * model.ScaleY.Value));
    }
}
