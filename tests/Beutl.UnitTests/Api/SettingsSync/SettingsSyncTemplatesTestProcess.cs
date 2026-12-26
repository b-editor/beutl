using System.Text;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// A test process that also syncs the templates (#5193): the object templates of the home's templates folder and the
// node templates of its nodeTemplates folder. The files belong to the home, so two processes on one home share them, as
// two Beutl processes do. The document watches no folder here: a test says when a change is noticed. Without the
// document it is a build from before it existed.
internal sealed class SettingsSyncTemplatesTestProcess : IDisposable
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public SettingsSyncTemplatesTestProcess(
        FakeSettingsSyncServer server,
        string home,
        string machineName,
        bool withDocument = true
    )
    {
        Document = new SettingsSyncTemplatesDocument(ObjectsPath(home), NodesPath(home), watch: false);
        Process = new SettingsSyncTestProcess(
            server,
            home,
            machineName,
            additionalDocuments: withDocument ? [Document] : null
        );
    }

    public SettingsSyncTestProcess Process { get; }

    public SettingsSyncTemplatesDocument Document { get; }

    public SettingsSyncService Service => Process.Service;

    public SettingsSyncStatus Status => Process.Status;

    public string Objects => ObjectsPath(Process.Home);

    public string Nodes => NodesPath(Process.Home);

    public static string ObjectsPath(string home) => Path.Combine(home, "templates");

    public static string NodesPath(string home) => Path.Combine(home, "nodeTemplates");

    // An object template's file as the template service writes one: indented, with the id it is known by.
    public static string ObjectText(Guid id, string note = "a", string? preview = null) =>
        "{\r\n"
        + $"  \"Id\": \"{id}\",\r\n"
        + "  \"BaseType\": \"[Beutl.Engine]Beutl.Graphics.Effects:FilterEffect\",\r\n"
        + "  \"ActualType\": \"[Beutl.Engine]Beutl.Graphics.Effects:Blur\",\r\n"
        + "  \"Json\": {\r\n"
        // The server writes a number again as JavaScript does, which would make 1 of this.
        + "    \"Sigma\": 1.0,\r\n"
        + $"    \"Note\": \"{note}\"\r\n"
        + "  },\r\n"
        + "  \"CategoryFormat\": \"Effect\""
        + (preview is null ? "" : $",\r\n  \"Preview\": \"{preview}\"")
        + "\r\n}";

    public static string NodeText(string note = "a") =>
        "{\n  \"Nodes\": [ { \"Gain\": 2.50, \"Note\": \"" + note + "\" } ]\n}\n";

    public Task SyncAsync() => Process.SyncAsync();

    // What the document's watcher does some time after a file changed: the document compares the folders with what it
    // last saw, and the cycle that starts when the edit's window closes runs.
    public async Task NoticeAsync()
    {
        Document.CheckForLocalChanges();
        Process.Time.Advance(SettingsSyncService.DebounceDelay);
        await Service.LastTriggeredSync;
    }

    // The main window becomes active once the 30 seconds since the last cycle have passed: a light cycle.
    public async Task ActivateAsync()
    {
        Process.Time.Advance(SettingsSyncService.ActivationFloor + TimeSpan.FromSeconds(1));
        Service.OnMainWindowActivated();
        await Service.LastTriggeredSync;
    }

    public void WriteObject(string name, string text) => Write(Path.Combine(Objects, name + ".json"), text);

    public void WriteNode(string name, string text) => Write(Path.Combine(Nodes, name + ".json"), text);

    public string? ReadObject(string name) => Read(Path.Combine(Objects, name + ".json"));

    public string? ReadNode(string name) => Read(Path.Combine(Nodes, name + ".json"));

    public void DeleteObject(string name) => File.Delete(Path.Combine(Objects, name + ".json"));

    public void DeleteNode(string name) => File.Delete(Path.Combine(Nodes, name + ".json"));

    public void RenameObject(string from, string to) =>
        File.Move(Path.Combine(Objects, from + ".json"), Path.Combine(Objects, to + ".json"));

    public void RenameNode(string from, string to) =>
        File.Move(Path.Combine(Nodes, from + ".json"), Path.Combine(Nodes, to + ".json"));

    // The names of the template files at the top level, without the extension.
    public string[] ObjectNames() => Names(Objects);

    public string[] NodeNames() => Names(Nodes);

    // The entries this home kept at its last sync.
    public JsonObject HomeEntries() =>
        Process.Store.Locked(() => Process.Store.ReadDocument(SettingsSyncTemplatesDocument.DocumentName))!.Content[
            SettingsSyncTemplatesDocument.EntriesProperty
        ]!.AsObject();

    public void Dispose()
    {
        Process.Dispose();
        // A process without the document never gave it to the service.
        Document.Dispose();
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, s_utf8);
    }

    // The file's bytes as text, so that a byte order mark shows.
    private static string? Read(string path) => File.Exists(path) ? s_utf8.GetString(File.ReadAllBytes(path)) : null;

    private static string[] Names(string directory) =>
        Directory.Exists(directory)
            ?
            [
                .. Directory
                    .EnumerateFiles(directory, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Order(StringComparer.Ordinal)!,
            ]
            : [];
}

