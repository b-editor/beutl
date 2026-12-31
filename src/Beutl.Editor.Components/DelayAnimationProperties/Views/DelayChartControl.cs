using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Beutl.Editor.Components.DelayAnimationProperties.ViewModels;

namespace Beutl.Editor.Components.DelayAnimationProperties.Views;

// A bar for each part from when it starts to move until it rests, one below the other, with the playhead over them. A drag
// to the side changes the delay so that the bar that was pressed follows the pointer.
internal sealed class DelayChartControl : Control
{
    public static readonly StyledProperty<DelayChart?> ChartProperty =
        AvaloniaProperty.Register<DelayChartControl, DelayChart?>(nameof(Chart));

    // In seconds, on the clock of DelayChart.First.
    public static readonly StyledProperty<double> TimeProperty =
        AvaloniaProperty.Register<DelayChartControl, double>(nameof(Time));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<DelayChartControl, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<IBrush?> BarBrushProperty =
        AvaloniaProperty.Register<DelayChartControl, IBrush?>(nameof(BarBrush));

    public static readonly StyledProperty<IBrush?> NameBrushProperty =
        AvaloniaProperty.Register<DelayChartControl, IBrush?>(nameof(NameBrush));

    public static readonly StyledProperty<IBrush?> PlayheadBrushProperty =
        AvaloniaProperty.Register<DelayChartControl, IBrush?>(nameof(PlayheadBrush));

    // More parts than this lose their names and share the height of a few.
    internal const int MaxNamedRows = 16;
    private const double RowHeight = 13;
    private const double SharedHeight = 104;
    // A bar and the gap below it cannot be told apart below this.
    private const double MinRowHeight = 2;
    private const double MaxNameWidth = 72;
    private const double NameGap = 8;
    private const double FontSize = 10;
    // The least that the width stands for, in seconds, so that a short movement does not look like a long one.
    private const double MinSpan = 1.2;

    private readonly List<TextLayout> _names = [];
    private double _nameWidth;
    private Drag? _drag;

    static DelayChartControl()
    {
        AffectsMeasure<DelayChartControl>(ChartProperty);
        AffectsRender<DelayChartControl>(ChartProperty, TimeProperty, TrackBrushProperty, BarBrushProperty, NameBrushProperty, PlayheadBrushProperty);
    }

    public DelayChart? Chart
    {
        get => GetValue(ChartProperty);
        set => SetValue(ChartProperty, value);
    }

