using System.Reactive.Linq;
using System.Reactive.Subjects;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// The frame caches of every editor share one limit (#5422). Entries of editors that are not on
// screen go first, then the least recently used entries of the editors on screen, and locked frames
// are never evicted.
[TestFixture]
public sealed class FrameCacheBudgetTests
{
    private const int Side = 64;
    private static readonly PixelSize FrameSize = new(Side, Side);
    private const long EntryBytes = Side * Side * 4;

    private static FrameCacheManager NewManager(FrameCacheBudget budget)
    {
        return new FrameCacheManager(
            FrameSize,
            new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA),
            Observable.Return(long.MaxValue),
            budget
        )
        {
            IsEnabled = true,
        };
    }

    private static Bitmap CreateFrame()
    {
        var info = new SKImageInfo(
            Side,
            Side,
            SKColorType.RgbaF16,
            SKAlphaType.Premul,
            SKColorSpace.CreateSrgbLinear()
        );
        var skBitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(skBitmap))
        {
            canvas.Clear(SKColors.Gray);
        }

        return new Bitmap(skBitmap);
    }

    private static void Add(FrameCacheManager manager, int frame)
    {
        using Ref<Bitmap> source = Ref<Bitmap>.Create(CreateFrame());
        manager.Add(frame, source);
    }

    private static bool Contains(FrameCacheManager manager, int frame)
    {
        if (!manager.TryGet(frame, out Ref<Bitmap>? cached))
            return false;

        cached.Dispose();
        return true;
    }

    private static int CachedFrames(FrameCacheManager manager) => manager.CalculateBlocks().Sum(block => block.Length);

    [Test]
    public void One_limit_is_shared_by_every_manager()
    {
        using var maxSize = new BehaviorSubject<long>(EntryBytes * 4);
        using var budget = new FrameCacheBudget(maxSize);
        using FrameCacheManager first = NewManager(budget);
        using FrameCacheManager second = NewManager(budget);

        for (int frame = 0; frame < 3; frame++)
            Add(first, frame);
        for (int frame = 0; frame < 3; frame++)
            Add(second, frame);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(budget.Usage, Is.EqualTo(EntryBytes * 4));
            Assert.That(CachedFrames(first) + CachedFrames(second), Is.EqualTo(4));
            // The four most recent frames survive: first's newest and all of second's.
            Assert.That(Contains(first, 2), Is.True);
            Assert.That(Contains(first, 0), Is.False);
            Assert.That(Contains(first, 1), Is.False);
            Assert.That(Contains(second, 0), Is.True);
            Assert.That(Contains(second, 1), Is.True);
            Assert.That(Contains(second, 2), Is.True);
        }

        maxSize.OnNext(EntryBytes * 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(budget.Usage, Is.EqualTo(EntryBytes * 2));
            Assert.That(CachedFrames(first) + CachedFrames(second), Is.EqualTo(2));
            Assert.That(Contains(first, 2), Is.False);
            Assert.That(Contains(second, 0), Is.False);
            Assert.That(Contains(second, 1), Is.True);
            Assert.That(Contains(second, 2), Is.True);
        }
    }

    [Test]
    public void Off_screen_entries_go_first_and_locked_frames_are_kept()
    {
        using var maxSize = new BehaviorSubject<long>(EntryBytes * 7);
        using var budget = new FrameCacheBudget(maxSize);
        using FrameCacheManager onScreen = NewManager(budget);
        using FrameCacheManager offScreen = NewManager(budget);
        budget.SetOnScreen(offScreen, onScreen: false);

        for (int frame = 0; frame < 3; frame++)
            Add(onScreen, frame);
        onScreen.Lock(0, 1);
        for (int frame = 0; frame < 3; frame++)
            Add(offScreen, frame);
        offScreen.Lock(1, 2);

        // Off-screen entries are newer than the on-screen ones, yet they are evicted first. Their
        // locked frame stays.
        maxSize.OnNext(EntryBytes * 5);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CachedFrames(onScreen), Is.EqualTo(3), "On-screen frames are not touched yet.");
            Assert.That(Contains(offScreen, 0), Is.False);
            Assert.That(Contains(offScreen, 1), Is.True, "A locked off-screen frame is never evicted.");
            Assert.That(Contains(offScreen, 2), Is.False);
            Assert.That(budget.Usage, Is.EqualTo(EntryBytes * 4));
        }

        // Only locked frames remain off screen, so on-screen entries now go in LRU order, skipping
        // the locked one.
        maxSize.OnNext(EntryBytes * 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Contains(onScreen, 0), Is.True, "A locked on-screen frame is never evicted.");
            Assert.That(Contains(onScreen, 1), Is.False);
            Assert.That(Contains(onScreen, 2), Is.False);
            Assert.That(Contains(offScreen, 1), Is.True);
            Assert.That(budget.Usage, Is.EqualTo(EntryBytes * 2));
        }
    }

    [Test]
    public void Moving_an_editor_off_screen_drops_its_frames()
    {
        using var budget = new FrameCacheBudget(EntryBytes * 10);
        using FrameCacheManager manager = NewManager(budget);

        Add(manager, 0);
        Add(manager, 1);
        Assert.That(CachedFrames(manager), Is.EqualTo(2));

        budget.SetOnScreen(manager, onScreen: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CachedFrames(manager), Is.Zero);
            Assert.That(budget.Usage, Is.Zero);
        }
    }

    [Test]
    public void Clear_all_clears_every_registered_manager()
    {
        using var budget = new FrameCacheBudget(EntryBytes * 10);
        using FrameCacheManager first = NewManager(budget);
        using FrameCacheManager second = NewManager(budget);
        Add(first, 0);
        Add(second, 0);

        budget.ClearAllEditorCaches();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CachedFrames(first), Is.Zero);
            Assert.That(CachedFrames(second), Is.Zero);
            Assert.That(budget.Usage, Is.Zero);
        }
    }

    [Test]
    public void A_lowered_max_size_evicts_existing_entries()
    {
        using var budget = new FrameCacheBudget(EntryBytes * 10);
        using FrameCacheManager manager = NewManager(budget);
        for (int frame = 0; frame < 5; frame++)
            Add(manager, frame);

        budget.MaxSize = EntryBytes * 3;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CachedFrames(manager), Is.EqualTo(3));
            Assert.That(Contains(manager, 0), Is.False);
            Assert.That(Contains(manager, 1), Is.False);
            Assert.That(Contains(manager, 4), Is.True);
            Assert.That(budget.MaxSize, Is.EqualTo(EntryBytes * 3));
        }
    }

    [Test]
    public void Accessing_a_frame_refreshes_its_shared_lru_position_and_block_versions_increase()
    {
        using var maxSize = new BehaviorSubject<long>(EntryBytes * 4);
        using var budget = new FrameCacheBudget(maxSize);
        using FrameCacheManager manager = NewManager(budget);
        var versions = new List<long>();
        manager.BlocksUpdatedWithVersion += update => versions.Add(update.Version);

        for (int frame = 0; frame < 4; frame++)
            Add(manager, frame);
        manager.UpdateBlocks();
        Assert.That(Contains(manager, 0), Is.True);

        Add(manager, 4);
        bool keptAccessed = Contains(manager, 0);
        bool keptLater = Contains(manager, 1);
        manager.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keptAccessed, Is.True, "Accessing frame 0 refreshed its LRU position.");
            Assert.That(keptLater, Is.False);
            Assert.That(versions, Is.Not.Empty);
            Assert.That(versions, Is.Ordered, "Published block versions must increase.");
        }
    }

    [Test]
    public async Task Concurrent_adds_and_evictions_keep_the_limit_without_deadlocking()
    {
        using var budget = new FrameCacheBudget(EntryBytes * 8);
        using FrameCacheManager first = NewManager(budget);
        using FrameCacheManager second = NewManager(budget);
        using FrameCacheManager third = NewManager(budget);
        FrameCacheManager[] managers = [first, second, third];
        int notifications = 0;
        foreach (FrameCacheManager manager in managers)
        {
            manager.BlocksUpdated += blocks =>
            {
                // A handler runs outside both the manager and the budget locks.
                _ = manager.CalculateBlocks().Length;
                _ = blocks.Length;
                _ = budget.Usage;
                Interlocked.Increment(ref notifications);
            };
        }

        Task[] tasks =
        [
            .. Enumerable
                .Range(0, 24)
                .Select(index =>
                    Task.Run(() =>
                    {
                        FrameCacheManager manager = managers[index % managers.Length];
                        int baseFrame = index * 100;
                        for (int step = 0; step < 50; step++)
                        {
                            Add(manager, baseFrame + step);
                            if (step % 7 == 0 && manager.TryGet(baseFrame + step, out Ref<Bitmap>? cached))
                                cached.Dispose();
                            if (step % 11 == 0)
                                manager.DeleteAndUpdateBlocks([(baseFrame + step, baseFrame + step + 1)]);
                        }
                    })
                ),
        ];

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(budget.Usage, Is.LessThanOrEqualTo(EntryBytes * 8));
            Assert.That(CachedFrames(first) + CachedFrames(second) + CachedFrames(third), Is.LessThanOrEqualTo(8));
            Assert.That(notifications, Is.GreaterThan(0));
        }
    }
}
