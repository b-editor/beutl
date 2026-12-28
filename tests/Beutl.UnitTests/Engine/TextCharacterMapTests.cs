using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.UnitTests.Engine;

[NonParallelizable]
public class TextCharacterMapTests
{
    private static readonly CompositionContext s_context = new(MediaTime.Zero) { Fonts = TestFonts.Manager };

    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    private static TextBlock Create(string text, WritingMode mode = WritingMode.HorizontalTb, TextAlignment alignment = TextAlignment.Start, float spacing = 0, string? font = null) => new()
    {
        Text = { Value = text },
        FontFamily = { Value = font is null ? TypefaceProvider.Typeface().FontFamily : new FontFamily(font) },
        Size = { Value = 40 },
        LetterSpacing = { Value = spacing * 100 / 40 },
        TextAlignment = { Value = alignment },
        WritingMode = { Value = mode },
    };

    private static TextCharacterMap Map(TextBlock block)
    {
        using TextBlock.Resource text = block.ToResource(s_context);
        return text.CreateCharacterMap();
    }

    // Each caret is where the next letter would go: as far as the text before it is long.
    [Test]
    public void Carets_FollowTheLettersOfARow([Values(0f, 12f)] float spacing)
    {
        const string Text = "HiW日本x";
        TextCharacterMap map = Map(Create(Text, spacing: spacing));

        Assert.Multiple(() =>
        {
            Assert.That(map.Length, Is.EqualTo(Text.Length));
            for (int i = 0; i <= Text.Length; i++)
            {
                using TextBlock.Resource before = Create(Text[..i], spacing: spacing).ToResource(s_context);
                Assert.That(map.GetCaret(i).X, Is.EqualTo(before.Measure(Size.Infinity).Width).Within(0.5), $"{i}");
                Assert.That(map.HitTest(new Point(map.GetCaret(i).X, 20)), Is.EqualTo((i, false)), $"{i}");
            }

            Assert.That(map.GetCaret(0).Height, Is.GreaterThan(40).And.LessThan(80));
            Assert.That(map.GetCaret(0).Y, Is.EqualTo(0).Within(0.01), "the height of the row");
        });
    }

    [Test]
    public void TagsHaveNoPlace_AndEachLetterHasTheHeightOfItsSize()
    {
        TextCharacterMap map = Map(Create("a<size=80>b</size><#ff0000>c</#>"));
        Assert.Multiple(() =>
        {
            Assert.That(map.Length, Is.EqualTo(3));
            Assert.That(map.GetCaret(1).Height * 2, Is.EqualTo(map.GetCaret(2).Height).Within(0.1), "like the letter before the caret");
            Assert.That(map.GetCaret(3).Height, Is.EqualTo(map.GetCaret(1).Height).Within(0.1));
            Assert.That(map.GetCaret(1).Bottom, Is.LessThan(map.GetCaret(2).Bottom), "They stand on the same line.");
        });
    }

    // Each is one character, however it is written.
    [Test]
    public void LineBreaks_AreBetweenTheEndOfALineAndTheStartOfTheNext(
        [Values("\n", "\r\n", "\r")] string lineBreak, [Values] TextWrapping wrapping)
    {
        TextBlock block = Create($"ab{lineBreak}cde{lineBreak}");
        (block.Wrapping.Value, block.BoxWidth.Value, block.BoxHeight.Value, block.MaxLines.Value) = (wrapping, 1000, 1000, 3);
        TextCharacterMap map = Map(block);
        const int second = 3;
        Rect end = map.GetCaret(2), start = map.GetCaret(second), last = map.GetCaret(7);
        Assert.Multiple(() =>
        {
            Assert.That(map.Length, Is.EqualTo(7));
            Assert.That(map.LineCount, Is.EqualTo(3));
            Assert.That(end.X, Is.GreaterThan(20));
            Assert.That((start.X, start.Y), Is.EqualTo((0f, end.Bottom)).Within(0.01));
            Assert.That((last.X, last.Y), Is.EqualTo((0f, map.Size.Height)).Within(0.01), "below what is drawn");
            Assert.That(map.EditedSize, Is.EqualTo(map.Size.WithHeight(last.Bottom)));
            Assert.That(map.GetLineStart(second + 2, false), Is.EqualTo((second, false)));
            Assert.That(map.GetLineEnd(second, false), Is.EqualTo((second + 3, false)));
            Assert.That(map.GetLineEnd(0, false), Is.EqualTo((2, false)));
            Assert.That(map.HitTest(new Point(500, 10)), Is.EqualTo((2, false)));
            Assert.That(map.HitTest(new Point(500, start.Center.Y)), Is.EqualTo((second + 3, false)));
            Assert.That(map.HitTest(new Point(-50, 1000)), Is.EqualTo((7, false)));
            Assert.That(map.MoveLine(second + 1, false, -1, map.GetAlong(second + 1, false)), Is.EqualTo((1, false)));
            Assert.That(map.MoveLine(0, false, -1, 0), Is.Null);
        });
    }

