using System.Text;
using Beutl.Editor.VersionControl;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class ProjectRevisionReaderTests : RealGitTestRepository
{
    [Test]
    public async Task ReadFilesAsync_reads_committed_content_at_head_and_null_for_untracked_files()
    {
        await CommitFileAsync("a.txt", "v1", "first");
        await File.WriteAllTextAsync(Path.Combine(Root, "a.txt"), "v2");
        await File.WriteAllTextAsync(Path.Combine(Root, "b.txt"), "untracked");
        using GitCliVersionControlService service = CreateService();

        IReadOnlyDictionary<string, byte[]?> files = await service.ReadFilesAsync(
            new ProjectRevision.Head(),
            ["a.txt", "b.txt"],
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(files, Has.Count.EqualTo(2));
            Assert.That(files["a.txt"], Is.EqualTo(Encoding.UTF8.GetBytes("v1")));
            Assert.That(files["b.txt"], Is.Null);
        });
    }

    [Test]
    public async Task ReadFilesAsync_reads_several_paths_with_spaces_and_non_ascii_names()
    {
        // Line breaks and a NUL in the content check that each reply is split by its announced size.
        byte[] binary = [0x00, (byte)'\n', 0xff, (byte)'\r', (byte)'\n', (byte)' '];
        Directory.CreateDirectory(Path.Combine(Root, "dir"));
        await File.WriteAllBytesAsync(Path.Combine(Root, "dir", "space name.belm"), binary);
        await File.WriteAllTextAsync(Path.Combine(Root, "日本語.scene"), "シーン");
        await RunGitAsync("add", "--", "dir/space name.belm", "日本語.scene");
        await RunGitAsync("commit", "-m", "files");
        using GitCliVersionControlService service = CreateService();

        IReadOnlyDictionary<string, byte[]?> files = await service.ReadFilesAsync(
            new ProjectRevision.Head(),
            ["dir/space name.belm", "dir/no such.belm", "日本語.scene"],
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(files, Has.Count.EqualTo(3));
            Assert.That(files["dir/space name.belm"], Is.EqualTo(binary));
            Assert.That(files["dir/no such.belm"], Is.Null);
            Assert.That(files["日本語.scene"], Is.EqualTo(Encoding.UTF8.GetBytes("シーン")));
        });
    }

    [Test]
    public async Task Commit_and_ParentOf_read_both_sides_of_a_commit()
    {
        await CommitFileAsync("a.txt", "one", "first");
        await CommitFileAsync("a.txt", "two", "second");
        string second = await GetHeadCommitAsync();
        using GitCliVersionControlService service = CreateService();

        IReadOnlyDictionary<string, byte[]?> after = await service.ReadFilesAsync(
            new ProjectRevision.Commit(second),
            ["a.txt"],
            CancellationToken.None
        );
        IReadOnlyDictionary<string, byte[]?> before = await service.ReadFilesAsync(
            new ProjectRevision.ParentOf(second),
            ["a.txt"],
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(after["a.txt"], Is.EqualTo(Encoding.UTF8.GetBytes("two")));
            Assert.That(before["a.txt"], Is.EqualTo(Encoding.UTF8.GetBytes("one")));
        });
    }

    [Test]
    public async Task ParentOf_a_root_commit_reads_nothing_and_lists_every_file_as_added()
    {
        await CommitFilesAsync("root", ("x.txt", "x"), ("y.txt", "y"));
        string root = await GetHeadCommitAsync();
        using GitCliVersionControlService service = CreateService();

        IReadOnlyDictionary<string, byte[]?> files = await service.ReadFilesAsync(
            new ProjectRevision.ParentOf(root),
            ["x.txt"],
            CancellationToken.None
        );
        IReadOnlyList<FileChange> between = await service.GetChangesBetweenAsync(
            new ProjectRevision.ParentOf(root),
            new ProjectRevision.Commit(root),
            CancellationToken.None
        );
        IReadOnlyList<FileChange> againstWorkingTree = await service.GetChangesAgainstWorkingTreeAsync(
            new ProjectRevision.ParentOf(root),
            CancellationToken.None
        );

        FileChange[] expected =
        [
            new("x.txt", FileChangeStatus.Added, IsText: true),
            new("y.txt", FileChangeStatus.Added, IsText: true),
        ];
        Assert.Multiple(() =>
        {
            Assert.That(files["x.txt"], Is.Null);
            Assert.That(between, Is.EquivalentTo(expected));
            Assert.That(againstWorkingTree, Is.EquivalentTo(expected));
        });
    }

    [Test]
    public async Task ParentOf_an_unknown_commit_fails_instead_of_reading_as_a_root_commit()
    {
        await CommitFileAsync("a.txt", "a", "first");
        using GitCliVersionControlService service = CreateService();

        await Assert.ThrowsAsync<GitOperationException>(async () =>
            await service.GetChangesAgainstWorkingTreeAsync(
                new ProjectRevision.ParentOf("0123456789abcdef0123456789abcdef01234567"),
                CancellationToken.None
            )
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReadFilesAsync_fails_for_an_unknown_commit_instead_of_reading_every_path_as_missing(bool parentOf)
    {
        await CommitFileAsync("a.txt", "a", "first");
        using GitCliVersionControlService service = CreateService();
        const string unknown = "0123456789abcdef0123456789abcdef01234567";
        ProjectRevision revision = parentOf
            ? new ProjectRevision.ParentOf(unknown)
            : new ProjectRevision.Commit(unknown);

        await Assert.ThrowsAsync<GitOperationException>(async () =>
            await service.ReadFilesAsync(revision, ["a.txt"], CancellationToken.None)
        );
    }

    [Test]
    public async Task GetChangesAgainstWorkingTreeAsync_lists_modified_deleted_and_untracked_files()
    {
        await CommitFilesAsync("baseline", ("a.txt", "a"), ("b.txt", "b"), ("c.txt", "c"));
        await File.WriteAllTextAsync(Path.Combine(Root, "a.txt"), "a2");
        File.Delete(Path.Combine(Root, "b.txt"));
        await File.WriteAllTextAsync(Path.Combine(Root, "d.txt"), "d");
        using GitCliVersionControlService service = CreateService();

        IReadOnlyList<FileChange> changes = await service.GetChangesAgainstWorkingTreeAsync(
            new ProjectRevision.Head(),
            CancellationToken.None
        );

        Assert.That(
            changes,
            Is.EquivalentTo(
                new FileChange[]
                {
                    new("a.txt", FileChangeStatus.Modified, IsText: true),
                    new("b.txt", FileChangeStatus.Deleted, IsText: true),
                    new("d.txt", FileChangeStatus.Added, IsText: true),
                }
            )
        );
    }

    [Test]
    public async Task GetChangesAgainstWorkingTreeAsync_lists_a_file_removed_from_the_index_but_kept_on_disk_as_modified()
    {
        await CommitFilesAsync("baseline", ("kept.txt", "kept"));
        await RunGitAsync("rm", "-q", "--cached", "--", "kept.txt");
        using GitCliVersionControlService service = CreateService();

        IReadOnlyList<FileChange> changes = await service.GetChangesAgainstWorkingTreeAsync(
            new ProjectRevision.Head(),
            CancellationToken.None
        );

        Assert.That(
            changes,
            Is.EquivalentTo(new FileChange[] { new("kept.txt", FileChangeStatus.Modified, IsText: true) })
        );
    }

    [Test]
    public async Task GetChangesAgainstWorkingTreeAsync_stays_inside_a_nested_project()
    {
        await CommitFilesAsync("baseline", ("outside.txt", "o"), ("project/inside.txt", "i"));
        await File.WriteAllTextAsync(Path.Combine(Root, "outside.txt"), "o2");
        await File.WriteAllTextAsync(Path.Combine(Root, "project", "inside.txt"), "i2");
        await File.WriteAllTextAsync(Path.Combine(Root, "outside-new.txt"), "n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project", "new.txt"), "n");
        using GitCliVersionControlService service = CreateService(
            new RepositoryInfo(Root, Path.Combine(Root, "project"))
        );

        IReadOnlyList<FileChange> changes = await service.GetChangesAgainstWorkingTreeAsync(
            new ProjectRevision.Head(),
            CancellationToken.None
        );

        Assert.That(
            changes,
            Is.EquivalentTo(
                new FileChange[]
                {
                    new("project/inside.txt", FileChangeStatus.Modified, IsText: true),
                    new("project/new.txt", FileChangeStatus.Added, IsText: true),
                }
            )
        );
    }

    [Test]
    public async Task GetChangesBetweenAsync_lists_changes_between_two_commits()
    {
        await CommitFilesAsync("first", ("a.txt", "a1"), ("b.txt", "b1"), ("same.txt", "same"));
        string first = await GetHeadCommitAsync();
        await CommitFilesAsync("second", ("a.txt", "a2"), ("c.txt", "c1"));
        await RunGitAsync("mv", "--", "b.txt", "moved.txt");
        await RunGitAsync("commit", "-m", "third");
        string third = await GetHeadCommitAsync();
        using GitCliVersionControlService service = CreateService();

        IReadOnlyList<FileChange> changes = await service.GetChangesBetweenAsync(
            new ProjectRevision.Commit(first),
            new ProjectRevision.Commit(third),
            CancellationToken.None
        );

        Assert.That(
            changes,
            Is.EquivalentTo(
                new FileChange[]
                {
                    new("a.txt", FileChangeStatus.Modified, IsText: true),
                    new("b.txt", FileChangeStatus.Deleted, IsText: true),
                    new("c.txt", FileChangeStatus.Added, IsText: true),
                    new("moved.txt", FileChangeStatus.Added, IsText: true),
                }
            )
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_tracked_file_with_new_pointer_contents_does_not_show_a_line_diff(bool staged)
    {
        const string PathName = "notes.txt";
        await CommitFileAsync(PathName, "ordinary text\n", "baseline");
        await File.WriteAllTextAsync(
            Path.Combine(Root, PathName),
            $"version https://git-lfs.github.com/spec/v1\noid sha256:{new string('a', 64)}\nsize 4000\n"
        );
        if (staged)
        {
            await RunGitAsync("add", "--", PathName);
        }

        using GitCliVersionControlService service = CreateService();
        IReadOnlyList<FileChange> changes = await service.GetChangesAgainstWorkingTreeAsync(
            new ProjectRevision.Head(),
            CancellationToken.None
        );

        Assert.That(changes, Is.EqualTo(new[] { new FileChange(PathName, FileChangeStatus.Modified, IsText: false) }));
    }

    [Test]
    public async Task Revision_file_types_follow_git_diff_attributes()
    {
        await CommitFilesAsync(
            "first",
            (".gitattributes", "*.data -diff\n"),
            ("raw.data", "looks like text\n"),
            ("read me.md", "line one\n")
        );
        string first = await GetHeadCommitAsync();
        await CommitFilesAsync("second", ("raw.data", "still looks like text\n"), ("read me.md", "line two\n"));
        using GitCliVersionControlService service = CreateService();

        IReadOnlyList<FileChange> changes = await service.GetChangesBetweenAsync(
            new ProjectRevision.Commit(first),
            new ProjectRevision.Commit(await GetHeadCommitAsync()),
            CancellationToken.None
        );

        Assert.That(
            changes,
            Is.EquivalentTo(
                new FileChange[]
                {
                    new("raw.data", FileChangeStatus.Modified, IsText: false),
                    new("read me.md", FileChangeStatus.Modified, IsText: true),
                }
            )
        );
    }

    [Test]
    public async Task ReadFilesAsync_throws_when_the_output_exceeds_the_limit()
    {
        await CommitFileAsync("large.txt", new string('x', 1024), "large");
        using GitCliVersionControlService service = CreateService();
        service.RevisionReadLimitBytes = 64;

        RevisionReadLimitExceededException? exception = await Assert.ThrowsAsync<RevisionReadLimitExceededException>(
            async () =>
                await service.ReadFilesAsync(new ProjectRevision.Head(), ["large.txt"], CancellationToken.None)
        );

        Assert.That(exception!.LimitBytes, Is.EqualTo(64));
    }

    [Test]
    public async Task ReadFilesAsync_rejects_a_path_with_a_newline()
    {
        using GitCliVersionControlService service = CreateService();

        foreach (string path in new[] { "a\nb.txt", "a\rb.txt", "a.txt\0b" })
        {
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await service.ReadFilesAsync(new ProjectRevision.Head(), [path], CancellationToken.None)
            );
        }
    }

    [Test]
    public async Task Commit_revisions_must_be_object_ids()
    {
        using GitCliVersionControlService service = CreateService();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.ReadFilesAsync(new ProjectRevision.Commit("-p"), ["a.txt"], CancellationToken.None)
        );
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.ReadFilesAsync(new ProjectRevision.ParentOf("HEAD~1"), ["a.txt"], CancellationToken.None)
        );
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.GetChangesAgainstWorkingTreeAsync(new ProjectRevision.Commit("-p"), CancellationToken.None)
        );
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.GetChangesBetweenAsync(
                new ProjectRevision.Head(),
                new ProjectRevision.ParentOf("HEAD~1"),
                CancellationToken.None
            )
        );
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await service.ReadFilesAsync(null!, ["a.txt"], CancellationToken.None)
        );
    }

    [Test]
    public async Task ReadFilesAsync_maps_a_directory_to_null()
    {
        await CommitFileAsync("dir/a.txt", "a", "dir");
        using GitCliVersionControlService service = CreateService();

        // The file after the tree checks that the tree's content is skipped, not misread.
        IReadOnlyDictionary<string, byte[]?> files = await service.ReadFilesAsync(
            new ProjectRevision.Head(),
            ["dir", "dir/a.txt"],
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(files["dir"], Is.Null);
            Assert.That(files["dir/a.txt"], Is.EqualTo(Encoding.UTF8.GetBytes("a")));
        });
    }

    [Test]
    public async Task ReadFilesAsync_without_paths_returns_an_empty_result()
    {
        int runnersCreated = 0;
        using var service = new GitCliVersionControlService(CreateInstalledLocator(), Repository, watcher: null, _ =>
        {
            runnersCreated++;
            return CreateRunner();
        });

        IReadOnlyDictionary<string, byte[]?> files = await service.ReadFilesAsync(
            new ProjectRevision.Head(),
            [],
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(files, Is.Empty);
            Assert.That(runnersCreated, Is.Zero);
        });
    }

    private GitCliVersionControlService CreateService(RepositoryInfo? repository = null) =>
        new(CreateInstalledLocator(), repository ?? Repository, watcher: null, _ => CreateRunner());

    private async Task<string> GetHeadCommitAsync() => (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();

    private async Task CommitFilesAsync(string message, params (string Path, string Contents)[] files)
    {
        foreach ((string path, string contents) in files)
        {
            string fullPath = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, contents);
        }

        await RunGitAsync(["add", "--", .. files.Select(static file => file.Path)]);
        await RunGitAsync("commit", "-m", message);
    }
}
