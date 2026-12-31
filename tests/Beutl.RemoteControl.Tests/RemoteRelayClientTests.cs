using System.Net.WebSockets;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

public sealed class RemoteRelayClientTests
{
    private static readonly TimeSpan s_timeout = RemotePair.Timeout;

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
    public async Task FramesTravelBothWaysOnOneConnection()
    {
        await using var relay = new FakeRelay();
        using var desktopKey = RemoteIdentity.Create();
        using var phoneKey = RemoteIdentity.Create();
        await using var desktop = new RemoteRelayClient(await relay.ConnectAsync("host", desktopKey.PublicKey, "Desktop"));
        var opened = RemotePair.NewSource<RemoteRelayTransport>();
        desktop.TransportOpened += transport => opened.TrySetResult(transport);
        _ = desktop.Start();
        await using var phone = new RemoteRelayClient(await relay.ConnectAsync("client", phoneKey.PublicKey, "Phone"));
        _ = phone.Start();
        await WaitUntilAsync(() => desktop.Peers.Count == 1 && phone.Peers.Count == 1);
        Assert.That(phone.Peers.Single().Name, Is.EqualTo("Desktop"));

        var outgoing = phone.Open(desktopKey.PublicKey.Fingerprint);
        await outgoing.SendAsync("one", default);
        await outgoing.SendAsync("two", default);
        var incoming = await opened.Task.WaitAsync(s_timeout);

        Assert.That(incoming.Peer, Is.EqualTo(phoneKey.PublicKey.Fingerprint));
        Assert.That(await incoming.ReceiveAsync(default), Is.EqualTo("one"));
        Assert.That(await incoming.ReceiveAsync(default), Is.EqualTo("two"));
        await incoming.SendAsync("back", default);
        Assert.That(await outgoing.ReceiveAsync(default).AsTask().WaitAsync(s_timeout), Is.EqualTo("back"));

        // Closing one end ends the other.
        await outgoing.DisposeAsync();
        Assert.That(await incoming.ReceiveAsync(default).AsTask().WaitAsync(s_timeout), Is.Null);
    }

    [Test]
    public async Task WhatHasArrivedBeforeTheStartIsHandledWithoutTheLock()
    {
        await using var relay = new FakeRelay();
        using var firstKey = RemoteIdentity.Create();
        using var secondKey = RemoteIdentity.Create();
        await using var first = new RemoteRelayClient(await relay.ConnectAsync("host", firstKey.PublicKey, "First"));
        // The relay has sent the list of the devices by now, so the first read has it at once.
        await using var second = new RemoteRelayClient(await relay.ConnectAsync("host", secondKey.PublicKey, "Second"));
        var seen = RemotePair.NewSource<bool>();
        // Another thread can look at the client meanwhile, as an open list of the devices does.
        second.PeersChanged += () => seen.TrySetResult(Task.Run(() => second.Peers.Count).Wait(s_timeout));

        _ = second.Start();

        Assert.That(await seen.Task.WaitAsync(2 * s_timeout), Is.True, "the handler holds up everyone who asks for the devices");
    }

    [Test]
    public async Task AFrameForADeviceThatIsNotOnlineEndsTheConnection()
    {
        await using var relay = new FakeRelay();
        using var phoneKey = RemoteIdentity.Create();
        using var absent = RemoteIdentity.Create();
        await using var phone = new RemoteRelayClient(await relay.ConnectAsync("client", phoneKey.PublicKey, "Phone"));
        var listed = RemotePair.NewSource<bool>();
        phone.PeersChanged += () => listed.TrySetResult(true);
        _ = phone.Start();
        // The list of the devices, which ends connections to those that are not on it, would come first otherwise.
        await listed.Task.WaitAsync(s_timeout);

        var transport = phone.Open(absent.PublicKey.Fingerprint);
        await transport.SendAsync("hello", default);

        Assert.That(await transport.ReceiveAsync(default).AsTask().WaitAsync(s_timeout), Is.Null);
    }

    [Test]
    public async Task ConnectionsToAPeerThatLeavesEnd()
    {
        await using var relay = new FakeRelay();
        using var desktopKey = RemoteIdentity.Create();
        using var phoneKey = RemoteIdentity.Create();
        var desktop = new RemoteRelayClient(await relay.ConnectAsync("host", desktopKey.PublicKey, "Desktop"));
        _ = desktop.Start();
        await using var phone = new RemoteRelayClient(await relay.ConnectAsync("client", phoneKey.PublicKey, "Phone"));
        _ = phone.Start();
        await WaitUntilAsync(() => phone.Peers.Count == 1);
        var transport = phone.Open(desktopKey.PublicKey.Fingerprint);

        await desktop.DisposeAsync();

        Assert.That(await transport.ReceiveAsync(default).AsTask().WaitAsync(s_timeout), Is.Null);
        await WaitUntilAsync(() => phone.Peers.Count == 0);
    }

