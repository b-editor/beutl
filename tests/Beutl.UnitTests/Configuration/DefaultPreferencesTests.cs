using System.Diagnostics;
using Beutl.Configuration;

namespace Beutl.UnitTests.Configuration;

// What settings sync (#5190) needs of the preferences: an edit made here is told apart from a value a sync wrote. And
// what two Beutl instances on one home need (#5090): each has a store on the file, and a store writes its one key
// into the file as it is now, so neither loses the keys the other set.
[TestFixture]
public sealed class DefaultPreferencesTests
{
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "preferences.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("preferences-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void Set_raises_Edited_with_the_key_once_the_value_is_saved()
    {
        var preferences = new DefaultPreferences(FilePath);
        var edited = new List<(string Key, string Saved)>();
        preferences.Edited += key => edited.Add((key, new DefaultPreferences(FilePath).Get(key, "none")));

        preferences.Set("Picker.PinnedItems", "[\"Inter\"]");
        preferences.Set("Picker.ShowTiles", false);
        preferences.Set<string?>("Picker.PinnedItems", null);

        Assert.That(
            edited,
            Is.EqualTo(
                new[]
                {
                    ("Picker.PinnedItems", "[\"Inter\"]"),
                    ("Picker.ShowTiles", "False"),
                    ("Picker.PinnedItems", "none"),
                }
            )
        );
    }

