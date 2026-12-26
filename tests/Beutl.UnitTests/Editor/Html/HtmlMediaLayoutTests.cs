using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlMediaLayoutTests
{
    private const string Composition = """
        <!doctype html>
        <html>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="4" data-width="400" data-height="200">
          <img id="pic" src="pic.png" data-start="0" data-duration="4">
          <video id="clip" src="clip.mp4" data-start="0" data-duration="4"></video>
          <img id="remote" src="https://example.com/a.png" data-start="0" data-duration="4">
        </div>
        </body>
        </html>
        """;

    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-layout-").FullName;
        _file = Path.Combine(_folder, "index.html");
        File.WriteAllText(_file, Composition);
        File.WriteAllBytes(Path.Combine(_folder, "pic.png"), []);
        File.WriteAllBytes(Path.Combine(_folder, "clip.mp4"), []);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    // What a browser says of an image shown 100 by 50 pixels at (60, 30) in the page, of a picture of 40 by 20 pixels.
    private static HtmlClipMeasure Shown(
        string id,
        string tag = "img",
        double opacity = 1,
        double[]? matrix = null,
        double[]? content = null,
        string objectFit = "fill",
        string[]? unsupported = null,
        bool visible = true
    ) =>
        new(
            id,
            true,
            tag,
            visible,
            [60, 30, 100, 50],
            matrix ?? [1, 0, 0, 1, 60, 30],
            content ?? [0, 0, 100, 50],
            objectFit,
            "50% 50%",
            opacity,
            40,
            20,
            unsupported ?? []
        );

    private HtmlCompositionImport Prepare(FakeProvider? provider) =>
        HtmlCompositionImporter.Prepare(
            _file,
            new HtmlCompositionServices(MediaSize: (_, _) => (40, 20), Pages: provider)
        );

    private static Element Named(HtmlCompositionImport import, string name) =>
        import.Elements.Single(e => e.Name.Value == name);

    private static TransformGroup TransformOf(Element element) =>
        (TransformGroup)element.Objects.OfType<Drawable>().First().Transform.Value!;

    [Test]
    public void An_image_the_page_leaves_alone_takes_the_place_the_size_and_the_opacity_the_page_gives_it()
    {
        var provider = new FakeProvider((_, id) => id == "pic" ? Shown("pic", opacity: 0.5) : null);

        HtmlCompositionImport import = Prepare(provider);
        Element pic = Named(import, "pic");
        SourceImage image = pic.Objects.OfType<SourceImage>().Single();
        Transform[] transforms = [.. TransformOf(pic).Children];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(image.Opacity.Value, Is.EqualTo(50f).Within(0.01));
            // 40 by 20 shown as 100 by 50 is 250 percent, and its center goes from the center of the page to (110, 55).
            Assert.That(transforms, Has.Length.EqualTo(2));
            Assert.That(
                ((TranslateTransform)transforms[0]).X.Value,
                Is.EqualTo(-90f).Within(0.01),
                "the offset is first: it is not scaled"
            );
            Assert.That(((TranslateTransform)transforms[0]).Y.Value, Is.EqualTo(-45f).Within(0.01));
            Assert.That(((ScaleTransform)transforms[1]).ScaleX.Value, Is.EqualTo(250f).Within(0.01));
            Assert.That(((ScaleTransform)transforms[1]).ScaleY.Value, Is.EqualTo(250f).Within(0.01));
            Assert.That(import.Plan.LayoutNotes ?? [], Has.None.Contain("'pic'"));

            // The page was asked about the element, at times inside its clip, a few of them.
            IEnumerable<double> times = provider.Asked.Where(a => a.Id == "pic").Select(a => a.Seconds).ToList();
            Assert.That(times.Count(), Is.GreaterThanOrEqualTo(3));
            Assert.That(times, Is.All.GreaterThan(0).And.LessThan(4));
            Assert.That(
                provider.Asked.Select(a => a.Id),
                Has.None.EqualTo("remote"),
                "a source that is not a local file is not Beutl's to draw"
            );
        }
    }

    [Test]
    public void An_image_the_page_fades_while_it_plays_stays_in_the_page_and_the_plan_says_so()
    {
        var provider = new FakeProvider(
            (seconds, id) => id == "pic" ? Shown("pic", opacity: seconds < 2 ? 0.2 : 1) : null
        );

        HtmlCompositionImport import = Prepare(provider);
        Element pic = Named(import, "pic");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pic.Objects.OfType<SourceImage>(), Is.Empty);
            HtmlClip drawn = pic.Objects.OfType<HtmlClip>().Single();
            Assert.That(drawn.ClipId.Value, Is.EqualTo("pic"));
            Assert.That(drawn.IsEnabled.Value, Is.True);
            Assert.That(
                import.Plan.LayoutNotes,
                Has.Some.Contain("'pic'").And.Some.Contain("stays drawn by the page").And.Some.Contain("fades")
            );
        }
    }

    [TestCase("filter")]
    [TestCase("clip-path")]
    [TestCase("mix-blend-mode")]
    [TestCase("what it is inside: transform")]
    public void An_image_with_a_style_that_an_image_of_Beutls_does_not_have_stays_in_the_page(string unsupported)
    {
        var provider = new FakeProvider((_, id) => id == "pic" ? Shown("pic", unsupported: [unsupported]) : null);

        HtmlCompositionImport import = Prepare(provider);
        Element pic = Named(import, "pic");

        Assert.That(pic.Objects.OfType<SourceImage>(), Is.Empty);
        Assert.That(pic.Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("pic"));
        Assert.That(import.Plan.LayoutNotes, Has.Some.Contain(unsupported));
    }

    [Test]
    public void An_image_that_does_not_fit_its_box_the_way_a_picture_can_stays_in_the_page()
    {
        var provider = new FakeProvider((_, id) => id == "pic" ? Shown("pic", objectFit: "cover") : null);

        HtmlCompositionImport import = Prepare(provider);

        Assert.That(Named(import, "pic").Objects.OfType<SourceImage>(), Is.Empty);
        Assert.That(import.Plan.LayoutNotes, Has.Some.Contain("object-fit: cover"));
    }

    [Test]
    public void A_video_is_Beutls_own_whatever_the_page_does_to_it_and_what_is_not_drawn_is_said()
    {
        var provider = new FakeProvider(
            (seconds, id) =>
                id == "clip" ? Shown("clip", "video", opacity: seconds < 2 ? 0.5 : 1, unsupported: ["clip-path"]) : null
        );

        HtmlCompositionImport import = Prepare(provider);
        Element clip = Named(import, "clip");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Objects.OfType<SourceVideo>(), Has.Exactly(1).Items);
            // The layout the page gives it is carried as far as it can be: the middle of its time.
            Assert.That(clip.Objects.OfType<SourceVideo>().Single().Opacity.Value, Is.EqualTo(100f).Within(0.01));
            Assert.That(
                import.Plan.LayoutNotes,
                Has.Some.Contain("'clip'").And.Some.Contain("clip-path").And.Some.Contain("fades")
            );
        }
    }

    [Test]
    public void The_clip_beside_a_picture_keeps_where_the_page_put_it_and_is_not_moved_by_that_when_it_is_switched_on()
    {
        Element pic = Named(
            Prepare(new FakeProvider((_, id) => id == "pic" ? Shown("pic", opacity: 0.5) : null)),
            "pic"
        );

        HtmlClip tie = pic.Objects.OfType<HtmlClip>().Single();
        var kept = (TransformGroup)tie.Transform.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tie.IsEnabled.Value, Is.False);
            Assert.That(tie.Opacity.Value, Is.EqualTo(50f).Within(0.01));
            Assert.That(
                kept.Children.Select(c => c.GetType()),
                Is.EqualTo(TransformOf(pic).Children.Select(c => c.GetType()))
            );
            Assert.That(kept.IsEnabled.Value, Is.False, "the page draws the clip where it belongs already");
        }
    }

    [Test]
    public void An_image_that_Beutl_cannot_open_stays_in_the_page_whatever_size_the_browser_gives_it()
    {
        // The browser has loaded the picture, at 40 by 20 pixels, and the decoders of Beutl cannot open it.
        var provider = new FakeProvider((_, id) => id == "pic" ? Shown("pic") : null);

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(
            _file,
            new HtmlCompositionServices(MediaSize: (_, _) => null, Pages: provider)
        );
        Element pic = Named(import, "pic");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pic.Objects.OfType<SourceImage>(), Is.Empty);
            Assert.That(pic.Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("pic"));
            Assert.That(
                import.Plan.LayoutNotes,
                Has.Some.Contain("'pic'").And.Some.Contain("Beutl cannot open its picture")
            );
            Assert.That(import.Plan.LayoutNotes, Has.None.Contain("is not known"), "one reason is enough");
        }
    }

    // The clip is 4 s long; a fade in its first or its last 0.05 s is short beside it, as a fade of half a second is in a long clip.
    // The first case fades it in, the second fades it out.
    [TestCase(0.05, 10.0)]
    [TestCase(-1.0, 3.95)]
    public void An_image_the_page_fades_at_an_end_of_its_clip_stays_in_the_page(double fadedBefore, double fadedAfter)
    {
        var provider = new FakeProvider(
            (seconds, id) =>
                id == "pic" ? Shown("pic", opacity: seconds < fadedBefore || seconds > fadedAfter ? 0.3 : 1) : null
        );

        HtmlCompositionImport import = Prepare(provider);
        Element pic = Named(import, "pic");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pic.Objects.OfType<SourceImage>(), Is.Empty, "an image of Beutl's would not fade");
            Assert.That(pic.Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("pic"));
            Assert.That(import.Plan.LayoutNotes, Has.Some.Contain("'pic'").And.Some.Contain("fades"));
        }
    }

    [Test]
    public void An_image_whose_picture_is_animated_stays_in_the_page()
    {
        var provider = new FakeProvider((_, id) => id == "pic" ? Shown("pic") : null);

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(
            _file,
            new HtmlCompositionServices(
                MediaSize: (_, _) => (40, 20),
                Pages: provider,
                IsAnimated: path => Path.GetFileName(path) == "pic.png"
            )
        );
        Element pic = Named(import, "pic");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pic.Objects.OfType<SourceImage>(), Is.Empty, "an image of Beutl's shows the first frame only");
            Assert.That(pic.Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("pic"));
            Assert.That(import.Plan.LayoutNotes, Has.Some.Contain("'pic'").And.Some.Contain("animated"));
        }
    }

    [Test]
    public void A_picture_of_more_than_one_frame_is_animated_and_one_of_a_single_frame_is_not()
    {
        string still = Path.Combine(_folder, "still.gif");
        string animated = Path.Combine(_folder, "animated.gif");
        File.WriteAllBytes(still, Gif(frames: 1));
        File.WriteAllBytes(animated, Gif(frames: 2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HtmlCompositionFiles.IsAnimatedImage(animated), Is.True);
            Assert.That(HtmlCompositionFiles.IsAnimatedImage(still), Is.False);
            Assert.That(
                HtmlCompositionFiles.IsAnimatedImage(Path.Combine(_folder, "pic.png")),
                Is.False,
                "an empty file is no picture"
            );
        }
    }

    // A GIF of one pixel with the given number of frames, black and white by turns.
    private static byte[] Gif(int frames)
    {
        var bytes = new List<byte>();
        bytes.AddRange("GIF89a"u8.ToArray());
        // 1 by 1, a global color table of two colors: black and white.
        bytes.AddRange([0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF]);
        for (int i = 0; i < frames; i++)
        {
            // A tenth of a second each, then the frame: the pixel of color 0 or 1 (LZW, codes clear, color, end).
            bytes.AddRange([0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00]);
            bytes.AddRange([0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]);
            bytes.AddRange([0x02, 0x02, i % 2 == 0 ? (byte)0x44 : (byte)0x4C, 0x01, 0x00]);
        }

        bytes.Add(0x3B);
        return [.. bytes];
    }

    [Test]
    public void A_video_whose_size_Beutl_cannot_tell_is_still_Beutls_own_with_the_size_the_browser_gives_it()
    {
        var provider = new FakeProvider((_, id) => id == "clip" ? Shown("clip", "video") : null);

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(
            _file,
            new HtmlCompositionServices(MediaSize: (_, _) => null, Pages: provider)
        );
        Element clip = Named(import, "clip");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Objects.OfType<SourceVideo>(), Has.Exactly(1).Items);
            Assert.That(
                TransformOf(clip).Children,
                Has.Count.EqualTo(2),
                "a place and a size, from the browser's own size of the picture"
            );
            Assert.That(import.Plan.LayoutNotes ?? [], Has.None.Contain("'clip'"), "nothing of the video is left out");
        }
    }

    [Test]
    public void A_picture_that_is_shown_smaller_than_its_box_is_centered_in_it_as_the_browser_does_for_contain()
    {
        // A box of 200 by 100 at (100, 50), and a picture of 40 by 40 inside it: 100 by 100, centered in the box.
        var measure = new HtmlClipMeasure(
            "v",
            true,
            "video",
            true,
            [100, 50, 200, 100],
            [1, 0, 0, 1, 100, 50],
            [0, 0, 200, 100],
            "contain",
            "50% 50%",
            1,
            40,
            40,
            []
        );

        HtmlMediaLayout? layout = HtmlMediaLayout.Compute(measure, 40, 40, 400, 200, out string? dropped);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dropped, Is.Null);
            Assert.That(layout, Is.Not.Null);
            // Centered in the box, which is centered in the page: the picture is where Beutl draws it, scaled.
            Assert.That(layout!.M11, Is.EqualTo(2.5).Within(1e-6));
            Assert.That(layout.M22, Is.EqualTo(2.5).Within(1e-6));
            Assert.That(layout.M31, Is.EqualTo(0).Within(1e-6));
            Assert.That(layout.M32, Is.EqualTo(0).Within(1e-6));
        }
    }

    [Test]
    public void A_turned_image_is_given_a_matrix_and_one_that_is_only_moved_and_scaled_is_given_a_position_and_a_scale()
    {
        double cos = Math.Cos(Math.PI / 9),
            sin = Math.Sin(Math.PI / 9);
        var turned = new HtmlClipMeasure(
            "t",
            true,
            "img",
            true,
            [60, 30, 100, 50],
            [cos, sin, -sin, cos, 60, 30],
            [0, 0, 100, 50],
            "fill",
            "50% 50%",
            1,
            40,
            20,
            []
        );
        var plain = Shown("p");

        HtmlMediaLayout turnedLayout = HtmlMediaLayout.Compute(turned, 40, 20, 400, 200, out _)!;
        HtmlMediaLayout plainLayout = HtmlMediaLayout.Compute(plain, 40, 20, 400, 200, out _)!;
        var turnedImage = new SourceImage();
        var plainImage = new SourceImage();
        turnedLayout.ApplyTo(turnedImage);
        plainLayout.ApplyTo(plainImage);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((TransformGroup)turnedImage.Transform.Value!).Children.Single(), Is.TypeOf<MatrixTransform>());
            Assert.That(
                ((TransformGroup)plainImage.Transform.Value!).Children.Select(c => c.GetType()),
                Is.EqualTo(new[] { typeof(TranslateTransform), typeof(ScaleTransform) })
            );
            Assert.That(
                HtmlMediaLayout.Compute(Shown("p", objectFit: "scale-down"), 40, 20, 400, 200, out string? why),
                Is.Null
            );
            Assert.That(why, Does.Contain("object-fit"));
        }
    }

    [Test]
    public void Without_a_browser_the_images_stay_in_the_page_and_the_videos_are_drawn_as_they_were()
    {
        HtmlCompositionImport import = Prepare(provider: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Named(import, "pic").Objects.OfType<SourceImage>(), Is.Empty);
            Assert.That(Named(import, "pic").Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("pic"));
            Assert.That(Named(import, "clip").Objects.OfType<SourceVideo>(), Has.Exactly(1).Items);
            Assert.That(TransformOf(Named(import, "clip")).Children, Is.Empty);
            Assert.That(import.Plan.LayoutNotes ?? [], Is.Empty);
        }
    }

    [Test]
    public void A_page_that_cannot_be_opened_is_said_and_the_images_stay_in_it()
    {
        var provider = new FakeProvider((_, _) => null, opens: false);

        HtmlCompositionImport import = Prepare(provider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Named(import, "pic").Objects.OfType<SourceImage>(), Is.Empty);
            Assert.That(Named(import, "clip").Objects.OfType<SourceVideo>(), Has.Exactly(1).Items);
            Assert.That(
                import.Plan.LayoutNotes,
                Has.Some.Contain("could not be opened").And.Some.Contain("the images stay drawn by the page")
            );
        }
    }

    [Test]
    public void A_page_that_fails_while_it_is_asked_leaves_the_images_from_there_on_in_it()
    {
        var provider = new FakeProvider((_, _) => throw new HtmlPageException("The page is gone."));

        HtmlCompositionImport import = Prepare(provider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Named(import, "pic").Objects.OfType<SourceImage>(), Is.Empty);
            Assert.That(
                import.Plan.LayoutNotes,
                Has.Some.Contain("'pic'").And.Some.Contain("the images stay drawn by the page")
            );
        }
    }

    private sealed class FakeProvider(Func<double, string, HtmlClipMeasure?> measure, bool opens = true)
        : IHtmlPageProvider
    {
        public List<(double Seconds, string Id)> Asked { get; } = [];

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) =>
            opens
                ? new FakePage(this, measure)
                : throw new HtmlPageException("There is no browser.", HtmlPageFailure.RendererMissing);

        private sealed class FakePage(FakeProvider owner, Func<double, string, HtmlClipMeasure?> measure) : IHtmlPage
        {
            public bool HasFrameContract => true;

            public double? Duration => 4;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public IReadOnlyList<HtmlClipMeasure>? MeasureClips(
                double seconds,
                string? variablesJson,
                IReadOnlyList<string> clipIds,
                CancellationToken cancellationToken
            )
            {
                var found = new List<HtmlClipMeasure>();
                foreach (string id in clipIds)
                {
                    owner.Asked.Add((seconds, id));
                    found.Add(
                        measure(seconds, id)
                            ?? new HtmlClipMeasure(id, false, "", false, [], [], [], "", "", 1, 0, 0, [])
                    );
                }

                return found;
            }

            public void Dispose() { }
        }
    }
}
