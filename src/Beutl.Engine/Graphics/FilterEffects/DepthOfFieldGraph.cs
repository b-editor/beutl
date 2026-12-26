using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Effects;

internal readonly record struct DepthOfFieldParameters(
    float Radius,
    float FocusDistance,
    float FocusRange,
    bool IsOrthographic,
    BokehShape Shape,
    int Sides,
    float Rotation,
    float Highlight,
    BokehQuality Quality,
    float Density,
    bool ClampToBounds,
    bool PreserveDepth
);

/// <summary>
/// Shared Vulkan <see cref="ShaderGraphDescription"/> builder for depth-aware bokeh depth of field,
/// used by both <see cref="Bokeh"/> (2D filter) and <see cref="Graphics3D.Camera.PerspectiveCamera"/> (3D camera DoF).
/// </summary>
internal static class DepthOfFieldGraph
{
    private static readonly SamplerState s_nearestTransparent = new(
        SamplerFilter.Nearest,
        SamplerFilter.Nearest,
        SamplerAddressMode.ClampToBorder,
        SamplerAddressMode.ClampToBorder
    );

    public static ShaderGraphDescription Build(DepthOfFieldParameters parameters) =>
        ShaderGraphBuilder.Build(parameters, static (graph, values) =>
        {
            if (values.PreserveDepth)
                graph.PreserveDepth();

            ShaderImage sceneDepth = graph.SceneDepth();
            int rings = values.Quality switch
            {
                BokehQuality.Low => 4,
                BokehQuality.High => 8,
                _ => 6,
            };
            Vector4[] sampleData = Bokeh.CreateSamples(values.Shape, values.Sides, values.Rotation, rings);
            ShaderBuffer samples = graph.Buffer<Vector4>("dof-samples", sampleData);

            float padding = values.ClampToBounds ? 0f : values.Radius;
            SamplerState colorSampler = values.ClampToBounds
                ? SamplerState.LinearClamp
                : SamplerState.LinearTransparent;
            SamplerState depthSampler = values.ClampToBounds ? SamplerState.NearestClamp : s_nearestTransparent;

            ShaderImage preparedColor = graph.Image2D(
                "dof-prepared",
                graph.Source,
                TextureFormat.RGBA16Float,
                padding: padding
            );
            ShaderImage cocMap = graph.Image2D("dof-coc", preparedColor, TextureFormat.R16Float);

            graph.Fullscreen("dof-prepare", s_prepare, pass =>
            {
                pass.SampledImage(0, graph.Source, colorSampler);
                pass.SampledImage(1, sceneDepth, depthSampler);
                pass.ImageParameters(2, graph.Source);
                pass.ImageParameters(3, sceneDepth);
                pass.ImageParameters(4, preparedColor);
                pass.PushConstants(
                    new PrepareConstants
                    {
                        FocusDistance = MathF.Max(values.FocusDistance, 0.001f),
                        FocusRange = MathF.Max(values.FocusRange, 0f),
                        MaxRadius = values.Radius,
                        Highlight = MathF.Max(values.Highlight, 0f),
                        IsOrthographic = values.IsOrthographic ? 1f : 0f,
                        ClampToBounds = values.ClampToBounds ? 1f : 0f,
                    }
                );
                pass.ColorAttachment(0, preparedColor);
                pass.ColorAttachment(1, cocMap);
            });

            // Coarse separable min-CoC dilation so blurry foreground spreads cleanly over sharp background.
            const float TileScale = 0.25f;
            ShaderImage nearTileH = graph.Image2D(
                "dof-near-tile-h",
                cocMap,
                TextureFormat.R16Float,
                resolutionScale: TileScale
            );
            ShaderImage nearTileV = graph.Image2D(
                "dof-near-tile-v",
                cocMap,
                TextureFormat.R16Float,
                resolutionScale: TileScale
            );

            graph.Fullscreen("dof-near-tile-h", s_dilateNear, pass =>
            {
                pass.SampledImage(0, cocMap, SamplerState.NearestClamp);
                pass.ImageParameters(1, cocMap);
                pass.ImageParameters(2, nearTileH);
                pass.PushConstants(new Vector4(values.Radius, 1f, 0f, 0f));
                pass.ColorAttachment(0, nearTileH);
            });

            graph.Fullscreen("dof-near-tile-v", s_dilateNear, pass =>
            {
                pass.SampledImage(0, nearTileH, SamplerState.NearestClamp);
                pass.ImageParameters(1, nearTileH);
                pass.ImageParameters(2, nearTileV);
                pass.PushConstants(new Vector4(values.Radius, 0f, 1f, 0f));
                pass.ColorAttachment(0, nearTileV);
            });

            float gatherScale = values.Radius * values.Density > 32f ? 0.5f : 1f;
            ShaderImage farLayer = graph.Image2D(
                "dof-far",
                preparedColor,
                TextureFormat.RGBA16Float,
                resolutionScale: gatherScale
            );
            ShaderImage nearLayer = graph.Image2D(
                "dof-near",
                preparedColor,
                TextureFormat.RGBA16Float,
                resolutionScale: gatherScale
            );

            graph.Fullscreen("dof-gather", s_gather, pass =>
            {
                pass.SampledImage(0, preparedColor, colorSampler);
                pass.SampledImage(1, cocMap, SamplerState.NearestClamp);
                pass.SampledImage(2, nearTileV, SamplerState.LinearClamp);
                pass.ImageParameters(3, preparedColor);
                pass.ImageParameters(4, cocMap);
                pass.ImageParameters(5, nearTileV);
                pass.ImageParameters(6, farLayer);
                pass.StorageBuffer(7, samples, ResourceAccess.Read);
                pass.PushConstants(values.Radius);
                pass.ColorAttachment(0, farLayer);
                pass.ColorAttachment(1, nearLayer);
            });

            ShaderImage output = graph.Image2D("dof-output", preparedColor, TextureFormat.RGBA16Float);
            graph.Fullscreen("dof-composite", s_composite, pass =>
            {
                pass.SampledImage(0, graph.Source, colorSampler);
                pass.SampledImage(1, cocMap, SamplerState.NearestClamp);
                pass.SampledImage(2, farLayer, SamplerState.LinearClamp);
                pass.SampledImage(3, nearLayer, SamplerState.LinearClamp);
                pass.ImageParameters(4, graph.Source);
                pass.ImageParameters(5, cocMap);
                pass.ImageParameters(6, farLayer);
                pass.ImageParameters(7, nearLayer);
                pass.ImageParameters(8, output);
                pass.ColorAttachment(0, output);
            });

            return graph.Output(output);
        });

