using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform;
using Avalonia.Threading;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class BrowserAdBlockFilterConcurrencyTests
{
    private const string OriginalUrl = "https://filters.example.test/original.txt";
    private const string SelectedUrl = "https://filters.example.test/selected.txt";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task TwoStoresServeTheStaleCacheAndShareOneRefresh()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        DateTimeOffset stale = DateTimeOffset.UtcNow - TimeSpan.FromDays(2);
        await BrowserAdBlockTestRules.SeedCacheAsync(path, [OriginalUrl], "! old\n||old-ad.test^", stale);
        var started = Completion<bool>();
        var release = Completion<bool>();
        int downloads = 0;
        using var client = new HttpClient(
            new Handler(
                async (_, ct) =>
                {
                    Interlocked.Increment(ref downloads);
                    started.TrySetResult(true);
                    await release.Task.WaitAsync(ct);
                    return Response("fresh");
                }
            )
        );
        var first = new BrowserAdBlockFilterStore(path, client);
        var second = new BrowserAdBlockFilterStore(path, client);
        var firstReady = Refreshed(first);
        var secondReady = Refreshed(second);
        try
        {
            await first.GetAsync([OriginalUrl]).WaitAsync(Timeout);
            await started.Task.WaitAsync(Timeout);
            await second.GetAsync([OriginalUrl]).WaitAsync(Timeout);
            Assert.That(second.UpdatedAt, Is.EqualTo(stale));
            release.SetResult(true);
            await Task.WhenAll(firstReady, secondReady).WaitAsync(Timeout);
            Assert.That(downloads, Is.EqualTo(1));
            Assert.That(second.UpdatedAt, Is.EqualTo(first.UpdatedAt));

            await second.UpdateAsync([OriginalUrl], CancellationToken.None).WaitAsync(Timeout);
            Assert.That(downloads, Is.EqualTo(2), "a manual update still downloads fresh rules");
        }
        finally
        {
            release.TrySetResult(true);
            DeleteRoot(root);
        }

        Task Refreshed(BrowserAdBlockFilterStore store)
        {
            var ready = Completion<bool>();
            store.Changed += () =>
            {
                if (store.UpdatedAt > stale)
                    ready.TrySetResult(true);
            };
            return ready.Task;
        }
    }

    [Test]
    public async Task CancelWhileAnotherStoreHoldsTheLock_DoesNotDownload()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        Directory.CreateDirectory(root);
        var handler = new BrowserAdBlockTestRules.FilterResponseHandler();
        using var client = new HttpClient(handler);
        var store = new BrowserAdBlockFilterStore(path, client);
        try
        {
            using (var held = Configuration.ConfigurationFileLock.TryAcquire(path))
            using (var cancel = new CancellationTokenSource())
            {
                Assert.That(held, Is.Not.Null);
                var update = store.UpdateAsync([OriginalUrl], cancel.Token);
                cancel.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await update.WaitAsync(Timeout));
                Assert.That(handler.Requests, Is.Zero);
            }
            await store.UpdateAsync([OriginalUrl], CancellationToken.None).WaitAsync(Timeout);
            Assert.That(handler.Requests, Is.EqualTo(1));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ConcurrentGetKeepsEachTaskAssociatedWithItsSources(bool sameSources)
    {
        string root = NewRoot();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var response = Completion<HttpResponseMessage>();
        int requests = 0;
        using var client = new HttpClient(
            new Handler(
                (request, _) =>
                {
                    if (Interlocked.Increment(ref requests) == 1)
                    {
                        entered.Set();
                        if (!release.Wait(Timeout))
                            throw new TimeoutException("The first GetAsync call was not released.");
                        return response.Task;
                    }
                    return Task.FromResult(
                        Response(request.RequestUri!.AbsoluteUri == SelectedUrl ? "selected" : "original")
                    );
                }
            )
        );
        var store = new BrowserAdBlockFilterStore(Path.Combine(root, "filters.json"), client);
        Task<BrowserAdBlockRules>? first = null,
            second = null;
        Task caller = Task.Run(() =>
        {
            first = store.GetAsync([OriginalUrl]);
        });
        try
        {
            Assert.That(entered.Wait(Timeout), Is.True);
            string source = sameSources ? OriginalUrl : SelectedUrl;
            second = store.GetAsync([source]);
            release.Set();
            await caller.WaitAsync(Timeout);
            Assert.That(
                store.GetAsync([source]),
                Is.SameAs(second),
                "A late first call must not replace the second call's task."
            );
            if (sameSources)
                Assert.That(first, Is.SameAs(second));
            response.SetResult(Response("original"));
            BrowserAdBlockRules current = await second.WaitAsync(Timeout);
            if (!sameSources)
                await Assert.CatchAsync<OperationCanceledException>(async () => await first!.WaitAsync(Timeout));
            Assert.That(store.Current, Is.SameAs(current));
            Assert.That(requests, Is.EqualTo(sameSources ? 1 : 2));
        }
        finally
        {
            release.Set();
            if (!response.Task.IsCompleted)
                response.SetResult(Response("original"));
            await caller.WaitAsync(Timeout);
            await DrainAsync(first, second);
            DeleteRoot(root);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task LateCacheParsingCannotReplaceANewerUpdateOrStartAStaleDownload(bool sameSources, bool failParsing)
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        string responseVersion = "original";
        var requests = new ConcurrentQueue<string>();
        using var client = new HttpClient(
            new Handler(
                (request, _) =>
                {
                    requests.Enqueue(request.RequestUri!.AbsoluteUri);
                    return Task.FromResult(Response(responseVersion));
                }
            )
        );
        await new BrowserAdBlockFilterStore(path, client).UpdateAsync([OriginalUrl], CancellationToken.None);
        var entered = Completion<bool>();
        var release = Completion<bool>();
        var store = new BrowserAdBlockFilterStore(path, client, async (text, _) =>
        {
            if (text.Contains("original-ad.test", StringComparison.Ordinal))
            {
                entered.TrySetResult(true);
                await release.Task;
                if (failParsing)
                    throw new InvalidDataException("Invalid old cache.");
            }
            return BrowserAdBlockRules.Parse(text);
        });
        var published = new ConcurrentQueue<BrowserAdBlockRules?>();
        store.Changed += () => published.Enqueue(store.Current);
        Task<BrowserAdBlockRules> old = store.GetAsync([OriginalUrl]);
        try
        {
            await entered.Task.WaitAsync(Timeout);
            responseVersion = "selected";
            string selectedUrl = sameSources ? OriginalUrl : SelectedUrl;
            BrowserAdBlockRules latest = await store.UpdateAsync([selectedUrl], CancellationToken.None);
            string saved = await File.ReadAllTextAsync(path);
            DateTimeOffset? updated = store.UpdatedAt;
            release.SetResult(true);
            await DrainAsync(old);
            Assert.Multiple(() =>
            {
                Assert.That(old.IsCanceled, Is.True);
                Assert.That(store.Current, Is.SameAs(latest));
                Assert.That(store.UpdatedAt, Is.EqualTo(updated));
                Assert.That(published, Is.EqualTo(new[] { latest }));
                Assert.That(requests, Is.EqualTo(new[] { OriginalUrl, selectedUrl }));
            });
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(saved));
            Assert.That(await store.GetAsync([selectedUrl]), Is.SameAs(latest));
        }
        finally
        {
            release.TrySetResult(true);
            await DrainAsync(old);
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task SupersededDownloadCannotPublishWhileTheSelectedDownloadIsPending()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        var originalEntered = Completion<bool>();
        var selectedEntered = Completion<bool>();
        var originalResponse = Completion<HttpResponseMessage>();
        var selectedResponse = Completion<HttpResponseMessage>();
        bool seed = true;
        using var client = new HttpClient(
            new Handler(
                (request, _) =>
                {
                    if (seed)
                        return Task.FromResult(Response("seed"));
                    if (request.RequestUri!.AbsoluteUri == OriginalUrl)
                    {
                        originalEntered.TrySetResult(true);
                        return originalResponse.Task;
                    }
                    selectedEntered.TrySetResult(true);
                    return selectedResponse.Task;
                }
            )
        );
        var store = new BrowserAdBlockFilterStore(path, client);
        BrowserAdBlockRules cached = await store.UpdateAsync([OriginalUrl], CancellationToken.None);
        string saved = await File.ReadAllTextAsync(path);
        var published = new ConcurrentQueue<BrowserAdBlockRules?>();
        store.Changed += () => published.Enqueue(store.Current);
        seed = false;
        Task<BrowserAdBlockRules> old = store.UpdateAsync([OriginalUrl], CancellationToken.None);
        Task<BrowserAdBlockRules>? latest = null;
        try
        {
            await originalEntered.Task.WaitAsync(Timeout);
            latest = store.UpdateAsync([SelectedUrl], CancellationToken.None);
            originalResponse.SetResult(Response("original"));
            await selectedEntered.Task.WaitAsync(Timeout);
            await DrainAsync(old);
            Assert.Multiple(() =>
            {
                Assert.That(old.IsCanceled, Is.True);
                Assert.That(store.Current, Is.SameAs(cached));
                Assert.That(published, Is.Empty);
            });
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(saved));
            selectedResponse.SetResult(Response("selected"));
            BrowserAdBlockRules selected = await latest.WaitAsync(Timeout);
            Assert.That(store.Current, Is.SameAs(selected));
            Assert.That(published, Is.EqualTo(new[] { selected }));
        }
        finally
        {
            if (!originalResponse.Task.IsCompleted)
                originalResponse.SetResult(Response("original"));
            if (!selectedResponse.Task.IsCompleted)
                selectedResponse.SetResult(Response("selected"));
            await DrainAsync(old, latest);
            DeleteRoot(root);
        }
    }

    [AvaloniaTest]
    public async Task SessionWaitsForSelectedFiltersWhenItsCacheLoadIsSuperseded()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        using var client = new HttpClient(
            new Handler(
                (request, _) =>
                    Task.FromResult(Response(request.RequestUri!.AbsoluteUri == OriginalUrl ? "original" : "selected"))
            )
        );
        await new BrowserAdBlockFilterStore(path, client).UpdateAsync([OriginalUrl], CancellationToken.None);
        var entered = Completion<bool>();
        var release = Completion<bool>();
        var store = new BrowserAdBlockFilterStore(path, client, async (text, _) =>
        {
            if (text.Contains("original-ad.test", StringComparison.Ordinal))
            {
                entered.TrySetResult(true);
                await release.Task;
            }
            return BrowserAdBlockRules.Parse(text);
        });
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"), adBlockFilters: store);
        profile.UpdateAdBlockListUrls([OriginalUrl]);
        profile.UpdateSettings(BrowserSearchEngine.Google, false, false, true);
        var ready = Completion<BrowserAdBlockRules>();
        var errors = new List<string>();
        var webView = new NativeWebView();
        var destination = new Uri("https://publisher.test/page");
        using var session = new BrowserAdBlockSession(webView, profile, destination, errors.Add, (_, rules) =>
            Task.FromResult<IBrowserAdBlockBackend>(new Backend(() => ready.TrySetResult(rules)))
        );
        Task<BrowserAdBlockRules> old = store.GetAsync([OriginalUrl]);
        try
        {
            session.Attach(new PlatformHandle((nint)1, "test"));
            await entered.Task.WaitAsync(Timeout);
            profile.UpdateAdBlockListUrls([SelectedUrl]);
            BrowserAdBlockRules latest = await store.UpdateAsync([SelectedUrl], CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            Assert.That(session.IsPreparing, Is.True);
            Assert.That(webView.Source.Scheme, Is.EqualTo("about"));
            release.SetResult(true);
            Assert.That(await ready.Task.WaitAsync(Timeout), Is.SameAs(latest));
            Assert.That(errors, Is.Empty);
            Assert.That(webView.Source, Is.EqualTo(destination));
        }
        finally
        {
            release.TrySetResult(true);
            await DrainAsync(old);
            DeleteRoot(root);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task SettingsSyncKeepsAPreparingSessionWaitingForTheSelectedFilters(bool oldLoadFails)
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        using var client = new HttpClient(
            new Handler(
                (request, _) =>
                    Task.FromResult(Response(request.RequestUri!.AbsoluteUri == OriginalUrl ? "original" : "selected"))
            )
        );
        await new BrowserAdBlockFilterStore(path, client).UpdateAsync([OriginalUrl], CancellationToken.None);
        var entered = Completion<bool>();
        var release = Completion<bool>();
        var store = new BrowserAdBlockFilterStore(path, client, async (text, _) =>
        {
            if (text.Contains("original-ad.test", StringComparison.Ordinal))
            {
                entered.TrySetResult(true);
                await release.Task;
                if (oldLoadFails)
                    throw new InvalidDataException("Invalid old cache.");
            }
            return BrowserAdBlockRules.Parse(text);
        });
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"), adBlockFilters: store);
        profile.UpdateAdBlockListUrls([OriginalUrl]);
        profile.UpdateSettings(BrowserSearchEngine.Google, false, false, true);
        var ready = Completion<BrowserAdBlockRules>();
        var errors = new List<string>();
        var webView = new NativeWebView();
        var destination = new Uri("https://publisher.test/page");
        using var session = new BrowserAdBlockSession(webView, profile, destination, errors.Add, (_, rules) =>
            Task.FromResult<IBrowserAdBlockBackend>(new Backend(() => ready.TrySetResult(rules)))
        );
        Task<BrowserAdBlockRules> old = store.GetAsync([OriginalUrl]);
        try
        {
            session.Attach(new PlatformHandle((nint)1, "test"));
            await entered.Task.WaitAsync(Timeout);
            // Unlike the settings page, settings sync replaces the lists without requesting them itself.
            Assert.That(
                profile.ReplaceSettings(BrowserSearchEngine.Google, false, false, true, [SelectedUrl]),
                Is.True
            );
            release.SetResult(true);
            // The first rules applied, before the page opens, are those of the selected lists.
            BrowserAdBlockRules applied = await ready.Task.WaitAsync(Timeout);
            Assert.That(applied, Is.SameAs(await store.GetAsync([SelectedUrl]).WaitAsync(Timeout)));
            Assert.That(errors, Is.Empty);
            Assert.That(webView.Source, Is.EqualTo(destination));
        }
        finally
        {
            release.TrySetResult(true);
            await DrainAsync(old);
            DeleteRoot(root);
        }
    }

    [AvaloniaTest]
    public async Task SessionDiscardsABackendPreparedForSupersededSources()
    {
        string root = NewRoot();
        using var client = new HttpClient(
            new Handler(
                (request, _) =>
                    Task.FromResult(Response(request.RequestUri!.AbsoluteUri == OriginalUrl ? "original" : "selected"))
            )
        );
        var store = new BrowserAdBlockFilterStore(Path.Combine(root, "filters.json"), client);
        BrowserAdBlockRules original = await store.UpdateAsync([OriginalUrl], CancellationToken.None);
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"), adBlockFilters: store);
        profile.UpdateAdBlockListUrls([OriginalUrl]);
        profile.UpdateSettings(BrowserSearchEngine.Google, false, false, true);
        var pending = Completion<IBrowserAdBlockBackend>();
        var prepared = Completion<bool>();
        var ready = Completion<BrowserAdBlockRules>();
        var errors = new List<string>();
        var oldBackend = new Backend(() => { });
        var webView = new NativeWebView();
        var destination = new Uri("https://publisher.test/page");
        using var session = new BrowserAdBlockSession(webView, profile, destination, errors.Add, (_, rules) =>
        {
            if (ReferenceEquals(rules, original))
            {
                prepared.TrySetResult(true);
                return pending.Task;
            }
            return Task.FromResult<IBrowserAdBlockBackend>(new Backend(() => ready.TrySetResult(rules)));
        });
        try
        {
            session.Attach(new PlatformHandle((nint)1, "test"));
            await prepared.Task.WaitAsync(Timeout);
            profile.UpdateAdBlockListUrls([SelectedUrl]);
            BrowserAdBlockRules latest = await store.UpdateAsync([SelectedUrl], CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            pending.SetResult(oldBackend);
            Assert.That(await ready.Task.WaitAsync(Timeout), Is.SameAs(latest));
            Assert.Multiple(() =>
            {
                // A superseded load is caught after enabling its backend, which is then disposed.
                Assert.That(oldBackend.Enabled, Is.True);
                Assert.That(oldBackend.Disposed, Is.True);
                Assert.That(errors, Is.Empty);
                Assert.That(webView.Source, Is.EqualTo(destination));
            });
        }
        finally
        {
            pending.TrySetResult(oldBackend);
            DeleteRoot(root);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task SettingsDoNotReportSupersededRequestsAsDownloadFailures(bool loadCache)
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        var entered = Completion<bool>();
        var release = Completion<bool>();
        bool seed = true;
        using var client = new HttpClient(
            new Handler(
                async (request, _) =>
                {
                    if (!seed && !loadCache && request.RequestUri!.AbsoluteUri == OriginalUrl)
                    {
                        entered.TrySetResult(true);
                        await release.Task;
                    }
                    return Response(request.RequestUri!.AbsoluteUri == OriginalUrl ? "original" : "selected");
                }
            )
        );
        if (loadCache)
            await new BrowserAdBlockFilterStore(path, client).UpdateAsync([OriginalUrl], CancellationToken.None);
        seed = false;
        var store = new BrowserAdBlockFilterStore(path, client, async (text, _) =>
        {
            if (loadCache && text.Contains("original-ad.test", StringComparison.Ordinal))
            {
                entered.TrySetResult(true);
                await release.Task;
            }
            return BrowserAdBlockRules.Parse(text);
        });
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"), adBlockFilters: store);
        profile.UpdateAdBlockListUrls([OriginalUrl]);
        profile.UpdateSettings(BrowserSearchEngine.Google, false, false, loadCache);
        using var vm = new BrowserSettingsPageViewModel(profile, () => null);
        Task old = loadCache ? store.GetAsync([OriginalUrl]) : vm.UpdateFiltersAsync();
        Task<BrowserAdBlockRules>? latest = null;
        try
        {
            await entered.Task.WaitAsync(Timeout);
            profile.UpdateAdBlockListUrls([SelectedUrl]);
            latest = store.UpdateAsync([SelectedUrl], CancellationToken.None);
            release.SetResult(true);
            await latest.WaitAsync(Timeout);
            await DrainAsync(old);
            Dispatcher.UIThread.RunJobs();
            Assert.That(vm.FilterFeedback.Value, Is.Null);
            Assert.That(vm.IsUpdatingFilters.Value, Is.False);
        }
        finally
        {
            release.TrySetResult(true);
            await DrainAsync(old, latest);
            DeleteRoot(root);
        }
    }

    [AvaloniaTest]
    public async Task StaleCacheAppliesAtOnceAndItsRefreshReplacesItWithoutHoldingNavigation()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        await BrowserAdBlockTestRules.SeedCacheAsync(
            path,
            [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^",
            DateTimeOffset.UtcNow - BrowserAdBlockFilterStore.AutoUpdateInterval - TimeSpan.FromHours(1)
        );
        var entered = Completion<bool>();
        var release = Completion<bool>();
        using var client = new HttpClient(
            new Handler(
                async (request, _) =>
                {
                    entered.TrySetResult(true);
                    await release.Task;
                    return Response("refreshed");
                }
            )
        );
        var store = new BrowserAdBlockFilterStore(path, client);
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"), adBlockFilters: store);
        profile.UpdateAdBlockListUrls([OriginalUrl]);
        profile.UpdateSettings(BrowserSearchEngine.Google, false, false, true);
        var cachedReady = Completion<BrowserAdBlockRules>();
        var refreshedReady = Completion<BrowserAdBlockRules>();
        var errors = new List<string>();
        var webView = new NativeWebView();
        var destination = new Uri("https://publisher.test/page");
        BrowserAdBlockRules? cached = null;
        using var session = new BrowserAdBlockSession(webView, profile, destination, errors.Add, (_, rules) =>
            Task.FromResult<IBrowserAdBlockBackend>(
                new Backend(() =>
                {
                    if (cached == null)
                    {
                        cached = rules;
                        cachedReady.TrySetResult(rules);
                    }
                    else
                        refreshedReady.TrySetResult(rules);
                })
            )
        );
        try
        {
            session.Attach(new PlatformHandle((nint)1, "test"));
            // The cached rules go in and the navigation resumes while the refresh is still downloading.
            BrowserAdBlockRules first = await cachedReady.Task.WaitAsync(Timeout);
            Assert.That(webView.Source, Is.EqualTo(destination));
            Assert.That(session.IsPreparing, Is.False);
            Assert.That(await entered.Task.WaitAsync(Timeout), Is.True);
            release.TrySetResult(true);
            BrowserAdBlockRules refreshed = await refreshedReady.Task.WaitAsync(Timeout);
            Assert.That(refreshed, Is.Not.SameAs(first));
            Assert.That(store.Current, Is.SameAs(refreshed));
            Assert.That(errors, Is.Empty);
            Assert.That(webView.Source, Is.EqualTo(destination));
        }
        finally
        {
            release.TrySetResult(true);
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task StaleCacheRefreshYieldsToANewerSubscription()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        await BrowserAdBlockTestRules.SeedCacheAsync(
            path,
            [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^",
            DateTimeOffset.UtcNow - BrowserAdBlockFilterStore.AutoUpdateInterval - TimeSpan.FromHours(1)
        );
        var entered = Completion<bool>();
        var release = Completion<bool>();
        var requests = new ConcurrentQueue<string>();
        using var client = new HttpClient(
            new Handler(
                async (request, _) =>
                {
                    string url = request.RequestUri!.AbsoluteUri;
                    requests.Enqueue(url);
                    if (url == OriginalUrl)
                    {
                        entered.TrySetResult(true);
                        await release.Task;
                        return Response("original");
                    }
                    return Response("selected");
                }
            )
        );
        var store = new BrowserAdBlockFilterStore(path, client);
        var published = new ConcurrentQueue<BrowserAdBlockRules?>();
        store.Changed += () => published.Enqueue(store.Current);
        Task<BrowserAdBlockRules> cached = store.GetAsync([OriginalUrl]);
        try
        {
            BrowserAdBlockRules served = await cached.WaitAsync(Timeout);
            Assert.That(await entered.Task.WaitAsync(Timeout), Is.True);
            // The newer subscription is installed before its download waits for the refresh's lock.
            Task<BrowserAdBlockRules> latest = store.UpdateAsync([SelectedUrl], CancellationToken.None);
            release.TrySetResult(true);
            BrowserAdBlockRules selected = await latest.WaitAsync(Timeout);
            Assert.Multiple(() =>
            {
                Assert.That(store.Current, Is.SameAs(selected));
                Assert.That(published, Is.EqualTo(new[] { served, selected }));
                Assert.That(requests, Is.EqualTo(new[] { OriginalUrl, SelectedUrl }));
            });
            using var cache = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.That(cache.RootElement.GetProperty("Text").GetString(), Does.Contain("selected-ad.test"));
            Assert.That(await store.GetAsync([SelectedUrl]), Is.SameAs(selected));
        }
        finally
        {
            release.TrySetResult(true);
            await DrainAsync(cached);
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task StaleLoadsJoinTheServingGenerationAndAFailedRetryDoesNotSupersedeThem()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        DateTimeOffset updatedAt =
            DateTimeOffset.UtcNow - BrowserAdBlockFilterStore.AutoUpdateInterval - TimeSpan.FromHours(1);
        await BrowserAdBlockTestRules.SeedCacheAsync(
            path,
            [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^",
            updatedAt
        );
        var enteredFirst = Completion<bool>();
        var releaseFirst = Completion<bool>();
        var enteredRetry = Completion<bool>();
        var releaseRetry = Completion<bool>();
        int requests = 0;
        using var client = new HttpClient(
            new Handler(
                async (request, _) =>
                {
                    int attempt = Interlocked.Increment(ref requests);
                    if (attempt == 1)
                    {
                        enteredFirst.TrySetResult(true);
                        await releaseFirst.Task;
                    }
                    else if (attempt == 2)
                    {
                        enteredRetry.TrySetResult(true);
                        await releaseRetry.Task;
                    }
                    throw new HttpRequestException("Subscription unavailable.");
                }
            )
        );
        var store = new BrowserAdBlockFilterStore(path, client);
        try
        {
            Task<BrowserAdBlockRules> serving = store.GetAsync([OriginalUrl]);
            BrowserAdBlockRules cached = await serving.WaitAsync(Timeout);
            Assert.That(await enteredFirst.Task.WaitAsync(Timeout), Is.True);
            // A load during the refresh joins the serving generation instead of replacing it.
            Assert.That(store.GetAsync([OriginalUrl]), Is.SameAs(serving));
            releaseFirst.TrySetResult(true);
            // The failed refresh winds down without an event: keep loading until a load starts the retry.
            using var deadline = new CancellationTokenSource(Timeout);
            while (Volatile.Read(ref requests) < 2 && !deadline.IsCancellationRequested)
            {
                _ = store.GetAsync([OriginalUrl]);
                try
                {
                    await Task.Delay(10, deadline.Token);
                }
                catch (OperationCanceledException) { }
            }
            Assert.That(await enteredRetry.Task.WaitAsync(Timeout), Is.True);
            Task<BrowserAdBlockRules> retryLoad = store.GetAsync([OriginalUrl]);
            Assert.That(retryLoad, Is.SameAs(serving));
            Assert.That(store.GetAsync([OriginalUrl]), Is.SameAs(retryLoad));
            releaseRetry.TrySetResult(true);
            Assert.That(await retryLoad.WaitAsync(Timeout), Is.SameAs(cached));
            Assert.Multiple(() =>
            {
                Assert.That(
                    store.IsSuperseded(retryLoad),
                    Is.False,
                    "A failed retry must not supersede the loads it serves."
                );
                Assert.That(store.Current, Is.SameAs(cached));
                Assert.That(store.UpdatedAt, Is.EqualTo(updatedAt));
                Assert.That(requests, Is.EqualTo(2));
            });
        }
        finally
        {
            releaseFirst.TrySetResult(true);
            releaseRetry.TrySetResult(true);
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task FailedStaleRefreshKeepsTheCachedRulesAndALaterLoadRetries()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        DateTimeOffset updatedAt =
            DateTimeOffset.UtcNow - BrowserAdBlockFilterStore.AutoUpdateInterval - TimeSpan.FromHours(1);
        await BrowserAdBlockTestRules.SeedCacheAsync(
            path,
            [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^",
            updatedAt
        );
        string saved = await File.ReadAllTextAsync(path);
        var first = Completion<bool>();
        var second = Completion<bool>();
        int requests = 0;
        using var client = new HttpClient(
            new Handler(
                (request, _) =>
                {
                    (Interlocked.Increment(ref requests) == 1 ? first : second).TrySetResult(true);
                    throw new HttpRequestException("Subscription unavailable.");
                }
            )
        );
        var store = new BrowserAdBlockFilterStore(path, client);
        try
        {
            BrowserAdBlockRules cached = await store.GetAsync([OriginalUrl]).WaitAsync(Timeout);
            Assert.That(await first.Task.WaitAsync(Timeout), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(store.Current, Is.SameAs(cached));
                Assert.That(store.UpdatedAt, Is.EqualTo(updatedAt));
            });
            // The failed refresh did not fault the serving generation: a later load still gets the
            // cache at once and starts the retry. A failed refresh winds down without any event, so
            // keep loading until the retry is under way: a load landing during the wind-down joins
            // the in-flight refresh and starts nothing.
            using var deadline = new CancellationTokenSource(Timeout);
            while (!second.Task.IsCompleted && !deadline.IsCancellationRequested)
            {
                Assert.That(await store.GetAsync([OriginalUrl]).WaitAsync(Timeout), Is.SameAs(cached));
                try
                {
                    await Task.Delay(10, deadline.Token);
                }
                catch (OperationCanceledException) { }
            }
            Assert.That(second.Task.IsCompleted, Is.True, "A later load must retry the failed refresh.");
            Assert.Multiple(() =>
            {
                Assert.That(requests, Is.EqualTo(2));
                Assert.That(store.Current, Is.SameAs(cached));
                Assert.That(store.UpdatedAt, Is.EqualTo(updatedAt));
            });
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(saved));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task SupersedingSubscriptionCancelsTheObsoleteRefreshDownload()
    {
        string root = NewRoot();
        string path = Path.Combine(root, "filters.json");
        await BrowserAdBlockTestRules.SeedCacheAsync(
            path,
            [OriginalUrl],
            "[Adblock Plus 2.0]\n||original-ad.test^",
            DateTimeOffset.UtcNow - BrowserAdBlockFilterStore.AutoUpdateInterval - TimeSpan.FromHours(1)
        );
        var entered = Completion<bool>();
        var requests = new ConcurrentQueue<string>();
        using var client = new HttpClient(
            new Handler(
                async (request, cancellationToken) =>
                {
                    string url = request.RequestUri!.AbsoluteUri;
                    requests.Enqueue(url);
                    if (url == OriginalUrl)
                    {
                        entered.TrySetResult(true);
                        // Outlives the test timeout unless supersession cancels the refresh's token.
                        await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                        return Response("original");
                    }
                    return Response("selected");
                }
            )
        );
        var store = new BrowserAdBlockFilterStore(path, client);
        var published = new ConcurrentQueue<BrowserAdBlockRules?>();
        store.Changed += () => published.Enqueue(store.Current);
        Task<BrowserAdBlockRules> cached = store.GetAsync([OriginalUrl]);
        try
        {
            BrowserAdBlockRules served = await cached.WaitAsync(Timeout);
            Assert.That(await entered.Task.WaitAsync(Timeout), Is.True);
            BrowserAdBlockRules selected = await store
                .UpdateAsync([SelectedUrl], CancellationToken.None)
                .WaitAsync(Timeout);
            Assert.Multiple(() =>
            {
                Assert.That(store.Current, Is.SameAs(selected));
                Assert.That(published, Is.EqualTo(new[] { served, selected }));
                Assert.That(requests, Is.EqualTo(new[] { OriginalUrl, SelectedUrl }));
            });
        }
        finally
        {
            await DrainAsync(cached);
            DeleteRoot(root);
        }
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private static TaskCompletionSource<T> Completion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage Response(string version) =>
        new(HttpStatusCode.OK) { Content = new StringContent($"[Adblock Plus 2.0]\n||{version}-ad.test^") };

    private static async Task DrainAsync(params Task?[] tasks)
    {
        foreach (Task? task in tasks)
        {
            if (task == null)
                continue;
            try
            {
                await task.WaitAsync(Timeout);
            }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => send(request, cancellationToken);
    }

    private sealed class Backend(Action enable) : IBrowserAdBlockBackend
    {
        internal bool Enabled,
            Disposed;

        public Task EnableAsync()
        {
            Enabled = true;
            enable();
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }
}
