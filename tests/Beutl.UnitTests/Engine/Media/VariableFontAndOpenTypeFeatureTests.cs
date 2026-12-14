using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.Serialization;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Beutl.UnitTests.Engine.Media;

// Covers #576: OpenType feature settings (tabular figures and friends) and variable font axes on
// TextBlock/FormattedText. The variable test font ("Beutl Test Variable") has a single wght axis
// 100..400..900; its "I" advances 200 units plus a stem of 40/120/400 units at wght 100/400/900,
// interpolated in between (see VariableFontWeightTests).
[TestFixture]
public class VariableFontAndOpenTypeFeatureTests
{
    private static readonly FontFamily s_variable = new("Beutl Test Variable");
    private static readonly FontFamily s_roboto = new("Roboto");
    private static readonly SKFourByteTag s_wght = new('w', 'g', 'h', 't');

    [OneTimeSetUp]
    public void RegisterFonts()
    {
        _ = TypefaceProvider.Typeface();
    }

    // ---- OpenType feature parsing ----

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    [TestCase(",;")]
    public void ParseFeatures_EmptySettingsYieldNoFeatures(string? settings)
    {
        Assert.That(OpenTypeFeatureSettings.Parse(settings), Is.Empty);
    }

    [Test]
    public void ParseFeatures_ReadsCssStyleEntries()
    {
        Assert.Multiple(() =>
        {
            Assert.That(OpenTypeFeatureSettings.Parse("tnum"), Is.EqualTo(new[] { new OpenTypeFeature("tnum", 1u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("tnum=1, liga=0"),
                Is.EqualTo(new[] { new OpenTypeFeature("tnum", 1u), new OpenTypeFeature("liga", 0u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("tnum=0; smcp"),
                Is.EqualTo(new[] { new OpenTypeFeature("tnum", 0u), new OpenTypeFeature("smcp", 1u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("-liga"), Is.EqualTo(new[] { new OpenTypeFeature("liga", 0u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("+tnum"), Is.EqualTo(new[] { new OpenTypeFeature("tnum", 1u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("\"tnum\" 1"), Is.EqualTo(new[] { new OpenTypeFeature("tnum", 1u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("'liga' off"), Is.EqualTo(new[] { new OpenTypeFeature("liga", 0u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("tnum on"), Is.EqualTo(new[] { new OpenTypeFeature("tnum", 1u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("ss01=2"), Is.EqualTo(new[] { new OpenTypeFeature("ss01", 2u) }));
        });
    }

    [Test]
    public void ParseFeatures_LaterEntryWinsAndInvalidEntriesAreSkipped()
    {
        Assert.Multiple(() =>
        {
            Assert.That(OpenTypeFeatureSettings.Parse("tnum=1, tnum=0"),
                Is.EqualTo(new[] { new OpenTypeFeature("tnum", 0u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("tn=1, tnum=2, bogus=x"),
                Is.EqualTo(new[] { new OpenTypeFeature("tnum", 2u) }));
            Assert.That(OpenTypeFeatureSettings.Parse("tnum=banana, liga=0"),
                Is.EqualTo(new[] { new OpenTypeFeature("liga", 0u) }));
        });
    }

    [Test]
    public void WithTabularNumbers_AddsTnumUnlessExplicitlySet()
    {
        Assert.Multiple(() =>
        {
            Assert.That(OpenTypeFeatureSettings.WithTabularNumbers(null, true), Is.EqualTo("tnum=1"));
            Assert.That(OpenTypeFeatureSettings.WithTabularNumbers("", true), Is.EqualTo("tnum=1"));
            Assert.That(OpenTypeFeatureSettings.WithTabularNumbers("liga=0", true), Is.EqualTo("tnum=1, liga=0"));
            // An explicit tnum entry wins over the shortcut, in either direction.
            Assert.That(OpenTypeFeatureSettings.WithTabularNumbers("tnum=0", true), Is.EqualTo("tnum=0"));
            Assert.That(OpenTypeFeatureSettings.WithTabularNumbers("tnum=1", true), Is.EqualTo("tnum=1"));
            Assert.That(OpenTypeFeatureSettings.WithTabularNumbers("liga=0", false), Is.EqualTo("liga=0"));
            Assert.That(OpenTypeFeatureSettings.WithTabularNumbers(null, false), Is.Null);
        });
    }

    // ---- Variable font axis parsing ----

    [Test]
    public void ParseVariations_ReadsCssStyleEntries()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FontVariationSettingsParser.Parse("'wght' 700, 'wdth' 125"),
                Is.EqualTo(new[]
                {
                    new FontVariationCoordinate("wght", 700f),
                    new FontVariationCoordinate("wdth", 125f),
                }));
            Assert.That(FontVariationSettingsParser.Parse("wght=700"),
                Is.EqualTo(new[] { new FontVariationCoordinate("wght", 700f) }));
            Assert.That(FontVariationSettingsParser.Parse("\"opsz\" 14.5"),
                Is.EqualTo(new[] { new FontVariationCoordinate("opsz", 14.5f) }));
            Assert.That(FontVariationSettingsParser.Parse("wght 700, wght 900"),
                Is.EqualTo(new[] { new FontVariationCoordinate("wght", 900f) }));
        });
    }

    [Test]
    public void ParseVariations_SkipsInvalidEntries()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FontVariationSettingsParser.Parse(null), Is.Empty);
            Assert.That(FontVariationSettingsParser.Parse(""), Is.Empty);
            Assert.That(FontVariationSettingsParser.Parse("wght"), Is.Empty);
            Assert.That(FontVariationSettingsParser.Parse("wght abc"), Is.Empty);
            Assert.That(FontVariationSettingsParser.Parse("wght NaN"), Is.Empty);
            Assert.That(FontVariationSettingsParser.Parse("toolongtag 5, wght 700"),
                Is.EqualTo(new[] { new FontVariationCoordinate("wght", 700f) }));
        });
    }

    [Test]
    public void MergeVariations_AnimatableValuesOverrideSettingsWhenSet()
    {
        FontVariationCoordinate[] settings =
        [
            new FontVariationCoordinate("wght", 100f),
            new FontVariationCoordinate("wdth", 80f),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(FontVariationSettingsParser.Merge(settings, 700f, 0f),
                Is.EqualTo(new[]
                {
                    new FontVariationCoordinate("wght", 700f),
                    new FontVariationCoordinate("wdth", 80f),
                }));
            Assert.That(FontVariationSettingsParser.Merge(settings, 0f, 125f),
                Is.EqualTo(new[]
                {
                    new FontVariationCoordinate("wght", 100f),
                    new FontVariationCoordinate("wdth", 125f),
                }));
            // Zero, negative and non-finite values mean unset.
            Assert.That(FontVariationSettingsParser.Merge([], float.NaN, -5f), Is.Empty);
            Assert.That(FontVariationSettingsParser.Merge([], 650f, 0f),
                Is.EqualTo(new[] { new FontVariationCoordinate("wght", 650f) }));
        });
    }

    // ---- Shaping with features ----

    [Test]
    public void TextShaper_AppliesOpenTypeFeatures()
    {
        using var font = new SKFont(TestFonts.Manager.ResolveSkia(new Typeface(s_roboto)), 37.5f);
        const string text = "office";

        TextShaper.Result shaped = Shape(text, buffer =>
        {
            using var shaper = new TextShaper(font.Typeface);
            return shaper.ShapeWithAdvance(buffer, font);
        });
        TextShaper.Result noLigatures = Shape(text, buffer =>
        {
            using var shaper = new TextShaper(font.Typeface);
            return shaper.ShapeWithAdvance(buffer, font, features: [new OpenTypeFeature("liga", 0u)]);
        });

        Assert.Multiple(() =>
        {
            // Without ligatures every character is its own glyph; the default forms at least one ligature.
            Assert.That(noLigatures.Codepoints, Has.Length.EqualTo(text.Length));
            Assert.That(shaped.Codepoints.Length, Is.LessThan(text.Length));
        });
    }

    [Test]
    public void FormattedText_AppliesFontFeaturesToLigatures()
    {
        using var ligatures = new FormattedText(TestFonts.Manager)
        {
            Font = s_roboto,
            Size = 100f,
            Text = "office",
        };
        using var noLigatures = new FormattedText(TestFonts.Manager)
        {
            Font = s_roboto,
            Size = 100f,
            Text = "office",
            FontFeatures = "liga=0",
        };

        Assert.Multiple(() =>
        {
            Assert.That(noLigatures.ToGeometries().Length, Is.EqualTo(6));
            Assert.That(ligatures.ToGeometries().Length, Is.LessThan(6));
            Assert.That(ligatures.Equals(noLigatures), Is.False);
        });
    }

    [Test]
    public void FormattedText_IgnoresInvalidFeatureSettings()
    {
        using var plain = new FormattedText(TestFonts.Manager) { Font = s_roboto, Size = 100f, Text = "12345" };
        using var invalid = new FormattedText(TestFonts.Manager)
        {
            Font = s_roboto,
            Size = 100f,
            Text = "12345",
            FontFeatures = "not-a-feature=banana",
        };

        Assert.That(invalid.Bounds, Is.EqualTo(plain.Bounds));
    }

    // ---- Variable font axes ----

    [TestCase(700f, 488f)]
    [TestCase(550f, 404f)]
    [TestCase(400f, 320f)]
    public void FormattedText_FontWeightValuePositionsTheWghtAxis(float weightValue, float advanceUnits)
    {
        using var text = new FormattedText(TestFonts.Manager)
        {
            Font = s_variable,
            Weight = FontWeight.Regular,
            FontWeightValue = weightValue,
            Size = 100f,
            Text = "II",
        };

        // At 100 px per em a unit is 0.1 px, and HarfBuzz rounds each advance to 1/512 em.
        Assert.That(text.Bounds.Width, Is.EqualTo(2 * advanceUnits / 10f).Within(2 * 100f / 1024f));
    }

    [Test]
    public void FormattedText_FontVariationSettingsPositionsTheWghtAxis()
    {
        using var text = new FormattedText(TestFonts.Manager)
        {
            Font = s_variable,
            FontVariationSettings = "'wght' 700",
            Size = 100f,
            Text = "II",
        };

        Assert.That(text.Bounds.Width, Is.EqualTo(2 * 488f / 10f).Within(2 * 100f / 1024f));
    }

    [Test]
    public void FormattedText_FontWeightValueOverridesSettingsAndFontWeight()
    {
        using var text = new FormattedText(TestFonts.Manager)
        {
            Font = s_variable,
            Weight = FontWeight.Thin,
            FontVariationSettings = "'wght' 100",
            FontWeightValue = 700f,
            Size = 100f,
            Text = "II",
        };

        Assert.That(text.Bounds.Width, Is.EqualTo(2 * 488f / 10f).Within(2 * 100f / 1024f));
    }

    [Test]
    public void FormattedText_WghtClampsToTheAxisRange()
    {
        using var clamped = new FormattedText(TestFonts.Manager)
        {
            Font = s_variable,
            FontWeightValue = 5000f,
            Size = 100f,
            Text = "II",
        };
        using var black = new FormattedText(TestFonts.Manager)
        {
            Font = s_variable,
            Weight = FontWeight.Black,
            Size = 100f,
            Text = "II",
        };

        Assert.That(clamped.Bounds.Width, Is.EqualTo(black.Bounds.Width));
    }

    [Test]
    public void FormattedText_VariationSettingsLeaveStaticFontsUnchanged()
    {
        using var plain = new FormattedText(TestFonts.Manager) { Font = s_roboto, Size = 100f, Text = "12345" };
        using var decorated = new FormattedText(TestFonts.Manager)
        {
            Font = s_roboto,
            Size = 100f,
            Text = "12345",
            FontWeightValue = 900f,
            FontWidthValue = 200f,
            FontVariationSettings = "'wght' 900, 'wdth' 200",
        };

        Assert.Multiple(() =>
        {
            Assert.That(decorated.Bounds, Is.EqualTo(plain.Bounds));
            Assert.That(decorated.ActualBounds, Is.EqualTo(plain.ActualBounds));
        });
    }

    [Test]
    public void ResolveSkia_CachesOneInstancePerRequestedPosition()
    {
        var typeface = new Typeface(s_variable);
        FontVariationCoordinate[] bold = [new("wght", 700f)];

        SKTypeface first = TestFonts.Manager.ResolveSkia(typeface, bold);
        SKTypeface second = TestFonts.Manager.ResolveSkia(typeface, bold);
        SKTypeface middle = TestFonts.Manager.ResolveSkia(typeface, [new FontVariationCoordinate("wght", 550f)]);

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(middle, Is.Not.SameAs(first));
            Assert.That(middle.VariationDesignPosition.Single(c => c.Axis.Equals(s_wght)).Value, Is.EqualTo(550f));
            // Clamped requests share the instance at the axis end, like the enum weights do.
            Assert.That(
                TestFonts.Manager.ResolveSkia(typeface, [new FontVariationCoordinate("wght", 5000f)]),
                Is.SameAs(TestFonts.Manager.ResolveSkia(new Typeface(s_variable, FontStyle.Normal, FontWeight.Black))));
        });
    }

    [Test]
    public void FaceCache_EvictsTheLeastRecentInstancePastTheCap()
    {
        // Its own cache over the registered variable face, so the shared manager's cache is left alone.
        SKTypeface registered = TestFonts.Manager._fonts[s_variable].Values.Single();
        var cache = new FaceCache(null);
        FontVariationCoordinate[] bold = [new("wght", 700f)];

        SKTypeface first = cache.Get(registered, FontWeight.Regular, bold);
        Assert.That(cache.Get(registered, FontWeight.Regular, bold), Is.SameAs(first));

        for (int i = 0; i < 100; i++)
            _ = cache.Get(registered, FontWeight.Regular, [new FontVariationCoordinate("wght", 100f + i)]);

        Assert.Multiple(() =>
        {
            // Eviction drops the cache entry only: the instance this caller holds is not disposed away.
            Assert.That(first.VariationDesignPosition.Single(c => c.Axis.Equals(s_wght)).Value, Is.EqualTo(700f));
            Assert.That(cache.Get(registered, FontWeight.Regular, bold), Is.Not.SameAs(first));
        });
    }

    [Test]
    public void ResolveSkia_NoVariationsReturnsTheRegisteredFaceAtItsOwnWeight()
    {
        SKTypeface registered = TestFonts.Manager._fonts[s_variable].Values.Single();

        Assert.That(
            TestFonts.Manager.ResolveSkia(new Typeface(s_variable), []),
            Is.SameAs(TestFonts.Manager.GetRenderFace(registered)));
    }

    // ---- TextBlock ----

    private static TextBlock CreateVariableTextBlock()
    {
        var block = new TextBlock
        {
            FontFamily = { Value = s_variable },
            Size = { Value = 100f },
            Text = { Value = "II" },
        };
        return block;
    }

    [Test]
    public void TextBlock_AnimatesFontWeightValueContinuously()
    {
        TextBlock block = CreateVariableTextBlock();
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 400f },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = 700f },
            Easing = { Value = new LinearEasing() },
        });
        block.FontWeightValue.SetKeyFrameAnimation(animation);

        using TextBlock.Resource atStart = block.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        using TextBlock.Resource atMiddle = block.ToResource(
            new CompositionContext(MediaTime.FromSeconds(1)) { Fonts = TestFonts.Manager });

        Assert.Multiple(() =>
        {
            Assert.That(atStart.FontWeightValue, Is.EqualTo(400f).Within(0.01f));
            Assert.That(atMiddle.FontWeightValue, Is.EqualTo(550f).Within(0.01f));
            Assert.That(atMiddle.Measure(Size.Infinity).Width,
                Is.EqualTo(2 * 404f / 10f).Within(2 * 100f / 1024f));
        });
    }

    [Test]
    public void TextBlock_CarriesFeaturesAndVariationsToItsElements()
    {
        TextBlock block = CreateVariableTextBlock();
        block.TabularNumbers.Value = true;
        block.FontFeatures.Value = "liga=0";
        block.FontVariationSettings.Value = "'wdth' 125";
        block.FontWeightValue.Value = 700f;

        using TextBlock.Resource resource = block.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        TextElement element = resource.GetTextElements().Single();

        Assert.Multiple(() =>
        {
            Assert.That(resource.TabularNumbers, Is.True);
            Assert.That(element.FontFeatures, Does.Contain("tnum=1").And.Contain("liga=0"));
            Assert.That(element.FontVariationSettings, Is.EqualTo("'wdth' 125"));
            Assert.That(element.FontWeightValue, Is.EqualTo(700f));
            // The weight value reaches the shapes: the text lays out at wght 700.
            Assert.That(resource.Measure(Size.Infinity).Width,
                Is.EqualTo(2 * 488f / 10f).Within(2 * 100f / 1024f));
        });
    }

    [Test]
    public void TextBlock_ExplicitTnumInFontFeaturesWinsOverTabularNumbers()
    {
        TextBlock block = CreateVariableTextBlock();
        block.TabularNumbers.Value = true;
        block.FontFeatures.Value = "tnum=0";

        using TextBlock.Resource resource = block.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });

        Assert.That(resource.GetTextElements().Single().FontFeatures, Is.EqualTo("tnum=0"));
    }

    [Test]
    public void FontFeatures_RoundTripThroughCoreSerializer()
    {
        TextBlock block = CreateVariableTextBlock();
        block.TabularNumbers.Value = true;
        block.FontFeatures.Value = "tnum=1, liga=0";
        block.FontVariationSettings.Value = "'wght' 650, 'wdth' 125";
        block.FontWeightValue.Value = 650f;
        block.FontWidthValue.Value = 125f;

        var json = CoreSerializer.SerializeToJsonObject(block);
        var restored = (TextBlock)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextBlock));

        Assert.Multiple(() =>
        {
            Assert.That(restored.TabularNumbers.Value, Is.True);
            Assert.That(restored.FontFeatures.Value, Is.EqualTo("tnum=1, liga=0"));
            Assert.That(restored.FontVariationSettings.Value, Is.EqualTo("'wght' 650, 'wdth' 125"));
            Assert.That(restored.FontWeightValue.Value, Is.EqualTo(650f));
            Assert.That(restored.FontWidthValue.Value, Is.EqualTo(125f));
        });
    }

    [Test]
    public void FontFeatures_OlderTextWithoutThePropertiesDefaultsToUnset()
    {
        TextBlock block = CreateVariableTextBlock();
        var json = CoreSerializer.SerializeToJsonObject(block);
        json.Remove(nameof(TextBlock.TabularNumbers));
        json.Remove(nameof(TextBlock.FontFeatures));
        json.Remove(nameof(TextBlock.FontVariationSettings));
        json.Remove(nameof(TextBlock.FontWeightValue));
        json.Remove(nameof(TextBlock.FontWidthValue));

        var restored = (TextBlock)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextBlock));

        Assert.Multiple(() =>
        {
            Assert.That(restored.TabularNumbers.Value, Is.False);
            Assert.That(restored.FontFeatures.Value, Is.Null.Or.Empty);
            Assert.That(restored.FontVariationSettings.Value, Is.Null.Or.Empty);
            Assert.That(restored.FontWeightValue.Value, Is.EqualTo(0f));
            Assert.That(restored.FontWidthValue.Value, Is.EqualTo(0f));
        });
    }

    private static TextShaper.Result Shape(string text, Func<HarfBuzzSharp.Buffer, TextShaper.Result> shape)
    {
        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(text);
        buffer.GuessSegmentProperties();
        return shape(buffer);
    }
}
