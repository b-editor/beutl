using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Components.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The "prompt-library" document (#5087) end to end against the in-memory server: the templates and the pinned prompts
// of the account's library file.
[TestFixture]
public sealed class SettingsSyncPromptLibraryTests
{
    private const string Account = SettingsSyncLibraryTestWorld.Account;
    private const string PromptLibrary = SettingsSyncLibraryTestWorld.PromptLibrary;

    private SettingsSyncLibraryTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncLibraryTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    [Test]
    public async Task Two_environments_converge_on_the_prompt_library_and_the_palettes()
    {
        SettingsSyncLibraryTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        PromptTemplate cinematic = first.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "a cinematic shot");
        PromptHistoryEntry pan = first.Pin(PromptTaskKind.Video, "a slow pan");
        var brand = new ColorPalette("Brand", [new PaletteColor(0xFF112233, "Ink")]);
        first.Palettes.AddPalette(PaletteScope.User, brand);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncLibraryTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(second.Library.Templates, Is.EqualTo(new[] { cinematic }));
            Assert.That(second.PinnedPrompts, Is.EqualTo(new[] { pan }));
            Assert.That(second.UserPalettes, Is.EqualTo(new[] { brand }));
        });

        // An edit on either environment reaches the other.
        PromptTemplate moody = second.Library.SaveTemplate("Moody", PromptTaskKind.ImageEdit, "make it moody");
        var skin = new ColorPalette("Skin tones", [new PaletteColor(0xFFE0AC69)]);
        second.Palettes.AddPalette(PaletteScope.User, skin);
        first.Library.SetTemplatePinned(cinematic.Id, true);
        await second.SyncAsync();
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Library.Templates, Is.EquivalentTo(new[] { cinematic with { IsPinned = true }, moody }));
            Assert.That(second.Library.Templates, Is.EquivalentTo(first.Library.Templates));
            Assert.That(second.PinnedPrompts, Is.EqualTo(first.PinnedPrompts));
            Assert.That(first.UserPalettes, Is.EqualTo(new[] { brand, skin }));
            Assert.That(second.UserPalettes, Is.EqualTo(first.UserPalettes));
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(second.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(first.Service.Documents, Is.EqualTo(new[]
            {
                SettingsSyncSettingsDocument.DocumentName, SettingsSyncKeymapDocument.DocumentName,
                PromptLibrary, SettingsSyncLibraryTestWorld.ColorPalettes,
            }));
        });
    }

    // A key missing from the cloud was removed elsewhere. Unpinning removes a prompt too: the file no longer keeps it.
    [Test]
    public async Task A_removal_on_one_environment_removes_the_entry_on_the_other()
    {
        SettingsSyncLibraryTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        PromptTemplate removed = first.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "a cinematic shot");
        PromptTemplate kept = first.Library.SaveTemplate("Moody", PromptTaskKind.Image, "make it moody");
        PromptHistoryEntry deleted = first.Pin(PromptTaskKind.Video, "a slow pan");
        PromptHistoryEntry unpinned = first.Pin(PromptTaskKind.Video, "a fast zoom");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncLibraryTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(second.PinnedPrompts, Is.EquivalentTo(new[] { deleted, unpinned }));

        first.Library.DeleteTemplate(removed.Id);
        first.Library.DeleteHistory(deleted.Id);
        first.Library.SetHistoryPinned(unpinned.Id, false);
        await first.SyncAsync();
        int puts = _world.Puts(PromptLibrary);
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key),
                Is.EqualTo(new[] { SettingsSyncPromptLibraryDocument.TemplateKey(kept.Id) }));
            Assert.That(second.Library.Templates, Is.EqualTo(new[] { kept }));
            Assert.That(second.Library.History, Is.Empty);
            Assert.That(second.ReopenLibrary().Templates, Is.EqualTo(new[] { kept }));
            Assert.That(second.ReopenLibrary().History, Is.Empty);
            // Removing them here was an apply, not an edit: nothing goes back to the cloud.
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(_world.Puts(PromptLibrary), Is.EqualTo(puts));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Turning_sync_on_unions_the_cloud_and_this_environment_whatever_the_choice(bool replaceCloud)
    {
        SettingsSyncEnableChoice choice = replaceCloud ? SettingsSyncEnableChoice.ReplaceCloud : SettingsSyncEnableChoice.UseCloud;
        SettingsSyncLibraryTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        PromptTemplate cloudTemplate = first.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "a cinematic shot");
        PromptHistoryEntry cloudPrompt = first.Pin(PromptTaskKind.Video, "a slow pan");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncLibraryTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        PromptTemplate localTemplate = second.Library.SaveTemplate("Moody", PromptTaskKind.Image, "make it moody");
        PromptHistoryEntry localPrompt = second.Pin(PromptTaskKind.Image, "a quiet street");
        await second.Service.EnableAsync(choice);
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EquivalentTo(new[]
            {
                SettingsSyncPromptLibraryDocument.TemplateKey(cloudTemplate.Id),
                SettingsSyncPromptLibraryDocument.TemplateKey(localTemplate.Id),
                SettingsSyncPromptLibraryDocument.HistoryKey(cloudPrompt.Id),
                SettingsSyncPromptLibraryDocument.HistoryKey(localPrompt.Id),
            }));
            foreach (SettingsSyncLibraryTestProcess process in new[] { first, second })
            {
                Assert.That(process.Library.Templates, Is.EquivalentTo(new[] { cloudTemplate, localTemplate }));
                Assert.That(process.PinnedPrompts, Is.EquivalentTo(new[] { cloudPrompt, localPrompt }));
                Assert.That(process.Outbox, Is.Empty);
            }
        });
    }

    // Both sides have the entry only after sync was on before. The choice settles which one stays.
    [TestCase(false, "changed in the cloud")]
    [TestCase(true, "changed here")]
    public async Task Turning_sync_on_settles_an_entry_both_sides_have_by_the_choice(bool replaceCloud, string expected)
    {
        SettingsSyncEnableChoice choice = replaceCloud ? SettingsSyncEnableChoice.ReplaceCloud : SettingsSyncEnableChoice.UseCloud;
        SettingsSyncLibraryTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        PromptTemplate template = first.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "a cinematic shot");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncLibraryTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await second.Service.DisableAsync();

        // Saving under the same name changes the template, which keeps its id.
        second.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "changed here");
        first.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "changed in the cloud");
        await first.SyncAsync();
        await second.Service.EnableAsync(choice);

        Assert.Multiple(() =>
        {
            Assert.That(second.Library.Templates.Select(item => (item.Id, item.Prompt)),
                Is.EqualTo(new[] { (template.Id, expected) }));
            Assert.That(
                _world.CloudEntries()[SettingsSyncPromptLibraryDocument.TemplateKey(template.Id)]!["prompt"]!.GetValue<string>(),
                Is.EqualTo(expected));
        });
    }

    [Test]
    public async Task An_apply_goes_through_the_librarys_write_path_and_is_not_recorded()
    {
        SettingsSyncLibraryTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncLibraryTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        // An unpinned prompt is in this process's memory only, and stays there.
        PromptHistoryEntry recent = second.Library.Record(PromptTaskKind.Image, "a scratch idea");
        int published = 0;
        using IDisposable subscription = PromptLibraryChangeHub.Subscribe(path =>
        {
            if (path == second.Library.StoragePath)
                published++;
        });

        PromptTemplate template = first.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "a cinematic shot");
        PromptHistoryEntry pinned = first.Pin(PromptTaskKind.Video, "a slow pan");
        await first.SyncAsync();
        int puts = _world.Puts(PromptLibrary);
        await second.SyncAsync();
        // Read before the next cycle, which would send a recorded apply and leave the outbox empty again.
        IReadOnlyList<SettingsSyncOutboxEntry> recorded = second.Outbox;
        // The same content again changes nothing, so nothing is written or published.
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Library.Templates, Is.EqualTo(new[] { template }));
            Assert.That(second.Library.History, Is.EqualTo(new[] { recent, pinned }));
            // On disk, as the library writes it: a process starting now reads the entries.
            Assert.That(second.ReopenLibrary().Templates, Is.EqualTo(new[] { template }));
            Assert.That(second.ReopenLibrary().History, Is.EqualTo(new[] { pinned }));
            // Open views refresh, once.
            Assert.That(published, Is.EqualTo(1));
            Assert.That(recorded, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(_world.Puts(PromptLibrary), Is.EqualTo(puts));
        });
    }

    // The cycle applies the content it pushed. An entry saved during the push is not in it, and one deleted during the
    // push still is; the outbox has both, so they stay as they are here until the next cycle sends them.
    [Test]
    public async Task An_edit_made_while_a_push_is_in_flight_survives_the_apply()
    {
        SettingsSyncLibraryTestProcess process = _world.Launch(_world.NewHome(), "PC-1");
        PromptTemplate synced = process.Library.SaveTemplate("Synced", PromptTaskKind.Image, "already in the cloud");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PromptTemplate? saved = null;
        _world.Server.BeforePut = (_, name) =>
        {
            if (name == PromptLibrary && saved is null)
            {
                saved = process.Library.SaveTemplate("Saved meanwhile", PromptTaskKind.Image, "not in the push");
                process.Library.DeleteTemplate(synced.Id);
            }

            return Task.CompletedTask;
        };

        PromptTemplate pushed = process.Library.SaveTemplate("Pushed", PromptTaskKind.Video, "starts the push");
        await process.SyncAsync();

        string syncedKey = SettingsSyncPromptLibraryDocument.TemplateKey(synced.Id);
        string pushedKey = SettingsSyncPromptLibraryDocument.TemplateKey(pushed.Id);
        string savedKey = SettingsSyncPromptLibraryDocument.TemplateKey(saved!.Id);
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EquivalentTo(new[] { syncedKey, pushedKey }));
            Assert.That(process.Library.Templates, Is.EquivalentTo(new[] { pushed, saved }));
            Assert.That(process.Outbox.Select(entry => (entry.Key, entry.Removed)),
                Is.EquivalentTo(new[] { (savedKey, false), (syncedKey, true) }));
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EquivalentTo(new[] { pushedKey, savedKey }));
            Assert.That(process.Library.Templates, Is.EquivalentTo(new[] { pushed, saved }));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task Unpinned_prompts_are_not_synced()
    {
        SettingsSyncLibraryTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncLibraryTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        PromptHistoryEntry entry = first.Library.Record(PromptTaskKind.Image, "a scratch idea");
        Assert.That(first.Outbox, Is.Empty);
        await first.SyncAsync();
        Assert.That(_world.CloudEntries(), Is.Empty);

        // Pinned, the file keeps it, and every later use of it is an edit of it.
        first.Library.SetHistoryPinned(entry.Id, true);
        first.Library.Record(PromptTaskKind.Image, "a scratch idea");
        string key = SettingsSyncPromptLibraryDocument.HistoryKey(entry.Id);
        Assert.That(first.Outbox.Select(pending => pending.Key), Is.EqualTo(new[] { key }));
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { key }));
            Assert.That(second.PinnedPrompts.Select(item => (item.Id, item.Prompt, item.UseCount)),
                Is.EqualTo(new[] { (entry.Id, "a scratch idea", 2) }));
        });
    }

    // The library re-reads the file on every write, so the stale process's memory takes in what the other process
    // applied. Only its own write is its edit: pushing the rest would bring back what was removed since.
    [Test]
    public async Task Of_two_processes_on_one_home_the_stale_one_pushes_only_its_own_edit()
    {
        string home = _world.NewHome();
        SettingsSyncLibraryTestProcess current = _world.Launch(home, "PC-1");
        SettingsSyncLibraryTestProcess stale = _world.Launch(home, "PC-1");
        SettingsSyncLibraryTestProcess other = _world.Launch(_world.NewHome(), "PC-2");
        await current.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await other.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        PromptTemplate elsewhere = other.Library.SaveTemplate("Elsewhere", PromptTaskKind.Image, "from the other PC");
        await other.SyncAsync();
        // The other process on the home writes it to the file; then the other environment removes it again.
        await current.SyncAsync();
        other.Library.DeleteTemplate(elsewhere.Id);
        await other.SyncAsync();

        PromptTemplate own = stale.Library.SaveTemplate("Own", PromptTaskKind.Image, "from the stale process");
        string ownKey = SettingsSyncPromptLibraryDocument.TemplateKey(own.Id);
        Assert.That(stale.Library.Templates, Is.EquivalentTo(new[] { elsewhere, own }));
        Assert.That(stale.Outbox.Select(pending => pending.Key), Is.EqualTo(new[] { ownKey }));
        await stale.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EqualTo(new[] { ownKey }));
            Assert.That(stale.Library.Templates, Is.EqualTo(new[] { own }));
            Assert.That(stale.Outbox, Is.Empty);
        });
    }

    // One process on the home turns sync on. A template another process saved since this one read the file must go
    // up with the rest, or the apply would take it for removed.
    [Test]
    public async Task Turning_sync_on_takes_the_entries_from_the_file_not_from_this_processs_memory()
    {
        string home = _world.NewHome();
        SettingsSyncLibraryTestProcess enabling = _world.Launch(home, "PC-1");
        SettingsSyncLibraryTestProcess writer = _world.Launch(home, "PC-1");
        PromptTemplate saved = writer.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "a cinematic shot");
        Assert.That(enabling.Library.Templates, Is.Empty);

        await enabling.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudEntries().Select(pair => pair.Key),
                Is.EqualTo(new[] { SettingsSyncPromptLibraryDocument.TemplateKey(saved.Id) }));
            Assert.That(enabling.ReopenLibrary().Templates, Is.EqualTo(new[] { saved }));
        });
    }

    // What a load rejects must never reach the file: the next load would set the whole library aside as corrupt.
    [Test]
    public async Task An_entry_this_build_cannot_read_stays_in_the_cloud_and_is_not_applied()
    {
        SettingsSyncLibraryTestProcess process = _world.Launch(_world.NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        var good = Guid.NewGuid();
        string goodKey = SettingsSyncPromptLibraryDocument.TemplateKey(good);
        string unknownKind = SettingsSyncPromptLibraryDocument.TemplateKey(Guid.NewGuid());
        string emptyPrompt = SettingsSyncPromptLibraryDocument.HistoryKey(Guid.NewGuid());
        // A template and a prompt never share an id.
        string sharedId = SettingsSyncPromptLibraryDocument.HistoryKey(good);
        string futureKind = "voice/" + Guid.NewGuid().ToString("D");
        _world.Server.Update(Account, PromptLibrary, content =>
        {
            JsonObject entries = content["entries"]!.AsObject();
            entries[goodKey] = Template("Cinematic", "image", "a cinematic shot");
            entries[unknownKind] = Template("Hologram", "hologram", "a hologram");
            entries[emptyPrompt] = Prompt("image", "   ");
            entries[sharedId] = Prompt("image", "a quiet street");
            entries[futureKind] = new JsonObject { ["voice"] = "calm" };
        });
        string cloud = _world.Server.Read(Account, PromptLibrary)!.ToJsonString();
        int puts = _world.Puts(PromptLibrary);

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Library.Templates.Select(item => (item.Id, item.Name)), Is.EqualTo(new[] { (good, "Cinematic") }));
            Assert.That(process.Library.History, Is.Empty);
            Assert.That(process.ReopenLibrary().Templates.Select(item => item.Id), Is.EqualTo(new[] { good }));
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(process.Library.StoragePath)!, "*.corrupt-*"), Is.Empty);
            Assert.That(_world.Server.Read(Account, PromptLibrary)!.ToJsonString(), Is.EqualTo(cloud));
            Assert.That(_world.Puts(PromptLibrary), Is.EqualTo(puts));
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });

        // An edit here goes up beside them.
        PromptTemplate own = process.Library.SaveTemplate("Own", PromptTaskKind.Image, "mine");
        await process.SyncAsync();

        Assert.That(_world.CloudEntries().Select(pair => pair.Key), Is.EquivalentTo(new[]
        {
            goodKey, unknownKind, emptyPrompt, sharedId, futureKind, SettingsSyncPromptLibraryDocument.TemplateKey(own.Id),
        }));
    }

    // The library is one file per account. Sync is this account's, so another account's file is neither read as an
    // edit nor written by an apply.
    [Test]
    public async Task Another_accounts_library_is_neither_recorded_nor_written()
    {
        SettingsSyncLibraryTestProcess process = _world.Launch(_world.NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        var others = new PersistentPromptLibrary(
            Path.Combine(Path.GetDirectoryName(process.Library.StoragePath)!, "another-account.json"));

        // As a generation that ends after its account signed out writes.
        PromptTemplate theirs = others.SaveTemplate("Theirs", PromptTaskKind.Image, "another account's");
        Assert.That(process.Outbox, Is.Empty);

        // The other account signs in while a cycle runs: after the cycle read this account's library, before it applies.
        var remote = Guid.NewGuid();
        _world.Server.Update(Account, PromptLibrary, content =>
            content["entries"]![SettingsSyncPromptLibraryDocument.TemplateKey(remote)] = Template("Remote", "image", "from the cloud"));
        process.Library.SaveTemplate("Mine", PromptTaskKind.Image, "this account's");
        _world.Server.BeforePut = (_, name) =>
        {
            if (name == PromptLibrary)
                process.CurrentLibrary = others;

            return Task.CompletedTask;
        };
        await process.SyncAsync();

        Assert.That(others.ReadPersisted().Templates, Is.EqualTo(new[] { theirs }));

        // Back on its own account, the next cycle applies what that one skipped.
        _world.Server.BeforePut = null;
        process.CurrentLibrary = process.Library;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Library.Templates.Select(item => item.Name), Is.EquivalentTo(new[] { "Mine", "Remote" }));
            Assert.That(others.ReadPersisted().Templates, Is.EqualTo(new[] { theirs }));
        });
    }

    // Turned on without this environment's entries, the next cycle would take them for removed elsewhere and remove
    // them. So turning sync on fails instead, and leaves sync as it was.
    [Test]
    public async Task Turning_sync_on_fails_when_the_library_cannot_be_read()
    {
        SettingsSyncLibraryTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        PromptTemplate cloudTemplate = first.Library.SaveTemplate("Cinematic", PromptTaskKind.Image, "a cinematic shot");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncLibraryTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        PromptTemplate localTemplate = second.Library.SaveTemplate("Moody", PromptTaskKind.Image, "make it moody");

        second.CurrentLibrary = null;
        await Assert.ThrowsAsync<SettingsSyncException>(() => second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud));

        Assert.Multiple(() =>
        {
            Assert.That(second.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
            Assert.That(second.Library.Templates, Is.EqualTo(new[] { localTemplate }));
        });

        second.CurrentLibrary = second.Library;
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.That(second.Library.Templates, Is.EquivalentTo(new[] { cloudTemplate, localTemplate }));
    }

    private static JsonObject Template(string name, string taskKind, string prompt) => new()
    {
        ["name"] = name,
        ["taskKind"] = taskKind,
        ["prompt"] = prompt,
        ["createdAtUtc"] = "2026-12-01T00:00:00+00:00",
        ["updatedAtUtc"] = "2026-12-01T00:00:00+00:00",
        ["isPinned"] = false,
    };

    private static JsonObject Prompt(string taskKind, string prompt) => new()
    {
        ["taskKind"] = taskKind,
        ["prompt"] = prompt,
        ["lastUsedAtUtc"] = "2026-12-01T00:00:00+00:00",
        ["useCount"] = 1,
    };
}
