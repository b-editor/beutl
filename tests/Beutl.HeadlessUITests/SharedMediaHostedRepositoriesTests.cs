using System.Net;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaHostedRepositoriesTests
{
    [Test]
    public async Task FindLocalAsync_matches_only_a_listed_project_free_shared_media_repository_on_its_advertised_origin()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-media-local-").FullName;
        try
        {
            Guid id = Guid.NewGuid();
            string remote = $"{BeutlApiApplication.BaseUrl}/api/v3/git/{id:D}.git";
            string folder = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, folder, "init");
            await GitTestSupport.RunGitAsync(gitPath, folder, "remote", "add", "origin", remote);
            GitRepositorySummary repository = Summary(id, null, remote);

            HashSet<Guid> found = await SharedMediaHostedRepositories.FindLocalAsync(
                Folders(folder, remote),
                [repository],
                CancellationToken.None
            );
            Assert.That(found, Is.EquivalentTo(new[] { id }));

            string sub = Directory.CreateDirectory(Path.Combine(folder, "Sub")).FullName;
            string projectFile = Path.Combine(sub, "Project.bep");
            await File.WriteAllTextAsync(projectFile, "{}");
            found = await SharedMediaHostedRepositories.FindLocalAsync(
                Folders(folder, remote),
                [repository],
                CancellationToken.None
            );
            Assert.That(found, Is.Empty, "A folder that holds a project stays listed.");
            File.Delete(projectFile);

            string otherHost = $"https://example.invalid/api/v3/git/{id:D}.git";
            await GitTestSupport.RunGitAsync(gitPath, folder, "remote", "set-url", "origin", otherHost);
            found = await SharedMediaHostedRepositories.FindLocalAsync(
                Folders(folder, otherHost),
                [repository],
                CancellationToken.None
            );
            Assert.That(found, Is.Empty, "An origin on another host is not the repository the server advertises.");
            await GitTestSupport.RunGitAsync(gitPath, folder, "remote", "set-url", "origin", remote);

            Guid otherId = Guid.NewGuid();
            found = await SharedMediaHostedRepositories.FindLocalAsync(
                Folders(folder, remote),
                [Summary(otherId, null)],
                CancellationToken.None
            );
            Assert.That(found, Is.Empty, "An id that is not listed is not matched.");

            found = await SharedMediaHostedRepositories.FindLocalAsync(
                Folders(folder, remote),
                [Summary(id, GitRepositoryKinds.Media, remote)],
                CancellationToken.None
            );
            Assert.That(found, Is.Empty, "A repository already marked as media is hidden by its kind.");
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task The_phone_list_leaves_out_media_repositories()
    {
        await TestReset.ResetShellAsync();
        string[] savedRecentProjects = [.. TestShell.Configuration.ViewConfig.RecentProjects];
        TestShell.Configuration.ViewConfig.RecentProjects.Clear();
        string directory = Directory.CreateTempSubdirectory("beutl-remote-media-kind-").FullName;
        Guid mediaId = Guid.NewGuid();
        Guid projectId = Guid.NewGuid();
        string json = $$"""
            {
              "repositories": [
                {
                  "id": "{{mediaId:D}}",
                  "name": "Footage",
                  "url": "{{BeutlApiApplication.BaseUrl}}/api/v3/git/{{mediaId:D}}.git",
                  "createdAt": "2026-11-24T07:00:00Z",
                  "updatedAt": "2026-11-24T07:00:00Z",
                  "kind": "media"
                },
                {
                  "id": "{{projectId:D}}",
                  "name": "Project",
                  "url": "{{BeutlApiApplication.BaseUrl}}/api/v3/git/{{projectId:D}}.git",
                  "createdAt": "2026-11-24T07:00:00Z",
                  "updatedAt": "2026-11-24T07:00:00Z",
                  "kind": "project"
                }
              ]
            }
            """;
        using var http = new HttpClient(new StaticJsonHandler(json));
        var runtime = new AgentRuntimeManager(
            new AgentTabTestBridge(),
            new AgentThreadStore(Path.Combine(directory, "agents")),
            new AgentBinaryLocator(probeVersions: false)
        );
        try
        {
            await using var api = new BeutlApiApplication(
                http,
                new ExtensionProvider(new ExtensionConfig()),
                new ViewConfig(),
                new UpdateConfig()
            );
            AccountTestSupport.SetAuthenticatedUser(api, "owner");
            using var sources = new AppRemoteProjectSources(
                BeutlApplication.Current,
                TestShell.Configuration.ViewConfig,
                runtime,
                TestShell.Project.Sessions.Ledger,
                TestShell.CreateRenderServices(),
                TestShell.Configuration.EditorConfig,
                api,
                TestShell.Configuration
            );

            var listed = await sources.ListHostedRepositoriesAsync(CancellationToken.None);

            Assert.That(listed.Select(repository => repository.Id), Is.EqualTo(new[] { projectId.ToString("D") }));
        }
        finally
        {
            await runtime.DisposeAsync();
            TestShell.Configuration.ViewConfig.RecentProjects.Replace(savedRecentProjects);
            await TestReset.ResetShellAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    // The phone shows the message, so it says what to change, without a path of the desktop.
    [AvaloniaTest]
    public async Task A_clone_for_a_phone_says_that_the_default_project_location_is_not_available()
    {
        await TestReset.ResetShellAsync();
        string[] savedRecentProjects = [.. TestShell.Configuration.ViewConfig.RecentProjects];
        TestShell.Configuration.ViewConfig.RecentProjects.Clear();
        IProperty<string?> setting = TestShell.Configuration.EditorConfig.DefaultProjectDirectory;
        string directory = Directory.CreateTempSubdirectory("beutl-remote-clone-location-").FullName;
        // No system makes a folder under a file.
        string file = Path.Combine(directory, "file");
        await File.WriteAllTextAsync(file, "");
        Guid id = Guid.NewGuid();
        string json = $$"""
            {
              "repositories": [
                {
                  "id": "{{id:D}}",
                  "name": "Project",
                  "url": "{{BeutlApiApplication.BaseUrl}}/api/v3/git/{{id:D}}.git",
                  "createdAt": "2026-11-24T07:00:00Z",
                  "updatedAt": "2026-11-24T07:00:00Z",
                  "kind": "project"
                }
              ]
            }
            """;
        using var http = new HttpClient(new StaticJsonHandler(json));
        var runtime = new AgentRuntimeManager(
            new AgentTabTestBridge(),
            new AgentThreadStore(Path.Combine(directory, "agents")),
            new AgentBinaryLocator(probeVersions: false)
        );
        try
        {
            setting.Value = Path.Combine(file, "projects");
            await using var api = new BeutlApiApplication(
                http,
                new ExtensionProvider(new ExtensionConfig()),
                new ViewConfig(),
                new UpdateConfig()
            );
            AccountTestSupport.SetAuthenticatedUser(api, "owner");
            using var sources = new AppRemoteProjectSources(
                BeutlApplication.Current,
                TestShell.Configuration.ViewConfig,
                runtime,
                TestShell.Project.Sessions.Ledger,
                TestShell.CreateRenderServices(),
                TestShell.Configuration.EditorConfig,
                api,
                TestShell.Configuration
            );

            var error = await Assert.ThrowsAsync<RemoteRpcException>(() =>
                sources.CloneHostedRepositoryAsync(id.ToString("D"), CancellationToken.None)
            );

            Assert.That(
                error!.Message,
                Is.EqualTo(
                    "The default project location is not available. Change it in Beutl's settings on the desktop."
                )
            );
        }
        finally
        {
            setting.Value = null;
            await runtime.DisposeAsync();
            TestShell.Configuration.ViewConfig.RecentProjects.Replace(savedRecentProjects);
            await TestReset.ResetShellAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static GitRepositorySummary Summary(Guid id, string? kind, string? url = null) =>
        new(
            id.ToString("D"),
            "Footage",
            url ?? $"{BeutlApiApplication.BaseUrl}/api/v3/git/{id:D}.git",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow
        )
        {
            Kind = kind,
        };

    private static SharedMediaFolders Folders(string folder, string remote) =>
        new SharedMediaFolders(
            new Dictionary<string, string> { ["footage"] = folder },
            Path.Combine(Path.GetTempPath(), "beutl-shared-media-default")
        ).WithRemotes(new Dictionary<string, string> { ["footage"] = remote });

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(AccountTestSupport.JsonResponse(HttpStatusCode.OK, json));
    }
}
