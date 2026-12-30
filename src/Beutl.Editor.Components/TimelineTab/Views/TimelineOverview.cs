using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;
using AvaColor = Avalonia.Media.Color;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The horizontal scroll bar of the timeline: a line where the view is, which grows into a small picture of the whole timeline
// while the pointer is on it. A drag of the frame in it scrolls, a drag of the frame's edges zooms.
//
// It ends where the scene does, or where the last element does. The room behind that, which the timeline has for new elements,
// has no place in it.
internal sealed class TimelineOverview : Control, ICustomHitTest
{
    public static readonly StyledProperty<IBrush?> GroundProperty = AvaloniaProperty.Register<TimelineOverview, IBrush?>(nameof(Ground));
    public static readonly StyledProperty<IBrush?> DividerProperty = AvaloniaProperty.Register<TimelineOverview, IBrush?>(nameof(Divider));
    public static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<TimelineOverview, IBrush?>(nameof(Line));
    public static readonly StyledProperty<IBrush?> FrameProperty = AvaloniaProperty.Register<TimelineOverview, IBrush?>(nameof(Frame));
    public static readonly StyledProperty<IBrush?> PlayheadProperty = AvaloniaProperty.Register<TimelineOverview, IBrush?>(nameof(Playhead));

    // From 0, the line, to 1, the picture.
    public static readonly DirectProperty<TimelineOverview, double> OpennessProperty =
        AvaloniaProperty.RegisterDirect<TimelineOverview, double>(nameof(Openness), overview => overview.Openness);

    internal const double OpenHeight = 30;
    internal const double LineReach = 14;
    // Less than this could not be taken by its middle.
    internal const double MinFrameWidth = 26;
    // On both sides of an edge of the frame.
    private const double EdgeReach = 7;
    // How far its end goes until the room behind the timeline is out of view.
    private const double RoomReach = 40;

    // Long enough that the pointer can pass without opening it.
    internal static readonly TimeSpan OpenDelay = TimeSpan.FromMilliseconds(120);
    internal static readonly TimeSpan CloseDelay = TimeSpan.FromMilliseconds(400);
    // A finger does not stay over it.
    private static readonly TimeSpan s_touchCloseDelay = TimeSpan.FromMilliseconds(2200);

    private static readonly BoxShadows s_shadow = BoxShadows.Parse("0 -4 16 0 #40000000");

    private enum FramePart
    {
        None,
        Middle,
        Start,
        End,
    }

    // Times are in pixels at scale 1. Start and End are what the view shows, with the room behind the timeline. Free is how far
    // the frame can go, and Rest the time that it leaves out.
    private readonly record struct FrameDrag(FramePart Part, double PressX, double Start, double End, double Free, double Rest);

    private readonly DispatcherTimer _timer = new();
    private readonly List<(IBrush Brush, Rect Rect)> _picture = [];
    private CompositeDisposable? _subscriptions;
    private TimelineTabViewModel? _viewModel;
    private AgentEditMarks? _marks;
    private Action<float, double>? _show;
    private Action<TimelineOptions>? _toggleWhole;
    private TimelineOptions? _beforePress;
    private FrameDrag? _drag;
    private double _pictureWidth;
    private double _openness;
    private bool _isPictureValid;
    private bool _isOpen;
    private bool _opensNext;

    static TimelineOverview()
        => AffectsRender<TimelineOverview>(GroundProperty, DividerProperty, LineProperty, FrameProperty, PlayheadProperty, IsPointerOverProperty);

    public TimelineOverview()
    {
        Height = OpenHeight;
        _timer.Tick += (_, _) => SetOpen(_opensNext);
    }

    public IBrush? Ground
    {
        get => GetValue(GroundProperty);
        set => SetValue(GroundProperty, value);
    }

    public IBrush? Divider
    {
        get => GetValue(DividerProperty);
        set => SetValue(DividerProperty, value);
    }

