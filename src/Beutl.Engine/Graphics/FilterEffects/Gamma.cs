using System.ComponentModel.DataAnnotations;

using Beutl.Engine;
using Beutl.Graphics.Shaders;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.Gamma), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Gamma : FilterEffect
{
    private const string ShaderSource =
        """
        uniform float gamma;
        uniform float strength;
        const float HALF_MAX = 65504.0;

        half4 apply(half4 color) {
            float alpha = color.a;
            if (alpha <= 0.0001) return half4(0.0);
            float3 rgb = color.rgb / alpha;

            float3 corrected = min(
                pow(max(rgb, float3(0.0)), float3(1.0 / gamma)),
                float3(HALF_MAX));
            float3 result = mix(rgb, corrected, strength);

            float3 boundedResult = clamp(result * alpha, float3(-HALF_MAX), float3(HALF_MAX));
            return half4(half3(boundedResult), half(alpha));
        }
        """;

    private static readonly SkslSource s_shaderSource =
        new(ShaderSource, ShaderDescriptionKind.CurrentPixel);

    public Gamma()
    {
        ScanProperties<Gamma>();
    }

    [Display(Name = nameof(GraphicsStrings.Amount), ResourceType = typeof(GraphicsStrings))]
    [Range(1, 300)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Amount { get; } = Property.CreateAnimatable(100f);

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
                    bindings.Uniform("gamma", Math.Clamp(Amount / 100f, 0.01f, 3f));
                    bindings.Uniform("strength", Strength / 100f);
                }));
        }
    }
}
