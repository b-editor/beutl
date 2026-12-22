using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Stretch = Avalonia.Media.Stretch;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ThumbnailStripControl : TimelineMediaControl
{
    private readonly TimelineMediaSlots<WriteableBitmap?> _thumbnails = new(static bitmap => bitmap?.Dispose());

    static ThumbnailStripControl()
    {
        AffectsRender<ThumbnailStripControl>(ThumbnailCountProperty);
    }

    [GeneratedStyledProperty]
    public partial int ThumbnailCount { get; set; }

    internal void SetThumbnails(IReadOnlyList<(int Index, WriteableBitmap? Thumbnail)> thumbnails)
    {
        foreach (var (index, thumbnail) in thumbnails)
            _thumbnails.Set(index, thumbnail, IsPreviewActive);
        InvalidateVisual();
    }

    public void ClearThumbnails()
    {
        _thumbnails.Clear();
        ResetLastNotifiedRange();

        InvalidateVisual();
    }

    protected override void ClearMediaOnDetach() => ClearThumbnails();

    internal void ClearPreview()
    {
        _thumbnails.ClearPreview();
        ResetLastNotifiedRange();
        InvalidateVisual();
    }

    internal void CommitPreview() => _thumbnails.CommitPreview();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ThumbnailCountProperty)
        {
            ClearThumbnails();
            NotifyVisibleRangeIfChanged();
        }
    }

    internal (int Start, int End) GetVisibleRange() => ComputeVisibleRange();

    internal (int Start, int End) GetVisibleRange(int count, double width)
        => TimelineSlotRange.Compute(this, ScrollHost, count, buffer: 2, layoutWidth: width);

    protected override (int Start, int End) ComputeVisibleRangeCore() => ComputeVisibleRange();

    private (int Start, int End) ComputeVisibleRange(bool? allowOutOfRange = null)
        => TimelineSlotRange.Compute(
            this,
            ScrollHost,
            ThumbnailCount,
            buffer: 2,
            ContentWidth,
            ContentOffsetX,
            allowOutOfRange ?? IsPreviewActive);

    public List<int> GetMissingIndices(int start, int end) => _thumbnails.GetMissingIndices(start, end);

    internal bool TryGetThumbnail(int index, out WriteableBitmap? thumbnail)
        => _thumbnails.TryGetValue(index, out thumbnail);

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var bounds = Bounds;
        double width = bounds.Width;
        double height = bounds.Height;

        if (width <= 0 || height <= 0)
            return;

        int count = ThumbnailCount;
        if (count <= 0)
            return;

        double contentWidth = !double.IsNaN(ContentWidth) && ContentWidth > 0 ? ContentWidth : width;
        double slotWidth = contentWidth / count;
        if (slotWidth <= 0)
            return;

        double contentOffsetX = ContentOffsetX;
        bool customLayout = HasCustomLayout;
        var (startIndex, endIndex) = ComputeVisibleRange(allowOutOfRange: customLayout);

        if (customLayout)
        {
            using (context.PushClip(new Rect(0, 0, width, height)))
            {
                DrawThumbnails(context, startIndex, endIndex, slotWidth, contentOffsetX, height);
            }
        }
        else
        {
            DrawThumbnails(context, startIndex, endIndex, slotWidth, contentOffsetX, height);
        }
    }

    private void DrawThumbnails(
        DrawingContext context,
        int startIndex,
        int endIndex,
        double slotWidth,
        double contentOffsetX,
        double height)
    {
        for (int i = startIndex; i <= endIndex; i++)
        {
            if (!TryGetThumbnail(i, out var img) || img == null)
                continue;

            double slotX = contentOffsetX + i * slotWidth;

            // 背景が見えてしまうので微調整
            var dstSize = new Size(slotWidth + 1, height);
            var srcSize = img.Size;
            var viewPort = new Rect(dstSize);

            Vector scale = Stretch.UniformToFill.CalculateScaling(dstSize, srcSize);
            Size scaledSize = srcSize * scale;
            Rect dstRect = viewPort
                .CenterRect(new Rect(scaledSize))
                .Intersect(viewPort);
            Rect srcRect = new Rect(srcSize)
                .CenterRect(new Rect(dstRect.Size / scale));

            dstRect = dstRect.Translate(new(slotX, 0));

            context.DrawImage(img, srcRect, dstRect);
        }
    }
}
