using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Clipping;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using TimeRange = Beutl.Media.TimeRange;

namespace Beutl.Editor.Components.Views;

/// <summary>
/// The ruler of a timeline. The times and their ticks are on its middle line. While the scene has markers they are on
/// its upper line, above the tags of the markers. The cached frames are along its bottom edge.
/// </summary>
public sealed partial class TimelineScale : TimelineBarsControl
{
    private const double TextOffset = 7;
    // The room between a time and the next tick. A tick that is nearer, or under the time, is left out.
    private const double TextGap = 4;
    // The ticks at a time, halfway to the next, and in between.
    private const double TextTickHeight = 15;
    private const double HalfTickHeight = 9;
    private const double TickHeight = 5;
    // The middle of the times above the tags of the markers.
    private const double UpperLine = 9;
    private const double MarkerTop = 18;
    private const double MarkerHeight = 16;
    // The line at the time of a marker, and the tag of one without a name or without the room for it.
    private const double MarkerLineWidth = 2;
    private const double BareMarkerWidth = 8;
    // How near the time of a marker a press still takes it.
    private const double MarkerReach = 6;
    // The marks of clipping along the lower edge, and how near the pointer takes one.
    private const double ClippingHeight = 4;
    private const double ClippingReachX = 3;
    private const double ClippingReachY = 10;
    // The name in a tag, from its line and from its end, and the least room that it takes.
    private const double MarkerNameLeft = 7;
    private const double MarkerNameRight = 5;
    private const double MinMarkerNameWidth = 20;

    private static readonly Typeface s_typeface = new(FontFamily.Default);
    // The handle of the start is the right half of the one at the present time, and that of the end the left half.
    internal static readonly Geometry StartHandle =
        Geometry.Parse("M 0,0 L 3.5,0 A 1.5,1.5 0 0 1 5,1.5 L 5,8.5 L 0,14 Z");
    internal static readonly Geometry Playhead =
        Geometry.Parse("M -3.5,0 L 3.5,0 A 1.5,1.5 0 0 1 5,1.5 L 5,8.5 L 0,14 L -5,8.5 L -5,1.5 A 1.5,1.5 0 0 1 -3.5,0 Z");
    private ImmutablePen? _tickPen;
    private TimeRulerTicks? _ticks;
    private static readonly ImmutablePen s_notePen = new(new ImmutableSolidColorBrush(AgentReviewSession.MarkColor), 2);
    private static readonly IImmutableSolidColorBrush s_noteFill = new ImmutableSolidColorBrush(AgentReviewSession.MarkColor, 0.35);
    private INotifyCollectionChanged? _trackedMarkers;
    private FrameSelectionRange? _frameSelection;
    private CacheBlock? _targetedCache;
    private IReadOnlyList<TimelineNoteRange> _noteRanges = [];
    private IReadOnlyList<TimeRange> _turnRanges = [];
    private int _currentTurnRange;
    private IReadOnlyList<ClippingRange> _clippings = [];
    private readonly Dictionary<SceneMarker, IDisposable> _markerSubscriptions = new();
    // The ruler is drawn again on every frame of playback, since it draws the seek bar, while its texts stay the same.
    private readonly TextLayoutCache _tickLabels = new(12);
    private readonly TextLayoutCache _markerLabels = new(12);
    private readonly TextLayoutCache _noteLabels = new(9);
    private readonly Dictionary<(Avalonia.Media.Color Color, double Opacity), ImmutableSolidColorBrush> _markerBrushes = [];
    // The markers in the order of their times, and the tags of those in view as they were drawn last.
    private SceneMarker[]? _sortedMarkers;
    private readonly List<MarkerTag> _markerTags = [];
    private SceneMarker? _hoveredMarker;
    // How far the times have made room for the tags of the markers: 0 on the middle line, 1 on the upper line.
    private double _markerRoom;
    private bool _hasMarkers;

