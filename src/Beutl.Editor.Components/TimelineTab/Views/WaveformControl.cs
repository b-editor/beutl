using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Engine;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class WaveformControl : TimelineMediaControl
{
    private static readonly IImmutableBrush s_highlightBrush = new ImmutableSolidColorBrush(
        Color.FromArgb(90, 245, 150, 45)
    );
    private readonly TimelineMediaSlots<WaveformChunk> _chunks = new();
    private IReadOnlyList<(double Start, double End)> _highlights = [];
    private (int Start, int End, double SlotWidth, double Offset, double Center) _geometryLayout;
    private StreamGeometry? _geometry;

    public void SetHighlights(IReadOnlyList<(double Start, double End)> ranges)
    {
        _highlights = ranges;
        InvalidateVisual();
    }

    public void SetChunks(IReadOnlyList<WaveformChunk> chunks)
    {
        ChunkCount = chunks.Count;
        _chunks.Clear();
        foreach (var chunk in chunks)
            _chunks.Set(chunk.Index, chunk);
        InvalidateChunks();
    }

    public static readonly StyledProperty<IBrush?> WaveformBrushProperty = AvaloniaProperty.Register<
        WaveformControl,
        IBrush?
    >(nameof(WaveformBrush), Brushes.White);

    static WaveformControl()
    {
        AffectsRender<WaveformControl>(ChunkCountProperty, WaveformBrushProperty);
    }

    [GeneratedStyledProperty]
    public partial int ChunkCount { get; set; }

    public IBrush? WaveformBrush
    {
        get => GetValue(WaveformBrushProperty);
        set => SetValue(WaveformBrushProperty, value);
    }

    internal void SetChunkBatch(IReadOnlyList<WaveformChunk> chunks)
    {
        foreach (var chunk in chunks)
            _chunks.Set(chunk.Index, chunk, IsPreviewActive);
        InvalidateChunks();
    }

    public void ClearChunks()
    {
        _chunks.Clear();
        ResetLastNotifiedRange();

        InvalidateChunks();
    }

    protected override void ClearMediaOnDetach() => ClearChunks();

    internal void ClearPreview()
    {
        _chunks.ClearPreview();
        ResetLastNotifiedRange();
        InvalidateChunks();
    }

    internal void CommitPreview() => _chunks.CommitPreview();

    private void InvalidateChunks()
    {
        _geometry = null;
        InvalidateVisual();
    }

    internal (int Start, int End) GetVisibleRange() =>
        TimelineSlotRange.Compute(
            this,
            ScrollHost,
            ChunkCount,
            buffer: 16,
            ContentWidth,
            ContentOffsetX,
            allowOutOfRange: IsPreviewActive
        );

    internal (int Start, int End) GetVisibleRange(int count, double width) =>
        TimelineSlotRange.Compute(this, ScrollHost, count, buffer: 16, layoutWidth: width);

    protected override (int Start, int End) ComputeVisibleRangeCore() => GetVisibleRange();

    public List<int> GetMissingIndices(int start, int end) => _chunks.GetMissingIndices(start, end);

    internal bool TryGetChunk(int index, out WaveformChunk chunk) => _chunks.TryGetValue(index, out chunk);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ChunkCountProperty)
        {
            ClearChunks();
            NotifyVisibleRangeIfChanged();
        }
    }

    protected override void OnIsPreviewActiveChanged()
    {
        ResetLastNotifiedRange();
        base.OnIsPreviewActiveChanged();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var bounds = Bounds;
        double width = bounds.Width;
        double height = bounds.Height;

        if (width <= 0 || height <= 0)
            return;

        int count = ChunkCount;
        if (count <= 0)
            return;

        var brush = WaveformBrush;
        if (brush == null)
            return;

        double contentWidth = !double.IsNaN(ContentWidth) && ContentWidth > 0 ? ContentWidth : width;
        double slotWidth = contentWidth / count;
        if (slotWidth <= 0)
            return;

        double contentOffsetX = ContentOffsetX;
        double centerY = height / 2;

        foreach (var range in _highlights)
        {
            double left = Math.Clamp(range.Start, 0, 1) * width;
            double right = Math.Clamp(range.End, 0, 1) * width;
            if (right > left)
                context.FillRectangle(s_highlightBrush, new Rect(left, 0, right - left, height));
        }

        bool customLayout = HasCustomLayout;
        var (startIndex, endIndex) = TimelineSlotRange.Compute(
            this,
            ScrollHost,
            count,
            buffer: 1,
            contentWidth,
            contentOffsetX,
            allowOutOfRange: customLayout
        );

        if (customLayout)
        {
            using (context.PushClip(new Rect(0, 0, width, height)))
            {
                DrawChunks(context, brush, startIndex, endIndex, slotWidth, contentOffsetX, centerY);
            }
        }
        else
        {
            DrawChunks(context, brush, startIndex, endIndex, slotWidth, contentOffsetX, centerY);
        }
    }

    private void DrawChunks(
        DrawingContext context,
        IBrush brush,
        int startIndex,
        int endIndex,
        double slotWidth,
        double contentOffsetX,
        double centerY
    )
    {
        var layout = (startIndex, endIndex, slotWidth, contentOffsetX, centerY);
        if (_geometry == null || _geometryLayout != layout)
        {
            _geometryLayout = layout;
            _geometry = new StreamGeometry();
            using var figures = _geometry.Open();
            figures.SetFillRule(FillRule.NonZero);
            double barWidth = Math.Max(1, slotWidth - 0.5);
            for (int i = startIndex; i <= endIndex; i++)
            {
                if (!TryGetChunk(i, out var chunk) || float.IsNaN(chunk.MinValue) || float.IsNaN(chunk.MaxValue))
                    continue;

                double left = contentOffsetX + i * slotWidth;
                double right = left + barWidth;
                double top = centerY - Math.Clamp(chunk.MaxValue, -1f, 1f) * centerY;
                double bottom = Math.Max(top + 1, centerY - Math.Clamp(chunk.MinValue, -1f, 1f) * centerY);

                figures.BeginFigure(new Point(left, top), isFilled: true);
                figures.LineTo(new Point(right, top));
                figures.LineTo(new Point(right, bottom));
                figures.LineTo(new Point(left, bottom));
                figures.EndFigure(isClosed: true);
            }
        }
        context.DrawGeometry(brush, null, _geometry);
    }
}
