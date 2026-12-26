using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using Microsoft.Extensions.DependencyInjection;
using State = Beutl.ViewModels.SettingsPages.SettingsSyncSectionState;

namespace Beutl.HeadlessUITests;

// The "Extension settings" category of the Account page's "Settings sync" section (#5194).
public sealed partial class SettingsSyncSectionTests
{
    private const string ExtensionSettings = SettingsSyncExtensionSettingsDocument.DocumentName;

    [TestCase("", "Extension settings")]
    [TestCase("ja", "拡張機能の設定")]
    [TestCase("es", "Configuración de extensiones")]
    [TestCase("ko-KR", "확장 설정")]
    [TestCase("zh-CN", "扩展设置")]
    public void The_extension_settings_are_named_in_every_language(string culture, string name)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.That(SettingsSyncSectionViewModel.CategoryName(ExtensionSettings), Is.EqualTo(name));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    // A home where sync was on before this build has no state for the new category, as here, where only the older
    // documents were turned on. It shows as off, and one click turns it on: the cloud has none of it, so nothing is asked.
    [AvaloniaTest]
    public async Task Page_shows_extension_settings_off_on_a_home_that_already_syncs_and_one_click_turns_them_on()
    {
        SettingsSyncTestEnvironment environment = LaunchWithExtensionSettings(
            "PC-1",
            out SyncedSettingsExtension extension
        );
        string[] older = [.. environment.Service.Documents.Where(document => document != ExtensionSettings)];
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, older);
        await using PageHost host = await ShowPageAsync(environment);

        CheckBox[] boxes = host.Section.GetVisualDescendants().OfType<CheckBox>().ToArray();
        CheckBox extensionSettings = boxes[^1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                boxes.Select(box => box.IsChecked),
                Is.EqualTo(new bool?[] { true, true, true, true, true, false })
            );
            Assert.That(extensionSettings.Content, Is.EqualTo(SettingsStrings.SettingsSync_ExtensionSettings));
            Assert.That(extensionSettings.IsEffectivelyVisible, Is.True);
            Assert.That(host.Sync.State.Value, Is.EqualTo(State.On));
            Assert.That(_server.Read(Account, ExtensionSettings), Is.Null);
        }

        // Off: an edit of the extension's settings stays here.
        extension.Settings.ShowHints.Value = false;
        Assert.That(environment.Outbox, Is.Empty);
        await CaptureAsync(host, "extension-settings-off");

        Click(host, extensionSettings);
        await WaitUntilAsync(() => extensionSettings.IsChecked == true);
        HeadlessTestHelpers.Render(3);

        string key = $"{typeof(SyncedSettingsExtension).FullName}.{nameof(SyncedSettings.ShowHints)}";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Menus(host), Is.Empty);
            Assert.That(environment.Status.EnabledDocuments, Is.EqualTo(older.Append(ExtensionSettings)));
            Assert.That(
                _server.Read(Account, ExtensionSettings)?["values"]?[key]?.ToJsonString(),
                Is.EqualTo("""{"default":false}""")
            );
        }

        await CaptureAsync(host, "extension-settings-on");
    }

    // An environment with the documents MainViewModel registers, the extension settings last, and one extension loaded
    // that syncs a setting. The files are its own.
    private SettingsSyncTestEnvironment LaunchWithExtensionSettings(
        string machineName,
        out SyncedSettingsExtension extension
    )
    {
        string files = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"settings-sync-documents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(files);
        var preferences = new DefaultPreferences(Path.Combine(files, "preferences.json"));
        var packages = new PackageManager(
            new InstalledPackageRepository(),
            new ExtensionProvider(new ExtensionConfig()),
            new ContextCommandManager(
                new ContextCommandSettingsStore(Path.Combine(files, "keymap.json")),
                new NotificationService()
            ),
            apiApplication: null!,
            services: new ServiceCollection().BuildServiceProvider(),
            updateConfig: new UpdateConfig(),
            settingsStore: new ExtensionSettingsStore(Path.Combine(files, "extensionsSettings.json"))
        );
        extension = new SyncedSettingsExtension();
        packages.LoadBuiltInExtensions(1, [extension], null);
        var environment = new SettingsSyncTestEnvironment(
            _server,
            _time,
            machineName,
            additionalDocuments:
            [
                new SettingsSyncColorPalettesDocument(new ColorPaletteService(preferences)),
                new SettingsSyncPickerPinsDocument(preferences),
                new SettingsSyncBrowserDocument(new BrowserProfile(Path.Combine(files, "browser", "profile.json"))),
                new SettingsSyncExtensionSettingsDocument(packages),
            ]
        );
        _disposables.Add(environment);
        return environment;
    }

    private sealed class SyncedSettingsExtension : Extension
    {
        public override SyncedSettings Settings { get; } = new();
    }

    private sealed class SyncedSettings : ExtensionSettings
    {
        public SyncedSettings()
        {
            ScanProperties<SyncedSettings>();
            ShowHints.ValueChanged += (_, _) => OnChanged();
        }

        [SyncScope(SettingSyncScope.Shared)]
        public IProperty<bool> ShowHints { get; } = Property.CreateValue(true);
    }
}
