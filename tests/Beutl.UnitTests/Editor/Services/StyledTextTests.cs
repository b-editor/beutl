using System.Text;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.UnitTests.Engine;

namespace Beutl.UnitTests.Editor.Services;

public class StyledTextTests
{
    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    [TestCase("plain")]
    [TestCase("")]
    [TestCase("a<b>b</b>c")]
    [TestCase("<#ffd166>夏</#>の<size=80>旅</size>")]
    [TestCase("<b>ab<#ff0000>cd</#></b>")]
    [TestCase("<font=\"Noto Sans\">a</font><stroke=#000000,3,round>b</stroke><cspace=4>c</cspace><style=oblique>d</style>")]
    [TestCase("a\nb<single-line>c\nd</single-line>")]
    [TestCase("5 > 4 <b>x</b> 2 < 3")]
    [TestCase("a<cspace=10%>b</cspace>")]
    [TestCase("<ruby=とうきょう><#f00>東</#>京</ruby>へ")]
    [TestCase("<ruby=さ>左</ruby><ruby=さ>佐</ruby>")]
    public void ATextWithTidyTags_IsWrittenAsItWas(string source)
        => Assert.That(StyledText.Parse(source).ToSource(), Is.EqualTo(source));

    [TestCase("<b></b>a", "a")]
    [TestCase("<b>a</b><b>b</b>", "<b>ab</b>")]
    [TestCase("<b>a<b>b</b>c</b>", "<b>abc</b>")]
    [TestCase("<#f00>a</color>b", "<#f00>a</#>b")]
    [TestCase("<unknown>a", "a")]
    [TestCase("<size=x>a</size>", "a")]
    [TestCase("<b>a", "<b>a</b>")]
    [TestCase("a</b>b", "ab")]
    [TestCase("a\r\nb\rc", "a\nb\nc")]
    // As they are drawn, these are two line breaks.
    [TestCase("a\r<b>\nb</b>", "a\n<b>\nb</b>")]
    [TestCase("<#f00>a<size=9>b</size></#><size=9>c</size>", "<#f00>a<size=9>b</#>c</size>")]
    [TestCase("<ruby=a>x<ruby=b>y</ruby>z</ruby>", "<ruby=a>xyz</ruby>")]
    [TestCase("<ruby=a>x\ny</ruby>", "x\ny")]
    [TestCase("<ruby=a>x", "x")]
    // A font that is not installed is drawn as the one around it.
    [TestCase("<font=A>a<font=B>b</font>c</font>d", "<font=A>a</font><font=A><font=B>b</font></font><font=A>c</font>d")]
    public void OtherTags_BecomeTheShortestThatSayTheSame(string source, string expected)
        => Assert.That(StyledText.Parse(source).ToSource(), Is.EqualTo(expected));

    [TestCase("a<b>c")]
    [TestCase("<b></b>")]
    [TestCase("</noparse>")]
    [TestCase("a <noparse> b </noparse> c <#fff> < >")]
    [TestCase("<>")]
    [TestCase("2 < 3 and 5 > 4")]
    public void WhatIsTypedLikeATag_StaysText(string typed)
    {
        StyledText text = StyledText.Parse("<b>x</b>").Replace(1, 0, typed, LetterStyle.None);
        Assert.Multiple(() =>
        {
            Assert.That(text.Text, Is.EqualTo("x" + typed));
            Assert.That(StyledText.Parse(text.ToSource()), Is.EqualTo(text));
            Assert.That(string.Concat(Draw(text.ToSource()).Select(letter => letter.Letter)), Is.EqualTo("x" + typed));
        });
    }

