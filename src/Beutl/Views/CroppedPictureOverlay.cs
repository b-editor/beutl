using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Beutl.Views;

// The picture of the selected element beyond the edges of the frame, so that one sees what else the frame could show. It lies under the frame,
// and is dark, as it is not in the video.
public sealed class CroppedPictureOverlay : Control
{
    private const double PictureOpacity = 0.32;

    private Bitmap? _picture;
    private Matrix _placement;

    public CroppedPictureOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    // For tests.
    internal bool IsShown => _picture is not null;

    // The placement is from fractions of the picture to this control. The picture belongs to this control from now on.
    internal void Show(Bitmap? picture, Matrix placement)
    {
        if (!ReferenceEquals(_picture, picture)) _picture?.Dispose();
        _picture = picture;
        Place(placement);
    }

    internal void Place(Matrix placement)
    {
        _placement = placement;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_picture is not { } picture) return;

        using (context.PushTransform(_placement))
        using (context.PushOpacity(PictureOpacity))
            context.DrawImage(picture, new Rect(picture.Size), new Rect(0, 0, 1, 1));
    }
}
