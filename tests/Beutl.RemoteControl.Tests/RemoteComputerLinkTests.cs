using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// Two computers of one account find each other on the relay, and are linked once the users of both have compared a code.
public sealed class RemoteComputerLinkTests
{
    private static readonly TimeSpan s_timeout = RemotePair.Timeout;
    private string _directory = null!;
    private FakeRelay _relay = null!;
    private readonly List<Computer> _computers = [];

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-tests", Guid.NewGuid().ToString("N"));
        _relay = new FakeRelay();
    }

    [TearDown]
    public async Task TearDown()
    {
        foreach (Computer computer in _computers) await computer.Host.DisposeAsync();
        _computers.Clear();
        await _relay.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private sealed class Computer
    {
        public required string Name { get; init; }
        public required RemoteDeviceStore Store { get; init; }
        public required RemoteDesktopHost Host { get; init; }

        // The sessions that reached the application.
        public ConcurrentQueue<RemoteSession> Sessions { get; } = new();

        // The codes that were shown while this computer asked.
        public ConcurrentQueue<string> Codes { get; } = new();

        // Its user confirms each code of a computer that allowed the link. Off when the test does that.
        public bool ConfirmsCodes { get; set; } = true;

        public RemotePublicKey Key => Host.PublicKey!;

        public Task<RemoteLinkResult> AskAsync(Computer other, CancellationToken cancellationToken = default)
            => Host.LinkAsync(other.Key, other.Name, "Test OS", new RemoteComputerLinkParams(Name, "Test OS"), Codes.Enqueue,
                cancellationToken);

        public async Task<RemoteLinkRequest> NextRequestAsync(RemoteLinkStep step = RemoteLinkStep.Allow)
        {
            RemoteLinkRequest? request = null;
            await WaitUntilAsync(() => (request = Host.LinkRequests.SingleOrDefault(r => r.Step == step)) is not null);
            return request!;
        }
    }

    // A computer that is online. folder keeps its key and its links, so the same one is the same computer again.
    private async Task<Computer> StartAsync(string name, bool allowPhones = false, int maxPending = 8, string? folder = null,
        Func<bool>? isCutOff = null, TimeSpan? peerTimeout = null)
    {
        Computer computer = null!;
        var store = new RemoteDeviceStore(Path.Combine(_directory, folder ?? name));
        computer = new Computer
        {
            Name = name,
            Store = store,
            Host = new RemoteDesktopHost(store, new RemoteDesktopHostOptions
            {
                ConnectRelay = (key, _) => isCutOff?.Invoke() == true
                    ? throw new IOException("This computer is cut off.")
                    : _relay.ConnectAsync(RemoteRelayPeer.HostRole, key, name, "Test OS"),
                Info = new RemotePeerInfo("Beutl", "test"),
                Capabilities = ["echo"],
                ComputerCapabilities = ["computers.echo"],
                SessionInitialized = session =>
                {
                    computer.Sessions.Enqueue(session);
                    session.RequestHandler = (_, _, parameters, _) => Task.FromResult(parameters);
                },
                MinRetryDelay = TimeSpan.FromMilliseconds(20),
                MaxRetryDelay = TimeSpan.FromMilliseconds(100),
                MaxPendingApprovals = maxPending,
                PeerTimeout = peerTimeout ?? s_timeout,
            }),
        };
        _computers.Add(computer);
        computer.Host.LinkRequestsChanged += (_, _) =>
        {
            if (computer.ConfirmsCodes && computer.Host.LinkRequests.FirstOrDefault(r => r.Step == RemoteLinkStep.Confirm) is { } confirm)
                computer.Host.AllowLink(confirm);
        };
        computer.Host.Start(allowPhones);
        await WaitUntilAsync(() => computer.Host.Status == RemoteRelayStatus.Online);
        return computer;
    }

    private async Task<(Computer Laptop, Computer Studio)> StartTwoAsync()
    {
        Computer laptop = await StartAsync("MacBook Air");
        Computer studio = await StartAsync("Studio PC");
        await SeeEachOtherAsync(laptop, studio);
        return (laptop, studio);
    }

    private static Task SeeEachOtherAsync(Computer first, Computer second)
        => WaitUntilAsync(() => first.Host.OnlinePeers.Any(peer => peer.Key == second.Key.Value)
            && second.Host.OnlinePeers.Any(peer => peer.Key == first.Key.Value));

    private static async Task WaitUntilAsync(Func<bool> condition)
        => Assert.That(await TestLimits.UntilAsync(condition), Is.True, "Timed out waiting for the condition.");

    private async Task<(Computer Laptop, Computer Studio)> StartLinkedAsync()
    {
        var (laptop, studio) = await StartTwoAsync();
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        Assert.That(studio.Host.AllowLink(await studio.NextRequestAsync()), Is.True);
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        return (laptop, studio);
    }

    // Any device of the account that connects as a computer, with the frames in the test's hands.
    private Task<(RemoteRelayClient Relay, RemoteClient Client)> ConnectStrangerAsync(RemoteIdentity identity,
        Computer computer, params string[] capabilities)
        => ConnectDeviceAsync(RemoteRelayPeer.HostRole, identity, computer, capabilities);

    private async Task<(RemoteRelayClient Relay, RemoteClient Client)> ConnectDeviceAsync(string role, RemoteIdentity identity,
        Computer computer, string[] capabilities)
    {
        var relay = new RemoteRelayClient(await _relay.ConnectAsync(role, identity.PublicKey, "Stranger", "Test OS"));
        _ = relay.Start();
        await WaitUntilAsync(() => relay.Peers.Any(peer => peer.Key == computer.Key.Value));
        return (relay, new RemoteClient(identity, computer.Key, new RemoteClientOptions
        {
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = capabilities,
        }));
    }

    [Test]
    public async Task TheUsersOfBothComputersMakeTheLink()
    {
        var (laptop, studio) = await StartTwoAsync();
        laptop.ConfirmsCodes = false;

        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        RemoteLinkRequest question = await studio.NextRequestAsync();
        Assert.That(question.Key, Is.EqualTo(laptop.Key));
        Assert.That((question.Name, question.Platform), Is.EqualTo(("MacBook Air", "Test OS")));
        Assert.That(laptop.Codes, Is.EqualTo(new[] { question.Code }), "both screens show the same code");
        Assert.That(laptop.Host.LinkRequests, Is.Empty, "the computer that asked waits for the answer");
        Assert.That(laptop.Store.Computers.Concat(studio.Store.Computers), Is.Empty);

        Assert.That(studio.Host.AllowLink(question), Is.True);

        RemoteLinkRequest confirm = await laptop.NextRequestAsync(RemoteLinkStep.Confirm);
        Assert.That(confirm, Is.EqualTo(new RemoteLinkRequest(studio.Key, "Studio PC", "Test OS", question.Code, RemoteLinkStep.Confirm)));
        Assert.That(laptop.Store.Computers, Is.Empty, "anyone on the way could have given the answer");
        Assert.That(link.IsCompleted, Is.False);
        RemoteLinkRequest shown = studio.Host.LinkRequests.Single();
        Assert.That(shown, Is.EqualTo(question with { Step = RemoteLinkStep.Allowed }), "the code stays in view to be compared");
        Assert.That(studio.Host.AllowLink(shown), Is.False);

        Assert.That(laptop.Host.AllowLink(confirm), Is.True);

        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        await WaitUntilAsync(() => studio.Host.LinkRequests.Count == 0);
        Assert.That(laptop.Host.LinkRequests, Is.Empty);
        Assert.That(laptop.Store.Computers.Select(c => (c.Key, c.Name)), Is.EqualTo(new[] { (studio.Key.Value, "Studio PC") }));
        Assert.That(studio.Store.Computers.Select(c => (c.Key, c.Name)), Is.EqualTo(new[] { (laptop.Key.Value, "MacBook Air") }));
        Assert.That(laptop.Store.UnlinkedComputers, Is.Empty);
        Assert.That(new RemoteDeviceStore(Path.Combine(_directory, "Studio PC")).IsLinked(laptop.Key), Is.True, "the link is saved");
        Assert.That(studio.Store.Devices, Is.Empty, "a computer is not listed as an approved phone");
    }

    [Test]
    public async Task ACodeThatIsNotConfirmedEndsWhatTheOtherUserAllowed([Values] bool isCancelled)
    {
        var (laptop, studio) = await StartTwoAsync();
        laptop.ConfirmsCodes = false;
        using var cancellation = new CancellationTokenSource();
        Task<RemoteLinkResult> link = laptop.AskAsync(studio, cancellation.Token);
        studio.Host.AllowLink(await studio.NextRequestAsync());
        RemoteLinkRequest confirm = await laptop.NextRequestAsync(RemoteLinkStep.Confirm);
        Assert.That(new RemoteDeviceStore(Path.Combine(_directory, "MacBook Air")).UnlinkedComputers,
            Is.EqualTo(new[] { studio.Key.Value }), "the other computer is told even if Beutl is closed now");

        if (isCancelled)
        {
            await cancellation.CancelAsync();
            Assert.That(async () => await link.WaitAsync(s_timeout), Throws.InstanceOf<OperationCanceledException>());
        }
        else
        {
            laptop.Host.DenyLink(confirm);
            Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Unreachable));
        }
        Assert.That(laptop.Host.AllowLink(confirm), Is.False);
        // Telling the other computer ends every session with it, so a new question waits for that.
        Task<RemoteLinkResult> again = laptop.AskAsync(studio);
        RemoteLinkRequest question = await studio.NextRequestAsync();
        Assert.That(laptop.Store.Computers.Concat(studio.Store.Computers), Is.Empty);

        studio.Host.AllowLink(question);
        laptop.Host.AllowLink(await laptop.NextRequestAsync(RemoteLinkStep.Confirm));
        Assert.That(await again.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Store.IsLinked(studio.Key) && studio.Store.IsLinked(laptop.Key), Is.True);
        Assert.That(laptop.Store.UnlinkedComputers, Is.Empty);
    }

    [Test]
    public async Task AnAnswerForAComputerThatIsGoneMakesNoLink()
    {
        bool crashed = false;
        Computer laptop = await StartAsync("MacBook Air", isCutOff: () => crashed);
        Computer studio = await StartAsync("Studio PC");
        await SeeEachOtherAsync(laptop, studio);
        using var cancellation = new CancellationTokenSource();
        Task<RemoteLinkResult> link = laptop.AskAsync(studio, cancellation.Token);
        RemoteLinkRequest question = await studio.NextRequestAsync();

        crashed = true;
        await _relay.DropAllAsync();
        Assert.That(studio.Host.AllowLink(question), Is.True);
        Computer restarted = await StartAsync("MacBook Air");

        await WaitUntilAsync(() => studio.Store.Computers.Count == 0 && restarted.Store.UnlinkedComputers.Count == 0);
        Assert.That(restarted.Store.Computers, Is.Empty);
        await cancellation.CancelAsync();
        Assert.That(async () => await link.WaitAsync(s_timeout), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task NobodyIsAskedWhenItCannotBeRemembered()
    {
        var (laptop, studio) = await StartTwoAsync();
        // A folder where state.json belongs makes saving fail.
        Directory.CreateDirectory(Path.Combine(_directory, "MacBook Air", "state.json"));

        Assert.That(async () => await laptop.AskAsync(studio).WaitAsync(s_timeout),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());

        Assert.That(studio.Host.LinkRequests, Is.Empty);
    }

    [Test]
    public async Task ACodeThatTheOtherComputerNoLongerShowsCannotBeConfirmed()
    {
        var (laptop, studio) = await StartTwoAsync();
        laptop.ConfirmsCodes = false;
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        studio.Host.AllowLink(await studio.NextRequestAsync());
        RemoteLinkRequest confirm = await laptop.NextRequestAsync(RemoteLinkStep.Confirm);

        // The other user takes it back.
        await studio.Host.UnlinkAsync(laptop.Key);

        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Unreachable));
        Assert.That(laptop.Host.AllowLink(confirm), Is.False);
        Assert.That(laptop.Host.LinkRequests, Is.Empty);
        Assert.That(laptop.Store.Computers.Concat(studio.Store.Computers), Is.Empty);
        await WaitUntilAsync(() => !laptop.Store.UnlinkedComputers.Concat(studio.Store.UnlinkedComputers).Any());
    }

    [Test]
    public async Task TheOtherComputerIsToldNothingWhileTheUserComparesTheCode()
    {
        var (laptop, studio) = await StartTwoAsync();
        laptop.ConfirmsCodes = false;
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        studio.Host.AllowLink(await studio.NextRequestAsync());
        RemoteLinkRequest confirm = await laptop.NextRequestAsync(RemoteLinkStep.Confirm);

        // The devices on the relay change, which is when computers are told that there is no link. The list with the
        // fourth computer is only read once the one with the third has been dealt with.
        await StartAsync("Another PC");
        await StartAsync("A fourth PC");
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 3);
        Assert.That(laptop.Host.IsTelling, Is.False);

        laptop.Host.AllowLink(confirm);
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Store.IsLinked(studio.Key) && studio.Store.IsLinked(laptop.Key), Is.True);
    }

    [Test]
    public async Task AComputerThatLostTheLinkAsksAnew()
    {
        var (laptop, studio) = await StartLinkedAsync();
        // As after another account was signed in for a while.
        laptop.Store.Unlink(studio.Key.Value, tell: false);

        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        RemoteLinkRequest question = await studio.NextRequestAsync();

        Assert.That(laptop.Codes.Last(), Is.EqualTo(question.Code), "its user has something to compare the code with");
        studio.Host.AllowLink(question);
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));

        // The other way round, this computer's user has compared a code of that computer already.
        studio.Store.Unlink(laptop.Key.Value, tell: false);
        laptop.ConfirmsCodes = false;
        link = laptop.AskAsync(studio);
        studio.Host.AllowLink(await studio.NextRequestAsync());
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Store.IsLinked(studio.Key) && studio.Store.IsLinked(laptop.Key), Is.True);
    }

    [Test]
    public async Task AComputerThatIsNotLinkedCanOnlyAsk()
    {
        Computer studio = await StartAsync("Studio PC", allowPhones: true);
        using var identity = RemoteIdentity.Create();
        var (relay, client) = await ConnectStrangerAsync(identity, studio,
            "echo", RemoteComputerMethods.Capability, RemoteComputerMethods.LinkCapability);
        await using (relay)
        await using (client)
        {
            RemoteSession session = (await client.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;

            Assert.That(session.Capabilities, Is.EqualTo(new[] { RemoteComputerMethods.LinkCapability }));
            Assert.That(studio.Sessions, Is.Empty, "the application does not see the session");
            var echo = await Assert.ThrowsAsync<RemoteRpcException>(() => session.RequestAsync("echo", null).WaitAsync(s_timeout));
            Assert.That(echo!.Code, Is.EqualTo(RemoteErrorCodes.MethodNotFound));
            var unlink = await Assert.ThrowsAsync<RemoteRpcException>(
                () => session.RequestAsync(RemoteComputerMethods.Unlink, null).WaitAsync(s_timeout));
            Assert.That(unlink!.Code, Is.EqualTo(RemoteErrorCodes.CapabilityNotNegotiated));
            var malformed = await Assert.ThrowsAsync<RemoteRpcException>(
                () => session.RequestAsync(RemoteComputerMethods.Link, null).WaitAsync(s_timeout));
            Assert.That(malformed!.Code, Is.EqualTo(RemoteErrorCodes.InvalidParams));
            Assert.That(studio.Host.PendingApprovals, Is.Empty, "a computer is not asked about as a phone");
        }
    }

    [Test]
    public async Task ALinkedComputerGetsASessionLikeAnApprovedPhone()
    {
        Computer studio = await StartAsync("Studio PC");
        using var identity = RemoteIdentity.Create();
        studio.Store.Link(new RemoteTrustedDevice(identity.PublicKey.Value, "Linked", "Test OS", DateTimeOffset.UtcNow));
        var (relay, client) = await ConnectStrangerAsync(identity, studio, "echo", "computers.echo", RemoteComputerMethods.Capability);
        await using (relay)
        await using (client)
        {
            RemoteSession session = (await client.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;

            Assert.That(session.Capabilities, Is.EquivalentTo(new[] { "echo", "computers.echo", RemoteComputerMethods.Capability }));
            Assert.That(studio.Sessions, Has.Count.EqualTo(1));
            Assert.That((await session.RequestAsync("echo", JsonSerializer.SerializeToElement(5)).WaitAsync(s_timeout)).GetInt32(),
                Is.EqualTo(5), "the application answers its own methods");
        }
    }

    [Test]
    public async Task AnApprovedPhoneIsNotOfferedWhatComputersUse()
    {
        Computer studio = await StartAsync("Studio PC", allowPhones: true);
        using var phone = RemoteIdentity.Create();
        studio.Store.Trust(new RemoteTrustedDevice(phone.PublicKey.Value, "iPhone", "iOS", DateTimeOffset.UtcNow));
        var (relay, client) = await ConnectDeviceAsync("client", phone, studio,
            ["echo", "computers.echo", RemoteComputerMethods.Capability, RemoteComputerMethods.LinkCapability]);
        await using (relay)
        await using (client)
        {
            RemoteSession session = (await client.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;
            Assert.That(session.Capabilities, Is.EqualTo(new[] { "echo" }));
        }
    }

    [Test]
    public async Task ADeniedComputerMayAskAgain()
    {
        var (laptop, studio) = await StartTwoAsync();
        Task<RemoteLinkResult> first = laptop.AskAsync(studio);
        studio.Host.DenyLink(await studio.NextRequestAsync());

        Assert.That(await first.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Denied));
        Assert.That(laptop.Store.Computers.Concat(studio.Store.Computers), Is.Empty);

        Task<RemoteLinkResult> second = laptop.AskAsync(studio);
        studio.Host.AllowLink(await studio.NextRequestAsync());
        Assert.That(await second.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Codes, Has.Count.EqualTo(2).And.Unique, "each question has its own code");
    }

    [Test]
    public async Task CancellingTakesTheQuestionBack()
    {
        var (laptop, studio) = await StartTwoAsync();
        using var cancellation = new CancellationTokenSource();
        Task<RemoteLinkResult> link = laptop.AskAsync(studio, cancellation.Token);
        RemoteLinkRequest request = await studio.NextRequestAsync();

        await cancellation.CancelAsync();

        Assert.That(async () => await link.WaitAsync(s_timeout), Throws.InstanceOf<OperationCanceledException>());
        await WaitUntilAsync(() => studio.Host.LinkRequests.Count == 0);
        Assert.That(studio.Host.AllowLink(request), Is.False, "the answer comes too late");
        Assert.That(laptop.Store.Computers.Concat(studio.Store.Computers), Is.Empty);
    }

    [Test]
    public async Task TheQuestionOutlivesADroppedRelay()
    {
        var (laptop, studio) = await StartTwoAsync();
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        RemoteLinkRequest request = await studio.NextRequestAsync();
        int connections = _relay.Connections;

        await _relay.DropAllAsync();
        await WaitUntilAsync(() => _relay.Connections >= connections + 2);
        Assert.That(studio.Host.LinkRequests, Is.EqualTo(new[] { request }), "the notification stays as it is");
        Assert.That(studio.Host.AllowLink(request), Is.True);

        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Codes, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TheAnswerArrivesWhenTheOtherComputerWasNotSeenToLeaveTheRelay()
    {
        var (laptop, studio) = await StartTwoAsync();
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        RemoteLinkRequest request = await studio.NextRequestAsync();
        int connections = _relay.Connections;
        _relay.MissesClosedSockets = true;

        // Connects anew, over the socket that the relay still lists.
        await studio.Host.SetControlAllowedAsync(true);
        await WaitUntilAsync(() => _relay.Connections > connections && studio.Host.OnlinePeers.Count == 1);
        studio.Host.AllowLink(request);

        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Codes, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TheAnswerReachesAComputerThatWasAway()
    {
        // A laptop is closed and carried to the other computer, where its user allows the link.
        bool closed = false;
        Computer laptop = await StartAsync("MacBook Air", isCutOff: () => closed);
        Computer studio = await StartAsync("Studio PC");
        await SeeEachOtherAsync(laptop, studio);
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        RemoteLinkRequest request = await studio.NextRequestAsync();
        closed = true;
        await _relay.DropAllAsync();
        await WaitUntilAsync(() => studio.Host.Status == RemoteRelayStatus.Online && laptop.Host.Status == RemoteRelayStatus.Retrying);

        Assert.That(studio.Host.AllowLink(request), Is.True);
        Assert.That(link.IsCompleted, Is.False);
        closed = false;

        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Store.IsLinked(studio.Key), Is.True);
    }

    [Test]
    public async Task ASessionFromWhenTheComputersWereLinkedDoesNotGoOn()
    {
        using var hostIdentity = RemoteIdentity.Create();
        using var identity = RemoteIdentity.Create();
        RemoteTrust trust = RemoteTrust.Trusted;
        await using var host = new RemoteHost(hostIdentity, new RemoteHostOptions
        {
            Trust = _ => trust,
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = ["echo", RemoteComputerMethods.LinkCapability],
            LinkCapabilities = [RemoteComputerMethods.LinkCapability],
            LinkRequestHandler = (_, _, _, _) => Task.FromResult<JsonElement?>(null),
        });
        await using var client = new RemoteClient(identity, hostIdentity.PublicKey, new RemoteClientOptions
        {
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = ["echo", RemoteComputerMethods.LinkCapability],
        });

        RemoteSession linked = await ConnectAsync();
        Assert.That(linked.Supports("echo"), Is.True);
        trust = RemoteTrust.LinkOnly;
        RemoteSession asking = await ConnectAsync();
        Assert.That(asking, Is.Not.SameAs(linked));
        Assert.That(asking.Capabilities, Is.EqualTo(new[] { RemoteComputerMethods.LinkCapability }));

        // The other way round the question goes on, as its answer is what makes the difference.
        trust = RemoteTrust.Trusted;
        Assert.That(await ConnectAsync(), Is.SameAs(asking));

        async Task<RemoteSession> ConnectAsync()
        {
            var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
            Task accept = host.AcceptAsync(hostEnd);
            RemoteConnection connection = await client.ConnectAsync(clientEnd).WaitAsync(s_timeout);
            await accept.WaitAsync(s_timeout);
            return connection.Session;
        }
    }

    [Test]
    public async Task AComputerThatCrashedIsAskedAgain()
    {
        Computer laptop = await StartAsync("MacBook Air");
        bool crashed = false;
        Computer studio = await StartAsync("Studio PC", isCutOff: () => crashed);
        await SeeEachOtherAsync(laptop, studio);
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        RemoteLinkRequest lost = await studio.NextRequestAsync();

        crashed = true;
        await _relay.DropAllAsync();
        Computer restarted = await StartAsync("Studio PC");
        RemoteLinkRequest request = await restarted.NextRequestAsync();

        Assert.That(request.Code, Is.Not.EqualTo(lost.Code));
        Assert.That(laptop.Codes, Is.EqualTo(new[] { lost.Code, request.Code }), "the computer that asks shows the new code");
        restarted.Host.AllowLink(request);
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
    }

    [Test]
    public async Task TheLatestQuestionOfAComputerCounts()
    {
        Computer studio = await StartAsync("Studio PC");
        using var identity = RemoteIdentity.Create();
        var self = new RemoteComputerLinkParams("Stranger", "Test OS");
        var (relay, first) = await ConnectStrangerAsync(identity, studio, RemoteComputerMethods.LinkCapability);
        await using var second = new RemoteClient(identity, studio.Key, new RemoteClientOptions
        {
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = [RemoteComputerMethods.LinkCapability],
        });
        await using (relay)
        await using (first)
        {
            RemoteSession old = (await first.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;
            Task forgotten = old.RequestAsync(RemoteComputerMethods.Link, RemoteJson.ToElement(self));
            RemoteLinkRequest before = await studio.NextRequestAsync();

            RemoteSession current = (await second.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;
            Task answer = current.RequestAsync(RemoteComputerMethods.Link, RemoteJson.ToElement(self));
            await WaitUntilAsync(() => studio.Host.LinkRequests.Single().Code == current.VerificationCode);

            Assert.That(async () => await forgotten.WaitAsync(s_timeout), Throws.InstanceOf<RemoteRpcException>());
            Assert.That(studio.Host.AllowLink(before), Is.False, "a notification with the earlier code answers nothing");
            Assert.That(studio.Host.AllowLink(studio.Host.LinkRequests.Single()), Is.True);
            await answer.WaitAsync(s_timeout);
        }
    }

    [TestCase(RemoteLinkStep.Allow)]
    [TestCase(RemoteLinkStep.Confirm)]
    public async Task OneAnswerOnEachComputerIsEnoughWhenBothAskAtOnce(RemoteLinkStep step)
    {
        var (laptop, studio) = await StartTwoAsync();
        laptop.ConfirmsCodes = studio.ConfirmsCodes = false;
        Task<RemoteLinkResult> toStudio = laptop.AskAsync(studio);
        Task<RemoteLinkResult> toLaptop = studio.AskAsync(laptop);
        await laptop.NextRequestAsync();

        studio.Host.AllowLink(await studio.NextRequestAsync());
        await laptop.NextRequestAsync(RemoteLinkStep.Confirm);
        laptop.Host.AllowLink(await laptop.NextRequestAsync(step));

        Assert.That(await toStudio.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(await toLaptop.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        await WaitUntilAsync(() => !laptop.Host.LinkRequests.Concat(studio.Host.LinkRequests).Any());
        Assert.That(laptop.Store.IsLinked(studio.Key) && studio.Store.IsLinked(laptop.Key), Is.True);
    }

    [Test]
    public async Task TurningPhonesOffAndOnLeavesComputersAlone()
    {
        var (laptop, studio) = await StartTwoAsync();
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        RemoteLinkRequest request = await studio.NextRequestAsync();

        await studio.Host.SetControlAllowedAsync(true);
        await studio.Host.SetControlAllowedAsync(false);
        await SeeEachOtherAsync(laptop, studio);

        Assert.That(studio.Host.LinkRequests, Is.EqualTo(new[] { request }));
        studio.Host.AllowLink(request);
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));

        // The session of a linked computer stays open as well.
        using var identity = RemoteIdentity.Create();
        studio.Store.Link(new RemoteTrustedDevice(identity.PublicKey.Value, "Linked", "Test OS", DateTimeOffset.UtcNow));
        var (relay, client) = await ConnectStrangerAsync(identity, studio, RemoteComputerMethods.Capability);
        await using (relay)
        await using (client)
        {
            RemoteSession session = (await client.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;
            await studio.Host.SetControlAllowedAsync(true);
            await studio.Host.SetControlAllowedAsync(false);
            Assert.That(studio.Sessions.Last().IsClosed, Is.False);
            Assert.That(session.IsClosed, Is.False);
        }
    }

    [Test]
    public async Task EndingTheLinkEndsItOnBothComputers()
    {
        var (laptop, studio) = await StartLinkedAsync();

        await laptop.Host.UnlinkAsync(studio.Key);

        Assert.That(laptop.Store.Computers, Is.Empty, "it ends here at once");
        await WaitUntilAsync(() => studio.Store.Computers.Count == 0);
        await WaitUntilAsync(() => laptop.Store.UnlinkedComputers.Count == 0);
        Assert.That(studio.Store.UnlinkedComputers, Is.Empty, "the computer that was told has nothing to tell");

        // Both can be linked again, which needs a new answer.
        Task<RemoteLinkResult> link = studio.AskAsync(laptop);
        laptop.Host.AllowLink(await laptop.NextRequestAsync());
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
        Assert.That(laptop.Store.IsLinked(studio.Key) && studio.Store.IsLinked(laptop.Key), Is.True);
    }

    [Test]
    public async Task TheEndOfALinkIsSavedBeforeTheSessionsEnd()
    {
        Computer studio = await StartAsync("Studio PC");
        using var identity = RemoteIdentity.Create();
        studio.Store.Link(new RemoteTrustedDevice(identity.PublicKey.Value, "Linked", "Test OS", DateTimeOffset.UtcNow));
        var (relay, client) = await ConnectStrangerAsync(identity, studio, RemoteComputerMethods.Capability);
        await using (relay)
        await using (client)
        {
            RemoteSession session = (await client.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;
            var isLinked = RemotePair.NewSource<bool>();
            studio.Sessions.Single().Closed += (_, _) => isLinked.TrySetResult(studio.Store.IsLinked(identity.PublicKey));

            Assert.That(async () => await session.RequestAsync(RemoteComputerMethods.Unlink, null).WaitAsync(s_timeout),
                Throws.InstanceOf<RemoteSessionClosedException>());

            Assert.That(await isLinked.Task.WaitAsync(s_timeout), Is.False, "the other computer looks at once whether the link is gone");
        }
    }

    [Test]
    public async Task AComputerThatWasOffLearnsThatTheLinkHasEnded()
    {
        var (laptop, studio) = await StartLinkedAsync();
        await studio.Host.StopAsync();
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 0);

        await laptop.Host.UnlinkAsync(studio.Key);
        Assert.That(laptop.Store.Computers, Is.Empty);
        Assert.That(new RemoteDeviceStore(Path.Combine(_directory, "MacBook Air")).UnlinkedComputers, Is.EqualTo(new[] { studio.Key.Value }),
            "it is kept until the other computer is back, even if this one restarts");
        Assert.That(studio.Store.Computers, Has.Count.EqualTo(1));

        studio.Host.Start(allowControl: false);

        await WaitUntilAsync(() => studio.Store.Computers.Count == 0);
        await WaitUntilAsync(() => laptop.Store.UnlinkedComputers.Count == 0);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task AComputerThatCannotSaveTheEndOfTheLinkIsToldAgain()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Directory write permissions differ on Windows.");
        var (laptop, studio) = await StartLinkedAsync();
        string folder = Path.Combine(_directory, "Studio PC");
        UnixFileMode mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await laptop.Host.UnlinkAsync(studio.Key);
            await WaitUntilAsync(() => !laptop.Host.IsTelling);

            Assert.That(new RemoteDeviceStore(folder).IsLinked(laptop.Key), Is.True, "it will count on the link when it starts again");
            Assert.That(laptop.Store.UnlinkedComputers, Is.EqualTo(new[] { studio.Key.Value }));
        }
        finally { File.SetUnixFileMode(folder, mode); }

        await studio.Host.DisposeAsync();
        Computer restarted = await StartAsync("Studio PC");
        await WaitUntilAsync(() => restarted.Store.Computers.Count == 0 && laptop.Store.UnlinkedComputers.Count == 0);
    }

    [TestCase(RemoteTrust.ControlOff, false)] // a computer that is just stopping refuses everyone
    [TestCase(RemoteTrust.ApprovalRequired, true)] // a Beutl from before there were links asks its user about a phone
    public async Task ARefusalDoesNotCountAsTold(RemoteTrust refusal, bool isAskedOnce)
    {
        Computer laptop = await StartAsync("MacBook Air");
        await using var studio = new StandIn(_relay, refusal);
        await studio.ConnectAsync();
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 1);
        laptop.Store.Link(studio.Device);

        await laptop.Host.UnlinkAsync(studio.Key);
        await WaitUntilAsync(() => studio.Refused > 0 && !laptop.Host.IsTelling);
        Assert.That(laptop.Store.UnlinkedComputers, Is.EqualTo(new[] { studio.Key.Value }),
            "anyone on the way could have refused, so the other computer may still count on the link");

        // The devices on the relay change, which is when the computers are told again.
        studio.Trust = RemoteTrust.Trusted;
        await StartAsync("Another PC");
        if (isAskedOnce)
        {
            // The list with the third computer is only read once the one with the second has been dealt with.
            await StartAsync("A third PC");
            await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 3);
            Assert.That(laptop.Host.IsTelling || studio.Called.Task.IsCompleted, Is.False, "its user is not asked again and again");
            Assert.That(laptop.Store.UnlinkedComputers, Has.Count.EqualTo(1));

            // Back on the relay, as after an update.
            await studio.DisconnectAsync();
            await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 2);
            await studio.ConnectAsync();
        }
        Assert.That(await studio.Called.Task.WaitAsync(s_timeout), Is.EqualTo(RemoteComputerMethods.Unlink));
        await WaitUntilAsync(() => laptop.Store.UnlinkedComputers.Count == 0);
    }

    [Test]
    public async Task ALinkThatIsEndedAgainIsToldAgain()
    {
        Computer laptop = await StartAsync("MacBook Air");
        await using var studio = new StandIn(_relay, RemoteTrust.ApprovalRequired);
        await studio.ConnectAsync();
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 1);
        laptop.Store.Link(studio.Device);
        await laptop.Host.UnlinkAsync(studio.Key);
        await WaitUntilAsync(() => studio.Refused > 0 && !laptop.Host.IsTelling);

        studio.Trust = RemoteTrust.Trusted;
        laptop.Store.Link(studio.Device);
        await laptop.Host.UnlinkAsync(studio.Key);

        Assert.That(await studio.Called.Task.WaitAsync(s_timeout), Is.EqualTo(RemoteComputerMethods.Unlink));
        await WaitUntilAsync(() => laptop.Store.UnlinkedComputers.Count == 0);
    }

    [Test]
    public async Task WhatFailsIsToldAgainWhenTheRelaysListChangedMeanwhile()
    {
        Computer laptop = await StartAsync("MacBook Air");
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var studio = new StandIn(_relay, RemoteTrust.Trusted) { Answer = answer.Task };
        await studio.ConnectAsync();
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 1);
        laptop.Store.Link(studio.Device);
        await laptop.Host.UnlinkAsync(studio.Key);
        await WaitUntilAsync(() => studio.Calls == 1);

        // The list with the third computer is only read once the one with the second has been dealt with.
        await StartAsync("Another PC");
        await StartAsync("A third PC");
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 3);
        answer.SetException(new RemoteRpcException(RemoteErrorCodes.InternalError, "It cannot save this."));

        await WaitUntilAsync(() => studio.Calls > 1);
    }

    [Test]
    public async Task ToldToAComputerThatIsCutOffIsRepeatedAndHoldsUpNothing()
    {
        // Longer than the test takes, so nothing here comes from the end of that time.
        Computer laptop = await StartAsync("MacBook Air", peerTimeout: TimeSpan.FromHours(1));
        await using var studio = new StandIn(_relay, RemoteTrust.Trusted) { Answer = new TaskCompletionSource().Task };
        await studio.ConnectAsync();
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 1);
        laptop.Store.Link(studio.Device);
        await laptop.Host.UnlinkAsync(studio.Key);
        await WaitUntilAsync(() => studio.Calls == 1);

        // First one computer connects to the relay anew, then the other.
        await laptop.Host.SetControlAllowedAsync(true);
        await WaitUntilAsync(() => studio.Calls > 1);
        await studio.DisconnectAsync();
        int calls = studio.Calls;
        await studio.ConnectAsync();
        await WaitUntilAsync(() => studio.Calls > calls);

        await laptop.Host.DisposeAsync().AsTask().WaitAsync(s_timeout);
        Assert.That(laptop.Store.UnlinkedComputers, Is.EqualTo(new[] { studio.Key.Value }));
    }

    // Another computer whose answers are in the test's hands, such as one that refuses.
    private sealed class StandIn : IAsyncDisposable
    {
        private readonly RemoteIdentity _identity = RemoteIdentity.Create();
        private readonly FakeRelay _relay;
        private readonly RemoteHost _host;
        private RemoteRelayClient? _client;
        private int _refused;
        private int _calls;

        public StandIn(FakeRelay relay, RemoteTrust trust)
        {
            _relay = relay;
            Trust = trust;
            _host = new RemoteHost(_identity, new RemoteHostOptions
            {
                Trust = _ =>
                {
                    if (Trust is not (RemoteTrust.Trusted or RemoteTrust.LinkOnly)) Interlocked.Increment(ref _refused);
                    return Trust;
                },
                Info = new RemotePeerInfo("Beutl", "test"),
                Capabilities = [RemoteComputerMethods.Capability],
                SessionInitialized = session => session.RequestHandler = async (_, method, _, cancellationToken) =>
                {
                    Interlocked.Increment(ref _calls);
                    Called.TrySetResult(method);
                    await Answer.WaitAsync(cancellationToken);
                    // It is not linked from here on.
                    Trust = RemoteTrust.LinkOnly;
                    return null;
                },
                LinkRequestHandler = (_, _, _, _) => Task.FromResult<JsonElement?>(null),
            });
        }

        public RemotePublicKey Key => _identity.PublicKey;

        public RemoteTrustedDevice Device => new(Key.Value, "Studio PC", "Test OS", DateTimeOffset.UnixEpoch);

        public RemoteTrust Trust { get; set; }

        public int Refused => Volatile.Read(ref _refused);

        // What it waits for before it answers.
        public Task Answer { get; init; } = Task.CompletedTask;

        public int Calls => Volatile.Read(ref _calls);

        // The first method that was called.
        public TaskCompletionSource<string> Called { get; } = RemotePair.NewSource<string>();

        public async Task ConnectAsync()
        {
            _client = new RemoteRelayClient(await _relay.ConnectAsync(RemoteRelayPeer.HostRole, Key, "Studio PC", "Test OS"),
                _client?.LostConnections ?? []);
            _client.TransportOpened += transport => _ = _host.AcceptAsync(transport);
            _ = _client.Start();
        }

        public async Task DisconnectAsync() => await _client!.DisposeAsync();

        public async ValueTask DisposeAsync()
        {
            await _host.DisposeAsync();
            if (_client is not null) await _client.DisposeAsync();
            _identity.Dispose();
        }
    }

    [Test]
    public async Task AnApprovedPhonesKeyDoesNotOpenAComputer()
    {
        Computer studio = await StartAsync("Studio PC");
        using var phone = RemoteIdentity.Create();
        studio.Store.Trust(new RemoteTrustedDevice(phone.PublicKey.Value, "iPhone", "iOS", DateTimeOffset.UtcNow));
        var (relay, client) = await ConnectStrangerAsync(phone, studio, "echo", RemoteComputerMethods.LinkCapability);
        await using (relay)
        await using (client)
        {
            RemoteSession session = (await client.ConnectAsync(relay.Open(studio.Key.Fingerprint)).WaitAsync(s_timeout)).Session;
            Assert.That(session.Capabilities, Is.EqualTo(new[] { RemoteComputerMethods.LinkCapability }));
        }
    }

    [Test]
    public async Task TooManyQuestionsAreRefusedUnasked()
    {
        Computer studio = await StartAsync("Studio PC", maxPending: 1);
        Computer laptop = await StartAsync("MacBook Air");
        Computer other = await StartAsync("Another PC");
        await SeeEachOtherAsync(laptop, studio);
        await SeeEachOtherAsync(other, studio);
        Task<RemoteLinkResult> first = laptop.AskAsync(studio);
        RemoteLinkRequest request = await studio.NextRequestAsync();

        Assert.That(await other.AskAsync(studio).WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Denied));

        Assert.That(studio.Host.LinkRequests, Is.EqualTo(new[] { request }));
        studio.Host.AllowLink(request);
        Assert.That(await first.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
    }

    [TestCase("Studio PC", "Studio PC")]
    [TestCase("  Studio\r\n\tPC \n", "Studio PC")]
    [TestCase("Studio\u2028\u2029PC", "Studio PC")]
    [TestCase("スタジオ　PC", "スタジオ　PC")]
    [TestCase("Studio                    1234", "Studio 1234")]
    [TestCase("\u202E4321\u202C \u20664321\u2069\u200F", "4321 4321")]
    [TestCase("👩‍💻 laptop", "👩‍💻 laptop")]
    [TestCase(" \n\u202E", "")]
    public void AShownNameIsOneLineInItsOwnOrder(string name, string shown)
        => Assert.That(RemoteLabel.Clean(name), Is.EqualTo(shown));

    [Test]
    public void AShownNameIsNotCutInsideACharacter()
    {
        Assert.That(RemoteLabel.Clean(new string('x', 99) + "💻"), Is.EqualTo(new string('x', 99)));
        Assert.That(RemoteLabel.Clean(new string('x', 98) + "💻y"), Is.EqualTo(new string('x', 98) + "💻"));
    }

    [Test]
    public async Task ANameFromAnotherComputerIsOneShortLine()
    {
        var (laptop, studio) = await StartTwoAsync();
        using var cancellation = new CancellationTokenSource();
        Task link = laptop.Host.LinkAsync(studio.Key, "Studio PC", "Test OS",
            new RemoteComputerLinkParams(" MacBook\nAir" + new string('x', 200), "\tTest OS"), null, cancellation.Token);

        RemoteLinkRequest request = await studio.NextRequestAsync();

        Assert.That(request.Name, Does.StartWith("MacBook Airx").And.Length.EqualTo(100));
        Assert.That(request.Platform, Is.EqualTo("Test OS"));
        await cancellation.CancelAsync();
        Assert.That(async () => await link.WaitAsync(s_timeout), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task AComputerThatLeavesDoesNotKeepTheOtherOneWaiting()
    {
        Computer laptop = await StartAsync("MacBook Air");
        Computer studio = await StartAsync("Studio PC");
        await SeeEachOtherAsync(laptop, studio);
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        await studio.NextRequestAsync();

        // Beutl was quit on the other computer.
        await studio.Host.StopAsync();

        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Unreachable));
        await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 0);
        Assert.That(await laptop.AskAsync(studio).WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Unreachable));
    }

    [Test]
    public async Task AComputerThatDropsAndStaysAwayIsGivenUp()
    {
        Computer laptop = await StartAsync("MacBook Air", peerTimeout: TimeSpan.FromMilliseconds(200));
        bool crashed = false;
        Computer studio = await StartAsync("Studio PC", isCutOff: () => crashed);
        await SeeEachOtherAsync(laptop, studio);
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        await studio.NextRequestAsync();

        crashed = true;
        await _relay.DropAllAsync();

        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Unreachable));
    }

    [Test]
    public async Task AnEarlierBeutlIsToldApart()
    {
        Computer laptop = await StartAsync("MacBook Air");
        // It takes every unknown key for a phone, and may have control from phones turned off.
        using var identity = RemoteIdentity.Create();
        foreach (RemoteTrust trust in new[] { RemoteTrust.ApprovalRequired, RemoteTrust.ControlOff })
        {
            await using (var host = new RemoteHost(identity, new RemoteHostOptions
            {
                Trust = _ => trust,
                Info = new RemotePeerInfo("Beutl", "2.0.0-preview.24"),
            }))
            await using (var relay = new RemoteRelayClient(
                await _relay.ConnectAsync(RemoteRelayPeer.HostRole, identity.PublicKey, "Old PC", "Test OS")))
            {
                relay.TransportOpened += transport => _ = host.AcceptAsync(transport);
                _ = relay.Start();
                await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 1);

                RemoteLinkResult result = await laptop.Host.LinkAsync(identity.PublicKey, "Old PC", "Test OS",
                    new RemoteComputerLinkParams("MacBook Air", "Test OS")).WaitAsync(s_timeout);

                Assert.That(result, Is.EqualTo(RemoteLinkResult.Unsupported));
            }
            // The next one is asked, not this one, which would still be listed for a moment.
            await WaitUntilAsync(() => laptop.Host.OnlinePeers.Count == 0);
        }
        Assert.That(laptop.Store.Computers, Is.Empty);
    }

    [TestCase(RemoteLinkStep.Allow)]
    [TestCase(RemoteLinkStep.Confirm)]
    public async Task AFailedWriteLeavesTheRequestOpen(RemoteLinkStep step)
    {
        var (laptop, studio) = await StartTwoAsync();
        laptop.ConfirmsCodes = step == RemoteLinkStep.Allow;
        Task<RemoteLinkResult> link = laptop.AskAsync(studio);
        (Computer computer, RemoteLinkRequest request) = (studio, await studio.NextRequestAsync());
        if (step == RemoteLinkStep.Confirm)
        {
            studio.Host.AllowLink(request);
            (computer, request) = (laptop, await laptop.NextRequestAsync(step));
        }

        // A folder where state.json belongs makes saving the link fail.
        string statePath = Path.Combine(_directory, computer.Name, "state.json");
        File.Delete(statePath);
        Directory.CreateDirectory(statePath);
        Assert.That(() => computer.Host.AllowLink(request),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
        Assert.That(computer.Host.LinkRequests, Is.EqualTo(new[] { request }));
        Assert.That(computer.Store.Computers, Is.Empty);

        Directory.Delete(statePath);
        Assert.That(computer.Host.AllowLink(request), Is.True);
        Assert.That(await link.WaitAsync(s_timeout), Is.EqualTo(RemoteLinkResult.Linked));
    }
}
