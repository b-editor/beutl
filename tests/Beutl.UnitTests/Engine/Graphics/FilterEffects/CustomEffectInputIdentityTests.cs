using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// A callback that keeps work across frames (CustomFilterEffectOptions.ReusesWorkForUnchangedInput) learns from the
// renderer whether its targets hold what they held before, without reading them back, which waits for the GPU.
// StrokeEffect uses it to skip the readback of a caption that stays the same. An identity it is given must never repeat
// over other pixels, so these render one renderer frame after frame, as the preview and an export do.
[NonParallelizable]
[TestFixture]
public sealed class CustomEffectInputIdentityTests
{
    private const int Size = 64;

    private sealed record Observation(object? Identity, byte[] Pixels);

    // Reads what the renderer says each target holds, and what each one does hold.
    private static Action<int, CustomFilterEffectContext> Observe(List<Observation> observations) =>
        (_, custom) =>
        {
            for (int i = 0; i < custom.Targets.Count; i++)
            {
                object? identity = custom.GetInputIdentity(i);
                using Bitmap pixels = custom.Targets[i].RenderTarget!.Snapshot();
                observations.Add(new Observation(identity, pixels.GetPixelSpan().ToArray()));
            }
        };

    private static EffectItemSuffixCallbackFilterEffect Observer(
        List<Observation> observations,
        CustomFilterEffectOptions options = CustomFilterEffectOptions.ReusesWorkForUnchangedInput
    ) => new((context, _) => context.CustomEffect(0, Observe(observations), static (_, bounds) => bounds, options));

