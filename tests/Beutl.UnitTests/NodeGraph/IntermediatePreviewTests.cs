using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.NodeGraph;

[NonParallelizable]
public class IntermediatePreviewTests
{
    private const string Code = """
        #version 450
        layout(location=0) in vec2 uv;
        layout(location=0) out vec4 color;
        layout(set=0,binding=0) uniform sampler2D source;
        void main() { color=vec4(1.0-texture(source,uv).rgb*0.5,1); }
        """;

    private const string SecondCode = """
        #version 450
        layout(location=0) in vec2 uv;
        layout(location=0) out vec4 color;
        layout(set=0,binding=0) uniform sampler2D source;
        void main() { color=vec4(texture(source,uv).rgb*0.5,1); }
        """;

    private const string ComputeCode = """
        #version 450
        layout(local_size_x=16, local_size_y=16) in;
        layout(set=0,binding=0) uniform sampler2D source;
        layout(set=0,binding=1,rgba16f) uniform writeonly image2D result;
        void main() {
            ivec2 pixel=ivec2(gl_GlobalInvocationID.xy);
            ivec2 size=imageSize(result);
            if(any(greaterThanEqual(pixel,size))) return;
            vec4 color=textureLod(source,(vec2(pixel)+0.5)/vec2(size),0.0);
            imageStore(result,pixel,vec4(1.0-color.rgb*0.5,1));
        }
        """;

    private const string GenerateCode = """
        #version 450
        layout(location=0) out vec4 color;
        void main() { color=vec4(0.25,0.5,0.75,1); }
        """;

    private static readonly Rect s_sourceBounds = new(0, 0, 64, 40);