    public IBrush? Line
    {
        get => GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    public IBrush? Frame
    {
        get => GetValue(FrameProperty);
        set => SetValue(FrameProperty, value);
    }

    public IBrush? Playhead
    {
        get => GetValue(PlayheadProperty);
        set => SetValue(PlayheadProperty, value);
    }

    public double Openness
    {
        get => _openness;
        private set
        {
            if (SetAndRaise(OpennessProperty, ref _openness, value)) InvalidateVisual();
        }
    }

    internal bool IsOpen => _isOpen;

    internal bool IsAboutToOpen => _timer.IsEnabled && _opensNext;

    // show takes a scale and a horizontal offset. toggleWhole shows all of the timeline, or what was there before that. It takes
    // what was shown before the double click, whose first press can have moved the view.
    internal void Attach(TimelineTabViewModel viewModel, Action<float, double> show, Action<TimelineOptions> toggleWhole)
    {
        Detach();
        _viewModel = viewModel;
        _show = show;
        _toggleWhole = toggleWhole;
        _marks = viewModel.EditorContext.GetService<AgentEditMarks>();
        Scene scene = viewModel.Scene;
        _subscriptions = [];
        viewModel.Options.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
        viewModel.ViewportWidth.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
        viewModel.MaximumTime.CombineLatest(scene.Start.GetObservable(), scene.Duration.GetObservable())
            .Subscribe(_ => InvalidatePicture()).DisposeWith(_subscriptions);
        viewModel.CurrentTime.ObserveOnUIDispatcher().Subscribe(_ => InvalidateIfOpen()).DisposeWith(_subscriptions);
        _marks?.Marks.Subscribe(_ => InvalidateIfOpen()).DisposeWith(_subscriptions);
        scene.Edited += OnSceneEdited;
        Disposable.Create(() => scene.Edited -= OnSceneEdited).DisposeWith(_subscriptions);
    }

    internal void Detach()
    {
        _subscriptions?.Dispose();
        _subscriptions = null;
        _drag = null;
        _viewModel = null;
        _marks = null;
        _show = null;
        _toggleWhole = null;
        _beforePress = null;
        _picture.Clear();
        _isPictureValid = false;
        CloseAtOnce();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        CloseAtOnce();
    }

    private void CloseAtOnce()
    {
        _timer.Stop();
        UiMotion.Cancel(this);
        _isOpen = false;
        Openness = 0;
    }

    // An edit costs nothing here while only the line is shown.
    private void OnSceneEdited(object? sender, EventArgs e)
    {
        InvalidatePicture();
        if (_isOpen && !CanOpen) SetOpen(false);
    }

    private void InvalidatePicture()
    {
        _isPictureValid = false;
        InvalidateVisual();
    }

    private void InvalidateIfOpen()
    {
        if (_openness > 0) InvalidateVisual();
    }

    // There is nothing to see of a scene without elements.
    private bool CanOpen => _viewModel?.Scene.Children.Count > 0;

    // The pointer is there to scroll.
    internal void StayShut()
    {
        if (IsAboutToOpen) _timer.Stop();
    }

    private void SetOpenAfter(bool open, TimeSpan delay)
    {
        _timer.Stop();
        _opensNext = open;
        if (_isOpen == open) return;
        _timer.Interval = delay;
        _timer.Start();
    }

    private void SetOpen(bool open)
    {
        _timer.Stop();
        open &= CanOpen;
        if (_isOpen == open) return;

        _isOpen = open;
        // Another color of an element is no edit of the scene.
        if (open) InvalidatePicture();
        double from = _openness, to = open ? 1 : 0;
        if (UiMotion.IsReduced(this))
        {
            UiMotion.Cancel(this);
            Openness = to;
        }
        else
        {
            UiMotion.Run(this, UiMotion.Normal, progress => Openness = from + ((to - from) * progress));
        }
    }

    // How long the timeline is, in pixels at scale 1.
    private double GetLength()
        => _viewModel is { } viewModel ? Math.Max(1, viewModel.GetContentEnd().TimeToPixel(1)) : 1;

    // How much of it the view can show.
    private double GetSpan(double length)
        => _viewModel is { } viewModel ? Math.Min(length, viewModel.ViewportWidth.Value / viewModel.Options.Value.Scale) : length;

    // The part of the view that has a place here, in pixels at scale 1.
    private (double Start, double End) GetView(double length)
    {
        if (_viewModel is not { } viewModel) return (0, length);

        TimelineOptions options = viewModel.Options.Value;
        double start = Math.Clamp(options.Offset.X / options.Scale, 0, length);
        return (start, Math.Min(length, start + (viewModel.ViewportWidth.Value / options.Scale)));
    }

    // Where the frame, or the line, is. A narrow one is widened, and still goes from one end to the other.
    internal (double Left, double Width) GetFrame()
    {
        double length = GetLength(), width = Bounds.Width;
        (double start, double end) = GetView(length);
        double frame = Math.Min(width, Math.Max(MinFrameWidth, (end - start) / length * width));
        double rest = length - (end - start);
        return (rest > 1e-6 * length ? start / rest * (width - frame) : 0, frame);
    }

    public bool HitTest(Point point)
        => _viewModel is not null && new Rect(Bounds.Size).Contains(point) && (_isOpen || point.Y >= Bounds.Height - LineReach);

    private FramePart FindPart(double x)
    {
        (double left, double width) = GetFrame();
        if (_isOpen && Math.Abs(x - left) <= EdgeReach) return FramePart.Start;
        if (_isOpen && Math.Abs(x - left - width) <= EdgeReach) return FramePart.End;
        return x >= left && x <= left + width ? FramePart.Middle : FramePart.None;
    }

    private void UpdateCursor(double x)
        => Cursor = (_drag?.Part ?? FindPart(x)) switch
        {
            FramePart.Start or FramePart.End => Cursors.SizeWestEast,
            FramePart.Middle => _drag is null ? Cursors.Hand : Cursors.HandGrab,
            _ => Cursors.Arrow,
        };

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        OpenUnder(e);
    }

