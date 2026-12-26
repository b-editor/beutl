using System.Text;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// The output presets in a settings file (#5196): exported as the document keeps them, and imported as additions.
public sealed partial class SettingsSyncOutputPresetsTests
{
    [Test]
    public async Task A_file_holds_the_users_presets_without_platform_presets_and_destination_files()
    {
        PresetProcess process = Launch(
            "PC-1",
            Entry("Web", "web", destinationFile: @"C:\Users\me\Videos\web.mp4"),
            Entry("Web", "web-again"),
            Entry("Fancy", "fancy", extension: NotInstalled)
        );

        string text = Encoding.UTF8.GetString((await process.Service.ExportAsync()).Content);
        JsonObject presets = JsonNode.Parse(text)!["documents"]![OutputPresets]!["presets"]!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(presets.Select(pair => pair.Key), Is.EquivalentTo(new[] { "preset/Web", "preset/Fancy" }));
            Assert.That(presets["preset/Web"]!["Json"]!["Marker"]!.GetValue<string>(), Is.EqualTo("web"));
            Assert.That(text, Does.Not.Contain("DestinationFile").And.Not.Contain("Videos"));
            Assert.That(
                text,
                Does.Not.Contain("PresetKey").And.Not.Contain(PlatformKey).And.Not.Contain("platform-PC-1")
            );
        });
    }

    // Neither PC ever turned sync on.
    [Test]
    public async Task An_import_adds_the_files_presets_takes_its_version_of_a_name_both_have_and_removes_none()
    {
        PresetProcess source = Launch("PC-1", Entry("Web", "web-from-the-file"), Entry("Archive", "archive"));
        byte[] file = (await source.Service.ExportAsync()).Content;
        PresetProcess target = Launch(
            "PC-2",
            Entry("Mobile", "mobile"),
            Entry("Web", "web-here", destinationFile: @"D:\out\web.mp4"),
            Entry("Web", "web-second")
        );

        SettingsSyncFileImportResult result = await ImportAsync(target, file);

        Assert.Multiple(() =>
        {
            Assert.That(result.Imported, Does.Contain(OutputPresets));
            Assert.That(result.Failed, Is.Empty);
            // The first preset of the name takes the file's version in its place. A second one of the name is not the
            // synced one, and stays.
            Assert.That(
                target.UserPresets,
                Is.EqualTo(
                    new[]
                    {
                        ("Mobile", "mobile"),
                        ("Web", "web-from-the-file"),
                        ("Web", "web-second"),
                        ("Archive", "archive"),
                    }
                )
            );
            // Saved, with the destination file the preset had here.
            Assert.That(target.UserEntries(), Is.EqualTo(target.UserPresets));
            Assert.That(
                target.FileEntries()[2]!["Json"]!["DestinationFile"]!.GetValue<string>(),
                Is.EqualTo(@"D:\out\web.mp4")
            );
            Assert.That(target.PlatformPresets, Is.EqualTo(new[] { "platform-PC-2" }));
            Assert.That(target.Outbox, Is.Empty);
            Assert.That(
                _server.Requests.Count(request => request.StartsWith("PUT ", StringComparison.Ordinal)),
                Is.Zero
            );
        });
    }

    [Test]
    public async Task An_import_on_a_synced_PC_takes_the_presets_to_the_cloud_and_the_other_PCs()
    {
        PresetProcess source = Launch("PC-0", Entry("Web", "web-from-the-file"), Entry("Archive", "archive"));
        byte[] file = (await source.Service.ExportAsync()).Content;
        PresetProcess first = Launch("PC-1", Entry("Web", "web"));
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        PresetProcess second = Launch("PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        await ImportAsync(first, file);

        Assert.That(
            first.Outbox.Select(entry => (entry.Document, entry.Key, entry.Removed)),
            Is.EquivalentTo(new[] { (OutputPresets, "preset/Web", false), (OutputPresets, "preset/Archive", false) })
        );

        // The import asked for a cycle, as an edit does.
        first.Process.Time.Advance(SettingsSyncService.DebounceDelay);
        await first.Service.LastTriggeredSync;
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(
                CloudPresets()["preset/Web"]!["Json"]!["Marker"]!.GetValue<string>(),
                Is.EqualTo("web-from-the-file")
            );
            Assert.That(
                second.UserPresets,
                Is.EquivalentTo(new[] { ("Web", "web-from-the-file"), ("Archive", "archive") })
            );
        });

        // The same file again changes nothing, and records nothing.
        await ImportAsync(first, file);
        Assert.That(first.Outbox, Is.Empty);
    }

    // A file made by hand may name a destination file, which is a path of the PC it was written on.
    [Test]
    public async Task A_destination_file_that_a_file_names_is_not_taken()
    {
        PresetProcess source = Launch("PC-0", Entry("Web", "web-from-the-file"));
        JsonObject file = JsonNode.Parse((await source.Service.ExportAsync()).Content)!.AsObject();
        file["documents"]![OutputPresets]!["presets"]!["preset/Web"]!["Json"]!["DestinationFile"] =
            @"C:\elsewhere\web.mp4";
        // And a preset in a form this build does not read, which is skipped.
        file["documents"]![OutputPresets]!["presets"]!["preset/Broken"] = "not a preset";
        PresetProcess target = Launch("PC-1");
        await target.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        await ImportAsync(target, Encoding.UTF8.GetBytes(file.ToJsonString()));

        Assert.Multiple(() =>
        {
            Assert.That(target.UserPresets, Is.EqualTo(new[] { ("Web", "web-from-the-file") }));
            Assert.That(File.ReadAllText(target.PresetsPath), Does.Not.Contain("elsewhere"));
            Assert.That(target.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "preset/Web" }));
            Assert.That(target.Outbox[0].Value!.ToJsonString(), Does.Not.Contain("DestinationFile"));
        });
    }

    // Reads a file and takes it, as the section does after the confirmation.
    private static async Task<SettingsSyncFileImportResult> ImportAsync(PresetProcess process, byte[] file)
    {
        using var stream = new MemoryStream(file);
        return await process.Service.ImportAsync(await process.Service.ReadImportAsync(stream));
    }
}
