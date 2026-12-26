using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Graphics;

/// <summary>
/// What the clips of a part of an HTML composition are drawn over, where the page reads what is behind them (a blend mode or a backdrop
/// filter) and Beutl has no equivalent of what it reads: the page is handed a picture of what Beutl has drawn under it, which it shows
/// as the bottom of its composition, and what it makes of that and of the clips replaces the picture where the page is.
/// </summary>
/// <remarks>
/// It is the slowest way a clip is drawn, and the last one tried. The target is read back, handed to the browser, and drawn again, so
/// the frame is not kept: it holds what happened to be under the clips at that moment. The picture goes to the page as it is, in the
/// page's own pixels, so what the page does to it is what the browser does to any backdrop, and what comes back is the browser's.
/// </remarks>
internal sealed class HtmlBackdropFrame(
    IHtmlPageProvider provider,
    HtmlPageRequest request,
    long revision,
    double seconds,
    double frameRate,
    string variablesJson,
    HtmlClipSet parts,
    Size size,
    CancellationToken cancellationToken,
    Action<string?, HtmlPageFailure> report,
    Action<IReadOnlyList<string>> reportWarnings
) : IBackdrop
{
    /// <summary>Reads what is under the page, has the page draw the part over it, and puts the frame in the page's place.</summary>
    public void Draw(ImmediateCanvas canvas)
    {
        try
        {
            using Bitmap below = CapturePage(canvas);
            Counter<HtmlFrame> frame = HtmlFrameService
                .For(provider)
                .GetFrameOver(request, revision, seconds, frameRate, variablesJson, parts, below, cancellationToken);
            try
            {
                // Replaces what is in the page's place, which the frame holds already, with what the page made of it. Its pixels are the
                // ones the picture was read from, so none is mixed with its neighbour: what Beutl drew there keeps its edges.
                using (canvas.PushClip(new Rect(size)))
                using (canvas.PushBlendMode(BlendMode.Src))
                {
                    canvas.DrawHtmlFrameScaled(
                        frame.Value,
                        new Rect(size),
                        Brushes.Resource.White,
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)
                    );
                }

                report(null, HtmlPageFailure.Failed);
                // What the page reported while it drew the part over the picture, which is the frame that the clip shows.
                reportWarnings(frame.Value.Warnings);
            }
            finally
            {
                frame.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (HtmlPageException ex)
        {
            report(ex.Message, ex.Failure);
        }
    }

    // The target as it is now, in the pixels of the page: its whole surface, which holds everything that was drawn before, brought to
    // sRGB and to the place and the density of the page by the inverse of what puts the page on the target.
    private Bitmap CapturePage(ImmediateCanvas canvas)
    {
        int width = (int)Math.Round(request.Width * (double)request.DeviceScaleFactor);
        int height = (int)Math.Round(request.Height * (double)request.DeviceScaleFactor);
        var page = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        if (!canvas.Transform.TryInvert(out Matrix toPage) || canvas.Snapshot() is not TmpBackdrop target)
        {
            return page;
        }

        using Bitmap surface = target.Bitmap;
        using SKImage? image = surface.CreateImageWithoutCopy();
        if (image is null)
        {
            return page;
        }

        using var skCanvas = new SKCanvas(page.SKBitmap);
        skCanvas.Scale(request.DeviceScaleFactor, request.DeviceScaleFactor);
        skCanvas.Concat(toPage.ToSKMatrix());
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        skCanvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), paint);
        return page;
    }
}
