using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using SkiaSharp;

namespace Beutl.Graphics3D;

internal static class Scene3DPlaceholder
{
    private const float MaximumDeviceExtent = 2048f;

    public static void Draw(OpaqueRenderSession session, Rect bounds)
    {
        float scale = session.OutputPlacement.Scale.Value;
        float density = MathF.Min(scale, MaximumDeviceExtent / MathF.Max(bounds.Width, bounds.Height));
        using OpaqueRenderOutput output = session.CreateOutput(bounds, density);
        output.Canvas.Use(canvas => Draw(canvas.Canvas, bounds));
        session.Publish(output);
    }

    private static void Draw(SKCanvas canvas, Rect bounds)
    {
        SKRect rect = bounds.ToSKRect();
        float width = bounds.Width;
        float height = bounds.Height;
        float u = MathF.Min(width, height);
        float lineWidth = Math.Clamp(u / 270f, 1f, 8f);

        int save = canvas.Save();
        try
        {
            canvas.ClipRect(rect, SKClipOperation.Intersect, antialias: false);

            using (
                var fill = new SKPaint
                {
                    Style = SKPaintStyle.Fill,
                    IsAntialias = false,
                    Color = new SKColor(0x80, 0x80, 0x80, 64),
                }
            )
            {
                canvas.DrawRect(rect, fill);
            }

            // A long, thin scene would otherwise ask for a stripe every fraction of a pixel.
            float stripeSpacing = MathF.Max(u / 20f, MathF.Max(width, height) / 200f);
            float stripeWidth = stripeSpacing / 2f;
            using (var stripeBuilder = new SKPathBuilder())
            {
                float spacing = stripeSpacing * MathF.Sqrt(2f);
                float start = bounds.Left + bounds.Top - spacing;
                float end = bounds.Right + bounds.Bottom + spacing;
                for (float intercept = start; intercept <= end; intercept += spacing)
                {
                    stripeBuilder.MoveTo(bounds.Left, intercept - bounds.Left);
                    stripeBuilder.LineTo(bounds.Right, intercept - bounds.Right);
                }

                using SKPath stripes = stripeBuilder.Detach();
                using var stripePaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true,
                    StrokeWidth = stripeWidth,
                    StrokeCap = SKStrokeCap.Butt,
                    Color = new SKColor(0xFF, 0xFF, 0xFF, 26),
                };
                canvas.DrawPath(stripes, stripePaint);
            }

            float halfLine = lineWidth / 2f;
            var borderRect = new SKRect(
                rect.Left + halfLine,
                rect.Top + halfLine,
                rect.Right - halfLine,
                rect.Bottom - halfLine
            );
            if (borderRect.Width > 0f && borderRect.Height > 0f)
            {
                using var borderBuilder = new SKPathBuilder();
                borderBuilder.AddRect(borderRect);
                using SKPath border = borderBuilder.Detach();
                using var borderPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true,
                    StrokeWidth = lineWidth,
                    StrokeCap = SKStrokeCap.Butt,
                    StrokeJoin = SKStrokeJoin.Miter,
                    Color = new SKColor(0, 0, 0, 204),
                };
                canvas.DrawPath(border, borderPaint);

                using SKPathEffect dash = SKPathEffect.CreateDash([lineWidth * 4f, lineWidth * 3f], 0f);
                borderPaint.PathEffect = dash;
                borderPaint.Color = new SKColor(0xFF, 0xFF, 0xFF, 179);
                canvas.DrawPath(border, borderPaint);
                borderPaint.PathEffect = null;
            }

            if (u >= 24f)
                DrawCube(canvas, bounds, lineWidth);
        }
        finally
        {
            canvas.RestoreToCount(save);
        }
    }

    private static void DrawCube(SKCanvas canvas, Rect bounds, float lineWidth)
    {
        float radius = MathF.Min(bounds.Width, bounds.Height) / 8f;
        float cx = bounds.Left + (bounds.Width / 2f);
        float cy = bounds.Top + (bounds.Height / 2f);
        using var cubeBuilder = new SKPathBuilder();
        for (int index = 0; index < 6; index++)
        {
            float angle = (-MathF.PI / 2f) + (index * MathF.PI / 3f);
            float x = cx + (radius * MathF.Cos(angle));
            float y = cy + (radius * MathF.Sin(angle));
            if (index == 0)
                cubeBuilder.MoveTo(x, y);
            else
                cubeBuilder.LineTo(x, y);
        }
        cubeBuilder.Close();

        for (int index = 1; index < 6; index += 2)
        {
            float angle = (-MathF.PI / 2f) + (index * MathF.PI / 3f);
            cubeBuilder.MoveTo(cx, cy);
            cubeBuilder.LineTo(cx + (radius * MathF.Cos(angle)), cy + (radius * MathF.Sin(angle)));
        }

        using SKPath cube = cubeBuilder.Detach();
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            IsAntialias = true,
            StrokeWidth = lineWidth * 2f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            Color = new SKColor(0, 0, 0, 204),
        };
        canvas.DrawPath(cube, paint);
        paint.StrokeWidth = lineWidth;
        paint.Color = new SKColor(0xFF, 0xFF, 0xFF, 204);
        canvas.DrawPath(cube, paint);
    }
}