    [Test]
    public async Task ADroppedSocketEndsEveryConnection()
    {
        await using var relay = new FakeRelay();
        using var phoneKey = RemoteIdentity.Create();
        using var desktopKey = RemoteIdentity.Create();
        await using var phone = new RemoteRelayClient(await relay.ConnectAsync("client", phoneKey.PublicKey, "Phone"));
        _ = phone.Start();
        var transport = phone.Open(desktopKey.PublicKey.Fingerprint);

        await relay.DropAllAsync();

        await phone.Completion.WaitAsync(s_timeout);
        Assert.That(await transport.ReceiveAsync(default), Is.Null);
        await Assert.ThrowsAsync<IOException>(async () => await transport.SendAsync("late", default));
    }

    [Test]
    public async Task ConnectionsOfAnEarlierSocketEndAsSoonAsASocketCanTellTheirPeer()
    {
        // Every socket takes the place of the one before, so the phone never sees the desktop leave.
        await using var relay = new FakeRelay { MissesClosedSockets = true };
        using var desktopKey = RemoteIdentity.Create();
        using var phoneKey = RemoteIdentity.Create();
        var first = new RemoteRelayClient(await relay.ConnectAsync("host", desktopKey.PublicKey, "Desktop"));
        var opened = RemotePair.NewSource<RemoteRelayTransport>();
        first.TransportOpened += transport => opened.TrySetResult(transport);
        _ = first.Start();
        await using var phone = new RemoteRelayClient(await relay.ConnectAsync("client", phoneKey.PublicKey, "Phone"));
        _ = phone.Start();
        await WaitUntilAsync(() => phone.Peers.Count == 1);
        RemoteRelayTransport transport = phone.Open(desktopKey.PublicKey.Fingerprint);
        await transport.SendAsync("hello", default);
        await opened.Task.WaitAsync(s_timeout);
        await first.DisposeAsync();
        Assert.That(first.LostConnections, Is.EqualTo(new[] { (phoneKey.PublicKey.Fingerprint, transport.Connection) }));

        // This one is gone before it can send anything.
        WebSocket dropped = await relay.ConnectAsync("host", desktopKey.PublicKey, "Desktop");
        dropped.Abort();
        await using var second = new RemoteRelayClient(dropped, first.LostConnections);
        await second.Start().WaitAsync(s_timeout);
        Assert.That(second.LostConnections, Is.EqualTo(first.LostConnections));
        Task<string?> ended = transport.ReceiveAsync(default).AsTask();
        Assert.That(ended.IsCompleted, Is.False);

        var third = new RemoteRelayClient(await relay.ConnectAsync("host", desktopKey.PublicKey, "Desktop"), second.LostConnections);
        _ = third.Start();

        Assert.That(await ended.WaitAsync(s_timeout), Is.Null);
        var arrived = RemotePair.NewSource<RemoteRelayTransport>();
        phone.TransportOpened += transport => arrived.TrySetResult(transport);
        // SendAsync sends the close of an earlier connection before it reads ordinary messages,
        // so a frame that has reached the phone proves the close was dequeued before third ends.
        RemoteRelayTransport later = third.Open(phoneKey.PublicKey.Fingerprint);
        await later.SendAsync("after", default);
        await arrived.Task.WaitAsync(s_timeout);
        await later.DisposeAsync();
        await third.DisposeAsync();
        Assert.That(third.LostConnections, Is.Empty);
    }

    [Test]
    public async Task AFrameTooLargeForTheRelayIsRefusedHere()
    {
        await using var relay = new FakeRelay();
        using var phoneKey = RemoteIdentity.Create();
        await using var phone = new RemoteRelayClient(await relay.ConnectAsync("client", phoneKey.PublicKey, "Phone"));
        _ = phone.Start();
        var transport = phone.Open(phoneKey.PublicKey.Fingerprint);

        await Assert.ThrowsAsync<IOException>(async () => await transport.SendAsync(new string('x', 600 * 1024), default));
        Assert.That(phone.Completion.IsCompleted, Is.False, "the socket stays open");
    }

    [Test]
    public async Task AReplacedSocketReportsTheRelayCloseCode()
    {
        await using var relay = new FakeRelay();
        using var key = RemoteIdentity.Create();
        await using var first = new RemoteRelayClient(await relay.ConnectAsync("host", key.PublicKey, "Desktop"));
        _ = first.Start();
        await using var second = new RemoteRelayClient(await relay.ConnectAsync("host", key.PublicKey, "Desktop 2"));
        _ = second.Start();

        await first.Completion.WaitAsync(s_timeout);
        Assert.That(first.CloseStatus, Is.EqualTo(RemoteRelayClient.ReplacedCloseCode));
        Assert.That(second.CloseStatus, Is.Null);
    }
}
