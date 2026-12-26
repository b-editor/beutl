using System.Text.Json;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class BrowserProfileTests
{
    [TestCase("https://www.example.com/path?q=hello", "www.example.com", "E")]
    [TestCase("https://docs.beutl.com/reference", "docs.beutl.com", "D")]
    [TestCase("http://localhost:8080/", "localhost", "L")]
    [TestCase("https://www./", "www.", "W")]
    public void Bookmark_DisplayUsesTheHostWithoutChangingItsSavedAddress(string url, string host, string initial)
    {
        var bookmark = new BrowserBookmark(url, "Example");
        Assert.That(bookmark.Host, Is.EqualTo(host));
        Assert.That(bookmark.Initial, Is.EqualTo(initial));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(bookmark));
        Assert.That(json.RootElement.GetProperty("Url").GetString(), Is.EqualTo(url));
        Assert.That(
            json.RootElement.EnumerateObject().Select(property => property.Name),
            Is.EquivalentTo(new[] { "Url", "Title" })
        );
    }

    [Test]
    public void GeneratedDownloadsKeepTheirPageAndStayMarkedAcrossRestarts()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        string path = Path.Combine(root, "profile.json");
        var profile = new BrowserProfile(path);
        var page = new Uri("https://github.com/b-editor/beutl/blob/main/README.md");
        profile.AddDownload(new Uri("https://example.com/clip.mp4"), Path.Combine(root, "clip.mp4"));
        profile.AddDownload(
            page,
            Path.Combine(root, "README.md"),
            page,
            BrowserReferrerPolicy.NoReferrer,
            generated: true
        );

        var restored = new BrowserProfile(path);
        Assert.Multiple(() =>
        {
            Assert.That(
                restored.Downloads.Select(record => (record.Url, record.Generated)),
                Is.EqualTo(new[] { (page.AbsoluteUri, true), ("https://example.com/clip.mp4", false) })
            );
            // Records saved before the flag existed, and every other download, omit it.
            Assert.That(
                File.ReadAllText(path),
                Does.Contain("\"Generated\":true").And.Not.Contain("\"Generated\":false")
            );
        });
    }

    [Test]
    public void ResponsesToAFormPostKeepTheirMethodAndCannotBeRequestedAgain()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        string path = Path.Combine(root, "profile.json");
        var profile = new BrowserProfile(path);
        var endpoint = new Uri("https://page.example/post");
        profile.AddDownload(new Uri("https://example.com/clip.mp4"), Path.Combine(root, "clip.mp4"), method: "GET");
        profile.AddDownload(endpoint, Path.Combine(root, "Morning.mp3"), method: "POST");

        var restored = new BrowserProfile(path);
        Assert.Multiple(() =>
        {
            Assert.That(
                restored.Downloads.Select(record => (record.Url, record.Method, record.CanRequestAgain)),
                Is.EqualTo(
                    new[]
                    {
                        (endpoint.AbsoluteUri, (string?)"POST", false),
                        ("https://example.com/clip.mp4", null, true),
                    }
                )
            );
            // A GET, and every record saved before the method was kept, omits it.
            Assert.That(
                File.ReadAllText(path),
                Does.Contain("\"Method\":\"POST\"")
                    .And.Not.Contain("\"Method\":\"GET\"")
                    .And.Not.Contain("\"Method\":null")
                    .And.Not.Contain("CanRequestAgain")
            );
        });
    }

    [Test]
    public void Profile_RoundTripsSettingsBookmarksAndDownloads_AndClearsOnlyHistory()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        string path = Path.Combine(root, "profile.json");
        var profile = new BrowserProfile(path);
        Assert.That(profile.AddBookmark(new Uri("https://example.com/page"), "Example"), Is.True);
        profile.AddBookmark(new Uri("https://example.com/page"), "Updated");
        string media = Path.Combine(root, "clip.mp4");
        File.WriteAllText(media, "test");
        profile.AddDownload(
            new Uri("https://example.com/clip.mp4"),
            media,
            new Uri("https://referrer.example/page?token=referrer-secret#part")
        );
        profile.UpdateSettings(BrowserSearchEngine.Bing, false, false);
        profile.AddDownload(new Uri("https://example.com/ignored.mp4"), media);
        var restored = new BrowserProfile(path);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Engine, Is.EqualTo(BrowserSearchEngine.Bing));
            Assert.That(restored.SuggestionsEnabled, Is.False);
            Assert.That(restored.RecordDownloads, Is.False);
            Assert.That(restored.Bookmarks.Single().Title, Is.EqualTo("Updated"));
            Assert.That(restored.Downloads, Has.Count.EqualTo(1));
            Assert.That(restored.Downloads.Single().Referrer, Is.EqualTo("https://referrer.example/"));
            Assert.That(File.ReadAllText(path), Does.Not.Contain("referrer-secret"));
        });
        bool cleared = false;
        restored.HistoryCleared += () => cleared = true;
        restored.ClearHistory();
        Assert.Multiple(() =>
        {
            Assert.That(cleared, Is.True);
            Assert.That(new BrowserProfile(path).Downloads, Is.Empty);
            Assert.That(new BrowserProfile(path).Bookmarks, Has.Count.EqualTo(1));
            Assert.That(File.Exists(media), Is.True);
        });
    }

    [TestCase(null, null)]
    [TestCase("file:///private/file", null)]
    [TestCase("https://user:secret@example.com/", null)]
    [TestCase("https://referrer.example/page?private=value", "https://referrer.example/")]
    public void DownloadHistoryAcceptsOldRecordsAndNormalizesSavedReferrers(string? referrer, string? expected)
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "profile.json");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(
                new
                {
                    Version = 1,
                    Downloads = new[]
                    {
                        new BrowserDownloadRecord(
                            "https://example.com/clip.mp4",
                            Path.Combine(directory, "clip.mp4"),
                            DateTimeOffset.UtcNow
                        )
                        {
                            Referrer = referrer,
                        },
                    },
                }
            )
        );
        var profile = new BrowserProfile(path);
        Assert.That(profile.Downloads, Has.Count.EqualTo(1));
        Assert.That(profile.Downloads.Single().Referrer, Is.EqualTo(expected));
    }

    [Test]
    public void CorruptProfile_IsPreservedBeforeRecovery_AndUnsafeBookmarksAreRejected()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "profile.json");
        File.WriteAllText(path, "broken json");
        var profile = new BrowserProfile(path);
        Assert.That(profile.Error, Is.Not.Null);
        Assert.That(profile.AddBookmark(new Uri("https://user:password@example.com/"), "Unsafe"), Is.False);
        Assert.That(profile.AddBookmark(new Uri("about:blank"), "Blank"), Is.False);
        Assert.That(profile.AddBookmark(new Uri("https://example.com/"), "Safe"), Is.True);
        Assert.That(File.ReadAllText(Directory.GetFiles(root, "*.recovery-*").Single()), Is.EqualTo("broken json"));
        Assert.That(new BrowserProfile(path).Bookmarks, Has.Count.EqualTo(1));
    }

    // Settings sync (#5190) records exactly what Edited reports, so it reports only what an edit changed.
    [Test]
    public void Edited_reports_what_an_edit_of_the_bookmarks_or_the_settings_changed()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        var edits = new List<string>();
        profile.Edited += edit =>
            edits.Add(
                $"+{string.Join(',', edit.Bookmarks.Select(bookmark => bookmark.Title))} -{string.Join(',', edit.RemovedBookmarks)} ={string.Join(',', edit.Settings)}"
            );

        profile.AddBookmark(new Uri("https://example.com/a"), "A");
        profile.AddBookmark(new Uri("https://example.com/a"), "A again");
        profile.RemoveBookmark(profile.Bookmarks.Single());
        // Already removed, as from a menu that was open across the removal.
        profile.RemoveBookmark(new BrowserBookmark("https://example.com/a", "A again"));
        profile.UpdateSettings(BrowserSearchEngine.Bing, true, false);
        // The same values again are no edit.
        profile.UpdateSettings(BrowserSearchEngine.Bing, true, false);
        profile.UpdateSettings(BrowserSearchEngine.Bing, false, false, blockAds: true);
        profile.UpdateAdBlockListUrls([BrowserAdBlockFilterStore.EasyListUrl]);
        profile.UpdateAdBlockListUrls(["https://lists.example/ads.txt"]);

        Assert.That(
            edits,
            Is.EqualTo(
                new[]
                {
                    "+A - =",
                    "+A again - =",
                    "+ -https://example.com/a =",
                    "+ - =Engine,RecordDownloads",
                    "+ - =SuggestionsEnabled,BlockAds",
                    "+ - =AdBlockListUrls",
                }
            )
        );
    }

    [Test]
    public void The_download_history_and_a_bookmark_that_falls_off_the_end_are_not_reported_as_edits()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        for (int i = 0; i < BrowserProfile.MaxEntries; i++)
            profile.AddBookmark(new Uri($"https://example.com/{i}"), $"Page {i}");
        var edits = new List<BrowserProfileEdit>();
        profile.Edited += edits.Add;

        profile.AddDownload(new Uri("https://example.com/clip.mp4"), Path.Combine(temporary.Path, "clip.mp4"));
        profile.RemoveDownload(profile.Downloads.Single());
        profile.AddDownload(new Uri("https://example.com/clip.mp4"), Path.Combine(temporary.Path, "clip.mp4"));
        profile.ClearHistory();
        Assert.That(edits, Is.Empty);

        profile.AddBookmark(new Uri("https://example.com/new"), "New");

        Assert.Multiple(() =>
        {
            Assert.That(profile.Bookmarks, Has.Count.EqualTo(BrowserProfile.MaxEntries));
            Assert.That(profile.Bookmarks.Select(bookmark => bookmark.Url), Has.None.EqualTo("https://example.com/0"));
            Assert.That(
                edits.Select(edit => (edit.Bookmarks.Single().Title, edit.RemovedBookmarks.Length)),
                Is.EqualTo(new[] { ("New", 0) })
            );
        });
    }

    // What settings sync (#5190) brings from another environment is saved and shown like an edit, but is no edit.
    [Test]
    public void A_replacement_is_saved_and_shown_but_not_reported_as_an_edit()
    {
        using var temporary = new TemporaryDirectory();
        string path = Path.Combine(temporary.Path, "profile.json");
        var profile = new BrowserProfile(path);
        profile.AddBookmark(new Uri("https://example.com/c"), "C");
        profile.AddBookmark(new Uri("https://example.com/b"), "B");
        profile.AddBookmark(new Uri("https://example.com/a"), "A");
        profile.AddDownload(new Uri("https://example.com/clip.mp4"), Path.Combine(temporary.Path, "clip.mp4"));
        BrowserBookmark kept = profile.Bookmarks[0];
        int edits = 0;
        int settingsChanges = 0;
        var bookmarkChanges = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        profile.Edited += _ => edits++;
        profile.SettingsChanged += () => settingsChanges++;
        profile.Bookmarks.CollectionChanged += (_, e) => bookmarkChanges.Add(e.Action);

        bool bookmarks = profile.ReplaceBookmarks([
            new BrowserBookmark("https://example.com/new", "New"),
            new BrowserBookmark("https://example.com/a", "A"),
            new BrowserBookmark("https://example.com/c", "C renamed"),
            // Neither is an address the browser keeps, and the last is there already.
            new BrowserBookmark("file:///private/file", "File"),
            new BrowserBookmark("https://example.com/a", "A twice"),
        ]);
        bool settings = profile.ReplaceSettings(
            BrowserSearchEngine.Bing,
            false,
            false,
            true,
            ["https://lists.example/ads.txt"]
        );

        var restored = new BrowserProfile(path);
        Assert.Multiple(() =>
        {
            Assert.That(bookmarks, Is.True);
            Assert.That(settings, Is.True);
            Assert.That(
                profile.Bookmarks.Select(bookmark => (bookmark.Url, bookmark.Title)),
                Is.EqualTo(
                    new[]
                    {
                        ("https://example.com/new", "New"),
                        ("https://example.com/a", "A"),
                        ("https://example.com/c", "C renamed"),
                    }
                )
            );
            // The row that stays is the same row: the list is changed in place, not refilled.
            Assert.That(profile.Bookmarks[1], Is.SameAs(kept));
            Assert.That(
                bookmarkChanges,
                Has.None.EqualTo(System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            );
            Assert.That(settingsChanges, Is.EqualTo(1));
            Assert.That(edits, Is.Zero);
            Assert.That(restored.Bookmarks, Is.EqualTo(profile.Bookmarks));
            Assert.That(
                (restored.Engine, restored.SuggestionsEnabled, restored.RecordDownloads, restored.BlockAds),
                Is.EqualTo((BrowserSearchEngine.Bing, false, false, true))
            );
            Assert.That(restored.AdBlockListUrls, Is.EqualTo(new[] { "https://lists.example/ads.txt" }));
            Assert.That(restored.Downloads, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void A_replacement_keeps_the_cap_on_the_bookmarks()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));

        profile.ReplaceBookmarks(
            Enumerable
                .Range(0, BrowserProfile.MaxEntries + 5)
                .Select(i => new BrowserBookmark($"https://example.com/{i}", $"Page {i}"))
        );

        Assert.That(
            profile.Bookmarks.Select(bookmark => bookmark.Url),
            Is.EqualTo(Enumerable.Range(0, BrowserProfile.MaxEntries).Select(i => $"https://example.com/{i}"))
        );
    }

    [TestCase("{\"Index\":2,\"Count\":4}")]
    [TestCase("\"{\\\"Index\\\":2,\\\"Count\\\":4}\"")]
    public void FindResults_AcceptWebKitAndWebView2Encodings(string result)
    {
        Assert.That(BrowserPageTools.ParseFindResult(result), Is.EqualTo(new BrowserPageTools.FindResult(2, 4)));
    }

    [Test]
    public void SearchEngine_EncodesTermsForChosenProvider()
    {
        Assert.That(
            WebSearchSuggestions.CreateSearchUri("C# & 動画", BrowserSearchEngine.Bing).AbsoluteUri,
            Is.EqualTo("https://www.bing.com/search?q=C%23%20%26%20%E5%8B%95%E7%94%BB")
        );
    }
}
