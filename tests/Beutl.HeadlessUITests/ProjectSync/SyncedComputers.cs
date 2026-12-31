using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Engine;
using Beutl.RemoteControl;
using Beutl.RemoteControl.Tests;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Services.ProjectSync;

namespace Beutl.HeadlessUITests.ProjectSync;

// Two computers of an account that are linked, on a relay of the test.
internal sealed class SyncedComputers : IAsyncDisposable
{
    public FakeRelay Relay { get; } = new();

    public SyncedComputer Laptop { get; private set; } = null!;

    public SyncedComputer Studio { get; private set; } = null!;

    // How long a computer that went away without a word counts as there.
    public TimeSpan PeerTimeout { get; private init; }

    // Those besides the laptop and the studio.
    private readonly List<SyncedComputer> _more = [];

    // laptop is what the laptop has instead of windows that are only names of files.
    public static async Task<SyncedComputers> StartAsync(ProjectSyncServices? laptop = null, string studio = "Studio PC", TimeSpan? peerTimeout = null)
    {
        var all = new SyncedComputers { PeerTimeout = peerTimeout ?? TestLimits.Hang };
        all.Laptop = new SyncedComputer(all, "MacBook Air") { Services = laptop };
        all.Studio = new SyncedComputer(all, studio);
        await all.Laptop.StartAsync();
        await all.Studio.StartAsync();
        Link(all.Laptop, all.Studio, "Windows", "macOS");
        Assert.That(await TestLimits.UntilAsync(() => all.Laptop.Sees(all.Studio) && all.Studio.Sees(all.Laptop)), Is.True, "The computers did not see each other.");
        return all;
    }

    // Another computer of the account, which is linked with all the others.
    public async Task<SyncedComputer> AddAsync(string name)
    {
        SyncedComputer[] others = [Laptop, Studio, .. _more];
        var added = new SyncedComputer(this, name);
        added.Drive.Services.Name = name;
        _more.Add(added);
        await added.StartAsync();
        foreach (SyncedComputer other in others) Link(other, added, "Linux", "Linux");
        Assert.That(await TestLimits.UntilAsync(() => others.All(other => other.Sees(added) && added.Sees(other))), Is.True, "The computers did not see each other.");
        return added;
    }

    private static void Link(SyncedComputer first, SyncedComputer second, string secondPlatform, string firstPlatform)
    {
        first.Store.Link(new RemoteTrustedDevice(second.Key.Value, second.Name, secondPlatform, DateTimeOffset.UtcNow));
        second.Store.Link(new RemoteTrustedDevice(first.Key.Value, first.Name, firstPlatform, DateTimeOffset.UtcNow));
    }

    public SyncedComputer GetOther(SyncedComputer computer) => computer == Laptop ? Studio : Laptop;

    public bool IsOlder(RemotePublicKey computer) => new[] { Laptop, Studio }.Concat(_more).Any(other => other.IsOlder && computer.Equals(other.Key));

    public async ValueTask DisposeAsync()
    {
        SyncedComputer[] computers = [Laptop, Studio, .. _more];
        foreach (SyncedComputer computer in computers) await computer.StopAsync();
        await Relay.DisposeAsync();
        foreach (SyncedComputer computer in computers) computer.Drive.Dispose();
    }
}

internal sealed class SyncedComputer(SyncedComputers all, string name)
{
    private ComputerConnections _connections = null!;
    private RemoteMethods _methods = null!;

    public string Name => name;

    public SyncedFolder Drive { get; } = new();

    public RemoteDeviceStore Store { get => field ??= new RemoteDeviceStore(Path.Combine(Drive.Path, "home")); }

    public RemoteDesktopHost Host { get; private set; } = null!;

    public ProjectSynchronizer Sync { get; private set; } = null!;

    // The projects of the other computer.
    public OtherProjects Others { get; private set; } = null!;

    // What the account knows of the other computer.
    public DateTimeOffset? LastConnectedAt { get; set; }

    // Those that this one lists for others, with their pictures.
    public List<(RemoteProject Project, byte[] Picture)> Listed { get; } = [];

    // The one of them that others can use.
    public OperatedProject Operated { get; } = new();

