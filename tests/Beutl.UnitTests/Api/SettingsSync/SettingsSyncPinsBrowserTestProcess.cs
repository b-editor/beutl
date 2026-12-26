using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;

namespace Beutl.UnitTests.Api.SettingsSync;

// A test process that also syncs the pickers' pins and the browser's profile (#5190): its own preferences on the
// home's preferences.json and its own profile on the home's browser/profile.json. Each keeps what it read of its file
// in memory, as a Beutl process does. Without the documents it is a build from before they existed.
internal sealed class SettingsSyncPinsBrowserTestProcess : IDisposable
{
    public SettingsSyncPinsBrowserTestProcess(
        FakeSettingsSyncServer server,
        string home,
        string machineName,
        bool withDocuments = true
    )
    {
        Preferences = new DefaultPreferences(PreferencesPath(home));
        Profile = new BrowserProfile(ProfilePath(home));
        Process = new SettingsSyncTestProcess(
            server,
            home,
            machineName,
            additionalDocuments: withDocuments
                ? [new SettingsSyncPickerPinsDocument(Preferences), new SettingsSyncBrowserDocument(Profile)]
                : null
        );
    }

    public SettingsSyncTestProcess Process { get; }

    public DefaultPreferences Preferences { get; }

    public BrowserProfile Profile { get; }

    public SettingsSyncService Service => Process.Service;

    public SettingsSyncStatus Status => Process.Status;

    public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Process.Outbox;

    public IEnumerable<string> OutboxKeys => Outbox.Select(entry => entry.Key);

    public IEnumerable<string> BookmarkUrls => Profile.Bookmarks.Select(bookmark => bookmark.Url);

    public static string PreferencesPath(string home) => Path.Combine(home, "preferences.json");

    public static string ProfilePath(string home) => Path.Combine(home, "browser", "profile.json");

    public Task SyncAsync() => Process.SyncAsync();

    // Writes a list as a picker does on a pin or an unpin: the whole list, as a JSON array in a string.
    public void SetPins(string key, params string[] names) => Preferences.Set(key, JsonSerializer.Serialize(names));

    public string[] Pins(string key) => ReadPins(Preferences, key);

    // The list as a process starting now reads it from the file.
    public string[] SavedPins(string key) => ReadPins(new DefaultPreferences(PreferencesPath(Process.Home)), key);

    // The profile as a process starting now reads it from the file.
    public BrowserProfile ReopenProfile() => new(ProfilePath(Process.Home));

    public void Dispose() => Process.Dispose();

    private static string[] ReadPins(DefaultPreferences preferences, string key) =>
        JsonSerializer.Deserialize<string[]>(preferences.Get(key, "[]"))!;
}

// The server, the homes and the processes of one test.
internal sealed class SettingsSyncPinsBrowserTestWorld : IDisposable
{
    public const string Account = "user-1";
    public const string PickerPins = SettingsSyncPickerPinsDocument.DocumentName;
    public const string Browser = SettingsSyncBrowserDocument.DocumentName;

    private readonly List<SettingsSyncPinsBrowserTestProcess> _processes = [];
    private readonly List<string> _homes = [];

    public FakeSettingsSyncServer Server { get; } = new();

    public string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    // Signed in, with the cycle the sign-in starts finished.
    public async Task<SettingsSyncPinsBrowserTestProcess> LaunchAsync(
        string home,
        string machineName,
        bool withDocuments = true
    )
    {
        var process = new SettingsSyncPinsBrowserTestProcess(Server, home, machineName, withDocuments);
        _processes.Add(process);
        process.Process.SignIn(Account);
        await process.Service.LastTriggeredSync;
        return process;
    }

    public Task<SettingsSyncPinsBrowserTestProcess> LaunchAsync(string machineName) =>
        LaunchAsync(NewHome(), machineName);

    // A list in the cloud, or null when the cloud has none under the key.
    public string[]? CloudPins(string key) =>
        Server.Read(Account, PickerPins)?[SettingsSyncPickerPinsDocument.PinsProperty]?[key] is JsonArray list
            ? [.. list.Select(name => name!.GetValue<string>())]
            : null;

    public JsonObject CloudEntries() =>
        Server.Read(Account, Browser)![SettingsSyncBrowserDocument.EntriesProperty]!.AsObject();

    // How many times a document was written to the server.
    public int Puts(string document) => Server.Requests.Count(request => request == $"PUT {document}");

    public void Dispose()
    {
        foreach (SettingsSyncPinsBrowserTestProcess process in _processes)
            process.Dispose();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }
    }
}
