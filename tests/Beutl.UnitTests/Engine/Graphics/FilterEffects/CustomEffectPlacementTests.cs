using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// An effect that goes through CustomEffect and moves nothing leaves a drawable that starts at a fraction of a pixel
// as it was drawn without the effect. Text usually starts at one, and the effect used to move it onto whole pixels
// and cut its last partly covered column and row, so it roughened edges and made slow motion jump (#4197, #4321).
[TestFixture]
public sealed class CustomEffectPlacementTests
{
    private const int Size = 32;

    // A curve that touches the edge of the buffer an effect draws its input into comes out a few hundredths off the
    // same curve drawn on the frame: at 2x, where the shape starts on a whole pixel, five pixels differ by up to 0.043,
    // and an identity ColorShift, which runs no custom effect, differs the same way. Moving the shape onto whole pixels
    // or cutting its partly covered column, as the effect used to, changes its edge by far more.
    private const float Tolerance = 0.06f;

    // Centred in the frame, a 15.4 x 11.7 shape starts at (8.3, 10.15). The offsets move it to 8.5, half a pixel,
    // and to 9, a whole one. With their defaults the effects change nothing on a white shape: BlendEffect blends white
    // in, InnerShadow is white, FlatShadow has no length, and StrokeEffect's pen has no brush, though its output grows
    // by the pen's reach.
    [Test]
    public void An_effect_that_changes_nothing_leaves_a_shape_at_a_fraction_of_a_pixel_as_it_was(
        [Values(
            typeof(LayerEffect), typeof(Clipping), typeof(BlendEffect), typeof(InnerShadow), typeof(FlatShadow),
            typeof(StrokeEffect))] Type effectType,
        [Values(1, 2)] int renderScale,
        [Values(0f, 0.2f, 0.7f)] float offset)
    {
        using Bitmap plain = Render(null, renderScale, offset);
        using Bitmap withEffect = Render((FilterEffect)Activator.CreateInstance(effectType)!, renderScale, offset);

        AssertSamePixels(plain, withEffect);
    }

    // A blur ahead of the effect is drawn on the device grid too, where the effect then finds it.
    [TestCase(typeof(LayerEffect))]
    [TestCase(typeof(Clipping))]
    [TestCase(typeof(BlendEffect))]
    [TestCase(typeof(InnerShadow))]
    [TestCase(typeof(FlatShadow))]
    [TestCase(typeof(StrokeEffect))]
    public void An_effect_that_changes_nothing_after_a_blur_leaves_the_blur_as_it_was(Type effectType)
    {
        using Bitmap blurred = Render(Blurred(null), 1, 0f);
        using Bitmap withEffect = Render(Blurred((FilterEffect)Activator.CreateInstance(effectType)!), 1, 0f);

        AssertSamePixels(blurred, withEffect);
    }

    // The effect works on the content laid on whole pixels and leaves the content's own bounds to what follows, so a
    // transform after it scales about the same centre as it does without the effect. StrokeEffect is left out: its
    // bounds grow by the pen's reach even where the pen draws nothing, so what follows it finds other bounds.
    [Test]
    public void A_transform_after_an_effect_that_changes_nothing_scales_about_the_same_centre(
        [Values(
            typeof(LayerEffect), typeof(Clipping), typeof(BlendEffect), typeof(InnerShadow), typeof(FlatShadow))]
        Type effectType,
        [Values(1, 2)] int renderScale,
        [Values(0f, 0.2f, 0.7f)] float offset)
    {
        using Bitmap scaled = Render(ThenScaled(null), renderScale, offset);
        using Bitmap withEffect = Render(
            ThenScaled((FilterEffect)Activator.CreateInstance(effectType)!), renderScale, offset);

        AssertSamePixels(scaled, withEffect);
    }

    // BlendEffect lays its brush over the content rather than over the whole pixels the content touches, so a gradient
    // blended into a white shape lies where the same gradient lies when it fills the shape.
    [Test]
    public void A_gradient_blended_into_a_shape_lies_where_it_lies_filling_the_shape(
        [Values(1, 2)] int renderScale,
        [Values(0f, 0.2f, 0.7f)] float offset)
    {
        using Bitmap filled = Render(null, renderScale, offset, Gradient());
        using Bitmap blended = Render(new BlendEffect { Brush = { Value = Gradient() } }, renderScale, offset);

        AssertSamePixels(filled, blended);
    }