    // Not while something is dragged over it, which must be seen where it goes.
    private void OpenUnder(PointerEventArgs e)
    {
        PointerPointProperties pressed = e.GetCurrentPoint(this).Properties;
        if (e.Pointer.Type == PointerType.Touch || pressed.IsLeftButtonPressed || pressed.IsRightButtonPressed || pressed.IsMiddleButtonPressed) return;
        if (!_isOpen && CanOpen && !IsAboutToOpen) SetOpenAfter(true, OpenDelay);
        else if (_isOpen) SetOpenAfter(true, TimeSpan.Zero);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (e.Pointer.Type != PointerType.Touch && _drag is null) SetOpenAfter(false, CloseDelay);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_viewModel is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        double x = e.GetPosition(this).X;
        FramePart part = FindPart(x);
        SetOpen(true);
        if (e.ClickCount == 2)
        {
            _toggleWhole?.Invoke(_beforePress ?? _viewModel.Options.Value);
            if (e.Pointer.Type == PointerType.Touch) SetOpenAfter(false, s_touchCloseDelay);
            return;
        }

        _beforePress = _viewModel.Options.Value;
        double length = GetLength();
        if (part == FramePart.None)
        {
            double half = GetSpan(length) / 2;
            ShowAt(_viewModel.Options.Value.Scale, Math.Clamp(x / Bounds.Width * length, half, length - half) - half);
            part = FramePart.Middle;
        }

        (double start, double end) = GetView(length);
        TimelineOptions options = _viewModel.Options.Value;
        double shown = options.Offset.X / options.Scale;
        _drag = new FrameDrag(part, x, shown, shown + (_viewModel.ViewportWidth.Value / options.Scale),
            Bounds.Width - GetFrame().Width, length - (end - start));
        e.Pointer.Capture(this);
        UpdateCursor(x);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        double x = e.GetPosition(this).X;
        if (_drag is not { } drag)
        {
            OpenUnder(e);
            UpdateCursor(x);
            return;
        }

        e.Handled = true;
        double length = GetLength(), moved = x - drag.PressX;
        double time = moved / Bounds.Width * length;
        // What fills the view at the largest scale.
        double shortest = _viewModel!.ViewportWidth.Value / TimelineOptions.MaxScale;
        switch (drag.Part)
        {
            case FramePart.Middle when drag.Free > 0.5:
                // As far as the end, or where it was if that is further.
                double last = Math.Max(drag.Start, length - GetSpan(length));
                ShowAt(_viewModel.Options.Value.Scale, Math.Clamp(drag.Start + (moved / drag.Free * drag.Rest), 0, last));
                break;
            case FramePart.Start:
                double start = Math.Max(0, Math.Min(drag.End - shortest, drag.Start + time));
                Show(start, drag.End - start);
                break;
            case FramePart.End:
                // The edge is where the timeline ends when the view goes on behind that.
                double room = Math.Max(0, drag.End - length);
                double left = room * Math.Clamp(1 + (moved / RoomReach), 0, 1);
                double end = Math.Max(drag.Start + shortest, Math.Min(length, drag.End - room + time) + left);
                Show(drag.Start, end - drag.Start);
                break;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag is null) return;

        e.Handled = true;
        EndDrag();
        e.Pointer.Capture(null);
        UpdateCursor(e.GetPosition(this).X);
        if (e.Pointer.Type == PointerType.Touch) SetOpenAfter(false, s_touchCloseDelay);
        else if (!HitTest(e.GetPosition(this))) SetOpenAfter(false, CloseDelay);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drag is null) return;

