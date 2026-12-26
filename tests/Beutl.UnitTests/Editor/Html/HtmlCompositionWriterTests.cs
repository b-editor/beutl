using System.Text.Json;
using Beutl.Editor.Html;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlCompositionWriterTests
{
    // Odd on purpose: every quote style, a comment, a script that mentions a clip, a style rule with !important, uneven spaces.
    private const string Page = """
        <!doctype html>
        <html lang="en" data-composition-variables='[{"id":"title","type":"string","label":"見出し","default":"Hello"},{"id":"size","type":"number","default":48},{"id":"bare","type":"string"}]'>
        <head>
        <!-- keep me, <div id="ghost" data-start="1"> -->
        <style>
          #title { z-index: 4 }
          .over { z-index: 9 !important; }
        </style>
        <script>
          window.__hf = { duration: 10, seek(t) { var s = '<div id="fake" data-start="9">'; } };
        </script>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10">
          <section id="intro"   class="clip"  data-start="0"   data-duration="3"  data-track-index="1">Intro</section>
          <section id='next' class="clip" data-start='intro + 0.5' data-duration=3 data-track-index=1 style="color: red">Next</section>
          <section id="title" class="clip" data-start="1" data-duration="4">Title</section>
          <section id="hot" class="clip over" data-start="2" data-duration="2"></section>
          <video id="v" src="a.mp4" data-start="next" data-has-audio="true" data-media-start="2" muted></video>
          <img id="i" src="b.png" data-start="1" />
          <p id="plain">untimed</p>
        </div>
        </body>
        </html>
        """;

    // The part of the text that differs: what the original had there, and what the edit has put in its place.
    private static (string Before, string After) Changed(string before, string after)
    {
        int prefix = 0;
        while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (
            suffix < before.Length - prefix
            && suffix < after.Length - prefix
            && before[before.Length - 1 - suffix] == after[after.Length - 1 - suffix]
        )
        {
            suffix++;
        }

        return (
            before.Substring(prefix, before.Length - prefix - suffix),
            after.Substring(prefix, after.Length - prefix - suffix)
        );
    }

    // The text after an edit is the text before with one fragment put in place of another, and is nothing else than that.
    private static void AssertOnlyChange(string before, string after, string oldFragment, string newFragment)
    {
        Assert.That(before.Split(oldFragment).Length, Is.EqualTo(2), "the fragment is in the original once");
        Assert.That(after, Is.EqualTo(before.Replace(oldFragment, newFragment, StringComparison.Ordinal)));
    }

    private static string Apply(string html, params HtmlClipEdit[] edits)
    {
        HtmlWriteResult result = HtmlCompositionWriter.Apply(html, edits);
        Assert.That(result.Problems, Is.Empty);
        return result.Text;
    }

    // An attribute written without quotes has no place for a space, which a start that follows a clip and a declaration after another have.
    private const string Unquoted =
        """<div id="r" data-composition-id="c" data-start="0" data-duration="20"><div id="a" data-start=0 data-duration=3></div><div id="b" data-start=a data-duration=2 style=color:red></div><div id="c2" data-start=0 data-duration=2 style=z-index:2></div></div>""";

    [Test]
    public void A_start_that_follows_a_clip_is_quoted_when_the_attribute_had_no_quotes_and_the_value_needs_them()
    {
        string after = Apply(Unquoted, new HtmlClipEdit("b") { Start = 5 });

        HtmlClipInfo b = HtmlCompositionReader.Read(after).Clips.Single(c => c.Id == "b");
        using (Assert.EnterMultipleScope())
        {
            AssertOnlyChange(Unquoted, after, "data-start=a data-duration=2", "data-start=\"a + 2\" data-duration=2");
            Assert.That(b.ReferenceId, Is.EqualTo("a"), "it still follows the clip");
            Assert.That(b.ReferenceOffset, Is.EqualTo(2).Within(1e-9));
            Assert.That(b.Start, Is.EqualTo(5).Within(1e-9));
        }
    }

    [Test]
    public void A_number_is_written_as_it_is_where_the_attribute_had_no_quotes()
    {
        string after = Apply(Unquoted, new HtmlClipEdit("a") { Start = 1.5, Duration = 4 });

        AssertOnlyChange(
            Unquoted,
            after,
            "id=\"a\" data-start=0 data-duration=3>",
            "id=\"a\" data-start=1.5 data-duration=4>"
        );
    }

    [Test]
    public void A_declaration_that_is_added_to_a_style_without_quotes_goes_in_with_quotes_around_the_whole_value()
    {
        string after = Apply(Unquoted, new HtmlClipEdit("b") { ZIndex = 7 });

        HtmlClipInfo b = HtmlCompositionReader.Read(after).Clips.Single(c => c.Id == "b");
        using (Assert.EnterMultipleScope())
        {
            AssertOnlyChange(Unquoted, after, "style=color:red>", "style=\"color:red; z-index: 7\">");
            Assert.That(b.ZIndex, Is.EqualTo(7));
        }
    }

    [Test]
    public void The_z_index_of_a_style_without_quotes_is_replaced_in_place()
    {
        string after = Apply(Unquoted, new HtmlClipEdit("c2") { ZIndex = 6 });

        AssertOnlyChange(Unquoted, after, "style=z-index:2>", "style=z-index:6>");
    }

    [Test]
    public void Moving_a_clip_changes_the_value_of_its_start_and_nothing_else()
    {
        string after = Apply(Page, new HtmlClipEdit("intro") { Start = 1.25 });

        AssertOnlyChange(
            Page,
            after,
            """<section id="intro"   class="clip"  data-start="0"   data-duration="3" """,
            """<section id="intro"   class="clip"  data-start="1.25"   data-duration="3" """
        );
    }

    [Test]
    public void A_start_that_follows_a_clip_keeps_following_it_and_only_the_offset_changes()
    {
        // 'intro' ends at 3, so 'next' started at 3.5: half a second after it.
        using (Assert.EnterMultipleScope())
        {
            AssertOnlyChange(
                Page,
                Apply(Page, new HtmlClipEdit("next") { Start = 4.5 }),
                "data-start='intro + 0.5'",
                "data-start='intro + 1.5'"
            );
            AssertOnlyChange(
                Page,
                Apply(Page, new HtmlClipEdit("next") { Start = 3 }),
                "data-start='intro + 0.5'",
                "data-start='intro'"
            );
            AssertOnlyChange(
                Page,
                Apply(Page, new HtmlClipEdit("next") { Start = 2.75 }),
                "data-start='intro + 0.5'",
                "data-start='intro - 0.25'"
            );
        }
    }

    [Test]
    public void A_clip_that_follows_a_clip_that_is_trimmed_in_the_same_edit_is_measured_from_the_new_end()
    {
        string after = Apply(
            Page,
            new HtmlClipEdit("intro") { Duration = 2 },
            new HtmlClipEdit("next") { Start = 3.5 }
        );

        // intro now ends at 2, so a start of 3.5 is 1.5 seconds after it; the clip that follows 'next' is not touched.
        Assert.That(
            after,
            Does.Contain("data-duration=\"2\"  data-track-index=\"1\">Intro")
                .And.Contain("data-start='intro + 1.5'")
                .And.Contain("data-start=\"next\"")
        );
        HtmlComposition read = HtmlCompositionReader.Read(after);
        Assert.That(read.Clips.Single(c => c.Id == "next").Start, Is.EqualTo(3.5).Within(1e-9));
    }

    // The start of "b" is measured from a clip that is gone, that of "c" from "b", those of "d" and "e" from each other, that of "f" from a clip that
    // has no length, and that of "g" from a video that is away and is measured from a clip that is gone.
    private const string Lost = """
        <div data-composition-id="c" data-duration="20">
          <div id="b" data-start="gone + 1" data-duration="2"></div>
          <div id="c" data-start="b" data-duration="2"></div>
          <div id="d" data-start="e" data-duration="2"></div>
          <div id="e" data-start="d - 1" data-duration="2"></div>
          <div id="open" data-start="0"></div>
          <div id="f" data-start="open + 2" data-duration="2"></div>
          <video id="v" src="away.mp4" data-start="gone"></video>
          <div id="g" data-start="v + 1" data-duration="2"></div>
        </div>
        """;

    [TestCase("b", "gone + 1")]
    [TestCase("c", "b")]
    [TestCase("e", "d - 1")]
    [TestCase("f", "open + 2")]
    [TestCase("g", "v + 1")]
    public void Moving_a_clip_whose_start_leads_to_no_time_writes_the_seconds(string id, string start) =>
        AssertOnlyChange(
            Lost,
            Apply(Lost, new HtmlClipEdit(id) { Start = 6.5 }),
            $"id=\"{id}\" data-start=\"{start}\"",
            $"id=\"{id}\" data-start=\"6.5\""
        );

    [TestCase("b", "c")]
    [TestCase("d", "e")]
    public void Clips_whose_starts_lead_to_no_time_are_where_they_are_put_when_they_are_moved_together(
        string first,
        string second
    )
    {
        string after = Apply(Lost, new HtmlClipEdit(first) { Start = 3 }, new HtmlClipEdit(second) { Start = 7 });

        double StartOf(string id) => HtmlCompositionReader.Read(after).Clips.Single(c => c.Id == id).Start;
        Assert.That((StartOf(first), StartOf(second)), Is.EqualTo((3.0, 7.0)));
    }

    [Test]
    public void A_clip_goes_on_following_one_that_is_given_a_length_by_the_same_edit()
    {
        string after = Apply(Lost, new HtmlClipEdit("open") { Duration = 4 }, new HtmlClipEdit("f") { Start = 7 });

        Assert.That(
            after,
            Does.Contain("id=\"open\" data-start=\"0\" data-duration=\"4\"")
                .And.Contain("id=\"f\" data-start=\"open + 3\"")
        );
    }

    [TestCase("b")]
    [TestCase("c")]
    public void Moving_a_clip_that_waits_for_the_length_of_a_video_leaves_it_waiting(string id)
    {
        const string Waiting =
            """<div data-composition-id="c" data-duration="20"><video id="v" src="away.mp4" data-start="0"></video><div id="b" data-start="v + 1" data-duration="2"></div><div id="c" data-start="b" data-duration="2"></div></div>""";

        HtmlWriteResult result = HtmlCompositionWriter.Apply(Waiting, [new HtmlClipEdit(id) { Start = 6.5 }]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Is.EqualTo(Waiting));
            Assert.That(result.Problems, Has.One.Contains($"'{id}' follows"));
        }
    }

    [Test]
    public void Trimming_a_clip_changes_the_value_of_its_duration_whatever_the_quotes()
    {
        using (Assert.EnterMultipleScope())
        {
            AssertOnlyChange(
                Page,
                Apply(Page, new HtmlClipEdit("intro") { Duration = 2.5 }),
                "data-start=\"0\"   data-duration=\"3\"",
                "data-start=\"0\"   data-duration=\"2.5\""
            );
            AssertOnlyChange(
                Page,
                Apply(Page, new HtmlClipEdit("next") { Duration = 4.125 }),
                "data-duration=3 data-track-index=1",
                "data-duration=4.125 data-track-index=1"
            );
        }
    }

    [Test]
    public void An_attribute_a_clip_does_not_have_is_added_at_the_end_of_its_tag()
    {
        string withDuration = Apply(Page, new HtmlClipEdit("v") { Duration = 2 });
        string withTrack = Apply(Page, new HtmlClipEdit("title") { TrackIndex = 2 });
        string selfClosing = Apply(Page, new HtmlClipEdit("i") { Duration = 4, TrackIndex = 3 });

        using (Assert.EnterMultipleScope())
        {
            AssertOnlyChange(
                Page,
                withDuration,
                "data-media-start=\"2\" muted>",
                "data-media-start=\"2\" muted data-duration=\"2\">"
            );
            AssertOnlyChange(
                Page,
                withTrack,
                "<section id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\">",
                "<section id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\" data-track-index=\"2\">"
            );
            Assert.That(
                selfClosing,
                Does.Contain("""<img id="i" src="b.png" data-start="1" data-duration="4" data-track-index="3" />""")
            );
        }
    }

    [Test]
    public void The_layer_of_a_clip_is_its_track_index_and_a_z_index_in_its_own_style()
    {
        string noStyle = Apply(Page, new HtmlClipEdit("title") { ZIndex = 7 });
        string otherStyle = Apply(Page, new HtmlClipEdit("next") { ZIndex = 7 });
        string important = Apply(Page, new HtmlClipEdit("hot") { ZIndex = 5 });

        using (Assert.EnterMultipleScope())
        {
            AssertOnlyChange(
                Page,
                noStyle,
                "data-start=\"1\" data-duration=\"4\">Title",
                "data-start=\"1\" data-duration=\"4\" style=\"z-index: 7\">Title"
            );
            AssertOnlyChange(Page, otherStyle, "style=\"color: red\"", "style=\"color: red; z-index: 7\"");
            Assert.That(
                important,
                Does.Contain("style=\"z-index: 5 !important\""),
                "a rule that is !important is answered the same way"
            );
        }

        HtmlComposition read = HtmlCompositionReader.Read(noStyle);
        Assert.That(
            read.Clips.Single(c => c.Id == "title").ZIndex,
            Is.EqualTo(7),
            "the page then reads the clip at its new place"
        );
    }

    [Test]
    public void A_z_index_that_the_style_attribute_has_is_replaced_in_its_value_only()
    {
        const string html =
            """<div id="r" data-composition-id="c" data-start="0"><div id="a" data-start="0" data-duration="1" style="color:red;z-index:3;margin:0"></div><div id="b" data-start="0" data-duration="1" style='z-index : 3 ; color:red'></div><div id="c" data-start="0" data-duration="1" style="color:red;"></div></div>""";
        string after = Apply(
            html,
            new HtmlClipEdit("a") { ZIndex = 5 },
            new HtmlClipEdit("b") { ZIndex = 6 },
            new HtmlClipEdit("c") { ZIndex = 8 }
        );

        Assert.That(
            after,
            Does.Contain("style=\"color:red;z-index:5;margin:0\"")
                .And.Contain("style='z-index : 6 ; color:red'")
                .And.Contain("style=\"color:red; z-index: 8;\"")
        );
    }

    [Test]
    public void An_edit_that_changes_nothing_gives_the_text_back_as_it_was()
    {
        HtmlWriteResult result = HtmlCompositionWriter.Apply(
            Page,
            [
                new HtmlClipEdit("intro")
                {
                    Start = 0,
                    Duration = 3,
                    TrackIndex = 1,
                },
                new HtmlClipEdit("next") { Start = 3.5, Duration = 3 },
                new HtmlClipEdit("hot") { ZIndex = 9 },
            ]
        );

        Assert.That(result.Text, Is.EqualTo(Page));
        Assert.That(result.IsChanged(Page), Is.False);
    }

    [Test]
    public void A_clip_the_composition_does_not_have_is_reported_and_nothing_is_changed()
    {
        HtmlWriteResult result = HtmlCompositionWriter.Apply(
            Page,
            [
                new HtmlClipEdit("ghost") { Start = 1 },
                new HtmlClipEdit("fake") { Start = 1 },
                new HtmlClipEdit("plain") { Start = 1 },
            ]
        );

        Assert.That(result.Text, Is.EqualTo(Page));
        Assert.That(
            result.Problems,
            Has.Count.EqualTo(3),
            "a clip in a comment or a script, or without data-start, is no clip"
        );
    }

    [Test]
    public void A_media_clip_keeps_its_offset_rate_and_volume_in_the_attributes_HyperFrames_reads()
    {
        string after = Apply(
            Page,
            new HtmlClipEdit("v")
            {
                MediaStart = 4.5,
                PlaybackRate = 2,
                Volume = 0.5,
            }
        );

        Assert.That(
            after,
            Does.Contain("data-media-start=\"4.5\" muted data-playback-rate=\"2\" data-volume=\"0.5\">")
                .Or.Contain("data-media-start=\"4.5\" data-playback-rate=\"2\" data-volume=\"0.5\" muted>")
        );
        HtmlClipInfo v = HtmlCompositionReader.Read(after).Clips.Single(c => c.Id == "v");
        Assert.That((v.MediaStart, v.PlaybackRate, v.Volume), Is.EqualTo((4.5, 2.0, 0.5)));
    }

    [Test]
    public void Seconds_are_written_with_at_most_six_places_and_no_zeros_at_the_end()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HtmlCompositionWriter.FormatSeconds(0), Is.EqualTo("0"));
            Assert.That(HtmlCompositionWriter.FormatSeconds(-0.0000001), Is.EqualTo("0"));
            Assert.That(HtmlCompositionWriter.FormatSeconds(1.5), Is.EqualTo("1.5"));
            Assert.That(HtmlCompositionWriter.FormatSeconds(1d / 24), Is.EqualTo("0.041667"));
            Assert.That(HtmlCompositionWriter.FormatSeconds(10), Is.EqualTo("10"));
            Assert.That(HtmlCompositionWriter.FormatSeconds(3600.25), Is.EqualTo("3600.25"));
            Assert.That(HtmlCompositionWriter.FormatReference("a", 0), Is.EqualTo("a"));
            Assert.That(HtmlCompositionWriter.FormatReference("a", 2), Is.EqualTo("a + 2"));
            Assert.That(HtmlCompositionWriter.FormatReference("a", -0.5), Is.EqualTo("a - 0.5"));
        }
    }

    [Test]
    public void What_is_written_is_read_back_as_what_was_asked_and_every_other_clip_is_as_it_was()
    {
        HtmlComposition before = HtmlCompositionReader.Read(Page);
        string after = Apply(
            Page,
            new HtmlClipEdit("title")
            {
                Start = 2.5,
                Duration = 1.25,
                TrackIndex = 3,
                ZIndex = 11,
            }
        );
        HtmlComposition read = HtmlCompositionReader.Read(after);
        HtmlClipInfo title = read.Clips.Single(c => c.Id == "title");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                (title.Start, title.Duration, title.TrackIndex, title.ZIndex),
                Is.EqualTo((2.5, (double?)1.25, (int?)3, (int?)11))
            );
            foreach (HtmlClipInfo other in before.Clips.Where(c => c.Id != "title"))
            {
                Assert.That(read.Clips.Single(c => c.Id == other.Id), Is.EqualTo(other), other.Id);
            }
        }
    }

    [Test]
    public void The_default_of_a_variable_is_replaced_where_it_stands_and_the_rest_of_the_attribute_is_left()
    {
        var defaults = new Dictionary<string, JsonElement>
        {
            ["title"] = JsonSerializer.SerializeToElement("さようなら"),
            ["size"] = JsonSerializer.SerializeToElement(72.5),
        };

        HtmlWriteResult result = HtmlCompositionWriter.SetVariableDefaults(Page, defaults);

        Assert.That(result.Problems, Is.Empty);
        Assert.That(
            result.Text,
            Does.Contain(
                """data-composition-variables='[{"id":"title","type":"string","label":"見出し","default":"さようなら"},{"id":"size","type":"number","default":72.5},{"id":"bare","type":"string"}]'"""
            )
        );
        Assert.That(
            Page.Replace("\"default\":\"Hello\"", "\"default\":\"さようなら\"")
                .Replace("\"default\":48", "\"default\":72.5"),
            Is.EqualTo(result.Text)
        );
    }

    [Test]
    public void A_variable_without_a_default_gets_one_and_a_variable_that_is_not_declared_is_reported()
    {
        HtmlWriteResult result = HtmlCompositionWriter.SetVariableDefaults(
            Page,
            new Dictionary<string, JsonElement>
            {
                ["bare"] = JsonSerializer.SerializeToElement(true),
                ["missing"] = JsonSerializer.SerializeToElement(1),
            }
        );

        Assert.That(result.Text, Does.Contain("""{"id":"bare","type":"string", "default": true}"""));
        Assert.That(result.Problems, Has.Count.EqualTo(1));
        Assert.That(result.Problems[0], Does.Contain("missing"));
    }

    [Test]
    public void A_declaration_in_an_attribute_with_character_references_is_written_in_the_same_notation()
    {
        const string html =
            "<html data-composition-variables=\"[{&quot;id&quot;:&quot;t&quot;,&quot;default&quot;:&quot;A &amp; B&quot;},{&quot;id&quot;:&quot;n&quot;,&quot;default&quot;:1}]\"><body></body></html>";

        HtmlWriteResult result = HtmlCompositionWriter.SetVariableDefaults(
            html,
            new Dictionary<string, JsonElement>
            {
                ["t"] = JsonSerializer.SerializeToElement("say \"hi\" & go"),
                ["n"] = JsonSerializer.SerializeToElement(2),
            }
        );

        Assert.That(
            result.Text,
            Is.EqualTo(
                "<html data-composition-variables=\"[{&quot;id&quot;:&quot;t&quot;,&quot;default&quot;:&quot;say \\&quot;hi\\&quot; &amp; go&quot;},{&quot;id&quot;:&quot;n&quot;,&quot;default&quot;:2}]\"><body></body></html>"
            )
        );
        Assert.That(
            HtmlVariableDeclarationTestHelper.Defaults(result.Text),
            Is.EqualTo(new[] { "say \"hi\" & go", "2" })
        );
    }

    [Test]
    public void A_variable_declared_twice_is_changed_where_it_is_declared_first()
    {
        const string html =
            """<html data-composition-variables='[{"id":"a","default":1}]'><body><div data-composition-variables='[{"id":"a","default":1}]'></div></body></html>""";

        HtmlWriteResult result = HtmlCompositionWriter.SetVariableDefaults(
            html,
            new Dictionary<string, JsonElement> { ["a"] = JsonSerializer.SerializeToElement(5) }
        );

        Assert.That(
            result.Text,
            Is.EqualTo(
                """<html data-composition-variables='[{"id":"a","default":5}]'><body><div data-composition-variables='[{"id":"a","default":1}]'></div></body></html>"""
            )
        );
    }
}

// The values that a reader of declarations would take from a text: what the tests above compare the written text with.
internal static class HtmlVariableDeclarationTestHelper
{
    public static string[] Defaults(string html)
    {
        HtmlDocument document = HtmlDocument.Parse(html);
        var list = new List<string>();
        foreach (HtmlElement element in document.Elements)
        {
            if (element.GetValue("data-composition-variables") is { } json)
            {
                using JsonDocument parsed = JsonDocument.Parse(json);
                foreach (JsonElement entry in parsed.RootElement.EnumerateArray())
                {
                    JsonElement value = entry.GetProperty("default");
                    list.Add(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText());
                }
            }
        }

        return [.. list];
    }
}
