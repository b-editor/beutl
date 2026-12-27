using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Beutl.Controls.PropertyEditors;

// The colors of one hue over all the room there is: more saturated to the right, darker below. Avalonia's ColorSpectrum shows the
// same in a square alone.
internal sealed class ColorPlane : Control
{
    public static readonly StyledProperty<HsvColor> HsvColorProperty = AvaloniaProperty.Register<ColorPlane, HsvColor>(nameof(HsvColor));

    private const double CornerRadius = 8;
    private const double ThumbRadius = 9;
    private const double ThumbThickness = 2.5;
    private static readonly IImmutableBrush s_saturation = Fade(Colors.White, Color.FromArgb(0, 255, 255, 255), new RelativePoint(1, 0, RelativeUnit.Relative));
    private static readonly IImmutableBrush s_value = Fade(Color.FromArgb(0, 0, 0, 0), Colors.Black, new RelativePoint(0, 1, RelativeUnit.Relative));
    private static readonly IPen s_thumb = new ImmutablePen(Brushes.White, ThumbThickness);
    // Between the thumb and a color as light as it.
    private static readonly IPen s_thumbEdge = new ImmutablePen(new ImmutableSolidColorBrush(Colors.Black, 0.38), 1);

    static ColorPlane()
    {
        FocusableProperty.OverrideDefaultValue<ColorPlane>(true);
        AffectsRender<ColorPlane>(HsvColorProperty);
    }

    // A person has picked another color.
    public event EventHandler<ColorChangedEventArgs>? ColorChanged;

    public HsvColor HsvColor
    {
        get => GetValue(HsvColorProperty);
        set => SetValue(HsvColorProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var area = new Rect(Bounds.Size);
        foreach (IBrush brush in new[] { new ImmutableSolidColorBrush(new HsvColor(1, HsvColor.H, 1, 1).ToRgb()), s_saturation, s_value })
            context.DrawRectangle(brush, null, area, CornerRadius, CornerRadius);

        var thumb = new Point(HsvColor.S * area.Width, (1 - HsvColor.V) * area.Height);
        context.DrawEllipse(null, s_thumbEdge, thumb, ThumbRadius + 0.5, ThumbRadius + 0.5);
        double inner = ThumbRadius - (ThumbThickness / 2);
        context.DrawEllipse(new ImmutableSolidColorBrush(new HsvColor(1, HsvColor.H, HsvColor.S, HsvColor.V).ToRgb()), s_thumb, thumb, inner, inner);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        Focus(NavigationMethod.Pointer);
        e.Pointer.Capture(this);
        PickAt(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer.Captured != this) return;

        PickAt(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Captured == this) e.Pointer.Capture(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.1 : 0.01;
        (double saturation, double value) = e.Key switch
        {
            Key.Left => (-step, 0d),
            Key.Right => (step, 0d),
            Key.Up => (0d, step),
            Key.Down => (0d, -step),
            _ => (0d, 0d),
        };
        if (saturation == 0 && value == 0) return;

        Pick(HsvColor.S + saturation, HsvColor.V + value);
        e.Handled = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ControlAutomationPeer(this);

    private static IImmutableBrush Fade(Color from, Color to, RelativePoint end) => new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, from), new ImmutableGradientStop(1, to)],
        startPoint: RelativePoint.TopLeft,
        endPoint: end);

    private void PickAt(Point point)
        => Pick(point.X / Math.Max(Bounds.Width, 1), 1 - (point.Y / Math.Max(Bounds.Height, 1)));

    private void Pick(double saturation, double value)
    {
        HsvColor old = HsvColor;
        var color = new HsvColor(old.A, old.H, Math.Clamp(saturation, 0, 1), Math.Clamp(value, 0, 1));
        if (color == old) return;

        HsvColor = color;
        ColorChanged?.Invoke(this, new ColorChangedEventArgs(old.ToRgb(), color.ToRgb()));
    }
}
