using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Testing.Headless;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// The project list a phone opens on (#5525).
[TestFixture]
[NonParallelizable] // the end-to-end test uses the shared test app configuration
public sealed class RemoteProjectCatalogTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private string _directory = null!;

    [SetUp]
    public void SetUp() =>
        _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-projects", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task Projects_are_listed_from_their_files_without_loading_them()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string opening = WriteProject("Opening", id, selected: "Opening/Ending.scene");
        string plain = WriteProject("Plain", Guid.NewGuid());
        string missing = Path.Combine(_directory, "Gone", "Gone.bep");
        WriteThumbnail(sources.GetThumbnailPath(opening), 480, 270);
        sources.Recent.AddRange([opening, plain, missing, opening]);
        sources.Open.Add(plain);
        sources.Threads[opening] =
        [
            Thread(unread: true),
            Thread(unread: false),
            Thread(unread: true) with
            {
                IsArchived = true,
            },
        ];
        sources.Active.Add(new AgentThreadActivity(opening, Guid.NewGuid(), Guid.NewGuid(), IsWaitingForUser: false));
        sources.Active.Add(new AgentThreadActivity(opening, Guid.NewGuid(), Guid.NewGuid(), IsWaitingForUser: true));
        using var catalog = new RemoteProjectCatalog(sources);

        var list = (await catalog.ListAsync(CancellationToken.None)).Projects;

        Assert.That(
            list.Select(project => project.Name),
            Is.EqualTo(new[] { "Opening", "Plain", "Gone" }),
            "duplicates are listed once"
        );
        RemoteProject first = list[0];
        Assert.Multiple(() =>
        {
            Assert.That(first.Id, Is.EqualTo(id.ToString("D")));
            Assert.That(first.Path, Is.EqualTo(opening));
            Assert.That(first.IsMissing, Is.False);
            Assert.That(
                first.Scene,
                Is.EqualTo(new RemoteSceneSummary(3840, 2160, "24000/1001", 12)),
                "the selected scene"
            );
            Assert.That(first.ThreadCount, Is.EqualTo(2), "archived threads are left out");
            Assert.That(first.UnreadThreadCount, Is.EqualTo(1));
            Assert.That(first.AgentState, Is.EqualTo(RemoteAgentState.NeedsApproval));
            Assert.That(first.IsOpen, Is.False);
            Assert.That(first.ThumbnailVersion, Is.Not.Null);
            Assert.That(
                first.LastEditedAt,
                Is.EqualTo(
                    new DateTimeOffset(File.GetLastWriteTimeUtc(sources.GetThumbnailPath(opening)), TimeSpan.Zero)
                )
            );
        });
        Assert.Multiple(() =>
        {
            Assert.That(
                list[1].Scene,
                Is.EqualTo(new RemoteSceneSummary(1920, 1080, "30/1", 5)),
                "the first scene when none is saved"
            );
            Assert.That(list[1].IsOpen, Is.True);
            Assert.That(list[1].AgentState, Is.EqualTo(RemoteAgentState.Idle));
            Assert.That(list[1].ThumbnailVersion, Is.Null);
            Assert.That(list[2].IsMissing, Is.True);
            Assert.That(list[2].Scene, Is.Null);
            Assert.That(list[2].LastEditedAt, Is.Null);
            Assert.That(list[2].Id, Is.Not.Empty);
        });
    }

    [Test]
    public async Task A_thumbnail_is_resized_under_the_message_cap_and_not_sent_again()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string project = WriteProject("Opening", id);
        WriteThumbnail(sources.GetThumbnailPath(project), 1024, 576);
        sources.Recent.Add(project);
        using var catalog = new RemoteProjectCatalog(sources);
        string version = (await catalog.ListAsync(CancellationToken.None)).Projects[0].ThumbnailVersion!;

        RemoteThumbnail thumbnail = await catalog.GetThumbnailAsync(
            new RemoteThumbnailParams(id.ToString("D"), 160),
            CancellationToken.None
        );
        byte[] jpeg = Convert.FromBase64String(thumbnail.Jpeg!);
        using SKBitmap decoded = SKBitmap.Decode(jpeg);
        Assert.Multiple(() =>
        {
            Assert.That(thumbnail.Version, Is.EqualTo(version));
            Assert.That((thumbnail.Width, thumbnail.Height), Is.EqualTo((160, 90)));
            Assert.That((decoded.Width, decoded.Height), Is.EqualTo((160, 90)));
            Assert.That(jpeg[..2], Is.EqualTo(new byte[] { 0xFF, 0xD8 }), "a JPEG");
        });

        RemoteThumbnail full = await catalog.GetThumbnailAsync(
            new RemoteThumbnailParams(id.ToString("D"), 4096),
            CancellationToken.None
        );
        Assert.That((full.Width, full.Height), Is.EqualTo((1024, 576)), "never larger than the file");
        Assert.That(full.Jpeg!.Length, Is.LessThanOrEqualTo(RemoteProjectCatalog.MaxThumbnailBase64Bytes));

        RemoteThumbnail cached = await catalog.GetThumbnailAsync(
            new RemoteThumbnailParams(id.ToString("D"), 160, version),
            CancellationToken.None
        );
        Assert.That(cached, Is.EqualTo(new RemoteThumbnail(version, 0, 0)), "the phone has this version");

        var unknown = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            catalog.GetThumbnailAsync(
                new RemoteThumbnailParams(Guid.NewGuid().ToString("D"), 160),
                CancellationToken.None
            )
        );
        Assert.That(unknown!.Code, Is.EqualTo(RemoteErrorCodes.ProjectNotFound));
    }

    [Test]
    public async Task A_file_lookup_reads_only_the_projects_own_IDs()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string project = WriteProject("Opening", id);
        sources.Recent.Add(project);
        using var catalog = new RemoteProjectCatalog(sources);

        string file = await catalog.GetFileAsync(id.ToString("D"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(file, Is.EqualTo(project));
            Assert.That(sources.StateReads, Is.Zero, "no open projects or agent activity");
            Assert.That(sources.ThreadListReads, Is.Zero, "no thread index");
            Assert.That(sources.ThumbnailReads, Is.Zero, "no thumbnail stat");
        });

        var unknown = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            catalog.GetFileAsync(Guid.NewGuid().ToString("D"), CancellationToken.None)
        );
        Assert.That(unknown!.Code, Is.EqualTo(RemoteErrorCodes.ProjectNotFound));
    }

    [Test]
    public async Task A_lookup_does_not_depend_on_the_projects_scenes()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string project = WriteProject("Opening", id);
        sources.Recent.Add(project);
        string scenes = Path.Combine(_directory, "Opening", "Opening");
        File.Delete(Path.Combine(scenes, "Main.scene"));
        File.Delete(Path.Combine(scenes, "Ending.scene"));
        using var catalog = new RemoteProjectCatalog(sources);

        Assert.That(
            await catalog.GetFileAsync(id.ToString("D"), CancellationToken.None),
            Is.EqualTo(project),
            "an ID lookup does not read a scene to answer"
        );
    }

    [Test]
    public async Task A_cancelled_lookup_stops_before_the_recent_list_is_read()
    {
        var sources = new FakeSources();
        string project = WriteProject("Opening", Guid.NewGuid());
        sources.Recent.Add(project);
        using var catalog = new RemoteProjectCatalog(sources);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() =>
            catalog.GetFileAsync(Guid.NewGuid().ToString("D"), cts.Token)
        );
        Assert.That(sources.RecentReads, Is.Zero, "no UI-thread read is queued for a cancelled lookup");
    }

    [Test]
    public async Task Changes_after_a_list_are_sent_once_per_burst()
    {
        var sources = new FakeSources();
        string opening = WriteProject("Opening", Guid.NewGuid());
        string plain = WriteProject("Plain", Guid.NewGuid());
        sources.Recent.AddRange([opening, plain]);
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        var changes = new ConcurrentQueue<RemoteProjectsChanged>();
        catalog.Changed += changes.Enqueue;

        sources.Raise(null);
        await Task.Delay(100);
        Assert.That(changes, Is.Empty, "nothing is sent before a phone has the list");

        var list = (await catalog.ListAsync(CancellationToken.None)).Projects;
        sources.Active.Add(new AgentThreadActivity(opening, Guid.NewGuid(), Guid.NewGuid(), IsWaitingForUser: false));
        sources.Raise(opening);
        sources.Raise(opening);
        sources.Raise(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        await Task.Delay(100);
        Assert.That(changes, Has.Count.EqualTo(1), "a burst sends one message");
        changes.TryDequeue(out var started);
        Assert.Multiple(() =>
        {
            Assert.That(
                started!.Changed.Select(project => (project.Name, project.AgentState)),
                Is.EqualTo(new[] { ("Opening", RemoteAgentState.Working) })
            );
            Assert.That(started.Removed, Is.Empty);
            Assert.That(started.Order, Is.EqualTo(list.Select(project => project.Id)));
        });

        sources.Threads[plain] = [Thread(unread: true)];
        sources.Raise(plain);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var thread);
        Assert.That(
            thread!.Changed.Select(project => (project.Name, project.ThreadCount, project.UnreadThreadCount)),
            Is.EqualTo(new[] { ("Plain", 1, 1) }),
            "a new thread renews only that project's counts"
        );

        sources.Recent.Reverse();
        sources.Raise(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var reordered);
        Assert.That(reordered!.Changed, Is.Empty);
        Assert.That(reordered.Order, Is.EqualTo(list.Select(project => project.Id).Reverse()));

        sources.Recent.Remove(opening);
        sources.Open.Add(plain);
        sources.Raise(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var removed);
        Assert.Multiple(() =>
        {
            Assert.That(removed!.Removed, Is.EqualTo(new[] { list[0].Id }));
            Assert.That(
                removed.Changed.Select(project => (project.Name, project.IsOpen)),
                Is.EqualTo(new[] { ("Plain", true) })
            );
        });
    }

    [Test]
    public async Task Copies_file_references_and_older_projects_are_listed_as_the_editor_reads_them()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string original = WriteProject("Original", id);
        string copy = WriteProject("Copy", id);
        // A scene referenced by a file URI, in a project that keeps its rate as an older version did.
        string legacy = Path.Combine(_directory, "Legacy", "Legacy.bep");
        string scene = Path.Combine(_directory, "Legacy", "Scenes", "Main.scene");
        Directory.CreateDirectory(Path.GetDirectoryName(scene)!);
        File.WriteAllText(
            scene,
            new JsonObject
            {
                ["Width"] = 1280,
                ["Height"] = 720,
                ["Duration"] = "00:00:02",
            }.ToJsonString()
        );
        File.WriteAllText(
            legacy,
            new JsonObject
            {
                ["Id"] = Guid.NewGuid().ToString(),
                ["items"] = new JsonArray(new Uri(scene).AbsoluteUri),
                ["variables"] = new JsonObject { ["framerate"] = "24" },
            }.ToJsonString()
        );
        WriteThumbnail(sources.GetThumbnailPath(copy), 320, 180);
        sources.Recent.AddRange([original, copy, legacy]);
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        var changes = new ConcurrentQueue<RemoteProjectsChanged>();
        catalog.Changed += changes.Enqueue;

        var list = (await catalog.ListAsync(CancellationToken.None)).Projects;
        Assert.Multiple(() =>
        {
            Assert.That(
                list.Select(project => project.Id).Distinct().Count(),
                Is.EqualTo(3),
                "a copy gets an ID of its own"
            );
            Assert.That(list[0].Id, Is.EqualTo(id.ToString("D")));
            Assert.That(list[2].Scene, Is.EqualTo(new RemoteSceneSummary(1280, 720, "24/1", 2)));
        });
        RemoteThumbnail thumbnail = await catalog.GetThumbnailAsync(
            new RemoteThumbnailParams(list[1].Id, 160),
            CancellationToken.None
        );
        Assert.That(thumbnail.Width, Is.EqualTo(160), "the copy's own thumbnail");

        // A second phone listing while a change waits does not hide it from the first.
        sources.Open.Add(copy);
        sources.Raise(null);
        await catalog.ListAsync(CancellationToken.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        Assert.That(
            changes.Single().Changed.Select(project => (project.Name, project.IsOpen)),
            Is.EqualTo(new[] { ("Copy", true) })
        );
    }

    [Test]
    public async Task A_change_while_the_first_list_is_read_is_sent_once_it_is_listed()
    {
        var sources = new FakeSources();
        string plain = WriteProject("Plain", Guid.NewGuid());
        sources.Recent.Add(plain);
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        var changes = new ConcurrentQueue<RemoteProjectsChanged>();
        catalog.Changed += changes.Enqueue;
        // A thread starts while the first list reads the thread index.
        sources.OnListThreads = (file, read) =>
        {
            sources.OnListThreads = null;
            sources.Threads[file] = [Thread(unread: true)];
            sources.Raise(file);
            return read;
        };

        var list = (await catalog.ListAsync(CancellationToken.None)).Projects;
        Assert.That(list[0].ThreadCount, Is.Zero, "read before the thread started");
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !changes.IsEmpty,
            message: "The change made while the first list was read was not sent.",
            pump: false
        );
        Assert.That(
            changes.Single().Changed.Select(project => (project.ThreadCount, project.UnreadThreadCount)),
            Is.EqualTo(new[] { (1, 1) }),
            "the count read across the change is not kept"
        );
    }

    [Test]
    public async Task Copies_keep_their_IDs_when_reordered_and_share_their_threads()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string original = WriteProject("Original", id);
        string copy = WriteProject("Copy", id);
        sources.Recent.AddRange([original, copy]);
        AgentThreadMetadata[] shared = [Thread(unread: false)];
        sources.Threads[original] = shared;
        sources.Threads[copy] = shared;
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        var changes = new ConcurrentQueue<RemoteProjectsChanged>();
        catalog.Changed += changes.Enqueue;
        var ids = (await catalog.ListAsync(CancellationToken.None)).Projects.ToDictionary(
            project => project.Path,
            project => project.Id
        );

        // Opening the copy puts it first.
        sources.Recent.Reverse();
        sources.Raise(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var reordered);
        var again = (await catalog.ListAsync(CancellationToken.None)).Projects;
        Assert.Multiple(() =>
        {
            Assert.That(
                again.ToDictionary(project => project.Path, project => project.Id),
                Is.EqualTo(ids),
                "each keeps its ID"
            );
            Assert.That(reordered!.Changed, Is.Empty);
        });

        // Both copies read one thread store, so a thread made through either shows on both.
        AgentThreadMetadata[] more = [.. shared, Thread(unread: true)];
        sources.Threads[original] = more;
        sources.Threads[copy] = more;
        sources.Raise(original);
        await HeadlessTestHelpers.WaitUntilAsync(() => !changes.IsEmpty, pump: false);
        changes.TryDequeue(out var added);
        Assert.That(
            added!.Changed.Select(project => (project.Name, project.ThreadCount)),
            Is.EquivalentTo(new[] { ("Original", 2), ("Copy", 2) })
        );
    }

    [Test]
    public async Task A_moved_project_keeps_its_ID_at_its_new_path()
    {
        var sources = new FakeSources();
        Guid id = Guid.NewGuid();
        string original = WriteProject("Original", id);
        sources.Recent.Add(original);
        using var catalog = new RemoteProjectCatalog(sources, TimeSpan.FromMilliseconds(20));
        string listedId = (await catalog.ListAsync(CancellationToken.None)).Projects.Single().Id;

        // The project is moved and opened from its new place; the old path stays in the recent list as missing.
        string moved = WriteProject("Moved", id);
        File.Delete(original);
        sources.Recent.Insert(0, moved);
        var projects = (await catalog.ListAsync(CancellationToken.None)).Projects;
        Assert.Multiple(() =>
        {
            Assert.That(projects.Single(project => project.Path == moved).Id, Is.EqualTo(listedId));
            Assert.That(projects.Single(project => project.Path == original).IsMissing, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_phone_gets_the_list_only_with_the_projects_capability()
    {
        var sources = new FakeSources();
        string project = WriteProject("Opening", Guid.NewGuid());
        sources.Recent.Add(project);
        await using var api = RemoteTestPhone.CreateApi();
        await using var service = new RemoteControlService(
            api,
            new NotificationService(),
            Path.Combine(_directory, "remote"),
            sources
        );
        using var phone = RemoteIdentity.Create();
        await RemoteTestPhone.StartAsync(service, phone);
        var notifications = Channel.CreateUnbounded<(string Method, JsonElement? Parameters)>();

        await using (
            var client = RemoteTestPhone.CreateClient(service, phone, ["projects"], (_, method, parameters) =>
                notifications.Writer.TryWrite((method, parameters))
            )
        )
        {
            var connection = await RemoteTestPhone.ConnectAsync(service, client);
            JsonElement result = await connection
                .Session.RequestAsync(RemoteProjectMethods.List, null)
                .WaitAsync(s_timeout);
            var list = result.Deserialize<RemoteProjectList>(RemoteJson.Options)!;
            Assert.That(list.Projects.Select(p => p.Name), Is.EqualTo(new[] { "Opening" }));

            sources.Active.Add(
                new AgentThreadActivity(project, Guid.NewGuid(), Guid.NewGuid(), IsWaitingForUser: true)
            );
            sources.Raise(project);
            var (method, parameters) = await notifications.Reader.ReadAsync().AsTask().WaitAsync(s_timeout);
            Assert.That(method, Is.EqualTo(RemoteProjectMethods.Changed));
            var change = parameters!.Value.Deserialize<RemoteProjectsChanged>(RemoteJson.Options)!;
            Assert.That(change.Changed.Single().AgentState, Is.EqualTo(RemoteAgentState.NeedsApproval));
            Assert.That(
                parameters.Value.GetProperty("changed")[0].GetProperty("agentState").GetString(),
                Is.EqualTo("needsApproval")
            );
        }

        await using (var client = RemoteTestPhone.CreateClient(service, phone, [], null))
        {
            var without = await RemoteTestPhone.ConnectAsync(service, client);
            var refused = await Assert.ThrowsAsync<RemoteRpcException>(() =>
                without.Session.RequestAsync(RemoteProjectMethods.List, null)
            );
            Assert.That(refused!.Code, Is.EqualTo(RemoteErrorCodes.CapabilityNotNegotiated));
        }
    }

    private static AgentThreadMetadata Thread(bool unread)
    {
        var now = DateTimeOffset.UtcNow;
        return new AgentThreadMetadata(
            Guid.NewGuid(),
            "codex",
            "Thread",
            now,
            now,
            AgentPermissionMode.Supervised,
            null
        )
        {
            LastActivityAt = now,
            LastReadAt = unread ? null : now,
        };
    }

    [Test]
    public async Task Phones_list_project_templates_and_create_a_project_from_one()
    {
        var sources = new FakeSources();
        sources.Templates.Add(new RemoteProjectTemplate("builtin:square", "Square", 1080, 1080, "30/1", false, "1:1"));
        string? requestedTemplate = null;
        string? requestedName = null;
        sources.CreateProject = (templateId, name) =>
        {
            requestedTemplate = templateId;
            requestedName = name;
            string file = WriteProject(name ?? "Project1", Guid.NewGuid());
            sources.Recent.Insert(0, file);
            sources.Raise(file);
            return file;
        };
        await using var api = RemoteTestPhone.CreateApi();
        await using var service = new RemoteControlService(
            api,
            new NotificationService(),
            Path.Combine(_directory, "remote"),
            sources
        );
        using var phone = RemoteIdentity.Create();
        await RemoteTestPhone.StartAsync(service, phone);

        await using (
            var client = RemoteTestPhone.CreateClient(
                service,
                phone,
                [RemoteProjectMethods.Capability, RemoteProjectCreateMethods.Capability]
            )
        )
        {
            var connection = await RemoteTestPhone.ConnectAsync(service, client);
            var templates = (
                await connection.Session.RequestAsync(RemoteProjectCreateMethods.Templates, null).WaitAsync(s_timeout)
            ).Deserialize<RemoteProjectTemplates>(RemoteJson.Options)!;
            Assert.Multiple(() =>
            {
                Assert.That(templates.Templates, Has.Count.EqualTo(1));
                Assert.That(
                    templates.Templates[0],
                    Is.EqualTo(new RemoteProjectTemplate("builtin:square", "Square", 1080, 1080, "30/1", false, "1:1"))
                );
            });

            JsonElement createParams = JsonSerializer.SerializeToElement(
                new RemoteProjectCreateParams("builtin:square", "Made"),
                RemoteJson.Options
            );
            var created = (
                await connection
                    .Session.RequestAsync(RemoteProjectCreateMethods.Create, createParams)
                    .WaitAsync(s_timeout)
            ).Deserialize<RemoteProjectCreated>(RemoteJson.Options)!;
            Assert.Multiple(() =>
            {
                Assert.That(requestedTemplate, Is.EqualTo("builtin:square"));
                Assert.That(requestedName, Is.EqualTo("Made"));
                Assert.That(created.Project.Name, Is.EqualTo("Made"));
                Assert.That(created.Project.Path, Is.EqualTo(Path.Combine(_directory, "Made", "Made.bep")));
            });
        }

        await using (var client = RemoteTestPhone.CreateClient(service, phone, [RemoteProjectMethods.Capability], null))
        {
            var without = await RemoteTestPhone.ConnectAsync(service, client);
            JsonElement createParams = JsonSerializer.SerializeToElement(
                new RemoteProjectCreateParams("builtin:square"),
                RemoteJson.Options
            );
            var refused = await Assert.ThrowsAsync<RemoteRpcException>(() =>
                without.Session.RequestAsync(RemoteProjectCreateMethods.Create, createParams)
            );
            Assert.That(refused!.Code, Is.EqualTo(RemoteErrorCodes.CapabilityNotNegotiated));
        }
    }

    // A project file, its scenes (1920 x 1080 at the default rate for five seconds, then 4K at 23.976 for twelve), and
    // the saved scene to open on.
    private string WriteProject(string name, Guid id, string? selected = null)
    {
        string directory = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.Combine(directory, name));
        string file = Path.Combine(directory, name + ".bep");
        File.WriteAllText(
            file,
            new JsonObject
            {
                ["Id"] = id.ToString(),
                ["Name"] = name,
                ["items"] = new JsonArray($"{name}/Main.scene", $"{name}/Ending.scene"),
            }.ToJsonString()
        );
        File.WriteAllText(
            Path.Combine(directory, name, "Main.scene"),
            new JsonObject
            {
                ["Width"] = 1920,
                ["Height"] = 1080,
                ["Duration"] = MediaTime.FromSeconds(5).Flicks,
            }.ToJsonString()
        );
        File.WriteAllText(
            Path.Combine(directory, name, "Ending.scene"),
            new JsonObject
            {
                ["Width"] = 3840,
                ["Height"] = 2160,
                ["FrameRate"] = "24000/1001",
                ["Duration"] = "00:00:12",
            }.ToJsonString()
        );
        if (selected is not null)
        {
            string state = ProjectViewState.GetPath(file);
            Directory.CreateDirectory(Path.GetDirectoryName(state)!);
            File.WriteAllText(state, new JsonObject { ["selected-scene"] = selected }.ToJsonString());
        }
        return file;
    }

    private static void WriteThumbnail(string path, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(new SKColor(0x25, 0x63, 0xEB));
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        // After the project file, so the picture is the later of the two.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
    }

    private sealed class FakeSources : IRemoteProjectSources, IRemoteProjectCreator
    {
        public List<string> Recent { get; } = [];
        public List<string> Open { get; } = [];
        public List<AgentThreadActivity> Active { get; } = [];
        public Dictionary<string, AgentThreadMetadata[]> Threads { get; } = [];
        public int RecentReads { get; private set; }
        public int StateReads { get; private set; }
        public int ThreadListReads { get; private set; }
        public int ThumbnailReads { get; private set; }
        public List<RemoteProjectTemplate> Templates { get; } = [];
        public Func<string, string?, string>? CreateProject { get; set; }

        public event Action<string?>? Changed;

        public void Raise(string? file) => Changed?.Invoke(file);

        public Task<IReadOnlyList<string>> GetRecentProjectsAsync()
        {
            RecentReads++;
            return Task.FromResult<IReadOnlyList<string>>([.. Recent]);
        }

        public Task<IReadOnlyList<string>> GetOpenProjectsAsync()
        {
            StateReads++;
            return Task.FromResult<IReadOnlyList<string>>([.. Open]);
        }

        public IReadOnlyList<AgentThreadActivity> GetActiveThreads()
        {
            StateReads++;
            return [.. Active];
        }

        // Called with what a thread list read; returns what the read gives.
        public Func<string, AgentThreadMetadata[], AgentThreadMetadata[]>? OnListThreads { get; set; }

        public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(
            string projectFile,
            CancellationToken cancellationToken
        )
        {
            ThreadListReads++;
            AgentThreadMetadata[] read = Threads.GetValueOrDefault(projectFile) ?? [];
            if (OnListThreads is { } hook)
                read = hook(projectFile, read);
            return Task.FromResult<IReadOnlyList<AgentThreadMetadata>>(read);
        }

        public string GetThumbnailPath(string projectFile)
        {
            ThumbnailReads++;
            return projectFile + ".png";
        }

        public Task<IReadOnlyList<RemoteProjectTemplate>> ListTemplatesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteProjectTemplate>>([.. Templates]);

        public Task<string> CreateProjectAsync(string templateId, string? name, CancellationToken cancellationToken) =>
            Task.FromResult(
                CreateProject is { } create
                    ? create(templateId, name)
                    : throw new InvalidOperationException("No project was created.")
            );
    }
}
