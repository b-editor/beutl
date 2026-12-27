using System.Net;
using System.Text.Json;
using Beutl.Editor.Components.WebBrowserTab;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class BrowserAdBlockFilterStoreTests
{
    private const string OriginalUrl = "https://filters.example.test/original.txt";
    private const string SelectedUrl = "https://filters.example.test/selected.txt";

    [TestCase(false)]
    [TestCase(true)]
    public async Task ChangedSourcesRefreshMemoryAndDiskCaches(bool restart)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "filters.json");
        using var handler = new ResponseHandler();
        using var client = new HttpClient(handler);
        try
        {
            var store = new BrowserAdBlockFilterStore(path, client);
            await store.UpdateAsync([OriginalUrl], CancellationToken.None);
            if (restart) store = new BrowserAdBlockFilterStore(path, client);
            BrowserAdBlockRules selected = await store.GetAsync([SelectedUrl]);
            Assert.That(handler.Requests, Is.EqualTo(new[] { OriginalUrl, SelectedUrl }));
            AssertSelectedRules(selected);
            using var cache = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.That(cache.RootElement.GetProperty("Urls")[0].GetString(), Is.EqualTo(SelectedUrl));
            Assert.That(await store.GetAsync([SelectedUrl]), Is.SameAs(selected));
            Assert.That(handler.Requests, Has.Count.EqualTo(2));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SelectedSourcesAreRetriedAfterFailedUpdate(bool restart)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "filters.json");
        using var handler = new ResponseHandler();
        using var client = new HttpClient(handler);
        try
        {
            var store = new BrowserAdBlockFilterStore(path, client);
            await store.UpdateAsync([OriginalUrl], CancellationToken.None);
            string originalCache = await File.ReadAllTextAsync(path);
            handler.FailSelected = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => store.UpdateAsync([SelectedUrl], CancellationToken.None));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(originalCache));
            if (restart) store = new BrowserAdBlockFilterStore(path, client);
            handler.FailSelected = false;
            var rules = await store.GetAsync([SelectedUrl]);
            Assert.That(handler.Requests, Is.EqualTo(new[] { OriginalUrl, SelectedUrl, SelectedUrl }));
            AssertSelectedRules(rules);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CacheIsRefreshedOnlyOnceItIsStale(bool stale)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "filters.json");
        TimeSpan age = BrowserAdBlockFilterStore.AutoUpdateInterval + (stale ? TimeSpan.FromHours(1) : -TimeSpan.FromHours(1));
        await BrowserAdBlockTestRules.SeedCacheAsync(path, [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^", DateTimeOffset.UtcNow - age);
        using var handler = new ResponseHandler();
        using var client = new HttpClient(handler);
        try
        {
            var store = new BrowserAdBlockFilterStore(path, client);
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int changes = 0;
            // The cold load publishes the cache once; a stale one is published again by its refresh.
            store.Changed += () => { if (Interlocked.Increment(ref changes) == 2) refreshed.TrySetResult(); };
            BrowserAdBlockRules cached = await store.GetAsync([OriginalUrl]).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(cached.ToWebKitJson(), Is.EqualTo(
                BrowserAdBlockRules.Parse("[Adblock Plus 2.0]\n||original-ad.test^").ToWebKitJson()));
            if (stale)
            {
                await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(store.Current, Is.Not.SameAs(cached));
                Assert.That(store.UpdatedAt, Is.EqualTo(DateTimeOffset.UtcNow).Within(TimeSpan.FromMinutes(1)));
                Assert.That(await store.GetAsync([OriginalUrl]), Is.SameAs(store.Current));
                Assert.That(handler.Requests, Is.EqualTo(new[] { OriginalUrl }));
            }
            else
            {
                Assert.That(handler.Requests, Is.Empty);
                Assert.That(store.Current, Is.SameAs(cached));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task CacheAgeIsCheckedBeforeLoadCompletes()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "filters.json");
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        const string text = "[Adblock Plus 2.0]\n||original-ad.test^";
        await BrowserAdBlockTestRules.SeedCacheAsync(path, [OriginalUrl], text,
            now - BrowserAdBlockFilterStore.AutoUpdateInterval + TimeSpan.FromTicks(1));
        using var handler = new ResponseHandler();
        using var client = new HttpClient(handler);
        try
        {
            // Hold parsing until the clock can observe the exact task returned to the caller.
            var parsed = new TaskCompletionSource<BrowserAdBlockRules>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<BrowserAdBlockRules> load = null!;
            var clock = new CallbackTimeProvider(() =>
            {
                firstRead.TrySetResult(load.IsCompleted);
                return now;
            });
            var store = new BrowserAdBlockFilterStore(path, client, (_, _) => parsed.Task, clock);
            load = store.GetAsync([OriginalUrl]);
            parsed.SetResult(BrowserAdBlockRules.Parse(text));
            await load.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.False);
            Assert.That(handler.Requests, Is.Empty);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class CallbackTimeProvider(Func<DateTimeOffset> read) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => read();
    }

    [Test]
    public async Task LongLivedStoreRefreshesWhenTheCacheAgesOut()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "filters.json");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        await BrowserAdBlockTestRules.SeedCacheAsync(path, [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^", time.GetUtcNow() - BrowserAdBlockFilterStore.AutoUpdateInterval + TimeSpan.FromHours(1));
        using var handler = new ResponseHandler();
        using var client = new HttpClient(handler);
        try
        {
            var store = new BrowserAdBlockFilterStore(path, client, timeProvider: time);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int changes = 0;
            store.Changed += () =>
            {
                int change = Interlocked.Increment(ref changes);
                if (change == 2) second.TrySetResult();
                if (change == 3) third.TrySetResult();
            };
            BrowserAdBlockRules cached = await store.GetAsync([OriginalUrl]).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(handler.Requests, Is.Empty);
            // The same store lives on: once the cache ages past the interval, the next load serves it
            // at once and refreshes, instead of joining the old completed generation forever.
            time.Advance(TimeSpan.FromHours(2));
            Assert.That(await store.GetAsync([OriginalUrl]), Is.SameAs(cached));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
            BrowserAdBlockRules refreshed = store.Current!;
            Assert.That(refreshed, Is.Not.SameAs(cached));
            Assert.That(handler.Requests, Is.EqualTo(new[] { OriginalUrl }));
            time.Advance(BrowserAdBlockFilterStore.AutoUpdateInterval);
            Assert.That(await store.GetAsync([OriginalUrl]), Is.SameAs(refreshed));
            await third.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(handler.Requests, Is.EqualTo(new[] { OriginalUrl, OriginalUrl }));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task FutureCacheTimestampIsTreatedAsStale()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "filters.json");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        // A backward clock correction, or another instance's faster clock on a shared home.
        await BrowserAdBlockTestRules.SeedCacheAsync(path, [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^", time.GetUtcNow() + TimeSpan.FromHours(1));
        using var handler = new ResponseHandler();
        using var client = new HttpClient(handler);
        try
        {
            var store = new BrowserAdBlockFilterStore(path, client, timeProvider: time);
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int changes = 0;
            store.Changed += () => { if (Interlocked.Increment(ref changes) == 2) refreshed.TrySetResult(); };
            await store.GetAsync([OriginalUrl]).WaitAsync(TimeSpan.FromSeconds(10));
            await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(handler.Requests, Is.EqualTo(new[] { OriginalUrl }));
            Assert.That(store.UpdatedAt, Is.EqualTo(time.GetUtcNow()));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void AssertSelectedRules(BrowserAdBlockRules rules)
    {
        var expected = BrowserAdBlockRules.Parse("[Adblock Plus 2.0]\n||selected-ad.test^");
        Assert.That(rules.SupportedCount, Is.EqualTo(1));
        Assert.That(rules.ToWebKitJson(), Is.EqualTo(expected.ToWebKitJson()));
    }

    private sealed class ResponseHandler : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];
        internal bool FailSelected;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            if (FailSelected && url == SelectedUrl) throw new HttpRequestException("Subscription unavailable.");
            string domain = url == SelectedUrl ? "selected-ad.test" : "original-ad.test";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[Adblock Plus 2.0]\n||" + domain + "^")
            });
        }
    }
}
