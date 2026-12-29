using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Controls;
using Beutl.Logging;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Views.Dock;

// Keeps what a tool or a tab shows as a picture, for it to stay in sight while it goes: the tool itself is disposed at once.
internal sealed class DockPicture
{
    private static readonly ILogger s_logger = Log.CreateLogger<DockPicture>();

    // Draws the visual as it is now. It may be inside something that is hidden already. Null when there is nothing to draw.
    public static Bitmap? Take(Visual visual)
    {
        double scaling = TopLevel.GetTopLevel(visual)?.RenderScaling ?? 1;
        PixelSize size = PixelSize.FromSize(visual.Bounds.Size, scaling);
        if (size.Width <= 0 || size.Height <= 0) return null;

        try
        {
            using var rendered = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
            rendered.Render(visual);
            return rendered.ToImmutableBitmap();
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            // A tool may come from an extension and draw in a way that only works on the screen. It then goes at once.
            s_logger.LogDebug(ex, "Could not draw a picture of {Visual} as it goes", visual.GetType());
            return null;
        }
    }

    // Draws the picture there, as large as what it is of. The part of a bitmap to draw is given in its own pixels, and there
    // are more of them on a display that is dense.
    public static void Draw(DrawingContext context, Bitmap picture, Point at)
        => context.DrawImage(picture, new Rect(picture.PixelSize.ToSize(1)), new Rect(at, picture.Size));
}

// Something that moves out of sight with a picture of its tool, which is drawn just before the last tab goes.
internal interface IDockPictureKeeper
{
    // Whether it is in sight, so that a picture of it would be seen.
    bool WantsPicture { get; }

    // The picture, and where in its dock the tool is: below a title, in a floating window.
    void KeepPicture(Bitmap picture, Point at);
}
