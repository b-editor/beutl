using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.UnitTests.Api;
using Beutl.UnitTests.TestInfrastructure;
using Moq;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class TitleBarBranchViewModelTests
{
    [Test]
    public async Task Web_action_follows_the_current_branch_and_disappears_for_custom_remotes()
    {
        var service = CreateServiceMock();
        var remote = HostedGitRepositoryServiceTests.Repository();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", remote.Url)]);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("work/story", 1, 0, [], false));
        using var vm = CreateViewModel(service.Object);
        await vm.Initialization;
        Uri? opened = null;
        vm.LaunchUriAsync = url =>
        {
            opened = url;
            return Task.FromResult(true);
        };

        Assert.That(vm.IsHostedGitRemote.Value, Is.True);
        await vm.OpenOnWebCommand.ExecuteAsync();
        Assert.That(opened?.PathAndQuery, Is.EqualTo($"/dashboard/repositories/{remote.Id}?ref=work%2Fstory"));

        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/other.git")]);
        await vm.PrepareFlyoutAsync();
        Assert.That(vm.IsHostedGitRemote.Value, Is.False);
        Assert.That(vm.OpenOnWebCommand.CanExecute(), Is.False);
    }

    [TestCase(nameof(RepositoryChangeKind.Metadata))]
    [TestCase(nameof(RepositoryChangeKind.All))]
    public async Task Open_flyout_refreshes_external_branch_changes_after_preparation(string changeKind)
    {
        var kind = Enum.Parse<RepositoryChangeKind>(changeKind);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.PrepareFlyoutAsync();
        var current = new WorkspaceStatus("main", 0, 0, [], false)
        {
            NotificationSequence = 1,
            ChangeKind = kind,
        };
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(current);
        service.Setup(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BranchInfo("main", true), new BranchInfo("external", false)]);
        service.Raise(x => x.StatusChanged += null, service.Object, current);
        await viewModel.Initialization;
        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "main", "external" }));

        current = current with { NotificationSequence = 2 };
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(current);
        service.Setup(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BranchInfo("main", true)]);
        service.Raise(x => x.StatusChanged += null, service.Object, current);
        await viewModel.Initialization;
        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "main" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Closed_flyout_and_worktree_events_do_not_reread_branches(bool closeFlyout)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.PrepareFlyoutAsync();
        if (closeFlyout) viewModel.CloseFlyout();
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("main", 0, 0, [], false)
            {
                NotificationSequence = 1,
                ChangeKind = closeFlyout ? RepositoryChangeKind.Metadata : RepositoryChangeKind.Worktree,
            });
        await viewModel.Initialization;
        service.Verify(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Test]
    public async Task Newer_read_wins_over_an_older_event_delivered_before_its_queued_apply()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var posted = new List<Action>();
        using var viewModel = CreateViewModel(service.Object, dispatch: posted.Add);
        await viewModel.Initialization;
        foreach (Action action in posted.ToArray()) action();
        posted.Clear();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("current", 0, 0, [], false) { NotificationSequence = 5 });
        await viewModel.RefreshAsync();
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("stale", 0, 0, [], false) { NotificationSequence = 4 });
        Assert.That(posted.Count, Is.EqualTo(2));
        posted[1]();
        posted[0]();
        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("current"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Flyout_retries_when_a_sequenced_event_supersedes_its_status_or_branches(bool blockBranches)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var statusRead = new TaskCompletionSource<WorkspaceStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var branchRead = new TaskCompletionSource<IReadOnlyList<BranchInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new WorkspaceStatus("new", 0, 0, [], false) { NotificationSequence = 6 };
        var old = new WorkspaceStatus("old", 0, 0, [], false) { NotificationSequence = 5 };
        service.SetupSequence(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .Returns(blockBranches ? Task.FromResult(old) : statusRead.Task)
            .ReturnsAsync(current);
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(blockBranches ? branchRead.Task : Task.FromResult<IReadOnlyList<BranchInfo>>([new("new", true)]))
            .ReturnsAsync([new BranchInfo("new", true)]);
        Task refresh = viewModel.PrepareFlyoutAsync();
        service.Raise(x => x.StatusChanged += null, service.Object, current);
        statusRead.TrySetResult(old);
        branchRead.TrySetResult([new BranchInfo("old", true)]);
        await refresh;
        await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "new" }));
    }

    // A branch made outside Beutl leaves the status as it was, so the statuses cannot tell which of
    // two overlapping refreshes holds the newer list.
    [TestCase(0L)]
    [TestCase(5L)]
    public async Task Older_branch_read_that_ends_last_does_not_replace_the_newer_list(long sequence)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false) { NotificationSequence = sequence });
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .ReturnsAsync(
            [
                new BranchInfo("feature", false),
                new BranchInfo("flyout-refresh", false),
                new BranchInfo("main", true),
            ]);

        Task refresh = viewModel.RefreshAsync();
        await viewModel.PrepareFlyoutAsync();
        older.SetResult([new BranchInfo("feature", false), new BranchInfo("main", true)]);
        await refresh;
        await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(viewModel.Branches.Select(x => x.Name),
            Is.EqualTo(new[] { "feature", "flyout-refresh", "main" }));
        service.Verify(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Test]
    public async Task Branch_lists_posted_out_of_order_keep_the_newer_read()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var posted = new List<Action>();
        using var viewModel = CreateViewModel(service.Object, dispatch: posted.Add);
        await viewModel.Initialization;
        foreach (Action action in posted.ToArray()) action();
        posted.Clear();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BranchInfo("main", true)])
            .ReturnsAsync([new BranchInfo("external", false), new BranchInfo("main", true)]);

        await viewModel.RefreshAsync();
        await viewModel.RefreshAsync();
        Assert.That(posted, Has.Count.EqualTo(2));
        posted[1]();
        posted[0]();

        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "external", "main" }));
    }

    [Test]
    public async Task Branch_reads_that_end_in_order_are_shown_also_after_a_superseded_one()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        IEnumerable<string> ShownBranches() => viewModel.Branches.Select(x => x.Name);
        var older = CreateBranchRead();
        var newer = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .Returns(newer.Task);

        Task olderRefresh = viewModel.RefreshAsync();
        Task newerRefresh = viewModel.RefreshAsync();
        older.SetResult([new BranchInfo("older", true)]);
        await olderRefresh;
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "older" }));
        newer.SetResult([new BranchInfo("newer", true)]);
        await newerRefresh;
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "newer" }));

        var superseded = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(superseded.Task)
            .ReturnsAsync([new BranchInfo("superseding", true)])
            .ReturnsAsync([new BranchInfo("third", true)]);

        Task supersededRefresh = viewModel.RefreshAsync();
        await viewModel.RefreshAsync();
        superseded.SetResult([new BranchInfo("superseded", true)]);
        await supersededRefresh;
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "superseding" }));
        await viewModel.RefreshAsync();
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "third" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Newer_branch_read_that_shows_nothing_lets_an_older_one_be_shown(bool cancel)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        var newer = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .Returns(newer.Task);
        using var cancellation = new CancellationTokenSource();

        Task olderRefresh = viewModel.RefreshAsync();
        Task newerRefresh = viewModel.RefreshAsync(cancellation.Token);
        if (cancel)
        {
            cancellation.Cancel();
            newer.SetCanceled(cancellation.Token);
            await newerRefresh;
        }
        else
        {
            newer.SetException(new GitOperationException(128, "fatal: unable to read the branches"));
            await Assert.ThrowsAsync<GitOperationException>(() => newerRefresh);
        }

        older.SetResult([new BranchInfo("external", false), new BranchInfo("main", true)]);
        await olderRefresh;

        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "external", "main" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Superseded_branch_read_does_not_change_the_hosted_remote(bool newerIsHosted)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var hosted = new RemoteInfo("origin", HostedGitRepositoryServiceTests.Repository().Url);
        var custom = new RemoteInfo("origin", "https://example.invalid/other.git");
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .ReturnsAsync([new BranchInfo("main", true)]);
        // The held refresh reads the remotes last.
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([newerIsHosted ? hosted : custom])
            .ReturnsAsync([newerIsHosted ? custom : hosted]);

        Task refresh = viewModel.RefreshAsync();
        await viewModel.PrepareFlyoutAsync();
        older.SetResult([new BranchInfo("main", true)]);
        await refresh;

        Assert.That(viewModel.IsHostedGitRemote.Value, Is.EqualTo(newerIsHosted));
    }

    [Test]
    public async Task Superseded_branch_read_with_a_newer_status_still_updates_the_summary()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        service.SetupSequence(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("feature", 2, 1, [], false) { NotificationSequence = 7 })
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false) { NotificationSequence = 5 });
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .ReturnsAsync([new BranchInfo("external", false), new BranchInfo("main", true)]);

        Task refresh = viewModel.RefreshAsync();
        await viewModel.PrepareFlyoutAsync();
        Assert.That(viewModel.CurrentBranchName.Value, Is.EqualTo("main"));
        older.SetResult([new BranchInfo("feature", true)]);
        await refresh;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CurrentBranchName.Value, Is.EqualTo("feature"));
            Assert.That(viewModel.AheadCount.Value, Is.EqualTo(2));
            Assert.That(viewModel.BehindCount.Value, Is.EqualTo(1));
            Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "external", "main" }));
        });
    }

    [Test]
    public async Task Visibility_tracks_project_repository_and_git_availability()
    {
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using var viewModel = CreateViewModel(null, out var serviceSource, coordinator: coordinator.Object);
        await viewModel.Initialization;
        Assert.That(viewModel.IsVisible.Value, Is.False, "No project is open.");

        Mock<IProjectVersionControlService> untracked = CreateServiceMock();
        untracked.SetupGet(service => service.Repository)
            .Returns((RepositoryInfo?)null);
        serviceSource.Value = untracked.Object;
        await viewModel.Initialization;
        Assert.That(
            viewModel.IsVisible.Value,
            Is.False,
            "An untracked project must not show the widget.");

        Mock<IProjectVersionControlService> unavailable = CreateServiceMock();
        unavailable.Setup(service => service.GetAvailabilityAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitAvailability.NotInstalled);
        serviceSource.Value = unavailable.Object;
        await viewModel.Initialization;
        Assert.That(
            viewModel.IsVisible.Value,
            Is.False,
            "A tracked project without an available Git installation must not show the widget.");

        Mock<IProjectVersionControlService> tracked = CreateServiceMock();
        serviceSource.Value = tracked.Object;
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.True);
            Assert.That(viewModel.DisplayText.Value, Is.EqualTo("main"));
            Assert.That(viewModel.Branches, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Same_service_becomes_visible_when_its_repository_is_initialized()
    {
        RepositoryInfo? repository = null;
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(item => item.Repository)
            .Returns(() => repository);
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        Assert.That(viewModel.IsVisible.Value, Is.False);

        string root = Path.Combine(
            Path.GetTempPath(),
            "beutl-title-bar-branch-initialized");
        repository = new RepositoryInfo(root, root);
        service.Setup(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 1, 2, [], false));
        service.Raise(
            item => item.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 1, 2, [], false));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.True);
            Assert.That(viewModel.DisplayText.Value, Is.EqualTo("main ↑1 ↓2"));
            Assert.That(viewModel.CurrentBranchName.Value, Is.EqualTo("main"));
            Assert.That(viewModel.AheadCount.Value, Is.EqualTo(1));
            Assert.That(viewModel.BehindCount.Value, Is.EqualTo(2));
            Assert.That(viewModel.HasAhead.Value, Is.True);
            Assert.That(viewModel.HasBehind.Value, Is.True);
        });
    }

    [Test]
    public async Task Same_service_tracks_coordinator_git_availability_changes()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var gitAvailabilitySource = CreateGitAvailabilitySource(false);
        using var viewModel = new TitleBarBranchViewModel(new Beutl.Services.NotificationService(),
            serviceSource,
            gitAvailabilitySource,
            Mock.Of<IProjectVersionControlCoordinator>(),
            action => action());
        await viewModel.Initialization;
        Assert.That(viewModel.IsVisible.Value, Is.False);

        gitAvailabilitySource.Value = true;
        Assert.That(viewModel.IsVisible.Value, Is.True);

        gitAvailabilitySource.Value = false;
        Assert.That(viewModel.IsVisible.Value, Is.False);
    }

    [Test]
    public async Task Refresh_clears_stale_state_when_coordinator_reports_git_unavailable()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var gitAvailabilitySource = CreateGitAvailabilitySource(false);
        using var viewModel = new TitleBarBranchViewModel(new Beutl.Services.NotificationService(),
            serviceSource,
            gitAvailabilitySource,
            Mock.Of<IProjectVersionControlCoordinator>(),
            action => action());
        await viewModel.Initialization;
        viewModel.IsVisible.Value = true;
        viewModel.DisplayText.Value = "stale";
        viewModel.CurrentBranchName.Value = "stale";

        await viewModel.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.False);
            Assert.That(viewModel.DisplayText.Value, Is.Empty);
            Assert.That(viewModel.CurrentBranchName.Value, Is.Empty);
            Assert.That(viewModel.Branches, Is.Empty);
        });
    }

    [Test]
    public async Task Service_publication_is_marshaled_before_rebinding_ui_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Action? pendingUiAction = null;
        using var viewModel = CreateViewModel(
            null,
            out var serviceSource,
            dispatch: action => pendingUiAction = action);
        await viewModel.Initialization;

        await Task.Run(() => serviceSource.Value = service.Object);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.False);
            Assert.That((object?)pendingUiAction, Is.Not.Null);
        });

        Action rebindAction = pendingUiAction!;
        pendingUiAction = null;
        rebindAction();
        await viewModel.Initialization;
        Assert.That((object?)pendingUiAction, Is.Not.Null);
        pendingUiAction!();

        Assert.That(viewModel.IsVisible.Value, Is.True);
    }

    [Test]
    public async Task Publication_between_initial_read_and_subscription_is_not_lost()
    {
        Mock<IProjectVersionControlService> serviceA = CreateServiceMock();
        Mock<IProjectVersionControlService> serviceB = CreateServiceMock();
        serviceB.Setup(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("project-b", 0, 0, [], false));
        var serviceSource =
            new Mock<IReadOnlyReactiveProperty<IProjectVersionControlService?>>();
        serviceSource.SetupGet(item => item.Value)
            .Returns(serviceA.Object);
        serviceSource.Setup(item => item.Subscribe(
                It.IsAny<IObserver<IProjectVersionControlService?>>()))
            .Callback<IObserver<IProjectVersionControlService?>>(
                observer => observer.OnNext(serviceB.Object))
            .Returns(Mock.Of<IDisposable>());

        using var viewModel = new TitleBarBranchViewModel(new Beutl.Services.NotificationService(),
            serviceSource.Object,
            CreateGitAvailabilitySource(),
            Mock.Of<IProjectVersionControlCoordinator>(),
            action => action());
        await viewModel.Initialization;

        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("project-b"));
        serviceA.VerifyRemove(
            item => item.StatusChanged -= It.IsAny<EventHandler<WorkspaceStatus>>(),
            Times.Once);
    }

    [Test]
    public async Task Sequenced_notifications_reuse_status_and_reject_events_older_than_a_read()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("current", 0, 0, [], false) { NotificationSequence = 5 });
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("stale", 0, 0, [], false) { NotificationSequence = 4 });
        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("current"));
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("latest", 1, 0, [], false) { NotificationSequence = 6 });
        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("latest ↑1"));
        service.Verify(x => x.GetStatusAsync(It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Status_burst_coalesces_reads_and_defers_branch_list_until_flyout_opens()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkspaceStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SetupSequence(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .Returns(() => { started.TrySetResult(); return release.Task; })
            .ReturnsAsync(new WorkspaceStatus("latest", 2, 0, [], false));
        service.Raise(x => x.StatusChanged += null, service.Object, new WorkspaceStatus("main", 0, 0, [], false));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 20; i++)
        {
            service.Raise(x => x.StatusChanged += null, service.Object, new WorkspaceStatus("latest", 2, 0, [], false));
        }

        release.SetResult(new WorkspaceStatus("stale", 0, 0, [], false));
        await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("latest ↑2"));
        service.Verify(x => x.GetStatusAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
        service.Verify(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()), Times.Once);

        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("latest", 2, 0, [], false));
        await viewModel.PrepareFlyoutAsync();
        service.Verify(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Test]
    public async Task Refresh_replaces_the_branch_list_with_current_repository_data()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupSequence(item => item.GetBranchesAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new BranchInfo("main", true),
                new BranchInfo("old", false),
            ])
            .ReturnsAsync(
            [
                new BranchInfo("main", true),
                new BranchInfo("feature", false),
            ]);
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        await viewModel.RefreshAsync();

        Assert.That(
            viewModel.Branches.Select(branch => branch.Name),
            Is.EqualTo(["main", "feature"]));
        service.Verify(
            item => item.GetBranchesAsync(It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Test]
    public async Task Branch_items_mark_branches_that_only_origin_has()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(item => item.GetBranchesAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new BranchInfo("main", true),
                new BranchInfo("feature", false, IsRemote: true),
            ]);
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.Branches.Select(branch => branch.IsRemote),
                Is.EqualTo(new[] { false, true }));
            Assert.That(viewModel.Branches.Last().CanSwitch.Value, Is.True);
        });
    }

    [Test]
    public async Task Refresh_does_not_overwrite_a_newer_status_event()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var branchReadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBranchRead = new TaskCompletionSource<IReadOnlyList<BranchInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SetupSequence(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false))
            .ReturnsAsync(new WorkspaceStatus("stale", 1, 0, [], false));
        service.SetupSequence(item => item.GetBranchesAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BranchInfo("main", true)])
            .Returns(() =>
            {
                branchReadStarted.TrySetResult();
                return releaseBranchRead.Task;
            });
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        Task refresh = viewModel.RefreshAsync();
        await branchReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        service.Raise(
            item => item.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("fresh", 0, 2, [], false));
        releaseBranchRead.SetResult([new BranchInfo("stale", true)]);
        await refresh;

        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("fresh ↓2"));
    }

    [Test]
    public async Task Preparing_the_flyout_refreshes_branches()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        await viewModel.PrepareFlyoutAsync();

        Assert.That(viewModel.Branches, Has.Count.EqualTo(2));
        service.Verify(
            item => item.GetBranchesAsync(It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Test]
    public async Task Replacing_the_service_detaches_status_from_the_previous_project()
    {
        Mock<IProjectVersionControlService> serviceA = CreateServiceMock();
        Mock<IProjectVersionControlService> serviceB = CreateServiceMock();
        // Sequenced rather than fixed: a raised status is followed by a read, and a service that
        // answered differently there would not be modelling one repository.
        serviceB.SetupSequence(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("project-b", 0, 0, [], false))
            .ReturnsAsync(new WorkspaceStatus("project-b", 2, 1, [], false));
        using var viewModel = CreateViewModel(serviceA.Object, out var serviceSource);
        await viewModel.Initialization;

        serviceSource.Value = serviceB.Object;
        await viewModel.Initialization;
        serviceA.Raise(
            item => item.StatusChanged += null,
            serviceA.Object,
            new WorkspaceStatus("stale-project-a", 9, 9, [], false));

        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("project-b"));

        serviceB.Raise(
            item => item.StatusChanged += null,
            serviceB.Object,
            new WorkspaceStatus("project-b", 2, 1, [], false));

        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("project-b ↑2 ↓1"));
        serviceA.VerifyRemove(
            item => item.StatusChanged -= It.IsAny<EventHandler<WorkspaceStatus>>(),
            Times.Once);
    }

    [Test]
    public async Task Switching_a_branch_routes_through_the_coordinator_and_refreshes_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupSequence(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false))
            .ReturnsAsync(new WorkspaceStatus("feature", 1, 0, [], false));
        service.SetupSequence(item => item.GetBranchesAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new BranchInfo("main", true),
                new BranchInfo("feature", false),
            ])
            .ReturnsAsync(
            [
                new BranchInfo("main", false),
                new BranchInfo("feature", true),
            ]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(item => item.SwitchBranchAsync(
                "feature",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var viewModel = CreateViewModel(service.Object, coordinator: coordinator.Object);
        await viewModel.Initialization;

        await viewModel.SwitchBranchAsync("feature");

        coordinator.Verify(
            item => item.SwitchBranchAsync(
                "feature",
                It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsBusy.Value, Is.False);
            Assert.That(viewModel.DisplayText.Value, Is.EqualTo("feature ↑1"));
            Assert.That(
                viewModel.Branches.Single(branch => branch.Name == "feature")
                    .IsCurrent,
                Is.True);
        });
    }

    [Test]
    public async Task Disposal_cancels_an_in_flight_branch_cycle()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var started = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(item => item.SwitchBranchAsync(
                "feature",
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken cancellationToken) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return false;
            });
        var viewModel = CreateViewModel(service.Object, coordinator: coordinator.Object);
        await viewModel.Initialization;

        Task operation = viewModel.SwitchBranchAsync("feature");
        await started.Task;
        viewModel.Dispose();
        await operation;

        coordinator.Verify(
            item => item.SwitchBranchAsync(
                "feature",
                It.Is<CancellationToken>(token => token.IsCancellationRequested)),
            Times.Once);
    }

    [Test]
    public async Task Disposal_ignores_queued_service_publication_and_refresh()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Action? pendingUiAction = null;
        var viewModel = CreateViewModel(
            null,
            out var serviceSource,
            dispatch: action => pendingUiAction = action);
        await viewModel.Initialization;

        serviceSource.Value = service.Object;
        Assert.That((object?)pendingUiAction, Is.Not.Null);

        viewModel.Dispose();
        pendingUiAction!();

        await Assert.DoesNotThrowAsync(async () => await viewModel.RefreshAsync());
        await Assert.DoesNotThrowAsync(async () => await viewModel.PrepareFlyoutAsync());
        Assert.That(viewModel.IsVisible.Value, Is.False);
    }

    [Test]
    public async Task Creating_a_branch_uses_the_existing_coordinator_flow()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(item => item.CreateBranchAsync(
                "experiment",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var viewModel = CreateViewModel(service.Object, coordinator: coordinator.Object);
        viewModel.RequestNewBranchNameAsync = () => Task.FromResult<string?>(" experiment ");
        await viewModel.Initialization;

        await viewModel.CreateBranchAsync();

        coordinator.Verify(
            item => item.CreateBranchAsync(
                "experiment",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    [NonParallelizable]
    public async Task Create_branch_command_reports_coordinator_failures_and_clears_busy()
    {
        using var notifications = new NotificationCapture();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var failure = new GitOperationException(
            128,
            "fatal: a branch named 'experiment' already exists");
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(item => item.CreateBranchAsync(
                "experiment",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        using var viewModel = CreateViewModel(service.Object, coordinator: coordinator.Object, notifications: notifications);
        viewModel.RequestNewBranchNameAsync = () => Task.FromResult<string?>("experiment");
        await viewModel.Initialization;

        await Assert.DoesNotThrowAsync(() => viewModel.CreateBranchCommand.ExecuteAsync());

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, failure.Message),
                Is.True);
            Assert.That(viewModel.IsBusy.Value, Is.False);
            Assert.That(viewModel.CreateBranchCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Disposal_during_branch_name_prompt_prevents_creation()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var branchName = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var viewModel = CreateViewModel(service.Object, coordinator: coordinator.Object);
        viewModel.RequestNewBranchNameAsync = () => branchName.Task;
        await viewModel.Initialization;

        Task operation = viewModel.CreateBranchAsync();
        viewModel.Dispose();
        branchName.SetResult("late-branch");
        await operation;

        coordinator.Verify(
            item => item.CreateBranchAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Rebind_during_branch_name_prompt_prevents_creation()
    {
        Mock<IProjectVersionControlService> originatingService = CreateServiceMock();
        Mock<IProjectVersionControlService> replacementService = CreateServiceMock();
        var branchName = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var promptStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using var viewModel = CreateViewModel(
            originatingService.Object,
            out var serviceSource,
            coordinator: coordinator.Object);
        viewModel.RequestNewBranchNameAsync = () =>
        {
            promptStarted.TrySetResult();
            return branchName.Task;
        };
        await viewModel.Initialization;

        Task operation = viewModel.CreateBranchAsync();
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        serviceSource.Value = replacementService.Object;
        await viewModel.Initialization;
        branchName.SetResult("late-branch");
        await operation;

        coordinator.Verify(
            item => item.CreateBranchAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestCase("main", 0, 0, "main")]
    [TestCase("main", 2, 0, "main ↑2")]
    [TestCase("main", 0, 1, "main ↓1")]
    [TestCase("main", 2, 1, "main ↑2 ↓1")]
    public void Ahead_and_behind_counts_use_compact_arrow_format(
        string branchName,
        int ahead,
        int behind,
        string expected)
    {
        Assert.That(
            TitleBarBranchViewModel.FormatDisplayText(
                branchName,
                ahead,
                behind),
            Is.EqualTo(expected));
    }

    [Test]
    public async Task Status_event_that_predates_a_branch_change_does_not_win()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(item => item.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("feature", 0, 0, [], false));
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using var viewModel = CreateViewModel(service.Object, coordinator: coordinator.Object);
        await viewModel.Initialization;
        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("feature"));

        // A status raised before the branch changed still names the old branch. Nothing orders it
        // against the read that already saw "feature", so applying it verbatim and stopping there
        // would leave the widget on a branch the repository has left.
        service.Raise(
            item => item.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 0, 0, [], false));

        await WaitUntilAsync(() => viewModel.DisplayText.Value == "feature");
        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("feature"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && timeout.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10);
        }
    }

    private static Mock<IProjectVersionControlService> CreateServiceMock()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "beutl-title-bar-branch-tests");
        var service = new Mock<IProjectVersionControlService>();
        service.SetupGet(item => item.Repository)
            .Returns(new RepositoryInfo(root, root));
        service.Setup(item => item.GetAvailabilityAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitAvailability(
                GitAvailabilityState.Installed,
                "git",
                new Version(2, 50, 0),
                LfsInstalled: false));
        service.Setup(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(item => item.GetBranchesAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new BranchInfo("main", true),
                new BranchInfo("feature", false),
            ]);
        return service;
    }

    // A branch read that a test holds back and ends by hand.
    private static TaskCompletionSource<IReadOnlyList<BranchInfo>> CreateBranchRead()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ReactivePropertySlim<bool> CreateGitAvailabilitySource(
        bool value = true)
    {
        return new ReactivePropertySlim<bool>(value);
    }

    private static TitleBarBranchViewModel CreateViewModel(
        IProjectVersionControlService? service,
        IProjectVersionControlCoordinator? coordinator = null,
        Action<Action>? dispatch = null, Beutl.Services.INotificationService? notifications = null)
        => CreateViewModel(service, out _, coordinator, dispatch, notifications);

    private static TitleBarBranchViewModel CreateViewModel(
        IProjectVersionControlService? service,
        out ReactivePropertySlim<IProjectVersionControlService?> serviceSource,
        IProjectVersionControlCoordinator? coordinator = null,
        Action<Action>? dispatch = null, Beutl.Services.INotificationService? notifications = null)
    {
        serviceSource = new ReactivePropertySlim<IProjectVersionControlService?>(service);
        return new TitleBarBranchViewModel(notifications ?? new Beutl.Services.NotificationService(),
            serviceSource,
            CreateGitAvailabilitySource(),
            coordinator ?? Mock.Of<IProjectVersionControlCoordinator>(),
            dispatch ?? (static action => action()));
    }
}
