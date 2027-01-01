using System.Collections.Immutable;
using System.Reactive.Linq;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Models;

using SkiaSharp;

namespace Beutl.HeadlessUITests;

/// <summary>
/// The timeline paints cache blocks purely from <see cref="FrameCacheManager.BlocksUpdated"/>, so
/// eviction and option changes both have to be observable.
/// </summary>
[TestFixture]
public class FrameCacheManagerTests
{
    private const int Side = 64;
    private static readonly PixelSize FrameSize = new(Side, Side);
    private const long EntryBytes = Side * Side * 4;

    private static FrameCacheManager NewManager(
        FrameCacheOptions options, long maxSizeBytes = long.MaxValue)
    {
        return new FrameCacheManager(FrameSize, options, Observable.Return(maxSizeBytes))
        {
            IsEnabled = true
        };
    }

    [TestCase(1920, 1080)]
    [TestCase(1080, 1920)]
    [TestCase(101, 57)]
    [TestCase(1, 3)]
    [TestCase(2, 1)]
    [TestCase(1, 1)]
    public void GetSize_RoundsEachScaledDimensionUp(int width, int height)
    {
        var original = new PixelSize(width, height);
        var preview = new PixelSize(320, 180);
        var manual = new FrameCacheOptions(FrameCacheScale.Manual);

        Assert.That(new FrameCacheOptions(FrameCacheScale.Original).GetSize(original), Is.EqualTo(original));
        Assert.That(new FrameCacheOptions((FrameCacheScale)999).GetSize(original), Is.EqualTo(original));
        Assert.That(manual.GetSize(original), Is.EqualTo(original));
        Assert.That((manual with { Size = preview }).GetSize(original), Is.EqualTo(preview));
        Assert.That(new FrameCacheOptions(FrameCacheScale.Half).GetSize(original),
            Is.EqualTo(new PixelSize((width + 1) / 2, (height + 1) / 2)));
        Assert.That(new FrameCacheOptions(FrameCacheScale.Quarter).GetSize(original),
            Is.EqualTo(new PixelSize((width + 3) / 4, (height + 3) / 4)));
    }

