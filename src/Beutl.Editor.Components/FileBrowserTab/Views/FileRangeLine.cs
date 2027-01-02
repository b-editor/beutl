using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// Along the bottom of a video's picture: the part of it that goes onto the timeline.
internal sealed partial class FileRangeLine : Control
{
    // Over a picture of any color, and to set the line off from the ring of a selected tile.
    private static readonly IBrush s_ground = new ImmutableSolidColorBrush(Color.FromArgb(0xCC, 0x0E, 0x0E, 0x0F));

    private VideoFileRange? _range;

    static FileRangeLine() => AffectsRender<FileRangeLine>(FillProperty);

    [GeneratedStyledProperty]
    public partial IBrush? Fill { get; set; }

    public VideoFileRange? Range
    {
        get => _range;
        set
        {
            if (_range == value) return;

            _range = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        if (_range is not { FrameCount: > 0 } range || Bounds.Width <= 0) return;

        double width = Math.Min(Bounds.Width, Math.Max(2, Bounds.Width * (range.End - range.Start) / range.FrameCount));
        double left = Math.Min(Bounds.Width * range.Start / range.FrameCount, Bounds.Width - width);
        context.FillRectangle(s_ground, new Rect(Bounds.Size));
        if (Fill is { } fill)
            context.FillRectangle(fill, new Rect(left, 1, width, 2));
    }
}
