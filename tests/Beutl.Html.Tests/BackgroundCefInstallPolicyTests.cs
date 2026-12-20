using System.Net;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// What the editor does when a page needs CEF: it downloads it at once and asks nothing, the preview that asked is told that the page
/// cannot be drawn yet without waiting for the download, and a render that writes its output waits for it.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class BackgroundCefInstallPolicyTests
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(20);

    private string _home = null!;
    private byte[] _payload = null!;
    private CefDistribution _distribution = null!;
    private string? _overridden;

    [SetUp]
    public void SetUp()
    {
        _home = Path.Combine(Path.GetTempPath(), "bt-cef-background-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_home);
        _payload = new byte[1024 * 1024 + 5];
        new Random(5832).NextBytes(_payload);
        _distribution = CefInstallerTests.Distribution(_payload);
        // A developer's override would make the service refuse to download.
        _overridden = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, null);
        if (!CefInstaller.IsSupported)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor, so there is nothing to download.");
        }
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _overridden);
        Directory.Delete(_home, recursive: true);
    }

    private CefInstallService CreateService(Func<HttpMessageHandler> handler)
        => new(() => new CefInstaller(_home, _distribution, () => new HttpClient(handler()), CefInstallerTests.ExtractFakeDistribution));

    // Completes when the service says that a download of its own ended with CEF installed.
    private static Task WhenInstalled(CefInstallService service)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Installed += () => source.TrySetResult();
        return source.Task;
    }

    [Test]
    public async Task A_page_starts_the_download_and_is_told_at_once_that_it_is_drawn_when_it_is_installed()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(() => new CefInstallerTests.GatedHandler(requested, release.Task, _payload));
        Task installed = WhenInstalled(service);
        var policy = new BackgroundCefInstallPolicy(service);

        // The call that the drawing thread makes, which must not wait for the download that is held back here.
        string? failure = null;
        Task<bool> call = Task.Run(() => policy.TryEnsureInstalled(CancellationToken.None, out failure));
        bool returnedAtOnce = call.Wait(TimeSpan.FromSeconds(5));
        await requested.Task.WaitAsync(s_patience);
        CefInstallStatus whileDownloading = service.Status;
        bool second = policy.TryEnsureInstalled(CancellationToken.None, out string? secondFailure);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(returnedAtOnce, Is.True, "The drawing thread did not wait for the download, which is still held back.");
            Assert.That(returnedAtOnce && call.Result, Is.False);
            Assert.That(installed.IsCompleted, Is.False);
            Assert.That(failure, Is.EqualTo(CefInstallService.DownloadingMessage));
            Assert.That(whileDownloading.State, Is.EqualTo(CefInstallState.Installing));
            Assert.That(second, Is.False);
            Assert.That(secondFailure, Is.EqualTo(failure), "A page that asks again is told the same, so the log says it once.");
        }

        release.SetResult();
        await installed.WaitAsync(s_patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out string? laterFailure), Is.True);
            Assert.That(laterFailure, Is.Null);
            Assert.That(service.Status.State, Is.EqualTo(CefInstallState.Idle));
            Assert.That(new CefInstaller(_home, _distribution, () => new HttpClient(), CefInstallerTests.ExtractFakeDistribution).IsInstalled, Is.True);
        }
    }

    // The page that is told that CEF is being downloaded is not told that CEF cannot be had: the first is how a new install starts,
    // and the second is a failure.
    [Test]
    public async Task A_page_is_told_that_CEF_is_being_downloaded_and_not_that_it_cannot_be_had()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(() => new CefInstallerTests.GatedHandler(requested, release.Task, _payload));
        Task installed = WhenInstalled(service);
        var policy = new BackgroundCefInstallPolicy(service);

        CefInstallResult first = policy.Ensure(CancellationToken.None);
        await requested.Task.WaitAsync(s_patience);
        CefInstallResult second = policy.Ensure(CancellationToken.None);
        release.SetResult();
        await installed.WaitAsync(s_patience);
        CefInstallResult after = policy.Ensure(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new CefInstallResult(false, CefInstallService.DownloadingMessage, Installing: true)));
            Assert.That(second, Is.EqualTo(first), "A page that asks again while it runs is told the same.");
            Assert.That(after, Is.EqualTo(new CefInstallResult(true, null)), "Once it is installed, nothing is being downloaded.");
        }
    }

    [Test]
    public async Task A_download_that_failed_is_not_told_as_one_that_is_under_way_until_it_is_tried_again()
    {
        using var service = CreateService(() => new CefInstallerTests.StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var policy = new BackgroundCefInstallPolicy(service);
        await policy.WaitForInstallAsync(CancellationToken.None);

        CefInstallResult failed = policy.Ensure(CancellationToken.None);
        service.RetryDelay = TimeSpan.Zero;
        CefInstallResult again = policy.Ensure(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.Installed, Is.False);
            Assert.That(failed.Installing, Is.False, "A download that failed is a failure, which the page reports as one.");
            Assert.That(failed.Failure, Does.Contain("could not be downloaded").And.Contain("503"));
            Assert.That(again, Is.EqualTo(new CefInstallResult(false, CefInstallService.DownloadingMessage, Installing: true)), "Tried again, it is under way again.");
        }
    }

    [Test]
    public void A_folder_that_cannot_be_used_is_not_told_as_a_download_under_way()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, Path.Combine(_home, "somewhere"));
        using var service = CreateService(() => new CefInstallerTests.StubHandler(_ => throw new InvalidOperationException("no request is made")));

        CefInstallResult result = new BackgroundCefInstallPolicy(service).Ensure(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Installed, Is.False);
            Assert.That(result.Installing, Is.False, "Nothing is downloaded, so nothing is on its way.");
            Assert.That(result.Failure, Does.Contain(CefInstallation.OverrideVariable));
        }
    }

    // The editor's preview draws a page, finds CEF missing and is told so; what the page then reports, the engine logs as information
    // or as an error by it.
    [Test]
    public async Task A_page_opened_while_CEF_downloads_fails_as_installing_and_after_a_failed_download_as_missing()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var downloading = CreateService(() => new CefInstallerTests.GatedHandler(requested, release.Task, _payload));
        using var failing = CreateService(() => new CefInstallerTests.StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var failingPolicy = new BackgroundCefInstallPolicy(failing);
        await failingPolicy.WaitForInstallAsync(CancellationToken.None);

        HtmlPageException? whileDownloading = OpenFailure(new BackgroundCefInstallPolicy(downloading));
        HtmlPageException? afterFailure = OpenFailure(failingPolicy);
        release.SetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileDownloading!.Failure, Is.EqualTo(HtmlPageFailure.RendererInstalling));
            Assert.That(whileDownloading.Message, Is.EqualTo(CefInstallService.DownloadingMessage));
            Assert.That(afterFailure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
            Assert.That(afterFailure.Message, Does.Contain("could not be downloaded"));
        }

        static HtmlPageException? OpenFailure(ICefInstallPolicy policy)
        {
            using var process = new HtmlWorkerProcess(static () => null, AppContext.BaseDirectory);
            var provider = new CefHtmlPageProvider(policy, new HtmlWorkerClient(process));
            return Assert.Throws<HtmlPageException>(() => provider.Open(
                new HtmlPageRequest(CefTestEnvironment.PageFolder("seek-box"), "index.html", 400, 200, 1f), CancellationToken.None));
        }
    }

    [Test]
    public async Task Pages_and_renders_that_ask_while_it_runs_share_one_download()
    {
        int requests = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(() => new CountingGatedHandler(() => Interlocked.Increment(ref requests), release.Task, _payload));
        Task installed = WhenInstalled(service);
        var policy = new BackgroundCefInstallPolicy(service);

        Task[] waits = [policy.WaitForInstallAsync(CancellationToken.None), policy.WaitForInstallAsync(CancellationToken.None)];
        bool[] pages = new bool[4];
        Task asking = Task.Run(() => Parallel.For(0, 4, i => pages[i] = policy.TryEnsureInstalled(CancellationToken.None, out _)));
        bool pagesReturnedAtOnce = asking.Wait(TimeSpan.FromSeconds(5));
        Task third = policy.WaitForInstallAsync(CancellationToken.None);
        release.SetResult();
        await Task.WhenAll([.. waits, third]).WaitAsync(s_patience);
        await installed.WaitAsync(s_patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pagesReturnedAtOnce, Is.True, "The pages did not wait for the download.");
            Assert.That(requests, Is.EqualTo(1), "One download served every page and render that asked.");
            Assert.That(pages, Is.All.False);
        }
    }

    [Test]
    public async Task A_render_that_writes_its_output_waits_for_the_download()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(() => new CefInstallerTests.GatedHandler(requested, release.Task, _payload));
        var policy = new BackgroundCefInstallPolicy(service);

        // The preview asks first, and goes on drawing; the export arrives while the download runs.
        Task<bool> preview = Task.Run(() => policy.TryEnsureInstalled(CancellationToken.None, out _));
        Assert.That(preview.Wait(TimeSpan.FromSeconds(5)), Is.True, "The preview did not wait for the download.");
        Assert.That(preview.Result, Is.False);
        await requested.Task.WaitAsync(s_patience);
        Task wait = policy.WaitForInstallAsync(CancellationToken.None);
        await Task.Delay(300);
        bool waitedWhileDownloading = !wait.IsCompleted;

        release.SetResult();
        await wait.WaitAsync(s_patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitedWhileDownloading, Is.True, "The render did not go on before the download ended.");
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out _), Is.True, "CEF is there when the wait ends.");
        }
    }

    [Test]
    public async Task A_render_that_stops_waiting_does_not_stop_the_download()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(() => new CefInstallerTests.GatedHandler(requested, release.Task, _payload));
        Task installed = WhenInstalled(service);
        var policy = new BackgroundCefInstallPolicy(service);
        using var cancellation = new CancellationTokenSource();

        Task wait = policy.WaitForInstallAsync(cancellation.Token);
        await requested.Task.WaitAsync(s_patience);
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await wait);

        release.SetResult();
        await installed.WaitAsync(s_patience);

        Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out _), Is.True, "The next page finds CEF installed.");
    }

    [Test]
    public async Task A_render_that_waited_says_once_that_cef_was_downloaded_and_the_preview_alone_says_nothing()
    {
        using var waited = CreateService(() => new CefInstallerTests.StubHandler(_ => Ok()));
        var waitedPolicy = new BackgroundCefInstallPolicy(waited);
        await waitedPolicy.WaitForInstallAsync(CancellationToken.None);
        string? summary = waitedPolicy.TakeInstallSummary();
        string? again = waitedPolicy.TakeInstallSummary();

        // A second home: the same payload downloaded for a page that nothing waits for.
        string otherHome = Path.Combine(_home, "preview");
        Directory.CreateDirectory(otherHome);
        var previewOnly = new CefInstallService(() => new CefInstaller(
            otherHome, _distribution, () => new HttpClient(new CefInstallerTests.StubHandler(_ => Ok())), CefInstallerTests.ExtractFakeDistribution));
        Task installed = WhenInstalled(previewOnly);
        var previewPolicy = new BackgroundCefInstallPolicy(previewOnly);
        previewPolicy.TryEnsureInstalled(CancellationToken.None, out _);
        await installed.WaitAsync(s_patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary, Does.Contain("downloaded").And.Contain("MB"));
            Assert.That(again, Is.Null, "It is said once.");
            Assert.That(previewPolicy.TakeInstallSummary(), Is.Null, "A download that nothing waited for is not a reason for a render to say it took long.");
        }

        previewOnly.Dispose();
    }

    [Test]
    public async Task A_failed_download_is_reported_with_its_reason_and_tried_again_after_the_delay()
    {
        int requests = 0;
        using var service = CreateService(() => new CefInstallerTests.StubHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        // The retry below publishes its statuses from a pool thread, possibly while the list is read.
        var statuses = new List<CefInstallStatus>();
        service.StatusChanged += status =>
        {
            lock (statuses)
            {
                statuses.Add(status);
            }
        };
        var policy = new BackgroundCefInstallPolicy(service);

        // The render that waits is told after the attempt; the page that does not is told that it is under way.
        await policy.WaitForInstallAsync(CancellationToken.None);
        CefInstallStatus failed = service.Status;
        bool soon = policy.TryEnsureInstalled(CancellationToken.None, out string? soonFailure);
        int afterFirst = requests;
        service.RetryDelay = TimeSpan.Zero;
        bool later = policy.TryEnsureInstalled(CancellationToken.None, out string? laterFailure);
        SpinWait.SpinUntil(() => Volatile.Read(ref requests) > afterFirst, s_patience);
        CefInstallState[] states;
        lock (statuses)
        {
            states = [.. statuses.Select(s => s.State)];
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.State, Is.EqualTo(CefInstallState.Failed));
            Assert.That(failed.Failure, Does.Contain("503"), "The reason of the failure is the status's.");
            Assert.That(states, Does.Contain(CefInstallState.Installing));
            Assert.That(soon, Is.False);
            Assert.That(soonFailure, Does.Contain("could not be downloaded").And.Contain("503"));
            Assert.That(afterFirst, Is.EqualTo(1), "A page that asked a moment later did not start another download.");
            Assert.That(later, Is.False);
            Assert.That(laterFailure, Is.EqualTo(CefInstallService.DownloadingMessage), "After the delay the next page that needs CEF tries again.");
            Assert.That(requests, Is.GreaterThan(afterFirst));
            Assert.That(policy.TakeInstallSummary(), Is.Null);
        }
    }

    [Test]
    public async Task The_status_follows_the_download_from_the_first_byte_to_the_end()
    {
        var statuses = new List<CefInstallStatus>();
        using var service = CreateService(() => new CefInstallerTests.StubHandler(_ => Ok()));
        service.StatusChanged += status =>
        {
            lock (statuses)
            {
                statuses.Add(status);
            }
        };
        Task installed = WhenInstalled(service);

        new BackgroundCefInstallPolicy(service).TryEnsureInstalled(CancellationToken.None, out _);
        await installed.WaitAsync(s_patience);
        await Task.Delay(100);

        CefInstallStatus[] seen;
        lock (statuses)
        {
            seen = [.. statuses];
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seen.First().State, Is.EqualTo(CefInstallState.Installing));
            Assert.That(
                seen.Any(s => s.Progress.Stage == CefInstallStage.Downloading && s.Progress.BytesDone == _payload.Length && s.Progress.BytesTotal == _payload.Length),
                Is.True,
                "The size is known from the pinned build, so the display can tell how far it got.");
            Assert.That(seen.Any(s => s.Progress.Stage == CefInstallStage.Extracting), Is.True);
            Assert.That(seen.Last().State, Is.EqualTo(CefInstallState.Idle));
        }
    }

    [Test]
    public async Task A_folder_named_by_the_override_is_never_downloaded_over()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, Path.Combine(_home, "somewhere"));
        using var service = CreateService(() => new CefInstallerTests.StubHandler(_ => throw new InvalidOperationException("no request is made")));
        var policy = new BackgroundCefInstallPolicy(service);

        bool page = policy.TryEnsureInstalled(CancellationToken.None, out string? failure);
        await policy.WaitForInstallAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page, Is.False);
            Assert.That(failure, Does.Contain(CefInstallation.OverrideVariable));
            Assert.That(service.Status.State, Is.EqualTo(CefInstallState.Idle), "Nothing was downloaded, so there is nothing to show.");
        }
    }

    [Test]
    public async Task An_installed_build_is_used_without_any_download()
    {
        using (var first = CreateService(() => new CefInstallerTests.StubHandler(_ => Ok())))
        {
            await new BackgroundCefInstallPolicy(first).WaitForInstallAsync(CancellationToken.None);
        }

        using var service = CreateService(() => new CefInstallerTests.StubHandler(_ => throw new InvalidOperationException("no request is made")));
        var policy = new BackgroundCefInstallPolicy(service);

        bool installed = policy.TryEnsureInstalled(CancellationToken.None, out string? failure);
        await policy.WaitForInstallAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(installed, Is.True);
            Assert.That(failure, Is.Null);
            Assert.That(service.Status.State, Is.EqualTo(CefInstallState.Idle));
        }
    }

    private HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) };

    // Answers once the test lets it, and counts the requests it was asked.
    private sealed class CountingGatedHandler(Action onRequest, Task gate, byte[] payload) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            await gate.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }
    }
}
