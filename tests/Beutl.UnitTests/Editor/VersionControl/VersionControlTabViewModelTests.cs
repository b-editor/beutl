using System.Globalization;
using Beutl.Api;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.UnitTests.Api;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class VersionControlTabViewModelTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Metadata_change_reloads_a_completed_preview_and_preserves_selection(bool diff)
    {
        var (service, commit, file) = CreatePreviewService();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.OpenCommitDetailAsync(viewModel.Commits[0]);
        if (diff) await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        var selectedCommit = viewModel.SelectedCommit.Value;
        var selectedFile = viewModel.SelectedFile.Value;
        var files = new TaskCompletionSource<IReadOnlyList<FileChange>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentFile = file with { Status = FileChangeStatus.Added };
        if (diff)
            service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).Returns(text.Task);
        else
            service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).Returns(files.Task);

        RaisePreviewMetadata(service, commit, 1);
        try
        {
            Assert.That(diff ? viewModel.DiffLines.Count : viewModel.ChangedFiles.Count, Is.Zero,
                "Invalidated content must disappear while the replacement is loading.");
        }
        finally
        {
            files.TrySetResult([currentFile]);
            text.TrySetResult("Binary files a/project.bep and b/project.bep differ");
        }
        await viewModel.Initialization;
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selectedCommit));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            if (diff)
            {
                Assert.That(viewModel.SelectedFile.Value, Is.SameAs(selectedFile));
                Assert.That(viewModel.DiffLines.Single().Text, Does.StartWith("Binary files"));
            }
            else
            {
                Assert.That(viewModel.ChangedFiles.Single().Change, Is.EqualTo(currentFile));
            }
        });
    }

    [Test]
    public async Task Metadata_burst_shares_a_displayed_preview_reload_and_publishes_the_latest_result()
    {
        var (service, commit, file) = CreatePreviewService();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        var obsolete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SetupSequence(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()))
            .Returns(obsolete.Task).ReturnsAsync("+latest");
        RaisePreviewMetadata(service, commit, 1);
        Task firstRefresh = viewModel.Initialization;
        RaisePreviewMetadata(service, commit, 2);
        RaisePreviewMetadata(service, commit, 3);
        try
        {
            service.Verify(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()), Times.Exactly(2));
            Assert.That(viewModel.Initialization.IsCompleted, Is.False);
        }
        finally
        {
            obsolete.TrySetResult("+obsolete");
        }
        await viewModel.Initialization;
        await firstRefresh;
        Assert.That(viewModel.DiffLines.Single().Text, Is.EqualTo("+latest"));
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        service.Verify(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Test]
    public async Task A_new_selection_refresh_does_not_wait_for_an_obsolete_automatic_reload()
    {
        var (service, commit, file) = CreatePreviewService();
        var other = new FileChange("other.bep", FileChangeStatus.Modified);
        service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).ReturnsAsync([file, other]);
        service.SetupSequence(x => x.GetDiffAsync(commit.Sha, other.Path, It.IsAny<CancellationToken>()))
            .ReturnsAsync("+other-before").ReturnsAsync("+other-after");
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        var obsolete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).Returns(obsolete.Task);
        RaisePreviewMetadata(service, commit, 1);
        Task firstRefresh = viewModel.Initialization;
        try
        {
            await viewModel.SelectFileAsync(viewModel.ChangedFiles[1]);
            RaisePreviewMetadata(service, commit, 2);
            await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(viewModel.DiffLines.Single().Text, Is.EqualTo("+other-after"));
        }
        finally
        {
            obsolete.TrySetResult("+obsolete");
        }
        await firstRefresh;
        Assert.That(viewModel.DiffLines.Single().Text, Is.EqualTo("+other-after"));
        Assert.That(viewModel.SelectedFile.Value?.Change.Path, Is.EqualTo(other.Path));
    }

    [Test]
    public async Task Service_rebind_does_not_reuse_an_old_automatic_preview_reload()
    {
        var (oldService, commit, file) = CreatePreviewService();
        var (service, _, _) = CreatePreviewService();
        using var source = CreateServiceSource(oldService.Object);
        using var viewModel = new VersionControlTabViewModel(Mock.Of<ToolTabExtension>(), Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            source, null, action => action());
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        var obsolete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        oldService.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).Returns(obsolete.Task);
        RaisePreviewMetadata(oldService, commit, 1);
        Task oldRefresh = viewModel.Initialization;
        try
        {
            source.Value = service.Object;
            await viewModel.Initialization;
            await viewModel.SelectCommitAsync(viewModel.Commits[0]);
            await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
            service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).ReturnsAsync("+new-service");
            RaisePreviewMetadata(service, commit, 1);
            await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            obsolete.TrySetResult("+old-service");
        }
        await oldRefresh;
        Assert.That(viewModel.DiffLines.Single().Text, Is.EqualTo("+new-service"));
    }

    [Test]
    public async Task Removing_the_selected_commit_does_not_wait_for_its_old_automatic_reload()
    {
        var (service, commit, file) = CreatePreviewService();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        var obsolete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).Returns(obsolete.Task);
        RaisePreviewMetadata(service, commit, 1);
        Task oldRefresh = viewModel.Initialization;
        try
        {
            CommitInfo replacement = CreateCommit(2, SnapshotKind.Save);
            service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([replacement]);
            RaisePreviewMetadata(service, replacement, 2);
            await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(viewModel.SelectedCommit.Value, Is.Null);
        }
        finally
        {
            obsolete.TrySetResult("+obsolete");
        }
        await oldRefresh;
        Assert.That(viewModel.DiffLines, Is.Empty);
    }

    [Test]
    public async Task A_failed_displayed_preview_reload_is_retried_on_the_next_metadata_change()
    {
        var (service, commit, file) = CreatePreviewService();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        service.SetupSequence(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("preview failed")).ReturnsAsync("+recovered");
        RaisePreviewMetadata(service, commit, 1);
        await Assert.ThrowsAsync<IOException>(async () => await viewModel.Initialization);
        Assert.That(viewModel.DiffLines, Is.Empty);
        RaisePreviewMetadata(service, commit, 2);
        await viewModel.Initialization;
        Assert.That(viewModel.DiffLines.Single().Text, Is.EqualTo("+recovered"));
    }

    [Test]
    public async Task Worktree_only_changes_do_not_reload_a_completed_preview()
    {
        var (service, commit, file) = CreatePreviewService();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("main", 0, 0, [], false)
            {
                HeadCommit = commit.Sha,
                NotificationSequence = 1,
                ChangeKind = RepositoryChangeKind.Worktree,
            });
        await viewModel.Initialization;
        service.Verify(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static (Mock<IProjectVersionControlService> Service, CommitInfo Commit, FileChange File) CreatePreviewService()
    {
        var service = CreateServiceMock();
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        var file = new FileChange("project.bep", FileChangeStatus.Modified);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false) { HeadCommit = commit.Sha });
        service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).ReturnsAsync([file]);
        service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).ReturnsAsync("+before");
        return (service, commit, file);
    }

    private static void RaisePreviewMetadata(Mock<IProjectVersionControlService> service, CommitInfo commit, long sequence)
    {
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("main", 0, 0, [], false)
            {
                HeadCommit = commit.Sha,
                NotificationSequence = sequence,
                ChangeKind = RepositoryChangeKind.Metadata,
            });
    }

    [Test]
    public async Task Initialization_keeps_a_newer_read_when_an_older_notification_arrives_before_it_is_applied()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            var current = new WorkspaceStatus("current", 0, 0, [], false) { NotificationSequence = 5 };
            service.Raise(x => x.StatusChanged += null, service.Object,
                new WorkspaceStatus("stale", 0, 0, [], true) { NotificationSequence = 4 });
            return Task.FromResult(current);
        });
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        Assert.That(viewModel.IsConflicted.Value, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Invalidated_preview_reloads_the_current_selection_without_publishing_stale_data(bool diff)
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        var file = new FileChange("project.bep", FileChangeStatus.Modified);
        var currentFile = new FileChange("current.bep", FileChangeStatus.Added);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).ReturnsAsync([file]);
        var files = new TaskCompletionSource<IReadOnlyList<FileChange>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        if (diff)
        {
            await viewModel.SelectCommitAsync(viewModel.Commits[0]);
            service.SetupSequence(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()))
                .Returns(text.Task).ReturnsAsync("+current\n");
        }
        else
        {
            service.SetupSequence(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>()))
                .Returns(files.Task).ReturnsAsync([currentFile]);
        }
        Task load = diff ? viewModel.SelectFileAsync(viewModel.ChangedFiles[0])
            : viewModel.SelectCommitAsync(viewModel.Commits[0]);
        service.Raise(x => x.StatusChanged += null, service.Object, new WorkspaceStatus("main", 0, 0, [], false));
        await viewModel.Initialization;
        files.TrySetResult([file]);
        text.TrySetResult("+stale\n");
        await load;
        Assert.That(viewModel.SelectedCommit.Value?.Commit.Sha, Is.EqualTo(commit.Sha));
        if (diff)
        {
            Assert.That(viewModel.DiffLines.Select(line => line.Text), Does.Contain("+current").And.Not.Contain("+stale"));
            await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
            service.Verify(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        else
        {
            Assert.That(viewModel.ChangedFiles.Select(item => item.Change.Path), Is.EqualTo(new[] { currentFile.Path }));
            await viewModel.SelectCommitAsync(viewModel.Commits[0]);
            service.Verify(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Invalidated_preview_does_not_restart_after_selection_cancellation(bool diff, bool dispose)
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        var file = new FileChange("project.bep", FileChangeStatus.Modified);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).ReturnsAsync([file]);
        var files = new TaskCompletionSource<IReadOnlyList<FileChange>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        if (diff)
        {
            await viewModel.SelectCommitAsync(viewModel.Commits[0]);
            service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).Returns(text.Task);
        }
        else
        {
            service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).Returns(files.Task);
        }
        Task load = diff ? viewModel.SelectFileAsync(viewModel.ChangedFiles[0])
            : viewModel.SelectCommitAsync(viewModel.Commits[0]);
        service.Raise(x => x.StatusChanged += null, service.Object, new WorkspaceStatus("main", 0, 0, [], false));
        await viewModel.Initialization;
        if (dispose) viewModel.Dispose();
        else await viewModel.SelectCommitAsync(null);
        files.SetResult([file]);
        text.SetResult("+stale\n");
        await load;
        Assert.That(viewModel.DiffLines, Is.Empty);
        if (diff)
        {
            service.Verify(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            Assert.That(viewModel.ChangedFiles, Is.Empty);
            service.Verify(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task Not_installed_collapses_to_platform_install_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitAvailability.NotInstalled);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Header.Value, Is.EqualTo(Strings.VersionControl));
            Assert.That(viewModel.IsGitAvailable.Value, Is.False);
            Assert.That(viewModel.IsUnavailable.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.IsTracked.Value, Is.False);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value, Does.Contain(Strings.VersionControl_GitNotInstalled));
            Assert.That(viewModel.StatusMessage.Value, Does.Contain(GetPlatformInstallGuidance()));
        });
        service.Verify(
            x => x.GetStatusAsync(It.IsAny<CancellationToken>()),
            Times.Never);
        service.Verify(
            x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Version_too_old_collapses_to_versioned_platform_install_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitAvailability(
                GitAvailabilityState.VersionTooOld,
                "/usr/bin/git",
                new Version(2, 22, 1),
                LfsInstalled: false));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsGitAvailable.Value, Is.False);
            Assert.That(viewModel.IsUnavailable.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value, Does.Contain("2.22.1"));
            Assert.That(viewModel.StatusMessage.Value, Does.Contain(GetPlatformInstallGuidance()));
        });
    }

    [Test]
    public async Task Installed_git_with_an_untracked_project_shows_only_the_repository_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns((RepositoryInfo?)null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsGitAvailable.Value, Is.True);
            Assert.That(viewModel.IsUnavailable.Value, Is.False);
            Assert.That(viewModel.IsTracked.Value, Is.False);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.True);
            Assert.That(viewModel.IsHistoryEmpty.Value, Is.True);
            Assert.That(viewModel.HasSelectedCommit.Value, Is.False);
            Assert.That(viewModel.HasSelectedFile.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value, Is.EqualTo(Strings.VersionControl_NoRepository));
        });
    }

    [Test]
    public async Task Publishing_a_ready_service_after_construction_rebuilds_the_tracked_state()
    {
        CommitInfo commit = CreateCommit(101, SnapshotKind.Save);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(null);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            versionControlCoordinator: null,
            action => action());
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.False);
            Assert.That(viewModel.Commits, Is.Empty);
            Assert.That(viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_NoRepository));
        });

        serviceSource.Value = service.Object;
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.IsGitAvailable.Value, Is.True);
            Assert.That(viewModel.Commits.Select(item => item.Commit),
                Is.EqualTo([commit]));
        });
    }

    [Test]
    public async Task Replacing_the_service_rebuilds_state_and_resubscribes_status_events()
    {
        CommitInfo commitA = CreateCommit(102, SnapshotKind.Save);
        CommitInfo commitB = CreateCommit(103, SnapshotKind.Manual);
        Mock<IProjectVersionControlService> serviceA = CreateServiceMock();
        serviceA.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("project-a", 0, 0, [], false));
        serviceA.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commitA]);
        Mock<IProjectVersionControlService> serviceB = CreateServiceMock();
        serviceB.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("project-b", 0, 0, [], false));
        serviceB.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commitB]);
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(serviceA.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            versionControlCoordinator: null,
            action => action());
        await viewModel.Initialization;

        serviceSource.Value = serviceB.Object;
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits.Select(item => item.Commit),
                Is.EqualTo([commitB]));
            Assert.That(
                viewModel.DirtySummary.Value,
                Is.EqualTo(Strings.VersionControl_WorktreeClean));
        });
        serviceA.VerifyRemove(
            x => x.StatusChanged -= It.IsAny<EventHandler<WorkspaceStatus>>(),
            Times.Once);
        serviceB.VerifyAdd(
            x => x.StatusChanged += It.IsAny<EventHandler<WorkspaceStatus>>(),
            Times.Once);

        serviceA.Raise(
            x => x.StatusChanged += null,
            serviceA.Object,
            new WorkspaceStatus(
                "stale-project-a",
                0,
                0,
                [new FileChange("stale.bep", FileChangeStatus.Modified)],
                false));
        Assert.That(
            viewModel.DirtySummary.Value,
            Is.EqualTo(Strings.VersionControl_WorktreeClean));

        serviceB.Raise(
            x => x.StatusChanged += null,
            serviceB.Object,
            new WorkspaceStatus(
                "project-b-updated",
                0,
                0,
                [
                    new FileChange("one.bep", FileChangeStatus.Modified),
                    new FileChange("two.bep", FileChangeStatus.Modified),
                ],
                false));
        Assert.That(viewModel.DirtySummary.Value, Does.Contain("2"));
    }

    [Test]
    public async Task Enable_action_runs_injected_shell_flow_and_updates_the_tracked_state()
    {
        RepositoryInfo? repository = null;
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => repository);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        int requestCount = 0;
        viewModel.RequestEnableVersionControlAsync = () =>
        {
            requestCount++;
            repository = new RepositoryInfo(
                Path.Combine(Path.GetTempPath(), "beutl-version-control-tab"),
                Path.Combine(Path.GetTempPath(), "beutl-version-control-tab"));
            return Task.CompletedTask;
        };
        await viewModel.Initialization;

        await viewModel.EnableVersionControlAsync();

        Assert.Multiple(() =>
        {
            Assert.That(requestCount, Is.EqualTo(1));
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
        });
    }

    [Test]
    public async Task Enable_action_reports_progress_until_the_shell_flow_returns()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool runningWhileRequested = false;
        string? labelWhileRequested = null;
        viewModel.RequestEnableVersionControlAsync = () =>
        {
            runningWhileRequested = viewModel.IsEnablingVersionControl.Value;
            labelWhileRequested = viewModel.EnableActionLabel.Value;
            return gate.Task;
        };
        await viewModel.Initialization;

        Task enabling = viewModel.EnableVersionControlAsync();

        Assert.Multiple(() =>
        {
            Assert.That(runningWhileRequested, Is.True);
            Assert.That(labelWhileRequested, Is.EqualTo(Strings.VersionControl_Enabling));
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.True);
            Assert.That(enabling.IsCompleted, Is.False);
        });

        gate.SetResult();
        await enabling;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.False);
            Assert.That(viewModel.EnableActionLabel.Value, Is.EqualTo(Strings.VersionControl_Enable));
        });
    }

    [Test]
    public async Task Enable_action_clears_the_progress_state_when_the_shell_flow_fails()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        viewModel.RequestEnableVersionControlAsync = () =>
            Task.FromException(new InvalidOperationException("simulated failure"));
        await viewModel.Initialization;

        await Assert.ThrowsAsync<InvalidOperationException>(() => viewModel.EnableVersionControlAsync());

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.False);
            Assert.That(viewModel.EnableActionLabel.Value, Is.EqualTo(Strings.VersionControl_Enable));
        });
    }

    [Test]
    [NonParallelizable]
    public async Task Enable_command_reports_a_failing_shell_flow_instead_of_faulting()
    {
        using var notifications = new NotificationCapture();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, notifications: notifications);
        var failure = new InvalidOperationException("The shell could not initialize the repository.");
        viewModel.RequestEnableVersionControlAsync = () => Task.FromException(failure);
        await viewModel.Initialization;

        await Assert.DoesNotThrowAsync(() => viewModel.EnableVersionControlCommand.ExecuteAsync());

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, failure.Message),
                Is.True);
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.False);
            Assert.That(viewModel.EnableVersionControlCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Download_command_opens_the_git_downloads_page_without_touching_the_unavailable_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitAvailability.NotInstalled);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        Uri? launchedUri = null;
        bool? unavailableDuringLaunch = null;
        bool? canExecuteDuringLaunch = null;
        viewModel.LaunchUriAsync = uri =>
        {
            launchedUri = uri;
            unavailableDuringLaunch = viewModel.IsUnavailable.Value;
            canExecuteDuringLaunch = viewModel.DownloadGitCommand.CanExecute();
            return Task.FromResult(true);
        };
        await viewModel.Initialization;
        Assert.That(viewModel.DownloadGitCommand.CanExecute(), Is.True);

        await viewModel.DownloadGitCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                launchedUri,
                Is.EqualTo(new Uri("https://git-scm.com/downloads")));
            Assert.That(unavailableDuringLaunch, Is.True);
            Assert.That(canExecuteDuringLaunch, Is.False);
            Assert.That(viewModel.IsUnavailable.Value, Is.True);
            Assert.That(viewModel.DownloadGitCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Conflicted_repository_collapses_to_external_resolution_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                "main",
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: true));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsConflicted.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(
                viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_ConflictGuidance));
            Assert.That(viewModel.Commits, Is.Empty);
            Assert.That(viewModel.HasMoreHistory.Value, Is.False);
        });
        service.Verify(
            x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Conflicted_repository_keeps_remote_commands_available()
    {
        // Pushing and configuring the remote leave the worktree and the index alone, so a conflict
        // only blocks the commands that would write them or the history.
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                "main",
                1,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: true));
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        Mock<IProjectVersionControlService> unpublished = CreateServiceMock();
        unpublished.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], HasConflicts: true));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        using VersionControlTabViewModel unpublishedViewModel = CreateViewModel(unpublished.Object);
        viewModel.CommitMessage.Value = "blocked";

        await viewModel.Initialization;
        await unpublishedViewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.True);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
            Assert.That(viewModel.PullCommand.CanExecute(), Is.False);
            Assert.That(viewModel.CommitCommand.CanExecute(), Is.False);
            Assert.That(unpublishedViewModel.PublishBranchCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Detached_head_blocks_mutations_with_its_own_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                null,
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: false,
                IsDetachedHead: true));
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        viewModel.CommitMessage.Value = "blocked";

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(
                viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_DetachedHeadGuidance));
            Assert.That(viewModel.CommitCommand.CanExecute(), Is.False);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.False);
            Assert.That(viewModel.PullCommand.CanExecute(), Is.False);
            // Configuring the remote needs no branch, so a detached HEAD leaves it available.
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Conflicted_repository_on_a_detached_head_keeps_push_and_publish_blocked()
    {
        // Only a conflict on a branch leaves pushing usable: pushing and publishing need the branch
        // that a detached HEAD does not have.
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                null,
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: true,
                IsDetachedHead: true));
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        Mock<IProjectVersionControlService> unpublished = CreateServiceMock();
        unpublished.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                null,
                0,
                0,
                [],
                HasConflicts: true,
                IsDetachedHead: true));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        using VersionControlTabViewModel unpublishedViewModel = CreateViewModel(unpublished.Object);

        await viewModel.Initialization;
        await unpublishedViewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.False);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
            Assert.That(unpublishedViewModel.PublishBranchCommand.CanExecute(), Is.False);
        });
    }

    [Test]
    public async Task History_is_loaded_incrementally_and_status_is_formatted()
    {
        CommitInfo[] commits = Enumerable.Range(0, 53)
            .Select(index => CreateCommit(index, SnapshotKind.Save))
            .ToArray();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 2, 1, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
            Assert.That(viewModel.IsHistoryEmpty.Value, Is.False);
            Assert.That(viewModel.Commits, Has.Count.EqualTo(50));
            Assert.That(viewModel.HasMoreHistory.Value, Is.True);
            Assert.That(viewModel.DirtySummary.Value, Is.Not.Empty);
        });

        await viewModel.LoadMoreAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits, Has.Count.EqualTo(53));
            Assert.That(viewModel.HasMoreHistory.Value, Is.False);
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(50, 50, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    [NonParallelizable]
    public async Task Load_more_command_reports_history_failures_and_reenables()
    {
        using var notifications = new NotificationCapture();
        CommitInfo[] firstPage = Enumerable.Range(0, VersionControlTabViewModel.HistoryPageSize)
            .Select(index => CreateCommit(index, SnapshotKind.Save))
            .ToArray();
        var failure = new GitOperationException(128, "fatal: bad object");
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                0,
                VersionControlTabViewModel.HistoryPageSize,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(firstPage);
        service.Setup(x => x.GetHistoryAsync(
                VersionControlTabViewModel.HistoryPageSize,
                VersionControlTabViewModel.HistoryPageSize,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, notifications: notifications);
        await viewModel.Initialization;

        await Assert.DoesNotThrowAsync(() => viewModel.LoadMoreCommand.ExecuteAsync());

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, failure.Message),
                Is.True);
            Assert.That(viewModel.Commits, Has.Count.EqualTo(firstPage.Length));
            Assert.That(viewModel.HasMoreHistory.Value, Is.True);
            Assert.That(viewModel.IsLoading.Value, Is.False);
            Assert.That(viewModel.LoadMoreCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Status_change_with_the_same_history_preserves_loaded_pages_and_selection()
    {
        CommitInfo[] commits = Enumerable.Range(0, 53)
            .Select(index => CreateCommit(index, SnapshotKind.Save))
            .ToArray();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        service.Setup(x => x.GetCommitFilesAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.LoadMoreAsync();
        VersionControlCommitViewModel[] loadedCommits = [.. viewModel.Commits];
        VersionControlCommitViewModel selectedCommit = loadedCommits[51];
        await viewModel.OpenCommitDetailAsync(selectedCommit);

        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus(
                "main",
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                false));
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits, Is.EqualTo(loadedCommits));
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selectedCommit));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.HasMoreHistory.Value, Is.False);
            Assert.That(viewModel.DirtySummary.Value, Does.Contain("1"));
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(50, 50, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Status_change_with_a_new_tip_refreshes_history_and_restores_selection()
    {
        CommitInfo firstCommit = CreateCommit(1, SnapshotKind.Save);
        CommitInfo selectedCommit = CreateCommit(2, SnapshotKind.Manual);
        CommitInfo newTip = CreateCommit(3, SnapshotKind.Save);
        CommitInfo[] commits = [firstCommit, selectedCommit];
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        service.Setup(x => x.GetCommitFilesAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        VersionControlCommitViewModel originalSelection = viewModel.Commits[1];
        await viewModel.OpenCommitDetailAsync(originalSelection);
        commits = [newTip, .. commits];

        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 0, 0, [], false));
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.Commits.Select(commit => commit.Commit),
                Is.EqualTo(commits));
            Assert.That(viewModel.SelectedCommit.Value, Is.Not.SameAs(originalSelection));
            Assert.That(
                viewModel.SelectedCommit.Value?.Commit.Sha,
                Is.EqualTo(selectedCommit.Sha));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Test]
    public async Task New_status_cancels_superseded_remote_and_history_queries()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        CancellationToken remoteToken = default;
        CancellationToken historyToken = default;
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                remoteToken = token;
                await Task.Delay(Timeout.Infinite, token);
                return [];
            });
        RaiseStatus();
        Task staleRemoteRefresh = viewModel.Initialization;
        Assert.That(staleRemoteRefresh.IsCompleted, Is.False);

        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        service.Setup(x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()))
            .Returns<int, int, CancellationToken>(async (_, _, token) =>
            {
                historyToken = token;
                await Task.Delay(Timeout.Infinite, token);
                return [];
            });
        RaiseStatus();
        Task staleHistoryRefresh = viewModel.Initialization;
        Assert.That(remoteToken.IsCancellationRequested, Is.True);
        await staleRemoteRefresh.WaitAsync(TimeSpan.FromSeconds(2));

        service.Setup(x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        RaiseStatus();
        Assert.That(historyToken.IsCancellationRequested, Is.True);
        await staleHistoryRefresh.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(2));

        void RaiseStatus() => service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 0, 0, [], false));
    }

    [Test]
    public async Task Latest_status_refresh_wins_when_an_older_remote_query_completes_late()
    {
        CommitInfo initialTip = CreateCommit(1, SnapshotKind.Save);
        CommitInfo latestTip = CreateCommit(2, SnapshotKind.Manual);
        CommitInfo[] commits = [initialTip];
        var initialRemote = new RemoteInfo(
            "origin",
            "https://example.invalid/initial.git");
        var staleRemote = new RemoteInfo(
            "origin",
            "https://example.invalid/stale.git");
        var latestRemote = new RemoteInfo(
            "origin",
            "https://example.invalid/latest.git");
        var staleRemoteStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var staleRemoteCompletion =
            new TaskCompletionSource<IReadOnlyList<RemoteInfo>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        int remoteRequest = 0;
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(_ =>
            {
                int request = Interlocked.Increment(ref remoteRequest);
                if (request == 1)
                {
                    return Task.FromResult<IReadOnlyList<RemoteInfo>>([initialRemote]);
                }

                if (request == 2)
                {
                    staleRemoteStarted.TrySetResult();
                    return staleRemoteCompletion.Task;
                }

                return Task.FromResult<IReadOnlyList<RemoteInfo>>([latestRemote]);
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("old-branch", 1, 0, [], false));
        Task staleRefresh = viewModel.Initialization;
        await staleRemoteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        commits = [latestTip, .. commits];
        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("new-branch", 2, 0, [], false));
        await viewModel.Initialization;
        VersionControlCommitViewModel appliedLatestTip = viewModel.Commits[0];

        Assert.Multiple(() =>
        {
            Assert.That(appliedLatestTip.Commit, Is.EqualTo(latestTip));
            Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(latestRemote.Url));
        });

        staleRemoteCompletion.SetResult([staleRemote]);
        await staleRefresh;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits[0], Is.SameAs(appliedLatestTip));
            Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(latestRemote.Url));
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        service.Verify(
            x => x.GetRemotesAsync(It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Test]
    public async Task Primary_action_follows_the_complete_priority_matrix()
    {
        (
            string Name,
            bool HasChanges,
            int Ahead,
            int Behind,
            bool HasRemote,
            bool IsRunning,
            string CommitMessage,
            Func<VersionControlTabViewModel, System.Windows.Input.ICommand?> ExpectedCommand,
            string ExpectedLabel,
            bool ExpectedCanExecute)[] cases =
        [
            (
                "uncommitted changes",
                true,
                0,
                0,
                false,
                false,
                "checkpoint",
                vm => vm.CommitCommand,
                Strings.VersionControl_CommitNow,
                true),
            (
                "commit requires a message",
                true,
                0,
                0,
                false,
                false,
                string.Empty,
                vm => vm.CommitCommand,
                Strings.VersionControl_CommitNow,
                false),
            (
                "behind remote",
                false,
                0,
                3,
                true,
                false,
                string.Empty,
                vm => vm.PullCommand,
                string.Format(Strings.VersionControl_PullCountFormat, 3),
                true),
            (
                "ahead remote",
                false,
                2,
                0,
                true,
                false,
                string.Empty,
                vm => vm.PushCommand,
                string.Format(Strings.VersionControl_PushCountFormat, 2),
                true),
            (
                "clean remote",
                false,
                0,
                0,
                true,
                false,
                string.Empty,
                _ => null,
                Strings.VersionControl_UpToDate,
                false),
            (
                "clean unpublished branch",
                false,
                0,
                0,
                false,
                false,
                string.Empty,
                vm => vm.PublishBranchCommand,
                Strings.VersionControl_PublishBranch,
                true),
            (
                "remote operation",
                false,
                0,
                0,
                true,
                true,
                string.Empty,
                vm => vm.CancelRemoteOperationCommand,
                Strings.Cancel,
                true),
            (
                "changes win over behind",
                true,
                0,
                4,
                true,
                false,
                "checkpoint",
                vm => vm.CommitCommand,
                Strings.VersionControl_CommitNow,
                true),
        ];

        foreach (var testCase in cases)
        {
            Mock<IProjectVersionControlService> service = CreateServiceMock();
            service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WorkspaceStatus(
                    "main",
                    testCase.Ahead,
                    testCase.Behind,
                    testCase.HasChanges
                        ? [new FileChange("project.bep", FileChangeStatus.Modified)]
                        : [],
                    false));
            service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(testCase.HasRemote
                    ? [new RemoteInfo("origin", "https://example.invalid/repo.git")]
                    : []);
            using VersionControlTabViewModel viewModel = CreateViewModel(
                service.Object,
                Mock.Of<IProjectVersionControlCoordinator>());
            await viewModel.Initialization;
            viewModel.CommitMessage.Value = testCase.CommitMessage;
            viewModel.IsRemoteOperationRunning.Value = testCase.IsRunning;

            VersionControlPrimaryAction action = viewModel.PrimaryAction.Value;
            Assert.Multiple(() =>
            {
                // The disabled command of an up-to-date branch is private, so its label identifies it.
                if (testCase.ExpectedCommand(viewModel) is { } expectedCommand)
                {
                    Assert.That(action.Command, Is.SameAs(expectedCommand), testCase.Name);
                }

                Assert.That(
                    action.Label,
                    Is.EqualTo(testCase.ExpectedLabel),
                    testCase.Name);
                Assert.That(
                    action.Command.CanExecute(null),
                    Is.EqualTo(testCase.ExpectedCanExecute),
                    testCase.Name);
                Assert.That(
                    viewModel.IsPrimaryActionEnabled.Value,
                    Is.EqualTo(testCase.ExpectedCanExecute),
                    testCase.Name);
            });

            if (testCase.IsRunning)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.CommitCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.PushCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.PullCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.CancelRemoteOperationCommand.CanExecute(), Is.True);
                });
            }
        }
    }

    [Test]
    public async Task Background_status_event_is_marshaled_before_view_model_state_changes()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Action? pendingUiAction = null;
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            versionControlCoordinator: null,
            action => pendingUiAction = action);
        await viewModel.Initialization;

        await Task.Run(() => service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus(
                "external",
                3,
                4,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                false)));

        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.DirtySummary.Value,
                Is.EqualTo(Strings.VersionControl_WorktreeClean));
            Assert.That((object?)pendingUiAction, Is.Not.Null);
        });

        pendingUiAction!();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.DirtySummary.Value, Does.Contain("1"));
        });
    }

    [Test]
    public async Task Stale_lock_event_is_marshaled_to_the_ui_thread()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IRepositoryLockRecoveryService> recovery
            = service.As<IRepositoryLockRecoveryService>();
        RepositoryLockInfo? currentLock = null;
        recovery.SetupGet(x => x.RecoverableLock).Returns(() => currentLock);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Action? pendingUiAction = null;
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            versionControlCoordinator: null,
            action => pendingUiAction = action);
        await viewModel.Initialization;
        var expectedLock = new RepositoryLockInfo(
            Path.Combine(Path.GetTempPath(), "index.lock"),
            DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        currentLock = expectedLock;

        await Task.Run(() => recovery.Raise(
            x => x.RecoverableLockAvailable += null,
            service.Object,
            currentLock));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRecoverableLock.Value, Is.False);
            Assert.That((object?)pendingUiAction, Is.Not.Null);
        });

        pendingUiAction!();
        Assert.That(viewModel.HasRecoverableLock.Value, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Stale_lock_shows_the_manual_removal_guidance(
        bool offeredAfterBinding)
    {
        var lockInfo = new RepositoryLockInfo(
            Path.Combine(Path.GetTempPath(), "index.lock"),
            DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IRepositoryLockRecoveryService> recovery
            = service.As<IRepositoryLockRecoveryService>();
        using VersionControlTabViewModel viewModel = await CreateViewModelWithRecoverableLockAsync(
            service,
            recovery,
            lockInfo,
            offeredAfterBinding);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRecoverableLock.Value, Is.True);
            Assert.That(
                viewModel.StaleLockGuidance.Value,
                Is.EqualTo(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_StaleLockManualRemovalRequiredFormat,
                    lockInfo.LockPath)));
        });
    }

    [Test]
    public async Task Stale_lock_guidance_hides_on_the_status_after_the_service_forgets_the_lock()
    {
        var lockInfo = new RepositoryLockInfo(
            Path.Combine(Path.GetTempPath(), "index.lock"),
            DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IRepositoryLockRecoveryService> recovery
            = service.As<IRepositoryLockRecoveryService>();
        using VersionControlTabViewModel viewModel = await CreateViewModelWithRecoverableLockAsync(
            service,
            recovery,
            lockInfo,
            offeredAfterBinding: false);
        Assert.That(viewModel.HasRecoverableLock.Value, Is.True);

        recovery.SetupGet(x => x.RecoverableLock).Returns((RepositoryLockInfo?)null);
        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 0, 0, [], false) { NotificationSequence = 1 });
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRecoverableLock.Value, Is.False);
            Assert.That(viewModel.StaleLockGuidance.Value, Is.Empty);
        });
    }

    private static async Task<VersionControlTabViewModel> CreateViewModelWithRecoverableLockAsync(
        Mock<IProjectVersionControlService> service,
        Mock<IRepositoryLockRecoveryService> recovery,
        RepositoryLockInfo lockInfo,
        bool offeredAfterBinding)
    {
        RepositoryLockInfo? currentLock = offeredAfterBinding ? null : lockInfo;
        recovery.SetupGet(x => x.RecoverableLock).Returns(() => currentLock);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            versionControlCoordinator: null,
            static action => action());
        await viewModel.Initialization;
        if (offeredAfterBinding)
        {
            currentLock = lockInfo;
            recovery.Raise(
                x => x.RecoverableLockAvailable += null,
                service.Object,
                lockInfo);
        }

        return viewModel;
    }

    [Test]
    public async Task Worktree_notifications_reuse_metadata_but_head_changes_and_unknown_events_refresh_it()
    {
        var initial = new WorkspaceStatus("main", 0, 0, [], false) { HeadCommit = new string('a', 40) };
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(initial);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;
        service.Raise(x => x.StatusChanged += null, service.Object,
            initial with
            {
                NotificationSequence = 1,
                ChangeKind = RepositoryChangeKind.Worktree,
                Changes = [new FileChange("project.bep", FileChangeStatus.Modified)]
            });
        await viewModel.Initialization;
        service.Verify(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()), Times.Never);

        service.Raise(x => x.StatusChanged += null, service.Object,
            initial with { NotificationSequence = 2, ChangeKind = RepositoryChangeKind.Worktree, HeadCommit = new string('b', 40) });
        await viewModel.Initialization;
        service.Raise(x => x.StatusChanged += null, service.Object, initial with { NotificationSequence = 3 });
        await viewModel.Initialization;
        service.Raise(x => x.StatusChanged += null, service.Object, initial with { NotificationSequence = 1 });
        await viewModel.Initialization;
        service.Verify(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Test]
    public async Task Revisiting_a_preview_uses_cache_until_a_metadata_notification()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        var file = new FileChange("project.bep", FileChangeStatus.Modified);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).ReturnsAsync([file]);
        service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).ReturnsAsync("+before\n");
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        for (int i = 0; i < 3; i++)
        {
            await viewModel.SelectCommitAsync(viewModel.Commits[0]);
            await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        }
        service.Verify(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()), Times.Once);
        service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>())).ReturnsAsync("+after\n");
        service.Raise(x => x.StatusChanged += null, service.Object, new WorkspaceStatus("main", 0, 0, [], false));
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        service.Verify(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.That(viewModel.DiffLines[0].Text, Is.EqualTo("+after"));
    }

    [Test]
    public void Preview_cache_bounds_memory_and_expires_unobserved_configuration_changes()
    {
        var clock = new FakeTimeProvider();
        var cache = new VersionControlPreviewCache<string, string>(2, 10, clock);
        cache.Add("a", "a", 4);
        cache.Add("b", "b", 4);
        Assert.That(cache.TryGet("a", out _), Is.True);
        cache.Add("c", "c", 4);
        Assert.That(cache.TryGet("b", out _), Is.False);
        cache.Add("large", "large", 11);
        Assert.That(cache.TryGet("large", out _), Is.False);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.That(cache.TryGet("a", out _), Is.False);
        Assert.That(cache.TryGet("c", out _), Is.False);
    }

    [Test]
    public async Task Large_diff_is_published_in_one_batch()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        var file = new FileChange("project.bep", FileChangeStatus.Modified);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>())).ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(commit.Sha, It.IsAny<CancellationToken>())).ReturnsAsync([file]);
        service.Setup(x => x.GetDiffAsync(commit.Sha, file.Path, It.IsAny<CancellationToken>()))
            .ReturnsAsync("@@ -0,0 +1,30000 @@\n" + string.Concat(Enumerable.Repeat("+value\n", 30000)));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        int notifications = 0;
        viewModel.DiffLines.CollectionChanged += (_, _) => notifications++;
        await viewModel.SelectFileAsync(viewModel.ChangedFiles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.DiffLines.Count, Is.EqualTo(30002));
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(viewModel.DiffLines[1].IsAdded, Is.True);
        });
    }

    [Test]
    public async Task Selecting_commit_and_file_loads_changes_and_classifies_diff_lines()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Restore);
        var file = new FileChange("project.bep", FileChangeStatus.Modified);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([file]);
        service.Setup(x => x.GetDiffAsync(
                commit.Sha,
                file.Path,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("--- a/project.bep\n+++ b/project.bep\n-old\n+new\n unchanged\n");
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        VersionControlCommitViewModel commitViewModel = viewModel.Commits.Single();
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsHistoryEmpty.Value, Is.False);
            Assert.That(viewModel.HasSelectedCommit.Value, Is.False);
            Assert.That(viewModel.HasSelectedFile.Value, Is.False);
        });

        await viewModel.SelectCommitAsync(commitViewModel);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasSelectedCommit.Value, Is.True);
            Assert.That(viewModel.HasSelectedFile.Value, Is.False);
            Assert.That(viewModel.ShowingDetail.Value, Is.False);
        });

        await viewModel.SelectFileAsync(viewModel.ChangedFiles.Single());

        Assert.Multiple(() =>
        {
            Assert.That(commitViewModel.KindText, Is.EqualTo(Strings.VersionControl_SnapshotRestore));
            Assert.That(viewModel.HasSelectedCommit.Value, Is.True);
            Assert.That(viewModel.HasSelectedFile.Value, Is.True);
            Assert.That(viewModel.ChangedFiles.Single().PathText, Is.EqualTo("project.bep"));
            Assert.That(
                viewModel.DiffLines.Count(x => x.Kind == VersionControlDiffLineKind.Header),
                Is.EqualTo(2));
            Assert.That(
                viewModel.DiffLines.Any(line => line.Text == "-old" && line.IsRemoved),
                Is.True);
            Assert.That(
                viewModel.DiffLines.Any(line => line.Text == "+new" && line.IsAdded),
                Is.True);
        });

        await viewModel.SelectFileAsync(null);
        await viewModel.SelectCommitAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasSelectedCommit.Value, Is.False);
            Assert.That(viewModel.HasSelectedFile.Value, Is.False);
        });
    }

    [Test]
    public void Diff_parser_distinguishes_file_headers_from_signed_hunk_content()
    {
        IReadOnlyList<VersionControlDiffLineViewModel> lines =
            VersionControlDiffLineViewModel.Parse(
                "diff --git a/project.bep b/project.bep\n"
                + "index 123..456 100644\n"
                + "--- a/project.bep\n"
                + "+++ b/project.bep\n"
                + "@@ -1,4 +1,4 @@\n"
                + "++++value\n"
                + "----value\n"
                + "+++ value\n"
                + "--- value\n");

        Assert.Multiple(() =>
        {
            Assert.That(lines[2].Kind, Is.EqualTo(VersionControlDiffLineKind.Header));
            Assert.That(lines[3].Kind, Is.EqualTo(VersionControlDiffLineKind.Header));
            Assert.That(lines[5].Kind, Is.EqualTo(VersionControlDiffLineKind.Added));
            Assert.That(lines[6].Kind, Is.EqualTo(VersionControlDiffLineKind.Removed));
            Assert.That(lines[7].Kind, Is.EqualTo(VersionControlDiffLineKind.Added));
            Assert.That(lines[8].Kind, Is.EqualTo(VersionControlDiffLineKind.Removed));
        });
    }

    [Test]
    public async Task Selecting_another_commit_swallows_the_previous_selection_cancellation()
    {
        CommitInfo firstCommit = CreateCommit(1, SnapshotKind.Save);
        CommitInfo secondCommit = CreateCommit(2, SnapshotKind.Manual);
        var secondFile = new FileChange("elements/two.belm", FileChangeStatus.Modified);
        var firstRequestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([firstCommit, secondCommit]);
        service.Setup(x => x.GetCommitFilesAsync(
                firstCommit.Sha,
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken cancellationToken) =>
            {
                firstRequestStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return Array.Empty<FileChange>();
            });
        service.Setup(x => x.GetCommitFilesAsync(
                secondCommit.Sha,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([secondFile]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        Task firstSelection = viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await firstRequestStarted.Task;
        Task secondSelection = viewModel.SelectCommitAsync(viewModel.Commits[1]);

        await Assert.DoesNotThrowAsync(async () =>
            await Task.WhenAll(firstSelection, secondSelection));
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(viewModel.Commits[1]));
            Assert.That(viewModel.ChangedFiles, Has.Count.EqualTo(1));
            Assert.That(viewModel.ChangedFiles[0].PathText, Is.EqualTo(secondFile.Path));
        });
    }

    [Test]
    public async Task Narrow_drill_down_opens_detail_and_back_preserves_the_selection()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        var file = new FileChange("elements/one.belm", FileChangeStatus.Modified);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([file]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        VersionControlCommitViewModel selected = viewModel.Commits.Single();

        await viewModel.OpenCommitDetailAsync(selected);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selected));
            Assert.That(viewModel.ChangedFiles, Has.Count.EqualTo(1));
            Assert.That(viewModel.BackToHistoryCommand.CanExecute(), Is.True);
        });

        viewModel.BackToHistoryCommand.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.ShowingDetail.Value, Is.False);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selected));
            Assert.That(viewModel.ChangedFiles, Has.Count.EqualTo(1));
            Assert.That(viewModel.BackToHistoryCommand.CanExecute(), Is.False);
        });

        viewModel.ShowSelectedCommitDetail();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selected));
            Assert.That(viewModel.ChangedFiles, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Restore_request_ignores_reentry_without_disabling_the_view_action()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Manual);
        var restoreStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreCompletion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                restoreStarted.TrySetResult();
                return restoreCompletion.Task;
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        await viewModel.Initialization;

        Task<bool> firstRequest = viewModel.RestoreAsync(commit);
        await restoreStarted.Task;
        bool reentered = await viewModel.RestoreAsync(commit);
        restoreCompletion.SetResult(true);
        bool completed = await firstRequest;

        Assert.Multiple(() =>
        {
            Assert.That(reentered, Is.False);
            Assert.That(completed, Is.True);
        });
        coordinator.Verify(
            x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase(
        false,
        TestName = "Restore_rejects_coordinator_result_after_service_rebind")]
    [TestCase(
        true,
        TestName = "Restore_rejects_coordinator_result_after_disposal")]
    public async Task Restore_rejects_coordinator_result_after_generation_ends(
        bool disposeViewModel)
    {
        CommitInfo commit = CreateCommit(2, SnapshotKind.Save);
        var (originatingService, replacementService) = CreateSharedRepositoryServices(commit);
        var coordinatorStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinatorRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken cancellationToken) =>
            {
                coordinatorStarted.TrySetResult(cancellationToken);
                await coordinatorRelease.Task;
                return true;
            });
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(originatingService.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action());
        await viewModel.Initialization;

        Task<bool> restore = viewModel.RestoreAsync(commit);
        CancellationToken coordinatorToken = await coordinatorStarted.Task
            .WaitAsync(TimeSpan.FromSeconds(2));
        if (disposeViewModel)
        {
            viewModel.Dispose();
        }
        else
        {
            serviceSource.Value = replacementService.Object;
            await viewModel.Initialization;
        }

        coordinatorRelease.TrySetResult();
        bool restored = await restore.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.False);
            Assert.That(coordinatorToken.CanBeCanceled, Is.True);
            Assert.That(coordinatorToken.IsCancellationRequested, Is.True);
        });
        coordinator.Verify(
            x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Restore_to_new_branch_uses_prompted_name_and_coordinator_cycle()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            coordinator.Object,
            action => action())
        {
            RequestBranchNameAsync = _ => Task.FromResult<string?>(" restored-version "),
        };
        await viewModel.Initialization;

        bool restored = await viewModel.RestoreToNewBranchAsync(commit);

        Assert.That(restored, Is.True);
        coordinator.Verify(
            x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase(
        false,
        TestName = "Restore_to_new_branch_rejects_prompt_result_after_service_rebind")]
    [TestCase(
        true,
        TestName = "Restore_to_new_branch_rejects_prompt_result_after_disposal")]
    public async Task Restore_to_new_branch_rejects_prompt_result_after_generation_ends(
        bool disposeViewModel)
    {
        CommitInfo commit = CreateCommit(2, SnapshotKind.Save);
        var (originatingService, replacementService) = CreateSharedRepositoryServices(commit);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var promptStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var promptCompletion = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(originatingService.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action())
        {
            RequestBranchNameAsync = _ =>
            {
                promptStarted.TrySetResult();
                return promptCompletion.Task;
            },
        };
        await viewModel.Initialization;

        Task<bool> restore = viewModel.RestoreToNewBranchAsync(commit);
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (disposeViewModel)
        {
            viewModel.Dispose();
        }
        else
        {
            serviceSource.Value = replacementService.Object;
            await viewModel.Initialization;
        }

        promptCompletion.TrySetResult("restored-version");

        Assert.That(await restore.WaitAsync(TimeSpan.FromSeconds(2)), Is.False);
        coordinator.Verify(
            x => x.RestoreToNewBranchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Restore_to_new_branch_cancels_coordinator_after_service_rebind()
    {
        CommitInfo commit = CreateCommit(3, SnapshotKind.Save);
        var (originatingService, replacementService) = CreateSharedRepositoryServices(commit);
        var coordinatorStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinatorRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, CancellationToken cancellationToken) =>
            {
                coordinatorStarted.TrySetResult(cancellationToken);
                await coordinatorRelease.Task;
                return true;
            });
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(originatingService.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action())
        {
            RequestBranchNameAsync = _ => Task.FromResult<string?>("restored-version"),
        };
        await viewModel.Initialization;

        Task<bool> restore = viewModel.RestoreToNewBranchAsync(commit);
        CancellationToken coordinatorToken = await coordinatorStarted.Task
            .WaitAsync(TimeSpan.FromSeconds(2));
        serviceSource.Value = replacementService.Object;
        await viewModel.Initialization;
        coordinatorRelease.TrySetResult();
        bool restored = await restore.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.False);
            Assert.That(coordinatorToken.CanBeCanceled, Is.True);
            Assert.That(coordinatorToken.IsCancellationRequested, Is.True);
        });
        coordinator.Verify(
            x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    [NonParallelizable]
    public async Task History_restore_commands_report_coordinator_failures_and_allow_a_retry()
    {
        using var notifications = new NotificationCapture();
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        var restoreFailure = new GitOperationException(
            128,
            "git-lfs filter-process: git-lfs: command not found");
        var branchFailure = new InvalidOperationException(
            "The branch ref changed while the restore safety snapshot was committed.");
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(restoreFailure);
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(branchFailure);
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object, notifications: notifications);
        viewModel.RequestBranchNameAsync =
            _ => Task.FromResult<string?>("restored-version");
        await viewModel.Initialization;
        VersionControlCommitViewModel item = viewModel.Commits.Single();

        await Assert.DoesNotThrowAsync(() => item.RestoreCommand.ExecuteAsync());
        await Assert.DoesNotThrowAsync(() => item.RestoreToNewBranchCommand.ExecuteAsync());

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, restoreFailure.Message),
                Is.True);
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, branchFailure.Message),
                Is.True);
            Assert.That(item.RestoreCommand.CanExecute(), Is.True);
            Assert.That(item.RestoreToNewBranchCommand.CanExecute(), Is.True);
        });

        // A failed restore releases the restore request, so the next one reaches the coordinator.
        await item.RestoreCommand.ExecuteAsync();
        coordinator.Verify(
            x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Test]
    public async Task Manual_commit_reports_no_changes_and_preserves_the_message()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.CommitManualAsync(
                "rough cut",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommitResult.NoChanges());
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;
        viewModel.CommitMessage.Value = " rough cut ";

        await viewModel.CommitManualAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_NothingToCommit));
            Assert.That(viewModel.CommitMessage.Value, Is.EqualTo(" rough cut "));
        });
        coordinator.Verify(
            x => x.CommitManualAsync("rough cut", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Manual_commit_preserves_a_new_draft_entered_while_submission_is_running()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var submissionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var submissionCompletion = new TaskCompletionSource<CommitResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Setup(x => x.CommitManualAsync(
                "submitted message",
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                submissionStarted.TrySetResult();
                return submissionCompletion.Task;
            });
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;
        viewModel.CommitMessage.Value = " submitted message ";

        Task submission = viewModel.CommitManualAsync();
        await submissionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.CommitMessage.Value = "next draft";
        submissionCompletion.SetResult(
            new CommitResult.Committed(CreateCommit(1, SnapshotKind.Manual).Sha));
        await submission;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitMessage.Value, Is.EqualTo("next draft"));
            Assert.That(
                viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_CommitCreated));
        });
        coordinator.Verify(
            x => x.CommitManualAsync(
                "submitted message",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Manual_commit_handles_general_failures_without_faulting_the_command()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.CommitManualAsync(
                "rough cut",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("hook rejected the commit"));
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;
        viewModel.CommitMessage.Value = "rough cut";

        await Assert.DoesNotThrowAsync(async () => await viewModel.CommitManualAsync());
        Assert.That(viewModel.CommitMessage.Value, Is.EqualTo("rough cut"));
    }

    [Test]
    public async Task Manual_commit_clears_the_message_and_manual_history_has_a_distinct_badge_state()
    {
        CommitInfo manual = CreateCommit(1, SnapshotKind.Manual);
        CommitInfo automatic = CreateCommit(2, SnapshotKind.Save);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([manual, automatic]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.CommitManualAsync(
                "milestone",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommitResult.Committed(manual.Sha));
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;
        viewModel.CommitMessage.Value = "milestone";

        await viewModel.CommitManualAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitMessage.Value, Is.Empty);
            Assert.That(viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_CommitCreated));
            Assert.That(viewModel.Commits[0].KindText,
                Is.EqualTo(Strings.VersionControl_SnapshotManual));
            Assert.That(viewModel.Commits[1].KindText,
                Is.EqualTo(Strings.VersionControl_SnapshotSave));
        });
    }

    [Test]
    public async Task Only_safety_and_restore_snapshots_expose_a_badge_class_state()
    {
        SnapshotKind[] kinds =
        [
            SnapshotKind.Manual,
            SnapshotKind.Save,
            SnapshotKind.Close,
            SnapshotKind.Safety,
            SnapshotKind.Restore,
            SnapshotKind.Recovery,
            SnapshotKind.Init,
        ];
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(kinds.Select((kind, index) => CreateCommit(index, kind)).ToArray());
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            foreach (VersionControlCommitViewModel commit in viewModel.Commits)
            {
                SnapshotKind kind = commit.Commit.Kind;
                Assert.That(commit.IsSafety, Is.EqualTo(kind == SnapshotKind.Safety), kind.ToString());
                Assert.That(
                    commit.IsRestore,
                    Is.EqualTo(kind is SnapshotKind.Restore or SnapshotKind.Recovery),
                    kind.ToString());
            }

            Assert.That(
                viewModel.Commits.Single(commit => commit.Commit.Kind == SnapshotKind.Recovery)
                    .KindText,
                Is.EqualTo(Strings.VersionControl_SnapshotRecovery));
        });
    }

    [TestCase("en-US", 0, "Just now")]
    [TestCase("en-US", 59, "Just now")]
    [TestCase("en-US", 60, "1 minute ago")]
    [TestCase("en-US", 120, "2 minutes ago")]
    [TestCase("en-US", 3600, "1 hour ago")]
    [TestCase("en-US", 7200, "2 hours ago")]
    [TestCase("en-US", 86400, "1 day ago")]
    [TestCase("en-US", 172800, "2 days ago")]
    [TestCase("ja-JP", 0, "たった今")]
    [TestCase("ja-JP", 59, "たった今")]
    [TestCase("ja-JP", 60, "1分前")]
    [TestCase("ja-JP", 120, "2分前")]
    [TestCase("ja-JP", 3600, "1時間前")]
    [TestCase("ja-JP", 7200, "2時間前")]
    [TestCase("ja-JP", 86400, "1日前")]
    [TestCase("ja-JP", 172800, "2日前")]
    public void Relative_time_formatter_uses_localized_thresholds(
        string cultureName,
        int elapsedSeconds,
        string expected)
    {
        var now = new DateTimeOffset(2026, 7, 28, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var formatter = new VersionControlRelativeTimeFormatter(timeProvider);
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            string result = formatter.Format(now - TimeSpan.FromSeconds(elapsedSeconds));

            Assert.That(result, Is.EqualTo(expected));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Test]
    public async Task Remote_push_reports_progress_and_maps_expected_failure_to_notification()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<IProgress<string>, CancellationToken>((progress, _) =>
            {
                progress.Report("Writing objects: 50%");
                return Task.FromResult<RemoteOpResult>(new RemoteOpResult.Offline(string.Empty));
            });
        RemoteOpResult? shownResult = null;
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        viewModel.ShowRemoteResultAsync = result =>
        {
            shownResult = result;
            return Task.CompletedTask;
        };
        await viewModel.Initialization;

        await viewModel.PushAsync();

        Assert.Multiple(() =>
        {
            Assert.That(shownResult, Is.TypeOf<RemoteOpResult.Offline>());
            Assert.That(viewModel.RemoteProgress.Value, Is.EqualTo(new VersionControlRemoteProgress("Writing objects", 50)));
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
        });
    }

    [Test]
    public async Task Remote_result_notification_is_suppressed_after_service_rebind()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectVersionControlService> replacement = CreateServiceMock();
        var queuedUiActions = new List<Action>();
        var pushResult = new TaskCompletionSource<RemoteOpResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .Returns(pushResult.Task);
        int notificationCalls = 0;
        using var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            source,
            coordinator.Object,
            queuedUiActions.Add)
        {
            ShowRemoteResultAsync = _ =>
            {
                Interlocked.Increment(ref notificationCalls);
                return Task.CompletedTask;
            },
        };
        await viewModel.Initialization;

        Task push = viewModel.PushAsync();
        source.Value = replacement.Object;
        Assert.That(queuedUiActions, Has.Count.EqualTo(1));
        queuedUiActions[0]();
        await viewModel.Initialization;
        pushResult.SetResult(new RemoteOpResult.Offline(string.Empty));
        await push;

        Assert.That(notificationCalls, Is.Zero);
    }

    [Test]
    public async Task Remote_result_notification_is_suppressed_after_dispose()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var pushResult = new TaskCompletionSource<RemoteOpResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .Returns(pushResult.Task);
        int notificationCalls = 0;
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        viewModel.ShowRemoteResultAsync = _ =>
        {
            Interlocked.Increment(ref notificationCalls);
            return Task.CompletedTask;
        };
        await viewModel.Initialization;

        Task push = viewModel.PushAsync();
        viewModel.Dispose();
        pushResult.SetResult(new RemoteOpResult.Offline(string.Empty));
        await push.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.That(notificationCalls, Is.Zero);
    }

    [Test]
    public async Task Current_remote_result_notification_is_invoked_once()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteOpResult.Offline(string.Empty));
        int notificationCalls = 0;
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        viewModel.ShowRemoteResultAsync = _ =>
        {
            Interlocked.Increment(ref notificationCalls);
            return Task.CompletedTask;
        };
        await viewModel.Initialization;

        await viewModel.PushAsync();

        Assert.That(notificationCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task Remote_push_ignores_progress_queued_by_a_completed_operation()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var queuedUiActions = new List<Action>();
        IProgress<string>? firstProgress = null;
        var secondStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<IProgress<string>, CancellationToken>(async (progress, _) =>
            {
                if (firstProgress is null)
                {
                    firstProgress = progress;
                    progress.Report("old");
                }
                else
                {
                    progress.Report("new");
                    secondStarted.TrySetResult();
                    await releaseSecond.Task;
                }

                return new RemoteOpResult.Offline(string.Empty);
            });
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            coordinator.Object,
            queuedUiActions.Add);
        await viewModel.Initialization;

        await viewModel.PushAsync();
        Task secondPush = viewModel.PushAsync();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.That(queuedUiActions, Has.Count.EqualTo(2));
        queuedUiActions[1]();
        releaseSecond.TrySetResult();
        await secondPush;
        queuedUiActions[0]();

        Assert.That(viewModel.RemoteProgress.Value.Text, Is.EqualTo("new"));
    }

    [Test]
    public async Task Pull_command_contains_conflict_fault_and_reenables()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PullAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new VersionControlConflictedException(Strings.VersionControl_ConflictGuidance));
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;

        viewModel.PullCommand.Execute(null);
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.PullCommand);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.StatusMessage.Value, Is.EqualTo(Strings.VersionControl_ConflictGuidance));
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
            Assert.That(viewModel.PullCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Pull_command_contains_unexpected_fault_and_reenables()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PullAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("backend fault"));
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;

        viewModel.PullCommand.Execute(null);
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.PullCommand);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
            Assert.That(viewModel.PullCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    [NonParallelizable]
    public async Task Remote_operation_fault_tells_the_user_what_Git_reported()
    {
        using var notifications = new NotificationCapture();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        var failure = new GitOperationException(
            128,
            "fatal: unable to access 'https://example.invalid/repo.git/': simulated TLS failure");
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        using var viewModel = CreateViewModel(service.Object, coordinator.Object, notifications: notifications);
        await viewModel.Initialization;

        await viewModel.PushAsync();

        Beutl.Services.Notification notification = notifications.All.Single();
        Assert.Multiple(() =>
        {
            Assert.That(notification.Title, Is.EqualTo(Strings.VersionControl_ErrorTitle));
            Assert.That(
                notification.Message,
                Is.EqualTo(string.Format(
                    Strings.VersionControl_RemoteOperationFailedFormat,
                    failure.Message)));
            Assert.That(notification.Message, Does.Contain("simulated TLS failure"));
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
        });
    }

    [Test]
    public async Task Push_command_contains_post_success_refresh_fault_and_reenables()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")])
            .ThrowsAsync(new InvalidOperationException("refresh fault"));
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteOpResult.Success());
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;

        viewModel.PushCommand.Execute(null);
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.PushCommand);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Push_cancel_during_success_refresh_does_not_publish_success()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<IReadOnlyList<RemoteInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")])
            .Returns(() =>
            {
                refreshStarted.TrySetResult();
                return releaseRefresh.Task;
            });
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteOpResult.Success());
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;

        viewModel.PushCommand.Execute(null);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.CancelRemoteOperationCommand.Execute();
        releaseRefresh.TrySetResult([]);
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.PushCommand);

        Assert.That(viewModel.StatusMessage.Value,
            Is.EqualTo(Strings.VersionControl_RemoteOperationCanceled));
    }

    [Test]
    public async Task Push_cancel_then_service_rebind_does_not_publish_stale_canceled_status()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectVersionControlService> replacement = CreateServiceMock();
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<IReadOnlyList<RemoteInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")])
            .Returns(() =>
            {
                refreshStarted.TrySetResult();
                return releaseRefresh.Task;
            });
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteOpResult.Success());
        using var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            source,
            coordinator.Object,
            action => action());
        await viewModel.Initialization;

        viewModel.PushCommand.Execute(null);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.CancelRemoteOperationCommand.Execute();
        source.Value = replacement.Object;
        await viewModel.Initialization;
        releaseRefresh.TrySetResult([]);
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.That(
            viewModel.StatusMessage.Value,
            Is.Not.EqualTo(Strings.VersionControl_RemoteOperationCanceled));
    }

    [Test]
    public async Task Push_command_ignores_success_from_a_rebound_service()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectVersionControlService> replacement = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                started.TrySetResult();
                await release.Task;
                return new RemoteOpResult.Success();
            });
        using var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(), Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()), source,
            coordinator.Object, action => action());
        await viewModel.Initialization;

        viewModel.PushCommand.Execute(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        source.Value = replacement.Object;
        await viewModel.Initialization;
        release.TrySetResult();
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.That(viewModel.StatusMessage.Value, Is.Not.EqualTo(Strings.VersionControl_RemoteOperationSucceeded));
    }

    [Test]
    public async Task Publish_branch_command_contains_push_fault_and_reenables()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("push fault"));
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        viewModel.RequestRemoteConnectionAsync = ConnectTo("https://example.invalid/repo.git");
        await viewModel.Initialization;

        viewModel.PublishBranchCommand.Execute(null);
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.PushCommand);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Set_remote_dialog_shows_the_current_url_and_updates_origin()
    {
        const string oldUrl = "https://example.invalid/old.git";
        const string newUrl = "https://example.invalid/new.git";
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", oldUrl)]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<GitRemoteUrl, string?, CancellationToken>((remote, _, _) =>
            {
                service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new RemoteInfo("origin", remote.Url)]);
                return Task.CompletedTask;
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        ConnectRemoteContext? shown = null;
        viewModel.RequestRemoteConnectionAsync = async (context, apply, token) =>
        {
            shown = context;
            await apply(GitRemoteUrl.Parse(newUrl), token);
            return true;
        };
        await viewModel.Initialization;

        await viewModel.SetRemoteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(shown?.HasOrigin, Is.True);
            Assert.That(shown?.CurrentUrl, Is.EqualTo(oldUrl));
            Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(newUrl));
            Assert.That(viewModel.HasRemote.Value, Is.True);
        });
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.Is<GitRemoteUrl>(remote => remote.Url == newUrl),
                oldUrl,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Set_remote_hides_a_connected_http_url_that_carries_a_user_name()
    {
        const string remoteUrl = "https://ghp_exampletoken@github.com/owner/repository.git";
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<GitRemoteUrl, string?, CancellationToken>((_, _, _) =>
            {
                service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new RemoteInfo("origin", remoteUrl)]);
                return Task.CompletedTask;
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        var shown = new List<(bool HasOrigin, string CurrentUrl)>();
        viewModel.RequestRemoteConnectionAsync = async (context, apply, token) =>
        {
            shown.Add((context.HasOrigin, context.CurrentUrl));
            if (context.HasOrigin)
                return false;

            await apply(GitRemoteUrl.Parse("https://github.com/owner/repository.git"), token);
            return true;
        };
        await viewModel.Initialization;

        await viewModel.SetRemoteAsync();
        await viewModel.SetRemoteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRemote.Value, Is.True);
            Assert.That(viewModel.RemoteUrl.Value, Is.Empty);
            // The user name can be an access token, so the next dialog starts empty too.
            Assert.That(shown, Is.EqualTo(new[] { (false, string.Empty), (true, string.Empty) }));
        });
        coordinator.Verify(
            x => x.SetRemoteAsync(It.IsAny<GitRemoteUrl>(), null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Set_remote_displays_the_url_without_the_supplied_credentials()
    {
        const string inputUrl = "https://user:secret@example.invalid/repository.git";
        const string remoteUrl = "https://example.invalid/repository.git";
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<GitRemoteUrl, string?, CancellationToken>((remote, _, _) =>
            {
                service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new RemoteInfo("origin", remote.Url)]);
                return Task.CompletedTask;
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, coordinator.Object);
        string? shownUrl = null;
        viewModel.RequestRemoteConnectionAsync = async (context, apply, token) =>
        {
            shownUrl = context.CurrentUrl;
            if (context.HasOrigin)
                return false;

            await apply(GitRemoteUrl.Parse(inputUrl), token);
            return true;
        };
        await viewModel.Initialization;

        await viewModel.SetRemoteAsync();
        await viewModel.SetRemoteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRemote.Value, Is.True);
            Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(remoteUrl));
            Assert.That(shownUrl, Is.EqualTo(remoteUrl));
        });
    }

    [Test]
    public async Task Set_remote_contains_credential_storage_failure_and_reenables_the_command()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GitCredentialStorageException());
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, coordinator.Object);
        viewModel.RequestRemoteConnectionAsync = ConnectTo("https://user:secret@example.invalid/repository.git");
        await viewModel.Initialization;

        await viewModel.SetRemoteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRemote.Value, Is.False);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    [NonParallelizable]
    public async Task Set_remote_fault_tells_the_user_what_Git_reported()
    {
        using var notifications = new NotificationCapture();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var failure = new GitOperationException(
            255,
            "error: could not lock config file .git/config: Permission denied");
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, coordinator.Object, notifications: notifications);
        viewModel.RequestRemoteConnectionAsync = ConnectTo("https://example.invalid/repository.git");
        await viewModel.Initialization;

        await viewModel.SetRemoteAsync();

        Beutl.Services.Notification notification = notifications.All.Single();
        Assert.Multiple(() =>
        {
            Assert.That(notification.Title, Is.EqualTo(Strings.VersionControl_ErrorTitle));
            Assert.That(
                notification.Message,
                Is.EqualTo(string.Format(
                    Strings.VersionControl_RemoteConnectFailedFormat,
                    failure.Message)));
            Assert.That(notification.Message, Does.Contain("Permission denied"));
            Assert.That(viewModel.HasRemote.Value, Is.False);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Configure_remote_serializes_duplicate_and_remote_operation_requests()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var dialogStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDialog = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        int setRemoteCalls = 0;
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<GitRemoteUrl, string?, CancellationToken>((_, _, _) =>
            {
                Interlocked.Increment(ref setRemoteCalls);
                return Task.CompletedTask;
            });
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            coordinator.Object,
            action => action());
        viewModel.RequestRemoteConnectionAsync = async (_, apply, token) =>
        {
            dialogStarted.TrySetResult();
            await releaseDialog.Task;
            await apply(GitRemoteUrl.Parse("https://example.invalid/new.git"), token);
            return true;
        };
        await viewModel.Initialization;

        Task first = viewModel.SetRemoteAsync();
        await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task duplicate = viewModel.SetRemoteAsync();
        Task blockedPush = viewModel.PushAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.False);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.False);
            Assert.That(blockedPush.IsCompleted, Is.True);
        });

        releaseDialog.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        await duplicate.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.That(setRemoteCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task Publish_branch_holds_mutation_lease_through_push()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<IReadOnlyList<RemoteInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // The first lookup is the initial refresh, the second the origin the dialog starts from.
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([])
            .Returns(() =>
            {
                refreshStarted.TrySetResult();
                return releaseRefresh.Task;
            });
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteOpResult.Success());
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        viewModel.RequestRemoteConnectionAsync = ConnectTo("https://example.invalid/new.git");
        await viewModel.Initialization;

        Task publish = viewModel.PublishBranchAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task duplicateConfigure = viewModel.SetRemoteAsync();
        Task duplicatePush = viewModel.PushAsync();
        Assert.Multiple(() =>
        {
            Assert.That(duplicateConfigure.IsCompleted, Is.True);
            Assert.That(duplicatePush.IsCompleted, Is.True);
        });

        releaseRefresh.TrySetResult([]);
        await publish.WaitAsync(TimeSpan.FromSeconds(2));
        await duplicateConfigure;
        await duplicatePush;
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.Is<GitRemoteUrl>(remote => remote.Url == "https://example.invalid/new.git"),
                null,
                It.IsAny<CancellationToken>()),
            Times.Once);
        coordinator.Verify(
            x => x.PushAsync(
                It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase("https://user:secret@example.invalid/repository.git")]
    [TestCase("https://example.invalid/repository.git?access_token=secret")]
    [TestCase("https://example.invalid/repository.git#access_token=secret")]
    [TestCase("ssh://git:secret@example.invalid/repository.git")]
    [TestCase("https://user@example.invalid/repository.git")]
    [TestCase("http://user@example.invalid/repository.git")]
    [TestCase("https://ghp_exampletoken@github.com/owner/repository.git")]
    public async Task Set_remote_dialog_omits_unsafe_existing_url(string remoteUrl)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", remoteUrl)]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        ConnectRemoteContext? shown = null;
        viewModel.RequestRemoteConnectionAsync = (context, _, _) =>
        {
            shown = context;
            return Task.FromResult(false);
        };
        await viewModel.Initialization;

        await viewModel.SetRemoteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRemote.Value, Is.True);
            Assert.That(viewModel.RemoteUrl.Value, Is.Empty);
            Assert.That(shown?.HasOrigin, Is.True);
            Assert.That(shown?.CurrentUrl, Is.Empty);
        });
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestCase("ssh://git@example.invalid/repository.git")]
    [TestCase("git+ssh://git@example.invalid/repository.git")]
    public async Task Set_remote_dialog_preserves_an_ssh_user_name(string remoteUrl)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", remoteUrl)]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        string? shownUrl = null;
        viewModel.RequestRemoteConnectionAsync = (context, _, _) =>
        {
            shownUrl = context.CurrentUrl;
            return Task.FromResult(false);
        };
        await viewModel.Initialization;

        await viewModel.SetRemoteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(remoteUrl));
            Assert.That(shownUrl, Is.EqualTo(remoteUrl));
        });
    }

    [TestCase(
        false,
        TestName = "Set_remote_rejects_dialog_result_after_service_rebind")]
    [TestCase(
        true,
        TestName = "Set_remote_rejects_dialog_result_after_disposal")]
    public async Task Set_remote_rejects_dialog_result_after_generation_ends(
        bool disposeViewModel)
    {
        Mock<IProjectVersionControlService> originatingService = CreateServiceMock();
        Mock<IProjectVersionControlService> replacementService = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var dialogStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDialog = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bool applyCanceled = false;
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(originatingService.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action())
        {
            RequestRemoteConnectionAsync = async (_, apply, token) =>
            {
                dialogStarted.TrySetResult();
                await releaseDialog.Task;
                try
                {
                    await apply(GitRemoteUrl.Parse("https://example.invalid/new.git"), token);
                }
                catch (OperationCanceledException)
                {
                    applyCanceled = true;
                    return false;
                }

                return true;
            },
        };
        await viewModel.Initialization;

        Task configure = viewModel.SetRemoteAsync();
        await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (disposeViewModel)
        {
            viewModel.Dispose();
        }
        else
        {
            serviceSource.Value = replacementService.Object;
            await viewModel.Initialization;
        }

        releaseDialog.TrySetResult();
        await configure.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(applyCanceled, Is.True);
            Assert.That(viewModel.RemoteUrl.Value, Is.Not.EqualTo("https://example.invalid/new.git"));
            Assert.That(viewModel.HasRemote.Value, Is.False);
        });
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Set_remote_cancels_dialog_on_dispose_and_completes_operation()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var dialogStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogCanceled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        viewModel.RequestRemoteConnectionAsync = (_, _, cancellationToken) =>
        {
            dialogStarted.TrySetResult();
            cancellationToken.Register(() =>
            {
                dialogCanceled.TrySetResult();
                dialog.TrySetCanceled(cancellationToken);
            });
            return dialog.Task;
        };
        await viewModel.Initialization;

        Task configure = viewModel.SetRemoteAsync();
        await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.Dispose();

        await dialogCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await configure.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Set_remote_cancels_dialog_on_rebind_and_releases_mutation_for_replacement()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectVersionControlService> replacement = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var dialogStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogCanceled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int dialogCount = 0;
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            source,
            coordinator.Object,
            action => action())
        {
            RequestRemoteConnectionAsync = async (_, apply, cancellationToken) =>
            {
                if (Interlocked.Increment(ref dialogCount) > 1)
                {
                    await apply(GitRemoteUrl.Parse("https://example.invalid/replacement.git"), cancellationToken);
                    return true;
                }

                dialogStarted.TrySetResult();
                cancellationToken.Register(() =>
                {
                    dialogCanceled.TrySetResult();
                    dialog.TrySetCanceled(cancellationToken);
                });
                return await dialog.Task;
            },
        };
        await viewModel.Initialization;

        Task configure = viewModel.SetRemoteAsync();
        await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        source.Value = replacement.Object;
        await viewModel.Initialization;
        await dialogCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await configure.WaitAsync(TimeSpan.FromSeconds(2));

        await viewModel.SetRemoteAsync();

        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.Is<GitRemoteUrl>(remote => remote.Url == "https://example.invalid/replacement.git"),
                null,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Set_remote_keeps_replacement_blocked_until_canceled_dialog_unwinds()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectVersionControlService> replacement = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var dialogStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDialog = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            source,
            coordinator.Object,
            action => action())
        {
            RequestRemoteConnectionAsync = (_, _, cancellationToken) =>
            {
                dialogStarted.TrySetResult();
                cancellationToken.Register(() => cancellationObserved.TrySetResult());
                return releaseDialog.Task;
            },
        };
        await viewModel.Initialization;

        Task configure = viewModel.SetRemoteAsync();
        await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        source.Value = replacement.Object;
        await viewModel.Initialization;
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Task blockedReplacement = viewModel.SetRemoteAsync();
        Assert.That(blockedReplacement.IsCompleted, Is.True);
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

        releaseDialog.TrySetResult(false);
        await configure.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.SetRemoteAsync();
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Set_remote_suppresses_stale_validation_fault_after_service_rebind()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectVersionControlService> replacement = CreateServiceMock();
        var setRemoteStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var setRemoteCompletion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                setRemoteStarted.TrySetResult();
                await setRemoteCompletion.Task;
            });
        using var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            source,
            coordinator.Object,
            action => action());
        viewModel.RequestRemoteConnectionAsync = ConnectTo("https://example.invalid/new.git");
        await viewModel.Initialization;

        Task configure = viewModel.SetRemoteAsync();
        await setRemoteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        source.Value = replacement.Object;
        await viewModel.Initialization;
        setRemoteCompletion.TrySetException(new ArgumentException("stale validation"));
        await configure.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.RemoteUrl.Value, Is.Empty);
            Assert.That(viewModel.HasRemote.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value,
                Is.Not.EqualTo(Strings.VersionControl_RemoteConnected));
        });
    }

    [Test]
    public async Task Publish_branch_sets_the_remote_then_pushes()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteOpResult.Success());
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        ConnectRemoteContext? shown = null;
        viewModel.RequestRemoteConnectionAsync = async (context, apply, token) =>
        {
            shown = context;
            await apply(GitRemoteUrl.Parse("https://example.invalid/new.git"), token);
            return true;
        };
        await viewModel.Initialization;

        await viewModel.PublishBranchAsync();

        Assert.Multiple(() =>
        {
            Assert.That(shown?.Publish, Is.True);
            Assert.That(shown?.HasOrigin, Is.False);
            Assert.That(shown?.CurrentUrl, Is.Empty);
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
        });
        coordinator.Verify(
            x => x.SetRemoteAsync(
                It.Is<GitRemoteUrl>(remote => remote.Url == "https://example.invalid/new.git"),
                null,
                It.IsAny<CancellationToken>()),
            Times.Once);
        coordinator.Verify(
            x => x.PushAsync(
                It.IsAny<IProgress<string>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public void Remote_results_have_distinct_actionable_messages()
    {
        const string authGuidance = "Configure a credential helper or SSH agent.";
        const string stderr = "fatal: unexpected remote failure";

        Assert.Multiple(() =>
        {
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.AuthFailed(authGuidance, string.Empty)),
                Is.EqualTo(authGuidance));
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.Diverged(string.Empty)),
                Is.EqualTo(Strings.VersionControl_Diverged));
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.Offline(string.Empty)),
                Is.EqualTo(Strings.VersionControl_Offline));
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.RepositoryDirty()),
                Is.EqualTo(Strings.VersionControl_RepositoryDirty));
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.Failed(stderr)),
                Is.EqualTo(stderr));
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.Success()),
                Is.Empty);
        });
    }

    [Test]
    public void Remote_results_show_Git_stderr_after_the_guidance()
    {
        const string guidance = "Configure a credential helper or SSH agent.";
        const string stderr = "ssh: connect to host example.invalid port 22: Connection refused\n";

        Assert.Multiple(() =>
        {
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.AuthFailed(guidance, stderr)),
                Is.EqualTo($"{guidance}\n{stderr.Trim()}"));
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.Diverged(stderr)),
                Is.EqualTo($"{Strings.VersionControl_Diverged}\n{stderr.Trim()}"));
            Assert.That(
                VersionControlTabViewModel.GetRemoteResultMessage(
                    new RemoteOpResult.Offline(stderr)),
                Is.EqualTo($"{Strings.VersionControl_Offline}\n{stderr.Trim()}"));
        });
    }

    [Test]
    public async Task Remote_pull_can_be_canceled()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        var pullStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PullAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .Returns<IProgress<string>, CancellationToken>(async (_, cancellationToken) =>
            {
                pullStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new RemoteOpResult.Success();
            });
        using var viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;

        Task pull = viewModel.PullAsync();
        await pullStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.CancelRemoteOperationCommand.Execute();
        await pull;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRemoteOperationRunning.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_RemoteOperationCanceled));
        });
    }

    [TestCase("https://user:secret@example.invalid/repository.git")]
    [TestCase("https://example.invalid/repository.git?access_token=secret")]
    public async Task Set_remote_command_handles_invalid_urls_without_faulting(string remoteUrl)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var invoked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.FromException(new ArgumentException(
                "Remote URLs must not embed credentials.")));
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        // Parsing rejects the query, and the stubbed backend rejects the credentials.
        viewModel.RequestRemoteConnectionAsync = async (_, apply, token) =>
        {
            invoked.TrySetResult();
            await apply(GitRemoteUrl.Parse(remoteUrl), token);
            return true;
        };
        await viewModel.Initialization;

        viewModel.SetRemoteCommand.Execute();
        await invoked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.ConfigureRemoteCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.SetRemoteCommand);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRemote.Value, Is.False);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Set_remote_command_handles_refresh_failure_without_publishing_stale_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        // The first lookup is the initial refresh, the second the origin the dialog starts from.
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([])
            .ThrowsAsync(new InvalidOperationException("refresh failed"));
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        var setRemoteInvoked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns<GitRemoteUrl, string?, CancellationToken>((_, _, _) =>
            {
                setRemoteInvoked.TrySetResult();
                return Task.CompletedTask;
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        viewModel.RequestRemoteConnectionAsync = ConnectTo("https://example.invalid/new.git");
        await viewModel.Initialization;

        viewModel.SetRemoteCommand.Execute();
        await setRemoteInvoked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.ConfigureRemoteCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.SetRemoteCommand);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRemote.Value, Is.False);
            Assert.That(viewModel.RemoteUrl.Value, Is.Empty);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Set_remote_command_ignores_refresh_after_service_rebind()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectVersionControlService> replacement = CreateServiceMock();
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCompletion = new TaskCompletionSource<IReadOnlyList<RemoteInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // The first lookup is the initial refresh, the second the origin the dialog starts from.
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([])
            .Returns(() =>
            {
                refreshStarted.TrySetResult();
                return refreshCompletion.Task;
            });
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.SetRemoteAsync(
                It.IsAny<GitRemoteUrl>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action());
        viewModel.RequestRemoteConnectionAsync = ConnectTo("https://example.invalid/new.git");
        await viewModel.Initialization;

        viewModel.SetRemoteCommand.Execute();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        serviceSource.Value = replacement.Object;
        await viewModel.Initialization;
        refreshCompletion.TrySetCanceled();
        await viewModel.ConfigureRemoteCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForCommandReadyAsync(viewModel.SetRemoteCommand);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.RemoteUrl.Value, Is.Empty);
            Assert.That(viewModel.HasRemote.Value, Is.False);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Hosted_origin_opens_the_branch_and_commit_on_the_web(bool detached)
    {
        var (service, commit, _) = CreatePreviewService();
        const string branch = "feature/fix";
        string origin = HostedGitRepositoryServiceTests.Repository().Url;
        string dashboard = $"{BeutlApiApplication.BaseUrl}/dashboard/repositories/{HostedGitRepositoryServiceTests.RepositoryId}";
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new RemoteInfo("origin", origin)]);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(detached ? null : branch, 0, 0, [], false, IsDetachedHead: detached));
        using var vm = CreateViewModel(service.Object);
        var opened = new List<Uri>();
        vm.LaunchUriAsync = uri =>
        {
            opened.Add(uri);
            return Task.FromResult(true);
        };
        await vm.Initialization;
        Assert.That(vm.HostedRepositoryId.Value, Is.EqualTo(HostedGitRepositoryServiceTests.RepositoryId));
        Assert.That(vm.IsHostedGitRemote.Value, Is.True);

        await vm.OpenOnWebCommand.ExecuteAsync();
        if (!detached)
            await vm.Commits.Single().OpenOnWebCommand.ExecuteAsync();
        Assert.That(opened.Select(uri => uri.AbsoluteUri), Is.EqualTo(detached
            ? new[] { dashboard }
            : new[] { $"{dashboard}?ref=feature%2Ffix", $"{dashboard}?ref={commit.Sha}" }));
    }

    [Test]
    public async Task Publish_connects_the_selected_hosted_remote_then_pushes_once()
    {
        var service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>(MockBehavior.Strict);
        var repository = HostedGitRepositoryServiceTests.Repository();
        var configured = GitRemoteUrl.WithHostedCredentials(new Uri(repository.Url), HostedGitRepositoryServiceTests.AccessToken);
        coordinator.Setup(x => x.SetRemoteAsync(configured, null, It.IsAny<CancellationToken>()))
            .Callback(() => service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new RemoteInfo("origin", repository.Url)]))
            .Returns(Task.CompletedTask);
        coordinator.Setup(x => x.PushAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteOpResult.Success());
        using var vm = CreateViewModel(service.Object, coordinator.Object);
        await vm.Initialization;
        vm.RequestRemoteConnectionAsync = async (context, apply, token) =>
        {
            Assert.That(context.Publish, Is.True);
            Assert.That(context.HasOrigin, Is.False);
            await apply(configured, token);
            return true;
        };

        await vm.PublishBranchAsync();

        coordinator.Verify(x => x.PushAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(vm.HostedRepositoryId.Value, Is.EqualTo(repository.Id));
    }

    [Test]
    public async Task Publish_cannot_replace_an_origin_added_since_the_last_refresh()
    {
        var service = CreateServiceMock();
        var coordinator = new Mock<IProjectVersionControlCoordinator>(MockBehavior.Strict);
        using var vm = CreateViewModel(service.Object, coordinator.Object);
        await vm.Initialization;
        string url = HostedGitRepositoryServiceTests.Repository().Url;
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new RemoteInfo("origin", url)]);
        vm.RequestRemoteConnectionAsync = (_, _, _) => throw new AssertionException("Unexpected connect prompt");

        await vm.PublishBranchAsync();

        Assert.That(vm.RemoteUrl.Value, Is.EqualTo(url));
        Assert.That(vm.StatusMessage.Value, Is.EqualTo(Strings.HostedGit_OriginAlreadyConfigured));
        coordinator.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Local_remote_and_history_are_ready_before_an_advertised_origin_lookup_finishes()
    {
        var repository = HostedGitRepositoryServiceTests.Repository() with
        {
            Url = $"https://git.example.invalid/api/v3/git/{HostedGitRepositoryServiceTests.RepositoryId}.git",
        };
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new DelegateHttpHandler(_ => reply.Task));
        await using BeutlApiApplication api = HostedGitRepositoryServiceTests.CreateApp(http);
        ApiTestAuthentication.SignIn(api);
        var context = new Mock<IEditorContext>();
        context.Setup(x => x.GetService(typeof(BeutlApiApplication))).Returns(api);
        var service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", repository.Url)]);
        using var source = CreateServiceSource(service.Object);
        using var vm = new VersionControlTabViewModel(Mock.Of<ToolTabExtension>(), context.Object, source, null, action => action());
        var recognized = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = vm.HostedRepositoryId.Subscribe(id =>
        {
            if (id is not null)
                recognized.TrySetResult(id);
        });

        try
        {
            await vm.Initialization.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(vm.RemoteUrl.Value, Is.EqualTo(repository.Url));
            Assert.That(vm.HostedRepositoryId.Value, Is.Null);
            reply.SetResult(HostedGitRepositoryServiceTests.Json(repository));
            Assert.That(await recognized.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(repository.Id));
        }
        finally
        {
            if (!reply.Task.IsCompleted)
                reply.TrySetResult(HostedGitRepositoryServiceTests.Json(repository));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Hosted_auth_failure_offers_reconnect_for_both_push_and_pull(bool push)
    {
        var repository = HostedGitRepositoryServiceTests.Repository();
        using var http = new HttpClient(new DelegateHttpHandler(request => request.Method == HttpMethod.Get
            ? HostedGitRepositoryServiceTests.Json(repository)
            : HostedGitRepositoryServiceTests.Json(HostedGitRepositoryServiceTests.Token(), System.Net.HttpStatusCode.Created)));
        await using BeutlApiApplication api = HostedGitRepositoryServiceTests.CreateApp(http);
        ApiTestAuthentication.SignIn(api);
        var notification = new Mock<Beutl.Services.INotificationService>();
        Beutl.Services.Notification? shown = null;
        notification.Setup(x => x.Show(It.IsAny<Beutl.Services.Notification>())).Callback<Beutl.Services.Notification>(n => shown = n);
        var context = new Mock<IEditorContext>();
        context.Setup(x => x.GetService(typeof(BeutlApiApplication))).Returns(api);
        context.Setup(x => x.GetService(typeof(Beutl.Services.INotificationService))).Returns(notification.Object);
        var service = CreateServiceMock();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", repository.Url)]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>(MockBehavior.Strict);
        var failure = new RemoteOpResult.AuthFailed("Authentication failed", "Sign in");
        if (push)
            coordinator.Setup(x => x.PushAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(failure);
        else
            coordinator.Setup(x => x.PullAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(failure);
        coordinator.Setup(x => x.SetRemoteAsync(
                It.Is<GitRemoteUrl>(remote => remote.Url == repository.Url && remote.HasCredentials
                    && remote.Username!.StartsWith("beutl-", StringComparison.Ordinal)),
                repository.Url, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        using var source = CreateServiceSource(service.Object);
        using var vm = new VersionControlTabViewModel(Mock.Of<ToolTabExtension>(), context.Object, source, coordinator.Object, action => action());
        await vm.Initialization;
        await (push ? vm.PushAsync() : vm.PullAsync());
        Assert.That(shown?.Message, Does.Contain(failure.Stderr));
        var action = shown?.Actions?.Single();
        Assert.That(action?.Text, Is.EqualTo(Strings.HostedGit_Reconnect));
        action!.Callback();
        await vm.ConfigureRemoteCompletion;
        coordinator.Verify(x => x.SetRemoteAsync(It.IsAny<GitRemoteUrl>(), repository.Url, It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(vm.StatusMessage.Value, Is.EqualTo(Strings.HostedGit_Reconnected));
    }

    [Test]
    public async Task Create_retry_reuses_the_creation_identifier_and_revokes_the_first_token()
    {
        var created = HostedGitRepositoryServiceTests.Repository();
        var ids = new List<string?>();
        int revocations = 0;
        using var http = new HttpClient(new DelegateHttpHandler(async request =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                revocations++;
                return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
            }
            if (request.RequestUri!.AbsolutePath == "/api/v3/repos")
            {
                using var input = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                ids.Add(input.RootElement.GetProperty("creationId").GetString());
                return HostedGitRepositoryServiceTests.Json(created, System.Net.HttpStatusCode.Created);
            }
            return HostedGitRepositoryServiceTests.Json(HostedGitRepositoryServiceTests.Token(), System.Net.HttpStatusCode.Created);
        }));
        await using BeutlApiApplication api = HostedGitRepositoryServiceTests.CreateApp(http);
        ApiTestAuthentication.SignIn(api);
        int setups = 0;
        using var vm = new ConnectRemoteDialogViewModel(api, new ConnectRemoteContext("Sample", false, "", true),
            [], (_, _) => ++setups == 1 ? Task.FromException(new GitCredentialStorageException()) : Task.CompletedTask,
            CancellationToken.None);

        Assert.That(await vm.ConnectAsync(), Is.False);
        Assert.That(await vm.ConnectAsync(), Is.True);
        Assert.That(ids, Has.Count.EqualTo(2));
        Assert.That(Guid.TryParse(ids[0], out _), Is.True);
        Assert.That(ids[1], Is.EqualTo(ids[0]));
        Assert.That(revocations, Is.EqualTo(1));
    }

    private static async Task WaitForCommandReadyAsync(AsyncReactiveCommand command)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!command.CanExecute())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail("The command did not become executable after the operation completed.");
            }

            await Task.Delay(10);
        }
    }

    // Stands in for the connect dialog: applies url, as its custom URL tab does, and reports the connection.
    private static Func<ConnectRemoteContext, Func<GitRemoteUrl, CancellationToken, Task>, CancellationToken, Task<bool>>
        ConnectTo(string url)
    {
        return async (_, apply, token) =>
        {
            await apply(GitRemoteUrl.Parse(url), token);
            return true;
        };
    }

    private static VersionControlTabViewModel CreateViewModel(
        IProjectVersionControlService service,
        IProjectVersionControlCoordinator? coordinator = null, Beutl.Services.INotificationService? notifications = null)
    {
        notifications ??= new Beutl.Services.NotificationService();
        return new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == notifications),
            CreateServiceSource(service),
            versionControlCoordinator: coordinator,
            action => action());
    }

    private static ReactivePropertySlim<IProjectVersionControlService?> CreateServiceSource(
        IProjectVersionControlService? service)
    {
        return new ReactivePropertySlim<IProjectVersionControlService?>(service);
    }

    // Two projects in one repository: the originating one lists the commit, the replacement does not.
    private static (Mock<IProjectVersionControlService> Originating, Mock<IProjectVersionControlService> Replacement)
        CreateSharedRepositoryServices(CommitInfo commit)
    {
        string repositoryRoot = Path.Combine(
            Path.GetTempPath(),
            "beutl-version-control-tab-shared-repository");
        Mock<IProjectVersionControlService> originatingService = CreateServiceMock();
        originatingService.SetupGet(x => x.Repository)
            .Returns(new RepositoryInfo(
                repositoryRoot,
                Path.Combine(repositoryRoot, "project-a")));
        originatingService.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        Mock<IProjectVersionControlService> replacementService = CreateServiceMock();
        replacementService.SetupGet(x => x.Repository)
            .Returns(new RepositoryInfo(
                repositoryRoot,
                Path.Combine(repositoryRoot, "project-b")));
        return (originatingService, replacementService);
    }

    private static Mock<IProjectVersionControlService> CreateServiceMock()
    {
        var service = new Mock<IProjectVersionControlService>();
        service.SetupGet(x => x.Repository)
            .Returns(new RepositoryInfo(
                Path.Combine(Path.GetTempPath(), "beutl-version-control-tab"),
                Path.Combine(Path.GetTempPath(), "beutl-version-control-tab")));
        service.Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitAvailability(
                GitAvailabilityState.Installed,
                "git",
                new Version(2, 50, 0),
                LfsInstalled: false));
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return service;
    }

    private static string GetPlatformInstallGuidance()
    {
        return OperatingSystem.IsWindows()
            ? Strings.VersionControl_InstallGitWindows
            : OperatingSystem.IsMacOS()
                ? Strings.VersionControl_InstallGitMacOS
                : Strings.VersionControl_InstallGitLinux;
    }

    private static CommitInfo CreateCommit(int index, SnapshotKind kind)
    {
        string sha = index.ToString("x40", System.Globalization.CultureInfo.InvariantCulture);
        return new CommitInfo(
            sha,
            sha[..7],
            $"commit {index}",
            "Beutl Test",
            new DateTimeOffset(2026, 1, 2, 3, index % 60, 0, TimeSpan.Zero),
            kind);
    }
}
