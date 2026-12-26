using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.AgentHost;

// The marks of the notes for the agent (AgentReviewNote.Region): how they are made, and drawn on the picture the agent gets.
internal static class AgentNoteMarks
{
    // What an agent can still make out details in, and is not too large for it to open.
    private const int MaxPictureExtent = 1600;

    // A line drawn by hand is kept with no more points than show its shape.
    private const int MaxPathPoints = 120;

    public static AgentNoteRegion Box(double left, double top, double right, double bottom) =>
        new(Round(left), Round(top), Round(right - left), Round(bottom - top));

    public static AgentNoteRegion Point(double x, double y) => new(Round(x), Round(y), 0, 0);

    // points holds x and y in turn.
    public static AgentNoteRegion Path(IReadOnlyList<double> points)
    {
        int count = points.Count / 2;
        int step = Math.Max(1, (int)Math.Ceiling((double)count / MaxPathPoints));
        var path = new List<double>();
        for (int index = 0; index < count; index++)
        {
            // The last point stays, whichever others go.
            if (index % step != 0 && index != count - 1)
                continue;
            path.Add(Round(points[index * 2]));
            path.Add(Round(points[index * 2 + 1]));
        }
        var xs = path.Where((_, index) => index % 2 == 0).ToArray();
        var ys = path.Where((_, index) => index % 2 == 1).ToArray();
        return Box(xs.Min(), ys.Min(), xs.Max(), ys.Max()) with { Path = path };
    }

    private static double Round(double value) => Math.Round(value, 1);

    public static void WritePicture(Bitmap frame, AgentNoteRegion? region, Stream stream)
    {
        float scale = Math.Min(1f, (float)MaxPictureExtent / Math.Max(frame.Width, frame.Height));
        var info = new SKImageInfo(
            Math.Max(1, (int)(frame.Width * scale)),
            Math.Max(1, (int)(frame.Height * scale)),
            SKColorType.Bgra8888,
            SKAlphaType.Premul,
            SKColorSpace.CreateSrgb()
        );
        using var surface = SKSurface.Create(info) ?? throw new IOException(AgentStrings.FrameCaptureFailed);
        surface.Canvas.Clear(SKColors.Black);
        using (Bitmap srgb = frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb))
        using (
            var pixels = new SKPixmap(
                new SKImageInfo(srgb.Width, srgb.Height, SKColorType.Bgra8888, SKAlphaType.Premul, info.ColorSpace),
                srgb.Data,
                srgb.RowBytes
            )
        )
        using (var image = SKImage.FromPixels(pixels))
        {
            surface.Canvas.DrawImage(
                image,
                SKRect.Create(info.Width, info.Height),
                new SKSamplingOptions(SKCubicResampler.Mitchell)
            );
        }

        if (region is not null)
            Draw(surface.Canvas, region, scale, Math.Max(info.Width, info.Height) / 320f);
        // With all of the colors, as a JPEG otherwise mixes those of a thin line with what is around it.
        using SKPixmap picture = surface.PeekPixels();
        using SKData data = picture.Encode(
            new SKJpegEncoderOptions(90, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore)
        ) ?? throw new IOException(AgentStrings.FrameCaptureFailed);
        data.SaveTo(stream);
    }

    private static void Draw(SKCanvas canvas, AgentNoteRegion region, float scale, float width)
    {
        using SKPath path = Shape(region, scale, width * 4);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            Color = SKColors.White,
            StrokeWidth = width * 2,
        };
        canvas.DrawPath(path, paint);
        paint.Color = new SKColor(AgentReviewSession.MarkColor.ToUInt32());
        paint.StrokeWidth = width;
        canvas.DrawPath(path, paint);
    }

    private static SKPath Shape(AgentNoteRegion region, float scale, float radius)
    {
        using var shape = new SKPathBuilder();
        float x = (float)region.X * scale,
            y = (float)region.Y * scale;
        if (region.Path is { Count: >= 4 } points)
        {
            shape.MoveTo((float)points[0] * scale, (float)points[1] * scale);
            for (int index = 2; index + 1 < points.Count; index += 2)
                shape.LineTo((float)points[index] * scale, (float)points[index + 1] * scale);
        }
        else if (region is { Width: 0, Height: 0 })
        {
            shape.AddCircle(x, y, radius);
        }
        else
        {
            shape.AddRect(SKRect.Create(x, y, (float)region.Width * scale, (float)region.Height * scale));
        }
        return shape.Detach();
    }
}