    [Test]
    public void ABlankLine_HasACaretOfItsOwn([Values] bool vertical)
    {
        TextCharacterMap map = Map(Create("日\n\n本", vertical ? WritingMode.VerticalRl : WritingMode.HorizontalTb));
        Assert.Multiple(() =>
        {
            Assert.That(map.LineCount, Is.EqualTo(3));
            Assert.That(new[] { 0, 1, 2, 3 }.Select(index => map.FindLine(index)), Is.EqualTo(new[] { 0, 0, 1, 2 }));
            Rect blank = map.GetCaret(2);
            Assert.That(vertical ? blank.Width : blank.Height, Is.GreaterThanOrEqualTo(40));
            Assert.That(map.GetLineStart(2, false), Is.EqualTo((2, false)));
            Assert.That(map.GetLineEnd(2, false), Is.EqualTo((2, false)));
        });
    }

    [Test]
    public void AnEmptyText_HasTheCaretOfItsFont([Values] bool vertical)
    {
        TextCharacterMap map = Map(Create("", vertical ? WritingMode.VerticalRl : WritingMode.HorizontalTb));
        TextCharacterMap letter = Map(Create("日", vertical ? WritingMode.VerticalRl : WritingMode.HorizontalTb));
        Assert.That(map.Length, Is.Zero);
        Assert.That(vertical ? map.GetCaret(0).Width : map.GetCaret(0).Height,
            Is.EqualTo(vertical ? letter.GetCaret(0).Width : letter.GetCaret(0).Height).Within(0.1));
        Assert.That(vertical ? map.Size.Width : map.Size.Height, Is.GreaterThanOrEqualTo(40));
        Assert.That(map.HitTest(new Point(10, 10)), Is.EqualTo((0, false)));
    }

    // The line breaks of the text and those of its full lines, one after the other.
    [Test]
    public void AWrappedText_CanHaveLineBreaksOfItsOwn([Values("\n", "\r\n")] string lineBreak, [Values] bool vertical)
    {
        TextBlock block = Create($"日本語日{lineBreak}本{lineBreak}", vertical ? WritingMode.VerticalRl : WritingMode.HorizontalTb);
        block.Wrapping.Value = TextWrapping.Wrap;
        block.BoxWidth.Value = block.BoxHeight.Value = 130;
        TextCharacterMap map = Map(block);
        Assert.That(map.Length, Is.EqualTo(7));
        Assert.That(Enumerable.Range(0, 8).Select(index => map.FindLine(index)), Is.EqualTo(new[] { 0, 0, 0, 1, 1, 2, 2, 3 }));
    }

