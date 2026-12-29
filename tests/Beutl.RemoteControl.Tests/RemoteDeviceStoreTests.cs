using System.Runtime.Versioning;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

public sealed class RemoteDeviceStoreTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-tests", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void TheKeyPairIsCreatedOnceAndKeptPrivate()
    {
        using var first = new RemoteDeviceStore(_directory).LoadOrCreateIdentity();
        using var second = new RemoteDeviceStore(_directory).LoadOrCreateIdentity();

        Assert.That(second.PublicKey, Is.EqualTo(first.PublicKey));
        if (!OperatingSystem.IsWindows())
        {
            Assert.That(File.GetUnixFileMode(Path.Combine(_directory, "identity.key")),
                Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        }
    }

    [Test]
    public void SettingsAndApprovedPhonesSurviveARestart()
    {
        var store = new RemoteDeviceStore(_directory);
        int changes = 0;
        store.Changed += (_, _) => changes++;
        using var phone = RemoteIdentity.Create();
        using var other = RemoteIdentity.Create();

        store.SetAllowControl(true);
        store.Trust(new RemoteTrustedDevice(phone.PublicKey.Value, "Phone", "iOS 26", DateTimeOffset.UnixEpoch));
        store.Trust(new RemoteTrustedDevice(other.PublicKey.Value, "Tablet", "iPadOS 26", DateTimeOffset.UnixEpoch));
        Assert.That(store.Remove(other.PublicKey.Value), Is.True);
        Assert.That(store.Remove(other.PublicKey.Value), Is.False);

        var restored = new RemoteDeviceStore(_directory);
        Assert.That(restored.AllowControl, Is.True);
        Assert.That(restored.Devices, Is.EqualTo(new[]
        {
            new RemoteTrustedDevice(phone.PublicKey.Value, "Phone", "iOS 26", DateTimeOffset.UnixEpoch)
        }));
        Assert.That(restored.IsTrusted(phone.PublicKey), Is.True);
        Assert.That(restored.IsTrusted(other.PublicKey), Is.False);
        Assert.That(changes, Is.EqualTo(4));
    }

    [Test]
    public void AnotherProcessesChangesAreKept()
    {
        var first = new RemoteDeviceStore(_directory);
        var second = new RemoteDeviceStore(_directory);
        using var phone = RemoteIdentity.Create();

        first.Trust(new RemoteTrustedDevice(phone.PublicKey.Value, "Phone", "iOS", DateTimeOffset.UnixEpoch));
        // The second store read the file before the approval; its own change must not drop it.
        second.SetAllowControl(true);

        var restored = new RemoteDeviceStore(_directory);
        Assert.That(restored.IsTrusted(phone.PublicKey), Is.True);
        Assert.That(restored.AllowControl, Is.True);
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    [Test]
    public void ApprovedPhonesBelongToTheSignedInAccount()
    {
        var store = new RemoteDeviceStore(_directory);
        using var phone = RemoteIdentity.Create();
        store.SetAccount("alice");
        store.SetAllowControl(true);
        store.Trust(new RemoteTrustedDevice(phone.PublicKey.Value, "Phone", "iOS", DateTimeOffset.UnixEpoch));

        var same = new RemoteDeviceStore(_directory);
        same.SetAccount("alice");
        Assert.That(same.IsTrusted(phone.PublicKey), Is.True);

        // Signing out keeps the account's phones; signing in as another account forgets them.
        same.SetAccount(null);
        Assert.That(same.IsTrusted(phone.PublicKey), Is.True);
        same.SetAccount("bob");
        Assert.That(same.Devices, Is.Empty);
        Assert.That(same.IsTrusted(phone.PublicKey), Is.False);
        Assert.That(same.AllowControl, Is.True);
        same.SetAccount("alice");
        Assert.That(same.Devices, Is.Empty, "the earlier account's approvals were forgotten on the change");
        var restored = new RemoteDeviceStore(_directory);
        restored.SetAccount("bob");
        Assert.That(restored.Devices, Is.Empty);
    }

    [Test]
    public void LinkedComputersAreKeptApartFromPhones()
    {
        var store = new RemoteDeviceStore(_directory);
        int changes = 0;
        store.Changed += (_, _) => changes++;
        using var computer = RemoteIdentity.Create();
        var device = new RemoteTrustedDevice(computer.PublicKey.Value, "Studio PC", "Windows", DateTimeOffset.UnixEpoch);
        store.SetAccount("alice");
        // A Beutl from before there were links took the computer for a phone.
        store.Trust(device);

        store.Link(device);

        Assert.That(store.Devices, Is.Empty, "a key belongs to one device");
        var restored = new RemoteDeviceStore(_directory);
        Assert.That(restored.Computers, Is.EqualTo(new[] { device }));
        Assert.That(restored.IsLinked(computer.PublicKey), Is.True);
        Assert.That(restored.IsTrusted(computer.PublicKey), Is.False);

        Assert.That(store.Unlink(computer.PublicKey.Value, tell: true), Is.True);
        Assert.That(store.Unlink(computer.PublicKey.Value, tell: true), Is.False);
        Assert.That(store.IsLinked(computer.PublicKey), Is.False);
        Assert.That(new RemoteDeviceStore(_directory).UnlinkedComputers, Is.EqualTo(new[] { computer.PublicKey.Value }));

        // Linked again before the other computer was told.
        store.Link(device);
        Assert.That(new RemoteDeviceStore(_directory).UnlinkedComputers, Is.Empty);
        Assert.That(changes, Is.EqualTo(4), "each change of the lists is announced once");

        // They belong to the account, as the phones do.
        restored = new RemoteDeviceStore(_directory);
        restored.SetAccount("bob");
        Assert.That(restored.Computers, Is.Empty);
    }

    [Test]
    public void AComputerThatCountsOnALinkIsRememberedUntilThereIsOne()
    {
        var store = new RemoteDeviceStore(_directory);
        using var computer = RemoteIdentity.Create();
        string key = computer.PublicKey.Value;

        store.RememberUnlinked(key);
        store.RememberUnlinked(key);
        Assert.That(new RemoteDeviceStore(_directory).UnlinkedComputers, Is.EqualTo(new[] { key }));

        store.Link(new RemoteTrustedDevice(key, "Studio PC", "Windows", DateTimeOffset.UnixEpoch));
        store.RememberUnlinked(key);
        var restored = new RemoteDeviceStore(_directory);
        Assert.That(restored.UnlinkedComputers, Is.Empty);
        Assert.That(restored.IsLinked(computer.PublicKey), Is.True, "a link that has been made meanwhile stays");
    }

    [Test]
    public void AStateFromBeforeLinksOpens()
    {
        using var phone = RemoteIdentity.Create();
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "state.json"), $$"""
            {
              "allowControl": true,
              "account": "alice",
              "devices": [{ "key": "{{phone.PublicKey.Value}}", "name": "Phone", "platform": "iOS", "approvedAt": "2026-01-01T00:00:00+00:00" }]
            }
            """);

        var store = new RemoteDeviceStore(_directory);

        Assert.That(store.IsTrusted(phone.PublicKey), Is.True);
        Assert.That(store.Computers, Is.Empty);
        Assert.That(store.UnlinkedComputers, Is.Empty);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public void AFailedAccountSwitchDoesNotReenterFromChanged()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Directory write permissions differ on Windows.");
        var store = new RemoteDeviceStore(_directory);
        using var phone = RemoteIdentity.Create();
        store.SetAccount("alice");
        store.SetAllowControl(true);
        store.Trust(new RemoteTrustedDevice(phone.PublicKey.Value, "Phone", "iOS", DateTimeOffset.UnixEpoch));

        UnixFileMode mode = File.GetUnixFileMode(_directory);
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            int changes = 0;
            bool reentered = false;
            store.Changed += (_, _) =>
            {
                changes++;
                if (!reentered)
                {
                    reentered = true;
                    // The service updates on Changed and calls SetAccount for the same account again.
                    store.SetAccount("bob");
                }
            };
            Assert.That(() => store.SetAccount("bob"),
                Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(store.Devices, Is.Empty, "the new account's in-memory list is clear even when the write failed");
            Assert.That(() => store.SetAccount("bob"), Throws.Nothing, "the failed account is remembered in memory");
        }
        finally
        {
            File.SetUnixFileMode(_directory, mode);
        }
    }

    [Test]
    public void ADamagedFileApprovesNobody()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "state.json"), "{ not json");

        var store = new RemoteDeviceStore(_directory);

        Assert.That(store.AllowControl, Is.False);
        Assert.That(store.Devices, Is.Empty);
    }
}
