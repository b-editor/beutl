using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine;

// The lines of a text that is kept in a box. A character of Noto Sans JP is one em wide, so 100 at the size used here.
[TestFixture]
public class TextWrappingTests
{
    private const string Sentence = "今日は東京で開かれた新製品の発表会から、いちばん気になった機能を紹介します。";

    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    // The bars are where a line can end. LineBreakTest.txt of Unicode 17 passes as well, which is too large to keep here.
    [TestCase("Hello |brave |new |world")]
    [TestCase("a  |b")]
    [TestCase("well-|known, |(see |below) |and/|or")]
    [TestCase("It |costs |$1,234.50 |or |20% |of |3:30")]
    [TestCase("no\u00A0break")]
    [TestCase("zero\u200B|width")]
    [TestCase("吾|輩|は|猫|で|あ|る。")]
    [TestCase("ニュー|ス|の|キャッ|チ、|「小|さ|いっ|て！？」|と|は…")]
    [TestCase("新|製|品|(第|1|弾)|と|Beutl |2.0|の|話")]
    [TestCase("人々|は|――|と|い|う")]
    [TestCase("안|녕|하|세|요 |세|계")]
    [TestCase("👨\u200D👩\u200D👧|🇯🇵|🇫🇷|👍🏽!")]
    [TestCase("e\u0301te\u0301 |vert")]
    public void ALineEnds_WhereTheWritingSystemAllowsIt(string marked)
    {
        string text = marked.Replace("|", "");
        bool[] breaks = LineBreaker.FindBreaks(text);

        string found = string.Concat(text.Select((character, i) => (breaks[i] ? "|" : "") + character));
        Assert.That(found, Is.EqualTo(marked));
    }

    [Test]
    public void AText_IsWrappedAtTheWidth_AndKeepsItsSize()
    {
        using TextBlock.Resource wrapped = Create(Sentence, TextWrapping.Wrap, width: 1000);
        using TextBlock.Resource byHand = Create("今日は東京で開かれた\n新製品の発表会から、\nいちばん気になった機\n能を紹介します。");

        Assert.Multiple(() =>
        {
            Assert.That(Lines(wrapped), Is.EqualTo(Lines(byHand)));
            Assert.That(wrapped.Measure(Size.Infinity), Is.EqualTo(byHand.Measure(Size.Infinity)));
            Assert.That(wrapped.GetTextElements().Single().Size, Is.EqualTo(100));
        });
    }

    [Test]
    public void TheBlockIsAsWideAsTheBox_SoThatItsLinesAlignInIt()
    {
        using TextBlock.Resource text = Create("今日は東京", TextWrapping.Wrap, width: 1000, alignment: TextAlignment.End);

        Assert.Multiple(() =>
        {
            Assert.That(text.Measure(Size.Infinity).Width, Is.EqualTo(1000));
            Assert.That(text.GetTextPartLayout().Positions.Characters[0].Anchor.X, Is.EqualTo(550).Within(1));
        });
    }

    [Test]
    public void SpacesAtTheEndOfALine_TakeNoRoom()
    {
        using TextBlock.Resource text = Create("HH HH   HH  ", TextWrapping.Wrap, width: 330, font: "Roboto");

        Assert.That(Lines(text), Is.EqualTo(new[] { "HH HH", "HH  " }), "Those at the end of the text are its own.");
    }

    [Test]
    public void AWordLongerThanALine_IsSplitOnALineOfItsOwn_ButShrinksWithTheTextInABox()
    {
        const string Text = "A WWWWWWWWWW B";
        using TextBlock.Resource wrapped = Create(Text, TextWrapping.Wrap, width: 500, font: "Roboto");
        using TextBlock.Resource shrunk = Create(Text, TextWrapping.ShrinkToBox, width: 500, height: 2000, font: "Roboto");

        Assert.Multiple(() =>
        {
            Assert.That(Lines(wrapped), Is.EqualTo(new[] { "A", "WWWWW", "WWWWW", "B" }));
            Assert.That(Lines(shrunk), Has.Some.EqualTo("WWWWWWWWWW"));
            Assert.That(Widths(shrunk).Max(), Is.EqualTo(500).Within(1));
        });
    }

    [TestCase("WWWWW。", "WWWW|W。")]
    [TestCase("WWWWWWWW）。", "WWWWW|WWW）。")]
    [TestCase("「WWWWW", "「WWWW|W")]
    [TestCase("WWWWW\u201D", "WWWW|W\u201D")]
    [TestCase("あーーーーーーーー", "あーーーー|ーーーー")]
    public void ALongWord_IsSplitWhereNoClosingMarkStartsALine_IfThereIsSuchAPlace(string text, string lines)
    {
        // Five letters fit on a line.
        using TextBlock.Resource wrapped = Create(text, TextWrapping.Wrap, width: 500, size: text.Contains('W') ? 105 : 100);

        Assert.That(string.Join('|', Lines(wrapped)), Is.EqualTo(lines));
    }

