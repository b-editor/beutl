using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.Components.VersionControlTab;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab.Views;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using Moq;
using static Beutl.HeadlessUITests.GitTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class VersionControlTabViewTests
{
    [AvaloniaTest]
    public async Task Pull_progress_shows_transfer_percentages_and_disappears_when_canceled()
    {
        var started = new TaskCompletionSource<IProgress<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PullAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .Returns<IProgress<string>, CancellationToken>(async (progress, cancellationToken) =>
            {
                started.SetResult(progress);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new RemoteOpResult.Success();
            });
        using MockedVersionControlTab tab = await MockedVersionControlTab.CreateAsync(
            Path.GetTempPath(),
            [new CommitInfo("0123456789abcdef", "0123456", "Update project", "Editor", DateTimeOffset.UtcNow, SnapshotKind.Manual)],
            [],
            string.Empty,
            status: new WorkspaceStatus("main", 0, 2, [], false),
            coordinator: coordinator.Object,
            remote: new RemoteInfo("origin", "https://example.invalid/project.git"));
        var view = new VersionControlTabView { DataContext = tab.ViewModel };
        var window = new Window { Content = view, Width = 380, Height = 460, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var bar = view.FindControl<ProgressBar>("RemoteProgressBar")!;
            var label = view.FindControl<TextBlock>("RemoteProgressText")!;
            Assert.That(bar.IsEffectivelyVisible, Is.False);

            tab.ViewModel.PullCommand.Execute();
            IProgress<string> progress = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(bar.IsEffectivelyVisible, Is.True);
                Assert.That(bar.IsIndeterminate, Is.True);
                Assert.That(label.Text, Is.EqualTo(Strings.VersionControl_Pulling));
            });
            if (HeadlessCapture.IsRequested)
            {
                // Let the indeterminate indicator move into the visible part of the track.
                await Task.Delay(250);
                HeadlessTestHelpers.Render();
                HeadlessCapture.SaveIfRequested(window, nameof(VersionControlTabViewTests), "pull-connecting");
            }

            progress.Report("remote: Receiving objects:  64% (64/100)");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(bar.IsIndeterminate, Is.False);
                Assert.That(bar.Value, Is.EqualTo(64));
                Assert.That(label.Text, Is.EqualTo("Receiving objects"));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(VersionControlTabViewTests), "pull-receiving");

            progress.Report(Strings.VersionControl_FetchingLfs);
            Assert.That(bar.IsIndeterminate, Is.True);
            progress.Report("Downloading LFS objects: 50% (1/2), 12 MB | 4 MB/s");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(bar.IsIndeterminate, Is.False);
                Assert.That(bar.Value, Is.EqualTo(50));
                Assert.That(label.Text, Is.EqualTo("Downloading LFS objects · 12 MB | 4 MB/s"));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(VersionControlTabViewTests), "pull-downloading-lfs");

            tab.ViewModel.CancelRemoteOperationCommand.Execute();
            await tab.ViewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
            HeadlessTestHelpers.Render();
            Assert.That(bar.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Delete_unused_lfs_files_menu_item_runs_the_prune_command()
    {
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PruneLfsFilesAsync(
                It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LfsPruneResult(2));
        coordinator.Setup(x => x.PurgeUnusedLfsFilesFromRemoteAsync(
                It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using MockedVersionControlTab tab = await MockedVersionControlTab.CreateAsync(
            Path.GetTempPath(),
            [new CommitInfo("0123456789abcdef", "0123456", "Update project", "Editor", DateTimeOffset.UtcNow, SnapshotKind.Manual)],
            [],
            string.Empty,
            status: new WorkspaceStatus("main", 0, 0, [], false),
            coordinator: coordinator.Object,
            remote: new RemoteInfo("origin", "https://example.invalid/project.git"),
            lfsInstalled: true);
        var view = new VersionControlTabView { DataContext = tab.ViewModel };
        var window = new Window { Content = view, Width = 420, Height = 560 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var primaryAction =
                view.FindControl<SplitButton>("PrimaryActionSplitButton")!;
            var flyout = (FAMenuFlyout)primaryAction.Flyout!;
            flyout.ShowAt(primaryAction);
            HeadlessTestHelpers.Render();
            FAMenuFlyoutItem item = flyout.Items.OfType<FAMenuFlyoutItem>()
                .Single(candidate => candidate.Name == "DeleteUnusedLfsFilesMenuItem");
            Assert.Multiple(() =>
            {
                Assert.That(item.IsVisible, Is.True);
                Assert.That(item.Command, Is.SameAs(tab.ViewModel.DeleteUnusedLfsFilesCommand));
                Assert.That(item.IsEnabled, Is.True);
            });
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlTabViewTests),
                "delete-unused-lfs-menu");

            item.Command!.Execute(null);
            await WaitUntilAsync(() => tab.ViewModel.StatusMessage.Value == string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_UnusedLfsFilesDeletedFormat,
                2));

            FAMenuFlyoutItem remoteItem = flyout.Items.OfType<FAMenuFlyoutItem>()
                .Single(candidate => candidate.Name == "CompactHistoryMenuItem");
            Assert.Multiple(() =>
            {
                Assert.That(remoteItem.IsVisible, Is.True);
                Assert.That(
                    remoteItem.Command,
                    Is.SameAs(tab.ViewModel.DeleteUnusedLfsFilesFromRemoteCommand));
                Assert.That(remoteItem.Text, Is.EqualTo(Strings.VersionControl_CompactHistory));
                Assert.That(remoteItem.IsEnabled, Is.True);
            });
            remoteItem.Command!.Execute(null);
            await WaitUntilAsync(() => coordinator.Invocations.Any(invocation =>
                invocation.Method.Name == nameof(IProjectVersionControlCoordinator.PurgeUnusedLfsFilesFromRemoteAsync)));

            flyout.Hide();
            tab.ViewModel.IsLfsMaintenanceRunning.Value = true;
            tab.ViewModel.LfsMaintenanceMessage.Value = Strings.VersionControl_DeletingUnusedLfsFiles;
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlTabViewTests),
                "local-lfs-cleanup-progress");
            tab.ViewModel.LfsMaintenanceMessage.Value = Strings.VersionControl_PurgingLfsHistory;
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlTabViewTests),
                "history-compaction-progress");
            tab.ViewModel.IsLfsMaintenanceRunning.Value = false;
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Lfs_purge_confirmation_lists_paths_and_the_host_retention_caveat()
    {
        var preview = new LfsPurgePreview(
            ["first.png", "second.png"],
            2,
            1536,
            [],
            [new LfsPurgePushTarget("refs/remotes/origin/main", "refs/heads/main", "0123456789abcdef")]);

        FAContentDialog dialog = VersionControlConfirmationDialog.CreateHistoryCompaction(preview);
        var window = new Window { Width = 560, Height = 780 };
        try
        {
            window.Show();
            Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
            HeadlessTestHelpers.Render();
            string text = string.Join(
                "\n",
                dialog.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(block => block.Text));
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("first.png"));
                Assert.That(text, Does.Contain("second.png"));
                Assert.That(
                    text,
                    Does.Contain(Strings.VersionControl_LfsPurgeHostRetentionNotice));
                Assert.That(
                    text,
                    Does.Contain(Strings.VersionControl_CompactHistoryWarning));
                Assert.That(
                    text,
                    Does.Contain(Strings.VersionControl_CompactHistoryTitle));
            });
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlTabViewTests),
                "history-compaction-confirmation");

            dialog.Hide();
            await shown;

            LfsPurgePreview manyPaths = preview with
            {
                Paths = Enumerable.Range(1, 9)
                    .Select(index => $"media/clip-{index}.png")
                    .ToArray(),
            };
            FAContentDialog overflowDialog =
                VersionControlConfirmationDialog.CreateHistoryCompaction(manyPaths);
            Task<FAContentDialogResult> overflowShown = overflowDialog.ShowAsync(window);
            HeadlessTestHelpers.Render();
            string overflowText = string.Join(
                "\n",
                overflowDialog.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(block => block.Text));
            Assert.That(
                overflowText,
                Does.Contain(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_CompactHistoryMorePathsFormat,
                    3)));
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlTabViewTests),
                "history-compaction-confirmation-many-paths");
            overflowDialog.Hide();
            await overflowShown;
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Local_lfs_cleanup_confirmation_explains_what_is_kept()
    {
        FAContentDialog dialog = VersionControlConfirmationDialog.CreateLocalLfsCleanup();
        var window = new Window { Width = 560, Height = 420 };
        try
        {
            window.Show();
            Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
            HeadlessTestHelpers.Render();
            string text = string.Join(
                "\n",
                dialog.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(block => block.Text));
            Assert.Multiple(() =>
            {
                Assert.That(
                    text,
                    Does.Contain(Strings.VersionControl_LocalLfsCleanupSummary));
                Assert.That(
                    text,
                    Does.Contain(Strings.VersionControl_LocalLfsCleanupRetention));
                Assert.That(
                    dialog.PrimaryButtonText,
                    Is.EqualTo(Strings.VersionControl_LocalLfsCleanupAction));
            });
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlTabViewTests),
                "local-lfs-cleanup-confirmation");

            dialog.Hide();
            await shown;
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Rewritten_upstream_confirmation_offers_reset_and_keep()
    {
        var window = new Window { Width = 560, Height = 520 };
        try
        {
            window.Show();
            var rewritten = new RemoteOpResult.HistoryRewritten(
                "refs/heads/main",
                "0123456789abcdef",
                "refs/remotes/origin/main",
                "fedcba9876543210",
                "0123456789abcdef");
            FAContentDialog dialog =
                VersionControlConfirmationDialog.CreateRewrittenUpstream(rewritten);
            Task<FAContentDialogResult> confirmation = dialog.ShowAsync(window);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(
                    dialog.PrimaryButtonText,
                    Is.EqualTo(Strings.VersionControl_ResetToRewrittenRemote));
                Assert.That(
                    dialog.CloseButtonText,
                    Is.EqualTo(Strings.VersionControl_KeepThisCopy));
            });
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlTabViewTests),
                "rewritten-history-confirmation");

            dialog.Hide();
            Assert.That(await confirmation, Is.EqualTo(FAContentDialogResult.None));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Remote_LFS_purge_rewrites_history_and_reopens_the_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: true);
        Project project = await git.CreateProjectAsync(
            "version-control-remote-lfs-purge",
            "remote-lfs-purge");
        GitAvailability availability = await TestShell.VersionControl.GetAvailabilityAsync();
        if (!availability.LfsInstalled)
        {
            Assert.Ignore("Git LFS is not installed.");
        }

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string remoteRoot = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "version-control-remote-lfs-purge.git");
        await GitTestSupport.RunGitAsync(
            git.GitPath,
            BeutlHomeIsolation.CurrentHome!,
            "init",
            "--bare",
            remoteRoot);
        await GitTestSupport.RunGitAsync(
            git.GitPath,
            projectRoot,
            "remote",
            "add",
            "origin",
            remoteRoot);
        await File.WriteAllBytesAsync(
            Path.Combine(projectRoot, "keep.png"),
            [1, 2, 3, 4]);
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "add", "--", "keep.png");
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "commit", "-m", "keep media");
        await File.WriteAllBytesAsync(
            Path.Combine(projectRoot, "removed.png"),
            [5, 6, 7, 8]);
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "add", "--", "removed.png");
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "commit", "-m", "removed media");
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "push", "origin", "main");
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "rm", "--", "removed.png");
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "commit", "-m", "remove media");
        await GitTestSupport.RunGitAsync(git.GitPath, projectRoot, "push", "origin", "main");

        Func<LfsPurgePreview, CancellationToken, Task<bool>> previousConfirmation =
            TestShell.VersionControl.ConfirmLfsPurgeAsync;
        TestShell.VersionControl.ConfirmLfsPurgeAsync = (_, _) => Task.FromResult(true);
        try
        {
            bool purged = await TestShell.VersionControl.PurgeUnusedLfsFilesFromRemoteAsync(
                null,
                CancellationToken.None);
            Assert.That(purged, Is.True);
        }
        finally
        {
            TestShell.VersionControl.ConfirmLfsPurgeAsync = previousConfirmation;
        }

        string history = await GitTestSupport.RunGitAsync(
            git.GitPath,
            projectRoot,
            "log",
            "--all",
            "--oneline",
            "--",
            "removed.png");
        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
            Assert.That(history, Is.Empty);
        });
        string remoteTree = await GitTestSupport.RunGitAsync(
            git.GitPath,
            remoteRoot,
            "ls-tree",
            "-r",
            "--name-only",
            "refs/heads/main");
        Assert.Multiple(() =>
        {
            Assert.That(remoteTree, Does.Not.Contain("removed.png"));
            Assert.That(remoteTree, Does.Contain("keep.png"));
        });
    }

    [AvaloniaTest]
    public async Task Title_bar_branch_widget_is_hidden_until_a_tracked_project_is_ready()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 420, Height = 120 };
        try
        {
            TitleBarBranchViewModel viewModel =
                TestShell.MainViewModel.TitleBarBranch;
            var view = new TitleBarBranchView { DataContext = viewModel };
            window.Content = view;
            window.Show();
            await viewModel.Initialization;
            HeadlessTestHelpers.Render();

            Assert.That(view.IsVisible, Is.False);

            await git.CreateProjectAsync("title-bar-branch-widget", "title-bar-branch-widget");
            await WaitUntilAsync(() => viewModel.IsVisible.Value);

            TestShell.VersionControl.ConfirmSwitchBranchAsync =
                static (_, _) => Task.FromResult(true);
            bool branchCreated = await TestShell.VersionControl.CreateBranchAsync(
                "feature",
                CancellationToken.None);
            Assert.That(branchCreated, Is.True);
            await WaitUntilAsync(() =>
                viewModel.IsVisible.Value
                && viewModel.DisplayText.Value.StartsWith(
                    "feature",
                    StringComparison.Ordinal));
            HeadlessTestHelpers.Render();

            Button branchButton =
                view.FindControl<Button>("TitleBarBranchButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(view.IsVisible, Is.True);
                Assert.That(branchButton.IsVisible, Is.True);
                Assert.That(branchButton.Bounds.Width, Is.GreaterThan(32));
                Assert.That(viewModel.DisplayText.Value, Does.StartWith("feature"));
            });

            IProjectVersionControlService service =
                TestShell.VersionControl.CurrentService!;
            await RunGitAsync(
                git.GitPath,
                service.Repository!.RepoRoot,
                "branch",
                "flyout-refresh");

            branchButton.Flyout!.ShowAt(branchButton);
            await WaitUntilAsync(() => viewModel.Branches.Count == 3);
            HeadlessTestHelpers.Render();

            ItemsControl branchList =
                view.FindControl<ItemsControl>("BranchList")!;
            int currentIndex = viewModel.Branches
                .Select((branch, index) => (branch, index))
                .Single(item => item.branch.IsCurrent)
                .index;
            Control currentContainer =
                (Control)branchList.ContainerFromIndex(currentIndex)!;
            FluentIcon currentMark = currentContainer
                .GetVisualDescendants()
                .OfType<FluentIcon>()
                .Single(icon => icon.Name == "CurrentBranchMark");

            Assert.Multiple(() =>
            {
                Assert.That(branchList.Items, Has.Count.EqualTo(3));
                Assert.That(
                    viewModel.Branches.Select(branch => branch.Name),
                    Does.Contain("feature"));
                Assert.That(
                    viewModel.Branches.Select(branch => branch.Name),
                    Does.Contain("flyout-refresh"));
                Assert.That(currentMark.Icon.ToString(), Is.EqualTo("Checkmark"));
                Assert.That(currentMark.IsVisible, Is.True);
            });

            await RunGitAsync(git.GitPath, service.Repository!.RepoRoot, "branch", "created-while-open");
            await WaitUntilAsync(() => viewModel.Branches.Any(branch => branch.Name == "created-while-open"));
            Assert.That(branchButton.Flyout.IsOpen, Is.True);
            await RunGitAsync(git.GitPath, service.Repository!.RepoRoot, "branch", "-d", "created-while-open");
            await WaitUntilAsync(() => viewModel.Branches.All(branch => branch.Name != "created-while-open"));
            Assert.That(branchButton.Flyout.IsOpen, Is.True);

            Task<string?> branchNameTask = viewModel.RequestNewBranchNameAsync();
            HeadlessTestHelpers.Render();

            VersionControlPickerFlyout branchPrompt = view.PromptFlyout;
            Button acceptButton = GetPickerButton(branchPrompt, "AcceptButton");
            Assert.Multiple(() =>
            {
                Assert.That(branchButton.Flyout.IsOpen, Is.False);
                Assert.That(branchPrompt.IsOpen, Is.True);
                Assert.That(branchPrompt.Target, Is.SameAs(branchButton));
                Assert.That(branchPrompt.Presenter, Is.TypeOf<FAPickerFlyoutPresenter>());
                Assert.That(branchPrompt.Presenter!.Width, Is.EqualTo(320));
                Assert.That(branchPrompt.Presenter.Padding, Is.EqualTo(new Thickness(8, 4)));
                Assert.That(
                    branchPrompt.TitleTextBlock.Text,
                    Is.EqualTo(Strings.VersionControl_NewBranch));
                Assert.That(
                    branchPrompt.PrimaryTextBox.PlaceholderText,
                    Is.EqualTo(Strings.VersionControl_BranchName));
                Assert.That(branchPrompt.PrimaryTextBox.Text, Is.Null);
                Assert.That(branchPrompt.MessageTextBlock.IsVisible, Is.False);
            });

            acceptButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Multiple(() =>
            {
                Assert.That(branchPrompt.IsOpen, Is.True);
                Assert.That(branchNameTask.IsCompleted, Is.False);
            });

            branchPrompt.PrimaryTextBox.Text = "headless-branch";
            acceptButton.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            string? requestedBranchName = await branchNameTask;

            Assert.Multiple(() =>
            {
                Assert.That(requestedBranchName, Is.EqualTo("headless-branch"));
                Assert.That(branchPrompt.IsOpen, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Title_bar_branch_handlers_surface_async_failures_as_notifications()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 420, Height = 120 };
        string? gitDirectory = null;
        string? disabledGitDirectory = null;

        try
        {
            await git.CreateProjectAsync(
                "title-bar-branch-handler-errors",
                "title-bar-branch-handler-errors");

            TitleBarBranchViewModel viewModel =
                TestShell.MainViewModel.TitleBarBranch;
            var view = new TitleBarBranchView { DataContext = viewModel };
            window.Content = view;
            window.Show();
            await WaitUntilAsync(() => viewModel.IsVisible.Value);

            IProjectVersionControlService service =
                TestShell.VersionControl.CurrentService!;
            gitDirectory = Path.Combine(service.Repository!.RepoRoot, ".git");
            disabledGitDirectory = Path.Combine(
                service.Repository.RepoRoot,
                ".git-disabled-for-handler-test");
            Directory.Move(gitDirectory, disabledGitDirectory);
            using var notifications = new NotificationCapture(TestShell.Notifications);

            await view.HandleBranchFlyoutOpeningAsync();
            using var invalidBranch = new TitleBarBranchItemViewModel(
                new BranchInfo(string.Empty, false),
                viewModel.IsBusy);
            var invalidBranchButton = new Button { DataContext = invalidBranch };
            await view.HandleBranchClickAsync(invalidBranchButton);

            Assert.Multiple(() =>
            {
                Assert.That(notifications.All, Has.Count.EqualTo(2));
                Assert.That(
                    notifications.All.All(notification =>
                        notification.Type == NotificationType.Error),
                    Is.True);
            });
        }
        finally
        {
            if (gitDirectory is not null
                && disabledGitDirectory is not null
                && Directory.Exists(disabledGitDirectory)
                && !Directory.Exists(gitDirectory))
            {
                Directory.Move(disabledGitDirectory, gitDirectory);
            }

            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Restored_tab_observes_the_service_published_after_view_creation()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 900, Height = 700 };
        try
        {
            Project project = await git.CreateProjectAsync(
                "version-control-tab-startup-race",
                "tracked-before-tab");

            IProjectVersionControlService readyService =
                TestShell.VersionControl.CurrentService!;
            TestShell.Editor.ActiveWorkspace.Value.PublishProjectVersionControlService(null);
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            IEditorContext editorContext =
                TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.That(
                VersionControlTabExtension.Instance.TryCreateContext(
                    editorContext,
                    out IToolContext? context),
                Is.True);
            using var viewModel = (VersionControlTabViewModel)context!;
            var view = new VersionControlTabView { DataContext = viewModel };
            window.Content = view;
            window.Show();
            await viewModel.Initialization;
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsTracked.Value, Is.False);
                Assert.That(
                    view.FindControl<EmptyState>("UntrackedProjectPanel")!.IsVisible,
                    Is.True);
            });

            TestShell.Editor.ActiveWorkspace.Value.PublishProjectVersionControlService(readyService);
            await WaitUntilAsync(
                () => viewModel.IsTracked.Value && viewModel.Commits.Count > 0);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(window.Content, Is.SameAs(view));
                Assert.That(viewModel.IsTracked.Value, Is.True);
                Assert.That(viewModel.Commits, Is.Not.Empty);
                Assert.That(
                    view.FindControl<EmptyState>("UntrackedProjectPanel")!.IsVisible,
                    Is.False);
                Assert.That(
                    view.FindControl<Grid>("WideLayoutRoot")!.IsVisible,
                    Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Adaptive_layout_supports_onboarding_wide_and_narrow_drill_down()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 900, Height = 700 };
        // The tab runs the main window's EnableVersionControl command, which a recorder stands in for.
        Func<ContextCommandManager?>? previousManager = AppHelper.GetContextCommandManager;
        var manager = new ContextCommandManager(new ContextCommandSettingsStore(new JsonObject(), persist: false));
        manager.Register(new EnableVersionControlExtension());
        AppHelper.GetContextCommandManager = () => manager;
        AppHelper.OverrideTopLevel = window;
        try
        {
            Project project = await git.CreateProjectAsync(
                "version-control-tab-view",
                "untracked",
                initialize: false);
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            IEditorContext editorContext = TestShell.Editor.SelectedTabItem.Value!.Context.Value;

            Assert.That(
                VersionControlTabExtension.Instance.TryCreateContext(
                    editorContext,
                    out IToolContext? context),
                Is.True);
            using var viewModel = (VersionControlTabViewModel)context!;
            var view = new VersionControlTabView { DataContext = viewModel };
            var recorder = new EnableRecorder();
            window.DataContext = recorder;
            window.Content = view;

            await viewModel.Initialization;
            window.Show();
            HeadlessTestHelpers.Render();

            Button enableButton = view.FindControl<Button>("EnableVersionControlButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(
                    view.FindControl<EmptyState>("UntrackedProjectPanel")!.IsVisible,
                    Is.True);
                Assert.That(enableButton.IsVisible, Is.True);
                Assert.That(
                    view.FindControl<HyperlinkButton>("DownloadGitButton")!.IsVisible,
                    Is.False);
            });

            enableButton.Command!.Execute(null);
            await Task.Yield();
            HeadlessTestHelpers.Settle();
            Assert.That(recorder.Runs, Is.EqualTo(1));

            bool initialized = await GitTestSupport.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!,
                _ => Task.FromResult<GitIdentity?>(new GitIdentity(
                    "Beutl Headless Test",
                    "headless@example.invalid")));
            Assert.That(initialized, Is.True);
            await WaitUntilAsync(
                () => viewModel.IsTracked.Value && viewModel.Commits.Count > 0);
            await viewModel.Initialization;
            await WaitUntilAsync(
                () => !viewModel.IsLoading.Value && viewModel.Commits.Count > 0);
            IProjectVersionControlService trackedService =
                TestShell.VersionControl.CurrentService!;
            string requestedSha = (await trackedService.GetHistoryAsync(
                    0,
                    1,
                    CancellationToken.None))
                .Single()
                .Sha;

            SplitButton primaryAction =
                view.FindControl<SplitButton>("PrimaryActionSplitButton")!;
            TextBox commitMessageTextBox =
                view.FindControl<TextBox>("CommitMessageTextBox")!;
            Grid commitComposer =
                view.FindControl<Grid>("CommitComposer")!;
            var primaryActionFlyout = (FAMenuFlyout)primaryAction.Flyout!;
            Assert.Multiple(() =>
            {
                Assert.That(
                    primaryAction.Content,
                    Is.EqualTo(Strings.VersionControl_PublishBranch));
                Assert.That(primaryAction.IsEnabled, Is.True);
                Assert.That(commitMessageTextBox.AcceptsReturn, Is.True);
                Assert.That(commitMessageTextBox.MinLines, Is.EqualTo(1));
                Assert.That(commitMessageTextBox.MaxLines, Is.EqualTo(4));
                Assert.That(commitMessageTextBox.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
                Assert.That(commitComposer.Parent, Is.TypeOf<Grid>());
                Assert.That(primaryActionFlyout.Placement.ToString(), Is.EqualTo("Pointer"));
            });

            primaryActionFlyout.ShowAt(primaryAction);
            HeadlessTestHelpers.Render();
            FAMenuFlyoutItem[] items = primaryActionFlyout.Items.OfType<FAMenuFlyoutItem>().ToArray();
            FAMenuFlyoutItem openOnWeb = items.Single(item => item.Text == Strings.HostedGit_OpenOnWeb);
            FAMenuFlyoutItem cancel = items.Single(item => item.Name == "CancelRemoteOperationMenuItem");
            Assert.Multiple(() =>
            {
                Assert.That(openOnWeb.IsVisible, Is.False);
                Assert.That(cancel.IsVisible, Is.False);
            });
            primaryActionFlyout.Hide();

            VersionControlPickerFlyout tabPrompt = view.PromptFlyout;
            CommitInfo selectedCommitInfo = viewModel.Commits[0].Commit;
            Task<string?> branchNameTask =
                viewModel.RequestBranchNameAsync(selectedCommitInfo);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(tabPrompt.IsOpen, Is.True);
                Assert.That(
                    tabPrompt.TitleTextBlock.Text,
                    Is.EqualTo(Strings.VersionControl_CreateBranchTitle));
                Assert.That(
                    tabPrompt.PrimaryTextBox.Text,
                    Is.EqualTo($"restore-{selectedCommitInfo.ShortSha}"));
                Assert.That(tabPrompt.MessageTextBlock.IsVisible, Is.False);
            });

            Button dismissButton = GetPickerButton(tabPrompt, "DismissButton");
            dismissButton.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Assert.That(await branchNameTask, Is.Null);

            string longWarning = string.Concat(
                Enumerable.Repeat("LongWarningText", 20));
            Task<bool> confirmationTask = tabPrompt.ShowConfirmationAsync(
                primaryAction,
                Strings.VersionControl_Pull,
                longWarning);
            HeadlessTestHelpers.Render();
            FAPickerFlyoutPresenter presenter = tabPrompt.Presenter!;
            ScrollViewer presenterScrollViewer = presenter
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .Single(scrollViewer => scrollViewer.Name == "ScrollViewer");
            Assert.Multiple(() =>
            {
                Assert.That(tabPrompt.IsOpen, Is.True);
                Assert.That(tabPrompt.MessageTextBlock.IsVisible, Is.True);
                Assert.That(
                    tabPrompt.MessageTextBlock.Text,
                    Is.EqualTo(longWarning));
                Assert.That(
                    tabPrompt.TitleTextBlock.TextWrapping,
                    Is.EqualTo(TextWrapping.Wrap));
                Assert.That(
                    tabPrompt.MessageTextBlock.TextWrapping,
                    Is.EqualTo(TextWrapping.Wrap));
                Assert.That(
                    tabPrompt.MessageTextBlock.Bounds.Width,
                    Is.LessThanOrEqualTo(304));
                Assert.That(
                    tabPrompt.MessageTextBlock.Bounds.Height,
                    Is.GreaterThan(30));
                Assert.That(
                    ScrollViewer.GetHorizontalScrollBarVisibility(presenter),
                    Is.EqualTo(ScrollBarVisibility.Disabled));
                Assert.That(
                    presenterScrollViewer.Extent.Width,
                    Is.LessThanOrEqualTo(presenterScrollViewer.Viewport.Width));
                Assert.That(tabPrompt.PrimaryTextBox.IsVisible, Is.False);
                Assert.That(tabPrompt.SecondaryTextBox.IsVisible, Is.False);
            });
            GetPickerButton(tabPrompt, "AcceptButton")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(await confirmationTask, Is.True);

            Task<VersionControlIdentityInput?> identityTask =
                tabPrompt.ShowIdentityAsync(
                    primaryAction,
                    Strings.VersionControl_IdentityTitle,
                    Strings.VersionControl_IdentityName,
                    Strings.VersionControl_IdentityEmail,
                    "Headless User",
                    "headless@example.invalid",
                    CancellationToken.None);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(
                    tabPrompt.PrimaryLabelTextBlock.Text,
                    Is.EqualTo(Strings.VersionControl_IdentityName));
                Assert.That(
                    tabPrompt.SecondaryLabelTextBlock.Text,
                    Is.EqualTo(Strings.VersionControl_IdentityEmail));
                Assert.That(tabPrompt.PrimaryTextBox.Text, Is.EqualTo("Headless User"));
                Assert.That(
                    tabPrompt.SecondaryTextBox.Text,
                    Is.EqualTo("headless@example.invalid"));
            });
            GetPickerButton(tabPrompt, "AcceptButton")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(
                await identityTask,
                Is.EqualTo(
                    new VersionControlIdentityInput(
                        "Headless User",
                        "headless@example.invalid")));

            Notification notification;
            using (var notificationHandler = new NotificationCapture(TestShell.Notifications))
            {
                await viewModel.ShowRemoteResultAsync(new RemoteOpResult.Offline(string.Empty));
                notification = notificationHandler.All.Single();
            }

            Assert.Multiple(() =>
            {
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
                Assert.That(
                    notification.Title,
                    Is.EqualTo(Strings.VersionControl_ErrorTitle));
                Assert.That(
                    notification.Message,
                    Is.EqualTo(Strings.VersionControl_Offline));
                Assert.That(tabPrompt.IsOpen, Is.False);
            });

            Grid wideLayout = view.FindControl<Grid>("WideLayoutRoot")!;
            var narrowLayout = view.FindControl<DrillDownPanel>("NarrowLayoutRoot")!;
            UserControl wideHistory =
                view.FindControl<UserControl>("WideHistoryView")!;
            UserControl narrowHistory =
                view.FindControl<UserControl>("NarrowHistoryRoot")!;
            UserControl wideChanges =
                view.FindControl<UserControl>("WideChangesView")!;
            UserControl narrowChanges =
                view.FindControl<UserControl>("NarrowChangesView")!;
            UserControl detailHeader =
                view.FindControl<UserControl>("NarrowDetailHeader")!;

            Assert.Multiple(() =>
            {
                Assert.That(view.IsNarrowLayout, Is.False);
                Assert.That(wideLayout.IsVisible, Is.True);
                Assert.That(narrowLayout.IsVisible, Is.False);
                Assert.That(
                    wideHistory.FindControl<TextBlock>("HistoryEmptyHint")!.Text,
                    Is.EqualTo(
                        narrowHistory.FindControl<TextBlock>("HistoryEmptyHint")!.Text));
                Assert.That(
                    wideChanges.FindControl<TextBlock>("ChangedFilesEmptyHint")!.Text,
                    Is.EqualTo(
                        narrowChanges.FindControl<TextBlock>("ChangedFilesEmptyHint")!.Text));
            });

            window.Width = 500;
            HeadlessTestHelpers.Render();

            Grid narrowDetail = view.FindControl<Grid>("NarrowDetailRoot")!;
            Assert.Multiple(() =>
            {
                Assert.That(view.IsNarrowLayout, Is.True);
                Assert.That(wideLayout.IsVisible, Is.False);
                Assert.That(narrowLayout.IsVisible, Is.True);
                Assert.That(narrowHistory.IsVisible, Is.True);
                Assert.That(narrowDetail.IsVisible, Is.False);
            });

            ListBox commitList = narrowHistory.FindControl<ListBox>("CommitList")!;
            ListBox wideCommitList = wideHistory.FindControl<ListBox>("CommitList")!;
            // Whether the history was still in view when the details came in.
            bool? pushed = null;
            narrowDetail.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.IsVisibleProperty && e.GetNewValue<bool>())
                    pushed ??= narrowHistory.IsVisible;
            };

            ListBox changeList = narrowChanges.FindControl<VersionChangeListView>("CommitChangeList")!
                .FindControl<ListBox>("ChangeList")!;
            VersionChangeFileRowViewModel? changedFile = null;
            ListBoxItem? changedFileItem = null;
            await WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                VersionControlCommitViewModel? currentCommit = viewModel.Commits
                    .FirstOrDefault(commit => string.Equals(
                        commit.Commit.Sha,
                        requestedSha,
                        StringComparison.Ordinal));
                if (currentCommit is null)
                {
                    return false;
                }

                if (!ReferenceEquals(commitList.SelectedItem, currentCommit))
                {
                    commitList.SelectedItem = currentCommit;
                    return false;
                }

                // The first version of a project adds its files, which the list shows under "Other files".
                if (!viewModel.ShowingDetail.Value
                    || !ReferenceEquals(viewModel.SelectedCommit.Value, currentCommit)
                    || viewModel.CommitChanges.IsComputing.Value
                    || viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>().FirstOrDefault()
                        is not { } currentFile
                    || changeList.ContainerFromItem(currentFile) is not ListBoxItem currentItem
                    || !ReferenceEquals(commitList.SelectedItem, currentCommit)
                    || !ReferenceEquals(wideCommitList.SelectedItem, currentCommit))
                {
                    return false;
                }

                changedFile = currentFile;
                changedFileItem = currentItem;
                return true;
            });
            await DrillDownPanelTests.UntilSettled(narrowLayout);
            TextBlock changePathText = changedFileItem!
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(textBlock => textBlock.Text == changedFile!.Path);
            TabStrip modeStrip = narrowChanges.FindControl<TabStrip>("CommitChangesModeStrip")!;
            Button restoreButton =
                narrowChanges.FindControl<Button>("RestoreButton")!;
            Button restoreToNewBranchButton =
                narrowChanges.FindControl<Button>("RestoreToNewBranchButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(narrowHistory.IsVisible, Is.False);
                Assert.That(narrowDetail.IsVisible, Is.True);
                Assert.That(pushed, Is.True, "The details took the history's place at once.");
                Assert.That(
                    viewModel.SelectedCommit.Value?.Commit.Sha,
                    Is.EqualTo(requestedSha));
                Assert.That(
                    wideCommitList.SelectedItem,
                    Is.SameAs(viewModel.SelectedCommit.Value));
                Assert.That(wideHistory.Margin, Is.EqualTo(default(Thickness)));
                Assert.That(wideChanges.Margin, Is.EqualTo(default(Thickness)));
                Assert.That(narrowHistory.Margin, Is.EqualTo(default(Thickness)));
                Assert.That(narrowChanges.Margin, Is.EqualTo(default(Thickness)));
                Assert.That(commitList.Padding, Is.EqualTo(new Thickness(8)));
                Assert.That(modeStrip.IsEffectivelyVisible, Is.True);
                Assert.That(modeStrip.SelectedIndex, Is.Zero);
                Assert.That(changedFile!.StatusText, Is.EqualTo("A"));
                Assert.That(changePathText.IsEffectivelyVisible, Is.True);
                Assert.That(
                    narrowChanges.FindControl<WrapPanel>("SelectedCommitActionBar")!.IsVisible,
                    Is.True);
                Assert.That(restoreButton.Command, Is.Null);
                Assert.That(restoreButton.IsEffectivelyEnabled, Is.True);
                Assert.That(restoreToNewBranchButton.Command, Is.Null);
                Assert.That(restoreToNewBranchButton.IsEffectivelyEnabled, Is.True);
                Assert.That(
                    detailHeader.FindControl<Button>("BackButton")!.IsVisible,
                    Is.True);
            });

            detailHeader.FindControl<Button>("BackButton")!.Command!.Execute(null);
            Assert.That((narrowHistory.IsVisible, narrowDetail.IsVisible), Is.EqualTo((true, true)),
                "The history took the details' place at once.");
            await DrillDownPanelTests.UntilSettled(narrowLayout);
            HeadlessTestHelpers.Render();
            await WaitUntilAsync(() =>
                viewModel.SelectedCommit.Value is { } currentCommit
                && string.Equals(
                    currentCommit.Commit.Sha,
                    requestedSha,
                    StringComparison.Ordinal)
                && ReferenceEquals(commitList.SelectedItem, currentCommit));

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.ShowingDetail.Value, Is.False);
                Assert.That(narrowHistory.IsVisible, Is.True);
                Assert.That(narrowDetail.IsVisible, Is.False);
                Assert.That(
                    viewModel.SelectedCommit.Value?.Commit.Sha,
                    Is.EqualTo(requestedSha));
                Assert.That(
                    commitList.SelectedItem,
                    Is.SameAs(viewModel.SelectedCommit.Value));
            });

            var selectedItem = (ListBoxItem)commitList.ContainerFromIndex(0)!;
            Point selectedItemCenter = selectedItem.TranslatePoint(
                new Point(
                    selectedItem.Bounds.Width / 2,
                    selectedItem.Bounds.Height / 2),
                window)!.Value;
            window.MouseDown(selectedItemCenter, MouseButton.Left);
            window.MouseUp(selectedItemCenter, MouseButton.Left);
            await WaitUntilAsync(() => viewModel.ShowingDetail.Value);
            HeadlessTestHelpers.Render();

            Assert.That(narrowDetail.IsVisible, Is.True);

            detailHeader.FindControl<Button>("BackButton")!.Command!.Execute(null);
            HeadlessTestHelpers.Render();
            window.Width = 900;
            HeadlessTestHelpers.Render();
            await WaitUntilAsync(() =>
                viewModel.SelectedCommit.Value is { } currentCommit
                && string.Equals(
                    currentCommit.Commit.Sha,
                    requestedSha,
                    StringComparison.Ordinal)
                && ReferenceEquals(wideCommitList.SelectedItem, currentCommit));

            Assert.Multiple(() =>
            {
                Assert.That(view.IsNarrowLayout, Is.False);
                Assert.That(wideLayout.IsVisible, Is.True);
                Assert.That(narrowLayout.IsVisible, Is.False);
                Assert.That(
                    wideCommitList.SelectedItem,
                    Is.SameAs(viewModel.SelectedCommit.Value));
                Assert.That(
                    wideChanges.FindControl<WrapPanel>("SelectedCommitActionBar")!.IsVisible,
                    Is.True);
            });

            commitMessageTextBox.Focus();
            viewModel.CommitMessage.Value = "first line";
            HeadlessTestHelpers.Settle();
            commitMessageTextBox.CaretIndex = commitMessageTextBox.Text!.Length;
            await File.AppendAllTextAsync(project.Uri!.LocalPath, "\n");
            WorkspaceStatus statusBeforeEnter = await trackedService.GetStatusAsync(
                CancellationToken.None);
            string[] revisionsBeforeEnter = (await trackedService.GetHistoryAsync(
                    0,
                    VersionControlTabViewModel.HistoryPageSize,
                    CancellationToken.None))
                .Select(static commit => commit.Sha)
                .ToArray();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            HeadlessTestHelpers.Settle();
            string[] revisionsAfterEnter = (await trackedService.GetHistoryAsync(
                    0,
                    VersionControlTabViewModel.HistoryPageSize,
                    CancellationToken.None))
                .Select(static commit => commit.Sha)
                .ToArray();
            WorkspaceStatus statusAfterEnter = await trackedService.GetStatusAsync(
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(statusBeforeEnter.IsClean, Is.False);
                Assert.That(viewModel.CommitMessage.Value, Does.Contain('\n'));
                Assert.That(revisionsAfterEnter, Is.EqualTo(revisionsBeforeEnter));
                Assert.That(statusAfterEnter.IsClean, Is.False);
            });
        }
        finally
        {
            AppHelper.GetContextCommandManager = previousManager;
            AppHelper.OverrideTopLevel = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Enable_button_of_a_floating_tab_runs_the_main_window_command()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var recorder = new EnableRecorder();
        var window = new Window { Width = 1200, Height = 720, DataContext = recorder };
        Func<ContextCommandManager?>? previousManager = AppHelper.GetContextCommandManager;
        var manager = new ContextCommandManager(new ContextCommandSettingsStore(new JsonObject(), persist: false));
        manager.Register(new EnableVersionControlExtension());
        AppHelper.GetContextCommandManager = () => manager;
        AppHelper.OverrideTopLevel = window;
        IHostWindow? floatingHost = null;
        try
        {
            Project project = await git.CreateProjectAsync(
                "version-control-tab-floating",
                "untracked",
                initialize: false);
            TestShell.Editor.ActivateTabItem(project.Items.OfType<Scene>().Single());
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            window.Content = new EditView { DataContext = editor };
            window.Show();
            HeadlessTestHelpers.Render();

            Assert.That(
                VersionControlTabExtension.Instance.TryCreateContext(editor, out IToolContext? context),
                Is.True);
            var viewModel = (VersionControlTabViewModel)context!;
            Assert.That(editor.OpenToolTab(viewModel), Is.True);
            BeutlDockFactory factory = editor.DockHost.Factory;
            BeutlToolDockable dockable = factory.EnumerateTools()
                .Single(tool => ReferenceEquals(tool.ToolContext, viewModel));
            factory.SplitToWindow((IDock)dockable.Owner!, dockable, 20, 20, 500, 400, null);
            HeadlessTestHelpers.Render(2);
            floatingHost = factory.FindRoot(dockable, _ => true)!.Window!.Host;
            await viewModel.Initialization;
            HeadlessTestHelpers.Render();

            VersionControlTabView view = ((Window)floatingHost!).GetVisualDescendants()
                .OfType<VersionControlTabView>()
                .Single();
            Button enableButton = view.FindControl<Button>("EnableVersionControlButton")!;
            Assert.That(enableButton.IsEffectivelyVisible, Is.True);
            enableButton.Command!.Execute(null);
            await Task.Yield();
            HeadlessTestHelpers.Settle();

            Assert.That(recorder.Runs, Is.EqualTo(1));
        }
        finally
        {
            AppHelper.GetContextCommandManager = previousManager;
            AppHelper.OverrideTopLevel = null;
            floatingHost?.Exit();
            HeadlessTestHelpers.Settle();
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("identity")]
    [TestCase("remote-url")]
    public async Task Prompt_cancellation_closes_flyout_and_cancels_request(string prompt)
    {
        var window = new Window { Width = 420, Height = 240 };
        var anchor = new Button { Content = "Prompt" };
        var flyout = new VersionControlPickerFlyout();
        window.Content = anchor;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            using var cancellation = new CancellationTokenSource();
            Task request = prompt == "identity"
                ? flyout.ShowIdentityAsync(
                    anchor,
                    Strings.VersionControl_IdentityTitle,
                    Strings.VersionControl_IdentityName,
                    Strings.VersionControl_IdentityEmail,
                    "Headless User",
                    "headless@example.invalid",
                    cancellation.Token)
                : flyout.ShowTextInputAsync(
                    anchor,
                    Strings.VersionControl_SetRemoteTitle,
                    Strings.VersionControl_RemoteUrl,
                    "https://example.invalid/old.git",
                    cancellation.Token);
            HeadlessTestHelpers.Render();

            Assert.That(flyout.IsOpen, Is.True);

            await Dispatcher.UIThread.InvokeAsync(cancellation.Cancel);
            Assert.That(flyout.IsOpen, Is.False);
            Assert.That(
                async () => await request,
                Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            if (flyout.IsOpen)
            {
                flyout.Hide();
            }

            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Custom_git_url_dialog_accepts_credentials_and_prefills_the_clean_url()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var previousCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        var window = new Window
        {
            Width = 420,
            Height = 480,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        ConnectRemoteDialog? dialog = null;
        try
        {
            Project project = await git.CreateProjectAsync(
                $"remote-credentials-{Guid.NewGuid():N}",
                "remote-credentials",
                initialize: false);
            TestShell.Editor.ActivateTabItem(project.Items.OfType<Scene>().Single());
            Assert.That(await GitTestSupport.InitializeCurrentProjectAsync(
                project,
                _ => Task.FromResult<GitIdentity?>(new GitIdentity("Beutl Headless Test", "headless@example.invalid"))),
                Is.True);
            IProjectVersionControlService service = TestShell.VersionControl.CurrentService!;
            await RunGitAsync(git.GitPath, service.Repository!.RepoRoot,
                "config", "credential.helper", "store --file .git/test-credentials");
            HeadlessTestHelpers.Settle();
            IEditorContext editorContext = TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.That(editorContext.GetService(typeof(BeutlApiApplication)), Is.SameAs(TestShell.MainViewModel._beutlClients));
            Assert.That(VersionControlTabExtension.Instance.TryCreateContext(editorContext, out IToolContext? context), Is.True);
            using var viewModel = (VersionControlTabViewModel)context!;
            var view = new VersionControlTabView { DataContext = viewModel };
            window.Content = view;
            window.Show();
            await viewModel.Initialization;
            HeadlessTestHelpers.Render();

            Task configure = viewModel.SetRemoteAsync();
            dialog = await FindDialogAsync();
            dialog.GetVisualDescendants().OfType<TabStrip>().Single().SelectedIndex = 2;
            HeadlessTestHelpers.Render();
            dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible).Text
                = "https://user:secret@example.invalid/repository.git";
            HeadlessTestHelpers.Render();
            dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Strings.HostedGit_Connect))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await configure;
            HeadlessTestHelpers.Render();
            const string remoteUrl = "https://example.invalid/repository.git";
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HasRemote.Value, Is.True);
                Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(remoteUrl));
            });

            Task configureAgain = viewModel.SetRemoteAsync();
            dialog = await FindDialogAsync();
            Assert.That(dialog.GetVisualDescendants().OfType<TextBlock>().Any(block =>
                block.IsEffectivelyVisible && block.Text == Strings.HostedGit_ReplaceOrigin), Is.True);
            dialog.GetVisualDescendants().OfType<TabStrip>().Single().SelectedIndex = 2;
            HeadlessTestHelpers.Render();
            Assert.That(dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible).Text,
                Is.EqualTo(remoteUrl));
            if (Environment.GetEnvironmentVariable("BEUTL_THEME_CAPTURE_DIR") is not null)
            {
                await Task.Delay(350);
                HeadlessTestHelpers.Render(4);
                ThemeCaptureTests.Capture(window, "connect-custom-git.png");
            }

            dialog.Hide();
            await configureAgain;
        }
        finally
        {
            if (dialog?.IsAttachedToVisualTree() == true)
                dialog.Hide();

            window.Close();
            CultureInfo.CurrentUICulture = previousCulture;
        }

        async Task<ConnectRemoteDialog> FindDialogAsync()
        {
            await WaitUntilAsync(() => window.GetVisualDescendants().OfType<ConnectRemoteDialog>().Any());
            HeadlessTestHelpers.Render();
            return window.GetVisualDescendants().OfType<ConnectRemoteDialog>().Single();
        }
    }

    // The states waited on here are reached behind real git subprocesses, which take longer
    // than five seconds under the load of a full-suite run even though they are not stuck.
    private static Task WaitUntilAsync(Func<bool> condition)
        => HeadlessTestHelpers.WaitUntilAsync(
            condition,
            TimeSpan.FromSeconds(30),
            "The expected UI state was not reached.");

    private sealed class EnableRecorder
    {
        public int Runs { get; set; }
    }

    private sealed class EnableVersionControlExtension : ViewExtension
    {
        public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            new ContextCommandDefinition<EnableRecorder>("main.enableVersionControl")
            {
                ExecuteOnAsync = (recorder, _) =>
                {
                    recorder.Runs++;
                    return Task.CompletedTask;
                }
            },
        ];
    }

    private static Button GetPickerButton(
        VersionControlPickerFlyout flyout,
        string name)
    {
        HeadlessTestHelpers.Render();
        return flyout.Presenter!
            .GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.Name == name);
    }
}
