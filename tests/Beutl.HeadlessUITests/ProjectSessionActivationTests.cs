using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Opening a project activates its session and leaves the one that was active loaded with its edits.
[TestFixture]
public class ProjectSessionActivationTests
{
    private bool _oldAutoCommitOnClose;
    private bool _oldAutoSaveSuppressed;

    private static ProjectSessionRegistry Registry => TestShell.Project.Sessions;

    [SetUp]
    public void SuppressBackgroundSaves()
    {
        // A version-control snapshot or an autosave would write the edits these tests expect to stay in memory.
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
    public async Task Opening_a_second_project_keeps_the_first_loaded()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("first");
            string second = await CreateClosedProjectAsync("second");

            await TestShell.Project.OpenProject(first);
            Project firstProject = TestShell.Project.CurrentProject.Value!;
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();

            Project secondProject = TestShell.Project.CurrentProject.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(secondProject.Uri!.LocalPath, Is.EqualTo(second));
                Assert.That(
                    Registry.Sessions.Select(s => s.Project),
                    Is.EqualTo(new[] { firstProject, secondProject })
                );
                Assert.That(Registry.ActiveSession.Value!.Project, Is.SameAs(secondProject));
                Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { firstProject, secondProject }));
                Assert.That(firstProject.HierarchicalParent, Is.SameAs(BeutlApplication.Current));
                // The editor shows the active session only; the first one's tabs wait aside.
                Assert.That(
                    TestShell.Editor.TabItems.Select(t => t.Context.Value.Object),
                    Is.EqualTo(secondProject.Items)
                );
                Assert.That(TestShell.Editor.HasInactiveTabs(firstProject), Is.True);
                Assert.That(TestShell.Configuration.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(second));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // What was read to check the project is what gets loaded: leaving the active project writes nothing of it.
    [AvaloniaTest]
    public async Task Switching_to_an_unloaded_project_reads_it_once_and_leaving_writes_none_of_it()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        config.AutoCommitOnClose.Value = true;
        EditViewModel.IsAutoSaveSuppressedForTesting = false;
        try
        {
            string first = await CreateClosedProjectAsync("leaving");
            string second = await CreateClosedProjectAsync("arriving");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
            editor.HistoryManager.Commit();

            var before = Files();
            string? project = null;
            void Deactivated(ProjectService.ProjectTransitionCommit commit)
            {
                if (commit.Change != ProjectService.ProjectSessionChange.Deactivated)
                    return;

                Assert.That(Files(), Is.EqualTo(before));
                // A second read of the file would fail from here on.
                project = File.ReadAllText(second);
                File.WriteAllText(second, "not a project");
            }

            TestShell.Project.TransitionCommitted += Deactivated;
            try
            {
                await TestShell.Project.OpenProject(second);
                HeadlessTestHelpers.Settle();
            }
            finally
            {
                TestShell.Project.TransitionCommitted -= Deactivated;
                if (project is not null)
                    File.WriteAllText(second, project);
            }

            Assert.That(project, Is.Not.Null, "The first project was deactivated.");
            Assert.That(TestShell.Project.CurrentProject.Value?.Uri!.LocalPath, Is.EqualTo(second));

            (string, DateTime, string)[] Files() =>
                [
                    .. Directory
                        .EnumerateFiles(Path.GetDirectoryName(second)!, "*", SearchOption.AllDirectories)
                        .Order(StringComparer.Ordinal)
                        .Select(file =>
                            (file, File.GetLastWriteTimeUtc(file), Convert.ToHexString(File.ReadAllBytes(file)))
                        ),
                ];
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Returning_to_a_project_restores_its_edits_tabs_selection_and_history()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("returning", extraScene: true);
            string second = await CreateClosedProjectAsync("elsewhere");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            Project project = TestShell.Project.CurrentProject.Value!;
            Scene edited = project
                .Items.OfType<Scene>()
                .Single(s => Path.GetFileName(s.Uri!.LocalPath) == "extra.scene");
            TestShell.Editor.ActivateTabItem(edited);
            HeadlessTestHelpers.Settle();
            EditorTabItem selectedTab = TestShell.Editor.SelectedTabItem.Value!;
            var editor = (EditViewModel)selectedTab.Context.Value;
            EditorTabItem[] tabs = [.. TestShell.Editor.TabItems];
            MediaTime originalDuration = edited.Duration.Value;
            edited.Duration.Value = MediaTime.FromSeconds(73);
            editor.HistoryManager.Commit();
            Assert.That(editor.HistoryManager.CanUndo, Is.True);

            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            Assert.That(TestShell.Editor.TabItems, Has.None.SameAs(selectedTab));

            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(
                    TestShell.Project.CurrentProject.Value,
                    Is.SameAs(project),
                    "The model is reused, not read again."
                );
                Assert.That(TestShell.Editor.TabItems, Is.EqualTo(tabs), "The same tabs come back.");
                Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(selectedTab));
                Assert.That(selectedTab.Context.Value, Is.SameAs(editor));
                Assert.That(editor.IsDisposingOrDisposed, Is.False);
                Assert.That(edited.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
                Assert.That(editor.HasUnsavedSceneChanges, Is.True, "Switching away saved nothing.");
                Assert.That(editor.HistoryManager.CanUndo, Is.True);
                Assert.That(TestShell.Editor.HasInactiveTabs(project), Is.False);
            });

            editor.HistoryManager.Undo();
            Assert.That(edited.Duration.Value, Is.EqualTo(originalDuration), "The undo history survived the switch.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Reopening_a_loaded_file_activates_its_session_instead_of_reading_the_file()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("loaded");
            string second = await CreateClosedProjectAsync("other");
            await TestShell.Project.OpenProject(first);
            Project project = TestShell.Project.CurrentProject.Value!;
            ProjectSession session = Registry.ActiveSession.Value!;
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            // Reading the file again would now fail; activating the loaded session does not read it.
            File.WriteAllText(first, "{ invalid json");

            ProjectSession? reused = await TestShell.Project.EnsureSessionAsync(first);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(reused, Is.SameAs(session));
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(session));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
                Assert.That(Registry.Sessions, Has.Count.EqualTo(2));
            });

            // Selecting the project that is active already changes nothing either.
            Assert.That(await TestShell.Project.EnsureSessionAsync(first), Is.SameAs(session));
            Assert.That(Registry.Sessions, Has.Count.EqualTo(2));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Closing_a_session_unloads_only_that_session()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("kept");
            string second = await CreateClosedProjectAsync("closed");
            await TestShell.Project.OpenProject(first);
            ProjectSession kept = Registry.ActiveSession.Value!;
            await TestShell.Project.OpenProject(second);
            ProjectSession closed = Registry.ActiveSession.Value!;
            HeadlessTestHelpers.Settle();

            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Is.EqualTo(new[] { kept }));
                Assert.That(Registry.ActiveSession.Value, Is.Null);
                Assert.That(closed.Project.HierarchicalParent, Is.Null);
                Assert.That(kept.Project.HierarchicalParent, Is.SameAs(BeutlApplication.Current));
                Assert.That(TestShell.Editor.TabItems, Is.Empty);
                Assert.That(TestShell.Editor.HasInactiveTabs(kept.Project), Is.True);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Crash recovery reopens the last project shown, so closing it while others stay loaded points it at one of those
    // instead of at none (#4937).
    [AvaloniaTest]
    public async Task Closing_the_active_project_keeps_a_loaded_one_for_crash_recovery()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("recovery-kept");
            string second = await CreateClosedProjectAsync("recovery-closed");
            await TestShell.Project.OpenProject(first);
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            Assert.That(TestShell.Configuration.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(second));

            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            Assert.That(TestShell.Configuration.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(first));

            await TestShell.Project.CloseAllProjectsAsync();
            HeadlessTestHelpers.Settle();
            Assert.That(
                TestShell.Configuration.ViewConfig.LastOpenedProjectFile.Value,
                Is.Null,
                "Nothing is left to recover."
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Closing_an_inactive_session_saves_and_disposes_its_tabs_and_leaves_the_active_one_alone()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("background");
            string second = await CreateClosedProjectAsync("foreground");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            Project background = TestShell.Project.CurrentProject.Value!;
            Scene scene = background.Items.OfType<Scene>().Single();
            var backgroundEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            scene.Duration.Value = MediaTime.FromSeconds(41);
            backgroundEditor.HistoryManager.Commit();
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            ProjectSession foreground = Registry.ActiveSession.Value!;
            EditorTabItem[] foregroundTabs = [.. TestShell.Editor.TabItems];
            var commits = new List<(ProjectService.ProjectSessionChange Change, Project? Active)>();
            Action<ProjectService.ProjectTransitionCommit> record = commit =>
                commits.Add((commit.Change, TestShell.Project.CurrentProject.Value));
            TestShell.Project.TransitionCommitted += record;
            try
            {
                bool closed = await TestShell.Project.TryCloseProjectAsync(
                    background,
                    ProjectService.ProjectCloseIntent.SaveChanges
                );
                HeadlessTestHelpers.Settle();

                Assert.Multiple(() =>
                {
                    Assert.That(closed, Is.True);
                    Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
                    Assert.That(Registry.ActiveSession.Value, Is.SameAs(foreground));
                    Assert.That(TestShell.Editor.TabItems, Is.EqualTo(foregroundTabs));
                    Assert.That(TestShell.Editor.HasInactiveTabs(background), Is.False);
                    Assert.That(backgroundEditor.IsDisposingOrDisposed, Is.True);
                    Assert.That(
                        CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value,
                        Is.EqualTo(MediaTime.FromSeconds(41)),
                        "The edits were saved before the tabs were disposed."
                    );
                    Assert.That(
                        commits,
                        Is.EqualTo(new[] { (ProjectService.ProjectSessionChange.Closed, (Project?)foreground.Project) })
                    );
                });
            }
            finally
            {
                TestShell.Project.TransitionCommitted -= record;
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_switch_publishes_a_deactivation_and_an_activation()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("from");
            string second = await CreateClosedProjectAsync("to");
            await TestShell.Project.OpenProject(first);
            ProjectSession from = Registry.ActiveSession.Value!;
            var commits = new List<ProjectService.ProjectTransitionCommit>();
            var activeProjects = new List<Project?>();
            var closeKinds = new List<ProjectService.ProjectCloseKind>();
            Action<ProjectService.ProjectTransitionCommit> record = commit =>
            {
                commits.Add(commit);
                activeProjects.Add(TestShell.Project.CurrentProject.Value);
            };
            Func<ProjectService.ProjectCloseContext, CancellationToken, Task> observe = (context, _) =>
            {
                closeKinds.Add(context.Kind);
                Assert.That(context.Session, Is.SameAs(from));
                return Task.CompletedTask;
            };
            TestShell.Project.TransitionCommitted += record;
            TestShell.Project.ClosingPreparing += observe;
            try
            {
                await TestShell.Project.OpenProject(second);
                HeadlessTestHelpers.Settle();
            }
            finally
            {
                TestShell.Project.TransitionCommitted -= record;
                TestShell.Project.ClosingPreparing -= observe;
            }

            ProjectSession to = Registry.ActiveSession.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(closeKinds, Is.EqualTo(new[] { ProjectService.ProjectCloseKind.Deactivate }));
                Assert.That(
                    commits.Select(c => (c.Change, c.Session)),
                    Is.EqualTo(
                        new[]
                        {
                            (ProjectService.ProjectSessionChange.Deactivated, from),
                            (ProjectService.ProjectSessionChange.Activated, to),
                        }
                    )
                );
                Assert.That(activeProjects[0], Is.Null);
                Assert.That(activeProjects[1], Is.SameAs(to.Project));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_activation_of_a_loaded_session_restores_the_previous_one_and_keeps_both_loaded()
    {
        await TestReset.ResetShellAsync();
        Func<Project, Task>? reject = null;
        try
        {
            string first = await CreateClosedProjectAsync("rejected");
            string second = await CreateClosedProjectAsync("current");
            await TestShell.Project.OpenProject(first);
            ProjectSession rejected = Registry.ActiveSession.Value!;
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            ProjectSession current = Registry.ActiveSession.Value!;
            EditorTabItem[] currentTabs = [.. TestShell.Editor.TabItems];
            EditorTabItem currentSelection = TestShell.Editor.SelectedTabItem.Value!;
            reject = project =>
                ReferenceEquals(project, rejected.Project)
                    ? throw new IOException("The session cannot be activated.")
                    : Task.CompletedTask;
            TestShell.Project.Opened += reject;

            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(current));
                Assert.That(
                    Registry.Sessions,
                    Is.EqualTo(new[] { rejected, current }),
                    "A session that was loaded before stays loaded."
                );
                Assert.That(TestShell.Editor.TabItems, Is.EqualTo(currentTabs));
                Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(currentSelection));
                Assert.That(
                    TestShell.Editor.HasInactiveTabs(rejected.Project),
                    Is.True,
                    "The rolled-back session keeps its tabs aside."
                );
                Assert.That(TestShell.Configuration.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(second));
            });
        }
        finally
        {
            if (reject is not null)
                TestShell.Project.Opened -= reject;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_vetoed_deactivation_keeps_the_active_session_and_loads_nothing()
    {
        await TestReset.ResetShellAsync();
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> veto = (context, _) =>
            context.Kind == ProjectService.ProjectCloseKind.Deactivate
                ? throw new ProjectCloseAbortedException("Vetoed.")
                : Task.CompletedTask;
        try
        {
            string first = await CreateClosedProjectAsync("vetoing");
            string second = await CreateClosedProjectAsync("unreached");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            ProjectSession active = Registry.ActiveSession.Value!;
            EditorTabItem[] tabs = [.. TestShell.Editor.TabItems];
            TestShell.Project.ClosingPreparing += veto;

            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(active));
                Assert.That(Registry.Sessions, Is.EqualTo(new[] { active }));
                Assert.That(TestShell.Editor.TabItems, Is.EqualTo(tabs));
            });
        }
        finally
        {
            TestShell.Project.ClosingPreparing -= veto;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Overlapping_opens_of_two_files_load_both_and_activate_the_newer()
    {
        await TestReset.ResetShellAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? holdFile = null;
        Func<string, Task> hold = file =>
        {
            if (file != holdFile)
                return Task.CompletedTask;
            held.TrySetResult();
            return release.Task;
        };
        try
        {
            string current = await CreateClosedProjectAsync("running");
            string older = await CreateClosedProjectAsync("older");
            string newer = await CreateClosedProjectAsync("newer");
            await TestShell.Project.OpenProject(current);
            holdFile = current;
            TestShell.Project.Opening += hold;
            // Holds the transition so both requests below wait for it.
            Task running = TestShell.Project.OpenProject(current);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task<ProjectSession?> olderOpen = TestShell.Project.EnsureSessionAsync(older);
            Task<ProjectSession?> newerOpen = TestShell.Project.EnsureSessionAsync(newer);
            release.TrySetResult();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            ProjectSession? olderSession = await olderOpen.WaitAsync(TimeSpan.FromSeconds(10));
            ProjectSession? newerSession = await newerOpen.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(olderSession, Is.Not.Null, "The newer request did not cancel the older one.");
                Assert.That(newerSession, Is.Not.Null);
                Assert.That(
                    Registry.Sessions.Select(s => s.FilePath),
                    Is.EquivalentTo(new[] { current, older, newer })
                );
                Assert.That(
                    Registry.ActiveSession.Value,
                    Is.SameAs(newerSession),
                    "The newest request wins the activation."
                );
                Assert.That(
                    TestShell.Editor.TabItems.Select(t => t.Context.Value.Object),
                    Is.EqualTo(newerSession!.Project.Items)
                );
            });
        }
        finally
        {
            release.TrySetResult();
            TestShell.Project.Opening -= hold;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Overlapping_opens_of_one_file_load_it_once()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string file = await CreateClosedProjectAsync("twice");

            Task<ProjectSession?> first = TestShell.Project.EnsureSessionAsync(file);
            Task<ProjectSession?> second = TestShell.Project.EnsureSessionAsync(file);
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();

            ProjectSession session = Registry.Sessions.Single();
            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(session));
                Assert.That(second.Result, Is.SameAs(session));
                Assert.That(first.Result, Is.Null.Or.SameAs(session));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Closing_every_project_saves_and_unloads_the_background_sessions_too()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("all-first");
            string second = await CreateClosedProjectAsync("all-second");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            Project background = TestShell.Project.CurrentProject.Value!;
            Scene scene = background.Items.OfType<Scene>().Single();
            scene.Duration.Value = MediaTime.FromSeconds(29);
            ((EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value).HistoryManager.Commit();
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();

            await TestShell.Project.CloseAllProjectsAsync();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Is.Empty);
                Assert.That(BeutlApplication.Current.Projects, Is.Empty);
                Assert.That(TestShell.Editor.TabItems, Is.Empty);
                Assert.That(TestShell.Editor.InactiveTabItems, Is.Empty);
                Assert.That(
                    CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value,
                    Is.EqualTo(MediaTime.FromSeconds(29))
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Two loaded projects that contain one scene file each hold a copy of it, so closing the one that did not edit it
    // must not write its older copy over the other's save (#4878).
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Closing_a_project_does_not_write_its_unedited_copy_of_a_shared_scene(bool closeActive)
    {
        await TestReset.ResetShellAsync();
        try
        {
            string owner = await CreateClosedProjectAsync("shared-owner");
            string sharer = await CreateClosedProjectAsync("shared-sharer");
            await TestShell.Project.OpenProject(owner);
            HeadlessTestHelpers.Settle();
            Project ownerProject = TestShell.Project.CurrentProject.Value!;
            Uri sceneUri = ownerProject.Items.OfType<Scene>().Single().Uri!;
            Assert.That(
                await TestShell.Project.TryCloseProjectAsync(
                    ownerProject,
                    ProjectService.ProjectCloseIntent.SaveChanges
                ),
                Is.True
            );
            await TestShell.Project.OpenProject(sharer);
            HeadlessTestHelpers.Settle();
            Project sharerProject = TestShell.Project.CurrentProject.Value!;
            // File > Open of a scene no loaded project has adds it to the active project, which reads a copy of its own.
            TestShell.MainViewModel.MenuBar.OpenFileCore(sceneUri.LocalPath);
            HeadlessTestHelpers.Settle();
            Assert.That(sharerProject.Items.OfType<Scene>().Count(), Is.EqualTo(2));

            await TestShell.Project.OpenProject(owner);
            HeadlessTestHelpers.Settle();
            Scene shared = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
            MediaTime original = shared.Duration.Value;
            Assert.That(TestShell.Editor.TryGetTabItem(shared, out EditorTabItem? tab), Is.True);
            var editor = (EditViewModel)tab!.Context.Value;
            shared.Duration.Value = original + MediaTime.FromSeconds(17);
            editor.HistoryManager.Commit();
            Assert.That(await editor.SaveAsync(), Is.True);
            if (closeActive)
            {
                await TestShell.Project.OpenProject(sharer);
                HeadlessTestHelpers.Settle();
            }

            Assert.That(
                await TestShell.Project.TryCloseProjectAsync(
                    sharerProject,
                    ProjectService.ProjectCloseIntent.SaveChanges
                ),
                Is.True
            );
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions.Select(s => s.Project), Does.Not.Contain(sharerProject));
                Assert.That(
                    CoreSerializer.RestoreFromUri<Scene>(sceneUri).Duration.Value,
                    Is.EqualTo(original + MediaTime.FromSeconds(17)),
                    "The other project's save is still on disk."
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Creating_a_project_keeps_the_previous_one_loaded()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("before-create");
            await TestShell.Project.OpenProject(first);
            ProjectSession previous = Registry.ActiveSession.Value!;

            Project? created = await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "created",
                TestShell.NewWorkspace("created")
            );
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(created, Is.Not.Null);
                Assert.That(Registry.ActiveSession.Value!.Project, Is.SameAs(created));
                Assert.That(Registry.Sessions, Has.Count.EqualTo(2));
                Assert.That(Registry.Sessions, Does.Contain(previous));
            });

            // A project cannot be created over the files of one that is loaded.
            Project? duplicate = await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "before-create",
                Path.GetDirectoryName(Path.GetDirectoryName(first))!
            );
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(duplicate, Is.Null);
                Assert.That(Registry.ActiveSession.Value!.Project, Is.SameAs(created));
                Assert.That(Registry.Sessions, Has.Count.EqualTo(2));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_loaded_session_activates_even_after_its_file_is_gone()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("file-gone");
            string second = await CreateClosedProjectAsync("file-kept");
            await TestShell.Project.OpenProject(first);
            ProjectSession session = Registry.ActiveSession.Value!;
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            File.Delete(first);

            ProjectSession? activated = await TestShell.Project.EnsureSessionAsync(first);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(activated, Is.SameAs(session));
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(session));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Closing_a_session_a_running_switch_deactivates_does_not_cancel_another_open()
    {
        await TestReset.ResetShellAsync();
        var deactivating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ProjectSession? closing = null;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> hold = (context, _) =>
        {
            if (
                context.Kind != ProjectService.ProjectCloseKind.Deactivate
                || !ReferenceEquals(context.Session, closing)
            )
                return Task.CompletedTask;
            deactivating.TrySetResult();
            return release.Task;
        };
        try
        {
            string a = await CreateClosedProjectAsync("switch-closed");
            string b = await CreateClosedProjectAsync("switch-target");
            string c = await CreateClosedProjectAsync("switch-later");
            await TestShell.Project.OpenProject(a);
            closing = Registry.ActiveSession.Value!;
            TestShell.Project.ClosingPreparing += hold;

            Task switching = TestShell.Project.OpenProject(b);
            await deactivating.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Both requested while A is still the active session, which the running switch is deactivating.
            Task<ProjectSession?> later = TestShell.Project.EnsureSessionAsync(c);
            Task<bool> close = TestShell.Project.TryCloseProjectAsync(
                closing.Project,
                ProjectService.ProjectCloseIntent.DiscardChanges
            );
            release.TrySetResult();
            await switching.WaitAsync(TimeSpan.FromSeconds(10));
            bool closed = await close.WaitAsync(TimeSpan.FromSeconds(10));
            ProjectSession? laterSession = await later.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(closed, Is.True);
                Assert.That(Registry.Sessions, Does.Not.Contain(closing));
                Assert.That(
                    laterSession,
                    Is.Not.Null,
                    "Closing a session that was becoming inactive canceled the open."
                );
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(laterSession));
            });
        }
        finally
        {
            release.TrySetResult();
            TestShell.Project.ClosingPreparing -= hold;
            await TestReset.ResetShellAsync();
        }
    }

    // A project requested after the close began keeps its open request when the close takes the transition; the
    // close supersedes only the requests made before it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_newer_open_survives_a_close_transition(bool closeByProject)
    {
        await TestReset.ResetShellAsync();
        try
        {
            string current = await CreateClosedProjectAsync("close-current");
            string newer = await CreateClosedProjectAsync("close-newer");
            await TestShell.Project.OpenProject(current);
            HeadlessTestHelpers.Settle();
            ProjectSession closing = Registry.ActiveSession.Value!;
            Assert.That(closing.FilePath, Is.EqualTo(current));

            (Task holding, TaskCompletionSource release) = await HoldTransitionAsync();
            Task<bool>? closingByProject = null;
            try
            {
                Task close;
                if (closeByProject)
                {
                    closingByProject = TestShell.Project.TryCloseProjectAsync(
                        closing.Project,
                        ProjectService.ProjectCloseIntent.DiscardChanges
                    );
                    close = closingByProject;
                }
                else
                {
                    close = TestShell.Project.CloseProjectAsync();
                }

                Task<ProjectSession?> open = TestShell.Project.EnsureSessionAsync(newer);
                release.TrySetResult();
                await holding.WaitAsync(TimeSpan.FromSeconds(10));
                await close.WaitAsync(TimeSpan.FromSeconds(15));
                ProjectSession? opened = await open.WaitAsync(TimeSpan.FromSeconds(15));
                HeadlessTestHelpers.Settle();

                Assert.Multiple(() =>
                {
                    Assert.That(closingByProject is null || closingByProject.Result, Is.True);
                    Assert.That(opened, Is.Not.Null);
                    Assert.That(Registry.Sessions, Does.Not.Contain(closing));
                    Assert.That(Registry.ActiveSession.Value, Is.SameAs(opened));
                });
            }
            finally
            {
                release.TrySetResult();
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_project_loaded_in_the_background_shows_its_notices_when_it_first_becomes_active()
    {
        await TestReset.ResetShellAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? holdFile = null;
        Func<string, Task> hold = file =>
        {
            if (file != holdFile)
                return Task.CompletedTask;
            held.TrySetResult();
            return release.Task;
        };
        try
        {
            (string legacy, _) = LegacyNodeTreeNoticeTests.WriteLegacyProject();
            string current = await CreateClosedProjectAsync("notice-current");
            string newer = await CreateClosedProjectAsync("notice-newer");
            using var notifications = new NotificationCapture(TestShell.Notifications);
            int Notices() =>
                notifications.All.Count(n => n.Title == Beutl.Language.MessageStrings.UnmigratedNodeTreeTitle);
            await TestShell.Project.OpenProject(current);
            holdFile = current;
            TestShell.Project.Opening += hold;
            Task running = TestShell.Project.OpenProject(current);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<ProjectSession?> background = TestShell.Project.EnsureSessionAsync(legacy);
            Task<ProjectSession?> foreground = TestShell.Project.EnsureSessionAsync(newer);
            release.TrySetResult();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            ProjectSession legacySession = (await background.WaitAsync(TimeSpan.FromSeconds(10)))!;
            await foreground.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();
            Assert.That(Registry.ActiveSession.Value, Is.Not.SameAs(legacySession));
            Assert.That(Notices(), Is.Zero, "The project is not shown yet.");

            await TestShell.Project.EnsureSessionAsync(legacy);
            HeadlessTestHelpers.Settle();
            Assert.That(Notices(), Is.EqualTo(1));

            await TestShell.Project.EnsureSessionAsync(newer);
            await TestShell.Project.EnsureSessionAsync(legacy);
            HeadlessTestHelpers.Settle();
            Assert.That(Notices(), Is.EqualTo(1), "A session shows its notices once.");
        }
        finally
        {
            release.TrySetResult();
            TestShell.Project.Opening -= hold;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_project_loaded_in_the_background_becomes_active_when_the_newer_request_fails()
    {
        await TestReset.ResetShellAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? holdFile = null;
        Func<string, Task> hold = file =>
        {
            if (file != holdFile)
                return Task.CompletedTask;
            held.TrySetResult();
            return release.Task;
        };
        try
        {
            string current = await CreateClosedProjectAsync("deferred-current");
            string older = await CreateClosedProjectAsync("deferred-older");
            string newer = Path.Combine(TestShell.NewWorkspace("deferred-broken"), "broken.bep");
            File.WriteAllText(newer, "{ invalid json");
            await TestShell.Project.OpenProject(current);
            holdFile = current;
            TestShell.Project.Opening += hold;
            Task running = TestShell.Project.OpenProject(current);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task<ProjectSession?> olderOpen = TestShell.Project.EnsureSessionAsync(older);
            Task<ProjectSession?> newerOpen = TestShell.Project.EnsureSessionAsync(newer);
            release.TrySetResult();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            ProjectSession? olderSession = await olderOpen.WaitAsync(TimeSpan.FromSeconds(10));
            ProjectSession? newerSession = await newerOpen.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(newerSession, Is.Null);
                Assert.That(olderSession, Is.Not.Null);
                Assert.That(
                    Registry.ActiveSession.Value,
                    Is.SameAs(olderSession),
                    "The project requested before the one that failed becomes active."
                );
            });
        }
        finally
        {
            release.TrySetResult();
            TestShell.Project.Opening -= hold;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task An_inactive_close_aborted_after_its_handlers_keeps_the_tabs_and_unsaved_edits()
    {
        await TestReset.ResetShellAsync();
        using var cancellation = new CancellationTokenSource();
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> cancelAfterHandlers = (_, _) =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };
        try
        {
            string first = await CreateClosedProjectAsync("abort-background");
            string second = await CreateClosedProjectAsync("abort-foreground");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            ProjectSession background = Registry.ActiveSession.Value!;
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            scene.Duration.Value = MediaTime.FromSeconds(37);
            editor.HistoryManager.Commit();
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            TestShell.Project.Closing += cancelAfterHandlers;

            Exception? failure = null;
            try
            {
                await TestShell.Project.TryCloseProjectAsync(
                    background.Project,
                    ProjectService.ProjectCloseIntent.DiscardChanges,
                    cancellation.Token
                );
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            HeadlessTestHelpers.Settle();
            Assert.That(failure, Is.InstanceOf<OperationCanceledException>());

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
                Assert.That(editor.IsDisposingOrDisposed, Is.False);
                Assert.That(editor.HasUnsavedSceneChanges, Is.True);
                Assert.That(editor.HistoryManager.CanUndo, Is.True);
            });
        }
        finally
        {
            TestShell.Project.Closing -= cancelAfterHandlers;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_save_vetoes_closing_an_inactive_session_and_keeps_its_tabs()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("veto-background");
            string second = await CreateClosedProjectAsync("veto-foreground");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            ProjectSession background = Registry.ActiveSession.Value!;
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            background.Project.Items.OfType<Scene>().Single().Duration.Value = MediaTime.FromSeconds(19);
            editor.HistoryManager.Commit();
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();

            bool closed;
            using var notifications = new NotificationCapture(TestShell.Notifications);
            using (
                StorageWriteTransaction.InjectFaultsForTesting(
                    (_, _) => throw new IOException("Injected save failure.")
                )
            )
            {
                closed = await TestShell.Project.TryCloseProjectAsync(
                    background.Project,
                    ProjectService.ProjectCloseIntent.SaveChanges
                );
            }

            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(closed, Is.False);
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
                Assert.That(editor.IsDisposingOrDisposed, Is.False);
                Assert.That(editor.HasUnsavedSceneChanges, Is.True);
                // The project is in the background, so the notice names it (#4920).
                Assert.That(
                    notifications.All.Where(n => n.Type == NotificationType.Error).Select(n => n.Title),
                    Is.EqualTo(new[] { Path.GetFileNameWithoutExtension(first) })
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A close the user asked for asks, naming the project, whether to go on without the edits a failed save kept (#4920).
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_failed_save_asks_whether_to_close_a_background_project_without_saving(bool accept)
    {
        await TestReset.ResetShellAsync();
        var asked = new List<string>();
        using IDisposable answer = AnswerCloseWithoutSaving(accept, asked);
        try
        {
            (ProjectSession background, EditViewModel editor) = await OpenEditedProjectAsync("unsaved-background");
            await TestShell.Project.OpenProject(await CreateClosedProjectAsync("unsaved-foreground"));
            HeadlessTestHelpers.Settle();

            bool closed;
            using (
                StorageWriteTransaction.InjectFaultsForTesting(
                    (_, _) => throw new IOException("Injected save failure.")
                )
            )
            {
                closed = await TestShell.Project.TryCloseProjectAsync(
                    background.Project,
                    ProjectService.ProjectCloseIntent.SaveChanges
                );
            }

            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(asked, Is.EqualTo(new[] { background.FilePath }));
                Assert.That(closed, Is.EqualTo(accept));
                Assert.That(Registry.Sessions.Contains(background), Is.EqualTo(!accept));
                Assert.That(editor.IsDisposingOrDisposed, Is.EqualTo(accept));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Quitting closes every project the same way, the one on screen last.
    [AvaloniaTest]
    public async Task A_quit_can_close_the_projects_that_cannot_be_saved_without_saving_them()
    {
        await TestReset.ResetShellAsync();
        var asked = new List<string>();
        using IDisposable answer = AnswerCloseWithoutSaving(true, asked);
        try
        {
            (ProjectSession background, _) = await OpenEditedProjectAsync("quit-background");
            (ProjectSession foreground, _) = await OpenEditedProjectAsync("quit-foreground");

            using (
                StorageWriteTransaction.InjectFaultsForTesting(
                    (_, _) => throw new IOException("Injected save failure.")
                )
            )
            {
                await TestShell.Project.CloseAllProjectsAsync();
            }

            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(asked, Is.EqualTo(new[] { background.FilePath, foreground.FilePath }));
                Assert.That(Registry.Sessions, Is.Empty);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // An idle unload is no close the user asked for: it asks nothing and keeps the edits.
    [AvaloniaTest]
    public async Task An_automatic_close_never_asks_to_close_without_saving()
    {
        await TestReset.ResetShellAsync();
        var asked = new List<string>();
        using IDisposable answer = AnswerCloseWithoutSaving(true, asked);
        try
        {
            (ProjectSession background, EditViewModel editor) = await OpenEditedProjectAsync("automatic-background");
            await TestShell.Project.OpenProject(await CreateClosedProjectAsync("automatic-foreground"));
            HeadlessTestHelpers.Settle();

            bool closed;
            using (
                StorageWriteTransaction.InjectFaultsForTesting(
                    (_, _) => throw new IOException("Injected save failure.")
                )
            )
            {
                closed = await TestShell.Project.TryCloseUnattendedAsync(
                    background.Project,
                    new ProjectService.UnattendedClose(_ => false)
                );
            }

            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(asked, Is.Empty);
                Assert.That(closed, Is.False);
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(editor.HasUnsavedSceneChanges, Is.True);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_deactivation_vetoed_after_the_tabs_were_put_aside_puts_them_back()
    {
        await TestReset.ResetShellAsync();
        // Runs after the editor host, which subscribed first and has put the tabs aside by now.
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> veto = (context, _) =>
            context.Kind == ProjectService.ProjectCloseKind.Deactivate
                ? throw new ProjectCloseAbortedException("Vetoed.")
                : Task.CompletedTask;
        try
        {
            string first = await CreateClosedProjectAsync("late-veto");
            string second = await CreateClosedProjectAsync("late-veto-target");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            ProjectSession active = Registry.ActiveSession.Value!;
            EditorTabItem[] tabs = [.. TestShell.Editor.TabItems];
            EditorTabItem selected = TestShell.Editor.SelectedTabItem.Value!;
            TestShell.Project.Closing += veto;

            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(active));
                Assert.That(Registry.Sessions, Is.EqualTo(new[] { active }));
                Assert.That(TestShell.Editor.TabItems, Is.EqualTo(tabs));
                Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(selected));
                Assert.That(TestShell.Editor.HasInactiveTabs(active.Project), Is.False);
            });
        }
        finally
        {
            TestShell.Project.Closing -= veto;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Returning_to_a_project_closes_the_tab_of_a_scene_removed_while_it_was_inactive()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("removed-scene", extraScene: true);
            string second = await CreateClosedProjectAsync("removed-scene-other");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            Project project = TestShell.Project.CurrentProject.Value!;
            Scene kept = project.Items.OfType<Scene>().First(s => Path.GetFileName(s.Uri!.LocalPath) != "extra.scene");
            Scene removed = project
                .Items.OfType<Scene>()
                .Single(s => Path.GetFileName(s.Uri!.LocalPath) == "extra.scene");
            TestShell.Editor.ActivateTabItem(kept);
            TestShell.Editor.ActivateTabItem(removed);
            HeadlessTestHelpers.Settle();
            Assert.That(TestShell.Editor.TryGetTabItem(removed, out EditorTabItem? removedTab), Is.True);
            var removedEditor = (EditViewModel)removedTab!.Context.Value;
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            project.Items.Remove(removed);

            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Editor.TabItems.Select(t => t.Context.Value.Object), Is.EqualTo(new[] { kept }));
                Assert.That(removedEditor.IsDisposingOrDisposed, Is.True);
                // The selected scene is gone, so the project shows the scene it has.
                Assert.That(TestShell.Editor.SelectedTabItem.Value?.Context.Value?.Object, Is.SameAs(kept));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // An editor's notice outlives a switch, so its action brings its own project back instead of opening a second
    // editor for the scene among the active project's tabs (#4888).
    [AvaloniaTest]
    public async Task A_notice_of_a_project_in_the_background_shows_its_scene_in_that_project()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("notice-owner");
            string second = await CreateClosedProjectAsync("notice-other");
            using var notifications = new NotificationCapture(TestShell.Notifications);
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            ProjectSession owner = Registry.ActiveSession.Value!;
            EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
            var editor = (EditViewModel)tab.Context.Value;
            Scene scene = editor.Scene;
            string missing = Path.Combine(TestShell.NewWorkspace("notice-media"), "missing.png");
            using (editor.HistoryManager.SuppressRecording())
            {
                var element = new Element { Length = { Value = MediaTime.FromSeconds(3) } };
                element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(missing) } });
                scene.Children.Add(element);
            }

            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            Notification warning = notifications.All.Single(n => n.Title == Beutl.Language.MissingMediaStrings.Title);
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            ProjectSession other = Registry.ActiveSession.Value!;

            warning.Actions![0].Callback();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => editor.FindToolTab<MissingMediaViewModel>() is not null,
                message: "The repair tool did not open."
            );
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(owner));
                Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(tab));
                Assert.That(
                    TestShell.Editor.TabItems.Count(item => ReferenceEquals(item.Context.Value?.Object, scene)),
                    Is.EqualTo(1)
                );
                Assert.That(
                    TestShell.Editor.TryGetInactiveTabs(other.Project, out EditorService.InactiveTabSet? aside),
                    Is.True
                );
                Assert.That((aside?.Items ?? []).Select(item => item.Context.Value?.Object), Has.None.SameAs(scene));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A late continuation of an editor put aside, such as the repair tool's scan, cannot open its scene among the tabs
    // of the active project (#4888).
    [AvaloniaTest]
    public async Task A_scene_of_a_project_in_the_background_does_not_open_among_the_active_tabs()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("aside-scene");
            string second = await CreateClosedProjectAsync("aside-active");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            Scene scene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            EditorTabItem[] tabs = [.. TestShell.Editor.TabItems];
            EditorTabItem? selected = TestShell.Editor.SelectedTabItem.Value;

            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Editor.TabItems, Is.EqualTo(tabs));
                Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(selected));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Added to the active project, the scene would be a second model of its file, and the last save would win.
    [AvaloniaTest]
    public async Task Opening_the_file_of_a_scene_in_the_background_shows_it_in_its_own_project()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("open-file-owner");
            string second = await CreateClosedProjectAsync("open-file-other");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            ProjectSession owner = Registry.ActiveSession.Value!;
            EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
            var editor = (EditViewModel)tab.Context.Value;
            Scene scene = editor.Scene;
            scene.Duration.Value = MediaTime.FromSeconds(73);
            editor.HistoryManager.Commit();
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            Project other = TestShell.Project.CurrentProject.Value!;
            ProjectItem[] otherItems = [.. other.Items];
            string otherFile = File.ReadAllText(second);

            TestShell.MainViewModel.MenuBar.OpenFileCore(scene.Uri!.LocalPath);
            HeadlessTestHelpers.Settle();
            Assert.That(other.Items, Is.EqualTo(otherItems), "Nothing was added to the project shown before.");
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                    TestShell.Project.CurrentTransition is null
                    && ReferenceEquals(TestShell.Editor.SelectedTabItem.Value, tab),
                message: "The scene was not shown in its own project."
            );

            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(owner));
                Assert.That(tab.Context.Value, Is.SameAs(editor), "The editor that holds the unsaved edit is shown.");
                Assert.That(editor.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
                Assert.That(
                    TestShell.Editor.TabItems.Count(item => ReferenceEquals(item.Context.Value?.Object, scene)),
                    Is.EqualTo(1)
                );
                Assert.That(File.ReadAllText(second), Is.EqualTo(otherFile));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Keeps the window's transition busy until the returned source is set, so requests made meanwhile queue behind it.
    private static async Task<(Task Holding, TaskCompletionSource Release)> HoldTransitionAsync()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task holding = TestShell.Project.RunExclusiveOfTransitionsAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return (holding, release);
    }

    // Answers the editor's question whether to close a project without saving, and records which project it named.
    private static IDisposable AnswerCloseWithoutSaving(bool accept, List<string> asked)
    {
        EditorHostViewModel host = TestShell.MainViewModel.EditorHost;
        Func<string, CancellationToken, Task<bool>> previous = host.ConfirmCloseWithoutSavingAsync;
        host.ConfirmCloseWithoutSavingAsync = (project, _) =>
        {
            asked.Add(project);
            return Task.FromResult(accept);
        };
        return System.Reactive.Disposables.Disposable.Create(() => host.ConfirmCloseWithoutSavingAsync = previous);
    }

    // Opens a project written to disk and gives its scene an edit that is not saved yet.
    private static async Task<(ProjectSession Session, EditViewModel Editor)> OpenEditedProjectAsync(string name)
    {
        await TestShell.Project.OpenProject(await CreateClosedProjectAsync(name));
        HeadlessTestHelpers.Settle();
        ProjectSession session = Registry.ActiveSession.Value!;
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        session.Project.Items.OfType<Scene>().Single().Duration.Value = MediaTime.FromSeconds(19);
        editor.HistoryManager.Commit();
        return (session, editor);
    }

    // Writes a project to disk and leaves no session loaded for it.
    // A project that was opened is in the recent files as well as the recent projects. Picked from the recent files, it
    // opens as a project; read as a scene, it failed with an error and opened nothing.
    [AvaloniaTest]
    public async Task A_project_picked_from_the_recent_files_opens_as_a_project()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string file = await CreateClosedProjectAsync("recent-file");
            Assert.That(TestShell.Configuration.ViewConfig.RecentFiles, Does.Contain(file));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);

            await TestShell.MainViewModel.MenuBar.OpenRecentFileCoreAsync(file);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(file));
                Assert.That(Registry.ActiveSession.Value?.Project, Is.SameAs(TestShell.Project.CurrentProject.Value));
                Assert.That(TestShell.Configuration.ViewConfig.RecentProjects[0], Is.EqualTo(file));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static async Task<string> CreateClosedProjectAsync(string name, bool extraScene = false)
    {
        Project project = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                name,
                TestShell.NewWorkspace($"session-activation-{name}")
            )
        )!;
        if (extraScene)
        {
            Scene scene = project.Items.OfType<Scene>().Single();
            var extra = new Scene(320, 180, "extra")
            {
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "extra.scene")),
            };
            CoreSerializer.StoreToUri(extra, extra.Uri);
            project.Items.Add(extra);
            CoreSerializer.StoreToUri(project, project.Uri!);
        }

        HeadlessTestHelpers.Settle();
        string file = project.Uri!.LocalPath;
        Assert.That(
            await TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.SaveChanges),
            Is.True
        );
        HeadlessTestHelpers.Settle();
        return file;
    }
}
