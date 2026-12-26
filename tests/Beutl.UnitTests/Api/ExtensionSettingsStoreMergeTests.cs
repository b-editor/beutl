using System.Diagnostics;
using System.Text.Json.Nodes;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Serialization;

namespace Beutl.UnitTests.Api;

// What two Beutl instances on one home need of extensionsSettings.json (#5235): each has a store on the file, and a
// save changes one extension's settings in the file as it is now, so neither loses the settings the other saved for
// another extension.
[TestFixture]
public sealed class ExtensionSettingsStoreMergeTests
{
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "extensionsSettings.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("extension-settings-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void Settings_saved_in_two_stores_on_one_file_are_both_kept()
    {
        ExtensionSettingsStore a = Open();
        ExtensionSettingsStore b = Open();

        a.Save(new FirstExtension(), Count(1));
        b.Save(new SecondExtension(), Count(2));

        Assert.Multiple(() =>
        {
            Assert.That(Saved(new FirstExtension()), Is.EqualTo(1), "the settings A saved");
            Assert.That(Saved(new SecondExtension()), Is.EqualTo(2), "the settings B saved");
        });
    }

    [Test]
    public void A_store_does_not_take_the_settings_the_other_saved()
    {
        ExtensionSettingsStore a = Open();
        ExtensionSettingsStore b = Open();

        a.Save(new FirstExtension(), Count(1));
        b.Save(new SecondExtension(), Count(2));

        var restored = new CountSettings();
        b.Restore(new FirstExtension(), restored);
        Assert.That(restored.Count.Value, Is.Zero);
    }

    [Test]
    public void When_two_stores_save_one_extension_the_later_one_wins()
    {
        ExtensionSettingsStore a = Open();
        ExtensionSettingsStore b = Open();

        a.Save(new FirstExtension(), Count(1));
        b.Save(new FirstExtension(), Count(2));
        // The earlier store still holds its own settings, and must not write them back with another extension's.
        a.Save(new SecondExtension(), Count(3));

        Assert.Multiple(() =>
        {
            Assert.That(Saved(new FirstExtension()), Is.EqualTo(2));
            Assert.That(Saved(new SecondExtension()), Is.EqualTo(3));
        });
    }

