using System.ComponentModel.DataAnnotations;

using Beutl.Engine;
using Beutl.Graphics.Shaders;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.Threshold), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Threshold : FilterEffect
{
    private const string ShaderSource =
        """
        uniform float threshold;
        uniform float smoothness;
        uniform float strength;

        const float3 LUMA = float3(0.2126, 0.7152, 0.0722);

        half4 apply(half4 color) {
            float3 rgb = color.rgb;

            float luma = dot(rgb, LUMA);
            float lower = threshold - smoothness * 0.5;
            float upper = threshold + smoothness * 0.5;

            // smoothstep over a zero-width band differs by backend (Skia's CPU returns NaN, Metal 0), so the
            // collapsed band is written out: 0.5 at the threshold, as any positive width gives, and a hard step.
            float t = upper > lower
                ? smoothstep(lower, upper, luma)
                : (luma < threshold ? 0.0 : (luma > threshold ? 1.0 : 0.5));

            t = mix(luma, t, strength);
            return half4(t);
        }
        """;

    private static readonly SkslSource s_shaderSource =
        new(ShaderSource, ShaderDescriptionKind.CurrentPixel);

    public Threshold()
    {
        ScanProperties<Threshold>();
    }

    [Display(Name = nameof(GraphicsStrings.Amount), ResourceType = typeof(GraphicsStrings))]
    [Range(0, 100)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Value { get; } = Property.CreateAnimatable(50f);

    [Display(Name = nameof(GraphicsStrings.Smoothing), ResourceType = typeof(GraphicsStrings))]
    [Range(0, 100)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Smoothness { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.Strength), ResourceType = typeof(GraphicsStrings))]
    [Range(0, 100)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Strength { get; } = Property.CreateAnimatable(100f);

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            context.Shader(ShaderDescription.CurrentPixel(
                s_shaderSource,
                bindings =>
                {
                    bindings.Uniform("threshold", Value / 100f);
                    bindings.Uniform("smoothness", Smoothness / 100f);
                    bindings.Uniform("strength", Strength / 100f);
                }));
        }
    }
}
