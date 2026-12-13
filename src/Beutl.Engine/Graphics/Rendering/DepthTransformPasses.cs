using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// GPU-native nearest-neighbor operations on <see cref="TextureFormat.R32Float"/> linear depth snapshots
/// (2D matrix warp for <see cref="TransformRenderNode"/> and min-depth compositing for layers).
/// </summary>
internal static class DepthTransformPasses
{
    private static readonly ConditionalWeakTable<IGraphicsContext, CachedPrograms> s_cache = new();

    public static RenderDepthSnapshot? Transform(
        IGraphicsContext context,
        RenderDepthSnapshot source,
        Matrix transform,
        ShaderImageFrame destinationFrame)
    {
        if (!transform.TryInvert(out Matrix inverse))
            return null;

        int width = destinationFrame.PixelSize.Width;
        int height = destinationFrame.PixelSize.Height;
        if (width <= 0 || height <= 0)
            return null;

        CachedPrograms programs = GetPrograms(context);
        ITexture2D output = context.CreateTexture2D(width, height, TextureFormat.R32Float);
        IFramebuffer3D? framebuffer = null;
        try
        {
            framebuffer = context.CreateFramebuffer3D(programs.RenderPass, [output], depthTexture: null);
            source.Texture.PrepareForSampling();
            programs.WarpDescriptors.UpdateTexture(0, source.Texture, programs.NearestSampler);

            // Push constant layout:
            // inverse rows (M11,M21,M31,0), (M12,M22,M32,0), (M13,M23,M33,0) + srcRaster + dstRaster + scale
            // Matrix in Beutl transforms row vector (x, y, 1) * M:
            //   x' = x*M11 + y*M21 + M31
            //   y' = x*M12 + y*M22 + M32
            //   w' = x*M13 + y*M23 + M33
            var push = new WarpPushConstants
            {
                InvCol0 = new Vector4(inverse.M11, inverse.M21, inverse.M31, 0f),
                InvCol1 = new Vector4(inverse.M12, inverse.M22, inverse.M32, 0f),
                InvCol2 = new Vector4(inverse.M13, inverse.M23, inverse.M33, 0f),
                SrcRaster = new Vector4(
                    source.Frame.RasterBounds.X,
                    source.Frame.RasterBounds.Y,
                    source.Frame.RasterBounds.Width,
                    source.Frame.RasterBounds.Height),
                DstRaster = new Vector4(
                    destinationFrame.RasterBounds.X,
                    destinationFrame.RasterBounds.Y,
                    destinationFrame.Scale,
                    0f),
            };

            Span<Color> clearColors = [Colors.Transparent];
            programs.RenderPass.Begin(framebuffer, clearColors);
            try
            {
                programs.RenderPass.BindPipeline(programs.WarpPipeline);
                programs.RenderPass.BindDescriptorSet(programs.WarpPipeline, programs.WarpDescriptors);
                programs.RenderPass.SetPushConstants(push);
                programs.RenderPass.Draw(3);
            }
            finally
            {
                programs.RenderPass.End();
            }

            output.PrepareForSampling();
            return RenderDepthSnapshot.TakeOwnership(output, destinationFrame, source.Metadata);
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            framebuffer?.Dispose();
        }
    }

