using Beutl.Editor.VersionControl;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class WorkingTreeDiffTests : RealGitTestRepository
{
    [Test]
    public async Task A_modified_file_shows_its_line_diff_against_the_commit()
    {
        await CommitFileAsync("palette.txt", "red\ngreen\n", "first");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await File.WriteAllTextAsync(Path.Combine(Root, "palette.txt"), "red\nblue\n");
        using GitCliVersionControlService service = CreateService();

        string diff = await service.GetDiffAgainstWorkingTreeAsync(
            new ProjectRevision.Commit(head),
            "palette.txt",
            CancellationToken.None
        );

        string[] lines = diff.Replace("\r\n", "\n").Split('\n');
        Assert.That(lines, Does.Contain("-green").And.Contain("+blue").And.Contain(" red"));
    }

    [Test]
    public async Task An_untracked_file_reads_as_added_in_full()
    {
        await CommitFileAsync("a.txt", "a", "first");
        await File.WriteAllTextAsync(Path.Combine(Root, "notes.txt"), "first line\nsecond line");
        using GitCliVersionControlService service = CreateService();

        string diff = await service.GetDiffAgainstWorkingTreeAsync(
            new ProjectRevision.Head(),
            "notes.txt",
            CancellationToken.None
        );

        Assert.That(
            diff.Split('\n'),
            Is.EqualTo(
                new[]
                {
                    "diff --git a/notes.txt b/notes.txt",
                    "new file mode 100644",
                    "--- /dev/null",
                    "+++ b/notes.txt",
                    "@@ -0,0 +1,2 @@",
                    "+first line",
                    "+second line",
                    "\\ No newline at end of file",
                    "",
                }
            )
        );
    }

    [Test]
    public async Task An_unchanged_file_has_no_diff()
    {
        await CommitFileAsync("a.txt", "a", "first");
        using GitCliVersionControlService service = CreateService();

        string diff = await service.GetDiffAgainstWorkingTreeAsync(
            new ProjectRevision.Head(),
            "a.txt",
            CancellationToken.None
        );

        Assert.That(diff, Is.Empty);
    }

    private GitCliVersionControlService CreateService() =>
        new(CreateInstalledLocator(), Repository, watcher: null, _ => CreateRunner());
}
