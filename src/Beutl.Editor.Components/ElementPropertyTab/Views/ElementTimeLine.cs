using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

// A thin line from the start of an element to its end that shows when its values move: a diamond for each keyframe, a bar
// from the first to the last, and the playhead. A click on a diamond or a drag along the line moves the playhead.
internal sealed partial class ElementTimeLine : Control
{
    private const double TrackHeight = 3;
    private const double KeyRadius = 4.5;
    // How far from a diamond a press still goes to it.
    private const double KeyReach = 5;

    private bool _isScrubbing;
    // The diamonds of Times and of PointedTimes, kept because each move of the playhead draws them again.
    private StreamGeometry[]? _keys;
    private StreamGeometry[]? _pointedKeys;

    static ElementTimeLine()
    {
        AffectsRender<ElementTimeLine>(
            TimesProperty, PointedTimesProperty, LengthProperty, PositionProperty, TrackBrushProperty, MovementBrushProperty,
            RestBrushProperty, PlayheadBrushProperty, IsPointerOverProperty);
        FocusableProperty.OverrideDefaultValue<ElementTimeLine>(true);
    }

    [GeneratedStyledProperty]
    public partial IReadOnlyList<MediaTime>? Times { get; set; }

    // The keyframes of one field, which then are the ones in color.
    [GeneratedStyledProperty]
    public partial IReadOnlyList<MediaTime>? PointedTimes { get; set; }

    [GeneratedStyledProperty]
    public partial MediaTime Length { get; set; }

    [GeneratedStyledProperty]
    public partial MediaTime? Position { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? TrackBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? MovementBrush { get; set; }

    // The keyframes of the other fields while one is pointed at.
    [GeneratedStyledProperty]
    public partial IBrush? RestBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? PlayheadBrush { get; set; }

    // The time, counted from the element's start, that the user moves the playhead to.
    public event EventHandler<MediaTime>? SeekRequested;

    public override void Render(DrawingContext context)
    {
        // The whole height takes the pointer.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        double middle = Bounds.Height / 2;
        bool isWide = IsPointerOver || _isScrubbing;
        double height = isWide ? TrackHeight + 2 : TrackHeight;
        FillBar(TrackBrush, 0, Bounds.Width);

        IReadOnlyList<MediaTime> times = Times ?? [];
        IReadOnlyList<MediaTime> colored = PointedTimes ?? times;
        if (colored.Count > 1)
            FillBar(MovementBrush, ToX(colored[0]), ToX(colored[^1]));

        StreamGeometry[] keys = _keys ??= CreateKeys(times);
        if (PointedTimes is { } pointed)
        {
            DrawKeys(context, RestBrush, keys);
            keys = _pointedKeys ??= CreateKeys(pointed);
        }

        DrawKeys(context, MovementBrush, keys);

        if (Position is { } position && position >= MediaTime.Zero && position <= Length)
        {
            double x = Math.Clamp(ToX(position), 1, Bounds.Width - 1);
            context.FillRectangle(PlayheadBrush ?? Brushes.Red, new Rect(x - 1, 0, 2, Bounds.Height), 1);
        }

        void FillBar(IBrush? brush, double from, double to)
        {
            if (brush is not null && to > from)
                context.FillRectangle(brush, new Rect(from, middle - height / 2, to - from, height), (float)(height / 2));
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TimesProperty || change.Property == PointedTimesProperty
            || change.Property == LengthProperty || change.Property == BoundsProperty)
        {
            _keys = _pointedKeys = null;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        double x = e.GetPosition(this).X;
        e.Pointer.Capture(this);
        _isScrubbing = true;
        SeekRequested?.Invoke(this, FindKey(x) ?? ToTime(x));
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isScrubbing) return;

        SeekRequested?.Invoke(this, ToTime(e.GetPosition(this).X));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndScrub();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndScrub();
    }

    // The arrows go from keyframe to keyframe.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Position is not { } position || Times is not { } times) return;

        MediaTime? next = e.Key switch
        {
            Key.Left => times.Cast<MediaTime?>().LastOrDefault(time => time < position),
            Key.Right => times.Cast<MediaTime?>().FirstOrDefault(time => time > position),
            _ => null,
        };
        if (next is { } found)
        {
            SeekRequested?.Invoke(this, found);
            e.Handled = true;
        }
    }

    private static void DrawKeys(DrawingContext context, IBrush? brush, StreamGeometry[] keys)
    {
        if (brush is null) return;

        foreach (StreamGeometry key in keys)
            context.DrawGeometry(brush, null, key);
    }

    private StreamGeometry[] CreateKeys(IReadOnlyList<MediaTime> times)
    {
        double middle = Bounds.Height / 2;
        return [.. times.Select(time => CreateKey(ToX(time), middle))];
    }

    private static StreamGeometry CreateKey(double x, double y)
    {
        var diamond = new StreamGeometry();
        using (StreamGeometryContext figure = diamond.Open())
        {
            figure.BeginFigure(new Point(x, y - KeyRadius), true);
            figure.LineTo(new Point(x + KeyRadius, y));
            figure.LineTo(new Point(x, y + KeyRadius));
            figure.LineTo(new Point(x - KeyRadius, y));
            figure.EndFigure(true);
        }

        return diamond;
    }

    private void EndScrub()
    {
        if (!_isScrubbing) return;
        _isScrubbing = false;
        InvalidateVisual();
    }

    private double ToX(MediaTime time)
        => Length > MediaTime.Zero ? Math.Clamp(time.ToSeconds() / Length.ToSeconds(), 0, 1) * Bounds.Width : 0;

    private MediaTime ToTime(double x)
        => Bounds.Width > 0
            ? MediaTime.FromSeconds(Math.Clamp(x / Bounds.Width, 0, 1) * Length.ToSeconds())
            : MediaTime.Zero;

    private MediaTime? FindKey(double x)
        => (Times ?? []).Cast<MediaTime?>()
            .Where(time => Math.Abs(ToX(time!.Value) - x) <= KeyReach)
            .MinBy(time => Math.Abs(ToX(time!.Value) - x));
}
