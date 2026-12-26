using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The markers of a clip as small pins along its top edge, each at its time from the clip's start and in its own color.
// Only the pins take the pointer, so a press anywhere else on the clip stays the clip's. A marker past the clip's end,
// as after a trim, is kept but not drawn.
public sealed class ElementMarkerStrip : Control, ICustomHitTest
{
    public static readonly StyledProperty<Element?> ElementProperty = AvaloniaProperty.Register<
        ElementMarkerStrip,
        Element?
    >(nameof(Element));

    public static readonly StyledProperty<float> ScaleProperty = AvaloniaProperty.Register<ElementMarkerStrip, float>(
        nameof(Scale),
        1
    );

    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<
        ElementMarkerStrip,
        IBrush?
    >(nameof(Stroke));

    internal const double PinWidth = 7;
    internal const double PinHeight = 9;

    // How far around a pin a press still takes it.
    private const double Reach = 2;

    private readonly Dictionary<ElementMarker, IDisposable> _markerSubscriptions = new(
        ReferenceEqualityComparer.Instance
    );
    private Element? _subscribed;
    private ElementMarker? _hovered;
    private Pen? _pen;

    static ElementMarkerStrip()
    {
        AffectsRender<ElementMarkerStrip>(ScaleProperty, StrokeProperty);
    }

    public Element? Element
    {
        get => GetValue(ElementProperty);
        set => SetValue(ElementProperty, value);
    }

    public float Scale
    {
        get => GetValue(ScaleProperty);
        set => SetValue(ScaleProperty, value);
    }

    // A ring around each pin, which keeps it apart from the thumbnails or waveform under it.
    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    // The markers drawn, each with the center of its pin from the clip's left edge. A pin on an edge is drawn whole, just
    // inside it.
    internal IEnumerable<(ElementMarker Marker, double X)> Layout()
    {
        if (Element is not { } element)
            yield break;

        double width = Bounds.Width;
        if (width < PinWidth)
            yield break;

        foreach (ElementMarker marker in element.Markers)
        {
            double x = marker.Time.Value.TimeToPixel(Scale);
            if (x < -0.5 || x > width + 0.5)
                continue;

            yield return (marker, Math.Clamp(x, PinWidth / 2, width - PinWidth / 2));
        }
    }

    // The marker whose pin is under point, the one drawn on top where pins overlap.
    public ElementMarker? HitTestMarker(Point point)
    {
        ElementMarker? hit = null;
        foreach ((ElementMarker marker, double x) in Layout())
        {
            if (PinBounds(x).Inflate(Reach).Contains(point))
                hit = marker;
        }

        return hit;
    }

    // The pin of marker, or null when it is not drawn.
    public Rect? GetPinBounds(ElementMarker marker)
    {
        foreach ((ElementMarker drawn, double x) in Layout())
        {
            if (ReferenceEquals(drawn, marker))
                return PinBounds(x);
        }

        return null;
    }

    bool ICustomHitTest.HitTest(Point point) => HitTestMarker(point) is not null;

