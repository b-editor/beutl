using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;

namespace Beutl.UnitTests.Api.SettingsSync;

// The "browser" document (#5190) end to end against the in-memory server: the bookmarks by their address and the
// settings by their name.
[TestFixture]
public sealed class SettingsSyncBrowserTests
{
    private const string Account = SettingsSyncPinsBrowserTestWorld.Account;
    private const string Browser = SettingsSyncPinsBrowserTestWorld.Browser;
    private const string EasyList = BrowserAdBlockFilterStore.EasyListUrl;
    private const string OtherList = "https://lists.example/ads.txt";

    private static readonly Uri s_docs = new("https://docs.beutl.com/");
    private static readonly Uri s_github = new("https://github.com/b-editor/beutl");
    private static readonly Uri s_forum = new("https://forum.example/beutl");
    private static readonly Uri s_blog = new("https://blog.example/");

    private static readonly string s_engineKey = SettingsSyncBrowserDocument.SettingKey(nameof(BrowserProfile.Engine));

    private SettingsSyncPinsBrowserTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncPinsBrowserTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    // A bookmark another environment added arrives at the top, as one added here does. One it renamed keeps its
    // place, and the order is otherwise each environment's own.
    [Test]
    public async Task Two_environments_converge_and_each_keeps_its_own_order()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.Profile.AddBookmark(s_docs, "Docs");
        first.Profile.AddBookmark(s_github, "GitHub");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // In the order they were added on the first environment, the newest at the top.
        Assert.That(second.Profile.Bookmarks, Is.EqualTo(first.Profile.Bookmarks));

        second.Profile.AddBookmark(s_forum, "Forum");
        second.Profile.UpdateSettings(BrowserSearchEngine.Google, true, true, blockAds: true);
        first.Profile.AddBookmark(s_blog, "Blog");
        first.Profile.AddBookmark(s_docs, "Beutl Docs");
        first.Profile.UpdateSettings(BrowserSearchEngine.Bing, false, true);
        first.Profile.UpdateAdBlockListUrls([EasyList, OtherList]);
        await second.SyncAsync();
        await first.SyncAsync();
        await second.SyncAsync();

