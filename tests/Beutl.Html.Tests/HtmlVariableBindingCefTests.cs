namespace Beutl.Html.Tests;

/// <summary>
/// Draws pages whose markup binds their variables, with data-var-text, data-var-src and custom properties. They skip, saying so, on a
/// machine where CEF is not installed.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlVariableBindingCefTests
{
    private const string Changed = """
        {"text":"rgb(0, 0, 255)","mixed":"rgb(255, 255, 0)","front":"rgb(0, 255, 255)","word":"letters","empty":"filled","count":12,
        "on":false,"picture":"blue.png","video":"second.webm","audio":"second.ogg","size":40,"page":"#404040","accent":"#00ffff",
        "dirty":"x;y\n","clean":"xy"}
        """;

    // Blue, green and red of a pixel.
    private static readonly (byte B, byte G, byte R) s_green = (0, 255, 0);
    private static readonly (byte B, byte G, byte R) s_blue = (255, 0, 0);
    private static readonly (byte B, byte G, byte R) s_yellow = (0, 255, 255);
    private static readonly (byte B, byte G, byte R) s_cyan = (255, 255, 0);
    private static readonly (byte B, byte G, byte R) s_magenta = (255, 0, 255);
    private static readonly (byte B, byte G, byte R) s_white = (255, 255, 255);
    private static readonly (byte B, byte G, byte R) s_gray = (128, 128, 128);
    private static readonly (byte B, byte G, byte R) s_defaultPage = (32, 32, 32);
    private static readonly (byte B, byte G, byte R) s_changedPage = (64, 64, 64);

    private HtmlWorkerProcess _process = null!;
    private HtmlWorkerClient _client = null!;

    [OneTimeSetUp]
    public void StartWorker()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _client = new HtmlWorkerClient(_process);
    }

    [OneTimeTearDown]
    public void StopWorker() => _process?.Dispose();

    [Test]
    public async Task The_bindings_of_the_markup_show_the_declared_defaults_and_then_the_values_of_the_clip()
    {
        await using HtmlPage page = await Open(CefTestEnvironment.PageFolder("variable-bindings"), "index.html");

        using (HtmlPageFrame defaults = await page.RenderAsync(0))
        {
            using (Assert.EnterMultipleScope())
            {
                // The checks of the page, in its order: the text of an element, of one with a child, of one without a text of its own,
                // of one whose id has no value; an empty string; a number and a boolean; a video and an audio source; a tag that
                // data-var-src is not for; a text split into letters; a text that the page wrote afterwards; elements made by scripts;
                // what an inline script read; a src that the page wrote afterwards; a value that would add declarations.
                AssertChecks(
                    defaults,
                    s_green,
                    s_blue,
                    s_yellow,
                    s_green,
                    s_green,
                    s_green,
                    s_green,
                    s_green,
                    s_green,
                    s_green,
                    s_magenta,
                    s_green,
                    s_green,
                    s_green,
                    s_green,
                    s_green
                );
                AssertBoxes(
                    defaults,
                    picture: s_green,
                    accent: s_magenta,
                    pastSize: s_defaultPage,
                    page: s_defaultPage
                );
            }
        }

        using HtmlPageFrame changed = await page.RenderAsync(0, Changed);
        using (Assert.EnterMultipleScope())
        {
            AssertChecks(
                changed,
                s_blue,
                s_yellow,
                s_cyan,
                s_green,
                s_green,
                s_green,
                s_green,
                s_green,
                s_green,
                s_green,
                s_magenta,
                s_blue,
                s_blue,
                s_green,
                s_green,
                s_green
            );
            AssertBoxes(changed, picture: s_blue, accent: s_cyan, pastSize: s_white, page: s_changedPage);
        }
    }

    [Test]
    public async Task A_page_that_applies_the_bindings_itself_draws_what_it_drew_before()
    {
        await using HtmlPage page = await Open(CefTestEnvironment.PageFolder("variable-bindings"), "own-runtime.html");

        using (HtmlPageFrame defaults = await page.RenderAsync(0))
        {
            using (Assert.EnterMultipleScope())
            {
                AssertPixel(defaults, 120, 120, s_green);
                AssertPixel(defaults, 220, 120, s_magenta);
                AssertPixel(defaults, 320, 120, s_green);
            }
        }

        using HtmlPageFrame changed = await page.RenderAsync(
            0,
            """{"text":"rgb(0, 0, 255)","picture":"blue.png","accent":"#00ffff"}"""
        );
        using (Assert.EnterMultipleScope())
        {
            AssertPixel(changed, 120, 120, s_blue);
            AssertPixel(changed, 220, 120, s_cyan);
            AssertPixel(changed, 320, 120, s_blue);
        }
    }

    [Test]
    public async Task Text_waits_until_the_parser_has_left_the_element()
    {
        // A heading far longer than the parser takes at once. The document is watched while it is read, and text written to the
        // heading then would be followed by the rest of the heading.
        string html = Page(
            "Bound",
            "<h1 id=\"cut\" data-var-text=\"v\" hidden>Authored "
                + new string('x', 4_000_000)
                + "</h1><div id=\"box\"></div>"
                + "<script>window.__hf = { duration: 1, seek: function () {"
                + " box.style.background = cut.textContent === 'Bound' ? 'rgb(0, 255, 0)' : 'rgb(255, 0, 0)'; } };</script>"
        );

        await AssertBoxOfGeneratedPage(html);
    }

    [Test]
    public async Task A_module_script_reads_the_bound_text_of_the_last_element()
    {
        // Nothing follows the paragraph while the document is read, so it is bound when the document has been read, which comes
        // before the module script runs.
        string html = Page(
            "rgb(0, 255, 0)",
            "<script type=\"module\">window.read = document.getElementById('last').textContent;</script><div id=\"box\"></div>"
                + "<script>window.__hf = { duration: 1, seek: function () { box.style.background = window.read; } };</script>"
                + "<p id=\"last\" data-var-text=\"v\" hidden>rgb(255, 0, 0)</p>"
        );

        await AssertBoxOfGeneratedPage(html);
    }

    // A page that declares the variable v with the default, and ends with its body and no line break, which would follow the last
    // element of the body.
    private static string Page(string value, string body) =>
        "<!doctype html><html data-composition-variables='[{\"id\":\"v\",\"type\":\"string\",\"default\":\""
        + value
        + "\"}]'>"
        + "<head><meta charset=\"utf-8\"><style>html, body { margin: 0; } #box { width: 100px; height: 100px; }</style></head>"
        + "<body>"
        + body
        + "</body></html>";

    private async Task AssertBoxOfGeneratedPage(string html)
    {
        string folder = Path.Combine(Path.GetTempPath(), "bt-binding-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "index.html"), html);
            await using HtmlPage page = await Open(folder, "index.html");
            using HtmlPageFrame frame = await page.RenderAsync(0);

            AssertPixel(frame, 50, 50, s_green);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private Task<HtmlPage> Open(string folder, string entry) =>
        _client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = folder,
                EntryFile = entry,
                Width = 640,
                Height = 360,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            }
        );

    // The boxes at the top of the fixture page, one for each check.
    private static void AssertChecks(HtmlPageFrame frame, params (byte B, byte G, byte R)[] colors)
    {
        for (int i = 0; i < colors.Length; i++)
        {
            AssertPixel(frame, 20 + (i * 30), 20, colors[i]);
        }
    }

    // What the fixture page draws with its bindings: the pictures, the custom properties and the colors behind them. The second white
    // box is 20 pixels wide by default and 40 with the changed size, which pastSize, at 30 pixels from its left, tells.
    private static void AssertBoxes(
        HtmlPageFrame frame,
        (byte B, byte G, byte R) picture,
        (byte B, byte G, byte R) accent,
        (byte B, byte G, byte R) pastSize,
        (byte B, byte G, byte R) page
    )
    {
        AssertPixel(frame, 120, 120, picture);
        AssertPixel(frame, 170, 120, s_green);
        AssertPixel(frame, 220, 120, accent);
        AssertPixel(frame, 270, 120, s_white);
        AssertPixel(frame, 290, 120, pastSize);
        AssertPixel(frame, 340, 120, s_green);
        AssertPixel(frame, 400, 120, s_gray);
        AssertPixel(frame, 460, 120, accent);
        AssertPixel(frame, 520, 120, s_green);
        AssertPixel(frame, 600, 300, page);
    }

    private static void AssertPixel(HtmlPageFrame frame, int x, int y, (byte B, byte G, byte R) color) =>
        FrameAssert.AssertPixel(frame, x, y, color.B, color.G, color.R, 255);
}
