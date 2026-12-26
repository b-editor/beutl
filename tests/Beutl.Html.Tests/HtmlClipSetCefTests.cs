using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Pixel;

namespace Beutl.Html.Tests;

/// <summary>
/// Several clips of a composition drawn in one render by a real browser: the page composes the clips that are named, and the rest
/// of it is hidden, with the page itself left in or out.
/// </summary>
/// <remarks>
/// The page <c>composition</c> is 400 by 200 pixels: a blue bar under everything that is not a clip; <c>a</c> (red, 0 to 2 s),
/// <c>b</c> (green, 1 to 3 s, over <c>a</c>), <c>c</c> (white, 2 to 3 s) and <c>logo</c> (yellow, the whole length).
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class HtmlClipSetCefTests
{
    private const int Width = 400;
    private const int Height = 200;

    private HtmlWorkerProcess _process = null!;
    private CefHtmlPageProvider _provider = null!;
    private string _scratch = null!;
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _provider = new CefHtmlPageProvider(client: new HtmlWorkerClient(_process));
        _scratch = Path.Combine(Path.GetTempPath(), "beutl-html-clipset-" + Guid.NewGuid().ToString("N"));
        _folder = CefTestEnvironment.CopyPage("composition", Path.Combine(_scratch, "page"));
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
    public void The_provider_says_it_draws_clip_sets()
    {
        Assert.That(_provider.SupportsClipSets, Is.True);
    }

    [Test]
    public void The_clips_that_are_named_are_drawn_in_one_render_and_the_rest_is_left_out()
    {
        using IHtmlPage page = Open();

        // At 1.5 s a and b are there, with c still to come. Both of them, without the page: nothing of the bar, the logo or c.
        using Bitmap both = page.Render(1.5, null, HtmlClipSet.Create(false, ["a", "b"]), CancellationToken.None);
        // The page and a: the bar is there, b is not.
        using Bitmap pageAndA = page.Render(1.5, null, HtmlClipSet.Create(true, ["a"]), CancellationToken.None);
        // The page alone is what the page without its clips is.
        using Bitmap pageOnly = page.Render(1.5, null, HtmlClipSet.PageOnly, CancellationToken.None);
        // One clip is what a render of that clip alone is.
        using Bitmap onlyB = page.Render(1.5, null, HtmlClipSet.ForClip("b"), CancellationToken.None);
        using Bitmap onlyBByIdentifier = page.Render(1.5, null, "b", CancellationToken.None);
        // The whole page after all of those: the style that hid the clips is gone.
        using Bitmap whole = page.Render(1.5, null, clipId: null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            AssertColor(both, 25, 25, 255, 0, 0);
            AssertColor(both, 75, 75, 0, 255, 0);
            AssertColor(both, 125, 125, 0, 255, 0);
            AssertEmpty(both, 225, 25);
            AssertEmpty(both, 200, 175);

            AssertColor(pageAndA, 25, 25, 255, 0, 0);
            AssertColor(pageAndA, 75, 75, 255, 0, 0);
            AssertEmpty(pageAndA, 125, 125);
            AssertColor(pageAndA, 200, 175, 0, 0, 255);
            AssertEmpty(pageAndA, 225, 25);

            AssertColor(pageOnly, 200, 175, 0, 0, 255);
            AssertEmpty(pageOnly, 25, 25);
            AssertEmpty(pageOnly, 225, 25);

            Assert.That(
                Pixels(onlyB),
                Is.EqualTo(Pixels(onlyBByIdentifier)),
                "A set of one clip is that clip drawn alone."
            );
            AssertEmpty(onlyB, 25, 25);
            AssertColor(onlyB, 125, 125, 0, 255, 0);

            AssertColor(whole, 25, 25, 255, 0, 0);
            AssertColor(whole, 225, 25, 255, 255, 0);
            AssertColor(whole, 200, 175, 0, 0, 255);
        }
    }

    [Test]
    public void Every_clip_and_the_page_together_are_the_whole_page()
    {
        using IHtmlPage page = Open();

        using Bitmap whole = page.Render(1.5, null, clipId: null, CancellationToken.None);
        using Bitmap together = page.Render(
            1.5,
            null,
            HtmlClipSet.Create(true, ["a", "b", "c", "logo"]),
            CancellationToken.None
        );

        Assert.That(Pixels(together), Is.EqualTo(Pixels(whole)));
    }

    [Test]
    public void A_clip_the_page_hides_in_its_own_way_stays_hidden_in_a_set()
    {
        using IHtmlPage page = Open();

        // c is there from 2 s, and the page says so by hiding it before; naming it does not show it.
        using Bitmap atOne = page.Render(1, null, HtmlClipSet.Create(false, ["a", "c"]), CancellationToken.None);
        using Bitmap atTwoAndAHalf = page.Render(
            2.5,
            null,
            HtmlClipSet.Create(false, ["a", "c"]),
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            AssertColor(atOne, 25, 25, 255, 0, 0);
            AssertEmpty(atOne, 350, 25);
            AssertEmpty(atTwoAndAHalf, 25, 25);
            AssertColor(atTwoAndAHalf, 350, 25, 255, 255, 255);
        }
    }

    [Test]
    public void A_clip_the_page_does_not_have_is_not_drawn()
    {
        using IHtmlPage page = Open();

        using Bitmap frame = page.Render(
            1.5,
            null,
            HtmlClipSet.Create(false, ["b", "nothing-here"]),
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            AssertColor(frame, 125, 125, 0, 255, 0);
            AssertEmpty(frame, 25, 25);
            AssertEmpty(frame, 200, 175);
        }
    }

    [Test]
    public void The_page_says_in_what_order_it_paints_the_clips_it_paints()
    {
        using IHtmlPage page = Open();

        IReadOnlyDictionary<string, int>? atOneAndAHalf = page.GetPaintOrder(1.5, null, CancellationToken.None);
        IReadOnlyDictionary<string, int>? atTwoAndAHalf = page.GetPaintOrder(2.5, null, CancellationToken.None);

        Assert.That(atOneAndAHalf, Is.Not.Null);
        Assert.That(atTwoAndAHalf, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            // The z-indexes of the page are 1, 2, 3 and 4. A clip that it hides at the time is there and paints nothing, which is 0.
            Assert.That(atOneAndAHalf!.Keys, Is.EquivalentTo(new[] { "a", "b", "c", "logo" }));
            Assert.That(atOneAndAHalf["c"], Is.Zero);
            Assert.That(atOneAndAHalf["a"], Is.GreaterThan(0));
            Assert.That(atOneAndAHalf["a"], Is.LessThan(atOneAndAHalf["b"]));
            Assert.That(atOneAndAHalf["b"], Is.LessThan(atOneAndAHalf["logo"]));
            Assert.That(atTwoAndAHalf!.Keys, Is.EquivalentTo(new[] { "a", "b", "c", "logo" }));
            Assert.That(atTwoAndAHalf["a"], Is.Zero);
            Assert.That(atTwoAndAHalf["b"], Is.GreaterThan(0));
            Assert.That(atTwoAndAHalf["b"], Is.LessThan(atTwoAndAHalf["c"]));
            Assert.That(atTwoAndAHalf["c"], Is.LessThan(atTwoAndAHalf["logo"]));
        }
    }

    [Test]
    public void The_order_is_asked_of_the_page_as_it_is_and_not_as_the_last_render_left_it()
    {
        using IHtmlPage page = Open();

        // A render that names only a hides b and everything else of the page. The order that is asked next is of the page, in which b is
        // painted at 1.5 s: a clip that a render hid is not a clip that the page does not paint. The page hides c at that time.
        using Bitmap onlyA = page.Render(1.5, null, HtmlClipSet.ForClip("a"), CancellationToken.None);
        IReadOnlyDictionary<string, int>? order = page.GetPaintOrder(1.5, null, CancellationToken.None);

        Assert.That(order, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(order!.Keys, Is.EquivalentTo(new[] { "a", "b", "c", "logo" }));
            Assert.That(order["a"], Is.GreaterThan(0));
            Assert.That(order["b"], Is.GreaterThan(0));
            Assert.That(order["logo"], Is.GreaterThan(0));
            Assert.That(order["c"], Is.Zero);
        }
    }

    [Test]
    public void The_order_follows_what_the_browser_paints_and_not_the_order_of_the_document()
    {
        // The same clips, where the document lists them the other way round from how the z-indexes stack them.
        string folder = WritePage(
            "reversed",
            """
            #low { left: 0; top: 0; background: rgb(255, 0, 0); z-index: 1; }
            #high { left: 50px; top: 50px; background: rgb(0, 255, 0); z-index: 5; }
            #auto { left: 300px; top: 0; background: rgb(255, 255, 255); }
            """,
            """
            <div id="auto" class="box" data-start="0" data-duration="3"></div>
            <div id="high" class="box" data-start="0" data-duration="3"></div>
            <div id="low" class="box" data-start="0" data-duration="3"></div>
            """
        );
        using IHtmlPage page = _provider.Open(
            new HtmlPageRequest(folder, "index.html", Width, Height),
            CancellationToken.None
        );

        IReadOnlyDictionary<string, int>? order = page.GetPaintOrder(0, null, CancellationToken.None);

        Assert.That(order, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            // z-index auto paints with the z-index 0 positioned boxes, which is under 1 and 5 whatever the document says.
            Assert.That(order!["auto"], Is.LessThan(order["low"]));
            Assert.That(order["low"], Is.LessThan(order["high"]));
        }
    }

    [Test]
    public void Clips_in_the_flow_of_the_page_are_painted_in_the_order_of_the_document()
    {
        // Boxes that are not positioned share the paint order of the page, and are painted one after the other.
        string folder = WritePage(
            "flow",
            """
            .box { position: static; display: block; }
            .first { background: rgb(255, 0, 0); }
            .second { background: rgb(0, 255, 0); }
            .third { background: rgb(0, 0, 255); }
            """,
            """
            <div id="first" class="box first" data-start="0" data-duration="3"></div>
            <div id="second" class="box second" data-start="0" data-duration="3"></div>
            <div id="third" class="box third" data-start="0" data-duration="3"></div>
            """
        );
        using IHtmlPage page = _provider.Open(
            new HtmlPageRequest(folder, "index.html", Width, Height),
            CancellationToken.None
        );

        IReadOnlyDictionary<string, int>? order = page.GetPaintOrder(0, null, CancellationToken.None);

        Assert.That(order, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(order!["first"], Is.LessThan(order["second"]));
            Assert.That(order["second"], Is.LessThan(order["third"]));
        }
    }

    // A page of the shape of the composition one: a root, the style that says where the boxes are, and the boxes.
    private string WritePage(string name, string style, string boxes)
    {
        string folder = Path.Combine(_scratch, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "index.html"),
            $$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><style>
              html, body { margin: 0; background: transparent; }
              #root { position: relative; width: 400px; height: 200px; }
              .box { position: absolute; width: 100px; height: 100px; }
              {{style}}
            </style></head><body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="3" data-width="400" data-height="200">
              {{boxes}}
            </div>
            <script>window.__hf = { duration: 3, seek: function (t) { } };</script>
            </body></html>
            """
        );
        return folder;
    }

    private IHtmlPage Open() =>
        _provider.Open(new HtmlPageRequest(_folder, "index.html", Width, Height), CancellationToken.None);

    private static byte[] Pixels(Bitmap bitmap) => bitmap.GetPixelSpan().ToArray();

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }

    private static void AssertColor(Bitmap bitmap, int x, int y, byte r, byte g, byte b, int tolerance = 2)
    {
        Color actual = Pixel(bitmap, x, y);
        Assert.That(
            actual.A >= 253
                && Math.Abs(actual.R - r) <= tolerance
                && Math.Abs(actual.G - g) <= tolerance
                && Math.Abs(actual.B - b) <= tolerance,
            $"At ({x}, {y}) expected ({r}, {g}, {b}) but was {actual}"
        );
    }

    private static void AssertEmpty(Bitmap bitmap, int x, int y)
    {
        Color actual = Pixel(bitmap, x, y);
        Assert.That(actual.A, Is.Zero, $"At ({x}, {y}) expected nothing but was {actual}");
    }
}