    [Test]
    public void LineBreaksAndTags_StayInTheirPlace()
    {
        using TextBlock.Resource text = Create("今日は<size=200>東京で</size>開かれた\n<b>新製品</b>の発表会", TextWrapping.Wrap, width: 600);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(text), Is.EqualTo(new[] { "今日は東", "京で開か", "れた", "新製品の発表", "会" }));
            Assert.That(text.GetTextElements().Select(element => (element.Text, element.Size, element.FontWeight)), Is.EqualTo(new[]
            {
                ("今日は", 100f, FontWeight.Regular), ("東\n京で", 200f, FontWeight.Regular),
                ("開か\nれた\n", 100f, FontWeight.Regular), ("新製品", 100f, FontWeight.Bold), ("の発表\n会", 100f, FontWeight.Regular),
            }));
        });
    }

    [Test]
    public void ASingleLine_IsNotWrapped()
    {
        using TextBlock.Resource text = Create("今日は<single-line>東京で\n開かれた</single-line>発表会", TextWrapping.Wrap, width: 500);

        Assert.That(Lines(text), Is.EqualTo(new[] { "今日は", "東京で開かれた", "発表会" }));
    }

    [Test]
    public void ACharacterThatATagStandsIn_IsNotSplit()
    {
        using TextBlock.Resource text = Create("HHe<b>\u0301</b>H", TextWrapping.Wrap, width: 150, font: "Roboto");

        Assert.That(Lines(text), Is.EqualTo(new[] { "HH", "e\u0301H" }));
    }

    [TestCase(1200, 300)]
    [TestCase(1200, 1000)]
    [TestCase(300, 300)]
    [TestCase(1000, 60)]
    public void AText_ShrinksToTheBox_AsLittleAsItHasTo(float width, float height)
    {
        using TextBlock.Resource text = Create(Sentence + "\nHello, world", TextWrapping.ShrinkToBox, width, height);
        float size = text.GetTextElements()[0].Size;

        Assert.That(text.Measure(Size.Infinity).Height, Is.LessThanOrEqualTo(height * 1.001f));
        Assert.That(Widths(text), Is.All.LessThanOrEqualTo(width * 1.001f));
        if (height == 1000)
        {
            Assert.That(size, Is.EqualTo(100), "It never grows.");
            return;
        }

        using TextBlock.Resource larger = Create(Sentence + "\nHello, world", TextWrapping.Wrap, width, height, size: size * 1.01f);
        Assert.That(larger.Measure(Size.Infinity).Height, Is.GreaterThan(height), "Letters that are 1% larger do not fit.");
    }

    [Test]
    public void AText_ShrinksToTheNumberOfLines()
    {
        using TextBlock.Resource two = Create(Sentence, TextWrapping.ShrinkToLines, width: 1600, lines: 2);
        using TextBlock.Resource one = Create(Sentence, TextWrapping.ShrinkToLines, width: 1600, lines: 1);
        using TextBlock.Resource own = Create("今日は\n東京で\n開かれた", TextWrapping.ShrinkToLines, width: 1600, lines: 2);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(two), Has.Length.EqualTo(2));
            Assert.That(Widths(two), Is.All.LessThanOrEqualTo(1601).And.Some.GreaterThan(1590));
            Assert.That(Lines(one), Has.Length.EqualTo(1));
            Assert.That(Widths(one).Single(), Is.EqualTo(1600).Within(1));
            Assert.That(Lines(own), Has.Length.EqualTo(3), "The line breaks of the text count for more.");
            Assert.That(own.GetTextElements()[0].Size, Is.EqualTo(100));
        });
    }

    [Test]
    public void TagsAndSpacing_ShrinkInProportion()
    {
        using TextBlock.Resource text = Create("<cspace=20>今日は</cspace><size=50>東京で</size>", TextWrapping.ShrinkToLines, width: 255, lines: 1);

        Assert.That(text.GetTextElements().Select(element => (MathF.Round(element.Size), MathF.Round(element.Spacing))),
            Is.EqualTo(new[] { (50f, 10f), (25f, 0f) }));
    }

    [Test]
    public void AColumn_EndsAtTheHeight()
    {
        using TextBlock.Resource wrapped = Create(Sentence, TextWrapping.Wrap, height: 1000, mode: WritingMode.VerticalRl);
        using TextBlock.Resource shrunk = Create(Sentence + "ABC", TextWrapping.ShrinkToBox, width: 300, height: 1000, mode: WritingMode.VerticalRl);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(wrapped), Is.EqualTo(new[] { "今日は東京で開かれた", "新製品の発表会から、", "いちばん気になった機", "能を紹介します。" }));
            Assert.That(wrapped.GetVerticalLayout().Columns, Has.Count.EqualTo(4));
            Assert.That(wrapped.Measure(Size.Infinity).Height, Is.EqualTo(1000));
            Assert.That(shrunk.Measure(Size.Infinity).Width, Is.LessThanOrEqualTo(300.3f).And.GreaterThan(200));
            Assert.That(shrunk.GetVerticalLayout().Columns.Select(column => column.Height), Is.All.LessThanOrEqualTo(1001));
        });
    }

    [Test]
    public void ABlankLine_StaysAndCountsAsAColumn()
    {
        using TextBlock.Resource row = Create("今日は東京\n\n発表会", TextWrapping.Wrap, width: 300);
        using TextBlock.Resource column = Create("今日は東京\n\n発表会\n", TextWrapping.Wrap, height: 300, mode: WritingMode.VerticalRl);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(row), Is.EqualTo(new[] { "今日は", "東京", "", "発表会" }));
            Assert.That(column.GetVerticalLayout().Columns.Select(item => item.Runs.Count), Is.EqualTo(new[] { 1, 1, 0, 1, 0 }));
        });
    }

    [TestCase("<size=200>あ</size><size=20>\n\n</size><size=200>い</size>")]
    [TestCase("<size=20>あ</size><size=200>\n</size><size=20>い\n</size>")]
    public void ABlankColumn_KeepsTheSizeOfItsLineBreak(string text)
    {
        using TextBlock.Resource natural = Create(text, mode: WritingMode.VerticalRl);
        using TextBlock.Resource shrunk = Create(text, TextWrapping.ShrinkToBox, width: 100, mode: WritingMode.VerticalRl);
        float[] widths = [.. natural.GetVerticalLayout().Columns.Select(column => column.Width)];

        Assert.Multiple(() =>
        {
            Assert.That(shrunk.Measure(Size.Infinity).Width, Is.EqualTo(100).Within(0.1f));
            Assert.That(shrunk.GetVerticalLayout().Columns.Select(column => column.Width),
                Is.EqualTo(widths.Select(width => width * 100 / widths.Sum())).Within(0.1f));
        });
    }

    [Test]
    public void AMovingWidth_LaysTheTextOutAgain_OnlyWhenItsLinesChange()
    {
        TextBlock block = CreateBlock(Sentence, TextWrapping.Wrap, width: 1000);
        CompositionContext context = Context();
        using TextBlock.Resource text = block.ToResource(context);
        TextElements elements = text.GetTextElements();

        block.BoxWidth.Value = 1050;
        Reconcile();
        Assert.That(text.GetTextElements(), Is.SameAs(elements));
        Assert.That(text.Measure(Size.Infinity).Width, Is.EqualTo(1050));

        block.BoxWidth.Value = 1100;
        Reconcile();
        Assert.That(Lines(text)[0], Is.EqualTo("今日は東京で開かれた新"));

        block.WritingMode.Value = WritingMode.VerticalRl;
        block.BoxHeight.Value = 300;
        Reconcile();
        Assert.That(Lines(text)[0], Is.EqualTo("今日は"));

        block.Wrapping.Value = TextWrapping.None;
        Reconcile();
        Assert.That(Lines(text), Is.EqualTo(new[] { Sentence }));

        void Reconcile()
        {
            bool updateOnly = false;
            text.Reconcile(block, context, ref updateOnly);
        }
    }

    [Test]
    public void ATextThatIsTurnedWhileItIsNotWrapped_IsMeasuredAgain()
    {
        // A blank line has a width in columns and no height in rows.
        TextBlock block = CreateBlock("今日は\n\n東京", TextWrapping.ShrinkToBox, width: 100, height: 100, mode: WritingMode.VerticalRl);
        CompositionContext context = Context();
        using TextBlock.Resource text = block.ToResource(context);
        text.GetTextElements();

        block.Wrapping.Value = TextWrapping.None;
        block.WritingMode.Value = WritingMode.HorizontalTb;
        Reconcile();
        block.Wrapping.Value = TextWrapping.ShrinkToBox;
        Reconcile();

        using TextBlock.Resource fresh = block.ToResource(context);
        Assert.That(text.ShrinkScale, Is.EqualTo(fresh.ShrinkScale));

        void Reconcile()
        {
            bool updateOnly = false;
            text.Reconcile(block, context, ref updateOnly);
            text.GetTextElements();
        }
    }

    [Test]
    public void EachLineCounts_WhenTheTextIsSplitByCharacters()
    {
        TextBlock block = CreateBlock(Sentence, TextWrapping.Wrap, width: 1000);
        block.SplitByCharacters.Value = true;
        using TextBlock.Resource text = block.ToResource(Context());

        TextPartLayout parts = text.GetTextPartLayout();
        Assert.Multiple(() =>
        {
            Assert.That(parts.Counts.Lines, Is.EqualTo(4));
            Assert.That(parts.Counts.Characters, Is.EqualTo(Sentence.Length));
        });
    }

    [Test]
    public void AnEmptyText_AndABoxWithoutALength_AreNoProblem()
    {
        using TextBlock.Resource empty = Create("", TextWrapping.ShrinkToBox);
        using TextBlock.Resource breaks = Create("<single-line>\n</single-line>", TextWrapping.ShrinkToLines);
        using TextBlock.Resource zero = Create(Sentence, TextWrapping.ShrinkToBox, size: 0);
        using TextBlock.Resource zeroWithoutBox = Create(Sentence, size: 0);
        TextBlock endless = CreateBlock(Sentence, TextWrapping.Wrap);
        endless.BoxWidth.Value = float.NaN;
        using TextBlock.Resource open = endless.ToResource(Context());

        Assert.Multiple(() =>
        {
            Assert.That(empty.Measure(Size.Infinity).Height, Is.Zero);
            Assert.That(breaks.Measure(Size.Infinity).Height, Is.Zero);
            Assert.That(zero.Measure(Size.Infinity).Height, Is.EqualTo(zeroWithoutBox.Measure(Size.Infinity).Height));
            Assert.That(Lines(open), Is.EqualTo(new[] { Sentence }));
        });
    }

    [Test]
    public void TheBox_IsSavedAndLoaded_AndAnOlderTextHasNone()
    {
        TextBlock block = CreateBlock(Sentence, TextWrapping.ShrinkToLines, width: 640, lines: 3);
        var restored = (TextBlock)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(block), typeof(TextBlock));

        Assert.Multiple(() =>
        {
            Assert.That((restored.Wrapping.Value, restored.BoxWidth.Value, restored.MaxLines.Value), Is.EqualTo((TextWrapping.ShrinkToLines, 640f, 3)));
            Assert.That(new TextBlock().Wrapping.Value, Is.EqualTo(TextWrapping.None));
        });
    }

    [Test]
    public void TheTextNode_HasInputsForTheBox()
    {
        var node = new TextNode();
        node.Object.Value.Text.Value = Sentence;
        node.Items.OfType<InputPort<TextWrapping>>().Single().Property!.SetValue(TextWrapping.ShrinkToLines);
        node.Items.OfType<InputPort<int>>().Single().Property!.SetValue(3);

        Assert.Multiple(() =>
        {
            Assert.That(node.Object.Value.Wrapping.Value, Is.EqualTo(TextWrapping.ShrinkToLines));
            Assert.That(node.Object.Value.MaxLines.Value, Is.EqualTo(3));
        });
    }

    private static TextBlock CreateBlock(string text, TextWrapping wrapping = TextWrapping.None, float width = 1000, float height = 1000,
        int lines = 2, float size = 100, string font = "Noto Sans JP", WritingMode mode = WritingMode.HorizontalTb,
        TextAlignment alignment = TextAlignment.Start) => new()
        {
            Text = { Value = text },
            FontFamily = { Value = new FontFamily(font) },
            Size = { Value = size },
            WritingMode = { Value = mode },
            TextAlignment = { Value = alignment },
            Wrapping = { Value = wrapping },
            BoxWidth = { Value = width },
            BoxHeight = { Value = height },
            MaxLines = { Value = lines },
        };

    private static TextBlock.Resource Create(string text, TextWrapping wrapping = TextWrapping.None, float width = 1000, float height = 1000,
        int lines = 2, float size = 100, string font = "Noto Sans JP", WritingMode mode = WritingMode.HorizontalTb,
        TextAlignment alignment = TextAlignment.Start)
        => CreateBlock(text, wrapping, width, height, lines, size, font, mode, alignment).ToResource(Context());

    private static CompositionContext Context() => new(MediaTime.Zero) { Fonts = TestFonts.Manager };

    private static string[] Lines(TextBlock.Resource text)
    {
        var lines = new List<string>();
        foreach (Span<FormattedText> line in text.GetTextElements().Lines)
            lines.Add(string.Concat(line.ToArray().Select(part => part.Text.ToString())));
        return [.. lines];
    }

    private static float[] Widths(TextBlock.Resource text)
    {
        var widths = new List<float>();
        foreach (Span<FormattedText> line in text.GetTextElements().Lines)
            widths.Add(TextBlock.MeasureLine(line).Width);
        return [.. widths];
    }
}
