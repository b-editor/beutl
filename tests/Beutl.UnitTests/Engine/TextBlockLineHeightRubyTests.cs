using System.Text;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine;

// Covers beutl-note#563: TextBlock LineHeight (a multiplier of the natural line height, 0 = auto)
// and <ruby> furigana annotations. Defaults must lay out exactly as before these features existed.
[TestFixture]
public class TextBlockLineHeightRubyTests
{
    private const float Eps = 0.05f;

    [SetUp]
    public void Setup()
    {
        _ = TypefaceProvider.Typeface();
    }

    [Test]
    public void Defaults_LineHeightZeroIsAutoAndIdenticalToExplicitZeroAndOne()
    {
        const string text = "Hello <b>bold</b> world\nsecond line here\n日本語の行です";
        TextBlock plain = CreateBlock(text, 40);

        TextBlock explicitZero = CreateBlock(text, 40);
        explicitZero.LineHeight.Value = 0;

        TextBlock explicitOne = CreateBlock(text, 40);
        explicitOne.LineHeight.Value = 1f;

        using TextBlock.Resource plainResource = ToResource(plain);
        using TextBlock.Resource zeroResource = ToResource(explicitZero);
        using TextBlock.Resource oneResource = ToResource(explicitOne);

        Assert.Multiple(() =>
        {
            Assert.That(plainResource.LineHeight, Is.EqualTo(0f));
            Assert.That(Lines(zeroResource), Is.EqualTo(Lines(plainResource)));
            Assert.That(zeroResource.Measure(Size.Infinity), Is.EqualTo(plainResource.Measure(Size.Infinity)));
            Assert.That(Lines(oneResource), Is.EqualTo(Lines(plainResource)));
            Assert.That(oneResource.Measure(Size.Infinity), Is.EqualTo(plainResource.Measure(Size.Infinity)),
                "a 1.0 multiplier reproduces the natural line height exactly");
        });
    }

    [Test]
    public void LineHeight_ScalesMultiLineHeightByTheMultiplier()
    {
        const string text = "first line\nsecond line\nthird line";
        float natural = MeasureHeight(text, 40);

        TextBlock loose = CreateBlock(text, 40);
        loose.LineHeight.Value = 1.5f;
        using TextBlock.Resource looseResource = ToResource(loose);

        TextBlock tight = CreateBlock(text, 40);
        tight.LineHeight.Value = 0.8f;
        using TextBlock.Resource tightResource = ToResource(tight);

        Assert.Multiple(() =>
        {
            Assert.That(looseResource.Measure(Size.Infinity).Height, Is.EqualTo(natural * 1.5f).Within(0.1f));
            Assert.That(tightResource.Measure(Size.Infinity).Height, Is.EqualTo(natural * 0.8f).Within(0.1f));
            Assert.That(looseResource.Measure(Size.Infinity).Width, Is.EqualTo(MeasureWidth(text, 40)).Within(Eps),
                "line height does not change line widths");
            Assert.That(Lines(looseResource), Is.EqualTo(new[] { "first line", "second line", "third line" }));
        });
    }

