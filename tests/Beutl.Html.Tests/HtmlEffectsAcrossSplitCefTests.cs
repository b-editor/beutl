using System.Globalization;
using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// What a clip's style does to what is behind it, where Beutl has drawn something behind it: a real browser draws a composition whose
/// clips are elements on the timeline, with an element of Beutl's own between them, and what the scene shows is held against the page
/// drawn whole with the same rectangle in it, at the place in the paint order that the timeline gives the element.
/// </summary>
/// <remarks>
/// The page <c>composition-split</c> is 400 by 200 pixels and has four clips over each other: <c>stripes</c> (red, green and blue
/// bands), <c>glass</c> (a frosted panel with rounded corners, <c>backdrop-filter: blur</c>), <c>mult</c> (a light orange box with
/// <c>mix-blend-mode: multiply</c>) and <c>label</c> (a white box that moves with the time). The page <c>composition-lastresort</c> has
/// the stripes, a panel with <c>backdrop-filter: sepia</c>, which Beutl has no effect for, and the label.
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class HtmlEffectsAcrossSplitCefTests
{
    private const int Width = 400;
    private const int Height = 200;

    private static readonly Color s_gray = Color.FromRgb(128, 128, 128);
    private static readonly Color s_cyan = Color.FromRgb(0, 200, 255);

    private HtmlWorkerProcess _process = null!;
    private CefHtmlPageProvider _provider = null!;
    private string _scratch = null!;
    private int _copies;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _provider = new CefHtmlPageProvider(client: new HtmlWorkerClient(_process));
        _scratch = Path.Combine(Path.GetTempPath(), "beutl-html-effects-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratch);
    }

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        if (_scratch is not null && Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    [Test]
    public void Clips_with_nothing_of_beutl_s_between_them_are_one_render_and_the_page_composes_what_they_read()
    {
        // The baseline of the cases below: no element of Beutl's, so there is nothing that the page cannot see, and no clip needs more than
        // the render of the page.
        string folder = Page("composition-split");
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, folder, (_, renderer) =>
        {
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(folder, "index.html", Width, Height),
                CancellationToken.None
            );
            counter.Reset();
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "grouped-scene");
            SaveIfRequested(reference, "whole-page");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EqualTo(new[] { "page+glass+label+mult+stripes" }),
                    "one render, in which a clip that reads what is behind it reads the clips below it"
                );
                Assert.That(
                    counter.Questions.Select(q => q.Styles),
                    Is.All.False,
                    "the styles of clips that have nothing under them are not asked for"
                );
                AssertNear(Pixel(frame, 300, 80), Pixel(reference, 300, 80), "the box that multiplies", tolerance: 6);
                AssertNear(
                    Pixel(frame, 100, 132),
                    Pixel(reference, 100, 132),
                    "the glass over the edge of the stripes",
                    tolerance: 6
                );
                AssertNear(Pixel(frame, 120, 165), Pixel(reference, 120, 165), "the label", tolerance: 6);
            }
        });
    }

    [Test]
    public void A_backdrop_filter_right_above_a_split_blurs_what_beutl_drew_below_it_inside_its_box()
    {
        // The gray rectangle is between the stripes and the glass. Its bottom edge is inside the glass, and its right edge is a little
        // way from the glass's.
        var area = new Rect(0, 0, 120, 100);
        string whole = Reference("composition-split", area, s_gray, zIndex: 15);
        string folder = Page("composition-split");
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, folder, (scene, renderer) =>
        {
            AddRect(scene, "stripes", area, s_gray);
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(whole, "index.html", Width, Height),
                CancellationToken.None
            );
            counter.Reset();
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "backdrop-filter-over-a-split-scene");
            SaveIfRequested(reference, "backdrop-filter-over-a-split-reference");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+stripes", "glass", "mult", "label" }),
                    "the glass reads what is behind it, so it is a render of its own; so is each clip above it that Beutl draws on its own"
                );

                // The edge between the gray and the green, inside the glass, is soft in the page, and so it is in the scene.
                // No two rows next to each other across the edge are as far apart as the two sides of a hard edge are.
                int hardestInPage = Enumerable
                    .Range(92, 16)
                    .Max(y => Distance(Pixel(reference, 60, y), Pixel(reference, 60, y + 1)));
                int hardestInScene = Enumerable
                    .Range(92, 16)
                    .Max(y => Distance(Pixel(frame, 60, y), Pixel(frame, 60, y + 1)));
                Assert.That(hardestInPage, Is.LessThan(14), "the page blurs the edge behind the glass");
                Assert.That(hardestInScene, Is.LessThan(14), "the scene blurs it too");
                // Beutl blurs in linear light and the browser in the encoded values, so between a light and a dark side the middle of the edge
                // is lighter in the scene. It is a step of the blur's own tone and not a different edge.
                AssertNear(
                    Pixel(frame, 60, 100),
                    Pixel(reference, 60, 100),
                    "the middle of the blurred edge is the page's",
                    tolerance: 50
                );

                // The edge outside the glass is sharp in both.
                Assert.That(
                    Distance(Pixel(frame, 10, 98), Pixel(frame, 10, 102)),
                    Is.GreaterThan(100),
                    "sharp outside the glass"
                );
                AssertNear(Pixel(frame, 10, 98), Pixel(reference, 10, 98), "outside the glass");
                AssertNear(Pixel(frame, 10, 102), Pixel(reference, 10, 102), "outside the glass");
            }
        });
    }

    [Test]
    public void The_blur_of_what_beutl_drew_is_the_pages_own_where_the_glass_has_no_tint()
    {
        // The tint of the glass is a translucent picture that Beutl composes in linear light, as it does every one, and that is a difference of
        // its own. Without it, what is left of the difference is the blur: the filter runs on the values that the browser runs it on.
        (string, string) clear = (
            "background: rgba(255, 255, 255, 0.15); backdrop-filter: blur(8px);",
            "background: transparent; backdrop-filter: blur(8px);"
        );
        var area = new Rect(0, 0, 120, 100);
        string whole = Reference("composition-split", area, s_gray, zIndex: 15, clear);
        string folder = Page("composition-split", clear);
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, folder, (scene, renderer) =>
        {
            AddRect(scene, "stripes", area, s_gray);
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(whole, "index.html", Width, Height),
                CancellationToken.None
            );
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "backdrop-filter-without-tint-scene");
            SaveIfRequested(reference, "backdrop-filter-without-tint-reference");

            // Down the edge between the gray and the green, from outside the blur to inside it and out.
            using (Assert.EnterMultipleScope())
            {
                foreach (int y in new[] { 84, 90, 96, 100, 104, 110, 116 })
                {
                    AssertNear(
                        Pixel(frame, 60, y),
                        Pixel(reference, 60, y),
                        $"the blurred edge at y = {y}",
                        tolerance: 10
                    );
                }
            }
        });
    }

    [TestCase(
        "transform: scale(1.25);",
        TestName = "A_backdrop_filter_on_a_clip_that_scales_by_its_transform_is_drawn_by_the_page"
    )]
    [TestCase(
        "scale: 1.25;",
        TestName = "A_backdrop_filter_on_a_clip_that_scales_by_its_scale_property_is_drawn_by_the_page"
    )]
    public void A_backdrop_filter_on_a_clip_that_scales_is_drawn_by_the_page(string scale)
    {
        // The glass is scaled up from its center, so its box is larger than the 160 by 120 that is written, and the blur and the radii of its
        // corners are written in the pixels of the page and not of the scaled box: Beutl does not map it, and the page does it over a copy.
        (string, string) scaled = ("border-radius: 16px;", "border-radius: 16px; " + scale);
        var area = new Rect(0, 0, 120, 100);
        string whole = Reference("composition-split", area, s_gray, zIndex: 15, scaled);
        string folder = Page("composition-split", scaled);
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, folder, (scene, renderer) =>
        {
            AddRect(scene, "stripes", area, s_gray);
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(whole, "index.html", Width, Height),
                CancellationToken.None
            );
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "backdrop-filter-scaled-scene");
            SaveIfRequested(reference, "backdrop-filter-scaled-reference");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    counter.DrawsOver.Select(d => d.Parts.ToString()),
                    Is.EqualTo(new[] { "glass+label+mult" }),
                    "the page draws the glass, and the clips above it, over a copy"
                );
                // Down the edge between the gray and the green, inside the scaled glass: the page's own, since the page drew it.
                foreach (int y in new[] { 84, 92, 98, 100, 102, 108, 116 })
                {
                    AssertNear(
                        Pixel(frame, 60, y),
                        Pixel(reference, 60, y),
                        $"the blurred edge at y = {y}",
                        tolerance: 8
                    );
                }

                // The glass reaches the left edge of the frame once it is scaled, where it did not, and it is not cut at its old box.
                AssertNear(
                    Pixel(frame, 4, 130),
                    Pixel(reference, 4, 130),
                    "the scaled glass past its box",
                    tolerance: 8
                );
            }
        });
    }

    [Test]
    public void A_mix_blend_mode_right_above_a_split_multiplies_with_what_beutl_drew_below_it()
    {
        // The cyan rectangle is between the glass and the box that multiplies, and over the edge of the red and the green stripe.
        var area = new Rect(240, 40, 100, 60);
        string whole = Reference("composition-split", area, s_cyan, zIndex: 25);
        string folder = Page("composition-split");
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, folder, (scene, renderer) =>
        {
            AddRect(scene, "glass", area, s_cyan);
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(whole, "index.html", Width, Height),
                CancellationToken.None
            );
            counter.Reset();
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "mix-blend-mode-over-a-split-scene");
            SaveIfRequested(reference, "mix-blend-mode-over-a-split-reference");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+glass+stripes", "mult", "label" }),
                    "the clips below the rectangle are one render, and the box that multiplies is a render of its own"
                );

                // Orange over cyan, over the green stripe and over the red one, and over the stripes where the rectangle is not.
                Color overCyan = Pixel(reference, 300, 80);
                Assert.That(
                    overCyan.R < 10 && overCyan.G is > 120 and < 200 && overCyan.B is > 60 and < 140,
                    Is.True,
                    $"the page multiplies orange with cyan: {overCyan}"
                );
                AssertNear(
                    Pixel(frame, 300, 80),
                    overCyan,
                    "over the cyan rectangle, over the green stripe",
                    tolerance: 8
                );
                AssertNear(
                    Pixel(frame, 300, 50),
                    Pixel(reference, 300, 50),
                    "over the cyan rectangle, over the red stripe",
                    tolerance: 8
                );
                AssertNear(Pixel(frame, 230, 80), Pixel(reference, 230, 80), "over the green stripe", tolerance: 8);
                AssertNear(Pixel(frame, 350, 30), Pixel(reference, 350, 30), "over the red stripe", tolerance: 8);
                AssertNear(
                    Pixel(frame, 350, 110),
                    Pixel(reference, 350, 110),
                    "over the green stripe, under the rectangle's row",
                    tolerance: 8
                );
            }
        });
    }

    [Test]
    public void A_backdrop_filter_stays_inside_the_rounded_corners_of_the_box_it_is_given()
    {
        // The gray strip's right edge is x = 24, which is inside the glass (which starts at x = 20). At the glass's top left corner,
        // whose radius is 16, the edge is outside the rounded shape at y = 41 and inside it at y = 56.
        var area = new Rect(0, 0, 24, 200);
        string whole = Reference("composition-split", area, s_gray, zIndex: 15);
        string folder = Page("composition-split");
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, folder, (scene, renderer) =>
        {
            AddRect(scene, "stripes", area, s_gray);
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(whole, "index.html", Width, Height),
                CancellationToken.None
            );
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "backdrop-filter-rounded-corner-scene");
            SaveIfRequested(reference, "backdrop-filter-rounded-corner-reference");

            using (Assert.EnterMultipleScope())
            {
                // Outside the shape the page does not filter: the edge is sharp, and so it is in the scene.
                Assert.That(
                    Distance(Pixel(reference, 22, 41), Pixel(reference, 26, 41)),
                    Is.GreaterThan(100),
                    "sharp in the corner, in the page"
                );
                Assert.That(
                    Distance(Pixel(frame, 22, 41), Pixel(frame, 26, 41)),
                    Is.GreaterThan(100),
                    "sharp in the corner, in the scene"
                );
                AssertNear(Pixel(frame, 22, 41), Pixel(reference, 22, 41), "the strip in the corner");
                AssertNear(Pixel(frame, 26, 41), Pixel(reference, 26, 41), "the stripe in the corner");

                // Inside it the edge is soft, in both: no two pixels next to each other across it, inside the glass, are as far apart as a hard edge's.
                int hardestInPage = Enumerable
                    .Range(21, 12)
                    .Max(x => Distance(Pixel(reference, x, 56), Pixel(reference, x + 1, 56)));
                int hardestInScene = Enumerable
                    .Range(21, 12)
                    .Max(x => Distance(Pixel(frame, x, 56), Pixel(frame, x + 1, 56)));
                Assert.That(hardestInPage, Is.LessThan(20), "soft inside the shape, in the page");
                Assert.That(hardestInScene, Is.LessThan(20), "soft inside the shape, in the scene");
            }
        });
    }

    [Test]
    public void A_clip_that_maps_to_nothing_of_beutl_is_drawn_by_the_page_over_what_beutl_drew_under_it()
    {
        // The gray rectangle is between the stripes and the panel that turns what is behind it to sepia, and over part of the panel.
        var area = new Rect(0, 0, 120, 100);
        string whole = Reference("composition-lastresort", area, s_gray, zIndex: 15);
        string folder = Page("composition-lastresort");
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, folder, (scene, renderer) =>
        {
            AddRect(scene, "stripes", area, s_gray);
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(whole, "index.html", Width, Height),
                CancellationToken.None
            );
            counter.Reset();
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "last-resort-scene");
            SaveIfRequested(reference, "last-resort-reference");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+stripes", "label+sepia" }),
                    "the clips below the rectangle are one render, and the panel with the label above it is another"
                );
                Assert.That(
                    counter.DrawsOver.Select(d => d.Parts.ToString()),
                    Is.EqualTo(new[] { "label+sepia" }),
                    "which is drawn over a copy of what is behind it"
                );

                // The gray rectangle where the panel is over it is sepia, and so are the stripes where it is over them: the page did it
                // to what Beutl drew, and the scene shows what the page drew.
                Color sepiaGray = Pixel(reference, 80, 60);
                Assert.That(
                    sepiaGray.R > sepiaGray.G && sepiaGray.G > sepiaGray.B,
                    Is.True,
                    $"sepia is warm: {sepiaGray}"
                );
                AssertNear(Pixel(frame, 80, 60), sepiaGray, "the gray rectangle under the panel", tolerance: 6);
                AssertNear(
                    Pixel(frame, 200, 100),
                    Pixel(reference, 200, 100),
                    "the green stripe under the panel",
                    tolerance: 6
                );
                AssertNear(
                    Pixel(frame, 100, 140),
                    Pixel(reference, 100, 140),
                    "the blue stripe under the panel",
                    tolerance: 6
                );
                AssertNear(
                    Pixel(frame, 120, 165),
                    Color.FromRgb(255, 255, 255),
                    "the label is over the panel, and not filtered",
                    tolerance: 6
                );
                // And where the panel is not, nothing was done to what was there.
                AssertNear(Pixel(frame, 10, 10), s_gray, "the rectangle outside the panel", tolerance: 6);
                AssertNear(
                    Pixel(frame, 300, 150),
                    Pixel(reference, 300, 150),
                    "the stripe outside the panel",
                    tolerance: 6
                );
                AssertNear(
                    Pixel(frame, 300, 20),
                    Pixel(reference, 300, 20),
                    "the red stripe outside the panel",
                    tolerance: 6
                );

                // The page's frame goes back over the pixels the picture was read from, so what Beutl drew keeps its edges where the page
                // does nothing to it: a row of the rectangle and the first row of the stripe under it, outside the panel, are what they were.
                AssertNear(
                    Pixel(frame, 20, 99),
                    s_gray,
                    "the last row of the rectangle, outside the panel",
                    tolerance: 1
                );
                AssertNear(Pixel(frame, 20, 100), Pixel(reference, 20, 100), "the stripe under it", tolerance: 1);
            }
        });
    }

    [Test]
    public void A_browser_that_is_not_given_what_is_behind_a_clip_leaves_what_beutl_drew_there_as_it_was()
    {
        // The same scene with a provider that cannot take a backdrop: the part is drawn as the page draws it with nothing behind it,
        // which is what a sepia filter of nothing is.
        var area = new Rect(0, 0, 120, 100);
        string folder = Page("composition-lastresort");
        var counter = new CountingHtmlPageProvider(_provider, supportsBackdrop: false);
        WithScene(counter, folder, (scene, renderer) =>
        {
            AddRect(scene, "stripes", area, s_gray);
            using Bitmap frame = RenderAt(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(counter.DrawsOver, Is.Empty);
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+stripes", "label+sepia" }),
                    "the render is as it was before: the clips above the rectangle are drawn without anything behind them"
                );
                AssertNear(
                    Pixel(frame, 80, 60),
                    s_gray,
                    "the rectangle is over the page's picture, as the timeline says, and unfiltered"
                );
            }
        });
    }

    // The folder of a fixture page, as a copy of its own, with the text that the edits replace.
    private string Page(string name, params (string Old, string New)[] edits)
    {
        string folder = CefTestEnvironment.CopyPage(name, Path.Combine(_scratch, name + "-" + _copies++));
        if (edits.Length > 0)
        {
            string path = Path.Combine(folder, "index.html");
            string html = File.ReadAllText(path);
            foreach ((string old, string replacement) in edits)
            {
                Assert.That(html, Does.Contain(old));
                html = html.Replace(old, replacement, StringComparison.Ordinal);
            }

            File.WriteAllText(path, html);
        }

        return folder;
    }

    // The page with a rectangle in it, between the clips as the timeline puts the element of Beutl's: what the scene should show of it.
    private string Reference(string name, Rect area, Color color, int zIndex, params (string Old, string New)[] edits)
    {
        string folder = Page(name, edits);
        string path = Path.Combine(folder, "index.html");
        string html = File.ReadAllText(path);
        string rectangle = string.Create(
            CultureInfo.InvariantCulture,
            $"<div style=\"position: absolute; left: {area.X}px; top: {area.Y}px; width: {area.Width}px; height: {area.Height}px; z-index: {zIndex}; background: rgb({color.R}, {color.G}, {color.B});\"></div>"
        );
        Assert.That(html, Does.Contain("<!--beutl-->"));
        File.WriteAllText(path, html.Replace("<!--beutl-->", rectangle, StringComparison.Ordinal));
        return folder;
    }

    // An element of Beutl's own right above the element named, with the elements above that one moved up a layer to make room.
    private Element AddRect(Scene scene, string lowerName, Rect area, Color color)
    {
        Element lower = scene.Children.Single(e => e.Name.Value == lowerName);
        int zIndex = lower.ZIndex.Value + 1;
        foreach (Element element in scene.Children.Where(e => e.ZIndex.Value >= zIndex).ToArray())
        {
            element.ZIndex.Value++;
        }

        var rect = new Element
        {
            Name = { Value = "rect" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = zIndex },
        };
        var shape = new RectShape
        {
            Width = { Value = area.Width },
            Height = { Value = area.Height },
            AlignmentX = { Value = AlignmentX.Left },
            AlignmentY = { Value = AlignmentY.Top },
            Fill = { Value = new SolidColorBrush(color) },
        };
        ((TransformGroup)shape.Transform.Value!).Children.Add(
            new TranslateTransform { X = { Value = area.X }, Y = { Value = area.Y } }
        );
        rect.AddObject(shape);
        rect.Uri = new Uri(Path.Combine(_scratch, "rect.belm"));
        scene.AddChild(rect, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        return rect;
    }

    private void WithScene(CountingHtmlPageProvider provider, string folder, Action<Scene, SceneRenderer> run)
    {
        string file = Path.Combine(folder, "index.html");
        RenderThread
            .Dispatcher.InvokeAsync(() =>
            {
                // Under an application, as in the editor: an object takes the element's time range once the tree is attached.
                var project = new Project();
                _ = new BeutlApplication { Projects = { project } };
                var scene = new Scene(Width, Height, "Composition");
                project.Items.Add(scene);
                HtmlCompositionImporter.Add(
                    scene,
                    HtmlCompositionImporter.Prepare(file),
                    e => new Uri(Path.Combine(_scratch, e.Id.Value.ToString("N") + ".belm")),
                    autoAdjustDuration: true
                );
                var configuration = new FontConfig();
                configuration.FontDirectories.Clear();
                var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };
                using var renderer = new SceneRenderer(
                    scene,
                    new SceneRenderServices(new FontManager(configuration), decoders),
                    RenderIntent.Preview,
                    1f
                );
                run(scene, renderer);
            })
            .GetAwaiter()
            .GetResult();
    }

    private static Bitmap RenderAt(SceneRenderer renderer, double seconds)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(seconds)));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    // The whole page drawn by the browser alone, as what the scene should show.
    private static Bitmap Whole(IHtmlPage page, double seconds)
    {
        using Bitmap frame = page.Render(seconds, null, clipId: null, CancellationToken.None);
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    // The frames, as pictures, when a folder is named for them.
    private static void SaveIfRequested(Bitmap bitmap, string name)
    {
        if (Environment.GetEnvironmentVariable("BEUTL_CAPTURE_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            bitmap.Save(Path.Combine(directory, name + ".png"), EncodedImageFormat.Png);
        }
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }

    private static int Distance(Color a, Color b) =>
        Math.Max(
            Math.Max(Math.Abs(a.R - b.R), Math.Abs(a.G - b.G)),
            Math.Max(Math.Abs(a.B - b.B), Math.Abs(a.A - b.A))
        );

    // The scene composes in linear light and converts back, which leaves the colors a step off.
    private static void AssertNear(Color actual, Color expected, string message, int tolerance = 5) =>
        Assert.That(
            Distance(actual, expected) <= tolerance,
            Is.True,
            $"{message}: expected {expected} (within {tolerance}) but was {actual}"
        );
}