        var docs = new BrowserBookmark(s_docs.AbsoluteUri, "Beutl Docs");
        var github = new BrowserBookmark(s_github.AbsoluteUri, "GitHub");
        var forum = new BrowserBookmark(s_forum.AbsoluteUri, "Forum");
        var blog = new BrowserBookmark(s_blog.AbsoluteUri, "Blog");
        Assert.Multiple(() =>
        {
            Assert.That(first.Profile.Bookmarks, Is.EqualTo(new[] { forum, docs, blog, github }));
            Assert.That(second.Profile.Bookmarks, Is.EqualTo(new[] { blog, forum, github, docs }));
            foreach (SettingsSyncPinsBrowserTestProcess process in new[] { first, second })
            {
                Assert.That(
                    Settings(process.Profile),
                    Is.EqualTo((BrowserSearchEngine.Bing, false, true, true, $"{EasyList} {OtherList}"))
                );
                Assert.That(process.Outbox, Is.Empty);
            }

            Assert.That(
                _world.CloudEntries().Select(pair => pair.Key).Where(key => key.StartsWith("bookmark/")),
                Is.EquivalentTo(new[] { docs, github, forum, blog }.Select(bookmark => "bookmark/" + bookmark.Url))
            );
            Assert.That(_world.CloudEntries()[s_engineKey]!.GetValue<string>(), Is.EqualTo("Bing"));
        });
    }

    [Test]
    public async Task A_bookmark_removed_on_another_environment_is_removed_here()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.Profile.AddBookmark(s_docs, "Docs");
        first.Profile.AddBookmark(s_github, "GitHub");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(second.BookmarkUrls, Is.EqualTo(new[] { s_github.AbsoluteUri, s_docs.AbsoluteUri }));

        first.Profile.RemoveBookmark(first.Profile.Bookmarks.Single(bookmark => bookmark.Url == s_docs.AbsoluteUri));
        string key = SettingsSyncBrowserDocument.BookmarkKey(s_docs.AbsoluteUri);
        Assert.That(first.Outbox.Select(entry => (entry.Key, entry.Removed)), Is.EqualTo(new[] { (key, true) }));
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().ContainsKey(key), Is.False);
            Assert.That(second.BookmarkUrls, Is.EqualTo(new[] { s_github.AbsoluteUri }));
            Assert.That(
                second.ReopenProfile().Bookmarks.Select(bookmark => bookmark.Url),
                Is.EqualTo(new[] { s_github.AbsoluteUri })
            );
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    // Nothing bookmarked on either side is lost. The choice settles the settings, and the name of a bookmark both have.
    [TestCase(false)]
    [TestCase(true)]
    public async Task Turning_sync_on_keeps_both_sides_bookmarks_and_the_settings_follow_the_choice(bool replaceCloud)
    {
        SettingsSyncEnableChoice choice = replaceCloud
            ? SettingsSyncEnableChoice.ReplaceCloud
            : SettingsSyncEnableChoice.UseCloud;
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.Profile.AddBookmark(s_docs, "Docs");
        first.Profile.AddBookmark(s_github, "GitHub");
        first.Profile.UpdateSettings(BrowserSearchEngine.Bing, false, true, blockAds: true);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        second.Profile.AddBookmark(s_github, "Beutl on GitHub");
        second.Profile.AddBookmark(s_forum, "Forum");
        second.Profile.UpdateSettings(BrowserSearchEngine.Google, true, false, blockAds: false);
        second.Profile.UpdateAdBlockListUrls([OtherList]);
        await second.Service.EnableAsync(choice);
        await first.SyncAsync();

        var docs = new BrowserBookmark(s_docs.AbsoluteUri, "Docs");
        var github = new BrowserBookmark(s_github.AbsoluteUri, replaceCloud ? "Beutl on GitHub" : "GitHub");
        var forum = new BrowserBookmark(s_forum.AbsoluteUri, "Forum");
        (BrowserSearchEngine, bool, bool, bool, string) settings = replaceCloud
            ? (BrowserSearchEngine.Google, true, false, false, OtherList)
            : (BrowserSearchEngine.Bing, false, true, true, EasyList);
        Assert.Multiple(() =>
        {
            Assert.That(first.Profile.Bookmarks, Is.EqualTo(new[] { forum, github, docs }));
            Assert.That(second.Profile.Bookmarks, Is.EqualTo(new[] { docs, forum, github }));
            Assert.That(Settings(first.Profile), Is.EqualTo(settings));
            Assert.That(Settings(second.Profile), Is.EqualTo(settings));
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    // CollectionChanged and SettingsChanged are what an open browser tab and the settings page show a change on.
    [Test]
    public async Task An_apply_raises_what_the_browser_shows_saves_the_profile_and_is_not_recorded()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.Profile.AddBookmark(s_docs, "Docs");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        int edits = 0;
        int bookmarkChanges = 0;
        int settingsChanges = 0;
        second.Profile.Edited += _ => edits++;
        second.Profile.Bookmarks.CollectionChanged += (_, _) => bookmarkChanges++;
        second.Profile.SettingsChanged += () => settingsChanges++;

        first.Profile.AddBookmark(s_github, "GitHub");
        first.Profile.UpdateSettings(BrowserSearchEngine.Bing, true, true);
        await first.SyncAsync();
        int puts = _world.Puts(Browser);
        await second.SyncAsync();
        // Read before the next cycle, which would send a recorded apply and leave the outbox empty again.
        IReadOnlyList<SettingsSyncOutboxEntry> recorded = second.Outbox;
        // The same content again changes nothing.
        await second.SyncAsync();

        BrowserProfile saved = second.ReopenProfile();
        Assert.Multiple(() =>
        {
            Assert.That(second.BookmarkUrls, Is.EqualTo(new[] { s_github.AbsoluteUri, s_docs.AbsoluteUri }));
            Assert.That(second.Profile.Engine, Is.EqualTo(BrowserSearchEngine.Bing));
            Assert.That(bookmarkChanges, Is.EqualTo(1));
            Assert.That(settingsChanges, Is.EqualTo(1));
            Assert.That(saved.Bookmarks, Is.EqualTo(second.Profile.Bookmarks));
            Assert.That(saved.Engine, Is.EqualTo(BrowserSearchEngine.Bing));
            Assert.That(edits, Is.Zero);
            Assert.That(recorded, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(_world.Puts(Browser), Is.EqualTo(puts));
        });
    }

    // The history holds absolute paths of the machine that downloaded.
    [Test]
    public async Task The_download_history_never_leaves_the_machine()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        string firstFile = Path.Combine(first.Process.Home, "downloads", "first-clip.mp4");
        first.Profile.AddBookmark(s_docs, "Docs");
        first.Profile.AddDownload(new Uri("https://media.example/first-clip.mp4"), firstFile);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        string secondFile = Path.Combine(second.Process.Home, "downloads", "second-clip.mp4");
        second.Profile.AddDownload(new Uri("https://media.example/second-clip.mp4"), secondFile);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Profile.AddDownload(new Uri("https://media.example/another-clip.mp4"), firstFile);
        first.Profile.RemoveDownload(first.Profile.Downloads[0]);
        first.Profile.ClearHistory();
        first.Profile.AddDownload(new Uri("https://media.example/first-clip.mp4"), firstFile);
        Assert.That(first.Outbox, Is.Empty);
        first.Profile.AddBookmark(s_github, "GitHub");
        await first.SyncAsync();
        await second.SyncAsync();

        string cloud = _world.Server.Read(Account, Browser)!.ToJsonString();
        Assert.Multiple(() =>
        {
            Assert.That(
                _world
                    .CloudEntries()
                    .Select(pair => pair.Key)
                    .Where(key => !key.StartsWith("bookmark/") && !key.StartsWith("setting/")),
                Is.Empty
            );
            Assert.That(cloud, Does.Not.Contain("clip").And.Not.Contain("media.example").And.Not.Contain("FilePath"));
            Assert.That(second.BookmarkUrls, Is.EqualTo(new[] { s_github.AbsoluteUri, s_docs.AbsoluteUri }));
            Assert.That(second.Profile.Downloads.Select(record => record.FilePath), Is.EqualTo(new[] { secondFile }));
            Assert.That(
                second.ReopenProfile().Downloads.Select(record => record.FilePath),
                Is.EqualTo(new[] { secondFile })
            );
            Assert.That(first.Profile.Downloads.Select(record => record.FilePath), Is.EqualTo(new[] { firstFile }));
        });
    }

    // The engine goes by its name. A number is not a name: read as one, "1" would be Bing and "7" no engine at all.
    [TestCase("DuckDuckGo")]
    [TestCase("bing")]
    [TestCase("1")]
    [TestCase("7")]
    public async Task A_search_engine_this_build_does_not_know_is_left_alone_and_stays_in_the_cloud(string name)
    {
        SettingsSyncPinsBrowserTestProcess process = await _world.LaunchAsync("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _world.Server.Update(Account, Browser, content =>
            content[SettingsSyncBrowserDocument.EntriesProperty]![s_engineKey] = name
        );

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Profile.Engine, Is.EqualTo(BrowserSearchEngine.Google));
            Assert.That(_world.CloudEntries()[s_engineKey]!.GetValue<string>(), Is.EqualTo(name));
        });

        // An edit of another setting writes that setting only, so the name is still not replaced by this build's.
        process.Profile.UpdateSettings(BrowserSearchEngine.Google, false, true);
        string suggestionsKey = SettingsSyncBrowserDocument.SettingKey(nameof(BrowserProfile.SuggestionsEnabled));
        Assert.That(process.OutboxKeys, Is.EqualTo(new[] { suggestionsKey }));
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries()[s_engineKey]!.GetValue<string>(), Is.EqualTo(name));
            Assert.That(_world.CloudEntries()[suggestionsKey]!.GetValue<bool>(), Is.False);
            Assert.That(process.Profile.Engine, Is.EqualTo(BrowserSearchEngine.Google));
        });
    }

    [Test]
    public async Task Entries_this_build_cannot_read_stay_in_the_cloud_and_are_never_applied()
    {
        SettingsSyncPinsBrowserTestProcess process = await _world.LaunchAsync("PC-1");
        process.Profile.AddBookmark(s_docs, "Docs");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _world.Server.Update(Account, Browser, content =>
        {
            JsonObject entries = content[SettingsSyncBrowserDocument.EntriesProperty]!.AsObject();
            // Not an address the browser keeps, a name that is no text, and the bookmark here in another form.
            entries["bookmark/ftp://files.example/"] = new JsonObject { ["title"] = "Files" };
            entries["bookmark/https://example.com/"] = new JsonObject { ["title"] = 5 };
            entries[SettingsSyncBrowserDocument.BookmarkKey(s_docs.AbsoluteUri)] = "Docs";
            // Without a name, it is named as a bookmark added without one is.
            entries["bookmark/https://unnamed.example/"] = new JsonObject();
            entries[s_engineKey] = 1;
            entries[SettingsSyncBrowserDocument.SettingKey(nameof(BrowserProfile.BlockAds))] = "yes";
            // The profile takes https lists only.
            entries[SettingsSyncBrowserDocument.SettingKey(nameof(BrowserProfile.AdBlockListUrls))] = new JsonArray(
                "http://lists.example/ads.txt"
            );
            // Kinds a newer build added.
            entries["setting/HomePage"] = "https://beutl.com/";
            entries["tab/1"] = new JsonObject { ["url"] = "https://beutl.com/" };
        });
        JsonObject written = _world.Server.Read(Account, Browser)!;
        int puts = _world.Puts(Browser);

        await process.SyncAsync();
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                process.Profile.Bookmarks,
                Is.EqualTo(
                    new[]
                    {
                        new BrowserBookmark("https://unnamed.example/", "unnamed.example"),
                        new BrowserBookmark(s_docs.AbsoluteUri, "Docs"),
                    }
                )
            );
            Assert.That(
                Settings(process.Profile),
                Is.EqualTo((BrowserSearchEngine.Google, true, true, false, EasyList))
            );
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(_world.Puts(Browser), Is.EqualTo(puts));
            Assert.That(JsonNode.DeepEquals(_world.Server.Read(Account, Browser), written), Is.True);
        });
    }

    // The cycle applies the content it pushed. What was edited during the push is in the outbox, so it stays as it is
    // here, and the next cycle sends it.
    [Test]
    public async Task Edits_made_while_a_push_is_in_flight_survive_the_apply()
    {
        SettingsSyncPinsBrowserTestProcess process = await _world.LaunchAsync("PC-1");
        process.Profile.AddBookmark(s_docs, "Docs");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool edited = false;
        _world.Server.BeforePut = (_, name) =>
        {
            if (name == Browser && !edited)
            {
                edited = true;
                process.Profile.AddBookmark(s_github, "GitHub");
                // The bookmark and the setting this push carries.
                process.Profile.RemoveBookmark(
                    process.Profile.Bookmarks.Single(bookmark => bookmark.Url == s_forum.AbsoluteUri)
                );
                process.Profile.UpdateSettings(BrowserSearchEngine.Google, true, true);
            }

            return Task.CompletedTask;
        };

        process.Profile.AddBookmark(s_forum, "Forum");
        process.Profile.UpdateSettings(BrowserSearchEngine.Bing, true, true);
        await process.SyncAsync();

        string[] here = [s_github.AbsoluteUri, s_docs.AbsoluteUri];
        Assert.Multiple(() =>
        {
            Assert.That(
                _world.CloudEntries().ContainsKey(SettingsSyncBrowserDocument.BookmarkKey(s_forum.AbsoluteUri)),
                Is.True
            );
            Assert.That(_world.CloudEntries()[s_engineKey]!.GetValue<string>(), Is.EqualTo("Bing"));
            Assert.That(process.BookmarkUrls, Is.EqualTo(here));
            Assert.That(process.Profile.Engine, Is.EqualTo(BrowserSearchEngine.Google));
            Assert.That(
                process.OutboxKeys,
                Is.EqualTo(
                    new[]
                    {
                        SettingsSyncBrowserDocument.BookmarkKey(s_github.AbsoluteUri),
                        SettingsSyncBrowserDocument.BookmarkKey(s_forum.AbsoluteUri),
                        s_engineKey,
                    }
                )
            );
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                _world.CloudEntries().Select(pair => pair.Key).Where(key => key.StartsWith("bookmark/")),
                Is.EquivalentTo(here.Select(SettingsSyncBrowserDocument.BookmarkKey))
            );
            Assert.That(_world.CloudEntries()[s_engineKey]!.GetValue<string>(), Is.EqualTo("Google"));
            Assert.That(process.BookmarkUrls, Is.EqualTo(here));
            Assert.That(process.Profile.Engine, Is.EqualTo(BrowserSearchEngine.Google));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    // The list keeps its cap. Pushing the last bookmarks out to let the cloud's in would bring those back on the next
    // sync and push others out, so one that does not fit waits in the cloud.
    [Test]
    public async Task At_the_cap_a_bookmark_from_another_environment_waits_until_there_is_room()
    {
        SettingsSyncPinsBrowserTestProcess first = await _world.LaunchAsync("PC-1");
        first.Profile.AddBookmark(s_docs, "Docs");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncPinsBrowserTestProcess second = await _world.LaunchAsync("PC-2");
        for (int i = 1; i <= BrowserProfile.MaxEntries; i++)
            second.Profile.AddBookmark(new Uri($"https://example.com/{i}"), $"Page {i}");
        BrowserBookmark[] full = [.. second.Profile.Bookmarks];
        int changes = 0;
        second.Profile.Bookmarks.CollectionChanged += (_, _) => changes++;

        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await second.SyncAsync();
        await first.SyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                _world.CloudEntries().Count(pair => pair.Key.StartsWith("bookmark/")),
                Is.EqualTo(BrowserProfile.MaxEntries + 1)
            );
            Assert.That(second.Profile.Bookmarks, Is.EqualTo(full));
            Assert.That(changes, Is.Zero);
            Assert.That(second.Outbox, Is.Empty);
            // The first environment had room for all but one, and took the newest.
            Assert.That(first.Profile.Bookmarks, Has.Count.EqualTo(BrowserProfile.MaxEntries));
            Assert.That(first.BookmarkUrls.First(), Is.EqualTo($"https://example.com/{BrowserProfile.MaxEntries}"));
            Assert.That(first.BookmarkUrls.Last(), Is.EqualTo(s_docs.AbsoluteUri));
            Assert.That(first.BookmarkUrls, Has.None.EqualTo("https://example.com/1"));
        });

        second.Profile.RemoveBookmark(second.Profile.Bookmarks[0]);
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Profile.Bookmarks, Has.Count.EqualTo(BrowserProfile.MaxEntries));
            Assert.That(second.BookmarkUrls.First(), Is.EqualTo(s_docs.AbsoluteUri));
            Assert.That(second.BookmarkUrls.Skip(1), Is.EqualTo(full.Skip(1).Select(bookmark => bookmark.Url)));
        });
    }

    private static (BrowserSearchEngine, bool, bool, bool, string) Settings(BrowserProfile profile) =>
        (
            profile.Engine,
            profile.SuggestionsEnabled,
            profile.RecordDownloads,
            profile.BlockAds,
            string.Join(' ', profile.AdBlockListUrls)
        );
}
