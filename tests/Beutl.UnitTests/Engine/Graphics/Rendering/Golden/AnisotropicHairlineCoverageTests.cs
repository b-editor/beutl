using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

[NonParallelizable]
[TestFixture]
public class AnisotropicHairlineCoverageTests
{
    /// <summary>Skia publishes coverage in 1/255 steps, which accumulates over a whole bar.</summary>
    private const double InkTolerance = 0.06;

    [Test]
    public void AnEffectOverAHairline_KeepsTheInkItHasWithoutTheEffect(
        [Values("blur", "shadow-only", "dilate", "blur over shadow-only")] string scenario,
        [Values(0.25f, 0.333f, 0.5f, 1f, 2f)] float outputScale
    )
    {
        FilterEffect effect = scenario switch
        {
            "blur" => Blur(),
            "shadow-only" => WhiteShadowOnly(),
            "dilate" => Dilate(),
            "blur over shadow-only" => Group(Blur(), WhiteShadowOnly()),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        AssertEffectPreservesHairlineInk(effect, outputScale, scenario);
    }

    [TestCase(0.25f)]
    [TestCase(0.5f)]
    [TestCase(1f)]
    public void AnAnisotropicallyScaledHairline_KeepsItsInkUnderABlur(float outputScale)
    {
        AssertEffectPreservesHairlineInk(Blur(), outputScale, "anisotropic blur", scaleY: 2000f);
    }

    private static void AssertEffectPreservesHairlineInk(
        FilterEffect effect,
        float outputScale,
        string scenario,
        float scaleY = 100f
    )
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            double unfiltered = MeasureInk(null, scaleY, outputScale);
            double filtered = MeasureInk(effect, scaleY, outputScale);

            Assert.That(
                unfiltered,
                Is.GreaterThan(0),
                "the unfiltered hairline has to render, or the comparison proves nothing."
            );
            Assert.That(
                filtered / unfiltered,
                Is.EqualTo(1d).Within(InkTolerance),
                $"{scenario} at output scale {outputScale} painted {filtered:F4} of ink where the same "
                    + $"content without the effect paints {unfiltered:F4}; an effect that conserves ink "
                    + "must not gain or lose it to the transform the drawable is composited through."
            );
        });
    }

    private static FilterEffect Group(params FilterEffect[] children)
    {
        var group = new FilterEffectGroup();
        foreach (FilterEffect child in children)
            group.Children.Add(child);
        return group;
    }

    private static FilterEffect Blur()
    {
        var blur = new Blur();
        blur.Sigma.Value = new Size(1, 1);
        return blur;
    }

    private static FilterEffect Dilate()
    {
        var dilate = new Dilate();
        dilate.RadiusX.Value = 1f;
        dilate.RadiusY.Value = 1f;
        return dilate;
    }

    private static FilterEffect WhiteShadowOnly()
    {
        var shadow = new DropShadow();
        shadow.ShadowOnly.Value = true;
        shadow.Sigma.Value = new Size(1, 1);
        shadow.Color.Value = Colors.White;
        return shadow;
    }

    /// <summary>
    /// Renders a 6 x 100 bar squeezed to 0.6 logical units wide — below one device pixel at every
    /// output scale sampled here — and sums the alpha it leaves on the frame.
    /// </summary>
    private static double MeasureInk(FilterEffect? effect, float scaleY, float outputScale)
    {
        var rectangle = new RectShape();
        rectangle.Width.Value = 6f;
        // Keep the bar 100 logical units tall whatever the y stretch, so it never leaves the frame.
        rectangle.Height.Value = 10000f / scaleY;
        rectangle.Fill.Value = new SolidColorBrush(Colors.White);
        rectangle.AlignmentX.Value = AlignmentX.Left;
        rectangle.AlignmentY.Value = AlignmentY.Top;
        rectangle.TransformOrigin.Value = RelativePoint.TopLeft;
        if (effect is not null)
            rectangle.FilterEffect.Value = effect;

        var group = new TransformGroup();
        var translate = new TranslateTransform();
        translate.X.Value = 128;
        translate.Y.Value = 42;
        // A TransformGroup applies its last child first, so the squeeze runs in the shape's own space.
        group.Children.Add(translate);
        var scale = new ScaleTransform();
        scale.ScaleX.Value = 10f;
        scale.ScaleY.Value = scaleY;
        group.Children.Add(scale);
        rectangle.Transform.Value = group;

        var scene = new Scene(640, 360, "hairline") { Uri = new Uri("file:///hairline/scene") };
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 0 },
            IsEnabled = { Value = true },
            Uri = new Uri("file:///hairline/element"),
        };
        element.AddObject(rectangle);
        scene.Children.Add(element);

        using var renderer = new SceneRenderer(
            scene,
            TestFonts.RenderServices,
            RenderIntent.Preview,
            outputScale,
            false,
            outputScale * 2f
        )
        {
            CacheOptions = RenderCacheOptions.Disabled,
        };
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.Zero));
        using Bitmap bitmap = renderer.Snapshot();

        double ink = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            ReadOnlySpan<ushort> row = bitmap.GetRow<ushort>(y)[..(bitmap.Width * 4)];
            for (int x = 3; x < row.Length; x += 4)
                ink += (float)BitConverter.UInt16BitsToHalf(row[x]);
        }

        return ink;
    }
}
