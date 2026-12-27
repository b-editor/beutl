using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Composite;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// GPU-native nearest-neighbor operations on <see cref="TextureFormat.R32Float"/> linear depth snapshots
/// (2D matrix warp for <see cref="TransformRenderNode"/> and paint-order coverage compositing for layers).
/// </summary>
internal static class DepthTransformPasses
{
    private static readonly Lock s_lock = new();
    private static readonly Dictionary<IGraphicsContext, CachedPrograms> s_cache = new(ReferenceEqualityComparer.Instance);

    public static RenderDepthSnapshot? Transform(
        IGraphicsContext context,
        RenderDepthSnapshot source,
        Matrix transform,
        ShaderImageFrame destinationFrame)
    {
        if (!transform.TryInvert(out Matrix inverse))
            return null;

        PixelSize size = destinationFrame.PixelSize;
        if (size.Width <= 0 || size.Height <= 0)
            return null;

        // Matrix in Beutl transforms row vector (x, y, 1) * M:
        //   x' = x*M11 + y*M21 + M31
        //   y' = x*M12 + y*M22 + M32
        //   w' = x*M13 + y*M23 + M33
        var push = new WarpPushConstants
        {
            InvCol0 = new Vector4(inverse.M11, inverse.M21, inverse.M31, 0f),
            InvCol1 = new Vector4(inverse.M12, inverse.M22, inverse.M32, 0f),
            InvCol2 = new Vector4(inverse.M13, inverse.M23, inverse.M33, 0f),
            SrcRaster = ToVector4(source.Frame.RasterBounds),
            DstRaster = new Vector4(
                destinationFrame.RasterBounds.X,
                destinationFrame.RasterBounds.Y,
                destinationFrame.Scale,
                0f),
        };

        CachedPrograms programs = GetPrograms(context);
        ITexture2D output = RunPass(
            context, programs, programs.WarpPipeline, programs.WarpDescriptors, size, [source.Texture], push);
        return RenderDepthSnapshot.TakeOwnership(output, destinationFrame, source.Metadata);
    }

    /// <summary>
    /// Composites <paramref name="overDepth"/> (or depthless coverage when <see langword="null"/>) over
    /// <paramref name="underDepth"/> in 2D paint order using <paramref name="overColor"/> alpha coverage and
    /// <paramref name="overTransform"/> so later visible layers (including transformed ones) override occluded
    /// earlier depth while invisible over-layers preserve underlying depth.
    /// </summary>
    public static RenderDepthSnapshot? CompositeOver(
        IGraphicsContext context,
        RenderDepthSnapshot? underDepth,
        RenderDepthSnapshot? overDepth,
        ITexture2D? overColor,
        ShaderImageFrame overColorFrame,
        Matrix overTransform,
        ShaderImageFrame destinationFrame,
        float overAlphaScale = 1f,
        bool dstOver = false,
        ITexture2D? underCoverage = null)
    {
        if (underDepth is null && overDepth is null)
            return null;
        if (!overTransform.TryInvert(out Matrix inverseOver))
            return underDepth?.AddRef();

        PixelSize size = destinationFrame.PixelSize;
        if (size.Width <= 0 || size.Height <= 0)
            return null;

        float clampedAlphaScale = overColor is not null ? Math.Clamp(overAlphaScale, 0f, 1f) : 0f;
        ShaderImageFrame underFrame = underDepth?.Frame ?? destinationFrame;
        var push = new CompositePushConstants
        {
            InvOverCol0 = new Vector4(inverseOver.M11, inverseOver.M21, inverseOver.M31, dstOver ? 1f : 0f),
            InvOverCol1 = new Vector4(inverseOver.M12, inverseOver.M22, inverseOver.M32, 0f),
            InvOverCol2 = new Vector4(inverseOver.M13, inverseOver.M23, inverseOver.M33, underCoverage is not null ? 1f : 0f),
            SrcRasterA = (underDepth is not null || underCoverage is not null)
                ? ToVector4(underFrame.RasterBounds)
                : Vector4.Zero,
            SrcRasterB = overDepth is not null ? ToVector4(overDepth.Frame.RasterBounds) : Vector4.Zero,
            ColorRasterB = overColor is not null ? ToVector4(overColorFrame.RasterBounds) : Vector4.Zero,
            DstRaster = new Vector4(
                destinationFrame.RasterBounds.X,
                destinationFrame.RasterBounds.Y,
                destinationFrame.Scale,
                clampedAlphaScale),
        };

        CachedPrograms programs = GetPrograms(context);
        ITexture2D merged = RunPass(
            context, programs, programs.CompositePipeline, programs.CompositeDescriptors, size,
            [underDepth?.Texture, overDepth?.Texture, overColor, underCoverage], push);
        SceneDepthMetadata metadata = overDepth?.Metadata ?? underDepth!.Metadata;
        return RenderDepthSnapshot.TakeOwnership(merged, destinationFrame, metadata);
    }

