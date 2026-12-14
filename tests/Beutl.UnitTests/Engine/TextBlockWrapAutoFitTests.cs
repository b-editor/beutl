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

// Covers beutl-note#536: TextBlock MaxWidth/TextWrapping word and character wrapping and
// AutoFit shrink-to-fit against MaxWidth/MaxHeight/MaxLines. Defaults must lay out exactly
// as before this feature existed.
[TestFixture]
public class TextBlockWrapAutoFitTests
{
    private const float Eps = 0.05f;

    [SetUp]
    public void Setup()
    {
        _ = TypefaceProvider.Typeface();
    }

    [Test]
    public void Defaults_AreUnboundedAndNeverWrapOrFit()
    {
        TextBlock block = CreateBlock("Hello world, this is a fairly long line of text", 40);

        using TextBlock.Resource resource = ToResource(block);

        Assert.Multiple(() =>
        {
            Assert.That(resource.MaxWidth, Is.EqualTo(0f));
            Assert.That(resource.MaxHeight, Is.EqualTo(0f));
            Assert.That(resource.MaxLines, Is.EqualTo(0));
            Assert.That(resource.TextWrapping, Is.EqualTo(TextWrapping.NoWrap));
            Assert.That(resource.AutoFit, Is.EqualTo(TextAutoFit.None));
            Assert.That(resource.EffectiveScale, Is.EqualTo(1f));
            Assert.That(Lines(resource), Is.EqualTo(new[] { "Hello world, this is a fairly long line of text" }));
        });
    }