    [TestCase(FrameCacheColorType.BGRA, false)]
    [TestCase(FrameCacheColorType.YUV, false)]
    [TestCase(FrameCacheColorType.YUV, true)]
    public void CacheScale_FollowsSnapshotResolution(FrameCacheColorType color, bool linear)
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(ColorType: color)
        {
            PreserveLinearLight = linear
        });

        foreach (var (scale, divisor) in new[] { (FrameCacheScale.Half, 2), (FrameCacheScale.Quarter, 4) })
        {
            manager.Options = manager.Options with { Scale = scale };
            Assert.That(Contains(manager, 0), Is.False);
            foreach (var (width, height) in new[] { (80, 48), (35, 65), (1, 2) })
            {
                using Ref<Bitmap> source = Ref<Bitmap>.Create(CreateFrame(width, height));
                manager.Add(0, source);
                Assert.That(manager.TryGet(0, out Ref<Bitmap>? cached), Is.True);
                using (cached)
                {
                    var expected = new PixelSize((width + divisor - 1) / divisor, (height + divisor - 1) / divisor);
                    Assert.That(new PixelSize(cached!.Value.Width, cached.Value.Height),
                        Is.EqualTo(expected), $"{scale} of {width}x{height}");
                    int bytes = linear ? expected.Width * expected.Height * 8
                        : color == FrameCacheColorType.YUV ? YuvConversion.GetI420BufferSize(expected.Width, expected.Height)
                        : expected.Width * expected.Height * 4;
                    Assert.That(manager.TotalByteCount, Is.EqualTo(bytes), $"{scale} of {width}x{height}");
                }
            }
        }
    }

    private static Bitmap CreateFrame(int width = Side, int height = Side)
    {
        var info = new SKImageInfo(width, height, SKColorType.RgbaF16, SKAlphaType.Premul,
            SKColorSpace.CreateSrgbLinear());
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

    // Adds a frame evaluated when Invalidations gave the given count.
    private static void Add(FrameCacheManager manager, int frame, int invalidations)
    {
        using Ref<Bitmap> source = Ref<Bitmap>.Create(CreateFrame());
        manager.Add(frame, source, default, invalidations);
    }

    private static bool Contains(FrameCacheManager manager, int frame)
    {
        if (!manager.TryGet(frame, out Ref<Bitmap>? cached))
        {
            return false;
        }

        cached.Dispose();
        return true;
    }

    private static int TotalCachedFrames(ImmutableArray<FrameCacheManager.CacheBlock> blocks)
    {
        return blocks.Sum(b => b.Length);
    }

    [Test]
    public void Eviction_ReportsTheReducedBlocksToTheTimeline()
    {
        using FrameCacheManager manager = NewManager(
            new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA),
            maxSizeBytes: EntryBytes * 4);

        const int AddedFrames = 24;
        using var evicted = new ManualResetEventSlim();
        ImmutableArray<FrameCacheManager.CacheBlock> reported = [];
        manager.BlocksUpdated += blocks =>
        {
            // Raised under the manager's lock, so handlers never overlap; keep the first payload
            // to pair with the Set/Wait barrier below.
            if (evicted.IsSet) return;

            reported = blocks;
            evicted.Set();
        };

        for (int i = 0; i < AddedFrames; i++)
        {
            Add(manager, i);
        }

        Assert.That(evicted.Wait(TestLimits.Hang), Is.True,
            "eviction must report the surviving blocks; the timeline has no other source for them.");
        Assert.That(TotalCachedFrames(reported), Is.LessThan(AddedFrames));
    }

    [Test]
    public void ChangingOnlyTheDeletionStrategy_KeepsTheEntries()
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));

        Add(manager, 0);

        // Playback flips this on every start/stop; dropping the cache there would defeat the feature.
        manager.Options = manager.Options with { DeletionStrategy = FrameCacheDeletionStrategy.BackwardBlock };

        Assert.That(Contains(manager, 0), Is.True);
    }

    [TestCase(FrameCacheScale.Half, null)]
    [TestCase(FrameCacheScale.Manual, Side / 2)]
    public void ChangingTheStoredResolution_DropsTheEntries(FrameCacheScale scale, int? manualSide)
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));

        Add(manager, 0);
        Assert.That(Contains(manager, 0), Is.True);

        manager.Options = manager.Options with
        {
            Scale = scale,
            Size = manualSide is { } side ? new PixelSize(side, side) : null
        };

        Assert.That(Contains(manager, 0), Is.False,
            "entries encoded at the previous resolution must not be mixed with new ones.");
    }

    [Test]
    public void ChangingTheColorType_DropsTheEntries()
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));

        Add(manager, 0);

        manager.Options = manager.Options with { ColorType = FrameCacheColorType.YUV };

        Assert.That(Contains(manager, 0), Is.False);
    }

    /// <summary>
    /// The preview draws a cache entry through the same path as a fresh snapshot, so the entry has to
    /// describe its pixels the same way or translucent areas change the moment a frame is cached.
    /// </summary>
    [Test]
    public void RoundTrip_TranslucentFrame_PreservesTheRenderedColors()
    {
        var info = new SKImageInfo(Side, Side, SKColorType.RgbaF16, SKAlphaType.Premul,
            SKColorSpace.CreateSrgbLinear());
        var skBitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(skBitmap))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawRect(new SKRect(0, 0, Side, Side),
                new SKPaint { Color = new SKColor(255, 255, 255, 128), BlendMode = SKBlendMode.Src });
        }

        using var source = new Bitmap(skBitmap);
        using Bitmap expected = source.Convert(BitmapColorType.Bgra8888, colorSpace: BitmapColorSpace.Srgb);

        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));

        using (Ref<Bitmap> reference = Ref<Bitmap>.Create(source.Clone()))
        {
            manager.Add(0, reference);
        }

        Assert.That(manager.TryGet(0, out Ref<Bitmap>? cached), Is.True);
        using (cached)
        {
            Bitmap actual = cached!.Value;
            Assert.That(actual.AlphaType, Is.EqualTo(expected.AlphaType));

            ReadOnlySpan<Bgra8888> expectedPixels = expected.GetPixelSpan<Bgra8888>();
            ReadOnlySpan<Bgra8888> actualPixels = actual.GetPixelSpan<Bgra8888>();
            Bgra8888 e = expectedPixels[Side / 2 * Side + Side / 2];
            Bgra8888 a = actualPixels[Side / 2 * Side + Side / 2];

            Assert.Multiple(() =>
            {
                Assert.That((int)a.A, Is.EqualTo((int)e.A).Within(2), "alpha");
                Assert.That((int)a.R, Is.EqualTo((int)e.R).Within(2), "red");
                Assert.That((int)a.G, Is.EqualTo((int)e.G).Within(2), "green");
                Assert.That((int)a.B, Is.EqualTo((int)e.B).Within(2), "blue");
            });
        }
    }

    [Test]
    public void RoundTrip_UnpremultipliedNativeFrame_PreservesTheRenderedColors()
    {
        // Already BGRA/sRGB, so nothing but the alpha type can send this through the conversion path.
        using var source = new Bitmap(Side, Side, BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul);
        var translucent = new Bgra8888(40, 80, 200, 128);
        source.GetPixelSpan<Bgra8888>().Fill(translucent);

        using Bitmap expected = source.Convert(
            BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);

        using FrameCacheManager manager = NewManager(
            new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));

        using (Ref<Bitmap> reference = Ref<Bitmap>.Create(source.Clone()))
        {
            manager.Add(0, reference);
        }

        Assert.That(manager.TryGet(0, out Ref<Bitmap>? cached), Is.True);
        using (cached)
        {
            Bgra8888 e = expected.GetPixelSpan<Bgra8888>()[Side / 2 * Side + Side / 2];
            Bgra8888 a = cached!.Value.GetPixelSpan<Bgra8888>()[Side / 2 * Side + Side / 2];

            Assert.Multiple(() =>
            {
                Assert.That((int)a.A, Is.EqualTo((int)e.A).Within(2), "alpha");
                Assert.That((int)a.R, Is.EqualTo((int)e.R).Within(2), "red");
                Assert.That((int)a.G, Is.EqualTo((int)e.G).Within(2), "green");
                Assert.That((int)a.B, Is.EqualTo((int)e.B).Within(2), "blue");
            });
        }
    }

    [Test]
    public void AnEntryThatExactlyFitsTheBudget_IsKept()
    {
        using FrameCacheManager manager = NewManager(
            new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA), EntryBytes);

        Add(manager, 0);
        Thread.Sleep(200);

        Assert.That(Contains(manager, 0), Is.True);
    }

    [Test]
    public void ReassigningTheSameOptions_KeepsTheEntries()
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));

        Add(manager, 0);

        manager.Options = manager.Options with { };

        Assert.That(Contains(manager, 0), Is.True);
    }

    [Test]
    public void SwitchingScaleMode_DropsTheEntries_EvenWhenTheLogicalSizesAgree()
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));

        Add(manager, 0);

        // Manual with the frame's own size resolves to the same logical size as Original, but an
        // entry is encoded from the rendered snapshot, whose size is the device size.
        manager.Options = manager.Options with { Scale = FrameCacheScale.Manual, Size = FrameSize };

        Assert.That(Contains(manager, 0), Is.False);
    }

    // A frame evaluated while other frames were invalidated still shows what it should; one whose own frame was
    // invalidated may show what the edit replaced (#5437).
    [TestCase(0, 120, 300, true)]
    [TestCase(0, 120, 30, false)]
    [TestCase(30, 60, 30, false)]
    [TestCase(0, 30, 30, true)]
    public void AFrameEvaluatedAcrossADelete_IsAddedUnlessTheDeletedRangeHoldsIt(int start, int end, int frame, bool added)
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));
        int invalidations = manager.Invalidations;

        manager.DeleteAndUpdateBlocks([(start, end)]);
        Add(manager, frame, invalidations);

        Assert.That(Contains(manager, frame), Is.EqualTo(added));
    }

    [Test]
    public void AFrameEvaluatedAcrossAClear_IsNotAdded()
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));
        int invalidations = manager.Invalidations;

        manager.Clear();
        Add(manager, 300, invalidations);

        Assert.That(Contains(manager, 300), Is.False);
    }

    [Test]
    public void AFrameEvaluatedAcrossAnOptionsChangeThatDropsTheEntries_IsNotAdded()
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));
        int invalidations = manager.Invalidations;

        manager.Options = manager.Options with { ColorType = FrameCacheColorType.YUV };
        Add(manager, 300, invalidations);

        Assert.That(Contains(manager, 300), Is.False);
    }

    [TestCase(FrameCacheManager.RecentInvalidationCount, true)]
    [TestCase(FrameCacheManager.RecentInvalidationCount + 1, false)]
    public void AFrameEvaluatedAcrossDeletesOfOtherFrames_IsAddedWhileTheCacheRemembersThemAll(int deletes, bool added)
    {
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));
        int invalidations = manager.Invalidations;

        for (int i = 0; i < deletes; i++)
        {
            manager.DeleteAndUpdateBlocks([(0, 120)]);
        }

        Add(manager, 300, invalidations);

        Assert.That(Contains(manager, 300), Is.EqualTo(added));
    }

    [TestCase(300, true)]
    [TestCase(30, false)]
    public void AFrameQueuedAcrossADelete_IsAddedUnlessTheDeletedRangeHoldsIt(int frame, bool added)
    {
        // Declared first, so it is still alive when disposing the manager raises BlocksUpdated.
        using var drained = new ManualResetEventSlim();
        using FrameCacheManager manager = NewManager(new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA));
        int invalidations = manager.Invalidations;
        manager.DeleteAndUpdateBlocks([(0, 120)]);
        // The worker publishes the blocks once its queue is empty, whether it added the frame or not.
        manager.BlocksUpdated += _ => drained.Set();

        manager.EnqueueAdd(frame, Ref<Bitmap>.Create(CreateFrame()), default, invalidations);

        Assert.That(drained.Wait(TestLimits.Hang), Is.True);
        Assert.That(Contains(manager, frame), Is.EqualTo(added));
    }

    [Test]
    public void OfTheFramesThatWaitToBeEncoded_TheLatestOnesThatFitAreAdded()
    {
        const int fitting = 6, last = 20;
        int bitmapBytes;
        using (Bitmap bitmap = CreateFrame())
            bitmapBytes = bitmap.ByteCount;
        var options = new FrameCacheOptions(FrameCacheScale.Original, FrameCacheColorType.BGRA);
        // Declared first, so they are still alive when disposing the caches raises BlocksUpdated.
        using var held = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        using var drained = new SemaphoreSlim(0);
        using var budget = new FrameCacheBudget(EntryBytes);
        using var other = new FrameCacheManager(FrameSize, options, Observable.Return(long.MaxValue), budget) { IsEnabled = true };
        using var manager = new FrameCacheManager(FrameSize, options, Observable.Return(long.MaxValue), budget)
        {
            IsEnabled = true,
            MaxPendingAddBytes = bitmapBytes * fitting
        };
        // The first frame takes the place of the one in the other cache, which holds the worker here.
        bool holds = false;
        other.BlocksUpdated += _ =>
        {
            if (!holds) return;
            held.Release();
            release.Wait(TestLimits.Hang);
        };
        manager.BlocksUpdated += _ =>
        {
            if (Contains(manager, last)) drained.Release();
        };

        // What was encoded in the first round takes no room in the second one.
        for (int round = 0; round < 2; round++)
        {
            manager.Clear();
            budget.MaxSize = EntryBytes;
            using (Ref<Bitmap> frame = Ref<Bitmap>.Create(CreateFrame()))
                other.Add(0, frame);
            holds = true;

            manager.EnqueueAdd(0, Ref<Bitmap>.Create(CreateFrame()), default);
            Assert.That(held.Wait(TestLimits.Hang), Is.True);
            holds = false;
            budget.MaxSize = long.MaxValue;
            for (int frame = 1; frame <= last; frame++)
                manager.EnqueueAdd(frame, Ref<Bitmap>.Create(CreateFrame()), default);
            release.Release();

            Assert.That(drained.Wait(TestLimits.Hang), Is.True);
            Assert.That(Enumerable.Range(0, last + 1).Where(frame => Contains(manager, frame)),
                Is.EqualTo(Enumerable.Range(last - fitting + 1, fitting).Prepend(0)));
        }
    }
}