    // So does noise, which the brush lays out from the origin of what it fills rather than from the position of the
    // bounds it is given.
    [Test]
    public void A_noise_blended_into_a_shape_lies_where_it_lies_filling_the_shape(
        [Values(1, 2)] int renderScale,
        [Values(0f, 0.2f, 0.7f)] float offset)
    {
        using Bitmap filled = Render(null, renderScale, offset, Noise());
        using Bitmap blended = Render(new BlendEffect { Brush = { Value = Noise() } }, renderScale, offset);

        AssertSamePixels(filled, blended);
    }

    // Blended with a mode that also paints where the content is not, such as SrcOver, a brush covers the content's own
    // rectangle, whose edges move with the content, rather than the whole pixels the content touches: it is the same
    // as a rectangle of the brush drawn over the shape. The shape is 12 px tall, so its rectangle lies on whole pixels
    // vertically: Skia covers a rectangle's corner pixel by the smaller of its two edges' coverage, and a shape's by
    // their product.
    [Test]
    public void A_brush_painted_over_a_shape_covers_the_shape_s_rectangle(
        [Values(1, 2)] int renderScale,
        [Values(0f, 0.2f, 0.7f)] float offset)
    {
        using Bitmap rectangle = RenderFrame(
            renderScale,
            CreateShape(null, offset, Brushes.White, rectangle: false, height: 12),
            CreateShape(null, offset, new SolidColorBrush(Colors.Red), rectangle: true, height: 12));
        using Bitmap painted = RenderFrame(
            renderScale,
            CreateShape(
                new BlendEffect
                {
                    Brush = { Value = new SolidColorBrush(Colors.Red) },
                    BlendMode = { Value = BlendMode.SrcOver },
                },
                offset,
                Brushes.White,
                rectangle: false,
                height: 12));

        AssertSamePixels(rectangle, painted);
    }

    // FlatShadow grows its output by whole pixels on the side the shadow falls, however far the shadow reaches, so a
    // shadow of no colour leaves the shape as it was.
    [Test]
    public void A_shadow_of_no_colour_leaves_a_shape_as_it_was(
        [Values(180f, 225f)] float angle,
        [Values(1, 2)] int renderScale,
        [Values(0f, 0.2f, 0.7f)] float offset)
    {
        using Bitmap plain = Render(null, renderScale, offset);
        using Bitmap shadowed = Render(
            new FlatShadow
            {
                Angle = { Value = angle },
                Length = { Value = 5.5f },
                Brush = { Value = new SolidColorBrush(Colors.Transparent) },
            },
            renderScale,
            offset);

        AssertSamePixels(plain, shadowed);
    }

    // An effect that grows its output lays it out in whole pixels around the content laid on them, and goes on with the
    // bounds it gives the content: a shadow 5.5 px to the left, and the default pen's reach of 1.5 px all round.
    [TestCase(typeof(FlatShadow))]
    [TestCase(typeof(StrokeEffect))]
    public void An_effect_that_grows_its_output_goes_on_with_the_bounds_it_gives_the_content(Type effectType)
    {
        AssertBoundsAfter(new Rect(8.3f, 10.15f, 15.4f, 11.7f), Growing(effectType));
    }

    // Content on whole pixels comes out of BlendEffect with bounds that are already its own. It still goes on known by
    // its raster, so the effect that grows after it lays it out again and gives the content the bounds it declares.
    [TestCase(typeof(FlatShadow))]
    [TestCase(typeof(StrokeEffect))]
    public void An_effect_that_grows_after_one_that_leaves_content_on_whole_pixels_goes_on_with_its_bounds(
        Type effectType)
    {
        var group = new FilterEffectGroup();
        group.Children.Add(new BlendEffect());
        group.Children.Add(Growing(effectType));

        AssertBoundsAfter(new Rect(8, 10, 15, 11), group);
    }

    private static FilterEffect Growing(Type effectType)
        => effectType == typeof(FlatShadow)
            ? new FlatShadow { Angle = { Value = 180 }, Length = { Value = 5.5f } }
            : new StrokeEffect();

