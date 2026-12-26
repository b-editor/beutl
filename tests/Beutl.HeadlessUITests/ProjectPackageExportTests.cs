using System.Diagnostics;
using System.IO.Compression;
using System.Reactive.Disposables;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.HeadlessUITests;

public class ProjectPackageExportTests
{
    [AvaloniaTest]
    public async Task Export_waits_for_pending_writes_and_includes_the_live_scene()
    {
        (Project project, EditViewModel editor, string output) = await OpenProjectAsync();
        IDisposable writer = await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None);
        Task<ExportResult> export;
        try
        {
            editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
            editor.HistoryManager.Commit();
            project.Name.Value = "Current project name";
            export = TestShell.MainViewModel.ExportProjectAsync(project, output);
            Assert.That(export.IsCompleted, Is.False);
            Assert.That(editor.IsEnabled.Value, Is.False);
        }
        finally
        {
            writer.Dispose();
        }

        Assert.That((await export.WaitAsync(TimeSpan.FromSeconds(15))).Success, Is.True);
        Project imported = await ImportAsync(output);
        Assert.That(imported.Name.Value, Is.EqualTo("Current project name"));
        Assert.That(imported.Items.OfType<Scene>().Single().Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
        Assert.That(editor.IsEnabled.Value, Is.True);
    }