    [Test]
    public void A_file_that_cannot_be_read_is_left_as_it_is()
    {
        const string content = "{\"Picker.ShowTiles\":\"False\"}";
        File.WriteAllText(FilePath, content);
        DefaultPreferences preferences;
        // Windows refuses a file another handle holds, the other systems one without read permission.
        using (
            OperatingSystem.IsWindows()
                ? new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None)
                : null
        )
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(FilePath, UnixFileMode.None);
            preferences = new DefaultPreferences(FilePath);
        }

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        preferences.Set("Picker.PinnedItems", "[\"Inter\"]");

        Assert.Multiple(() =>
        {
            Assert.That(preferences.CanSave, Is.False);
            Assert.That(preferences.Get("Picker.ShowTiles", true), Is.True);
            Assert.That(preferences.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\"]"));
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(content));
        });
    }

    [Test]
    public void SetWithoutNotifying_saves_the_value_and_raises_nothing()
    {
        var preferences = new DefaultPreferences(FilePath);
        preferences.Set("Picker.PinnedItems", "[\"Inter\"]");
        preferences.Set("Other.PinnedItems", "[\"Blur\"]");
        int edits = 0;
        preferences.Edited += _ => edits++;

        preferences.SetWithoutNotifying("Picker.PinnedItems", "[\"Inter\",\"Roboto\"]");
        preferences.SetWithoutNotifying("Other.PinnedItems", null);

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(edits, Is.Zero);
            Assert.That(preferences.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\",\"Roboto\"]"));
            Assert.That(saved.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\",\"Roboto\"]"));
            Assert.That(saved.Get("Other.PinnedItems", "none"), Is.EqualTo("none"));
        });
    }

    [Test]
    public void The_default_store_is_the_public_one()
    {
        Assert.That(Preferences.DefaultStore, Is.SameAs(Preferences.Default));
    }

    [Test]
    public void Keys_set_in_two_stores_on_one_file_are_both_saved()
    {
        var a = new DefaultPreferences(FilePath);
        var b = new DefaultPreferences(FilePath);

        a.Set("Picker.PinnedItems", "[\"Inter\"]");
        b.Set("Picker.ShowTiles", false);

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(saved.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\"]"), "the key A set");
            Assert.That(saved.Get("Picker.ShowTiles", true), Is.False, "the key B set");
        });
    }

    [Test]
    public void A_store_keeps_its_own_values_of_the_keys_the_other_set()
    {
        var a = new DefaultPreferences(FilePath);
        a.Set("Picker.PinnedItems", "[\"Inter\"]");
        var b = new DefaultPreferences(FilePath);

        a.Set("Picker.PinnedItems", "[\"Inter\",\"Roboto\"]");
        a.Set("Picker.ShowTiles", false);
        b.Set("Other.PinnedItems", "[\"Blur\"]");

        Assert.Multiple(() =>
        {
            Assert.That(b.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\"]"));
            Assert.That(b.Get("Picker.ShowTiles", true), Is.True);
        });
    }

    [Test]
    public void When_two_stores_set_one_key_the_later_one_wins()
    {
        var a = new DefaultPreferences(FilePath);
        var b = new DefaultPreferences(FilePath);

        a.Set("Picker.PinnedItems", "[\"Inter\"]");
        b.Set("Picker.PinnedItems", "[\"Roboto\"]");
        // The earlier store still holds its own value, and must not write it back with another key.
        a.Set("Picker.ShowTiles", false);

        Assert.That(new DefaultPreferences(FilePath).Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Roboto\"]"));
    }

    [Test]
    public void A_key_one_store_removed_stays_removed_when_the_other_sets_another_key()
    {
        new DefaultPreferences(FilePath).Set("Picker.PinnedItems", "[\"Inter\"]");
        var a = new DefaultPreferences(FilePath);
        var b = new DefaultPreferences(FilePath);

        a.Set<string?>("Picker.PinnedItems", null);
        b.Set("Picker.ShowTiles", false);

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(saved.Get("Picker.PinnedItems", "none"), Is.EqualTo("none"));
            Assert.That(saved.Get("Picker.ShowTiles", true), Is.False);
        });
    }

    [Test]
    public void SetWithoutNotifying_keeps_the_keys_the_other_store_set_and_raises_nothing()
    {
        new DefaultPreferences(FilePath).Set("Other.PinnedItems", "[\"Blur\"]");
        var a = new DefaultPreferences(FilePath);
        var b = new DefaultPreferences(FilePath);
        int edits = 0;
        b.Edited += _ => edits++;

        a.Set("Picker.ShowTiles", false);
        b.SetWithoutNotifying("Picker.PinnedItems", "[\"Inter\"]");
        b.SetWithoutNotifying("Other.PinnedItems", null);

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(edits, Is.Zero);
            Assert.That(saved.Get("Picker.ShowTiles", true), Is.False, "the key A set");
            Assert.That(saved.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\"]"));
            Assert.That(saved.Get("Other.PinnedItems", "none"), Is.EqualTo("none"));
        });
    }

    [TestCase("{\"Picker.PinnedItems\": ", TestName = "{m}(cut off)")]
    [TestCase("[\"Picker.PinnedItems\"]", TestName = "{m}(not an object)")]
    [TestCase("{\"Picker.ShowTiles\": false}", TestName = "{m}(a value that is not text)")]
    [TestCase("null", TestName = "{m}(null)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_file_that_cannot_be_read_is_replaced_by_the_keys_the_store_holds(string text)
    {
        var store = new DefaultPreferences(FilePath);
        store.Set("Picker.PinnedItems", "[\"Inter\"]");
        File.WriteAllText(FilePath, text);

        store.Set("Picker.ShowTiles", false);

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(saved.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\"]"));
            Assert.That(saved.Get("Picker.ShowTiles", true), Is.False);
        });
    }

    [Test]
    public void A_missing_file_is_written_from_the_keys_the_store_holds()
    {
        var store = new DefaultPreferences(FilePath);
        store.Set("Picker.PinnedItems", "[\"Inter\"]");
        File.Delete(FilePath);

        store.Set("Picker.ShowTiles", false);

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(saved.Get("Picker.PinnedItems", "none"), Is.EqualTo("[\"Inter\"]"));
            Assert.That(saved.Get("Picker.ShowTiles", true), Is.False);
        });
    }

    // Set can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void Set_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        var store = new DefaultPreferences(FilePath);
        TimeSpan waited;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            store.Set("Picker.ShowTiles", false);
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(new DefaultPreferences(FilePath).Get("Picker.ShowTiles", true), Is.False);
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void Set_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        var store = new DefaultPreferences(FilePath);
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(FilePath + ".lock");

        store.Set("Picker.ShowTiles", false);

        Assert.That(new DefaultPreferences(FilePath).Get("Picker.ShowTiles", true), Is.False);
    }

    // The store is shared by every thread of the process, and a Set that falls between another's read and write of
    // the file would lose that one's key.
    [Test]
    public void Keys_set_from_several_threads_are_all_saved()
    {
        var store = new DefaultPreferences(FilePath);

        Parallel.For(0, 48, i => store.Set($"Key{i}", i));

        var saved = new DefaultPreferences(FilePath);
        Assert.That(Enumerable.Range(0, 48).Select(i => saved.Get($"Key{i}", -1)), Is.EqualTo(Enumerable.Range(0, 48)));
    }

    [Test]
    public void Keys_two_stores_set_at_the_same_time_are_all_saved()
    {
        var a = new DefaultPreferences(FilePath);
        var b = new DefaultPreferences(FilePath);

        // Few enough that neither store waits for the other's whole run, which would outlast the wait for the lock.
        Parallel.Invoke(
            () =>
            {
                for (int i = 0; i < 10; i++)
                    a.Set($"A{i}", i);
            },
            () =>
            {
                for (int i = 0; i < 10; i++)
                    b.Set($"B{i}", i);
            }
        );

        var saved = new DefaultPreferences(FilePath);
        Assert.Multiple(() =>
        {
            Assert.That(
                Enumerable.Range(0, 10).Select(i => saved.Get($"A{i}", -1)),
                Is.EqualTo(Enumerable.Range(0, 10))
            );
            Assert.That(
                Enumerable.Range(0, 10).Select(i => saved.Get($"B{i}", -1)),
                Is.EqualTo(Enumerable.Range(0, 10))
            );
        });
    }
}