    // Such as the settings of an extension that is not loaded here, or a former name's.
    [Test]
    public void A_save_keeps_the_keys_the_file_has_that_the_store_never_saved()
    {
        ExtensionSettingsStore store = Open();
        store.Save(new FirstExtension(), Count(1));
        File.WriteAllText(
            FilePath,
            new JsonObject
            {
                ["Another.Extension"] = new JsonObject { ["Level"] = 5 },
                [typeof(FirstExtension).FullName!] = new JsonObject { [nameof(CountSettings.Count)] = 9 },
            }.ToJsonString()
        );

        store.Save(new SecondExtension(), Count(2));

        JsonObject file = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(
                file.Select(pair => pair.Key),
                Is.EqualTo(
                    new[] { "Another.Extension", typeof(FirstExtension).FullName, typeof(SecondExtension).FullName }
                )
            );
            Assert.That(file["Another.Extension"]!.ToJsonString(), Is.EqualTo("{\"Level\":5}"));
            Assert.That(Saved(new FirstExtension()), Is.EqualTo(9), "another extension's settings are the file's");
        });
    }

    [TestCase(null, TestName = "{m}(missing)")]
    [TestCase("{\"Some.Extension\": ", TestName = "{m}(cut off)")]
    [TestCase("[\"Some.Extension\"]", TestName = "{m}(not an object)")]
    [TestCase("{\"Some.Extension\": {}, \"Some.Extension\": {}}", TestName = "{m}(a repeated key)")]
    [TestCase("null", TestName = "{m}(null)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_file_that_cannot_be_read_is_replaced_by_the_settings_the_store_holds(string? text)
    {
        ExtensionSettingsStore store = Open();
        store.Save(new FirstExtension(), Count(1));
        if (text is null)
            File.Delete(FilePath);
        else
            File.WriteAllText(FilePath, text);

        store.Save(new SecondExtension(), Count(2));

        Assert.Multiple(() =>
        {
            Assert.That(Saved(new FirstExtension()), Is.EqualTo(1));
            Assert.That(Saved(new SecondExtension()), Is.EqualTo(2));
        });
    }

    // The other instance may be in the middle of its save. The file is read only once the lock is taken, or the
    // save would change the content from before the other's write.
    [Test]
    public void A_save_that_waited_for_the_lock_keeps_what_was_written_meanwhile()
    {
        ExtensionSettingsStore a = Open();
        ExtensionSettingsStore b = Open();
        a.Save(new FirstExtension(), Count(1));
        byte[] written = File.ReadAllBytes(FilePath);
        // Back to what both read, so that A's save falls into the time B waits.
        File.Delete(FilePath);
        Task save;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            save = Task.Run(() => b.Save(new SecondExtension(), Count(2)));
            // Long enough for the save to reach the lock, and well within the time it waits for it.
            Thread.Sleep(100);
            File.WriteAllBytes(FilePath, written);
        }

        save.Wait();

        Assert.Multiple(() =>
        {
            Assert.That(Saved(new FirstExtension()), Is.EqualTo(1), "written while B waited");
            Assert.That(Saved(new SecondExtension()), Is.EqualTo(2), "the settings B saved");
        });
    }

    // A save can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        ExtensionSettingsStore store = Open();
        TimeSpan waited;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            store.Save(new FirstExtension(), Count(1));
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Saved(new FirstExtension()), Is.EqualTo(1));
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        ExtensionSettingsStore store = Open();
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(FilePath + ".lock");

        store.Save(new FirstExtension(), Count(1));

        Assert.That(Saved(new FirstExtension()), Is.EqualTo(1));
    }

    // A store that was given its JSON did not read the file, so it has nothing to tell another instance's settings
    // by and writes what it holds.
    [Test]
    public void A_store_that_was_given_its_JSON_writes_all_it_holds_over_the_file()
    {
        string path = Path.Combine(Helper.AppRoot, "extensionsSettings.json");
        byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            File.WriteAllText(
                path,
                new JsonObject
                {
                    [typeof(SecondExtension).FullName!] = new JsonObject { [nameof(CountSettings.Count)] = 2 },
                }.ToJsonString()
            );
            var store = new ExtensionSettingsStore([], persist: true);

            store.Save(new FirstExtension(), Count(1));

            Assert.That(
                JsonNode.Parse(File.ReadAllText(path))!.AsObject().Select(pair => pair.Key),
                Is.EqualTo(new[] { typeof(FirstExtension).FullName })
            );
        }
        finally
        {
            if (original is null)
                File.Delete(path);
            else
                File.WriteAllBytes(path, original);
        }
    }

    // With no other writer the file holds what the store does, and an edit of it must give the bytes that writing
    // the store's own content gives. The second store finds no file at each save, so it writes its content whole.
    [Test]
    public void With_no_other_writer_a_save_writes_the_bytes_of_the_stores_own_content()
    {
        string wholePath = Path.Combine(_directory, "whole", "extensionsSettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(wholePath)!);
        string seed = new JsonObject
        {
            ["Former.Extension"] = new JsonObject { ["Level"] = 5 },
            [typeof(SecondExtension).FullName!] = new JsonObject
            {
                [nameof(CountSettings.Count)] = 7,
                ["Dropped"] = true,
            },
        }.ToJsonString();
        File.WriteAllText(FilePath, seed);
        File.WriteAllText(wholePath, seed);
        var merged = new ExtensionSettingsStore(FilePath);
        var whole = new ExtensionSettingsStore(wholePath);
        Action<ExtensionSettingsStore>[] edits =
        [
            store => store.Save(new FirstExtension(), Count(1)),
            store => store.Save(new SecondExtension(), Count(2)),
            store => store.Save(new FirstExtension(), Count(3)),
        ];

        for (int i = 0; i < edits.Length; i++)
        {
            edits[i](merged);
            File.Delete(wholePath);
            edits[i](whole);

            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(File.ReadAllText(wholePath)), $"after edit {i}");
        }
    }

    private ExtensionSettingsStore Open() => new(FilePath);

    private static CountSettings Count(int count)
    {
        var settings = new CountSettings();
        settings.Count.Value = count;
        return settings;
    }

    // The count a store that starts now reads for the extension, or null when the file has no settings for it.
    private int? Saved(Extension extension)
    {
        var settings = new CountSettings();
        settings.Count.Value = -1;
        Open().Restore(extension, settings);
        return settings.Count.Value == -1 ? null : settings.Count.Value;
    }

    private sealed class FirstExtension : Extension;

    private sealed class SecondExtension : Extension;

    private sealed class CountSettings : ExtensionSettings
    {
        public CountSettings()
        {
            ScanProperties<CountSettings>();
        }

        public IProperty<int> Count { get; } = new ValueOnlyProperty<int>(default);
    }
}
