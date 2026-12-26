using System.Diagnostics;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Serialization;
using NUnit.Framework;

namespace Beutl.UnitTests.Configuration;

// Two Beutl instances can run on one home, and each saves settings.json on every settings change (#5090). A save
// writes the file as it is on disk with what its own instance changed since it last read or wrote the file, so
// neither loses what the other changed. An instance never takes the other's values into its memory.
[TestFixture]
public class GlobalConfigurationMergeTests() : GlobalConfigurationFileFixture("global-config-merge-")
{
    private string LockPath => SettingsPath + ".lock";

    private string OtherPath => Path.Combine(DirectoryPath, "other.json");

    // An instance that starts on the file as it is now.
    private GlobalConfiguration Start()
    {
        GlobalConfiguration config = CreateConfiguration();
        config.Restore(SettingsPath);
        return config;
    }

    // Two instances that start on one file, which is as a save writes it unless the seed changes it.
    private (GlobalConfiguration A, GlobalConfiguration B) StartTwo(Action<GlobalConfiguration>? seed = null)
    {
        GlobalConfiguration first = CreateConfiguration();
        seed?.Invoke(first);
        first.Save(SettingsPath);
        return (Start(), Start());
    }

    private JsonObject ReadSaved() => JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();

    // Changes the file as a writer that is none of the test's instances does: another build, or a hand edit.
    private void Rewrite(Action<JsonObject> change)
    {
        JsonObject json = ReadSaved();
        change(json);
        File.WriteAllText(SettingsPath, json.ToJsonString());
    }

    [Test]
    public void A_setting_changed_in_one_instance_survives_a_change_in_the_other()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();

        a.ViewConfig.Theme.Value = BuiltinThemeIds.Light;
        b.EditorConfig.SeekOnTimelineClick.Value = false;

