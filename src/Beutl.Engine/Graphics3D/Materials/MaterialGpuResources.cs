using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Textures;

namespace Beutl.Graphics3D.Materials;

internal static class MaterialGpuResources
{
    /// <summary>
    /// GLSL for a fragment shader: what a texel of a color map supplied by a part of an object contributes
    /// (<see cref="Object3D.Resource.GetPartColorMap"/>).
    /// </summary>
    /// <remarks>
    /// The map's alpha is coverage, not opacity. Where it has any, its color shows at full strength: the texel is
    /// premultiplied, so dividing by its alpha keeps an anti-aliased edge from darkening. Where it has none, white
    /// leaves the material's own color.
    /// <para>
    /// A pixel the mesh covers only in part can have its center beside the mesh, where the coordinates run on past
    /// what it maps to and the map may be empty. The map is then read where the mesh covers the pixel: at
    /// <c>covered</c>, the coordinates with the <c>centroid</c> qualifier. They do not replace the ones at the center
    /// altogether, as they would move the texels along the edges between a face's triangles, unless the part asks for
    /// it (<see cref="Object3D.Resource.ReadsPartColorMapWhereCovered"/>).
    /// </para>
    /// </remarks>
    public const string PartColorMapShaderSource = """
        vec4 partColorMap(sampler2D map, vec2 center, vec2 covered, bool alwaysCovered) {
            vec4 texel = texture(map, alwaysCovered ? covered : center);
            if (texel.a < 1.0 / 255.0) {
                texel = textureLod(map, covered, 0.0);
            }

            // Both sides of a select may be evaluated, so the division is safe for an empty texel as well.
            return texel.a >= 1.0 / 255.0 ? vec4(texel.rgb / max(texel.a, 1.0 / 255.0), 1.0) : vec4(1.0);
        }
        """;

    /// <summary>
    /// Resolves the texture of a material's color map for one draw: that of the map the part being drawn supplies
    /// when it supplies one, and that of <paramref name="ownMap"/> otherwise.
    /// </summary>
    /// <param name="suppliedByPart">
    /// Whether the texture is the part's, which is read with <see cref="PartColorMapShaderSource"/> and sampled
    /// clamped.
    /// </param>
    public static ITexture2D? ResolveColorMap(
        in RenderContext3D context,
        TextureSource.Resource? ownMap,
        out bool suppliedByPart
    )
    {
        // A part's map without a texture leaves the plain material color: the material's own map is not shown on
        // that part, so it is no fallback.
        ITexture2D? texture = context.PartColorMap is { } partMap
            ? partMap.GetTexture(context.GraphicsContext, context.SurfaceDensity)
            : ownMap?.GetTexture(context.GraphicsContext, context.SurfaceDensity);
        suppliedByPart = context.PartColorMap != null && texture != null;
        return texture;
    }

    // Opaque materials ignore alpha. Image files can retain RGB even under zero alpha, whereas
    // recorded textures and SVGs only supply premultiplied pixels.
    public static ITexture2D? ResolveOpaqueColorMap(
        in RenderContext3D context,
        TextureSource.Resource? ownMap,
        out bool suppliedByPart,
        out bool straight
    )
    {
        if (context.PartColorMap is null && ownMap?.GetStraightColorTexture(context.GraphicsContext) is { } texture)
        {
            suppliedByPart = false;
            straight = true;
            return texture;
        }

        straight = false;
        return ResolveColorMap(context, ownMap, out suppliedByPart);
    }

    public const string OpaqueColorMapShaderSource = """
        vec4 opaqueColorMap(sampler2D map, vec2 uv, bool straight) {
            vec4 texel = texture(map, uv);
            vec3 color = straight
                ? texel.rgb
                : (texel.a > 0.0 ? texel.rgb / texel.a : vec3(0.0));
            return vec4(color, 1.0);
        }
        """;

    public static IBuffer CreateUniformBuffer<TUbo>(IGraphicsContext graphicsContext)
        where TUbo : struct
    {
        return graphicsContext.CreateBuffer(
            (ulong)Marshal.SizeOf<TUbo>(),
            BufferUsage.UniformBuffer,
            MemoryProperty.HostVisible | MemoryProperty.HostCoherent
        );
    }

    /// <summary>
    /// The descriptor layout every built-in material declares: its uniform buffer at binding 0, read by both
    /// stages, then <paramref name="textureCount"/> fragment samplers at bindings 1 to n.
    /// </summary>
    /// <remarks><see cref="CreateDrawBindings{TUbo}"/> sizes its descriptor pool for exactly this layout.</remarks>
    public static DescriptorBinding[] CreateDescriptorBindings(uint textureCount)
    {
        var bindings = new DescriptorBinding[textureCount + 1];
        bindings[0] = new DescriptorBinding(
            0,
            DescriptorType.UniformBuffer,
            1,
            ShaderStage.Vertex | ShaderStage.Fragment
        );
        for (uint binding = 1; binding <= textureCount; binding++)
        {
            bindings[binding] = new DescriptorBinding(
                binding,
                DescriptorType.CombinedImageSampler,
                1,
                ShaderStage.Fragment
            );
        }

        return bindings;
    }

    public static MaterialDrawBindings CreateDrawBindings<TUbo>(
        IGraphicsContext context,
        IPipeline3D pipeline,
        uint textureCount
    )
        where TUbo : struct
    {
        IBuffer buffer = CreateUniformBuffer<TUbo>(context);
        IDescriptorSet? descriptors = null;
        try
        {
            var uniform = new DescriptorPoolSize(DescriptorType.UniformBuffer, 1);
            descriptors = context.CreateDescriptorSet(
                pipeline,
                textureCount == 0 ? [uniform] : [uniform, new(DescriptorType.CombinedImageSampler, textureCount)]
            );
            descriptors.UpdateBuffer(0, buffer);
            return new MaterialDrawBindings(buffer, descriptors);
        }
        catch
        {
            descriptors?.Dispose();
            buffer.Dispose();
            throw;
        }
    }

    public static ISampler CreateLinearRepeatSampler(IGraphicsContext graphicsContext)
    {
        return graphicsContext.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.Repeat,
            SamplerAddressMode.Repeat
        );
    }

    public static ISampler CreateLinearClampSampler(IGraphicsContext graphicsContext)
    {
        return graphicsContext.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge
        );
    }

    public static ITexture2D Create1x1Texture(IGraphicsContext graphicsContext, ReadOnlySpan<byte> bgra)
    {
        var texture = graphicsContext.CreateTexture2D(1, 1, TextureFormat.BGRA8Unorm);
        try
        {
            texture.Upload(bgra);
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }
}