    // The files of those that it lists by something else than their ID, as when two of them have the same one.
    public Dictionary<string, string> ListedFiles { get; } = [];

    public RemotePublicKey Key { get; private set; } = null!;

    public bool IsRunning { get; private set; }

    public ProjectSyncServices? Services { get; init; }

    // The methods that the other computer has called here.
    public ConcurrentQueue<string> Answered { get; } = new();

    // Keeps the other computer waiting that has called a method.
    public Func<string, Task>? Hold { get; set; }

    // The same once the answer is made.
    public Func<string, Task>? HoldAnswer { get; set; }

    // What the way to the other computer does to the bytes that go over it.
    public Func<Stream, Stream>? Wrap { get; set; }

    // False when the two do not reach each other directly.
    public bool HasRoute { get; set; } = true;

    // Its Beutl does not tell the others that it has got files of messages.
    public bool IsOlder { get; set; }

    public bool Sees(SyncedComputer other) => Host.OnlinePeers.Any(peer => peer.Key == other.Key.Value);

    // Also after it was stopped, as when its Beutl is started again.
    public async Task StartAsync()
    {
        RemoteMethods methods = _methods = new RemoteMethods();
        methods.Add(RemoteProjectMethods.Capability, RemoteProjectMethods.List, (_, _) => Task.FromResult(new RemoteProjectList([.. Listed.Select(listed => listed.Project)])));
        methods.Add<RemoteThumbnailParams, RemoteThumbnail>(RemoteProjectMethods.Capability, RemoteProjectMethods.Thumbnail, (_, parameters, _) =>
        {
            (RemoteProject project, byte[] picture) = Listed.Single(listed => listed.Project.Id == parameters.Id);
            return Task.FromResult(new RemoteThumbnail(project.ThumbnailVersion!, 16, 9, Convert.ToBase64String(picture)));
        });
        Operated.Register(methods);
        Host = new RemoteDesktopHost(Store, new RemoteDesktopHostOptions
        {
            ConnectRelay = (key, _) => all.Relay.ConnectAsync(RemoteRelayPeer.HostRole, key, Name, "Test OS"),
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = methods.Capabilities,
            ComputerCapabilities = methods.ComputerCapabilities,
            SessionInitialized = session =>
            {
                methods.Attach(session);
                RemoteRequestHandler handle = session.RequestHandler!;
                session.RequestHandler = async (current, method, parameters, token) =>
                {
                    if (Hold is { } hold) await hold(method);
                    JsonElement? answer = await handle(current, method, all.IsOlder(current.Peer) ? WithoutNewMembers(parameters) : parameters, token);
                    if (HoldAnswer is { } holdAnswer) await holdAnswer(method);
                    Answered.Enqueue(method);
                    return IsOlder ? WithoutNewMembers(answer) : answer;
                };
            },
            Contents = new RemoteContentStore(Path.Combine(Drive.Path, "home", "contents")),
            ContentRoute = new RemoteContentRoute
            {
                OnlyAddress = IPAddress.Loopback,
                CanDial = HasRoute,
                DialTimeout = HasRoute ? TestLimits.Hang : TimeSpan.FromMilliseconds(50),
                ListenTimeout = HasRoute ? TestLimits.Hang : TimeSpan.FromMilliseconds(50),
                Wrap = stream => Wrap is { } wrap ? wrap(stream) : stream,
            },
            MinRetryDelay = TimeSpan.FromMilliseconds(20),
            MaxRetryDelay = TimeSpan.FromMilliseconds(100),
            PeerTimeout = all.PeerTimeout,
        });
        _connections = new ComputerConnections(
            Host, [.. ProjectSynchronizer.ConnectionCapabilities, RemoteProjectMethods.Capability], (key, method, parameters) => Others.Hear(key, method, parameters));
        Others = new OtherProjects(Host, Store, _connections, GetComputers, Path.Combine(Drive.Path, "home", "elsewhere"))
        {
            CreateStream = session => all.GetOther(this).Operated.Playback.CreateStream(session),
        };
        Sync = new ProjectSynchronizer(Host, Store, _connections, Path.Combine(Drive.Path, "home", "projects"), Services ?? Drive.Services);
        Sync.Register(methods, (id, _) => Task.FromResult(
            ListedFiles.TryGetValue(id, out string? listed) ? listed : Drive.Services.Projects.First(file => ProjectReader.ReadId(file)?.ToString() == id)));
        Host.Start(allowControl: false);
        Assert.That(await TestLimits.UntilAsync(() => Host.Status == RemoteRelayStatus.Online), Is.True, "The computer did not get online.");
        Key = Host.PublicKey!;
        IsRunning = true;
    }

