using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Beutl.Animation.Easings;
using Beutl.Language;

namespace Beutl.Controls.PropertyEditors;

public sealed class EasingCurveEditedEventArgs(SplineEasing oldValue, SplineEasing newValue) : EventArgs
{
    public SplineEasing OldValue { get; } = oldValue;

    public SplineEasing NewValue { get; } = newValue;
}

// Plots an easing over progress [0, 1] and lets the control points of a spline be dragged.
// A drag never mutates the displayed spline: each step reports a new instance, so the owner
// can write it through the property and record the whole drag as one history entry.
public sealed partial class EasingCurveEditor : Control
{
    // Keeps handles placed on the plot corners and their focus ring fully inside the bounds, clear of the focus border.
    private const double Inset = 12;
    private const double HandleRadius = 4;
    private const double ActiveHandleRadius = 5.5;
    private const double HitRadius = 8;
    private const int SampleCount = 128;
    private const float KeyStep = 0.01f;
    private const float LargeKeyStep = 0.1f;

    private ControlPoint _hovered;
    private ControlPoint _dragging;
    private ControlPoint _selected;
    private SplineEasing? _dragStart;
    private Point _pressPosition;
    private IPointer? _capturedPointer;

    // The vertical range follows the curve, so it is held still while a handle is dragged
    // or the plot would rescale under the pointer.
    private ValueRange? _frozenRange;
    private Easing? _observedEasing;
    private bool _isAttached;
    private Cursor? _handCursor;

    public static readonly StyledProperty<IBrush?> GridBrushProperty = AvaloniaProperty.Register<
        EasingCurveEditor,
        IBrush?
    >(nameof(GridBrush), Brushes.Gray);

    public static readonly StyledProperty<IBrush?> CurveBrushProperty = AvaloniaProperty.Register<
        EasingCurveEditor,
        IBrush?
    >(nameof(CurveBrush), Brushes.White);

    public static readonly StyledProperty<IBrush?> HandleBrushProperty = AvaloniaProperty.Register<
        EasingCurveEditor,
        IBrush?
    >(nameof(HandleBrush), Brushes.DodgerBlue);

    static EasingCurveEditor()
    {
        AffectsRender<EasingCurveEditor>(
            EasingProperty,
            IsReadOnlyProperty,
            BackgroundProperty,
            GridBrushProperty,
            CurveBrushProperty,
            HandleBrushProperty
        );
    }

    public EasingCurveEditor()
    {
        ClipToBounds = true;
    }

    public event EventHandler<EasingCurveEditedEventArgs>? Editing;

    public event EventHandler<EasingCurveEditedEventArgs>? Edited;

    private enum ControlPoint
    {
        None,
        First,
        Second,
    }

    private readonly record struct ValueRange(double Minimum, double Maximum);

