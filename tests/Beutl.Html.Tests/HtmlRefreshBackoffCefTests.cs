using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// A page whose request for the browser's frame is dropped asks again after a short wait that doubles up to a quarter of a second,
/// whether or not the page shows a picture that moves (#5881).
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlRefreshBackoffCefTests
{
    private readonly Dictionary<string, string?> _environment = [];
    private HtmlWorkerProcess? _process;

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        _process = null;
        foreach ((string name, string? value) in _environment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        _environment.Clear();
    }

    [TestCase("animating")]
    [TestCase("seek-box")]
    public async Task A_page_without_a_picture_that_moves_waits_25_ms_first_and_then_twice_as_long_up_to_250_ms(string page)
    {
        CefTestEnvironment.RequireRenderer();
        Remember("BEUTL_CEF_TEST_DROP_REFRESHES");
        Remember("BEUTL_CEF_TRACE");
        Environment.SetEnvironmentVariable("BEUTL_CEF_TEST_DROP_REFRESHES", "6");
        Environment.SetEnvironmentVariable("BEUTL_CEF_TRACE", "1");
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        await using HtmlPage opened = await new HtmlWorkerClient(_process).OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder(page),
            Width = 200,
            Height = 100,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = TimeSpan.FromSeconds(6),
        });

        using HtmlPageFrame frame = await opened.RenderAsync(0.5);

        string[] retries = [.. frame.Warnings.Where(w => w.Contains("did not come within", StringComparison.Ordinal))];
        string[] expected =
        [
            "the browser's frame did not come within 25 ms; it was asked for again",
            "the browser's frame did not come within 50 ms; it was asked for again",
            "the browser's frame did not come within 100 ms; it was asked for again",
            "the browser's frame did not come within 200 ms; it was asked for again",
            "the browser's frame did not come within 250 ms; it was asked for again",
            "the browser's frame did not come within 250 ms; it was asked for again",
        ];
        Assert.That(retries.Take(expected.Length), Is.EqualTo(expected));
        Assert.That(retries.Skip(expected.Length),
            Has.All.EqualTo("the browser's frame did not come within 250 ms; it was asked for again"),
            "additional real capture timeouts keep the 250 ms cap.");
        Assert.That(frame.PixelWidth, Is.EqualTo(200));
        FrameAssert.AssertPixel(frame, 150, 60, 0, 0, 255, 255);
    }

    private void Remember(string name)
        => _environment.TryAdd(name, Environment.GetEnvironmentVariable(name));
}