    [StructLayout(LayoutKind.Sequential)]
    private struct PrepareConstants
    {
        public float FocusDistance;
        public float FocusRange;
        public float MaxRadius;
        public float Highlight;
        public float IsOrthographic;
        public float ClampToBounds;
    }

    private static readonly ShaderProgram s_prepare = ShaderProgram.Fullscreen(
        new ShaderSource(
            $$"""
            #version 450
            layout(binding = 0) uniform sampler2D image;
            layout(binding = 1) uniform sampler2D sceneDepth;
            layout(binding = 2, std140) uniform Source { vec4 logical; vec4 raster; vec4 size; } src;
            layout(binding = 3, std140) uniform DepthFrame { vec4 logical; vec4 raster; vec4 size; } depthFrame;
            layout(binding = 4, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;
            layout(push_constant) uniform Values {
                float focusDistance;
                float focusRange;
                float maxRadius;
                float highlight;
                float isOrthographic;
                float clampToBounds;
            } pc;
            layout(location = 0) out vec4 outColor;
            layout(location = 1) out float outCoC;
            {{GlslSnippets.Luminance}}

            void main() {
                vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
                vec2 srcUv = (position - src.raster.xy) / src.raster.zw;
                vec2 depthUv = (position - depthFrame.raster.xy) / depthFrame.raster.zw;

                vec4 c = texture(image, srcUv);
                if (pc.highlight > 0.0) {
                    float lum = straightLuminance(c);
                    c.rgb *= 1.0 + pc.highlight * smoothstep(0.5, 1.0, lum);
                }
                outColor = c;

                float d = texture(sceneDepth, depthUv).r;
                if (d <= 0.0) {
                    outCoC = pc.maxRadius;
                    return;
                }

                float halfRange = pc.focusRange * 0.5;
                float diff = d - pc.focusDistance;
                if (abs(diff) <= halfRange) {
                    outCoC = 0.0;
                    return;
                }

                float excess = diff > 0.0 ? diff - halfRange : diff + halfRange;
                float coc = pc.isOrthographic != 0.0
                    ? pc.maxRadius * (excess / max(pc.focusDistance, 1.0))
                    : pc.maxRadius * (excess / max(d, 1e-4));
                outCoC = clamp(coc, -pc.maxRadius, pc.maxRadius);
            }
            """
        )
    );