    [GeneratedStyledProperty]
    public partial Easing? Easing { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsReadOnly { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? Background { get; set; }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public IBrush? CurveBrush
    {
        get => GetValue(CurveBrushProperty);
        set => SetValue(CurveBrushProperty, value);
    }

    public IBrush? HandleBrush
    {
        get => GetValue(HandleBrushProperty);
        set => SetValue(HandleBrushProperty, value);
    }

    public bool IsDragging => _dragging != ControlPoint.None;

    protected override AutomationPeer OnCreateAutomationPeer() => new CurveAutomationPeer(this);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EasingProperty || change.Property == IsReadOnlyProperty)
        {
            // Only a curve with handles to move is worth stopping at.
            Focusable = GetEditableSpline() != null;
        }

        if (change.Property == EasingProperty)
        {
            if (_isAttached)
            {
                ObserveEasing(change.GetNewValue<Easing?>());
            }

            if (IsDragging && change.GetNewValue<Easing?>() is not SplineEasing)
            {
                CancelDrag();
            }

            AnnounceToAutomation();
        }
        else if (change.Property == IsReadOnlyProperty && change.GetNewValue<bool>())
        {
            // The steps so far were already written, so they are confirmed rather than left uncommitted.
            CompleteDrag();
            UpdateHover(ControlPoint.None);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        ObserveEasing(Easing);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        ObserveEasing(null);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 160;
        double height = Math.Clamp(width * 0.6, 80, 140);
        if (double.IsFinite(availableSize.Height))
        {
            height = Math.Min(height, availableSize.Height);
        }

        return new Size(Math.Min(width, 160), height);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (Background is { } background)
        {
            context.FillRectangle(background, bounds);
        }

        Easing? easing = Easing;
        ValueRange range = GetRange(easing);
        DrawGrid(context, range);

        if (easing is null)
            return;

        DrawCurve(context, easing, range);
        // Handles invite a drag; a curve that cannot be dragged only shows its shape.
        if (GetEditableSpline() is { } spline)
        {
            DrawHandles(context, spline, range);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (IsDragging || GetEditableSpline() is not { } spline)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        ValueRange range = GetRange(spline);
        ControlPoint hit = HitTest(e.GetPosition(this), spline, range);
        if (hit == ControlPoint.None)
            return;

        _dragging = hit;
        _selected = hit;
        AnnounceToAutomation();
        _dragStart = spline;
        _pressPosition = e.GetPosition(this);
        _frozenRange = range;
        e.Pointer.Capture(this);
        _capturedPointer = e.Pointer;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!IsDragging)
        {
            UpdateHover(
                GetEditableSpline() is { } hoverSpline
                    ? HitTest(e.GetPosition(this), hoverSpline, GetRange(hoverSpline))
                    : ControlPoint.None
            );
            return;
        }

        // Only the pointer that began the drag moves the handle; another touch must not.
        if (e.Pointer != _capturedPointer)
            return;
        if (Easing is not SplineEasing current || _dragStart is not { } start || _frozenRange is not { } range)
            return;

        // The handle follows the pointer's offset from the press, so grabbing it off-centre does not
        // make it jump, and returning to the press position restores the exact starting values.
        (double x, double y) = FromScreen(e.GetPosition(this), range);
        (double pressX, double pressY) = FromScreen(_pressPosition, range);
        (float startX, float startY) = GetPoint(start, _dragging);
        // KeySpline rejects X outside [0, 1]; Y may overshoot to describe anticipation and overshoot.
        float newX = (float)Math.Clamp(startX + (x - pressX), 0, 1);
        float newY = (float)(startY + (y - pressY));
        if (!float.IsFinite(newY))
            return;

        SplineEasing next = WithPoint(current, _dragging, newX, newY);
        e.Handled = true;
        Editing?.Invoke(this, new EasingCurveEditedEventArgs(current, next));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!IsDragging || e.Pointer != _capturedPointer)
            return;

        CompleteDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        // A second touch is implicitly captured too; losing that capture must not end this drag.
        if (e.Pointer != _capturedPointer)
            return;

        CompleteDrag();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!IsDragging)
        {
            UpdateHover(ControlPoint.None);
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        // Going backwards through the controls arrives at the last handle, as it would at the last item of a list.
        if (_selected == ControlPoint.None || e.NavigationMethod == NavigationMethod.Tab)
        {
            bool backwards = e.NavigationMethod == NavigationMethod.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            _selected = FirstMovable(backwards ? ControlPoint.Second : ControlPoint.First);
        }

        AnnounceToAutomation();
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (IsDragging || GetEditableSpline() is not { } spline)
            return;

        bool large = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Tab:
                // Tab reaches the other handle before it leaves the control.
                ControlPoint target = large ? ControlPoint.First : ControlPoint.Second;
                if (_selected != target && IsMovable(spline, target))
                {
                    _selected = target;
                    e.Handled = true;
                    AnnounceToAutomation();
                    InvalidateVisual();
                }

                break;
            case Key.Left:
                e.Handled = MoveSelected(spline, large ? -LargeKeyStep : -KeyStep, 0);
                break;
            case Key.Right:
                e.Handled = MoveSelected(spline, large ? LargeKeyStep : KeyStep, 0);
                break;
            case Key.Up:
                e.Handled = MoveSelected(spline, 0, large ? LargeKeyStep : KeyStep);
                break;
            case Key.Down:
                e.Handled = MoveSelected(spline, 0, large ? -LargeKeyStep : -KeyStep);
                break;
        }
    }

    // One key press is one edit, the way one drag is.
    private bool MoveSelected(SplineEasing spline, float deltaX, float deltaY)
    {
        if (!IsMovable(spline, _selected))
            return false;

        (float x, float y) = GetPoint(spline, _selected);
        // KeySpline rejects X outside [0, 1]; Y may overshoot to describe anticipation and overshoot.
        float newX = Math.Clamp(x + deltaX, 0f, 1f);
        float newY = y + deltaY;
        if (newX == x && newY == y)
            return true;

        SplineEasing next = WithPoint(spline, _selected, newX, newY);
        Editing?.Invoke(this, new EasingCurveEditedEventArgs(spline, next));
        if (Easing is SplineEasing end && !ReferenceEquals(spline, end))
        {
            Edited?.Invoke(this, new EasingCurveEditedEventArgs(spline, end));
        }

        return true;
    }

    private static bool IsMovable(SplineEasing spline, ControlPoint point) =>
        point switch
        {
            ControlPoint.First => float.IsFinite(spline.X1) && float.IsFinite(spline.Y1),
            ControlPoint.Second => float.IsFinite(spline.X2) && float.IsFinite(spline.Y2),
            _ => false,
        };

    private static (float X, float Y) GetPoint(SplineEasing spline, ControlPoint point) =>
        point == ControlPoint.First ? (spline.X1, spline.Y1) : (spline.X2, spline.Y2);

    private static SplineEasing WithPoint(SplineEasing spline, ControlPoint point, float x, float y) =>
        point == ControlPoint.First
            ? new SplineEasing(x, y, spline.X2, spline.Y2)
            : new SplineEasing(spline.X1, spline.Y1, x, y);

    private ControlPoint FirstMovable(ControlPoint preferred)
    {
        if (Easing is not SplineEasing spline)
            return ControlPoint.None;

        ControlPoint other = preferred == ControlPoint.First ? ControlPoint.Second : ControlPoint.First;
        return IsMovable(spline, preferred) ? preferred
            : IsMovable(spline, other) ? other
            : ControlPoint.None;
    }

    private void CompleteDrag()
    {
        if (!IsDragging)
            return;

        SplineEasing? start = _dragStart;
        EndDrag();
        if (start == null || Easing is not SplineEasing end || ReferenceEquals(start, end))
            return;

        // A drag that ends where it began reports the original as both values, so the owner puts
        // the original instance back and drops the drag's pending writes instead of recording them.
        // Equals treats a NaN control point left untouched as unchanged, unlike ==.
        bool unchanged =
            start.X1.Equals(end.X1) && start.Y1.Equals(end.Y1) && start.X2.Equals(end.X2) && start.Y2.Equals(end.Y2);
        Edited?.Invoke(this, new EasingCurveEditedEventArgs(start, unchanged ? start : end));
    }

    private void CancelDrag()
    {
        if (!IsDragging)
            return;

        EndDrag();
    }

    private void EndDrag()
    {
        IPointer? pointer = _capturedPointer;
        _capturedPointer = null;
        _dragging = ControlPoint.None;
        _dragStart = null;
        _frozenRange = null;
        InvalidateVisual();

        // A drag can also end without a release (read-only, value replaced). The capture-lost
        // callback this raises finds no drag left to complete.
        if (pointer?.Captured == this)
        {
            pointer.Capture(null);
        }
    }

    // A drag step copies the spline through its constructor, which would drop the type and state
    // of a subclass from an extension, so only a plain SplineEasing is editable.
    private SplineEasing? GetEditableSpline()
    {
        return !IsReadOnly && Easing is SplineEasing spline && spline.GetType() == typeof(SplineEasing) ? spline : null;
    }

    private void UpdateHover(ControlPoint hovered)
    {
        if (_hovered == hovered)
            return;

        _hovered = hovered;
        Cursor = hovered == ControlPoint.None ? null : _handCursor ??= new Cursor(StandardCursorType.Hand);
        InvalidateVisual();
    }

    private void ObserveEasing(Easing? easing)
    {
        if (ReferenceEquals(_observedEasing, easing))
            return;

        if (_observedEasing != null)
        {
            _observedEasing.Changed -= OnEasingChanged;
        }

        _observedEasing = easing;
        if (easing != null)
        {
            easing.Changed += OnEasingChanged;
        }
    }

    private void OnEasingChanged(object? sender, EventArgs e)
    {
        AnnounceToAutomation();
        InvalidateVisual();
    }

    // Samples choose the viewport, not output bounds: the curve is drawn from these same samples,
    // so every drawn point fits. Declared ranges are conservative (ElasticEaseOut declares [0, 2])
    // and would leave much of the plot empty.
    private ValueRange GetRange(Easing? easing)
    {
        if (_frozenRange is { } frozen)
            return frozen;

        double minimum = 0;
        double maximum = 1;
        if (easing != null)
        {
            for (int i = 0; i <= SampleCount; i++)
            {
                float value = easing.Ease(i / (float)SampleCount);
                if (float.IsFinite(value))
                {
                    minimum = Math.Min(minimum, value);
                    maximum = Math.Max(maximum, value);
                }
            }

            if (easing is SplineEasing spline)
            {
                foreach (float y in (ReadOnlySpan<float>)[spline.Y1, spline.Y2])
                {
                    if (float.IsFinite(y))
                    {
                        minimum = Math.Min(minimum, y);
                        maximum = Math.Max(maximum, y);
                    }
                }
            }
        }

        return new ValueRange(minimum, maximum);
    }

    private Rect GetPlotRect()
    {
        var bounds = new Rect(Bounds.Size);
        return bounds.Width > Inset * 2 && bounds.Height > Inset * 2 ? bounds.Deflate(Inset) : bounds;
    }

    private Point ToScreen(double x, double y, ValueRange range)
    {
        Rect plot = GetPlotRect();
        return new Point(
            plot.X + x * plot.Width,
            plot.Bottom - (y - range.Minimum) / (range.Maximum - range.Minimum) * plot.Height
        );
    }

    private (double X, double Y) FromScreen(Point point, ValueRange range)
    {
        Rect plot = GetPlotRect();
        double x = plot.Width > 0 ? (point.X - plot.X) / plot.Width : 0;
        double y =
            plot.Height > 0
                ? range.Minimum + (plot.Bottom - point.Y) / plot.Height * (range.Maximum - range.Minimum)
                : 0;
        return (x, y);
    }

    private ControlPoint HitTest(Point position, SplineEasing spline, ValueRange range)
    {
        double first = Distance(position, ToScreen(spline.X1, spline.Y1, range));
        double second = Distance(position, ToScreen(spline.X2, spline.Y2, range));
        // A non-finite handle is not drawn, so it must never be hit; NaN would win every comparison below.
        if (!double.IsFinite(first))
            first = double.PositiveInfinity;
        if (!double.IsFinite(second))
            second = double.PositiveInfinity;
        if (Math.Min(first, second) > HitRadius)
            return ControlPoint.None;

        return first <= second ? ControlPoint.First : ControlPoint.Second;
    }

    private static double Distance(Point a, Point b)
    {
        Vector delta = a - b;
        return Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
    }

    private void DrawGrid(DrawingContext context, ValueRange range)
    {
        if (GridBrush is not { } brush)
            return;

        var solid = new Pen(brush, 1);
        var dashed = new Pen(brush, 1, DashStyle.Dash);
        Point topLeft = ToScreen(0, 1, range);
        Point bottomRight = ToScreen(1, 0, range);
        context.DrawRectangle(null, solid, new Rect(topLeft, bottomRight));

        Point center = ToScreen(0.5, 0.5, range);
        context.DrawLine(dashed, new Point(center.X, topLeft.Y), new Point(center.X, bottomRight.Y));
        context.DrawLine(dashed, new Point(topLeft.X, center.Y), new Point(bottomRight.X, center.Y));
    }

    private void DrawCurve(DrawingContext context, Easing easing, ValueRange range)
    {
        var pen = new Pen(CurveBrush, 2) { LineJoin = PenLineJoin.Round, LineCap = PenLineCap.Round };
        var geometry = new StreamGeometry();
        using (StreamGeometryContext geometryContext = geometry.Open())
        {
            bool started = false;
            for (int i = 0; i <= SampleCount; i++)
            {
                float progress = i / (float)SampleCount;
                float value = easing.Ease(progress);
                if (!float.IsFinite(value))
                {
                    if (started)
                    {
                        geometryContext.EndFigure(false);
                        started = false;
                    }

                    continue;
                }

                Point point = ToScreen(progress, value, range);
                if (started)
                {
                    geometryContext.LineTo(point);
                }
                else
                {
                    geometryContext.BeginFigure(point, false);
                    started = true;
                }
            }

            if (started)
            {
                geometryContext.EndFigure(false);
            }
        }

        context.DrawGeometry(null, pen, geometry);
    }

    private void DrawHandles(DrawingContext context, SplineEasing spline, ValueRange range)
    {
        var linePen = new Pen(HandleBrush, 1);
        DrawHandle(context, linePen, ToScreen(0, 0, range), spline.X1, spline.Y1, range, ControlPoint.First);
        DrawHandle(context, linePen, ToScreen(1, 1, range), spline.X2, spline.Y2, range, ControlPoint.Second);
    }

    private void DrawHandle(
        DrawingContext context,
        Pen linePen,
        Point anchor,
        float x,
        float y,
        ValueRange range,
        ControlPoint point
    )
    {
        // SplineEasing accepts non-finite Y values, which have no position to draw.
        if (!float.IsFinite(x) || !float.IsFinite(y))
            return;

        Point center = ToScreen(x, y, range);
        context.DrawLine(linePen, anchor, center);
        bool isKeyTarget = IsFocused && !IsDragging && _selected == point;
        double radius =
            _dragging == point || (!IsDragging && _hovered == point) || isKeyTarget ? ActiveHandleRadius : HandleRadius;
        context.DrawEllipse(HandleBrush, null, center, radius, radius);
        if (isKeyTarget)
        {
            context.DrawEllipse(null, linePen, center, radius + 3, radius + 3);
        }
    }

    private void AnnounceToAutomation() =>
        (ControlAutomationPeer.FromElement(this) as CurveAutomationPeer)?.AnnounceChanges();

    private sealed class CurveAutomationPeer(EasingCurveEditor owner) : ControlAutomationPeer(owner)
    {
        private string? _announced;

        // Focus stays on the curve when its selected handle or the values change, so nothing else would say so.
        public void AnnounceChanges()
        {
            string? helpText = GetHelpText();
            if (helpText == _announced)
                return;

            RaisePropertyChangedEvent(AutomationElementIdentifiers.HelpTextProperty, _announced, helpText);
            _announced = helpText;
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

        protected override string GetNameCore() => base.GetNameCore() is { Length: > 0 } name ? name : Strings.Easing;

        protected override string? GetHelpTextCore()
        {
            if (owner.Easing is SpringEasing spring)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}: {1}, {2}: {3}, {4}: {5}, {6}: {7}",
                    GraphicsStrings.SpringEasing_Mass,
                    spring.Mass,
                    GraphicsStrings.SpringEasing_Stiffness,
                    spring.Stiffness,
                    GraphicsStrings.SpringEasing_Damping,
                    spring.Damping,
                    GraphicsStrings.SpringEasing_InitialVelocity,
                    spring.InitialVelocity
                );
            }

            if (owner.Easing is not SplineEasing spline)
                return base.GetHelpTextCore();

            string points = string.Format(
                CultureInfo.CurrentCulture,
                Strings.EasingCurve_ControlPoints,
                spline.X1,
                spline.Y1,
                spline.X2,
                spline.Y2
            );
            // Focus stays on the curve when Tab moves between its handles, so this is what tells them apart.
            return owner._selected switch
            {
                ControlPoint.First => $"{Strings.EasingCurve_FirstSelected} {points}",
                ControlPoint.Second => $"{Strings.EasingCurve_SecondSelected} {points}",
                _ => points,
            };
        }
    }
}
