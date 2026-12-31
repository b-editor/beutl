using System.Text.Json;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

public sealed class RemoteSessionTests
{
    private static readonly TimeSpan s_timeout = RemotePair.Timeout;

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + s_timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for the condition.");
            await Task.Delay(10);
        }
    }

    [Test]
    public async Task AClientCallsAMethodOnTheHost()
    {
        await using var pair = new RemotePair();
        var (connection, _, _) = await pair.ConnectAsync();

        JsonElement result = await connection.Session.RequestAsync("echo", Json(new { text = "こんにちは" })).WaitAsync(s_timeout);

        Assert.That(connection.Resumed, Is.False);
        Assert.That(result.GetProperty("text").GetString(), Is.EqualTo("こんにちは"));
    }

    [Test]
    public async Task InitializeAgreesOnTheCommonVersionAndFeatures()
    {
        await using var pair = new RemotePair(
            hostCapabilities: ["projects", "threads", "playback"],
            clientCapabilities: ["playback", "threads", "frames"],
            configureHost: options => new RemoteHostOptions
            {
                Trust = options.Trust,
                Info = options.Info,
                Capabilities = options.Capabilities,
                SessionInitialized = options.SessionInitialized,
                ProtocolVersion = 3,
                MinProtocolVersion = 1,
            });
        var (connection, _, _) = await pair.ConnectAsync();
        pair.InitializedSessions.TryPeek(out var hostSession);

        Assert.That(connection.Session.ProtocolVersion, Is.EqualTo(RemoteProtocol.ProtocolVersion));
        Assert.That(hostSession!.ProtocolVersion, Is.EqualTo(RemoteProtocol.ProtocolVersion));
        Assert.That(connection.Session.Capabilities, Is.EquivalentTo(new[] { "threads", "playback" }));
        Assert.That(hostSession.Capabilities, Is.EquivalentTo(new[] { "threads", "playback" }));
        Assert.That(hostSession.Supports("frames"), Is.False);
        Assert.That(hostSession.PeerInfo, Is.EqualTo(new RemotePeerInfo("Beutl for tests", "1.0")));
        Assert.That(connection.Session.PeerInfo, Is.EqualTo(new RemotePeerInfo("Beutl", "test")));
    }

    [Test]
    public async Task ANewerHostStillServesAnOlderClient()
    {
        await using var pair = new RemotePair(configureHost: options => new RemoteHostOptions
        {
            Trust = options.Trust,
            Info = options.Info,
            SessionInitialized = options.SessionInitialized,
            ProtocolVersion = 5,
            MinProtocolVersion = 1,
        });
        var client = pair.CreateClient(configure: options => new RemoteClientOptions
        {
            Info = options.Info,
            ProtocolVersion = 2,
            MinProtocolVersion = 1,
        });
        var (connection, _, _) = await pair.ConnectAsync(client);

        Assert.That(connection.Session.ProtocolVersion, Is.EqualTo(2));
    }

    [Test]
    public async Task PeersWithNoCommonVersionFailToInitialize()
    {
        await using var pair = new RemotePair(configureHost: options => new RemoteHostOptions
        {
            Trust = options.Trust,
            Info = options.Info,
            SessionInitialized = options.SessionInitialized,
            ProtocolVersion = 4,
            MinProtocolVersion = 3,
        });
        var client = pair.CreateClient(configure: options => new RemoteClientOptions { Info = options.Info, ProtocolVersion = 2 });

        var error = await Assert.ThrowsAsync<RemoteRpcException>(() => pair.ConnectAsync(client));
        Assert.That(error!.Code, Is.EqualTo(RemoteErrorCodes.UnsupportedProtocolVersion));
        Assert.That(error.ErrorData!.Value.GetProperty("minProtocolVersion").GetInt32(), Is.EqualTo(3));
        Assert.That(client.Session!.IsClosed, Is.True);
    }

    [Test]
    public async Task AHostThatCannotSetUpASessionAnswersInitializeAtOnce()
    {
        await using var pair = new RemotePair(configureHost: options => new RemoteHostOptions
        {
            Trust = options.Trust,
            Info = options.Info,
            SessionInitialized = _ => throw new InvalidOperationException("setup failed"),
            HandshakeTimeout = TimeSpan.FromMinutes(5),
        });

        var error = await Assert.ThrowsAsync<RemoteRpcException>(() => pair.ConnectAsync());

        Assert.That(error!.Code, Is.EqualTo(RemoteErrorCodes.InternalError));
        Assert.That(error.Message, Does.Not.Contain("setup failed"));
    }

    [Test]
    public async Task ATransportThatDropsBeforeTheSessionHasStartedFailsAtOnce()
    {
        var starting = RemotePair.NewSource<bool>();
        using var gate = new ManualResetEventSlim();
        await using var pair = new RemotePair(configureHost: options => new RemoteHostOptions
        {
            Trust = options.Trust,
            Info = options.Info,
            SessionInitialized = _ =>
            {
                starting.TrySetResult(true);
                gate.Wait(s_timeout);
            },
        });
        await using RemoteClient client = pair.CreateClient(configure: options => new RemoteClientOptions
        {
            Info = options.Info,
            // Longer than the test takes, so the end does not come from here.
            HandshakeTimeout = TimeSpan.FromHours(1),
        });
        var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
        Task accept = pair.Host.AcceptAsync(hostEnd);
        Task connect = client.ConnectAsync(clientEnd);
        try
        {
            await starting.Task.WaitAsync(s_timeout);
            clientEnd.Drop();
            await Assert.ThrowsAsync<RemoteProtocolException>(() => connect.WaitAsync(s_timeout));
        }
        finally { gate.Set(); }
        await accept.WaitAsync(s_timeout);
    }

    [Test]
    public async Task ErrorsReachTheCallerWithoutTheHostsDetails()
    {
        await using var pair = new RemotePair();
        var (connection, _, _) = await pair.ConnectAsync();

        var refused = await Assert.ThrowsAsync<RemoteRpcException>(() => connection.Session.RequestAsync("fail", null).WaitAsync(s_timeout));
        var crashed = await Assert.ThrowsAsync<RemoteRpcException>(() => connection.Session.RequestAsync("crash", null).WaitAsync(s_timeout));
        var unknown = await Assert.ThrowsAsync<RemoteRpcException>(() => connection.Session.RequestAsync("nothing", null).WaitAsync(s_timeout));

        Assert.That(refused!.Code, Is.EqualTo(-1));
        Assert.That(refused.ErrorData!.Value.GetProperty("why").GetString(), Is.EqualTo("test"));
        Assert.That(crashed!.Code, Is.EqualTo(RemoteErrorCodes.InternalError));
        Assert.That(crashed.Message, Does.Not.Contain("secret"));
        Assert.That(unknown!.Code, Is.EqualTo(RemoteErrorCodes.MethodNotFound));
    }

    [Test]
    public async Task MessagesOverTheLimitAreRefusedBeforeSending()
    {
        await using var pair = new RemotePair();
        var (connection, _, _) = await pair.ConnectAsync();
        string big = new('x', RemoteProtocol.MaxMessageBytes);

        await Assert.ThrowsAsync<RemoteMessageTooLargeException>(() => connection.Session.RequestAsync("echo", Json(new { big })));
        var tooLarge = await Assert.ThrowsAsync<RemoteRpcException>(() => connection.Session.RequestAsync("repeat",
            Json(new { length = RemoteProtocol.MaxMessageBytes })).WaitAsync(s_timeout));

        var largeError = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            connection.Session.RequestAsync("fail-large", null).WaitAsync(s_timeout));
        Assert.That(largeError!.Code, Is.EqualTo(RemoteErrorCodes.InternalError));

        // The result does not fit, so the host answers with an error instead, and the session goes on.
        Assert.That(tooLarge!.Code, Is.EqualTo(RemoteErrorCodes.InternalError));
        Assert.That(connection.Session.IsConnected, Is.True);
    }

    [Test]
    public async Task CancellingARequestCancelsTheHandler()
    {
        await using var pair = new RemotePair();
        var (connection, _, _) = await pair.ConnectAsync();
        using var cancellation = new CancellationTokenSource();

        Task request = connection.Session.RequestAsync("wait", null, cancellation.Token);
        CancellationToken handlerToken = await pair.WaitStarted.Task.WaitAsync(s_timeout);
        cancellation.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() => request);
        await WaitUntilAsync(() => handlerToken.IsCancellationRequested);
    }

    [Test]
    public async Task AnUntrustedDeviceIsRefused()
    {
        await using var pair = new RemotePair();
        using var stranger = RemoteIdentity.Create();

        var error = await Assert.ThrowsAsync<RemoteRejectedException>(() => pair.ConnectAsync(pair.CreateClient(identity: stranger)));

        Assert.That(error!.Reason, Is.EqualTo(RemoteRejectReason.Untrusted));
        Assert.That(pair.Host.Sessions, Is.Empty);
    }

    [Test]
    public async Task AnUnknownDeviceIsToldToWaitForApproval()
    {
        await using var pair = new RemotePair { AskForApproval = true };
        using var phone = RemoteIdentity.Create();
        var client = pair.CreateClient(identity: phone);

        var error = await Assert.ThrowsAsync<RemoteRejectedException>(() => pair.ConnectAsync(client));
        Assert.That(error!.Reason, Is.EqualTo(RemoteRejectReason.ApprovalRequired));

        pair.Trusted.Add(phone.PublicKey);
        var (connection, _, _) = await pair.ConnectAsync(client);
        Assert.That(connection.Session.IsInitialized, Is.True);
    }

    [Test]
    public async Task AHelloForAnotherHostIsRefused()
    {
        await using var pair = new RemotePair();
        using var other = RemoteIdentity.Create();
        var client = new RemoteClient(pair.ClientIdentity, other.PublicKey, new RemoteClientOptions { Info = new("x", "1") });

        var error = await Assert.ThrowsAsync<RemoteRejectedException>(() => pair.ConnectAsync(client));

        Assert.That(error!.Reason, Is.EqualTo(RemoteRejectReason.WrongHost));
    }

    [Test]
    public async Task MessagesSentWhileDisconnectedArriveOnceInOrderAfterAReconnect()
    {
        await using var pair = new RemotePair();
        var (connection, clientEnd, _) = await pair.ConnectAsync();
        var session = connection.Session;
        var disconnected = RemotePair.NewSource<bool>();
        session.Disconnected += (_, _) => disconnected.TrySetResult(true);
        pair.InitializedSessions.TryPeek(out var hostSession);

        // Some events arrive, then the connection drops with more in flight and more sent while it is down.
        for (int i = 1; i <= 50; i++) hostSession!.Notify("event", Json(new { n = i }));
        await WaitUntilAsync(() => pair.ClientEvents.Count >= 10);
        clientEnd.Drop();
        await disconnected.Task.WaitAsync(s_timeout);
        for (int i = 51; i <= 100; i++) hostSession!.Notify("event", Json(new { n = i }));
        Task<JsonElement> pending = session.RequestAsync("echo", Json(new { text = "after" }));

        var (resumed, _, _) = await pair.ConnectAsync();

        Assert.That(resumed.Resumed, Is.True);
        Assert.That(resumed.Session, Is.SameAs(session));
        Assert.That((await pending.WaitAsync(s_timeout)).GetProperty("text").GetString(), Is.EqualTo("after"));
        await WaitUntilAsync(() => pair.ClientEvents.Count >= 100);
        Assert.That(pair.ClientEvents, Is.EqualTo(Enumerable.Range(1, 100)));
        Assert.That(pair.InitializedSessions, Has.Count.EqualTo(1), "a resumed session is not initialized again");
    }

    [Test]
    public async Task ASessionMovesToAnotherTransportWithoutLosingMessages()
    {
        await using var pair = new RemotePair();
        var (connection, relay, _) = await pair.ConnectAsync();
        pair.InitializedSessions.TryPeek(out var hostSession);
        Task stream = Task.Run(async () =>
        {
            for (int i = 1; i <= 300; i++)
            {
                hostSession!.Notify("event", Json(new { n = i }));
                if (i % 50 == 0) await Task.Delay(5);
            }
        });

        // Like opening a project: the session moves from the relay to a DataChannel while events keep coming.
        await WaitUntilAsync(() => pair.ClientEvents.Count >= 20);
        var (moved, dataChannel, _) = await pair.ConnectAsync();
        await stream;

        Assert.That(moved.Resumed, Is.True);
        Assert.That(relay.IsClosed, Is.True, "the old transport is released");
        Assert.That(dataChannel.IsClosed, Is.False);
        await WaitUntilAsync(() => pair.ClientEvents.Count >= 300);
        Assert.That(pair.ClientEvents, Is.EqualTo(Enumerable.Range(1, 300)));
        Assert.That(pair.Host.Sessions, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AfterTheHostRestartsTheClientStartsOverAndFetchesAgain()
    {
        await using var pair = new RemotePair();
        var (connection, clientEnd, _) = await pair.ConnectAsync();
        var old = connection.Session;
        Task pending = old.RequestAsync("wait", null);
        await pair.WaitStarted.Task.WaitAsync(s_timeout);
        string? closedReason = null;
        old.Closed += (_, reason) => closedReason = reason;

        clientEnd.Drop();
        pair.RestartHost();
        var (fresh, _, _) = await pair.ConnectAsync();

        Assert.That(fresh.Resumed, Is.False);
        Assert.That(fresh.Session, Is.Not.SameAs(old));
        Assert.That(fresh.Session.IsInitialized, Is.True);
        Assert.That(old.IsClosed, Is.True);
        Assert.That(closedReason, Is.Not.Null);
        await Assert.ThrowsAsync<RemoteSessionClosedException>(() => pending);
        Assert.That(pair.Client.Session, Is.SameAs(fresh.Session));
    }

    [Test]
    public async Task AnotherDeviceCannotResumeASessionByItsId()
    {
        await using var pair = new RemotePair();
        var (connection, _, _) = await pair.ConnectAsync();
        using var other = RemoteIdentity.Create();
        pair.Trusted.Add(other.PublicKey);
        var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
        Task<RemoteSession?> accept = pair.Host.AcceptAsync(hostEnd);

        // Speak the protocol by hand to ask for the first device's session.
        var (hello, state) = RemoteHandshake.CreateHello(other, pair.HostIdentity.PublicKey);
        await RemoteFrames.SendAsync(clientEnd, hello, default);
        var welcome = (RemoteWelcomeFrame)await RemoteFrames.ReceiveAsync(clientEnd, default);
        await using var link = new RemoteLink(clientEnd, RemoteHandshake.CompleteClient(state, welcome));
        state.Dispose();
        link.Post(new RemoteOpenMessage(new RemoteResume(connection.Session.Id, 0)));
        var opened = (RemoteOpenedMessage)(await link.ReceiveAsync().AsTask().WaitAsync(s_timeout))!;
        await accept.WaitAsync(s_timeout);

        Assert.That(opened.Resumed, Is.False);
        Assert.That(opened.Session, Is.Not.EqualTo(connection.Session.Id));
        Assert.That(pair.Host.Sessions, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task TheHostRefusesRequestsBeforeInitialize()
    {
        await using var pair = new RemotePair();
        var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
        Task<RemoteSession?> accept = pair.Host.AcceptAsync(hostEnd);
        var (hello, state) = RemoteHandshake.CreateHello(pair.ClientIdentity, pair.HostIdentity.PublicKey);
        await RemoteFrames.SendAsync(clientEnd, hello, default);
        var welcome = (RemoteWelcomeFrame)await RemoteFrames.ReceiveAsync(clientEnd, default);
        await using var link = new RemoteLink(clientEnd, RemoteHandshake.CompleteClient(state, welcome));
        state.Dispose();
        link.Post(new RemoteOpenMessage());
        _ = await link.ReceiveAsync().AsTask().WaitAsync(s_timeout);
        await accept.WaitAsync(s_timeout);

        link.Post(new RemoteDataMessage(1, 0, Json(new { jsonrpc = "2.0", id = 1, method = "echo" })));
        var reply = (RemoteDataMessage)(await link.ReceiveAsync().AsTask().WaitAsync(s_timeout))!;

        Assert.That(reply.Body.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(RemoteErrorCodes.NotInitialized));
    }

    [Test]
    public async Task RevokingADeviceEndsItsSessions()
    {
        await using var pair = new RemotePair();
        var (connection, _, _) = await pair.ConnectAsync();
        var closed = RemotePair.NewSource<string?>();
        connection.Session.Closed += (_, reason) => closed.TrySetResult(reason);

        await pair.Host.RevokeAsync(pair.ClientIdentity.PublicKey);

        Assert.That(await closed.Task.WaitAsync(s_timeout), Is.EqualTo("The device was revoked."));
        Assert.That(pair.Host.Sessions, Is.Empty);
        var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => pair.ConnectAsync());
        Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.Untrusted),
            "revoking refuses the key even while the trust check still lists it");

        pair.Host.Allow(pair.ClientIdentity.PublicKey);
        var (reconnected, _, _) = await pair.ConnectAsync();
        Assert.That(reconnected.Session.IsInitialized, Is.True);
    }

    [Test]
    public async Task ASessionNobodyResumesExpires()
    {
        await using var pair = new RemotePair(configureHost: options => new RemoteHostOptions
        {
            Trust = options.Trust,
            Info = options.Info,
            SessionInitialized = options.SessionInitialized,
            ResumeWindow = TimeSpan.FromMilliseconds(100),
        });
        var (_, clientEnd, _) = await pair.ConnectAsync();

        clientEnd.Drop();

        await WaitUntilAsync(() => pair.Host.Sessions.Count == 0);
    }

    [Test]
    public async Task ASessionThatFallsTooFarBehindEnds()
    {
        await using var pair = new RemotePair(configureHost: options => new RemoteHostOptions
        {
            Trust = options.Trust,
            Info = options.Info,
            SessionInitialized = options.SessionInitialized,
            MaxUnackedMessages = 20,
        });
        var (_, clientEnd, _) = await pair.ConnectAsync();
        pair.InitializedSessions.TryPeek(out var hostSession);
        clientEnd.Drop();
        await WaitUntilAsync(() => !hostSession!.IsConnected);

        for (int i = 0; i <= 20; i++) hostSession!.Notify("event", Json(new { n = i }));

        Assert.That(hostSession!.IsClosed, Is.True);
        var (fresh, _, _) = await pair.ConnectAsync();
        Assert.That(fresh.Resumed, Is.False);
    }

    [Test]
    public async Task AHandlerThatFallsTooFarBehindEndsTheSession()
    {
        using var block = new ManualResetEventSlim();
        await using var pair = new RemotePair(configureHost: options => new RemoteHostOptions
        {
            Trust = options.Trust,
            Info = options.Info,
            MaxUnackedMessages = 20,
            SessionInitialized = session => session.NotificationHandler = (_, _, _) => block.Wait(s_timeout),
        });
        var (connection, _, _) = await pair.ConnectAsync();
        var hostSession = pair.Host.Sessions.Single();

        for (int i = 0; i < 25; i++) connection.Session.Notify("event", Json(new { n = i }));

        await WaitUntilAsync(() => hostSession!.IsClosed);
        await WaitUntilAsync(() => connection.Session.IsClosed);
        block.Set();
    }

    [Test]
    public async Task AcknowledgedMessagesAreReleased()
    {
        await using var pair = new RemotePair();
        var (connection, _, _) = await pair.ConnectAsync();
        pair.InitializedSessions.TryPeek(out var hostSession);

        await connection.Session.RequestAsync("events", Json(new { count = 100 })).WaitAsync(s_timeout);
        await WaitUntilAsync(() => pair.ClientEvents.Count >= 100);

        // The client acknowledges after a short delay even with nothing of its own to send.
        await WaitUntilAsync(() => hostSession!.UnacknowledgedCount == 0);
    }
}