    private static JsonElement? WithoutNewMembers(JsonElement? value)
    {
        if (value is not { } element) return null;

        JsonNode node = JsonNode.Parse(element.GetRawText())!;
        Remove(node);
        return JsonSerializer.SerializeToElement(node);

        static void Remove(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                obj.Remove("messageFilesStamp");
                foreach ((_, JsonNode? member) in obj) Remove(member);
            }
            else if (node is JsonArray array)
            {
                foreach (JsonNode? item in array) Remove(item);
            }
        }
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;

        IsRunning = false;
        await Operated.Playback.StopAsync();
        await Sync.DisposeAsync();
        await Others.DisposeAsync();
        await _connections.DisposeAsync();
        await Host.DisposeAsync();
    }

    private IReadOnlyList<RemoteComputer> GetComputers() =>
    [
        .. Store.Computers.Select(computer => new RemoteComputer(
            RemotePublicKey.Parse(computer.Key), computer.Name, computer.Platform, "", LastConnectedAt, IsLinked: true, IsPublished: true,
            Host.OnlinePeers.Any(peer => peer.Key == computer.Key) ? RemoteComputerState.Online : RemoteComputerState.Offline)),
    ];

    // Tells the other computer what it has put into its list, and what it has taken out of it.
    public void Tell(params string[] removed)
        => _methods.Notify(RemoteProjectMethods.Capability, RemoteProjectMethods.Changed, new RemoteProjectsChanged(
            [.. Listed.Select(listed => listed.Project)], removed, [.. Listed.Select(listed => listed.Project.Id)]));

    // A project that the user has here.
    public async Task<string> CreateProjectAsync(string project, params EngineObject[] objects)
    {
        string file = Drive.CreateProject(project, objects);
        await Drive.Services.AddProjectAsync(file);
        return file;
    }

    // What a window does when the user opens a project, changes a text and closes the project again.
    public async Task EditAsync(string file, string text)
    {
        await OpenAsync(file);
        SyncedFolder.SetText(file, text);
        Close(file);
    }

    public async Task<RemotePublicKey?> OpenAsync(string file)
    {
        await Sync.BringUpToDateAsync(file, () => Task.FromResult(true));
        Drive.Services.Loaded.Add(file);
        return Sync.OnShown(file);
    }

    public void Close(string file)
    {
        Drive.Services.Loaded.Remove(file);
        Sync.OnLeft(file);
    }

    // Waits until something has failed here once more. From then on it is tried again when somebody asks for it, and not by itself.
    public async Task PauseAsync()
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<int, TimeSpan> usual = Sync.GetPause;
        Sync.GetPause = _ =>
        {
            Sync.GetPause = usual;
            paused.TrySetResult();
            return TestLimits.Hang * 10;
        };
        await paused.Task.WaitAsync(TestLimits.Hang);
    }

    // Whether there are so many projects here, and none of them is still being written: one gets into the list right before that is over.
    public bool HasProjects(int count) => Drive.Services.Projects is var projects && projects.Count == count && projects.All(file => Sync.Find(file)?.Writing is null);

    public SyncedStatus? GetStatus(string file) => Sync.GetStatuses(file) is [var status] ? status : null;

    public Task UntilAsync(string file, SyncedState state) => UntilAsync(() => GetStatus(file)?.State == state, () => $"{Name}: {GetStatus(file)} instead of {state}");

    public static async Task UntilAsync(Func<bool> condition, Func<string> describe)
        => Assert.That(await TestLimits.UntilAsync(condition), Is.True, describe);
}
