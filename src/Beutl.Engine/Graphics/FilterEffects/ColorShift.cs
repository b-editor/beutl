using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.Media;
using Beutl.Services;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.ColorShift), ResourceType = typeof(GraphicsStrings))]
public partial class ColorShift : FilterEffect, IHasInitialValues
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

    void IHasInitialValues.SetInitialValues()
    {
        RedOffset.Value = new PixelPoint(-8, 0);
        BlueOffset.Value = new PixelPoint(8, 0);
    }

    // The shader reads the nearest pixel, and at half a pixel that is either side. So the offset on the device is a
    // whole one, toward zero, where the declared bounds hold the picture as long as one channel stays in place.
    private static void BindOffset(ShaderBindingBuilder bindings, string name, PixelPoint value)
    {
        bindings.Uniform(
            name,
            new Vector2(value.X, value.Y),
            static (writer, offset, execution) =>
            {
                Vector2 device = offset * execution.OutputPlacement.Scale.Value;
                writer.Set(new Vector2(Whole(device.X), Whole(device.Y)));
            });

        // The margin keeps a product that is a rounding error short of a whole pixel on that pixel.
        static float Whole(float value) => MathF.Truncate(value + MathF.CopySign(0.001f, value));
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

            context.Shader(ShaderDescription.WholeSource(
                s_shaderSource,
                bounds,
                bindings =>
                {
                    BindOffset(bindings, "redOffset", RedOffset);
                    BindOffset(bindings, "greenOffset", GreenOffset);
                    BindOffset(bindings, "blueOffset", BlueOffset);
                    BindOffset(bindings, "alphaOffset", AlphaOffset);
                },
                SKShaderTileMode.Decal));
        }
    }
}
