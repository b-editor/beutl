using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Animators;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media;

// The axes of a variable font and its OpenType features, with Assets/Font/BeutlTestAxes.ttf ("Beutl Test Axes"), whose
// advances BeutlTestAxes.py beside it lists. At 100 px per em a unit is 0.1 px.
[TestFixture]
public class FontAxesAndFeaturesTests
{
    private const string Kana = "\u3042";
    // HarfBuzz rounds an advance to 1/512 em.
    private const float Rounding = 100f / 512f;
    private static readonly FontFamily s_axes = new("Beutl Test Axes");
    private static readonly FontFamily s_roboto = new("Roboto");

    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    [TestCase(50f, 22f)]
    [TestCase(75f, 27f)]
    [TestCase(100f, 32f)]
    [TestCase(200f, 52f)]
    [TestCase(1000f, 52f)]
    public void AnAxisMovesTheAdvance_AndStopsAtItsEnds(float width, float advance)
    {
        using FormattedText text = Text("I", axes: [new("wdth", width)]);

        Assert.That(text.Bounds.Width, Is.EqualTo(advance).Within(Rounding));
    }

    [Test]
    public void AnAxisGoesTogetherWithTheWeight()
    {
        using FormattedText text = Text("I", axes: [new("wdth", 200)], weight: FontWeight.Bold);

        Assert.Multiple(() =>
        {
            Assert.That(text.Bounds.Width, Is.EqualTo(48.8f + 20f).Within(Rounding));
            Assert.That(text.ActualBounds.Width, Is.EqualTo(28.8f).Within(0.5f), "The stem has the weight.");
        });
    }

    [Test]
    public void AnAxisTheFontLacks_ChangesNothing()
    {
        var typeface = new Typeface(s_axes);
        var roboto = new Typeface(s_roboto);
        var axes = new FontAxisValues([new("slnt", -10), new("XXXX", 5)]);

        Assert.Multiple(() =>
        {
            Assert.That(TestFonts.Manager.ResolveSkia(typeface, axes), Is.SameAs(TestFonts.Manager.ResolveSkia(typeface)));
            Assert.That(TestFonts.Manager.ResolveSkia(roboto, axes), Is.SameAs(TestFonts.Manager.ResolveSkia(roboto)));
        });
    }

    [Test]
    public void InstancesAreReused_AndTheirNumberIsLimited()
    {
        using SKTypeface source = OpenFont("BeutlTestAxes.ttf");
        var instances = new FontInstances(source);
        SKTypeface first = instances.Get(FontWeight.Regular, new FontAxisValues([new("wdth", 150)]));

        Assert.That(instances.Get(FontWeight.Regular, new FontAxisValues([new("wdth", 150)])), Is.SameAs(first));

        for (int i = 0; i < FontInstances.MaxInstances * 2; i++)
            instances.Get(FontWeight.Regular, new FontAxisValues([new("wdth", 50 + i * 0.1f)]));
        Assert.Multiple(() =>
        {
            Assert.That(instances.Count, Is.EqualTo(FontInstances.MaxInstances));
            Assert.That(FontInstances.SourceOf(first), Is.SameAs(source));
        });
    }

    [Test]
    public void TheInstancesOfAFontShareItsFace()
    {
        SKTypeface regular = TestFonts.Manager.ResolveSkia(new Typeface(s_axes));
        SKTypeface wide = TestFonts.Manager.ResolveSkia(new Typeface(s_axes), new FontAxisValues([new("wdth", 180)]));
        using var first = new TextShaper(regular);
        using var second = new TextShaper(wide);

        Assert.Multiple(() =>
        {
            Assert.That(wide, Is.Not.SameAs(regular));
            Assert.That(second.Face, Is.SameAs(first.Face));
        });
    }

    [Test]
    public void TabularFigures_KeepACounterInPlace()
    {
        using FormattedText narrow = Text("11");
        using FormattedText tabular = Text("11", features: [new("tnum", 1)]);
        using FormattedText zeros = Text("00", features: [new("tnum", 1)]);

        Assert.Multiple(() =>
        {
            Assert.That(narrow.Bounds.Width, Is.EqualTo(60).Within(2 * Rounding));
            Assert.That(tabular.Bounds.Width, Is.EqualTo(120).Within(2 * Rounding));
            Assert.That(tabular.Bounds.Width, Is.EqualTo(zeros.Bounds.Width));
            Assert.That(tabular, Is.Not.EqualTo(narrow));
        });
    }

    [Test]
    public void ALigatureCanBeTurnedOff()
    {
        using FormattedText joined = Text("fi");
        using FormattedText apart = Text("fi", features: [new("liga", 0)]);

        Assert.Multiple(() =>
        {
            Assert.That(joined.ToGeometries().Length, Is.EqualTo(1));
            Assert.That(apart.ToGeometries().Length, Is.EqualTo(2));
        });
    }