    // A line that was full ends at the index where the next one starts, and its caret can be at either.
    [Test]
    public void AWrappedText_KeepsItsOwnIndexes([Values] bool vertical, [Values] TextAlignment alignment)
    {
        TextBlock block = Create("日本語日本語日本\n語", vertical ? WritingMode.VerticalRl : WritingMode.HorizontalTb, alignment);
        block.Wrapping.Value = TextWrapping.Wrap;
        block.BoxWidth.Value = block.BoxHeight.Value = 130;
        TextCharacterMap map = Map(block);
        Assert.Multiple(() =>
        {
            Assert.That(map.Length, Is.EqualTo(10));
            Assert.That(Enumerable.Range(0, 11).Select(index => map.FindLine(index)), Is.EqualTo(new[] { 0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3 }));
            Assert.That(map.FindLine(3, atLineEnd: true), Is.Zero);
            Assert.That(map.GetAlong(3, atLineEnd: true) - map.GetAlong(3, atLineEnd: false), Is.EqualTo(120).Within(1));
            Assert.That(map.GetLineEnd(1, false), Is.EqualTo((3, true)));
            Assert.That(map.GetLineStart(3, true), Is.EqualTo((0, false)));
            Assert.That(map.GetLineStart(3, false), Is.EqualTo((3, false)));
            for (int i = 0; i <= 10; i++)
            {
                Rect caret = map.GetCaret(i);
                Assert.That(map.HitTest(caret.Center), Is.EqualTo((i, false)), $"{i}");
            }

            // The last line has one letter of 40 in the box of 130.
            Assert.That(map.GetAlong(9, false), Is.EqualTo(alignment switch { TextAlignment.Center => 45, TextAlignment.End => 90, _ => 0 }).Within(0.5));
        });
    }

    [Test]
    public void SpacesWhereALineEnds_AreAtItsEnd()
    {
        TextBlock block = Create("aaaa  bbbb cc");
        block.Wrapping.Value = TextWrapping.Wrap;
        block.BoxWidth.Value = 110;
        TextCharacterMap map = Map(block);
        Assert.Multiple(() =>
        {
            Assert.That(map.LineCount, Is.EqualTo(3));
            Assert.That(new[] { 4, 5, 6, 10, 11 }.Select(index => map.FindLine(index)), Is.EqualTo(new[] { 0, 0, 1, 1, 2 }));
            Assert.That(map.GetCaret(5).X, Is.EqualTo(map.GetCaret(4).X));
            Assert.That(map.GetLineEnd(0, false), Is.EqualTo((4, false)));
            Assert.That(map.GetCaret(6).X, Is.Zero);
        });
    }

    [Test]
    public void AColumn_IsFollowedDownAndTheNextIsToTheLeft()
    {
        TextCharacterMap map = Map(Create("日AB。\n本", WritingMode.VerticalRl));
        Assert.Multiple(() =>
        {
            Assert.That(map.IsVertical, Is.True);
            float[] carets = [.. Enumerable.Range(0, 5).Select(index => map.GetCaret(index).Y)];
            Assert.That(carets, Is.Ordered.Ascending);
            Assert.That(carets[1], Is.EqualTo(40).Within(3));
            Assert.That(map.GetCaret(5).X, Is.LessThan(map.GetCaret(0).X - 30));
            Assert.That((map.GetCaret(0).Width, map.GetCaret(0).Height), Is.EqualTo((40f, 0f)));
            for (int i = 0; i <= 6; i++) Assert.That(map.HitTest(map.GetCaret(i).Center), Is.EqualTo((i, false)), $"{i}");
        });
    }

    [Test]
    public void ASelection_HasABoxOnEachLine()
    {
        TextCharacterMap map = Map(Create("abc\n日本語\nd"));
        IReadOnlyList<Rect> boxes = map.GetBoxes(1, 6);
        Assert.Multiple(() =>
        {
            Assert.That(boxes, Has.Count.EqualTo(2));
            Assert.That(boxes[0].Left, Is.EqualTo(map.GetCaret(1).X).Within(0.01));
            Assert.That(boxes[0].Right, Is.GreaterThan(map.GetCaret(3).X + 5), "with the line break");
            Assert.That((boxes[1].Left, boxes[1].Right), Is.EqualTo((0f, map.GetCaret(6).X)).Within(0.01));
            Assert.That(boxes[1].Top, Is.EqualTo(boxes[0].Bottom).Within(0.01));
            Assert.That(map.GetBoxes(2, 2), Is.Empty);
        });
    }

