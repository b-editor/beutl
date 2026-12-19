using System.Diagnostics;

namespace Beutl.Html.Tests;

/// <summary>A worker that dies, and a page that hangs, take down neither the host nor the pages that are fine.</summary>
[TestFixture]
[NonParallelizable]
public class HtmlRecoveryTests
{
    private HtmlWorkerProcess _process = null!;
    private HtmlWorkerClient _client = null!;

    [SetUp]
    public void StartWorker()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _client = new HtmlWorkerClient(_process);
    }

    [TearDown]
    public void StopWorker() => _process?.Dispose();

    private Task<HtmlPage> Open(string page, TimeSpan? frameTimeout = null)
        => _client.OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder(page),
            Width = 640,
            Height = 360,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = frameTimeout ?? TimeSpan.FromSeconds(20),
        });

    [Test]
    public async Task Killing_the_worker_during_a_frame_fails_that_frame_and_the_next_page_works_again()
    {
        int crashes = 0;
        _process.Crashed += _ => Interlocked.Increment(ref crashes);
        HtmlPage page = await Open("slow-seek");
        int firstGeneration = _process.Generation;
        // A frame that never finishes, because the page's seek never settles.
        Task<HtmlPageFrame> hung = page.RenderAsync(1);
        await Task.Delay(800);
        Assert.That(hung.IsCompleted, Is.False);

        int pid = _process.ProcessId;
        Assert.That(pid, Is.GreaterThan(0));
        using (Process worker = Process.GetProcessById(pid))
        {
            worker.Kill(entireProcessTree: true);
            await worker.WaitForExitAsync();
        }

        HtmlWorkerException? error = await Assert.ThrowsAsync<HtmlWorkerException>(() => hung);
        Assert.That(error!.Message, Does.Contain("stopped"));
        Assert.That(page.IsUsable, Is.False);
        await WaitUntil(() => Volatile.Read(ref crashes) == 1);
        // The old page is gone for good, and says so rather than hanging.
        await Assert.ThrowsAsync<HtmlWorkerException>(() => page.RenderAsync(0));
        await page.DisposeAsync();

        // The next page starts a new worker, and its frames are right.
        await using HtmlPage again = await Open("seek-box");
        Assert.That(_process.Generation, Is.EqualTo(firstGeneration + 1));
        using HtmlPageFrame frame = await again.RenderAsync(1);
        FrameAssert.AssertPixel(frame, 250, 100, 0, 0, 255, 255);
    }

    [Test]
    public async Task Killing_the_worker_between_frames_is_noticed_by_the_next_frame()
    {
        await using HtmlPage page = await Open("seek-box");
        using (HtmlPageFrame before = await page.RenderAsync(0))
        {
            Assert.That(FrameAssert.CountOpaque(before), Is.EqualTo(100 * 100));
        }

        _process.Kill();
        await WaitUntil(() => !_process.IsRunning);

        HtmlWorkerException? error = await Assert.ThrowsAsync<HtmlWorkerException>(() => page.RenderAsync(0.5));
        Assert.That(error, Is.Not.Null);

        await using HtmlPage again = await Open("seek-box");
        using HtmlPageFrame after = await again.RenderAsync(0.5);
        FrameAssert.AssertPixel(after, 150, 100, 0, 0, 255, 255);
    }

    [Test]
    public async Task A_page_whose_script_never_ends_is_reported_and_the_other_pages_go_on()
    {
        await using HtmlPage good = await Open("seek-box");
        await using HtmlPage stuck = await Open("loops", TimeSpan.FromSeconds(2));

        var watch = Stopwatch.StartNew();
        HtmlRenderException? error = await Assert.ThrowsAsync<HtmlRenderException>(() => stuck.RenderAsync(1));

        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)));
        Assert.That(error!.Message, Does.Contain("Timed out"));
        // A page that timed out is not used again: it says so at once.
        HtmlRenderException? again = await Assert.ThrowsAsync<HtmlRenderException>(() => stuck.RenderAsync(0));
        Assert.That(again!.Message, Does.Contain("no longer usable"));

        using HtmlPageFrame frame = await good.RenderAsync(1);
        FrameAssert.AssertPixel(frame, 250, 100, 0, 0, 255, 255);
        Assert.That(_process.IsRunning, Is.True);
    }

    [Test]
    public async Task A_cancelled_frame_leaves_the_page_usable()
    {
        await using HtmlPage page = await Open("seek-box");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => page.RenderAsync(0.5, null, cancellation.Token));

        using HtmlPageFrame frame = await page.RenderAsync(0.5);
        FrameAssert.AssertPixel(frame, 150, 100, 0, 0, 255, 255);
    }

    [Test]
    public async Task Disposing_the_host_side_ends_the_worker_process()
    {
        await using (HtmlPage page = await Open("seek-box"))
        {
            Assert.That(_process.IsRunning, Is.True);
        }

        int pid = _process.ProcessId;
        _process.Dispose();

        await WaitUntil(() =>
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                return p.HasExited;
            }
            catch (ArgumentException)
            {
                return true;
            }
        });
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.That(deadline.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)), "timed out waiting");
            await Task.Delay(25);
        }
    }
}