    static TimelineScale()
    {
        AffectsRender<TimelineScale>(
            ScaleProperty,
            OffsetProperty,
            BufferStartProperty,
            BufferEndProperty,
            CacheBlocksProperty,
            ScaleBrushProperty,
            PartScaleBrushProperty,
            TickBrushProperty,
            CacheBlockBrushProperty,
            BufferBrushProperty,
            ClippingBrushProperty,
            MarkersProperty,
            MarkerLabelBackgroundProperty,
            MarkerLabelForegroundProperty,
            FrameRateProperty,
            TimeDisplayFormatProperty);
    }

    public TimelineScale()
    {
        ClipToBounds = true;
    }

    [GeneratedDirectProperty(UnsetValue = 1)]
    public partial float Scale { get; set; } = 1;

    [GeneratedDirectProperty]
    public partial Vector Offset { get; set; }

    [GeneratedStyledProperty]
    public partial double BufferStart { get; set; }

    [GeneratedStyledProperty]
    public partial double BufferEnd { get; set; }

    [GeneratedStyledProperty]
    public partial CacheBlock[]? CacheBlocks { get; set; }

    /// <summary>Gets or sets the brush of the times.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? ScaleBrush { get; set; }

    /// <summary>Gets or sets the brush of what is written between two seconds.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? PartScaleBrush { get; set; }

    /// <summary>Gets or sets the brush of the ticks.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? TickBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? CacheBlockBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? BufferBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IEnumerable? Markers { get; set; }

    /// <summary>Gets or sets the brush under the color of a marker's tag, which is the ground of the ruler.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? MarkerLabelBackground { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? MarkerLabelForeground { get; set; }

    /// <summary>Gets or sets the rate that the ruler's timecodes and frame numbers count frames at. It must be positive.</summary>
    [GeneratedStyledProperty(AddOwnerFrom = typeof(PlayerSeekBar))]
    public partial Rational FrameRate { get; set; }

    /// <summary>Gets or sets how the ruler writes the times of its ticks.</summary>
    [GeneratedStyledProperty(AddOwnerFrom = typeof(PlayerSeekBar))]
    public partial TimeDisplayFormat TimeDisplayFormat { get; set; }

    /// <summary>Gets or sets the brush of what is played of a turn of an agent.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? TurnBrush { get; set; }

    /// <summary>Gets or sets the brush of where the sound of the scene is over 0 dB.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? ClippingBrush { get; set; }

    // The layouts made for the ruler's texts so far; tests check that a render that only moves the seek bar makes none.
    internal int LabelLayoutsMade => _tickLabels.Made + _markerLabels.Made;

    internal IReadOnlyList<MarkerTag> MarkerTags => _markerTags;

    /// <summary>Gets the middle of the times, from the top of the ruler.</summary>
    internal double TimesMiddle
    {
        get
        {
            double middle = Bounds.Height / 2;
            return middle + ((UpperLine - middle) * _markerRoom);
        }
    }

    internal void SetFrameSelection(FrameSelectionRange? selection)
    {
        _frameSelection = selection;
        InvalidateVisual();
    }

    // Of the line of the cached frames, the part in the range is thicker.
    internal void SetTargetedCache(CacheBlock? range)
    {
        _targetedCache = range;
        InvalidateVisual();
    }

    internal void SetNoteRanges(IReadOnlyList<TimelineNoteRange> ranges)
    {
        if (_noteRanges.SequenceEqual(ranges)) return;
        _noteRanges = ranges;
        InvalidateVisual();
    }

    internal IReadOnlyList<TimelineNoteRange> NoteRanges => _noteRanges;

    // The stretches that a turn of an agent changed, while they are played, and which of them it is.
    internal void SetTurnRanges(IReadOnlyList<TimeRange> ranges, int current)
    {
        if (_currentTurnRange == current && _turnRanges.SequenceEqual(ranges)) return;
        _turnRanges = ranges;
        _currentTurnRange = current;
        InvalidateVisual();
    }