    [Test]
    public void CharactersThatAreDrawnAsOne_ShareItsPlace()
    {
        // "ffi" is one glyph in this font, and the accent belongs to its letter.
        TextCharacterMap ligature = Map(Create("ffiX", font: "Roboto"));
        TextCharacterMap accent = Map(Create("x\u0301x"));
        Assert.Multiple(() =>
        {
            float third = ligature.GetCaret(3).X / 3;
            Assert.That(ligature.GetCaret(1).X, Is.EqualTo(third).Within(0.01));
            Assert.That(ligature.GetCaret(2).X, Is.EqualTo(third * 2).Within(0.01));
            Assert.That(accent.GetCaret(1).X, Is.Zero);
            Assert.That(accent.HitTest(new Point(accent.GetCaret(2).X - 1, 20)), Is.EqualTo((2, false)));
        });
    }

    // The letters of a reading are none of the text.
    [Test]
    public void AReading_HasNoCarets([Values] bool vertical, [Values] bool wraps)
    {
        TextCharacterMap plain = Map(Create("新製品の発表会から"));
        TextCharacterMap map = Map(Create("新製品の<ruby=はっぴょう>発表会</ruby>から"));
        Assert.Multiple(() =>
        {
            Assert.That(map.Length, Is.EqualTo(9));
            Assert.That(map.LineCount, Is.EqualTo(plain.LineCount));
            // The reading is shorter than its base and moves nothing along the line.
            Assert.That(Enumerable.Range(0, 10).Select(index => map.GetAlong(index, false)),
                Is.EqualTo(Enumerable.Range(0, 10).Select(index => plain.GetAlong(index, false))).Within(0.01));
            for (int i = 0; i < 9; i++) Assert.That(map.HitTest(map.GetCaret(i).Center), Is.EqualTo((i, false)), $"{i}");
            Rect box = map.GetBoxes(4, 7).First();
            Assert.That(GetBounds(map.Outlines[0]).Size, Is.Not.EqualTo(GetBounds(plain.Outlines[0]).Size), "The reading is drawn.");
            Assert.That(vertical ? box.Width : box.Height, Is.EqualTo(vertical ? plain.GetCaret(4).Width : plain.GetCaret(4).Height).Within(20));
        });

        TextBlock Create(string text)
        {
            TextBlock block = TextCharacterMapTests.Create(text, vertical ? WritingMode.VerticalRl : WritingMode.HorizontalTb);
            block.Wrapping.Value = wraps ? TextWrapping.Wrap : TextWrapping.None;
            block.BoxWidth.Value = block.BoxHeight.Value = 170;
            return block;
        }
    }

    // It begins above the start of the first letter of its base, which makes room for it.
    [Test]
    public void ALongReading_MovesTheCaretsOfItsBase()
    {
        TextCharacterMap map = Map(Create("東<ruby=こころざし>志</ruby>京"));
        Assert.Multiple(() =>
        {
            Assert.That(map.GetAlong(1, false), Is.EqualTo(40 + 30).Within(0.5));
            Assert.That(map.GetAlong(2, false), Is.EqualTo(40 + 100).Within(0.5));
            Assert.That(map.HitTest(new Point(60, 40)), Is.EqualTo((1, false)));
        });
    }

    // Also for the row that a line break has just begun, which is not drawn yet.
    [Test]
    public void CaretsStandOnTheirLines_WhateverTheDistanceIs([Values(60f, 100f, 170f)] float distance, [Values] bool reading)
    {
        TextCharacterMap before = Map(Create("\n")), after = Map(Create("\n語"));
        Assert.Multiple(() =>
        {
            for (int i = 0; i <= 4; i++)
            {
                Assert.That((before.GetCaret(i).Y, before.GetCaret(i).Height), Is.EqualTo((after.GetCaret(i).Y, after.GetCaret(i).Height)).Within(0.1), $"{i}");
                Assert.That(after.HitTest(after.GetCaret(i).Center), Is.EqualTo((i, false)), $"{i}");
            }

            Assert.That((after.GetCaret(4).Y - after.GetCaret(2).Y) / (after.GetCaret(2).Y - after.GetCaret(0).Y), Is.EqualTo(1).Within(0.01));
        });

        TextBlock Create(string end)
        {
            TextBlock block = TextCharacterMapTests.Create((reading ? "日\n<ruby=ほん>本</ruby>" : "日\n本") + end);
            block.LineSpacing.Value = distance;
            return block;
        }
    }

