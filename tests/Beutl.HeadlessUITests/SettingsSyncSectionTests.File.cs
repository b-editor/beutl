using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Moq;
using State = Beutl.ViewModels.SettingsPages.SettingsSyncSectionState;

namespace Beutl.HeadlessUITests;

// "Export to a file…" and "Import from a file…" of the section's "…" menu (#5196). With BEUTL_HEADLESS_CAPTURE_DIR
// set, the page tests save each state as settings-sync/file-<name>.png, in Japanese.
public sealed partial class SettingsSyncSectionTests
{
    private const string FileName = "beutl-settings-2026-12-01.json";
    private const string SeekKey = "Editor.SeekOnTimelineClick";

    [TestCase("", "Export to a file…", "Import from a file…")]
    [TestCase("ja", "ファイルにエクスポート…", "ファイルからインポート…")]
    [TestCase("es", "Exportar a un archivo…", "Importar desde un archivo…")]
    [TestCase("ko-KR", "파일로 내보내기…", "파일에서 가져오기…")]
    [TestCase("zh-CN", "导出到文件…", "从文件导入…")]
    public void The_file_actions_are_named_in_every_language(string culture, string export, string import)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Multiple(() =>
            {
                Assert.That(SettingsStrings.SettingsSync_ExportToFile, Is.EqualTo(export));
                Assert.That(SettingsStrings.SettingsSync_ImportFromFile, Is.EqualTo(import));
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    // With sync off the menu has the file actions alone, and the confirmation is all the section unfolds.
    [AvaloniaTest, SetUICulture("ja-JP")]
    public async Task Page_off_imports_a_file_after_a_confirmation_in_the_section()
    {
        byte[] file = await ExportFromAnotherPcAsync();
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await using PageHost host = await ShowPageAsync(environment, height: 620);
        UsePickers(host, open: (FileName, file));

        FAMenuFlyoutItem[] items = await OpenMoreMenuAsync(host);
        Assert.That(
            items.Select(item => item.Text),
            Is.EqualTo(new[] { SettingsStrings.SettingsSync_ExportToFile, SettingsStrings.SettingsSync_ImportFromFile })
        );
        await CaptureAsync(host, "file-menu-off");

        Click(host, items[1]);
        await WaitUntilAsync(() => host.Sync.IsConfirmingImport.Value);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Named("ConfirmImportButton").IsEffectivelyVisible, Is.True);
            // The confirmation opens below what this window shows of the page, and the page scrolls to it.
            Button confirm = host.Named("ConfirmImportButton");
            Assert.That(
                confirm.TranslatePoint(new Point(0, confirm.Bounds.Height), host.Window)!.Value.Y,
                Is.LessThanOrEqualTo(host.Window.ClientSize.Height)
            );
            Assert.That(host.Item.IsExpanded, Is.True);
            Assert.That(host.Section.FindControl<ItemsControl>("CategoryList")!.IsEffectivelyVisible, Is.False);
            Assert.That(
                host.Sync.ImportConfirmation.Value,
                Does.Contain(FileName)
                    .And.Contain(SettingsStrings.SettingsSync_Import_OtherEnvironment)
                    .And.Not.Contain(SettingsStrings.SettingsSync_Import_SyncOn)
            );
            Assert.That(FileLine(host).IsEffectivelyVisible, Is.False);
            // Nothing changed yet.
            Assert.That(environment.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        }

        await CaptureAsync(host, "file-import-confirmation-off");

        Click(host, host.Named("ConfirmImportButton"));
        await WaitUntilAsync(() => host.Sync.FileMessage.Value is not null);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(
                FileLine(host).Text,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Import_Done, FileName))
            );
            Assert.That(FileLine(host).IsEffectivelyVisible, Is.True);
            AssertFileLineColor(host, "TextFillColorSecondaryBrush");
            Assert.That(host.Sync.IsConfirmingImport.Value, Is.False);
            Assert.That(host.Named("ConfirmImportButton").IsEffectivelyVisible, Is.False);
            // The confirmation was all there was to unfold.
            Assert.That(host.Item.IsExpanded, Is.False);
            // Sync is as it was, and nothing was recorded for it.
            Assert.That(host.Sync.State.Value, Is.EqualTo(State.Off));
            Assert.That(environment.Outbox, Is.Empty);
        }

        await CaptureAsync(host, "file-import-done-off");
    }

    // With sync on the file actions follow the menu's other two, a cancelled confirmation changes nothing, and what an
    // import changes goes to the cloud as an edit does.
    [AvaloniaTest, SetUICulture("ja-JP")]
    public async Task Page_on_offers_the_file_actions_in_the_menu_and_an_import_reaches_the_cloud()
    {
        byte[] file = await ExportFromAnotherPcAsync();
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);
        UsePickers(host, open: (FileName, file));

        FAMenuFlyoutItem[] items = await OpenMoreMenuAsync(host);
        Assert.That(
            items.Select(item => item.Text),
            Is.EqualTo(
                new[]
                {
                    SettingsStrings.SettingsSync_TurnOff,
                    SettingsStrings.SettingsSync_DeleteCloudData,
                    SettingsStrings.SettingsSync_ExportToFile,
                    SettingsStrings.SettingsSync_ImportFromFile,
                }
            )
        );
        await CaptureAsync(host, "file-menu-on");

        Click(host, items[3]);
        await WaitUntilAsync(() => host.Sync.IsConfirmingImport.Value);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Named("ConfirmImportButton").IsEffectivelyVisible, Is.True);
            // Sync is on, so the confirmation says last that the other environments get the changes too.
            Assert.That(host.Sync.ImportConfirmation.Value, Does.EndWith(SettingsStrings.SettingsSync_Import_SyncOn));
        }

        await CaptureAsync(host, "file-import-confirmation-on");

        Click(host, host.Named("CancelImportButton"));
        await WaitUntilAsync(() => !host.Sync.IsConfirmingImport.Value);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(host.Sync.FileMessage.Value, Is.Null);
            Assert.That(environment.Outbox, Is.Empty);
        }

        await WaitUntilAsync(() => Menus(host).Length == 0);
        Click(host, (await OpenMoreMenuAsync(host, offset: 3))[3]);
        await WaitUntilAsync(() => host.Sync.IsConfirmingImport.Value);
        HeadlessTestHelpers.Render(3);
        Click(host, host.Named("ConfirmImportButton"));
        await WaitUntilAsync(() => host.Sync.FileMessage.Value is not null);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(
                FileLine(host).Text,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Import_Done, FileName))
            );
            Assert.That(host.Named("ConfirmImportButton").IsEffectivelyVisible, Is.False);
            // The details stay open: sync is on.
            Assert.That(host.Item.IsExpanded, Is.True);
            Assert.That(environment.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { SeekKey }));
            Assert.That(_server.Read(Account, Settings)!["values"]![SeekKey]!["default"]!.GetValue<bool>(), Is.True);
        }

        await CaptureAsync(host, "file-import-done-on");

        // The import asked for a cycle, as an edit does.
        _time.Advance(SettingsSyncService.DebounceDelay);
        await environment.Service.LastTriggeredSync;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_server.Read(Account, Settings)!["values"]![SeekKey]!["default"]!.GetValue<bool>(), Is.False);
            Assert.That(environment.Outbox, Is.Empty);
        }
    }

    // Turning sync off folds the details, but not under a confirmation that waits in them.
    [AvaloniaTest]
    public async Task Page_keeps_the_confirmation_open_when_sync_turns_off_under_it()
    {
        byte[] file = await ExportFromAnotherPcAsync();
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await using PageHost host = await ShowPageAsync(environment);
        UsePickers(host, open: (FileName, file));
        Click(host, (await OpenMoreMenuAsync(host))[3]);
        await WaitUntilAsync(() => host.Sync.IsConfirmingImport.Value);
        await WaitUntilAsync(() => Menus(host).Length == 0);
        Assert.That(host.Sync.ImportConfirmation.Value, Does.Contain(SettingsStrings.SettingsSync_Import_SyncOn));

        Click(host, (await OpenMoreMenuAsync(host, offset: 3))[0]);
        await WaitUntilAsync(() => host.Sync.State.Value == State.Off);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Item.IsExpanded, Is.True);
            Assert.That(host.Named("ConfirmImportButton").IsEffectivelyVisible, Is.True);
            // The other environments no longer get what the import changes, and the confirmation no longer says so.
            Assert.That(
                host.Sync.ImportConfirmation.Value,
                Does.Not.Contain(SettingsStrings.SettingsSync_Import_SyncOn)
            );
            Assert.That(host.Section.FindControl<ItemsControl>("CategoryList")!.IsEffectivelyVisible, Is.False);
        }

        Click(host, host.Named("ConfirmImportButton"));
        await WaitUntilAsync(() => host.Sync.FileMessage.Value is not null);
        HeadlessTestHelpers.Render(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(host.Item.IsExpanded, Is.False);
            Assert.That(environment.Outbox, Is.Empty);
        }
    }

    [AvaloniaTest, SetUICulture("ja-JP")]
    public async Task Page_says_why_a_file_is_refused_and_asks_nothing()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await using PageHost host = await ShowPageAsync(environment, height: 620);
        UsePickers(host, open: ("notes.json", Encoding.UTF8.GetBytes("""{ "title": "not a settings file" }""")));

        Click(host, (await OpenMoreMenuAsync(host))[1]);
        await WaitUntilAsync(() => host.Sync.FileMessage.Value is not null);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                FileLine(host).Text,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Import_NotSettingsFile, "notes.json"))
            );
            Assert.That(FileLine(host).IsEffectivelyVisible, Is.True);
            AssertFileLineColor(host, "SystemFillColorCautionBrush");
            Assert.That(host.Sync.IsConfirmingImport.Value, Is.False);
            Assert.That(host.Item.IsExpanded, Is.False);
            // The status line still says what sync is.
            Assert.That(host.StatusLine.Text, Is.EqualTo(SettingsStrings.SettingsSync_Description));
        }

        await CaptureAsync(host, "file-import-refused");
    }

    [AvaloniaTest, SetUICulture("ja-JP")]
    public async Task Page_exports_to_the_file_the_picker_returns()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await using PageHost host = await ShowPageAsync(environment, height: 620);
        FilePickers pickers = UsePickers(host, save: FileName);

        Click(host, (await OpenMoreMenuAsync(host))[0]);
        await WaitUntilAsync(() => host.Sync.FileMessage.Value is not null);
        HeadlessTestHelpers.Render(3);

        JsonObject written = JsonNode.Parse(pickers.Written.ToArray())!.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(written["type"]!.GetValue<string>(), Is.EqualTo("beutl-settings"));
            Assert.That(written["environment"]!["id"]!.GetValue<string>(), Is.EqualTo(environment.Id));
            Assert.That(written["documents"]![Settings]!["values"]![SeekKey]!.GetValue<bool>(), Is.False);
            Assert.That(
                pickers.SaveOptions!.SuggestedFileName,
                Does.Match(@"^beutl-settings-\d{4}-\d{2}-\d{2}\.json$")
            );
            Assert.That(pickers.SaveOptions.DefaultExtension, Is.EqualTo("json"));
            Assert.That(pickers.SaveOptions.FileTypeChoices!.Single().Patterns, Is.EqualTo(new[] { "*.json" }));
            Assert.That(
                pickers.SaveOptions.FileTypeChoices!.Single().Name,
                Is.EqualTo(SettingsStrings.SettingsSync_FileType)
            );
            Assert.That(
                FileLine(host).Text,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Export_Done, FileName))
            );
            AssertFileLineColor(host, "TextFillColorSecondaryBrush");
            Assert.That(host.Item.IsExpanded, Is.False);
        }

        await CaptureAsync(host, "file-export-done");
    }

    [AvaloniaTest]
    public async Task Page_does_nothing_when_a_picker_is_dismissed()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await using PageHost host = await ShowPageAsync(environment, height: 620);
        FilePickers pickers = UsePickers(host);

        Click(host, (await OpenMoreMenuAsync(host))[0]);
        await WaitUntilAsync(() => pickers.SaveOptions is not null);
        await WaitUntilAsync(() => Menus(host).Length == 0);
        Click(host, (await OpenMoreMenuAsync(host, offset: 3))[1]);
        await WaitUntilAsync(() => pickers.OpenOptions is not null);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pickers.OpenOptions!.AllowMultiple, Is.False);
            Assert.That(pickers.OpenOptions.FileTypeFilter![0].Patterns, Is.EqualTo(new[] { "*.json" }));
            Assert.That(pickers.Written.Length, Is.Zero);
            Assert.That(host.Sync.FileMessage.Value, Is.Null);
            Assert.That(host.Sync.IsConfirmingImport.Value, Is.False);
            Assert.That(host.Sync.IsBusy.Value, Is.False);
        }
    }

    // The file the picker returns may be one that exists, and longer than what is written.
    [AvaloniaTest]
    public async Task An_export_leaves_nothing_of_what_the_file_held()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        byte[] expected = (await environment.Service.ExportAsync()).Content;
        var file = new MemoryStream();
        file.Write(new byte[expected.Length + 4096]);
        file.Position = 0;

        await section.ExportAsync(() => Task.FromResult<Stream>(file), FileName);

        Assert.That(file.ToArray(), Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public async Task The_section_says_why_each_kind_of_file_is_refused()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        string valid = Encoding.UTF8.GetString(await ExportFromAnotherPcAsync());
        JsonObject newer = JsonNode.Parse(valid)!.AsObject();
        newer["format"] = 2;
        JsonObject malformed = JsonNode.Parse(valid)!.AsObject();
        malformed["documents"]![Keymap] = 5;
        (Func<Task<Stream>> Open, string Message)[] files =
        [
            (Text("[]"), SettingsStrings.SettingsSync_Import_NotSettingsFile),
            (Text(newer.ToJsonString()), SettingsStrings.SettingsSync_Import_NewerFormat),
            (Text(malformed.ToJsonString()), SettingsStrings.SettingsSync_Import_Malformed),
            (() => Task.FromResult<Stream>(new EndlessStream()), SettingsStrings.SettingsSync_Import_TooLarge),
            (() => throw new IOException("The file is in use."), SettingsStrings.SettingsSync_Import_Unreadable),
        ];

        foreach ((Func<Task<Stream>> open, string message) in files)
        {
            await section.RequestImportAsync(open, FileName);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(section.FileMessage.Value, Is.EqualTo(string.Format(message, FileName)));
                Assert.That(section.IsFileMessageCaution.Value, Is.True);
                Assert.That(section.IsConfirmingImport.Value, Is.False);
                Assert.That(section.HasDetails.Value, Is.False);
                Assert.That(section.IsBusy.Value, Is.False);
            }
        }

        Assert.That(environment.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);

        static Func<Task<Stream>> Text(string text) =>
            () => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text)));
    }

    [AvaloniaTest]
    public async Task The_confirmation_says_what_the_files_origin_decides()
    {
        SettingsSyncTestEnvironment mac = Launch("Mac-1", OSPlatform.OSX);
        byte[] fromMac = (await mac.Service.ExportAsync()).Content;
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        string otherOs = string.Format(SettingsStrings.SettingsSync_Import_OtherOs, "macOS");

        await section.RequestImportAsync(() => Task.FromResult<Stream>(new MemoryStream(fromMac)), FileName);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.IsConfirmingImport.Value, Is.True);
            Assert.That(section.HasDetails.Value, Is.True);
            Assert.That(
                section.ImportConfirmation.Value.Split(Environment.NewLine),
                Is.EqualTo(
                    new[]
                    {
                        string.Format(SettingsStrings.SettingsSync_Import_Confirm, FileName),
                        SettingsStrings.SettingsSync_Import_OtherEnvironment,
                        otherOs,
                    }
                )
            );
        }

        // Another file replaces the one that waits: its confirmation is the one shown.
        byte[] own = (await environment.Service.ExportAsync()).Content;
        await section.RequestImportAsync(() => Task.FromResult<Stream>(new MemoryStream(own)), "own.json");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.IsConfirmingImport.Value, Is.True);
            Assert.That(
                section.ImportConfirmation.Value.Split(Environment.NewLine),
                Is.EqualTo(
                    new[]
                    {
                        string.Format(SettingsStrings.SettingsSync_Import_Confirm, "own.json"),
                        SettingsStrings.SettingsSync_Import_SameEnvironment,
                    }
                )
            );
        }

        section.CancelImport();
        await section.ImportAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.IsConfirmingImport.Value, Is.False);
            Assert.That(section.HasDetails.Value, Is.False);
            Assert.That(section.FileMessage.Value, Is.Null);
        }
    }

    // The app keeps the language it started in, so an import that changes it says that a restart applies it.
    [AvaloniaTest]
    public async Task The_section_says_that_an_imported_language_applies_after_a_restart()
    {
        CultureInfo running = CultureInfo.CurrentUICulture;
        CultureInfo other = CultureInfo.GetCultureInfo(running.TwoLetterISOLanguageName == "ko" ? "ja-JP" : "ko-KR");
        SettingsSyncTestEnvironment source = Launch("PC-0");
        source.Configuration.ViewConfig.UICulture.Value = other;
        byte[] file = (await source.Service.ExportAsync()).Content;
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        environment.Configuration.ViewConfig.UICulture.Value = running;
        SettingsSyncSectionViewModel section = Section(environment);

        await section.RequestImportAsync(() => Task.FromResult<Stream>(new MemoryStream(file)), FileName);
        await section.ImportAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Configuration.ViewConfig.UICulture.Value, Is.EqualTo(other));
            Assert.That(
                section.FileMessage.Value?.Split(Environment.NewLine),
                Is.EqualTo(
                    new[]
                    {
                        string.Format(SettingsStrings.SettingsSync_Import_Done, FileName),
                        SettingsStrings.SettingsSync_Import_LanguageChanged,
                    }
                )
            );
            Assert.That(section.IsFileMessageCaution.Value, Is.False);
        }

        // Back to the language the app runs in: there is nothing to restart for.
        source.Configuration.ViewConfig.UICulture.Value = running;
        byte[] back = (await source.Service.ExportAsync()).Content;
        await section.RequestImportAsync(() => Task.FromResult<Stream>(new MemoryStream(back)), FileName);
        await section.ImportAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Configuration.ViewConfig.UICulture.Value, Is.EqualTo(running));
            Assert.That(
                section.FileMessage.Value,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Import_Done, FileName))
            );
        }
    }

    // A document that cannot be read or written now is named, and the others are exported and imported all the same.
    [AvaloniaTest]
    public async Task The_section_names_what_an_export_left_out_and_what_an_import_could_not_change()
    {
        string files = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"settings-sync-documents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(files);
        DockLayoutPresetService presets = DockLayoutPresetTests.NewService();
        presets.Save("Editing", new JsonObject { ["DockLayout"] = new JsonObject { ["$type"] = "root" } });
        SettingsSyncTestEnvironment source = Launch(
            "PC-0",
            additionalDocuments: [new SettingsSyncDockLayoutsDocument(presets)]
        );
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        byte[] file = (await source.Service.ExportAsync()).Content;
        // The presets' file could not be read here, so the document can be neither written out nor taken.
        string unreadable = Path.Combine(files, "dock-layout-presets.json");
        File.WriteAllText(unreadable, "[]");
        DockLayoutPresetService broken;
        using (new FileStream(unreadable, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            broken = new DockLayoutPresetService(unreadable);
        Assert.That(broken.IsRestored, Is.False);
        SettingsSyncTestEnvironment environment = Launch(
            "PC-1",
            additionalDocuments: [new SettingsSyncDockLayoutsDocument(broken)]
        );
        SettingsSyncSectionViewModel section = Section(environment);
        string dockLayouts = SettingsSyncSectionViewModel.CategoryName(SettingsSyncDockLayoutsDocument.DocumentName);
        var written = new MemoryStream();

        await section.ExportAsync(() => Task.FromResult<Stream>(written), FileName);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                section.FileMessage.Value,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Export_Partial, FileName, dockLayouts))
            );
            Assert.That(section.IsFileMessageCaution.Value, Is.True);
            Assert.That(
                JsonNode.Parse(written.ToArray())!["documents"]!.AsObject().Select(pair => pair.Key),
                Is.EqualTo(new[] { Settings, Keymap })
            );
        }

        await section.RequestImportAsync(() => Task.FromResult<Stream>(new MemoryStream(file)), FileName);
        await section.ImportAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                section.FileMessage.Value,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Import_Partial, FileName, dockLayouts))
            );
            Assert.That(section.IsFileMessageCaution.Value, Is.True);
            Assert.That(environment.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
        }

        // A file that cannot be written is not opened before there is something to write, and is said.
        await section.ExportAsync(() => throw new UnauthorizedAccessException("The folder is read-only."), FileName);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                section.FileMessage.Value,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Export_Failed, FileName))
            );
            Assert.That(section.IsFileMessageCaution.Value, Is.True);
            Assert.That(section.IsBusy.Value, Is.False);
        }
    }

    // A file exported on another PC, where one setting every PC shares was changed.
    private async Task<byte[]> ExportFromAnotherPcAsync()
    {
        SettingsSyncTestEnvironment source = Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        return (await source.Service.ExportAsync()).Content;
    }

    // Opens the "…" menu with a click, and answers its items that show.
    private static async Task<FAMenuFlyoutItem[]> OpenMoreMenuAsync(PageHost host, double offset = 0)
    {
        Click(host, host.Named("MoreButton"), offset);
        await WaitUntilAsync(() => Menus(host).Length == 1);
        HeadlessTestHelpers.Render(3);
        return MenuItems(host);
    }

    private static TextBlock FileLine(PageHost host) => host.Section.FindControl<TextBlock>("FileLine")!;

    private static void AssertFileLineColor(PageHost host, string resource)
    {
        Assert.That(
            host.Window.TryFindResource(resource, host.Window.ActualThemeVariant, out object? brush),
            Is.True,
            resource
        );
        Assert.That(
            (FileLine(host).Foreground as ISolidColorBrush)?.Color,
            Is.EqualTo(((ISolidColorBrush)brush!).Color),
            resource
        );
        Assert.That(FileLine(host).FontSize, Is.EqualTo(12));
    }

    // Gives the page's window file pickers that answer at once: the file to open, or none as when the picker is
    // dismissed, and the name of the file to save to, or none.
    private static FilePickers UsePickers(
        PageHost host,
        (string Name, byte[] Content)? open = null,
        string? save = null
    )
    {
        var pickers = new FilePickers();
        var provider = new Mock<IStorageProvider>();
        provider
            .Setup(value => value.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()))
            .Callback<FilePickerOpenOptions>(options => pickers.OpenOptions = options)
            .ReturnsAsync(() =>
                open is { } file ? [StorageFile(file.Name, file.Content, pickers)] : Array.Empty<IStorageFile>()
            );
        provider
            .Setup(value => value.SaveFilePickerAsync(It.IsAny<FilePickerSaveOptions>()))
            .Callback<FilePickerSaveOptions>(options => pickers.SaveOptions = options)
            .ReturnsAsync(() => save is null ? null : StorageFile(save, [], pickers));
        TestStorageProviderFactory.SetProvider(host.Window, provider.Object);
        return pickers;
    }

    private static IStorageFile StorageFile(string name, byte[] content, FilePickers pickers)
    {
        var file = new Mock<IStorageFile>();
        file.SetupGet(value => value.Name).Returns(name);
        file.Setup(value => value.OpenReadAsync()).ReturnsAsync(() => new MemoryStream(content));
        file.Setup(value => value.OpenWriteAsync()).ReturnsAsync(() => pickers.Written);
        return file.Object;
    }

    // What the pickers were asked, and what was written to the file that was saved to.
    private sealed class FilePickers
    {
        public FilePickerOpenOptions? OpenOptions { get; set; }

        public FilePickerSaveOptions? SaveOptions { get; set; }

        public MemoryStream Written { get; } = new();
    }

    // A stream of spaces that never ends and does not know its length.
    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)' ');
            return count;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
