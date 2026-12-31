using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// Two linked computers find each other on the relay and send each other the contents of files directly.
public sealed class RemoteComputerContentTests
{
    private string _directory = null!;
    private FakeRelay _relay = null!;
    private readonly List<Computer> _computers = [];

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _relay = new FakeRelay();
    }

    [TearDown]
    public async Task TearDown()
    {
        Computer[] computers = [.. _computers];
        _computers.Clear();
        foreach (Computer computer in computers) await computer.Host.DisposeAsync();
        await _relay.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class Computer
    {
        public required string Name { get; init; }
        public required RemoteDeviceStore Store { get; init; }
        public required RemoteContentStore Contents { get; init; }
        public required RemoteDesktopHost Host { get; init; }
        // How many direct connections it has taken part in.
        public int Connections;
        // Stands between it and the next direct connection.
        public Func<Stream, Stream>? Next { get; set; }
        public RemotePublicKey Key => Host.PublicKey!;
    }

    // Two ends that find each other without an address, as with WebRTC. Here the answer is the port at which the other one waits.
    private sealed class Peers : IRemotePeers
    {
        public int Offers;

        public Task<IRemotePeer> OfferAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Offers);
            return Task.FromResult<IRemotePeer>(new Peer("offer", listener: null));
        }

        public Task<IRemotePeer> AnswerAsync(string offer, CancellationToken cancellationToken)
        {
            if (offer != "offer") throw new IOException("That is no offer.");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult<IRemotePeer>(new Peer($"{((IPEndPoint)listener.LocalEndpoint).Port}", listener));
        }

        private sealed class Peer(string description, TcpListener? listener) : IRemotePeer
        {
            public string Description => description;

            public async Task<Stream> ConnectAsync(string? answer, CancellationToken cancellationToken)
            {
                if (listener is not null) return (await listener.AcceptTcpClientAsync(cancellationToken)).GetStream();

                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, int.Parse(answer!), cancellationToken);
                return client.GetStream();
            }

            public ValueTask DisposeAsync()
            {
                listener?.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private async Task<Computer> StartAsync(string name, bool canDial = true, TimeSpan? listenTimeout = null, bool takesContents = true,
        Action<RemoteSession>? sessionInitialized = null, TimeSpan? handshakeTimeout = null, IRemotePeers? peers = null, TimeSpan? peersMemory = null, params string[] capabilities)
    {
        Computer computer = null!;
        var store = new RemoteDeviceStore(Path.Combine(_directory, name));
        var contents = new RemoteContentStore(Path.Combine(_directory, name, "contents"));
        computer = new Computer
        {
            Name = name,
            Store = store,
            Contents = contents,
            Host = new RemoteDesktopHost(store, new RemoteDesktopHostOptions
            {
                ConnectRelay = (key, _) => _relay.ConnectAsync(RemoteRelayPeer.HostRole, key, name, "Test OS"),
                Info = new RemotePeerInfo("Beutl", "test"),
                Contents = takesContents ? contents : null,
                SessionInitialized = sessionInitialized,
                ComputerCapabilities = capabilities,
                Peers = peers,
                ContentRoute = new RemoteContentRoute
                {
                    OnlyAddress = IPAddress.Loopback,
                    CanDial = canDial,
                    DialTimeout = TestLimits.Hang,
                    ListenTimeout = listenTimeout ?? TestLimits.Hang,
                    PeerTimeout = TestLimits.Hang,
                    PeersMemory = peersMemory ?? TimeSpan.FromMinutes(10),
                    Wrap = stream =>
                    {
                        Interlocked.Increment(ref computer.Connections);
                        Func<Stream, Stream>? next = computer.Next;
                        computer.Next = null;
                        return next?.Invoke(stream) ?? stream;
                    },
                },
                MinRetryDelay = TimeSpan.FromMilliseconds(20),
                MaxRetryDelay = TimeSpan.FromMilliseconds(100),
                PeerTimeout = TestLimits.Hang,
                HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(10),
            }),
        };
        _computers.Add(computer);
        computer.Host.Start(allowControl: false);
        await WaitUntilAsync(() => computer.Host.Status == RemoteRelayStatus.Online);
        return computer;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
        => Assert.That(await TestLimits.UntilAsync(condition), Is.True, "Timed out waiting for the condition.");

    private static async Task LinkAsync(Computer first, Computer second)
    {
        first.Store.Link(new RemoteTrustedDevice(second.Key.Value, second.Name, "Test OS", DateTimeOffset.UtcNow));
        second.Store.Link(new RemoteTrustedDevice(first.Key.Value, first.Name, "Test OS", DateTimeOffset.UtcNow));
        await WaitUntilAsync(() => first.Host.OnlinePeers.Any(peer => peer.Key == second.Key.Value)
            && second.Host.OnlinePeers.Any(peer => peer.Key == first.Key.Value));
    }

    private async Task<(Computer Laptop, Computer Studio)> StartTwoAsync()
    {
        Computer laptop = await StartAsync("MacBook Air"), studio = await StartAsync("Studio PC");
        await LinkAsync(laptop, studio);
        return (laptop, studio);
    }

    private static Task<RemoteComputerConnection> ConnectAsync(Computer from, Computer to)
        => from.Host.ConnectAsync(to.Key, [RemoteContentMethods.Capability]).WaitAsync(TestLimits.Hang);

    private RemoteContentFile CreateFile(string name, int size, int seed = 1)
    {
        byte[] contents = new byte[size];
        new Random(seed).NextBytes(contents);
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, contents);
        return new RemoteContentFile(new RemoteContent(Convert.ToHexStringLower(SHA256.HashData(contents)), size), path);
    }

    private static void AssertHas(Computer computer, params RemoteContentFile[] files)
    {
        foreach (RemoteContentFile file in files)
            Assert.That(File.ReadAllBytes(computer.Contents.GetPath(file.Content)).AsSpan().SequenceEqual(File.ReadAllBytes(file.Path)), Is.True, file.Path);
    }

    private sealed class Progress : IProgress<RemoteContentProgress>
    {
        public ConcurrentQueue<RemoteContentProgress> Reports { get; } = new();

        public Action<RemoteContentProgress>? Reported { get; init; }

        public void Report(RemoteContentProgress value)
        {
            Reports.Enqueue(value);
            Reported?.Invoke(value);
        }
    }

    private static async Task<RemoteComputerException> FailAsync(Func<Task> action)
        => (await Assert.ThrowsAsync<RemoteComputerException>(() => action().WaitAsync(TestLimits.Hang)))!;

    [Test]
    public async Task OnlyWhatTheOtherComputerDoesNotHaveIsSent()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile video = CreateFile("video.mp4", 2_000_000, 1), empty = CreateFile("empty", 0), project = CreateFile("project.bep", 5000, 2);
        RemoteContentFile copy = video with { Path = Path.Combine(_directory, "copy.mp4") };
        File.Copy(video.Path, copy.Path);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        var first = new Progress();

        await connection.SendAsync([video, copy, empty, project], first).WaitAsync(TestLimits.Hang);

        AssertHas(studio, video, empty, project);
        Assert.That(first.Reports.Last(), Is.EqualTo(new RemoteContentProgress(2_005_000, 2_005_000)), "a copy is the same contents");
        Assert.That(first.Reports.Select(report => report.Done), Is.Ordered);

        RemoteContentFile changed = CreateFile("project.bep", 6000, 3);
        RemoteContentNeeds needs = await connection.CheckAsync([video.Content, changed.Content, empty.Content]).WaitAsync(TestLimits.Hang);
        Assert.That(needs.Missing, Is.EqualTo(new long?[] { null, 6000, null }));
        var second = new Progress();
        await connection.SendAsync([video, empty, changed], second).WaitAsync(TestLimits.Hang);
        AssertHas(studio, changed);
        Assert.That(second.Reports.Last(), Is.EqualTo(new RemoteContentProgress(6000, 6000)));
        Assert.That(laptop.Connections, Is.EqualTo(1), "the connection is used again");

        // Nothing to send needs no direct connection either.
        await using RemoteComputerConnection other = await ConnectAsync(laptop, studio);
        await other.SendAsync([video, empty, changed]).WaitAsync(TestLimits.Hang);
        Assert.That(laptop.Connections, Is.EqualTo(1));
    }

    [Test]
    public async Task MoreFilesThanOneMessageHolds()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile[] files = [.. Enumerable.Range(0, RemoteContentList.MaxCount + 50).Select(i => CreateFile($"{i}", 40, i))];
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        await connection.SendAsync(files).WaitAsync(TestLimits.Hang);

        AssertHas(studio, files);
        Assert.That((await connection.CheckAsync([.. files.Select(file => file.Content)]).WaitAsync(TestLimits.Hang)).Missing, Is.All.Null);
    }

    [Test]
    public async Task AFileThatWasChangedDoesNotKeepTheNextMessageBack()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile[] files = [.. Enumerable.Range(0, RemoteContentList.MaxCount + 50).Select(i => CreateFile($"{i}", 40, i))];
        RemoteContentFile[] changed = [files[3], files[^2]];
        foreach (RemoteContentFile file in changed) File.Delete(file.Path);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        RemoteComputerException failure = await FailAsync(() => connection.SendAsync(files));

        Assert.That(failure.Error, Is.EqualTo(RemoteComputerError.ContentsChanged));
        Assert.That(failure.Contents, Is.EqualTo(changed.Select(file => file.Content.Sha256)));
        AssertHas(studio, [.. files.Except(changed)]);
    }

    // As when a firewall lets nobody connect to one of them.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task OneDirectionIsEnough(bool laptopCanDial, bool studioCanDial)
    {
        // short wait: nobody comes in the direction that is closed
        Computer laptop = await StartAsync("MacBook Air", laptopCanDial, listenTimeout: studioCanDial ? null : TimeSpan.FromMilliseconds(100));
        Computer studio = await StartAsync("Studio PC", studioCanDial);
        await LinkAsync(laptop, studio);
        RemoteContentFile video = CreateFile("video.mp4", 1_000_000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        await connection.SendAsync([video]).WaitAsync(TestLimits.Hang);

        AssertHas(studio, video);
    }

    [Test]
    public async Task WithoutADirectConnectionNothingIsSent()
    {
        // short wait: nobody comes
        Computer laptop = await StartAsync("MacBook Air", canDial: false, listenTimeout: TimeSpan.FromMilliseconds(100));
        Computer studio = await StartAsync("Studio PC", canDial: false);
        await LinkAsync(laptop, studio);
        RemoteContentFile video = CreateFile("video.mp4", 1000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        Assert.That((await FailAsync(() => connection.ReachAsync())).Error, Is.EqualTo(RemoteComputerError.NoDirectConnection));
        Assert.That((await FailAsync(() => connection.SendAsync([video]))).Error, Is.EqualTo(RemoteComputerError.NoDirectConnection));

        Assert.That(studio.Contents.GetMissing(video.Content), Is.EqualTo(1000));
        Assert.That(connection.Session.IsClosed, Is.False, "the rest still works over the relay");
        Assert.That(studio.Host.HasDirectConnections, Is.False);
    }

    private async Task<(Computer Laptop, Computer Studio)> StartTwoWithoutAddressesAsync(
        IRemotePeers? laptopPeers, IRemotePeers? studioPeers, TimeSpan? peersMemory = null)
    {
        // short wait: nobody comes
        Computer laptop = await StartAsync(
            "MacBook Air", canDial: false, listenTimeout: TimeSpan.FromMilliseconds(100), peers: laptopPeers, peersMemory: peersMemory);
        Computer studio = await StartAsync("Studio PC", canDial: false, peers: studioPeers);
        await LinkAsync(laptop, studio);
        return (laptop, studio);
    }

    // As behind the routers of two homes.
    [Test]
    public async Task TwoComputersWithoutAnAddressForEachOtherFindEachOther()
    {
        var (laptop, studio) = await StartTwoWithoutAddressesAsync(new Peers(), new Peers());
        RemoteContentFile video = CreateFile("video.mp4", 6_000_000), result = CreateFile("result.mp4", 1_000_000, 2);
        using IDisposable offer = studio.Host.OfferContents(laptop.Key, [result]);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        studio.Next = stream => new MeddlingStream(stream) { ReadUntil = 4_000_000 };

        await connection.SendAsync([video]).WaitAsync(TestLimits.Hang);
        var received = new RemoteContentFile(result.Content, Path.Combine(_directory, "received.mp4"));
        await connection.ReceiveAsync([received]).WaitAsync(TestLimits.Hang);

        AssertHas(studio, video);
        Assert.That(File.ReadAllBytes(received.Path), Is.EqualTo(File.ReadAllBytes(result.Path)));
        Assert.That(laptop.Connections, Is.EqualTo(2), "The first one was cut off.");
        Assert.That(await connection.ReachAsync(), Is.Null, "Nobody knows how fast the lines between the two are.");
    }

    // The ways that do not work take some seconds each.
    [Test]
    public async Task TheWayThatWorkedIsTriedFirstTheNextTime()
    {
        var peers = new Peers();
        var (laptop, studio) = await StartTwoWithoutAddressesAsync(peers, new Peers());
        Assert.That(laptop.Host.RecallWay(studio.Key), Is.Null);
        for (int i = 1; i <= 2; i++)
        {
            await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
            await connection.ReachAsync().WaitAsync(TestLimits.Hang);
            Assert.That(peers.Offers, Is.EqualTo(i));
            Assert.That(laptop.Host.RecallWay(studio.Key), Is.EqualTo(RemoteContentWay.Peers));
        }

        // It can come back in another network.
        await studio.Host.StopAsync();
        await WaitUntilAsync(() => laptop.Host.RecallWay(studio.Key) is null);
    }

    // They may work by then, as once the user has allowed Beutl in the firewall.
    [Test]
    public async Task TheFasterWaysAreTriedAgainAfterAWhile()
    {
        var (laptop, studio) = await StartTwoWithoutAddressesAsync(new Peers(), new Peers(), peersMemory: TimeSpan.Zero);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        await connection.ReachAsync().WaitAsync(TestLimits.Hang);

        Assert.That(laptop.Host.RecallWay(studio.Key), Is.Null);
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task BothHaveToLookForEachOther(bool laptopLooks, bool studioLooks)
    {
        var (laptop, studio) = await StartTwoWithoutAddressesAsync(laptopLooks ? new Peers() : null, studioLooks ? new Peers() : null);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        Assert.That((await FailAsync(() => connection.ReachAsync())).Error, Is.EqualTo(RemoteComputerError.NoDirectConnection));
    }

    [TestCase("nonsense", RemoteErrorCodes.NoDirectConnection)]
    [TestCase("offer, and much more", RemoteErrorCodes.InvalidParams)]
    public async Task AnOfferThatCannotBeIsRefused(string offer, int expected)
    {
        var (laptop, studio) = await StartTwoWithoutAddressesAsync(new Peers(), new Peers());
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        if (expected == RemoteErrorCodes.InvalidParams) offer = offer.PadRight(RemoteContentConnectParams.MaxOfferLength + 1);

        RemoteRpcException? refused = await Assert.ThrowsAsync<RemoteRpcException>(() => connection.Session.RequestAsync(
            RemoteContentMethods.Connect, RemoteJson.ToElement(new RemoteContentConnectParams(Offer: offer))).WaitAsync(TestLimits.Hang));

        Assert.That(refused!.Code, Is.EqualTo(expected));
    }

    [Test]
    public async Task TheDirectConnectionCanBeOpenedAhead()
    {
        var (laptop, studio) = await StartTwoAsync();
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        long? speed = await connection.ReachAsync().WaitAsync(TestLimits.Hang);

        Assert.That(speed, Is.Null.Or.Positive, "not every system knows how fast the loopback is");
        await connection.SendAsync([CreateFile("video.mp4", 1000)]).WaitAsync(TestLimits.Hang);
        Assert.That(laptop.Connections, Is.EqualTo(1));
    }

    // It must not go to sleep then.
    [Test]
    public async Task AComputerKnowsWhileOthersAreConnectedToItDirectly()
    {
        var (laptop, studio) = await StartTwoAsync();
        var told = new ConcurrentQueue<bool>();
        studio.Host.DirectConnectionsChanged += (_, _) => told.Enqueue(studio.Host.HasDirectConnections);
        Assert.That(studio.Host.HasDirectConnections, Is.False);

        await using (RemoteComputerConnection connection = await ConnectAsync(laptop, studio))
        {
            await connection.SendAsync([CreateFile("video.mp4", 1000)]).WaitAsync(TestLimits.Hang);
            Assert.That((studio.Host.HasDirectConnections, laptop.Host.HasDirectConnections), Is.EqualTo((true, false)));
            await WaitUntilAsync(() => told.Count == 1);
        }

        Assert.That(await TestLimits.UntilAsync(() => !studio.Host.HasDirectConnections && told.Count == 2), Is.True);
        Assert.That(told, Is.EqualTo(new[] { true, false }));
    }

    // What had been sent and did not arrive is sent again, and does not count twice.
    [Test]
    public async Task ADroppedConnectionGoesOnByItself([Values] bool there)
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile[] files = [CreateFile("project.bep", 3000, 1), CreateFile("video.mp4", 6_000_000, 2), CreateFile("sound.wav", 400_000, 3)];
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        if (there) studio.Next = stream => new MeddlingStream(stream) { ReadUntil = 4_000_000 };
        else laptop.Next = stream => new MeddlingStream(stream) { CutAfter = 4_000_000 };
        var progress = new Progress();

        await connection.SendAsync(files, progress).WaitAsync(TestLimits.Hang);

        AssertHas(studio, files);
        Assert.That(laptop.Connections, Is.EqualTo(2));
        Assert.That(progress.Reports.Select(report => report.Done), Is.Ordered);
        Assert.That(progress.Reports.Last(), Is.EqualTo(new RemoteContentProgress(6_403_000, 6_403_000)));
    }

    // As when this computer was asleep, or a cable was pulled.
    [Test]
    public async Task AConnectionThatOnlyTheOtherComputerKnowsHasEndedIsNotUsedAgain()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile video = CreateFile("video.mp4", 6_000_000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        laptop.Next = stream => new MeddlingStream(stream) { HidesEnd = true };
        studio.Next = stream => new MeddlingStream(stream) { ReadUntil = 2_000_000 };

        await connection.SendAsync([video]).WaitAsync(TestLimits.Hang);

        AssertHas(studio, video);
        Assert.That(laptop.Connections, Is.EqualTo(2));
    }

    [Test]
    public async Task ADroppedRelayDoesNotDisturbIt()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile[] files = [.. Enumerable.Range(0, 6).Select(i => CreateFile($"{i}.mp4", 2_000_000, i))];
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        var isDropping = RemotePair.NewSource<Task>();
        var progress = new Progress
        {
            Reported = report =>
            {
                if (report.Done > 3_000_000 && !isDropping.Task.IsCompleted) isDropping.TrySetResult(_relay.DropAllAsync());
            }
        };

        await connection.SendAsync(files, progress).WaitAsync(TestLimits.Hang);

        await (await isDropping.Task).WaitAsync(TestLimits.Hang);
        AssertHas(studio, files);
        Assert.That(laptop.Connections, Is.EqualTo(1));
        await connection.CheckAsync([files[0].Content]).WaitAsync(TestLimits.Hang);
    }

    [Test]
    public async Task ItGoesOnAfterTheOtherComputerWasRestarted()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile[] files = [.. Enumerable.Range(0, 6).Select(i => CreateFile($"{i}.mp4", 2_000_000, i))];
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        RemoteSession before = connection.Session;
        var isRestarting = RemotePair.NewSource<Task<Computer>>();
        var progress = new Progress
        {
            Reported = report =>
            {
                if (report.Done > 3_000_000 && !isRestarting.Task.IsCompleted) isRestarting.TrySetResult(Task.Run(RestartAsync));
            }
        };

        await connection.SendAsync(files, progress).WaitAsync(TestLimits.Hang);

        Computer restarted = await (await isRestarting.Task).WaitAsync(TestLimits.Hang);
        AssertHas(restarted, files);
        Assert.That(connection.Session, Is.Not.SameAs(before));

        async Task<Computer> RestartAsync()
        {
            await studio.Host.DisposeAsync();
            return await StartAsync("Studio PC");
        }
    }

    [Test]
    public async Task WhatIsAskedMeanwhileWaitsForTheNextSession()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile video = CreateFile("video.mp4", 1000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        await studio.Host.DisposeAsync();
        var isBeingMade = RemotePair.NewSource<bool>();
        using var goOn = new ManualResetEventSlim();
        await StartAsync("Studio PC", sessionInitialized: _ =>
        {
            isBeingMade.TrySetResult(true);
            goOn.Wait(TestLimits.Hang);
        });

        // There is another session, but the two computers have not agreed on what it supports.
        await isBeingMade.Task.WaitAsync(TestLimits.Hang);
        Task<RemoteContentNeeds> asking = connection.CheckAsync([video.Content]);
        goOn.Set();

        Assert.That((await asking.WaitAsync(TestLimits.Hang)).Missing, Is.EqualTo(new long?[] { 1000 }));
    }

    // What the applications of the two computers say to each other.
    [Test]
    public async Task AnAnswerThatWasLostInARestartIsAskedForAgain()
    {
        const string capability = "exports";
        var isAsked = RemotePair.NewSource<bool>();
        Computer laptop = await StartAsync("MacBook Air");
        Computer studio = await StartAsync("Studio PC", capabilities: capability, sessionInitialized: session =>
        {
            session.RequestHandler = async (_, _, _, cancellationToken) =>
            {
                isAsked.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null;
            };
            session.NotifyAs("exports/changed", "first");
        });
        await LinkAsync(laptop, studio);
        var news = new ConcurrentQueue<string>();
        await using RemoteComputerConnection connection = await laptop.Host.ConnectAsync(studio.Key, [capability, RemoteContentMethods.Capability],
            (_, method, parameters) => news.Enqueue($"{method} {parameters}")).WaitAsync(TestLimits.Hang);
        int renewals = 0;
        connection.Renewed += (_, _) => Interlocked.Increment(ref renewals);
        Task<string> asking = connection.RequestAsync<int, string>(capability, "exports/name", 5);
        await isAsked.Task.WaitAsync(TestLimits.Hang);
        await _relay.DropAllAsync();
        await connection.CheckAsync([]).WaitAsync(TestLimits.Hang);
        Assert.That(renewals, Is.Zero, "the session is the same");

        await studio.Host.DisposeAsync();
        await StartAsync("Studio PC", capabilities: capability, sessionInitialized: session =>
        {
            session.RequestHandler = (_, method, parameters, _) => Task.FromResult<JsonElement?>(RemoteJson.ToElement($"{method} {parameters}"));
            session.NotifyAs("exports/changed", "second");
        });

        Assert.That(await asking.WaitAsync(TestLimits.Hang), Is.EqualTo("exports/name 5"));
        await WaitUntilAsync(() => renewals == 1 && news.Count == 2);
        Assert.That(news, Is.EqualTo(new[] { "exports/changed first", "exports/changed second" }));
    }

    // The relay sees its old socket close only when the new one is there. So this computer does not see it leave, and
    // connects to nobody first.
    [Test]
    public async Task ItGoesOnAfterARestartThatTheRelayMissed()
    {
        Computer laptop = await StartAsync("MacBook Air", handshakeTimeout: TimeSpan.FromSeconds(1)), studio = await StartAsync("Studio PC");
        await LinkAsync(laptop, studio);
        RemoteContentFile video = CreateFile("video.mp4", 1000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        RemoteSession before = connection.Session;

        _relay.MissesClosedSockets = true;
        await studio.Host.DisposeAsync();
        await WaitUntilAsync(() => before.IsClosed && _relay.Lost > 0);
        await StartAsync("Studio PC");

        Assert.That((await connection.CheckAsync([video.Content]).WaitAsync(TestLimits.Hang)).Missing, Is.EqualTo(new long?[] { 1000 }));
        Assert.That(connection.Session, Is.Not.SameAs(before));
    }

    // It is not encrypted, so anyone on the way can have sent it.
    [Test]
    public async Task ARefusalAloneDoesNotEndTheConnection()
    {
        Computer laptop = await StartAsync("MacBook Air");
        using var identity = RemoteIdentity.Create();
        laptop.Store.Link(new RemoteTrustedDevice(identity.PublicKey.Value, "Studio PC", "Test OS", DateTimeOffset.UtcNow));
        RemoteTrust trust = RemoteTrust.Trusted;
        int refusals = 0;
        await using var host = new RemoteHost(identity, new RemoteHostOptions
        {
            Trust = _ =>
            {
                if (trust == RemoteTrust.Untrusted && ++refusals > 2) trust = RemoteTrust.Trusted;
                return trust;
            },
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = [RemoteComputerMethods.Capability],
            SessionInitialized = session => session.RequestHandler = (_, _, parameters, _) => Task.FromResult(parameters),
        });
        await using RemoteRelayClient first = await GoOnlineAsync();
        await using RemoteComputerConnection connection = await laptop.Host.ConnectAsync(identity.PublicKey, []).WaitAsync(TestLimits.Hang);

        trust = RemoteTrust.Untrusted;
        await _relay.DropAllAsync();
        await using RemoteRelayClient second = await GoOnlineAsync();

        await connection.Session.RequestAsync("echo", null).WaitAsync(TestLimits.Hang);
        Assert.That(refusals, Is.EqualTo(3));
        Assert.That(connection.LostReason, Is.Null);

        async Task<RemoteRelayClient> GoOnlineAsync()
        {
            var relay = new RemoteRelayClient(await _relay.ConnectAsync(RemoteRelayPeer.HostRole, identity.PublicKey, "Studio PC", "Test OS"));
            relay.TransportOpened += transport => _ = host.AcceptAsync(transport);
            _ = relay.Start();
            await WaitUntilAsync(() => laptop.Host.OnlinePeers.Any(peer => peer.Key == identity.PublicKey.Value));
            return relay;
        }
    }

    // As when the other computer could not tell this one that its user has ended the link.
    [Test]
    public async Task ALinkThatIsGoneThereIsNoticed()
    {
        var (laptop, studio) = await StartTwoAsync();
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        var lost = RemotePair.NewSource<bool>();
        connection.Lost += (_, _) => lost.TrySetResult(true);

        studio.Store.Unlink(laptop.Key.Value, tell: false);
        await studio.Host.DisposeAsync();
        await StartAsync("Studio PC");

        await lost.Task.WaitAsync(TestLimits.Hang);
        Assert.That(connection.LostReason, Is.EqualTo(RemoteComputerError.NotLinked));
    }

    [Test]
    public async Task EndingTheLinkEndsWhatIsBeingSent([Values] bool there)
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile[] files = [.. Enumerable.Range(0, 40).Select(i => CreateFile($"{i}.mp4", 300_000, i))];
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        RemoteSession session = connection.Session;
        var unlinking = RemotePair.NewSource<Task>();
        var lost = RemotePair.NewSource<bool>();
        connection.Lost += (_, _) => lost.TrySetResult(true);
        var progress = new Progress
        {
            Reported = report =>
            {
                if (report.Done < 1_000_000 || unlinking.Task.IsCompleted) return;
                unlinking.TrySetResult(Task.Run(() => there ? studio.Host.UnlinkAsync(laptop.Key) : laptop.Host.UnlinkAsync(studio.Key)));
                // Nothing more is sent until then, so the transfer cannot be faster.
                SpinWait.SpinUntil(() => session.IsClosed, TestLimits.Hang);
            }
        };

        RemoteComputerException failure = await FailAsync(() => connection.SendAsync(files, progress));

        await (await unlinking.Task).WaitAsync(TestLimits.Hang);
        Assert.That(failure.Error, Is.EqualTo(RemoteComputerError.NotLinked));
        Assert.That(await lost.Task.WaitAsync(TestLimits.Hang), Is.True);
        Assert.That(connection.LostReason, Is.EqualTo(RemoteComputerError.NotLinked));
        Assert.That((await FailAsync(() => connection.CheckAsync([files[0].Content]))).Error, Is.EqualTo(RemoteComputerError.NotLinked));
    }

    // The connection would wait for a computer that is turned off to come back.
    [Test]
    public async Task EndingTheLinkHereNeedsNoAnswer()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile video = CreateFile("video.mp4", 1000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        await studio.Host.StopAsync();
        Task<RemoteContentNeeds> asking = connection.CheckAsync([video.Content]);

        await laptop.Host.UnlinkAsync(studio.Key).WaitAsync(TestLimits.Hang);

        Assert.That(connection.LostReason, Is.EqualTo(RemoteComputerError.NotLinked));
        Assert.That((await FailAsync(() => asking)).Error, Is.EqualTo(RemoteComputerError.NotLinked));
    }

    // Also when the other computer would go on using it.
    [Test]
    public async Task TheDirectConnectionEndsWithTheLink()
    {
        var (laptop, studio) = await StartTwoAsync();
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        RemoteContentConnectResult agreed = await connection.Session.RequestAsync<RemoteContentConnectParams, RemoteContentConnectResult>(
            RemoteContentMethods.Connect, new()).WaitAsync(TestLimits.Hang);
        var secret = new RemoteContentSecret(Base64Url.DecodeFromChars(agreed.Id), Base64Url.DecodeFromChars(agreed.Secret));
        var route = new RemoteContentRoute { OnlyAddress = IPAddress.Loopback, DialTimeout = TestLimits.Hang };
        await using RemoteContentStream? direct = await route.DialAsync(agreed.Addresses!, agreed.Port, secret, isHost: false, default);
        Assert.That(direct, Is.Not.Null);

        await studio.Host.UnlinkAsync(laptop.Key).WaitAsync(TestLimits.Hang);

        Assert.That(await direct!.ReceiveAsync(default).AsTask().WaitAsync(TestLimits.Hang), Is.Null);
    }

    [Test]
    public async Task OnlyALinkedComputerThatIsOnlineIsConnected()
    {
        Computer laptop = await StartAsync("MacBook Air"), studio = await StartAsync("Studio PC");
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 1);

        Assert.That((await FailAsync(() => ConnectAsync(laptop, studio))).Error, Is.EqualTo(RemoteComputerError.NotLinked));

        await LinkAsync(laptop, studio);
        await studio.Host.StopAsync();
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 0);
        Assert.That((await FailAsync(() => ConnectAsync(laptop, studio))).Error, Is.EqualTo(RemoteComputerError.Offline));
    }

    [TestCase(RemoteTrust.ControlOff, false, RemoteComputerError.Offline)] // it is about to stop
    [TestCase(RemoteTrust.Untrusted, false, RemoteComputerError.NotLinked)]
    [TestCase(RemoteTrust.ApprovalRequired, false, RemoteComputerError.NotLinked)] // it takes this computer for a phone
    [TestCase(RemoteTrust.Trusted, true, RemoteComputerError.Unsupported)]
    public async Task WhyTheOtherComputerCannotBeUsedIsTold(RemoteTrust trust, bool isNewer, RemoteComputerError expected)
    {
        Computer laptop = await StartAsync("MacBook Air");
        using var identity = RemoteIdentity.Create();
        laptop.Store.Link(new RemoteTrustedDevice(identity.PublicKey.Value, "Studio PC", "Test OS", DateTimeOffset.UtcNow));
        await using var host = new RemoteHost(identity, new RemoteHostOptions
        {
            Trust = _ => trust,
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = [RemoteComputerMethods.Capability],
            ProtocolVersion = isNewer ? 100 : RemoteProtocol.ProtocolVersion,
            MinProtocolVersion = isNewer ? 100 : RemoteProtocol.MinimumProtocolVersion,
        });
        await using var relay = new RemoteRelayClient(await _relay.ConnectAsync(RemoteRelayPeer.HostRole, identity.PublicKey, "Studio PC", "Test OS"));
        relay.TransportOpened += transport => _ = host.AcceptAsync(transport);
        _ = relay.Start();
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 1);

        Assert.That((await FailAsync(() => laptop.Host.ConnectAsync(identity.PublicKey, []))).Error, Is.EqualTo(expected));
    }

    [Test]
    public async Task AnOlderBeutlTakesNoContents()
    {
        Computer laptop = await StartAsync("MacBook Air"), studio = await StartAsync("Studio PC", takesContents: false);
        await LinkAsync(laptop, studio);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        Assert.That((await FailAsync(() => connection.SendAsync([CreateFile("video.mp4", 1000)]))).Error, Is.EqualTo(RemoteComputerError.Unsupported));
        Assert.That((await FailAsync(() => connection.RequestAsync("exports", "exports/remove", 1))).Error, Is.EqualTo(RemoteComputerError.Unsupported));
    }

    [Test]
    public async Task WithoutRoomNothingIsSent()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile[] files = [CreateFile("a.mp4", 700_000, 1), CreateFile("b.mp4", 500_000, 2)];
        // A part of the drive always stays free.
        const long reserved = 1024 * 1024 * 1024;
        studio.Contents.FreeSpace = reserved + 1_000_000;
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        Assert.That((await connection.CheckAsync([]).WaitAsync(TestLimits.Hang)).FreeSpace, Is.EqualTo(1_000_000));

        RemoteComputerException failure = await FailAsync(() => connection.SendAsync(files));

        Assert.That(failure.Error, Is.EqualTo(RemoteComputerError.StorageFull));
        Assert.That(failure.Shortage, Is.EqualTo(new RemoteStorageShortage(1_200_000, 1_000_000)));
        Assert.That(laptop.Connections, Is.Zero);
        await connection.SendAsync([files[0]]).WaitAsync(TestLimits.Hang);
    }

    [Test]
    public async Task RoomThatGoesMeanwhileIsToldToo()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile video = CreateFile("video.mp4", 700_000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        // Once the other computer has said that there is room.
        laptop.Next = stream =>
        {
            studio.Contents.FreeSpace = 0;
            return stream;
        };

        RemoteComputerException failure = await FailAsync(() => connection.SendAsync([video]));

        Assert.That(failure.Error, Is.EqualTo(RemoteComputerError.StorageFull));
        Assert.That(failure.Shortage, Is.EqualTo(new RemoteStorageShortage(700_000, 0)));
    }

    [Test]
    public async Task AFileThatWasChangedIsToldAndTheOthersArrive()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile project = CreateFile("project.bep", 5000, 1), video = CreateFile("video.mp4", 900_000, 2), sound = CreateFile("sound.wav", 1000, 3);
        File.WriteAllBytes(video.Path, new byte[900_000]);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);

        RemoteComputerException failure = await FailAsync(() => connection.SendAsync([project, video, sound]));

        Assert.That(failure.Error, Is.EqualTo(RemoteComputerError.ContentsChanged));
        Assert.That(failure.Contents, Is.EqualTo(new[] { video.Content.Sha256 }));
        AssertHas(studio, project, sound);
    }

    [Test]
    public async Task WhatWasDamagedThereIsSentAgain()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile video = CreateFile("video.mp4", 900_000);
        byte[] damaged = File.ReadAllBytes(video.Path)[..800_000];
        damaged[5] ^= 1;
        Directory.CreateDirectory(Path.GetDirectoryName(studio.Contents.GetPath(video.Content))!);
        File.WriteAllBytes(RemotePartialContent.GetPath(studio.Contents.GetPath(video.Content), video.Content), damaged);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        var progress = new Progress();

        await connection.SendAsync([video], progress).WaitAsync(TestLimits.Hang);

        AssertHas(studio, video);
        Assert.That(progress.Reports.Last(), Is.EqualTo(new RemoteContentProgress(100_000, 100_000)));
    }

    [Test]
    public async Task ItGetsWhatTheOtherComputerOffers()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile result = CreateFile("result.mp4", 5_000_000);
        RemoteContentFile target = result with { Path = Path.Combine(_directory, "Movies", "trip.mp4") };
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        Assert.That((await FailAsync(() => connection.ReceiveAsync([target]))).Error, Is.EqualTo(RemoteComputerError.ContentsChanged));

        var progress = new Progress();
        studio.Next = stream => new MeddlingStream(stream) { CutAfter = 3_000_000 };
        await using RemoteComputerConnection another = await ConnectAsync(laptop, studio);
        // A part of it is there from before, and damaged.
        File.WriteAllBytes(RemotePartialContent.GetPath(target.Path, target.Content), new byte[1_000_000]);
        using (studio.Host.OfferContents(laptop.Key, [result]))
            await another.ReceiveAsync([target], progress).WaitAsync(TestLimits.Hang);

        Assert.That(File.ReadAllBytes(target.Path).AsSpan().SequenceEqual(File.ReadAllBytes(result.Path)), Is.True);
        Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(target.Path)!), Is.EqualTo(new[] { target.Path }));
        Assert.That(progress.Reports.Select(report => report.Done), Is.Ordered);
        Assert.That(progress.Reports.Last(), Is.EqualTo(new RemoteContentProgress(5_000_000, 5_000_000)));
        File.Delete(target.Path);
        Assert.That((await FailAsync(() => another.ReceiveAsync([target]))).Error, Is.EqualTo(RemoteComputerError.ContentsChanged), "it is not offered any more");
    }

    // Another linked computer gets nothing, even when it knows the hash.
    [Test]
    public async Task OnlyTheComputerThatAnOfferIsForGetsIt()
    {
        var (laptop, studio) = await StartTwoAsync();
        Computer living = await StartAsync("Living room PC");
        await LinkAsync(living, studio);
        RemoteContentFile result = CreateFile("result.mp4", 1000);
        RemoteContentFile target = result with { Path = Path.Combine(_directory, "Movies", "trip.mp4") };
        await using RemoteComputerConnection own = await ConnectAsync(laptop, studio), foreign = await ConnectAsync(living, studio);
        using IDisposable offer = studio.Host.OfferContents(laptop.Key, [result]);

        Assert.That((await FailAsync(() => foreign.ReceiveAsync([target]))).Error, Is.EqualTo(RemoteComputerError.ContentsChanged));
        Assert.That(File.Exists(target.Path), Is.False);

        await own.ReceiveAsync([target]).WaitAsync(TestLimits.Hang);
        Assert.That(File.ReadAllBytes(target.Path), Is.EqualTo(File.ReadAllBytes(result.Path)));
    }

    // As when Beutl closes, or its user signs out.
    [Test]
    public async Task NothingIsWrittenAnyMoreOnceTheHostHasStopped()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile result = CreateFile("result.mp4", 5_000_000);
        RemoteContentFile target = result with { Path = Path.Combine(_directory, "Movies", "trip.mp4") };
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        laptop.Next = stream => new MeddlingStream(stream) { StallAfter = 2_000_000 };
        var isArriving = RemotePair.NewSource<bool>();
        var progress = new Progress { Reported = _ => isArriving.TrySetResult(true) };
        using IDisposable offer = studio.Host.OfferContents(laptop.Key, [result]);
        Task receiving = connection.ReceiveAsync([target], progress);
        await isArriving.Task.WaitAsync(TestLimits.Hang);

        await laptop.Host.StopAsync().WaitAsync(TestLimits.Hang);

        using (File.Open(RemotePartialContent.GetPath(target.Path, target.Content), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Nobody else has it open.
        }
        Assert.That((await FailAsync(() => receiving)).Error, Is.EqualTo(RemoteComputerError.Offline));
        Assert.That(connection.LostReason, Is.EqualTo(RemoteComputerError.Offline));
        Assert.That(connection.Session.IsClosed, Is.True, "what was asked on it has failed");
    }

    [Test]
    public async Task CancellingStopsAtOnceAndTheRestComesTheNextTime()
    {
        var (laptop, studio) = await StartTwoAsync();
        RemoteContentFile video = CreateFile("video.mp4", 20_000_000);
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        using var cancel = new CancellationTokenSource();
        var progress = new Progress
        {
            Reported = report =>
            {
                if (report.Done > 2_000_000) cancel.Cancel();
            }
        };

        await Assert.CatchAsync<OperationCanceledException>(() => connection.SendAsync([video], progress, cancel.Token).WaitAsync(TestLimits.Hang));

        await connection.SendAsync([video]).WaitAsync(TestLimits.Hang);
        AssertHas(studio, video);
    }

    [TestCase("../../../../../../../../../../../../../../../../../../etc/passwd0", 1)]
    [TestCase("short", 1)]
    [TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", RemoteContentList.MaxCount + 1)]
    public async Task WhatIsNoListOfContentsIsRefused(string sha256, int count)
    {
        var (laptop, studio) = await StartTwoAsync();
        await using RemoteComputerConnection connection = await ConnectAsync(laptop, studio);
        JsonElement asked = RemoteJson.ToElement(new RemoteContentList([.. Enumerable.Repeat(new RemoteContent(sha256, 1), count)]));

        RemoteRpcException? refused = await Assert.ThrowsAsync<RemoteRpcException>(
            () => connection.Session.RequestAsync(RemoteContentMethods.Check, asked).WaitAsync(TestLimits.Hang));

        Assert.That(refused!.Code, Is.EqualTo(RemoteErrorCodes.InvalidParams));
    }

    [Test]
    public async Task OnlyALinkedComputerSendsContents([Values] bool isPhone)
    {
        Computer studio = await StartAsync("Studio PC");
        using var other = RemoteIdentity.Create();
        // A computer without a link gets a session too, to ask for one.
        if (isPhone) studio.Store.Trust(new RemoteTrustedDevice(other.PublicKey.Value, "iPhone", "iOS", DateTimeOffset.UtcNow));
        await studio.Host.SetControlAllowedAsync(true);
        await using var relay = new RemoteRelayClient(await _relay.ConnectAsync(isPhone ? "client" : RemoteRelayPeer.HostRole, other.PublicKey, "Other"));
        _ = relay.Start();
        await WaitUntilAsync(() => relay.Peers.Any(peer => peer.Key == studio.Key.Value)
            && studio.Host.OnlinePeers.Any(peer => peer.Key == other.PublicKey.Value));
        await using var client = new RemoteClient(other, studio.Key, new RemoteClientOptions
        {
            Info = new RemotePeerInfo("Beutl", "1.0"),
            Capabilities = [RemoteComputerMethods.Capability, RemoteComputerMethods.LinkCapability, RemoteContentMethods.Capability],
        });

        RemoteSession session = (await client.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(TestLimits.Hang)).Session;

        Assert.That(session.Capabilities, Is.EqualTo(isPhone ? [] : new[] { RemoteComputerMethods.LinkCapability }));
        JsonElement asked = RemoteJson.ToElement(new RemoteContentList([]));
        RemoteRpcException? refused = await Assert.ThrowsAsync<RemoteRpcException>(
            () => session.RequestAsync(RemoteContentMethods.Check, asked).WaitAsync(TestLimits.Hang));
        Assert.That(refused!.Code, Is.EqualTo(RemoteErrorCodes.CapabilityNotNegotiated));
    }
}
