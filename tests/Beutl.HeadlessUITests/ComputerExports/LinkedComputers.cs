using System.Collections.Concurrent;
using System.Net;
using System.Reactive.Disposables;
using System.Text.Json;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.RemoteControl.Tests;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.UnitTests.Core.RuntimeComponents;

namespace Beutl.HeadlessUITests.ComputerExports;

// The computers of an account on a relay of the test. Each has folders of its own, and makes exports with the fonts and decoders of
// this process and the encoders that it is given.
internal sealed class LinkedComputers : IAsyncDisposable
{
    private readonly List<LinkedComputer> _computers = [];

    public FakeRelay Relay { get; } = new();

    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "beutl-computer-exports", Guid.NewGuid().ToString("N"));

    // The two are linked, and see each other online.
    public static async Task<(LinkedComputers All, LinkedComputer Laptop, LinkedComputer Studio)> StartTwoAsync(params ControllableEncodingExtension[] encoders)
    {
        var all = new LinkedComputers();
        LinkedComputer laptop = await all.StartAsync("MacBook Air", encoders), studio = await all.StartAsync("Studio PC", encoders);
        await LinkAsync(laptop, studio);
        return (all, laptop, studio);
    }

    public Task<LinkedComputer> StartAsync(string name, params ControllableEncodingExtension[] encoders) => StartAsync(name, null, encoders);

    // register is what the computer lets others do besides exports.
    public async Task<LinkedComputer> StartAsync(
        string name, RemoteContentRoute? route, ControllableEncodingExtension[] encoders, string platform = "Test OS", Action<RemoteMethods>? register = null,
        IRemotePeers? peers = null)
    {
        var computer = new LinkedComputer(this, name, encoders) { Route = route, Peers = peers, Platform = platform, Register = register };
        _computers.Add(computer);
        await computer.StartAsync();
        return computer;
    }

    public static async Task LinkAsync(LinkedComputer first, LinkedComputer second)
    {
        first.Store.Link(new RemoteTrustedDevice(second.Key.Value, second.Name, "Windows 10.0.26100.0", DateTimeOffset.UtcNow));
        second.Store.Link(new RemoteTrustedDevice(first.Key.Value, first.Name, "macOS 27.2.0", DateTimeOffset.UtcNow));
        Assert.That(await TestLimits.UntilAsync(() => first.Sees(second) && second.Sees(first)), Is.True, "The computers did not see each other.");
    }

    // Nobody is asked by a firewall there.
    public static RemoteContentRoute CreateRoute(Func<Stream, Stream>? wrap = null) => new()
    {
        OnlyAddress = IPAddress.Loopback,
        DialTimeout = TestLimits.Hang,
        ListenTimeout = TestLimits.Hang,
        Wrap = wrap ?? (static stream => stream),
    };

    public async ValueTask DisposeAsync()
    {
        foreach (LinkedComputer computer in _computers)
        {
            await computer.StopAsync();
            computer.Components.Dispose();
        }

        await Relay.DisposeAsync();
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
    }
}

internal sealed class LinkedComputer
{
    private readonly LinkedComputers _all;
    private readonly List<IRunningOutput> _outputs = [];

    public LinkedComputer(LinkedComputers all, string name, ControllableEncodingExtension[] encoders)
    {
        _all = all;
        Name = name;
        Directory = Path.Combine(all.Directory, name);
        Store = new RemoteDeviceStore(Directory);
        Contents = new RemoteContentStore(Path.Combine(Directory, "contents"));
        Components = new RuntimeComponentManager(Path.Combine(Directory, "home"), () => new FakeServer(_ => throw new AssertionException("Nothing was to be downloaded.")));
        Extensions.AddExtensions(1, encoders);
    }

    public string Name { get; }

    public string Directory { get; }

    // Where it keeps the exports that it makes.
    public string ExportsDirectory => Path.Combine(Directory, "computer-exports");

    public RemoteDeviceStore Store { get; }

    public RemoteContentStore Contents { get; }

    public ExtensionProvider Extensions { get; } = new(TestShell.Configuration.ExtensionConfig);

    // Takes effect when it is started again.
    public DecoderRegistry Decoders { get; set; } = TestShell.Decoders;

    // How it reaches the others.
    public RemoteContentRoute? Route { get; init; }

    public IRemotePeers? Peers { get; init; }

    public string Platform { get; init; } = "Test OS";

    // What it says that it lacks for an export, in place of what it finds itself.
    public RemoteComputerExportProblem[]? Problems { get; set; }

    // The software that it knows how to install.
    public RuntimeComponentManager Components { get; }

    // In place of an installation in the home that the computers of a test share.
    public Func<string, Task<RemoteComputerExportInstallResult>> InstallExtension { get; set; }
        = _ => throw new AssertionException("No extension was to be installed.");

