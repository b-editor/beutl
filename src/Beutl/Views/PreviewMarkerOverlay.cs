using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// The scene's markers pinned to points of the frame, drawn as pins over the preview while it shows their frame and is not
// playing. Like the guides, the layer is the player view's alone, so a pin never reaches a rendered frame, the
// presentation window or an export. It takes no pointer input itself: the player view hit-tests the pins.
internal sealed partial class PreviewMarkerOverlay : Control
{
    // In screen pixels, which the drawing divides by the zoom.
    internal const double HeadRadius = 7;
    private const double StemLength = 9;
    private const double OutlineThickness = 1.5;
    private const double LabelSize = 11;
    private const double LabelPadding = 4;
    private const double LabelGap = 4;

    // How far around a pin's head a press still takes it.
    private const double Reach = 3;

    private static readonly Typeface s_labelTypeface = new(FontFamily.Default);
    private static readonly IImmutableSolidColorBrush s_outline = new ImmutableSolidColorBrush(
        Color.FromArgb(0xD0, 0, 0, 0)
    );
    private static readonly IImmutableSolidColorBrush s_dot = new ImmutableSolidColorBrush(
        Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)
    );
    private static readonly IImmutableSolidColorBrush s_labelBackground = new ImmutableSolidColorBrush(
        Color.FromArgb(0xB4, 0x10, 0x10, 0x10)
    );

    private readonly Dictionary<SceneMarker, IDisposable> _markerSubscriptions = new(
        ReferenceEqualityComparer.Instance
    );
    private PlayerViewModel? _player;
    private Scene? _scene;
    private SceneMarker[] _shown = [];

    static PreviewMarkerOverlay()
    {
        AffectsRender<PreviewMarkerOverlay>(ZoomProperty);
    }

    public PreviewMarkerOverlay()
    {
        IsHitTestVisible = false;
    }

    // The preview's zoom, which the pins divide out to keep their size on screen.
    [GeneratedStyledProperty(DefaultValue = 1.0)]
    public partial double Zoom { get; set; }

    // The pinned markers on the frame shown, in the order they are drawn.
    internal IReadOnlyList<SceneMarker> ShownMarkers => _shown;

    // Follows the player's scene, frame and playback. Disposing stops it and clears the pins.
    internal IDisposable Attach(PlayerViewModel player)
    {
        _player = player;
        _scene = player.Scene;
        var subscriptions = new CompositeDisposable();
        if (_scene is { } scene)
        {
            var markers = (INotifyCollectionChanged)scene.Markers;
            markers.CollectionChanged += OnMarkersChanged;
            subscriptions.Add(Disposable.Create(() => markers.CollectionChanged -= OnMarkersChanged));
            foreach (SceneMarker marker in scene.Markers)
                SubscribeMarker(marker);
            scene
                .FrameSize.GetObservable()
                .Skip(1)
                .ObserveOnUIDispatcher()
                .Subscribe(_ => Refresh(redraw: true))
                .AddTo(subscriptions);
        }

        // Playback moves the frame every tick, which changes the pins only when one comes or goes.
        player.CurrentFrame.ObserveOnUIDispatcher().Subscribe(_ => Refresh()).AddTo(subscriptions);
        player.IsPlaying.ObserveOnUIDispatcher().Subscribe(_ => Refresh()).AddTo(subscriptions);
        player.FrameRate.ObserveOnUIDispatcher().Subscribe(_ => Refresh()).AddTo(subscriptions);
        subscriptions.Add(
            Disposable.Create(() =>
            {
                foreach (IDisposable subscription in _markerSubscriptions.Values)
                    subscription.Dispose();
                _markerSubscriptions.Clear();
                _player = null;
                _scene = null;
                Refresh(redraw: true);
            })
        );
        Refresh(redraw: true);
        return subscriptions;
    }

    private void OnMarkersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null || e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (
                SceneMarker gone in _markerSubscriptions
                    .Keys.Where(marker => _scene?.Markers.Contains(marker) != true)
                    .ToArray()
            )
            {
                if (_markerSubscriptions.Remove(gone, out IDisposable? subscription))
                    subscription.Dispose();
            }
        }

        foreach (SceneMarker marker in (IEnumerable<SceneMarker>?)_scene?.Markers ?? [])
            SubscribeMarker(marker);

        Refresh();
    }

    private void SubscribeMarker(SceneMarker marker)
    {
        if (_markerSubscriptions.ContainsKey(marker))
            return;

        // What decides whether a pin shows, and what it draws.
        _markerSubscriptions[marker] = new CompositeDisposable(
            marker.Position.GetObservable().Skip(1).Subscribe(_ => Refresh(redraw: true)),
            marker.Time.GetObservable().Skip(1).Subscribe(_ => Refresh(redraw: true)),
            marker.Color.GetObservable().Skip(1).Subscribe(_ => Refresh(redraw: true)),
            marker.Name.GetObservable().Skip(1).Subscribe(_ => Refresh(redraw: true))
        );
    }

    // Works out the pins of the frame shown again, and draws them when they changed or redraw is true. An HDR preview
    // records the layers over its frame again for every draw, so a frame that brings no pin and takes none draws nothing.
    internal void Refresh(bool redraw = false)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Refresh(redraw));
            return;
        }

        SceneMarker[] shown =
            _player is { IsPlaying.Value: false } player && _scene is { } scene
                ? FindShown(scene, player.CurrentFrame.Value, player.FrameRate.Value)
                : [];
        if (!redraw && shown.AsSpan().SequenceEqual(_shown))
            return;

        _shown = shown;
        HdrOverlay.InvalidateVisual(this);
    }

    // The pinned markers on the frame of time, a marker within a tick of a frame counting as that frame.
    internal static SceneMarker[] FindShown(Scene scene, MediaTime time, Rational rate)
    {
        MediaTime frame = time.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        return
        [
            .. scene.Markers.Where(marker =>
                marker.IsPinned && marker.Time.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero) == frame
            ),
        ];
    }

    // The point of the frame, in the scene's pixels, at point of the overlay, which has the image's size.
    internal Point? ToFrame(Point point) =>
        FrameScale() is { } scale ? new Point(point.X / scale, point.Y / scale) : null;

    // The point of the overlay at the marker's point of the frame.
    internal Point? ToOverlay(SceneMarker marker) =>
        marker.Position.Value is { } position && FrameScale() is { } scale
            ? new Point(position.X * scale, position.Y * scale)
            : null;

    private double? FrameScale()
    {
        if (_scene is not { } scene)
            return null;
        int frameWidth = scene.FrameSize.Value.Width;
        return frameWidth > 0 && Bounds.Width > 0 ? Bounds.Width / frameWidth : null;
    }

    private double Unit => Zoom > 0 ? 1 / Zoom : 1;

    // The center of the pin's head, above the point it marks.
    private Point HeadCenter(Point tip) => new(tip.X, tip.Y - (StemLength + HeadRadius) * Unit);

    // The pin under point of the overlay, the one drawn last where pins overlap.
    internal SceneMarker? HitTest(Point point)
    {
        SceneMarker? hit = null;
        double reach = (HeadRadius + Reach) * Unit;
        foreach (SceneMarker marker in _shown)
        {
            if (ToOverlay(marker) is not { } tip)
                continue;

            Point head = HeadCenter(tip);
            double dx = point.X - head.X;
            double dy = point.Y - head.Y;
            bool onHead = dx * dx + dy * dy <= reach * reach;
            bool onStem =
                Math.Abs(point.X - tip.X) <= reach / 2 && point.Y <= tip.Y + Reach * Unit && point.Y >= head.Y;
            if (onHead || onStem)
                hit = marker;
        }

        return hit;
    }

    // The head of the marker's pin in the overlay, where its editor opens; null while it is not shown.
    internal Rect? GetHeadBounds(SceneMarker marker)
    {
        if (!_shown.Contains(marker) || ToOverlay(marker) is not { } tip)
            return null;

        Point head = HeadCenter(tip);
        double radius = HeadRadius * Unit;
        return new Rect(head.X - radius, head.Y - radius, radius * 2, radius * 2);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_shown.Length == 0)
            return;

        double unit = Unit;
        var outline = new ImmutablePen(s_outline, OutlineThickness * unit, lineJoin: PenLineJoin.Round);
        foreach (SceneMarker marker in _shown)
        {
            if (ToOverlay(marker) is not { } tip)
                continue;

            var fill = new ImmutableSolidColorBrush(marker.Color.Value.ToAvaColor());
            Point head = HeadCenter(tip);
            double radius = HeadRadius * unit;
            Geometry pin = CreatePin(tip, head, radius);
            context.DrawGeometry(fill, outline, pin);
            context.DrawEllipse(s_dot, null, head, radius * 0.36, radius * 0.36);
            DrawLabel(context, marker.Name.Value, new Point(head.X + radius + LabelGap * unit, head.Y), unit);
        }
    }

    // A round head over a stem that tapers to the marked point.
    private static StreamGeometry CreatePin(Point tip, Point head, double radius)
    {
        // Where the stem's sides meet the head, at a quarter turn either side of straight down.
        double side = radius * Math.Sin(Math.PI / 4);
        var geometry = new StreamGeometry();
        using (StreamGeometryContext figure = geometry.Open())
        {
            figure.BeginFigure(tip, true);
            figure.LineTo(new Point(head.X - side, head.Y + side));
            figure.ArcTo(
                new Point(head.X + side, head.Y + side),
                new Size(radius, radius),
                0,
                true,
                SweepDirection.Clockwise
            );
            figure.EndFigure(true);
        }

        return geometry;
    }

    private static void DrawLabel(DrawingContext context, string text, Point origin, double unit)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        var layout = new FormattedText(
            text,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            s_labelTypeface,
            LabelSize * unit,
            Brushes.White
        );
        double padding = LabelPadding * unit;
        var chip = new Rect(
            origin.X,
            origin.Y - layout.Height / 2 - padding / 2,
            layout.Width + padding * 2,
            layout.Height + padding
        );
        context.DrawRectangle(s_labelBackground, null, chip, 3 * unit, 3 * unit);
        context.DrawText(layout, new Point(chip.X + padding, chip.Y + padding / 2));
    }
}
