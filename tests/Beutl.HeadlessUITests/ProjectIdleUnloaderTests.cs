using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// A project in the background that nothing has run for during the timeout is saved and unloaded, and anything that
// keeps it in use keeps it loaded (#4791).
[TestFixture]
[NonParallelizable]
public sealed class ProjectIdleUnloaderTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(10);
    private bool _oldAutoCommitOnClose;
    private bool _oldAutoSaveSuppressed;

    private static ProjectSessionRegistry Registry => TestShell.Project.Sessions;

    [SetUp]
    public void SuppressBackgroundSaves()
    {
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        _oldAutoCommitOnClose = config.AutoCommitOnClose.Value;
        _oldAutoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        config.AutoCommitOnClose.Value = false;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
    }

    [TearDown]
    public void RestoreBackgroundSaves()
    {
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
    }

    [AvaloniaTest]
    public async Task A_background_project_unloads_once_idle_for_the_timeout_and_reloads_on_demand()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, string file) = await LoadBackgroundAndForegroundAsync("timeout");
            using var unloader = CreateUnloader(new EditorConfig());
            long idleSince = Activity(background).LastIdleSince;
            long due = Due(idleSince, s_timeout);

            await SweepAsync(unloader, due - 1);
            Assert.That(Registry.Sessions, Does.Contain(background), "Not idle for the timeout yet.");

            await SweepAsync(unloader, due);
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(foreground));
                Assert.That(background.Project.HierarchicalParent, Is.Null);
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.False);
                Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Does.Contain(file),
                    "The project list does not tell an unloaded project from a loaded one.");
            });

            ProjectSession? reloaded = await TestShell.Project.EnsureSessionAsync(file);
            HeadlessTestHelpers.Settle();
            Assert.That(reloaded, Is.Not.Null.And.Not.SameAs(background));
            Assert.That(Registry.ActiveSession.Value, Is.SameAs(reloaded));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Every project's version control hears every project's switches; one about another project is no work for its
    // own, or switching between two projects would keep a third loaded for good (#4916).
    [AvaloniaTest]
    public async Task Switching_between_two_other_projects_keeps_a_background_project_idle()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, _) = await LoadBackgroundAndForegroundAsync("switches");
            string other = await CreateClosedProjectAsync("switches-other");
            await TestShell.Project.OpenProject(other);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
                message: "The loaded projects did not settle.");
            SessionActivityTracker activity = Activity(background);
            long leases = activity.LeasesBegun;
            long idleSince = activity.LastIdleSince;

            Assert.That(await TestShell.Project.EnsureSessionAsync(foreground.FilePath!), Is.SameAs(foreground));
            Assert.That(await TestShell.Project.EnsureSessionAsync(other), Is.Not.Null);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
                message: "The loaded projects did not settle.");

            Assert.Multiple(() =>
            {
                Assert.That(activity.LeasesBegun, Is.EqualTo(leases));
                Assert.That(activity.LastIdleSince, Is.EqualTo(idleSince));
            });
            using var unloader = CreateUnloader(new EditorConfig());
            await SweepAsync(unloader, Due(idleSince, s_timeout));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A switch through the close chain takes a version-control lease that hides this, so this one moves the registry
    // alone.
    [AvaloniaTest]
    public async Task A_project_left_long_after_its_last_work_stays_loaded_for_the_timeout_from_then()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, _) =
                await LoadBackgroundAndForegroundAsync("left-late", edit: MediaTime.FromSeconds(7));
            using var unloader = CreateUnloader(new EditorConfig());
            SessionActivityTracker activity = Activity(background);
            long lastWork = activity.LastIdleSince;
            Registry.Activate(background);
            Registry.Activate(foreground);
            long left = TimeProvider.System.GetTimestamp();
            Assert.That(activity.LastIdleSince, Is.EqualTo(lastWork), "No work ran for it while it was shown.");

            await SweepAsync(unloader, Due(lastWork, s_timeout));
            Assert.That(Registry.Sessions, Does.Contain(background), "It was left only just now.");
            Assert.That(TestShell.Editor.TryGetInactiveTabs(background.Project, out EditorService.InactiveTabSet? aside),
                Is.True);
            var editor = (EditViewModel)aside!.Items.Single().Context.Value;
            Assert.That(editor.HistoryManager.CanUndo, Is.True, "Its undo history is still there.");

            await SweepAsync(unloader, Due(left, s_timeout));
            Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_active_project_is_never_unloaded()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, _) = await LoadBackgroundAndForegroundAsync("active");
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(Activity(foreground).LastIdleSince, TimeSpan.FromDays(1)));

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(foreground));
                Assert.That(background.Project.HierarchicalParent, Is.Null);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Nothing_unloads_while_the_setting_is_off()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("disabled");
            var config = new EditorConfig { AutoUnloadIdleProject = { Value = false } };
            using var unloader = CreateUnloader(config);

            await SweepAsync(unloader, Due(Activity(background).LastIdleSince, TimeSpan.FromDays(1)));

            Assert.That(Registry.Sessions, Does.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_timeout_follows_the_setting()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("setting");
            var config = new EditorConfig { IdleUnloadTimeoutMinutes = { Value = 30 } };
            using var unloader = CreateUnloader(config);
            long idleSince = Activity(background).LastIdleSince;

            await SweepAsync(unloader, Due(idleSince, TimeSpan.FromMinutes(29)));
            Assert.That(Registry.Sessions, Does.Contain(background));

            await SweepAsync(unloader, Due(idleSince, TimeSpan.FromMinutes(30)));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Running_work_keeps_the_project_loaded_and_its_end_restarts_the_timeout()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("busy");
            using var unloader = CreateUnloader(new EditorConfig());
            SessionActivityTracker activity = Activity(background);
            long firstIdle = activity.LastIdleSince;

            IDisposable output = activity.Begin(SessionActivityKind.Output);
            await SweepAsync(unloader, Due(firstIdle, TimeSpan.FromDays(1)));
            Assert.That(Registry.Sessions, Does.Contain(background), "Work is running for it.");

            output.Dispose();
            long idleAgain = activity.LastIdleSince;
            Assert.That(idleAgain, Is.GreaterThan(firstIdle));

            await SweepAsync(unloader, Due(idleAgain, s_timeout) - 1);
            Assert.That(Registry.Sessions, Does.Contain(background), "The timeout counts from the end of the work.");

            await SweepAsync(unloader, Due(idleAgain, s_timeout));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
            Assert.That(activity.HasActiveLeases, Is.False, "The unload released its lease.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A tool tab's own work, such as a download or a shell, holds a lease through its editor (#4950).
    [AvaloniaTest]
    public async Task Work_a_tool_tab_runs_keeps_the_project_loaded_until_it_ends()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("tool-work");
            using var unloader = CreateUnloader(new EditorConfig());
            SessionActivityTracker activity = Activity(background);
            Assert.That(TestShell.Editor.TryGetInactiveTabs(background.Project, out EditorService.InactiveTabSet? tabs), Is.True);
            EditViewModel editor = tabs!.Items.Select(item => item.Context.Value).OfType<EditViewModel>().First();

            IDisposable work = Beutl.Editor.Components.Helpers.IToolActivityHost.Begin(editor)!;
            Assert.That(activity.CountOf(SessionActivityKind.ToolWork), Is.EqualTo(1));
            await SweepAsync(unloader, Due(activity.LastIdleSince, TimeSpan.FromDays(1)));
            Assert.That(Registry.Sessions, Does.Contain(background), "A tab's work is running for it.");

            work.Dispose();
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A message waiting for a usage limit to reset keeps its background project loaded, so the idle unload does not
    // cancel its time (#6235).
    [AvaloniaTest]
    public async Task A_scheduled_agent_message_keeps_its_background_project_loaded_until_it_is_removed()
    {
        await TestReset.ResetShellAsync();
        Guid threadId = Guid.NewGuid();
        AgentProjectThreadSessions? project = null;
        try
        {
            (ProjectSession background, _, string file) = await LoadBackgroundAndForegroundAsync("scheduled-message");
            SessionActivityTracker activity = Activity(background);
            IAgentWorkspaceHost host = TestShell.Editor.AgentWorkspaceHost!;
            project = host.ThreadSessions.ForProject(file);
            AgentThreadController controller = project.GetOrCreate(host, threadId);
            var sendAt = DateTimeOffset.UtcNow.AddDays(1);
            var message = new AgentQueuedMessage(null, AgentProviderDescriptor.Codex, "Send at the reset",
                includeSceneContext: false, [], [], null)
            { SendAt = sendAt };
            await controller.SubmitAsync(message);
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(message.SendAt, Is.EqualTo(sendAt));
                Assert.That(activity.CountOf(SessionActivityKind.AgentThread), Is.EqualTo(1));
            });

            Assert.That(controller.RemoveQueuedMessage(message), Is.True);
            Assert.That(activity.HasActiveLeases, Is.False);
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            if (project is not null)
                await project.RemoveAsync(threadId);
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Unsaved_edits_are_saved_before_the_project_unloads()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "dirty", edit: MediaTime.FromSeconds(41));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(Activity(background).LastIdleSince, s_timeout));

            Assert.That(Registry.Sessions, Does.Not.Contain(background));
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(41)));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_save_keeps_the_project_loaded_with_its_edits_and_restarts_the_timeout()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "save-fails", edit: MediaTime.FromSeconds(42));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            var editor = (EditViewModel)TestShell.Editor.WorkspaceFor(background).TabItems.Single().Context.Value;
            SessionActivityTracker activity = Activity(background);
            long idleSince = activity.LastIdleSince;
            using var unloader = CreateUnloader(new EditorConfig());

            using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
                   {
                       if (step == StorageWriteStep.Replace && path == scene.Uri!.LocalPath)
                           throw new IOException("Injected idle-unload save failure.");
                   }))
            {
                await SweepAsync(unloader, Due(idleSince, s_timeout));
            }

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
                Assert.That(editor.IsDisposingOrDisposed, Is.False);
                Assert.That(editor.HasUnsavedSceneChanges, Is.True);
                Assert.That(activity.HasActiveLeases, Is.False);
                Assert.That(activity.LastIdleSince, Is.GreaterThan(idleSince), "The failed unload restarts the timeout.");
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A save that keeps failing is shown once and not tried again until something changes for the project; a retry
    // after work ran shows its failure only when the reason changed (#4805).
    [AvaloniaTest]
    public async Task A_save_that_keeps_failing_is_reported_once_and_retried_only_after_work_runs()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "save-keeps-failing", edit: MediaTime.FromSeconds(46));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            SessionActivityTracker activity = Activity(background);
            using var notifications = new NotificationCapture(TestShell.Notifications);
            using var unloader = CreateUnloader(new EditorConfig());
            int attempts = 0;
            string reason = "Injected idle-unload save failure.";

            using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
                   {
                       if (step == StorageWriteStep.Replace && path == scene.Uri!.LocalPath)
                       {
                           Interlocked.Increment(ref attempts);
                           throw new IOException(reason);
                       }
                   }))
            {
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((1, 1)), "The first failure is shown.");

                await SweepAsync(unloader, Due(activity.LastIdleSince, TimeSpan.FromDays(1)));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((1, 1)),
                    "Nothing changed, so the unload is not tried again.");

                activity.Begin(SessionActivityKind.Output).Dispose();
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((2, 1)),
                    "Work ran, so the unload is tried again, and the same failure is not shown again.");

                reason = "Another injected idle-unload save failure.";
                activity.Begin(SessionActivityKind.Output).Dispose();
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((3, 2)), "A new reason is shown.");
                Assert.That(Registry.Sessions, Does.Contain(background));
            }

            activity.Begin(SessionActivityKind.Output).Dispose();
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Does.Not.Contain(background), "The save works again.");
                Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(46)));
                Assert.That(notifications.All, Has.Count.EqualTo(2));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // The user has seen a project they activate, so the next failure to unload it once it is in the background again
    // is shown again (#4805).
    [AvaloniaTest]
    public async Task A_project_activated_after_its_save_failed_reports_the_next_failure()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, string file) = await LoadBackgroundAndForegroundAsync(
                "save-fails-activated", edit: MediaTime.FromSeconds(47));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            SessionActivityTracker activity = Activity(background);
            using var notifications = new NotificationCapture(TestShell.Notifications);
            using var unloader = CreateUnloader(new EditorConfig());
            int attempts = 0;

            using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
                   {
                       if (step == StorageWriteStep.Replace && path == scene.Uri!.LocalPath)
                       {
                           Interlocked.Increment(ref attempts);
                           throw new IOException("Injected idle-unload save failure.");
                       }
                   }))
            {
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((1, 1)));

                Assert.That(await TestShell.Project.EnsureSessionAsync(file), Is.SameAs(background));
                Assert.That(await TestShell.Project.EnsureSessionAsync(foreground.FilePath!), Is.SameAs(foreground));
                long left = TimeProvider.System.GetTimestamp();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
                    message: "The loaded projects did not settle.");

                await SweepAsync(unloader, Due(Math.Max(left, activity.LastIdleSince), s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((2, 2)));
                Assert.That(Registry.Sessions, Does.Contain(background));
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_vetoed_close_keeps_the_project_loaded_and_restarts_the_timeout()
    {
        await TestReset.ResetShellAsync();
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>? veto = null;
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("veto");
            veto = (context, _) => ReferenceEquals(context.Session, background)
                ? throw new ProjectCloseAbortedException("Vetoed.")
                : Task.CompletedTask;
            TestShell.Project.ClosingPreparing += veto;
            SessionActivityTracker activity = Activity(background);
            long idleSince = activity.LastIdleSince;
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(idleSince, s_timeout));

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
                Assert.That(activity.LastIdleSince, Is.GreaterThan(idleSince));
            });
        }
        finally
        {
            if (veto is not null)
                TestShell.Project.ClosingPreparing -= veto;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Work_that_starts_after_the_check_keeps_the_project_loaded()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "late-work", edit: MediaTime.FromSeconds(43));
            SessionActivityTracker activity = Activity(background);
            using var unloader = CreateUnloader(new EditorConfig());

            // The unload is saving the edits when an agent starts on the project.
            unloader.Sweep(Due(activity.LastIdleSince, s_timeout));
            using (activity.Begin(SessionActivityKind.AgentThread))
            {
                await unloader.WhenUnloadsCompleteAsync();
                HeadlessTestHelpers.Settle();

                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Work_that_starts_while_the_close_runs_keeps_the_project_loaded()
    {
        await TestReset.ResetShellAsync();
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>? startWork = null;
        IDisposable? work = null;
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("work-during-close");
            SessionActivityTracker activity = Activity(background);
            var editor = (EditViewModel)TestShell.Editor.WorkspaceFor(background).TabItems.Single().Context.Value;
            startWork = (context, _) =>
            {
                if (ReferenceEquals(context.Session, background))
                    work ??= activity.Begin(SessionActivityKind.ToolWork);
                return Task.CompletedTask;
            };
            TestShell.Project.ClosingPreparing += startWork;
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));

            Assert.Multiple(() =>
            {
                Assert.That(work, Is.Not.Null, "The close ran its handlers.");
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(background.Project.HierarchicalParent, Is.SameAs(BeutlApplication.Current));
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
                Assert.That(editor.IsDisposingOrDisposed, Is.False);
            });
        }
        finally
        {
            if (startWork is not null)
                TestShell.Project.ClosingPreparing -= startWork;
            work?.Dispose();
            await TestReset.ResetShellAsync();
        }
    }

    // The unload gives up before the close retires the project's version control, so the project it leaves loaded is
    // still tracked and its version control still works.
    [AvaloniaTest]
    public async Task An_unload_aborted_by_work_started_during_the_close_keeps_version_control()
    {
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>? startWork = null;
        IDisposable? work = null;
        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnClose: false);
        try
        {
            Project tracked = await git.CreateProjectAsync("idle-unload-version-control", "idle-unload-version-control");
            string trackedFile = tracked.Uri!.LocalPath;
            string foreground = await CreateClosedProjectAsync("version-control-foreground");
            await TestShell.Project.OpenProject(foreground);
            HeadlessTestHelpers.Settle();
            ProjectSession background = Registry.Find(trackedFile)!;
            Assert.That(background, Is.Not.Null.And.Not.SameAs(Registry.ActiveSession.Value));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
                message: "The loaded projects did not settle.");
            var coordinator = (VersionControlCoordinator)TestShell.Editor.WorkspaceFor(background).VersionControl!;
            Assert.That(coordinator.IsTracked.Value, Is.True);

            SessionActivityTracker activity = Activity(background);
            startWork = (context, _) =>
            {
                if (ReferenceEquals(context.Session, background))
                    work ??= activity.Begin(SessionActivityKind.ToolWork);
                return Task.CompletedTask;
            };
            TestShell.Project.ClosingPreparing += startWork;
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            work?.Dispose();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(work, Is.Not.Null, "The close ran its handlers.");
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(coordinator.TrackedProject, Is.SameAs(background.Project));
                Assert.That(coordinator.IsTracked.Value, Is.True, "The aborted close kept version control.");
                Assert.That(coordinator.CurrentService, Is.Not.Null);
            });
            IReadOnlyList<CommitInfo> history = await coordinator.CurrentService!.GetHistoryAsync(0, 10, CancellationToken.None);
            Assert.That(history, Is.Not.Empty, "The repository still answers.");
        }
        finally
        {
            if (startWork is not null)
                TestShell.Project.ClosingPreparing -= startWork;
            work?.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task A_foreground_project_switch_interrupts_an_idle_unload_before_finalizing()
    {
        await TestReset.ResetShellAsync();
        (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("yield-switch");
        string thirdFile = await CreateClosedProjectAsync("yield-switch-third");
        SessionActivityTracker activity = Activity(background);

        var unloadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool handlerCancelled = false;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> holdUnload = async (context, ct) =>
        {
            if (ReferenceEquals(context.Session, background))
            {
                unloadEntered.TrySetResult();
                try
                {
                    await neverRelease.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    handlerCancelled = true;
                    throw;
                }
            }
        };

        TestShell.Project.ClosingPreparing += holdUnload;
        using var unloader = CreateUnloader(new EditorConfig());
        try
        {
            unloader.Sweep(Due(activity.LastIdleSince, s_timeout));
            await unloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Opening another project must interrupt the background idle unload rather than waiting on it.
            await TestShell.Project.OpenProject(thirdFile).WaitAsync(TimeSpan.FromSeconds(10));
            await unloader.WhenUnloadsCompleteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(handlerCancelled, Is.True, "The foreground switch should cancel the yielding idle unload.");
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(thirdFile));
                Assert.That(Registry.Sessions, Does.Contain(background), "The yielded background project remains loaded.");
            });
        }
        finally
        {
            neverRelease.TrySetResult();
            TestShell.Project.ClosingPreparing -= holdUnload;
            await TestReset.ResetShellAsync();
        }
    }

    // An unload never asks the user anything: when the project cannot be saved for its close snapshot, the unload
    // gives up and keeps the project loaded and tracked, and the failure is shown once; a retry that fails for another
    // reason is shown again (#4845).
    [AvaloniaTest]
    public async Task An_unload_whose_close_snapshot_cannot_be_saved_keeps_the_project_without_prompting()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnClose: true);
        Project tracked = await git.CreateProjectAsync("idle-unload-snapshot", "idle-unload-snapshot");
        string trackedFile = tracked.Uri!.LocalPath;
        string foreground = await CreateClosedProjectAsync("snapshot-foreground");
        await TestShell.Project.OpenProject(foreground);
        HeadlessTestHelpers.Settle();
        ProjectSession background = Registry.Find(trackedFile)!;
        Assert.That(background, Is.Not.Null.And.Not.SameAs(Registry.ActiveSession.Value));
        await HeadlessTestHelpers.WaitUntilAsync(
            () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
            message: "The loaded projects did not settle.");
        var coordinator = (VersionControlCoordinator)TestShell.Editor.WorkspaceFor(background).VersionControl!;
        Assert.That(coordinator.IsTracked.Value, Is.True);
        int prompts = 0;
        coordinator.ConfirmCloseWithoutSnapshotAsync = (_, _) =>
        {
            prompts++;
            return Task.FromResult(true);
        };

        SessionActivityTracker activity = Activity(background);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var unloader = CreateUnloader(new EditorConfig());
        int attempts = 0;
        string reason = "Injected close-snapshot save failure.";
        using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
               {
                   if (step == StorageWriteStep.Replace && path == trackedFile)
                   {
                       Interlocked.Increment(ref attempts);
                       throw new IOException(reason);
                   }
               }))
        {
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.That((prompts, attempts, notifications.All.Count), Is.EqualTo((0, 1, 1)),
                "The unload asks nothing and shows the failure.");

            await SweepAsync(unloader, Due(activity.LastIdleSince, TimeSpan.FromDays(1)));
            Assert.That((prompts, attempts, notifications.All.Count), Is.EqualTo((0, 1, 1)),
                "Nothing changed, so the unload is not tried again.");

            activity.Begin(SessionActivityKind.Output).Dispose();
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.That((prompts, attempts, notifications.All.Count), Is.EqualTo((0, 2, 1)),
                "Work ran, so the unload is tried again, and the same failure is not shown again.");

            reason = "Another injected close-snapshot save failure.";
            activity.Begin(SessionActivityKind.Output).Dispose();
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.That((prompts, attempts, notifications.All.Count), Is.EqualTo((0, 3, 2)), "A new reason is shown.");
        }

        Assert.Multiple(() =>
        {
            Assert.That(Registry.Sessions, Does.Contain(background));
            Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
            Assert.That(coordinator.TrackedProject, Is.SameAs(background.Project));
            Assert.That(coordinator.IsTracked.Value, Is.True, "The aborted close kept version control.");
            Assert.That(coordinator.CurrentService, Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_project_activated_while_it_is_saved_for_the_unload_stays_loaded()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, string file) = await LoadBackgroundAndForegroundAsync(
                "activated", edit: MediaTime.FromSeconds(44));
            using var unloader = CreateUnloader(new EditorConfig());

            unloader.Sweep(Due(Activity(background).LastIdleSince, s_timeout));
            ProjectSession? activated = await TestShell.Project.EnsureSessionAsync(file);
            await unloader.WhenUnloadsCompleteAsync();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(activated, Is.SameAs(background));
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(background));
                Assert.That(Registry.Sessions, Does.Contain(background));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_second_sweep_does_not_start_a_second_unload()
    {
        await TestReset.ResetShellAsync();
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>? count = null;
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "twice", edit: MediaTime.FromSeconds(45));
            int closes = 0;
            count = (context, _) =>
            {
                if (ReferenceEquals(context.Session, background))
                    closes++;
                return Task.CompletedTask;
            };
            TestShell.Project.ClosingPreparing += count;
            using var unloader = CreateUnloader(new EditorConfig());
            long due = Due(Activity(background).LastIdleSince, s_timeout);

            unloader.Sweep(due);
            unloader.Sweep(due);
            await unloader.WhenUnloadsCompleteAsync();
            HeadlessTestHelpers.Settle();

            Assert.That(closes, Is.EqualTo(1));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            if (count is not null)
                TestShell.Project.ClosingPreparing -= count;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_disposed_unloader_unloads_nothing()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("disposed");
            var unloader = new ProjectIdleUnloader(
                TestShell.Project, TestShell.Editor, new EditorConfig(), sweepInterval: TimeSpan.FromMilliseconds(1));
            unloader.Dispose();

            await SweepAsync(unloader, Due(Activity(background).LastIdleSince, TimeSpan.FromDays(1)));

            Assert.That(Registry.Sessions, Does.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Shutdown suspends unloading while it closes every project, and a refused close lets it go on.
    [AvaloniaTest]
    public async Task A_suspended_unloader_unloads_nothing_until_it_is_resumed()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, _) = await LoadBackgroundAndForegroundAsync("suspended");
            using var unloader = CreateUnloader(new EditorConfig());
            long due = Due(Activity(background).LastIdleSince, s_timeout);
            IDisposable suspension = unloader.Suspend();

            await SweepAsync(unloader, due);
            Assert.That(Registry.Sessions, Does.Contain(background));

            suspension.Dispose();
            suspension.Dispose();
            await SweepAsync(unloader, due);
            Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static ProjectIdleUnloader CreateUnloader(EditorConfig config)
        => new(TestShell.Project, TestShell.Editor, config);

    private static SessionActivityTracker Activity(ProjectSession session)
        => TestShell.Editor.WorkspaceFor(session).Activity;

    private static async Task SweepAsync(ProjectIdleUnloader unloader, long nowTicks)
    {
        unloader.Sweep(nowTicks);
        await unloader.WhenUnloadsCompleteAsync();
        HeadlessTestHelpers.Settle();
    }

    // The first timestamp at which a session idle since idleSince has been idle for span.
    private static long Due(long idleSince, TimeSpan span)
    {
        TimeProvider time = TimeProvider.System;
        long due = idleSince + (long)((decimal)span.Ticks * time.TimestampFrequency / TimeSpan.TicksPerSecond);
        while (time.GetElapsedTime(idleSince, due) < span)
            due++;
        while (time.GetElapsedTime(idleSince, due - 1) >= span)
            due--;
        return due;
    }

    // Loads a project in the background, with its scene edited to the duration edit when one is given, and makes
    // another project the active one. Returns both sessions and the file of the background one.
    private static async Task<(ProjectSession Background, ProjectSession Foreground, string File)> LoadBackgroundAndForegroundAsync(
        string name, MediaTime? edit = null)
    {
        string background = await CreateClosedProjectAsync($"{name}-background");
        string foreground = await CreateClosedProjectAsync($"{name}-foreground");
        await TestShell.Project.OpenProject(background);
        HeadlessTestHelpers.Settle();
        ProjectSession backgroundSession = Registry.ActiveSession.Value!;
        if (edit is { } duration)
        {
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            editor.Scene.Duration.Value = duration;
            editor.HistoryManager.Commit();
            Assert.That(editor.HasUnsavedSceneChanges, Is.True);
        }

        await TestShell.Project.OpenProject(foreground);
        HeadlessTestHelpers.Settle();
        ProjectSession foregroundSession = Registry.ActiveSession.Value!;
        Assert.That(Registry.Sessions, Is.EqualTo(new[] { backgroundSession, foregroundSession }));
        // The version control of the project just activated starts in the background; no sweep runs during it.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
            message: "The loaded projects did not settle.");
        return (backgroundSession, foregroundSession, background);
    }

    // Writes a project to disk and leaves no session loaded for it.
    private static async Task<string> CreateClosedProjectAsync(string name)
    {
        Project project = (await TestShell.Project.CreateProject(
            320, 180, new Rational(30), 44100, name, TestShell.NewWorkspace($"idle-unload-{name}")))!;
        HeadlessTestHelpers.Settle();
        string file = project.Uri!.LocalPath;
        Assert.That(await TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
        HeadlessTestHelpers.Settle();
        return file;
    }
}
