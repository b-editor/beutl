using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.AudioVisualizers;

[Display(Name = nameof(GraphicsStrings.WaveformShape_Dots), ResourceType = typeof(GraphicsStrings))]
public sealed partial class DotsWaveformShape : WaveformShape
{
    public DotsWaveformShape()
    {
        ScanProperties<DotsWaveformShape>();
    }

    [Display(Name = nameof(GraphicsStrings.WaveformShape_DotRadius), ResourceType = typeof(GraphicsStrings))]
    [Range(0.5f, 100f)]
    public IExpressionProperty<float> DotRadius { get; } = Property.CreateAnimatable(2f);

    [Display(Name = nameof(GraphicsStrings.WaveformShape_DotMode), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DotsWaveformMode> Mode { get; } = Property.CreateExpression(DotsWaveformMode.MinMax);

    public new partial class Resource
    {
        private SKPathBuilder? _builder;
        private SKPaint? _paint;

        protected internal override void Render(in WaveformRenderContext context)
        {
            ImmediateCanvas canvas = context.Canvas;
            Rect bounds = context.Bounds;
            ReadOnlySpan<float> mins = context.Mins;
            ReadOnlySpan<float> maxs = context.Maxs;
            float gain = context.Gain;
            Brush.Resource fill = context.Fill;

            int barCount = mins.Length;
            if (barCount == 0)
                return;

            float width = (float)bounds.Width;
            float height = (float)bounds.Height;
            float halfHeight = height * 0.5f;
            float centerY = (float)bounds.Y + halfHeight;
            float slotWidth = width / barCount;
            float dotRadius = MathF.Max(0.5f, DotRadius);
            bool minmax = Mode == DotsWaveformMode.MinMax;

            _paint ??= new SKPaint();
            VisualizerPaint.ConfigureFill(_paint, canvas, bounds, fill);
            _paint.IsAntialias = true;
            _builder ??= new SKPathBuilder();
            _builder.Reset();

            for (int i = 0; i < barCount; i++)
            {
                float cx = (float)bounds.X + i * slotWidth + slotWidth * 0.5f;
                if (minmax)
                {
                    float max = Math.Clamp(maxs[i] * gain, -1f, 1f);
                    float min = Math.Clamp(mins[i] * gain, -1f, 1f);
                    _builder.AddCircle(cx, centerY - max * halfHeight, dotRadius);
                    _builder.AddCircle(cx, centerY - min * halfHeight, dotRadius);
                }
                else
                {
                    float center = (mins[i] + maxs[i]) * 0.5f;
                    float v = Math.Clamp(center * gain, -1f, 1f);
                    _builder.AddCircle(cx, centerY - v * halfHeight, dotRadius);
                }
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
            }
            _builder = null;
            _paint = null;
        }
    }
}
