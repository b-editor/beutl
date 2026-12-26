using System.Diagnostics;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;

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

    private Task<HtmlPage> Open(string page, TimeSpan? frameTimeout = null) =>
        _client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = CefTestEnvironment.PageFolder(page),
                Width = 640,
                Height = 360,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = frameTimeout ?? TimeSpan.FromSeconds(20),
            }
        );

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
    public async Task A_page_disposed_while_frames_are_asked_for_ends_every_one_of_those_calls()
    {
        HtmlPage page = await Open("slow-seek");
        // A frame that never finishes, because the page's seek never settles, and another that waits for its turn.
        Task<HtmlPageFrame> running = page.RenderAsync(1);
        await Task.Delay(500);
        Task<HtmlPageFrame> queued = page.RenderAsync(1);
        await Task.Delay(200);

        await page.DisposeAsync();

        Exception? runningError = await FaultOf(running);
        Exception? queuedError = await FaultOf(queued);
        string pageName = typeof(HtmlPage).FullName!;
        Assert.That(runningError, Is.Not.Null);
        Assert.That(
            runningError is ObjectDisposedException disposed && disposed.ObjectName != pageName,
            Is.False,
            "the call that was running failed on a gate that was disposed under it: " + runningError
        );
        Assert.That(queuedError, Is.InstanceOf<ObjectDisposedException>().And.Property("ObjectName").EqualTo(pageName));
        // The worker is not harmed by it.
        await using HtmlPage again = await Open("seek-box");
        using HtmlPageFrame frame = await again.RenderAsync(1);
        FrameAssert.AssertPixel(frame, 250, 100, 0, 0, 255, 255);
    }

    // The task has to end within a bound, as a call that waits for a gate that is gone does not.
    private static async Task<Exception?> FaultOf(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(15));
            return null;
        }
        catch (TimeoutException ex)
        {
            Assert.Fail("a call to the page did not end after the page was disposed: " + ex.Message);
            return ex;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Test]
    public async Task Waiting_for_a_seek_that_takes_long_does_not_keep_a_core_busy()
    {
        // The seek at 1 s never settles, so the frame waits until it times out; the loop of the worker has nothing to do meanwhile.
        await using HtmlPage page = await Open("slow-seek", TimeSpan.FromSeconds(8));
        Task<HtmlPageFrame> hung = page.RenderAsync(1);
        // Chromium's background threads on Windows can keep working for several seconds after the page opens.
        await Task.Delay(OperatingSystem.IsWindows() ? 3500 : 1000);

        using Process worker = Process.GetProcessById(_process.ProcessId);
        TimeSpan before = worker.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(2));
        worker.Refresh();
        TimeSpan used = worker.TotalProcessorTime - before;
        double share = used.TotalSeconds / watch.Elapsed.TotalSeconds;
        TestContext.Out.WriteLine(
            $"The worker used {used.TotalMilliseconds:0} ms of CPU in {watch.Elapsed.TotalMilliseconds:0} ms ({share:P0} of a core)."
        );

        Assert.That(share, Is.LessThan(0.35), "the worker spun while it waited");
        Assert.That(hung.IsCompleted, Is.False);
        _process.Kill();
        await Assert.CatchAsync<HtmlWorkerException>(() => hung);
    }

    [Test]
    public async Task A_page_whose_open_was_cancelled_is_closed_in_the_worker_when_it_has_loaded()
    {
        await _process.EnsureStartedAsync();
        var closed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _process.AbandonedPageClosed += closed.SetResult;
        using var cancellation = new CancellationTokenSource();

        // A page without the contract keeps the worker waiting for it for a moment before the page is open, which is the time
        // to cancel in; the worker does not know that the host no longer waits.
        Task<HtmlPage> opening = _client.OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = CefTestEnvironment.PageFolder("no-contract"),
                Width = 320,
                Height = 180,
                ReadyTimeout = TimeSpan.FromSeconds(6),
                FrameTimeout = TimeSpan.FromSeconds(20),
            },
            cancellation.Token
        );
        await Task.Delay(600);
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => opening);

        int pageId = await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Nothing is left in the worker under that id: a frame of it is refused.
        IpcConnection connection = await _process.EnsureStartedAsync();
        FFmpegWorkerException? refused = await Assert.CatchAsync<FFmpegWorkerException>(async () =>
            await connection.RequestAsync<HtmlRenderFrameRequest, HtmlRenderFrameResponse>(
                MessageType.RenderHtmlFrame,
                MessageType.RenderHtmlFrameResult,
                new HtmlRenderFrameRequest
                {
                    PageId = pageId,
                    Time = 0,
                    Slot = 0,
                }
            )
        );
        Assert.That(refused!.Message, Does.Contain("no page"));
    }

    [Test]
    public async Task An_exit_that_is_seen_twice_is_reported_once()
    {
        int crashes = 0;
        _process.Crashed += _ => Interlocked.Increment(ref crashes);
        await using HtmlPage page = await Open("seek-box");
        int generation = _process.Generation;

        // The exit event and the check that follows the subscription to it can both see the same exit.
        _process.OnExited(generation);
        _process.OnExited(generation);

        Assert.That(Volatile.Read(ref crashes), Is.EqualTo(1));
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
