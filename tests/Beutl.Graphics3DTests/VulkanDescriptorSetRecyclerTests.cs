using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using BeutlDescriptorType = Beutl.Graphics.Backend.DescriptorType;
using VkDescriptorPoolSize = Silk.NET.Vulkan.DescriptorPoolSize;
using VkDescriptorType = Silk.NET.Vulkan.DescriptorType;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class VulkanDescriptorSetRecyclerTests
{
    // A pass writes the set it rents, and a set a pending command buffer uses may not be written, so a set returned
    // while a recording is open comes back only once that recording's submission completes.
    [Test]
    public void ASetReturnedDuringARecordingIsNotRentedAgainUntilItsSubmissionCompletes()
    {
        IGraphicsContext shared = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            VulkanContext context = GpuTestEnvironment.ResolveVulkan(shared);
            IShaderCompiler compiler = context.CreateShaderCompiler();
            using IDisposable? compilerLifetime = compiler as IDisposable;
            byte[] vertex = compiler.CompileToSpirv(Graphics3DTestHelpers.FullscreenVertexShader, ShaderStage.Vertex);
            byte[] fragment = compiler.CompileToSpirv(FragmentShader, ShaderStage.Fragment);
            using IRenderPass3D pass = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using var pipeline = (VulkanPipeline3D)
                context.CreatePipeline3D(
                    pass,
                    vertex,
                    fragment,
                    [new(0, BeutlDescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)],
                    VertexInputDescription.Empty,
                    PipelineOptions.Fullscreen
                );
            using var recycler = new VulkanDescriptorSetRecycler(
                context,
                pipeline.DescriptorSetLayoutHandle,
                pipeline.DescriptorBindings,
                [new VkDescriptorPoolSize(VkDescriptorType.CombinedImageSampler, 1)]
            );
            context.FlushCommands(waitForCompletion: true);

            context.GetRecordingCommandBuffer();
            VulkanDescriptorSet first,
                whileRecorded,
                afterCompletion;
            using (VulkanDescriptorSetRecycler.Lease lease = recycler.Rent())
                first = lease.Set;
            using (VulkanDescriptorSetRecycler.Lease lease = recycler.Rent())
                whileRecorded = lease.Set;
            context.FlushCommands(waitForCompletion: true);
            using (VulkanDescriptorSetRecycler.Lease lease = recycler.Rent())
                afterCompletion = lease.Set;

            Assert.Multiple(() =>
            {
                Assert.That(whileRecorded, Is.Not.SameAs(first));
                Assert.That(afterCompletion, Is.SameAs(first));
            });
        });
    }

    private const string FragmentShader = """
        #version 450

        layout(location = 0) in vec2 fragCoord;
        layout(location = 0) out vec4 outColor;
        layout(binding = 0) uniform sampler2D sourceTexture;

        void main() {
            outColor = texture(sourceTexture, fragCoord);
        }
        """;
}
