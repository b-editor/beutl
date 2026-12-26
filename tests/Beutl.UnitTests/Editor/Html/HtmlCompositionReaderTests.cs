using Beutl.Editor.Html;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlCompositionReaderTests
{
    private const string Sample = """
        <!doctype html>
        <html lang="en" data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'>
        <head>
        <style>
          body { margin: 0; }
          #root { position: relative; width: 1920px; height: 1080px; background: #0a0a0a; }
          .clip { position: absolute; inset: 0; }
          .over { z-index: 5; }
          /* #intro { z-index: 99 } */
        </style>
        <script>window.__hf = { duration: 10, seek(t) { if (t < 1) { document.write("<b data-start='9' id='fake'>"); } } };</script>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1920" data-height="1080">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="result" class="clip over" data-start="intro + 0.5" data-duration="3" data-track-index="2">R</section>
          <video id="demo" src="./a.mp4" data-start="result" data-has-audio="true" data-media-start="2" muted></video>
          <img id="logo" src="logo.png" data-start="1">
          <audio id="music" src="m.mp3" data-start="0" data-duration="8"></audio>
          <div id="card" data-composition-id="card" data-composition-src="compositions/card.html" data-start="6" data-duration="4"><span id="inner" data-start="0" data-duration="1"></span></div>
          <p id="plain">untimed</p>
        </div>
        <template><div id="templated" data-start="0" data-duration="1"></div></template>
        </body>
        </html>
        """;

    [Test]
    public void The_top_level_timed_clips_with_an_id_are_the_clips()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Id, Is.EqualTo("main"));
            Assert.That(composition.Width, Is.EqualTo(1920));
            Assert.That(composition.Height, Is.EqualTo(1080));
            Assert.That(composition.RootDuration, Is.EqualTo(10));
            Assert.That(
                composition.Clips.Select(c => c.Id),
                Is.EqualTo(new[] { "intro", "result", "demo", "logo", "music", "card" })
            );
            Assert.That(
                composition.Clips.Select(c => c.Kind),
                Is.EqualTo(
                    new[]
                    {
                        HtmlClipKind.Element,
                        HtmlClipKind.Element,
                        HtmlClipKind.Video,
                        HtmlClipKind.Image,
                        HtmlClipKind.Audio,
                        HtmlClipKind.Composition,
                    }
                )
            );
        }
    }

    [Test]
    public void A_relative_start_follows_the_end_of_the_clip_it_names()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => 10);
        HtmlClipInfo result = composition.Clips.Single(c => c.Id == "result");
        HtmlClipInfo demo = composition.Clips.Single(c => c.Id == "demo");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Start, Is.EqualTo(3.5).Within(1e-9));
            Assert.That(result.ReferenceId, Is.EqualTo("intro"));
            Assert.That(result.ReferenceOffset, Is.EqualTo(0.5));
            Assert.That(result.IsStartResolved, Is.True);
            Assert.That(demo.Start, Is.EqualTo(6.5).Within(1e-9));
            Assert.That(demo.ReferenceId, Is.EqualTo("result"));
        }
    }

    [Test]
    public void Media_say_how_long_they_play_from_the_file_when_the_markup_does_not()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, src => src == "./a.mp4" ? 10 : null);
        HtmlClipInfo demo = composition.Clips.Single(c => c.Id == "demo");
        HtmlClipInfo logo = composition.Clips.Single(c => c.Id == "logo");
        HtmlClipInfo music = composition.Clips.Single(c => c.Id == "music");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                demo.Duration,
                Is.EqualTo(8).Within(1e-9),
                "the file's length less where the clip starts in it"
            );
            Assert.That(demo.IsDurationDeclared, Is.False);
            Assert.That(demo.MediaStart, Is.EqualTo(2));
            Assert.That(demo.HasAudio, Is.True);
            Assert.That(demo.Source, Is.EqualTo("./a.mp4"));
            Assert.That(logo.Duration, Is.EqualTo(HtmlCompositionReader.DefaultImageSeconds));
            Assert.That(music.Duration, Is.EqualTo(8));
            Assert.That(music.IsDurationDeclared, Is.True);
        }
    }

    // A page whose variables name files, and one clip of it.
    private static string BoundPage(string clip) => $$"""
        <html data-composition-variables='[
          {"id":"logo","type":"image","default":"bound.png"}, {"id":"clip","type":"string","default":"bound.mp4"},
          {"id":"voice","type":"string","default":"bound.mp3"}, {"id":"empty","type":"string","default":""},
          {"id":"count","type":"number","default":2}]'>
        <body><div data-composition-id="m">{{clip}}</div></body>
        </html>
        """;

    // The default of the variable that data-var-src names is the file, as the page gives it; with no text to give, the src is.
    [TestCase("""<img id="a" data-start="0" data-var-src="logo" src="a.png">""", "bound.png")]
    [TestCase("""<video id="a" data-start="0" data-var-src="clip"></video>""", "bound.mp4")]
    [TestCase("""<audio id="a" data-start="0" data-var-src="voice" src="a.mp3"></audio>""", "bound.mp3")]
    [TestCase("""<video id="a" data-start="0"><source data-var-src="clip" src="a.mp4"></video>""", "bound.mp4")]
    [TestCase(
        """<video id="a" data-start="0"><source src="a.mp4"><source data-var-src="clip" src="b.mp4"></video>""",
        "a.mp4"
    )]
    [TestCase("""<img id="a" data-start="0" data-var-src="empty" src="a.png">""", "a.png")]
    [TestCase("""<img id="a" data-start="0" data-var-src="count" src="a.png">""", "a.png")]
    [TestCase("""<img id="a" data-start="0" data-var-src="undeclared" src="a.png">""", "a.png")]
    public void A_media_clip_takes_its_file_from_the_variable_of_its_data_var_src(string clip, string file)
    {
        HtmlComposition composition = HtmlCompositionReader.Read(BoundPage(clip));

        Assert.That(composition.Clips.Single().Source, Is.EqualTo(file));
    }

    [Test]
    public void The_declaration_that_is_read_is_the_one_that_a_changed_value_is_written_to()
    {
        // A declaration that the page does not have, being in a comment, is not the one.
        string html =
            "<!-- <html data-composition-variables='[{\"id\":\"logo\",\"default\":\"old.png\"}]'> -->\n"
            + BoundPage("""<img id="a" data-start="0" data-var-src="logo" src="a.png">""");

        Assert.That(HtmlCompositionReader.Read(html).Clips.Single().Source, Is.EqualTo("bound.png"));
    }

    [Test]
    public void A_video_that_does_not_say_how_long_it_plays_lasts_as_long_as_the_file_of_its_variable()
    {
        string html = BoundPage("""<video id="a" data-start="0" data-var-src="clip" src="a.mp4"></video>""");

        HtmlComposition composition = HtmlCompositionReader.Read(html, src => src == "bound.mp4" ? 5 : 3);

        Assert.That(composition.Clips.Single().Duration, Is.EqualTo(5));
    }

    [Test]
    public void A_clip_that_follows_a_clip_of_unknown_length_has_no_start()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => null);
        HtmlClipInfo demo = composition.Clips.Single(c => c.Id == "demo");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(demo.Duration, Is.Null);
            Assert.That(demo.IsStartResolved, Is.True, "it follows 'result', which has a length");
        }

        const string html = """
            <div id="r" data-composition-id="c" data-start="0">
              <video id="v" src="v.mp4" data-start="0"></video>
              <div id="after" data-start="v" data-duration="1"></div>
            </div>
            """;
        HtmlClipInfo after = HtmlCompositionReader.Read(html, _ => null).Clips.Single(c => c.Id == "after");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.IsStartResolved, Is.False);
            Assert.That(after.Start, Is.Zero);
        }
    }

    [Test]
    public void Clips_that_follow_each_other_in_a_circle_have_no_start_and_say_so()
    {
        const string html = """
            <div id="r" data-composition-id="c" data-start="0">
              <div id="a" data-start="b" data-duration="1"></div>
              <div id="b" data-start="a" data-duration="1"></div>
            </div>
            """;
        HtmlComposition composition = HtmlCompositionReader.Read(html);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Clips.Any(c => c.IsStartResolved), Is.False);
            Assert.That(composition.Notes, Is.Not.Empty);
        }
    }

    [Test]
    public void What_a_nested_composition_holds_and_what_a_template_holds_are_not_clips()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => 10);

        Assert.That(
            composition.Clips.Select(c => c.Id),
            Does.Not.Contain("inner").And.Not.Contain("templated").And.Not.Contain("fake")
        );
    }

    [Test]
    public void The_z_index_comes_from_the_rules_of_the_page_and_the_style_attribute()
    {
        const string html = """
            <style>
              .a { z-index: 2 }
              #b { z-index: 3 }
              .a.hot { z-index: 9 }
              div > #e { z-index: 4 }
              #g { z-index: 7 !important }
              @media (min-width: 10px) { #c { z-index: 50 } }
            </style>
            <div id="r" data-composition-id="c" data-start="0">
              <div id="a" class="a" data-start="0" data-duration="1"></div>
              <div id="b" class="a" data-start="0" data-duration="1"></div>
              <div id="c" data-start="0" data-duration="1" style="z-index: 12"></div>
              <div id="d" class="a hot" data-start="0" data-duration="1" style="z-index:auto"></div>
              <div id="e" data-start="0" data-duration="1"></div>
              <div id="f" data-start="0" data-duration="1" style="color: red; z-index: -1"></div>
              <div id="g" data-start="0" data-duration="1" style="z-index: 1"></div>
              <div id="h" data-start="0" data-duration="1"></div>
            </div>
            """;
        HtmlComposition composition = HtmlCompositionReader.Read(html);
        int? Z(string id) => composition.Clips.Single(c => c.Id == id).ZIndex;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Z("a"), Is.EqualTo(2));
            Assert.That(Z("b"), Is.EqualTo(3), "an id outweighs a class");
            Assert.That(Z("c"), Is.EqualTo(12), "the style attribute, and not the media query that is not read");
            Assert.That(Z("d"), Is.Null, "z-index: auto in the style attribute");
            Assert.That(Z("e"), Is.EqualTo(4), "a child combinator");
            Assert.That(Z("f"), Is.EqualTo(-1));
            Assert.That(Z("g"), Is.EqualTo(7), "!important in a rule beats the style attribute");
            Assert.That(Z("h"), Is.Null);
        }
    }

    [Test]
    public void A_comment_mark_in_a_string_of_a_style_sheet_hides_no_rule()
    {
        const string html = """
            <style>
              .a::after { content: "/*" }
              #a { z-index: 5 } /* a real comment */
            </style>
            <div id="r" data-composition-id="c" data-start="0">
              <div id="a" data-start="0" data-duration="1"></div>
            </div>
            """;

        Assert.That(HtmlCompositionReader.Read(html).Clips.Single().ZIndex, Is.EqualTo(5));
    }

    [TestCase("12.5", null, 12.5)]
    [TestCase("  3 ", null, 3)]
    [TestCase("intro", "intro", 0)]
    [TestCase("intro + 2", "intro", 2)]
    [TestCase("intro - 0.5", "intro", -0.5)]
    [TestCase("intro+1", "intro", 1)]
    [TestCase("intro -1.25", "intro", -1.25)]
    [TestCase("scene-2", "scene-2", 0)]
    [TestCase("a.b:c - 1", "a.b:c", -1)]
    public void Data_start_is_read_as_HyperFrames_reads_it(string text, string? reference, double value)
    {
        Assert.That(HtmlCompositionReader.TryParseStart(text, out string? referenceId, out double parsed), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(referenceId, Is.EqualTo(reference));
            Assert.That(parsed, Is.EqualTo(value));
        }
    }

    [TestCase("")]
    [TestCase("intro +")]
    [TestCase("intro * 2")]
    [TestCase("+ 2")]
    [TestCase("a b + 2")]
    public void A_data_start_that_is_not_in_the_grammar_is_refused(string text)
    {
        Assert.That(HtmlCompositionReader.TryParseStart(text, out _, out _), Is.False);
    }

    [Test]
    public void The_negative_start_of_an_absolute_clip_is_held_at_zero_as_HyperFrames_holds_it()
    {
        const string html =
            """<div id="r" data-composition-id="c" data-start="0"><div id="a" data-start="-2" data-duration="1"></div></div>""";

        Assert.That(HtmlCompositionReader.Read(html).Clips.Single().Start, Is.Zero);
    }

    [Test]
    public void Without_a_composition_id_the_body_is_the_root()
    {
        const string html =
            """<html><body><div id="a" data-start="1" data-duration="2"></div><div id="b" data-start="0" data-duration="1"></div></body></html>""";
        HtmlComposition composition = HtmlCompositionReader.Read(html);

        Assert.That(composition.Clips.Select(c => c.Id), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(composition.Length, Is.EqualTo(3));
    }

    [Test]
    public void The_same_id_on_two_timed_elements_makes_one_clip_of_the_first()
    {
        const string html =
            """<div id="r" data-composition-id="c" data-start="0"><div id="a" data-start="1" data-duration="2"></div><div id="a" data-start="5" data-duration="1"></div></div>""";
        HtmlComposition composition = HtmlCompositionReader.Read(html);

        Assert.That(composition.Clips, Has.Count.EqualTo(1));
        Assert.That(composition.Clips[0].Start, Is.EqualTo(1));
        Assert.That(composition.Notes, Is.Not.Empty);
    }

    [Test]
    public void Tags_are_read_for_where_they_are_in_the_text()
    {
        const string html =
            "<div id=\"a\" data-x=1 data-y = 'two' hidden>t</div><br/><svg><path d=\"M0\"/></svg><script>var s = '<div id=\"no\">';</script><p id=b>x";
        HtmlDocument document = HtmlDocument.Parse(html);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                document.Elements.Select(e => e.Name),
                Is.EqualTo(new[] { "div", "br", "svg", "path", "script", "p" })
            );
            HtmlElement div = document.Elements[0];
            Assert.That(div.GetValue("id"), Is.EqualTo("a"));
            Assert.That(div.GetValue("data-x"), Is.EqualTo("1"));
            Assert.That(div.GetValue("data-y"), Is.EqualTo("two"));
            Assert.That(div.GetValue("hidden"), Is.Empty);
            Assert.That(div.GetValue("missing"), Is.Null);
            HtmlAttribute y = div.Find("data-y")!;
            Assert.That(html.Substring(y.ValueStart, y.ValueEnd - y.ValueStart), Is.EqualTo("two"));
            Assert.That(y.Quote, Is.EqualTo('\''));
            Assert.That(
                html.Substring(div.Start, div.End - div.Start),
                Is.EqualTo("<div id=\"a\" data-x=1 data-y = 'two' hidden>t</div>")
            );
            Assert.That(
                document.Elements[3].Parent!.Name,
                Is.EqualTo("svg"),
                "a self-closing tag in SVG closes itself"
            );
            Assert.That(document.Elements[5].Parent, Is.Null, "the script's text is not markup");
            Assert.That(document.Elements[5].GetValue("id"), Is.EqualTo("b"));
        }
    }

    [Test]
    public void Attribute_values_are_decoded_for_reading_and_left_alone_in_the_text()
    {
        const string html = "<div id=\"a\" data-v=\"[{&quot;id&quot;:&quot;t&quot;}]\"></div>";
        HtmlElement div = HtmlDocument.Parse(html).Elements[0];

        Assert.That(div.GetValue("data-v"), Is.EqualTo("[{\"id\":\"t\"}]"));
    }

    [Test]
    public void Clips_that_overlap_stack_in_paint_order_and_clips_that_do_not_share_a_row()
    {
        var clips = new[]
        {
            new HtmlClipLayerInput("bg", 0, 10, -1, 0, null),
            new HtmlClipLayerInput("one", 0, 4, null, 1, null),
            new HtmlClipLayerInput("two", 4, 8, null, 2, null),
            new HtmlClipLayerInput("over", 3, 5, 5, 3, null),
        };

        IReadOnlyDictionary<string, int> layers = HtmlClipLayers.Assign(clips);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(layers["bg"], Is.EqualTo(1));
            Assert.That(layers["one"], Is.EqualTo(2));
            Assert.That(layers["two"], Is.EqualTo(2), "it starts as the other ends");
            Assert.That(layers["over"], Is.EqualTo(3), "above the two it plays with, which paint below it");
        }
    }

    [Test]
    public void Clips_that_overlap_by_a_millisecond_or_less_share_a_row()
    {
        var clips = new[]
        {
            new HtmlClipLayerInput("a", 0, 1.0005, null, 0, null),
            new HtmlClipLayerInput("b", 1, 2.002, null, 1, null),
            new HtmlClipLayerInput("c", 2, 3, null, 2, null),
        };

        IReadOnlyDictionary<string, int> layers = HtmlClipLayers.Assign(clips);

        Assert.That((layers["a"], layers["b"], layers["c"]), Is.EqualTo((1, 1, 2)), "b and c overlap by 2 ms");
    }

    [Test]
    public void A_lane_is_the_layer_where_the_paint_order_allows_it_and_is_raised_where_it_does_not()
    {
        var clips = new[]
        {
            new HtmlClipLayerInput("a", 0, 4, null, 0, 3),
            new HtmlClipLayerInput("b", 2, 6, null, 1, 1),
            new HtmlClipLayerInput("c", 8, 9, null, 2, 0),
        };

        IReadOnlyDictionary<string, int> layers = HtmlClipLayers.Assign(clips);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                layers["a"],
                Is.EqualTo(4),
                "lane 3 is layer 4, below the page's layer 0 and the lanes before it"
            );
            Assert.That(layers["b"], Is.EqualTo(5), "it paints above a, which it plays with, so lane 1 is not enough");
            Assert.That(layers["c"], Is.EqualTo(1), "it plays with nothing");
        }
    }

    [Test]
    public void The_sound_of_a_video_is_right_under_the_picture()
    {
        var clips = new[]
        {
            new HtmlClipLayerInput("v", 0, 5, null, 0, null),
            new HtmlClipLayerInput("v#audio", 0, 5, null, 0, null, SubOrder: 1),
            new HtmlClipLayerInput("w", 6, 8, null, 1, null),
        };

        IReadOnlyDictionary<string, int> layers = HtmlClipLayers.Assign(clips);

        Assert.That(layers["v"], Is.EqualTo(1));
        Assert.That(layers["v#audio"], Is.EqualTo(2));
        Assert.That(layers["w"], Is.EqualTo(1));
    }

    [Test]
    public void A_clip_that_has_no_layer_left_under_a_locked_one_does_not_share_the_layer_of_that()
    {
        HtmlPlacedClip Clip(string key, int order, int layer, HtmlClipReading reading) =>
            new(new HtmlClipLayerInput(key, 0, 5, null, order, null), layer, IsSound: false, reading);

        IReadOnlyDictionary<string, int> moved = HtmlClipLayers.Rearrange([
            Clip("first", 0, 1, HtmlClipReading.Same),
            Clip("second", 1, 5, HtmlClipReading.Relayered),
            Clip("locked", 2, 2, HtmlClipReading.Held),
        ]);

        Assert.That(moved, Is.EqualTo(new Dictionary<string, int> { ["second"] = 3 }));
    }

    [Test]
    public void However_a_file_changes_the_clips_that_play_together_are_in_paint_order_and_no_other_clip_moves()
    {
        var random = new Random(6098);
        HtmlClipLayerInput Clip(int order) =>
            new(
                order.ToString(),
                random.Next(12) / 2d,
                0,
                random.Next(3) == 0 ? random.Next(-2, 3) : null,
                order,
                random.Next(3) == 0 ? null : random.Next(6)
            );
        HtmlClipLayerInput Timed(HtmlClipLayerInput clip) => clip with { End = clip.Start + (random.Next(1, 7) / 2d) };
        bool InWay(HtmlPlacedClip a, HtmlPlacedClip b)
        {
            if (!HtmlClipLayers.Overlaps(a.Clip, b.Clip) || a.Layer == b.Layer)
                return a.Layer == b.Layer && HtmlClipLayers.Overlaps(a.Clip, b.Clip);
            bool under = (a.Clip.ZIndex ?? 0, a.Clip.Order).CompareTo((b.Clip.ZIndex ?? 0, b.Clip.Order)) < 0;
            return !a.IsSound && !b.IsSound && under != a.Layer < b.Layer;
        }

        for (int round = 0; round < 200; round++)
        {
            HtmlClipLayerInput[] file = [.. Enumerable.Range(0, 7).Select(i => Timed(Clip(i)))];
            IReadOnlyDictionary<string, int> first = HtmlClipLayers.Assign(file);
            HtmlPlacedClip[] placed =
            [
                .. file.Select(
                    (clip, i) => new HtmlPlacedClip(clip, first[clip.Key], i % 4 == 0, HtmlClipReading.Same)
                ),
            ];
            for (int edit = 0; edit < 10; edit++)
            {
                int index = random.Next(placed.Length);
                HtmlPlacedClip changed = placed[index];
                HtmlClipLayerInput another = Timed(Clip(index));
                placed = [.. placed.Select(clip => clip with { Reading = HtmlClipReading.Same })];
                placed[index] =
                    random.Next(2) == 0
                        ? changed with
                        {
                            Clip = changed.Clip with { Start = another.Start, End = another.End },
                            Reading = HtmlClipReading.Retimed,
                        }
                        : changed with
                        {
                            Clip = changed.Clip with { ZIndex = another.ZIndex, TrackIndex = another.TrackIndex },
                            Reading = HtmlClipReading.Relayered,
                        };

                IReadOnlyDictionary<string, int> moved = HtmlClipLayers.Rearrange(placed);
                Assert.That(
                    changed.IsSound && placed.Any(clip => !clip.IsSound && moved.ContainsKey(clip.Clip.Key)),
                    Is.False,
                    $"round {round}, edit {edit}: a sound moves no picture"
                );

                HtmlPlacedClip[] after =
                [
                    .. placed.Select(clip => clip with { Layer = moved.GetValueOrDefault(clip.Clip.Key, clip.Layer) }),
                ];
                string all = string.Join("\n", after);
                foreach (HtmlPlacedClip a in after)
                {
                    Assert.That(
                        after.Where(b => b.Clip.Key != a.Clip.Key && InWay(a, b)),
                        Is.Empty,
                        $"round {round}, edit {edit}: {a}\n{all}"
                    );
                }

                if (
                    !placed.Any(b => b.Clip.Key != changed.Clip.Key && InWay(placed[index], b))
                    && placed[index].Reading == HtmlClipReading.Retimed
                )
                {
                    Assert.That(moved, Is.Empty, $"round {round}, edit {edit}: nothing was in the way\n{all}");
                }

                placed = after;
            }
        }
    }

    // The page can paint its own background over a clip that has a negative z-index.
    [TestCase(null, null, null, 1)]
    [TestCase(null, 3, null, null)]
    // What the file has put there stays there, for as long as it is under the others.
    [TestCase(-1, null, null, null)]
    [TestCase(-1, -1, null, 0)]
    // A clip that is not seen for that reason is seen again when another one goes under it.
    [TestCase(null, -1, null, 1)]
    public void A_clip_that_goes_under_all_others_goes_no_lower_than_0(
        int? moved,
        int? other,
        int? movedAfter,
        int? otherAfter
    )
    {
        IReadOnlyDictionary<string, int> found = HtmlClipLayers.FindZIndexes([
            new HtmlStackedClip(new HtmlClipLayerInput("other", 0, 5, other, 0, null), 2, IsMoved: false),
            new HtmlStackedClip(new HtmlClipLayerInput("moved", 0, 5, moved, 1, null), 1, IsMoved: true),
        ]);

        Assert.That(
            (
                found.TryGetValue("moved", out int a) ? a : (int?)null,
                found.TryGetValue("other", out int b) ? b : (int?)null
            ),
            Is.EqualTo((movedAfter, otherAfter))
        );
    }

    [Test]
    public void However_clips_are_changed_on_the_timeline_the_page_paints_them_there_and_the_others_in_the_order_that_they_had()
    {
        var random = new Random(6135);
        HtmlClipLayerInput Clip(int order)
        {
            double start = random.Next(12) / 2d;
            return new HtmlClipLayerInput(
                order.ToString(),
                start,
                start + (random.Next(1, 7) / 2d),
                random.Next(3) == 0 ? random.Next(-2, 3) : null,
                order,
                random.Next(3) == 0 ? null : random.Next(6)
            );
        }

        static bool PaintsOver(HtmlClipLayerInput a, HtmlClipLayerInput b) =>
            HtmlClipLayers.PaintOrder.Compare(a, b) > 0;
        int raises = 0,
            circles = 0;
        for (int round = 0; round < 300; round++)
        {
            HtmlClipLayerInput[] file = [.. Enumerable.Range(0, 7).Select(Clip)];
            Dictionary<string, int> layers = HtmlClipLayers.Assign(file).ToDictionary();
            // In some rounds the timeline has no element for one of the clips, or has not taken the last z-index of one yet.
            string? missing = random.Next(3) == 0 ? file[random.Next(file.Length)].Key : null;
            for (int edit = 0; edit < 8; edit++)
            {
                if (random.Next(4) == 0)
                {
                    int index = random.Next(file.Length);
                    file[index] = file[index] with { ZIndex = random.Next(-2, 3) };
                }

                var moved = new HashSet<string>();
                var before = new Dictionary<string, (double Start, double End)>();
                foreach (
                    int index in Enumerable
                        .Range(0, random.Next(1, 4))
                        .Select(_ => random.Next(file.Length))
                        .Distinct()
                        .Where(i => file[i].Key != missing)
                )
                {
                    if (random.Next(2) == 0)
                    {
                        moved.Add(file[index].Key);
                        layers[file[index].Key] = random.Next(1, 10);
                    }

                    if (random.Next(2) == 0)
                    {
                        before[file[index].Key] = (file[index].Start, file[index].End);
                        HtmlClipLayerInput another = Clip(index);
                        file[index] = file[index] with { Start = another.Start, End = another.End };
                    }
                }

                HtmlStackedClip[] clips =
                [
                    .. file.Select(clip => new HtmlStackedClip(
                        clip,
                        clip.Key == missing ? null : layers[clip.Key],
                        moved.Contains(clip.Key),
                        before.TryGetValue(clip.Key, out var time) ? time : null
                    )),
                ];
                static HtmlClipLayerInput Before(HtmlStackedClip clip) =>
                    clip.Before is { } time ? clip.Clip with { Start = time.Start, End = time.End } : clip.Clip;
                bool IsOver(HtmlStackedClip a, HtmlStackedClip b) =>
                    HtmlClipLayers.Overlaps(a.Clip, b.Clip)
                    && (
                        a.IsMoved || b.IsMoved || !HtmlClipLayers.Overlaps(Before(a), Before(b))
                            ? a.Layer > b.Layer
                            : PaintsOver(a.Clip, b.Clip)
                    );
                HtmlStackedClip[] circle = clips;
                while (
                    circle.Where(a => circle.Any(b => IsOver(a, b))).ToArray() is var rest
                    && rest.Length < circle.Length
                )
                {
                    circle = rest;
                }

                IReadOnlyDictionary<string, int> found = HtmlClipLayers.FindZIndexes(clips);

                HtmlClipLayerInput After(HtmlClipLayerInput clip) =>
                    found.TryGetValue(clip.Key, out int z) ? clip with { ZIndex = z } : clip;
                string state = $"round {round}, edit {edit}\n{string.Join("\n", clips)}\n{string.Join(", ", found)}";
                foreach (HtmlStackedClip a in clips)
                {
                    foreach (
                        HtmlStackedClip b in clips.Where(b =>
                            IsOver(a, b)
                            && (
                                a.IsMoved
                                || b.IsMoved
                                || !HtmlClipLayers.Overlaps(Before(a), Before(b))
                                || circle.Length == 0
                            )
                        )
                    )
                    {
                        Assert.That(
                            PaintsOver(After(a.Clip), After(b.Clip)),
                            Is.True,
                            $"{a.Clip.Key} is over {b.Clip.Key}: {state}"
                        );
                    }

                    Assert.That(
                        found.GetValueOrDefault(a.Clip.Key, int.MaxValue),
                        Is.Not.EqualTo(a.Clip.ZIndex ?? 0),
                        $"{a.Clip.Key} is said to need another one: {state}"
                    );
                    int least =
                        a.IsMoved || a.Before is not null ? Math.Min(0, a.Clip.ZIndex ?? 0) : a.Clip.ZIndex ?? 0;
                    Assert.That(
                        After(a.Clip).ZIndex ?? 0,
                        Is.GreaterThanOrEqualTo(least),
                        $"{a.Clip.Key} is raised, if anything, or goes no lower than 0: {state}"
                    );
                }

                if (circle.Length == 0)
                {
                    Assert.That(
                        HtmlClipLayers.FindZIndexes([.. clips.Select(clip => clip with { Clip = After(clip.Clip) })]),
                        Is.Empty,
                        $"nothing is left to do: {state}"
                    );
                    if (!clips.Any(a => clips.Any(b => IsOver(a, b) && !PaintsOver(a.Clip, b.Clip))))
                    {
                        Assert.That(found, Is.Empty, $"nothing was to do: {state}");
                    }
                }

                raises += found.Keys.Count(key => !moved.Contains(key) && !before.ContainsKey(key));
                circles += circle.Length > 0 ? 1 : 0;
                file = [.. file.Select(After)];
            }
        }

        Assert.That(raises, Is.GreaterThan(100));
        Assert.That(circles, Is.GreaterThan(20));
    }
}
