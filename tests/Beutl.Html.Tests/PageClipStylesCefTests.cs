using Beutl.Graphics;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>What a real browser says of the styles of the clips of a page that read what is behind them, for the kinds of clip that a page has.</summary>
[TestFixture]
[NonParallelizable]
public sealed class PageClipStylesCefTests
{
    private const string Page = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <style>
          html, body { margin: 0; background: transparent; }
          #root { position: relative; width: 400px; height: 800px; }
          .c { position: absolute; left: 10px; width: 120px; height: 40px; }
          #plain { top: 0; background: #c00; }
          #mult { top: 50px; background: #0c0; mix-blend-mode: multiply; }
          #glass { top: 100px; background: rgba(255, 255, 255, 0.2); backdrop-filter: blur(6px) brightness(1.2);
                   border-radius: 8px 12px 16px 20px; opacity: 0.5; }
          #ellipse { top: 150px; backdrop-filter: blur(2px); border-radius: 20px / 10px; }
          #turned { top: 200px; backdrop-filter: blur(2px); transform: rotate(10deg); }
          #clipped { top: 250px; backdrop-filter: blur(2px); clip-path: circle(40%); }
          #deepblend { top: 300px; }
          #contained { top: 350px; opacity: 0.9; }
          #deepglass { top: 400px; }
          #rootglass { top: 450px; backdrop-filter: blur(2px); }
          #rounded { top: 500px; backdrop-filter: blur(2px); border-radius: 50%; }
          #scaled { top: 550px; backdrop-filter: blur(2px); transform: scale(1.5); }
          #scaleprop { top: 600px; backdrop-filter: blur(2px); scale: 1.5 2; }
          #zoomed { top: 650px; backdrop-filter: blur(2px); zoom: 1.2; }
          #moved { top: 700px; backdrop-filter: blur(2px); transform: translate(10px, 5px); translate: 4px 2px; }
          #unit { top: 750px; backdrop-filter: blur(2px); transform: scale(1); scale: 1; }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="4" data-width="400" data-height="800">
          <div id="plain" class="c" data-start="0" data-duration="4"></div>
          <div id="mult" class="c" data-start="0" data-duration="4"></div>
          <div id="glass" class="c" data-start="0" data-duration="4"></div>
          <div id="ellipse" class="c" data-start="0" data-duration="4"></div>
          <div id="turned" class="c" data-start="0" data-duration="4"></div>
          <div id="clipped" class="c" data-start="0" data-duration="4"></div>
          <div id="deepblend" class="c" data-start="0" data-duration="4"><span style="mix-blend-mode: screen">x</span></div>
          <div id="contained" class="c" data-start="0" data-duration="4"><span style="mix-blend-mode: screen">x</span></div>
          <div id="deepglass" class="c" data-start="0" data-duration="4"><span style="backdrop-filter: blur(2px)">x</span></div>
          <div id="rootglass" class="c" data-start="0" data-duration="4"><span style="backdrop-filter: blur(1px)">x</span></div>
          <div id="rounded" class="c" data-start="0" data-duration="4"></div>
          <div id="scaled" class="c" data-start="0" data-duration="4"></div>
          <div id="scaleprop" class="c" data-start="0" data-duration="4"></div>
          <div id="zoomed" class="c" data-start="0" data-duration="4"></div>
          <div id="moved" class="c" data-start="0" data-duration="4"></div>
          <div id="unit" class="c" data-start="0" data-duration="4"></div>
        </div>
        <script>
          window.__hf = { duration: 4, seek: function (t) { } };
        </script>
        </body>
        </html>
        """;

    private HtmlWorkerProcess _process = null!;
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-clip-styles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), Page);
    }

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        if (_folder is not null && Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Test]
    public async Task The_style_of_a_clip_says_what_it_does_to_what_is_behind_it()
    {
        var client = new HtmlWorkerClient(_process);
        await using HtmlPage page = await client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = _folder,
                Width = 400,
                Height = 800,
            }
        );

        IReadOnlyDictionary<string, HtmlClipPaintInfo> clips = await page.QueryClipsAsync(
            1,
            null,
            includeStyles: true,
            CancellationToken.None
        );
        HtmlClipStyle Style(string id) => clips[id].Style ?? throw new AssertionException($"{id} has no style");

        using (Assert.EnterMultipleScope())
        {
            HtmlClipStyle plain = Style("plain");
            Assert.That(plain.MixBlendMode, Is.EqualTo("normal"));
            Assert.That(plain.BackdropFilter, Is.Empty);
            Assert.That(plain.Opacity, Is.EqualTo(1));
            Assert.That(plain.Box, Is.EqualTo(new Rect(10, 0, 120, 40)));
            Assert.That(plain.Radii, Is.EqualTo(new double[8]));
            Assert.That(
                (plain.ShapedBox, plain.DescendantBlend, plain.DescendantBackdrop, plain.BackdropRoot),
                Is.EqualTo((false, false, false, false))
            );

            HtmlClipStyle mult = Style("mult");
            Assert.That(mult.MixBlendMode, Is.EqualTo("multiply"));
            Assert.That(mult.StackingContext, Is.True, "a blend mode makes a stacking context");

            HtmlClipStyle glass = Style("glass");
            Assert.That(glass.BackdropFilter, Is.EqualTo("blur(6px) brightness(1.2)"));
            Assert.That(glass.Opacity, Is.EqualTo(0.5).Within(1e-6));
            Assert.That(glass.Box, Is.EqualTo(new Rect(10, 100, 120, 40)));
            Assert.That(
                glass.Radii,
                Is.EqualTo(new double[] { 8, 8, 12, 12, 16, 16, 20, 20 }),
                "the radii are of the corners clockwise from the top left"
            );
            Assert.That(glass.BackdropRoot, Is.True);

            Assert.That(
                Style("ellipse").Radii,
                Is.EqualTo(new double[] { 20, 10, 20, 10, 20, 10, 20, 10 }),
                "across and down"
            );
            Assert.That(Style("turned").ShapedBox, Is.True, "a rotation is not a rectangle");
            Assert.That(Style("clipped").ShapedBox, Is.True, "a clip path is not a rectangle");
            Assert.That(
                Style("rounded").Radii,
                Is.EqualTo(new double[] { 60, 20, 60, 20, 60, 20, 60, 20 }),
                "a percentage of the box"
            );

            HtmlClipStyle deepBlend = Style("deepblend");
            Assert.That(
                (deepBlend.DescendantBlend, deepBlend.StackingContext),
                Is.EqualTo((true, false)),
                "what is in the clip blends with what is behind the clip"
            );
            HtmlClipStyle contained = Style("contained");
            Assert.That(
                (contained.DescendantBlend, contained.StackingContext),
                Is.EqualTo((true, true)),
                "an element with an opacity keeps it inside"
            );
            HtmlClipStyle deepGlass = Style("deepglass");
            Assert.That(
                (deepGlass.DescendantBackdrop, deepGlass.BackdropRoot),
                Is.EqualTo((true, false)),
                "what is in the clip filters what is behind the clip"
            );
            HtmlClipStyle rootGlass = Style("rootglass");
            Assert.That(
                (rootGlass.BackdropFilter, rootGlass.DescendantBackdrop, rootGlass.BackdropRoot),
                Is.EqualTo(("blur(2px)", true, true))
            );
        }
    }

    [Test]
    public async Task A_scale_leaves_the_box_scaled_against_the_radii_and_the_blur_that_are_written_in_the_pixels_of_the_page()
    {
        var client = new HtmlWorkerClient(_process);
        await using HtmlPage page = await client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = _folder,
                Width = 400,
                Height = 800,
            }
        );

        IReadOnlyDictionary<string, HtmlClipPaintInfo> clips = await page.QueryClipsAsync(
            1,
            null,
            includeStyles: true,
            CancellationToken.None
        );
        bool Shaped(string id) => (clips[id].Style ?? throw new AssertionException($"{id} has no style")).ShapedBox;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Shaped("scaled"), Is.True, "a scale of the transform");
            Assert.That(Shaped("scaleprop"), Is.True, "the property that is called scale");
            Assert.That(Shaped("zoomed"), Is.True, "a zoom");
            Assert.That(
                Shaped("moved"),
                Is.False,
                "a translation, by the transform and by the property of that name, moves the box and nothing else"
            );
            Assert.That(Shaped("unit"), Is.False, "a scale of one is no scale");
        }
    }

    [Test]
    public async Task A_scale_of_what_holds_a_clip_scales_the_clip_too()
    {
        // The composition's root is scaled, as a page does to fit a screen: the box of each clip that the browser reports is scaled with it.
        File.WriteAllText(
            Path.Combine(_folder, "index.html"),
            File.ReadAllText(Path.Combine(_folder, "index.html"))
                .Replace(
                    "#root { position: relative; width: 400px; height: 800px; }",
                    "#root { position: relative; width: 400px; height: 800px; transform: scale(1.25); transform-origin: 0 0; }",
                    StringComparison.Ordinal
                )
        );
        var client = new HtmlWorkerClient(_process);
        await using HtmlPage page = await client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = _folder,
                Width = 500,
                Height = 1000,
            }
        );

        IReadOnlyDictionary<string, HtmlClipPaintInfo> clips = await page.QueryClipsAsync(
            1,
            null,
            includeStyles: true,
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clips["plain"].Style!.ShapedBox, Is.True);
            Assert.That(clips["moved"].Style!.ShapedBox, Is.True);
        }
    }

    [Test]
    public async Task The_styles_are_left_out_of_an_answer_that_does_not_ask_for_them()
    {
        var client = new HtmlWorkerClient(_process);
        await using HtmlPage page = await client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = _folder,
                Width = 400,
                Height = 800,
            }
        );

        IReadOnlyDictionary<string, HtmlClipPaintInfo> clips = await page.QueryClipsAsync(
            1,
            null,
            includeStyles: false,
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clips, Has.Count.EqualTo(16));
            Assert.That(clips.Values.Select(c => c.Style), Is.All.Null);
            Assert.That(clips["plain"].PaintOrder, Is.GreaterThan(0));
        }
    }
}
