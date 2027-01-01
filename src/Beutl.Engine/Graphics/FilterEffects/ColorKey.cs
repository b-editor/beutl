using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.ColorKey), ResourceType = typeof(GraphicsStrings))]
public partial class ColorKey : FilterEffect
{
    private const string ShaderSource =
        """
        uniform float3 keyColor;
        uniform float range;
        uniform float boundary;

        // A solid fill reaches this shader quantized onto an 8-bit colour grid, so a pixel that was
        // authored as the key colour arrives up to one 8-bit step away from the uniform. Matching on
        // exact equality would make the mask depend on that, and it also leaves the smoothstep edges
        // equal, which the shading languages do not define.
        const half kMatchTolerance = 1.0 / 255.0;

        half calcLuma(half3 value) {
            return dot(value, half3(0.2126, 0.7152, 0.0722));
        }

        half4 apply(half4 color) {
            half alpha = color.a;
            if (alpha <= 0.0001) return half4(0.0);
            half3 rgb = color.rgb / alpha;

            half luma = calcLuma(rgb);
            half keyLuma = calcLuma(keyColor);

            half diff = abs(luma - keyLuma);
            half edge0 = range + kMatchTolerance;
            half edge1 = edge0 + max(boundary, kMatchTolerance);
            half mask = smoothstep(edge0, edge1, diff);

            return color * mask;
        }
        """;

    private static readonly SkslSource s_shaderSource =
        new(ShaderSource, ShaderDescriptionKind.CurrentPixel);

    public ColorKey()
    {
        ScanProperties<ColorKey>();
    }

    [Display(Name = nameof(GraphicsStrings.Color), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Colors.Black);

    [Display(Name = nameof(GraphicsStrings.ColorKey_Range), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Range { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.ColorKey_Boundary), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Boundary { get; } = Property.CreateAnimatable(2f);

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            context.Shader(ShaderDescription.CurrentPixel(
                s_shaderSource,
                bindings =>
                {
                    bindings.Uniform("keyColor", Color.ToLinear().AsVector3());
                    bindings.Uniform("range", Range / 100f);
                    bindings.Uniform("boundary", Boundary / 100f);
                }));
        }
    }
}