    // Behind an effect that declares no bounds, a warp that changes nothing learns its input's bounds only while a
    // preview frame renders, through a callback that draws nothing but hands its handles those bounds.
    [Test]
    public void A_capture_for_editing_handles_leaves_the_preview_as_it_was(
        [Values(typeof(CornerPin), typeof(MeshWarp), typeof(Puppet))] Type effectType,
        [Values(1, 2)] int renderScale,
        [Values(0.2f, 0.7f)] float offset,
        [Values] bool shadowed)
    {
        using Bitmap plain = Render(AfterUnboundedEffect(null, shadowed), renderScale, offset);
        FilterEffect effect = Still(effectType);
        using Bitmap withEffect = Render(AfterUnboundedEffect(effect, shadowed), renderScale, offset);

        AssertSamePixels(plain, withEffect);
        // Handles are in the drawable's own coordinates, where the content is 15.4 x 11.7 from the origin. The shadow
        // reaches 3 px past its right edge and 2 px past its bottom, and is still a pending Skia filter at the capture.
        Point[] handles = ((IEditingHandleProvider)effect).GetEditingHandles(new(MediaTime.Zero))
            .Select(handle => handle.Position).ToArray();
        var content = new Size(shadowed ? 18.4f : 15.4f, shadowed ? 13.7f : 11.7f);
        Point expected = effect is Puppet
            ? new Point(content.Width / 2, content.Height / 2)
            : new Point(content.Width, content.Height);
        Assert.Multiple(() =>
        {
            Assert.That(handles.Max(point => point.X), Is.EqualTo(expected.X).Within(0.01f));
            Assert.That(handles.Max(point => point.Y), Is.EqualTo(expected.Y).Within(0.01f));
            Assert.That(handles.Min(point => point.X), Is.EqualTo(effect is Puppet ? expected.X : 0).Within(0.01f));
        });
    }

    [Test]
    public void A_pin_picked_behind_an_effect_without_bounds_is_placed_on_the_content()
    {
        var puppet = (Puppet)Still(typeof(Puppet));
        const float offset = 0.7f;
        Puppet.PinPlacement? placement = RenderThread.Dispatcher.Invoke(() =>
            puppet.CapturePinPlacement(() => Render(AfterUnboundedEffect(puppet), 1, offset).Dispose()));

        PuppetPin? pin = placement?.CreatePin(new Point(15.4f * 0.25f, 5.85f));

        Assert.That(pin, Is.Not.Null);
        using var resource = (PuppetPin.Resource)pin!.ToResource(CompositionContext.Default);
        Point position = resource.Position;
        Assert.Multiple(() =>
        {
            Assert.That(position.X, Is.EqualTo(0.25f).Within(0.001f));
            Assert.That(position.Y, Is.EqualTo(0.5f).Within(0.001f));
        });
    }

    // A placement-keeping callback can be given whole-pixel bounds, with the content's own on the side.
    [Test]
    public void Editing_bounds_follow_the_content_of_a_target_laid_on_whole_pixels()
    {
        var content = new Rect(0.2f, 0, 15.4f, 11.7f);
        using RenderTarget backing = CpuRenderTargets.Create(16, 12);
        using var targets = new EffectTargets
        {
            new EffectTarget(backing, new Rect(0, 0, 16, 12)) { ContentBounds = content },
        };

        Assert.That(targets.CalculateContentBounds(), Is.EqualTo(content));
    }