    // The methods that others have called here.
    public ConcurrentQueue<string> Answered { get; } = new();

    // Keeps the other computer waiting that has called a method, once the answer is made.
    public Func<string, Task>? HoldAnswer { get; set; }

    // Its own scenes that others can have it export, by their paths.
    public HostedTestScenes Scenes { get; } = new();

    // What it lets others do besides. Takes effect when it is started again.
    public Action<RemoteMethods>? Register { get; init; }

    public RemoteDesktopHost Host { get; private set; } = null!;

    public ComputerExportHost Exports { get; private set; } = null!;

    public RemotePublicKey Key => Host.PublicKey!;

    // The exports that its windows list.
    public IReadOnlyList<IRunningOutput> Outputs { get { lock (_outputs) return [.. _outputs]; } }

    public bool Sees(LinkedComputer other) => Host.OnlinePeers.Any(peer => peer.Key == other.Key.Value);

    // Also after it was stopped, as when its Beutl is started again.
    public async Task StartAsync()
    {
        var methods = new RemoteMethods();
        Host = new RemoteDesktopHost(Store, new RemoteDesktopHostOptions
        {
            ConnectRelay = (key, _) => _all.Relay.ConnectAsync(RemoteRelayPeer.HostRole, key, Name, Platform),
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = methods.Capabilities,
            ComputerCapabilities = methods.ComputerCapabilities,
            SessionInitialized = session =>
            {
                methods.Attach(session);
                RemoteRequestHandler handle = session.RequestHandler!;
                session.RequestHandler = async (current, method, parameters, token) =>
                {
                    JsonElement? answer = method == RemoteComputerExportMethods.Check && Problems is { } problems
                        ? RemoteJson.ToElement(new RemoteComputerExportProblems(problems))
                        : await handle(current, method, parameters, token);
                    if (HoldAnswer is { } hold) await hold(method);
                    Answered.Enqueue(method);
                    return answer;
                };
            },
            Contents = Contents,
            ContentRoute = Route ?? LinkedComputers.CreateRoute(),
            Peers = Peers,
            MinRetryDelay = TimeSpan.FromMilliseconds(20),
            MaxRetryDelay = TimeSpan.FromMilliseconds(100),
            PeerTimeout = TestLimits.Hang,
        });
        var services = new ComputerExportServices(Extensions, TestShell.FontManager, Decoders, Components, output =>
        {
            lock (_outputs) _outputs.Add(output);
            return Disposable.Create(() => { lock (_outputs) _outputs.Remove(output); });
        }, installExtension: package => InstallExtension(package));
        Exports = new ComputerExportHost(Host, Store, Contents, ExportsDirectory, services,
            key => Store.Computers.Single(computer => computer.Key == key.Value).Name,
            (computer, export) => methods.Notify(RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Changed, export,
                session => session.Peer.Equals(computer)), Scenes.IsOffered ? Scenes : null);
        Exports.Register(methods);
        Register?.Invoke(methods);
        Host.Start(allowControl: false);
        Assert.That(await TestLimits.UntilAsync(() => Host.Status == RemoteRelayStatus.Online), Is.True, "The computer did not get online.");
    }

    public async Task StopAsync()
    {
        await Exports.DisposeAsync();
        await Host.DisposeAsync();
    }

    public Task<RemoteComputerConnection> ConnectAsync(LinkedComputer other, RemoteNotificationHandler? notified = null)
        => Host.ConnectAsync(
            other.Key, [RemoteContentMethods.Capability, RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.SceneCapability], notified)
            .WaitAsync(TestLimits.Hang);
}

// The scenes that a computer of a test has, which are those that this process has open.
internal sealed class HostedTestScenes : IHostedScenes
{
    private readonly ConcurrentDictionary<string, Scene> _scenes = new();

    // False for a Beutl that does not let others export them. Takes effect when the computer is started again.
    public bool IsOffered { get; set; } = true;

    // Names it for the others.
    public RemoteComputerExportScene Add(Scene scene, RemoteComputerExportRange? range = null)
    {
        string path = scene.Uri!.LocalPath;
        _scenes[path] = scene;
        return new RemoteComputerExportScene("id-of-project", path, range);
    }

    public void Remove(Scene scene) => _scenes.TryRemove(scene.Uri!.LocalPath, out _);

    public async Task<T> ReadAsync<T>(RemoteComputerExportScene scene, Func<Scene, T> read, CancellationToken cancellationToken)
    {
        if (!_scenes.TryGetValue(scene.Scene, out Scene? found)) throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "The project is not in the list.");

        return await Dispatcher.UIThread.InvokeAsync(() => read(found), DispatcherPriority.Normal, cancellationToken);
    }
}
