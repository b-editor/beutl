using System.Net;
using System.Net.Http.Json;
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
using Beutl.Testing.Headless;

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
                Assert.That(
                    service.Current.Locations["footage 2"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(second))
                );
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public void Add_replaces_refused_characters_and_trims_a_trailing_dot_or_space()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("A folder name ending in a dot or holding ':' or '*' cannot be made on Windows.");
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
            TestFolders.Delete(work);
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
            Assert.That(
                changes[0].Current.Locations["footage"],
                Is.EqualTo(Path.TrimEndingDirectorySeparator(folderA))
            );
            Assert.That(
                changes[1].Previous.Locations["footage"],
                Is.EqualTo(Path.TrimEndingDirectorySeparator(folderA))
            );
            Assert.That(
                changes[1].Current.Locations["footage"],
                Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB))
            );
            Assert.That(
                changes[2].Previous.Locations["footage"],
                Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB))
            );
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
                "https://example.com/media.git"
            );

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.GetRemote("footage"), Is.EqualTo("https://example.com/media.git"));
                Assert.That(changes, Has.Count.EqualTo(1));
                Assert.That(changes[0].Previous.Locations, Is.EqualTo(changes[0].Current.Locations));
                Assert.That(
                    changes[0].Current.Locations["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footage))
                );
            });
        }
        finally
        {
            TestFolders.Delete(work);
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
                "https://example.com/outer.git"
            );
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
            TestFolders.Delete(work);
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
                "https://example.com/default-footage.git"
            );
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath), defaultRoot);

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.Locations, Is.Empty);
                Assert.That(
                    service.Current.GetRemote("footage"),
                    Is.EqualTo("https://example.com/default-footage.git")
                );
            });
        }
        finally
        {
            TestFolders.Delete(work);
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
                gitPath,
                Path.Combine(work, "origin.git")
            );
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
                CancellationToken.None
            );

            string originUrl = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "remote", "get-url", "origin")
            ).Trim();
            string originFiles = await GitTestSupport.RunGitAsync(
                gitPath,
                origin,
                "ls-tree",
                "-r",
                "--name-only",
                "HEAD"
            );
            string configuredName = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "config", "--local", "--get", "user.name")
            ).Trim();
            string configuredEmail = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "config", "--local", "--get", "user.email")
            ).Trim();
            string attributes = await File.ReadAllTextAsync(Path.Combine(footage, ".gitattributes"));
            GitAvailability availability = await new GitInstallationLocator(
                new VersionControlConfig { GitExecutablePath = { Value = gitPath } }
            ).LocateAsync(CancellationToken.None);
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
            TestFolders.Delete(work);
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
                gitPath,
                Path.Combine(work, "origin.git")
            );
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, origin: null);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                footage,
                "existing.png",
                "existing\n",
                "initial"
            );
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
                CancellationToken.None
            );

            string headAfter = (await GitTestSupport.RunGitAsync(gitPath, footage, "rev-parse", "HEAD")).Trim();
            string commitCount = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "rev-list", "--count", "HEAD")
            ).Trim();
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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task PublishAsync_retries_a_hosted_origin_without_an_upstream_and_publishes_it(bool withCredentials)
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-finish-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string hostedId = Guid.NewGuid().ToString("D");
            string hostedRemote = $"https://beutl.example/api/v3/git/{hostedId}.git";
            string configuredRemote = withCredentials
                ? $"https://user:token@beutl.example/api/v3/git/{hostedId}.git"
                : hostedRemote;
            string pushOrigin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath,
                Path.Combine(work, "push-origin.git")
            );
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, configuredRemote);
            await GitTestSupport.RunGitAsync(gitPath, footage, "remote", "set-url", "--push", "origin", pushOrigin);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                footage,
                "existing.png",
                "existing\n",
                "initial"
            );
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };
            int reconnectCalls = 0;
            service.ReconnectHostedRemoteForTesting = (_, _, _, _, _, _) =>
            {
                reconnectCalls++;
                return Task.CompletedTask;
            };
            int identityCalls = 0;
            var identity = new GitIdentity("Shared Media Test", "shared-media@example.invalid");

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                _ =>
                {
                    identityCalls++;
                    return Task.FromResult<GitIdentity?>(identity);
                },
                progress: null,
                CancellationToken.None
            );

            string remoteHead = (await GitTestSupport.RunGitAsync(gitPath, pushOrigin, "rev-parse", "main")).Trim();
            string configuredRemoteName = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "config", "--local", "--get", "branch.main.remote")
            ).Trim();
            string configuredMergeRef = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "config", "--local", "--get", "branch.main.merge")
            ).Trim();
            string upstream = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "rev-parse", "--symbolic-full-name", "@{upstream}")
            ).Trim();
            string currentRemote = service.Current.GetRemote("footage") ?? string.Empty;
            bool stillUnpublished = service.Current.UnpublishedHostedFolders.Contains("footage");

            // Any push attempt now would fail: the second call must return AlreadyHasRemote without pushing.
            await GitTestSupport.RunGitAsync(
                gitPath,
                footage,
                "remote",
                "set-url",
                "--push",
                "origin",
                Path.Combine(work, "missing.git")
            );
            SharedMediaPublishResult second = await service.PublishAsync(
                "footage",
                api.Application,
                _ =>
                {
                    identityCalls++;
                    return Task.FromResult<GitIdentity?>(null);
                },
                progress: null,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Published>());
                Assert.That(((SharedMediaPublishResult.Published)result).Remote, Is.EqualTo(hostedRemote));
                Assert.That(connectCalls, Is.Zero);
                Assert.That(reconnectCalls, Is.EqualTo(1));
                Assert.That(identityCalls, Is.Zero);
                Assert.That(remoteHead, Is.EqualTo(initialHead));
                Assert.That(configuredRemoteName, Is.EqualTo("origin"));
                Assert.That(configuredMergeRef, Is.EqualTo("refs/heads/main"));
                Assert.That(upstream, Is.EqualTo("refs/remotes/origin/main"));
                Assert.That(currentRemote, Is.EqualTo(hostedRemote));
                Assert.That(stillUnpublished, Is.False);
                Assert.That(second, Is.TypeOf<SharedMediaPublishResult.AlreadyHasRemote>());
                Assert.That(((SharedMediaPublishResult.AlreadyHasRemote)second).Remote, Is.EqualTo(hostedRemote));
                Assert.That(connectCalls, Is.Zero);
                Assert.That(reconnectCalls, Is.EqualTo(1));
                Assert.That(identityCalls, Is.Zero);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_reconnecting_a_hosted_origin_requests_a_fresh_token_before_pushing()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-reconnect-").FullName;
        try
        {
            string hostedId = Guid.NewGuid().ToString("D");
            string hostedRemote = $"{BeutlApiApplication.BaseUrl}/api/v3/git/{hostedId}.git";
            string pushOrigin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath,
                Path.Combine(work, "push-origin.git")
            );
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, hostedRemote);
            await GitTestSupport.RunGitAsync(gitPath, footage, "remote", "set-url", "--push", "origin", pushOrigin);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                footage,
                "clip.png",
                "clip\n",
                "initial"
            );
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };
            var handler = new RetryHostedApiHandler(hostedId, hostedRemote);
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync(handler);

            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                requestIdentity: null,
                progress: null,
                CancellationToken.None
            );

            string headAfter = (await GitTestSupport.RunGitAsync(gitPath, footage, "rev-parse", "HEAD")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(
                    ((SharedMediaPublishResult.Failed)result).Reason,
                    Is.EqualTo(Strings.HostedGit_PushDestinationMismatch)
                );
                Assert.That(connectCalls, Is.Zero);
                Assert.That(handler.RepositoryRequests, Is.EqualTo(1));
                Assert.That(handler.TokenRequests, Is.EqualTo(1));
                Assert.That(headAfter, Is.EqualTo(initialHead));
                Assert.That(service.Current.GetRemote("footage"), Is.EqualTo(hostedRemote));
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_returns_AlreadyHasRemote_for_a_hosted_origin_with_a_configured_upstream()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-configured-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string hostedRemote = $"https://beutl.example/api/v3/git/{Guid.NewGuid():D}.git";
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, hostedRemote);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                footage,
                "existing.png",
                "existing\n",
                "initial"
            );
            await SharedMediaRepositoryServiceTests.SetUpstreamAsync(gitPath, footage);
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = (_, _, _, _, _) =>
            {
                connectCalls++;
                return Task.CompletedTask;
            };
            int identityCalls = 0;

            await service.RefreshRemotesAsync(CancellationToken.None);
            bool unpublishedAfterRefresh = service.Current.UnpublishedHostedFolders.Contains("footage");
            SharedMediaPublishResult result = await service.PublishAsync(
                "footage",
                api.Application,
                _ =>
                {
                    identityCalls++;
                    return Task.FromResult<GitIdentity?>(null);
                },
                progress: null,
                CancellationToken.None
            );

            string headAfter = (await GitTestSupport.RunGitAsync(gitPath, footage, "rev-parse", "HEAD")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(unpublishedAfterRefresh, Is.False);
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.AlreadyHasRemote>());
                Assert.That(((SharedMediaPublishResult.AlreadyHasRemote)result).Remote, Is.EqualTo(hostedRemote));
                Assert.That(headAfter, Is.EqualTo(initialHead));
                Assert.That(connectCalls, Is.Zero);
                Assert.That(identityCalls, Is.Zero);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_returns_Failed_when_the_push_succeeds_but_the_upstream_cannot_be_set()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-upstream-locked-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string hostedId = Guid.NewGuid().ToString("D");
            string hostedRemote = $"https://beutl.example/api/v3/git/{hostedId}.git";
            string pushOrigin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath,
                Path.Combine(work, "push-origin.git")
            );
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, hostedRemote);
            await GitTestSupport.RunGitAsync(gitPath, footage, "remote", "set-url", "--push", "origin", pushOrigin);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                footage,
                "existing.png",
                "existing\n",
                "initial"
            );
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            service.ReconnectHostedRemoteForTesting = (_, _, _, _, _, _) => Task.CompletedTask;
            string lockPath = Path.Combine(footage, ".git", "config.lock");
            await File.WriteAllTextAsync(lockPath, string.Empty);
            SharedMediaPublishResult first;
            try
            {
                first = await service.PublishAsync(
                    "footage",
                    api.Application,
                    requestIdentity: null,
                    progress: null,
                    CancellationToken.None
                );
            }
            finally
            {
                File.Delete(lockPath);
            }

            string remoteHead = (await GitTestSupport.RunGitAsync(gitPath, pushOrigin, "rev-parse", "main")).Trim();
            string currentRemote = service.Current.GetRemote("footage") ?? string.Empty;
            bool unpublished = service.Current.UnpublishedHostedFolders.Contains("footage");
            SharedMediaPublishResult second = await service.PublishAsync(
                "footage",
                api.Application,
                requestIdentity: null,
                progress: null,
                CancellationToken.None
            );
            string configuredRemoteName = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "config", "--local", "--get", "branch.main.remote")
            ).Trim();
            string configuredMergeRef = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "config", "--local", "--get", "branch.main.merge")
            ).Trim();

            Assert.Multiple(() =>
            {
                Assert.That(first, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(
                    ((SharedMediaPublishResult.Failed)first).Reason,
                    Is.EqualTo(SettingsStrings.SharedMediaFolder_PublishUpstreamMissing)
                );
                Assert.That(remoteHead, Is.EqualTo(initialHead));
                Assert.That(currentRemote, Is.EqualTo(hostedRemote));
                Assert.That(unpublished, Is.True);
                Assert.That(second, Is.TypeOf<SharedMediaPublishResult.Published>());
                Assert.That(configuredRemoteName, Is.EqualTo("origin"));
                Assert.That(configuredMergeRef, Is.EqualTo("refs/heads/main"));
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task PublishAsync_returns_SignInRequired_when_signed_out_and_leaves_the_folder_unchanged(
        bool apiIsNull
    )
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
                CancellationToken.None
            );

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
            TestFolders.Delete(work);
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
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.InsideAnotherRepository>());
                Assert.That(Directory.Exists(Path.Combine(footage, ".git")), Is.False);
                Assert.That(connectCalls, Is.Zero);
            });
        }
        finally
        {
            TestFolders.Delete(work);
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
                gitPath,
                footage,
                "existing.png",
                "existing\n",
                "initial"
            );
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
                CancellationToken.None
            );

            string originUrl = (
                await GitTestSupport.RunGitAsync(gitPath, footage, "remote", "get-url", "origin")
            ).Trim();
            string headAfter = (await GitTestSupport.RunGitAsync(gitPath, footage, "rev-parse", "HEAD")).Trim();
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
            TestFolders.Delete(work);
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
                _ =>
                    Task.FromResult<GitIdentity?>(new GitIdentity("Shared Media Test", "shared-media@example.invalid")),
                progress: null,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(
                    ((SharedMediaPublishResult.Failed)result).Reason,
                    Is.EqualTo(Strings.HostedGit_InvalidRepositoryName)
                );
                Assert.That(connectCalls, Is.Zero);
                Assert.That(Directory.Exists(Path.Combine(folder, ".git")), Is.False);
            });
        }
        finally
        {
            TestFolders.Delete(work);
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
                CancellationToken.None
            );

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
            TestFolders.Delete(work);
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
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<SharedMediaPublishResult.Failed>());
                Assert.That(((SharedMediaPublishResult.Failed)result).Reason, Is.Not.Empty);
                Assert.That(Directory.Exists(footage), Is.False);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public Task PublishAsync_creates_the_hosted_repository_as_media() =>
        PublishAndReadKindAsync(holdsProject: false, expectedKind: "media");

    [AvaloniaTest]
    public Task PublishAsync_creates_a_folder_that_holds_a_project_as_a_project() =>
        PublishAndReadKindAsync(holdsProject: true, expectedKind: "project");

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
                new UpdateConfig()
            );
            AccountTestSupport.SetAuthenticatedUser(clients, "owner");
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            if (holdsProject)
            {
                string sub = Directory.CreateDirectory(Path.Combine(footage, "Sub")).FullName;
                await File.WriteAllTextAsync(
                    Path.Combine(sub, $"Project.{EditorConstants.ProjectFileExtension}"),
                    "{}"
                );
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
                CancellationToken.None
            );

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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public void GetDownloadDestinations_lists_registered_location_default_root_and_up_to_two_existing_parents()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-destinations-").FullName;
        try
        {
            string defaultRoot = Path.Combine(work, "media");
            Directory.CreateDirectory(defaultRoot);
            string registered = Directory.CreateDirectory(Path.Combine(work, "a", "footage")).FullName;
            string clips = Directory.CreateDirectory(Path.Combine(work, "b", "clips")).FullName;
            string music = Directory.CreateDirectory(Path.Combine(work, "c", "music")).FullName;
            string docs = Directory.CreateDirectory(Path.Combine(work, "d", "docs")).FullName;
            string missingParent = Path.Combine(work, "gone", "vanished");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = registered;
            config.SharedMediaFolders["clips"] = clips;
            config.SharedMediaFolders["music"] = music;
            config.SharedMediaFolders["docs"] = docs;
            config.SharedMediaFolders["vanished"] = missingParent;
            using var service = new SharedMediaFolderService(config, installation: null, defaultRoot);

            IReadOnlyList<string> destinations = service.GetDownloadDestinations("footage");

            Assert.That(
                destinations,
                Is.EqualTo(
                    new[]
                    {
                        Path.TrimEndingDirectorySeparator(registered),
                        Path.Combine(defaultRoot, "footage"),
                        Path.Combine(work, "b", "footage"),
                        Path.Combine(work, "c", "footage"),
                    }
                )
            );
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public void GetDownloadDestinations_lists_the_default_root_first_when_the_name_is_not_registered()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-destinations-default-").FullName;
        try
        {
            string defaultRoot = Path.Combine(work, "media");
            string clips = Directory.CreateDirectory(Path.Combine(work, "c", "clips")).FullName;
            var config = new EditorConfig();
            config.SharedMediaFolders["clips"] = clips;
            using var service = new SharedMediaFolderService(config, installation: null, defaultRoot);

            IReadOnlyList<string> destinations = service.GetDownloadDestinations("footage");

            Assert.That(
                destinations,
                Is.EqualTo(new[] { Path.Combine(defaultRoot, "footage"), Path.Combine(work, "c", "footage") })
            );
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public void GetDownloadDestinations_removes_duplicates_for_a_folder_in_the_default_root()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-destinations-duplicates-").FullName;
        try
        {
            string defaultRoot = Path.Combine(work, "media");
            string footage = Directory.CreateDirectory(Path.Combine(defaultRoot, "footage")).FullName;
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, installation: null, defaultRoot);

            IReadOnlyList<string> destinations = service.GetDownloadDestinations("footage");

            Assert.That(destinations, Is.EqualTo(new[] { Path.TrimEndingDirectorySeparator(footage) }));
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task ResolvePickedDestinationAsync_returns_the_picked_folder_for_the_same_repository()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-picked-same-").FullName;
        try
        {
            string localOrigin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath,
                Path.Combine(work, "local.git")
            );
            string local = Path.Combine(work, "local");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, local, localOrigin);
            string hostedId = Guid.NewGuid().ToString("D");
            string hostedOrigin = $"https://beutl.example/api/v3/git/{hostedId}.git";
            string hosted = Path.Combine(work, "hosted");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, hosted, hostedOrigin);
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(
                config,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );

            string localResult = await service.ResolvePickedDestinationAsync(
                "footage",
                localOrigin,
                local,
                CancellationToken.None
            );
            string hostedResult = await service.ResolvePickedDestinationAsync(
                "footage",
                $"https://other.example/api/v3/git/{hostedId}.git",
                hosted,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(localResult, Is.EqualTo(Path.TrimEndingDirectorySeparator(local)));
                Assert.That(hostedResult, Is.EqualTo(Path.TrimEndingDirectorySeparator(hosted)));
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task ResolvePickedDestinationAsync_keeps_an_empty_folder_named_after_the_folder()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-picked-named-").FullName;
        try
        {
            string picked = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(
                config,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );

            string result = await service.ResolvePickedDestinationAsync(
                "footage",
                Path.Combine(work, "missing.git"),
                picked,
                CancellationToken.None
            );

            Assert.That(result, Is.EqualTo(Path.TrimEndingDirectorySeparator(picked)));
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task ResolvePickedDestinationAsync_puts_the_folder_inside_another_folder()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-picked-inside-").FullName;
        try
        {
            string emptyOther = Directory.CreateDirectory(Path.Combine(work, "archive")).FullName;
            string unrelated = Directory.CreateDirectory(Path.Combine(work, "unrelated")).FullName;
            await File.WriteAllTextAsync(Path.Combine(unrelated, "clip.png"), "clip\n");
            string otherOrigin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath,
                Path.Combine(work, "other.git")
            );
            string otherRepository = Path.Combine(work, "other-repository");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, otherRepository, otherOrigin);
            await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                otherRepository,
                "clip.png",
                "clip\n",
                "initial"
            );
            string expectedOrigin = Path.Combine(work, "expected.git");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(
                config,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );

            string emptyResult = await service.ResolvePickedDestinationAsync(
                "footage",
                expectedOrigin,
                emptyOther,
                CancellationToken.None
            );
            string unrelatedResult = await service.ResolvePickedDestinationAsync(
                "footage",
                expectedOrigin,
                unrelated,
                CancellationToken.None
            );
            string differentRepositoryResult = await service.ResolvePickedDestinationAsync(
                "footage",
                expectedOrigin,
                otherRepository,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(
                    emptyResult,
                    Is.EqualTo(Path.Combine(Path.TrimEndingDirectorySeparator(emptyOther), "footage"))
                );
                Assert.That(
                    unrelatedResult,
                    Is.EqualTo(Path.Combine(Path.TrimEndingDirectorySeparator(unrelated), "footage"))
                );
                Assert.That(
                    differentRepositoryResult,
                    Is.EqualTo(Path.Combine(Path.TrimEndingDirectorySeparator(otherRepository), "footage"))
                );
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task CloneAsync_to_a_custom_destination_registers_it_raises_FolderArrived_and_clears_the_failure()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-destination-").FullName;
        try
        {
            string origin = await CreateOriginWithFileAsync(gitPath, work, "clip.png");
            string defaultRoot = Path.Combine(work, "media");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath), defaultRoot);
            var arrived = new List<SharedMediaFolderArrivedEventArgs>();
            var downloadEvents = new List<EventArgs>();
            service.FolderArrived += (_, e) => arrived.Add(e);
            service.DownloadsChanged += (_, e) => downloadEvents.Add(e);
            string destination = Path.Combine(work, "chosen", "footage");

            SharedMediaCloneResult result = await service.CloneAsync(
                "footage",
                origin,
                destination,
                api: null,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.EqualTo(new SharedMediaCloneResult.Cloned(destination)));
                Assert.That(File.ReadAllText(Path.Combine(destination, "clip.png")), Is.EqualTo("clip\n"));
                Assert.That(config.SharedMediaFolders["footage"], Is.EqualTo(destination));
                Assert.That(arrived, Has.Count.EqualTo(1));
                Assert.That(arrived[0].Name, Is.EqualTo("footage"));
                Assert.That(arrived[0].Location, Is.EqualTo(destination));
                Assert.That(downloadEvents, Has.Count.EqualTo(2));
                Assert.That(service.Downloads, Is.Empty);
                Assert.That(service.FindDownload("footage"), Is.Null);
                Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);
                Assert.That(service.Current.GetRemote("footage"), Is.EqualTo(origin));
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task CloneAsync_fails_when_the_destination_is_not_empty_and_leaves_it_unchanged()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-occupied-").FullName;
        try
        {
            string registered = Directory.CreateDirectory(Path.Combine(work, "old")).FullName;
            string destination = Directory.CreateDirectory(Path.Combine(work, "occupied", "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(destination, "keep.txt"), "user data");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = registered;
            using var service = new SharedMediaFolderService(config, installation: null, Path.Combine(work, "media"));

            SharedMediaCloneResult directoryResult = await service.CloneAsync(
                "footage",
                Path.Combine(work, "missing.git"),
                destination,
                api: null,
                CancellationToken.None
            );
            string failure = string.Format(Strings.SharedMediaFolder_DestinationNotEmpty, destination);
            string fileDestination = Path.Combine(work, "a-file");
            await File.WriteAllTextAsync(fileDestination, "user data");
            SharedMediaCloneResult fileResult = await service.CloneAsync(
                "footage",
                Path.Combine(work, "missing.git"),
                fileDestination,
                api: null,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(directoryResult, Is.EqualTo(new SharedMediaCloneResult.Failed(failure)));
                Assert.That(
                    fileResult,
                    Is.EqualTo(
                        new SharedMediaCloneResult.Failed(
                            string.Format(Strings.SharedMediaFolder_DestinationNotEmpty, fileDestination)
                        )
                    )
                );
                Assert.That(File.ReadAllText(Path.Combine(destination, "keep.txt")), Is.EqualTo("user data"));
                Assert.That(
                    Directory.GetFileSystemEntries(destination).Select(Path.GetFileName),
                    Is.EqualTo(new[] { "keep.txt" })
                );
                Assert.That(File.ReadAllText(fileDestination), Is.EqualTo("user data"));
                Assert.That(
                    config.SharedMediaFolders["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(registered))
                );
                Assert.That(
                    service.GetLastDownloadFailure("footage"),
                    Is.EqualTo(string.Format(Strings.SharedMediaFolder_DestinationNotEmpty, fileDestination))
                );
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task CloneAsync_finds_and_registers_a_destination_that_already_holds_the_repository_without_cloning()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-existing-").FullName;
        try
        {
            string origin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath,
                Path.Combine(work, "origin.git")
            );
            string destination = Path.Combine(work, "already", "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, destination, origin);
            await SharedMediaRepositoryServiceTests.CommitAsync(gitPath, destination, "clip.png", "clip\n", "initial");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(
                config,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );
            var runner = new GatedCloneRunner(
                new GitCliRunner(gitPath),
                new TaskCompletionSource(),
                new TaskCompletionSource()
            );
            service.CloneRunnerForTesting = _ => runner;
            var arrived = new List<SharedMediaFolderArrivedEventArgs>();
            service.FolderArrived += (_, e) => arrived.Add(e);

            SharedMediaCloneResult result = await service.CloneAsync(
                "footage",
                origin,
                destination,
                api: null,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.EqualTo(new SharedMediaCloneResult.FoundExisting(destination)));
                Assert.That(runner.CloneCalls, Is.Zero);
                Assert.That(config.SharedMediaFolders["footage"], Is.EqualTo(destination));
                Assert.That(arrived, Has.Count.EqualTo(1));
                Assert.That(arrived[0].Location, Is.EqualTo(destination));
                Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task CloneAsync_returns_the_running_download_for_a_second_request_and_uses_its_destination()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-second-").FullName;
        try
        {
            string origin = await CreateOriginWithFileAsync(gitPath, work, "clip.png");
            string defaultRoot = Path.Combine(work, "media");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath), defaultRoot);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new GatedCloneRunner(new GitCliRunner(gitPath), started, release);
            service.CloneRunnerForTesting = _ => runner;
            string firstDestination = Path.Combine(work, "first", "footage");
            string secondDestination = Path.Combine(work, "second", "footage");

            Task<SharedMediaCloneResult> first = service.CloneAsync(
                "footage",
                origin,
                firstDestination,
                api: null,
                CancellationToken.None
            );
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(service.FindDownload("footage"), Is.Not.Null);
            Assert.That(service.Downloads.Select(download => download.Name), Is.EqualTo(new[] { "footage" }));
            Task<SharedMediaCloneResult> second = service.CloneAsync(
                "footage",
                origin,
                secondDestination,
                api: null,
                CancellationToken.None
            );
            Assert.Multiple(() =>
            {
                Assert.That(second.IsCompleted, Is.False);
                Assert.That(runner.CloneCalls, Is.EqualTo(1));
                Assert.That(service.Downloads, Has.Count.EqualTo(1));
            });

            release.SetResult();
            SharedMediaCloneResult[] results = await Task.WhenAll(first, second);

            Assert.Multiple(() =>
            {
                Assert.That(results[0], Is.SameAs(results[1]));
                Assert.That(results[0], Is.EqualTo(new SharedMediaCloneResult.Cloned(firstDestination)));
                Assert.That(runner.CloneCalls, Is.EqualTo(1));
                Assert.That(config.SharedMediaFolders["footage"], Is.EqualTo(firstDestination));
                Assert.That(Directory.Exists(secondDestination), Is.False);
                Assert.That(File.Exists(Path.Combine(firstDestination, "clip.png")), Is.True);
                Assert.That(service.Downloads, Is.Empty);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Canceling_a_download_returns_Canceled_and_leaves_nothing_behind()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-cancel-").FullName;
        try
        {
            string origin = await CreateOriginWithFileAsync(gitPath, work, "clip.png");
            string registered = Directory.CreateDirectory(Path.Combine(work, "old")).FullName;
            string parent = Directory.CreateDirectory(Path.Combine(work, "output")).FullName;
            string destination = Directory.CreateDirectory(Path.Combine(parent, "footage")).FullName;
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = registered;
            using var service = new SharedMediaFolderService(
                config,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new GatedCloneRunner(new GitCliRunner(gitPath), started, release);
            service.CloneRunnerForTesting = _ => runner;
            var changed = 0;
            var arrived = 0;
            service.FolderArrived += (_, _) => arrived++;

            Task<SharedMediaCloneResult> downloadTask = service.CloneAsync(
                "footage",
                origin,
                destination,
                api: null,
                CancellationToken.None
            );
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            SharedMediaDownload download = service.FindDownload("footage")!;
            download.Changed += (_, _) => Interlocked.Increment(ref changed);
            download.Cancel();
            SharedMediaCloneResult result = await downloadTask;

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.EqualTo(new SharedMediaCloneResult.Canceled()));
                Assert.That(download.IsCanceling, Is.True);
                Assert.That(Volatile.Read(ref changed), Is.GreaterThan(0));
                Assert.That(Directory.Exists(destination), Is.True);
                Assert.That(Directory.GetFileSystemEntries(destination), Is.Empty);
                Assert.That(Directory.EnumerateDirectories(parent, ".beutl-clone-*").Any(), Is.False);
                Assert.That(
                    config.SharedMediaFolders["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(registered))
                );
                Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);
                Assert.That(service.FindDownload("footage"), Is.Null);
                Assert.That(arrived, Is.Zero);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Canceling_the_callers_token_does_not_stop_the_download()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-caller-cancel-").FullName;
        try
        {
            string origin = await CreateOriginWithFileAsync(gitPath, work, "clip.png");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(
                config,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new GatedCloneRunner(new GitCliRunner(gitPath), started, release);
            service.CloneRunnerForTesting = _ => runner;
            string destination = Path.Combine(work, "chosen", "footage");
            var arrived = new TaskCompletionSource<SharedMediaFolderArrivedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            service.FolderArrived += (_, e) => arrived.TrySetResult(e);
            using var callerCancellation = new CancellationTokenSource();

            Task<SharedMediaCloneResult> caller = service.CloneAsync(
                "footage",
                origin,
                destination,
                api: null,
                callerCancellation.Token
            );
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            callerCancellation.Cancel();
            await Assert.ThatAsync(() => caller, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(service.FindDownload("footage"), Is.Not.Null);

            release.SetResult();
            SharedMediaFolderArrivedEventArgs e = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => service.FindDownload("footage") is null,
                TimeSpan.FromSeconds(30),
                "The download did not finish after the caller stopped waiting."
            );

            Assert.Multiple(() =>
            {
                Assert.That(e.Location, Is.EqualTo(destination));
                Assert.That(File.ReadAllText(Path.Combine(destination, "clip.png")), Is.EqualTo("clip\n"));
                Assert.That(config.SharedMediaFolders["footage"], Is.EqualTo(destination));
                Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task A_failed_download_sets_the_last_failure_and_the_next_start_clears_it()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-failure-").FullName;
        try
        {
            string origin = await CreateOriginWithFileAsync(gitPath, work, "clip.png");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(
                config,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );
            string failedDestination = Path.Combine(work, "failed", "footage");

            SharedMediaCloneResult failed = await service.CloneAsync(
                "footage",
                Path.Combine(work, "missing.git"),
                failedDestination,
                api: null,
                CancellationToken.None
            );

            Assert.That(failed, Is.TypeOf<SharedMediaCloneResult.Failed>());
            string reason = ((SharedMediaCloneResult.Failed)failed).Reason;
            Assert.Multiple(() =>
            {
                Assert.That(reason, Is.Not.Empty);
                Assert.That(service.GetLastDownloadFailure("footage"), Is.EqualTo(reason));
                Assert.That(config.SharedMediaFolders.ContainsKey("footage"), Is.False);
            });

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new GatedCloneRunner(new GitCliRunner(gitPath), started, release);
            service.CloneRunnerForTesting = _ => runner;
            string destination = Path.Combine(work, "chosen", "footage");
            Task<SharedMediaCloneResult> next = service.CloneAsync(
                "footage",
                origin,
                destination,
                api: null,
                CancellationToken.None
            );
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);

            release.SetResult();
            SharedMediaCloneResult result = await next;
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.EqualTo(new SharedMediaCloneResult.Cloned(destination)));
                Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    private static async Task<string> CreateOriginWithFileAsync(string gitPath, string work, string fileName)
    {
        string origin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
            gitPath,
            Path.Combine(work, "origin.git")
        );
        string seed = Path.Combine(work, "seed");
        await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, seed, origin);
        await SharedMediaRepositoryServiceTests.CommitAndPushAsync(gitPath, seed, fileName, "clip\n", "initial");
        return origin;
    }

    private static GitInstallationLocator CreateLocator(string gitPath) =>
        new(new VersionControlConfig { GitExecutablePath = { Value = gitPath } });

    private sealed class GatedCloneRunner(
        IGitCliRunner inner,
        TaskCompletionSource started,
        TaskCompletionSource release
    ) : IGitCliRunner
    {
        public int CloneCalls;

        public async Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            if (arguments.Count > 0 && string.Equals(arguments[0], "clone", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref CloneCalls);
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await inner
                .RunAsync(repository, arguments, options, cancellationToken, stderrProgress)
                .ConfigureAwait(false);
        }

        public RepositoryLockInfo? GetRecoverableRepositoryLock(RepositoryInfo repository) =>
            inner.GetRecoverableRepositoryLock(repository);
    }

    private sealed class RecordingPostHandler : HttpMessageHandler
    {
        public List<string> PostBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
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

internal sealed class RetryHostedApiHandler(string repositoryId, string repositoryUrl) : HttpMessageHandler
{
    private static readonly DateTimeOffset s_now = DateTimeOffset.Parse("2026-12-22T00:00:00Z");

    public int RepositoryRequests { get; private set; }

    public int TokenRequests { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        string path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == $"/api/v3/repos/{repositoryId}")
        {
            RepositoryRequests++;
            var repository = new GitRepositorySummary(repositoryId, "footage", repositoryUrl, s_now, s_now);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(repository) }
            );
        }

        if (request.Method == HttpMethod.Post && path == $"/api/v3/repos/{repositoryId}/tokens")
        {
            TokenRequests++;
            var token = new CreatedGitAccessToken { Id = Guid.NewGuid().ToString("D"), Token = "test-write-token" };
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(token) }
            );
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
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

    public static FakeBeutlApi CreateSignedOut(HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new UnusedHttpHandler());
        var application = new BeutlApiApplication(
            http,
            new ExtensionProvider(new ExtensionConfig()),
            new ViewConfig(),
            new UpdateConfig(),
            static () => new HttpClient(),
            persistAuthenticatedUser: _ => { }
        );
        return new FakeBeutlApi(http, application);
    }

    public static async Task<FakeBeutlApi> CreateSignedInAsync(HttpMessageHandler? handler = null)
    {
        FakeBeutlApi api = CreateSignedOut(handler);
        await api.Application.RunInteractiveAuthenticationAsync(
            _ => Task.FromResult(CreateUser(api.Application)),
            CancellationToken.None
        );
        return api;
    }

    public async ValueTask DisposeAsync()
    {
        await Application.DisposeAsync();
        _http.Dispose();
    }

    private static AuthenticatedUser CreateUser(BeutlApiApplication api) =>
        new(
            new Profile(
                new ProfileResponse
                {
                    Id = "example-owner",
                    Name = "sample",
                    DisplayName = "Sample",
                    Bio = null,
                    IconId = null,
                    IconUrl = null,
                },
                api
            ),
            new AuthResponse
            {
                Token = "example",
                RefreshToken = "example-refresh",
                Expiration = DateTime.UtcNow.AddHours(1),
            },
            api,
            DateTime.UtcNow
        );

    private sealed class UnusedHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("The fake API makes no HTTP requests.");
    }
}
