using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using static Beutl.Graphics3DTests.Graphics3DTestHelpers;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class RenderPassTransferScopeTests
{
    private const int Width = 16;
    private const int Height = 8;

    /// <summary>Reads its geometry from a vertex buffer, its texture from a descriptor set, and its tint
    /// from push constants, so a draw is only correct when all three are bound.</summary>
    private const string TexturedQuadVertexShader = """
        #version 450

        layout(location = 0) in vec2 inPosition;
        layout(location = 0) out vec2 fragCoord;

        void main() {
            gl_Position = vec4(inPosition, 0.0, 1.0);
            fragCoord = inPosition * 0.5 + 0.5;
        }
        """;

    private const string TintedFragmentShader = """
        #version 450

        layout(location = 0) in vec2 fragCoord;
        layout(location = 0) out vec4 outColor;
        layout(binding = 0) uniform sampler2D sourceTexture;
        layout(push_constant) uniform PushConstants { vec4 tint; } pc;

        void main() {
            outColor = texture(sourceTexture, fragCoord) * pc.tint;
        }
        """;

    private const string DepthProbeVertexShader = """
        #version 450

        layout(push_constant) uniform PushConstants {
            vec4 color;
            float depth;
        } pc;

        void main() {
            vec2 positions[3] = vec2[](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
            gl_Position = vec4(positions[gl_VertexIndex], pc.depth, 1.0);
        }
        """;

    private const string DepthProbeFragmentShader = """
        #version 450

        layout(location = 0) out vec4 outColor;
        layout(push_constant) uniform PushConstants {
            vec4 color;
            float depth;
        } pc;

        void main() {
            outColor = pc.color;
        }
        """;

    /// <summary>Declares binding 0 as a uniform buffer, where <see cref="Graphics3DTestHelpers.PassthroughFragmentShader"/>
    /// declares it as a combined image sampler, so the two descriptor set layouts differ.</summary>
    private const string UniformTintFragmentShader = """
        #version 450

        layout(location = 0) in vec2 fragCoord;
        layout(location = 0) out vec4 outColor;
        layout(binding = 0) uniform Tint { vec4 color; } tint;

        void main() {
            outColor = tint.color;
        }
        """;

    // Past VulkanRenderPass3D's 128-byte push-constant limit, so SetPushConstants rejects it.
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct OversizedPushConstants
    {
        public byte First;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TintPushConstants
    {
        public float Red;
        public float Green;
        public float Blue;
        public float Alpha;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthProbePushConstants
    {
        public float Red;
        public float Green;
        public float Blue;
        public float Alpha;
        public float Depth;
    }

    [Test]
    public void BeginningAPass_KeepsItsPreparationBarriersInTheRecordedBatch()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using IRenderPass3D pass = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(pass, [color], null);

            // Put the attachment somewhere Begin has to transition it back from, so the barrier this test is
            // about is recorded on every backend. A texture that is already an attachment - which is how the
            // Metal-backed one arrives - would make the observation below vacuous.
            framebuffer.PrepareForSampling();

            var duringSampling = new List<VulkanCommandPoolEvent>();
            var duringBegin = new List<VulkanCommandPoolEvent>();
            using (VulkanCommandPool.Observe(duringSampling.Add))
            {
                framebuffer.PrepareForSampling();
            }

            using (VulkanCommandPool.Observe(duringBegin.Add))
            {
                pass.Begin(framebuffer, [Colors.Transparent]);
            }

            pass.End();
            context.WaitIdle();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    duringSampling.Count(static item => item == VulkanCommandPoolEvent.Submission),
                    Is.Zero,
                    "precondition: an ordinary barrier outside a pass joins the recorded batch"
                );
                Assert.That(
                    duringBegin.Count(static item => item == VulkanCommandPoolEvent.Submission),
                    Is.Zero,
                    "Opening a render pass must not submit anything: its attachment transitions belong to "
                        + "the batch already being recorded, in the order they were recorded."
                );
            }
        });
    }

    [Test]
    public void CopyBufferInsideARenderPass_SplitsThatPassInsteadOfSubmittingAheadOfIt()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            uint[] payload = [0x11223344u, 0x55667788u, 0x99AABBCCu, 0xDDEEFF00u];
            ulong size = (ulong)(payload.Length * sizeof(uint));

            using IBuffer source = context.CreateBuffer(
                size,
                BufferUsage.TransferSource,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent
            );
            using IBuffer destination = context.CreateBuffer(
                size,
                BufferUsage.VertexBuffer | BufferUsage.TransferDestination,
                MemoryProperty.DeviceLocal
            );
            source.Upload<uint>(payload);

            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using ITexture2D depth = context.CreateTexture2D(Width, Height, TextureFormat.Depth32Float);
            using IRenderPass3D renderPass = context.CreateRenderPass3D(
                [TextureFormat.RGBA8Unorm],
                TextureFormat.Depth32Float
            );
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], depth);

            var duringPass = new List<VulkanCommandPoolEvent>();
            renderPass.Begin(framebuffer, [Colors.Transparent]);
            using (VulkanCommandPool.Observe(duringPass.Add))
            {
                context.CopyBuffer(source, destination, size);
            }

            renderPass.End();
            context.WaitIdle();

            Assert.That(
                duringPass.Count(static item => item == VulkanCommandPoolEvent.Submission),
                Is.Zero,
                "A transfer recorded inside a render pass must split that pass and stay on its batch, so "
                    + "it lands after the draws already recorded there rather than ahead of all of them."
            );
        });
    }

    [Test]
    public void AReadbackInsideARenderPass_SeesWhatWasRecordedBeforeIt()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using ITexture2D probe = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            byte[] opaque = new byte[Width * Height * 4];
            Array.Fill(opaque, (byte)0xFF);
            probe.Upload(opaque);

            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using IRenderPass3D renderPass = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], null);

            renderPass.Begin(framebuffer, [Colors.Transparent]);
            byte[] insidePass = probe.DownloadPixels();
            renderPass.End();
            context.WaitIdle();

            byte[] outsidePass = probe.DownloadPixels();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    outsidePass,
                    Is.EqualTo(opaque),
                    "precondition: the probe really does hold what was uploaded"
                );
                Assert.That(
                    insidePass,
                    Is.EqualTo(opaque),
                    "a readback inside a render pass must return the pixels, not whatever the staging "
                        + "buffer happened to hold before the copy ran"
                );
            }
        });
    }

    [Test]
    public void APassBodyFailure_ReleasesTheRenderPassScope()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using GLSLFilterPipeline pipeline = GLSLFilterPipeline.Create(
                context,
                PassthroughFragmentShader,
                ShaderOutputCoverage.ProvablyFull
            ) ?? throw new AssertionException("The passthrough filter pipeline could not be created.");
            using ITexture2D shaderSource = context.CreateTexture2D(Width, Height, TextureFormat.RGBA16Float);
            using ITexture2D shaderDestination = context.CreateTexture2D(Width, Height, TextureFormat.RGBA16Float);

            // Throws from VulkanRenderPass3D.SetPushConstants, between the pass's Begin and End.
            Assert.Throws<ArgumentException>(() =>
                pipeline.Execute(shaderSource, shaderDestination, new OversizedPushConstants { First = 1 })
            );

            uint[] payload = [0x11223344u, 0x55667788u];
            ulong size = (ulong)(payload.Length * sizeof(uint));
            using IBuffer source = context.CreateBuffer(
                size,
                BufferUsage.TransferSource,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent
            );
            using IBuffer destination = context.CreateBuffer(
                size,
                BufferUsage.VertexBuffer | BufferUsage.TransferDestination,
                MemoryProperty.DeviceLocal
            );
            source.Upload<uint>(payload);

            var afterFailure = new List<VulkanCommandPoolEvent>();
            using (VulkanCommandPool.Observe(afterFailure.Add))
            {
                context.CopyBuffer(source, destination, size);
            }

            Assert.That(
                afterFailure.Count(static item => item == VulkanCommandPoolEvent.Submission),
                Is.Zero,
                "A render pass whose body threw must release the render-pass scope, otherwise every later "
                    + "transfer in the process takes its own out-of-band submission and the shared batch keeps "
                    + "an unterminated render pass."
            );

            context.WaitIdle();
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ADrawAfterAResumedPass_StillSeesEveryBindingMadeBeforeTheSplit(bool multipleBindings)
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            IShaderCompiler compiler = context.CreateShaderCompiler();
            using IDisposable? compilerLifetime = compiler as IDisposable;
            string vertexSource = multipleBindings
                ? TexturedQuadVertexShader
                    .Replace(
                        "layout(location = 0) in vec2 inPosition;",
                        "layout(location = 0) in vec2 inPosition; layout(location = 1) in vec2 offset;"
                    )
                    .Replace("vec4(inPosition,", "vec4(inPosition + offset,")
                : TexturedQuadVertexShader;
            byte[] vertexSpirv = compiler.CompileToSpirv(vertexSource, ShaderStage.Vertex);
            byte[] fragmentSpirv = compiler.CompileToSpirv(TintedFragmentShader, ShaderStage.Fragment);

            // Opaque white, so the drawn color is the push-constant tint alone.
            using ITexture2D sourceTexture = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            byte[] white = new byte[Width * Height * 4];
            Array.Fill(white, (byte)0xFF);
            sourceTexture.Upload(white);

            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using IRenderPass3D renderPass = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], null);
            using ISampler sampler = context.CreateSampler();

            var vertexInput = new VertexInputDescription
            {
                Bindings =
                [
                    new VertexBindingDescription
                    {
                        Binding = 0,
                        Stride = sizeof(float) * 2,
                        InputRate = VertexInputRate.Vertex,
                    },
                ],
                Attributes =
                [
                    new VertexAttributeDescription
                    {
                        Location = 0,
                        Binding = 0,
                        Format = VertexFormat.Float2,
                        Offset = 0,
                    },
                ],
            };

            if (multipleBindings)
            {
                vertexInput.Bindings =
                [
                    .. vertexInput.Bindings,
                    new()
                    {
                        Binding = 3,
                        Stride = 8,
                        InputRate = VertexInputRate.Instance,
                    },
                ];
                vertexInput.Attributes =
                [
                    .. vertexInput.Attributes,
                    new()
                    {
                        Location = 1,
                        Binding = 3,
                        Format = VertexFormat.Float2,
                    },
                ];
            }

            using IPipeline3D pipeline = context.CreatePipeline3D(
                renderPass,
                vertexSpirv,
                fragmentSpirv,
                [new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)],
                vertexInput,
                PipelineOptions.Fullscreen
            );
            using IDescriptorSet descriptorSet = context.CreateDescriptorSet(
                pipeline,
                [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]
            );
            descriptorSet.UpdateTexture(0, sourceTexture, sampler);

            float[] corners = [-1f, -1f, 1f, -1f, 1f, 1f, -1f, 1f];
            uint[] quadIndices = [0, 1, 2, 0, 2, 3];
            if (multipleBindings)
                corners = [100, 100, .. corners];
            using IBuffer vertexBuffer = context.CreateBuffer(
                (ulong)(corners.Length * sizeof(float)),
                BufferUsage.VertexBuffer,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent
            );
            using IBuffer indexBuffer = context.CreateBuffer(
                (ulong)(quadIndices.Length * sizeof(uint)),
                BufferUsage.IndexBuffer,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent
            );
            vertexBuffer.Upload<float>(corners);
            if (multipleBindings)
                indexBuffer.Upload<ushort>(new ushort[] { ushort.MaxValue, 0, 1, 2, 0, 2, 3 });
            else
                indexBuffer.Upload<uint>(quadIndices);
            using IBuffer? instanceBuffer = multipleBindings
                ? context.CreateBuffer(
                    16,
                    BufferUsage.VertexBuffer,
                    MemoryProperty.HostVisible | MemoryProperty.HostCoherent
                )
                : null;
            instanceBuffer?.Upload<float>(new float[] { 100, 100, 0, 0 });

            var tint = new TintPushConstants
            {
                Red = 1f,
                Green = 0f,
                Blue = 0.5f,
                Alpha = 1f,
            };

            renderPass.Begin(framebuffer, [Colors.Transparent]);
            renderPass.BindPipeline(pipeline);
            if (multipleBindings)
            {
                var nativePass = (VulkanRenderPass3D)renderPass;
                nativePass.BindVertexBuffer(0, vertexBuffer, 8);
                nativePass.BindVertexBuffer(3, instanceBuffer!, 8);
                nativePass.BindIndexBuffer(indexBuffer, Silk.NET.Vulkan.IndexType.Uint16, 2);
            }
            else
            {
                renderPass.BindVertexBuffer(vertexBuffer);
                renderPass.BindIndexBuffer(indexBuffer);
            }
            renderPass.BindDescriptorSet(pipeline, descriptorSet);
            renderPass.SetPushConstants(tint);

            // Splits the pass onto a freshly allocated command buffer, between the bindings and the draw.
            context.WaitIdle();

            renderPass.DrawIndexed((uint)quadIndices.Length);
            renderPass.End();
            context.WaitIdle();

            byte[] drawn = color.DownloadPixels();
            int center = (((Height / 2) * Width) + (Width / 2)) * 4;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    drawn[center],
                    Is.EqualTo(255).Within(2),
                    "the push-constant tint must survive the split: red"
                );
                Assert.That(
                    drawn[center + 1],
                    Is.EqualTo(0).Within(2),
                    "the push-constant tint must survive the split: green"
                );
                Assert.That(
                    drawn[center + 2],
                    Is.EqualTo(128).Within(2),
                    "the push-constant tint must survive the split: blue"
                );
                Assert.That(
                    drawn[center + 3],
                    Is.EqualTo(255).Within(2),
                    "the quad must actually be drawn, which needs the vertex and index buffers and the "
                        + "descriptor set to be bound on the command buffer the pass resumed onto"
                );
            }
        });
    }

    [Test]
    public void AResumedPass_LoadsColorAndDepthWrittenBeforeTheSplit()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            IShaderCompiler compiler = context.CreateShaderCompiler();
            using IDisposable? compilerLifetime = compiler as IDisposable;
            byte[] vertexSpirv = compiler.CompileToSpirv(DepthProbeVertexShader, ShaderStage.Vertex);
            byte[] fragmentSpirv = compiler.CompileToSpirv(DepthProbeFragmentShader, ShaderStage.Fragment);

            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using ITexture2D depth = context.CreateTexture2D(Width, Height, TextureFormat.Depth32Float);
            using IRenderPass3D renderPass = context.CreateRenderPass3D(
                [TextureFormat.RGBA8Unorm],
                TextureFormat.Depth32Float
            );
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], depth);
            using IBuffer source = context.CreateBuffer(
                sizeof(uint),
                BufferUsage.TransferSource,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent
            );
            using IBuffer destination = context.CreateBuffer(
                sizeof(uint),
                BufferUsage.TransferDestination,
                MemoryProperty.DeviceLocal
            );
            source.Upload<uint>([0x11223344u]);

            PipelineOptions options = PipelineOptions.Fullscreen;
            options.DepthTestEnabled = true;
            options.DepthWriteEnabled = true;
            using IPipeline3D pipeline = context.CreatePipeline3D(
                renderPass,
                vertexSpirv,
                fragmentSpirv,
                [],
                VertexInputDescription.Empty,
                options
            );

            renderPass.Begin(framebuffer, [Colors.Transparent]);
            renderPass.BindPipeline(pipeline);
            renderPass.SetPushConstants(
                new DepthProbePushConstants
                {
                    Red = 1,
                    Alpha = 1,
                    Depth = 0.25f,
                }
            );
            renderPass.Draw(3);

            // A transfer cannot be recorded inside a render pass instance, so this ends the first instance
            // and begins the LOAD-op instance whose dependency must expose the writes above.
            context.CopyBuffer(source, destination, sizeof(uint));

            renderPass.SetPushConstants(
                new DepthProbePushConstants
                {
                    Blue = 1,
                    Alpha = 1,
                    Depth = 0.75f,
                }
            );
            renderPass.Draw(3);
            renderPass.End();
            context.WaitIdle();

            byte[] drawn = color.DownloadPixels();
            int center = (((Height / 2) * Width) + (Width / 2)) * 4;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    drawn[center],
                    Is.EqualTo(255).Within(2),
                    "the resumed pass must load the red color written before the split"
                );
                Assert.That(
                    drawn[center + 2],
                    Is.EqualTo(0).Within(2),
                    "the resumed pass must load the nearer depth written before the split, so the later "
                        + "blue draw remains occluded"
                );
                Assert.That(drawn[center + 3], Is.EqualTo(255).Within(2));
            }
        });
    }

    [Test]
    public void WaitIdleInsideARenderPass_SubmitsWhatWasRecordedAndResumesThePass()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using ITexture2D depth = context.CreateTexture2D(Width, Height, TextureFormat.Depth32Float);
            using IRenderPass3D renderPass = context.CreateRenderPass3D(
                [TextureFormat.RGBA8Unorm],
                TextureFormat.Depth32Float
            );
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], depth);

            var duringPass = new List<VulkanCommandPoolEvent>();
            renderPass.Begin(framebuffer, [Colors.Transparent]);
            using (VulkanCommandPool.Observe(duringPass.Add))
            {
                // What an out-of-tree Material3D.Resource can reach from EnsurePipeline or Bind.
                context.WaitIdle();
            }

            Assert.That(
                duringPass.Count(static item => item == VulkanCommandPoolEvent.Submission),
                Is.GreaterThan(0),
                "A synchronous flush inside a render pass must submit what the caller recorded, or a "
                    + "readback maps memory the copy has not reached."
            );

            renderPass.End();
            context.WaitIdle();
        });
    }

    [Test]
    public void DisposingAPassThatIsStillRecording_ReleasesTheRenderPassScope()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using ITexture2D abandonedColor = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using IRenderPass3D abandoned = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using IFramebuffer3D abandonedFramebuffer = context.CreateFramebuffer3D(abandoned, [abandonedColor], null);

            // What an out-of-tree `using IRenderPass3D` looks like when its body returns early or throws:
            // the scope was claimed by Begin, and dispose is the only thing left to release it.
            abandoned.Begin(abandonedFramebuffer, [Colors.Transparent]);
            abandoned.Dispose();

            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using IRenderPass3D renderPass = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], null);

            Assert.That(
                () => renderPass.Begin(framebuffer, [Colors.Transparent]),
                Throws.Nothing,
                "A disposed pass must give up the context-wide render-pass scope it claimed, or no later "
                    + "pass on this context can begin."
            );

            uint[] payload = [0x11223344u, 0x55667788u];
            ulong size = (ulong)(payload.Length * sizeof(uint));
            using IBuffer source = context.CreateBuffer(
                size,
                BufferUsage.TransferSource,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent
            );
            using IBuffer destination = context.CreateBuffer(
                size,
                BufferUsage.VertexBuffer | BufferUsage.TransferDestination,
                MemoryProperty.DeviceLocal
            );
            source.Upload<uint>(payload);

            var afterDispose = new List<VulkanCommandPoolEvent>();
            using (VulkanCommandPool.Observe(afterDispose.Add))
            {
                context.CopyBuffer(source, destination, size);
            }

            renderPass.End();
            context.WaitIdle();

            Assert.That(
                afterDispose.Count(static item => item == VulkanCommandPoolEvent.Submission),
                Is.Zero,
                "The transfer must split the pass that is really recording. A stale owner left behind by "
                    + "dispose diverts it into a suspend on a destroyed pass instead."
            );
        });
    }

    [Test]
    public void ADescriptorSetAllocatedFromAnotherPipeline_IsRejectedByBindDescriptorSet()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using IRenderPass3D renderPass = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], null);

            var pipelines = CreatePipelinesDisagreeingOnBinding0(context, renderPass);
            using IPipeline3D sampledPipeline = pipelines.Sampled;
            using IPipeline3D tintedPipeline = pipelines.Tinted;

            using IDescriptorSet sampledSet = context.CreateDescriptorSet(
                sampledPipeline,
                [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]
            );
            using IDescriptorSet tintedSet = context.CreateDescriptorSet(
                tintedPipeline,
                [new DescriptorPoolSize(DescriptorType.UniformBuffer, 1)]
            );

            using ITexture2D sourceTexture = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using ISampler sampler = context.CreateSampler();
            using IBuffer tintBuffer = context.CreateBuffer(
                256,
                BufferUsage.UniformBuffer,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent
            );
            sampledSet.UpdateTexture(0, sourceTexture, sampler);
            tintedSet.UpdateBuffer(0, tintBuffer);

            renderPass.Begin(framebuffer, [Colors.Transparent]);
            try
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(
                        () => renderPass.BindDescriptorSet(sampledPipeline, tintedSet),
                        Throws.ArgumentException,
                        "a set allocated from another pipeline's descriptor set layout must not reach "
                            + "vkCmdBindDescriptorSets, which cannot tell it from a set this pipeline describes"
                    );
                    Assert.That(
                        () => renderPass.BindDescriptorSet(sampledPipeline, sampledSet),
                        Throws.Nothing,
                        "the control: a set allocated from this pipeline still binds"
                    );
                }
            }
            finally
            {
                renderPass.End();
            }

            context.WaitIdle();
        });
    }

    [Test]
    public void ADescriptorSetBoundUnderAnotherPipelinesLayout_IsRejectedByDraw()
    {
        IGraphicsContext context = GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using ITexture2D sourceTexture = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            byte[] white = new byte[Width * Height * 4];
            Array.Fill(white, (byte)0xFF);
            sourceTexture.Upload(white);

            using ITexture2D color = context.CreateTexture2D(Width, Height, TextureFormat.RGBA8Unorm);
            using IRenderPass3D renderPass = context.CreateRenderPass3D([TextureFormat.RGBA8Unorm], null);
            using IFramebuffer3D framebuffer = context.CreateFramebuffer3D(renderPass, [color], null);
            using ISampler sampler = context.CreateSampler();

            var pipelines = CreatePipelinesDisagreeingOnBinding0(context, renderPass);
            using IPipeline3D sampledPipeline = pipelines.Sampled;
            using IPipeline3D tintedPipeline = pipelines.Tinted;

            using IDescriptorSet sampledSet = context.CreateDescriptorSet(
                sampledPipeline,
                [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]
            );
            sampledSet.UpdateTexture(0, sourceTexture, sampler);

            renderPass.Begin(framebuffer, [Colors.Transparent]);
            try
            {
                renderPass.BindDescriptorSet(sampledPipeline, sampledSet);
                renderPass.BindPipeline(tintedPipeline);

                // Deliberately not inside an Assert.EnterMultipleScope: a draw that fails to throw here is
                // already recorded, and continuing would record and submit more work behind it.
                Assert.That(
                    () => renderPass.Draw(3),
                    Throws.InvalidOperationException,
                    "a draw whose pipeline layout does not describe the bound descriptor set must not reach "
                        + "vkCmdDraw, which cannot tell it from a coherently bound one"
                );

                renderPass.BindPipeline(sampledPipeline);
                renderPass.BindDescriptorSet(sampledPipeline, sampledSet);
                Assert.That(
                    () => renderPass.Draw(3),
                    Throws.Nothing,
                    "the control: a set bound under the layout of the pipeline that reads it still draws, so "
                        + "the check rejects the mismatch rather than every draw that has a set bound"
                );
            }
            finally
            {
                renderPass.End();
            }

            context.WaitIdle();
        });
    }

    // Binding 0 is a combined image sampler in one pipeline's layout and a uniform buffer in the other's, so a
    // set allocated from either describes nothing the other declares and their set 0 layouts are incompatible.
    private static (IPipeline3D Sampled, IPipeline3D Tinted) CreatePipelinesDisagreeingOnBinding0(
        IGraphicsContext context,
        IRenderPass3D renderPass
    )
    {
        IShaderCompiler compiler = context.CreateShaderCompiler();
        using IDisposable? compilerLifetime = compiler as IDisposable;
        byte[] vertexSpirv = compiler.CompileToSpirv(FullscreenVertexShader, ShaderStage.Vertex);
        byte[] sampledSpirv = compiler.CompileToSpirv(PassthroughFragmentShader, ShaderStage.Fragment);
        byte[] tintedSpirv = compiler.CompileToSpirv(UniformTintFragmentShader, ShaderStage.Fragment);

        IPipeline3D sampled = context.CreatePipeline3D(
            renderPass,
            vertexSpirv,
            sampledSpirv,
            [new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)],
            VertexInputDescription.Empty,
            PipelineOptions.Fullscreen
        );
        try
        {
            IPipeline3D tinted = context.CreatePipeline3D(
                renderPass,
                vertexSpirv,
                tintedSpirv,
                [new DescriptorBinding(0, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment)],
                VertexInputDescription.Empty,
                PipelineOptions.Fullscreen
            );
            return (sampled, tinted);
        }
        catch
        {
            sampled.Dispose();
            throw;
        }
    }
}