    private static readonly ShaderProgram s_dilateNear = ShaderProgram.Fullscreen(
        new ShaderSource(
            """
            #version 450
            layout(binding = 0) uniform sampler2D cocTex;
            layout(binding = 1, std140) uniform Source { vec4 logical; vec4 raster; vec4 size; } src;
            layout(binding = 2, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;
            layout(push_constant) uniform Values { vec4 params; } pc;
            layout(location = 0) out float outMinCoC;

            void main() {
                vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
                float radius = pc.params.x;
                vec2 axis = pc.params.yz;
                int steps = clamp(int(ceil(radius * dst.size.z)) + 1, 1, 24);
                float minCoc = 0.0;
                for (int i = -steps; i <= steps; i++) {
                    float t = float(i) / float(steps);
                    vec2 p = position + axis * (t * radius);
                    vec2 uv = (p - src.raster.xy) / src.raster.zw;
                    float c = texture(cocTex, uv).r;
                    minCoc = min(minCoc, c);
                }
                outMinCoC = minCoc;
            }
            """
        )
    );

    private static readonly ShaderProgram s_gather = ShaderProgram.Fullscreen(
        new ShaderSource(
            """
            #version 450
            layout(binding = 0) uniform sampler2D colorTex;
            layout(binding = 1) uniform sampler2D cocTex;
            layout(binding = 2) uniform sampler2D nearTileTex;
            layout(binding = 3, std140) uniform ColorFrame { vec4 logical; vec4 raster; vec4 size; } colorFrame;
            layout(binding = 4, std140) uniform CocFrame { vec4 logical; vec4 raster; vec4 size; } cocFrame;
            layout(binding = 5, std140) uniform TileFrame { vec4 logical; vec4 raster; vec4 size; } tileFrame;
            layout(binding = 6, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;
            layout(std430, binding = 7) readonly buffer Samples { vec4 values[]; } samples;
            layout(push_constant) uniform Values { float maxRadius; } pc;
            layout(location = 0) out vec4 outFar;
            layout(location = 1) out vec4 outNear;

            void main() {
                vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
                vec2 centerColorUv = (position - colorFrame.raster.xy) / colorFrame.raster.zw;
                vec2 centerCocUv = (position - cocFrame.raster.xy) / cocFrame.raster.zw;
                vec2 tileUv = (position - tileFrame.raster.xy) / tileFrame.raster.zw;

                vec4 centerColor = texture(colorTex, centerColorUv);
                float centerCoc = texture(cocTex, centerCocUv).r;
                float farRadius = max(centerCoc, 0.0);
                float nearRadius = max(-texture(nearTileTex, tileUv).r, max(-centerCoc, 0.0));

                vec4 farAccum = vec4(0.0);
                float farWeight = 0.0;
                if (farRadius > 0.05) {
                    int count = samples.values.length();
                    for (int i = 0; i < count; i++) {
                        vec4 s = samples.values[i];
                        float r = length(s.xy);
                        vec2 p = position - s.xy * farRadius;
                        vec2 cUv = (p - colorFrame.raster.xy) / colorFrame.raster.zw;
                        vec2 dUv = (p - cocFrame.raster.xy) / cocFrame.raster.zw;
                        float sCoc = texture(cocTex, dUv).r;
                        if (sCoc > 0.0) {
                            float dist = r * farRadius;
                            // Reject sharp/foreground leakage and weight background samples whose CoC reaches this pixel.
                            float accept = smoothstep(dist - 1.5, dist + 1.5, sCoc);
                            float w = s.z * accept;
                            farAccum += texture(colorTex, cUv) * w;
                            farWeight += w;
                        }
                    }
                }
                outFar = farWeight > 1e-5 ? farAccum / farWeight : centerColor;

                vec4 nearAccum = vec4(0.0);
                float nearWeight = 0.0;
                float nearTotal = 0.0;
                vec4 behindAccum = vec4(0.0);
                float behindWeight = 0.0;
                if (nearRadius > 0.05) {
                    int count = samples.values.length();
                    for (int i = 0; i < count; i++) {
                        vec4 s = samples.values[i];
                        float r = length(s.xy);
                        vec2 p = position - s.xy * nearRadius;
                        vec2 cUv = (p - colorFrame.raster.xy) / colorFrame.raster.zw;
                        vec2 dUv = (p - cocFrame.raster.xy) / cocFrame.raster.zw;
                        float sCoc = texture(cocTex, dUv).r;
                        float sNear = max(-sCoc, 0.0);
                        float dist = r * nearRadius;
                        float reach = smoothstep(dist - 1.5, dist + 1.5, sNear);
                        float w = s.z * reach;
                        vec4 sampleColor = texture(colorTex, cUv);
                        nearAccum += sampleColor * w;
                        nearWeight += w;
                        nearTotal += s.z;
                        if (centerCoc < 0.0 && sCoc >= 0.0) {
                            behindAccum += sampleColor * s.z;
                            behindWeight += s.z;
                        }
                    }
                }
                if (centerCoc < 0.0) {
                    outFar = behindWeight > 1e-5 ? behindAccum / behindWeight : vec4(0.0);
                }
                if (nearWeight > 1e-5 && nearTotal > 1e-5) {
                    float rawCov = clamp(nearWeight / nearTotal, 0.0, 1.0);
                    // On a uniform foreground interior (no background samples in the disk), keep full coverage so
                    // solid foregrounds stay opaque and translucent foreground cards preserve their exact alpha.
                    float bgFrac = clamp(behindWeight / nearTotal, 0.0, 1.0);
                    float cov = centerCoc < 0.0
                        ? mix(1.0, rawCov, smoothstep(0.0, 0.25, bgFrac))
                        : rawCov;
                    // Smooth fade-in near the focus plane so barely-near pixels stay crisp.
                    float nearFade = smoothstep(0.25, 1.5, nearRadius);
                    vec4 avg = nearAccum / nearWeight;
                    outNear = avg * (cov * nearFade);
                } else {
                    outNear = vec4(0.0);
                }
            }
            """
        )
    );

