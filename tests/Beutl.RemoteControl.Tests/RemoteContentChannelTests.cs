using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// The direct connection between two computers and what travels on it, over sockets of this computer.
public sealed class RemoteContentChannelTests
{
    private readonly List<IAsyncDisposable> _cleanup = [];
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public async Task TearDown()
    {
        IAsyncDisposable[] cleanup = [.. _cleanup];
        _cleanup.Clear();
        foreach (IAsyncDisposable item in cleanup) await item.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private RemoteContentFile CreateFile(string name, int size, int seed = 1)
    {
        byte[] contents = new byte[size];
        new Random(seed).NextBytes(contents);
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, contents);
        return new RemoteContentFile(new RemoteContent(Convert.ToHexStringLower(SHA256.HashData(contents)), size), path);
    }

    private RemoteContentFile Target(RemoteContentFile source) => source with { Path = Path.Combine(_directory, "received", Path.GetFileName(source.Path)) };

    private async Task<(RemoteContentStream Host, RemoteContentStream Client)> ConnectAsync(bool hostListens = true, Func<Stream, Stream>? wrap = null)
    {
        var route = new RemoteContentRoute { OnlyAddress = IPAddress.Loopback, DialTimeout = TestLimits.Hang, Wrap = wrap ?? (stream => stream) };
        var secret = RemoteContentSecret.Create();
        using RemoteContentRoute.Listener listener = route.Listen();
        Task<RemoteContentStream?> listening = listener.AcceptAsync(secret, isHost: hostListens, TestLimits.Hang, default);
        Task<RemoteContentStream?> dialing = route.DialAsync(listener.Addresses, listener.Port, secret, isHost: !hostListens, default);
        RemoteContentStream listened = (await listening)!, dialed = (await dialing)!;
        return hostListens ? (listened, dialed) : (dialed, listened);
    }

    // The first one has the files and the second one gets them.
    private async Task<(RemoteContentChannel Source, RemoteContentChannel Receiver)> OpenAsync(IReadOnlyList<RemoteContentFile> files,
        Action<string, long>? served = null, Func<Stream, Stream>? wrap = null)
    {
        var (host, client) = await ConnectAsync(wrap: wrap);
        var source = new RemoteContentChannel(host, hash => files.FirstOrDefault(file => file.Content.Sha256 == hash)?.Path, served);
        var receiver = new RemoteContentChannel(client, _ => null);
        _cleanup.AddRange([source, receiver]);
        return (source, receiver);
    }

    // Takes everything, and remembers what it was told.
    private sealed class RecordingTarget : IRemoteContentTarget
    {
        private readonly ConcurrentDictionary<string, long> _there = new();

        public long Arrived => _there.Values.Sum();

        public ConcurrentQueue<string> Begun { get; } = new();

        public ConcurrentQueue<(string Path, bool IsHere)> Ended { get; } = new();

        public Task<bool> BeginAsync(RemoteContentFile file, CancellationToken cancellationToken)
        {
            Begun.Enqueue(file.Path);
            return Task.FromResult(true);
        }

        public void Arrive(RemoteContentFile file, long there) => _there[file.Path] = there;

        public void End(RemoteContentFile file, bool isHere) => Ended.Enqueue((file.Path, isHere));
    }

    private static void AssertSame(RemoteContentFile source, RemoteContentFile target)
    {
        Assert.That(File.ReadAllBytes(target.Path).AsSpan().SequenceEqual(File.ReadAllBytes(source.Path)), Is.True, Path.GetFileName(source.Path));
        Assert.That(File.Exists(RemotePartialContent.GetPath(target.Path, target.Content)), Is.False);
    }

    [Test]
    public async Task TheComputersMeetWhicheverOneListens([Values] bool hostListens)
    {
        var (host, client) = await ConnectAsync(hostListens);
        await using (host)
        await using (client)
        {
            await host.SendAsync(RemoteContentRecord.Data, "from the host"u8.ToArray(), default);
            await client.SendAsync(RemoteContentRecord.Data, "from the client"u8.ToArray(), default);
            Assert.That((await client.ReceiveAsync(default))!.Value.Payload.ToArray(), Is.EqualTo("from the host"u8.ToArray()));
            Assert.That((await host.ReceiveAsync(default))!.Value.Payload.ToArray(), Is.EqualTo("from the client"u8.ToArray()));
        }
    }

