using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.ColorShift), ResourceType = typeof(GraphicsStrings))]
public partial class ColorShift : FilterEffect
{
    private const string ShaderSource =
        """
        uniform shader src;
        uniform float2 redOffset;
        uniform float2 greenOffset;
        uniform float2 blueOffset;
        uniform float2 alphaOffset;

        half4 main(float2 fragCoord) {
            float2 redCoord   = fragCoord - redOffset;
            float2 greenCoord = fragCoord - greenOffset;
            float2 blueCoord  = fragCoord - blueOffset;
            float2 alphaCoord = fragCoord - alphaOffset;

            float red   = src.eval(redCoord).r;
            float green = src.eval(greenCoord).g;
            float blue  = src.eval(blueCoord).b;
            float alpha = src.eval(alphaCoord).a;

            return half4(red, green, blue, alpha);
        }
        """;

    private static readonly SkslSource s_shaderSource =
        new(ShaderSource, ShaderDescriptionKind.WholeSource);

    public ColorShift()
    {
        ScanProperties<ColorShift>();
    }

    [Display(Name = nameof(GraphicsStrings.ColorShift_RedOffset), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PixelPoint> RedOffset { get; } = Property.CreateAnimatable<PixelPoint>();

    [Display(Name = nameof(GraphicsStrings.ColorShift_GreenOffset), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PixelPoint> GreenOffset { get; } = Property.CreateAnimatable<PixelPoint>();

    [Display(Name = nameof(GraphicsStrings.ColorShift_BlueOffset), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PixelPoint> BlueOffset { get; } = Property.CreateAnimatable<PixelPoint>();

    [Display(Name = nameof(GraphicsStrings.ColorShift_AlphaOffset), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PixelPoint> AlphaOffset { get; } = Property.CreateAnimatable<PixelPoint>();

    // The shader reads the nearest pixel, which at half a pixel is either side, so the device offset is made whole here.
    private static void BindOffset(ShaderBindingBuilder bindings, string name, PixelPoint value, Vector2 bias)
    {
        bindings.Uniform(
            name,
            new Vector4(value.X, value.Y, bias.X, bias.Y),
            static (writer, state, execution) =>
            {
                float scale = execution.OutputPlacement.Scale.Value;
                writer.Set(new Vector2(Whole(state.X * scale, state.Z), Whole(state.Y * scale, state.W)));
            });

        static float Whole(float value, float bias) => MathF.Truncate(value + MathF.CopySign(bias, value));
    }

    private readonly record struct ColorShiftOffsets(
        PixelPoint RedOffset,
        PixelPoint GreenOffset,
        PixelPoint BlueOffset,
        PixelPoint AlphaOffset)
    {
        public Rect TransformBounds(Rect bounds)
            => bounds.Translate(RedOffset.ToPoint(1))
                .Union(bounds.Translate(GreenOffset.ToPoint(1)))
                .Union(bounds.Translate(BlueOffset.ToPoint(1)))
                .Union(bounds.Translate(AlphaOffset.ToPoint(1)));

        public Rect GetRequiredInputBounds(Rect bounds)
            => bounds.Translate(-RedOffset.ToPoint(1))
                .Union(bounds.Translate(-GreenOffset.ToPoint(1)))
                .Union(bounds.Translate(-BlueOffset.ToPoint(1)))
                .Union(bounds.Translate(-AlphaOffset.ToPoint(1)));

        // Toward zero stays inside the declared bounds only along an axis where some channel stays or goes the other
        // way. Where all go one way, the offset goes to the nearest pixel, a tie toward zero.
        public Vector2 RoundingBias
        {
            get
            {
                return new Vector2(
                    Bias(RedOffset.X, GreenOffset.X, BlueOffset.X, AlphaOffset.X),
                    Bias(RedOffset.Y, GreenOffset.Y, BlueOffset.Y, AlphaOffset.Y));

                // The margin keeps a product a rounding error short of a whole pixel on that pixel.
                static float Bias(int a, int b, int c, int d)
                    => Math.Min(Math.Min(a, b), Math.Min(c, d)) > 0 || Math.Max(Math.Max(a, b), Math.Max(c, d)) < 0
                        ? 0.499f
                        : 0.001f;
            }
        }
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            var offsets = new ColorShiftOffsets(
                RedOffset,
                GreenOffset,
                BlueOffset,
                AlphaOffset);
            RenderBoundsContract bounds = RenderBoundsContract.Create(
                offsets,
                static (state, bounds) => state.TransformBounds(bounds),
                static (state, bounds) => state.GetRequiredInputBounds(bounds));

            Vector2 bias = offsets.RoundingBias;

            context.Shader(ShaderDescription.WholeSource(
                s_shaderSource,
                bounds,
                bindings =>
                {
                    BindOffset(bindings, "redOffset", RedOffset, bias);
                    BindOffset(bindings, "greenOffset", GreenOffset, bias);
                    BindOffset(bindings, "blueOffset", BlueOffset, bias);
                    BindOffset(bindings, "alphaOffset", AlphaOffset, bias);
                },
                SKShaderTileMode.Decal));
        }
    }
}
