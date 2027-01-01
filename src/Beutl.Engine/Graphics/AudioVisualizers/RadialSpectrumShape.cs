using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics.AudioVisualizers;

public enum RadialSpectrumDirection
{
    [Display(Name = nameof(GraphicsStrings.RadialSpectrumDirection_Outward), ResourceType = typeof(GraphicsStrings))]
    Outward,

    [Display(Name = nameof(GraphicsStrings.RadialSpectrumDirection_Inward), ResourceType = typeof(GraphicsStrings))]
    Inward
}

[Display(Name = nameof(GraphicsStrings.SpectrumShape_Radial), ResourceType = typeof(GraphicsStrings))]
public sealed partial class RadialSpectrumShape : SpectrumShape
{
    public RadialSpectrumShape()
    {
        ScanProperties<RadialSpectrumShape>();
    }

    [Display(Name = nameof(GraphicsStrings.SpectrumShape_InnerRadius), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 10000f)]
    public IExpressionProperty<float> InnerRadius { get; } = Property.CreateAnimatable(40f);

    [Display(Name = nameof(GraphicsStrings.SpectrumShape_StartAngle), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> StartAngle { get; } = Property.CreateAnimatable(-90f);

    [Display(Name = nameof(GraphicsStrings.SpectrumShape_BarWidth), ResourceType = typeof(GraphicsStrings))]
    [Range(0.5f, 100f)]
    public IExpressionProperty<float> BarWidth { get; } = Property.CreateAnimatable(4f);

    [Display(Name = nameof(GraphicsStrings.SpectrumShape_Direction), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<RadialSpectrumDirection> Direction { get; } =
        Property.CreateExpression(RadialSpectrumDirection.Outward);

    public new partial class Resource
    {
        protected internal override void Render(in SpectrumRenderContext context)
        {
            ImmediateCanvas canvas = context.Canvas;
            Rect bounds = context.Bounds;
            ReadOnlySpan<float> normalizedBars = context.NormalizedBars;
            Brush.Resource fill = context.Fill;

            int barCount = normalizedBars.Length;
            if (barCount == 0) return;

            float width = (float)bounds.Width;
            float height = (float)bounds.Height;
            float cx = (float)bounds.X + width * 0.5f;
            float cy = (float)bounds.Y + height * 0.5f;
            float outerRadius = MathF.Min(width, height) * 0.5f;
            float innerRadius = BarGeometry.ResolveInnerRadius(InnerRadius, outerRadius);
            float maxLen = outerRadius - innerRadius;
            if (maxLen <= 0f) return;

            float barWidth = MathF.Max(0.5f, BarWidth);
            float startAngleDeg = StartAngle;
            float angleStep = 360f / barCount;
            bool outward = Direction == RadialSpectrumDirection.Outward;

            for (int i = 0; i < barCount; i++)
            {
                float magnitude = normalizedBars[i];
                float len = MathF.Max(1f, magnitude * maxLen);

                float r1, r2;
                if (outward)
                {
                    r1 = innerRadius;
                    r2 = innerRadius + len;
                }
                else
                {
                    r1 = outerRadius - len;
                    r2 = outerRadius;
                }

                float angleDeg = startAngleDeg + angleStep * i;
                float angleRad = angleDeg * MathF.PI / 180f;

                Matrix transform = BarGeometry.RadialBarTransform(cx, cy, r1, angleRad);
                using (canvas.PushTransform(transform))
                {
                    float half = barWidth * 0.5f;
                    canvas.DrawRectangle(new Rect(0f, -half, r2 - r1, barWidth), fill, null);
                }
            }
        }
    }
}
