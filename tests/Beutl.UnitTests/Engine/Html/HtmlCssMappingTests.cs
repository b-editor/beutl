using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// What of the CSS that reads what is behind an element has an equivalent in Beutl. The browser gives the values as it computes them, so
/// the tests are about names and arguments, and about which style a clip is drawn alone for.
/// </summary>
[TestFixture]
public sealed class HtmlCssMappingTests
{
    [TestCase("normal", BlendMode.SrcOver)]
    [TestCase("multiply", BlendMode.Multiply)]
    [TestCase("screen", BlendMode.Screen)]
    [TestCase("overlay", BlendMode.Overlay)]
    [TestCase("darken", BlendMode.Darken)]
    [TestCase("lighten", BlendMode.Lighten)]
    [TestCase("color-dodge", BlendMode.ColorDodge)]
    [TestCase("color-burn", BlendMode.ColorBurn)]
    [TestCase("hard-light", BlendMode.HardLight)]
    [TestCase("soft-light", BlendMode.SoftLight)]
    [TestCase("difference", BlendMode.Difference)]
    [TestCase("exclusion", BlendMode.Exclusion)]
    [TestCase("hue", BlendMode.Hue)]
    [TestCase("saturation", BlendMode.Saturation)]
    [TestCase("color", BlendMode.Color)]
    [TestCase("luminosity", BlendMode.Luminosity)]
    [TestCase("plus-lighter", BlendMode.Plus)]
    [TestCase("  Multiply ", BlendMode.Multiply)]
    public void A_blend_mode_of_css_is_the_blend_mode_of_beutl_that_has_its_name(string css, BlendMode expected)
    {
        Assert.That(HtmlCssMapping.TryMapBlendMode(css, out BlendMode mode), Is.True);
        Assert.That(mode, Is.EqualTo(expected));
    }

    [TestCase("plus-darker")]
    [TestCase("")]
    [TestCase("multiplyy")]
    [TestCase("initial")]
    public void A_blend_mode_that_beutl_has_no_equivalent_of_is_not_mapped(string css) =>
        Assert.That(HtmlCssMapping.TryMapBlendMode(css, out _), Is.False);

    [Test]
    public void The_functions_of_a_backdrop_filter_are_read_with_their_units()
    {
        Assert.That(
            HtmlCssMapping.TryParseBackdropFilter(
                "blur(8px) brightness(1.2) saturate(180%) grayscale(0.5) hue-rotate(90deg) invert(100%) opacity(0.25)",
                out var functions
            ),
            Is.True
        );

        Assert.That(
            functions,
            Is.EqualTo(
                new[]
                {
                    new HtmlBackdropFunction(HtmlBackdropKind.Blur, 8),
                    new HtmlBackdropFunction(HtmlBackdropKind.Brightness, 1.2),
                    new HtmlBackdropFunction(HtmlBackdropKind.Saturate, 1.8),
                    new HtmlBackdropFunction(HtmlBackdropKind.Grayscale, 0.5),
                    new HtmlBackdropFunction(HtmlBackdropKind.HueRotate, 90),
                    new HtmlBackdropFunction(HtmlBackdropKind.Invert, 1),
                    new HtmlBackdropFunction(HtmlBackdropKind.Opacity, 0.25),
                }
            )
        );
    }

    [TestCase("hue-rotate(0.5turn)", 180d)]
    [TestCase("hue-rotate(200grad)", 180d)]
    [TestCase("hue-rotate(3.14159265rad)", 180d)]
    [TestCase("hue-rotate(45)", 45d)]
    [TestCase("hue-rotate(-90deg)", -90d)]
    [TestCase("hue-rotate()", 0d)]
    public void The_angle_of_a_hue_rotation_is_in_degrees(string css, double degrees)
    {
        Assert.That(HtmlCssMapping.TryParseBackdropFilter(css, out var functions), Is.True);
        Assert.That(functions, Has.Count.EqualTo(1));
        Assert.That(functions[0].Value, Is.EqualTo(degrees).Within(1e-6));
    }

    [TestCase("BLUR(4PX)")]
    [TestCase("blur(4)")]
    [TestCase("  blur( 4px )  ")]
    public void A_function_is_read_whatever_its_case_and_spacing(string css)
    {
        Assert.That(HtmlCssMapping.TryParseBackdropFilter(css, out var functions), Is.True);
        Assert.That(functions, Is.EqualTo(new[] { new HtmlBackdropFunction(HtmlBackdropKind.Blur, 4) }));
    }