        GlobalConfiguration next = Start();
        Assert.Multiple(() =>
        {
            Assert.That(next.ViewConfig.Theme.Value, Is.EqualTo(BuiltinThemeIds.Light), "the setting A changed");
            Assert.That(next.EditorConfig.SeekOnTimelineClick.Value, Is.False, "the setting B changed");
        });
    }

    [Test]
    public void Two_settings_of_one_section_changed_in_two_instances_are_both_saved()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();

        a.EditorConfig.SeekOnTimelineClick.Value = false;
        b.EditorConfig.IsRippleEnabled.Value = true;

        GlobalConfiguration next = Start();
        Assert.Multiple(() =>
        {
            Assert.That(next.EditorConfig.SeekOnTimelineClick.Value, Is.False, "the setting A changed");
            Assert.That(next.EditorConfig.IsRippleEnabled.Value, Is.True, "the setting B changed");
        });
    }

    // Taking the value in would change the UI under the user, and settings sync would record it as an edit made here.
    [Test]
    public void An_instance_keeps_its_own_value_of_a_setting_the_other_changed()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();
        string before = b.ViewConfig.Theme.Value;
        var changed = new List<ConfigurationBase>();
        b.ConfigurationChanged += (_, section) => changed.Add(section);

        a.ViewConfig.Theme.Value = BuiltinThemeIds.Light;
        b.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(b.ViewConfig.Theme.Value, Is.EqualTo(before));
            Assert.That(
                changed,
                Is.EqualTo(new ConfigurationBase[] { b.EditorConfig }),
                "only its own change is raised"
            );
        });
    }

    [Test]
    public void A_setting_changed_in_one_instance_survives_every_later_save_of_the_other()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();
        a.ViewConfig.Theme.Value = BuiltinThemeIds.Light;

        // B never holds the theme, so each of its saves has to find it in the file again.
        b.EditorConfig.SeekOnTimelineClick.Value = false;
        b.EditorConfig.IsRippleEnabled.Value = true;
        b.GraphicsConfig.SelectedGpuName.Value = "GPU";
        b.Save(SettingsPath);

        Assert.That(Start().ViewConfig.Theme.Value, Is.EqualTo(BuiltinThemeIds.Light));
    }

    [Test]
    public void When_two_instances_change_one_setting_the_later_save_wins()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();

        a.ViewConfig.Theme.Value = BuiltinThemeIds.Light;
        b.ViewConfig.Theme.Value = BuiltinThemeIds.Dark;

        Assert.That(Start().ViewConfig.Theme.Value, Is.EqualTo(BuiltinThemeIds.Dark));
    }

    [Test]
    public void An_instance_does_not_write_back_a_change_that_a_later_one_replaced()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();
        a.ViewConfig.Theme.Value = BuiltinThemeIds.Light;
        b.ViewConfig.Theme.Value = BuiltinThemeIds.Dark;

        a.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.That(Start().ViewConfig.Theme.Value, Is.EqualTo(BuiltinThemeIds.Dark));
    }

    [Test]
    public void A_setting_one_instance_set_to_null_stays_null_after_a_save_of_the_other()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo(seed =>
            seed.ViewConfig.CustomAccentColor.Value = "#FF112233"
        );

        a.ViewConfig.CustomAccentColor.Value = null;
        b.EditorConfig.SeekOnTimelineClick.Value = false;

        JsonObject view = ReadSaved()["View"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(
                view.TryGetPropertyValue("CustomAccentColor", out JsonNode? color) && color is null,
                Is.True,
                view.ToJsonString()
            );
            Assert.That(Start().ViewConfig.CustomAccentColor.Value, Is.Null);
        });
    }

    // ViewConfig writes the window position only while it has one, and the window bounds do not save by themselves.
    [Test]
    public void A_setting_one_instance_no_longer_writes_stays_out_of_the_file()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo(seed =>
            seed.ViewConfig.WindowPosition.Value = (10, 20)
        );

        a.ViewConfig.WindowPosition.Value = null;
        a.Save(SettingsPath);
        b.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(ReadSaved()["View"]!.AsObject().ContainsKey("WindowPosition"), Is.False);
            Assert.That(Start().ViewConfig.WindowPosition.Value, Is.Null);
        });
    }

    [Test]
    public void A_setting_one_instance_wrote_and_the_other_leaves_out_is_kept()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();

        a.ViewConfig.WindowPosition.Value = (10, 20);
        a.Save(SettingsPath);
        b.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.That(Start().ViewConfig.WindowPosition.Value, Is.EqualTo((10, 20)));
    }

    // A restore holds the default of a setting the file lacks, and the first save writes it. That must not take the
    // setting back to its default once the other instance has set it.
    [Test]
    public void A_setting_the_file_lacked_at_restore_keeps_the_value_the_other_instance_gave_it()
    {
        File.WriteAllText(
            SettingsPath,
            new JsonObject { ["Editor"] = new JsonObject { ["IsRippleEnabled"] = true } }.ToJsonString()
        );
        GlobalConfiguration a = Start();
        GlobalConfiguration b = Start();

        a.EditorConfig.SeekOnTimelineClick.Value = false;
        b.GraphicsConfig.SelectedGpuName.Value = "GPU";

        Assert.That(Start().EditorConfig.SeekOnTimelineClick.Value, Is.False);
    }

    [Test]
    public void A_section_the_file_lacked_at_restore_keeps_what_the_other_instance_wrote()
    {
        File.WriteAllText(SettingsPath, "{}");
        GlobalConfiguration a = Start();
        GlobalConfiguration b = Start();

        a.EditorConfig.SeekOnTimelineClick.Value = false;
        b.GraphicsConfig.SelectedGpuName.Value = "GPU";

        Assert.That(Start().EditorConfig.SeekOnTimelineClick.Value, Is.False);
    }

    [Test]
    public void With_no_file_at_restore_the_first_save_keeps_what_the_other_instance_wrote()
    {
        GlobalConfiguration a = Start();
        GlobalConfiguration b = Start();

        a.EditorConfig.SeekOnTimelineClick.Value = false;
        b.GraphicsConfig.SelectedGpuName.Value = "GPU";

        Assert.That(Start().EditorConfig.SeekOnTimelineClick.Value, Is.False);
    }

    [Test]
    public void The_first_save_after_a_restore_writes_what_the_restore_made_of_the_file()
    {
        var defaults = new EditorConfig();
        GlobalConfiguration config = Restore(
            new JsonObject
            {
                ["Tutorial"] = new JsonObject { ["ShowTutorialsOnStartup"] = false },
                ["Editor"] = new JsonObject { ["FrameCacheMaxSize"] = "abc" },
            }.ToJsonString()
        );

        config.GraphicsConfig.SelectedGpuName.Value = "GPU";

        JsonObject saved = ReadSaved();
        Assert.Multiple(() =>
        {
            Assert.That(
                saved["Tutorial"]!.AsObject().ContainsKey("ShowTutorialsOnStartup"),
                Is.False,
                "a setting this build no longer has"
            );
            Assert.That(
                saved["Editor"]?["FrameCacheMaxSize"]?.GetValue<double>(),
                Is.EqualTo(defaults.FrameCacheMaxSize.Value),
                "a value that could not be read"
            );
            Assert.That(
                saved["Editor"]?["SeekOnTimelineClick"]?.GetValue<bool>(),
                Is.EqualTo(defaults.SeekOnTimelineClick.Value),
                "a setting the file lacked"
            );
        });
    }

    [Test]
    public void A_save_writes_what_a_whole_write_does_when_nothing_else_wrote_the_file()
    {
        // What a restore reads one way and a save writes another: unknown sections and settings, a removed and an
        // unreadable one, a lower-case section, and numbers and text this build spells differently.
        const string Text = """
            {
              "Version": "0.1.0",
              "Zeta": [1.0, {"k": null}],
              "view": {"UICulture": "ja-JP", "CustomAccentColor": "#FF112233"},
              "Editor": {
                "LastMediaDirectory": "\/media\/clips",
                "FrameCacheMaxSize": "abc",
                "ToneMappingExposure": 5e-1,
                "NodeCacheMaxPixels": 2.0,
                "FutureSetting": {"Mode": "Fast"}
              },
              "Tutorial": {"ShowTutorialsOnStartup": false},
              "Backup": {"BackupSettings": false},
              "Alpha": null
            }
            """;
        GlobalConfiguration config = Restore(Text);

        config.Save(SettingsPath);
        string first = File.ReadAllText(SettingsPath);
        config.Save(SettingsPath);
        string second = File.ReadAllText(SettingsPath);
        // A path this instance neither restored nor saved gets the whole memory.
        config.Save(OtherPath);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(File.ReadAllText(OtherPath)), "the first save after the restore");
            Assert.That(second, Is.EqualTo(first), "a save of what a save wrote");
        });
    }

    // Numbers compare as values: taking 5e-1 for a change of 0.5 would write the other writer's spelling.
    [Test]
    public void A_number_another_writer_spelled_differently_is_not_taken_for_a_change()
    {
        GlobalConfiguration config = Restore(
            new JsonObject { ["Editor"] = new JsonObject { ["ToneMappingExposure"] = 0.5 } }.ToJsonString()
        );
        config.Save(SettingsPath);
        string saved = File.ReadAllText(SettingsPath);
        Assert.That(saved, Does.Contain("\"ToneMappingExposure\": 0.5"));
        File.WriteAllText(SettingsPath, saved.Replace("\"ToneMappingExposure\": 0.5", "\"ToneMappingExposure\": 5e-1"));

        config.Save(SettingsPath);

        Assert.That(File.ReadAllText(SettingsPath), Is.EqualTo(saved));
    }

    // As a newer build, or an extension that is not loaded here, changes them while this instance runs.
    [Test]
    public void An_unknown_section_is_written_as_the_file_has_it_now()
    {
        GlobalConfiguration config = Restore(
            new JsonObject
            {
                ["Timeline"] = new JsonObject { ["Snap"] = true },
                ["Removed"] = 1,
            }.ToJsonString()
        );
        Rewrite(json =>
        {
            json["Timeline"] = new JsonObject { ["Snap"] = false };
            json.Remove("Removed");
            json["Added"] = new JsonArray(1, 2);
        });

        config.GraphicsConfig.SelectedGpuName.Value = "GPU";

        JsonObject saved = ReadSaved();
        Assert.Multiple(() =>
        {
            Assert.That(saved["Timeline"]?["Snap"]?.GetValue<bool>(), Is.False, "a changed one");
            Assert.That(saved["Added"]?.ToJsonString(), Is.EqualTo("[1,2]"), "an added one");
            Assert.That(saved.ContainsKey("Removed"), Is.False, "a removed one");
        });
    }

    [Test]
    public void A_whole_write_keeps_the_unknown_sections_the_last_save_wrote()
    {
        GlobalConfiguration config = Restore(
            new JsonObject { ["Timeline"] = new JsonObject { ["Snap"] = true } }.ToJsonString()
        );
        Rewrite(json => json["Timeline"] = new JsonObject { ["Snap"] = false });
        config.GraphicsConfig.SelectedGpuName.Value = "first";
        File.Delete(SettingsPath);

        config.GraphicsConfig.SelectedGpuName.Value = "second";

        Assert.That(ReadSaved()["Timeline"]?["Snap"]?.GetValue<bool>(), Is.False);
    }

    [Test]
    public void An_unknown_setting_another_writer_added_to_a_known_section_is_kept()
    {
        GlobalConfiguration config = Restore(
            new JsonObject { ["Graphics"] = new JsonObject { ["SelectedGpuName"] = "before" } }.ToJsonString()
        );
        Rewrite(json => json["Graphics"]!["FutureSetting"] = new JsonObject { ["Mode"] = "Fast" });

        // The first save after a restore, and one after it.
        config.GraphicsConfig.SelectedGpuName.Value = "after";
        config.EditorConfig.SeekOnTimelineClick.Value = false;

        JsonObject graphics = ReadSaved()["Graphics"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(graphics["FutureSetting"]?.ToJsonString(), Is.EqualTo("{\"Mode\":\"Fast\"}"));
            Assert.That(graphics["SelectedGpuName"]?.GetValue<string>(), Is.EqualTo("after"));
        });
    }

    [Test]
    public void A_save_writes_the_whole_memory_when_the_file_is_gone()
    {
        GlobalConfiguration config = Restore(
            new JsonObject
            {
                ["Graphics"] = new JsonObject { ["SelectedGpuName"] = "restored" },
                ["Timeline"] = new JsonObject { ["Snap"] = true },
            }.ToJsonString()
        );
        File.Delete(SettingsPath);

        config.EditorConfig.SeekOnTimelineClick.Value = false;

        GlobalConfiguration next = Start();
        Assert.Multiple(() =>
        {
            Assert.That(next.GraphicsConfig.SelectedGpuName.Value, Is.EqualTo("restored"), "a setting it only read");
            Assert.That(next.EditorConfig.SeekOnTimelineClick.Value, Is.False, "the setting it changed");
            Assert.That(ReadSaved()["Timeline"]?["Snap"]?.GetValue<bool>(), Is.True, "an unknown section it read");
        });
    }

    [TestCase("{\"Graphics\": {\"SelectedGpuName\": \"cut off", TestName = "{m}(cut off)")]
    [TestCase("{\"Editor\": {}, \"Editor\": {}}", TestName = "{m}(repeated key)")]
    [TestCase("[\"Editor\"]", TestName = "{m}(not an object)")]
    [TestCase("", TestName = "{m}(empty)")]
    public void A_save_writes_the_whole_memory_when_the_file_cannot_be_read(string text)
    {
        GlobalConfiguration config = Restore(
            new JsonObject
            {
                ["Graphics"] = new JsonObject { ["SelectedGpuName"] = "restored" },
                ["Timeline"] = new JsonObject { ["Snap"] = true },
            }.ToJsonString()
        );
        File.WriteAllText(SettingsPath, text);

        config.EditorConfig.SeekOnTimelineClick.Value = false;

        GlobalConfiguration next = Start();
        Assert.Multiple(() =>
        {
            Assert.That(next.RestoreFileFailure, Is.Null);
            Assert.That(next.GraphicsConfig.SelectedGpuName.Value, Is.EqualTo("restored"), "a setting it only read");
            Assert.That(next.EditorConfig.SeekOnTimelineClick.Value, Is.False, "the setting it changed");
            Assert.That(ReadSaved()["Timeline"]?["Snap"]?.GetValue<bool>(), Is.True, "an unknown section it read");
        });
    }

    // A JSON object reads its members on first use, which throws for a repeated key. A save must not fail on what
    // another writer left in the file.
    [Test]
    public void A_section_that_repeats_a_key_in_the_file_is_written_from_memory()
    {
        (GlobalConfiguration _, GlobalConfiguration b) = StartTwo();
        File.WriteAllText(
            SettingsPath,
            "{\"View\": {\"Theme\": \"light\"}, \"Editor\": {\"IsRippleEnabled\": true, \"IsRippleEnabled\": false}}"
        );

        b.GraphicsConfig.SelectedGpuName.Value = "GPU";

        JsonObject saved = ReadSaved();
        Assert.Multiple(() =>
        {
            Assert.That(
                JsonNode.DeepEquals(saved["Editor"], CoreSerializer.SerializeToJsonObject(b.EditorConfig)),
                Is.True,
                saved["Editor"]?.ToJsonString()
            );
            Assert.That(
                saved["View"]?["Theme"]?.GetValue<string>(),
                Is.EqualTo(BuiltinThemeIds.Light),
                "the other sections are still merged"
            );
        });
    }

    [Test]
    public void A_value_that_repeats_a_key_in_the_file_does_not_fail_a_save()
    {
        GlobalConfiguration config = Restore(
            "{\"Editor\": {\"IsRippleEnabled\": true, \"FutureSetting\": {\"a\": 1, \"a\": 2}}}"
        );

        // The first save after a restore, and one after it.
        Assert.DoesNotThrow(() => config.GraphicsConfig.SelectedGpuName.Value = "first");
        Assert.DoesNotThrow(() => config.GraphicsConfig.SelectedGpuName.Value = "second");

        GlobalConfiguration next = Start();
        Assert.Multiple(() =>
        {
            Assert.That(next.GraphicsConfig.SelectedGpuName.Value, Is.EqualTo("second"));
            Assert.That(next.EditorConfig.IsRippleEnabled.Value, Is.True);
            Assert.That(File.ReadAllText(SettingsPath), Does.Contain("\"FutureSetting\""));
        });
    }

    // Builds before 1.0.0-preview.2 write the section under this key, and a restore reads it in place of "View", so
    // writing it back would hide every later change to the section.
    [Test]
    public void A_lower_case_section_another_writer_added_is_read_in_place_of_the_section_and_not_written_back()
    {
        (GlobalConfiguration _, GlobalConfiguration b) = StartTwo();
        Rewrite(json =>
        {
            var view = (JsonObject)json["View"]!.DeepClone();
            view["Theme"] = BuiltinThemeIds.Light;
            json["view"] = view;
        });

        b.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(ReadSaved().ContainsKey("view"), Is.False);
            Assert.That(Start().ViewConfig.Theme.Value, Is.EqualTo(BuiltinThemeIds.Light));
        });
    }

    [Test]
    public void A_save_to_another_path_writes_the_whole_memory()
    {
        (GlobalConfiguration _, GlobalConfiguration b) = StartTwo();
        // Nothing of a file this instance never read is merged, whatever it holds.
        File.WriteAllText(
            OtherPath,
            new JsonObject
            {
                ["View"] = new JsonObject { ["Theme"] = BuiltinThemeIds.Light },
                ["Elsewhere"] = 1,
            }.ToJsonString()
        );

        b.Save(OtherPath);

        JsonObject saved = JsonNode.Parse(File.ReadAllText(OtherPath))!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(saved["View"]?["Theme"]?.GetValue<string>(), Is.EqualTo(b.ViewConfig.Theme.Value));
            Assert.That(saved.ContainsKey("Elsewhere"), Is.False);
        });
    }

    // A change saves to the path of the last save, which is then the file this instance merges with.
    [Test]
    public void After_a_save_to_another_path_the_next_saves_merge_with_that_file()
    {
        (GlobalConfiguration _, GlobalConfiguration b) = StartTwo();
        b.Save(OtherPath);
        JsonObject other = JsonNode.Parse(File.ReadAllText(OtherPath))!.AsObject();
        other["View"]!["Theme"] = BuiltinThemeIds.Light;
        File.WriteAllText(OtherPath, other.ToJsonString());

        b.EditorConfig.SeekOnTimelineClick.Value = false;

        JsonObject saved = JsonNode.Parse(File.ReadAllText(OtherPath))!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(saved["View"]?["Theme"]?.GetValue<string>(), Is.EqualTo(BuiltinThemeIds.Light));
            Assert.That(saved["Editor"]?["SeekOnTimelineClick"]?.GetValue<bool>(), Is.False);
        });
    }

    // A save can run on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        GlobalConfiguration config = Restore("{}");
        TimeSpan waited;
        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            config.GraphicsConfig.SelectedGpuName.Value = "GPU";
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Start().GraphicsConfig.SelectedGpuName.Value, Is.EqualTo("GPU"));
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        GlobalConfiguration config = Restore("{}");
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(LockPath);

        config.GraphicsConfig.SelectedGpuName.Value = "GPU";

        Assert.That(Start().GraphicsConfig.SelectedGpuName.Value, Is.EqualTo("GPU"));
    }

    // Deleting it would let an instance that waits for it and one that creates it anew each hold a lock.
    [Test]
    public void A_save_leaves_its_lock_file_behind_and_free()
    {
        GlobalConfiguration config = Restore("{}");

        config.GraphicsConfig.SelectedGpuName.Value = "GPU";

        Assert.That(File.Exists(LockPath), Is.True);
        Assert.DoesNotThrow(() =>
            new FileStream(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose()
        );
    }

    // Without the lock, a save can read the file before the other instance's save and replace it after.
    [Test]
    public void Two_instances_that_save_at_the_same_time_lose_no_change()
    {
        (GlobalConfiguration a, GlobalConfiguration b) = StartTwo();

        // Few enough that neither instance waits for the other's whole run, which would outlast the wait for the lock.
        Parallel.Invoke(
            () =>
            {
                for (int i = 1; i <= 10; i++)
                    a.GraphicsConfig.SelectedGpuName.Value = $"GPU {i}";
            },
            () =>
            {
                for (int i = 1; i <= 10; i++)
                    b.EditorConfig.IdleUnloadTimeoutMinutes.Value = 100 + i;
            }
        );

        GlobalConfiguration next = Start();
        Assert.Multiple(() =>
        {
            Assert.That(next.GraphicsConfig.SelectedGpuName.Value, Is.EqualTo("GPU 10"));
            Assert.That(next.EditorConfig.IdleUnloadTimeoutMinutes.Value, Is.EqualTo(110));
        });
    }
}
