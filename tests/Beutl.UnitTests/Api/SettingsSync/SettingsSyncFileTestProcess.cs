using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Extensibility;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.UnitTests.Api.SettingsSync;

// A test process with every document this assembly can build, for the export to a file and the import from one
// (#5196): settings and the shortcuts, and on files of the home the prompt library, the color palettes, the pickers'
// pins, the browser's profile, the dock layouts and the settings of its extensions. The output presets are the app's,
// and are tested with it.
internal sealed class SettingsSyncFileTestProcess : IDisposable
{
    private int _nextPackageId = 1;

    public SettingsSyncFileTestProcess(
        FakeSettingsSyncServer server, string home, string machineName, OSPlatform? platform = null,
        IReadOnlyList<Extension>? loaded = null, IReadOnlyList<SettingsSyncDocument>? moreDocuments = null)
    {
        Directory.CreateDirectory(home);
        Preferences = new DefaultPreferences(Path.Combine(home, "preferences.json"));
        Palettes = new ColorPaletteService(Preferences);
        Library = new PersistentPromptLibrary(Path.Combine(home, "ai-prompts", "account.json"));
        CurrentLibrary = Library;
        Profile = new BrowserProfile(Path.Combine(home, "browser", "profile.json"));
        Layouts = new DockLayoutPresetService(Path.Combine(home, "dock-layout-presets.json"));
        Extensions = new ExtensionProvider(new ExtensionConfig());
        Packages = new PackageManager(
            new InstalledPackageRepository(),
            Extensions,
            new ContextCommandManager(new ContextCommandSettingsStore(Path.Combine(home, "extension-keymap.json")), new NotificationService()),
            apiApplication: null!,
            services: new ServiceCollection().BuildServiceProvider(),
            updateConfig: new UpdateConfig(),
            settingsStore: new ExtensionSettingsStore(Path.Combine(home, "extensionsSettings.json")));
        foreach (Extension extension in loaded ?? [])
            Packages.LoadBuiltInExtensions(_nextPackageId++, [extension], null);

        Process = new SettingsSyncTestProcess(server, home, machineName, platform, additionalDocuments:
        [
            new SettingsSyncPromptLibraryDocument(() => CurrentLibrary),
            new SettingsSyncColorPalettesDocument(Palettes),
            new SettingsSyncPickerPinsDocument(Preferences),
            new SettingsSyncBrowserDocument(Profile),
            new SettingsSyncDockLayoutsDocument(Layouts),
            new SettingsSyncExtensionSettingsDocument(Packages),
            .. moreDocuments ?? [],
        ]);
    }

    public SettingsSyncTestProcess Process { get; }

    public DefaultPreferences Preferences { get; }

    public ColorPaletteService Palettes { get; }

    public PersistentPromptLibrary Library { get; }

    // The signed-in account's library as the document sees it, or none.
    public PersistentPromptLibrary? CurrentLibrary { get; set; }

    public BrowserProfile Profile { get; }

    public DockLayoutPresetService Layouts { get; }

    public ExtensionProvider Extensions { get; }

    public PackageManager Packages { get; }

    public SettingsSyncService Service => Process.Service;

    public GlobalConfiguration Configuration => Process.Configuration;

    public string EnvironmentId => Process.EnvironmentId;

    public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Process.Outbox;

    public IReadOnlyList<ColorPalette> UserPalettes => Palettes.GetPalettes(PaletteScope.User);

    public IEnumerable<string> BookmarkUrls => Profile.Bookmarks.Select(bookmark => bookmark.Url);

    public IEnumerable<string> LayoutNames => Layouts.Items.Select(item => item.Name.Value);

    public IEnumerable<string> TemplateNames => Library.Templates.Select(template => template.Name);

    public Task SyncAsync() => Process.SyncAsync();

    // The cycle the end of an edit's window starts.
    public async Task DebouncedSyncAsync()
    {
        Process.Time.Advance(SettingsSyncService.DebounceDelay);
        await Service.LastTriggeredSync;
    }

    public void SetPins(string key, params string[] names) => Preferences.Set(key, JsonSerializer.Serialize(names));

    public string[] Pins(string key) => JsonSerializer.Deserialize<string[]>(Preferences.Get(key, "[]"))!;

    // Records a prompt and pins it, which is when the file keeps it.
    public PromptHistoryEntry Pin(PromptTaskKind taskKind, string prompt)
    {
        PromptHistoryEntry entry = Library.Record(taskKind, prompt);
        Library.SetHistoryPinned(entry.Id, true);
        return entry with { IsPinned = true };
    }

    // The file an export writes now, as its content and as JSON.
    public async Task<byte[]> ExportAsync() => (await Service.ExportAsync()).Content;

    public async Task<JsonObject> ExportJsonAsync() => JsonNode.Parse(await ExportAsync())!.AsObject();

    // Reads a file and takes it, as the section does after the confirmation.
    public async Task<SettingsSyncFileImportResult> ImportAsync(byte[] file)
    {
        using var stream = new MemoryStream(file);
        return await Service.ImportAsync(await Service.ReadImportAsync(stream));
    }

    public Task<SettingsSyncFileImportResult> ImportAsync(JsonObject file)
        => ImportAsync(Encoding.UTF8.GetBytes(file.ToJsonString()));

    public void Dispose() => Process.Dispose();
}

// The server, the homes and the processes of one test.
internal sealed class SettingsSyncFileTestWorld : IDisposable
{
    public const string Account = "user-1";

    private readonly List<SettingsSyncFileTestProcess> _processes = [];
    private readonly List<string> _homes = [];

    public FakeSettingsSyncServer Server { get; } = new();

    public string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    // A process that never signed in: sync was never turned on in its home.
    public SettingsSyncFileTestProcess Launch(
        string home, string machineName, OSPlatform? platform = null, IReadOnlyList<Extension>? loaded = null,
        IReadOnlyList<SettingsSyncDocument>? moreDocuments = null)
    {
        var process = new SettingsSyncFileTestProcess(Server, home, machineName, platform, loaded, moreDocuments);
        _processes.Add(process);
        return process;
    }

    public SettingsSyncFileTestProcess Launch(string machineName, params Extension[] loaded)
        => Launch(NewHome(), machineName, loaded: loaded);

    // Signed in, with the cycle the sign-in starts finished. Sync is as the home left it: off on a new home.
    public async Task<SettingsSyncFileTestProcess> LaunchSignedInAsync(string machineName, params Extension[] loaded)
    {
        SettingsSyncFileTestProcess process = Launch(NewHome(), machineName, loaded: loaded);
        process.Process.SignIn(Account);
        await process.Service.LastTriggeredSync;
        return process;
    }

    // A new home with sync turned on for every document.
    public async Task<SettingsSyncFileTestProcess> LaunchSyncedAsync(
        string machineName, SettingsSyncEnableChoice choice, params Extension[] loaded)
    {
        SettingsSyncFileTestProcess process = await LaunchSignedInAsync(machineName, loaded);
        await process.Service.EnableAsync(choice);
        return process;
    }

    public JsonObject Cloud(string document) => Server.Read(Account, document)!;

    // A key's default in the cloud's "settings" or "extension-settings", or null when it has none.
    public JsonNode? CloudDefault(string document, string key) => Cloud(document)["values"]?[key]?["default"];

    // An environment's own value of a key there, or null when it has none.
    public JsonNode? CloudOwn(string document, string key, string environmentId)
        => Cloud(document)["values"]?[key]?["environments"]?[environmentId];

    public void Dispose()
    {
        foreach (SettingsSyncFileTestProcess process in _processes)
            process.Dispose();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }
    }
}
