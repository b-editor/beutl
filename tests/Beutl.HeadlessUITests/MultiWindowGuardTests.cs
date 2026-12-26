using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Api;
using Beutl.Editor;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// What must not miss the projects of another window: the checks before files change, go, or are offered as unused,
// package changes, and everything that opens a project (#5303).
[TestFixture, NonParallelizable]
public sealed class MultiWindowGuardTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task A_file_only_the_project_of_the_other_window_uses_is_in_use()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        ProjectSession owner = await TwoMainWindows.OpenProjectAsync(
            windows.First,
            TwoMainWindows.WriteProject("owner")
        );
        string resources = new ProjectAssetPaths(owner.Project).Resources;
        string saved = TwoMainWindows.WriteImage(resources, "saved.png");
        string unsaved = TwoMainWindows.WriteImage(resources, "unsaved.png");
        string history = TwoMainWindows.WriteImage(resources, "history.png");
        string background = TwoMainWindows.WriteImage(resources, "background.png");
        string standalone = TwoMainWindows.WriteImage(resources, "standalone.png");
        string unused = TwoMainWindows.WriteImage(resources, "unused.png");
        EditorService files = windows.First.EditorService;
        Assert.That(files.IsFileInUse(saved, isDirectory: false), Is.False, "Nothing uses it yet.");

        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("user-background"));
        TwoMainWindows.AddImage(TwoMainWindows.EditorOf(windows.Second).Scene, background);
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("user"));
        EditViewModel editor = TwoMainWindows.EditorOf(windows.Second);
        TwoMainWindows.AddImage(editor.Scene, saved);
        editor.HistoryManager.Commit();
        await windows.Second.MenuBar.SaveAll.ExecuteAsync();
        TwoMainWindows.AddImage(editor.Scene, unsaved);
        Element removed = TwoMainWindows.AddImage(editor.Scene, history);
        editor.HistoryManager.Commit();
        editor.Scene.Children.Remove(removed);
        editor.HistoryManager.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(files.IsFileInUse(saved, isDirectory: false), Is.True);
            Assert.That(files.IsFileInUse(unsaved, isDirectory: false), Is.True, "The edit that uses it is not saved.");
            Assert.That(files.IsFileInUse(background, isDirectory: false), Is.True);
            Assert.That(files.IsFileInUse(resources, isDirectory: true), Is.True);
            Assert.That(files.IsFileInUse(unused, isDirectory: false), Is.False);
        });

        ProjectAssetPreview preview = await files.ProjectAssets!.PreviewAsync(owner.Project, CancellationToken.None);
        Assert.That(
            preview.Unused.Select(item => (item.Path, item.Issue)),
            Is.EquivalentTo(
                new[]
                {
                    (history, (ProjectAssetIssue?)ProjectAssetIssue.EditHistory),
                    (standalone, null),
                    (unused, null),
                }
            )
        );

        // A project that a transition has closed goes on using its files, as it is about to come back.
        await using (
            ProjectService.ProjectTransitionScope transition =
                await windows.Second.ProjectService.BeginVersionControlTransitionAsync(this, CancellationToken.None)
        )
        {
            string file = windows.Second.ProjectService.CurrentProject.Value!.Uri!.LocalPath;
            await transition.CloseProjectAsync();
            Assert.That(files.IsFileInUse(saved, isDirectory: false), Is.True);
            Assert.That(
                windows.Second.EditorService.IsFileInUse(saved, isDirectory: false),
                Is.False,
                "In its own window it is closed, as a rename of its files expects."
            );
            await transition.OpenProjectAsync(file);
        }

        // A window can also have a scene open outside any project.
        await windows.Second.ProjectService.CloseAllProjectsAsync();
        HeadlessTestHelpers.Settle();
        string scene = Path.ChangeExtension(TwoMainWindows.WriteProject("outside"), null);
        windows.Second.MenuBar.OpenFileCore(Path.Combine(scene, "outside.scene"));
        HeadlessTestHelpers.Settle();
        TwoMainWindows.AddImage(TwoMainWindows.EditorOf(windows.Second).Scene, standalone);
        Assert.That(files.IsFileInUse(standalone, isDirectory: false), Is.True);
        preview = await files.ProjectAssets!.PreviewAsync(owner.Project, CancellationToken.None);
        Assert.That(preview.Unused.Select(item => item.Path), Does.Not.Contain(standalone));
    }

    // The project on its way uses the very file that is about to go. The clean-up looks once it is loaded, and finds
    // that its plan is out of date.
    [AvaloniaTest]
    public async Task Cleaning_up_assets_waits_for_a_project_the_other_window_is_opening()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string user = TwoMainWindows.WriteProject("user");
        ProjectSession owner = await TwoMainWindows.OpenProjectAsync(
            windows.First,
            TwoMainWindows.WriteProject("owner")
        );
        string image = TwoMainWindows.WriteImage(new ProjectAssetPaths(owner.Project).Resources, "wanted.png");
        await TwoMainWindows.OpenProjectAsync(windows.Second, user);
        TwoMainWindows.AddImage(TwoMainWindows.EditorOf(windows.Second).Scene, image);
        await windows.Second.MenuBar.SaveAll.ExecuteAsync();
        await windows.Second.ProjectService.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        ProjectAssetCoordinator assets = windows.First.EditorService.ProjectAssets!;
        ProjectAssetPreview preview = await assets.PreviewAsync(owner.Project, CancellationToken.None);
        ProjectAssetItem item = preview.Unused.Single(entry => entry.Path == image);
        Assert.That(item.CanApply(ProjectAssetAction.Quarantine), Is.True, "No loaded project uses it.");
        TwoMainWindows.HeldOpening opening = await windows.HoldOpeningAsync(windows.Second, user);

        Task apply = assets.ApplyAsync(
            owner.Project,
            preview,
            ProjectAssetAction.Quarantine,
            [item],
            CancellationToken.None
        );
        HeadlessTestHelpers.Settle();
        Assert.That(apply.IsCompleted, Is.False);
        Assert.That(File.Exists(image), Is.True);

        Assert.That(await opening.ReleaseAsync(), Is.Not.Null);
        await Assert.ThrowsAsync<ProjectAssetPlanChangedException>(async () => await apply.WaitAsync(s_timeout));
        Assert.That(File.Exists(image), Is.True);
    }

    [AvaloniaTest]
    public async Task While_assets_are_cleaned_up_the_other_window_opens_no_project_and_takes_no_edit()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        ProjectService other = windows.Second.ProjectService;
        string file = TwoMainWindows.WriteProject("opened-later");
        ProjectSession owner = await TwoMainWindows.OpenProjectAsync(
            windows.First,
            TwoMainWindows.WriteProject("owner")
        );
        string image = TwoMainWindows.WriteImage(new ProjectAssetPaths(owner.Project).Resources, "unused.png");
        ProjectSession shown = await TwoMainWindows.OpenProjectAsync(
            windows.Second,
            TwoMainWindows.WriteProject("shown")
        );
        EditViewModel editor = TwoMainWindows.EditorOf(windows.Second);
        ProjectAssetCoordinator assets = windows.First.EditorService.ProjectAssets!;
        ProjectAssetPreview preview = await assets.PreviewAsync(owner.Project, CancellationToken.None);
        Task<ProjectSession?>? opening = null;
        bool? waits = null,
            editable = null,
            opensFiles = null;
        // Raised once the files have moved, before anything is let go of.
        assets.AssetsChanged += () =>
        {
            opening = other.EnsureSessionAsync(file);
            waits = !opening.IsCompleted && other.CurrentTransition is null;
            editable = editor.IsEnabled.Value || new EditViewModelLiveBinding(editor).IsAlive;
            using IDisposable? open = windows.Second.EditorService.TryBeginEditorFileOpen();
            opensFiles = open is not null;
        };

        await assets
            .ApplyAsync(
                owner.Project,
                preview,
                ProjectAssetAction.Quarantine,
                [preview.Unused.Single(entry => entry.Path == image)],
                CancellationToken.None
            )
            .WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(image), Is.False);
            Assert.That(waits, Is.True);
            Assert.That(editable, Is.False);
            Assert.That(opensFiles, Is.False);
        });
        ProjectSession? opened = await opening!.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(opened?.IsAt(file), Is.True, "It opens once the clean-up is over.");
            Assert.That(other.Sessions.Sessions, Is.EqualTo(new[] { shown, opened }));
            Assert.That(editor.IsEnabled.Value, Is.True);
        });
    }

    // Each of the two windows would keep the other one waiting if a project that is being opened waited for a clean-up.
    [AvaloniaTest]
    public async Task Two_windows_that_clean_up_while_both_are_asked_for_a_project_get_through()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        using var cancellation = new CancellationTokenSource();
        var cleanUps = new List<Func<Task>>();
        foreach ((MainViewModel window, string name) in new[] { (windows.First, "first"), (windows.Second, "second") })
        {
            ProjectSession owner = await TwoMainWindows.OpenProjectAsync(
                window,
                TwoMainWindows.WriteProject($"{name}-owner")
            );
            string image = TwoMainWindows.WriteImage(new ProjectAssetPaths(owner.Project).Resources, "unused.png");
            ProjectAssetCoordinator assets = window.EditorService.ProjectAssets!;
            ProjectAssetPreview preview = await assets.PreviewAsync(owner.Project, CancellationToken.None);
            ProjectAssetItem item = preview.Unused.Single(entry => entry.Path == image);
            cleanUps.Add(() =>
                assets.ApplyAsync(owner.Project, preview, ProjectAssetAction.Quarantine, [item], cancellation.Token)
            );
        }

        string[] files = [TwoMainWindows.WriteProject("first-next"), TwoMainWindows.WriteProject("second-next")];
        Task[] work =
        [
            .. cleanUps.Select(cleanUp => cleanUp()),
            windows.First.ProjectService.EnsureSessionAsync(files[0]),
            windows.Second.ProjectService.EnsureSessionAsync(files[1]),
        ];
        try
        {
            Assert.That(work.Select(task => task.IsCompleted), Is.All.False);
            await Task.WhenAll(work).WaitAsync(s_timeout);
        }
        finally
        {
            // Windows that do wait for each other could not close either.
            cancellation.Cancel();
        }

        Assert.Multiple(() =>
        {
            Assert.That(windows.First.ProjectService.Sessions.ActiveSession.Value?.IsAt(files[0]), Is.True);
            Assert.That(windows.Second.ProjectService.Sessions.ActiveSession.Value?.IsAt(files[1]), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_project_or_a_scene_of_the_other_window_is_neither_deleted_nor_renamed()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string file = TwoMainWindows.WriteProject("theirs");
        ProjectSession theirs = await TwoMainWindows.OpenProjectAsync(windows.First, file);
        int asked = 0;
        windows.Second.ProjectDiskDeletion.ConfirmAsync = _ =>
        {
            asked++;
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        windows.Second.ProjectDiskRename.PromptNewNameAsync = _ =>
        {
            asked++;
            return Task.FromResult<string?>("renamed");
        };
        windows.Second.SceneDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("renamed");
        var messages = new List<string>();
        using var notifications = new NotificationCapture(TestShell.Notifications, shown =>
            messages.Add(shown.Message)
        );

        await windows.Second.ProjectDiskDeletion.DeleteAsync(file);
        RecentProjectItem entry = windows.Second.ProjectList.Items.Single(item => item.FullName == file);
        await windows.Second.ProjectList.DeleteFromDiskAsync(entry);
        Assert.That(await windows.Second.ProjectDiskRename.RenameAsync(file), Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.Zero, "There is nothing to decide.");
            Assert.That(
                messages,
                Is.EqualTo(
                    new[]
                    {
                        MessageStrings.ProjectInUseCannotDeleteFromDisk,
                        MessageStrings.ProjectInUseCannotDeleteFromDisk,
                        MessageStrings.ProjectInUseCannotRename,
                    }
                )
            );
            Assert.That(File.Exists(file), Is.True);
        });

        // A second project of the folder has the same scene, which the first window is editing.
        ProjectSession own = await TwoMainWindows.OpenProjectAsync(
            windows.Second,
            TwoMainWindows.CopyProject(file, "alternate")
        );
        Scene scene = own.Project.Items.OfType<Scene>().Single();
        messages.Clear();
        Assert.That(await windows.Second.SceneDiskRename.RenameAsync(own.Project, scene).WaitAsync(s_timeout), Is.Null);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(messages, Is.EqualTo(new[] { MessageStrings.SceneInUseCannotRename }));
            Assert.That(File.Exists(scene.Uri!.LocalPath), Is.True);
            Assert.That(
                windows.Second.ProjectService.Sessions.ActiveSession.Value?.FilePath,
                Is.EqualTo(own.FilePath),
                "It is open again."
            );
            Assert.That(windows.First.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(theirs));
        });
    }

    // The question was answered while the other window was opening the project. The deletion looks again once it is
    // loaded.
    [AvaloniaTest]
    public async Task A_project_the_other_window_is_opening_is_not_deleted()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string file = TwoMainWindows.WriteProject("on-its-way");
        TwoMainWindows.HeldOpening opening = await windows.HoldOpeningAsync(windows.First, file);
        windows.Second.ProjectDiskDeletion.ConfirmAsync = _ => Task.FromResult(FAContentDialogResult.Primary);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        Task deletion = windows.Second.ProjectDiskDeletion.DeleteAsync(file);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => windows.Second.ProjectService.CurrentTransition is not null,
            s_timeout
        );
        HeadlessTestHelpers.Settle();
        Assert.That(deletion.IsCompleted, Is.False);

        Assert.That(await opening.ReleaseAsync(), Is.Not.Null);
        await deletion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(notifications.Single().Message, Is.EqualTo(MessageStrings.ProjectInUseCannotDeleteFromDisk));
            Assert.That(File.Exists(file), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_package_change_saves_and_closes_the_projects_of_every_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        var scenes = new List<(Scene Scene, int Seconds)>();
        int seconds = 60;
        foreach (MainViewModel window in new[] { windows.Second, windows.First })
        {
            foreach (string name in new[] { "package-background", "package-active" })
            {
                await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject(name));
                scenes.Add((TwoMainWindows.Edit(window, ++seconds), seconds));
            }
        }

        PackageOperationHandler handler = CreateHandler(windows.First);
        Project active = windows.First.ProjectService.CurrentProject.Value!;
        Assert.That(await handler.HandleProjectCloseChoice(FAContentDialogResult.None, active), Is.False);
        Assert.That(BeutlApplication.Current.Projects, Has.Count.EqualTo(4), "Cancelling closes nothing.");

        bool closed = await handler
            .HandleProjectCloseChoice(FAContentDialogResult.Secondary, active)
            .WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.True);
            Assert.That(BeutlApplication.Current.Projects, Is.Empty);
            Assert.That(windows.Second.EditorService.TabItems, Is.Empty, "The other window closed its tabs itself.");
            foreach ((Scene scene, int expected) in scenes)
                Assert.That(TwoMainWindows.ReadDuration(scene), Is.EqualTo(MediaTime.FromSeconds(expected)));
        });

        // With nothing open in the window that asks, the projects of the others still have to go.
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("package-later"));
        Assert.That(await handler.EnsureProjectClosed().WaitAsync(s_timeout), Is.True);
        Assert.That(BeutlApplication.Current.Projects, Is.Empty);
    }

    public enum Obstacle
    {
        CannotBeSaved,
        OwnCannotBeSaved,
        OwnFileCannotBeSaved,
        Exporting,
        BeingEdited,
        BeingOpened,
    }

    [AvaloniaTest]
    public async Task A_package_change_closes_nothing_when_one_of_the_projects_cannot_close([Values] Obstacle obstacle)
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("own-background"));
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("own"));
        Scene own = TwoMainWindows.Edit(windows.First, 71);
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("other-background"));
        TwoMainWindows.Edit(windows.Second, 72);
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("other"));
        Scene other = TwoMainWindows.Edit(windows.Second, 73);
        EditViewModel editor = TwoMainWindows.EditorOf(windows.Second);
        Project[] loaded = [.. BeutlApplication.Current.Projects];
        Project active = windows.First.ProjectService.CurrentProject.Value!;
        TwoMainWindows.HeldOpening? opening =
            obstacle == Obstacle.BeingOpened
                ? await windows.HoldOpeningAsync(windows.Second, TwoMainWindows.WriteProject("on-its-way"))
                : null;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        bool closed;
        // Not from an async method, as the injected fault would not flow out of it.
        IDisposable? inTheWay = obstacle switch
        {
            Obstacle.CannotBeSaved => FailToSave(other),
            Obstacle.OwnCannotBeSaved => FailToSave(own),
            Obstacle.OwnFileCannotBeSaved => FailToSave(active),
            Obstacle.Exporting => editor.Workspace.TryBeginOutputOperation(),
            Obstacle.BeingEdited => editor.HistoryManager.BeginEdit("Drag"),
            _ => null,
        };
        using (inTheWay)
        {
            closed = await CreateHandler(windows.First)
                .HandleProjectCloseChoice(FAContentDialogResult.Secondary, active)
                .WaitAsync(s_timeout);
            HeadlessTestHelpers.Settle();
        }

        if (opening is not null)
            await opening.ReleaseAsync();
        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.False);
            Assert.That(loaded, Is.SubsetOf(BeutlApplication.Current.Projects.ToArray()));
            Assert.That(windows.First.ProjectService.CurrentProject.Value, Is.SameAs(active));
            Assert.That(editor.IsDisposingOrDisposed, Is.False);
            Assert.That(editor.HistoryManager.CanUndo, Is.True, "Its history is as it was.");
            Assert.That(
                notifications.All.Select(shown => shown.Message),
                Is.EqualTo(
                    new[]
                    {
                        obstacle is Obstacle.CannotBeSaved or Obstacle.OwnCannotBeSaved or Obstacle.OwnFileCannotBeSaved
                            ? MessageStrings.FileSaveException
                            : Strings.Output_WorkspaceBusy,
                    }
                )
            );
        });
    }

    // The save of the active project waits for the operation, which has replaced the files of the project by then, and has
    // opened it from them again.
    [AvaloniaTest]
    public async Task A_package_change_does_not_write_over_what_version_control_has_restored()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string file = TwoMainWindows.WriteProject("restored");
        await TwoMainWindows.OpenProjectAsync(windows.First, file);
        ProjectSession other = await TwoMainWindows.OpenProjectAsync(
            windows.Second,
            TwoMainWindows.WriteProject("other")
        );
        ProjectService projects = windows.First.ProjectService;
        Project active = projects.CurrentProject.Value!;
        Task<bool> closing;
        byte[] restored;
        await using (
            ProjectService.ProjectTransitionScope transition = await projects.BeginVersionControlTransitionAsync(
                this,
                CancellationToken.None
            )
        )
        using (IDisposable? mutation = windows.First.EditorService.ActiveWorkspace.Value.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            closing = CreateHandler(windows.First).HandleProjectCloseChoice(FAContentDialogResult.Secondary, active);
            HeadlessTestHelpers.Settle();
            Assert.That(closing.IsCompleted, Is.False);

            await transition.CloseProjectAsync();
            var replacement = CoreSerializer.RestoreFromUri<Project>(active.Uri!);
            replacement.Name.Value = "As it was";
            CoreSerializer.StoreToUri(replacement, replacement.Uri!, CoreSerializationMode.Write);
            restored = File.ReadAllBytes(file);
            await transition.OpenProjectAsync(file);
        }

        Assert.That(await closing.WaitAsync(s_timeout), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(file), Is.EqualTo(restored));
            Assert.That(projects.CurrentProject.Value?.Name.Value, Is.EqualTo("As it was"));
            Assert.That(windows.Second.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(other));
        });
    }

    // The shell of the tests is the window whose project Git tracks, and the other one has a second project of its
    // folder.
    [AvaloniaTest]
    public async Task Switching_branches_is_refused_while_another_window_has_a_project_in_the_folder()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project tracked = await git.CreateProjectAsync("two-windows-worktree", "tracked");
        string file = tracked.Uri!.LocalPath;
        string root = Path.GetDirectoryName(file)!;
        await GitTestSupport.RunGitAsync(git.GitPath, root, "branch", "other");
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync(keepShell: true);
        ProjectSession alternate = await TwoMainWindows.OpenProjectAsync(
            windows.First,
            TwoMainWindows.CopyProject(file, "alternate")
        );
        VersionControlCoordinator coordinator = TestShell.VersionControl;
        await HeadlessTestHelpers.WaitUntilAsync(() => coordinator.CurrentService?.Repository is not null, s_timeout);
        coordinator.ConfirmSwitchBranchAsync = (_, _) => Task.FromResult(true);
        var messages = new List<string>();
        using var notifications = new NotificationCapture(TestShell.Notifications, shown =>
            messages.Add(shown.Message)
        );

        Assert.That(await coordinator.SwitchBranchAsync("other").WaitAsync(s_timeout), Is.False);
        Assert.That(messages, Is.EqualTo(new[] { Strings.VersionControl_OtherProjectInWorktree }));

        // So is it by what the other window does with it meanwhile, as in one window.
        messages.Clear();
        using (IDisposable? export = windows.First.EditorService.WorkspaceFor(alternate).TryBeginOutputOperation())
            Assert.That(await coordinator.SwitchBranchAsync("other").WaitAsync(s_timeout), Is.False);
        Assert.That(messages, Is.EqualTo(new[] { Strings.VersionControl_WorkspaceBusy }));
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(tracked));

        // Once the other window has closed it, the branch is switched. Asked for in the middle, that window opens the
        // project afterwards, from the files of the branch.
        await windows.First.ProjectService.CloseProjectAsync();
        await GitTestSupport.RunGitAsync(git.GitPath, root, "add", "-A");
        await GitTestSupport.RunGitAsync(
            git.GitPath,
            root,
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.invalid",
            "commit",
            "-m",
            "alternate"
        );
        Task<ProjectSession?>? opening = null;
        bool? waits = null;
        coordinator.ConfirmSwitchBranchAsync = (_, _) =>
        {
            opening = windows.First.ProjectService.EnsureSessionAsync(alternate.FilePath!);
            waits = !opening.IsCompleted;
            return Task.FromResult(true);
        };
        messages.Clear();

        Assert.That(
            await coordinator.SwitchBranchAsync("other").WaitAsync(s_timeout),
            Is.True,
            string.Join("\n", messages)
        );

        Assert.That(waits, Is.True);
        // The branch does not have the file, so there is nothing to open any more.
        Assert.That(await opening!.WaitAsync(s_timeout), Is.Null);
        Assert.That(messages, Does.Contain(MessageStrings.FileDoesNotExist));
        Assert.That(TestShell.Project.CurrentProject.Value?.Uri!.LocalPath, Is.EqualTo(file));
    }

    [AvaloniaTest]
    public async Task Clicking_the_project_of_the_other_window_in_the_sidebar_keeps_the_selection()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string theirs = TwoMainWindows.WriteProject("theirs"),
            own = TwoMainWindows.WriteProject("own");
        await TwoMainWindows.OpenProjectAsync(windows.First, theirs);
        await TwoMainWindows.OpenProjectAsync(windows.Second, own);
        ProjectListViewModel list = windows.Second.ProjectList;
        list.IsExpanded.Value = true;
        string[] recent = [.. TwoMainWindows.ViewConfig.RecentProjects];
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var view = new ProjectListView { DataContext = list };
        var window = new Window
        {
            Content = view,
            Width = 300,
            Height = 400,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            ListBox box = view.FindControl<ListBox>("projectList")!;
            ListBoxItem Row(string file) =>
                box.GetRealizedContainers()
                    .OfType<ListBoxItem>()
                    .Single(item => ((RecentProjectItem)item.DataContext!).FullName == file);
            RecentProjectItem shown = Entry(own);
            Assert.That(box.SelectedItem, Is.SameAs(shown));
            Assert.That(Entry(theirs).IsLoaded.Value, Is.False, "It is not loaded in this window.");

            for (int click = 1; click <= 2; click++)
            {
                HeadlessTestHelpers.Click(Row(theirs));
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(windows.Requests, Has.Count.EqualTo(click));
                    Assert.That(windows.Requests[^1], Is.EqualTo((windows.First.ProjectService.Sessions, theirs)));
                    Assert.That(list.SelectedItem.Value, Is.SameAs(shown));
                    Assert.That(box.SelectedItem, Is.SameAs(shown));
                    Assert.That(Row(own).IsSelected, Is.True);
                    Assert.That(Row(theirs).IsSelected, Is.False);
                });
            }

            // The list is not stuck with the request that opened nothing.
            string next = TwoMainWindows.WriteProject("next");
            await TwoMainWindows.OpenProjectAsync(windows.Second, next);
            HeadlessTestHelpers.Render(3);
            Assert.That(box.SelectedItem, Is.SameAs(Entry(next)));
            Assert.That(TwoMainWindows.ViewConfig.RecentProjects, Is.EqualTo(new[] { next }.Concat(recent)));
            Assert.That(notifications.All, Is.Empty);

            // Nor does the entry go while its project is open over there.
            Assert.That(await list.RemoveAsync(Entry(theirs)), Is.False);
            Assert.That(TwoMainWindows.ViewConfig.RecentProjects, Does.Contain(theirs));
            Assert.That(windows.First.ProjectService.Sessions.ActiveSession.Value?.IsAt(theirs), Is.True);
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }

        RecentProjectItem Entry(string file) => list.Items.Single(item => item.FullName == file);
    }

    [AvaloniaTest]
    public async Task Recent_projects_and_a_clone_that_the_other_window_has_show_that_window()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        Guid repository = Guid.NewGuid();
        string theirs = TwoMainWindows.WriteProject("clone");
        string root = Path.GetDirectoryName(theirs)!;
        await GitTestSupport.RunGitAsync(git.GitPath, root, "init");
        await GitTestSupport.RunGitAsync(
            git.GitPath,
            root,
            "remote",
            "add",
            "origin",
            $"{BeutlApiApplication.BaseUrl}/api/v3/git/{repository:D}.git"
        );
        // In the background there, as the window to show is asked for the project and not for what it shows now.
        await TwoMainWindows.OpenProjectAsync(windows.First, theirs);
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("in-front"));
        ProjectSession own = await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("own"));
        string[] recent = [.. TwoMainWindows.ViewConfig.RecentProjects];
        string? lastOpened = TwoMainWindows.ViewConfig.LastOpenedProjectFile.Value;
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await windows.Second.MenuBar.OpenRecentProject.ExecuteAsync(theirs).WaitAsync(s_timeout);
        AssertShown(1);
        Assert.That(windows.Second.MenuBar.OpenRecentProject.CanExecute(), Is.True);

        var window = new Window { Width = 300, Height = 200 };
        try
        {
            window.Show();
            await windows
                .Second.RepositoryClone.OpenAsync(window, new RepositoryOpenRequest(repository, null))
                .WaitAsync(s_timeout);
            AssertShown(2);
        }
        finally
        {
            window.Close();
        }

        void AssertShown(int requests)
        {
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(windows.Requests, Has.Count.EqualTo(requests));
                Assert.That(windows.Requests[^1], Is.EqualTo((windows.First.ProjectService.Sessions, theirs)));
                Assert.That(windows.Second.ProjectService.Sessions.Sessions, Is.EqualTo(new[] { own }));
                Assert.That(windows.Second.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(own));
                Assert.That(windows.Second.ProjectService.CurrentTransition, Is.Null);
                Assert.That(TwoMainWindows.ViewConfig.RecentProjects, Is.EqualTo(recent));
                Assert.That(TwoMainWindows.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(lastOpened));
                Assert.That(notifications.All, Is.Empty);
            });
        }
    }

    // An agent works with one window, and does not move the user to another one.
    [AvaloniaTest]
    public async Task An_agent_is_told_that_another_window_has_the_project()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string theirs = TwoMainWindows.WriteProject("theirs");
        byte[] content = File.ReadAllBytes(theirs);
        await TwoMainWindows.OpenProjectAsync(windows.First, theirs);
        ProjectSession own = await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("own"));
        var gateway = new EditorProjectSessionGateway(windows.Second.ProjectService, windows.Second.EditorService);

        ReconcileException? open = await Assert.ThrowsAsync<ReconcileException>(async () =>
            await gateway.OpenProjectAsync(theirs)
        );
        ReconcileException? create = await Assert.ThrowsAsync<ReconcileException>(async () =>
            await gateway.CreateProjectAsync(
                new ProjectCreateOptions(theirs, 64, 64, new Rational(30), TimeSpan.FromSeconds(1))
            )
        );

        Assert.Multiple(() =>
        {
            foreach (ReconcileException? refused in new[] { open, create })
            {
                Assert.That(refused!.Error.Code, Is.EqualTo(ErrorCode.ValidationRejected));
                Assert.That(refused.Error.Message, Does.Contain(theirs).And.Contain("another window"));
            }

            Assert.That(windows.Requests, Is.Empty);
            Assert.That(File.ReadAllBytes(theirs), Is.EqualTo(content));
            Assert.That(windows.Second.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(own));
        });

        // The file it creates is free again once the project is open, and belongs to the window through it.
        string created = Path.Combine(Path.GetDirectoryName(own.FilePath!)!, "created.bep");
        await gateway.CreateProjectAsync(
            new ProjectCreateOptions(created, 64, 64, new Rational(30), TimeSpan.FromSeconds(1))
        );
        Assert.That(
            windows.First.ProjectService.Sessions.Ledger.IsOpeningElsewhere(windows.First.ProjectService.Sessions),
            Is.False
        );
        Assert.That(
            windows.First.ProjectService.Sessions.FindElsewhere(created),
            Is.SameAs(windows.Second.ProjectService.Sessions)
        );
    }

    private static PackageOperationHandler CreateHandler(MainViewModel window) =>
        new(window._beutlClients, window.EditorService, window.ProjectService);

    private static IDisposable FailToSave(CoreObject document) =>
        StorageWriteTransaction.InjectFaultsForTesting(
            (step, path) =>
            {
                if (step == StorageWriteStep.Replace && path == document.Uri!.LocalPath)
                    throw new IOException("save failed");
            }
        );
}
