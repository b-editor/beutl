using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Moq;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics3D.Graphics3DTestDevices;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class RendererResizeOwnershipTests
{
    private const int SingleSampleTextureCount = 8;

    [Test]
    public void ReducedSamples_KeepThePreviewExecutingUntilTheRendererRecovers()
    {
        var textures = new List<AllocatedTexture>();
        var device = CreateContext((w, h, f) => AllocateTexture(textures, w, h, f));
        device.Setup(c => c.GetSupportedSampleCount(4, It.IsAny<IReadOnlyList<TextureFormat>>())).Returns(4);
        device
            .Setup(c => c.CreateTexture2D(16, 16, It.IsAny<TextureFormat>(), It.IsAny<int>()))
            .Throws(new InvalidOperationException("multisample allocation failed"));
        var scene = new Scene3D { RenderWidth = { Value = 16 }, RenderHeight = { Value = 16 } };
        using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
        using var node = new Scene3DRenderNode(resource);
        using var target = new CompleteTargetRenderNode(node, []);
        resource.Renderer = new Renderer3D(device.Object);
        resource.Renderer.Initialize(16, 16, 4);
        Assert.That(resource.Renderer.SampleCount, Is.EqualTo(1));
        Assert.That(BypassesCache(RenderIntent.Preview), Is.True);
        Assert.That(BypassesCache(RenderIntent.Delivery), Is.False);

        device
            .Setup(c => c.CreateTexture2D(32, 32, It.IsAny<TextureFormat>(), 4))
            .Returns((int w, int h, TextureFormat f, int samples) => AllocateTexture(textures, w, h, f, samples));
        resource.Renderer.Resize(32, 32, 4);
        Assert.That(resource.Renderer.SampleCount, Is.EqualTo(4));
        Assert.That(BypassesCache(RenderIntent.Preview), Is.False);

        bool BypassesCache(RenderIntent intent)
        {
            using var request = new RenderRequest(
                new RenderRequestOptions(intent, RenderRequestPurpose.Frame, cachePolicy: RenderCacheOptions.Enabled)
            );
            var graph = new RenderRequestRecorder(request).Record(target);
            return request.HasCacheDisabledInput(graph.Fragments.Single());
        }
    }

    [TestCase(1)]
    [TestCase(6)]
    [TestCase(SingleSampleTextureCount)]
    public void AFailedResize_KeepsTheCommittedTexturesAndReleasesItsReplacements(int failedAllocation)
    {
        var textures = new List<AllocatedTexture>();
        int replacementAllocation = 0;
        Mock<IGraphicsContext> context = CreateContext(
            (width, height, format) =>
            {
                if (width == 32 && height == 32 && ++replacementAllocation == failedAllocation)
                    throw new InvalidOperationException("replacement allocation failed");
                return AllocateTexture(textures, width, height, format);
            }
        );
        using var renderer = new Renderer3D(context.Object);
        renderer.Initialize(16, 16);
        AllocatedTexture[] committed = textures.Where(t => t.Width == 16).ToArray();

        Assert.That(
            () => renderer.Resize(32, 32),
            Throws.InvalidOperationException.With.Message.EqualTo("replacement allocation failed")
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                committed,
                Has.Length.EqualTo(SingleSampleTextureCount),
                "the complete original viewport was allocated"
            );
            Assert.That((renderer.Width, renderer.Height), Is.EqualTo((16, 16)));
            foreach (AllocatedTexture texture in committed)
                texture.Mock.Verify(t => t.Dispose(), Times.Never, "the original viewport must remain usable");
            foreach (AllocatedTexture texture in textures.Where(t => t.Width == 32))
                texture.Mock.Verify(
                    t => t.Dispose(),
                    Times.Once,
                    "failed replacements have no owner after the exception"
                );
        }

        // Returning to the committed extent can be a no-op only because its resources still exist.
        renderer.Resize(16, 16);
        foreach (AllocatedTexture texture in committed)
            texture.Mock.Verify(t => t.Dispose(), Times.Never);
    }

    [Test]
    public void AResize_AllocatesAllReplacementsBeforeReleasingTheCommittedTextures()
    {
        var textures = new List<AllocatedTexture>();
        AllocatedTexture[] committed = [];
        Mock<IGraphicsContext> context = CreateContext(
            (width, height, format) =>
            {
                if (width == 32)
                {
                    foreach (AllocatedTexture texture in committed)
                        texture.Mock.Verify(
                            t => t.Dispose(),
                            Times.Never,
                            "allocation can still fail, so the committed viewport must remain owned"
                        );
                }
                return AllocateTexture(textures, width, height, format);
            }
        );
        using var renderer = new Renderer3D(context.Object);
        renderer.Initialize(16, 16);
        committed = textures.Where(t => t.Width == 16).ToArray();

        renderer.Resize(32, 32);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((renderer.Width, renderer.Height), Is.EqualTo((32, 32)));
            Assert.That(textures.Count(t => t.Width == 32), Is.EqualTo(SingleSampleTextureCount));
            foreach (AllocatedTexture texture in committed)
                texture.Mock.Verify(t => t.Dispose(), Times.Once);
            foreach (AllocatedTexture texture in textures.Where(t => t.Width == 32))
                texture.Mock.Verify(t => t.Dispose(), Times.Never);
        }
    }

    [Test]
    public void AResize_KeepsTheReplacementOwnedWhenRetiringAnOldTextureThrows()
    {
        var textures = new List<AllocatedTexture>();
        Mock<IGraphicsContext> context = CreateContext(
            (width, height, format) => AllocateTexture(textures, width, height, format)
        );
        using var renderer = new Renderer3D(context.Object);
        renderer.Initialize(16, 16);
        AllocatedTexture[] committed = textures.Where(t => t.Width == 16).ToArray();
        committed
            .First(t => t.Mock.Object.Format == TextureFormat.Depth32Float)
            .Mock.Setup(t => t.Dispose())
            .Throws(new InvalidOperationException("old depth disposal failed"));

        Assert.That(
            () => renderer.Resize(32, 32),
            Throws.InvalidOperationException.With.Message.EqualTo("old depth disposal failed")
        );

        int[] retirementAttempts = committed
            .Select(t => t.Mock.Invocations.Count(i => i.Method.Name == nameof(IDisposable.Dispose)))
            .ToArray();
        renderer.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((renderer.Width, renderer.Height), Is.EqualTo((32, 32)));
            Assert.That(retirementAttempts, Is.All.EqualTo(1), "retirement must attempt every old owner");
            foreach (AllocatedTexture texture in textures.Where(t => t.Width == 32))
                texture.Mock.Verify(t => t.Dispose(), Times.Once, "successful replacements must retain an owner");
        }
    }

    [Test]
    public void AFailedResize_ReportsTheCleanupFailureWhenReplacementCleanupThrows()
    {
        var textures = new List<AllocatedTexture>();
        int replacementAllocation = 0;
        Mock<IGraphicsContext> context = CreateContext(
            (width, height, format) =>
            {
                if (width == 32 && ++replacementAllocation == SingleSampleTextureCount)
                    throw new InvalidOperationException("replacement allocation failed");
                ITexture2D texture = AllocateTexture(textures, width, height, format);
                if (width == 32 && format == TextureFormat.Depth32Float && replacementAllocation == 5)
                {
                    textures[^1]
                        .Mock.Setup(t => t.Dispose())
                        .Throws(new InvalidOperationException("replacement depth disposal failed"));
                }
                return texture;
            }
        );
        using var renderer = new Renderer3D(context.Object);
        renderer.Initialize(16, 16);

        // The cleanup failure replaces the allocation failure it followed.
        Exception? failure = Assert.Catch(() => renderer.Resize(32, 32));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure?.Message, Is.EqualTo("replacement depth disposal failed"));
            Assert.That((renderer.Width, renderer.Height), Is.EqualTo((16, 16)));
            foreach (AllocatedTexture texture in textures.Where(t => t.Width == 16))
                texture.Mock.Verify(t => t.Dispose(), Times.Never);
            foreach (AllocatedTexture texture in textures.Where(t => t.Width == 32))
                texture.Mock.Verify(t => t.Dispose(), Times.Once);
        }
    }

    [Test]
    public void AChangedSampleRequest_ReplacesTheViewportAtTheSameExtent()
    {
        var textures = new List<AllocatedTexture>();
        Mock<IGraphicsContext> context = CreateContext(
            (width, height, format) => AllocateTexture(textures, width, height, format)
        );
        context.Setup(c => c.GetSupportedSampleCount(4, It.IsAny<IReadOnlyList<TextureFormat>>())).Returns(4);
        context
            .Setup(c => c.CreateTexture2D(16, 16, It.IsAny<TextureFormat>(), 4))
            .Returns(
                (int width, int height, TextureFormat format, int samples) =>
                    AllocateTexture(textures, width, height, format, samples)
            );
        using var renderer = new Renderer3D(context.Object);
        renderer.Initialize(16, 16);
        AllocatedTexture[] committed = textures.Where(t => t.Width == 16).ToArray();
        context.Verify(
            c => c.GetSupportedSampleCount(It.IsAny<int>(), It.IsAny<IReadOnlyList<TextureFormat>>()),
            Times.Never
        );

        renderer.Resize(16, 16, sampleCount: 4);

        Assert.That(renderer.SampleCount, Is.EqualTo(4));
        Assert.That(renderer.LastSampleAllocationFailure, Is.Null);
        AllocatedTexture[] replacements = textures.Where(t => t.Width == 16).Except(committed).ToArray();
        Assert.That(
            replacements.Count(t => t.Mock.Object.SampleCount == 4),
            Is.EqualTo(6),
            "G-buffer, depth and lit color"
        );
        Assert.That(
            replacements.Count(t => t.Mock.Object.SampleCount == 1),
            Is.EqualTo(2),
            "flip target and output; depth resolve is allocated on demand"
        );
        foreach (AllocatedTexture texture in committed)
            texture.Mock.Verify(t => t.Dispose(), Times.Once);
        foreach (AllocatedTexture texture in replacements)
            texture.Mock.Verify(t => t.Dispose(), Times.Never);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedMultisampleAllocations_RetryInOrderAndKeepTheCurrentViewportUntilSuccess(bool failAtOneSample)
    {
        var textures = new List<AllocatedTexture>();
        bool replacing = false;
        Mock<IGraphicsContext> context = CreateContext(
            (width, height, format) =>
            {
                if (replacing && failAtOneSample)
                    throw new InvalidOperationException("single-sample allocation failed");
                return AllocateTexture(textures, width, height, format);
            }
        );
        context.Setup(c => c.GetSupportedSampleCount(4, It.IsAny<IReadOnlyList<TextureFormat>>())).Returns(4);
        var counts = new List<int>();
        var multisampleFailure = new InvalidOperationException("multisample allocation failed");
        context
            .Setup(c => c.CreateTexture2D(16, 16, It.IsAny<TextureFormat>(), It.IsAny<int>()))
            .Returns(
                (int width, int height, TextureFormat format, int samples) =>
                {
                    if (counts.Count > 0 && counts[^1] == samples)
                        throw multisampleFailure;
                    counts.Add(samples);
                    return AllocateTexture(textures, width, height, format, samples);
                }
            );
        using var renderer = new Renderer3D(context.Object);
        renderer.Initialize(16, 16);
        AllocatedTexture[] committed = textures.Where(t => t.Width == 16).ToArray();
        replacing = true;

        if (failAtOneSample)
        {
            Assert.That(
                () => renderer.Resize(16, 16, sampleCount: 4),
                Throws.InvalidOperationException.With.Message.EqualTo("single-sample allocation failed")
            );
            Assert.That(renderer.RequestedSampleCount, Is.EqualTo(1));
            Assert.That(renderer.LastSampleAllocationFailure, Is.Null);
        }
        else
        {
            renderer.Resize(16, 16, sampleCount: 4);
            Assert.That(renderer.RequestedSampleCount, Is.EqualTo(4));
            Assert.That(renderer.LastSampleAllocationFailure, Is.SameAs(multisampleFailure));
            renderer.Resize(16, 16, sampleCount: 4);
        }

        Assert.That(renderer.SampleCount, Is.EqualTo(1));
        Assert.That(counts, Is.EqualTo(new[] { 4, 2 }));
        foreach (AllocatedTexture texture in textures.Where(t => t.Mock.Object.SampleCount > 1))
            texture.Mock.Verify(t => t.Dispose(), Times.Once);
        foreach (AllocatedTexture texture in committed)
            texture.Mock.Verify(t => t.Dispose(), failAtOneSample ? Times.Never() : Times.Once());
        context.Verify(
            c => c.CreateTexture2D(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<TextureFormat>(), 1),
            Times.Never
        );
        context.Verify(
            c => c.GetSupportedSampleCount(It.IsAny<int>(), It.IsAny<IReadOnlyList<TextureFormat>>()),
            Times.Once
        );
        context.Verify(c => c.WaitIdle(), Times.Exactly(2));
    }

    [Test]
    public void AnOverLimitExtent_IsRefusedBeforeQueryingOrAllocatingMultisampling()
    {
        Mock<IGraphicsContext> context = LooseDevice(attachment: 4096, cube: 4096);
        using var renderer = new Renderer3D(context.Object, sampleCount: 4);

        Assert.That(() => renderer.Initialize(4097, 64), Throws.InvalidOperationException);

        context.Verify(
            c => c.GetSupportedSampleCount(It.IsAny<int>(), It.IsAny<IReadOnlyList<TextureFormat>>()),
            Times.Never
        );
        context.Verify(
            c => c.CreateTexture2D(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<TextureFormat>(), It.IsAny<int>()),
            Times.Never
        );
        context.Verify(
            c => c.CreateTexture2D(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<TextureFormat>()),
            Times.Never
        );
    }

    [Test]
    public void LazyDepthResolveFailureUnderTightBudget_ReleasesCurrentViewportBeforeSteppingDownAndRerenders()
    {
        // 4x viewport without depth resolve uses 6*4 + 2*1 = 26 sample units; adding depth resolve needs 27.
        // 2x viewport + depth resolve uses 6*2 + 3*1 = 15 sample units, which fits only after releasing 4x first.
        const int budget = 26;
        var budgetFailure = new InvalidOperationException("budget exhausted");
        var renderedOutputs = new HashSet<ITexture2D>(ReferenceEqualityComparer.Instance);
        Mock<IGraphicsContext> context = CreateBudgetedContext(budget, budgetFailure, renderedOutputs);

        using var renderer = new Renderer3D(context.Object, sampleCount: 4);
        renderer.Initialize(16, 16);
        Assert.That(renderer.SampleCount, Is.EqualTo(4));

        var compositionContext = new CompositionContext(MediaTime.Zero);
        using var camera = new PerspectiveCamera().ToResource(compositionContext);
        using var cube = new Cube3D().ToResource(compositionContext);

        renderer.Render(
            compositionContext,
            camera,
            [cube],
            [],
            Colors.Black,
            Colors.White,
            0.2f,
            gizmoTarget: cube,
            gizmoMode: GizmoMode.Translate
        );

        var depth = new float[16 * 16];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(renderer.SampleCount, Is.EqualTo(2));
            Assert.That(renderer.RequestedSampleCount, Is.EqualTo(4));
            Assert.That(renderer.LastSampleAllocationFailure, Is.SameAs(budgetFailure));
            Assert.That(renderedOutputs, Has.Count.EqualTo(1), "recovered viewport must render before returning");
            Assert.That(renderer.TryCopyDepth(depth, out PixelSize size), Is.True);
            Assert.That(size, Is.EqualTo(new PixelSize(16, 16)));
        }
    }

    [Test]
    public void TryCopyDepthFailureUnderTightBudget_PreservesRenderedOutputAndRecoversOnNextRender()
    {
        const int budget = 26;
        var budgetFailure = new InvalidOperationException("budget exhausted");
        var renderedOutputs = new HashSet<ITexture2D>(ReferenceEqualityComparer.Instance);
        Mock<IGraphicsContext> context = CreateBudgetedContext(budget, budgetFailure, renderedOutputs);

        using var renderer = new Renderer3D(context.Object, sampleCount: 4);
        renderer.Initialize(16, 16);

        var compositionContext = new CompositionContext(MediaTime.Zero);
        using var camera = new PerspectiveCamera().ToResource(compositionContext);
        using var cube = new Cube3D().ToResource(compositionContext);

        renderer.Render(compositionContext, camera, [cube], [], Colors.Black, Colors.White, 0.2f);
        byte[] renderedColor = renderer.DownloadPixels();

        var depth = new float[16 * 16];
        Assert.That(renderer.TryCopyDepth(depth, out _), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                renderer.SampleCount,
                Is.EqualTo(4),
                "committed viewport stays alive so rendered color stays valid"
            );
            Assert.That(renderer.DownloadPixels(), Is.EqualTo(renderedColor));
        }

        renderer.Render(compositionContext, camera, [cube], [], Colors.Black, Colors.White, 0.2f);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(renderer.SampleCount, Is.EqualTo(2));
            Assert.That(renderer.RequestedSampleCount, Is.EqualTo(4));
            Assert.That(renderer.LastSampleAllocationFailure, Is.SameAs(budgetFailure));
            Assert.That(renderedOutputs, Has.Count.EqualTo(2));
            Assert.That(renderer.TryCopyDepth(depth, out PixelSize size), Is.True);
            Assert.That(size, Is.EqualTo(new PixelSize(16, 16)));
        }
    }

    private static Mock<IGraphicsContext> CreateBudgetedContext(
        int sampleUnitBudget,
        Exception budgetFailure,
        HashSet<ITexture2D> renderedOutputs
    )
    {
        int liveSampleUnits = 0;

        ITexture2D AllocateBudgeted(int width, int height, TextureFormat format, int sampleCount)
        {
            bool counted = width == 16 && height == 16;
            if (counted && liveSampleUnits + sampleCount > sampleUnitBudget)
                throw budgetFailure;

            if (counted)
                liveSampleUnits += sampleCount;

            return new StubTexture2D(
                width,
                height,
                format,
                sampleCount,
                onDispose: () =>
                {
                    if (counted)
                        liveSampleUnits -= sampleCount;
                },
                downloadPixels: texture =>
                {
                    if (format == TextureFormat.R32Float || format == TextureFormat.Depth32Float)
                        return new byte[width * height * sizeof(float)];
                    return renderedOutputs.Contains(texture) ? [1, 2, 3, 4] : [];
                }
            );
        }

        Mock<IGraphicsContext> context = CreateContext((w, h, f) => AllocateBudgeted(w, h, f, 1));
        context
            .Setup(c =>
                c.CreateRenderPass3D(
                    It.IsAny<IReadOnlyList<TextureFormat>>(),
                    It.IsAny<TextureFormat?>(),
                    It.IsAny<AttachmentLoadOp>(),
                    It.IsAny<AttachmentLoadOp>()
                )
            )
            .Returns(() => new StubRenderPass3D(1));
        context
            .Setup(c =>
                c.CreateRenderPass3D(
                    It.IsAny<IReadOnlyList<TextureFormat>>(),
                    It.IsAny<TextureFormat?>(),
                    It.IsAny<AttachmentLoadOp>(),
                    It.IsAny<AttachmentLoadOp>(),
                    It.IsAny<int>()
                )
            )
            .Returns(
                (
                    IReadOnlyList<TextureFormat> _,
                    TextureFormat? _,
                    AttachmentLoadOp _,
                    AttachmentLoadOp _,
                    int samples
                ) => new StubRenderPass3D(samples)
            );
        context
            .Setup(c => c.GetSupportedSampleCount(It.IsAny<int>(), It.IsAny<IReadOnlyList<TextureFormat>>()))
            .Returns((int requested, IReadOnlyList<TextureFormat> _) => requested);
        context
            .Setup(c => c.CreateTexture2D(16, 16, It.IsAny<TextureFormat>(), It.IsAny<int>()))
            .Returns((int w, int h, TextureFormat f, int s) => AllocateBudgeted(w, h, f, s));
        context
            .Setup(c => c.CopyTexture(It.IsAny<ITexture2D>(), It.IsAny<ITexture2D>()))
            .Callback((ITexture2D _, ITexture2D dst) => renderedOutputs.Add(dst));
        return context;
    }

    private sealed class StubTexture2D(
        int width,
        int height,
        TextureFormat format,
        int sampleCount,
        Action onDispose,
        Func<ITexture2D, byte[]> downloadPixels
    ) : ITexture2D
    {
        private bool _disposed;
        public int Width => width;
        public int Height => height;
        public TextureFormat Format => format;
        public int SampleCount => sampleCount;
        public IntPtr NativeHandle => IntPtr.Zero;
        public IntPtr NativeViewHandle => IntPtr.Zero;
        public bool RequiresSkiaFlushForBackendInterop => false;

        public void Upload(ReadOnlySpan<byte> data) { }

        public byte[] DownloadPixels() => downloadPixels(this);

        public SKSurface CreateSkiaSurface() => throw new NotSupportedException();

        public void PrepareForRender() { }

        public void PrepareForSampling() { }

        public void PrepareForSkiaRendering() { }

        public void PrepareForSkiaSampling(bool requireCompletion) { }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                onDispose();
            }
        }
    }

    private sealed class StubRenderPass3D(int sampleCount) : IRenderPass3D
    {
        public int SampleCount => sampleCount;

        public void Begin(IFramebuffer3D framebuffer, ReadOnlySpan<Color> clearColors, float clearDepth = 1.0f) { }

        public void BindPipeline(IPipeline3D pipeline) { }

        public void End() { }

        public void BindVertexBuffer(IBuffer buffer) { }

        public void BindIndexBuffer(IBuffer buffer) { }

        public void BindDescriptorSet(IPipeline3D pipeline, IDescriptorSet descriptorSet) { }

        public void DrawIndexed(
            uint indexCount,
            uint instanceCount = 1,
            uint firstIndex = 0,
            int vertexOffset = 0,
            uint firstInstance = 0
        ) { }

        public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) { }

        public void SetPushConstants<T>(T data)
            where T : unmanaged { }

        public void Dispose() { }
    }

    private static ITexture2D AllocateTexture(
        List<AllocatedTexture> textures,
        int width,
        int height,
        TextureFormat format,
        int sampleCount = 1
    )
    {
        var texture = new Mock<ITexture2D>();
        texture.SetupGet(t => t.Width).Returns(width);
        texture.SetupGet(t => t.Height).Returns(height);
        texture.SetupGet(t => t.Format).Returns(format);
        texture.SetupGet(t => t.SampleCount).Returns(sampleCount);
        textures.Add(new AllocatedTexture(width, texture));
        return texture.Object;
    }

    private static Mock<IGraphicsContext> CreateContext(Func<int, int, TextureFormat, ITexture2D> allocate)
    {
        Mock<IGraphicsContext> context = LooseDevice();
        context
            .Setup(c => c.CreateTexture2D(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<TextureFormat>()))
            .Returns(allocate);
        return context;
    }

    private sealed record AllocatedTexture(int Width, Mock<ITexture2D> Mock);
}