    // A whole-number Left or Top clips on that pixel, and AutoClip keeps the content's last column and row.
    [Test]
    public void Clipping_keeps_the_columns_and_rows_it_leaves()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                ApplyClipping(new Clipping { Left = { Value = 10 } }, 120, 8).Bounds,
                Is.EqualTo(new Rect(10, 0, 110, 8)),
                "Left = 10 must start at column 10");
            Assert.That(
                ApplyClipping(new Clipping { AutoClip = { Value = true } }, 100, 100).Bounds,
                Is.EqualTo(new Rect(0, 0, 100, 100)),
                "AutoClip must keep all of a filled target");
            Assert.That(
                ApplyClipping(new Clipping { AutoClip = { Value = true } }, 120, 120, margin: 10).Bounds,
                Is.EqualTo(new Rect(10, 10, 100, 100)),
                "AutoClip must keep content 10 px inside the target");
        });
    }

    // The margins are in device pixels, and most are a fraction of a pixel at scale 1. At 1.1 and 1.7 these come back from
    // logical units just under the whole number that they are.
    [Test]
    public void Clipping_keeps_every_pixel_of_the_content_at_any_scale(
        [Values] bool autoClip,
        [Values] bool autoCenter)
    {
        (float Scale, int Margin)[] cases = [(0.5f, 11), (1, 10), (1.1f, 45), (1.37f, 21), (1.5f, 10), (1.7f, 8), (2, 21), (3, 10)];
        Assert.Multiple(() =>
        {
            foreach ((float scale, int margin) in cases)
            {
                float side = autoClip ? 0 : margin / scale;
                var clipping = new Clipping
                {
                    Left = { Value = side },
                    Top = { Value = side },
                    Right = { Value = side },
                    Bottom = { Value = side },
                    AutoClip = { Value = autoClip },
                    AutoCenter = { Value = autoCenter },
                };
                (Rect bounds, int kept) = ApplyClipping(clipping, 120, 120, margin, scale);

                int content = 120 - (2 * margin);
                string context = $"{margin} px at {scale}x";
                Assert.That(kept, Is.EqualTo(content * content), context);
                Assert.That(bounds.X, Is.EqualTo(margin / scale).Within(1e-4f), context);
                Assert.That(bounds.Y, Is.EqualTo(margin / scale).Within(1e-4f), context);
            }
        });
    }

    // Runs the clipping on a white target, leaving an empty margin on each side. The size and the margin are in device
    // pixels. Returns the bounds it kept, and how many of the white pixels.
    private static (Rect Bounds, int WhitePixels) ApplyClipping(
        Clipping clipping, int width, int height, int margin = 0, float scale = 1)
    {
        using RenderTarget backing = CpuRenderTargets.Create(width, height);
        SKCanvas canvas = backing.Value.Canvas;
        canvas.Clear(SKColors.Transparent);
        using (var paint = new SKPaint { Color = SKColors.White })
            canvas.DrawRect(new SKRect(margin, margin, width - margin, height - margin), paint);
        canvas.Flush();

        using var targets = new EffectTargets
        {
            new EffectTarget(
                backing,
                new Rect(0, 0, width / scale, height / scale),
                EffectiveScale.At(scale),
                new PixelRect(0, 0, width, height)),
        };
        using FilterEffect.Resource resource = clipping.ToResource(CompositionContext.Default);
        FilterEffectTestHarness.ApplyToTargets(resource, targets, scale);

        EffectTarget kept = targets.Single();
        using Bitmap alpha = kept.RenderTarget!.SnapshotAlpha();
        int white = 0;
        for (int y = 0; y < alpha.Height; y++)
        {
            foreach (byte value in alpha.GetRow(y)[..alpha.Width])
                white += value == byte.MaxValue ? 1 : 0;
        }

        return (kept.Bounds, white);
    }

    // Runs the effect on content drawn at the given bounds and checks the bounds it goes on with are the ones the
    // effect declares for them.
    private static void AssertBoundsAfter(Rect content, FilterEffect effect)
    {
        PixelRect device = PixelRect.FromRect(content, 1);
        using RenderTarget backing = CpuRenderTargets.Create(device.Width, device.Height);
        using var targets = new EffectTargets { new EffectTarget(backing, content, EffectiveScale.At(1), device) };
        using FilterEffect.Resource resource = effect.ToResource(CompositionContext.Default);
        using var context = new FilterEffectContext(content);
        context.ApplyTransactional(resource);
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(
            targets,
            builder,
            RenderIntent.Preview,
            RenderRequestPurpose.Auxiliary,
            drawableBrushMaterializer: null,
            outputScale: 1,
            workingScale: 1,
            maxWorkingScale: 1);

        executor.Apply(context);

        Assert.That(targets.Single().Bounds, Is.EqualTo(context.Bounds));
    }

    // Merged as LayerEffect merges them, two targets laid on whole pixels a tenth of a pixel off the grid make a union
    // whose right edge, its left edge plus its width, rounds to just inside the right edge of the target on the right.
    // The union still holds that target, and goes back to the content of both.
    [Test]
    public void A_merge_whose_edge_rounds_inside_a_target_goes_back_to_the_content_of_every_target()
    {
        var left = new Rect(-20.1f, 0, 6, 5);
        var right = new Rect(-0.1f, 0, 6, 5);
        Rect merged = left.Union(right);
        Assert.That(merged.Right, Is.LessThan(right.Right), "The union's right edge rounds inside.");
        var leftContent = new Rect(-19.8f, 0.2f, 5.1f, 4.6f);
        var rightContent = new Rect(0.15f, 0.3f, 5.55f, 4.4f);
        var placement = new FilterEffectExecutor.AlignedPlacement([new(leftContent, left), new(rightContent, right)]);

        Assert.That(placement.Restore(merged), Is.EqualTo(leftContent.Union(rightContent)));
    }

    // Grown by two pixels on the left, as a Clipping with a left of -2 grows it, a target's right edge, its new left edge
    // plus its new width, rounds to just inside the right edge it had. The edge it left in place goes back to the
    // content's, and the one it moved keeps the move.
    [Test]
    public void An_edge_that_rounds_inside_the_one_it_lies_on_goes_back_to_the_content()
    {
        var aligned = new Rect(-3.05f, 0, 4, 5);
        var grown = new Rect(aligned.X - 2, aligned.Y, aligned.Width + 2, aligned.Height);
        Assert.That(grown.Right, Is.LessThan(aligned.Right), "The right edge rounds inside.");
        var content = new Rect(-2.8f, 0.25f, 3.45f, 4.5f);
        var placement = new FilterEffectExecutor.AlignedPlacement([new(content, aligned)]);

        Rect restored = placement.Restore(grown);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Left, Is.EqualTo(content.Left - 2).Within(1e-5f));
            Assert.That(restored.Right, Is.EqualTo(content.Right).Within(1e-5f));
            Assert.That(restored.Top, Is.EqualTo(content.Top).Within(1e-5f));
            Assert.That(restored.Bottom, Is.EqualTo(content.Bottom).Within(1e-5f));
        });
    }

    // A group's drawables reach the effect as separate targets. Each goes on with its own bounds, so a transform after
    // the effect scales each about the same centre as without it.
    [Test]
    public void A_transform_after_a_clipping_on_a_group_scales_each_drawable_about_the_same_centre()
    {
        using Bitmap scaled = RenderGroup(ThenScaled(null));
        using Bitmap withEffect = RenderGroup(ThenScaled(new Clipping()));

        AssertSamePixels(scaled, withEffect);
    }

    // Two ellipses apart from each other, whose bounds start and end at fractions of a pixel.
    private static Bitmap RenderGroup(FilterEffect effect)
    {
        var group = new DrawableGroup();
        foreach (float x in new[] { -7.3f, 7.7f })
        {
            var shape = new EllipseShape();
            shape.Width.Value = 9.4f;
            shape.Height.Value = 7.7f;
            shape.Fill.Value = Brushes.White;
            shape.Transform.Value = new TranslateTransform(x, 0.15f);
            group.Children.Add(shape);
        }

        group.FilterEffect.Value = effect;
        return RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(48, 48);
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(48, 48), group));
            return renderer.Snapshot();
        });
    }

    // Red to blue across the middle tenth of the shape, steep enough that moving it a fraction of a pixel against the
    // shape shows.
    private static LinearGradientBrush Gradient()
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = { Value = new RelativePoint(0, 0.5f, RelativeUnit.Relative) },
            EndPoint = { Value = new RelativePoint(1, 0.5f, RelativeUnit.Relative) },
        };
        gradient.GradientStops.Add(new GradientStop(Colors.Red, 0.45f));
        gradient.GradientStops.Add(new GradientStop(Colors.Blue, 0.55f));
        return gradient;
    }

    // Turbulence at 0.2 cycles a pixel with a second octave at 0.4, fine enough that moving it a fraction of a pixel
    // against the shape shows. Past the 0.5 cycles a pixel the grid holds, noise aliases, and two ways of reaching the
    // same point then sample it apart.
    private static PerlinNoiseBrush Noise() => new()
    {
        BaseFrequencyX = { Value = 20 },
        BaseFrequencyY = { Value = 20 },
        Octaves = { Value = 2 },
    };

    private static FilterEffectGroup ThenScaled(FilterEffect? head)
    {
        var group = new FilterEffectGroup();
        if (head != null)
            group.Children.Add(head);
        group.Children.Add(new TransformEffect { Transform = { Value = new ScaleTransform(150, 150) } });
        return group;
    }

    private static FilterEffectGroup Blurred(FilterEffect? tail)
    {
        var group = new FilterEffectGroup();
        group.Children.Add(new Blur { Sigma = { Value = new Size(1.5f, 1.5f) } });
        if (tail != null)
            group.Children.Add(tail);
        return group;
    }

    private static FilterEffect Still(Type effectType)
    {
        var effect = (FilterEffect)Activator.CreateInstance(effectType)!;
        if (effect is Puppet puppet)
        {
            var centre = new Point(0.5f, 0.5f);
            puppet.Pins.Add(new PuppetPin { RestPosition = { Value = centre }, Position = { Value = centre } });
        }

        return effect;
    }

    private static FilterEffectGroup AfterUnboundedEffect(FilterEffect? tail, bool shadowed = false)
    {
        var group = new FilterEffectGroup();
        group.Children.Add(new EffectItemSuffixCallbackFilterEffect(
            static (context, _) => context.CustomEffectKeepingPlacement(0, static (_, _) => { })));
        if (shadowed)
            group.Children.Add(new EffectItemSuffixCallbackFilterEffect(static (context, _) => context.AppendSkiaFilter(
                0,
                static (_, input, _) => SKImageFilter.CreateDropShadow(3, 2, 0, 0, SKColors.Red, input),
                static (_, bounds) => bounds.Union(bounds.Translate(new Point(3, 2))))));
        if (tail != null)
            group.Children.Add(tail);
        return group;
    }

    private static void AssertSamePixels(Bitmap expected, Bitmap actual)
    {
        int changed = 0;
        float largest = 0f;
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                Rgba e = ImageMetrics.ReadPixel(expected, x, y);
                Rgba a = ImageMetrics.ReadPixel(actual, x, y);
                float difference = Math.Max(
                    Math.Max(Math.Abs(e.Red - a.Red), Math.Abs(e.Green - a.Green)),
                    Math.Max(Math.Abs(e.Blue - a.Blue), Math.Abs(e.Alpha - a.Alpha)));
                if (difference > 0f)
                    changed++;
                largest = Math.Max(largest, difference);
            }
        }

        Assert.That(largest, Is.LessThanOrEqualTo(Tolerance), $"{changed} pixels changed, by up to {largest:0.000}.");
    }

    private static Bitmap Render(FilterEffect? effect, int renderScale, float offset, Brush? fill = null)
        => RenderFrame(renderScale, CreateShape(effect, offset, fill ?? Brushes.White, rectangle: false));

    private static Shape CreateShape(
        FilterEffect? effect, float offset, Brush fill, bool rectangle, float height = 11.7f)
    {
        Shape shape;
        if (rectangle)
        {
            var rect = new RectShape();
            rect.Width.Value = 15.4f;
            rect.Height.Value = height;
            shape = rect;
        }
        else
        {
            var ellipse = new EllipseShape();
            ellipse.Width.Value = 15.4f;
            ellipse.Height.Value = height;
            shape = ellipse;
        }

        shape.Fill.Value = fill;
        shape.FilterEffect.Value = effect;
        shape.Transform.Value = new TranslateTransform(offset, 0);
        return shape;
    }

    private static Bitmap RenderFrame(int renderScale, params Drawable[] drawables)
    {
        return RenderThread.Dispatcher.Invoke(() =>
        {
            int pixels = Size * renderScale;
            using var renderer = new Renderer(
                Size,
                Size,
                RenderIntent.Preview,
                renderScale: renderScale,
                maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(pixels, pixels));
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(Size, Size), drawables));
            return renderer.Snapshot();
        });
    }
}
