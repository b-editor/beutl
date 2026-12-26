using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// StrokeEffect, FlatShadow, PartsSplitEffect, Puppet and Clipping's AutoClip each find something in their targets, such
// as an outline, and finding it reads the target back, which waits for the GPU. They keep what they found while the
// renderer can tell a target holds what it held: frames that change nothing read nothing back, nor does a change to the
// effect's own settings, and a change to the content is found again and draws what a fresh render does. One renderer
// renders frame after frame, as the preview and an export do.
[NonParallelizable]
[TestFixture]
public sealed class TargetAnalysisReuseTests
{
    private const int Size = 64;

    public sealed record Case(
        string Name,
        Func<FilterEffect> CreateEffect,
        Action<FilterEffect>? ChangeSetting,
        Func<FilterEffect.Resource, int> Analyses
    )
    {
        public override string ToString() => Name;
    }

    private static Pen OutsidePen()
    {
        var pen = new Pen();
        pen.Thickness.Value = 3;
        pen.Brush.Value = Brushes.Red;
        pen.StrokeAlignment.Value = StrokeAlignment.Outside;
        return pen;
    }

    private static PuppetPin Pin(Point rest, Point position) =>
        new() { RestPosition = { Value = rest }, Position = { Value = position } };

    private static IEnumerable<TestCaseData> Cases()
    {
        Case[] cases =
        [
            new(
                "StrokeEffect",
                static () => new StrokeEffect { Pen = { Value = OutsidePen() } },
                static effect => ((StrokeEffect)effect).Pen.Value!.Thickness.Value = 5,
                static resource => ((StrokeEffect.Resource)resource).Outlines.Analyses
            ),
            new(
                "FlatShadow",
                static () =>
                    new FlatShadow
                    {
                        Angle = { Value = 45 },
                        Length = { Value = 6 },
                        Brush = { Value = Brushes.Red },
                    },
                static effect => ((FlatShadow)effect).Length.Value = 10,
                static resource => ((FlatShadow.Resource)resource).Outlines.Analyses
            ),
            new(
                "PartsSplitEffect",
                static () => new PartsSplitEffect(),
                null,
                static resource => ((PartsSplitEffect.Resource)resource).Parts.Analyses
            ),
            new(
                "Clipping",
                // Centring what it keeps moves the content by what was found.
                static () => new Clipping { AutoClip = { Value = true }, AutoCenter = { Value = true } },
                static effect => ((Clipping)effect).Top.Value = 2,
                static resource => ((Clipping.Resource)resource).Edges.Analyses
            ),
            new(
                "Puppet",
                static () =>
                {
                    var puppet = new Puppet();
                    puppet.Pins.Add(Pin(new Point(0.1f, 0.5f), new Point(0.1f, 0.5f)));
                    puppet.Pins.Add(Pin(new Point(0.4f, 0.5f), new Point(0.45f, 0.6f)));
                    return puppet;
                },
                static effect => ((Puppet)effect).Pins[1].Position.Value = new Point(0.45f, 0.7f),
                static resource => ((Puppet.Resource)resource).MeshCache.MaskSamples
            ),
        ];

        foreach (Case @case in cases)
        {
            string name = $"{@case.Name}_looks_at_its_target_again_only_for_new_content";
            yield return new TestCaseData(@case, false).SetName($"{name}_as_an_export_renders");
            yield return new TestCaseData(@case, true).SetName($"{name}_with_the_render_cache");
        }
    }

