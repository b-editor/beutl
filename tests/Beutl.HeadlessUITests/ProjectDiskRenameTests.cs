using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using SkiaSharp;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class ProjectDiskRenameTests
{
    private string[] _savedRecentProjects = [];
    private string[] _savedRecentFiles = [];
    private string? _savedLastOpened;
    private bool _oldAutoCommitOnClose;

    private static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    [SetUp]
    public async Task SetUp()
    {
        await TestReset.ResetShellAsync();
        _savedRecentProjects = [.. ViewConfig.RecentProjects];
        _savedRecentFiles = [.. ViewConfig.RecentFiles];
        _savedLastOpened = ViewConfig.LastOpenedProjectFile.Value;
        _oldAutoCommitOnClose = TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value;
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = false;
        ViewConfig.RecentProjects.Clear();
        ViewConfig.RecentFiles.Clear();
        HeadlessTestHelpers.Settle();
    }

    [TearDown]
    public async Task TearDown()
    {
        await TestReset.ResetShellAsync();
        ViewConfig.RecentProjects.Replace(_savedRecentProjects);
        ViewConfig.RecentFiles.Replace(_savedRecentFiles);
        ViewConfig.LastOpenedProjectFile.Value = _savedLastOpened;
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        HeadlessTestHelpers.Settle();
    }

    private static string NewWorkspace(string name) => TestShell.NewWorkspace(Path.Combine("disk-rename", name));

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

    private static ProjectDiskRename CreateRename(
        string? newName,
        List<FAContentDialog>? shown = null,
        FAContentDialogResult answer = FAContentDialogResult.Primary
    )
    {
        return new ProjectDiskRename(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = dialog =>
            {
                shown?.Add(dialog);
                if (newName is not null && dialog.Content is Panel panel)
                {
                    TextBox box = panel.Children.OfType<TextBox>().Single();
                    box.Text = newName;
                }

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

    private static Bitmap CreateSolidBitmap(int width, int height)
    {
        var sk = new SKBitmap(width, height);
        sk.Erase(SKColors.CornflowerBlue);
        return Bitmap.FromFixedLayout(sk);
    }

    [AvaloniaTest]
    public async Task Renames_a_closed_projects_own_folder_file_sidecars_and_recent_entries()
    {
        string workspace = NewWorkspace("closed-own-folder");
        (string otherFile, _) = await CreateClosedProjectAsync("other", workspace);
        (string projectFile, string sceneFile) = await CreateClosedProjectAsync("before", workspace);
        string oldFolder = Path.GetDirectoryName(projectFile)!;

        // Create sidecars (thumbnail, view state, palettes) so we verify all of them follow the project.
        using (Bitmap bmp = CreateSolidBitmap(16, 9))
            ProjectThumbnailService.Save(bmp, projectFile);
        ProjectViewState.SaveProjectListExpanded(projectFile, true);
        ProjectColorPaletteFile.Write(
            ProjectColorPaletteFile.GetPath(projectFile),
            [new ColorPalette("Brand", [new PaletteColor(0xFFFF0000)])]
        );

        ViewConfig.LastOpenedProjectFile.Value = projectFile;
        ViewConfig.UpdateRecentFile(sceneFile);

        var shown = new List<FAContentDialog>();
        string? renamed = await CreateRename("after", shown).RenameAsync(projectFile);
        HeadlessTestHelpers.Settle();

        string expectedFolder = Path.Combine(workspace, "after");
        string expectedProjectFile = Path.Combine(expectedFolder, "after.bep");
        string expectedSceneFile = Path.Combine(expectedFolder, "before", "before.scene");

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedProjectFile));
            Assert.That(shown, Has.Count.EqualTo(1));
            Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.RenameProjectFolderDescription));
            Assert.That(Directory.Exists(oldFolder), Is.False);
            Assert.That(Directory.Exists(expectedFolder), Is.True);
            Assert.That(File.Exists(expectedProjectFile), Is.True);
            Assert.That(File.Exists(Path.Combine(expectedFolder, "before.bep")), Is.False);
            Assert.That(File.Exists(expectedSceneFile), Is.True);
            Assert.That(File.Exists(ProjectThumbnailService.GetPath(expectedProjectFile)), Is.True);
            Assert.That(File.Exists(ProjectViewState.GetPath(expectedProjectFile)), Is.True);
            Assert.That(File.Exists(ProjectColorPaletteFile.GetPath(expectedProjectFile)), Is.True);
            // RecentProjects keeps its position (index 0 before "other").
            Assert.That(ViewConfig.RecentProjects.ToArray(), Is.EqualTo(new[] { expectedProjectFile, otherFile }));
            Assert.That(ViewConfig.RecentFiles, Does.Contain(expectedProjectFile));
            Assert.That(ViewConfig.RecentFiles, Does.Contain(expectedSceneFile));
            Assert.That(ViewConfig.RecentFiles, Does.Not.Contain(projectFile));
            Assert.That(ViewConfig.RecentFiles, Does.Not.Contain(sceneFile));
            Assert.That(ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(expectedProjectFile));
        });

        // The renamed project opens cleanly with its scene intact.
        await TestShell.Project.OpenProject(expectedProjectFile);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(expectedProjectFile));
        Assert.That(
            TestShell.Project.CurrentProject.Value?.Items.OfType<Scene>().Single().Uri?.LocalPath,
            Is.EqualTo(expectedSceneFile)
        );
    }

    [AvaloniaTest]
    public async Task Renames_only_the_project_file_when_project_is_in_a_shared_folder()
    {
        string workspace = NewWorkspace("shared-folder");
        (string projectFile, _) = await CreateClosedProjectAsync("shared", workspace);
        string folder = Path.GetDirectoryName(projectFile)!;
        string siblingProject = Path.Combine(folder, "neighbor.bep");
        File.WriteAllText(siblingProject, "{}");
        ProjectColorPaletteFile.Write(
            ProjectColorPaletteFile.GetPath(projectFile),
            [new ColorPalette("P", [new PaletteColor(0xFF00FF00)])]
        );

        var shown = new List<FAContentDialog>();
        string? renamed = await CreateRename("renamed-shared", shown).RenameAsync(projectFile);
        HeadlessTestHelpers.Settle();

        string expectedProjectFile = Path.Combine(folder, "renamed-shared.bep");
        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedProjectFile));
            Assert.That(shown, Has.Count.EqualTo(1));
            Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.RenameProjectFileDescription));
            Assert.That(Directory.Exists(folder), Is.True, "The shared folder stays as it is.");
            Assert.That(File.Exists(expectedProjectFile), Is.True);
            Assert.That(File.Exists(projectFile), Is.False);
            Assert.That(File.Exists(siblingProject), Is.True);
            Assert.That(File.Exists(ProjectColorPaletteFile.GetPath(expectedProjectFile)), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Renames_the_active_open_project_saving_unsaved_edits_and_reopening_on_the_same_scene()
    {
        string workspace = NewWorkspace("active-project");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "active-old", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string projectDir = Path.GetDirectoryName(project.Uri!.LocalPath)!;

        // Add a second scene, select it, and make an unsaved edit to its duration.
        var secondScene = new Scene(320, 180, "SecondScene");
        string secondSceneFile = Path.Combine(projectDir, "SecondScene", "SecondScene.scene");
        Beutl.Serialization.CoreSerializer.StoreToUri(
            secondScene,
            Beutl.Serialization.UriHelper.CreateFromPath(secondSceneFile)
        );
        ProjectPersistence.AddItemAndPersist(project, secondScene);
        HeadlessTestHelpers.Settle();
        TestShell.Editor.ActivateTabItem(secondScene);
        HeadlessTestHelpers.Settle();

        EditViewModel secondEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value!;
        secondEditor.Scene.Duration.Value = MediaTime.FromSeconds(42);
        secondEditor.HistoryManager.Commit();

        string? renamed = await CreateRename("active-new").RenameAsync(project.Uri!.LocalPath);
        HeadlessTestHelpers.Settle();

        string expectedProjectFile = Path.Combine(workspace, "active-new", "active-new.bep");
        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedProjectFile));
            Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(expectedProjectFile));
            Assert.That(TestShell.MainViewModel.NameOfOpenProject.Value, Is.EqualTo("active-new.bep"));
            Assert.That(TestShell.MainViewModel.WindowTitle.Value, Is.EqualTo("Beutl - active-new.bep"));
            Assert.That(TestShell.Editor.SelectedTabItem.Value?.FileName.Value, Is.EqualTo("SecondScene.scene"));
            Assert.That(
                (TestShell.Editor.SelectedTabItem.Value?.Context.Value as EditViewModel)?.Scene.Duration.Value,
                Is.EqualTo(MediaTime.FromSeconds(42))
            );
        });
    }

    [AvaloniaTest]
    public async Task Renames_a_background_loaded_project_without_switching_the_active_project()
    {
        string workspace = NewWorkspace("background-project");
        Project first = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "bg-first", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string firstFile = first.Uri!.LocalPath;

        Project second = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "bg-second", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string secondFile = second.Uri!.LocalPath;

        // first is now loaded in the background while second is active.
        Assert.That(TestShell.Project.Sessions.Find(firstFile), Is.Not.Null);
        Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(secondFile));

        string? renamed = await CreateRename("bg-first-renamed").RenameAsync(firstFile);
        HeadlessTestHelpers.Settle();

        string expectedFirstFile = Path.Combine(workspace, "bg-first-renamed", "bg-first-renamed.bep");
        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedFirstFile));
            Assert.That(File.Exists(expectedFirstFile), Is.True);
            Assert.That(
                TestShell.Project.CurrentProject.Value?.Uri?.LocalPath,
                Is.EqualTo(secondFile),
                "Active project stays active."
            );
            Assert.That(TestShell.Project.Sessions.Find(firstFile), Is.Null);
            Assert.That(ViewConfig.RecentProjects, Does.Contain(expectedFirstFile));
            Assert.That(ViewConfig.RecentProjects, Does.Not.Contain(firstFile));
            Assert.That(
                TestShell.MainViewModel.ProjectList.Items.Select(item => item.FullName),
                Is.EqualTo(new[] { secondFile, expectedFirstFile }),
                "The project list takes the new name for a new project."
            );
        });
    }

    [AvaloniaTest]
    public async Task Supports_case_only_project_rename()
    {
        string workspace = NewWorkspace("case-only");
        (string projectFile, _) = await CreateClosedProjectAsync("lowercase", workspace);

        string? renamed = await CreateRename("LowerCase").RenameAsync(projectFile);
        HeadlessTestHelpers.Settle();

        string expectedFolder = Path.Combine(workspace, "LowerCase");
        string expectedProjectFile = Path.Combine(expectedFolder, "LowerCase.bep");
        string actualFolderName = Path.GetFileName(Directory.GetDirectories(workspace).Single());
        string actualFileName = Path.GetFileName(Directory.GetFiles(expectedFolder, "*.bep").Single());

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedProjectFile));
            Assert.That(actualFolderName, Is.EqualTo("LowerCase"));
            Assert.That(actualFileName, Is.EqualTo("LowerCase.bep"));
            Assert.That(ViewConfig.RecentProjects, Does.Contain(expectedProjectFile));
        });
    }

    [AvaloniaTest]
    public async Task Dialog_validates_names_and_rejects_conflicts()
    {
        string workspace = NewWorkspace("validation");
        (string projectFile, _) = await CreateClosedProjectAsync("alpha", workspace);
        (string _, _) = await CreateClosedProjectAsync("beta", workspace);
        ProjectDiskRenameTarget target = ProjectDiskRename.Resolve(
            projectFile,
            ProjectDiskDeletion.GetProtectedFolders()
        )!;

        FAContentDialog dialog = DocumentRenameHelpers.CreateRenameDialog(
            Strings.RenameProject,
            MessageStrings.RenameProjectFolderDescription,
            "alpha",
            target.Path,
            name => ProjectDiskRename.ComputeDestination(target, name).NewPath,
            name => ProjectDiskRename.ComputeDestination(target, name).NewProjectFile,
            out TextBox box
        );

        Assert.That(dialog.IsPrimaryButtonEnabled, Is.False, "Unchanged name cannot confirm.");

        box.Text = "beta";
        Assert.That(dialog.IsPrimaryButtonEnabled, Is.False, "Conflicting sibling folder cannot confirm.");

        box.Text = "bad/name";
        Assert.That(dialog.IsPrimaryButtonEnabled, Is.False, "Path separator cannot confirm.");

        box.Text = "trailing.";
        Assert.That(dialog.IsPrimaryButtonEnabled, Is.False, "Trailing dot cannot confirm.");

        box.Text = "Alpha";
        Assert.That(dialog.IsPrimaryButtonEnabled, Is.True, "Case-only rename is allowed.");

        box.Text = "gamma";
        Assert.That(dialog.IsPrimaryButtonEnabled, Is.True, "Fresh valid name can confirm.");

        DocumentRenameOutcome conflictOutcome = ProjectDiskRename.RenameIfUnchanged(
            projectFile,
            target,
            "beta",
            ProjectDiskDeletion.GetProtectedFolders()
        );
        Assert.That(conflictOutcome, Is.EqualTo(DocumentRenameOutcome.Conflict));
    }

    [AvaloniaTest]
    public async Task Refuses_rename_while_workspace_has_active_worktree_mutation()
    {
        string workspace = NewWorkspace("busy");
        (string projectFile, _) = await CreateClosedProjectAsync("busy-proj", workspace);

        using IDisposable? mutation = TestShell.Editor.WorkspaceForFile(projectFile).TryBeginWorktreeMutation();
        Assert.That(mutation, Is.Not.Null);

        string? renamed = await CreateRename("busy-proj-new").RenameAsync(projectFile);
        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.Null);
            Assert.That(File.Exists(projectFile), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task ProjectList_and_MenuBar_rename_commands_delegate_to_ProjectDiskRename()
    {
        string workspace = NewWorkspace("ui-wiring");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "menu-old", workspace)
        )!;
        HeadlessTestHelpers.Settle();

        Func<ProjectDiskRenameTarget, Task<string?>>? originalPrompt = TestShell
            .MainViewModel
            .ProjectDiskRename
            .PromptNewNameAsync;
        try
        {
            TestShell.MainViewModel.ProjectDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("menu-new");
            await TestShell.MainViewModel.MenuBar.RenameProject.ExecuteAsync();
            HeadlessTestHelpers.Settle();

            string expected1 = Path.Combine(workspace, "menu-new", "menu-new.bep");
            Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(expected1));

            // Also rename via ProjectListViewModel.
            TestShell.MainViewModel.ProjectDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("sidebar-new");
            RecentProjectItem item = TestShell.MainViewModel.ProjectList.Items.Single(i => i.FullName == expected1);
            await TestShell.MainViewModel.ProjectList.RenameAsync(item);
            HeadlessTestHelpers.Settle();

            string expected2 = Path.Combine(workspace, "sidebar-new", "sidebar-new.bep");
            Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(expected2));
        }
        finally
        {
            TestShell.MainViewModel.ProjectDiskRename.PromptNewNameAsync = originalPrompt;
        }
    }
}
