using Beutl.Extensions.FFmpeg.PropertyEditors;

namespace Beutl.UnitTests.Extensions.FFmpeg;

[TestFixture]
public class FFmpegOptionsCacheTests
{
    private static Task<OptionsQueryResult<int>> Ok(params int[] items) =>
        Task.FromResult(new OptionsQueryResult<int>(items, Degraded: false));

    private static Task<OptionsQueryResult<int>> Degraded(params int[] items) =>
        Task.FromResult(new OptionsQueryResult<int>(items, Degraded: true));

    [Test]
    public async Task GetOrQueryAsync_FirstCall_InvokesFactory()
    {
        var cache = new FFmpegOptionsCache<int>();
        int calls = 0;

        OptionsQueryResult<int> result = await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok(44100, 48000);
        });

        Assert.That(calls, Is.EqualTo(1));
        Assert.That(result.Items, Is.EqualTo(new[] { 44100, 48000 }));
        Assert.That(result.Degraded, Is.False);
    }

    [Test]
    public async Task GetOrQueryAsync_SecondCallSameKey_ServesFromCacheWithoutReinvoking()
    {
        var cache = new FFmpegOptionsCache<int>();
        int calls = 0;

        await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok(48000);
        });
        OptionsQueryResult<int> second = await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok(-1);
        });

        // The cached value is returned and the factory is not invoked a second time
        // (this is what stops the editor re-blocking / re-querying the worker on re-selection).
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(second.Items, Is.EqualTo(new[] { 48000 }));
        // A cached entry is authoritative by construction.
        Assert.That(second.Degraded, Is.False);
    }

    [Test]
    public async Task GetOrQueryAsync_DifferentKey_InvokesFactoryAgain()
    {
        var cache = new FFmpegOptionsCache<int>();
        int calls = 0;

        await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok(48000);
        });
        OptionsQueryResult<int> other = await cache.GetOrQueryAsync("mp3", () =>
        {
            calls++;
            return Ok(44100);
        });

        Assert.That(calls, Is.EqualTo(2));
        Assert.That(other.Items, Is.EqualTo(new[] { 44100 }));
    }

    [Test]
    public async Task GetOrQueryAsync_FactoryThrows_NotCached_AndRetriesOnNextCall()
    {
        var cache = new FFmpegOptionsCache<int>();
        int calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetOrQueryAsync("aac", () =>
            {
                calls++;
                return Task.FromException<OptionsQueryResult<int>>(new InvalidOperationException());
            }));

        // A failed query must not be cached, so the next request runs the factory again and can succeed.
        OptionsQueryResult<int> retry = await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok(48000);
        });

        Assert.That(retry.Items, Is.EqualTo(new[] { 48000 }));
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task TryGetCached_ReflectsCacheState()
    {
        var cache = new FFmpegOptionsCache<int>();

        Assert.That(cache.TryGetCached("aac", out _), Is.False);

        await cache.GetOrQueryAsync("aac", () => Ok(48000));

        Assert.That(cache.TryGetCached("aac", out int[]? cached), Is.True);
        Assert.That(cached, Is.EqualTo(new[] { 48000 }));
    }

    [Test]
    public async Task GetOrQueryAsync_DegradedResult_NotCached_AndRetries()
    {
        var cache = new FFmpegOptionsCache<int>();
        int calls = 0;

        // A degraded (worker-fallback) result is surfaced to the caller but must not be pinned in the
        // cache, so the next request re-queries instead of serving the stale fallback forever.
        OptionsQueryResult<int> first = await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Degraded(44100, 48000);
        });

        Assert.That(first.Items, Is.EqualTo(new[] { 44100, 48000 }));
        Assert.That(first.Degraded, Is.True);
        Assert.That(cache.TryGetCached("aac", out _), Is.False);

        OptionsQueryResult<int> second = await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok(48000);
        });

        Assert.That(calls, Is.EqualTo(2));
        Assert.That(second.Items, Is.EqualTo(new[] { 48000 }));
    }

    [Test]
    public async Task GetOrQueryAsync_AuthoritativeEmptyResult_Cached()
    {
        var cache = new FFmpegOptionsCache<int>();
        int calls = 0;

        await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok();
        });

        // An authoritative empty result ("no constrained options") is genuine, so it is cached.
        Assert.That(cache.TryGetCached("aac", out _), Is.True);
        OptionsQueryResult<int> second = await cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return Ok(-1);
        });

        Assert.That(calls, Is.EqualTo(1));
        Assert.That(second.Items, Is.Empty);
    }

    [Test]
    public async Task GetOrQueryAsync_ConcurrentSameKey_SharesSingleInFlightQuery()
    {
        var cache = new FFmpegOptionsCache<int>();
        int calls = 0;
        var gate = new TaskCompletionSource<OptionsQueryResult<int>>();

        Task<OptionsQueryResult<int>> first = cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return gate.Task;
        });
        Task<OptionsQueryResult<int>> second = cache.GetOrQueryAsync("aac", () =>
        {
            calls++;
            return gate.Task;
        });

        gate.SetResult(new OptionsQueryResult<int>([48000], Degraded: false));
        OptionsQueryResult<int>[] results = await Task.WhenAll(first, second);

        // Single-flight: the second caller joins the in-flight query rather than launching its own.
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(results[0].Items, Is.EqualTo(new[] { 48000 }));
        Assert.That(results[1].Items, Is.EqualTo(new[] { 48000 }));
    }

    [Test]
    public async Task GetOrQueryAsync_InFlightJoiner_AlsoSeesDegradedFlag()
    {
        // A joiner shares the in-flight task, so it must observe the same Degraded verdict — otherwise a
        // joiner could apply a degraded (empty) result as authoritative and clobber the user's selection.
        var cache = new FFmpegOptionsCache<int>();
        var gate = new TaskCompletionSource<OptionsQueryResult<int>>();

        Task<OptionsQueryResult<int>> first = cache.GetOrQueryAsync("aac", () => gate.Task);
        Task<OptionsQueryResult<int>> joiner = cache.GetOrQueryAsync("aac", () => Ok(-1));

        gate.SetResult(new OptionsQueryResult<int>([], Degraded: true));
        OptionsQueryResult<int>[] results = await Task.WhenAll(first, joiner);

        Assert.That(results[0].Degraded, Is.True);
        Assert.That(results[1].Degraded, Is.True);
        // And the shared degraded result is not pinned in the cache.
        Assert.That(cache.TryGetCached("aac", out _), Is.False);
    }

    // A query can finish before GetOrQueryAsync registers it. That is rare, so busy loops repeat the case.
    [Test]
    public async Task GetOrQueryAsync_DegradedResultThatFinishedInline_IsQueriedAgain()
    {
        var cache = new FFmpegOptionsCache<int>();
        int replays = 0;

        await Task.WhenAll(
            Enumerable
                .Range(0, 4)
                .Select(loop =>
                    Task.Run(async () =>
                    {
                        for (int i = 0; i < 10_000; i++)
                        {
                            string key = $"{loop}:{i}";
                            await cache.GetOrQueryAsync(key, () => Degraded());
                            bool queried = false;
                            await cache.GetOrQueryAsync(key, () =>
                            {
                                queried = true;
                                return Ok();
                            });
                            if (!queried)
                                Interlocked.Increment(ref replays);
                        }
                    })
                )
        );

        Assert.That(replays, Is.Zero, "A finished query stayed in flight and replayed its degraded result.");
    }

    // The editor reads the cache right after its query. A result that finished inline must therefore be cached too:
    // the cache of Beutl at #2909's commit skipped that write, so the editor showed no options.
    [Test]
    public async Task GetOrQueryAsync_ResultThatFinishedInline_IsCached()
    {
        var cache = new FFmpegOptionsCache<int>(maxCachedEntries: 40_000);
        int misses = 0;

        await Task.WhenAll(
            Enumerable
                .Range(0, 4)
                .Select(loop =>
                    Task.Run(async () =>
                    {
                        for (int i = 0; i < 10_000; i++)
                        {
                            string key = $"{loop}:{i}";
                            await cache.GetOrQueryAsync(key, () => Ok(i));
                            if (!cache.TryGetCached(key, out _))
                                Interlocked.Increment(ref misses);
                        }
                    })
                )
        );

        Assert.That(misses, Is.Zero, "A result that finished before its query was registered was not cached.");
    }

    [Test]
    public async Task Cache_EvictsLeastRecentlyUsed_WhenOverCapacity()
    {
        var cache = new FFmpegOptionsCache<int>(maxCachedEntries: 2);
        await cache.GetOrQueryAsync("a", () => Ok(1));
        await cache.GetOrQueryAsync("b", () => Ok(2));

        // Touch "a" so "b" is now the least-recently-used entry.
        Assert.That(cache.TryGetCached("a", out _), Is.True);

        // Inserting a third key exceeds the cap of 2 and evicts the LRU entry ("b").
        await cache.GetOrQueryAsync("c", () => Ok(3));

        Assert.That(cache.TryGetCached("a", out _), Is.True);
        Assert.That(cache.TryGetCached("c", out _), Is.True);
        Assert.That(cache.TryGetCached("b", out _), Is.False);
    }
}
