using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Beutl.Views;

// The picture of the selected element beyond the edges of the frame, so that one sees what else the frame could show. It is dark, as it is not
// in the video. Nothing of it is within the frame, whose transparent parts would show it.
public sealed class CroppedPictureOverlay : Control
{
    private const double PictureOpacity = 0.32;

    private Bitmap? _picture;
    private Matrix _placement;
    private Rect _frame;

    public CroppedPictureOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    // For tests.
    internal bool IsShown => _picture is not null;

    // The picture belongs to this control from now on.
    internal void Show(Bitmap? picture)
    {
        if (!ReferenceEquals(_picture, picture)) _picture?.Dispose();
        _picture = picture;
        InvalidateVisual();
    }

    // The placement is from fractions of the picture to this control, in which the frame is.
    internal void Place(Matrix placement, Rect frame)
    {
        _placement = placement;
        _frame = frame;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_picture is not { } picture) return;

        // Half a pixel under the edge of the frame, so that there is no gap.
        using (context.PushGeometryClip(new CombinedGeometry(
            GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(Bounds.Size)), new RectangleGeometry(_frame.Deflate(0.5)))))
        using (context.PushTransform(_placement))
        using (context.PushOpacity(PictureOpacity))
            context.DrawImage(picture, new Rect(picture.Size), new Rect(0, 0, 1, 1));
    }
}
