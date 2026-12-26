using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.ProjectSystem;

namespace Beutl.Html.Tests;

/// <summary>
/// A composition on the timeline, drawn by a real browser with its clips next to each other in one render, and split where
/// Beutl's own elements and changes come between them.
/// </summary>
/// <remarks>
/// The page <c>composition-blend</c> is 400 by 200 pixels and has four clips over each other: <c>stripes</c> (red, green and blue
/// bands), <c>glass</c> (a frosted panel, <c>backdrop-filter: blur</c>, over two edges of the stripes), <c>mult</c> (a light orange box with
/// <c>mix-blend-mode: multiply</c>) and <c>label</c> (a white box that moves with the time).
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class HtmlGroupedRenderCefTests
{
    private const int Width = 400;
    private const int Height = 200;

    private HtmlWorkerProcess _process = null!;
    private CefHtmlPageProvider _provider = null!;
    private string _scratch = null!;
    private string _folder = null!;
    private string _orderFolder = null!;
    private string _staticFolder = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        TestGpu.RequireAnyDevice();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _provider = new CefHtmlPageProvider(client: new HtmlWorkerClient(_process));
        _scratch = Path.Combine(Path.GetTempPath(), "beutl-html-grouped-" + Guid.NewGuid().ToString("N"));
        _folder = CefTestEnvironment.CopyPage("composition-blend", Path.Combine(_scratch, "page"));
        _orderFolder = CefTestEnvironment.CopyPage("composition-order", Path.Combine(_scratch, "order-page"));
        _staticFolder = CefTestEnvironment.CopyPage("composition-static", Path.Combine(_scratch, "static-page"));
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
    public void A_composition_with_nothing_between_its_clips_is_one_render_a_frame_and_looks_like_the_page()
    {
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, (_, renderer) =>
        {
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(_folder, "index.html", Width, Height),
                CancellationToken.None
            );
            foreach (double seconds in new[] { 0.5, 1.5, 2.5, 3.5 })
            {
                counter.Reset();
                using Bitmap grouped = RenderAt(renderer, seconds);
                using Bitmap reference = Whole(page, seconds);
                SaveIfRequested(grouped, $"grouped-{seconds:0.0}s");
                SaveIfRequested(reference, $"whole-page-{seconds:0.0}s");

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(
                        counter.DrawCount,
                        Is.EqualTo(1),
                        $"one render for the page and its four clips at {seconds} s"
                    );
                    Assert.That(
                        counter.Draws[0].Parts,
                        Is.EqualTo(HtmlClipSet.Create(true, ["glass", "label", "mult", "stripes"]))
                    );
                    AssertLooksLike(grouped, reference, $"at {seconds} s");
                }
            }
        });
    }

    [Test]
    public void Clip_by_clip_gets_the_blend_and_the_backdrop_filter_between_the_clips_wrong_and_the_group_does_not()
    {
        var oneByOne = new CountingHtmlPageProvider(_provider, supportsClipSets: false);
        var together = new CountingHtmlPageProvider(_provider);
        using IHtmlPage page = _provider.Open(
            new HtmlPageRequest(_folder, "index.html", Width, Height),
            CancellationToken.None
        );
        using Bitmap reference = Whole(page, 1);
        Bitmap? alone = null;
        Bitmap? grouped = null;
        try
        {
            WithScene(oneByOne, (_, renderer) =>
            {
                oneByOne.Reset();
                alone = RenderAt(renderer, 1);
                Assert.That(oneByOne.DrawCount, Is.EqualTo(5), "the page and each of its four clips, one render each");
            });
            WithScene(together, (_, renderer) => grouped = RenderAt(renderer, 1));
            SaveIfRequested(reference, "whole-page-1.0s");
            SaveIfRequested(alone!, "clip-by-clip-1.0s");
            SaveIfRequested(grouped!, "grouped-1.0s");

            // The orange box multiplies with the stripe behind it: it darkens the green one. Drawn alone it has nothing behind it, and
            // stays orange.
            Color multipliedOverGreen = Pixel(reference, 300, 90);
            // The frosted panel blurs the edge of the stripes behind it. Drawn alone it has nothing behind it to blur, and the edge
            // that Beutl puts behind it stays sharp.
            Color edgeInTheGlass = Pixel(reference, 100, 132);
            Color edgeAbove = Pixel(reference, 100, 131);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    multipliedOverGreen.R < 30 && multipliedOverGreen.G is > 140 and < 175,
                    Is.True,
                    $"the page multiplies orange with green: {multipliedOverGreen}"
                );
                AssertNear(Pixel(grouped!, 300, 90), multipliedOverGreen, "the group has it as the page has it");
                Assert.That(
                    Distance(Pixel(alone!, 300, 90), multipliedOverGreen),
                    Is.GreaterThan(100),
                    "clip by clip draws the box orange"
                );

                // The two rows of pixels on either side of the edge between green and blue are far apart where nothing blurs them, and close
                // where the glass does.
                Assert.That(
                    Distance(edgeInTheGlass, edgeAbove),
                    Is.LessThan(60),
                    "the page blurs the edge behind the panel"
                );
                AssertNear(Pixel(grouped!, 100, 132), edgeInTheGlass, "the group blurs it as the page does");
                Assert.That(
                    Distance(Pixel(alone!, 100, 132), Pixel(alone!, 100, 131)),
                    Is.GreaterThan(100),
                    "clip by clip leaves the edge sharp"
                );
            }
        }
        finally
        {
            alone?.Dispose();
            grouped?.Dispose();
        }
    }

    [Test]
    public void A_beutl_element_between_two_clips_splits_them_into_two_groups_and_the_element_shows_between_them()
    {
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, (scene, renderer) =>
        {
            AddRectBetween(scene, "stripes");
            counter.Reset();
            using Bitmap frame = RenderAt(renderer, 1.5);
            SaveIfRequested(frame, "split-by-an-element-1.5s");

            using (Assert.EnterMultipleScope())
            {
                // The glass filters what is behind it and the orange box multiplies with it, and the element of Beutl's is behind them: the page
                // cannot do either to it in the render of the stripes, so each of the two is a render of its own, and Beutl does what they say.
                Assert.That(
                    counter.DrawCount,
                    Is.EqualTo(4),
                    "the clips below the element are one render, and each clip above it that reads what is behind it another"
                );
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+stripes", "glass", "mult", "label" })
                );

                // Over the stripes and under the rest: the element is gray over the red band, away from the glass.
                AssertNear(Pixel(frame, 10, 10), Color.FromRgb(128, 128, 128), "the element is over the stripes");
                // The glass is over the element: a clear panel over gray, not over the stripes behind both.
                Color underGlass = Pixel(frame, 60, 60);
                Assert.That(underGlass.R, Is.InRange(135, 160), $"the glass is over the element: {underGlass}");
                Assert.That(
                    Math.Abs(underGlass.R - underGlass.G) < 8 && Math.Abs(underGlass.G - underGlass.B) < 8,
                    Is.True,
                    $"gray, not red: {underGlass}"
                );
                // The label is a clip that the page moved while the first render hid it: it is where the page puts it at 1.5 s.
                AssertNear(Pixel(frame, 160, 170), Color.FromRgb(255, 255, 255), "the label moved with the time");
                Assert.That(Pixel(frame, 20, 170).B, Is.GreaterThan(200), "and it is not where it was at the start");
            }
        });
    }

    [Test]
    public void A_clip_that_moves_with_the_time_is_where_the_page_puts_it_in_a_group_after_it_was_hidden_in_another()
    {
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, (scene, renderer) =>
        {
            AddRectBetween(scene, "stripes");

            // Each frame draws the lower group first, which has the label hidden, and then the upper one, which shows it: the page keeps
            // running, and the label is at the place of the time it is drawn at.
            foreach (double seconds in new[] { 0.5, 1.5, 3, 2, 0.25 })
            {
                using Bitmap frame = RenderAt(renderer, seconds);
                int left = (int)Math.Round(10 + (seconds * 80));
                AssertNear(Pixel(frame, left + 30, 175), Color.FromRgb(255, 255, 255), $"the label at {seconds} s");
                Assert.That(
                    Pixel(frame, left + 90, 175).B,
                    Is.GreaterThan(200),
                    $"and not past its end at {seconds} s"
                );
            }
        });
    }

    [Test]
    public void A_beutl_effect_on_one_clip_makes_it_a_group_of_its_own_and_the_effect_applies_to_it_alone()
    {
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, (scene, renderer) =>
        {
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(_folder, "index.html", Width, Height),
                CancellationToken.None
            );
            Element label = scene.Children.Single(e => e.Name.Value == "label");
            var clip = (HtmlClip)label.Objects.Single(o => o is HtmlClip);
            ((FilterEffectGroup)clip.FilterEffect.Value!).Children.Add(new Brightness { Amount = { Value = 0 } });
            counter.Reset();
            using Bitmap frame = RenderAt(renderer, 1);
            using Bitmap reference = Whole(page, 1);
            SaveIfRequested(frame, "effect-on-one-clip-1.0s");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(counter.DrawCount, Is.EqualTo(2));
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+glass+mult+stripes", "label" })
                );
                // The effect darkens the label and nothing else of the frame.
                Assert.That(Pixel(frame, 120, 170).R, Is.LessThan(20), "the label is black");
                AssertNear(
                    Pixel(frame, 300, 90),
                    Pixel(reference, 300, 90),
                    "the multiplied box is as the page has it"
                );
                AssertNear(Pixel(frame, 100, 132), Pixel(reference, 100, 132), "and so is the blurred edge");
                AssertNear(Pixel(frame, 20, 190), Pixel(reference, 20, 190), "and the stripes");
            }
        });
    }

    [Test]
    public void A_layer_that_the_timeline_swaps_is_in_front_where_the_timeline_says_and_not_where_the_page_says()
    {
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, (scene, renderer) =>
        {
            // The glass goes under the stripes, which the page paints under it. Beutl draws the stripes over the glass, as it says.
            Element glass = scene.Children.Single(e => e.Name.Value == "glass");
            Element stripes = scene.Children.Single(e => e.Name.Value == "stripes");
            (glass.ZIndex.Value, stripes.ZIndex.Value) = (stripes.ZIndex.Value, glass.ZIndex.Value);
            counter.Reset();
            using Bitmap frame = RenderAt(renderer, 1);
            SaveIfRequested(frame, "layers-swapped-1.0s");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    counter.Draws.Select(d => d.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+glass", "label+mult+stripes" }),
                    "the stripes are over the glass in the timeline, so they are not drawn by the page with it"
                );
                // Inside the glass the stripes are in front, whole: the panel does not tint them, and does not blur their edge.
                AssertNear(Pixel(frame, 60, 100), Color.FromRgb(0, 200, 0), "the stripes cover the glass");
                Assert.That(
                    Distance(Pixel(frame, 100, 132), Pixel(frame, 100, 131)),
                    Is.GreaterThan(100),
                    "the edge is sharp"
                );
            }
        });
    }

    [TestCase(3.0, 1.0)]
    [TestCase(1.0, 3.0)]
    public void A_page_that_stacks_its_clips_differently_as_it_plays_is_drawn_in_the_order_of_the_timeline_at_each_time(
        double first,
        double second
    )
    {
        // The page paints red over blue for the first two seconds and blue over red after that. The timeline has blue over red.
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, _orderFolder, (scene, renderer) =>
        {
            scene.Children.Single(e => e.Name.Value == "red").ZIndex.Value = 1;
            scene.Children.Single(e => e.Name.Value == "blue").ZIndex.Value = 2;
            using IHtmlPage page = _provider.Open(
                new HtmlPageRequest(_orderFolder, "index.html", Width, Height),
                CancellationToken.None
            );

            // Each time is drawn after the other has been, so that what the page said for one is not what it is taken to say for the next.
            var frames = new Dictionary<double, (Bitmap Frame, string[] Renders)>();
            try
            {
                foreach (double seconds in new[] { first, second })
                {
                    counter.Reset();
                    Bitmap frame = RenderAt(renderer, seconds);
                    SaveIfRequested(frame, $"order-over-time-{seconds:0.0}s");
                    frames[seconds] = (frame, [.. counter.Draws.Select(d => d.Parts?.ToString() ?? "page")]);
                }

                using Bitmap pageEarly = Whole(page, 1);
                using Bitmap pageLate = Whole(page, 3);
                SaveIfRequested(pageEarly, "order-page-alone-1.0s");
                SaveIfRequested(pageLate, "order-page-alone-3.0s");
                (Bitmap early, string[] earlyRenders) = frames[1.0];
                (Bitmap late, string[] lateRenders) = frames[3.0];

                // Where the boxes overlap, and where each is alone.
                Color overlap = Color.FromRgb(0, 0, 255);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(
                        Pixel(pageEarly, 200, 100).R,
                        Is.GreaterThan(200),
                        "the page alone paints red over blue at 1 s"
                    );
                    Assert.That(Pixel(pageLate, 200, 100).B, Is.GreaterThan(200), "and blue over red at 3 s");

                    AssertNear(
                        Pixel(late, 200, 100),
                        overlap,
                        "blue is over red at 3 s: the page and the timeline say the same"
                    );
                    Assert.That(
                        lateRenders,
                        Is.EqualTo(new[] { "page+blue+red" }),
                        "so the two clips are one render at 3 s"
                    );

                    AssertNear(
                        Pixel(early, 200, 100),
                        overlap,
                        "blue is over red at 1 s too: the timeline says so, and the page does not"
                    );
                    Assert.That(
                        earlyRenders,
                        Is.EquivalentTo(new[] { "page+red", "blue" }),
                        "so the two clips are not one render at 1 s"
                    );

                    foreach ((Bitmap shown, string label) in new[] { (early, "1 s"), (late, "3 s") })
                    {
                        AssertNear(Pixel(shown, 80, 60), Color.FromRgb(255, 0, 0), $"red where it is alone at {label}");
                        AssertNear(
                            Pixel(shown, 320, 160),
                            Color.FromRgb(0, 0, 255),
                            $"blue where it is alone at {label}"
                        );
                    }

                    // Each time was asked of the page once, and the one drawn first did not stand for the other.
                    Assert.That(counter.Orders.Select(o => o.Seconds), Is.EqualTo(new[] { first, second }));
                    Assert.That(
                        counter.Orders[0].Answer,
                        Is.Not.EqualTo(counter.Orders[1].Answer),
                        "the page stacks its clips differently at the two times"
                    );
                }
            }
            finally
            {
                foreach (var shown in frames.Values)
                {
                    shown.Frame.Dispose();
                }
            }
        });
    }

    [Test]
    public void Clips_that_are_not_positioned_are_ranked_by_the_page_and_the_timeline_wins_where_it_differs()
    {
        // The clips are boxes in the flow of the page, which share the layer of the root element. The page paints them in the order of the
        // document, red and then blue. A clip like that is ranked, as any other, and is not taken for one that paints nothing.
        var counter = new CountingHtmlPageProvider(_provider);
        WithScene(counter, _staticFolder, (scene, renderer) =>
        {
            Element red = scene.Children.Single(e => e.Name.Value == "red");
            Element blue = scene.Children.Single(e => e.Name.Value == "blue");
            red.ZIndex.Value = 1;
            blue.ZIndex.Value = 2;

            counter.Reset();
            using Bitmap agreeing = RenderAt(renderer, 1);
            string[] agreeingRenders = [.. counter.Draws.Select(d => d.Parts?.ToString() ?? "page")];

            // The timeline puts red over blue now, and the page paints blue over red.
            (red.ZIndex.Value, blue.ZIndex.Value) = (2, 1);
            counter.Reset();
            using Bitmap reversed = RenderAt(renderer, 1);
            string[] reversedRenders = [.. counter.Draws.Select(d => d.Parts?.ToString() ?? "page")];
            SaveIfRequested(agreeing, "static-clips-agreeing-1.0s");
            SaveIfRequested(reversed, "static-clips-reversed-1.0s");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(counter.Orders, Has.Count.EqualTo(1), "the order of the page at 1 s is asked once");
                Assert.That(
                    counter.Orders[0].Answer,
                    Is.EqualTo("red=1,blue=2"),
                    "both clips are ranked, in the order of the document"
                );

                Assert.That(
                    agreeingRenders,
                    Is.EqualTo(new[] { "page+blue+red" }),
                    "the timeline has blue over red as the page does"
                );
                AssertNear(Pixel(agreeing, 150, 90), Color.FromRgb(0, 0, 255), "blue is over red where they overlap");

                Assert.That(
                    reversedRenders,
                    Is.EquivalentTo(new[] { "page+blue", "red" }),
                    "the timeline has red over blue, which the page does not"
                );
                AssertNear(
                    Pixel(reversed, 150, 90),
                    Color.FromRgb(255, 0, 0),
                    "so red is over blue where they overlap"
                );
                AssertNear(Pixel(reversed, 50, 30), Color.FromRgb(255, 0, 0), "red where it is alone");
                AssertNear(Pixel(reversed, 250, 150), Color.FromRgb(0, 0, 255), "blue where it is alone");
            }
        });
    }

    // An element of Beutl's own right above the element named, with the elements above that one moved up a layer to make room.
    private Element AddRectBetween(Scene scene, string lowerName)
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
        rect.AddObject(
            new RectShape
            {
                Width = { Value = 200 },
                Height = { Value = 100 },
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Fill = { Value = new SolidColorBrush(Color.FromRgb(128, 128, 128)) },
            }
        );
        rect.Uri = new Uri(Path.Combine(_scratch, "rect.belm"));
        scene.AddChild(rect, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        return rect;
    }

    private void WithScene(CountingHtmlPageProvider provider, Action<Scene, SceneRenderer> run) =>
        WithScene(provider, _folder, run);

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

    // The whole page drawn by the browser alone, as what the scene should show of a composition that is not changed.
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

    // Two pictures that agree within the step the composition leaves, everywhere but at a hard edge, where drawing a picture one to
    // one still carries a little of one side to the other.
    private static void AssertLooksLike(Bitmap actual, Bitmap expected, string message, int tolerance = 6)
    {
        Assert.That((actual.Width, actual.Height), Is.EqualTo((expected.Width, expected.Height)));
        int differing = 0;
        int worst = 0;
        (int X, int Y) where = default;
        for (int y = 1; y < expected.Height - 1; y++)
        {
            for (int x = 1; x < expected.Width - 1; x++)
            {
                Color center = Pixel(expected, x, y);
                if (
                    Distance(center, Pixel(expected, x - 1, y)) > 24
                    || Distance(center, Pixel(expected, x + 1, y)) > 24
                    || Distance(center, Pixel(expected, x, y - 1)) > 24
                    || Distance(center, Pixel(expected, x, y + 1)) > 24
                )
                {
                    continue;
                }

                int distance = Distance(Pixel(actual, x, y), center);
                if (distance > tolerance)
                {
                    differing++;
                }

                if (distance > worst)
                {
                    worst = distance;
                    where = (x, y);
                }
            }
        }

        Assert.That(
            differing,
            Is.Zero,
            $"{message}: {differing} pixels are further from the page than {tolerance}; the worst, {worst}, is at {where}"
        );
    }
}