    public double Time
    {
        get => GetValue(TimeProperty);
        set => SetValue(TimeProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? BarBrush
    {
        get => GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
    }

    public IBrush? NameBrush
    {
        get => GetValue(NameBrushProperty);
        set => SetValue(NameBrushProperty, value);
    }

    public IBrush? PlayheadBrush
    {
        get => GetValue(PlayheadBrushProperty);
        set => SetValue(PlayheadBrushProperty, value);
    }

    private DelayAnimationPropertiesViewModel? ViewModel => DataContext as DelayAnimationPropertiesViewModel;

    // What the width stands for. It stays as it was while a drag moves the bars, which would otherwise slip from the pointer.
    private (double From, double To) Span
        => _drag?.Span ?? (Chart is { } chart ? SpanOf(chart) : (0, MinSpan));

    // The part of the control that a second and a row take.
    internal Rect BarOf(int row)
    {
        if (Chart is not { } chart) return default;

        double height = RowHeightOf(chart.Rows.Count);
        double start = X(chart.Rows[row].Start);
        double end = X(chart.Rows[row].Start + chart.Length);
        double room = chart.Rows.Count > MaxNamedRows ? height * 0.3 : 4;
        return new Rect(start, (row * height) + (room / 2), Math.Max(3, end - start), height - room);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChartProperty || change.Property == NameBrushProperty) LayOutNames();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Chart?.Rows.Count ?? 0;
        return new Size(0, count > MaxNamedRows ? SharedHeight : count * RowHeight);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // The whole of it takes the pointer.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Chart is not { } chart || Bounds.Width <= _nameWidth) return;

        int count = chart.Rows.Count;
        double height = RowHeightOf(count);
        int every = RowsPerBar(count);
        float radius = count > MaxNamedRows ? 0 : 3;
        for (int i = 0; i < count; i += every)
        {
            Rect bar = BarOf(i);
            if (every > 1) bar = bar.WithHeight(height * every * 0.7);
            if (i < _names.Count)
                _names[i].Draw(context, new Point(0, bar.Center.Y - (_names[i].Height / 2)));
            if (TrackBrush is { } track)
                context.DrawRectangle(track, null, new Rect(_nameWidth, bar.Y, Bounds.Width - _nameWidth, bar.Height), radius, radius);
            using (context.PushOpacity(0.85))
                context.DrawRectangle(BarBrush, null, bar.Intersect(new Rect(_nameWidth, 0, Bounds.Width - _nameWidth, Bounds.Height)), radius, radius);
        }

        double now = Time - chart.First;
        (double from, double to) = Span;
        if (PlayheadBrush is { } playhead && now >= from && now <= to)
        {
            double x = X(now);
            context.DrawLine(new Pen(playhead, 1.2), new Point(x, 0), new Point(x, Bounds.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Chart is not { } chart || ViewModel is not { } viewModel
            || !viewModel.BeginDrag(this))
        {
            return;
        }

        // The part whose bar was pressed, which can stand for the ones below it. The first part does not move with the delay,
        // so the last one follows the pointer from there.
        int row = Math.Clamp((int)(e.GetPosition(this).Y / RowHeightOf(chart.Rows.Count)), 0, chart.Rows.Count - 1);
        double rank = chart.Rows[row - (row % RowsPerBar(chart.Rows.Count))].Rank;
        if (rank <= 0) rank = chart.Rows.Max(item => item.Rank);
        if (rank <= 0) rank = 1;
        _drag = new Drag(e.GetPosition(this).X, viewModel.Delay, rank, SpanOf(chart));
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is not { } drag || ViewModel is not { } viewModel) return;

        double seconds = (e.GetPosition(this).X - drag.X) * (drag.Span.To - drag.Span.From) / Math.Max(1, Bounds.Width - _nameWidth);
        double delay = Math.Round(drag.Delay + (seconds * 1000 / drag.Rank));
        // The bars go past each other below zero, which a drag does only where they already have.
        viewModel.SetDelay((float)(drag.Delay < 0 ? delay : Math.Max(0, delay)));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag is null) return;

        FinishDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        FinishDrag();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FinishDrag();
        base.OnDetachedFromVisualTree(e);
    }

    private void FinishDrag()
    {
        if (_drag is null) return;

        _drag = null;
        ViewModel?.EndDrag();
        InvalidateVisual();
    }

    private void LayOutNames()
    {
        foreach (TextLayout name in _names) name.Dispose();
        _names.Clear();
        _nameWidth = 0;
        if (Chart is not { Rows: { Count: <= MaxNamedRows } rows }) return;

        var typeface = new Typeface(TextElementFontFamily());
        foreach (DelayChartRow row in rows)
        {
            var layout = new TextLayout(
                row.Name, typeface, FontSize, NameBrush, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: MaxNameWidth, maxLines: 1);
            _names.Add(layout);
            _nameWidth = Math.Max(_nameWidth, layout.WidthIncludingTrailingWhitespace);
        }

        _nameWidth = Math.Ceiling(_nameWidth) + NameGap;
    }

    private FontFamily TextElementFontFamily() => GetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty);

    // Each part has a bar of its own while there is room, and one stands for its neighbors after that.
    private static int RowsPerBar(int count)
        => count > MaxNamedRows ? Math.Max(1, (int)Math.Ceiling(count * MinRowHeight / SharedHeight)) : 1;

    private static double RowHeightOf(int count) => count > MaxNamedRows ? SharedHeight / count : RowHeight;

    private static (double From, double To) SpanOf(DelayChart chart)
        => (chart.Starts.Low, Math.Max(chart.Starts.Low + MinSpan, chart.Starts.High + chart.Length));

    private double X(double seconds)
    {
        (double from, double to) = Span;
        return _nameWidth + ((seconds - from) / (to - from) * Math.Max(0, Bounds.Width - _nameWidth));
    }

    // Where the pointer was pressed, with what delay, and what the delay is multiplied by for the bar that follows it.
    private readonly record struct Drag(double X, float Delay, double Rank, (double From, double To) Span);
}
