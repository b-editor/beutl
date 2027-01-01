using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;

namespace Beutl.Editor.Components.Views;

public sealed partial class TimelineOverlay : TimelineBarsControl
{
    private const double ReadoutWidth = 252;
    private const double ReadoutHeight = 44;
    private const double ReadoutPadding = 10;
    // OverlayCornerRadius, as on every popup.
    private const double ReadoutCornerRadius = 12;
    private const double PointerGap = 12;
    private const double HintPadding = 10;
    private const double HintHeight = 23;
    private const double HintGap = 4;
    private static readonly Typeface s_readoutTypeface = new(FontFamily.Default);
    private static readonly Typeface s_deltaTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly FontFeatureCollection s_tabularNumbers = [new FontFeature { Tag = "tnum" }];

    public static readonly DirectProperty<TimelineOverlay, Vector> OffsetProperty
        = AvaloniaProperty.RegisterDirect<TimelineOverlay, Vector>(
            nameof(Offset), o => o.Offset, (o, v) => o.Offset = v);

    public static readonly DirectProperty<TimelineOverlay, Size> ViewportProperty
        = AvaloniaProperty.RegisterDirect<TimelineOverlay, Size>(
            nameof(Viewport), o => o.Viewport, (o, v) => o.Viewport = v);

    public static readonly DirectProperty<TimelineOverlay, Rect> SelectionRangeProperty
        = AvaloniaProperty.RegisterDirect<TimelineOverlay, Rect>(
            nameof(SelectionRange), o => o.SelectionRange, (o, v) => o.SelectionRange = v);

    public static readonly DirectProperty<TimelineOverlay, double?> SnapBarPositionProperty
        = AvaloniaProperty.RegisterDirect<TimelineOverlay, double?>(
            nameof(SnapBarPosition), o => o.SnapBarPosition, (o, v) => o.SnapBarPosition = v);

    private Vector _offset;
    private double? _snapBarPosition;
    private Size _viewport;
    private Rect _selectionRange;
    private ImmutablePen? _snapBarPen;

    static TimelineOverlay()
    {
        AffectsRender<TimelineOverlay>(
            OffsetProperty,
            ViewportProperty,
            SelectionRangeProperty,
            SnapBarPositionProperty,
            SnapBarBrushProperty,
            TurnBrushProperty,
            ReadoutBackgroundProperty,
            ReadoutForegroundProperty,
            ReadoutBorderBrushProperty,
            ReadoutStopBrushProperty);
    }

    public TimelineOverlay()
    {
        ClipToBounds = true;
    }

    public Vector Offset
    {
        get => _offset;
        set => SetAndRaise(OffsetProperty, ref _offset, value);
    }

    public Size Viewport
    {
        get => _viewport;
        set => SetAndRaise(ViewportProperty, ref _viewport, value);
    }

    public Rect SelectionRange
    {
        get => _selectionRange;
        set => SetAndRaise(SelectionRangeProperty, ref _selectionRange, value);
    }

    public double? SnapBarPosition
    {
        get => _snapBarPosition;
        set => SetAndRaise(SnapBarPositionProperty, ref _snapBarPosition, value);
    }

    [GeneratedStyledProperty]
    public partial IBrush? SnapBarBrush { get; set; }

    /// <summary>Gets or sets the brush of what is played of a turn of an agent.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? TurnBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? ReadoutBackground { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? ReadoutForeground { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? ReadoutStopBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? ReadoutBorderBrush { get; set; }

    // Left and right of each stretch that a turn of an agent changed, while they are played, and which of them it is. Removed is
    // where elements were that the turn has removed, with their names where there is room.
    internal void SetTurn(IReadOnlyList<(double Left, double Right)> stretches, int current, IReadOnlyList<(Rect Bounds, string? Name)> removed)
    {
        if (_turnStretches.Count == 0 && stretches.Count == 0) return;
        (_turnStretches, _currentTurnStretch, RemovedInTurn) = (stretches, current, removed);
        InvalidateVisual();
    }

    private IReadOnlyList<(double Left, double Right)> _turnStretches = [];
    private int _currentTurnStretch;

    internal IReadOnlyList<(Rect Bounds, string? Name)> RemovedInTurn { get; private set; } = [];

    private void DrawTurn(DrawingContext context)
    {
        if (_turnStretches.Count == 0) return;

        for (int i = 0; i < _turnStretches.Count; i++)
        {
            using (context.PushOpacity(i == _currentTurnStretch ? 0.1 : 0.05))
                context.DrawRectangle(TurnBrush, null, new Rect(_turnStretches[i].Left, _offset.Y, _turnStretches[i].Right - _turnStretches[i].Left, _viewport.Height));
        }

        var pen = new Pen(TurnBrush, 1, new DashStyle([3, 3], 0));
        foreach ((Rect bounds, string? name) in RemovedInTurn)
        {
            context.DrawRectangle(null, pen, bounds.Deflate(new Thickness(0.5, 1.5)), 4, 4);
            if (name is null || bounds.Width < 24) continue;

            using var text = new TextLayout(name, s_readoutTypeface, 14, TurnBrush,
                textTrimming: TextTrimming.CharacterEllipsis, maxWidth: bounds.Width - 12, maxLines: 1);
            text.Draw(context, new Point(bounds.X + 7, bounds.Center.Y - (text.Height / 2)));
        }
    }

