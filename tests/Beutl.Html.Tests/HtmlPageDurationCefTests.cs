using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// A page that takes its length from a variable says it again when new values load it (#5805): what it said when it was opened is the
/// length for the values it was opened with, and the host used that for every set of values, so a clip whose variable was changed went on
/// being as long as it had been.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlPageDurationCefTests
{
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

    // The page is as long as the variable "seconds" says.
    private static string Seconds(int seconds) => $$"""{"seconds":{{seconds}}}""";

    private Task<HtmlPage> Open(string? variables) =>
        _client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = CefTestEnvironment.PageFolder("variables-duration"),
                Width = 200,
                Height = 100,
                VariablesJson = variables,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            }
        );

    [Test]
    public async Task Zero_is_reported_without_a_timeout_and_the_next_positive_duration_restores_the_contract()
    {
        await using HtmlPage page = await Open(Seconds(2));
        using (HtmlPageFrame frame = await page.RenderAsync(0, Seconds(0)).WaitAsync(TimeSpan.FromSeconds(10)))
        {
            Assert.That(frame.Warnings, Has.Some.Contain("duration"));
            Assert.That(page.HasFrameContract, Is.False);
            Assert.That(page.Duration, Is.Zero);
        }

        await page.QueryClipsAsync(0, Seconds(6), includeStyles: false, CancellationToken.None);
        Assert.That(page.HasFrameContract, Is.True);
        Assert.That(page.Duration, Is.EqualTo(6));

        HtmlMeasureClipsResponse measured = await page.MeasureClipsAsync(0, Seconds(0), ["box"]);
        Assert.That(measured.Warnings, Has.Some.Contain("duration"));
        Assert.That(page.HasFrameContract, Is.False);
    }

    [Test]
    public async Task A_page_opened_with_zero_can_gain_a_frame_contract()
    {
        await using HtmlPage page = await Open(Seconds(0)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(page.HasFrameContract, Is.False);
        using HtmlPageFrame frame = await page.RenderAsync(0, Seconds(6));
        Assert.That(page.HasFrameContract, Is.True);
        Assert.That(page.Duration, Is.EqualTo(6));
    }

    [Test]
    public async Task A_frame_with_new_variables_says_the_length_that_they_give()
    {
        await using HtmlPage page = await Open(Seconds(2));
        double opened = page.Duration!.Value;

        using (await page.RenderAsync(0, Seconds(5))) { }

        double longer = page.Duration!.Value;
        using (await page.RenderAsync(0, Seconds(3))) { }

        double shorter = page.Duration!.Value;
        // No variables leave the page as it is, with the length that it has.
        using (await page.RenderAsync(0.5)) { }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(opened, Is.EqualTo(2), "the length for the values that it was opened with");
            Assert.That(longer, Is.EqualTo(5), "new values load the page again, and its length is the one they give");
            Assert.That(shorter, Is.EqualTo(3));
            Assert.That(page.Duration, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task A_frame_that_is_drawn_only_if_the_page_changed_says_the_length_for_new_variables_too()
    {
        await using HtmlPage page = await Open(Seconds(2));
        using HtmlPageFrame first = await page.RenderAsync(0, Seconds(4));

        // New values load the page again, so it is drawn whatever the stamp of the frame that the caller holds.
        HtmlPageFrame? other = await page.RenderIfChangedAsync(
            0,
            Seconds(9),
            null,
            requirePixels: true,
            first.Stamp,
            CancellationToken.None
        );
        other?.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(other, Is.Not.Null);
            Assert.That(page.Duration, Is.EqualTo(9));
        }
    }

    [Test]
    public async Task A_question_with_new_variables_says_the_length_that_they_give()
    {
        await using HtmlPage page = await Open(Seconds(2));

        await page.QueryClipsAsync(0, Seconds(7), includeStyles: false, CancellationToken.None);

        Assert.That(page.Duration, Is.EqualTo(7));
    }

    [Test]
    public async Task A_measure_with_new_variables_says_the_length_that_they_give()
    {
        await using HtmlPage page = await Open(Seconds(2));

        HtmlMeasureClipsResponse measured = await page.MeasureClipsAsync(0, Seconds(9), ["box"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(measured.Duration, Is.EqualTo(9));
            Assert.That(page.Duration, Is.EqualTo(9));
        }
    }

    // The page the engine draws is the one the host opened: it is asked through the provider, which reads what the page says after each call.
    [Test]
    public void The_page_of_the_provider_says_the_length_after_each_call()
    {
        var provider = new CefHtmlPageProvider(client: _client);
        var request = new HtmlPageRequest(
            CefTestEnvironment.PageFolder("variables-duration"),
            "index.html",
            200,
            100,
            1f,
            Seconds(2)
        );

        using IHtmlPage page = provider.Open(request, CancellationToken.None);
        double opened = page.Duration!.Value;
        using (Bitmap _ = page.Render(0, Seconds(6), CancellationToken.None)) { }

        double drawn = page.Duration!.Value;
        page.QueryClips(0, Seconds(8), includeStyles: false, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.HasFrameContract, Is.True);
            Assert.That(opened, Is.EqualTo(2));
            Assert.That(drawn, Is.EqualTo(6));
            Assert.That(page.Duration, Is.EqualTo(8));
        }
    }
}