    [TestCase("none")]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("sepia(1)")]
    [TestCase("contrast(1.5)")]
    [TestCase("drop-shadow(4px 4px 4px black)")]
    [TestCase("url(#filter)")]
    [TestCase("blur(4px) sepia(0.5)")]
    [TestCase("blur(abc)")]
    [TestCase("blur(-2px)")]
    [TestCase("brightness(-1)")]
    [TestCase("blur(4px")]
    [TestCase("blur 4px")]
    [TestCase("blur(4px),")]
    public void A_backdrop_filter_that_beutl_has_no_effect_for_is_not_read_at_all(string css) =>
        Assert.That(HtmlCssMapping.TryParseBackdropFilter(css, out _), Is.False);

    [Test]
    public void The_effects_do_what_the_functions_do_in_the_same_order()
    {
        Assert.That(
            HtmlCssMapping.TryParseBackdropFilter(
                "blur(6px) brightness(1.5) saturate(0.5) grayscale(0.25) hue-rotate(30deg) invert(0.5) opacity(0.8)",
                out var functions
            ),
            Is.True
        );

        var group = (FilterEffectGroup)HtmlCssMapping.CreateEffect(functions);

        // The functions are between two gammas, which put them on the encoded values that a browser applies them to and bring them back.
        Assert.That(group.Children, Has.Count.EqualTo(9));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((Gamma)group.Children[0]).Amount.Value, Is.EqualTo(220f).Within(1e-3));
            Assert.That(((Blur)group.Children[1]).Sigma.Value, Is.EqualTo(new Size(6, 6)));
            Assert.That(((Brightness)group.Children[2]).Amount.Value, Is.EqualTo(150f).Within(1e-3));
            Assert.That(((Saturate)group.Children[3]).Amount.Value, Is.EqualTo(50f).Within(1e-3));
            // A grayscale has the weights of a saturation, so it is the saturation that is as much less.
            Assert.That(((Saturate)group.Children[4]).Amount.Value, Is.EqualTo(75f).Within(1e-3));
            Assert.That(((HueRotate)group.Children[5]).Angle.Value, Is.EqualTo(30f).Within(1e-3));
            Assert.That(((Invert)group.Children[6]).Amount.Value, Is.EqualTo(50f).Within(1e-3));
            Assert.That(((OpacityEffect)group.Children[7]).Opacity.Value, Is.EqualTo(80f).Within(1e-3));
            Assert.That(((Gamma)group.Children[8]).Amount.Value, Is.EqualTo(100f / 2.2f).Within(1e-3));
        }
    }

    [Test]
    public void A_filter_of_the_alpha_channel_alone_is_not_put_between_gammas()
    {
        Assert.That(HtmlCssMapping.TryParseBackdropFilter("opacity(0.5)", out var functions), Is.True);

        var group = (FilterEffectGroup)HtmlCssMapping.CreateEffect(functions);

        Assert.That(group.Children.Select(static c => c.GetType()), Is.EqualTo(new[] { typeof(OpacityEffect) }));
    }

    [Test]
    public void A_style_that_reads_nothing_needs_nothing() =>
        Assert.That(HtmlCssMapping.Classify(Style()).Kind, Is.EqualTo(HtmlReadKind.None));

    [Test]
    public void A_mix_blend_mode_of_the_clip_is_the_blend_mode_of_beutl()
    {
        HtmlClipReading reading = HtmlCssMapping.Classify(Style(blend: "multiply"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Kind, Is.EqualTo(HtmlReadKind.Mapped));
            Assert.That(reading.Blend, Is.EqualTo(BlendMode.Multiply));
            Assert.That(reading.BlendsPicture, Is.True);
            Assert.That(reading.HasBackdrop, Is.False);
        }
    }

    [Test]
    public void A_backdrop_filter_of_the_clip_is_a_filter_of_the_backdrop_in_the_box_of_the_clip()
    {
        HtmlClipReading reading = HtmlCssMapping.Classify(
            Style(backdrop: "blur(8px)", box: new Rect(10, 20, 100, 60), opacity: 0.5)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Kind, Is.EqualTo(HtmlReadKind.Mapped));
            Assert.That(reading.HasBackdrop, Is.True);
            Assert.That(reading.BlendsPicture, Is.False);
            Assert.That(reading.Backdrop, Is.EqualTo("blur(8px)"));
            Assert.That(reading.BackdropOpacity, Is.EqualTo(0.5f));
            Assert.That(reading.Shape.Box, Is.EqualTo(new Rect(10, 20, 100, 60)));
            Assert.That(reading.Shape.IsRounded, Is.False);
        }
    }

    [Test]
    public void The_corners_of_the_box_are_the_corners_of_the_filtered_area()
    {
        HtmlClipReading reading = HtmlCssMapping.Classify(
            Style(backdrop: "blur(8px)", box: new Rect(0, 0, 100, 60), radii: [4, 4, 8, 8, 12, 12, 0, 0])
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Kind, Is.EqualTo(HtmlReadKind.Mapped));
            Assert.That(reading.Shape.IsRounded, Is.True);
            Assert.That(reading.Shape.Radii, Is.EqualTo(new CornerRadius(4, 8, 12, 0)));
        }
    }

    [Test]
    public void Corners_that_would_meet_are_cut_down_as_the_browser_does()
    {
        // 100 + 100 across a box that is 100 wide: the corners are half of what was asked for, and so are the ones that were not too big.
        HtmlClipReading reading = HtmlCssMapping.Classify(
            Style(backdrop: "blur(8px)", box: new Rect(0, 0, 100, 100), radii: [100, 100, 100, 100, 10, 10, 10, 10])
        );

        Assert.That(reading.Shape.Radii, Is.EqualTo(new CornerRadius(50, 50, 5, 5)));
    }

    [Test]
    public void A_blend_mode_and_a_backdrop_filter_on_one_element_are_both_read()
    {
        HtmlClipReading reading = HtmlCssMapping.Classify(Style(blend: "screen", backdrop: "brightness(1.5)"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Kind, Is.EqualTo(HtmlReadKind.Mapped));
            Assert.That(reading.Blend, Is.EqualTo(BlendMode.Screen));
            Assert.That(reading.HasBackdrop, Is.True);
        }
    }

    [TestCase("plus-darker", "")]
    [TestCase("normal", "sepia(1)")]
    [TestCase("normal", "contrast(1.4)")]
    [TestCase("multiply", "drop-shadow(2px 2px 2px black)")]
    [TestCase("normal", "url(#filter)")]
    [TestCase("normal", "blur(4px) sepia(0.2)")]
    public void A_style_that_maps_to_nothing_of_beutl_is_a_last_resort(string blend, string backdrop)
    {
        HtmlClipReading reading = HtmlCssMapping.Classify(Style(blend: blend, backdrop: backdrop));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Kind, Is.EqualTo(HtmlReadKind.LastResort));
            Assert.That(reading.BlendsPicture, Is.False);
            Assert.That(reading.HasBackdrop, Is.False);
        }
    }

    [Test]
    public void A_backdrop_filter_in_an_area_that_is_not_a_rectangle_is_a_last_resort()
    {
        Assert.That(
            HtmlCssMapping.Classify(Style(backdrop: "blur(8px)", shaped: true)).Kind,
            Is.EqualTo(HtmlReadKind.LastResort),
            "turned or clipped"
        );
        Assert.That(
            HtmlCssMapping.Classify(Style(backdrop: "blur(8px)", radii: [20, 10, 0, 0, 0, 0, 0, 0])).Kind,
            Is.EqualTo(HtmlReadKind.LastResort),
            "elliptical corner"
        );
        Assert.That(
            HtmlCssMapping.Classify(Style(backdrop: "blur(8px)", box: new Rect(0, 0, 0, 40))).Kind,
            Is.EqualTo(HtmlReadKind.LastResort),
            "no box"
        );
    }

    [Test]
    public void A_shape_that_is_turned_matters_only_for_a_backdrop_filter() =>
        Assert.That(
            HtmlCssMapping.Classify(Style(blend: "multiply", shaped: true)).Kind,
            Is.EqualTo(HtmlReadKind.Mapped)
        );

    [Test]
    public void What_is_in_the_clip_blends_inside_it_where_its_element_is_a_stacking_context()
    {
        Assert.That(
            HtmlCssMapping.Classify(Style(descendantBlend: true, stackingContext: true)).Kind,
            Is.EqualTo(HtmlReadKind.None)
        );
        Assert.That(
            HtmlCssMapping.Classify(Style(descendantBlend: true, stackingContext: false)).Kind,
            Is.EqualTo(HtmlReadKind.LastResort)
        );
    }

    [Test]
    public void What_is_in_the_clip_filters_the_backdrop_inside_it_where_its_element_is_a_backdrop_root()
    {
        Assert.That(
            HtmlCssMapping.Classify(Style(descendantBackdrop: true, backdropRoot: true)).Kind,
            Is.EqualTo(HtmlReadKind.None)
        );
        Assert.That(
            HtmlCssMapping.Classify(Style(descendantBackdrop: true, backdropRoot: false)).Kind,
            Is.EqualTo(HtmlReadKind.LastResort)
        );
    }

    [Test]
    public void What_gets_out_of_the_clip_makes_the_clip_a_last_resort_even_where_its_element_is_mapped()
    {
        HtmlClipReading reading = HtmlCssMapping.Classify(
            Style(blend: "multiply", descendantBackdrop: true, backdropRoot: false)
        );

        Assert.That(reading.Kind, Is.EqualTo(HtmlReadKind.LastResort));
    }

    private static HtmlClipStyle Style(
        string blend = "normal",
        string backdrop = "",
        double opacity = 1,
        Rect? box = null,
        double[]? radii = null,
        bool stackingContext = false,
        bool backdropRoot = false,
        bool shaped = false,
        bool descendantBlend = false,
        bool descendantBackdrop = false
    ) =>
        new(
            blend,
            backdrop,
            opacity,
            box ?? new Rect(0, 0, 40, 30),
            radii ?? [0, 0, 0, 0, 0, 0, 0, 0],
            stackingContext,
            backdropRoot,
            shaped,
            descendantBlend,
            descendantBackdrop
        );
}
