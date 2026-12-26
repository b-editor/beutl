using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// A test process that also syncs the color palettes (#5087): its own palette service on the home's preferences. Two of
// them on one home share the preferences, as two Beutl processes do, and each keeps what it read of them in memory.
internal sealed class SettingsSyncColorPalettesTestProcess : IDisposable
{
    public SettingsSyncColorPalettesTestProcess(
        FakeSettingsSyncServer server,
        string home,
        string machineName,
        SettingsSyncTestPreferences preferences
    )
    {
        Preferences = preferences;
        Palettes = new ColorPaletteService(preferences);
        Process = new SettingsSyncTestProcess(
            server,
            home,
            machineName,
            additionalDocuments: [new SettingsSyncColorPalettesDocument(Palettes)]
        );
    }

    public SettingsSyncTestProcess Process { get; }

    public SettingsSyncTestPreferences Preferences { get; }

    public ColorPaletteService Palettes { get; }

    public SettingsSyncService Service => Process.Service;

    public SettingsSyncStatus Status => Process.Status;

    public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Process.Outbox;

    public IReadOnlyList<ColorPalette> UserPalettes => Palettes.GetPalettes(PaletteScope.User);

    public Task SyncAsync() => Process.SyncAsync();

    public void Dispose() => Process.Dispose();
}

// The server, the homes and the processes of one test.
internal sealed class SettingsSyncColorPalettesTestWorld : IDisposable
{
    public const string Account = "user-1";
    public const string ColorPalettes = SettingsSyncColorPalettesDocument.DocumentName;

    private readonly List<SettingsSyncColorPalettesTestProcess> _processes = [];
    private readonly Dictionary<string, SettingsSyncTestPreferences> _homes = [];

    public FakeSettingsSyncServer Server { get; } = new();

    public string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home, new SettingsSyncTestPreferences());
        return home;
    }

    public SettingsSyncColorPalettesTestProcess Launch(string home, string machineName)
    {
        var process = new SettingsSyncColorPalettesTestProcess(Server, home, machineName, _homes[home]);
        _processes.Add(process);
        process.Process.SignIn(Account);
        return process;
    }

    public IReadOnlyList<ColorPalette> CloudPalettes() =>
        ColorPalette.ReadList(Server.Read(Account, ColorPalettes)![SettingsSyncColorPalettesDocument.PalettesKey]);

    // How many times a document was written to the server.
    public int Puts(string document) => Server.Requests.Count(request => request == $"PUT {document}");

    public void Dispose()
    {
        foreach (SettingsSyncColorPalettesTestProcess process in _processes)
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

    public T Get<T>(string key, T defaultValue) =>
        _values.TryGetValue(key, out object? value) && value is T typed ? typed : defaultValue;
}