    private static RectShape Rectangle(FilterEffect effect) =>
        new()
        {
            Width = { Value = 20 },
            Height = { Value = 12 },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = effect },
        };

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

    // A callback that keeps placement, as StrokeEffect does, is handed its content at the sub-pixel position the frame
    // gives it, so moving the drawable by half a pixel changes the pixels of its targets.
    [TestCase(true, false, TestName = "Frames_that_change_nothing_repeat_the_identity_with_the_render_cache")]
    [TestCase(false, false, TestName = "Frames_that_change_nothing_repeat_the_identity_as_an_export_renders")]
    [TestCase(false, true, TestName = "Frames_that_change_nothing_repeat_the_identity_of_content_that_keeps_placement")]
    public void Frames_that_change_nothing_repeat_the_identity_and_equal_identities_hold_equal_pixels(
        bool cacheEnabled,
        bool keepsPlacement
    )
    {
        var observations = new List<Observation>();
        var translate = new TranslateTransform();
        var fill = new SolidColorBrush(Colors.White);
        CustomFilterEffectOptions options = keepsPlacement
            ? CustomFilterEffectOptions.ReusesWorkForUnchangedInput | CustomFilterEffectOptions.KeepsPlacement
            : CustomFilterEffectOptions.ReusesWorkForUnchangedInput;
        var shape = new RectShape
        {
            Width = { Value = 20 },
            Height = { Value = 12 },
            Fill = { Value = fill },
            Transform = { Value = translate },
            FilterEffect = { Value = Observer(observations, options) },
        };
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

        RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled);
            // Run past cache warm-up to check that enabling it doesn't change the behavior.
            // The custom callbacks do raw target work; the test doesn't require a cache hit.
            for (int frame = 0; frame < 6; frame++)
                Render(renderer, resource);
            shape.Width.Value = 24;
            Reconcile(resource, shape);
            Render(renderer, resource);
            Render(renderer, resource);
            translate.X.Value = 0.5f;
            Reconcile(resource, shape);
            Render(renderer, resource);
            Render(renderer, resource);
            // As many pixels as at half a pixel, each covered differently.
            translate.X.Value = 0.75f;
            Reconcile(resource, shape);
            Render(renderer, resource);
            translate.X.Value = 3;
            Reconcile(resource, shape);
            Render(renderer, resource);
            fill.Color.Value = Colors.Gray;
            Reconcile(resource, shape);
            Render(renderer, resource);
            shape.Width.Value = 20;
            translate.X.Value = 0;
            Reconcile(resource, shape);
            Render(renderer, resource);
            Render(renderer, resource);
        });

        Assert.That(observations, Has.Count.EqualTo(15), "one target in each of fifteen frames");
        Assert.Multiple(() =>
        {
            Assert.That(observations.Select(observation => observation.Identity), Is.All.Not.Null);
            Assert.That(observations[1].Identity, Is.EqualTo(observations[0].Identity), "an unchanged frame");
            Assert.That(observations[2].Identity, Is.EqualTo(observations[0].Identity), "a third unchanged frame");
            Assert.That(observations[6].Identity, Is.Not.EqualTo(observations[0].Identity), "a wider rectangle");
            Assert.That(observations[7].Identity, Is.EqualTo(observations[6].Identity), "unchanged after the resize");
            Assert.That(observations[9].Identity, Is.EqualTo(observations[8].Identity), "unchanged after the move");
            Assert.That(observations[12].Identity, Is.Not.EqualTo(observations[11].Identity), "another fill");
            Assert.That(observations[14].Identity, Is.EqualTo(observations[13].Identity), "unchanged after the return");

            for (int i = 0; i < observations.Count; i++)
            {
                for (int j = i + 1; j < observations.Count; j++)
                {
                    if (Equals(observations[i].Identity, observations[j].Identity))
                    {
                        Assert.That(
                            observations[j].Pixels,
                            Is.EqualTo(observations[i].Pixels),
                            $"frames {i} and {j} have one identity over different pixels"
                        );
                    }
                }
            }
        });
    }

    // A blend mode other than SrcOver keeps its node out of the render cache: what it gives depends on what lies under
    // it, which the stamp of the nodes does not describe.
    [Test]
    public void A_blend_mode_in_the_input_leaves_no_identity()
    {
        var observations = new List<Observation>();
        var group = new DrawableGroup();
        group.Children.Add(
            new RectShape
            {
                Width = { Value = 20 },
                Height = { Value = 12 },
                Fill = { Value = Brushes.White },
                BlendMode = { Value = BlendMode.Multiply },
            }
        );
        group.FilterEffect.Value = Observer(observations);
        using var resource = (Drawable.Resource)group.ToResource(CompositionContext.Default);

        RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
            Render(renderer, resource);
        });

        Assert.That(observations, Is.Not.Empty);
        Assert.That(observations.Select(observation => observation.Identity), Is.All.Null);
    }

    // What a callback without the option leaves need not follow from the recording, so a later callback that asks is
    // given no identity; one with the option keeps it.
    [TestCase(false)]
    [TestCase(true)]
    public void A_callback_before_passes_the_identity_on_only_with_the_option(bool beforeReusesWork)
    {
        CustomFilterEffectOptions before = beforeReusesWork
            ? CustomFilterEffectOptions.ReusesWorkForUnchangedInput
            : CustomFilterEffectOptions.None;
        var observations = new List<Observation>();
        var effects = new FilterEffectGroup();
        effects.Children.Add(
            new EffectItemSuffixCallbackFilterEffect(
                (context, _) => context.CustomEffect(0, static (_, _) => { }, static (_, bounds) => bounds, before)
            )
        );
        effects.Children.Add(Observer(observations));
        var shape = new RectShape
        {
            Width = { Value = 20 },
            Height = { Value = 12 },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = effects },
        };
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

        RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
        });

        Assert.That(observations, Has.Count.EqualTo(1));
        Assert.That(observations[0].Identity, beforeReusesWork ? Is.Not.Null : Is.Null);
    }

    // Two callbacks that one effect records run in one segment, the second on what the first left.
    [TestCase(false)]
    [TestCase(true)]
    public void A_callback_before_in_the_same_effect_passes_the_identity_on_only_with_the_option(bool beforeReusesWork)
    {
        CustomFilterEffectOptions before = beforeReusesWork
            ? CustomFilterEffectOptions.ReusesWorkForUnchangedInput
            : CustomFilterEffectOptions.None;
        var observations = new List<Observation>();
        RectShape shape = Rectangle(
            new EffectItemSuffixCallbackFilterEffect(
                (context, _) =>
                {
                    context.CustomEffect(0, static (_, _) => { }, static (_, bounds) => bounds, before);
                    context.CustomEffect(
                        0,
                        Observe(observations),
                        static (_, bounds) => bounds,
                        CustomFilterEffectOptions.ReusesWorkForUnchangedInput
                    );
                }
            )
        );
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

        RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
        });

        Assert.That(observations, Has.Count.EqualTo(1));
        Assert.That(observations[0].Identity, beforeReusesWork ? Is.Not.Null : Is.Null);
    }

    // The callback that does not ask leaves the renderer nothing to stamp, and costs it nothing.
    [Test]
    public void A_callback_without_the_option_is_given_no_identity()
    {
        var observations = new List<Observation>();
        var shape = new RectShape
        {
            Width = { Value = 20 },
            Height = { Value = 12 },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = Observer(observations, CustomFilterEffectOptions.None) },
        };
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

        RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
            Render(renderer, resource);
        });

        Assert.That(observations.Select(observation => observation.Identity), Is.All.Null);
    }

    // What a callback receives after the effect's own earlier work depends on that work's settings, so a change to them
    // changes the identity of its targets, even where their bounds stay the same. A Skia filter runs in a segment of its
    // own, and a callback in the segment it shares with the next.
    [TestCase(false, TestName = "A_change_to_an_earlier_filter_in_the_same_effect_changes_the_identity")]
    [TestCase(true, TestName = "A_change_to_an_earlier_callback_in_the_same_effect_changes_the_identity")]
    public void A_change_to_earlier_work_in_the_same_effect_changes_the_identity(bool fadesInCallback)
    {
        var observations = new List<Observation>();
        var effect = new FadeThenObserveEffect { FadesInCallback = fadesInCallback, Observe = Observe(observations) };
        RectShape shape = Rectangle(effect);
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

        RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = CreateRenderer(cacheEnabled: false);
            Render(renderer, resource);
            Render(renderer, resource);
            effect.Amount.Value = 0.5f;
            Reconcile(resource, shape);
            Render(renderer, resource);
            Render(renderer, resource);
        });

        Assert.That(observations, Has.Count.EqualTo(4), "one target in each of four frames");
        Assert.Multiple(() =>
        {
            Assert.That(observations.Select(observation => observation.Identity), Is.All.Not.Null);
            Assert.That(observations[1].Identity, Is.EqualTo(observations[0].Identity), "an unchanged frame");
            Assert.That(
                observations[2].Pixels,
                Is.Not.EqualTo(observations[1].Pixels),
                "the deeper fade changed nothing"
            );
            Assert.That(observations[2].Identity, Is.Not.EqualTo(observations[1].Identity), "a deeper fade");
            Assert.That(observations[3].Identity, Is.EqualTo(observations[2].Identity), "unchanged after the fade");
        });
    }
}

