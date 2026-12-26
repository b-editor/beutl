namespace Beutl.Html.Tests;

/// <summary>What a real browser says of the order in which it paints the clips of a page, for the kinds of clip that a page has.</summary>
[TestFixture]
[NonParallelizable]
public sealed class PagePaintOrderCefTests
{
    private const string Page = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <style>
          html, body { margin: 0; background: transparent; }
          #root { width: 400px; height: 300px; }
          .c { width: 100px; height: 40px; }
          #s1 { background: #c00; }
          #s2 { background: #0c0; margin-top: -20px; }
          #s3 { background: #00c; margin-top: -20px; }
          #p { position: absolute; left: 20px; top: 10px; width: 100px; height: 100px; background: #888; z-index: 1; }
          #hidden { position: absolute; left: 200px; top: 10px; visibility: hidden; background: #000; }
          #gone { display: none; }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="4" data-width="400" data-height="300">
          <div id="s1" class="c" data-start="0" data-duration="4"></div>
          <div id="p" data-start="0" data-duration="4"></div>
          <div id="s2" class="c" data-start="0" data-duration="4"></div>
          <div id="hidden" class="c" data-start="0" data-duration="4"></div>
          <div id="gone" class="c" data-start="0" data-duration="4"></div>
          <div id="s3" class="c" data-start="0" data-duration="4"></div>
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
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-paint-order-" + Guid.NewGuid().ToString("N"));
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
    public async Task Clips_that_are_not_positioned_are_ranked_in_the_order_of_the_document_below_those_that_are()
    {
        var client = new HtmlWorkerClient(_process);
        await using HtmlPage page = await client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = _folder,
                Width = 400,
                Height = 300,
            }
        );

        IReadOnlyDictionary<string, int> order = await page.QueryPaintOrderAsync(1, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            // The clips in the flow of the page share the layer of the root element, which the browser numbers 1, and are painted in the
            // order of the document. They are painted, and are not taken for clips that paint nothing.
            Assert.That(order["s1"], Is.EqualTo(1));
            Assert.That(order["s2"], Is.EqualTo(2));
            Assert.That(order["s3"], Is.EqualTo(3));
            // A positioned clip with a z-index is a layer of its own, above them.
            Assert.That(order["p"], Is.EqualTo(4));
            // A clip that is hidden, or not displayed, is one the page has and does not paint.
            Assert.That(order["hidden"], Is.Zero);
            Assert.That(order["gone"], Is.Zero);
            Assert.That(order, Has.Count.EqualTo(6));
        }
    }
}