    public static RenderDepthSnapshot? Merge(
        IGraphicsContext context,
        IReadOnlyList<RenderDepthSnapshot> sources,
        ShaderImageFrame destinationFrame)
    {
        if (sources.Count == 0)
            return null;

        if (sources.Count == 1
            && sources[0].Frame.PixelSize == destinationFrame.PixelSize
            && sources[0].Frame.RasterBounds == destinationFrame.RasterBounds
            && sources[0].Frame.Scale == destinationFrame.Scale)
        {
            return sources[0].AddRef();
        }

        RenderDepthSnapshot? accumulated = Transform(context, sources[0], Matrix.Identity, destinationFrame);
        if (accumulated is null)
            return null;

        if (sources.Count == 1)
            return accumulated;

        CachedPrograms programs = GetPrograms(context);
        try
        {
            for (int i = 1; i < sources.Count; i++)
            {
                RenderDepthSnapshot next = sources[i];
                ITexture2D merged = context.CreateTexture2D(
                    destinationFrame.PixelSize.Width,
                    destinationFrame.PixelSize.Height,
                    TextureFormat.R32Float);
                IFramebuffer3D? framebuffer = null;
                try
                {
                    framebuffer = context.CreateFramebuffer3D(programs.RenderPass, [merged], depthTexture: null);
                    accumulated.Texture.PrepareForSampling();
                    next.Texture.PrepareForSampling();
                    programs.MergeDescriptors.UpdateTexture(0, accumulated.Texture, programs.NearestSampler);
                    programs.MergeDescriptors.UpdateTexture(1, next.Texture, programs.NearestSampler);

                    var push = new MergePushConstants
                    {
                        SrcRasterA = new Vector4(
                            accumulated.Frame.RasterBounds.X,
                            accumulated.Frame.RasterBounds.Y,
                            accumulated.Frame.RasterBounds.Width,
                            accumulated.Frame.RasterBounds.Height),
                        SrcRasterB = new Vector4(
                            next.Frame.RasterBounds.X,
                            next.Frame.RasterBounds.Y,
                            next.Frame.RasterBounds.Width,
                            next.Frame.RasterBounds.Height),
                        DstRaster = new Vector4(
                            destinationFrame.RasterBounds.X,
                            destinationFrame.RasterBounds.Y,
                            destinationFrame.Scale,
                            0f),
                    };

                    Span<Color> clearColors = [Colors.Transparent];
                    programs.RenderPass.Begin(framebuffer, clearColors);
                    try
                    {
                        programs.RenderPass.BindPipeline(programs.MergePipeline);
                        programs.RenderPass.BindDescriptorSet(programs.MergePipeline, programs.MergeDescriptors);
                        programs.RenderPass.SetPushConstants(push);
                        programs.RenderPass.Draw(3);
                    }
                    finally
                    {
                        programs.RenderPass.End();
                    }

                    merged.PrepareForSampling();
                    RenderDepthSnapshot nextAccumulated = RenderDepthSnapshot.TakeOwnership(
                        merged, destinationFrame, accumulated.Metadata);
                    accumulated.Dispose();
                    accumulated = nextAccumulated;
                }
                catch
                {
                    merged.Dispose();
                    throw;
                }
                finally
                {
                    framebuffer?.Dispose();
                }
            }

            return accumulated;
        }
        catch
        {
            accumulated.Dispose();
            throw;
        }
    }

    public static ITexture2D GetFallbackZeroDepth(IGraphicsContext context)
        => GetPrograms(context).ZeroDepthTexture;

    private static CachedPrograms GetPrograms(IGraphicsContext context)
        => s_cache.GetValue(context, static ctx => new CachedPrograms(ctx));

    [StructLayout(LayoutKind.Sequential)]
    private struct WarpPushConstants
    {
        public Vector4 InvCol0;
        public Vector4 InvCol1;
        public Vector4 InvCol2;
        public Vector4 SrcRaster;
        public Vector4 DstRaster;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MergePushConstants
    {
        public Vector4 SrcRasterA;
        public Vector4 SrcRasterB;
        public Vector4 DstRaster;
    }

    private sealed class CachedPrograms
    {
        public IRenderPass3D RenderPass { get; }
        public IPipeline3D WarpPipeline { get; }
        public IDescriptorSet WarpDescriptors { get; }
        public IPipeline3D MergePipeline { get; }
        public IDescriptorSet MergeDescriptors { get; }
        public ISampler NearestSampler { get; }
        public ITexture2D ZeroDepthTexture { get; }

