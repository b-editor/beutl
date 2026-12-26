using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.Media;
using Beutl.Utilities;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.DisplacementMapEffect), ResourceType = typeof(GraphicsStrings))]
public partial class DisplacementMapEffect : FilterEffect
{
    public DisplacementMapEffect()
    {
        ScanProperties<DisplacementMapEffect>();

        DisplacementMap.Value = new RadialGradientBrush
        {
            GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Colors.Transparent, 1) },
        };

        Transform.Value = new DisplacementMapTranslateTransform();
    }

    [Display(Name = nameof(GraphicsStrings.DisplacementMapEffect_MapSource), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DisplacementMapSource> MapSource { get; } =
        Property.CreateExpression(DisplacementMapSource.Brush);

    [Display(
        Name = nameof(GraphicsStrings.DisplacementMapEffect_DisplacementMap),
        ResourceType = typeof(GraphicsStrings)
    )]
    public IExpressionProperty<Brush?> DisplacementMap { get; } = Property.CreateExpression<Brush?>();

    [Display(Name = nameof(GraphicsStrings.DisplacementMapEffect_DepthNear), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(10, 1)]
    public IExpressionProperty<float> DepthNear { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.DisplacementMapEffect_DepthFar), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(10, 1)]
    public IExpressionProperty<float> DepthFar { get; } = Property.CreateAnimatable(2000f);

    [Display(Name = nameof(GraphicsStrings.DisplacementMapEffect_InvertDepth), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> InvertDepth { get; } = Property.CreateAnimatable(false);

    [Display(Name = nameof(GraphicsStrings.Transform), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DisplacementMapTransform?> Transform { get; } =
        Property.CreateExpression<DisplacementMapTransform?>();

    [Display(Name = nameof(GraphicsStrings.DisplacementMapEffect_SpreadMethod), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<GradientSpreadMethod> SpreadMethod { get; } =
        Property.CreateAnimatable(GradientSpreadMethod.Pad);

    [Display(Name = nameof(GraphicsStrings.DisplacementMapEffect_Channel), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DisplacementMapChannel> Channel { get; } =
        Property.CreateExpression(DisplacementMapChannel.Alpha);

    [Display(Name = nameof(GraphicsStrings.DisplacementMapEffect_Signed), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Signed { get; } = Property.CreateExpression(false);

    [Display(
        Name = nameof(GraphicsStrings.DisplacementMapEffect_ShowDisplacementMap),
        ResourceType = typeof(GraphicsStrings)
    )]
    public IExpressionProperty<bool> ShowDisplacementMap { get; } = Property.CreateAnimatable(false);

    internal static void RenderAndCommitReplacement<TState>(
        CustomFilterEffectContext context,
        int index,
        EffectTarget original,
        EffectTarget replacement,
        TState state,
        Action<TState> draw
    )
    {
        try
        {
            draw(state);
        }
        catch (Exception ex)
        {
            ExceptionDispatchInfo primary = ExceptionDispatchInfo.Capture(ex);
            try
            {
                replacement.Dispose();
            }
            catch (Exception cleanupFailure)
            {
                ex.Data["DisplacementMapReplacementCleanupFailure"] = cleanupFailure;
            }

            primary.Throw();
        }

        context.Targets[index] = replacement;
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            if (MapSource == DisplacementMapSource.SceneDepth)
            {
                ApplyDepthDisplacement(context);
                return;
            }

            Brush.Resource? displacementMap = DisplacementMap;
            if (displacementMap is null)
                return;

            if (ShowDisplacementMap)
            {
                context.CustomEffect(displacementMap, static (brush, effectContext) =>
                {
                    for (int i = 0; i < effectContext.Targets.Count; i++)
                    {
                        EffectTarget effectTarget = effectContext.Targets[i];
                        // Create target first so the map brush uses the buffer's post-clamp density.
                        var newTarget = effectContext.CreateTarget(effectTarget.Bounds, effectTarget);
                        if (newTarget.IsEmpty)
                        {
                            newTarget.Dispose();
                            continue;
                        }

                        RenderAndCommitReplacement(
                            effectContext,
                            i,
                            effectTarget,
                            newTarget,
                            (Context: effectContext, Brush: brush, Original: effectTarget, Replacement: newTarget),
                            static state =>
                            {
                                float w = state.Replacement.Placement.Scale.Value;
                                using SKShader displacementMapShader = DisplacementMapShaderFactory.CreateOrTransparent(
                                    state.Context,
                                    state.Brush,
                                    new Rect(state.Original.Bounds.Size),
                                    w
                                );

                                using (var paint = new SKPaint())
                                using (var canvas = state.Context.Open(state.Replacement))
                                {
                                    paint.Shader = displacementMapShader;
                                    canvas.Clear();
                                    // The base CTM CreateScale(w) maps the logical DrawRect onto the full
                                    // ceil(bounds × w) device buffer; no manual prescale. w == 1 = bare logical rect.
                                    canvas.Canvas.DrawRect(
                                        new SKRect(0, 0, state.Original.Bounds.Width, state.Original.Bounds.Height),
                                        paint
                                    );
                                }
                            }
                        );
                    }
                });
            }
            else if (Transform is { } transform)
            {
                transform.ApplyTo(displacementMap, SpreadMethod, Channel, Signed, context);
            }
        }

        private void ApplyDepthDisplacement(FilterEffectContext context)
        {
            if (!context.HasDepth || !float.IsFinite(DepthNear) || !float.IsFinite(DepthFar))
                return;

            float nearDist = MathF.Min(DepthNear, DepthFar);
            float farDist = MathF.Max(DepthNear, DepthFar);

            int mode = 0;
            Vector2 vector = default;
            float angle = 0f;
            Vector2 center = default;
            if (!ShowDisplacementMap)
            {
                switch (Transform)
                {
                    case DisplacementMapTranslateTransform.Resource translate:
                        mode = 0;
                        vector = new Vector2(translate.X, translate.Y);
                        break;
                    case DisplacementMapScaleTransform.Resource scale:
                        mode = 1;
                        vector = new Vector2(scale.Scale * scale.ScaleX / 10000f, scale.Scale * scale.ScaleY / 10000f);
                        center = new Vector2(scale.CenterX, scale.CenterY);
                        break;
                    case DisplacementMapRotationTransform.Resource rotation:
                        mode = 2;
                        angle = MathUtilities.Deg2Rad(rotation.Rotation);
                        center = new Vector2(rotation.CenterX, rotation.CenterY);
                        break;
                    default:
                        return;
                }
            }

            SamplerAddressMode addressMode = SpreadMethod switch
            {
                GradientSpreadMethod.Repeat => SamplerAddressMode.Repeat,
                GradientSpreadMethod.Reflect => SamplerAddressMode.MirroredRepeat,
                GradientSpreadMethod.Decal => SamplerAddressMode.ClampToBorder,
                _ => SamplerAddressMode.ClampToEdge,
            };
            var sourceSampler = new SamplerState(SamplerFilter.Linear, SamplerFilter.Linear, addressMode, addressMode);

            context.ShaderGraph(
                (
                    nearDist,
                    farDist,
                    InvertDepth,
                    Signed,
                    ShowDisplacementMap,
                    mode,
                    vector,
                    angle,
                    center,
                    sourceSampler
                ),
                static (graph, values) =>
                {
                    ShaderImage sceneDepth = graph.SceneDepth();
                    ShaderImage output = graph.Image2D("depth-displacement", graph.Source);
                    graph.Fullscreen("depth-displacement", s_depthDisplacementProgram, pass =>
                    {
                        pass.SampledImage(0, graph.Source, values.sourceSampler);
                        pass.SampledImage(1, sceneDepth, s_nearestTransparent);
                        pass.ImageParameters(2, graph.Source);
                        pass.ImageParameters(3, sceneDepth);
                        pass.ImageParameters(4, output);
                        pass.PushConstants(
                            new DepthDisplacementPushConstants
                            {
                                DepthNear = values.nearDist,
                                DepthFar = values.farDist,
                                InvertDepth = values.InvertDepth ? 1f : 0f,
                                Signed = values.Signed ? 1f : 0f,
                                ShowMap = values.ShowDisplacementMap ? 1f : 0f,
                                Mode = values.mode,
                                Angle = values.angle,
                                Padding = 0f,
                                Vector = values.vector,
                                Center = values.center,
                            }
                        );
                        pass.ColorAttachment(0, output);
                    });
                    return graph.Output(output);
                }
            );
        }
    }

    private static readonly SamplerState s_nearestTransparent = new(
        SamplerFilter.Nearest,
        SamplerFilter.Nearest,
        SamplerAddressMode.ClampToBorder,
        SamplerAddressMode.ClampToBorder
    );

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthDisplacementPushConstants
    {
        public float DepthNear;
        public float DepthFar;
        public float InvertDepth;
        public float Signed;
        public float ShowMap;
        public float Mode;
        public float Angle;
        public float Padding;
        public Vector2 Vector;
        public Vector2 Center;
    }

    private static readonly ShaderProgram s_depthDisplacementProgram = ShaderProgram.Fullscreen(
        new ShaderSource(
            """
            #version 450
            layout(binding = 0) uniform sampler2D image;
            layout(binding = 1) uniform sampler2D sceneDepth;
            layout(binding = 2, std140) uniform Source { vec4 logical; vec4 raster; vec4 size; } src;
            layout(binding = 3, std140) uniform DepthFrame { vec4 logical; vec4 raster; vec4 size; } depthFrame;
            layout(binding = 4, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;
            layout(push_constant) uniform Values {
                float depthNear;
                float depthFar;
                float invertDepth;
                float signedMode;
                float showMap;
                float mode;
                float angle;
                float padding;
                vec2 vec;
                vec2 center;
            } pc;
            layout(location = 0) out vec4 outColor;

            void main() {
                vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
                float d = texture(sceneDepth, (position - depthFrame.raster.xy) / depthFrame.raster.zw).r;
                float span = max(pc.depthFar - pc.depthNear, 1e-4);
                float normalized = d > 0.0 ? clamp((d - pc.depthNear) / span, 0.0, 1.0) : 1.0;
                float disp = pc.invertDepth != 0.0 ? normalized : (1.0 - normalized);

                if (pc.showMap != 0.0) {
                    outColor = vec4(disp, disp, disp, 1.0);
                    return;
                }

                if (pc.signedMode != 0.0)
                    disp = disp * 2.0 - 1.0;

                vec2 localPos = position - src.logical.xy;
                vec2 pivot = src.logical.zw * 0.5 + pc.center;
                vec2 sampleLocal;
                if (pc.mode < 0.5) {
                    sampleLocal = localPos + pc.vec * disp;
                } else if (pc.mode < 1.5) {
                    vec2 s = max(mix(vec2(1.0), pc.vec, disp), vec2(0.001));
                    sampleLocal = (localPos - pivot) / s + pivot;
                } else {
                    float a = pc.angle * disp;
                    vec2 rot = vec2(cos(a), sin(a));
                    vec2 rel = localPos - pivot;
                    sampleLocal = vec2(rel.x * rot.x - rel.y * rot.y, rel.x * rot.y + rel.y * rot.x) + pivot;
                }

                vec2 samplePos = src.logical.xy + sampleLocal;
                outColor = texture(image, (samplePos - src.raster.xy) / src.raster.zw);
            }
            """
        )
    );
}
