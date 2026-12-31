using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.ProjectSystem;
using Beutl.ViewModels.Export;

namespace Beutl.Views.Export;

// The scene as a strip of its elements, with a handle at each end of the part that is exported.
internal sealed class ExportRangeBar : Control
{
    public static readonly StyledProperty<Scene?> SceneProperty = AvaloniaProperty.Register<ExportRangeBar, Scene?>(nameof(Scene));

    public static readonly StyledProperty<double> StartProperty = AvaloniaProperty.Register<ExportRangeBar, double>(
        nameof(Start), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<double> EndProperty = AvaloniaProperty.Register<ExportRangeBar, double>(
        nameof(End), 1, defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<bool> IsEndDraggedProperty = AvaloniaProperty.Register<ExportRangeBar, bool>(
        nameof(IsEndDragged), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<int> SceneVersionProperty = AvaloniaProperty.Register<ExportRangeBar, int>(nameof(SceneVersion));

    public static readonly StyledProperty<IReadOnlyList<ExportRangeMark>?> MarksProperty =
        AvaloniaProperty.Register<ExportRangeBar, IReadOnlyList<ExportRangeMark>?>(nameof(Marks));

    private const double HandleWidth = 10;
    private const int MaxRows = 6;

    private double? _grip;
    private bool _dragsEnd;

    static ExportRangeBar()
    {
        AffectsRender<ExportRangeBar>(SceneProperty, SceneVersionProperty, StartProperty, EndProperty, MarksProperty);
        CursorProperty.OverrideDefaultValue<ExportRangeBar>(new Cursor(StandardCursorType.SizeWestEast));
    }

    public Scene? Scene
    {
        get => GetValue(SceneProperty);
        set => SetValue(SceneProperty, value);
    }

    // Changes with the elements of the scene.
    public int SceneVersion
    {
        get => GetValue(SceneVersionProperty);
        set => SetValue(SceneVersionProperty, value);
    }

    public double Start
    {
        get => GetValue(StartProperty);
        set => SetValue(StartProperty, value);
    }

    public double End
    {
        get => GetValue(EndProperty);
        set => SetValue(EndProperty, value);
    }

    public IReadOnlyList<ExportRangeMark>? Marks
    {
        get => GetValue(MarksProperty);
        set => SetValue(MarksProperty, value);
    }

    public bool IsEndDragged
    {
        get => GetValue(IsEndDraggedProperty);
        set => SetValue(IsEndDraggedProperty, value);
    }

    // The handles stand inside the strip, so what lies between them is a little narrower than it.
    private double Track => Math.Max(1, Bounds.Width - (2 * HandleWidth));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        double x = e.GetPosition(this).X;
        double start = (Start * Track) + (HandleWidth / 2);
        double end = (End * Track) + (HandleWidth * 1.5);
        _dragsEnd = Math.Abs(x - end) < Math.Abs(x - start);
        double handle = _dragsEnd ? end : start;
        // A press beside the handles brings the nearer one there.
        _grip = Math.Abs(x - handle) <= HandleWidth ? x - handle : 0;
        IsEndDragged = _dragsEnd;
        e.Pointer.Capture(this);
        Drag(x);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_grip is not null) Drag(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndDrag();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    private void EndDrag()
    {
        _grip = null;
        IsEndDragged = false;
    }

    private void Drag(double x)
    {
        double at = x - _grip!.Value;
        const double Least = 0.002;
        if (_dragsEnd) End = Math.Clamp((at - (HandleWidth * 1.5)) / Track, Math.Min(1, Start + Least), 1);
        else Start = Math.Clamp((at - (HandleWidth / 2)) / Track, 0, Math.Max(0, End - Least));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        IBrush? field = this.TryFindResource("FillRestBrush", ActualThemeVariant, out object? fill) ? fill as IBrush : null;
        IBrush? accent = this.TryFindResource("AccentBrush", ActualThemeVariant, out object? brush) ? brush as IBrush : null;
        IBrush? ground = this.TryFindResource("SurfacePanelBrush", ActualThemeVariant, out object? window) ? window as IBrush : null;
        using (context.PushClip(new RoundedRect(bounds, 6)))
        {
            context.FillRectangle(Brushes.Transparent, bounds);
            if (field is not null) context.FillRectangle(field, bounds);
            if (Scene is { } scene) DrawElements(context, scene);
            foreach (ExportRangeMark mark in Marks ?? [])
            {
                context.DrawRectangle(
                    new ImmutableSolidColorBrush(mark.Color), null, new Rect(HandleWidth + (mark.At * Track) - 1, (bounds.Height / 2) - 7, 2, 14), 1, 1);
            }

            double left = Start * Track;
            double right = (End * Track) + HandleWidth;
            if (ground is not null)
            {
                using (context.PushOpacity(0.75))
                {
                    double after = right + HandleWidth;
                    if (left > 0) context.FillRectangle(ground, new Rect(0, 0, left, bounds.Height));
                    if (after < bounds.Width) context.FillRectangle(ground, new Rect(after, 0, bounds.Width - after, bounds.Height));
                }
            }

            DrawHandle(left);
            DrawHandle(right);
        }

        void DrawHandle(double x)
        {
            if (accent is null) return;

            context.DrawRectangle(accent, null, new Rect(x, 0, HandleWidth, bounds.Height), 4, 4);
            context.DrawRectangle(Brushes.White, null, new Rect(x + 4, (bounds.Height / 2) - 6, 2, 12), 1, 1);
        }
    }

    private void DrawElements(DrawingContext context, Scene scene)
    {
        double duration = scene.Duration.Value.ToSeconds();
        if (duration <= 0) return;

        // The rows close up, and what does not fit is left out.
        int[] rows = [.. scene.Children.Select(element => element.ZIndex.Value).Distinct().Order().Take(MaxRows)];
        if (rows.Length == 0) return;

        double pitch = Math.Min(7, (Bounds.Height - 8) / rows.Length);
        double height = Math.Max(1.5, pitch - 2);
        double top = (Bounds.Height - (pitch * rows.Length) + (pitch - height)) / 2;
        foreach (Element element in scene.Children)
        {
            int row = Array.IndexOf(rows, element.ZIndex.Value);
            if (row < 0) continue;

            double from = Math.Clamp((element.Start.Value - scene.Start.Value).ToSeconds() / duration, 0, 1);
            double to = Math.Clamp((element.Range.End - scene.Start.Value).ToSeconds() / duration, 0, 1);
            if (to <= from) continue;

            context.DrawRectangle(
                new ImmutableSolidColorBrush(element.AccentColor.Value.ToAvaColor()), null,
                new Rect(HandleWidth + (from * Track), top + (row * pitch), Math.Max(1, (to - from) * Track), height), 1.5, 1.5);
        }
    }
}