    internal (Point Position, string Change, string Details)? DragReadout { get; private set; }

    // The details say what keeps the change from going on.
    internal bool IsReadoutStopped { get; private set; }

    internal void SetDragReadout((Point Position, string Change, string Details)? value, bool isStopped = false)
    {
        if (DragReadout == value && IsReadoutStopped == isStopped) return;
        DragReadout = value;
        IsReadoutStopped = isStopped;
        InvalidateVisual();
    }

    // What the drag is about to do, on the row it is about. Its position is in the timeline, where it scrolls along.
    internal (Point Position, string Text)? DragHint { get; private set; }

    internal void SetDragHint((Point Position, string Text)? value)
    {
        if (DragHint == value) return;
        DragHint = value;
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SnapBarBrushProperty)
        {
            _snapBarPen = new ImmutablePen(SnapBarBrush?.ToImmutable(), 1.0, new ImmutableDashStyle([3, 3], 0));
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        DrawTurn(context);

        Rect rect = _selectionRange.Normalize();
        context.FillRectangle(TimelineSharedObject.SelectionFillBrush, rect);

        context.DrawRectangle(TimelineSharedObject.SelectionPen, rect);

        using (context.PushTransform(Matrix.CreateTranslation(0, _offset.Y)))
        {
            double height = _viewport.Height;
            DrawBars(context, height);

            if (_snapBarPosition is { } snap)
            {
                _snapBarPen ??= new ImmutablePen(SnapBarBrush?.ToImmutable(), 1.0, new ImmutableDashStyle([3, 3], 0));
                var snapBar = new Point(snap, 0);
                context.DrawLine(_snapBarPen, snapBar, snapBar + new Point(0, height));
            }
        }

        Rect? readoutBounds = DragReadout is { } shown ? GetReadoutBounds(shown.Position) : null;
        if (DragHint is { } hint)
        {
            using var text = new TextLayout(hint.Text, s_readoutTypeface, 12, ReadoutForeground,
                textTrimming: TextTrimming.CharacterEllipsis, maxWidth: ReadoutWidth, maxLines: 1);
            Rect plate = GetHintBounds(hint.Position, text.WidthIncludingTrailingWhitespace + 2 * HintPadding, readoutBounds);
            context.DrawRectangle(ReadoutBackground, new Pen(ReadoutBorderBrush), plate.Deflate(0.5), 8, 8);
            text.Draw(context, new Point(plate.X + HintPadding, plate.Y + (HintHeight - text.Height) / 2));
        }

        if (DragReadout is { } readout && readoutBounds is { } bounds)
        {
            context.DrawRectangle(ReadoutBackground, new Pen(ReadoutBorderBrush), bounds, ReadoutCornerRadius, ReadoutCornerRadius);
            double textWidth = bounds.Width - 2 * ReadoutPadding;
            using var change = new TextLayout(readout.Change, s_deltaTypeface, 13, ReadoutForeground,
                textTrimming: TextTrimming.CharacterEllipsis, maxWidth: textWidth, maxLines: 1, fontFeatures: s_tabularNumbers);
            using var details = new TextLayout(readout.Details, s_readoutTypeface, 11,
                IsReadoutStopped ? ReadoutStopBrush : ReadoutForeground,
                textTrimming: TextTrimming.CharacterEllipsis, maxWidth: textWidth, maxLines: 1, fontFeatures: s_tabularNumbers);
            change.Draw(context, new Point(bounds.X + ReadoutPadding, bounds.Y + 5));
            details.Draw(context, new Point(bounds.X + ReadoutPadding, bounds.Y + 24));
        }
    }

    internal Rect GetHintBounds(Point position, double width, Rect? readout)
    {
        // A group can end past the right edge; the hint stays on screen.
        double right = _offset.X + _viewport.Width;
        var bounds = new Rect(Math.Max(_offset.X, Math.Min(position.X, right - width - PointerGap)), position.Y, width, HintHeight);
        if (readout is not { } taken || !taken.Intersects(bounds)) return bounds;

        // Near the end of the group's bar the readout would lie on it. There it follows the readout.
        double below = taken.Bottom + HintGap;
        double y = below + HintHeight <= _offset.Y + _viewport.Height ? below : taken.Y - HintGap - HintHeight;
        return bounds.WithX(taken.X).WithY(y);
    }

    internal Rect? GetReadoutBounds(Point pointer)
    {
        if (_viewport.Width <= 2 * ReadoutPadding || _viewport.Height < ReadoutHeight) return null;

        double width = Math.Min(ReadoutWidth, _viewport.Width);
        double x = pointer.X + PointerGap;
        double y = pointer.Y + PointerGap;
        if (x + width > _viewport.Width) x = pointer.X - PointerGap - width;
        if (y + ReadoutHeight > _viewport.Height) y = pointer.Y - PointerGap - ReadoutHeight;

        return new Rect(
            _offset.X + Math.Clamp(x, 0, _viewport.Width - width),
            _offset.Y + Math.Clamp(y, 0, _viewport.Height - ReadoutHeight),
            width, ReadoutHeight);
    }
}