// Fades its input, with a Skia filter or in a callback, then hands what is left to a callback that keeps work across
// frames.
internal sealed partial class FadeThenObserveEffect : FilterEffect
{
    public FadeThenObserveEffect() => ScanProperties<FadeThenObserveEffect>();

    public IExpressionProperty<float> Amount { get; } = Property.CreateAnimatable(0.8f);

    public bool FadesInCallback { get; set; }

    public Action<int, CustomFilterEffectContext>? Observe { get; set; }

    // Keeps the given share of what each target holds.
    private static void Fade(float amount, CustomFilterEffectContext context)
    {
        for (int i = 0; i < context.Targets.Count; i++)
        {
            using ImmediateCanvas canvas = context.Open(context.Targets[i]);
            using var paint = new SKPaint
            {
                Color = new SKColor(0, 0, 0, (byte)MathF.Round((1 - amount) * 255)),
                BlendMode = SKBlendMode.DstOut,
            };
            canvas.Canvas.DrawPaint(paint);
        }
    }

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            if (RequireOriginal().FadesInCallback)
            {
                context.CustomEffect(
                    Amount,
                    Fade,
                    static (_, bounds) => bounds,
                    CustomFilterEffectOptions.ReusesWorkForUnchangedInput
                );
            }
            else
            {
                context.Opacity(Amount);
            }

            if (RequireOriginal().Observe is { } observe)
            {
                context.CustomEffect(
                    0,
                    observe,
                    static (_, bounds) => bounds,
                    CustomFilterEffectOptions.ReusesWorkForUnchangedInput
                );
            }
        }
    }
}