    [Test]
    public void LettersAreReplacedAndStyledAlone()
    {
        StyledText text = StyledText.Parse("夏の<#ff0000>旅</#>");
        Assert.Multiple(() =>
        {
            Assert.That(text.Replace(2, 1, "海へ", text.GetTypingStyle(3)).ToSource(), Is.EqualTo("夏の<#ff0000>海へ</#>"));
            Assert.That(text.GetTypingStyle(2), Is.EqualTo(LetterStyle.None), "like the letter before it");
            Assert.That(text.GetTypingStyle(3)[LetterTag.Color], Is.EqualTo("<#ff0000>"));
            Assert.That(text.ChangeTag(0, 3, LetterTag.Weight, _ => "<b>").ToSource(), Is.EqualTo("<b>夏の<#ff0000>旅</#></b>"));
            Assert.That(text.ChangeTag(0, 3, LetterTag.Color, _ => null).ToSource(), Is.EqualTo("夏の旅"));
            Assert.That(StyledText.Parse("a\n<b>b</b>").GetTypingStyle(2)[LetterTag.Weight], Is.EqualTo("<b>"), "the start of a line is like its first letter");
        });
    }

    [TestCase(0, 0, "の", "の<ruby=なつやすみ>夏休み</ruby>")]
    [TestCase(1, 0, "の", "<ruby=なつやすみ>夏の休み</ruby>")]
    [TestCase(3, 0, "の", "<ruby=なつやすみ>夏休み</ruby>の")]
    [TestCase(1, 1, "", "<ruby=なつやすみ>夏み</ruby>")]
    [TestCase(0, 3, "冬", "冬")]
    [TestCase(1, 0, "\n", "夏\n休み")]
    public void WhatIsTyped_IsUnderAReadingOnlyWithinItsBase(int start, int length, string typed, string expected)
    {
        StyledText text = StyledText.Parse("<ruby=なつやすみ>夏休み</ruby>");
        Assert.That(text.Replace(start, length, typed, text.GetTypingStyle(length > 0 ? start + 1 : start)).ToSource(), Is.EqualTo(expected));

        StyledText two = StyledText.Parse("<ruby=さ>左</ruby><ruby=さ>佐</ruby>");
        Assert.That(two.Replace(1, 0, "と", two.GetTypingStyle(1)).ToSource(), Is.EqualTo("<ruby=さ>左</ruby>と<ruby=さ>佐</ruby>"));
    }

    [TestCase("hello world", 7, "world")]
    [TestCase("hello world", 5, " ")]
    [TestCase("今日はサーバーの設定です", 0, "今日")]
    [TestCase("今日はサーバーの設定です", 5, "サーバー")]
    [TestCase("a, b", 1, ",")]
    [TestCase("one\ntwo", 4, "two")]
    [TestCase("e\u0301a 1_2", 1, "e\u0301a")]
    public void ADoubleClick_SelectsAWord(string text, int index, string expected)
    {
        (int start, int end) = StyledText.Parse(text).FindWord(index);
        Assert.That(text[start..end], Is.EqualTo(expected));
    }

    // The text block itself is what says how each letter looks, whatever the tags are.
    [Test]
    public void AnyText_LooksTheSameAfterItIsWrittenAgain()
    {
        var random = new Random(20261228);
        string[] parts =
        [
            "a", "bc", "日本", "\n", "\r\n", "\r", " ", "<", ">", "<b>", "</b>", "<bold>", "</bold>", "<weight=300>", "</weight>", "<#ff0000>", "<#0f0>", "</#>",
            "<color=blue>", "</color>", "<size=20>", "<size=48.5>", "<size=x>", "</size>", "<i>", "</i>", "<style=normal>", "</style>",
            "<font=Roboto>", "<font=Unknown>", "</font>", "<cspace=3>", "<cspace=10%>", "</cspace>", "<stroke=red,2>", "</stroke>",
            "<ruby=よみ>", "<ruby=a>", "</ruby>", "</ruby>", "<ruby>",
            "<noparse>", "</noparse>", "<single-line>", "</single-line>", "<unknown>", "</unknown>", "<>",
        ];
        Assert.Multiple(() =>
        {
            for (int i = 0; i < 4000; i++)
            {
                string source = string.Concat(random.GetItems(parts, random.Next(1, 14)));
                StyledText text = StyledText.Parse(source);
                string written = text.ToSource();
                Assert.That(StyledText.Parse(written), Is.EqualTo(text), source);
                Assert.That(Draw(written), Is.EqualTo(Draw(source)), $"{source} became {written}");
                // The carets of the picture are found by the same indexes.
                Assert.That(CountCarets(source, (TextWrapping)(i % 4), (WritingMode)(i / 4 % 2)), Is.EqualTo(text.Text.Length + 1), source);
            }
        });
    }