    [Test]
    public void LineHeight_WithMaxWidthWrapping_KeepsLinesAndScalesWrappedHeight()
    {
        const string text = "the quick brown fox jumps over the lazy dog";
        TextBlock plain = CreateBlock(text, 40);
        ConfigureWrap(plain, 180, TextWrapping.Wrap);
        using TextBlock.Resource plainResource = ToResource(plain);
        Size plainSize = plainResource.Measure(Size.Infinity);

        TextBlock spaced = CreateBlock(text, 40);
        ConfigureWrap(spaced, 180, TextWrapping.Wrap);
        spaced.LineHeight.Value = 2f;
        using TextBlock.Resource spacedResource = ToResource(spaced);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(spacedResource), Is.EqualTo(Lines(plainResource)));
            Assert.That(Lines(spacedResource).Count, Is.GreaterThan(1), "precondition: the text wrapped");
            Assert.That(spacedResource.Measure(Size.Infinity).Height, Is.EqualTo(plainSize.Height * 2f).Within(0.1f));
            Assert.That(spacedResource.Measure(Size.Infinity).Width, Is.EqualTo(plainSize.Width).Within(Eps));
        });
    }

    [Test]
    public void LineHeight_AccountsForAutoFitHeight()
    {
        const string text = "Hello world this is a long subtitle that must stay inside its box";
        TextBlock wrapOnly = CreateBlock(text, 100);
        ConfigureWrap(wrapOnly, 320, TextWrapping.Wrap);
        using TextBlock.Resource wrapResource = ToResource(wrapOnly);
        float wrappedHeight = wrapResource.Measure(Size.Infinity).Height;
        float maxHeight = wrappedHeight * 1.2f;

        // Without LineHeight the wrapped text already fits this height at scale 1.
        TextBlock plainFitted = CreateBlock(text, 100);
        ConfigureWrap(plainFitted, 320, TextWrapping.Wrap);
        plainFitted.MaxHeight.Value = maxHeight;
        plainFitted.AutoFit.Value = TextAutoFit.ShrinkToFit;
        using TextBlock.Resource plainResource = ToResource(plainFitted);
        Assert.That(plainResource.EffectiveScale, Is.EqualTo(1f), "precondition: no shrink needed without LineHeight");

        TextBlock fitted = CreateBlock(text, 100);
        ConfigureWrap(fitted, 320, TextWrapping.Wrap);
        fitted.MaxHeight.Value = maxHeight;
        fitted.AutoFit.Value = TextAutoFit.ShrinkToFit;
        fitted.LineHeight.Value = 1.5f;
        using TextBlock.Resource resource = ToResource(fitted);
        Size fittedSize = resource.Measure(Size.Infinity);

        Assert.Multiple(() =>
        {
            Assert.That(resource.EffectiveScale, Is.LessThan(1f), "1.5x line height must shrink to fit the same box height");
            Assert.That(fittedSize.Height, Is.LessThanOrEqualTo(maxHeight + Eps));
            Assert.That(string.Join(" ", Lines(resource)), Is.EqualTo(text), "fitting keeps every word");
        });
    }

    [Test]
    public void LineHeight_IsAnimatable()
    {
        const string text = "first line\nsecond line";
        TextBlock block = CreateBlock(text, 40);
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 1f },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = 2f },
            Easing = { Value = new LinearEasing() },
        });
        block.LineHeight.SetKeyFrameAnimation(animation);

        using TextBlock.Resource atStart = ToResource(block, MediaTime.Zero);
        using TextBlock.Resource atEnd = ToResource(block, MediaTime.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(atStart.LineHeight, Is.EqualTo(1f).Within(0.01f));
            Assert.That(atEnd.LineHeight, Is.EqualTo(2f).Within(0.01f));
            Assert.That(atEnd.Measure(Size.Infinity).Height,
                Is.EqualTo(atStart.Measure(Size.Infinity).Height * 2f).Within(0.1f));
        });
    }

    [Test]
    public void LineHeight_VerticalScalesColumnAdvanceNotColumnHeight()
    {
        const string text = "日本語です\n縦書きの行";
        TextBlock CreateVertical(float lineHeight)
        {
            TextBlock block = CreateBlock(text, 40);
            block.WritingMode.Value = WritingMode.VerticalRl;
            block.LineHeight.Value = lineHeight;
            return block;
        }

        using TextBlock.Resource plain = ToResource(CreateVertical(0));
        Size plainSize = plain.Measure(Size.Infinity);
        float plainColumnWidth = plain.GetVerticalLayout().Columns[0].Width;

        using TextBlock.Resource spaced = ToResource(CreateVertical(1.5f));
        Size spacedSize = spaced.Measure(Size.Infinity);

        Assert.Multiple(() =>
        {
            Assert.That(spaced.GetVerticalLayout().Columns, Has.Count.EqualTo(2));
            Assert.That(spacedSize.Width, Is.EqualTo(plainSize.Width * 1.5f).Within(0.1f));
            Assert.That(spaced.GetVerticalLayout().Columns[0].Width, Is.EqualTo(plainColumnWidth * 1.5f).Within(0.1f));
            Assert.That(spacedSize.Height, Is.EqualTo(plainSize.Height).Within(Eps),
                "column height (the line length) is not scaled");
        });
    }

    [Test]
    public void LineHeight_RoundTripsAndDefaultsWhenAbsent()
    {
        TextBlock block = CreateBlock("Text", 40);
        block.LineHeight.Value = 1.5f;

        var json = CoreSerializer.SerializeToJsonObject(block);
        var restored = (TextBlock)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextBlock));
        Assert.That(restored.LineHeight.Value, Is.EqualTo(1.5f));

        json.Remove(nameof(TextBlock.LineHeight));
        var legacy = (TextBlock)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextBlock));
        Assert.That(legacy.LineHeight.Value, Is.EqualTo(0f), "older scenes without LineHeight stay auto");
    }

    [Test]
    public void TextNode_ExposesAndEvaluatesLineHeight()
    {
        var probe = new TextNode();
        Assert.That(
            probe.Items.OfType<InputPort<float>>().Any(port => port.Name.Value == nameof(TextBlock.LineHeight)),
            Is.True, "LineHeight input");

        var node = new TextNode();
        Typeface typeface = TypefaceProvider.Typeface();
        node.Object.Value.FontFamily.Value = typeface.FontFamily;
        node.Object.Value.FontStyle.Value = typeface.Style;
        node.Object.Value.FontWeight.Value = typeface.Weight;
        node.Object.Value.Fill.Value = Brushes.Black;
        node.Object.Value.Text.Value = "first line\nsecond line";
        node.Object.Value.Size.Value = 40;
        var input = node.Items.OfType<InputPort<float>>()
            .Single(port => port.Name.Value == nameof(TextBlock.LineHeight));
        input.Property!.SetValue(1.5f);

        var graph = new GraphModel();
        graph.Nodes.Add(node);
        using var snapshot = new GraphSnapshot();
        snapshot.Build(graph, new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        snapshot.Evaluate(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        var resource = (TextNode.Resource)snapshot.GetResource(snapshot.FindSlotIndex(node))!;
        var textResource = (TextBlock.Resource)resource.Output!.Drawable!.Value.Resource;

        Assert.Multiple(() =>
        {
            Assert.That(textResource.LineHeight, Is.EqualTo(1.5f));
            Assert.That(textResource.Measure(Size.Infinity).Height,
                Is.EqualTo(MeasureHeight("first line\nsecond line", 40) * 1.5f).Within(0.1f));
        });
    }

    [Test]
    public void RubyTag_ParsesConciseQuotedAndEqualsForms()
    {
        AssertRubyTag("<ruby=ふりがな>", "ふりがな");
        AssertRubyTag("<ruby=\"ふりがな\">", "ふりがな");
        AssertRubyTag("<ruby='ふりがな'>", "ふりがな");
        AssertRubyTag("<ruby=a=b>", "a=b");
        Assert.That(FormattedTextParser.GetCloseTagType(new StringSpan("</ruby>", 0, 7)),
            Is.EqualTo(FormattedTextParser.TagType.Ruby));
        Assert.That(FormattedTextParser.TryParseTag(new StringSpan("<ruby>", 0, 6), out _), Is.False,
            "a ruby tag without an annotation is not a ruby tag");
    }

    [Test]
    public void Ruby_AttachesAnnotationToBasisRun()
    {
        TextBlock block = CreateBlock("<ruby=かんじ>漢字</ruby>です", 40);
        using TextBlock.Resource resource = ToResource(block);
        TextElement[] elements = resource.GetTextElements().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(elements, Has.Length.EqualTo(2));
            Assert.That(elements[0].Text, Is.EqualTo("漢字"));
            Assert.That(elements[0].RubyText, Is.EqualTo("かんじ"));
            Assert.That(elements[1].Text, Is.EqualTo("です"));
            Assert.That(elements[1].RubyText, Is.Null);
            Assert.That(Lines(resource), Is.EqualTo(new[] { "漢字です" }), "the annotation is not part of the line text");
        });
    }

    [Test]
    public void Ruby_ReservesHeightAndWidthInMeasurement()
    {
        float plainHeight = MeasureHeight("漢字です", 80);
        float plainWidth = MeasureWidth("漢字です", 80);

        using TextBlock.Resource rubyResource = ToResource(CreateBlock("<ruby=かんじ>漢字</ruby>です", 80));
        Size rubySize = rubyResource.Measure(Size.Infinity);

        // An annotation wider than its basis widens the segment (the basis stays centred).
        using TextBlock.Resource wideResource = ToResource(CreateBlock("<ruby=かんじのよみかた>漢字</ruby>", 80));
        Size wideSize = wideResource.Measure(Size.Infinity);

        Assert.Multiple(() =>
        {
            Assert.That(rubySize.Height, Is.GreaterThan(plainHeight), "the line grows by the ruby strip");
            Assert.That(rubySize.Height - plainHeight, Is.GreaterThan(80 * 0.5f * 0.8f),
                "the strip is at least roughly the annotation's natural height");
            Assert.That(rubySize.Width, Is.EqualTo(plainWidth).Within(Eps),
                "a narrower annotation does not change the width");
            Assert.That(wideSize.Width, Is.GreaterThan(MeasureWidth("漢字", 80)),
                "a wider annotation widens the line instead of overflowing its neighbours");
        });
    }

    [Test]
    public void Ruby_OnSecondLine_ReservesItsStripOnlyThere()
    {
        float plainHeight = MeasureHeight("abc\n漢字", 80);
        float plainSecondLineWidth = MeasureWidth("漢字", 80);

        using TextBlock.Resource resource = ToResource(CreateBlock("abc\n<ruby=かんじ>漢字</ruby>", 80));
        Size size = resource.Measure(Size.Infinity);

        Assert.Multiple(() =>
        {
            Assert.That(size.Height, Is.GreaterThan(plainHeight));
            Assert.That(size.Width, Is.EqualTo(MathF.Max(MeasureWidth("abc", 80), plainSecondLineWidth)).Within(Eps));
        });
    }

    [Test]
    public void Ruby_RendersInkAboveTheBasisText()
    {
        const string plainText = "漢字";
        const string rubyText = "<ruby=かんじ>漢字</ruby>";
        float plainTop = InkTopRow(RenderDarkRows(plainText, 80, out _));
        int[] rubyRows = RenderDarkRows(rubyText, 80, out int rubyWidth);

        using TextBlock.Resource plainResource = ToResource(CreateBlock(plainText, 80));
        using TextBlock.Resource rubyResource = ToResource(CreateBlock(rubyText, 80));
        float shift = rubyResource.Measure(Size.Infinity).Height - plainResource.Measure(Size.Infinity).Height;
        Assert.That(shift, Is.GreaterThan(10), "precondition: ruby reserved a strip");

        // In the ruby render the basis glyphs are shifted down by exactly the reserved strip,
        // so every ink row above the shifted basis top belongs to the annotation.
        float basisTopInRuby = plainTop + shift;
        int rubyInkAboveBasis = rubyRows.Count(row => row < basisTopInRuby);
        int totalInk = rubyRows.Length;

        Assert.Multiple(() =>
        {
            Assert.That(rubyWidth, Is.GreaterThan(0));
            Assert.That(rubyInkAboveBasis, Is.GreaterThan(50),
                "the annotation draws visible ink above the basis text");
            Assert.That(totalInk, Is.GreaterThan(rubyInkAboveBasis), "the basis text itself also drew");
        });
    }

    [Test]
    public void Ruby_WithSplitByCharacters_KeepsAnnotationWholeAndRenderable()
    {
        TextBlock block = CreateBlock("<ruby=かんじ>漢字</ruby>です", 80);
        block.SplitByCharacters.Value = true;
        using TextBlock.Resource resource = ToResource(block);

        Assert.Multiple(() =>
        {
            Assert.That(resource.GetTextPartLayout().Runs.Any(run => run.RubyTransform is not null), Is.True,
                "the ruby run carries its reserved transform into split layout");
            Assert.That(resource.GetTextPartLayout().Counts.Characters, Is.EqualTo(4),
                "annotation characters are not counted as basis characters");
        });

        Assert.That(RenderDarkRows("<ruby=かんじ>漢字</ruby>", 80, out _, split: true), Has.Length.GreaterThan(0));
    }

    [Test]
    public void Ruby_PreservesSurroundingRichTextStyles()
    {
        using TextBlock.Resource boldOutside = ToResource(CreateBlock("<b><ruby=かんじ>漢字</ruby></b>", 40));
        using TextBlock.Resource boldInside = ToResource(CreateBlock("<ruby=かんじ><b>漢字</b></ruby>", 40));

        Assert.Multiple(() =>
        {
            Assert.That(boldOutside.GetTextElements().Single().FontWeight, Is.EqualTo(FontWeight.Bold));
            Assert.That(boldOutside.GetTextElements().Single().RubyText, Is.EqualTo("かんじ"));
            Assert.That(boldInside.GetTextElements().Single().FontWeight, Is.EqualTo(FontWeight.Bold),
                "a style opened inside the ruby basis applies to it");
            Assert.That(boldInside.GetTextElements().Single().RubyText, Is.EqualTo("かんじ"));
        });
    }

    [Test]
    public void Ruby_WithWrapping_KeepsAnnotationOnFirstSegmentAndCountsItsHeight()
    {
        const string rubyText = "<ruby=かんじ>漢字漢字漢字</ruby> の テキスト です";
        const string plainText = "漢字漢字漢字 の テキスト です";
        float plainHeight = MeasureWrappedHeight(plainText, 40, 180);

        TextBlock block = CreateBlock(rubyText, 40);
        ConfigureWrap(block, 180, TextWrapping.Wrap);
        using TextBlock.Resource resource = ToResource(block);
        TextElement[] elements = resource.GetTextElements().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(string.Concat(Lines(resource)).Replace(" ", ""), Is.EqualTo(plainText.Replace(" ", "")),
                "wrapping loses no basis characters");
            Assert.That(elements.Count(e => e.RubyText is not null), Is.EqualTo(1),
                "the annotation survives on exactly one wrapped segment");
            Assert.That(elements.Single(e => e.RubyText is not null).RubyText, Is.EqualTo("かんじ"));
            Assert.That(resource.Measure(Size.Infinity).Height, Is.GreaterThan(plainHeight),
                "the wrapped height includes the ruby strip");
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(180 + Eps));
        });
    }

    [Test]
    public void Ruby_WithAutoFit_ShrinksToFitIncludingTheRubyStrip()
    {
        const string plainText = "漢字漢字 の テキスト です";
        float plainHeight = MeasureHeight(plainText, 100);
        float maxHeight = plainHeight * 0.95f;

        TextBlock block = CreateBlock("<ruby=かんじ>漢字漢字</ruby> の テキスト です", 100);
        block.MaxHeight.Value = maxHeight;
        block.AutoFit.Value = TextAutoFit.ShrinkToFit;
        using TextBlock.Resource resource = ToResource(block);
        // EffectiveScale is only set once the text has been laid out, so measure first.
        Size fittedSize = resource.Measure(Size.Infinity);

        Assert.Multiple(() =>
        {
            Assert.That(resource.EffectiveScale, Is.LessThan(1f), "the ruby strip must shrink with the text");
            Assert.That(fittedSize.Height, Is.LessThanOrEqualTo(maxHeight + Eps));
            Assert.That(resource.GetTextElements().Any(e => e.RubyText == "かんじ"), Is.True,
                "fitting keeps the annotation");
        });
    }

    [TestCase("<ruby=かんじ>漢字")]
    [TestCase("<ruby>漢字</ruby>")]
    [TestCase("<ruby=>漢字</ruby>")]
    [TestCase("<ruby=''>漢字</ruby>")]
    [TestCase("</ruby>漢字")]
    public void Ruby_MalformedTagsDegradeWithoutCrashing(string text)
    {
        using TextBlock.Resource resource = ToResource(CreateBlock(text, 40));
        Size size = resource.Measure(Size.Infinity);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(resource), Is.EqualTo(new[] { "漢字" }));
            Assert.That(size.Width, Is.GreaterThan(0));
            Assert.That(size.Height, Is.GreaterThan(0));
        });
    }

    [Test]
    public void Ruby_UnclosedTagStillAnnotatesItsBasis()
    {
        float plainHeight = MeasureHeight("漢字", 80);
        using TextBlock.Resource resource = ToResource(CreateBlock("<ruby=かんじ>漢字", 80));

        Assert.Multiple(() =>
        {
            Assert.That(Lines(resource), Is.EqualTo(new[] { "漢字" }));
            Assert.That(resource.GetTextElements().Single().RubyText, Is.EqualTo("かんじ"));
            Assert.That(resource.Measure(Size.Infinity).Height, Is.GreaterThan(plainHeight));
        });
    }

    [Test]
    public void Ruby_NestedTagsDoNotCrashAndSplitAnnotations()
    {
        using TextBlock.Resource resource = ToResource(CreateBlock("<ruby=a>漢<ruby=b>字</ruby></ruby>", 40));
        TextElement[] elements = resource.GetTextElements().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(e => (e.Text, e.RubyText)),
                Is.EqualTo(new[] { ("漢", "a"), ("字", "b") }));
            Assert.That(Lines(resource), Is.EqualTo(new[] { "漢字" }));
        });
    }

    [Test]
    public void Ruby_InsideNoParseStaysLiteral()
    {
        const string text = "<noparse><ruby=かんじ>漢字</ruby></noparse>";
        using TextBlock.Resource resource = ToResource(CreateBlock(text, 40));

        Assert.Multiple(() =>
        {
            Assert.That(string.Concat(Lines(resource)), Is.EqualTo("<ruby=かんじ>漢字</ruby>"));
            Assert.That(resource.GetTextElements().All(e => e.RubyText is null), Is.True);
        });
    }

    [Test]
    public void Ruby_VerticalReservesStripToTheRightOfTheBasis()
    {
        TextBlock plain = CreateBlock("漢字です", 80);
        plain.WritingMode.Value = WritingMode.VerticalRl;
        using TextBlock.Resource plainResource = ToResource(plain);
        var plainLayout = plainResource.GetVerticalLayout();

        TextBlock ruby = CreateBlock("<ruby=かんじ>漢字</ruby>です", 80);
        ruby.WritingMode.Value = WritingMode.VerticalRl;
        using TextBlock.Resource rubyResource = ToResource(ruby);
        var rubyLayout = rubyResource.GetVerticalLayout();

        Assert.Multiple(() =>
        {
            Assert.That(rubyLayout.Columns, Has.Count.EqualTo(1));
            Assert.That(rubyLayout.Columns[0].BaseWidth, Is.EqualTo(plainLayout.Columns[0].BaseWidth).Within(Eps),
                "the basis strip is unchanged");
            Assert.That(rubyLayout.Columns[0].Width, Is.GreaterThan(rubyLayout.Columns[0].BaseWidth),
                "a ruby strip is reserved to the right of the basis");
            Assert.That(rubyLayout.Columns[0].Runs[0].Lateral, Is.LessThan(0),
                "basis runs shift left to make room for the strip");
            Assert.That(rubyLayout.Size.Width, Is.EqualTo(rubyLayout.Columns[0].Width).Within(Eps));
            Assert.That(rubyLayout.Size.Height, Is.EqualTo(plainLayout.Size.Height).Within(Eps),
                "vertical ruby does not stretch the column height for a short annotation");
        });
    }

    [Test]
    public void Ruby_VerticalRendersInkInTheStripToTheRightOfTheBasis()
    {
        const string text = "<ruby=かんじ>漢字</ruby>";
        TextBlock block = CreateBlock(text, 80);
        block.WritingMode.Value = WritingMode.VerticalRl;
        using TextBlock.Resource resource = ToResource(block);
        var column = resource.GetVerticalLayout().Columns.Single();
        float rubyStrip = column.Width - column.BaseWidth;
        float basisStripRight = column.BaseWidth;
        // The single column starts at the measured box's left edge (Left/Top alignment in the
        // render helper), its basis strip occupies the left part and the ruby strip the right.
        float basisRightEdge = basisStripRight;

        List<(int X, int Y)> points = RenderDarkPoints(text, 80, vertical: true);
        int inkRightOfBasis = points.Count(point => point.X > basisRightEdge + 2);
        int inkInBasis = points.Count(point => point.X <= basisRightEdge + 2);

        Assert.Multiple(() =>
        {
            Assert.That(rubyStrip, Is.GreaterThan(0), "precondition: a ruby strip was reserved");
            Assert.That(inkRightOfBasis, Is.GreaterThan(20),
                "the annotation draws ink in the strip reserved to the right of the basis column");
            Assert.That(inkInBasis, Is.GreaterThan(20), "the basis column itself also drew");
        });
    }

    [Test]
    public void Ruby_WithLineHeight_StacksStripInsideTheMultipliedLine()
    {
        float plainNatural = MeasureHeight("漢字", 80);
        TextBlock block = CreateBlock("<ruby=かんじ>漢字</ruby>", 80);
        block.LineHeight.Value = 1.5f;
        using TextBlock.Resource resource = ToResource(block);
        float height = resource.Measure(Size.Infinity).Height;

        Assert.That(height, Is.GreaterThan(plainNatural * 1.5f),
            "the ruby strip is added on top of the multiplied basis height");
        Assert.That(height, Is.LessThan(plainNatural * 1.5f + plainNatural),
            "the strip stays within roughly one natural line");
    }

    private static void AssertRubyTag(string tag, string expected)
    {
        Assert.That(FormattedTextParser.TryParseTag(new StringSpan(tag, 0, tag.Length), out var info), Is.True, tag);
        Assert.Multiple(() =>
        {
            Assert.That(info.Type, Is.EqualTo(FormattedTextParser.TagType.Ruby));
            Assert.That(info.TryGetRuby(out string? ruby), Is.True);
            Assert.That(ruby, Is.EqualTo(expected));
        });
    }

    private static float InkTopRow(int[] rows) => rows.Length == 0 ? float.PositiveInfinity : rows.Min();

    // Renders the text black on white at the top-left and returns the device row of every dark pixel.
    private static int[] RenderDarkRows(string text, float size, out int width, bool split = false)
    {
        List<(int X, int Y)> points = RenderDarkPoints(text, size, split, vertical: false);
        width = 400;
        return points.Select(point => point.Y).ToArray();
    }

    private static List<(int X, int Y)> RenderDarkPoints(string text, float size, bool split = false, bool vertical = false)
    {
        TextBlock block = CreateBlock(text, size);
        block.AlignmentX.Value = AlignmentX.Left;
        block.AlignmentY.Value = AlignmentY.Top;
        if (split)
            block.SplitByCharacters.Value = true;
        if (vertical)
            block.WritingMode.Value = WritingMode.VerticalRl;
        using TextBlock.Resource resource = ToResource(block);

        using var node = new DrawableRenderNode(resource);
        using (var context = new GraphicsContext2D(node, new Size(400, 300)))
        {
            context.Clear(Colors.White);
            resource.Render(context);
        }

        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 400, 300),
            CacheOptions = RenderCacheOptions.Disabled,
        });
        using RenderNodeRasterization rasterization = renderer.Rasterize();
        Assert.That(rasterization.IsEmpty, Is.False, "the text rendered something");

        using var bitmap = rasterization.Bitmap!.Convert(
            BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        var points = new List<(int X, int Y)>();
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.SKBitmap.GetPixel(x, y).Red < 128)
                    points.Add((x, y));
            }
        }

        return points;
    }

    private static void ConfigureWrap(TextBlock block, float maxWidth, TextWrapping wrapping)
    {
        block.MaxWidth.Value = maxWidth;
        block.TextWrapping.Value = wrapping;
    }

    private static float MeasureHeight(string text, float size)
    {
        using TextBlock.Resource resource = ToResource(CreateBlock(text, size));
        return resource.Measure(Size.Infinity).Height;
    }

    private static float MeasureWidth(string text, float size)
    {
        using TextBlock.Resource resource = ToResource(CreateBlock(text, size));
        return resource.Measure(Size.Infinity).Width;
    }

    private static float MeasureWrappedHeight(string text, float size, float maxWidth)
    {
        TextBlock block = CreateBlock(text, size);
        ConfigureWrap(block, maxWidth, TextWrapping.Wrap);
        using TextBlock.Resource resource = ToResource(block);
        return resource.Measure(Size.Infinity).Height;
    }

    private static List<string> Lines(TextBlock.Resource resource)
    {
        var lines = new List<string>();
        foreach (Span<FormattedText> line in resource.GetTextElements().Lines)
        {
            var text = new StringBuilder();
            foreach (FormattedText item in line)
                text.Append(item.Text.AsSpan());
            lines.Add(text.ToString());
        }

        return lines;
    }

    private static TextBlock.Resource ToResource(TextBlock block, MediaTime? time = null)
        => block.ToResource(new CompositionContext(time ?? MediaTime.Zero) { Fonts = TestFonts.Manager });

    private static TextBlock CreateBlock(string text, float size)
    {
        Typeface typeface = TypefaceProvider.Typeface();
        var block = new TextBlock();
        block.FontFamily.Value = typeface.FontFamily;
        block.FontStyle.Value = typeface.Style;
        block.FontWeight.Value = typeface.Weight;
        block.Size.Value = size;
        block.Fill.Value = Brushes.Black;
        block.Spacing.Value = 0;
        block.Text.Value = text;
        return block;
    }
}
