using System.Text.Json;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// The desktop's side end to end: a phone reaches it through a relay that behaves like Beutl Web's.
public sealed class RemoteDesktopHostTests
{
    private static readonly TimeSpan s_timeout = RemotePair.Timeout;
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-tests", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + s_timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for the condition.");
            await Task.Delay(10);
        }
    }

    private sealed class Phone : IAsyncDisposable
    {
        public required RemoteIdentity Identity { get; init; }
        public required RemoteRelayClient Relay { get; init; }
        public required RemoteClient Client { get; init; }

        public Task<RemoteConnection> ConnectAsync(RemotePublicKey desktop)
            => Client.ConnectAsync(Relay.Open(desktop.Fingerprint));

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Relay.DisposeAsync();
            Identity.Dispose();
        }
    }

    private static async Task<Phone> ConnectPhoneAsync(FakeRelay relay, RemotePublicKey desktop, string name = "Yuto's iPhone")
    {
        var identity = RemoteIdentity.Create();
        var socket = await relay.ConnectAsync("client", identity.PublicKey, name);
        var client = new RemoteClient(identity, desktop, new RemoteClientOptions { Info = new RemotePeerInfo("Beutl for iOS", "1.0") });
        var relayClient = new RemoteRelayClient(socket);
        _ = relayClient.Start();
        return new Phone { Identity = identity, Relay = relayClient, Client = client };
    }

    // As if its user had approved it earlier.
    private static void Trust(RemoteDeviceStore store, RemoteIdentity phone)
        => store.Trust(new RemoteTrustedDevice(phone.PublicKey.Value, "Yuto's iPhone", "iOS", DateTimeOffset.UtcNow));

    private RemoteDesktopHost CreateDesktop(FakeRelay relay, RemoteDeviceStore? store = null, Action<Exception>? onError = null,
        int? maxPendingApprovals = null)
        => new(store ?? new RemoteDeviceStore(_directory), new RemoteDesktopHostOptions
        {
            OnError = onError,
            MaxPendingApprovals = maxPendingApprovals ?? 8,
            ConnectRelay = (key, _) => relay.ConnectAsync("host", key, "Studio Mac", "macOS"),
            Info = new RemotePeerInfo("Beutl", "test"),
            SessionInitialized = session => session.RequestHandler = (_, method, parameters, _) =>
                Task.FromResult<JsonElement?>(method == "echo" ? parameters : null),
            MinRetryDelay = TimeSpan.FromMilliseconds(20),
            MaxRetryDelay = TimeSpan.FromMilliseconds(100),
        });

    [Test]
    public async Task APhoneIsAskedAboutThenConnectsAfterApproval()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        store.SetAllowControl(true);
        await using var desktop = CreateDesktop(relay, store);
        var requested = RemotePair.NewSource<RemoteApprovalRequest>();
        desktop.ApprovalRequested += (_, request) => requested.TrySetResult(request);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);
        await WaitUntilAsync(() => phone.Relay.Peers.Count == 1);

        var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));
        Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.ApprovalRequired));
        var request = await requested.Task.WaitAsync(s_timeout);
        Assert.That(request.Name, Is.EqualTo("Yuto's iPhone"), "the relay's list names the phone");
        Assert.That(request.Key, Is.EqualTo(phone.Identity.PublicKey));
        Assert.That(desktop.PendingApprovals, Has.Count.EqualTo(1));

        desktop.Approve(request.Key);
        var connection = await phone.ConnectAsync(desktop.PublicKey!).WaitAsync(s_timeout);

        Assert.That(connection.Session.IsInitialized, Is.True);
        Assert.That((await connection.Session.RequestAsync("echo", JsonSerializer.SerializeToElement(new { a = 1 })))
            .GetProperty("a").GetInt32(), Is.EqualTo(1));
        Assert.That(desktop.PendingApprovals, Is.Empty);
        Assert.That(store.Devices.Single().Name, Is.EqualTo("Yuto's iPhone"));
        Assert.That(new RemoteDeviceStore(_directory).IsTrusted(phone.Identity.PublicKey), Is.True, "approval is saved");
    }

    [Test]
    public async Task ADeniedPhoneIsRefusedWithoutAskingAgain()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        store.SetAllowControl(true);
        await using var desktop = CreateDesktop(relay, store);
        int asked = 0;
        desktop.ApprovalRequested += (_, _) => Interlocked.Increment(ref asked);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);

        await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));
        await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));
        Assert.That(asked, Is.EqualTo(1), "a phone that asks again is not announced twice");
        int changes = 0;
        desktop.PendingChanged += (_, _) => Interlocked.Increment(ref changes);
        desktop.Deny(phone.Identity.PublicKey);
        Assert.That(changes, Is.EqualTo(1), "an open settings page drops the row");
        Assert.That(desktop.PendingApprovals, Is.Empty);

        var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));
        Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.Untrusted));
        Assert.That(store.Devices, Is.Empty);
    }

    [Test]
    public async Task RevokingAPhoneEndsItsSessionAndItsAccess()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        store.SetAllowControl(true);
        await using var desktop = CreateDesktop(relay, store);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);
        Trust(store, phone.Identity);
        var connection = await phone.ConnectAsync(desktop.PublicKey!).WaitAsync(s_timeout);
        var closed = RemotePair.NewSource<string?>();
        connection.Session.Closed += (_, reason) => closed.TrySetResult(reason);

        await desktop.RevokeAsync(phone.Identity.PublicKey);

        Assert.That(await closed.Task.WaitAsync(s_timeout), Is.EqualTo("The device was revoked."));
        Assert.That(store.Devices, Is.Empty);
        var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));
        Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.ApprovalRequired));
    }

    [Test]
    public async Task TurningControlOffKeepsTheRelayOpenAndRefusesWithControlOff()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        await using var desktop = CreateDesktop(relay, store);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);
        Trust(store, phone.Identity);
        var connection = await phone.ConnectAsync(desktop.PublicKey!).WaitAsync(s_timeout);
        var closed = RemotePair.NewSource<string?>();
        connection.Session.Closed += (_, reason) => closed.TrySetResult(reason);
        int connections = relay.Connections;

        await desktop.SetControlAllowedAsync(false);

        Assert.That(await closed.Task.WaitAsync(s_timeout), Is.EqualTo("Control from a phone was turned off."));
        Assert.That(desktop.Status, Is.EqualTo(RemoteRelayStatus.Online));
        Assert.That(relay.Connections, Is.EqualTo(connections), "the relay socket stays open while signed in");
        var viaRelay = await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));
        Assert.That(viaRelay!.Reason, Is.EqualTo(RemoteRejectReason.ControlOff));

        // Turned off: a DataChannel that reaches the desktop is refused too.
        var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
        Task accept = desktop.AcceptAsync(hostEnd);
        var client = new RemoteClient(phone.Identity, desktop.PublicKey!, new RemoteClientOptions { Info = new("x", "1") });
        var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => client.ConnectAsync(clientEnd));
        await accept.WaitAsync(s_timeout);
        Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.ControlOff));

        await desktop.SetControlAllowedAsync(true);
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        // The original phone reconnects over a fresh relay socket, with the post-restart peer list.
        var socket = await relay.ConnectAsync("client", phone.Identity.PublicKey, "Yuto's iPhone");
        await using var freshRelay = new RemoteRelayClient(socket);
        _ = freshRelay.Start();
        await WaitUntilAsync(() => freshRelay.Peers.Any(peer =>
            peer.Role == "host" && peer.Fingerprint == desktop.PublicKey!.Fingerprint));
        var resumed = await phone.Client.ConnectAsync(freshRelay.Open(desktop.PublicKey!.Fingerprint)).WaitAsync(s_timeout);
        Assert.That(resumed.Resumed, Is.False);
        Assert.That(resumed.Session.IsInitialized, Is.True);
    }

    [Test]
    public async Task WhatTheApplicationAddsAfterTheStartIsOffered()
    {
        // The application registers some of its methods while the host starts on another thread.
        await using var relay = new FakeRelay();
        var capabilities = new List<string> { "early" };
        var store = new RemoteDeviceStore(_directory);
        await using var desktop = new RemoteDesktopHost(store, new RemoteDesktopHostOptions
        {
            ConnectRelay = (key, _) => relay.ConnectAsync("host", key, "Studio Mac", "macOS"),
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = capabilities,
        });
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        capabilities.Add("late");

        using var identity = RemoteIdentity.Create();
        Trust(store, identity);
        var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
        Task accept = desktop.AcceptAsync(hostEnd);
        await using var client = new RemoteClient(identity, desktop.PublicKey!,
            new RemoteClientOptions { Info = new("x", "1"), Capabilities = ["early", "late"] });
        var connection = await client.ConnectAsync(clientEnd).WaitAsync(s_timeout);
        await accept.WaitAsync(s_timeout);

        Assert.That(connection.Session.Capabilities, Is.EqualTo(new[] { "early", "late" }));
    }

    [Test]
    public async Task RelayStartsOpenWhileControlStartsOff()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        await using var desktop = CreateDesktop(relay, store);
        desktop.Start(allowControl: false);
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);
        Trust(store, phone.Identity);

        var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));

        Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.ControlOff));
        Assert.That(desktop.PublicKey, Is.Not.Null, "a signed-in desktop has its key even while control is off");
        Assert.That(relay.Online(), Does.Contain("Studio Mac"));
    }

    [Test]
    public async Task ADesktopThatNeverAllowsControlKeepsNoKey()
    {
        await using var relay = new FakeRelay();
        await using (var desktop = CreateDesktop(relay))
        {
            Assert.That(desktop.PublicKey, Is.Null);
            var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
            await desktop.AcceptAsync(hostEnd).WaitAsync(s_timeout);
            Assert.That(await clientEnd.ReceiveAsync(CancellationToken.None).AsTask().WaitAsync(s_timeout), Is.Null,
                "a DataChannel is closed at once");
        }

        Assert.That(Directory.Exists(_directory) ? Directory.GetFiles(_directory) : [], Is.Empty);
        Assert.That(relay.Connections, Is.Zero);
    }

    [Test]
    public async Task AKeyThatCannotBeSavedKeepsRetryingInsteadOfFailing()
    {
        // A folder where the key file belongs makes every write fail, as a full or read-only disk would.
        Directory.CreateDirectory(Path.Combine(_directory, "identity.key"));
        await using var relay = new FakeRelay();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        await using var desktop = CreateDesktop(relay, onError: errors.Enqueue);

        desktop.Start();
        await WaitUntilAsync(() => errors.Count >= 2);

        Assert.That(desktop.PublicKey, Is.Null);
        Assert.That(desktop.Status, Is.Not.EqualTo(RemoteRelayStatus.Online));
        Assert.That(relay.Connections, Is.Zero);
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty, "failed attempts leave no temporary files");

        // Once the key can be written, the next attempt connects.
        Directory.Delete(Path.Combine(_directory, "identity.key"));
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        Assert.That(desktop.PublicKey, Is.Not.Null);
    }

    [Test]
    public async Task StoppingClosesTheRelaySocketAndTheSessions()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        await using var desktop = CreateDesktop(relay, store);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);
        Trust(store, phone.Identity);
        var connection = await phone.ConnectAsync(desktop.PublicKey!).WaitAsync(s_timeout);

        await desktop.StopAsync();

        Assert.That(desktop.Status, Is.EqualTo(RemoteRelayStatus.Stopped));
        await WaitUntilAsync(() => connection.Session.IsClosed);
        await WaitUntilAsync(() => !relay.Online().Contains("Studio Mac"));
    }

    [Test]
    public async Task TheDesktopReconnectsAndThePhoneResumes()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        await using var desktop = CreateDesktop(relay, store);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);
        Trust(store, phone.Identity);
        var first = await phone.ConnectAsync(desktop.PublicKey!).WaitAsync(s_timeout);

        // Beutl Web drops every socket. The desktop comes back by itself; the phone reconnects with its session.
        relay.Refuse = true;
        await relay.DropAllAsync();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Retrying);
        relay.Refuse = false;
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await phone.Relay.DisposeAsync();
        var socket = await relay.ConnectAsync("client", phone.Identity.PublicKey, "Yuto's iPhone");
        await using var relayAgain = new RemoteRelayClient(socket);
        _ = relayAgain.Start();
        await WaitUntilAsync(() => relayAgain.Peers.Count == 1);
        var resumed = await phone.Client.ConnectAsync(relayAgain.Open(desktop.PublicKey!.Fingerprint)).WaitAsync(s_timeout);

        Assert.That(resumed.Resumed, Is.True);
        Assert.That(resumed.Session, Is.SameAs(first.Session));
        Assert.That(relay.Connections, Is.GreaterThanOrEqualTo(3));
        await phone.Client.DisposeAsync();
        phone.Identity.Dispose();
    }

    [Test]
    public async Task AReplacedDesktopStopsReconnectingUntilControlIsTurnedOnAgain()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        store.SetAllowControl(true);
        await using var first = CreateDesktop(relay, store);
        first.Start();
        await WaitUntilAsync(() => first.Status == RemoteRelayStatus.Online);
        await using var second = CreateDesktop(relay, store);
        second.Start();
        await WaitUntilAsync(() => second.Status == RemoteRelayStatus.Online);

        await WaitUntilAsync(() => first.Status == RemoteRelayStatus.Replaced);
        int connections = relay.Connections;
        await Task.Delay(300);
        Assert.That(first.Status, Is.EqualTo(RemoteRelayStatus.Replaced));
        Assert.That(relay.Connections, Is.EqualTo(connections), "the replaced desktop does not take the relay back");
        Assert.That(second.Status, Is.EqualTo(RemoteRelayStatus.Online));

        // Turning control off and on again takes this computer's key back.
        await first.SetControlAllowedAsync(false);
        await first.SetControlAllowedAsync(true);
        await WaitUntilAsync(() => first.Status == RemoteRelayStatus.Online);
        await WaitUntilAsync(() => second.Status == RemoteRelayStatus.Replaced);
    }

    [Test]
    public async Task TurningControlOffAndOnDuringReplacementReclaimsTheKey()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        store.SetAllowControl(true);
        await using var first = CreateDesktop(relay, store);
        await using var second = CreateDesktop(relay, store);
        first.Start();
        await WaitUntilAsync(() => first.Status == RemoteRelayStatus.Online);

        second.Start();
        await WaitUntilAsync(() => second.Status == RemoteRelayStatus.Online);

        // Toggle without waiting for the first desktop to observe that its socket was replaced.
        await first.SetControlAllowedAsync(false);
        await first.SetControlAllowedAsync(true);

        await WaitUntilAsync(() => first.Status == RemoteRelayStatus.Online);
        await WaitUntilAsync(() => second.Status == RemoteRelayStatus.Replaced);
    }

    [Test]
    public async Task PendingApprovalsAreCapped()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        store.SetAllowControl(true);
        await using var desktop = CreateDesktop(relay, store, maxPendingApprovals: 1);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var first = await ConnectPhoneAsync(relay, desktop.PublicKey!, "First phone");
        var firstRefused = await Assert.ThrowsAsync<RemoteRejectedException>(() => first.ConnectAsync(desktop.PublicKey!));
        Assert.That(firstRefused!.Reason, Is.EqualTo(RemoteRejectReason.ApprovalRequired));
        Assert.That(desktop.PendingApprovals, Has.Count.EqualTo(1));

        await using var second = await ConnectPhoneAsync(relay, desktop.PublicKey!, "Second phone");
        var secondRefused = await Assert.ThrowsAsync<RemoteRejectedException>(() => second.ConnectAsync(desktop.PublicKey!));
        Assert.That(secondRefused!.Reason, Is.EqualTo(RemoteRejectReason.Untrusted));
        Assert.That(desktop.PendingApprovals.Select(request => request.Key),
            Is.EqualTo(new[] { first.Identity.PublicKey }));
    }

    [Test]
    public async Task AFailedApprovalWriteKeepsThePhonePending()
    {
        await using var relay = new FakeRelay();
        var store = new RemoteDeviceStore(_directory);
        store.SetAllowControl(true);
        await using var desktop = CreateDesktop(relay, store);
        desktop.Start();
        await WaitUntilAsync(() => desktop.Status == RemoteRelayStatus.Online);
        await using var phone = await ConnectPhoneAsync(relay, desktop.PublicKey!);
        var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => phone.ConnectAsync(desktop.PublicKey!));
        Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.ApprovalRequired));

        // A folder where state.json belongs makes saving the approval fail.
        string statePath = Path.Combine(_directory, "state.json");
        File.Delete(statePath);
        Directory.CreateDirectory(statePath);
        Assert.That(() => desktop.Approve(phone.Identity.PublicKey),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
        Assert.That(desktop.PendingApprovals.Select(request => request.Key),
            Is.EqualTo(new[] { phone.Identity.PublicKey }), "the phone stays pending so the user can try again");
        Assert.That(store.IsTrusted(phone.Identity.PublicKey), Is.False);
    }
}
