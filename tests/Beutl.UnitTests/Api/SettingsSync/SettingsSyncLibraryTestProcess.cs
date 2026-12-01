using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Components.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// A test process that also syncs the prompt library and the color palettes (#5087): its own library on the home's
// library file, and its own palette service on the home's preferences. Two of them on one home share the file and the
// preferences, as two Beutl processes do, and each keeps what it read of them in memory.
internal sealed class SettingsSyncLibraryTestProcess : IDisposable
{
    public SettingsSyncLibraryTestProcess(
        FakeSettingsSyncServer server, string home, string machineName, SettingsSyncTestPreferences preferences)
    {
        Preferences = preferences;
        Palettes = new ColorPaletteService(preferences);
        Library = new PersistentPromptLibrary(Path.Combine(home, "ai-prompts", "account.json"));
        CurrentLibrary = Library;
        Process = new SettingsSyncTestProcess(server, home, machineName, additionalDocuments:
        [
            new SettingsSyncPromptLibraryDocument(() => CurrentLibrary),
            new SettingsSyncColorPalettesDocument(Palettes),
        ]);
    }

    public SettingsSyncTestProcess Process { get; }

    public SettingsSyncTestPreferences Preferences { get; }

    public ColorPaletteService Palettes { get; }

    // The library of the account that syncs.
    public PersistentPromptLibrary Library { get; }

    // The signed-in account's library as the document sees it: another account's after a switch, or none.
    public PersistentPromptLibrary? CurrentLibrary { get; set; }

    public SettingsSyncService Service => Process.Service;

    public SettingsSyncStatus Status => Process.Status;

    public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Process.Outbox;

    public IReadOnlyList<ColorPalette> UserPalettes => Palettes.GetPalettes(PaletteScope.User);

    public IReadOnlyList<PromptHistoryEntry> PinnedPrompts => [.. Library.History.Where(entry => entry.IsPinned)];

    public Task SyncAsync() => Process.SyncAsync();

    // Records a prompt and pins it, which is when the file keeps it.
    public PromptHistoryEntry Pin(PromptTaskKind taskKind, string prompt)
    {
        PromptHistoryEntry entry = Library.Record(taskKind, prompt);
        Library.SetHistoryPinned(entry.Id, true);
        return entry with { IsPinned = true };
    }

    // The library file as a process starting now reads it.
    public PersistentPromptLibrary ReopenLibrary() => new(Library.StoragePath);

    public void Dispose() => Process.Dispose();
}

// The server, the homes and the processes of one test.
internal sealed class SettingsSyncLibraryTestWorld : IDisposable
{
    public const string Account = "user-1";
    public const string PromptLibrary = SettingsSyncPromptLibraryDocument.DocumentName;
    public const string ColorPalettes = SettingsSyncColorPalettesDocument.DocumentName;

    private readonly List<SettingsSyncLibraryTestProcess> _processes = [];
    private readonly Dictionary<string, SettingsSyncTestPreferences> _homes = [];

    public FakeSettingsSyncServer Server { get; } = new();

    public string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home, new SettingsSyncTestPreferences());
        return home;
    }

    public SettingsSyncLibraryTestProcess Launch(string home, string machineName)
    {
        var process = new SettingsSyncLibraryTestProcess(Server, home, machineName, _homes[home]);
        _processes.Add(process);
        process.Process.SignIn(Account);
        return process;
    }

    public JsonObject CloudEntries() => Server.Read(Account, PromptLibrary)!["entries"]!.AsObject();

    public IReadOnlyList<ColorPalette> CloudPalettes()
        => ColorPalette.ReadList(Server.Read(Account, ColorPalettes)![SettingsSyncColorPalettesDocument.PalettesKey]);

    // How many times a document was written to the server.
    public int Puts(string document) => Server.Requests.Count(request => request == $"PUT {document}");

    public void Dispose()
    {
        foreach (SettingsSyncLibraryTestProcess process in _processes)
            process.Dispose();

        foreach (string home in _homes.Keys)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }
    }
}

// A home's preferences.json in memory.
internal sealed class SettingsSyncTestPreferences : IPreferences
{
    private readonly Dictionary<string, object?> _values = [];

    public void Set<T>(string key, T value)
    {
        if (value is null)
            _values.Remove(key);
        else
            _values[key] = value;
    }

    public T Get<T>(string key, T defaultValue)
        => _values.TryGetValue(key, out object? value) && value is T typed ? typed : defaultValue;
}
