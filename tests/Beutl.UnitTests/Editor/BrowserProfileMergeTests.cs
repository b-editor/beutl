using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.Editor.Components.WebBrowserTab;

namespace Beutl.UnitTests.Editor;

// What two Beutl instances on one home need of browser/profile.json (#5235): each has a profile on the file, and an
// edit is made to the file as it is now, so neither loses the bookmarks, the downloads or the settings the other
// saved.
[TestFixture]
public sealed class BrowserProfileMergeTests
{
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "browser", "profile.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("browser-profile-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    // Two instances that each finish a download: both records are in the history.
    [Test]
    public void Downloads_recorded_in_two_profiles_on_one_file_are_both_kept()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.AddDownload(Url("a.mp4"), Local("a.mp4"));
        b.AddDownload(Url("b.mp4"), Local("b.mp4"));

        Assert.That(
            Open().Downloads.Select(record => record.Url),
            Is.EqualTo(new[] { Address("b.mp4"), Address("a.mp4") })
        );
    }

    [Test]
    public void Bookmarks_added_in_two_profiles_on_one_file_are_both_kept()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.AddBookmark(Url("a"), "A");
        b.AddBookmark(Url("b"), "B");

        Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "B", "A" }));
    }

    [Test]
    public void A_profile_does_not_take_what_the_other_saved()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();
        int edits = 0;
        int settingsChanges = 0;
        b.Edited += _ => edits++;
        b.SettingsChanged += () => settingsChanges++;

        a.AddBookmark(Url("a"), "A");
        a.AddDownload(Url("a.mp4"), Local("a.mp4"));
        a.UpdateSettings(BrowserSearchEngine.Bing, false, true, blockAds: true);
        b.AddBookmark(Url("b"), "B");

        Assert.Multiple(() =>
        {
            Assert.That(b.Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "B" }));
            Assert.That(b.Downloads, Is.Empty);
            Assert.That(
                (b.Engine, b.SuggestionsEnabled, b.BlockAds),
                Is.EqualTo((BrowserSearchEngine.Google, true, false))
            );
            Assert.That(edits, Is.EqualTo(1), "only its own edit is raised");
            Assert.That(settingsChanges, Is.Zero);
        });
    }

    [Test]
    public void When_two_profiles_bookmark_one_address_the_later_one_wins()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.AddBookmark(Url("page"), "A's name");
        b.AddBookmark(Url("page"), "B's name");
        // The earlier profile still holds its own name, and must not write it back with another bookmark.
        a.AddBookmark(Url("other"), "Other");

        Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "Other", "B's name" }));
    }

    [Test]
    public void A_bookmark_one_profile_removed_stays_removed_when_the_other_saves()
    {
        BrowserProfile seed = Open();
        seed.AddBookmark(Url("a"), "A");
        seed.AddBookmark(Url("b"), "B");
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.RemoveBookmark(a.Bookmarks.Single(bookmark => bookmark.Title == "A"));
        b.AddDownload(Url("b.mp4"), Local("b.mp4"));

        BrowserProfile saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "B" }));
            Assert.That(saved.Downloads, Has.Count.EqualTo(1));
        });
    }

    // A bookmark is its address: the one removed here is removed from the file under the name the other gave it.
    [Test]
    public void A_removal_removes_the_address_whatever_name_the_file_has_for_it()
    {
        Open().AddBookmark(Url("page"), "Old name");
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.AddBookmark(Url("page"), "New name");
        a.AddBookmark(Url("other"), "Other");
        bool removed = b.RemoveBookmark(b.Bookmarks.Single());

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "Other" }));
        });
    }

    [Test]
    public void A_removed_download_and_a_cleared_history_keep_what_else_the_other_saved()
    {
        Open().AddDownload(Url("old.mp4"), Local("old.mp4"));
        BrowserProfile a = Open();
        BrowserProfile b = Open();
        BrowserProfile c = Open();

        a.AddDownload(Url("a.mp4"), Local("a.mp4"));
        a.AddBookmark(Url("a"), "A");
        bool removed = b.RemoveDownload(b.Downloads.Single());
        string[] afterRemoval = [.. Open().Downloads.Select(record => record.Url)];
        bool cleared = c.ClearHistory();

        BrowserProfile saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(afterRemoval, Is.EqualTo(new[] { Address("a.mp4") }));
            Assert.That(cleared, Is.True);
            Assert.That(saved.Downloads, Is.Empty, "the history is cleared, the other's records too");
            Assert.That(saved.Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "A" }));
        });
    }

    // The settings page passes every setting, the ones it shows unchanged too, which are not this instance's to write.
    [Test]
    public void A_settings_edit_writes_only_the_settings_it_changed()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.UpdateSettings(BrowserSearchEngine.Bing, true, true);
        a.UpdateAdBlockListUrls(["https://lists.example/a.txt"]);
        bool saved = b.UpdateSettings(BrowserSearchEngine.Google, false, true, blockAds: true);

        BrowserProfile restored = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.True);
            Assert.That(restored.Engine, Is.EqualTo(BrowserSearchEngine.Bing), "the engine the other chose");
            Assert.That(restored.AdBlockListUrls, Is.EqualTo(new[] { "https://lists.example/a.txt" }));
            Assert.That(
                (restored.SuggestionsEnabled, restored.RecordDownloads, restored.BlockAds),
                Is.EqualTo((false, true, true))
            );
        });
    }

    [Test]
    public void When_two_profiles_change_one_setting_the_later_one_wins()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.UpdateAdBlockListUrls(["https://lists.example/a.txt"]);
        b.UpdateAdBlockListUrls(["https://lists.example/b.txt"]);
        // The earlier profile still holds its own lists, and must not write them back with another setting.
        a.UpdateSettings(BrowserSearchEngine.Bing, true, true);

        BrowserProfile restored = Open();
        Assert.Multiple(() =>
        {
            Assert.That(restored.AdBlockListUrls, Is.EqualTo(new[] { "https://lists.example/b.txt" }));
            Assert.That(restored.Engine, Is.EqualTo(BrowserSearchEngine.Bing));
        });
    }

    // Settings sync replaces the bookmarks, or the settings another environment changed. The rest is the file's.
    [Test]
    public void A_replacement_keeps_what_it_does_not_replace_as_the_file_has_it()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();
        BrowserProfile c = Open();
        a.AddBookmark(Url("a"), "A");
        a.AddDownload(Url("a.mp4"), Local("a.mp4"));
        a.UpdateSettings(BrowserSearchEngine.Bing, true, true);
        int edits = 0;
        b.Edited += _ => edits++;
        c.Edited += _ => edits++;

        bool bookmarks = b.ReplaceBookmarks([new BrowserBookmark(Address("synced"), "Synced")]);
        bool settings = c.ReplaceSettings(
            BrowserSearchEngine.Google,
            false,
            true,
            false,
            [BrowserAdBlockFilterStore.EasyListUrl]
        );

        BrowserProfile restored = Open();
        Assert.Multiple(() =>
        {
            Assert.That(bookmarks, Is.True);
            Assert.That(settings, Is.True);
            Assert.That(restored.Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "Synced" }));
            Assert.That(restored.Downloads, Has.Count.EqualTo(1));
            Assert.That((restored.Engine, restored.SuggestionsEnabled), Is.EqualTo((BrowserSearchEngine.Bing, false)));
            Assert.That(edits, Is.Zero);
        });
    }

    [Test]
    public void The_history_and_the_bookmarks_keep_their_cap_in_the_file()
    {
        File.WriteAllText(
            EnsureFolder(),
            JsonSerializer.Serialize(
                new
                {
                    Version = 1,
                    SuggestionsEnabled = true,
                    RecordDownloads = true,
                    Bookmarks = Enumerable
                        .Range(0, BrowserProfile.MaxEntries)
                        .Select(i => new BrowserBookmark(Address($"page/{i}"), $"Page {i}")),
                    Downloads = Enumerable
                        .Range(0, BrowserProfile.MaxEntries)
                        .Select(i => new BrowserDownloadRecord(
                            Address($"{i}.mp4"),
                            Local($"{i}.mp4"),
                            DateTimeOffset.UnixEpoch
                        )),
                }
            )
        );
        BrowserProfile a = Open();
        BrowserProfile b = Open();

        a.AddDownload(Url("a.mp4"), Local("a.mp4"));
        a.AddBookmark(Url("a"), "A");
        b.AddDownload(Url("b.mp4"), Local("b.mp4"));
        b.AddBookmark(Url("b"), "B");

        JsonNode file = JsonNode.Parse(File.ReadAllText(FilePath))!;
        BrowserProfile saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(file["Downloads"]!.AsArray(), Has.Count.EqualTo(BrowserProfile.MaxEntries));
            Assert.That(file["Bookmarks"]!.AsArray(), Has.Count.EqualTo(BrowserProfile.MaxEntries));
            Assert.That(
                saved.Downloads.Take(3).Select(record => record.Url),
                Is.EqualTo(new[] { Address("b.mp4"), Address("a.mp4"), Address("0.mp4") })
            );
            Assert.That(
                saved.Bookmarks.Take(3).Select(bookmark => bookmark.Title),
                Is.EqualTo(new[] { "B", "A", "Page 0" })
            );
        });
    }

    // What a profile reading the file drops or corrects, a save does too: an address the browser does not keep, a
    // second bookmark of one address, entries beyond the cap, a search engine and filter lists it cannot use.
    [Test]
    public void The_file_is_read_as_a_profile_reads_it_before_the_edit()
    {
        BrowserProfile profile = Open();
        File.WriteAllText(
            EnsureFolder(),
            JsonSerializer.Serialize(
                new
                {
                    Version = 1,
                    Engine = 99,
                    SuggestionsEnabled = false,
                    RecordDownloads = true,
                    Bookmarks = new[]
                    {
                        new BrowserBookmark("file:///private/file", "File"),
                        new BrowserBookmark(Address("page/0"), "Twice"),
                    }.Concat(
                        Enumerable
                            .Range(0, BrowserProfile.MaxEntries + 5)
                            .Select(i => new BrowserBookmark(Address($"page/{i}"), $"Page {i}"))
                    ),
                    Downloads = new[]
                    {
                        new BrowserDownloadRecord(Address("kept.mp4"), Local("kept.mp4"), DateTimeOffset.UnixEpoch)
                        {
                            Referrer = "https://referrer.example/page?private=value",
                        },
                        new BrowserDownloadRecord(Address("relative.mp4"), "relative.mp4", DateTimeOffset.UnixEpoch),
                    },
                    AdBlockListUrls = Array.Empty<string>(),
                }
            )
        );

        profile.AddDownload(Url("new.mp4"), Local("new.mp4"));

        JsonNode file = JsonNode.Parse(File.ReadAllText(FilePath))!;
        Assert.Multiple(() =>
        {
            Assert.That(file["Engine"]!.GetValue<int>(), Is.Zero);
            Assert.That(file["SuggestionsEnabled"]!.GetValue<bool>(), Is.False);
            Assert.That(
                file["AdBlockListUrls"]!.AsArray().Select(url => url!.GetValue<string>()),
                Is.EqualTo(new[] { BrowserAdBlockFilterStore.EasyListUrl })
            );
            Assert.That(
                file["Bookmarks"]!.AsArray().Select(bookmark => bookmark!["Title"]!.GetValue<string>()),
                Is.EqualTo(
                    new[] { "Twice" }.Concat(
                        Enumerable.Range(1, BrowserProfile.MaxEntries - 1).Select(i => $"Page {i}")
                    )
                )
            );
            Assert.That(
                file["Downloads"]!.AsArray().Select(record => record!["Url"]!.GetValue<string>()),
                Is.EqualTo(new[] { Address("new.mp4"), Address("kept.mp4") })
            );
            Assert.That(
                file["Downloads"]![1]!["Referrer"]!.GetValue<string>(),
                Is.EqualTo("https://referrer.example/")
            );
        });
    }

    [TestCase(null, TestName = "{m}(missing)")]
    [TestCase("{\"Version\": 1, ", TestName = "{m}(cut off)")]
    [TestCase("[1]", TestName = "{m}(not an object)")]
    [TestCase("{\"Version\": 2, \"Bookmarks\": []}", TestName = "{m}(another version)")]
    [TestCase("null", TestName = "{m}(null)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_file_that_cannot_be_read_is_replaced_by_what_the_profile_holds(string? text)
    {
        BrowserProfile profile = Open();
        profile.AddBookmark(Url("a"), "A");
        if (text is null)
            File.Delete(FilePath);
        else
            File.WriteAllText(FilePath, text);

        bool saved = profile.AddBookmark(Url("b"), "B");

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.True);
            Assert.That(profile.Error, Is.Null);
            Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "B", "A" }));
            // The copy is for a file the profile could not read when it started.
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "*.recovery-*"), Is.Empty);
        });
    }

    // A profile that could not read its file shows nothing of it, so its first save replaces the file, after
    // keeping a copy.
    [Test]
    public void A_profile_that_could_not_read_its_file_replaces_it_whole_and_keeps_a_copy()
    {
        File.WriteAllText(EnsureFolder(), "broken json");
        BrowserProfile profile = Open();
        string error = profile.Error!;
        Open().AddBookmark(Url("other"), "Other");
        string replaced = File.ReadAllText(FilePath);

        bool saved = profile.AddBookmark(Url("a"), "A");
        // Its file is read from then on, so the next edit is made to the file as it is.
        Open().AddBookmark(Url("later"), "Later");
        profile.AddBookmark(Url("b"), "B");

        Assert.Multiple(() =>
        {
            Assert.That(error, Is.Not.Null);
            Assert.That(saved, Is.True);
            Assert.That(
                Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "*.recovery-*").Select(File.ReadAllText),
                Is.EquivalentTo(new[] { "broken json", replaced })
            );
            Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "B", "Later", "A" }));
        });
    }

    // The seam takes the place of the file, so such a profile neither reads the file again nor locks it.
    [Test]
    public void A_profile_with_a_write_seam_writes_all_it_holds_and_leaves_the_file_alone()
    {
        Open().AddBookmark(Url("other"), "Other");
        string before = File.ReadAllText(FilePath);
        File.Delete(FilePath + ".lock");
        string? written = null;
        var profile = new BrowserProfile(FilePath, json => written = json);
        Open().AddBookmark(Url("later"), "Later");
        string later = File.ReadAllText(FilePath);
        File.Delete(FilePath + ".lock");

        bool saved = profile.AddBookmark(Url("a"), "A");

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.True);
            Assert.That(later, Is.Not.EqualTo(before));
            Assert.That(
                JsonNode.Parse(written!)!["Bookmarks"]!
                    .AsArray()
                    .Select(bookmark => bookmark!["Title"]!.GetValue<string>()),
                Is.EqualTo(new[] { "A", "Other" })
            );
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(later));
            Assert.That(File.Exists(FilePath + ".lock"), Is.False);
        });
    }

    // The other instance may be in the middle of its save. The file is read only once the lock is taken, or the
    // save would change the content from before the other's write.
    [Test]
    public void A_save_that_waited_for_the_lock_keeps_what_was_written_meanwhile()
    {
        BrowserProfile a = Open();
        BrowserProfile b = Open();
        a.AddBookmark(Url("a"), "A");
        byte[] written = File.ReadAllBytes(FilePath);
        // Back to what both read, so that A's save falls into the time B waits.
        File.Delete(FilePath);
        Task save;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            save = Task.Run(() => b.AddBookmark(Url("b"), "B"));
            // Long enough for the save to reach the lock, and well within the time it waits for it.
            Thread.Sleep(100);
            File.WriteAllBytes(FilePath, written);
        }

        save.Wait();

        Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "B", "A" }));
    }

    // A save can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        BrowserProfile profile = Open();
        string path = EnsureFolder();
        TimeSpan waited;
        using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            profile.AddBookmark(Url("a"), "A");
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "A" }));
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        BrowserProfile profile = Open();
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(EnsureFolder() + ".lock");

        bool saved = profile.AddBookmark(Url("a"), "A");

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.True);
            Assert.That(Open().Bookmarks.Select(bookmark => bookmark.Title), Is.EqualTo(new[] { "A" }));
        });
    }

    // The folder of the profile does not exist before the first save, and the lock file is beside the profile.
    [Test]
    public void The_first_save_in_a_new_folder_takes_the_lock_beside_the_profile()
    {
        BrowserProfile profile = Open();

        profile.AddBookmark(Url("a"), "A");

        Assert.That(File.Exists(FilePath + ".lock"), Is.True);
    }

    // With no other writer the file holds what the profile does, and an edit of it must give the bytes that writing
    // the profile's own content gives. The second profile finds no file at each save, so it writes its content whole.
    [Test]
    public void With_no_other_writer_a_save_writes_the_bytes_of_the_profiles_own_content()
    {
        string wholePath = Path.Combine(_directory, "whole", "profile.json");
        Directory.CreateDirectory(Path.GetDirectoryName(wholePath)!);
        string seed = JsonSerializer.Serialize(
            new
            {
                Version = 1,
                Engine = 99,
                SuggestionsEnabled = false,
                RecordDownloads = true,
                Bookmarks = new[]
                {
                    new BrowserBookmark(Address("seed"), "Seed"),
                    new BrowserBookmark("file:///private/file", "File"),
                    new BrowserBookmark(Address("seed"), "Seed twice"),
                },
                Downloads = new[]
                {
                    new BrowserDownloadRecord(Address("seed.mp4"), Local("seed.mp4"), DateTimeOffset.UnixEpoch)
                    {
                        Referrer = "https://referrer.example/page?private=value",
                    },
                },
            }
        );
        File.WriteAllText(EnsureFolder(), seed);
        File.WriteAllText(wholePath, seed);
        var merged = new BrowserProfile(FilePath);
        var whole = new BrowserProfile(wholePath);
        Func<BrowserProfile, bool>[] edits =
        [
            profile => profile.AddBookmark(Url("a"), "A"),
            profile => profile.AddDownload(Url("a.mp4"), Local("a.mp4"), Url("page?secret=1"), method: "POST"),
            profile => profile.AddBookmark(Url("seed"), "Seed renamed"),
            profile => profile.UpdateSettings(BrowserSearchEngine.Bing, true, true),
            profile => profile.UpdateSettings(BrowserSearchEngine.Bing, true, true),
            profile => profile.UpdateAdBlockListUrls(["https://lists.example/a.txt"]),
            profile => profile.RemoveBookmark(new BrowserBookmark(Address("gone"), "Gone")),
            profile => profile.RemoveBookmark(profile.Bookmarks[1]),
            profile => profile.AddDownload(Url("b.mp4"), Local("b.mp4"), generated: true),
            profile => profile.RemoveDownload(profile.Downloads[1]),
            profile =>
                profile.ReplaceBookmarks([
                    new BrowserBookmark(Address("synced"), "Synced"),
                    profile.Bookmarks[0],
                    new BrowserBookmark("file:///private/file", "File"),
                ]),
            profile =>
                profile.ReplaceSettings(BrowserSearchEngine.Google, true, false, true, ["https://lists.example/b.txt"]),
            profile => profile.ClearHistory(),
        ];

        for (int i = 0; i < edits.Length; i++)
        {
            bool mergedSaved = edits[i](merged);
            File.Delete(wholePath);
            bool wholeSaved = edits[i](whole);

            Assert.That(mergedSaved && wholeSaved, Is.True, $"edit {i} is saved");
            Assert.That(
                WithoutTimes(File.ReadAllText(FilePath)),
                Is.EqualTo(WithoutTimes(File.ReadAllText(wholePath))),
                $"after edit {i}"
            );
        }
    }

    private BrowserProfile Open() => new(FilePath);

    // The profile's path, once its folder exists for a file a test writes itself.
    private string EnsureFolder()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        return FilePath;
    }

    private static Uri Url(string path) => new("https://example.com/" + path);

    private static string Address(string path) => Url(path).AbsoluteUri;

    private string Local(string name) => Path.Combine(_directory, "downloads", name);

    // The two profiles record their downloads at different times.
    private static string WithoutTimes(string json) =>
        Regex.Replace(json, "\"CompletedAt\":\"[^\"]*\"", "\"CompletedAt\":\"\"");
}
