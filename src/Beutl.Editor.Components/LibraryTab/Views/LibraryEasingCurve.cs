using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Animation.Easings;

namespace Beutl.Editor.Components.LibraryTab.Views;

// The curve of an easing from its start at the lower dashed line to its end at the upper one, with room for a curve that
// goes beyond them. While it plays, a dot moves along it as the easing does.
internal sealed partial class LibraryEasingCurve : Control
{
    private const int Steps = 60;
    private const double DotSize = 8;

    // One run and the pause after it.
    private static readonly TimeSpan s_run = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan s_loop = TimeSpan.FromSeconds(1.7);

    private readonly double[] _values = new double[Steps + 1];
    private double _least;
    private double _most;
    private TimeSpan? _start;
    private double _progress;
    private bool _isRunning;

    static LibraryEasingCurve()
    {
        AffectsRender<LibraryEasingCurve>(EasingProperty, StrokeProperty, GuideStrokeProperty, DotFillProperty, IsPlayingProperty);
    }

    [GeneratedStyledProperty]
    public partial Easing? Easing { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsPlaying { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? Stroke { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? GuideStroke { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? DotFill { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EasingProperty)
        {
            (_least, _most) = (0, 1);
            for (int i = 0; i <= Steps; i++)
            {
                _values[i] = Easing?.Ease(i / (float)Steps) ?? 0;
                _least = Math.Min(_least, _values[i]);
                _most = Math.Max(_most, _values[i]);
            }
        }
        else if (change.Property == IsPlayingProperty)
        {
            Play();
        }
    }

    private void Play()
    {
        _start = null;
        _progress = 0;
        if (IsPlaying && !_isRunning && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            _isRunning = true;
            topLevel.RequestAnimationFrame(OnFrame);
        }
    }

    private void OnFrame(TimeSpan now)
    {
        if (!IsPlaying || TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            _isRunning = false;
            return;
        }

        _start ??= now;
        TimeSpan elapsed = TimeSpan.FromTicks((now - _start.Value).Ticks % s_loop.Ticks);
        _progress = Math.Clamp(elapsed / s_run, 0, 1);
        InvalidateVisual();
        topLevel.RequestAnimationFrame(OnFrame);
    }

    public override void Render(DrawingContext context)
    {
        if (Easing == null || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var guide = new Pen(GuideStroke, 1, new DashStyle([2, 3], 0));
        foreach (double value in (ReadOnlySpan<double>)[0, 1])
        {
            double y = Math.Round(YOf(value)) + 0.5;
            context.DrawLine(guide, new Point(0, y), new Point(Bounds.Width, y));
        }

        // In one stroke, so that a color that is not opaque does not add up where two lines meet.
        var curve = new StreamGeometry();
        using (StreamGeometryContext path = curve.Open())
        {
            path.BeginFigure(PointAt(0), isFilled: false);
            for (int i = 1; i <= Steps; i++)
                path.LineTo(PointAt(i));
            path.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new Pen(Stroke, 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), curve);
        if (IsPlaying)
            context.DrawEllipse(DotFill, null, PointAt(_progress * Steps), DotSize / 2, DotSize / 2);
    }

    private Point PointAt(double step)
    {
        int from = Math.Clamp((int)step, 0, Steps - 1);
        double value = _values[from] + ((_values[from + 1] - _values[from]) * (step - from));
        return new Point(Bounds.Width * (0.1 + (0.8 * step / Steps)), YOf(value));
    }

    private double YOf(double value) => Bounds.Height * (0.84 - ((value - _least) / (_most - _least) * 0.68));
}