        EndDrag();
        SetOpenAfter(false, CloseDelay);
    }

    private void EndDrag() => _drag = null;

    // Shows this part of the timeline, at the scale at which it fills the view.
    private void Show(double start, double span)
    {
        if (_viewModel?.ViewportWidth.Value is > 0 and var width)
            ShowAt(Math.Clamp((float)(width / span), TimelineOptions.MinScale, TimelineOptions.MaxScale), start);
    }

    private void ShowAt(float scale, double start) => _show?.Invoke(scale, start * scale);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_viewModel is not { } viewModel || Bounds.Width <= 0) return;

        (double left, double width) = GetFrame();
        double open = _openness, bottom = Bounds.Height;
        // The line stays where it is while the frame grows around it.
        double thickness = IsPointerOver ? 6 : 3;
        double height = thickness + ((OpenHeight - 3 - thickness) * open);
        var frame = new Rect(left, bottom - (4 - (2.5 * open)) - height, width, height);

        if (open > 0)
        {
            double top = bottom - (LineReach + ((OpenHeight - LineReach) * open));
            var ground = new Rect(0, top, Bounds.Width, bottom - top);
            using (context.PushOpacity(Math.Min(1, open * 2)))
            // The shadow stays off the headers of the layers.
            using (context.PushClip(new Rect(0, top - OpenHeight, Bounds.Width, bottom - top + OpenHeight)))
            {
                context.DrawRectangle(Ground, null, ground, 0, 0, s_shadow);
                if (Divider is { } divider) context.FillRectangle(divider, new Rect(0, top, Bounds.Width, 1));
                using (context.PushClip(ground.Deflate(new Thickness(0, 1, 0, 0))))
                    DrawContent(context, viewModel, frame);
            }
        }

        if (open < 1)
        {
            using (context.PushOpacity(1 - open))
                context.DrawRectangle(Line, null, frame, 3, 3);
        }

        if (open > 0 && Frame is { } brush)
        {
            using (context.PushOpacity(open))
            {
                Rect outline = frame.Deflate(0.75);
                context.DrawRectangle(null, new ImmutablePen(brush.ToImmutable(), 1.5), outline, 5, 5);
                if (frame.Height > 16)
                {
                    foreach (double x in (ReadOnlySpan<double>)[frame.Left + 4, frame.Right - 6])
                        context.DrawRectangle(brush, null, new Rect(x, frame.Top + 8, 2, frame.Height - 16), 1, 1);
                }
            }
        }
    }

    private void DrawContent(DrawingContext context, TimelineTabViewModel viewModel, Rect frame)
    {
        double length = GetLength(), pixel = Bounds.Width / length;
        if (!_isPictureValid || _pictureWidth != Bounds.Width) CreatePicture(viewModel.Scene, pixel);
        foreach ((IBrush brush, Rect rect) in _picture)
            context.FillRectangle(brush, rect);

        // What is out of view is paler.
        using (context.PushOpacity(0.5))
        {
            if (Ground is { } ground)
            {
                if (frame.Left > 0) context.FillRectangle(ground, new Rect(0, 0, frame.Left, Bounds.Height));
                if (frame.Right < Bounds.Width) context.FillRectangle(ground, new Rect(frame.Right, 0, Bounds.Width - frame.Right, Bounds.Height));
            }
        }

        foreach (AgentEditMark mark in _marks?.Marks.Value ?? [])
        {
            var brush = new ImmutableSolidColorBrush(mark.Color);
            foreach (int x in mark.Touched.Keys.Select(element => (int)((element.Range.Start + element.Range.End).TimeToPixel(1) / 2 * pixel)).Distinct())
                context.DrawEllipse(brush, null, new Point(x, 5), 3, 3);
        }

        if (Frame is { } line)
        {
            foreach (SceneMarker marker in viewModel.Scene.Markers)
                context.FillRectangle(line, new Rect((marker.Time.Value.TimeToPixel(1) * pixel) - 0.75, Bounds.Height - 6, 1.5, 6));
        }

        if (Playhead is { } playhead)
            context.FillRectangle(playhead, new Rect((Math.Min(length, viewModel.CurrentTime.Value.TimeToPixel(1)) * pixel) - 0.75, 0, 1.5, Bounds.Height));
    }

    // A stripe for each element in its color, a row for each layer. Elements that are narrower than a pixel share one, so there
    // are never more stripes than there is room for.
    private void CreatePicture(Scene scene, double pixel)
    {
        const double Inset = 5;
        _picture.Clear();
        _isPictureValid = true;
        _pictureWidth = Bounds.Width;
        if (scene.Children.Count == 0) return;

        int layers = scene.Children.Max(element => element.ZIndex.Value) + 1;
        double row = Math.Min(4.6, (OpenHeight - (2 * Inset)) / layers);
        double top = (OpenHeight - (row * layers)) / 2;
        double gap = row > 2.4 ? 1 : row > 1.4 ? 0.4 : 0;
        var taken = new HashSet<(int, int)>();
        var brushes = new Dictionary<AvaColor, IBrush>();
        foreach (Element element in scene.Children)
        {
            TimeRange range = element.Range;
            double x = range.Start.TimeToPixel(1) * pixel, width = (range.Duration.TimeToPixel(1) * pixel) - (row > 2 ? 0.8 : 0);
            double y = top + (element.ZIndex.Value * row);
            if (width <= 1 && !taken.Add(((int)x, (int)y))) continue;

            AvaColor color = element.AccentColor.Value.ToAvaColor();
            if (!brushes.TryGetValue(color, out IBrush? brush)) brushes.Add(color, brush = new ImmutableSolidColorBrush(color));
            _picture.Add((brush, new Rect(x, y, Math.Max(1, width), Math.Max(1, row - gap))));
        }
    }
}
