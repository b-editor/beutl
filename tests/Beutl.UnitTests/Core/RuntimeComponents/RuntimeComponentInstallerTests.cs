using System.Net;
using Beutl.RuntimeComponents;

namespace Beutl.UnitTests.Core.RuntimeComponents;

// The one installer of a component: who may start it, who shares it, and what the user's own decisions change.
[TestFixture]
public sealed class RuntimeComponentInstallerTests
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(20);

    private string _home = null!;
    private CancellationTokenSource _timeout = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Directory.CreateTempSubdirectory("beutl-component-").FullName;
        _timeout = new CancellationTokenSource(s_patience);
    }

    [TearDown]
    public void TearDown()
    {
        _timeout.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Test]
    public async Task What_needs_it_goes_on_at_once_and_is_told_when_it_is_there()
    {
        var release = new TaskCompletionSource();
        FakeComponent component = Component(installing: (_, token) => release.Task.WaitAsync(token));
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);
        Task installed = WhenInstalled(installer);

        RuntimeComponentResult first = installer.Start();
        RuntimeComponentResult second = installer.Start();
        bool wasInstalledMeanwhile = installed.IsCompleted;
        release.SetResult();
        await installed;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new RuntimeComponentResult(false, IsInstalling: true)));
            Assert.That(second, Is.EqualTo(first), "Who asks again is told the same.");
            Assert.That(wasInstalledMeanwhile, Is.False);
            Assert.That(component.Installations, Is.EqualTo(1));
            Assert.That(installer.Start(), Is.EqualTo(new RuntimeComponentResult(true)));
            Assert.That(installer.Status, Is.EqualTo(RuntimeComponentStatus.Idle));
        }
    }

    [Test]
    public async Task All_who_ask_while_it_runs_share_one_installation()
    {
        var release = new TaskCompletionSource();
        FakeComponent component = Component(installing: (_, token) => release.Task.WaitAsync(token));
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        Task<RuntimeComponentResult>[] waits =
        [
            .. Enumerable.Range(0, 4).Select(_ => Task.Run(() => installer.EnsureInstalledAsync(_timeout.Token))),
            Task.Run(() => installer.InstallAsync(reinstall: false, _timeout.Token)),
        ];
        await WaitUntilAsync(() => component.Installations > 0);
        await Task.Delay(50);
        release.SetResult();
        RuntimeComponentResult[] results = await Task.WhenAll(waits);

        Assert.That(results, Is.All.EqualTo(new RuntimeComponentResult(true)));
        Assert.That(component.Installations, Is.EqualTo(1));
    }

    [Test]
    public async Task Who_stops_waiting_leaves_the_installation_to_the_next()
    {
        var release = new TaskCompletionSource();
        FakeComponent component = Component(installing: (_, token) => release.Task.WaitAsync(token));
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);
        using var impatient = new CancellationTokenSource();

        Task<RuntimeComponentResult> first = installer.EnsureInstalledAsync(impatient.Token);
        await impatient.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(() => first);
        Task<RuntimeComponentResult> second = installer.EnsureInstalledAsync(_timeout.Token);
        release.SetResult();

        Assert.That((await second).IsInstalled, Is.True);
        Assert.That(component.Installations, Is.EqualTo(1));
    }

    [Test]
    public async Task After_a_failure_only_the_user_tries_again_at_once()
    {
        FakeComponent component = Component(installing: (_, _) => throw new RuntimeComponentException("No luck."));
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        RuntimeComponentResult failed = await installer.EnsureInstalledAsync(_timeout.Token);
        RuntimeComponentStatus status = installer.Status;
        RuntimeComponentResult soon = installer.Start();
        int afterSoon = component.Installations;
        await installer.InstallAsync(reinstall: false, _timeout.Token);
        RuntimeComponentStatus afterUser = installer.Status;
        int afterAsked = component.Installations;
        installer.RetryDelay = TimeSpan.Zero;
        RuntimeComponentResult later = installer.Start();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                failed.Failure,
                Is.EqualTo(new RuntimeComponentFailure(RuntimeComponentFailureKind.Other, "No luck."))
            );
            Assert.That(
                status,
                Is.EqualTo(new RuntimeComponentStatus(RuntimeComponentState.Failed, Failure: failed.Failure))
            );
            Assert.That(
                soon,
                Is.EqualTo(failed),
                "A preview asks with every frame, so it is told the same for a while."
            );
            Assert.That(afterSoon, Is.EqualTo(1));
            Assert.That(afterAsked, Is.EqualTo(2));
            Assert.That(afterUser.IsUserRequested, Is.True);
            Assert.That(later.IsInstalling, Is.True);
        }
    }

    [Test]
    public async Task A_failure_is_forgotten_once_another_program_has_installed_it()
    {
        FakeComponent component = Component(installing: (_, _) => throw new RuntimeComponentException("No luck."));
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);
        await installer.EnsureInstalledAsync(_timeout.Token);

        component.Put();

        Assert.That(installer.Start().IsInstalled, Is.True);
        Assert.That(installer.Status, Is.EqualTo(RuntimeComponentStatus.Idle));
    }

    [Test]
    public async Task What_the_user_canceled_is_not_started_again_without_them()
    {
        FakeComponent component = Component(installing: (_, token) => Task.Delay(Timeout.Infinite, token));
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        Task<RuntimeComponentResult> waiting = installer.EnsureInstalledAsync(_timeout.Token);
        await WaitUntilAsync(() => component.Installations > 0);
        installer.Cancel();
        RuntimeComponentResult canceled = await waiting;
        RuntimeComponentStatus status = installer.Status;
        RuntimeComponentResult needed = installer.Start();
        component.Installing = null;
        RuntimeComponentResult asked = await installer.InstallAsync(reinstall: false, _timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(canceled.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Declined));
            Assert.That(
                status,
                Is.EqualTo(RuntimeComponentStatus.Idle),
                "What the user stopped is not shown as a failure."
            );
            Assert.That(needed.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Declined));
            Assert.That(asked.IsInstalled, Is.True);
        }
    }

    [Test]
    public async Task What_the_user_uninstalled_stays_away_until_they_install_it()
    {
        FakeComponent component = new(Path.Combine(_home, "fake")) { When = RuntimeComponentAutoInstall.AtStartup };
        component.Put();
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        await installer.UninstallAsync(_timeout.Token);
        bool isGone = !component.IsInstalled;
        RuntimeComponentResult needed = installer.Start();
        bool isRecorded = manager.Records.IsRemoved(component.Id);
        await installer.InstallAsync(reinstall: false, _timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isGone, Is.True);
            Assert.That(needed.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Declined));
            Assert.That(isRecorded, Is.True);
            Assert.That(component.IsInstalled, Is.True);
            Assert.That(manager.Records.IsRemoved(component.Id), Is.False);
        }
    }

    [Test]
    public async Task What_could_not_be_uninstalled_is_used_as_before()
    {
        FakeComponent component = Component();
        component.Put();
        component.Uninstalling = () =>
            throw new RuntimeComponentException("In use.") { Kind = RuntimeComponentFailureKind.InUse };
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        var failure = await Assert.ThrowsAsync<RuntimeComponentException>(() =>
            installer.UninstallAsync(_timeout.Token)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Kind, Is.EqualTo(RuntimeComponentFailureKind.InUse));
            Assert.That(installer.Start().IsInstalled, Is.True);
            Assert.That(manager.Records.IsRemoved(component.Id), Is.False);
            Assert.That(installer.Status, Is.EqualTo(RuntimeComponentStatus.Idle));
        }
    }

    [Test]
    public async Task Who_needs_it_while_it_is_removed_is_told_that_the_user_does_not_want_it()
    {
        var release = new TaskCompletionSource();
        FakeComponent component = Component();
        component.Put();
        component.Uninstalling = () => release.Task;
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        Task uninstalling = installer.UninstallAsync(_timeout.Token);
        Task<RuntimeComponentResult> waiting = installer.EnsureInstalledAsync(_timeout.Token);
        release.SetResult();
        await uninstalling;

        Assert.That((await waiting).Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Declined));
        Assert.That(component.Installations, Is.Zero);
    }

    [Test]
    public async Task A_reinstallation_replaces_what_is_there()
    {
        bool? isReinstall = null;
        FakeComponent component = Component(
            installing: (context, _) =>
            {
                isReinstall = context.IsReinstall;
                return Task.CompletedTask;
            }
        );
        component.Put();
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        await installer.InstallAsync(reinstall: false, _timeout.Token);
        int afterInstall = component.Installations;
        await installer.InstallAsync(reinstall: true, _timeout.Token);

        Assert.That(afterInstall, Is.Zero, "What is there is used as it is.");
        Assert.That(component.Installations, Is.EqualTo(1));
        Assert.That(isReinstall, Is.True);
    }

    // The version that the update was to replace is still there, so it is not enough to look for one.
    [Test]
    public async Task An_update_that_failed_is_what_is_tried_again()
    {
        List<bool> reinstallations = [];
        FakeComponent component = Component(
            installing: (context, _) =>
            {
                reinstallations.Add(context.IsReinstall);
                return reinstallations.Count == 1
                    ? throw new RuntimeComponentException("No luck.")
                    : Task.CompletedTask;
            }
        );
        component.Put();
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        await installer.InstallAsync(reinstall: true, _timeout.Token);
        RuntimeComponentResult again = await installer.RetryAsync();
        await installer.RetryAsync();

        Assert.That(again.IsInstalled, Is.True);
        Assert.That(
            reinstallations,
            Is.EqualTo(new[] { true, true }),
            "Once it has worked there is nothing to try again."
        );
    }

    [Test]
    public async Task After_an_update_that_did_not_work_out_the_version_before_is_used([Values] bool isCanceled)
    {
        FakeComponent component = Component(
            installing: (_, token) =>
                isCanceled ? Task.Delay(Timeout.Infinite, token) : throw new RuntimeComponentException("No luck.")
        );
        component.Put();
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        Task<RuntimeComponentResult> updating = installer.InstallAsync(reinstall: true, _timeout.Token);
        if (isCanceled)
            installer.Cancel();
        RuntimeComponentResult update = await updating;
        // Not found at once, as by a program that has to be started.
        component.Looking = Task.Delay(20);
        RuntimeComponentResult need = await installer.EnsureInstalledAsync(_timeout.Token);

        Assert.That((update.IsInstalled, need.IsInstalled), Is.EqualTo((false, true)));
        Assert.That(component.Installations, Is.EqualTo(1));
    }

    // As for FFmpeg, which a program of its own has to be started to find.
    [Test]
    public async Task What_is_found_after_a_while_is_not_installed_and_said_to_who_was_told_to_wait()
    {
        var looking = new TaskCompletionSource();
        FakeComponent component = Component();
        component.Put();
        component.Looking = looking.Task;
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);
        List<RuntimeComponentState> states = [];
        installer.StatusChanged += status => states.Add(status.State);
        Task installed = WhenInstalled(installer);

        RuntimeComponentResult answer = installer.Start();
        looking.SetResult();
        await installed;

        Assert.That(answer.IsInstalling, Is.True);
        Assert.That(component.Installations, Is.Zero);
        Assert.That(
            states,
            Has.None.EqualTo(RuntimeComponentState.Installing),
            "Nothing was installed, so nothing is shown."
        );
    }

    [Test]
    public async Task What_is_left_to_the_user_is_not_installed_because_something_needs_it([Values] bool takesAWhile)
    {
        var component = new FakeComponent(Path.Combine(_home, "fake")) { When = RuntimeComponentAutoInstall.Never };
        if (takesAWhile)
            component.Looking = Task.Delay(20);
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        RuntimeComponentResult needed = await installer.EnsureInstalledAsync(_timeout.Token);

        Assert.That(
            (needed.Failure?.Kind, installer.Status),
            Is.EqualTo((RuntimeComponentFailureKind.Declined, RuntimeComponentStatus.Idle))
        );
        Assert.That(component.Installations, Is.Zero);
        Assert.That((await installer.InstallAsync(reinstall: false, _timeout.Token)).IsInstalled, Is.True);
        Assert.That(
            (await installer.EnsureInstalledAsync(_timeout.Token)).IsInstalled,
            Is.True,
            "What is there is used."
        );
    }

    [Test]
    public async Task What_is_not_offered_here_is_never_tried()
    {
        var obstacle = new RuntimeComponentFailure(RuntimeComponentFailureKind.Unsupported, "Not here.");
        FakeComponent component = new(Path.Combine(_home, "fake")) { Obstacle = obstacle };
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);

        Assert.That(installer.Start(), Is.EqualTo(new RuntimeComponentResult(false, Failure: obstacle)));
        Assert.That(
            await installer.InstallAsync(reinstall: true, _timeout.Token),
            Is.EqualTo(new RuntimeComponentResult(false, Failure: obstacle))
        );
        Assert.That(component.Installations, Is.Zero);
    }

    [Test]
    public async Task A_download_that_something_waited_for_is_explained_once()
    {
        byte[] content = new byte[3 * 1024 * 1024];
        FakeComponent component = Component(
            installing: (context, token) =>
                context.DownloadAsync(
                    new RuntimeComponentDownload("https://example.com/file"),
                    Path.Combine(_home, "file"),
                    token
                )
        );
        using RuntimeComponentManager manager = Manager(new FakeServer(_ => FakeServer.Ok(content)));
        RuntimeComponentInstaller installer = manager.Register(component);

        await installer.EnsureInstalledAsync(_timeout.Token);
        string? summary = installer.TakeSummary();

        Assert.That(summary, Does.Contain("Fake").And.Contain("3 MB"));
        Assert.That(installer.TakeSummary(), Is.Null);
    }

    [Test]
    public async Task A_failure_names_the_server_that_could_not_be_reached()
    {
        FakeComponent component = Component(
            installing: (context, token) => context.HttpClient.GetStringAsync("https://example.com/versions", token)
        );
        using RuntimeComponentManager manager = Manager(
            new FakeServer(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "No luck."))
        );

        RuntimeComponentResult result = await manager.Register(component).EnsureInstalledAsync(_timeout.Token);

        Assert.That(
            result.Failure,
            Is.EqualTo(
                new RuntimeComponentFailure(RuntimeComponentFailureKind.Offline, "No luck.") { Host = "example.com" }
            )
        );
    }

    [Test]
    public async Task A_failure_names_the_server_that_answered_with_an_error()
    {
        FakeComponent component = Component(
            installing: (context, token) => context.HttpClient.GetStringAsync("https://example.com/versions", token)
        );
        using RuntimeComponentManager manager = Manager(
            new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.BadGateway))
        );

        RuntimeComponentFailure? failure = (
            await manager.Register(component).EnsureInstalledAsync(_timeout.Token)
        ).Failure;

        Assert.That(
            (failure?.Kind, failure?.Host, failure?.StatusCode),
            Is.EqualTo((RuntimeComponentFailureKind.ServerError, "example.com", HttpStatusCode.BadGateway))
        );
    }

    private FakeComponent Component(Func<RuntimeComponentInstallContext, CancellationToken, Task>? installing = null) =>
        new(Path.Combine(_home, "fake")) { Installing = installing };

    private RuntimeComponentManager Manager(FakeServer? server = null) =>
        new(_home, () => server ?? new FakeServer(_ => throw new AssertionException("Nothing is to be downloaded.")));

    private Task WhenInstalled(RuntimeComponentInstaller installer)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        installer.Installed += () => source.TrySetResult();
        return source.Task.WaitAsync(_timeout.Token);
    }

    private async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
            await Task.Delay(5, _timeout.Token);
    }
}
