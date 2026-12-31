using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using static Beutl.UnitTests.Engine.TextSpacingTests;

namespace Beutl.UnitTests.Engine;

public class TextRubyTests
{
    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    // Noto Sans JP reaches 1.16 of its size above the baseline, and a reading 1.38.
    private const float Room = 22;

    [Test]
    public void AReading_StandsOverTheMiddleOfItsBase()
    {
        using TextBlock.Resource text = Create("新製品の<ruby=はっぴょうかい>発表会</ruby>から").ToResource(Context());
        List<TextLineLayout.Run> runs = text.GetLayout().Lines.Single().Runs;

        Assert.Multiple(() =>
        {
            Assert.That(runs.Select(run => run.Text.Text.ToString()), Is.EqualTo(new[] { "新製品の", "発表会", "はっぴょうかい", "から" }));
            Assert.That(runs.Select(run => run.Offset), Is.EqualTo(new[] { 0f, 400f, 375f, 700f }).Within(0.1));
            Assert.That(runs.Select(run => run.Scale), Is.EqualTo(new[] { 1f, 1f, 0.5f, 1f }));
            Assert.That(runs[2].Shift, Is.EqualTo(94).Within(0.01));
            Assert.That(text.GetLayout().Size.Width, Is.EqualTo(900).Within(0.1));
            Assert.That(text.GetLayout().Size.Height, Is.EqualTo(144.8 + Room).Within(0.1));
        });
    }

    [Test]
    public void AReadingShorterThanItsBase_TakesNoRoomBesideIt()
    {
        using TextBlock.Resource text = Create("<ruby=き>機能</ruby>を").ToResource(Context());
        List<TextLineLayout.Run> runs = text.GetLayout().Lines.Single().Runs;

        Assert.That(runs.Select(run => run.Offset), Is.EqualTo(new[] { 0f, 75f, 200f }).Within(0.1));
    }

    // The reading is 250 long and its base 100. It goes over half of a letter that is no word of its own.
    [TestCase("の<ruby=こころざし>志</ruby>か", 25, 25)]
    [TestCase("大<ruby=こころざし>志</ruby>。", 75, 25)]
    [TestCase("の<ruby=こころざし>志</ruby>A", 25, 75)]
    [TestCase("の<ruby=こころざし>志</ruby><size=150>か</size>", 25, 75)]
    [TestCase("の<ruby=こころざし>志</ruby><ruby=か>化</ruby>", 25, 75)]
    [TestCase("<ruby=こころざし>志</ruby>", 75, 75)]
    public void ALongReading_GoesOverTheKanaBesideItsBase(string content, float before, float after)
    {
        using TextBlock.Resource natural = Create(System.Text.RegularExpressions.Regex.Replace(content, "</?ruby[^>]*>", "")).ToResource(Context());
        using TextBlock.Resource text = Create(content).ToResource(Context());
        TextLineLayout.Line line = text.GetLayout().Lines.Single();
        TextLineLayout.Run reading = line.Runs.First(run => run.Scale != 1);
        TextLineLayout.Run single = line.Runs.Single(run => run.Text.Text.ToString() == "志");
        float start = content.StartsWith('<') ? 0 : 100;

        Assert.Multiple(() =>
        {
            Assert.That(single.Offset - start, Is.EqualTo(before).Within(0.1));
            Assert.That(line.Length - natural.GetLayout().Length, Is.EqualTo(before + after).Within(0.1));
            Assert.That(reading.Offset, Is.EqualTo(single.Offset - 75).Within(0.1));
        });
    }