    private static readonly ShaderProgram s_composite = ShaderProgram.Fullscreen(
        new ShaderSource(
            """
            #version 450
            layout(binding = 0) uniform sampler2D sharpTex;
            layout(binding = 1) uniform sampler2D cocTex;
            layout(binding = 2) uniform sampler2D farTex;
            layout(binding = 3) uniform sampler2D nearTex;
            layout(binding = 4, std140) uniform SharpFrame { vec4 logical; vec4 raster; vec4 size; } sharpFrame;
            layout(binding = 5, std140) uniform CocFrame { vec4 logical; vec4 raster; vec4 size; } cocFrame;
            layout(binding = 6, std140) uniform FarFrame { vec4 logical; vec4 raster; vec4 size; } farFrame;
            layout(binding = 7, std140) uniform NearFrame { vec4 logical; vec4 raster; vec4 size; } nearFrame;
            layout(binding = 8, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;
            layout(location = 0) out vec4 outColor;

            void main() {
                vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
                vec4 sharp = texture(sharpTex, (position - sharpFrame.raster.xy) / sharpFrame.raster.zw);
                float centerCoc = texture(cocTex, (position - cocFrame.raster.xy) / cocFrame.raster.zw).r;
                vec4 farCol = texture(farTex, (position - farFrame.raster.xy) / farFrame.raster.zw);
                vec4 nearCol = texture(nearTex, (position - nearFrame.raster.xy) / nearFrame.raster.zw);

                float farBlend = smoothstep(0.25, 1.5, centerCoc);
                float nearSelf = smoothstep(0.25, 1.5, -centerCoc);
                vec4 baseCol = mix(sharp, farCol, max(farBlend, nearSelf));
                outColor = nearCol + baseCol * (1.0 - clamp(nearCol.a, 0.0, 1.0));
            }
            """
        )
    );
}