    [Test]
    public void OneSettingSetsKanaCloser_InARowAndInAColumn()
    {
        using FormattedText row = Text(Kana, features: [new("palt", 1)]);
        using FormattedText column = Text(Kana, features: [new("palt", 1)], orientation: TextRunOrientation.Upright);
        using FormattedText rowForColumns = Text(Kana, features: [new("vpal", 1)]);
        using FormattedText loose = Text(Kana);

        Assert.Multiple(() =>
        {
            Assert.That(row.Bounds.Width, Is.EqualTo(50).Within(Rounding));
            Assert.That(column.Bounds.Height, Is.EqualTo(60).Within(Rounding));
            // The font moves the letter up by 200 units for a column, which must not reach a row.
            Assert.That(rowForColumns.ActualBounds, Is.EqualTo(loose.ActualBounds));
            Assert.That(column.ActualBounds.Width, Is.EqualTo(loose.ActualBounds.Width).Within(0.01f));
        });
    }

    [Test]
    public void TextBlock_DrawsWithItsAxesAndFeatures_AndFollowsTheirEdits()
    {
        var block = new TextBlock
        {
            Text = { Value = "I1" },
            FontFamily = { Value = s_axes },
            Size = { Value = 100 },
            FontVariations = { new FontVariation("wdth", 200) },
            FontFeatures = { Value = new FontFeatures([new("tnum", 1)]) },
        };
        var context = new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager };
        using TextBlock.Resource resource = block.ToResource(context);
        Assert.That(Width(resource), Is.EqualTo(52 + 60).Within(2 * Rounding));

        int version = resource.Version;
        block.FontVariations[0].Value.Value = 50;
        Reconcile(resource, block, context);
        Assert.Multiple(() =>
        {
            Assert.That(resource.Version, Is.Not.EqualTo(version));
            Assert.That(Width(resource), Is.EqualTo(22 + 60).Within(2 * Rounding));
        });

        block.FontVariations[0].IsEnabled.Value = false;
        block.FontFeatures.Value = FontFeatures.Empty;
        Reconcile(resource, block, context);
        Assert.That(Width(resource), Is.EqualTo(32 + 30).Within(2 * Rounding));

