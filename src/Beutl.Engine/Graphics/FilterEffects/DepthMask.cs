using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;
using Beutl.Graphics3D.Camera;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

/// <summary>
/// Masks a 3D scene by linear view-space depth or outputs a normalized grayscale depth map suitable for
/// visualization or TrackMatte-based 2D/3D depth compositing.
/// </summary>
[Display(Name = nameof(GraphicsStrings.DepthMask), ResourceType = typeof(GraphicsStrings))]
public sealed partial class DepthMask : FilterEffect
{
    private static readonly SamplerState s_nearestTransparent = new(
        SamplerFilter.Nearest,
        SamplerFilter.Nearest,
        SamplerAddressMode.ClampToBorder,
        SamplerAddressMode.ClampToBorder
    );

    public DepthMask() => ScanProperties<DepthMask>();

    [Display(Name = nameof(GraphicsStrings.DepthMask_NearDistance), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(10, 1)]
    public IExpressionProperty<float> NearDistance { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.DepthMask_FarDistance), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(10, 1)]
    public IExpressionProperty<float> FarDistance { get; } = Property.CreateAnimatable(Camera3D.DefaultDistance);

    [Display(Name = nameof(GraphicsStrings.DepthMask_Feather), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(10, 1)]
    public IExpressionProperty<float> Feather { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.DepthMask_Invert), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Invert { get; } = Property.CreateAnimatable(false);

    [Display(Name = nameof(GraphicsStrings.DepthMask_OutputMode), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DepthMaskOutputMode> OutputMode { get; } =
        Property.CreateExpression(DepthMaskOutputMode.Mask);

    [StructLayout(LayoutKind.Sequential)]
    private struct Parameters
    {
        public float NearDistance;
        public float FarDistance;
        public float Feather;
        public float Invert;
        public float OutputDepthMap;
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            if (
                !context.HasDepth
                || !float.IsFinite(NearDistance)
                || !float.IsFinite(FarDistance)
                || !float.IsFinite(Feather)
            )
            {
                return;
            }

            float nearDist = MathF.Min(NearDistance, FarDistance);
            float farDist = MathF.Max(NearDistance, FarDistance);
            float feather = MathF.Max(Feather, 0f);
            bool outputDepthMap = OutputMode == DepthMaskOutputMode.DepthMap;

            context.ShaderGraph((nearDist, farDist, feather, Invert, outputDepthMap), static (graph, values) =>
            {
                ShaderImage sceneDepth = graph.SceneDepth();
                ShaderImage output = graph.Image2D("depth-mask", graph.Source);
                graph.Fullscreen("depth-mask", s_program, pass =>
                {
                    pass.SampledImage(0, graph.Source, SamplerState.LinearTransparent);
                    pass.SampledImage(1, sceneDepth, s_nearestTransparent);
                    pass.ImageParameters(2, graph.Source);
                    pass.ImageParameters(3, sceneDepth);
                    pass.ImageParameters(4, output);
                    pass.PushConstants(
                        new Parameters
                        {
                            NearDistance = values.nearDist,
                            FarDistance = values.farDist,
                            Feather = values.feather,
                            Invert = values.Invert ? 1f : 0f,
                            OutputDepthMap = values.outputDepthMap ? 1f : 0f,
                        }
                    );
                    pass.ColorAttachment(0, output);
                });
                return graph.Output(output);
            });
        }
    }

    private static readonly ShaderProgram s_program = ShaderProgram.Fullscreen(
        new ShaderSource(
            """
            #version 450
            layout(binding = 0) uniform sampler2D image;
            layout(binding = 1) uniform sampler2D sceneDepth;
            layout(binding = 2, std140) uniform Source { vec4 logical; vec4 raster; vec4 size; } src;
            layout(binding = 3, std140) uniform DepthFrame { vec4 logical; vec4 raster; vec4 size; } depthFrame;
            layout(binding = 4, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;
            layout(push_constant) uniform Values {
                float nearDistance;
                float farDistance;
                float feather;
                float invert;
                float outputDepthMap;
            } pc;
            layout(location = 0) out vec4 outColor;

            void main() {
                vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
                vec4 color = texture(image, (position - src.raster.xy) / src.raster.zw);
                float d = texture(sceneDepth, (position - depthFrame.raster.xy) / depthFrame.raster.zw).r;

                if (pc.outputDepthMap != 0.0) {
                    float span = max(pc.farDistance - pc.nearDistance, 1e-4);
                    float normalized = d > 0.0 ? clamp((d - pc.nearDistance) / span, 0.0, 1.0) : 1.0;
                    // Closer pixels are brighter by default (white = near, black = far), matching standard depth maps.
                    float v = pc.invert != 0.0 ? normalized : (1.0 - normalized);
                    outColor = vec4(v, v, v, 1.0);
                    return;
                }

                float effectiveDepth = d > 0.0 ? d : 1e20;
                float wNear = pc.feather > 0.0
                    ? smoothstep(0.0, 1.0, (effectiveDepth - pc.nearDistance) / pc.feather + 1.0)
                    : step(pc.nearDistance, effectiveDepth);
                float wFar = pc.feather > 0.0
                    ? smoothstep(0.0, 1.0, (pc.farDistance - effectiveDepth) / pc.feather + 1.0)
                    : 1.0 - step(pc.farDistance, effectiveDepth);
                float mask = clamp(wNear * wFar, 0.0, 1.0);
                if (pc.invert != 0.0)
                    mask = 1.0 - mask;

                outColor = color * mask;
            }
            """
        )
    );
}
