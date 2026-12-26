using System.Net;
using Beutl.Media.Html;
using Beutl.RuntimeComponents;
using Beutl.UnitTests.Core.RuntimeComponents;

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

    private readonly FakeCefBuild _build = new();
    private readonly List<RuntimeComponentManager> _managers = [];
    private string _home = null!;
    private string? _overridden;

    [SetUp]
    public void SetUp()
    {
        _home = Path.Combine(Path.GetTempPath(), "bt-cef-background-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_home);
        // A developer's override would make the installer refuse to download.
        _overridden = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, null);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _overridden);
        foreach (RuntimeComponentManager manager in _managers)
            manager.Dispose();
        _managers.Clear();
        Directory.Delete(_home, recursive: true);
    }

    private RuntimeComponentInstaller CreateInstaller(FakeServer server, string? home = null)
    {
        var manager = new RuntimeComponentManager(home ?? _home, () => server);
        _managers.Add(manager);
        return manager.Register(new CefComponent(home ?? _home, _build.Distribution));
    }

    // Answers with the build, whose first byte has to be enough until the gate is open.
    private FakeServer Held(Task gate) => new(_ => FakeServer.Ok(new HeldStream(_build.Archive, gate)));

    private static FakeServer Unavailable() => new(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

    private static FakeServer Untouched() => new(_ => throw new InvalidOperationException("no request is made"));

    private static async Task WhenRequestedAsync(FakeServer server)
    {
        using var timeout = new CancellationTokenSource(s_patience);
        while (server.Requests.Length == 0)
            await Task.Delay(5, timeout.Token);
    }

    // Completes when the installer says that CEF is there.
    private static Task WhenInstalled(RuntimeComponentInstaller installer)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        installer.Installed += () => source.TrySetResult();
        return source.Task;
    }

    [Test]
    public async Task A_page_starts_the_download_and_is_told_at_once_that_it_is_drawn_when_it_is_installed()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeServer server = Held(release.Task);
        RuntimeComponentInstaller service = CreateInstaller(server);
        Task installed = WhenInstalled(service);
        var policy = new BackgroundCefInstallPolicy(service);

        // The call that the drawing thread makes, which must not wait for the download that is held back here.
        string? failure = null;
        Task<bool> call = Task.Run(() => policy.TryEnsureInstalled(CancellationToken.None, out failure));
        bool returnedAtOnce = call.Wait(TimeSpan.FromSeconds(5));
        await WhenRequestedAsync(server);
        RuntimeComponentStatus whileDownloading = service.Status;
        bool second = policy.TryEnsureInstalled(CancellationToken.None, out string? secondFailure);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                returnedAtOnce,
                Is.True,
                "The drawing thread did not wait for the download, which is still held back."
            );
            Assert.That(returnedAtOnce && call.Result, Is.False);
            Assert.That(installed.IsCompleted, Is.False);
            Assert.That(failure, Is.EqualTo(CefInstallResult.DownloadingMessage));
            Assert.That(whileDownloading.State, Is.EqualTo(RuntimeComponentState.Installing));
            Assert.That(second, Is.False);
            Assert.That(
                secondFailure,
                Is.EqualTo(failure),
                "A page that asks again is told the same, so the log says it once."
            );
        }

        release.SetResult();
        await installed.WaitAsync(s_patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out string? laterFailure), Is.True);
            Assert.That(laterFailure, Is.Null);
            Assert.That(service.Status.State, Is.EqualTo(RuntimeComponentState.Idle));
            Assert.That(new CefComponent(_home, _build.Distribution).IsInstalled, Is.True);
        }
    }

    // The page that is told that CEF is being downloaded is not told that CEF cannot be had: the first is how a new install starts,
    // and the second is a failure.
    [Test]
    public async Task A_page_is_told_that_CEF_is_being_downloaded_and_not_that_it_cannot_be_had()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeServer server = Held(release.Task);
        RuntimeComponentInstaller service = CreateInstaller(server);
        Task installed = WhenInstalled(service);
        var policy = new BackgroundCefInstallPolicy(service);

        CefInstallResult first = policy.Ensure(CancellationToken.None);
        await WhenRequestedAsync(server);
        CefInstallResult second = policy.Ensure(CancellationToken.None);
        release.SetResult();
        await installed.WaitAsync(s_patience);
        CefInstallResult after = policy.Ensure(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                first,
                Is.EqualTo(new CefInstallResult(false, CefInstallResult.DownloadingMessage, Installing: true))
            );
            Assert.That(second, Is.EqualTo(first), "A page that asks again while it runs is told the same.");
            Assert.That(
                after,
                Is.EqualTo(new CefInstallResult(true, null)),
                "Once it is installed, nothing is being downloaded."
            );
        }
    }

    [Test]
    public async Task A_download_that_failed_is_not_told_as_one_that_is_under_way_until_it_is_tried_again()
    {
        RuntimeComponentInstaller service = CreateInstaller(Unavailable());
        var policy = new BackgroundCefInstallPolicy(service);
        await policy.WaitForInstallAsync(CancellationToken.None);

        CefInstallResult failed = policy.Ensure(CancellationToken.None);
        service.RetryDelay = TimeSpan.Zero;
        CefInstallResult again = policy.Ensure(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.Installed, Is.False);
            Assert.That(
                failed.Installing,
                Is.False,
                "A download that failed is a failure, which the page reports as one."
            );
            Assert.That(failed.Failure, Does.Contain("could not be downloaded").And.Contain("503"));
            Assert.That(
                again,
                Is.EqualTo(new CefInstallResult(false, CefInstallResult.DownloadingMessage, Installing: true)),
                "Tried again, it is under way again."
            );
        }
    }

    [Test]
    public void A_folder_that_cannot_be_used_is_not_told_as_a_download_under_way()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, Path.Combine(_home, "somewhere"));
        RuntimeComponentInstaller service = CreateInstaller(Untouched());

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
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RuntimeComponentInstaller downloading = CreateInstaller(Held(release.Task));
        RuntimeComponentInstaller failing = CreateInstaller(Unavailable());
        var failingPolicy = new BackgroundCefInstallPolicy(failing);
        await failingPolicy.WaitForInstallAsync(CancellationToken.None);

        HtmlPageException? whileDownloading = OpenFailure(new BackgroundCefInstallPolicy(downloading));
        HtmlPageException? afterFailure = OpenFailure(failingPolicy);
        release.SetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileDownloading!.Failure, Is.EqualTo(HtmlPageFailure.RendererInstalling));
            Assert.That(whileDownloading.Message, Is.EqualTo(CefInstallResult.DownloadingMessage));
            Assert.That(afterFailure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
            Assert.That(afterFailure.Message, Does.Contain("could not be downloaded"));
        }

        static HtmlPageException? OpenFailure(ICefInstallPolicy policy)
        {
            using var process = new HtmlWorkerProcess(static () => null, AppContext.BaseDirectory);
            var provider = new CefHtmlPageProvider(policy, new HtmlWorkerClient(process));
            return Assert.Throws<HtmlPageException>(() =>
                provider.Open(
                    new HtmlPageRequest(CefTestEnvironment.PageFolder("seek-box"), "index.html", 400, 200, 1f),
                    CancellationToken.None
                )
            );
        }
    }

    [Test]
    public async Task A_render_that_writes_its_output_waits_for_the_download()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeServer server = Held(release.Task);
        RuntimeComponentInstaller service = CreateInstaller(server);
        var policy = new BackgroundCefInstallPolicy(service);

        // The preview asks first, and goes on drawing; the export arrives while the download runs.
        Task<bool> preview = Task.Run(() => policy.TryEnsureInstalled(CancellationToken.None, out _));
        Assert.That(preview.Wait(TimeSpan.FromSeconds(5)), Is.True, "The preview did not wait for the download.");
        Assert.That(preview.Result, Is.False);
        await WhenRequestedAsync(server);
        Task wait = policy.WaitForInstallAsync(CancellationToken.None);
        await Task.Delay(300);
        bool waitedWhileDownloading = !wait.IsCompleted;

        release.SetResult();
        await wait.WaitAsync(s_patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitedWhileDownloading, Is.True, "The render did not go on before the download ended.");
            Assert.That(
                policy.TryEnsureInstalled(CancellationToken.None, out _),
                Is.True,
                "CEF is there when the wait ends."
            );
        }
    }

    [Test]
    public async Task A_render_that_waited_says_once_that_cef_was_downloaded_and_the_preview_alone_says_nothing()
    {
        RuntimeComponentInstaller waited = CreateInstaller(new FakeServer(_ => FakeServer.Ok(_build.Archive)));
        var waitedPolicy = new BackgroundCefInstallPolicy(waited);
        await waitedPolicy.WaitForInstallAsync(CancellationToken.None);
        string? summary = waitedPolicy.TakeInstallSummary();
        string? again = waitedPolicy.TakeInstallSummary();

        // A second home: the same build downloaded for a page that nothing waits for.
        string otherHome = Path.Combine(_home, "preview");
        Directory.CreateDirectory(otherHome);
        RuntimeComponentInstaller previewOnly = CreateInstaller(
            new FakeServer(_ => FakeServer.Ok(_build.Archive)),
            otherHome
        );
        Task installed = WhenInstalled(previewOnly);
        var previewPolicy = new BackgroundCefInstallPolicy(previewOnly);
        previewPolicy.TryEnsureInstalled(CancellationToken.None, out _);
        await installed.WaitAsync(s_patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary, Does.Contain("downloaded").And.Contain("MB"));
            Assert.That(again, Is.Null, "It is said once.");
            Assert.That(
                previewPolicy.TakeInstallSummary(),
                Is.Null,
                "A download that nothing waited for is not a reason for a render to say it took long."
            );
        }
    }

    [Test]
    public async Task A_folder_named_by_the_override_is_never_downloaded_over()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, Path.Combine(_home, "somewhere"));
        RuntimeComponentInstaller service = CreateInstaller(Untouched());
        var policy = new BackgroundCefInstallPolicy(service);

        bool page = policy.TryEnsureInstalled(CancellationToken.None, out string? failure);
        await policy.WaitForInstallAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page, Is.False);
            Assert.That(failure, Does.Contain(CefInstallation.OverrideVariable));
            Assert.That(
                service.Status.State,
                Is.EqualTo(RuntimeComponentState.Idle),
                "Nothing was downloaded, so there is nothing to show."
            );
        }
    }

    [Test]
    public async Task An_installed_build_is_used_without_any_download()
    {
        await new BackgroundCefInstallPolicy(
            CreateInstaller(new FakeServer(_ => FakeServer.Ok(_build.Archive)))
        ).WaitForInstallAsync(CancellationToken.None);

        RuntimeComponentInstaller service = CreateInstaller(Untouched());
        var policy = new BackgroundCefInstallPolicy(service);

        bool installed = policy.TryEnsureInstalled(CancellationToken.None, out string? failure);
        await policy.WaitForInstallAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(installed, Is.True);
            Assert.That(failure, Is.Null);
            Assert.That(service.Status.State, Is.EqualTo(RuntimeComponentState.Idle));
        }
    }
}