        version = resource.Version;
        Reconcile(resource, block, context);
        Assert.That(resource.Version, Is.EqualTo(version), "Nothing changed.");
    }

    [Test]
    public void TheWeightAndAnAxisMoveBetweenKeyframes()
    {
        var block = new TextBlock { Text = { Value = "I" }, FontFamily = { Value = s_axes }, Size = { Value = 100 } };
        block.FontWeight.Expression = Animation(FontWeight.Regular, FontWeight.Black);
        var width = new FontVariation("wdth", 100);
        width.Value.Expression = Animation(100f, 200f);
        block.FontVariations.Add(width);

        Assert.Multiple(() =>
        {
            Assert.That(WidthAt(0), Is.EqualTo(32).Within(Rounding));
            // A quarter of the way: weight 525 and width 125.
            Assert.That(WidthAt(0.25), Is.EqualTo(32 + 7 + 5).Within(Rounding));
            Assert.That(WidthAt(1), Is.EqualTo(60 + 20).Within(Rounding));
        });

        float WidthAt(double seconds)
        {
            using TextBlock.Resource resource = block.ToResource(
                new CompositionContext(MediaTime.FromSeconds(seconds)) { Fonts = TestFonts.Manager });
            return Width(resource);
        }

        static KeyFrameAnimation<T> Animation<T>(T from, T to) => new()
        {
            KeyFrames =
            {
                new KeyFrame<T> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = from } },
                new KeyFrame<T> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = to }, Easing = { Value = new LinearEasing() } },
            },
        };
    }

    [TestCase(0.5f, 550)]
    [TestCase(-3f, 1)]
    [TestCase(9f, 1000)]
    public void AWeightStaysAWeight_WhereAnEasingOvershoots(float progress, int expected)
    {
        Assert.That((int)new FontWeightAnimator().Interpolate(progress, FontWeight.UltraLight, FontWeight.Black), Is.EqualTo(expected));
    }

    [Test]
    public void ATextBlockKeepsItsAxesAndFeatures_InAFile()
    {
        var block = new TextBlock
        {
            FontWeight = { Value = (FontWeight)437 },
            FontVariations = { new FontVariation("wdth", 87.5f) },
            FontFeatures = { Value = new FontFeatures([new("tnum", 1), new("liga", 0)]) },
        };

        JsonObject json = CoreSerializer.SerializeToJsonObject(block);
        var read = (TextBlock)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextBlock));

        Assert.Multiple(() =>
        {
            Assert.That(json["FontFeatures"]!.ToJsonString(), Is.EqualTo("""{"liga":0,"tnum":1}"""));
            Assert.That(read.FontFeatures.Value, Is.EqualTo(block.FontFeatures.Value));
            Assert.That((int)read.FontWeight.Value, Is.EqualTo(437));
            Assert.That(read.FontVariations.Select(item => (item.Axis.Value, item.Value.Value)), Is.EqualTo(new[] { ("wdth", 87.5f) }));
        });
    }

    [Test]
    public void TheWeightIsNoAxisOfItsOwn()
    {
        var variation = new FontVariation("wght", 700);

        Assert.Multiple(() =>
        {
            Assert.That(variation.Axis.Value, Is.Empty);
            Assert.That(() => new FontAxisValues([new("wght", 700)]), Throws.ArgumentException);
        });
    }

    [Test]
    public void FontFeatures_KeepTheLastSettingOfATag_InOneOrder()
    {
        var features = new FontFeatures([new("tnum", 1), new("liga", 1), new("liga", 0)]);

        Assert.Multiple(() =>
        {
            Assert.That(features, Is.EqualTo(new FontFeatures([new("liga", 0), new("tnum", 1)])));
            Assert.That(features.GetHashCode(), Is.EqualTo(new FontFeatures([new("liga", 0), new("tnum", 1)]).GetHashCode()));
            Assert.That(features.Find("liga"), Is.Zero);
            Assert.That(features.With("liga", null), Is.EqualTo(new FontFeatures([new("tnum", 1)])));
            Assert.That(features.With("tnum", 2).Find("tnum"), Is.EqualTo(2));
            Assert.That(() => new FontFeatures([new("toolong", 1)]), Throws.ArgumentException);
            Assert.That(() => new FontFeatures([new("tnum", -1)]), Throws.InstanceOf<ArgumentException>());
        });
    }

    [Test]
    public void AFontSaysWhatItHasToChooseFrom()
    {
        CultureInfo culture = CultureInfo.CurrentUICulture;
        FontCapabilities english, japanese;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("en-US");
            english = TestFonts.Manager.GetCapabilities(new Typeface(s_axes));
            CultureInfo.CurrentUICulture = new CultureInfo("ja-JP");
            japanese = TestFonts.Manager.GetCapabilities(new Typeface(s_axes));
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }

        Assert.Multiple(() =>
        {
            Assert.That(english.Axes, Is.EquivalentTo(new[]
            {
                new FontAxis("wght", "Weight", 100, 400, 900, false),
                new FontAxis("wdth", "Width", 50, 100, 200, false),
                new FontAxis("GRAD", "Grade", 0, 0, 100, true),
            }));
            Assert.That(english.Features, Is.EqualTo(new FontFeatureInfo[]
            {
                new("liga", null), new("palt", null), new("ss01", "Round"), new("tnum", null), new("vpal", null),
            }));
            Assert.That(japanese.Axes.Single(axis => axis.Tag == "wdth").Name, Is.EqualTo("\u5E45"));
            Assert.That(japanese.Features.Single(feature => feature.Tag == "ss01").Name, Is.EqualTo("\u4E38"));
        });
    }

    [Test]
    public void AStaticFontHasNoAxes_AndAMissingOneThoseOfTheDefault()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TestFonts.Manager.GetCapabilities(new Typeface(s_roboto)).Axes, Is.Empty);
            Assert.That(TestFonts.Manager.GetCapabilities(new Typeface(s_roboto)).Features.Select(feature => feature.Tag), Does.Contain("tnum"));
            Assert.That(TestFonts.Manager.GetCapabilities(new Typeface(new FontFamily("Missing"))).Axes,
                Is.EqualTo(TestFonts.Manager.GetCapabilities(TestFonts.Manager.DefaultTypeface).Axes));
        });
    }

    private static FormattedText Text(string text, FontAxisValue[]? axes = null, FontFeature[]? features = null,
        FontWeight weight = FontWeight.Regular, TextRunOrientation orientation = TextRunOrientation.Horizontal)
        => new(TestFonts.Manager)
        {
            Font = s_axes,
            Weight = weight,
            Size = 100,
            Orientation = orientation,
            Axes = new FontAxisValues(axes ?? []),
            Features = new FontFeatures(features ?? []),
            Text = text,
        };

    private static float Width(TextBlock.Resource resource) => resource.Measure(Size.Infinity).Width;

    private static void Reconcile(TextBlock.Resource resource, TextBlock block, CompositionContext context)
    {
        bool versionBumped = false;
        resource.Reconcile(block, context, ref versionBumped);
    }

    private static SKTypeface OpenFont(string name)
    {
        using Stream stream = typeof(FontAxesAndFeaturesTests).Assembly.GetManifestResourceStream("Beutl.UnitTests.Assets.Font." + name)!;
        return SKTypeface.FromStream(stream);
    }
}
