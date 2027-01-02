using System.Reactive.Subjects;
using Beutl.Graphics.Rendering;
using Beutl.Models;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class FrameStoreTests
{
    private const string Folder = "0123456789abcdef0123456789abcdef";
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Path.Combine(Path.GetTempPath(), "beutl-frame-store", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Test]
    public async Task A_frame_comes_back_as_it_was_also_in_the_next_session()
    {
        StoredFrameName[] names = [Name(1, 0, CacheFormat.Bgra8888), Name(1, 1, CacheFormat.I420), Name(2, 1, CacheFormat.LinearRgbaF16)];
        using (FrameStore store = Open())
        {
            foreach (StoredFrameName name in names)
            {
                CachePayload payload = Fill(name);
                Assert.That(store.Write(Folder, name, payload, new PreviewRenderDiagnostics("careful", name.Frame == 1)), Is.True);
                payload.Release();
                // Before it is on the disk too.
                AssertSame(store, name);
            }

            await store.FlushAsync();
            Assert.That(store.PendingBytes, Is.Zero);
            AssertSame(store, names[0]);
        }

        using FrameStore next = Open();
        await next.FlushAsync();
        Assert.That(next.TotalBytes, Is.EqualTo(Files().Sum(static file => new FileInfo(file).Length)));
        foreach (StoredFrameName name in names)
            AssertSame(next, name);
        Assert.That(next.Contains(Folder, names[0] with { Version = 3 }), Is.False);
    }

    [Test]
    public async Task The_running_size_follows_writes_deletions_and_changes_of_range_and_version()
    {
        var limit = new BehaviorSubject<long>(long.MaxValue);
        using FrameStore store = Open(limit);
        FrameVersions versions = FrameVersions.Create();
        var shape = new SceneFrames.Shape(32, 18, CacheFormat.Bgra8888);
        long Measure(int start, int end) => store.Measure(Folder, versions, shape, start, end);
        await WriteAsync(store, Name(versions[0], 0));
        long first = store.TotalBytes;
        Assert.That(Measure(0, 1), Is.EqualTo(first));
        Assert.That(Measure(0, 2), Is.EqualTo(first));
        await WriteAsync(store, Name(versions[1], 1));
        long second = store.TotalBytes - first;
        Assert.That(Measure(0, 2), Is.EqualTo(first + second));
        await WriteAsync(store, Name(versions[2], 2));
        Assert.That(Measure(0, 3), Is.EqualTo(store.TotalBytes));
        Assert.That(Measure(1, 2), Is.EqualTo(second));
        versions = versions.Change([(1, 2)]);
        Assert.That(Measure(1, 2), Is.Zero);
        Assert.That(Measure(0, 3), Is.EqualTo(store.TotalBytes - second));
        store.Delete(Folder, name => name.Frame == 0);
        Assert.That(Measure(0, 3), Is.EqualTo(store.TotalBytes - second));
        limit.OnNext(1);
        Assert.That(Measure(0, 3), Is.Zero);
    }

    [Test]
    public async Task The_frames_that_were_used_least_recently_go_first()
    {
        var limit = new BehaviorSubject<long>(long.MaxValue);
        using FrameStore store = Open(limit);
        for (int frame = 0; frame < 10; frame++)
            await WriteAsync(store, Name(1, frame));
        AssertSame(store, Name(1, 0));

        limit.OnNext(store.TotalBytes / 2);
        await store.FlushAsync();

        Assert.Multiple(() =>
        {
            Assert.That(store.TotalBytes, Is.LessThanOrEqualTo(limit.Value));
            Assert.That(store.Contains(Folder, Name(1, 0)), Is.True, "It was read just now.");
            Assert.That(store.Contains(Folder, Name(1, 1)), Is.False);
            Assert.That(store.Contains(Folder, Name(1, 9)), Is.True);
            Assert.That(Files().Sum(static file => new FileInfo(file).Length), Is.EqualTo(store.TotalBytes));
        });
    }

    [Test]
    public async Task Without_a_limit_or_room_on_the_disk_nothing_is_written()
    {
        var limit = new BehaviorSubject<long>(long.MaxValue);
        long free = 100;
        using FrameStore store = Open(limit, () => free);
        await WriteAsync(store, Name(1, 0));
        store.WriteState(Folder, "state");

        free = 0;
        await WriteAsync(store, Name(1, 1));
        Assert.That(store.Contains(Folder, Name(1, 1)), Is.False);
        Assert.That(store.HasRoomFor(1), Is.False);

        free = 100;
        limit.OnNext(0);
        await store.FlushAsync();
        Assert.Multiple(() =>
        {
            Assert.That(store.IsEnabled, Is.False);
            Assert.That(store.Contains(Folder, Name(1, 0)), Is.False);
            Assert.That(Files(), Is.Empty, "What there was goes too.");
            Assert.That(store.Write(Folder, Name(1, 2), Fill(Name(1, 2)), default), Is.False);
        });
    }

    [Test]
    public async Task The_room_on_the_disk_is_known_before_the_folder_is_there()
    {
        using var store = new FrameStore(new BehaviorSubject<string>(Path.Combine(_root, "not", "there")), new BehaviorSubject<long>(long.MaxValue)) { MinFreeBytes = 1 };
        await store.FlushAsync();
        Assert.That(store.HasRoomFor(1), Is.True);

        await WriteAsync(store, Name(1, 0));

        AssertSame(store, Name(1, 0));
        Assert.That(Files(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Another_folder_takes_only_the_own_files_of_the_former_one_away()
    {
        string first = Path.Combine(_root, "first"), second = Path.Combine(_root, "second");
        var root = new BehaviorSubject<string>(first);
        using var store = new FrameStore(root, new BehaviorSubject<long>(long.MaxValue), static _ => long.MaxValue);
        await WriteAsync(store, Name(1, 0));
        store.WriteState(Folder, "state");
        await store.FlushAsync();
        string[] others = [Path.Combine(first, "holiday.txt"), Path.Combine(first, Folder, "notes.tmp"), Path.Combine(first, "photos", "a.frame")];
        Directory.CreateDirectory(Path.Combine(first, "photos"));
        foreach (string file in others)
        {
            File.WriteAllText(file, "mine");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        }

        // Another Beutl that lists the folder leaves them too.
        using (var other = new FrameStore(new BehaviorSubject<string>(first), new BehaviorSubject<long>(long.MaxValue), static _ => long.MaxValue))
            await other.FlushAsync();

        root.OnNext(second);
        await WriteAsync(store, Name(1, 1));

        Assert.Multiple(() =>
        {
            Assert.That(Directory.EnumerateFiles(first, "*", SearchOption.AllDirectories), Is.EquivalentTo(others));
            Assert.That(store.Contains(Folder, Name(1, 0)), Is.False);
            Assert.That(Directory.EnumerateFiles(second, "*", SearchOption.AllDirectories).Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task A_file_that_is_damaged_or_gone_counts_as_no_frame()
    {
        using FrameStore store = Open();
        await WriteAsync(store, Name(1, 0));
        await WriteAsync(store, Name(1, 1));
        string[] files = [.. Files().Order()];
        File.WriteAllBytes(files[0], File.ReadAllBytes(files[0])[..20]);
        File.Delete(files[1]);

        for (int frame = 0; frame < 2; frame++)
        {
            Assert.That(store.TryRead(Folder, Name(1, frame), out _, out _), Is.False);
            Assert.That(store.Contains(Folder, Name(1, frame)), Is.False);
        }
    }

    [Test]
    public async Task A_compressed_frame_is_read_as_it_was_and_not_once_its_file_is_changed()
    {
        using FrameStore store = Open();
        var name = new StoredFrameName(1, 0, 320, 180, CacheFormat.Bgra8888);
        CachePayload payload = CachePayloadTests.Create(CachePayloadTests.Gradient(name.Width * 4, name.Height), name.Width, name.Height, name.Format);
        Assert.That(payload.StripLengths, Is.Not.Null);
        store.Write(Folder, name, payload, default);
        await store.FlushAsync();

        Assert.That(store.TryRead(Folder, name, out CachePayload? read, out _), Is.True);
        Assert.That(read!.Data.SequenceEqual(payload.Data), Is.True);
        Assert.That(read.StripLengths, Is.EqualTo(payload.StripLengths));
        read.Release();
        payload.Release();

        byte[] file = File.ReadAllBytes(Files().Single());
        file[^10] ^= 1;
        File.WriteAllBytes(Files().Single(), file);
        Assert.That(store.TryRead(Folder, name, out _, out _), Is.False);
    }

    private FrameStore Open(IObservable<long>? limit = null, Func<long>? free = null)
        => new(new BehaviorSubject<string>(_root), limit ?? new BehaviorSubject<long>(long.MaxValue), _ => free?.Invoke() ?? long.MaxValue) { MinFreeBytes = 50 };

    private string[] Files() => Directory.Exists(_root) ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : [];

    private static StoredFrameName Name(ulong version, int frame, CacheFormat format = CacheFormat.Bgra8888) => new(version, frame, 32, 18, format);

    private static CachePayload Fill(StoredFrameName name)
    {
        CachePayload payload = new(CachePayload.GetPixelLength(name.Width, name.Height, name.Format), name.Width, name.Height, name.Format);
        new Random(HashCode.Combine(name.Version, name.Frame)).NextBytes(payload.Data);
        return payload;
    }

    private static async Task WriteAsync(FrameStore store, StoredFrameName name)
    {
        CachePayload payload = Fill(name);
        store.Write(Folder, name, payload, default);
        payload.Release();
        await store.FlushAsync();
    }

    private static void AssertSame(FrameStore store, StoredFrameName name)
    {
        CachePayload expected = Fill(name);
        Assert.That(store.TryRead(Folder, name, out CachePayload? read, out PreviewRenderDiagnostics _), Is.True);
        Assert.That(read!.Data.SequenceEqual(expected.Data), Is.True);
        Assert.That((read.Width, read.Height, read.Format), Is.EqualTo((name.Width, name.Height, name.Format)));
        read.Release();
        expected.Release();
    }
}