    public static ITexture2D? CompositeCoverage(
        IGraphicsContext context,
        ITexture2D? underCoverage,
        ITexture2D overColor,
        ShaderImageFrame overColorFrame,
        Matrix overTransform,
        ShaderImageFrame destinationFrame,
        float overAlphaScale = 1f)
    {
        if (!overTransform.TryInvert(out Matrix inverseOver))
            return null;

        PixelSize size = destinationFrame.PixelSize;
        if (size.Width <= 0 || size.Height <= 0)
            return null;

        var push = new CompositePushConstants
        {
            InvOverCol0 = new Vector4(inverseOver.M11, inverseOver.M21, inverseOver.M31, 0f),
            InvOverCol1 = new Vector4(inverseOver.M12, inverseOver.M22, inverseOver.M32, 1f),
            InvOverCol2 = new Vector4(inverseOver.M13, inverseOver.M23, inverseOver.M33, 0f),
            SrcRasterA = underCoverage is not null ? ToVector4(destinationFrame.RasterBounds) : Vector4.Zero,
            SrcRasterB = Vector4.Zero,
            ColorRasterB = ToVector4(overColorFrame.RasterBounds),
            DstRaster = new Vector4(
                destinationFrame.RasterBounds.X,
                destinationFrame.RasterBounds.Y,
                destinationFrame.Scale,
                Math.Clamp(overAlphaScale, 0f, 1f)),
        };

        CachedPrograms programs = GetPrograms(context);
        return RunPass(
            context, programs, programs.CompositePipeline, programs.CompositeDescriptors, size,
            [null, null, overColor, underCoverage], push);
    }

    private static Vector4 ToVector4(Rect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    // Draws a fullscreen pass into a new R32Float texture that is ready for sampling. Each texture is bound at its index;
    // null binds the slot's 1x1 fallback, which is ready already.
    private static ITexture2D RunPass<TPush>(
        IGraphicsContext context,
        CachedPrograms programs,
        IPipeline3D pipeline,
        DescriptorSetPool descriptorPool,
        PixelSize size,
        ReadOnlySpan<ITexture2D?> textures,
        TPush push)
        where TPush : unmanaged
    {
        ITexture2D output = context.CreateTexture2D(size.Width, size.Height, TextureFormat.R32Float);
        IFramebuffer3D? framebuffer = null;
        IDescriptorSet? descriptors = null;
        try
        {
            framebuffer = context.CreateFramebuffer3D(programs.RenderPass, [output], depthTexture: null);
            foreach (ITexture2D? texture in textures)
                texture?.PrepareForSampling();

            descriptors = descriptorPool.Acquire();
            for (int slot = 0; slot < textures.Length; slot++)
                descriptors.UpdateTexture(slot, textures[slot] ?? programs.GetFallbackTexture(slot), programs.NearestSampler);

            Span<Color> clearColors = [Colors.Transparent];
            programs.RenderPass.Begin(framebuffer, clearColors);
            try
            {
                programs.RenderPass.BindPipeline(pipeline);
                programs.RenderPass.BindDescriptorSet(pipeline, descriptors);
                programs.RenderPass.SetPushConstants(push);
                programs.RenderPass.Draw(3);
            }
            finally
            {
                programs.RenderPass.End();
            }

            output.PrepareForSampling();
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            if (descriptors is not null)
                descriptorPool.Retire(descriptors);
            framebuffer?.Dispose();
        }
    }

    public static ITexture2D GetFallbackZeroDepth(IGraphicsContext context)
        => GetPrograms(context).ZeroDepthTexture;

    internal static void RetireContextBeforeTeardown(IGraphicsContext context)
    {
        CachedPrograms? cached;
        lock (s_lock)
        {
            if (!s_cache.Remove(context, out cached))
                return;
        }

        cached.Dispose();
    }

    internal static void RetireAllBeforeContextTeardown()
    {
        CachedPrograms[] all;
        lock (s_lock)
        {
            if (s_cache.Count == 0)
                return;

            all = [.. s_cache.Values];
            s_cache.Clear();
        }

        foreach (CachedPrograms cached in all)
            cached.Dispose();
    }

    private static CachedPrograms GetPrograms(IGraphicsContext context)
    {
        lock (s_lock)
        {
            if (s_cache.TryGetValue(context, out CachedPrograms? existing))
                return existing;
        }

        var created = new CachedPrograms(context);
        lock (s_lock)
        {
            if (s_cache.TryGetValue(context, out CachedPrograms? existing))
            {
                created.Dispose();
                return existing;
            }

            s_cache[context] = created;
            return created;
        }
    }

    internal static Action<Action>? GetDeferRelease(IGraphicsContext context)
        => context switch
        {
            VulkanContext vulkan => vulkan.DeferRelease,
            CompositeContext composite => composite.Vulkan.DeferRelease,
            _ => null,
        };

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
    private struct CompositePushConstants
    {
        public Vector4 InvOverCol0;
        public Vector4 InvOverCol1;
        public Vector4 InvOverCol2;
        public Vector4 SrcRasterA;
        public Vector4 SrcRasterB;
        public Vector4 ColorRasterB;
        public Vector4 DstRaster;
    }

    private sealed class DescriptorSetPool(
        Func<IDescriptorSet> create,
        Action<Action>? deferUntilRecordedWorkCompletes) : IDisposable
    {
        private readonly Stack<IDescriptorSet> _free = new();
        private bool _disposed;

        public IDescriptorSet Acquire()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _free.TryPop(out IDescriptorSet? set) ? set : create();
        }

        public void Retire(IDescriptorSet set)
        {
            if (_disposed || deferUntilRecordedWorkCompletes is null)
            {
                set.Dispose();
                return;
            }

            deferUntilRecordedWorkCompletes(() =>
            {
                if (_disposed)
                    set.Dispose();
                else
                    _free.Push(set);
            });
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            while (_free.TryPop(out IDescriptorSet? set))
                set.Dispose();
        }
    }