    private static int CountCarets(string source, TextWrapping wrapping, WritingMode mode)
    {
        var block = new TextBlock
        {
            Text = { Value = source },
            FontFamily = { Value = TypefaceProvider.Typeface().FontFamily },
            Wrapping = { Value = wrapping },
            BoxWidth = { Value = 150 },
            BoxHeight = { Value = 150 },
            WritingMode = { Value = mode },
        };
        using TextBlock.Resource text = block.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        return text.CreateCharacterMap().Length + 1;
    }

    // Any edit of it gives what was asked for.
    [Test]
    public void AnEditedText_IsReadBackAsItIs()
    {
        var random = new Random(28122026);
        string[] typed = ["x", "<", ">", "<b>", "</noparse>", "日", "\n", "", "a<c", "d>e", "<<>>"];
        (LetterTag Kind, string?[] Tags)[] tags =
        [
            (LetterTag.Weight, [null, "<b>", "<weight=300>"]), (LetterTag.Color, [null, "<#ff0000>", "<#00ff00>"]), (LetterTag.Size, [null, "<size=30>"]),
        ];
        StyledText text = StyledText.Parse("<b>ab</b><ruby=よみ>cd</ruby><#0000ff>ef</#><ruby=a>gh</ruby><ruby=a>ij</ruby>");
        Assert.Multiple(() =>
        {
            for (int i = 0; i < 3000; i++)
            {
                int start = random.Next(text.Text.Length + 1);
                int length = random.Next(Math.Min(4, text.Text.Length - start) + 1);
                if (random.Next(2) == 0)
                {
                    string inserted = text.Text.Length > 40 ? "" : typed[random.Next(typed.Length)];
                    text = text.Replace(start, length, inserted, text.GetTypingStyle(start));
                }
                else
                {
                    (LetterTag kind, string?[] choices) = tags[random.Next(tags.Length)];
                    string? tag = choices[random.Next(choices.Length)];
                    text = text.ChangeTag(start, length, kind, _ => tag);
                }

                string source = text.ToSource();
                Assert.That(StyledText.Parse(source), Is.EqualTo(text), source);
                Assert.That(string.Concat(Draw(source).Select(letter => letter.Letter)), Is.EqualTo(text.Text), source);
            }
        });
    }

    private static List<(char Letter, string Look)> Draw(string source)
    {
        var tokenizer = new FormattedTextTokenizer(source);
        tokenizer.Tokenize();
        var builder = new TextElementsBuilder(TestFonts.Manager, new FormattedTextInfo(
            new Typeface(TestFonts.Manager.DefaultTypeface.FontFamily, FontStyle.Normal, FontWeight.Regular), 72, null, 0, null));
        builder.AppendTokens(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tokenizer.Result));
        var letters = new List<(char, string)>();
        var readings = new List<TextRuby>();
        foreach (TextElement element in builder.Items)
        {
            if (element.Ruby is { } ruby && element.Text.Length > 0 && !readings.Contains(ruby)) readings.Add(ruby);
            string color = element.Brush is SolidColorBrush.Resource solid ? solid.Color.ToString() : "";
            string look = $"{element.FontFamily.Name} {element.FontWeight} {element.FontStyle} {element.Size} {element.Spacing} {color} {element.Pen?.Thickness} {element.IgnoreLineBreaks} {element.Ruby?.Reading} {(element.Ruby is null ? 0 : readings.IndexOf(element.Ruby) + 1)}";
            // A line break is one letter, however it is written.
            letters.AddRange(element.Text.Replace("\r\n", "\n").Replace('\r', '\n').Select(letter => (letter, look)));
        }

        return letters;
    }
}