    // Where the mix of the scene is over 0 dB, in order.
    internal void SetClippings(IReadOnlyList<ClippingRange> ranges)
    {
        if (_clippings.SequenceEqual(ranges)) return;
        _clippings = ranges;
        InvalidateVisual();
    }

    internal IReadOnlyList<ClippingRange> Clippings => _clippings;

    // The mark at a point of the ruler, whose x is from the start of the timeline.
    internal ClippingRange? HitTestClipping(double x, double y)
    {
        if (y < Bounds.Height - ClippingReachY || y > Bounds.Height) return null;

        foreach (ClippingRange range in _clippings)
        {
            (double left, double right) = PlaceClipping(range);
            if (x >= left - ClippingReachX && x <= right + ClippingReachX) return range;
        }

        return null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ScaleBrushProperty || change.Property == PartScaleBrushProperty)
        {
            _tickLabels.Clear();
            _markerLabels.Clear();
        }
        else if (change.Property == TickBrushProperty)
        {
            _tickPen = null;
        }
        else if (change.Property == ScaleProperty || change.Property == FrameRateProperty
                 || change.Property == TimeDisplayFormatProperty)
        {
            _ticks = null;
        }
        else if (change.Property == MarkerLabelForegroundProperty)
        {
            _markerLabels.Clear();
        }
        else if (change.Property == MarkersProperty)
        {
            _sortedMarkers = null;
            DetachMarkers();
            if (this.IsAttachedToVisualTree())
                AttachMarkers(change.NewValue as IEnumerable);
            UpdateMarkerRoom(animate: false);
        }
    }

    // The scene's markers outlive this scale, which a replaced dock layout leaves behind. A scale that kept listening
    // to them would stay in memory with the whole layout it was in, so it listens only while it is shown.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DetachMarkers();
        AttachMarkers(Markers);
        UpdateMarkerRoom(animate: false);
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachMarkers();
        _tickLabels.Clear();
        _markerLabels.Clear();
        _noteLabels.Clear();
        _markerBrushes.Clear();
    }

    private void AttachMarkers(IEnumerable? markers)
    {
        _sortedMarkers = null;
        if (markers is INotifyCollectionChanged ncc)
        {
            _trackedMarkers = ncc;
            ncc.CollectionChanged += OnMarkersCollectionChanged;
        }

        if (markers != null)
        {
            foreach (object? item in markers)
            {
                if (item is SceneMarker marker)
                {
                    SubscribeMarker(marker);
                }
            }
        }
    }

    private void DetachMarkers()
    {
        if (_trackedMarkers != null)
        {
            _trackedMarkers.CollectionChanged -= OnMarkersCollectionChanged;
            _trackedMarkers = null;
        }

        foreach (var sub in _markerSubscriptions.Values)
        {
            sub.Dispose();
        }

        _markerSubscriptions.Clear();
    }

    private void OnMarkersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _sortedMarkers = null;
        if (e.OldItems != null)
        {
            foreach (object? item in e.OldItems)
            {
                if (item is SceneMarker marker
                    && _markerSubscriptions.Remove(marker, out IDisposable? sub))
                {
                    sub.Dispose();
                }
            }
        }

        if (e.NewItems != null)
        {
            foreach (object? item in e.NewItems)
            {
                if (item is SceneMarker marker)
                {
                    SubscribeMarker(marker);
                }
            }
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var sub in _markerSubscriptions.Values)
            {
                sub.Dispose();
            }

            _markerSubscriptions.Clear();
        }

        UpdateMarkerRoom(animate: true);
        InvalidateVisual();
    }

    // The first marker moves the times up to make room for its tag, and without the last one they come back.
    private void UpdateMarkerRoom(bool animate)
    {
        bool hasMarkers = Markers?.OfType<SceneMarker>().Any() == true;
        if (animate && hasMarkers == _hasMarkers) return;

        _hasMarkers = hasMarkers;
        double from = _markerRoom;
        double to = hasMarkers ? 1 : 0;
        UiMotion.Run(this, animate && UiMotion.CanMove(this) ? UiMotion.Normal : TimeSpan.Zero, progress =>
        {
            _markerRoom = from + ((to - from) * progress);
            InvalidateVisual();
        });
    }

    private void SubscribeMarker(SceneMarker marker)
    {
        if (_markerSubscriptions.ContainsKey(marker)) return;

        // The values DrawMarkers draws.
        _markerSubscriptions[marker] = new CompositeDisposable(
            marker.Time.GetObservable().Subscribe(_ =>
            {
                _sortedMarkers = null;
                InvalidateVisual();
            }),
            marker.Color.GetObservable().Subscribe(_ => InvalidateVisual()),
            marker.Name.GetObservable().Subscribe(_ => InvalidateVisual()));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double height = Bounds.Height;
        var viewport = new Rect(new Point(Offset.X, 0), Bounds.Size);
        using (context.PushTransform(Matrix.CreateTranslation(-viewport.X, 0)))
        {
            context.FillRectangle(Brushes.Transparent, viewport);
            if (_frameSelection is { } selection)
            {
                double left = selection.Start.TimeToPixel(Scale);
                double right = selection.End.TimeToPixel(Scale);
                var bounds = new Rect(left, 0, right - left, height);
                context.DrawRectangle(TimelineSharedObject.SelectionFillBrush, TimelineSharedObject.SelectionPen, bounds);
            }
            foreach (TimelineNoteRange range in _noteRanges)
                context.DrawRectangle(s_noteFill, null, NoteBounds(range, height));
            DrawTicks(context, viewport);
            DrawBufferAndCacheBlocks(context, viewport);
            DrawClippings(context, viewport);
            DrawTurnRanges(context, height);
            DrawBars(context, height);
            DrawRangeHandles(context);
            // The tags of the first markers appear while the times make room for them.
            using (context.PushOpacity(_markerRoom))
                DrawMarkers(context, viewport);
            DrawNoteRanges(context, height);
            DrawPlayhead(context);
        }

        _tickLabels.EndRender();
        _markerLabels.EndRender();
    }

    // Over the line of the frames that are kept, which stays visible beside the marks.
    private void DrawClippings(DrawingContext context, Rect viewport)
    {
        double drawnTo = double.NegativeInfinity;
        foreach (ClippingRange range in _clippings)
        {
            (double left, double right) = PlaceClipping(range);
            left = Math.Max(left, drawnTo);
            if (right <= left || right <= viewport.Left) continue;
            if (left >= viewport.Right) break;

            context.FillRectangle(ClippingBrush ?? Brushes.Red, new Rect(left, viewport.Height - ClippingHeight, right - left, ClippingHeight));
            drawnTo = right;
        }
    }

    // Wide enough to be seen at any zoom.
    private (double Left, double Right) PlaceClipping(ClippingRange range)
    {
        double left = range.Start.TimeToPixel(Scale);
        return (left, Math.Max(range.End.TimeToPixel(Scale), left + 1.5));
    }

    // On the lower edge, where the frames that are kept have their line, which means nothing for what is played meanwhile.
    private void DrawTurnRanges(DrawingContext context, double height)
    {
        for (int i = 0; i < _turnRanges.Count; i++)
        {
            using (context.PushOpacity(i == _currentTurnRange ? 1 : 0.5))
            {
                context.DrawRectangle(TurnBrush, null, new Rect(
                    _turnRanges[i].Start.TimeToPixel(Scale), height - 3, _turnRanges[i].Duration.TimeToPixel(Scale), 3), 1.5, 1.5);
            }
        }
    }

    private Rect NoteBounds(TimelineNoteRange range, double height)
    {
        double left = range.Start.TimeToPixel(Scale);
        return new Rect(left, 0, range.End.TimeToPixel(Scale) - left, height);
    }

    // The ends and the number of each range, over the ticks and the markers.
    private void DrawNoteRanges(DrawingContext context, double height)
    {
        const double radius = 7;
        foreach (TimelineNoteRange range in _noteRanges)
        {
            Rect bounds = NoteBounds(range, height);
            context.DrawLine(s_notePen, bounds.TopLeft, bounds.BottomLeft);
            context.DrawLine(s_notePen, bounds.TopRight, bounds.BottomRight);
            var center = new Point(bounds.X + radius, radius);
            context.DrawEllipse(s_notePen.Brush, null, center, radius, radius);
            TextLayout text = _noteLabels.Get(range.Number.ToString(CultureInfo.InvariantCulture), Brushes.White);
            text.Draw(context, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
        }
        _noteLabels.EndRender();
    }

    private void DrawTicks(DrawingContext context, Rect viewport)
    {
        _tickPen ??= new ImmutablePen(TickBrush?.ToImmutable(), 1);
        TimeRulerTicks ticks = _ticks ??= TimeRulerTicks.Create(FrameNumberHelper.SecondWidth * Scale, FrameRate, TimeDisplayFormat);
        double middle = TimesMiddle;
        double textEnd = double.NegativeInfinity;
        // A text that begins before the view reaches into it.
        long index = ticks.GetIndexBefore(Math.Max(0, viewport.X - TimeRulerTicks.MinTextDistance).PixelToTime(Scale));
        for (; ; index++)
        {
            double x = ticks.GetTime(index).TimeToPixel(Scale);
            if (x >= viewport.Right) break;

            double tick = ticks.IsHalfway(index) ? HalfTickHeight : TickHeight;
            if (ticks.GetText(index, out bool isPart) is { } label)
            {
                TextLayout text = _tickLabels.Get(label, isPart ? PartScaleBrush ?? ScaleBrush : ScaleBrush);
                text.Draw(context, new(x + TextOffset, middle - (text.Height / 2)));
                textEnd = x + TextOffset + text.Width + TextGap;
                tick = TextTickHeight;
            }
            else if (x < textEnd)
            {
                continue;
            }

            if (x < viewport.X) continue;

            // On whole pixels of the view, so that all ticks look alike. The middle of a digit is half a pixel below that of
            // its line.
            double line = Math.Floor(x - viewport.X) + viewport.X + 0.5;
            double top = middle + 0.5 - (tick / 2);
            context.DrawLine(_tickPen, new(line, top), new(line, top + tick));
        }
    }

    // The top of the line at the present time, which is easier to find than the line among the ticks.
    private void DrawPlayhead(DrawingContext context)
    {
        if (SeekBarBrush?.ToImmutable() is not { } brush) return;

        using (context.PushTransform(Matrix.CreateTranslation(SeekBarMargin.Left, 0)))
            context.DrawGeometry(brush, null, Playhead);
    }

    private void DrawBufferAndCacheBlocks(DrawingContext context, Rect viewport)
    {
        double height = viewport.Height;
        if (BufferEnd != BufferStart)
        {
            context.DrawRectangle(
                BufferBrush, null,
                new RoundedRect(new Rect(BufferStart, height - 3, BufferEnd - BufferStart, 3)));
        }

        if (CacheBlocks != null)
        {
            MediaTime left = viewport.X.PixelToTime(Scale);
            MediaTime right = viewport.Right.PixelToTime(Scale);

            foreach (CacheBlock item in CacheBlocks)
            {
                MediaTime end = item.Start + item.Length;
                if (end < left || item.Start > right)
                {
                    continue;
                }

                DrawCacheLine(context, item.Start, end, height, 3);
                if (_targetedCache is not { } target) continue;

                MediaTime targetEnd = target.Start + target.Length;
                MediaTime from = item.Start < target.Start ? target.Start : item.Start;
                MediaTime to = end < targetEnd ? end : targetEnd;
                if (from < to) DrawCacheLine(context, from, to, height, 6);
            }
        }
    }

    private void DrawCacheLine(DrawingContext context, MediaTime from, MediaTime to, double bottom, double thickness)
    {
        double left = from.TimeToPixel(Scale);
        context.DrawRectangle(CacheBlockBrush, null, new Rect(left, bottom - thickness, to.TimeToPixel(Scale) - left, thickness));
    }

    // The handles that drag the start and the end.
    private void DrawRangeHandles(DrawingContext context)
    {
        if (EndingBarBrush?.ToImmutable() is { } brush)
        {
            using (context.PushTransform(Matrix.CreateTranslation(EndingBarMargin.Left, 0)))
            using (context.PushTransform(Matrix.CreateScale(-1, 1)))
            {
                context.DrawGeometry(brush, null, StartHandle);
            }
        }

        if (StartingBarBrush?.ToImmutable() is { } brush2)
        {
            using (context.PushTransform(Matrix.CreateTranslation(StartingBarMargin.Left, 0)))
            {
                context.DrawGeometry(brush2, null, StartHandle);
            }
        }
    }

    private void DrawMarkers(DrawingContext context, Rect viewport)
    {
        LayOutMarkers(viewport);
        bool light = ActualThemeVariant == ThemeVariant.Light;
        foreach (MarkerTag tag in _markerTags)
        {
            if (tag.Marker != _hoveredMarker) DrawMarker(context, tag, light, isHovered: false);
        }

        // Over the others, as it shows the whole name.
        foreach (MarkerTag tag in _markerTags)
        {
            if (tag.Marker == _hoveredMarker) DrawMarker(context, tag, light, isHovered: true);
        }
    }

    // A tag ends with its name, or where the next one begins.
    private void LayOutMarkers(Rect viewport)
    {
        _markerTags.Clear();
        _sortedMarkers ??= Markers is null ? [] : [.. Markers.OfType<SceneMarker>().OrderBy(marker => marker.Time.Value)];
        for (int i = 0; i < _sortedMarkers.Length; i++)
        {
            SceneMarker marker = _sortedMarkers[i];
            double x = marker.Time.Value.TimeToPixel(Scale);
            if (x > viewport.Right + MarkerReach) break;

            double room = i + 1 < _sortedMarkers.Length
                ? _sortedMarkers[i + 1].Time.Value.TimeToPixel(Scale) - x - 2
                : double.PositiveInfinity;
            if (x + room < viewport.X - MarkerReach) continue;

            string name = marker.Name.Value ?? "";
            bool showsName = false;
            double width = BareMarkerWidth;
            if (name.Length > 0)
            {
                double nameWidth = Math.Ceiling(_markerLabels.Get(name, MarkerLabelForeground ?? ScaleBrush).Width);
                showsName = marker == _hoveredMarker
                    || room >= MarkerNameLeft + Math.Min(nameWidth, MinMarkerNameWidth) + MarkerNameRight;
                if (showsName) width = MarkerNameLeft + nameWidth + MarkerNameRight;
            }

            if (marker != _hoveredMarker) width = Math.Clamp(room, MarkerLineWidth + 1, width);
            if (x + width >= viewport.X - MarkerReach) _markerTags.Add(new MarkerTag(marker, x, width, showsName));
        }
    }

    private void DrawMarker(DrawingContext context, MarkerTag tag, bool light, bool isHovered)
    {
        Avalonia.Media.Color color = tag.Marker.Color.Value.ToAvaColor();
        var bounds = new RoundedRect(new Rect(tag.X, MarkerTop, tag.Width, MarkerHeight), 0, 3, 3, 0);
        // A bright color would not stand out from a light ground.
        IBrush line = GetMarkerBrush(light ? Darken(color) : color, 1);
        if (!tag.ShowsName)
        {
            context.DrawRectangle(line, null, bounds);
            return;
        }

        context.DrawRectangle(MarkerLabelBackground, null, bounds);
        context.DrawRectangle(GetMarkerBrush(color, isHovered ? 0.44 : light ? 0.34 : 0.24), null, bounds);
        context.FillRectangle(line, new Rect(tag.X, MarkerTop, MarkerLineWidth, MarkerHeight));
        string name = tag.Marker.Name.Value;
        double nameWidth = tag.Width - MarkerNameLeft - MarkerNameRight;
        TextLayout text = _markerLabels.Get(name, MarkerLabelForeground ?? ScaleBrush);
        if (text.Width > nameWidth + 0.5)
            text = _markerLabels.Get(name, MarkerLabelForeground ?? ScaleBrush, nameWidth);
        text.Draw(context, new Point(tag.X + MarkerNameLeft, MarkerTop + ((MarkerHeight - text.Height) / 2)));
    }

    private static Avalonia.Media.Color Darken(Avalonia.Media.Color color)
        => new(color.A, (byte)(color.R * 0.8), (byte)(color.G * 0.8), (byte)(color.B * 0.8));

    private ImmutableSolidColorBrush GetMarkerBrush(Avalonia.Media.Color color, double opacity)
    {
        if (!_markerBrushes.TryGetValue((color, opacity), out ImmutableSolidColorBrush? brush))
        {
            if (_markerBrushes.Count >= 64)
                _markerBrushes.Clear();
            brush = new ImmutableSolidColorBrush(color, opacity);
            _markerBrushes.Add((color, opacity), brush);
        }

        return brush;
    }

    /// <summary>
    /// Gets the marker whose tag, as it was drawn last, is at a point of the timeline: the nearest whose time the point
    /// is close to, or else the one whose name it is on.
    /// </summary>
    public SceneMarker? HitTestMarker(double x, double y)
    {
        if (y < MarkerTop - 1 || y > MarkerTop + MarkerHeight + 1) return null;

        SceneMarker? hit = null;
        double nearest = MarkerReach;
        foreach (MarkerTag tag in _markerTags)
        {
            double distance = Math.Abs(tag.X - x);
            if (distance <= nearest)
            {
                hit = tag.Marker;
                nearest = distance;
            }
        }

        if (hit is not null) return hit;

        foreach (MarkerTag tag in _markerTags)
        {
            if (x < tag.X || x > tag.X + tag.Width) continue;
            hit = tag.Marker;
            // The whole name of the hovered one lies over the others.
            if (hit == _hoveredMarker) break;
        }

        return hit;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);
        SetHoveredMarker(HitTestMarker(position.X + Offset.X, position.Y));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHoveredMarker(null);
    }

    private void SetHoveredMarker(SceneMarker? marker)
    {
        if (marker == _hoveredMarker) return;
        _hoveredMarker = marker;
        InvalidateVisual();
    }

    // A marker with the room that its tag takes from its time on, in pixels of the timeline. Without its name the tag is a
    // plain mark.
    internal readonly record struct MarkerTag(SceneMarker Marker, double X, double Width, bool ShowsName);

    // Keeps the layout of each text a render uses for the next render, which lets go of those it does not use. A text
    // always takes the same brush, so a new brush clears it. One that is cut off is kept beside the whole one.
    private sealed class TextLayoutCache(double fontSize)
    {
        private Dictionary<(string Text, double MaxWidth), TextLayout> _kept = [];
        private Dictionary<(string Text, double MaxWidth), TextLayout> _used = [];

        public int Made { get; private set; }

        public TextLayout Get(string text, IBrush? brush, double maxWidth = double.PositiveInfinity)
        {
            if (_used.TryGetValue((text, maxWidth), out TextLayout? layout))
                return layout;

            if (!_kept.Remove((text, maxWidth), out layout))
            {
                layout = new TextLayout(
                    text, s_typeface, fontSize, brush, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: maxWidth);
                Made++;
            }

            _used.Add((text, maxWidth), layout);
            return layout;
        }

        public void EndRender()
        {
            DisposeAll(_kept);
            (_kept, _used) = (_used, _kept);
        }

        public void Clear()
        {
            DisposeAll(_kept);
            DisposeAll(_used);
        }

        private static void DisposeAll(Dictionary<(string Text, double MaxWidth), TextLayout> layouts)
        {
            foreach (TextLayout layout in layouts.Values)
                layout.Dispose();

            layouts.Clear();
        }
    }
}