    private static Rect PinBounds(double x) => new(x - PinWidth / 2, 0, PinWidth, PinHeight);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ElementProperty && VisualRoot is not null)
        {
            Subscribe(change.GetNewValue<Element?>());
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe(Element);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Subscribe(null);
    }

    protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        SetHovered(HitTestMarker(e.GetPosition(this)));
    }

    protected override void OnPointerExited(Avalonia.Input.PointerEventArgs e)
    {
        base.OnPointerExited(e);
        // A press captures the pointer to the strip, which reads as leaving it until the release.
        if (e.Pointer.Captured is null)
            SetHovered(null);
    }

    private void SetHovered(ElementMarker? marker)
    {
        if (ReferenceEquals(_hovered, marker))
            return;

        _hovered = marker;
        ToolTip.SetTip(this, marker is not null && Element is { } element ? Describe(marker, element) : null);
        InvalidateVisual();
    }

    // The marker's name, what it is on and its note, a line each.
    internal static string Describe(ElementMarker marker, Element element)
    {
        var text = new StringBuilder(marker.Name.Value);
        if (MarkerEditing.DescribeTarget(marker, element) is { } target)
        {
            if (text.Length > 0)
                text.AppendLine();
            text.Append(target);
        }

        if (!string.IsNullOrWhiteSpace(marker.Note.Value))
        {
            if (text.Length > 0)
                text.AppendLine();
            text.Append(marker.Note.Value);
        }

        return text.ToString();
    }

    private void Subscribe(Element? element)
    {
        if (ReferenceEquals(_subscribed, element))
            return;

        if (_subscribed is not null)
        {
            ((INotifyCollectionChanged)_subscribed.Markers).CollectionChanged -= OnMarkersChanged;
            foreach (IDisposable subscription in _markerSubscriptions.Values)
                subscription.Dispose();
            _markerSubscriptions.Clear();
        }

        _subscribed = element;
        _hovered = null;
        if (element is not null)
        {
            ((INotifyCollectionChanged)element.Markers).CollectionChanged += OnMarkersChanged;
            foreach (ElementMarker marker in element.Markers)
                SubscribeMarker(marker);
        }

        InvalidateVisual();
    }

    private void OnMarkersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (IDisposable subscription in _markerSubscriptions.Values)
                subscription.Dispose();
            _markerSubscriptions.Clear();
        }
        else if (e.OldItems is not null)
        {
            foreach (ElementMarker marker in e.OldItems.OfType<ElementMarker>())
            {
                if (_markerSubscriptions.Remove(marker, out IDisposable? subscription))
                    subscription.Dispose();
            }
        }

        foreach (ElementMarker marker in (IEnumerable<ElementMarker>?)_subscribed?.Markers ?? [])
            SubscribeMarker(marker);

        if (_hovered is not null && _subscribed?.Markers.Contains(_hovered) != true)
            SetHovered(null);

        InvalidateVisual();
    }

    private void SubscribeMarker(ElementMarker marker)
    {
        if (_markerSubscriptions.ContainsKey(marker))
            return;

        // What Render draws and the tip shows.
        _markerSubscriptions[marker] = new CompositeDisposable(
            marker.Time.GetObservable().Subscribe(_ => OnMarkerChanged(marker)),
            marker.Color.GetObservable().Subscribe(_ => OnMarkerChanged(marker)),
            marker.Name.GetObservable().Subscribe(_ => OnMarkerChanged(marker)),
            marker.Note.GetObservable().Subscribe(_ => OnMarkerChanged(marker))
        );
    }

    private void OnMarkerChanged(ElementMarker marker)
    {
        if (ReferenceEquals(marker, _hovered) && Element is { } element)
            ToolTip.SetTip(this, Describe(marker, element));

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        Pen? ring = GetRingPen();
        foreach ((ElementMarker marker, double x) in Layout())
        {
            Geometry pin = CreatePin(x, ReferenceEquals(marker, _hovered) ? 1 : 0);
            // A pen two pixels wide, half of which the fill then covers, rings the pin without making it smaller.
            if (ring is not null)
                context.DrawGeometry(null, ring, pin);
            context.DrawGeometry(new ImmutableSolidColorBrush(marker.Color.Value.ToAvaColor()), null, pin);
        }
    }

    // A pentagon pointing down at the marker's time, as the ruler draws a scene's markers; grow widens it while hovered.
    private static StreamGeometry CreatePin(double x, double grow)
    {
        double half = PinWidth / 2 + grow;
        double shoulder = PinHeight * 0.55;
        double tip = PinHeight + grow;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext figure = geometry.Open())
        {
            figure.BeginFigure(new Point(x - half, 0), true);
            figure.LineTo(new Point(x + half, 0));
            figure.LineTo(new Point(x + half, shoulder));
            figure.LineTo(new Point(x, tip));
            figure.LineTo(new Point(x - half, shoulder));
            figure.EndFigure(true);
        }

        return geometry;
    }

    private Pen? GetRingPen()
    {
        if (Stroke is not { } stroke)
            return null;
        if (_pen is null || !ReferenceEquals(_pen.Brush, stroke))
            _pen = new Pen(stroke, 2, lineJoin: PenLineJoin.Miter);
        return _pen;
    }
}