    private sealed class CachedPrograms : IDisposable
    {
        private bool _disposed;

        public IRenderPass3D RenderPass { get; }
        public IPipeline3D WarpPipeline { get; }
        public DescriptorSetPool WarpDescriptors { get; }
        public IPipeline3D CompositePipeline { get; }
        public DescriptorSetPool CompositeDescriptors { get; }
        public ISampler NearestSampler { get; }
        public ITexture2D ZeroDepthTexture { get; }
        public ITexture2D TransparentColorTexture { get; }

        // Slot 2 is the composite shader's color image; every other slot holds a depth or a coverage.
        public ITexture2D GetFallbackTexture(int slot) => slot == 2 ? TransparentColorTexture : ZeroDepthTexture;

        public CachedPrograms(IGraphicsContext context)
        {
            IShaderCompiler? compiler = null;
            try
            {
                compiler = context.CreateShaderCompiler();
                RenderPass = context.CreateRenderPass3D([TextureFormat.R32Float], depthFormat: null);
                NearestSampler = context.CreateSampler(
                    SamplerFilter.Nearest,
                    SamplerFilter.Nearest,
                    SamplerAddressMode.ClampToBorder,
                    SamplerAddressMode.ClampToBorder);

                byte[] vs = compiler.CompileToSpirv(VertexShader, ShaderStage.Vertex);
                byte[] warpFs = compiler.CompileToSpirv(WarpFragmentShader, ShaderStage.Fragment);
                byte[] compositeFs = compiler.CompileToSpirv(CompositeFragmentShader, ShaderStage.Fragment);

                Action<Action>? deferRelease = GetDeferRelease(context);

                DescriptorBinding[] warpBindings =
                [
                    new(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                ];
                WarpPipeline = context.CreatePipeline3D(
                    RenderPass, vs, warpFs, warpBindings, VertexInputDescription.Empty, PipelineOptions.Fullscreen);
                WarpDescriptors = new DescriptorSetPool(
                    () => context.CreateDescriptorSet(
                        WarpPipeline, [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]),
                    deferRelease);

                DescriptorBinding[] compositeBindings =
                [
                    new(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                    new(1, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                    new(2, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                    new(3, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment),
                ];
                CompositePipeline = context.CreatePipeline3D(
                    RenderPass, vs, compositeFs, compositeBindings, VertexInputDescription.Empty, PipelineOptions.Fullscreen);
                CompositeDescriptors = new DescriptorSetPool(
                    () => context.CreateDescriptorSet(
                        CompositePipeline, [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 4)]),
                    deferRelease);

                ZeroDepthTexture = context.CreateTexture2D(1, 1, TextureFormat.R32Float);
                ZeroDepthTexture.Upload(stackalloc byte[sizeof(float)]);
                ZeroDepthTexture.PrepareForSampling();

                TransparentColorTexture = context.CreateTexture2D(1, 1, TextureFormat.RGBA8Unorm);
                TransparentColorTexture.Upload(stackalloc byte[4]);
                TransparentColorTexture.PrepareForSampling();
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                (compiler as IDisposable)?.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            TransparentColorTexture?.Dispose();
            ZeroDepthTexture?.Dispose();
            CompositeDescriptors?.Dispose();
            CompositePipeline?.Dispose();
            WarpDescriptors?.Dispose();
            WarpPipeline?.Dispose();
            NearestSampler?.Dispose();
            RenderPass?.Dispose();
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

    private const string CompositeFragmentShader = """
        #version 450
        layout(binding = 0) uniform sampler2D depthA;
        layout(binding = 1) uniform sampler2D depthB;
        layout(binding = 2) uniform sampler2D colorB;
        layout(binding = 3) uniform sampler2D coverageA;
        layout(push_constant) uniform PushConstants {
            vec4 invOverCol0;
            vec4 invOverCol1;
            vec4 invOverCol2;
            vec4 srcRasterA;
            vec4 srcRasterB;
            vec4 colorRasterB;
            vec4 dstRaster;
        } pc;
        layout(location = 0) out float outDepth;

        float sampleValidDepth(sampler2D tex, vec2 pos, vec4 raster) {
            if (raster.z <= 0.0 || raster.w <= 0.0)
                return 0.0;
            vec2 uv = (pos - raster.xy) / raster.zw;
            if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
                return 0.0;
            return texture(tex, uv).r;
        }

        float sampleCoverage(sampler2D tex, vec2 pos, vec4 raster) {
            if (pc.dstRaster.w <= 0.0 || raster.z <= 0.0 || raster.w <= 0.0)
                return 0.0;
            vec2 uv = (pos - raster.xy) / raster.zw;
            if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
                return 0.0;
            return texture(tex, uv).a * pc.dstRaster.w;
        }

        void main() {
            vec2 pos = pc.dstRaster.xy + gl_FragCoord.xy / pc.dstRaster.z;
            float w = pos.x * pc.invOverCol2.x + pos.y * pc.invOverCol2.y + pc.invOverCol2.z;
            if (pc.invOverCol1.w >= 0.5) {
                float covA = sampleValidDepth(coverageA, pos, pc.srcRasterA);
                if (abs(w) < 1e-6) {
                    outDepth = covA;
                    return;
                }
                vec2 posB = vec2(
                    pos.x * pc.invOverCol0.x + pos.y * pc.invOverCol0.y + pc.invOverCol0.z,
                    pos.x * pc.invOverCol1.x + pos.y * pc.invOverCol1.y + pc.invOverCol1.z) / w;
                float alphaB = sampleCoverage(colorB, posB, pc.colorRasterB);
                outDepth = clamp(covA + alphaB * (1.0 - covA), 0.0, 1.0);
                return;
            }
            float da = sampleValidDepth(depthA, pos, pc.srcRasterA);
            if (abs(w) < 1e-6) {
                outDepth = da;
                return;
            }
            vec2 posB = vec2(
                pos.x * pc.invOverCol0.x + pos.y * pc.invOverCol0.y + pc.invOverCol0.z,
                pos.x * pc.invOverCol1.x + pos.y * pc.invOverCol1.y + pc.invOverCol1.z) / w;
            float alphaB = sampleCoverage(colorB, posB, pc.colorRasterB);
            if (pc.dstRaster.w > 0.0 && alphaB <= 1e-4) {
                // Invisible over-layer (e.g. PushOpacity(0) or transparent background): preserve underlying depth.
                outDepth = da;
                return;
            }
            float db = sampleValidDepth(depthB, posB, pc.srcRasterB);
            if (pc.invOverCol0.w >= 0.5) {
                float dstCovered = pc.invOverCol2.w >= 0.5
                    ? sampleValidDepth(coverageA, pos, pc.srcRasterA)
                    : (da > 0.0 ? 1.0 : 0.0);
                // DstOver: later layer draws behind existing pixels, filling only transparent holes.
                outDepth = (dstCovered >= 0.5 || db <= 0.0) ? da : db;
                return;
            }
            if (db > 0.0) {
                // Later layer painted visible geometry on top in 2D paint order.
                outDepth = db;
                return;
            }
            if (alphaB >= 0.5) {
                // Later layer's opaque background or depthless 2D surface occludes the earlier scene.
                outDepth = 0.0;
                return;
            }
            outDepth = da;
        }
        """;
}
