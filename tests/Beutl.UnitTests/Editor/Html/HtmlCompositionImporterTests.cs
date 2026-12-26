using Beutl.Audio;
using Beutl.Editor.Html;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlCompositionImporterTests
{
    private const string Composition = """
        <!doctype html>
        <html>
        <head>
        <style>
          #root { position: relative; width: 1920px; height: 1080px; background: #101010; }
          .clip { position: absolute; inset: 0; }
          #title { z-index: 5; }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="result" class="clip" data-start="intro + 0.5" data-duration="3" data-track-index="1">Result</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
          <video id="demo" src="./media/demo.mp4" data-start="result" data-duration="2" data-has-audio="true" data-media-start="1.5" data-playback-rate="2"></video>
          <img id="logo" src="logo.png" data-start="0">
          <audio id="music" src="m.mp3" data-start="0" data-duration="8" data-volume="0.5"></audio>
          <div id="card" data-composition-id="card" data-composition-src="compositions/card.html" data-start="7" data-duration="3"></div>
        </div>
        </body>
        </html>
        """;

    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-import-").FullName;
        _file = Path.Combine(_folder, "index.html");
        File.WriteAllText(_file, Composition);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void Each_clip_is_an_element_with_its_own_start_length_and_layer_and_the_page_is_under_them()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);

        Element At(string name) => import.Elements.Single(e => e.Name.Value == name);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                import.Elements.Select(e => e.Name.Value),
                Is.EqualTo(
                    new[] { "index", "intro", "result", "title", "demo", "demo (audio)", "logo", "music", "card" }
                )
            );
            Assert.That(At("index").ZIndex.Value, Is.Zero);
            Assert.That(At("index").Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(At("index").Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

            Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(At("intro").Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(
                At("result").Start.Value,
                Is.EqualTo(MediaTime.FromSeconds(3.5)),
                "it follows the end of 'intro' by half a second"
            );
            Assert.That(At("demo").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6.5)));
            Assert.That(At("card").Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));

            // Lane 1 is layer 2, over the page's layer 0 and its own lane 0; 'title' paints above the clips it plays with.
            Assert.That(At("intro").ZIndex.Value, Is.EqualTo(2));
            Assert.That(At("result").ZIndex.Value, Is.EqualTo(2), "it plays after 'intro', so its lane is its layer");
            Assert.That(At("demo").ZIndex.Value, Is.EqualTo(1), "it asks for no lane and plays with nothing under it");
            Assert.That(
                At("demo (audio)").ZIndex.Value,
                Is.EqualTo(At("demo").ZIndex.Value + 1),
                "the sound of a video is under its picture"
            );
            Assert.That(At("logo").ZIndex.Value, Is.EqualTo(3), "it paints above 'intro', which it plays with");
            Assert.That(
                At("title").ZIndex.Value,
                Is.EqualTo(5),
                "z-index 5 paints above all that it plays with, and lane 2 is not that high"
            );
        }
    }

    [Test]
    public void A_clip_the_page_draws_holds_a_page_that_draws_that_clip_and_the_page_holds_the_page_without_clips()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        Element intro = import.Elements.Single(e => e.Name.Value == "intro");
        Element page = import.Elements.Single(e => e.Name.Value == "index");

        var introClip = (HtmlClip)intro.Objects.Single();
        var pageClip = (HtmlClip)page.Objects.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(introClip.ClipId.Value, Is.EqualTo("intro"));
            Assert.That(introClip.IsEnabled.Value, Is.True);
            Assert.That(introClip.Source.Value!.Uri.LocalPath, Is.EqualTo(_file));
            Assert.That(introClip.Width.Value, Is.EqualTo(1280), "the size the composition says it has");
            Assert.That(introClip.Height.Value, Is.EqualTo(720));
            Assert.That(pageClip.ClipId.Value, Is.Empty);
            Assert.That(HtmlCompositionElements.FindTie(intro), Is.SameAs(introClip));
        }
    }

    [Test]
    public void The_elements_that_draw_the_page_hold_the_variables_it_declares_at_their_defaults_and_media_elements_hold_none()
    {
        File.WriteAllText(
            _file,
            Composition.Replace(
                "<html>",
                """<html data-composition-variables='[{"id":"title","type":"string","default":"Hello"},{"id":"size","type":"number","default":48}]'>"""
            )
        );

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file, InPlaceBrowser.Services);

        var drawing = import
            .Elements.Select(e =>
                (Element: e, Clips: e.Objects.OfType<HtmlClip>().Where(c => c.IsEnabled.Value).ToList())
            )
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                drawing.Where(d => d.Clips.Count == 1).Select(d => d.Element.Name.Value),
                Is.EqualTo(new[] { "index", "intro", "result", "title", "card" })
            );
            foreach ((Element element, List<HtmlClip> clips) in drawing.Where(d => d.Clips.Count == 1))
            {
                Assert.That(
                    clips[0].Variables.Select(v => v.Name.Value),
                    Is.EqualTo(new[] { "title", "size" }),
                    element.Name.Value
                );
                Assert.That(
                    ((HtmlTextVariable)clips[0].Variables[0]).Value.Value,
                    Is.EqualTo("Hello"),
                    element.Name.Value
                );
                Assert.That(
                    ((HtmlNumberVariable)clips[0].Variables[1]).Value.Value,
                    Is.EqualTo(48f),
                    element.Name.Value
                );
            }

            Assert.That(
                import
                    .Elements.SelectMany(e => e.Objects.OfType<HtmlClip>().Where(c => !c.IsEnabled.Value))
                    .SelectMany(c => c.Variables),
                Is.Empty
            );
        }
    }

    [Test]
    public void A_lane_far_beyond_what_a_timeline_shows_is_bounded_and_adding_the_composition_returns()
    {
        File.WriteAllText(
            _file,
            Composition.Replace(
                """data-start="1" data-duration="4" data-track-index="2">Title""",
                """data-start="1" data-duration="4" data-track-index="1000000000">Title"""
            )
        );

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        Element title = import.Elements.Single(e => e.Name.Value == "title");

        // The lane is what the timeline draws, and not what decides the picture; the layers are walked one by one on the way in.
        Assert.That(title.ZIndex.Value, Is.LessThanOrEqualTo(HtmlClipLayers.MaxLane + 1));
        Assert.That(import.Plan.Notes, Has.Some.Contain("title").And.Some.Contain("data-track-index"));

        var scene = new Scene(1920, 1080, "s");
        Task adding = Task.Run(() =>
            HtmlCompositionImporter.Add(
                scene,
                import,
                e => new Uri(Path.Combine(_folder, e.Id.Value.ToString("N") + ".belm")),
                autoAdjustDuration: true
            )
        );
        Assert.That(adding.Wait(TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(scene.Children.Max(e => e.ZIndex.Value), Is.LessThanOrEqualTo(HtmlClipLayers.MaxLane + 1));
    }

    [Test]
    public void A_file_larger_than_a_composition_can_be_is_a_page_and_is_not_read_to_find_out()
    {
        string large = Path.Combine(_folder, "large.html");
        using (FileStream stream = File.Create(large))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Composition));
            // What follows the markup is not text, and the clips are all at the start, where reading would find them.
            stream.SetLength(HtmlCompositionPlanner.MaxFileBytes + 1);
        }

        Assert.That(SceneFileImporter.HasClips(_file), Is.True);
        Assert.That(SceneFileImporter.HasClips(large), Is.False);
    }

    [Test]
    public void A_length_that_is_only_a_guess_does_not_decide_how_long_the_page_is()
    {
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <video id="demo" src="a.mp4" data-start="8" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        File.WriteAllBytes(Path.Combine(_folder, "a.mp4"), []);
        string file = Path.Combine(_folder, "guess.html");

        // Where the media cannot be measured, the clip lasts the default, which ends after the composition does.
        HtmlCompositionPlan guessed = HtmlCompositionPlanner.Plan(file, Page);
        HtmlCompositionPlan measured = HtmlCompositionPlanner.Plan(file, Page, _ => 6);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(guessed.Elements.Single(e => e.ClipId == "demo").LengthIsGuess, Is.True);
            Assert.That(
                guessed.Elements[0].Length,
                Is.EqualTo(MediaTime.FromSeconds(10)),
                "a guess does not make the page longer"
            );
            Assert.That(
                measured.Elements[0].Length,
                Is.EqualTo(MediaTime.FromSeconds(14)),
                "a length that is known does"
            );
        }
    }

    [Test]
    public void A_composition_that_says_no_length_lasts_as_long_as_its_clips_do_even_when_the_length_of_one_is_a_guess()
    {
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-width="1280" data-height="720">
              <section id="known" data-start="0" data-duration="KNOWN"></section>
              <video id="demo" src="a.mp4" data-start="START" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        File.WriteAllBytes(Path.Combine(_folder, "a.mp4"), []);
        string file = Path.Combine(_folder, "nolength.html");
        string With(string known, string start) => Page.Replace("KNOWN", known).Replace("START", start);

        HtmlCompositionPlan atZero = HtmlCompositionPlanner.Plan(file, With("0.5", "0"));
        HtmlCompositionPlan later = HtmlCompositionPlanner.Plan(file, With("0.5", "3"));
        HtmlCompositionPlan beyond = HtmlCompositionPlanner.Plan(file, With("9", "0"));
        HtmlCompositionPlan measured = HtmlCompositionPlanner.Plan(file, With("0.5", "3"), _ => 6);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                atZero.Elements[0].Length,
                Is.EqualTo(MediaTime.FromSeconds(5)),
                "the page is not shorter than the clip that plays on"
            );
            Assert.That(atZero.Elements[0].LengthIsGuess, Is.True, "and it is said that it is a guess");
            Assert.That(later.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(8)));
            Assert.That(
                beyond.Elements[0].Length,
                Is.EqualTo(MediaTime.FromSeconds(9)),
                "a length that is known is longer than the guess"
            );
            Assert.That(beyond.Elements[0].LengthIsGuess, Is.False);
            Assert.That(measured.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(9)));
            Assert.That(measured.Elements[0].LengthIsGuess, Is.False, "a length that is measured is not a guess");
        }
    }

    [Test]
    public void A_video_whose_file_is_not_local_has_no_element_for_its_sound()
    {
        File.WriteAllText(
            _file,
            """
            <div id="r" data-composition-id="c" data-start="0" data-duration="4">
              <video id="web" src="https://example.com/a.mp4" data-start="0" data-duration="2" data-has-audio="true"></video>
              <video id="here" src="a.mp4" data-start="0" data-duration="2" data-has-audio="true"></video>
            </div>
            """
        );

        HtmlCompositionPlan plan = HtmlCompositionPlanner.PlanFile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                plan.Elements.Where(e => e.Role == HtmlElementRole.Audio).Select(e => e.ClipId),
                Is.EqualTo(new[] { "here" }),
                "the page draws the video that it can load, and has no sound of it to give"
            );
            Assert.That(
                plan.Elements.Where(e => e.Role == HtmlElementRole.Clip).Select(e => e.ClipId),
                Is.EqualTo(new[] { "web", "here" })
            );
        }
    }

    [Test]
    public void The_variables_of_a_page_larger_than_a_composition_can_be_are_not_read_to_find_them()
    {
        const string Markup =
            """<html data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'><body></body></html>""";
        string small = Path.Combine(_folder, "small.html");
        File.WriteAllText(small, Markup);
        string large = Path.Combine(_folder, "large-variables.html");
        using (FileStream stream = File.Create(large))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Markup));
            // What follows the markup is not text, and the declaration is at the start, where reading would find it.
            stream.SetLength(HtmlCompositionPlanner.MaxFileBytes + 1);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                SceneFileImporter.CreatePageClip(small).Variables.Select(v => v.Name.Value),
                Is.EqualTo(new[] { "title" })
            );
            Assert.That(SceneFileImporter.CreatePageClip(large).Variables, Is.Empty);
        }
    }

    [Test]
    public void Media_clips_are_elements_of_Beutls_own_media_with_the_clip_tied_beside_them_and_switched_off()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file, InPlaceBrowser.Services);
        Element Named(string name) => import.Elements.Single(e => e.Name.Value == name);

        SourceVideo video = Named("demo").Objects.OfType<SourceVideo>().Single();
        SourceSound companion = Named("demo (audio)").Objects.OfType<SourceSound>().Single();
        SourceImage image = Named("logo").Objects.OfType<SourceImage>().Single();
        SourceSound music = Named("music").Objects.OfType<SourceSound>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(video.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "media", "demo.mp4")));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)), "data-media-start");
            Assert.That(video.Speed.Value, Is.EqualTo(200f), "data-playback-rate 2 is 200 percent");
            Assert.That(companion.Source.Value!.Uri.LocalPath, Is.EqualTo(video.Source.Value.Uri.LocalPath));
            Assert.That(companion.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "logo.png")));
            Assert.That(music.Gain.Value, Is.EqualTo(50f), "data-volume 0.5 is 50 percent");

            foreach (string name in new[] { "demo", "demo (audio)", "logo", "music" })
            {
                HtmlClip tie = Named(name).Objects.OfType<HtmlClip>().Single();
                Assert.That(tie.ClipId.Value, Is.EqualTo(name.Replace(" (audio)", "")));
                Assert.That(tie.IsEnabled.Value, Is.False, $"the clip beside the media of '{name}' draws nothing");
            }

            Assert.That(import.Groups, Has.Count.EqualTo(1));
            Assert.That(
                import.Groups[0],
                Is.EquivalentTo(new[] { Named("demo").Id.Value, Named("demo (audio)").Id.Value })
            );
        }
    }

    [Test]
    public void The_parts_of_the_composition_are_told_by_what_the_elements_hold()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file, InPlaceBrowser.Services);
        var scene = new Scene(1920, 1080, "s");
        HtmlCompositionImporter.Add(
            scene,
            import,
            e => new Uri(Path.Combine(_folder, e.Id.Value.ToString("N") + ".belm")),
            autoAdjustDuration: true
        );

        List<HtmlCompositionElements.TiedElement> tied = HtmlCompositionElements.Find(scene, _file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tied, Has.Count.EqualTo(import.Elements.Count));
            Assert.That(tied.Single(t => t.Content == HtmlElementContent.Page).ClipId, Is.Empty);
            Assert.That(
                tied.Where(t => t.Content == HtmlElementContent.Sound).Select(t => t.ClipId),
                Is.EquivalentTo(new[] { "demo", "music" })
            );
            Assert.That(tied.Single(t => t.Content == HtmlElementContent.Video).ClipId, Is.EqualTo("demo"));
            Assert.That(tied.Single(t => t.Content == HtmlElementContent.Image).ClipId, Is.EqualTo("logo"));
            Assert.That(
                tied.Where(t => t.Content == HtmlElementContent.Drawn).Select(t => t.ClipId),
                Is.EquivalentTo(new[] { "intro", "result", "title", "card" })
            );
            Assert.That(HtmlCompositionElements.FindPaths(scene), Is.EqualTo(new[] { _file }));
            Assert.That(HtmlCompositionElements.Find(scene, Path.Combine(_folder, "other.html")), Is.Empty);
        }
    }

    [Test]
    public void The_composition_is_added_above_what_the_scene_holds_without_moving_in_time()
    {
        var scene = new Scene(1920, 1080, "s");
        var existing = new Element
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 4 },
        };
        existing.AddObject(new Beutl.Graphics.Shapes.RectShape());
        scene.Children.Add(existing);

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        HtmlCompositionImporter.Add(
            scene,
            import,
            e => new Uri(Path.Combine(_folder, e.Id.Value.ToString("N") + ".belm")),
            autoAdjustDuration: true
        );

        Element page = scene.Children.Single(e => e.Name.Value == "index");
        Element intro = scene.Children.Single(e => e.Name.Value == "intro");
        Element result = scene.Children.Single(e => e.Name.Value == "result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.ZIndex.Value, Is.EqualTo(5), "above the layer 4 that the scene had");
            Assert.That(intro.ZIndex.Value, Is.EqualTo(7));
            Assert.That(intro.Start.Value, Is.EqualTo(MediaTime.Zero), "the composition's time is the scene's");
            Assert.That(result.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(scene.Groups, Has.Count.EqualTo(1));
            Assert.That(
                import.Elements.All(e => e.Uri is not null),
                Is.True,
                "every element has the file it is saved to"
            );
        }
    }

    [Test]
    public void A_composition_whose_clips_have_no_length_of_their_own_lasts_to_the_end_of_it()
    {
        File.WriteAllText(
            _file,
            """
            <div id="r" data-composition-id="c" data-start="0" data-duration="8">
              <section id="a" data-start="2"></section>
              <section id="b" data-start="0" data-duration="0"></section>
            </div>
            """
        );

        HtmlCompositionPlan plan = HtmlCompositionPlanner.PlanFile(_file);
        HtmlPlannedElement a = plan.Elements.Single(e => e.ClipId == "a");
        HtmlPlannedElement b = plan.Elements.Single(e => e.ClipId == "b");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(a.Length, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(
                b.Length.ToSeconds(),
                Is.GreaterThan(0).And.LessThan(0.1),
                "an element has a length even when the clip says 0"
            );
            Assert.That(plan.Notes, Is.Not.Empty);
        }
    }

    [Test]
    public void The_media_of_a_video_that_does_not_say_how_long_it_plays_is_asked_for_its_length()
    {
        File.WriteAllText(
            _file,
            """
            <div id="r" data-composition-id="c" data-start="0">
              <video id="v" src="clips/a.mp4" data-start="1" data-media-start="2"></video>
              <img id="after" src="x.png" data-start="v">
            </div>
            """
        );
        var asked = new List<string>();

        HtmlCompositionPlan plan = HtmlCompositionPlanner.PlanFile(_file, path =>
        {
            asked.Add(path);
            return 12;
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked, Is.EqualTo(new[] { Path.Combine(_folder, "clips", "a.mp4") }));
            Assert.That(plan.Elements.Single(e => e.ClipId == "v").Length, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(plan.Elements.Single(e => e.ClipId == "after").Start, Is.EqualTo(MediaTime.FromSeconds(11)));
        }
    }

    [Test]
    public void Media_behind_a_link_is_not_read_wherever_the_link_leads()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Creating a link needs a privilege on Windows.");
        }

        string outside = Directory.CreateTempSubdirectory("html-import-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.png"), "x");
            File.CreateSymbolicLink(Path.Combine(_folder, "file-link.png"), Path.Combine(outside, "secret.png"));
            Directory.CreateSymbolicLink(Path.Combine(_folder, "folder-link"), outside);
            File.WriteAllText(Path.Combine(_folder, "inside.png"), "x");
            File.CreateSymbolicLink(Path.Combine(_folder, "inside-link.png"), Path.Combine(_folder, "inside.png"));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(HtmlCompositionPlanner.ResolveLocalPath(_folder, "file-link.png"), Is.Null);
                Assert.That(HtmlCompositionPlanner.ResolveLocalPath(_folder, "folder-link/secret.png"), Is.Null);
                Assert.That(
                    HtmlCompositionPlanner.ResolveLocalPath(_folder, "inside-link.png"),
                    Is.Null,
                    "a link is not followed even where it stays inside"
                );
                Assert.That(
                    HtmlCompositionPlanner.ResolveLocalPath(_folder, "inside.png"),
                    Is.Not.Null,
                    "the file itself is"
                );
            }
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public void A_clip_whose_media_is_outside_the_folder_stays_in_the_page()
    {
        File.WriteAllText(
            _file,
            """
            <div id="r" data-composition-id="c" data-start="0" data-duration="4">
              <video id="v" src="../elsewhere/a.mp4" data-start="0" data-duration="2"></video>
              <img id="i" src="//server/share/a.png" data-start="0" data-duration="2">
            </div>
            """
        );

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(import.Elements.SelectMany(e => e.Objects).OfType<SourceVideo>(), Is.Empty);
            Assert.That(import.Elements.SelectMany(e => e.Objects).OfType<SourceImage>(), Is.Empty);
            var page = (HtmlClip)import.Elements.Single(e => e.Name.Value == "v").Objects.Single();
            Assert.That(
                page.ClipId.Value,
                Is.EqualTo("v"),
                "the page draws the clip, as it does any clip it has to draw itself"
            );
            Assert.That(page.IsEnabled.Value, Is.True);
        }
    }

    [Test]
    public void A_file_of_clips_that_follow_each_other_without_end_is_read_without_running_out_of_stack()
    {
        var html = new System.Text.StringBuilder("<div id=\"r\" data-composition-id=\"c\" data-start=\"0\">");
        const int count = HtmlCompositionReader.MaxClips;
        // Each clip follows the one that comes after it in the file, so the first has to wait for all the others.
        for (int i = 0; i < count; i++)
        {
            html.Append(
                $"<div id=\"c{i}\" data-start=\"{(i == count - 1 ? "0" : $"c{i + 1}")}\" data-duration=\"0.5\"></div>"
            );
        }

        html.Append("</div>");
        HtmlComposition composition = HtmlCompositionReader.Read(html.ToString());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Clips, Has.Count.EqualTo(count));
            Assert.That(composition.Clips[0].Start, Is.EqualTo((count - 1) * 0.5).Within(1e-6));
            Assert.That(composition.Clips.All(c => c.IsStartResolved), Is.True);
        }
    }

    [Test]
    public void A_file_with_more_clips_than_a_timeline_can_hold_reads_the_first_ones_and_says_so()
    {
        var html = new System.Text.StringBuilder("<div id=\"r\" data-composition-id=\"c\" data-start=\"0\">");
        for (int i = 0; i < HtmlCompositionReader.MaxClips + 50; i++)
        {
            html.Append($"<div id=\"c{i}\" data-start=\"0\" data-duration=\"1\"></div>");
        }

        HtmlComposition composition = HtmlCompositionReader.Read(html.ToString());

        Assert.That(composition.Clips, Has.Count.EqualTo(HtmlCompositionReader.MaxClips));
        Assert.That(composition.Notes, Is.Not.Empty);
    }

    [Test]
    public void A_selector_of_many_descendants_over_a_deep_page_is_matched_in_a_moment()
    {
        // Sixteen parts: the last matches, the ones between can each be satisfied by any of nine hundred ancestors, and the first
        // never is. Tried every way, that is more than any machine does.
        var html = new System.Text.StringBuilder("<style>");
        html.Append("section.never ")
            .Append(string.Join(' ', Enumerable.Repeat("div", 14)))
            .Append(" span { z-index: 9 }</style>");
        html.Append("<div id=\"r\" data-composition-id=\"c\" data-start=\"0\">");
        for (int i = 0; i < 900; i++)
        {
            html.Append("<div>");
        }

        html.Append("<span id=\"s\" data-start=\"0\" data-duration=\"1\"></span>");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        HtmlComposition composition = HtmlCompositionReader.Read(html.ToString());

        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        Assert.That(composition.Clips.Select(c => c.ZIndex), Is.All.Null);
    }

    [Test]
    public void A_file_that_is_far_larger_than_any_composition_is_refused_before_it_is_read()
    {
        using (FileStream stream = File.Create(_file))
        {
            stream.SetLength(HtmlCompositionPlanner.MaxFileBytes + 1);
        }

        Assert.That(() => HtmlCompositionPlanner.PlanFile(_file), Throws.TypeOf<IOException>());
    }

    [TestCase("assets/a.png", true)]
    [TestCase("./assets/a.png?v=2#x", true)]
    [TestCase("assets/a%20b.png", true)]
    [TestCase("assets/../a.png", true)]
    [TestCase("https://example.com/a.png", false)]
    [TestCase("data:image/png;base64,AAAA", false)]
    [TestCase("", false)]
    [TestCase("../outside.png", false)]
    [TestCase("assets/../../outside.png", false)]
    [TestCase("/etc/hosts", false)]
    [TestCase("file:///etc/hosts", false)]
    [TestCase("file://server/share/a.mp4", false)]
    [TestCase("//server/share/a.mp4", false)]
    [TestCase("\\\\server\\share\\a.mp4", false)]
    public void Only_a_local_file_below_the_folder_is_a_source_of_media(string src, bool local)
    {
        string? path = HtmlCompositionPlanner.ResolveLocalPath(_folder, src);

        Assert.That(path is not null, Is.EqualTo(local));
        if (local)
        {
            Assert.That(path, Does.StartWith(_folder));
        }
    }
}