        public CachedPrograms(IGraphicsContext context)
        {
            IShaderCompiler compiler = context.CreateShaderCompiler();
            try
            {
                RenderPass = context.CreateRenderPass3D([TextureFormat.R32Float], depthFormat: null);
                NearestSampler = context.CreateSampler(
                    SamplerFilter.Nearest,
                    SamplerFilter.Nearest,
                    SamplerAddressMode.ClampToBorder,
                    SamplerAddressMode.ClampToBorder);

                byte[] vs = compiler.CompileToSpirv(VertexShader, ShaderStage.Vertex);
                byte[] warpFs = compiler.CompileToSpirv(WarpFragmentShader, ShaderStage.Fragment);
                byte[] mergeFs = compiler.CompileToSpirv(MergeFragmentShader, ShaderStage.Fragment);

                DescriptorBinding[] warpBindings =
                [
                    new(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                ];
                WarpPipeline = context.CreatePipeline3D(
                    RenderPass, vs, warpFs, warpBindings, VertexInputDescription.Empty, PipelineOptions.Fullscreen);
                WarpDescriptors = context.CreateDescriptorSet(
                    WarpPipeline, [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]);

                DescriptorBinding[] mergeBindings =
                [
                    new(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                    new(1, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                ];
                MergePipeline = context.CreatePipeline3D(
                    RenderPass, vs, mergeFs, mergeBindings, VertexInputDescription.Empty, PipelineOptions.Fullscreen);
                MergeDescriptors = context.CreateDescriptorSet(
                    MergePipeline, [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 2)]);

                ZeroDepthTexture = context.CreateTexture2D(1, 1, TextureFormat.R32Float);
                ZeroDepthTexture.Upload(stackalloc byte[sizeof(float)]);
                ZeroDepthTexture.PrepareForSampling();
            }
            finally
            {
                (compiler as IDisposable)?.Dispose();
            }
        }
    }

    private const string VertexShader = """
        #version 450
        void main() {
            vec2 positions[3] = vec2[](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
            gl_Position = vec4(positions[gl_VertexIndex], 0.0, 1.0);
        }
        """;

    private const string WarpFragmentShader = """
        #version 450
        layout(binding = 0) uniform sampler2D srcDepth;
        layout(push_constant) uniform PushConstants {
            vec4 invCol0;
            vec4 invCol1;
            vec4 invCol2;
            vec4 srcRaster;
            vec4 dstRaster;
        } pc;
        layout(location = 0) out float outDepth;

        void main() {
            vec2 pos = pc.dstRaster.xy + gl_FragCoord.xy / pc.dstRaster.z;
            float w = pos.x * pc.invCol2.x + pos.y * pc.invCol2.y + pc.invCol2.z;
            if (abs(w) < 1e-6) {
                outDepth = 0.0;
                return;
            }
            vec2 srcPos = vec2(
                pos.x * pc.invCol0.x + pos.y * pc.invCol0.y + pc.invCol0.z,
                pos.x * pc.invCol1.x + pos.y * pc.invCol1.y + pc.invCol1.z) / w;
            vec2 uv = (srcPos - pc.srcRaster.xy) / pc.srcRaster.zw;
            if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) {
                outDepth = 0.0;
                return;
            }
            outDepth = texture(srcDepth, uv).r;
        }
        """;

    private const string MergeFragmentShader = """
        #version 450
        layout(binding = 0) uniform sampler2D depthA;
        layout(binding = 1) uniform sampler2D depthB;
        layout(push_constant) uniform PushConstants {
            vec4 srcRasterA;
            vec4 srcRasterB;
            vec4 dstRaster;
        } pc;
        layout(location = 0) out float outDepth;

        float sampleValid(sampler2D tex, vec2 pos, vec4 raster) {
            vec2 uv = (pos - raster.xy) / raster.zw;
            if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
                return 0.0;
            return texture(tex, uv).r;
        }

        void main() {
            vec2 pos = pc.dstRaster.xy + gl_FragCoord.xy / pc.dstRaster.z;
            float da = sampleValid(depthA, pos, pc.srcRasterA);
            float db = sampleValid(depthB, pos, pc.srcRasterB);
            if (da <= 0.0) {
                outDepth = db;
            } else if (db <= 0.0) {
                outDepth = da;
            } else {
                outDepth = min(da, db);
            }
        }
        """;
}
