using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.AudioVisualizers;

[Display(Name = nameof(GraphicsStrings.SpectrumShape_Line), ResourceType = typeof(GraphicsStrings))]
public sealed partial class LineSpectrumShape : SpectrumShape
{
    public LineSpectrumShape()
    {
        ScanProperties<LineSpectrumShape>();
    }

    [Display(Name = nameof(GraphicsStrings.SpectrumShape_Thickness), ResourceType = typeof(GraphicsStrings))]
    [Range(0.5f, 50f)]
    public IExpressionProperty<float> Thickness { get; } = Property.CreateAnimatable(2f);

    [Display(Name = nameof(GraphicsStrings.SpectrumShape_Smoothness), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 100f)]
    public IExpressionProperty<float> Smoothness { get; } = Property.CreateAnimatable(0f);

    public new partial class Resource
    {
        private readonly CornerPathEffectCache _cornerEffect = new();
        private SKPathBuilder? _builder;
        private SKPaint? _paint;

        protected internal override void Render(in SpectrumRenderContext context)
        {
            ImmediateCanvas canvas = context.Canvas;
            Rect bounds = context.Bounds;
            ReadOnlySpan<float> normalizedBars = context.NormalizedBars;
            Brush.Resource fill = context.Fill;

            int barCount = normalizedBars.Length;
            if (barCount < 2)
                return;

            float width = (float)bounds.Width;
            float height = (float)bounds.Height;
            float slotWidth = width / barCount;
            float thickness = MathF.Max(0.5f, Thickness);
            float smoothness = Math.Clamp(Smoothness / 100f, 0f, 1f);
            float cornerRadius = smoothness * slotWidth * 0.5f;

            _paint ??= new SKPaint();
            VisualizerPaint.ConfigureStroke(_paint, canvas, bounds, fill, thickness);
            _paint.PathEffect = _cornerEffect.GetOrCreate(cornerRadius);

            _builder ??= new SKPathBuilder();
            _builder.Reset();

            for (int i = 0; i < barCount; i++)
            {
                float magnitude = normalizedBars[i];
                float x = (float)bounds.X + i * slotWidth + slotWidth * 0.5f;
                float y = (float)bounds.Y + height - MathF.Max(1f, magnitude * height);
                if (i == 0)
                    _builder.MoveTo(x, y);
                else
                    _builder.LineTo(x, y);
            }

            using SKPath path = _builder.Detach();
            canvas.Canvas.DrawPath(path, _paint);
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                _builder?.Dispose();
                _paint?.Dispose();
                _cornerEffect.Dispose();
            }
            _builder = null;
            _paint = null;
        }
    }
}
