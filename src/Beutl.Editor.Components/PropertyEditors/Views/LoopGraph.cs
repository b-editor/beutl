using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Beutl.Animation;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Draws how a value moves between its keyframes, over a faint band, and in dashes what a loop makes of it before and after
// them. A press or a drag takes the playhead along.
internal sealed class LoopGraph : Control
{
    public static readonly StyledProperty<LoopCurve?> CurveProperty =
        AvaloniaProperty.Register<LoopGraph, LoopCurve?>(nameof(Curve));

    public static readonly StyledProperty<double?> PlayheadProperty =
        AvaloniaProperty.Register<LoopGraph, double?>(nameof(Playhead));

    public static readonly StyledProperty<IBrush?> BackgroundProperty = Border.BackgroundProperty.AddOwner<LoopGraph>();

    public static readonly StyledProperty<IBrush?> BandBrushProperty =
        AvaloniaProperty.Register<LoopGraph, IBrush?>(nameof(BandBrush));

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<LoopGraph, IBrush?>(nameof(LineBrush));

    public static readonly StyledProperty<IBrush?> PlayheadBrushProperty =
        AvaloniaProperty.Register<LoopGraph, IBrush?>(nameof(PlayheadBrush));

    private const double VerticalRoom = 14;
    private const double KeySize = 5;
    private const double RepeatSize = 3.5;

    static LoopGraph()
    {
        AffectsRender<LoopGraph>(
            CurveProperty, PlayheadProperty, BackgroundProperty, BandBrushProperty, LineBrushProperty, PlayheadBrushProperty);
    }

    public LoopCurve? Curve
    {
        get => GetValue(CurveProperty);
        set => SetValue(CurveProperty, value);
    }

    public double? Playhead
    {
        get => GetValue(PlayheadProperty);
        set => SetValue(PlayheadProperty, value);
    }

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public IBrush? BandBrush
    {
        get => GetValue(BandBrushProperty);
        set => SetValue(BandBrushProperty, value);
    }

    // For a value that is one number. Those of several have the colors of the graph editor.
    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? PlayheadBrush
    {
        get => GetValue(PlayheadBrushProperty);
        set => SetValue(PlayheadBrushProperty, value);
    }

    // Where on the curve the pointer asks the playhead to go, from 0 to 1.
    public event EventHandler<double>? SeekRequested;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Pointer.Capture(this);
        RequestSeek(e);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (ReferenceEquals(e.Pointer.Captured, this)) RequestSeek(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (ReferenceEquals(e.Pointer.Captured, this)) e.Pointer.Capture(null);
    }

