using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public sealed class SceneCompositorDisabledObjectsTests
{
    [Test]
    public void A_single_frame_bypass_keeps_nested_siblings_and_leaves_the_project_and_delivery_unchanged()
    {
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var target = new HueRotate { Angle = { Value = 180 } };
            var shift = new TransformEffect { Transform = { Value = new TranslateTransform(12, 0) } };
            var nested = new FilterEffectGroup { Children = { target, shift } };
            var affected = new RectShape
            {
                Width = { Value = 16 },
                Height = { Value = 16 },
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Fill = { Value = new SolidColorBrush(Colors.Red) },
                FilterEffect = { Value = new FilterEffectGroup { Children = { nested } } },
            };
            var unaffected = new RectShape
            {
                Width = { Value = 12 },
                Height = { Value = 16 },
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Transform = { Value = new TranslateTransform(32, 0) },
                Fill = { Value = new SolidColorBrush(Colors.Red) },
                FilterEffect = { Value = new FilterEffectPresenter
                {
                    Target = { Expression = Expression.CreateReference<FilterEffect>(target.Id.Value) },
                } },
            };
            var first = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Objects = { affected } };
            var second = new Element { Length = { Value = MediaTime.FromSeconds(1) }, ZIndex = { Value = 1 }, Objects = { unaffected } };
            var scene = new Scene(48, 16, string.Empty) { Children = { first, second } };
            _ = new Project { Items = { scene } };
            string saved = CoreSerializer.SerializeToJsonObject(first).ToJsonString();
            int postedEdits = 0;
            scene.Edited += (_, _) => postedEdits++;

            using var preview = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
            using var delivery = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Delivery,
                disableResourceShare: true, forceOriginalSource: true);
            static Bgra8888[] RenderPixels(SceneRenderer renderer, CompositionFrame frame)
            {
                renderer.Render(frame);
                using Bitmap snapshot = renderer.Snapshot();
                using Bitmap pixels = snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
                return pixels.GetPixelSpan<Bgra8888>().ToArray();
            }

            Bgra8888[] baseline = RenderPixels(delivery, delivery.Compositor.EvaluateGraphics(MediaTime.Zero));
            Bgra8888[] before = RenderPixels(preview, preview.Compositor.EvaluateGraphicsWithBypassedFilterEffect(MediaTime.Zero, target));
            Bgra8888[] exportAfterBypass = RenderPixels(delivery, delivery.Compositor.EvaluateGraphics(MediaTime.Zero));
            Bgra8888[] after = RenderPixels(preview, preview.Compositor.EvaluateGraphics(MediaTime.Zero));
            Bgra8888[] beforeRow = before[(48 * 8)..(48 * 9)];
            Bgra8888[] afterRow = after[(48 * 8)..(48 * 9)];

            Assert.Multiple(() =>
            {
                Assert.That(target.IsEnabled.Value, Is.True);
                Assert.That(postedEdits, Is.Zero);
                Assert.That(CoreSerializer.SerializeToJsonObject(first).ToJsonString(), Is.EqualTo(saved));
                Assert.That(exportAfterBypass, Is.EqualTo(baseline));
                Assert.That(after, Is.EqualTo(baseline));
                Assert.That(beforeRow[18].R, Is.GreaterThan(250), "Without hue rotation the target remains red.");
                Assert.That(afterRow[18].R, Is.LessThan(64), "The normal side still applies the target.");
                Assert.That(beforeRow[5].A, Is.Zero, "The transform sibling still shifts the shape.");
                Assert.That(beforeRow[32..44], Is.EqualTo(afterRow[32..44]), "The other element keeps its reference to the effect.");
                Assert.That(afterRow[38], Is.EqualTo(afterRow[18]), "The reference applies the same rotation on both sides.");
            });
        });
    }

    // What a time controller plays is matched as it is played, and not as the clip has it at that time.
    [Test]
    public void An_element_that_is_evaluated_alone_is_played_by_its_time_controller()
    {
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var shape = new RectShape { Opacity = { Expression = Expression.Create<float>("Time * 100") } };
            var controller = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(0.5) } };
            var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Objects = { shape, controller, new TextBlock() } };
            var scene = new Scene(16, 16, string.Empty) { Children = { element } };
            _ = new Project { Items = { scene } };
            using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

            Drawable.Resource played = compositor.EvaluateDrawable(element, shape, MediaTime.FromSeconds(0.25), null, null)!;
            Assert.That(((DrawableTimeController.Resource)played).Target!.Opacity, Is.EqualTo(75).Within(0.1));
        });
    }

    // The curves tab reads the colors a Curves effect receives from a frame rendered without it. Only that frame's
    // compositor leaves the effect out: the preview's evaluates it as before, and the effect itself stays on.
    [Test]
    public void A_compositor_evaluates_the_objects_it_disables_as_turned_off()
    {
        var curves = new Curves();
        var blur = new Blur();
        var shape = new RectShape { Width = { Value = 8 }, Height = { Value = 8 } };
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        group.Children.Add(curves);
        group.Children.Add(blur);
        var scene = new Scene(16, 16, string.Empty);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(shape);
        scene.Children.Add(element);

        using var preview = new SceneCompositor(scene, TestFonts.RenderServices);
        using var sampling = new SceneCompositor(scene, TestFonts.RenderServices) { DisabledObjects = new HashSet<EngineObject> { curves } };

        Assert.Multiple(() =>
        {
            Assert.That(EnabledEffects(preview), Is.EqualTo(new[] { true, true }));
            Assert.That(EnabledEffects(sampling), Is.EqualTo(new[] { false, true }));
            Assert.That(EnabledEffects(preview), Is.EqualTo(new[] { true, true }), "Evaluating without it changes nothing else.");
            Assert.That(curves.IsEnabled.Value, Is.True);
        });
    }

    // The match of colors shows what its correction would do to one element before it writes it. An effect that samples its input at
    // other times gets the corrected input too.
    [Test]
    public void An_effect_can_lead_those_of_an_element_that_is_evaluated_alone()
    {
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var earlier = new HueRotate { Angle = { Value = 180 } };
            var shape = new RectShape
            {
                Width = { Value = 16 },
                Height = { Value = 16 },
                Fill = { Value = new SolidColorBrush(Colors.White) },
                FilterEffect = { Value = new FilterEffectGroup { Children = { earlier, new MotionBlur() } } },
            };
            var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Objects = { shape } };
            var scene = new Scene(16, 16, string.Empty) { Children = { element } };
            _ = new Project { Items = { scene } };
            var group = (FilterEffectGroup)shape.FilterEffect.Value!;
            var correction = new ColorGrading { Gain = { Value = new GradingColor(1, 0, 0) } };
            using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

            (int R, int G) plain = Draw(null), led = Draw(new LeadingFilterEffect(group, correction));
            correction.Gain.Value = new GradingColor(0, 1, 0);
            (int R, int G) changed = Draw(new LeadingFilterEffect(group, correction)), after = Draw(null);

            Assert.Multiple(() =>
            {
                Assert.That(plain, Is.EqualTo((255, 255)));
                Assert.That(led, Is.EqualTo((255, 0)), "The effect that is left out does not turn the red.");
                Assert.That(changed, Is.EqualTo((0, 255)));
                Assert.That(after, Is.EqualTo(plain));
                Assert.That(group.Children, Has.Count.EqualTo(2));
            });

            (int, int) Draw(LeadingFilterEffect? leading)
            {
                Drawable.Resource resource = compositor.EvaluateDrawable(
                    element, shape, MediaTime.FromSeconds(0.5), new HashSet<EngineObject> { earlier }, leading)!;
                using var root = new DrawableRenderNode(resource);
                using (var context = new GraphicsContext2D(root, new Size(16, 16), 1))
                    resource.Render(context);

                var request = new RenderNodeRenderRequest { Intent = RenderIntent.Preview, TargetDomain = new Rect(0, 0, 16, 16) };
                using var renderer = new RenderNodeRenderer(root, request);
                using RenderNodeRasterization drawn = renderer.Rasterize(request with { RequestedRegion = new Rect(0, 0, 16, 16) });
                using Bitmap pixels = drawn.Bitmap!.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
                Bgra8888 middle = pixels.GetPixelSpan<Bgra8888>()[(16 * 8) + 8];
                return (middle.R, middle.G);
            }
        });
    }

    // The curves tab reads the colors a Curves effect receives from a frame where the effects after it change no colors,
    // while an effect that moves pixels still puts them where the preview shows them.
    [Test]
    public void Effects_after_a_picked_one_keep_their_moves_and_change_no_colors()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var curves = new Curves();
        var turn = new HueRotate { Angle = { Value = 180 } };
        var move = new TransformEffect { Transform = { Value = new TranslateTransform(16, 0) } };
        var shape = new RectShape
        {
            Width = { Value = 32 },
            Height = { Value = 32 },
            Fill = { Value = new SolidColorBrush(Colors.Red) },
        };
        var chain = (FilterEffectGroup)shape.FilterEffect.Value!;
        chain.Children.Add(curves);
        chain.Children.Add(turn);
        chain.Children.Add(move);
        var scene = new Scene(32, 32, string.Empty);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(shape);
        scene.Children.Add(element);

        Bgra8888[] preview = MiddleRow(scene, _ => { });
        Bgra8888[] picked = MiddleRow(scene, compositor =>
        {
            compositor.DisabledObjects = new HashSet<EngineObject> { curves };
            compositor.ColorStagesSkipped = FilterEffectOrder.After(curves);
        });

        Assert.Multiple(() =>
        {
            Assert.That(preview[24].R, Is.LessThan(64), "The preview turns the red away.");
            Assert.That(picked[24].R, Is.GreaterThan(250), "The picked frame keeps the red.");
            Assert.That(Math.Max(picked[24].G, picked[24].B), Is.LessThan(5));
            Assert.That((preview[8].A, picked[8].A), Is.EqualTo(((byte)0, (byte)0)), "Both move the rect off the left half.");
        });
    }

    // A group draws each of its children as an effect of its own, so a color effect in a later group, or in the effects
    // of a drawable group around the drawable, changes no colors in the picked frame either.
    [Test]
    public void Effects_in_groups_after_a_picked_one_change_no_colors()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var curves = new Curves();
        var shape = new RectShape
        {
            Width = { Value = 32 },
            Height = { Value = 32 },
            Fill = { Value = new SolidColorBrush(Colors.Red) },
        };
        var chain = (FilterEffectGroup)shape.FilterEffect.Value!;
        chain.Children.Add(curves);
        var later = new FilterEffectGroup();
        later.Children.Add(new HueRotate { Angle = { Value = 90 } });
        chain.Children.Add(later);
        var group = new DrawableGroup();
        group.Children.Add(shape);
        ((FilterEffectGroup)group.FilterEffect.Value!).Children.Add(new HueRotate { Angle = { Value = 90 } });
        var scene = new Scene(32, 32, string.Empty);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(group);
        scene.Children.Add(element);

        Bgra8888[] preview = MiddleRow(scene, _ => { });
        Bgra8888[] picked = MiddleRow(scene, compositor =>
        {
            compositor.DisabledObjects = new HashSet<EngineObject> { curves };
            compositor.ColorStagesSkipped = FilterEffectOrder.After(curves);
        });

        Assert.Multiple(() =>
        {
            Assert.That(preview[16].R, Is.LessThan(64), "The preview turns the red away.");
            Assert.That(picked[16].R, Is.GreaterThan(250), "The picked frame keeps the red.");
            Assert.That(Math.Max(picked[16].G, picked[16].B), Is.LessThan(5));
        });
    }

    // Delay Animation records its effect again for each part, and Range Animator tints and fades each part in a context
    // of its own, so neither saw the skipped color stages (#4911).
    [TestCase(false)]
    [TestCase(true)]
    public void A_delay_animation_or_range_animator_after_a_picked_one_changes_no_colors(bool rangeAnimator)
    {
        VulkanTestEnvironment.EnsureAvailable();
        var curves = new Curves();
        FilterEffect later;
        if (rangeAnimator)
        {
            later = new RangeAnimatorEffect
            {
                Color = { Value = Colors.Blue },
                ColorAmount = { Value = 100 },
                Opacity = { Value = 50 },
            };
        }
        else
        {
            var delay = new DelayAnimationEffect();
            ((FilterEffectGroup)delay.Effect.Value!).Children.Add(new HueRotate { Angle = { Value = 180 } });
            later = delay;
        }

        var shape = new RectShape
        {
            Width = { Value = 32 },
            Height = { Value = 32 },
            Fill = { Value = new SolidColorBrush(Colors.Red) },
        };
        var chain = (FilterEffectGroup)shape.FilterEffect.Value!;
        chain.Children.Add(curves);
        chain.Children.Add(later);
        var scene = new Scene(32, 32, string.Empty);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(shape);
        scene.Children.Add(element);

        Bgra8888[] preview = MiddleRow(scene, _ => { });
        Bgra8888[] picked = MiddleRow(scene, compositor =>
        {
            compositor.DisabledObjects = new HashSet<EngineObject> { curves };
            compositor.ColorStagesSkipped = FilterEffectOrder.After(curves);
        });

        Assert.Multiple(() =>
        {
            Assert.That(preview[16].R, Is.LessThan(64), "The preview turns the red away.");
            Assert.That(picked[16].R, Is.GreaterThan(250), "The picked frame keeps the red.");
            Assert.That(Math.Max(picked[16].G, picked[16].B), Is.LessThan(5));
            Assert.That(picked[16].A, Is.GreaterThan(250), "The picked frame keeps the alpha.");
        });
    }

    private static Bgra8888[] MiddleRow(Scene scene, Action<SceneCompositor> configure)
        => VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
            configure(renderer.Compositor);
            renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.Zero));
            using Bitmap snapshot = renderer.Snapshot();
            using Bitmap pixels = snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
            return pixels.GetRow<Bgra8888>(16).ToArray();
        });

    private static bool[] EnabledEffects(SceneCompositor compositor)
    {
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        Drawable.Resource drawable = frame.Objects.OfType<Drawable.Resource>().Single();
        return [.. ((FilterEffectGroup.Resource)drawable.FilterEffect!).Children.Select(effect => effect.IsEnabled)];
    }
}