    private enum PassKind
    {
        Fullscreen,
        Compute,
        Render,
        Invert,
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public void PreviewShowsThePass(bool shader, bool last)
    {
        VulkanTestEnvironment.EnsureAvailable();
        var effect = new NodeGraphFilterEffect();
        GraphModel graph = effect.Model.Value!;
        IOutputPort input = graph.Add(new FilterEffectInputNode()).Output;
        IOutputPort first = Pass(input), second = Pass(first);
        graph.Connect(graph.Add(new OutputNode()).InputPort, second);
        var preview = graph.Add(new PreviewNode());
        graph.Connect(preview.Input, last ? second : first);
        using IDisposable viewer = preview.AcquirePreview();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var fill = new SolidColorBrush(Colors.CornflowerBlue).ToResource(CompositionContext.Default);
            using var resource = effect.ToResource(CompositionContext.Default);
            using var root = ScaleRecordingTestHelper.Pipeline(
                new RectangleRenderNode(new Rect(0, 0, 64, 40), fill, null), resource.CreateRenderNode());
            using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(0, 0, 64, 40),
                CacheOptions = RenderCacheOptions.Disabled,
            });
            using RenderNodeRasterization output = renderer.Rasterize();
            Assert.That(Opaque(output.Bitmap!), Is.EqualTo(64 * 40), "The output of the graph");
        });

        Bitmap picture = preview.Items.OfType<NodeMonitor<Ref<Bitmap>?>>().Single().Value!.Value;
        Assert.That(Opaque(picture), Is.EqualTo(64 * 40), "The picture of the Preview node");

        IOutputPort Pass(IOutputPort source)
        {
            GraphNode node = shader
                ? new ShaderFullscreenPassNode { Code = { Value = Code } }
                : new FilterEffectNode<Invert>();
            graph.Nodes.Add(node);
            graph.Connect(shader ? node.In("source") : node.NamedInput("Input"), source);
            return shader ? node.Out("color") : node.Items.OfType<IOutputPort>().Single();
        }
    }

    [Test]
    public void PreviewShowsItsPassWhateverFollowsIt()
    {
        VulkanTestEnvironment.EnsureAvailable();
        PassKind[] previewedKinds = [PassKind.Fullscreen, PassKind.Compute, PassKind.Render, PassKind.Invert];
        PassKind[] followerKinds = [PassKind.Fullscreen, PassKind.Invert];

        foreach (PassKind previewed in previewedKinds)
        {
            foreach (PassKind follower in followerKinds)
            {
                for (int position = 0; position < 3; position++)
                {
                    string combination = $"previewed={previewed}, position={position}, follower={follower}";
                    (NodeGraphFilterEffect effect, PreviewNode? preview) = BuildChain(previewed, follower, position, 3, withPreview: true);
                    Rendered rendered = Render(effect, [preview!], s_sourceBounds);
                    (NodeGraphFilterEffect baselineEffect, _) = BuildChain(previewed, follower, position, 3, withPreview: false);
                    Rendered baseline = Render(baselineEffect, [], s_sourceBounds);
                    (NodeGraphFilterEffect prefixEffect, _) = BuildChain(previewed, follower, position, position + 1, withPreview: false);
                    Rendered expected = Render(prefixEffect, [], s_sourceBounds);

                    PreviewPicture picture = rendered.Previews[0];
                    Assert.Multiple(() =>
                    {
                        Assert.That((picture.Width, picture.Height), Is.EqualTo((64, 40)),
                            $"{combination}: the Preview node's picture size");
                        AssertPixelsEqual(expected.Output, picture.Pixels,
                            $"{combination}: the Preview node must show the picture of its pass");
                        Assert.That(rendered.Bounds, Is.EqualTo(baseline.Bounds),
                            $"{combination}: the graph output bounds with a Preview node");
                        AssertPixelsEqual(baseline.Output, rendered.Output,
                            $"{combination}: the graph output with a Preview node");
                    });
                }
            }
        }
    }

    [Test]
    public void TwoPreviewsShowTheirOwnPictures()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var effect = new NodeGraphFilterEffect();
        GraphModel graph = effect.Model.Value!;
        IOutputPort input = graph.Add(new FilterEffectInputNode()).Output;
        (IOutputPort first, _) = AddPass(graph, PassKind.Fullscreen, input);
        var secondNode = graph.Add(new ShaderFullscreenPassNode { Code = { Value = SecondCode } });
        graph.Connect(secondNode.In("source"), first);
        IOutputPort second = secondNode.Out("color");
        graph.Connect(graph.Add(new OutputNode()).InputPort, second);
        var firstPreview = graph.Add(new PreviewNode());
        var secondPreview = graph.Add(new PreviewNode());
        graph.Connect(firstPreview.Input, first);
        graph.Connect(secondPreview.Input, second);

        Rendered rendered = Render(effect, [firstPreview, secondPreview], s_sourceBounds);

        var firstEffect = new NodeGraphFilterEffect();
        GraphModel firstGraph = firstEffect.Model.Value!;
        IOutputPort firstInput = firstGraph.Add(new FilterEffectInputNode()).Output;
        (IOutputPort firstOutput, _) = AddPass(firstGraph, PassKind.Fullscreen, firstInput);
        firstGraph.Connect(firstGraph.Add(new OutputNode()).InputPort, firstOutput);
        Rendered firstExpected = Render(firstEffect, [], s_sourceBounds);

        var baselineEffect = new NodeGraphFilterEffect();
        GraphModel baselineGraph = baselineEffect.Model.Value!;
        IOutputPort baselineInput = baselineGraph.Add(new FilterEffectInputNode()).Output;
        (IOutputPort baselineFirst, _) = AddPass(baselineGraph, PassKind.Fullscreen, baselineInput);
        var baselineSecond = baselineGraph.Add(new ShaderFullscreenPassNode { Code = { Value = SecondCode } });
        baselineGraph.Connect(baselineSecond.In("source"), baselineFirst);
        baselineGraph.Connect(baselineGraph.Add(new OutputNode()).InputPort, baselineSecond.Out("color"));
        Rendered baseline = Render(baselineEffect, [], s_sourceBounds);

        Assert.Multiple(() =>
        {
            AssertPixelsEqual(firstExpected.Output, rendered.Previews[0].Pixels,
                "The first Preview node must show the first pass");
            AssertPixelsEqual(baseline.Output, rendered.Previews[1].Pixels,
                "The second Preview node must show the second pass");
            Assert.That(rendered.Previews[1].Pixels, Is.Not.EqualTo(rendered.Previews[0].Pixels),
                "The two Preview nodes must show different pictures");
            AssertPixelsEqual(baseline.Output, rendered.Output,
                "The graph output must not change when both Preview nodes are present");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PreviewOfTheFirstPassIsCompleteForAPartialRequest(bool partialRequestedRegion)
    {
        VulkanTestEnvironment.EnsureAvailable();
        (NodeGraphFilterEffect effect, PreviewNode? preview) = BuildChain(
            PassKind.Fullscreen, PassKind.Fullscreen, 0, 2, withPreview: true);
        (NodeGraphFilterEffect baselineEffect, _) = BuildChain(
            PassKind.Fullscreen, PassKind.Fullscreen, 0, 2, withPreview: false);
        (NodeGraphFilterEffect expectedEffect, _) = BuildChain(
            PassKind.Fullscreen, PassKind.Fullscreen, 0, 1, withPreview: false);
        Rect targetDomain = partialRequestedRegion ? s_sourceBounds : new Rect(8, 4, 32, 20);
        Rect? requestedRegion = partialRequestedRegion ? new Rect(8, 4, 32, 20) : null;

        Rendered whole = Render(effect, [preview!], s_sourceBounds);
        Rendered partial = Render(effect, [preview!], targetDomain, requestedRegion);
        Rendered baseline = Render(baselineEffect, [], targetDomain, requestedRegion);
        Rendered expected = Render(expectedEffect, [], s_sourceBounds);

        Assert.Multiple(() =>
        {
            Assert.That(
                (whole.Previews[0].Width, whole.Previews[0].Height),
                Is.EqualTo((64, 40)),
                "The Preview node's picture must cover the whole first pass");
            AssertPixelsEqual(expected.Output, whole.Previews[0].Pixels,
                "The Preview node must show the first pass for the whole region");
            Assert.That(
                (partial.Previews[0].Width, partial.Previews[0].Height),
                Is.EqualTo((whole.Previews[0].Width, whole.Previews[0].Height)),
                "A partial request must not clip the Preview node's picture");
            AssertPixelsEqual(whole.Previews[0].Pixels, partial.Previews[0].Pixels,
                "A partial request must not change the Preview node's picture");
            Assert.That(partial.Bounds, Is.EqualTo(baseline.Bounds),
                "A partial request must have the same output bounds with a Preview node");
            AssertPixelsEqual(baseline.Output, partial.Output,
                "A partial request must have the same output with a Preview node");
        });
    }

    [Test]
    public void PreviewShowsTheFirstPassWhenNothingAfterItReadsIt()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var effect = new NodeGraphFilterEffect();
        GraphModel graph = effect.Model.Value!;
        IOutputPort input = graph.Add(new FilterEffectInputNode()).Output;
        (IOutputPort first, _) = AddPass(graph, PassKind.Fullscreen, input);
        var generating = graph.Add(new ShaderFullscreenPassNode { Code = { Value = GenerateCode } });
        graph.Connect(graph.Add(new OutputNode()).InputPort, generating.Out("color"));
        var preview = graph.Add(new PreviewNode());
        graph.Connect(preview.Input, first);

        Rendered rendered = Render(effect, [preview], s_sourceBounds);

        var referenceEffect = new NodeGraphFilterEffect();
        GraphModel referenceGraph = referenceEffect.Model.Value!;
        IOutputPort referenceInput = referenceGraph.Add(new FilterEffectInputNode()).Output;
        (IOutputPort referenceOutput, _) = AddPass(referenceGraph, PassKind.Fullscreen, referenceInput);
        referenceGraph.Connect(referenceGraph.Add(new OutputNode()).InputPort, referenceOutput);
        Rendered expected = Render(referenceEffect, [], s_sourceBounds);

        Assert.Multiple(() =>
        {
            AssertPixelsEqual(expected.Output, rendered.Previews[0].Pixels,
                "The Preview node must show the first pass even when nothing after it reads that pass");
            Assert.That(rendered.Previews[0].Pixels, Is.Not.EqualTo(rendered.Output),
                "The second pass must generate its own picture");
        });
    }

    private static (NodeGraphFilterEffect Effect, PreviewNode? Preview) BuildChain(
        PassKind previewed,
        PassKind follower,
        int previewPosition,
        int nodeCount,
        bool withPreview)
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel graph = effect.Model.Value!;
        IOutputPort previous = graph.Add(new FilterEffectInputNode()).Output;
        IOutputPort? previewedOutput = null;
        for (int index = 0; index < nodeCount; index++)
        {
            (IOutputPort output, _) = AddPass(graph, index == previewPosition ? previewed : follower, previous);
            previous = output;
            if (index == previewPosition)
                previewedOutput = output;
        }

        graph.Connect(graph.Add(new OutputNode()).InputPort, previous);
        PreviewNode? preview = null;
        if (withPreview)
        {
            preview = graph.Add(new PreviewNode());
            graph.Connect(preview.Input, previewedOutput!);
        }

        return (effect, preview);
    }

    private static (IOutputPort Output, GraphNode Node) AddPass(GraphModel graph, PassKind kind, IOutputPort input)
    {
        switch (kind)
        {
            case PassKind.Fullscreen:
                {
                    var node = graph.Add(new ShaderFullscreenPassNode { Code = { Value = Code } });
                    graph.Connect(node.In("source"), input);
                    return (node.Out("color"), node);
                }
            case PassKind.Compute:
                {
                    var node = graph.Add(new ShaderComputePassNode { Code = { Value = ComputeCode } });
                    graph.Connect(node.In("source"), input);
                    return (node.Out("result"), node);
                }
            case PassKind.Render:
                {
                    var node = graph.Add(new ShaderRenderPassNode { Fragment = { Value = Code } });
                    graph.Connect(node.In("source"), input);
                    return (node.Out("color"), node);
                }
            case PassKind.Invert:
                {
                    var node = graph.Add(new FilterEffectNode<Invert>());
                    graph.Connect(node.NamedInput("Input"), input);
                    return (node.Items.OfType<IOutputPort>().Single(), node);
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static Rendered Render(
        NodeGraphFilterEffect effect,
        IReadOnlyList<PreviewNode> previews,
        Rect? targetDomain = null,
        Rect? requestedRegion = null)
    {
        var viewers = new List<IDisposable>();
        try
        {
            foreach (PreviewNode preview in previews)
                viewers.Add(preview.AcquirePreview());

            return VulkanTestEnvironment.InvokeOnRenderThread(() =>
            {
                using var fill = new SolidColorBrush(Colors.CornflowerBlue).ToResource(CompositionContext.Default);
                using var resource = effect.ToResource(CompositionContext.Default);
                using var root = ScaleRecordingTestHelper.Pipeline(
                    new RectangleRenderNode(s_sourceBounds, fill, null), resource.CreateRenderNode());
                using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    TargetDomain = targetDomain,
                    RequestedRegion = requestedRegion,
                    CacheOptions = RenderCacheOptions.Disabled,
                });
                using RenderNodeRasterization rasterization = renderer.Rasterize();
                Bitmap output = rasterization.Bitmap
                    ?? throw new AssertionException("The graph produced no output bitmap.");
                PreviewPicture[] pictures = previews.Select(preview =>
                {
                    NodeMonitor<Ref<Bitmap>?> monitor =
                        preview.Items.OfType<NodeMonitor<Ref<Bitmap>?>>().Single();
                    Ref<Bitmap>? picture = monitor.Value;
                    Assert.That(picture, Is.Not.Null, "The Preview node produced no picture.");
                    Bitmap bitmap = picture!.Value;
                    return new PreviewPicture(
                        bitmap.Width,
                        bitmap.Height,
                        bitmap.GetPixelSpan<ushort>().ToArray());
                }).ToArray();
                return new Rendered(
                    rasterization.Bounds,
                    output.GetPixelSpan<ushort>().ToArray(),
                    pictures);
            });
        }
        finally
        {
            foreach (IDisposable viewer in viewers)
                viewer.Dispose();
        }
    }

    private static void AssertPixelsEqual(ushort[] expected, ushort[] actual, string message)
    {
        if (actual.Length != expected.Length)
        {
            Assert.That(actual.Length, Is.EqualTo(expected.Length), $"{message} (pixel count)");
            return;
        }

        for (int index = 0; index < expected.Length; index++)
        {
            if (actual[index] == expected[index])
                continue;

            int pixel = index / 4;
            int channel = index % 4;
            Assert.That(actual[index], Is.EqualTo(expected[index]),
                $"{message}: pixel {pixel}, channel {channel}");
            return;
        }
    }

    private static int Opaque(Bitmap bitmap)
    {
        Half[] values = bitmap.GetPixelSpan<Half>().ToArray();
        return Enumerable.Range(0, values.Length / 4).Count(index => (float)values[index * 4 + 3] > .5f);
    }

    private sealed record PreviewPicture(int Width, int Height, ushort[] Pixels);

    private sealed record Rendered(Rect Bounds, ushort[] Output, PreviewPicture[] Previews);
}