    [Test]
    public void Defaults_ProduceIdenticalLayoutToExplicitDefaults()
    {
        const string text = "Hello <b>bold</b> world\nsecond line here";
        TextBlock plain = CreateBlock(text, 40);
        TextBlock explicitDefaults = CreateBlock(text, 40);
        ConfigureWrap(explicitDefaults, maxWidth: 0, TextWrapping.NoWrap);
        explicitDefaults.MaxHeight.Value = 0;
        explicitDefaults.MaxLines.Value = 0;
        explicitDefaults.AutoFit.Value = TextAutoFit.None;

        using TextBlock.Resource plainResource = ToResource(plain);
        using TextBlock.Resource explicitResource = ToResource(explicitDefaults);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(explicitResource), Is.EqualTo(Lines(plainResource)));
            Assert.That(explicitResource.Measure(Size.Infinity), Is.EqualTo(plainResource.Measure(Size.Infinity)));
            Assert.That(explicitResource.EffectiveScale, Is.EqualTo(1f));
        });
    }

    [Test]
    public void MaxWidth_AloneWithoutWrappingOrFit_DoesNotChangeLayout()
    {
        const string text = "Hello world this is text";
        TextBlock block = CreateBlock(text, 40);
        block.MaxWidth.Value = 10;

        using TextBlock.Resource resource = ToResource(block);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(resource), Is.EqualTo(new[] { text }));
            Assert.That(resource.Measure(Size.Infinity).Width, Is.GreaterThan(10));
            Assert.That(resource.EffectiveScale, Is.EqualTo(1f));
        });
    }

    [Test]
    public void Wrap_BreaksEnglishTextAtSpacesWithinMaxWidth()
    {
        const string text = "the quick brown fox jumps over the lazy dog";
        float natural = MeasureNaturalWidth(text, 40);
        TextBlock block = CreateBlock(text, 40);
        ConfigureWrap(block, natural * 0.45f, TextWrapping.Wrap);

        using TextBlock.Resource resource = ToResource(block);
        List<string> lines = Lines(resource);

        Assert.Multiple(() =>
        {
            Assert.That(lines.Count, Is.GreaterThan(1));
            Assert.That(string.Join(" ", lines), Is.EqualTo(text), "no words are lost or reordered");
            Assert.That(lines, Has.All.Matches<string>(line => line!.Length > 0 && line == line.Trim()));
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(block.MaxWidth.Value + Eps));
        });
    }

    [Test]
    public void Wrap_BreaksCjkTextByCharacterWithinMaxWidth()
    {
        const string text = "吾輩は猫である名前はまだ無い";
        TextBlock block = CreateBlock(text, 100);
        ConfigureWrap(block, 350, TextWrapping.Wrap);

        using TextBlock.Resource resource = ToResource(block);
        List<string> lines = Lines(resource);

        Assert.Multiple(() =>
        {
            Assert.That(lines.Count, Is.GreaterThan(1));
            Assert.That(string.Concat(lines), Is.EqualTo(text));
            Assert.That(lines, Has.All.Matches<string>(line => line!.Length <= 4 && line.Length >= 2));
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(350 + Eps));
        });
    }

    [Test]
    public void CharacterWrap_FillsLinesByCharacter()
    {
        const string text = "abcdefghijklmnopqrst";
        float natural = MeasureNaturalWidth(text, 40);
        TextBlock block = CreateBlock(text, 40);
        ConfigureWrap(block, natural * 0.3f, TextWrapping.CharacterWrap);

        using TextBlock.Resource resource = ToResource(block);
        List<string> lines = Lines(resource);

        Assert.Multiple(() =>
        {
            Assert.That(lines.Count, Is.GreaterThan(2));
            Assert.That(string.Concat(lines), Is.EqualTo(text));
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(block.MaxWidth.Value + Eps));
        });
    }

    [Test]
    public void WrapWithOverflow_KeepsLongWordWholeWhileWrapBreaksIt()
    {
        const string text = "abc supercalifragilisticexpialidocious xyz";
        float natural = MeasureNaturalWidth(text, 40);
        float maxWidth = natural * 0.35f;

        TextBlock overflowing = CreateBlock(text, 40);
        ConfigureWrap(overflowing, maxWidth, TextWrapping.WrapWithOverflow);
        using TextBlock.Resource overflowResource = ToResource(overflowing);
        List<string> overflowLines = Lines(overflowResource);

        TextBlock breaking = CreateBlock(text, 40);
        ConfigureWrap(breaking, maxWidth, TextWrapping.Wrap);
        using TextBlock.Resource breakResource = ToResource(breaking);
        List<string> breakLines = Lines(breakResource);

        Assert.Multiple(() =>
        {
            Assert.That(overflowLines, Does.Contain("supercalifragilisticexpialidocious"));
            Assert.That(string.Join(" ", overflowLines), Is.EqualTo(text));
            Assert.That(breakLines, Does.Not.Contain("supercalifragilisticexpialidocious"));
            Assert.That(string.Concat(breakLines).Replace(" ", ""), Is.EqualTo(text.Replace(" ", "")));
            Assert.That(breakResource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(maxWidth + Eps));
        });
    }

    [Test]
    public void Wrap_PreservesExplicitBreaksAndRichTextAcrossWrappedLines()
    {
        const string text = "<b>Hello</b> <size=30>wide</size> brave new world\nsecond <#ff0000>red</#> line stays";
        TextBlock block = CreateBlock(text, 40);
        ConfigureWrap(block, 220, TextWrapping.Wrap);

        using TextBlock.Resource resource = ToResource(block);
        List<string> lines = Lines(resource);
        TextElement[] elements = resource.GetTextElements().ToArray();

        int secondParagraph = lines.FindIndex(line => line.StartsWith("second"));
        Assert.Multiple(() =>
        {
            Assert.That(lines.Count, Is.GreaterThan(2), "both paragraphs wrap at this width");
            Assert.That(secondParagraph, Is.GreaterThan(1), "the first paragraph wrapped onto multiple lines before the explicit break");
            Assert.That(string.Join(" ", lines.Take(secondParagraph)), Is.EqualTo("Hello wide brave new world"));
            Assert.That(string.Join(" ", lines.Skip(secondParagraph)), Is.EqualTo("second red line stays"));
            Assert.That(elements.Any(e => e.Text.Contains("Hello") && e.FontWeight == FontWeight.Bold), Is.True, "bold run survives wrapping");
            Assert.That(elements.Any(e => e.Text.Contains("wide") && e.Size == 30f), Is.True, "size run survives wrapping");
            Assert.That(elements.Any(e => e.Text.Contains("red") && (e.Brush as SolidColorBrush.Resource)?.Color == Colors.Red), Is.True, "color run survives wrapping");
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(220 + Eps));
        });
    }

    [Test]
    public void Wrap_WithSplitByCharacters_ReportsWrappedLines()
    {
        const string text = "the quick brown fox jumps over";
        float natural = MeasureNaturalWidth(text, 40);
        TextBlock block = CreateBlock(text, 40);
        ConfigureWrap(block, natural * 0.4f, TextWrapping.Wrap);
        block.SplitByCharacters.Value = true;

        using TextBlock.Resource resource = ToResource(block);

        Assert.Multiple(() =>
        {
            Assert.That(resource.GetTextPartLayout().Counts.Lines, Is.GreaterThan(1));
            Assert.That(resource.GetTextPartLayout().Counts.Lines, Is.EqualTo(Lines(resource).Count));
            Assert.That(resource.GetTextPartLayout().Counts.Characters, Is.GreaterThan(0));
        });
    }

    [Test]
    public void AutoFit_ShrinksWrappedTextToWidthAndHeight()
    {
        const string text = "Hello world this is a long subtitle that must stay inside its box";
        TextBlock wrapOnly = CreateBlock(text, 100);
        ConfigureWrap(wrapOnly, 320, TextWrapping.Wrap);
        using TextBlock.Resource wrapResource = ToResource(wrapOnly);
        Size wrappedSize = wrapResource.Measure(Size.Infinity);
        float maxHeight = wrappedSize.Height * 0.6f;

        TextBlock fitted = CreateBlock(text, 100);
        ConfigureWrap(fitted, 320, TextWrapping.Wrap);
        fitted.MaxHeight.Value = maxHeight;
        fitted.AutoFit.Value = TextAutoFit.ShrinkToFit;
        using TextBlock.Resource resource = ToResource(fitted);
        Size fittedSize = resource.Measure(Size.Infinity);

        Assert.Multiple(() =>
        {
            Assert.That(resource.EffectiveScale, Is.LessThan(1f), "the text had to shrink");
            Assert.That(resource.EffectiveScale, Is.GreaterThan(0f));
            Assert.That(fittedSize.Width, Is.LessThanOrEqualTo(320 + Eps));
            Assert.That(fittedSize.Height, Is.LessThanOrEqualTo(maxHeight + Eps));
            Assert.That(fittedSize.Height, Is.LessThan(wrappedSize.Height));
            Assert.That(string.Join(" ", Lines(resource)), Is.EqualTo(text), "fitting keeps every word");
        });
    }

    [Test]
    public void AutoFit_FitsWithinMaxLines()
    {
        const string text = "one two three four five six seven eight nine ten eleven twelve";
        TextBlock wrapOnly = CreateBlock(text, 60);
        ConfigureWrap(wrapOnly, 260, TextWrapping.Wrap);
        using TextBlock.Resource wrapResource = ToResource(wrapOnly);
        Assert.That(Lines(wrapResource).Count, Is.GreaterThan(2), "precondition: wrapping alone needs more than two lines");

        TextBlock fitted = CreateBlock(text, 60);
        ConfigureWrap(fitted, 260, TextWrapping.Wrap);
        fitted.MaxLines.Value = 2;
        fitted.AutoFit.Value = TextAutoFit.ShrinkToFit;
        using TextBlock.Resource resource = ToResource(fitted);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(resource).Count, Is.LessThanOrEqualTo(2));
            Assert.That(resource.EffectiveScale, Is.LessThan(1f));
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(260 + Eps));
            Assert.That(string.Join(" ", Lines(resource)), Is.EqualTo(text));
        });
    }

    [Test]
    public void AutoFit_WithoutWrapping_ShrinksSingleLineToMaxWidth()
    {
        const string text = "a single subtitle line";
        float natural = MeasureNaturalWidth(text, 100);
        float maxWidth = natural * 0.5f;

        TextBlock fitted = CreateBlock(text, 100);
        fitted.MaxWidth.Value = maxWidth;
        fitted.AutoFit.Value = TextAutoFit.ShrinkToFit;
        using TextBlock.Resource resource = ToResource(fitted);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(resource), Is.EqualTo(new[] { text }), "NoWrap keeps one line per paragraph");
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(maxWidth + Eps));
            Assert.That(resource.EffectiveScale, Is.EqualTo(0.5f).Within(0.02f));
            Assert.That(resource.GetTextElements().Single().Size, Is.EqualTo(100f * resource.EffectiveScale).Within(0.01f));
        });
    }

    [Test]
    public void AutoFit_KeepsSizeWhenTextAlreadyFits()
    {
        const string text = "short text";
        TextBlock block = CreateBlock(text, 40);
        ConfigureWrap(block, 10000, TextWrapping.Wrap);
        block.MaxHeight.Value = 10000;
        block.MaxLines.Value = 10;
        block.AutoFit.Value = TextAutoFit.ShrinkToFit;

        using TextBlock.Resource resource = ToResource(block);

        Assert.Multiple(() =>
        {
            Assert.That(resource.EffectiveScale, Is.EqualTo(1f));
            Assert.That(Lines(resource), Is.EqualTo(new[] { text }));
        });
    }

    [Test]
    public void AutoFit_ScalesRichTextSizesProportionally()
    {
        const string text = "<size=100>big</size> <size=50>small</size> tail words follow here";
        float natural = MeasureNaturalWidth(text, 100);
        TextBlock fitted = CreateBlock(text, 100);
        fitted.MaxWidth.Value = natural * 0.4f;
        fitted.AutoFit.Value = TextAutoFit.ShrinkToFit;

        using TextBlock.Resource resource = ToResource(fitted);
        TextElement[] elements = resource.GetTextElements().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(resource.EffectiveScale, Is.LessThan(1f));
            Assert.That(elements.Any(e => e.Text.Contains("big") && e.Size == 100f * resource.EffectiveScale), Is.True);
            Assert.That(elements.Any(e => e.Text.Contains("small") && e.Size == 50f * resource.EffectiveScale), Is.True);
            Assert.That(resource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(natural * 0.4f + Eps));
        });
    }

    [Test]
    public void MaxWidth_IsAnimatableAndRewraps()
    {
        const string text = "the quick brown fox jumps over the lazy dog";
        TextBlock block = CreateBlock(text, 40);
        block.TextWrapping.Value = TextWrapping.Wrap;
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 100000f },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = 180f },
            Easing = { Value = new LinearEasing() },
        });
        block.MaxWidth.SetKeyFrameAnimation(animation);

        using TextBlock.Resource atStart = ToResource(block, MediaTime.Zero);
        using TextBlock.Resource atEnd = ToResource(block, MediaTime.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(atStart.MaxWidth, Is.EqualTo(100000f).Within(0.01f));
            Assert.That(Lines(atStart), Is.EqualTo(new[] { text }));
            Assert.That(atEnd.MaxWidth, Is.EqualTo(180f).Within(0.01f));
            Assert.That(Lines(atEnd).Count, Is.GreaterThan(1));
            Assert.That(atEnd.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(180 + Eps));
        });
    }

    [Test]
    public void WrappedAndFittedText_Renders()
    {
        TextBlock block = CreateBlock("<b>Hello</b> brave new wrapped world\n吾輩は猫である", 60);
        ConfigureWrap(block, 300, TextWrapping.Wrap);
        block.MaxHeight.Value = 90;
        block.AutoFit.Value = TextAutoFit.ShrinkToFit;
        using TextBlock.Resource resource = ToResource(block);

        using var node = new DrawableRenderNode(resource);
        using (var context = new GraphicsContext2D(node, new Size(800, 600)))
        {
            context.Clear(Colors.White);
            resource.Render(context);
        }

        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 800, 600),
            CacheOptions = RenderCacheOptions.Disabled,
        });
        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.That(rasterization.IsEmpty, Is.False);
    }

    [Test]
    public void WrapProperties_RoundTripThroughCoreSerializer()
    {
        TextBlock block = CreateBlock("Text", 40);
        block.MaxWidth.Value = 320;
        block.MaxHeight.Value = 120;
        block.MaxLines.Value = 3;
        block.TextWrapping.Value = TextWrapping.Wrap;
        block.AutoFit.Value = TextAutoFit.ShrinkToFit;

        var json = CoreSerializer.SerializeToJsonObject(block);
        var restored = (TextBlock)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextBlock));

        Assert.Multiple(() =>
        {
            Assert.That(restored.MaxWidth.Value, Is.EqualTo(320f));
            Assert.That(restored.MaxHeight.Value, Is.EqualTo(120f));
            Assert.That(restored.MaxLines.Value, Is.EqualTo(3));
            Assert.That(restored.TextWrapping.Value, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(restored.AutoFit.Value, Is.EqualTo(TextAutoFit.ShrinkToFit));
        });
    }

    [TestCase(TextWrapping.Wrap)]
    [TestCase(TextWrapping.CharacterWrap)]
    [TestCase(TextWrapping.WrapWithOverflow)]
    public void WrapProperties_OlderTextWithoutThemDefaultsToUnbounded(TextWrapping mode)
    {
        TextBlock block = CreateBlock("Text", 40);
        block.MaxWidth.Value = 320;
        block.MaxHeight.Value = 120;
        block.MaxLines.Value = 3;
        block.TextWrapping.Value = mode;
        block.AutoFit.Value = TextAutoFit.ShrinkToFit;

        var json = CoreSerializer.SerializeToJsonObject(block);
        json.Remove(nameof(TextBlock.MaxWidth));
        json.Remove(nameof(TextBlock.MaxHeight));
        json.Remove(nameof(TextBlock.MaxLines));
        json.Remove(nameof(TextBlock.TextWrapping));
        json.Remove(nameof(TextBlock.AutoFit));

        var restored = (TextBlock)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextBlock));

        Assert.Multiple(() =>
        {
            Assert.That(restored.MaxWidth.Value, Is.EqualTo(0f));
            Assert.That(restored.MaxHeight.Value, Is.EqualTo(0f));
            Assert.That(restored.MaxLines.Value, Is.EqualTo(0));
            Assert.That(restored.TextWrapping.Value, Is.EqualTo(TextWrapping.NoWrap));
            Assert.That(restored.AutoFit.Value, Is.EqualTo(TextAutoFit.None));
        });
    }

    [Test]
    public void TextNode_ExposesWrapAndFitInputs()
    {
        var node = new TextNode();

        bool HasPort<T>(string propertyName) =>
            node.Items.OfType<InputPort<T>>().Any(port => port.Name.Value == propertyName);

        Assert.Multiple(() =>
        {
            Assert.That(HasPort<float>(nameof(TextBlock.MaxWidth)), Is.True, "MaxWidth input");
            Assert.That(HasPort<float>(nameof(TextBlock.MaxHeight)), Is.True, "MaxHeight input");
            Assert.That(HasPort<int>(nameof(TextBlock.MaxLines)), Is.True, "MaxLines input");
            Assert.That(HasPort<TextWrapping>(nameof(TextBlock.TextWrapping)), Is.True, "TextWrapping input");
            Assert.That(HasPort<TextAutoFit>(nameof(TextBlock.AutoFit)), Is.True, "AutoFit input");
        });
    }

    [Test]
    public void TextNode_WrapValuesEvaluateIntoTheTextResource()
    {
        var node = new TextNode();
        node.Object.Value.Text.Value = "the quick brown fox jumps over";
        node.Object.Value.Size.Value = 40;
        var widthInput = node.Items.OfType<InputPort<float>>()
            .Single(port => port.Name.Value == nameof(TextBlock.MaxWidth));
        var wrappingInput = node.Items.OfType<InputPort<TextWrapping>>().Single();
        widthInput.Property!.SetValue(180f);
        wrappingInput.Property!.SetValue(TextWrapping.Wrap);

        var graph = new GraphModel();
        graph.Nodes.Add(node);
        using var snapshot = new GraphSnapshot();
        snapshot.Build(graph, new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        snapshot.Evaluate(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        var resource = (TextNode.Resource)snapshot.GetResource(snapshot.FindSlotIndex(node))!;
        var textResource = (TextBlock.Resource)resource.Output!.Drawable!.Value.Resource;

        Assert.Multiple(() =>
        {
            Assert.That(textResource.MaxWidth, Is.EqualTo(180f));
            Assert.That(textResource.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(Lines(textResource).Count, Is.GreaterThan(1));
            Assert.That(textResource.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(180 + Eps));
        });
    }

    private static void ConfigureWrap(TextBlock block, float maxWidth, TextWrapping wrapping)
    {
        block.MaxWidth.Value = maxWidth;
        block.TextWrapping.Value = wrapping;
    }

    private static float MeasureNaturalWidth(string text, float size)
    {
        using TextBlock.Resource resource = ToResource(CreateBlock(text, size));
        return resource.Measure(Size.Infinity).Width;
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