    [Test]
    public async Task NobodyGetsInWithoutTheSecret([Values] bool knowsTheId)
    {
        var route = new RemoteContentRoute { OnlyAddress = IPAddress.Loopback, DialTimeout = TestLimits.Hang };
        var secret = RemoteContentSecret.Create();
        var guess = RemoteContentSecret.Create();
        if (knowsTheId) guess = guess with { Id = secret.Id };
        using RemoteContentRoute.Listener listener = route.Listen();
        Task<RemoteContentStream?> listening = listener.AcceptAsync(secret, isHost: true, TestLimits.Hang, default);

        Assert.That(await route.DialAsync(listener.Addresses, listener.Port, guess, isHost: false, default), Is.Null);
        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, listener.Port);

        // The right computer still does.
        await using RemoteContentStream? client = await route.DialAsync(listener.Addresses, listener.Port, secret, isHost: false, default);
        Assert.That(client, Is.Not.Null);
        await using RemoteContentStream? host = await listening;
        Assert.That(host, Is.Not.Null);
    }

    [Test]
    public async Task ANumberOfAddressesLeadsToOneConnection()
    {
        var route = new RemoteContentRoute { OnlyAddress = IPAddress.Loopback, DialTimeout = TestLimits.Hang };
        var secret = RemoteContentSecret.Create();
        using RemoteContentRoute.Listener listener = route.Listen();
        Task<RemoteContentStream?> listening = listener.AcceptAsync(secret, isHost: true, TestLimits.Hang, default);

        await using RemoteContentStream? client = await route.DialAsync(["not an address", .. Enumerable.Repeat("127.0.0.1", 8)], listener.Port, secret, isHost: false, default);
        await using RemoteContentStream? host = await listening;

        await client!.SendAsync(RemoteContentRecord.Data, new byte[] { 7 }, default);
        Assert.That((await host!.ReceiveAsync(default))!.Value.Payload.ToArray(), Is.EqualTo(new byte[] { 7 }));
    }

    // The computer that listens on Windows, or connects on macOS, may ask its user first.
    [TestCase(false, "macOS 27.2.1", true)]
    [TestCase(true, "macOS 27.2.1", true)]
    [TestCase(true, "Ubuntu 26.04 LTS", true)]
    [TestCase(false, "Ubuntu 26.04 LTS", false)]
    [TestCase(false, "Windows 10.0.26100.0", false)]
    [TestCase(true, "Windows 10.0.26100.0", false)]
    public void AComputerThatAsksItsUserIsTheOneThatTheUserIsAt(bool isClientWindows, string host, bool expected)
        => Assert.That(RemoteContentRoute.HostListensFirst(isClientWindows, host), Is.EqualTo(expected));

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(RemoteContentStream.MaxPayload)]
    [TestCase(RemoteContentStream.MaxPayload + 1)]
    [TestCase(5_000_003)]
    public async Task ContentsArriveAsTheyWere(int size)
    {
        RemoteContentFile source = CreateFile("video.mp4", size);
        var (_, receiver) = await OpenAsync([source]);
        var target = new RecordingTarget();

        IReadOnlyList<RemoteContent> missing = await receiver.GetAsync([Target(source)], target, default).WaitAsync(TestLimits.Hang);

        Assert.That(missing, Is.Empty);
        AssertSame(source, Target(source));
        Assert.That(target.Arrived, Is.EqualTo(size));
        Assert.That(target.Ended, Is.EqualTo(new[] { (Target(source).Path, true) }));
    }

    [Test]
    public async Task ManyContentsArriveInBothDirectionsAtOnce()
    {
        RemoteContentFile[] first = [.. Enumerable.Range(0, 200).Select(i => CreateFile($"a{i}", i * 977, i))];
        RemoteContentFile[] second = [.. Enumerable.Range(0, 200).Select(i => CreateFile($"b{i}", i * 613, 1000 + i))];
        var (host, client) = await ConnectAsync();
        await using var one = new RemoteContentChannel(host, hash => first.FirstOrDefault(file => file.Content.Sha256 == hash)?.Path);
        await using var other = new RemoteContentChannel(client, hash => second.FirstOrDefault(file => file.Content.Sha256 == hash)?.Path);

        IReadOnlyList<RemoteContent>[] missing = await Task.WhenAll(
            other.GetAsync([.. first.Select(Target)], new RecordingTarget(), default),
            one.GetAsync([.. second.Select(Target)], new RecordingTarget(), default)).WaitAsync(TestLimits.Hang);

        Assert.That(missing.SelectMany(contents => contents), Is.Empty);
        foreach (RemoteContentFile file in first.Concat(second)) AssertSame(file, Target(file));
    }

    [Test]
    public async Task WhatIsNotThereIsToldAndTheRestArrives()
    {
        RemoteContentFile kept = CreateFile("kept", 300_000, 1), deleted = CreateFile("deleted", 300_000, 2);
        RemoteContentFile shorter = CreateFile("shorter", 300_000, 3), other = CreateFile("other", 300_000, 4), last = CreateFile("last", 10, 5);
        var unknown = new RemoteContentFile(new RemoteContent(new string('a', 64), 5), Path.Combine(_directory, "unknown"));
        File.Delete(deleted.Path);
        File.WriteAllBytes(shorter.Path, new byte[100]);
        File.WriteAllBytes(other.Path, new byte[300_000]);
        int served = 0;
        var (source, receiver) = await OpenAsync([kept, deleted, shorter, other, last], (hash, _) =>
        {
            if (hash == other.Content.Sha256) Interlocked.Increment(ref served);
        });

        IReadOnlyList<RemoteContent> missing = await receiver.GetAsync(
            [Target(kept), Target(deleted), Target(unknown), Target(shorter), Target(other), Target(last)], new RecordingTarget(), default).WaitAsync(TestLimits.Hang);

        Assert.That(missing, Is.EqualTo(new[] { deleted.Content, unknown.Content, shorter.Content, other.Content }));
        AssertSame(kept, Target(kept));
        AssertSame(last, Target(last));
        Assert.That(File.Exists(Target(other).Path), Is.False);
        // Something else arrived in full. It must not be what the next attempt goes on from.
        Assert.That(File.Exists(RemotePartialContent.GetPath(Target(other).Path, other.Content)), Is.False);
        await receiver.DisposeAsync();
        await source.DisposeAsync();
        Assert.That(served, Is.EqualTo(2), "nothing was there before, so sending it again does not help");
    }

    [Test]
    public async Task AFileThatEndsEarlyIsMissing()
    {
        // The file becomes shorter once a part of it has been sent.
        RemoteContentFile source = CreateFile("video.mp4", 20 * RemoteContentStream.MaxPayload), next = CreateFile("next", 1000, 2);
        var (_, receiver) = await OpenAsync([source, next], (hash, sent) =>
        {
            if (hash != source.Content.Sha256 || sent != RemoteContentStream.MaxPayload) return;
            using FileStream file = new(source.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            file.SetLength(3 * RemoteContentStream.MaxPayload);
        });

        IReadOnlyList<RemoteContent> missing = await receiver.GetAsync([Target(source), Target(next)], new RecordingTarget(), default).WaitAsync(TestLimits.Hang);

        Assert.That(missing, Is.EqualTo(new[] { source.Content }));
        AssertSame(next, Target(next));
    }

    [Test]
    public async Task WhatArrivedEarlierIsNotSentAgain()
    {
        RemoteContentFile source = CreateFile("video.mp4", 3_000_000), target = Target(source);
        Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
        File.WriteAllBytes(RemotePartialContent.GetPath(target.Path, target.Content), File.ReadAllBytes(source.Path)[..2_900_000]);
        var sent = new ConcurrentQueue<long>();
        var (_, receiver) = await OpenAsync([source], (_, there) => sent.Enqueue(there));
        var told = new RecordingTarget();

        Assert.That(await receiver.GetAsync([target], told, default).WaitAsync(TestLimits.Hang), Is.Empty);

        AssertSame(source, target);
        // The sender counts what it has sent after that has arrived.
        Assert.That(await TestLimits.UntilAsync(() => !sent.IsEmpty), Is.True);
        Assert.That(sent, Is.EqualTo(new[] { 3_000_000L }), "one record with the last 100,000 bytes");
        Assert.That(told.Arrived, Is.EqualTo(3_000_000));
    }

    [TestCase(2_900_000, 100)] // a byte in it is wrong, as after a power cut
    [TestCase(3_000_000, 2_999_999)] // it is complete, but nobody has checked it
    [TestCase(3_500_000, -1)] // it is longer than it can be
    public async Task WhatArrivedDamagedIsSentAgainInFull(int length, int wrong)
    {
        RemoteContentFile source = CreateFile("video.mp4", 3_000_000), target = Target(source);
        byte[] partial = [.. File.ReadAllBytes(source.Path), .. new byte[length]];
        if (wrong >= 0) partial[wrong] ^= 1;
        Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
        File.WriteAllBytes(RemotePartialContent.GetPath(target.Path, target.Content), partial[..length]);
        RemoteContentFile next = CreateFile("next", 1000, 2);
        var (_, receiver) = await OpenAsync([source, next]);
        var told = new RecordingTarget();

        Assert.That(await receiver.GetAsync([target, Target(next)], told, default).WaitAsync(TestLimits.Hang), Is.Empty);

        AssertSame(source, target);
        AssertSame(next, Target(next));
        Assert.That(told.Arrived, Is.EqualTo(3_001_000));
        // Another transfer that waits for the same contents may begin in between.
        Assert.That(told.Ended.Where(ended => ended.Path == target.Path).Select(ended => ended.IsHere), Is.EqualTo(wrong >= 0 ? new[] { false, true } : [true]));
    }

    [Test]
    public async Task ADroppedConnectionIsToldAndTheNextOneGoesOn()
    {
        RemoteContentFile[] sources = [CreateFile("small", 1000, 1), CreateFile("video.mp4", 4_000_000, 2), CreateFile("later", 1000, 3)];
        RemoteContentFile[] targets = [.. sources.Select(Target)];
        // It is cut where the contents arrive: what this end has not read yet when the other one is cut can be lost.
        var (_, receiver) = await OpenAsync(sources, wrap: stream => new MeddlingStream(stream) { ReadUntil = 2_000_000 });
        var told = new RecordingTarget();

        Assert.That(async () => await receiver.GetAsync(targets, told, default).WaitAsync(TestLimits.Hang), Throws.InstanceOf<RemoteContentConnectionException>());

        Assert.That(receiver.IsClosed || await TestLimits.UntilAsync(() => receiver.IsClosed), Is.True);
        // The connection can drop before the last one is asked for.
        Assert.That(told.Ended.Select(ended => ended.Path), Is.EquivalentTo(told.Begun));
        Assert.That(told.Ended.Where(ended => ended.IsHere).Select(ended => ended.Path), Is.EqualTo(new[] { targets[0].Path }));
        long there = new FileInfo(RemotePartialContent.GetPath(targets[1].Path, targets[1].Content)).Length;
        Assert.That(there, Is.EqualTo(7 * RemoteContentStream.MaxPayload));

        var first = RemotePair.NewSource<long>();
        var (_, second) = await OpenAsync(sources, (hash, sent) =>
        {
            if (hash == sources[1].Content.Sha256) first.TrySetResult(sent);
        });
        Assert.That(await second.GetAsync(targets[1..], new RecordingTarget(), default).WaitAsync(TestLimits.Hang), Is.Empty);
        Assert.That(await first.Task.WaitAsync(TestLimits.Hang), Is.EqualTo(Math.Min(there + RemoteContentStream.MaxPayload, 4_000_000)));
        foreach (RemoteContentFile source in sources) AssertSame(source, Target(source));
    }

    // Writing can notice it before reading does.
    [Test]
    public async Task AConnectionThatDropsWhileAskingIsToldTheSameWay()
    {
        RemoteContentFile source = CreateFile("video.mp4", 1000);
        // Within the request: what comes before it on this side has 69 bytes.
        var (_, receiver) = await OpenAsync([source], wrap: stream => new MeddlingStream(stream) { CutAfter = 100 });

        Assert.That(async () => await receiver.GetAsync([Target(source)], new RecordingTarget(), default).WaitAsync(TestLimits.Hang),
            Throws.InstanceOf<RemoteContentConnectionException>());
    }

    [Test, Platform(Exclude = "Win"), UnsupportedOSPlatform("windows")]
    public async Task AFileThatIsReplacedStaysAsPrivateAsItWas()
    {
        RemoteContentFile source = CreateFile("video.mp4", 1000), target = Target(source);
        Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
        File.WriteAllText(target.Path, "earlier");
        File.SetUnixFileMode(target.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var (_, receiver) = await OpenAsync([source]);

        await receiver.GetAsync([target], new RecordingTarget(), default).WaitAsync(TestLimits.Hang);

        AssertSame(source, target);
        Assert.That(File.GetUnixFileMode(target.Path), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
    }

    [Test]
    public async Task AChangedByteEndsTheConnection()
    {
        RemoteContentFile source = CreateFile("video.mp4", 2_000_000);
        var (_, receiver) = await OpenAsync([source], wrap: stream => new MeddlingStream(stream) { FlipAt = 1_000_000 });

        Assert.That(async () => await receiver.GetAsync([Target(source)], new RecordingTarget(), default).WaitAsync(TestLimits.Hang),
            Throws.InstanceOf<RemoteContentConnectionException>().With.InnerException.InstanceOf<RemoteProtocolException>());
        Assert.That(File.Exists(Target(source).Path), Is.False);
    }

    [Test]
    public async Task CancellingEndsTheConnection()
    {
        RemoteContentFile source = CreateFile("video.mp4", 3_000_000);
        using var cancel = new CancellationTokenSource();
        var (_, receiver) = await OpenAsync([source], (_, _) => cancel.Cancel());

        Assert.That(async () => await receiver.GetAsync([Target(source)], new RecordingTarget(), cancel.Token).WaitAsync(TestLimits.Hang), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await TestLimits.UntilAsync(() => receiver.IsClosed), Is.True);
        Assert.That(async () => await receiver.GetAsync([Target(source)], new RecordingTarget(), default).WaitAsync(TestLimits.Hang), Throws.InstanceOf<RemoteContentConnectionException>());
    }

    [Test]
    public async Task AFailureOnThisComputerSaysWhatItIs()
    {
        // The file cannot be made, as its folder is a file.
        RemoteContentFile source = CreateFile("video.mp4", 1000), inTheWay = CreateFile("folder", 10, 2);
        var (_, receiver) = await OpenAsync([source]);

        RemoteContentFile target = source with { Path = Path.Combine(inTheWay.Path, "video.mp4") };
        var told = new RecordingTarget();

        Assert.That(async () => await receiver.GetAsync([target], told, default).WaitAsync(TestLimits.Hang),
            Throws.InstanceOf<IOException>().And.Not.InstanceOf<RemoteContentConnectionException>());
        Assert.That(told.Ended, Is.EqualTo(new[] { (target.Path, false) }), "another transfer may be waiting for it");
    }

    [Test]
    public async Task TwoTransfersGetTheSameContentsOnce()
    {
        RemoteContentFile[] sources = [.. Enumerable.Range(0, 20).Select(i => CreateFile($"{i}", 400_000, i))];
        var store = new RemoteContentStore(Path.Combine(_directory, "store"));
        RemoteContentFile[] targets = [.. sources.Select(source => source with { Path = store.GetPath(source.Content) })];
        int complete = 0;
        Action<string, long> served = (_, there) =>
        {
            if (there == 400_000) Interlocked.Increment(ref complete);
        };
        var (one, first) = await OpenAsync(sources, served);
        var (other, second) = await OpenAsync(sources, served);
        RemoteContentChannel[] sent = [one, other];

        IReadOnlyList<RemoteContent>[] missing = await Task.WhenAll(
            first.GetAsync(targets, store, default), second.GetAsync(targets, store, default)).WaitAsync(TestLimits.Hang);

        Assert.That(missing.SelectMany(contents => contents), Is.Empty);
        // Everything that was asked for has been sent once both connections have ended.
        await first.DisposeAsync();
        await second.DisposeAsync();
        foreach (RemoteContentChannel source in sent) await source.DisposeAsync();
        Assert.That(complete, Is.EqualTo(20));
        for (int i = 0; i < sources.Length; i++) AssertSame(sources[i], targets[i]);
    }

    [Test]
    public void TheStoreKnowsWhatIsHere()
    {
        var store = new RemoteContentStore(Path.Combine(_directory, "store"));
        RemoteContentFile full = CreateFile("full", 1000, 1), part = CreateFile("part", 1000, 2), unchecked0 = CreateFile("unchecked", 1000, 3), none = CreateFile("none", 1000, 4);
        Assert.That(store.GetMissing(full.Content), Is.EqualTo(1000), "there is no folder yet");
        Assert.That(store.GetFreeSpace(), Is.GreaterThan(0));
        store.Prune(TimeSpan.Zero);
        Directory.CreateDirectory(Path.Combine(_directory, "store"));
        File.Copy(full.Path, store.GetPath(full.Content));
        File.WriteAllBytes(RemotePartialContent.GetPath(store.GetPath(part.Content), part.Content), new byte[300]);
        File.WriteAllBytes(RemotePartialContent.GetPath(store.GetPath(unchecked0.Content), unchecked0.Content), new byte[1000]);

        Assert.That(new[] { full, part, unchecked0, none }.Select(file => store.GetMissing(file.Content)), Is.EqualTo(new long?[] { null, 700, 0, 1000 }));
        Assert.That(store.GetMissing(full.Content with { Size = 999 }), Is.EqualTo(999), "contents of another size are not these");

        // Asking keeps what is here.
        foreach (string path in Directory.EnumerateFiles(Path.Combine(_directory, "store"))) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-40));
        store.GetMissing(full.Content);
        store.GetMissing(part.Content);
        store.Prune(TimeSpan.FromDays(30));
        Assert.That(Directory.EnumerateFiles(Path.Combine(_directory, "store")),
            Is.EquivalentTo(new[] { store.GetPath(full.Content), RemotePartialContent.GetPath(store.GetPath(part.Content), part.Content) }));
    }

    [TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", 0, true)]
    [TestCase("0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef", 0, false)]
    [TestCase("0123456789abcdef", 0, false)]
    [TestCase("../../../../../../../../../../../../../../../../../../etc/passwd0", 0, false)]
    [TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", -1, false)]
    public void OnlyAHashIsAHash(string sha256, long size, bool expected) => Assert.That(new RemoteContent(sha256, size).IsValid, Is.EqualTo(expected));
}

// Sits between the two ends of a connection, and cuts it or changes what is written.
internal sealed class MeddlingStream(Stream inner) : Stream
{
    private long _written;
    private long _read;

    public long CutAfter { get; init; } = long.MaxValue;

    public long FlipAt { get; init; } = -1;

    public long ReadUntil { get; init; } = long.MaxValue;

    // Nothing more comes after this many bytes, and nothing says so.
    public long StallAfter { get; init; } = long.MaxValue;

    // Nothing comes from the other end any more once it has gone, and nothing says so. What is written goes nowhere.
    public bool HidesEnd { get; init; }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        long start = _written;
        _written += buffer.Length;
        if (_written > CutAfter)
        {
            await inner.WriteAsync(buffer[..(int)(CutAfter - start)], cancellationToken);
            await inner.DisposeAsync();
            throw new IOException("The connection was cut.");
        }
        if (FlipAt >= start && FlipAt < _written)
        {
            byte[] changed = buffer.ToArray();
            changed[FlipAt - start] ^= 1;
            buffer = changed;
        }
        try { await inner.WriteAsync(buffer, cancellationToken); }
        catch (IOException) when (HidesEnd) { }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = 0;
        try { read = await inner.ReadAsync(buffer, cancellationToken); }
        catch (IOException) when (HidesEnd) { }
        if (read == 0 && HidesEnd) await Task.Delay(Timeout.Infinite, cancellationToken);
        _read += read;
        if (_read > StallAfter) await Task.Delay(Timeout.Infinite, cancellationToken);
        if (_read <= ReadUntil) return read;
        await inner.DisposeAsync();
        throw new IOException("The connection was cut.");
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override ValueTask DisposeAsync() => inner.DisposeAsync();
}