    private static RectShape Content(FilterEffect effect) =>
        new()
        {
            Width = { Value = 30 },
            Height = { Value = 20 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
            Transform = { Value = new TranslateTransform(16, 20) },
            FilterEffect = { Value = effect },
        };

    // Clears the right half of the content, which keeps its bounds.
    private static LinearGradientBrush HalfClear()
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = { Value = new RelativePoint(0, 0.5f, RelativeUnit.Relative) },
            EndPoint = { Value = new RelativePoint(1, 0.5f, RelativeUnit.Relative) },
        };
        gradient.GradientStops.Add(new GradientStop(Colors.White, 0));
        gradient.GradientStops.Add(new GradientStop(Colors.White, 0.5f));
        gradient.GradientStops.Add(new GradientStop(Colors.Transparent, 0.5f));
        gradient.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        return gradient;
    }

    private static void Render(Renderer renderer, Drawable.Resource resource) =>
        renderer.Render(
            new CompositionFrame(
                [resource],
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                new PixelSize(Size, Size),
                null
            )
        );

    private static Renderer CreateRenderer(bool cacheEnabled)
    {
        Renderer renderer = RendererTestSupport.CreateCpuRenderer(Size, Size);
        renderer.CacheOptions = cacheEnabled ? RenderCacheOptions.Enabled : RenderCacheOptions.Disabled;
        return renderer;
    }

    private static void Reconcile(Drawable.Resource resource, Drawable drawable)
    {
        bool versionBumped = false;
        resource.Reconcile(drawable, CompositionContext.Default, ref versionBumped);
    }

    private static Bitmap RenderFresh(Drawable drawable)
    {
        using var resource = (Drawable.Resource)drawable.ToResource(CompositionContext.Default);
        return RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
            return renderer.Snapshot();
        });
    }

    private static Bitmap RenderFresh(Case @case, bool halfClear)
    {
        FilterEffect effect = @case.CreateEffect();
        @case.ChangeSetting?.Invoke(effect);
        RectShape shape = Content(effect);
        if (halfClear)
            shape.Fill.Value = HalfClear();

        return RenderFresh(shape);
    }

    [TestCaseSource(nameof(Cases))]
    public void An_effect_finds_what_is_in_its_target_again_only_for_new_content(Case @case, bool cacheEnabled)
    {
        FilterEffect effect = @case.CreateEffect();
        RectShape shape = Content(effect);
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);
        int Analyses() => @case.Analyses(resource.FilterEffect!);

        var counts = new List<int>();
        (Bitmap first, Bitmap unchanged, Bitmap setting, Bitmap content) = RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled);
            Render(renderer, resource);
            Bitmap a = renderer.Snapshot();
            // Run past cache warm-up to check that enabling it doesn't change the behavior.
            // The custom callbacks do raw target work; the test doesn't require a cache hit.
            for (int frame = 0; frame < 5; frame++)
                Render(renderer, resource);
            Bitmap b = renderer.Snapshot();
            counts.Add(Analyses());

            @case.ChangeSetting?.Invoke(effect);
            Reconcile(resource, shape);
            Render(renderer, resource);
            Bitmap c = renderer.Snapshot();
            counts.Add(Analyses());

            shape.Fill.Value = HalfClear();
            Reconcile(resource, shape);
            Render(renderer, resource);
            Bitmap d = renderer.Snapshot();
            counts.Add(Analyses());

            Render(renderer, resource);
            counts.Add(Analyses());
            return (a, b, c, d);
        });

        using (first)
        using (unchanged)
        using (setting)
        using (content)
        using (Bitmap expectedSetting = RenderFresh(@case, halfClear: false))
        using (Bitmap expectedContent = RenderFresh(@case, halfClear: true))
        {
            Assert.Multiple(() =>
            {
                Assert.That(counts[0], Is.EqualTo(1), "frames that change nothing found it again");
                Assert.That(counts[1], Is.EqualTo(1), "a change to the effect's own settings found it again");
                Assert.That(counts[2], Is.EqualTo(2), "new content was not looked at");
                Assert.That(counts[3], Is.EqualTo(2), "a frame after the change found it again");
                GoldenImageHarness.AssertByteIdentical(
                    first,
                    unchanged,
                    "an unchanged frame",
                    requireVisibleContent: true
                );
                GoldenImageHarness.AssertByteIdentical(
                    expectedSetting,
                    setting,
                    "the changed setting",
                    requireVisibleContent: true
                );
                GoldenImageHarness.AssertByteIdentical(
                    expectedContent,
                    content,
                    "the changed content",
                    requireVisibleContent: true
                );
                Assert.That(
                    content.GetPixelSpan().ToArray(),
                    Is.Not.EqualTo(setting.GetPixelSpan().ToArray()),
                    "the content did not change what the effect draws"
                );
            });
        }
    }

    private static FilterEffectGroup StrokeUnderShadow(float thickness)
    {
        Pen pen = OutsidePen();
        pen.Thickness.Value = thickness;
        var group = new FilterEffectGroup();
        group.Children.Add(new StrokeEffect { Pen = { Value = pen } });
        group.Children.Add(
            new FlatShadow
            {
                Angle = { Value = 45 },
                Length = { Value = 6 },
                Brush = { Value = Brushes.Red },
            }
        );
        return group;
    }

    // In a group each effect takes what the one before it left, so a change to the settings of one is new content for
    // the next, while the one that changed still takes what it took.
    [Test]
    public void A_change_to_an_effect_is_new_content_for_the_next_one_in_its_group()
    {
        FilterEffectGroup group = StrokeUnderShadow(3);
        RectShape shape = Content(group);
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);
        (int Stroke, int Shadow) Analyses()
        {
            var effects = (FilterEffectGroup.Resource)resource.FilterEffect!;
            return (
                effects.Children.OfType<StrokeEffect.Resource>().Single().Outlines.Analyses,
                effects.Children.OfType<FlatShadow.Resource>().Single().Outlines.Analyses
            );
        }

        var counts = new List<(int Stroke, int Shadow)>();
        Bitmap changed = RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
            Render(renderer, resource);
            counts.Add(Analyses());
            ((StrokeEffect)group.Children[0]).Pen.Value!.Thickness.Value = 5;
            Reconcile(resource, shape);
            Render(renderer, resource);
            counts.Add(Analyses());
            return renderer.Snapshot();
        });

        using (changed)
        using (Bitmap expected = RenderFresh(Content(StrokeUnderShadow(5))))
        {
            Assert.Multiple(() =>
            {
                Assert.That(counts[0], Is.EqualTo((1, 1)), "frames that change nothing looked again");
                Assert.That(counts[1], Is.EqualTo((1, 2)), "a thicker stroke is new content for the shadow alone");
                GoldenImageHarness.AssertByteIdentical(
                    expected,
                    changed,
                    "a thicker stroke under the shadow",
                    requireVisibleContent: true
                );
            });
        }
    }

    private static FilterEffectGroup StrokeBeforePassthroughGraph()
    {
        var graph = new NodeGraphFilterEffect();
        GraphModel model = graph.Model.Value!;
        var input = new FilterEffectInputNode();
        var output = new OutputNode();
        model.Nodes.Add(input);
        model.Nodes.Add(output);
        model.Connect(output.InputPort, input.Output);

        var group = new FilterEffectGroup();
        group.Children.Add(new StrokeEffect { Pen = { Value = OutsidePen() } });
        group.Children.Add(graph);
        return group;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_stroke_before_a_passthrough_node_graph_reuses_its_outline(bool cacheEnabled)
    {
        RectShape shape = Content(StrokeBeforePassthroughGraph());
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);
        int Analyses() =>
            ((FilterEffectGroup.Resource)resource.FilterEffect!)
                .Children.OfType<StrokeEffect.Resource>()
                .Single()
                .Outlines.Analyses;

        (Bitmap before, Bitmap changed, int unchangedCount, int changedCount) = RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled);
            for (int frame = 0; frame < 6; frame++)
                Render(renderer, resource);
            int countBeforeChange = Analyses();
            Bitmap initialFrame = renderer.Snapshot();

            shape.Fill.Value = HalfClear();
            Reconcile(resource, shape);
            Render(renderer, resource);
            Render(renderer, resource);
            return (initialFrame, renderer.Snapshot(), countBeforeChange, Analyses());
        });

        RectShape fresh = Content(StrokeBeforePassthroughGraph());
        fresh.Fill.Value = HalfClear();
        using (before)
        using (changed)
        using (Bitmap expected = RenderFresh(fresh))
        {
            Assert.Multiple(() =>
            {
                Assert.That(unchangedCount, Is.EqualTo(1), "unchanged content was traced again");
                Assert.That(changedCount, Is.EqualTo(2), "changed content must be traced exactly once more");
                GoldenImageHarness.AssertByteIdentical(
                    expected,
                    changed,
                    "new content before a passthrough graph",
                    requireVisibleContent: true
                );
                Assert.That(
                    changed.GetPixelSpan().ToArray(),
                    Is.Not.EqualTo(before.GetPixelSpan().ToArray()),
                    "the content change did not reach the output"
                );
            });
        }
    }

    private static NodeGraphFilterEffect StrokeInGraph()
    {
        var graph = new NodeGraphFilterEffect();
        GraphModel model = graph.Model.Value!;
        var input = new FilterEffectInputNode();
        var stroke = new FilterEffectNode<StrokeEffect>();
        stroke.Object.Value.Pen.Value = OutsidePen();
        var output = new OutputNode();
        model.Nodes.Add(input);
        model.Nodes.Add(stroke);
        model.Nodes.Add(output);
        model.Connect((IInputPort)stroke.Items[1], input.Output);
        model.Connect(output.InputPort, (IOutputPort)stroke.Items[0]);
        return graph;
    }

    // A node graph hands its input to the effects inside it instead of recording it as their children, so a stamp of
    // their children says nothing about it, and an effect there must look at new content again.
    [Test]
    public void A_stroke_inside_a_node_graph_follows_new_content()
    {
        RectShape shape = Content(StrokeInGraph());
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

        Bitmap changed = RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
            Render(renderer, resource);
            shape.Fill.Value = HalfClear();
            Reconcile(resource, shape);
            Render(renderer, resource);
            return renderer.Snapshot();
        });

        RectShape fresh = Content(StrokeInGraph());
        fresh.Fill.Value = HalfClear();
        using (changed)
        using (Bitmap expected = RenderFresh(fresh))
        {
            GoldenImageHarness.AssertByteIdentical(
                expected,
                changed,
                "new content inside a node graph",
                requireVisibleContent: true
            );
        }
    }
}
