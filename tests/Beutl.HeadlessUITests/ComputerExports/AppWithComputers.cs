using System.Net;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Services.ProjectSync;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests.ComputerExports;

// The app of the tests, signed in and on a relay with other computers of the account.
internal sealed class AppWithComputers : IAsyncDisposable
{
    public const string Name = "MacBook Air";
    // The extensions that bring the types of "[Karaoke]", "[Stickers]" and "[Sketch]". The last one is still being developed here.
    public const string KaraokeName = "Karaoke Captions";
    public const string KaraokeVersion = "1.2.0";
    public const string StickersName = "Stickers";
    public const string SketchName = "Sketch";
    private readonly HttpClient _server = new(new NoServer());

    private AppWithComputers()
    {
        Api = new BeutlApiApplication(_server, new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig);
        AccountTestSupport.SetAuthenticatedUser(Api);
    }

    public LinkedComputers Others { get; } = new();

    public BeutlApiApplication Api { get; }

    public RemoteControlService Service { get; private set; } = null!;

    public SentExports Exports => Service.SentExports!;

    // The files of the exports that the system would tell the user of, as no queue does.
    public System.Collections.Concurrent.ConcurrentQueue<string> Told { get; } = [];

    // How it reaches the others.
    public RemoteContentRoute? Route { get; private init; }

    public IRemotePeers? Peers { get; private init; }

    // It also lists the projects of the others.
    public bool HasOtherProjects { get; private init; }

    // The package that the first one was installed from.
    public string KaraokePackage => Path.Combine(Others.Directory, "karaoke.nupkg");

    // What it keeps of the exports that other computers make for it.
    public string SentDirectory => Path.Combine(Others.Directory, "app", "sent-exports");

    public static async Task<AppWithComputers> StartAsync(RemoteContentRoute? route = null, bool hasOtherProjects = false, IRemotePeers? peers = null)
    {
        var app = new AppWithComputers { Route = route, HasOtherProjects = hasOtherProjects, Peers = peers };
        await app.StartServiceAsync();
        return app;
    }

    // Also after it was stopped, as when Beutl is started again. While nobody is signed in, it does not get online.
    public async Task StartServiceAsync(bool waitsUntilOnline = true)
    {
        Service = new RemoteControlService(Api, TestShell.Notifications, Path.Combine(Others.Directory, "app"),
            projects: HasOtherProjects ? new NoProjects() : null,
            projectSync: !HasOtherProjects ? null : hashes => new AppProjectSyncServices(
                LoadedProjects.Of(BeutlApplication.Current), TestShell.Configuration, sharedMediaFolders: null, TestShell.FontManager, hashes),
            exports: new ComputerExportServices(TestShell.Extensions, TestShell.FontManager, TestShell.Decoders, components: null, Show)
            {
                TellEnded = (_, name) => Told.Enqueue(name),
                FindExtension = type => type.Split(']')[0] switch
                {
                    "[Karaoke" => new PackagedExtension(KaraokeName, KaraokeVersion, KaraokePackage),
                    "[Stickers" => new PackagedExtension(StickersName, "3.0.0", Path.Combine(Others.Directory, "stickers.nupkg")),
                    "[Sketch" => new PackagedExtension(SketchName, "", null),
                    _ => null,
                },
            },
            connectRelay: (key, _) => Others.Relay.ConnectAsync(RemoteRelayPeer.HostRole, key, Name, "macOS 27.2.0"),
            configureHost: options =>
            {
                options.ContentRoute = Route ?? LinkedComputers.CreateRoute();
                options.Peers = Peers;
                (options.MinRetryDelay, options.MaxRetryDelay) = (TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            });
        ((TestApp)Application.Current!).RemoteControl = Service;
        if (waitsUntilOnline)
            await HeadlessTestHelpers.WaitUntilAsync(() => Service.Host.Status == RemoteRelayStatus.Online, TestLimits.Hang, "The app did not get online.");
    }

    public async Task StopServiceAsync()
    {
        ((TestApp)Application.Current!).RemoteControl = null;
        await Service.DisposeAsync();
    }

    public async Task<LinkedComputer> AddAsync(
        string name, ControllableEncodingExtension encoder, bool isLinked = true, RemoteContentRoute? route = null, string platform = "Test OS",
        Action<RemoteMethods>? register = null, IRemotePeers? peers = null)
    {
        LinkedComputer computer = await Others.StartAsync(name, route, [encoder], platform, register, peers);
        if (isLinked) Link(computer);
        await WaitUntilSeenAsync(computer);
        return computer;
    }

    public void Link(LinkedComputer computer)
    {
        Service.Store.Link(new RemoteTrustedDevice(computer.Key.Value, computer.Name, "Windows 10.0.26100.0", DateTimeOffset.UtcNow));
        computer.Store.Link(new RemoteTrustedDevice(Service.Host.PublicKey!.Value, Name, "macOS 27.2.0", DateTimeOffset.UtcNow));
    }

    public Task WaitUntilSeenAsync(LinkedComputer computer) => HeadlessTestHelpers.WaitUntilAsync(
        () => Service.Host.OnlinePeers.Any(peer => peer.Key == computer.Key.Value)
              && computer.Host.OnlinePeers.Any(peer => peer.Key == Service.Host.PublicKey!.Value),
        TestLimits.Hang, "The computers did not see each other.");

    // In the only window, as AppRuntime does in all.
    private static IDisposable Show(IRunningOutput output)
    {
        Dispatcher.UIThread.Post(() => TestShell.Editor.TrackRunningOutputOfAnyProject(output));
        return Disposable.Create(() => Dispatcher.UIThread.Post(() => TestShell.Editor.ForgetRunningOutput(output)));
    }

    public async ValueTask DisposeAsync()
    {
        await StopServiceAsync();
        await Api.DisposeAsync();
        _server.Dispose();
        await Others.DisposeAsync();
        HeadlessTestHelpers.Settle();
    }

    // It has none that others could use.
    private sealed class NoProjects : IRemoteProjectSources
    {
        public event Action<string?>? Changed { add { } remove { } }

        public Task<IReadOnlyList<string>> GetRecentProjectsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> GetOpenProjectsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public IReadOnlyList<AgentThreadActivity> GetActiveThreads() => [];

        public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectFile, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AgentThreadMetadata>>([]);

        public string GetThumbnailPath(string projectFile) => "";
    }

    // The names of the computers are those that they give themselves.
    private sealed class NoServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
