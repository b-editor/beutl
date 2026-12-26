using System.Text.Json;

namespace Beutl.UnitTests.Core;

public class ReadableJsonEncoderTests
{
    private static readonly JsonSerializerOptions s_options = new() { Encoder = ReadableJsonEncoder.Instance };

    // The relaxed encoder of System.Text.Encodings.Web escapes the ideographic space, the emoji and the kanji outside
    // the BMP here.
    [Test]
    public void NonAsciiText_IsWrittenAsItIs()
    {
        const string Text = "字幕「こんにちは」　全角空白😀𠮷é";

        Assert.That(JsonSerializer.Serialize(Text, s_options), Is.EqualTo($"\"{Text}\""));
        Assert.That(
            JsonSerializer.Serialize(new Dictionary<string, string> { [Text] = Text }, s_options),
            Is.EqualTo($"{{\"{Text}\":\"{Text}\"}}")
        );
    }

    [Test]
    public void WhatJsonNeedsEscaped_IsEscaped()
    {
        string json = JsonSerializer.Serialize("a\"b\\c\nd\te\u0001f\u007Fg\u2028h<i>&'", s_options);

        Assert.That(
            json,
            Is.EqualTo(
                """
                "a\"b\\c\nd\te\u0001f\u007Fg\u2028h<i>&'"
                """
            )
        );
    }

    [Test]
    public void Text_ReadsBackAsItWas()
    {
        string[] texts = ["こんにちは　😀 \"quoted\" \\ \r\n\t\0", "𠮷野家 \u0085 \u2029 end"];

        foreach (string text in texts)
        {
            string json = JsonSerializer.Serialize(text, s_options);

            Assert.That(JsonSerializer.Deserialize<string>(json), Is.EqualTo(text));
        }
    }

    // JsonSerializer refuses a value nested more than 64 levels deep, which the raw text of an element never did.
    [Test]
    public void Write_KeepsTextAndDeepNesting()
    {
        string json = new string('[', 100) + "\"字幕　😀\"" + new string(']', 100);
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 200 });

        Assert.That(ReadableJsonEncoder.Write(document.RootElement), Is.EqualTo(json));
        Assert.That(
            ReadableJsonEncoder.Write(System.Text.Json.Nodes.JsonValue.Create("字幕　😀")!),
            Is.EqualTo("\"字幕　😀\"")
        );
    }

    // A lone surrogate is not text; the JSON still has to parse.
    [Test]
    public void LoneSurrogate_StillGivesValidJson()
    {
        string json = JsonSerializer.Serialize("a\uD83Db", s_options);

        Assert.That(() => JsonDocument.Parse(json).Dispose(), Throws.Nothing);
    }

    // Long text is escaped in chunks, so a pair or an escape can fall on the edge of one.
    [Test]
    public void LongText_ReadsBackAsItWas()
    {
        string text = string.Concat(Enumerable.Repeat("あ😀\"\n𠮷", 5000));

        Assert.That(JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(text, s_options)), Is.EqualTo(text));
    }
}