    [Test]
    public void InVerticalText_AReadingStandsRightOfItsBase()
    {
        using TextBlock.Resource text = Create("<ruby=はっぴょうかい>発表会</ruby>\nから", mode: WritingMode.VerticalRl).ToResource(Context());
        TextLineLayout layout = text.GetLayout();
        TextLineLayout.Line line = layout.Lines[0];
        TextLineLayout.Run reading = line.Runs.Single(run => run.Scale != 1);
        float center = layout.GetTransform(line, line.Runs[0], 0).M31;
        float readingCenter = layout.GetTransform(line, reading, 0).M31;

        Assert.Multiple(() =>
        {
            Assert.That(readingCenter - center, Is.EqualTo(75).Within(0.01));
            Assert.That(readingCenter + 25, Is.EqualTo(layout.Size.Width).Within(0.01), "Nothing is right of the reading.");
            Assert.That(line.Runs[0].Offset, Is.EqualTo(25).Within(0.1));
            Assert.That(line.Length, Is.EqualTo(350).Within(0.1));
        });
    }

    [Test]
    public void OneLineWithAReading_MovesAllLinesApartByTheSame([Values] WritingMode mode)
    {
        using TextBlock.Resource plain = Create("今日は\n東京で\n開かれた\n発表会", mode: mode).ToResource(Context());
        using TextBlock.Resource text = Create("今日は\n東京で\n<ruby=ひら>開</ruby>かれた\n発表会", mode: mode).ToResource(Context());
        float room = mode == WritingMode.VerticalRl ? 100 - 144.8f / 2 : Room;

        Assert.Multiple(() =>
        {
            Assert.That(Distances(text), Is.EqualTo(Distances(plain).Select(distance => distance + room)).Within(0.1));
            Assert.That(text.GetLayout().Lines[0].Position, Is.EqualTo(plain.GetLayout().Lines[0].Position), "The first line has no reading.");
        });
    }

    [Test]
    public void AReading_IsDrawnOnceOverABaseWithSeveralStyles()
    {
        using TextBlock.Resource text = Create("<color=red><ruby=はっぴょう><b>発</b><size=150>表</size></ruby></color><ruby=かい>会</ruby>").ToResource(Context());
        TextLineLayout.Run[] readings = [.. text.GetLayout().Lines.Single().Runs.Where(run => run.Scale != 1)];

        Assert.Multiple(() =>
        {
            Assert.That(readings.Select(run => run.Text.Text.ToString()), Is.EqualTo(new[] { "はっぴょう", "かい" }));
            Assert.That(readings.Select(run => run.Text.Size), Is.EqualTo(new[] { 150f, 100f }));
            Assert.That((readings[0].Text.Brush as SolidColorBrush.Resource)?.Color, Is.EqualTo(Colors.Red));
            Assert.That(readings[0].Text.Weight, Is.EqualTo(FontWeight.Bold));
        });
    }

    // While a tag is typed its end is missing, and the text after it must not become its base.
    [TestCase("<ruby=よみ>漢字かな", "漢字かな")]
    [TestCase("<ruby=よみ>漢字\nかな</ruby>", "漢字\nかな")]
    [TestCase("<ruby=>漢字</ruby>かな", "漢字かな")]
    [TestCase("<ruby= >漢字</ruby>かな", "漢字かな")]
    [TestCase("漢字</ruby>かな", "漢字かな")]
    [TestCase("<ruby>漢字</ruby>かな", "漢字かな")]
    [TestCase("<ruby=よみ><noparse>漢字</ruby></noparse>かな", "漢字</ruby>かな")]
    public void ATagThatIsNotComplete_GivesNothingAReading(string content, string drawn)
    {
        using TextBlock.Resource text = Create(content).ToResource(Context());

        Assert.Multiple(() =>
        {
            Assert.That(string.Concat(text.GetTextElements().Select(element => element.Text)), Is.EqualTo(drawn));
            Assert.That(text.GetTextElements().Select(element => element.Ruby), Is.All.Null);
        });
    }

