using Beutl.Audio;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Media;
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
            Assert.That(import.Elements.Select(e => e.Name.Value), Is.EqualTo(new[]
            {
                "index", "intro", "result", "title", "demo", "demo (audio)", "logo", "music", "card",
            }));
            Assert.That(At("index").ZIndex.Value, Is.Zero);
            Assert.That(At("index").Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(At("index").Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

            Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(At("intro").Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(At("result").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)), "it follows the end of 'intro' by half a second");
            Assert.That(At("demo").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6.5)));
            Assert.That(At("card").Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));

            // Lane 1 is layer 2, over the page's layer 0 and its own lane 0; 'title' paints above the clips it plays with.
            Assert.That(At("intro").ZIndex.Value, Is.EqualTo(2));
            Assert.That(At("result").ZIndex.Value, Is.EqualTo(2), "it plays after 'intro', so its lane is its layer");
            Assert.That(At("demo").ZIndex.Value, Is.EqualTo(1), "it asks for no lane and plays with nothing under it");
            Assert.That(At("demo (audio)").ZIndex.Value, Is.EqualTo(At("demo").ZIndex.Value + 1), "the sound of a video is under its picture");
            Assert.That(At("logo").ZIndex.Value, Is.EqualTo(3), "it paints above 'intro', which it plays with");
            Assert.That(At("title").ZIndex.Value, Is.EqualTo(5), "z-index 5 paints above all that it plays with, and lane 2 is not that high");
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
    public void Media_clips_are_elements_of_Beutls_own_media_with_the_clip_tied_beside_them_and_switched_off()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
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
            Assert.That(import.Groups[0], Is.EquivalentTo(new[] { Named("demo").Id.Value, Named("demo (audio)").Id.Value }));
        }
    }

    [Test]
    public void The_parts_of_the_composition_are_told_by_what_the_elements_hold()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        var scene = new Scene(1920, 1080, "s");
        HtmlCompositionImporter.Add(scene, import, e => new Uri(Path.Combine(_folder, e.Id.Value.ToString("N") + ".belm")), autoAdjustDuration: true);

        List<HtmlCompositionElements.TiedElement> tied = HtmlCompositionElements.Find(scene, _file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tied, Has.Count.EqualTo(import.Elements.Count));
            Assert.That(tied.Single(t => t.Content == HtmlElementContent.Page).ClipId, Is.Empty);
            Assert.That(tied.Where(t => t.Content == HtmlElementContent.Sound).Select(t => t.ClipId), Is.EquivalentTo(new[] { "demo", "music" }));
            Assert.That(tied.Single(t => t.Content == HtmlElementContent.Video).ClipId, Is.EqualTo("demo"));
            Assert.That(tied.Single(t => t.Content == HtmlElementContent.Image).ClipId, Is.EqualTo("logo"));
            Assert.That(tied.Where(t => t.Content == HtmlElementContent.Drawn).Select(t => t.ClipId), Is.EquivalentTo(new[] { "intro", "result", "title", "card" }));
            Assert.That(HtmlCompositionElements.FindPaths(scene), Is.EqualTo(new[] { _file }));
            Assert.That(HtmlCompositionElements.Find(scene, Path.Combine(_folder, "other.html")), Is.Empty);
        }
    }

    [Test]
    public void The_composition_is_added_above_what_the_scene_holds_without_moving_in_time()
    {
        var scene = new Scene(1920, 1080, "s");
        var existing = new Element { Start = { Value = MediaTime.FromSeconds(1) }, Length = { Value = MediaTime.FromSeconds(2) }, ZIndex = { Value = 4 } };
        existing.AddObject(new Beutl.Graphics.Shapes.RectShape());
        scene.Children.Add(existing);

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        HtmlCompositionImporter.Add(scene, import, e => new Uri(Path.Combine(_folder, e.Id.Value.ToString("N") + ".belm")), autoAdjustDuration: true);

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
            Assert.That(import.Elements.All(e => e.Uri is not null), Is.True, "every element has the file it is saved to");
        }
    }

    [Test]
    public void A_composition_whose_clips_have_no_length_of_their_own_lasts_to_the_end_of_it()
    {
        File.WriteAllText(_file, """
            <div id="r" data-composition-id="c" data-start="0" data-duration="8">
              <section id="a" data-start="2"></section>
              <section id="b" data-start="0" data-duration="0"></section>
            </div>
            """);

        HtmlCompositionPlan plan = HtmlCompositionPlanner.PlanFile(_file);
        HtmlPlannedElement a = plan.Elements.Single(e => e.ClipId == "a");
        HtmlPlannedElement b = plan.Elements.Single(e => e.ClipId == "b");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(a.Length, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(b.Length.ToSeconds(), Is.GreaterThan(0).And.LessThan(0.1), "an element has a length even when the clip says 0");
            Assert.That(plan.Notes, Is.Not.Empty);
        }
    }

    [Test]
    public void The_media_of_a_video_that_does_not_say_how_long_it_plays_is_asked_for_its_length()
    {
        File.WriteAllText(_file, """
            <div id="r" data-composition-id="c" data-start="0">
              <video id="v" src="clips/a.mp4" data-start="1" data-media-start="2"></video>
              <img id="after" src="x.png" data-start="v">
            </div>
            """);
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

    [TestCase("assets/a.png", true)]
    [TestCase("./assets/a.png?v=2#x", true)]
    [TestCase("assets/a%20b.png", true)]
    [TestCase("https://example.com/a.png", false)]
    [TestCase("data:image/png;base64,AAAA", false)]
    [TestCase("", false)]
    public void Only_a_local_file_is_a_source_of_media(string src, bool local)
    {
        string? path = HtmlCompositionPlanner.ResolveLocalPath(_folder, src);

        Assert.That(path is not null, Is.EqualTo(local));
        if (local)
        {
            Assert.That(path, Does.StartWith(_folder));
        }
    }
}
