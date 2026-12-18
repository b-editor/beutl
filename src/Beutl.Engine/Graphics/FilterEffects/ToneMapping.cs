using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics.Shaders;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.ToneMapping), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ToneMapping : FilterEffect
{
    private const string ReinhardSource =
        """
        uniform float exposure;
        const float HALF_MAX = 65504.0;

        float3 curve(float3 c) {
            return c / (float3(1.0) + c);
        }

        half4 apply(half4 color) {
            float alpha = color.a;
            if (alpha <= 0.0001) return half4(0.0);
            float3 c = max(color.rgb / alpha, float3(0.0)) * exp2(exposure);

            float3 mapped = clamp(curve(c), float3(0.0), float3(HALF_MAX));
            float3 boundedResult = clamp(mapped * alpha, float3(-HALF_MAX), float3(HALF_MAX));
            return half4(half3(boundedResult), half(alpha));
        }
        """;

    private const string AcesSource =
        """
        uniform float exposure;
        const float HALF_MAX = 65504.0;

        float3 curve(float3 c) {
            return clamp((c * (2.51 * c + 0.03)) / (c * (2.43 * c + 0.59) + 0.14), float3(0.0), float3(1.0));
        }

        half4 apply(half4 color) {
            float alpha = color.a;
            if (alpha <= 0.0001) return half4(0.0);
            float3 c = max(color.rgb / alpha, float3(0.0)) * exp2(exposure);

            float3 mapped = clamp(curve(c), float3(0.0), float3(HALF_MAX));
            float3 boundedResult = clamp(mapped * alpha, float3(-HALF_MAX), float3(HALF_MAX));
            return half4(half3(boundedResult), half(alpha));
        }
        """;

    private const string HableSource =
        """
        uniform float exposure;
        const float HALF_MAX = 65504.0;

        float3 hablePartial(float3 x) {
            float A = 0.15;
            float B = 0.50;
            float C = 0.10;
            float D = 0.20;
            float E = 0.02;
            float F = 0.30;
            return ((x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F)) - E / F;
        }

        float3 curve(float3 c) {
            return hablePartial(c) / hablePartial(float3(11.2));
        }

        half4 apply(half4 color) {
            float alpha = color.a;
            if (alpha <= 0.0001) return half4(0.0);
            float3 c = max(color.rgb / alpha, float3(0.0)) * exp2(exposure);

            float3 mapped = clamp(curve(c), float3(0.0), float3(HALF_MAX));
            float3 boundedResult = clamp(mapped * alpha, float3(-HALF_MAX), float3(HALF_MAX));
            return half4(half3(boundedResult), half(alpha));
        }
        """;

    private static readonly SkslSource s_reinhardSource =
        new(ReinhardSource, ShaderDescriptionKind.CurrentPixel);

    private static readonly SkslSource s_acesSource =
        new(AcesSource, ShaderDescriptionKind.CurrentPixel);

    private static readonly SkslSource s_hableSource =
        new(HableSource, ShaderDescriptionKind.CurrentPixel);

    public ToneMapping()
    {
        ScanProperties<ToneMapping>();
    }

    [Display(Name = nameof(GraphicsStrings.ToneMapping_Operator), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ToneMappingOperator> Operator { get; } =
        Property.CreateExpression(ToneMappingOperator.Reinhard);

    [Display(Name = nameof(GraphicsStrings.ColorGrading_Exposure), ResourceType = typeof(GraphicsStrings))]
    [Range(-10f, 10f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Exposure { get; } = Property.CreateAnimatable(0f);

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            SkslSource source = Operator switch
            {
                ToneMappingOperator.Aces => s_acesSource,
                ToneMappingOperator.Hable => s_hableSource,
                _ => s_reinhardSource,
            };
            context.Shader(ShaderDescription.CurrentPixel(
                source,
                bindings => bindings.Uniform("exposure", Exposure)));
        }
    }
}