    // What is drawn around the letters goes by these.
    [Test]
    public void LettersAndStrokesHaveOutlines_AndEmojiHaveBoxes([Values] bool vertical)
    {
        TextBlock block = Create("日<font='Beutl Test Color Emoji'>😀</font>", vertical ? WritingMode.VerticalRl : WritingMode.HorizontalTb);
        var pen = new Pen { Brush = { Value = new SolidColorBrush(Colors.Red) }, Thickness = { Value = 6 }, StrokeAlignment = { Value = StrokeAlignment.Outside } };
        block.Pen.Value = pen;
        TextCharacterMap map = Map(block);
        Rect letter = GetBounds(map.Outlines[0]), stroke = GetBounds(map.Outlines[1]);
        Assert.Multiple(() =>
        {
            Assert.That(letter.Width, Is.GreaterThan(20));
            Assert.That(map.GetBoxes(0, 1).Single().Contains(letter), Is.True, $"{letter}");
            Assert.That((stroke.Width, stroke.Height), Is.EqualTo((letter.Width + 12, letter.Height + 12)).Within(0.5));
            Assert.That(map.Pictures, Has.Count.EqualTo(1));
            Assert.That(map.GetBoxes(1, 3).Single().Inflate(8).Contains(map.Pictures[0]), Is.True, $"{map.Pictures[0]}");
        });

        pen.StrokeAlignment.Value = StrokeAlignment.Inside;
        Assert.That(Map(block).Outlines[1], Is.Empty, "within the letters");
    }

    private static Rect GetBounds(string outline)
    {
        using SKPath path = SKPath.ParseSvgPathData(outline);
        return path.TightBounds.ToGraphicsRect();
    }

    [Test]
    public void ATextFromRightToLeft_StartsAtTheRight()
    {
        TextCharacterMap map = Map(Create("אבג"));
        float[] carets = [.. Enumerable.Range(0, 4).Select(index => map.GetCaret(index).X)];
        Assert.That(carets, Is.Ordered.Descending);
        Assert.That(carets[3], Is.Zero.Within(0.01));
        Assert.That(map.HitTest(new Point(carets[1], 20)), Is.EqualTo((1, false)));

        // A letter alone has the same direction as in a word.
        TextCharacterMap letter = Map(Create("א"));
        Assert.That((letter.GetCaret(0).X, letter.GetCaret(1).X), Is.EqualTo((letter.Size.Width, 0f)).Within(0.5));
    }

    // Also at the end, and in lines that are made anew.
    [Test]
    public void AnIgnoredLineBreakAtTheEnd_StartsNoRow([Values] bool wraps)
    {
        TextBlock block = Create("日本語日本語<single-line>\n</single-line>");
        if (wraps) (block.Wrapping.Value, block.BoxWidth.Value) = (TextWrapping.Wrap, 130);
        TextCharacterMap map = Map(block);
        Assert.That((map.Length, map.LineCount, map.FindLine(7)), Is.EqualTo((7, wraps ? 2 : 1, wraps ? 1 : 0)));
    }

    // The lines are made within an element, so that a tag between the two halves makes two of them.
    [Test]
    public void ALineBreakWithATagInIt_IsTwoLineBreaks()
    {
        TextCharacterMap map = Map(Create("a\r<b>\nb</b>"));
        Assert.That((map.Length, map.LineCount, map.FindLine(3)), Is.EqualTo((4, 3, 2)));
    }

    [Test]
    public void LineBreaksThatAreIgnored_AreWhereTheLetterBeforeEnds()
    {
        TextCharacterMap map = Map(Create("a<single-line>b\nc</single-line>d"));
        Assert.Multiple(() =>
        {
            Assert.That(map.LineCount, Is.EqualTo(1));
            Assert.That(map.Length, Is.EqualTo(5));
            Assert.That(map.GetCaret(2).X, Is.EqualTo(map.GetCaret(3).X).Within(0.01));
            Assert.That(map.GetCaret(4).X, Is.GreaterThan(map.GetCaret(3).X + 5));
        });
    }
}
