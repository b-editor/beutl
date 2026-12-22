using Beutl.Editor.VersionControl;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public sealed class SharedMediaRepositoryTests : RealGitTestRepository
{
    private const string FolderName = "素材 フォルダ";
    private const string MediaName = "ロゴ 1.png";
    private static readonly GitIdentity TestIdentity = new(
        "Shared Media Test",
        "shared-media@example.invalid");

    [Test]
    public async Task Open_returns_null_for_a_plain_folder_and_a_missing_folder()
    {
        GitInstallationLocator locator = CreateInstalledLocator();
        string plain = CreateTemporaryDirectory();
        string missing = Path.Combine(plain, "missing");

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(
                await SharedMediaRepository.OpenAsync(
                    locator,
                    plain,
                    _ => CreateRunner(),
                    CancellationToken.None),
                Is.Null);
            Assert.That(
                await SharedMediaRepository.OpenAsync(
                    locator,
                    missing,
                    _ => CreateRunner(),
                    CancellationToken.None),
                Is.Null);
        });
    }

    [Test]
    public async Task Open_reports_the_work_tree_top_and_a_nested_folder()
    {
        GitInstallationLocator locator = CreateInstalledLocator();
        string nestedFolder = Path.Combine(Root, FolderName);
        Directory.CreateDirectory(nestedFolder);
        string expectedTop = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath((await RunGitAsync("rev-parse", "--show-toplevel")).Stdout.Trim()));

        using SharedMediaRepository? top = await SharedMediaRepository.OpenAsync(
            locator,
            Root,
            _ => CreateRunner(),
            CancellationToken.None);
        using SharedMediaRepository? nested = await SharedMediaRepository.OpenAsync(
            locator,
            nestedFolder,
            _ => CreateRunner(),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(top, Is.Not.Null);
            Assert.That(nested, Is.Not.Null);
            Assert.That(FilePathComparison.AreSameCanonicalPath(top!.Location, Root), Is.True);
            Assert.That(top.IsRepositoryTop, Is.True);
            Assert.That(top.RepositoryRoot, Is.EqualTo(expectedTop));
            Assert.That(FilePathComparison.AreSameCanonicalPath(nested!.Location, nestedFolder), Is.True);
            Assert.That(nested.IsRepositoryTop, Is.False);
            Assert.That(nested.RepositoryRoot, Is.EqualTo(expectedTop));
        });
    }

    [Test]
    public async Task Get_remote_returns_null_without_origin_and_strips_https_credentials()
    {
        GitInstallationLocator locator = CreateInstalledLocator();
        using SharedMediaRepository repository = (await SharedMediaRepository.OpenAsync(
            locator,
            Root,
            _ => CreateRunner(),
            CancellationToken.None))!;

        Assert.That(await repository.GetRemoteAsync(CancellationToken.None), Is.Null);

        await RunGitAsync("remote", "add", "origin", "https://user:token@example.com/media.git");
        Assert.That(
            await repository.GetRemoteAsync(CancellationToken.None),
            Is.EqualTo("https://example.com/media.git"));

        string localRemote = await CreateBareRemoteAsync();
        await RunGitAsync("remote", "set-url", "origin", localRemote);
        Assert.That(await repository.GetRemoteAsync(CancellationToken.None), Is.EqualTo(localRemote));
    }

    [TestCase("https://user:token@example.com/media.git", "https://example.com/media.git")]
    [TestCase("https://user@example.com/media.git", "https://example.com/media.git")]
    [TestCase("https://example.com/media.git", "https://example.com/media.git")]
    [TestCase("ssh://git@example.com/org/media.git", "ssh://git@example.com/org/media.git")]
    [TestCase("git@example.com:org/media.git", "git@example.com:org/media.git")]
    [TestCase("https://example.com/media.git?token=secret", "https://example.com/media.git?***")]
    public void A_remote_keeps_what_another_computer_needs_to_clone_it_and_no_secret(string url, string expected)
    {
        Assert.That(SharedMediaRepository.WithoutCredentials(url), Is.EqualTo(expected));
    }

    [Test]
    public async Task Get_remote_keeps_the_user_name_of_an_ssh_origin()
    {
        GitInstallationLocator locator = CreateInstalledLocator();
        using SharedMediaRepository repository = (await SharedMediaRepository.OpenAsync(
            locator,
            Root,
            _ => CreateRunner(),
            CancellationToken.None))!;

        await RunGitAsync("remote", "add", "origin", "ssh://git@example.com/org/media.git");

        Assert.That(
            await repository.GetRemoteAsync(CancellationToken.None),
            Is.EqualTo("ssh://git@example.com/org/media.git"));
    }

    [Test]
    public async Task Commit_files_commits_only_selected_new_or_modified_files_and_keeps_staged_changes()
    {
        string folder = Path.Combine(Root, FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "e.png\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "c.png"), "old c\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "d.png"), "d\n");
        await RunGitAsync(
            "add",
            "--",
            $"{FolderName}/.gitignore",
            $"{FolderName}/c.png",
            $"{FolderName}/d.png");
        await RunGitAsync("commit", "-m", "baseline");

        string a = Path.Combine(folder, "a.png");
        string b = Path.Combine(folder, "b.png");
        string c = Path.Combine(folder, "c.png");
        string d = Path.Combine(folder, "d.png");
        string e = Path.Combine(folder, "e.png");
        string s = Path.Combine(folder, "s.txt");
        string outside = Path.Combine(Root, "outside.png");
        await File.WriteAllTextAsync(a, "new a\n");
        await File.WriteAllTextAsync(b, "new b\n");
        await File.WriteAllTextAsync(c, "changed c\n");
        await File.WriteAllTextAsync(e, "ignored e\n");
        await File.WriteAllTextAsync(s, "staged s\n");
        await File.WriteAllTextAsync(outside, "outside\n");
        await RunGitAsync("add", "--", $"{FolderName}/s.txt");

        GitInstallationLocator locator = CreateInstalledLocator();
        using SharedMediaRepository repository = (await SharedMediaRepository.OpenAsync(
            locator,
            folder,
            _ => CreateRunner(),
            CancellationToken.None))!;
        string[] files = [a, c, d, e, outside];

        SharedMediaCommit? commit = await repository.CommitFilesAsync(
            files,
            "commit media",
            CancellationToken.None);

        Assert.That(commit, Is.Not.Null);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(commit!.Files, Is.EqualTo(new[] { a, c }));
            Assert.That(commit.Sha, Is.EqualTo(await GetHeadAsync(Root)));
            Assert.That(
                await GetCommitFileNamesAsync(Root, commit.Sha),
                Is.EquivalentTo(new[] { $"{FolderName}/a.png", $"{FolderName}/c.png" }));
            GitCommandResult status = await RunGitAsync(
                "status",
                "--porcelain=v1",
                "-z",
                "--untracked-files=all",
                "--",
                $"{FolderName}/b.png");
            Assert.That(status.Stdout, Does.Contain($"?? {FolderName}/b.png"));
            GitCommandResult staged = await RunGitAsync(
                "diff",
                "--cached",
                "--name-only",
                "--no-renames",
                "-z");
            Assert.That(
                GitCliRunner.SplitNullSeparated(staged.Stdout),
                Is.EqualTo(new[] { $"{FolderName}/s.txt" }));
            Assert.That(commit.Files, Does.Not.Contain(s));
        });

        Assert.That(
            await repository.CommitFilesAsync(files, "commit media again", CancellationToken.None),
            Is.Null);
    }

    [Test]
    public async Task Commit_files_in_a_nested_folder_commits_only_files_inside_it()
    {
        string folder = Path.Combine(Root, "nested", FolderName);
        Directory.CreateDirectory(folder);
        string inside = Path.Combine(folder, MediaName);
        string outside = Path.Combine(Root, "nested", "outside 素材.png");
        await File.WriteAllTextAsync(inside, "inside\n");
        await File.WriteAllTextAsync(outside, "outside\n");

        GitInstallationLocator locator = CreateInstalledLocator();
        using SharedMediaRepository repository = (await SharedMediaRepository.OpenAsync(
            locator,
            folder,
            _ => CreateRunner(),
            CancellationToken.None))!;

        SharedMediaCommit? commit = await repository.CommitFilesAsync(
            [inside, outside],
            "nested media",
            CancellationToken.None);

        Assert.That(commit, Is.Not.Null);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(commit!.Files, Is.EqualTo(new[] { inside }));
            Assert.That(
                await GetCommitFileNamesAsync(Root, commit.Sha),
                Is.EqualTo(new[] { $"nested/{FolderName}/{MediaName}" }));
            GitCommandResult tracked = await RunGitAsync("ls-files", "-z");
            Assert.That(GitCliRunner.SplitNullSeparated(tracked.Stdout), Does.Not.Contain("nested/outside 素材.png"));
        });
    }

    [Test]
    public async Task Commit_files_without_identity_throws_identity_required()
    {
        await RunGitAsync("config", "--local", "--unset", "user.name");
        await RunGitAsync("config", "--local", "--unset", "user.email");
        string file = Path.Combine(Root, $"新しい {MediaName}");
        await File.WriteAllTextAsync(file, "media\n");

        GitInstallationLocator locator = CreateInstalledLocator();
        using SharedMediaRepository repository = (await SharedMediaRepository.OpenAsync(
            locator,
            Root,
            _ => CreateRunner(),
            CancellationToken.None))!;

        await Assert.ThrowsAsync<GitIdentityRequiredException>(
            () => repository.CommitFilesAsync([file], "commit media", CancellationToken.None));
    }

    [Test]
    public async Task Get_identity_returns_the_configured_identity_and_null_without_one()
    {
        GitInstallationLocator locator = CreateInstalledLocator();
        using SharedMediaRepository repository = (await SharedMediaRepository.OpenAsync(
            locator,
            Root,
            _ => CreateRunner(),
            CancellationToken.None))!;

        GitIdentity? configured = await repository.GetIdentityAsync(CancellationToken.None);
        await RunGitAsync("config", "--local", "--unset", "user.name");
        await RunGitAsync("config", "--local", "--unset", "user.email");
        GitIdentity? missing = await repository.GetIdentityAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(configured, Is.EqualTo(new GitIdentity("Beutl Test", "beutl-test@example.invalid")));
            Assert.That(missing, Is.Null);
        });
    }

    [Test]
    public async Task Set_local_identity_writes_the_config_and_a_later_commit_succeeds()
    {
        await RunGitAsync("config", "--local", "--unset", "user.name");
        await RunGitAsync("config", "--local", "--unset", "user.email");
        string file = Path.Combine(Root, "identity.png");
        await File.WriteAllTextAsync(file, "media\n");
        GitInstallationLocator locator = CreateInstalledLocator();
        using SharedMediaRepository repository = (await SharedMediaRepository.OpenAsync(
            locator,
            Root,
            _ => CreateRunner(),
            CancellationToken.None))!;

        await repository.SetLocalIdentityAsync(TestIdentity, CancellationToken.None);

        GitCommandResult name = await RunGitAsync("config", "--local", "--get", "user.name");
        GitCommandResult email = await RunGitAsync("config", "--local", "--get", "user.email");
        SharedMediaCommit? commit = await repository.CommitFilesAsync(
            [file],
            "commit media",
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(name.Stdout.Trim(), Is.EqualTo(TestIdentity.Name));
            Assert.That(email.Stdout.Trim(), Is.EqualTo(TestIdentity.Email));
            Assert.That(commit, Is.Not.Null);
        });
    }

    [Test]
    public async Task Push_sends_the_commit_to_a_bare_remote()
    {
        (SharedMediaRepository repository, string folder) = await CreateSharedRepositoryAsync();
        using (repository)
        {
            string bare = await CreateBareRemoteAsync();
            await PublishAsync(repository, bare);
            string head = await GetHeadAsync(folder);
            string peer = await ClonePeerAsync(bare);

            Assert.That(await GetHeadAsync(peer), Is.EqualTo(head));
            Assert.That(
                await File.ReadAllTextAsync(Path.Combine(peer, MediaName)),
                Is.EqualTo("initial media\n"));
        }
    }

    [Test]
    public async Task Pull_brings_new_peer_files_and_an_equal_pull_changes_nothing()
    {
        (SharedMediaRepository repository, string folder) = await CreateSharedRepositoryAsync();
        using (repository)
        {
            string bare = await CreateBareRemoteAsync();
            await PublishAsync(repository, bare);
            string peer = await ClonePeerAsync(bare);
            const string newFile = "新しい 素材.png";
            await CommitInAsync(peer, newFile, "from peer\n", "peer media");

            RemoteOpResult first = await repository.PullAsync(progress: null, CancellationToken.None);
            Assert.That(first, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(
                await File.ReadAllTextAsync(Path.Combine(folder, newFile)),
                Is.EqualTo("from peer\n"));
            string head = await GetHeadAsync(folder);

            RemoteOpResult second = await repository.PullAsync(progress: null, CancellationToken.None);
            await Assert.MultipleAsync(async () =>
            {
                Assert.That(second, Is.TypeOf<RemoteOpResult.Success>());
                Assert.That(await GetHeadAsync(folder), Is.EqualTo(head));
                Assert.That(
                    await File.ReadAllTextAsync(Path.Combine(folder, newFile)),
                    Is.EqualTo("from peer\n"));
                GitCommandResult status = await RunGitInAsync(
                    folder,
                    "status",
                    "--porcelain=v1",
                    "-z");
                Assert.That(status.Stdout, Is.Empty);
            });
        }
    }

    [TestCase("media")]
    [TestCase("media.LOCK")]
    public async Task Pull_fetches_the_configured_origin_branch_when_its_tracking_ref_is_missing(string branchName)
    {
        (SharedMediaRepository repository, string folder) = await CreateSharedRepositoryAsync();
        using (repository)
        {
            string bare = await CreateBareRemoteAsync();
            await PublishAsync(repository, bare);
            string peer = await ClonePeerAsync(bare);

            await RunGitInAsync(peer, "switch", "-c", branchName);
            await RunGitInAsync(peer, "push", "--set-upstream", "origin", branchName);
            await CommitInAsync(peer, $"{branchName} 素材.png", $"from {branchName}\n", $"{branchName} branch update");

            await RunGitInAsync(peer, "switch", "main");
            await CommitInAsync(peer, "main 素材.png", "from main\n", "main branch update");
            await RunGitInAsync(peer, "push", "origin", "main");

            await RunGitInAsync(folder, "config", "--local", "--remove-section", "branch.main");
            await File.WriteAllTextAsync(
                Path.Combine(folder, ".git", "branch-upstream-config"),
                $"[branch \"main\"]\n\tremote = origin\n\tmerge = refs/heads/{branchName}\n\tmerge = refs/heads/not-followed\n");
            await RunGitInAsync(folder, "config", "--local", "include.path", "branch-upstream-config");
            await RunGitInAsync(folder, "config", "--local", "--unset-all", "remote.origin.fetch");

            RemoteOpResult result = await repository.PullAsync(progress: null, CancellationToken.None);

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
                Assert.That(
                    await File.ReadAllTextAsync(Path.Combine(folder, $"{branchName} 素材.png")),
                    Is.EqualTo($"from {branchName}\n"));
                Assert.That(File.Exists(Path.Combine(folder, "main 素材.png")), Is.False);
            });
        }
    }

    [Test]
    public async Task Pull_returns_diverged_and_keeps_local_files_when_histories_fork()
    {
        (SharedMediaRepository repository, string folder) = await CreateSharedRepositoryAsync();
        using (repository)
        {
            string bare = await CreateBareRemoteAsync();
            await PublishAsync(repository, bare);
            string peer = await ClonePeerAsync(bare);
            string localFile = Path.Combine(folder, "local 素材.png");
            await File.WriteAllTextAsync(localFile, "local change\n");
            SharedMediaCommit? localCommit = await repository.CommitFilesAsync(
                [localFile],
                "local media",
                CancellationToken.None);
            Assert.That(localCommit, Is.Not.Null);
            await CommitInAsync(peer, "peer 素材.png", "remote change\n", "peer media");

            RemoteOpResult result = await repository.PullAsync(progress: null, CancellationToken.None);

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(result, Is.TypeOf<RemoteOpResult.Diverged>());
                Assert.That(await GetHeadAsync(folder), Is.EqualTo(localCommit!.Sha));
                Assert.That(
                    await File.ReadAllTextAsync(localFile),
                    Is.EqualTo("local change\n"));
                Assert.That(File.Exists(Path.Combine(folder, "peer 素材.png")), Is.False);
            });
        }
    }

    [Test]
    public async Task Pull_keeps_an_uncommitted_modification_the_incoming_commit_does_not_touch()
    {
        (SharedMediaRepository repository, string folder) = await CreateSharedRepositoryAsync();
        using (repository)
        {
            string bare = await CreateBareRemoteAsync();
            await PublishAsync(repository, bare);
            string peer = await ClonePeerAsync(bare);
            string tracked = Path.Combine(folder, MediaName);
            await File.WriteAllTextAsync(tracked, "local edit\n");
            await CommitInAsync(peer, "peer 追加.png", "from peer\n", "peer media");

            RemoteOpResult result = await repository.PullAsync(progress: null, CancellationToken.None);

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
                Assert.That(await File.ReadAllTextAsync(tracked), Is.EqualTo("local edit\n"));
                Assert.That(
                    await File.ReadAllTextAsync(Path.Combine(folder, "peer 追加.png")),
                    Is.EqualTo("from peer\n"));
            });
        }
    }

    [Test]
    public async Task Pull_without_origin_or_upstream_fails_without_throwing()
    {
        (SharedMediaRepository repository, _) = await CreateSharedRepositoryAsync();
        using (repository)
        {
            RemoteOpResult withoutOrigin = await repository.PullAsync(progress: null, CancellationToken.None);
            Assert.That(
                ((RemoteOpResult.Failed)withoutOrigin).Stderr,
                Does.Contain("origin"));

            string bare = await CreateBareRemoteAsync();
            await repository.SetRemoteAsync(GitRemoteUrl.Parse(bare), CancellationToken.None);
            RemoteOpResult withoutUpstream = await repository.PullAsync(progress: null, CancellationToken.None);
            Assert.That(
                ((RemoteOpResult.Failed)withoutUpstream).Stderr,
                Does.Contain("upstream"));
        }
    }

    [Test]
    public async Task Initialize_makes_a_media_folder_a_repository_and_commits_its_files()
    {
        string folder = Path.Combine(CreateTemporaryDirectory(), FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, MediaName), "media\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt"), "notes\n");
        GitInstallationLocator locator = CreateInstalledLocator();

        using SharedMediaRepository repository = await SharedMediaRepository.InitializeAsync(
            locator,
            folder,
            TestIdentity,
            _ => CreateRunner(),
            CancellationToken.None);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(FilePathComparison.AreSameCanonicalPath(repository.Location, folder), Is.True);
            Assert.That(repository.IsRepositoryTop, Is.True);
            Assert.That(
                await GetCommitFileNamesAsync(folder, "HEAD"),
                Is.EquivalentTo(new[] { MediaName, "notes.txt", ".gitignore", ".gitattributes" }));
            Assert.That(
                await File.ReadAllTextAsync(Path.Combine(folder, ".gitignore")),
                Is.EqualTo("**/.beutl/\n*.[tT][mM][pP]\n"));
            Assert.That(File.Exists(Path.Combine(folder, ".gitattributes")), Is.True);
        });
    }

    [Test]
    public async Task Initialize_without_identity_throws_identity_required()
    {
        string folder = Path.Combine(CreateTemporaryDirectory(), FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, MediaName), "media\n");
        GitInstallationLocator locator = CreateInstalledLocator();

        await Assert.ThrowsAsync<GitIdentityRequiredException>(
            () => SharedMediaRepository.InitializeAsync(
                locator,
                folder,
                null,
                _ => CreateRunner(),
                CancellationToken.None));
        Assert.That(Directory.Exists(Path.Combine(folder, ".git")), Is.False);
    }

    [Test]
    public async Task Initialize_with_git_lfs_writes_the_managed_block_and_stores_media_in_lfs()
    {
        GitInstallationLocator locator = CreateInstalledLocator(lfsInstalled: true);
        if (!(await locator.LocateAsync(CancellationToken.None)).LfsInstalled)
        {
            Assert.Ignore("Git LFS is not installed.");
        }

        try
        {
            await RunGitAsync("lfs", "version");
        }
        catch (GitOperationException)
        {
            Assert.Ignore("Git LFS is not installed.");
        }

        string folder = Path.Combine(CreateTemporaryDirectory(), FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, MediaName), "media\n");

        using SharedMediaRepository repository = await SharedMediaRepository.InitializeAsync(
            locator,
            folder,
            TestIdentity,
            _ => CreateRunner(),
            CancellationToken.None);

        string attributes = await File.ReadAllTextAsync(Path.Combine(folder, ".gitattributes"));
        GitCommandResult listed = await RunGitInAsync(folder, "lfs", "ls-files");
        Assert.Multiple(() =>
        {
            Assert.That(attributes, Does.Contain("# BEGIN BEUTL MANAGED LFS"));
            Assert.That(attributes, Does.Contain("# END BEUTL MANAGED LFS"));
            Assert.That(listed.Stdout, Does.Contain(MediaName));
        });
    }

    [Test]
    public async Task Initialize_rejects_a_folder_inside_another_work_tree()
    {
        string folder = Path.Combine(Root, "inside 素材");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, MediaName), "media\n");
        GitInstallationLocator locator = CreateInstalledLocator();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => SharedMediaRepository.InitializeAsync(
                locator,
                folder,
                TestIdentity,
                _ => CreateRunner(),
                CancellationToken.None));
        Assert.That(Directory.Exists(Path.Combine(folder, ".git")), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Cloning_into_a_shared_media_location_opens_it_as_a_repository_top(
        bool destinationExistsEmpty)
    {
        await CommitFileAsync(MediaName, "media\n", "media only");
        string bare = Path.Combine(CreateTemporaryDirectory(), "remote.git");
        await RunGitAsync("clone", "--bare", "--no-hardlinks", Root, bare);
        string sharedParent = CreateTemporaryDirectory();
        string destination = Path.Combine(sharedParent, FolderName);
        if (destinationExistsEmpty)
        {
            Directory.CreateDirectory(destination);
        }

        GitInstallationLocator locator = CreateInstalledLocator();
        var cloner = new GitRepositoryCloner(locator, _ => CreateRunner());
        await cloner.CloneAsync(bare, destination);
        using SharedMediaRepository? repository = await SharedMediaRepository.OpenAsync(
            locator,
            destination,
            _ => CreateRunner(),
            CancellationToken.None);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(repository, Is.Not.Null);
            Assert.That(repository!.IsRepositoryTop, Is.True);
            Assert.That(FilePathComparison.AreSameCanonicalPath(repository.Location, destination), Is.True);
            Assert.That(
                FilePathComparison.AreSameCanonicalPath(repository.RepositoryRoot, destination),
                Is.True);
            Assert.That(
                await File.ReadAllTextAsync(Path.Combine(destination, MediaName)),
                Is.EqualTo("media\n"));
            Assert.That(
                Directory.EnumerateFiles(destination, "*.bep", SearchOption.AllDirectories),
                Is.Empty);
        });
    }

    private async Task<(SharedMediaRepository Repository, string Folder)> CreateSharedRepositoryAsync()
    {
        string folder = Path.Combine(CreateTemporaryDirectory(), FolderName);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, MediaName), "initial media\n");
        GitInstallationLocator locator = CreateInstalledLocator();
        SharedMediaRepository repository = await SharedMediaRepository.InitializeAsync(
            locator,
            folder,
            TestIdentity,
            _ => CreateRunner(),
            CancellationToken.None);
        return (repository, folder);
    }

    private async Task PublishAsync(SharedMediaRepository repository, string bare)
    {
        await repository.SetRemoteAsync(GitRemoteUrl.Parse(bare), CancellationToken.None);
        Assert.That(
            await repository.PushAsync(progress: null, CancellationToken.None),
            Is.TypeOf<RemoteOpResult.Success>());
    }

    private async Task<string> CreateBareRemoteAsync()
    {
        string remoteRoot = Path.Combine(CreateTemporaryDirectory(), "remote.git");
        Directory.CreateDirectory(remoteRoot);
        await RunGitInAsync(remoteRoot, "init", "--bare", "-b", "main");
        return remoteRoot;
    }

    private async Task<string> ClonePeerAsync(string bare)
    {
        string parent = CreateTemporaryDirectory();
        string peerRoot = Path.Combine(parent, "Peer フォルダ");
        await RunGitInAsync(parent, "clone", "--branch", "main", bare, peerRoot);
        await RunGitInAsync(peerRoot, "config", "user.name", "Peer Test");
        await RunGitInAsync(peerRoot, "config", "user.email", "peer@example.invalid");
        await RunGitInAsync(peerRoot, "config", "commit.gpgsign", "false");
        return peerRoot;
    }

    private async Task CommitInAsync(
        string repositoryRoot,
        string relativePath,
        string contents,
        string message)
    {
        string path = Path.Combine(repositoryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, contents);
        string gitPath = relativePath.Replace('\\', '/');
        await RunGitInAsync(repositoryRoot, "add", "--", gitPath);
        await RunGitInAsync(repositoryRoot, "commit", "-m", message);
        await RunGitInAsync(repositoryRoot, "push");
    }

    private async Task<string> GetHeadAsync(string repositoryRoot)
        => (await RunGitInAsync(repositoryRoot, "rev-parse", "HEAD")).Stdout.Trim();

    private async Task<IReadOnlyList<string>> GetCommitFileNamesAsync(
        string repositoryRoot,
        string revision)
    {
        GitCommandResult result = await RunGitInAsync(
            repositoryRoot,
            "show",
            "--no-show-signature",
            "--format=",
            "--name-only",
            "--no-renames",
            "-z",
            revision);
        return GitCliRunner.SplitNullSeparated(result.Stdout);
    }

    private Task<GitCommandResult> RunGitInAsync(string repositoryRoot, params string[] arguments)
    {
        var repository = new RepositoryInfo(repositoryRoot, repositoryRoot);
        return CreateRunner().RunAsync(
            repository,
            arguments,
            GitCommandOptions.Local,
            CancellationToken.None);
    }
}
