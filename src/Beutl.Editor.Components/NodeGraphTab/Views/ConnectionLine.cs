using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.NodeGraph;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public sealed partial class ConnectionLine : Line, ICustomHitTest
{
    private const double HitStrokeThickness = 10;
    private static readonly IPen s_hitTestPen = new ImmutablePen(Brushes.Transparent, HitStrokeThickness);
    private static readonly IPen s_defaultHitTestPen = new ImmutablePen(Brushes.Transparent, 3);
    private IDisposable? _strokeBinding;

    static ConnectionLine()
    {
        StrokeThicknessProperty.OverrideDefaultValue<ConnectionLine>(3);
    }

    [GeneratedStyledProperty]
    public partial InputPortViewModel? InputPort { get; set; }

    [GeneratedStyledProperty]
    public partial OutputPortViewModel? OutputPort { get; set; }

    [GeneratedStyledProperty]
    public partial ConnectionViewModel? ConnectionViewModel { get; set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _strokeBinding = this.GetResourceObservable("TextControlForeground")
            .CombineLatest(
                this.GetResourceObservable("SystemFillColorSuccessBrush"),
                this.GetResourceObservable("SystemFillColorCautionBrush"),
                this.GetResourceObservable("SystemFillColorCriticalBrush"),
                this.GetObservable(ConnectionViewModelProperty)
                    .Select(o =>
                        o?.Status as IObservable<ConnectionStatus>
                        ?? Observable.ReturnThenNever(ConnectionStatus.Disconnected)
                    )
                    .Switch()
            )
            .ObserveOnUIDispatcher()
            .Subscribe(x =>
            {
                if (ConnectionViewModel?.HasFallback == true)
                {
                    Stroke = x.Third as IBrush;
                    return;
                }

                switch (x.Fifth)
                {
                    case ConnectionStatus.Disconnected:
                        Stroke = x.First as IBrush;
                        break;
                    case ConnectionStatus.Connected:
                    case ConnectionStatus.Success:
                        Stroke = x.Second as IBrush;
                        break;
                    case ConnectionStatus.Convert:
                        Stroke = x.Third as IBrush;
                        break;
                    case ConnectionStatus.Error:
                        Stroke = x.Fourth as IBrush;
                        break;
                }
            });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _strokeBinding?.Dispose();
    }

    public void SetNodePort(NodePortViewModel port)
    {
        if (port is InputPortViewModel input && InputPort == null)
        {
            InputPort = input;
        }
        else if (port is OutputPortViewModel output && OutputPort == null)
        {
            OutputPort = output;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size size = base.MeasureOverride(availableSize);
        if (DefiningGeometry is null)
            return size;

        // Pad bounds so horizontal/vertical strokes and the interactive hit band never sit on the exclusive edge of Bounds.
        double padding = Math.Ceiling(Math.Max(StrokeThickness, HitStrokeThickness) / 2);
        return new Size(size.Width + padding, size.Height + padding);
    }

    public bool HitTest(Point point)
    {
        if (RenderedGeometry is not { } geometry)
            return false;

        if (ContextFlyout is not null)
            return geometry.StrokeContains(s_hitTestPen, point);

        IPen pen = StrokeThickness == 3 ? s_defaultHitTestPen : new ImmutablePen(Brushes.Transparent, StrokeThickness);
        return geometry.StrokeContains(pen, point);
    }

    protected override Geometry CreateDefiningGeometry()
    {
        var geometry = new StreamGeometry();

        using StreamGeometryContext context = geometry.Open();

        context.BeginFigure(StartPoint, false);

        double delta = Math.Clamp(Math.Abs(EndPoint.X - StartPoint.X) / 2, 10, 50);

        context.CubicBezierTo(StartPoint.WithX(StartPoint.X - delta), EndPoint.WithX(EndPoint.X + delta), EndPoint);

        context.EndFigure(false);

        return geometry;
    }
}