    [AvaloniaTest]
    public async Task Export_flushes_pending_nudges()
    {
        (Project project, EditViewModel editor, string output) = await OpenProjectAsync();
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.FromSeconds(1),
                    Length: MediaTime.FromSeconds(3),
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new RectShape())
                ),
            ],
            CancellationToken.None
        );
        await editor.SaveAsync();
        Element element = editor.Scene.Children.Single();
        var nudge = (IElementNudgeService)editor.GetService(typeof(IElementNudgeService))!;
        nudge.Nudge(editor.Scene, [element], 1);
        MediaTime expected = element.Start.Value;

        Assert.That((await TestShell.MainViewModel.ExportProjectAsync(project, output)).Success, Is.True);

        Project imported = await ImportAsync(output);
        // The file keeps the start to a tick, which reads back onto the same frame.
        Assert.That(
            imported
                .Items.OfType<Scene>()
                .Single()
                .Children.Single()
                .Start.Value.RoundToFrame(new Rational(30), MidpointRounding.AwayFromZero),
            Is.EqualTo(expected)
        );
    }

    [AvaloniaTest]
    public async Task Export_carries_the_frame_on_screen_as_the_project_picture()
    {
        (Project project, EditViewModel editor, string output) = await OpenProjectAsync();
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.Zero,
                    Length: MediaTime.FromSeconds(3),
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new RectShape())
                ),
            ],
            CancellationToken.None
        );
        string projectFile = project.Uri!.LocalPath;
        // Nothing has pictured the project before the export.
        Assert.That(
            File.Exists(EditorConstants.GetProjectSidecarPath(projectFile, EditorConstants.ThumbnailFolder, ".png")),
            Is.False
        );

        Assert.That((await TestShell.MainViewModel.ExportProjectAsync(project, output)).Success, Is.True);

        using ZipArchive zip = ZipFile.OpenRead(output);
        Assert.That(
            zip.GetEntry(
                $"{EditorConstants.BeutlFolder}/{EditorConstants.ThumbnailFolder}/{Path.GetFileName(projectFile)}.png"
            ),
            Is.Not.Null
        );
    }

    [AvaloniaTest]
    public async Task A_failed_save_preserves_the_previous_package_and_allows_retry()
    {
        (Project project, EditViewModel editor, string output) = await OpenProjectAsync();
        File.WriteAllText(output, "previous complete package");
        editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
        using (
            StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (step == StorageWriteStep.Replace && path == editor.Scene.Uri!.LocalPath)
                        throw new IOException("save failed");
                }
            )
        )
        {
            await Assert.ThrowsAsync<IOException>(() => TestShell.MainViewModel.ExportProjectAsync(project, output));
        }

        Assert.That(File.ReadAllText(output), Is.EqualTo("previous complete package"));
        Assert.That(editor.IsEnabled.Value, Is.True);
        Assert.That(
            (
                await TestShell.MainViewModel.ExportProjectAsync(project, output).WaitAsync(TimeSpan.FromSeconds(15))
            ).Success,
            Is.True
        );
        Assert.That(
            (await ImportAsync(output)).Items.OfType<Scene>().Single().Duration.Value,
            Is.EqualTo(MediaTime.FromSeconds(73))
        );
    }

    [AvaloniaTest]
    public async Task Export_holds_off_project_close_and_worktree_mutation()
    {
        (Project project, _, string output) = await OpenProjectAsync();
        Task? close = null;
        bool closeWaited = false;
        bool mutationRefused = false;
        var progress = new InlineProgress(value =>
        {
            if (value.Progress != 0.1)
                return;
            using IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
            mutationRefused = mutation is null;
            close = TestShell.Project.CloseProjectAsync();
            closeWaited = !close.IsCompleted;
        });

        ExportResult result = await TestShell.MainViewModel.ExportProjectAsync(project, output, progress);
        Assert.That(close, Is.Not.Null);
        await close!.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.That(result.Success, Is.True);
        Assert.That(closeWaited, Is.True);
        Assert.That(mutationRefused, Is.True);
        Assert.That((await ImportAsync(output)).Items.OfType<Scene>().Count(), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Another_loaded_project_activates_during_the_export_while_the_exported_one_stays_loaded()
    {
        (Project project, _, string output) = await OpenProjectAsync();
        string projectFile = project.Uri!.LocalPath;
        Project other = (
            await TestShell.Project.CreateProject(
                64,
                64,
                new Rational(30),
                44100,
                "Other",
                TestShell.NewWorkspace("package-export-other-" + Guid.NewGuid().ToString("N"))
            )
        )!;
        HeadlessTestHelpers.Settle();
        string otherFile = other.Uri!.LocalPath;
        await TestShell.Project.EnsureSessionAsync(projectFile);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));

        using var unloader = new ProjectIdleUnloader(TestShell.Project, TestShell.Editor, new EditorConfig());
        bool switched = false;
        bool keptByUnloader = false;
        bool discardWaited = false;
        Task<bool>? discard = null;
        var progress = new InlineProgress(value =>
        {
            if (value.Progress != 0.1)
                return;
            Task<ProjectSession?> activation = TestShell.Project.EnsureSessionAsync(otherFile);
            switched =
                PumpUntil(() => activation.IsCompleted, TimeSpan.FromSeconds(15))
                && ReferenceEquals(TestShell.Project.CurrentProject.Value, other);

            // The exported project is now in the background, idle for as long as the unloader cares to wait.
            TimeProvider time = TimeProvider.System;
            unloader.Sweep(time.GetTimestamp() + time.TimestampFrequency * 60 * 60 * 24 * 365);
            PumpUntil(() => unloader.WhenUnloadsCompleteAsync().IsCompleted, TimeSpan.FromSeconds(15));
            keptByUnloader = TestShell.Project.Sessions.Find(project) is not null;

            // A discarding close takes no write lease, so only the export's own guard holds it back.
            discard = TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.DiscardChanges);
            discardWaited =
                !PumpUntil(() => discard.IsCompleted, TimeSpan.FromMilliseconds(500))
                && TestShell.Project.Sessions.Find(project) is not null;
        });

        ExportResult result = await TestShell.MainViewModel.ExportProjectAsync(project, output, progress);
        Assert.That(discard, Is.Not.Null);
        bool discarded = await discard!.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Multiple(() =>
        {
            Assert.That(switched, Is.True);
            Assert.That(keptByUnloader, Is.True);
            Assert.That(discardWaited, Is.True);
            Assert.That(result.Success, Is.True);
            Assert.That(discarded, Is.True);
            Assert.That(TestShell.Project.Sessions.Find(project), Is.Null);
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(other));
        });
        Assert.That((await ImportAsync(output)).Items.OfType<Scene>().Count(), Is.EqualTo(1));
    }

    // A close waits for the export of its project before it takes the transition, so another project can be shown
    // while the export runs, and the project closes once the export ends (#4936).
    [AvaloniaTest]
    public async Task Closing_the_exported_project_does_not_hold_off_showing_another_one()
    {
        (Project project, _, _) = await OpenProjectAsync();
        string projectFile = project.Uri!.LocalPath;
        Project other = (
            await TestShell.Project.CreateProject(
                64,
                64,
                new Rational(30),
                44100,
                "Other",
                TestShell.NewWorkspace("package-export-other-" + Guid.NewGuid().ToString("N"))
            )
        )!;
        HeadlessTestHelpers.Settle();
        string otherFile = other.Uri!.LocalPath;
        await TestShell.Project.EnsureSessionAsync(projectFile);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));

        EditorWorkspace workspace = TestShell.Editor.WorkspaceFor(project);
        using IDisposable export = workspace.BeginPackageExport();

        Task close = TestShell.Project.CloseProjectAsync();
        ProjectLifecycleActivity activityWhileWaiting = workspace.LifecycleActivity.Value;
        bool closeWaited = !close.IsCompleted && TestShell.Project.Sessions.Find(project) is not null;
        Task<ProjectSession?> activation = TestShell.Project.EnsureSessionAsync(otherFile);
        bool switched =
            PumpUntil(() => activation.IsCompleted, TimeSpan.FromSeconds(10))
            && ReferenceEquals(TestShell.Project.CurrentProject.Value, other);
        bool stillClosing = !close.IsCompleted && TestShell.Project.Sessions.Find(project) is not null;

        export.Dispose();
        bool closed = PumpUntil(() => close.IsCompleted, TimeSpan.FromSeconds(15));
        await close.WaitAsync(TimeSpan.FromSeconds(15));
        await activation.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Multiple(() =>
        {
            Assert.That(
                activityWhileWaiting,
                Is.EqualTo(ProjectLifecycleActivity.ClosingProject),
                "The close shows its wait over the project."
            );
            Assert.That(closeWaited, Is.True);
            Assert.That(switched, Is.True, "The close must not hold the transition while the export runs.");
            Assert.That(stillClosing, Is.True);
            Assert.That(closed, Is.True);
            Assert.That(TestShell.Project.Sessions.Find(project), Is.Null);
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(other));
        });
    }

    // The close resumes from its wait for the export after the project requested meanwhile has begun to open; it must
    // leave that newer request alone, so the requested project still shows and the exported one closes.
    [AvaloniaTest]
    public async Task A_newer_open_survives_the_close_that_resumes_from_an_export()
    {
        (Project project, _, _) = await OpenProjectAsync();
        string projectFile = project.Uri!.LocalPath;
        string otherFile = await CreateClosedProjectAsync("newer-open");
        await TestShell.Project.EnsureSessionAsync(projectFile);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));

        EditorWorkspace workspace = TestShell.Editor.WorkspaceFor(project);
        using IDisposable export = workspace.BeginPackageExport();
        Task close = TestShell.Project.CloseProjectAsync();

        // Holds the transition, so the close and the newer open queue behind it.
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task holder = TestShell.Project.RunExclusiveOfTransitionsAsync(async () =>
        {
            holding.TrySetResult();
            await release.Task;
        });
        try
        {
            await holding.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Task<ProjectSession?> open = TestShell.Project.EnsureSessionAsync(otherFile);

            // The close resumes and queues for the transition. It must not cancel the request made after it began.
            export.Dispose();
            bool canceledWhileWaiting = PumpUntil(() => open.IsCompleted, TimeSpan.FromMilliseconds(300));
            release.TrySetResult();
            await holder.WaitAsync(TimeSpan.FromSeconds(10));
            bool closed = PumpUntil(() => close.IsCompleted, TimeSpan.FromSeconds(15));
            await close.WaitAsync(TimeSpan.FromSeconds(15));
            ProjectSession? opened = await open.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Multiple(() =>
            {
                Assert.That(
                    canceledWhileWaiting,
                    Is.False,
                    "The newer open waits for its transition, not a cancellation."
                );
                Assert.That(closed, Is.True);
                Assert.That(opened, Is.Not.Null);
                Assert.That(TestShell.Project.Sessions.Find(project), Is.Null);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(opened!.Project));
            });
        }
        finally
        {
            // A failed wait must not leave the holder owning the transition for the rest of the fixture.
            release.TrySetResult();
        }
    }

    // CloseAllProjectsAsync targets the sessions loaded when it begins; one opened while it waits for an export stays
    // loaded instead of being closed with them.
    [AvaloniaTest]
    public async Task Closing_every_project_leaves_one_that_opened_while_it_waited()
    {
        (Project project, _, _) = await OpenProjectAsync();
        string projectFile = project.Uri!.LocalPath;
        ProjectSession closing = TestShell.Project.Sessions.ActiveSession.Value!;
        string otherFile = await CreateClosedProjectAsync("opened-while-closing");
        await TestShell.Project.EnsureSessionAsync(projectFile);
        HeadlessTestHelpers.Settle();

        EditorWorkspace workspace = TestShell.Editor.WorkspaceFor(project);
        using IDisposable export = workspace.BeginPackageExport();
        Task close = TestShell.Project.CloseAllProjectsAsync();
        Task<ProjectSession?> open = TestShell.Project.EnsureSessionAsync(otherFile);
        bool openedWhileWaiting = PumpUntil(
            () => open.IsCompleted && TestShell.Project.Sessions.ActiveSession.Value?.IsAt(otherFile) == true,
            TimeSpan.FromSeconds(10)
        );

        export.Dispose();
        bool closed = PumpUntil(() => close.IsCompleted, TimeSpan.FromSeconds(15));
        await close.WaitAsync(TimeSpan.FromSeconds(15));
        ProjectSession? opened = await open.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Multiple(() =>
        {
            Assert.That(openedWhileWaiting, Is.True, "The close must not hold off another project while it waits.");
            Assert.That(closed, Is.True);
            Assert.That(TestShell.Project.Sessions.Sessions, Is.EqualTo(new[] { opened }));
            Assert.That(TestShell.Project.Sessions.Find(project), Is.Null);
            Assert.That(closing.Project.HierarchicalParent, Is.Null);
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(opened!.Project));
        });
    }

    // Shutdown asks for the projects opened while the close waits too, because its later cleanup cannot save them.
    [AvaloniaTest]
    public async Task Closing_every_project_for_shutdown_closes_one_that_opened_while_it_waited()
    {
        (Project project, _, _) = await OpenProjectAsync();
        string projectFile = project.Uri!.LocalPath;
        string otherFile = await CreateClosedProjectAsync("opened-while-shutdown-closing");
        await TestShell.Project.EnsureSessionAsync(projectFile);
        HeadlessTestHelpers.Settle();

        EditorWorkspace workspace = TestShell.Editor.WorkspaceFor(project);
        using IDisposable export = workspace.BeginPackageExport();
        Task close = TestShell.Project.CloseAllProjectsAsync(closeProjectsOpenedWhileWaiting: true);
        Task<ProjectSession?> open = TestShell.Project.EnsureSessionAsync(otherFile);
        bool openedWhileWaiting = PumpUntil(
            () => open.IsCompleted && TestShell.Project.Sessions.ActiveSession.Value?.IsAt(otherFile) == true,
            TimeSpan.FromSeconds(10)
        );

        export.Dispose();
        bool closed = PumpUntil(() => close.IsCompleted, TimeSpan.FromSeconds(15));
        await close.WaitAsync(TimeSpan.FromSeconds(15));
        await open.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Multiple(() =>
        {
            Assert.That(openedWhileWaiting, Is.True);
            Assert.That(closed, Is.True);
            Assert.That(TestShell.Project.Sessions.Sessions, Is.Empty);
            Assert.That(TestShell.Project.Sessions.Find(project), Is.Null);
            Assert.That(TestShell.Project.Sessions.Find(otherFile), Is.Null);
        });
    }

    // An export that begins after the close's wait outside the transition is found again once the close holds the
    // transition: the close gives the transition up again instead of waiting for the export under it.
    [AvaloniaTest]
    public async Task A_close_target_that_gains_an_export_while_the_close_waits_does_not_hold_the_transition()
    {
        (Project project, _, _) = await OpenProjectAsync();
        string projectFile = project.Uri!.LocalPath;
        string otherFile = await CreateClosedProjectAsync("gains-export");
        await TestShell.Project.EnsureSessionAsync(projectFile);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));

        EditorWorkspace workspace = TestShell.Editor.WorkspaceFor(project);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeExport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? export = null;
        bool exportReleased = false;
        // An export sets up inside the transition and keeps its guard while it works outside it.
        Task setup = TestShell.Project.RunExclusiveOfTransitionsAsync(async () =>
        {
            holding.TrySetResult();
            await takeExport.Task;
            export = workspace.BeginPackageExport();
        });
        try
        {
            await holding.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // The close finds no barrier outside the transition and queues; the export begins before it gets there.
            Task close = TestShell.Project.CloseProjectAsync();
            Task<ProjectSession?> open = TestShell.Project.EnsureSessionAsync(otherFile);
            takeExport.TrySetResult();
            await setup.WaitAsync(TimeSpan.FromSeconds(10));

            bool switched = PumpUntil(
                () => open.IsCompleted && TestShell.Project.Sessions.ActiveSession.Value?.IsAt(otherFile) == true,
                TimeSpan.FromSeconds(10)
            );

            export!.Dispose();
            exportReleased = true;
            bool closed = PumpUntil(() => close.IsCompleted, TimeSpan.FromSeconds(15));
            await close.WaitAsync(TimeSpan.FromSeconds(15));
            ProjectSession? opened = await open.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Multiple(() =>
            {
                Assert.That(switched, Is.True, "The close must not wait for the export while holding the transition.");
                Assert.That(closed, Is.True);
                Assert.That(opened, Is.Not.Null);
                Assert.That(TestShell.Project.Sessions.Find(project), Is.Null);
                Assert.That(TestShell.Project.Sessions.ActiveSession.Value, Is.SameAs(opened));
            });
        }
        finally
        {
            // A failed wait must release the setup task and the export guard, or the fixture's next test inherits them.
            takeExport.TrySetResult();
            if (!exportReleased)
                export?.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task A_guard_that_fails_to_release_still_lets_the_export_guard_go_and_the_project_close()
    {
        (Project project, _, _) = await OpenProjectAsync();
        EditorWorkspace workspace = TestShell.Editor.WorkspaceFor(project);
        var guards = new Stack<IDisposable>();
        guards.Push(workspace.BeginPackageExport());
        guards.Push(Disposable.Create(() => throw new InvalidOperationException("release failed")));

        var failure = Assert.Throws<AggregateException>(() =>
            MainViewModel.ReleaseExportGuards(guards, null, NullLogger.Instance)
        );
        Assert.That(failure!.InnerExceptions.Single().Message, Is.EqualTo("release failed"));
        Assert.That(guards, Is.Empty);

        Assert.That(
            await TestShell
                .Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.DiscardChanges)
                .WaitAsync(TimeSpan.FromSeconds(15)),
            Is.True
        );
    }

    [AvaloniaTest]
    public async Task A_project_replaced_while_the_picker_was_open_is_not_exported()
    {
        (Project previous, _, string output) = await OpenProjectAsync();
        await OpenProjectAsync();

        ExportResult result = await TestShell.MainViewModel.ExportProjectAsync(previous, output);

        Assert.That(result.Success, Is.False);
        Assert.That(File.Exists(output), Is.False);
    }

    [AvaloniaTest]
    public async Task Cancellation_while_waiting_for_a_writer_releases_the_export_guards()
    {
        (Project project, EditViewModel editor, string output) = await OpenProjectAsync();
        using var cancellation = new CancellationTokenSource();
        using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None))
        {
            Task<ExportResult> export = TestShell.MainViewModel.ExportProjectAsync(
                project,
                output,
                cancellationToken: cancellation.Token
            );
            Assert.That(export.IsCompleted, Is.False);
            cancellation.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() => export);
        }

        Assert.That(editor.IsEnabled.Value, Is.True);
        Assert.That(File.Exists(output), Is.False);
        Assert.That(
            (
                await TestShell.MainViewModel.ExportProjectAsync(project, output).WaitAsync(TimeSpan.FromSeconds(15))
            ).Success,
            Is.True
        );
    }

    private static async Task<(Project Project, EditViewModel Editor, string Output)> OpenProjectAsync()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        bool enable = config.EnableForNewProjects.Value;
        try
        {
            config.EnableForNewProjects.Value = false;
            string root = TestShell.NewWorkspace("package-export-" + Guid.NewGuid().ToString("N"));
            Project project = (
                await TestShell.Project.CreateProject(64, 64, new Rational(30), 44100, "Project", root)
            )!;
            TestShell.Editor.ActivateTabItem(project.Items.OfType<Scene>().Single());
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            await editor.SaveAsync();
            return (project, editor, Path.Combine(root, "export.beutlpkg"));
        }
        finally
        {
            config.EnableForNewProjects.Value = enable;
        }
    }

    // Writes a project to disk and leaves no session loaded for it.
    private static async Task<string> CreateClosedProjectAsync(string name)
    {
        Project project = (
            await TestShell.Project.CreateProject(
                64,
                64,
                new Rational(30),
                44100,
                name,
                TestShell.NewWorkspace($"package-export-{name}-" + Guid.NewGuid().ToString("N"))
            )
        )!;
        HeadlessTestHelpers.Settle();
        string file = project.Uri!.LocalPath;
        Assert.That(
            await TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.SaveChanges),
            Is.True
        );
        HeadlessTestHelpers.Settle();
        return file;
    }

    private static async Task<Project> ImportAsync(string archive)
    {
        string destination = Path.Combine(BeutlHomeIsolation.CurrentHome!, "imported-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(destination);
        return (await ProjectPackageService.Current.ImportAsync(archive, destination))!;
    }

    // Runs the dispatcher from inside a synchronous export callback until done is true or timeout passes.
    private static bool PumpUntil(Func<bool> done, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!done() && stopwatch.Elapsed < timeout)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }

        return done();
    }

    private sealed class InlineProgress(Action<(string Message, double Progress)> report)
        : IProgress<(string Message, double Progress)>
    {
        public void Report((string Message, double Progress) value) => report(value);
    }
}