    // What is typed into the field for the reading is what is drawn, and what the field shows the next time.
    [TestCase("かんじ", "かんじ")]
    [TestCase("\"かん\"", "\"かん\"")]
    [TestCase("it's", "it's")]
    [TestCase("a=b", "a=b")]
    [TestCase(" <かん>\nじ ", "かんじ")]
    public void AnEnteredReading_IsWrittenAsATag(string entered, string reading)
    {
        (string written, RubyTag tag) = RubyTag.Add("の漢字を", 1, 3, entered)!.Value;
        (string changed, _) = tag.WithReading(written, "よみ");
        using TextBlock.Resource text = Create(written).ToResource(Context());

        Assert.Multiple(() =>
        {
            Assert.That(written[tag.BaseStart..tag.BaseEnd], Is.EqualTo("漢字"));
            Assert.That(RubyTag.Find(written, tag.BaseStart, tag.BaseEnd), Is.EqualTo(tag));
            Assert.That(text.GetTextElements().Select(element => (element.Text, element.Ruby?.Reading)),
                Is.EqualTo(new[] { ("の", null), ("漢字", reading), ("を", null) }));
            Assert.That(changed, Is.EqualTo("の<ruby=よみ>漢字</ruby>を"));
            Assert.That(tag.Remove(written), Is.EqualTo("の漢字を"));
        });
    }

    [TestCase("2 > 1の漢字", 6, 8, "2 > 1の<ruby=よみ>漢字</ruby>")]
    [TestCase("<b>の漢字</b>", 4, 6, "<b>の<ruby=よみ>漢字</ruby></b>")]
    [TestCase("の漢</b>字", 1, 7, "の<ruby=よみ>漢</b>字</ruby>")]
    public void ASelectionBetweenTagsAndMarks_CanHaveAReading(string text, int start, int end, string written)
        => Assert.That(RubyTag.Add(text, start, end, "よみ")?.Text, Is.EqualTo(written));

    [TestCase("漢\n字", 0, 3)]
    [TestCase("<b>漢字</b>", 1, 5)]
    [TestCase("<ruby=かん>漢</ruby>字", 9, 18)]
    [TestCase("<noparse>漢字</noparse>", 9, 11)]
    [TestCase("漢 字", 1, 2)]
    [TestCase("漢字", 1, 1)]
    public void WhatCrossesALineOrATag_CannotHaveAReading(string text, int start, int end)
        => Assert.That(RubyTag.Add(text, start, end, "よみ"), Is.Null);

    [Test]
    public void AReadingWithinTheBaseOfAnother_IsNotDrawn()
    {
        using TextBlock.Resource text = Create("<ruby=そと>漢<ruby=うち>字</ruby>体</ruby>で").ToResource(Context());

        Assert.That(text.GetLayout().Lines.Single().Runs.Select(run => run.Text.Text.ToString()),
            Is.EqualTo(new[] { "漢", "字", "体", "そと", "で" }));
    }

    [Test]
    public void ABaseIsNotWrapped([Values] WritingMode mode)
    {
        TextBlock block = Create("新製品の<ruby=はっぴょうかい>発表会</ruby>、から<ruby=き>気 </ruby>に", mode: mode);
        block.Wrapping.Value = TextWrapping.Wrap;
        (block.BoxWidth.Value, block.BoxHeight.Value) = (600, 600);
        using TextBlock.Resource text = block.ToResource(Context());
        TextLineLayout layout = text.GetLayout();

        Assert.Multiple(() =>
        {
            Assert.That(layout.Lines.Select(line => Join(line, readings: false)), Is.EqualTo(new[] { "新製品の", "発表会、か", "ら気 に" }));
            Assert.That(layout.Lines.Select(line => Join(line, readings: true)), Is.EqualTo(new[] { "", "はっぴょうかい", "き" }));
            Assert.That(layout.Lines.Select(line => line.Length), Is.All.LessThanOrEqualTo(600.1));
        });

        static string Join(TextLineLayout.Line line, bool readings)
            => string.Concat(line.Runs.Where(run => run.Scale != 1 == readings).Select(run => run.Text.Text.ToString()));
    }

