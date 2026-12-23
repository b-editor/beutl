using Avalonia.Headless.NUnit;
using Beutl.Services;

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
}
