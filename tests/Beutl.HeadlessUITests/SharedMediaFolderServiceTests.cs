using System.Net;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaFolderServiceTests
{
    [AvaloniaTest]
    public void Add_names_a_folder_after_itself_reuses_its_name_and_numbers_a_clash()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-add-").FullName;
        try
        {
            string first = Directory.CreateDirectory(Path.Combine(work, "a", "footage")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(work, "b", "footage")).FullName;
            string third = Directory.CreateDirectory(Path.Combine(work, "c", "footage")).FullName;
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(config);

            string firstName = service.Add(first);
            string repeated = service.Add(first + Path.DirectorySeparatorChar);
            string secondName = service.Add(second);
            string thirdName = service.Add(third);

            Assert.Multiple(() =>
            {
                Assert.That(firstName, Is.EqualTo("footage"));
                Assert.That(repeated, Is.EqualTo("footage"));
                Assert.That(secondName, Is.EqualTo("footage 2"));
                Assert.That(thirdName, Is.EqualTo("footage 3"));
                Assert.That(service.Current.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(first)));
                Assert.That(service.Current.Locations["footage 2"], Is.EqualTo(Path.TrimEndingDirectorySeparator(second)));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public void Add_replaces_refused_characters_and_trims_a_trailing_dot_or_space()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("A folder name ending in a dot or holding ':' or '*' cannot be made on Windows.");
        string work = Directory.CreateTempSubdirectory("beutl-shared-sanitize-").FullName;
        try
        {
            var config = new EditorConfig();
            var service = new SharedMediaFolderService(config);

            string replaced = service.Add(Path.Combine(work, "foot:age*."));
            string trimmed = service.Add(Path.Combine(work, "name "));

            Assert.Multiple(() =>
            {
                Assert.That(replaced, Is.EqualTo("foot_age_"));
                Assert.That(trimmed, Is.EqualTo("name"));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public void Changed_carries_previous_and_current_maps_and_Remove_rebuilds_the_current_one()
    {
        var config = new EditorConfig();
        using var service = new SharedMediaFolderService(config);
        var changes = new List<SharedMediaFoldersChangedEventArgs>();
        service.Changed += (_, e) => changes.Add(e);
        string folderA = Path.Combine(Path.GetTempPath(), "beutl-shared-event-a");
        string folderB = Path.Combine(Path.GetTempPath(), "beutl-shared-event-b");

        service.SetLocation("footage", folderA);
        service.SetLocation("footage", folderB);
        service.Remove("footage");

        Assert.Multiple(() =>
        {
            Assert.That(changes, Has.Count.EqualTo(3));
            Assert.That(changes[0].Previous.Locations, Is.Empty);
            Assert.That(changes[0].Current.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderA)));
            Assert.That(changes[1].Previous.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderA)));
            Assert.That(changes[1].Current.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB)));
            Assert.That(changes[2].Previous.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB)));
            Assert.That(changes[2].Current.Locations, Is.Empty);
            Assert.That(service.Current.Locations, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task A_named_folder_that_is_a_repository_top_gets_its_remote_and_raises_Changed_once()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-remote-").FullName;
        try
        {
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, footage, "init");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            await service.RefreshRemotesAsync(CancellationToken.None);
            var changes = new List<SharedMediaFoldersChangedEventArgs>();
            service.Changed += (_, e) => changes.Add(e);
            await GitTestSupport.RunGitAsync(
                gitPath,
                footage,
                "remote",
                "add",
                "origin",
                "https://example.com/media.git");

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.GetRemote("footage"),
                    Is.EqualTo("https://example.com/media.git"));
                Assert.That(changes, Has.Count.EqualTo(1));
                Assert.That(changes[0].Previous.Locations, Is.EqualTo(changes[0].Current.Locations));
                Assert.That(changes[0].Current.Locations["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footage)));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_folder_inside_another_work_tree_and_a_plain_folder_get_no_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-nested-").FullName;
        try
        {
            string outer = Directory.CreateDirectory(Path.Combine(work, "outer")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, outer, "init");
            await GitTestSupport.RunGitAsync(
                gitPath,
                outer,
                "remote",
                "add",
                "origin",
                "https://example.com/outer.git");
            string nested = Directory.CreateDirectory(Path.Combine(outer, "nested")).FullName;
            string plain = Directory.CreateDirectory(Path.Combine(work, "plain")).FullName;
            var config = new EditorConfig();
            config.SharedMediaFolders["nested"] = nested;
            config.SharedMediaFolders["plain"] = plain;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.GetRemote("nested"), Is.Null);
                Assert.That(service.Current.GetRemote("plain"), Is.Null);
                Assert.That(service.Current.Remotes, Is.Empty);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_subfolder_of_the_default_root_that_is_a_repository_top_gets_its_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-default-").FullName;
        try
        {
            string defaultRoot = Path.Combine(work, "default");
            string footage = Directory.CreateDirectory(Path.Combine(defaultRoot, "footage")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, footage, "init");
            await GitTestSupport.RunGitAsync(
                gitPath,
                footage,
                "remote",
                "add",
                "origin",
                "https://example.com/default-footage.git");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath), defaultRoot);

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.Locations, Is.Empty);
                Assert.That(service.Current.GetRemote("footage"),
                    Is.EqualTo("https://example.com/default-footage.git"));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_initializes_a_plain_folder_pushes_media_and_learns_the_origin()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-plain-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string origin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath, Path.Combine(work, "origin.git"));
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip-a.png"), "a\n");
            await File.WriteAllTextAsync(Path.Combine(footage, "clip-b.png"), "b\n");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = async (name, _, _, media, ct) =>
            {
                connectCalls++;
                await media.SetRemoteAsync(GitRemoteUrl.Parse(origin), ct);
            };
            int identityCalls = 0;
            bool? identityOnUiThread = null;
            var identity = new GitIdentity("Shared Media Test", "shared-media@example.invalid");

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                _ =>
                {
                    identityCalls++;
                    identityOnUiThread = Dispatcher.UIThread.CheckAccess();
                    return Task.FromResult<GitIdentity?>(identity);
                },
                progress: null,
                CancellationToken.None);

            string originUrl = (await GitTestSupport.RunGitAsync(
                gitPath, footage, "remote", "get-url", "origin")).Trim();
            string originFiles = await GitTestSupport.RunGitAsync(
                gitPath, origin, "ls-tree", "-r", "--name-only", "HEAD");
            string configuredName = (await GitTestSupport.RunGitAsync(
                gitPath, footage, "config", "--local", "--get", "user.name")).Trim();
            string configuredEmail = (await GitTestSupport.RunGitAsync(
                gitPath, footage, "config", "--local", "--get", "user.email")).Trim();
            string attributes = await File.ReadAllTextAsync(Path.Combine(footage, ".gitattributes"));
            GitAvailability availability = await new GitInstallationLocator(
                new VersionControlConfig { GitExecutablePath = { Value = gitPath } }).LocateAsync(CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Published>());
                Assert.That(((SharedMediaPublishResult.Published)result).Remote, Is.EqualTo(origin));
                Assert.That(service.Current.GetRemote("footage"), Is.EqualTo(origin));
                Assert.That(originUrl, Is.EqualTo(origin));
                Assert.That(originFiles, Does.Contain("clip-a.png"));
                Assert.That(originFiles, Does.Contain("clip-b.png"));
                Assert.That(connectCalls, Is.EqualTo(1));
                Assert.That(identityCalls, Is.EqualTo(1));
                Assert.That(identityOnUiThread, Is.True);
                Assert.That(configuredName, Is.EqualTo(identity.Name));
                Assert.That(configuredEmail, Is.EqualTo(identity.Email));
            });
            if (availability.State == GitAvailabilityState.Installed && availability.LfsInstalled)
            {
                Assert.That(attributes, Does.Contain("# BEGIN BEUTL MANAGED LFS"));
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_publishes_an_existing_top_without_a_second_initial_commit()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-top-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string origin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath, Path.Combine(work, "origin.git"));
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, origin: null);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath, footage, "existing.png", "existing\n", "initial");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            service.ConnectHostedRemoteForTesting = (_, _, _, media, ct) =>
                media.SetRemoteAsync(GitRemoteUrl.Parse(origin), ct);
            int identityCalls = 0;

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                _ =>
                {
                    identityCalls++;
                    return Task.FromResult<GitIdentity?>(null);
                },
                progress: null,
                CancellationToken.None);

            string headAfter = (await GitTestSupport.RunGitAsync(
                gitPath, footage, "rev-parse", "HEAD")).Trim();
            string commitCount = (await GitTestSupport.RunGitAsync(
                gitPath, footage, "rev-list", "--count", "HEAD")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Published>());
                Assert.That(((SharedMediaPublishResult.Published)result).Remote, Is.EqualTo(origin));
                Assert.That(headAfter, Is.EqualTo(initialHead));
                Assert.That(commitCount, Is.EqualTo("1"));
                Assert.That(identityCalls, Is.Zero);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task PublishAsync_returns_SignInRequired_when_signed_out_and_leaves_the_folder_unchanged(bool apiIsNull)
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-signin-").FullName;
        try
        {
            await using FakeBeutlApi api = FakeBeutlApi.CreateSignedOut();
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                apiIsNull ? null : api.Application,
                requestIdentity: null,
                progress: null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.SignInRequired>());
                Assert.That(Directory.Exists(Path.Combine(footage, ".git")), Is.False);
                Assert.That(File.ReadAllText(Path.Combine(footage, "clip.png")), Is.EqualTo("clip\n"));
                Assert.That(connectCalls, Is.Zero);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_returns_InsideAnotherRepository_for_a_folder_inside_another_work_tree()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-inside-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string outer = Directory.CreateDirectory(Path.Combine(work, "outer")).FullName;
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, outer, origin: null);
            string footage = Directory.CreateDirectory(Path.Combine(outer, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                requestIdentity: null,
                progress: null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.InsideAnotherRepository>());
                Assert.That(Directory.Exists(Path.Combine(footage, ".git")), Is.False);
                Assert.That(connectCalls, Is.Zero);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_returns_AlreadyHasRemote_and_leaves_a_top_with_an_origin_unchanged()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-origin-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            const string remote = "https://example.com/media.git";
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, remote);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath, footage, "existing.png", "existing\n", "initial");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                requestIdentity: null,
                progress: null,
                CancellationToken.None);

            string originUrl = (await GitTestSupport.RunGitAsync(
                gitPath, footage, "remote", "get-url", "origin")).Trim();
            string headAfter = (await GitTestSupport.RunGitAsync(
                gitPath, footage, "rev-parse", "HEAD")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.AlreadyHasRemote>());
                Assert.That(((SharedMediaPublishResult.AlreadyHasRemote)result).Remote, Is.EqualTo(remote));
                Assert.That(originUrl, Is.EqualTo(remote));
                Assert.That(headAfter, Is.EqualTo(initialHead));
                Assert.That(connectCalls, Is.Zero);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_refuses_a_name_Beutl_Hosted_Git_refuses_before_touching_the_folder()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-long-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string name = new('a', 81);
            string folder = Directory.CreateDirectory(Path.Combine(work, name)).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "clip.png"), "clip\n");
            var config = new EditorConfig();
            config.SharedMediaFolders[name] = folder;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };

            SharedMediaPublishResult result = await service.PublishAsync(
                name,
                api.Application,
                _ => Task.FromResult<GitIdentity?>(new GitIdentity("Shared Media Test", "shared-media@example.invalid")),
                progress: null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(((SharedMediaPublishResult.Failed)result).Reason,
                    Is.EqualTo(Strings.HostedGit_InvalidRepositoryName));
                Assert.That(connectCalls, Is.Zero);
                Assert.That(Directory.Exists(Path.Combine(folder, ".git")), Is.False);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_returns_Failed_without_a_commit_when_no_identity_is_given()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-no-identity-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int identityCalls = 0;
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                _ =>
                {
                    identityCalls++;
                    return Task.FromResult<GitIdentity?>(null);
                },
                progress: null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(((SharedMediaPublishResult.Failed)result).Reason, Is.Not.Empty);
                Assert.That(identityCalls, Is.EqualTo(1));
                Assert.That(connectCalls, Is.Zero);
                Assert.That(Directory.Exists(Path.Combine(footage, ".git")), Is.False);
                Assert.That(File.ReadAllText(Path.Combine(footage, "clip.png")), Is.EqualTo("clip\n"));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_returns_Failed_when_the_folder_location_does_not_exist()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-missing-").FullName;
        try
        {
            await using FakeBeutlApi api = FakeBeutlApi.CreateSignedOut();
            string footage = Path.Combine(work, "footage");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                requestIdentity: null,
                progress: null,
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(((SharedMediaPublishResult.Failed)result).Reason, Is.Not.Empty);
                Assert.That(Directory.Exists(footage), Is.False);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public Task PublishAsync_creates_the_hosted_repository_as_media()
        => PublishAndReadKindAsync(holdsProject: false, expectedKind: "media");

    [AvaloniaTest]
    public Task PublishAsync_creates_a_folder_that_holds_a_project_as_a_project()
        => PublishAndReadKindAsync(holdsProject: true, expectedKind: "project");

    private static async Task PublishAndReadKindAsync(bool holdsProject, string expectedKind)
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-media-kind-").FullName;
        try
        {
            using var handler = new RecordingPostHandler();
            using var http = new HttpClient(handler);
            await using var clients = new BeutlApiApplication(
                http,
                new ExtensionProvider(new ExtensionConfig()),
                new ViewConfig(),
                new UpdateConfig());
            AiTestSupport.SetAuthenticatedUser(clients, "owner");
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            if (holdsProject)
            {
                string sub = Directory.CreateDirectory(Path.Combine(footage, "Sub")).FullName;
                await File.WriteAllTextAsync(Path.Combine(sub, $"Project.{EditorConstants.ProjectFileExtension}"), "{}");
            }
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            var identity = new GitIdentity("Shared Media Test", "shared-media@example.invalid");

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                clients,
                _ => Task.FromResult<GitIdentity?>(identity),
                progress: null,
                CancellationToken.None);

            Assert.That(handler.PostBodies, Has.Count.EqualTo(1));
            using JsonDocument body = JsonDocument.Parse(handler.PostBodies[0]);
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(body.RootElement.GetProperty("kind").GetString(), Is.EqualTo(expectedKind));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static GitInstallationLocator CreateLocator(string gitPath)
        => new(new VersionControlConfig { GitExecutablePath = { Value = gitPath } });

    private sealed class RecordingPostHandler : HttpMessageHandler
    {
        public List<string> PostBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/v3/repos")
            {
                PostBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}

internal sealed class FakeBeutlApi : IAsyncDisposable
{
    private readonly HttpClient _http;

    private FakeBeutlApi(HttpClient http, BeutlApiApplication application)
    {
        _http = http;
        Application = application;
    }

    public BeutlApiApplication Application { get; }

    public static FakeBeutlApi CreateSignedOut()
    {
        var http = new HttpClient(new UnusedHttpHandler());
        var application = new BeutlApiApplication(
            http,
            new ExtensionProvider(new ExtensionConfig()),
            new ViewConfig(),
            new UpdateConfig(),
            static () => new HttpClient(),
            persistAuthenticatedUser: _ => { });
        return new FakeBeutlApi(http, application);
    }

    public static async Task<FakeBeutlApi> CreateSignedInAsync()
    {
        FakeBeutlApi api = CreateSignedOut();
        await api.Application.RunInteractiveAuthenticationAsync(
            _ => Task.FromResult(CreateUser(api.Application)),
            CancellationToken.None);
        return api;
    }

    public async ValueTask DisposeAsync()
    {
        await Application.DisposeAsync();
        _http.Dispose();
    }

    private static AuthenticatedUser CreateUser(BeutlApiApplication api)
        => new(new Profile(new ProfileResponse
        {
            Id = "example-owner",
            Name = "sample",
            DisplayName = "Sample",
            Bio = null,
            IconId = null,
            IconUrl = null,
        }, api), new AuthResponse
        {
            Token = "example",
            RefreshToken = "example-refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
        }, api, DateTime.UtcNow);

    private sealed class UnusedHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("The fake API makes no HTTP requests.");
    }
}