    private void RequestSeek(PointerEventArgs e)
    {
        if (Bounds.Width > 0)
            SeekRequested?.Invoke(this, Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        Size size = Bounds.Size;
        // The whole of it takes the pointer.
        context.FillRectangle(Background ?? Brushes.Transparent, new Rect(size));
        if (Curve is not { } curve) return;

        if (BandBrush is { } band)
            context.FillRectangle(band, new Rect(curve.First * size.Width, 0, (curve.Last - curve.First) * size.Width, size.Height));

        double[] values = [.. curve.Lines.SelectMany(line => line.Values).Where(double.IsFinite)];
        (double low, double high) = values.Length > 0 ? (values.Min(), values.Max()) : (0, 0);
        double Y(double value) => high > low
            ? VerticalRoom + ((high - value) / (high - low) * (size.Height - (2 * VerticalRoom)))
            : size.Height / 2;

        double x = (Playhead ?? -1) * size.Width;
        bool showsPlayhead = Playhead is >= 0 and <= 1;
        if (showsPlayhead && PlayheadBrush is { } playhead)
            context.DrawLine(new Pen(playhead, 1.2), new Point(x, 0), new Point(x, size.Height));

        foreach (LoopCurveLine line in curve.Lines)
        {
            IBrush? brush = line.Color is { } color ? new SolidColorBrush(color) : LineBrush;
            if (brush is null) continue;

            var loop = new Pen(brush, 1.4, new DashStyle([3, 2.2], 0));
            using (context.PushOpacity(0.8))
            {
                DrawLine(context, loop, line.Values, 0, curve.First, size.Width, Y);
                DrawLine(context, loop, line.Values, curve.Last, 1, size.Width, Y);
            }

            DrawLine(context, new Pen(brush, 2.2, lineJoin: PenLineJoin.Round), line.Values, curve.First, curve.Last, size.Width, Y);
            DrawKeys(context, curve, line.Values, curve.Repeats, RepeatSize, Background, new Pen(brush, 1), size.Width, Y);
            DrawKeys(context, curve, line.Values, curve.Keys, KeySize, brush, null, size.Width, Y);
            if (showsPlayhead && Sample(line.Values, x / size.Width) is var now && double.IsFinite(now))
                context.DrawEllipse(PlayheadBrush, new Pen(Brushes.White, 1), new Point(x, Y(now)), 3.6, 3.6);
        }
    }

    private static void DrawLine(
        DrawingContext context, IPen pen, double[] values, double from, double to, double width, Func<double, double> y)
    {
        if (to <= from) return;

        var geometry = new StreamGeometry();
        using (StreamGeometryContext path = geometry.Open())
        {
            path.BeginFigure(new Point(from * width, y(Sample(values, from))), isFilled: false);
            int last = values.Length - 1;
            for (int i = (int)Math.Floor(from * last) + 1; i < to * last; i++)
                path.LineTo(new Point(i / (double)last * width, y(values[i])));
            path.LineTo(new Point(to * width, y(Sample(values, to))));
            path.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, pen, geometry);
    }

    // Leaves out those that would touch the one before.
    private static void DrawKeys(
        DrawingContext context, LoopCurve curve, double[] values, IReadOnlyList<double> positions, double size, IBrush? fill,
        IPen? pen, double width, Func<double, double> y)
    {
        double before = double.NegativeInfinity;
        foreach (double position in positions)
        {
            double x = position * width;
            double at = SampleKey(curve, values, position);
            if (position is < 0 or > 1 || x - before < size * 2 || !double.IsFinite(at)) continue;

            before = x;
            var center = new Point(x, y(at));
            var geometry = new StreamGeometry();
            using (StreamGeometryContext path = geometry.Open())
            {
                path.BeginFigure(center + new Point(0, -size), isFilled: true);
                path.LineTo(center + new Point(size, 0));
                path.LineTo(center + new Point(0, size));
                path.LineTo(center + new Point(-size, 0));
                path.EndFigure(isClosed: true);
            }

            context.DrawGeometry(fill, pen, geometry);
        }
    }

    // A loop that starts over jumps at the time that two of its stretches share. The keyframe drawn there is the one of the
    // stretch that is nearer to the keyframes themselves.
    private static double SampleKey(LoopCurve curve, double[] values, double position)
    {
        const double sameTime = 1e-6;
        double index = position * (values.Length - 1);
        double inner = position > curve.Last + sameTime ? Math.Ceiling(index - sameTime) - 1
            : position < curve.First - sameTime ? Math.Floor(index + sameTime) + 1
            : Math.Round(index);
        double nearest = Sample(values, position);
        double beside = values[(int)Math.Clamp(inner, 0, values.Length - 1)];
        return Math.Abs(beside - nearest) > (values.Max() - values.Min()) / 5 ? beside : nearest;
    }

    // A position between two samples is next to a jump of the value more often than on a slope that the eye could measure.
    private static double Sample(double[] values, double position)
        => values[Math.Clamp((int)Math.Round(position * (values.Length - 1)), 0, values.Length - 1)];
}

// The kinds of loops as pictures: a movement that slows down, and what each of them does with it.
internal sealed class LoopKindIcon : Control
{
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<LoopKindIcon, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<LoopMode?> ModeProperty =
        AvaloniaProperty.Register<LoopKindIcon, LoopMode?>(nameof(Mode));

    static LoopKindIcon()
    {
        AffectsRender<LoopKindIcon>(StrokeProperty, ModeProperty);
    }

    // Null for none.
    public LoopMode? Mode
    {
        get => GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Stroke is not { } stroke) return;

        const int samples = 90;
        const int cycles = 3;
        double most = Mode is LoopMode.Offset or LoopMode.Continue ? cycles : 1;
        const double room = 2;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext path = geometry.Open())
        {
            for (int i = 0; i <= samples; i++)
            {
                double value = ValueAt(i / (double)samples * cycles, cycles) / most;
                var point = new Point(
                    room + (i / (double)samples * (Bounds.Width - (2 * room))),
                    Bounds.Height - room - (value * (Bounds.Height - (2 * room))));
                if (i == 0) path.BeginFigure(point, isFilled: false);
                else path.LineTo(point);
            }

            path.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new Pen(stroke, 1.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }

    private double ValueAt(double time, int cycles)
    {
        int cycle = Math.Min(cycles - 1, (int)time);
        double passed = time - cycle;
        return Mode switch
        {
            null => EaseOut(Math.Min(time, 1)),
            LoopMode.Cycle => EaseOut(passed),
            LoopMode.PingPong => EaseOut(cycle % 2 == 0 ? passed : 1 - passed),
            LoopMode.Offset => cycle + EaseOut(passed),
            // A movement that slows down would stop here, which tells nothing apart from none.
            _ => time,
        };
    }

    private static double EaseOut(double progress) => 1 - Math.Pow(1 - progress, 3);
}