    // Between the marks, the reading goes over half of each, which in a column is as high as the letters and not as wide as the mark.
    [Test]
    public void InAColumn_AReadingGoesOverTheHeightOfALetter()
    {
        using TextBlock.Resource text = Create("‼<ruby=こころざし>志</ruby>の", mode: WritingMode.VerticalRl).ToResource(Context());
        TextBlock wrapped = Create("‼<ruby=こころざし>志</ruby>の", mode: WritingMode.VerticalRl);
        wrapped.Wrapping.Value = TextWrapping.ShrinkToLines;
        wrapped.MaxLines.Value = 1;
        wrapped.BoxHeight.Value = text.GetLayout().Length + 0.5f;
        using TextBlock.Resource fitted = wrapped.ToResource(Context());

        Assert.That(fitted.ShrinkScale, Is.EqualTo(1), "Wrapping measures the lines as long as they are drawn.");
        wrapped.BoxHeight.Value = text.GetLayout().Length - 1;
        using TextBlock.Resource shrunk = wrapped.ToResource(Context());
        Assert.That(shrunk.ShrinkScale, Is.LessThan(1).And.GreaterThan(0.99));
    }

    // The lines are as long as they are drawn, also where a reading has no kana to go over at an end of the line.
    [Test]
    public void LinesWithLongReadings_EndWhereTheyAreFull([Values] WritingMode mode, [Range(300f, 700f, 25f)] float length)
    {
        TextBlock block = Create("の<ruby=こころざし>志</ruby>かの<ruby=こころざし>志</ruby>の<ruby=こころざし>志</ruby>、の<ruby=こころざし>志</ruby>はの", mode: mode);
        block.Wrapping.Value = TextWrapping.Wrap;
        (block.BoxWidth.Value, block.BoxHeight.Value) = (length, length);
        using TextBlock.Resource text = block.ToResource(Context());
        TextLineLayout layout = text.GetLayout();

        Assert.Multiple(() =>
        {
            Assert.That(layout.Lines.Select(line => line.Length), Is.All.LessThanOrEqualTo(length + 0.1));
            for (int i = 0; i + 1 < layout.Lines.Count; i++)
            {
                // The next line begins with a letter of 100 or with a base, which needs up to 250.
                bool isBase = layout.Lines[i + 1].Runs[0].Text.Ruby is not null;
                Assert.That(layout.Lines[i].Length, Is.GreaterThan(length - (isBase ? 300 : 200) - 0.1), $"Line {i}");
            }
        });
    }

    [Test]
    public void AShrunkText_CountsItsReadings([Values] WritingMode mode)
    {
        TextBlock block = Create("新製品の<ruby=はっぴょうかい>発表会</ruby>から、<ruby=き>気</ruby>になった機能を紹介します。", mode: mode);
        block.Wrapping.Value = TextWrapping.ShrinkToBox;
        (block.BoxWidth.Value, block.BoxHeight.Value) = mode == WritingMode.VerticalRl ? (300, 700) : (700, 300);
        using TextBlock.Resource text = block.ToResource(Context());

        Assert.That(Across(text), Is.LessThanOrEqualTo(300.5).And.GreaterThan(190));
        Assert.That(text.GetLayout().Length, Is.LessThanOrEqualTo(700.5));
        Assert.That(text.GetLayout().Lines.SelectMany(line => line.Runs).Count(run => run.Scale != 1), Is.EqualTo(2));
    }

    [Test]
    public void ALetterOfAReading_MovesWithTheCharacterItIsOver([Values] WritingMode mode)
    {
        using TextBlock.Resource text = Create("の<ruby=しんせい>新製</ruby>品", mode: mode).ToResource(Context());
        TextPartLayout parts = text.GetTextPartLayout();

        Assert.Multiple(() =>
        {
            Assert.That(parts.Counts.Characters, Is.EqualTo(4), "A reading adds no characters.");
            Assert.That(parts.Runs.Single(run => run.Text.Text.ToString() == "しんせい").Glyphs.Select(glyph => glyph.Character),
                Is.EqualTo(new[] { 1, 1, 2, 2 }));
        });
    }
}
