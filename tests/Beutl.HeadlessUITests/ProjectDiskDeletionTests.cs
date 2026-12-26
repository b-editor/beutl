using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// "Delete from Disk" in the start page's recent list: what it deletes, what it refuses to touch, and
// that it cannot interleave with a project transition.
[TestFixture]
public class ProjectDiskDeletionTests
{
    private static string NewWorkspace(string name) => TestShell.NewWorkspace(Path.Combine("disk-deletion", name));

    private static async Task<(string ProjectFile, string SceneFile)> CreateClosedProjectAsync(
        string name,
        string location
    )
    {
        Project project = (await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, name, location))!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        string sceneFile = project.Items.OfType<Scene>().Single().Uri!.LocalPath;
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        return (projectFile, sceneFile);
    }

    private static ProjectDiskDeletion CreateDeletion(
        List<FAContentDialog> shown,
        FAContentDialogResult answer = FAContentDialogResult.Primary
    )
    {
        return new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = dialog =>
            {
                shown.Add(dialog);
                return Task.FromResult(answer);
            },
        };
    }

    private static string DialogText(FAContentDialog dialog)
    {
        return dialog.Content is Panel panel
            ? string.Join("\n", panel.Children.OfType<TextBlock>().Select(text => text.Text))
            : dialog.Content?.ToString() ?? string.Empty;
    }

    private static string CreateFile(string path, string contents = "")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    [AvaloniaTest]
    public async Task Deletes_a_projects_own_folder_and_forgets_what_was_in_it()
    {
        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string workspace = NewWorkspace("own-folder");
        (string projectFile, string sceneFile) = await CreateClosedProjectAsync("doomed", workspace);
        string folder = Path.GetDirectoryName(projectFile)!;
        // Git keeps its objects read-only, which Windows refuses to delete as they are.
        string gitObject = CreateFile(Path.Combine(folder, ".git", "objects", "ab", "cdef"), "object");
        File.SetAttributes(gitObject, FileAttributes.ReadOnly);
        string render = CreateFile(Path.Combine(folder, "doomed", "doomed.mp4"));
        string unrelated = Path.Combine(workspace, "elsewhere", "elsewhere.scene");
        viewConfig.UpdateRecentFile(sceneFile);
        viewConfig.UpdateRecentFile(unrelated);
        var shown = new List<FAContentDialog>();
        try
        {
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.ConfirmDeleteProjectFolderFromDisk));
                Assert.That(DialogText(shown[0]), Does.Contain(folder));
                Assert.That(shown[0].DefaultButton, Is.EqualTo(FAContentDialogButton.Close));
                Assert.That(Directory.Exists(folder), Is.False);
                Assert.That(File.Exists(render), Is.False);
                Assert.That(Directory.Exists(workspace), Is.True);
                Assert.That(viewConfig.RecentProjects, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentFiles, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentFiles, Does.Not.Contain(sceneFile));
                // Missing, but not something this deletion removed.
                Assert.That(viewConfig.RecentFiles, Does.Contain(unrelated));
            });
        }
        finally
        {
            viewConfig.RecentFiles.Remove(unrelated);
        }
    }

    [AvaloniaTest]
    public async Task Deletes_a_project_whose_folder_the_active_project_shares()
    {
        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        Project active = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "overlap-active",
                NewWorkspace("overlap-active")
            )
        )!;
        HeadlessTestHelpers.Settle();
        // Saved next to the active project, so the two workspaces overlap and share their reservations.
        string projectFile = CreateFile(
            Path.Combine(Path.GetDirectoryName(active.Uri!.LocalPath)!, "neighbor.bep"),
            "{}"
        );
        viewConfig.UpdateRecentProject(projectFile);
        var shown = new List<FAContentDialog>();
        try
        {
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(
                    File.Exists(projectFile),
                    Is.False,
                    "The overlapping active workspace does not block the deletion."
                );
                Assert.That(File.Exists(active.Uri!.LocalPath), Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(active));
            });
        }
        finally
        {
            viewConfig.RecentProjects.Remove(projectFile);
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Deletes_only_the_project_file_from_a_folder_it_shares()
    {
        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        // An agent can save a project straight into its output folder, next to unrelated files.
        string shared = NewWorkspace("shared-render-output");
        string projectFile = CreateFile(Path.Combine(shared, "clip.bep"), "{}");
        string render = CreateFile(Path.Combine(shared, "render.mp4"));
        string scene = CreateFile(Path.Combine(shared, "clip", "clip.scene"), "{}");
        viewConfig.UpdateRecentFile(projectFile);
        viewConfig.UpdateRecentProject(projectFile);
        viewConfig.UpdateRecentFile(scene);
        var shown = new List<FAContentDialog>();
        try
        {
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.ConfirmDeleteProjectFileFromDisk));
                Assert.That(DialogText(shown[0]), Does.Contain(projectFile));
                Assert.That(File.Exists(projectFile), Is.False);
                Assert.That(File.Exists(render), Is.True);
                Assert.That(File.Exists(scene), Is.True);
                Assert.That(viewConfig.RecentFiles, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentProjects, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentFiles, Does.Contain(scene));
            });
        }
        finally
        {
            viewConfig.RecentFiles.Remove(scene);
        }
    }

    [AvaloniaTest]
    public async Task Cancelling_the_confirmation_deletes_nothing()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("kept", NewWorkspace("cancelled"));
        // The instance the start page uses.
        ProjectDiskDeletion deletion = TestShell.MainViewModel.ProjectDiskDeletion;
        Func<FAContentDialog, Task<FAContentDialogResult>> previousConfirm = deletion.ConfirmAsync;
        int shown = 0;
        deletion.ConfirmAsync = _ =>
        {
            shown++;
            return Task.FromResult(FAContentDialogResult.None);
        };
        try
        {
            await deletion.DeleteAsync(projectFile);
        }
        finally
        {
            deletion.ConfirmAsync = previousConfirm;
        }

        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.EqualTo(1));
            Assert.That(File.Exists(projectFile), Is.True);
            Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Does.Contain(projectFile));
        });
    }

    [AvaloniaTest]
    public async Task Reports_a_failed_deletion_and_forgets_what_is_already_gone()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Keeping a folder from being removed takes an ACL change on Windows.");
            return;
        }

        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string workspace = NewWorkspace("undeletable");
        (string projectFile, _) = await CreateClosedProjectAsync("stuck", workspace);
        string folder = Path.GetDirectoryName(projectFile)!;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // What is inside the folder can go, but not the folder itself.
        File.SetUnixFileMode(workspace, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            try
            {
                File.WriteAllText(Path.Combine(workspace, "probe"), string.Empty);
                Assert.Ignore("This process can write to a folder it has no permission to write to.");
            }
            catch (UnauthorizedAccessException) { }

            await CreateDeletion([]).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(projectFile), Is.False);
                Assert.That(Directory.Exists(folder), Is.True);
                Assert.That(
                    notifications
                        .All.Where(notification => notification.Type == NotificationType.Error)
                        .Select(notification => notification.Title),
                    Does.Contain(Strings.DeleteFromDisk)
                );
                Assert.That(viewConfig.RecentProjects, Does.Not.Contain(projectFile));
            });
        }
        finally
        {
            File.SetUnixFileMode(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [AvaloniaTest]
    public async Task Keeps_the_folder_when_the_project_file_vanished_during_the_confirmation()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, string sceneFile) = await CreateClosedProjectAsync("vanished", NewWorkspace("vanished"));
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = _ =>
            {
                File.Delete(projectFile);
                return Task.FromResult(FAContentDialogResult.Primary);
            },
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await deletion.DeleteAsync(projectFile);

        Assert.Multiple(() =>
        {
            // Without its project file the folder can no longer be shown to be the project's own.
            Assert.That(File.Exists(sceneFile), Is.True);
            Assert.That(
                notifications.All.Select(notification => notification.Message),
                Does.Contain(MessageStrings.FileDoesNotExist)
            );
            Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Does.Not.Contain(projectFile));
        });
    }

    [AvaloniaTest]
    public async Task Refuses_to_delete_an_open_project()
    {
        await TestReset.ResetShellAsync();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            Project project = (
                await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "busy", NewWorkspace("open"))
            )!;
            HeadlessTestHelpers.Settle();
            string projectFile = project.Uri!.LocalPath;
            var shown = new List<FAContentDialog>();

            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Is.Empty);
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectInUseCannotDeleteFromDisk)
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Deletes_nothing_when_the_project_is_opened_again_after_its_close()
    {
        await TestReset.ResetShellAsync();
        Project project = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "closed-reopened",
                NewWorkspace("closed-reopened")
            )
        )!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        var shown = new List<FAContentDialog>();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            // The close commits, and the project is opened again before the deletion takes the gate.
            await CreateDeletion(shown)
                .DeleteAsync(projectFile, async () =>
                {
                    bool closed = await TestShell.Project.TryCloseProjectAsync(
                        project,
                        ProjectService.ProjectCloseIntent.SaveChanges
                    );
                    await TestShell.Project.OpenProject(projectFile);
                    return closed;
                });

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1), "A loaded project is offered for deletion.");
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(projectFile));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectInUseCannotDeleteFromDisk)
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Rechecks_after_the_confirmation_that_the_project_is_still_closed()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("reopened", NewWorkspace("reopened"));
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            // The project is opened again while the confirmation is showing.
            ConfirmAsync = async _ =>
            {
                await TestShell.Project.OpenProject(projectFile);
                return FAContentDialogResult.Primary;
            },
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            await deletion.DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(projectFile));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectInUseCannotDeleteFromDisk)
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Deletes_nothing_when_the_folder_changed_during_the_confirmation()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("changed", NewWorkspace("changed"));
        string folder = Path.GetDirectoryName(projectFile)!;
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            // Another project lands in the folder while the confirmation names the whole folder.
            ConfirmAsync = dialog =>
            {
                CreateFile(Path.Combine(folder, "copy", "copy.bep"), "{}");
                return Task.FromResult(FAContentDialogResult.Primary);
            },
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await deletion.DeleteAsync(projectFile);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(projectFile), Is.True);
            Assert.That(File.Exists(Path.Combine(folder, "copy", "copy.bep")), Is.True);
            Assert.That(
                notifications.All.Select(notification => notification.Message),
                Does.Contain(MessageStrings.OperationFailed)
            );
        });
    }

    // Deleting a project in the background holds off only the active project's file opens, so a render of the active
    // project does not refuse it (#4931).
    [AvaloniaTest]
    public async Task Deletes_a_project_in_the_background_while_the_active_project_renders()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync(
            "background-deleted",
            NewWorkspace("background-deleted")
        );
        (string activeFile, _) = await CreateClosedProjectAsync("rendering", NewWorkspace("rendering"));
        await TestShell.Project.OpenProject(projectFile);
        await TestShell.Project.OpenProject(activeFile);
        HeadlessTestHelpers.Settle();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        IDisposable render = TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation()!;
        try
        {
            var shown = new List<FAContentDialog>();
            await CreateDeletion(shown)
                .DeleteAsync(projectFile, () =>
                    TestShell.Project.TryCloseProjectAsync(
                        TestShell.Project.Sessions.Find(projectFile)!.Project,
                        ProjectService.ProjectCloseIntent.DiscardChanges
                    )
                );

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(projectFile), Is.False);
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(activeFile));
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Not.Contain(MessageStrings.ProjectBusyCannotDeleteFromDisk)
                );
            });
        }
        finally
        {
            render.Dispose();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Refuses_while_an_export_that_outlived_its_project_holds_the_workspace()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("exported", NewWorkspace("exporting"));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // A running export keeps its output lease after the project it renders is closed.
        IDisposable export = TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation()!;
        try
        {
            var shown = new List<FAContentDialog>();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectBusyCannotDeleteFromDisk)
                );
            });

            export.Dispose();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(projectFile), Is.False);
                // The reservation ends with the deletion.
                Assert.That(TestShell.Editor.ActiveWorkspace.Value.IsWorktreeMutationActive, Is.False);
            });
        }
        finally
        {
            export.Dispose();
        }
    }

    // The export reserves the workspace of the project it renders, which it keeps once the project is closed and the
    // editor shows another workspace.
    [AvaloniaTest]
    public async Task Refuses_while_an_export_started_before_its_project_closed_holds_the_projects_workspace()
    {
        await TestReset.ResetShellAsync();
        Project project = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "exported-own",
                NewWorkspace("exporting-own")
            )
        )!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        IDisposable export = TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation()!;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            var shown = new List<FAContentDialog>();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectBusyCannotDeleteFromDisk)
                );
            });

            export.Dispose();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.That(File.Exists(projectFile), Is.False);
        }
        finally
        {
            export.Dispose();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_slow_recent_file_does_not_hold_the_gate_or_the_workspace()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, string sceneFile) = await CreateClosedProjectAsync(
            "slow-recent",
            NewWorkspace("slow-recent")
        );
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new ManualResetEventSlim();
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = _ => Task.FromResult(FAContentDialogResult.Primary),
            // Stands in for a recent file on a disconnected network share.
            RecentFileExists = path =>
            {
                checkStarted.TrySetResult();
                releaseCheck.Wait(TimeSpan.FromSeconds(30));
                return File.Exists(path);
            },
        };
        Task deleting = deletion.DeleteAsync(projectFile);
        try
        {
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool workspaceFree;
            using (IDisposable? output = TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation())
            {
                workspaceFree = output is not null;
            }

            Task change = TestShell.Project.RunExclusiveOfTransitionsAsync(() => Task.CompletedTask);
            bool gateFree = await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(5))) == change;

            Assert.Multiple(() =>
            {
                Assert.That(Directory.Exists(Path.GetDirectoryName(projectFile)), Is.False);
                Assert.That(workspaceFree, Is.True, "The workspace must be free while recent files are checked.");
                Assert.That(gateFree, Is.True, "The transition gate must be free while recent files are checked.");
            });
        }
        finally
        {
            releaseCheck.Set();
            await deleting.WaitAsync(TimeSpan.FromSeconds(30));
            releaseCheck.Dispose();
        }

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Configuration.ViewConfig.RecentFiles, Does.Not.Contain(projectFile));
            Assert.That(TestShell.Configuration.ViewConfig.RecentFiles, Does.Not.Contain(sceneFile));
        });
    }

    [AvaloniaTest]
    public async Task Keeps_a_recent_entry_listed_again_while_the_check_runs()
    {
        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        (string projectFile, _) = await CreateClosedProjectAsync("recreated", NewWorkspace("recreated"));
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new ManualResetEventSlim();
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = _ => Task.FromResult(FAContentDialogResult.Primary),
            RecentFileExists = path =>
            {
                // Answers for the deleted project file before a new one appears at the same path.
                bool exists = File.Exists(path);
                if (path == projectFile)
                {
                    checkStarted.TrySetResult();
                    releaseCheck.Wait(TimeSpan.FromSeconds(30));
                }

                return exists;
            },
        };
        Task deleting = deletion.DeleteAsync(projectFile);
        try
        {
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // A project is created again at the deleted path while the check still runs.
            CreateFile(projectFile, "{}");
            viewConfig.UpdateRecentFile(projectFile);
            viewConfig.UpdateRecentProject(projectFile);
        }
        finally
        {
            releaseCheck.Set();
            await deleting.WaitAsync(TimeSpan.FromSeconds(30));
            releaseCheck.Dispose();
        }

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(viewConfig.RecentProjects, Does.Contain(projectFile));
                Assert.That(viewConfig.RecentFiles, Does.Contain(projectFile));
            });
        }
        finally
        {
            viewConfig.RecentFiles.Remove(projectFile);
            viewConfig.RecentProjects.Remove(projectFile);
        }
    }

    [AvaloniaTest]
    public async Task A_file_is_not_opened_while_a_deletion_holds_the_workspace()
    {
        await TestReset.ResetShellAsync();
        (_, string sceneFile) = await CreateClosedProjectAsync("reopened-scene", NewWorkspace("open-during-delete"));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // The deletion runs off the UI thread while it holds this reservation, so the start page can
        // still ask to open a scene from the folder being deleted.
        IDisposable deletion = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!;
        try
        {
            TestShell.MainViewModel.MenuBar.OpenFileCore(sceneFile);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Editor.TabItems.Select(tab => tab.FilePath.Value), Does.Not.Contain(sceneFile));
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectFilesBeingChanged)
                );
            });

            deletion.Dispose();
            TestShell.MainViewModel.MenuBar.OpenFileCore(sceneFile);
            HeadlessTestHelpers.Settle();

            Assert.That(TestShell.Editor.TabItems.Select(tab => tab.FilePath.Value), Does.Contain(sceneFile));
        }
        finally
        {
            deletion.Dispose();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_file_open_holds_off_a_worktree_mutation_until_it_is_done()
    {
        await TestReset.ResetShellAsync();
        (_, string sceneFile) = await CreateClosedProjectAsync("read-lease", NewWorkspace("read-lease"));
        bool? mutationAdmittedDuringOpen = null;
        // The tab is added from inside the open, after the file was read.
        void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            using IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
            mutationAdmittedDuringOpen ??= mutation is not null;
        }

        var tabs = (INotifyCollectionChanged)TestShell.Editor.TabItems;
        tabs.CollectionChanged += OnTabsChanged;
        try
        {
            TestShell.MainViewModel.MenuBar.OpenFileCore(sceneFile);
            HeadlessTestHelpers.Settle();
        }
        finally
        {
            tabs.CollectionChanged -= OnTabsChanged;
        }

        try
        {
            using IDisposable? afterOpen = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
            Assert.Multiple(() =>
            {
                Assert.That(mutationAdmittedDuringOpen, Is.False);
                Assert.That(afterOpen, Is.Not.Null, "The open must release the workspace when it is done.");
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_scene_is_not_created_while_a_deletion_holds_the_workspace()
    {
        await TestReset.ResetShellAsync();
        await TestShell.CreateProjectAsync("scene-during-delete-project");
        string location = NewWorkspace("scene-during-delete");
        string sceneFile = Path.Combine(location, "created", "created.scene");
        var dialog = new CreateNewSceneViewModel(TestShell.Project, TestShell.Editor);
        dialog.Location.Value = location;
        dialog.Name.Value = "created";
        await dialog.Checking;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        IDisposable deletion = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!;
        bool? mutationAdmittedDuringCreate = null;
        void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            using IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
            mutationAdmittedDuringCreate ??= mutation is not null;
        }

        var tabs = (INotifyCollectionChanged)TestShell.Editor.TabItems;
        try
        {
            await dialog.Create.ExecuteAsync();

            Assert.Multiple(() =>
            {
                Assert.That(Path.Exists(Path.GetDirectoryName(sceneFile)), Is.False);
                Assert.That(TestShell.Editor.TabItems.Select(tab => tab.FilePath.Value), Does.Not.Contain(sceneFile));
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectFilesBeingChanged)
                );
            });

            deletion.Dispose();
            tabs.CollectionChanged += OnTabsChanged;
            await dialog.Create.ExecuteAsync();
            tabs.CollectionChanged -= OnTabsChanged;

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(sceneFile), Is.True);
                Assert.That(TestShell.Editor.TabItems.Select(tab => tab.FilePath.Value), Does.Contain(sceneFile));
                Assert.That(mutationAdmittedDuringCreate, Is.False, "The creation must hold mutations off.");
            });
        }
        finally
        {
            tabs.CollectionChanged -= OnTabsChanged;
            deletion.Dispose();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Reports_a_project_file_that_is_already_gone()
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var shown = new List<FAContentDialog>();
        string missing = Path.Combine(NewWorkspace("missing"), "missing", "missing.bep");

        await CreateDeletion(shown).DeleteAsync(missing);

        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.Empty);
            Assert.That(
                notifications.All.Select(notification => notification.Message),
                Does.Contain(MessageStrings.FileDoesNotExist)
            );
        });
    }

    [Test]
    public void Keeps_a_renamed_project_folder()
    {
        string workspace = NewWorkspace("renamed");
        string projectFile = CreateFile(Path.Combine(workspace, "Wedding", "Project1.bep"), "{}");

        ProjectDiskDeletionTarget? target = ProjectDiskDeletion.Resolve(projectFile, []);

        Assert.That(target, Is.EqualTo(new ProjectDiskDeletionTarget(projectFile, projectFile, IsFolder: false)));
    }

    [Test]
    public void Keeps_a_folder_that_holds_another_project()
    {
        string workspace = NewWorkspace("nested");
        string projectFile = CreateFile(Path.Combine(workspace, "outer", "outer.bep"), "{}");
        CreateFile(Path.Combine(workspace, "outer", "copies", "copy", "COPY.BEP"), "{}");

        ProjectDiskDeletionTarget? target = ProjectDiskDeletion.Resolve(projectFile, []);

        Assert.That(target?.IsFolder, Is.False);
    }

    [Test]
    public void Keeps_a_folder_it_cannot_list_completely()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Denying a folder listing takes an ACL change on Windows.");
            return;
        }

        string workspace = NewWorkspace("unlistable");
        string projectFile = CreateFile(Path.Combine(workspace, "guarded", "guarded.bep"), "{}");
        string locked = Path.Combine(workspace, "guarded", "locked");
        // The subfolder it cannot list holds another project.
        CreateFile(Path.Combine(locked, "inner", "inner.bep"), "{}");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            try
            {
                _ = Directory.GetFileSystemEntries(locked);
                Assert.Ignore("This process can list a folder it has no permission to list.");
            }
            catch (UnauthorizedAccessException) { }

            Assert.That(ProjectDiskDeletion.Resolve(projectFile, [])?.IsFolder, Is.False);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public void Keeps_a_folder_that_holds_or_is_a_protected_folder()
    {
        string workspace = NewWorkspace("protected");
        string folder = Path.Combine(workspace, "home");
        string projectFile = CreateFile(Path.Combine(folder, "home.bep"), "{}");

        Assert.Multiple(() =>
        {
            Assert.That(ProjectDiskDeletion.Resolve(projectFile, [folder])?.IsFolder, Is.False);
            Assert.That(
                ProjectDiskDeletion.Resolve(projectFile, [Path.Combine(folder, "Documents")])?.IsFolder,
                Is.False
            );
            // A project folder inside a protected folder is still the project's own.
            Assert.That(ProjectDiskDeletion.Resolve(projectFile, [workspace])?.IsFolder, Is.True);
        });
    }

    [Test]
    public void Protects_the_folders_the_user_and_Beutl_keep()
    {
        IReadOnlyList<string> folders = ProjectDiskDeletion.GetProtectedFolders();

        Assert.Multiple(() =>
        {
            Assert.That(
                folders,
                Does.Contain(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            );
            Assert.That(folders, Does.Contain(Path.GetFullPath(Path.GetTempPath())));
            Assert.That(folders, Does.Contain(Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath())));
        });
    }

    [Test]
    public void Deletion_does_not_follow_links_out_of_the_project_folder()
    {
        string workspace = NewWorkspace("links");
        string projectFile = CreateFile(Path.Combine(workspace, "linked", "linked.bep"), "{}");
        string folder = Path.GetDirectoryName(projectFile)!;
        string outside = Path.Combine(workspace, "outside");
        string otherProject = CreateFile(Path.Combine(outside, "other", "other.bep"), "{}");
        File.SetAttributes(otherProject, FileAttributes.ReadOnly);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(folder, "media"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"Symbolic links cannot be created here: {ex.Message}");
        }

        try
        {
            ProjectDiskDeletionTarget? target = ProjectDiskDeletion.Resolve(projectFile, []);
            Assert.That(target, Is.EqualTo(new ProjectDiskDeletionTarget(projectFile, folder, IsFolder: true)));

            ProjectDiskDeletion.Delete(target!);

            Assert.Multiple(() =>
            {
                Assert.That(Directory.Exists(folder), Is.False);
                Assert.That(File.Exists(otherProject), Is.True);
                Assert.That(File.GetAttributes(otherProject).HasFlag(FileAttributes.ReadOnly), Is.True);
            });
        }
        finally
        {
            File.SetAttributes(otherProject, FileAttributes.Normal);
        }
    }

    [Test]
    public void Keeps_a_project_whose_folder_is_a_link()
    {
        string workspace = NewWorkspace("linked-folder");
        string real = Path.Combine(workspace, "real");
        CreateFile(Path.Combine(real, "alias.bep"), "{}");
        string alias = Path.Combine(workspace, "alias");
        try
        {
            Directory.CreateSymbolicLink(alias, real);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"Symbolic links cannot be created here: {ex.Message}");
        }

        string projectFile = Path.Combine(alias, "alias.bep");

        Assert.That(ProjectDiskDeletion.Resolve(projectFile, [])?.IsFolder, Is.False);
    }

    [Test]
    public void Keeps_the_folder_around_a_linked_project_file()
    {
        string workspace = NewWorkspace("linked-file");
        string realProject = CreateFile(Path.Combine(workspace, "real", "real.bep"), "{}");
        string folder = Path.Combine(workspace, "shortcut");
        string unrelated = CreateFile(Path.Combine(folder, "notes.txt"), "keep");
        string projectFile = Path.Combine(folder, "shortcut.bep");
        try
        {
            File.CreateSymbolicLink(projectFile, realProject);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"Symbolic links cannot be created here: {ex.Message}");
        }

        ProjectDiskDeletionTarget? target = ProjectDiskDeletion.Resolve(projectFile, []);
        Assert.That(target, Is.EqualTo(new ProjectDiskDeletionTarget(projectFile, projectFile, IsFolder: false)));

        ProjectDiskDeletion.Delete(target!);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(unrelated), Is.True);
            Assert.That(File.Exists(realProject), Is.True);
            Assert.That(Path.Exists(projectFile), Is.False);
        });
    }

    [Test]
    public void Deletes_read_only_folders_and_files()
    {
        string workspace = NewWorkspace("read-only");
        string projectFile = CreateFile(Path.Combine(workspace, "locked", "locked.bep"), "{}");
        string folder = Path.GetDirectoryName(projectFile)!;
        string lockedFolder = Path.Combine(folder, "pack");
        CreateFile(Path.Combine(lockedFolder, "pack-1.idx"), "index");
        File.SetAttributes(projectFile, FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(lockedFolder, "pack-1.idx"), FileAttributes.ReadOnly);
        File.SetAttributes(lockedFolder, FileAttributes.Directory | FileAttributes.ReadOnly);
        try
        {
            ProjectDiskDeletion.Delete(new ProjectDiskDeletionTarget(projectFile, folder, IsFolder: true));

            Assert.That(Directory.Exists(folder), Is.False);
        }
        finally
        {
            // Leave nothing the isolated home's cleanup cannot remove.
            if (Directory.Exists(lockedFolder))
            {
                File.SetAttributes(lockedFolder, FileAttributes.Directory);
            }
        }
    }

    [AvaloniaTest]
    public async Task Deletion_waits_for_a_running_transition_without_cancelling_a_pending_open()
    {
        await TestReset.ResetShellAsync();
        (string nextProject, _) = await CreateClosedProjectAsync("next", NewWorkspace("pending-open"));
        await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "closing", NewWorkspace("closing"));
        HeadlessTestHelpers.Settle();
        var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClosing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> blockingClosing = async (_, _) =>
        {
            closingStarted.TrySetResult();
            await releaseClosing.Task;
        };
        TestShell.Project.Closing += blockingClosing;
        try
        {
            Task closing = TestShell.Project.CloseProjectAsync();
            await closingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Requested while the close is still running, before the change below. Which of the two
            // runs first is not fixed, only that neither runs inside the other.
            Task opening = TestShell.Project.OpenProject(nextProject);
            bool? openedBeforeChange = null;
            bool? openedDuringChange = null;
            Task change = TestShell.Project.RunExclusiveOfTransitionsAsync(async () =>
            {
                openedBeforeChange = opening.IsCompleted;
                changeStarted.TrySetResult();
                await releaseChange.Task;
                openedDuringChange = opening.IsCompleted != openedBeforeChange;
            });
            await Task.Delay(100);
            HeadlessTestHelpers.Settle();
            Assert.That(changeStarted.Task.IsCompleted, Is.False, "The change must wait for the running close.");

            releaseClosing.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            await changeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Give the open every chance to run while the change still holds the gate.
            await Task.Delay(100);
            HeadlessTestHelpers.Settle();

            releaseChange.TrySetResult();
            await change.WaitAsync(TimeSpan.FromSeconds(5));
            await opening.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Multiple(() =>
            {
                Assert.That(openedDuringChange, Is.False, "The open must not run inside the change.");
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(nextProject));
            });
        }
        finally
        {
            // Both hold the transition gate; a failed assertion must not leave the reset waiting.
            releaseClosing.TrySetResult();
            releaseChange.TrySetResult();
            TestShell.Project.Closing -= blockingClosing;
            await TestReset.ResetShellAsync();
        }
    }
}