// The server, the homes and the processes of one test.
internal sealed class SettingsSyncTemplatesTestWorld : IDisposable
{
    public const string Account = "user-1";
    public const string Templates = SettingsSyncTemplatesDocument.DocumentName;
    public const string List = "LIST";

    private readonly List<SettingsSyncTemplatesTestProcess> _processes = [];
    private readonly List<string> _homes = [];

    public FakeSettingsSyncServer Server { get; } = new();

    // What CheckTheIndexAtEveryWrite found: the request after which the index named a document that was not there.
    public List<string> BrokenIndexes { get; } = [];

    public string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    // Signed in, with the cycle the sign-in starts finished.
    public async Task<SettingsSyncTemplatesTestProcess> LaunchAsync(
        string home,
        string machineName,
        bool withDocument = true
    )
    {
        var process = new SettingsSyncTemplatesTestProcess(Server, home, machineName, withDocument);
        _processes.Add(process);
        process.Process.SignIn(Account);
        await process.Service.LastTriggeredSync;
        return process;
    }

    public Task<SettingsSyncTemplatesTestProcess> LaunchAsync(string machineName) =>
        LaunchAsync(NewHome(), machineName);

    public JsonObject CloudEntries() =>
        Server.Read(Account, Templates)![SettingsSyncTemplatesDocument.EntriesProperty]!.AsObject();

    public JsonObject? CloudEntry(string key) => CloudEntries()[key]?.AsObject();

    // The text of the part the index names for a template, or null when the index does not have the template.
    public string? CloudText(string key) =>
        CloudEntry(key) is { } entry
            ? Server.Read(Account, entry[SettingsSyncTemplatesDocument.DocumentProperty]!.GetValue<string>())![
                SettingsSyncTemplatesDocument.TextProperty
            ]!.GetValue<string>()
            : null;

    // The parts the server has, named by the index or not.
    public string[] Parts() =>
        [
            .. Server
                .NamesOf(Account)
                .Where(name => name.StartsWith(SettingsSyncTemplatesDocument.PartNamePrefix, StringComparison.Ordinal)),
        ];

    public string[] RequestsSince(int mark) => [.. Server.Requests.Skip(mark)];

    // From now on every write and delete is followed by a look at the index: each document it names has to be there.
    public void CheckTheIndexAtEveryWrite() =>
        Server.AfterWrite = (account, request) =>
        {
            if (
                Server.Read(account, Templates)?[SettingsSyncTemplatesDocument.EntriesProperty]
                is not JsonObject entries
            )
                return;

            IReadOnlyList<string> names = Server.NamesOf(account);
            foreach ((string key, JsonNode? entry) in entries)
            {
                if (!names.Contains(entry![SettingsSyncTemplatesDocument.DocumentProperty]!.GetValue<string>()))
                {
                    lock (BrokenIndexes)
                        BrokenIndexes.Add($"{request}: {key}");
                }
            }
        };

    public void Dispose()
    {
        foreach (SettingsSyncTemplatesTestProcess process in _processes)
            process.Dispose();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }
    }
}
