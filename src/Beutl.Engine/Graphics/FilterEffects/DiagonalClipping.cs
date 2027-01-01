using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Utilities;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.DiagonalClipping), ResourceType = typeof(GraphicsStrings))]
public sealed partial class DiagonalClipping : FilterEffect
{
    private const string ShaderSource =
        """
        uniform shader src;
        uniform float2 center;
        uniform float2 normal;
        uniform float position;
        uniform float width;
        uniform float band;
        uniform float workingScale;

        // Exact area of the pixel square on the positive side of the line. The central branch also
        // handles horizontal/vertical lines without dividing by their zero minor component.
        float coverage(float distance) {
            float2 n = abs(normal);
            float major = max(n.x, n.y);
            float minor = min(n.x, n.y);
            float d = abs(distance) * workingScale;
            float halfSpan = (major + minor) * 0.5;
            float tail = 0.0;
            if (d < halfSpan) {
                if (d <= (major - minor) * 0.5) {
                    tail = 0.5 - d / major;
                } else {
                    float edge = halfSpan - d;
                    tail = edge * edge / (2.0 * major * minor);
                }
            }
            return distance >= 0.0 ? 1.0 - tail : tail;
        }

        half4 main(float2 coord) {
            float distance = dot((coord - center) / workingScale, normal) - position;
            float alpha;
            if (band == 0.0) {
                alpha = coverage(distance);
            } else {
                float halfWidth = width * 0.5;
                alpha = clamp(coverage(distance + halfWidth) - coverage(distance - halfWidth), 0.0, 1.0);
                if (band < 0.0) {
                    alpha = 1.0 - alpha;
                }
            }
            return src.eval(coord) * half(alpha);
        }
        """;

    private static readonly SkslSource s_shaderSource =
        new(ShaderSource, ShaderDescriptionKind.WholeSource);

    public DiagonalClipping()
    {
        ScanProperties<DiagonalClipping>();
    }

    [Display(Name = nameof(GraphicsStrings.Angle), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> Angle { get; } = Property.CreateAnimatable(45f);

    [Display(Name = nameof(GraphicsStrings.Position), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Position { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.DiagonalClipping_Keep), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DiagonalClippingKeep> Keep { get; } = Property.CreateExpression(DiagonalClippingKeep.OneSide);

    [Display(Name = nameof(GraphicsStrings.DiagonalClipping_BandWidth), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [UsedWhen(nameof(Keep), DiagonalClippingKeep.InsideBand, DiagonalClippingKeep.OutsideBand)]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable(200f);

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        if (!context.Contains(nameof(Keep)) && Keep.Value == DiagonalClippingKeep.OneSide && PersistedMembers.Has(context, nameof(Width)))
            ReadSignedWidth(context);
    }

    // Before there was a choice, the sign of the width was it: 0 kept one side, more kept the band and less what is around it.
    private void ReadSignedWidth(ICoreSerializationContext context)
    {
        float width = context.GetValue<float>(nameof(Width));
        // As they were saved. Those of the property are not below 0.
        float[] saved = context.GetValue<Dictionary<string, IPropertyAnimation>>("Animations")?.GetValueOrDefault(nameof(Width))
            is KeyFrameAnimation<float> animation
            ? [.. animation.KeyFrames.OfType<KeyFrame<float>>().Select(keyFrame => keyFrame.Value.Value)]
            : [];
        float[] widths = saved.Length > 0 ? saved : [width];
        if (!Width.HasExpression && widths.All(value => value == 0))
        {
            Width.Value = Width.DefaultValue;
            return;
        }

        if (widths.Any(value => value > 0) || widths.All(value => value == 0))
        {
            Keep.Value = DiagonalClippingKeep.InsideBand;
            return;
        }

        Keep.Value = DiagonalClippingKeep.OutsideBand;
        Width.Value = -width;
        foreach ((KeyFrame<float> keyFrame, float value) in (Width.GetKeyFrameAnimation()?.KeyFrames.OfType<KeyFrame<float>>() ?? []).Zip(saved))
            keyFrame.Value.Value = -value;
    }

    private readonly record struct ClipParameters(Vector2 Normal, float Position, DiagonalClippingKeep Keep, float Width)
    {
        public bool HitTest(RenderHitTestContext context, Point point)
        {
            if (!context.OutputBounds.ContainsExclusive(point))
                return false;

            Vector offset = point - context.OutputBounds.Center;
            float distance = (offset.X * Normal.X) + (offset.Y * Normal.Y) - Position;
            bool kept = Keep switch
            {
                DiagonalClippingKeep.InsideBand => Width > 0 && MathF.Abs(distance) <= Width / 2f,
                DiagonalClippingKeep.OutsideBand => MathF.Abs(distance) >= Width / 2f,
                _ => distance >= 0f,
            };
            return kept && RenderHitTestContract.AnyInputAccepts(context.Inputs, point);
        }
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            float angle = float.IsFinite(Angle) ? Angle % 360f : 0f;
            (float sin, float cos) = MathF.SinCos(MathUtilities.Deg2Rad(angle));
            var parameters = new ClipParameters(
                new Vector2(-sin, cos),
                float.IsFinite(Position) ? Position : 0f,
                Keep,
                float.IsFinite(Width) ? Math.Max(Width, 0) : 0f);

            context.Shader(ShaderDescription.WholeSource(
                s_shaderSource,
                RenderBoundsContract.Identity,
                bindings =>
                {
                    bindings.Uniform("normal", parameters.Normal);
                    bindings.Uniform("position", parameters.Position);
                    bindings.Uniform("width", parameters.Width);
                    bindings.Uniform("band", parameters.Keep switch
                    {
                        DiagonalClippingKeep.InsideBand => 1f,
                        DiagonalClippingKeep.OutsideBand => -1f,
                        _ => 0f,
                    });
                    bindings.Uniform("workingScale", 0, static (writer, _, execution) => writer.Set(execution.OutputPlacement.Scale.Value));
                    bindings.Uniform("center", 0, static (writer, _, execution) =>
                    {
                        // Anchor to the complete logical source, including when only part of it is requested.
                        Vector center = execution.OutputBounds.Center - execution.OutputPlacement.LogicalOrigin;
                        writer.Set(new Vector2(center.X, center.Y) * execution.OutputPlacement.Scale.Value);
                    });
                },
                SKShaderTileMode.Decal,
                hitTest: RenderHitTestContract.Custom(
                    parameters,
                    static (state, hitTest, point) => state.HitTest(hitTest, point))));
        }
    }
}
