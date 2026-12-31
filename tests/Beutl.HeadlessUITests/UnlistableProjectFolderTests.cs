using Avalonia.Headless.NUnit;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// A folder above the project that can be passed through but not listed, such as another user's home with mode 711.
[TestFixture]
public sealed class UnlistableProjectFolderTests
{
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public void A_workspace_is_made_for_a_project_under_a_folder_that_cannot_be_listed()
    {
        string parent = Path.Combine(TestShell.NewWorkspace($"unlistable-{Guid.NewGuid():N}"), "parent");
        string file = TwoMainWindows.WriteProject("inside", Path.Combine(parent, "inside"));
        var editors = new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute);
            try
            {
                Assume.That(() => Directory.GetFileSystemEntries(parent), Throws.TypeOf<UnauthorizedAccessException>(),
                    "This user can list every folder.");

                Assert.That(editors.WorkspaceForFile(file).ProjectFile, Is.EqualTo(file));
            }
            finally
            {
                File.SetUnixFileMode(parent, mode);
            }
        }
    }

    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task A_project_under_a_folder_that_cannot_be_listed_opens()
    {
        await TestReset.ResetShellAsync();
        string parent = Path.Combine(TestShell.NewWorkspace($"unlistable-{Guid.NewGuid():N}"), "parent");
        string file = TwoMainWindows.WriteProject("inside", Path.Combine(parent, "inside"));
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute);
            try
            {
                Assume.That(() => Directory.GetFileSystemEntries(parent), Throws.TypeOf<UnauthorizedAccessException>(),
                    "This user can list every folder.");

                ProjectSession? session = await TestShell.Project.EnsureSessionAsync(file);

                Assert.That(session?.FilePath, Is.EqualTo(file));
            }
            finally
            {
                await TestReset.ResetShellAsync();
                File.SetUnixFileMode(parent, mode);
            }
        }
    }

    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task Version_control_works_for_a_project_under_a_folder_that_cannot_be_listed()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnSave: false, autoCommitOnClose: false);
        string parent = Path.Combine(TestShell.NewWorkspace($"unlistable-{Guid.NewGuid():N}"), "parent");
        Project project = await git.CreateProjectAsync(Path.Combine(parent, "inside"), "inside");
        string file = project.Uri!.LocalPath;
        string root = Path.GetDirectoryName(file)!;
        await TestShell.Project.CloseProjectAsync();
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute);
            try
            {
                Assume.That(() => Directory.GetFileSystemEntries(parent), Throws.TypeOf<UnauthorizedAccessException>(),
                    "This user can list every folder.");
                await TestShell.Project.OpenProject(file);
                await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.VersionControl.IsTracked.Value,
                    message: "The repository was not found again.");

                await File.WriteAllTextAsync(Path.Combine(root, "inside.palettes.json"), "{}\n");
                CommitResult commit = await TestShell.VersionControl.CommitManualAsync("change", CancellationToken.None);

                string subject = await GitTestSupport.RunGitAsync(git.GitPath, root, "log", "-1", "--format=%s");
                Assert.Multiple(() =>
                {
                    Assert.That(commit, Is.TypeOf<CommitResult.Committed>());
                    Assert.That(subject.Trim(), Is.EqualTo("change"));
                });

                // #6112: this closes the project for a moment, and checks before and after that its file is inside its folder.
                string branch = (await GitTestSupport.RunGitAsync(git.GitPath, root, "branch", "--show-current")).Trim();
                Assert.That(await TestShell.VersionControl.CreateBranchAsync("other"), Is.True);
                TestShell.VersionControl.ConfirmSwitchBranchAsync = (_, _) => Task.FromResult(true);
                using var notifications = new NotificationCapture(TestShell.Notifications);

                bool switched = await TestShell.VersionControl.SwitchBranchAsync(branch);

                string current = await GitTestSupport.RunGitAsync(git.GitPath, root, "branch", "--show-current");
                Assert.Multiple(() =>
                {
                    Assert.That(switched, Is.True);
                    Assert.That(current.Trim(), Is.EqualTo(branch));
                    Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(file));
                    Assert.That(notifications.All, Is.Empty);
                });

                // It looks for the file of the project in the earlier version.
                string first = (await GitTestSupport.RunGitAsync(git.GitPath, root, "rev-list", "--max-parents=0", "HEAD")).Trim();
                TestShell.VersionControl.ConfirmRestoreAsync = _ => Task.FromResult(true);
                Assert.That(await TestShell.VersionControl.RestoreAsync(first), Is.True);
                Assert.That(File.Exists(Path.Combine(root, "inside.palettes.json")), Is.False);

                // A link that leads somewhere else is no file of the project, as before.
                string outside = Path.Combine(Path.GetDirectoryName(parent)!, "outside.bep");
                File.Move(file, outside);
                File.CreateSymbolicLink(file, outside);
                Assert.That(VersionControlCoordinator.IsProjectFileContained(root, file), Is.False);
                File.Delete(file);
                File.Move(outside, file);
                Assert.That(VersionControlCoordinator.IsProjectFileContained(root, file), Is.True);
            }
            finally
            {
                await TestReset.ResetShellAsync();
                File.SetUnixFileMode(parent, mode);
            }
        }
    }
}
